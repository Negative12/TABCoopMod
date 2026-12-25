"""Offline 64x64 Terrain Flow-Field & 2D Positioned Zombie Particle Preprocessor (v14).

Pairs each `*_graphs.npz` corpus 1:1 with its raw `.tabmap.bin` snapshots to precompute:
- `flow_field [N, 3, 2, 64, 64]` (int8): exact 8-connected obstacle-avoiding unit vector
  field pointing toward each player's Command Center (zero runtime A* cost);
- `geodesic_dist [N, 3, 64, 64]` (float16): obstacle-aware distance to CC in world cells;
- `walkable_coarse [N, 64, 64]` (uint8): downsampled walkable terrain mask;
- `init_xy / init_counts / init_boss_kind / init_reg / init_state` (`K_WILD = 160` slots
  per map per CC slot):
    - Slots `0..31`  (32): exact count=1 individual near-perimeter roaming zombies across 32
                           angular sectors around CC;
    - Slots `32..55` (24): near-perimeter roaming mini-packs (`d_cc <= 58` cells);
    - Slots `56..71` (16): exact individual Bosses (Mutants & Giants) at real `(x, y)`;
    - Slots `72..159` (88): mid/outer wild spatial sub-clusters conserving all remaining map zombies;
- `doom_xy / doom_reg` (up to 8 Doom Village nest coordinates per map).
"""

from __future__ import annotations

import heapq
import math
from pathlib import Path
import time
from typing import Dict, List, Optional, Tuple
import numpy as np

from .map_schema import (
    BOSS_KIND_GIANT,
    BOSS_KIND_MUTANT,
    NUM_ZOMBIE_TIERS,
    OBJ_IRON,
    OBJ_STONE,
    OBJ_TREE,
    TERRAIN_GRASS,
    TabMapSnapshot,
    read_tabmap_bin,
)
from .topology_preprocess import MAX_PLAYERS, MAX_REGIONS

FLOW_RES = 64
MAP_GRID_RES = 32
MAP_STATIC_CHANNELS = 6
K_INDIV_ROAM = 32
K_PACK_ROAM = 24
K_NEAR = K_INDIV_ROAM + K_PACK_ROAM  # 56
K_BOSS = 16
K_OUTER = 88
K_WILD = K_NEAR + K_BOSS + K_OUTER   # 160
K_DOOM = 8

PSTATE_DEAD = 0
PSTATE_SLEEP_WILD = 1
PSTATE_ROAM_NEAR = 2
PSTATE_ALERT_MARCH = 3
PSTATE_WAVE_MARCH = 4


def downsample_walkable(walkable: np.ndarray, res: int = FLOW_RES) -> np.ndarray:
    """Downsamples `[H, W]` bool walkable grid into `[res, res]` uint8 mask."""
    h, w = walkable.shape
    bh = max(1, h // res)
    bw = max(1, w // res)
    cropped = walkable[: bh * res, : bw * res].reshape(res, bh, res, bw)
    frac = cropped.mean(axis=(1, 3))
    return (frac >= 0.20).astype(np.uint8)


def compute_flow_field_64(
    walkable_coarse: np.ndarray,
    cc_x: float,
    cc_y: float,
    grid_n: int,
    res: int = FLOW_RES,
) -> Tuple[np.ndarray, np.ndarray]:
    """Computes an exact 8-connected obstacle-avoiding Dijkstra flow field toward `(cc_x, cc_y)`.

    Returns:
        flow_i8: `[2, res, res]` int8 quantized unit vector `(fx, fy) * 127`.
        geo_dist: `[res, res]` float16 geodesic distance in world cells.
    """
    scale = float(grid_n) / float(res)
    gx0 = int(np.clip(cc_x / scale, 0, res - 1))
    gy0 = int(np.clip(cc_y / scale, 0, res - 1))

    walk = walkable_coarse.astype(bool).copy()
    walk[gy0, gx0] = True
    # Ensure immediate 3x3 around CC is walkable so flow cleanly converges
    for dy in (-1, 0, 1):
        for dx in (-1, 0, 1):
            ny, nx = gy0 + dy, gx0 + dx
            if 0 <= ny < res and 0 <= nx < res:
                walk[ny, nx] = True

    inf = 1e9
    dist = np.full((res, res), inf, dtype=np.float32)
    dist[gy0, gx0] = 0.0
    pq: List[Tuple[float, int, int]] = [(0.0, gy0, gx0)]
    nbrs = (
        (-1, 0, 1.0),
        (1, 0, 1.0),
        (0, -1, 1.0),
        (0, 1, 1.0),
        (-1, -1, 1.4142135),
        (-1, 1, 1.4142135),
        (1, -1, 1.4142135),
        (1, 1, 1.4142135),
    )

    while pq:
        d, y, x = heapq.heappop(pq)
        if d > dist[y, x] + 1e-5:
            continue
        for dy, dx, step_c in nbrs:
            ny, nx = y + dy, x + dx
            if 0 <= ny < res and 0 <= nx < res:
                # Never cut diagonally across a blocked orthogonal corner when moving from a walkable cell!
                if walk[y, x] and dx != 0 and dy != 0 and ((not walk[y, nx]) or (not walk[ny, x])):
                    continue
                # Entering/traversing blocked terrain incurs a massive barrier penalty (`200.0 > map perimeter`)
                # so walkable cells ALWAYS route cleanly around mountains/water through real gaps, while
                # blocked cells still have a smooth downhill gradient sliding out to the nearest walkable corridor.
                pen = 1.0 if walk[ny, nx] else 200.0
                nd = d + step_c * pen
                if nd < dist[ny, nx]:
                    dist[ny, nx] = nd
                    heapq.heappush(pq, (nd, ny, nx))

    # Build smooth downhill unit flow vector `(fx, fy)` at each grid cell
    fx = np.zeros((res, res), dtype=np.float32)
    fy = np.zeros((res, res), dtype=np.float32)
    for y in range(res):
        for x in range(res):
            if y == gy0 and x == gx0:
                continue
            cur_walk = bool(walk[y, x])
            best_d = dist[y, x]
            bdx, bdy = 0.0, 0.0
            sx, sy = 0.0, 0.0
            for dy, dx, step_c in nbrs:
                ny, nx = y + dy, x + dx
                if 0 <= ny < res and 0 <= nx < res:
                    # Walkable cells strictly avoid pointing into obstacles or cutting mountain corners!
                    if cur_walk and (not walk[ny, nx]):
                        continue
                    if cur_walk and dx != 0 and dy != 0 and ((not walk[y, nx]) or (not walk[ny, x])):
                        continue
                    dn = dist[ny, nx]
                    if dn < best_d:
                        best_d = dn
                        bdx, bdy = float(dx), float(dy)
                    drop = dist[y, x] - dn
                    if drop > 0.0:
                        w = drop / step_c
                        sx += float(dx) * w
                        sy += float(dy) * w
            # Blend 65% steepest-neighbor + 35% weighted multi-neighbor descent for smooth diagonal travel
            n_b = math.hypot(bdx, bdy)
            if n_b > 1e-6:
                bdx /= n_b
                bdy /= n_b
            n_s = math.hypot(sx, sy)
            if n_s > 1e-6:
                sx /= n_s
                sy /= n_s
            vx = 0.65 * bdx + 0.35 * sx
            vy = 0.65 * bdy + 0.35 * sy
            vn = math.hypot(vx, vy)
            if vn < 1e-6:
                vx = cc_x - (x + 0.5) * scale
                vy = cc_y - (y + 0.5) * scale
                vn = max(1e-6, math.hypot(vx, vy))
            fx[y, x] = vx / vn
            fy[y, x] = vy / vn

    flow_i8 = np.zeros((2, res, res), dtype=np.int8)
    flow_i8[0] = np.clip(np.rint(fx * 127.0), -127, 127).astype(np.int8)
    flow_i8[1] = np.clip(np.rint(fy * 127.0), -127, 127).astype(np.int8)
    geo_world = np.clip(dist * scale, 0.0, 4096.0).astype(np.float16)
    return flow_i8, geo_world


def _nearest_wild_region(
    pts_xy: np.ndarray,
    reg_cent: np.ndarray,
    reg_valid: np.ndarray,
    home_reg: int,
) -> np.ndarray:
    """Assigns each 2D point `[M, 2]` to its nearest valid non-home region index."""
    if len(pts_xy) == 0:
        return np.zeros((0,), dtype=np.int32)
    mask = reg_valid.copy()
    if 0 <= home_reg < MAX_REGIONS and mask.sum() > 1:
        mask[home_reg] = False
    valid_ids = np.nonzero(mask)[0]
    if len(valid_ids) == 0:
        return np.zeros((len(pts_xy),), dtype=np.int32)
    cents = reg_cent[valid_ids]  # [V, 2]
    d2 = ((pts_xy[:, None, :] - cents[None, :, :]) ** 2).sum(axis=-1)
    best = d2.argmin(axis=1)
    return valid_ids[best].astype(np.int32)


def extract_initial_particles_for_slot(
    snap: TabMapSnapshot,
    reg_cent: np.ndarray,
    reg_valid: np.ndarray,
    home_reg: int,
    cc_xy: np.ndarray,
) -> Tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """Packs exact `.tabmap.bin` zombies & bosses into `K_WILD = 160` positioned slots.

    Returns:
        p_xy:       `[K_WILD, 2]` float16
        p_counts:   `[K_WILD, 6]` float32
        p_boss:     `[K_WILD]` uint8 (0=normal, 1=Mutant, 2=Giant)
        p_reg:      `[K_WILD]` int8
        p_state:    `[K_WILD]` uint8 (0=DEAD, 1=SLEEP_WILD, 2=ROAM_NEAR)
    """
    p_xy = np.zeros((K_WILD, 2), dtype=np.float32)
    p_counts = np.zeros((K_WILD, NUM_ZOMBIE_TIERS), dtype=np.float32)
    p_boss = np.zeros((K_WILD,), dtype=np.uint8)
    p_reg = np.full((K_WILD,), -1, dtype=np.int8)
    p_state = np.zeros((K_WILD,), dtype=np.uint8)

    z = snap.zombies
    if len(z) > 0:
        z_xy = z[:, :2].astype(np.float32)
        z_tier = np.clip(z[:, 2].astype(np.int32), 0, NUM_ZOMBIE_TIERS - 1)
        d_cc = np.linalg.norm(z_xy - cc_xy[None, :], axis=1)
        # Filter out any rare noise zombie inside the 20-cell CC safe ring
        keep = d_cc >= 20.0
        z_xy = z_xy[keep]
        z_tier = z_tier[keep]
        d_cc = d_cc[keep]
    else:
        z_xy = np.zeros((0, 2), dtype=np.float32)
        z_tier = np.zeros((0,), dtype=np.int32)
        d_cc = np.zeros((0,), dtype=np.float32)

    if len(z_xy) > 0:
        z_reg = _nearest_wild_region(z_xy, reg_cent, reg_valid, home_reg)
        ang = np.arctan2(z_xy[:, 1] - cc_xy[1], z_xy[:, 0] - cc_xy[0])  # [-pi, pi]
        used = np.zeros(len(z_xy), dtype=bool)

        # 1. Slots `0..31`: 32 exact count=1 individual near-perimeter roaming zombies (1 per angular sector!)
        sec32 = np.floor(((ang + math.pi) / (2.0 * math.pi)) * K_INDIV_ROAM).astype(np.int32)
        sec32 = np.clip(sec32, 0, K_INDIV_ROAM - 1)
        near_cand = np.nonzero(d_cc <= 66.0)[0]
        if len(near_cand) == 0:
            near_cand = np.argsort(d_cc)[: min(256, len(d_cc))]
        for s_idx in range(K_INDIV_ROAM):
            in_sec = near_cand[sec32[near_cand] == s_idx]
            if len(in_sec) == 0:
                continue
            pick = in_sec[np.argmin(d_cc[in_sec])]
            used[pick] = True
            p_xy[s_idx] = z_xy[pick]
            p_counts[s_idx, z_tier[pick]] = 1.0
            p_reg[s_idx] = int(z_reg[pick])
            p_state[s_idx] = PSTATE_ROAM_NEAR

        # 2. Slots `32..55`: 24 near-perimeter roaming packs (`d_cc <= 58` cells, grouped by 24 angular sectors)
        rem_near = np.nonzero((~used) & (d_cc <= 58.0))[0]
        if len(rem_near) > 0:
            sec24 = np.floor(((ang[rem_near] + math.pi) / (2.0 * math.pi)) * K_PACK_ROAM).astype(np.int32)
            sec24 = np.clip(sec24, 0, K_PACK_ROAM - 1)
            for p_i in range(K_PACK_ROAM):
                idx_s = rem_near[sec24 == p_i]
                if len(idx_s) == 0:
                    continue
                slot = K_INDIV_ROAM + p_i
                used[idx_s] = True
                p_xy[slot] = z_xy[idx_s].mean(axis=0)
                np.add.at(p_counts[slot], z_tier[idx_s], 1.0)
                # Mode region in this near pack
                vals, cnts = np.unique(z_reg[idx_s], return_counts=True)
                p_reg[slot] = int(vals[np.argmax(cnts)])
                p_state[slot] = PSTATE_ROAM_NEAR

        # 3. Slots `72..159`: 88 mid/outer wild spatial sub-clusters conserving all remaining map zombies
        rem_out = np.nonzero(~used)[0]
        if len(rem_out) > 0:
            # Group by (region, 2x2 spatial quadrant around region centroid)
            r_out = z_reg[rem_out]
            xy_out = z_xy[rem_out]
            rc = reg_cent[r_out]
            q_id = ((xy_out[:, 0] >= rc[:, 0]).astype(np.int32) * 2) + (xy_out[:, 1] >= rc[:, 1]).astype(np.int32)
            keys = r_out * 4 + q_id
            uniq_keys = np.unique(keys)

            clusters: List[Tuple[float, np.ndarray, np.ndarray, int]] = []
            for k in uniq_keys:
                m_k = keys == k
                sub = rem_out[m_k]
                c_xy = z_xy[sub].mean(axis=0)
                c_cnt = np.zeros(NUM_ZOMBIE_TIERS, dtype=np.float32)
                np.add.at(c_cnt, z_tier[sub], 1.0)
                c_d = float(np.linalg.norm(c_xy - cc_xy))
                clusters.append((c_d, c_xy, c_cnt, int(k // 4)))

            # If > K_OUTER clusters, merge furthest pairs sharing the same region first, then nearest spatial pairs
            if len(clusters) > K_OUTER:
                by_reg: Dict[int, List[Tuple[float, np.ndarray, np.ndarray, int]]] = {}
                for item in clusters:
                    by_reg.setdefault(item[3], []).append(item)
                # Keep closest clusters fine-grained; collapse distant regions to 1 cluster each until <= K_OUTER
                reg_order = sorted(by_reg.keys(), key=lambda r: min(x[0] for x in by_reg[r]), reverse=True)
                total_c = len(clusters)
                for r_id in reg_order:
                    if total_c <= K_OUTER:
                        break
                    grp = by_reg[r_id]
                    if len(grp) > 1:
                        tot_cnt = sum(g[2] for g in grp)
                        tot_w = float(tot_cnt.sum()) + 1e-6
                        mean_xy = sum(g[1] * float(g[2].sum()) for g in grp) / tot_w
                        by_reg[r_id] = [(float(np.linalg.norm(mean_xy - cc_xy)), mean_xy, tot_cnt, r_id)]
                        total_c -= len(grp) - 1
                clusters = [item for grp in by_reg.values() for item in grp]
                clusters.sort(key=lambda x: x[0])
                if len(clusters) > K_OUTER:
                    # Merge tail into last slot
                    head = clusters[: K_OUTER - 1]
                    tail = clusters[K_OUTER - 1 :]
                    t_cnt = sum(g[2] for g in tail)
                    t_w = float(t_cnt.sum()) + 1e-6
                    t_xy = sum(g[1] * float(g[2].sum()) for g in tail) / t_w
                    clusters = head + [(float(np.linalg.norm(t_xy - cc_xy)), t_xy, t_cnt, tail[0][3])]
            else:
                clusters.sort(key=lambda x: x[0])

            for i_c, (_d, c_xy, c_cnt, c_r) in enumerate(clusters[:K_OUTER]):
                slot = K_NEAR + K_BOSS + i_c
                p_xy[slot] = c_xy
                p_counts[slot] = c_cnt
                p_reg[slot] = int(c_r)
                p_state[slot] = PSTATE_SLEEP_WILD

    # 4. Slots `56..71`: up to 16 exact individual Bosses (Mutant=1, Giant=2) sorted by distance to CC
    if len(snap.bosses) > 0:
        b_xy = snap.bosses[:, :2].astype(np.float32)
        b_kind = snap.bosses[:, 2].astype(np.uint8)
        b_d = np.linalg.norm(b_xy - cc_xy[None, :], axis=1)
        b_reg = _nearest_wild_region(b_xy, reg_cent, reg_valid, home_reg)
        order = np.argsort(b_d)[:K_BOSS]
        for j, bi in enumerate(order):
            knd = int(b_kind[bi])
            if knd not in (BOSS_KIND_MUTANT, BOSS_KIND_GIANT):
                continue
            slot = K_NEAR + j
            p_xy[slot] = b_xy[bi]
            p_boss[slot] = knd
            p_reg[slot] = int(b_reg[bi])
            p_state[slot] = PSTATE_SLEEP_WILD

    return p_xy.astype(np.float16), p_counts, p_boss, p_reg, p_state


def extract_doom_clusters(
    snap: TabMapSnapshot,
    reg_cent: np.ndarray,
    reg_valid: np.ndarray,
) -> Tuple[np.ndarray, np.ndarray]:
    """Extracts up to `K_DOOM = 8` representative Doom Village nest cluster coordinates."""
    d_xy = np.zeros((K_DOOM, 2), dtype=np.float32)
    d_reg = np.full((K_DOOM,), -1, dtype=np.int8)
    if len(snap.doom_buildings) == 0:
        return d_xy.astype(np.float16), d_reg
    pts = snap.doom_buildings[:, :2].astype(np.float32)
    regs = _nearest_wild_region(pts, reg_cent, reg_valid, home_reg=-1)
    uniq_r = np.unique(regs)
    # Sort by number of doom buildings descending
    uniq_r = sorted(uniq_r, key=lambda r: int((regs == r).sum()), reverse=True)[:K_DOOM]
    for i, r_id in enumerate(uniq_r):
        m = regs == r_id
        d_xy[i] = pts[m].mean(axis=0)
        d_reg[i] = int(r_id)
    return d_xy.astype(np.float16), d_reg


def _match_snapshots_to_graphs(
    graphs: np.lib.npyio.NpzFile,
    maps_dir: Path,
) -> List[TabMapSnapshot]:
    """100% exact 1:1 pairing between entries in `*_graphs.npz` and `.tabmap.bin` snapshots."""
    files = sorted(maps_dir.glob("*.tabmap.bin"))
    snaps: List[TabMapSnapshot] = [read_tabmap_bin(p) for p in files]

    # Index by strong fingerprint
    by_fp: Dict[Tuple, List[int]] = {}
    for idx, s in enumerate(snaps):
        p_cnt = int(s.player_count)
        ccs = tuple(
            (int(s.command_centers[k, 0]), int(s.command_centers[k, 1]))
            if k < len(s.command_centers)
            else (0, 0)
            for k in range(MAX_PLAYERS)
        )
        n_mut = int((s.bosses[:, 2] == BOSS_KIND_MUTANT).sum()) if len(s.bosses) else 0
        n_gnt = int((s.bosses[:, 2] == BOSS_KIND_GIANT).sum()) if len(s.bosses) else 0
        fp = (
            int(s.theme_id),
            p_cnt,
            int(s.survival_days_to_win),
            ccs,
            int(round(s.factor_pop * 100.0)),
            int(round(s.factor_duration * 100.0)),
            n_mut,
            n_gnt,
        )
        by_fp.setdefault(fp, []).append(idx)

    meta = graphs["meta"]
    cc_coords = graphs["cc_coords"]
    reg_z = graphs["region_zombies"]
    used_snaps = set()
    matched: List[TabMapSnapshot] = []

    for i in range(len(meta)):
        p_cnt = int(round(meta[i, 1]))
        ccs = tuple(
            (int(round(cc_coords[i, k, 0])), int(round(cc_coords[i, k, 1])))
            for k in range(MAX_PLAYERS)
        )
        fp = (
            int(round(meta[i, 0])),
            p_cnt,
            int(round(meta[i, 5])),
            ccs,
            int(round(meta[i, 6])),
            int(round(meta[i, 7])),
            int(round(meta[i, 10])),
            int(round(meta[i, 11])),
        )
        cands = [ci for ci in by_fp.get(fp, []) if ci not in used_snaps]
        if not cands:
            # Relaxed fallback matching theme + cc0 + total zombie count
            z_tot = float(reg_z[i].sum())
            best_ci = -1
            best_err = 1e18
            for ci, s in enumerate(snaps):
                if ci in used_snaps:
                    continue
                if int(s.theme_id) != int(round(meta[i, 0])) or len(s.command_centers) == 0:
                    continue
                d_cc0 = abs(float(s.command_centers[0, 0]) - float(cc_coords[i, 0, 0])) + abs(
                    float(s.command_centers[0, 1]) - float(cc_coords[i, 0, 1])
                )
                if d_cc0 > 2.5:
                    continue
                err = abs(float(len(s.zombies)) - z_tot) + d_cc0 * 100.0
                if err < best_err:
                    best_err = err
                    best_ci = ci
            if best_ci < 0:
                raise RuntimeError(f"Failed to match graph index {i} (fp={fp}) to any .tabmap.bin in {maps_dir}")
            cands = [best_ci]

        # Pick closest total zombie count if >1 tie
        if len(cands) > 1:
            z_tot = float(reg_z[i].sum())
            cands.sort(key=lambda ci: abs(float(len(snaps[ci].zombies)) - z_tot))
        chosen = cands[0]
        used_snaps.add(chosen)
        matched.append(snaps[chosen])

    return matched


def compute_cc_res_needs_tesla(
    snap: TabMapSnapshot,
    cc_x: float,
    cc_y: float,
) -> np.ndarray:
    """Computes exact `[wood_needs_tesla, stone_needs_tesla, iron_needs_tesla]` booleans inside CC's
    exact vanilla `EnergyTransferRadius = 10` around its `5x5` footprint.

    Returns bool `[3]`: True means NO legal `2x2` Sawmill (`>=5` wood) / Stone Quarry (`>=2` stone) /
    Iron Quarry (`>=2` iron) exists within CC's initial energy grid, so at least 1 Tesla Tower is required.
    """
    gn = int(snap.grid_n)
    cx = int(round(cc_x))
    cy = int(round(cc_y))
    r_box = 14
    x0 = max(3, cx - r_box)
    x1 = min(gn - 5, cx + r_box)
    y0 = max(3, cy - r_box)
    y1 = min(gn - 5, cy + r_box)
    if x1 <= x0 or y1 <= y0:
        return np.array([False, True, True], dtype=bool)

    free = snap.walkable_mask.astype(bool)
    # 2x2 top-left buildable grid in the local window [y0..y1, x0..x1]
    ys = np.arange(y0, y1)
    xs = np.arange(x0, x1)
    yy, xx = np.meshgrid(ys, xs, indexing="ij")

    # Outside CC's 5x5 footprint + 1-cell BuildingMargin (i.e. 7x7 exclusion `[cx-3..cx+3, cy-3..cy+3]`)
    excl_cc = (xx + 1 >= cx - 3) & (xx <= cx + 3) & (yy + 1 >= cy - 3) & (yy <= cy + 3)
    # Euclidean distance from 2x2 center `(xx+0.5, yy+0.5)` to nearest cell of CC's 5x5 `[cx-2..cx+2, cy-2..cy+2]` <= 10.0
    dx_cc = np.maximum(0.0, np.maximum((cx - 2) - (xx + 0.5), (xx + 0.5) - (cx + 2)))
    dy_cc = np.maximum(0.0, np.maximum((cy - 2) - (yy + 0.5), (yy + 0.5) - (cy + 2)))
    in_cc_energy = (dx_cc * dx_cc + dy_cc * dy_cc) <= (10.25 * 10.25)

    ok_2x2 = (
        free[yy, xx]
        & free[yy, xx + 1]
        & free[yy + 1, xx]
        & free[yy + 1, xx + 1]
        & (~excl_cc)
        & in_cc_energy
    )
    cand_ys, cand_xs = np.nonzero(ok_2x2)
    if len(cand_ys) == 0:
        return np.array([True, True, True], dtype=bool)

    has_wood = False
    has_stone = False
    has_iron = False
    objs = snap.objects
    for dy_i, dx_i in zip(cand_ys.tolist(), cand_xs.tolist()):
        py = y0 + dy_i
        px = x0 + dx_i
        if not has_wood:
            # Sawmill: ResourceCollectionRadius=3 around 2x2 -> [py-3..py+4, px-3..px+4], >=10 trees -> >=5 wood
            if int((objs[py - 3 : py + 5, px - 3 : px + 5] == OBJ_TREE).sum()) >= 10:
                has_wood = True
        if not has_stone or not has_iron:
            patch = objs[py - 2 : py + 4, px - 2 : px + 4]
            if not has_stone and int((patch == OBJ_STONE).sum()) >= 4:
                has_stone = True
            if not has_iron and int((patch == OBJ_IRON).sum()) >= 4:
                has_iron = True
        if has_wood and has_stone and has_iron:
            break

    return np.array([not has_wood, not has_stone, not has_iron], dtype=bool)


def compute_map_static_32(snap: TabMapSnapshot, res: int = MAP_GRID_RES) -> np.ndarray:
    """Computes `[6, 32, 32]` uint8 (`0..255`) static terrain & resource density grid aligned 1:1 with live `exp32/eng32`.

    Channels (normalized `0..1` when divided by `255.0`):
      0: blocked fraction (`~walkable_mask`: mountains, water, unplayable)
      1: fertile grass fraction (`terrain == TERRAIN_GRASS`)
      2: forest density (`min(1.0, tree_frac * 4.0)`)
      3: stone vein density (`min(1.0, stone_frac * 12.0)`)
      4: iron vein density (`min(1.0, iron_frac * 12.0)`)
      5: oil pool presence (`1.0` if any oil source falls in the bin)
    """
    gn = int(snap.grid_n)
    bh = max(1, gn // res)
    bw = max(1, gn // res)
    h_use, w_use = bh * res, bw * res

    blocked = (~snap.walkable_mask[:h_use, :w_use]).astype(np.float32).reshape(res, bh, res, bw).mean(axis=(1, 3))
    grass = (snap.terrain[:h_use, :w_use] == TERRAIN_GRASS).astype(np.float32).reshape(res, bh, res, bw).mean(axis=(1, 3))
    objs = snap.objects[:h_use, :w_use]
    tree = np.clip((objs == OBJ_TREE).astype(np.float32).reshape(res, bh, res, bw).mean(axis=(1, 3)) * 4.0, 0.0, 1.0)
    stone = np.clip((objs == OBJ_STONE).astype(np.float32).reshape(res, bh, res, bw).mean(axis=(1, 3)) * 12.0, 0.0, 1.0)
    iron = np.clip((objs == OBJ_IRON).astype(np.float32).reshape(res, bh, res, bw).mean(axis=(1, 3)) * 12.0, 0.0, 1.0)
    oil = np.zeros((res, res), dtype=np.float32)
    if len(snap.oil_sources) > 0:
        ox = np.clip((snap.oil_sources[:, 0] * res) // max(1, gn), 0, res - 1)
        oy = np.clip((snap.oil_sources[:, 1] * res) // max(1, gn), 0, res - 1)
        oil[oy, ox] = 1.0

    stacked = np.stack([blocked, grass, tree, stone, iron, oil], axis=0)
    return np.clip(np.rint(stacked * 255.0), 0.0, 255.0).astype(np.uint8)


def compute_reg_id_32(
    grid_n: int,
    reg_cent: np.ndarray,
    reg_valid: np.ndarray,
    res: int = MAP_GRID_RES,
) -> np.ndarray:
    """Assigns each `[res, res]` coarse cell center to its nearest valid region id (`0..MAX_REGIONS-1`)."""
    valid_ids = np.nonzero(reg_valid.astype(bool))[0]
    if len(valid_ids) == 0:
        return np.zeros((res, res), dtype=np.int8)
    cents = reg_cent[valid_ids].astype(np.float32)  # [V, 2]
    coords = (np.arange(res, dtype=np.float32) + 0.5) * (float(grid_n) / float(res))
    gy, gx = np.meshgrid(coords, coords, indexing="ij")
    pts = np.stack([gx.reshape(-1), gy.reshape(-1)], axis=-1)  # [R*R, 2]
    d2 = ((pts[:, None, :] - cents[None, :, :]) ** 2).sum(axis=-1)
    best = valid_ids[d2.argmin(axis=1)]
    return best.reshape(res, res).astype(np.int8)


def backfill_map_grid_32(
    graphs_npz_path: str | Path,
    maps_dir: str | Path,
    spatial_npz_path: Optional[str | Path] = None,
) -> Path:
    """Fast in-place backfill of `map_static_32 [N, 6, 32, 32]` and `reg_id_32 [N, 32, 32]` into `*_spatial.npz`."""
    g_path = Path(graphs_npz_path)
    sp_path = (
        Path(spatial_npz_path)
        if spatial_npz_path is not None
        else g_path.with_name(g_path.name.replace("_graphs.npz", "_spatial.npz"))
    )
    graphs = np.load(g_path)
    snaps = _match_snapshots_to_graphs(graphs, Path(maps_dir))
    reg_valid = graphs["region_valid"]
    reg_cent = graphs["region_centroids"]
    n_maps = len(snaps)

    map_static = np.zeros((n_maps, MAP_STATIC_CHANNELS, MAP_GRID_RES, MAP_GRID_RES), dtype=np.uint8)
    reg_id_32 = np.zeros((n_maps, MAP_GRID_RES, MAP_GRID_RES), dtype=np.int8)
    for m_i, snap in enumerate(snaps):
        map_static[m_i] = compute_map_static_32(snap, res=MAP_GRID_RES)
        reg_id_32[m_i] = compute_reg_id_32(int(snap.grid_n), reg_cent[m_i], reg_valid[m_i], res=MAP_GRID_RES)

    with np.load(sp_path) as existing:
        payload = {k: existing[k] for k in existing.files}
    payload["map_static_32"] = map_static
    payload["reg_id_32"] = reg_id_32
    np.savez_compressed(sp_path, **payload)
    means = map_static.astype(np.float32).mean(axis=(0, 2, 3)) / 255.0
    print(
        f"[SpatialPrep] Backfilled map_static_32 + reg_id_32 into {sp_path.name} (N={n_maps}): "
        f"blk={means[0]:.2f}, grass={means[1]:.2f}, tree={means[2]:.2f}, stn={means[3]:.3f}, irn={means[4]:.3f}, oil={means[5]:.4f}",
        flush=True,
    )
    return sp_path


def backfill_cc_res_needs_tesla(
    graphs_npz_path: str | Path,
    maps_dir: str | Path,
    spatial_npz_path: Optional[str | Path] = None,
) -> Tuple[Path, np.ndarray]:
    """Fast in-place backfill of exact `cc_res_needs_tesla [N, 3, 3]` into an existing `*_spatial.npz`."""
    g_path = Path(graphs_npz_path)
    sp_path = (
        Path(spatial_npz_path)
        if spatial_npz_path is not None
        else g_path.with_name(g_path.name.replace("_graphs.npz", "_spatial.npz"))
    )
    graphs = np.load(g_path)
    snaps = _match_snapshots_to_graphs(graphs, Path(maps_dir))
    cc_regions = graphs["cc_regions"]
    cc_coords = graphs["cc_coords"]
    n_maps = len(snaps)
    cc_needs = np.zeros((n_maps, MAX_PLAYERS, 3), dtype=bool)
    for m_i, snap in enumerate(snaps):
        for slot in range(MAX_PLAYERS):
            h_reg = int(cc_regions[m_i, slot])
            if h_reg < 0 or (cc_coords[m_i, slot, 0] <= 0.1 and cc_coords[m_i, slot, 1] <= 0.1):
                if slot > 0:
                    cc_needs[m_i, slot] = cc_needs[m_i, 0]
                continue
            cc_needs[m_i, slot] = compute_cc_res_needs_tesla(
                snap, float(cc_coords[m_i, slot, 0]), float(cc_coords[m_i, slot, 1])
            )

    with np.load(sp_path) as existing:
        payload = {k: existing[k] for k in existing.files}
    payload["cc_res_needs_tesla"] = cc_needs
    np.savez_compressed(sp_path, **payload)
    rates = cc_needs[:, 0, :].mean(axis=0) * 100.0
    print(
        f"[SpatialPrep] Backfilled cc_res_needs_tesla into {sp_path.name} (N={n_maps}): "
        f"wood_needs_tesla={rates[0]:.1f}%, stone={rates[1]:.1f}%, iron={rates[2]:.1f}%",
        flush=True,
    )
    return sp_path, cc_needs


def build_spatial_companion(
    graphs_npz_path: str | Path,
    maps_dir: str | Path,
    out_spatial_npz: Optional[str | Path] = None,
) -> Path:
    """Builds `<stem>_spatial.npz` companion aligned 1:1 with `graphs_npz_path`."""
    g_path = Path(graphs_npz_path)
    if out_spatial_npz is None:
        name = g_path.name
        if name.endswith("_graphs.npz"):
            out_path = g_path.with_name(name.replace("_graphs.npz", "_spatial.npz"))
        else:
            out_path = g_path.with_name(g_path.stem + "_spatial.npz")
    else:
        out_path = Path(out_spatial_npz)

    t0 = time.perf_counter()
    graphs = np.load(g_path)
    snaps = _match_snapshots_to_graphs(graphs, Path(maps_dir))
    n_maps = len(snaps)

    cc_regions = graphs["cc_regions"]
    cc_coords = graphs["cc_coords"]
    reg_valid = graphs["region_valid"]
    reg_cent = graphs["region_centroids"]

    grid_n_arr = np.zeros((n_maps,), dtype=np.int16)
    walk_arr = np.zeros((n_maps, FLOW_RES, FLOW_RES), dtype=np.uint8)
    flow_arr = np.zeros((n_maps, MAX_PLAYERS, 2, FLOW_RES, FLOW_RES), dtype=np.int8)
    geo_arr = np.zeros((n_maps, MAX_PLAYERS, FLOW_RES, FLOW_RES), dtype=np.float16)

    init_xy = np.zeros((n_maps, MAX_PLAYERS, K_WILD, 2), dtype=np.float16)
    init_counts = np.zeros((n_maps, MAX_PLAYERS, K_WILD, NUM_ZOMBIE_TIERS), dtype=np.float32)
    init_boss = np.zeros((n_maps, MAX_PLAYERS, K_WILD), dtype=np.uint8)
    init_reg = np.full((n_maps, MAX_PLAYERS, K_WILD), -1, dtype=np.int8)
    init_state = np.zeros((n_maps, MAX_PLAYERS, K_WILD), dtype=np.uint8)

    doom_xy = np.zeros((n_maps, K_DOOM, 2), dtype=np.float16)
    doom_reg = np.full((n_maps, K_DOOM), -1, dtype=np.int8)
    cc_needs_arr = np.zeros((n_maps, MAX_PLAYERS, 3), dtype=bool)
    map_static_32 = np.zeros((n_maps, MAP_STATIC_CHANNELS, MAP_GRID_RES, MAP_GRID_RES), dtype=np.uint8)
    reg_id_32 = np.zeros((n_maps, MAP_GRID_RES, MAP_GRID_RES), dtype=np.int8)

    for m_i, snap in enumerate(snaps):
        gn = int(snap.grid_n)
        grid_n_arr[m_i] = gn
        wc = downsample_walkable(snap.walkable_mask, res=FLOW_RES)
        walk_arr[m_i] = wc
        map_static_32[m_i] = compute_map_static_32(snap, res=MAP_GRID_RES)
        reg_id_32[m_i] = compute_reg_id_32(gn, reg_cent[m_i], reg_valid[m_i], res=MAP_GRID_RES)
        dxy, drg = extract_doom_clusters(snap, reg_cent[m_i], reg_valid[m_i])
        doom_xy[m_i] = dxy
        doom_reg[m_i] = drg

        for slot in range(MAX_PLAYERS):
            h_reg = int(cc_regions[m_i, slot])
            if h_reg < 0 or (cc_coords[m_i, slot, 0] <= 0.1 and cc_coords[m_i, slot, 1] <= 0.1):
                # Mirror slot 0 for unused player slots so indexing is always valid
                if slot > 0:
                    flow_arr[m_i, slot] = flow_arr[m_i, 0]
                    geo_arr[m_i, slot] = geo_arr[m_i, 0]
                    init_xy[m_i, slot] = init_xy[m_i, 0]
                    init_counts[m_i, slot] = init_counts[m_i, 0]
                    init_boss[m_i, slot] = init_boss[m_i, 0]
                    init_reg[m_i, slot] = init_reg[m_i, 0]
                    init_state[m_i, slot] = init_state[m_i, 0]
                    cc_needs_arr[m_i, slot] = cc_needs_arr[m_i, 0]
                continue

            cx, cy = float(cc_coords[m_i, slot, 0]), float(cc_coords[m_i, slot, 1])
            fl, gd = compute_flow_field_64(wc, cx, cy, gn, res=FLOW_RES)
            flow_arr[m_i, slot] = fl
            geo_arr[m_i, slot] = gd
            cc_needs_arr[m_i, slot] = compute_cc_res_needs_tesla(snap, cx, cy)

            pxy, pcnt, pbos, prg, pst = extract_initial_particles_for_slot(
                snap,
                reg_cent[m_i],
                reg_valid[m_i],
                h_reg,
                cc_coords[m_i, slot],
            )
            init_xy[m_i, slot] = pxy
            init_counts[m_i, slot] = pcnt
            init_boss[m_i, slot] = pbos
            init_reg[m_i, slot] = prg
            init_state[m_i, slot] = pst

    out_path.parent.mkdir(parents=True, exist_ok=True)
    np.savez_compressed(
        out_path,
        grid_n=grid_n_arr,
        flow_res=np.int16(FLOW_RES),
        walkable_coarse=walk_arr,
        flow_field=flow_arr,
        geodesic_dist=geo_arr,
        init_xy=init_xy,
        init_counts=init_counts,
        init_boss_kind=init_boss,
        init_reg=init_reg,
        init_state=init_state,
        doom_xy=doom_xy,
        doom_reg=doom_reg,
        cc_res_needs_tesla=cc_needs_arr,
        map_static_32=map_static_32,
        reg_id_32=reg_id_32,
    )
    dt = time.perf_counter() - t0
    sz_mb = out_path.stat().st_size / (1024.0 * 1024.0)
    mean_roam = float((init_state[:, 0, :K_NEAR] == PSTATE_ROAM_NEAR).sum(axis=1).mean())
    mean_indiv = float((init_state[:, 0, :K_INDIV_ROAM] == PSTATE_ROAM_NEAR).sum(axis=1).mean())
    mean_boss = float((init_boss[:, 0] > 0).sum(axis=1).mean())
    mean_z = float(init_counts[:, 0].sum(axis=(1, 2)).mean())
    print(
        f"[SpatialPrep] {out_path.name}: N={n_maps} maps ({sz_mb:.2f} MB) in {dt:.1f}s | "
        f"indiv_roam={mean_indiv:.1f}/32, near_slots={mean_roam:.1f}/56, bosses={mean_boss:.1f}/16, "
        f"conserved_zombies={mean_z:.0f}",
        flush=True,
    )
    return out_path


def main() -> None:
    root = Path(__file__).resolve().parents[1] / "data"
    jobs = [
        (root / "real_train_graphs.npz", root / "real_maps"),
        (root / "real_test_graphs.npz", root / "real_maps"),
        (root / "vanilla_coop_graphs.npz", root / "raw_maps"),
    ]
    for g_npz, m_dir in jobs:
        if g_npz.exists() and m_dir.exists():
            build_spatial_companion(g_npz, m_dir)


if __name__ == "__main__":
    main()
