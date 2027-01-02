"""Unit & parity tests for Plan B Native Exact-Terrain Joint Early-Game Sandbox & Policy."""

from __future__ import annotations

from pathlib import Path
import sys
import tempfile
import unittest
import numpy as np
import onnxruntime as ort
import torch

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from tab_ai_prep.map_schema import OBJ_NONE, OBJ_STONE, OBJ_TREE, TERRAIN_EARTH, TERRAIN_GRASS
from tab_ai_prep.native_early_policy import (
    NativeEarlyJointUNet,
    count_native_early_params,
    export_native_early_onnx,
)
from tab_ai_prep.native_early_sandbox import (
    NA_BALLISTA,
    NA_BARRACKS,
    NA_HUNTER,
    NA_QUARRY,
    NA_SAWMILL,
    NA_TECH_BALLISTA,
    NA_TENT,
    NA_TESLA,
    NA_TRAIN_RANGER,
    NA_UPG_COTTAGE,
    NA_WAIT,
    NA_WALL,
    NA_WORKSHOP,
    NATIVE_ECON_DIM,
    NATIVE_GRID_CHANNELS,
    NUM_NATIVE_ACTIONS,
    NUM_SPATIAL_ACTIONS,
    BatchNativeEarlySandbox,
)
from tab_ai_prep.placement_dataset import PATCH_SIZE


def _make_cc_patch_npz(path: Path, n: int = 4, add_east_carpet: bool = False) -> None:
    S = PATCH_SIZE
    terr = np.full((n, S, S), TERRAIN_EARTH, dtype=np.uint8)
    objs = np.full((n, S, S), OBJ_NONE, dtype=np.uint8)
    play = np.ones((n, S, S), dtype=np.uint8)
    zheat = np.zeros((n, S, S), dtype=np.float32)
    choke = np.zeros((n, S, S), dtype=np.float32)
    has_cc = np.ones(n, dtype=np.uint8)
    theme_id = np.ones(n, dtype=np.int64)  # BR theme (0.15 earth, 0.30 grass, 0.60 tree)
    # Place forest patch to the West, grass to the South, Stone vein to the North (all inside CC energy <11)
    objs[:, 21:26, 15:18] = OBJ_TREE
    terr[:, 28:32, 20:27] = TERRAIN_GRASS
    objs[:, 16:18, 22:25] = OBJ_STONE
    if add_east_carpet:
        # Dense VO19-style black-fog zombie carpet just outside Day-0 explored edge (r=16 -> x=39..45)
        zheat[:, 20:28, 37:45] = 0.90
    np.savez_compressed(
        path,
        terrain=terr,
        objects=objs,
        playable=play,
        zombie_heat=zheat,
        choke_band=choke,
        has_cc=has_cc,
        theme_id=theme_id,
    )


class TestNativeEarlyJoint(unittest.TestCase):
    def test_vanilla_economy_build_queue_and_margin_rules(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            npz = Path(td) / "cc.npz"
            _make_cc_patch_npz(npz, n=2)
            env = BatchNativeEarlySandbox(npz, batch_size=2, device="cpu", seed=11, augment_d4=False)
            g, e, am, sm = env.reset()

            # Exact D00H00 Vanilla Command Center ledger
            self.assertEqual(tuple(g.shape), (2, NATIVE_GRID_CHANNELS, PATCH_SIZE, PATCH_SIZE))
            self.assertEqual(tuple(e.shape), (2, NATIVE_ECON_DIM))
            self.assertEqual(tuple(am.shape), (2, NUM_NATIVE_ACTIONS))
            self.assertEqual(tuple(sm.shape), (2, NUM_SPATIAL_ACTIONS, PATCH_SIZE, PATCH_SIZE))
            self.assertAlmostEqual(float(env.gold[0].item()), 100.0, places=3)
            self.assertAlmostEqual(float(env.wood[0].item()), 20.0, places=3)
            self.assertAlmostEqual(float((env.gold_income_8h[0] - env.gold_upkeep_8h[0]).item()), 193.0, places=3)
            self.assertTrue(bool(am[0, NA_TENT].item()))
            self.assertTrue(bool(am[0, NA_HUNTER].item()))
            self.assertFalse(bool(am[0, NA_SAWMILL].item()), "Sawmill costs 300G, illegal at 100G!")

            # Place 2 adjacent Tents (exact BuildingMargin=0 allows 2x2 house blocks!)
            # First tent at (27, 22) (leaves 1-tile margin from 5x5 CC [21..25])
            self.assertTrue(bool(sm[0, NA_TENT, 27, 22].item()))
            self.assertFalse(bool(sm[0, NA_TENT, 26, 22].item()), "Tent cannot touch 5x5 CC (BuildingMargin=1)!")
            t1 = 27 * PATCH_SIZE + 22
            obs, _, _, _ = env.step(torch.tensor([NA_TENT, NA_WAIT]), torch.tensor([t1, 0]))
            self.assertAlmostEqual(float(env.gold[0].item()), 70.0, places=3)
            self.assertAlmostEqual(float(env.colonists[0].item()), 10.0, places=3, msg="Tent must NOT grant colonists before 5.71h build finishes!")
            # Adjacent 2x2 Tent at (27, 24) MUST be legal (BuildingMargin=0 between Houses!)
            self.assertTrue(bool(obs[3][0, NA_TENT, 27, 24].item()), "Two Tents MUST be allowed adjacent (2xN housing block)!")

            # Wait 3 more steps (total 8.0h): Tent completes (+4 pop, +8G/8h -> 201G/8h) & 1st 8h economy tick fires!
            for _ in range(3):
                obs, _, _, _ = env.step(torch.tensor([NA_WAIT, NA_WAIT]), torch.tensor([0, 0]))
            self.assertAlmostEqual(float(env.colonists[0].item()), 14.0, places=3)
            self.assertAlmostEqual(float(env.gold[0].item()), 70.0 + 201.0, places=2)

    def test_black_fog_outbreak_and_wave1_defense(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            npz = Path(td) / "vo_twin.npz"
            _make_cc_patch_npz(npz, n=2, add_east_carpet=True)
            env = BatchNativeEarlySandbox(npz, batch_size=2, device="cpu", seed=23, augment_d4=False)
            env.reset()
            # Grant energy & explored up to x=35 (leaving x=37..45 in black fog with 0.90 dense carpet!)
            env.energy[:, 20:28, 30:36] = True
            env._refresh_masks_and_yields()
            # Arena 0 drops HunterCottage at (24, 34) facing black-fog carpet -> outbreak kills unarmed CC!
            # Arena 1 waits safely -> survives!
            bad_tile = 24 * PATCH_SIZE + 34
            _, rew, dones, _ = env.step(torch.tensor([NA_HUNTER, NA_WAIT]), torch.tensor([bad_tile, 0]))
            self.assertTrue(bool(dones[0].item()), "Unwalled Hunter against dense black-fog carpet must wipe unarmed CC!")
            self.assertLess(float(rew[0].item()), -5.0)
            self.assertFalse(bool(dones[1].item()))

            # Wave 1 test: Arena 0 undefended (4R+1S) dies at Wave 1; Arena 1 with 20 Rangers + Ballista holds!
            env2 = BatchNativeEarlySandbox(npz, batch_size=2, device="cpu", seed=29, augment_d4=False)
            env2.reset()
            env2.hour[:] = 262.0
            env2.wave1_hour[:] = 264.0
            env2.wave1_dir[:] = 0
            env2.rangers[1] = 22.0
            env2.tower_cov[1, :24, :] = 1.0
            _, rew2, dones2, info2 = env2.step(torch.tensor([NA_WAIT, NA_WAIT]), torch.tensor([0, 0]))
            self.assertTrue(bool(dones2[0].item()), "Undefended starting 4R+1S must fail 900% Wave 1!")
            self.assertFalse(bool(dones2[1].item()), "22 Rangers + Ballista must crush Wave 1!")
            self.assertEqual(float(info2["wave1_survived"][1].item()), 1.0)
            self.assertGreater(float(rew2[1].item()), 7.0)

    def test_joint_policy_gradients_onnx_and_mini_ppo(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            npz = Path(td) / "cc.npz"
            _make_cc_patch_npz(npz, n=4)
            env = BatchNativeEarlySandbox(npz, batch_size=4, device="cpu", seed=37, augment_d4=True)
            g, e, am, sm = env.reset()

            net = NativeEarlyJointUNet()
            self.assertGreater(count_native_early_params(net), 200_000)
            act, tile, jlp, val = net.sample_action(g, e, am, sm)
            self.assertEqual(tuple(act.shape), (4,))
            self.assertEqual(tuple(tile.shape), (4,))
            self.assertTrue(bool(torch.isfinite(jlp).all().item()))
            self.assertTrue(bool(torch.isfinite(val).all().item()))

            # Backprop through BOTH action_head & spatial_head via evaluate_actions
            new_lp, a_ent, t_ent, new_v = net.evaluate_actions(g, e, am, sm, act, tile)
            loss = (-new_lp.mean() + 0.5 * (new_v ** 2).mean() - 0.01 * (a_ent.mean() + t_ent.mean()))
            loss.backward()
            grad_norm = sum(float(p.grad.abs().sum().item()) for p in net.parameters() if p.grad is not None)
            self.assertGreater(grad_norm, 0.0)

            # ONNX export & parity check
            net.eval()
            onnx_p = Path(td) / "native_early.onnx"
            export_native_early_onnx(net, onnx_p)
            sess = ort.InferenceSession(str(onnx_p), providers=["CPUExecutionProvider"])
            with torch.no_grad():
                pa, pt, pv = net(g[:2], e[:2], am[:2], sm[:2])
            oa, ot, ov = sess.run(
                None,
                {
                    "grid": g[:2].numpy(),
                    "econ": e[:2].numpy(),
                    "action_mask": am[:2].numpy(),
                    "spatial_masks": sm[:2].numpy(),
                },
            )
            self.assertLess(float(np.max(np.abs(pa.numpy() - oa))), 1e-3)
            self.assertLess(float(np.max(np.abs(pt.numpy() - ot))), 1e-3)
            self.assertLess(float(np.max(np.abs(pv.numpy() - ov))), 1e-4)

            # Run 12 real sandbox steps with greedy_action -> zero NaN / crash
            obs = (g, e, am, sm)
            for _ in range(12):
                ga, gt = net.greedy_action(*obs)
                obs, r, _, _ = env.step(ga, gt)
                self.assertTrue(bool(torch.isfinite(r).all().item()))

    def test_live_native_early_controller_bridge_and_parity(self) -> None:
        from tab_ai_prep.live_native_early_controller import NativeEarlyLiveController
        from tab_ai_prep.map_schema import TabMapSnapshot

        gn = 96
        terr = np.full((gn, gn), TERRAIN_EARTH, dtype=np.uint8)
        objs = np.full((gn, gn), OBJ_NONE, dtype=np.uint8)
        play = np.ones((gn, gn), dtype=np.uint8)
        objs[45:51, 39:42] = OBJ_TREE
        terr[52:56, 44:52] = TERRAIN_GRASS
        objs[40:42, 46:49] = OBJ_STONE
        snap = TabMapSnapshot(
            grid_n=gn,
            survival_ncells=gn,
            theme_id=1,
            player_count=1,
            game_mode=0,
            spawn_mode=0,
            balance_preset=0,
            seed=123,
            factor_pop=1.6,
            factor_duration=0.8,
            survival_days_to_win=80,
            terrain=terr,
            objects=objs,
            playable=play,
            command_centers=np.array([[48, 48, 0]], dtype=np.int32),
            oil_sources=np.zeros((0, 2), dtype=np.int32),
            doom_buildings=np.zeros((0, 4), dtype=np.int32),
            bosses=np.zeros((0, 3), dtype=np.int32),
            zombies=np.array([[70, 48, 0], [72, 49, 1]], dtype=np.int32),
        )
        with tempfile.TemporaryDirectory() as td:
            net = NativeEarlyJointUNet().eval()
            onnx_p = Path(td) / "native_early_live.onnx"
            export_native_early_onnx(net, onnx_p)
            ctrl = NativeEarlyLiveController(onnx_p, snap, cc_xy=(48.5, 48.5), wave1_hour=264.0, handoff_day=16.0)
            self.assertFalse(ctrl.should_handoff(5.0))
            self.assertTrue(ctrl.should_handoff(16.0))

            obs = {
                "colonyDay": 0,
                "colonyHour": 0,
                "economy": {"gold": 350, "wood": 20, "stone": 0, "iron": 0, "goldProd": 193, "woodProd": 0, "stoneProd": 0, "colonists": 10, "workersFree": 5, "foodFree": 19, "energyFree": 30},
                "buildCmdsReady": {
                    "ZX.Entities.TentHouse": True,
                    "ZX.Entities.HunterCottage": True,
                    "ZX.Entities.Sawmill": True,
                },
                "techCmds": [],
                "executedTechs": [],
                "upgradeableHouses": [{"id": "101", "type": "TentHouse", "x": 45.0, "y": 48.0}],
                "visibleEnemies": [[0, 56.0, 48.0, 1, 1.0, "999", "0"]],
            }
            parsed = {
                "buildings": {"CommandCenter": [{"x": 48.5, "y": 48.5, "enabled": True}]},
                "units": {"Ranger": [{"x": 52.0, "y": 48.0}]},
            }
            grid, econ, am, sm = ctrl.build_inputs(obs, parsed, probe=None)
            self.assertTrue(bool(am[0, NA_TENT]))
            self.assertTrue(bool(am[0, NA_SAWMILL]))
            self.assertTrue(bool(am[0, NA_UPG_COTTAGE]))
            self.assertGreater(float(grid[0, 15, 24, 32]), 0.4)
            res = ctrl.decide(obs, parsed, probe=None, top_k=6)
            self.assertIn(res["action_id"], range(NUM_NATIVE_ACTIONS))
            self.assertTrue(np.isfinite(res["value"]))

    def test_v4_static_flow_funnel_d4_equivariance_and_warm_expand(self) -> None:
        from tab_ai_prep.live_native_early_controller import NativeEarlyLiveController
        from tab_ai_prep.map_schema import OBJ_MOUNTAIN, TabMapSnapshot
        from tab_ai_prep.native_early_flow import (
            D4_DIR_PERM,
            D4_SEC_PERM,
            compute_static_flow_and_outer_prior,
        )
        from tab_ai_prep.native_early_sandbox import NATIVE_V4_ECON_DIM, NATIVE_V4_GRID_CHANNELS

        # Build an asymmetric 96x96 map: mountain blocks direct East (x=60, y=35..75) so East edge wraps North!
        gn = 96
        terr = np.full((gn, gn), TERRAIN_EARTH, dtype=np.uint8)
        objs = np.full((gn, gn), OBJ_NONE, dtype=np.uint8)
        play = np.ones((gn, gn), dtype=np.uint8)
        objs[34:80, 62:66] = OBJ_MOUNTAIN  # blocks straight East from CC (48, 48)
        snap = TabMapSnapshot(
            grid_n=gn,
            survival_ncells=gn,
            theme_id=1,
            player_count=1,
            game_mode=0,
            spawn_mode=0,
            balance_preset=0,
            seed=7,
            factor_pop=1.6,
            factor_duration=0.8,
            survival_days_to_win=80,
            terrain=terr,
            objects=objs,
            playable=play,
            command_centers=np.array([[48, 48, 0]], dtype=np.int32),
            oil_sources=np.zeros((0, 2), dtype=np.int32),
            doom_buildings=np.array([[20, 48, 2, 12]], dtype=np.int32),
            bosses=np.array([[48, 20, 1]], dtype=np.int32),
            zombies=np.array([[75, 48, 1], [76, 49, 2]], dtype=np.int32),
        )
        ff, op = compute_static_flow_and_outer_prior(snap, 48, 48)
        self.assertEqual(ff.shape, (4, 48, 48))
        self.assertEqual(op.shape, (32,))
        # Boss is strictly North (sector 6 = -y); Doom is strictly West (sector 4 = -x)
        self.assertGreater(float(op[6]), 0.3)
        self.assertAlmostEqual(float(op[2]), 0.0, places=5)
        self.assertGreater(float(op[8 + 4]), 0.1)
        # Verify East funnel wraps North around the mountain (strong heat in upper-right, ~0 behind mountain)
        self.assertGreater(float(ff[3, 4:14, 30:44].max()), 0.5)
        self.assertLess(float(ff[3, 24, 38:42].mean()), 0.1)

        # Verify D4 permutation table matches exact spatial rot90 / flip!
        # Take unit impulse at North (y=2, x=24) in channel 0 (N) -> under k=1 CCW rot90 it lands at West (y=24, x=2)
        # and should appear in new channel 2 (W), i.e. D4_DIR_PERM[1, 2] == 0!
        self.assertEqual(int(D4_DIR_PERM[1, 2]), 0)   # rot90 CCW: new_W = old_N
        self.assertEqual(int(D4_DIR_PERM[1, 0]), 3)   # rot90 CCW: new_N = old_E
        self.assertEqual(int(D4_DIR_PERM[4, 2]), 3)   # hflip: new_W = old_E
        self.assertEqual(int(D4_SEC_PERM[1, 4]), 6)   # rot90 CCW: new_sec W(4) = old_sec N(6)
        self.assertEqual(int(D4_SEC_PERM[4, 0]), 4)   # hflip: new_sec E(0) = old_sec W(4)

        # Warm-expand v3 (24ch/32d) -> v4 (28ch/64d) + ONNX auto-detection in NativeEarlyLiveController
        v3_net = NativeEarlyJointUNet().eval()
        v4_net = NativeEarlyJointUNet(in_channels=NATIVE_V4_GRID_CHANNELS, econ_dim=NATIVE_V4_ECON_DIM).eval()
        ex_n, exp_n = v4_net.warm_start_expand(v3_net.state_dict())
        self.assertGreater(ex_n, 40)
        self.assertEqual(exp_n, 3)  # stem.conv1, econ_mlp.0, spatial_head.0

        with tempfile.TemporaryDirectory() as td:
            onnx_v4 = Path(td) / "native_early_v4.onnx"
            export_native_early_onnx(v4_net, onnx_v4)
            ctrl = NativeEarlyLiveController(onnx_v4, snap, cc_xy=(48.5, 48.5))
            self.assertTrue(ctrl.use_flow_prior)
            self.assertEqual(ctrl.in_channels, 28)
            self.assertEqual(ctrl.econ_dim, 64)
            obs = {
                "colonyDay": 0,
                "colonyHour": 0,
                "economy": {"gold": 350, "wood": 20, "stone": 0, "iron": 0, "goldProd": 193, "woodProd": 0, "stoneProd": 0, "colonists": 10, "workersFree": 5, "foodFree": 19, "energyFree": 30},
                "buildCmdsReady": {"ZX.Entities.TentHouse": True},
                "techCmds": [],
                "executedTechs": [],
                "upgradeableHouses": [],
                "visibleEnemies": [],
            }
            parsed = {"buildings": {"CommandCenter": [{"x": 48.5, "y": 48.5, "enabled": True}]}, "units": {}}
            g_v4, e_v4, _, _ = ctrl.build_inputs(obs, parsed)
            self.assertEqual(tuple(g_v4.shape), (1, 28, 48, 48))
            self.assertEqual(tuple(e_v4.shape), (1, 64))
            res = ctrl.decide(obs, parsed)
            self.assertIn(res["action_id"], range(NUM_NATIVE_ACTIONS))
            self.assertTrue(np.isfinite(res["value"]))
            if res["is_spatial"]:
                self.assertGreater(len(res["candidates"]), 0)
                wx, wy, ly, lx = res["candidates"][0]
                self.assertTrue(0 <= ly < PATCH_SIZE and 0 <= lx < PATCH_SIZE)
                self.assertTrue(0.0 <= wx < gn and 0.0 <= wy < gn)
            self.assertEqual(ctrl.summary()["calls"], 1)

    def test_v5_combined_arms_physics_and_cross_flank_raid(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            npz = Path(td) / "v5.npz"
            _make_cc_patch_npz(npz, n=3)
            env = BatchNativeEarlySandbox(npz, batch_size=3, device="cpu", seed=41, augment_d4=False, difficulty_range=(0.90, 0.90))
            env.reset()
            # Exact 1 Ballista (bal_centers + tower_cov) must count as 1.0 (~10.5), NOT 2.8x (34.0)!
            # Arena 0: 4R+1S + 12 walls (0 Ballista) -> 7.1 * 1.45 = 10.3 < 27.6 (MUST FAIL!)
            # Arena 1: 4R+1S + 1 Ballista + 0 walls -> 7.1 + 10.5 = 17.6 < 27.6 (MUST FAIL single-Ballista solo!)
            # Arena 2: 22R+1S + 4 walls -> (25.3 + 2.5) * 1.08 = 30.0 >= 27.6 (MUST HOLD Wave 1 AND Day 14.5 Cross-Flank Raid!)
            env.hour[:] = 262.0
            env.wave1_hour[:] = 264.0
            env.wave1_dir[:] = 0
            env.raid2_hour[:] = 268.0
            env.raid2_dir[:] = 2  # Strictly West != North!
            env.b_wall_done[0, 12, 18:30] = True
            env.bal_centers[1, 14, 24] = True
            env.rangers[2] = 22.0
            env.b_wall_done[2, 12, 22:26] = True
            env.b_wall_done[2, 22:26, 12] = True
            _, _, dones1, info1 = env.step(torch.tensor([NA_WAIT, NA_WAIT, NA_WAIT]), torch.tensor([0, 0, 0]))
            self.assertTrue(bool(dones1[0].item()), "Wall-only 4R+1S must NOT cheese 800% Wave 1!")
            self.assertTrue(bool(dones1[1].item()), "1 lone Ballista + 4R+1S + 0 walls must NOT solo 800% Wave 1!")
            self.assertFalse(bool(dones1[2].item()), "20R+1S + choke walls must crush 800% Wave 1!")
            self.assertEqual(float(info1["wave1_survived"][2].item()), 1.0)
            # Advance 2 more steps to Day 14.5 Cross-Flank Raid (West != North): mobile 20R+1S rotates & holds!
            env.step(torch.tensor([NA_WAIT, NA_WAIT, NA_WAIT]), torch.tensor([0, 0, 0]))
            _, rew2, dones2, info2 = env.step(torch.tensor([NA_WAIT, NA_WAIT, NA_WAIT]), torch.tensor([0, 0, 0]))
            self.assertFalse(bool(dones2[2].item()))
            self.assertEqual(float(info2["raid2_survived"][2].item()), 1.0)
            self.assertGreater(float(rew2[2].item()), 3.5)

            # Non-lethal bitten scaffolding must still deduct exact vanilla upfront Gold/Wood (no free carpet clicking!)
            npz_c = Path(td) / "v5_carpet.npz"
            _make_cc_patch_npz(npz_c, n=1, add_east_carpet=True)
            env_c = BatchNativeEarlySandbox(npz_c, batch_size=1, device="cpu", seed=43, augment_d4=False)
            env_c.reset()
            env_c.gold[0] = 500.0
            env_c.wood[0] = 30.0
            env_c.rangers[0] = 80.0  # Strong enough that CC survives outbreak (`overwhelmed=False`), but scaffolding is eaten!
            env_c.energy[0, 20:28, 30:40] = True
            env_c.explored_radius[0] = 26.0
            env_c._refresh_masks_and_yields()
            _, _, dones_c, _ = env_c.step(torch.tensor([NA_TESLA]), torch.tensor([24 * PATCH_SIZE + 37]))
            self.assertFalse(bool(dones_c[0].item()))
            self.assertEqual(float(env_c.outbreak_count[0].item()), 1.0)
            self.assertAlmostEqual(float(env_c.gold[0].item()), 300.0, places=3, msg="Bitten Tesla must lose exact upfront 200G!")
            self.assertAlmostEqual(float(env_c.wood[0].item()), 20.0, places=3, msg="Bitten Tesla must lose exact upfront 10W!")
            self.assertFalse(bool(env_c.q_active[0].any().item()), "Bitten Tesla must NOT enter build queue!")


if __name__ == "__main__":
    unittest.main()
