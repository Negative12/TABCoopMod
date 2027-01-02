"""Live Pure-Vanilla ONNX Controller for Plan B (`NativeEarlyJointUNet`).

Bridges `NativeEarlyJointUNet` (`grid [1,24,48,48]`, `econ [1,32]`, `action_mask [1,20]`,
`spatial_masks [1,13,48,48]`) directly onto live `They Are Billions` (`ControlServer.cs`)
during Days `0..16` with 1:1 feature parity to `native_early_sandbox.py` and ZERO hardcoded
build-order rules or safety overrides.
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

from .live_placement_controller import (
    _align_raw_probe_to_sandbox,
    _building_size,
    _np_fft_conv_same,
    _stamp_rect_trunc,
)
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
    TabMapSnapshot,
)
from .native_early_sandbox import (
    MAX_HOURS,
    NA_BALLISTA,
    NA_BARRACKS,
    NA_FARM,
    NA_FISHER,
    NA_FOOTPRINT,
    NA_HUNTER,
    NA_MARKET,
    NA_MILL,
    NA_QUARRY,
    NA_SAWMILL,
    NA_TECH_BALLISTA,
    NA_TECH_COTTAGE,
    NA_TECH_FARMS,
    NA_TECH_MARKET,
    NA_TENT,
    NA_TESLA,
    NA_TRAIN_RANGER,
    NA_UPG_COTTAGE,
    NA_WAIT,
    NA_WALL,
    NA_WORKSHOP,
    NATIVE_ACTION_NAMES,
    NATIVE_ECON_DIM,
    NATIVE_GRID_CHANNELS,
    NUM_NATIVE_ACTIONS,
    NUM_SPATIAL_ACTIONS,
)
from .placement_dataset import PATCH_HALF, PATCH_SIZE, extract_patches_from_snapshot
from .placement_sandbox import (
    B_MARKET,
    B_MILL,
    B_TESLA,
    CC_ENERGY_R,
    EXCL_RADII,
    THEME_FOOD_FACTORS,
    TOWER_RANGE_R,
)
from .vanilla_zxrules import CC_BASE_STORAGE, ECON_TICK_HOURS

# Exact mapping from Plan B spatial action ID (0..12) -> live `ZX.Entities.*` class name
NA_TO_LIVE_BUILDING: Dict[int, str] = {
    NA_TENT: "ZX.Entities.TentHouse",
    NA_HUNTER: "ZX.Entities.HunterCottage",
    NA_FISHER: "ZX.Entities.FishermanCottage",
    NA_FARM: "ZX.Entities.Farm",
    NA_SAWMILL: "ZX.Entities.Sawmill",
    NA_QUARRY: "ZX.Entities.Quarry",
    NA_TESLA: "ZX.Entities.EnergyWoodTower",
    NA_MILL: "ZX.Entities.MillWood",
    NA_WORKSHOP: "ZX.Entities.WoodWorkshop",
    NA_BARRACKS: "ZX.Entities.SoldiersCenter",
    NA_MARKET: "ZX.Entities.Market",
    NA_WALL: "ZX.Entities.WallWood",
    NA_BALLISTA: "ZX.Entities.Ballista",
}

NA_TO_LIVE_TECH: Dict[int, str] = {
    NA_TECH_FARMS: "ZX.Commands.TechFarms",
    NA_TECH_COTTAGE: "ZX.Commands.TechWoodHouse",
    NA_TECH_BALLISTA: "ZX.Commands.TechBallista",
    NA_TECH_MARKET: "ZX.Commands.TechMarket",
}

_IGNORE_MARGIN_NAMES = {"EnergyWoodTower", "EnergyIronTower", "WallWood", "WallStone", "GateWood", "GateStone", "OilPlatform", "TrapStakes", "TrapBlades"}
_MARGIN0_NAMES = {"TentHouse", "CottageHouse", "StoneHouse"} | _IGNORE_MARGIN_NAMES
_HOUSE_NAMES = {"TentHouse", "CottageHouse", "StoneHouse"}
_PROD_NAMES = {"HunterCottage", "FishermanCottage", "Farm", "AdvancedFarm", "Sawmill", "Quarry", "AdvancedQuarry", "MillWood", "MillIron", "WoodWorkshop", "SoldiersCenter", "Market"}
_WALL_NAMES = {"WallWood", "WallStone", "GateWood", "GateStone"}
_TOWER_NAMES = {"Ballista", "Executor", "ShockingTower"}


def _make_fp_kernel_np(s: int) -> np.ndarray:
    k_sz = s if (s % 2 == 1) else (s + 1)
    pad_c = k_sz // 2
    off = (s - 1) // 2
    k = np.zeros((k_sz, k_sz), dtype=np.float32)
    k[pad_c - off : pad_c - off + s, pad_c - off : pad_c - off + s] = 1.0
    return k


def _make_strict_disk_np(radius: int) -> np.ndarray:
    r = int(radius)
    yy, xx = np.mgrid[-r : r + 1, -r : r + 1]
    return ((xx * xx + yy * yy) < (r * r)).astype(np.float32)


def _make_disk_np(radius: float, center_offset: float = 0.0) -> np.ndarray:
    r = int(math.ceil(radius + abs(center_offset)))
    yy, xx = np.mgrid[-r : r + 1, -r : r + 1]
    return (np.hypot(xx - center_offset, yy - center_offset) <= radius).astype(np.float32)


def _make_square_np(half_w: int) -> np.ndarray:
    return np.ones((2 * half_w + 1, 2 * half_w + 1), dtype=np.float32)


def _blur5_np(img: np.ndarray) -> np.ndarray:
    k = np.full((5, 5), 1.0 / 25.0, dtype=np.float32)
    return _np_fft_conv_same(img.astype(np.float32), k)


class NativeEarlyLiveController:
    """Zero-rule Day 0..16 exact-terrain joint ONNX controller for live `They Are Billions`."""

    def __init__(
        self,
        onnx_path: str | Path,
        snap: TabMapSnapshot,
        cc_xy: Tuple[float, float],
        wave1_hour: float = 264.0,
        handoff_day: float = 16.0,
        intra_threads: int = 2,
        action_temp: float = 0.0,
        seed: int = 20270105,
    ) -> None:
        self.onnx_path = Path(onnx_path)
        self.action_temp = max(0.0, float(action_temp))
        self._rng = np.random.default_rng(int(seed))
        opts = ort.SessionOptions()
        opts.intra_op_num_threads = max(1, int(intra_threads))
        opts.inter_op_num_threads = 1
        opts.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
        self.sess = ort.InferenceSession(str(self.onnx_path), sess_options=opts, providers=["CPUExecutionProvider"])
        g_in_shape = self.sess.get_inputs()[0].shape
        e_in_shape = self.sess.get_inputs()[1].shape
        self.in_channels = int(g_in_shape[1]) if isinstance(g_in_shape[1], int) else NATIVE_GRID_CHANNELS
        self.econ_dim = int(e_in_shape[1]) if isinstance(e_in_shape[1], int) else NATIVE_ECON_DIM
        self.use_flow_prior = self.in_channels > NATIVE_GRID_CHANNELS or self.econ_dim > NATIVE_ECON_DIM

        self.cc_xy = (float(cc_xy[0]), float(cc_xy[1]))
        self.wave1_hour = float(wave1_hour)
        self.handoff_day = float(handoff_day)

        # Bit-exact Day-0 48x48 patch matching `placement_train_patches.npz`!
        patches = extract_patches_from_snapshot(snap, map_idx=0, expansions_per_cc=0)
        p0 = patches[0]
        self.x0 = int(p0["origin_xy"][0])
        self.y0 = int(p0["origin_xy"][1])
        self.cx = self.x0 + PATCH_HALF
        self.cy = self.y0 + PATCH_HALF
        self.flow_funnel: Optional[np.ndarray] = None
        self.outer_prior: Optional[np.ndarray] = None
        if self.use_flow_prior:
            from .native_early_flow import compute_static_flow_and_outer_prior
            self.flow_funnel, self.outer_prior = compute_static_flow_and_outer_prior(snap, self.cx, self.cy)
        self.theme_id = int(np.clip(int(p0["theme_id"]), 0, 6))
        self.terrain = np.asarray(p0["terrain"], dtype=np.uint8)
        self.objects = np.asarray(p0["objects"], dtype=np.uint8)
        self.playable = np.asarray(p0["playable"], dtype=np.uint8) > 0
        self.prior_zheat = np.asarray(p0["zombie_heat"], dtype=np.float32)
        self.prior_zheat_blur = _blur5_np(self.prior_zheat)
        self.choke_band = np.asarray(p0["choke_band"], dtype=np.float32)

        self.static_earth = self.terrain == TERRAIN_EARTH
        self.static_grass = self.terrain == TERRAIN_GRASS
        self.static_water = self.terrain == TERRAIN_WATER
        self.static_tree = self.objects == OBJ_TREE
        self.static_stone = self.objects == OBJ_STONE
        self.static_iron = self.objects == OBJ_IRON
        self.static_gold = self.objects == OBJ_GOLD
        bad_t = (
            (self.terrain == TERRAIN_WATER)
            | (self.terrain == TERRAIN_SKY)
            | (self.terrain == TERRAIN_ABYSS)
            | (self.terrain == TERRAIN_NONE)
        )
        bad_o = (
            (self.objects == OBJ_MOUNTAIN)
            | (self.objects == OBJ_TREE)
            | (self.objects == OBJ_STONE)
            | (self.objects == OBJ_IRON)
            | (self.objects == OBJ_GOLD)
        )
        self.static_blocked = (~self.playable) | bad_t | bad_o

        # Precompute fixed convolution kernels (exact 1:1 with `native_early_sandbox.py`)
        self.fp_ker = {s: _make_fp_kernel_np(s) for s in (1, 2, 3, 4)}
        hp = np.zeros((5, 5), dtype=np.float32)
        hp[1, 2:4] = 1.0
        hp[4, 2:4] = 1.0
        hp[2:4, 1] = 1.0
        hp[2:4, 4] = 1.0
        self.k_house_perim = hp
        self.k_adj_2x2 = hp.copy()
        self.k_house_touch = np.ones((5, 5), dtype=np.float32)
        self.k_house_touch[0, 0] = self.k_house_touch[0, 4] = self.k_house_touch[4, 0] = self.k_house_touch[4, 4] = 0.0
        self.k_nbr4 = np.array([[0, 1, 0], [1, 0, 1], [0, 1, 0]], dtype=np.float32)
        self.k_nbr8_self = np.ones((3, 3), dtype=np.float32)
        self.k_hunter = np.ones((7, 7), dtype=np.float32)
        self.k_hunter[3, 3] = 0.0
        self.k_farm = np.zeros((7, 7), dtype=np.float32)
        self.k_farm[1:7, 1:7] = 1.0
        self.k_farm[3:5, 3:5] = 0.0
        self.k_farm_stamp = self.k_farm[::-1, ::-1].copy()
        self.k_sawmill = np.zeros((9, 9), dtype=np.float32)
        self.k_sawmill[1:9, 1:9] = 1.0
        self.k_sawmill[4:6, 4:6] = 0.0
        self.k_sawmill_stamp = self.k_sawmill[::-1, ::-1].copy()
        self.k_tesla_pow = _make_strict_disk_np(9)
        self.k_aura_mkt = np.ones((27, 27), dtype=np.float32)
        self.k_tower_stamp = _make_disk_np(TOWER_RANGE_R, center_offset=0.5)[::-1, ::-1].copy()
        self.k_excl_tesla = _make_square_np(max(1, int(round(EXCL_RADII[B_TESLA])) - 1))
        self.k_excl_mill = _make_square_np(max(1, int(round(EXCL_RADII[B_MILL])) - 1))
        self.k_excl_mkt = _make_square_np(max(1, int(round(EXCL_RADII[B_MARKET])) - 1))

        yy, xx = np.mgrid[0:PATCH_SIZE, 0:PATCH_SIZE]
        self.yy = yy.astype(np.float32)
        self.xx = xx.astype(np.float32)
        self.rr_center = np.hypot(self.xx - 23.5, self.yy - 23.5).astype(np.float32)
        self.dist_center = np.clip(self.rr_center / 24.0, 0.0, 1.5).astype(np.float32)
        self.cc_init_energy = (((xx - 23) ** 2 + (yy - 23) ** 2) < int(CC_ENERGY_R * CC_ENERGY_R))

        self.in2 = np.ones((PATCH_SIZE, PATCH_SIZE), dtype=bool)
        self.in2[-1, :] = False
        self.in2[:, -1] = False
        self.in3 = np.ones((PATCH_SIZE, PATCH_SIZE), dtype=bool)
        self.in3[0, :] = self.in3[-1, :] = self.in3[:, 0] = self.in3[:, -1] = False
        self.in4 = np.ones((PATCH_SIZE, PATCH_SIZE), dtype=bool)
        self.in4[0, :] = self.in4[-2:, :] = self.in4[:, 0] = self.in4[:, -2:] = False

        # Telemetry
        self.calls = 0
        self.action_counts: Counter[str] = Counter()
        self.infer_ms_list: List[float] = []
        self.failed_tiles: Dict[Tuple[int, int, int], float] = {}
        # Engine-confirmed empty grid cache: act_id -> (n_teslas_at_check, expire_hours)
        self.empty_action_cache: Dict[int, Tuple[int, float]] = {}

    def should_handoff(self, cur_day: float) -> bool:
        return float(cur_day) >= self.handoff_day

    def mark_tile_failed(self, act_id: int, ly: int, lx: int, cur_hours: float, ttl_h: float = 12.0) -> None:
        self.failed_tiles[(int(act_id), int(ly), int(lx))] = float(cur_hours) + float(ttl_h)

    def mark_action_empty_grid(self, act_id: int, n_teslas: int, cur_hours: float, ttl_h: float = 8.0) -> None:
        """Caches C# `CanBuildAt` confirmation that zero legal tiles exist for `act_id` until grid expands or TTL."""
        self.empty_action_cache[int(act_id)] = (int(n_teslas), float(cur_hours) + float(ttl_h))

    def build_inputs(
        self,
        obs: Dict[str, Any],
        parsed: Dict[str, Any],
        probe: Optional[Dict[str, Any]] = None,
        wave_dir_idx: Optional[int] = None,
        wave_warn: bool = False,
    ) -> Tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
        """Builds exact `(grid [1,24,48,48], econ [1,32], action_mask [1,20], spatial_masks [1,13,48,48])`."""
        S = PATCH_SIZE
        x0, y0 = self.x0, self.y0
        cur_hours = float(obs.get("colonyDay", 0)) * 24.0 + float(obs.get("colonyHour", 0))

        # 1. Extract live engine `explored` & `energy` from probe (or fallback to CC + enabled Teslas)
        explored = self.rr_center <= 16.0
        energy = self.cc_init_energy.copy()
        if probe and probe.get("ok") and probe.get("flagsB64"):
            px0, py0 = int(probe["x0"]), int(probe["y0"])
            flags = np.frombuffer(base64.b64decode(probe["flagsB64"]), dtype=np.uint8).reshape(S, S)
            if px0 == x0 and py0 == y0:
                explored = (flags & 1) > 0
                energy = (flags & 4) > 0
            else:
                # Re-index probe onto `(x0, y0)` if probe origin shifted by 1 cell
                dx_p, dy_p = px0 - x0, py0 - y0
                exp_n = np.zeros((S, S), dtype=bool)
                eng_n = np.zeros((S, S), dtype=bool)
                for py_i in range(S):
                    ly = py_i + dy_p
                    if 0 <= ly < S:
                        for px_i in range(S):
                            lx = px_i + dx_p
                            if 0 <= lx < S:
                                exp_n[ly, lx] = bool(flags[py_i, px_i] & 1)
                                eng_n[ly, lx] = bool(flags[py_i, px_i] & 4)
                explored = exp_n
                energy = eng_n

        # 2. Stamp all live buildings onto the 48x48 spatial state
        occ = np.zeros((S, S), dtype=bool)
        occ_non_ign = np.zeros((S, S), dtype=bool)
        occ_margin1 = np.zeros((S, S), dtype=bool)
        under_const = np.zeros((S, S), dtype=bool)
        b_house = np.zeros((S, S), dtype=bool)
        house_centers = np.zeros((S, S), dtype=bool)
        b_prod = np.zeros((S, S), dtype=bool)
        b_wall = np.zeros((S, S), dtype=bool)
        tower_imp = np.zeros((S, S), dtype=np.float32)
        mkt_imp = np.zeros((S, S), dtype=np.float32)
        tesla_centers = np.zeros((S, S), dtype=bool)
        mill_centers = np.zeros((S, S), dtype=bool)
        mkt_centers = np.zeros((S, S), dtype=bool)
        hunter_imp = np.zeros((S, S), dtype=np.float32)
        farm_imp = np.zeros((S, S), dtype=np.float32)
        saw_imp = np.zeros((S, S), dtype=np.float32)

        b_dict = parsed.get("buildings") or {}
        for tn, blist in b_dict.items():
            sz = _building_size(tn)
            ign_m = tn in _IGNORE_MARGIN_NAMES
            m1 = tn not in _MARGIN0_NAMES
            for b in (blist or []):
                sy0, sy1, sx0, sx1, aly, alx = _stamp_rect_trunc(float(b["x"]), float(b["y"]), sz, x0, y0)
                if sy1 <= sy0 or sx1 <= sx0:
                    continue
                occ[sy0:sy1, sx0:sx1] = True
                if not ign_m:
                    occ_non_ign[sy0:sy1, sx0:sx1] = True
                if m1:
                    occ_margin1[sy0:sy1, sx0:sx1] = True
                if not bool(b.get("enabled", True)):
                    under_const[sy0:sy1, sx0:sx1] = True
                if tn in _HOUSE_NAMES:
                    b_house[sy0:sy1, sx0:sx1] = True
                    if 0 <= aly < S and 0 <= alx < S:
                        house_centers[aly, alx] = True
                if tn in _PROD_NAMES:
                    b_prod[sy0:sy1, sx0:sx1] = True
                if tn in _WALL_NAMES:
                    b_wall[sy0:sy1, sx0:sx1] = True
                if 0 <= aly < S and 0 <= alx < S:
                    if tn in _TOWER_NAMES and bool(b.get("enabled", True)):
                        tower_imp[aly, alx] = 1.0
                    elif tn == "Market" and bool(b.get("enabled", True)):
                        mkt_imp[aly, alx] = 1.0
                        mkt_centers[aly, alx] = True
                    elif tn == "Market":
                        mkt_centers[aly, alx] = True
                    elif tn in ("EnergyWoodTower", "EnergyIronTower"):
                        tesla_centers[aly, alx] = True
                        if (probe is None) and bool(b.get("enabled", True)):
                            energy |= (((self.xx - alx) ** 2 + (self.yy - aly) ** 2) < 81.0)
                    elif tn in ("MillWood", "MillIron"):
                        mill_centers[aly, alx] = True
                    elif tn in ("HunterCottage", "FishermanCottage"):
                        hunter_imp[aly, alx] = 1.0
                    elif tn in ("Farm", "AdvancedFarm"):
                        farm_imp[aly, alx] = 1.0
                    elif tn == "Sawmill":
                        saw_imp[aly, alx] = 1.0

        tower_cov = _np_fft_conv_same(tower_imp, self.k_tower_stamp)
        market_aura = _np_fft_conv_same(mkt_imp, self.k_aura_mkt) > 0.5
        claimed_hunter = _np_fft_conv_same(hunter_imp, self.k_hunter) > 0.5
        claimed_farm = _np_fft_conv_same(farm_imp, self.k_farm_stamp) > 0.5
        claimed_wood = _np_fft_conv_same(saw_imp, self.k_sawmill_stamp) > 0.5

        # 3. Live defended control field (`ctrl`) + explored/blurred zombie heat (`zh_vis`)
        u_dict = parsed.get("units") or {}
        u_pts: List[Tuple[float, float]] = []
        for ulist in u_dict.values():
            for u in (ulist or []):
                u_pts.append((float(u["x"]) - x0, float(u["y"]) - y0))
        ctrl = np.clip(1.0 / (1.0 + np.exp((self.rr_center - 10.5) * 0.95)), 0.0, 1.0).astype(np.float32)
        if u_pts:
            du_min = np.full((S, S), 99.0, dtype=np.float32)
            for ux, uy in u_pts:
                du_min = np.minimum(du_min, np.hypot(self.xx - ux, self.yy - uy))
            u_ctrl = np.clip(1.0 / (1.0 + np.exp((du_min - 7.5) * 0.85)), 0.0, 1.0).astype(np.float32)
            ctrl = np.maximum(ctrl, u_ctrl)
        ctrl = np.maximum(ctrl, (tower_cov > 0.5).astype(np.float32) * 0.95)

        live_zh_exp = np.zeros((S, S), dtype=np.float32)
        enemies = obs.get("visibleEnemies") or parsed.get("enemies") or []
        if enemies:
            d_e = np.full((S, S), 99.0, dtype=np.float32)
            for e in enemies:
                if isinstance(e, (list, tuple)) and len(e) >= 3:
                    ex = float(e[1]) - x0
                    ey = float(e[2]) - y0
                elif isinstance(e, dict) and ("x" in e and "y" in e):
                    ex = float(e["x"]) - x0
                    ey = float(e["y"]) - y0
                else:
                    continue
                if -10.0 <= ex <= S + 10.0 and -10.0 <= ey <= S + 10.0:
                    d_e = np.minimum(d_e, np.hypot(self.xx - ex, self.yy - ey))
            live_zh_exp = np.clip((8.0 - d_e) / 5.5, 0.0, 1.0).astype(np.float32)
        zh_vis = np.where(explored, live_zh_exp, self.prior_zheat_blur * 0.85).astype(np.float32)

        # 4. Exact 13 spatial legality masks & yield maps (1:1 with `native_early_sandbox.py`)
        blocked_any = (self.static_blocked | occ | (~explored)).astype(np.float32)
        margin_any_blk = (_np_fft_conv_same(occ_non_ign.astype(np.float32), self.k_nbr8_self) > 0.5).astype(np.float32)
        margin1_only_blk = (_np_fft_conv_same(occ_margin1.astype(np.float32), self.k_nbr8_self) > 0.5).astype(np.float32)
        blk_m1 = np.maximum(blocked_any, margin_any_blk)
        unpow = (~energy).astype(np.float32)

        ok1_m0 = (blocked_any < 0.5) & (unpow < 0.5)
        ok1_m1 = (blk_m1 < 0.5) & (unpow < 0.5)
        ok2_m0 = (_np_fft_conv_same(blocked_any, self.fp_ker[2]) < 0.5) & (_np_fft_conv_same(unpow, self.fp_ker[2]) < 0.5) & self.in2
        ok2_m1 = (_np_fft_conv_same(blk_m1, self.fp_ker[2]) < 0.5) & (_np_fft_conv_same(unpow, self.fp_ker[2]) < 0.5) & self.in2
        ok3_m1 = (_np_fft_conv_same(blk_m1, self.fp_ker[3]) < 0.5) & (_np_fft_conv_same(unpow, self.fp_ker[3]) < 0.5) & self.in3
        ok4_m1 = (_np_fft_conv_same(blk_m1, self.fp_ker[4]) < 0.5) & (_np_fft_conv_same(unpow, self.fp_ker[4]) < 0.5) & self.in4

        h_blk_f = (self.static_blocked | occ).astype(np.float32)
        cur_open = 8.0 - _np_fft_conv_same(h_blk_f, self.k_house_perim)
        tight_existing = house_centers & (cur_open <= 2.5)
        near_tight = _np_fft_conv_same(tight_existing.astype(np.float32), self.k_house_touch) > 0.5
        house_legal = ok2_m0 & (_np_fft_conv_same(margin1_only_blk, self.fp_ker[2]) < 0.5) & (cur_open >= 2.0) & (~near_tight)

        tf = THEME_FOOD_FACTORS[self.theme_id]
        free_h_cell = ((~claimed_hunter) & (~occ)).astype(np.float32)
        food_tile_w = (
            self.static_earth.astype(np.float32) * tf[0]
            + self.static_grass.astype(np.float32) * tf[1]
            + self.static_tree.astype(np.float32) * tf[2]
        ) * free_h_cell
        y_hunter = np.clip(np.floor(_np_fft_conv_same(food_tile_w, self.k_hunter)), 0.0, 28.0)
        hunter_legal = ok1_m1 & (y_hunter >= 4.0)

        near_water = _np_fft_conv_same(self.static_water.astype(np.float32), self.k_nbr4) >= 0.5
        water_free = (self.static_water & (~claimed_hunter)).astype(np.float32)
        y_fisher = np.clip(np.floor(_np_fft_conv_same(water_free, self.k_hunter) * 0.70), 0.0, 24.0)
        fisher_legal = ok1_m1 & near_water & (y_fisher >= 4.0)

        farm_free = ((~claimed_farm) & (~occ) & (~self.static_blocked)).astype(np.float32)
        farm_w = (self.static_grass.astype(np.float32) * 2.0 + self.static_earth.astype(np.float32)) * farm_free
        y_farm = np.clip(_np_fft_conv_same(farm_w, self.k_farm), 0.0, 64.0)
        near_grass = _np_fft_conv_same(self.static_grass.astype(np.float32), self.k_adj_2x2) >= 0.5
        farm_legal = ok2_m1 & near_grass & (y_farm >= 12.0)

        tree_free = (self.static_tree & (~claimed_wood)).astype(np.float32)
        y_saw = np.clip(np.floor(_np_fft_conv_same(tree_free, self.k_sawmill) * 0.75), 0.0, 24.0)
        saw_legal = ok2_m1 & (y_saw >= 3.0)

        y_qstone = np.clip(_np_fft_conv_same(self.static_stone.astype(np.float32), self.k_adj_2x2) * 2.0, 0.0, 12.0)
        y_qiron = np.clip(_np_fft_conv_same(self.static_iron.astype(np.float32), self.k_adj_2x2) * 2.0, 0.0, 12.0)
        quarry_legal = ok2_m1 & ((y_qstone + y_qiron) >= 2.0)

        tesla_legal = ok1_m0 & (_np_fft_conv_same(tesla_centers.astype(np.float32), self.k_excl_tesla) <= 0.5)
        unpow_build = ((~energy) & (~self.static_blocked) & explored).astype(np.float32)
        y_tesla = np.clip(_np_fft_conv_same(unpow_build, self.k_tesla_pow) / 140.0, 0.0, 1.0)

        mill_legal = ok2_m1 & (_np_fft_conv_same(mill_centers.astype(np.float32), self.k_excl_mill) <= 0.5)
        ww_legal = ok4_m1
        bar_legal = ok3_m1
        mkt_legal = ok3_m1 & (_np_fft_conv_same(mkt_centers.astype(np.float32), self.k_excl_mkt) <= 0.5)
        wall_legal = ok1_m0
        bal_legal = ok2_m1

        sm = np.stack(
            [
                house_legal, hunter_legal, fisher_legal, farm_legal, saw_legal,
                quarry_legal, tesla_legal, mill_legal, ww_legal, bar_legal,
                mkt_legal, wall_legal, bal_legal,
            ],
            axis=0,
        )  # [13, 48, 48]

        # Mask out recently engine-rejected tiles (e.g. unit standing on cell) until TTL expires
        stale = [k for k, exp_h in self.failed_tiles.items() if cur_hours >= exp_h]
        for k in stale:
            self.failed_tiles.pop(k, None)
        for (fa, fy, fx) in self.failed_tiles.keys():
            if 0 <= fa < NUM_SPATIAL_ACTIONS and 0 <= fy < S and 0 <= fx < S:
                sm[fa, fy, fx] = False

        # Apply C# `CanBuildAt` empty-grid cache (auto-invalidates immediately when Tesla count grows or TTL expires)
        cur_n_tes = len(b_dict.get("EnergyWoodTower") or [])
        stale_ea = [a for a, (nt, exp_h) in self.empty_action_cache.items() if (cur_n_tes > nt) or (cur_hours >= exp_h)]
        for a in stale_ea:
            self.empty_action_cache.pop(a, None)
        for ea in self.empty_action_cache.keys():
            if 0 <= ea < NUM_SPATIAL_ACTIONS:
                sm[ea, :, :] = False

        # 5. Exact 24-channel grid matching `native_early_sandbox.py:_build_obs`
        y_hf = np.maximum(y_hunter * sm[NA_HUNTER], y_fisher * sm[NA_FISHER]) / 20.0
        y_fm = (y_farm * sm[NA_FARM]) / 64.0
        y_sw = (y_saw * sm[NA_SAWMILL]) / 20.0
        y_qr = ((y_qstone + y_qiron) * sm[NA_QUARRY]) / 12.0
        h_aura = sm[NA_TENT].astype(np.float32) * (0.6 + 0.4 * market_aura.astype(np.float32))
        y_ts = y_tesla * sm[NA_TESLA]

        grid = np.stack(
            [
                self.static_earth.astype(np.float32),
                self.static_grass.astype(np.float32),
                self.static_water.astype(np.float32),
                self.static_tree.astype(np.float32),
                self.static_stone.astype(np.float32),
                (self.static_iron | self.static_gold).astype(np.float32),
                self.static_blocked.astype(np.float32),
                explored.astype(np.float32),
                energy.astype(np.float32),
                occ.astype(np.float32),
                b_house.astype(np.float32),
                b_prod.astype(np.float32),
                np.maximum(b_wall.astype(np.float32), (tower_cov > 0.5).astype(np.float32) * 0.6),
                under_const.astype(np.float32),
                ctrl,
                zh_vis,
                self.choke_band,
                self.dist_center,
                np.clip(y_hf, 0.0, 1.5),
                np.clip(y_fm, 0.0, 1.5),
                np.clip(y_sw, 0.0, 1.5),
                np.clip(y_qr, 0.0, 1.5),
                h_aura,
                y_ts,
            ],
            axis=0,
        )[None, :, :, :].astype(np.float32)

        # 6. Exact 32-dim econ vector & 20-way action legality mask from live engine commands
        eco = obs.get("economy") or {}
        raw_br = obs.get("buildCmdsReady")
        if isinstance(raw_br, dict):
            br = {str(k): bool(v) for k, v in raw_br.items()}
        else:
            br = {str(c.get("buildingType", "")): bool(c.get("canExecute", False)) for c in (obs.get("buildableCmds") or [])}
        tcmds = {str(c.get("cmdName", "")): bool(c.get("canExecute", False)) for c in (obs.get("techCmds") or [])}
        exec_t = set(str(x) for x in (obs.get("executedTechs") or []))

        n_tents = len(b_dict.get("TentHouse") or [])
        n_cot = len(b_dict.get("CottageHouse") or [])
        n_hf = len(b_dict.get("HunterCottage") or []) + len(b_dict.get("FishermanCottage") or [])
        n_farms = len(b_dict.get("Farm") or [])
        n_saw = len(b_dict.get("Sawmill") or [])
        n_q = len(b_dict.get("Quarry") or [])
        n_tes = len(b_dict.get("EnergyWoodTower") or [])
        n_mill = len(b_dict.get("MillWood") or [])
        n_ww_done = sum(1 for b in (b_dict.get("WoodWorkshop") or []) if b.get("enabled", True))
        n_bar_done = sum(1 for b in (b_dict.get("SoldiersCenter") or []) if b.get("enabled", True))
        n_mkt = len(b_dict.get("Market") or [])
        n_bal = len(b_dict.get("Ballista") or [])
        n_rng = len(u_dict.get("Ranger") or [])

        tf_done = ("ZX.Commands.TechFarms" in exec_t) or ("ZX.Entities.Farm" in br)
        tc_done = ("ZX.Commands.TechWoodHouse" in exec_t)
        tb_done = ("ZX.Commands.TechBallista" in exec_t) or ("ZX.Entities.Ballista" in br)
        tm_done = ("ZX.Commands.TechMarket" in exec_t) or ("ZX.Entities.Market" in br)

        w1_done = cur_hours > self.wave1_hour + 24.0
        w1_eta = 0.0 if w1_done else float(np.clip((self.wave1_hour - cur_hours) / 96.0, 0.0, 1.5))
        w1_dir_val = ((float(wave_dir_idx) + 1.0) / 4.0) if (wave_warn and wave_dir_idx is not None) else 0.0

        econ = np.array(
            [
                np.clip(cur_hours / MAX_HOURS, 0.0, 1.0),
                (cur_hours % ECON_TICK_HOURS) / ECON_TICK_HOURS,
                np.clip(float(eco.get("gold", 0.0)) / 2000.0, 0.0, 1.5),
                np.clip(float(eco.get("wood", 0.0)) / CC_BASE_STORAGE, 0.0, 1.5),
                np.clip(float(eco.get("stone", 0.0)) / CC_BASE_STORAGE, 0.0, 1.5),
                np.clip(float(eco.get("iron", 0.0)) / CC_BASE_STORAGE, 0.0, 1.5),
                np.clip(float(eco.get("goldProd", 0.0)) / 800.0, -1.0, 2.5),
                np.clip(float(eco.get("woodProd", 0.0)) / 40.0, 0.0, 2.0),
                np.clip(float(eco.get("stoneProd", 0.0)) / 20.0, 0.0, 2.0),
                np.clip(float(eco.get("colonists", 0.0)) / 400.0, 0.0, 2.5),
                np.clip(float(eco.get("workersFree", 0.0)) / 30.0, -0.5, 2.0),
                np.clip(float(eco.get("foodFree", 0.0)) / 40.0, -0.5, 2.0),
                np.clip(float(eco.get("energyFree", 0.0)) / 40.0, -0.5, 2.0),
                np.clip(n_tents / 40.0, 0.0, 2.0),
                np.clip(n_cot / 20.0, 0.0, 2.0),
                np.clip(n_hf / 10.0, 0.0, 2.0),
                np.clip(n_farms / 6.0, 0.0, 2.0),
                np.clip(n_saw / 4.0, 0.0, 2.0),
                np.clip(n_q / 3.0, 0.0, 2.0),
                np.clip(n_tes / 10.0, 0.0, 2.0),
                np.clip(n_mill / 6.0, 0.0, 2.0),
                1.0 if n_ww_done >= 1 else 0.0,
                np.clip(n_bar_done / 2.0, 0.0, 2.0),
                1.0 if n_mkt >= 1 else 0.0,
                1.0 if tf_done else 0.0,
                1.0 if tc_done else 0.0,
                1.0 if tb_done else 0.0,
                1.0 if tm_done else 0.0,
                np.clip(n_rng / 30.0, 0.0, 2.0),
                np.clip(n_bal / 6.0, 0.0, 2.0),
                w1_eta,
                w1_dir_val,
            ],
            dtype=np.float32,
        )[None, :]

        am = np.zeros((1, NUM_NATIVE_ACTIONS), dtype=bool)
        for na_i, live_bt in NA_TO_LIVE_BUILDING.items():
            if na_i == NA_WORKSHOP and len(b_dict.get("WoodWorkshop") or []) >= 1:
                continue
            if na_i == NA_MARKET and n_mkt >= 1:
                continue
            am[0, na_i] = bool(br.get(live_bt, False)) and bool(sm[na_i].any())

        upgs = obs.get("upgradeableHouses") or []
        am[0, NA_UPG_COTTAGE] = any(
            str(h.get("type", "")).endswith("TentHouse") and bool(h.get("canUpgrade", True))
            for h in upgs
        )
        for na_t, tname in NA_TO_LIVE_TECH.items():
            am[0, na_t] = bool(tcmds.get(tname, False))
        am[0, NA_TRAIN_RANGER] = (
            n_bar_done >= 1
            and int(obs.get("trainQueueCount", 0)) < 5 * n_bar_done
            and float(eco.get("gold", 0.0)) >= 120.0
            and float(eco.get("wood", 0.0)) >= 2.0
            and float(eco.get("workersFree", 0.0)) >= 1.0
        )
        am[0, NA_WAIT] = True

        if self.use_flow_prior and self.flow_funnel is not None and self.outer_prior is not None:
            grid = np.concatenate([grid, self.flow_funnel[None, :, :, :]], axis=1).astype(np.float32)
            econ = np.concatenate([econ, self.outer_prior[None, :]], axis=1).astype(np.float32)

        return grid, econ, am, sm[None, :, :, :]

    def decide(
        self,
        obs: Dict[str, Any],
        parsed: Dict[str, Any],
        probe: Optional[Dict[str, Any]] = None,
        wave_dir_idx: Optional[int] = None,
        wave_warn: bool = False,
        top_k: int = 8,
    ) -> Dict[str, Any]:
        """Runs one single-backbone ONNX pass and returns the chosen joint action & ranked world coordinates."""
        grid, econ, am, sm = self.build_inputs(obs, parsed, probe=probe, wave_dir_idx=wave_dir_idx, wave_warn=wave_warn)
        t0 = time.perf_counter()
        a_logits, t_logits, val = self.sess.run(
            None,
            {"grid": grid, "econ": econ, "action_mask": am, "spatial_masks": sm},
        )
        dt_ms = (time.perf_counter() - t0) * 1000.0
        self.calls += 1
        self.infer_ms_list.append(dt_ms)

        al = a_logits[0]
        if self.action_temp > 1e-4:
            # Seeded deterministic temperature sampling from the exact PPO policy pi(a|s)
            # (spatial tile remains exact argmax over CanBuildAt-verified legal tiles!)
            scaled = (al - float(np.max(al))) / self.action_temp
            probs = np.where(al > -1e8, np.exp(np.clip(scaled, -40.0, 0.0)), 0.0)
            p_sum = float(probs.sum())
            if p_sum > 1e-12:
                probs = probs / p_sum
                act_id = int(self._rng.choice(NUM_NATIVE_ACTIONS, p=probs))
            else:
                act_id = int(np.argmax(al))
        else:
            act_id = int(np.argmax(al))
        act_name = NATIVE_ACTION_NAMES[act_id]
        self.action_counts[act_name] += 1

        cands: List[Tuple[float, float, int, int]] = []
        if act_id < NUM_SPATIAL_ACTIONS:
            tl = t_logits[0, act_id]
            mask_f = sm[0, act_id].reshape(-1)
            legal_n = int(mask_f.sum())
            if legal_n > 0:
                k = min(max(1, int(top_k)), legal_n)
                masked_tl = np.where(mask_f, tl, -1e9)
                top_idx = np.argpartition(masked_tl, -k)[-k:]
                top_idx = top_idx[np.argsort(masked_tl[top_idx])[::-1]]
                for idx in top_idx:
                    if masked_tl[idx] <= -1e8:
                        continue
                    ly = int(idx // PATCH_SIZE)
                    lx = int(idx % PATCH_SIZE)
                    # Inverse of `_align_raw_probe_to_sandbox`: add +1 to align with C# `ResolveBuildCellArea`!
                    cands.append((float(self.x0 + lx + 1), float(self.y0 + ly + 1), ly, lx))

        return {
            "action_id": act_id,
            "action_name": act_name,
            "is_spatial": act_id < NUM_SPATIAL_ACTIONS,
            "building_type": NA_TO_LIVE_BUILDING.get(act_id),
            "size": int(NA_FOOTPRINT[act_id]) if act_id < NUM_SPATIAL_ACTIONS else 0,
            "tech_cmd": NA_TO_LIVE_TECH.get(act_id),
            "candidates": cands,
            "a_logits": a_logits[0].copy(),
            "t_logits": t_logits[0].copy(),
            "value": float(val[0]),
            "infer_ms": round(dt_ms, 3),
        }

    def pick_engine_verified_tile(
        self,
        act_id: int,
        t_logits_all: np.ndarray,
        bt_probe: Optional[Dict[str, Any]],
        cur_hours: float,
    ) -> Optional[Tuple[float, float, int, int]]:
        """Filters `t_logits_all[act_id]` strictly onto live C# `CanBuildAt` (`flags & 8 > 0`).

        Guarantees 100% engine-validated placement coordinates with ZERO silent drops on blocked
        cells or subtle margin mismatches. Returns `(wx, wy, ly, lx)` or `None` if zero legal cells.
        """
        if not (0 <= act_id < NUM_SPATIAL_ACTIONS) or not bt_probe or not bt_probe.get("ok") or not bt_probe.get("flagsB64"):
            return None
        S = PATCH_SIZE
        px0, py0 = int(bt_probe["x0"]), int(bt_probe["y0"])
        flags = np.frombuffer(base64.b64decode(bt_probe["flagsB64"]), dtype=np.uint8).reshape(S, S)
        ybuf_raw = np.zeros((S, S), dtype=np.float32)
        legal_raw = (flags & 8) > 0
        sz = int(NA_FOOTPRINT[act_id])
        legal_net, _, shift = _align_raw_probe_to_sandbox(legal_raw, ybuf_raw, sz)
        if not bool(legal_net.any()):
            return None

        # Map probe-aligned grid onto controller's `(x0, y0)` coordinates
        if px0 == self.x0 and py0 == self.y0:
            eng_legal = legal_net
        else:
            dx_p, dy_p = px0 - self.x0, py0 - self.y0
            eng_legal = np.zeros((S, S), dtype=bool)
            for py_i in range(S):
                ly = py_i + dy_p
                if 0 <= ly < S:
                    for px_i in range(S):
                        lx = px_i + dx_p
                        if 0 <= lx < S:
                            eng_legal[ly, lx] = bool(legal_net[py_i, px_i])

        # Exclude recently failed tiles
        for (fa, fy, fx), exp_h in self.failed_tiles.items():
            if fa == act_id and cur_hours < exp_h and 0 <= fy < S and 0 <= fx < S:
                eng_legal[fy, fx] = False

        if not bool(eng_legal.any()):
            return None

        tl = t_logits_all[act_id]
        masked_tl = np.where(eng_legal.reshape(-1), tl, -1e9)
        best_idx = int(np.argmax(masked_tl))
        if masked_tl[best_idx] <= -1e8:
            return None
        ly = best_idx // S
        lx = best_idx % S
        return (float(self.x0 + lx + shift), float(self.y0 + ly + shift), ly, lx)

    def summary(self) -> Dict[str, Any]:
        return {
            "onnx": self.onnx_path.name,
            "calls": self.calls,
            "mean_infer_ms": round(float(np.mean(self.infer_ms_list)), 3) if self.infer_ms_list else 0.0,
            "p95_infer_ms": round(float(np.percentile(self.infer_ms_list, 95)), 3) if self.infer_ms_list else 0.0,
            "action_counts": dict(self.action_counts.most_common()),
        }
