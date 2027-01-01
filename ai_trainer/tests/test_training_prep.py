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
            self.assertLess(n_params, 1_050_000)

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
            env.warehouse_count.fill_(3)  # Allow 200 wood/stone storage across 8.0h econ ticks
            env.storage_cap.fill_(200.0)
            env.gold_cap.fill_(8000.0)
            env.stock[:, 0] = 2000.0
            env.stock[:, 1] = 200.0
            env.stock[:, 2] = 200.0
            env.food_free.fill_(200.0)
            env.energy_free.fill_(200.0)

            obs = env.observe()
            self.assertTrue(bool(obs.target_mask[b_idx, ACT_EXPAND_HOUSING, hr].all().item()))
            for _ in range(3):  # v24 0h in-place upgrade batch cap = 3 (3 + 3 + 2 = 8)
                env.step(torch.full((env.B,), ACT_EXPAND_HOUSING, dtype=torch.long), hr)
            self.assertTrue(bool((env.reg_houses[b_idx, hr] == 8.0).all().item()))
            self.assertTrue(bool((env.reg_cottages[b_idx, hr] == 8.0).all().item()))

            env.econ_tech.fill_(4)  # StoneHouse unlocked
            env.stock[:, 0] = 2500.0
            env.stock[:, 2] = 200.0
            for _ in range(3):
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

            # 2. Exact Vanilla Tent cost (`30G, 0W, 4F, 1E`): v24 0h surgical batch places 2 Tents -> 0W & exact 2E deducted (`20 -> 18`)!
            env.stock[:, 0] = 300.0
            env.stock[:, 1] = 20.0
            env.food_free.fill_(16.0)
            env.energy_free.fill_(20.0)
            env.step(torch.full((env.B,), ACT_EXPAND_HOUSING, dtype=torch.long), hr)
            self.assertAlmostEqual(float(env.stock[0, 1].item()), 20.0, places=2)
            self.assertAlmostEqual(float(env.energy_free[0].item()), 18.0, places=2)

            # 3. When `home_stone_needs_tesla=True`, Stone Quarry AND Chokepoint Fortify are blocked at cov=0.45
            # until explicit `ACT_EXPAND_TESLA` (`200G, 10W, 8.0h`) completes and raises `reg_power_cov` to `0.90`!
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

            # Execute `ACT_EXPAND_TESLA` (`200G, 10W, 8.0h` @ 3.5s/h) -> 0h placement (pending), completes at 8h!
            if env.spatial_sim is not None:
                env.spatial_sim.p_state[:] = 0
                env.spatial_sim.recent_breach_alert[:] = 0.0
            env.step(torch.full((env.B,), ACT_EXPAND_TESLA, dtype=torch.long), hr)
            self.assertAlmostEqual(float(env.stock[0, 1].item()), 30.0, places=2)
            self.assertAlmostEqual(float(env.reg_power_cov[0, hr[0]].item()), 0.45, places=3)
            self.assertAlmostEqual(float(env.building_upkeep_8h[0].item()), 0.0, places=2)
            for _ in range(6):
                if float(env.reg_power_cov[0, hr[0]].item()) >= 0.89:
                    break
                env.step(torch.full((env.B,), 2, dtype=torch.long), hr)
            self.assertAlmostEqual(float(env.reg_power_cov[0, hr[0]].item()), 0.90, places=3)
            self.assertAlmostEqual(float(env.building_upkeep_8h[0].item()), 4.0, places=2)

            env.stock[:, 0] = 350.0
            env.stock[:, 1] = 65.0
            env.energy_free.fill_(0.0)  # Early WoodWall+Gate (`def_tech=0`) needs span-scaled Wood+Gold during 8h wave window!
            env.next_wave_hour.copy_(env.hour + 6)
            obs_post = env.observe()
            self.assertTrue(bool(obs_post.action_mask[:, ACT_FORTIFY_CHOKEPOINT].all().item()))
            env.energy_free.fill_(10.0)
            if env.spatial_sim is not None:
                env.spatial_sim.home_cleared_r.fill_(18.0)  # Ensure outer stone pocket is cleared past r=16.2 after 8h VO build
            obs_post2 = env.observe()
            self.assertTrue(bool(obs_post2.target_mask[b_idx, ACT_BUILD_STONE, hr].all().item()))

            # 4. Pre-Farm Food Cap (`econ_tech == 0`): saturates terrain pre-Farm spots until `TechFarms` unlocks!
            env.econ_tech.zero_()
            env.reg_safe_res_frac[b_idx, hr, 0] = 0.90
            env.reg_static[b_idx, hr, 3] = 8.0
            env.reg_food_built[b_idx, hr] = 8.0  # Saturate all 8 pre-Farm spots (`ceil(8 * 0.9) = 8`)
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
            env.army[:, 0] = 60.0
            env.vet_frac[:, 0] = 1.0
            env.chk_wall_tier[:] = 1.0
            env.chk_wall_hp[:] = 1600.0
            env.chk_wall_max_hp[:] = 1600.0
            env.chk_single_dps[:] = 20.0
            env.reg_mutants.zero_()
            if env.spatial_sim is not None:
                env.spatial_sim.p_boss_kind[:] = 0
                env.spatial_sim.p_boss_hp[:] = 0.0
            env.wave_index.fill_(1)
            env.hour.copy_(env.next_wave_hour - 4)
            env.prev_potential.copy_(env._compute_shaping_potential())
            env.prev_raw_score.copy_(env._compute_rl_official_raw_score())
            hr = env.home_reg
            settled = False
            for _ in range(48):  # v24 1h wave-warning wakeup: 48 steps comfortably crosses Wave 2 + 24h settle buffer!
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

            # Military infra capital (Foundry + OilPlatform + 1st Barracks capped at 450G, zero empty-barracks #2..4 hack!)
            env.reset()
            env.hour.fill_(1440)
            env.colonists.fill_(1000.0)
            env.housing_gold_8h.fill_(2000.0)
            env.facility_tier[0] = 0
            env.facility_tier[1] = 3
            env.reg_oil_built[1, 0] = 2.0
            env.barracks_count[1] = 3.0
            _, _, inf_v = env._army_and_defense_value()
            self.assertAlmostEqual(float(inf_v[1].item() - inf_v[0].item()), 7950.0 + 3800.0 + 450.0, places=1)
            pot_inf = env._compute_shaping_potential()
            self.assertGreater(float(pot_inf[1].item()), float(pot_inf[0].item()))

            # True terminal states (`lost` / `survived`) strictly zero `prev_potential`
            env.reset()
            env.max_hours.fill_(1920)
            env.hour.fill_(1916)
            env.colonists.fill_(1500.0)
            env.mayor_stage.fill_(4)
            env.next_mayor_col.fill_(99999.0)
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

            # 5. Exact 200G / 8.0h vanilla economy tick (`28000ms / 3500ms = 8.0h`) & Stage-1 econ sprint reward
            from tab_ai_prep.vanilla_zxrules import CC_GOLD_INCOME_8H, ECON_TICK_HOURS
            self.assertAlmostEqual(CC_GOLD_INCOME_8H, 200.0, places=2)
            self.assertAlmostEqual(ECON_TICK_HOURS, 8.0, places=2)
            env.set_wave_stage(1, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=True, pure_outcome_rewards=False, stage1_econ_focus=True)
            env.reset()
            env.next_wave_hour.fill_(99999)
            env.reg_zombies.zero_()
            env.reg_mutants.zero_()
            env.reg_giants.zero_()
            env.reg_controlled[:] = True
            # Verify no tick at 4h, exact +193G tick (`200 - 4*1 - 1*3`) at 8h (crossing 8.0h)
            env.step(torch.full((env.B,), 2, dtype=torch.long), env.home_reg)  # 4h
            self.assertAlmostEqual(float(env.stock[0, 0].item()), 100.0, places=1)
            env.step(torch.full((env.B,), 2, dtype=torch.long), env.home_reg)  # 8h >= 8.0h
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
            env.mayor_stage.fill_(4)
            env.next_mayor_col.fill_(99999.0)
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
            ACT_RESEARCH_UNIT_TECH,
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
            env.settle_accum_h.zero_()  # Isolate single-step upgrade cost from 8.0h econ tick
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
            # StoneWorkshop (unbundled: TechStoneWorkshop 500G -> StoneWorkshop 1000G, ft 1->2), still 50/2000G
            env.step(torch.full((env.B,), ACT_BUILD_TECH_FACILITY, dtype=torch.long), hr)
            self.assertTrue(bool(env.sw_tech_done[0].item()))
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

            # 5. PowerPlant requires net WoodProduction >= 10, -10 wood upkeep on completion & LookoutTower 10W/1Wk/0G upkeep
            env.strictness = 0.0
            env.reset()
            env.next_wave_hour.fill_(99999)
            env.econ_tech.fill_(3)
            env.res_income_8h[:, 0] = 20.0  # Exact vanilla WoodProduction >= 10 prerequisite for PowerPlant!
            env.stock[:, 0] = 1500.0
            env.stock[:, 1] = 100.0
            env.stock[:, 2] = 100.0
            env.workers_free.fill_(20.0)
            env.step(torch.full((env.B,), ACT_BUILD_POWER, dtype=torch.long), hr)
            self.assertAlmostEqual(float(env.building_upkeep_8h[0].item()), 40.0, places=2)
            self.assertAlmostEqual(float(env.building_wood_upkeep_8h[0].item()), 10.0, places=2)
            env.reg_explored.fill_(0.0)
            env.reg_explored[b_idx, hr] = 1.0
            env.settle_accum_h.zero_()  # Isolate single-step LookoutTower wood cost from PowerPlant 8.0h wood upkeep tick
            w_before, wk_before = float(env.stock[0, 1].item()), float(env.workers_free[0].item())
            env.step(torch.full((env.B,), ACT_BUILD_VISION_TOWER, dtype=torch.long), hr)
            self.assertAlmostEqual(float(env.stock[0, 1].item()), w_before - 10.0, places=2)
            self.assertAlmostEqual(float(env.workers_free[0].item()), wk_before - 1.0, places=2)
            self.assertAlmostEqual(float(env.building_upkeep_8h[0].item()), 40.0, places=2)

            # 6. Heavy AOE requires AdvancedUnitCenter, TechThanatos (`unit_tech >= 3`), AND OilProduction >= 1.0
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
            # TechThanatos CANNOT even be researched until AdvancedUnitCenter is built!
            self.assertFalse(bool(env.observe().action_mask[:, ACT_RESEARCH_UNIT_TECH].any().item()))
            self.assertFalse(bool(env.observe().action_mask[:, ACT_TRAIN_HEAVY_AOE].any().item()))
            env.eng_center_count.fill_(1.0)
            # Now TechThanatos becomes researchable, while Thanatos training still waits for `unit_tech >= 3`!
            self.assertTrue(bool(env.observe().action_mask[:, ACT_RESEARCH_UNIT_TECH].all().item()))
            self.assertFalse(bool(env.observe().action_mask[:, ACT_TRAIN_HEAVY_AOE].any().item()))
            env.unit_tech.fill_(3)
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

            # 2. Exact vanilla 8h W1-W9 wave-direction warning: masked outside 8h, revealed inside 8h
            env.hour.copy_(env.next_wave_hour - 24)
            obs_far = env.observe()
            self.assertAlmostEqual(float(obs_far.global_feat[:, 8:10].abs().max().item()), 0.0, places=5)
            env.hour.copy_(env.next_wave_hour - 6)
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
            for _ in range(28):  # v24 1h wave-warning wakeup: 28 x 1h crosses multiple 4h stray-leak checks!
                env.step(torch.full((64,), 2, dtype=torch.long), env.home_reg)
                env.next_wave_hour.copy_(env.hour + 12)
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
            env.next_wave_hour.fill_(112)  # 12h > exact vanilla 8h wave warning -> still masked while clearing!
            obs_w30 = env.observe()
            self.assertFalse(bool(obs_w30.action_mask[:, ACT_GARRISON_CHOKEPOINT].any().item()))
            env.next_wave_hour.fill_(106)  # 6h <= exact vanilla 8h wave warning -> unlocks Garrison even while clearing!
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
            env.settle_accum_h.zero_()  # Isolate single-step TechFoundry gold cost from 8.0h econ tick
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

    def test_phase2_perimeter_seal_midgame_fork_pure_alpha_and_dual_critic(self) -> None:
        """Verifies Phase-2 weakest-link perimeter seal, midgame snapshot forking, shaping_alpha=0 pure telescoping score, and dual-critic PPO."""
        from tab_ai_prep.train_pipeline import TrainConfig, run_training_pipeline

        graphs = [extract_map_graph(generate_procedural_vanilla_map(seed=9300 + i, grid_n=128)) for i in range(4)]
        with tempfile.TemporaryDirectory() as td:
            npz_path = Path(td) / "p2.npz"
            pack_graphs_to_npz(graphs, npz_path)

            # 1. Perimeter Weakest-Link Seal vs Single-Choke Turret Stacking
            env = BatchVanillaCoopEnv(
                npz_path, batch_size=8, device="cpu", domain_rand_scale=0.0, strictness_level=1.0, coop_interference=False, seed=77
            )
            env.set_wave_stage(3, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=True, pure_outcome_rewards=False, econ_focus_stage=3)
            env.set_phase2_options(map_group_size=4)
            env.reset()
            # Map group size = 4: arenas [0..3] share map_idx[0], arenas [4..7] share map_idx[4]
            self.assertTrue(bool((env.map_idx[:4] == env.map_idx[0]).all().item()))
            self.assertTrue(bool((env.map_idx[4:8] == env.map_idx[4]).all().item()))

            # Find active frontier chokes on arena 0 & arena 1 (identical map!)
            u_e = env.chk_edges[0, :, 0].clamp(0, 35)
            v_e = env.chk_edges[0, :, 1].clamp(0, 35)
            fr_m = env.chk_valid[0] & (env.reg_controlled[0, u_e] ^ env.reg_controlled[0, v_e])
            fr_ids = torch.nonzero(fr_m, as_tuple=False).squeeze(-1)
            self.assertGreaterEqual(int(fr_ids.numel()), 2)
            k_fr = int(fr_ids.numel())
            # Arena 0 stacks all k_fr*20 DPS + k_fr*2000 wall HP on ONE choke (leaving k_fr-1 chokes naked);
            # Arena 1 distributes 20 DPS + 2000 stone wall HP evenly across ALL k_fr frontier chokes at Final Swarm (`prog >= 0.80`)!
            env.hour[:] = (env.max_hours.float() * 0.85).long()
            env.chk_wall_tier[0, fr_ids[0]] = 2.0
            env.chk_wall_max_hp[0, fr_ids[0]] = 1.0 + 2000.0 * k_fr
            env.chk_aoe_dps[0, fr_ids[0]] = 20.0 * k_fr
            for cid in fr_ids:
                env.chk_wall_tier[1, cid] = 2.0
                env.chk_wall_max_hp[1, cid] = 2001.0
                env.chk_aoe_dps[1, cid] = 20.0
            s3_stacked = float(env._compute_stage1_econ_score()[0].item())
            s3_sealed = float(env._compute_stage1_econ_score()[1].item())
            self.assertGreater(s3_sealed, s3_stacked + 0.10, "Sealing 100% of active frontier chokes at Final Swarm must beat single-choke stacking!")

            # 2. Pure Official Telescoping Score at `shaping_alpha = 0.0` (even when `econ_focus_stage = 3`)
            env.set_wave_stage(0, lookahead_prob=0.0, fullmatch_prob=1.0, milestone_shaping=True, pure_outcome_rewards=False, econ_focus_stage=3)
            env.set_phase2_options(shaping_alpha=0.0, midgame_fork_prob=0.50, map_group_size=1)
            env.reset()
            env.next_wave_hour.fill_(9999)
            env.reg_doom_pool.zero_()
            s0 = env._compute_rl_official_raw_score().clone()
            cum_r = torch.zeros(8)
            for step_i in range(6):
                if step_i == 3:
                    # Inject healthy Day-42 state so midgame snapshot capture fills the pool (>= 16 after 2 steps)
                    env.hour.fill_(1008)
                    env.colonists.fill_(520.0)
                    env.facility_tier.fill_(1)
                _o, r_t, d_t, _inf = env.step(torch.zeros(8, dtype=torch.long), env.home_reg)
                cum_r += r_t
                self.assertFalse(bool(d_t.any().item()))
            s_end = env._compute_rl_official_raw_score()
            expected_telescoped = (s_end - s0) / 3000.0
            self.assertLess(float((cum_r - expected_telescoped).abs().max().item()), 1e-5)

            # Top up midgame snapshot pool to >= 16 entries and verify partial reset forking (`midgame_fork_prob = 1.0`)
            for _ in range(3):
                env.ep_snap_captured.fill_(False)
                env.hour.fill_(1020)
                env.colonists.fill_(540.0)
                env.facility_tier.fill_(2)
                env._capture_midgame_snapshots()
            self.assertGreaterEqual(env._mid_pool_size, 16)
            env.set_phase2_options(midgame_fork_prob=1.0)
            rst_mask = torch.tensor([True, True, True, True, False, False, False, False])
            env.reset(rst_mask)
            self.assertTrue(bool((env.hour[:4] >= 864).all().item()), "Forked FullMatch arenas must resume at midgame hour >= 864!")
            self.assertTrue(bool(env.ep_snap_captured[:4].all().item()), "Forked arenas must mark ep_snap_captured=True to block inbreeding!")

            # 3. End-to-end mini PPO pipeline with dual critic + group relative advantage + alpha annealing + ONNX export
            out_run = Path(td) / "p2_run"
            cfg = TrainConfig(
                npz_corpus_path=str(npz_path),
                out_dir=str(out_run),
                device="cpu",
                env_batch_size=16,
                synth_rollout_steps=16,
                bc_epochs=1,
                bc_minibatch_size=64,
                ppo_updates=2,
                ppo_horizon=8,
                ppo_epochs=1,
                ppo_minibatch_size=64,
                econ_focus_stage=3,
                wave_fullmatch_prob=0.50,
                stage1_mix_prob=0.15,
                stage2_mix_prob=0.15,
                stage3_mix_prob=0.20,
                shaping_alpha_start=1.0,
                shaping_alpha_end=0.2,
                midgame_fork_prob=0.25,
                map_group_size=4,
                group_adv_coef=0.30,
                dual_win_critic_coef=0.30,
                coop_interference=False,
            )
            res = run_training_pipeline(cfg)
            self.assertEqual(len(res["ppo_history"]), 2)
            self.assertTrue((out_run / "tab_teammate_vanilla.onnx").exists())

    def test_phase3_human_doctrine_infection_traps_outposts_and_wave_alert(self) -> None:
        """Verifies Phase 3 authentic infection penalty, 24h honest wave window, peacetime outposts vs wave TrapStakes/walls, and live waveAlert parsing."""
        from tab_ai_prep.surrogate_env import (
            ACT_FORTIFY_CHOKEPOINT,
            TRAP_STAKES_PATCH_HP,
            WATCH_TOWER_WOOD_COST,
        )

        g = extract_map_graph(generate_procedural_vanilla_map(seed=9404, theme_id=THEME_VO, grid_n=128))
        with tempfile.TemporaryDirectory() as td:
            npz_path = Path(td) / "p3.npz"
            pack_graphs_to_npz([g], npz_path)
            env = BatchVanillaCoopEnv(
                npz_path, batch_size=4, device="cpu", domain_rand_scale=0.0, strictness_level=0.0, coop_interference=False, seed=33
            )
            env.set_wave_stage(3, lookahead_prob=0.0, fullmatch_prob=0.50, milestone_shaping=True, pure_outcome_rewards=False, econ_focus_stage=3)
            env.reset()

            # 1. Exact vanilla 8h W1-W9 wave warning window: direction hidden at 20h, revealed at 6h!
            env.hour.copy_(env.next_wave_hour - 20)
            obs20 = env.observe()
            self.assertAlmostEqual(float(obs20.global_feat[:, 8:10].abs().max().item()), 0.0, places=5)
            env.hour.copy_(env.next_wave_hour - 6)
            obs6 = env.observe()
            self.assertGreater(float(obs6.global_feat[:, 8:10].norm(dim=1).min().item()), 0.95)

            # 2. Authentic infection penalty (-10/colonist) & zeroed colonists on defeat
            env.hour.fill_(960)
            env.max_hours.fill_(1920)
            env.killed_btk.zero_()
            env.colonists.fill_(800.0)
            env.colonists_infected[0] = 0.0
            env.colonists_infected[1] = 50.0  # -500 pts exact!
            env.colonists_infected[2] = 0.0
            env.done[2] = True
            env.won[2] = False  # Defeat zeros surviving colonists (-400 pts!)
            rl_sc = env._compute_rl_official_raw_score()
            self.assertAlmostEqual(float(rl_sc[0] - rl_sc[1]), 500.0, places=2)
            self.assertAlmostEqual(float(rl_sc[0] - rl_sc[2]), 400.0, places=2)

            # 3. Day-1 WatchTowerWood wood-lock guard (0 Sawmills / 20W / 5 units MUST NOT unlock WatchTowerWood!),
            #    then peacetime standalone WatchTowerWood (`def_tech=0`, >=1 Sawmill, >=30W, >=8 army) & standalone Ballista (`def_tech=1`) leave chk_wall_tier == 0!
            env.reset()
            env.strictness = 0.0
            env.hour.fill_(200)
            env.next_wave_hour.fill_(500)  # Peacetime (300h to wave, prog < 0.65)
            env.reg_explored.fill_(1.0)
            env.reg_power_cov.fill_(1.0)
            env.stock[:, 0] = 2000.0
            env.stock[:, 1] = 20.0
            env.workers_free.fill_(20.0)
            env.energy_free.fill_(40.0)
            env.def_tech[:] = 0
            obs_d1 = env.observe()
            self.assertFalse(bool(obs_d1.action_mask[0, ACT_FORTIFY_CHOKEPOINT].item()), "Day-1 0-Sawmill 20W MUST NOT unlock WatchTowerWood!")
            env.reg_wood_built[torch.arange(4), env.home_reg] = 1.0
            env.army[:, 0] = 8.0
            env.stock[:, 1] = 100.0
            obs_pt = env.observe()
            self.assertTrue(bool(obs_pt.action_mask[0, ACT_FORTIFY_CHOKEPOINT].item()))
            fc = int(torch.nonzero(obs_pt.target_mask[0, ACT_FORTIFY_CHOKEPOINT, MAX_REGIONS:], as_tuple=False)[0].item())
            # Arena 0: def_tech=0 -> WatchTowerWood (120G+10W, +1.6 sng_dps, wall_tier stays 0.0!)
            # Arena 1: def_tech=1 -> standalone Ballista (500G+20W, +sng/aoe dps, wall_tier stays 0.0!)
            env.def_tech[0] = 0
            env.def_tech[1] = 1
            # Arena 2: Wave 1 warning (<=8h) aligned on fc + WW built (ft=1, def_tech=0) -> TrapStakes carpet (1500 HP)!
            env.def_tech[2] = 0
            env.facility_tier[2] = 1
            env.wave_index[2] = 1
            env.next_wave_hour[2] = 206
            c_xy = env.chk_static[2, fc, 1:3] - env.reg_cent[2, env.home_reg[2]]
            env.wave_angle[2] = float(torch.atan2(c_xy[1], c_xy[0]).item())
            # Arena 3: Pre-Final-Swarm (`prog >= 0.72`, def_tech=1) -> full Wall + Ballista (`wall_tier >= 1.0`)!
            env.def_tech[3] = 1
            env.hour[3] = int(env.max_hours[3].item() * 0.78)
            env.next_wave_hour[3] = env.hour[3] + 200

            g_before = env.stock[:, 0].clone()
            env.step(torch.full((4,), ACT_FORTIFY_CHOKEPOINT, dtype=torch.long), torch.full((4,), MAX_REGIONS + fc, dtype=torch.long))
            self.assertAlmostEqual(float(env.chk_wall_tier[0, fc].item()), 0.0, places=3, msg="Peacetime WatchTowerWood must NOT fake wall_tier!")
            self.assertAlmostEqual(float(env.chk_wt_cnt[0, fc].item()), 1.0, places=3, msg="WatchTowerWood must increment chk_wt_cnt!")
            self.assertAlmostEqual(float(env.chk_single_dps[0, fc].item()), 0.0, places=3, msg="WatchTowerWood must have ZERO unmanned DPS!")
            self.assertAlmostEqual(float(g_before[0] - env.stock[0, 0]), WATCH_TOWER_WOOD_COST[0], places=1)
            self.assertAlmostEqual(float(env.chk_wall_tier[1, fc].item()), 0.0, places=3, msg="Peacetime Ballista must NOT fake wall_tier!")
            self.assertGreater(float(env.chk_single_dps[1, fc].item()), 1.5)
            self.assertGreater(float(env.chk_trap_hp[2, fc].item()), 1200.0, msg="Wave-1 TrapStakes carpet must install ~1500 HP (allowing live roamer shred during the 4h step)!")
            self.assertLessEqual(float(env.chk_trap_hp[2, fc].item()), TRAP_STAKES_PATCH_HP)
            self.assertTrue(bool(env.trap_tech_done[2].item()))
            self.assertGreaterEqual(float(env.chk_wall_tier[3, fc].item()), 1.0, msg="Late-game (prog>=0.72) Fortify must build walls!")

            # 4. v29_true_econ: Peacetime (`prog < 0.65 -> late_seal_w == 0.0`) grants ZERO fake shaping credit for
            #    premature walls OR peacetime Ballista spam; Final Swarm (`prog = 0.85`) rewards real defense sealing!
            env.reset()
            env.hour.fill_(600)  # Day 25 (prog ~ 0.31 < 0.65 -> late_seal_w == 0.0!)
            env.ep_phase_cap.fill_(3)
            env.chk_wall_tier[0, fc] = 1.0
            env.chk_wall_max_hp[0, fc] = 800.0
            env.chk_single_dps[1, fc] = 3.8
            sc_wall_only = float(env._compute_stage1_econ_score()[0].item())
            sc_outpost = float(env._compute_stage1_econ_score()[1].item())
            self.assertAlmostEqual(sc_outpost, sc_wall_only, places=4, msg="Peacetime static defenses must receive zero fake shaping points!")
            env.hour[:] = (env.max_hours.float() * 0.85).long()
            sc_late_wall = float(env._compute_stage1_econ_score()[0].item())
            sc_late_outpost = float(env._compute_stage1_econ_score()[1].item())
            self.assertGreater(sc_late_outpost, sc_outpost, "Final Swarm perimeter defense must still earn seal credit!")
            self.assertGreater(sc_late_wall, sc_wall_only, "Final Swarm wall sealing must earn seal credit!")

            # 5. Sim-to-Real P1/P2 Parity Checks:
            #    (a) WareHouse costs exact 400G (no fictional 400G TechWareHouse!);
            #    (b) ACT_BUILD_FOOD falls back to HunterCottage (80G, 0W) post-TechFarms when wood < 30;
            #    (c) home_wood_needs_tesla & home_iron_needs_tesla gate Sawmill/Iron Quarry until cov >= 0.70;
            #    (d) Terrain-scaled Sawmill & Farm yields depend cleanly on reg_static tree/grass scores!
            from tab_ai_prep.surrogate_env import ACT_BUILD_TECH_FACILITY, ACT_BUILD_WOOD
            env.reset()
            env.strictness = 0.0
            b_idx4 = torch.arange(4)
            hr4 = env.home_reg
            env.next_wave_hour.fill_(99999)
            env.facility_tier.fill_(2)
            env.market_built.fill_(True)
            env.warehouse_count.zero_()
            env.stock[:, 0] = 450.0  # Enough for exact 400G WareHouse, NOT old 800G!
            env.stock[:, 1] = 50.0
            env.stock[:, 2] = 50.0
            env.workers_free.fill_(20.0)
            env.energy_free.fill_(20.0)
            self.assertTrue(bool(env.observe().action_mask[:, ACT_BUILD_TECH_FACILITY].all().item()), "WareHouse must cost 400G with zero TechWareHouse fee!")
            env.step(torch.full((4,), ACT_BUILD_TECH_FACILITY, dtype=torch.long), hr4)
            self.assertEqual(int(env.warehouse_count[0].item()), 1)
            self.assertAlmostEqual(float(env.stock[0, 0].item()), 50.0, places=1)

            # Post-TechFarms HunterCottage fallback at wood=0
            env.econ_tech.fill_(1)
            env.reg_food_built[b_idx4, hr4] = 0.0
            env.reg_static[b_idx4, hr4, 3] = 4.0
            env.settle_accum_h.zero_()  # Isolate single-step HunterCottage cost from 8.0h econ tick
            env.stock[:, 0] = 150.0
            env.stock[:, 1] = 0.0  # Cannot afford 30W Farm, CAN afford 80G 0W HunterCottage!
            env.energy_free.fill_(5.0)
            self.assertTrue(bool(env.observe().target_mask[b_idx4, ACT_BUILD_FOOD, hr4].all().item()))
            f_before = float(env.food_free[0].item())
            env.step(torch.full((4,), ACT_BUILD_FOOD, dtype=torch.long), hr4)
            self.assertGreater(float(env.food_free[0].item()), f_before + 10.0)
            self.assertAlmostEqual(float(env.stock[0, 0].item()), 70.0, places=1)

            # home_wood_needs_tesla & home_iron_needs_tesla Tesla gating
            env.strictness = 1.0
            env.reset()
            env.reg_power_cov[b_idx4, env.home_reg] = 0.45
            env.home_wood_needs_tesla[0] = True
            env.home_wood_needs_tesla[1] = False
            env.home_iron_needs_tesla[0] = True
            env.home_iron_needs_tesla[1] = False
            env.reg_static[b_idx4, env.home_reg, 2] = 40.0
            env.reg_static[b_idx4, env.home_reg, 5] = 2.0
            env.stock[:, 0] = 500.0
            env.stock[:, 1] = 40.0
            env.workers_free.fill_(10.0)
            env.energy_free.fill_(20.0)
            obs_cc = env.observe()
            self.assertFalse(bool(obs_cc.target_mask[0, ACT_BUILD_WOOD, env.home_reg[0]].item()))
            self.assertTrue(bool(obs_cc.target_mask[1, ACT_BUILD_WOOD, env.home_reg[1]].item()))
            self.assertFalse(bool(obs_cc.target_mask[0, ACT_BUILD_IRON, env.home_reg[0]].item()))
            self.assertTrue(bool(obs_cc.target_mask[1, ACT_BUILD_IRON, env.home_reg[1]].item()))

            # Terrain-scaled Sawmill yield (sparse trees < dense forest; home_reg clamps [7.0, 11.5])
            env.strictness = 0.0
            env.reg_static[0, env.home_reg[0], 2] = 10.0  # Sparse trees -> ~7.71 wood on home_reg
            env.reg_static[1, env.home_reg[1], 2] = 90.0  # Lush forest -> 11.50 wood on home_reg
            env.home_wood_needs_tesla[:] = False
            env.res_income_8h.zero_()
            env.step(torch.full((4,), ACT_BUILD_WOOD, dtype=torch.long), env.home_reg)
            self.assertGreater(float(env.res_income_8h[1, 0].item()), float(env.res_income_8h[0, 0].item()) + 3.5)

            # 6. v19 Energy-Worker deadlock penalty (`E < 1` & `Wk < 4` with no power/house queued)
            env.set_wave_stage(1, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=True, pure_outcome_rewards=False, econ_focus_stage=3)
            env.reset()
            env.hour.fill_(48)
            env.next_wave_hour.fill_(99999)
            env.reg_wood_built[:, 0] = 1.0  # Has sawmill so wood_sl is False
            env.stock[:, 0] = 500.0
            env.stock[:, 1] = 40.0
            env.food_free.fill_(20.0)
            env.energy_free[0], env.workers_free[0] = 0.0, 2.0   # Deadlocked!
            env.energy_free[1], env.workers_free[1] = 10.0, 10.0  # Healthy!
            env.prev_potential.copy_(env._compute_shaping_potential())
            env.prev_raw_score.copy_(env._compute_rl_official_raw_score())
            _, r_ew, _, _ = env.step(torch.full((4,), 2, dtype=torch.long), env.home_reg)
            self.assertLess(float(r_ew[0].item()), float(r_ew[1].item()) - 0.05)

    def test_v20_simulator_vanilla_parity_fixes(self) -> None:
        """Verifies all v20 simulator-vs-vanilla parity fixes in `vanilla_zxrules`, `surrogate_env`, and `spatial_zombie_sim`."""
        from tab_ai_prep.map_schema import THEME_BR, THEME_DS
        from tab_ai_prep.spatial_zombie_sim import GIANT_SPEED_1H, MUTANT_SPEED_1H, TIER_SPEED_1H
        from tab_ai_prep.surrogate_env import (
            ACT_FORTIFY_CHOKEPOINT,
            ACT_GARRISON_CHOKEPOINT,
            ACT_RESEARCH_DEFENSE_TECH,
            BatchVanillaCoopEnv,
        )
        from tab_ai_prep.vanilla_zxrules import (
            ECON_TICK_HOURS,
            SECONDS_PER_COLONY_HOUR,
            TECH_RESEARCH_HOURS,
            WOOD_WORKSHOP_SPEC,
        )

        # 1. Exact 1.4x vanilla clock (3500ms/h, 84s/day, 8.0h econ tick, 20.0h tech, 24.0h WoodWorkshop, 3.5s/h zombie speeds)
        self.assertAlmostEqual(SECONDS_PER_COLONY_HOUR, 3.5, places=3)
        self.assertAlmostEqual(ECON_TICK_HOURS, 8.0, places=3)
        self.assertAlmostEqual(TECH_RESEARCH_HOURS, 20.0, places=3)
        self.assertAlmostEqual(WOOD_WORKSHOP_SPEC[8], 24.0, places=3)
        self.assertAlmostEqual(TIER_SPEED_1H[0], 1.40, places=2)
        self.assertAlmostEqual(TIER_SPEED_1H[1], 6.125, places=3)
        self.assertAlmostEqual(MUTANT_SPEED_1H, 21.0, places=2)
        self.assertAlmostEqual(GIANT_SPEED_1H, 14.0, places=2)

        g_br = extract_map_graph(generate_procedural_vanilla_map(seed=20201, theme_id=THEME_BR, grid_n=128))
        g_ds = extract_map_graph(generate_procedural_vanilla_map(seed=20202, theme_id=THEME_DS, grid_n=128))
        with tempfile.TemporaryDirectory() as td:
            npz_path = Path(td) / "v20.npz"
            pack_graphs_to_npz([g_br, g_ds], npz_path)
            env = BatchVanillaCoopEnv(
                npz_path, batch_size=4, device="cpu", domain_rand_scale=0.0, strictness_level=1.0,
                coop_interference=False, seed=42, spatial_zombie_sim=False,
            )
            env.reset()
            # 2. Exact DS WatchRange * 1.1 theme multiplier
            env.map_idx[:] = torch.tensor([0, 1, 0, 1], dtype=torch.long)
            env.reset()
            for bi in range(4):
                expected_vis = 1.10 if int(env.c_meta[env.map_idx[bi], 0].item()) == THEME_DS else 1.00
                self.assertAlmostEqual(float(env.vis_mul[bi].item()), expected_vis, places=3)

            # 3. Exact brownout (`energy_free < 0` -> pwr_ok = 0.0 on ALL powered turrets, both sng & aoe!)
            env.reset()
            env.reg_controlled[:] = True
            env.reg_explored[:] = 1.0
            env.army[:] = 0.0
            vc = int(torch.nonzero(env.chk_valid[0], as_tuple=False)[0].item())
            env.chk_wall_tier[:, vc] = 2.0
            env.chk_wall_hp[:, vc] = 2000.0
            env.chk_single_dps[:, vc] = 50.0  # Massive Ballista DPS
            env.chk_aoe_dps[:, vc] = 50.0     # Massive ShockTower DPS
            env.energy_free[0] = 10.0         # Powered
            env.energy_free[1] = -5.0         # Brownout -> 0.0 DPS!
            env.killed_btk[:] = 0.0
            env._adjudicate_chokepoint_clash(
                torch.tensor([0, 1], dtype=torch.long),
                torch.tensor([vc, vc], dtype=torch.long),
                torch.tensor([60.0, 60.0], dtype=torch.float32),
                clash_hours=4.0,
                is_mutant_rush=False,
                is_final_swarm=False,
                army_split_mul=torch.ones(2),
            )
            self.assertGreater(float(env.killed_btk[0].item()), 59.0, "Powered turrets must clear 60 BTK!")
            self.assertAlmostEqual(float(env.killed_btk[1].item()), 0.0, places=3, msg="Brownout must shut off BOTH single & AOE turrets (0.0 DPS)!")

            # 4. Exact WallStone stone cost (zero free Stone Walls when def_tech >= 2!) & exact 20.0h split TechStoneWall duration
            env.reset()
            env.facility_tier.fill_(2)
            env.def_tech.fill_(1)
            env.stock[:, 0] = 3000.0
            env.step(torch.full((4,), ACT_RESEARCH_DEFENSE_TECH, dtype=torch.long), env.home_reg)
            self.assertAlmostEqual(float(env.q_rem_h[0, 0].item()), 20.0, places=2)

            env.reset()
            env.reg_controlled[:] = True
            env.reg_explored[:] = 1.0
            env.reg_power_cov[:] = 1.0
            env.def_tech.fill_(2)
            env.next_wave_hour.copy_(env.hour + 12)
            env.stock[:, 0] = 2500.0
            env.stock[:, 1] = 100.0
            env.stock[:, 2] = 0.0  # Zero stone -> CANNOT build Tier-2 Stone Wall!
            env.workers_free.fill_(20.0)
            env.energy_free.fill_(40.0)
            vc_fr = int(torch.nonzero(env.chk_valid[0], as_tuple=False)[0].item())
            u_c = int(env.chk_edges[0, vc_fr, 0].item())
            v_c = int(env.chk_edges[0, vc_fr, 1].item())
            env.reg_controlled[:, v_c] = False
            env.hour.copy_(env.max_hours - 100)  # Late seal mode -> requires wall
            self.assertFalse(bool(env.observe().target_mask[0, ACT_FORTIFY_CHOKEPOINT, 36 + vc_fr].item()), "Stone Wall must require real Stone!")
            env.stock[:, 2] = 80.0
            self.assertTrue(bool(env.observe().target_mask[0, ACT_FORTIFY_CHOKEPOINT, 36 + vc_fr].item()))
            s_before = float(env.stock[0, 2].item())
            env.step(torch.full((4,), ACT_FORTIFY_CHOKEPOINT, dtype=torch.long), torch.full((4,), 36 + vc_fr, dtype=torch.long))
            self.assertLess(float(env.stock[0, 2].item()), s_before - 10.0, "Fortifying with Stone Wall must actually deduct Stone!")

            # 5. Dead unit & destroyed house economy ledger refunds + zero phantom +2 infected when frac=0
            env.reset()
            env.army[0] = torch.tensor([2.0, 2.0, 2.0, 1.0])
            w_pre, f_pre = float(env.workers_free[0].item()), float(env.food_free[0].item())
            env._refund_lost_units(torch.tensor([0]), torch.tensor([[1.0, 1.0, 1.0, 1.0]]))
            self.assertAlmostEqual(float(env.workers_free[0].item()), w_pre + 4.0, places=2)
            self.assertAlmostEqual(float(env.food_free[0].item()), f_pre + 4.0, places=2)  # 0+1+1+2 = 4 food

            env.reg_tents[0, 0] = 2.0
            env.reg_houses[0, 0] = 2.0
            env.colonists_infected[0] = 0.0
            w_h0, f_h0, e_h0 = float(env.workers_free[0].item()), float(env.food_free[0].item()), float(env.energy_free[0].item())
            env._damage_houses_in_region(torch.tensor([0]), torch.tensor([0]), 0.0)
            self.assertAlmostEqual(float(env.colonists_infected[0].item()), 0.0, places=3, msg="0% damage must NOT add phantom +2 infected!")
            env._damage_houses_in_region(torch.tensor([0]), torch.tensor([0]), 0.5)  # 1 Tent lost: -2 wkr, +4 food, +1*em eng
            self.assertAlmostEqual(float(env.workers_free[0].item()), w_h0 - 2.0, places=2)
            self.assertGreater(float(env.food_free[0].item()), f_h0 + 3.0)
            self.assertGreater(float(env.energy_free[0].item()), e_h0 + 0.5)

            # 6. Symmetric `inner_exp` in `gar_cand` when `v_ctrl & ~u_ctrl`
            env.reset()
            env.reg_controlled[:] = False
            env.reg_explored[:] = 0.0
            env.reg_controlled[:, v_c] = True
            env.reg_explored[:, v_c] = 1.0   # Controlled side v_c explored; enemy side u_c is 0.0!
            env.army[:, 0] = 8.0
            env.hour.fill_(100)
            env.last_garrison_h.fill_(0)
            env.garrisoned_chk.fill_(-1)
            obs_gar = env.observe()
            self.assertTrue(bool(obs_gar.target_mask[0, ACT_GARRISON_CHOKEPOINT, 36 + vc_fr].item()), "gar_cand must check controlled inner_exp symmetrically!")

            # 7. Exact vanilla 0.2973 `reg_noise` decay per 3.5s hour
            env.reset()
            env.next_wave_hour.fill_(99999)
            env.reg_noise[0, 0] = 100.0
            env.dt_decision = 1
            env.step(torch.full((4,), 2, dtype=torch.long), env.home_reg)
            self.assertAlmostEqual(float(env.reg_noise[0, 0].item()), 29.73, places=1)

            # 8. Audit P0-1..P0-6 Regression Guards:
            #    (a) Simultaneous same-env `_complete_queue_items` completions MUST accumulate via `index_add_` (no silent drop!)
            from tab_ai_prep.surrogate_env import Q_FOOD, Q_OUTPOST_CHK
            env.reset()
            f0_dup = float(env.food_free[0].item())
            env._complete_queue_items(
                torch.tensor([0, 0], dtype=torch.long),
                torch.tensor([Q_FOOD, Q_FOOD], dtype=torch.long),
                torch.tensor([0, 0], dtype=torch.long),
                torch.tensor([40.0, 14.0]),
                torch.tensor([0.0, 0.0]),
            )
            self.assertAlmostEqual(float(env.food_free[0].item()), f0_dup + 54.0, places=2, msg="Duplicate-index queue completion must NOT drop Farm +40 food!")

            #    (b) WatchTowerWood (`Q_OUTPOST_CHK`, v1=-1) MUST NOT write fake `chk_wall_hp` (prevents melee invincibility!)
            env.chk_wall_hp.zero_()
            env.chk_wall_tier.zero_()
            env._complete_queue_items(
                torch.tensor([0], dtype=torch.long),
                torch.tensor([Q_OUTPOST_CHK], dtype=torch.long),
                torch.tensor([vc_fr], dtype=torch.long),
                torch.tensor([-1.0]),
                torch.tensor([0.0]),
            )
            self.assertEqual(float(env.chk_wall_hp[0, vc_fr].item()), 0.0, "WatchTowerWood must NOT set chk_wall_hp!")
            self.assertEqual(float(env.chk_wt_cnt[0, vc_fr].item()), 1.0)

            #    (c) Unbundled `unit_tech` observation distinguishes 2 (`0.667`) vs 3 (`1.0`)!
            env.unit_tech[0] = 2
            env.unit_tech[1] = 3
            obs_ut = env.observe()
            self.assertAlmostEqual(float(obs_ut.global_feat[0, 28].item()), 2.0 / 3.0, places=3)
            self.assertAlmostEqual(float(obs_ut.global_feat[1, 28].item()), 1.0, places=3)

            #    (d) Fully walled choke (`tier=3.0`) at `prog >= 0.70` STILL allows adding Executors/turrets!
            env.reg_controlled[:] = True
            env.reg_controlled[:, v_c] = False
            env.reg_explored[:] = 1.0
            env.reg_power_cov[:] = 1.0
            env.def_tech.fill_(3)
            env.chk_wall_tier[:, vc_fr] = 3.0
            env.chk_aoe_dps[:, vc_fr] = 0.0
            env.chk_single_dps[:, vc_fr] = 0.0
            env.hour.copy_(env.max_hours - 80)
            env.stock[:, 0] = 3000.0
            env.stock[:, 3] = 50.0
            env.stock[:, 4] = 50.0
            env.workers_free.fill_(30.0)
            env.energy_free.fill_(50.0)
            self.assertTrue(bool(env.observe().target_mask[0, ACT_FORTIFY_CHOKEPOINT, 36 + vc_fr].item()), "Full-walled choke must still allow adding turrets!")

            # 9. Stage 2 v27_econ_doctrine Regression Guards:
            #    (a) Bank unlocks at ft=2, colonists>=400 BEFORE WareHouse and fits in 2000G/50W/50S CC base cap!
            #    (b) Wave-2 TrapStakes stays legal alongside Ballista (`def_tech==1` when `trap_tech_done` or short on gold)!
            #    (c) Peacetime Fortify masks OUT dead interior chokes (`u_ctrl & v_ctrl`) whenever frontier chokes exist!
            from tab_ai_prep.surrogate_env import ACT_BUILD_TECH_FACILITY
            env.reset()
            env.strictness = 0.0
            env.next_wave_hour.fill_(99999)
            env.facility_tier.fill_(2)
            env.market_built.fill_(True)
            env.warehouse_count.zero_()
            env.bank_built.fill_(False)
            env.colonists.fill_(420.0)
            env.stock[:, 0] = 1900.0
            env.stock[:, 1] = 50.0
            env.stock[:, 2] = 50.0
            env.workers_free.fill_(20.0)
            env.energy_free.fill_(30.0)
            self.assertTrue(bool(env.observe().action_mask[:, ACT_BUILD_TECH_FACILITY].all().item()), "TechBank/Bank must be legal at 420p without WareHouse inside 2000G/50W/50S!")
            env.step(torch.full((4,), ACT_BUILD_TECH_FACILITY, dtype=torch.long), env.home_reg)
            self.assertTrue(bool(env.bank_tech_done[0].item()), "Step 1 must research TechBank (800G)!")
            env.step(torch.full((4,), ACT_BUILD_TECH_FACILITY, dtype=torch.long), env.home_reg)
            self.assertTrue(bool(env.bank_built[0].item()), "420p StoneWorkshop colony must build Bank before WareHouse!")
            self.assertEqual(int(env.warehouse_count[0].item()), 0)

            # (b) Wave-2 TrapStakes + Ballista synergy (`def_tech == 1`, `trap_tech_done == True`)
            env.reset()
            env.strictness = 0.0
            env.reg_controlled[:] = False
            env.reg_controlled[:, u_c] = True
            env.reg_explored[:] = 1.0
            env.reg_power_cov[:] = 1.0
            env.reg_wood_built[:, u_c] = 1.0
            env.facility_tier.fill_(1)
            env.def_tech.fill_(1)
            env.trap_tech_done[0] = True   # Unlocked on Wave 1 -> still places TrapStakes on Wave 2!
            env.trap_tech_done[1] = False  # Never researched traps & has Ballista funds -> builds Ballista directly!
            env.wave_index.fill_(2)
            env.hour.fill_(360)
            env.next_wave_hour.fill_(366)  # 6h <= exact vanilla 8h W1-9 warning window!
            c_xy_v27 = env.chk_static[0, vc_fr, 1:3] - env.reg_cent[0, env.home_reg[0]]
            env.wave_angle.fill_(float(torch.atan2(c_xy_v27[1], c_xy_v27[0]).item()))
            env.stock[:, 0] = 900.0
            env.stock[:, 1] = 50.0
            env.workers_free.fill_(10.0)
            env.energy_free.fill_(20.0)
            env.step(torch.full((4,), ACT_FORTIFY_CHOKEPOINT, dtype=torch.long), torch.full((4,), 36 + vc_fr, dtype=torch.long))
            self.assertGreater(float(env.chk_trap_hp[0, vc_fr].item()), 1200.0, "Wave-2 def_tech=1 with trap_tech_done must lay TrapStakes!")
            self.assertAlmostEqual(float(env.chk_trap_hp[1, vc_fr].item()), 0.0, places=2, msg="Wave-2 def_tech=1 without trap_tech_done & affordable Ballista must NOT force TechTrapStakes!")
            self.assertGreater(float(env.chk_single_dps[1, vc_fr].item()), 1.5)

            # (c) Peacetime Fortify masks out interior chokes (`u_ctrl & v_ctrl`) when frontier chokes exist
            env.reset()
            u_c2 = int(env.chk_edges[0, vc_fr, 0].item())
            v_c2 = int(env.chk_edges[0, vc_fr, 1].item())
            env.reg_controlled[:] = False
            env.reg_controlled[:, u_c2] = True
            env.reg_controlled[:, v_c2] = True  # Make vc_fr an INTERIOR choke on current map_idx!
            env.reg_explored[:] = 1.0
            env.reg_power_cov[:] = 1.0
            env.def_tech.fill_(1)
            env.hour.fill_(300)
            env.next_wave_hour.fill_(99999)
            env.stock[:, 0] = 900.0
            env.stock[:, 1] = 50.0
            env.workers_free.fill_(10.0)
            env.energy_free.fill_(20.0)
            obs_int = env.observe()
            has_fr_env = bool((env.chk_valid[0] & (env.reg_controlled[0, env.chk_edges[0, :, 0].clamp(0, 35)] ^ env.reg_controlled[0, env.chk_edges[0, :, 1].clamp(0, 35)])).any().item())
            self.assertTrue(has_fr_env)
            self.assertFalse(bool(obs_int.target_mask[0, ACT_FORTIFY_CHOKEPOINT, 36 + vc_fr].item()), "Peacetime Fortify must NOT allow Ballista spam on dead interior chokes!")


if __name__ == "__main__":
    unittest.main()
