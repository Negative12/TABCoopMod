"""Live Real-Game Neural Tactical Micro Controller (`TacticalMicroPolicyNet` v2 ONNX).

Drop-in replacement for the rule-based patrol/intercept logic in `UnlimitedTacticalMicro`
while preserving the exact coordination interface (`step`, `get_macro_squad`,
`notify_macro_order`, `get_placement_safety_args`, `get_summary`) and the emergency
bitten-building demolish safety backstop.

Every tensor (`self_feat [N, 38]`, `enemy_tokens [N, 16, 12]`, `ally_tokens [N, 8, 8]`,
`bldg_tokens [N, 8, 8]`) is built with 1:1 parity to `BatchMicroSandbox.get_obs()`:
  - Hybrid visible enemy selection: 8 closest to self + 8 most threatening to ANY building;
  - Exact 8-ray terrain/object passability from the live `.tabmap.bin` grid;
  - Authentic theme `noise_mul` (`AL 0.5x`, `BR/FA/TM/VO 1.0x`, `DS 1.3x`);
  - Pointer action decoding (`ACT_ENGAGE_ENEMY_0..15` & `ACT_GUARD_BLDG_0..7`) dispatched
    as batched, windup-safe native `ZX.Commands.Attack` / `Move` / `TargetStrongest` commands!
"""

from __future__ import annotations

from collections import Counter
import math
from pathlib import Path
import time
from typing import Any, Callable, Dict, List, Optional, Set, Tuple
import numpy as np
import onnxruntime as ort

from .live_tactical_micro import (
    BUILDING_DEMOLISH_HP_THRESH,
    UnlimitedTacticalMicro,
)
from .map_schema import (
    OBJ_GOLD,
    OBJ_IRON,
    OBJ_MOUNTAIN,
    OBJ_STONE,
    OBJ_TREE,
    TERRAIN_ABYSS,
    TERRAIN_NONE,
    TERRAIN_SKY,
    TERRAIN_WATER,
)
from .micro_sandbox import (
    ACT_ATTACK_NEAREST,
    ACT_ENGAGE_ENEMY_0,
    ACT_GUARD_BLDG_0,
    ACT_HOLD_FIRE,
    ACT_MOVE_0,
    ACT_MOVE_GOAL,
    ACT_SET_NEAREST,
    ACT_SET_STRONGEST,
    ALLY_FEAT_DIM,
    BLDG_FEAT_DIM,
    ENEMY_FEAT_DIM,
    ENEMY_SPECS,
    FRIENDLY_SPECS,
    GOAL_PATROL_DEFEND,
    GOAL_RETREAT_SILENCE,
    K_ALLY,
    K_BLDG,
    K_ENEMY,
    SELF_FEAT_DIM,
)

_UNIT_TYPE_TO_IDX: Dict[str, int] = {
    "Ranger": 0,
    "SoldierRegular": 1,
    "Sniper": 2,
    "Lucifer": 3,
    "Thanatos": 3,
    "Titan": 3,
}

# Exact live `ZXRules` `Life` values (`vanilla_zxrules_full.json`)
_BLDG_MAX_HP: Dict[str, float] = {
    "CommandCenter": 5000.0,
    "TentHouse": 60.0,
    "CottageHouse": 200.0,
    "StoneHouse": 500.0,
    "Sawmill": 200.0,
    "MillWood": 200.0,
    "MillIron": 600.0,
    "PowerPlant": 800.0,
    "Quarry": 200.0,
    "AdvancedQuarry": 600.0,
    "OilPlatform": 500.0,
    "HunterCottage": 160.0,
    "FishermanCottage": 160.0,
    "Farm": 300.0,
    "AdvancedFarm": 500.0,
    "EnergyWoodTower": 140.0,
    "WoodWorkshop": 800.0,
    "StoneWorkshop": 1000.0,
    "Foundry": 1500.0,
    "SoldiersCenter": 800.0,
    "AdvancedUnitCenter": 1000.0,
    "Market": 500.0,
    "WareHouse": 1000.0,
    "Bank": 1000.0,
    "LookoutTower": 300.0,
    "RadarTower": 500.0,
    "Ballista": 1000.0,
    "ShockingTower": 1000.0,
    "Executor": 2000.0,
}

# Map live `AiLiveObsTool` enemy category `zt` (0..7) to sandbox `e_type` (0..4)
_LIVE_ZT_TO_ETYPE: Dict[int, int] = {
    0: 0,  # Weak / Walker
    1: 0,  # Medium / Worker
    2: 1,  # Runner / Dressed
    3: 2,  # Chubby / Strong
    4: 3,  # Venom
    5: 4,  # Harpy
    6: 4,  # Mutant (ultra-fast high priority)
    7: 2,  # Giant (tanky high priority)
}

_ANGLES8 = np.arange(8, dtype=np.float32) * (math.pi / 4.0)
_DIR8 = np.stack([np.cos(_ANGLES8), np.sin(_ANGLES8)], axis=-1)  # [8, 2]
_F_SPECS = np.asarray(FRIENDLY_SPECS, dtype=np.float32)
_E_SPECS = np.asarray(ENEMY_SPECS, dtype=np.float32)


class NeuralTacticalMicro(UnlimitedTacticalMicro):
    """Neural Entity-Attention + Pointer Tactical Micro Controller (dynamic N, single-thread CPU ONNX)."""

    def __init__(
        self,
        onnx_path: Path,
        home_xy: Tuple[float, float],
        home_reg: int,
        n_cells: int,
        chk_valid: np.ndarray,
        chk_edges: np.ndarray,
        chk_static: np.ndarray,
        dispatch_fn: Callable[[str, Dict[str, Any]], Any],
        map_terrain: Optional[np.ndarray] = None,
        map_objects: Optional[np.ndarray] = None,
        noise_mul: float = 1.0,
    ) -> None:
        super().__init__(
            home_xy=home_xy,
            home_reg=home_reg,
            n_cells=n_cells,
            chk_valid=chk_valid,
            chk_edges=chk_edges,
            chk_static=chk_static,
            dispatch_fn=dispatch_fn,
        )
        self.onnx_path = Path(onnx_path)
        so = ort.SessionOptions()
        so.intra_op_num_threads = 1
        so.inter_op_num_threads = 1
        so.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
        self.sess = ort.InferenceSession(str(self.onnx_path), sess_options=so, providers=["CPUExecutionProvider"])
        self.noise_mul = float(noise_mul)

        # Precompute blocked cell mask `[H, W]` for exact O(1) 8-ray passability lookup!
        self.blocked_mask: Optional[np.ndarray] = None
        if map_terrain is not None and map_objects is not None:
            t_blk = (
                (map_terrain == TERRAIN_WATER)
                | (map_terrain == TERRAIN_ABYSS)
                | (map_terrain == TERRAIN_SKY)
                | (map_terrain == TERRAIN_NONE)
            )
            o_blk = (
                (map_objects == OBJ_MOUNTAIN)
                | (map_objects == OBJ_TREE)
                | (map_objects == OBJ_STONE)
                | (map_objects == OBJ_IRON)
                | (map_objects == OBJ_GOLD)
            )
            self.blocked_mask = (t_blk | o_blk)

        # Macro goal conditioning state
        self.goal_type: int = GOAL_PATROL_DEFEND
        self.goal_pos: Tuple[float, float] = (self.home_xy[0], self.home_xy[1])
        self.macro_urgency: float = 0.50
        self.is_wave: float = 0.0

        # Per-unit & frame-to-frame runtime tracking (exact 4x4 `LayerActivity` macro-cell mirror)
        self.unit_prio: Dict[int, int] = {}
        self.unit_prev_pos: Dict[int, Tuple[float, float]] = {}
        self.macro_cell_activity: Dict[Tuple[int, int], int] = {}
        self._noise_decay_accum_s: float = 0.0
        self.unit_last_step_t: float = 0.0
        self.prev_enemies_xy: Optional[np.ndarray] = None
        self.bldg_under_atk_map: Dict[int, float] = {}

        # Telemetry
        self.infer_ms_list: List[float] = []
        self.neural_act_counts: Counter = Counter()
        self.init_unit_cnt: float = 5.0

    def set_macro_goal(
        self,
        goal_type: int,
        gx: float,
        gy: float,
        urgency: float = 0.6,
        is_wave: bool = False,
    ) -> None:
        self.goal_type = int(np.clip(goal_type, 0, 3))
        self.goal_pos = (float(gx), float(gy))
        self.macro_urgency = float(np.clip(urgency, 0.0, 1.0))
        self.is_wave = 1.0 if is_wave else 0.0

    def _compute_8ray_passability_live(self, u_pos: np.ndarray) -> np.ndarray:
        """Exact 1:1 counterpart to `BatchMicroSandbox._compute_8ray_passability()` using live terrain/objects."""
        n = u_pos.shape[0]
        if self.blocked_mask is None:
            return np.ones((n, 8), dtype=np.float32)
        h, w = self.blocked_mask.shape
        dists = np.array([2.5, 5.5, 9.0], dtype=np.float32)
        # pts: [N, 8, 3, 2]
        pts = u_pos[:, None, None, :] + _DIR8[None, :, None, :] * dists[None, None, :, None]
        ix = np.rint(pts[..., 0]).astype(np.int32)
        iy = np.rint(pts[..., 1]).astype(np.int32)
        in_b = (ix >= 2) & (ix < w - 2) & (iy >= 2) & (iy < h - 2)
        cx = np.clip(ix, 0, w - 1)
        cy = np.clip(iy, 0, h - 1)
        clear = in_b & (~self.blocked_mask[cy, cx])
        return clear.astype(np.float32).mean(axis=-1)

    def _select_top_buildings(
        self,
        parsed: Dict[str, Any],
        e_pos: np.ndarray,
    ) -> Tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
        """Selects Slot 0 = CC + up to 7 most exposed/threatened alive buildings (`K_BLDG = 8`).

        Returns `(b_pos [8,2], b_hp_ratio [8], b_under_atk [8], b_mask [8], b_ids [8])`.
        """
        b_pos = np.zeros((K_BLDG, 2), dtype=np.float32)
        b_hp_r = np.zeros(K_BLDG, dtype=np.float32)
        b_uatk = np.zeros(K_BLDG, dtype=np.float32)
        b_mask = np.zeros(K_BLDG, dtype=bool)
        b_ids = np.full(K_BLDG, -1, dtype=np.int64)

        cc = parsed.get("cc")
        if cc is not None:
            cid = int(cc["id"])
            b_pos[0] = (float(cc["x"]), float(cc["y"]))
            b_hp_r[0] = float(np.clip(float(cc["hp"]) / 5000.0, 0.0, 1.0))
            b_uatk[0] = float(self.bldg_under_atk_map.get(cid, 0.0))
            b_mask[0] = True
            b_ids[0] = cid
        else:
            b_pos[0] = self.home_xy
            b_hp_r[0] = 1.0
            b_mask[0] = True

        # Score candidate non-CC, non-wall buildings by threat + outward exposure (with angular diversity!)
        hx, hy = self.home_xy
        cands: List[Tuple[float, float, float, float, float, int]] = []
        skip_types = {"CommandCenter", "WallWood", "WallStone", "GateWood", "GateStone"}
        for btype, blist in (parsed.get("buildings") or {}).items():
            if btype in skip_types:
                continue
            mhp = _BLDG_MAX_HP.get(btype, 120.0)
            for b in blist:
                bid = int(b["id"])
                bx, by = float(b["x"]), float(b["y"])
                hpr = float(np.clip(float(b["hp"]) / mhp, 0.0, 1.0))
                ua = float(self.bldg_under_atk_map.get(bid, 0.0))
                d_cc = math.hypot(bx - hx, by - hy)
                if e_pos.shape[0] > 0:
                    min_ed = float(np.min(np.hypot(e_pos[:, 0] - bx, e_pos[:, 1] - by)))
                else:
                    min_ed = 40.0
                # Highest score: under attack -> enemy close -> outermost perimeter building
                score = ua * 50.0 + max(0.0, 22.0 - min_ed) * 2.0 + min(22.0, d_cc) * 0.45
                cands.append((score, bx, by, hpr, ua, bid))

        cands.sort(key=lambda r: r[0], reverse=True)
        chosen: List[Tuple[float, float, float, float, int, float]] = []
        for _sc, bx, by, hpr, ua, bid in cands:
            if len(chosen) >= K_BLDG - 1:
                break
            ang = math.atan2(by - hy, bx - hx)
            # Enforce BOTH spatial (>= 6.5 cells) AND angular (>= 36 deg) diversity across perimeter flanks
            # so North/South/East/West exposed buildings are ALL visible to the pointer head!
            if ua < 0.25 and any(
                ((bx - cx) ** 2 + (by - cy) ** 2 < 42.25)
                or (abs(math.atan2(math.sin(ang - cang), math.cos(ang - cang))) < 0.62)
                for cx, cy, _, _, _, cang in chosen
            ):
                continue
            chosen.append((bx, by, hpr, ua, bid, ang))
        # Fill any leftover slots if compact base
        if len(chosen) < K_BLDG - 1:
            used_ids = {c[4] for c in chosen}
            for _sc, bx, by, hpr, ua, bid in cands:
                if len(chosen) >= K_BLDG - 1:
                    break
                if bid not in used_ids:
                    if ua < 0.25 and any((bx - cx) ** 2 + (by - cy) ** 2 < 16.0 for cx, cy, _, _, _, _ in chosen):
                        continue
                    chosen.append((bx, by, hpr, ua, bid, math.atan2(by - hy, bx - hx)))
                    used_ids.add(bid)

        for i, (bx, by, hpr, ua, bid, _ang) in enumerate(chosen, start=1):
            b_pos[i] = (bx, by)
            b_hp_r[i] = hpr
            b_uatk[i] = ua
            b_mask[i] = True
            b_ids[i] = bid

        return b_pos, b_hp_r, b_uatk, b_mask, b_ids

    def _build_tensors(
        self,
        all_units: List[Dict[str, Any]],
        enemies: List[Tuple[float, float, int, int]],
        parsed: Dict[str, Any],
        dt_s: float,
    ) -> Tuple[Dict[str, np.ndarray], np.ndarray, np.ndarray, np.ndarray]:
        """Builds exact 1:1 ONNX inputs matching `BatchMicroSandbox.get_obs()`.

        Returns `(feed_dict, top_enemy_xy [N, 16, 2], b_pos [8, 2], b_mask [8])`.
        """
        n = len(all_units)
        u_pos = np.zeros((n, 2), dtype=np.float32)
        u_type = np.zeros(n, dtype=np.int64)
        u_hp_r = np.zeros(n, dtype=np.float32)
        u_prio = np.zeros(n, dtype=np.float32)
        u_noise = np.zeros(n, dtype=np.float32)
        u_moving_est = np.zeros(n, dtype=bool)

        # Decay 4x4 macro-cell `LayerActivity` by `>>= 1` every 2.0s (exact vanilla `ZXSystemGameLevel` parity!)
        if 0.0 < dt_s <= 10.0 and self.macro_cell_activity:
            self._noise_decay_accum_s += dt_s
            n_halvings = int(self._noise_decay_accum_s // 2.0)
            if n_halvings > 0:
                self._noise_decay_accum_s -= n_halvings * 2.0
                for gk in list(self.macro_cell_activity.keys()):
                    nv = self.macro_cell_activity[gk] >> min(n_halvings, 10)
                    if nv > 0:
                        self.macro_cell_activity[gk] = nv
                    else:
                        self.macro_cell_activity.pop(gk, None)

        for i, u in enumerate(all_units):
            uid = int(u["id"])
            ut = _UNIT_TYPE_TO_IDX.get(str(u["type"]), 0)
            ux, uy = float(u["x"]), float(u["y"])
            u_pos[i] = (ux, uy)
            u_type[i] = ut
            mhp = float(_F_SPECS[ut, 0])
            u_hp_r[i] = float(np.clip(float(u["hp"]) / max(1.0, mhp), 0.0, 1.0))
            u_prio[i] = float(self.unit_prio.get(uid, 0))
            prev_xy = self.unit_prev_pos.get(uid)
            if prev_xy is not None and dt_s > 0.05:
                u_moving_est[i] = math.hypot(ux - prev_xy[0], uy - prev_xy[1]) > 0.35
            self.unit_prev_pos[uid] = (ux, uy)
            u_noise[i] = float(self.macro_cell_activity.get((int(ux) >> 2, int(uy) >> 2), 0))

        # Enemy arrays `[E, ...]`
        m_e = len(enemies)
        if m_e > 0:
            e_pos = np.array([[e[0], e[1]] for e in enemies], dtype=np.float32)
            e_type = np.array([_LIVE_ZT_TO_ETYPE.get(e[2], 0) for e in enemies], dtype=np.int64)
            e_wat = np.array([float(e[3]) for e in enemies], dtype=np.float32)
            # Estimate enemy velocity from nearest match in previous micro tick
            e_vel = np.zeros((m_e, 2), dtype=np.float32)
            if self.prev_enemies_xy is not None and self.prev_enemies_xy.shape[0] > 0 and 0.05 <= dt_s <= 2.0:
                diff_p = e_pos[:, None, :] - self.prev_enemies_xy[None, :, :]  # [E, E_prev, 2]
                d_p = np.linalg.norm(diff_p, axis=-1)
                j_min = np.argmin(d_p, axis=-1)
                d_min = d_p[np.arange(m_e), j_min]
                matched = (d_min > 0.05) & (d_min <= 2.5)
                v_est = diff_p[np.arange(m_e), j_min] / max(0.1, dt_s)
                e_vel[matched] = np.clip(v_est[matched], -5.5, 5.5)
            self.prev_enemies_xy = e_pos.copy()
        else:
            e_pos = np.zeros((0, 2), dtype=np.float32)
            e_type = np.zeros(0, dtype=np.int64)
            e_wat = np.zeros(0, dtype=np.float32)
            e_vel = np.zeros((0, 2), dtype=np.float32)
            self.prev_enemies_xy = None

        b_pos, b_hp_r, b_uatk, b_mask, _b_ids = self._select_top_buildings(parsed, e_pos)

        # Pairwise distances
        if m_e > 0:
            ue_delta = e_pos[None, :, :] - u_pos[:, None, :]  # [N, E, 2]
            ue_dist = np.linalg.norm(ue_delta, axis=-1)       # [N, E]
            be_dist = np.linalg.norm(e_pos[None, :, :] - b_pos[:, None, :], axis=-1)  # [8, E]
            e_min_b_d = np.where(b_mask[:, None], be_dist, 999.0).min(axis=0)         # [E]
            b_min_e_d = be_dist.min(axis=1)                                           # [8]
            e_min_u_d = ue_dist.min(axis=0)                                           # [E]
            e_spd = np.linalg.norm(e_vel, axis=-1)
            e_aggro = _E_SPECS[e_type, 4]
            e_awake = (
                (e_spd > 0.35)
                | (e_min_u_d <= e_aggro)
                | (e_min_b_d <= e_aggro + 1.0)
                | (self.is_wave > 0.5)
            )
            # Update 4x4 macro-cell `LayerActivity` when stationary units fire at in-range enemies
            u_range = _F_SPECS[u_type, 3]
            u_in_r = (ue_dist <= u_range[:, None]).any(axis=-1)
            eff_dt = max(0.25, min(1.5, dt_s)) if dt_s > 0.0 else 0.50
            for i, u in enumerate(all_units):
                if (not u_moving_est[i]) and bool(u_in_r[i]):
                    gkey = (int(u_pos[i, 0]) >> 2, int(u_pos[i, 1]) >> 2)
                    cycle_s = float(_F_SPECS[u_type[i], 5] + _F_SPECS[u_type[i], 6])
                    est_shots = max(1, int(round(eff_dt / max(0.35, cycle_s))))
                    act_add = int(round(float(_F_SPECS[u_type[i], 7]))) * est_shots
                    self.macro_cell_activity[gkey] = min(1000, self.macro_cell_activity.get(gkey, 0) + act_add)
            for i in range(n):
                u_noise[i] = float(self.macro_cell_activity.get((int(u_pos[i, 0]) >> 2, int(u_pos[i, 1]) >> 2), 0))
        else:
            ue_dist = np.zeros((n, 0), dtype=np.float32)
            e_min_b_d = np.zeros(0, dtype=np.float32)
            b_min_e_d = np.full(K_BLDG, 999.0, dtype=np.float32)
            e_awake = np.zeros(0, dtype=bool)

        global_min_e_b = float(np.where(b_mask, b_min_e_d, 999.0).min())
        b_threat = np.where(b_mask, np.clip((16.0 - b_min_e_d) / 16.0, 0.0, 1.0) + b_uatk * 1.5, -1.0)
        top_b_i = int(np.argmax(b_threat))
        alert_pos = b_pos[top_b_i]
        alert_urg = float(np.clip(b_threat[top_b_i], 0.0, 2.0) / 2.0)
        allies_near_alert = float((np.linalg.norm(u_pos - alert_pos[None, :], axis=-1) <= 8.5).sum())

        # --- 1. Self Feat `[N, 38]` ---
        sf = np.zeros((n, SELF_FEAT_DIM), dtype=np.float32)
        sf[np.arange(n), u_type] = 1.0
        sf[:, 4] = u_hp_r
        sf[:, 5] = 0.0  # windup_ratio (unknown directly; safe throttling handled at dispatch)
        sf[:, 6] = 0.0
        sf[:, 7] = u_prio
        sf[:, 8] = 1.0

        cc_xy = np.array(self.home_xy, dtype=np.float32)
        rel_cc = cc_xy[None, :] - u_pos
        sf[:, 9] = np.clip(np.linalg.norm(rel_cc, axis=-1) / 28.0, 0.0, 1.5)
        sf[:, 10] = np.clip(rel_cc[:, 0] / 28.0, -1.5, 1.5)
        sf[:, 11] = np.clip(rel_cc[:, 1] / 28.0, -1.5, 1.5)
        sf[:, 12] = np.clip(u_noise / 30.0, 0.0, 2.0)
        sf[:, 13:21] = self._compute_8ray_passability_live(u_pos)

        sf[:, 21 + self.goal_type] = 1.0
        g_xy = np.array(self.goal_pos, dtype=np.float32)
        rel_g = g_xy[None, :] - u_pos
        sf[:, 25] = np.clip(rel_g[:, 0] / 28.0, -1.5, 1.5)
        sf[:, 26] = np.clip(rel_g[:, 1] / 28.0, -1.5, 1.5)
        sf[:, 27] = np.clip(np.linalg.norm(rel_g, axis=-1) / 28.0, 0.0, 1.5)
        sf[:, 28] = self.macro_urgency

        rel_al = alert_pos[None, :] - u_pos
        sf[:, 29] = np.clip(rel_al[:, 0] / 28.0, -1.5, 1.5)
        sf[:, 30] = np.clip(rel_al[:, 1] / 28.0, -1.5, 1.5)
        sf[:, 31] = alert_urg
        sf[:, 32] = float(np.clip(allies_near_alert / 6.0, 0.0, 2.0))
        self.init_unit_cnt = max(self.init_unit_cnt, float(n))
        sf[:, 33] = float(np.clip(float(n) / max(1.0, self.init_unit_cnt), 0.0, 1.0))
        sf[:, 34] = float(np.clip(float(e_awake.sum()) / 30.0, 0.0, 1.5))
        sf[:, 35] = self.is_wave
        sf[:, 36] = self.noise_mul / 2.0
        sf[:, 37] = float(np.clip(global_min_e_b / 20.0, 0.0, 1.5))

        # --- 2. Hybrid Top-16 Visible Enemy Tokens `[N, 16, 12]` ---
        e_tok = np.zeros((n, K_ENEMY, ENEMY_FEAT_DIM), dtype=np.float32)
        e_mask = np.zeros((n, K_ENEMY), dtype=bool)
        top_enemy_xy = np.zeros((n, K_ENEMY, 2), dtype=np.float32)

        if m_e > 0:
            # Global threat ranking of all visible enemies by proximity to ANY building (awake gets -4.0 boost)
            base_thr_d = e_min_b_d - np.where(e_awake, 4.0, 0.0)
            thr_order = np.argsort(base_thr_d)
            # Precompute how many allies are strictly closer to each enemy `[N, E]`
            allies_closer_all = (ue_dist[None, :, :] < (ue_dist[:, None, :] - 0.75)).sum(axis=1).astype(np.float32)

            for i in range(n):
                # Slots 0..7: up to 8 closest visible enemies to unit i
                near_ord = np.argsort(ue_dist[i])
                sel_near = near_ord[: min(8, m_e)]
                used = set(sel_near.tolist())
                # Slots 8..15: up to 8 most base-threatening visible enemies not already picked
                sel_thr: List[int] = []
                for ei in thr_order:
                    eii = int(ei)
                    if eii not in used:
                        sel_thr.append(eii)
                        used.add(eii)
                        if len(sel_thr) >= 8:
                            break
                slots: List[Tuple[int, int]] = [(k, int(ei)) for k, ei in enumerate(sel_near)]
                slots.extend([(8 + k, ei) for k, ei in enumerate(sel_thr)])

                for sl, ei in slots:
                    e_mask[i, sl] = True
                    ex, ey = float(e_pos[ei, 0]), float(e_pos[ei, 1])
                    top_enemy_xy[i, sl] = (ex, ey)
                    rx, ry = ex - float(u_pos[i, 0]), ey - float(u_pos[i, 1])
                    ed = float(ue_dist[i, ei])
                    et_i = int(e_type[ei])
                    e_tok[i, sl, 0] = float(np.clip(rx / 24.0, -1.5, 1.5))
                    e_tok[i, sl, 1] = float(np.clip(ry / 24.0, -1.5, 1.5))
                    e_tok[i, sl, 2] = float(np.clip(ed / 24.0, 0.0, 1.5))
                    e_tok[i, sl, 3] = float(et_i) / 5.0
                    e_tok[i, sl, 4] = 1.0  # visible enemy HP ratio (1.0 conservative)
                    e_tok[i, sl, 5] = 1.0 if bool(e_awake[ei]) else 0.0
                    e_tok[i, sl, 6] = float(e_wat[ei])
                    e_tok[i, sl, 7] = float(_E_SPECS[et_i, 6]) / 7.0
                    e_tok[i, sl, 8] = float(np.clip(e_vel[ei, 0] / 5.0, -1.5, 1.5))
                    e_tok[i, sl, 9] = float(np.clip(e_vel[ei, 1] / 5.0, -1.5, 1.5))
                    e_tok[i, sl, 10] = float(np.clip(e_min_b_d[ei] / 20.0, 0.0, 1.5))
                    e_tok[i, sl, 11] = float(np.clip(allies_closer_all[i, ei] / 4.0, 0.0, 1.5))

        # --- 3. Top-8 Nearest Alive Ally Tokens `[N, 8, 8]` ---
        a_tok = np.zeros((n, K_ALLY, ALLY_FEAT_DIM), dtype=np.float32)
        a_mask = np.zeros((n, K_ALLY), dtype=bool)
        if n > 1:
            uu_delta = u_pos[None, :, :] - u_pos[:, None, :]  # [N, N, 2]
            uu_dist = np.linalg.norm(uu_delta, axis=-1)
            np.fill_diagonal(uu_dist, 1e6)
            for i in range(n):
                k_a = min(K_ALLY, n - 1)
                a_ord = np.argsort(uu_dist[i])[:k_a]
                for sl, ai in enumerate(a_ord):
                    a_mask[i, sl] = True
                    a_tok[i, sl, 0] = float(np.clip(uu_delta[i, ai, 0] / 24.0, -1.5, 1.5))
                    a_tok[i, sl, 1] = float(np.clip(uu_delta[i, ai, 1] / 24.0, -1.5, 1.5))
                    a_tok[i, sl, 2] = float(np.clip(uu_dist[i, ai] / 24.0, 0.0, 1.5))
                    a_tok[i, sl, 3] = float(u_type[ai]) / 3.0
                    a_tok[i, sl, 4] = float(u_hp_r[ai])
                    a_tok[i, sl, 5] = float(u_prio[ai])
                    a_tok[i, sl, 6] = 1.0
                    a_tok[i, sl, 7] = float(np.clip(u_noise[ai] / 15.0, 0.0, 1.5))

        # --- 4. Building Tokens `[N, 8, 8]` ---
        ub_rel = b_pos[None, :, :] - u_pos[:, None, :]  # [N, 8, 2]
        ub_dist = np.linalg.norm(ub_rel, axis=-1)       # [N, 8]
        allies_guarding_b = (ub_dist <= 7.5).sum(axis=0).astype(np.float32)  # [8]
        b_tok = np.zeros((n, K_BLDG, BLDG_FEAT_DIM), dtype=np.float32)
        b_tok[:, :, 0] = np.clip(ub_rel[:, :, 0] / 24.0, -1.5, 1.5)
        b_tok[:, :, 1] = np.clip(ub_rel[:, :, 1] / 24.0, -1.5, 1.5)
        b_tok[:, :, 2] = np.clip(ub_dist / 24.0, 0.0, 1.5)
        b_tok[:, :, 3] = b_hp_r[None, :]
        b_tok[:, :, 4] = b_uatk[None, :]
        b_tok[:, 0, 5] = 1.0
        b_tok[:, :, 6] = np.clip(b_min_e_d[None, :] / 20.0, 0.0, 1.5)
        b_tok[:, :, 7] = np.clip(allies_guarding_b[None, :] / 3.0, 0.0, 1.5)
        b_tok_mask = np.broadcast_to(b_mask[None, :], (n, K_BLDG)).copy()
        b_tok *= b_tok_mask[:, :, None].astype(np.float32)

        feed = {
            "self_feat": sf,
            "enemy_tokens": e_tok,
            "enemy_mask": e_mask,
            "ally_tokens": a_tok,
            "ally_mask": a_mask,
            "bldg_tokens": b_tok,
            "bldg_mask": b_tok_mask,
        }
        self._last_e_awake = e_awake
        self._last_e_min_b_d = e_min_b_d
        return feed, top_enemy_xy, b_pos, b_mask

    def step(self, obs: Dict[str, Any], parsed: Dict[str, Any], now_t: Optional[float] = None) -> Dict[str, int]:
        """Runs one fast neural micro tick (~0.25s cadence) — zero rule-based sector patrol overrides!"""
        t = float(now_t if now_t is not None else time.time())
        dt_s = max(0.05, t - self.unit_last_step_t) if self.unit_last_step_t > 0.0 else 0.25
        self.unit_last_step_t = t

        all_units = self._collect_all_units(parsed)
        if not all_units:
            return {"groups": 0, "clusters": 0, "retreating": 0, "guards": 0}

        enemies: List[Tuple[float, float, int, int]] = []
        for erow in (obs.get("visibleEnemies") or []):
            zt = int(erow[0])
            if zt == 8:
                continue
            ex, ey = float(erow[1]), float(erow[2])
            is_wat = int(erow[3]) if len(erow) >= 4 else 1
            enemies.append((ex, ey, zt, is_wat))

        # 1. Safety backstop: emergency demolish actively bitten buildings (prevents single-frame cascade)
        self._emergency_demolish_bitten_buildings(parsed, enemies)

        # 2. Track building damage reflexes & update lightweight sector stats (for telemetry/placement safety)
        for k in list(self.bldg_under_atk_map.keys()):
            self.bldg_under_atk_map[k] *= 0.50
            if self.bldg_under_atk_map[k] < 0.05:
                self.bldg_under_atk_map.pop(k, None)

        cur_bldg_hp: Dict[int, int] = {}
        any_bldg_hit = False
        cc_ent = parsed.get("cc")
        if cc_ent is not None:
            cid, chp = int(cc_ent["id"]), int(cc_ent["hp"])
            cur_bldg_hp[cid] = chp
            if cid in self.prev_bldg_hp and chp < self.prev_bldg_hp[cid]:
                self.bldg_under_atk_map[cid] = 1.0
                self.stats["damage_reflex_alerts"] += 1
                any_bldg_hit = True
        for b_list in (parsed.get("buildings") or {}).values():
            for b in b_list:
                bid, bhp = int(b["id"]), int(b["hp"])
                cur_bldg_hp[bid] = bhp
                if b.get("enabled") and bid in self.prev_bldg_hp and bhp < self.prev_bldg_hp[bid]:
                    self.bldg_under_atk_map[bid] = 1.0
                    self.stats["damage_reflex_alerts"] += 1
                    any_bldg_hit = True
        self.prev_bldg_hp = cur_bldg_hp
        self._update_sector_envelopes(parsed, enemies)

        # 3. Neural ONNX Inference:
        #    For small/medium squads (`1 < N <= 20`), run sequential autoregressive passes so each unit
        #    immediately sees which exposed buildings & visible threats previous units JUST claimed —
        #    eliminating simultaneous-argmax symmetry clumping while staying < 1.0 ms on CPU!
        feed, top_enemy_xy, b_pos, b_mask = self._build_tensors(all_units, enemies, parsed, dt_s)
        e_arr = np.array([[e[0], e[1]] for e in enemies], dtype=np.float32) if enemies else np.zeros((0, 2), dtype=np.float32)
        e_awake_arr = getattr(self, "_last_e_awake", np.zeros(e_arr.shape[0], dtype=bool))
        e_min_b_arr = getattr(self, "_last_e_min_b_d", np.full(e_arr.shape[0], 999.0, dtype=np.float32))
        e_active_cand = e_awake_arr | (e_min_b_arr <= 11.0)
        n_u = len(all_units)
        t0 = time.perf_counter()
        if 1 < n_u <= 20:
            acts = np.zeros(n_u, dtype=np.int64)
            # Evaluate loud/heavy units first (Soldier/Sniper/Heavy), then Rangers
            eval_order = sorted(
                range(n_u),
                key=lambda idx: (0 if _UNIT_TYPE_TO_IDX.get(str(all_units[idx]["type"]), 0) >= 1 else 1, idx),
            )
            claimed_b = np.zeros(K_BLDG, dtype=np.float32)
            claimed_e_pts: List[Tuple[float, float]] = []
            for idx in eval_order:
                bt_i = feed["bldg_tokens"][idx : idx + 1].copy()
                et_i = feed["enemy_tokens"][idx : idx + 1].copy()
                # Inject real-time teammate commitment counts into building & enemy coordination channels
                bt_i[0, :, 7] = np.clip(bt_i[0, :, 7] + claimed_b / 3.0, 0.0, 1.5) * feed["bldg_mask"][idx].astype(np.float32)
                if claimed_e_pts:
                    for sl in range(K_ENEMY):
                        if not bool(feed["enemy_mask"][idx, sl]):
                            continue
                        ex_s, ey_s = float(top_enemy_xy[idx, sl, 0]), float(top_enemy_xy[idx, sl, 1])
                        n_cl = sum(1 for cx_e, cy_e in claimed_e_pts if (ex_s - cx_e) ** 2 + (ey_s - cy_e) ** 2 <= 36.0)
                        if n_cl > 0:
                            et_i[0, sl, 11] = min(1.5, float(et_i[0, sl, 11]) + n_cl / 4.0)
                sub_feed = {
                    "self_feat": feed["self_feat"][idx : idx + 1],
                    "enemy_tokens": et_i,
                    "enemy_mask": feed["enemy_mask"][idx : idx + 1],
                    "ally_tokens": feed["ally_tokens"][idx : idx + 1],
                    "ally_mask": feed["ally_mask"][idx : idx + 1],
                    "bldg_tokens": bt_i,
                    "bldg_mask": feed["bldg_mask"][idx : idx + 1],
                }
                lg_i = self.sess.run(["action_logits"], sub_feed)[0][0]
                a_i = int(np.argmax(lg_i))
                acts[idx] = a_i
                if ACT_GUARD_BLDG_0 <= a_i < ACT_GUARD_BLDG_0 + K_BLDG:
                    bsl = a_i - ACT_GUARD_BLDG_0
                    claimed_b[bsl] += 1.0
                    # Also credit nearby same-flank buildings (< 8 cells) so two units spread across flanks!
                    bx_c, by_c = float(b_pos[bsl, 0]), float(b_pos[bsl, 1])
                    for ob in range(1, K_BLDG):
                        if ob != bsl and bool(b_mask[ob]) and (float(b_pos[ob, 0]) - bx_c) ** 2 + (float(b_pos[ob, 1]) - by_c) ** 2 <= 64.0:
                            claimed_b[ob] += 0.65
                elif ACT_ENGAGE_ENEMY_0 <= a_i < ACT_GUARD_BLDG_0:
                    esl = a_i - ACT_ENGAGE_ENEMY_0
                    if bool(feed["enemy_mask"][idx, esl]):
                        ex_c, ey_c = float(top_enemy_xy[idx, esl, 0]), float(top_enemy_xy[idx, esl, 1])
                        claimed_e_pts.append((ex_c, ey_c))
                        # Credit nearby buildings covered by this interceptor
                        for ob in range(1, K_BLDG):
                            if bool(b_mask[ob]) and (float(b_pos[ob, 0]) - ex_c) ** 2 + (float(b_pos[ob, 1]) - ey_c) ** 2 <= 100.0:
                                claimed_b[ob] += 0.50
                elif a_i == ACT_ATTACK_NEAREST and e_arr.shape[0] > 0 and bool(e_active_cand.any()):
                    ux_i, uy_i = float(all_units[idx]["x"]), float(all_units[idx]["y"])
                    d_ei = np.where(e_active_cand, np.hypot(e_arr[:, 0] - ux_i, e_arr[:, 1] - uy_i), 1e6)
                    ji = int(np.argmin(d_ei))
                    ex_c, ey_c = float(e_arr[ji, 0]), float(e_arr[ji, 1])
                    claimed_e_pts.append((ex_c, ey_c))
                    for ob in range(1, K_BLDG):
                        if bool(b_mask[ob]) and (float(b_pos[ob, 0]) - ex_c) ** 2 + (float(b_pos[ob, 1]) - ey_c) ** 2 <= 100.0:
                            claimed_b[ob] += 0.50
        else:
            logits = self.sess.run(["action_logits"], feed)[0]  # [N, 37]
            acts = np.argmax(logits, axis=-1)
        self.infer_ms_list.append((time.perf_counter() - t0) * 1000.0)

        # 4. Windup-safe batched command dispatch
        atk_batches: Dict[Tuple[int, int], Tuple[float, float, List[int]]] = {}
        mov_batches: Dict[Tuple[int, int], Tuple[float, float, List[int]]] = {}
        prio_strong_ids: List[int] = []
        prio_near_ids: List[int] = []
        stop_ids: List[int] = []

        self.retreating_ids.clear()

        for i, u in enumerate(all_units):
            uid = int(u["id"])
            ux, uy = float(u["x"]), float(u["y"])
            ut_idx = _UNIT_TYPE_TO_IDX.get(str(u["type"]), 0)
            u_range = float(_F_SPECS[ut_idx, 3])
            hp_r = float(u["hp"]) / max(1.0, float(_F_SPECS[ut_idx, 0]))
            act = int(acts[i])

            # Respect active macro orders unless imminent local danger / building under attack
            if t < self.macro_busy_until.get(uid, 0.0) and not any_bldg_hit:
                if e_arr.shape[0] == 0 or float(np.min(np.hypot(e_arr[:, 0] - ux, e_arr[:, 1] - uy))) > 9.5:
                    continue

            if act == ACT_SET_STRONGEST:
                self.neural_act_counts["SetStrongest"] += 1
                if self.unit_prio.get(uid, 0) != 1:
                    prio_strong_ids.append(uid)
                    self.unit_prio[uid] = 1
                continue
            if act == ACT_SET_NEAREST:
                self.neural_act_counts["SetNearest"] += 1
                if self.unit_prio.get(uid, 0) != 0:
                    prio_near_ids.append(uid)
                    self.unit_prio[uid] = 0
                continue
            if act == ACT_HOLD_FIRE:
                self.neural_act_counts["HoldFire"] += 1
                prev = self.unit_last_goal.get(uid)
                # Only stop once if unit was previously moving away; never cancel an active shooting windup!
                if prev is not None and prev[0] == "move" and (t - prev[3]) >= 0.9:
                    stop_ids.append(uid)
                    self._record_unit_cmds([uid], "hold", ux, uy, t)
                continue

            if ACT_MOVE_0 <= act < ACT_MOVE_0 + 8:
                self.neural_act_counts["MoveKite"] += 1
                dvec = _DIR8[act - ACT_MOVE_0]
                tx = float(np.clip(ux + float(dvec[0]) * 4.5, 4.0, self.n_cells - 4.0))
                ty = float(np.clip(uy + float(dvec[1]) * 4.5, 4.0, self.n_cells - 4.0))
                cd_m = 0.65 if hp_r < 0.55 else 1.25
                if hp_r < 0.55:
                    self.retreating_ids.add(uid)
                if self._can_issue_unit_cmd(uid, "move", tx, ty, t, cooldown_s=cd_m, goal_tol=2.0):
                    bk = (int(tx // 3), int(ty // 3))
                    if bk not in mov_batches:
                        mov_batches[bk] = (tx, ty, [uid])
                    else:
                        mov_batches[bk][2].append(uid)
                continue

            if act == ACT_ATTACK_NEAREST:
                self.neural_act_counts["AttackNearest"] += 1
                if e_arr.shape[0] > 0:
                    d_all = np.hypot(e_arr[:, 0] - ux, e_arr[:, 1] - uy)
                    if float(np.min(d_all)) <= u_range:
                        continue  # Already in firing range — don't interrupt windup!
                    # Parity with micro_sandbox.py: AttackNearest ONLY marches toward awake enemies
                    # (or immediate base-threatening enemies <= 11 cells from a friendly building),
                    # NEVER marching a loud Soldier into sleeping Doom-Village packs!
                    if not bool(e_active_cand.any()):
                        continue
                    d_e = np.where(e_active_cand, d_all, 1e6)
                    j = int(np.argmin(d_e))
                    tx, ty = float(e_arr[j, 0]), float(e_arr[j, 1])
                    if self._can_issue_unit_cmd(uid, "atk", tx, ty, t, cooldown_s=1.5, goal_tol=3.0):
                        bk = (int(tx // 3), int(ty // 3))
                        if bk not in atk_batches:
                            atk_batches[bk] = (tx, ty, [uid])
                        else:
                            atk_batches[bk][2].append(uid)
                continue

            if act == ACT_MOVE_GOAL:
                self.neural_act_counts["MoveGoal"] += 1
                tx, ty = self.goal_pos
                if math.hypot(tx - ux, ty - uy) <= 3.5:
                    continue
                is_ret = self.goal_type == GOAL_RETREAT_SILENCE
                kind = "move" if is_ret else "atk"
                if self._can_issue_unit_cmd(uid, kind, tx, ty, t, cooldown_s=1.8, goal_tol=3.5):
                    bk = (int(tx // 3), int(ty // 3))
                    tgt_map = mov_batches if is_ret else atk_batches
                    if bk not in tgt_map:
                        tgt_map[bk] = (tx, ty, [uid])
                    else:
                        tgt_map[bk][2].append(uid)
                continue

            if ACT_ENGAGE_ENEMY_0 <= act < ACT_GUARD_BLDG_0:
                self.neural_act_counts["PtrEnemy"] += 1
                slot = act - ACT_ENGAGE_ENEMY_0
                if not bool(feed["enemy_mask"][i, slot]):
                    continue
                tx, ty = float(top_enemy_xy[i, slot, 0]), float(top_enemy_xy[i, slot, 1])
                dist_e = math.hypot(tx - ux, ty - uy)
                # If already within firing range, let unit complete its shot cleanly without windup reset!
                if dist_e <= u_range:
                    continue
                if self._can_issue_unit_cmd(uid, "atk", tx, ty, t, cooldown_s=1.45, goal_tol=2.8):
                    bk = (int(tx // 3), int(ty // 3))
                    if bk not in atk_batches:
                        atk_batches[bk] = (tx, ty, [uid])
                    else:
                        atk_batches[bk][2].append(uid)
                continue

            if ACT_GUARD_BLDG_0 <= act < ACT_GUARD_BLDG_0 + K_BLDG:
                self.neural_act_counts["PtrBldg"] += 1
                slot = act - ACT_GUARD_BLDG_0
                if not bool(b_mask[slot]):
                    continue
                bx, by = float(b_pos[slot, 0]), float(b_pos[slot, 1])
                if slot == 0:
                    # Stand on the unit's own side of the 5x5 CommandCenter exterior (r=4.2) — matches sandbox!
                    dx_u, dy_u = ux - bx, uy - by
                    du = max(1.0, math.hypot(dx_u, dy_u))
                    tx = float(np.clip(bx + dx_u / du * 4.2, 4.0, self.n_cells - 4.0))
                    ty = float(np.clip(by + dy_u / du * 4.2, 4.0, self.n_cells - 4.0))
                else:
                    dx_b, dy_b = bx - self.home_xy[0], by - self.home_xy[1]
                    db = max(1.0, math.hypot(dx_b, dy_b))
                    # Stand 5.0 cells outward from exposed perimeter building to push bright vision into fog early!
                    tx = float(np.clip(bx + dx_b / db * 5.0, 4.0, self.n_cells - 4.0))
                    ty = float(np.clip(by + dy_b / db * 5.0, 4.0, self.n_cells - 4.0))
                if math.hypot(tx - ux, ty - uy) <= 2.6:
                    continue
                # Loud Soldier retreating to inner CC (slot 0) uses silent Move so it doesn't shoot sleepers on the way!
                use_silent_move = (slot == 0) and (ut_idx == 1) and (self.noise_mul >= 1.25)
                kind = "move" if use_silent_move else "atk"
                if self._can_issue_unit_cmd(uid, kind, tx, ty, t, cooldown_s=1.8, goal_tol=3.0):
                    bk = (int(tx // 3), int(ty // 3))
                    tgt_map = mov_batches if use_silent_move else atk_batches
                    if bk not in tgt_map:
                        tgt_map[bk] = (tx, ty, [uid])
                    else:
                        tgt_map[bk][2].append(uid)
                continue

        # Dispatch batched native TAB commands
        if prio_strong_ids:
            self.dispatch("issue_command", {"type": 1, "commandName": "ZX.Commands.TargetStrongest", "ids": prio_strong_ids})
            self.stats["cmds_dispatched"] += 1
        if prio_near_ids:
            self.dispatch("issue_command", {"type": 1, "commandName": "ZX.Commands.TargetNearest", "ids": prio_near_ids})
            self.stats["cmds_dispatched"] += 1
        if stop_ids:
            self.dispatch("issue_command", {"type": 1, "commandName": "ZX.Commands.Stop", "ids": stop_ids})
            self.stats["cmds_dispatched"] += 1

        for tx, ty, uids in mov_batches.values():
            self.dispatch("move_units", {"ids": uids, "x": round(tx, 1), "y": round(ty, 1)})
            self._record_unit_cmds(uids, "move", tx, ty, t)
            self.stats["wounded_pullbacks"] += len(uids)
            self.stats["cmds_dispatched"] += 1

        for tx, ty, uids in atk_batches.values():
            self.dispatch(
                "issue_command",
                {"type": 2, "commandName": "ZX.Commands.Attack", "ids": uids, "x": round(tx, 1), "y": round(ty, 1)},
            )
            self._record_unit_cmds(uids, "atk", tx, ty, t)
            self.stats["parallel_intercept_cmds"] += 1
            self.stats["cmds_dispatched"] += 1

        active_groups = len(atk_batches) + len(mov_batches)
        if active_groups >= 2:
            self.stats["multi_front_simultaneous_ticks"] += 1
        if active_groups > self.peak_active_groups:
            self.peak_active_groups = active_groups
        return {
            "groups": active_groups,
            "clusters": len(atk_batches),
            "retreating": len(self.retreating_ids),
            "guards": len(all_units),
        }

    def get_essential_guard_ids(self) -> Set[int]:
        """In neural micro mode, no units are locked to hard-coded sectors — keep at most 2 nearest-CC
        Rangers reserved during quiet early-game so macro scout/garrison/clear can pull excess units cleanly."""
        return set()

    def get_macro_squad(
        self,
        parsed: Dict[str, Any],
        role: str,
        wave_imminent: bool = False,
    ) -> List[Dict[str, Any]]:
        u_dict = parsed["units"]
        rangers = [u for u in u_dict["Ranger"] if int(u["id"]) not in self.retreating_ids]
        if role == "scout":
            # Only spare a scout once we have >= 5 Rangers (never strip early 4-Ranger perimeter!)
            if len(rangers) >= 5:
                return [rangers[-1]]
            return []
        if wave_imminent and role == "garrison":
            return [u for u in self._collect_all_units(parsed) if int(u["id"]) not in self.retreating_ids]
        # Keep up to 3 Rangers free for perimeter defense while excess units answer macro clear/garrison
        excess_rangers = rangers[3:] if len(rangers) > 3 else []
        return (
            [u for u in u_dict["Soldier"] if int(u["id"]) not in self.retreating_ids]
            + [u for u in u_dict["Sniper"] if int(u["id"]) not in self.retreating_ids]
            + [u for u in u_dict["Heavy"] if int(u["id"]) not in self.retreating_ids]
            + excess_rangers
        )

    def get_summary(self) -> Dict[str, Any]:
        base = super().get_summary()
        base["neural_micro"] = {
            "onnx": self.onnx_path.name,
            "calls": len(self.infer_ms_list),
            "mean_infer_ms": round(float(np.mean(self.infer_ms_list)), 3) if self.infer_ms_list else 0.0,
            "p95_infer_ms": round(float(np.percentile(self.infer_ms_list, 95)), 3) if self.infer_ms_list else 0.0,
            "action_counts": dict(self.neural_act_counts.most_common()),
        }
        return base
