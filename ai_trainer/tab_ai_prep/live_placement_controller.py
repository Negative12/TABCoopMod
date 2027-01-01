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
import os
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
    B_FISHERMAN,
    B_HOUSE,
    B_HUNTER,
    B_MARKET,
    B_MILL,
    B_OIL,
    B_POWER_PLANT,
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
    COND_ENERGY_SCARC_IDX,
    COND_FOOD_SCARC_IDX,
    COND_HAS_CC_IDX,
    COND_IS_DEF_IDX,
    COND_MACRO_START,
    COND_OCC_FRAC_IDX,
    COND_OUTER_START,
    COND_PROG_IDX,
    GRID_CHANNELS,
    LIVE_TYPE_TO_CAT,
    NUM_ECON_TYPES,
    TESLA_ENERGY_R,
    TOWER_RANGE_R,
)

# Unified vanilla ZOMBIE_BTK weights matching `map_schema.py` & `ControlServer.cs` (0..7, 8=nest)
_LIVE_ZT_BTK = (1.0, 1.6, 1.8, 6.0, 3.0, 3.0, 65.0, 150.0, 45.0)

_HOUSE_NAMES = {"TentHouse", "CottageHouse", "StoneHouse"}
_PROD_NAMES = {"HunterCottage", "FishermanCottage", "Farm", "AdvancedFarm", "Sawmill", "Quarry", "AdvancedQuarry", "OilPlatform"}
_POWER_NAMES = {"CommandCenter", "EnergyWoodTower", "EnergyIronTower"}
_DEF_NAMES = {
    "WallWood", "WallStone", "GateWood", "GateStone",
    "Ballista", "Executor", "ShockingTower",
    "WatchTowerWood", "WatchTowerStone",
    "TrapStakes", "TrapBlades",
}
_TOWER_NAMES = {"Ballista", "Executor", "ShockingTower"}
_WALL_NAMES = {"WallWood", "WallStone", "GateWood", "GateStone"}
_GATE_NAMES = {"GateWood", "GateStone"}
_TRAP_NAMES = {"TrapStakes", "TrapBlades"}
_SIZE4_NAMES = {"WoodWorkshop", "StoneWorkshop", "Foundry", "WareHouse", "TheInn", "TheAcademy", "TheVictorious"}
_SIZE3_NAMES = {"SoldiersCenter", "AdvancedUnitCenter", "Market", "Bank", "PowerPlant"}
_SIZE1_NAMES = {
    "WallWood", "WallStone", "GateWood", "GateStone", "TrapStakes", "TrapBlades",
    "HunterCottage", "FishermanCottage", "EnergyWoodTower", "EnergyIronTower",
    "LookoutTower", "RadarTower", "WatchTowerWood", "WatchTowerStone",
}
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
    if tn in ("CommandCenter", "TheSpire", "TheTransmutator"):
        return 5
    if tn == "TheCrystalPalace":
        return 6
    if tn in _SIZE4_NAMES:
        return 4
    if tn in _SIZE3_NAMES:
        return 3
    if tn in _SIZE1_NAMES:
        return 1
    return 2


def _stamp_rect_trunc(fx: float, fy: float, sz: int, x0: int, y0: int) -> Tuple[int, int, int, int, int, int]:
    """Matches C# `GameBridge.ResolveBuildCellArea` (`Rectangle.Truncate(pos - size * 0.5f)`).

    Uses `floor(f - sz*0.5 + 1e-4)` so both exact integer optimistic queries AND float-epsilon live
    entity positions align with 0.00-tile error for ALL `sz in (1, 2, 3, 4, 5, 6)`.
    Returns `(sy0, sy1, sx0, sx1, aly, alx)` where `(aly, alx)` is the exact `BatchPlacementSandbox`
    anchor cell (`rect_min + (sz - 1) // 2`).
    """
    S = PATCH_SIZE
    rx0 = int(math.floor(fx - sz * 0.5 + 1e-4))
    ry0 = int(math.floor(fy - sz * 0.5 + 1e-4))
    ly0 = ry0 - y0
    lx0 = rx0 - x0
    off = (sz - 1) // 2
    return max(0, ly0), min(S, ly0 + sz), max(0, lx0), min(S, lx0 + sz), ly0 + off, lx0 + off


def _align_raw_probe_to_sandbox(
    legal_raw: np.ndarray, ybuf_raw: np.ndarray, cur_sz: int
) -> Tuple[np.ndarray, np.ndarray, int]:
    """Aligns C# `AiLocalGrid48Tool` integer `(wx, wy)` queries to `BatchPlacementSandbox` anchors.

    For ALL `cur_sz in (1, 2, 3, 4, 5)`, `Rectangle.Truncate(wx - cur_sz * 0.5) + (cur_sz - 1) // 2 == wx - 1`.
    Shifting the grid by `(-1, -1)` aligns `legal` and `ybuf` with `0.00`-tile offset against stamped
    building footprints, terrain, and energy; callers add `shift` back to return the exact validated `(wx, wy)`.
    """
    if cur_sz in (1, 2, 3, 4, 5) and bool(legal_raw[1:, 1:].any()):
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
    allow_near_wall: bool = False,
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
        # Reject meaningless duplicate parallel walls right next to an existing wall line (unless upgrading/double-walling)
        if not allow_near_wall:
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
        # Exact vanilla `EnhancerCellArea = CellArea.Enlarge(12)`:
        # - Market / Bank (3x3): 27x27 cell aura (`[-13..+13]`); 26x26 valid 2x2 house anchors (`k_aura27_2x2`)
        # - WareHouse (4x4, anchor off=1): 28x28 cell aura (`[-13..+14]`); 28x28 for 1x1 targets, 27x27 for 2x2 targets!
        _ar_i = int(math.floor(AURA_RADIUS))  # 13 -> [-13..+13] = 27x27 = 729 cells!
        _sy, _sx = np.mgrid[-_ar_i : _ar_i + 1, -_ar_i : _ar_i + 1]
        self.disk_13 = (_sy.reshape(-1), _sx.reshape(-1))
        _wy, _wx = np.mgrid[-13:15, -13:15]
        self.disk_wh28 = (_wy.reshape(-1), _wx.reshape(-1))
        self.disk_twr = _np_disk_offsets(TOWER_RANGE_R, 0.5)
        # Strict integer `< 9` Tesla disk (`dx^2 + dy^2 < 81`, 249 cells, matching `placement_sandbox.py` 1:1!)
        _ty, _tx = np.mgrid[-8:9, -8:9]
        self.k_tesla = ((_tx * _tx + _ty * _ty) < 81).astype(np.float32)
        self.k_aura13 = np.ones((2 * _ar_i + 1, 2 * _ar_i + 1), dtype=np.float32)
        ka26 = np.zeros((27, 27), dtype=np.float32)
        ka26[0:26, 0:26] = 1.0
        self.k_aura27_2x2 = ka26
        kw28 = np.zeros((29, 29), dtype=np.float32)
        kw28[1:29, 1:29] = 1.0
        self.k_wh_aura28 = kw28
        kw27 = np.zeros((29, 29), dtype=np.float32)
        kw27[1:28, 1:28] = 1.0
        self.k_wh_aura28_2x2 = kw27
        fp2 = np.zeros((3, 3), dtype=np.float32)
        fp2[1:3, 1:3] = 1.0
        self.k_fp2 = fp2
        self.k_tower = _np_disk_kernel(TOWER_RANGE_R, 0.5)

        # Auto-detect ONNX grid channels (23/28/29/31) AND cond_vec dim (legacy 42 vs pure-vanilla 44)
        self.expected_grid_ch = GRID_CHANNELS
        self.expected_cond_dim = COND_DIM
        for inp in self.sess.get_inputs():
            if inp.name == "local_grid" and len(inp.shape) >= 2 and isinstance(inp.shape[1], int):
                self.expected_grid_ch = int(inp.shape[1])
            elif inp.name == "cond_vec" and len(inp.shape) >= 2 and isinstance(inp.shape[1], int):
                self.expected_cond_dim = int(inp.shape[1])
        self.blueprint: Optional[Any] = None
        self.noise_mul: float = 1.0
        self.derule_mode: bool = os.environ.get("TAB_DERULE_PLACEMENT", "0") == "1"
        self.calls = 0
        self.hits = 0
        self.fallbacks = 0
        self.neural_skips = 0
        self.infer_ms_list: List[float] = []
        self.per_type_hits: Counter[str] = Counter()
        self.per_type_skips: Counter[str] = Counter()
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
        micro_pressure_pts: Optional[List[Tuple[float, float, float]]] = None,
    ) -> Tuple[np.ndarray, np.ndarray, np.ndarray]:
        """Constructs `(local_grid [1,C,48,48], cond_vec [1,42], legal_mask [1,48,48])`."""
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
        watched_c_bit = (flags & 16) > 0
        default_sz = BLDG_FOOTPRINT[cat] if 0 <= cat < len(BLDG_FOOTPRINT) else 2
        probe_sz = int(probe.get("sizeW", 0) or 0)
        cur_sz = probe_sz if probe_sz in (1, 2, 3, 4, 5) else default_sz
        legal, ybuf, shift = _align_raw_probe_to_sandbox(legal_raw, ybuf_raw, cur_sz)
        self._last_shift = shift
        exp_f = explored.astype(np.float32)

        bad_t = (terr == TERRAIN_WATER) | (terr == TERRAIN_SKY) | (terr == TERRAIN_ABYSS) | (terr == TERRAIN_NONE)
        bad_o = (objs == OBJ_MOUNTAIN) | (objs == OBJ_TREE) | (objs == OBJ_GOLD) | (objs == OBJ_STONE) | (objs == OBJ_IRON)
        real_blocked = explored & ((~playable) | bad_t | bad_o)
        # Live-parity wall anchors (matching `find_anchored_wall_line` & `placement_sandbox.py`: dense trees + mountains/water/impassable)
        is_tr_w = explored & (objs == OBJ_TREE)
        tr_nb_w = np.zeros((S, S), dtype=np.int32)
        tr_nb_w[1:, :] += is_tr_w[:-1, :]
        tr_nb_w[:-1, :] += is_tr_w[1:, :]
        tr_nb_w[:, 1:] += is_tr_w[:, :-1]
        tr_nb_w[:, :-1] += is_tr_w[:, 1:]
        wall_anchor = explored & ((~playable) | bad_t | (objs == OBJ_MOUNTAIN) | (is_tr_w & (tr_nb_w >= 2)))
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
        prod_1x1_w = np.zeros((S, S), dtype=np.float32)
        prod_2x2_w = np.zeros((S, S), dtype=np.float32)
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
                elif tn == "WareHouse" and -15 <= alx < S + 15 and -15 <= aly < S + 15:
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
                        if sz == 1:
                            prod_1x1_w[aly, alx] += 12.0
                        elif "Farm" in tn:
                            prod_2x2_w[aly, alx] += 48.0
                        else:
                            prod_2x2_w[aly, alx] += 20.0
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
        if (not self.derule_mode) and cat in _INSIDE_WALL_CATS and cc_local_yx is not None and int(b_wall.sum()) >= 2:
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
        # so `SpatialPlacementUNet` (`ch28: defended_control_field`) reflects REAL troops/turrets, NOT an unarmed CC!
        # Previously a fake `12.5c` CC halo lied that `VO19` NE `r=10.6c` zombie wall was 76% defended on `D00H00`!
        unit_cov = np.zeros((S, S), dtype=np.float32)
        if cc_local_yx is not None:
            d_cc_u0 = np.hypot(self._xx - cc_local_yx[1], self._yy - cc_local_yx[0])
            unit_cov = np.maximum(unit_cov, np.clip((6.0 - d_cc_u0) / 2.0, 0.0, 1.0).astype(np.float32))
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
        # once `Quarry > 0` / `stone >= 14` while `SoldiersCenter == 0`). Applies to all inner-core 2x2
        # fillers (`B_HOUSE`, `B_HUNTER`, `B_MILL`, `B_TESLA`) so Hunters/Mills/Teslas never plug the
        # last 3x3 pocket before `WoodWorkshop` or `SoldiersCenter` is placed!
        if (not self.derule_mode) and cat in (B_HOUSE, B_HUNTER, B_MILL, B_TESLA) and cur_sz <= 2:
            eco_obs = obs.get("economy") or {}
            want_ww_slot = len(b_dict.get("WoodWorkshop") or []) == 0
            want_rax_slot = (len(b_dict.get("SoldiersCenter") or []) == 0) and (
                len(b_dict.get("Quarry") or []) > 0 or float(eco_obs.get("stone", 0.0)) >= 14.0 or not want_ww_slot
            )
            want_mid_3x3 = (not want_ww_slot) and (cur_day_i >= 10) and (
                len(b_dict.get("StoneWorkshop") or []) == 0
                or len(b_dict.get("Market") or []) == 0
                or len(b_dict.get("WareHouse") or []) == 0
            )
            need_3x3 = 1 if (want_ww_slot or want_rax_slot or want_mid_3x3) else 0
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
                    elif cat == B_HOUSE and total_houses_now >= 8 and len(chosen_3x3) <= need_3x3:
                        legal = legal & (~res_mask)

        # Small-army (`< 10` units) fog-edge & unguarded-Runner safety buffer for fragile 60-HP Tents:
        # Allows Tents anywhere inside inner CC ring (<=14.5), OR actively troop-screened space (`unit_cov >= 0.45`
        # up to r<=21.0), OR defensive tower coverage, while staying off unexplored black fog & unguarded zombies!
        if (not self.derule_mode) and (cur_day_i <= 5 or total_army_now < 10) and cat == B_HOUSE and legal.any():
            early_safe = np.ones((S, S), dtype=bool)
            max_tent_cc_r = 14.5 if cur_day_i <= 4 else 16.0
            outer_screen_r = 17.0 if total_army_now <= 5 else 21.0
            if cc_local_yx is not None:
                d_from_cc = np.hypot(self._xx - cc_local_yx[1], self._yy - cc_local_yx[0])
                eco_h_now = obs.get("economy") or {}
                mid_twr_recov = (cur_day_i >= 10) and (len(tower_pts) >= 2 or float(eco_h_now.get("workersFree", 5.0)) <= 0.0)
                eff_tent_r = 20.0 if mid_twr_recov else max_tent_cc_r
                # Allow actively troop-screened space (`unit_cov >= 0.50`) out to `outer_screen_r` so tight 900% maps
                # (`VO19`) don't reject 13/25 inner Tent placements when a sentry guards that flank!
                radial_ok = (d_from_cc <= eff_tent_r) | ((unit_cov >= 0.50) & (d_from_cc <= outer_screen_r))
                twr_h_rad = 12.5 if mid_twr_recov else 10.5
                for tpy, tpx in tower_pts:
                    radial_ok = radial_ok | (np.hypot(self._xx - tpx, self._yy - tpy) <= twr_h_rad)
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
                if len(row) >= 4 and int(row[3]) == 0 and zt_h < 6:
                    continue
                zx_l = float(row[1]) - x0 - 0.5
                zy_l = float(row[2]) - y0 - 0.5
                dz_h = np.hypot(self._xx - zx_l, self._yy - zy_l)
                req_d_h = 12.5 if zt_h >= 1 else 7.5
                def_d_h = 7.5 if zt_h >= 1 else 6.0
                early_safe &= (dz_h >= req_d_h) | ((unit_cov >= 0.50) & (dz_h >= def_d_h))
            total_houses_now_f4 = sum(len(b_dict.get(hn) or []) for hn in _HOUSE_NAMES)
            if (legal & early_safe).any():
                legal = legal & early_safe
            elif total_houses_now_f4 >= 10:
                # Avoid permanent Day 15+ worker-lock deadlock when towers defend the colony:
                eco_fb_h = obs.get("economy") or {}
                if cur_day_i >= 10 and len(tower_pts) >= 2 and float(eco_fb_h.get("workersFree", 5.0)) <= 0.0:
                    twr_fb = np.zeros((S, S), dtype=bool)
                    for tpy, tpx in tower_pts:
                        twr_fb |= np.hypot(self._xx - tpx, self._yy - tpy) <= 13.5
                    if cc_local_yx is not None:
                        twr_fb |= np.hypot(self._xx - cc_local_yx[1], self._yy - cc_local_yx[0]) <= 18.0
                    z_ok_fb = np.ones((S, S), dtype=bool)
                    for row in (obs.get("visibleEnemies") or []):
                        zt_f = int(row[0])
                        if len(row) >= 4 and int(row[3]) == 0 and zt_f < 6:
                            continue
                        dz_f = np.hypot(self._xx - (float(row[1]) - x0 - 0.5), self._yy - (float(row[2]) - y0 - 0.5))
                        z_ok_fb &= dz_f >= (9.5 if zt_f >= 1 else 6.0)
                    legal = legal & twr_fb & z_ok_fb
                else:
                    legal = legal & early_safe
            elif cc_local_yx is not None:
                core_hug = np.hypot(self._xx - cc_local_yx[1], self._yy - cc_local_yx[0]) <= 11.5
                if (legal & core_hug).any():
                    legal = legal & core_hug

        # Protect the colony's unmined inner Stone vein from early building burial (`BR17` 0/10 & `FA21` 0/4 Quarry
        # failure fix): a 2x2 Quarry with BuildingMargin=1 needs 3 cells clear around `OBJ_STONE` so Tents, Hunters,
        # Mills, Workshops, Farms, and Teslas never plug the only buildable side of starting Stone while 0 Quarries exist!
        if (
            (not self.derule_mode)
            and cat in (B_HOUSE, B_HUNTER, B_MILL, B_WORKSHOP, B_TESLA, B_FARM, B_SAWMILL, B_TOWER)
            and len(b_dict.get("Quarry") or []) == 0
            and stone.any()
            and legal.any()
        ):
            st_halo = stone.copy()
            for _ in range(3):
                nb_s = st_halo.copy()
                nb_s[1:, :] |= st_halo[:-1, :]
                nb_s[:-1, :] |= st_halo[1:, :]
                nb_s[:, 1:] |= st_halo[:, :-1]
                nb_s[:, :-1] |= st_halo[:, 1:]
                st_halo = nb_s
            if (legal & (~st_halo)).any():
                legal = legal & (~st_halo)

        # Prohibit wasting an EnergyWoodTower inside CC's own energy ring (`d < 8.5`), and enforce pure fog-honest
        # zombie collision safety (ZERO `tower_pts` / Ballista dependency and ZERO `d <= 15.5` artificial radius lock —
        # troop-cleared Stone/Wood deposits at r=16..25 are 100% buildable with 0 Ballistas!).
        if (not self.derule_mode) and cat == B_TESLA and cc_local_yx is not None and legal.any():
            d_tes_cc = np.hypot(self._xx - cc_local_yx[1], self._yy - cc_local_yx[0])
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
                watched_t = (unit_cov >= 0.35) | (d_tes_cc <= 15.8)
                for bt_wt, bl_wt in b_dict.items():
                    if bt_wt in _WALL_NAMES or bt_wt in ("CommandCenter", "TrapStakes", "TrapBlades"):
                        continue
                    wr_bwt = 12.0 if bt_wt in ("Ballista", "ShockingTower", "Executor", "WatchTowerWood", "WatchTowerStone", "LookoutTower", "RadarTower") else 4.2
                    for bwt_i in (bl_wt or []):
                        if not bwt_i.get("enabled", False) or int(bwt_i.get("id", 0)) < 0:
                            continue
                        bx_lwt = float(bwt_i["x"]) - x0 - 0.5
                        by_lwt = float(bwt_i["y"]) - y0 - 0.5
                        if -14.0 <= bx_lwt <= S + 14.0 and -14.0 <= by_lwt <= S + 14.0:
                            watched_t = watched_t | (np.hypot(self._xx - bx_lwt, self._yy - by_lwt) <= wr_bwt)
                run_tes_r = 12.5 if (total_army_now > 0 and self.noise_mul >= 1.2) else 11.0
                run_tes_def = 7.5 if (total_army_now > 0 and self.noise_mul >= 1.2) else 6.5
                for row in (obs.get("visibleEnemies") or []):
                    zt_t = int(row[0])
                    if len(row) >= 4 and int(row[3]) == 0 and zt_t < 6:
                        continue
                    zx_t = float(row[1]) - x0 - 0.5
                    zy_t = float(row[2]) - y0 - 0.5
                    dz_t = np.hypot(self._xx - zx_t, self._yy - zy_t)
                    if zt_t >= 1:
                        tes_safe &= (dz_t >= run_tes_r) | (defended_m & (dz_t >= run_tes_def))
                    else:
                        tes_safe &= (dz_t >= 7.0) | (defended_m & (dz_t >= 5.0))
                if 0 < total_army_now <= 8:
                    # Fog-honest bright-vision & per-tile tower guard discipline (`FA21` 22.6c unguarded Runner-flank
                    # Tesla fix: 1 Ballista on the West choke MUST NOT disable safety on the East Runner frontier!).
                    tes_safe &= (watched_t | defended_m)
                    if total_army_now <= 6:
                        has_saw_t = len(b_dict.get("Sawmill") or []) >= 1
                        max_tes_r = 17.5 if self.noise_mul >= 1.2 else (16.8 if has_saw_t else 18.5)
                        max_tes_cov = 19.5 if self.noise_mul >= 1.2 else 19.0
                        tes_safe &= (
                            (d_tes_cc <= max_tes_r)
                            | twr_guard_m
                            | ((unit_cov >= 0.50) & (d_tes_cc <= max_tes_cov))
                        )
                legal = legal & tes_safe

        # Fog-honest black-fog & unguarded-zombie safety for ALL non-wall/non-tower civil/economic structures
        # (`MillWood`, `Hunter`, `Farm`, `Sawmill`, `Quarry`, `Workshop`, `Barracks`, etc.) when army < 14:
        # prevents stamping a loud 3x3 MillWood or HunterCottage 1 tile from dark-fog zombies while still allowing
        # troop-cleared Stone/Wood pockets (`unit_cov >= 0.45`, zero Ballista required!).
        if (
            (not self.derule_mode)
            and (cur_day_i <= 10 or total_army_now < 14)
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
            watched_e = unit_cov >= 0.35
            if cc_local_yx is not None:
                watched_e = watched_e | (np.hypot(self._xx - cc_local_yx[1], self._yy - cc_local_yx[0]) <= 15.8)
            for bt_w, bl_w in b_dict.items():
                if bt_w in _WALL_NAMES or bt_w in ("CommandCenter", "TrapStakes", "TrapBlades"):
                    continue
                wr_bw = 12.0 if bt_w in ("Ballista", "ShockingTower", "Executor", "WatchTowerWood", "WatchTowerStone", "LookoutTower", "RadarTower") else 4.2
                for bw_i in (bl_w or []):
                    if not bw_i.get("enabled", False) or int(bw_i.get("id", 0)) < 0:
                        continue
                    bx_lw = float(bw_i["x"]) - x0 - 0.5
                    by_lw = float(bw_i["y"]) - y0 - 0.5
                    if -14.0 <= bx_lw <= S + 14.0 and -14.0 <= by_lw <= S + 14.0:
                        watched_e = watched_e | (np.hypot(self._xx - bx_lw, self._yy - by_lw) <= wr_bw)
            is_fixed_vein_cat = cat in (B_SAWMILL, B_QUARRY_STONE, B_QUARRY_IRON, B_OIL)
            inner_z_safe = np.ones((S, S), dtype=bool)
            for row in (obs.get("visibleEnemies") or []):
                zt_e = int(row[0])
                # Ignore stale unwatched gray-fog mobile ghosts (`is_watched==0` and `zt < 6`) so an old wave
                # memory never permanently deadlocks Stone/Wood/Farm rebuilding on Day 15+ (`BR17` fix)!
                if len(row) >= 4 and int(row[3]) == 0 and zt_e < 6:
                    continue
                zx_e = float(row[1]) - x0 - 0.5
                zy_e = float(row[2]) - y0 - 0.5
                dz_e = np.hypot(self._xx - zx_e, self._yy - zy_e)
                if is_fixed_vein_cat:
                    if zt_e >= 1:
                        if total_army_now > 0:
                            if cat == B_SAWMILL:
                                r_clear_v = 7.2 if self.noise_mul >= 1.2 else 5.8
                                r_def_v = 5.5 if self.noise_mul >= 1.2 else 5.0
                            else:
                                r_clear_v = 11.5 if self.noise_mul >= 1.2 else 7.8
                                r_def_v = 7.5 if self.noise_mul >= 1.2 else 5.8
                            econ_safe &= (dz_e >= r_clear_v) | (twr_guard_e & (dz_e >= 5.5)) | ((unit_cov >= 0.65) & (dz_e >= r_def_v))
                        else:
                            econ_safe &= (dz_e >= 5.8) | (defended_e & (dz_e >= 5.0))
                    else:
                        econ_safe &= (dz_e >= (6.5 if (total_army_now > 0 and self.noise_mul >= 1.2) else 5.2)) | (defended_e & (dz_e >= 4.5))
                else:
                    if zt_e >= 1:
                        econ_safe &= (dz_e >= 12.0) | (twr_guard_e & (dz_e >= 7.5)) | ((unit_cov >= 0.65) & (dz_e >= 8.5))
                    else:
                        econ_safe &= (dz_e >= 7.8) | (twr_guard_e & (dz_e >= 5.2)) | ((unit_cov >= 0.65) & (dz_e >= 6.2))
                inner_z_safe &= dz_e >= (7.5 if zt_e >= 1 else 5.8)
            if (legal & econ_safe).any():
                legal = legal & econ_safe
            elif (legal & inner_z_safe).any():
                # Tight high-population 900% maps (`VO19` r=14c Walker wall): never fall back to completely
                # unfiltered tiles 4c from Walkers — keep >= 5.8c Walker / 7.5c Runner clearance!
                legal = legal & inner_z_safe
            elif cc_local_yx is not None:
                d_cc_fb = np.hypot(self._xx - cc_local_yx[1], self._yy - cc_local_yx[0])
                if (legal & (d_cc_fb <= 8.5)).any():
                    legal = legal & (d_cc_fb <= 8.5)
            if legal.any():
                # Fog-honest bright-vision discipline for free-placement civil structures (excluding fixed mineral/tree veins):
                # never drop a 1-hit-infectable Hunter/Mill/Farm/Facility foundation blindly into unwatched gray fog
                # (`~watched_e & ~defended_e`); on `B_HUNTER`, enforce this as a HARD fog-honest gate so saturating
                # watched perimeter grass cleanly triggers `hunter_fish_saturated -> TechFarms` instead of dropping
                # HunterCottage #15 blind into unwatched Runner territory (`d_cc = 23.3c` in `live_run91h`)!
                if cat not in (B_SAWMILL, B_QUARRY_STONE, B_QUARRY_IRON, B_OIL):
                    vis_or_def_e = watched_e | defended_e
                    if cat == B_HUNTER or (legal & vis_or_def_e).any():
                        legal = legal & vis_or_def_e
                # Early skeleton-defense perimeter discipline: keep free-placement Fisherman/Hunter/Mill compact inside
                # the defended inner core (`<= 14.5c` or per-tile `twr_guard_e`, fallback `<= 16.5c`) instead of stamping
                # a loud 3x3 MillWood at `17.8..22.5c` (`BR16`/`FA21`) on an unguarded flank!
                if cat in (B_HUNTER, B_MILL) and (cur_day_i <= 11 and total_army_now < 14) and cc_local_yx is not None:
                    d_cc_e = np.hypot(self._xx - cc_local_yx[1], self._yy - cc_local_yx[0])
                    if total_army_now <= 6:
                        tight_14 = ((d_cc_e <= 14.5) | twr_guard_e) & (watched_e | defended_e)
                        tight_16 = ((d_cc_e <= 16.5) | twr_guard_e) & (watched_e | defended_e)
                        if (legal & tight_14).any():
                            legal = legal & tight_14
                        elif (legal & tight_16).any():
                            legal = legal & tight_16
                        else:
                            legal = legal & tight_16
                    elif cat == B_HUNTER and len(tower_pts) == 0:
                        compact_e = (d_cc_e <= 15.8) | (watched_e & (d_cc_e <= 18.5)) | ((unit_cov >= 0.75) & (d_cc_e <= 20.5))
                        legal = legal & (watched_e | defended_e) & compact_e
                    else:
                        compact_e = (d_cc_e <= 15.8) | (watched_e & (d_cc_e <= 18.5)) | (defended_e & (d_cc_e <= 22.0)) | twr_guard_e
                        if (legal & compact_e).any():
                            legal = legal & compact_e
                elif (
                    cat in (B_WORKSHOP, B_BARRACKS, B_MARKET, B_BANK, B_WAREHOUSE)
                    and (cur_day_i <= 14 and total_army_now < 16)
                    and len(tower_pts) == 0
                    and cc_local_yx is not None
                ):
                    # Keep early `SoldiersCenter` / `WoodWorkshop` / core hubs safely inside the inner core (`<= 15.0c`,
                    # fallback `<= 18.0c` watched/defended) instead of dropping a 3x3 Barracks at `d_cc = 23.3c` on the
                    # outer Runner frontier (`live_run94a` D08H14 `SoldiersCenter [119.5, 152.5]` fix)!
                    d_cc_c = np.hypot(self._xx - cc_local_yx[1], self._yy - cc_local_yx[0])
                    core_in15 = (d_cc_c <= 15.0) & (watched_e | defended_e)
                    core_in18 = (d_cc_c <= 18.0) & (watched_e | defended_e)
                    if (legal & core_in15).any():
                        legal = legal & core_in15
                    elif (legal & core_in18).any():
                        legal = legal & core_in18
                elif (
                    cat in (B_SAWMILL, B_QUARRY_STONE, B_QUARRY_IRON)
                    and (0 < total_army_now <= 6)
                    and cc_local_yx is not None
                ):
                    # Real 5-unit skeleton opening (`0 < total_army_now <= 6`): use per-tile `twr_guard_e` (NEVER global
                    # `len(tower_pts) == 0`, which let `FA21` place Sawmill #5 at 22.2c East straight into Runners while
                    # Ballista #1 sat on the West choke!). Allow 1st/2nd Sawmill & Quarry #1 out to `22.8c`, while
                    # keeping redundant Sawmill #3+ compact inside `<= 17.5c` (or tower/troop covered)!
                    d_cc_v = np.hypot(self._xx - cc_local_yx[1], self._yy - cc_local_yx[0])
                    if cat == B_SAWMILL and len(b_dict.get("Sawmill") or []) >= 2:
                        legal = legal & ((d_cc_v <= 17.5) | twr_guard_e | (defended_e & (d_cc_v <= 20.5)))
                    else:
                        legal = legal & ((d_cc_v <= 22.8) | twr_guard_e | (defended_e & (d_cc_v <= 24.2)))
            elif (is_fixed_vein_cat or len(tower_pts) >= 1) and (legal & (watched_e | defended_e) & inner_z_safe).any():
                # Allow actively watched & zombie-clear veins or tower-defended sites beyond r=12c instead of
                # deadlocking Day 15+ colonies (`BR17` 41x Stone / 14x Farm failure fix)!
                legal = legal & (watched_e | defended_e) & inner_z_safe
            elif cc_local_yx is not None:
                inner_e = (np.hypot(self._xx - cc_local_yx[1], self._yy - cc_local_yx[0]) <= 12.0) & inner_z_safe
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
            self._stamp_points_disk(wh_aura, wh_pts, self.disk_wh28)
        if tower_pts:
            self._stamp_points_disk(tower_cov, tower_pts, self.disk_twr, add=True)

        # Fog-honest zombie heat from `obs["visibleEnemies"]` (`[zt, ex, ey, isWatched]`):
        # 1) Density blur `z_dens` matches `placement_dataset.py` full-map packed swarms;
        # 2) Single-zombie WatchRange frontier heat `z_spot` fixes the 30x fog-of-war attenuation bug where 1-2
        #    leading visible Walkers/Runners (hiding the un-fogged sea behind them) diluted to `z_heat = 0.014`
        #    under `_GAUSS_9 / 1.8`, making live zombies invisible to `SpatialPlacementUNet` (trained on `0.35..0.90`)!
        raw_h = np.zeros((S + 16, S + 16), dtype=np.float32)
        z_spot = np.zeros((S, S), dtype=np.float32)
        for row in (obs.get("visibleEnemies") or []):
            zt = int(row[0])
            # Fog-honest scouted memory: live watched enemies get full 1.0x heat; remembered gray-fog enemies
            # (`is_watched == 0`) that haven't been re-checked keep 0.55x memory heat (exact human map memory, zero fog cheat!)
            mem_w = 0.55 if (len(row) >= 4 and int(row[3]) == 0 and zt < 6) else 1.0
            ex_f = float(row[1]) - x0 - 0.5
            ey_f = float(row[2]) - y0 - 0.5
            ex = int(round(float(row[1]))) - x0 + 8
            ey = int(round(float(row[2]))) - y0 + 8
            if 0 <= ex < S + 16 and 0 <= ey < S + 16:
                wt = _LIVE_ZT_BTK[zt] if 0 <= zt < len(_LIVE_ZT_BTK) else 1.5
                raw_h[ey, ex] += wt * mem_w
            if -11.0 <= ex_f <= S + 11.0 and -11.0 <= ey_f <= S + 11.0:
                dz_sp = np.hypot(self._xx - ex_f, self._yy - ey_f)
                if zt >= 1:
                    # Fast Runners / Specials / Bosses: WatchRange & aggro halo (~0.95 at d<=3.5c, ~0.44 at d=7.0c)
                    sp_v = np.clip((10.0 - dz_sp) / 6.5, 0.0, 1.0).astype(np.float32) * (0.95 * mem_w)
                else:
                    # Slow Walkers: WatchRange bite halo (~0.85 at d<=2.5c, ~0.42 at d=5.0c)
                    sp_v = np.clip((7.5 - dz_sp) / 5.0, 0.0, 1.0).astype(np.float32) * (0.85 * mem_w)
                z_spot = np.maximum(z_spot, sp_v)
        # Narrow blurred `4x4` outer-frontier danger glow (`senseHalo.colonyOuterHeat`, strictly within 14.5c of
        # colony structures, zero pinpoint enemy coords & zero effect on `legal`): prevents placing 60-HP Tents/Hunters
        # 2 cells away from an unexplored 900% Runner/Walker carpet (`VO19 [138.5, 121.5]`)!
        outer_halo = (obs.get("senseHalo") or {}).get("colonyOuterHeat") or []
        for hrow in outer_halo:
            if len(hrow) < 3:
                continue
            hx_o = int(round(float(hrow[0]))) - x0 + 8
            hy_o = int(round(float(hrow[1]))) - y0 + 8
            if 0 <= hx_o < S + 16 and 0 <= hy_o < S + 16:
                raw_h[hy_o, hx_o] += float(hrow[2]) * 0.65
        z_dens = np.tanh(_separable_blur(raw_h, _GAUSS_9)[8 : 8 + S, 8 : 8 + S] / 1.8).astype(np.float32)
        z_heat = np.maximum(z_dens, z_spot) * exp_f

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

        # Exact hover preview channel matching `BatchPlacementSandbox._refresh_legal_and_preview` 1:1
        preview = np.zeros((S, S), dtype=np.float32)
        if cat == B_HOUSE:
            in_m2 = (_np_fft_conv_same(market_aura, self.k_fp2) >= 3.5).astype(np.float32)
            in_b2 = (_np_fft_conv_same(bank_aura, self.k_fp2) >= 3.5).astype(np.float32)
            preview = 0.5 * in_m2 + 0.5 * in_b2
        elif cat in (B_HUNTER, B_FISHERMAN):
            preview = np.clip(ybuf / 24.0, 0.0, 1.0)
        elif cat == B_FARM:
            preview = np.clip(ybuf / 64.0, 0.0, 1.0)
        elif cat == B_SAWMILL:
            preview = np.clip(ybuf / 30.0, 0.0, 1.0)
        elif cat in (B_QUARRY_STONE, B_QUARRY_IRON):
            preview = np.clip(ybuf / 16.0, 0.0, 1.0)
        elif cat == B_OIL:
            preview = (ybuf > 0).astype(np.float32)
        elif cat == B_TESLA:
            # Fog-honest pure-geometry newly powered conductive cells (`<9c` = 249 max; ZERO rule weights!)
            energy_cond = explored & playable & (~bad_t) & (objs != OBJ_MOUNTAIN) & (objs != OBJ_TREE)
            unpow = ((~energy) & energy_cond).astype(np.float32)
            preview = np.clip(_np_fft_conv_same(unpow, self.k_tesla) / 249.0, 0.0, 1.0)
        mb_div = 80.0 if self.expected_grid_ch >= 28 else 56.0
        if cat == B_MARKET:
            in_m2 = _np_fft_conv_same(market_aura, self.k_fp2) >= 3.5
            uncov = house_c * (~in_m2).astype(np.float32)
            preview = np.clip(_np_fft_conv_same(uncov, self.k_aura27_2x2) / mb_div, 0.0, 1.0)
        elif cat == B_BANK:
            in_b2 = _np_fft_conv_same(bank_aura, self.k_fp2) >= 3.5
            uncov = house_c * (~in_b2).astype(np.float32)
            preview = np.clip(_np_fft_conv_same(uncov, self.k_aura27_2x2) / mb_div, 0.0, 1.0)
        elif cat == B_WAREHOUSE:
            in_w2 = _np_fft_conv_same(wh_aura, self.k_fp2) >= 3.5
            uncov_1 = prod_1x1_w * (1.0 - wh_aura)
            uncov_2 = prod_2x2_w * (~in_w2).astype(np.float32)
            cov_wh = _np_fft_conv_same(uncov_1, self.k_wh_aura28) + _np_fft_conv_same(uncov_2, self.k_wh_aura28_2x2)
            preview = np.clip(cov_wh / 160.0, 0.0, 1.0)
        elif cat == B_WALL:
            preview = _compute_wall_span_preview_np(wall_anchor | b_wall, max_half=11) * exp_f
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
            farm_claimed * grass.astype(np.float32) * (~b_occ).astype(np.float32),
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
        if self.expected_grid_ch >= 30:
            # `ch29` Exact real-time bright vision: read C# `flags & 16` (`visibleArr`) directly when exported;
            # fall back to exact vanilla `WatchRange` circles ONLY for synthetic test probes lacking bit 16!
            if bool(watched_c_bit.any()):
                wat_grid = watched_c_bit
            else:
                wat_grid = (unit_cov >= 0.30)
                if cc_local_yx is not None:
                    wat_grid = wat_grid | (np.hypot(self._xx - cc_local_yx[1], self._yy - cc_local_yx[0]) <= 16.0)
                _WR_FALLBACK = {
                    "RadarTower": 40.0, "LookoutTower": 24.0, "Ballista": 12.0, "Executor": 12.0,
                    "ShockingTower": 8.0, "EnergyWoodTower": 8.0, "EnergyIronTower": 8.0,
                    "WatchTowerWood": 0.0, "WatchTowerStone": 0.0,
                }
                for bt_wg, bl_wg in b_dict.items():
                    if bt_wg in _WALL_NAMES or bt_wg in ("CommandCenter", "TrapStakes", "TrapBlades"):
                        continue
                    wr_wg = _WR_FALLBACK.get(bt_wg, 6.0)
                    if wr_wg <= 0.0:
                        continue
                    for bwg_i in (bl_wg or []):
                        if not bwg_i.get("enabled", False) or int(bwg_i.get("id", 0)) < 0:
                            continue
                        bx_wg = float(bwg_i["x"]) - x0 - 0.5
                        by_wg = float(bwg_i["y"]) - y0 - 0.5
                        if -wr_wg <= bx_wg <= S + wr_wg and -wr_wg <= by_wg <= S + wr_wg:
                            wat_grid = wat_grid | (np.hypot(self._xx - bx_wg, self._yy - by_wg) <= wr_wg)
            base_ch.append(wat_grid.astype(np.float32) * exp_f)
        if self.expected_grid_ch >= 31:
            # `ch30` Real-time Micro tactical combat/kiting pressure field (`[0, 1]`, zeroed behind static towers!)
            twr_f_p = (tower_cov > 0).astype(np.float32)
            raw_p = np.zeros((S + 16, S + 16), dtype=np.float32)
            pts_src = micro_pressure_pts if micro_pressure_pts is not None else []
            for px_m, py_m, pw_m in pts_src:
                lx_m = int(round(float(px_m))) - x0 + 8
                ly_m = int(round(float(py_m))) - y0 + 8
                if 0 <= lx_m < S + 16 and 0 <= ly_m < S + 16:
                    raw_p[ly_m, lx_m] += float(pw_m)
            micro_blur = np.tanh(_separable_blur(raw_p, _GAUSS_9)[8 : 8 + S, 8 : 8 + S] / 0.35).astype(np.float32)
            press_field = np.clip(np.maximum(micro_blur, z_heat * (1.15 - 0.55 * unit_cov)) * (1.0 - twr_f_p), 0.0, 1.0).astype(np.float32) * exp_f
            base_ch.append(press_field)
        grid = np.stack(base_ch[: self.expected_grid_ch], axis=0)[None, :, :, :].astype(np.float32)

        # Build conditioning vector (supports both new 44-dim 18-category ONNX and legacy 42-dim 16-category ONNX!)
        c_dim = int(self.expected_cond_dim)
        cond = np.zeros((1, c_dim), dtype=np.float32)
        if c_dim <= 42:
            # Legacy 42-dim mapping: Fisherman -> Hunter(1), PowerPlant -> Mill(8), Wall -> 14, Tower -> 15
            leg_cat = (
                B_HUNTER if cat == B_FISHERMAN
                else (B_MILL if cat == B_POWER_PLANT else (14 if cat == B_WALL else (15 if cat == B_TOWER else min(cat, 15))))
            )
            cond[0, leg_cat] = 1.0
            ms = 16
            i_prog, i_hcc, i_def, i_fs, i_es, i_occ, i_out = 28, 29, 30, 31, 32, 33, 34
        else:
            cond[0, min(cat, c_dim - 27)] = 1.0
            ms = COND_MACRO_START
            i_prog = COND_PROG_IDX
            i_hcc = COND_HAS_CC_IDX
            i_def = COND_IS_DEF_IDX
            i_fs = COND_FOOD_SCARC_IDX
            i_es = COND_ENERGY_SCARC_IDX
            i_occ = COND_OCC_FRAC_IDX
            i_out = COND_OUTER_START

        cur_day = float(obs.get("colonyDay", 0))
        prog = float(np.clip(cur_day / max(20.0, float(days_to_win)), 0.0, 1.0))
        n_h_local = float(house_c.sum())
        n_mkt = len(market_pts)
        n_bnk = len(bank_pts)
        n_wh = len(wh_pts)
        n_farms = len(b_dict.get("Farm") or []) + len(b_dict.get("AdvancedFarm") or [])
        n_mills = len(b_dict.get("MillWood") or []) + len(b_dict.get("MillIron") or []) + len(b_dict.get("PowerPlant") or [])
        n_saws = len(b_dict.get("Sawmill") or [])
        n_hf = len(b_dict.get("HunterCottage") or []) + len(b_dict.get("FishermanCottage") or [])
        h_div = 80.0 if self.expected_grid_ch >= 28 else 60.0
        cond[0, ms + 0] = float(np.clip((h_div - n_h_local) / h_div, 0.0, 1.0))
        cond[0, ms + 1] = float(np.clip((2.0 - n_hf) / 4.0, 0.0, 1.0))
        cond[0, ms + 2] = float(np.clip((5.0 - n_farms) / 5.0, 0.0, 1.0))
        cond[0, ms + 3] = float(np.clip((3.0 - n_saws) / 3.0, 0.0, 1.0))
        cond[0, ms + 4] = float(np.clip((2.0 - len(b_dict.get("Quarry") or [])) / 3.0, 0.0, 1.0))
        cond[0, ms + 5] = float(np.clip((1.0 - len(b_dict.get("OilPlatform") or [])) / 2.0, 0.0, 1.0))
        cond[0, ms + 6] = float(np.clip(1.0 - prog, 0.1, 1.0))
        cond[0, ms + 7] = float(np.clip((4.0 - n_mills) / 4.0, 0.0, 1.0))
        cond[0, ms + 8] = float(np.clip((4.0 - len(b_dict.get("SoldiersCenter") or []) - len(b_dict.get("WoodWorkshop") or [])) / 4.0, 0.0, 1.0))
        cond[0, ms + 9] = 1.0 if n_mkt == 0 else 0.0
        cond[0, ms + 10] = 1.0 if n_bnk == 0 else 0.0
        cond[0, ms + 11] = float(np.clip(((1.0 if n_wh == 0 else 0.0) + 4.0 * (1.0 - prog)) / 6.0, 0.0, 1.0))

        eco = obs.get("economy") or {}
        food_free = float(eco.get("foodFree", 10.0))
        walk_cnt = max(100.0, float(((~blocked) & explored).sum()))
        occ_cnt = float(((b_house + b_prod + b_func + b_power + b_def) > 0.5).sum())
        cond[0, i_prog] = prog
        cond[0, i_hcc] = has_cc
        cond[0, i_def] = 1.0 if cat >= NUM_ECON_TYPES else 0.0
        cond[0, i_fs] = float(np.clip(1.0 - food_free / 40.0, 0.0, 1.0))
        cond[0, i_es] = float(np.clip(1.0 - float(energy.sum()) / (walk_cnt + 200.0), 0.0, 1.0))
        cond[0, i_occ] = float(np.clip(occ_cnt / walk_cnt, 0.0, 1.0))

        outer = probe.get("outerDir") or [0.0] * 8
        for k in range(min(8, len(outer))):
            cond[0, i_out + k] = float(outer[k])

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
        micro_pressure_pts: Optional[List[Tuple[float, float, float]]] = None,
    ) -> Optional[Dict[str, Any]]:
        self.calls += 1
        cat = LIVE_TYPE_TO_CAT.get(b_type)
        if cat is None or not probe or not probe.get("ok") or int(probe.get("legalCount", 0)) <= 0:
            self.fallbacks += 1
            return None
        if cat == B_QUARRY_STONE and min_iron > 0:
            cat = B_QUARRY_IRON

        grid, cond, legal = self.build_inputs(
            probe, cat, parsed, obs, days_to_win=days_to_win, micro_pressure_pts=micro_pressure_pts
        )
        if not bool(legal.any()):
            # Under derule_mode, no synthetic safety filters were applied so raw legality is simply empty.
            return {"found": False, "rejected_by_safety": (not self.derule_mode)}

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

        n_cells = PATCH_SIZE * PATCH_SIZE
        has_skip = int(logits.shape[-1]) == (n_cells + 1)
        tile_logits = logits[0, :n_cells]
        skip_logit = float(logits[0, n_cells]) if has_skip else -1e9
        flat_l = np.where(legal.reshape(-1), tile_logits, -1e9)
        if has_skip:
            l_max = float(np.max(flat_l))
            tile_lse = (l_max + float(np.log(np.sum(np.exp(flat_l - l_max))))) if l_max > -1e8 else -1e9
            if skip_logit > tile_lse:
                self.neural_skips += 1
                self.per_type_skips[b_type.split(".")[-1]] += 1
                return {
                    "found": False,
                    "rejected_by_safety": True,
                    "neural_skip": True,
                    "skip_margin": round(skip_logit - tile_lse, 3),
                    "infer_ms": round(dt_ms, 3),
                    "source": "neural_placement_skip",
                }
        # Legacy 23/28-ch models (or explicit `guard_sectors` unit-test callers) apply `guard_sectors`;
        # 29-ch `Placement v22` in live matches passes `guard_sectors=None` and reads `local_grid[:, 28]` directly!
        if (not self.derule_mode) and cat == B_HOUSE and (self.expected_grid_ch < 29 or guard_sectors):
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
            "neural_skips": self.neural_skips,
            "mean_infer_ms": round(float(np.mean(self.infer_ms_list)), 3) if self.infer_ms_list else 0.0,
            "p95_infer_ms": round(float(np.percentile(self.infer_ms_list, 95)), 3) if self.infer_ms_list else 0.0,
            "per_type_hits": dict(self.per_type_hits.most_common()),
            "per_type_skips": dict(self.per_type_skips.most_common()),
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
