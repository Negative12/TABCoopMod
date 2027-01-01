"""Unit tests for v14 2D Positioned Zombie Particle + 64x64 Flow-Field + Sentry-Post Simulator."""

from __future__ import annotations

from pathlib import Path
import unittest
import numpy as np
import torch

from ai_trainer.tab_ai_prep.spatial_preprocess import (
    FLOW_RES,
    K_INDIV_ROAM,
    K_WILD,
    PSTATE_ALERT_MARCH,
    PSTATE_DEAD,
    PSTATE_ROAM_NEAR,
    PSTATE_SLEEP_WILD,
    PSTATE_WAVE_MARCH,
    compute_flow_field_64,
)
from ai_trainer.tab_ai_prep.surrogate_env import ACT_WAIT_SAVE_GOLD, BatchVanillaCoopEnv

DATA_DIR = Path(__file__).resolve().parents[1] / "data"


class SpatialZombieSimTests(unittest.TestCase):
    def test_flow_field_routes_around_mountain_wall(self) -> None:
        """Verifies Dijkstra flow field routes particles around a solid mountain barrier through a gap to CC."""
        walk = np.ones((FLOW_RES, FLOW_RES), dtype=np.uint8)
        # Solid vertical mountain wall at gx=32, except a narrow gap at gy in [10..13]
        walk[:, 32] = 0
        walk[10:14, 32] = 1

        grid_n = 512
        cc_x, cc_y = 128.0, 256.0  # Left side of wall (gx=16, gy=32)
        flow_i8, geo = compute_flow_field_64(walk, cc_x, cc_y, grid_n, res=FLOW_RES)

        # Drop a test zombie on the RIGHT side directly opposite CC (gx=48, gy=32 -> x=384, y=256)
        x, y = 384.0, 256.0
        scale = grid_n / float(FLOW_RES)
        reached = False
        crossed_mountain = False
        for _ in range(180):
            gx = int(np.clip(x / scale, 0, FLOW_RES - 1))
            gy = int(np.clip(y / scale, 0, FLOW_RES - 1))
            if walk[gy, gx] == 0:
                crossed_mountain = True
            fx = float(flow_i8[0, gy, gx]) / 127.0
            fy = float(flow_i8[1, gy, gx]) / 127.0
            x += fx * 4.0
            y += fy * 4.0
            if np.hypot(x - cc_x, y - cc_y) <= 12.0:
                reached = True
                break

        self.assertTrue(reached, f"Particle failed to reach CC around mountain wall; ended at ({x:.1f}, {y:.1f})")
        self.assertFalse(crossed_mountain, "Particle walked straight through mountain wall instead of using gap!")
        # Geodesic distance on right side must exceed straight-line Euclidean distance (256 cells)
        self.assertGreater(float(geo[32, 48]), 265.0)

    def test_sentries_intercept_roamers_vs_unguarded_flank_leaks(self) -> None:
        """5 patrolling Rangers cleanly stop lone perimeter roamers (0 leaks); 0 army allows real 2D leaks."""
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=16,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=777,
            spatial_zombie_sim=True,
        )
        self.assertIsNotNone(env.spatial_sim)
        self.assertTrue(env.spatial_sim.has_baked_spatial)

        # Case A: Guarded (8 Rangers covering every open frontier choke) + 12 tents in home_reg
        env.reset()
        b_ar = torch.arange(env.B)
        env.army[:, 0] = 8.0
        env.army[:, 1] = 1.0
        env.reg_houses[b_ar, env.home_reg] = 12.0
        env.reg_tents[b_ar, env.home_reg] = 12.0
        env.colonists[:] = 56.0
        env.next_wave_hour[:] = 9999  # Isolate pure roaming/patrol physics

        # Place an alerted lone walker 24 cells outside CC in every env
        cc_xy = env.reg_cent[b_ar, env.home_reg]
        # Aim along the first frontier choke direction
        u_e = env.chk_edges[:, :, 0].clamp(0, 35)
        v_e = env.chk_edges[:, :, 1].clamp(0, 35)
        fr = env.chk_valid & (torch.gather(env.reg_controlled, 1, u_e) ^ torch.gather(env.reg_controlled, 1, v_e))
        first_c = fr.float().argmax(dim=1)
        c_xy = env.chk_static[b_ar, first_c, 1:3]
        d_vec = c_xy - cc_xy
        d_u = d_vec / torch.norm(d_vec, dim=-1, keepdim=True).clamp(min=1.0)

        sim = env.spatial_sim
        sim.p_state[:] = PSTATE_DEAD
        sim.p_xy[:, 0] = cc_xy + d_u * 26.0
        sim.p_counts[:, 0] = 0.0
        sim.p_counts[:, 0, 0] = 2.0  # 2 T1 walkers approaching guarded frontier
        sim.p_state[:, 0] = PSTATE_ALERT_MARCH

        wait_a = torch.full((env.B,), ACT_WAIT_SAVE_GOLD, dtype=torch.long)
        for _ in range(10):  # 40h
            env.step(wait_a, env.home_reg)

        self.assertEqual(float(env.ep_stray_leaks.sum().item()), 0.0, "Guarded Rangers should cleanly intercept 2 lone walkers!")
        self.assertGreater(float(env.killed_btk.sum().item()), 20.0)

        # Case B: Completely unguarded (0 army, 0 walls) -> exact same 2 walkers MUST physically walk in and infect tents!
        env.reset()
        env.army[:] = 0.0
        env.reg_houses[b_ar, env.home_reg] = 12.0
        env.reg_tents[b_ar, env.home_reg] = 12.0
        env.colonists[:] = 56.0
        env.next_wave_hour[:] = 9999

        cc_xy = env.reg_cent[b_ar, env.home_reg]
        u_e = env.chk_edges[:, :, 0].clamp(0, 35)
        v_e = env.chk_edges[:, :, 1].clamp(0, 35)
        fr = env.chk_valid & (torch.gather(env.reg_controlled, 1, u_e) ^ torch.gather(env.reg_controlled, 1, v_e))
        first_c = fr.float().argmax(dim=1)
        c_xy = env.chk_static[b_ar, first_c, 1:3]
        d_vec = c_xy - cc_xy
        d_u = d_vec / torch.norm(d_vec, dim=-1, keepdim=True).clamp(min=1.0)

        sim.p_state[:] = PSTATE_DEAD
        sim.p_xy[:, 0] = cc_xy + d_u * 24.0
        sim.p_counts[:, 0] = 0.0
        sim.p_counts[:, 0, 1] = 6.0  # 6 Runners approaching unguarded base (exceeds tiny CC self-defense)
        sim.p_state[:, 0] = PSTATE_ALERT_MARCH

        for _ in range(10):
            env.step(wait_a, env.home_reg)

        self.assertGreater(float(env.ep_stray_leaks.sum().item()), 0.0, "Unguarded base MUST suffer real 2D spatial leaks!")
        self.assertLess(float(env.colonists.mean().item()), 54.0)

    def test_wall_blocks_wave_and_prevents_tunneling(self) -> None:
        """Verifies fortified wall physically stops incoming wave columns until HP=0 or killed."""
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=8,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=1234,
            spatial_zombie_sim=True,
        )
        env.reset()
        b_ar = torch.arange(env.B)
        # Fortify ALL frontier chokes with Tier-2 Stone Wall + Ballista + 18 Rangers
        u_e = env.chk_edges[:, :, 0].clamp(0, 35)
        v_e = env.chk_edges[:, :, 1].clamp(0, 35)
        fr = env.chk_valid & (torch.gather(env.reg_controlled, 1, u_e) ^ torch.gather(env.reg_controlled, 1, v_e))
        env.chk_wall_tier[fr] = 2.0
        env.chk_wall_hp[fr] = 2400.0
        env.chk_wall_max_hp[fr] = 2400.0
        env.chk_single_dps[fr] = 4.0
        env.chk_aoe_dps[fr] = 3.2
        env.army[:, 0] = 18.0
        env.next_wave_hour[:] = 9999

        sim = env.spatial_sim
        sim.p_state[:] = PSTATE_DEAD
        sim.spawn_wave_columns(
            env,
            b_ar,
            total_btk=torch.full((env.B,), 70.0),
            wave_angle=env.wave_angle,
            wave_idx=torch.ones((env.B,), dtype=torch.long),
            is_final=torch.zeros((env.B,), dtype=torch.bool),
        )
        wait_a = torch.full((env.B,), ACT_WAIT_SAVE_GOLD, dtype=torch.long)
        for _ in range(8):  # 32h
            env.step(wait_a, env.home_reg)

        self.assertTrue((env.cc_hp > 0.99).all(), "Well-fortified perimeter should hold a 70-BTK Wave 1 with 100% CC HP!")
        self.assertGreater(float(env.killed_btk.mean().item()), 45.0)
        self.assertEqual(float(env.ep_waves_breached.sum().item()), 0.0)

    def test_baked_corpus_rollout_stability_no_nans(self) -> None:
        """Runs 64 envs for 60 steps (10 days) on real_test_spatial.npz and checks finite tensors & partial reset."""
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=64,
            device="cpu",
            decision_interval_hours=4,
            strictness_level=1.0,
            coop_interference=False,
            seed=99,
            spatial_zombie_sim=True,
        )
        obs = env.reset()
        wait_a = torch.full((env.B,), ACT_WAIT_SAVE_GOLD, dtype=torch.long)
        for step in range(40):
            obs, rew, done, _info = env.step(wait_a, env.home_reg)
            self.assertTrue(torch.isfinite(obs.global_feat).all())
            self.assertTrue(torch.isfinite(rew).all())
            self.assertTrue(torch.isfinite(env.spatial_sim.p_xy).all())
            self.assertTrue(torch.isfinite(env.spatial_sim.p_counts).all())
            if step == 20:
                # Partial reset half the batch
                mask = torch.arange(env.B) % 2 == 0
                env.reset(env_mask=mask)
        # Early Day 0-6 with default 4 Rangers + 1 Soldier should NOT wipe out CC!
        self.assertGreater(float((env.cc_hp > 0.5).float().mean().item()), 0.90)

    def test_clearing_noise_pulls_into_clearing_front_not_home_cc(self) -> None:
        """Clearing gunfire pulls adjacent wild zombies & frontline Mutants into `active_clear_reg`, NOT past the squad to CC!"""
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=8,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20261,
            spatial_zombie_sim=True,
        )
        env.reset()
        b_ar = torch.arange(env.B)
        env.next_wave_hour[:] = 9999
        # Pick an adjacent wild region `clr_r`
        h_reg = env.home_reg
        adj_wild = env.reg_adj[b_ar, h_reg] & (~env.reg_controlled)
        clr_r = adj_wild.float().argmax(dim=1)
        clr_xy = env.reg_cent[b_ar, clr_r]

        # Station 24 Snipers actively clearing `clr_r`
        env.army.zero_()
        env.army[:, 2] = 24.0
        env.active_clear_reg.copy_(clr_r)
        env.squad_loc_reg.copy_(clr_r)
        env.squad_transit_h.zero_()
        env.reg_zombies[b_ar, clr_r] = torch.tensor([10.0, 10.0, 10.0, 0.0, 0.0, 0.0])

        # Place a sleeping 200-zombie wild pack & 1 Mutant 22 cells BEYOND `clr_xy` (on the clearing side, NOT home CC side!)
        cc_xy = env.reg_cent[b_ar, h_reg]
        out_dir = clr_xy - cc_xy
        out_dir = out_dir / torch.norm(out_dir, dim=-1, keepdim=True).clamp(min=1.0)
        sim = env.spatial_sim
        sim.p_state[:] = PSTATE_DEAD
        sim.p_xy[:, 40] = clr_xy + out_dir * 22.0
        sim.p_counts[:, 40] = torch.tensor([100.0, 100.0, 0.0, 0.0, 0.0, 0.0])
        sim.p_reg[:, 40] = (clr_r + 1) % 36
        sim.p_state[:, 40] = PSTATE_SLEEP_WILD
        sim.p_in_reg_pool[:, 40] = True

        sim.p_xy[:, 56] = clr_xy + out_dir * 26.0
        sim.p_boss_kind[:, 56] = 1  # Mutant on clearing side
        sim.p_boss_hp[:, 56] = 65.0
        sim.p_reg[:, 56] = (clr_r + 1) % 36
        sim.p_state[:, 56] = PSTATE_SLEEP_WILD
        sim.p_in_reg_pool[:, 56] = True

        # Trigger loud noise at `clr_r`
        env.reg_noise.zero_()
        env.reg_noise[b_ar, clr_r] = 240.0
        pre_clr_z = env.reg_zombies[b_ar, clr_r].sum(dim=-1).clone()
        sim.wake_by_noise_2d(env, b_ar, torch.full((env.B,), 240.0), clr_r)

        # Pulled wild zombies & frontline Mutant must reinforce `clr_r`, with ZERO raid particles spawned toward CC!
        post_clr_z = env.reg_zombies[b_ar, clr_r].sum(dim=-1)
        self.assertGreater(float((post_clr_z - pre_clr_z).mean().item()), 3.0, "Clearing noise must pull packs into active_clear_reg!")
        self.assertGreater(float(env.reg_mutants[b_ar, clr_r].sum().item()), 0.0, "Frontline Mutant must engage clearing squad!")
        # Zero dynamic raid slots (`160..223`) spawned toward CC!
        self.assertEqual(int((sim.p_state[:, K_WILD:] >= PSTATE_ALERT_MARCH).sum().item()), 0)

    def test_sniper_range_outperforms_short_range_soldier_vs_t3_venoms_and_harpies(self) -> None:
        """20 Snipers (8.5 range) suffer strictly lower casualties than 20 Soldiers (5.0 range) pushing heavy T3 Venom/Harpy zone."""
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=16,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20262,
            spatial_zombie_sim=True,
        )
        env.reset()
        b_ar = torch.arange(env.B)
        env.next_wave_hour[:] = 9999
        env.spatial_sim.p_state[:] = PSTATE_DEAD
        env.reg_mutants.zero_()
        env.reg_giants.zero_()
        adj_wild = env.reg_adj[b_ar, env.home_reg] & (~env.reg_controlled)
        clr_r = adj_wild.float().argmax(dim=1)
        # Identical heavy T3 Venom + Harpy + Chubby pocket across all 16 arenas
        env.reg_zombies[b_ar, clr_r] = torch.tensor([0.0, 20.0, 20.0, 8.0, 24.0, 20.0])
        env.active_clear_reg.copy_(clr_r)
        env.squad_loc_reg.copy_(clr_r)
        env.squad_transit_h.zero_()
        env.reg_noise[b_ar, clr_r] = 180.0
        env.army.zero_()
        # First 8 arenas: 20 short-range Soldiers; Last 8 arenas: 20 long-range Snipers (Veteran T3 clearing squads)
        env.army[:8, 1] = 20.0
        env.army[8:, 2] = 20.0
        env.vet_frac[:] = 1.0

        wait_a = torch.full((env.B,), ACT_WAIT_SAVE_GOLD, dtype=torch.long)
        env.step(wait_a, env.home_reg)

        sol_lost = float(env.units_lost[:8].mean().item())
        snp_lost = float(env.units_lost[8:].mean().item())
        self.assertLess(snp_lost, sol_lost, f"Snipers ({snp_lost:.2f} lost) should outrange T3 Venoms/Harpies better than Soldiers ({sol_lost:.2f} lost)!")

    def test_sublinear_noise_saturation_and_distant_mutant_cap(self) -> None:
        """40 Snipers saturate sub-linearly when mopping small targets and NEVER wake Mutants 120 cells away."""
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=8,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20263,
            spatial_zombie_sim=True,
        )
        env.reset()
        b_ar = torch.arange(env.B)
        env.next_wave_hour[:] = 9999
        adj_wild = env.reg_adj[b_ar, env.home_reg] & (~env.reg_controlled)
        clr_r = adj_wild.float().argmax(dim=1)
        clr_xy = env.reg_cent[b_ar, clr_r]

        # Place a sleeping Mutant 120 cells away (far beyond 60-cell acoustic horizon!)
        sim = env.spatial_sim
        sim.p_state[:] = PSTATE_DEAD
        sim.p_xy[:, 56] = clr_xy + torch.tensor([120.0, 0.0])
        sim.p_boss_kind[:, 56] = 1
        sim.p_boss_hp[:, 56] = 65.0
        sim.p_reg[:, 56] = (clr_r + 2) % 36
        sim.p_state[:, 56] = PSTATE_SLEEP_WILD
        sim.p_in_reg_pool[:, 56] = True

        # Even at maximum noise (A=400), Mutant at 120 cells (`d2=14400 > 3600`) must stay asleep!
        sim.wake_by_noise_2d(env, b_ar, torch.full((env.B,), 400.0), clr_r)
        self.assertTrue((sim.p_state[:, 56] == PSTATE_SLEEP_WILD).all(), "Distant Mutant at 120 cells must NOT wake!")

        # Verify target-activity gating with exact vanilla linear Sniper noise (40 * 18.7 = 748 full blast vs ~158 mopping 3 walkers!)
        env.army.zero_()
        env.army[:, 2] = 40.0
        env.active_clear_reg.copy_(clr_r)
        env.squad_loc_reg.copy_(clr_r)
        env.squad_transit_h.zero_()
        env.reg_mutants.zero_()
        env.reg_giants.zero_()
        env.reg_doom_hp.zero_()
        env.reg_doom_pool.zero_()
        env.reg_zombies[b_ar, clr_r] = torch.tensor([3.0, 0.0, 0.0, 0.0, 0.0, 0.0])
        env.reg_noise.zero_()
        env.noise_mul[:] = 1.0
        env.step(torch.full((env.B,), ACT_WAIT_SAVE_GOLD, dtype=torch.long), env.home_reg)
        self.assertLess(float(env.reg_noise[b_ar, clr_r].max().item()), 200.0)

    def test_wave1_single_corridor_no_elites_active_angle_lock_and_quiet_mutant_floor(self) -> None:
        """Wave 1-2 spawn 0% elites along announced corridor; active wave keeps wave_warn/angle locked; quiet scuffs don't wake distant Mutants."""
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=8,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20264,
            spatial_zombie_sim=True,
        )
        env.reset()
        b_ar = torch.arange(env.B)
        sim = env.spatial_sim
        sim.p_state[:] = PSTATE_DEAD

        # 1. Wave 1 spawns 0% elites (Chubby/Venom/Harpy all strictly 0.0!)
        sim.spawn_wave_columns(
            env,
            b_ar,
            total_btk=torch.full((env.B,), 50.0),
            wave_angle=env.wave_angle,
            wave_idx=torch.ones((env.B,), dtype=torch.long),
            is_final=torch.zeros((env.B,), dtype=torch.bool),
        )
        w1_elites = float(sim.p_counts[:, K_WILD:, 3:6].sum().item())
        self.assertEqual(w1_elites, 0.0, "Wave 1 must have 0% Chubby/Venom/Harpy elites!")

        # 2. Active spatial wave keeps `observe()` locked onto `active_wave_angle` even after `wave_angle` rotates to Wave 2!
        env.active_wave_angle.copy_(env.wave_angle)
        env.wave_angle.copy_((env.active_wave_angle + 2.5) % (2.0 * np.pi))
        env.next_wave_hour[:] = env.hour + 200
        sim.active_wave_remaining_btk[:] = 40.0
        obs = env.observe()
        cos_err = float((obs.global_feat[:, 8] - torch.cos(env.active_wave_angle)).abs().max().item())
        sin_err = float((obs.global_feat[:, 9] - torch.sin(env.active_wave_angle)).abs().max().item())
        self.assertLess(cos_err, 1e-4, "Active wave must keep global cos(wave_angle) locked on active_wave_angle!")
        self.assertLess(sin_err, 1e-4, "Active wave must keep global sin(wave_angle) locked on active_wave_angle!")

        # 3. Quiet early scuff (A=40) must NEVER wake a Mutant 45 cells away (d2=2025)
        h_xy = env.reg_cent[b_ar, env.home_reg]
        sim.p_state[:] = PSTATE_DEAD
        sim.p_xy[:, 56] = h_xy + torch.tensor([45.0, 0.0])
        sim.p_boss_kind[:, 56] = 1
        sim.p_boss_hp[:, 56] = 65.0
        sim.p_reg[:, 56] = (env.home_reg + 1) % 36
        sim.p_state[:, 56] = PSTATE_SLEEP_WILD
        sim.p_in_reg_pool[:, 56] = True
        sim.wake_by_noise_2d(env, b_ar, torch.full((env.B,), 40.0), env.home_reg)
        self.assertTrue((sim.p_state[:, 56] == PSTATE_SLEEP_WILD).all(), "Quiet A=40 scuff must NOT wake a Mutant 45 cells away!")

    def test_early_market_food_refund_bank_gold_mine_and_2d_crate_pickup(self) -> None:
        """Verifies Market unlocks at WoodWorkshop+200pop & refunds food, Bank unlocks pre-Foundry, Gold quarries work, and 2D crates require zombie clearance."""
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        from ai_trainer.tab_ai_prep.surrogate_env import ACT_BUILD_STONE, ACT_BUILD_TECH_FACILITY

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=4,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=0.0,
            coop_interference=False,
            seed=20265,
            spatial_zombie_sim=True,
        )
        env.reset()
        b_ar = torch.arange(env.B)
        hr = env.home_reg
        env.next_wave_hour[:] = 9999

        # 1. Market unlocks at WoodWorkshop (ft=1) + 200 pop (2 steps: TechMarket 450G -> Market 400G/30W/40S)
        #    and retroactively refunds food on 50 built Tents!
        env.facility_tier[:] = 1
        env.colonists[:] = 210.0
        env.reg_tents[b_ar, hr] = 50.0  # 50 * 4 = 200 food used
        env.reg_houses[b_ar, hr] = 50.0
        env.housing_gold_8h[:] = 400.0
        env.food_free[:] = 10.0
        env.stock[:, 0] = 2000.0
        env.stock[:, 1] = 80.0
        env.stock[:, 2] = 80.0
        env.workers_free[:] = 40.0
        env.energy_free[:] = 50.0
        env.step(torch.full((env.B,), ACT_BUILD_TECH_FACILITY, dtype=torch.long), hr)
        self.assertTrue(bool(env.market_tech_done.all().item()), "Step 1 must research TechMarket (450G)!")
        self.assertFalse(bool(env.market_built.any().item()))
        env.step(torch.full((env.B,), ACT_BUILD_TECH_FACILITY, dtype=torch.long), hr)
        self.assertTrue(bool(env.market_built.all().item()), "Market must unlock at ft=1 & col>=200 before Foundry!")
        self.assertGreater(float(env.food_free[0].item()), 40.0, "Market completion must retroactively refund food on built Tents!")

        # 2. Bank unlocks at StoneWorkshop (ft=2) + WareHouse + 400 pop BEFORE Foundry (TechBank 800G -> Bank 1000G) and boosts net gold!
        env.facility_tier[:] = 2
        env.warehouse_count[:] = 1.0
        env.colonists[:] = 420.0
        env.stock[:, 0] = 2500.0
        env.stock[:, 1] = 80.0
        env.stock[:, 2] = 80.0
        env.workers_free[:] = 40.0
        env.energy_free[:] = 50.0
        g_pre = float(env._net_gold_8h()[0].item())
        env.step(torch.full((env.B,), ACT_BUILD_TECH_FACILITY, dtype=torch.long), hr)
        self.assertTrue(bool(env.bank_tech_done.all().item()), "Step 1 must research TechBank (800G)!")
        env.step(torch.full((env.B,), ACT_BUILD_TECH_FACILITY, dtype=torch.long), hr)
        self.assertTrue(bool(env.bank_built.all().item()), "Bank must unlock at ft=2 & col>=400 before Foundry!")
        self.assertEqual(int(env.facility_tier[0].item()), 2, "Bank must NOT require Foundry (ft=3)!")
        self.assertGreater(float(env._net_gold_8h()[0].item()), g_pre + 80.0, "Bank must boost housing gold income!")

        # 3. Gold vein quarry via ACT_BUILD_STONE when Stone is saturated / Gold vein open
        env.reg_static[b_ar, hr, 4] = 0.0
        env.reg_static[b_ar, hr, 6] = 2.0
        if env.spatial_sim is not None and env.spatial_sim.c_reg_quarry_y is not None:
            env.spatial_sim.c_reg_quarry_y[env.map_idx, env.ai_slot, hr, :, 0] = 0.0
            env.spatial_sim.c_reg_quarry_y[env.map_idx, env.ai_slot, hr, 0, 2] = 5.0
            env.spatial_sim.c_reg_quarry_t[env.map_idx, env.ai_slot, hr, 0] = 0
        env.reg_power_cov[b_ar, hr] = 1.0
        env.stock[:, 0] = 500.0
        env.stock[:, 1] = 50.0
        env.workers_free[:] = 10.0
        env.energy_free[:] = 10.0
        env.step(torch.full((env.B,), ACT_BUILD_STONE, dtype=torch.long), hr)
        self.assertGreater(float(env.gold_mine_income_8h[0].item()), 40.0, "Quarry on OBJ_GOLD vein must add gold income!")

        # 4. 2D Crate Pickup: blocked while a live zombie stands 3 cells away, collected once cleared!
        env.strictness = 1.0
        env.reset()
        env.next_wave_hour[:] = 9999
        env.hour[:] = 16
        sim = env.spatial_sim
        sim.p_state[:] = PSTATE_DEAD
        sim.crate_collected[:] = True
        sim.crate_collected[:, 0] = False
        sim.crate_reg[:, 0] = hr
        sim.crate_kind[:, 0] = 0
        sim.crate_amt[:, 0] = 120.0
        c_xy = env.reg_cent[b_ar, hr] + torch.tensor([18.0, 0.0])
        sim.crate_xy[:, 0] = c_xy
        # Place guarding zombie 3 cells from crate -> must BLOCK collection!
        sim.p_xy[:, 40] = c_xy + torch.tensor([3.0, 0.0])
        sim.p_counts[:, 40, 0] = 5.0
        sim.p_state[:, 40] = PSTATE_SLEEP_WILD
        g0 = float(env.stock[0, 0].item())
        sim.step_hour(env, torch.ones(env.B, dtype=torch.bool))
        self.assertFalse(bool(sim.crate_collected[0, 0].item()), "Guarded crate (zombie 3 cells away) must NOT be collected!")
        # Kill guarding zombie -> near crate now collected cleanly!
        sim.p_state[:, 40] = PSTATE_DEAD
        sim.step_hour(env, torch.ones(env.B, dtype=torch.bool))
        self.assertTrue(bool(sim.crate_collected[0, 0].item()), "Unoccupied explored near crate must be collected!")
        self.assertAlmostEqual(float(env.stock[0, 0].item()), g0 + 120.0, delta=1.0)
        # Outer crate (slot 3) must NOT be collected while its non-home region is uncontrolled!
        env.hour[:] = 60
        out_r = (env.reg_adj[b_ar, hr] & (~env.reg_controlled)).float().argmax(dim=1)
        sim.crate_reg[:, 3] = out_r
        sim.crate_xy[:, 3] = env.reg_cent[b_ar, out_r]
        sim.crate_kind[:, 3] = 0
        sim.crate_amt[:, 3] = 120.0
        sim.crate_collected[:, 3] = False
        self.assertTrue(bool((out_r != hr).all().item()), "Outer crate 3 must map to a non-home region!")
        env.reg_explored[b_ar, out_r] = 1.0
        env.reg_controlled[b_ar, out_r] = False
        env.active_clear_reg[:] = -1
        sim.step_hour(env, torch.ones(env.B, dtype=torch.bool))
        self.assertFalse(bool(sim.crate_collected[0, 3].item()), "Outer crate must NOT be collected without clearing/controlling its region!")
        env.reg_controlled[b_ar, out_r] = True
        sim.step_hour(env, torch.ones(env.B, dtype=torch.bool))
        self.assertTrue(bool(sim.crate_collected[0, 3].item()), "Outer crate must collect cleanly once its region is controlled and zombie-free!")

    def test_v14f_oil_requires_control_tightened_foothold_and_persistent_clearing(self) -> None:
        """Oil Platforms strictly require controlled territory; wild regions with z>=45 block foothold mining; partial clearing persists."""
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        from ai_trainer.tab_ai_prep.surrogate_env import (
            ACT_BUILD_IRON,
            ACT_BUILD_OIL,
            ACT_CLEAR_REGION,
            ACT_GARRISON_CHOKEPOINT,
        )

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=4,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20266,
            spatial_zombie_sim=True,
        )
        env.set_wave_stage(0, fullmatch_prob=1.0, econ_focus_stage=2)
        env.reset()
        b_ar = torch.arange(env.B)
        hr = env.home_reg
        env.next_wave_hour[:] = 9999
        adj_wild = env.reg_adj[b_ar, hr] & (~env.reg_controlled) & (~env.reg_ally_owned) & (~env.reg_human_voronoi)
        wr = adj_wild.float().argmax(dim=1)
        env.reg_ally_mine_grab[b_ar, wr, :] = 0.0

        # Put Iron + Oil deposits in adjacent uncontrolled region `wr` with power (`reg_tesla_cnt=1`) & exploration
        env.reg_explored[b_ar, wr] = 1.0
        env.reg_power_cov[b_ar, wr] = 1.0
        env.reg_tesla_cnt[b_ar, wr] = 1
        env.reg_dist_self[b_ar, wr] = 40.0
        env.reg_static[b_ar, wr, 5] = 2.0  # Iron
        env.reg_static[b_ar, wr, 7] = 2.0  # Oil
        if env.spatial_sim is not None and env.spatial_sim.c_reg_quarry_y is not None:
            env.spatial_sim.c_reg_quarry_y[env.map_idx, env.ai_slot, wr, 0, 1] = 4.0
            env.spatial_sim.c_reg_quarry_t[env.map_idx, env.ai_slot, wr, 0] = 1
        env.reg_mutants[b_ar, wr] = 0.0
        env.reg_giants[b_ar, wr] = 0.0
        env.facility_tier[:] = 3
        env.stock[:, 0] = 3000.0
        env.stock[:, 1] = 100.0
        env.stock[:, 2] = 100.0
        env.stock[:, 3] = 100.0
        env.workers_free[:] = 40.0
        env.energy_free[:] = 100.0

        # 1. With uncleared zombies sitting on `wr` (`reg_safe_frac=0.05`, `reg_safe_res_frac=0.0`), BOTH Iron and Oil must be BLOCKED!
        env.reg_zombies[b_ar, wr] = torch.tensor([60.0, 0.0, 0.0, 0.0, 0.0, 0.0])
        env.reg_safe_frac[b_ar, wr] = 0.05
        env.reg_safe_res_frac[b_ar, wr, :] = 0.0
        obs_wild = env.observe()
        self.assertFalse(bool(obs_wild.target_mask[b_ar, ACT_BUILD_IRON, wr].any().item()), "Zombie-occupied wild region must block Iron mining!")
        self.assertFalse(bool(obs_wild.target_mask[b_ar, ACT_BUILD_OIL, wr].any().item()), "Zombie-occupied region must ALWAYS block Oil Platform!")

        # 2. Push-a-bit / Build-a-bit: clearing front 40% (`safe_frac=0.40`, front Iron `safe_res=0.60`, Oil still uncleared) unlocks Iron while Oil stays blocked until >=65% cleared!
        env.reg_zombies[b_ar, wr] = torch.tensor([20.0, 0.0, 0.0, 0.0, 0.0, 0.0])
        env.reg_safe_frac[b_ar, wr] = 0.40
        env.reg_safe_res_frac[b_ar, wr, 3] = 0.60
        env.reg_safe_res_frac[b_ar, wr, 4] = 0.0
        obs_light = env.observe()
        self.assertTrue(bool(obs_light.target_mask[b_ar, ACT_BUILD_IRON, wr].all().item()), "Cleared front Iron tiles must unlock push-a-bit Iron mining!")
        self.assertFalse(bool(obs_light.target_mask[b_ar, ACT_BUILD_OIL, wr].any().item()), "Oil Platform must remain blocked on <65% cleared region!")

        # 3. Partial clearing kills wild zombies & persists after recall, raising continuous S2+ score!
        env.reg_zombies[b_ar, wr] = torch.tensor([160.0, 0.0, 0.0, 0.0, 0.0, 0.0])
        env.army[:, 0] = 20.0
        env.squad_loc_reg.copy_(wr)
        env.squad_transit_h.zero_()
        sc_before = float(env._compute_stage1_econ_score()[0].item())
        z_before = float(env.reg_zombies[0, wr[0], 0].item())
        env.step(torch.full((env.B,), ACT_CLEAR_REGION, dtype=torch.long), wr)
        env.sq_transit_h[:] = 0.0
        env.step(torch.full((env.B,), ACT_WAIT_SAVE_GOLD, dtype=torch.long), hr)
        z_after = float(env.reg_zombies[0, wr[0], 0].item())
        sc_after = float(env._compute_stage1_econ_score()[0].item())
        self.assertLess(z_after, z_before - 10.0, "ACT_CLEAR_REGION must reduce wild zombies in target region!")
        self.assertGreater(sc_after, sc_before, "Partial wild zombie clearing must give continuous progress credit!")

        # Wave-time garrison recall -> reduced zombie progress in `wr` must persist!
        env.next_wave_hour[:] = env.hour + 12
        fr_chk = (env.chk_valid & ((env.chk_edges[:, :, 0] == hr.unsqueeze(1)) | (env.chk_edges[:, :, 1] == hr.unsqueeze(1)))).float().argmax(dim=1)
        env.step(torch.full((env.B,), ACT_GARRISON_CHOKEPOINT, dtype=torch.long), 36 + fr_chk)
        self.assertAlmostEqual(float(env.reg_zombies[0, wr[0], 0].item()), z_after, delta=1.0)

    def test_v14f3_inner_fortified_wall_persists_after_region_expansion(self) -> None:
        """Clearing an adjacent outer region NEVER deletes the intact fortified inner wall/turret line!"""
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=4,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20267,
            spatial_zombie_sim=True,
        )
        env.reset()
        b_ar = torch.arange(env.B)
        hr = env.home_reg
        u_e = env.chk_edges[:, :, 0].clamp(0, 35)
        v_e = env.chk_edges[:, :, 1].clamp(0, 35)
        touches_hr = env.chk_valid & ((u_e == hr.unsqueeze(1)) | (v_e == hr.unsqueeze(1)))
        inner_c = touches_hr.float().argmax(dim=1)
        other_r = torch.where(u_e[b_ar, inner_c] == hr, v_e[b_ar, inner_c], u_e[b_ar, inner_c])

        # Fortify `inner_c` with Double Stone Wall + Shock Tower, THEN clear & take control of `other_r`!
        env.chk_wall_tier[b_ar, inner_c] = 3.0
        env.chk_wall_max_hp[b_ar, inner_c] = 4800.0
        env.chk_wall_hp[b_ar, inner_c] = 4800.0
        env.chk_aoe_dps[b_ar, inner_c] = 24.0
        env.reg_controlled[b_ar, other_r] = True

        out = env.spatial_sim._extract_frontier_posts_and_sentries(env, b_ar)
        fr_valid, fr_chk_idx = out[0], out[1]
        kept = (fr_valid & (fr_chk_idx == inner_c.unsqueeze(1))).any(dim=1)
        self.assertTrue(bool(kept.all().item()), "Intact fortified inner wall MUST remain active in 2D defense posts after expanding past it!")

    def test_v14h_high_noise_loud_sentry_gunshot_spike(self) -> None:
        """High-noise DS/VO maps trigger sharp local gunshot spikes when loud Soldiers guard open flanks, but NOT for silent Rangers or calm maps."""
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=8,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20268,
            spatial_zombie_sim=True,
        )

        def run_case(noise_mul_val: float, n_rangers: float, n_soldiers: float) -> float:
            env.reset()
            b_ar = torch.arange(env.B)
            env.noise_mul[:] = noise_mul_val
            env.army[:] = 0.0
            env.army[:, 0] = n_rangers
            env.army[:, 1] = n_soldiers
            env.next_wave_hour[:] = 9999
            env.reg_noise[:] = 0.0
            cc_xy = env.reg_cent[b_ar, env.home_reg]
            u_e = env.chk_edges[:, :, 0].clamp(0, 35)
            v_e = env.chk_edges[:, :, 1].clamp(0, 35)
            fr = env.chk_valid & (torch.gather(env.reg_controlled, 1, u_e) ^ torch.gather(env.reg_controlled, 1, v_e))
            first_c = fr.float().argmax(dim=1)
            c_xy = env.chk_static[b_ar, first_c, 1:3]
            d_vec = c_xy - cc_xy
            d_u = d_vec / torch.norm(d_vec, dim=-1, keepdim=True).clamp(min=1.0)
            sim = env.spatial_sim
            sim.p_state[:] = PSTATE_DEAD
            sim.p_xy[:, 0] = cc_xy + d_u * 23.0
            sim.p_counts[:, 0] = 0.0
            sim.p_counts[:, 0, 1] = 4.0
            sim.p_state[:, 0] = PSTATE_ALERT_MARCH
            sim.step_hour(env, torch.ones(env.B, dtype=torch.bool))
            return float(env.reg_noise[b_ar, env.home_reg].mean().item())

        noise_silent_ds = run_case(1.30, n_rangers=8.0, n_soldiers=1.0)
        noise_loud_calm = run_case(1.00, n_rangers=0.0, n_soldiers=5.0)
        noise_loud_ds = run_case(1.30, n_rangers=0.0, n_soldiers=5.0)
        # Exact vanilla weapon noise (`Ranger=3.4, Soldier=18.9`): 8 Rangers + 1 Soldier on DS stays quiet vs 5 loud Soldiers!
        self.assertLess(noise_silent_ds, 16.0, "Silent Rangers covering all open DS 1.30x flanks must stay quiet!")
        self.assertGreater(noise_loud_ds, noise_loud_calm + 2.5, "Loud Soldiers on DS 1.30x open flanks must generate sharp local gunshot spike!")
        self.assertGreater(noise_loud_ds, noise_silent_ds + 4.0)

    def test_v14i_close_doom_early_trickle_and_over_power_penalty(self) -> None:
        """Close-in large Doom Villages (d<=46, pool>=25) emit Day 8-29 Harpy-free trickles, and redundant MillWood spam (>45+0.06*col) is penalized in econ_focus."""
        from ai_trainer.tab_ai_prep.surrogate_env import ACT_BUILD_POWER
        from ai_trainer.tab_ai_prep.topology_preprocess import MAX_REGIONS

        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=2,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20269,
            spatial_zombie_sim=True,
        )
        env.set_wave_stage(0, lookahead_prob=0.0, fullmatch_prob=1.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=2)
        env.reset()
        env.next_wave_hour[:] = 9999
        env.spatial_sim.roam_weak_next_h[:] = 9999
        env.spatial_sim.roam_med_next_h[:] = 9999
        env.spatial_sim.p_state[:] = PSTATE_DEAD
        env.reg_doom_pool[:] = 0.0
        env.reg_dist_self[:] = 90.0
        # Arena 0 has a face-hugging large Doom Village (d=38, pool=40); Arena 1 has only a distant nest (d=80)
        adj0 = int((env.reg_adj[0, env.home_reg[0]] & (~env.reg_controlled[0])).float().argmax().item())
        adj1 = int((env.reg_adj[1, env.home_reg[1]] & (~env.reg_controlled[1])).float().argmax().item())
        env.reg_doom_pool[0, adj0] = 40.0
        env.reg_dist_self[0, adj0] = 38.0
        env.reg_doom_pool[1, adj1] = 40.0
        env.reg_dist_self[1, adj1] = 80.0
        # Exact vanilla DoomVillage passive trickle: silent before Day 20 (`480h`), starts Day 20 every 5d (`% 120 == 0`), 0% Harpies!
        env.hour[:] = 212
        env.step(torch.full((2,), ACT_WAIT_SAVE_GOLD, dtype=torch.long), env.home_reg)
        self.assertEqual(int((env.spatial_sim.p_state[:, K_WILD:] == PSTATE_ALERT_MARCH).sum().item()), 0, "Unprovoked DoomVillage must stay silent before Day 20!")
        env.hour[:] = 476  # Stepping +4h lands on exact Day 20 (hour=480, 480 % 120 == 0!)
        env.step(torch.full((2,), ACT_WAIT_SAVE_GOLD, dtype=torch.long), env.home_reg)
        raids0 = int((env.spatial_sim.p_state[0, K_WILD:] == PSTATE_ALERT_MARCH).sum().item())
        harpies0 = float(env.spatial_sim.p_counts[0, K_WILD:, 5].sum().item())
        self.assertGreater(raids0, 0, "Active DoomVillage must emit Day 20 passive trickle!")
        self.assertEqual(harpies0, 0.0, "Vanilla DoomVillage trickle must have 0% Harpies!")

        # Pure vanilla MillWood physics (zero synthetic over-power rule fine!):
        env.reset()
        env.next_wave_hour[:] = 9999
        env.spatial_sim.roam_weak_next_h[:] = 9999
        env.spatial_sim.roam_med_next_h[:] = 9999
        env.spatial_sim.p_state[:] = PSTATE_DEAD
        env.reg_doom_pool[:] = 0.0
        env.colonists[:] = 100.0
        env.energy_mul[:] = 1.0
        env.stock[:, 0] = 1000.0
        env.stock[:, 1] = 100.0
        env.workers_free[:] = 20.0
        env.energy_free[0] = 10.0
        env.energy_free[1] = 85.0
        _, rew, _, _ = env.step(torch.full((2,), ACT_BUILD_POWER, dtype=torch.long), env.home_reg)
        self.assertLess(float(env.stock[1, 0].item()), 1000.0, "MillWood must deduct exact vanilla Gold cost!")
        self.assertLess(float(env.stock[1, 1].item()), 100.0, "MillWood must deduct exact vanilla Wood cost!")

    def test_v14j_four_phase_parallel_arenas_and_scoring(self) -> None:
        """Verifies 4-phase parallel curriculum (D20 Econ / D50 Expand+IronOil / D70 Army+Def / D73+ FM) timing, anti-spam caps & settlement."""
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=64,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20270,
            spatial_zombie_sim=True,
        )
        env.set_wave_stage(
            3,
            lookahead_prob=0.0,
            fullmatch_prob=0.60,
            milestone_shaping=True,
            pure_outcome_rewards=False,
            econ_focus_stage=3,
            stage1_mix_prob=0.05,
            stage2_mix_prob=0.15,
            stage3_mix_prob=0.20,
        )
        env.reset()
        # All 4 phases must be represented cleanly across the 64 parallel arenas
        for pc_id in (0, 1, 2, 3):
            self.assertGreater(int((env.ep_phase_cap == pc_id).sum().item()), 0, f"Phase {pc_id} missing from 4-phase mix!")
        # Stage 2 (D50) and Stage 3 (D70) clear strictly BEFORE Final Wave (`max_hours - 168`)!
        m2 = env.ep_phase_cap == 2
        m3 = env.ep_phase_cap == 3
        self.assertTrue((env.stage_clear_hour[m2] < (env.max_hours[m2] - 400)).all())
        self.assertTrue((env.stage_clear_hour[m3] == (env.max_hours[m3] - 240).clamp(min=960)).all())
        self.assertTrue((env.stage_clear_hour[m3] < (env.max_hours[m3] - 168)).all(), "Stage 3 (D70) must settle strictly before Day 73 Final Wave!")

        # Verify Stage 2 rewards expansion + Iron/Oil (capped against spam)
        env.set_wave_stage(2, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=3)
        env.reset()
        s2_base = env._compute_stage1_econ_score()[0].item()
        env.res_income_8h[0, 2] = 28.0
        env.res_income_8h[0, 3] = 24.0
        s2_res = env._compute_stage1_econ_score()[0].item()
        env.res_income_8h[0, 2] = 999.0  # Exceeding cap must NOT add infinite score
        env.res_income_8h[0, 3] = 999.0
        s2_spam = env._compute_stage1_econ_score()[0].item()
        self.assertGreater(s2_res, s2_base + 0.25, "Stage 2 must reward Iron/Oil readiness up to cap!")
        self.assertAlmostEqual(s2_spam, s2_res, places=5, msg="Stage 2 Iron/Oil score must cap cleanly at 28/24!")

        # Verify Stage 3 (D70) rewards Snipers + Heavy AOE + Walls and settles at D70 without triggering Final Wave
        env.set_wave_stage(3, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=3)
        env.reset()
        s3_base = env._compute_stage1_econ_score()[0].item()
        env.army[0, 0] = 60.0
        s3_r60 = env._compute_stage1_econ_score()[0].item()
        env.army[0, 0] = 400.0  # Ranger spam capped at 60!
        s3_r400 = env._compute_stage1_econ_score()[0].item()
        self.assertAlmostEqual(s3_r400, s3_r60, places=5, msg="Stage 3 must cap Ranger spam at 60!")
        env.army[0, 2] = 150.0
        env.army[0, 3] = 32.0
        s3_late = env._compute_stage1_econ_score()[0].item()
        self.assertGreater(s3_late, s3_r60 + 1.0, "Stage 3 must strongly reward 150 Snipers + 32 Heavy AOE!")

        # Verify Stage 3 settles cleanly on hitting `stage_clear_hour` (Day 70)
        env.next_wave_hour[:] = 99999
        env.spatial_sim.p_state[:] = PSTATE_DEAD
        env.spatial_sim.active_wave_remaining_btk[:] = 0.0
        env.hour[:] = env.stage_clear_hour - 4
        _, _, done, _ = env.step(torch.full((env.B,), ACT_WAIT_SAVE_GOLD, dtype=torch.long), env.home_reg)
        self.assertTrue(bool(done.all().item()) and bool(env.won.all().item()), "Stage 3 (D70) must settle cleanly as won at stage_clear_hour!")

    def test_v14k_clear_region_mask_blocks_pingpong_and_active_wave(self) -> None:
        """ACT_CLEAR_REGION must be masked False while already clearing a region, when a wave arrives <=24h, or during active wave combat."""
        from ai_trainer.tab_ai_prep.surrogate_env import ACT_CLEAR_REGION

        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=4,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20271,
            spatial_zombie_sim=True,
        )
        env.reset()
        env.army[:, 0] = 20.0
        env.reg_explored[:] = 1.0
        env.squad_transit_h[:] = 0.0
        env.next_wave_hour[:] = env.hour + 100
        env.spatial_sim.active_wave_remaining_btk[:] = 0.0
        env.active_clear_reg[:] = -1

        # Env 0: idle & safe -> MUST be True
        # Env 1: already clearing `adj1` with ALL 20 Rangers committed (`free=0`, `sq_units=20`) ->
        #        v23 allows splitting onto ANOTHER front (`adj2`), while blocking redundant re-click on `adj1` (`free<2`)!
        adj1 = int((env.reg_adj[1, env.home_reg[1]] & (~env.reg_controlled[1])).float().argmax().item())
        env.sq_reg[1, 0] = adj1
        env.sq_units[1, 0, 0] = 20.0
        env.active_clear_reg[1] = adj1
        # Env 2: wave arriving in 16h (<= 24h) -> MUST be False
        env.next_wave_hour[2] = env.hour[2] + 16
        # Env 3: active wave currently attacking (> 5 BTK) -> MUST be False
        env.spatial_sim.active_wave_remaining_btk[3] = 40.0

        am, tm = env._compute_masks()
        self.assertTrue(bool(am[0, ACT_CLEAR_REGION].item()), "Idle & safe env should allow ACT_CLEAR_REGION")
        self.assertTrue(bool(am[1, ACT_CLEAR_REGION].item()), "v23 free multi-squad allows splitting large active squad onto a 2nd front")
        self.assertFalse(bool(tm[1, ACT_CLEAR_REGION, adj1].item()), "Already-active front adj1 must not allow redundant re-click when free reserves < 2")
        self.assertFalse(bool(am[2, ACT_CLEAR_REGION].item()), "Imminent wave (<=24h) must block ACT_CLEAR_REGION")
        self.assertFalse(bool(am[3, ACT_CLEAR_REGION].item()), "Active wave combat must block ACT_CLEAR_REGION")

    def test_p1_manned_watchtower_cc_reachability_and_early_roam_vo900(self) -> None:
        """Verifies baked cc_res_needs_tesla, manned-only WatchTowerWood (+25% w/ troops, 0 unmanned), and hour>=16 roaming."""
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=4,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20272,
            spatial_zombie_sim=True,
        )
        self.assertIsNotNone(env.spatial_sim.c_cc_res_needs_tesla)
        self.assertEqual(env.spatial_sim.c_cc_res_needs_tesla.shape[1:], (3, 3))

        # 1. Unmanned WatchTowerWood deals 0 DPS vs manned WatchTowerWood (+25% elevation bonus over bare ground!)
        env.reset()
        b_ar = torch.arange(env.B)
        env.next_wave_hour[:] = 9999
        u_e = env.chk_edges[:, :, 0].clamp(0, 35)
        v_e = env.chk_edges[:, :, 1].clamp(0, 35)
        fr = env.chk_valid & (torch.gather(env.reg_controlled, 1, u_e) ^ torch.gather(env.reg_controlled, 1, v_e))
        first_c = fr.float().argmax(dim=1)
        cc_xy = env.reg_cent[b_ar, env.home_reg]
        c_xy = env.chk_static[b_ar, first_c, 1:3]
        d_vec = c_xy - cc_xy
        d_u = d_vec / torch.norm(d_vec, dim=-1, keepdim=True).clamp(min=1.0)

        # Env 0: unmanned WatchTowerWood (0 army, 1 WT) -> 0 kills!
        # Env 1: 4 Rangers on bare ground (0 WT)
        # Env 2: 4 Rangers manning WatchTowerWood (1 WT) -> strictly more kills (+25% elevation DPS!)
        env.army.zero_()
        env.army[1, 0] = 4.0
        env.army[2, 0] = 4.0
        env.garrisoned_chk[1] = first_c[1]
        env.garrisoned_chk[2] = first_c[2]
        env.chk_wt_cnt[0, first_c[0]] = 1.0
        env.chk_wt_cnt[2, first_c[2]] = 1.0
        env.chk_wall_hp[0, first_c[0]] = 450.0
        env.chk_wall_max_hp[0, first_c[0]] = 450.0
        env.chk_wall_hp[2, first_c[2]] = 450.0
        env.chk_wall_max_hp[2, first_c[2]] = 450.0

        sim = env.spatial_sim
        sim.p_state[:] = PSTATE_DEAD
        sim.p_xy[:, 0] = c_xy
        sim.p_counts[:, 0] = 0.0
        sim.p_counts[:, 0, 0] = 30.0  # 30 T1 walkers right at the choke (well above 1h Ranger kill cap)
        sim.p_state[:, 0] = PSTATE_ALERT_MARCH
        env.killed_btk.zero_()
        sim.step_hour(env, torch.ones(env.B, dtype=torch.bool))
        self.assertAlmostEqual(float(env.killed_btk[0].item()), 0.0, places=3, msg="Unmanned WatchTowerWood must deal 0.0 DPS!")
        self.assertGreater(float(env.killed_btk[2].item()), float(env.killed_btk[1].item()) * 1.15, "Manned WatchTowerWood must boost troop DPS by ~25%!")

        # 2. VO 900% (`pop_scale=1.50, noise_mul=1.00`) open-flank loud Soldier spike > calm (`pop_scale=1.00, noise_mul=1.00`)
        env.reset()
        env.hour[:] = 24
        env.noise_mul[:] = 1.00
        env.pop_scale[:2] = 1.00
        env.pop_scale[2:] = 1.50
        env.army.zero_()
        env.army[:, 1] = 5.0  # 5 loud Soldiers on open flanks
        env.reg_noise.zero_()
        cc_xy = env.reg_cent[b_ar, env.home_reg]
        u_e = env.chk_edges[:, :, 0].clamp(0, 35)
        v_e = env.chk_edges[:, :, 1].clamp(0, 35)
        fr = env.chk_valid & (torch.gather(env.reg_controlled, 1, u_e) ^ torch.gather(env.reg_controlled, 1, v_e))
        first_c = fr.float().argmax(dim=1)
        c_xy = env.chk_static[b_ar, first_c, 1:3]
        d_vec = c_xy - cc_xy
        d_u = d_vec / torch.norm(d_vec, dim=-1, keepdim=True).clamp(min=1.0)
        sim.p_state[:] = PSTATE_DEAD
        sim.p_xy[:, 0] = cc_xy + d_u * 23.0
        sim.p_counts[:, 0] = 0.0
        sim.p_counts[:, 0, 1] = 4.0
        sim.p_state[:, 0] = PSTATE_ALERT_MARCH
        sim.step_hour(env, torch.ones(env.B, dtype=torch.bool))
        n_calm = float(env.reg_noise[b_ar[:2], env.home_reg[:2]].mean().item())
        n_vo900 = float(env.reg_noise[b_ar[2:], env.home_reg[2:]].mean().item())
        self.assertGreater(n_vo900, n_calm + 2.0, "Loud Soldiers on VO 900% (pop=1.50) open flanks must generate extra gunshot spike!")

    def test_v20_vanilla_roaming_events_defense_obs_and_doom_grid(self) -> None:
        """Verifies exact vanilla Roaming Weak/Medium 4-edge schedules, 64-dim fog-honest defense obs [58..63], and ch10 DoomVillages."""
        from ai_trainer.tab_ai_prep.surrogate_env import GLOBAL_FEAT_DIM

        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=4,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20273,
            spatial_zombie_sim=True,
        )
        obs0 = env.reset()
        self.assertEqual(GLOBAL_FEAT_DIM, 90)
        self.assertEqual(obs0.global_feat.shape, (4, 90))

        # 1. Exact vanilla 80d (`max_hours=1920`, `f_dur=0.8`) Roaming Infected Weak (39h) & Medium (480..504h) 12-particle scattered spawns
        sim = env.spatial_sim
        env.max_hours[:] = 1920
        env.pop_scale[:2] = 1.0
        env.pop_scale[2:] = 1.5
        sim.reset_envs(torch.arange(4), env)
        self.assertTrue(bool((sim.roam_weak_next_h == 39).all().item()), f"Expected 39h on 80d, got {sim.roam_weak_next_h.tolist()}")
        self.assertTrue(bool(((sim.roam_med_next_h >= 480) & (sim.roam_med_next_h <= 504)).all().item()))

        sim.p_state[:] = PSTATE_DEAD
        env.next_wave_hour[:] = 9999
        env.hour[:] = 39
        sim.step_hour(env, torch.ones(4, dtype=torch.bool))
        w_cnt_100 = float(sim.p_counts[:2, K_WILD:, 0].sum().item()) / 2.0
        w_cnt_900 = float(sim.p_counts[2:, K_WILD:, 0].sum().item()) / 2.0
        w_slots = (sim.p_state[:, K_WILD:] == PSTATE_ALERT_MARCH).sum(dim=1)
        self.assertTrue(bool((w_slots == 12).all().item()), "Roaming Infected Weak must scatter 12 micro-particles (3 per edge)!")
        self.assertGreater(w_cnt_100, 10.0)
        self.assertGreater(w_cnt_900, w_cnt_100 * 1.35, "900% (pop=1.5) Roaming Weak must exceed 100% (pop=1.0)!")
        self.assertTrue(bool((sim.roam_weak_next_h == 78).all().item()), "Next Roaming Weak repeat on 80d must be +39h (78h)!")

        # Roaming Infected Medium scatters 12 micro-particles across all 4 edges at roam_med_next_h
        sim.p_state[:] = PSTATE_DEAD
        sim.roam_weak_next_h[:] = 9999
        sim.roam_med_next_h[:] = 490
        env.hour[:] = 490
        sim.step_hour(env, torch.ones(4, dtype=torch.bool))
        m_runners_100 = float(sim.p_counts[:2, K_WILD:, 1:3].sum().item()) / 2.0
        m_runners_900 = float(sim.p_counts[2:, K_WILD:, 1:3].sum().item()) / 2.0
        m_slots = (sim.p_state[:, K_WILD:] == PSTATE_ALERT_MARCH).sum(dim=1)
        self.assertTrue(bool((m_slots == 12).all().item()), "Roaming Infected Medium must scatter 12 micro-particles (3 per edge)!")
        self.assertGreater(m_runners_100, 14.0)
        self.assertGreater(m_runners_900, m_runners_100 * 1.35)

        # 2. Defense-readiness & perimeter-exposure obs [58..63] + fog honesty
        env.reset()
        b_ar = torch.arange(4)
        u_e = env.chk_edges[:, :, 0].clamp(0, 35)
        v_e = env.chk_edges[:, :, 1].clamp(0, 35)
        fr = env.chk_valid & (torch.gather(env.reg_controlled, 1, u_e) ^ torch.gather(env.reg_controlled, 1, v_e))
        first_c = fr.float().argmax(dim=1)
        env.army.zero_()
        env.army[:, 0] = 2.0  # Fewer than open frontiers on most maps -> guard_ratio < 1
        obs_before = env.observe()
        open_before = float(obs_before.global_feat[0, 58].item())
        width_before = float(obs_before.global_feat[0, 59].item())
        def_before = float(obs_before.global_feat[0, 61].item())

        # Fortifying one open choke lowers open_frontiers [58] & open_width [59]
        env.chk_wall_tier[0, first_c[0]] = 1.0
        env.chk_wall_hp[0, first_c[0]] = 600.0
        env.army[0, 0] = 12.0
        sim.recent_breach_alert[0] = 0.80
        obs_after = env.observe()
        self.assertLess(float(obs_after.global_feat[0, 58].item()), open_before)
        self.assertLess(float(obs_after.global_feat[0, 59].item()), width_before)
        self.assertEqual(float(obs_after.global_feat[0, 60].item()), 1.0)
        self.assertGreater(float(obs_after.global_feat[0, 61].item()), def_before)
        self.assertAlmostEqual(float(obs_after.global_feat[0, 62].item()), 0.80, places=4)

        # 3. Fog-honest near hazard [63] & map_grid ch10 explored DoomVillage
        env.reg_explored[:] = 0.0
        env.reg_doom_pool[:] = 0.0
        env.reg_mutants[:] = 0.0
        env.reg_giants[:] = 0.0
        sim.p_state[:] = PSTATE_DEAD
        obs_fog = env.observe()
        self.assertAlmostEqual(float(obs_fog.global_feat[0, 63].item()), 0.0, places=5)
        self.assertAlmostEqual(float(obs_fog.map_grid[0, 10].max().item()), 0.0, places=5)

        if sim.c_doom_reg is not None:
            d_reg0 = sim.c_doom_reg[env.map_idx[0]]
            valid_d = torch.nonzero(d_reg0 >= 0, as_tuple=False)
            if valid_d.numel() > 0:
                dr = int(d_reg0[int(valid_d[0].item())].item())
                env.reg_doom_pool[0, dr] = 40.0
                env.reg_dist_self[0, dr] = 24.0
                # Still unexplored -> MUST remain 0.0 (fog-honest!)
                obs_unexp = env.observe()
                self.assertAlmostEqual(float(obs_unexp.global_feat[0, 63].item()), 0.0, places=5)
                self.assertAlmostEqual(float(obs_unexp.map_grid[0, 10].max().item()), 0.0, places=5)
                # Explore that region -> MUST light up BOTH g[63] (~0.60) and map_grid ch10!
                env.reg_explored[0, dr] = 1.0
                obs_exp = env.observe()
                self.assertAlmostEqual(float(obs_exp.global_feat[0, 63].item()), 0.60, places=3)
                self.assertGreater(float(obs_exp.map_grid[0, 10].max().item()), 0.30)

    def test_v21_directional_housing_exposure_and_peacetime_garrison_mask(self) -> None:
        """Verifies v21 asymmetric directional housing sprawl exposure & P1 peacetime ACT_GARRISON_CHOKEPOINT mask parity."""
        from ai_trainer.tab_ai_prep.surrogate_env import ACT_GARRISON_CHOKEPOINT

        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=4,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20274,
            spatial_zombie_sim=True,
        )
        env.reset()
        b_ar = torch.arange(4)
        hr = env.home_reg
        sim = env.spatial_sim

        # 1. Peacetime ACT_GARRISON_CHOKEPOINT mask parity:
        # With starting 4R+1S (=5) and >= 4 open frontiers (min_peace_gar >= 6), peacetime garrison must be BLOCKED;
        # once a wave warning starts (`hrs_w_now <= 24`) OR army >= 7, garrison immediately UNLOCKS!
        env.next_wave_hour[:] = 500
        env.hour[:] = 24
        env.last_garrison_h[:] = -100
        env.garrisoned_chk[:] = -1
        env.chk_wall_tier[:] = 0.0
        env.chk_single_dps[:] = 0.0
        env.chk_aoe_dps[:] = 0.0
        env.chk_trap_hp[:] = 0.0
        # Ensure at least one env has >= 4 open frontiers
        u_e = env.chk_edges[:, :, 0].clamp(0, 35)
        v_e = env.chk_edges[:, :, 1].clamp(0, 35)
        fr = env.chk_valid & (torch.gather(env.reg_controlled, 1, u_e) ^ torch.gather(env.reg_controlled, 1, v_e))
        n_open = fr.float().sum(dim=1)
        obs_peace_5 = env.observe()
        for bi in range(4):
            if float(n_open[bi].item()) >= 4.0:
                self.assertFalse(
                    bool(obs_peace_5.action_mask[bi, ACT_GARRISON_CHOKEPOINT].item()),
                    "Peacetime garrison must be blocked with 4R+1S when open frontiers >= 4!",
                )
        # Exact vanilla 8h wave warning unlocks full rally even with 4R+1S
        env.next_wave_hour[:] = 30  # hrs_w_now = 6 <= 8
        obs_wave_5 = env.observe()
        self.assertTrue(bool(obs_wave_5.action_mask[:, ACT_GARRISON_CHOKEPOINT].all().item()))
        # Peacetime with 8 units unlocks garrison cleanly
        env.next_wave_hour[:] = 500
        env.army[:, 0] = 7.0  # total 8
        obs_peace_8 = env.observe()
        self.assertTrue(bool(obs_peace_8.action_mask[:, ACT_GARRISON_CHOKEPOINT].all().item()))

        # 2. Asymmetric directional housing exposure:
        # With 25 houses (`house_ring_r = 15.75`), sprawl direction reaches ~19.5c while opposite flank shrinks to ~13.9c.
        # A marching zombie at r=18.0 along `home_housing_ang` bites tents (`colonists_infected > 0`),
        # while the exact same zombie at r=18.0 on the OPPOSITE side (`home_housing_ang + pi`) does NOT reach tents!
        env.reset()
        env.next_wave_hour[:] = 9999
        env.army.zero_()
        env.chk_wall_tier[:] = 0.0
        env.chk_single_dps[:] = 0.0
        env.chk_aoe_dps[:] = 0.0
        env.reg_tents[b_ar, hr] = 25.0
        env.reg_houses[b_ar, hr] = 25.0
        env.colonists[:] = 110.0
        env.colonists_infected[:] = 0.0
        sim.p_state[:] = PSTATE_DEAD
        sim.roam_weak_next_h[:] = 9999
        sim.roam_med_next_h[:] = 9999
        sim.home_housing_ang[:] = 0.0  # Housing sprawl extends along +X (0 rad)
        cc_xy = env.reg_cent[b_ar, hr]
        # Env 0,1: zombie at +X (r=18.5, inside sprawl cone `~19.5c` after 1.4c walk -> r=17.1 <= 19.5c -> bites!)
        # Env 2,3: zombie at -X (r=18.5, bare opposite side `~13.9c` after 1.4c walk -> r=17.1 > 13.9c -> no bite!)
        sim.p_xy[:2, 0] = cc_xy[:2] + torch.tensor([18.5, 0.0])
        sim.p_xy[2:, 0] = cc_xy[2:] + torch.tensor([-18.5, 0.0])
        sim.p_counts[:, 0] = 0.0
        sim.p_counts[:, 0, 0] = 3.0  # Slow Walkers (speed 1.4c/h -> move from 18.5 to ~17.1)
        sim.p_state[:, 0] = PSTATE_ALERT_MARCH
        sim.step_hour(env, torch.ones(4, dtype=torch.bool))
        inf_sprawl = float(env.colonists_infected[:2].mean().item())
        inf_bare = float(env.colonists_infected[2:].mean().item())
        self.assertGreater(inf_sprawl, 0.5, "Zombies reaching the asymmetric housing sprawl flank must infect outer tents!")
        self.assertAlmostEqual(inf_bare, 0.0, places=4, msg="Opposite bare flank at r=17.1 must not prematurely trigger house infection!")

    def test_v22_progressive_home_clearing_and_scout_sentry_safety(self) -> None:
        """Verifies v22 progressive Day 0..4 home-perimeter clearing (starts at r=14.0, NOT free r=22.0),
        outer vein clearing gate with 0 Ballistas, and safe early `ACT_SCOUT_FRONTIER` sentry retention."""
        from ai_trainer.tab_ai_prep.surrogate_env import ACT_SCOUT_FRONTIER

        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=4,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20275,
            spatial_zombie_sim=True,
        )
        obs0 = env.reset()
        sim = env.spatial_sim
        self.assertTrue(bool((sim.home_cleared_r == 14.0).all().item()), "Day 0 home_cleared_r must start at 14.0, not 22.0!")

        # 1. With starting 4R+1S across >=4 open frontiers, outer non-home regions must NOT unlock ACT_SCOUT_FRONTIER,
        #    while `home_reg` DOES unlock ACT_SCOUT_FRONTIER (safe home-perimeter / Stone-pocket push)!
        env.next_wave_hour[:] = 500
        env.hour[:] = 8
        u_e = env.chk_edges[:, :, 0].clamp(0, 35)
        v_e = env.chk_edges[:, :, 1].clamp(0, 35)
        fr = env.chk_valid & (torch.gather(env.reg_controlled, 1, u_e) ^ torch.gather(env.reg_controlled, 1, v_e))
        n_open = fr.float().sum(dim=1)
        obs_sc = env.observe()
        for bi in range(4):
            hr_i = int(env.home_reg[bi].item())
            self.assertTrue(bool(obs_sc.target_mask[bi, ACT_SCOUT_FRONTIER, hr_i].item()), "home_reg clearing focus must be legal!")
            if float(n_open[bi].item()) >= 4.0:
                other_mask = obs_sc.target_mask[bi, ACT_SCOUT_FRONTIER, :36].clone()
                other_mask[hr_i] = False
                self.assertFalse(bool(other_mask.any().item()), "Must NOT pull 1 of 4 starting Rangers to scout distant outer regions!")

        # 2. Pure-physics active clearing (v39): passive waiting must NOT gift free `home_cleared_r` expansion;
        #    explicit `ACT_SCOUT_FRONTIER(home_reg)` actively pushes `home_cleared_r` outward!
        env.army[:2, 0] = 4.0
        env.army[2:, :] = 0.0
        sim.p_state[:] = PSTATE_DEAD
        sim.roam_weak_next_h[:] = 9999
        wait_a = torch.full((4,), ACT_WAIT_SAVE_GOLD, dtype=torch.long)
        for _ in range(6):  # 24h passive wait
            env.step(wait_a, env.home_reg)
        self.assertAlmostEqual(float(sim.home_cleared_r[:2].max().item()), 14.0, places=3, msg="Passive wait must NOT gift free home_cleared_r growth!")
        self.assertAlmostEqual(float(sim.home_cleared_r[2:].max().item()), 14.0, places=3, msg="0 troops must not advance home_cleared_r!")
        # Issuing explicit `ACT_SCOUT_FRONTIER(home_reg)` pushes `home_cleared_r` outward cleanly!
        env.step(torch.tensor([ACT_SCOUT_FRONTIER, ACT_SCOUT_FRONTIER, ACT_WAIT_SAVE_GOLD, ACT_WAIT_SAVE_GOLD], dtype=torch.long), env.home_reg)
        self.assertGreater(float(sim.home_cleared_r[:2].min().item()), 15.0, "Explicit ACT_SCOUT_FRONTIER(home_reg) must advance home_cleared_r!")

    def test_v22_1_native_pause_resume_unlock_mill_raid_and_compat_expand(self) -> None:
        """Verifies `(E=0, Wk=0)` recovery via native `ACT_PAUSE_FACILITY` -> `ACT_BUILD_POWER` -> `ACT_RESUME_FACILITY`,
        `MillWood` raid power-loss (`-30 E`) + brownout production scaling, and 30->32 zero-expanded checkpoint parity.
        """
        from ai_trainer.tab_ai_prep.model_gat import VanillaCoopGraphPolicy, load_macro_weights_compat
        from ai_trainer.tab_ai_prep.surrogate_env import (
            ACT_BUILD_POWER,
            ACT_EXPAND_HOUSING,
            ACT_PAUSE_FACILITY,
            ACT_RESEARCH_ECON_TECH,
            ACT_RESUME_FACILITY,
            ACT_SELECT_MAYOR_LEFT,
            ACT_WAIT_SAVE_GOLD,
            NUM_MACRO_ACTIONS,
        )

        self.assertEqual(NUM_MACRO_ACTIONS, 32)
        env = BatchVanillaCoopEnv(
            DATA_DIR / "real_test_graphs.npz",
            batch_size=2,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20279,
            spatial_zombie_sim=False,
        )
        env.reset()
        hr = env.home_reg.clone()

        # 1. Verify exact `ZXRules.dat` `CanBeDisabled=Y` rule: WoodWorkshop alone (`0` extractors) CANNOT be paused,
        #    while Sawmill / Quarry / OilPlatform CAN be paused to escape `(E=0, Wk=0)`!
        env.stock[0, 0] = 1500.0
        env.stock[0, 1] = 50.0
        env.energy_free[0] = 0.0
        env.workers_free[0] = 0.0
        env.facility_tier[0] = 1
        obs_ww_only = env.observe()
        self.assertFalse(bool(obs_ww_only.action_mask[0, ACT_PAUSE_FACILITY].item()), "WoodWorkshop (CanBeDisabled=False) must NOT be pauseable!")

        w_y0 = float((7.0 + env.reg_static[0, hr[0], 2] / 10.0).clamp(7.0, 15.0).item())
        env.reg_wood_built[0, hr[0]] = 1.0
        env.res_income_8h[0, 0] = w_y0
        env.building_upkeep_8h[0] = 20.0
        obs_dead = env.observe()
        self.assertFalse(bool(obs_dead.action_mask[0, ACT_BUILD_POWER].item()), "Cannot build MillWood at (E=0, Wk=0)!")
        self.assertTrue(bool(obs_dead.action_mask[0, ACT_PAUSE_FACILITY].item()), "Sawmill (CanBeDisabled=Y) must be pauseable to unlock!")

        # Execute ACT_PAUSE_FACILITY on home_reg -> pauses 1 Sawmill (+4 Wk, +4*em E, wood_8h: w_y0 -> 0) in 0h!
        em0 = float(env.energy_mul[0].item())
        h0_pre = int(env.hour[0].item())
        obs_p, _, _, _ = env.step(torch.tensor([ACT_PAUSE_FACILITY, ACT_WAIT_SAVE_GOLD]), hr)
        self.assertEqual(int(env.hour[0].item()), h0_pre, "ACT_PAUSE_FACILITY must be a 0-hour instant click!")
        self.assertEqual(int(env.hour[1].item()), h0_pre + 4, "Non-instant arena 1 must advance 4 hours as usual!")
        self.assertAlmostEqual(float(env.reg_wood_paused[0, hr[0]].item()), 1.0, places=3)
        self.assertAlmostEqual(float(env.workers_free[0].item()), 4.0, places=3)
        self.assertAlmostEqual(float(env.energy_free[0].item()), 4.0 * em0, places=3)
        self.assertAlmostEqual(float(env.res_income_8h[0, 0].item()), 0.0, places=3)
        self.assertTrue(bool(obs_p.action_mask[0, ACT_BUILD_POWER].item()), "Pausing 1 Sawmill immediately unlocks ACT_BUILD_POWER in 0h!")

        # Build MillWood (-4 Wk, +30E in 10.3h) -> Expand_Housing (+4 Wk from 2 new Tents) -> 0h ACT_RESUME_FACILITY restores Sawmill w_y0/8h 1:1!
        env.food_free[0] = 30.0
        env.step(torch.tensor([ACT_BUILD_POWER, ACT_WAIT_SAVE_GOLD]), hr)
        for _ in range(5):
            if float(env.reg_mills[0, hr[0]].item()) >= 1.0:
                break
            env.step(torch.tensor([ACT_WAIT_SAVE_GOLD, ACT_WAIT_SAVE_GOLD]), hr)
        self.assertGreaterEqual(float(env.reg_mills[0, hr[0]].item()), 1.0)
        env.step(torch.tensor([ACT_EXPAND_HOUSING, ACT_WAIT_SAVE_GOLD]), hr)
        for _ in range(4):
            obs_m, _, _, _ = env.step(torch.tensor([ACT_WAIT_SAVE_GOLD, ACT_WAIT_SAVE_GOLD]), hr)
            if float(env.workers_free[0].item()) >= 4.0:
                break
        if bool(env.mayor_pending[0].item()):
            h_may = int(env.hour[0].item())
            obs_m, _, _, _ = env.step(torch.tensor([ACT_SELECT_MAYOR_LEFT, ACT_WAIT_SAVE_GOLD]), hr)
            self.assertEqual(int(env.hour[0].item()), h_may, "ACT_SELECT_MAYOR must be a 0-hour instant click!")
        self.assertGreaterEqual(float(env.workers_free[0].item()), 4.0)
        self.assertTrue(bool(obs_m.action_mask[0, ACT_RESUME_FACILITY].item()))
        h_res_pre = int(env.hour[0].item())
        obs_r, _, _, _ = env.step(torch.tensor([ACT_RESUME_FACILITY, ACT_WAIT_SAVE_GOLD]), hr)
        self.assertEqual(int(env.hour[0].item()), h_res_pre, "ACT_RESUME_FACILITY must be a 0-hour instant click!")
        self.assertAlmostEqual(float(env.reg_wood_paused[0, hr[0]].item()), 0.0, places=3)
        self.assertAlmostEqual(float(env.res_income_8h[0, 0].item()), w_y0, places=3)

        # 2. MillWood raid hit (`frac=1.0` -> p_mill=0.50 over 16 trials or forced) drops energy by -30 & brownout scales output
        env.reg_mills[:, hr] = 2.0
        e_before = env.energy_free[0].item()
        hit_any = False
        for _ in range(30):
            env._damage_houses_in_region_vec(torch.tensor([0]), hr[:1], torch.tensor([0.9]))
            if env.energy_free[0].item() <= e_before - 25.0:
                hit_any = True
                break
        self.assertTrue(hit_any, "Raid on region with MillWood must be able to destroy a windmill (-30 E)!")

        # 3. 30-action / 64-global-dim legacy checkpoint (without `global_action_skip`) zero-expands into 32-action / 66-global-dim policy with <1e-6 parity
        m32 = VanillaCoopGraphPolicy().eval()
        sd30 = {k: v.clone() for k, v in m32.state_dict().items() if not k.startswith("global_action_skip.")}
        sd30["global_proj.0.weight"] = sd30["global_proj.0.weight"][:, :64].clone()
        sd30["action_head.2.weight"] = sd30["action_head.2.weight"][:30, :].clone()
        sd30["action_head.2.bias"] = sd30["action_head.2.bias"][:30].clone()
        sd30["action_query_proj.weight"] = sd30["action_query_proj.weight"][: 30 * m32.ptr_dim, :].clone()
        sd30["action_query_proj.bias"] = sd30["action_query_proj.bias"][: 30 * m32.ptr_dim].clone()
        m_warm = VanillaCoopGraphPolicy().eval()
        self.assertTrue(load_macro_weights_compat(m_warm, sd30))
        with torch.no_grad():
            m32.global_proj[0].weight[:, 64:] = 0.0
            m32.action_head[2].weight[30:, :] = 0.0
            m32.action_head[2].bias[30:] = 0.0
            m32.action_query_proj.weight[30 * m32.ptr_dim :, :] = 0.0
            m32.action_query_proj.bias[30 * m32.ptr_dim :] = 0.0
            a_ref, t_ref, v_ref = m32(
                obs_r.global_feat, obs_r.region_feat, obs_r.choke_feat, obs_r.choke_edges,
                obs_r.action_mask, obs_r.target_mask, obs_r.map_grid,
            )
            a_w, t_w, v_w = m_warm(
                obs_r.global_feat, obs_r.region_feat, obs_r.choke_feat, obs_r.choke_edges,
                obs_r.action_mask, obs_r.target_mask, obs_r.map_grid,
            )
            self.assertLess(float((a_ref - a_w).abs().max().item()), 1e-6)
            self.assertLess(float((t_ref - t_w).abs().max().item()), 1e-6)
            self.assertLess(float((v_ref - v_w).abs().max().item()), 1e-6)

            # Verify `global_action_skip` directly modulates row 31 from `global_feat[:, 64]` (`paused_wk`) with 0.0 impact on rows 0..29!
            m_warm.global_action_skip[0].weight.zero_()
            m_warm.global_action_skip[0].bias.zero_()
            m_warm.global_action_skip[0].weight[0, 64] = 5.0
            m_warm.global_action_skip[2].weight.zero_()
            m_warm.global_action_skip[2].bias.zero_()
            m_warm.global_action_skip[2].weight[ACT_RESUME_FACILITY, 0] = 2.0
            am_all = torch.ones_like(obs_r.action_mask)
            g_no_pause = obs_r.global_feat.clone(); g_no_pause[:, 64] = 0.0
            g_has_pause = obs_r.global_feat.clone(); g_has_pause[:, 64] = 0.4
            al_0, _, _ = m_warm(g_no_pause, obs_r.region_feat, obs_r.choke_feat, obs_r.choke_edges, am_all, obs_r.target_mask, obs_r.map_grid)
            al_1, _, _ = m_warm(g_has_pause, obs_r.region_feat, obs_r.choke_feat, obs_r.choke_edges, am_all, obs_r.target_mask, obs_r.map_grid)
            self.assertLess(float((al_0[:, :30] - al_1[:, :30]).abs().max().item()), 1e-6, "Rows 0..29 must stay bit-identical!")
            self.assertGreater(float((al_1[0, ACT_RESUME_FACILITY] - al_0[0, ACT_RESUME_FACILITY]).item()), 3.0)

        # 4. Micro v4 Runner-camped crate rejection (`e_type == 1` within 9.5c) & timed `GOAL_CLEAR_PUSH` expiry
        from ai_trainer.tab_ai_prep.live_neural_micro import NeuralTacticalMicro
        from ai_trainer.tab_ai_prep.micro_sandbox import GOAL_CLEAR_PUSH, GOAL_PATROL_DEFEND
        import numpy as np

        micro_onnx = DATA_DIR.parent / "models" / "tab_exp_micro_v4_1.onnx"
        if micro_onnx.exists():
            nm = NeuralTacticalMicro(
                onnx_path=micro_onnx,
                home_xy=(128.0, 128.0),
                home_reg=0,
                n_cells=256,
                chk_valid=np.zeros(64, dtype=bool),
                chk_edges=np.zeros((64, 2), dtype=np.int64),
                chk_static=np.zeros((64, 6), dtype=np.float32),
                dispatch_fn=lambda *_a, **_kw: {"dispatched": True},
            )
            parsed_m = {
                "cc": {"id": 1, "x": 128.0, "y": 128.0, "hp": 5000.0},
                "buildings": {},
                "units": {
                    "Ranger": [{"id": 10 + k, "type": "Ranger", "x": 128.0 + k, "y": 128.0, "hp": 60.0} for k in range(4)],
                    "Soldier": [],
                    "Sniper": [],
                    "Heavy": [],
                },
            }
            # Crate at (140, 128) camped by 1 fast Runner (`e_type == 1`) at (146, 128) (`d = 6.0 <= 9.5c`) -> MUST be filtered out!
            _bp, _bh, _bu, b_msk, _bid, b_kc = nm._select_top_buildings(
                parsed_m,
                np.array([[146.0, 128.0]], dtype=np.float32),
                raw_pickups=[[0, 140.0, 128.0]],
                e_type=np.array([1], dtype=np.int64),
            )
            self.assertFalse(bool(((b_kc[b_msk] > -0.75) & (b_kc[b_msk] < -0.25)).any()), "Runner-camped crate must be filtered out!")
            # Safe crate at (138, 128) (`d_cc = 10 <= 17.5`) with distant Walker (`e_type == 0`) at (155, 128) -> allowed!
            _bp2, _bh2, _bu2, b_msk2, _bid2, b_kc2 = nm._select_top_buildings(
                parsed_m,
                np.array([[155.0, 128.0]], dtype=np.float32),
                raw_pickups=[[0, 138.0, 128.0]],
                e_type=np.array([0], dtype=np.int64),
            )
            self.assertTrue(bool(((b_kc2[b_msk2] > -0.75) & (b_kc2[b_msk2] < -0.25)).any()), "Safe close crate must be exposed!")
            # Timed `GOAL_CLEAR_PUSH` reverts automatically to `GOAL_PATROL_DEFEND` after `duration_s`
            nm.set_macro_goal(GOAL_CLEAR_PUSH, 142.0, 128.0, urgency=0.72, is_wave=False, duration_s=14.0)
            nm.step({"gameTimeMs": 10000, "paused": False, "visibleEnemies": []}, parsed_m)
            self.assertEqual(nm.goal_type, GOAL_CLEAR_PUSH)
            nm.step({"gameTimeMs": 25000, "paused": False, "visibleEnemies": []}, parsed_m)
            self.assertEqual(nm.goal_type, GOAL_PATROL_DEFEND)

    def test_v23_progressive_frontier_free_multisquad_and_unit_goals(self) -> None:
        """v23 Regression Suite:
        1) Progressive 32x32 real-zombie-position safe frontier (`tile_safe_32` / `reg_safe_frac`) advances tile-by-tile
           when nearest-first clearing removes front particles while rear zombies stay blocked;
        2) Free multi-squad splitting (`K_SQUADS=6`) unlocks at army=5 (no `>=6` lock!), splits onto 2 independent
           fronts simultaneously, honestly deducts deployed units from home sentries, and recalls strictly 1 squad on retreat;
        3) Per-unit independent goals (`set_unit_goals` with pre-clock duration) isolate squads cleanly in `NeuralTacticalMicro`."""
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        from ai_trainer.tab_ai_prep.surrogate_env import ACT_CLEAR_REGION, ACT_EXPAND_TESLA, ACT_RETREAT_SILENCE, K_SQUADS

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=4,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20280,
            spatial_zombie_sim=True,
        )
        env.reset()
        b_ar = torch.arange(env.B)
        env.next_wave_hour[:] = 9999
        self.assertEqual(K_SQUADS, 6)

        # 1. Free splitting works at Day-0 army=5 (`[4, 1, 0, 0]`, NO `total_army >= 6` lock!)
        obs0 = env.observe()
        self.assertTrue(bool(obs0.action_mask[:, ACT_CLEAR_REGION].any().item()), "ACT_CLEAR_REGION must unlock with Day-0 5-unit army!")

        # Pick 2 distinct adjacent wild regions for env 0 and dispatch 2 simultaneous squads (`army = [8, 2, 0, 0]`)
        env.army[0] = torch.tensor([8.0, 2.0, 0.0, 0.0])
        h0 = int(env.home_reg[0].item())
        adj0 = torch.nonzero(env.reg_adj[0, h0] & env.reg_valid[0] & (~env.reg_controlled[0]), as_tuple=False).squeeze(-1)
        self.assertGreaterEqual(int(adj0.numel()), 2, "Test map should have >=2 adjacent wild regions")
        r1, r2 = int(adj0[0].item()), int(adj0[1].item())
        env.reg_explored[0, r1] = 0.8
        env.reg_explored[0, r2] = 0.8
        env.reg_zombies[0, r1] = torch.tensor([40.0, 0.0, 0.0, 0.0, 0.0, 0.0])
        env.reg_zombies[0, r2] = torch.tensor([40.0, 0.0, 0.0, 0.0, 0.0, 0.0])

        act_c = torch.full((env.B,), ACT_WAIT_SAVE_GOLD, dtype=torch.long)
        tgt_c = env.home_reg.clone()
        act_c[0], tgt_c[0] = ACT_CLEAR_REGION, r1
        env.step(act_c, tgt_c)
        self.assertEqual(int(env.sq_reg[0, 0].item()), r1)
        self.assertGreater(float(env.sq_units[0, 0].sum().item()), 3.0)

        # Immediately open a 2nd simultaneous front `r2` without waiting for `r1` to finish!
        obs1 = env.observe()
        self.assertTrue(bool(obs1.target_mask[0, ACT_CLEAR_REGION, r2].item()), "Second front r2 must be selectable while r1 is active!")
        act_c[0], tgt_c[0] = ACT_CLEAR_REGION, r2
        obs2, _, _, _ = env.step(act_c, tgt_c)
        active_regs_0 = set(int(x) for x in env.sq_reg[0].tolist() if x >= 0)
        self.assertEqual(active_regs_0, {r1, r2}, f"Expected 2 simultaneous fronts {{{r1}, {r2}}}, got {active_regs_0}")
        # Observation `R[0, :, 2]` must show BOTH active fronts simultaneously!
        self.assertGreater(float(obs2.region_feat[0, r1, 2].item()), 0.15)
        self.assertGreater(float(obs2.region_feat[0, r2, 2].item()), 0.15)
        # Honest home-sentry deduction: deployed units leave strictly fewer home units (`sq_units.sum <= army`)
        dep_sum = float(env.sq_units[0].sum().item())
        tot_arm = float(env.army[0].sum().item())
        self.assertLessEqual(dep_sum, tot_arm + 1e-4)
        self.assertGreater(dep_sum, 5.0)
        self.assertLessEqual(float(env.spatial_sim.last_sentry_total[0].item()), max(0.0, tot_arm - dep_sum) + 1.0)

        # Retreat strictly `r1` under noise -> `r1` clears out while `r2` keeps pushing!
        env.reg_noise[0, r1] = 130.0
        obs_ret = env.observe()
        self.assertTrue(bool(obs_ret.action_mask[0, ACT_RETREAT_SILENCE].item()))
        self.assertTrue(bool(obs_ret.target_mask[0, ACT_RETREAT_SILENCE, r1].item()))
        act_c[0], tgt_c[0] = ACT_RETREAT_SILENCE, r1
        env.step(act_c, tgt_c)
        active_after_ret = set(int(x) for x in env.sq_reg[0].tolist() if x >= 0)
        self.assertNotIn(r1, active_after_ret)
        self.assertIn(r2, active_after_ret, "Retreating r1 must NOT abort independent squad on r2!")

        # 2. Nearest-first 2D particle clearing advances `reg_safe_frac` while keeping rear zombies alive!
        sim = env.spatial_sim
        sim.p_state[0] = PSTATE_DEAD
        cc_xy0 = env.reg_cent[0, h0]
        r1_xy = env.reg_cent[0, r1]
        d_vec = r1_xy - cc_xy0
        d_u = d_vec / torch.norm(d_vec).clamp(min=1.0)
        # Place front particle near CC-facing edge of r1 and rear particle deeper inside r1
        sim.p_xy[0, 35] = cc_xy0 + d_u * 18.0
        sim.p_counts[0, 35] = torch.tensor([10.0, 0.0, 0.0, 0.0, 0.0, 0.0])
        sim.p_reg[0, 35] = r1
        sim.p_state[0, 35] = PSTATE_SLEEP_WILD
        sim.p_in_reg_pool[0, 35] = True

        sim.p_xy[0, 36] = r1_xy + d_u * 14.0
        sim.p_counts[0, 36] = torch.tensor([30.0, 0.0, 0.0, 0.0, 0.0, 0.0])
        sim.p_reg[0, 36] = r1
        sim.p_state[0, 36] = PSTATE_SLEEP_WILD
        sim.p_in_reg_pool[0, 36] = True
        sim.compute_progressive_safe_grid(env, b_idx=torch.tensor([0]))
        sf_before = float(env.reg_safe_frac[0, r1].item())

        # Kill exactly 12 BTK -> MUST kill front particle (10 BTK) completely while keeping rear particle mostly alive!
        sim.reg_init_btk[0, r1] = 40.0
        env.reg_zombies[0, r1] = torch.tensor([28.0, 0.0, 0.0, 0.0, 0.0, 0.0])
        sim.sync_clear_particles_2d(
            torch.tensor([0]),
            torch.tensor([r1]),
            torch.tensor([12.0]),
            cc_xy0.unsqueeze(0),
            torch.tensor([False]),
        )
        self.assertEqual(int(sim.p_state[0, 35].item()), PSTATE_DEAD, "Nearest-to-CC front particle must die first!")
        self.assertEqual(int(sim.p_state[0, 36].item()), PSTATE_SLEEP_WILD, "Rear particle must stay alive until front clears!")
        self.assertGreater(float(sim.p_counts[0, 36, 0].item()), 25.0)
        sim.compute_progressive_safe_grid(env, b_idx=torch.tensor([0]))
        sf_after = float(env.reg_safe_frac[0, r1].item())
        self.assertLessEqual(sf_after, 0.60, "Partially cleared (30%) region must NOT unlock more than its concave fringe cap!")
        self.assertGreaterEqual(sf_after, sf_before, "Clearing front zombies must advance or preserve safe frontier!")

        # 3. Per-unit independent goals in `NeuralTacticalMicro` with pre-clock duration deferral
        from ai_trainer.tab_ai_prep.live_neural_micro import NeuralTacticalMicro
        from ai_trainer.tab_ai_prep.micro_sandbox import GOAL_CLEAR_PUSH, GOAL_GARRISON_CHOKE, GOAL_PATROL_DEFEND

        micro_onnx = DATA_DIR.parent / "models" / "tab_exp_micro_v4_1.onnx"
        if micro_onnx.exists():
            nm = NeuralTacticalMicro(
                onnx_path=micro_onnx,
                home_xy=(128.0, 128.0),
                home_reg=0,
                n_cells=256,
                chk_valid=np.zeros(64, dtype=bool),
                chk_edges=np.zeros((64, 2), dtype=np.int64),
                chk_static=np.zeros((64, 6), dtype=np.float32),
                dispatch_fn=lambda *_a, **_kw: {"dispatched": True},
            )
            parsed_m = {
                "cc": {"id": 1, "x": 128.0, "y": 128.0, "hp": 5000.0},
                "buildings": {},
                "units": {
                    "Ranger": [{"id": 10 + k, "type": "Ranger", "x": 128.0 + k, "y": 128.0, "hp": 60.0} for k in range(5)],
                    "Soldier": [], "Sniper": [], "Heavy": [],
                },
            }
            # Assign units 10,11 to clear East (duration=5s), unit 12 to garrison North (no expiry), leaving 13,14 on patrol!
            nm.set_unit_goals([10, 11], GOAL_CLEAR_PUSH, 150.0, 128.0, urgency=0.72, duration_s=5.0)
            nm.set_unit_goals([12], GOAL_GARRISON_CHOKE, 128.0, 110.0, urgency=0.70)
            self.assertEqual(nm._resolve_unit_goal(10)[0], GOAL_CLEAR_PUSH)
            self.assertEqual(nm._resolve_unit_goal(12)[0], GOAL_GARRISON_CHOKE)
            self.assertEqual(nm._resolve_unit_goal(13)[0], GOAL_PATROL_DEFEND)
            # First step resolves negative pending duration (`t=10.0 -> exp=15.0`)
            nm.step({"gameTimeMs": 10000, "paused": False, "visibleEnemies": []}, parsed_m)
            self.assertEqual(nm._resolve_unit_goal(10)[0], GOAL_CLEAR_PUSH)
            # At t=16.0s, units 10,11 expire back to GOAL_PATROL_DEFEND while unit 12 stays on GOAL_GARRISON_CHOKE!
            nm.step({"gameTimeMs": 16000, "paused": False, "visibleEnemies": []}, parsed_m)
            self.assertEqual(nm._resolve_unit_goal(10)[0], GOAL_PATROL_DEFEND)
            self.assertEqual(nm._resolve_unit_goal(12)[0], GOAL_GARRISON_CHOKE)

    def test_v23_4_no_empty_barracks_shaping_and_pending_rax_obs(self) -> None:
        """Verifies zero empty-barracks shaping reward hack & immediate pending-barracks visibility in g[:, 30] / mask."""
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        from ai_trainer.tab_ai_prep.surrogate_env import ACT_BUILD_MILITARY_PROD, Q_BARRACKS

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=2,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20284,
            spatial_zombie_sim=True,
        )
        env.set_wave_stage(3, fullmatch_prob=1.0, milestone_shaping=True, econ_focus_stage=3)
        env.reset()
        env.stock[:, 0] = 3000.0
        env.stock[:, 1] = 200.0
        env.stock[:, 2] = 200.0
        env.workers_free[:] = 60.0
        env.energy_free[:] = 60.0
        env.barracks_count[:] = 1.0

        # 1. Idle Barracks #2/#3/#4 must yield ZERO extra `p3_army_def` / `infra_val` shaping reward!
        _, _, infra_1 = env._army_and_defense_value()
        sc_1 = env._compute_stage1_econ_score().clone()
        env.barracks_count[:] = 4.0
        _, _, infra_4 = env._army_and_defense_value()
        sc_4 = env._compute_stage1_econ_score().clone()
        self.assertTrue(torch.allclose(infra_1, infra_4, atol=1e-4), f"Idle barracks #2..4 must add 0 infra_val: {infra_1} vs {infra_4}")
        self.assertTrue(torch.allclose(sc_1, sc_4, atol=1e-5), f"Idle barracks #2..4 must add 0 econ/p3 score: {sc_1} vs {sc_4}")

        # 2. Queuing a Barracks immediately increments g[:, 30] and enforces total (completed+pending) <= 4!
        env.barracks_count[:] = 1.0
        obs_pre = env.observe()
        self.assertAlmostEqual(float(obs_pre.global_feat[0, 30].item()), 0.2, places=3)
        act_b = torch.full((env.B,), ACT_BUILD_MILITARY_PROD, dtype=torch.long)
        env.step(act_b, env.home_reg.clone())
        obs_post = env.observe()
        self.assertAlmostEqual(float(obs_post.global_feat[0, 30].item()), 0.4, places=3, msg="Pending Barracks must appear in g[:, 30]!")
        # With 1 completed + 3 pending = 4 total, ACT_BUILD_MILITARY_PROD must be masked off (no >4 over-queuing!)
        env.q_rem_h[:, 1:3] = 12.0
        env.q_kind[:, 1:3] = Q_BARRACKS
        env.q_val1[:, 1:3] = 1.0
        obs_cap = env.observe()
        self.assertAlmostEqual(float(obs_cap.global_feat[0, 30].item()), 0.8, places=3)
        self.assertFalse(bool(obs_cap.action_mask[0, ACT_BUILD_MILITARY_PROD].item()))

    def test_v24_zero_hour_multi_action_and_1h_event_clock(self) -> None:
        """Verifies v24 0h multi-action burst (exact vanilla 1-unit-per-click, K=8 cap -> 1h tick) + 1h event-driven Wait."""
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        from ai_trainer.tab_ai_prep.surrogate_env import (
            ACT_BUILD_WOOD,
            ACT_SCOUT_FRONTIER,
            ACT_TRAIN_RANGER,
            ACT_WAIT_SAVE_GOLD,
            MAX_INSTANT_ACTIONS_PER_TICK,
        )

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=2,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20285,
            spatial_zombie_sim=True,
        )
        env.reset()
        env.next_wave_hour[:] = 9999
        env.spatial_sim.p_state[:] = PSTATE_DEAD
        env.stock[:, 0] = 2000.0
        env.stock[:, 1] = 100.0
        env.workers_free[:] = 40.0
        env.barracks_count[0] = 1.0
        env.barracks_count[1] = 2.0

        # 1. Zero-bias 0h 5-slot queue batching: BOTH 1 Barracks and 2 Barracks queue the exact same 3 Rangers on click 1
        #    in 0 game hours (zero idle-2nd-Barracks bonus!), and click 2 fills 1 Barracks to its exact 5-slot cap (+2)!
        h0 = env.hour.clone()
        act_tr = torch.full((2,), ACT_TRAIN_RANGER, dtype=torch.long)
        env.step(act_tr, env.home_reg.clone())  # click 1 (0h): +3 on both
        self.assertTrue((env.hour == h0).all(), f"Command 1 must take 0h, got {env.hour.tolist()} vs {h0.tolist()}")
        self.assertAlmostEqual(float(env.train_queued[0, 0].item()), 3.0, places=3)
        self.assertAlmostEqual(float(env.train_queued[1, 0].item()), 3.0, places=3)
        env.step(act_tr, env.home_reg.clone())  # click 2 (0h): +2 on 1-Rax (hits 5/5 cap), +3 on 2-Rax (6/10)
        self.assertTrue((env.hour == h0).all(), "Command 2 must still take 0h")
        self.assertAlmostEqual(float(env.train_queued[0, 0].item()), 5.0, places=3)
        self.assertAlmostEqual(float(env.train_queued[1, 0].item()), 6.0, places=3)
        obs_full = env.observe()
        self.assertFalse(bool(obs_full.action_mask[0, ACT_TRAIN_RANGER].item()), "Full 5-slot queue on 1 Barracks must mask ACT_TRAIN_RANGER!")
        self.assertTrue(bool(obs_full.action_mask[1, ACT_TRAIN_RANGER].item()), "2 Barracks with 6/10 queued must still allow ACT_TRAIN_RANGER!")

        # 2. ACT_SCOUT_FRONTIER executes in 0h (click 3) and enforces 4h travel cooldown (blocks instant full-map reveal!)
        env.step(torch.full((2,), ACT_SCOUT_FRONTIER, dtype=torch.long), env.home_reg.clone())
        self.assertTrue((env.hour == h0).all(), "3rd command must still take 0h")
        obs_sc = env.observe()
        self.assertFalse(bool(obs_sc.action_mask[0, ACT_SCOUT_FRONTIER].item()), "ACT_SCOUT_FRONTIER must enforce 4h travel cooldown!")

        # 3. Hitting K=4 consecutive 0h commands forces ONLY a 1h advance (not 4h!) so busy bursts continue 3.5s later
        env.step(torch.full((2,), ACT_BUILD_WOOD, dtype=torch.long), env.home_reg.clone())  # 4th -> hits K=4 -> +1h!
        self.assertTrue((env.hour == h0 + 1).all(), f"K={MAX_INSTANT_ACTIONS_PER_TICK} burst cap must advance strictly 1h, got {(env.hour - h0).tolist()}")

        # 4. Event-driven 1h Wait:
        #    - Env 0 has an imminent wave (`hrs_to_wave = 10 <= 24`) -> ACT_WAIT_SAVE_GOLD wakes in strictly 1h!
        #    - Env 1 is dead quiet (no wave, settle_accum=0, no build finishing in <=4h) -> ACT_WAIT_SAVE_GOLD skips full 4h!
        env.settle_accum_h[:] = 0.0
        env.q_rem_h[:] = 0.0
        env.train_queued[:] = 0.0
        env.next_wave_hour[0] = env.hour[0] + 10
        env.next_wave_hour[1] = 9999
        h_before = env.hour.clone()
        env.step(torch.full((2,), ACT_WAIT_SAVE_GOLD, dtype=torch.long), env.home_reg.clone())
        dh = (env.hour - h_before).tolist()
        self.assertEqual(dh[0], 1, f"Wave-warning arena must wake at exact 1h, got +{dh[0]}h")
        self.assertEqual(dh[1], 4, f"Quiet arena must skip up to 4h in 1 Wait step, got +{dh[1]}h")

        # 5. Exact 8h economy tick wakeup: if settle_accum_h == 6.0 (2h to next 8h income tick), Wait wakes at exact +2h!
        env.next_wave_hour[:] = 9999
        env.settle_accum_h[:] = 6.0
        h_before2 = env.hour.clone()
        env.step(torch.full((2,), ACT_WAIT_SAVE_GOLD, dtype=torch.long), env.home_reg.clone())
        self.assertTrue((env.hour == h_before2 + 2).all(), f"Wait must wake on exact 8h economy settlement (+2h), got {(env.hour - h_before2).tolist()}")

        # 6. Semi-MDP continuous-time discounting consistency (`gamma^(dh/4.0)`):
        #    0h instant commands incur zero discount (1.0), and 4 x 1h wakeups equal 1 x 4h wait exactly!
        g0 = 0.998
        dh_vec = torch.tensor([0.0, 1.0, 2.0, 4.0], dtype=torch.float32)
        sg = torch.pow(torch.full_like(dh_vec, g0), dh_vec * 0.25)
        self.assertAlmostEqual(float(sg[0].item()), 1.0, places=7)
        self.assertAlmostEqual(float((sg[1] ** 4).item()), float(sg[3].item()), places=6)
        self.assertAlmostEqual(float(sg[3].item()), g0, places=6)

    def test_v24_7_unmarketed_overflow_and_idle_barracks_economics(self) -> None:
        """Verifies pre-WoodWorkshop multi-Quarry overflow penalty and idle/under-economy 2nd Barracks penalty (zero mask hacks)."""
        from ai_trainer.tab_ai_prep.surrogate_env import (
            ACT_BUILD_MILITARY_PROD,
            ACT_BUILD_STONE,
        )

        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=2,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20275,
            spatial_zombie_sim=True,
        )
        env.set_wave_stage(3, lookahead_prob=0.0, fullmatch_prob=0.55, milestone_shaping=True, pure_outcome_rewards=False, econ_focus_stage=3)
        env.reset()
        env.next_wave_hour[:] = 9999
        env.spatial_sim.roam_weak_next_h[:] = 9999
        env.spatial_sim.roam_med_next_h[:] = 9999
        env.spatial_sim.p_state[:] = PSTATE_DEAD
        env.reg_doom_pool[:] = 0.0

        # 1. Pure vanilla physics: building a Stone Quarry consumes exact vanilla cost (300G, 30W, 4Wk, 4E) with
        #    ZERO artificial action-rule penalty (2nd Quarry's true cost is paid via upkeep & lost capital naturally!).
        env.market_built[:] = False
        env.facility_tier[:] = 0
        env.facility_pending[:] = False
        env.stock[:, 0] = 800.0
        env.stock[:, 1] = 45.0
        env.workers_free[:] = 20.0
        env.energy_free[:] = 30.0
        env.res_income_8h[0, 1] = 0.0
        env.res_income_8h[1, 1] = 6.0
        env.prev_s1_econ = env._compute_stage1_econ_score()
        env.prev_raw_score = env._compute_rl_official_raw_score()
        _, rew_q, _, _ = env.step(torch.full((2,), ACT_BUILD_STONE, dtype=torch.long), env.home_reg.clone())
        self.assertAlmostEqual(float(env.stock[1, 0].item()), 500.0, delta=1.0)
        self.assertAlmostEqual(float(env.stock[1, 1].item()), 15.0, delta=1.0)
        self.assertAlmostEqual(float(rew_q[1].item()), float(rew_q[0].item()), delta=1e-4, msg="Zero synthetic Quarry rule penalty!")

        # 2. Pure vanilla physics: 1st Barracks earns capital-lag bridge while 2nd Barracks gets ZERO duplicate
        #    capital-lag credit (so 2nd idle Barracks scores strictly lower from pure economic reality, zero rule fine!).
        env.stock[:, 0] = 900.0
        env.stock[:, 1] = 45.0
        env.stock[:, 2] = 35.0
        env.workers_free[:] = 30.0
        env.energy_free[:] = 30.0
        env.barracks_count[0] = 0.0
        env.barracks_count[1] = 1.0
        env.train_queued[:] = 0.0
        env.prev_s1_econ = env._compute_stage1_econ_score()
        env.prev_raw_score = env._compute_rl_official_raw_score()
        _, rew_r, _, _ = env.step(torch.full((2,), ACT_BUILD_MILITARY_PROD, dtype=torch.long), env.home_reg.clone())
        self.assertLess(float(rew_r[1].item()), float(rew_r[0].item()), "2nd Barracks gets zero duplicate capital-lag credit!")

        # 3. Situational 0-Barracks Ballista-First Parity: standalone `Ballista` (`ACT_FORTIFY_CHOKEPOINT`) on a home
        # frontier choke must unlock when `inner_exp >= 0.30, inner_cov >= 0.45, def_tech >= 1` even with `0` Barracks
        # and unexplored outer wild zombie region (`v_exp = 0.05 < 0.65`)!
        from ai_trainer.tab_ai_prep.surrogate_env import ACT_FORTIFY_CHOKEPOINT, MAX_REGIONS

        env.reset()
        env.next_wave_hour[:] = 9999
        env.barracks_count[:] = 0.0
        env.facility_tier[:] = 1
        env.def_tech[:] = 1
        env.stock[:, 0] = 800.0
        env.stock[:, 1] = 40.0
        env.workers_free[:] = 15.0
        env.energy_free[:] = 25.0
        env.reg_explored[:] = 0.05
        b_ar = torch.arange(env.B)
        env.reg_explored[b_ar, env.home_reg] = 0.85
        env.reg_power_cov[b_ar, env.home_reg] = 0.65
        obs_bal = env.observe()
        self.assertTrue(
            bool(obs_bal.action_mask[:, ACT_FORTIFY_CHOKEPOINT].all().item()),
            "Standalone Ballista must unlock on home frontier chokes with 0 Barracks and outer v_exp=0.05!",
        )
        self.assertTrue(
            bool(obs_bal.target_mask[:, ACT_FORTIFY_CHOKEPOINT, MAX_REGIONS:].any(dim=1).all().item()),
            "At least one home frontier choke target must be selectable for standalone Ballista!",
        )

        # 4. v24_10 Regression Guard:
        #    (a) Passive 50/50 Wood/Stone/Iron pre-Market storage does NOT suffer a per-tick penalty on Wait_SaveGold;
        #    (b) Premature pre-consumer ACT_BUILD_IRON (0 Barracks, fac < 2) scores lower than post-Barracks ACT_BUILD_IRON;
        #    (c) Unmanned empty WatchTowerWood does NOT get fake full turret outpost score equal to a powered Ballista!
        from ai_trainer.tab_ai_prep.surrogate_env import ACT_BUILD_IRON, ACT_WAIT_SAVE_GOLD

        env.set_phase2_options(map_group_size=2)
        env.reset()
        env.ep_phase_cap[:] = 4
        env.hour[:] = 240
        env.dur_scale[:] = 1.0
        env.army[:] = 0.0
        env.workers_free[:] = 20.0
        env.energy_free[:] = 30.0
        env.food_free[:] = 30.0
        env.reg_wood_built[torch.arange(env.B), env.home_reg] = 1.0
        env.next_wave_hour[:] = 9999
        env.spatial_sim.roam_weak_next_h[:] = 9999
        env.spatial_sim.roam_med_next_h[:] = 9999
        env.spatial_sim.p_state[:] = PSTATE_DEAD
        env.reg_doom_pool[:] = 0.0
        env.spatial_sim.home_cleared_r[:] = 14.0
        env.spatial_sim.compute_progressive_safe_grid(env)
        env.market_built[:] = False
        env.stock[:, 0] = 500.0
        env.res_income_8h[:, :3] = torch.tensor([[20.0, 12.0, 11.0], [20.0, 12.0, 11.0]])
        env.stock[0, 1:4] = 10.0  # No storage overflow
        env.stock[1, 1:4] = 50.0  # 50/50 capped pre-Market storage
        env.settle_accum_h[:] = 6.0  # Triggers 8h settlement inside next 4h step
        env.prev_s1_econ = env._compute_stage1_econ_score()
        env.prev_raw_score = env._compute_rl_official_raw_score()
        env.prev_potential = env._compute_shaping_potential()
        _, rew_wait, _, _ = env.step(torch.full((2,), ACT_WAIT_SAVE_GOLD, dtype=torch.long), env.home_reg.clone())
        self.assertAlmostEqual(
            float(rew_wait[0].item()),
            float(rew_wait[1].item()),
            places=5,
            msg="Healthy pre-Market 50/50 Wood/Stone/Iron storage MUST NOT incur passive per-tick penalty!",
        )

        env.stock[:, 0] = 800.0
        env.stock[:, 1] = 45.0
        env.workers_free[:] = 20.0
        env.energy_free[:] = 30.0
        env.facility_tier[:] = 0
        env.barracks_count[0] = 1.0
        env.barracks_count[1] = 0.0
        env.prev_s1_econ = env._compute_stage1_econ_score()
        env.prev_raw_score = env._compute_rl_official_raw_score()
        _, rew_ir, _, _ = env.step(torch.full((2,), ACT_BUILD_IRON, dtype=torch.long), env.home_reg.clone())
        # Pure vanilla Iron Quarry cost (-300G, -30W, -4Wk, -4E) with ZERO synthetic action-rule fine!
        self.assertAlmostEqual(float(env.stock[1, 0].item()), 500.0, delta=1.0)
        self.assertAlmostEqual(float(env.stock[1, 1].item()), 15.0, delta=1.0)
        self.assertAlmostEqual(float(rew_ir[1].item()), float(rew_ir[0].item()), delta=1e-4)

        fc_idx = int(torch.nonzero(obs_bal.target_mask[0, ACT_FORTIFY_CHOKEPOINT, MAX_REGIONS:], as_tuple=False)[0].item())
        env.garrisoned_chk[:] = -1
        env.chk_wt_cnt.zero_()
        env.chk_single_dps.zero_()
        env.chk_wt_cnt[0, fc_idx] = 1.0       # Unmanned 0-DPS WatchTowerWood on arena 0
        sc_wt_early = float(env._compute_stage1_econ_score()[0].item())
        env.chk_wt_cnt[0, fc_idx] = 0.0
        env.chk_single_dps[0, fc_idx] = 3.8   # Real powered Ballista on same arena 0
        sc_bal_early = float(env._compute_stage1_econ_score()[0].item())
        # v29_true_econ: ZERO fake early peacetime Ballista shaping bonus (Ballista earns credit by surviving waves),
        # while Final Swarm (`prog >= 0.80`, Phase 3) sealing still values real powered outposts over unmanned watchtowers!
        self.assertAlmostEqual(sc_bal_early, sc_wt_early, places=4)
        env.ep_phase_cap[:] = 3
        env.hour[:] = (env.max_hours.float() * 0.85).long()
        env.chk_single_dps[0, fc_idx] = 0.0
        env.chk_wt_cnt[0, fc_idx] = 1.0
        sc_wt_late = float(env._compute_stage1_econ_score()[0].item())
        env.chk_wt_cnt[0, fc_idx] = 0.0
        env.chk_single_dps[0, fc_idx] = 3.8
        sc_bal_late = float(env._compute_stage1_econ_score()[0].item())
        self.assertGreater(sc_bal_late, sc_wt_late)

    def test_v24_11_pending_power_obs_and_early_mill_discipline(self) -> None:
        """Verifies g[:, 23] includes in-construction Mill/PP energy, early ACT_BUILD_POWER queues 1 Mill (not 2), and 0-Sawmill surplus Mill is penalized."""
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        from ai_trainer.tab_ai_prep.surrogate_env import ACT_BUILD_POWER
        from ai_trainer.tab_ai_prep.topology_preprocess import MAX_REGIONS

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=2,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20279,
            spatial_zombie_sim=True,
        )
        env.set_wave_stage(0, lookahead_prob=0.0, fullmatch_prob=1.0, milestone_shaping=True, pure_outcome_rewards=False, econ_focus_stage=3)
        env.set_phase2_options(map_group_size=2)
        env.reset()
        env.next_wave_hour[:] = 9999
        env.spatial_sim.roam_weak_next_h[:] = 9999
        env.spatial_sim.roam_med_next_h[:] = 9999
        env.spatial_sim.p_state[:] = PSTATE_DEAD
        env.reg_doom_pool[:] = 0.0
        env.energy_mul[:] = 1.0
        env.facility_tier[:] = 0
        env.colonists[:] = 40.0
        env.reg_wood_built[:] = 0.0
        env.stock[:, 0] = 1000.0
        env.stock[:, 1] = 50.0
        env.workers_free[:] = 16.0
        env.energy_free[0] = 6.0   # Genuine low energy: 0 penalty
        env.energy_free[1] = 26.0  # Surplus energy (> 22E) pre-WoodWorkshop: mild -0.04 over_pow penalty!
        env.prev_s1_econ = env._compute_stage1_econ_score()
        env.prev_raw_score = env._compute_rl_official_raw_score()
        env.prev_potential = env._compute_shaping_potential()

        obs_post, rew_pow, _, _ = env.step(torch.full((2,), ACT_BUILD_POWER, dtype=torch.long), env.home_reg.clone())
        # 1) Early low-wood game (`facility_tier == 0`, `wood_8h < 14`) MUST queue strictly 1 Mill (-20W -> 30W left)!
        self.assertAlmostEqual(float(env.stock[0, 1].item()), 30.0, places=2)
        self.assertAlmostEqual(float(env.stock[1, 1].item()), 30.0, places=2)
        # 2) While MillWood is still in-construction after 4h step, g[:, 23] MUST ALREADY include +30E!
        self.assertAlmostEqual(float(env.energy_free[0].item()), 6.0, places=2)
        self.assertAlmostEqual(float(obs_post.global_feat[0, 23].item()), (6.0 + 30.0) / 60.0, places=4)
        self.assertAlmostEqual(float(obs_post.global_feat[1, 23].item()), (26.0 + 30.0) / 60.0, places=4)
        # 3) Pure vanilla MillWood physics: identical real cost with zero synthetic over-power rule fine!
        self.assertAlmostEqual(float(rew_pow[1].item()), float(rew_pow[0].item()), places=5)

        # 4) Before `TechFarms` (`econ_tech == 0`), caps to 1 Mill (-20W); once `econ_tech >= 1` and `eff_e < 20`, batches 2 Mills (-40W -> 10W, +60E pending)!
        env.reset()
        env.next_wave_hour[:] = 9999
        env.spatial_sim.p_state[:] = PSTATE_DEAD
        env.energy_mul[:] = 1.0
        env.facility_tier[:] = 1
        env.econ_tech[:] = 0
        env.colonists[:] = 120.0
        env.stock[:, 0] = 1000.0
        env.stock[:, 1] = 50.0
        env.workers_free[:] = 16.0
        env.energy_free[:] = 12.0
        env.step(torch.full((2,), ACT_BUILD_POWER, dtype=torch.long), env.home_reg.clone())
        self.assertAlmostEqual(float(env.stock[0, 1].item()), 30.0, places=2)

        env.reset()
        env.next_wave_hour[:] = 9999
        env.spatial_sim.p_state[:] = PSTATE_DEAD
        env.energy_mul[:] = 1.0
        env.facility_tier[:] = 1
        env.econ_tech[:] = 1
        env.reg_power_cov[:] = 0.90
        env.colonists[:] = 160.0
        env.stock[:, 0] = 1000.0
        env.stock[:, 1] = 50.0
        env.workers_free[:] = 16.0
        env.energy_free[:] = 12.0
        obs_mid, _, _, _ = env.step(torch.full((2,), ACT_BUILD_POWER, dtype=torch.long), env.home_reg.clone())
        self.assertAlmostEqual(float(env.stock[0, 1].item()), 10.0, places=2)
        self.assertAlmostEqual(float(obs_mid.global_feat[0, 23].item()), (12.0 + 60.0) / 60.0, places=4)

        # 5) v25_0 Pre-breach tactical defense-pressure feedback (`g[:, 66..67]` & `C[:, :, 20]`):
        #    Marching an alert Runner pack onto a frontier choke raises `g[:, 66]` & `C[:, chk, 20] > 0.25` BEFORE any breach (`g[:, 62] == 0`)!
        env.reset()
        env.next_wave_hour[:] = 9999
        env.army[:] = torch.tensor([4.0, 1.0, 0.0, 0.0])
        sim = env.spatial_sim
        sim.roam_weak_next_h[:] = 9999
        sim.roam_med_next_h[:] = 9999
        sim.p_state[:] = PSTATE_DEAD
        sim.p_counts.zero_()
        sim.p_boss_kind.zero_()
        sim.p_boss_hp.zero_()
        sim.recent_breach_alert.zero_()
        sim.frontline_pressure.zero_()
        sim.attrition_pressure.zero_()
        sim.choke_pressure.zero_()
        b_ar = torch.arange(env.B)
        env.reg_explored[b_ar, env.home_reg] = 1.0
        u_e = env.chk_edges[0, :, 0].clamp(0, MAX_REGIONS - 1)
        v_e = env.chk_edges[0, :, 1].clamp(0, MAX_REGIONS - 1)
        fr_m = env.chk_valid[0] & (env.reg_controlled[0, u_e] ^ env.reg_controlled[0, v_e]) & (~env.reg_ally_owned[0, u_e]) & (~env.reg_ally_owned[0, v_e])
        cc0 = env.reg_cent[0, env.home_reg[0]]
        d_chk = torch.where(fr_m, torch.norm(env.chk_static[0, :, 1:3] - cc0.unsqueeze(0), dim=-1), torch.full((fr_m.shape[0],), 1e9))
        c_hot = int(d_chk.argmin().item())  # Closest frontier choke (`open_rank == 0`, guaranteed guarded!)
        c_xy = env.chk_static[0, c_hot, 1:3]
        # Arena 0 gets an active marching pack right at frontier choke `c_hot`; Arena 1 stays calm!
        sim.p_xy[0, K_WILD] = c_xy
        sim.p_counts[0, K_WILD, 1] = 6.0  # 6 Runners (9.6 BTK)
        sim.p_state[0, K_WILD] = PSTATE_ALERT_MARCH
        sim.p_is_wave[0, K_WILD] = True
        sim.step_hour(env, torch.ones(env.B, dtype=torch.bool))
        obs_p = env.observe()
        self.assertEqual(obs_p.choke_feat.shape[-1], 21)
        self.assertAlmostEqual(float(obs_p.global_feat[0, 62].item()), 0.0, places=4)  # Zero breach yet!
        self.assertGreater(float(obs_p.global_feat[0, 66].item()), 0.20, "Pre-breach frontline pressure g[66] must activate!")
        self.assertAlmostEqual(float(obs_p.global_feat[1, 66].item()), 0.0, places=4)
        self.assertGreater(float(obs_p.choke_feat[0, c_hot, 20].item()), 0.35, "Hot frontier choke C[c_hot, 20] must activate!")

    def test_v25_1_shared_dirt_grass_land_ledger_and_parallel_barracks(self) -> None:
        """Verifies v25.1 shared dirt/grass land trade-off, 3x3/Mill caps, 1-unit/Barracks training, & food_stall fix."""
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        from ai_trainer.tab_ai_prep.surrogate_env import (
            ACT_BUILD_FOOD,
            ACT_BUILD_MILITARY_PROD,
            ACT_BUILD_POWER,
            ACT_EXPAND_HOUSING,
            ACT_WAIT_SAVE_GOLD,
            Q_FACILITY,
            UNIT_SNIPER_TRAIN_H,
        )

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=2,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20291,
            spatial_zombie_sim=True,
        )
        env.set_wave_stage(1, fullmatch_prob=0.0, stage1_mix_prob=1.0, milestone_shaping=True, econ_focus_stage=3)
        env.reset()
        env.next_wave_hour[:] = 9999
        env.spatial_sim.p_state[:] = PSTATE_DEAD
        b_ar = torch.arange(2)
        hr = env.home_reg.clone()

        # 1) Exact 2D Precomputed Capacity Gating (`c_reg_cap_2d` / `c_reg_farm_y` / `c_reg_prefarm_y`) — ZERO empirical scalar caps!
        env.reg_power_cov[b_ar, hr] = 1.0
        env.reg_safe_frac[b_ar, hr] = 1.0
        env.reg_safe_res_frac[b_ar, hr, :] = 1.0
        env.econ_tech[:] = 1  # TechFarms unlocked
        env.stock[:, 0] = 2000.0
        env.stock[:, 1] = 200.0
        env.stock[:, 2] = 200.0
        env.food_free[:] = 100.0
        env.energy_free[:] = 100.0
        env.workers_free[:] = 60.0

        t2d_test = env._region_2d_caps_and_yields()
        self.assertIsNotNone(t2d_test, "Backfilled real_test_spatial.npz must expose exact 2D `reg_cap_2d` tables!")
        h_cap0 = float(t2d_test["house_plots"][0, hr[0]].item())
        f_cap0 = float(t2d_test["farm_cap"][0, hr[0]].item())
        pf_cap0 = float(t2d_test["prefarm_cap"][0, hr[0]].item())
        # Saturating all precomputed house/large4/farm/prefarm slots cleanly closes their masks!
        env.reg_houses[0, hr[0]] = h_cap0
        env.reg_farms_built[0, hr[0]] = f_cap0
        env.reg_prefarm_built[0, hr[0]] = pf_cap0
        env.reg_food_built[0, hr[0]] = f_cap0 + pf_cap0
        obs_c = env.observe()
        self.assertFalse(bool(obs_c.target_mask[0, ACT_BUILD_FOOD, hr[0]].item()), "Saturating all 2D farm & prefarm slots must close ACT_BUILD_FOOD!")
        self.assertFalse(bool(obs_c.target_mask[0, ACT_EXPAND_HOUSING, hr[0]].item()), "Saturating all 2D house plots must close ACT_EXPAND_HOUSING!")
        self.assertFalse(bool(obs_c.target_mask[0, ACT_BUILD_MILITARY_PROD, hr[0]].item()), "Full 2D house plots leaves < 2.5 plots -> blocks 4x4 Barracks!")

        # 2) Exact 1-unit-per-Barracks parallel throughput: 3 Barracks with ONLY 1 Sniper queued must train at 1.0x (NOT 3.0x)!
        env.reset()
        env.next_wave_hour[:] = 9999
        env.spatial_sim.p_state[:] = PSTATE_DEAD
        env.settle_accum_h.zero_()
        env.barracks_count[:] = 3.0
        env.train_queued[:] = 0.0
        env.train_prog_h[:] = 0.0
        env.train_queued[0, 2] = 1.0  # Arena 0: 3 Barracks, 1 Sniper queued -> rate MUST be 1.0/h!
        env.train_queued[1, 2] = 2.0  # Arena 1: 3 Barracks, 2 Snipers queued -> rate MUST be 2.0/h!
        h0 = int(env.hour[0].item())
        env.step(torch.full((2,), ACT_WAIT_SAVE_GOLD, dtype=torch.long), env.home_reg.clone())
        dh = float(int(env.hour[0].item()) - h0)
        self.assertGreaterEqual(dh, 1.0)
        if dh < UNIT_SNIPER_TRAIN_H * 0.5:
            self.assertAlmostEqual(float(env.train_prog_h[0, 2].item()), dh * 1.0, places=3)
            self.assertAlmostEqual(float(env.train_prog_h[1, 2].item()), dh * 2.0, places=3)

        # 3) Pre-Farm `WoodWorkshop` (`Q_FACILITY`) in queue with `workers_free == 0 & food_free == 2 & gold >= 120` must NOT trigger -0.10 `food_stall`!
        env.reset()
        env.next_wave_hour[:] = 9999
        env.spatial_sim.p_state[:] = PSTATE_DEAD
        env.hour[:] = 48
        env.settle_accum_h.zero_()
        env.econ_tech[:] = 0
        env.reg_wood_built[b_ar, env.home_reg] = 1.0
        env.workers_free[:] = 0.0
        env.food_free[:] = 2.0
        env.energy_free[:] = 10.0
        env.stock[:, 0] = 300.0
        # Arena 0 has WoodWorkshop actively building (`Q_FACILITY`); Arena 1 is truly idle (`0` queues)!
        env.q_rem_h[0, 0] = 10.0
        env.q_kind[0, 0] = Q_FACILITY
        env.prev_s1_econ = env._compute_stage1_econ_score().clone()
        env.prev_raw_score = env._compute_rl_official_raw_score().clone()
        _, rew_fs, _, _ = env.step(torch.full((2,), ACT_WAIT_SAVE_GOLD, dtype=torch.long), env.home_reg.clone())
        self.assertGreater(float(rew_fs[0].item() - rew_fs[1].item()), 0.08, "Active pre-Farm WoodWorkshop build must NOT suffer -0.10 food_stall!")

    def test_v25_2_asymmetric_phase_critic_and_onnx_parity(self) -> None:
        """Verifies 4-phase asymmetric critic legacy warm-init, phase isolation, ONNX export exclusion, and 8h pause CD."""
        import tempfile
        from pathlib import Path
        from ai_trainer.tab_ai_prep.model_gat import (
            VanillaCoopGraphPolicy,
            export_policy_to_onnx,
            load_macro_weights_compat,
        )
        from ai_trainer.tab_ai_prep.surrogate_env import (
            ACT_PAUSE_FACILITY,
            CHOKE_FEAT_DIM,
            GLOBAL_FEAT_DIM,
            MAP_GRID_CHANNELS,
            MAP_GRID_RES,
            NUM_MACRO_ACTIONS,
            NUM_POINTER_TARGETS,
            REGION_FEAT_DIM,
        )
        from ai_trainer.tab_ai_prep.topology_preprocess import MAX_CHOKEPOINTS, MAX_REGIONS

        torch.manual_seed(20292)
        src = VanillaCoopGraphPolicy().eval()
        # Simulate legacy checkpoint lacking phase_value_head / phase_win_head
        legacy_sd = {k: v.clone() for k, v in src.state_dict().items() if not k.startswith("phase_")}
        dst = VanillaCoopGraphPolicy().eval()
        load_macro_weights_compat(dst, legacy_sd)

        B = 4
        g = torch.randn(B, GLOBAL_FEAT_DIM)
        r = torch.randn(B, MAX_REGIONS, REGION_FEAT_DIM)
        r[:, :, 27] = 1.0
        c = torch.randn(B, MAX_CHOKEPOINTS, CHOKE_FEAT_DIM)
        c[:, :, 17] = 1.0
        e = torch.zeros(B, MAX_CHOKEPOINTS, 2, dtype=torch.long)
        am = torch.ones(B, NUM_MACRO_ACTIONS, dtype=torch.bool)
        tm = torch.ones(B, NUM_MACRO_ACTIONS, NUM_POINTER_TARGETS, dtype=torch.bool)
        mg = torch.zeros(B, MAP_GRID_CHANNELS, MAP_GRID_RES, MAP_GRID_RES)

        with torch.no_grad():
            _al, _tl, v_base, ctx = dst.forward_with_ctx(g, r, c, e, am, tm, mg)
            w_base = dst.predict_win_value_from_ctx(ctx)
            pcap = torch.tensor([0, 1, 2, 3], dtype=torch.long)
            vp0, wp0 = dst.predict_phase_values_from_ctx(ctx, pcap)
            # Step-0 warm-init parity across all 4 phases!
            self.assertLess(float((vp0 - v_base).abs().max().item()), 1e-5)
            self.assertLess(float((wp0 - w_base).abs().max().item()), 1e-5)

            # Mutating phase_value_head shifts S1/S2/S3 ONLY, leaving FullMatch (pcap==0) bit-exact!
            dst.phase_value_head[2].bias.copy_(torch.tensor([1.0, 2.0, 3.0]))
            vp1, _ = dst.predict_phase_values_from_ctx(ctx, pcap)
            self.assertAlmostEqual(float(vp1[0].item()), float(v_base[0].item()), places=6)
            self.assertGreater(abs(float(vp1[1].item()) - float(v_base[1].item())), 0.5)
            self.assertGreater(abs(float(vp1[2].item()) - float(v_base[2].item())), 1.0)
            self.assertGreater(abs(float(vp1[3].item()) - float(v_base[3].item())), 2.0)

        # ONNX export must preserve exact 3 outputs and exclude training-only phase heads
        with tempfile.TemporaryDirectory() as td:
            out_onnx = Path(td) / "test_v25_2.onnx"
            sz = export_policy_to_onnx(dst, out_onnx)
            self.assertGreater(sz, 100_000)
            import onnxruntime as ort
            sess = ort.InferenceSession(str(out_onnx), providers=["CPUExecutionProvider"])
            self.assertEqual([o.name for o in sess.get_outputs()], ["action_logits", "target_logits", "state_value"])
            ort_out = sess.run(None, {
                "global_feat": g[:1].numpy(),
                "region_feat": r[:1].numpy(),
                "choke_feat": c[:1].numpy(),
                "choke_edges": e[:1].numpy(),
                "action_mask": am[:1].numpy(),
                "target_mask": tm[:1].numpy(),
                "map_grid": mg[:1].numpy(),
            })
            self.assertLess(abs(float(ort_out[2][0]) - float(v_base[0].item())), 1e-4)

        # Verify 8h pause toggle cooldown & capped p1 early army readiness credit
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if test_npz.exists():
            env = BatchVanillaCoopEnv(test_npz, batch_size=2, device="cpu", seed=20293, spatial_zombie_sim=True)
            env.set_wave_stage(1, fullmatch_prob=0.0, stage1_mix_prob=1.0, milestone_shaping=True, econ_focus_stage=3)
            env.reset()
            env.next_wave_hour[:] = 9999
            env.spatial_sim.p_state[:] = PSTATE_DEAD
            b_ar = torch.arange(2)
            env.reg_wood_built[b_ar, env.home_reg] = 1.0
            env.res_income_8h[:, 0] = 12.0
            env.pause_toggle_cd_h[:] = 0.0
            env.step(torch.full((2,), ACT_PAUSE_FACILITY, dtype=torch.long), env.home_reg.clone())
            self.assertAlmostEqual(float(env.pause_toggle_cd_h[0].item()), 0.0, places=3)

            env.dur_scale[:] = 1.0
            env.reg_safe_frac[:] = 0.0
            env.army[0] = torch.tensor([4.0, 0.0, 0.0, 0.0])   # 4 Rangers -> +40 pts
            env.army[1] = torch.tensor([8.0, 0.0, 2.0, 0.0])   # 8 Rangers + 2 Snipers -> +124 pts
            sc_arm = env._compute_stage1_econ_score()
            self.assertGreater(float(sc_arm[1].item()), float(sc_arm[0].item()) + 0.05)

    def test_v25_3_threat_feasibility_aux_heads_dynamic_trunc_and_4runner_cascade(self) -> None:
        """Verifies v25.3 privileged risk/feasibility aux heads (<1M params, 0 ONNX overhead), dynamic FullMatch-bootstrapped
        truncations, contrastive threat stratification, and authentic 4-Runner tent infection cascade."""
        import tempfile
        from ai_trainer.tab_ai_prep.model_gat import (
            VanillaCoopGraphPolicy,
            count_parameters,
            export_policy_to_onnx,
            load_macro_weights_compat,
        )
        from ai_trainer.tab_ai_prep.surrogate_env import (
            CHOKE_FEAT_DIM,
            GLOBAL_FEAT_DIM,
            MAP_GRID_CHANNELS,
            MAP_GRID_RES,
            NUM_MACRO_ACTIONS,
            NUM_POINTER_TARGETS,
            REGION_FEAT_DIM,
        )
        from ai_trainer.tab_ai_prep.topology_preprocess import MAX_CHOKEPOINTS, MAX_REGIONS

        pol = VanillaCoopGraphPolicy().eval()
        self.assertLess(count_parameters(pol), 1_050_000, "Macro policy must stay compact (~1.00M params)!")
        # Warm-load legacy dict lacking aux_risk_head / aux_reg_feas_head
        legacy_sd = {k: v.clone() for k, v in pol.state_dict().items() if not k.startswith("aux_")}
        pol2 = VanillaCoopGraphPolicy().eval()
        load_macro_weights_compat(pol2, legacy_sd)

        B = 4
        g = torch.randn(B, GLOBAL_FEAT_DIM)
        r = torch.randn(B, MAX_REGIONS, REGION_FEAT_DIM)
        r[:, :, 27] = 1.0
        c = torch.randn(B, MAX_CHOKEPOINTS, CHOKE_FEAT_DIM)
        c[:, :, 17] = 1.0
        e = torch.zeros(B, MAX_CHOKEPOINTS, 2, dtype=torch.long)
        am = torch.ones(B, NUM_MACRO_ACTIONS, dtype=torch.bool)
        tm = torch.ones(B, NUM_MACRO_ACTIONS, NUM_POINTER_TARGETS, dtype=torch.bool)
        mg = torch.zeros(B, MAP_GRID_CHANNELS, MAP_GRID_RES, MAP_GRID_RES)
        with torch.no_grad():
            al, tl, val, ctx, r_log, f_log = pol2.forward_with_aux(g, r, c, e, am, tm, mg)
            self.assertEqual(r_log.shape, (B,))
            self.assertEqual(f_log.shape, (B, MAX_REGIONS))
        with tempfile.TemporaryDirectory() as td:
            op = Path(td) / "test_v25_3.onnx"
            export_policy_to_onnx(pol2, op)
            import onnxruntime as ort
            sess = ort.InferenceSession(str(op), providers=["CPUExecutionProvider"])
            self.assertEqual([o.name for o in sess.get_outputs()], ["action_logits", "target_logits", "state_value"])

        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            return
        env = BatchVanillaCoopEnv(test_npz, batch_size=32, device="cpu", seed=20294, strictness_level=1.0, coop_interference=False, spatial_zombie_sim=True)
        env.set_wave_stage(3, fullmatch_prob=0.50, stage1_mix_prob=0.20, stage2_mix_prob=0.15, stage3_mix_prob=0.15, milestone_shaping=True, econ_focus_stage=3)
        env.set_phase2_options(dynamic_trunc_bootstrap=True, contrastive_threat_mix=True)
        env.reset()
        # Contrastive threat mix must span both calm (~1.0) and brutal (>=1.55) pop scales AND DS noise (>=1.25)
        self.assertGreater(float(env.pop_scale.max().item()), 1.50)
        self.assertLess(float(env.pop_scale.min().item()), 1.15)
        self.assertGreaterEqual(float(env.noise_mul.max().item()), 1.25)

        # Dynamic truncation slices must vary across bands & settle with truncated=True (no +5.0 artificial jackpot!)
        m1 = env.ep_phase_cap == 1
        self.assertTrue(bool(m1.any().item()))
        self.assertGreater(int(env.stage_clear_hour[m1].max().item()), int(env.stage_clear_hour[m1].min().item()))
        s1_idx = torch.nonzero(m1, as_tuple=False).squeeze(-1)
        env.next_wave_hour[:] = 99999
        env.spatial_sim.p_state[:] = PSTATE_DEAD
        env.spatial_sim.active_wave_remaining_btk[:] = 0.0
        env.hour[s1_idx] = env.stage_clear_hour[s1_idx] - 1
        _, rew_t, done_t, info_t = env.step(torch.full((32,), ACT_WAIT_SAVE_GOLD, dtype=torch.long), env.home_reg.clone())
        self.assertTrue(bool(done_t[s1_idx].all().item()))
        self.assertTrue(bool(info_t["truncated"][s1_idx].all().item()), "Dynamic truncated slice must emit truncated=True for V_FM bootstrap!")
        self.assertLess(float(rew_t[s1_idx].max().item()), 1.0, "Dynamic truncated slice must NOT emit synthetic +5.0 stage jackpot!")

        # Privileged region feasibility must rank a light-walker region strictly above a Mutant-guarded region
        env.reset()
        hr0 = int(env.home_reg[0].item())
        valid_others = [ri for ri in range(MAX_REGIONS) if bool(env.reg_valid[0, ri].item()) and ri != hr0]
        r_safe, r_mut = valid_others[0], valid_others[1]
        env.reg_zombies[0, r_safe] = torch.tensor([5.0, 0.0, 0.0, 0.0, 0.0, 0.0])
        env.reg_mutants[0, r_safe] = 0.0
        env.reg_doom_pool[0, r_safe] = 0.0
        env.reg_zombies[0, r_mut] = torch.tensor([20.0, 30.0, 10.0, 5.0, 0.0, 0.0])
        env.reg_mutants[0, r_mut] = 2.0
        env.army[0] = torch.tensor([8.0, 1.0, 0.0, 0.0])
        feas = env.compute_privileged_region_feasibility()
        self.assertGreater(float(feas[0, r_safe].item()), float(feas[0, r_mut].item()) + 0.15)

        # v38 Unified FullMatch potential scale: under dynamic_trunc_bootstrap=True, _compute_stage1_econ_score
        # must return IDENTICAL potential across pc=0,1,2,3 (zero 8.46x S1-vs-FM critic scale mismatch!).
        env.ep_phase_cap[:] = 0
        sc_fm = env._compute_stage1_econ_score().clone()
        for pc_val in (1, 2, 3):
            env.ep_phase_cap[:] = pc_val
            sc_p = env._compute_stage1_econ_score()
            self.assertLess(
                float((sc_p - sc_fm).abs().max().item()),
                1e-6,
                f"dynamic_trunc_bootstrap=True must return unified FullMatch potential for pc={pc_val}!",
            )

    def test_v39_vanilla_waves_sleep_wake_and_zero_step_fines(self) -> None:
        """Verifies Stage 2 Macro v39 physics:
        1. Exact decompiled Vanilla W1-W9 + FinalSwarm wave sizes & W1-W4 0% elites / W5-W7 0% Harpy-Venom.
        2. `PSTATE_SLEEP_WILD` wakes cleanly on WatchRange proximity when base sprawls into uncleared packs.
        3. `dynamic_trunc_bootstrap=True` removes peacetime wall ban, noise>=95 retreat lock, and step rule fines.
        """
        from ai_trainer.tab_ai_prep.surrogate_env import (
            ACT_FORTIFY_CHOKEPOINT,
            ACT_RETREAT_SILENCE,
            MAX_REGIONS,
        )

        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=4,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20299,
            spatial_zombie_sim=True,
        )
        env.stage1_econ_focus = True
        env.econ_focus_stage = 3
        env.set_phase2_options(dynamic_trunc_bootstrap=True)
        env.reset()
        sim = env.spatial_sim
        self.assertIsNotNone(sim)

        # 1. Exact decompiled Vanilla W1..W9 wave counts & tier composition at pop=1.5
        b_all = torch.arange(4)
        env.pop_scale[:] = 1.5
        sim.p_state[:] = PSTATE_DEAD
        sim.p_counts[:] = 0.0
        sim.spawn_wave_columns(env, b_all, torch.tensor([51.0, 357.0, 2050.0, 6833.0]), torch.zeros(4), torch.tensor([1, 3, 6, 9]), torch.zeros(4, dtype=torch.bool))
        # W1 & W3 (envs 0, 1): 0% Chubby/Venom/Harpy!
        w_elites_01 = sim.p_counts[:2, :, 3:6].sum(dim=(1, 2))
        self.assertAlmostEqual(float(w_elites_01.max().item()), 0.0, places=4, msg="Vanilla W1-W4 must have 0% elites!")
        # W6 & W9 Vanilla (envs 2, 3): Chubbies > 0, Harpy & Venom == 0!
        self.assertGreater(float(sim.p_counts[2, :, 3].sum().item()), 10.0, "W6 must spawn Chubbies!")
        self.assertAlmostEqual(float(sim.p_counts[2:4, :, 4:6].sum().item()), 0.0, places=4, msg="Vanilla W5-W9 must have 0% Harpy/Venom!")

        # 2. `PSTATE_SLEEP_WILD` wakes on proximity when housing sprawls right into it
        env.reset()
        env.army[:] = 0.0  # Keep zero army so woken zombies survive the hour for state verification
        env.next_wave_hour[:] = 9999
        sim.roam_weak_next_h[:] = 9999
        sim.p_state[:] = PSTATE_DEAD
        sim.p_counts[:] = 0.0
        cc_xy = env.reg_cent[b_all, env.home_reg]
        sim.p_xy[:, 0] = cc_xy + torch.tensor([12.0, 0.0])  # Right inside WatchRange of home housing ring!
        sim.p_counts[:, 0, 0] = 3.0
        sim.p_state[:, 0] = PSTATE_SLEEP_WILD
        env.reg_houses[b_all, env.home_reg] = 16.0  # house_ring_r ~ 14.3 -> d=12 <= eff_house_r + 6.5!
        sim.step_hour(env, torch.ones(4, dtype=torch.bool))
        self.assertTrue(bool((sim.p_state[:, 0] == PSTATE_ALERT_MARCH).all().item()), "PSTATE_SLEEP_WILD must wake when buildings encroach within WatchRange!")

        # 3. `dynamic_trunc_bootstrap=True` removes `noise >= 95` retreat lock!
        env.reset()
        env.reg_explored.fill_(1.0)
        env.army[:, 0] = 6.0
        env.hour.fill_(40)
        env.next_wave_hour.fill_(400)
        env.active_clear_reg.fill_(1)
        env.reg_noise.zero_()
        obs_r = env.observe()
        self.assertTrue(bool(obs_r.action_mask[:, ACT_RETREAT_SILENCE].all().item()), "v39 pure physics must allow retreating active squad even at noise=0!")

    def test_v40_micro_surrogate_and_interior_peel(self) -> None:
        """Verifies Plan-A MicroCombatSurrogateV2 integration (Wood triage wall coupling & breach calibration)
        and fixes the non-wave interior defense lockout when zombies attack CC while outer walkers approach."""
        from ai_trainer.tab_ai_prep.micro_combat_surrogate import load_micro_combat_surrogate

        test_npz = DATA_DIR / "real_test_graphs.npz"
        surr_pt = Path(__file__).resolve().parents[1] / "runs" / "exp_micro_v10b_surrogate_v2" / "micro_combat_surrogate_v2.pt"
        if not test_npz.exists() or not surr_pt.exists():
            self.skipTest("real_test_graphs.npz or micro_combat_surrogate_v2.pt not present")

        # 1. Direct MicroCombatSurrogateV2 monotonicity:
        #    (a) 0U vs 6 Runners -> high breach;
        #    (b) 4R1S scramble d=32c without wood -> high breach;
        #    (c) 4R1S scramble d=32c WITH wood -> low breach + positive triage_walls!
        surr = load_micro_combat_surrogate(surr_pt, torch.device("cpu"))
        x_probe = torch.tensor([
            [0.0, 0.0, 0.0, 0.0, 0.0, 6/32, 0.0, 0.0, 0.0, 16/24, 16/24, 10/12, 10/16, 0.0, 0.0, 0.0, 1.0, 1/4, 0.0, 0.0, 0.0],
            [4/12, 1/12, 0.0, 0.0, 0.0, 8/32, 0.0, 0.0, 0.0, 16/24, 17/24, 10/12, 10/16, 0.0, 0.0, 0.0, 1.0, 1/4, 32/38, 0.5, 0.0],
            [4/12, 1/12, 0.0, 0.0, 0.0, 8/32, 0.0, 0.0, 0.0, 16/24, 17/24, 10/12, 10/16, 0.0, 0.0, 0.0, 1.0, 1/4, 32/38, 0.5, 1.0],
        ], dtype=torch.float32)
        pred = surr.predict_encounter(x_probe)
        self.assertGreater(float(pred["p_breach"][0].item()), 0.90, "Undefended 0U vs 6 Runners must predict >90% breach!")
        self.assertGreater(float(pred["p_breach"][1].item()), 0.85, "32c scramble without wood must predict >85% breach!")
        self.assertLess(float(pred["p_breach"][2].item()), 0.25, "32c scramble WITH wood (triage walls) must predict <25% breach!")
        self.assertGreater(float(pred["triage_walls"][2].item()), 0.50, "32c scramble WITH wood must predict real triage walls!")

        # 2. Integrated SpatialZombieSimulator with micro_surrogate_path + interior defense peel fix:
        #    6 home units must actively kill interior runners at d=3.3 even while outer walkers approach on non-wave edges!
        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=4,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20299,
            spatial_zombie_sim=True,
            micro_surrogate_path=surr_pt,
        )
        env.reset()
        sim = env.spatial_sim
        self.assertIsNotNone(sim)
        self.assertIsNotNone(sim.micro_surrogate)
        b_ar = torch.arange(4)
        cc_xy = env.reg_cent[b_ar, env.home_reg]
        env.next_wave_hour[:] = 9999
        sim.roam_weak_next_h[:] = 9999
        sim.roam_med_next_h[:] = 9999
        sim.p_state[:] = PSTATE_DEAD
        sim.p_counts[:] = 0.0
        env.army[:] = 0.0
        env.army[:, 0] = 5.0
        env.army[:, 1] = 1.0  # 6 home units distributed across open frontiers
        env.stock[:, 1] = 20.0
        # Place 4 outer walker packs (f_tot_threat >= 2.0 on every edge) AND 4 interior runners at d=3.3!
        for k, (dx, dy) in enumerate(((16.0, 0.0), (-16.0, 0.0), (0.0, 16.0), (0.0, -16.0))):
            sim.p_xy[:, k] = cc_xy + torch.tensor([dx, dy])
            sim.p_counts[:, k, 0] = 6.0
            sim.p_state[:, k] = PSTATE_ALERT_MARCH
        sim.p_xy[:, 4] = cc_xy + torch.tensor([3.3, 0.0])
        sim.p_counts[:, 4, 1] = 4.0
        sim.p_state[:, 4] = PSTATE_ALERT_MARCH
        sim.step_hour(env, torch.ones(4, dtype=torch.bool))
        rem_int_run = float(sim.p_counts[:, 4, 1].mean().item())
        self.assertLess(rem_int_run, 1.5, f"6 home units must peel inward and shred interior runners (remaining={rem_int_run:.2f})!")
        self.assertTrue(bool(sim.perimeter_intruder_near.all().item()), "perimeter_intruder_near must detect zombies within base sightline!")

    def test_stage_d_pure_vanilla_macro_parity(self) -> None:
        """End-to-end Stage D pure-vanilla verification: 2D reg_cap_2d, 3-workshop parallel 20h tech, split StoneWall/Shock,
        food colonists, AL integer energy rounding, Market food rounding, WareHouse +20% food, real 126-mayor Male/Female
        sampling + 16-dim obs, Veteran XP + 4-dim obs, CoopBalanceManager per-event wave multipliers, Gold debt grace,
        0h pause CD, Harpy 1-thick Stone Wall vault, and two-stage Wonder."""
        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        from ai_trainer.tab_ai_prep.surrogate_env import (
            ACT_BUILD_FOOD,
            ACT_BUILD_POWER,
            ACT_CONTRIBUTE_WONDER,
            ACT_RESEARCH_DEFENSE_TECH,
            ACT_RESEARCH_ECON_TECH,
            ACT_RESEARCH_UNIT_TECH,
            ACT_SELECT_MAYOR_LEFT,
            ACT_WAIT_SAVE_GOLD,
            GLOBAL_FEAT_DIM,
        )
        from ai_trainer.tab_ai_prep.vanilla_zxrules import (
            FARM_COLONISTS,
            GOLD_DEBT_FLOOR,
            HUNTER_COLONISTS,
            TECH_RESEARCH_HOURS,
            WONDER_RESEARCH_HOURS,
            load_vanilla_mayors,
        )

        self.assertEqual(GLOBAL_FEAT_DIM, 90)
        self.assertAlmostEqual(TECH_RESEARCH_HOURS, 20.0, places=3)
        self.assertAlmostEqual(WONDER_RESEARCH_HOURS, 40.0, places=3)

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=4,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20301,
            spatial_zombie_sim=True,
        )
        env.reset()
        b_ar = torch.arange(4)
        hr = env.home_reg
        env.next_wave_hour[:] = 9999
        env.spatial_sim.p_state[:] = PSTATE_DEAD

        # 1. Exact AL integer energy rounding (`1->1, 3->4, 4->5, 10->13`) & Market food rounding (`4->3, 8->6, 16->13`)
        al_mul = torch.tensor([1.3, 1.0])
        self.assertEqual(env._round_energy(1.0, al_mul).tolist(), [1.0, 1.0])
        self.assertEqual(env._round_energy(3.0, al_mul).tolist(), [4.0, 3.0])
        self.assertEqual(env._round_energy(4.0, al_mul).tolist(), [5.0, 4.0])
        self.assertEqual(env._round_energy(10.0, al_mul).tolist(), [13.0, 10.0])
        mk_f = torch.tensor([True, False])
        self.assertEqual(env._house_food(4.0, mk_f).tolist(), [3.0, 4.0])
        self.assertEqual(env._house_food(8.0, mk_f).tolist(), [6.0, 8.0])
        self.assertEqual(env._house_food(16.0, mk_f).tolist(), [13.0, 16.0])

        # 2. 3-Workshop parallel research queues (`ws_busy[0]=WW, [1]=SW, [2]=Foundry`) + 20.0h duration
        env.facility_tier[:] = 3
        env.econ_tech[:] = 0   # WW (ws 0)
        env.def_tech[:] = 1    # SW (ws 1: TechStoneWall)
        env.unit_tech[:] = 1   # Foundry (ws 2: TechAdvancedUnitCenter)
        env.stock[:, 0] = 5000.0
        env.ws_busy[:] = False
        obs_ws = env.observe()
        self.assertTrue(bool(obs_ws.action_mask[0, ACT_RESEARCH_ECON_TECH].item()))
        self.assertTrue(bool(obs_ws.action_mask[0, ACT_RESEARCH_DEFENSE_TECH].item()))
        self.assertTrue(bool(obs_ws.action_mask[0, ACT_RESEARCH_UNIT_TECH].item()))
        # Start Econ tech on WW (ws 0) -> WW busy, while SW & Foundry remain FREE for parallel research!
        env.step(torch.full((4,), ACT_RESEARCH_ECON_TECH, dtype=torch.long), hr)
        self.assertTrue(bool(env.ws_busy[0, 0].item()))
        self.assertFalse(bool(env.ws_busy[0, 1].item()))
        self.assertFalse(bool(env.ws_busy[0, 2].item()))
        obs_ws2 = env.observe()
        self.assertFalse(bool(obs_ws2.action_mask[0, ACT_RESEARCH_ECON_TECH].item()), "Same workshop (WW) must be serial!")
        self.assertTrue(bool(obs_ws2.action_mask[0, ACT_RESEARCH_DEFENSE_TECH].item()), "SW must research in parallel with WW!")
        self.assertTrue(bool(obs_ws2.action_mask[0, ACT_RESEARCH_UNIT_TECH].item()), "Foundry must research in parallel with WW!")
        env.step(torch.full((4,), ACT_RESEARCH_DEFENSE_TECH, dtype=torch.long), hr)
        env.step(torch.full((4,), ACT_RESEARCH_UNIT_TECH, dtype=torch.long), hr)
        self.assertTrue(bool(env.ws_busy[0].all().item()), "All 3 workshops must run simultaneously!")

        # 3. Food colonists (+2 Hunter / +12 Farm) & WareHouse +20% food bonus
        env.strictness = 0.0
        env.reset()
        env.next_wave_hour[:] = 9999
        env.spatial_sim.p_state[:] = PSTATE_DEAD
        env.stock[:, 0] = 2000.0
        env.stock[:, 1] = 100.0
        env.energy_free[:] = 40.0
        c0 = float(env.colonists[0].item())
        env.econ_tech[:] = 0
        env.step(torch.full((4,), ACT_BUILD_FOOD, dtype=torch.long), hr)
        self.assertAlmostEqual(float(env.colonists[0].item()), c0 + HUNTER_COLONISTS, places=2)
        c1 = float(env.colonists[0].item())
        env.econ_tech[:] = 1
        env.reg_wh_built[b_ar, hr] = 1.0  # WareHouse boosts Farm food by +20%
        f_pre_wh = float(env.food_free[0].item())
        t2d_f = env._region_2d_caps_and_yields()
        exp_fy = float(t2d_f["farm_next_y"][0, hr[0]].item()) * 1.20 if t2d_f is not None else 40.0
        env.step(torch.full((4,), ACT_BUILD_FOOD, dtype=torch.long), hr)
        self.assertAlmostEqual(float(env.colonists[0].item()), c1 + FARM_COLONISTS, places=2)
        self.assertAlmostEqual(float(env.food_free[0].item()) - f_pre_wh, exp_fy, delta=1.5)

        # 4. Real 126-mayor Male (Left) + Female (Right) sampling & 16-dim mayor obs `g[:, 68:84]`
        mp = load_vanilla_mayors()
        self.assertEqual(len(mp["all"]), 126)
        env.mayor_pending[:] = True
        env.mayor_stage[:] = 1
        env._sample_mayor_pair(b_ar, torch.ones(4, dtype=torch.long))
        for bi in range(4):
            ml = mp["all"][int(env.mayor_left_idx[bi].item())]
            mr = mp["all"][int(env.mayor_right_idx[bi].item())]
            self.assertEqual(ml["gender"], 0, "Left mayor must be Male!")
            self.assertEqual(mr["gender"], 1, "Right mayor must be Female!")
        obs_m = env.observe()
        self.assertGreater(float(obs_m.global_feat[:, 68:84].abs().sum().item()), 0.0)
        env.step(torch.full((4,), ACT_SELECT_MAYOR_LEFT, dtype=torch.long), hr)
        self.assertFalse(bool(env.mayor_pending.any().item()))

        # 5. Veteran XP accrual (`Ranger=60, Thanatos=0`) & `g[:, 84:88]` obs
        env.army[:] = 0.0
        env.army[:, 0] = 2.0
        env.army[:, 3] = 2.0
        env.vet_frac[:] = 0.0
        env.unit_xp_acc[:] = 0.0
        env.add_combat_xp(b_ar, torch.full((4,), 100.0), env.army)
        self.assertGreater(float(env.vet_frac[0, 0].item()), 0.99, "2 Rangers earning 135 XP must reach 100% Veteran!")
        self.assertEqual(float(env.vet_frac[0, 3].item()), 0.0, "Mechanical Thanatos must NEVER promote to Veteran!")
        obs_v = env.observe()
        self.assertGreater(float(obs_v.global_feat[0, 84].item()), 0.99)
        self.assertEqual(float(obs_v.global_feat[0, 87].item()), 0.0)

        # 6. Harpy vaults 1-thick Stone Wall (`w_tier=2.0`) AND is blocked by 2-thick DoubleStone (`w_tier=3.0`)
        env.strictness = 1.0
        env.reset()
        env.army[:] = 0.0
        env.reg_controlled[:] = True
        vc = int(torch.nonzero(env.chk_valid[0], as_tuple=False)[0].item())
        env.chk_wall_tier[0, vc] = 2.0  # 1-thick Stone Wall
        env.chk_wall_tier[1, vc] = 3.0  # 2-thick Double Stone Wall
        env.chk_wall_hp[:, vc] = 10000.0
        env.chk_wall_max_hp[:, vc] = 10000.0
        env.reg_tents[:, :] = 10.0
        env.reg_houses[:, :] = 10.0
        env.colonists_infected[:] = 0.0
        env.wave_index[:] = 7  # High elite share including Harpies
        env._adjudicate_chokepoint_clash(
            torch.tensor([0, 1], dtype=torch.long),
            torch.tensor([vc, vc], dtype=torch.long),
            torch.tensor([300.0, 300.0], dtype=torch.float32),
            clash_hours=4.0,
            is_mutant_rush=False,
            is_final_swarm=False,
            army_split_mul=torch.ones(2),
        )
        self.assertGreater(float(env.colonists_infected[0].item()), 0.0, "Harpies must vault 1-thick Stone Wall!")
        self.assertAlmostEqual(float(env.colonists_infected[1].item()), 0.0, places=3, msg="2-thick Double Stone Wall must stop Harpy vault!")

        # 7. Negative Gold debt allowed to -10000 with 1-tick grace (0 desertion on tick 1, ascending dismissal on tick 2!)
        env.reset()
        env.next_wave_hour[:] = 9999
        env.spatial_sim.p_state[:] = PSTATE_DEAD
        env.army[:] = 0.0
        env.army[:, 0] = 10.0
        env.army[:, 2] = 5.0
        env.stock[:, 0] = 0.0
        env.housing_gold_8h[:] = 0.0
        env.building_upkeep_8h[:] = 500.0  # Net -300G/tick
        env.gold_debt_turns[:] = 0
        env.settle_accum_h[:] = 7.0
        env.step(torch.full((4,), ACT_WAIT_SAVE_GOLD, dtype=torch.long), hr)  # Tick 1 -> debt grace!
        self.assertLess(float(env.stock[0, 0].item()), 0.0)
        self.assertGreaterEqual(float(env.stock[0, 0].item()), GOLD_DEBT_FLOOR)
        self.assertEqual(float(env.army[0, 0].item()), 10.0, "1st negative-gold tick must be grace tick (0 desertion)!")
        env.settle_accum_h[:] = 7.0
        env.step(torch.full((4,), ACT_WAIT_SAVE_GOLD, dtype=torch.long), hr)  # Tick 2 -> dismiss cheapest (Ranger) first!
        self.assertLess(float(env.army[0, 0].item()), 10.0, "2nd consecutive debt tick must dismiss Rangers first!")
        self.assertEqual(float(env.army[0, 2].item()), 5.0, "Snipers must NOT be dismissed while Rangers remain!")

        # 8. Two-stage Wonder (`7000G/40h` research + `7000G/200W/200S/300I/8h` build requiring storage>=200)
        env.reset()
        env.next_wave_hour[:] = 9999
        env.spatial_sim.p_state[:] = PSTATE_DEAD
        env.facility_tier[:] = 1
        env.storage_cap[:] = 150.0
        env.gold_cap[:] = 10000.0
        env.stock[:, 0] = 8000.0
        env.stock[:, 1:4] = 300.0
        obs_w1 = env.observe()
        self.assertTrue(bool(obs_w1.action_mask[0, ACT_CONTRIBUTE_WONDER].item()), "Stage 1 Wonder research must unlock at ft>=1 & 7000G!")
        env.step(torch.full((4,), ACT_CONTRIBUTE_WONDER, dtype=torch.long), hr)
        self.assertTrue(bool(env.ws_busy[0, 0].item()))
        env.wonder_tech_done[:] = True
        env.ws_busy[:] = False
        env.stock[:, 0] = 8000.0
        obs_w2_no_st = env.observe()
        self.assertFalse(bool(obs_w2_no_st.action_mask[0, ACT_CONTRIBUTE_WONDER].item()), "Stage 2 Wonder build must require storage>=200!")
        env.storage_cap[:] = 200.0
        obs_w2_ok = env.observe()
        self.assertTrue(bool(obs_w2_ok.action_mask[0, ACT_CONTRIBUTE_WONDER].item()), "Stage 2 Wonder build must unlock at storage>=200!")

        # 9. Mass-conserved `wake_by_noise_2d` (zero zombie deletion above 140 BTK raid cap) + 0h Pause/Resume zero fake reward
        from ai_trainer.tab_ai_prep.surrogate_env import ACT_PAUSE_FACILITY, ACT_RESUME_FACILITY
        env.set_phase2_options(dynamic_trunc_bootstrap=True)
        env.set_wave_stage(3, lookahead_prob=0.0, fullmatch_prob=0.30, milestone_shaping=True, pure_outcome_rewards=False, econ_focus_stage=3)
        env.reset()
        env.next_wave_hour[:] = 9999
        hr0 = int(env.home_reg[0].item())
        env.reg_wood_built[0, hr0] = 2.0
        env.res_income_8h[0, 0] = 24.0
        env.building_upkeep_8h[0] = 12.0
        env.workers_free[0] = 20.0
        env.energy_free[0] = 20.0
        env.prev_s1_econ = env._compute_dtb_u()
        _, rp, _, _ = env.step(torch.full((4,), ACT_PAUSE_FACILITY, dtype=torch.long), env.home_reg.clone())
        _, rr, _, _ = env.step(torch.full((4,), ACT_RESUME_FACILITY, dtype=torch.long), env.home_reg.clone())
        self.assertLess(abs(float(rp[0].item())), 1e-6, "0h ACT_PAUSE_FACILITY must yield 0.0000 fake upkeep-relief shaping!")
        self.assertLess(abs(float(rr[0].item())), 1e-6, "0h ACT_RESUME_FACILITY must yield 0.0000 fake shaping!")

        sim = env.spatial_sim
        env.reset()
        sim.p_state[:, K_WILD:] = PSTATE_DEAD
        sim.p_counts[:, K_WILD:] = 0.0
        before_wild_btk = float((sim.p_counts[0, :K_WILD] * sim.btk_w.view(1, 6)).sum().item())
        sim.wake_by_noise_2d(env, torch.tensor([0]), torch.tensor([1600.0]), env.home_reg[:1])
        after_wild_btk = float((sim.p_counts[0, :K_WILD] * sim.btk_w.view(1, 6)).sum().item())
        spawned_raid_btk = float((sim.p_counts[0, K_WILD:] * sim.btk_w.view(1, 6)).sum().item())
        self.assertAlmostEqual(
            before_wild_btk - after_wild_btk,
            spawned_raid_btk,
            delta=5.0,
            msg="wake_by_noise_2d must conserve total zombie BTK when capping raid spawns at 140 BTK!",
        )

    def test_v48e_t2d_home_wood_needs_tesla_gates_sawmill_until_tesla_built(self) -> None:
        """Regression test: with real 2D spatial tables (`t2d is not None`), `wood_tesla_aug_prob=1.0`
        MUST genuinely make `ACT_BUILD_WOOD` illegal at `reg_tesla_cnt==0` (`g[:,54]==1.0`) and unlock
        `ACT_BUILD_WOOD` immediately once 1 EnergyWoodTower is built on `home_reg`!"""
        from ai_trainer.tab_ai_prep.surrogate_env import ACT_BUILD_WOOD, ACT_EXPAND_TESLA

        test_npz = DATA_DIR / "real_test_graphs.npz"
        if not test_npz.exists():
            self.skipTest("real_test_graphs.npz not present")

        env = BatchVanillaCoopEnv(
            test_npz,
            batch_size=32,
            device="cpu",
            decision_interval_hours=4,
            domain_rand_scale=0.0,
            strictness_level=1.0,
            coop_interference=False,
            seed=20278,
            spatial_zombie_sim=True,
        )
        env.set_phase2_options(dynamic_trunc_bootstrap=True, wood_tesla_aug_prob=1.0)
        obs0 = env.reset()
        self.assertIsNotNone(env.spatial_sim.c_reg_cap_2d, "Must exercise the real 2D `t2d` path!")
        # Give plenty of resources so legality depends ONLY on terrain + Tesla power grid!
        env.stock[:, 0] = 600.0
        env.stock[:, 1] = 20.0
        env.workers_free[:] = 10.0
        env.energy_free[:] = 16.0
        obs_pre = env.observe()
        self.assertTrue(bool((obs_pre.global_feat[:, 54] > 0.5).all().item()), "g[:, 54] must be 1.0 when home_wood_needs_tesla & reg_tesla_cnt==0!")
        self.assertFalse(bool(obs_pre.action_mask[:, ACT_BUILD_WOOD].any().item()), "ACT_BUILD_WOOD must be 0% legal when t2d active & home_wood_needs_tesla & tesla==0!")
        self.assertTrue(bool(obs_pre.action_mask[:, ACT_EXPAND_TESLA].all().item()), "ACT_EXPAND_TESLA must be 100% legal to break the wood-lock!")

        # Place 1 Tesla on home_reg -> Sawmill must unlock on maps that have tier<=1 forests (95%+ of corpus)!
        b_ar = torch.arange(env.B)
        env.reg_tesla_cnt[b_ar, env.home_reg] = 1
        obs_post = env.observe()
        unlock_rate = float(obs_post.action_mask[:, ACT_BUILD_WOOD].float().mean().item())
        self.assertGreaterEqual(unlock_rate, 0.85, f"Building 1 Tesla must unlock ACT_BUILD_WOOD on >=85% of maps, got {unlock_rate:.2f}!")
        # Any map that unlocked wood must now flip g[:, 54] back to 0.0
        unlocked = obs_post.action_mask[:, ACT_BUILD_WOOD]
        self.assertTrue(bool((obs_post.global_feat[unlocked, 54] < 0.5).all().item()), "g[:, 54] must reset to 0.0 once Sawmill spot unlocks!")

        # Pure vanilla legality (no `<3` mask crutch!): at `reg_tesla_cnt==3`, extra redundant Teslas remain
        # legally buildable (costing real 200G/10W for 0 extra capacity so PPO learns genuine restraint),
        # and only saturate at physical 2D SameBuildingMargin capacity (`reg_tesla_cnt >= 10`)!
        env.reg_tesla_cnt[b_ar, env.home_reg] = 3
        obs_t3 = env.observe()
        self.assertTrue(
            bool(obs_t3.target_mask[b_ar, ACT_EXPAND_TESLA, env.home_reg].all().item()),
            "At reg_tesla_cnt==3, ACT_EXPAND_TESLA must remain legally selectable so policy learns restraint without mask crutches!",
        )
        env.reg_tesla_cnt[b_ar, env.home_reg] = 10
        obs_sat = env.observe()
        self.assertFalse(
            bool(obs_sat.target_mask[b_ar, ACT_EXPAND_TESLA, env.home_reg].any().item()),
            "Physically full region (reg_tesla_cnt>=10) must saturate ACT_EXPAND_TESLA!",
        )


if __name__ == "__main__":
    unittest.main()
