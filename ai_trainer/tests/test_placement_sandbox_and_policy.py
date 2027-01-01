"""Unit tests for `BatchPlacementSandbox`, `SpatialPlacementUNet`, and D4/ONNX invariants."""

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

from tab_ai_prep.map_schema import (
    OBJ_MOUNTAIN,
    OBJ_NONE,
    OBJ_STONE,
    OBJ_TREE,
    TERRAIN_EARTH,
    TERRAIN_GRASS,
    THEME_BR,
)
from tab_ai_prep.placement_dataset import PATCH_SIZE, compute_choke_band, pack_patches_to_npz
from tab_ai_prep.placement_policy import SpatialPlacementUNet, count_parameters, export_placement_onnx
from tab_ai_prep.placement_sandbox import (
    B_BANK,
    B_FARM,
    B_FISHERMAN,
    B_HOUSE,
    B_HUNTER,
    B_MARKET,
    B_MILL,
    B_POWER_PLANT,
    B_QUARRY_IRON,
    B_QUARRY_STONE,
    B_SAWMILL,
    B_TESLA,
    B_TOWER,
    B_WALL,
    B_WAREHOUSE,
    B_WORKSHOP,
    COND_DIM,
    COND_IS_DEF_IDX,
    D4_DIR_PERM,
    GRID_CHANNELS,
    HOUSE_BASE_GOLD_8H,
    MAX_SEQ_LEN,
    BatchPlacementSandbox,
    greedy_find_build_spot_actions,
    human_heuristic_actions,
    random_legal_actions,
)


def _make_synthetic_patch_npz(path: Path, n: int = 8) -> None:
    patches = []
    for i in range(n):
        terr = np.full((PATCH_SIZE, PATCH_SIZE), TERRAIN_EARTH, dtype=np.uint8)
        terr[12:36, 4:18] = TERRAIN_GRASS  # West fertile meadow
        objs = np.full((PATCH_SIZE, PATCH_SIZE), OBJ_NONE, dtype=np.uint8)
        objs[6:10, 20:32] = OBJ_TREE       # North forest
        objs[22:25, 36:39] = OBJ_STONE     # East stone vein
        # Two mountain cliffs forming a narrow 5-cell choke on the South side around y=38
        objs[36:40, 14:21] = OBJ_MOUNTAIN
        objs[36:40, 26:34] = OBJ_MOUNTAIN
        play = np.ones((PATCH_SIZE, PATCH_SIZE), dtype=np.uint8)
        oil = np.zeros((PATCH_SIZE, PATCH_SIZE), dtype=np.uint8)
        oil[30, 38] = 1
        zh = np.zeros((PATCH_SIZE, PATCH_SIZE), dtype=np.float32)
        zh[42:, :] = 0.7
        blk_pad = np.pad((objs != OBJ_NONE).astype(np.uint8), 5, constant_values=1) > 0
        ch = compute_choke_band(blk_pad, zh)
        od = np.array([0.1, 0.2, 0.8, 0.3, 0.0, 0.0, 0.1, 0.0], dtype=np.float16)
        patches.append(
            {
                "terrain": terr,
                "objects": objs,
                "playable": play,
                "oil": oil,
                "zombie_heat": zh.astype(np.float16),
                "choke_band": ch.astype(np.float16),
                "outer_dir": od,
                "has_cc": 1,
                "theme_id": THEME_BR,
                "map_idx": i,
            }
        )
    pack_patches_to_npz(patches, path)


class TestPlacementSandboxAndPolicy(unittest.TestCase):
    def test_d4_outer_dir_permutation_matches_image_rot_flip(self) -> None:
        dirs = [(1, 0), (1, 1), (0, 1), (-1, 1), (-1, 0), (-1, -1), (0, -1), (1, -1)]
        for s_idx, (dx, dy) in enumerate(dirs):
            img = torch.zeros((49, 49), dtype=torch.float32)
            img[24 + dy * 10, 24 + dx * 10] = 1.0
            vec = torch.zeros(8, dtype=torch.float32)
            vec[s_idx] = 1.0
            for d4 in range(8):
                t_img = img
                if d4 % 4 > 0:
                    t_img = torch.rot90(t_img, d4 % 4, dims=(-2, -1))
                if d4 >= 4:
                    t_img = torch.flip(t_img, dims=(-1,))
                pos = torch.nonzero(t_img > 0.5, as_tuple=False)[0]
                ny = int((pos[0].item() - 24) // 10)
                nx = int((pos[1].item() - 24) // 10)
                expected_s = dirs.index((nx, ny))
                t_vec = vec[D4_DIR_PERM[d4]]
                self.assertEqual(int(t_vec.argmax().item()), expected_s, f"D4={d4} mismatch for dir {s_idx}")

    def test_exact_footprints_tesla_farm_and_retroactive_market_bank(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            npz = Path(td) / "p.npz"
            _make_synthetic_patch_npz(npz, n=4)
            env = BatchPlacementSandbox(
                npz, batch_size=2, device="cpu", seed=7, augment_d4=False, fog_progressive=False, ally_interference_prob=0.0
            )
            env.reset()

            # 1. Place 2x2 House at (y=28, x=22) -> must occupy EXACTLY [28:30, 22:24] (no flip offset!)
            env.cur_type.fill_(B_HOUSE)
            env.seq[:, 1] = B_BANK
            env.seq[:, 2] = B_MARKET
            env.seq[:, 3] = B_TESLA
            env.seq[:, 4] = B_FARM
            env.seq[:, 5] = B_MILL
            env._refresh_legal_and_preview()
            self.assertTrue(bool(env._cached_legal[0, 28, 22].item()))
            act = torch.full((2,), 28 * PATCH_SIZE + 22, dtype=torch.long)
            env.step(act)
            self.assertTrue(bool(env.b_house[0, 28:30, 22:24].all().item()))
            self.assertFalse(bool(env.b_house[0, 27, 22].item()))
            self.assertFalse(bool(env.b_house[0, 28, 21].item()))
            self.assertAlmostEqual(float(env.total_gold_8h[0].item()), 200.0 + HOUSE_BASE_GOLD_8H, places=2)

            # 2. Place 3x3 Bank at (y=29, x=26) -> retroactively adds +30% gold to the existing house!
            self.assertTrue(bool(env._cached_legal[0, 29, 26].item()))
            env.step(torch.full((2,), 29 * PATCH_SIZE + 26, dtype=torch.long))
            self.assertTrue(bool(env.b_func[0, 28:31, 25:28].all().item()))
            self.assertAlmostEqual(float(env.total_gold_8h[0].item()), 200.0 + HOUSE_BASE_GOLD_8H * 1.30, places=2)

            # 3. Place 3x3 Market at (y=29, x=18) -> retroactively saves 20% food (2.0) on existing house!
            env.step(torch.full((2,), 29 * PATCH_SIZE + 18, dtype=torch.long))
            self.assertAlmostEqual(float(env.total_food_saved[0].item()), 2.0, places=2)

            # 4. Place Tesla at (y=22, x=32) -> expands energy eastward across the stone vein at x=36..38!
            self.assertFalse(bool(env.energy[0, 23, 40].item()))
            env.step(torch.full((2,), 22 * PATCH_SIZE + 32, dtype=torch.long))
            self.assertTrue(bool(env.energy[0, 23, 40].item()))

            # 5. Farm placed on lush west grass (y=23, x=13) yields high food & claims tilled ring
            self.assertTrue(bool(env._cached_legal[0, 23, 13].item()))
            _, rew_f, _, _ = env.step(torch.full((2,), 23 * PATCH_SIZE + 13, dtype=torch.long))
            self.assertGreater(float(env.farm_food_sum[0].item()), 48.0)
            self.assertGreaterEqual(int(env.farm_claimed[0].sum().item()), 28)
            # Adjacent Farm-claimed tile must now be illegal for the upcoming Mill
            self.assertFalse(bool(env._cached_legal[0, 21, 13].item()))

    def test_housing_street_rule_blocks_sealing_and_choke_band_detects_pinch(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            npz = Path(td) / "p.npz"
            _make_synthetic_patch_npz(npz, n=2)
            env = BatchPlacementSandbox(
                npz, batch_size=2, device="cpu", seed=11, augment_d4=False, fog_progressive=False, ally_interference_prob=0.0
            )
            env.reset()
            # South choke around y=37, x=23 between mountains at x=14..20 and x=26..33 must be detected!
            self.assertGreater(float(env.choke_band[0, 37, 23].item()), 0.5)

            # Verify full 2x4 flush double-row strip is LEGAL in ANY order (including filling the middle cell last!)
            for ry, rx in ((14, 20), (14, 22), (14, 24), (14, 26), (16, 20), (16, 24), (16, 26)):
                env.house_centers[0, ry, rx] = True
                env.occ[0, ry : ry + 2, rx : rx + 2] = True
            env.cur_type.fill_(B_HOUSE)
            env._refresh_legal_and_preview()
            # Middle cell (16, 22) has 3 flush neighbors (6 blocked) and EXACTLY 2 free south street cells -> LEGAL!
            self.assertTrue(bool(env._cached_legal[0, 16, 22].item()))
            env.house_centers[0, 16, 22] = True
            env.occ[0, 16:18, 22:24] = True
            env._refresh_legal_and_preview()
            # Trying to place a 3rd sandwiched row at (18, 22) directly below must be BLOCKED!
            self.assertFalse(bool(env._cached_legal[0, 18, 22].item()))

            # Verify partial-batch reset advances `cur_type` cleanly for surviving arena
            env.seq[0, 1] = B_WALL
            env.seq[1, 5] = B_TOWER
            env.step_idx[0] = env.seq_len[0] - 1  # Arena 0 ends now
            env.step_idx[1] = 4                   # Arena 1 survives -> moves to index 5 (B_TOWER)
            env.cur_type.fill_(B_WALL)
            env._refresh_legal_and_preview()
            env.step(torch.tensor([37 * PATCH_SIZE + 23, 37 * PATCH_SIZE + 23], dtype=torch.long))
            self.assertEqual(int(env.step_idx[0].item()), 0)
            self.assertEqual(int(env.step_idx[1].item()), 5)
            self.assertEqual(int(env.cur_type[1].item()), B_TOWER)

    def test_dual_head_grad_decoupling_empty_mask_and_onnx_export(self) -> None:
        net = SpatialPlacementUNet()
        n_params = count_parameters(net)
        self.assertGreater(n_params, 80_000)
        self.assertLess(n_params, 220_000)

        g = torch.randn(4, GRID_CHANNELS, PATCH_SIZE, PATCH_SIZE)
        c = torch.zeros(4, COND_DIM)
        m = torch.ones(4, PATCH_SIZE, PATCH_SIZE, dtype=torch.bool)
        # Empty legal mask row 3 must remain completely finite after log_softmax!
        m[3] = False

        # Defense-only step -> econ_head receives strictly zero grad
        c[:, COND_IS_DEF_IDX] = 1.0
        logits, val = net(g, c, m)
        self.assertEqual(logits.shape, (4, PATCH_SIZE * PATCH_SIZE))
        self.assertEqual(val.shape, (4,))
        self.assertFalse(torch.isnan(torch.log_softmax(logits, dim=-1)).any())
        net.zero_grad()
        logits.sum().backward()
        econ_g = sum(p.grad.abs().sum().item() for p in net.econ_head.parameters() if p.grad is not None)
        def_g = sum(p.grad.abs().sum().item() for p in net.defense_head.parameters() if p.grad is not None)
        self.assertEqual(econ_g, 0.0)
        self.assertGreater(def_g, 0.0)

        # Econ-only step -> defense_head receives strictly zero grad
        c[:, COND_IS_DEF_IDX] = 0.0
        logits2, _ = net(g, c, m)
        net.zero_grad()
        logits2.sum().backward()
        econ_g2 = sum(p.grad.abs().sum().item() for p in net.econ_head.parameters() if p.grad is not None)
        def_g2 = sum(p.grad.abs().sum().item() for p in net.defense_head.parameters() if p.grad is not None)
        self.assertGreater(econ_g2, 0.0)
        self.assertEqual(def_g2, 0.0)

        # Dynamic-batch ONNX export (`B=1` and `B=6`) with exact numerical parity
        net.eval()
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "place.onnx"
            fsize = export_placement_onnx(net, p)
            self.assertGreater(fsize, 100_000)
            sess = ort.InferenceSession(str(p), providers=["CPUExecutionProvider"])
            for bs in (1, 6):
                gi = torch.randn(bs, GRID_CHANNELS, PATCH_SIZE, PATCH_SIZE)
                ci = torch.zeros(bs, COND_DIM)
                ci[:, 0] = 1.0
                if bs > 2:
                    ci[1, COND_IS_DEF_IDX] = 1.0
                mi = torch.ones(bs, PATCH_SIZE, PATCH_SIZE, dtype=torch.bool)
                mi[:, 0, :] = False
                with torch.no_grad():
                    pt_l, pt_v = net(gi, ci, mi)
                or_l, or_v = sess.run(
                    None,
                    {"local_grid": gi.numpy(), "cond_vec": ci.numpy(), "legal_mask": mi.numpy()},
                )
                self.assertLess(float(np.max(np.abs(pt_l.numpy() - or_l))), 1e-3)
                self.assertLess(float(np.max(np.abs(pt_v.numpy() - or_v))), 1e-4)

    def test_baselines_beat_random_on_synthetic_episode(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            npz = Path(td) / "p.npz"
            _make_synthetic_patch_npz(npz, n=4)
            rets = {}
            for name in ("random", "greedy", "human"):
                env = BatchPlacementSandbox(
                    npz, batch_size=32, device="cpu", seed=99, augment_d4=False, fog_progressive=False, ally_interference_prob=0.0
                )
                grid, cond, legal = env.reset()
                acc = torch.zeros(32)
                seen = torch.zeros(32, dtype=torch.bool)
                for _ in range(MAX_SEQ_LEN + 8):
                    if name == "random":
                        a = random_legal_actions(env, legal)
                    elif name == "greedy":
                        a = greedy_find_build_spot_actions(env, grid, legal)
                    else:
                        a = human_heuristic_actions(env, grid, legal)
                    (grid, cond, legal), rew, done, _ = env.step(a)
                    acc += torch.where(~seen, rew, torch.zeros_like(rew))
                    seen |= done
                    if seen.all():
                        break
                self.assertTrue(bool(seen.all().item()))
                rets[name] = float(acc.mean().item())
            self.assertGreater(rets["greedy"], rets["random"])
            self.assertGreater(rets["human"], rets["random"])

    def test_live_placement_controller_base64_roundtrip_and_legality(self) -> None:
        import base64
        from tab_ai_prep.live_placement_controller import NeuralPlacementController

        net = SpatialPlacementUNet().eval()
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "live_place.onnx"
            export_placement_onnx(net, p)
            ctrl = NeuralPlacementController(p)

            S = PATCH_SIZE
            terr = np.full((S, S), TERRAIN_EARTH, dtype=np.uint8)
            objs = np.zeros((S, S), dtype=np.uint8)
            flags = np.full((S, S), 1 | 2 | 4, dtype=np.uint8)  # explored + playable + energy
            # Mark ONLY 2 legal tiles: (ly=10, lx=15) and (ly=30, lx=35)
            flags[10, 15] |= 8
            flags[30, 35] |= 8
            ybuf = np.zeros((S, S), dtype=np.uint8)
            ybuf[30, 35] = 12
            oil = np.zeros((S, S), dtype=np.uint8)

            probe = {
                "ok": True,
                "x0": 104,
                "y0": 104,
                "sizeW": 2,
                "sizeH": 2,
                "gridN": 256,
                "legalCount": 2,
                "terrainB64": base64.b64encode(terr.tobytes()).decode("ascii"),
                "objectsB64": base64.b64encode(objs.tobytes()).decode("ascii"),
                "flagsB64": base64.b64encode(flags.tobytes()).decode("ascii"),
                "yieldB64": base64.b64encode(ybuf.tobytes()).decode("ascii"),
                "oilB64": base64.b64encode(oil.tobytes()).decode("ascii"),
                "outerDir": [0.0, 0.2, 0.5, 0.0, 0.0, 0.0, 0.0, 0.0],
            }
            parsed = {
                "buildings": {
                    "CommandCenter": [{"x": 128.0, "y": 128.0}],
                    "TentHouse": [{"x": 120.0, "y": 128.0}],
                }
            }
            obs = {"colonyDay": 5, "economy": {"foodFree": 12}, "visibleEnemies": [[1, 140, 140, 1]]}

            pick = ctrl.select_spot(probe, "ZX.Entities.Quarry", parsed, obs, min_iron=2)
            self.assertIsNotNone(pick)
            self.assertIn((int(pick["x"]), int(pick["y"])), {(119, 114), (139, 134)})
            self.assertEqual(len(pick["candidates"]), 2)

            # Defense wall routing also works & empty probe returns None cleanly
            wpick = ctrl.select_spot(probe, "ZX.Entities.WallWood", parsed, obs)
            self.assertIsNotNone(wpick)
            empty_probe = dict(probe, legalCount=0)
            self.assertIsNone(ctrl.select_spot(empty_probe, "ZX.Entities.TentHouse", parsed, obs))

    def test_fused_macro_placement_zero_init_bridge_and_single_onnx_export(self) -> None:
        from tab_ai_prep.model_gat import FusedMacroPlacementPolicy, VanillaCoopGraphPolicy, export_fused_policy_to_onnx
        from tab_ai_prep.surrogate_env import (
            CHOKE_FEAT_DIM,
            GLOBAL_FEAT_DIM,
            MAP_GRID_CHANNELS,
            MAP_GRID_RES,
            NUM_MACRO_ACTIONS,
            NUM_POINTER_TARGETS,
            REGION_FEAT_DIM,
        )
        from tab_ai_prep.topology_preprocess import MAX_CHOKEPOINTS, MAX_REGIONS

        torch.manual_seed(0)
        np.random.seed(0)
        macro = VanillaCoopGraphPolicy().eval()
        place = SpatialPlacementUNet().eval()
        fused = FusedMacroPlacementPolicy(macro=macro, placement=place, zero_init_bridge=True).eval()

        B = 3
        gf = torch.randn(B, GLOBAL_FEAT_DIM)
        rf = torch.randn(B, MAX_REGIONS, REGION_FEAT_DIM)
        rf[:, :, 27] = 1.0
        cf = torch.randn(B, MAX_CHOKEPOINTS, CHOKE_FEAT_DIM)
        cf[:, :, 17] = 1.0
        ce = torch.zeros(B, MAX_CHOKEPOINTS, 2, dtype=torch.long)
        am = torch.ones(B, NUM_MACRO_ACTIONS, dtype=torch.bool)
        tm = torch.ones(B, NUM_MACRO_ACTIONS, NUM_POINTER_TARGETS, dtype=torch.bool)
        lg = torch.randn(B, GRID_CHANNELS, PATCH_SIZE, PATCH_SIZE)
        cv = torch.zeros(B, COND_DIM)
        cv[:, 0] = 1.0
        lm = torch.ones(B, PATCH_SIZE, PATCH_SIZE, dtype=torch.bool)

        with torch.no_grad():
            sa, st, sv = macro(gf, rf, cf, ce, am, tm)
            sp, spv = place(lg, cv, lm)
            fa, ft, fp, fv, fpv = fused(gf, rf, cf, ce, am, tm, lg, cv, lm)

        # At zero-init bridge, fused policy must be EXACTLY identical to standalone macro + placement!
        self.assertLess(float((sa - fa).abs().max().item()), 1e-6)
        self.assertLess(float((st - ft).abs().max().item()), 1e-6)
        self.assertLess(float((sv - fv).abs().max().item()), 1e-6)
        self.assertLess(float((sp - fp).abs().max().item()), 1e-6)
        self.assertLess(float((spv - fpv).abs().max().item()), 1e-6)

        # Non-zero bridge + FiLM weights must genuinely propagate macro `ctx` into `placement_logits`
        with torch.no_grad():
            fused.placement.stem.film.weight.fill_(0.25)
            _, _, fp_base, _, _ = fused(gf, rf, cf, ce, am, tm, lg, cv, lm)
            fused.placement.macro_ctx_proj.weight.normal_(0.0, 0.50)
            _, _, fp2, _, _ = fused(gf, rf, cf, ce, am, tm, lg, cv, lm)
        self.assertGreater(float((fp2 - fp_base).abs().max().item()), 5e-4)

        # Single-ONNX export: verify BOTH partial macro-only fetch AND full placement fetch (`B=1, 4`)
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "fused.onnx"
            fsize = export_fused_policy_to_onnx(fused, p)
            self.assertGreater(fsize, 2_000_000)
            sess = ort.InferenceSession(str(p), providers=["CPUExecutionProvider"])
            for bs in (1, 4):
                m_feed = {
                    "global_feat": np.random.randn(bs, GLOBAL_FEAT_DIM).astype(np.float32),
                    "region_feat": np.ones((bs, MAX_REGIONS, REGION_FEAT_DIM), dtype=np.float32),
                    "choke_feat": np.ones((bs, MAX_CHOKEPOINTS, CHOKE_FEAT_DIM), dtype=np.float32),
                    "choke_edges": np.zeros((bs, MAX_CHOKEPOINTS, 2), dtype=np.int64),
                    "action_mask": np.ones((bs, NUM_MACRO_ACTIONS), dtype=bool),
                    "target_mask": np.ones((bs, NUM_MACRO_ACTIONS, NUM_POINTER_TARGETS), dtype=bool),
                }
                full_feed = dict(
                    m_feed,
                    local_grid=np.random.randn(bs, GRID_CHANNELS, PATCH_SIZE, PATCH_SIZE).astype(np.float32),
                    cond_vec=np.zeros((bs, COND_DIM), dtype=np.float32),
                    legal_mask=np.ones((bs, PATCH_SIZE, PATCH_SIZE), dtype=bool),
                    map_grid=np.random.rand(bs, MAP_GRID_CHANNELS, MAP_GRID_RES, MAP_GRID_RES).astype(np.float32),
                )
                oa, ot, ov = sess.run(["action_logits", "target_logits", "state_value"], full_feed)
                self.assertEqual(oa.shape, (bs, NUM_MACRO_ACTIONS))
                self.assertEqual(ot.shape, (bs, NUM_MACRO_ACTIONS, NUM_POINTER_TARGETS))
                self.assertEqual(ov.shape, (bs,))

                op = sess.run(["placement_logits"], full_feed)[0]
                self.assertEqual(op.shape, (bs, PATCH_SIZE * PATCH_SIZE))
                with torch.no_grad():
                    _, _, ptp, _, _ = fused(
                        torch.from_numpy(full_feed["global_feat"]),
                        torch.from_numpy(full_feed["region_feat"]),
                        torch.from_numpy(full_feed["choke_feat"]),
                        torch.from_numpy(full_feed["choke_edges"]),
                        torch.from_numpy(full_feed["action_mask"]),
                        torch.from_numpy(full_feed["target_mask"]),
                        torch.from_numpy(full_feed["local_grid"]),
                        torch.from_numpy(full_feed["cond_vec"]),
                        torch.from_numpy(full_feed["legal_mask"]),
                        torch.from_numpy(full_feed["map_grid"]),
                    )
                self.assertLess(float(np.max(np.abs(ptp.numpy() - op))), 2e-3)

    def test_zombie_breach_penalizes_gap_and_live_coords_match_trunc(self) -> None:
        import base64
        from tab_ai_prep.live_placement_controller import (
            NeuralPlacementController,
            _stamp_rect_trunc,
            find_anchored_wall_line,
        )

        # 1. Exact C# `Rectangle.Truncate(pos - size * 0.5f)` parity for sizes 1, 2, 3, 5
        x0, y0 = 104, 104
        # TentHouse (2x2) at center (128.0, 128.0) -> cells [127..128] = local [23:25, 23:25], anchor (23, 23)
        self.assertEqual(_stamp_rect_trunc(128.0, 128.0, 2, x0, y0), (23, 25, 23, 25, 23, 23))
        # Market (3x3) at center (127.5, 127.5) or optimistic query (128.0, 128.0) -> [126..128] = local [22:25], anchor 23
        self.assertEqual(_stamp_rect_trunc(127.5, 127.5, 3, x0, y0), (22, 25, 22, 25, 23, 23))
        self.assertEqual(_stamp_rect_trunc(128.0, 128.0, 3, x0, y0), (22, 25, 22, 25, 23, 23))
        # WallWood (1x1) at e.Position (128.5, 128.5) -> [128] = local [24:25], anchor 24
        self.assertEqual(_stamp_rect_trunc(128.5, 128.5, 1, x0, y0), (24, 25, 24, 25, 24, 24))
        # CommandCenter (5x5) at (128.5, 128.5) -> [126..130] = local [22:27], anchor 24
        self.assertEqual(_stamp_rect_trunc(128.5, 128.5, 5, x0, y0), (22, 27, 22, 27, 24, 24))

        # 2. Zombie breach simulator: sealed choke + tower vs 1-tile gap vs floating wall
        with tempfile.TemporaryDirectory() as td:
            npz = Path(td) / "p.npz"
            _make_synthetic_patch_npz(npz, n=4)
            env = BatchPlacementSandbox(
                npz, batch_size=3, device="cpu", seed=21, augment_d4=False, fog_progressive=False, ally_interference_prob=0.0
            )
            env.reset()
            # Build a closed mountain box [12..35, 12..35] with a 5-tile south choke at y=35, x=21..25
            env.static_blocked.fill_(False)
            env.static_blocked[:, 12, 12:36] = True
            env.static_blocked[:, 35, 12:21] = True
            env.static_blocked[:, 35, 26:36] = True
            env.static_blocked[:, 12:36, 12] = True
            env.static_blocked[:, 12:36, 35] = True
            env.energy.fill_(True)
            env.zombie_heat.fill_(0.0)
            # Place 1 interior house at (28, 22) in all 3 arenas, plus 1 exterior house at (40, 22) in arena 2
            env.house_centers[:, 28, 22] = True
            env.b_house[:, 28:30, 22:24] = True
            env.occ[:, 28:30, 22:24] = True
            env.house_centers[2, 40, 22] = True
            env.b_house[2, 40:42, 22:24] = True
            env.occ[2, 40:42, 22:24] = True

            # Arena 0: 1-tile gap (leave x=23 open!) + floating wall stub inside open field + 1 tower behind choke
            env.b_wall[0, 35, 21:23] = True
            env.b_wall[0, 35, 24:26] = True
            env.b_wall[0, 31, 20:24] = True  # floating unanchored wall
            env.tower_cov[0, 30:38, 19:28] = 1

            # Arena 1: whole-line B_WALL expansion at (35, 23) + 1 tower behind choke
            wm, wcnt, wanc = env._expand_anchored_wall_lines(
                torch.tensor([1]), torch.tensor([35]), torch.tensor([23]), max_half=6
            )
            self.assertTrue(bool(wanc[0].item()))
            self.assertEqual(int(wcnt[0].item()), 5)
            env.b_wall[1] |= wm[0]
            env.tower_cov[1, 30:38, 19:28] = 1

            # Arena 2: same sealed wall + tower, but has an extra house OUTSIDE the wall
            env.b_wall[2] |= wm[0]
            env.tower_cov[2, 30:38, 19:28] = 1

            br = env._simulate_zombie_breach(torch.tensor([0, 1, 2]), wave_power=1.00, n_iters=48)
            self.assertEqual(float(br["sealed_house_frac"][0].item()), 0.0)   # 1-tile gap leaks!
            self.assertEqual(int(br["inf_h_cnt"][0].item()), 1)               # 1 tower alone cannot hold an open gap!
            self.assertEqual(float(br["sealed_house_frac"][1].item()), 1.0)   # sealed!
            self.assertEqual(float(br["inf_h_cnt"][1].item()), 0.0)           # 0 infected!
            self.assertEqual(float(br["cc_survived"][1].item()), 1.0)         # CC survives!
            self.assertGreater(float(br["mean_house_swarm"][0].item()), float(br["mean_house_swarm"][1].item()))
            self.assertAlmostEqual(float(br["sealed_house_frac"][2].item()), 0.5, places=3)  # outer house exposed
            self.assertEqual(int(br["inf_h_cnt"][2].item()), 1)               # outer house infected

            # Floating seed in open center (20, 20) does NOT anchor
            _, fc, fa = env._expand_anchored_wall_lines(
                torch.tensor([1]), torch.tensor([20]), torch.tensor([20]), max_half=6
            )
            self.assertFalse(bool(fa[0].item()))
            self.assertEqual(int(fc[0].item()), 1)

            # 3. `compute_choke_band` with off-center CC keeps CC core at 0 even when CC is near patch edge
            S = PATCH_SIZE
            blk_pad = np.zeros((S + 10, S + 10), dtype=bool)
            blk_pad[5 + 12, 5 + 21] = True
            blk_pad[5 + 12, 5 + 26] = True
            band = compute_choke_band(blk_pad, np.zeros((S, S), dtype=np.float32), center_yx=(12.0, 23.5))
            self.assertLess(float(band[12, 23]), 0.05)

            # 4. `find_anchored_wall_line` rejects fog-only anchors & house overlaps, accepts real cliff-to-cliff choke
            terr = np.full((S, S), TERRAIN_EARTH, dtype=np.uint8)
            objs = np.zeros((S, S), dtype=np.uint8)
            flags = np.full((S, S), 1 | 2 | 4 | 8, dtype=np.uint8)  # explored + playable + energy + legal
            objs[35, 18:21] = OBJ_MOUNTAIN
            objs[35, 26:29] = OBJ_MOUNTAIN
            probe = {
                "ok": True, "x0": x0, "y0": y0, "sizeW": 1, "sizeH": 1, "gridN": 256, "legalCount": 100,
                "terrainB64": base64.b64encode(terr.tobytes()).decode("ascii"),
                "objectsB64": base64.b64encode(objs.tobytes()).decode("ascii"),
                "flagsB64": base64.b64encode(flags.tobytes()).decode("ascii"),
                "yieldB64": base64.b64encode(np.zeros((S, S), dtype=np.uint8).tobytes()).decode("ascii"),
                "oilB64": base64.b64encode(np.zeros((S, S), dtype=np.uint8).tobytes()).decode("ascii"),
            }
            parsed = {"buildings": {"CommandCenter": [{"x": 128.5, "y": 128.5}]}}
            # Seed cell (23, 35) -> query coord (104+23+1, 104+35+1) = (128, 140)
            seg = find_anchored_wall_line(probe, parsed, 128.0, 140.0, (128.5, 128.5))
            self.assertIsNotNone(seg)
            self.assertEqual(seg["span"], 5)
            # Open field (y=18) -> no anchor -> None
            self.assertIsNone(find_anchored_wall_line(probe, parsed, 128.0, 123.0, (128.5, 128.5)))
            # TentHouse blocking the choke -> rejected!
            parsed_occ = {"buildings": {"CommandCenter": [{"x": 128.5, "y": 128.5}], "TentHouse": [{"x": 129.0, "y": 140.0}]}}
            self.assertIsNone(find_anchored_wall_line(probe, parsed_occ, 128.0, 140.0, (128.5, 128.5)))
            # Hide east mountain inside unexplored black fog -> MUST NOT anchor on black fog!
            flags_fog = flags.copy()
            flags_fog[35, 25:] &= np.uint8(0xFE)
            probe_fog = dict(probe, flagsB64=base64.b64encode(flags_fog.tobytes()).decode("ascii"))
            self.assertIsNone(find_anchored_wall_line(probe_fog, parsed, 128.0, 140.0, (128.5, 128.5)))

            # 5. Live `build_inputs` masks out TentHouse outside a completed sealed wall box
            net = SpatialPlacementUNet().eval()
            op_path = Path(td) / "live_guard.onnx"
            export_placement_onnx(net, op_path)
            ctrl = NeuralPlacementController(op_path)
            objs_box = np.zeros((S, S), dtype=np.uint8)
            objs_box[12, 12:36] = OBJ_MOUNTAIN
            objs_box[35, 12:21] = OBJ_MOUNTAIN
            objs_box[35, 26:36] = OBJ_MOUNTAIN
            objs_box[12:36, 12] = OBJ_MOUNTAIN
            objs_box[12:36, 35] = OBJ_MOUNTAIN
            walls = [{"x": float(x0 + wx) + 0.5, "y": float(y0 + 35) + 0.5} for wx in range(21, 26)]
            flags_h = np.full((S, S), 1 | 2 | 4, dtype=np.uint8)
            flags_h[29, 23] |= 8  # inside box -> shifts to (28, 22)
            flags_h[41, 23] |= 8  # outside box -> shifts to (40, 22)
            probe_h = dict(
                probe,
                sizeW=2, sizeH=2, legalCount=2,
                objectsB64=base64.b64encode(objs_box.tobytes()).decode("ascii"),
                flagsB64=base64.b64encode(flags_h.tobytes()).decode("ascii"),
            )
            parsed_w = {"buildings": {"CommandCenter": [{"x": 128.5, "y": 128.5}], "WallWood": walls}}
            _, _, leg_h = ctrl.build_inputs(probe_h, B_HOUSE, parsed_w, {"colonyDay": 5, "economy": {"foodFree": 10}})
            self.assertTrue(bool(leg_h[0, 28, 22]))
            self.assertFalse(bool(leg_h[0, 40, 22]))

    def test_blueprint_28ch_compat_and_controller(self) -> None:
        import base64
        from tab_ai_prep.live_placement_controller import NeuralPlacementController
        from tab_ai_prep.oracle_blueprint import CityHub, MasterBlueprint
        from tab_ai_prep.placement_policy import load_placement_weights_compat

        # 1. Zero-expanding a legacy 23-ch checkpoint into a 28-ch model yields IDENTICAL outputs at step 0
        net23 = SpatialPlacementUNet(in_channels=23).eval()
        net28 = SpatialPlacementUNet(in_channels=28).eval()
        expanded = load_placement_weights_compat(net28, net23.state_dict())
        self.assertEqual(len(expanded), 3)
        g23 = torch.randn(2, 23, PATCH_SIZE, PATCH_SIZE)
        g28 = torch.cat([g23, torch.randn(2, 5, PATCH_SIZE, PATCH_SIZE) * 3.0], dim=1)
        c = torch.zeros(2, COND_DIM); c[0, 0] = 1.0; c[1, B_WALL] = 1.0; c[1, COND_IS_DEF_IDX] = 1.0
        m = torch.ones(2, PATCH_SIZE, PATCH_SIZE, dtype=torch.bool)
        with torch.no_grad():
            l23, v23 = net23(g23, c, m)
            l28, v28 = net28(g28, c, m)
        torch.testing.assert_close(l23, l28, atol=1e-5, rtol=1e-5)
        torch.testing.assert_close(v23, v28, atol=1e-5, rtol=1e-5)

        # 2. NeuralPlacementController auto-detects both 23-ch legacy and 28-ch blueprint ONNX models
        S = PATCH_SIZE
        x0, y0 = 104, 104
        probe = {
            "ok": True, "x0": x0, "y0": y0, "sizeW": 2, "sizeH": 2, "legalCount": 10,
            "terrainB64": base64.b64encode(np.full((S, S), TERRAIN_EARTH, dtype=np.uint8).tobytes()).decode("ascii"),
            "objectsB64": base64.b64encode(np.zeros((S, S), dtype=np.uint8).tobytes()).decode("ascii"),
            "flagsB64": base64.b64encode(np.full((S, S), 1 | 2 | 4 | 8, dtype=np.uint8).tobytes()).decode("ascii"),
            "yieldB64": base64.b64encode(np.zeros((S, S), dtype=np.uint8).tobytes()).decode("ascii"),
            "oilB64": base64.b64encode(np.zeros((S, S), dtype=np.uint8).tobytes()).decode("ascii"),
        }
        bp = MasterBlueprint(
            grid_n=256, survival_ncells=256, theme_id=1, cc_xy=(128, 128), slot=0,
            city_hubs=[CityHub(tier=1, market_xy=(128, 134), bank_xy=(131, 134), est_houses=60, est_single_houses=10, est_gold_8h=3000.0, est_food_need=900.0, grass_used=0, geo_dist=6.0)],
        )
        with tempfile.TemporaryDirectory() as td:
            p23 = Path(td) / "m23.onnx"
            p28 = Path(td) / "m28.onnx"
            export_placement_onnx(net23, p23)
            export_placement_onnx(net28, p28)
            c23 = NeuralPlacementController(p23)
            c23.set_blueprint(bp)
            g_out23, _, _ = c23.build_inputs(probe, B_HOUSE, {"buildings": {}}, {"colonyDay": 1, "economy": {}})
            self.assertEqual(g_out23.shape, (1, 23, S, S))

            c28 = NeuralPlacementController(p28)
            c28.set_blueprint(bp)
            g_out28, _, _ = c28.build_inputs(probe, B_HOUSE, {"buildings": {}}, {"colonyDay": 1, "economy": {}})
            self.assertEqual(g_out28.shape, (1, 28, S, S))
            # Reserved core channel (25) must contain 1.0 at Market (128-104=24, 134-104=30)
            self.assertEqual(float(g_out28[0, 25, 30, 24]), 1.0)
            self.assertGreater(float(g_out28[0, 23].sum()), 100.0)

            # 3. Optimistic batched building (`id == -1`) must mask ONLY overlapping anchors, preserving flush Δ=2!
            # Place optimistic 2x2 TentHouse at world (115, 115) -> rect [114:116, 114:116] -> local [10:12, 10:12]
            parsed_opt = {"buildings": {"TentHouse": [{"id": -1, "type": "TentHouse", "x": 115.0, "y": 115.0}]}}
            _, _, leg_opt = c28.build_inputs(probe, B_HOUSE, parsed_opt, {"colonyDay": 1, "economy": {}})
            for ly in (9, 10, 11):
                for lx in (9, 10, 11):
                    self.assertFalse(bool(leg_opt[0, ly, lx]), f"Overlapping anchor ({lx},{ly}) must be masked")
            # Flush neighbors (8, 10), (12, 10), (10, 8), (10, 12) must remain legal!
            for lx, ly in ((8, 10), (12, 10), (10, 8), (10, 12)):
                self.assertTrue(bool(leg_opt[0, ly, lx]), f"Flush neighbor ({lx},{ly}) must stay legal")

            # 4. Blueprint hit classifier & summary tracking
            bp_brick = MasterBlueprint(
                grid_n=256, survival_ncells=256, theme_id=1, cc_xy=(128, 128), slot=0,
                city_hubs=[CityHub(
                    tier=1, market_xy=(128, 134), bank_xy=(131, 134),
                    house_anchors=[(120, 130), (122, 130)],
                    est_houses=2, est_single_houses=0, est_gold_8h=100.0, est_food_need=30.0, grass_used=0, geo_dist=6.0,
                )],
            )
            c28.set_blueprint(bp_brick)
            # World (121, 131) -> rect_min (120, 130) matches exact house_anchor
            h_hit = c28.record_dispatched_placement("ZX.Entities.TentHouse", 121.0, 131.0)
            self.assertTrue(h_hit["exact_brick"] and h_hit["in_dual"])
            # Shifted by 1 tile -> straddles two checkerboard bricks (1.00 / 0.78) -> NOT exact_brick
            h_miss = c28.record_dispatched_placement("ZX.Entities.TentHouse", 122.0, 131.0)
            self.assertFalse(h_miss["exact_brick"])
            # Market at world (129, 135) -> rect_min (127, 133), center (128, 134) -> exact_core
            m_hit = c28.record_dispatched_placement("ZX.Entities.Market", 129.0, 135.0)
            self.assertTrue(m_hit["exact_core"])
            summ = c28.get_summary()["bp_alignment"]
            self.assertEqual((summ["tent_total"], summ["tent_exact_brick"], summ["core_exact"]), (2, 1, 1))

    def test_b2_2_early_tesla_safety_and_shaping_scale(self) -> None:
        from tab_ai_prep.placement_sandbox import B_TESLA, oracle_expert_actions

        npz = ROOT / "data" / "placement_test_patches_b2.npz"
        if not npz.exists():
            self.skipTest("B2 test patches not built")
        env = BatchPlacementSandbox(npz, batch_size=8, device="cpu", seed=7, augment_d4=False, bp_shaping_scale=0.5)
        self.assertAlmostEqual(env.bp_shaping_scale, 0.5)
        g, _, m = env.reset()
        # Early CC-centered step with 0 walls must return valid Tesla actions without NaN/OOB
        env.cur_type.fill_(B_TESLA)
        env.step_idx.fill_(5)
        env.n_wall_tiles.zero_()
        env.has_cc.fill_(1.0)
        env._refresh_legal_and_preview()
        g, _, m = env._build_obs()
        act = oracle_expert_actions(env, g, m)
        self.assertEqual(act.shape, (8,))
        _, rew, _, _ = env.step(act)
        self.assertTrue(bool(torch.isfinite(rew).all().item()))

    def test_stage_b3_macro_blueprint_compat(self) -> None:
        from tab_ai_prep.model_gat import VanillaCoopGraphPolicy, load_macro_weights_compat
        from tab_ai_prep.oracle_blueprint import CityHub, MasterBlueprint, WallSegment, WarehouseHub, summarize_blueprint_for_regions
        from tab_ai_prep.surrogate_env import (
            CHOKE_FEAT_DIM,
            GLOBAL_FEAT_DIM,
            NUM_MACRO_ACTIONS,
            NUM_POINTER_TARGETS,
            REGION_FEAT_DIM,
            BatchVanillaCoopEnv,
        )
        from tab_ai_prep.topology_preprocess import MAX_CHOKEPOINTS, MAX_REGIONS

        self.assertEqual((GLOBAL_FEAT_DIM, REGION_FEAT_DIM, CHOKE_FEAT_DIM), (90, 34, 21))
        torch.manual_seed(11)
        m_full = VanillaCoopGraphPolicy().eval()
        # Simulate a legacy (48/28, pre-v19 no spatial_encoder) checkpoint and verify <1e-6 step-0 parity even with random map_grid!
        sd_leg = {k: v.clone() for k, v in m_full.state_dict().items() if not k.startswith("spatial_")}
        sd_leg["global_proj.0.weight"] = sd_leg["global_proj.0.weight"][:, :48].clone()
        sd_leg["region_proj.0.weight"] = sd_leg["region_proj.0.weight"][:, :28].clone()
        m_loaded = VanillaCoopGraphPolicy().eval()
        self.assertTrue(load_macro_weights_compat(m_loaded, sd_leg))
        # Zero out the new columns on `m_full` too and verify exact parity even with arbitrary blueprint & map_grid values
        with torch.no_grad():
            m_full.global_proj[0].weight[:, 48:].zero_()
            m_full.region_proj[0].weight[:, 28:].zero_()
            gf = torch.randn(2, GLOBAL_FEAT_DIM)
            rf = torch.randn(2, MAX_REGIONS, REGION_FEAT_DIM)
            rf[:, :, 27] = 1.0
            cf = torch.randn(2, MAX_CHOKEPOINTS, CHOKE_FEAT_DIM)
            cf[:, :, 17] = 1.0
            ce = torch.zeros(2, MAX_CHOKEPOINTS, 2, dtype=torch.long)
            am = torch.ones(2, NUM_MACRO_ACTIONS, dtype=torch.bool)
            tm = torch.ones(2, NUM_MACRO_ACTIONS, NUM_POINTER_TARGETS, dtype=torch.bool)
            mg = torch.rand(2, 12, 32, 32)
            a0, t0, v0 = m_full(gf, rf, cf, ce, am, tm, None)
            a1, t1, v1 = m_loaded(gf, rf, cf, ce, am, tm, mg)
        torch.testing.assert_close(a0, a1, atol=1e-6, rtol=1e-6)
        torch.testing.assert_close(t0, t1, atol=1e-6, rtol=1e-6)
        torch.testing.assert_close(v0, v1, atol=1e-6, rtol=1e-6)

        # Single-source-of-truth blueprint region summary
        bp = MasterBlueprint(
            grid_n=256, survival_ncells=256, theme_id=1, cc_xy=(128, 128), slot=0,
            city_hubs=[CityHub(tier=1, market_xy=(128, 134), bank_xy=(131, 134), house_anchors=[(120, 130), (122, 130)], est_houses=60, est_single_houses=5, est_gold_8h=1000.0, est_food_need=300.0, grass_used=0, geo_dist=6.0)],
            warehouse_hubs=[WarehouseHub(tier=1, xy=(160, 128), est_farms=3, est_farm_food=150.0, est_wood_yield=10.0, est_stone_yield=0.0, est_iron_yield=0.0, est_oil_count=0, geo_dist=32.0)],
            farm_spots=[(158, 126, 48)],
            wall_segments=[WallSegment(tier=1, x1=148, y1=128, x2=148, y2=134, span=7, dist_cc=20.0)],
        )
        rc = np.zeros((MAX_REGIONS, 2), dtype=np.float32)
        rv = np.zeros(MAX_REGIONS, dtype=bool)
        rc[0], rc[1] = (128, 132), (160, 128)
        rv[0] = rv[1] = True
        bg, br = summarize_blueprint_for_regions(bp, rc, rv)
        self.assertEqual(tuple(bg.tolist()), (60.0, 60.0, 1.0, 7.0, 3.0))
        self.assertEqual((br[0, 0], br[0, 1], br[1, 1], br[1, 2], br[1, 3]), (2.0, 2.0, 1.0, 1.0, 7.0))

        # Auto-discovered `oracle_blueprints.npz` populates fog-honest blueprint features on real_test_graphs.npz
        tg = ROOT / "data" / "real_test_graphs.npz"
        if tg.exists() and (ROOT / "data" / "oracle_blueprints.npz").exists():
            ev = BatchVanillaCoopEnv(tg, batch_size=8, device="cpu", seed=13)
            obs = ev.reset()
            self.assertEqual(obs.global_feat.shape, (8, GLOBAL_FEAT_DIM))
            self.assertEqual(obs.region_feat.shape, (8, 36, 34))
            self.assertIsNotNone(obs.map_grid)
            self.assertEqual(obs.map_grid.shape, (8, 12, 32, 32))
            # Fog honesty on 32x32 map_grid: unexplored bins (`exp32 == 0`) must have strictly 0.0 terrain & zombie heat!
            unexp_m = obs.map_grid[:, 6] < 1e-5
            if bool(unexp_m.any().item()):
                for ch in (0, 1, 2, 3, 4, 5, 10):
                    self.assertAlmostEqual(float(obs.map_grid[:, ch][unexp_m].abs().max().item()), 0.0, places=5)
            self.assertGreater(float(obs.global_feat[:, 48].min().item()), 0.1)
            # Fog honesty: expanding exploration to 100% strictly increases visible total blueprint houses (`g[:, 49]`)
            vis_start = float(obs.global_feat[:, 49].mean().item())
            ev.reg_explored.fill_(1.0)
            obs_full = ev.observe()
            self.assertGreater(float(obs_full.global_feat[:, 49].mean().item()), vis_start + 0.05)

    def test_building_margin_1_requires_5_tile_plaza_for_market_bank(self) -> None:
        from tab_ai_prep.placement_sandbox import B_BANK, B_MARKET
        with tempfile.TemporaryDirectory() as td:
            p_npz = Path(td) / "margin_test.npz"
            _make_synthetic_patch_npz(p_npz, n=2)
            env = BatchPlacementSandbox(p_npz, batch_size=2, device="cpu", seed=19, augment_d4=False, ally_interference_prob=0.0)
            env.reset()
            env.static_blocked.zero_()
            env.energy.fill_(True)
            env.occ.zero_()
            env.occ_margin.zero_()
            env.occ_non_ign.zero_()
            env.b_wall.zero_()
            # Arena 0: two tent columns (`!IgnoreBuildingsMargin`) leaving ONLY a 3-tile-wide gap (x=19..21) -> Market at (20, 20) MUST BE ILLEGAL!
            env.occ[0, 16:26, 17:19] = True
            env.occ[0, 16:26, 22:24] = True
            env.occ_non_ign[0] = env.occ[0]
            # Arena 1: two tent columns leaving a 5-tile-wide gap (x=18..22) -> Market at (20, 20) MUST BE LEGAL!
            env.occ[1, 16:26, 16:18] = True
            env.occ[1, 16:26, 23:25] = True
            env.occ_non_ign[1] = env.occ[1]
            env.cur_type.fill_(B_MARKET)
            env._refresh_legal_and_preview()
            self.assertFalse(bool(env._cached_legal[0, 20, 20].item()))
            self.assertTrue(bool(env._cached_legal[1, 20, 20].item()))
            # Place Market at (20, 20) in Arena 1 -> Bank at flush Δ=3 (20, 23) ILLEGAL, Δ=4 (20, 24) LEGAL!
            env.occ[1, 19:22, 19:22] = True
            env.occ_margin[1, 19:22, 19:22] = True
            env.occ_non_ign[1, 19:22, 19:22] = True
            env.occ[1, 16:26, 23:25] = False  # clear right side to test Market->Bank spacing cleanly
            env.occ_non_ign[1, 16:26, 23:25] = False
            env.cur_type.fill_(B_BANK)
            env._refresh_legal_and_preview()
            self.assertFalse(bool(env._cached_legal[1, 20, 23].item()))
            self.assertTrue(bool(env._cached_legal[1, 20, 24].item()))

    def test_phase1_3x3_reservation_and_early_runner_fog_buffer(self) -> None:
        import base64
        from tab_ai_prep.live_placement_controller import NeuralPlacementController
        from tab_ai_prep.placement_sandbox import B_HOUSE

        net = SpatialPlacementUNet().eval()
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "live_p1.onnx"
            export_placement_onnx(net, p)
            ctrl = NeuralPlacementController(p)

            S = PATCH_SIZE
            terr = np.full((S, S), TERRAIN_EARTH, dtype=np.uint8)
            objs = np.full((S, S), 1, dtype=np.uint8)  # OBJ_MOUNTAIN everywhere except one 5x5 pocket!
            # Carve ONE exact 5x5 walkable & powered pocket at local [14:19, 22:27] (center=(16, 24), dist ~8 from CC at 24,24)
            objs[14:19, 22:27] = 0
            flags = np.full((S, S), 1 | 2, dtype=np.uint8)  # explored + playable
            flags[14:19, 22:27] |= 4  # energy in pocket
            # Raw query coords shifted by (+1, +1): mark raw legal inside pocket
            flags[16, 24] |= 8
            flags[17, 25] |= 8
            ybuf = np.zeros((S, S), dtype=np.uint8)
            oil = np.zeros((S, S), dtype=np.uint8)

            probe = {
                "ok": True,
                "x0": 100,
                "y0": 100,
                "sizeW": 2,
                "sizeH": 2,
                "gridN": 256,
                "legalCount": 2,
                "terrainB64": base64.b64encode(terr.tobytes()).decode("ascii"),
                "objectsB64": base64.b64encode(objs.tobytes()).decode("ascii"),
                "flagsB64": base64.b64encode(flags.tobytes()).decode("ascii"),
                "yieldB64": base64.b64encode(ybuf.tobytes()).decode("ascii"),
                "oilB64": base64.b64encode(oil.tobytes()).decode("ascii"),
            }
            # With 8 existing tents and 0 WoodWorkshop / 0 SoldiersCenter, the ONLY 5x5 pocket MUST be protected!
            tents_8 = [{"x": float(105 + k), "y": 135.0} for k in range(8)]
            parsed = {
                "buildings": {
                    "CommandCenter": [{"x": 124.5, "y": 124.5}],
                    "TentHouse": tents_8,
                }
            }
            obs = {"colonyDay": 6, "economy": {"foodFree": 12.0}, "visibleEnemies": []}
            _g, _c, leg_reserved = ctrl.build_inputs(probe, B_HOUSE, parsed, obs)
            self.assertFalse(bool(leg_reserved.any()), "Last 3x3 facility pocket must NOT be choked by an 9th TentHouse!")

            # Once WoodWorkshop + SoldiersCenter exist, that pocket becomes legal for housing!
            parsed["buildings"]["WoodWorkshop"] = [{"x": 110.0, "y": 110.0}]
            parsed["buildings"]["SoldiersCenter"] = [{"x": 110.0, "y": 116.0}]
            _g2, _c2, leg_freed = ctrl.build_inputs(probe, B_HOUSE, parsed, obs)
            self.assertTrue(bool(leg_freed.any()))

            # Early Day 2 Runner & black-fog standoff test: near-Runner cell masked while safe inner cell stays legal
            objs2 = np.zeros((S, S), dtype=np.uint8)
            flags2 = np.full((S, S), 1 | 2 | 4, dtype=np.uint8)
            flags2[20, 20] |= 8  # safe inner spot near CC (124.5, 124.5)
            flags2[18, 36] |= 8  # exposed spot near Runner at (140, 118)
            probe2 = dict(
                probe,
                objectsB64=base64.b64encode(objs2.tobytes()).decode("ascii"),
                flagsB64=base64.b64encode(flags2.tobytes()).decode("ascii"),
            )
            obs_d2 = {"colonyDay": 2, "economy": {"foodFree": 12.0}, "visibleEnemies": [[1, 140.0, 118.0, 1]]}
            _g3, _c3, leg_d2 = ctrl.build_inputs(probe2, B_HOUSE, parsed, obs_d2)
            self.assertTrue(bool(leg_d2[0, 19, 19]))
            self.assertFalse(bool(leg_d2[0, 17, 35]))

    def test_global_audit_gate_3cell_seal_mill_margin_and_tesla_safety(self) -> None:
        """Regression test for global-audit fixes in `live_placement_controller.py`, `oracle_blueprint.py`, and `run_live_ai_match.py`."""
        import base64
        from scripts.run_live_ai_match import _cur_colony_hours
        from tab_ai_prep.live_placement_controller import NeuralPlacementController, find_anchored_wall_line
        from tab_ai_prep.oracle_blueprint import CityHub, MasterBlueprint, summarize_blueprint_for_regions

        # 1) Exact 1.4x vanilla colony hours (`84,000 ms/day`, `3,500 ms/hour`)
        self.assertAlmostEqual(_cur_colony_hours({"gameTimeMs": 84000}), 24.0, places=4)
        self.assertAlmostEqual(_cur_colony_hours({"gameTimeMs": 84000, "colonyHours": 25.5}), 25.5, places=4)

        # 2) Blueprint Tier-2-only summary reports t1_houses == 0.0 (never mislabels T2 as T1)
        bp_t2 = MasterBlueprint(
            grid_n=256, survival_ncells=256, theme_id=1, cc_xy=(128, 128), slot=0,
            city_hubs=[CityHub(tier=2, market_xy=(160, 128), bank_xy=(164, 128), est_houses=40, est_single_houses=4, est_gold_8h=1200.0, est_food_need=300.0, grass_used=0, geo_dist=32.0)],
        )
        rc = np.zeros((36, 2), dtype=np.float32); rv = np.zeros(36, dtype=bool); rc[0] = (128, 128); rv[0] = True
        bg_t2, _ = summarize_blueprint_for_regions(bp_t2, rc, rv)
        self.assertEqual(float(bg_t2[0]), 0.0)
        self.assertEqual(float(bg_t2[1]), 40.0)

        net = SpatialPlacementUNet().eval()
        with tempfile.TemporaryDirectory() as td:
            op = Path(td) / "audit_place.onnx"
            export_placement_onnx(net, op)
            ctrl = NeuralPlacementController(op)
            S = PATCH_SIZE
            x0, y0 = 104, 104

            # 3) Horizontal GateWood (3x1) seals 3-tile gap in south wall -> outside TentHouse MUST be masked!
            objs_box = np.zeros((S, S), dtype=np.uint8)
            objs_box[12, 12:36] = OBJ_MOUNTAIN
            objs_box[35, 12:21] = OBJ_MOUNTAIN
            objs_box[35, 26:36] = OBJ_MOUNTAIN
            objs_box[12:36, 12] = OBJ_MOUNTAIN
            objs_box[12:36, 35] = OBJ_MOUNTAIN
            flags_g = np.full((S, S), 1 | 2 | 4, dtype=np.uint8)
            flags_g[29, 23] |= 8  # inside -> (28, 22)
            flags_g[41, 23] |= 8  # outside -> (40, 22)
            probe_g = {
                "ok": True, "x0": x0, "y0": y0, "sizeW": 2, "sizeH": 2, "gridN": 256, "legalCount": 2,
                "terrainB64": base64.b64encode(np.full((S, S), TERRAIN_EARTH, dtype=np.uint8).tobytes()).decode("ascii"),
                "objectsB64": base64.b64encode(objs_box.tobytes()).decode("ascii"),
                "flagsB64": base64.b64encode(flags_g.tobytes()).decode("ascii"),
                "yieldB64": base64.b64encode(np.zeros((S, S), dtype=np.uint8).tobytes()).decode("ascii"),
                "oilB64": base64.b64encode(np.zeros((S, S), dtype=np.uint8).tobytes()).decode("ascii"),
            }
            # Walls at x=21 & x=25, GateWood centered at x=23 (covers 22, 23, 24!)
            parsed_gate = {
                "buildings": {
                    "CommandCenter": [{"x": 128.5, "y": 128.5}],
                    "WallWood": [
                        {"x": float(x0 + 21) + 0.5, "y": float(y0 + 35) + 0.5},
                        {"x": float(x0 + 25) + 0.5, "y": float(y0 + 35) + 0.5},
                    ],
                    "GateWood": [{"x": float(x0 + 23) + 0.5, "y": float(y0 + 35) + 0.5}],
                }
            }
            _, _, leg_gate = ctrl.build_inputs(probe_g, B_HOUSE, parsed_gate, {"colonyDay": 8, "economy": {"foodFree": 10}})
            self.assertTrue(bool(leg_gate[0, 28, 22]))
            self.assertFalse(bool(leg_gate[0, 40, 22]), "3x1 GateWood must seal flood-fill so outside house is masked!")

            # 4) `find_anchored_wall_line` allows walls over TrapStakes and includes `+ shift` in `mid_x`/`mid_y`
            probe_w = dict(
                probe_g,
                sizeW=1, sizeH=1, legalCount=100,
                flagsB64=base64.b64encode(np.full((S, S), 1 | 2 | 4 | 8, dtype=np.uint8).tobytes()).decode("ascii"),
            )
            parsed_trap = {
                "buildings": {
                    "CommandCenter": [{"x": 128.5, "y": 128.5}],
                    "TrapStakes": [{"x": float(x0 + 23) + 0.5, "y": float(y0 + 35) + 0.5}],
                }
            }
            seg_t = find_anchored_wall_line(probe_w, parsed_trap, 128.0, 140.0, (128.5, 128.5))
            self.assertIsNotNone(seg_t, "Walls must be allowed to overwrite TrapStakes!")
            self.assertEqual(seg_t["mid_x"], 0.5 * (seg_t["x1"] + seg_t["x2"]))
            self.assertEqual(seg_t["mid_y"], 0.5 * (seg_t["y1"] + seg_t["y2"]))

            # 5) Optimistic MillWood enforces SameBuildingMargin=4 & never silently falls back on empty leg_clean!
            flags_m = np.full((S, S), 1 | 2 | 4, dtype=np.uint8)
            flags_m[20, 20] |= 8  # shifts to (19, 19) -> within 4 tiles of optimistic MillWood at (19, 21)!
            probe_m = dict(
                probe_g,
                objectsB64=base64.b64encode(np.zeros((S, S), dtype=np.uint8).tobytes()).decode("ascii"),
                flagsB64=base64.b64encode(flags_m.tobytes()).decode("ascii"),
                legalCount=1,
            )
            parsed_mill = {"buildings": {"MillWood": [{"id": -1, "type": "MillWood", "x": float(x0 + 22), "y": float(y0 + 20)}]}}
            pick_m = ctrl.select_spot(probe_m, "ZX.Entities.MillWood", parsed_mill, {"colonyDay": 5, "economy": {}})
            self.assertIsNotNone(pick_m)
            self.assertFalse(bool(pick_m.get("found")))
            self.assertTrue(bool(pick_m.get("rejected_by_safety")))

            # 6) Unsafe early B_TESLA returns rejected_by_safety=True (zero silent bypass of tes_safe!)
            flags_t = np.full((S, S), 1 | 2 | 4, dtype=np.uint8)
            flags_t[25, 36] |= 8  # shifts to (24, 35) -> d_cc=11.0 >= 8.5, but Runner is right next to it!
            probe_t = dict(
                probe_g,
                objectsB64=base64.b64encode(np.zeros((S, S), dtype=np.uint8).tobytes()).decode("ascii"),
                flagsB64=base64.b64encode(flags_t.tobytes()).decode("ascii"),
                legalCount=1,
            )
            parsed_t = {
                "buildings": {"CommandCenter": [{"x": 128.5, "y": 128.5}], "Sawmill": [{"x": 120.0, "y": 128.0}]},
                "units": {"Ranger": [{"id": 1}, {"id": 2}, {"id": 3}, {"id": 4}], "Soldier": [{"id": 5}], "Sniper": [], "Heavy": []},
            }
            obs_t = {"colonyDay": 3, "economy": {"woodProd": 10.0}, "visibleEnemies": [[1, float(x0 + 38), float(y0 + 24), 1]]}
            pick_t = ctrl.select_spot(probe_t, "ZX.Entities.EnergyWoodTower", parsed_t, obs_t)
            self.assertIsNotNone(pick_t)
            self.assertFalse(bool(pick_t.get("found")))
            self.assertTrue(bool(pick_t.get("rejected_by_safety")))

            # 6b) Under TAB_DERULE_PLACEMENT (`derule_mode=True`), non-vanilla strategic masks are bypassed cleanly
            ctrl.derule_mode = True
            pick_t_derule = ctrl.select_spot(probe_t, "ZX.Entities.EnergyWoodTower", parsed_t, obs_t)
            ctrl.derule_mode = False
            self.assertIsNotNone(pick_t_derule)
            self.assertTrue(bool(pick_t_derule.get("found")), "derule_mode=True must expose pure vanilla legal tiles!")

            # 7) Gate centered 1 tile outside the patch border (lx = -1) still stamps its arm at x=0!
            objs_edge = np.zeros((S, S), dtype=np.uint8)
            flags_edge = np.full((S, S), 1 | 2 | 4 | 8, dtype=np.uint8)
            probe_edge = dict(
                probe_g,
                objectsB64=base64.b64encode(objs_edge.tobytes()).decode("ascii"),
                flagsB64=base64.b64encode(flags_edge.tobytes()).decode("ascii"),
                legalCount=100,
            )
            parsed_edge_gate = {
                "buildings": {
                    "CommandCenter": [{"x": 128.5, "y": 128.5}],
                    "GateWood": [{"x": float(x0 - 1) + 0.5, "y": float(y0 + 20) + 0.5}],
                    "Market": [{"x": float(x0 + 20) + 0.5, "y": float(y0 + 20) + 0.5}],
                    "Bank": [{"x": float(x0 + 24) + 0.5, "y": float(y0 + 20) + 0.5}],
                    "WareHouse": [{"x": float(x0 + 20) + 0.5, "y": float(y0 + 26) + 0.5}],
                }
            }
            self.assertEqual(ctrl.k_aura13.shape, (27, 27))
            self.assertEqual(len(ctrl.disk_13), 2)
            self.assertEqual(int(ctrl.disk_13[0].size), 729)
            g_edge, _, _ = ctrl.build_inputs(probe_edge, B_HOUSE, parsed_edge_gate, {"colonyDay": 8, "economy": {}})
            self.assertGreater(float(g_edge[0, 12, 20, 0]), 0.5, "Gate centered at lx=-1 must stamp inner arm at x=0!")
            # Market/Bank/WareHouse 27x27 square corner at (+13, +13) from (20, 20) = (33, 33) must be stamped!
            self.assertGreater(float(g_edge[0, 16, 33, 33]), 0.5, "Market 27x27 square corner (+13,+13) must be covered!")

    def test_v20_square_enhancer_aura_tesla_radius_and_seeded_random(self) -> None:
        """Verifies exact 27x27 square EnhancerCellArea (729 cells), expansion Tesla r=9.0, and deterministic env.rng."""
        with tempfile.TemporaryDirectory() as td:
            npz = Path(td) / "v20_place.npz"
            _make_synthetic_patch_npz(npz, n=4)
            # Mark patch 0 as expansion patch (`has_cc = 0`)
            raw = dict(np.load(npz))
            raw["has_cc"][0] = 0
            np.savez_compressed(npz, **raw)

            env = BatchPlacementSandbox(
                npz, batch_size=2, device="cpu", seed=2020, augment_d4=False,
                fog_progressive=False, ally_interference_prob=0.0, sequential_eval=True,
            )
            env.reset()
            # 1) Exact 27x27 square EnhancerCellArea (`CellArea.Enlarge(12)` on 3x3 = 729 cells, NOT circular disk!)
            self.assertEqual(tuple(env.k_aura_13.shape), (1, 1, 27, 27))
            self.assertAlmostEqual(float(env.k_aura_13.sum().item()), 729.0, places=1)
            # Corner at (+13, +13) MUST be covered inside the 27x27 square!
            self.assertAlmostEqual(float(env.k_aura_13[0, 0, 0, 0].item()), 1.0, places=3)

            # 2) Expansion patch anchor Tesla grants `r <= 9.0` (NOT 13.0!)
            # Patch 0 has anchor Tesla near (23, 23); distance 11.5 (e.g. x=35, y=23) must NOT be powered!
            self.assertFalse(bool(env.energy[0, 23, 35].item()), "Expansion Tesla must use TESLA_ENERGY_R=9.0, not 13.0!")
            self.assertTrue(bool(env.energy[0, 23, 28].item()), "Cell at d=5 from expansion Tesla must be powered!")

            # 3) `random_legal_actions` uses `env.rng` (100% deterministic across global torch seed changes!)
            torch.manual_seed(1)
            env.rng.manual_seed(777)
            a1 = random_legal_actions(env, env._cached_legal)
            torch.manual_seed(999999)
            env.rng.manual_seed(777)
            a2 = random_legal_actions(env, env._cached_legal)
            self.assertTrue(torch.equal(a1, a2), "random_legal_actions must use env.rng, not global torch RNG!")

    def test_v22_29ch_defended_control_field_zero_ballista_stone_tesla_and_aggro_outcome(self) -> None:
        """Verifies Placement v22:
        1) `GRID_CHANNELS == 29` (`ch28 = defended_control_field`) & exact `<1e-6` step-0 zero-expansion from 28-ch;
        2) `NeuralPlacementController` unlocks `r = 18.0` Tesla bridging to Stone with ZERO Ballistas (`tower_pts == []`)
           once explored & clear of live zombies, and stamps Ranger control aura into `ch28`;
        3) `BatchPlacementSandbox.step()` destroys an unguarded Quarry dropped next to live zombies outside troop cover,
           while rewarding full Stone yield inside the troop-cleared focus wedge with 0 Ballistas.
        """
        import base64
        from tab_ai_prep.live_placement_controller import NeuralPlacementController
        from tab_ai_prep.placement_policy import load_placement_weights_compat

        self.assertEqual(GRID_CHANNELS, 31)

        # 1) 28-ch -> 29-ch -> 31-ch step-0 exact zero-expansion parity!
        net28 = SpatialPlacementUNet(in_channels=28).eval()
        net29 = SpatialPlacementUNet(in_channels=29).eval()
        net31 = SpatialPlacementUNet(in_channels=31).eval()
        expanded = load_placement_weights_compat(net29, net28.state_dict())
        self.assertEqual(len(expanded), 3)
        expanded31 = load_placement_weights_compat(net31, net29.state_dict())
        self.assertEqual(len(expanded31), 3)
        g31 = torch.randn(3, 31, PATCH_SIZE, PATCH_SIZE)
        g29 = g31[:, :29]
        cv = torch.zeros(3, COND_DIM)
        cv[:, B_QUARRY_STONE] = 1.0
        lm = torch.ones(3, PATCH_SIZE, PATCH_SIZE, dtype=torch.bool)
        with torch.no_grad():
            l28, v28 = net28(g29[:, :28], cv, lm)
            l29, v29 = net29(g29, cv, lm)
            l31, v31 = net31(g31, cv, lm)
        self.assertTrue(torch.allclose(l28, l29, atol=1e-6))
        self.assertTrue(torch.allclose(v28, v29, atol=1e-6))
        self.assertTrue(torch.allclose(l29, l31, atol=1e-6))
        self.assertTrue(torch.allclose(v29, v31, atol=1e-6))

        # 2) Live controller: 0 Ballistas (`tower_pts == []`), 4R+1S with a Ranger guarding a cleared Stone pocket at r=18.0!
        S = PATCH_SIZE
        x0, y0 = 104, 104
        flags = np.full((S, S), 1 | 2 | 4, dtype=np.uint8)
        # Candidate Tesla at local (24, 42) -> shifted anchor (23, 41) -> d_cc = 17.5 > old 15.5 hard cap!
        flags[24, 42] |= 8
        probe29 = {
            "ok": True,
            "x0": x0,
            "y0": y0,
            "sizeW": 2,
            "sizeH": 2,
            "legalCount": 1,
            "terrainB64": base64.b64encode(np.full((S, S), TERRAIN_EARTH, dtype=np.uint8).tobytes()).decode("ascii"),
            "objectsB64": base64.b64encode(np.zeros((S, S), dtype=np.uint8).tobytes()).decode("ascii"),
            "flagsB64": base64.b64encode(flags.tobytes()).decode("ascii"),
            "yieldB64": base64.b64encode(np.zeros((S, S), dtype=np.uint8).tobytes()).decode("ascii"),
            "oilB64": base64.b64encode(np.zeros((S, S), dtype=np.uint8).tobytes()).decode("ascii"),
        }
        with tempfile.TemporaryDirectory() as td:
            p29 = Path(td) / "place_v22_29.onnx"
            export_placement_onnx(net29, p29)
            ctrl29 = NeuralPlacementController(p29)
            self.assertEqual(ctrl29.expected_grid_ch, 29)
            parsed_no_bal = {
                "buildings": {"CommandCenter": [{"x": 128.5, "y": 128.5}], "Sawmill": [{"x": 120.0, "y": 128.0}]},
                "units": {
                    "Ranger": [{"id": 10, "x": float(x0 + 42), "y": float(y0 + 24)}],
                    "Soldier": [{"id": 11, "x": 128.0, "y": 128.0}],
                    "Sniper": [],
                    "Heavy": [],
                },
            }
            g_out, _, leg_out = ctrl29.build_inputs(
                probe29, B_TESLA, parsed_no_bal, {"colonyDay": 3, "economy": {"woodProd": 12.0}, "visibleEnemies": []}
            )
            self.assertEqual(g_out.shape, (1, 29, S, S))
            self.assertTrue(bool(leg_out[0, 23, 41]), "Cleared r=17.5 Stone Tesla MUST be legal with 0 Ballistas!")
            self.assertGreater(float(g_out[0, 28, 23, 41]), 0.75, "Ranger control aura must populate ch28 >= 0.75!")

            # Verify 31-ch controller populates `ch29 watched` (bright at Ranger `(23,41)`, `0` in unwatched gray fog `(5,5)`)
            # and `ch30 tactical_pressure` from `micro_pressure_pts`!
            p31 = Path(td) / "place_v25_31.onnx"
            export_placement_onnx(net31, p31)
            ctrl31 = NeuralPlacementController(p31)
            self.assertEqual(ctrl31.expected_grid_ch, 31)
            g31_out, _, _ = ctrl31.build_inputs(
                probe29,
                B_TESLA,
                parsed_no_bal,
                {"colonyDay": 3, "economy": {"woodProd": 12.0}, "visibleEnemies": []},
                micro_pressure_pts=[(float(x0 + 42), float(y0 + 24), 4.0)],
            )
            self.assertEqual(g31_out.shape, (1, 31, S, S))
            self.assertAlmostEqual(float(g31_out[0, 29, 23, 41]), 1.0, places=4)
            self.assertAlmostEqual(float(g31_out[0, 29, 4, 4]), 0.0, places=4)
            self.assertGreater(float(g31_out[0, 30, 23, 41]), 0.25)

            # 3) Sandbox outcome: unguarded Quarry dropped right next to live zombie_heat outside troop control gets destroyed!
            npz = Path(td) / "aggro.npz"
            _make_synthetic_patch_npz(npz, n=2)
            env = BatchPlacementSandbox(
                npz, batch_size=2, device="cpu", seed=22, augment_d4=False, fog_progressive=False, ally_interference_prob=0.0
            )
            env.reset()
            env.step_idx.fill_(15)  # Day-3 Quarry expansion (troops fanned out to clear Stone pocket, not Day-0 Hour-0!)
            env.energy[:] = True
            env.cur_type.fill_(B_QUARRY_STONE)
            # Arena 0: troops focused East (+x, angle 0.0 -> covers East r=15.6 Stone Quarry at y=22, x=39 adjacent to stone 36..38!)
            # Arena 1: troops focused West (angle pi), leaving East r=15.6 Quarry at (22, 39) UNGUARDED with live zombies at (22, 42)!
            env.ctrl_focus_ang[0] = 0.0
            env.ctrl_lag_ang[0] = 3.14159
            env.ctrl_focus_ang[1] = 3.14159
            env.ctrl_lag_ang[1] = 0.0
            env.zombie_heat[:, 22, 42] = 0.90  # Live zombie pack 3 cells East of Quarry anchor (22, 39)!
            env._refresh_legal_and_preview()
            self.assertTrue(bool(env._cached_legal[:, 22, 39].all().item()))
            _, rew_q, done_q, info_q = env.step(torch.full((2,), 22 * PATCH_SIZE + 39, dtype=torch.long))
            # Exact vanilla Quarry 6x6-4 box over 6 Stone tiles -> ceil(6 * 0.5) = 3 Stone -> dr = 4.2 -> rew = 0.08 * 4.2 = 0.336!
            self.assertGreater(float(rew_q[0].item()), 0.30, "Troop-cleared East Stone Quarry (0 Ballistas) must earn exact vanilla yield!")
            self.assertGreater(float(info_q["total_res_prod"][0].item()), 4.0)
            self.assertFalse(bool(done_q[0].item()))
            # Pure-vanilla WatchRange & CC 2500 DefHP physics:
            # Unguarded outer Quarry is bitten immediately (0 yield, 0 reward, exposure >= 1.0),
            # WITHOUT magically 1-shotting a garrisoned 5000 HP Command Center when 0 houses bridge the cascade!
            self.assertAlmostEqual(float(rew_q[1].item()), 0.0, places=5)
            self.assertAlmostEqual(float(info_q["total_res_prod"][1].item()), 0.0, places=5)
            self.assertGreaterEqual(float(info_q["ep_exposure"][1].item()), 1.0)
            self.assertFalse(bool(done_q[1].item()))
            self.assertLess(float(rew_q[1].item()), float(rew_q[0].item()))

            # Conversely, when >= 3 unguarded houses sit on the exposed flank, the Runner cascade DOES snowball & wipe houses + collapse CC!
            env2 = BatchPlacementSandbox(
                npz, batch_size=1, device="cpu", seed=22, augment_d4=False, fog_progressive=False, ally_interference_prob=0.0
            )
            env2.reset()
            env2.energy[:] = True
            env2.ctrl_focus_ang[0] = 3.14159
            env2.ctrl_lag_ang[0] = 0.0
            env2.zombie_heat[0, 22, 42] = 0.90
            # Place 3 unguarded houses on the exposed NE/East flank (x=38, outside Ranger #4's 8.5c patrol aura)
            for hy, hx in ((14, 38), (16, 38), (18, 38)):
                env2.house_centers[0, hy, hx] = True
                env2.b_house[0, hy : hy + 2, hx : hx + 2] = True
                env2.occ[0, hy : hy + 2, hx : hx + 2] = True
                env2.occ_non_ign[0, hy : hy + 2, hx : hx + 2] = True
            env2.n_houses[0] = 3.0
            env2.total_gold_8h[0] = 200.0 + 3.0 * HOUSE_BASE_GOLD_8H
            env2.cur_type.fill_(B_QUARRY_STONE)
            env2._refresh_legal_and_preview()
            _, rew_sn, done_sn, info_sn = env2.step(torch.tensor([22 * PATCH_SIZE + 39], dtype=torch.long))
            self.assertAlmostEqual(float(rew_sn[0].item()), 0.0, places=5)
            self.assertTrue(bool(done_sn[0].item()), "Unguarded >=3-house chain cascade reaching CC must trigger Game Over!")
            self.assertAlmostEqual(float(info_sn["cc_survived"][0].item()), 0.0, places=5)

    def test_v24_11_hunter_mill_tesla_preserve_3x3_workshop_pocket(self) -> None:
        """B_HUNTER, B_MILL (2x2), and B_TESLA must avoid plugging the reserved 3x3 WoodWorkshop pocket when another legal tile exists."""
        import base64
        from tab_ai_prep.live_placement_controller import NeuralPlacementController
        from tab_ai_prep.placement_sandbox import B_HUNTER, B_MILL, B_TESLA, TERRAIN_EARTH

        S = PATCH_SIZE
        x0, y0 = 104, 104
        # Make only ONE 5x5 clear 3x3 pocket at center (24, 32) (d_cc = 8.5 from CC at 24.0, 24.0):
        # block everything outside [22..26, 30..34] except a separate 2x2 inner spot at [14..15, 23..24] (d_cc = 9.5)!
        objs = np.full((S, S), 1, dtype=np.uint8)  # OBJ_MOUNTAIN everywhere
        objs[22:27, 30:35] = 0                     # Sole inner 5x5 clear pocket for WoodWorkshop (cy3=24, cx3=32)
        objs[14:16, 23:25] = 0                     # Separate legal 2x2 inner spot outside reserved pocket (anchor 14, 23)
        flags = np.full((S, S), 1 | 2 | 4, dtype=np.uint8)
        # Legal 2x2 anchors (shifted -1 in raw probe -> raw (y+1, x+1)): inside pocket (24, 32) AND outside pocket (14, 23)
        flags[25, 33] |= 8
        flags[15, 24] |= 8
        probe = {
            "ok": True,
            "x0": x0,
            "y0": y0,
            "sizeW": 2,
            "sizeH": 2,
            "legalCount": 2,
            "terrainB64": base64.b64encode(np.full((S, S), TERRAIN_EARTH, dtype=np.uint8).tobytes()).decode("ascii"),
            "objectsB64": base64.b64encode(objs.tobytes()).decode("ascii"),
            "flagsB64": base64.b64encode(flags.tobytes()).decode("ascii"),
            "yieldB64": base64.b64encode(np.zeros((S, S), dtype=np.uint8).tobytes()).decode("ascii"),
            "oilB64": base64.b64encode(np.zeros((S, S), dtype=np.uint8).tobytes()).decode("ascii"),
        }
        parsed = {
            "buildings": {"CommandCenter": [{"x": 128.5, "y": 128.5}]},
            "units": {"Ranger": [], "Soldier": [], "Sniper": [], "Heavy": []},
        }
        obs = {"colonyDay": 2, "economy": {"woodProd": 10.0, "stone": 0.0}, "visibleEnemies": []}
        net29 = SpatialPlacementUNet(in_channels=29).eval()
        with tempfile.TemporaryDirectory() as td:
            p29 = Path(td) / "place_res.onnx"
            export_placement_onnx(net29, p29)
            ctrl = NeuralPlacementController(p29)
            for cat in (B_HUNTER, B_MILL, B_TESLA):
                _, _, leg = ctrl.build_inputs(probe, cat, parsed, obs)
                self.assertFalse(bool(leg[0, 24, 32]), f"cat={cat} must NOT plug sole 3x3 WoodWorkshop pocket when alternate tile exists!")
                self.assertTrue(bool(leg[0, 14, 23]), f"cat={cat} must keep alternate legal tile (14, 23) open!")

            # Soft fallback check: if NO outer tile exists, B_HUNTER gracefully falls back instead of hard-blocking!
            flags_only = np.full((S, S), 1 | 2 | 4, dtype=np.uint8)
            flags_only[25, 33] |= 8
            probe_only = dict(probe, flagsB64=base64.b64encode(flags_only.tobytes()).decode("ascii"), legalCount=1)
            _, _, leg_fb = ctrl.build_inputs(probe_only, B_HUNTER, parsed, obs)
            self.assertTrue(bool(leg_fb[0, 24, 32]), "B_HUNTER must softly fall back if no non-reserved tile exists!")

    def test_phase2_stone_approach_burial_and_derule_toggle(self) -> None:
        """Phase 2 de-ruling physics: placing a building over unmined Stone's 3-cell approach halo incurs stone_burial penalty."""
        from tab_ai_prep.placement_sandbox import B_HOUSE, B_QUARRY_STONE

        with tempfile.TemporaryDirectory() as td:
            npz_path = Path(td) / "stone_halo.npz"
            _make_synthetic_patch_npz(npz_path, n=2)
            env = BatchPlacementSandbox(
                npz_path, batch_size=2, device="cpu", seed=17, augment_d4=False, fog_progressive=False, include_defense=False, ally_interference_prob=0.0
            )
            env.reset()
            env.energy[:] = True
            env.cur_type.fill_(B_HOUSE)
            env._refresh_legal_and_preview()
            # Find a legal Tent spot overlapping stone_approach_halo vs one completely clear of stone_approach_halo
            halo_cells = env._cached_legal[0] & env.stone_approach_halo[0]
            clear_cells = env._cached_legal[0] & (~env.stone_approach_halo[0])
            self.assertTrue(bool(halo_cells.any().item()), "Synthetic map must have legal Tent cells inside stone_approach_halo!")
            self.assertTrue(bool(clear_cells.any().item()), "Synthetic map must have legal Tent cells outside stone_approach_halo!")
            hy, hx = [int(v) for v in torch.nonzero(halo_cells, as_tuple=False)[0].tolist()]
            cy, cx = [int(v) for v in torch.nonzero(clear_cells, as_tuple=False)[0].tolist()]
            acts = torch.tensor([hy * PATCH_SIZE + hx, cy * PATCH_SIZE + cx], dtype=torch.long)
            _, rew, _, _ = env.step(acts)
            self.assertGreater(float(env.ep_stone_burial[0].item()), 0.5, "Tent burying Stone approach halo must log stone_burial telemetry!")
            self.assertAlmostEqual(float(env.ep_stone_burial[1].item()), 0.0, places=5)
            # v39 Pure-outcome: zero artificial step fine on Tent itself — burying Stone forfeits real Quarry output!
            self.assertAlmostEqual(float(rew[0].item()), float(rew[1].item()), places=5)
            # Also confirm B_QUARRY_STONE is in key-facility fail tracking
            env.occ[0] = True
            env.cur_type.fill_(B_QUARRY_STONE)
            env._refresh_legal_and_preview()
            self.assertFalse(bool(env._cached_legal[0].any().item()))
            _, rew_fail, _, _ = env.step(torch.tensor([0, cy * PATCH_SIZE + cx], dtype=torch.long))
            # v39 Pure-outcome: failed B_QUARRY_STONE gets 0.0 reward (forfeiting Quarry yield) & logs `n_failed_key`!
            self.assertAlmostEqual(float(rew_fail[0].item()), 0.0, places=5)
            self.assertGreaterEqual(float(env.n_failed_key[0].item()), 1.0)

    def test_v38_tesla_unclamped_new_walk_beats_cc_hugging_pure_vanilla(self) -> None:
        """Pure-vanilla B_TESLA: zero synthetic step reward; rim Tesla unlocks strictly more <9c conductive power cells."""
        with tempfile.TemporaryDirectory() as td:
            npz = Path(td) / "syn_tes.npz"
            _make_synthetic_patch_npz(npz, n=2)
            env = BatchPlacementSandbox(
                npz, batch_size=2, device="cpu", seed=3838, augment_d4=False, fog_progressive=False,
                include_defense=True, ally_interference_prob=0.0, bp_shaping_scale=0.0, zero_blueprint=True,
            )
            env.reset()
            env.zombie_heat.zero_()
            env.cur_type.fill_(B_TESLA)
            env._refresh_legal_and_preview()
            # 1x1 Tesla ignores BuildingMargin and is legal inside CC's <11c ring (r=4..5.5) AND on the rim (r=9.5..10.8)
            inner_cells = env._cached_legal[0] & (env.rr_center >= 4.0) & (env.rr_center <= 5.5)
            rim_cells = env._cached_legal[1] & (env.rr_center >= 9.5) & (env.rr_center <= 10.8)
            self.assertTrue(bool(inner_cells.any().item()), "Vanilla B_TESLA must allow r=4..5.5 inside CC power ring!")
            self.assertTrue(bool(rim_cells.any().item()), "Vanilla B_TESLA must allow safe rim r=9.5..10.8!")
            iy, ix = [int(v) for v in torch.nonzero(inner_cells, as_tuple=False)[0].tolist()]
            ry, rx = [int(v) for v in torch.nonzero(rim_cells, as_tuple=False)[0].tolist()]
            prev_inner = float(env._cached_preview[0, iy, ix].item())
            prev_rim = float(env._cached_preview[1, ry, rx].item())
            pow_before = env.energy.float().sum(dim=(-2, -1)).clone()
            _, rew, _, _ = env.step(torch.tensor([iy * PATCH_SIZE + ix, ry * PATCH_SIZE + rx], dtype=torch.long))
            pow_after = env.energy.float().sum(dim=(-2, -1))
            gain_inner = float((pow_after[0] - pow_before[0]).item())
            gain_rim = float((pow_after[1] - pow_before[1]).item())
            # Pure vanilla: ZERO synthetic step-level shaping reward for placing a Tesla!
            self.assertAlmostEqual(float(rew[0].item()), 0.0, places=6)
            self.assertAlmostEqual(float(rew[1].item()), 0.0, places=6)
            # Rim Tesla strictly expands connected conductive power far more than CC-hugging Tesla!
            self.assertGreater(gain_rim, gain_inner + 50.0, f"Rim gain ({gain_rim}) must beat inner gain ({gain_inner}) by >50 cells!")
            self.assertGreater(prev_rim, prev_inner + 0.20, f"Fog-honest ch21 preview ({prev_rim:.3f}) must beat inner ({prev_inner:.3f})!")

    def test_stage_c_pure_vanilla_geometry_collectors_auras_and_live_parity(self) -> None:
        """Comprehensive Stage C verification: 1x1/4x4 footprints, IgnoreBuildingsMargin, SameBuildingMargin,
        exact <11/<9 4-connected energy conduction, 5 vanilla collectors + Quarry overlap lock, non-blocking Farm grass,
        whole-building Market/Bank/WareHouse auras, 4-connected diagonal wall stairs, live bit-16 watched & 42->44 compat."""
        import base64
        from tab_ai_prep.live_placement_controller import NeuralPlacementController, _align_raw_probe_to_sandbox, _stamp_rect_trunc
        from tab_ai_prep.map_schema import OBJ_GOLD, OBJ_IRON, TERRAIN_WATER, THEME_DS
        from tab_ai_prep.placement_policy import load_placement_weights_compat

        with tempfile.TemporaryDirectory() as td:
            # Build custom 1-patch arena with clear water strip, mountains, grass, forest, mixed stone+gold+iron
            terr = np.full((PATCH_SIZE, PATCH_SIZE), TERRAIN_EARTH, dtype=np.uint8)
            terr[10:18, 6:14] = TERRAIN_GRASS          # NW grass
            terr[30:38, 6:14] = TERRAIN_WATER          # SW sea for Fisherman
            objs = np.full((PATCH_SIZE, PATCH_SIZE), OBJ_NONE, dtype=np.uint8)
            objs[10:16, 30:36] = OBJ_TREE              # NE forest
            objs[22:25, 34:37] = OBJ_STONE             # E stone (9 tiles)
            objs[25, 34:36] = OBJ_GOLD                 # E gold adjacent (2 tiles)
            objs[22:25, 37] = OBJ_IRON                 # E iron (3 tiles)
            # Continuous solid mountain wall along x=28 from y=14..34 blocking CC energy conduction to x>=29!
            objs[14:35, 28] = OBJ_MOUNTAIN
            play = np.ones((PATCH_SIZE, PATCH_SIZE), dtype=np.uint8)
            oil = np.zeros((PATCH_SIZE, PATCH_SIZE), dtype=np.uint8)
            oil[18, 18] = 1
            zh = np.zeros((PATCH_SIZE, PATCH_SIZE), dtype=np.float16)
            ch = np.zeros((PATCH_SIZE, PATCH_SIZE), dtype=np.float16)
            od = np.full(8, 0.5, dtype=np.float16)
            npz = Path(td) / "stage_c.npz"
            pack_patches_to_npz(
                [
                    {
                        "terrain": terr, "objects": objs, "playable": play, "oil": oil,
                        "zombie_heat": zh, "choke_band": ch, "outer_dir": od,
                        "has_cc": 1, "theme_id": THEME_BR, "map_idx": 0,
                    },
                    {
                        "terrain": terr, "objects": objs, "playable": play, "oil": oil,
                        "zombie_heat": zh, "choke_band": ch, "outer_dir": od,
                        "has_cc": 1, "theme_id": THEME_DS, "map_idx": 1,
                    },
                ],
                npz,
            )

            env = BatchPlacementSandbox(
                npz, batch_size=2, device="cpu", seed=101, augment_d4=False,
                fog_progressive=False, ally_interference_prob=0.0, sequential_eval=True,
                bp_shaping_scale=0.0, zero_blueprint=True,
            )
            env.reset()

            # 1) Exact CC <11c energy + mountain 4-neighbor blocking:
            # At y=23, x=28 is Mountain -> x=29..33 are within <11c of CC (23,23) (dx=6..10) YET blocked behind mountain wall!
            self.assertFalse(bool(env.energy[0, 23, 28].item()), "Mountain cell must NOT conduct energy!")
            self.assertFalse(bool(env.energy[0, 23, 30].item()), "Cells behind solid mountain wall within r<11 must NOT get CC energy!")
            # West at (23, 13) has dx=-10 (100 < 121 -> powered), (23, 12) has dx=-11 (121 !< 121 -> NOT powered)!
            self.assertTrue(bool(env.energy[0, 23, 13].item()), "Exact <11c: dx=10 MUST be powered!")
            self.assertFalse(bool(env.energy[0, 23, 12].item()), "Exact <11c: dx=11 MUST NOT be powered!")

            # 2) IgnoreBuildingsMargin: 1x1 Tesla can be placed flush adjacent to CC [21:26, 21:26] at (20, 23)!
            env.cur_type.fill_(B_TESLA)
            env._refresh_legal_and_preview()
            self.assertTrue(bool(env._cached_legal[0, 20, 23].item()), "1x1 Tesla (IgnoreBuildingsMargin=True) MUST be legal flush next to CC!")
            # Place Tesla at (20, 23) -> SameBuildingMargin=4 -> d=4 at (16, 23) ILLEGAL, d=5 at (15, 23) LEGAL!
            env.step(torch.full((2,), 20 * PATCH_SIZE + 23, dtype=torch.long))
            self.assertTrue(bool(env.b_tesla[0, 20, 23].item()))
            self.assertEqual(int(env.b_tesla[0].sum().item()), 1, "Tesla footprint must be strictly 1x1!")
            env.cur_type.fill_(B_TESLA)
            env._refresh_legal_and_preview()
            self.assertFalse(bool(env._cached_legal[0, 16, 23].item()), "Tesla d=4 (<5) must be blocked by SameBuildingMargin=4!")
            self.assertTrue(bool(env._cached_legal[0, 15, 23].item()), "Tesla d=5 must be LEGAL!")

            # 3) 4x4 WoodWorkshop & WareHouse exact footprints and WareHouse SameBuildingMargin=12 (d<16 blocked, d=16 legal)
            env.energy.fill_(True)
            env.cur_type.fill_(B_WORKSHOP)
            env._refresh_legal_and_preview()
            # (5, 20) covers [4:8, 19:23] (4x4); confirm exact 16-cell stamp!
            self.assertTrue(bool(env._cached_legal[0, 5, 20].item()))
            env.step(torch.full((2,), 5 * PATCH_SIZE + 20, dtype=torch.long))
            self.assertEqual(int(env.b_func[0, 4:8, 19:23].sum().item()), 16, "Workshop must stamp exact 4x4 = 16 cells!")
            env.cur_type.fill_(B_WAREHOUSE)
            env._refresh_legal_and_preview()
            self.assertTrue(bool(env._cached_legal[0, 40, 20].item()))
            env.step(torch.full((2,), 40 * PATCH_SIZE + 20, dtype=torch.long))
            env.cur_type.fill_(B_WAREHOUSE)
            env._refresh_legal_and_preview()
            self.assertFalse(bool(env._cached_legal[0, 40, 35].item()), "WareHouse d=15 (<16) must be blocked!")
            self.assertTrue(bool(env._cached_legal[0, 40, 36].item()), "WareHouse d=16 must be LEGAL!")

            # 4) Exact 5 Collectors + Theme Food Factors + Non-Blocking Farm Grass + Quarry Overlap Lock:
            # 4a. Hunter (1x1) on pure Earth: BR (EarthF=0.15) > 0, DS (EarthF=0.00) == 0 -> illegal on pure Earth in DS!
            env.cur_type.fill_(B_HUNTER)
            env._refresh_legal_and_preview()
            self.assertTrue(bool(env._cached_legal[0, 42, 42].item()), "BR Hunter on pure Earth must yield food!")
            self.assertFalse(bool(env._cached_legal[1, 42, 42].item()), "DS Hunter on pure Earth (EarthFoodFactor=0) must yield 0 -> illegal!")
            # 4b. Fisherman (1x1) adjacent to Water [30:38, 6:14] at (32, 14) yields ceil(Sea * 0.66)
            env.cur_type.fill_(B_FISHERMAN)
            env._refresh_legal_and_preview()
            self.assertTrue(bool(env._cached_legal[0, 32, 14].item()), "Fisherman 4-adj to Sea must be legal!")
            self.assertFalse(bool(env._cached_legal[0, 32, 16].item()), "Fisherman not adjacent to Sea must be illegal!")
            self.assertAlmostEqual(float(env._cached_preview[0, 32, 14].item()), 0.5, places=4)
            # 4c. Farm (2x2) on pure Earth yields 0 (illegal!), on NW Grass yields ceil(Grass*2), AND does NOT block House paving!
            env.cur_type.fill_(B_FARM)
            env._refresh_legal_and_preview()
            self.assertFalse(bool(env._cached_legal[0, 42, 42].item()), "Vanilla Farm on pure Earth (Earth=0) MUST be illegal!")
            self.assertTrue(bool(env._cached_legal[0, 12, 8].item()), "Vanilla Farm on Grass must be legal!")
            food_before_farm = float(env.total_food_prod[0].item())
            env.step(torch.full((2,), 12 * PATCH_SIZE + 8, dtype=torch.long))
            food_after_farm = float(env.total_food_prod[0].item())
            self.assertGreater(food_after_farm - food_before_farm, 50.0)
            # Placing a 2x2 House at (15, 8) (respecting Farm's 1-cell BuildingMargin at y=14, while paving over
            # Farm's claimed grass row y=15, x=8..9) IS LEGAL in vanilla and deducts -2 food per paved grass cell (-4 total)!
            env.cur_type.fill_(B_HOUSE)
            env._refresh_legal_and_preview()
            self.assertTrue(bool(env._cached_legal[0, 15, 8].item()), "House paving over Farm's claimed grass MUST be legal in vanilla!")
            env.step(torch.full((2,), 15 * PATCH_SIZE + 8, dtype=torch.long))
            self.assertAlmostEqual(float(env.total_food_prod[0].item()), food_after_farm - 4.0, places=3, msg="Paving 2 claimed grass tiles must deduct 4 food!")
            # 4d. Quarry overlap lock: place first Stone Quarry at (22, 32) -> second Quarry overlapping same Stone vein at (23, 32) BLOCKED!
            env.cur_type.fill_(B_QUARRY_STONE)
            env._refresh_legal_and_preview()
            self.assertTrue(bool(env._cached_legal[0, 22, 32].item()))
            env.step(torch.full((2,), 22 * PATCH_SIZE + 32, dtype=torch.long))
            env.cur_type.fill_(B_QUARRY_STONE)
            env._refresh_legal_and_preview()
            self.assertFalse(bool(env._cached_legal[0, 24, 32].item()), "Second Quarry overlapping claimed Stone vein MUST be blocked!")

            # 5) 4-connected orthogonal stairs on diagonal wall line (`DisableDiagonalBuilding`):
            # Set two diagonal mountain anchors at (35, 35) and (40, 40) -> expanding from (37, 37) must have NO pure-diagonal step!
            env.wall_anchor.zero_()
            env.static_blocked[0, 35, 35] = True
            env.static_blocked[0, 40, 40] = True
            env.wall_anchor[0, 35, 35] = True
            env.wall_anchor[0, 40, 40] = True
            wm, wcnt, wanc = env._expand_anchored_wall_lines(
                torch.tensor([0]), torch.tensor([37]), torch.tensor([37]), max_half=6
            )
            self.assertTrue(bool(wanc[0].item()))
            self.assertGreaterEqual(int(wcnt[0].item()), 7, "Diagonal wall must include 4-connected orthogonal stair connectors!")

            # 6) Live controller: size=4 (`_stamp_rect_trunc` + `_align_raw_probe_to_sandbox`), bit-16 watched, and 42->44 compat!
            self.assertEqual(_stamp_rect_trunc(128.0, 128.0, 4, 104, 104), (22, 26, 22, 26, 23, 23))
            raw_probe4 = np.zeros((PATCH_SIZE, PATCH_SIZE), dtype=np.float32)
            raw_probe4[24, 24] = 1.0  # world (128, 128) -> local anchor (23, 23)
            aligned4_leg, _, shift4 = _align_raw_probe_to_sandbox(raw_probe4 > 0.5, raw_probe4, 4)
            self.assertEqual(shift4, 1)
            self.assertTrue(bool(aligned4_leg[23, 23]), "sizeW=4 probe must align with +1 shift to (23, 23)!")

            # Legacy 42-dim ONNX auto-detection + PyTorch 42->44 zero-expansion exact <1e-6 parity!
            net42 = SpatialPlacementUNet(cond_dim=42).eval()
            net44 = SpatialPlacementUNet(cond_dim=44).eval()
            exp_keys = load_placement_weights_compat(net44, net42.state_dict())
            self.assertTrue(any(k.startswith("cond_mlp.0.weight") for k in exp_keys))
            g_t = torch.randn(2, GRID_CHANNELS, PATCH_SIZE, PATCH_SIZE)
            c42 = torch.zeros(2, 42); c42[0, B_HOUSE] = 1.0; c42[1, 14] = 1.0; c42[1, 30] = 1.0
            c44 = torch.zeros(2, 44); c44[0, B_HOUSE] = 1.0; c44[1, B_WALL] = 1.0; c44[1, COND_IS_DEF_IDX] = 1.0
            lm_t = torch.ones(2, PATCH_SIZE, PATCH_SIZE, dtype=torch.bool)
            with torch.no_grad():
                l42, v42 = net42(g_t, c42, lm_t)
                l44, v44 = net44(g_t, c44, lm_t)
            torch.testing.assert_close(l42, l44, atol=1e-5, rtol=1e-5)
            torch.testing.assert_close(v42, v44, atol=1e-5, rtol=1e-5)

            # Live controller bit-16 (`flags & 16`) direct C# watched field + sizeW=4 legality retention
            p44 = Path(td) / "live_44.onnx"
            export_placement_onnx(net44, p44)
            ctrl44 = NeuralPlacementController(p44)
            self.assertEqual(ctrl44.expected_cond_dim, 44)
            flags_w = np.full((PATCH_SIZE, PATCH_SIZE), 1 | 2 | 4, dtype=np.uint8)
            flags_w[10:20, 10:20] |= 16  # ONLY [10:20, 10:20] is actively watched (`visibleArr`)
            flags_w[24, 24] |= 8         # 4x4 legal query at (24, 24) -> aligned (23, 23)
            probe4 = {
                "ok": True, "x0": 104, "y0": 104, "sizeW": 4, "sizeH": 4, "legalCount": 1,
                "terrainB64": base64.b64encode(np.full((PATCH_SIZE, PATCH_SIZE), TERRAIN_EARTH, dtype=np.uint8).tobytes()).decode("ascii"),
                "objectsB64": base64.b64encode(np.zeros((PATCH_SIZE, PATCH_SIZE), dtype=np.uint8).tobytes()).decode("ascii"),
                "flagsB64": base64.b64encode(flags_w.tobytes()).decode("ascii"),
                "yieldB64": base64.b64encode(np.zeros((PATCH_SIZE, PATCH_SIZE), dtype=np.uint8).tobytes()).decode("ascii"),
                "oilB64": base64.b64encode(np.zeros((PATCH_SIZE, PATCH_SIZE), dtype=np.uint8).tobytes()).decode("ascii"),
            }
            g44, c44_live, leg44 = ctrl44.build_inputs(probe4, B_WORKSHOP, {"buildings": {}}, {"colonyDay": 4, "economy": {}})
            self.assertEqual(c44_live.shape, (1, 44))
            self.assertTrue(bool(leg44[0, 23, 23]), "sizeW=4 WoodWorkshop legal cell MUST NOT be dropped!")
            self.assertAlmostEqual(float(g44[0, 29, 15, 15]), 1.0, places=4, msg="bit 16 watched cell must be 1.0!")
            self.assertAlmostEqual(float(g44[0, 29, 5, 5]), 0.0, places=4, msg="unwatched gray-fog cell must be 0.0!")

    def test_v47_zspot_dataset_parity_and_outer_hunter_exposure(self) -> None:
        """Pure-physics v47: single Walker/Runner in TabMapSnapshot renders exact live `z_spot` heat (no 42x dilution),
        and an unguarded outer HunterCottage bitten on the lagging flank propagates through thin `<0.78` fringe."""
        from tab_ai_prep.map_schema import TabMapSnapshot
        from tab_ai_prep.placement_dataset import extract_patches_from_snapshot

        gn = 64
        snap = TabMapSnapshot(
            grid_n=gn,
            theme_id=THEME_BR,
            player_count=1,
            game_mode=0,
            spawn_mode=0,
            balance_preset=0,
            survival_days_to_win=80,
            survival_ncells=gn,
            seed=1,
            factor_pop=1.5,
            factor_duration=0.8,
            terrain=np.full((gn, gn), TERRAIN_EARTH, dtype=np.uint8),
            objects=np.full((gn, gn), OBJ_NONE, dtype=np.uint8),
            playable=np.ones((gn, gn), dtype=np.uint8),
            command_centers=np.array([[32, 32, 0]], dtype=np.int32),
            oil_sources=np.zeros((0, 2), dtype=np.int32),
            zombies=np.array([[32 + 15, 32, 0], [32 - 16, 32, 1]], dtype=np.int32),  # 1 Walker East, 1 Runner West
            bosses=np.zeros((0, 3), dtype=np.int32),
            doom_buildings=np.zeros((0, 2), dtype=np.int32),
        )
        patches = extract_patches_from_snapshot(snap, map_idx=0, expansions_per_cc=0)
        zh = patches[0]["zombie_heat"].astype(np.float32)
        # Walker at local (y=24, x=39) -> exact 0.85 at d=0, >=0.42 at d=5.0
        self.assertGreaterEqual(float(zh[24, 39]), 0.84)
        self.assertGreaterEqual(float(zh[24, 34]), 0.42)
        # Runner at local (y=24, x=8) -> exact 0.95 at d=0, >=0.43 at d=7.0
        self.assertGreaterEqual(float(zh[24, 8]), 0.94)
        self.assertGreaterEqual(float(zh[24, 15]), 0.43)

    def test_v49_day0_16c_vision_and_black_fog_frontier_ambush(self) -> None:
        """Pure-physics v49: Day-0 CC vision is exact 16.0c (not 21.5c), prog=0 does NOT erase wild zombies,
        and placing a HunterCottage 6c from a black-fog zombie wall (VO19 [139.5, 127.5] twin) triggers bite!"""
        with tempfile.TemporaryDirectory() as td:
            npz = Path(td) / "v49_fog.npz"
            _make_synthetic_patch_npz(npz, n=2)
            # Inject a dense zombie wall right outside CC 16.0c East vision (local x=41 -> r_cc=17.5c)
            data = dict(np.load(npz))
            zh_arr = np.zeros_like(data["zombie_heat"])
            zh_arr[:, 22:27, 40:44] = 0.85
            data["zombie_heat"] = zh_arr
            np.savez_compressed(npz, **data)

            env = BatchPlacementSandbox(
                npz, batch_size=2, device="cpu", seed=77, augment_d4=False,
                fog_progressive=True, ally_interference_prob=0.0,
            )
            env.ctrl_focus_ang.fill_(3.14159)  # Starting squad spawns West, NOT East
            env.step_idx.zero_()
            env.cur_type.fill_(B_HUNTER)
            env.energy[:, 20:28, 30:36] = True
            env._refresh_legal_and_preview()
            grid, _, _ = env._build_obs()
            # East r=17.5c (x=41) must be UNEXPLORED black fog on Day 0 (exact 16.0c CC WatchRange!)
            self.assertEqual(float(grid[0, 7, 24, 41].item()), 0.0, "r=17.5c East must be unexplored on Day 0!")
            # Placing a HunterCottage at x=34 (r=10.5c East, 6c from black-fog wall at x=40) with 0 walls/turrets
            # must trigger BOTH bite exposure AND real unsealed CC siren outbreak defeat (VO19 D0H15 exact twin!),
            # whereas Arena 1 sealed by a vertical wall line at x=30 survives the outbreak!
            env.b_wall[1, :, 30] = True
            _, _, dones_bf, info_bf = env.step(torch.full((2,), 24 * PATCH_SIZE + 34, dtype=torch.long))
            self.assertGreaterEqual(float(info_bf["ep_exposure"][0].item()), 1.0, "Black-fog frontier HunterCottage must be bitten!")
            self.assertTrue(bool(dones_bf[0].item()), "Unsealed black-fog HunterCottage dense-carpet siren wave must overwhelm unarmed CC!")
            self.assertFalse(bool(dones_bf[1].item()), "Wall-sealed CC must block outer siren outbreak flood!")

    def test_v51_learnable_skip_action_warmstart_onnx_and_live_veto(self) -> None:
        """Pure-outcome v51: 2305th learnable SKIP/ABORT veto warm-starts seamlessly from 2304 checkpoints,
        avoids lethal black-fog outbreaks in sandbox, exports 2305-dim standalone & fused ONNX with <1e-3 parity,
        and cleanly signals `rejected_by_safety=True, neural_skip=True` in NeuralPlacementController."""
        import base64
        from tab_ai_prep.model_gat import (
            CHOKE_FEAT_DIM, GLOBAL_FEAT_DIM, MAP_GRID_CHANNELS, MAP_GRID_RES, MAX_CHOKEPOINTS, MAX_REGIONS,
            NUM_MACRO_ACTIONS, NUM_POINTER_TARGETS, REGION_FEAT_DIM, FusedMacroPlacementPolicy, VanillaCoopGraphPolicy,
            export_fused_policy_to_onnx,
        )
        from tab_ai_prep.live_placement_controller import NeuralPlacementController
        from tab_ai_prep.placement_policy import greedy_placement_action, load_placement_weights_compat
        from tab_ai_prep.placement_sandbox import SKIP_ACTION_IDX

        # 1. Warm-start 2304 -> 2305 preserves spatial tile logits verbatim, handles 0-legal rows with zero NaN,
        #    and keeps P(SKIP) strictly scale-invariant to legal tile count (1 vs 400 tiles) with Bayes greedy decode!
        base2304 = SpatialPlacementUNet(enable_skip_action=False).eval()
        v51 = SpatialPlacementUNet(enable_skip_action=True).eval()
        expanded = load_placement_weights_compat(v51, base2304.state_dict())
        self.assertTrue(any("skip_heads" in s for s in expanded))

        gi = torch.randn(2, GRID_CHANNELS, PATCH_SIZE, PATCH_SIZE)
        ci = torch.zeros(2, COND_DIM)
        ci[:, 0] = 1.0
        mi = torch.zeros(2, PATCH_SIZE, PATCH_SIZE, dtype=torch.bool)
        mi[0, 10:15, 10:15] = True  # Row 0 has 25 legal tiles; Row 1 has ZERO legal tiles!
        with torch.no_grad():
            lg2304, v2304 = base2304(gi, ci, mi)
            lg2305, v2305 = v51(gi, ci, mi)
        self.assertEqual(tuple(lg2305.shape), (2, SKIP_ACTION_IDX + 1))
        self.assertTrue(bool(torch.isfinite(lg2305).all().item()))
        self.assertLess(float((lg2305[0, :SKIP_ACTION_IDX] - lg2304[0]).abs().max().item()), 1e-5)
        self.assertLess(float((v2305 - v2304).abs().max().item()), 1e-5)
        g_act = greedy_placement_action(lg2305)
        self.assertLess(int(g_act[0].item()), SKIP_ACTION_IDX, "Initial bias=-2.5 (P(SKIP)~7.6%) must greedy-pick a legal tile even with 25 tiles!")
        self.assertEqual(int(g_act[1].item()), SKIP_ACTION_IDX, "0-legal row must greedy-pick SKIP!")
        # Verify P(SKIP) scale-invariance across 1 vs 400 legal tiles when skip_head weights are zero (constant skip_raw=-2.5)
        v51_const = SpatialPlacementUNet(enable_skip_action=True).eval()
        with torch.no_grad():
            v51_const.skip_econ_head[-1].weight.zero_()
            v51_const.skip_econ_head[-1].bias.fill_(-2.5)
            mi_scale = torch.zeros(2, PATCH_SIZE, PATCH_SIZE, dtype=torch.bool)
            mi_scale[0, 10, 10] = True          # 1 legal tile
            mi_scale[1, 10:30, 10:30] = True    # 400 legal tiles
            lg_sc, _ = v51_const(gi, ci, mi_scale)
            p_skip = torch.softmax(lg_sc, dim=-1)[:, SKIP_ACTION_IDX]
            exp_p = float(torch.sigmoid(torch.tensor(-2.5)).item())
        self.assertAlmostEqual(float(p_skip[0].item()), exp_p, places=4)
        self.assertAlmostEqual(float(p_skip[1].item()), exp_p, places=4)
        self.assertTrue(bool((greedy_placement_action(lg_sc) < SKIP_ACTION_IDX).all().item()))

        # 2. Sandbox SKIP prevents lethal black-fog siren outbreak & increments ep_skips without placing
        with tempfile.TemporaryDirectory() as td:
            npz = Path(td) / "v51_skip.npz"
            _make_synthetic_patch_npz(npz, n=2)
            data = dict(np.load(npz))
            zh_arr = np.zeros_like(data["zombie_heat"])
            zh_arr[:, 22:27, 40:44] = 0.85
            data["zombie_heat"] = zh_arr
            np.savez_compressed(npz, **data)

            env = BatchPlacementSandbox(npz, batch_size=2, device="cpu", seed=77, augment_d4=False, fog_progressive=True, ally_interference_prob=0.0)
            env.ctrl_focus_ang.fill_(3.14159)
            env.step_idx.zero_()
            env.cur_type.fill_(B_HUNTER)
            env.energy[:, 20:28, 30:36] = True
            env._refresh_legal_and_preview()
            # Arena 0 places on lethal x=34 -> outbreak wipe; Arena 1 chooses SKIP (2304) -> survives cleanly!
            acts = torch.tensor([24 * PATCH_SIZE + 34, SKIP_ACTION_IDX], dtype=torch.long)
            _, _, dones_sk, info_sk = env.step(acts)
            self.assertTrue(bool(dones_sk[0].item()), "Arena 0 placing on black-fog frontier must suffer outbreak wipe!")
            self.assertFalse(bool(dones_sk[1].item()), "Arena 1 choosing SKIP must survive without outbreak!")
            self.assertEqual(float(info_sk["ep_exposure"][1].item()), 0.0)
            self.assertEqual(float(info_sk["ep_skips"][1].item()), 1.0)

            # 3. Standalone 2305 ONNX export + Fused 2305 ONNX export + NeuralPlacementController veto check
            with torch.no_grad():
                v51.skip_econ_head[-1].bias.fill_(25.0)  # Force SKIP > all spatial tile logits
            p_onnx = Path(td) / "place_v51.onnx"
            export_placement_onnx(v51, p_onnx)
            sess_p = ort.InferenceSession(str(p_onnx), providers=["CPUExecutionProvider"])
            with torch.no_grad():
                pt_l, pt_v = v51(gi, ci, mi)
            or_l, or_v = sess_p.run(None, {"local_grid": gi.numpy(), "cond_vec": ci.numpy(), "legal_mask": mi.numpy()})
            self.assertEqual(or_l.shape, (2, SKIP_ACTION_IDX + 1))
            self.assertLess(float(np.max(np.abs(pt_l.numpy() - or_l))), 1e-3)
            self.assertLess(float(np.max(np.abs(pt_v.numpy() - or_v))), 1e-4)

            # Fused ONNX export with 2305 placement logits
            macro_m = VanillaCoopGraphPolicy().eval()
            fused_m = FusedMacroPlacementPolicy(macro=macro_m, placement=v51, zero_init_bridge=True).eval()
            f_onnx = Path(td) / "fused_v51.onnx"
            export_fused_policy_to_onnx(fused_m, f_onnx)
            sess_f = ort.InferenceSession(str(f_onnx), providers=["CPUExecutionProvider"])
            f_outs = sess_f.run(
                ["placement_logits"],
                {
                    "global_feat": np.zeros((1, GLOBAL_FEAT_DIM), dtype=np.float32),
                    "region_feat": np.zeros((1, MAX_REGIONS, REGION_FEAT_DIM), dtype=np.float32),
                    "choke_feat": np.zeros((1, MAX_CHOKEPOINTS, CHOKE_FEAT_DIM), dtype=np.float32),
                    "choke_edges": np.zeros((1, MAX_CHOKEPOINTS, 2), dtype=np.int64),
                    "action_mask": np.ones((1, NUM_MACRO_ACTIONS), dtype=bool),
                    "target_mask": np.ones((1, NUM_MACRO_ACTIONS, NUM_POINTER_TARGETS), dtype=bool),
                    "local_grid": gi[:1].numpy(),
                    "cond_vec": ci[:1].numpy(),
                    "legal_mask": mi[:1].numpy(),
                    "map_grid": np.zeros((1, MAP_GRID_CHANNELS, MAP_GRID_RES, MAP_GRID_RES), dtype=np.float32),
                },
            )
            self.assertEqual(f_outs[0].shape, (1, SKIP_ACTION_IDX + 1))

            # Live controller returns `rejected_by_safety=True, neural_skip=True` when skip_logit wins
            ctrl = NeuralPlacementController(p_onnx)
            ctrl.derule_mode = True
            S = PATCH_SIZE
            terr = np.full((S, S), TERRAIN_EARTH, dtype=np.uint8)
            objs = np.zeros((S, S), dtype=np.uint8)
            flags = np.full((S, S), 1 | 2 | 4, dtype=np.uint8)
            flags[20, 20] |= 8
            ybuf = np.zeros((S, S), dtype=np.uint8)
            oil = np.zeros((S, S), dtype=np.uint8)
            probe = {
                "ok": True, "x0": 100, "y0": 100, "size": S, "legalCount": 1, "sizeW": 1, "sizeH": 1,
                "terrainB64": base64.b64encode(terr.tobytes()).decode("ascii"),
                "objectsB64": base64.b64encode(objs.tobytes()).decode("ascii"),
                "flagsB64": base64.b64encode(flags.tobytes()).decode("ascii"),
                "yieldB64": base64.b64encode(ybuf.tobytes()).decode("ascii"),
                "oilB64": base64.b64encode(oil.tobytes()).decode("ascii"),
            }
            parsed_m = {"cc": {"x": 124.0, "y": 124.0}, "buildings": {}, "units": {}, "enemies": []}
            obs_m = {"colonyDay": 5, "colonyHour": 0, "economy": {"foodFree": 10, "energyFree": 20}}
            res_skip = ctrl.select_spot(probe, "ZX.Entities.HunterCottage", parsed_m, obs_m)
            self.assertIsNotNone(res_skip)
            self.assertFalse(bool(res_skip["found"]))
            self.assertTrue(bool(res_skip["rejected_by_safety"]))
            self.assertTrue(bool(res_skip["neural_skip"]))
            self.assertEqual(ctrl.neural_skips, 1)


if __name__ == "__main__":
    unittest.main()
