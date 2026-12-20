"""Automated unit & integration tests for TAB Vanilla Co-op AI training preparation."""

from __future__ import annotations

from pathlib import Path
import sys
import tempfile
import unittest
import numpy as np
import torch

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from tab_ai_prep.coldstart_synthesizer import (
    apply_d4_symmetry_augmentation,
    heuristic_utility_policy,
    synthesize_coldstart_trajectories,
)
from tab_ai_prep.coop_teammate_pool import (
    PERSONA_LAND_GRABBER,
    PersonaTeammatePool,
)
from tab_ai_prep.map_schema import (
    THEME_AL,
    THEME_DS,
    THEME_VO,
    generate_procedural_vanilla_map,
    read_tabmap_bin,
    write_tabmap_bin,
)
from tab_ai_prep.model_gat import VanillaCoopGraphPolicy, count_parameters
from tab_ai_prep.surrogate_env import (
    ACT_BUILD_FOOD,
    ACT_BUILD_IRON,
    ACT_BUILD_POWER,
    ACT_BUILD_STONE,
    ACT_CLEAR_REGION,
    ACT_DISPATCH_SQUAD_TO_ALLY,
    ACT_EXPAND_HOUSING,
    ACT_EXPAND_TESLA,
    ACT_FORTIFY_CHOKEPOINT,
    ACT_GARRISON_CHOKEPOINT,
    ACT_RETREAT_SILENCE,
    ACT_TRANSFER_SURPLUS_TO_ALLY,
    BatchVanillaCoopEnv,
)
from tab_ai_prep.topology_preprocess import (
    MAX_CHOKEPOINTS,
    MAX_REGIONS,
    extract_map_graph,
    pack_graphs_to_npz,
)
from tab_ai_prep.train_pipeline import TrainConfig, run_training_pipeline


class TestTrainingPrepPipeline(unittest.TestCase):
    def test_tabmap_binary_roundtrip_exact(self) -> None:
        snap = generate_procedural_vanilla_map(
            seed=1001,
            theme_id=THEME_VO,
            player_count=3,
            multi_faction=True,
            spawn_mode=0,
            balance_preset=2,
            factor_pop=1.5,
            factor_duration=0.8,
            grid_n=128,
        )
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "sample.tabmap.bin"
            write_tabmap_bin(p, snap)
            loaded = read_tabmap_bin(p)

        self.assertEqual(loaded.grid_n, 128)
        self.assertEqual(loaded.theme_id, THEME_VO)
        self.assertEqual(loaded.player_count, 3)
        self.assertEqual(loaded.survival_days_to_win, 80)
        np.testing.assert_array_equal(loaded.terrain, snap.terrain)
        np.testing.assert_array_equal(loaded.objects, snap.objects)
        np.testing.assert_array_equal(loaded.playable, snap.playable)
        np.testing.assert_array_equal(loaded.command_centers, snap.command_centers)
        np.testing.assert_array_equal(loaded.doom_buildings, snap.doom_buildings)
        np.testing.assert_array_equal(loaded.bosses, snap.bosses)
        np.testing.assert_array_equal(loaded.zombies, snap.zombies)

    def test_topology_extraction_and_fog_anti_dummy_wall_mask(self) -> None:
        graphs = [
            extract_map_graph(generate_procedural_vanilla_map(seed=2000 + i, theme_id=t, grid_n=128))
            for i, t in enumerate((THEME_DS, THEME_AL, THEME_VO))
        ]
        for g in graphs:
            self.assertGreaterEqual(int(g.region_valid.sum()), 8)
            self.assertGreaterEqual(int(g.choke_valid.sum()), 6)
            self.assertGreaterEqual(int(g.cc_regions[0]), 0)
            self.assertGreaterEqual(int(g.cc_regions[1]), 0)

        with tempfile.TemporaryDirectory() as td:
            npz_path = Path(td) / "graphs.npz"
            pack_graphs_to_npz(graphs, npz_path)
            env = BatchVanillaCoopEnv(npz_path, batch_size=8, device="cpu", seed=7)
            obs = env.reset()

            # Verify unrevealed black-fog regions have zeroed resource/zombie features
            unexp = env.reg_explored < 0.05
            self.assertTrue(bool(unexp.any()))
            self.assertEqual(float(obs.region_feat[unexp][:, 10:22].abs().max().item()), 0.0)

            # Verify Anti-Dummy-Wall Fog Rule: no chokepoint touching an unexplored region (<0.65) can be fortified!
            fort_mask = obs.target_mask[:, ACT_FORTIFY_CHOKEPOINT, MAX_REGIONS:]
            u_e = env.chk_edges[:, :, 0].clamp(0, MAX_REGIONS - 1)
            v_e = env.chk_edges[:, :, 1].clamp(0, MAX_REGIONS - 1)
            u_exp = torch.gather(env.reg_explored, 1, u_e)
            v_exp = torch.gather(env.reg_explored, 1, v_e)
            half_blind = (u_exp < 0.65) | (v_exp < 0.65)
            self.assertFalse(bool((fort_mask & half_blind).any().item()))

    def test_vanilla_noise_wakes_mutant_and_leaves_deaf_giant_unpulled(self) -> None:
        g = extract_map_graph(generate_procedural_vanilla_map(seed=3030, theme_id=THEME_DS, grid_n=128))
        with tempfile.TemporaryDirectory() as td:
            npz_path = Path(td) / "g.npz"
            pack_graphs_to_npz([g], npz_path)
            env = BatchVanillaCoopEnv(npz_path, batch_size=16, device="cpu", decision_interval_hours=4, seed=99)
            env.reset()

            # Inject high gunfire noise at home region and place 1 Mutant + 1 Giant in nearby region
            b_idx = torch.arange(env.B)
            h_reg = env.home_reg
            other_reg = (h_reg + 1) % 6
            env.reg_mutants.zero_()
            env.reg_giants.zero_()
            env.reg_mutants[b_idx, other_reg] = 1.0
            env.reg_giants[b_idx, other_reg] = 1.0
            env.reg_dist_sq[b_idx, h_reg, other_reg] = 900.0  # 30 cells away -> d^2 = 900
            env.reg_noise[b_idx, h_reg] = 600.0

            wait_act = torch.full((env.B,), 2, dtype=torch.long)
            env.step(wait_act, h_reg)

            # Mutants (`alpha=10`) should wake across most batch items; deaf vanilla Giants (`alpha=0`) remain undisturbed
            self.assertLess(float(env.reg_mutants[b_idx, other_reg].mean().item()), 0.5)
            self.assertEqual(float(env.reg_giants[b_idx, other_reg].mean().item()), 1.0)

    def test_d4_augmentation_and_mini_training_loop(self) -> None:
        graphs = [
            extract_map_graph(generate_procedural_vanilla_map(seed=4000 + i, theme_id=THEME_DS, grid_n=128))
            for i in range(4)
        ]
        with tempfile.TemporaryDirectory() as td:
            npz_path = Path(td) / "corpus.npz"
            out_dir = Path(td) / "run"
            pack_graphs_to_npz(graphs, npz_path)

            env = BatchVanillaCoopEnv(npz_path, batch_size=8, device="cpu", seed=123)
            ds_raw = synthesize_coldstart_trajectories(env, rollout_steps=6, augment_d4=False)
            ds_aug = apply_d4_symmetry_augmentation(ds_raw)
            self.assertEqual(ds_aug.actions.shape[0], ds_raw.actions.shape[0] * 8)

            model = VanillaCoopGraphPolicy()
            n_params = count_parameters(model)
            self.assertLess(n_params, 1_000_000)

            cfg = TrainConfig(
                npz_corpus_path=str(npz_path),
                out_dir=str(out_dir),
                device="cpu",
                env_batch_size=16,
                synth_rollout_steps=8,
                bc_epochs=2,
                bc_minibatch_size=64,
                ppo_updates=2,
                ppo_horizon=6,
                ppo_epochs=1,
                ppo_minibatch_size=64,
            )
            summary = run_training_pipeline(cfg)
            self.assertTrue((out_dir / "tab_teammate_vanilla.pt").exists())
            self.assertLessEqual(summary["bc_final_loss"], summary["bc_initial_loss"])

    def test_al_energy_guard_mill_fallback_and_inplace_housing_upgrade(self) -> None:
        g_al = extract_map_graph(generate_procedural_vanilla_map(seed=5050, theme_id=THEME_AL, grid_n=128))
        with tempfile.TemporaryDirectory() as td:
            npz_path = Path(td) / "al.npz"
            pack_graphs_to_npz([g_al], npz_path)
            env = BatchVanillaCoopEnv(
                npz_path, batch_size=4, device="cpu", strictness_level=0.0, coop_interference=False, seed=11
            )
            env.reset()
            b_idx = torch.arange(env.B)
            hr = env.home_reg

            # 1. Even after PowerPlant tech (`econ_tech=3`), Mill fallback remains available with only 4 workers!
            env.econ_tech.fill_(3)
            env.stock[:, 0] = 450.0
            env.stock[:, 1] = 30.0
            env.stock[:, 2] = 0.0
            env.workers_free.fill_(4.0)
            obs = env.observe()
            self.assertTrue(bool(obs.action_mask[:, ACT_BUILD_POWER].all().item()))

            # 2. On AL (`energy_mul=1.30`), Fortify_Chokepoint with `def_tech=2` and low energy (`5.0`) builds Ballista+StoneWall
            # without illegally plunging `energy_free` negative!
            env.def_tech.fill_(2)
            env.energy_free.fill_(5.0)
            env.stock[:, 0] = 600.0
            env.stock[:, 1] = 30.0
            env.stock[:, 2] = 30.0
            env.reg_explored.fill_(1.0)
            obs = env.observe()
            self.assertTrue(bool(obs.action_mask[:, ACT_FORTIFY_CHOKEPOINT].all().item()))
            chk_t = obs.target_mask[:, ACT_FORTIFY_CHOKEPOINT].float().argmax(dim=-1)
            env.step(torch.full((env.B,), ACT_FORTIFY_CHOKEPOINT, dtype=torch.long), chk_t)
            self.assertTrue(bool((env.energy_free >= 0.0).all().item()))

            # 3. In-place `Tent -> Cottage -> StoneHouse` upgrade scales colonists 4x on capped land slots!
            env.reg_static[b_idx, hr, 1] = 8.0  # Cap home region to strictly 8 physical house footprints
            env.reg_houses[b_idx, hr] = 8.0
            env.reg_tents[b_idx, hr] = 8.0
            env.reg_cottages[b_idx, hr] = 0.0
            env.reg_stonehouses[b_idx, hr] = 0.0
            env.colonists.fill_(20.0 + 32.0)
            env.econ_tech.fill_(2)  # Cottage unlocked
            env.stock[:, 0] = 2000.0
            env.stock[:, 1] = 200.0
            env.stock[:, 2] = 200.0
            env.food_free.fill_(200.0)
            env.energy_free.fill_(200.0)

            obs = env.observe()
            self.assertTrue(bool(obs.target_mask[b_idx, ACT_EXPAND_HOUSING, hr].all().item()))
            env.step(torch.full((env.B,), ACT_EXPAND_HOUSING, dtype=torch.long), hr)
            env.step(torch.full((env.B,), ACT_EXPAND_HOUSING, dtype=torch.long), hr)
            self.assertTrue(bool((env.reg_houses[b_idx, hr] == 8.0).all().item()))
            self.assertTrue(bool((env.reg_cottages[b_idx, hr] == 8.0).all().item()))

            env.econ_tech.fill_(4)  # StoneHouse unlocked
            env.stock[:, 0] = 2500.0
            env.stock[:, 2] = 200.0
            env.step(torch.full((env.B,), ACT_EXPAND_HOUSING, dtype=torch.long), hr)
            env.step(torch.full((env.B,), ACT_EXPAND_HOUSING, dtype=torch.long), hr)
            self.assertTrue(bool((env.reg_houses[b_idx, hr] == 8.0).all().item()))
            self.assertTrue(bool((env.reg_stonehouses[b_idx, hr] == 8.0).all().item()))
            self.assertGreaterEqual(float(env.colonists.min().item()), 20.0 + 128.0)

    def test_voronoi_non_encroachment_and_all_bases_lost_three_tier_triage(self) -> None:
        g_mf = extract_map_graph(
            generate_procedural_vanilla_map(seed=6060, theme_id=THEME_VO, player_count=2, multi_faction=True, grid_n=128)
        )
        with tempfile.TemporaryDirectory() as td:
            npz_path = Path(td) / "mf.npz"
            pack_graphs_to_npz([g_mf], npz_path)
            pool = PersonaTeammatePool(device="cpu")
            env = BatchVanillaCoopEnv(
                npz_path,
                batch_size=8,
                device="cpu",
                coop_interference=True,
                encroachment_scale=1.2,
                all_bases_lost_rule=True,
                teammate_pool=pool,
                fixed_ally_persona=PERSONA_LAND_GRABBER,
                seed=77,
            )
            env.reset()
            self.assertTrue(bool(env.has_ally_cc.all().item()))
            self.assertTrue(bool(env.reg_human_voronoi.any().item()))

            # Verify AI civil/mining target masks are strictly False inside `reg_human_voronoi` even if controlled
            env.reg_controlled |= env.reg_valid
            env.reg_explored.fill_(1.0)
            env.reg_zombies.zero_()
            env.stock[:, 0] = 2000.0
            env.stock[:, 1] = 100.0
            env.workers_free.fill_(20.0)
            env.food_free.fill_(60.0)
            env.energy_free.fill_(60.0)
            obs = env.observe()
            vor = env.reg_human_voronoi
            self.assertFalse(bool((obs.target_mask[:, ACT_EXPAND_HOUSING, :MAX_REGIONS] & vor).any().item()))
            self.assertFalse(bool((obs.target_mask[:, ACT_BUILD_IRON, :MAX_REGIONS] & vor).any().item()))

            # Tier-2 Collapse -> `AllBasesLost` Exile (not Game Over!) -> Suicidal rush punished -> Heavy army Tier-3 Revival!
            env.ally_threat_btk.fill_(550.0)
            env.ally_def_btk.fill_(10.0)
            env.ally_army_btk.fill_(5.0)
            env.ally_cc_hp.fill_(0.02)
            wait_act = torch.full((env.B,), 2, dtype=torch.long)
            env.step(wait_act, env.home_reg)
            self.assertTrue(bool(env.ally_exiled.all().item()))
            self.assertFalse(bool(env.done.any().item()))

            # Weak squad suicidal dispatch (`6` rangers vs `~300+` ruin BTK) suffers heavy loss and fails revival
            env.army.zero_()
            env.army[:, 0] = 6.0
            obs = env.observe()
            ally_t = obs.target_mask[:, ACT_DISPATCH_SQUAD_TO_ALLY].float().argmax(dim=-1)
            env.step(torch.full((env.B,), ACT_DISPATCH_SQUAD_TO_ALLY, dtype=torch.long), ally_t)
            self.assertTrue(bool(env.ally_exiled.all().item()))
            self.assertLess(float(env.army[:, 0].mean().item()), 4.5)

            # Heavy late-game army (`20` Snipers + `8` Thanatos) counter-pushes and revives fallen CC + sends Rebuild Grant!
            env.army[:, 2] = 20.0
            env.army[:, 3] = 8.0
            obs = env.observe()
            ally_t = obs.target_mask[:, ACT_DISPATCH_SQUAD_TO_ALLY].float().argmax(dim=-1)
            env.step(torch.full((env.B,), ACT_DISPATCH_SQUAD_TO_ALLY, dtype=torch.long), ally_t)
            self.assertFalse(bool(env.ally_exiled.any().item()))
            self.assertGreaterEqual(float(env.ally_revivals.min().item()), 1.0)
            self.assertTrue(bool(env.ally_revived_need_grant.all().item()))

            env.stock[:, 0] = 1200.0
            obs = env.observe()
            self.assertTrue(bool(obs.action_mask[:, ACT_TRANSFER_SURPLUS_TO_ALLY].all().item()))
            env.step(torch.full((env.B,), ACT_TRANSFER_SURPLUS_TO_ALLY, dtype=torch.long), env.home_reg)
            self.assertFalse(bool(env.ally_revived_need_grant.any().item()))

    def test_vanilla_combat_overkill_special_infected_and_retreat_pursuit(self) -> None:
        g = extract_map_graph(generate_procedural_vanilla_map(seed=7070, theme_id=THEME_VO, grid_n=128))
        with tempfile.TemporaryDirectory() as td:
            npz_path = Path(td) / "combat.npz"
            pack_graphs_to_npz([g], npz_path)
            env = BatchVanillaCoopEnv(
                npz_path, batch_size=4, device="cpu", domain_rand_scale=0.0, strictness_level=1.0, coop_interference=False, seed=33
            )
            env.reset()
            b_idx = torch.arange(env.B)
            hr = env.home_reg

            # 1. Garrisoning a chokepoint repeatedly must NEVER duplicate phantom static tower DPS!
            env.reg_explored.fill_(1.0)
            obs = env.observe()
            chk_id = obs.target_mask[:, ACT_GARRISON_CHOKEPOINT, MAX_REGIONS:].float().argmax(dim=-1)
            for _ in range(4):
                env.step(torch.full((env.B,), ACT_GARRISON_CHOKEPOINT, dtype=torch.long), chk_id + MAX_REGIONS)
            self.assertEqual(float(env.chk_single_dps.max().item()), 0.0)
            self.assertEqual(float(env.chk_aoe_dps.max().item()), 0.0)

            # 2. Sniper Overkill Cap vs Thanatos+ShockTower AOE on a 1,100-BTK flood wave:
            # Batch 0: 25 pure Snipers + 0 AOE behind Tier-2 wall (2,400 focal HP) -> overrun due to 1.50/h overkill cap!
            # Batch 1: 8 Snipers + 8 Thanatos + 1 ShockTower (24/h AOE) behind Tier-2 wall -> holds with 0 breach!
            env.chk_wall_tier[b_idx, chk_id] = 2.0
            env.chk_wall_max_hp[b_idx, chk_id] = 2400.0
            env.chk_wall_hp[b_idx, chk_id] = 2400.0
            env.garrisoned_chk.copy_(chk_id)
            env.wave_index.fill_(2)

            env.army.zero_()
            env.army[0, 2] = 25.0  # 25 Snipers, 0 AOE
            env.army[1, 2] = 8.0   # 8 Snipers + 8 Thanatos + 1 ShockTower
            env.army[1, 3] = 8.0
            env.chk_aoe_dps[1, chk_id[1]] = 24.0

            sub = torch.tensor([0, 1], dtype=torch.long)
            env._adjudicate_chokepoint_clash(
                sub,
                chk_id[sub],
                torch.tensor([1100.0, 1100.0]),
                clash_hours=8.0,
                is_mutant_rush=False,
                is_final_swarm=False,
                army_split_mul=torch.ones(2),
            )
            self.assertEqual(float(env.chk_wall_tier[0, chk_id[0]].item()), 0.0)  # Pure Snipers breached!
            self.assertEqual(float(env.chk_wall_tier[1, chk_id[1]].item()), 2.0)  # Combined-arms AOE+Sniper held!

            # 3. Relative-speed retreat pursuit:
            # Batch 2: 6 Rangers (`4.0/s`) retreating from Runners (`2.9/s`) -> 0 pursuit loss!
            # Batch 3: 6 Snipers (`1.8/s`) retreating from Mutant (`6.0/s`) + Harpies (`5.0/s`) -> real pursuit casualties!
            wild_r = ((hr + 1) % 6)
            env.army[2] = torch.tensor([6.0, 0.0, 0.0, 0.0])
            env.army[3] = torch.tensor([0.0, 0.0, 6.0, 0.0])
            env.squad_loc_reg[2] = wild_r[2]
            env.squad_loc_reg[3] = wild_r[3]
            env.active_clear_reg[2] = wild_r[2]
            env.active_clear_reg[3] = wild_r[3]
            env.squad_transit_h.zero_()
            env.reg_zombies.zero_()
            env.reg_mutants.zero_()
            env.reg_giants.zero_()
            env.reg_zombies[2, wild_r[2], 1] = 15.0  # Runners (2.9/s < Ranger 4.0/s)
            env.reg_mutants[3, wild_r[3]] = 1.0      # Mutant (6.0/s >> Sniper 1.8/s)
            env.reg_zombies[3, wild_r[3], 5] = 8.0   # Harpies (5.0/s >> Sniper 1.8/s)

            act = torch.full((env.B,), 2, dtype=torch.long)
            act[2] = ACT_RETREAT_SILENCE
            act[3] = ACT_RETREAT_SILENCE
            env.step(act, hr)
            self.assertEqual(float(env.army[2, 0].item()), 6.0)
            self.assertLess(float(env.army[3, 2].item()), 5.0)

            # 4. Exact Vanilla Mayor Thresholds (`30 -> 200 -> 600 -> 1200`)
            self.assertEqual(list(env.mayor_thresholds.tolist()), [30.0, 200.0, 600.0, 1200.0])

    def test_v5_real_wood_tesla_grid_and_prefarm_cap(self) -> None:
        g = extract_map_graph(generate_procedural_vanilla_map(seed=8080, theme_id=THEME_VO, grid_n=128))
        with tempfile.TemporaryDirectory() as td:
            npz_path = Path(td) / "v5.npz"
            pack_graphs_to_npz([g], npz_path)
            env = BatchVanillaCoopEnv(
                npz_path, batch_size=4, device="cpu", domain_rand_scale=0.0, strictness_level=1.0, coop_interference=False, seed=55
            )
            env.reset()
            b_idx = torch.arange(env.B)
            hr = env.home_reg

            # 1. Exact Vanilla CC start (`100G, 20W, 10Col, 5Wkr, 19F, 30E`) & 45% CC power coverage (`R[:, :, 5] == 0.45`)!
            obs0 = env.observe()
            self.assertAlmostEqual(float(env.stock[0, 0].item()), 100.0, places=2)
            self.assertAlmostEqual(float(env.energy_free[0].item()), 30.0, places=2)
            self.assertAlmostEqual(float(obs0.region_feat[0, hr[0], 5].item()), 0.45, places=3)

            # 2. Exact Vanilla Tent cost (`30G, 0W, 4F, 1E`): placing Tents deducts 1E each & 0W!
            env.stock[:, 0] = 300.0
            env.stock[:, 1] = 20.0
            env.food_free.fill_(16.0)   # 16F / 4F = 4 tents (`+16 col -> 26 < 30`, keeps Mayor #1 popup out of step 3)
            env.energy_free.fill_(20.0)
            env.step(torch.full((env.B,), ACT_EXPAND_HOUSING, dtype=torch.long), hr)
            # 4 tents placed -> 0W deducted (`20W`) and exact 4E deducted (`20 -> 16`)!
            self.assertAlmostEqual(float(env.stock[0, 1].item()), 20.0, places=2)
            self.assertAlmostEqual(float(env.energy_free[0].item()), 16.0, places=2)

            # 3. When `home_stone_needs_tesla=True`, Stone Quarry AND Chokepoint Fortify are blocked at cov=0.45
            # until explicit `ACT_EXPAND_TESLA` (`200G, 10W, 6h`) completes and raises `reg_power_cov` to `0.90`!
            env.home_stone_needs_tesla.fill_(True)
            env.reg_static[b_idx, hr, 4] = 3.0  # Ensure Stone deposits exist in home_reg
            env.reg_explored.fill_(1.0)
            env.stock[:, 0] = 600.0
            env.stock[:, 1] = 40.0
            env.workers_free.fill_(12.0)
            env.energy_free.fill_(20.0)
            obs_pre = env.observe()
            self.assertFalse(bool(obs_pre.target_mask[b_idx, ACT_BUILD_STONE, hr].any().item()))
            self.assertFalse(bool(obs_pre.action_mask[:, ACT_FORTIFY_CHOKEPOINT].any().item()))
            self.assertTrue(bool(obs_pre.target_mask[b_idx, ACT_EXPAND_TESLA, hr].all().item()))

            # Execute `ACT_EXPAND_TESLA` (`200G, 10W, 11.2h`) + wait 2 steps (4+4=8h still pending, 12h >= 11.2h complete!)
            env.step(torch.full((env.B,), ACT_EXPAND_TESLA, dtype=torch.long), hr)
            self.assertAlmostEqual(float(env.stock[0, 1].item()), 30.0, places=2)
            env.step(torch.full((env.B,), 2, dtype=torch.long), hr)
            self.assertAlmostEqual(float(env.reg_power_cov[0, hr[0]].item()), 0.45, places=3)
            self.assertAlmostEqual(float(env.building_upkeep_8h[0].item()), 0.0, places=2)
            env.step(torch.full((env.B,), 2, dtype=torch.long), hr)
            self.assertAlmostEqual(float(env.reg_power_cov[0, hr[0]].item()), 0.90, places=3)
            self.assertAlmostEqual(float(env.building_upkeep_8h[0].item()), 4.0, places=2)

            env.stock[:, 0] = 350.0
            env.stock[:, 1] = 35.0
            env.energy_free.fill_(0.0)  # Early WoodWall+Gate (`def_tech=0`) needs 110G + 28W + 0 Energy!
            obs_post = env.observe()
            self.assertTrue(bool(obs_post.action_mask[:, ACT_FORTIFY_CHOKEPOINT].all().item()))
            env.energy_free.fill_(10.0)
            obs_post2 = env.observe()
            self.assertTrue(bool(obs_post2.target_mask[b_idx, ACT_BUILD_STONE, hr].all().item()))

            # 4. Pre-Farm Food Cap (`econ_tech == 0`): caps Hunter/Fisherman huts cleanly until `TechFarms` unlocks!
            env.econ_tech.zero_()
            env.reg_static[b_idx, hr, 3] = 8.0
            env.reg_food_built[b_idx, hr] = 5.0  # Already at max pre-Farm cap (`ceil(5 * 0.9) = 5`)
            obs_prefarm = env.observe()
            self.assertFalse(bool(obs_prefarm.target_mask[b_idx, ACT_BUILD_FOOD, hr].any().item()))
            env.econ_tech.fill_(1)  # `TechFarms` unlocked!
            obs_farm = env.observe()
            self.assertTrue(bool(obs_farm.target_mask[b_idx, ACT_BUILD_FOOD, hr].all().item()))

    def test_v8_wave_stage_curriculum_and_milestone_shaping(self) -> None:
        g = extract_map_graph(generate_procedural_vanilla_map(seed=9090, theme_id=THEME_VO, grid_n=128))
        with tempfile.TemporaryDirectory() as td:
            npz_path = Path(td) / "v8.npz"
            pack_graphs_to_npz([g], npz_path)
            env = BatchVanillaCoopEnv(
                npz_path, batch_size=32, device="cpu", domain_rand_scale=0.0, strictness_level=1.0, coop_interference=False, seed=88
            )
            env.set_wave_stage(1, lookahead_prob=0.15, fullmatch_prob=0.50, milestone_shaping=True, pure_outcome_rewards=True)
            env.reset()

            # 1. Verify v10 3-stage curriculum: ~50% full-match (`0`), ~35% Stage-1 (`W2`), ~15% Stage-2 lookahead (`W6`),
            #    skipping trivial Wave 1 and easy Day 30-40 Wave 3-4 lull!
            n_full = int((env.ep_target_waves == 0).sum().item())
            n_s1 = int((env.ep_target_waves == 2).sum().item())
            n_s2 = int((env.ep_target_waves == 6).sum().item())
            self.assertGreater(n_full, 6)
            self.assertGreater(n_s1, 3)
            self.assertEqual(int((env.ep_target_waves == 3).sum().item()), 0, "Wave 3 must be skipped!")
            self.assertEqual(n_full + n_s1 + n_s2, 32)

            # 1b. Verify `pure_outcome_rewards=True` uses unit-type-neutral gold-equivalent army value,
            #     never penalizes `_compute_econ_pace` for unit upkeep, shifts weight toward army in late game,
            #     and keeps army strictly reversible (NOT locked in monotone HWM).
            env.army.zero_()
            env.colonists.fill_(600.0)
            env.housing_gold_8h.fill_(2200.0)
            env.building_upkeep_8h.zero_()
            env.max_hours.fill_(1920)
            env.hour.fill_(1632)  # p = 0.85 (late game)
            env.army[0, 3] = 10.0                  # 10 Heavy * 1300G = 13,000G
            env.army[1, 2] = 13000.0 / 360.0       # ~36.11 Snipers * 360G = 13,000G (exact same objective cost!)
            env.army[2, :] = 0.0                   # 0G army
            env.stage_milestone_hwm.zero_()
            pace_up = env._compute_econ_pace()
            self.assertAlmostEqual(float(pace_up[0].item()), float(pace_up[2].item()), places=4)
            pot_late = env._compute_shaping_potential()
            self.assertAlmostEqual(float(pot_late[0].item()), float(pot_late[1].item()), places=3)
            gain_late = float(pot_late[0].item()) - float(pot_late[2].item())
            self.assertGreater(gain_late, 0.0)
            # Losing army immediately drops potential back to no-army level (reversible -> zero suicide-churn farming)
            env.army[0, 3] = 0.0
            pot_after_loss = env._compute_shaping_potential()
            self.assertAlmostEqual(float(pot_after_loss[0].item()), float(pot_late[2].item()), places=4)
            # Same army value delta is much smaller early game (p = 0.15) than late game (p = 0.85)
            env.army[0, 3] = 10.0
            env.hour.fill_(288)
            env.stage_milestone_hwm.zero_()
            pot_early = env._compute_shaping_potential()
            gain_early = float(pot_early[0].item()) - float(pot_early[2].item())
            self.assertGreater(gain_late, gain_early * 3.0)
            env.army.zero_()
            env.stage_milestone_hwm.zero_()

            # 2. Higher colonists & net gold at same progress strictly raise `_compute_econ_pace` and potential
            env.hour.fill_(360)  # Day 15
            env.colonists[0] = 90.0
            env.housing_gold_8h[0] = 100.0
            env.colonists[1] = 280.0
            env.housing_gold_8h[1] = 520.0
            pace = env._compute_econ_pace()
            self.assertGreater(float(pace[1].item()), float(pace[0].item()) * 1.5)
            pot = env._compute_shaping_potential()
            self.assertGreater(float(pot[1].item()), float(pot[0].item()) * 1.5)

            # 3. Stage-1 (Wave 2) arenas settle as `done=True, won=True, truncated=True` 24h after surviving Wave 2,
            #    receiving NO fake +10k victory bonus and preserving `prev_potential` for PPO critic bootstrapping!
            env.set_wave_stage(1, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=True, pure_outcome_rewards=True)
            env.reset()
            env.army[:, 0] = 60.0  # Strong enough to survive Wave 2 cleanly
            env.wave_index.fill_(1)
            env.hour.copy_(env.next_wave_hour - 4)
            env.prev_potential.copy_(env._compute_shaping_potential())
            env.prev_raw_score.copy_(env._compute_rl_official_raw_score())
            hr = env.home_reg
            settled = False
            for _ in range(12):  # 12 * 4h = 48h -> crosses Wave 2 + 24h settle buffer!
                _obs, rew_st, done, info_st = env.step(torch.full((env.B,), 2, dtype=torch.long), hr)
                if done.all():
                    settled = True
                    self.assertTrue(bool(env.won.all().item()))
                    self.assertTrue(bool(info_st["truncated"].all().item()))
                    self.assertTrue(bool((env.hour < env.max_hours).all().item()))
                    self.assertLess(float(rew_st.max().item()), 1.0, "Truncated stage exit must NOT emit fake +10k win bonus!")
                    self.assertGreater(float(env.prev_potential.min().item()), 0.0, "Truncated exit must keep Phi(s') for bootstrap!")
                    break
            self.assertTrue(settled, "Stage 1 arenas must cleanly settle 24h after Wave 2 without running to Day 80!")

            # 3b. Verify exact decompiled `ZXRandomLevelParams.ScoreFactor`, `compute_official_vanilla_score()`,
            #     no early-suicide exploit, infection deduction, military infra capital, and true-terminal Phi zeroing.
            from tab_ai_prep.vanilla_zxrules import THEME_SCORE_FACTORS
            expected_max_sf = {1: 5.2, 2: 5.9, 3: 7.0, 4: 8.0, 5: 4.1, 6: 9.0}
            for tid, exp_sf in expected_max_sf.items():
                got_sf = float(env._compute_vanilla_score_factor(
                    torch.tensor([THEME_SCORE_FACTORS[tid]]), torch.tensor([1.5]), torch.tensor([0.8])
                ).item())
                self.assertAlmostEqual(got_sf, exp_sf, places=2, msg=f"theme {tid} max ScoreFactor mismatch")

            env.set_wave_stage(0, milestone_shaping=True, pure_outcome_rewards=True)
            env.reset()
            env.score_factor.fill_(2.0)
            env.max_hours.fill_(1920)
            env.hour.fill_(1920)
            env.colonists.fill_(2000.0)
            env.peak_colonists.fill_(3000.0)
            env.killed_btk.fill_(30000.0)  # est_kills = 20,100 -> /100 = 201
            env.colonists_infected.fill_(0.0)
            env.units_lost.fill_(0.0)
            env.telescope_done.fill_(False)
            env.won.fill_(False)
            env.truncated.fill_(False)
            # env[0]: clean full win with 2000 surviving col + Telescope (+1000)
            env.won[0] = True
            env.telescope_done[0] = True
            # env[1]: messy full win with 600 infected (clamped to 0) & 200 dead
            env.won[1] = True
            env.colonists_infected[1] = 600.0
            env.units_lost[1] = 200.0
            # env[2]: defeat at 100% prog (uses peak_colonists=3000 in vanilla scoreboard)
            env.won[2] = False
            sc = env.compute_official_vanilla_score()
            est_k = 30000.0 * 0.67
            exp0 = round(2.0 * ((1000.0 + 500.0 + 500.0 + 2000.0 / 20.0 + est_k / 100.0) * 10.0 + 1000.0))
            exp1 = round(2.0 * ((1000.0 + 0.0 + 300.0 + 2000.0 / 20.0 + est_k / 100.0) * 10.0))
            exp2 = round(2.0 * ((100.0 + 3000.0 / 20.0 + est_k / 100.0) * 10.0))
            self.assertAlmostEqual(float(sc[0].item()), exp0, delta=2.0)
            self.assertAlmostEqual(float(sc[1].item()), exp1, delta=2.0)
            self.assertAlmostEqual(float(sc[2].item()), exp2, delta=2.0)

            # RL raw score: D60 infected > D14 early (no early-suicide), D60 clean > D60 infected, win >> D79 loss
            env.won.fill_(False)
            env.killed_btk.fill_(0.0)
            env.telescope_done.fill_(False)
            env.hour[0], env.colonists[0], env.colonists_infected[0] = 336, 80.0, 10.0      # D14 early
            env.hour[1], env.colonists[1], env.colonists_infected[1] = 1440, 400.0, 1200.0  # D60 heavily infected
            env.hour[2], env.colonists[2], env.colonists_infected[2] = 1440, 1200.0, 50.0   # D60 clean
            env.hour[3], env.colonists[3], env.colonists_infected[3] = 1896, 1500.0, 200.0  # D79 loss
            env.hour[4], env.colonists[4], env.colonists_infected[4] = 1920, 1500.0, 200.0  # D80 win
            env.won[4] = True
            rl_sc = env._compute_rl_official_raw_score()
            self.assertGreater(float(rl_sc[1].item()), float(rl_sc[0].item()))
            self.assertGreater(float(rl_sc[2].item()), float(rl_sc[1].item()))
            self.assertGreater(float(rl_sc[4].item()), float(rl_sc[3].item()) * 4.0)

            # Military infra capital (Foundry + OilPlatform + Barracks + pending) boosts `_army_and_defense_value()`
            env.reset()
            env.hour.fill_(1440)
            env.colonists.fill_(1000.0)
            env.housing_gold_8h.fill_(2000.0)
            env.facility_tier[0] = 0
            env.facility_tier[1] = 3
            env.reg_oil_built[1, 0] = 2.0
            env.barracks_count[1] = 3.0
            _, _, inf_v = env._army_and_defense_value()
            self.assertAlmostEqual(float(inf_v[1].item() - inf_v[0].item()), 7950.0 + 3800.0 + 2850.0, places=1)
            pot_inf = env._compute_shaping_potential()
            self.assertGreater(float(pot_inf[1].item()), float(pot_inf[0].item()))

            # True terminal states (`lost` / `survived`) strictly zero `prev_potential`
            env.reset()
            env.max_hours.fill_(1920)
            env.hour.fill_(1916)
            env.colonists.fill_(1500.0)
            env.housing_gold_8h.fill_(2200.0)
            env.next_wave_hour.fill_(99999)
            env.reg_zombies.zero_()
            env.reg_mutants.zero_()
            env.reg_giants.zero_()
            env.reg_controlled[:] = True
            env.chk_wall_tier[:] = 2.0
            env.chk_wall_hp[:] = 2400.0
            env.cc_hp.fill_(1.0)
            env.cc_hp[0] = 0.0  # defeat
            env.prev_potential.copy_(env._compute_shaping_potential())
            env.prev_raw_score.copy_(env._compute_rl_official_raw_score())
            _, rew_term, done_term, info_term = env.step(torch.full((env.B,), 2, dtype=torch.long), env.home_reg)
            self.assertTrue(bool(done_term.all().item()))
            self.assertFalse(bool(env.won[0].item()))
            self.assertTrue(bool(env.won[1].item()))
            self.assertFalse(bool(info_term["truncated"].any().item()))
            self.assertEqual(float(env.prev_potential[0].item()), 0.0)
            self.assertEqual(float(env.prev_potential[1].item()), 0.0)
            self.assertGreater(float(rew_term[1].item()), float(rew_term[0].item()) + 4.0)

            # 4. Verify v9 `def_tech` fortify tier cap (def_tech=0 caps at tier 1.0) & `E<4 & W<20 & 0 sawmill` soft-lock penalty
            env.set_wave_stage(0, milestone_shaping=False, pure_outcome_rewards=True)
            env.reset()
            env.stock[:, 0] = 2000.0
            env.stock[:, 1] = 40.0
            env.energy_free[:] = 30.0
            env.reg_controlled[:] = True
            env.reg_explored[:] = 1.0
            env.reg_power_cov[:] = 1.0
            env.def_tech[:] = 0
            env.chk_wall_tier[:] = 1.0  # Already wood-walled!
            obs_f0 = env.observe()
            self.assertFalse(bool(obs_f0.action_mask[0, 22].item()), "def_tech=0 must not allow fortifying beyond tier 1.0!")
            env.def_tech[:] = 1  # TechBallista unlocked -> tier 2.0 legal!
            obs_f1 = env.observe()
            self.assertTrue(bool(obs_f1.action_mask[0, 22].item()))

            env.reg_wood_built[:] = 0.0
            env.q_rem_h[:] = 0.0
            env.stock[:, 1] = 0.0
            env.energy_free[0] = 1.0   # Soft-locked! (< 4E, < 20W, 0 sawmills)
            env.energy_free[1:] = 20.0  # Healthy!
            env.prev_potential.copy_(env._compute_shaping_potential())
            env.prev_raw_score.copy_(env._compute_rl_official_raw_score())
            _, rew_sl, _, _ = env.step(torch.full((env.B,), 2, dtype=torch.long), env.home_reg)
            self.assertLess(float(rew_sl[0].item()), float(rew_sl[1].item()) - 0.04)

            # 5. Exact 200G / 11.2h vanilla economy tick (`CResourceGenerator = 28000ms`) & Stage-1 econ sprint reward
            from tab_ai_prep.vanilla_zxrules import CC_GOLD_INCOME_8H, ECON_TICK_HOURS
            self.assertAlmostEqual(CC_GOLD_INCOME_8H, 200.0, places=2)
            self.assertAlmostEqual(ECON_TICK_HOURS, 11.2, places=2)
            env.set_wave_stage(1, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=True, pure_outcome_rewards=False, stage1_econ_focus=True)
            env.reset()
            env.next_wave_hour.fill_(99999)
            env.reg_zombies.zero_()
            env.reg_mutants.zero_()
            env.reg_giants.zero_()
            env.reg_controlled[:] = True
            # Verify no tick at 8h, exact +193G tick (`200 - 4*1 - 1*3`) at 12h (crossing 11.2h)
            env.step(torch.full((env.B,), 2, dtype=torch.long), env.home_reg)  # 4h
            env.step(torch.full((env.B,), 2, dtype=torch.long), env.home_reg)  # 8h
            self.assertAlmostEqual(float(env.stock[0, 0].item()), 100.0, places=1)
            env.step(torch.full((env.B,), 2, dtype=torch.long), env.home_reg)  # 12h >= 11.2h
            self.assertAlmostEqual(float(env.stock[0, 0].item()), 293.0, places=1)
            # Stage-1 true terminal at Wave 2 + 24h: truncated=False, boom win >> slow win >> defeat
            env.reset()
            env.next_wave_hour.fill_(99999)
            env.reg_zombies.zero_()
            env.reg_controlled[:] = True
            env.dur_scale.fill_(1.0)
            env.wave_index.fill_(2)
            env.stage_clear_hour.fill_(200)
            env.hour.fill_(196)
            env.cc_hp[0] = 0.0  # defeat
            env.colonists[1], env.housing_gold_8h[1] = 80.0, 120.0   # slow win
            env.colonists[2], env.housing_gold_8h[2] = 450.0, 650.0  # boom win
            env.prev_s1_econ.copy_(env._compute_stage1_econ_score())
            _, r_s1, d_s1, inf_s1 = env.step(torch.full((env.B,), 2, dtype=torch.long), env.home_reg)
            self.assertTrue(bool(d_s1[:3].all().item()))
            self.assertFalse(bool(inf_s1["truncated"][:3].any().item()), "stage1_econ_focus must be true terminal (no truncation)!")
            self.assertGreater(float(r_s1[2].item()), float(r_s1[1].item()) + 2.0)
            self.assertGreater(float(r_s1[1].item()), float(r_s1[0].item()) + 4.0)

    def test_v10_full_vanilla_zxrules_ledger_parity(self) -> None:
        from tab_ai_prep.map_schema import THEME_BR
        from tab_ai_prep.surrogate_env import (
            ACT_BUILD_MILITARY_PROD,
            ACT_BUILD_TECH_FACILITY,
            ACT_BUILD_VISION_TOWER,
            ACT_RESEARCH_ECON_TECH,
            ACT_TRAIN_HEAVY_AOE,
            ACT_TRAIN_RANGER,
            ACT_TRAIN_SOLDIER,
        )
        g = extract_map_graph(generate_procedural_vanilla_map(seed=9191, theme_id=THEME_VO, grid_n=128))
        with tempfile.TemporaryDirectory() as td:
            npz_path = Path(td) / "v10p.npz"
            pack_graphs_to_npz([g], npz_path)
            env = BatchVanillaCoopEnv(
                npz_path, batch_size=2, device="cpu", domain_rand_scale=0.0, strictness_level=1.0, coop_interference=False, seed=7
            )
            env.reset()
            b_idx = torch.arange(env.B)
            hr = env.home_reg
            env.next_wave_hour.fill_(99999)
            env.reg_zombies.zero_()
            env.reg_mutants.zero_()
            env.reg_giants.zero_()
            env.reg_controlled[:] = True
            env.reg_explored.fill_(1.0)

            # 1. Exact upgrade delta costs (`90G/12W` Tent->Cottage, `180G/0W/10S` Cottage->StoneHouse)
            env.econ_tech.fill_(2)
            env.reg_tents[b_idx, hr] = 1.0
            env.reg_houses[b_idx, hr] = 1.0
            env.stock[:, 0] = 100.0
            env.stock[:, 1] = 20.0
            env.food_free.fill_(20.0)
            env.energy_free.fill_(20.0)
            self.assertTrue(bool(env.observe().target_mask[b_idx, ACT_EXPAND_HOUSING, hr].all().item()))
            env.step(torch.full((env.B,), ACT_EXPAND_HOUSING, dtype=torch.long), hr)
            self.assertAlmostEqual(float(env.stock[0, 0].item()), 10.0, places=2)  # 100 - 90
            self.assertAlmostEqual(float(env.stock[0, 1].item()), 8.0, places=2)   # 20 - 12

            env.econ_tech.fill_(4)
            env.reg_cottages[b_idx, hr] = 1.0
            env.stock[:, 0] = 200.0
            env.stock[:, 1] = 0.0
            env.stock[:, 2] = 10.0
            env.step(torch.full((env.B,), ACT_EXPAND_HOUSING, dtype=torch.long), hr)
            self.assertAlmostEqual(float(env.stock[0, 0].item()), 20.0, places=2)  # 200 - 180
            self.assertAlmostEqual(float(env.stock[0, 2].item()), 0.0, places=2)

            # 2. MillWood strictly requires 4 workers (no 1-worker bypass even when energy=0)
            env.reset()
            env.next_wave_hour.fill_(99999)
            env.stock[:, 0] = 500.0
            env.stock[:, 1] = 50.0
            env.energy_free.fill_(0.0)
            env.workers_free.fill_(3.0)
            self.assertFalse(bool(env.observe().action_mask[:, ACT_BUILD_POWER].any().item()))
            env.workers_free.fill_(4.0)
            self.assertTrue(bool(env.observe().action_mask[:, ACT_BUILD_POWER].all().item()))

            # 3. WareHouse adds +50/+2000G storage ONLY (econ_tech & WoodWorkshop do NOT!)
            env.strictness = 0.0
            env.reset()
            env.next_wave_hour.fill_(99999)
            env.facility_tier.fill_(1)
            env.stock[:, 0] = 2000.0
            env.stock[:, 1] = 50.0
            env.stock[:, 2] = 50.0
            env.workers_free.fill_(60.0)
            env.energy_free.fill_(60.0)
            env.step(torch.full((env.B,), ACT_RESEARCH_ECON_TECH, dtype=torch.long), hr)
            self.assertAlmostEqual(float(env.storage_cap[0].item()), 50.0, places=2)
            self.assertAlmostEqual(float(env.gold_cap[0].item()), 2000.0, places=2)
            # StoneWorkshop (ft 1->2), still 50/2000G
            env.step(torch.full((env.B,), ACT_BUILD_TECH_FACILITY, dtype=torch.long), hr)
            self.assertEqual(int(env.facility_tier[0].item()), 2)
            self.assertAlmostEqual(float(env.gold_cap[0].item()), 2000.0, places=2)
            # WareHouse (ft==2, wh==0 -> wh=1, 100/4000G)
            env.stock[:, 0] = 1000.0
            env.stock[:, 1] = 50.0
            env.stock[:, 2] = 50.0
            env.step(torch.full((env.B,), ACT_BUILD_TECH_FACILITY, dtype=torch.long), hr)
            self.assertEqual(int(env.warehouse_count[0].item()), 1)
            self.assertAlmostEqual(float(env.storage_cap[0].item()), 100.0, places=2)
            self.assertAlmostEqual(float(env.gold_cap[0].item()), 4000.0, places=2)

            # 4. Sequential barracks training (1 barracks splitting rate across 2 unit types = 0.5h/h each)
            env.strictness = 1.0
            env.reset()
            env.next_wave_hour.fill_(99999)
            env.barracks_count.fill_(1.0)
            env.train_queued[:, 0] = 2.0
            env.train_queued[:, 1] = 2.0
            env.step(torch.full((env.B,), 2, dtype=torch.long), hr)  # 4h
            self.assertAlmostEqual(float(env.train_prog_h[0, 0].item()), 2.0, places=2)
            self.assertAlmostEqual(float(env.train_prog_h[0, 1].item()), 2.0, places=2)

            # 5. PowerPlant -10 wood upkeep on completion & LookoutTower 10W/1Wk/0G upkeep
            env.strictness = 0.0
            env.reset()
            env.next_wave_hour.fill_(99999)
            env.econ_tech.fill_(3)
            env.stock[:, 0] = 1500.0
            env.stock[:, 1] = 100.0
            env.stock[:, 2] = 100.0
            env.workers_free.fill_(20.0)
            env.step(torch.full((env.B,), ACT_BUILD_POWER, dtype=torch.long), hr)
            self.assertAlmostEqual(float(env.building_upkeep_8h[0].item()), 40.0, places=2)
            self.assertAlmostEqual(float(env.building_wood_upkeep_8h[0].item()), 10.0, places=2)
            env.reg_explored.fill_(0.0)
            env.reg_explored[b_idx, hr] = 1.0
            w_before, wk_before = float(env.stock[0, 1].item()), float(env.workers_free[0].item())
            env.step(torch.full((env.B,), ACT_BUILD_VISION_TOWER, dtype=torch.long), hr)
            self.assertAlmostEqual(float(env.stock[0, 1].item()), w_before - 10.0, places=2)
            self.assertAlmostEqual(float(env.workers_free[0].item()), wk_before - 1.0, places=2)
            self.assertAlmostEqual(float(env.building_upkeep_8h[0].item()), 40.0, places=2)

            # 6. Heavy AOE requires AdvancedUnitCenter AND OilProduction >= 1.0
            env.facility_tier.fill_(3)
            env.unit_tech.fill_(2)
            env.barracks_count.fill_(2.0)
            env.eng_center_count.zero_()
            env.stock[:, 0] = 4000.0
            env.stock[:, 3] = 50.0
            env.stock[:, 4] = 50.0
            env.workers_free.fill_(50.0)
            env.food_free.fill_(20.0)
            env.res_income_8h[:, 3] = 10.0
            self.assertFalse(bool(env.observe().action_mask[:, ACT_TRAIN_HEAVY_AOE].any().item()))
            env.eng_center_count.fill_(1.0)
            env.res_income_8h[:, 3] = 0.0
            self.assertFalse(bool(env.observe().action_mask[:, ACT_TRAIN_HEAVY_AOE].any().item()))
            env.res_income_8h[:, 3] = 1.0
            self.assertTrue(bool(env.observe().action_mask[:, ACT_TRAIN_HEAVY_AOE].all().item()))

    def test_v12_stage12_stray_leak_and_wave_defense_tests(self) -> None:
        g = extract_map_graph(generate_procedural_vanilla_map(seed=9191, theme_id=THEME_VO, grid_n=128))
        with tempfile.TemporaryDirectory() as td:
            npz_path = Path(td) / "v12.npz"
            pack_graphs_to_npz([g], npz_path)
            env = BatchVanillaCoopEnv(
                npz_path, batch_size=64, device="cpu", domain_rand_scale=0.0, strictness_level=1.0, coop_interference=False, seed=123,
                spatial_zombie_sim=False,
            )
            env.set_wave_stage(
                2, lookahead_prob=0.0, fullmatch_prob=0.15, milestone_shaping=True,
                pure_outcome_rewards=False, econ_focus_stage=2, stage1_mix_prob=0.35,
            )
            env.reset()

            # 1. Mix contains Stage 1 (W2), Stage 2 (W6), and full-match (0) anchors
            n_s1 = int((env.ep_target_waves == 2).sum().item())
            n_s2 = int((env.ep_target_waves == 6).sum().item())
            n_fm = int((env.ep_target_waves == 0).sum().item())
            self.assertGreater(n_s1, 8)
            self.assertGreater(n_s2, 12)
            self.assertEqual(n_s1 + n_s2 + n_fm, 64)

            # 2. Honest 48h wave-direction warning: masked outside 48h, revealed inside 48h
            env.hour.copy_(env.next_wave_hour - 100)
            obs_far = env.observe()
            self.assertAlmostEqual(float(obs_far.global_feat[:, 8:10].abs().max().item()), 0.0, places=5)
            env.hour.copy_(env.next_wave_hour - 24)
            obs_near = env.observe()
            self.assertGreater(float(obs_near.global_feat[:, 8:10].norm(dim=1).min().item()), 0.95)

            # 3. Stray sneak-attack hits unwalled uncovered open flanks (even with 10 Rangers if many open chokes / wave-distracted),
            #    and drops to strictly 0 once all frontier chokes are walled!
            env.reset()
            env.hour.fill_(160)
            env.next_wave_hour.fill_(172)  # 12h wave warning -> squad pinned on wave front!
            env.army.zero_()
            env.army[:, 0] = 6.0
            env.reg_zombies.fill_(600.0)
            b_idx = torch.arange(64)
            env.reg_zombies[b_idx, env.home_reg] = 0.0
            env.reg_tents[b_idx, env.home_reg] = 10.0
            env.reg_houses[b_idx, env.home_reg] = 10.0
            env.colonists.fill_(50.0)
            # First 32 arenas unwalled; last 32 arenas walled on all chokes
            env.chk_wall_tier[:32] = 0.0
            env.chk_wall_tier[32:] = 1.0
            env.chk_wall_hp[32:] = 1500.0
            env.garrisoned_chk.fill_(-1)
            for _ in range(3):
                env.step(torch.full((64,), 2, dtype=torch.long), env.home_reg)
                env.hour.fill_(160)
                env.next_wave_hour.fill_(172)
                env.done.fill_(False)
            self.assertGreater(float(env.ep_stray_leaks[:32].sum().item()), 0.0)
            self.assertEqual(float(env.ep_stray_leaks[32:].sum().item()), 0.0)
            # Stray-leak noise in `home_reg` must NEVER teleport unattackable ghost zombies into controlled home_reg!
            self.assertEqual(float(env.reg_zombies[b_idx, env.home_reg].sum().item()), 0.0)

            # 4. Wave clash: walled + garrisoned takes strictly less CC/colony damage than unwalled + ungarrisoned
            env.reset()
            env.strictness = 1.0
            env.army.zero_()
            env.army[:, 0] = 14.0
            env.army[:, 1] = 4.0
            env.reg_tents[b_idx, env.home_reg] = 18.0
            env.reg_houses[b_idx, env.home_reg] = 18.0
            env.colonists.fill_(82.0)
            # Pick a valid frontier choke on arena 0/1
            u_e = env.chk_edges[0, :, 0]
            v_e = env.chk_edges[0, :, 1]
            fr = env.chk_valid[0] & (env.reg_controlled[0, u_e] ^ env.reg_controlled[0, v_e])
            fc = int(torch.nonzero(fr, as_tuple=False)[0].item())
            # Arena 0: unwalled, ungarrisoned; Arena 1: walled (tier 1) + garrisoned
            env.chk_wall_tier[0, fc] = 0.0
            env.chk_wall_hp[0, fc] = 0.0
            env.garrisoned_chk[0] = -1
            env.chk_wall_tier[1, fc] = 1.0
            env.chk_wall_hp[1, fc] = 1800.0
            env.garrisoned_chk[1] = fc
            env._adjudicate_chokepoint_clash(
                torch.tensor([0, 1]),
                torch.tensor([fc, fc]),
                torch.tensor([160.0, 160.0]),
                clash_hours=8.0,
                is_mutant_rush=False,
                is_final_swarm=False,
                army_split_mul=torch.ones(2),
                count_wave_stat=True,
            )
            self.assertLessEqual(float(env.cc_hp[0].item()), float(env.cc_hp[1].item()))
            self.assertGreater(float(env.colonists_infected[0].item()), float(env.colonists_infected[1].item()))
            self.assertEqual(float(env.ep_waves_walled[1].item()), 1.0)
            self.assertEqual(float(env.ep_waves_garrisoned[1].item()), 1.0)

            # 5. Verify `Wk=0, F<4, G>=120` idle stall penalty fires in `econ_focus_stage=2`
            env.reset()
            env.hour.fill_(60)
            env.workers_free.fill_(0.0)
            env.food_free.fill_(3.0)
            env.stock[:, 0] = 500.0
            env.reg_wood_built[b_idx, env.home_reg] = 1.0
            env.workers_free[32:] = 4.0  # healthy controls
            env.settle_accum_h.zero_()
            env.prev_s1_econ.copy_(env._compute_stage1_econ_score())
            _, rew_sl, _, _ = env.step(torch.full((64,), 2, dtype=torch.long), env.home_reg)
            self.assertLess(float(rew_sl[:32].mean().item()), float(rew_sl[32:].mean().item()) - 0.05)

            # 6. Peacetime Garrison anti-ping-pong & Retreat_Silence real-noise parity (`>= 95.0`)
            env.reset()
            env.reg_explored.fill_(1.0)
            env.army[:, 0] = 15.0
            env.hour.fill_(100)
            env.next_wave_hour.fill_(300)  # 200h > 48h wave warning
            env.last_garrison_h.fill_(0)
            env.active_clear_reg.fill_(1)
            env.reg_noise.zero_()
            obs_p = env.observe()
            self.assertFalse(bool(obs_p.action_mask[:, ACT_RETREAT_SILENCE].any().item()))
            self.assertFalse(bool(obs_p.action_mask[:, ACT_GARRISON_CHOKEPOINT].any().item()))
            env.reg_noise[:, 1] = 110.0
            obs_n = env.observe()
            self.assertTrue(bool(obs_n.action_mask[:, ACT_RETREAT_SILENCE].all().item()))
            env.next_wave_hour.fill_(130)  # 30h <= 48h wave warning -> unlocks Garrison even while clearing!
            obs_w = env.observe()
            self.assertTrue(bool(obs_w.action_mask[:, ACT_GARRISON_CHOKEPOINT].any().item()))
            # 7. Wave-aligned Garrison lock: once garrisoned on the incoming wave-front choke, never ping-pong off it!
            u_e = env.chk_edges[:, :, 0].clamp(0, MAX_REGIONS - 1)
            v_e = env.chk_edges[:, :, 1].clamp(0, MAX_REGIONS - 1)
            fr_c = env.chk_valid & (torch.gather(env.reg_controlled, 1, u_e) ^ torch.gather(env.reg_controlled, 1, v_e))
            b_idx_g = torch.arange(env.B)
            home_xy = env.reg_cent[b_idx_g, env.home_reg].unsqueeze(1)
            c_xy = env.chk_static[:, :, 1:3] - home_xy
            c_ang = torch.atan2(c_xy[:, :, 1], c_xy[:, :, 0])
            pick_c = fr_c.float().argmax(dim=-1)
            # Ensure a second valid opposite frontier choke exists on this synthetic graph so rotation unlock is exercised
            second_c = (pick_c + 1) % env.chk_valid.shape[1]
            env.chk_valid[b_idx_g, second_c] = True
            env.chk_edges[b_idx_g, second_c, 0] = env.home_reg
            env.chk_edges[b_idx_g, second_c, 1] = (env.home_reg + 1) % MAX_REGIONS
            env.chk_static[b_idx_g, second_c, 1:3] = env.reg_cent[b_idx_g, env.home_reg] - (env.chk_static[b_idx_g, pick_c, 1:3] - env.reg_cent[b_idx_g, env.home_reg])
            env.garrisoned_chk.copy_(pick_c)
            env.wave_angle.copy_(c_ang[b_idx_g, pick_c])  # exact alignment (= 1.0 >= 0.72)
            obs_locked = env.observe()
            self.assertFalse(bool(obs_locked.action_mask[:, ACT_GARRISON_CHOKEPOINT].any().item()))
            env.wave_angle.copy_(c_ang[b_idx_g, pick_c] + 3.14159)  # opposite wave -> unlocks garrison re-positioning!
            obs_rot = env.observe()
            self.assertTrue(bool(obs_rot.action_mask[:, ACT_GARRISON_CHOKEPOINT].any().item()))

    def test_v15_exact_vanilla_audit_parity(self) -> None:
        """Zero-mismatch guard against live `vanilla_zxrules_full.json` (67 entities, 35 techs, 6 themes, micro & placement)."""
        import importlib.util
        from tab_ai_prep.map_schema import THEME_AL, THEME_DS, THEME_VO
        from tab_ai_prep.surrogate_env import (
            ACT_BUILD_OIL,
            ACT_BUILD_TECH_FACILITY,
            ACT_BUILD_VISION_TOWER,
        )

        rules_path = Path(__file__).resolve().parents[1] / "data" / "vanilla_zxrules_full.json"
        if not rules_path.exists():
            self.skipTest("vanilla_zxrules_full.json not present")

        audit_script = Path(__file__).resolve().parents[1] / "scripts" / "audit_vanilla_ledger.py"
        spec = importlib.util.spec_from_file_location("audit_vanilla_ledger", audit_script)
        mod = importlib.util.module_from_spec(spec)
        assert spec and spec.loader
        spec.loader.exec_module(mod)

        _rlines, mismatches = mod.audit_rules_json(rules_path)
        self.assertEqual(mismatches, 0, "ALL vanilla_zxrules_full.json audit checks MUST have 0 mismatches!")
        _glines, g_err = mod.run_golden_report()
        self.assertEqual(g_err, 0, "Run 18 golden-trace diff MUST have 0 gold/worker error!")

        # Verify TechFoundry (1000G) split before Foundry (3000G), TechOilPlatform (1200G), TechLookoutTower (300G + WoodWorkshop), and AL 0.80x unit speed!
        g_al = extract_map_graph(generate_procedural_vanilla_map(seed=9192, theme_id=THEME_AL, grid_n=128))
        g_ds = extract_map_graph(generate_procedural_vanilla_map(seed=9193, theme_id=THEME_DS, grid_n=128))
        with tempfile.TemporaryDirectory() as td:
            npz_path = Path(td) / "v15p.npz"
            pack_graphs_to_npz([g_al, g_ds], npz_path)
            env = BatchVanillaCoopEnv(
                npz_path, batch_size=2, device="cpu", domain_rand_scale=0.0, strictness_level=0.0, coop_interference=False, seed=11
            )
            env.reset()
            # Force env 0 = AL (0.50 noise, 1.30 energy, 0.80 unit speed), env 1 = DS (1.30 noise, 1.00 energy, 1.00 speed)
            env.unit_speed_mul[0] = 0.80
            env.unit_speed_mul[1] = 1.00
            spd_al = float(env._army_speed_cells_per_hour(torch.tensor([0])).item())
            spd_ds = float(env._army_speed_cells_per_hour(torch.tensor([1])).item())
            self.assertAlmostEqual(spd_al / spd_ds, 0.80, places=3)

            # LookoutTower gated on WoodWorkshop (ft>=1) + charges 300G TechLookoutTower on 1st build
            b_idx = torch.arange(2)
            hr = env.home_reg
            env.next_wave_hour.fill_(99999)
            env.reg_explored.fill_(0.0)
            env.reg_explored[b_idx, hr] = 1.0
            env.stock[:, 0] = 600.0
            env.stock[:, 1] = 20.0
            env.workers_free.fill_(10.0)
            env.facility_tier.zero_()
            self.assertFalse(bool(env.observe().action_mask[:, ACT_BUILD_VISION_TOWER].any().item()))
            env.facility_tier.fill_(1)
            self.assertTrue(bool(env.observe().action_mask[:, ACT_BUILD_VISION_TOWER].all().item()))
            env.step(torch.full((2,), ACT_BUILD_VISION_TOWER, dtype=torch.long), hr)
            self.assertAlmostEqual(float(env.stock[0, 0].item()), 0.0, places=1)  # 600 - (300 + 300)
            self.assertTrue(bool(env.lookout_tech_done.all().item()))

            # TechFoundry (1000G) -> Foundry (3000G) split
            env.facility_tier.fill_(2)
            env.warehouse_count.fill_(1.0)
            env.market_built.fill_(True)
            env.bank_built.fill_(True)
            env.foundry_tech_done.fill_(False)
            env.stock[:, 0] = 1000.0
            env.step(torch.full((2,), ACT_BUILD_TECH_FACILITY, dtype=torch.long), hr)
            self.assertTrue(bool(env.foundry_tech_done.all().item()))
            self.assertEqual(int(env.facility_tier[0].item()), 2)
            self.assertAlmostEqual(float(env.stock[0, 0].item()), 0.0, places=1)

            # TechOilPlatform (1200G) charged on 1st OilPlatform (total 2400G), then 1200G on 2nd
            env.facility_tier.fill_(3)
            env.reg_static[b_idx, hr, 7] = 2.0
            env.reg_oil_built.zero_()
            env.oil_tech_done.fill_(False)
            env.stock[:, 0] = 2000.0
            env.stock[:, 2] = 50.0
            env.stock[:, 3] = 50.0
            env.workers_free.fill_(30.0)
            env.energy_free.fill_(100.0)
            env.reg_explored[b_idx, hr] = 1.0
            env.reg_controlled[b_idx, hr] = True
            self.assertFalse(bool(env.observe().action_mask[:, ACT_BUILD_OIL].any().item()), "1st OilPlatform requires 1200+1200=2400G!")
            env.stock[:, 0] = 2400.0
            env.settle_accum_h.zero_()
            self.assertTrue(bool(env.observe().action_mask[:, ACT_BUILD_OIL].all().item()))
            env.step(torch.full((2,), ACT_BUILD_OIL, dtype=torch.long), hr)
            self.assertTrue(bool(env.oil_tech_done.all().item()))
            self.assertAlmostEqual(float(env.stock[0, 0].item()), 0.0, places=1)


if __name__ == "__main__":
    unittest.main()
