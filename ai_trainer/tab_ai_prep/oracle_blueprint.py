"""Pure static-terrain hierarchical full-map Master Blueprint solver (`OracleBlueprint`).

Reads ONLY static empty-map geometry (`terrain`, `objects`, `playable`, `command_centers`,
`oil_sources`) — NEVER peeks at zombies, bosses, or doom villages!

Computes a tiered, data-source-agnostic `MasterBlueprint` (`T1 -> T2 -> T3`) using pure
vanilla TAB economics & exact `2xN` double-row housing packing:
  - `city_hubs`: Twin `Market` + `Bank` (`3x3` reserved cores, flush or 1-tile street apart)
    maximizing exact legal `2xN` StoneHouse capacity inside `M ∩ B` while preserving prime
    contiguous fertile grass meadows and favoring cliff/lake-backed pockets (fewer flanks).
  - `farm_spots`: Exact non-overlapping `2x2` Farms (`6x6 - 2x2` tilled ring) strictly
    outside `M ∩ B` housing circles and reserved `3x3` cores.
  - `warehouse_hubs`: `WareHouse` (`3x3` reserved cores, `r=13` `+20%` aura) covering the
    maximum uncovered planned farms + forest/stone/iron/gold/oil yield.
  - `industrial_spots`: `3x3` non-grass spots outside `M ∩ B` and planned farm rings for
    `WoodWorkshop`, `StoneWorkshop`, `Foundry`, `Barracks`, and `PowerPlant`.
  - `wall_segments`: Exact iterative min-path-cut cliff-to-cliff anchored wall lines
    enclosing `T1` core (`r <= 46`) and `T2` expansion (`r <= 92`) with minimal total wall
    tiles (no floating stubs, no useless 1-tile crevices, never cutting through cities).

The exact same `MasterBlueprint` dataclass and `rasterize_patch_channels()` contract will
later be served unchanged by a fog-honest distilled `FogBlueprintStudent` (Path B -> A).
"""

from __future__ import annotations

from collections import deque
from dataclasses import dataclass, field
import math
from pathlib import Path
import sys
import time
from typing import Dict, List, Optional, Tuple
import numpy as np
from PIL import Image, ImageDraw
import torch
import torch.nn.functional as F

from .map_schema import (
    OBJ_GOLD,
    OBJ_IRON,
    OBJ_MOUNTAIN,
    OBJ_STONE,
    OBJ_TREE,
    TERRAIN_ABYSS,
    TERRAIN_EARTH,
    TERRAIN_GRASS,
    TERRAIN_NONE,
    TERRAIN_SKY,
    TERRAIN_WATER,
    THEME_NAMES,
    TabMapSnapshot,
)
from .placement_sandbox import AURA_RADIUS
from .vanilla_zxrules import (
    STONEHOUSE_COLONISTS,
    STONEHOUSE_FOOD_NEED,
    STONEHOUSE_GOLD_8H,
)

# Exact vanilla per-building aura multipliers strictly inside each aura radius (`r=13`).
# (`vanilla_zxrules.py`'s `*_EFF_*` constants are macro base-wide averages, not per-building.)
BANK_AURA_GOLD_MUL = 1.30       # +30% gold generation inside Bank radius
MARKET_AURA_FOOD_MUL = 0.80     # -20% food upkeep inside Market radius
WAREHOUSE_AURA_RES_MUL = 1.20   # +20% resource output inside WareHouse radius

MAX_CITIES = 3
MAX_WAREHOUSES = 3
MAX_FARMS = 28
MAX_INDUSTRIAL = 10
MAX_WALL_SEGS = 96
MAX_ALLIES = 3

# Candidate Bank offsets relative to Market center (exact vanilla `BuildingMargin=1`: minimum 1-tile street -> Δ=4!)
_TWIN_BANK_OFFSETS: Tuple[Tuple[int, int], ...] = (
    (0, 4), (0, -4), (4, 0), (-4, 0),
)


@dataclass
class CityHub:
    tier: int
    market_xy: Tuple[int, int]
    bank_xy: Tuple[int, int]
    est_houses: int
    est_single_houses: int
    est_gold_8h: float
    est_food_need: float
    grass_used: int
    geo_dist: float
    strip_axis: str = "h"  # "h" = horizontal 2xN strips, "v" = vertical 2xN strips
    house_anchors: List[Tuple[int, int]] = field(default_factory=list)  # top-left (x, y) of exact 2x2 houses


@dataclass
class WarehouseHub:
    tier: int
    xy: Tuple[int, int]
    est_farms: int
    est_farm_food: float
    est_wood_yield: float
    est_stone_yield: float
    est_iron_yield: float
    est_oil_count: int
    geo_dist: float


@dataclass
class WallSegment:
    tier: int
    x1: int
    y1: int
    x2: int
    y2: int
    span: int
    dist_cc: float


@dataclass
class MasterBlueprint:
    grid_n: int
    survival_ncells: int
    theme_id: int
    cc_xy: Tuple[int, int]
    slot: int
    ally_ccs: List[Tuple[int, int]] = field(default_factory=list)
    source: str = "oracle_static"
    city_hubs: List[CityHub] = field(default_factory=list)
    warehouse_hubs: List[WarehouseHub] = field(default_factory=list)
    farm_spots: List[Tuple[int, int, int]] = field(default_factory=list)         # (x_tl, y_tl, raw_food)
    industrial_spots: List[Tuple[int, int, str]] = field(default_factory=list)   # (x_c, y_c, role)
    wall_segments: List[WallSegment] = field(default_factory=list)
    summary: Dict[str, float] = field(default_factory=dict)

    def rasterize_patch_channels(self, x0: int, y0: int, size: int = 48) -> np.ndarray:
        """Rasterizes 5 D4-equivariant persistent blueprint channels aligned to `[x0:x0+size, y0:y0+size]`.

        Channels (all `float32` in `[0, 1]`, strictly D4-equivariant & float16-safe):
          0: `planned_city_aura` (`1.00` / `0.78` alternating `2x2` checkerboard on exact `2xN` `house_anchors`,
             `0.48` on streets/gaps inside `M_i ∩ B_i`, `0.25` on single-aura `M_i ∪ B_i`, `0.0` outside)
          1: `planned_wh_aura` (`1.0` inside any `W_i` `r=13`)
          2: `reserved_core_slots` (`1.00` at exact center pixel of `M_i, B_i, W_i`, `0.60` on surrounding 8 tiles)
          3: `planned_farm_zone` (`1.00` on exact `2x2` Farm barns, `0.50` on surrounding `6x6` tilled rings)
          4: `planned_wall_line` (`1.00` on planned `wall_segments` tiles)
        """
        out = np.zeros((5, size, size), dtype=np.float32)
        yy, xx = np.mgrid[0:size, 0:size]
        wx = xx + x0
        wy = yy + y0
        ar_i = float(int(math.floor(AURA_RADIUS)))

        for ch in self.city_hubs:
            mx, my = ch.market_xy
            bx, by = ch.bank_xy
            # Exact vanilla `EnhancerCellArea = CellArea.Enlarge(12)` on 3x3 = 27x27 square (`max(|dx|,|dy|) <= 13`)!
            in_m = (np.abs(wx - mx) <= ar_i) & (np.abs(wy - my) <= ar_i)
            in_b = (np.abs(wx - bx) <= ar_i) & (np.abs(wy - by) <= ar_i)
            base = np.where(in_m & in_b, 0.48, np.where(in_m | in_b, 0.25, 0.0)).astype(np.float32)
            out[0] = np.maximum(out[0], base)
            for cx, cy in ((mx, my), (bx, by)):
                sx0, sx1 = max(0, cx - 1 - x0), min(size, cx + 2 - x0)
                sy0, sy1 = max(0, cy - 1 - y0), min(size, cy + 2 - y0)
                if sx1 > sx0 and sy1 > sy0:
                    out[2, sy0:sy1, sx0:sx1] = np.maximum(out[2, sy0:sy1, sx0:sx1], 0.60)
                px_c, py_c = cx - x0, cy - y0
                if 0 <= px_c < size and 0 <= py_c < size:
                    out[2, py_c, px_c] = 1.00

        # Stamp D4-equivariant alternating 1.00 / 0.78 checkerboard on exact 2x2 house_anchors
        for ch in self.city_hubs:
            for hx, hy in ch.house_anchors:
                sx0, sx1 = max(0, hx - x0), min(size, hx + 2 - x0)
                sy0, sy1 = max(0, hy - y0), min(size, hy + 2 - y0)
                if sx1 > sx0 and sy1 > sy0:
                    val = 1.00 if (((hx // 2) + (hy // 2)) % 2 == 0) else 0.78
                    out[0, sy0:sy1, sx0:sx1] = val

        for wh in self.warehouse_hubs:
            ux, uy = wh.xy
            in_w = (np.abs(wx - ux) <= ar_i) & (np.abs(wy - uy) <= ar_i)
            out[1, in_w] = 1.0
            sx0, sx1 = max(0, ux - 1 - x0), min(size, ux + 2 - x0)
            sy0, sy1 = max(0, uy - 1 - y0), min(size, uy + 2 - y0)
            if sx1 > sx0 and sy1 > sy0:
                out[2, sy0:sy1, sx0:sx1] = np.maximum(out[2, sy0:sy1, sx0:sx1], 0.60)
            px_c, py_c = ux - x0, uy - y0
            if 0 <= px_c < size and 0 <= py_c < size:
                out[2, py_c, px_c] = 1.00

        for fx, fy, _fyld in self.farm_spots:
            sx0, sx1 = max(0, fx - 2 - x0), min(size, fx + 4 - x0)
            sy0, sy1 = max(0, fy - 2 - y0), min(size, fy + 4 - y0)
            if sx1 > sx0 and sy1 > sy0:
                out[3, sy0:sy1, sx0:sx1] = np.maximum(out[3, sy0:sy1, sx0:sx1], 0.50)
            bx0, bx1 = max(0, fx - x0), min(size, fx + 2 - x0)
            by0, by1 = max(0, fy - y0), min(size, fy + 2 - y0)
            if bx1 > bx0 and by1 > by0:
                out[3, by0:by1, bx0:bx1] = 1.00

        for ws in self.wall_segments:
            for lx, ly in _bresenham(ws.x1, ws.y1, ws.x2, ws.y2):
                px, py = lx - x0, ly - y0
                if 0 <= px < size and 0 <= py < size:
                    out[4, py, px] = 1.0

        return out


def _bresenham(x1: int, y1: int, x2: int, y2: int) -> List[Tuple[int, int]]:
    dx, dy = abs(x2 - x1), abs(y2 - y1)
    sx = 1 if x1 < x2 else -1
    sy = 1 if y1 < y2 else -1
    err = dx - dy
    pts: List[Tuple[int, int]] = []
    cx, cy = x1, y1
    for _ in range(max(dx, dy) + 2):
        pts.append((cx, cy))
        if cx == x2 and cy == y2:
            break
        e2 = 2 * err
        if e2 > -dy:
            err -= dy
            cx += sx
        if e2 < dx:
            err += dx
            cy += sy
    return pts


def _disk_kernel(radius: float, device: torch.device) -> torch.Tensor:
    r = int(math.ceil(radius))
    yy, xx = torch.meshgrid(torch.arange(-r, r + 1), torch.arange(-r, r + 1), indexing="ij")
    k = ((xx * xx + yy * yy).float() <= (radius * radius)).float()
    return k.view(1, 1, 2 * r + 1, 2 * r + 1).to(device)


def _conv_same(x: torch.Tensor, ker: torch.Tensor) -> torch.Tensor:
    pad = ker.shape[-1] // 2
    return F.conv2d(x.view(1, 1, x.shape[0], x.shape[1]), ker, padding=pad).view(x.shape[0], x.shape[1])


def _compute_geodesic_dist_2x(walk_1x: np.ndarray, seed_x: int, seed_y: int) -> np.ndarray:
    """Computes fast exact 4-neighbor geodesic distance (in 1x cell units) via 2x downsampled BFS."""
    h, w = walk_1x.shape
    h2, w2 = (h + 1) // 2, (w + 1) // 2
    wp = np.zeros((h2 * 2, w2 * 2), dtype=bool)
    wp[:h, :w] = walk_1x
    w2_flat = wp.reshape(h2, 2, w2, 2).any(axis=(1, 3)).reshape(-1).tolist()
    sy, sx = int(np.clip(seed_y // 2, 0, h2 - 1)), int(np.clip(seed_x // 2, 0, w2 - 1))
    inf = 9999.0
    dist_flat = [inf] * (h2 * w2)
    q: deque[int] = deque()
    for dy in range(-2, 3):
        ny = sy + dy
        if 0 <= ny < h2:
            row = ny * w2
            for dx in range(-2, 3):
                nx = sx + dx
                if 0 <= nx < w2:
                    ni = row + nx
                    if w2_flat[ni] or (abs(dy) <= 1 and abs(dx) <= 1):
                        dist_flat[ni] = 0.0
                        q.append(ni)
    last_y = h2 - 1
    last_x = w2 - 1
    while q:
        ci = q.popleft()
        nd = dist_flat[ci] + 2.0
        cy, cx = divmod(ci, w2)
        if cy > 0:
            ni = ci - w2
            if w2_flat[ni] and nd < dist_flat[ni]:
                dist_flat[ni] = nd; q.append(ni)
        if cy < last_y:
            ni = ci + w2
            if w2_flat[ni] and nd < dist_flat[ni]:
                dist_flat[ni] = nd; q.append(ni)
        if cx > 0:
            ni = ci - 1
            if w2_flat[ni] and nd < dist_flat[ni]:
                dist_flat[ni] = nd; q.append(ni)
        if cx < last_x:
            ni = ci + 1
            if w2_flat[ni] and nd < dist_flat[ni]:
                dist_flat[ni] = nd; q.append(ni)
    dist2 = np.asarray(dist_flat, dtype=np.float32).reshape(h2, w2)
    return np.repeat(np.repeat(dist2, 2, axis=0), 2, axis=1)[:h, :w]


def _compute_outer_reachable_2x(blocked_1x: np.ndarray, playable_1x: np.ndarray) -> np.ndarray:
    """Marks cells conservatively reachable from the outer playable map border (via 2x BFS)."""
    h, w = blocked_1x.shape
    h2, w2 = (h + 1) // 2, (w + 1) // 2
    bp = np.ones((h2 * 2, w2 * 2), dtype=bool)
    bp[:h, :w] = blocked_1x
    # Passable if ANY of the 4 subcells is walkable (conservative: never misses a real breach!)
    p2 = ~bp.reshape(h2, 2, w2, 2).all(axis=(1, 3))
    pl = np.zeros((h2 * 2, w2 * 2), dtype=bool)
    pl[:h, :w] = playable_1x
    pl2 = pl.reshape(h2, 2, w2, 2).any(axis=(1, 3))
    border = np.zeros((h2, w2), dtype=bool)
    border[0, :] = pl2[0, :]; border[-1, :] = pl2[-1, :]
    border[:, 0] = pl2[:, 0]; border[:, -1] = pl2[:, -1]
    border[1:, :] |= pl2[1:, :] & (~pl2[:-1, :])
    border[:-1, :] |= pl2[:-1, :] & (~pl2[1:, :])
    border[:, 1:] |= pl2[:, 1:] & (~pl2[:, :-1])
    border[:, :-1] |= pl2[:, :-1] & (~pl2[:, 1:])
    border &= p2

    p2_flat = p2.reshape(-1).tolist()
    vis = bytearray(h2 * w2)
    q: deque[int] = deque()
    for by, bx in zip(*np.nonzero(border)):
        idx = int(by) * w2 + int(bx)
        vis[idx] = 1
        q.append(idx)
    last_y, last_x = h2 - 1, w2 - 1
    while q:
        ci = q.popleft()
        cy, cx = divmod(ci, w2)
        if cy > 0:
            ni = ci - w2
            if not vis[ni] and p2_flat[ni]:
                vis[ni] = 1; q.append(ni)
        if cy < last_y:
            ni = ci + w2
            if not vis[ni] and p2_flat[ni]:
                vis[ni] = 1; q.append(ni)
        if cx > 0:
            ni = ci - 1
            if not vis[ni] and p2_flat[ni]:
                vis[ni] = 1; q.append(ni)
        if cx < last_x:
            ni = ci + 1
            if not vis[ni] and p2_flat[ni]:
                vis[ni] = 1; q.append(ni)
    vis2 = np.frombuffer(vis, dtype=np.uint8).reshape(h2, w2).astype(bool)
    return np.repeat(np.repeat(vis2, 2, axis=0), 2, axis=1)[:h, :w]


def _pack_2xN_strips(
    h_ok: np.ndarray,
    dual_mask: np.ndarray,
    single_mask: np.ndarray,
    my: int,
    mx: int,
    by: int,
    bx: int,
) -> Tuple[int, int, str, List[Tuple[int, int]]]:
    """Exact deterministic vanilla-legal `2xN` double-row strip packer inside a Market+Bank window.

    Tries 5 row/col phase alignments for BOTH horizontal and vertical `2xN` double-row strips
    (4 tiles of paired `2x2` houses + 1-tile continuous street = 5-tile period, guaranteeing
    every house touches an open orthogonal street!) and returns the highest-yield layout.
    """
    h, w = h_ok.shape
    r_box = int(math.ceil(AURA_RADIUS)) + 4
    y0, y1 = max(0, min(my, by) - r_box), min(h - 1, max(my, by) + r_box)
    x0, x1 = max(0, min(mx, bx) - r_box), min(w - 1, max(mx, bx) + r_box)
    sub_ok = h_ok[y0:y1, x0:x1]
    sub_d = dual_mask[y0:y1, x0:x1]
    sub_s = single_mask[y0:y1, x0:x1]
    sh, sw = sub_ok.shape
    if sh < 4 or sw < 4:
        return 0, 0, "h", []

    best_score = -1.0
    best_dual = 0
    best_single = 0
    best_axis = "h"
    best_pts: List[Tuple[int, int]] = []

    for axis in ("h", "v"):
        for phase_major in range(5):
            for phase_minor in (0, 1):
                if axis == "h":
                    # Top-left rows `r` with `(r - phase_major) % 5 in {0, 2}` -> rows [0:2] & [2:4], street at 4
                    rows = [r for r in range(sh) if (r - phase_major) % 5 in (0, 2)]
                    cols = list(range(phase_minor, sw, 2))
                else:
                    cols = [c for c in range(sw) if (c - phase_major) % 5 in (0, 2)]
                    rows = list(range(phase_minor, sh, 2))
                if not rows or not cols:
                    continue
                rr = np.asarray(rows, dtype=np.int32)[:, None]
                cc = np.asarray(cols, dtype=np.int32)[None, :]
                ok_g = sub_ok[rr, cc]
                if not ok_g.any():
                    continue
                d_g = ok_g & sub_d[rr, cc]
                s_g = ok_g & (~d_g) & sub_s[rr, cc]
                nd = int(d_g.sum())
                ns = int(s_g.sum())
                sc = nd * 1.0 + ns * 0.42
                if sc > best_score:
                    best_score = sc
                    best_dual = nd
                    best_single = ns
                    best_axis = axis
                    iy, ix = np.nonzero(d_g)
                    best_pts = [(int(x0 + cols[int(c)]), int(y0 + rows[int(r)])) for r, c in zip(iy, ix)]

    return best_dual, best_single, best_axis, best_pts


def _find_anchored_segment_at(
    solid: np.ndarray,
    forbid: np.ndarray,
    sy: int,
    sx: int,
    max_span: int = 22,
    min_span: int = 2,
) -> Optional[Tuple[int, int, int, int, int, float]]:
    """Finds the shortest straight wall segment anchored at BOTH ends to `solid` passing through `(sy, sx)`."""
    h, w = solid.shape
    if sy < 1 or sy >= h - 1 or sx < 1 or sx >= w - 1:
        return None
    if solid[sy, sx] or forbid[sy, sx]:
        return None

    best: Optional[Tuple[float, Tuple[int, int, int, int, int, float]]] = None
    # Prefer H/V axes (penalty 0.0) strongly over diagonals (penalty 2.8) for clean gates & TAB pathing
    for dy, dx, pen in ((0, 1, 0.0), (1, 0, 0.0), (1, 1, 2.8), (1, -1, 2.8)):
        neg = 0
        hit_n = False
        bad = False
        for k in range(1, max_span + 1):
            ny, nx = sy - dy * k, sx - dx * k
            if ny < 0 or ny >= h or nx < 0 or nx >= w:
                break
            if solid[ny, nx]:
                hit_n = True
                break
            if forbid[ny, nx]:
                bad = True
                break
            neg += 1
        if bad or not hit_n:
            continue

        pos = 0
        hit_p = False
        for k in range(1, max_span + 1 - neg):
            ny, nx = sy + dy * k, sx + dx * k
            if ny < 0 or ny >= h or nx < 0 or nx >= w:
                break
            if solid[ny, nx]:
                hit_p = True
                break
            if forbid[ny, nx]:
                bad = True
                break
            pos += 1
        if bad or not hit_p:
            continue

        span = neg + pos + 1
        if span < min_span or span > max_span:
            continue
        x1, y1 = sx - dx * neg, sy - dy * neg
        x2, y2 = sx + dx * pos, sy + dy * pos
        sc = float(span) + pen
        if best is None or sc < best[0]:
            best = (sc, (x1, y1, x2, y2, span, sc))
    return best[1] if best is not None else None


def _is_sealed_1x_local(
    solid: np.ndarray,
    play_l: np.ndarray,
    exit_flat: List[bool],
    seed_indices: List[int],
    ch: int,
    cw: int,
) -> bool:
    """Fast exact 1x 4-neighbor BFS verifying no `seed_indices` can reach `exit_flat`."""
    pass_flat = ((~solid) & play_l).reshape(-1).tolist()
    vis = bytearray(ch * cw)
    q: deque[int] = deque()
    for s in seed_indices:
        vis[s] = 1
        q.append(s)
    ly, lx = ch - 1, cw - 1
    while q:
        ci = q.popleft()
        if exit_flat[ci]:
            return False
        cy, cx = divmod(ci, cw)
        if cy > 0:
            ni = ci - cw
            if not vis[ni] and (pass_flat[ni] or exit_flat[ni]):
                vis[ni] = 1; q.append(ni)
        if cy < ly:
            ni = ci + cw
            if not vis[ni] and (pass_flat[ni] or exit_flat[ni]):
                vis[ni] = 1; q.append(ni)
        if cx > 0:
            ni = ci - 1
            if not vis[ni] and (pass_flat[ni] or exit_flat[ni]):
                vis[ni] = 1; q.append(ni)
        if cx < lx:
            ni = ci + 1
            if not vis[ni] and (pass_flat[ni] or exit_flat[ni]):
                vis[ni] = 1; q.append(ni)
    return True


def _dinic_vertex_mincut_1x(
    base_solid: np.ndarray,
    play_l: np.ndarray,
    forbid: np.ndarray,
    farm_zone_l: np.ndarray,
    exit_m: np.ndarray,
    seed_indices: List[int],
    r_min_m: np.ndarray,
    r_max_m: np.ndarray,
) -> Optional[np.ndarray]:
    """Exact 1x-resolution 4-neighbor s-t vertex min-cut via compact Dinic max-flow.

    Builds the flow network ONLY on cells reachable from `seed_indices` (skipping disconnected
    pockets, outside-diamond cells, and previously sealed cores). Assigns capacity `1` to normal
    walkable tiles, `2` to planned `6x6` farm meadows (so walls detour around farms whenever the
    detour adds < 2x tiles), and `INF` to `forbid` / `r < r_min` / `r > r_max` (never cut).
    Returns the exact minimum-cost boolean cut mask, or `None` if an uncuttable path reaches exit.
    """
    ch, cw = base_solid.shape
    pass_m = (~base_solid) & play_l
    pf = pass_m.reshape(-1).tolist()
    ef = exit_m.reshape(-1).tolist()

    # Pre-BFS from seeds to restrict the Dinic graph strictly to reachable cells (+ immediate exits)
    vis_r = bytearray(ch * cw)
    q: deque[int] = deque()
    for s in seed_indices:
        if 0 <= s < ch * cw and not vis_r[s]:
            vis_r[s] = 1
            q.append(s)
    ly, lx = ch - 1, cw - 1
    reached_exit = False
    while q:
        ci = q.popleft()
        if ef[ci]:
            reached_exit = True
            continue
        cy, cx = divmod(ci, cw)
        if cy > 0:
            ni = ci - cw
            if not vis_r[ni] and (pf[ni] or ef[ni]):
                vis_r[ni] = 1; q.append(ni)
        if cy < ly:
            ni = ci + cw
            if not vis_r[ni] and (pf[ni] or ef[ni]):
                vis_r[ni] = 1; q.append(ni)
        if cx > 0:
            ni = ci - 1
            if not vis_r[ni] and (pf[ni] or ef[ni]):
                vis_r[ni] = 1; q.append(ni)
        if cx < lx:
            ni = ci + 1
            if not vis_r[ni] and (pf[ni] or ef[ni]):
                vis_r[ni] = 1; q.append(ni)

    if not reached_exit:
        # Already 100% sealed with 0 new walls!
        return np.zeros((ch, cw), dtype=bool)

    reach_m = np.frombuffer(vis_r, dtype=np.uint8).reshape(ch, cw).astype(bool)
    ays, axs = np.nonzero(reach_m)
    m_nodes = len(ays)
    nid = np.full((ch, cw), -1, dtype=np.int32)
    nid[ays, axs] = np.arange(m_nodes, dtype=np.int32)
    nid_l = nid.tolist()

    src, snk = 2 * m_nodes, 2 * m_nodes + 1
    inf = 10000
    adj: List[List[List[int]]] = [[] for _ in range(snk + 1)]

    def _add(u: int, v: int, c: int) -> None:
        adj[u].append([v, c, len(adj[v])])
        adj[v].append([u, 0, len(adj[u]) - 1])

    seed_set = set(seed_indices)
    cuttable = bytearray(m_nodes)
    forb_l = forbid.tolist()
    fz_l = farm_zone_l.tolist()
    rmin_l = r_min_m.tolist()
    rmax_l = r_max_m.tolist()
    ex_l = exit_m.tolist()
    ays_l = ays.tolist()
    axs_l = axs.tolist()

    for u in range(m_nodes):
        y = ays_l[u]
        x = axs_l[u]
        u2 = u * 2
        if ex_l[y][x]:
            _add(u2, u2 + 1, inf)
            _add(u2 + 1, snk, inf)
        else:
            is_seed = (y * cw + x) in seed_set
            if is_seed:
                _add(src, u2 + 1, inf)
            if is_seed or forb_l[y][x] or rmin_l[y][x] or rmax_l[y][x] or base_solid[y, x]:
                _add(u2, u2 + 1, inf)
            else:
                _add(u2, u2 + 1, 2 if fz_l[y][x] else 1)
                cuttable[u] = 1
        # Always add undirected (y+1, x) & (y, x+1) edges even when `u` is an exit cell,
        # otherwise neighbors strictly south/east of north/west exit borders lose their edge to `snk`!
        if y < ly:
            v = nid_l[y + 1][x]
            if v >= 0:
                v2 = v * 2
                _add(u2 + 1, v2, inf)
                _add(v2 + 1, u2, inf)
        if x < lx:
            v = nid_l[y][x + 1]
            if v >= 0:
                v2 = v * 2
                _add(u2 + 1, v2, inf)
                _add(v2 + 1, u2, inf)

    need_rec = max(40000, snk + 1000)
    if sys.getrecursionlimit() < need_rec:
        sys.setrecursionlimit(need_rec)

    flow = 0
    while flow < inf:
        lvl = [-1] * (snk + 1)
        lvl[src] = 0
        qb: deque[int] = deque([src])
        while qb:
            u = qb.popleft()
            nu = lvl[u] + 1
            for v, c, _ in adj[u]:
                if c > 0 and lvl[v] < 0:
                    lvl[v] = nu
                    if v == snk:
                        break
                    qb.append(v)
        if lvl[snk] < 0:
            break
        it = [0] * (snk + 1)

        def _dfs(u: int, pushed_in: int) -> int:
            if u == snk:
                return pushed_in
            au = adj[u]
            lu = lvl[u] + 1
            n_au = len(au)
            while it[u] < n_au:
                e = au[it[u]]
                if e[1] > 0 and lvl[e[0]] == lu:
                    tr = _dfs(e[0], pushed_in if pushed_in < e[1] else e[1])
                    if tr > 0:
                        e[1] -= tr
                        adj[e[0]][e[2]][1] += tr
                        return tr
                it[u] += 1
            return 0

        while True:
            pushed = _dfs(src, inf)
            if pushed <= 0:
                break
            flow += pushed

    if flow >= inf:
        return None

    # Residual reachability from src: cut vertices are (2*u reachable, 2*u+1 unreachable)
    vis = bytearray(snk + 1)
    vis[src] = 1
    qr: deque[int] = deque([src])
    while qr:
        u = qr.popleft()
        for v, c, _ in adj[u]:
            if c > 0 and not vis[v]:
                vis[v] = 1
                qr.append(v)

    cut = np.zeros((ch, cw), dtype=bool)
    for u in range(m_nodes):
        if cuttable[u] and vis[u * 2] and not vis[u * 2 + 1]:
            cut[ays_l[u], axs_l[u]] = True
    return cut


def _find_hv_line_at(
    solid: np.ndarray,
    forbid: np.ndarray,
    sy: int,
    sx: int,
    max_span: int,
) -> Optional[Tuple[int, int, int, int, int]]:
    """Finds the shortest straight H or V anchored wall segment passing through `(sy, sx)`."""
    h, w = solid.shape
    if sy < 1 or sy >= h - 1 or sx < 1 or sx >= w - 1:
        return None
    if solid[sy, sx] or forbid[sy, sx]:
        return None
    best: Optional[Tuple[int, int, int, int, int]] = None
    for dy, dx in ((0, 1), (1, 0)):
        neg = 0; hn = False; bad = False
        for k in range(1, max_span + 1):
            ny, nx = sy - dy * k, sx - dx * k
            if ny < 0 or ny >= h or nx < 0 or nx >= w:
                break
            if solid[ny, nx]:
                hn = True; break
            if forbid[ny, nx]:
                bad = True; break
            neg += 1
        if bad or not hn:
            continue
        pos = 0; hp = False
        for k in range(1, max_span + 1 - neg):
            ny, nx = sy + dy * k, sx + dx * k
            if ny < 0 or ny >= h or nx < 0 or nx >= w:
                break
            if solid[ny, nx]:
                hp = True; break
            if forbid[ny, nx]:
                bad = True; break
            pos += 1
        if bad or not hp:
            continue
        span = neg + pos + 1
        if span <= max_span and (best is None or span < best[4]):
            best = (sx - dx * neg, sy - dy * neg, sx + dx * pos, sy + dy * pos, span)
    return best


def _decompose_comp_to_runs(comp: List[Tuple[int, int]]) -> List[Tuple[int, int, int, int, int]]:
    """Decomposes an 8-connected set of `(y, x)` cut pixels into maximal straight H/V/45°-diag runs."""
    rem = set(comp)
    runs: List[Tuple[int, int, int, int, int]] = []
    # Prefer H/V (bonus 0.25) over diagonal on equal length so walls look crisp and gate-friendly
    dirs = ((0, 1, 0.25), (1, 0, 0.25), (1, 1, 0.0), (1, -1, 0.0))
    while rem:
        best_score = -1.0
        best_pts: List[Tuple[int, int]] = []
        for py, px in sorted(rem):
            for dy, dx, bonus in dirs:
                # Only start from the minimal endpoint of a maximal run
                if (py - dy, px - dx) in rem:
                    continue
                pts = [(py, px)]
                ny, nx = py + dy, px + dx
                while (ny, nx) in rem:
                    pts.append((ny, nx))
                    ny += dy; nx += dx
                sc = float(len(pts)) + bonus
                if sc > best_score:
                    best_score = sc
                    best_pts = pts
        for pt in best_pts:
            rem.remove(pt)
        y1, x1 = best_pts[0]
        y2, x2 = best_pts[-1]
        runs.append((int(x1), int(y1), int(x2), int(y2), int(len(best_pts))))
    return runs


def _compute_min_cut_walls(
    blocked: np.ndarray,
    playable: np.ndarray,
    forbid_base: np.ndarray,
    farm_zone: np.ndarray,
    outer_reach: np.ndarray,
    protected_seeds: List[Tuple[int, int]],
    cc_x: int,
    cc_y: int,
    r_min: float,
    r_max: float,
    tier: int,
    existing_wall_mask: np.ndarray,
    own_zone_filter: Optional[np.ndarray] = None,
    all_ccs_local: Optional[List[Tuple[int, int]]] = None,
) -> Tuple[List[WallSegment], bool, np.ndarray]:
    """Exact 1x global Dinic s-t vertex min-cut + straight H/V choke snapping.

    Computes the mathematically minimum-cost 4-neighbor-sealing wall cut enclosing `protected_seeds`
    inside `r in [r_min, r_max]` (zero T-crosses, zero redundant stubs, detours around `farm_zone`),
    snaps each 8-connected choke component to a single crisp straight H/V wall whenever one exists
    within `span <= len(comp) + 2` without opening a leak, and optionally keeps only choke components
    assigned to our CC (`all_ccs_local` Voronoi midpoint ownership) for multi-faction joint rings.
    """
    h, w = blocked.shape
    wall_mask = existing_wall_mask.copy()
    r_pad = int(math.ceil(r_max)) + 8
    ly0, ly1 = max(0, cc_y - r_pad), min(h, cc_y + r_pad + 1)
    lx0, lx1 = max(0, cc_x - r_pad), min(w, cc_x + r_pad + 1)
    ch, cw = ly1 - ly0, lx1 - lx0
    if ch < 8 or cw < 8:
        return [], False, wall_mask

    base_solid = (blocked[ly0:ly1, lx0:lx1] | wall_mask[ly0:ly1, lx0:lx1]).copy()
    forbid = forbid_base[ly0:ly1, lx0:lx1].copy()
    play_l = playable[ly0:ly1, lx0:lx1]
    fz_l = farm_zone[ly0:ly1, lx0:lx1]
    out_l = outer_reach[ly0:ly1, lx0:lx1]
    lcc_x, lcc_y = cc_x - lx0, cc_y - ly0

    yy, xx = np.mgrid[0:ch, 0:cw]
    dcc_l = np.hypot(xx - lcc_x, yy - lcc_y).astype(np.float32)
    exit_m = (~play_l) | (out_l & (dcc_l >= (r_max + 2.5)))
    exit_m[0, :] |= out_l[0, :]; exit_m[-1, :] |= out_l[-1, :]
    exit_m[:, 0] |= out_l[:, 0]; exit_m[:, -1] |= out_l[:, -1]
    r_min_m = dcc_l < r_min
    r_max_m = dcc_l > r_max

    seed_indices: List[int] = []
    seed_set = set()
    for si, (sx, sy) in enumerate(protected_seeds):
        lsx, lsy = sx - lx0, sy - ly0
        rad = 2 if si == 0 else 1
        for dy in range(-rad, rad + 1):
            ny = lsy + dy
            if 0 <= ny < ch:
                row = ny * cw
                for dx in range(-rad, rad + 1):
                    nx = lsx + dx
                    if 0 <= nx < cw and not exit_m[ny, nx]:
                        idx = row + nx
                        if idx not in seed_set:
                            seed_set.add(idx)
                            seed_indices.append(idx)

    if not seed_indices:
        return [], False, wall_mask

    cut = _dinic_vertex_mincut_1x(base_solid, play_l, forbid, fz_l, exit_m, seed_indices, r_min_m, r_max_m)
    if cut is None and own_zone_filter is not None:
        # Rare edge case: a Voronoi boundary or hub touches exit_m; relax own_zone forbid and assign by midpoint
        forbid_rel = forbid & own_zone_filter[ly0:ly1, lx0:lx1]
        cut = _dinic_vertex_mincut_1x(base_solid, play_l, forbid_rel, fz_l, exit_m, seed_indices, r_min_m, r_max_m)
    if cut is None:
        return [], False, wall_mask

    # Extract 8-connected choke components of `cut`
    ys, xs = np.nonzero(cut)
    pts_set = set(zip(ys.tolist(), xs.tolist()))
    comps: List[List[Tuple[int, int]]] = []
    while pts_set:
        st = [min(pts_set)]
        pts_set.remove(st[0])
        comp: List[Tuple[int, int]] = []
        while st:
            cy, cx = st.pop()
            comp.append((cy, cx))
            for dy in (-1, 0, 1):
                for dx in (-1, 0, 1):
                    if dy == 0 and dx == 0:
                        continue
                    nb = (cy + dy, cx + dx)
                    if nb in pts_set:
                        pts_set.remove(nb)
                        st.append(nb)
        comps.append(comp)

    # Snap each non-trivial diagonal/staircase component to a single crisp straight H/V wall if <= +2 tiles & still sealed
    exit_flat = exit_m.reshape(-1).tolist()
    cur_cut = cut.copy()
    raw_segs: List[Tuple[int, int, int, int, int, float, float]] = []
    for comp in comps:
        if not any(cur_cut[py, px] for py, px in comp):
            continue
        comp_live = [(py, px) for py, px in comp if cur_cut[py, px]]
        n_c = len(comp_live)
        ys_c = [p[0] for p in comp_live]
        xs_c = [p[1] for p in comp_live]
        mid_x = 0.5 * (min(xs_c) + max(xs_c)) + lx0
        mid_y = 0.5 * (min(ys_c) + max(ys_c)) + ly0
        is_already_hv = (min(ys_c) == max(ys_c) and max(xs_c) - min(xs_c) + 1 == n_c) or (
            min(xs_c) == max(xs_c) and max(ys_c) - min(ys_c) + 1 == n_c
        )
        snapped: Optional[Tuple[int, int, int, int, int]] = None
        if n_c >= 2 and not is_already_hv:
            # Temporarily remove `comp_live` from `cur_cut` to search for a single straight H/V replacement
            for py, px in comp_live:
                cur_cut[py, px] = False
            sol_wo = base_solid | cur_cut
            best_hv: Optional[Tuple[float, Tuple[int, int, int, int, int]]] = None
            max_sp = min(n_c + 4, max(n_c + 2, int(round(n_c * 1.45))))
            seen_lines = set()
            for py, px in comp_live:
                cand = _find_hv_line_at(sol_wo, forbid, py, px, max_span=max_sp)
                if cand is None or cand in seen_lines:
                    continue
                seen_lines.add(cand)
                x1s, y1s, x2s, y2s, sp = cand
                l_pts = _bresenham(x1s, y1s, x2s, y2s)
                f_cost = sum(1 for px_i, py_i in l_pts if fz_l[py_i, px_i])
                sc = float(sp) + 0.35 * f_cost
                if best_hv is None or sc < best_hv[0]:
                    # Verify replacing `comp_live` with `l_pts` keeps `seed_indices` 100% sealed!
                    for px_i, py_i in l_pts:
                        sol_wo[py_i, px_i] = True
                    ok_seal = _is_sealed_1x_local(sol_wo, play_l, exit_flat, seed_indices, ch, cw)
                    for px_i, py_i in l_pts:
                        sol_wo[py_i, px_i] = False
                    if ok_seal:
                        best_hv = (sc, cand)
            if best_hv is not None:
                snapped = best_hv[1]
                for px_i, py_i in _bresenham(snapped[0], snapped[1], snapped[2], snapped[3]):
                    cur_cut[py_i, px_i] = True
                mid_x = 0.5 * (snapped[0] + snapped[2]) + lx0
                mid_y = 0.5 * (snapped[1] + snapped[3]) + ly0
            else:
                for py, px in comp_live:
                    cur_cut[py, px] = True

        # Check multi-faction midpoint ownership (keeps full joint `cur_cut` in `wall_mask` for T2/seal verification)
        owned = True
        if all_ccs_local is not None and len(all_ccs_local) > 1:
            d_my = math.hypot(mid_x - cc_x, mid_y - cc_y)
            if any(math.hypot(mid_x - ax, mid_y - ay) < d_my - 1e-3 for ax, ay in all_ccs_local[1:]):
                owned = False

        if snapped is not None:
            if owned:
                raw_segs.append((*snapped, mid_x, mid_y))
        elif is_already_hv:
            if owned:
                raw_segs.append((min(xs_c), min(ys_c), max(xs_c), max(ys_c), n_c, mid_x, mid_y))
        else:
            if owned:
                for rx1, ry1, rx2, ry2, rsp in _decompose_comp_to_runs(comp_live):
                    raw_segs.append((rx1, ry1, rx2, ry2, rsp, 0.5 * (rx1 + rx2) + lx0, 0.5 * (ry1 + ry2) + ly0))

    wall_mask[ly0:ly1, lx0:lx1] |= cur_cut
    sealed = _is_sealed_1x_local(base_solid | cur_cut, play_l, exit_flat, seed_indices, ch, cw)

    # Sort longest segments first (then nearest CC) so important walls stay prioritized if capped by MAX_WALL_SEGS
    raw_segs.sort(key=lambda s: (-s[4], math.hypot(s[5] - cc_x, s[6] - cc_y)))
    segs: List[WallSegment] = []
    for x1s, y1s, x2s, y2s, sp, mx_s, my_s in raw_segs:
        gx1, gy1, gx2, gy2 = int(lx0 + x1s), int(ly0 + y1s), int(lx0 + x2s), int(ly0 + y2s)
        segs.append(
            WallSegment(
                tier=tier, x1=gx1, y1=gy1, x2=gx2, y2=gy2,
                span=int(sp), dist_cc=round(math.hypot(mx_s - cc_x, my_s - cc_y), 1),
            )
        )
    return segs, sealed, wall_mask


def _verify_1x_sealed_from_border(blocked: np.ndarray, wall_mask: np.ndarray, playable: np.ndarray, cc_x: int, cc_y: int) -> bool:
    """Exact 1x-resolution 4-neighbor BFS check verifying no walkable path reaches CC from playable border."""
    h, w = blocked.shape
    solid = blocked | wall_mask
    pass_flat = ((~solid) & playable).reshape(-1).tolist()
    play_flat = playable.reshape(-1).tolist()
    vis = bytearray(h * w)
    q: deque[int] = deque()
    for dy in range(-3, 4):
        ny = cc_y + dy
        if 0 <= ny < h:
            row = ny * w
            for dx in range(-3, 4):
                nx = cc_x + dx
                if 0 <= nx < w:
                    ni = row + nx
                    if not solid[ny, nx] or (abs(dy) <= 2 and abs(dx) <= 2):
                        vis[ni] = 1
                        q.append(ni)
    last_y, last_x = h - 1, w - 1
    while q:
        ci = q.popleft()
        cy, cx = divmod(ci, w)
        if cy == 0 or cy == last_y or cx == 0 or cx == last_x:
            return False
        for ni in (ci - w, ci + w, ci - 1, ci + 1):
            if not play_flat[ni]:
                return False
            if not vis[ni] and pass_flat[ni]:
                vis[ni] = 1
                q.append(ni)
    return True


def solve_oracle_blueprint(
    snap: TabMapSnapshot,
    cc_index: int = 0,
    device: str = "cuda",
) -> MasterBlueprint:
    """Computes the globally optimal pure-static-terrain hierarchical blueprint for `snap.command_centers[cc_index]`."""
    t0 = time.perf_counter()
    dev = torch.device(device if (device == "cuda" and torch.cuda.is_available()) else "cpu")
    gn = int(snap.grid_n)
    ccs = snap.command_centers if len(snap.command_centers) > 0 else np.array([[gn // 2, gn // 2, 0]], dtype=np.int32)
    cc_index = int(np.clip(cc_index, 0, len(ccs) - 1))
    cc_wx, cc_wy, slot = int(ccs[cc_index, 0]), int(ccs[cc_index, 1]), int(ccs[cc_index, 2])
    ally_ccs = [(int(ccs[i, 0]), int(ccs[i, 1])) for i in range(len(ccs)) if i != cc_index]

    # Crop tightly around playable region (+4 pad) for fast exact 1x convolutions on 512x512 snapshots
    pys, pxs = np.nonzero(snap.playable > 0)
    if len(pys) == 0:
        return MasterBlueprint(grid_n=gn, survival_ncells=int(snap.survival_ncells), theme_id=int(snap.theme_id), cc_xy=(cc_wx, cc_wy), slot=slot, ally_ccs=ally_ccs)
    cy0, cy1 = max(0, int(pys.min()) - 4), min(gn, int(pys.max()) + 5)
    cx0, cx1 = max(0, int(pxs.min()) - 4), min(gn, int(pxs.max()) + 5)
    H, W = cy1 - cy0, cx1 - cx0
    cc_x, cc_y = cc_wx - cx0, cc_wy - cy0

    terr = snap.terrain[cy0:cy1, cx0:cx1]
    objs = snap.objects[cy0:cy1, cx0:cx1]
    play = snap.playable[cy0:cy1, cx0:cx1] > 0

    bad_t = (terr == TERRAIN_WATER) | (terr == TERRAIN_SKY) | (terr == TERRAIN_ABYSS) | (terr == TERRAIN_NONE)
    bad_o = (objs == OBJ_MOUNTAIN) | (objs == OBJ_TREE) | (objs == OBJ_GOLD) | (objs == OBJ_STONE) | (objs == OBJ_IRON)
    blocked = (~play) | bad_t | bad_o

    cc_mask = np.zeros((H, W), dtype=bool)
    for ax_w, ay_w in [(cc_wx, cc_wy)] + ally_ccs:
        ax, ay = ax_w - cx0, ay_w - cy0
        cc_mask[max(0, ay - 2) : min(H, ay + 3), max(0, ax - 2) : min(W, ax + 3)] = True
    # Ensure CC's own footprint isn't counted as static mountain
    blocked_env = blocked & (~cc_mask)

    oil_mask = np.zeros((H, W), dtype=bool)
    for ox_w, oy_w in (snap.oil_sources if len(snap.oil_sources) > 0 else []):
        ox, oy = int(ox_w) - cx0, int(oy_w) - cy0
        if 0 <= ox < W and 0 <= oy < H:
            oil_mask[oy, ox] = True
    oil_keepout = np.zeros((H, W), dtype=bool)
    oys, oxs = np.nonzero(oil_mask)
    for oy, ox in zip(oys, oxs):
        oil_keepout[max(0, oy - 1) : min(H, oy + 2), max(0, ox - 1) : min(W, ox + 2)] = True

    walk = (~blocked_env) & (~cc_mask)
    grass = (terr == TERRAIN_GRASS) & walk
    earth = (~grass) & walk
    tree = objs == OBJ_TREE
    stone = objs == OBJ_STONE
    iron = objs == OBJ_IRON
    gold = objs == OBJ_GOLD

    # Keep 3-cell Quarry approach halo (2x2 Quarry + BuildingMargin=1) around Stone/Iron/Gold veins
    # free of blueprint houses, 3x3 cores, and farms so the colony never self-buries its starter Quarry face!
    ore_keepout = np.zeros((H, W), dtype=bool)
    ore_ys, ore_xs = np.nonzero(stone | iron | gold)
    for oy, ox in zip(ore_ys, ore_xs):
        ore_keepout[max(0, oy - 3) : min(H, oy + 4), max(0, ox - 3) : min(W, ox + 4)] = True

    # Multi-faction Voronoi territory (2-tile neutral buffer so AI never claims human ally's half)
    yy_np, xx_np = np.mgrid[0:H, 0:W]
    d_my = np.hypot(xx_np - cc_x, yy_np - cc_y).astype(np.float32)
    if ally_ccs:
        d_ally = np.full((H, W), 9999.0, dtype=np.float32)
        for ax_w, ay_w in ally_ccs:
            da = np.hypot(xx_np - (ax_w - cx0), yy_np - (ay_w - cy0)).astype(np.float32)
            d_ally = np.minimum(d_ally, da)
        own_zone = (d_my <= (d_ally - 2.0)) & play
    else:
        own_zone = play.copy()

    # Exact geodesic distance from my CC (never picks a hub "15 cells away" behind a solid mountain!)
    geo_dist = _compute_geodesic_dist_2x(walk, cc_x, cc_y)
    reachable = geo_dist < 400.0

    # GPU convolutions for exact 1x buildability, prime grass meadows, resource yields, and mountain backing
    with torch.no_grad():
        t_walk = torch.from_numpy(walk.astype(np.float32)).to(dev)
        t_build = torch.from_numpy((walk & (~oil_keepout) & (~ore_keepout)).astype(np.float32)).to(dev)
        t_extract = torch.from_numpy((walk & (~oil_keepout)).astype(np.float32)).to(dev)
        t_grass = torch.from_numpy(grass.astype(np.float32)).to(dev)
        t_earth = torch.from_numpy(earth.astype(np.float32)).to(dev)
        t_blk = torch.from_numpy(blocked_env.astype(np.float32)).to(dev)
        t_tree = torch.from_numpy(tree.astype(np.float32)).to(dev)
        t_stone = torch.from_numpy(stone.astype(np.float32)).to(dev)
        t_iron = torch.from_numpy(iron.astype(np.float32)).to(dev)
        t_gold = torch.from_numpy(gold.astype(np.float32)).to(dev)
        t_oil = torch.from_numpy(oil_mask.astype(np.float32)).to(dev)

        k3 = torch.ones((1, 1, 3, 3), dtype=torch.float32, device=dev)
        k2 = torch.zeros((1, 1, 3, 3), dtype=torch.float32, device=dev)
        k2[0, 0, 1:3, 1:3] = 1.0  # top-left (y, x) -> [y:y+2, x:x+2]
        kf = torch.ones((1, 1, 7, 7), dtype=torch.float32, device=dev)
        kf[0, 0, 0, :] = 0.0
        kf[0, 0, :, 0] = 0.0
        kf[0, 0, 3:5, 3:5] = 0.0  # exact vanilla 6x6 - 2x2 = 32 tilled tiles around top-left (y, x)
        _ar_sq = 2 * int(math.floor(AURA_RADIUS)) + 1
        k_d13 = torch.ones((1, 1, _ar_sq, _ar_sq), dtype=torch.float32, device=dev)
        k_saw = _disk_kernel(3.8, dev)
        k_ore = torch.zeros((1, 1, 5, 5), dtype=torch.float32, device=dev)
        k_ore[0, 0, 1, 2:4] = 1.0; k_ore[0, 0, 4, 2:4] = 1.0
        k_ore[0, 0, 2:4, 1] = 1.0; k_ore[0, 0, 2:4, 4] = 1.0

        # Annulus r in [14, 24] natural obstacle backing (more cliff/lake backing = fewer flanks to wall!)
        r_a = 24
        ya, xa = torch.meshgrid(torch.arange(-r_a, r_a + 1), torch.arange(-r_a, r_a + 1), indexing="ij")
        da_t = torch.hypot(xa.float(), ya.float())
        k_ann = ((da_t >= 14.0) & (da_t <= 24.0)).float()
        k_ann = (k_ann / k_ann.sum().clamp(min=1.0)).view(1, 1, 2 * r_a + 1, 2 * r_a + 1).to(dev)

        ok_3x3 = (_conv_same(t_build, k3) > 8.5).cpu().numpy()
        ok_2x2 = (_conv_same(t_build, k2) > 3.5).cpu().numpy()
        ok_2x2[H - 1, :] = False; ok_2x2[:, W - 1] = False
        ok_2x2_ext = (_conv_same(t_extract, k2) > 3.5).cpu().numpy()
        ok_2x2_ext[H - 1, :] = False; ok_2x2_ext[:, W - 1] = False

        # Exact Farm yield map & contiguous prime-meadow score
        farm_cell_v = t_grass * 2.0 + t_earth * 1.0
        farm_yield = (_conv_same(farm_cell_v, kf).clamp(0.0, 64.0) * torch.from_numpy(ok_2x2.astype(np.float32)).to(dev))
        prime_meadow = F.max_pool2d(farm_yield.view(1, 1, H, W), kernel_size=5, stride=1, padding=2).view(H, W)
        prime_grass_t = t_grass * ((prime_meadow - 28.0) / 36.0).clamp(0.0, 1.0)

        # Resource yield proxy maps for WareHouse placement
        t_ext2 = torch.from_numpy(ok_2x2_ext.astype(np.float32)).to(dev)
        saw_y = _conv_same(t_tree, k_saw).clamp(0.0, 20.0) * t_ext2
        stone_y = (_conv_same(t_stone, k_ore) * 2.0).clamp(0.0, 14.0) * t_ext2
        iron_y = (_conv_same(t_iron, k_ore) * 2.0).clamp(0.0, 12.0) * t_ext2
        gold_y = (_conv_same(t_gold, k_ore) * 1.5).clamp(0.0, 10.0) * t_ext2

        # Map-wide dynamic grass scarcity penalty (high on DS/VO/AL, mild on BR/FA — zero theme hardcoding!)
        own_walk = walk & own_zone & reachable
        g_ratio = float(grass[own_walk].mean()) if own_walk.any() else 0.20
        base_grass_pen = float(np.clip(0.55 + 0.24 / max(0.08, g_ratio), 0.70, 2.30))

        # Fast candidate screening score for Market centers
        dir_ok_w = t_build * (1.0 - 0.55 * prime_grass_t * base_grass_pen)
        hub_area_score = _conv_same(dir_ok_w, k_d13).cpu().numpy()
        ann_backing = _conv_same(t_blk, k_ann).cpu().numpy()
        prime_grass_np = prime_grass_t.cpu().numpy()
        farm_yield_np = farm_yield.cpu().numpy()
        saw_y_np = saw_y.cpu().numpy()
        stone_y_np = stone_y.cpu().numpy()
        iron_y_np = iron_y.cpu().numpy()
        gold_y_np = gold_y.cpu().numpy()

    # Keep-out masks updated incrementally across T1 -> T2 -> T3
    reserved_3x3 = cc_mask.copy()
    claimed_city_dual = np.zeros((H, W), dtype=bool)
    claimed_houses = np.zeros((H, W), dtype=bool)
    city_hubs: List[CityHub] = []
    ar_sq = float(int(math.floor(AURA_RADIUS)))

    # --- STEP A: Hierarchical City Hubs (T1 near CC, T2 mid, T3 outer) ---
    # Prefer dirt pockets with strong natural cliff/lake backing & high exact 2xN StoneHouse capacity
    tier_specs = (
        (1, 6.0, 24.0, 20, 0.90),   # (tier, geo_min, geo_max, min_houses, dist_weight)
        (2, 26.0, 72.0, 32, 0.35),
        (3, 44.0, 118.0, 38, 0.22),
    )
    for tier, g_lo, g_hi, min_h, dist_w in tier_specs:
        cand_m = ok_3x3 & own_zone & reachable & (geo_dist >= g_lo) & (geo_dist <= g_hi)
        for ch in city_hubs:
            pmx, pmy = ch.market_xy[0] - cx0, ch.market_xy[1] - cy0
            cand_m &= ((xx_np - pmx) ** 2 + (yy_np - pmy) ** 2) >= (25.0 ** 2)
        if not cand_m.any():
            continue

        screen = np.where(cand_m, hub_area_score * (1.0 + 0.55 * ann_backing) - dist_w * geo_dist * 4.5, -1e9)
        flat = screen.reshape(-1)
        top_k = min(260, int(cand_m.sum()))
        order = np.argpartition(flat, -top_k)[-top_k:]
        order = order[np.argsort(flat[order])[::-1]]

        # Spatial NMS (`r=4`) so we evaluate up to 48 genuinely distinct candidate basins
        picked: List[Tuple[int, int]] = []
        for idx_f in order:
            if flat[idx_f] < -1e8:
                break
            my, mx = int(idx_f // W), int(idx_f % W)
            if any((my - py) ** 2 + (mx - px) ** 2 < 16 for py, px in picked):
                continue
            picked.append((my, mx))
            if len(picked) >= 48:
                break

        best_hub_val = -1e9
        best_hub: Optional[CityHub] = None
        best_bbox: Optional[Tuple[int, int, int, int, np.ndarray]] = None
        r_box = int(math.ceil(AURA_RADIUS)) + 4
        for my, mx in picked:
            if my < 2 or my >= H - 2 or mx < 2 or mx >= W - 2:
                continue
            # Exact vanilla `BuildingMargin=1`: 3x3 Market needs 5x5 clear of other buildings (CC & earlier cores)
            if reserved_3x3[my - 2 : my + 3, mx - 2 : mx + 3].any():
                continue
            for dy_b, dx_b in _TWIN_BANK_OFFSETS:
                by, bx = my + dy_b, mx + dx_b
                if by < 2 or by >= H - 2 or bx < 2 or bx >= W - 2:
                    continue
                if not ok_3x3[by, bx] or reserved_3x3[by - 2 : by + 3, bx - 2 : bx + 3].any():
                    continue
                # Slice strictly to the ~38x38 bounding box (~120x faster than full HxW masks!)
                y0b, y1b = max(0, min(my, by) - r_box), min(H, max(my, by) + r_box)
                x0b, x1b = max(0, min(mx, bx) - r_box), min(W, max(mx, bx) + r_box)
                lx_g = xx_np[y0b:y1b, x0b:x1b]
                ly_g = yy_np[y0b:y1b, x0b:x1b]
                # Evaluate dual/single aura with exact vanilla 27x27 square (`max(|dx|, |dy|) <= 13`) at 2x2 center!
                in_m_h = (np.abs(lx_g + 0.5 - mx) <= ar_sq) & (np.abs(ly_g + 0.5 - my) <= ar_sq)
                in_b_h = (np.abs(lx_g + 0.5 - bx) <= ar_sq) & (np.abs(ly_g + 0.5 - by) <= ar_sq)
                elig = (~claimed_city_dual[y0b:y1b, x0b:x1b]) & own_zone[y0b:y1b, x0b:x1b]
                dual_h = in_m_h & in_b_h & elig
                single_h = (in_m_h ^ in_b_h) & elig

                h_ok_loc = ok_2x2[y0b:y1b, x0b:x1b].copy()
                sh_h, sw_h = h_ok_loc.shape
                # Clear any 2x2 top-left touching existing reserved_3x3 (CC/earlier hubs) OR earlier city houses' street ring
                res_sub = reserved_3x3[y0b:y1b, x0b:x1b] | claimed_houses[y0b:y1b, x0b:x1b]
                if res_sub.any():
                    rys, rxs = np.nonzero(res_sub)
                    for ry_i, rx_i in zip(rys, rxs):
                        h_ok_loc[max(0, ry_i - 2) : min(sh_h, ry_i + 2), max(0, rx_i - 2) : min(sw_h, rx_i + 2)] = False
                # Clear 2x2 top-left anchors touching candidate M or B 5x5 (`BuildingMargin=1`) plaza!
                for ty, tx in ((my, mx), (by, bx)):
                    ky0, ky1 = max(0, ty - 3 - y0b), min(sh_h, ty + 3 - y0b)
                    kx0, kx1 = max(0, tx - 3 - x0b), min(sw_h, tx + 3 - x0b)
                    h_ok_loc[ky0:ky1, kx0:kx1] = False

                nd, ns, axis, loc_pts = _pack_2xN_strips(
                    h_ok_loc, dual_h, single_h,
                    my - y0b, mx - x0b, by - y0b, bx - x0b,
                )
                if nd < min_h:
                    continue
                # Grass consumed by actual packed dual-aura houses (penalizing contiguous prime meadows heavily!)
                g_used = 0
                pg_cost = 0.0
                for hx_l, hy_l in loc_pts:
                    gx, gy = x0b + hx_l, y0b + hy_l
                    g_used += int(grass[gy : gy + 2, gx : gx + 2].sum())
                    pg_cost += float(prime_grass_np[gy : gy + 2, gx : gx + 2].sum())

                # Pure vanilla gold/colonist economy + cliff-backing bonus - prime-meadow opportunity cost - travel cost
                econ_val = nd * 1.35 + ns * 0.35
                back_bonus = 14.0 * float(ann_backing[my, mx])
                meadow_pen = pg_cost * 0.28 * base_grass_pen
                gd = float(geo_dist[my, mx])
                dist_pen = dist_w * gd
                val = econ_val + back_bonus - meadow_pen - dist_pen
                if val > best_hub_val:
                    best_hub_val = val
                    in_m_px = (np.abs(lx_g - mx) <= ar_sq) & (np.abs(ly_g - my) <= ar_sq)
                    in_b_px = (np.abs(lx_g - bx) <= ar_sq) & (np.abs(ly_g - by) <= ar_sq)
                    dual_px = in_m_px & in_b_px & elig
                    best_bbox = (y0b, y1b, x0b, x1b, dual_px)
                    world_pts = [(int(cx0 + x0b + hx_l), int(cy0 + y0b + hy_l)) for hx_l, hy_l in loc_pts]
                    est_g = (
                        nd * STONEHOUSE_GOLD_8H * BANK_AURA_GOLD_MUL
                        + 0.5 * ns * STONEHOUSE_GOLD_8H * BANK_AURA_GOLD_MUL
                        + 0.5 * ns * STONEHOUSE_GOLD_8H
                    )
                    est_f = (
                        (nd + 0.5 * ns) * STONEHOUSE_FOOD_NEED * MARKET_AURA_FOOD_MUL
                        + 0.5 * ns * STONEHOUSE_FOOD_NEED
                    )
                    best_hub = CityHub(
                        tier=tier,
                        market_xy=(int(cx0 + mx), int(cy0 + my)),
                        bank_xy=(int(cx0 + bx), int(cy0 + by)),
                        est_houses=int(nd),
                        est_single_houses=int(ns),
                        est_gold_8h=round(float(est_g), 1),
                        est_food_need=round(float(est_f), 1),
                        grass_used=int(g_used),
                        geo_dist=round(gd, 1),
                        strip_axis=axis,
                        house_anchors=world_pts,
                    )

        if best_hub is not None and best_bbox is not None:
            # Prune any dead-end 2x2 house anchor lacking >= 2 free orthogonal perimeter tiles (real street access)
            y0b, y1b, x0b, x1b, dual_px = best_bbox
            sh, sw = y1b - y0b, x1b - x0b
            occ_loc = (~walk[y0b:y1b, x0b:x1b]) | reserved_3x3[y0b:y1b, x0b:x1b] | claimed_houses[y0b:y1b, x0b:x1b]
            for wx_c, wy_c in (best_hub.market_xy, best_hub.bank_xy):
                lx_c, ly_c = wx_c - cx0 - x0b, wy_c - cy0 - y0b
                occ_loc[max(0, ly_c - 1) : min(sh, ly_c + 2), max(0, lx_c - 1) : min(sw, lx_c + 2)] = True
            for hx_w, hy_w in best_hub.house_anchors:
                hx_l, hy_l = hx_w - cx0 - x0b, hy_w - cy0 - y0b
                occ_loc[hy_l : hy_l + 2, hx_l : hx_l + 2] = True
            clean_pts: List[Tuple[int, int]] = []
            for hx_w, hy_w in best_hub.house_anchors:
                hx_l, hy_l = hx_w - cx0 - x0b, hy_w - cy0 - y0b
                perim = (
                    (hy_l - 1, hx_l), (hy_l - 1, hx_l + 1),
                    (hy_l + 2, hx_l), (hy_l + 2, hx_l + 1),
                    (hy_l, hx_l - 1), (hy_l + 1, hx_l - 1),
                    (hy_l, hx_l + 2), (hy_l + 1, hx_l + 2),
                )
                free_n = sum(1 for py_i, px_i in perim if 0 <= py_i < sh and 0 <= px_i < sw and not occ_loc[py_i, px_i])
                if free_n >= 2:
                    clean_pts.append((hx_w, hy_w))
            if len(clean_pts) != len(best_hub.house_anchors):
                best_hub.house_anchors = clean_pts
                best_hub.est_houses = len(clean_pts)
                nd_c, ns_c = best_hub.est_houses, best_hub.est_single_houses
                best_hub.est_gold_8h = round(float(nd_c * STONEHOUSE_GOLD_8H * BANK_AURA_GOLD_MUL + 0.5 * ns_c * STONEHOUSE_GOLD_8H * (BANK_AURA_GOLD_MUL + 1.0)), 1)
                best_hub.est_food_need = round(float((nd_c + 0.5 * ns_c) * STONEHOUSE_FOOD_NEED * MARKET_AURA_FOOD_MUL + 0.5 * ns_c * STONEHOUSE_FOOD_NEED), 1)
                best_hub.grass_used = sum(int(grass[hy_w - cy0 : hy_w - cy0 + 2, hx_w - cx0 : hx_w - cx0 + 2].sum()) for hx_w, hy_w in clean_pts)

            city_hubs.append(best_hub)
            claimed_city_dual[y0b:y1b, x0b:x1b] |= dual_px
            for hx_w, hy_w in best_hub.house_anchors:
                claimed_city_dual[hy_w - cy0 : hy_w - cy0 + 2, hx_w - cx0 : hx_w - cx0 + 2] = True
                claimed_houses[hy_w - cy0 : hy_w - cy0 + 2, hx_w - cx0 : hx_w - cx0 + 2] = True
            for wx_c, wy_c in (best_hub.market_xy, best_hub.bank_xy):
                lx_c, ly_c = wx_c - cx0, wy_c - cy0
                reserved_3x3[ly_c - 1 : ly_c + 2, lx_c - 1 : lx_c + 2] = True

    # --- STEP B: Exact Non-Overlapping Farm Plan (strictly outside M ∩ B housing circles & BuildingMargin=1 cores!) ---
    def _dilate_3x3_bool(m: np.ndarray) -> np.ndarray:
        out = m.copy()
        out[1:, :] |= m[:-1, :]; out[:-1, :] |= m[1:, :]
        tmp = out.copy()
        out[:, 1:] |= tmp[:, :-1]; out[:, :-1] |= tmp[:, 1:]
        return out

    res_dil1_b = _dilate_3x3_bool(reserved_3x3)
    farm_claimed = claimed_city_dual | res_dil1_b | oil_keepout | ore_keepout | blocked_env
    farm_avail = (~farm_claimed) & own_zone & reachable
    # Build top-left 2x2 availability & greedily pick highest-yield non-overlapping Farms
    farm_spots: List[Tuple[int, int, int]] = []
    farm_food_map = np.zeros((H, W), dtype=np.float32)
    farm_zone_mask = np.zeros((H, W), dtype=bool)
    farm_cand_mask = ok_2x2 & farm_avail & (geo_dist <= 110.0) & (farm_yield_np >= 32.0)
    # Slight distance preference so T1/T2 farms get picked cleanly first
    f_score = np.where(farm_cand_mask, farm_yield_np - 0.14 * geo_dist, -1e9)
    while len(farm_spots) < MAX_FARMS:
        bi = int(np.argmax(f_score))
        if f_score.reshape(-1)[bi] < 18.0:
            break
        fy, fx = int(bi // W), int(bi % W)
        # Recompute exact live yield excluding already-claimed 6x6 tilled tiles
        ry0, ry1 = max(0, fy - 2), min(H, fy + 4)
        rx0, rx1 = max(0, fx - 2), min(W, fx + 4)
        sub_av = farm_avail[ry0:ry1, rx0:rx1].copy()
        sub_av[fy - ry0 : fy - ry0 + 2, fx - rx0 : fx - rx0 + 2] = False
        fyld = int(min(64.0, (grass[ry0:ry1, rx0:rx1] * 2 + earth[ry0:ry1, rx0:rx1])[sub_av].sum()))
        if fyld < 30 or not farm_avail[fy : fy + 2, fx : fx + 2].all():
            f_score[fy, fx] = -1e9
            continue
        farm_spots.append((int(cx0 + fx), int(cy0 + fy), fyld))
        farm_food_map[fy, fx] = float(fyld)
        farm_avail[ry0:ry1, rx0:rx1] = False
        farm_zone_mask[ry0:ry1, rx0:rx1] = True
        # Zero exclusion radius (`r=4.5`) in f_score
        ey0, ey1 = max(0, fy - 5), min(H, fy + 6)
        ex0, ex1 = max(0, fx - 5), min(W, fx + 6)
        f_score[ey0:ey1, ex0:ex1] = -1e9

    # --- STEP C: Hierarchical WareHouse Hubs (W1, W2, W3) maximizing +20% aura on farms + extractors ---
    # Thin out dense extractor maps with local max (approximate discrete Sawmill/Quarry slots)
    with torch.no_grad():
        def _peaks(arr: np.ndarray, ksz: int, thresh: float) -> np.ndarray:
            t = torch.from_numpy(arr.astype(np.float32)).view(1, 1, H, W).to(dev)
            pm = F.max_pool2d(t, kernel_size=ksz, stride=1, padding=ksz // 2)
            out = torch.where((t >= pm - 1e-4) & (t >= thresh), t, torch.zeros_like(t))
            return out.view(H, W).cpu().numpy()

        saw_p = _peaks(saw_y_np * (own_zone & reachable), 9, 8.0)
        stone_p = _peaks(stone_y_np * (own_zone & reachable), 5, 4.0)
        iron_p = _peaks(iron_y_np * (own_zone & reachable), 5, 4.0)
        gold_p = _peaks(gold_y_np * (own_zone & reachable), 5, 4.0)
        oil_p = oil_mask.astype(np.float32) * (own_zone & reachable)

    wh_hubs: List[WarehouseHub] = []
    wh_covered = np.zeros((H, W), dtype=bool)
    farm_center_mask = farm_food_map > 0.0
    farm_barn_mask = np.zeros((H, W), dtype=bool)
    for fx_w, fy_w, _fyld in farm_spots:
        fx_l, fy_l = fx_w - cx0, fy_w - cy0
        farm_barn_mask[fy_l : fy_l + 2, fx_l : fx_l + 2] = True

    dual_dil3 = _dilate_3x3_bool(claimed_city_dual)
    barn_dil2 = _dilate_3x3_bool(_dilate_3x3_bool(farm_barn_mask))

    wh_tiers = (
        (1, 8.0, 36.0, 1.0, 32.0),
        (2, 24.0, 82.0, 0.45, 50.0),
        (3, 40.0, 122.0, 0.25, 60.0),
    )
    for tier, g_lo, g_hi, dist_w, min_val in wh_tiers:
        uncov = (~wh_covered).astype(np.float32)
        val_grid = uncov * (
            farm_food_map * 1.45
            + saw_p * 1.15
            + stone_p * 2.20
            + iron_p * 2.40
            + gold_p * 1.80
            + oil_p * 38.0
        )
        with torch.no_grad():
            cov_val = _conv_same(torch.from_numpy(val_grid).to(dev), k_d13).cpu().numpy()
        res_dil2 = _dilate_3x3_bool(_dilate_3x3_bool(reserved_3x3))
        cand_w = ok_3x3 & own_zone & reachable & (~res_dil2) & (~barn_dil2) & (geo_dist >= g_lo) & (geo_dist <= g_hi)
        for pw in wh_hubs:
            px, py = pw.xy[0] - cx0, pw.xy[1] - cy0
            cand_w &= ((xx_np - px) ** 2 + (yy_np - py) ** 2) >= (18.0 ** 2)
        if not cand_w.any():
            continue
        # Strongly prefer placing WareHouse outside M∩B dual aura so it doesn't destroy 2xN housing slots
        cand_w_out = cand_w & (~dual_dil3)
        use_mask = cand_w_out if (cand_w_out.any() and float(cov_val[cand_w_out].max()) >= min_val) else cand_w
        w_sc = np.where(use_mask, cov_val - np.where(dual_dil3, 55.0, 0.0) - np.where(farm_zone_mask, 16.0, 0.0) - dist_w * geo_dist * 1.5, -1e9)
        bi = int(np.argmax(w_sc))
        if cov_val.reshape(-1)[bi] < min_val or w_sc.reshape(-1)[bi] < -1e8:
            continue
        wy_c, wx_c = int(bi // W), int(bi % W)
        if wy_c < 2 or wy_c >= H - 2 or wx_c < 2 or wx_c >= W - 2:
            continue
        if reserved_3x3[wy_c - 2 : wy_c + 3, wx_c - 2 : wx_c + 3].any():
            continue
        # If forced inside a city's M∩B edge, remove any 2x2 house anchor touching WareHouse's 5x5 (`BuildingMargin=1`) ring
        wx_w, wy_w = int(cx0 + wx_c), int(cy0 + wy_c)
        if dual_dil3[wy_c, wx_c]:
            for ch in city_hubs:
                kept = [(hx, hy) for (hx, hy) in ch.house_anchors if not (hx <= wx_w + 2 and hx + 1 >= wx_w - 2 and hy <= wy_w + 2 and hy + 1 >= wy_w - 2)]
                if len(kept) != len(ch.house_anchors):
                    ch.house_anchors = kept
                    ch.est_houses = len(kept)
                    nd_c, ns_c = ch.est_houses, ch.est_single_houses
                    ch.est_gold_8h = round(float(nd_c * STONEHOUSE_GOLD_8H * BANK_AURA_GOLD_MUL + 0.5 * ns_c * STONEHOUSE_GOLD_8H * (BANK_AURA_GOLD_MUL + 1.0)), 1)
                    ch.est_food_need = round(float((nd_c + 0.5 * ns_c) * STONEHOUSE_FOOD_NEED * MARKET_AURA_FOOD_MUL + 0.5 * ns_c * STONEHOUSE_FOOD_NEED), 1)
        in_w = (np.abs(xx_np - wx_c) <= ar_sq) & (np.abs(yy_np - wy_c) <= ar_sq)
        m_new = in_w & (~wh_covered)
        wh_hubs.append(
            WarehouseHub(
                tier=tier,
                xy=(wx_w, wy_w),
                est_farms=int((farm_center_mask & m_new).sum()),
                est_farm_food=round(float(farm_food_map[m_new].sum() * WAREHOUSE_AURA_RES_MUL), 1),
                est_wood_yield=round(float(saw_p[m_new].sum() * WAREHOUSE_AURA_RES_MUL), 1),
                est_stone_yield=round(float(stone_p[m_new].sum() * WAREHOUSE_AURA_RES_MUL), 1),
                est_iron_yield=round(float(iron_p[m_new].sum() * WAREHOUSE_AURA_RES_MUL), 1),
                est_oil_count=int(oil_p[m_new].sum()),
                geo_dist=round(float(geo_dist[wy_c, wx_c]), 1),
            )
        )
        wh_covered |= in_w
        reserved_3x3[wy_c - 1 : wy_c + 2, wx_c - 1 : wx_c + 2] = True

    # --- STEP D: Industrial / Military 3x3 Spots (strictly outside M∩B & BuildingMargin=1 clear!) ---
    ind_roles = ("WoodWorkshop", "Barracks", "StoneWorkshop", "Barracks", "Foundry", "PowerPlant", "PowerPlant", "AdvUnitCenter")
    industrial_spots: List[Tuple[int, int, str]] = []
    ind_forbid = _dilate_3x3_bool(_dilate_3x3_bool(reserved_3x3)) | dual_dil3 | barn_dil2 | farm_zone_mask | oil_keepout
    ind_cand = ok_3x3 & own_zone & reachable & (~ind_forbid) & (geo_dist >= 5.0) & (geo_dist <= 40.0)
    ind_sc = np.where(ind_cand, -geo_dist - 12.0 * prime_grass_np - 3.5 * grass.astype(np.float32), -1e9)
    for role in ind_roles:
        bi = int(np.argmax(ind_sc))
        if ind_sc.reshape(-1)[bi] < -1e8:
            break
        iy, ix = int(bi // W), int(bi % W)
        if iy < 2 or iy >= H - 2 or ix < 2 or ix >= W - 2 or reserved_3x3[iy - 2 : iy + 3, ix - 2 : ix + 3].any():
            ind_sc[iy, ix] = -1e9
            continue
        industrial_spots.append((int(cx0 + ix), int(cy0 + iy), role))
        reserved_3x3[iy - 1 : iy + 2, ix - 1 : ix + 2] = True
        ind_sc[max(0, iy - 4) : min(H, iy + 5), max(0, ix - 4) : min(W, ix + 5)] = -1e9

    # --- STEP E: Exact 1x Dinic Global Min-Cut + Straight H/V Snapping (T1 core & T2 expansion) ---
    outer_reach = _compute_outer_reachable_2x(blocked_env, play)
    ally_ccs_loc = [(ax_w - cx0, ay_w - cy0) for ax_w, ay_w in ally_ccs]
    close_allies = [(ax, ay) for ax, ay in ally_ccs_loc if math.hypot(ax - cc_x, ay - cc_y) <= 45.0]
    all_ccs_local = [(cc_x, cc_y)] + ally_ccs_loc

    def _dilate_k(m: np.ndarray, steps: int) -> np.ndarray:
        out = m.copy()
        for _ in range(steps):
            out = _dilate_3x3_bool(out)
        return out

    # Per-tier city dual buffers (4-tile stand-off so walls never hug the outer rim of StoneHouses!)
    t1_city_m = np.zeros((H, W), dtype=bool)
    t2_city_m = np.zeros((H, W), dtype=bool)
    for ch in city_hubs:
        mx_l, my_l = ch.market_xy[0] - cx0, ch.market_xy[1] - cy0
        bx_l, by_l = ch.bank_xy[0] - cx0, ch.bank_xy[1] - cy0
        in_d = (np.abs(xx_np - mx_l) <= ar_sq) & (np.abs(yy_np - my_l) <= ar_sq) & (np.abs(xx_np - bx_l) <= ar_sq) & (np.abs(yy_np - by_l) <= ar_sq)
        for hx_w, hy_w in ch.house_anchors:
            in_d[hy_w - cy0 : hy_w - cy0 + 2, hx_w - cx0 : hx_w - cx0 + 2] = True
        if ch.tier == 1:
            t1_city_m |= in_d
        elif ch.tier == 2:
            t2_city_m |= in_d
    t1_city_buf = _dilate_k(t1_city_m, 4)
    t2_city_buf = _dilate_k(t2_city_m, 4)

    close_ally_buf = np.zeros((H, W), dtype=bool)
    for ax, ay in close_allies:
        close_ally_buf |= ((xx_np - ax) ** 2 + (yy_np - ay) ** 2) <= (8.5 ** 2)

    forbid_wall_t1 = claimed_city_dual | t1_city_buf | reserved_3x3 | cc_mask | close_ally_buf | farm_barn_mask | oil_keepout
    t1_seeds = [(cc_x, cc_y)] + [(ch.market_xy[0] - cx0, ch.market_xy[1] - cy0) for ch in city_hubs if ch.tier == 1]
    if close_allies:
        # Clustered multi-faction spawn: compute joint outer ring so allies never wall each other off,
        # then assign each complete choke component to the player whose CC is closest to its midpoint!
        t1_seeds = t1_seeds + close_allies
        t1_r_max = min(66.0, max(54.0, max(math.hypot(ax - cc_x, ay - cc_y) for ax, ay in close_allies) + 30.0))
        t1_oz_filter = None
    else:
        # Solo or spread multi-faction: keep T1 walls strictly inside own_zone
        if ally_ccs_loc:
            forbid_wall_t1 = forbid_wall_t1 | (~own_zone)
        t1_r_max = 54.0
        t1_oz_filter = own_zone if ally_ccs_loc else None

    t1_segs, t1_sealed_loc, wm1 = _compute_min_cut_walls(
        blocked_env, play, forbid_wall_t1, farm_zone_mask, outer_reach, t1_seeds, cc_x, cc_y,
        r_min=10.0, r_max=t1_r_max, tier=1,
        existing_wall_mask=np.zeros((H, W), dtype=bool),
        own_zone_filter=t1_oz_filter,
        all_ccs_local=all_ccs_local if ally_ccs_loc else None,
    )
    if not t1_sealed_loc:
        # Rare tight corridor or adjacent T2/T3 city bridging past r_max: protect only T1 city (+1 buffer)
        # so early T1 wall can cleanly seal between C1 and future C2/C3 (demolished on later expansion)
        forbid_t1_rel = _dilate_k(t1_city_m, 1) | reserved_3x3 | cc_mask | farm_barn_mask | oil_keepout
        if ally_ccs_loc and not close_allies:
            forbid_t1_rel = forbid_t1_rel | (~own_zone)
        t1_segs, t1_sealed_loc, wm1 = _compute_min_cut_walls(
            blocked_env, play, forbid_t1_rel, farm_zone_mask, outer_reach, t1_seeds, cc_x, cc_y,
            r_min=8.0, r_max=t1_r_max, tier=1,
            existing_wall_mask=np.zeros((H, W), dtype=bool),
            own_zone_filter=t1_oz_filter,
            all_ccs_local=all_ccs_local if ally_ccs_loc else None,
        )
    t1_sealed = t1_sealed_loc and _verify_1x_sealed_from_border(blocked_env, wm1, play, cc_x, cc_y)

    t2_whs = [(wh.xy[0] - cx0, wh.xy[1] - cy0) for wh in wh_hubs if wh.tier <= 2]
    t2_wh_buf = np.zeros((H, W), dtype=bool)
    for wx_l, wy_l in t2_whs:
        # Enclose W1/W2's actual farm zone (`r=9`) so Dinic never wraps a tiny claustrophobic box around a 3x3 WareHouse!
        t2_wh_buf |= ((xx_np - wx_l) ** 2 + (yy_np - wy_l) ** 2) <= (9.0 ** 2)

    t2_seeds = (
        t1_seeds
        + [(ch.market_xy[0] - cx0, ch.market_xy[1] - cy0) for ch in city_hubs if ch.tier == 2]
        + t2_whs
    )
    max_t2_sd = max(math.hypot(sx - cc_x, sy - cc_y) for sx, sy in t2_seeds)
    t2_r_max = float(np.clip(max(88.0, max_t2_sd + AURA_RADIUS + 12.0), 88.0, 114.0))
    forbid_wall_t2 = claimed_city_dual | t1_city_buf | t2_city_buf | t2_wh_buf | reserved_3x3 | cc_mask | close_ally_buf | farm_barn_mask | oil_keepout
    if ally_ccs_loc and not close_allies:
        forbid_wall_t2 = forbid_wall_t2 | (~own_zone)
    # Reuse T1 walls on unexpanded flanks (just like veteran TAB players push out only the expanding side!)
    t2_segs, t2_sealed_loc, _wm2 = _compute_min_cut_walls(
        blocked_env, play, forbid_wall_t2, farm_zone_mask, outer_reach, t2_seeds, cc_x, cc_y,
        r_min=10.0, r_max=t2_r_max, tier=2,
        existing_wall_mask=wm1,
        own_zone_filter=own_zone if (ally_ccs_loc and not close_allies) else None,
        all_ccs_local=all_ccs_local if ally_ccs_loc else None,
    )
    if not t2_sealed_loc:
        # Rare T3 city bridging past t2_r_max: protect only T1+T2 cities (+1 buffer) and reserved cores
        forbid_t2_rel = _dilate_k(t1_city_m | t2_city_m, 1) | reserved_3x3 | cc_mask | farm_barn_mask | oil_keepout
        if ally_ccs_loc and not close_allies:
            forbid_t2_rel = forbid_t2_rel | (~own_zone)
        t2_segs, t2_sealed_loc, _wm2 = _compute_min_cut_walls(
            blocked_env, play, forbid_t2_rel, farm_zone_mask, outer_reach, t2_seeds, cc_x, cc_y,
            r_min=8.0, r_max=t2_r_max, tier=2,
            existing_wall_mask=wm1,
            own_zone_filter=own_zone if (ally_ccs_loc and not close_allies) else None,
            all_ccs_local=all_ccs_local if ally_ccs_loc else None,
        )

    wall_segs: List[WallSegment] = []
    for ws in t1_segs + t2_segs:
        wall_segs.append(
            WallSegment(
                tier=ws.tier,
                x1=int(cx0 + ws.x1), y1=int(cy0 + ws.y1),
                x2=int(cx0 + ws.x2), y2=int(cy0 + ws.y2),
                span=ws.span, dist_cc=ws.dist_cc,
            )
        )

    # Exact steady-state StoneHouse summary metrics
    tot_h = sum(ch.est_houses for ch in city_hubs)
    tot_hs = sum(ch.est_single_houses for ch in city_hubs)
    tot_g8 = sum(ch.est_gold_8h for ch in city_hubs)
    tot_f_need = sum(ch.est_food_need for ch in city_hubs)
    # Food from planned farms (with +20% if inside any WareHouse aura) + 20 CC base + ~60 Hunter/Fisherman
    tot_f_prod = 20.0 + 60.0
    for fx_w, fy_w, fyld in farm_spots:
        in_any_w = any((abs(fx_w - wh.xy[0]) <= ar_sq and abs(fy_w - wh.xy[1]) <= ar_sq) for wh in wh_hubs)
        tot_f_prod += fyld * (WAREHOUSE_AURA_RES_MUL if in_any_w else 1.0)
    eff_fph = tot_f_need / max(1.0, float(tot_h + tot_hs))
    sust_pop = min(float(tot_h + tot_hs), tot_f_prod / max(8.0, eff_fph)) * STONEHOUSE_COLONISTS
    t1_h = city_hubs[0].est_houses if city_hubs and city_hubs[0].tier == 1 else 0
    t1_gpct = (100.0 * city_hubs[0].grass_used / max(1, t1_h * 4)) if (city_hubs and t1_h > 0) else 0.0
    dt_ms = (time.perf_counter() - t0) * 1000.0

    summary = {
        "n_cities": float(len(city_hubs)),
        "n_warehouses": float(len(wh_hubs)),
        "n_farms": float(len(farm_spots)),
        "t1_houses": float(t1_h),
        "t1_grass_pct": round(t1_gpct, 1),
        "total_dual_houses": float(tot_h),
        "total_single_houses": float(tot_hs),
        "total_gold_8h": round(float(tot_g8), 1),
        "total_food_prod": round(float(tot_f_prod), 1),
        "total_sust_pop": round(float(sust_pop), 0),
        "t1_wall_segs": float(len(t1_segs)),
        "t1_wall_tiles": float(sum(s.span for s in t1_segs)),
        "t1_sealed_1x": 1.0 if t1_sealed else 0.0,
        "t1_sealed_loc": 1.0 if t1_sealed_loc else 0.0,
        "t2_wall_segs": float(len(t2_segs)),
        "t2_wall_tiles": float(sum(s.span for s in t2_segs)),
        "t2_sealed_loc": 1.0 if t2_sealed_loc else 0.0,
        "grass_ratio_pct": round(g_ratio * 100.0, 1),
        "solve_ms": round(dt_ms, 1),
    }

    return MasterBlueprint(
        grid_n=gn,
        survival_ncells=int(snap.survival_ncells),
        theme_id=int(snap.theme_id),
        cc_xy=(cc_wx, cc_wy),
        slot=slot,
        ally_ccs=ally_ccs,
        source="oracle_static",
        city_hubs=city_hubs,
        warehouse_hubs=wh_hubs,
        farm_spots=farm_spots,
        industrial_spots=industrial_spots,
        wall_segments=wall_segs,
        summary=summary,
    )


def render_blueprint_png(
    snap: TabMapSnapshot,
    bp: MasterBlueprint,
    out_path: str | Path,
    title: str = "",
) -> None:
    """Renders a crisp side-by-side PNG: left = full playable map blueprint, right = 64x64 T1 core zoom."""
    pys, pxs = np.nonzero(snap.playable > 0)
    if len(pys) == 0:
        return
    y0, y1 = max(0, int(pys.min()) - 2), min(snap.grid_n, int(pys.max()) + 3)
    x0, x1 = max(0, int(pxs.min()) - 2), min(snap.grid_n, int(pxs.max()) + 3)
    H, W = y1 - y0, x1 - x0

    def _render_crop(rx0: int, ry0: int, rw: int, rh: int, draw_house_rects: bool = True) -> np.ndarray:
        img = np.full((rh, rw, 3), (20, 20, 24), dtype=np.uint8)
        terr = snap.terrain[ry0 : ry0 + rh, rx0 : rx0 + rw]
        objs = snap.objects[ry0 : ry0 + rh, rx0 : rx0 + rw]
        play = snap.playable[ry0 : ry0 + rh, rx0 : rx0 + rw] > 0

        img[play] = (86, 72, 56)                            # Earth
        img[play & (terr == TERRAIN_GRASS)] = (66, 128, 56) # Lush grass
        img[terr == TERRAIN_WATER] = (32, 84, 130)          # Water
        img[objs == OBJ_MOUNTAIN] = (46, 46, 54)            # Mountain
        img[objs == OBJ_TREE] = (22, 68, 30)                # Forest
        img[objs == OBJ_STONE] = (162, 162, 170)            # Stone
        img[objs == OBJ_IRON] = (118, 134, 156)             # Iron
        img[objs == OBJ_GOLD] = (232, 196, 52)              # Gold
        img[~play] = (14, 14, 18)

        # Dim ally Voronoi territory slightly if multi-faction
        yy, xx = np.mgrid[0:rh, 0:rw]
        wx, wy = xx + rx0, yy + ry0
        if bp.ally_ccs:
            d_my = np.hypot(wx - bp.cc_xy[0], wy - bp.cc_xy[1])
            d_al = np.full((rh, rw), 9999.0, dtype=np.float32)
            for ax, ay in bp.ally_ccs:
                d_al = np.minimum(d_al, np.hypot(wx - ax, wy - ay))
            ally_m = play & (d_my > d_al)
            img[ally_m] = (img[ally_m].astype(np.int32) * 55 // 100).astype(np.uint8)

        ar_viz = float(int(math.floor(AURA_RADIUS)))
        # 1. WareHouse auras (soft emerald)
        for wh in bp.warehouse_hubs:
            in_w = play & (np.abs(wx - wh.xy[0]) <= ar_viz) & (np.abs(wy - wh.xy[1]) <= ar_viz)
            img[in_w] = ((img[in_w].astype(np.int32) * 3 + np.array([70, 230, 150])) // 4).astype(np.uint8)

        # 2. City Market∩Bank dual auras (T1 gold, T2 violet, T3 sky)
        tier_cols = {1: np.array([255, 215, 70]), 2: np.array([205, 130, 255]), 3: np.array([100, 200, 255])}
        for ch in bp.city_hubs:
            tc = tier_cols.get(ch.tier, np.array([255, 215, 70]))
            in_m = play & (np.abs(wx - ch.market_xy[0]) <= ar_viz) & (np.abs(wy - ch.market_xy[1]) <= ar_viz)
            in_b = play & (np.abs(wx - ch.bank_xy[0]) <= ar_viz) & (np.abs(wy - ch.bank_xy[1]) <= ar_viz)
            dual = in_m & in_b
            sing = in_m ^ in_b
            img[sing] = ((img[sing].astype(np.int32) * 5 + tc) // 6).astype(np.uint8)
            img[dual] = ((img[dual].astype(np.int32) * 2 + tc) // 3).astype(np.uint8)

        # 3. Planned Farm 6x6 tilled rings & 2x2 barns
        for fx, fy, _fyld in bp.farm_spots:
            sx0, sx1 = max(0, fx - 2 - rx0), min(rw, fx + 4 - rx0)
            sy0, sy1 = max(0, fy - 2 - ry0), min(rh, fy + 4 - ry0)
            if sx1 > sx0 and sy1 > sy0:
                sub = img[sy0:sy1, sx0:sx1]
                img[sy0:sy1, sx0:sx1] = ((sub.astype(np.int32) + np.array([150, 215, 68])) // 2).astype(np.uint8)
            bx0, bx1 = max(0, fx - rx0), min(rw, fx + 2 - rx0)
            by0, by1 = max(0, fy - ry0), min(rh, fy + 2 - ry0)
            if bx1 > bx0 and by1 > by0:
                img[by0:by1, bx0:bx1] = (232, 146, 38)

        # 4. Exact planned 2xN StoneHouse 2x2 anchors
        if draw_house_rects:
            for ch in bp.city_hubs:
                for hx, hy in ch.house_anchors:
                    bx0, bx1 = max(0, hx - rx0), min(rw, hx + 2 - rx0)
                    by0, by1 = max(0, hy - ry0), min(rh, hy + 2 - ry0)
                    if bx1 > bx0 and by1 > by0:
                        img[by0:by1, bx0:bx1] = (255, 232, 138)

        # 5. Industrial / Military 3x3 spots (violet-gray)
        for ix, iy, _role in bp.industrial_spots:
            sx0, sx1 = max(0, ix - 1 - rx0), min(rw, ix + 2 - rx0)
            sy0, sy1 = max(0, iy - 1 - ry0), min(rh, iy + 2 - ry0)
            if sx1 > sx0 and sy1 > sy0:
                img[sy0:sy1, sx0:sx1] = (176, 98, 218)

        # 6. Reserved 3x3 Market (magenta), Bank (cyan), WareHouse (bright green)
        for ch in bp.city_hubs:
            for (cx, cy), col in ((ch.market_xy, (255, 58, 178)), (ch.bank_xy, (42, 232, 255))):
                sx0, sx1 = max(0, cx - 1 - rx0), min(rw, cx + 2 - rx0)
                sy0, sy1 = max(0, cy - 1 - ry0), min(rh, cy + 2 - ry0)
                if sx1 > sx0 and sy1 > sy0:
                    img[sy0:sy1, sx0:sx1] = col
        for wh in bp.warehouse_hubs:
            ux, uy = wh.xy
            sx0, sx1 = max(0, ux - 1 - rx0), min(rw, ux + 2 - rx0)
            sy0, sy1 = max(0, uy - 1 - ry0), min(rh, uy + 2 - ry0)
            if sx1 > sx0 and sy1 > sy0:
                img[sy0:sy1, sx0:sx1] = (46, 255, 118)

        # 7. Oil pools (black-gold)
        for ox, oy in (snap.oil_sources if len(snap.oil_sources) > 0 else []):
            px, py = int(ox) - rx0, int(oy) - ry0
            if 0 <= px < rw and 0 <= py < rh:
                img[max(0, py - 1) : min(rh, py + 2), max(0, px - 1) : min(rw, px + 2)] = (18, 18, 22)
                img[py, px] = (255, 210, 40)

        # 8. Command Centers (mine = white-cyan 5x5, ally = warm amber-gray 5x5 drawn after dimming)
        for ax, ay in bp.ally_ccs:
            sx0, sx1 = max(0, ax - 2 - rx0), min(rw, ax + 3 - rx0)
            sy0, sy1 = max(0, ay - 2 - ry0), min(rh, ay + 3 - ry0)
            if sx1 > sx0 and sy1 > sy0:
                img[sy0:sy1, sx0:sx1] = (212, 174, 112)
        sx0, sx1 = max(0, bp.cc_xy[0] - 2 - rx0), min(rw, bp.cc_xy[0] + 3 - rx0)
        sy0, sy1 = max(0, bp.cc_xy[1] - 2 - ry0), min(rh, bp.cc_xy[1] + 3 - ry0)
        if sx1 > sx0 and sy1 > sy0:
            img[sy0:sy1, sx0:sx1] = (120, 250, 255)

        # 9. Wall lines (T1 = crisp white, T2 = bright red-orange)
        for ws in bp.wall_segments:
            wcol = (255, 255, 255) if ws.tier == 1 else (255, 92, 48)
            for lx, ly in _bresenham(ws.x1, ws.y1, ws.x2, ws.y2):
                px, py = lx - rx0, ly - ry0
                if 0 <= px < rw and 0 <= py < rh:
                    img[py, px] = wcol
        return img

    full_rgb = _render_crop(x0, y0, W, H, draw_house_rects=True)
    # T1 zoomed 72x72 window centered midway between CC and T1 Market
    if bp.city_hubs:
        zcx = int(round(0.45 * bp.cc_xy[0] + 0.55 * bp.city_hubs[0].market_xy[0]))
        zcy = int(round(0.45 * bp.cc_xy[1] + 0.55 * bp.city_hubs[0].market_xy[1]))
    else:
        zcx, zcy = bp.cc_xy
    zw = min(72, int(snap.grid_n))
    zx0 = int(np.clip(zcx - zw // 2, 0, max(0, snap.grid_n - zw)))
    zy0 = int(np.clip(zcy - zw // 2, 0, max(0, snap.grid_n - zw)))
    zoom_rgb = _render_crop(zx0, zy0, zw, zw, draw_house_rects=True)

    panel_h = 720
    full_w = int(round(panel_h * W / max(1, H)))
    zoom_w = panel_h
    pad = 12
    header = 50
    canvas = Image.new("RGB", (full_w + zoom_w + pad * 3, panel_h + header + pad), (18, 18, 22))
    draw = ImageDraw.Draw(canvas)
    s = bp.summary
    tname = THEME_NAMES.get(bp.theme_id, str(bp.theme_id))
    hdr1 = title or f"OracleBlueprint | {tname} ({bp.survival_ncells}) | C={int(s.get('n_cities',0))} W={int(s.get('n_warehouses',0))} F={int(s.get('n_farms',0))}"
    hdr2 = (
        f"T1={int(s.get('t1_houses',0))}h (grass={s.get('t1_grass_pct',0):.0f}%) | "
        f"TotalDual={int(s.get('total_dual_houses',0))}h Food={s.get('total_food_prod',0):.0f} "
        f"SustPop={int(s.get('total_sust_pop',0))} Gold8h={s.get('total_gold_8h',0):.0f} | "
        f"Walls T1={int(s.get('t1_wall_segs',0))}({int(s.get('t1_wall_tiles',0))}t,seal={int(s.get('t1_sealed_1x',0))}) "
        f"T2=+{int(s.get('t2_wall_segs',0))}({int(s.get('t2_wall_tiles',0))}t)"
    )
    legend = "Legend: Cyan5x5=CC | Pink=Market | Aqua=Bank | Green=WareHouse | Gold2x2=2xN Houses | Lime/Orange=Farms | Violet=Ind | White=T1 Wall | Red=T2 Wall"
    draw.text((pad, 5), hdr1 + "   |   " + hdr2, fill=(240, 240, 245))
    draw.text((pad, 25), legend, fill=(175, 185, 195))

    im_full = Image.fromarray(full_rgb).resize((full_w, panel_h), resample=Image.NEAREST)
    im_zoom = Image.fromarray(zoom_rgb).resize((zoom_w, panel_h), resample=Image.NEAREST)
    canvas.paste(im_full, (pad, header))
    canvas.paste(im_zoom, (pad * 2 + full_w, header))

    # Crisp 1-px white zoom viewport indicator on the left full-map panel
    fx_scale = full_w / max(1, W)
    fy_scale = panel_h / max(1, H)
    rx0_p = pad + int(round((zx0 - x0) * fx_scale))
    ry0_p = header + int(round((zy0 - y0) * fy_scale))
    rx1_p = pad + int(round((zx0 + zw - x0) * fx_scale))
    ry1_p = header + int(round((zy0 + zw - y0) * fy_scale))
    draw.rectangle((rx0_p, ry0_p, rx1_p, ry1_p), outline=(255, 255, 255), width=2)

    # Subtle 1-px brick grid outlines around each 2x2 StoneHouse on the zoom panel for strip legibility
    z_ox = pad * 2 + full_w
    zs = zoom_w / max(1, zw)
    if zs >= 6.0:
        for ch in bp.city_hubs:
            for hx, hy in ch.house_anchors:
                if zx0 - 2 <= hx < zx0 + zw and zy0 - 2 <= hy < zy0 + zw:
                    px0 = z_ox + int(round((hx - zx0) * zs))
                    py0 = header + int(round((hy - zy0) * zs))
                    px1 = z_ox + int(round((hx + 2 - zx0) * zs)) - 1
                    py1 = header + int(round((hy + 2 - zy0) * zs)) - 1
                    if px0 >= z_ox and py0 >= header and px1 < z_ox + zoom_w and py1 < header + panel_h:
                        draw.rectangle((px0, py0, px1, py1), outline=(145, 118, 42), width=1)

    def _tag(px: int, py: int, txt: str, col: Tuple[int, int, int]) -> None:
        draw.text((px + 1, py + 1), txt, fill=(0, 0, 0))
        draw.text((px, py), txt, fill=col)

    # Stamp tier labels cleanly: compact `C1/C2/C3` & `A1/A2` on full map (no M/B overlap), separate `M/B` on zoom
    full_labels: List[Tuple[float, float, str, Tuple[int, int, int]]] = [(bp.cc_xy[0], bp.cc_xy[1], "CC", (255, 255, 255))]
    zoom_labels: List[Tuple[float, float, str, Tuple[int, int, int]]] = [(bp.cc_xy[0], bp.cc_xy[1], "CC", (255, 255, 255))]
    for ai, (ax_l, ay_l) in enumerate(bp.ally_ccs, start=1):
        full_labels.append((ax_l, ay_l, f"A{ai}", (245, 212, 148)))
        zoom_labels.append((ax_l, ay_l, f"A{ai}", (245, 212, 148)))
    for ch in bp.city_hubs:
        cmx = 0.5 * (ch.market_xy[0] + ch.bank_xy[0])
        cmy = 0.5 * (ch.market_xy[1] + ch.bank_xy[1])
        full_labels.append((cmx, cmy, f"C{ch.tier}", (255, 240, 180)))
        zoom_labels.append((ch.market_xy[0], ch.market_xy[1], f"M{ch.tier}", (255, 210, 238)))
        zoom_labels.append((ch.bank_xy[0], ch.bank_xy[1], f"B{ch.tier}", (205, 252, 255)))
    for wh in bp.warehouse_hubs:
        full_labels.append((wh.xy[0], wh.xy[1], f"W{wh.tier}", (185, 255, 205)))
        zoom_labels.append((wh.xy[0], wh.xy[1], f"W{wh.tier}", (185, 255, 205)))

    for wx_l, wy_l, txt, col in full_labels:
        fp_x = pad + int(round((wx_l - x0) * fx_scale)) - 6
        fp_y = header + int(round((wy_l - y0) * fy_scale)) - 5
        if pad <= fp_x < pad + full_w - 18 and header <= fp_y < header + panel_h - 10:
            _tag(fp_x, fp_y, txt, col)
    for wx_l, wy_l, txt, col in zoom_labels:
        if zx0 <= wx_l < zx0 + zw and zy0 <= wy_l < zy0 + zw:
            zp_x = z_ox + int(round((wx_l - zx0) * zs)) - 4
            zp_y = header + int(round((wy_l - zy0) * zs)) - 4
            _tag(zp_x, zp_y, txt, col)

    _tag(z_ox + 8, header + 6, f"T1 {zw}x{zw} Core Zoom", (255, 255, 255))
    out_p = Path(out_path)
    out_p.parent.mkdir(parents=True, exist_ok=True)
    canvas.save(out_p)


_IND_ROLE_LIST: Tuple[str, ...] = (
    "WoodWorkshop",
    "StoneWorkshop",
    "Foundry",
    "Barracks",
    "PowerPlant",
    "AdvUnitCenter",
)
_IND_ROLE_TO_ID: Dict[str, int] = {r: i for i, r in enumerate(_IND_ROLE_LIST)}

_SUMMARY_KEYS: Tuple[str, ...] = (
    "n_cities",
    "n_warehouses",
    "n_farms",
    "t1_houses",
    "t1_grass_pct",
    "total_dual_houses",
    "total_single_houses",
    "total_gold_8h",
    "total_food_prod",
    "total_sust_pop",
    "t1_wall_segs",
    "t1_wall_tiles",
    "t1_sealed_1x",
    "t1_sealed_loc",
    "t2_wall_segs",
    "t2_wall_tiles",
    "t2_sealed_loc",
    "grass_ratio_pct",
    "solve_ms",
)


def pack_blueprints_to_npz(
    records: List[Tuple[int, int, bool, MasterBlueprint]],
    out_path: str | Path,
) -> Dict[str, Tuple[int, ...]]:
    """Packs `(map_idx, cc_index, is_test, MasterBlueprint)` records into a compact compressed `.npz`."""
    n = len(records)
    map_idx = np.zeros(n, dtype=np.int32)
    cc_index = np.zeros(n, dtype=np.int16)
    slot = np.zeros(n, dtype=np.int16)
    is_test = np.zeros(n, dtype=np.uint8)
    grid_n = np.zeros(n, dtype=np.int16)
    survival_ncells = np.zeros(n, dtype=np.int16)
    theme_id = np.zeros(n, dtype=np.uint8)
    cc_xy = np.full((n, 2), -1, dtype=np.int16)
    ally_ccs = np.full((n, MAX_ALLIES, 2), -1, dtype=np.int16)

    # CityHub: [tier, mx, my, bx, by, est_h, est_hs, grass_used, axis_id(0=h,1=v)] + float [est_g, est_f, geo_dist]
    city_i = np.full((n, MAX_CITIES, 9), -1, dtype=np.int16)
    city_f = np.zeros((n, MAX_CITIES, 3), dtype=np.float32)
    # CSR offsets for house_anchors per (record, city_slot): shape [n, MAX_CITIES, 2] -> (start, count)
    house_span = np.zeros((n, MAX_CITIES, 2), dtype=np.int32)
    all_houses: List[Tuple[int, int]] = []

    # WarehouseHub: [tier, x, y, est_farms, est_oil] + float [food, wood, stone, iron, geo_dist]
    wh_i = np.full((n, MAX_WAREHOUSES, 5), -1, dtype=np.int16)
    wh_f = np.zeros((n, MAX_WAREHOUSES, 5), dtype=np.float32)

    # Farm spots: [fx, fy, raw_food]
    farms = np.full((n, MAX_FARMS, 3), -1, dtype=np.int16)
    # Industrial spots: [ix, iy, role_id]
    ind = np.full((n, MAX_INDUSTRIAL, 3), -1, dtype=np.int16)
    # Wall segments: [tier, x1, y1, x2, y2, span] + float dist_cc
    wall_i = np.full((n, MAX_WALL_SEGS, 6), -1, dtype=np.int16)
    wall_d = np.zeros((n, MAX_WALL_SEGS), dtype=np.float32)
    # Summary matrix
    summary_vals = np.zeros((n, len(_SUMMARY_KEYS)), dtype=np.float32)

    for i, (mi, ci, te, bp) in enumerate(records):
        map_idx[i] = int(mi)
        cc_index[i] = int(ci)
        slot[i] = int(bp.slot)
        is_test[i] = 1 if te else 0
        grid_n[i] = int(bp.grid_n)
        survival_ncells[i] = int(bp.survival_ncells)
        theme_id[i] = int(bp.theme_id)
        cc_xy[i] = (bp.cc_xy[0], bp.cc_xy[1])
        for j, (ax, ay) in enumerate(bp.ally_ccs[:MAX_ALLIES]):
            ally_ccs[i, j] = (ax, ay)
        for j, ch in enumerate(bp.city_hubs[:MAX_CITIES]):
            city_i[i, j] = (
                ch.tier, ch.market_xy[0], ch.market_xy[1], ch.bank_xy[0], ch.bank_xy[1],
                ch.est_houses, ch.est_single_houses, ch.grass_used, 0 if ch.strip_axis == "h" else 1,
            )
            city_f[i, j] = (ch.est_gold_8h, ch.est_food_need, ch.geo_dist)
            st = len(all_houses)
            all_houses.extend(ch.house_anchors)
            house_span[i, j] = (st, len(ch.house_anchors))
        for j, wh in enumerate(bp.warehouse_hubs[:MAX_WAREHOUSES]):
            wh_i[i, j] = (wh.tier, wh.xy[0], wh.xy[1], wh.est_farms, wh.est_oil_count)
            wh_f[i, j] = (wh.est_farm_food, wh.est_wood_yield, wh.est_stone_yield, wh.est_iron_yield, wh.geo_dist)
        for j, (fx, fy, fyld) in enumerate(bp.farm_spots[:MAX_FARMS]):
            farms[i, j] = (fx, fy, fyld)
        for j, (ix, iy, role) in enumerate(bp.industrial_spots[:MAX_INDUSTRIAL]):
            ind[i, j] = (ix, iy, _IND_ROLE_TO_ID.get(role, 0))
        for j, ws in enumerate(bp.wall_segments[:MAX_WALL_SEGS]):
            wall_i[i, j] = (ws.tier, ws.x1, ws.y1, ws.x2, ws.y2, ws.span)
            wall_d[i, j] = ws.dist_cc
        for k, sk in enumerate(_SUMMARY_KEYS):
            summary_vals[i, k] = float(bp.summary.get(sk, 0.0))

    house_xy = np.asarray(all_houses, dtype=np.int16).reshape(-1, 2) if all_houses else np.zeros((0, 2), dtype=np.int16)
    arrays = {
        "map_idx": map_idx,
        "cc_index": cc_index,
        "slot": slot,
        "is_test": is_test,
        "grid_n": grid_n,
        "survival_ncells": survival_ncells,
        "theme_id": theme_id,
        "cc_xy": cc_xy,
        "ally_ccs": ally_ccs,
        "city_i": city_i,
        "city_f": city_f,
        "house_span": house_span,
        "house_xy": house_xy,
        "wh_i": wh_i,
        "wh_f": wh_f,
        "farms": farms,
        "ind": ind,
        "wall_i": wall_i,
        "wall_d": wall_d,
        "summary_vals": summary_vals,
        "summary_keys": np.asarray(_SUMMARY_KEYS),
    }
    out_p = Path(out_path)
    out_p.parent.mkdir(parents=True, exist_ok=True)
    np.savez_compressed(out_p, **arrays)
    return {k: tuple(v.shape) for k, v in arrays.items()}


def load_blueprint_at(npz_data: Dict[str, np.ndarray], row: int) -> MasterBlueprint:
    """Reconstructs a `MasterBlueprint` from row `row` of a loaded `oracle_blueprints.npz` archive."""
    i = int(row)
    allies = [(int(a[0]), int(a[1])) for a in npz_data["ally_ccs"][i] if int(a[0]) >= 0]
    house_xy = npz_data["house_xy"]
    cities: List[CityHub] = []
    for j in range(npz_data["city_i"].shape[1]):
        ci = npz_data["city_i"][i, j]
        if int(ci[0]) < 0:
            break
        cf = npz_data["city_f"][i, j]
        st, cnt = int(npz_data["house_span"][i, j, 0]), int(npz_data["house_span"][i, j, 1])
        h_pts = [(int(house_xy[t, 0]), int(house_xy[t, 1])) for t in range(st, st + cnt)]
        cities.append(
            CityHub(
                tier=int(ci[0]),
                market_xy=(int(ci[1]), int(ci[2])),
                bank_xy=(int(ci[3]), int(ci[4])),
                est_houses=int(ci[5]),
                est_single_houses=int(ci[6]),
                est_gold_8h=round(float(cf[0]), 1),
                est_food_need=round(float(cf[1]), 1),
                grass_used=int(ci[7]),
                geo_dist=round(float(cf[2]), 1),
                strip_axis="h" if int(ci[8]) == 0 else "v",
                house_anchors=h_pts,
            )
        )
    whs: List[WarehouseHub] = []
    for j in range(npz_data["wh_i"].shape[1]):
        wi = npz_data["wh_i"][i, j]
        if int(wi[0]) < 0:
            break
        wf = npz_data["wh_f"][i, j]
        whs.append(
            WarehouseHub(
                tier=int(wi[0]),
                xy=(int(wi[1]), int(wi[2])),
                est_farms=int(wi[3]),
                est_farm_food=round(float(wf[0]), 1),
                est_wood_yield=round(float(wf[1]), 1),
                est_stone_yield=round(float(wf[2]), 1),
                est_iron_yield=round(float(wf[3]), 1),
                est_oil_count=int(wi[4]),
                geo_dist=round(float(wf[4]), 1),
            )
        )
    farms = [(int(f[0]), int(f[1]), int(f[2])) for f in npz_data["farms"][i] if int(f[0]) >= 0]
    inds = [(int(d[0]), int(d[1]), _IND_ROLE_LIST[int(d[2])]) for d in npz_data["ind"][i] if int(d[0]) >= 0]
    walls: List[WallSegment] = []
    for j in range(npz_data["wall_i"].shape[1]):
        wi = npz_data["wall_i"][i, j]
        if int(wi[0]) < 0:
            break
        walls.append(WallSegment(tier=int(wi[0]), x1=int(wi[1]), y1=int(wi[2]), x2=int(wi[3]), y2=int(wi[4]), span=int(wi[5]), dist_cc=round(float(npz_data["wall_d"][i, j]), 1)))
    s_keys = [str(k) for k in npz_data["summary_keys"]]
    summary = {k: float(npz_data["summary_vals"][i, idx]) for idx, k in enumerate(s_keys)}
    return MasterBlueprint(
        grid_n=int(npz_data["grid_n"][i]),
        survival_ncells=int(npz_data["survival_ncells"][i]),
        theme_id=int(npz_data["theme_id"][i]),
        cc_xy=(int(npz_data["cc_xy"][i, 0]), int(npz_data["cc_xy"][i, 1])),
        slot=int(npz_data["slot"][i]),
        ally_ccs=allies,
        source="oracle_static",
        city_hubs=cities,
        warehouse_hubs=whs,
        farm_spots=farms,
        industrial_spots=inds,
        wall_segments=walls,
        summary=summary,
    )


def build_blueprint_lookup(npz_data: Dict[str, np.ndarray]) -> Dict[Tuple[int, int], int]:
    """Builds an O(1) `(map_idx, cc_index) -> row` index dictionary."""
    return {
        (int(mi), int(ci)): idx
        for idx, (mi, ci) in enumerate(zip(npz_data["map_idx"], npz_data["cc_index"]))
    }


def load_blueprint_for_map(
    npz_data: Dict[str, np.ndarray],
    map_idx: int,
    cc_index: int = 0,
    lookup: Optional[Dict[Tuple[int, int], int]] = None,
) -> Optional[MasterBlueprint]:
    """Loads the `MasterBlueprint` for `(map_idx, cc_index)` or returns `None` if absent."""
    if lookup is not None:
        row = lookup.get((int(map_idx), int(cc_index)))
        return load_blueprint_at(npz_data, row) if row is not None else None
    matches = np.nonzero((npz_data["map_idx"] == int(map_idx)) & (npz_data["cc_index"] == int(cc_index)))[0]
    return load_blueprint_at(npz_data, int(matches[0])) if len(matches) > 0 else None


def summarize_blueprint_for_regions(
    bp: Optional[MasterBlueprint],
    reg_cent: np.ndarray,
    reg_valid: np.ndarray,
) -> Tuple[np.ndarray, np.ndarray]:
    """Aggregates a `MasterBlueprint` into compact macro summaries aligned with `reg_cent [R, 2]`.

    Returns:
      - `bp_glob [5]` (`float32`): `[t1_houses, total_dual_houses, total_farms, t1_wall_tiles, total_cores]`
      - `bp_reg [R, 4]` (`float32`): `[reg_houses, reg_cores, reg_farms, reg_wall_tiles]` (nearest valid region)
    """
    n_reg = int(reg_cent.shape[0])
    bp_glob = np.zeros(5, dtype=np.float32)
    bp_reg = np.zeros((n_reg, 4), dtype=np.float32)
    if bp is None:
        return bp_glob, bp_reg
    v_idx = np.nonzero(np.asarray(reg_valid, dtype=bool))[0]
    v_xy = np.asarray(reg_cent, dtype=np.float32)[v_idx] if v_idx.size > 0 else None

    def _nearest(pts_xy: List[Tuple[float, float]]) -> np.ndarray:
        if not pts_xy or v_xy is None:
            return np.empty(0, dtype=np.int64)
        arr = np.asarray(pts_xy, dtype=np.float32)
        d2 = ((arr[:, None, :] - v_xy[None, :, :]) ** 2).sum(axis=-1)
        return v_idx[np.argmin(d2, axis=1)]

    t1_h = float(bp.city_hubs[0].est_houses) if (bp.city_hubs and bp.city_hubs[0].tier == 1) else 0.0
    tot_dual = float(sum(c.est_houses for c in bp.city_hubs))
    tot_farms = float(len(bp.farm_spots))
    t1_wt = float(sum(max(1, int(w.span)) for w in bp.wall_segments if int(w.tier) == 1))
    tot_cores = float(2 * len(bp.city_hubs) + len(bp.warehouse_hubs))
    bp_glob[:] = (t1_h, tot_dual, tot_farms, t1_wt, tot_cores)

    h_pts: List[Tuple[float, float]] = []
    c_pts: List[Tuple[float, float]] = []
    for ch in bp.city_hubs:
        c_pts.append((float(ch.market_xy[0]), float(ch.market_xy[1])))
        c_pts.append((float(ch.bank_xy[0]), float(ch.bank_xy[1])))
        for hx, hy in ch.house_anchors:
            h_pts.append((float(hx) + 0.5, float(hy) + 0.5))
    for wh in bp.warehouse_hubs:
        c_pts.append((float(wh.xy[0]), float(wh.xy[1])))
    f_pts = [(float(fx) + 0.5, float(fy) + 0.5) for fx, fy, _ in bp.farm_spots]
    w_pts = [(0.5 * (w.x1 + w.x2), 0.5 * (w.y1 + w.y2)) for w in bp.wall_segments]
    w_wts = [float(max(1, int(w.span))) for w in bp.wall_segments]

    for ri in _nearest(h_pts):
        bp_reg[ri, 0] += 1.0
    for ri in _nearest(c_pts):
        bp_reg[ri, 1] += 1.0
    for ri in _nearest(f_pts):
        bp_reg[ri, 2] += 1.0
    for ri, wt in zip(_nearest(w_pts), w_wts):
        bp_reg[ri, 3] += wt
    return bp_glob, bp_reg


def load_corpus_blueprint_summaries(
    bp_npz_path: str | Path,
    cc_coords: np.ndarray,
    cc_regions: np.ndarray,
    reg_cent: np.ndarray,
    reg_valid: np.ndarray,
) -> Tuple[np.ndarray, np.ndarray, int]:
    """Matches an `oracle_blueprints.npz` archive to a graph corpus `[M, 3]` CC layout by exact sorted `cc_xy`.

    Returns `(bp_glob [M, 3, 5], bp_reg [M, 3, R, 4], matched_slots)`.
    """
    m_cnt = int(cc_coords.shape[0])
    n_reg = int(reg_cent.shape[1])
    out_g = np.zeros((m_cnt, 3, 5), dtype=np.float32)
    out_r = np.zeros((m_cnt, 3, n_reg, 4), dtype=np.float32)
    p = Path(bp_npz_path)
    if not p.exists():
        return out_g, out_r, 0
    with np.load(p) as raw_bp:
        bp_data = {k: raw_bp[k] for k in raw_bp.files}
    by_map: Dict[int, List[Tuple[int, int, int]]] = {}
    for row in range(int(bp_data["map_idx"].shape[0])):
        mk = int(bp_data["map_idx"][row])
        by_map.setdefault(mk, []).append((int(bp_data["cc_xy"][row, 0]), int(bp_data["cc_xy"][row, 1]), row))
    sig_to_rows: Dict[Tuple[Tuple[int, int], ...], Dict[Tuple[int, int], int]] = {}
    for lst in by_map.values():
        sig = tuple(sorted((x, y) for x, y, _ in lst))
        sig_to_rows[sig] = {(x, y): row for x, y, row in lst}
    matched = 0
    for m in range(m_cnt):
        slots = [
            (s, (int(round(float(cc_coords[m, s, 0]))), int(round(float(cc_coords[m, s, 1])))))
            for s in range(3)
            if int(cc_regions[m, s]) >= 0
        ]
        if not slots:
            continue
        sig = tuple(sorted(xy for _, xy in slots))
        rmap = sig_to_rows.get(sig)
        if rmap is None:
            continue
        for s, xy in slots:
            row = rmap.get(xy)
            if row is None:
                continue
            bp = load_blueprint_at(bp_data, row)
            bg, br = summarize_blueprint_for_regions(bp, reg_cent[m], reg_valid[m])
            out_g[m, s] = bg
            out_r[m, s] = br
            matched += 1
    return out_g, out_r, matched
