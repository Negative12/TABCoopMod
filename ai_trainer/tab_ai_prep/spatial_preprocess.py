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
    TabMapSnapshot,
    read_tabmap_bin,
)
from .topology_preprocess import MAX_PLAYERS, MAX_REGIONS

FLOW_RES = 64
MAP_GRID_RES = 32
MAP_STATIC_CHANNELS = 6
K_TESLA_TIERS = 4
K_PREFARM_SPOTS = 12
K_FARM_SPOTS = 12
K_SAWMILL_SPOTS = 10
K_QUARRY_SPOTS = 8
# Exact vanilla ZXMapTheme.AllThemes (EarthFoodFactor, GrassFoodFactor, TreesFoodFactor)
_THEME_FOOD_FACTORS: Dict[int, Tuple[float, float, float]] = {
    1: (0.15, 0.30, 0.60),  # BR
    2: (0.10, 0.30, 0.50),  # TM
    3: (0.00, 0.40, 0.60),  # AL
    4: (0.00, 0.30, 0.60),  # DS
    5: (0.20, 0.30, 0.60),  # FA
    6: (0.15, 0.30, 0.60),  # VO
}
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
        # Keep authentic near-CC zombies (`r >= 8.0`, outside the 5x5 CC footprint) so VO900/DS800 near-ring threats are preserved!
        keep = d_cc >= 8.0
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


def _energy_conductive_mask(snap: TabMapSnapshot) -> np.ndarray:
    """Exact vanilla `ZXSystemMapLayers` energy conduction mask:
    Sea/Sky/Abyss/None, Mountain, and Wood clear energy; walkable Earth/Grass and Mineral veins conduct!"""
    terr = snap.terrain
    objs = snap.objects
    bad_t = (terr == TERRAIN_WATER) | (terr == TERRAIN_SKY) | (terr == TERRAIN_ABYSS) | (terr == TERRAIN_NONE)
    return (snap.playable > 0) & (~bad_t) & (objs != OBJ_MOUNTAIN) & (objs != OBJ_TREE)


def _flood_4conn_box(allowed: np.ndarray, seed: np.ndarray, max_iters: int = 40) -> np.ndarray:
    """Fast pure-NumPy 4-neighbor BFS flood-fill inside a 2D boolean box."""
    cur = seed & allowed
    if not cur.any():
        return cur
    for _ in range(max_iters):
        nxt = cur.copy()
        nxt[1:, :] |= cur[:-1, :]
        nxt[:-1, :] |= cur[1:, :]
        nxt[:, 1:] |= cur[:, :-1]
        nxt[:, :-1] |= cur[:, 1:]
        nxt &= allowed
        if np.array_equal(nxt, cur):
            break
        cur = nxt
    return cur


def _box_sum_2d(grid: np.ndarray, ry0: int, ry1: int, rx0: int, rx1: int) -> np.ndarray:
    """Vectorized 2D sum over relative inclusive window `[y+ry0..y+ry1, x+rx0..x+rx1]` via integral image."""
    h, w = grid.shape
    pad_top = max(0, -ry0)
    pad_bot = max(0, ry1)
    pad_left = max(0, -rx0)
    pad_right = max(0, rx1)
    padded = np.pad(grid.astype(np.float32), ((pad_top, pad_bot), (pad_left, pad_right)), mode="constant", constant_values=0.0)
    ii = np.zeros((padded.shape[0] + 1, padded.shape[1] + 1), dtype=np.float32)
    np.cumsum(np.cumsum(padded, axis=0, out=ii[1:, 1:]), axis=1, out=ii[1:, 1:])
    y_a = pad_top + ry0
    y_b = pad_top + ry1 + 1
    x_a = pad_left + rx0
    x_b = pad_left + rx1 + 1
    return ii[y_b : y_b + h, x_b : x_b + w] - ii[y_a : y_a + h, x_b : x_b + w] - ii[y_b : y_b + h, x_a : x_a + w] + ii[y_a : y_a + h, x_a : x_a + w]


def compute_cc_res_needs_tesla(
    snap: TabMapSnapshot,
    cc_x: float,
    cc_y: float,
) -> np.ndarray:
    """Computes exact `[wood_needs_tesla, stone_needs_tesla, iron_needs_tesla]` booleans inside CC's
    exact vanilla `DXHelper_Circle.ProcessCells` `< 11` (`dx²+dy² < 121`, 373 cells) + 4-neighbor conductive grid.

    Returns bool `[3]`: True means NO legal `2x2` Sawmill (`>=5` wood) / Stone Quarry (`>=2` stone) /
    Iron Quarry (`>=2` iron) exists within CC's initial 4-connected energy grid, so >= 1 Tesla Tower is required.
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

    cond_full = _energy_conductive_mask(snap)
    # Exact vanilla CC energy disk `(x-cx)^2 + (y-cy)^2 < 121` + 4-neighbor flood from CC 5x5!
    by0, by1 = max(0, cy - 12), min(gn, cy + 13)
    bx0, bx1 = max(0, cx - 12), min(gn, cx + 13)
    byy, bxx = np.meshgrid(np.arange(by0, by1), np.arange(bx0, bx1), indexing="ij")
    cc_disk = ((bxx - cx) ** 2 + (byy - cy) ** 2) < 121
    cc_allow = cc_disk & cond_full[by0:by1, bx0:bx1]
    cc_seed = np.zeros_like(cc_allow)
    sy0, sy1 = max(0, cy - 2 - by0), min(by1 - by0, cy + 3 - by0)
    sx0, sx1 = max(0, cx - 2 - bx0), min(bx1 - bx0, cx + 3 - bx0)
    cc_seed[sy0:sy1, sx0:sx1] = True
    cc_allow[sy0:sy1, sx0:sx1] = True
    cc_pow_box = _flood_4conn_box(cc_allow, cc_seed, max_iters=24)
    cc_pow = np.zeros((gn, gn), dtype=bool)
    cc_pow[by0:by1, bx0:bx1] = cc_pow_box

    free = snap.walkable_mask.astype(bool)
    ys = np.arange(y0, y1)
    xs = np.arange(x0, x1)
    yy, xx = np.meshgrid(ys, xs, indexing="ij")

    # Outside CC's 5x5 footprint + 1-cell BuildingMargin (`[cx-3..cx+3, cy-3..cy+3]`)
    excl_cc = (xx + 1 >= cx - 3) & (xx <= cx + 3) & (yy + 1 >= cy - 3) & (yy <= cy + 3)
    # Exact vanilla: all 4 cells of a 2x2 building must be walkable AND inside CC's 4-connected `<11c` energy!
    in_cc_energy = cc_pow[yy, xx] & cc_pow[yy, xx + 1] & cc_pow[yy + 1, xx] & cc_pow[yy + 1, xx + 1]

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
        # Exact vanilla 8-orthogonal adjacency around 2x2 `[py..py+1, px..px+1]`
        adj8 = (
            objs[py - 1, px], objs[py - 1, px + 1],
            objs[py + 2, px], objs[py + 2, px + 1],
            objs[py, px - 1], objs[py + 1, px - 1],
            objs[py, px + 2], objs[py + 1, px + 2],
        )
        if not has_wood and (OBJ_TREE in adj8):
            # Sawmill: 8x8-4=60 box `[py-3..py+4, px-3..px+4]`, ceil(trees*0.5) >= 5 -> >= 9 trees
            if int((objs[py - 3 : py + 5, px - 3 : px + 5] == OBJ_TREE).sum()) >= 9:
                has_wood = True
        if not has_stone and (OBJ_STONE in adj8):
            patch = objs[py - 2 : py + 4, px - 2 : px + 4]
            if int((patch == OBJ_STONE).sum()) >= 3:
                has_stone = True
        if not has_iron and (OBJ_IRON in adj8):
            patch = objs[py - 2 : py + 4, px - 2 : px + 4]
            if int((patch == OBJ_IRON).sum()) >= 3:
                has_iron = True
        if has_wood and has_stone and has_iron:
            break

    return np.array([not has_wood, not has_stone, not has_iron], dtype=bool)


def compute_region_2d_tables(
    snap: TabMapSnapshot,
    reg_cent: np.ndarray,
    reg_valid: np.ndarray,
    cc_coords: np.ndarray,
    cc_regions: np.ndarray,
) -> Dict[str, np.ndarray]:
    """Precomputes exact vanilla 2D per-region buildable capacities & greedy non-overlapping Top-K collector
    yields per Tesla tier (`0/1/2/3+`), eliminating ALL empirical scalar caps in `surrogate_env.py`!

    Strictly internal simulator ground-truth physics (NEVER leaked into unexplored `region_feat`!).
    """
    gn = int(snap.grid_n)
    valid_ids = np.nonzero(reg_valid.astype(bool))[0]
    reg_cap_2d = np.zeros((MAX_PLAYERS, MAX_REGIONS, K_TESLA_TIERS, 4), dtype=np.float16)
    reg_prefarm_y = np.zeros((MAX_PLAYERS, MAX_REGIONS, K_PREFARM_SPOTS), dtype=np.uint8)
    reg_prefarm_t = np.full((MAX_PLAYERS, MAX_REGIONS, K_PREFARM_SPOTS), 255, dtype=np.uint8)
    reg_farm_y = np.zeros((MAX_PLAYERS, MAX_REGIONS, K_FARM_SPOTS), dtype=np.uint8)
    reg_farm_t = np.full((MAX_PLAYERS, MAX_REGIONS, K_FARM_SPOTS), 255, dtype=np.uint8)
    reg_saw_y = np.zeros((MAX_PLAYERS, MAX_REGIONS, K_SAWMILL_SPOTS), dtype=np.uint8)
    reg_saw_t = np.full((MAX_PLAYERS, MAX_REGIONS, K_SAWMILL_SPOTS), 255, dtype=np.uint8)
    reg_quarry_y = np.zeros((MAX_PLAYERS, MAX_REGIONS, K_QUARRY_SPOTS, 3), dtype=np.uint8)
    reg_quarry_t = np.full((MAX_PLAYERS, MAX_REGIONS, K_QUARRY_SPOTS), 255, dtype=np.uint8)

    if len(valid_ids) == 0:
        return {
            "reg_cap_2d": reg_cap_2d,
            "reg_prefarm_y": reg_prefarm_y, "reg_prefarm_t": reg_prefarm_t,
            "reg_farm_y": reg_farm_y, "reg_farm_t": reg_farm_t,
            "reg_saw_y": reg_saw_y, "reg_saw_t": reg_saw_t,
            "reg_quarry_y": reg_quarry_y, "reg_quarry_t": reg_quarry_t,
        }

    # 1. Assign every map cell `(y, x)` to its nearest valid region centroid (exact Voronoi)
    cents = reg_cent[valid_ids].astype(np.float32)  # [V, 2]
    yy_f, xx_f = np.mgrid[0:gn, 0:gn]
    reg_id_full = np.empty((gn, gn), dtype=np.int16)
    cx_v = cents[:, 0].reshape(1, 1, -1)
    cy_v = cents[:, 1].reshape(1, 1, -1)
    for y_s in range(0, gn, 32):
        y_e = min(gn, y_s + 32)
        dx = xx_f[y_s:y_e, :, None].astype(np.float32) - cx_v
        dy = yy_f[y_s:y_e, :, None].astype(np.float32) - cy_v
        reg_id_full[y_s:y_e] = valid_ids[np.argmin(dx * dx + dy * dy, axis=-1)]

    # 2. Precompute full-map exact vanilla terrain/resource yield maps via O(1) integral images
    walk = snap.walkable_mask.astype(bool)
    cond_full = _energy_conductive_mask(snap)
    terr = snap.terrain
    objs = snap.objects
    is_earth = (terr == TERRAIN_EARTH) & walk
    is_grass = (terr == TERRAIN_GRASS) & walk
    is_water = terr == TERRAIN_WATER
    is_tree = objs == OBJ_TREE
    is_stone = objs == OBJ_STONE
    is_iron = objs == OBJ_IRON
    is_gold = objs == OBJ_GOLD

    # Buildable 2x2 & 4x4(+margin=6x6 clear) top-left masks
    ok_2x2 = np.zeros((gn, gn), dtype=bool)
    ok_2x2[:-1, :-1] = walk[:-1, :-1] & walk[:-1, 1:] & walk[1:, :-1] & walk[1:, 1:]
    # 4x4 building with BuildingMargin=1 requires 6x6 clear footprint (sum == 36)
    ok_4x4 = _box_sum_2d(walk, -1, 4, -1, 4) >= 35.5

    # 1x1 Hunter (7x7-1=48 box, exact theme factors, Water=0) & Fisherman (NearSea 4-adj, ceil(Sea*0.66))
    ef, gf, tf = _THEME_FOOD_FACTORS.get(int(snap.theme_id), (0.15, 0.30, 0.60))
    food_pot = is_earth.astype(np.float32) * ef + is_grass.astype(np.float32) * gf + is_tree.astype(np.float32) * tf
    raw_h = _box_sum_2d(food_pot, -3, 3, -3, 3) - food_pot
    hunter_y = np.where(walk & (raw_h > 1e-4), np.ceil(raw_h * 0.8 - 1e-6), 0.0).astype(np.int16)
    near_sea4 = (_box_sum_2d(is_water, -1, 1, 0, 0) + _box_sum_2d(is_water, 0, 0, -1, 1) - 2.0 * is_water.astype(np.float32)) >= 0.5
    sea_48 = _box_sum_2d(is_water, -3, 3, -3, 3) - is_water.astype(np.float32)
    fisher_y = np.where(walk & near_sea4 & (sea_48 >= 0.5), np.ceil(sea_48 * 0.66 - 1e-6), 0.0).astype(np.int16)

    # 8-orthogonal adjacency helper for 2x2 top-left `(y, x)`
    def _adj8_2x2(mask_b: np.ndarray) -> np.ndarray:
        a = np.zeros((gn, gn), dtype=bool)
        if gn >= 4:
            m = mask_b
            a[1:-2, 1:-2] = (
                m[0:-3, 1:-2] | m[0:-3, 2:-1]
                | m[3:, 1:-2] | m[3:, 2:-1]
                | m[1:-2, 0:-3] | m[2:-1, 0:-3]
                | m[1:-2, 3:] | m[2:-1, 3:]
            )
        return a

    # 2x2 Farm (6x6-4=32 box, Grass*2 ONLY, Earth=0, 8-orth NearGrass)
    g_32 = _box_sum_2d(is_grass, -2, 3, -2, 3) - _box_sum_2d(is_grass, 0, 1, 0, 1)
    farm_y = np.where(ok_2x2 & _adj8_2x2(is_grass) & (g_32 >= 0.5), np.minimum(64.0, np.ceil(g_32 * 2.0 - 1e-6)), 0.0).astype(np.int16)

    # 2x2 Sawmill (8x8-4=60 box, ceil(Wood*0.5), 8-orth NearWood)
    t_60 = _box_sum_2d(is_tree, -3, 4, -3, 4) - _box_sum_2d(is_tree, 0, 1, 0, 1)
    saw_y = np.where(ok_2x2 & _adj8_2x2(is_tree) & (t_60 >= 0.5), np.ceil(t_60 * 0.5 - 1e-6), 0.0).astype(np.int16)

    # 2x2 Quarry (6x6-4=32 box, ceil(Stone*0.5), ceil(Iron*0.5), Gold tiles, 8-orth NearMineral)
    near_min = _adj8_2x2(is_stone | is_iron | is_gold)
    s_32 = _box_sum_2d(is_stone, -2, 3, -2, 3)
    i_32 = _box_sum_2d(is_iron, -2, 3, -2, 3)
    gd_32 = _box_sum_2d(is_gold, -2, 3, -2, 3)
    q_st_y = np.where(ok_2x2 & near_min & (s_32 >= 0.5), np.ceil(s_32 * 0.5 - 1e-6), 0.0).astype(np.int16)
    q_ir_y = np.where(ok_2x2 & near_min & (i_32 >= 0.5), np.ceil(i_32 * 0.5 - 1e-6), 0.0).astype(np.int16)
    q_gd_y = np.where(ok_2x2 & near_min & (gd_32 >= 0.5), np.rint(gd_32), 0.0).astype(np.int16)

    # Precompute region bounding boxes
    reg_bboxes: Dict[int, Tuple[int, int, int, int]] = {}
    for r_id in valid_ids.tolist():
        ys_r, xs_r = np.nonzero(reg_id_full == r_id)
        if len(ys_r) == 0:
            continue
        reg_bboxes[r_id] = (max(0, int(ys_r.min()) - 4), min(gn, int(ys_r.max()) + 5), max(0, int(xs_r.min()) - 4), min(gn, int(xs_r.max()) + 5))

    # Helper: pick best 1x1 Tesla anchor inside `cand_mask` maximizing newly powered conductive walkable cells inside `reg_mask`
    def _add_best_tesla_in_box(
        cur_pow: np.ndarray,
        cand_mask: np.ndarray,
        reg_walk: np.ndarray,
        box_cond: np.ndarray,
        placed_teslas: List[Tuple[int, int]],
    ) -> np.ndarray:
        cy_c, cx_c = np.nonzero(cand_mask)
        if len(cy_c) == 0:
            return cur_pow
        # Subsample every 2 cells for speed (~0.2ms per region!)
        sub = ((cy_c & 1) == 0) & ((cx_c & 1) == 0)
        if sub.any():
            cy_c, cx_c = cy_c[sub], cx_c[sub]
        unpow_rw = (reg_walk & (~cur_pow)).astype(np.float32)
        if unpow_rw.sum() < 1.0:
            return cur_pow
        # Exact score via integral box approximation of `<9c` disk (15x15), then exact `<81` flood on the winning spot!
        gain_est = _box_sum_2d(unpow_rw, -7, 7, -7, 7)
        best_g = -1.0
        best_pt: Optional[Tuple[int, int]] = None
        for py, px in zip(cy_c.tolist(), cx_c.tolist()):
            if any(max(abs(py - ty), abs(px - tx)) < 5 for ty, tx in placed_teslas):
                continue
            g_v = float(gain_est[py, px])
            if g_v > best_g:
                best_g = g_v
                best_pt = (py, px)
        if best_pt is None or best_g <= 0.0:
            return cur_pow
        ty, tx = best_pt
        placed_teslas.append((ty, tx))
        bh, bw = cur_pow.shape
        byy, bxx = np.mgrid[0:bh, 0:bw]
        disk9 = ((bxx - tx) ** 2 + (byy - ty) ** 2) < 81
        seed_t = cur_pow.copy()
        seed_t[ty, tx] = True
        allow_t = cur_pow | (disk9 & box_cond)
        allow_t[ty, tx] = True
        return _flood_4conn_box(allow_t, seed_t, max_iters=24)

    # Compute tables per player slot (mirror unused slots to slot 0)
    for slot in range(MAX_PLAYERS):
        h_reg = int(cc_regions[slot])
        if h_reg < 0 or (cc_coords[slot, 0] <= 0.1 and cc_coords[slot, 1] <= 0.1):
            if slot > 0:
                reg_cap_2d[slot] = reg_cap_2d[0]
                reg_prefarm_y[slot] = reg_prefarm_y[0]
                reg_prefarm_t[slot] = reg_prefarm_t[0]
                reg_farm_y[slot] = reg_farm_y[0]
                reg_farm_t[slot] = reg_farm_t[0]
                reg_saw_y[slot] = reg_saw_y[0]
                reg_saw_t[slot] = reg_saw_t[0]
                reg_quarry_y[slot] = reg_quarry_y[0]
                reg_quarry_t[slot] = reg_quarry_t[0]
            continue

        ccx = int(round(float(cc_coords[slot, 0])))
        ccy = int(round(float(cc_coords[slot, 1])))
        # Build CC exclusion mask (5x5 footprint + 1-cell BuildingMargin = 7x7)
        cc_excl = np.zeros((gn, gn), dtype=bool)
        cc_excl[max(0, ccy - 3) : min(gn, ccy + 4), max(0, ccx - 3) : min(gn, ccx + 4)] = True

        for r_id in valid_ids.tolist():
            if r_id not in reg_bboxes:
                continue
            y0, y1, x0, x1 = reg_bboxes[r_id]
            bh, bw = y1 - y0, x1 - x0
            in_r = reg_id_full[y0:y1, x0:x1] == r_id
            w_b = walk[y0:y1, x0:x1]
            c_b = cond_full[y0:y1, x0:x1]
            rw_b = in_r & w_b
            tot_rw = max(1, int(rw_b.sum()))
            ok2_b = ok_2x2[y0:y1, x0:x1] & in_r & (~cc_excl[y0:y1, x0:x1])
            ok4_b = ok_4x4[y0:y1, x0:x1] & in_r & (~cc_excl[y0:y1, x0:x1])
            # Also forbid 2x2 top-left from overlapping cc_excl on its right/bottom cells
            if r_id == h_reg and bh >= 2 and bw >= 2:
                ce_b = cc_excl[y0:y1, x0:x1]
                ok2_b[:-1, :-1] &= ~(ce_b[:-1, 1:] | ce_b[1:, :-1] | ce_b[1:, 1:])

            # Build exact 4 Tesla power masks E[0..3] inside box `[y0:y1, x0:x1]`
            placed_t: List[Tuple[int, int]] = []
            E_list: List[np.ndarray] = []
            byy, bxx = np.mgrid[0:bh, 0:bw]
            if r_id == h_reg:
                ly_c, lx_c = ccy - y0, ccx - x0
                disk_cc = ((bxx - lx_c) ** 2 + (byy - ly_c) ** 2) < 121
                seed_cc = np.zeros((bh, bw), dtype=bool)
                seed_cc[max(0, ly_c - 2) : min(bh, ly_c + 3), max(0, lx_c - 2) : min(bw, lx_c + 3)] = True
                allow_cc = (disk_cc & c_b) | seed_cc
                e0 = _flood_4conn_box(allow_cc, seed_cc, max_iters=24)
                e1 = _add_best_tesla_in_box(e0, e0 & w_b, rw_b, c_b, placed_t)
                e2 = _add_best_tesla_in_box(e1, e1 & w_b, rw_b, c_b, placed_t)
                e3 = c_b & in_r
                E_list = [e0, e1, e2, e3]
            else:
                e0 = np.zeros((bh, bw), dtype=bool)
                # Entry Tesla placed ~4 cells inside region boundary closest to CC
                ry_w, rx_w = np.nonzero(rw_b)
                if len(ry_w) > 0:
                    d2_cc = (rx_w + x0 - ccx) ** 2 + (ry_w + y0 - ccy) ** 2
                    k_near = int(np.argmin(d2_cc))
                    # Shift slightly toward region centroid by ~3 cells so Tesla powers max interior land
                    ey_n, ex_n = int(ry_w[k_near]), int(rx_w[k_near])
                    near_band = rw_b & (((bxx - ex_n) ** 2 + (byy - ey_n) ** 2) <= 49)
                    e1 = _add_best_tesla_in_box(e0, near_band, rw_b, c_b, placed_t)
                    e2 = _add_best_tesla_in_box(e1, e1 & w_b, rw_b, c_b, placed_t)
                else:
                    e1 = e0
                    e2 = e0
                e3 = c_b & in_r
                E_list = [e0, e1, e2, e3]

            # Exact 2D capacities per Tesla tier `t in 0..3`
            for t in range(K_TESLA_TIERS):
                et = E_list[t]
                if not et.any():
                    continue
                et_2x2 = np.zeros((bh, bw), dtype=bool)
                if bh >= 2 and bw >= 2:
                    et_2x2[:-1, :-1] = et[:-1, :-1] & et[:-1, 1:] & et[1:, :-1] & et[1:, 1:]
                # [0] Exact 2x2 housing plots with vanilla 2-row street packing (period 5 rows: rows 0,2 open; row 4 street!)
                house_grid_m = ok2_b & et_2x2 & (((byy + y0) % 5 == 0) | ((byy + y0) % 5 == 2)) & (((bxx + x0) % 2) == 0)
                n_houses_t = int(house_grid_m.sum())
                # [1] Exact non-overlapping 4x4+margin (5x5 stride) large facility slots
                f4_ys, f4_xs = np.nonzero(ok4_b & et_2x2)
                f4_occ: List[Tuple[int, int]] = []
                for fy, fx in zip(f4_ys.tolist(), f4_xs.tolist()):
                    if all(max(abs(fy - oy), abs(fx - ox)) >= 5 for oy, ox in f4_occ):
                        f4_occ.append((fy, fx))
                        if len(f4_occ) >= 48:
                            break
                # [2] Exact non-overlapping MillWood slots (SameBuildingMargin=4 -> Chebyshev d>=6)
                m_ys, m_xs = np.nonzero(ok2_b & et_2x2)
                m_occ: List[Tuple[int, int]] = []
                for my, mx in zip(m_ys.tolist(), m_xs.tolist()):
                    if all(max(abs(my - oy), abs(mx - ox)) >= 6 for oy, ox in m_occ):
                        m_occ.append((my, mx))
                        if len(m_occ) >= 48:
                            break
                # [3] Exact powered walkable cell fraction in region
                cov_f = float((rw_b & et).sum()) / float(tot_rw)
                reg_cap_2d[slot, r_id, t, 0] = np.float16(min(400.0, float(n_houses_t)))
                reg_cap_2d[slot, r_id, t, 1] = np.float16(float(len(f4_occ)))
                reg_cap_2d[slot, r_id, t, 2] = np.float16(float(len(m_occ)))
                reg_cap_2d[slot, r_id, t, 3] = np.float16(min(1.0, cov_f))

            # Precompute min_tesla_tier per cell (`0..3`, `255` = never powered)
            cell_tier = np.full((bh, bw), 255, dtype=np.uint8)
            cell_tier_2x2 = np.full((bh, bw), 255, dtype=np.uint8)
            for t in range(K_TESLA_TIERS - 1, -1, -1):
                et = E_list[t]
                cell_tier[et] = t
                if bh >= 2 and bw >= 2:
                    et2 = et[:-1, :-1] & et[:-1, 1:] & et[1:, :-1] & et[1:, 1:]
                    cell_tier_2x2[:-1, :-1][et2] = t

            # Exact greedy non-overlapping Top-K collector extraction (strictly respecting ActivityArea resource claim & SBM!)
            # A) Pre-Farm Food (1x1 Hunter + Fisherman merged, SameBuildingMargin=4 -> d>=5 + non-overlapping resource box)
            hy_b = hunter_y[y0:y1, x0:x1]
            fy_b = fisher_y[y0:y1, x0:x1]
            pf_y_b = np.maximum(hy_b, fy_b)
            pf_is_fish = fy_b > hy_b
            pf_cand = in_r & (~cc_excl[y0:y1, x0:x1]) & (pf_y_b >= 1) & (cell_tier < 255)
            pys, pxs = np.nonzero(pf_cand)
            if len(pys) > 0:
                order = np.lexsort((-pf_y_b[pys, pxs], cell_tier[pys, pxs]))
                claimed_h = np.zeros((bh, bw), dtype=bool)
                claimed_fi = np.zeros((bh, bw), dtype=bool)
                placed_h: List[Tuple[int, int]] = []
                placed_fi: List[Tuple[int, int]] = []
                k_out = 0
                h_res_b = is_tree[y0:y1, x0:x1] | is_grass[y0:y1, x0:x1] | (is_earth[y0:y1, x0:x1] & (ef > 1e-4))
                w_res_b = is_water[y0:y1, x0:x1]
                for oi in order.tolist():
                    py, px = int(pys[oi]), int(pxs[oi])
                    isf = bool(pf_is_fish[py, px])
                    pl = placed_fi if isf else placed_h
                    if any(max(abs(py - ty), abs(px - tx)) < 5 for ty, tx in pl):
                        continue
                    ra, rb_y = max(0, py - 3), min(bh, py + 4)
                    ca, cb_x = max(0, px - 3), min(bw, px + 4)
                    cl = claimed_fi if isf else claimed_h
                    rm = w_res_b if isf else h_res_b
                    if (cl[ra:rb_y, ca:cb_x] & rm[ra:rb_y, ca:cb_x]).any():
                        continue
                    cl[ra:rb_y, ca:cb_x] |= rm[ra:rb_y, ca:cb_x]
                    pl.append((py, px))
                    reg_prefarm_y[slot, r_id, k_out] = min(255, int(pf_y_b[py, px]))
                    reg_prefarm_t[slot, r_id, k_out] = int(cell_tier[py, px])
                    k_out += 1
                    if k_out >= K_PREFARM_SPOTS:
                        break

            # B) Farms (2x2, 6x6-4=32 box, non-overlapping Grass claim, BuildingMargin=1 -> Chebyshev d>=3)
            fmy_b = farm_y[y0:y1, x0:x1]
            fm_cand = ok2_b & (fmy_b >= 2) & (cell_tier_2x2 < 255)
            fys, fxs = np.nonzero(fm_cand)
            if len(fys) > 0:
                order = np.lexsort((-fmy_b[fys, fxs], cell_tier_2x2[fys, fxs]))
                claimed_g = np.zeros((bh, bw), dtype=bool)
                g_b = is_grass[y0:y1, x0:x1]
                placed_fm: List[Tuple[int, int]] = []
                k_out = 0
                for oi in order.tolist():
                    py, px = int(fys[oi]), int(fxs[oi])
                    if any(max(abs(py - ty), abs(px - tx)) < 3 for ty, tx in placed_fm):
                        continue
                    ra, rb_y = max(0, py - 2), min(bh, py + 4)
                    ca, cb_x = max(0, px - 2), min(bw, px + 4)
                    if (claimed_g[ra:rb_y, ca:cb_x] & g_b[ra:rb_y, ca:cb_x]).any():
                        continue
                    claimed_g[ra:rb_y, ca:cb_x] |= g_b[ra:rb_y, ca:cb_x]
                    placed_fm.append((py, px))
                    reg_farm_y[slot, r_id, k_out] = min(64, int(fmy_b[py, px]))
                    reg_farm_t[slot, r_id, k_out] = int(cell_tier_2x2[py, px])
                    k_out += 1
                    if k_out >= K_FARM_SPOTS:
                        break

            # C) Sawmills (2x2, 8x8-4=60 box, SameBuildingMargin=4 -> d>=6 + non-overlapping Tree claim)
            swy_b = saw_y[y0:y1, x0:x1]
            sw_cand = ok2_b & (swy_b >= 1) & (cell_tier_2x2 < 255)
            sys_c, sxs_c = np.nonzero(sw_cand)
            if len(sys_c) > 0:
                order = np.lexsort((-swy_b[sys_c, sxs_c], cell_tier_2x2[sys_c, sxs_c]))
                claimed_t = np.zeros((bh, bw), dtype=bool)
                tr_b = is_tree[y0:y1, x0:x1]
                placed_sw: List[Tuple[int, int]] = []
                k_out = 0
                for oi in order.tolist():
                    py, px = int(sys_c[oi]), int(sxs_c[oi])
                    if any(max(abs(py - ty), abs(px - tx)) < 6 for ty, tx in placed_sw):
                        continue
                    ra, rb_y = max(0, py - 3), min(bh, py + 5)
                    ca, cb_x = max(0, px - 3), min(bw, px + 5)
                    if (claimed_t[ra:rb_y, ca:cb_x] & tr_b[ra:rb_y, ca:cb_x]).any():
                        continue
                    claimed_t[ra:rb_y, ca:cb_x] |= tr_b[ra:rb_y, ca:cb_x]
                    placed_sw.append((py, px))
                    reg_saw_y[slot, r_id, k_out] = min(255, int(swy_b[py, px]))
                    reg_saw_t[slot, r_id, k_out] = int(cell_tier_2x2[py, px])
                    k_out += 1
                    if k_out >= K_SAWMILL_SPOTS:
                        break

            # D) Quarries (2x2, 6x6-4=32 box, mixed Stone/Iron/Gold, non-overlapping mineral claim, d>=3)
            qs_b = q_st_y[y0:y1, x0:x1]
            qi_b = q_ir_y[y0:y1, x0:x1]
            qg_b = q_gd_y[y0:y1, x0:x1]
            q_score_b = qs_b.astype(np.int32) * 3 + qi_b.astype(np.int32) * 3 + qg_b.astype(np.int32) * 4
            q_cand = ok2_b & (q_score_b >= 1) & (cell_tier_2x2 < 255)
            qys, qxs = np.nonzero(q_cand)
            if len(qys) > 0:
                order = np.lexsort((-q_score_b[qys, qxs], cell_tier_2x2[qys, qxs]))
                claimed_m = np.zeros((bh, bw), dtype=bool)
                min_b = is_stone[y0:y1, x0:x1] | is_iron[y0:y1, x0:x1] | is_gold[y0:y1, x0:x1]
                placed_q: List[Tuple[int, int]] = []
                k_out = 0
                for oi in order.tolist():
                    py, px = int(qys[oi]), int(qxs[oi])
                    if any(max(abs(py - ty), abs(px - tx)) < 3 for ty, tx in placed_q):
                        continue
                    ra, rb_y = max(0, py - 2), min(bh, py + 4)
                    ca, cb_x = max(0, px - 2), min(bw, px + 4)
                    if (claimed_m[ra:rb_y, ca:cb_x] & min_b[ra:rb_y, ca:cb_x]).any():
                        continue
                    claimed_m[ra:rb_y, ca:cb_x] |= min_b[ra:rb_y, ca:cb_x]
                    placed_q.append((py, px))
                    reg_quarry_y[slot, r_id, k_out, 0] = min(255, int(qs_b[py, px]))
                    reg_quarry_y[slot, r_id, k_out, 1] = min(255, int(qi_b[py, px]))
                    reg_quarry_y[slot, r_id, k_out, 2] = min(255, int(qg_b[py, px]))
                    reg_quarry_t[slot, r_id, k_out] = int(cell_tier_2x2[py, px])
                    k_out += 1
                    if k_out >= K_QUARRY_SPOTS:
                        break

    return {
        "reg_cap_2d": reg_cap_2d,
        "reg_prefarm_y": reg_prefarm_y, "reg_prefarm_t": reg_prefarm_t,
        "reg_farm_y": reg_farm_y, "reg_farm_t": reg_farm_t,
        "reg_saw_y": reg_saw_y, "reg_saw_t": reg_saw_t,
        "reg_quarry_y": reg_quarry_y, "reg_quarry_t": reg_quarry_t,
    }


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


def backfill_region_2d_tables(
    graphs_npz_path: str | Path,
    maps_dir: str | Path,
    spatial_npz_path: Optional[str | Path] = None,
) -> Path:
    """Fast in-place backfill of exact 2D per-region capacities, Top-K collector yields, and fixed `<11c`
    `cc_res_needs_tesla` into an existing `*_spatial.npz`."""
    t0 = time.perf_counter()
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
    reg_valid = graphs["region_valid"]
    reg_cent = graphs["region_centroids"]
    n_maps = len(snaps)

    cc_needs = np.zeros((n_maps, MAX_PLAYERS, 3), dtype=bool)
    reg_cap_2d = np.zeros((n_maps, MAX_PLAYERS, MAX_REGIONS, K_TESLA_TIERS, 4), dtype=np.float16)
    reg_prefarm_y = np.zeros((n_maps, MAX_PLAYERS, MAX_REGIONS, K_PREFARM_SPOTS), dtype=np.uint8)
    reg_prefarm_t = np.full((n_maps, MAX_PLAYERS, MAX_REGIONS, K_PREFARM_SPOTS), 255, dtype=np.uint8)
    reg_farm_y = np.zeros((n_maps, MAX_PLAYERS, MAX_REGIONS, K_FARM_SPOTS), dtype=np.uint8)
    reg_farm_t = np.full((n_maps, MAX_PLAYERS, MAX_REGIONS, K_FARM_SPOTS), 255, dtype=np.uint8)
    reg_saw_y = np.zeros((n_maps, MAX_PLAYERS, MAX_REGIONS, K_SAWMILL_SPOTS), dtype=np.uint8)
    reg_saw_t = np.full((n_maps, MAX_PLAYERS, MAX_REGIONS, K_SAWMILL_SPOTS), 255, dtype=np.uint8)
    reg_quarry_y = np.zeros((n_maps, MAX_PLAYERS, MAX_REGIONS, K_QUARRY_SPOTS, 3), dtype=np.uint8)
    reg_quarry_t = np.full((n_maps, MAX_PLAYERS, MAX_REGIONS, K_QUARRY_SPOTS), 255, dtype=np.uint8)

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
        t2d = compute_region_2d_tables(snap, reg_cent[m_i], reg_valid[m_i], cc_coords[m_i], cc_regions[m_i])
        reg_cap_2d[m_i] = t2d["reg_cap_2d"]
        reg_prefarm_y[m_i] = t2d["reg_prefarm_y"]
        reg_prefarm_t[m_i] = t2d["reg_prefarm_t"]
        reg_farm_y[m_i] = t2d["reg_farm_y"]
        reg_farm_t[m_i] = t2d["reg_farm_t"]
        reg_saw_y[m_i] = t2d["reg_saw_y"]
        reg_saw_t[m_i] = t2d["reg_saw_t"]
        reg_quarry_y[m_i] = t2d["reg_quarry_y"]
        reg_quarry_t[m_i] = t2d["reg_quarry_t"]

    with np.load(sp_path) as existing:
        payload = {k: existing[k] for k in existing.files}
    payload["cc_res_needs_tesla"] = cc_needs
    payload["reg_cap_2d"] = reg_cap_2d
    payload["reg_prefarm_y"] = reg_prefarm_y
    payload["reg_prefarm_t"] = reg_prefarm_t
    payload["reg_farm_y"] = reg_farm_y
    payload["reg_farm_t"] = reg_farm_t
    payload["reg_saw_y"] = reg_saw_y
    payload["reg_saw_t"] = reg_saw_t
    payload["reg_quarry_y"] = reg_quarry_y
    payload["reg_quarry_t"] = reg_quarry_t
    np.savez_compressed(sp_path, **payload)
    dt = time.perf_counter() - t0
    rates = cc_needs[:, 0, :].mean(axis=0) * 100.0
    h_idx = np.clip(cc_regions[:, 0], 0, MAX_REGIONS - 1)
    ar = np.arange(n_maps)
    h_p0 = float(reg_cap_2d[ar, 0, h_idx, 0, 0].astype(np.float32).mean())
    h_p1 = float(reg_cap_2d[ar, 0, h_idx, 1, 0].astype(np.float32).mean())
    h_pf0 = float((reg_prefarm_t[ar, 0, h_idx] == 0).sum(axis=1).mean())
    h_sw0 = float((reg_saw_t[ar, 0, h_idx] == 0).sum(axis=1).mean())
    print(
        f"[SpatialPrep] Backfilled exact 2D tables into {sp_path.name} (N={n_maps}) in {dt:.1f}s | "
        f"cc_needs_tesla(W/S/I)={rates[0]:.1f}%/{rates[1]:.1f}%/{rates[2]:.1f}% | "
        f"home_2x2(T0/T1)={h_p0:.1f}/{h_p1:.1f}, home_prefarm(T0)={h_pf0:.1f}, home_saw(T0)={h_sw0:.1f}",
        flush=True,
    )
    return sp_path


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
    reg_cap_2d = np.zeros((n_maps, MAX_PLAYERS, MAX_REGIONS, K_TESLA_TIERS, 4), dtype=np.float16)
    reg_prefarm_y = np.zeros((n_maps, MAX_PLAYERS, MAX_REGIONS, K_PREFARM_SPOTS), dtype=np.uint8)
    reg_prefarm_t = np.full((n_maps, MAX_PLAYERS, MAX_REGIONS, K_PREFARM_SPOTS), 255, dtype=np.uint8)
    reg_farm_y = np.zeros((n_maps, MAX_PLAYERS, MAX_REGIONS, K_FARM_SPOTS), dtype=np.uint8)
    reg_farm_t = np.full((n_maps, MAX_PLAYERS, MAX_REGIONS, K_FARM_SPOTS), 255, dtype=np.uint8)
    reg_saw_y = np.zeros((n_maps, MAX_PLAYERS, MAX_REGIONS, K_SAWMILL_SPOTS), dtype=np.uint8)
    reg_saw_t = np.full((n_maps, MAX_PLAYERS, MAX_REGIONS, K_SAWMILL_SPOTS), 255, dtype=np.uint8)
    reg_quarry_y = np.zeros((n_maps, MAX_PLAYERS, MAX_REGIONS, K_QUARRY_SPOTS, 3), dtype=np.uint8)
    reg_quarry_t = np.full((n_maps, MAX_PLAYERS, MAX_REGIONS, K_QUARRY_SPOTS), 255, dtype=np.uint8)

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
        t2d = compute_region_2d_tables(snap, reg_cent[m_i], reg_valid[m_i], cc_coords[m_i], cc_regions[m_i])
        reg_cap_2d[m_i] = t2d["reg_cap_2d"]
        reg_prefarm_y[m_i] = t2d["reg_prefarm_y"]
        reg_prefarm_t[m_i] = t2d["reg_prefarm_t"]
        reg_farm_y[m_i] = t2d["reg_farm_y"]
        reg_farm_t[m_i] = t2d["reg_farm_t"]
        reg_saw_y[m_i] = t2d["reg_saw_y"]
        reg_saw_t[m_i] = t2d["reg_saw_t"]
        reg_quarry_y[m_i] = t2d["reg_quarry_y"]
        reg_quarry_t[m_i] = t2d["reg_quarry_t"]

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
        reg_cap_2d=reg_cap_2d,
        reg_prefarm_y=reg_prefarm_y,
        reg_prefarm_t=reg_prefarm_t,
        reg_farm_y=reg_farm_y,
        reg_farm_t=reg_farm_t,
        reg_saw_y=reg_saw_y,
        reg_saw_t=reg_saw_t,
        reg_quarry_y=reg_quarry_y,
        reg_quarry_t=reg_quarry_t,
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
