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
from .natural_chokes import (
    NaturalChoke,
    extract_fog_honest_natural_chokes,
    snap_sector_anchors_to_natural_chokes,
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
    GOAL_CLEAR_PUSH,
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

# Exact vanilla per-unit `(max_hp, range, activity, windup_s, cd_s)` (`vanilla_zxrules_full.json` & `micro_sandbox.py`)
_LIVE_UNIT_SPECS: Dict[str, Tuple[float, float, float, float, float]] = {
    "Ranger": (60.0, 6.0, 1.0, 0.20, 0.80),
    "SoldierRegular": (120.0, 5.0, 3.0, 0.20, 0.30),
    "Sniper": (150.0, 8.0, 10.0, 1.66, 0.54),
    "Lucifer": (500.0, 3.5, 10.0, 0.05, 0.45),
    "Thanatos": (250.0, 10.0, 500.0, 2.46, 0.54),
    "Titan": (800.0, 9.0, 20.0, 0.08, 0.12),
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
    "WatchTowerWood": 800.0,
    "WatchTowerStone": 2000.0,
    "TrapStakes": 150.0,
    "TrapBlades": 350.0,
}

# Legacy v2 `zt -> e_type` (0..4, `/5.0` & `/7.0`) vs Micro v3 `zt -> e_type` (0..7, `/7.0` & `/10.0`, incl. Mutant/Giant/DoomVillage)
_LIVE_ZT_TO_ETYPE: Dict[int, int] = {
    0: 0,  # Weak / Walker (0.40 c/s, 35 HP, WatchRange 5)
    1: 1,  # Medium / Worker (1.75 c/s Runner, 45 HP, WatchRange 6)
    2: 1,  # Dressed Runner (1.75 c/s, 80 HP, WatchRange 6)
    3: 2,  # Chubby / Strong
    4: 3,  # Venom
    5: 4,  # Harpy
    6: 4,  # Mutant (v2 collapsed to Harpy)
    7: 2,  # Giant (v2 collapsed to Chubby)
}
_LIVE_ZT_TO_ETYPE_V3: Dict[int, int] = {
    0: 0,  # Weak / Walker
    1: 1,  # Medium / Worker Runner
    2: 1,  # Dressed Runner
    3: 2,  # Chubby
    4: 3,  # Venom
    5: 4,  # Harpy
    6: 5,  # Mutant (4000 HP, 6.0 c/s, Watch=12, ActAware=10)
    7: 6,  # Giant (10000 HP, 4.0 c/s, Watch=10, ActAware=0 DEAF!)
    8: 7,  # DoomVillage (CInfectionNest, 1000 HP, Watch=8, ActAware=6)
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
        v3_mode: Optional[bool] = None,
        fog_rays: Optional[bool] = None,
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
        stem_lo = self.onnx_path.stem.lower()
        self.v4_mode: bool = "v4" in stem_lo
        self.v4_4_mode: bool = any(tag in stem_lo for tag in ("v4_4", "v4_5", "v4_6", "v5"))
        self.fog_rays: bool = self.v4_4_mode if fog_rays is None else bool(fog_rays)
        self.v3_mode: bool = (("v3" in stem_lo) or self.v4_mode) if v3_mode is None else bool(v3_mode)
        self._last_sector_min_ed: np.ndarray = np.full(K_BLDG, 999.0, dtype=np.float32)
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

        # Macro goal conditioning state (default fallback + per-unit multi-squad goal overrides!)
        self.goal_type: int = GOAL_PATROL_DEFEND
        self.goal_pos: Tuple[float, float] = (self.home_xy[0], self.home_xy[1])
        self.macro_urgency: float = 0.50
        self.is_wave: float = 0.0
        self._goal_expire_t: Optional[float] = None
        self._pending_goal_dur_s: Optional[float] = None
        # uid -> (goal_type, gx, gy, urgency, expire_t_or_None)
        self.unit_goals: Dict[int, Tuple[int, float, float, float, Optional[float]]] = {}

        # Per-unit & frame-to-frame runtime tracking (exact 4x4 `LayerActivity` macro-cell mirror)
        self.unit_prio: Dict[int, int] = {}
        self.unit_prio_last_t: Dict[int, float] = {}
        self._unit_last_neural_act: Dict[int, str] = {}
        self.unit_prev_pos: Dict[int, Tuple[float, float]] = {}
        self.unit_windup_est: Dict[int, float] = {}
        self.unit_cd_est: Dict[int, float] = {}
        self.macro_cell_activity: Dict[Tuple[int, int], int] = {}
        self._noise_decay_accum_s: float = 0.0
        self.unit_last_step_t: Optional[float] = None
        self.prev_enemies_xy: Optional[np.ndarray] = None
        # Per-entity-ID sub-cell velocity tracker: eid -> (last_x, last_y, last_t, anc_x, anc_y, anc_t, vx_ema, vy_ema)
        self._enemy_track: Dict[int, Tuple[float, float, float, float, float, float, float, float]] = {}
        self.bldg_under_atk_map: Dict[int, float] = {}
        self._pickup_first_try: Dict[Tuple[float, float], float] = {}
        self._pickup_blacklist_until: Dict[Tuple[float, float], float] = {}
        self._last_b_kind_code: np.ndarray = np.zeros(K_BLDG, dtype=np.float32)
        # Fog-honest natural chokepoint anchor cache & rolling sector watch timestamps
        self._cached_nat_chokes: List[NaturalChoke] = []
        self._nat_choke_last_t: float = -1e9
        self._last_slot_is_choke: np.ndarray = np.zeros(K_BLDG, dtype=bool)
        self._sector_last_watched_t: np.ndarray = np.zeros(K_BLDG, dtype=np.float64)

        # Telemetry
        self.infer_ms_list: List[float] = []
        self.neural_act_counts: Counter = Counter()
        self.move_mode_counts: Counter = Counter()
        self.init_unit_cnt: float = 5.0

    def _reset_clock_state(self) -> None:
        super()._reset_clock_state()
        self._enemy_track.clear()
        self.bldg_under_atk_map.clear()
        self._pickup_first_try.clear()
        self._pickup_blacklist_until.clear()
        self._cached_nat_chokes.clear()
        self._nat_choke_last_t = -1e9
        self._last_slot_is_choke[:] = False
        self._sector_last_watched_t[:] = 0.0
        self.unit_prio.clear()
        self.unit_prio_last_t.clear()
        self._unit_last_neural_act.clear()
        self.unit_prev_pos.clear()
        self.unit_windup_est.clear()
        self.unit_cd_est.clear()
        self.macro_cell_activity.clear()
        self._noise_decay_accum_s = 0.0
        self.prev_enemies_xy = None
        self.unit_last_step_t = None
        self._goal_expire_t = None
        self._pending_goal_dur_s = None
        self.unit_goals.clear()

    def set_unit_goals(
        self,
        unit_ids: List[int],
        goal_type: int,
        gx: float,
        gy: float,
        urgency: float = 0.72,
        duration_s: Optional[float] = None,
    ) -> None:
        """Assigns an independent `(goal_type, gx, gy, urgency)` to a specific squad of unit IDs
        while leaving all other units on `GOAL_PATROL_DEFEND` or their own active squad goals!"""
        gt = int(np.clip(goal_type, 0, 3))
        urg = float(np.clip(urgency, 0.0, 1.0))
        exp_t: Optional[float] = None
        if duration_s is not None and duration_s > 0.0:
            if self.unit_last_step_t is not None:
                exp_t = float(self.unit_last_step_t) + float(duration_s)
            else:
                exp_t = -float(duration_s)  # Negative sentinel resolved on first `step()` clock tick
        for uid in unit_ids:
            self.unit_goals[int(uid)] = (gt, float(gx), float(gy), urg, exp_t)

    def clear_unit_goals(self, unit_ids: Optional[List[int]] = None) -> None:
        if unit_ids is None:
            self.unit_goals.clear()
        else:
            for uid in unit_ids:
                self.unit_goals.pop(int(uid), None)

    def _resolve_unit_goal(self, uid: int) -> Tuple[int, float, float, float]:
        ug = self.unit_goals.get(int(uid))
        if ug is not None:
            return ug[0], ug[1], ug[2], ug[3]
        return self.goal_type, self.goal_pos[0], self.goal_pos[1], self.macro_urgency

    def set_macro_goal(
        self,
        goal_type: int,
        gx: float,
        gy: float,
        urgency: float = 0.6,
        is_wave: bool = False,
        duration_s: Optional[float] = None,
    ) -> None:
        self.goal_type = int(np.clip(goal_type, 0, 3))
        self.goal_pos = (float(gx), float(gy))
        self.macro_urgency = float(np.clip(urgency, 0.0, 1.0))
        self.is_wave = 1.0 if is_wave else 0.0
        if duration_s is not None and duration_s > 0.0:
            if self.unit_last_step_t is not None:
                self._goal_expire_t = float(self.unit_last_step_t) + float(duration_s)
                self._pending_goal_dur_s = None
            else:
                self._pending_goal_dur_s = float(duration_s)
                self._goal_expire_t = None
        else:
            self._goal_expire_t = None
            self._pending_goal_dur_s = None

    def _compute_8ray_passability_live(
        self,
        u_pos: np.ndarray,
        explored32: Optional[Any] = None,
    ) -> np.ndarray:
        """Exact 1:1 counterpart to `BatchMicroSandbox._compute_8ray_passability()` using live terrain/objects
        (and live `explored32` fog-of-war lookahead `[6.0, 10.5, 15.0]` cells in Micro v4_4+: obstacle=0.0,
        unexplored black fog=`0.30`, explored safe=`1.0`)."""
        n = u_pos.shape[0]
        if self.blocked_mask is None and (not (self.fog_rays and explored32 is not None)):
            return np.ones((n, 8), dtype=np.float32)
        h, w = self.blocked_mask.shape if self.blocked_mask is not None else (int(self.n_cells), int(self.n_cells))
        dists = np.array([2.5, 5.5, 9.0], dtype=np.float32)
        # pts: [N, 8, 3, 2]
        pts = u_pos[:, None, None, :] + _DIR8[None, :, None, :] * dists[None, None, :, None]
        ix = np.rint(pts[..., 0]).astype(np.int32)
        iy = np.rint(pts[..., 1]).astype(np.int32)
        in_b = (ix >= 2) & (ix < w - 2) & (iy >= 2) & (iy < h - 2)
        cx = np.clip(ix, 0, w - 1)
        cy = np.clip(iy, 0, h - 1)
        clear = in_b & (~self.blocked_mask[cy, cx]) if self.blocked_mask is not None else in_b
        clear_mean = clear.astype(np.float32).mean(axis=-1)
        if self.fog_rays and explored32 is not None:
            exp_arr = np.asarray(explored32, dtype=np.float32)
            if exp_arr.size == 1024:
                exp32 = exp_arr.reshape(32, 32)
                fog_dists = np.array([6.0, 10.5, 15.0], dtype=np.float32)
                fpts = u_pos[:, None, None, :] + _DIR8[None, :, None, :] * fog_dists[None, None, :, None]
                fix = np.rint(fpts[..., 0]).astype(np.int32)
                fiy = np.rint(fpts[..., 1]).astype(np.int32)
                fin_b = (fix >= 2) & (fix < w - 2) & (fiy >= 2) & (fiy < h - 2)
                scale = 32.0 / max(1.0, float(self.n_cells))
                ex_i = np.clip((fpts[..., 0] * scale).astype(np.int32), 0, 31)
                ey_i = np.clip((fpts[..., 1] * scale).astype(np.int32), 0, 31)
                # Accept either 0..100 raw percentages (`>= 25.0`) or 0..1 normalized floats (`>= 0.25`)
                # so barely-grazed 8x8 frontier corners (85-95% black fog) still warn `0.30` like 4x4 sandbox cells!
                exp_thr = 25.0 if float(np.max(exp32)) > 1.5 else 0.25
                pt_exp = (exp32[ey_i, ex_i] >= exp_thr) & fin_b
                fog_mean = np.where(pt_exp, 1.0, 0.30).astype(np.float32).mean(axis=-1)
                return clear_mean * fog_mean
        return clear_mean

    def _select_top_buildings(
        self,
        parsed: Dict[str, Any],
        e_pos: np.ndarray,
        e_vel: Optional[np.ndarray] = None,
        raw_pickups: Optional[List[Any]] = None,
        e_type: Optional[np.ndarray] = None,
        explored32: Optional[Any] = None,
        now_t: float = 0.0,
    ) -> Tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
        """Selects Slot 0 = CC + up to 7 most exposed/threatened alive buildings, kill-zones, or pickups (`K_BLDG = 8`).

        Returns `(b_pos [8,2], b_hp_ratio [8], b_under_atk [8], b_mask [8], b_ids [8], b_kind_code [8])`.
        Channel-5 semantic codes (1:1 with `BatchMicroSandbox.get_obs()`):
          `+1.0` = CommandCenter, `0.0` = Civil, `-1.0` = TrapStakes/TrapBlades, `+0.5` = Ballista/Turret, `-0.5` = Pickup.
        """
        b_pos = np.zeros((K_BLDG, 2), dtype=np.float32)
        b_hp_r = np.zeros(K_BLDG, dtype=np.float32)
        b_uatk = np.zeros(K_BLDG, dtype=np.float32)
        b_mask = np.zeros(K_BLDG, dtype=bool)
        b_ids = np.full(K_BLDG, -1, dtype=np.int64)
        b_kind_code = np.zeros(K_BLDG, dtype=np.float32)

        cc = parsed.get("cc")
        if cc is not None:
            cid = int(cc["id"])
            b_pos[0] = (float(cc["x"]), float(cc["y"]))
            b_hp_r[0] = float(np.clip(float(cc["hp"]) / 5000.0, 0.0, 1.0))
            b_uatk[0] = float(self.bldg_under_atk_map.get(cid, 0.0))
            b_mask[0] = True
            b_ids[0] = cid
            b_kind_code[0] = 1.0
        else:
            b_pos[0] = self.home_xy
            b_hp_r[0] = 1.0
            b_mask[0] = True
            b_kind_code[0] = 1.0

        # Score candidate non-CC, non-wall buildings by threat + outward exposure (with angular diversity!)
        hx, hy = self.home_xy
        bldgs_map = parsed.get("buildings") or {}
        cands: List[Tuple[float, float, float, float, float, int, float]] = []
        skip_types = {"CommandCenter", "WallWood", "WallStone", "GateWood", "GateStone", "TrapStakes", "TrapBlades"}
        turret_types = {"Ballista", "ShockingTower", "Executor"}
        for btype, blist in bldgs_map.items():
            if btype in skip_types:
                continue
            mhp = _BLDG_MAX_HP.get(btype, 120.0)
            kcode = 0.5 if btype in turret_types else 0.0
            for b in blist:
                bid = int(b["id"])
                bx, by = float(b["x"]), float(b["y"])
                hpr = float(np.clip(float(b["hp"]) / mhp, 0.0, 1.0))
                ua = float(self.bldg_under_atk_map.get(bid, 0.0))
                d_cc = math.hypot(bx - hx, by - hy)
                if e_pos.shape[0] > 0:
                    dx_eb = bx - e_pos[:, 0]
                    dy_eb = by - e_pos[:, 1]
                    d_eb = np.hypot(dx_eb, dy_eb)
                    eff_eb = d_eb
                    if e_vel is not None and e_vel.shape[0] == e_pos.shape[0]:
                        app_eb = (e_vel[:, 0] * dx_eb + e_vel[:, 1] * dy_eb) / np.maximum(0.5, d_eb)
                        eff_eb = np.where(app_eb >= 0.10, np.maximum(0.0, d_eb - 5.0), d_eb)
                    min_ed = float(np.min(eff_eb))
                else:
                    min_ed = 40.0
                # Highest score: under attack -> enemy close -> outermost perimeter building/turret
                turret_bon = 6.0 if (kcode > 0.25 and min_ed <= 22.0) else 0.0
                score = ua * 50.0 + max(0.0, 22.0 - min_ed) * 2.0 + min(22.0, d_cc) * 0.45 + turret_bon
                cands.append((score, bx, by, hpr, ua, bid, kcode))

        # Aggregate alive TrapStakes / TrapBlades into a single kill-zone centroid token (`kcode = -1.0`)
        traps_alive = [
            (bt, b) for bt in ("TrapStakes", "TrapBlades") for b in (bldgs_map.get(bt) or []) if b.get("enabled", True)
        ]
        trap_entry: Optional[Tuple[float, float, float, float, int, float]] = None
        if traps_alive:
            tx = float(np.mean([float(t["x"]) for _bt, t in traps_alive]))
            ty = float(np.mean([float(t["y"]) for _bt, t in traps_alive]))
            thp = float(np.clip(np.mean([float(t["hp"]) / _BLDG_MAX_HP.get(bt, 150.0) for bt, t in traps_alive]), 0.0, 1.0))
            trap_entry = (tx, ty, thp, 0.0, int(traps_alive[0][1]["id"]), -1.0)

        # Optional Micro v3/v4 Ground Pickup token (`kcode = -0.5`): closest non-blacklisted visible crate within safe base radius
        # (fog-honest trap filter: `e_type >= 1` includes 1.75c/s Runners + Specials + Bosses within 9.5c, or >=3 Walkers within 5.5c,
        # and caps skeleton <=6-unit opening crate radius at 17.5c with 0 enemies within 5.0c so Day 1-3 Rangers never suicide!)
        pickup_entry: Optional[Tuple[float, float, float, float, int, float]] = None
        if self.v3_mode and raw_pickups:
            cur_t_pk = float(self.unit_last_step_t) if self.unit_last_step_t is not None else 0.0
            n_units_pk = sum(len(v) for v in (parsed.get("units") or {}).values())
            is_skel_pk = n_units_pk > 0 and n_units_pk <= 6
            best_pk_d = 17.5 if (self.v4_mode and is_skel_pk) else 26.0
            for pk in raw_pickups:
                px_k, py_k = float(pk[1]), float(pk[2])
                p_key = (round(px_k, 1), round(py_k, 1))
                if cur_t_pk < self._pickup_blacklist_until.get(p_key, -1e9):
                    continue
                if self.v4_mode and e_pos.shape[0] > 0:
                    d_pk_e = np.hypot(e_pos[:, 0] - px_k, e_pos[:, 1] - py_k)
                    if is_skel_pk and bool((d_pk_e <= 5.0).any()):
                        continue
                    if int((d_pk_e <= 5.5).sum()) >= 3:
                        continue
                    if e_type is not None and e_type.shape[0] == e_pos.shape[0]:
                        if bool(((e_type >= 1) & (d_pk_e <= 9.5)).any()):
                            continue
                d_h = math.hypot(px_k - hx, py_k - hy)
                if d_h < best_pk_d:
                    best_pk_d = d_h
                    pickup_entry = (px_k, py_k, 1.0, 0.0, -2, -0.5)

        n_special_b = (1 if trap_entry is not None else 0) + (1 if pickup_entry is not None else 0)
        max_civil = max(1, (K_BLDG - 1) - n_special_b)
        self._last_sector_min_ed = np.full(K_BLDG, 999.0, dtype=np.float32)
        self._last_slot_is_choke[:] = False

        if self.v4_mode:
            # Micro v4 1:1 360-degree Colony Sector-Envelope Tokenization + Fog-Honest Natural Chokepoint Snapping:
            # Partition 360 deg around CC into `max_civil` equal angular sectors so ANY number of buildings (0..100+)
            # projects onto `bldg_tokens [N, 8, 8]` with zero angular blind spots; when an explored cliff/lake narrow
            # chokepoint encloses a calm open sector, snap that sector's watch anchor directly to the bottleneck mouth!
            active_turrets: List[Tuple[float, float]] = [
                (float(tb["x"]), float(tb["y"]))
                for tt in turret_types
                for tb in (bldgs_map.get(tt) or [])
                if tb.get("enabled", True)
            ]
            sec_step = (2.0 * math.pi) / float(max_civil)
            sec_items: List[List[Tuple[float, float, float, float, int, float, float, float]]] = [[] for _ in range(max_civil)]
            for _sc, bx, by, hpr, ua, bid, kcode in cands:
                ang_b = math.atan2(by - hy, bx - hx)
                s_idx = int(math.floor(((ang_b + math.pi) / (2.0 * math.pi)) * max_civil)) % max_civil
                d_cc_b = math.hypot(bx - hx, by - hy)
                min_ed_b = float(np.min(np.hypot(bx - e_pos[:, 0], by - e_pos[:, 1]))) if e_pos.shape[0] > 0 else 999.0
                sec_items[s_idx].append((d_cc_b, bx, by, hpr, ua, bid, kcode, min_ed_b))

            sec_outer_r = [max((it[0] for it in sec_items[s]), default=6.0) for s in range(max_civil)]
            if self.blocked_mask is not None and (now_t - self._nat_choke_last_t >= 4.0 or not self._cached_nat_chokes):
                max_col_r = max(sec_outer_r) if sec_outer_r else 12.0
                self._cached_nat_chokes = extract_fog_honest_natural_chokes(
                    self.blocked_mask,
                    cc_xy=(hx, hy),
                    explored_mask=explored32,
                    min_r=7.5,
                    max_r=min(46.0, max(24.0, max_col_r + 12.0)),
                    max_choke_width=12.0,
                )
                self._nat_choke_last_t = now_t
            med_r = float(np.median(sec_outer_r)) if sec_outer_r else 10.0
            snapped_chokes = snap_sector_anchors_to_natural_chokes(
                self._cached_nat_chokes,
                cc_xy=(hx, hy),
                sector_outer_r=sec_outer_r,
                n_sectors=max_civil,
                max_anchor_r=min(30.0, max(20.0, med_r + 10.0)),
            )

            next_slot = 1
            for s_idx in range(max_civil):
                if next_slot >= K_BLDG:
                    break
                items = sec_items[s_idx]
                nat_ch = snapped_chokes[s_idx] if s_idx < len(snapped_chokes) else None
                if items:
                    # Outermost structure in this angular sector defines the building rim; if a real explored narrow
                    # natural chokepoint sits just outside this calm sector (no building actively under attack inside),
                    # anchor the sector watch point directly at the narrow bottleneck mouth!
                    outer = max(items, key=lambda it: it[0])
                    _, bx_o, by_o, _, _, bid_o, kcode_o, _ = outer
                    min_hpr = min(it[3] for it in items)
                    max_ua = max(it[4] for it in items)
                    min_ed_sec = min(it[7] for it in items)
                    use_choke = (nat_ch is not None) and (max_ua < 0.25) and (min_ed_sec > 7.5) and (kcode_o <= 0.25)
                    ax_o = nat_ch.x if use_choke and nat_ch is not None else bx_o
                    ay_o = nat_ch.y if use_choke and nat_ch is not None else by_o
                    if use_choke and e_pos.shape[0] > 0:
                        min_ed_ch = float(np.min(np.hypot(ax_o - e_pos[:, 0], ay_o - e_pos[:, 1])))
                        min_ed_sec = min(min_ed_sec, min_ed_ch)
                    is_twr_cov = (kcode_o > 0.25) or any(
                        (ax_o - tx_a) ** 2 + (ay_o - ty_a) ** 2 <= 72.25 for tx_a, ty_a in active_turrets
                    )
                    b_pos[next_slot] = (ax_o, ay_o)
                    b_hp_r[next_slot] = min_hpr
                    b_uatk[next_slot] = max_ua
                    b_mask[next_slot] = True
                    b_ids[next_slot] = -1 if use_choke else bid_o
                    b_kind_code[next_slot] = 0.5 if is_twr_cov else 0.0
                    self._last_sector_min_ed[next_slot] = min_ed_sec
                    self._last_slot_is_choke[next_slot] = bool(use_choke)
                    next_slot += 1
                else:
                    # Unexpanded open flank around CC: prefer a real explored narrow natural chokepoint if present,
                    # else emit a walkable r=5.8 CC-perimeter watch anchor unless blocked by cliff/water!
                    if nat_ch is not None:
                        min_ed_w = float(np.min(np.hypot(nat_ch.x - e_pos[:, 0], nat_ch.y - e_pos[:, 1]))) if e_pos.shape[0] > 0 else 999.0
                        is_twr_w = any((nat_ch.x - tx_a) ** 2 + (nat_ch.y - ty_a) ** 2 <= 72.25 for tx_a, ty_a in active_turrets)
                        b_pos[next_slot] = (nat_ch.x, nat_ch.y)
                        b_hp_r[next_slot] = 1.0
                        b_uatk[next_slot] = 0.0
                        b_mask[next_slot] = True
                        b_ids[next_slot] = -1
                        b_kind_code[next_slot] = 0.5 if is_twr_w else 0.0
                        self._last_sector_min_ed[next_slot] = min_ed_w
                        self._last_slot_is_choke[next_slot] = True
                        next_slot += 1
                        continue
                    c_ang = -math.pi + (s_idx + 0.5) * sec_step
                    wx = float(np.clip(hx + math.cos(c_ang) * 5.8, 4.0, self.n_cells - 4.0))
                    wy = float(np.clip(hy + math.sin(c_ang) * 5.8, 4.0, self.n_cells - 4.0))
                    sector_open = True
                    if self.blocked_mask is not None:
                        bh_m, bw_m = self.blocked_mask.shape
                        open_cnt = 0
                        for r_chk in (5.5, 8.5, 11.5):
                            ix_c = int(np.clip(round(hx + math.cos(c_ang) * r_chk), 0, bw_m - 1))
                            iy_c = int(np.clip(round(hy + math.sin(c_ang) * r_chk), 0, bh_m - 1))
                            if not bool(self.blocked_mask[iy_c, ix_c]):
                                open_cnt += 1
                        sector_open = open_cnt >= 2
                    if sector_open:
                        min_ed_w = float(np.min(np.hypot(wx - e_pos[:, 0], wy - e_pos[:, 1]))) if e_pos.shape[0] > 0 else 999.0
                        is_twr_w = any((wx - tx_a) ** 2 + (wy - ty_a) ** 2 <= 72.25 for tx_a, ty_a in active_turrets)
                        b_pos[next_slot] = (wx, wy)
                        b_hp_r[next_slot] = 1.0
                        b_uatk[next_slot] = 0.0
                        b_mask[next_slot] = True
                        b_ids[next_slot] = -1
                        b_kind_code[next_slot] = 0.5 if is_twr_w else 0.0
                        self._last_sector_min_ed[next_slot] = min_ed_w
                        self._last_slot_is_choke[next_slot] = False
                        next_slot += 1
        else:
            cands.sort(key=lambda r: r[0], reverse=True)
            chosen: List[Tuple[float, float, float, float, int, float, float]] = []
            for _sc, bx, by, hpr, ua, bid, kcode in cands:
                if len(chosen) >= max_civil:
                    break
                ang = math.atan2(by - hy, bx - hx)
                if ua < 0.25 and any(
                    ((bx - cx) ** 2 + (by - cy) ** 2 < 42.25)
                    or (abs(math.atan2(math.sin(ang - cang), math.cos(ang - cang))) < 0.62)
                    for cx, cy, _, _, _, cang, _ in chosen
                ):
                    continue
                chosen.append((bx, by, hpr, ua, bid, ang, kcode))
            if len(chosen) < max_civil:
                used_ids = {c[4] for c in chosen}
                for _sc, bx, by, hpr, ua, bid, kcode in cands:
                    if len(chosen) >= max_civil:
                        break
                    if bid not in used_ids:
                        if ua < 0.25 and any((bx - cx) ** 2 + (by - cy) ** 2 < 16.0 for cx, cy, _, _, _, _, _ in chosen):
                            continue
                        chosen.append((bx, by, hpr, ua, bid, math.atan2(by - hy, bx - hx), kcode))
                        used_ids.add(bid)

            next_slot = 1
            for bx, by, hpr, ua, bid, _ang, kcode in chosen:
                if next_slot >= K_BLDG:
                    break
                b_pos[next_slot] = (bx, by)
                b_hp_r[next_slot] = hpr
                b_uatk[next_slot] = ua
                b_mask[next_slot] = True
                b_ids[next_slot] = bid
                b_kind_code[next_slot] = kcode
                next_slot += 1

        if trap_entry is not None and next_slot < K_BLDG:
            tx, ty, thp, tua, tid, tkc = trap_entry
            b_pos[next_slot] = (tx, ty)
            b_hp_r[next_slot] = thp
            b_uatk[next_slot] = tua
            b_mask[next_slot] = True
            b_ids[next_slot] = tid
            b_kind_code[next_slot] = tkc
            next_slot += 1

        if pickup_entry is not None and next_slot < K_BLDG:
            px_p, py_p, php_p, pua_p, pid_p, pkc_p = pickup_entry
            b_pos[next_slot] = (px_p, py_p)
            b_hp_r[next_slot] = php_p
            b_uatk[next_slot] = pua_p
            b_mask[next_slot] = True
            b_ids[next_slot] = pid_p
            b_kind_code[next_slot] = pkc_p
            next_slot += 1

        return b_pos, b_hp_r, b_uatk, b_mask, b_ids, b_kind_code

    def _build_tensors(
        self,
        all_units: List[Dict[str, Any]],
        enemies: List[Tuple[Any, ...]],
        parsed: Dict[str, Any],
        dt_s: float,
        now_t: Optional[float] = None,
        raw_pickups: Optional[List[Any]] = None,
        explored32: Optional[Any] = None,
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
        u_windup_r = np.zeros(n, dtype=np.float32)
        u_cd_r = np.zeros(n, dtype=np.float32)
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

        u_range_arr = np.zeros(n, dtype=np.float32)
        u_act_arr = np.zeros(n, dtype=np.float32)
        for i, u in enumerate(all_units):
            uid = int(u["id"])
            ut_name = str(u["type"])
            ut = _UNIT_TYPE_TO_IDX.get(ut_name, 0)
            ux, uy = float(u["x"]), float(u["y"])
            u_pos[i] = (ux, uy)
            u_type[i] = ut
            spec = _LIVE_UNIT_SPECS.get(ut_name)
            mhp = spec[0] if spec is not None else float(_F_SPECS[ut, 0])
            u_range_arr[i] = spec[1] if spec is not None else float(_F_SPECS[ut, 3])
            u_act_arr[i] = spec[2] if spec is not None else float(_F_SPECS[ut, 7])
            u_hp_r[i] = float(np.clip(float(u["hp"]) / max(1.0, mhp), 0.0, 1.0))
            u_prio[i] = float(self.unit_prio.get(uid, 0))
            prev_xy = self.unit_prev_pos.get(uid)
            if prev_xy is not None and dt_s > 0.05:
                u_moving_est[i] = math.hypot(ux - prev_xy[0], uy - prev_xy[1]) > 0.35
            self.unit_prev_pos[uid] = (ux, uy)
            # Prefer exact live engine `LayerActivity[ux>>2, uy>>2]` when exported by ControlServer; else local mirror!
            if "noise" in u and u["noise"] is not None:
                u_noise[i] = float(u["noise"])
            else:
                u_noise[i] = float(self.macro_cell_activity.get((int(ux) >> 2, int(uy) >> 2), 0))

        # Enemy arrays `[E, ...]`
        zt_map = _LIVE_ZT_TO_ETYPE_V3 if self.v3_mode else _LIVE_ZT_TO_ETYPE
        m_e = len(enemies)
        cur_t = float(now_t) if now_t is not None else (float(self.unit_last_step_t) if self.unit_last_step_t is not None else 0.0)
        if m_e > 0:
            e_pos = np.array([[float(e[0]), float(e[1])] for e in enemies], dtype=np.float32)
            e_type = np.array([zt_map.get(int(e[2]), 0) for e in enemies], dtype=np.int64)
            e_wat = np.array([float(e[3]) for e in enemies], dtype=np.float32)
            e_hp_r = np.array([float(e[4]) if len(e) >= 5 else 1.0 for e in enemies], dtype=np.float32)
            e_ids = [int(e[5]) if len(e) >= 6 else -1 for e in enemies]
            e_vel = np.zeros((m_e, 2), dtype=np.float32)
            has_ids = any(eid >= 0 for eid in e_ids)
            if has_ids:
                # Exact per-ID sub-cell dual-horizon velocity tracker (catches slow 0.13..0.40 c/s Walkers & fast Runners!)
                # Fog-honest: ONLY update & report velocity when `e_wat > 0.5`; gray-fog remembered targets keep `e_vel = 0`!
                for ei_k, eid in enumerate(e_ids):
                    if eid < 0 or float(e_wat[ei_k]) <= 0.5:
                        continue
                    ex_k, ey_k = float(e_pos[ei_k, 0]), float(e_pos[ei_k, 1])
                    prev_tr = self._enemy_track.get(eid)
                    if prev_tr is not None and cur_t > prev_tr[2]:
                        lx, ly, lt, ax, ay, at, vxe, vye = prev_tr
                        dt_inst = cur_t - lt
                        if 0.05 <= dt_inst <= 2.5:
                            ddx, ddy = ex_k - lx, ey_k - ly
                            dd = math.hypot(ddx, ddy)
                            if dd <= 4.0:
                                ivx = float(np.clip(ddx / dt_inst, -5.5, 5.5)) if dd > 0.015 else 0.0
                                ivy = float(np.clip(ddy / dt_inst, -5.5, 5.5)) if dd > 0.015 else 0.0
                                vxe = 0.45 * vxe + 0.55 * ivx
                                vye = 0.45 * vye + 0.55 * ivy
                        else:
                            vxe, vye = 0.0, 0.0
                        vx_out, vy_out = vxe, vye
                        dt_anc = cur_t - at
                        if 0.50 <= dt_anc <= 2.5:
                            adx, ady = ex_k - ax, ey_k - ay
                            ad = math.hypot(adx, ady)
                            if 0.06 < ad <= 8.0:
                                avx = float(np.clip(adx / dt_anc, -5.5, 5.5))
                                avy = float(np.clip(ady / dt_anc, -5.5, 5.5))
                                if (avx * avx + avy * avy) > (vx_out * vx_out + vy_out * vy_out):
                                    vx_out, vy_out = avx, avy
                        if dt_anc >= 1.25 or dt_inst > 2.5:
                            ax, ay, at = (lx, ly, lt) if dt_inst <= 2.5 else (ex_k, ey_k, cur_t)
                        e_vel[ei_k] = (vx_out, vy_out)
                        self._enemy_track[eid] = (ex_k, ey_k, cur_t, ax, ay, at, vxe, vye)
                    elif prev_tr is not None and cur_t == prev_tr[2]:
                        # Same timestamp polled twice (e.g. pause/lag): preserve prior EMA velocity instead of zeroing!
                        e_vel[ei_k] = (prev_tr[6], prev_tr[7])
                    else:
                        self._enemy_track[eid] = (ex_k, ey_k, cur_t, ex_k, ey_k, cur_t, 0.0, 0.0)
                if len(self._enemy_track) > 2048:
                    stale = [k for k, v in self._enemy_track.items() if (cur_t - v[2]) > 8.0]
                    for k in stale:
                        self._enemy_track.pop(k, None)
                    if len(self._enemy_track) > 4096:
                        self._enemy_track.clear()
            elif self.prev_enemies_xy is not None and self.prev_enemies_xy.shape[0] > 0 and 0.05 <= dt_s <= 2.0:
                # Fallback nearest-neighbor velocity estimation when offline callers omit entity IDs
                diff_p = e_pos[:, None, :] - self.prev_enemies_xy[None, :, :]  # [E, E_prev, 2]
                d_p = np.linalg.norm(diff_p, axis=-1)
                j_min = np.argmin(d_p, axis=-1)
                d_min = d_p[np.arange(m_e), j_min]
                matched = (d_min > 0.03) & (d_min <= 2.5)
                v_est = diff_p[np.arange(m_e), j_min] / max(0.1, dt_s)
                e_vel[matched] = np.clip(v_est[matched], -5.5, 5.5)
                e_vel[e_wat <= 0.5] = 0.0
            self.prev_enemies_xy = e_pos.copy()
        else:
            e_pos = np.zeros((0, 2), dtype=np.float32)
            e_type = np.zeros(0, dtype=np.int64)
            e_wat = np.zeros(0, dtype=np.float32)
            e_hp_r = np.zeros(0, dtype=np.float32)
            e_vel = np.zeros((0, 2), dtype=np.float32)
            self.prev_enemies_xy = None

        e_mobile_m = (e_type != 7) if (self.v3_mode and m_e > 0) else np.ones(m_e, dtype=bool)
        b_pos, b_hp_r, b_uatk, b_mask, _b_ids, b_kind_code = self._select_top_buildings(
            parsed,
            e_pos[e_mobile_m],
            e_vel[e_mobile_m],
            raw_pickups=raw_pickups,
            e_type=e_type[e_mobile_m],
            explored32=explored32,
            now_t=cur_t,
        )
        self._last_b_kind_code = b_kind_code.copy()
        b_vuln_mask = b_mask & (b_kind_code > -0.25)

        # Pairwise distances & proactive pre-contact approach threat detection
        if m_e > 0:
            ue_delta = e_pos[None, :, :] - u_pos[:, None, :]  # [N, E, 2]
            ue_dist = np.linalg.norm(ue_delta, axis=-1)       # [N, E]
            be_dist = np.linalg.norm(e_pos[None, :, :] - b_pos[:, None, :], axis=-1)  # [8, E]
            vuln_be_dist = np.where(b_vuln_mask[:, None], be_dist, 999.0)
            e_near_b_idx = np.argmin(vuln_be_dist, axis=0)                            # [E]
            e_min_b_d = vuln_be_dist[e_near_b_idx, np.arange(m_e)]                    # [E]
            near_b_xy_for_e = b_pos[e_near_b_idx].copy()                              # [E, 2]
            if self.v4_mode:
                # Measure true distance from every enemy to ALL alive vulnerable colony structures (zero 8-token blind spot!)
                all_vb_pts: List[Tuple[float, float]] = [(float(b_pos[0, 0]), float(b_pos[0, 1]))]
                skip_vb = {"CommandCenter", "WallWood", "WallStone", "GateWood", "GateStone", "TrapStakes", "TrapBlades"}
                for bt_v, bl_v in (parsed.get("buildings") or {}).items():
                    if bt_v in skip_vb:
                        continue
                    for bv in bl_v:
                        all_vb_pts.append((float(bv["x"]), float(bv["y"])))
                all_vb_arr = np.asarray(all_vb_pts, dtype=np.float32)
                full_be_d = np.linalg.norm(e_pos[None, :, :] - all_vb_arr[:, None, :], axis=-1)  # [B_all, E]
                full_near_idx = np.argmin(full_be_d, axis=0)
                e_min_b_d = full_be_d[full_near_idx, np.arange(m_e)]
                near_b_xy_for_e = all_vb_arr[full_near_idx]
            # Exclude immobile DoomVillages (`e_type == 7`) from building-proximity base breach alerts!
            be_dist_mob = np.where(e_mobile_m[None, :], be_dist, 999.0)
            b_min_e_d = be_dist_mob.min(axis=1)                                       # [8]
            if self.v4_mode:
                b_min_e_d = np.minimum(b_min_e_d, self._last_sector_min_ed)
            e_min_u_d = ue_dist.min(axis=0)                                           # [E]
            e_spd = np.linalg.norm(e_vel, axis=-1)
            to_b_vec = near_b_xy_for_e - e_pos
            approach_spd = (e_vel[:, 0] * to_b_vec[:, 0] + e_vel[:, 1] * to_b_vec[:, 1]) / np.maximum(0.5, e_min_b_d)
            e_is_wat = e_wat > 0.5
            e_approaching_b = e_is_wat & (e_min_b_d <= 16.0) & (approach_spd >= 0.10)
            e_moving_vis = e_is_wat & (e_spd >= 0.22)
            e_aggro = _E_SPECS[e_type, 4]
            e_awake = (
                e_moving_vis
                | e_approaching_b
                | (e_is_wat & (e_spd > 0.35))
                | (e_hp_r < 0.99)
                | (e_is_wat & (e_min_u_d <= e_aggro))
                | (e_is_wat & (e_min_b_d <= e_aggro + 1.5))
            )
            if self.v3_mode:
                # Immobile DoomVillage (`e_type == 7`) is awake only if actively damaged, never treated as a moving intruder!
                e_awake = np.where(e_type == 7, e_hp_r < 0.99, e_awake)
            # Update 4x4 macro-cell `LayerActivity` & estimated windup/cooldown when stationary units fire at in-range enemies
            u_in_r = (ue_dist <= u_range_arr[:, None]).any(axis=-1)
            eff_dt = max(0.25, min(1.5, dt_s)) if dt_s > 0.0 else 0.50
            for i, u in enumerate(all_units):
                uid = int(u["id"])
                u_sp = _LIVE_UNIT_SPECS.get(str(u["type"]))
                w_req = max(0.05, u_sp[3] if u_sp is not None else float(_F_SPECS[u_type[i], 5]))
                c_req = max(0.05, u_sp[4] if u_sp is not None else float(_F_SPECS[u_type[i], 6]))
                cur_cd = max(0.0, self.unit_cd_est.get(uid, 0.0) - eff_dt)
                cur_wu = self.unit_windup_est.get(uid, 0.0)
                if u_moving_est[i]:
                    cur_wu = 0.0
                elif bool(u_in_r[i]):
                    gkey = (int(u_pos[i, 0]) >> 2, int(u_pos[i, 1]) >> 2)
                    cycle_s = w_req + c_req
                    if cur_cd <= 0.0:
                        cur_wu += eff_dt
                        if cur_wu >= w_req:
                            est_shots = max(1, int(round(eff_dt / max(0.35, cycle_s))))
                            act_add = int(round(float(u_act_arr[i]))) * est_shots
                            self.macro_cell_activity[gkey] = min(1000, self.macro_cell_activity.get(gkey, 0) + act_add)
                            cur_wu = 0.0
                            cur_cd = c_req
                else:
                    cur_wu *= 0.5
                self.unit_windup_est[uid] = cur_wu
                self.unit_cd_est[uid] = cur_cd
                u_windup_r[i] = float(np.clip(cur_wu / w_req, 0.0, 1.0))
                u_cd_r[i] = float(np.clip(cur_cd / c_req, 0.0, 1.0))
            for i, u in enumerate(all_units):
                if "noise" in u and u["noise"] is not None:
                    u_noise[i] = float(u["noise"])
                else:
                    u_noise[i] = float(self.macro_cell_activity.get((int(u_pos[i, 0]) >> 2, int(u_pos[i, 1]) >> 2), 0))
        else:
            ue_dist = np.zeros((n, 0), dtype=np.float32)
            e_min_b_d = np.zeros(0, dtype=np.float32)
            b_min_e_d = np.full(K_BLDG, 999.0, dtype=np.float32)
            e_awake = np.zeros(0, dtype=bool)
            for i, u in enumerate(all_units):
                uid = int(u["id"])
                u_sp = _LIVE_UNIT_SPECS.get(str(u["type"]))
                c_req = max(0.05, u_sp[4] if u_sp is not None else float(_F_SPECS[u_type[i], 6]))
                cur_cd = max(0.0, self.unit_cd_est.get(uid, 0.0) - max(0.25, min(1.5, dt_s)))
                self.unit_cd_est[uid] = cur_cd
                self.unit_windup_est[uid] = 0.0
                u_cd_r[i] = float(np.clip(cur_cd / c_req, 0.0, 1.0))

        global_min_e_b = float(np.where(b_vuln_mask, b_min_e_d, 999.0).min())
        b_threat = np.where(b_vuln_mask, np.clip((16.0 - b_min_e_d) / 16.0, 0.0, 1.0) + b_uatk * 1.5, -1.0)
        top_b_i = int(np.argmax(b_threat))
        alert_pos = b_pos[top_b_i]
        alert_urg = float(np.clip(b_threat[top_b_i], 0.0, 2.0) / 2.0)
        allies_near_alert = float((np.linalg.norm(u_pos - alert_pos[None, :], axis=-1) <= 8.5).sum())

        # --- 1. Self Feat `[N, 38]` ---
        sf = np.zeros((n, SELF_FEAT_DIM), dtype=np.float32)
        sf[np.arange(n), u_type] = 1.0
        sf[:, 4] = u_hp_r
        sf[:, 5] = u_windup_r
        sf[:, 6] = u_cd_r
        sf[:, 7] = u_prio
        sf[:, 8] = 1.0

        cc_xy = np.array(self.home_xy, dtype=np.float32)
        rel_cc = cc_xy[None, :] - u_pos
        sf[:, 9] = np.clip(np.linalg.norm(rel_cc, axis=-1) / 28.0, 0.0, 1.5)
        sf[:, 10] = np.clip(rel_cc[:, 0] / 28.0, -1.5, 1.5)
        sf[:, 11] = np.clip(rel_cc[:, 1] / 28.0, -1.5, 1.5)
        sf[:, 12] = np.clip(u_noise / 30.0, 0.0, 2.0)
        sf[:, 13:21] = self._compute_8ray_passability_live(u_pos, explored32=explored32)

        for i, u in enumerate(all_units):
            ug_t, ug_x, ug_y, ug_u = self._resolve_unit_goal(int(u["id"]))
            sf[i, 21 + ug_t] = 1.0
            rgx = ug_x - float(u_pos[i, 0])
            rgy = ug_y - float(u_pos[i, 1])
            sf[i, 25] = float(np.clip(rgx / 28.0, -1.5, 1.5))
            sf[i, 26] = float(np.clip(rgy / 28.0, -1.5, 1.5))
            sf[i, 27] = float(np.clip(math.hypot(rgx, rgy) / 28.0, 0.0, 1.5))
            sf[i, 28] = ug_u

        rel_al = alert_pos[None, :] - u_pos
        sf[:, 29] = np.clip(rel_al[:, 0] / 28.0, -1.5, 1.5)
        sf[:, 30] = np.clip(rel_al[:, 1] / 28.0, -1.5, 1.5)
        sf[:, 31] = alert_urg
        sf[:, 32] = float(np.clip(allies_near_alert / 6.0, 0.0, 2.0))
        self.init_unit_cnt = max(self.init_unit_cnt, float(n))
        sf[:, 33] = float(np.clip(float(n) / max(1.0, self.init_unit_cnt), 0.0, 1.0))
        mobile_aw_cnt = float((e_awake & (e_type != 7)).sum()) if (self.v3_mode and m_e > 0) else float(e_awake.sum())
        sf[:, 34] = float(np.clip(mobile_aw_cnt / 30.0, 0.0, 1.5))
        sf[:, 35] = self.is_wave
        sf[:, 36] = self.noise_mul / 2.0
        sf[:, 37] = float(np.clip(global_min_e_b / 20.0, 0.0, 1.5))

        # --- 2. Hybrid Top-16 Visible Enemy Tokens `[N, 16, 12]` ---
        e_tok = np.zeros((n, K_ENEMY, ENEMY_FEAT_DIM), dtype=np.float32)
        e_mask = np.zeros((n, K_ENEMY), dtype=bool)
        top_enemy_xy = np.zeros((n, K_ENEMY, 2), dtype=np.float32)

        if m_e > 0:
            # Global threat ranking of all visible enemies by proximity to ANY building (mobile awake gets -4.0 boost)
            mobile_aw = e_awake & (e_type != 7) if self.v3_mode else e_awake
            base_thr_d = e_min_b_d - np.where(mobile_aw, 4.0, 0.0)
            thr_order = np.argsort(base_thr_d)
            # Precompute how many allies are strictly closer to each enemy `[N, E]`
            allies_closer_all = (ue_dist[None, :, :] < (ue_dist[:, None, :] - 0.75)).sum(axis=1).astype(np.float32)
            etype_div = 7.0 if self.v3_mode else 5.0
            rank_div = 10.0 if self.v3_mode else 7.0

            for i in range(n):
                # Slots 0..7: up to 8 closest visible enemies to unit i
                near_ord = np.argsort(ue_dist[i])
                sel_near = near_ord[: min(8, m_e)]
                used = set(sel_near.tolist())
                # Micro v3: reserve up to 2 slots (14..15) for high-impact hazards (e_type >= 5: Mutant/Giant/DoomVillage)
                sel_haz: List[int] = []
                if self.v3_mode:
                    for ei in near_ord:
                        eii = int(ei)
                        if eii not in used and int(e_type[eii]) >= 5:
                            sel_haz.append(eii)
                            used.add(eii)
                            if len(sel_haz) >= 2:
                                break
                # Remaining base-threatening slots (8..15 minus reserved hazards)
                sel_thr: List[int] = []
                thr_need = 8 - len(sel_haz)
                for ei in thr_order:
                    eii = int(ei)
                    if eii not in used:
                        sel_thr.append(eii)
                        used.add(eii)
                        if len(sel_thr) >= thr_need:
                            break
                slots: List[Tuple[int, int]] = [(k, int(ei)) for k, ei in enumerate(sel_near)]
                if self.v3_mode:
                    for k, ei in enumerate(sel_thr[:6]):
                        slots.append((8 + k, ei))
                    tail_pool: List[int] = list(sel_haz) + list(sel_thr[6:])
                    for k, ei in enumerate(tail_pool[:2]):
                        slots.append((14 + k, ei))
                else:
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
                    e_tok[i, sl, 3] = float(et_i) / etype_div
                    e_tok[i, sl, 4] = float(e_hp_r[ei])
                    e_tok[i, sl, 5] = 1.0 if bool(e_awake[ei]) else 0.0
                    e_tok[i, sl, 6] = float(e_wat[ei])
                    e_tok[i, sl, 7] = float(_E_SPECS[et_i, 6]) / rank_div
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
        b_tok[:, :, 5] = b_kind_code[None, :]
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
        self._last_e_wat = e_wat
        return feed, top_enemy_xy, b_pos, b_mask

    def step(self, obs: Dict[str, Any], parsed: Dict[str, Any], now_t: Optional[float] = None) -> Dict[str, int]:
        """Runs one fast neural micro tick (~0.25-0.35s in-game cadence) — zero rule-based sector patrol overrides!"""
        # Strictly align clock to in-game `gameTimeMs` when available so 4x sim speed NEVER dilates cooldowns
        # or inflates `e_vel` by 4x (falls back cleanly to `now_t` / wall-clock for offline unit tests).
        if now_t is not None:
            t = float(now_t)
        elif obs.get("gameTimeMs") is not None:
            t = float(obs["gameTimeMs"]) / 1000.0
        else:
            t = float(time.time())
        if self.unit_last_step_t is not None and t < self.unit_last_step_t:
            # Auto-resync / reload clock rollback (even while paused!): clear ALL timestamped & cached tracking state!
            self._reset_clock_state()
        if obs.get("paused"):
            return {"groups": 0, "clusters": 0, "retreating": len(self.retreating_ids), "guards": 0}
        if now_t is None and obs.get("gameTimeMs") is not None and self.unit_last_step_t is not None and t == self.unit_last_step_t:
            # Same in-game millisecond polled twice: skip redundant inference & preserve velocity tracks!
            return {"groups": 0, "clusters": 0, "retreating": len(self.retreating_ids), "guards": 0}
        dt_s = max(0.05, t - self.unit_last_step_t) if (self.unit_last_step_t is not None and t > self.unit_last_step_t) else 0.25
        self.unit_last_step_t = t
        self._last_game_t = t
        if self._pending_goal_dur_s is not None:
            self._goal_expire_t = t + self._pending_goal_dur_s
            self._pending_goal_dur_s = None
        if self._goal_expire_t is not None and t >= self._goal_expire_t:
            self._goal_expire_t = None
            if self.is_wave < 0.5 and self.goal_type != GOAL_PATROL_DEFEND:
                self.goal_type = GOAL_PATROL_DEFEND
                self.goal_pos = (self.home_xy[0], self.home_xy[1])
                self.macro_urgency = 0.50
        if self.unit_goals:
            for uid_g, ug_row in list(self.unit_goals.items()):
                exp_g = ug_row[4]
                if exp_g is not None:
                    if exp_g < 0.0:
                        self.unit_goals[uid_g] = (ug_row[0], ug_row[1], ug_row[2], ug_row[3], t + (-exp_g))
                    elif t >= exp_g:
                        self.unit_goals.pop(uid_g, None)

        all_units = self._collect_all_units(parsed)
        if not all_units:
            return {"groups": 0, "clusters": 0, "retreating": 0, "guards": 0}
        self._cur_day = int(obs.get("colonyDay", 0))
        self._cur_hour = int(obs.get("colonyHour", 0))

        # Collect live visible enemies; filter out far static gray-fog ghosts (`isWatched == 0` outside inner perimeter)
        # so Top-16 slots & velocity tracking stay aligned with C# TacticalAdjutantManager and BatchMicroSandbox!
        bldg_pts_chk: List[Tuple[float, float]] = [self.home_xy]
        for b_list in (parsed.get("buildings") or {}).values():
            for b in b_list:
                bldg_pts_chk.append((float(b["x"]), float(b["y"])))
        bldg_arr_chk = np.asarray(bldg_pts_chk, dtype=np.float32)

        enemies: List[Tuple[float, float, int, int, float, int]] = []
        enemies_4: List[Tuple[float, float, int, int]] = []
        for erow in (obs.get("visibleEnemies") or []):
            zt = int(erow[0])
            if zt == 8 and (not self.v3_mode):
                continue
            ex, ey = float(erow[1]), float(erow[2])
            is_wat = int(erow[3]) if len(erow) >= 4 else 1
            hp_r = float(np.clip(float(erow[4]) / 100.0, 0.01, 1.0)) if len(erow) >= 5 else 1.0
            eid = int(erow[5]) if len(erow) >= 6 else -1
            # In v3_mode, explored high-impact hazards (Mutant=6, Giant=7, DoomVillage=8) stay remembered in gray fog,
            # freezing moving enemies at their last-seen coordinates (ZERO live gray-fog position tracking)!
            is_haz_zt = self.v3_mode and (zt >= 6)
            if is_wat == 0:
                if zt != 8 and eid >= 0 and eid in self._enemy_track:
                    ex, ey = float(self._enemy_track[eid][0]), float(self._enemy_track[eid][1])
                if self.is_wave < 0.5 and (not is_haz_zt):
                    d2_b = float(np.min((bldg_arr_chk[:, 0] - ex) ** 2 + (bldg_arr_chk[:, 1] - ey) ** 2))
                    if d2_b > 196.0:  # > 14.0 cells from every player building -> far gray-fog ghost
                        continue
            enemies.append((ex, ey, zt, is_wat, hp_r, eid))
            if zt != 8:
                enemies_4.append((ex, ey, zt, is_wat))

        # 1. Track building damage reflexes BEFORE emergency demolish (including under-construction buildings!)
        #    Aligned to `micro_sandbox.py` 0.25s half-life (`mul_(0.50)` per 0.25s step) for exact v2_12 parity!
        decay_f = 0.5 ** min(dt_s / 0.25, 6.0)
        for k in list(self.bldg_under_atk_map.keys()):
            self.bldg_under_atk_map[k] *= decay_f
            if self.bldg_under_atk_map[k] < 0.05:
                self.bldg_under_atk_map.pop(k, None)

        cur_bldg_hp: Dict[int, int] = {}
        cur_bldg_meta: Dict[int, Dict[str, Any]] = {}
        any_bldg_hit = False
        urgent_bldg_hit_pts: List[Tuple[float, float]] = []
        minor_bldg_hit_pts: List[Tuple[float, float]] = []
        _URGENT_HIT_TYPES = {"CommandCenter", "TentHouse", "CottageHouse", "StoneHouse"}

        def _nearest_enemy_info(px: float, py: float, max_r: float = 999.0) -> Optional[Dict[str, Any]]:
            best: Optional[Tuple[float, float, float, int, int]] = None
            for ex_i, ey_i, zt_i, wat_i in enemies_4:
                d_i = math.hypot(ex_i - px, ey_i - py)
                if d_i <= max_r and (best is None or d_i < best[0]):
                    best = (d_i, ex_i, ey_i, zt_i, wat_i)
            if best is None:
                return None
            return {"zt": int(best[3]), "d": round(best[0], 2), "is_watched": int(best[4]), "xy": [round(best[1], 1), round(best[2], 1)]}

        def _record_breach(event_kind: str, bid: int, btype: str, bx: float, by: float, hp_now: int, hp_prev: int) -> None:
            if len(self.breach_events) >= 12 or bid in self._breach_event_ids:
                return
            self._breach_event_ids.add(bid)
            near_u: Optional[Dict[str, Any]] = None
            u_in_65 = 0
            best_ud = 999.0
            for uu in all_units:
                uid_u = int(uu["id"])
                ud = math.hypot(float(uu["x"]) - bx, float(uu["y"]) - by)
                if ud <= 6.5:
                    u_in_65 += 1
                if ud < best_ud:
                    best_ud = ud
                    prev_g = self.unit_last_goal.get(uid_u)
                    near_u = {
                        "type": str(uu["type"]),
                        "d": round(ud, 2),
                        "last_act": self._unit_last_neural_act.get(uid_u, ""),
                        "last_goal": [prev_g[0], round(prev_g[1], 1), round(prev_g[2], 1)] if prev_g is not None else None,
                    }
            self.breach_events.append({
                "event": event_kind,
                "day": self._cur_day,
                "hour": self._cur_hour,
                "game_t": round(t, 2),
                "bldg_id": int(bid),
                "bldg_type": str(btype),
                "xy": [round(bx, 1), round(by, 1)],
                "hp": int(hp_now),
                "prev_hp": int(hp_prev),
                "nearest_enemy": _nearest_enemy_info(bx, by),
                "nearest_unit": near_u,
                "units_within_6_5": int(u_in_65),
                "goal_type": int(self.goal_type),
                "goal_pos": [round(self.goal_pos[0], 1), round(self.goal_pos[1], 1)],
                "army_cnt": len(all_units),
            })

        # Detect unit losses since previous tick
        cur_unit_meta: Dict[int, Dict[str, Any]] = {}
        for uu in all_units:
            uid_u = int(uu["id"])
            cur_unit_meta[uid_u] = {
                "type": str(uu["type"]),
                "x": float(uu["x"]),
                "y": float(uu["y"]),
                "hp": int(uu["hp"]),
            }
        if self._prev_unit_meta:
            for uid_old, um in self._prev_unit_meta.items():
                if uid_old not in cur_unit_meta and len(self.unit_deaths) < 20:
                    prev_g = self.unit_last_goal.get(uid_old)
                    self.unit_deaths.append({
                        "day": self._cur_day,
                        "hour": self._cur_hour,
                        "game_t": round(t, 2),
                        "unit_id": int(uid_old),
                        "unit_type": um["type"],
                        "xy": [round(um["x"], 1), round(um["y"], 1)],
                        "hp_last": int(um["hp"]),
                        "nearest_enemy": _nearest_enemy_info(um["x"], um["y"]),
                        "last_act": self._unit_last_neural_act.get(uid_old, ""),
                        "last_goal": [prev_g[0], round(prev_g[1], 1), round(prev_g[2], 1)] if prev_g is not None else None,
                    })
        self._prev_unit_meta = cur_unit_meta

        cc_ent = parsed.get("cc")
        if cc_ent is not None:
            cid, chp = int(cc_ent["id"]), int(cc_ent["hp"])
            cx_c, cy_c = float(cc_ent["x"]), float(cc_ent["y"])
            cur_bldg_hp[cid] = chp
            cur_bldg_meta[cid] = {"type": "CommandCenter", "x": cx_c, "y": cy_c, "hp": chp}
            if cid in self.prev_bldg_hp and chp < self.prev_bldg_hp[cid]:
                self.bldg_under_atk_map[cid] = 1.0
                self.stats["damage_reflex_alerts"] += 1
                any_bldg_hit = True
                urgent_bldg_hit_pts.append((cx_c, cy_c))
                _record_breach("hit", cid, "CommandCenter", cx_c, cy_c, chp, self.prev_bldg_hp[cid])
        for btype, b_list in (parsed.get("buildings") or {}).items():
            if btype == "CommandCenter":
                continue
            for b in b_list:
                bid, bhp = int(b["id"]), int(b["hp"])
                bx_b, by_b = float(b["x"]), float(b["y"])
                cur_bldg_hp[bid] = bhp
                cur_bldg_meta[bid] = {"type": btype, "x": bx_b, "y": by_b, "hp": bhp}
                # Detect HP drops on BOTH finished and under-construction (`enabled=False`) buildings!
                if bid in self.prev_bldg_hp and bhp < self.prev_bldg_hp[bid]:
                    self.bldg_under_atk_map[bid] = 1.0
                    self.stats["damage_reflex_alerts"] += 1
                    any_bldg_hit = True
                    if btype in _URGENT_HIT_TYPES:
                        urgent_bldg_hit_pts.append((bx_b, by_b))
                    else:
                        minor_bldg_hit_pts.append((bx_b, by_b))
                    _record_breach("hit", bid, btype, bx_b, by_b, bhp, self.prev_bldg_hp[bid])
        # Detect sudden building loss/infection between ticks (e.g., 60-HP tent dying inside 0.3s)
        if self._prev_bldg_meta:
            for bid_old, bm in self._prev_bldg_meta.items():
                if bid_old not in cur_bldg_meta and bid_old not in self.demolished_ids:
                    ne_info = _nearest_enemy_info(bm["x"], bm["y"], max_r=8.5)
                    if ne_info is not None:
                        _record_breach("lost", bid_old, bm["type"], bm["x"], bm["y"], 0, bm["hp"])
        self._prev_bldg_meta = cur_bldg_meta
        self.prev_bldg_hp = cur_bldg_hp

        # 2. Safety backstop: legal firewall demolish (Option A — cuts adjacent safe civil houses >= 5.2 cells
        #    from enemies when an unrescued building is breached) and pins breach alert on the nearest surviving structure!
        self._emergency_demolish_bitten_buildings(parsed, enemies_4, now_t=t)
        breach_or_dem_pts = list(getattr(self, "last_breached_pts", [])) + list(getattr(self, "last_demolished_pts", []))
        if breach_or_dem_pts:
            any_bldg_hit = True
            surv_bldgs: List[Tuple[int, float, float]] = []
            if cc_ent is not None:
                surv_bldgs.append((int(cc_ent["id"]), float(cc_ent["x"]), float(cc_ent["y"])))
            for b_list in (parsed.get("buildings") or {}).values():
                for b in b_list:
                    bid = int(b["id"])
                    if bid not in self.demolished_ids:
                        surv_bldgs.append((bid, float(b["x"]), float(b["y"])))
            for dbx, dby in breach_or_dem_pts:
                if surv_bldgs:
                    near_b = min(surv_bldgs, key=lambda sb: (sb[1] - dbx) ** 2 + (sb[2] - dby) ** 2)
                    self.bldg_under_atk_map[near_b[0]] = 1.0
        self._update_sector_envelopes(parsed, enemies_4)

        # 3. Neural ONNX Inference:
        #    For small/medium squads (`1 < N <= 20`), run sequential autoregressive passes so each unit
        #    immediately sees which exposed buildings & visible threats previous units JUST claimed —
        #    eliminating simultaneous-argmax symmetry clumping while staying < 1.0 ms on CPU!
        raw_pickups = obs.get("pickups") or []
        feed, top_enemy_xy, b_pos, b_mask = self._build_tensors(
            all_units, enemies, parsed, dt_s, now_t=t, raw_pickups=raw_pickups, explored32=obs.get("explored32")
        )
        e_arr = np.array([[e[0], e[1]] for e in enemies], dtype=np.float32) if enemies else np.zeros((0, 2), dtype=np.float32)
        e_zt_arr = np.array([int(e[2]) for e in enemies], dtype=np.int32) if enemies else np.zeros(0, dtype=np.int32)
        e_is_nest = (e_zt_arr == 8)
        e_awake_arr = getattr(self, "_last_e_awake", np.zeros(e_arr.shape[0], dtype=bool))
        e_min_b_arr = getattr(self, "_last_e_min_b_d", np.full(e_arr.shape[0], 999.0, dtype=np.float32))
        e_wat_arr = getattr(self, "_last_e_wat", np.ones(e_arr.shape[0], dtype=np.float32))
        if self.v4_mode:
            # Exact 1:1 parity with `micro_sandbox.py` `vis_awake_mobile`: stationary sleepers > 3.2c from buildings
            # are NOT active attackers (`AttackNearest` must NEVER march the whole squad + loud Soldier into sleeping packs!).
            e_active_cand = (~e_is_nest) & (e_awake_arr | (e_min_b_arr <= 3.2))
            has_active_threat = any_bldg_hit or bool(e_active_cand.any()) or (len(self.bldg_under_atk_map) > 0)
            n_active_e = int(e_active_cand.sum()) if e_arr.shape[0] > 0 else 0
            # Only awake packs actually approaching a building (`<= 12.0c`) trigger colony-wide breach emergency!
            # Outer clearing/garrison skirmishes `20-35c` outside base must NEVER yank opposite-flank guards across the map!
            n_awake_near_base = int((e_active_cand & e_awake_arr & (e_min_b_arr <= 12.0)).sum()) if e_arr.shape[0] > 0 else 0
            # Localized anti-decoy emergency scoping:
            # Never yank ALL 5-6 perimeter defenders across the entire base because 1 lone Walker scratched a distant
            # Fisherman/Hunter/Sawmill! Broadcast full-colony `is_breach_emergency` ONLY for waves, >=6 near-base
            # zombies, a bitten Housing/CC structure, or >=2 simultaneous under-attack buildings!
            n_active_ua_bldgs = len(self.bldg_under_atk_map)
            urgent_ua_active = len(urgent_bldg_hit_pts) > 0 or any(
                cur_bldg_meta.get(bid_u, {}).get("type", "") in _URGENT_HIT_TYPES
                for bid_u in self.bldg_under_atk_map
            )
            is_breach_emergency = (
                urgent_ua_active
                or (n_active_ua_bldgs >= 2)
                or (len(breach_or_dem_pts) > 0)
                or (self.is_wave >= 0.5)
                or (n_awake_near_base >= 6)
                or (e_arr.shape[0] > 0 and int((e_awake_arr & (~e_is_nest) & (e_min_b_arr <= 4.5)).sum()) >= 3)
            )
        else:
            e_active_cand = (~e_is_nest) & (e_awake_arr | ((e_wat_arr > 0.5) & (e_min_b_arr <= 11.5)) | (e_min_b_arr <= 9.0))
            has_active_threat = any_bldg_hit or bool(e_active_cand.any()) or (len(self.bldg_under_atk_map) > 0)
            n_active_e = int(e_active_cand.sum()) if e_arr.shape[0] > 0 else 0
            n_awake_near_base = int((e_active_cand & e_awake_arr & (e_min_b_arr <= 12.0)).sum()) if e_arr.shape[0] > 0 else 0
            is_breach_emergency = (
                any_bldg_hit
                or (len(self.bldg_under_atk_map) > 0)
                or (self.is_wave >= 0.5)
                or (n_awake_near_base >= 5)
                or (e_arr.shape[0] > 0 and bool((e_active_cand & (e_min_b_arr <= 5.0)).any()))
            )
        n_u = len(all_units)

        # Local-first per-unit threat gating (prevents 1 stray zombie on East flank from pulling ALL 4-5 guards
        # off West/North/South patrol arcs across the whole base!).
        unit_has_threat = np.zeros(n_u, dtype=bool)
        if is_breach_emergency:
            unit_has_threat[:] = True
        elif n_active_e > 0:
            active_idx = np.flatnonzero(e_active_cand)
            active_xy = e_arr[active_idx]  # [A, 2]
            u_xy_all = np.array([[float(u["x"]), float(u["y"])] for u in all_units], dtype=np.float32)
            ua_dist = np.linalg.norm(active_xy[None, :, :] - u_xy_all[:, None, :], axis=-1)  # [N, A]
            for idx_u in range(n_u):
                ut_name_u = str(all_units[idx_u]["type"])
                ut_u = _UNIT_TYPE_TO_IDX.get(ut_name_u, 0)
                spec_u = _LIVE_UNIT_SPECS.get(ut_name_u)
                ur_u = spec_u[1] if spec_u is not None else float(_F_SPECS[ut_u, 3])
                # During early skeleton perimeter defense (n_u <= 10), only wake THIS unit unconditionally when an
                # active threat is inside its own immediate sector zone (`u_range + 2.5`); distant flank threats
                # wake strictly the single closest responder below so opposite flanks stay patrolled!
                pull_r = (ur_u + 2.5) if n_u <= 10 else 18.0
                if float(np.min(ua_dist[idx_u])) <= pull_r:
                    unit_has_threat[idx_u] = True
            # Guarantee every active base-threatening stray (`<= 14.0c` from any building) gets at least 1 closest
            # responder (preferring silent Rangers early); never drag base guards out for far-wilderness packs!
            for ai_k in range(active_xy.shape[0]):
                if float(e_min_b_arr[active_idx[ai_k]]) > 14.0:
                    continue
                if not bool((unit_has_threat & (ua_dist[:, ai_k] <= 18.0)).any()):
                    cand_u = [
                        iu for iu in range(n_u)
                        if not (n_u <= 8 and _UNIT_TYPE_TO_IDX.get(str(all_units[iu]["type"]), 0) == 1)
                    ] or list(range(n_u))
                    best_u = min(cand_u, key=lambda iu: float(ua_dist[iu, ai_k]))
                    unit_has_threat[best_u] = True

        def _mask_noop_logits(lg_row: np.ndarray, idx_u: int) -> None:
            uid_i = int(all_units[idx_u]["id"])
            ux_i, uy_i = float(all_units[idx_u]["x"]), float(all_units[idx_u]["y"])
            ut_name_i = str(all_units[idx_u]["type"])
            ut_i = _UNIT_TYPE_TO_IDX.get(ut_name_i, 0)
            spec_i = _LIVE_UNIT_SPECS.get(ut_name_i)
            ur_i = spec_i[1] if spec_i is not None else float(_F_SPECS[ut_i, 3])
            md_i = float(np.min(np.hypot(e_arr[:, 0] - ux_i, e_arr[:, 1] - uy_i))) if e_arr.shape[0] > 0 else 999.0
            md_act_i = (
                float(np.min(np.hypot(e_arr[e_active_cand, 0] - ux_i, e_arr[e_active_cand, 1] - uy_i)))
                if (e_arr.shape[0] > 0 and bool(e_active_cand.any()))
                else 999.0
            )
            cur_prio_i = self.unit_prio.get(uid_i, 0)
            prio_cd_active = (t - self.unit_prio_last_t.get(uid_i, -1e9)) < 4.0
            # Provably no-op priority toggles or rapid ping-pong (<4.0s cooldown)
            if prio_cd_active or cur_prio_i == 1 or md_i > ur_i + 1.5:
                lg_row[ACT_SET_STRONGEST] = -1e9
            if prio_cd_active or cur_prio_i == 0 or md_i > ur_i + 1.5:
                lg_row[ACT_SET_NEAREST] = -1e9
            # Never freeze idle in HoldFire while THIS unit has an active threat outside firing range
            # (check `md_act_i` over active threats only so a nearby sleeper/DoomVillage cannot mask out a live leaker!).
            if bool(unit_has_threat[idx_u]) and md_act_i > ur_i:
                lg_row[ACT_HOLD_FIRE] = -1e9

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
                lg_i = self.sess.run(["action_logits"], sub_feed)[0][0].copy()
                _mask_noop_logits(lg_i, idx)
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
            logits = self.sess.run(["action_logits"], feed)[0].copy()  # [N, 37]
            for idx in range(n_u):
                _mask_noop_logits(logits[idx], idx)
            acts = np.argmax(logits, axis=-1)
        self.infer_ms_list.append((time.perf_counter() - t0) * 1000.0)

        # 4. Windup-safe batched command dispatch
        atk_batches: Dict[Tuple[int, int], Tuple[float, float, List[int]]] = {}
        mov_batches: Dict[Tuple[int, int], Tuple[float, float, List[int]]] = {}
        prio_strong_ids: List[int] = []
        prio_near_ids: List[int] = []
        stop_ids: List[int] = []
        b_kind_code = self._last_b_kind_code

        # Track quiet-period perimeter building assignment + rolling sector watch freshness so idle Rangers
        # actively sweep back-and-forth across adjacent open natural chokepoints (never leaving 2 flanks blind)!
        quiet_b_assign = np.zeros(K_BLDG, dtype=np.float32)
        for u_q in all_units:
            ux_q, uy_q = float(u_q["x"]), float(u_q["y"])
            for bi_q in range(1, K_BLDG):
                if bool(b_mask[bi_q]) and (float(b_pos[bi_q, 0]) - ux_q) ** 2 + (float(b_pos[bi_q, 1]) - uy_q) ** 2 <= 72.25:
                    quiet_b_assign[bi_q] += 1.0
                    self._sector_last_watched_t[bi_q] = t

        # Fog-honest ground pickup harvesting:
        # - In Micro v3 (`self.v3_mode=True`), pickups are natively encoded in `bldg_tokens` (`kcode=-0.5`) so the
        #   policy chooses when to steal & kite-clear (no hard-coded Ranger hijack!);
        # - In legacy v2 mode, keep the safe-pickup fallback for backward compatibility.
        pickup_claimed_uid: Set[int] = set()
        pickup_mov_batches: Dict[Tuple[float, float], Tuple[float, float, List[int]]] = {}
        v3_targeted_pk_keys: Set[Tuple[float, float]] = set()
        if self._pickup_blacklist_until:
            for bk_exp, until_t in list(self._pickup_blacklist_until.items()):
                if t >= until_t:
                    self._pickup_blacklist_until.pop(bk_exp, None)
        # Always prune `_pickup_first_try` against currently visible crates (both v2 and v3!)
        cur_pk_keys_all: Set[Tuple[float, float]] = {(round(float(pk[1]), 1), round(float(pk[2]), 1)) for pk in raw_pickups}
        for stale_k in list(self._pickup_first_try.keys()):
            if stale_k not in cur_pk_keys_all:
                self._pickup_first_try.pop(stale_k, None)

        if (not self.v3_mode) and (has_active_threat or self.is_wave >= 0.5):
            self._pickup_first_try.clear()
        elif raw_pickups and (not self.v3_mode):
            safe_picks: List[Tuple[float, float]] = []
            for pk in raw_pickups:
                px_k, py_k = float(pk[1]), float(pk[2])
                p_key = (round(px_k, 1), round(py_k, 1))
                if t < self._pickup_blacklist_until.get(p_key, -1e9):
                    continue
                if e_arr.shape[0] == 0 or float(np.min(np.hypot(e_arr[:, 0] - px_k, e_arr[:, 1] - py_k))) >= 8.5:
                    safe_picks.append((px_k, py_k))
            if safe_picks:
                max_pk_dist = 12.0 if n_u <= 8 else 18.0
                max_pk_home_r = 14.5 if n_u <= 8 else 999.0
                min_pk_enemy_d = 10.5 if n_u <= 8 else 8.5
                for u_p in (parsed["units"].get("Ranger") or []):
                    uid_p = int(u_p["id"])
                    if uid_p in self.retreating_ids or t < self.macro_busy_until.get(uid_p, 0.0):
                        continue
                    ux_p, uy_p = float(u_p["x"]), float(u_p["y"])
                    if e_arr.shape[0] > 0 and float(np.min(np.hypot(e_arr[:, 0] - ux_p, e_arr[:, 1] - uy_p))) <= 8.0:
                        continue
                    elig_picks = [
                        pt for pt in safe_picks
                        if math.hypot(pt[0] - self.home_xy[0], pt[1] - self.home_xy[1]) <= max_pk_home_r
                        and (e_arr.shape[0] == 0 or float(np.min(np.hypot(e_arr[:, 0] - pt[0], e_arr[:, 1] - pt[1]))) >= min_pk_enemy_d)
                    ]
                    if not elig_picks:
                        break
                    best_pk = min(elig_picks, key=lambda pt: (pt[0] - ux_p) ** 2 + (pt[1] - uy_p) ** 2)
                    if math.hypot(best_pk[0] - ux_p, best_pk[1] - uy_p) <= max_pk_dist:
                        p_key = (round(best_pk[0], 1), round(best_pk[1], 1))
                        first_t = self._pickup_first_try.setdefault(p_key, t)
                        if (t - first_t) > 12.0:
                            # Unreachable crate (e.g. behind cliff/water): blacklist for 120s so Ranger returns to duty!
                            self._pickup_blacklist_until[p_key] = t + 120.0
                            self._pickup_first_try.pop(p_key, None)
                            continue
                        if self._can_issue_unit_cmd(uid_p, "move", best_pk[0], best_pk[1], t, cooldown_s=2.5, goal_tol=1.5):
                            bk_p = (int(best_pk[0] // 3), int(best_pk[1] // 3))
                            if bk_p not in mov_batches:
                                mov_batches[bk_p] = (best_pk[0], best_pk[1], [uid_p])
                            else:
                                mov_batches[bk_p][2].append(uid_p)
                            self.stats["pickups_dispatched"] += 1
                        pickup_claimed_uid.add(uid_p)
                        break

        self.retreating_ids.clear()
        calm_patrol_ids: Set[int] = set()
        rangers_alive_cnt = len(parsed["units"].get("Ranger") or [])
        patrol_mode_ok = (self.is_wave < 0.5) and (self.goal_type == GOAL_PATROL_DEFEND)

        for i, u in enumerate(all_units):
            uid = int(u["id"])
            if uid in pickup_claimed_uid:
                continue
            ux, uy = float(u["x"]), float(u["y"])
            ut_name = str(u["type"])
            ut_idx = _UNIT_TYPE_TO_IDX.get(ut_name, 0)
            u_spec = _LIVE_UNIT_SPECS.get(ut_name)
            u_max_hp = u_spec[0] if u_spec is not None else float(_F_SPECS[ut_idx, 0])
            u_range = u_spec[1] if u_spec is not None else float(_F_SPECS[ut_idx, 3])
            hp_r = float(u["hp"]) / max(1.0, u_max_hp)
            act = int(acts[i])
            min_e_dist_u = float(np.min(np.hypot(e_arr[:, 0] - ux, e_arr[:, 1] - uy))) if e_arr.shape[0] > 0 else 999.0
            # Exclude static DoomVillages (`zt == 8`) from `unit_calm` suppression so patrols & clearing work smoothly!
            e_mob_mask_u = (~e_is_nest) if (self.v3_mode and e_arr.shape[0] > 0) else np.ones(e_arr.shape[0], dtype=bool)
            min_mob_e_dist_u = (
                float(np.min(np.hypot(e_arr[e_mob_mask_u, 0] - ux, e_arr[e_mob_mask_u, 1] - uy)))
                if bool(e_mob_mask_u.any()) else 999.0
            )
            # Calm 360° perimeter patrol fallback is ONLY active for legacy v2/v3 models (`not self.v4_mode`)!
            # In Micro v4 (`self.v4_mode == True`), 360° sector-envelope `bldg_tokens` drive end-to-end screening,
            # flank rotation, and proactive slow-Walker clearing with ZERO rule-based sector hijack!
            unit_calm = (not self.v4_mode) and patrol_mode_ok and (not bool(unit_has_threat[i])) and (min_mob_e_dist_u > (u_range + 1.5))

            # Respect active macro orders unless unit is wounded, enemy is near, or a building is under attack
            if t < self.macro_busy_until.get(uid, 0.0) and (not any_bldg_hit) and hp_r >= 0.99:
                if min_e_dist_u > 10.5:
                    continue

            if act == ACT_SET_STRONGEST:
                self.neural_act_counts["SetStrongest"] += 1
                self._unit_last_neural_act[uid] = "SetStrongest"
                if self.unit_prio.get(uid, 0) != 1:
                    prio_strong_ids.append(uid)
                    self.unit_prio[uid] = 1
                    self.unit_prio_last_t[uid] = t
                continue
            if act == ACT_SET_NEAREST:
                self.neural_act_counts["SetNearest"] += 1
                self._unit_last_neural_act[uid] = "SetNearest"
                if self.unit_prio.get(uid, 0) != 0:
                    prio_near_ids.append(uid)
                    self.unit_prio[uid] = 0
                    self.unit_prio_last_t[uid] = t
                continue
            if act == ACT_HOLD_FIRE:
                self.neural_act_counts["HoldFire"] += 1
                self._unit_last_neural_act[uid] = "HoldFire"
                # Hybrid Calm-Period 360° Perimeter Patrol: when THIS unit has NO local/emergency threat
                # and the combat policy outputs idle HoldFire, keep it patrolling its assigned open sector arc!
                if unit_calm:
                    if ut_idx == 0 or (ut_idx == 1 and n_u <= 10 and rangers_alive_cnt >= 1 and len(self.sectors) > rangers_alive_cnt):
                        calm_patrol_ids.add(uid)
                        continue
                prev = self.unit_last_goal.get(uid)
                last_cmd_t = self.unit_last_cmd_t.get(uid, -1e9)
                # Only stop once if unit was previously moving away; never cancel an active shooting windup!
                if prev is not None and prev[0] == "move" and (t - last_cmd_t) >= 0.9:
                    stop_ids.append(uid)
                    self._record_unit_cmds([uid], "hold", ux, uy, t)
                continue

            if ACT_MOVE_0 <= act < ACT_MOVE_0 + 8:
                self.neural_act_counts["MoveKite"] += 1
                self._unit_last_neural_act[uid] = "MoveKite"
                # Hybrid Calm-Period 360° Perimeter Patrol: when THIS unit has NO local/emergency threat
                # and NO mobile enemy within 10.5c, let SO(2) repositioning fall back to calm 360° patrols
                # so early Rangers keep open flanks covered instead of walking in circles!
                if unit_calm:
                    if ut_idx == 0 or (ut_idx == 1 and n_u <= 10 and rangers_alive_cnt >= 1 and len(self.sectors) > rangers_alive_cnt):
                        calm_patrol_ids.add(uid)
                        continue
                dvec = _DIR8[act - ACT_MOVE_0]
                dx_m, dy_m = float(dvec[0]), float(dvec[1])
                # Distinguish true silent kiting/pullback (wounded, close-range zombie kite, hazard evasion,
                # or silent retreat) from healthy tactical repositioning (which must Attack-Move so units
                # shoot zombies along the way instead of walking past them with weapons holstered!).
                away_close_mob = False
                if bool(e_mob_mask_u.any()) and min_mob_e_dist_u <= 4.2:
                    mob_pts = e_arr[e_mob_mask_u]
                    j_mob = int(np.argmin(np.hypot(mob_pts[:, 0] - ux, mob_pts[:, 1] - uy)))
                    ax_m = ux - float(mob_pts[j_mob, 0])
                    ay_m = uy - float(mob_pts[j_mob, 1])
                    an_m = max(1e-4, math.hypot(ax_m, ay_m))
                    if (dx_m * ax_m + dy_m * ay_m) / an_m > -0.15:
                        away_close_mob = True
                away_haz = False
                if self.v3_mode and e_arr.shape[0] > 0:
                    haz_idxs = np.flatnonzero(e_zt_arr >= 6)
                    if haz_idxs.size > 0:
                        haz_pts = e_arr[haz_idxs]
                        hd_arr = np.hypot(haz_pts[:, 0] - ux, haz_pts[:, 1] - uy)
                        j_hz_loc = int(np.argmin(hd_arr))
                        hd_min = float(hd_arr[j_hz_loc])
                        haz_hp_r = float(enemies[int(haz_idxs[j_hz_loc])][4])
                        # Only suppress weapons when actually inside WatchRange (<=10.5c) or retreating from a damaged/woken hazard
                        # AND no mobile zombie is actively sitting inside firing range (`min_mob_e_dist_u > u_range + 0.5`).
                        if (hd_min <= 10.5 or (haz_hp_r < 0.99 and hd_min <= 14.0)) and (min_mob_e_dist_u > u_range + 0.5):
                            ax_h = ux - float(haz_pts[j_hz_loc, 0])
                            ay_h = uy - float(haz_pts[j_hz_loc, 1])
                            an_h = max(1e-4, math.hypot(ax_h, ay_h))
                            if (dx_m * ax_h + dy_m * ay_h) / an_h > 0.0:
                                away_haz = True
                ug_type_i, _ugx_i, _ugy_i, _ugu_i = self._resolve_unit_goal(uid)
                is_true_kite = (
                    (hp_r < 0.70)
                    or away_close_mob
                    or away_haz
                    or (ug_type_i == GOAL_RETREAT_SILENCE)
                )
                u_spd_m = float(_F_SPECS[ut_idx, 2])
                if is_true_kite:
                    self.move_mode_counts["MoveKitePure"] += 1
                    self._unit_last_neural_act[uid] = "MoveKitePure"
                    step_d = float(np.clip(u_spd_m * (0.95 if hp_r < 0.55 else 0.72), 2.4, 4.2))
                    tx = float(np.clip(ux + dx_m * step_d, 4.0, self.n_cells - 4.0))
                    ty = float(np.clip(uy + dy_m * step_d, 4.0, self.n_cells - 4.0))
                    cd_m = 0.55 if hp_r < 0.55 else 0.90
                    if hp_r < 0.55:
                        self.retreating_ids.add(uid)
                    if self._can_issue_unit_cmd(uid, "move", tx, ty, t, cooldown_s=cd_m, goal_tol=1.8):
                        bk = (int(tx // 3), int(ty // 3))
                        if bk not in mov_batches:
                            mov_batches[bk] = (tx, ty, [uid])
                        else:
                            mov_batches[bk][2].append(uid)
                else:
                    self.move_mode_counts["MoveAtkPos"] += 1
                    self._unit_last_neural_act[uid] = "MoveAtkPos"
                    step_d = float(np.clip(u_spd_m * 0.75, 2.5, 4.0))
                    tx = float(np.clip(ux + dx_m * step_d, 4.0, self.n_cells - 4.0))
                    ty = float(np.clip(uy + dy_m * step_d, 4.0, self.n_cells - 4.0))
                    if self._can_issue_unit_cmd(uid, "atk", tx, ty, t, cooldown_s=1.0, goal_tol=2.2):
                        bk = (int(tx // 3), int(ty // 3))
                        if bk not in atk_batches:
                            atk_batches[bk] = (tx, ty, [uid])
                        else:
                            atk_batches[bk][2].append(uid)
                continue

            if act == ACT_ATTACK_NEAREST:
                self.neural_act_counts["AttackNearest"] += 1
                self._unit_last_neural_act[uid] = "AttackNearest"
                if e_arr.shape[0] > 0:
                    d_all = np.hypot(e_arr[:, 0] - ux, e_arr[:, 1] - uy)
                    min_d_all = float(np.min(d_all))
                    # Legacy v2 hard-coded early Soldier noise override (disabled in Micro v3 where Soldier natively judges DoomVillage/Mutant vs Walkers!)
                    if (not self.v3_mode) and ut_idx == 1 and n_u <= 8 and min_d_all <= (u_range + 2.5) and not bool((e_active_cand & (d_all <= u_range + 2.5)).any()):
                        bx0, by0 = self.home_xy
                        near_j = int(np.argmin(d_all))
                        dx_away, dy_away = bx0 - float(e_arr[near_j, 0]), by0 - float(e_arr[near_j, 1])
                        da = max(1.0, math.hypot(dx_away, dy_away))
                        tx = float(np.clip(bx0 + dx_away / da * 3.8, 4.0, self.n_cells - 4.0))
                        ty = float(np.clip(by0 + dy_away / da * 3.8, 4.0, self.n_cells - 4.0))
                        if math.hypot(tx - ux, ty - uy) > 1.8 and self._can_issue_unit_cmd(uid, "move", tx, ty, t, cooldown_s=1.8, goal_tol=2.2):
                            bk = (int(tx // 3), int(ty // 3))
                            mov_batches.setdefault(bk, (tx, ty, []))[2].append(uid)
                        continue
                    if min_d_all <= u_range:
                        # If unit was previously executing a pure Move/Kite order, Stop once so it halts & fires!
                        prev_m = self.unit_last_goal.get(uid)
                        if (
                            prev_m is not None
                            and prev_m[0] == "move"
                            and hp_r >= 0.55
                            and (t - self.unit_last_cmd_t.get(uid, -1e9)) >= 0.30
                        ):
                            stop_ids.append(uid)
                            self._record_unit_cmds([uid], "hold", ux, uy, t)
                        continue  # Already in firing range — don't interrupt windup!
                    # Parity with micro_sandbox.py: AttackNearest ONLY marches toward active threats assigned to THIS unit
                    # (never pulling far opposite-flank guards across the entire base for 1 stray zombie!).
                    if bool(e_active_cand.any()) and bool(unit_has_threat[i]):
                        cand_e_mask = e_active_cand
                        if is_breach_emergency:
                            d_act_all = np.where(e_active_cand, d_all, 1e6)
                            if float(np.min(d_act_all)) > (u_range + 2.5):
                                e_base_thr = e_active_cand & (e_min_b_arr <= 14.0)
                                if bool(e_base_thr.any()):
                                    cand_e_mask = e_base_thr
                        d_e = np.where(cand_e_mask, d_all, 1e6)
                        j = int(np.argmin(d_e))
                        tx, ty = float(e_arr[j, 0]), float(e_arr[j, 1])
                        if self._can_issue_unit_cmd(uid, "atk", tx, ty, t, cooldown_s=1.0, goal_tol=2.5):
                            bk = (int(tx // 3), int(ty // 3))
                            if bk not in atk_batches:
                                atk_batches[bk] = (tx, ty, [uid])
                            else:
                                atk_batches[bk][2].append(uid)
                        continue
                # Quiet-period 360° perimeter patrol fallback: when THIS unit has no local threat,
                # keep it on its open-sector `Patrol` arc (or inner Soldier goalkeeper post)!
                ug_t_q, ug_x_q, ug_y_q, _ug_u_q = self._resolve_unit_goal(uid)
                if ug_t_q == GOAL_CLEAR_PUSH:
                    dist_gq = math.hypot(ug_x_q - ux, ug_y_q - uy)
                    if dist_gq > 3.2:
                        step_gq = min(4.5, dist_gq)
                        tx = float(np.clip(ux + (ug_x_q - ux) / dist_gq * step_gq, 4.0, self.n_cells - 4.0))
                        ty = float(np.clip(uy + (ug_y_q - uy) / dist_gq * step_gq, 4.0, self.n_cells - 4.0))
                        if self._can_issue_unit_cmd(uid, "atk", tx, ty, t, cooldown_s=1.0, goal_tol=2.2):
                            bk = (int(tx // 3), int(ty // 3))
                            if bk not in atk_batches:
                                atk_batches[bk] = (tx, ty, [uid])
                            else:
                                atk_batches[bk][2].append(uid)
                    continue
                if unit_calm:
                    if ut_idx == 0 or (ut_idx == 1 and n_u <= 10 and rangers_alive_cnt >= 1 and len(self.sectors) > rangers_alive_cnt):
                        calm_patrol_ids.add(uid)
                        continue
                if ut_idx == 0:
                    cand_bs = [bi for bi in range(1, K_BLDG) if bool(b_mask[bi]) and float(b_kind_code[bi]) >= -0.25]
                    if cand_bs:
                        best_bi = min(
                            cand_bs,
                            key=lambda bi: (
                                quiet_b_assign[bi],
                                -0.10 * min(16.0, max(0.0, t - float(self._sector_last_watched_t[bi])))
                                + math.hypot(float(b_pos[bi, 0]) - ux, float(b_pos[bi, 1]) - uy) * 0.08,
                            ),
                        )
                        quiet_b_assign[best_bi] += 1.0
                        bx, by = float(b_pos[best_bi, 0]), float(b_pos[best_bi, 1])
                        dx_b, dy_b = bx - self.home_xy[0], by - self.home_xy[1]
                        db = max(1.0, math.hypot(dx_b, dy_b))
                        # Hold RIGHT ON the natural chokepoint mouth (`off_b=0.0`), behind turret (`-1.8`), or +4.2 outside open building rim!
                        if bool(self._last_slot_is_choke[best_bi]):
                            off_b = 0.0
                        elif float(b_kind_code[best_bi]) > 0.25:
                            off_b = -1.8
                        else:
                            off_b = 4.2
                        tx = float(np.clip(bx + dx_b / db * off_b, 4.0, self.n_cells - 4.0))
                        ty = float(np.clip(by + dy_b / db * off_b, 4.0, self.n_cells - 4.0))
                        if math.hypot(tx - ux, ty - uy) > 3.2 and self._can_issue_unit_cmd(uid, "atk", tx, ty, t, cooldown_s=2.4, goal_tol=3.2):
                            bk = (int(tx // 3), int(ty // 3))
                            if bk not in atk_batches:
                                atk_batches[bk] = (tx, ty, [uid])
                            else:
                                atk_batches[bk][2].append(uid)
                elif self.v4_mode and ut_idx == 1 and n_u <= 8 and self.is_wave < 0.5:
                    # Early Soldier with no local awake threat: anchor behind an active turret flank (+0.5) if built,
                    # else hold inner CC goalkeeper ring (r=4.2) instead of loitering out by outer sleeping packs!
                    tur_bs = [bi for bi in range(1, K_BLDG) if bool(b_mask[bi]) and float(b_kind_code[bi]) > 0.25]
                    if tur_bs:
                        t_bi = min(tur_bs, key=lambda bi: (float(b_pos[bi, 0]) - ux) ** 2 + (float(b_pos[bi, 1]) - uy) ** 2)
                        bx, by = float(b_pos[t_bi, 0]), float(b_pos[t_bi, 1])
                        dx_b, dy_b = bx - self.home_xy[0], by - self.home_xy[1]
                        db = max(1.0, math.hypot(dx_b, dy_b))
                        tx = float(np.clip(bx - dx_b / db * 1.8, 4.0, self.n_cells - 4.0))
                        ty = float(np.clip(by - dy_b / db * 1.8, 4.0, self.n_cells - 4.0))
                    else:
                        dx_c, dy_c = ux - self.home_xy[0], uy - self.home_xy[1]
                        dc = max(1.0, math.hypot(dx_c, dy_c))
                        tx = float(np.clip(self.home_xy[0] + dx_c / dc * 4.2, 4.0, self.n_cells - 4.0))
                        ty = float(np.clip(self.home_xy[1] + dy_c / dc * 4.2, 4.0, self.n_cells - 4.0))
                    if math.hypot(tx - ux, ty - uy) > 2.6 and self._can_issue_unit_cmd(uid, "move", tx, ty, t, cooldown_s=2.4, goal_tol=2.6):
                        bk = (int(tx // 3), int(ty // 3))
                        if bk not in mov_batches:
                            mov_batches[bk] = (tx, ty, [uid])
                        else:
                            mov_batches[bk][2].append(uid)
                continue

            if act == ACT_MOVE_GOAL:
                self.neural_act_counts["MoveGoal"] += 1
                self._unit_last_neural_act[uid] = "MoveGoal"
                ug_type_m, gx_m, gy_m, _ugu_m = self._resolve_unit_goal(uid)
                dist_g = math.hypot(gx_m - ux, gy_m - uy)
                if dist_g <= 3.2:
                    continue
                is_ret = ug_type_m == GOAL_RETREAT_SILENCE
                # Step incrementally (<= 4.5 cells/tick, 1:1 with micro_sandbox step horizon) so units continuously
                # re-evaluate newly revealed enemies instead of committing to a blind 30-cell pathfinder trek!
                step_g = dist_g if is_ret else min(4.5, dist_g)
                tx = float(np.clip(ux + (gx_m - ux) / dist_g * step_g, 4.0, self.n_cells - 4.0))
                ty = float(np.clip(uy + (gy_m - uy) / dist_g * step_g, 4.0, self.n_cells - 4.0))
                kind = "move" if is_ret else "atk"
                cd_g = 1.4 if is_ret else 0.95
                if self._can_issue_unit_cmd(uid, kind, tx, ty, t, cooldown_s=cd_g, goal_tol=2.2):
                    bk = (int(tx // 3), int(ty // 3))
                    tgt_map = mov_batches if is_ret else atk_batches
                    if bk not in tgt_map:
                        tgt_map[bk] = (tx, ty, [uid])
                    else:
                        tgt_map[bk][2].append(uid)
                continue

            if ACT_ENGAGE_ENEMY_0 <= act < ACT_GUARD_BLDG_0:
                self.neural_act_counts["PtrEnemy"] += 1
                self._unit_last_neural_act[uid] = "PtrEnemy"
                slot = act - ACT_ENGAGE_ENEMY_0
                if not bool(feed["enemy_mask"][i, slot]):
                    continue
                tx, ty = float(top_enemy_xy[i, slot, 0]), float(top_enemy_xy[i, slot, 1])
                dist_e = math.hypot(tx - ux, ty - uy)
                # Legacy v2 hard-coded Soldier noise override on PtrEnemy (disabled in Micro v3!)
                is_tgt_awake = float(feed["enemy_tokens"][i, slot, 5]) > 0.5
                tgt_b_dist = float(feed["enemy_tokens"][i, slot, 10]) * 20.0
                # Skeleton perimeter guard discipline: when we only have skeleton units (n_u <= open_sectors + 1)
                # and THIS unit is calm (no local threat & not a breach emergency), never pull a lone perimeter guard
                # off its own sector arc for a distant sleeper OR a far opposite-flank zombie already handled locally!
                if unit_calm and (((not is_tgt_awake) and dist_e > (u_range + 1.5)) or dist_e > (u_range + 4.0)) and n_u <= (len(self.sectors) + 1):
                    if ut_idx == 0 or (ut_idx == 1 and n_u <= 10 and rangers_alive_cnt >= 1 and len(self.sectors) > rangers_alive_cnt):
                        calm_patrol_ids.add(uid)
                        continue
                if (not self.v3_mode) and ut_idx == 1 and n_u <= 8 and (not is_tgt_awake) and tgt_b_dist > 11.0:
                    has_local_awake = e_arr.shape[0] > 0 and bool((e_active_cand & (np.hypot(e_arr[:, 0] - ux, e_arr[:, 1] - uy) <= u_range + 4.0)).any())
                    if not has_local_awake:
                        bx0, by0 = self.home_xy
                        dx_away, dy_away = bx0 - tx, by0 - ty
                        da = max(1.0, math.hypot(dx_away, dy_away))
                        sx = float(np.clip(bx0 + dx_away / da * 3.8, 4.0, self.n_cells - 4.0))
                        sy = float(np.clip(by0 + dy_away / da * 3.8, 4.0, self.n_cells - 4.0))
                        if math.hypot(sx - ux, sy - uy) > 1.8 and self._can_issue_unit_cmd(uid, "move", sx, sy, t, cooldown_s=1.8, goal_tol=2.2):
                            bk = (int(sx // 3), int(sy // 3))
                            mov_batches.setdefault(bk, (sx, sy, []))[2].append(uid)
                        continue
                # Early perimeter discipline (`n_u <= 8`, legacy v2 or strictly local unit threat in v3):
                # never yank an opposite-flank unit clearing slow Walkers in v3 unless THAT unit has a local threat!
                redirect_thr = has_active_threat if (not self.v3_mode) else bool(unit_has_threat[i])
                if n_u <= 8 and redirect_thr and (not is_tgt_awake) and tgt_b_dist > 11.5 and e_arr.shape[0] > 0 and bool(e_active_cand.any()):
                    d_act = np.where(e_active_cand, np.hypot(e_arr[:, 0] - ux, e_arr[:, 1] - uy), 1e6)
                    j_act = int(np.argmin(d_act))
                    tx, ty = float(e_arr[j_act, 0]), float(e_arr[j_act, 1])
                    dist_e = float(d_act[j_act])
                # If already within firing range, halt any prior pure Move order once (if healthy), else let unit finish its shot!
                if dist_e <= u_range:
                    prev_m = self.unit_last_goal.get(uid)
                    if (
                        prev_m is not None
                        and prev_m[0] == "move"
                        and hp_r >= 0.55
                        and (t - self.unit_last_cmd_t.get(uid, -1e9)) >= 0.30
                    ):
                        stop_ids.append(uid)
                        self._record_unit_cmds([uid], "hold", ux, uy, t)
                    continue
                if self._can_issue_unit_cmd(uid, "atk", tx, ty, t, cooldown_s=1.0, goal_tol=2.5):
                    bk = (int(tx // 3), int(ty // 3))
                    if bk not in atk_batches:
                        atk_batches[bk] = (tx, ty, [uid])
                    else:
                        atk_batches[bk][2].append(uid)
                continue

            if ACT_GUARD_BLDG_0 <= act < ACT_GUARD_BLDG_0 + K_BLDG:
                self.neural_act_counts["PtrBldg"] += 1
                self._unit_last_neural_act[uid] = "PtrBldg"
                slot = act - ACT_GUARD_BLDG_0
                if not bool(b_mask[slot]):
                    continue
                bx, by = float(b_pos[slot, 0]), float(b_pos[slot, 1])
                kcode_s = float(b_kind_code[slot])
                is_pickup_slot = (-0.75 < kcode_s < -0.25)
                if is_pickup_slot:
                    # Micro v3/v4 native Pickup harvesting: sprint onto crate `(bx, by)`, switching to Attack-Move if a mobile
                    # zombie closes within firing range (`min_mob_e_dist_u <= u_range + 1.2`) so Rangers never die holstered!
                    tx, ty = float(np.clip(bx, 4.0, self.n_cells - 4.0)), float(np.clip(by, 4.0, self.n_cells - 4.0))
                    p_key = (round(bx, 1), round(by, 1))
                    v3_targeted_pk_keys.add(p_key)
                    first_t = self._pickup_first_try.setdefault(p_key, t)
                    if (t - first_t) > 12.0:
                        self._pickup_blacklist_until[p_key] = t + 120.0
                        self._pickup_first_try.pop(p_key, None)
                        continue
                    if math.hypot(tx - ux, ty - uy) <= 0.8:
                        continue
                    if min_mob_e_dist_u <= (u_range + 1.2):
                        if self._can_issue_unit_cmd(uid, "atk", tx, ty, t, cooldown_s=1.0, goal_tol=1.8):
                            bk_pk = (int(tx // 3), int(ty // 3))
                            if bk_pk not in atk_batches:
                                atk_batches[bk_pk] = (tx, ty, [uid])
                            else:
                                atk_batches[bk_pk][2].append(uid)
                            if len(self.pickup_events) < 15:
                                n_run_d = float(np.min(np.hypot(e_arr[e_zt_arr >= 1, 0] - tx, e_arr[e_zt_arr >= 1, 1] - ty))) if (e_arr.shape[0] > 0 and bool(((e_zt_arr >= 1) & (e_zt_arr != 8)).any())) else 999.0
                                self.pickup_events.append({"day": self._cur_day, "hour": self._cur_hour, "game_t": round(t, 2), "unit_type": ut_name, "u_xy": [round(ux, 1), round(uy, 1)], "p_xy": [round(tx, 1), round(ty, 1)], "mob_d": round(min_mob_e_dist_u, 1), "runner_d": round(n_run_d, 1), "mode": "atk"})
                        continue
                    if self._can_issue_unit_cmd(uid, "move", tx, ty, t, cooldown_s=1.2, goal_tol=1.5):
                        if p_key not in pickup_mov_batches:
                            pickup_mov_batches[p_key] = (tx, ty, [uid])
                        else:
                            pickup_mov_batches[p_key][2].append(uid)
                        self.stats["pickups_dispatched"] += 1
                        if len(self.pickup_events) < 15:
                            n_run_d = float(np.min(np.hypot(e_arr[e_zt_arr >= 1, 0] - tx, e_arr[e_zt_arr >= 1, 1] - ty))) if (e_arr.shape[0] > 0 and bool(((e_zt_arr >= 1) & (e_zt_arr != 8)).any())) else 999.0
                            self.pickup_events.append({"day": self._cur_day, "hour": self._cur_hour, "game_t": round(t, 2), "unit_type": ut_name, "u_xy": [round(ux, 1), round(uy, 1)], "p_xy": [round(tx, 1), round(ty, 1)], "mob_d": round(min_mob_e_dist_u, 1), "runner_d": round(n_run_d, 1), "mode": "move"})
                    continue
                if slot == 0:
                    # Stand on the safe CC exterior (r=3.6..4.2); in v3 match `micro_sandbox.py` symmetric ring,
                    # in legacy v2 loud units tuck on side away from nearest enemy!
                    if (not self.v3_mode) and ut_idx >= 1 and e_arr.shape[0] > 0:
                        j_n = int(np.argmin(np.hypot(e_arr[:, 0] - bx, e_arr[:, 1] - by)))
                        dx_u, dy_u = bx - float(e_arr[j_n, 0]), by - float(e_arr[j_n, 1])
                    else:
                        dx_u, dy_u = ux - bx, uy - by
                    du = max(1.0, math.hypot(dx_u, dy_u))
                    r_cc = 4.2 if (self.v3_mode or ut_idx == 0) else 3.6
                    tx = float(np.clip(bx + dx_u / du * r_cc, 4.0, self.n_cells - 4.0))
                    ty = float(np.clip(by + dy_u / du * r_cc, 4.0, self.n_cells - 4.0))
                else:
                    dx_b, dy_b = bx - self.home_xy[0], by - self.home_xy[1]
                    db = max(1.0, math.hypot(dx_b, dy_b))
                    # TrapStakes (-1.0) & Ballista (+0.5): stand 1.8 cells INWARD toward CC so zombies walk across stakes
                    # / into Ballista fire! Civil buildings (0.0): stand 4.5 cells OUTWARD to shield & push vision!
                    off_b = -1.8 if (kcode_s < -0.75 or (0.25 < kcode_s < 0.75)) else 4.5
                    tx = float(np.clip(bx + dx_b / db * off_b, 4.0, self.n_cells - 4.0))
                    ty = float(np.clip(by + dy_b / db * off_b, 4.0, self.n_cells - 4.0))
                if math.hypot(tx - ux, ty - uy) <= 2.6:
                    continue
                # Silent move behind CC ONLY when NO awake enemy is actively threatening base (never walk past active breaches!)
                use_silent_move = (
                    (slot == 0) and (ut_idx == 1) and (self.is_wave < 0.5) and (n_u <= 8)
                    and (not (e_arr.shape[0] > 0 and bool(e_active_cand.any())))
                )
                kind = "move" if use_silent_move else "atk"
                if self._can_issue_unit_cmd(uid, kind, tx, ty, t, cooldown_s=1.4, goal_tol=2.8):
                    bk = (int(tx // 3), int(ty // 3))
                    tgt_map = mov_batches if use_silent_move else atk_batches
                    if bk not in tgt_map:
                        tgt_map[bk] = (tx, ty, [uid])
                    else:
                        tgt_map[bk][2].append(uid)
                continue

        # Dispatch batched native TAB commands
        if prio_strong_ids:
            self.dispatch("issue_command", {"type": 1, "commandName": "ZX.Commands.SetTargetPriorityStrongest", "ids": prio_strong_ids})
            self.stats["cmds_dispatched"] += 1
        if prio_near_ids:
            self.dispatch("issue_command", {"type": 1, "commandName": "ZX.Commands.SetTargetPriorityNearest", "ids": prio_near_ids})
            self.stats["cmds_dispatched"] += 1
        if stop_ids:
            self.dispatch("issue_command", {"type": 1, "commandName": "ZX.Commands.Stop", "ids": stop_ids})
            self.stats["cmds_dispatched"] += 1

        if self.v3_mode:
            for k_old in list(self._pickup_first_try.keys()):
                if k_old not in v3_targeted_pk_keys:
                    self._pickup_first_try.pop(k_old, None)

        for tx, ty, uids in pickup_mov_batches.values():
            self.dispatch("move_units", {"ids": uids, "x": round(tx, 1), "y": round(ty, 1)})
            self._record_unit_cmds(uids, "move", tx, ty, t)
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

        # Hybrid calm-period 360° perimeter patrols for idle units (ZERO override of active combat neural actions!)
        if calm_patrol_ids:
            guard_map = self._allocate_perimeter_guards(all_units, self.retreating_ids)
            all_u_ids = {int(u["id"]) for u in all_units}
            busy_non_calm = all_u_ids - calm_patrol_ids
            self._maintain_perimeter_patrols(all_units, guard_map, busy_non_calm, enemies_4, t)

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

    def notify_macro_order(self, unit_ids: List[int], duration_s: float = 6.0, now_t: Optional[float] = None) -> None:
        if now_t is not None:
            t = float(now_t)
        elif self.unit_last_step_t is not None:
            t = float(self.unit_last_step_t)
        else:
            return
        super().notify_macro_order(unit_ids, duration_s=duration_s, now_t=t)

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
            # Never strip the skeleton 1-per-open-sector Ranger defense during early game!
            # Only spare a scout once we have >= max(5, open_sectors + 1) healthy Rangers (or >= 4 if <= 3 openings).
            open_secs = sum(1 for s in self.sectors if not (s.has_wall and s.has_tower))
            min_rangers_to_scout = max(4, min(6, open_secs + 1)) if open_secs <= 3 else max(5, min(6, open_secs + 1))
            if len(rangers) >= min_rangers_to_scout and self.is_wave < 0.5:
                return [rangers[-1]]
            return []
        if wave_imminent and role == "garrison":
            return [u for u in self._collect_all_units(parsed) if int(u["id"]) not in self.retreating_ids]
        # P1 Meso-Coordination: during peacetime (no wave warning), NEVER pull skeleton perimeter sentries
        # (1 per open sector) or the lone early goalkeeper off open tent flanks for peacetime garrison ping-pong!
        open_secs = sum(1 for s in self.sectors if not (s.has_wall and s.has_tower))
        non_ret_all = [u for u in self._collect_all_units(parsed) if int(u["id"]) not in self.retreating_ids]
        if role == "garrison" and (not wave_imminent):
            min_army_for_peace_gar = max(5, open_secs + 2)
            if len(non_ret_all) < min_army_for_peace_gar:
                return []
        # Reserve skeleton Rangers to cover open flanks while excess units answer peacetime garrison / clear
        reserve_rangers = max(3, min(open_secs, 5))
        excess_rangers = rangers[reserve_rangers:] if len(rangers) > reserve_rangers else []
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
            "move_modes": dict(self.move_mode_counts.most_common()),
        }
        return base
