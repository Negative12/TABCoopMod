"""Pure-static Day-0 `256x256` Pathfinding Flow-Field Funnel & 8-Sector Outer Strategic Prior.

Approved Day-0 pre-planning observability for Plan B (`NativeEarlyJointUNet` v4+):
- ZERO future wave spoilers: `flow_funnel[4, 48, 48]` is computed purely from static walkable
  terrain shortest paths between each cardinal map boundary (`N, S, W, E`) and the Command Center.
  If a mountain range redirects an East-edge approach through a North-East gap, `flow_funnel[3]`
  highlights THAT exact North-East choke inside the `48x48` patch!
- `outer_prior[32]` summarizes 4 approved Day-0 macro-map priors across 8 radial sectors
  (`0=+x(E), 1=SE, 2=+y(S), 3=SW, 4=-x(W), 5=NW, 6=-y(N), 7=NE`):
    - `[0..7]`   Boss proximity threat (Mutants/Giants — minimap-visible Day 0)
    - `[8..15]`  Village of Doom proximity/size threat
    - `[16..23]` Blurred outer black-fog zombie BTK density prior
    - `[24..31]` Outer static terrain openness & expansion richness (`r in [22, 62]`)
"""

from __future__ import annotations

from collections import deque
from pathlib import Path
from typing import Dict, List, Optional, Tuple
import numpy as np

from .map_schema import (
    OBJ_GOLD,
    OBJ_IRON,
    OBJ_STONE,
    OBJ_TREE,
    TERRAIN_GRASS,
    ZOMBIE_BTK_WEIGHTS,
    TabMapSnapshot,
    read_tabmap_bin,
)
from .placement_dataset import PATCH_HALF, PATCH_SIZE, _crop_with_pad, _sig_from_npz, _sig_from_snap, extract_patches_from_snapshot


FLOW_CHANNELS = 4        # N, S, W, E static pathfinding corridor funnels
OUTER_PRIOR_DIM = 32     # 4 feature groups x 8 radial sectors

# Exact D4 permutation tables matching `BatchNativeEarlySandbox._d4_transform_2d`:
#   if k >= 4: flip(dims=-1)  (x -> -x: swaps W<->E, flips sector s -> (4 - s) % 8)
#   if rot=k%4 > 0: rot90(k=rot, dims=(-2, -1))  (CCW: old E->N, N->W, W->S, S->E; new_sec[s] = old_sec[(s+2)%8])
def _build_d4_tables() -> Tuple[np.ndarray, np.ndarray]:
    # Cardinal order: 0=N(-y), 1=S(+y), 2=W(-x), 3=E(+x)
    # After 1 CCW rot90: new_N=old_E(3), new_S=old_W(2), new_W=old_N(0), new_E=old_S(1)
    # After hflip: new_N=old_N(0), new_S=old_S(1), new_W=old_E(3), new_E=old_W(2)
    dir_perm = np.zeros((8, 4), dtype=np.int64)
    sec_perm = np.zeros((8, 8), dtype=np.int64)
    for k in range(8):
        d = [0, 1, 2, 3]
        s = list(range(8))
        if k >= 4:
            d = [d[0], d[1], d[3], d[2]]
            s = [s[(4 - i) % 8] for i in range(8)]
        for _ in range(k % 4):
            d = [d[3], d[2], d[0], d[1]]
            s = [s[(i + 2) % 8] for i in range(8)]
        dir_perm[k] = d
        sec_perm[k] = s
    return dir_perm, sec_perm


D4_DIR_PERM, D4_SEC_PERM = _build_d4_tables()


def _bfs_grid_2x(walk_fine: np.ndarray, seeds_fine: np.ndarray) -> np.ndarray:
    """Fast connectivity-preserving 2x-coarse multi-source BFS upsampled back to `walk_fine` shape.

    A `2x2` supercell is walkable iff ANY of its 4 fine cells is walkable (preserving narrow 1-tile
    mountain gaps without breaking connectivity). Runs in ~3ms on `256x256` (`128x128` grid) in pure Python!
    """
    h, w = walk_fine.shape
    ch, cw = (h + 1) // 2, (w + 1) // 2
    if h % 2 != 0 or w % 2 != 0:
        wf = np.pad(walk_fine, ((0, ch * 2 - h), (0, cw * 2 - w)), constant_values=False)
        sf = np.pad(seeds_fine, ((0, ch * 2 - h), (0, cw * 2 - w)), constant_values=False)
    else:
        wf, sf = walk_fine, seeds_fine

    walk_c = wf.reshape(ch, 2, cw, 2).any(axis=(1, 3))
    seed_c = sf.reshape(ch, 2, cw, 2).any(axis=(1, 3)) & walk_c

    inf = np.int32(100000)
    dist_c = np.full((ch, cw), inf, dtype=np.int32)
    ys, xs = np.nonzero(seed_c)
    if ys.size == 0:
        return np.full((h, w), np.float32(1e6), dtype=np.float32)

    q: deque[Tuple[int, int]] = deque()
    for y0, x0 in zip(ys.tolist(), xs.tolist()):
        dist_c[y0, x0] = 0
        q.append((y0, x0))

    walk_list = walk_c.tolist()
    dist_list = dist_c.tolist()
    while q:
        y, x = q.popleft()
        nd = dist_list[y][x] + 1
        if y > 0 and walk_list[y - 1][x] and nd < dist_list[y - 1][x]:
            dist_list[y - 1][x] = nd
            q.append((y - 1, x))
        if y + 1 < ch and walk_list[y + 1][x] and nd < dist_list[y + 1][x]:
            dist_list[y + 1][x] = nd
            q.append((y + 1, x))
        if x > 0 and walk_list[y][x - 1] and nd < dist_list[y][x - 1]:
            dist_list[y][x - 1] = nd
            q.append((y, x - 1))
        if x + 1 < cw and walk_list[y][x + 1] and nd < dist_list[y][x + 1]:
            dist_list[y][x + 1] = nd
            q.append((y, x + 1))

    dist_arr = np.asarray(dist_list, dtype=np.float32) * 2.0  # fine-cell units
    up = np.repeat(np.repeat(dist_arr, 2, axis=0), 2, axis=1)[:h, :w]
    return np.where(walk_fine, up, np.float32(1e6))


def compute_static_flow_and_outer_prior(
    snap: TabMapSnapshot,
    cx: int,
    cy: int,
) -> Tuple[np.ndarray, np.ndarray]:
    """Computes pure-static `(flow_funnel [4, 48, 48], outer_prior [32])` for CC at `(cx, cy)`."""
    gn = int(snap.grid_n)
    walk = snap.walkable_mask.copy()
    # Ensure CC 4x4 interior is marked walkable for BFS seeding
    walk[max(0, cy - 2) : min(gn, cy + 3), max(0, cx - 2) : min(gn, cx + 3)] = True

    play_ys, play_xs = np.nonzero(snap.playable > 0)
    if play_ys.size == 0:
        return np.zeros((4, PATCH_SIZE, PATCH_SIZE), dtype=np.float32), np.zeros(OUTER_PRIOR_DIM, dtype=np.float32)

    ymin, ymax = int(play_ys.min()), int(play_ys.max())
    xmin, xmax = int(play_xs.min()), int(play_xs.max())
    rim = 6

    cc_seed = np.zeros((gn, gn), dtype=bool)
    cc_seed[max(0, cy - 1) : min(gn, cy + 2), max(0, cx - 1) : min(gn, cx + 2)] = True
    d_cc = _bfs_grid_2x(walk, cc_seed)

    edge_seeds = []
    # 0=North(-y), 1=South(+y), 2=West(-x), 3=East(+x)
    for e in range(4):
        es = np.zeros((gn, gn), dtype=bool)
        if e == 0:
            es[ymin : min(gn, ymin + rim), xmin : xmax + 1] = True
        elif e == 1:
            es[max(0, ymax - rim + 1) : ymax + 1, xmin : xmax + 1] = True
        elif e == 2:
            es[ymin : ymax + 1, xmin : min(gn, xmin + rim)] = True
        else:
            es[ymin : ymax + 1, max(0, xmax - rim + 1) : xmax + 1] = True
        edge_seeds.append(es & walk)

    walk_48 = _crop_with_pad(walk.astype(np.uint8), cy, cx, PATCH_SIZE, 0) > 0
    d_cc_48 = _crop_with_pad(d_cc, cy, cx, PATCH_SIZE, np.float32(1e6))

    flow_funnel = np.zeros((4, PATCH_SIZE, PATCH_SIZE), dtype=np.float32)
    for e in range(4):
        d_e = _bfs_grid_2x(walk, edge_seeds[e])
        L_e = float(d_e[cy, cx])
        if L_e >= 5e4:
            continue
        d_e_48 = _crop_with_pad(d_e, cy, cx, PATCH_SIZE, np.float32(1e6))
        slack = np.maximum(0.0, (d_e_48 + d_cc_48) - L_e)
        # Exponential shortest-path corridor heat (1.0 on exact shortest path, ~0.13 at 12-tile detour)
        heat = np.exp(-slack / 6.0).astype(np.float32)
        flow_funnel[e] = np.where(walk_48 & (d_e_48 < 5e4) & (d_cc_48 < 5e4), heat, np.float32(0.0))

    # --- 8-Sector Outer Strategic Prior [32] ---
    outer_prior = np.zeros(OUTER_PRIOR_DIM, dtype=np.float32)

    # Group 0 [0..7]: Boss proximity threat (Mutant=1.0, Giant=2.0; minimap-visible Day 0)
    if len(snap.bosses) > 0:
        dx = snap.bosses[:, 0].astype(np.float32) - float(cx)
        dy = snap.bosses[:, 1].astype(np.float32) - float(cy)
        rr = np.hypot(dx, dy)
        m = (rr >= 14.0) & (rr <= 115.0)
        if np.any(m):
            sec = (np.floor((np.arctan2(dy[m], dx[m]) + np.pi / 8.0) / (np.pi / 4.0)).astype(np.int32)) % 8
            w = np.where(snap.bosses[m, 2] == 2, 2.0, 1.0).astype(np.float32) * np.exp(-np.maximum(0.0, rr[m] - 20.0) / 38.0)
            np.add.at(outer_prior[0:8], sec, w)
    outer_prior[0:8] = np.tanh(outer_prior[0:8] / 1.8)

    # Group 1 [8..15]: Village of Doom proximity/size threat
    if len(snap.doom_buildings) > 0:
        dx = snap.doom_buildings[:, 0].astype(np.float32) - float(cx)
        dy = snap.doom_buildings[:, 1].astype(np.float32) - float(cy)
        rr = np.hypot(dx, dy)
        m = (rr >= 14.0) & (rr <= 115.0)
        if np.any(m):
            sec = (np.floor((np.arctan2(dy[m], dx[m]) + np.pi / 8.0) / (np.pi / 4.0)).astype(np.int32)) % 8
            tier_w = np.clip(snap.doom_buildings[m, 2].astype(np.float32) + 1.0, 1.0, 4.0) * 0.5
            w = tier_w * np.exp(-np.maximum(0.0, rr[m] - 20.0) / 38.0)
            np.add.at(outer_prior[8:16], sec, w)
    outer_prior[8:16] = np.tanh(outer_prior[8:16] / 4.0)

    # Group 2 [16..23]: Blurred outer black-fog zombie BTK density prior
    if len(snap.zombies) > 0:
        dx = snap.zombies[:, 0].astype(np.float32) - float(cx)
        dy = snap.zombies[:, 1].astype(np.float32) - float(cy)
        rr = np.hypot(dx, dy)
        m = (rr >= 20.0) & (rr <= 90.0)
        if np.any(m):
            sec = (np.floor((np.arctan2(dy[m], dx[m]) + np.pi / 8.0) / (np.pi / 4.0)).astype(np.int32)) % 8
            bw = ZOMBIE_BTK_WEIGHTS[np.clip(snap.zombies[m, 2], 0, len(ZOMBIE_BTK_WEIGHTS) - 1)]
            w = bw * np.exp(-np.maximum(0.0, rr[m] - 20.0) / 38.0)
            np.add.at(outer_prior[16:24], sec, w)
    outer_prior[16:24] = np.tanh(outer_prior[16:24] / 180.0)

    # Group 3 [24..31]: Outer static terrain expansion openness & resource richness (r in [22, 62])
    r_max = 64
    y0_b, y1_b = max(0, cy - r_max), min(gn, cy + r_max + 1)
    x0_b, x1_b = max(0, cx - r_max), min(gn, cx + r_max + 1)
    yy_b, xx_b = np.mgrid[y0_b:y1_b, x0_b:x1_b]
    dx_b = (xx_b - cx).astype(np.float32)
    dy_b = (yy_b - cy).astype(np.float32)
    rr_b = np.hypot(dx_b, dy_b)
    ring = (rr_b >= 22.0) & (rr_b <= 62.0)
    if np.any(ring):
        sec_b = (np.floor((np.arctan2(dy_b[ring], dx_b[ring]) + np.pi / 8.0) / (np.pi / 4.0)).astype(np.int32)) % 8
        sub_w = walk[y0_b:y1_b, x0_b:x1_b][ring].astype(np.float32)
        sub_g = (snap.terrain[y0_b:y1_b, x0_b:x1_b][ring] == TERRAIN_GRASS).astype(np.float32)
        sub_o = snap.objects[y0_b:y1_b, x0_b:x1_b][ring]
        sub_t = (sub_o == OBJ_TREE).astype(np.float32)
        sub_m = ((sub_o == OBJ_STONE) | (sub_o == OBJ_IRON) | (sub_o == OBJ_GOLD)).astype(np.float32)
        rich_val = sub_w * 0.55 + (sub_w * sub_g) * 0.90 + sub_t * 0.65 + sub_m * 1.50
        cnt = np.zeros(8, dtype=np.float32)
        tot = np.zeros(8, dtype=np.float32)
        np.add.at(cnt, sec_b, 1.0)
        np.add.at(tot, sec_b, rich_val)
        outer_prior[24:32] = np.clip(tot / np.maximum(1.0, cnt), 0.0, 1.0)

    return flow_funnel.astype(np.float32), outer_prior.astype(np.float32)


def build_native_early_v4_corpus(
    real_maps_dir: str | Path,
    ref_test_graphs_npz: str | Path,
    out_train_npz: str | Path,
    out_test_npz: str | Path,
) -> Dict[str, int]:
    """Builds compact CC-only `v4` `.npz` files with `flow_funnel [N,4,48,48]` & `outer_prior [N,32]`."""
    from collections import Counter

    te = np.load(ref_test_graphs_npz)
    te_cnt = Counter(_sig_from_npz(m, c) for m, c in zip(te["meta"], te["cc_coords"]))
    paths = sorted(Path(real_maps_dir).glob("*.tabmap.bin"))
    if not paths:
        raise FileNotFoundError(f"No .tabmap.bin files found in {real_maps_dir}")

    tr_rows: List[Dict[str, np.ndarray | int]] = []
    te_rows: List[Dict[str, np.ndarray | int]] = []
    for idx, p in enumerate(paths):
        snap = read_tabmap_bin(p)
        sg = _sig_from_snap(snap)
        is_test = te_cnt[sg] > 0
        if is_test:
            te_cnt[sg] -= 1
        patches = extract_patches_from_snapshot(snap, map_idx=idx, expansions_per_cc=0)
        for p0 in patches:
            x0, y0 = int(p0["origin_xy"][0]), int(p0["origin_xy"][1])
            cx, cy = x0 + PATCH_HALF, y0 + PATCH_HALF
            ff, op = compute_static_flow_and_outer_prior(snap, cx, cy)
            p0["flow_funnel"] = ff.astype(np.float16)
            p0["outer_prior"] = op.astype(np.float16)
            (te_rows if is_test else tr_rows).append(p0)

    def _save(rows: List[Dict[str, np.ndarray | int]], path: str | Path) -> None:
        out = Path(path)
        out.parent.mkdir(parents=True, exist_ok=True)
        arrays = {
            "terrain": np.stack([r["terrain"] for r in rows], axis=0).astype(np.uint8),
            "objects": np.stack([r["objects"] for r in rows], axis=0).astype(np.uint8),
            "playable": np.stack([r["playable"] for r in rows], axis=0).astype(np.uint8),
            "oil": np.stack([r["oil"] for r in rows], axis=0).astype(np.uint8),
            "zombie_heat": np.stack([r["zombie_heat"] for r in rows], axis=0).astype(np.float16),
            "choke_band": np.stack([r["choke_band"] for r in rows], axis=0).astype(np.float16),
            "outer_dir": np.stack([r["outer_dir"] for r in rows], axis=0).astype(np.float16),
            "flow_funnel": np.stack([r["flow_funnel"] for r in rows], axis=0).astype(np.float16),
            "outer_prior": np.stack([r["outer_prior"] for r in rows], axis=0).astype(np.float16),
            "has_cc": np.array([r["has_cc"] for r in rows], dtype=np.uint8),
            "theme_id": np.array([r["theme_id"] for r in rows], dtype=np.uint8),
            "map_idx": np.array([r["map_idx"] for r in rows], dtype=np.int32),
            "cc_index": np.array([r.get("cc_index", 0) for r in rows], dtype=np.int16),
            "origin_xy": np.stack([r["origin_xy"] for r in rows], axis=0).astype(np.int16),
        }
        np.savez_compressed(out, **arrays)

    _save(tr_rows, out_train_npz)
    _save(te_rows, out_test_npz)
    return {
        "total_maps": len(paths),
        "train_cc_patches": len(tr_rows),
        "test_cc_patches": len(te_rows),
        "unmatched_test_sigs": int(sum(te_cnt.values())),
    }


if __name__ == "__main__":
    import json
    import time

    root = Path(__file__).resolve().parents[1]
    t0 = time.perf_counter()
    info = build_native_early_v4_corpus(
        root / "data" / "real_maps",
        root / "data" / "real_test_graphs.npz",
        root / "data" / "native_early_v4_train.npz",
        root / "data" / "native_early_v4_test.npz",
    )
    info["elapsed_sec"] = round(time.perf_counter() - t0, 2)
    print(json.dumps(info, indent=2))
