"""Live real-game neural spatial placement bridge (`SpatialPlacementUNet` ONNX <-> `ai_local_grid_48`).

Decodes compact base64 `48x48` fog-honest probes from `ControlServer.AiLocalGrid48Tool`,
constructs the exact 23-channel grid + 42-dim conditioning vector matching `BatchPlacementSandbox`,
runs single-thread CPU ONNX Runtime inference (`~1.0 ms`), and returns ranked legal world coordinates.
Zero macro decision overrides: only chooses `(x, y)` for the building already picked by the macro model.
"""

from __future__ import annotations

import base64
from collections import Counter
import math
from pathlib import Path
import time
from typing import Any, Dict, List, Optional, Tuple
import numpy as np
import onnxruntime as ort

from .map_schema import (
    OBJ_GOLD,
    OBJ_IRON,
    OBJ_MOUNTAIN,
    OBJ_STONE,
    OBJ_TREE,
    TERRAIN_ABYSS,
    TERRAIN_GRASS,
    TERRAIN_NONE,
    TERRAIN_SKY,
    TERRAIN_WATER,
)
from .placement_dataset import PATCH_HALF, PATCH_SIZE, _GAUSS_9, _separable_blur, compute_choke_band
from .placement_sandbox import (
    AURA_RADIUS,
    B_BANK,
    B_BARRACKS,
    B_FARM,
    B_HOUSE,
    B_HUNTER,
    B_MARKET,
    B_MILL,
    B_OIL,
    B_QUARRY_IRON,
    B_QUARRY_STONE,
    B_SAWMILL,
    B_TESLA,
    B_TOWER,
    B_WALL,
    B_WAREHOUSE,
    B_WORKSHOP,
    BLDG_FOOTPRINT,
    COND_DIM,
    GRID_CHANNELS,
    LIVE_TYPE_TO_CAT,
    NUM_ECON_TYPES,
    TESLA_ENERGY_R,
    TOWER_RANGE_R,
)

# Approximate vanilla ZOMBIE_BTK weights by `AiLiveObsTool` `zt` category (0..7, 8=nest)
_LIVE_ZT_BTK = (1.0, 1.4, 1.8, 6.0, 3.0, 3.0, 65.0, 150.0, 45.0)

_HOUSE_NAMES = {"TentHouse", "CottageHouse", "StoneHouse"}
_PROD_NAMES = {"HunterCottage", "FishermanCottage", "Farm", "AdvancedFarm", "Sawmill", "Quarry", "AdvancedQuarry", "OilPlatform"}
_POWER_NAMES = {"CommandCenter", "EnergyWoodTower", "EnergyIronTower"}
_DEF_NAMES = {"WallWood", "WallStone", "GateWood", "GateStone", "Ballista", "Executor", "ShockingTower", "TrapStakes", "TrapBlades"}
_TOWER_NAMES = {"Ballista", "Executor", "ShockingTower"}
_WALL_NAMES = {"WallWood", "WallStone", "GateWood", "GateStone"}
_GATE_NAMES = {"GateWood", "GateStone"}
_TRAP_NAMES = {"TrapStakes", "TrapBlades"}
_SIZE3_NAMES = {"WoodWorkshop", "StoneWorkshop", "Foundry", "SoldiersCenter", "AdvancedUnitCenter", "Market", "Bank", "WareHouse", "PowerPlant"}
_SIZE1_NAMES = {"WallWood", "WallStone", "GateWood", "GateStone", "TrapStakes", "TrapBlades"}
_INSIDE_WALL_CATS = {B_HOUSE, B_MARKET, B_BANK, B_WORKSHOP, B_WAREHOUSE, B_BARRACKS}


def _stamp_gate_span(
    b_wall: np.ndarray,
    gx: int,
    gy: int,
    b_def: Optional[np.ndarray] = None,
) -> None:
    """Stamps a 3x1 or 1x3 vanilla Gate footprint into `b_wall` (and optional `b_def`) aligned with adjacent walls."""
    S = b_wall.shape[0]
    if not (-1 <= gy <= S and -1 <= gx <= S):
        return
    h_nb = sum(1 for dx in (-2, -1, 1, 2) if 0 <= gy < S and 0 <= gx + dx < S and bool(b_wall[gy, gx + dx]))
    v_nb = sum(1 for dy in (-2, -1, 1, 2) if 0 <= gx < S and 0 <= gy + dy < S and bool(b_wall[gy + dy, gx]))
    if h_nb > v_nb:
        if 0 <= gy < S:
            x0g, x1g = max(0, gx - 1), min(S, gx + 2)
            b_wall[gy, x0g:x1g] = True
            if b_def is not None:
                b_def[gy, x0g:x1g] = 1.0
    elif v_nb > h_nb:
        if 0 <= gx < S:
            y0g, y1g = max(0, gy - 1), min(S, gy + 2)
            b_wall[y0g:y1g, gx] = True
            if b_def is not None:
                b_def[y0g:y1g, gx] = 1.0
    else:
        # Orientation ambiguous (isolated gate): seal both 3-cell arms so flood-fill cannot leak through!
        if 0 <= gy < S:
            x0g, x1g = max(0, gx - 1), min(S, gx + 2)
            b_wall[gy, x0g:x1g] = True
            if b_def is not None:
                b_def[gy, x0g:x1g] = 1.0
        if 0 <= gx < S:
            y0g, y1g = max(0, gy - 1), min(S, gy + 2)
            b_wall[y0g:y1g, gx] = True
            if b_def is not None:
                b_def[y0g:y1g, gx] = 1.0


def _np_disk_offsets(radius: float, center_offset: float = 0.0) -> Tuple[np.ndarray, np.ndarray]:
    r = int(math.ceil(radius + abs(center_offset)))
    yy, xx = np.mgrid[-r : r + 1, -r : r + 1]
    m = np.hypot(xx - center_offset, yy - center_offset) <= radius
    return yy[m].astype(np.int32), xx[m].astype(np.int32)


def _np_fft_conv_same(img: np.ndarray, ker: np.ndarray) -> np.ndarray:
    """Fast exact 2D cross-correlation on `48x48` using NumPy `rfft2` (no SciPy dependency)."""
    h, w = img.shape
    kh, kw = ker.shape
    fh, fw = 128, 128
    # Cross-correlation via flipping kernel
    kf = ker[::-1, ::-1]
    res = np.fft.irfft2(np.fft.rfft2(img, s=(fh, fw)) * np.fft.rfft2(kf, s=(fh, fw)), s=(fh, fw))
    py, px = kh // 2, kw // 2
    return res[py : py + h, px : px + w].astype(np.float32)


def _np_disk_kernel(radius: float, center_offset: float = 0.0) -> np.ndarray:
    r = int(math.ceil(radius + abs(center_offset)))
    yy, xx = np.mgrid[-r : r + 1, -r : r + 1]
    return (np.hypot(xx - center_offset, yy - center_offset) <= radius).astype(np.float32)


def _building_size(tn: str) -> int:
    if tn == "CommandCenter":
        return 5
    if tn in _SIZE3_NAMES:
        return 3
    if tn in _SIZE1_NAMES:
        return 1
    return 2


def _stamp_rect_trunc(fx: float, fy: float, sz: int, x0: int, y0: int) -> Tuple[int, int, int, int, int, int]:
    """Matches C# `GameBridge.ResolveBuildCellArea` (`Rectangle.Truncate(pos - size * 0.5f)`).

    Returns `(sy0, sy1, sx0, sx1, aly, alx)` where `(aly, alx)` is the exact `BatchPlacementSandbox`
    anchor cell (`rect_min + (sz - 1) // 2`).
    """
    S = PATCH_SIZE
    # Python `int()` truncates toward zero, matching C# `Rectangle.Truncate` for all world coords >= 0
    rx0 = int(fx - sz * 0.5)
    ry0 = int(fy - sz * 0.5)
    ly0 = ry0 - y0
    lx0 = rx0 - x0
    off = (sz - 1) // 2
    return max(0, ly0), min(S, ly0 + sz), max(0, lx0), min(S, lx0 + sz), ly0 + off, lx0 + off


def _align_raw_probe_to_sandbox(
    legal_raw: np.ndarray, ybuf_raw: np.ndarray, cur_sz: int
) -> Tuple[np.ndarray, np.ndarray, int]:
    """Aligns C# `AiLocalGrid48Tool` integer `(wx, wy)` queries to `BatchPlacementSandbox` anchors.

    For `cur_sz in (1, 2, 3)`, `Rectangle.Truncate(wx - cur_sz * 0.5) + (cur_sz - 1) // 2 == wx - 1`.
    Shifting the grid by `(-1, -1)` aligns `legal` and `ybuf` with `0.00`-tile offset against stamped
    building footprints, terrain, and energy; callers add `shift` back to return the exact validated `(wx, wy)`.
    """
    if cur_sz in (1, 2, 3) and bool(legal_raw[1:, 1:].any()):
        legal_net = np.zeros_like(legal_raw)
        ybuf_net = np.zeros_like(ybuf_raw)
        legal_net[:-1, :-1] = legal_raw[1:, 1:]
        ybuf_net[:-1, :-1] = ybuf_raw[1:, 1:]
        return legal_net, ybuf_net, 1
    return legal_raw.copy(), ybuf_raw.copy(), 0


def _compute_wall_span_preview_np(anchor_solid: np.ndarray, max_half: int = 9) -> np.ndarray:
    """Computes pure-geometry `[48, 48]` float32 preview of the shortest cliff-to-cliff wall span (`<= 18`) through each cell."""
    S = PATCH_SIZE
    pad = max_half
    sp = np.pad(anchor_solid, pad, mode="constant", constant_values=False)
    walk = ~anchor_solid
    best_span = np.full((S, S), 99, dtype=np.int32)
    for dy, dx in ((1, 0), (0, 1), (1, 1), (1, -1)):
        hp = np.full((S, S), 99, dtype=np.int32)
        hn = np.full((S, S), 99, dtype=np.int32)
        for k in range(1, pad + 1):
            p_hit = sp[pad + dy * k : pad + dy * k + S, pad + dx * k : pad + dx * k + S]
            n_hit = sp[pad - dy * k : pad - dy * k + S, pad - dx * k : pad - dx * k + S]
            hp = np.where((hp == 99) & p_hit, k, hp)
            hn = np.where((hn == 99) & n_hit, k, hn)
        span = hp + hn - 1  # number of walkable cells strictly between both anchors
        valid = walk & (hp <= pad) & (hn <= pad) & (span >= 1) & (span <= 2 * max_half)
        best_span = np.where(valid, np.minimum(best_span, span), best_span)
    max_s = float(2 * max_half)
    choke_val = np.clip((max_s + 1.0 - best_span) / max(1.0, max_s - 1.0), 0.20, 1.0).astype(np.float32)
    choke_val = np.where(best_span == 1, np.float32(0.20), choke_val)
    return np.where(best_span <= 2 * max_half, choke_val, np.float32(0.0)).astype(np.float32)


def _flood_fill_inside_walls(impassable: np.ndarray, seed_y: float, seed_x: float) -> np.ndarray:
    """4-neighbor BFS/dilation from the CC seed without crossing real terrain obstacles or existing walls."""
    S = PATCH_SIZE
    reach = np.zeros((S, S), dtype=bool)
    cy = int(round(seed_y))
    cx = int(round(seed_x))
    y_lo, y_hi = max(0, cy - 2), min(S, cy + 3)
    x_lo, x_hi = max(0, cx - 2), min(S, cx + 3)
    if y_hi <= y_lo or x_hi <= x_lo:
        return reach
    reach[y_lo:y_hi, x_lo:x_hi] = ~impassable[y_lo:y_hi, x_lo:x_hi]
    if not reach.any():
        return reach
    passable = ~impassable
    for _ in range(S * 2):
        nbr = reach.copy()
        nbr[1:, :] |= reach[:-1, :]
        nbr[:-1, :] |= reach[1:, :]
        nbr[:, 1:] |= reach[:, :-1]
        nbr[:, :-1] |= reach[:, 1:]
        nxt = nbr & passable
        if np.array_equal(nxt, reach):
            break
        reach = nxt
    return reach


def find_anchored_wall_line(
    probe: Dict[str, Any],
    parsed: Dict[str, Any],
    cx_world: float,
    cy_world: float,
    cc_xy: Tuple[float, float],
    min_cc_dist: float = 9.0,
    min_span: int = 2,
    max_span: int = 18,
) -> Optional[Dict[str, Any]]:
    """Finds the shortest straight anchored wall segment passing through `(cx_world, cy_world)`.

    A segment is valid ONLY if BOTH endpoints terminate against explored real terrain/objects
    or an existing wall/gate, `min_span <= len <= max_span`, zero interior cells overlap
    existing housing/production buildings, and every cell lies at distance `>= min_cc_dist`
    from the Command Center. Never treats unexplored black fog as a wall anchor.
    """
    S = PATCH_SIZE
    if not probe or not probe.get("ok"):
        return None
    x0 = int(probe["x0"])
    y0 = int(probe["y0"])
    terr = np.frombuffer(base64.b64decode(probe["terrainB64"]), dtype=np.uint8).reshape(S, S)
    objs = np.frombuffer(base64.b64decode(probe["objectsB64"]), dtype=np.uint8).reshape(S, S)
    flags = np.frombuffer(base64.b64decode(probe["flagsB64"]), dtype=np.uint8).reshape(S, S)
    ybuf_raw = np.zeros((S, S), dtype=np.float32)

    explored = (flags & 1) > 0
    playable = (flags & 2) > 0
    energy = (flags & 4) > 0
    legal_raw = (flags & 8) > 0
    legal_net, _, shift = _align_raw_probe_to_sandbox(legal_raw, ybuf_raw, 1)

    bad_t = (terr == TERRAIN_WATER) | (terr == TERRAIN_SKY) | (terr == TERRAIN_ABYSS) | (terr == TERRAIN_NONE)
    # Only dense forest (>= 2 adjacent tree tiles) or impassable mountain/water may anchor a choke wall —
    # NEVER anchor walls onto isolated mineral veins (Stone/Iron/Gold) or lone single trees inside the colony!
    is_tree = (objs == OBJ_TREE)
    tree_nb = np.zeros((S, S), dtype=np.int32)
    tree_nb[1:, :] += is_tree[:-1, :]
    tree_nb[:-1, :] += is_tree[1:, :]
    tree_nb[:, 1:] += is_tree[:, :-1]
    tree_nb[:, :-1] += is_tree[:, 1:]
    dense_tree = is_tree & (tree_nb >= 2)
    bad_o = (objs == OBJ_MOUNTAIN) | dense_tree
    # Only EXPLORED genuine terrain barriers may anchor a wall — never unexplored black fog!
    real_blocked = explored & ((~playable) | bad_t | bad_o)

    b_wall = np.zeros((S, S), dtype=bool)
    b_forbid = np.zeros((S, S), dtype=bool)
    gate_pts_wl: List[Tuple[int, int]] = []
    for tn, blist in (parsed.get("buildings") or {}).items():
        sz = _building_size(tn)
        for b in blist:
            sy0, sy1, sx0, sx1, aly, alx = _stamp_rect_trunc(float(b["x"]), float(b["y"]), sz, x0, y0)
            if tn in _GATE_NAMES:
                # Keep gates centered up to 1 cell outside patch border so their 3-cell arm still seals the edge!
                if -1 <= alx <= S and -1 <= aly <= S:
                    gate_pts_wl.append((alx, aly))
                continue
            if sy1 <= sy0 or sx1 <= sx0:
                continue
            if tn in _WALL_NAMES:
                b_wall[sy0:sy1, sx0:sx1] = True
            elif tn not in _TRAP_NAMES:
                b_forbid[sy0:sy1, sx0:sx1] = True
    for gx_g, gy_g in gate_pts_wl:
        _stamp_gate_span(b_wall, gx_g, gy_g)

    anchor = real_blocked | b_wall
    # `cx_world, cy_world` is a `place_building` query coord (so its sandbox cell is `round - x0 - shift`)
    seed_x = int(round(cx_world)) - x0 - shift
    seed_y = int(round(cy_world)) - y0 - shift
    if seed_x < 1 or seed_x >= S - 1 or seed_y < 1 or seed_y >= S - 1:
        return None
    if anchor[seed_y, seed_x] or b_forbid[seed_y, seed_x]:
        return None

    cc_x, cc_y = float(cc_xy[0]), float(cc_xy[1])
    best: Optional[Tuple[float, Dict[str, Any]]] = None
    # Prefer H/V axes slightly over diagonals because TAB gates align cleanly on H/V lines
    for dy, dx, axis_pen in ((0, 1, 0.0), (1, 0, 0.0), (1, 1, 1.5), (1, -1, 1.5)):
        neg_cells: List[Tuple[int, int]] = []
        pos_cells: List[Tuple[int, int]] = []
        hit_neg = False
        hit_pos = False
        blocked_bad = False

        for k in range(1, max_span + 1):
            ny, nx = seed_y - dy * k, seed_x - dx * k
            if ny < 0 or ny >= S or nx < 0 or nx >= S:
                break
            if anchor[ny, nx]:
                hit_neg = True
                break
            if (not explored[ny, nx]) or b_forbid[ny, nx]:
                blocked_bad = True
                break
            neg_cells.append((ny, nx))

        if blocked_bad or not hit_neg:
            continue

        for k in range(1, max_span + 1):
            ny, nx = seed_y + dy * k, seed_x + dx * k
            if ny < 0 or ny >= S or nx < 0 or nx >= S:
                break
            if anchor[ny, nx]:
                hit_pos = True
                break
            if (not explored[ny, nx]) or b_forbid[ny, nx]:
                blocked_bad = True
                break
            pos_cells.append((ny, nx))

        if blocked_bad or not hit_pos:
            continue

        cells = list(reversed(neg_cells)) + [(seed_y, seed_x)] + pos_cells
        span = len(cells)
        if span < min_span or span > max_span:
            continue
        if any(math.hypot((x0 + cx) - cc_x, (y0 + cy) - cc_y) < min_cc_dist for cy, cx in cells):
            continue
        # Reject meaningless duplicate parallel walls right next to an existing wall line (within 5 cells of midpoint)
        mid_y, mid_x = cells[span // 2]
        wy0, wy1 = max(0, mid_y - 5), min(S, mid_y + 6)
        wx0, wx1 = max(0, mid_x - 5), min(S, mid_x + 6)
        if int(b_wall[wy0:wy1, wx0:wx1].sum()) >= 3:
            continue
        pow_cnt = sum(1 for cy, cx in cells if energy[cy, cx])
        leg_cnt = sum(1 for cy, cx in cells if legal_net[cy, cx])
        if pow_cnt < max(1, int(math.ceil(0.70 * span))):
            continue
        if leg_cnt < max(1, int(math.ceil(0.55 * span))):
            continue

        score = float(span) + axis_pen
        # Convert cell endpoints back to `place_building` / `ai_place_wall_line` world coordinates
        y1, x1 = cells[0]
        y2, x2 = cells[-1]
        mid_y, mid_x = cells[span // 2]
        cand = {
            "x1": float(x0 + x1 + shift),
            "y1": float(y0 + y1 + shift),
            "x2": float(x0 + x2 + shift),
            "y2": float(y0 + y2 + shift),
            "mid_x": float(x0 + mid_x + shift),
            "mid_y": float(y0 + mid_y + shift),
            "span": int(span),
            "legal_cells": int(leg_cnt),
        }
        if best is None or score < best[0]:
            best = (score, cand)
    return best[1] if best is not None else None


class NeuralPlacementController:
    """Wraps `SpatialPlacementUNet` ONNX for live `48x48` fog-honest placement selection."""

    def __init__(
        self,
        onnx_path: Optional[str | Path] = None,
        fused_session: Optional[ort.InferenceSession] = None,
        label: str = "",
    ) -> None:
        if fused_session is not None:
            self.sess = fused_session
            self.is_fused = True
            self.onnx_path = Path(onnx_path) if onnx_path is not None else Path(label or "fused.onnx")
        else:
            assert onnx_path is not None, "Either onnx_path or fused_session must be provided"
            self.onnx_path = Path(onnx_path)
            self.is_fused = False
            so = ort.SessionOptions()
            so.intra_op_num_threads = 1
            so.inter_op_num_threads = 1
            self.sess = ort.InferenceSession(str(self.onnx_path), sess_options=so, providers=["CPUExecutionProvider"])

        yy, xx = np.mgrid[0:PATCH_SIZE, 0:PATCH_SIZE]
        self._yy = yy.astype(np.float32)
        self._xx = xx.astype(np.float32)
        self.dist_center = np.clip(np.hypot(xx - 23.5, yy - 23.5) / 24.0, 0.0, 1.5).astype(np.float32)
        # Exact vanilla `EnhancerCellArea = CellArea.Enlarge(12)` on 3x3 Market/Bank/WareHouse = 27x27 square (`729` cells)!
        _ar_i = int(math.floor(AURA_RADIUS))  # 13 -> [-13..+13] = 27x27 = 729 cells!
        _sy, _sx = np.mgrid[-_ar_i : _ar_i + 1, -_ar_i : _ar_i + 1]
        self.disk_13 = (_sy.reshape(-1), _sx.reshape(-1))
        self.disk_twr = _np_disk_offsets(TOWER_RANGE_R, 0.5)
        self.k_tesla = _np_disk_kernel(TESLA_ENERGY_R, 0.5)
        self.k_aura13 = np.ones((2 * _ar_i + 1, 2 * _ar_i + 1), dtype=np.float32)
        self.k_tower = _np_disk_kernel(TOWER_RANGE_R, 0.5)

        # Legacy vs 28-channel blueprint-conditioned ONNX auto-detection (100% backward compatible with v11/v12!)
        self.expected_grid_ch = GRID_CHANNELS
        for inp in self.sess.get_inputs():
            if inp.name == "local_grid" and len(inp.shape) >= 2 and isinstance(inp.shape[1], int):
                self.expected_grid_ch = int(inp.shape[1])
                break
        self.blueprint: Optional[Any] = None
        self.calls = 0
        self.hits = 0
        self.fallbacks = 0
        self.infer_ms_list: List[float] = []
        self.per_type_hits: Counter[str] = Counter()
        self.bp_stats: Dict[str, int] = {
            "tent_total": 0,
            "tent_in_dual": 0,
            "tent_exact_brick": 0,
            "core_total": 0,
            "core_exact": 0,
        }

    def set_blueprint(self, blueprint: Optional[Any]) -> None:
        """Attaches (or clears) a persistent `MasterBlueprint` (from OracleBlueprint or future FogBlueprintStudent)."""
        self.blueprint = blueprint

    def classify_blueprint_hit(self, b_type: str, wx: float, wy: float) -> Dict[str, Any]:
        """Checks whether dispatched world coordinate `(wx, wy)` lands on a planned dual/brick/core slot."""
        short_tn = b_type.split(".")[-1]
        sz = _building_size(short_tn)
        rx0 = int(float(wx) - sz * 0.5)
        ry0 = int(float(wy) - sz * 0.5)
        res = {"rx0": rx0, "ry0": ry0, "in_dual": False, "exact_brick": False, "exact_core": False}
        if self.blueprint is None or self.expected_grid_ch < 28:
            return res
        ps = max(sz, 3)
        bp = self.blueprint.rasterize_patch_channels(rx0, ry0, size=ps)
        off = (sz - 1) // 2
        res["in_dual"] = bool(bp[0, off, off] >= 0.40)
        if sz == 2:
            sub = bp[0, 0:2, 0:2]
            res["exact_brick"] = bool(float(sub.min()) >= 0.70 and float(sub.max() - sub.min()) <= 0.05)
        if sz == 3:
            res["exact_core"] = bool(bp[2, 1, 1] > 0.85)
        return res

    def record_dispatched_placement(self, b_type: str, wx: float, wy: float) -> Dict[str, Any]:
        """Classifies and accumulates live blueprint alignment stats for a dispatched placement."""
        short_tn = b_type.split(".")[-1]
        hit = self.classify_blueprint_hit(b_type, wx, wy)
        if short_tn == "TentHouse":
            self.bp_stats["tent_total"] += 1
            if hit["in_dual"]:
                self.bp_stats["tent_in_dual"] += 1
            if hit["exact_brick"]:
                self.bp_stats["tent_exact_brick"] += 1
        elif short_tn in ("Market", "Bank", "WareHouse"):
            self.bp_stats["core_total"] += 1
            if hit["exact_core"]:
                self.bp_stats["core_exact"] += 1
        return hit

    @staticmethod
    def _stamp_points_disk(target: np.ndarray, pts: List[Tuple[int, int]], disk: Tuple[np.ndarray, np.ndarray], add: bool = False) -> None:
        dy, dx = disk
        for ly, lx in pts:
            ys = ly + dy
            xs = lx + dx
            ok = (ys >= 0) & (ys < PATCH_SIZE) & (xs >= 0) & (xs < PATCH_SIZE)
            if add:
                target[ys[ok], xs[ok]] += 1.0
            else:
                target[ys[ok], xs[ok]] = 1.0

    def build_inputs(
        self,
        probe: Dict[str, Any],
        cat: int,
        parsed: Dict[str, Any],
        obs: Dict[str, Any],
        days_to_win: float = 80.0,
    ) -> Tuple[np.ndarray, np.ndarray, np.ndarray]:
        """Constructs `(local_grid [1,23,48,48], cond_vec [1,42], legal_mask [1,48,48])`."""
        S = PATCH_SIZE
        x0 = int(probe["x0"])
        y0 = int(probe["y0"])

        terr = np.frombuffer(base64.b64decode(probe["terrainB64"]), dtype=np.uint8).reshape(S, S)
        objs = np.frombuffer(base64.b64decode(probe["objectsB64"]), dtype=np.uint8).reshape(S, S)
        flags = np.frombuffer(base64.b64decode(probe["flagsB64"]), dtype=np.uint8).reshape(S, S)
        ybuf_raw = np.frombuffer(base64.b64decode(probe["yieldB64"]), dtype=np.uint8).reshape(S, S).astype(np.float32)
        oil = (np.frombuffer(base64.b64decode(probe["oilB64"]), dtype=np.uint8).reshape(S, S) > 0).astype(np.float32)

        explored = (flags & 1) > 0
        playable = (flags & 2) > 0
        energy = (flags & 4) > 0
        legal_raw = (flags & 8) > 0
        default_sz = BLDG_FOOTPRINT[cat] if 0 <= cat < len(BLDG_FOOTPRINT) else 2
        probe_sz = int(probe.get("sizeW", 0) or 0)
        cur_sz = probe_sz if probe_sz in (1, 2, 3, 5) else default_sz
        legal, ybuf, shift = _align_raw_probe_to_sandbox(legal_raw, ybuf_raw, cur_sz)
        self._last_shift = shift
        exp_f = explored.astype(np.float32)

        bad_t = (terr == TERRAIN_WATER) | (terr == TERRAIN_SKY) | (terr == TERRAIN_ABYSS) | (terr == TERRAIN_NONE)
        bad_o = (objs == OBJ_MOUNTAIN) | (objs == OBJ_TREE) | (objs == OBJ_GOLD) | (objs == OBJ_STONE) | (objs == OBJ_IRON)
        real_blocked = explored & ((~playable) | bad_t | bad_o)
        blocked = (~explored) | real_blocked
        grass = (terr == TERRAIN_GRASS) & (~blocked)
        tree = objs == OBJ_TREE
        stone = objs == OBJ_STONE
        iron = objs == OBJ_IRON
        gold = objs == OBJ_GOLD

        # Stamp existing player buildings & auras into the 48x48 window using exact C# `ResolveBuildCellArea` truncation
        b_house = np.zeros((S, S), dtype=np.float32)
        house_c = np.zeros((S, S), dtype=np.float32)
        b_prod = np.zeros((S, S), dtype=np.float32)
        prod_w = np.zeros((S, S), dtype=np.float32)
        b_func = np.zeros((S, S), dtype=np.float32)
        b_power = np.zeros((S, S), dtype=np.float32)
        b_def = np.zeros((S, S), dtype=np.float32)
        b_wall = np.zeros((S, S), dtype=bool)
        farm_claimed = np.zeros((S, S), dtype=np.float32)
        market_pts: List[Tuple[int, int]] = []
        bank_pts: List[Tuple[int, int]] = []
        wh_pts: List[Tuple[int, int]] = []
        tower_pts: List[Tuple[int, int]] = []
        has_cc = 0.0
        cc_local_yx: Optional[Tuple[float, float]] = None
        opt_rects: List[Tuple[int, int, int, int, str]] = []
        gate_pts_in: List[Tuple[int, int]] = []

        b_dict = parsed.get("buildings") or {}
        for tn, blist in b_dict.items():
            sz = _building_size(tn)
            for b in blist:
                fx, fy = float(b["x"]), float(b["y"])
                sy0, sy1, sx0, sx1, aly, alx = _stamp_rect_trunc(fx, fy, sz, x0, y0)
                if tn == "CommandCenter":
                    cc_local_yx = (fy - y0 - 0.5, fx - x0 - 0.5)
                    if 10 <= alx <= 37 and 10 <= aly <= 37:
                        has_cc = 1.0
                if tn == "Market" and -14 <= alx < S + 14 and -14 <= aly < S + 14:
                    market_pts.append((aly, alx))
                elif tn == "Bank" and -14 <= alx < S + 14 and -14 <= aly < S + 14:
                    bank_pts.append((aly, alx))
                elif tn == "WareHouse" and -14 <= alx < S + 14 and -14 <= aly < S + 14:
                    wh_pts.append((aly, alx))
                elif tn in _TOWER_NAMES and -10 <= alx < S + 10 and -10 <= aly < S + 10:
                    tower_pts.append((aly, alx))

                if tn in _GATE_NAMES:
                    if -1 <= alx <= S and -1 <= aly <= S:
                        gate_pts_in.append((alx, aly))
                    continue
                if sy1 <= sy0 or sx1 <= sx0:
                    continue
                if int(b.get("id", 0)) < 0:
                    opt_rects.append((sy0, sy1, sx0, sx1, tn))
                if tn in _HOUSE_NAMES:
                    b_house[sy0:sy1, sx0:sx1] = 1.0
                    if 0 <= aly < S and 0 <= alx < S:
                        house_c[aly, alx] = 1.0
                elif tn in _PROD_NAMES:
                    b_prod[sy0:sy1, sx0:sx1] = 1.0
                    if 0 <= aly < S and 0 <= alx < S:
                        prod_w[aly, alx] += 50.0 if "Farm" in tn else 22.0
                    if "Farm" in tn:
                        fy0, fy1 = max(0, aly - 2), min(S, aly + 4)
                        fx0, fx1 = max(0, alx - 2), min(S, alx + 4)
                        farm_claimed[fy0:fy1, fx0:fx1] = 1.0
                        farm_claimed[sy0:sy1, sx0:sx1] = 0.0
                elif tn in _POWER_NAMES:
                    b_power[sy0:sy1, sx0:sx1] = 1.0
                elif tn in _DEF_NAMES:
                    b_def[sy0:sy1, sx0:sx1] = 1.0
                    if tn in _WALL_NAMES:
                        b_wall[sy0:sy1, sx0:sx1] = True
                else:
                    b_func[sy0:sy1, sx0:sx1] = 1.0

        for gx_g, gy_g in gate_pts_in:
            _stamp_gate_span(b_wall, gx_g, gy_g, b_def=b_def)

        # Mask exact overlapping anchors for optimistically dispatched (`id < 0`) batched buildings so Tent #2/#3
        # or Mill #2 never see a contradictory `legal=1` cell before C# executes the async command!
        if opt_rects:
            off_o = (cur_sz - 1) // 2
            leg_clean = legal.copy()
            for oy0, oy1, ox0, ox1, opt_tn in opt_rects:
                # Vanilla MillWood enforces SameBuildingMargin = 4 around existing MillWood footprints!
                pad_m = 4 if (cat == B_MILL and cur_sz == 2 and opt_tn == "MillWood") else 0
                by0 = max(0, oy0 - cur_sz + 1 + off_o - pad_m)
                by1 = min(S, oy1 + off_o + pad_m)
                bx0 = max(0, ox0 - cur_sz + 1 + off_o - pad_m)
                bx1 = min(S, ox1 + off_o + pad_m)
                if by1 > by0 and bx1 > bx0:
                    leg_clean[by0:by1, bx0:bx1] = False
            legal = leg_clean

        # Pure graph-topology guard: keep civilian buildings inside any completed sealed wall surrounding the CC
        if cat in _INSIDE_WALL_CATS and cc_local_yx is not None and int(b_wall.sum()) >= 2:
            cc_cy, cc_cx = cc_local_yx
            if -2.0 <= cc_cy <= S + 1.0 and -2.0 <= cc_cx <= S + 1.0:
                inside = _flood_fill_inside_walls(real_blocked | b_wall, cc_cy, cc_cx)
                if inside.any() and (legal & inside).any():
                    legal = legal & inside

        cur_day_i = int(obs.get("colonyDay", 0))
        b_occ = (b_house + b_prod + b_func + b_power + b_def) > 0.5
        u_dict_obs = parsed.get("units") or {}
        total_army_now = sum(len(v) for v in u_dict_obs.values()) if isinstance(u_dict_obs, dict) else 5

        # Compute live friendly troop guard field `[48, 48]` (`Ranger r=8.5`, `Soldier r=7.0`, `Sniper/Heavy r=10.0`)
        # so both safety boundaries and `SpatialPlacementUNet` v22 (`ch28: defended_control_field`) see true unit control!
        unit_cov = np.zeros((S, S), dtype=np.float32)
        if cc_local_yx is not None:
            d_cc_u0 = np.hypot(self._xx + 0.5 - cc_local_yx[1], self._yy + 0.5 - cc_local_yx[0])
            unit_cov = np.maximum(unit_cov, np.clip((12.5 - d_cc_u0) / 2.5, 0.0, 1.0).astype(np.float32))
        if isinstance(u_dict_obs, dict):
            u_r_map = {"Ranger": 8.5, "Soldier": 7.0, "Sniper": 10.0, "Heavy": 10.0}
            for u_cat, u_list in u_dict_obs.items():
                r_u_ctrl = u_r_map.get(u_cat, 8.0)
                for u_ent in (u_list or []):
                    if "x" not in u_ent or "y" not in u_ent:
                        continue
                    ux_l = float(u_ent["x"]) - x0 - 0.5
                    uy_l = float(u_ent["y"]) - y0 - 0.5
                    if -12.0 <= ux_l <= S + 12.0 and -12.0 <= uy_l <= S + 12.0:
                        du_g = np.hypot(self._xx - ux_l, self._yy - uy_l)
                        unit_cov = np.maximum(unit_cov, np.clip((r_u_ctrl + 1.5 - du_g) / 2.5, 0.0, 1.0).astype(np.float32))

        # Fix 1: Inner-core 3x3 facility slot reservation (1 active 5x5 clear pocket at a time:
        # reserve 1 slot for `WoodWorkshop` while `WoodWorkshop == 0`, or 1 slot for `SoldiersCenter`
        # once `Quarry > 0` / `stone >= 14` while `SoldiersCenter == 0`).
        if cat == B_HOUSE:
            eco_obs = obs.get("economy") or {}
            want_ww_slot = len(b_dict.get("WoodWorkshop") or []) == 0
            want_rax_slot = (len(b_dict.get("SoldiersCenter") or []) == 0) and (
                len(b_dict.get("Quarry") or []) > 0 or float(eco_obs.get("stone", 0.0)) >= 14.0 or not want_ww_slot
            )
            need_3x3 = 1 if (want_ww_slot or want_rax_slot) else 0
            if need_3x3 > 0 and legal.any():
                bp_dual = np.zeros((S, S), dtype=np.float32)
                if self.blueprint is not None and self.expected_grid_ch >= 28:
                    bp_dual = self.blueprint.rasterize_patch_channels(x0, y0, size=S)[0].astype(np.float32)
                cands_3x3: List[Tuple[float, int, int]] = []
                cc_ref_y, cc_ref_x = cc_local_yx if cc_local_yx is not None else (23.5, 23.5)
                for cy3 in range(2, S - 2):
                    for cx3 in range(2, S - 2):
                        if not bool(energy[cy3 - 1 : cy3 + 2, cx3 - 1 : cx3 + 2].all()):
                            continue
                        if bool(blocked[cy3 - 2 : cy3 + 3, cx3 - 2 : cx3 + 3].any()):
                            continue
                        if bool(b_occ[cy3 - 2 : cy3 + 3, cx3 - 2 : cx3 + 3].any()):
                            continue
                        d_cc = math.hypot(cx3 - cc_ref_x, cy3 - cc_ref_y)
                        if d_cc < 4.5 or d_cc > 16.5:
                            continue
                        brick_pen = float(bp_dual[cy3 - 1 : cy3 + 2, cx3 - 1 : cx3 + 2].mean()) * 8.0
                        cands_3x3.append((brick_pen + abs(d_cc - 8.5) * 0.4, cy3, cx3))
                cands_3x3.sort(key=lambda t: t[0])
                chosen_3x3: List[Tuple[int, int]] = []
                for _sc, cy3, cx3 in cands_3x3:
                    if all(abs(cy3 - oy) >= 5 or abs(cx3 - ox) >= 5 for oy, ox in chosen_3x3):
                        chosen_3x3.append((cy3, cx3))
                        if len(chosen_3x3) >= need_3x3 + 2:
                            break
                if chosen_3x3:
                    res_mask = np.zeros((S, S), dtype=bool)
                    for cy3, cx3 in chosen_3x3[:need_3x3]:
                        ry0, ry1 = max(0, cy3 - 3), min(S, cy3 + 3)
                        rx0, rx1 = max(0, cx3 - 3), min(S, cx3 + 3)
                        res_mask[ry0:ry1, rx0:rx1] = True
                    total_houses_now = sum(len(b_dict.get(hn) or []) for hn in _HOUSE_NAMES)
                    if (legal & (~res_mask)).any():
                        legal = legal & (~res_mask)
                    elif total_houses_now >= 8 and len(chosen_3x3) <= need_3x3:
                        legal = legal & (~res_mask)

        # Small-army (`< 10` units) fog-edge & unguarded-Runner safety buffer for fragile 60-HP Tents:
        # Allows Tents anywhere inside inner CC ring (<=14.5), OR actively troop-screened space (`unit_cov >= 0.45`
        # up to r<=21.0), OR defensive tower coverage, while staying off unexplored black fog & unguarded zombies!
        if (cur_day_i <= 5 or total_army_now < 10) and cat == B_HOUSE and legal.any():
            early_safe = np.ones((S, S), dtype=bool)
            max_tent_cc_r = 14.5 if cur_day_i <= 4 else 16.0
            outer_screen_r = 17.0 if total_army_now <= 5 else 21.0
            if cc_local_yx is not None:
                d_from_cc = np.hypot(self._xx + 0.5 - cc_local_yx[1], self._yy + 0.5 - cc_local_yx[0])
                # Require sustained multi-unit coverage (`unit_cov >= 0.85`, i.e. >=2 Rangers or Soldier+Ranger)
                # rather than `0.45` from a single transiently chasing Ranger before placing fragile 60-HP Tents outer!
                radial_ok = (d_from_cc <= max_tent_cc_r) | ((unit_cov >= 0.85) & (d_from_cc <= outer_screen_r))
                for tpy, tpx in tower_pts:
                    radial_ok = radial_ok | (np.hypot(self._xx - tpx, self._yy - tpy) <= 10.5)
                early_safe &= radial_ok
            unexp = ~explored
            if unexp.any():
                fog_near = unexp.copy()
                for _ in range(2):
                    nb = fog_near.copy()
                    nb[1:, :] |= fog_near[:-1, :]
                    nb[:-1, :] |= fog_near[1:, :]
                    nb[:, 1:] |= fog_near[:, :-1]
                    nb[:, :-1] |= fog_near[:, 1:]
                    fog_near = nb
                early_safe &= ~fog_near
            for row in (obs.get("visibleEnemies") or []):
                zt_h = int(row[0])
                zx_l = float(row[1]) - x0 - 0.5
                zy_l = float(row[2]) - y0 - 0.5
                dz_h = np.hypot(self._xx - zx_l, self._yy - zy_l)
                req_d_h = 12.5 if zt_h >= 1 else 7.5
                early_safe &= (dz_h >= req_d_h) | ((unit_cov >= 0.55) & (dz_h >= 7.5))
            total_houses_now_f4 = sum(len(b_dict.get(hn) or []) for hn in _HOUSE_NAMES)
            if (legal & early_safe).any():
                legal = legal & early_safe
            elif total_houses_now_f4 >= 10:
                legal = legal & early_safe
            elif cc_local_yx is not None:
                core_hug = np.hypot(self._xx + 0.5 - cc_local_yx[1], self._yy + 0.5 - cc_local_yx[0]) <= 11.5
                if (legal & core_hug).any():
                    legal = legal & core_hug

        # Prohibit wasting an EnergyWoodTower inside CC's own energy ring (`d < 8.5`), and enforce pure fog-honest
        # zombie collision safety (ZERO `tower_pts` / Ballista dependency and ZERO `d <= 15.5` artificial radius lock —
        # troop-cleared Stone/Wood deposits at r=16..25 are 100% buildable with 0 Ballistas!).
        if cat == B_TESLA and cc_local_yx is not None and legal.any():
            d_tes_cc = np.hypot(self._xx + 0.5 - cc_local_yx[1], self._yy + 0.5 - cc_local_yx[0])
            legal = legal & (d_tes_cc >= 8.5)
            if legal.any():
                tes_safe = np.ones((S, S), dtype=bool)
                unexp_t = ~explored
                if unexp_t.any():
                    fog_t1 = unexp_t.copy()
                    nb1 = fog_t1.copy()
                    nb1[1:, :] |= fog_t1[:-1, :]
                    nb1[:-1, :] |= fog_t1[1:, :]
                    nb1[:, 1:] |= fog_t1[:, :-1]
                    nb1[:, :-1] |= fog_t1[:, 1:]
                    tes_safe &= ~nb1
                twr_guard_m = np.zeros((S, S), dtype=bool)
                for tpy, tpx in tower_pts:
                    twr_guard_m |= np.hypot(self._xx - tpx, self._yy - tpy) <= 9.5
                defended_m = (unit_cov >= 0.50) | twr_guard_m
                for row in (obs.get("visibleEnemies") or []):
                    zt_t = int(row[0])
                    zx_t = float(row[1]) - x0 - 0.5
                    zy_t = float(row[2]) - y0 - 0.5
                    dz_t = np.hypot(self._xx - zx_t, self._yy - zy_t)
                    if zt_t >= 1:
                        tes_safe &= (dz_t >= 11.0) | (defended_m & (dz_t >= 6.5))
                    else:
                        tes_safe &= (dz_t >= 7.0) | (defended_m & (dz_t >= 5.0))
                legal = legal & tes_safe

        # Fog-honest black-fog & unguarded-zombie safety for ALL non-wall/non-tower civil/economic structures
        # (`MillWood`, `Hunter`, `Farm`, `Sawmill`, `Quarry`, `Workshop`, `Barracks`, etc.) when army < 14:
        # prevents stamping a loud 3x3 MillWood or HunterCottage 1 tile from dark-fog zombies while still allowing
        # troop-cleared Stone/Wood pockets (`unit_cov >= 0.45`, zero Ballista required!).
        if (
            (cur_day_i <= 10 or total_army_now < 14)
            and cat not in (B_HOUSE, B_TESLA, B_WALL, B_TOWER)
            and legal.any()
        ):
            econ_safe = np.ones((S, S), dtype=bool)
            unexp_e = ~explored
            if unexp_e.any():
                fog_e = unexp_e.copy()
                for _ in range(2):
                    nbe = fog_e.copy()
                    nbe[1:, :] |= fog_e[:-1, :]
                    nbe[:-1, :] |= fog_e[1:, :]
                    nbe[:, 1:] |= fog_e[:, :-1]
                    nbe[:, :-1] |= fog_e[:, 1:]
                    fog_e = nbe
                econ_safe &= ~fog_e
            twr_guard_e = np.zeros((S, S), dtype=bool)
            for tpy, tpx in tower_pts:
                twr_guard_e |= np.hypot(self._xx - tpx, self._yy - tpy) <= 10.0
            defended_e = (unit_cov >= 0.45) | twr_guard_e
            for row in (obs.get("visibleEnemies") or []):
                zt_e = int(row[0])
                zx_e = float(row[1]) - x0 - 0.5
                zy_e = float(row[2]) - y0 - 0.5
                dz_e = np.hypot(self._xx - zx_e, self._yy - zy_e)
                if zt_e >= 1:
                    econ_safe &= (dz_e >= 5.8) | (defended_e & (dz_e >= 5.0))
                else:
                    econ_safe &= (dz_e >= 5.2) | (defended_e & (dz_e >= 4.5))
            if (legal & econ_safe).any():
                legal = legal & econ_safe
                # Early skeleton-defense perimeter discipline: keep solitary Fisherman/Hunter/Mill inside a compact
                # defensible rim (`<= 19.5c` or actively troop/turret-covered `<= 24c`) whenever inner legal spots exist!
                if cat in (B_HUNTER, B_MILL) and (cur_day_i <= 8 and total_army_now < 12) and cc_local_yx is not None:
                    d_cc_e = np.hypot(self._xx + 0.5 - cc_local_yx[1], self._yy + 0.5 - cc_local_yx[0])
                    compact_e = (d_cc_e <= 19.5) | (defended_e & (d_cc_e <= 24.0))
                    if (legal & compact_e).any():
                        legal = legal & compact_e
            elif cc_local_yx is not None:
                inner_e = np.hypot(self._xx + 0.5 - cc_local_yx[1], self._yy + 0.5 - cc_local_yx[0]) <= 12.0
                legal = legal & inner_e

        market_aura = np.zeros((S, S), dtype=np.float32)
        bank_aura = np.zeros((S, S), dtype=np.float32)
        wh_aura = np.zeros((S, S), dtype=np.float32)
        tower_cov = np.zeros((S, S), dtype=np.float32)
        if market_pts:
            self._stamp_points_disk(market_aura, market_pts, self.disk_13)
        if bank_pts:
            self._stamp_points_disk(bank_aura, bank_pts, self.disk_13)
        if wh_pts:
            self._stamp_points_disk(wh_aura, wh_pts, self.disk_13)
        if tower_pts:
            self._stamp_points_disk(tower_cov, tower_pts, self.disk_twr, add=True)

        # Fog-honest zombie heat from `obs["visibleEnemies"]` (`[zt, ex, ey, isWatched]`)
        raw_h = np.zeros((S + 16, S + 16), dtype=np.float32)
        for row in (obs.get("visibleEnemies") or []):
            zt = int(row[0])
            ex = int(round(float(row[1]))) - x0 + 8
            ey = int(round(float(row[2]))) - y0 + 8
            if 0 <= ex < S + 16 and 0 <= ey < S + 16:
                wt = _LIVE_ZT_BTK[zt] if 0 <= zt < len(_LIVE_ZT_BTK) else 1.5
                raw_h[ey, ex] += wt
        z_heat = np.tanh(_separable_blur(raw_h, _GAUSS_9)[8 : 8 + S, 8 : 8 + S] / 1.8).astype(np.float32) * exp_f

        # Natural two-sided chokepoint band (passive geometry observation — NEVER treat black fog as mountain,
        # and anchor the ring on the true CC when the probe window is shifted near the CC!)
        use_cc_center = cc_local_yx is not None and math.hypot(cc_local_yx[0] - 23.5, cc_local_yx[1] - 23.5) <= 22.0
        ref_yx = cc_local_yx if use_cc_center else (23.5, 23.5)
        blk_pad = np.pad(real_blocked, 5, mode="constant", constant_values=False)
        choke_band = compute_choke_band(blk_pad, z_heat, center_yx=ref_yx) * exp_f
        dist_map = (
            np.clip(np.hypot(self._xx - ref_yx[1], self._yy - ref_yx[0]) / 24.0, 0.0, 1.5).astype(np.float32)
            if use_cc_center
            else self.dist_center
        )

        # Exact hover preview channel matching `BatchPlacementSandbox._refresh_legal_and_preview`
        preview = np.zeros((S, S), dtype=np.float32)
        if cat == B_HOUSE:
            preview = 0.5 * market_aura + 0.5 * bank_aura
        elif cat == B_HUNTER:
            preview = np.clip(ybuf / 22.0, 0.0, 1.0)
        elif cat == B_FARM:
            preview = np.clip(ybuf / 64.0, 0.0, 1.0)
        elif cat == B_SAWMILL:
            preview = np.clip(ybuf / 20.0, 0.0, 1.0)
        elif cat == B_QUARRY_STONE:
            preview = np.clip(ybuf / 14.0, 0.0, 1.0)
        elif cat == B_QUARRY_IRON:
            preview = np.clip(ybuf / 12.0, 0.0, 1.0)
        elif cat == B_OIL:
            preview = (ybuf > 0).astype(np.float32)
        elif cat == B_TESLA:
            unpow = (~energy) & explored
            eco_p = obs.get("economy") or {}
            br_p = obs.get("buildCmdsReady") or {}
            zero_saw_p = (len(b_dict.get("Sawmill") or []) == 0) and (float(eco_p.get("woodProd", 0.0)) <= 0.1)
            ex_p = obs.get("executedTechs")
            has_farm_tech = ("ZX.Commands.TechFarms" in ex_p) if ex_p is not None else (
                bool(br_p.get("ZX.Entities.Farm", False)) or (len(b_dict.get("Farm") or []) > 0)
            )
            need_farm_grass = has_farm_tech and (len(b_dict.get("Farm") or []) < 2 or float(eco_p.get("foodFree", 20.0)) < 12.0)
            need_st_boost = 6.5 if len(b_dict.get("Quarry") or []) == 0 else 2.2
            need_wd_boost = 14.0 if zero_saw_p else (2.5 if len(b_dict.get("Sawmill") or []) < 2 else 0.6)
            need_grass_boost = 3.5 if need_farm_grass else 0.5
            open_w = 0.35 if zero_saw_p else 1.0
            val_tile = unpow.astype(np.float32) * (
                (~blocked).astype(np.float32) * open_w
                + grass.astype(np.float32) * need_grass_boost
                + tree.astype(np.float32) * need_wd_boost
                + stone.astype(np.float32) * need_st_boost
                + iron.astype(np.float32) * 2.4
                + oil * 3.0
            )
            preview = np.clip(_np_fft_conv_same(val_tile, self.k_tesla) / 220.0, 0.0, 1.0)
        mb_div = 80.0 if self.expected_grid_ch >= 28 else 56.0
        if cat == B_MARKET:
            uncov = house_c * (1.0 - market_aura)
            preview = np.clip(_np_fft_conv_same(uncov, self.k_aura13) / mb_div, 0.0, 1.0)
        elif cat == B_BANK:
            uncov = house_c * (1.0 - bank_aura)
            preview = np.clip(_np_fft_conv_same(uncov, self.k_aura13) / mb_div, 0.0, 1.0)
        elif cat == B_WAREHOUSE:
            uncov = prod_w * (1.0 - wh_aura)
            preview = np.clip(_np_fft_conv_same(uncov, self.k_aura13) / 160.0, 0.0, 1.0)
        elif cat == B_WALL:
            preview = _compute_wall_span_preview_np(real_blocked | b_wall, max_half=9) * exp_f
        elif cat == B_TOWER:
            w_cov = np.where(tower_cov < 0.5, 1.0, np.where(tower_cov < 1.5, 0.35, 0.0)).astype(np.float32)
            tgt_v = w_cov * (b_wall.astype(np.float32) * 2.0 + z_heat * 0.9 + choke_band * 0.4)
            preview = np.clip(_np_fft_conv_same(tgt_v, self.k_tower) / 30.0, 0.0, 1.0)
        preview *= legal.astype(np.float32)

        base_ch = [
            blocked.astype(np.float32) * exp_f,
            grass.astype(np.float32) * exp_f,
            tree.astype(np.float32) * exp_f,
            stone.astype(np.float32) * exp_f,
            iron.astype(np.float32) * exp_f,
            gold.astype(np.float32) * exp_f,
            oil * exp_f,
            exp_f,
            b_house,
            b_prod,
            b_func,
            b_power,
            b_def,
            energy.astype(np.float32),
            market_aura,
            bank_aura,
            wh_aura,
            z_heat,
            farm_claimed * (~blocked).astype(np.float32),
            dist_map,
            legal.astype(np.float32),
            preview,
            choke_band,
        ]
        if self.expected_grid_ch >= 28:
            if self.blueprint is not None:
                bp_arr = self.blueprint.rasterize_patch_channels(x0, y0, size=S).astype(np.float32)
            else:
                bp_arr = np.zeros((5, S, S), dtype=np.float32)
            for k_bp in range(5):
                base_ch.append(bp_arr[k_bp])
        if self.expected_grid_ch >= 29:
            twr_f_c = (tower_cov > 0).astype(np.float32)
            raw_ctrl_c = np.maximum(unit_cov, twr_f_c)
            ctrl_field = np.clip(raw_ctrl_c - 0.75 * z_heat * (1.0 - twr_f_c), 0.0, 1.0).astype(np.float32) * exp_f
            base_ch.append(ctrl_field)
        grid = np.stack(base_ch[: self.expected_grid_ch], axis=0)[None, :, :, :].astype(np.float32)

        # Build 42-dim conditioning vector
        cond = np.zeros((1, COND_DIM), dtype=np.float32)
        cond[0, cat] = 1.0
        cur_day = float(obs.get("colonyDay", 0))
        prog = float(np.clip(cur_day / max(20.0, float(days_to_win)), 0.0, 1.0))
        n_h_local = float(house_c.sum())
        n_mkt = len(market_pts)
        n_bnk = len(bank_pts)
        n_wh = len(wh_pts)
        n_farms = len(b_dict.get("Farm") or []) + len(b_dict.get("AdvancedFarm") or [])
        n_mills = len(b_dict.get("MillWood") or []) + len(b_dict.get("MillIron") or [])
        n_saws = len(b_dict.get("Sawmill") or [])
        h_div = 80.0 if self.expected_grid_ch >= 28 else 60.0
        cond[0, 16] = float(np.clip((h_div - n_h_local) / h_div, 0.0, 1.0))
        cond[0, 17] = float(np.clip((2.0 - len(b_dict.get("HunterCottage") or [])) / 4.0, 0.0, 1.0))
        cond[0, 18] = float(np.clip((5.0 - n_farms) / 5.0, 0.0, 1.0))
        cond[0, 19] = float(np.clip((3.0 - n_saws) / 3.0, 0.0, 1.0))
        cond[0, 20] = float(np.clip((2.0 - len(b_dict.get("Quarry") or [])) / 3.0, 0.0, 1.0))
        cond[0, 21] = float(np.clip((1.0 - len(b_dict.get("OilPlatform") or [])) / 2.0, 0.0, 1.0))
        cond[0, 22] = float(np.clip(1.0 - prog, 0.1, 1.0))
        cond[0, 23] = float(np.clip((4.0 - n_mills) / 4.0, 0.0, 1.0))
        cond[0, 24] = float(np.clip((4.0 - len(b_dict.get("SoldiersCenter") or []) - len(b_dict.get("WoodWorkshop") or [])) / 4.0, 0.0, 1.0))
        cond[0, 25] = 1.0 if n_mkt == 0 else 0.0
        cond[0, 26] = 1.0 if n_bnk == 0 else 0.0
        cond[0, 27] = float(np.clip(((1.0 if n_wh == 0 else 0.0) + 4.0 * (1.0 - prog)) / 6.0, 0.0, 1.0))

        eco = obs.get("economy") or {}
        food_free = float(eco.get("foodFree", 10.0))
        walk_cnt = max(100.0, float(((~blocked) & explored).sum()))
        occ_cnt = float(((b_house + b_prod + b_func + b_power + b_def) > 0.5).sum())
        cond[0, 28] = prog
        cond[0, 29] = has_cc
        cond[0, 30] = 1.0 if cat >= NUM_ECON_TYPES else 0.0
        cond[0, 31] = float(np.clip(1.0 - food_free / 40.0, 0.0, 1.0))
        cond[0, 32] = float(np.clip(1.0 - float(energy.sum()) / (walk_cnt + 200.0), 0.0, 1.0))
        cond[0, 33] = float(np.clip(occ_cnt / walk_cnt, 0.0, 1.0))

        outer = probe.get("outerDir") or [0.0] * 8
        for k in range(min(8, len(outer))):
            cond[0, 34 + k] = float(outer[k])

        return grid, cond, legal[None, :, :].astype(bool)

    def select_spot(
        self,
        probe: Dict[str, Any],
        b_type: str,
        parsed: Dict[str, Any],
        obs: Dict[str, Any],
        min_iron: int = 0,
        days_to_win: float = 80.0,
        top_k: int = 3,
        macro_ort_inputs: Optional[Dict[str, np.ndarray]] = None,
        guard_sectors: Optional[List[Tuple[float, float, bool]]] = None,
    ) -> Optional[Dict[str, Any]]:
        self.calls += 1
        cat = LIVE_TYPE_TO_CAT.get(b_type)
        if cat is None or not probe or not probe.get("ok") or int(probe.get("legalCount", 0)) <= 0:
            self.fallbacks += 1
            return None
        if cat == B_QUARRY_STONE and min_iron > 0:
            cat = B_QUARRY_IRON

        grid, cond, legal = self.build_inputs(probe, cat, parsed, obs, days_to_win=days_to_win)
        if not bool(legal.any()):
            # Raw C# probe had legal tiles, but our safety filters (3x3 reservation / small-army fog shield)
            # intentionally rejected all candidates — signal caller NOT to bypass safety via C# FindBuildSpot!
            return {"found": False, "rejected_by_safety": True}

        t0 = time.perf_counter()
        if self.is_fused:
            assert macro_ort_inputs is not None, "Fused placement controller requires macro_ort_inputs"
            feed = dict(macro_ort_inputs)
            feed["local_grid"] = grid
            feed["cond_vec"] = cond
            feed["legal_mask"] = legal
            logits = self.sess.run(["placement_logits"], feed)[0]
        else:
            logits, _val = self.sess.run(None, {"local_grid": grid, "cond_vec": cond, "legal_mask": legal})
        dt_ms = (time.perf_counter() - t0) * 1000.0
        self.infer_ms_list.append(dt_ms)

        flat_l = np.where(legal.reshape(-1), logits[0], -1e9)
        # Legacy 23/28-ch models (or explicit `guard_sectors` unit-test callers) apply `guard_sectors`;
        # 29-ch `Placement v22` in live matches passes `guard_sectors=None` and reads `local_grid[:, 28]` directly!
        if cat == B_HOUSE and (self.expected_grid_ch < 29 or guard_sectors):
            day_p1 = float(obs.get("colonyDay", 0.0))
            u_dict_p1 = parsed.get("units") or {}
            tot_arm_p1 = sum(len(v) for v in u_dict_p1.values()) if isinstance(u_dict_p1, dict) else 0
            b_dict_p1 = parsed.get("buildings") or {}
            has_static_def_p1 = any(
                len(b_dict_p1.get(dn) or []) > 0
                for dn in ("WallWood", "WallStone", "Ballista", "ShockingTower", "Executor")
            )
            cc_list_p1 = b_dict_p1.get("CommandCenter") or []
            if day_p1 < 10.0 and tot_arm_p1 < 10 and cc_list_p1:
                ccx_p1 = float(cc_list_p1[0]["x"])
                ccy_p1 = float(cc_list_p1[0]["y"])
                x0_p1 = int(probe["x0"])
                y0_p1 = int(probe["y0"])
                sh_p1 = int(getattr(self, "_last_shift", 0))
                wx_g = x0_p1 + self._xx + sh_p1
                wy_g = y0_p1 + self._yy + sh_p1
                dx_g = wx_g - ccx_p1
                dy_g = wy_g - ccy_p1
                r_cc_g = np.hypot(dx_g, dy_g)
                pen_total = np.zeros_like(r_cc_g, dtype=np.float32)
                if guard_sectors:
                    ang_g = np.arctan2(dy_g, dx_g)
                    s_angs = np.array([float(s[0]) for s in guard_sectors], dtype=np.float32)
                    # Even a Ballista/Wall sector only shields behind its own guard_r (capped <= 17.0 early);
                    # NEVER treat 1 Ballista as infinite r=99 safe radius or tents will spawn at r=22 in wild fog!
                    s_rads = np.array(
                        [
                            min(17.0, max(10.0, float(s[1]) - 1.0)) if bool(s[2]) else min(15.5, max(10.0, float(s[1]) - 2.0))
                            for s in guard_sectors
                        ],
                        dtype=np.float32,
                    )
                    # Circular angular distance `[S, S, K_sec]` -> nearest sector safe radius per tile
                    diff_a = np.abs(np.arctan2(np.sin(ang_g[:, :, None] - s_angs[None, None, :]), np.cos(ang_g[:, :, None] - s_angs[None, None, :])))
                    near_si = np.argmin(diff_a, axis=-1)
                    safe_r_g = s_rads[near_si]
                    if bool((legal[0] & (r_cc_g <= safe_r_g + 0.5)).any()):
                        pen_total += 2.5 * np.maximum(0.0, r_cc_g - safe_r_g)
                if day_p1 < 10.0 and tot_arm_p1 < 10 and bool((legal[0] & (r_cc_g <= 14.5)).any()):
                    pen_total += 0.35 * np.maximum(0.0, r_cc_g - 13.5)
                if bool((pen_total > 0.0).any()):
                    flat_l = np.where(legal.reshape(-1), flat_l - pen_total.reshape(-1), -1e9)
        legal_cnt = int(legal.sum())
        k = min(max(1, top_k), legal_cnt)
        top_idx = np.argpartition(flat_l, -k)[-k:]
        top_idx = top_idx[np.argsort(flat_l[top_idx])[::-1]]

        x0 = int(probe["x0"])
        y0 = int(probe["y0"])
        shift = int(getattr(self, "_last_shift", 0))
        cands = [
            (float(x0 + int(idx % PATCH_SIZE) + shift), float(y0 + int(idx // PATCH_SIZE) + shift))
            for idx in top_idx
            if flat_l[idx] > -1e8
        ]
        if not cands:
            self.fallbacks += 1
            return None

        self.hits += 1
        self.per_type_hits[b_type.split(".")[-1]] += 1
        return {
            "found": True,
            "x": cands[0][0],
            "y": cands[0][1],
            "sizeW": int(probe.get("sizeW", 2)),
            "sizeH": int(probe.get("sizeH", 2)),
            "candidates": cands,
            "infer_ms": round(dt_ms, 3),
            "source": "neural_placement",
        }

    def get_summary(self) -> Dict[str, Any]:
        out: Dict[str, Any] = {
            "onnx": self.onnx_path.name,
            "calls": self.calls,
            "hits": self.hits,
            "fallbacks": self.fallbacks,
            "mean_infer_ms": round(float(np.mean(self.infer_ms_list)), 3) if self.infer_ms_list else 0.0,
            "p95_infer_ms": round(float(np.percentile(self.infer_ms_list, 95)), 3) if self.infer_ms_list else 0.0,
            "per_type_hits": dict(self.per_type_hits.most_common()),
        }
        tt = self.bp_stats["tent_total"]
        ct = self.bp_stats["core_total"]
        if tt > 0 or ct > 0:
            out["bp_alignment"] = {
                **self.bp_stats,
                "tent_in_dual_pct": round(100.0 * self.bp_stats["tent_in_dual"] / max(1, tt), 1),
                "tent_exact_brick_pct": round(100.0 * self.bp_stats["tent_exact_brick"] / max(1, tt), 1),
                "core_exact_pct": round(100.0 * self.bp_stats["core_exact"] / max(1, ct), 1) if ct > 0 else None,
            }
        return out
