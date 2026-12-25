"""Unit tests for pure static-terrain `OracleBlueprint` solver and serialization."""

from __future__ import annotations

import copy
import math
from pathlib import Path
import sys
import tempfile
import unittest
import numpy as np
from PIL import Image

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from tab_ai_prep.map_schema import (
    OBJ_GOLD,
    OBJ_IRON,
    OBJ_MOUNTAIN,
    OBJ_STONE,
    OBJ_TREE,
    TERRAIN_ABYSS,
    TERRAIN_NONE,
    TERRAIN_SKY,
    TERRAIN_WATER,
    THEME_BR,
    THEME_DS,
    generate_procedural_vanilla_map,
)
from tab_ai_prep.oracle_blueprint import (
    _bresenham,
    build_blueprint_lookup,
    load_blueprint_for_map,
    pack_blueprints_to_npz,
    render_blueprint_png,
    solve_oracle_blueprint,
)
from tab_ai_prep.placement_sandbox import AURA_RADIUS


def _static_blocked(snap) -> np.ndarray:
    terr = snap.terrain
    objs = snap.objects
    play = snap.playable > 0
    bad_t = (terr == TERRAIN_WATER) | (terr == TERRAIN_SKY) | (terr == TERRAIN_ABYSS) | (terr == TERRAIN_NONE)
    bad_o = (objs == OBJ_MOUNTAIN) | (objs == OBJ_TREE) | (objs == OBJ_GOLD) | (objs == OBJ_STONE) | (objs == OBJ_IRON)
    return (~play) | bad_t | bad_o


class TestOracleBlueprint(unittest.TestCase):
    def test_zero_zombie_peeking(self) -> None:
        snap1 = generate_procedural_vanilla_map(seed=101, theme_id=THEME_BR, player_count=1)
        snap2 = copy.deepcopy(snap1)
        # Radically mutate zombies, bosses, and doom buildings
        rng = np.random.default_rng(999)
        if snap2.zombies is not None and snap2.zombies.size > 0:
            snap2.zombies = rng.integers(0, 50, size=snap2.zombies.shape, dtype=snap2.zombies.dtype)
        snap2.bosses = np.array([[100, 100, 1], [150, 150, 2], [200, 180, 1]], dtype=np.int32)
        snap2.doom_buildings = np.array([[120, 120, 1], [140, 140, 2]], dtype=np.int32)

        bp1 = solve_oracle_blueprint(snap1, cc_index=0, device="cpu")
        bp2 = solve_oracle_blueprint(snap2, cc_index=0, device="cpu")

        self.assertEqual(bp1.city_hubs, bp2.city_hubs)
        self.assertEqual(bp1.warehouse_hubs, bp2.warehouse_hubs)
        self.assertEqual(bp1.farm_spots, bp2.farm_spots)
        self.assertEqual(bp1.industrial_spots, bp2.industrial_spots)
        self.assertEqual(bp1.wall_segments, bp2.wall_segments)
        s1 = {k: v for k, v in bp1.summary.items() if k != "solve_ms"}
        s2 = {k: v for k, v in bp2.summary.items() if k != "solve_ms"}
        self.assertEqual(s1, s2)

    def test_multifaction_voronoi_non_encroachment(self) -> None:
        snap = generate_procedural_vanilla_map(seed=202, theme_id=THEME_DS, player_count=2)
        self.assertEqual(len(snap.command_centers), 2)
        bp0 = solve_oracle_blueprint(snap, cc_index=0, device="cpu")
        bp1 = solve_oracle_blueprint(snap, cc_index=1, device="cpu")
        c0x, c0y = bp0.cc_xy
        c1x, c1y = bp1.cc_xy

        for ch in bp0.city_hubs:
            mx, my = ch.market_xy
            self.assertLess(math.hypot(mx - c0x, my - c0y), math.hypot(mx - c1x, my - c1y))
        for wh in bp0.warehouse_hubs:
            wx, wy = wh.xy
            self.assertLess(math.hypot(wx - c0x, wy - c0y), math.hypot(wx - c1x, wy - c1y))
        for ch in bp1.city_hubs:
            mx, my = ch.market_xy
            self.assertLess(math.hypot(mx - c1x, my - c1y), math.hypot(mx - c0x, my - c0y))
        for ch0 in bp0.city_hubs:
            for ch1 in bp1.city_hubs:
                self.assertGreaterEqual(
                    math.hypot(ch0.market_xy[0] - ch1.market_xy[0], ch0.market_xy[1] - ch1.market_xy[1]),
                    4.0,
                )

    def test_legality_non_overlap_and_street_access(self) -> None:
        snap = generate_procedural_vanilla_map(seed=303, theme_id=THEME_BR, player_count=1)
        bp = solve_oracle_blueprint(snap, cc_index=0, device="cpu")
        self.assertGreaterEqual(len(bp.city_hubs), 1)
        gn = int(snap.grid_n)
        blocked = _static_blocked(snap)
        cc_mask = np.zeros((gn, gn), dtype=bool)
        for ax, ay, _ in snap.command_centers:
            cc_mask[ay - 2 : ay + 3, ax - 2 : ax + 3] = True
        walk = (~blocked) & (~cc_mask)

        # Reserved 3x3 cores (M, B, W) & Industrial 3x3 spots must be pairwise disjoint and outside CC
        res_mask = cc_mask.copy()
        dual_mask = np.zeros((gn, gn), dtype=bool)
        yy, xx = np.mgrid[0:gn, 0:gn]
        r2 = float(AURA_RADIUS * AURA_RADIUS)
        all_houses = np.zeros((gn, gn), dtype=bool)

        for ch in bp.city_hubs:
            # Exact vanilla BuildingMargin=1 between Market & Bank: >= 1 empty tile street -> max(|dx|,|dy|) >= 4
            self.assertGreaterEqual(
                max(abs(ch.market_xy[0] - ch.bank_xy[0]), abs(ch.market_xy[1] - ch.bank_xy[1])),
                4,
            )
            for cx, cy in (ch.market_xy, ch.bank_xy):
                self.assertTrue(walk[cy - 1 : cy + 2, cx - 1 : cx + 2].all())
                self.assertFalse(res_mask[max(0, cy - 2) : min(gn, cy + 3), max(0, cx - 2) : min(gn, cx + 3)].any())
                res_mask[cy - 1 : cy + 2, cx - 1 : cx + 2] = True
            ar_sq = float(int(round(AURA_RADIUS)))
            in_m = (np.abs(xx - ch.market_xy[0]) <= ar_sq) & (np.abs(yy - ch.market_xy[1]) <= ar_sq)
            in_b = (np.abs(xx - ch.bank_xy[0]) <= ar_sq) & (np.abs(yy - ch.bank_xy[1]) <= ar_sq)
            dual_mask |= in_m & in_b
            self.assertEqual(ch.est_houses, len(ch.house_anchors))
            for hx, hy in ch.house_anchors:
                self.assertTrue(walk[hy : hy + 2, hx : hx + 2].all())
                self.assertFalse(all_houses[hy : hy + 2, hx : hx + 2].any())
                # Exact vanilla BuildingMargin=1: houses must leave a 1-tile street around CC/Market/Bank (5-tile-wide M/B plaza!)
                self.assertFalse(res_mask[max(0, hy - 1) : min(gn, hy + 3), max(0, hx - 1) : min(gn, hx + 3)].any())
                all_houses[hy : hy + 2, hx : hx + 2] = True
                # House center (hx+0.5, hy+0.5) must lie inside exact 27x27 square M ∩ B (`EnhancerCellArea`)
                dm = max(abs(hx + 0.5 - ch.market_xy[0]), abs(hy + 0.5 - ch.market_xy[1]))
                db = max(abs(hx + 0.5 - ch.bank_xy[0]), abs(hy + 0.5 - ch.bank_xy[1]))
                self.assertLessEqual(dm, ar_sq + 1e-6)
                self.assertLessEqual(db, ar_sq + 1e-6)

        for wh in bp.warehouse_hubs:
            ux, uy = wh.xy
            self.assertTrue(walk[uy - 1 : uy + 2, ux - 1 : ux + 2].all())
            self.assertFalse(res_mask[max(0, uy - 2) : min(gn, uy + 3), max(0, ux - 2) : min(gn, ux + 3)].any())
            self.assertFalse(all_houses[max(0, uy - 2) : min(gn, uy + 3), max(0, ux - 2) : min(gn, ux + 3)].any())
            res_mask[uy - 1 : uy + 2, ux - 1 : ux + 2] = True

        # Every 2x2 house anchor must have >= 2 free orthogonal perimeter tiles (real street access)
        occ = (~walk) | res_mask | all_houses
        for ch in bp.city_hubs:
            for hx, hy in ch.house_anchors:
                perim = (
                    (hy - 1, hx), (hy - 1, hx + 1),
                    (hy + 2, hx), (hy + 2, hx + 1),
                    (hy, hx - 1), (hy + 1, hx - 1),
                    (hy, hx + 2), (hy + 1, hx + 2),
                )
                free_n = sum(1 for py, px in perim if 0 <= py < gn and 0 <= px < gn and not occ[py, px])
                self.assertGreaterEqual(free_n, 2)

        # Farm 2x2 barns must not overlap M ∩ B, reserved cores, or each other's 6x6 tilled rings
        farm_zones = np.zeros((gn, gn), dtype=bool)
        for fx, fy, fyld in bp.farm_spots:
            self.assertGreaterEqual(fyld, 30)
            self.assertFalse(dual_mask[fy : fy + 2, fx : fx + 2].any())
            self.assertFalse(res_mask[fy : fy + 2, fx : fx + 2].any())
            self.assertFalse(all_houses[fy : fy + 2, fx : fx + 2].any())
            self.assertFalse(farm_zones[fy : fy + 2, fx : fx + 2].any())
            farm_zones[max(0, fy - 2) : min(gn, fy + 4), max(0, fx - 2) : min(gn, fx + 4)] = True

        # Wall segments must avoid same-or-earlier-tier M ∩ B & reserved cores (early T1 may cut across
        # future C2/C3 if C2/C3 bridges past r_max), and every 8-connected choke component must anchor to static blocked
        t1_dual = np.zeros((gn, gn), dtype=bool)
        t2_dual = np.zeros((gn, gn), dtype=bool)
        for ch in bp.city_hubs:
            ar_sq = float(int(round(AURA_RADIUS)))
            in_m = (np.abs(xx - ch.market_xy[0]) <= ar_sq) & (np.abs(yy - ch.market_xy[1]) <= ar_sq)
            in_b = (np.abs(xx - ch.bank_xy[0]) <= ar_sq) & (np.abs(yy - ch.bank_xy[1]) <= ar_sq)
            if ch.tier == 1:
                t1_dual |= in_m & in_b
            elif ch.tier == 2:
                t2_dual |= in_m & in_b
        solid = blocked & (~cc_mask)
        wall_pts = set()
        for ws in bp.wall_segments:
            pts = _bresenham(ws.x1, ws.y1, ws.x2, ws.y2)
            self.assertEqual(len(pts), ws.span)
            self.assertGreaterEqual(ws.span, 1)
            prot_dual = t1_dual if ws.tier == 1 else (t1_dual | t2_dual)
            for lx, ly in pts:
                self.assertFalse(prot_dual[ly, lx])
                self.assertFalse(res_mask[ly, lx])
                self.assertTrue(walk[ly, lx])
                wall_pts.add((ly, lx))
        rem = set(wall_pts)
        while rem:
            st = [rem.pop()]
            comp = []
            while st:
                cy, cx = st.pop()
                comp.append((cy, cx))
                for dy in (-1, 0, 1):
                    for dx in (-1, 0, 1):
                        nb = (cy + dy, cx + dx)
                        if nb in rem:
                            rem.remove(nb)
                            st.append(nb)
            # Every connected wall choke component must be anchored to >= 2 static obstacle tiles (no floating mid-air stub)
            anchors = set()
            for cy, cx in comp:
                for dy in (-1, 0, 1):
                    for dx in (-1, 0, 1):
                        ny, nx = cy + dy, cx + dx
                        if 0 <= ny < gn and 0 <= nx < gn and solid[ny, nx]:
                            anchors.add((ny, nx))
            self.assertGreaterEqual(len(anchors), 2, f"Floating wall component of size {len(comp)} anchored to {len(anchors)} cells")

    def test_rasterize_pack_roundtrip_and_render(self) -> None:
        snap = generate_procedural_vanilla_map(seed=404, theme_id=THEME_DS, player_count=1)
        bp = solve_oracle_blueprint(snap, cc_index=0, device="cpu")
        x0 = max(0, bp.cc_xy[0] - 24)
        y0 = max(0, bp.cc_xy[1] - 24)
        patch = bp.rasterize_patch_channels(x0, y0, size=48)
        self.assertEqual(patch.shape, (5, 48, 48))
        self.assertEqual(patch.dtype, np.float32)
        self.assertGreaterEqual(float(patch.min()), 0.0)
        self.assertLessEqual(float(patch.max()), 1.0)
        if bp.city_hubs:
            self.assertGreater(float(patch[0].sum()), 0.0)
            self.assertGreater(float(patch[2].sum()), 0.0)

        with tempfile.TemporaryDirectory() as td:
            npz_p = Path(td) / "bps.npz"
            png_p = Path(td) / "bp.png"
            pack_blueprints_to_npz([(7, 0, True, bp)], npz_p)
            data = dict(np.load(npz_p, allow_pickle=False))
            lookup = build_blueprint_lookup(data)
            bp_rt = load_blueprint_for_map(data, map_idx=7, cc_index=0, lookup=lookup)
            self.assertIsNotNone(bp_rt)
            assert bp_rt is not None
            self.assertIsNone(load_blueprint_for_map(data, map_idx=7, cc_index=1, lookup=lookup))
            self.assertEqual(bp.city_hubs, bp_rt.city_hubs)
            self.assertEqual(bp.warehouse_hubs, bp_rt.warehouse_hubs)
            self.assertEqual(bp.farm_spots, bp_rt.farm_spots)
            self.assertEqual(bp.industrial_spots, bp_rt.industrial_spots)
            self.assertEqual(bp.wall_segments, bp_rt.wall_segments)
            patch_rt = bp_rt.rasterize_patch_channels(x0, y0, size=48)
            np.testing.assert_array_equal(patch, patch_rt)

            render_blueprint_png(snap, bp, png_p, title="UnitTest")
            self.assertTrue(png_p.exists() and png_p.stat().st_size > 1024)
            with Image.open(png_p) as im:
                self.assertEqual(im.mode, "RGB")
                self.assertGreater(im.width, 1000)
                self.assertGreater(im.height, 700)


if __name__ == "__main__":
    unittest.main()
