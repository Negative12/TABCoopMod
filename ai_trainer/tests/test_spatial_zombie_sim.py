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
        # First 8 arenas: 20 short-range Soldiers; Last 8 arenas: 20 long-range Snipers
        env.army[:8, 1] = 20.0
        env.army[8:, 2] = 20.0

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

        # Verify target-activity gating: 40 Snipers mopping 3 leftover Walkers generate far less than 380 raw noise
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
        self.assertLess(float(env.reg_noise[b_ar, clr_r].max().item()), 120.0)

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

        # 1. Market unlocks at WoodWorkshop (ft=1) + 200 pop and retroactively refunds food on 50 built Tents!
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
        self.assertTrue(bool(env.market_built.all().item()), "Market must unlock at ft=1 & col>=200 before Foundry!")
        self.assertGreater(float(env.food_free[0].item()), 40.0, "Market completion must retroactively refund food on built Tents!")

        # 2. Bank unlocks at StoneWorkshop (ft=2) + WareHouse + 400 pop BEFORE Foundry and boosts net gold!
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
        self.assertTrue(bool(env.bank_built.all().item()), "Bank must unlock at ft=2 & col>=400 before Foundry!")
        self.assertEqual(int(env.facility_tier[0].item()), 2, "Bank must NOT require Foundry (ft=3)!")
        self.assertGreater(float(env._net_gold_8h()[0].item()), g_pre + 80.0, "Bank must boost housing gold income!")

        # 3. Gold vein quarry via ACT_BUILD_STONE when Stone is saturated / Gold vein open
        env.reg_static[b_ar, hr, 4] = 0.0
        env.reg_static[b_ar, hr, 6] = 2.0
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
        sim.crate_collected[:, 3] = False
        out_r = sim.crate_reg[:, 3]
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

        # Put Iron + Oil deposits in adjacent uncontrolled region `wr` with power & exploration
        env.reg_explored[b_ar, wr] = 1.0
        env.reg_power_cov[b_ar, wr] = 1.0
        env.reg_dist_self[b_ar, wr] = 40.0
        env.reg_static[b_ar, wr, 5] = 2.0  # Iron
        env.reg_static[b_ar, wr, 7] = 2.0  # Oil
        env.reg_mutants[b_ar, wr] = 0.0
        env.reg_giants[b_ar, wr] = 0.0
        env.facility_tier[:] = 3
        env.stock[:, 0] = 3000.0
        env.stock[:, 1] = 100.0
        env.stock[:, 2] = 100.0
        env.stock[:, 3] = 100.0
        env.workers_free[:] = 40.0
        env.energy_free[:] = 100.0

        # 1. With 60 zombies (>45 tightened foothold cap), BOTH Iron and Oil in uncontrolled `wr` must be BLOCKED!
        env.reg_zombies[b_ar, wr] = torch.tensor([60.0, 0.0, 0.0, 0.0, 0.0, 0.0])
        obs_wild = env.observe()
        self.assertFalse(bool(obs_wild.target_mask[b_ar, ACT_BUILD_IRON, wr].any().item()), "Wild region with 60 zombies must block foothold Iron mining!")
        self.assertFalse(bool(obs_wild.target_mask[b_ar, ACT_BUILD_OIL, wr].any().item()), "Uncontrolled region must ALWAYS block Oil Platform!")

        # 2. Even with 20 zombies (<45 foothold cap), Oil Platform is STILL strictly blocked until `reg_controlled=True`!
        env.reg_zombies[b_ar, wr] = torch.tensor([20.0, 0.0, 0.0, 0.0, 0.0, 0.0])
        obs_light = env.observe()
        self.assertTrue(bool(obs_light.target_mask[b_ar, ACT_BUILD_IRON, wr].all().item()), "Lightly guarded fringe (<45 zombies) may still allow foothold Iron!")
        self.assertFalse(bool(obs_light.target_mask[b_ar, ACT_BUILD_OIL, wr].any().item()), "Oil Platform must NEVER be allowed on uncontrolled foothold!")

        # 3. Partial clearing kills wild zombies & persists after garrison recall, raising continuous S2+ score!
        env.reg_zombies[b_ar, wr] = torch.tensor([160.0, 0.0, 0.0, 0.0, 0.0, 0.0])
        env.army[:, 0] = 20.0
        env.squad_loc_reg.copy_(wr)
        env.squad_transit_h.zero_()
        sc_before = float(env._compute_stage1_econ_score()[0].item())
        z_before = float(env.reg_zombies[0, wr[0], 0].item())
        env.step(torch.full((env.B,), ACT_CLEAR_REGION, dtype=torch.long), wr)
        z_after = float(env.reg_zombies[0, wr[0], 0].item())
        sc_after = float(env._compute_stage1_econ_score()[0].item())
        self.assertLess(z_after, z_before - 10.0, "ACT_CLEAR_REGION must reduce wild zombies in target region!")
        self.assertGreater(sc_after, sc_before, "Partial wild zombie clearing must give continuous progress credit!")

        # Recall squad to garrison choke -> reduced zombie progress in `wr` must persist!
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
        self.assertLess(noise_silent_ds, 5.5, "Silent Rangers covering all open DS 1.30x flanks must stay quiet!")
        self.assertGreater(noise_loud_ds, noise_loud_calm + 2.5, "Loud Soldiers on DS 1.30x open flanks must generate sharp local gunshot spike!")
        self.assertGreater(noise_loud_ds, noise_silent_ds + 4.0)

    def test_v14i_close_doom_early_trickle_and_over_power_penalty(self) -> None:
        """Close-in large Doom Villages (d<=46, pool>=25) emit Day 8-29 Harpy-free trickles, and redundant MillWood spam (>45+0.06*col) is penalized in econ_focus."""
        from ai_trainer.tab_ai_prep.surrogate_env import ACT_BUILD_POWER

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
        env.hour[:] = 188  # Stepping +4h lands on exact Day 8 (hour=192, 192 % 72 != 0 -> wait: 216 % 72 == 0 = Day 9!)
        env.hour[:] = 212  # Stepping +4h lands on hour=216 (Day 9, 216 % 72 == 0!)
        env.step(torch.full((2,), ACT_WAIT_SAVE_GOLD, dtype=torch.long), env.home_reg)
        raids0 = int((env.spatial_sim.p_state[0, K_WILD:] == PSTATE_ALERT_MARCH).sum().item())
        raids1 = int((env.spatial_sim.p_state[1, K_WILD:] == PSTATE_ALERT_MARCH).sum().item())
        harpies0 = float(env.spatial_sim.p_counts[0, K_WILD:, 5].sum().item())
        self.assertGreater(raids0, 0, "Close-in Doom Village (d=38) should emit Day 9 scouting trickle!")
        self.assertEqual(raids1, 0, "Distant Doom Village (d=80) must stay silent before Day 30!")
        self.assertEqual(harpies0, 0.0, "Early close-Doom trickle must have 0% Harpies!")

        # Redundant MillWood penalty check in econ_focus_stage=2:
        env.reset()
        env.next_wave_hour[:] = 9999
        env.spatial_sim.p_state[:] = PSTATE_DEAD
        env.reg_doom_pool[:] = 0.0
        env.colonists[:] = 100.0
        env.energy_mul[:] = 1.0
        env.stock[:, 0] = 1000.0
        env.stock[:, 1] = 100.0
        env.workers_free[:] = 20.0
        env.energy_free[0] = 10.0  # Needed power -> 0 penalty
        env.energy_free[1] = 85.0  # Redundant MillWood (> 45 + 6 = 51E) -> -0.035 penalty
        _, rew, _, _ = env.step(torch.full((2,), ACT_BUILD_POWER, dtype=torch.long), env.home_reg)
        self.assertLess(float(rew[1].item()), float(rew[0].item()) - 0.02, "Redundant MillWood spam at E=85 must score lower than needed MillWood at E=10!")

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
        # Env 1: already clearing a region -> MUST be False (no ping-pong!)
        adj1 = int((env.reg_adj[1, env.home_reg[1]] & (~env.reg_controlled[1])).float().argmax().item())
        env.active_clear_reg[1] = adj1
        # Env 2: wave arriving in 16h (<= 24h) -> MUST be False
        env.next_wave_hour[2] = env.hour[2] + 16
        # Env 3: active wave currently attacking (> 5 BTK) -> MUST be False
        env.spatial_sim.active_wave_remaining_btk[3] = 40.0

        am, _ = env._compute_masks()
        self.assertTrue(bool(am[0, ACT_CLEAR_REGION].item()), "Idle & safe env should allow ACT_CLEAR_REGION")
        self.assertFalse(bool(am[1, ACT_CLEAR_REGION].item()), "Already-clearing env must block ping-pong ACT_CLEAR_REGION")
        self.assertFalse(bool(am[2, ACT_CLEAR_REGION].item()), "Imminent wave (<=24h) must block ACT_CLEAR_REGION")
        self.assertFalse(bool(am[3, ACT_CLEAR_REGION].item()), "Active wave combat must block ACT_CLEAR_REGION")


if __name__ == "__main__":
    unittest.main()
