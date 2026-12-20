"""Region-Chokepoint-Frontier topology extraction for Vanilla Co-op maps.

Converts a `.tabmap.bin` grid snapshot into a fixed-capacity padded graph tensor bundle
(`MAX_REGIONS = 36`, `MAX_CHOKEPOINTS = 64`) suitable for batched GPU vectorized training
and direct alignment with the future runtime C# `AiSidecar`.
"""

from __future__ import annotations

from collections import deque
from dataclasses import dataclass
from pathlib import Path
from typing import Dict, List, Sequence, Tuple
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
    TERRAIN_GRASS,
    TERRAIN_WATER,
    TabMapSnapshot,
    read_tabmap_bin,
)

MAX_REGIONS = 36
MAX_CHOKEPOINTS = 64
MAX_PLAYERS = 3


def exact_edt_2d(walkable: np.ndarray) -> np.ndarray:
    """Exact 2D Euclidean Distance Transform to nearest obstacle using vectorized PyTorch 1D min-convolutions."""
    import torch

    h, w = walkable.shape
    inf = 1e8
    f = torch.where(torch.from_numpy(walkable), torch.tensor(inf, dtype=torch.float32), torch.tensor(0.0, dtype=torch.float32))

    # Pass 1: exact 1D squared distance along rows (chunked to keep memory < 32 MB)
    xs = torch.arange(w, dtype=torch.float32)
    dx2 = (xs.unsqueeze(1) - xs.unsqueeze(0)).square()  # [W, W]
    g = torch.empty_like(f)
    chunk = 64
    for r0 in range(0, h, chunk):
        r1 = min(h, r0 + chunk)
        # f[r0:r1]: [C, W] -> [C, 1, W] + [1, W, W] -> min over last dim -> [C, W]
        g[r0:r1] = (f[r0:r1].unsqueeze(1) + dx2.unsqueeze(0)).amin(dim=-1)

    # Pass 2: exact 1D squared distance along cols
    ys = torch.arange(h, dtype=torch.float32)
    dy2 = (ys.unsqueeze(1) - ys.unsqueeze(0)).square()  # [H, H]
    out_sq = torch.empty_like(g)
    gt = g.t().contiguous()  # [W, H]
    for c0 in range(0, w, chunk):
        c1 = min(w, c0 + chunk)
        out_sq[:, c0:c1] = (gt[c0:c1].unsqueeze(1) + dy2.unsqueeze(0)).amin(dim=-1).t()

    return torch.sqrt(torch.clamp(out_sq, min=0.0)).numpy()


@dataclass
class ExtractedMapGraph:
    # Scalar metadata [12]:
    # (theme_id, player_count, game_mode, spawn_mode, balance_preset, days_to_win,
    #  factor_pop_x100, factor_dur_x100, num_regions, num_chokes, total_mutants, total_giants)
    meta: np.ndarray              # [12] float32
    cc_regions: np.ndarray        # [MAX_PLAYERS] int32 (region index for slot 1..3, or -1)
    cc_coords: np.ndarray         # [MAX_PLAYERS, 2] float32 (x, y)

    # Per-region static arrays [MAX_REGIONS, ...]:
    region_valid: np.ndarray      # [MAX_REGIONS] bool
    region_centroids: np.ndarray  # [MAX_REGIONS, 2] float32 (x, y)
    region_static: np.ndarray     # [MAX_REGIONS, 12] float32:
    #   0: walkable_area, 1: housing_2x2_cap, 2: wood_potential, 3: farm_grass_cap,
    #   4: stone_spots, 5: iron_spots, 6: gold_spots, 7: oil_wells,
    #   8: doom_nest_tier_sum, 9: doom_max_units, 10: mean_clearance_edt, 11: map_edge_touch (0/1)
    region_cc_hop_dist: np.ndarray  # [MAX_PLAYERS, MAX_REGIONS] float32 (geodesic grid distance to each CC)
    region_zombies: np.ndarray      # [MAX_REGIONS, NUM_ZOMBIE_TIERS] float32
    region_bosses: np.ndarray       # [MAX_REGIONS, 2] float32 -> (mutants, giants)

    # Per-chokepoint static arrays [MAX_CHOKEPOINTS, ...]:
    choke_valid: np.ndarray         # [MAX_CHOKEPOINTS] bool
    choke_edges: np.ndarray         # [MAX_CHOKEPOINTS, 2] int32 (u_region, v_region)
    choke_static: np.ndarray        # [MAX_CHOKEPOINTS, 6] float32:
    #   0: width_cells, 1: center_x, 2: center_y, 3: true_obstacle_anchored(0/1),
    #   4: normal_dx, 5: normal_dy


def _select_region_seeds(
    walkable: np.ndarray,
    edt: np.ndarray,
    ccs: np.ndarray,
    target_regions: int = 28,
) -> List[Tuple[int, int]]:
    """Selects Command Center positions plus well-spaced clearance basin maxima as region seeds."""
    h, w = walkable.shape
    seeds: List[Tuple[int, int]] = []
    eff_span = float(np.sqrt(max(256.0, float(np.count_nonzero(walkable)))))
    min_sep = max(12.0, (eff_span / np.sqrt(target_regions)) * 0.78)
    min_sep_sq = min_sep * min_sep

    for cx, cy, _slot in ccs:
        ix = int(np.clip(cx, 0, w - 1))
        iy = int(np.clip(cy, 0, h - 1))
        if not walkable[iy, ix]:
            # Snap to nearest walkable cell around CC footprint
            found = False
            for r in range(1, 8):
                if found:
                    break
                for dy in range(-r, r + 1):
                    for dx in range(-r, r + 1):
                        nx, ny = ix + dx, iy + dy
                        if 0 <= nx < w and 0 <= ny < h and walkable[ny, nx]:
                            ix, iy = nx, ny
                            found = True
                            break
        seeds.append((ix, iy))

    # Subsample candidate local clearance peaks on a 4x4 stride for speed
    sub_edt = edt[2::4, 2::4]
    sub_walk = walkable[2::4, 2::4]
    ys_sub, xs_sub = np.where(sub_walk & (sub_edt >= 1.5))
    if len(ys_sub) > 0:
        scores = sub_edt[ys_sub, xs_sub]
        order = np.argsort(-scores)
        for idx in order:
            if len(seeds) >= min(target_regions, MAX_REGIONS):
                break
            cx = int(xs_sub[idx] * 4 + 2)
            cy = int(ys_sub[idx] * 4 + 2)
            too_close = False
            for sx, sy in seeds:
                if (cx - sx) ** 2 + (cy - sy) ** 2 < min_sep_sq:
                    too_close = True
                    break
            if not too_close:
                seeds.append((cx, cy))

    if not seeds:
        ys_any, xs_any = np.where(walkable)
        if len(ys_any) > 0:
            seeds.append((int(xs_any[0]), int(ys_any[0])))
    return seeds[:MAX_REGIONS]


def extract_map_graph(snap: TabMapSnapshot, target_regions: int = 28) -> ExtractedMapGraph:
    gn = snap.grid_n
    walkable = snap.walkable_mask
    edt = exact_edt_2d(walkable)

    seeds = _select_region_seeds(walkable, edt, snap.command_centers, target_regions=target_regions)
    n_reg = len(seeds)

    # Multi-source BFS Voronoi tessellation over walkable terrain (naturally splits along narrow chokepoints)
    reg_map = np.full((gn, gn), -1, dtype=np.int16)
    q: deque[Tuple[int, int, int]] = deque()
    for r_id, (sx, sy) in enumerate(seeds):
        if walkable[sy, sx] and reg_map[sy, sx] < 0:
            reg_map[sy, sx] = r_id
            q.append((sx, sy, r_id))

    while q:
        x, y, r_id = q.popleft()
        if x + 1 < gn and walkable[y, x + 1] and reg_map[y, x + 1] < 0:
            reg_map[y, x + 1] = r_id
            q.append((x + 1, y, r_id))
        if x - 1 >= 0 and walkable[y, x - 1] and reg_map[y, x - 1] < 0:
            reg_map[y, x - 1] = r_id
            q.append((x - 1, y, r_id))
        if y + 1 < gn and walkable[y + 1, x] and reg_map[y + 1, x] < 0:
            reg_map[y + 1, x] = r_id
            q.append((x, y + 1, r_id))
        if y - 1 >= 0 and walkable[y - 1, x] and reg_map[y - 1, x] < 0:
            reg_map[y - 1, x] = r_id
            q.append((x, y - 1, r_id))

    # Map non-walkable resource cells (trees/minerals) to their nearest adjacent walkable region within 3 cells
    res_assign = reg_map.copy()
    rq: deque[Tuple[int, int, int]] = deque()
    # Initialize boundary walkable cells
    walk_b = (reg_map >= 0)
    dil_mask = np.zeros_like(walk_b)
    dil_mask[1:, :] |= reg_map[:-1, :] < 0
    dil_mask[:-1, :] |= reg_map[1:, :] < 0
    dil_mask[:, 1:] |= reg_map[:, :-1] < 0
    dil_mask[:, :-1] |= reg_map[:, 1:] < 0
    by, bx = np.where(walk_b & dil_mask)
    for x, y in zip(bx.tolist(), by.tolist()):
        rq.append((x, y, 0))
    while rq:
        x, y, depth = rq.popleft()
        if depth >= 3:
            continue
        rid = int(res_assign[y, x])
        for nx, ny in ((x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1)):
            if 0 <= nx < gn and 0 <= ny < gn and snap.playable[ny, nx] > 0 and res_assign[ny, nx] < 0:
                res_assign[ny, nx] = rid
                rq.append((nx, ny, depth + 1))

    region_valid = np.zeros(MAX_REGIONS, dtype=bool)
    region_centroids = np.zeros((MAX_REGIONS, 2), dtype=np.float32)
    region_static = np.zeros((MAX_REGIONS, 12), dtype=np.float32)
    region_zombies = np.zeros((MAX_REGIONS, NUM_ZOMBIE_TIERS), dtype=np.float32)
    region_bosses = np.zeros((MAX_REGIONS, 2), dtype=np.float32)

    true_obstacle = (
        (snap.playable == 0)
        | (snap.terrain == TERRAIN_WATER)
        | (snap.terrain == TERRAIN_ABYSS)
        | (snap.objects == OBJ_MOUNTAIN)
        | (snap.objects == OBJ_TREE)
    )

    playable_border = np.zeros((gn, gn), dtype=bool)
    playable_border[1:, :] |= snap.playable[:-1, :] == 0
    playable_border[:-1, :] |= snap.playable[1:, :] == 0
    playable_border[:, 1:] |= snap.playable[:, :-1] == 0
    playable_border[:, :-1] |= snap.playable[:, 1:] == 0

    for r in range(n_reg):
        rmask = reg_map == r
        area = int(np.count_nonzero(rmask))
        if area == 0:
            continue
        region_valid[r] = True
        ys, xs = np.where(rmask)
        cx_mean = float(xs.mean())
        cy_mean = float(ys.mean())
        region_centroids[r] = (cx_mean, cy_mean)

        ext_mask = res_assign == r
        trees = int(np.count_nonzero(ext_mask & (snap.objects == OBJ_TREE)))
        grass = int(np.count_nonzero(rmask & (snap.terrain == TERRAIN_GRASS)))
        stone_cells = int(np.count_nonzero(ext_mask & (snap.objects == OBJ_STONE)))
        iron_cells = int(np.count_nonzero(ext_mask & (snap.objects == OBJ_IRON)))
        gold_cells = int(np.count_nonzero(ext_mask & (snap.objects == OBJ_GOLD)))
        mean_edt = float(edt[rmask].mean())
        open_interior = int(np.count_nonzero(rmask & (edt >= 2.2)))
        housing_cap = max(0.0, open_interior // 7)  # 2x2 house + cross-street corridor allowance
        edge_touch = 1.0 if np.any(rmask & playable_border) else 0.0

        region_static[r, 0] = float(area)
        region_static[r, 1] = float(housing_cap)
        region_static[r, 2] = float(trees)
        region_static[r, 3] = float(grass // 12)  # Effective non-overlapping farm plots
        region_static[r, 4] = float(stone_cells // 4)
        region_static[r, 5] = float(iron_cells // 4)
        region_static[r, 6] = float(gold_cells // 4)
        region_static[r, 10] = mean_edt
        region_static[r, 11] = edge_touch

    # Assign oils, doom villages, bosses, and roaming zombies to nearest region
    def _lookup_region(px: int, py: int) -> int:
        ix = int(np.clip(px, 0, gn - 1))
        iy = int(np.clip(py, 0, gn - 1))
        rid = int(res_assign[iy, ix])
        if rid >= 0:
            return rid
        if n_reg == 0:
            return 0
        dists = np.sum((region_centroids[:n_reg] - np.array([ix, iy], dtype=np.float32)) ** 2, axis=1)
        return int(np.argmin(dists))

    for ox, oy in snap.oil_sources:
        region_static[_lookup_region(int(ox), int(oy)), 7] += 1.0

    for dx_c, dy_c, dtier, dmax in snap.doom_buildings:
        r = _lookup_region(int(dx_c), int(dy_c))
        region_static[r, 8] += float(dtier)
        region_static[r, 9] += float(dmax)

    total_mutants = 0
    total_giants = 0
    for bx, by, bkind in snap.bosses:
        r = _lookup_region(int(bx), int(by))
        if int(bkind) == BOSS_KIND_MUTANT:
            region_bosses[r, 0] += 1.0
            total_mutants += 1
        elif int(bkind) == BOSS_KIND_GIANT:
            region_bosses[r, 1] += 1.0
            total_giants += 1

    if len(snap.zombies) > 0:
        zx = np.clip(snap.zombies[:, 0], 0, gn - 1)
        zy = np.clip(snap.zombies[:, 1], 0, gn - 1)
        zt = np.clip(snap.zombies[:, 2], 0, NUM_ZOMBIE_TIERS - 1)
        z_rids = res_assign[zy, zx]
        valid_z = z_rids >= 0
        np.add.at(region_zombies, (z_rids[valid_z], zt[valid_z]), 1.0)

    # Extract adjacent region interfaces (Chokepoints)
    pair_pixels: Dict[Tuple[int, int], List[Tuple[int, int]]] = {}
    # Horizontal interfaces
    r_left = reg_map[:, :-1]
    r_right = reg_map[:, 1:]
    hy, hx = np.where((r_left >= 0) & (r_right >= 0) & (r_left != r_right))
    for y, x in zip(hy.tolist(), hx.tolist()):
        a, b = int(r_left[y, x]), int(r_right[y, x])
        key = (a, b) if a < b else (b, a)
        pair_pixels.setdefault(key, []).append((x, y))

    # Vertical interfaces
    r_top = reg_map[:-1, :]
    r_bot = reg_map[1:, :]
    vy, vx = np.where((r_top >= 0) & (r_bot >= 0) & (r_top != r_bot))
    for y, x in zip(vy.tolist(), vx.tolist()):
        a, b = int(r_top[y, x]), int(r_bot[y, x])
        key = (a, b) if a < b else (b, a)
        pair_pixels.setdefault(key, []).append((x, y))

    # Sort chokepoints by interface width ascending so narrowest tactical chokepoints always fit in MAX_CHOKEPOINTS
    sorted_pairs = sorted(pair_pixels.items(), key=lambda kv: len(kv[1]))[:MAX_CHOKEPOINTS]
    choke_valid = np.zeros(MAX_CHOKEPOINTS, dtype=bool)
    choke_edges = np.full((MAX_CHOKEPOINTS, 2), -1, dtype=np.int32)
    choke_static = np.zeros((MAX_CHOKEPOINTS, 6), dtype=np.float32)

    adj_graph: Dict[int, List[Tuple[int, float]]] = {i: [] for i in range(n_reg)}

    for cid, ((u, v), pts) in enumerate(sorted_pairs):
        pts_arr = np.asarray(pts, dtype=np.float32)
        cx_c, cy_c = float(pts_arr[:, 0].mean()), float(pts_arr[:, 1].mean())
        # Estimate span width between extreme endpoints of the interface seam
        if len(pts_arr) >= 2:
            span = float(np.linalg.norm(pts_arr.max(axis=0) - pts_arr.min(axis=0)) + 1.0)
            width = min(float(len(pts_arr)), max(1.0, span))
            p_min = pts_arr.min(axis=0).astype(np.int32)
            p_max = pts_arr.max(axis=0).astype(np.int32)
        else:
            width = 1.0
            p_min = pts_arr[0].astype(np.int32)
            p_max = p_min

        # Verify both seam endpoints touch true impassable terrain within 2 cells
        def _near_true_obstacle(pt: np.ndarray) -> bool:
            px, py = int(pt[0]), int(pt[1])
            x0, x1 = max(0, px - 2), min(gn, px + 3)
            y0, y1 = max(0, py - 2), min(gn, py + 3)
            return bool(np.any(true_obstacle[y0:y1, x0:x1]))

        anchored = 1.0 if (_near_true_obstacle(p_min) and _near_true_obstacle(p_max) and width <= 22.0) else 0.0
        vec = region_centroids[v] - region_centroids[u]
        norm = float(np.linalg.norm(vec)) + 1e-6

        choke_valid[cid] = True
        choke_edges[cid] = (u, v)
        choke_static[cid] = (width, cx_c, cy_c, anchored, vec[0] / norm, vec[1] / norm)

        dist_uv = float(np.linalg.norm(vec))
        adj_graph[u].append((v, dist_uv))
        adj_graph[v].append((u, dist_uv))

    # Geodesic region distance from each player's Command Center
    cc_regions = np.full(MAX_PLAYERS, -1, dtype=np.int32)
    cc_coords = np.zeros((MAX_PLAYERS, 2), dtype=np.float32)
    region_cc_hop_dist = np.full((MAX_PLAYERS, MAX_REGIONS), 999.0, dtype=np.float32)

    for cx, cy, slot in snap.command_centers:
        p_idx = int(np.clip(slot - 1, 0, MAX_PLAYERS - 1))
        r_home = _lookup_region(int(cx), int(cy))
        cc_regions[p_idx] = r_home
        cc_coords[p_idx] = (float(cx), float(cy))

        # Dijkstra over region graph
        dists = np.full(MAX_REGIONS, 999.0, dtype=np.float32)
        dists[r_home] = 0.0
        visited = np.zeros(MAX_REGIONS, dtype=bool)
        for _ in range(n_reg):
            cur = -1
            best = 9999.0
            for ri in range(n_reg):
                if not visited[ri] and dists[ri] < best:
                    best = float(dists[ri])
                    cur = ri
            if cur < 0:
                break
            visited[cur] = True
            for nb, w_edge in adj_graph.get(cur, ()):
                nd = best + w_edge
                if nd < dists[nb]:
                    dists[nb] = nd
        region_cc_hop_dist[p_idx] = dists

    meta = np.array(
        [
            float(snap.theme_id),
            float(snap.player_count),
            float(snap.game_mode),
            float(snap.spawn_mode),
            float(snap.balance_preset),
            float(snap.survival_days_to_win),
            float(snap.factor_pop),
            float(snap.factor_duration),
            float(int(np.count_nonzero(region_valid))),
            float(int(np.count_nonzero(choke_valid))),
            float(total_mutants),
            float(total_giants),
        ],
        dtype=np.float32,
    )

    return ExtractedMapGraph(
        meta=meta,
        cc_regions=cc_regions,
        cc_coords=cc_coords,
        region_valid=region_valid,
        region_centroids=region_centroids,
        region_static=region_static,
        region_cc_hop_dist=region_cc_hop_dist,
        region_zombies=region_zombies,
        region_bosses=region_bosses,
        choke_valid=choke_valid,
        choke_edges=choke_edges,
        choke_static=choke_static,
    )


def pack_graphs_to_npz(graphs: Sequence[ExtractedMapGraph], out_npz_path: str | Path) -> Dict[str, Tuple[int, ...]]:
    """Stacks a sequence of ExtractedMapGraph objects into a single compressed `.npz` bundle."""
    out = Path(out_npz_path)
    out.parent.mkdir(parents=True, exist_ok=True)
    arrays = {
        "meta": np.stack([g.meta for g in graphs], axis=0),
        "cc_regions": np.stack([g.cc_regions for g in graphs], axis=0),
        "cc_coords": np.stack([g.cc_coords for g in graphs], axis=0),
        "region_valid": np.stack([g.region_valid for g in graphs], axis=0),
        "region_centroids": np.stack([g.region_centroids for g in graphs], axis=0),
        "region_static": np.stack([g.region_static for g in graphs], axis=0),
        "region_cc_hop_dist": np.stack([g.region_cc_hop_dist for g in graphs], axis=0),
        "region_zombies": np.stack([g.region_zombies for g in graphs], axis=0),
        "region_bosses": np.stack([g.region_bosses for g in graphs], axis=0),
        "choke_valid": np.stack([g.choke_valid for g in graphs], axis=0),
        "choke_edges": np.stack([g.choke_edges for g in graphs], axis=0),
        "choke_static": np.stack([g.choke_static for g in graphs], axis=0),
    }
    np.savez_compressed(out, **arrays)
    return {k: v.shape for k, v in arrays.items()}


def preprocess_raw_maps_dir(raw_dir: str | Path, out_npz_path: str | Path) -> int:
    paths = sorted(Path(raw_dir).glob("*.tabmap.bin"))
    if not paths:
        raise FileNotFoundError(f"No .tabmap.bin files found in {raw_dir}")
    graphs = [extract_map_graph(read_tabmap_bin(p)) for p in paths]
    pack_graphs_to_npz(graphs, out_npz_path)
    return len(graphs)
