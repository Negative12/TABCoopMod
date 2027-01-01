"""Builds and caches `48x48` real-map terrain/resource/threat/choke patches from `.tabmap.bin`.

Strictly preserves the exact 191 train / 48 held-out test map split from
`ai_trainer/data/real_test_graphs.npz` (zero map leakage across macro and spatial models).
Uses pure NumPy (no SciPy dependency) with algorithms identical to C# `ai_local_grid_48`.
"""

from __future__ import annotations

from collections import Counter
from pathlib import Path
from typing import Dict, List, Optional, Tuple
import numpy as np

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
    ZOMBIE_BTK_WEIGHTS,
    TabMapSnapshot,
    read_tabmap_bin,
)

PATCH_SIZE = 48
PATCH_HALF = PATCH_SIZE // 2


def chamfer_obstacle_dist(blocked: np.ndarray) -> np.ndarray:
    """Fast 2-pass Chamfer 3-4 Euclidean distance transform to nearest `blocked == True` cell.

    Exact counterpart to the C# loop in `ControlServer.AiLocalGrid48Tool` (~0.05 ms on 48x48).
    """
    h, w = blocked.shape
    inf = np.float32(999.0)
    d = np.where(blocked, np.float32(0.0), inf)
    # Forward pass
    for y in range(h):
        row = d[y]
        for x in range(w):
            v = row[x]
            if v == 0.0:
                continue
            if x > 0 and row[x - 1] + 1.0 < v:
                v = row[x - 1] + 1.0
            if y > 0:
                prow = d[y - 1]
                if prow[x] + 1.0 < v:
                    v = prow[x] + 1.0
                if x > 0 and prow[x - 1] + 1.3333 < v:
                    v = prow[x - 1] + 1.3333
                if x + 1 < w and prow[x + 1] + 1.3333 < v:
                    v = prow[x + 1] + 1.3333
            row[x] = v
    # Backward pass
    for y in range(h - 1, -1, -1):
        row = d[y]
        for x in range(w - 1, -1, -1):
            v = row[x]
            if v == 0.0:
                continue
            if x + 1 < w and row[x + 1] + 1.0 < v:
                v = row[x + 1] + 1.0
            if y + 1 < h:
                nrow = d[y + 1]
                if nrow[x] + 1.0 < v:
                    v = nrow[x] + 1.0
                if x > 0 and nrow[x - 1] + 1.3333 < v:
                    v = nrow[x - 1] + 1.3333
                if x + 1 < w and nrow[x + 1] + 1.3333 < v:
                    v = nrow[x + 1] + 1.3333
            row[x] = v
    return d


def _separable_blur(arr: np.ndarray, kernel: np.ndarray) -> np.ndarray:
    """Separable 2D convolution with replicate edge padding (pure NumPy)."""
    r = len(kernel) // 2
    p1 = np.pad(arr, ((0, 0), (r, r)), mode="edge")
    tmp = np.zeros_like(arr, dtype=np.float32)
    for k, kv in enumerate(kernel):
        tmp += kv * p1[:, k : k + arr.shape[1]]
    p2 = np.pad(tmp, ((r, r), (0, 0)), mode="edge")
    out = np.zeros_like(arr, dtype=np.float32)
    for k, kv in enumerate(kernel):
        out += kv * p2[k : k + arr.shape[0], :]
    return out


_GAUSS_9 = np.array([0.0285, 0.0672, 0.1240, 0.1790, 0.2026, 0.1790, 0.1240, 0.0672, 0.0285], dtype=np.float32)
_GAUSS_5 = np.array([0.0625, 0.25, 0.375, 0.25, 0.0625], dtype=np.float32)


def compute_choke_band(
    blocked_pad: np.ndarray,
    zombie_heat: np.ndarray,
    center_yx: Optional[Tuple[float, float]] = None,
) -> np.ndarray:
    """Detects natural two-sided narrow-pass chokepoint bands inside the center `48x48` crop.

    `blocked_pad`: `[58, 58]` bool (padded by 5 cells on each side around the `48x48` patch).
    `center_yx`: optional `(cy, cx)` in local `48x48` coordinates (defaults to patch center
    `(23.5, 23.5)`). Live off-center probes near the CC must pass the true local CC position
    so the `r in [9.5, 22.5]` ring never falls onto the CC core.
    Returns `band`: `[48, 48]` float32 in `[0, 1]`.
    """
    pad = 5
    h_p, w_p = blocked_pad.shape
    assert h_p == PATCH_SIZE + 2 * pad and w_p == PATCH_SIZE + 2 * pad

    # 4 axis pairs: H, V, diag1, diag2 — check if an obstacle lies within 1..5 cells on BOTH sides
    pinch = np.zeros((PATCH_SIZE, PATCH_SIZE), dtype=np.float32)
    center_walk = ~blocked_pad[pad : pad + PATCH_SIZE, pad : pad + PATCH_SIZE]
    axes = ((1, 0), (0, 1), (1, 1), (1, -1))
    for dy, dx in axes:
        hit_pos = np.full((PATCH_SIZE, PATCH_SIZE), 99, dtype=np.int32)
        hit_neg = np.full((PATCH_SIZE, PATCH_SIZE), 99, dtype=np.int32)
        for k in range(1, pad + 1):
            sp = blocked_pad[pad + dy * k : pad + dy * k + PATCH_SIZE, pad + dx * k : pad + dx * k + PATCH_SIZE]
            sn = blocked_pad[pad - dy * k : pad - dy * k + PATCH_SIZE, pad - dx * k : pad - dx * k + PATCH_SIZE]
            hit_pos = np.where((hit_pos == 99) & sp, k, hit_pos)
            hit_neg = np.where((hit_neg == 99) & sn, k, hit_neg)
        span = hit_pos + hit_neg
        # True narrow choke: obstacles on both sides with total gap <= 9 cells
        is_pinch = center_walk & (hit_pos <= pad) & (hit_neg <= pad) & (span <= 9)
        score = np.where(is_pinch, np.clip((10.0 - span) / 8.0, 0.25, 1.0), 0.0).astype(np.float32)
        pinch = np.maximum(pinch, score)

    cy_c, cx_c = center_yx if center_yx is not None else (PATCH_HALF - 0.5, PATCH_HALF - 0.5)
    yy, xx = np.mgrid[0:PATCH_SIZE, 0:PATCH_SIZE]
    rr = np.hypot(xx - cx_c, yy - cy_c)
    ring_mask = (rr >= 9.5) & (rr <= 22.5)
    pinch = pinch * ring_mask.astype(np.float32)
    band = _separable_blur(pinch, _GAUSS_5)
    bmax = float(band.max())
    if bmax > 0.05:
        band = np.clip(band / max(0.35, bmax), 0.0, 1.0) * center_walk.astype(np.float32)

    # On wide-open plains maps (e.g. FA) with few/no narrow pinches, provide a light outer defense arc
    # around r=17..19 weighted toward directions carrying higher zombie threat.
    if float((band > 0.35).sum()) < 24:
        outer_arc = np.exp(-0.5 * ((rr - 18.0) / 1.4) ** 2).astype(np.float32)
        threat_bias = 0.45 + 0.55 * _separable_blur(zombie_heat, _GAUSS_9)
        band = np.maximum(band, outer_arc * threat_bias * center_walk.astype(np.float32) * 0.65)

    return np.clip(band, 0.0, 1.0).astype(np.float32)


def _crop_with_pad(arr: np.ndarray, cy: int, cx: int, size: int, fill_value: int | float) -> np.ndarray:
    """Safely extracts a square `[size, size]` window centered at `(cy, cx)` with constant padding."""
    half = size // 2
    y0, x0 = cy - half, cx - half
    h, w = arr.shape
    out = np.full((size, size), fill_value, dtype=arr.dtype)
    sy0, sx0 = max(0, y0), max(0, x0)
    sy1, sx1 = min(h, y0 + size), min(w, x0 + size)
    if sy1 > sy0 and sx1 > sx0:
        out[sy0 - y0 : sy1 - y0, sx0 - x0 : sx1 - x0] = arr[sy0:sy1, sx0:sx1]
    return out


def _extract_single_patch(
    snap: TabMapSnapshot,
    full_heat: np.ndarray,
    full_blocked_choke: np.ndarray,
    cx: int,
    cy: int,
    has_cc: bool,
    map_idx: int,
    cc_index: int = 0,
    blueprint: Optional[object] = None,
) -> Dict[str, np.ndarray | int]:
    terrain = _crop_with_pad(snap.terrain, cy, cx, PATCH_SIZE, TERRAIN_ABYSS).astype(np.uint8)
    objects = _crop_with_pad(snap.objects, cy, cx, PATCH_SIZE, OBJ_MOUNTAIN).astype(np.uint8)
    playable = _crop_with_pad(snap.playable, cy, cx, PATCH_SIZE, 0).astype(np.uint8)

    oil = np.zeros((PATCH_SIZE, PATCH_SIZE), dtype=np.uint8)
    if len(snap.oil_sources) > 0:
        ox = snap.oil_sources[:, 0] - (cx - PATCH_HALF)
        oy = snap.oil_sources[:, 1] - (cy - PATCH_HALF)
        ok = (ox >= 0) & (ox < PATCH_SIZE) & (oy >= 0) & (oy < PATCH_SIZE)
        oil[oy[ok], ox[ok]] = 1

    # Smooth zombie BTK heat in a padded 64x64 window + exact 1:1 single-zombie WatchRange frontier `z_spot`
    # matching `live_placement_controller.py:1066-1075` so 1-2 leading Walkers/Runners at r=12..22c are NOT
    # attenuated 30x-42x under `_GAUSS_9 / 1.8` between offline training patches and live gameplay!
    raw_h = _crop_with_pad(full_heat, cy, cx, PATCH_SIZE + 16, 0.0).astype(np.float32)
    z_dens = np.tanh(_separable_blur(raw_h, _GAUSS_9)[8 : 8 + PATCH_SIZE, 8 : 8 + PATCH_SIZE] / 1.8).astype(np.float32)
    x0 = int(cx - PATCH_HALF)
    y0 = int(cy - PATCH_HALF)
    z_spot = np.zeros((PATCH_SIZE, PATCH_SIZE), dtype=np.float32)
    yy_s, xx_s = np.mgrid[0:PATCH_SIZE, 0:PATCH_SIZE]
    xx_sf = xx_s.astype(np.float32)
    yy_sf = yy_s.astype(np.float32)
    if len(snap.zombies) > 0:
        zx_l = snap.zombies[:, 0].astype(np.float32) - float(x0)
        zy_l = snap.zombies[:, 1].astype(np.float32) - float(y0)
        zt_l = snap.zombies[:, 2]
        m_z = (zx_l >= -11.0) & (zx_l <= PATCH_SIZE + 11.0) & (zy_l >= -11.0) & (zy_l <= PATCH_SIZE + 11.0)
        if np.any(m_z):
            zxf, zyf, ztf = zx_l[m_z], zy_l[m_z], zt_l[m_z]
            # Vectorized chunked distance-to-nearest Walker (zt==0) and Runner/Special (zt>=1)
            w_m = ztf == 0
            r_m = ztf >= 1
            if np.any(w_m):
                d_w = np.full((PATCH_SIZE, PATCH_SIZE), 99.0, dtype=np.float32)
                wx_a, wy_a = zxf[w_m], zyf[w_m]
                for i0 in range(0, len(wx_a), 64):
                    dd = np.hypot(xx_sf[None, :, :] - wx_a[i0 : i0 + 64, None, None], yy_sf[None, :, :] - wy_a[i0 : i0 + 64, None, None])
                    d_w = np.minimum(d_w, dd.min(axis=0))
                z_spot = np.maximum(z_spot, np.clip((7.5 - d_w) / 5.0, 0.0, 1.0) * 0.85)
            if np.any(r_m):
                d_r = np.full((PATCH_SIZE, PATCH_SIZE), 99.0, dtype=np.float32)
                rx_a, ry_a = zxf[r_m], zyf[r_m]
                for i0 in range(0, len(rx_a), 64):
                    dd = np.hypot(xx_sf[None, :, :] - rx_a[i0 : i0 + 64, None, None], yy_sf[None, :, :] - ry_a[i0 : i0 + 64, None, None])
                    d_r = np.minimum(d_r, dd.min(axis=0))
                z_spot = np.maximum(z_spot, np.clip((10.0 - d_r) / 6.5, 0.0, 1.0) * 0.95)
    for extra_pts in (snap.bosses, snap.doom_buildings):
        if len(extra_pts) > 0:
            ex_l = extra_pts[:, 0].astype(np.float32) - float(x0)
            ey_l = extra_pts[:, 1].astype(np.float32) - float(y0)
            m_e = (ex_l >= -11.0) & (ex_l <= PATCH_SIZE + 11.0) & (ey_l >= -11.0) & (ey_l <= PATCH_SIZE + 11.0)
            if np.any(m_e):
                dd = np.hypot(xx_sf[None, :, :] - ex_l[m_e, None, None], yy_sf[None, :, :] - ey_l[m_e, None, None]).min(axis=0)
                z_spot = np.maximum(z_spot, np.clip((10.0 - dd) / 6.5, 0.0, 1.0) * 0.95)
    z_heat = np.maximum(z_dens, z_spot).astype(np.float32)

    blk_pad = _crop_with_pad(full_blocked_choke, cy, cx, PATCH_SIZE + 10, 1) > 0
    choke_band = compute_choke_band(blk_pad, z_heat)

    # 8-direction outer-window threat summary (r in [24, 68], sector 0 = +x, +45 deg = +x/+y)
    outer_dir = np.zeros(8, dtype=np.float32)
    if len(snap.zombies) > 0:
        dx = snap.zombies[:, 0].astype(np.float32) - float(cx)
        dy = snap.zombies[:, 1].astype(np.float32) - float(cy)
        rr = np.hypot(dx, dy)
        m = (rr >= 22.0) & (rr <= 68.0)
        if np.any(m):
            ang = np.arctan2(dy[m], dx[m])
            sec = (np.floor((ang + np.pi / 8.0) / (np.pi / 4.0)).astype(np.int32)) % 8
            w = ZOMBIE_BTK_WEIGHTS[np.clip(snap.zombies[m, 2], 0, len(ZOMBIE_BTK_WEIGHTS) - 1)]
            np.add.at(outer_dir, sec, w)
    if len(snap.bosses) > 0:
        dx = snap.bosses[:, 0].astype(np.float32) - float(cx)
        dy = snap.bosses[:, 1].astype(np.float32) - float(cy)
        rr = np.hypot(dx, dy)
        m = (rr >= 20.0) & (rr <= 76.0)
        if np.any(m):
            ang = np.arctan2(dy[m], dx[m])
            sec = (np.floor((ang + np.pi / 8.0) / (np.pi / 4.0)).astype(np.int32)) % 8
            w = np.where(snap.bosses[m, 2] == 2, 180.0, 90.0).astype(np.float32)
            np.add.at(outer_dir, sec, w)
    outer_dir = np.tanh(outer_dir / 180.0).astype(np.float16)

    out_d: Dict[str, np.ndarray | int] = {
        "terrain": terrain,
        "objects": objects,
        "playable": playable,
        "oil": oil,
        "zombie_heat": z_heat.astype(np.float16),
        "choke_band": choke_band.astype(np.float16),
        "outer_dir": outer_dir,
        "has_cc": 1 if has_cc else 0,
        "theme_id": int(snap.theme_id),
        "map_idx": int(map_idx),
        "cc_index": int(cc_index),
        "origin_xy": np.array([x0, y0], dtype=np.int16),
    }
    if blueprint is not None:
        out_d["blueprint"] = blueprint.rasterize_patch_channels(x0, y0, size=PATCH_SIZE).astype(np.float16)  # type: ignore[attr-defined]
    return out_d


def extract_patches_from_snapshot(
    snap: TabMapSnapshot,
    map_idx: int = 0,
    expansions_per_cc: int = 2,
    seed: int = 20261216,
    blueprints_by_cc: Optional[Dict[int, object]] = None,
    include_city_hub_patches: bool = False,
) -> List[Dict[str, np.ndarray | int]]:
    """Extracts CC-centered and optional expansion-pocket `48x48` patches from one `TabMapSnapshot`."""
    gn = int(snap.grid_n)
    full_heat = np.zeros((gn, gn), dtype=np.float32)
    if len(snap.zombies) > 0:
        zx = np.clip(snap.zombies[:, 0], 0, gn - 1)
        zy = np.clip(snap.zombies[:, 1], 0, gn - 1)
        zw = ZOMBIE_BTK_WEIGHTS[np.clip(snap.zombies[:, 2], 0, len(ZOMBIE_BTK_WEIGHTS) - 1)]
        np.add.at(full_heat, (zy, zx), zw)
    if len(snap.bosses) > 0:
        bx = np.clip(snap.bosses[:, 0], 0, gn - 1)
        by = np.clip(snap.bosses[:, 1], 0, gn - 1)
        bw = np.where(snap.bosses[:, 2] == 2, 150.0, 65.0).astype(np.float32)
        np.add.at(full_heat, (by, bx), bw)
    if len(snap.doom_buildings) > 0:
        dx = np.clip(snap.doom_buildings[:, 0], 0, gn - 1)
        dy = np.clip(snap.doom_buildings[:, 1], 0, gn - 1)
        np.add.at(full_heat, (dy, dx), 45.0)

    bad_t = (
        (snap.terrain == TERRAIN_WATER)
        | (snap.terrain == TERRAIN_SKY)
        | (snap.terrain == TERRAIN_ABYSS)
        | (snap.terrain == TERRAIN_NONE)
    )
    bad_o = (
        (snap.objects == OBJ_MOUNTAIN)
        | (snap.objects == OBJ_TREE)
        | (snap.objects == OBJ_GOLD)
        | (snap.objects == OBJ_STONE)
        | (snap.objects == OBJ_IRON)
    )
    full_blocked_choke = ((snap.playable == 0) | bad_t | bad_o).astype(np.uint8)
    walk = full_blocked_choke == 0

    rng = np.random.default_rng(seed + map_idx * 997)
    patches: List[Dict[str, np.ndarray | int]] = []
    ccs = snap.command_centers if len(snap.command_centers) > 0 else np.array([[gn // 2, gn // 2, 0]], dtype=np.int32)

    for ci in range(len(ccs)):
        ccx, ccy = int(ccs[ci, 0]), int(ccs[ci, 1])
        bp = blueprints_by_cc.get(ci) if blueprints_by_cc is not None else None
        patches.append(_extract_single_patch(snap, full_heat, full_blocked_choke, ccx, ccy, True, map_idx, cc_index=ci, blueprint=bp))

        # Optionally add 1 full-city-centered patch on T1 (and T2 on train) so the entire r=13 M∩B
        # circle fits cleanly inside 48x48 without clipping the far half of the city!
        if include_city_hub_patches and bp is not None:
            hubs = getattr(bp, "city_hubs", ())
            max_h_patches = 2 if expansions_per_cc >= 2 else 1
            for ch in hubs[:max_h_patches]:
                mx, my = ch.market_xy
                hx_c = int(np.clip(round(0.5 * (mx + ch.bank_xy[0])), PATCH_HALF + 6, gn - PATCH_HALF - 6))
                hy_c = int(np.clip(round(0.5 * (my + ch.bank_xy[1])), PATCH_HALF + 6, gn - PATCH_HALF - 6))
                patches.append(_extract_single_patch(snap, full_heat, full_blocked_choke, hx_c, hy_c, False, map_idx, cc_index=ci, blueprint=bp))

        if expansions_per_cc > 0:
            added = 0
            base_ang = float(rng.uniform(0.0, 2.0 * np.pi))
            for attempt in range(12):
                if added >= expansions_per_cc:
                    break
                ang = base_ang + attempt * (2.0 * np.pi / 6.0) + float(rng.uniform(-0.25, 0.25))
                dist = float(rng.uniform(30.0, 52.0))
                ex = int(np.clip(round(ccx + np.cos(ang) * dist), PATCH_HALF + 8, gn - PATCH_HALF - 8))
                ey = int(np.clip(round(ccy + np.sin(ang) * dist), PATCH_HALF + 8, gn - PATCH_HALF - 8))
                if not walk[ey - 2 : ey + 3, ex - 2 : ex + 3].all():
                    continue
                sub_w = walk[ey - PATCH_HALF : ey + PATCH_HALF, ex - PATCH_HALF : ex + PATCH_HALF]
                if float(sub_w.mean()) < 0.42:
                    continue
                sub_t = snap.terrain[ey - PATCH_HALF : ey + PATCH_HALF, ex - PATCH_HALF : ex + PATCH_HALF]
                sub_o = snap.objects[ey - PATCH_HALF : ey + PATCH_HALF, ex - PATCH_HALF : ex + PATCH_HALF]
                rich = float(((sub_t == TERRAIN_GRASS) & sub_w).mean()) + float((sub_o >= OBJ_TREE).mean())
                if rich < 0.08:
                    continue
                patches.append(_extract_single_patch(snap, full_heat, full_blocked_choke, ex, ey, False, map_idx, cc_index=ci, blueprint=bp))
                added += 1

    return patches


def pack_patches_to_npz(patches: List[Dict[str, np.ndarray | int]], out_path: str | Path) -> Dict[str, Tuple[int, ...]]:
    out = Path(out_path)
    out.parent.mkdir(parents=True, exist_ok=True)
    arrays = {
        "terrain": np.stack([p["terrain"] for p in patches], axis=0).astype(np.uint8),
        "objects": np.stack([p["objects"] for p in patches], axis=0).astype(np.uint8),
        "playable": np.stack([p["playable"] for p in patches], axis=0).astype(np.uint8),
        "oil": np.stack([p["oil"] for p in patches], axis=0).astype(np.uint8),
        "zombie_heat": np.stack([p["zombie_heat"] for p in patches], axis=0).astype(np.float16),
        "choke_band": np.stack([p["choke_band"] for p in patches], axis=0).astype(np.float16),
        "outer_dir": np.stack([p["outer_dir"] for p in patches], axis=0).astype(np.float16),
        "has_cc": np.array([p["has_cc"] for p in patches], dtype=np.uint8),
        "theme_id": np.array([p["theme_id"] for p in patches], dtype=np.uint8),
        "map_idx": np.array([p["map_idx"] for p in patches], dtype=np.int32),
        "cc_index": np.array([p.get("cc_index", 0) for p in patches], dtype=np.int16),
        "origin_xy": np.stack([p.get("origin_xy", np.array([0, 0], dtype=np.int16)) for p in patches], axis=0).astype(np.int16),
    }
    if patches and "blueprint" in patches[0]:
        arrays["blueprint"] = np.stack([p["blueprint"] for p in patches], axis=0).astype(np.float16)
    np.savez_compressed(out, **arrays)
    return {k: v.shape for k, v in arrays.items()}


def _sig_from_npz(meta_row: np.ndarray, cc_coords_row: np.ndarray) -> Tuple:
    return (
        int(meta_row[0]),
        int(meta_row[1]),
        int(meta_row[2]),
        int(meta_row[3]),
        int(meta_row[4]),
        int(meta_row[5]),
        round(float(meta_row[6]), 2),
        round(float(meta_row[7]), 2),
        int(round(float(cc_coords_row[0, 0]))),
        int(round(float(cc_coords_row[0, 1]))),
        int(meta_row[10]),
        int(meta_row[11]),
    )


def _sig_from_snap(snap: TabMapSnapshot) -> Tuple:
    mut = int(np.sum(snap.bosses[:, 2] == 1)) if len(snap.bosses) > 0 else 0
    gia = int(np.sum(snap.bosses[:, 2] == 2)) if len(snap.bosses) > 0 else 0
    cc0x = int(snap.command_centers[0, 0]) if len(snap.command_centers) > 0 else 0
    cc0y = int(snap.command_centers[0, 1]) if len(snap.command_centers) > 0 else 0
    return (
        int(snap.theme_id),
        int(snap.player_count),
        int(snap.game_mode),
        int(snap.spawn_mode),
        int(snap.balance_preset),
        int(snap.survival_days_to_win),
        round(float(snap.factor_pop), 2),
        round(float(snap.factor_duration), 2),
        cc0x,
        cc0y,
        mut,
        gia,
    )


def build_real_patch_corpus(
    real_maps_dir: str | Path,
    ref_test_graphs_npz: str | Path,
    out_train_npz: str | Path,
    out_test_npz: str | Path,
    train_expansions_per_cc: int = 2,
    test_expansions_per_cc: int = 1,
    blueprints_npz: Optional[str | Path] = None,
    include_city_hub_patches: bool = False,
) -> Dict[str, int]:
    """Splits the 239 real `.tabmap.bin` files strictly matching `real_test_graphs.npz` (191/48)."""
    te = np.load(ref_test_graphs_npz)
    te_cnt = Counter(_sig_from_npz(m, c) for m, c in zip(te["meta"], te["cc_coords"]))
    paths = sorted(Path(real_maps_dir).glob("*.tabmap.bin"))
    if not paths:
        raise FileNotFoundError(f"No .tabmap.bin files found in {real_maps_dir}")

    bp_data = None
    bp_lookup = None
    if blueprints_npz is not None and Path(blueprints_npz).exists():
        from .oracle_blueprint import build_blueprint_lookup, load_blueprint_at
        bp_data = dict(np.load(blueprints_npz, allow_pickle=False))
        bp_lookup = build_blueprint_lookup(bp_data)

    train_patches: List[Dict[str, np.ndarray | int]] = []
    test_patches: List[Dict[str, np.ndarray | int]] = []
    n_train_maps = 0
    n_test_maps = 0

    for idx, p in enumerate(paths):
        snap = read_tabmap_bin(p)
        sg = _sig_from_snap(snap)
        is_test = te_cnt[sg] > 0
        bp_map: Optional[Dict[int, object]] = None
        if bp_data is not None and bp_lookup is not None:
            from .oracle_blueprint import load_blueprint_at
            n_ccs = max(1, len(snap.command_centers))
            bp_map = {}
            for ci in range(n_ccs):
                row = bp_lookup.get((idx, ci))
                if row is not None:
                    bp_map[ci] = load_blueprint_at(bp_data, row)
        if is_test:
            te_cnt[sg] -= 1
            n_test_maps += 1
            test_patches.extend(
                extract_patches_from_snapshot(
                    snap, map_idx=idx, expansions_per_cc=test_expansions_per_cc,
                    blueprints_by_cc=bp_map, include_city_hub_patches=include_city_hub_patches,
                )
            )
        else:
            n_train_maps += 1
            train_patches.extend(
                extract_patches_from_snapshot(
                    snap, map_idx=idx, expansions_per_cc=train_expansions_per_cc,
                    blueprints_by_cc=bp_map, include_city_hub_patches=include_city_hub_patches,
                )
            )

    pack_patches_to_npz(train_patches, out_train_npz)
    pack_patches_to_npz(test_patches, out_test_npz)
    return {
        "total_maps": len(paths),
        "train_maps": n_train_maps,
        "test_maps": n_test_maps,
        "unmatched_test_sigs": int(sum(te_cnt.values())),
        "train_patches": len(train_patches),
        "test_patches": len(test_patches),
    }


if __name__ == "__main__":
    import json
    import time

    root = Path(__file__).resolve().parents[1]
    t0 = time.perf_counter()
    info = build_real_patch_corpus(
        root / "data" / "real_maps",
        root / "data" / "real_test_graphs.npz",
        root / "data" / "placement_train_patches.npz",
        root / "data" / "placement_test_patches.npz",
    )
    info["elapsed_sec"] = round(time.perf_counter() - t0, 2)
    print(json.dumps(info, indent=2))
