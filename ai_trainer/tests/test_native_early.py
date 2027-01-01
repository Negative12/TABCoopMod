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


if __name__ == "__main__":
    unittest.main()
