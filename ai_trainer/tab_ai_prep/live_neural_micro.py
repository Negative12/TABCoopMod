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
    GOAL_GARRISON_CHOKE,
    GOAL_PATROL_DEFEND,
    GOAL_RETREAT_SILENCE,
    K_ALLY,
    K_BLDG,
    K_ENEMY,
    SELF_FEAT_DIM,
)

from .micro_v7_sandbox import (
    ALLY_FEAT_V7_DIM,
    BLDG_FEAT_V7_DIM,
    CMD_ATTACK_MOVE,
    CMD_FOCUS_ENEMY_0,
    CMD_MOVE_TO,
    CMD_SET_NEAREST,
    CMD_SET_STRONGEST,
    CMD_STOP,
    ENEMY_FEAT_V7_DIM,
    ENEMY_SPECS_V7,
    FRIENDLY_SPECS_V7,
    FRIENDLY_VET_SPECS_V7,
    HAS_NEAR_ENEMIES_R,
    K_BLDG_V7,
    N_RAYS_V7,
    NUM_UNIT_TYPES_V7,
    SELF_FEAT_V7_DIM,
    TRIAGE_CTX_DIM,
    WALL_WOOD_OFFSET_C,
)

_UNIT_TYPE_TO_IDX: Dict[str, int] = {
    "Ranger": 0,
    "SoldierRegular": 1,
    "Sniper": 2,
    "Lucifer": 3,
    "Thanatos": 3,
    "Titan": 3,
}
_UNIT_TYPE_TO_IDX_V7: Dict[str, int] = {
    "Ranger": 0,
    "SoldierRegular": 1,
    "Sniper": 2,
    "Thanatos": 3,
    "Lucifer": 4,
    "Titan": 5,
}

# Exact vanilla per-unit `(max_hp, range, activity, windup_s, cd_s)` (`vanilla_zxrules_full.json`)
_LIVE_UNIT_SPECS: Dict[str, Tuple[float, float, float, float, float]] = {
    "Ranger": (60.0, 6.0, 1.0, 0.20, 0.80),
    "SoldierRegular": (120.0, 5.0, 3.0, 0.20, 0.30),
    "Sniper": (150.0, 8.0, 10.0, 1.66, 0.54),
    "Lucifer": (500.0, 3.5, 10.0, 0.05, 0.45),
    "Thanatos": (250.0, 10.0, 500.0, 2.46, 0.54),
    "Titan": (800.0, 9.0, 20.0, 0.08, 0.12),
}
_LIVE_UNIT_VET_SPECS: Dict[str, Tuple[float, float, float, float, float]] = {
    "Ranger": (60.0, 6.5, 1.0, 0.10, 0.40),
    "SoldierRegular": (120.0, 5.5, 3.0, 0.16, 0.24),
    "Sniper": (150.0, 8.0, 10.0, 0.83, 0.27),
}

# Exact live `ZXRules` `Life`, `DeffensesLife`, and `WatchRange` values (`vanilla_zxrules_full.json`)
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
_BLDG_DEF_HP: Dict[str, float] = {
    "CommandCenter": 2500.0,
    "TentHouse": 15.0,
    "CottageHouse": 50.0,
    "StoneHouse": 125.0,
    "Sawmill": 50.0,
    "MillWood": 50.0,
    "MillIron": 150.0,
    "PowerPlant": 200.0,
    "Quarry": 50.0,
    "AdvancedQuarry": 150.0,
    "OilPlatform": 125.0,
    "HunterCottage": 40.0,
    "FishermanCottage": 40.0,
    "Farm": 75.0,
    "AdvancedFarm": 125.0,
    "EnergyWoodTower": 35.0,
    "WoodWorkshop": 200.0,
    "StoneWorkshop": 250.0,
    "Foundry": 375.0,
    "SoldiersCenter": 200.0,
    "AdvancedUnitCenter": 250.0,
    "Market": 125.0,
    "WareHouse": 250.0,
    "Bank": 250.0,
    "LookoutTower": 75.0,
    "RadarTower": 125.0,
    "Ballista": 500.0,
    "ShockingTower": 500.0,
    "Executor": 1000.0,
    "WatchTowerWood": 200.0,
    "WatchTowerStone": 500.0,
    "TrapStakes": 150.0,
    "TrapBlades": 350.0,
}
_BLDG_WATCH_RANGE: Dict[str, float] = {
    "CommandCenter": 16.0,
    "TentHouse": 6.0,
    "CottageHouse": 6.0,
    "StoneHouse": 6.0,
    "Sawmill": 6.0,
    "HunterCottage": 6.0,
    "FishermanCottage": 6.0,
    "Farm": 6.0,
    "AdvancedFarm": 6.0,
    "Quarry": 6.0,
    "AdvancedQuarry": 6.0,
    "OilPlatform": 6.0,
    "MillWood": 6.0,
    "MillIron": 6.0,
    "PowerPlant": 7.0,
    "Market": 7.0,
    "Bank": 7.0,
    "WareHouse": 7.0,
    "WoodWorkshop": 7.0,
    "StoneWorkshop": 7.0,
    "Foundry": 7.0,
    "SoldiersCenter": 7.0,
    "AdvancedUnitCenter": 7.0,
    "EnergyWoodTower": 8.0,
    "ShockingTower": 8.0,
    "Ballista": 12.0,
    "Executor": 12.0,
    "LookoutTower": 24.0,
    "RadarTower": 40.0,
    "WatchTowerWood": 0.0,
    "WatchTowerStone": 0.0,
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
_ANGLES16 = np.arange(N_RAYS_V7, dtype=np.float32) * (2.0 * math.pi / float(N_RAYS_V7))
_DIR16 = np.stack([np.cos(_ANGLES16), np.sin(_ANGLES16)], axis=-1)  # [16, 2]
_F_SPECS = np.asarray(FRIENDLY_SPECS_V7, dtype=np.float32)
_F_VET_SPECS = np.asarray(FRIENDLY_VET_SPECS_V7, dtype=np.float32)
_E_SPECS = np.asarray(ENEMY_SPECS_V7, dtype=np.float32)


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
        gray_fog_rays: Optional[bool] = None,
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
        self.chk_valid = np.asarray(chk_valid, dtype=bool)
        self.chk_static = np.asarray(chk_static, dtype=np.float32)
        self.onnx_path = Path(onnx_path)
        stem_lo = self.onnx_path.stem.lower()
        so = ort.SessionOptions()
        so.intra_op_num_threads = 1
        so.inter_op_num_threads = 1
        so.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
        self.sess = ort.InferenceSession(str(self.onnx_path), sess_options=so, providers=["CPUExecutionProvider"])
        out_names = {o.name for o in self.sess.get_outputs()}
        self.v7_mode: bool = ("cmd_logits" in out_names) and ("move_dxdy" in out_names)
        self.has_triage_head: bool = self.v7_mode and ("triage_logits" in out_names)
        self.triage_ctx_dim: int = TRIAGE_CTX_DIM
        self._triage_wall_cd_t: Dict[int, float] = {}
        self._recent_triage_walls: List[Tuple[float, float, float]] = []
        self._last_v7_b_ids: np.ndarray = np.full(K_BLDG_V7, -1, dtype=np.int64)
        self._last_v7_b_is_civ: np.ndarray = np.zeros(K_BLDG_V7, dtype=bool)
        self._last_v7_b_pos: np.ndarray = np.zeros((K_BLDG_V7, 2), dtype=np.float32)
        self._last_v7_b_min_ed: np.ndarray = np.full(K_BLDG_V7, 999.0, dtype=np.float32)
        self._last_v7_b_uatk: np.ndarray = np.zeros(K_BLDG_V7, dtype=np.float32)
        self._last_v7_b_mask: np.ndarray = np.zeros(K_BLDG_V7, dtype=bool)
        self._last_v7_u_pos: np.ndarray = np.zeros((0, 2), dtype=np.float32)
        self._last_v7_u_type: np.ndarray = np.zeros(0, dtype=np.int64)
        self._last_v7_u_range: np.ndarray = np.zeros(0, dtype=np.float32)
        self._last_v7_u_cd_s: np.ndarray = np.zeros(0, dtype=np.float32)
        self.self_feat_dim: int = SELF_FEAT_V7_DIM if self.v7_mode else SELF_FEAT_DIM
        self.enemy_feat_dim: int = ENEMY_FEAT_V7_DIM if self.v7_mode else ENEMY_FEAT_DIM
        for inp in self.sess.get_inputs():
            if inp.name == "self_feat" and len(inp.shape) >= 2 and isinstance(inp.shape[-1], int):
                self.self_feat_dim = int(inp.shape[-1])
            elif inp.name == "enemy_tokens" and len(inp.shape) >= 3 and isinstance(inp.shape[2], int):
                self.enemy_feat_dim = int(inp.shape[2])
            elif inp.name == "bldg_triage_ctx" and len(inp.shape) >= 2 and isinstance(inp.shape[-1], int):
                self.triage_ctx_dim = int(inp.shape[-1])
        self.v6_mode: bool = (not self.v7_mode) and ("v6" in stem_lo)
        self.v5_mode: bool = (not self.v7_mode) and (("v5" in stem_lo) or self.v6_mode)
        self.v4_mode: bool = (not self.v7_mode) and (("v4" in stem_lo) or self.v5_mode)
        self.v4_4_mode: bool = self.v7_mode or self.v5_mode or (
            self.v4_mode and not any(tag in stem_lo for tag in ("v4_0", "v4_1", "v4_2", "v4_3"))
        )
        self.v4_8_mode: bool = self.v7_mode or self.v5_mode or (
            self.v4_mode
            and not any(tag in stem_lo for tag in ("v4_0", "v4_1", "v4_2", "v4_3", "v4_4", "v4_5", "v4_6", "v4_7"))
        )
        self.fog_rays: bool = (True if self.v7_mode else self.v4_4_mode) if fog_rays is None else bool(fog_rays)
        self.gray_fog_rays: bool = (True if self.v7_mode else self.v4_8_mode) if gray_fog_rays is None else bool(gray_fog_rays)
        self.v3_mode: bool = (self.v7_mode or ("v3" in stem_lo) or self.v4_mode or self.v5_mode) if v3_mode is None else bool(v3_mode)
        # Micro v7 UI-honest wave state & factual parallel teammate command telemetry
        self.wave_dir: Tuple[float, float] = (0.0, 0.0)
        self.wave_has_dir: float = 0.0
        self.wave_countdown: float = 1.0
        self._unit_v7_cmd_kind: Dict[int, int] = {}
        self._unit_v7_cmd_target: Dict[int, Tuple[float, float]] = {}
        self._unit_v7_in_combat: Dict[int, float] = {}
        self._last_sector_min_ed: np.ndarray = np.full(K_BLDG, 999.0, dtype=np.float32)
        self.noise_mul = float(noise_mul)

        # Precompute blocked cell mask `[H, W]` for exact O(1) 8-ray passability lookup!
        self.blocked_mask: Optional[np.ndarray] = None
        self._bldg_path_field_cache: Dict[Tuple[int, int], Tuple[np.ndarray, np.ndarray]] = {}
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
        self._unit_last_v7_diag: Dict[int, Dict[str, Any]] = {}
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
        self._last_u_moving_est: np.ndarray = np.zeros(0, dtype=bool)
        self._last_top_enemy_id: np.ndarray = np.zeros((0, K_ENEMY), dtype=np.int64)
        self._unit_focus_tgt: Dict[int, int] = {}
        # v25.0 Structured Pre-Breach Defense-Pressure Feedback -> Macro & Placement
        self.frontline_pressure_ema: float = 0.0
        self.attrition_pressure_ema: float = 0.0
        self.choke_pressure_ema: np.ndarray = np.zeros(int(self.chk_static.shape[0]), dtype=np.float32)
        self.active_pressure_points: List[Tuple[float, float, float]] = []
        self._prev_death_cnt_p: int = 0
        # Layer-1 Immediate Defense-Zone Sync: recently placed buildings `(short_type, x, y, placed_t)` merged
        # into `bldg_tokens` on tick 0 before `parsed["buildings"]` catches up!
        self._recent_placed_bldgs: List[Tuple[str, float, float, float]] = []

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
        self._last_u_moving_est = np.zeros(0, dtype=bool)
        self._last_top_enemy_id = np.zeros((0, K_ENEMY), dtype=np.int64)
        self._unit_focus_tgt.clear()
        self.frontline_pressure_ema = 0.0
        self.attrition_pressure_ema = 0.0
        self.choke_pressure_ema = np.zeros(int(self.chk_static.shape[0]), dtype=np.float32)
        self.active_pressure_points.clear()
        self._prev_death_cnt_p = 0
        self._recent_placed_bldgs.clear()
        self._triage_wall_cd_t.clear()
        self._recent_triage_walls.clear()
        self.unit_prio.clear()
        self.unit_prio_last_t.clear()
        self._unit_last_neural_act.clear()
        self._unit_last_v7_diag.clear()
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
        self.wave_dir = (0.0, 0.0)
        self.wave_has_dir = 0.0
        self.wave_countdown = 1.0
        self._unit_v7_cmd_kind.clear()
        self._unit_v7_cmd_target.clear()
        self._unit_v7_in_combat.clear()

    def set_wave_ui_state(
        self,
        wave_active: bool,
        wave_ang: Optional[float],
        wave_all_dir: bool,
        hrs_to_wave: float,
    ) -> None:
        """Feeds 100% UI-honest minimap skull direction & wave timer directly into Micro v7 (`self_feat[46..49]`)."""
        self.is_wave = 1.0 if wave_active else 0.0
        if (wave_active or hrs_to_wave <= 12.0) and (wave_ang is not None) and (not wave_all_dir):
            self.wave_dir = (float(math.cos(wave_ang)), float(math.sin(wave_ang)))
            self.wave_has_dir = 1.0
        else:
            self.wave_dir = (0.0, 0.0)
            self.wave_has_dir = 0.0
        self.wave_countdown = 0.0 if wave_active else float(np.clip(float(hrs_to_wave) / 24.0, 0.0, 1.0))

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

    def _build_watch_circles(
        self,
        u_pos: np.ndarray,
        u_type: np.ndarray,
        parsed: Optional[Dict[str, Any]] = None,
    ) -> np.ndarray:
        """Builds `[M, 3]` `(x, y, watch_r + 0.5)` circles for all alive friendly units & completed structures."""
        vis_mul = 1.10 if self.noise_mul >= 1.25 else 1.0
        circles: List[Tuple[float, float, float]] = [
            (float(self.home_xy[0]), float(self.home_xy[1]), 16.0 * vis_mul + 0.5)
        ]
        for ui in range(u_pos.shape[0]):
            wr_u = float(_F_SPECS[int(u_type[ui]), 9]) * vis_mul + 0.5
            circles.append((float(u_pos[ui, 0]), float(u_pos[ui, 1]), wr_u))
        if parsed is not None:
            cc_d = parsed.get("cc")
            if cc_d is not None:
                circles[0] = (float(cc_d["x"]), float(cc_d["y"]), 16.0 * vis_mul + 0.5)
            no_vis_set = {"CommandCenter", "TrapStakes", "TrapBlades", "WallWood", "WallStone", "GateWood", "GateStone", "WatchTowerWood", "WatchTowerStone"}
            for b_t, b_list in (parsed.get("buildings") or {}).items():
                if b_t in no_vis_set:
                    continue
                base_wr = float(_BLDG_WATCH_RANGE.get(b_t, 6.0))
                if base_wr <= 0.1:
                    continue
                wr_b = base_wr * vis_mul + 0.5
                for b_item in b_list:
                    circles.append((float(b_item["x"]), float(b_item["y"]), wr_b))
        return np.asarray(circles, dtype=np.float32)

    def _build_solid_bldg_obstacles(self, parsed: Optional[Dict[str, Any]] = None) -> np.ndarray:
        """Builds `[M_b, 3]` `(x, y, radius_sq)` circles for solid player structures (excluding passable Gates & Traps)
        so ray passability and kite deflection match exact `ZXGame.dxprj` footprints (`1x1` vs `2x2+`)."""
        obs_list: List[Tuple[float, float, float]] = [(float(self.home_xy[0]), float(self.home_xy[1]), 4.41)]
        if parsed is not None:
            cc_d = parsed.get("cc")
            if cc_d is not None:
                obs_list[0] = (float(cc_d["x"]), float(cc_d["y"]), 4.41)
            passable_set = {"CommandCenter", "GateWood", "GateStone", "TrapStakes", "TrapBlades"}
            small_set = {
                "WallWood", "WallStone", "EnergyWoodTower", "TeslaTower",
                "HunterCottage", "FishermanCottage",
                "WatchTowerWood", "WatchTowerStone", "LookoutTower", "RadarTower",
            }
            for b_t, b_list in (parsed.get("buildings") or {}).items():
                if b_t in passable_set:
                    continue
                r_sq = 0.75 if b_t in small_set else 1.82
                for b_item in b_list:
                    obs_list.append((float(b_item["x"]), float(b_item["y"]), r_sq))
        return np.asarray(obs_list, dtype=np.float32)

    def _compute_8ray_passability_live(
        self,
        u_pos: np.ndarray,
        explored32: Optional[Any] = None,
        watch_circles: Optional[np.ndarray] = None,
        use_gray_fog: Optional[bool] = None,
        solid_b_obs: Optional[np.ndarray] = None,
    ) -> np.ndarray:
        """Exact 1:1 counterpart to `BatchMicroSandbox._compute_8ray_passability()` using live terrain/objects,
        solid player buildings, and live `explored32` + friendly `WatchRange` lookahead `[6.0, 10.5, 15.0]` cells:
          - Obstacle=`0.0`, Unexplored black fog=`0.30`, Explored-but-unwatched gray fog=`0.45` (Micro v4_8+),
            Actively watched bright vision=`1.0`."""
        n = u_pos.shape[0]
        if n == 0:
            return np.ones((0, 8), dtype=np.float32)
        has_b_obs = solid_b_obs is not None and solid_b_obs.shape[0] > 0
        if self.blocked_mask is None and (not has_b_obs) and (not (self.fog_rays and explored32 is not None)):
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
        if has_b_obs and solid_b_obs is not None:
            # Fold near+mid (`2.5c, 5.5c`) solid-building hits into 1 of the 3 passability slots (`1.0 -> 0.67`, 1:1 with
            # `micro_sandbox.py`), preferring open streets (`1.0`) over building walls (`0.67`) while keeping dense inner
            # housing (`0.67 >= 0.50`) strictly preferred over unwatched outer gray/black fog (`0.45 / 0.30`)!
            p_01 = pts[:, :, 0:2, :].reshape(-1, 2)
            dx_bo = p_01[:, None, 0] - solid_b_obs[None, :, 0]
            dy_bo = p_01[:, None, 1] - solid_b_obs[None, :, 1]
            hit_bo_01 = ((dx_bo * dx_bo + dy_bo * dy_bo) <= solid_b_obs[None, :, 2]).any(axis=-1).reshape(n, 8, 2).any(axis=-1)
            clear[:, :, 0] = clear[:, :, 0] & (~hit_bo_01)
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
                do_gray = self.gray_fog_rays if use_gray_fog is None else bool(use_gray_fog)
                if do_gray:
                    wc = (
                        watch_circles
                        if (watch_circles is not None and watch_circles.shape[0] > 0)
                        else np.array([[float(self.home_xy[0]), float(self.home_xy[1]), 16.5]], dtype=np.float32)
                    )
                    f_flat = fpts.reshape(-1, 2)  # [N*8*3, 2]
                    dx_w = f_flat[:, None, 0] - wc[None, :, 0]
                    dy_w = f_flat[:, None, 1] - wc[None, :, 1]
                    pt_watched = ((dx_w * dx_w + dy_w * dy_w) <= (wc[None, :, 2] ** 2)).any(axis=-1).reshape(n, 8, 3)
                    fog_tier = np.where(pt_exp & pt_watched, 1.0, np.where(pt_exp, 0.45, 0.30)).astype(np.float32)
                    return clear_mean * fog_tier.mean(axis=-1)
                fog_mean = np.where(pt_exp, 1.0, 0.30).astype(np.float32).mean(axis=-1)
                return clear_mean * fog_mean
        return clear_mean

    def _has_clear_shot(self, ux: float, uy: float, ex: float, ey: float) -> bool:
        """Returns False if any interior tile along `(ux, uy) -> (ex, ey)` is blocked by trees/rocks/water (`blocked_mask`),
        so units obstructed by forest edges or cliffs dispatch `ZX.Commands.Attack` to step around the obstacle."""
        if self.blocked_mask is None:
            return True
        h, w = self.blocked_mask.shape
        for frac in (0.22, 0.36, 0.50, 0.64, 0.78):
            ix = int(round(ux + (ex - ux) * frac))
            iy = int(round(uy + (ey - uy) * frac))
            if 0 <= ix < w and 0 <= iy < h and bool(self.blocked_mask[iy, ix]):
                return False
        return True

    def _select_top_buildings(
        self,
        parsed: Dict[str, Any],
        e_pos: np.ndarray,
        e_vel: Optional[np.ndarray] = None,
        raw_pickups: Optional[List[Any]] = None,
        e_type: Optional[np.ndarray] = None,
        explored32: Optional[Any] = None,
        now_t: float = 0.0,
        doom_pos: Optional[np.ndarray] = None,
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
            skel_under_atk = is_skel_pk and (len(self.bldg_under_atk_map) > 0)
            best_pk_d = 14.5 if (self.v4_mode and is_skel_pk) else 24.0
            for pk in ([] if skel_under_atk else raw_pickups):
                px_k, py_k = float(pk[1]), float(pk[2])
                p_key = (round(px_k, 1), round(py_k, 1))
                if cur_t_pk < self._pickup_blacklist_until.get(p_key, -1e9):
                    continue
                if self.v4_mode and e_pos.shape[0] > 0:
                    d_pk_e = np.hypot(e_pos[:, 0] - px_k, e_pos[:, 1] - py_k)
                    if is_skel_pk and bool((d_pk_e <= 7.0).any()):
                        continue
                    if int((d_pk_e <= 5.5).sum()) >= 3:
                        continue
                    if e_type is not None and e_type.shape[0] == e_pos.shape[0]:
                        if bool(((e_type >= 1) & (d_pk_e <= 10.0)).any()):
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
            n_units_ch = sum(len(v) for v in (parsed.get("units") or {}).values())
            is_skel_ch = 0 < n_units_ch <= 6
            max_anc_r = min(18.5, max(13.5, med_r + 6.0)) if is_skel_ch else min(30.0, max(20.0, med_r + 10.0))
            safe_nat_chokes = self._cached_nat_chokes
            if doom_pos is not None and doom_pos.shape[0] > 0 and safe_nat_chokes:
                safe_nat_chokes = [
                    nc for nc in safe_nat_chokes
                    if float(np.min(np.hypot(nc.x - doom_pos[:, 0], nc.y - doom_pos[:, 1]))) > 14.5
                ]
            snapped_chokes = snap_sector_anchors_to_natural_chokes(
                safe_nat_chokes,
                cc_xy=(hx, hy),
                sector_outer_r=sec_outer_r,
                n_sectors=max_civil,
                max_anchor_r=max_anc_r,
            )

            next_slot = 1
            for s_idx in range(max_civil):
                if next_slot >= K_BLDG:
                    break
                items = sec_items[s_idx]
                nat_ch = snapped_chokes[s_idx] if s_idx < len(snapped_chokes) else None
                if items:
                    # Outermost structure in this angular sector defines the calm building rim; HOWEVER, whenever an inner/side
                    # building in this sector is actively under attack (`max_ua >= 0.25`) or has an intruder within `<= 5.0c`
                    # (`live_run90l` fix!), anchor `b_pos[slot]` directly on THAT threatened building so `PtrBldg(slot)`
                    # intercepts the biter instead of marching +4c outside a distant calm outer Tesla/Quarry!
                    min_hpr = min(it[3] for it in items)
                    max_ua = max(it[4] for it in items)
                    min_ed_sec = min(it[7] for it in items)
                    if max_ua >= 0.25 or min_ed_sec <= 9.0:
                        anchor_it = max(items, key=lambda it: (1.0 if it[4] >= 0.25 else 0.0, -it[7], -it[3]))
                    else:
                        anchor_it = max(items, key=lambda it: it[0])
                    _, bx_o, by_o, _, _, bid_o, kcode_o, _ = anchor_it
                    min_ed_nc = (
                        float(np.min(np.hypot(nat_ch.x - e_pos[:, 0], nat_ch.y - e_pos[:, 1])))
                        if (nat_ch is not None and e_pos.shape[0] > 0)
                        else 999.0
                    )
                    use_choke = (
                        (nat_ch is not None)
                        and (max_ua < 0.25)
                        and (min_ed_sec > 9.0)
                        and (min_ed_nc > 7.5)
                        and (kcode_o <= 0.25)
                    )
                    ax_o = nat_ch.x if use_choke and nat_ch is not None else bx_o
                    ay_o = nat_ch.y if use_choke and nat_ch is not None else by_o
                    if use_choke:
                        min_ed_sec = min(min_ed_sec, min_ed_nc)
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
                    # Unexpanded open flank around CC: prefer a nearby clear explored narrow natural chokepoint if safe,
                    # else emit a walkable r=5.8 CC-perimeter watch anchor unless blocked by cliff/water!
                    if nat_ch is not None:
                        min_ed_w = float(np.min(np.hypot(nat_ch.x - e_pos[:, 0], nat_ch.y - e_pos[:, 1]))) if e_pos.shape[0] > 0 else 999.0
                        max_bare_ch_r = 12.5 if is_skel_ch else max_anc_r
                        if min_ed_w > 8.0 and math.hypot(nat_ch.x - hx, nat_ch.y - hy) <= max_bare_ch_r:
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
                u_moving_est[i] = (math.hypot(ux - prev_xy[0], uy - prev_xy[1]) / dt_s) > 0.65
            self.unit_prev_pos[uid] = (ux, uy)
            # Prefer exact live engine `LayerActivity[ux>>2, uy>>2]` when exported by ControlServer; else local mirror!
            if "noise" in u and u["noise"] is not None:
                u_noise[i] = float(u["noise"])
            else:
                gx_u, gy_u = int(ux) >> 2, int(uy) >> 2
                u_noise[i] = float(
                    max(
                        self.macro_cell_activity.get((gx_u + dx_n, gy_u + dy_n), 0)
                        for dx_n in (-1, 0, 1)
                        for dy_n in (-1, 0, 1)
                    )
                )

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
            e_tgt_ids = [int(e[6]) if (len(e) >= 7 and float(e[3]) > 0.5) else 0 for e in enemies]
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
            e_ids = []
            e_tgt_ids = []
            e_vel = np.zeros((0, 2), dtype=np.float32)
            self.prev_enemies_xy = None

        e_mobile_m = (e_type != 7) if (self.v3_mode and m_e > 0) else np.ones(m_e, dtype=bool)
        doom_pts = e_pos[~e_mobile_m] if (self.v3_mode and m_e > 0 and bool((~e_mobile_m).any())) else None
        b_pos, b_hp_r, b_uatk, b_mask, _b_ids, b_kind_code = self._select_top_buildings(
            parsed,
            e_pos[e_mobile_m],
            e_vel[e_mobile_m],
            raw_pickups=raw_pickups,
            e_type=e_type[e_mobile_m],
            explored32=explored32,
            now_t=cur_t,
            doom_pos=doom_pts,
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
            e_near_u_idx = np.argmin(ue_dist, axis=0)                                 # [E]
            e_min_u_d = ue_dist[e_near_u_idx, np.arange(m_e)]                         # [E]
            to_u_vec = u_pos[e_near_u_idx] - e_pos
            u_approach_spd = (e_vel[:, 0] * to_u_vec[:, 0] + e_vel[:, 1] * to_u_vec[:, 1]) / np.maximum(0.5, e_min_u_d)
            e_spd = np.linalg.norm(e_vel, axis=-1)
            to_b_vec = near_b_xy_for_e - e_pos
            approach_spd = (e_vel[:, 0] * to_b_vec[:, 0] + e_vel[:, 1] * to_b_vec[:, 1]) / np.maximum(0.5, e_min_b_d)
            e_is_wat = e_wat > 0.5
            # Parity with `micro_sandbox.py` (where sleepers have `vel == 0`):
            # In real TAB, ambient sleeping Walkers randomly mill around at `0.15..0.40 c/s`. Require EITHER
            # genuine sprint speed (`>= 0.65 c/s`), directional approach toward a building (`<=15c`) or unit (`<=10.5c`),
            # damage taken, or active aggro range so far ambient sleepers never fake `e_awake = 1.0`!
            e_approaching_b = e_is_wat & (e_min_b_d <= 15.0) & (approach_spd >= 0.14)
            e_approaching_u = e_is_wat & (e_min_u_d <= 10.5) & (u_approach_spd >= 0.14)
            e_sprinting_vis = e_is_wat & (e_spd >= 0.65)
            e_aggro = _E_SPECS[e_type, 4]
            e_has_tgt_vis = e_is_wat & (np.array(e_tgt_ids, dtype=np.int64) > 0)
            e_awake = (
                e_has_tgt_vis
                | e_sprinting_vis
                | e_approaching_b
                | e_approaching_u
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
                    gx_u, gy_u = int(u_pos[i, 0]) >> 2, int(u_pos[i, 1]) >> 2
                    u_noise[i] = float(
                        max(
                            self.macro_cell_activity.get((gx_u + dx_n, gy_u + dy_n), 0)
                            for dx_n in (-1, 0, 1)
                            for dy_n in (-1, 0, 1)
                        )
                    )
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
        # Steeper pre-contact ramp inside 8.5c (exact 1:1 with `BatchMicroV7Sandbox.get_obs()`)!
        near_ramp_l = np.clip((8.5 - b_min_e_d) / 8.5, 0.0, 1.0) ** 2
        b_threat = np.where(
            b_vuln_mask,
            np.clip((16.0 - b_min_e_d) / 16.0, 0.0, 1.0) + 0.85 * near_ramp_l + b_uatk * 1.5,
            -1.0,
        )
        # Per-unit deconflicted obstacle-aware alert (`v10f`, exact 1:1 with `BatchMicroV7Sandbox.get_obs()`):
        # Compute real around-mountain path distance & heading via fast local BFS for threatened buildings so a
        # Ranger separated by a 6-cell mountain ridge (`DS22`) never looks artificially close or walks into rock!
        n_b_al = int(b_pos.shape[0])
        ub_d_al = np.linalg.norm(b_pos[None, :, :] - u_pos[:, None, :], axis=-1).astype(np.float32)  # [n, n_b_al]
        ub_d_eff = ub_d_al.copy()
        path_dirs_cache: Dict[int, Tuple[np.ndarray, np.ndarray, np.ndarray]] = {}
        if self.blocked_mask is not None:
            for bi_p in range(n_b_al):
                if bool(b_vuln_mask[bi_p]) and float(b_threat[bi_p]) > 0.05:
                    pd_b, pdir_b, pblk_b = self._compute_bldg_path_detour_live(b_pos[bi_p], u_pos)
                    ub_d_eff[:, bi_p] = pd_b
                    if bool(pblk_b.any()):
                        path_dirs_cache[bi_p] = (pd_b, pdir_b, pblk_b)
        if n > 1:
            eye_u_al = np.eye(n, dtype=bool)[:, :, None]
            closer_or_guard_j = (
                (ub_d_eff[None, :, :] < (ub_d_eff[:, None, :] - 0.75))
                | (ub_d_eff[None, :, :] <= 6.5)
            ) & (~eye_u_al)
            other_cov_ib = closer_or_guard_j.sum(axis=1).astype(np.float32)  # [n, n_b_al]
        else:
            other_cov_ib = np.zeros((n, n_b_al), dtype=np.float32)
        b_thr_exp = np.broadcast_to(b_threat[None, :], (n, n_b_al))
        eff_b_thr_u = np.where(
            b_thr_exp > 0.0,
            b_thr_exp / (1.0 + 1.15 * other_cov_ib) - 0.008 * ub_d_eff,
            b_thr_exp,
        )
        top_b_idx_u = np.argmax(eff_b_thr_u, axis=-1)  # [n]
        alert_pos_u = b_pos[top_b_idx_u]  # [n, 2]
        alert_urg_u = (np.clip(b_threat[top_b_idx_u], 0.0, 2.0) / 2.0).astype(np.float32)
        allies_near_alert_u = (
            np.linalg.norm(u_pos[None, :, :] - alert_pos_u[:, None, :], axis=-1) <= 8.5
        ).sum(axis=-1).astype(np.float32)
        self._last_v7_u_pos = u_pos.copy()
        self._last_v7_u_type = u_type.copy()
        self._last_v7_u_range = u_range_arr.copy()
        self._last_v7_u_cd_s = np.array([self.unit_cd_est.get(int(u["id"]), 0.0) for u in all_units], dtype=np.float32)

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
        self._last_u_moving_est = u_moving_est.copy()
        watch_circles = self._build_watch_circles(u_pos, u_type, parsed=parsed)
        solid_b_obs = self._build_solid_bldg_obstacles(parsed=parsed)
        sf[:, 13:21] = self._compute_8ray_passability_live(
            u_pos, explored32=explored32, watch_circles=watch_circles, solid_b_obs=solid_b_obs
        )
        self._last_rays_3tier = (
            sf[:, 13:21].copy()
            if self.gray_fog_rays
            else self._compute_8ray_passability_live(
                u_pos, explored32=explored32, watch_circles=watch_circles, use_gray_fog=True, solid_b_obs=solid_b_obs
            )
        )

        for i, u in enumerate(all_units):
            ug_t, ug_x, ug_y, ug_u = self._resolve_unit_goal(int(u["id"]))
            sf[i, 21 + ug_t] = 1.0
            rgx = ug_x - float(u_pos[i, 0])
            rgy = ug_y - float(u_pos[i, 1])
            sf[i, 25] = float(np.clip(rgx / 28.0, -1.5, 1.5))
            sf[i, 26] = float(np.clip(rgy / 28.0, -1.5, 1.5))
            sf[i, 27] = float(np.clip(math.hypot(rgx, rgy) / 28.0, 0.0, 1.5))
            sf[i, 28] = ug_u

        rel_al = alert_pos_u - u_pos
        sf[:, 29] = np.clip(rel_al[:, 0] / 28.0, -1.5, 1.5)
        sf[:, 30] = np.clip(rel_al[:, 1] / 28.0, -1.5, 1.5)
        sf[:, 31] = alert_urg_u
        sf[:, 32] = np.clip(allies_near_alert_u / 6.0, 0.0, 2.0)
        self.init_unit_cnt = max(self.init_unit_cnt, float(n))
        sf[:, 33] = float(np.clip(float(n) / max(1.0, self.init_unit_cnt), 0.0, 1.0))
        mobile_aw_cnt = float((e_awake & (e_type != 7)).sum()) if (self.v3_mode and m_e > 0) else float(e_awake.sum())
        sf[:, 34] = float(np.clip(mobile_aw_cnt / 30.0, 0.0, 1.5))
        sf[:, 35] = self.is_wave
        sf[:, 36] = self.noise_mul / 2.0
        sf[:, 37] = float(np.clip(global_min_e_b / 20.0, 0.0, 1.5))

        # --- 2. Hybrid Top-16 Visible Enemy Tokens `[N, 16, 12|14]` ---
        e_feat_d = int(getattr(self, "enemy_feat_dim", ENEMY_FEAT_DIM))
        e_tok = np.zeros((n, K_ENEMY, e_feat_d), dtype=np.float32)
        e_mask = np.zeros((n, K_ENEMY), dtype=bool)
        top_enemy_xy = np.zeros((n, K_ENEMY, 2), dtype=np.float32)
        top_enemy_id = np.full((n, K_ENEMY), -1, dtype=np.int64)
        player_bldg_ids: set[int] = set()
        if e_feat_d >= 14:
            cc_o = parsed.get("cc")
            if cc_o is not None and cc_o.get("id") is not None:
                player_bldg_ids.add(int(cc_o["id"]))
            for bl_o in (parsed.get("buildings") or {}).values():
                for bo in bl_o:
                    if bo.get("id") is not None:
                        player_bldg_ids.add(int(bo["id"]))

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
                    top_enemy_id[i, sl] = int(enemies[ei][5]) if len(enemies[ei]) >= 6 else -1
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
                    if e_feat_d >= 14:
                        tgt_e_id = int(e_tgt_ids[ei]) if ei < len(e_tgt_ids) else 0
                        if float(e_wat[ei]) > 0.5 and tgt_e_id > 0:
                            uid_self = int(all_units[i]["id"])
                            e_tok[i, sl, 12] = 1.0 if (tgt_e_id == uid_self) else 0.0
                            e_tok[i, sl, 13] = 1.0 if (tgt_e_id in player_bldg_ids) else 0.0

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
        self._last_top_enemy_id = top_enemy_id
        self._last_explored32 = explored32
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

        enemies: List[Tuple[float, float, int, int, float, int, int]] = []
        enemies_4: List[Tuple[float, float, int, int]] = []
        for erow in (obs.get("visibleEnemies") or []):
            zt = int(erow[0])
            if zt == 8 and (not self.v3_mode):
                continue
            ex, ey = float(erow[1]), float(erow[2])
            is_wat = int(erow[3]) if len(erow) >= 4 else 1
            hp_r = float(np.clip(float(erow[4]) / 100.0, 0.01, 1.0)) if len(erow) >= 5 else 1.0
            eid = int(erow[5]) if len(erow) >= 6 else -1
            tgt_eid = int(erow[6]) if (len(erow) >= 7 and is_wat == 1) else 0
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
            enemies.append((ex, ey, zt, is_wat, hp_r, eid, tgt_eid))
            if zt != 8:
                enemies_4.append((ex, ey, zt, is_wat))

        # 1. Track building damage reflexes BEFORE emergency demolish (including under-construction buildings!)
        #    Real TAB zombies swing every ~1.2..1.6s and 16x speed polls span dt_s ~ 0.4..1.2s, so use a 2.0s
        #    half-life (keeping `b_uatk >= 0.55` continuously across bites, 1:1 with sandbox continuous damage,
        #    and decaying cleanly to 0 within ~5-6s after the threat is cleared!).
        decay_f = 0.5 ** min(dt_s / 2.0, 4.0)
        for k in list(self.bldg_under_atk_map.keys()):
            self.bldg_under_atk_map[k] *= decay_f
            if self.bldg_under_atk_map[k] < 0.10:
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
                        "last_v7_diag": self._unit_last_v7_diag.get(uid_old),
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
        # Detect sudden building loss/infection between ticks (e.g., 60-HP tent or infected under-construction
        # WoodWorkshop disappearing in 1 poll) and immediately flag an active breach on the nearest survivor!
        lost_bldg_pts: List[Tuple[float, float]] = []
        if self._prev_bldg_meta:
            for bid_old, bm in self._prev_bldg_meta.items():
                if bid_old not in cur_bldg_meta and bid_old not in self.demolished_ids:
                    ne_info = _nearest_enemy_info(bm["x"], bm["y"], max_r=8.5)
                    if ne_info is not None:
                        _record_breach("lost", bid_old, bm["type"], bm["x"], bm["y"], 0, bm["hp"])
                        any_bldg_hit = True
                        lost_bldg_pts.append((float(bm["x"]), float(bm["y"])))
                        urgent_bldg_hit_pts.append((float(bm["x"]), float(bm["y"])))
        self._prev_bldg_meta = cur_bldg_meta
        self.prev_bldg_hp = cur_bldg_hp

        # 2. Safety backstop: retire legacy rule `_emergency_demolish_bitten_buildings` whenever a 4-output
        #    neural triage ONNX (`v8_14+`) is active (zero rule interference!); keep post-clear auto-repair.
        if not self.has_triage_head:
            self._emergency_demolish_bitten_buildings(parsed, enemies_4, now_t=t)
        eco_r = obs.get("economy") or {}
        self._auto_repair_cleared_buildings(
            parsed,
            enemies_4,
            now_t=t,
            gold_avail=(float(eco_r["gold"]) if "gold" in eco_r else None),
            stone_avail=(float(eco_r["stone"]) if "stone" in eco_r else None),
        )
        breach_or_dem_pts = (
            list(getattr(self, "last_breached_pts", []))
            + list(getattr(self, "last_demolished_pts", []))
            + lost_bldg_pts
        )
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
        if self.v7_mode:
            return self._step_v7(all_units, enemies, parsed, obs, dt_s, t, any_bldg_hit)
        # Peacetime urgent breach recall & wave wrong-flank impact pivot (`live_run91h/n` fix):
        # 1. Peacetime (`is_wave < 0.5`): if a housing/CC/core facility takes damage, release `GOAL_GARRISON_CHOKE` /
        #    `GOAL_CLEAR_PUSH` locks immediately so nearby chokepoint garrisons rush to save the bitten flank!
        # 2. Wave-time (`is_wave >= 0.5`): if an actual building hit lands `> 8.5c` away from `self.goal_pos`, pivot
        #    `goal_pos` directly onto the impacted flank and clear stale wrong-choke `unit_goals`!
        hit_piv_pts = list(urgent_bldg_hit_pts) + list(breach_or_dem_pts) + list(minor_bldg_hit_pts)
        if self.is_wave < 0.5 and (
            len(urgent_bldg_hit_pts) > 0
            or len(breach_or_dem_pts) > 0
            or len(self.bldg_under_atk_map) >= 2
            or any(cur_bldg_meta.get(bid_u, {}).get("type", "") in _URGENT_HIT_TYPES for bid_u in self.bldg_under_atk_map)
        ):
            for uid_rel, ug_rel in list(self.unit_goals.items()):
                if ug_rel[0] in (GOAL_GARRISON_CHOKE, GOAL_CLEAR_PUSH):
                    self.unit_goals.pop(uid_rel, None)
            if self.goal_type in (GOAL_GARRISON_CHOKE, GOAL_CLEAR_PUSH):
                self.goal_type = GOAL_PATROL_DEFEND
                self.goal_pos = (self.home_xy[0], self.home_xy[1])
                self.macro_urgency = 0.50
        elif self.is_wave >= 0.5 and hit_piv_pts:
            hx_piv, hy_piv = hit_piv_pts[0]
            if math.hypot(hx_piv - self.goal_pos[0], hy_piv - self.goal_pos[1]) > 8.5:
                for uid_rel, ug_rel in list(self.unit_goals.items()):
                    if ug_rel[0] in (GOAL_GARRISON_CHOKE, GOAL_CLEAR_PUSH):
                        self.unit_goals.pop(uid_rel, None)
                self.goal_type = GOAL_GARRISON_CHOKE
                self.goal_pos = (hx_piv, hy_piv)
                self.macro_urgency = 0.98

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
            if self.v5_mode:
                # Micro v5 pure 5-atom native TAB command mode:
                # Mask ONLY provably no-op priority toggles (already in that state, <4s cooldown, or no visible
                # enemy within `u_range + 2.5`) and invalid empty entity/building slots — ZERO strategy heuristics!
                uid_v5 = int(all_units[idx_u]["id"])
                ux_v5, uy_v5 = float(all_units[idx_u]["x"]), float(all_units[idx_u]["y"])
                ut_name_v5 = str(all_units[idx_u]["type"])
                ut_v5 = _UNIT_TYPE_TO_IDX.get(ut_name_v5, 0)
                spec_v5 = _LIVE_UNIT_SPECS.get(ut_name_v5)
                ur_v5 = spec_v5[1] if spec_v5 is not None else float(_F_SPECS[ut_v5, 3])
                md_v5 = float(np.min(np.hypot(e_arr[:, 0] - ux_v5, e_arr[:, 1] - uy_v5))) if e_arr.shape[0] > 0 else 999.0
                cur_prio_v5 = self.unit_prio.get(uid_v5, 0)
                prio_cd_v5 = (t - self.unit_prio_last_t.get(uid_v5, -1e9)) < 4.0
                no_near_e_v5 = md_v5 > (ur_v5 + 2.5)
                if prio_cd_v5 or cur_prio_v5 == 1 or no_near_e_v5:
                    lg_row[ACT_SET_STRONGEST] = -1e9
                if prio_cd_v5 or cur_prio_v5 == 0 or no_near_e_v5:
                    lg_row[ACT_SET_NEAREST] = -1e9
                for sl_m in range(K_ENEMY):
                    # Fog-honest TAB physics: an enemy in unwatched gray fog (`is_watched == 0`) is invisible
                    # on screen and CANNOT be entity-locked with `ZX.Commands.Attack(targetEntityId)`!
                    # (The remembered token still stays in `enemy_tokens` for spatial awareness/avoidance.)
                    if (not bool(feed["enemy_mask"][idx_u, sl_m])) or (float(feed["enemy_tokens"][idx_u, sl_m, 6]) <= 0.5):
                        lg_row[ACT_ENGAGE_ENEMY_0 + sl_m] = -1e9
                for sl_b in range(K_BLDG):
                    if not bool(b_mask[sl_b]):
                        lg_row[ACT_GUARD_BLDG_0 + sl_b] = -1e9
                return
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
            # Anti-cross-base decoy yank on `PtrEnemy` (`ACT_ENGAGE_ENEMY_0..15`):
            # Only suppress distant opposite-flank enemies (`> 19.5c`) when `claimed_pts` is passed (meaning >=1 REAL
            # active responder has ALREADY committed to intercepting within `7.5c` of `(ex_m, ey_m)` on THIS tick!).
            if self.v4_mode and n_u <= 10 and (not is_breach_emergency) and self._resolve_unit_goal(uid_i)[0] == GOAL_PATROL_DEFEND:
                for sl_m in range(K_ENEMY):
                    if not bool(feed["enemy_mask"][idx_u, sl_m]):
                        lg_row[ACT_ENGAGE_ENEMY_0 + sl_m] = -1e9
                        continue
                    ex_m, ey_m = float(top_enemy_xy[idx_u, sl_m, 0]), float(top_enemy_xy[idx_u, sl_m, 1])
                    is_aw_m = float(feed["enemy_tokens"][idx_u, sl_m, 5]) > 0.5
                    is_wat_m = float(feed["enemy_tokens"][idx_u, sl_m, 6]) > 0.5
                    b_d_m = float(feed["enemy_tokens"][idx_u, sl_m, 10]) * 20.0
                    d_cc_em = math.hypot(ex_m - self.home_xy[0], ey_m - self.home_xy[1])
                    if (
                        n_u <= 6
                        and d_cc_em > 22.5
                        and (
                            ((not is_aw_m) and b_d_m > 9.5)
                            or ((not is_wat_m) and b_d_m > 6.5)
                            or (b_d_m > 10.5)
                        )
                    ):
                        lg_row[ACT_ENGAGE_ENEMY_0 + sl_m] = -1e9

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
                # Dedup cross-base yanks ONLY against enemies ALREADY actively claimed (`claimed_e_pts`) on THIS tick
                # (never against a passive inner-CC Soldier that stayed on its goalkeeper ring!).
                if (
                    (not self.v5_mode)
                    and self.v4_mode
                    and n_u <= 10
                    and (not is_breach_emergency)
                    and claimed_e_pts
                    and self._resolve_unit_goal(int(all_units[idx]["id"]))[0] == GOAL_PATROL_DEFEND
                ):
                    ux_c, uy_c = float(all_units[idx]["x"]), float(all_units[idx]["y"])
                    for sl_c in range(K_ENEMY):
                        if not bool(feed["enemy_mask"][idx, sl_c]):
                            continue
                        ex_s, ey_s = float(top_enemy_xy[idx, sl_c, 0]), float(top_enemy_xy[idx, sl_c, 1])
                        if math.hypot(ex_s - ux_c, ey_s - uy_c) > 19.5 and any(
                            (ex_s - cx_e) ** 2 + (ey_s - cy_e) ** 2 <= 49.0 for cx_e, cy_e in claimed_e_pts
                        ):
                            lg_i[ACT_ENGAGE_ENEMY_0 + sl_c] = -1e9
                # Single-collector pickup deduplication: at most 1 silent Ranger needs to step onto a crate!
                ut_eval_i = _UNIT_TYPE_TO_IDX.get(str(all_units[idx]["type"]), 0)
                has_ranger_eval = any(_UNIT_TYPE_TO_IDX.get(str(u_e["type"]), 0) == 0 for u_e in all_units)
                if not self.v5_mode:
                    for p_sl in range(1, K_BLDG):
                        if bool(b_mask[p_sl]) and (-0.75 < float(self._last_b_kind_code[p_sl]) < -0.25):
                            if claimed_b[p_sl] >= 0.99 or (n_u <= 8 and ut_eval_i >= 1 and has_ranger_eval):
                                lg_i[ACT_GUARD_BLDG_0 + p_sl] = -1e9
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
                        tb_d_c = float(feed["enemy_tokens"][idx, esl, 10]) * 20.0
                        ux_ec, uy_ec = float(all_units[idx]["x"]), float(all_units[idx]["y"])
                        sol_stayed_in = (
                            (not self.v5_mode)
                            and self.v4_mode
                            and ut_eval_i == 1
                            and n_u <= 6
                            and has_ranger_eval
                            and self.is_wave < 0.5
                            and (not is_breach_emergency)
                            and tb_d_c > 7.5
                            and math.hypot(ex_c - ux_ec, ey_c - uy_ec) > 5.0
                        )
                        if not sol_stayed_in:
                            claimed_e_pts.append((ex_c, ey_c))
                            # Credit nearby buildings covered by this interceptor
                            for ob in range(1, K_BLDG):
                                if bool(b_mask[ob]) and (float(b_pos[ob, 0]) - ex_c) ** 2 + (float(b_pos[ob, 1]) - ey_c) ** 2 <= 100.0:
                                    claimed_b[ob] += 0.50
                elif a_i == ACT_ATTACK_NEAREST and e_arr.shape[0] > 0:
                    ux_i, uy_i = float(all_units[idx]["x"]), float(all_units[idx]["y"])
                    d_ei_raw = np.hypot(e_arr[:, 0] - ux_i, e_arr[:, 1] - uy_i)
                    cand_m = e_active_cand if bool(e_active_cand.any()) else ((e_wat_arr > 0.5) & (~e_is_nest))
                    if bool(cand_m.any()):
                        ji = int(np.argmin(np.where(cand_m, d_ei_raw, 1e6)))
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
        self._update_defense_pressure_telemetry(
            all_units, acts, e_arr, e_zt_arr, e_wat_arr, e_active_cand, e_min_b_arr, dt_s
        )

        # --- Micro v5 Pure 1:1 Native Atomic Command Forwarder (ZERO strategy if/else rules!) ---
        # Maps every neural output directly 1:1 to TAB's 5 native atomic command families:
        #   1) `FocusEnemy(slot 0..15)` -> `ZX.Commands.Attack` with exact `targetEntityId` (native entity-lock!)
        #   2) `AttackMove(1)` -> ground `ZX.Commands.Attack(x, y)` (NO `targetEntityId`, 3x3 bucketed free-fire advance!)
        #   3) `MoveToDir(0..7)` / `MoveToGoal` / `MoveToBldg(0..7)` -> pure `move_units(x, y)` (native A* pathing!)
        #   4) `SetStrongest(10)` / `SetNearest(11)` -> native `SetTargetPriorityStrongest / Nearest` (0-cost swarm free-fire!)
        #   5) `StopHold(0)` -> `ZX.Commands.Stop` (emitted once to halt active move/attack/focus -> 0-cost 30Hz free-fire!)
        if self.v5_mode:
            focus_batches: Dict[int, Tuple[float, float, List[int]]] = {}
            atk_fb_batches: Dict[Tuple[int, int], Tuple[float, float, List[int]]] = {}
            mov_v5_batches: Dict[Tuple[int, int], Tuple[float, float, List[int]]] = {}
            prio_strong_v5_ids: List[int] = []
            prio_near_v5_ids: List[int] = []
            stop_v5_ids: List[int] = []
            top_eid = self._last_top_enemy_id
            b_kind_v5 = self._last_b_kind_code
            self.retreating_ids.clear()
            for i, u in enumerate(all_units):
                uid = int(u["id"])
                if t < self.macro_busy_until.get(uid, 0.0) and (not any_bldg_hit):
                    continue
                ux, uy = float(u["x"]), float(u["y"])
                ut_idx = _UNIT_TYPE_TO_IDX.get(str(u["type"]), 0)
                u_spd = float(_F_SPECS[ut_idx, 2])
                act = int(acts[i])

                if act == ACT_SET_STRONGEST:
                    self.neural_act_counts["SetStrongest"] += 1
                    self._unit_last_neural_act[uid] = "SetStrongest"
                    if self.unit_prio.get(uid, 0) != 1:
                        prio_strong_v5_ids.append(uid)
                        self.unit_prio[uid] = 1
                        self.unit_prio_last_t[uid] = t
                    continue

                if act == ACT_SET_NEAREST:
                    self.neural_act_counts["SetNearest"] += 1
                    self._unit_last_neural_act[uid] = "SetNearest"
                    if self.unit_prio.get(uid, 0) != 0:
                        prio_near_v5_ids.append(uid)
                        self.unit_prio[uid] = 0
                        self.unit_prio_last_t[uid] = t
                    continue

                if act == ACT_ATTACK_NEAREST:
                    self.neural_act_counts["AttackMove"] += 1
                    self._unit_last_neural_act[uid] = "AttackMove"
                    # Exact 1:1 parity with `micro_sandbox.py:1880` (`want_atk_enemy = (~in_range.any()) & has_awake_enemy`):
                    # Use `u_rng_v5 - 0.35` (strictly INSIDE real TAB weapon range so a 6.15c sleeper never causes a
                    # permanent out-of-range freeze!). When an enemy is strictly in range, issue `Attack(ux, uy)` ONCE
                    # on state transition so the unit stands ground & auto-fires at 30Hz WITHOUT walking outward onto
                    # the corpse's tile after the kill and WITHOUT windup-cancelling spam!
                    _ug_ta, gx_a, gy_a, _ug_ua = self._resolve_unit_goal(uid)
                    u_rng_v5 = float(_F_SPECS[ut_idx, 3])
                    d_all_e = np.hypot(e_arr[:, 0] - ux, e_arr[:, 1] - uy) if e_arr.shape[0] > 0 else np.zeros(0, dtype=np.float32)
                    in_rng_m = (
                        (e_wat_arr > 0.5) & (d_all_e <= (u_rng_v5 - 0.35)) & (~e_is_nest)
                        if e_arr.shape[0] > 0
                        else np.zeros(0, dtype=bool)
                    )
                    if bool(in_rng_m.any()):
                        prev_g_a = self.unit_last_goal.get(uid)
                        self._unit_focus_tgt.pop(uid, None)
                        if (
                            prev_g_a is not None
                            and prev_g_a[0] in ("atk", "hold")
                            and (t - self.unit_last_cmd_t.get(uid, -1e9)) < 3.0
                        ):
                            self.move_mode_counts["AttackMoveInRangeDedup"] += 1
                            continue
                        self.move_mode_counts["AttackMoveInRangeStand"] += 1
                        bk = (int(ux // 3), int(uy // 3))
                        if bk not in atk_fb_batches:
                            atk_fb_batches[bk] = (ux, uy, [uid])
                        else:
                            atk_fb_batches[bk][2].append(uid)
                    elif e_arr.shape[0] > 0 and bool(e_active_cand.any()):
                        d_ei = np.where(e_active_cand, d_all_e, 1e6)
                        ji = int(np.argmin(d_ei))
                        ex_a, ey_a = float(e_arr[ji, 0]), float(e_arr[ji, 1])
                        d_ea = math.hypot(ex_a - ux, ey_a - uy)
                        # Advance ONLY to standoff firing range (`u_rng_v5 - 0.8`) rather than the zombie's own tile!
                        step_e = min(max(1.5, d_ea - (u_rng_v5 - 0.8)), 6.0)
                        if d_ea > 1e-3 and step_e < d_ea:
                            tx = float(np.clip(ux + (ex_a - ux) / d_ea * step_e, 4.0, self.n_cells - 4.0))
                            ty = float(np.clip(uy + (ey_a - uy) / d_ea * step_e, 4.0, self.n_cells - 4.0))
                        else:
                            tx, ty = ex_a, ey_a
                        self._unit_focus_tgt.pop(uid, None)
                        self.move_mode_counts["AttackMovePure"] += 1
                        if self._can_issue_unit_cmd(uid, "atk", tx, ty, t, cooldown_s=0.65, goal_tol=2.0):
                            bk = (int(tx // 3), int(ty // 3))
                            if bk not in atk_fb_batches:
                                atk_fb_batches[bk] = (tx, ty, [uid])
                            else:
                                atk_fb_batches[bk][2].append(uid)
                    elif _ug_ta == GOAL_CLEAR_PUSH and math.hypot(gx_a - ux, gy_a - uy) > 2.5:
                        dg_a = math.hypot(gx_a - ux, gy_a - uy)
                        step_a = min(6.0, dg_a)
                        tx = float(np.clip(ux + (gx_a - ux) / dg_a * step_a, 4.0, self.n_cells - 4.0))
                        ty = float(np.clip(uy + (gy_a - uy) / dg_a * step_a, 4.0, self.n_cells - 4.0))
                        self._unit_focus_tgt.pop(uid, None)
                        self.move_mode_counts["AttackMovePush"] += 1
                        if self._can_issue_unit_cmd(uid, "atk", tx, ty, t, cooldown_s=0.65, goal_tol=2.0):
                            bk = (int(tx // 3), int(ty // 3))
                            if bk not in atk_fb_batches:
                                atk_fb_batches[bk] = (tx, ty, [uid])
                            else:
                                atk_fb_batches[bk][2].append(uid)
                    else:
                        prev_g = self.unit_last_goal.get(uid)
                        if prev_g is not None and prev_g[0] in ("move", "atk", "focus"):
                            self._unit_focus_tgt.pop(uid, None)
                            stop_v5_ids.append(uid)
                            self._record_unit_cmds([uid], "hold", ux, uy, t)
                    continue

                if ACT_ENGAGE_ENEMY_0 <= act < ACT_GUARD_BLDG_0:
                    self.neural_act_counts["FocusEnemy"] += 1
                    self._unit_last_neural_act[uid] = "FocusEnemy"
                    slot = act - ACT_ENGAGE_ENEMY_0
                    if not bool(feed["enemy_mask"][i, slot]):
                        continue
                    tx, ty = float(top_enemy_xy[i, slot, 0]), float(top_enemy_xy[i, slot, 1])
                    eid_tgt = int(top_eid[i, slot]) if (i < top_eid.shape[0] and slot < top_eid.shape[1]) else -1
                    if eid_tgt > 0:
                        prev_g = self.unit_last_goal.get(uid)
                        # Already locked onto this exact enemy entity -> no-op preserves bow/sniper windup 100%!
                        if (
                            self._unit_focus_tgt.get(uid) == eid_tgt
                            and prev_g is not None
                            and prev_g[0] == "focus"
                            and (t - self.unit_last_cmd_t.get(uid, -1e9)) < 4.0
                        ):
                            self.move_mode_counts["FocusDedupSkip"] += 1
                            continue
                        self._unit_focus_tgt[uid] = eid_tgt
                        self.move_mode_counts["FocusEntityLock"] += 1
                        if eid_tgt not in focus_batches:
                            focus_batches[eid_tgt] = (tx, ty, [uid])
                        else:
                            focus_batches[eid_tgt][2].append(uid)
                    else:
                        if self._can_issue_unit_cmd(uid, "atk", tx, ty, t, cooldown_s=0.65, goal_tol=2.0):
                            bk = (int(tx // 3), int(ty // 3))
                            if bk not in atk_fb_batches:
                                atk_fb_batches[bk] = (tx, ty, [uid])
                            else:
                                atk_fb_batches[bk][2].append(uid)
                    continue

                if ACT_MOVE_0 <= act < ACT_MOVE_0 + 8:
                    self.neural_act_counts["MoveToDir"] += 1
                    self._unit_last_neural_act[uid] = "MoveToDir"
                    self.move_mode_counts["MoveToPure"] += 1
                    dx_m, dy_m = float(_DIR8[act - ACT_MOVE_0, 0]), float(_DIR8[act - ACT_MOVE_0, 1])
                    step_d = float(np.clip(u_spd * 0.75, 2.2, 3.8))
                    tx = float(np.clip(ux + dx_m * step_d, 4.0, self.n_cells - 4.0))
                    ty = float(np.clip(uy + dy_m * step_d, 4.0, self.n_cells - 4.0))
                    self._unit_focus_tgt.pop(uid, None)
                    if self._can_issue_unit_cmd(uid, "move", tx, ty, t, cooldown_s=0.35, goal_tol=1.2):
                        bk = (int(tx // 3), int(ty // 3))
                        if bk not in mov_v5_batches:
                            mov_v5_batches[bk] = (tx, ty, [uid])
                        else:
                            mov_v5_batches[bk][2].append(uid)
                    continue

                if act == ACT_MOVE_GOAL:
                    self.neural_act_counts["MoveToGoal"] += 1
                    self._unit_last_neural_act[uid] = "MoveToGoal"
                    _ug_t, gx_v, gy_v, _ug_u = self._resolve_unit_goal(uid)
                    dg_v = math.hypot(gx_v - ux, gy_v - uy)
                    if dg_v > 2.5:
                        step_g = min(5.5, dg_v)
                        tx = float(np.clip(ux + (gx_v - ux) / dg_v * step_g, 4.0, self.n_cells - 4.0))
                        ty = float(np.clip(uy + (gy_v - uy) / dg_v * step_g, 4.0, self.n_cells - 4.0))
                        self._unit_focus_tgt.pop(uid, None)
                        if self._can_issue_unit_cmd(uid, "move", tx, ty, t, cooldown_s=0.60, goal_tol=1.8):
                            bk = (int(tx // 3), int(ty // 3))
                            if bk not in mov_v5_batches:
                                mov_v5_batches[bk] = (tx, ty, [uid])
                            else:
                                mov_v5_batches[bk][2].append(uid)
                    else:
                        prev_g = self.unit_last_goal.get(uid)
                        if prev_g is not None and prev_g[0] in ("move", "atk", "focus"):
                            self._unit_focus_tgt.pop(uid, None)
                            stop_v5_ids.append(uid)
                            self._record_unit_cmds([uid], "hold", ux, uy, t)
                    continue

                if ACT_GUARD_BLDG_0 <= act < ACT_GUARD_BLDG_0 + K_BLDG:
                    self.neural_act_counts["MoveToBldg"] += 1
                    self._unit_last_neural_act[uid] = "MoveToBldg"
                    slot = act - ACT_GUARD_BLDG_0
                    if not bool(b_mask[slot]):
                        continue
                    bx, by = float(b_pos[slot, 0]), float(b_pos[slot, 1])
                    kc = float(b_kind_v5[slot])
                    is_pk = -0.75 < kc < -0.25
                    is_kz = (kc < -0.75) or (0.25 < kc < 0.75)
                    if slot == 0:
                        vx, vy = ux - self.home_xy[0], uy - self.home_xy[1]
                        vn = max(1e-4, math.hypot(vx, vy))
                        gx_b = float(np.clip(self.home_xy[0] + vx / vn * 4.2, 4.0, self.n_cells - 4.0))
                        gy_b = float(np.clip(self.home_xy[1] + vy / vn * 4.2, 4.0, self.n_cells - 4.0))
                    elif is_pk:
                        gx_b = float(np.clip(bx, 4.0, self.n_cells - 4.0))
                        gy_b = float(np.clip(by, 4.0, self.n_cells - 4.0))
                    else:
                        vx, vy = bx - self.home_xy[0], by - self.home_xy[1]
                        vn = max(1e-4, math.hypot(vx, vy))
                        if is_kz:
                            off_b = -1.8
                        elif bool(self._last_slot_is_choke[slot]):
                            # Stand AT the natural chokepoint mouth, never +4.5c outside it into the zombie sea!
                            off_b = 0.0
                        else:
                            b_ua_s = float(feed["bldg_tokens"][i, slot, 4])
                            b_ed_s = float(feed["bldg_tokens"][i, slot, 6]) * 20.0
                            if b_ua_s >= 0.25:
                                off_b = 0.5
                            elif b_ed_s <= 10.5:
                                off_b = float(np.clip(b_ed_s - 6.0, 0.8, 4.5))
                            else:
                                # For already-outer buildings during small skeleton defense (`n_u <= 6`), keep the
                                # watch post tightly in front of the structure rather than pushing +4.5c past outer
                                # Teslas/Hunters into 23c wilderness where units get pinned fighting sleepers!
                                off_b = float(np.clip(18.5 - vn, 1.5, 4.5)) if n_u <= 6 else 4.5
                            # Pure fog-honest & obstacle geometry check: never step `MoveToBldg` into black fog
                            # or across a cliff/forest obstacle where the unit would detour 25+ cells around terrain!
                            if off_b > 0.8:
                                exp32_m = getattr(self, "_last_explored32", None)
                                exp_arr_m = np.asarray(exp32_m, dtype=np.float32).reshape(32, 32) if (exp32_m is not None and len(exp32_m) == 1024) else None
                                exp_thr_m = (25.0 if float(np.max(exp_arr_m)) > 1.5 else 0.25) if exp_arr_m is not None else 0.25
                                blk_m = self.blocked_mask
                                bh_b, bw_b = blk_m.shape if blk_m is not None else (0, 0)
                                chosen_off = 0.5
                                for frac_o in (1.0, 0.65, 0.35, 0.0):
                                    cand_off = max(0.5, off_b * frac_o)
                                    cx_o = float(np.clip(bx + vx / vn * cand_off, 4.0, self.n_cells - 4.0))
                                    cy_o = float(np.clip(by + vy / vn * cand_off, 4.0, self.n_cells - 4.0))
                                    if exp_arr_m is not None:
                                        gxo = int(np.clip((cx_o * 32.0) / max(1.0, float(self.n_cells)), 0, 31))
                                        gyo = int(np.clip((cy_o * 32.0) / max(1.0, float(self.n_cells)), 0, 31))
                                        if float(exp_arr_m[gyo, gxo]) < exp_thr_m:
                                            continue
                                    if blk_m is not None:
                                        ixo = int(np.clip(round(cx_o), 0, bw_b - 1))
                                        iyo = int(np.clip(round(cy_o), 0, bh_b - 1))
                                        if bool(blk_m[iyo, ixo]) or (cand_off > 1.2 and not self._has_clear_shot(bx, by, cx_o, cy_o)):
                                            continue
                                    chosen_off = cand_off
                                    break
                                off_b = chosen_off
                        gx_b = float(np.clip(bx + vx / vn * off_b, 4.0, self.n_cells - 4.0))
                        gy_b = float(np.clip(by + vy / vn * off_b, 4.0, self.n_cells - 4.0))
                    db_v = math.hypot(gx_b - ux, gy_b - uy)
                    arr_r = 0.8 if is_pk else 2.0
                    if db_v > arr_r:
                        step_b = min(5.5, db_v) if (not is_pk) else db_v
                        tx = float(np.clip(ux + (gx_b - ux) / db_v * step_b, 4.0, self.n_cells - 4.0))
                        ty = float(np.clip(uy + (gy_b - uy) / db_v * step_b, 4.0, self.n_cells - 4.0))
                        self._unit_focus_tgt.pop(uid, None)
                        if self._can_issue_unit_cmd(uid, "move", tx, ty, t, cooldown_s=0.60, goal_tol=1.5):
                            bk = (int(tx // 3), int(ty // 3))
                            if bk not in mov_v5_batches:
                                mov_v5_batches[bk] = (tx, ty, [uid])
                            else:
                                mov_v5_batches[bk][2].append(uid)
                    else:
                        prev_g = self.unit_last_goal.get(uid)
                        if prev_g is not None and prev_g[0] in ("move", "atk", "focus"):
                            self._unit_focus_tgt.pop(uid, None)
                            stop_v5_ids.append(uid)
                            self._record_unit_cmds([uid], "hold", ux, uy, t)
                    continue

                # ACT_HOLD_FIRE (0): exact TAB `Stop` (emitted once to halt active move/atk/focus -> zero windup cancel!)
                self.neural_act_counts["StopHold"] += 1
                self._unit_last_neural_act[uid] = "StopHold"
                prev_g = self.unit_last_goal.get(uid)
                if prev_g is not None and prev_g[0] in ("move", "atk", "focus"):
                    self._unit_focus_tgt.pop(uid, None)
                    stop_v5_ids.append(uid)
                    self._record_unit_cmds([uid], "hold", ux, uy, t)

            if prio_strong_v5_ids:
                self.dispatch("issue_command", {"type": 1, "commandName": "ZX.Commands.SetTargetPriorityStrongest", "ids": prio_strong_v5_ids})
                self.stats["cmds_dispatched"] += 1
            if prio_near_v5_ids:
                self.dispatch("issue_command", {"type": 1, "commandName": "ZX.Commands.SetTargetPriorityNearest", "ids": prio_near_v5_ids})
                self.stats["cmds_dispatched"] += 1
            if stop_v5_ids:
                self.dispatch("issue_command", {"type": 1, "commandName": "ZX.Commands.Stop", "ids": stop_v5_ids})
                self.stats["cmds_dispatched"] += 1
            for tx, ty, uids in mov_v5_batches.values():
                self.dispatch("move_units", {"ids": uids, "x": round(tx, 1), "y": round(ty, 1)})
                self._record_unit_cmds(uids, "move", tx, ty, t)
                self.stats["cmds_dispatched"] += 1
            for eid_tgt, (tx, ty, uids) in focus_batches.items():
                self.dispatch(
                    "issue_command",
                    {
                        "type": 1,
                        "commandName": "ZX.Commands.Attack",
                        "ids": uids,
                        "targetEntityId": str(int(eid_tgt)),
                        "x": round(tx, 1),
                        "y": round(ty, 1),
                    },
                )
                self._record_unit_cmds(uids, "focus", tx, ty, t)
                self.stats["parallel_intercept_cmds"] += 1
                self.stats["cmds_dispatched"] += 1
            for tx, ty, uids in atk_fb_batches.values():
                self.dispatch(
                    "issue_command",
                    {"type": 2, "commandName": "ZX.Commands.Attack", "ids": uids, "x": round(tx, 1), "y": round(ty, 1)},
                )
                self._record_unit_cmds(uids, "atk", tx, ty, t)
                self.stats["parallel_intercept_cmds"] += 1
                self.stats["cmds_dispatched"] += 1

            active_groups = len(focus_batches) + len(mov_v5_batches) + len(atk_fb_batches)
            if active_groups >= 2:
                self.stats["multi_front_simultaneous_ticks"] += 1
            if active_groups > self.peak_active_groups:
                self.peak_active_groups = active_groups
            return {
                "groups": active_groups,
                "clusters": len(focus_batches) + len(atk_fb_batches),
                "retreating": 0,
                "guards": len(all_units),
            }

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
        solid_b_pts: List[Tuple[float, float]] = [
            (float(b_s["x"]), float(b_s["y"]))
            for b_list_s in (parsed.get("buildings") or {}).values()
            for b_s in b_list_s
        ]
        solid_b_arr = np.asarray(solid_b_pts, dtype=np.float32) if solid_b_pts else np.zeros((0, 2), dtype=np.float32)
        no_vuln_wall = {"WallWood", "WallStone", "GateWood", "GateStone", "TrapStakes", "TrapBlades"}
        vuln_b_pts: List[Tuple[float, float]] = [(float(self.home_xy[0]), float(self.home_xy[1]))]
        bitten_b_pts: List[Tuple[float, float]] = []
        wip_b_pts: List[Tuple[float, float]] = []
        cc_obj_s = parsed.get("cc")
        if cc_obj_s is not None and float(self.bldg_under_atk_map.get(int(cc_obj_s["id"]), 0.0)) > 0.25:
            bitten_b_pts.append((float(cc_obj_s["x"]), float(cc_obj_s["y"])))
        for bt_s, b_list_s in (parsed.get("buildings") or {}).items():
            if bt_s in no_vuln_wall:
                continue
            for b_s in b_list_s:
                bx_v, by_v = float(b_s["x"]), float(b_s["y"])
                vuln_b_pts.append((bx_v, by_v))
                if not b_s.get("enabled", True):
                    wip_b_pts.append((bx_v, by_v))
                if float(self.bldg_under_atk_map.get(int(b_s["id"]), 0.0)) > 0.25:
                    bitten_b_pts.append((bx_v, by_v))
        vuln_b_arr = np.asarray(vuln_b_pts, dtype=np.float32)
        bitten_b_arr = np.asarray(bitten_b_pts, dtype=np.float32) if bitten_b_pts else np.zeros((0, 2), dtype=np.float32)
        wip_b_arr = np.asarray(wip_b_pts, dtype=np.float32) if wip_b_pts else np.zeros((0, 2), dtype=np.float32)
        e_near_wip_mask = np.zeros(e_arr.shape[0], dtype=bool)
        if e_arr.shape[0] > 0 and wip_b_arr.shape[0] > 0:
            ew_min = np.min(np.hypot(e_arr[:, None, 0] - wip_b_arr[None, :, 0], e_arr[:, None, 1] - wip_b_arr[None, :, 1]), axis=1)
            e_near_wip_mask = (~e_is_nest) & (ew_min <= 4.8)
        u_xy_all = np.array([[float(u_a["x"]), float(u_a["y"])] for u_a in all_units], dtype=np.float32)
        rays3_all = getattr(self, "_last_rays_3tier", None)
        # Early Soldier inner-goalkeeper release gate (`live_run90i` / `live_run91c` fix):
        # While `n_u <= 6` and `2+` silent Rangers screen the outer perimeter during peacetime, NEVER march the
        # `60`-noise/s `SoldierRegular` out to `d_cc = 15..18c` for 1 outer HunterCottage Walker (which wakes every
        # `Dressed Runner` pack within 24 cells!). Only release Soldier past `r <= 6.8` when an intruder penetrates
        # inside `d_cc <= 10.5` OR `>= 4` active mobile enemies simultaneously press within `<= 3.8c` of inner buildings;
        # outer building intruders with no Ranger within `7.2c` peel the nearest silent Ranger instead!
        sol_needed_outer = True
        intr_assigned_uid: Dict[int, Tuple[float, float]] = {}
        e_urg_biter_mask = (
            (e_active_cand & (~e_is_nest) & ((e_min_b_arr <= 4.8) | e_near_wip_mask))
            if (self.v4_mode and e_arr.shape[0] > 0)
            else np.zeros(e_arr.shape[0], dtype=bool)
        )
        if self.v4_mode and rangers_alive_cnt >= 2 and self.is_wave < 0.5:
            if n_u <= 6:
                sol_needed_outer = False
            if e_arr.shape[0] > 0 and bool(e_active_cand.any()):
                act_m_sol = e_active_cand & (~e_is_nest)
                if bool(act_m_sol.any()):
                    act_pts_s = e_arr[act_m_sol]
                    act_min_b_s = e_min_b_arr[act_m_sol]
                    act_dcc_s = np.hypot(act_pts_s[:, 0] - self.home_xy[0], act_pts_s[:, 1] - self.home_xy[1])
                    if n_u <= 6:
                        inner_bitten = (
                            bitten_b_arr.shape[0] > 0
                            and bool((np.hypot(bitten_b_arr[:, 0] - self.home_xy[0], bitten_b_arr[:, 1] - self.home_xy[1]) <= 14.8).any())
                        )
                        if inner_bitten or bool((act_dcc_s <= 11.8).any()):
                            sol_needed_outer = True
                        elif int(((act_min_b_s <= 3.8) & (act_dcc_s <= 15.0)).sum()) >= 3:
                            sol_needed_outer = True
                        elif bool(((act_dcc_s <= 14.2) & (act_min_b_s <= 3.5)).any()):
                            r_chk_sol = [
                                (float(ru["x"]), float(ru["y"]))
                                for ru in (parsed["units"].get("Ranger") or [])
                                if float(ru.get("hp", 60.0)) >= 25.0
                            ]
                            mid_biters = act_pts_s[(act_dcc_s <= 14.2) & (act_min_b_s <= 3.5)]
                            if (not r_chk_sol) or any(
                                min(math.hypot(float(mb[0]) - rx_c, float(mb[1]) - ry_c) for rx_c, ry_c in r_chk_sol) > 8.0
                                for mb in mid_biters
                            ):
                                sol_needed_outer = True
                    # Match every unscreened outer building intruder (`act_min_b <= 5.2` with NO Ranger within `5.8c`)
                    # to the GEOMETRICALLY CLOSEST eligible healthy Ranger (`<= 28.0c`, not already fighting a closer
                    # building-biter `<= 5.5c`) — never letting `all_units[0]` entity-ID order steal an opposite-side
                    # intruder 33c away while a same-flank Ranger 9c away plinks a forest sleeper (`live_run91j` fix)!
                    if n_u <= 10 and bool((act_min_b_s <= 5.2).any()):
                        r_cands_s = [
                            ru for ru in (parsed["units"].get("Ranger") or [])
                            if float(ru.get("hp", 60.0)) >= 27.0
                        ]
                        if r_cands_s:
                            r_xy_s = np.array([[float(ru["x"]), float(ru["y"])] for ru in r_cands_s], dtype=np.float32)
                            close_b_pts = act_pts_s[act_min_b_s <= 5.2]
                            er_d = np.hypot(close_b_pts[:, None, 0] - r_xy_s[None, :, 0], close_b_pts[:, None, 1] - r_xy_s[None, :, 1])
                            min_er_each = np.min(er_d, axis=1)
                            urg_pts_all = e_arr[e_urg_biter_mask] if bool(e_urg_biter_mask.any()) else close_b_pts
                            used_r_idx: Set[int] = set()
                            # Pre-mark Rangers already actively within `5.5c` of any urgent building-biter so we don't pull them off!
                            for ri_chk in range(len(r_cands_s)):
                                if float(np.min(np.hypot(urg_pts_all[:, 0] - r_xy_s[ri_chk, 0], urg_pts_all[:, 1] - r_xy_s[ri_chk, 1]))) <= 5.5:
                                    used_r_idx.add(ri_chk)
                            unscr_k = [int(k_u) for k_u in np.flatnonzero(min_er_each > 5.8)]
                            unscr_k.sort(key=lambda k_u: float(np.min(er_d[k_u])))
                            for k_ub in unscr_k:
                                elig_ri = [
                                    ri for ri in range(len(r_cands_s))
                                    if ri not in used_r_idx and float(er_d[k_ub, ri]) <= 28.0
                                ]
                                if elig_ri:
                                    best_ri = min(elig_ri, key=lambda ri: float(er_d[k_ub, ri]))
                                    used_r_idx.add(best_ri)
                                    intr_assigned_uid[int(r_cands_s[best_ri]["id"])] = (
                                        float(close_b_pts[k_ub, 0]),
                                        float(close_b_pts[k_ub, 1]),
                                    )
        unguarded_wip_pts: List[Tuple[float, float]] = []
        if self.v4_mode and patrol_mode_ok and n_u >= 3:
            for bt_wip, bl_wip in (parsed.get("buildings") or {}).items():
                if bt_wip in no_vuln_wall:
                    continue
                for bw_u in bl_wip:
                    if bw_u.get("enabled", True):
                        continue
                    wx_u, wy_u = float(bw_u["x"]), float(bw_u["y"])
                    if float(np.min(np.hypot(u_xy_all[:, 0] - wx_u, u_xy_all[:, 1] - wy_u))) > 10.5:
                        unguarded_wip_pts.append((wx_u, wy_u))
        claimed_wip_idx: Set[int] = set()

        def _nudge_off_bldg(px: float, py: float, ref_x: float, ref_y: float) -> Tuple[float, float]:
            if solid_b_arr.shape[0] == 0:
                return px, py
            d_sb = np.hypot(solid_b_arr[:, 0] - px, solid_b_arr[:, 1] - py)
            j_sb = int(np.argmin(d_sb))
            if float(d_sb[j_sb]) < 1.30:
                bx_s, by_s = float(solid_b_arr[j_sb, 0]), float(solid_b_arr[j_sb, 1])
                vx_s, vy_s = px - bx_s, py - by_s
                vn_s = math.hypot(vx_s, vy_s)
                if vn_s < 0.10:
                    vx_s, vy_s = ref_x - bx_s, ref_y - by_s
                    vn_s = max(0.10, math.hypot(vx_s, vy_s))
                px = float(np.clip(bx_s + vx_s / vn_s * 1.55, 4.0, self.n_cells - 4.0))
                py = float(np.clip(by_s + vy_s / vn_s * 1.55, 4.0, self.n_cells - 4.0))
            return px, py

        def _clamp_patrol_leash(px: float, py: float, ug_t_chk: int) -> Tuple[float, float]:
            """Prevents skeleton `GOAL_PATROL_DEFEND` sentries (`n_u <= 8`, peacetime) from breadcrumb-chasing
            woken zombies 28+ cells into the wilderness (`live_run91m` `[142.4, 163.5]` fix)."""
            if not (self.v4_mode and n_u <= 8 and self.is_wave < 0.5 and ug_t_chk == GOAL_PATROL_DEFEND):
                return px, py
            dcc_p = math.hypot(px - self.home_xy[0], py - self.home_xy[1])
            max_cc_leash = 18.5 if n_u <= 6 else 21.0
            max_b_leash = 6.5 if n_u <= 6 else 8.2
            if dcc_p <= max_cc_leash:
                return px, py
            if vuln_b_arr.shape[0] > 0:
                db_vec = np.hypot(vuln_b_arr[:, 0] - px, vuln_b_arr[:, 1] - py)
                jb_l = int(np.argmin(db_vec))
                min_db = float(db_vec[jb_l])
                if min_db <= max_b_leash:
                    return px, py
                bx_l, by_l = float(vuln_b_arr[jb_l, 0]), float(vuln_b_arr[jb_l, 1])
                vx_l, vy_l = px - bx_l, py - by_l
                vn_l = max(1e-4, math.hypot(vx_l, vy_l))
                px = float(np.clip(bx_l + vx_l / vn_l * 5.2, 4.0, self.n_cells - 4.0))
                py = float(np.clip(by_l + vy_l / vn_l * 5.2, 4.0, self.n_cells - 4.0))
                return px, py
            return (
                float(np.clip(self.home_xy[0] + (px - self.home_xy[0]) / dcc_p * max_cc_leash, 4.0, self.n_cells - 4.0)),
                float(np.clip(self.home_xy[1] + (py - self.home_xy[1]) / dcc_p * max_cc_leash, 4.0, self.n_cells - 4.0)),
            )

        # On >=5-opening maps with only 4 Rangers (`len(unfortified_secs) > rangers_alive_cnt`, e.g. `BR 20261216`),
        # compute the uncovered open sector's inner goalkeeper anchor (`r = 6.3c`) so the calm `SoldierRegular`
        # backs up the 5th Ranger-less Tent flank instead of facing an already-Ranger-guarded sector!
        uncovered_sol_post: Optional[Tuple[float, float]] = None
        if self.v4_mode and n_u <= 6 and rangers_alive_cnt >= 2 and self.is_wave < 0.5 and (not sol_needed_outer):
            unfort_s = [s for s in self.sectors if not s.has_tower]
            if len(unfort_s) > rangers_alive_cnt:
                r_pts_cov = [(float(ru["x"]), float(ru["y"])) for ru in (parsed["units"].get("Ranger") or [])]
                if r_pts_cov:
                    best_uncov_s = max(
                        unfort_s,
                        key=lambda s: (
                            min(
                                math.hypot(0.5 * (s.patrol_p1[0] + s.patrol_p2[0]) - rx_p, 0.5 * (s.patrol_p1[1] + s.patrol_p2[1]) - ry_p)
                                for rx_p, ry_p in r_pts_cov
                            )
                            + 0.45 * float(s.house_cnt)
                        ),
                    )
                    uncov_x = float(np.clip(self.home_xy[0] + math.cos(best_uncov_s.angle) * 6.3, 4.0, self.n_cells - 4.0))
                    uncov_y = float(np.clip(self.home_xy[1] + math.sin(best_uncov_s.angle) * 6.3, 4.0, self.n_cells - 4.0))
                    uncovered_sol_post = _nudge_off_bldg(uncov_x, uncov_y, self.home_xy[0], self.home_xy[1])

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

            # Urgent silent-Ranger peel for unscreened outer building intruders (`live_run91c/j` fix: pre-matched to
            # the geometrically closest Ranger `<= 18.5c`, overriding outer forest-sleeper distractions when needed!):
            if uid in intr_assigned_uid and hp_r >= 0.45 and min_mob_e_dist_u >= 2.8:
                ix_b, iy_b = intr_assigned_uid[uid]
                d_ib = max(1.0, math.hypot(ix_b - ux, iy_b - uy))
                st_ib = min(6.0, d_ib)
                sx_ib = float(np.clip(ux + (ix_b - ux) / d_ib * st_ib, 4.0, self.n_cells - 4.0))
                sy_ib = float(np.clip(uy + (iy_b - uy) / d_ib * st_ib, 4.0, self.n_cells - 4.0))
                sx_ib, sy_ib = _nudge_off_bldg(sx_ib, sy_ib, ux, uy)
                if self._can_issue_unit_cmd(uid, "atk", sx_ib, sy_ib, t, cooldown_s=0.9, goal_tol=2.2):
                    bk_ib = (int(sx_ib // 3), int(sy_ib // 3))
                    if bk_ib not in atk_batches:
                        atk_batches[bk_ib] = (sx_ib, sy_ib, [uid])
                    else:
                        atk_batches[bk_ib][2].append(uid)
                continue

            # Redundant-clump escort rotation (`live_run90b` 1-hit under-construction foundation protection):
            # When 2+ Rangers are redundantly stacked (`<= 6.5c` apart) on one flank during peacetime while an active
            # under-construction civil foundation (`enabled=False`) or un-towered civil sector has ZERO friendly units
            # within `10.5c`, peel 1 redundant Ranger to screen that exposed flank (never peeling a lone sector sentry!).
            if (
                self.v4_mode
                and patrol_mode_ok
                and (not is_breach_emergency)
                and ut_idx == 0
                and hp_r >= 0.65
                and n_u >= 3
                and min_mob_e_dist_u > 3.8
            ):
                ug_esc, _gx_e, _gy_e, _gu_e = self._resolve_unit_goal(uid)
                if ug_esc == GOAL_PATROL_DEFEND:
                    ally_d_esc = np.hypot(u_xy_all[:, 0] - ux, u_xy_all[:, 1] - uy)
                    ally_d_esc[i] = 999.0
                    if float(np.min(ally_d_esc)) <= 6.5:
                        esc_target: Optional[Tuple[float, float]] = None
                        avail_wips = [
                            (wi, wx_w, wy_w)
                            for wi, (wx_w, wy_w) in enumerate(unguarded_wip_pts)
                            if wi not in claimed_wip_idx
                        ]
                        if avail_wips:
                            wi_b, wx_b, wy_b = min(avail_wips, key=lambda it: (it[1] - ux) ** 2 + (it[2] - uy) ** 2)
                            claimed_wip_idx.add(wi_b)
                            esc_target = (wx_b, wy_b)
                        else:
                            blind_secs_e = [
                                bi_e for bi_e in range(1, K_BLDG)
                                if bool(b_mask[bi_e])
                                and (-0.25 <= float(b_kind_code[bi_e]) <= 0.25)
                                and float(quiet_b_assign[bi_e]) < 0.5
                                and (t - float(self._sector_last_watched_t[bi_e])) >= 4.5
                            ]
                            if blind_secs_e:
                                best_bi_e = max(
                                    blind_secs_e,
                                    key=lambda bi_e: (
                                        min(30.0, t - float(self._sector_last_watched_t[bi_e]))
                                        - 0.20 * math.hypot(float(b_pos[bi_e, 0]) - ux, float(b_pos[bi_e, 1]) - uy)
                                    ),
                                )
                                quiet_b_assign[best_bi_e] += 1.0
                                esc_target = (float(b_pos[best_bi_e, 0]), float(b_pos[best_bi_e, 1]))
                        if esc_target is not None:
                            # Mark THIS unit's coordinates far away in `u_xy_all` so its remaining partner at `<=6.5c`
                            # now sees `min(ally_d) > 6.5` and stays behind guarding the original flank!
                            u_xy_all[i] = (-999.0, -999.0)
                            ex_t, ey_t = esc_target
                            d_esc = max(1.0, math.hypot(ex_t - ux, ey_t - uy))
                            st_esc = min(5.5, d_esc)
                            sx_e = float(np.clip(ux + (ex_t - ux) / d_esc * st_esc, 4.0, self.n_cells - 4.0))
                            sy_e = float(np.clip(uy + (ey_t - uy) / d_esc * st_esc, 4.0, self.n_cells - 4.0))
                            sx_e, sy_e = _nudge_off_bldg(sx_e, sy_e, ux, uy)
                            if self._can_issue_unit_cmd(uid, "atk", sx_e, sy_e, t, cooldown_s=1.4, goal_tol=2.5):
                                bk_e = (int(sx_e // 3), int(sy_e // 3))
                                if bk_e not in atk_batches:
                                    atk_batches[bk_e] = (sx_e, sy_e, [uid])
                                else:
                                    atk_batches[bk_e][2].append(uid)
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
                # Micro v4+: When a silent Ranger is sitting completely out-of-combat (`HoldFire`, no threat,
                # `min_mob_e_dist_u > u_range + 2.0`) either clumped next to another friendly defender (`<= 9.5c`)
                # or stranded far outside all sector anchors (`> 14.5c`, e.g. after `Scout_Frontier` expired) while
                # an alive civil/choke sector has been completely unwatched for `>= 4.5s`, rebalance to that blind sector!
                if (
                    self.v4_mode
                    and patrol_mode_ok
                    and ut_idx == 0
                    and (not bool(unit_has_threat[i]))
                    and min_mob_e_dist_u > (u_range + 2.0)
                    and hp_r >= 0.70
                ):
                    ug_hf, _gx_hf, _gy_hf, _gu_hf = self._resolve_unit_goal(uid)
                    if ug_hf == GOAL_PATROL_DEFEND:
                        ally_d_hf = np.hypot(u_xy_all[:, 0] - ux, u_xy_all[:, 1] - uy)
                        ally_d_hf[i] = 999.0
                        is_clumped_hf = bool(np.min(ally_d_hf) <= 9.5) if n_u > 1 else False
                        civ_sec_idxs = [
                            bi_h for bi_h in range(1, K_BLDG)
                            if bool(b_mask[bi_h]) and float(b_kind_code[bi_h]) >= -0.25
                        ]
                        min_sec_d_hf = (
                            min(math.hypot(float(b_pos[bi_h, 0]) - ux, float(b_pos[bi_h, 1]) - uy) for bi_h in civ_sec_idxs)
                            if civ_sec_idxs else 0.0
                        )
                        if is_clumped_hf or min_sec_d_hf > 14.5:
                            blind_cands = [
                                bi_h for bi_h in civ_sec_idxs
                                if float(quiet_b_assign[bi_h]) < 0.5
                                and (t - float(self._sector_last_watched_t[bi_h])) >= 4.5
                            ]
                            if blind_cands:
                                best_bi_h = max(
                                    blind_cands,
                                    key=lambda bi_h: (
                                        min(30.0, t - float(self._sector_last_watched_t[bi_h]))
                                        - 0.20 * math.hypot(float(b_pos[bi_h, 0]) - ux, float(b_pos[bi_h, 1]) - uy)
                                    ),
                                )
                                quiet_b_assign[best_bi_h] += 1.0
                                bx_h, by_h = float(b_pos[best_bi_h, 0]), float(b_pos[best_bi_h, 1])
                                dist_h = max(1.0, math.hypot(bx_h - ux, by_h - uy))
                                step_h = min(5.5, dist_h)
                                sx_h = float(np.clip(ux + (bx_h - ux) / dist_h * step_h, 4.0, self.n_cells - 4.0))
                                sy_h = float(np.clip(uy + (by_h - uy) / dist_h * step_h, 4.0, self.n_cells - 4.0))
                                tx_h, ty_h = _nudge_off_bldg(sx_h, sy_h, ux, uy)
                                if self._can_issue_unit_cmd(uid, "atk", tx_h, ty_h, t, cooldown_s=1.8, goal_tol=2.6):
                                    bk_h = (int(tx_h // 3), int(ty_h // 3))
                                    if bk_h not in atk_batches:
                                        atk_batches[bk_h] = (tx_h, ty_h, [uid])
                                    else:
                                        atk_batches[bk_h][2].append(uid)
                                continue
                prev = self.unit_last_goal.get(uid)
                last_cmd_t = self.unit_last_cmd_t.get(uid, -1e9)
                # Stop once if unit was previously moving away OR still trekking toward a distant `atk` waypoint while
                # an enemy is now in range; if line-of-fire to that close enemy is blocked by trees/rocks, step around!
                if bool(e_mob_mask_u.any()) and min_mob_e_dist_u <= u_range:
                    mp_hf = e_arr[e_mob_mask_u]
                    jm_hf = int(np.argmin(np.hypot(mp_hf[:, 0] - ux, mp_hf[:, 1] - uy)))
                    ex_hf, ey_hf = float(mp_hf[jm_hf, 0]), float(mp_hf[jm_hf, 1])
                    if not self._has_clear_shot(ux, uy, ex_hf, ey_hf):
                        if self._can_issue_unit_cmd(uid, "atk", ex_hf, ey_hf, t, cooldown_s=1.0, goal_tol=2.0):
                            bk_hf = (int(ex_hf // 3), int(ey_hf // 3))
                            if bk_hf not in atk_batches:
                                atk_batches[bk_hf] = (ex_hf, ey_hf, [uid])
                            else:
                                atk_batches[bk_hf][2].append(uid)
                        continue
                if prev is not None and (t - last_cmd_t) >= 0.75:
                    if prev[0] == "move" or (
                        prev[0] == "atk"
                        and min_mob_e_dist_u <= u_range
                        and math.hypot(float(prev[1]) - ux, float(prev[2]) - uy) > 4.5
                    ):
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
                # Unified calm early Soldier goalkeeper clamp on `ACT_MOVE_0..7` (`live_run90d` fix: 1:1 with
                # `AttackNearest`, `PtrBldg` & `PtrEnemy`): while 2+ silent Rangers screen the outer perimeter
                # (`n_u <= 6`, peacetime, no building intruder within `<= 7.5c`), never let `MoveAtkPos` walk the
                # 60-noise/s submachine gun 20c out into Runner forests!
                if (
                    self.v4_mode
                    and ut_idx == 1
                    and n_u <= 6
                    and rangers_alive_cnt >= 2
                    and self.is_wave < 0.5
                    and (not sol_needed_outer)
                    and hp_r >= 0.55
                ):
                    if uncovered_sol_post is not None:
                        cand_sx, cand_sy = uncovered_sol_post
                    else:
                        step_sg = float(np.clip(float(_F_SPECS[ut_idx, 2]) * 0.72, 2.2, 3.6))
                        cand_sx = ux + dx_m * step_sg
                        cand_sy = uy + dy_m * step_sg
                        vx_sg = cand_sx - self.home_xy[0]
                        vy_sg = cand_sy - self.home_xy[1]
                        d_sg = math.hypot(vx_sg, vy_sg)
                        if d_sg > 6.8:
                            cand_sx = self.home_xy[0] + vx_sg / d_sg * 6.8
                            cand_sy = self.home_xy[1] + vy_sg / d_sg * 6.8
                        cand_sx = float(np.clip(cand_sx, 4.0, self.n_cells - 4.0))
                        cand_sy = float(np.clip(cand_sy, 4.0, self.n_cells - 4.0))
                        cand_sx, cand_sy = _nudge_off_bldg(cand_sx, cand_sy, ux, uy)
                    if math.hypot(cand_sx - ux, cand_sy - uy) > 1.8 and self._can_issue_unit_cmd(uid, "move", cand_sx, cand_sy, t, cooldown_s=1.6, goal_tol=2.2):
                        bk_m0 = (int(cand_sx // 3), int(cand_sy // 3))
                        if bk_m0 not in mov_batches:
                            mov_batches[bk_m0] = (cand_sx, cand_sy, [uid])
                        else:
                            mov_batches[bk_m0][2].append(uid)
                        continue
                # Distinguish true silent kiting/pullback (wounded, close-range zombie kite, hazard evasion,
                # or silent retreat) from healthy tactical repositioning (which must Attack-Move so units
                # shoot zombies along the way instead of walking past them with weapons holstered!).
                away_close_mob = False
                danger_kite_r = 3.6 if ut_idx == 1 else 4.6
                if bool(e_mob_mask_u.any()) and min_mob_e_dist_u <= danger_kite_r:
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
                # True TAB Shoot-and-Step Kiting (`live_run90a/c` Attack-Move root-in-range fix!):
                # - In TAB, `ZX.Commands.Attack` (`MoveAtkPos`) roots a unit's feet stationary whenever ANY enemy is
                #   inside `u_range` (`6.0c`). Therefore critically wounded units (`hp_r < 0.35`) MUST use `move_units`
                #   (`MoveKitePure`) until `min_mob_e_dist_u > u_range + 0.8` (`> 6.8c`) so their feet actually retreat!
                # - Moderately wounded units (`0.35 <= hp_r < 0.70`) holster only inside melee/chase danger (`<= danger_kite_r`)
                #   and unholster at safe standoff (`> 4.6c`) so they keep shooting tent-biters!
                # In TAB, `ZX.Commands.Attack` (`MoveAtkPos`) does ZERO movement & ZERO A* pathfinding whenever ANY
                # enemy is within `u_range` (`6.0c`). Therefore ranged units (`ut_idx != 3`) choosing `ACT_MOVE_0..7`
                # inside close melee danger (`min_mob_e_dist_u <= 3.0`) MUST use `move_units` (`is_true_kite=True`),
                # and `stuck_in_melee` only cancels holstered move if cornered at inner CC (`d_cc < 6.0`) — on the
                # perimeter (`d_cc >= 6.0`), cluttered forest rays fall back to A*-pathing inward toward `home_xy`!
                d_cc_pre_k = math.hypot(ux - self.home_xy[0], uy - self.home_xy[1])
                crit_kite_r = u_range + 0.8
                is_true_kite = (
                    ((hp_r < 0.35) and (min_mob_e_dist_u <= crit_kite_r))
                    or ((0.35 <= hp_r < 0.82) and (min_mob_e_dist_u <= danger_kite_r))
                    or away_close_mob
                    or away_haz
                    or (ug_type_i == GOAL_RETREAT_SILENCE)
                )
                u_spd_m = float(_F_SPECS[ut_idx, 2])
                # Bitten-building anti-holster & in-range hold (`live_run90a/c` fix!):
                # Unless critically wounded (`hp_r < 0.35`, who must retreat via `move_units` so `Attack` doesn't root them),
                # NEVER holster next to a bitten building or building-biter, AND never kite outward (`5.8c -> 7.6c` out of
                # bow range) away from a zombie that is stationary chewing a Tent rather than chasing the Ranger!
                protecting_bitten_bldg = False
                biter_xy: Optional[Tuple[float, float, float]] = None
                if (hp_r >= 0.35 or min_mob_e_dist_u >= 3.8) and (ug_type_i != GOAL_RETREAT_SILENCE) and (not away_haz):
                    if bool(e_mob_mask_u.any()) and vuln_b_arr.shape[0] > 0:
                        mp_b = e_arr[e_mob_mask_u]
                        du_mp = np.hypot(mp_b[:, 0] - ux, mp_b[:, 1] - uy)
                        near_u_m = du_mp <= (u_range + 2.5)
                        if bool(near_u_m.any()):
                            mp_sub = mp_b[near_u_m]
                            du_sub = du_mp[near_u_m]
                            eb_min_each = np.min(
                                np.hypot(mp_sub[:, None, 0] - vuln_b_arr[None, :, 0], mp_sub[:, None, 1] - vuln_b_arr[None, :, 1]),
                                axis=1,
                            )
                            wip_sub = e_near_wip_mask[e_mob_mask_u][near_u_m] if e_near_wip_mask.shape[0] == e_arr.shape[0] else np.zeros_like(du_sub, dtype=bool)
                            biter_m = (eb_min_each <= 4.2) | wip_sub
                            if bool(biter_m.any()):
                                protecting_bitten_bldg = True
                                # Prioritize 1-hit under-construction scaffolding threats (`wip_sub`) first!
                                pri_idxs = np.flatnonzero(wip_sub) if bool(wip_sub.any()) else np.flatnonzero(biter_m)
                                jb = int(pri_idxs[int(np.argmin(du_sub[pri_idxs]))])
                                biter_xy = (float(mp_sub[jb, 0]), float(mp_sub[jb, 1]), float(du_sub[jb]))
                    if (not protecting_bitten_bldg) and bitten_b_arr.shape[0] > 0:
                        if float(np.min(np.hypot(bitten_b_arr[:, 0] - ux, bitten_b_arr[:, 1] - uy))) <= 7.5:
                            protecting_bitten_bldg = True
                prev_goal_k = self.unit_last_goal.get(uid)
                u_was_moving_k = bool(self._last_u_moving_est[i]) if i < self._last_u_moving_est.shape[0] else True
                stuck_in_melee = (
                    d_cc_pre_k < 6.0
                    and prev_goal_k is not None
                    and prev_goal_k[0] == "move"
                    and (not u_was_moving_k)
                    and (t - self.unit_last_cmd_t.get(uid, -1e9)) >= 0.65
                    and min_mob_e_dist_u <= 2.0
                    and (not away_haz)
                )
                use_holstered_kite = is_true_kite and (not protecting_bitten_bldg) and (not stuck_in_melee)
                if use_holstered_kite:
                    # Fog-honest 3-tier anti-gray/black-fog, anti-outward & anti-melee-collision kite deflection:
                    # NEVER walk with holstered weapon (`move_units`) outward into unexplored black fog (`0.30`),
                    # unwatched gray fog (`< 0.75`), radially away from colony center (`d_cc >= 10, in_dot < -0.10`),
                    # tangentially along pinched outer building walls (`d_cc >= 12.5, in_dot < 0.05`),
                    # OR directly into the forward cone of a close visible enemy (`<= 5.8c`)!
                    d_idx_k = act - ACT_MOVE_0
                    rays_k = rays3_all[i] if (rays3_all is not None and i < rays3_all.shape[0]) else feed["self_feat"][i, 13:21]
                    d_cc_k = math.hypot(ux - self.home_xy[0], uy - self.home_xy[1])
                    in_vx = (self.home_xy[0] - ux) / max(1.0, d_cc_k)
                    in_vy = (self.home_xy[1] - uy) / max(1.0, d_cc_k)
                    cur_in_dot = dx_m * in_vx + dy_m * in_vy
                    aw_vx, aw_vy = dx_m, dy_m
                    has_close_mob_k = bool(e_mob_mask_u.any()) and (min_mob_e_dist_u <= 5.8)
                    mp_k = e_arr[e_mob_mask_u] if bool(e_mob_mask_u.any()) else np.zeros((0, 2), dtype=np.float32)
                    if mp_k.shape[0] > 0:
                        jm_k = int(np.argmin(np.hypot(mp_k[:, 0] - ux, mp_k[:, 1] - uy)))
                        avx = ux - float(mp_k[jm_k, 0])
                        avy = uy - float(mp_k[jm_k, 1])
                        avn = max(1e-4, math.hypot(avx, avy))
                        aw_vx, aw_vy = avx / avn, avy / avn
                    cur_away_dot = dx_m * aw_vx + dy_m * aw_vy
                    enemy_inside_unit = has_close_mob_k and ((aw_vx * in_vx + aw_vy * in_vy) < -0.20)
                    need_deflect_k = (
                        (float(rays_k[d_idx_k]) < 0.75 and d_cc_k >= 7.0)
                        or (d_cc_k >= 11.5 and cur_in_dot < 0.30)
                        or (d_cc_k >= 7.0 and cur_in_dot < -0.05)
                        or (has_close_mob_k and cur_away_dot < 0.15)
                    )
                    if need_deflect_k:
                        def _step_walkable_k(rvx_chk: float, rvy_chk: float) -> bool:
                            for sd_c in (1.6, 2.8):
                                cx_c = ux + rvx_chk * sd_c
                                cy_c = uy + rvy_chk * sd_c
                                if cx_c < 3.0 or cy_c < 3.0 or cx_c >= self.n_cells - 3.0 or cy_c >= self.n_cells - 3.0:
                                    return False
                                if self.blocked_mask is not None:
                                    bh_c, bw_c = self.blocked_mask.shape
                                    ix_c = int(np.clip(round(cx_c), 0, bw_c - 1))
                                    iy_c = int(np.clip(round(cy_c), 0, bh_c - 1))
                                    if bool(self.blocked_mask[iy_c, ix_c]):
                                        return False
                            return True

                        min_away_req = (-0.45 if enemy_inside_unit else 0.0) if has_close_mob_k else -0.25
                        best_k = d_idx_k
                        best_k_sc = -1e9
                        for rk in range(8):
                            r_val = float(rays_k[rk])
                            rvx, rvy = float(_DIR8[rk, 0]), float(_DIR8[rk, 1])
                            in_dot = rvx * in_vx + rvy * in_vy
                            # On perimeter (`d_cc >= 11.5`), holstered retreats MUST step genuinely inward (`in_dot >= 0.30`)
                            # instead of sliding tangentially along the outer zombie rim (`x = 152.7` in `live_run91h`)!
                            if d_cc_k >= 11.5 and in_dot < 0.30:
                                continue
                            if d_cc_k >= 7.0 and in_dot < 0.0:
                                continue
                            # Genuinely inward steps (`in_dot >= 0.30`) toward CC only need immediate 1.6..2.8c step
                            # clearance (`_step_walkable_k`, `r_val >= 0.20`) so inner Sawmill trees/buildings 5.5..9.0c
                            # behind the Ranger NEVER cancel a 2.8c melee escape (`live_run91k` Day-3 Walker root fix)!
                            min_r_req = (0.50 if enemy_inside_unit else 0.20) if in_dot >= 0.30 else (0.65 if enemy_inside_unit else 0.50)
                            if r_val < min_r_req or (not _step_walkable_k(rvx, rvy)):
                                continue
                            away_dot = rvx * aw_vx + rvy * aw_vy
                            if away_dot < min_away_req:
                                continue
                            if enemy_inside_unit and mp_k.shape[0] > 0:
                                cand_kx = ux + rvx * 2.8
                                cand_ky = uy + rvy * 2.8
                                if float(np.min(np.hypot(mp_k[:, 0] - cand_kx, mp_k[:, 1] - cand_ky))) < 2.2:
                                    continue
                            inward_corridor_bon = 0.45 if (d_cc_k >= 11.5 and in_dot >= 0.30) else 0.0
                            k_sc = max(r_val, 0.65 if in_dot >= 0.30 else r_val) * 1.25 + away_dot * 0.85 + in_dot * 0.80 + inward_corridor_bon
                            if k_sc > best_k_sc:
                                best_k_sc = k_sc
                                best_k = rk
                        if best_k_sc > -1e8:
                            dx_m, dy_m = float(_DIR8[best_k, 0]), float(_DIR8[best_k, 1])
                        elif cur_in_dot >= 0.30 and cur_away_dot >= 0.10 and _step_walkable_k(dx_m, dy_m):
                            pass
                        elif (hp_r < 0.65 or min_mob_e_dist_u <= 3.2) and d_cc_k >= 6.0 and ((aw_vx * in_vx + aw_vy * in_vy) >= -0.25):
                            # Forest-edge melee escape (`live_run91o/p` fix): when straight-line 2.8c rays hit trees
                            # but CC lies away from/lateral to the melee zombie, issue `move_units` straight toward
                            # `home_xy` so TAB's native A* pathfinder walks AROUND trees instead of rooting via `Attack`!
                            dx_m, dy_m = in_vx, in_vy
                        else:
                            # Pinned outside with zombie directly between unit and CC or healthy outer poke: stand & shoot!
                            use_holstered_kite = False
                if use_holstered_kite:
                    self.move_mode_counts["MoveKitePure"] += 1
                    self._unit_last_neural_act[uid] = "MoveKitePure"
                    step_d = float(np.clip(u_spd_m * (0.95 if hp_r < 0.55 else 0.72), 2.4, 4.2))
                    tx = float(np.clip(ux + dx_m * step_d, 4.0, self.n_cells - 4.0))
                    ty = float(np.clip(uy + dy_m * step_d, 4.0, self.n_cells - 4.0))
                    tx, ty = _clamp_patrol_leash(tx, ty, ug_type_i)
                    tx, ty = _nudge_off_bldg(tx, ty, ux, uy)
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
                    tx, ty = _clamp_patrol_leash(tx, ty, ug_type_i)
                    tx, ty = _nudge_off_bldg(tx, ty, ux, uy)
                    # When protecting a bitten building from safe standoff (`min_mob_e_dist_u >= 2.8`, no melee contact),
                    # hold & shoot uninterrupted whenever already in clear firing range (`d_bb <= eff_r_bb`, never cancelling
                    # bow windup at 12x SimSpeed with 1.0s ground-move Attack spam!), or step directly into range of `(ebx, eby)`!
                    if self.v4_mode and protecting_bitten_bldg and biter_xy is not None and min_mob_e_dist_u >= 2.8:
                        ebx, eby, d_bb = biter_xy
                        eff_r_bb = max(2.4, u_range - 0.65)
                        clear_bb = self._has_clear_shot(ux, uy, ebx, eby)
                        prev_bb = self.unit_last_goal.get(uid)
                        stale_bb = any_bldg_hit and (t - self.unit_last_cmd_t.get(uid, -1e9)) >= 2.4
                        if d_bb <= eff_r_bb and clear_bb and (not stale_bb):
                            if prev_bb is not None and prev_bb[0] == "move":
                                if not (hp_r < 0.35 and min_mob_e_dist_u <= 3.2 and (t - self.unit_last_cmd_t.get(uid, -1e9)) < 0.65):
                                    stop_ids.append(uid)
                                    self._record_unit_cmds([uid], "hold", ux, uy, t)
                            continue
                        tx, ty = ebx, eby
                    elif self.v4_mode and hp_r >= 0.35 and e_arr.shape[0] > 0:
                        # General windup-safe auto-fire hold on `MoveAtkPos` (`live_run91c/i` fix: 1:1 with `AttackNearest`,
                        # `PtrEnemy` & `PtrBldg`): when NOT in `<35%` emergency kite (`min_mob_e_dist_u >= safe_standoff`),
                        # unholster any prior `move` order immediately and finish shooting an in-range watched intruder!
                        safe_standoff_ma = 3.0 if ut_idx == 1 else 3.8
                        if min_mob_e_dist_u >= safe_standoff_ma:
                            d_ma_all = np.hypot(e_arr[:, 0] - ux, e_arr[:, 1] - uy)
                            fire_ma_m = (e_wat_arr > 0.5) & (~e_is_nest) & e_active_cand
                            if bool(fire_ma_m.any()):
                                d_ma_vec = np.where(fire_ma_m, d_ma_all, 1e6)
                                jf_ma = int(np.argmin(d_ma_vec))
                                eff_r_ma = max(2.4, u_range - 0.65)
                                prev_ma = self.unit_last_goal.get(uid)
                                stale_ma = any_bldg_hit and (t - self.unit_last_cmd_t.get(uid, -1e9)) >= 2.4
                                urg_out_ma = (
                                    float(e_min_b_arr[jf_ma]) > 5.5
                                    and bool(e_urg_biter_mask.any())
                                    and bool(((d_ma_all > eff_r_ma) & (d_ma_all <= 12.5) & e_urg_biter_mask).any())
                                )
                                if float(d_ma_vec[jf_ma]) <= eff_r_ma and (not urg_out_ma) and self._has_clear_shot(ux, uy, float(e_arr[jf_ma, 0]), float(e_arr[jf_ma, 1])) and (not stale_ma):
                                    if prev_ma is not None and prev_ma[0] == "move":
                                        stop_ids.append(uid)
                                        self._record_unit_cmds([uid], "hold", ux, uy, t)
                                    continue
                    if self._can_issue_unit_cmd(uid, "atk", tx, ty, t, cooldown_s=1.45, goal_tol=2.5):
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
                    eff_fire_r_an = max(2.2, u_range - 0.75)
                    wat_mob_an = (e_wat_arr > 0.5) & (~e_is_nest)
                    fire_cand_an = (wat_mob_an & e_active_cand) if (bool(e_active_cand.any()) and bool(unit_has_threat[i])) else wat_mob_an
                    if bool(fire_cand_an.any()):
                        d_fire_vec = np.where(fire_cand_an, d_all, 1e6)
                        jf_an = int(np.argmin(d_fire_vec))
                        min_d_fire = float(d_fire_vec[jf_an])
                        clear_los_an = self._has_clear_shot(ux, uy, float(e_arr[jf_an, 0]), float(e_arr[jf_an, 1]))
                        urg_out_an = (
                            self.v4_mode
                            and float(e_min_b_arr[jf_an]) > 5.5
                            and bool(e_urg_biter_mask.any())
                            and bool(((d_all > eff_fire_r_an) & (d_all <= 12.5) & e_urg_biter_mask).any())
                        )
                    else:
                        min_d_fire = 999.0
                        clear_los_an = False
                        urg_out_an = False
                    stale_cd_an = 1.1 if (self.unit_last_goal.get(uid) or ("",))[0] == "hold" else 3.2
                    stale_breach_an = any_bldg_hit and (t - self.unit_last_cmd_t.get(uid, -1e9)) >= stale_cd_an
                    if min_d_fire <= eff_fire_r_an and (not urg_out_an) and clear_los_an and (not stale_breach_an):
                        # If unit was previously executing a pure Move/Kite order, ALWAYS unholster (`Stop`) once
                        # unless still inside `<35% HP` melee contact (`<=3.2c`, `<0.65s`), never leaving a `40-54% HP`
                        # Ranger stuck on `move` when the neural policy explicitly chose to shoot (`live_run91i` fix)!
                        prev_m = self.unit_last_goal.get(uid)
                        if prev_m is not None and prev_m[0] == "move":
                            if not (hp_r < 0.35 and min_mob_e_dist_u <= 3.2 and (t - self.unit_last_cmd_t.get(uid, -1e9)) < 0.65):
                                stop_ids.append(uid)
                                self._record_unit_cmds([uid], "hold", ux, uy, t)
                        continue  # Solidly inside watched auto-fire range — don't interrupt windup!
                    # Parity with micro_sandbox.py: AttackNearest ONLY marches toward active threats assigned to THIS unit
                    # (never pulling far opposite-flank guards across the entire base for 1 stray zombie!).
                    if bool(e_active_cand.any()) and bool(unit_has_threat[i]):
                        cand_e_mask = e_active_cand
                        ug_t_an, _gx_an, _gy_an, _gu_an = self._resolve_unit_goal(uid)
                        if self.v4_mode and ug_t_an == GOAL_PATROL_DEFEND:
                            # Never turn our back on a 1-hit under-construction scaffolding threat (`e_near_wip_mask`) or
                            # zombie actively biting/touching a building (`e_min_b <= 4.5`) within `11.5c`!
                            e_wip_urg = cand_e_mask & e_near_wip_mask & (d_all <= 11.5)
                            e_urgent_b = cand_e_mask & (e_min_b_arr <= 4.5) & (d_all <= 11.5)
                            if bool(e_wip_urg.any()):
                                cand_e_mask = e_wip_urg
                            elif bool(e_urgent_b.any()):
                                cand_e_mask = e_urgent_b
                            elif n_u <= 6:
                                e_rim_keep = cand_e_mask & (
                                    (e_min_b_arr <= 9.5)
                                    | (np.hypot(e_arr[:, 0] - self.home_xy[0], e_arr[:, 1] - self.home_xy[1]) <= 22.5)
                                )
                                if bool(e_rim_keep.any()):
                                    cand_e_mask = e_rim_keep
                                else:
                                    continue
                        if is_breach_emergency:
                            d_act_all = np.where(cand_e_mask, d_all, 1e6)
                            if float(np.min(d_act_all)) > (u_range + 2.5):
                                e_base_thr = cand_e_mask & (e_min_b_arr <= 14.0)
                                if bool(e_base_thr.any()):
                                    cand_e_mask = e_base_thr
                        d_e = np.where(cand_e_mask, d_all, 1e6)
                        j = int(np.argmin(d_e))
                        tx, ty = float(e_arr[j, 0]), float(e_arr[j, 1])
                        if (
                            self.v4_mode
                            and ut_idx == 1
                            and n_u <= 6
                            and rangers_alive_cnt >= 2
                            and self.is_wave < 0.5
                            and (not sol_needed_outer)
                            and float(d_e[j]) > u_range
                        ):
                            dx_sa, dy_sa = tx - self.home_xy[0], ty - self.home_xy[1]
                            dsa = max(1.0, math.hypot(dx_sa, dy_sa))
                            gx_sa = float(np.clip(self.home_xy[0] + dx_sa / dsa * 6.2, 4.0, self.n_cells - 4.0))
                            gy_sa = float(np.clip(self.home_xy[1] + dy_sa / dsa * 6.2, 4.0, self.n_cells - 4.0))
                            gx_sa, gy_sa = _nudge_off_bldg(gx_sa, gy_sa, ux, uy)
                            if math.hypot(gx_sa - ux, gy_sa - uy) > 2.4 and self._can_issue_unit_cmd(uid, "move", gx_sa, gy_sa, t, cooldown_s=2.0, goal_tol=2.5):
                                bk_sa = (int(gx_sa // 3), int(gy_sa // 3))
                                if bk_sa not in mov_batches:
                                    mov_batches[bk_sa] = (gx_sa, gy_sa, [uid])
                                else:
                                    mov_batches[bk_sa][2].append(uid)
                            continue
                        tx, ty = _clamp_patrol_leash(tx, ty, ug_t_an)
                        tx, ty = _nudge_off_bldg(tx, ty, ux, uy)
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
                        if uncovered_sol_post is not None:
                            tx, ty = uncovered_sol_post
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
                # never yank an opposite-flank unit clearing slow Walkers in v3 unless THAT unit has a local threat,
                # and never drag a 4-Ranger skeleton defender >23c into the wilderness chasing a far sleeper!
                # Early Soldier goalkeeper discipline on `PtrEnemy` (1:1 consistency with `AttackNearest` & `PtrBldg`):
                # while 2+ silent Rangers screen the outer perimeter (`n_u <= 6`, peacetime, not a breach emergency),
                # keep the 60-noise/s submachine gun on the inner goalkeeper ring (`r <= 6.2` facing `(tx, ty)`)
                # whenever the pointed enemy is still outside colony rim (`tgt_b_dist > 7.5`) and outside immediate Soldier range!
                if (
                    self.v4_mode
                    and ut_idx == 1
                    and n_u <= 6
                    and rangers_alive_cnt >= 2
                    and self.is_wave < 0.5
                    and (not sol_needed_outer)
                    and dist_e > u_range
                ):
                    if uncovered_sol_post is not None:
                        gx_s, gy_s = uncovered_sol_post
                    else:
                        dx_sg, dy_sg = tx - self.home_xy[0], ty - self.home_xy[1]
                        dsg = max(1.0, math.hypot(dx_sg, dy_sg))
                        gx_s = float(np.clip(self.home_xy[0] + dx_sg / dsg * 6.2, 4.0, self.n_cells - 4.0))
                        gy_s = float(np.clip(self.home_xy[1] + dy_sg / dsg * 6.2, 4.0, self.n_cells - 4.0))
                        gx_s, gy_s = _nudge_off_bldg(gx_s, gy_s, ux, uy)
                    if math.hypot(gx_s - ux, gy_s - uy) > 2.4 and self._can_issue_unit_cmd(uid, "move", gx_s, gy_s, t, cooldown_s=2.0, goal_tol=2.5):
                        bk_sg = (int(gx_s // 3), int(gy_s // 3))
                        if bk_sg not in mov_batches:
                            mov_batches[bk_sg] = (gx_s, gy_s, [uid])
                        else:
                            mov_batches[bk_sg][2].append(uid)
                    continue
                ug_t_pe, _ug_x_pe, _ug_y_pe, _ug_u_pe = self._resolve_unit_goal(uid)
                # Opposite-flank anti-yank on `PtrEnemy` (`1:1` with `AttackNearest` `unit_has_threat[i]` at L2420):
                # `unit_has_threat` already wakes the closest responder for every active base threat `<= 14c`.
                # When `not is_breach_emergency` and `unit_has_threat[i] == False`, never let `all_units[0]` entity-ID
                # order march 20-40c across the entire base via global threat slot 8..15 and strip its own flank!
                if (
                    self.v4_mode
                    and n_u <= 10
                    and (not is_breach_emergency)
                    and (ug_t_pe == GOAL_PATROL_DEFEND)
                    and (not bool(unit_has_threat[i]))
                    and dist_e > 18.5
                ):
                    continue
                if (
                    self.v4_mode
                    and n_u <= 6
                    and (not is_breach_emergency)
                    and (ug_t_pe == GOAL_PATROL_DEFEND)
                    and (not is_tgt_awake)
                    and (tgt_b_dist > 13.5)
                    and (math.hypot(tx - self.home_xy[0], ty - self.home_xy[1]) > 23.0)
                ):
                    if bool(unit_has_threat[i]) and e_arr.shape[0] > 0 and bool(e_active_cand.any()):
                        d_act_pe = np.where(e_active_cand, np.hypot(e_arr[:, 0] - ux, e_arr[:, 1] - uy), 1e6)
                        j_pe = int(np.argmin(d_act_pe))
                        tx, ty = float(e_arr[j_pe, 0]), float(e_arr[j_pe, 1])
                        dist_e = float(d_act_pe[j_pe])
                    else:
                        continue
                redirect_thr = has_active_threat if (not self.v3_mode) else bool(unit_has_threat[i])
                if n_u <= 8 and redirect_thr and (not is_tgt_awake) and tgt_b_dist > 11.5 and e_arr.shape[0] > 0 and bool(e_active_cand.any()):
                    d_act = np.where(e_active_cand, np.hypot(e_arr[:, 0] - ux, e_arr[:, 1] - uy), 1e6)
                    j_act = int(np.argmin(d_act))
                    tx, ty = float(e_arr[j_act, 0]), float(e_arr[j_act, 1])
                    dist_e = float(d_act[j_act])
                # If solidly within watched auto-fire range (`u_range - 0.75`), halt any prior pure Move order once,
                # else let unit finish its shot (never freeze on unwatched grey-fog targets or edge-grazing 5.8c Runners!).
                is_tgt_wat = float(feed["enemy_tokens"][i, slot, 6]) > 0.5
                eff_fire_r_pe = max(2.2, u_range - 0.75)
                prev_m = self.unit_last_goal.get(uid)
                stale_cd_pe = 1.1 if (prev_m is not None and prev_m[0] == "hold") else 3.2
                stale_breach_pe = any_bldg_hit and (t - self.unit_last_cmd_t.get(uid, -1e9)) >= stale_cd_pe
                if is_tgt_wat and dist_e <= eff_fire_r_pe and self._has_clear_shot(ux, uy, tx, ty) and (not stale_breach_pe):
                    if prev_m is not None and prev_m[0] == "move":
                        if not (hp_r < 0.35 and min_mob_e_dist_u <= 3.2 and (t - self.unit_last_cmd_t.get(uid, -1e9)) < 0.65):
                            stop_ids.append(uid)
                            self._record_unit_cmds([uid], "hold", ux, uy, t)
                    continue
                # Step incrementally in Micro v4+ (<= 5.5c when outside firing range, 1:1 with MoveGoal & micro_sandbox horizon)
                # so no single PtrEnemy click ever commits a guard to a blind 35-cell cross-base trek!
                if self.v4_mode and dist_e > (u_range + 1.5):
                    step_pe = min(5.5, dist_e)
                    ax_pe = float(np.clip(ux + (tx - ux) / max(1e-4, dist_e) * step_pe, 4.0, self.n_cells - 4.0))
                    ay_pe = float(np.clip(uy + (ty - uy) / max(1e-4, dist_e) * step_pe, 4.0, self.n_cells - 4.0))
                else:
                    ax_pe, ay_pe = tx, ty
                ax_pe, ay_pe = _clamp_patrol_leash(ax_pe, ay_pe, ug_t_pe)
                ax_pe, ay_pe = _nudge_off_bldg(ax_pe, ay_pe, ux, uy)
                # TAB `ZX.Commands.Attack` decoy-walker anti-freeze (`live_run92a` fix):
                # When `PtrEnemy` targets an urgent building-biter (`tgt_b_dist <= 3.5` or `any_bldg_hit`) just outside
                # firing range (`dist_e > u_range - 0.5`), if another slow zombie sits inside `u_range + 0.5`, issuing
                # `Attack` freezes the unit shooting the decoy while the Runner eats the building (`6.7 -> 8.99c`).
                # Sprint via `move_units` until inside `u_range - 0.75`, where the in-range `stop_ids` brake snaps to fire!
                sprint_to_biter = (
                    (tgt_b_dist <= 3.0)
                    and dist_e > (u_range + 0.2)
                    and min_mob_e_dist_u <= u_range
                    and min_mob_e_dist_u >= 3.0
                    and hp_r >= 0.45
                )
                if sprint_to_biter:
                    if self._can_issue_unit_cmd(uid, "move", ax_pe, ay_pe, t, cooldown_s=0.65, goal_tol=2.0):
                        bk = (int(ax_pe // 3), int(ay_pe // 3))
                        if bk not in mov_batches:
                            mov_batches[bk] = (ax_pe, ay_pe, [uid])
                        else:
                            mov_batches[bk][2].append(uid)
                elif self._can_issue_unit_cmd(uid, "atk", ax_pe, ay_pe, t, cooldown_s=1.0, goal_tol=2.5):
                    bk = (int(ax_pe // 3), int(ay_pe // 3))
                    if bk not in atk_batches:
                        atk_batches[bk] = (ax_pe, ay_pe, [uid])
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
                    # / into Ballista fire! Natural chokepoints: stand RIGHT AT the mouth (`0.0`), never +4.5c past it!
                    # Calm early Soldier (`ut_idx==1, n_u<=6, rangers>=2`) anchors on the chosen sector ray at inner
                    # goalkeeper radius (`r <= 6.8`) so 60-noise/s gunfire doesn't pull outer Runners unless breached!
                    is_calm_sol_gk = (
                        ut_idx == 1
                        and n_u <= 6
                        and rangers_alive_cnt >= 2
                        and self.is_wave < 0.5
                        and (not sol_needed_outer)
                        and kcode_s <= 0.25
                    )
                    if is_calm_sol_gk:
                        r_sol = min(6.8, max(4.2, db - 5.5))
                        tx = float(np.clip(self.home_xy[0] + dx_b / db * r_sol, 4.0, self.n_cells - 4.0))
                        ty = float(np.clip(self.home_xy[1] + dy_b / db * r_sol, 4.0, self.n_cells - 4.0))
                    else:
                        slot_uatk = float(feed["bldg_tokens"][i, slot, 4]) >= 0.25
                        slot_min_ed = float(feed["bldg_tokens"][i, slot, 6]) * 20.0
                        if (slot_uatk or slot_min_ed <= 5.0) and e_arr.shape[0] > 0 and bool((~e_is_nest).any()):
                            # Threatened/bitten building (`live_run90l` fix): intercept the closest mobile intruder
                            # near `(bx, by)` (`<= 6.0c`) directly instead of stepping +3.5..4.2c outward away from the biter!
                            mob_b_pts = e_arr[~e_is_nest]
                            d_eb = np.hypot(mob_b_pts[:, 0] - bx, mob_b_pts[:, 1] - by)
                            j_eb = int(np.argmin(d_eb))
                            if float(d_eb[j_eb]) <= 6.0:
                                tx = float(np.clip(mob_b_pts[j_eb, 0], 4.0, self.n_cells - 4.0))
                                ty = float(np.clip(mob_b_pts[j_eb, 1], 4.0, self.n_cells - 4.0))
                            else:
                                tx = float(np.clip(bx, 4.0, self.n_cells - 4.0))
                                ty = float(np.clip(by, 4.0, self.n_cells - 4.0))
                        else:
                            if kcode_s < -0.75 or (0.25 < kcode_s < 0.75):
                                off_b = -1.8
                            elif bool(self._last_slot_is_choke[slot]):
                                off_b = 0.0
                            else:
                                off_b = min(4.2, max(1.6, 20.5 - db)) if (self.v4_mode and n_u <= 8) else 4.2
                            tx = float(np.clip(bx + dx_b / db * off_b, 4.0, self.n_cells - 4.0))
                            ty = float(np.clip(by + dy_b / db * off_b, 4.0, self.n_cells - 4.0))
                    ug_t_pb, _ug_x_pb, _ug_y_pb, _ug_u_pb = self._resolve_unit_goal(uid)
                    tx, ty = _clamp_patrol_leash(tx, ty, ug_t_pb)
                    tx, ty = _nudge_off_bldg(tx, ty, ux, uy)
                has_near_b_enemy = e_arr.shape[0] > 0 and bool((e_active_cand & (e_min_b_arr <= 8.5)).any())
                use_silent_move = (
                    (ut_idx == 1)
                    and (self.is_wave < 0.5)
                    and (n_u <= 8)
                    and (
                        (slot == 0 and (not has_near_b_enemy))
                        or (n_u <= 6 and rangers_alive_cnt >= 2 and (not sol_needed_outer) and kcode_s <= 0.25)
                    )
                )
                prev_pb = self.unit_last_goal.get(uid)
                if math.hypot(tx - ux, ty - uy) <= 2.6:
                    if (not use_silent_move) and prev_pb is not None and prev_pb[0] == "move":
                        if not (hp_r < 0.35 and min_mob_e_dist_u <= 3.2 and (t - self.unit_last_cmd_t.get(uid, -1e9)) < 0.65):
                            stop_ids.append(uid)
                            self._record_unit_cmds([uid], "hold", ux, uy, t)
                    continue
                # Windup-safe auto-fire hold on `PtrBldg` (`live_run90h/91i` fix: 1:1 with `AttackNearest`/`PtrEnemy`):
                # when guarding a sector and an active watched mobile intruder is ALREADY inside `u_range - 0.75`
                # with clear LOS (and outside melee `>= 2.6c`), unholster any prior `move` and finish shooting!
                if self.v4_mode and (not use_silent_move) and hp_r >= 0.35 and e_arr.shape[0] > 0:
                    d_pb_all = np.hypot(e_arr[:, 0] - ux, e_arr[:, 1] - uy)
                    fire_pb_m = (e_wat_arr > 0.5) & (~e_is_nest) & e_active_cand
                    if bool(fire_pb_m.any()) and float(np.min(d_pb_all[~e_is_nest])) >= 2.6:
                        d_pb_vec = np.where(fire_pb_m, d_pb_all, 1e6)
                        jf_pb = int(np.argmin(d_pb_vec))
                        eff_r_pb = max(2.2, u_range - 0.75)
                        stale_pb = any_bldg_hit and (t - self.unit_last_cmd_t.get(uid, -1e9)) >= 2.4
                        if float(d_pb_vec[jf_pb]) <= eff_r_pb and self._has_clear_shot(ux, uy, float(e_arr[jf_pb, 0]), float(e_arr[jf_pb, 1])) and (not stale_pb):
                            if prev_pb is not None and prev_pb[0] == "move":
                                stop_ids.append(uid)
                                self._record_unit_cmds([uid], "hold", ux, uy, t)
                            continue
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

    def get_peacetime_sector_sentry_ids(self, parsed: Dict[str, Any]) -> Set[int]:
        """Reserves 1 geometrically closest healthy Ranger on EVERY un-towered open sector
        (prioritizing sectors with exposed housing/civil structures) so peacetime `ACT_GARRISON_CHOKEPOINT`,
        `ACT_SCOUT_FRONTIER`, and `ACT_CLEAR_REGION` NEVER strip an open Tent flank naked due to entity-ID order!"""
        rangers = [u for u in (parsed["units"].get("Ranger") or []) if int(u["id"]) not in self.retreating_ids]
        if not rangers or not self.sectors:
            return set()
        if (parsed.get("buildings") or {}) and all(s.civil_bldg_cnt == 0 and s.max_bldg_r <= 7.6 for s in self.sectors):
            self._update_sector_envelopes(parsed, [])
        unfortified_secs = [s for s in self.sectors if not s.has_tower]
        unfortified_secs.sort(
            key=lambda s: (
                -(s.house_cnt * 0.90 + s.civil_bldg_cnt * 0.35) if (not s.has_wall) else 0.0,
                s.nearest_enemy_r,
                s.choke_dist,
            )
        )
        avail = list(rangers)
        reserved_ids: Set[int] = set()
        for sec in unfortified_secs:
            if not avail:
                break
            mx = 0.5 * (sec.patrol_p1[0] + sec.patrol_p2[0])
            my = 0.5 * (sec.patrol_p1[1] + sec.patrol_p2[1])
            best_r = min(avail, key=lambda u: (float(u["x"]) - mx) ** 2 + (float(u["y"]) - my) ** 2)
            reserved_ids.add(int(best_r["id"]))
            avail.remove(best_r)
        # 2nd-pass reinforcement on unwalled high-density housing districts (`>= 5` houses, 0 towers) once >= 4
        # surplus Rangers exist so a 15-Tent open housing flank keeps 2 silent Rangers against multi-Runner rushes!
        if len(avail) >= 4:
            for sec in unfortified_secs:
                if len(avail) < 4:
                    break
                if (not sec.has_wall) and sec.house_cnt >= 5:
                    mx = 0.5 * (sec.patrol_p1[0] + sec.patrol_p2[0])
                    my = 0.5 * (sec.patrol_p1[1] + sec.patrol_p2[1])
                    best_r2 = min(avail, key=lambda u: (float(u["x"]) - mx) ** 2 + (float(u["y"]) - my) ** 2)
                    reserved_ids.add(int(best_r2["id"]))
                    avail.remove(best_r2)
        return reserved_ids

    def get_macro_squad(
        self,
        parsed: Dict[str, Any],
        role: str,
        wave_imminent: bool = False,
        derule_macro: bool = False,
    ) -> List[Dict[str, Any]]:
        u_dict = parsed["units"]
        rangers = [u for u in u_dict["Ranger"] if int(u["id"]) not in self.retreating_ids]
        non_ret_all = [u for u in self._collect_all_units(parsed) if int(u["id"]) not in self.retreating_ids]
        if derule_macro:
            if role == "scout":
                if rangers and self.is_wave < 0.5:
                    return [rangers[-1]]
                return []
            return non_ret_all
        sentry_ids = self.get_peacetime_sector_sentry_ids(parsed)
        if role == "scout":
            # Never strip the skeleton 1-per-open-sector Ranger defense during early game!
            # Only spare a non-sentry scout once we have >= max(5, open_sectors + 1) healthy Rangers (or >= 4 if <= 3 openings).
            open_secs = sum(1 for s in self.sectors if not s.has_tower)
            min_rangers_to_scout = max(4, min(6, open_secs + 1)) if open_secs <= 3 else max(5, min(6, open_secs + 1))
            free_scouts = [u for u in rangers if int(u["id"]) not in sentry_ids]
            if free_scouts and len(rangers) >= min_rangers_to_scout and self.is_wave < 0.5:
                return [free_scouts[-1]]
            return []
        if wave_imminent and role == "garrison":
            return non_ret_all
        # P1 Meso-Coordination: during peacetime (no wave warning), NEVER pull geometric sector sentries
        # (1 closest Ranger per un-towered open sector) or the lone early goalkeeper Soldier off open flanks!
        open_secs = sum(1 for s in self.sectors if not s.has_tower)
        if role == "garrison" and (not wave_imminent):
            min_army_for_peace_gar = max(5, open_secs + 2)
            if len(non_ret_all) < min_army_for_peace_gar:
                return []
        excess_rangers = [u for u in rangers if int(u["id"]) not in sentry_ids]
        soldiers = [u for u in u_dict["Soldier"] if int(u["id"]) not in self.retreating_ids]
        if (not wave_imminent) and len(non_ret_all) <= 6 and len(rangers) >= 2 and len(soldiers) == 1:
            soldiers = []
        return (
            soldiers
            + [u for u in u_dict["Sniper"] if int(u["id"]) not in self.retreating_ids]
            + [u for u in u_dict["Heavy"] if int(u["id"]) not in self.retreating_ids]
            + excess_rangers
        )

    def _compute_16ray_passability_live(
        self,
        u_pos: np.ndarray,
        explored32: Optional[Any] = None,
        watch_circles: Optional[np.ndarray] = None,
        solid_b_obs: Optional[np.ndarray] = None,
    ) -> np.ndarray:
        """Exact 1:1 counterpart to `BatchMicroV7Sandbox._compute_16ray_passability()`:
        16 rays x 4 passability probes (`1.5, 3.5, 6.0, 9.0`) * 3-tier fog probes (`4.5, 8.5, 13.5`)."""
        n = u_pos.shape[0]
        if n == 0:
            return np.ones((0, N_RAYS_V7), dtype=np.float32)
        h, w = self.blocked_mask.shape if self.blocked_mask is not None else (int(self.n_cells), int(self.n_cells))
        dists = np.array([1.5, 3.5, 6.0, 9.0], dtype=np.float32)
        pts = u_pos[:, None, None, :] + _DIR16[None, :, None, :] * dists[None, None, :, None]  # [N, 16, 4, 2]
        ix = np.rint(pts[..., 0]).astype(np.int32)
        iy = np.rint(pts[..., 1]).astype(np.int32)
        in_b = (ix >= 2) & (ix < w - 2) & (iy >= 2) & (iy < h - 2)
        cx = np.clip(ix, 0, w - 1)
        cy = np.clip(iy, 0, h - 1)
        clear = in_b & (~self.blocked_mask[cy, cx]) if self.blocked_mask is not None else in_b
        if solid_b_obs is not None and solid_b_obs.shape[0] > 0:
            p_flat = pts.reshape(-1, 2)
            dx_bo = p_flat[:, None, 0] - solid_b_obs[None, :, 0]
            dy_bo = p_flat[:, None, 1] - solid_b_obs[None, :, 1]
            hit_bo = ((dx_bo * dx_bo + dy_bo * dy_bo) <= solid_b_obs[None, :, 2]).any(axis=-1).reshape(n, N_RAYS_V7, 4)
            clear = clear & (~hit_bo)
        clear_mean = clear.astype(np.float32).mean(axis=-1)

        if explored32 is not None:
            exp_arr = np.asarray(explored32, dtype=np.float32)
            if exp_arr.size == 1024:
                exp32 = exp_arr.reshape(32, 32)
                fog_dists = np.array([4.5, 8.5, 13.5], dtype=np.float32)
                fpts = u_pos[:, None, None, :] + _DIR16[None, :, None, :] * fog_dists[None, None, :, None]
                fix = np.rint(fpts[..., 0]).astype(np.int32)
                fiy = np.rint(fpts[..., 1]).astype(np.int32)
                fin_b = (fix >= 2) & (fix < w - 2) & (fiy >= 2) & (fiy < h - 2)
                scale = 32.0 / max(1.0, float(self.n_cells))
                ex_i = np.clip((fpts[..., 0] * scale).astype(np.int32), 0, 31)
                ey_i = np.clip((fpts[..., 1] * scale).astype(np.int32), 0, 31)
                exp_thr = 25.0 if float(np.max(exp32)) > 1.5 else 0.25
                pt_exp = (exp32[ey_i, ex_i] >= exp_thr) & fin_b
                wc = (
                    watch_circles
                    if (watch_circles is not None and watch_circles.shape[0] > 0)
                    else np.array([[float(self.home_xy[0]), float(self.home_xy[1]), 16.5]], dtype=np.float32)
                )
                f_flat = fpts.reshape(-1, 2)
                dx_w = f_flat[:, None, 0] - wc[None, :, 0]
                dy_w = f_flat[:, None, 1] - wc[None, :, 1]
                pt_watched = ((dx_w * dx_w + dy_w * dy_w) <= (wc[None, :, 2] ** 2)).any(axis=-1).reshape(n, N_RAYS_V7, 3) & fin_b
                fog_tier = np.where(pt_exp & pt_watched, 1.0, np.where(pt_exp, 0.45, 0.30)).astype(np.float32)
                return clear_mean * fog_tier.mean(axis=-1)
        return clear_mean

    def notify_new_building_placed(
        self,
        short_type: str,
        x: float,
        y: float,
        now_t: Optional[float] = None,
    ) -> None:
        """Layer-1 Immediate Defense-Zone Sync: register a newly dispatched colony building so Micro's
        `bldg_tokens` sees the expanded perimeter on tick 0 without waiting for the next entity snapshot."""
        if short_type in ("CommandCenter", "WallWood", "WallStone", "GateWood", "GateStone", "TrapStakes", "TrapBlades"):
            return
        t_cur = float(now_t) if now_t is not None else float(self.unit_last_step_t or 0.0)
        self._recent_placed_bldgs = [
            row for row in self._recent_placed_bldgs if (t_cur - float(row[3])) <= 8.0
        ]
        self._recent_placed_bldgs.append((str(short_type), float(x), float(y), t_cur))

    def evaluate_build_defense_cover(
        self,
        b_type: str,
        px: float,
        py: float,
        parsed: Dict[str, Any],
        now_t: Optional[float] = None,
    ) -> Dict[str, Any]:
        """Layer-2 Pre-Build Defense-Capacity & Ranger-Escort Handshake (Macro/Placement <-> Micro):
        During early skeleton defense (`army <= 7` & `0` turrets), checks whether proposed outer site `(px, py)`
        is already covered by our perimeter (`d_cc <= 9.5c` or healthy defender within `<= 8.5c`). If uncovered:
          - If a spare silent Ranger can be spared without abandoning another outer building or active fight,
            assigns a brief `GOAL_GARRISON_CHOKE` to `(px, py)` (deferring placement 2-4s if zombies are `<=11c`!).
          - If all Rangers are occupied (`defense capacity saturated`) and visible zombies lie within `<=14.5c`,
            reports `ok=False` so Placement picks a covered inner candidate instead of feeding a 4-Runner cascade!
        """
        short_t = b_type.split(".")[-1]
        if short_t not in (
            "TentHouse", "Cottage", "StoneHouse", "Sawmill", "HunterCottage",
            "FishermanCottage", "Quarry", "EnergyWoodTower", "Farm", "MillWood",
        ):
            return {"ok": True, "reason": "non_fragile_or_defense"}

        b_dict = parsed.get("buildings") or {}
        n_turrets = (
            len(b_dict.get("Ballista") or [])
            + len(b_dict.get("ShockingTower") or [])
            + len(b_dict.get("Executor") or [])
        )
        all_u = self._collect_all_units(parsed)
        if len(all_u) > 7 or n_turrets > 0:
            return {"ok": True, "reason": "mid_late_unconstrained"}

        hx, hy = float(self.home_xy[0]), float(self.home_xy[1])
        if math.hypot(px - hx, py - hy) <= 9.5:
            return {"ok": True, "reason": "inner_core_covered"}

        e_xy = self.prev_enemies_xy
        e_aw = getattr(self, "_last_e_awake", None)
        e_aw_xy = (
            e_xy[e_aw]
            if (e_xy is not None and e_aw is not None and e_xy.shape[0] == len(e_aw) and e_xy.shape[0] > 0)
            else np.zeros((0, 2), dtype=np.float32)
        )

        # Already inside a non-overwhelmed defender's cover zone (`<= 8.5c`)?
        for u in all_u:
            ux, uy = float(u["x"]), float(u["y"])
            if math.hypot(ux - px, uy - py) <= 8.5:
                near_aw = int(np.sum(np.hypot(e_aw_xy[:, 0] - ux, e_aw_xy[:, 1] - uy) <= 7.5)) if e_aw_xy.shape[0] > 0 else 0
                if near_aw < 3:
                    return {"ok": True, "reason": "defender_already_covering"}

        nearest_vis_e_d = (
            float(np.min(np.hypot(e_xy[:, 0] - px, e_xy[:, 1] - py)))
            if (e_xy is not None and e_xy.shape[0] > 0)
            else 999.0
        )

        # Collect existing exposed outer civil buildings (`d_cc >= 9.0c`) so we never strip a sole flank guard!
        outer_civ_pts: List[Tuple[float, float]] = []
        skip_o = {"CommandCenter", "WallWood", "WallStone", "GateWood", "GateStone", "TrapStakes", "TrapBlades", "Ballista", "ShockingTower", "Executor"}
        for bt_o, bl_o in b_dict.items():
            if bt_o in skip_o:
                continue
            for bo in bl_o:
                bx_o, by_o = float(bo["x"]), float(bo["y"])
                if math.hypot(bx_o - hx, by_o - hy) >= 9.0:
                    outer_civ_pts.append((bx_o, by_o))

        rangers = [
            u for u in all_u
            if str(u.get("type")) == "Ranger" and int(u["id"]) not in self.retreating_ids
        ]
        spare_rangers: List[Tuple[float, Dict[str, Any]]] = []
        for r in rangers:
            rx, ry = float(r["x"]), float(r["y"])
            # Busy fighting awake zombie within 7.5c? Not spare!
            if e_aw_xy.shape[0] > 0 and float(np.min(np.hypot(e_aw_xy[:, 0] - rx, e_aw_xy[:, 1] - ry))) <= 7.5:
                continue
            # Sole guard of an exposed outer building (`d_cc >= 9c`) that is far (`> 9c`) from proposed `(px, py)`?
            sole_guard = False
            for bx_o, by_o in outer_civ_pts:
                if math.hypot(bx_o - px, by_o - py) <= 9.0:
                    continue
                if math.hypot(rx - bx_o, ry - by_o) <= 8.5:
                    n_cov_o = sum(1 for r2 in rangers if math.hypot(float(r2["x"]) - bx_o, float(r2["y"]) - by_o) <= 8.5)
                    if n_cov_o <= 1:
                        sole_guard = True
                        break
            if not sole_guard:
                spare_rangers.append((math.hypot(rx - px, ry - py), r))

        if spare_rangers:
            spare_rangers.sort(key=lambda pair: pair[0])
            esc_u = spare_rangers[0][1]
            esc_id = int(esc_u["id"])
            self.set_unit_goals([esc_id], GOAL_GARRISON_CHOKE, float(px), float(py), urgency=0.72, duration_s=8.0)
            self.stats["prebuild_escorts_sent"] += 1
            if nearest_vis_e_d > 11.0:
                return {"ok": True, "escort_uid": esc_id, "reason": "escort_dispatched_safe"}
            self.stats["prebuild_hot_deferred"] += 1
            return {"ok": False, "defer_escort": True, "escort_uid": esc_id, "reason": "hot_frontier_escort_first"}

        if nearest_vis_e_d > 14.5:
            return {"ok": True, "reason": "deep_calm_pocket"}

        self.stats["prebuild_saturated_skips"] += 1
        return {"ok": False, "saturated": True, "reason": "defense_capacity_saturated"}

    def _compute_bldg_path_detour_live(
        self,
        b_xy: np.ndarray,
        u_pos: np.ndarray,
    ) -> Tuple[np.ndarray, np.ndarray, np.ndarray]:
        """Fast local 2D obstacle-aware 8-connected shortest path (`37x37`, `~1ms` cold / `<0.02ms` cached) from
        threatened building `b_xy` to units `u_pos` when `self.blocked_mask` blocks the straight line.
        Returns `(path_dist [N], around_dir [N, 2], is_blocked [N])` so units on the far side of a mountain ridge
        (`DS22`) get exact detour distance & around-ridge heading instead of walking straight into rock corners!"""
        n_u = int(u_pos.shape[0])
        eucl_vec = b_xy[None, :] - u_pos
        eucl_d = np.linalg.norm(eucl_vec, axis=-1).astype(np.float32)
        eucl_dir = eucl_vec / np.maximum(1e-4, eucl_d[:, None])
        is_blk = np.zeros(n_u, dtype=bool)
        if self.blocked_mask is None or n_u == 0:
            return eucl_d, eucl_dir, is_blk

        h, w = self.blocked_mask.shape
        # Vectorized straight-line ray check per unit (`<= 1.0c` step up to 30c, `<0.02ms`)
        in_range = (eucl_d >= 2.2) & (eucl_d <= 34.0)
        if not bool(in_range.any()):
            return eucl_d, eucl_dir, is_blk
        t_ray = np.linspace(0.06, 0.94, 28, dtype=np.float32)[None, :, None]
        pts = u_pos[:, None, :] + eucl_vec[:, None, :] * t_ray
        sx = np.rint(pts[:, :, 0]).astype(np.int32)
        sy = np.rint(pts[:, :, 1]).astype(np.int32)
        in_b = (sx >= 0) & (sx < w) & (sy >= 0) & (sy < h)
        sx_c = np.clip(sx, 0, w - 1)
        sy_c = np.clip(sy, 0, h - 1)
        is_blk = in_range & (in_b & self.blocked_mask[sy_c, sx_c]).any(axis=-1)
        if not bool(is_blk.any()):
            return eucl_d, eucl_dir, is_blk

        # Exact fine-tile local 8-connected shortest path (`step = 1`, `37 x 37`, no diagonal corner-cutting),
        # vectorized in NumPy & cached per static building cell `(bx_c, by_c)` since `self.blocked_mask` is static!
        half_g = 18
        gs = 2 * half_g + 1  # 37
        bx_c = int(round(float(b_xy[0])))
        by_c = int(round(float(b_xy[1])))
        ox = bx_c - half_g
        oy = by_c - half_g

        cache_key = (bx_c, by_c)
        cached = self._bldg_path_field_cache.get(cache_key)
        if cached is not None:
            dist_g, walk = cached
        else:
            y0_c = max(0, oy)
            y1_c = min(h, oy + gs)
            x0_c = max(0, ox)
            x1_c = min(w, ox + gs)
            walk = np.zeros((gs, gs), dtype=bool)
            if y1_c > y0_c and x1_c > x0_c:
                walk[(y0_c - oy):(y1_c - oy), (x0_c - ox):(x1_c - ox)] = ~self.blocked_mask[y0_c:y1_c, x0_c:x1_c]

            inf_f = np.float32(1e6)
            dist_pad = np.full((gs + 2, gs + 2), inf_f, dtype=np.float32)
            walk_pad = np.zeros((gs + 2, gs + 2), dtype=bool)
            walk_pad[1:-1, 1:-1] = walk
            for sdy in (-1, 0, 1):
                for sdx in (-1, 0, 1):
                    sgx, sgy = half_g + sdx, half_g + sdy
                    if 0 <= sgx < gs and 0 <= sgy < gs and (walk[sgy, sgx] or (sdx == 0 and sdy == 0)):
                        dist_pad[sgy + 1, sgx + 1] = np.float32(math.hypot(sdx, sdy))

            m_nw = walk & walk_pad[:-2, 1:-1] & walk_pad[1:-1, :-2]
            m_ne = walk & walk_pad[:-2, 1:-1] & walk_pad[1:-1, 2:]
            m_sw = walk & walk_pad[2:, 1:-1] & walk_pad[1:-1, :-2]
            m_se = walk & walk_pad[2:, 1:-1] & walk_pad[1:-1, 2:]
            d_view = dist_pad[1:-1, 1:-1]
            c1 = np.float32(1.0)
            cd = np.float32(1.4142135)
            for it_w in range(36):
                cand = np.minimum(
                    np.minimum(dist_pad[:-2, 1:-1], dist_pad[2:, 1:-1]),
                    np.minimum(dist_pad[1:-1, :-2], dist_pad[1:-1, 2:]),
                ) + c1
                diag = np.minimum(
                    np.minimum(np.where(m_nw, dist_pad[:-2, :-2], inf_f), np.where(m_ne, dist_pad[:-2, 2:], inf_f)),
                    np.minimum(np.where(m_sw, dist_pad[2:, :-2], inf_f), np.where(m_se, dist_pad[2:, 2:], inf_f)),
                ) + cd
                nxt_d = np.minimum(d_view, np.where(walk, np.minimum(cand, diag), inf_f))
                if (it_w & 3) == 3 and np.array_equal(nxt_d, d_view):
                    break
                d_view[:] = nxt_d

            dist_g = d_view.copy()
            if len(self._bldg_path_field_cache) >= 128:
                self._bldg_path_field_cache.clear()
            self._bldg_path_field_cache[cache_key] = (dist_g, walk)

        nbrs = (
            (-1, 0), (1, 0), (0, -1), (0, 1),
            (-1, -1), (1, -1), (-1, 1), (1, 1),
        )
        out_d = eucl_d.copy()
        out_dir = eucl_dir.copy()
        for ui in range(n_u):
            if not bool(is_blk[ui]):
                continue
            ugx = int(round(float(u_pos[ui, 0]) - ox))
            ugy = int(round(float(u_pos[ui, 1]) - oy))
            if not (0 <= ugx < gs and 0 <= ugy < gs):
                out_d[ui] = eucl_d[ui] + 10.0
                continue
            best_s = (ugx, ugy)
            best_sd = float(dist_g[ugy, ugx])
            if best_sd >= 1e5:
                for ddy in (-1, 0, 1):
                    for ddx in (-1, 0, 1):
                        nx_g, ny_g = ugx + ddx, ugy + ddy
                        if 0 <= nx_g < gs and 0 <= ny_g < gs and float(dist_g[ny_g, nx_g]) < best_sd:
                            best_sd = float(dist_g[ny_g, nx_g])
                            best_s = (nx_g, ny_g)
            if best_sd >= 1e5:
                out_d[ui] = eucl_d[ui] + 14.0
                continue
            out_d[ui] = max(float(eucl_d[ui]), best_sd)
            # Follow 4-step steepest descent along exact fine shortest-path field for smooth around-mountain heading!
            cgx, cgy = best_s
            for _ in range(4):
                nxt = (cgx, cgy)
                nxt_d = float(dist_g[cgy, cgx])
                for ddx, ddy in nbrs:
                    nx_g, ny_g = cgx + ddx, cgy + ddy
                    if 0 <= nx_g < gs and 0 <= ny_g < gs and float(dist_g[ny_g, nx_g]) < nxt_d - 1e-3:
                        if ddx != 0 and ddy != 0 and not (walk[cgy, nx_g] and walk[ny_g, cgx]):
                            continue
                        nxt_d = float(dist_g[ny_g, nx_g])
                        nxt = (nx_g, ny_g)
                if nxt == (cgx, cgy):
                    break
                cgx, cgy = nxt
            wx = ox + cgx
            wy = oy + cgy
            dvx, dvy = wx - float(u_pos[ui, 0]), wy - float(u_pos[ui, 1])
            dvn = math.hypot(dvx, dvy)
            if dvn > 0.25:
                out_dir[ui, 0] = dvx / dvn
                out_dir[ui, 1] = dvy / dvn
        return out_d, out_dir, is_blk

    def _select_top_buildings_v7(
        self,
        parsed: Dict[str, Any],
        e_mob_pos: np.ndarray,
        raw_pickups: Optional[List[Any]] = None,
        now_t: Optional[float] = None,
        bldg_approach: Optional[Dict[str, Any]] = None,
    ) -> Tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
        """Pure objective `K_BLDG_V7 = 16` selection (ZERO 7-sector compression, ZERO choke snapping, ZERO pickup filter!)."""
        b_pos = np.zeros((K_BLDG_V7, 2), dtype=np.float32)
        b_hp_r = np.zeros(K_BLDG_V7, dtype=np.float32)
        b_uatk = np.zeros(K_BLDG_V7, dtype=np.float32)
        b_mask = np.zeros(K_BLDG_V7, dtype=bool)
        b_kind_code = np.zeros(K_BLDG_V7, dtype=np.float32)
        b_min_ed = np.full(K_BLDG_V7, 999.0, dtype=np.float32)

        use_def_ratio = int(getattr(self, "self_feat_dim", SELF_FEAT_V7_DIM)) >= 55
        hx, hy = float(self.home_xy[0]), float(self.home_xy[1])
        cc = parsed.get("cc")
        if cc is not None:
            cid = int(cc["id"])
            b_pos[0] = (float(cc["x"]), float(cc["y"]))
            cc_hp_v = float(cc["hp"])
            b_hp_r[0] = float(np.clip((cc_hp_v - 2500.0) / 2500.0, 0.0, 1.0)) if use_def_ratio else float(np.clip(cc_hp_v / 5000.0, 0.0, 1.0))
            b_uatk[0] = float(self.bldg_under_atk_map.get(cid, 0.0))
            b_mask[0] = True
            b_kind_code[0] = 1.0
        else:
            b_pos[0] = (hx, hy)
            b_hp_r[0] = 1.0
            b_mask[0] = True
            b_kind_code[0] = 1.0
        if e_mob_pos.shape[0] > 0:
            b_min_ed[0] = float(np.min(np.hypot(e_mob_pos[:, 0] - b_pos[0, 0], e_mob_pos[:, 1] - b_pos[0, 1])))
        if bldg_approach and cc is not None and cc.get("id") is not None:
            cc_app = bldg_approach.get(str(int(cc["id"])))
            if cc_app is not None:
                b_min_ed[0] = min(float(b_min_ed[0]), float(cc_app))

        # Exact 1:1 objective score matching `BatchMicroV7Sandbox._select_bldg_tokens_v7`:
        # `ua*100 + (1-hp_r)*40 + max(0, 20-ed)*2 + spec*25 + min(25, d_cc)*0.40 + oct_boost(+45)`
        bldgs_map = parsed.get("buildings") or {}
        skip_types = {"CommandCenter", "WallWood", "WallStone", "GateWood", "GateStone"}
        turret_types = {"Ballista", "ShockingTower", "Executor"}
        trap_types = {"TrapStakes", "TrapBlades"}
        # Unmanned vision towers (`RadarTower`, `LookoutTower`, `WatchTower*`) are NOT fragile colonist dwellings:
        # prevents a free neutral-joinable `RadarTower` discovered at r=20c (`BR16`) from getting `+45` civil octant
        # defense priority and yanking all 5 starting units into the outer zombie sea!
        vision_types = {"RadarTower", "LookoutTower", "WatchTowerWood", "WatchTowerStone"}
        # Tuple: [score, bx, by, hpr, ua, kcode, ed, is_civ, oct_id, oct_raw]
        cands: List[List[Any]] = []
        for btype, blist in bldgs_map.items():
            if btype in skip_types:
                continue
            mhp = _BLDG_MAX_HP.get(btype, 160.0)
            dhp = _BLDG_DEF_HP.get(btype, max(1.0, mhp * 0.25))
            d_floor = max(0.0, mhp - dhp)
            if btype in turret_types:
                kcode, is_spec, is_civ = 0.5, 1.0, False
            elif btype in trap_types:
                kcode, is_spec, is_civ = -1.0, 1.0, False
            elif btype in vision_types:
                kcode, is_spec, is_civ = 0.0, 0.0, False
            else:
                kcode, is_spec, is_civ = 0.0, 0.0, True
            for b in blist:
                bid = int(b["id"])
                bx, by = float(b["x"]), float(b["y"])
                bhp_v = float(b["hp"])
                hpr = float(np.clip((bhp_v - d_floor) / max(1.0, dhp), 0.0, 1.0)) if use_def_ratio else float(np.clip(bhp_v / mhp, 0.0, 1.0))
                ua = float(self.bldg_under_atk_map.get(bid, 0.0))
                d_cc = math.hypot(bx - hx, by - hy)
                ed = float(np.min(np.hypot(e_mob_pos[:, 0] - bx, e_mob_pos[:, 1] - by))) if e_mob_pos.shape[0] > 0 else 999.0
                if bldg_approach and is_civ:
                    app_d = bldg_approach.get(str(bid))
                    if app_d is not None:
                        ed = min(ed, float(app_d))
                score = ua * 100.0 + (1.0 - hpr) * 40.0 + max(0.0, 20.0 - ed) * 2.0 + is_spec * 25.0 + min(25.0, d_cc) * 0.40
                ang = math.atan2(by - hy, bx - hx)
                oct_id = int(math.floor(((ang + math.pi) / (2.0 * math.pi)) * 8.0)) % 8
                oct_raw = min(28.0, d_cc) * 1.2 + max(0.0, 20.0 - ed) * 0.5
                cands.append([score, bx, by, hpr, ua, kcode, ed, is_civ, oct_id, oct_raw, bid])

        # Merge Layer-1 recently placed buildings (`<= 8.0s`) not yet present in `parsed["buildings"]`
        if self._recent_placed_bldgs:
            t_cur_b = float(now_t) if now_t is not None else float(self.unit_last_step_t or 0.0)
            kept_rp: List[Tuple[str, float, float, float]] = []
            for st_rp, rx_rp, ry_rp, ts_rp in self._recent_placed_bldgs:
                if (t_cur_b - ts_rp) > 8.0 or (t_cur_b + 1.0) < ts_rp:
                    continue
                kept_rp.append((st_rp, rx_rp, ry_rp, ts_rp))
                if any(math.hypot(float(r[1]) - rx_rp, float(r[2]) - ry_rp) <= 1.5 for r in cands):
                    continue
                if st_rp in turret_types:
                    kc_r, is_sp_r, is_cv_r = 0.5, 1.0, False
                elif st_rp in vision_types:
                    kc_r, is_sp_r, is_cv_r = 0.0, 0.0, False
                else:
                    kc_r, is_sp_r, is_cv_r = 0.0, 0.0, True
                d_cc_r = math.hypot(rx_rp - hx, ry_rp - hy)
                ed_r = float(np.min(np.hypot(e_mob_pos[:, 0] - rx_rp, e_mob_pos[:, 1] - ry_rp))) if e_mob_pos.shape[0] > 0 else 999.0
                sc_r = max(0.0, 20.0 - ed_r) * 2.0 + is_sp_r * 25.0 + min(25.0, d_cc_r) * 0.40
                ang_r = math.atan2(ry_rp - hy, rx_rp - hx)
                oct_r = int(math.floor(((ang_r + math.pi) / (2.0 * math.pi)) * 8.0)) % 8
                oct_raw_r = min(28.0, d_cc_r) * 1.2 + max(0.0, 20.0 - ed_r) * 0.5
                cands.append([sc_r, rx_rp, ry_rp, 1.0, 0.0, kc_r, ed_r, is_cv_r, oct_r, oct_raw_r, -1])
            self._recent_placed_bldgs = kept_rp

        # 360-deg octant anti-blindness boost (+45.0 for the single outermost/most-exposed real civil building per octant!)
        oct_best_idx: Dict[int, int] = {}
        for idx_c, row in enumerate(cands):
            if not row[7]:
                continue
            oi = int(row[8])
            if oi not in oct_best_idx or float(row[9]) > float(cands[oct_best_idx[oi]][9]):
                oct_best_idx[oi] = idx_c
        for idx_b in oct_best_idx.values():
            cands[idx_b][0] = float(cands[idx_b][0]) + 45.0

        # Include visible crates within the 24c observation horizon (exact 1:1 with sandbox `ub_rel / 24.0` & S7 `r<=24c`)
        if raw_pickups:
            for pk in raw_pickups:
                px_k, py_k = float(pk[1]), float(pk[2])
                d_cc = math.hypot(px_k - hx, py_k - hy)
                if d_cc <= 24.0:
                    ed = float(np.min(np.hypot(e_mob_pos[:, 0] - px_k, e_mob_pos[:, 1] - py_k))) if e_mob_pos.shape[0] > 0 else 999.0
                    score = max(0.0, 20.0 - ed) * 2.0 + 25.0 + min(25.0, d_cc) * 0.40
                    cands.append([score, px_k, py_k, 1.0, 0.0, -0.5, ed, False, 0, 0.0, -1])

        b_ids_out = np.full(K_BLDG_V7, -1, dtype=np.int64)
        b_civ_out = np.zeros(K_BLDG_V7, dtype=bool)
        if cc is not None and cc.get("id") is not None:
            b_ids_out[0] = int(cc["id"])
        cands.sort(key=lambda r: float(r[0]), reverse=True)
        for sl, row in enumerate(cands[: K_BLDG_V7 - 1], start=1):
            b_pos[sl] = (float(row[1]), float(row[2]))
            b_hp_r[sl] = float(row[3])
            b_uatk[sl] = float(row[4])
            b_mask[sl] = True
            b_kind_code[sl] = float(row[5])
            b_min_ed[sl] = float(row[6])
            b_civ_out[sl] = bool(row[7])
            b_ids_out[sl] = int(row[10])

        self._last_v7_b_ids = b_ids_out
        self._last_v7_b_is_civ = b_civ_out
        self._last_v7_b_pos = b_pos.copy()
        self._last_v7_b_min_ed = b_min_ed.copy()
        self._last_v7_b_uatk = b_uatk.copy()
        self._last_v7_b_mask = b_mask.copy()
        return b_pos, b_hp_r, b_uatk, b_mask, b_kind_code, b_min_ed

    def _build_tensors_v7(
        self,
        all_units: List[Dict[str, Any]],
        enemies: List[Tuple[Any, ...]],
        parsed: Dict[str, Any],
        dt_s: float,
        now_t: float,
        raw_pickups: Optional[List[Any]] = None,
        explored32: Optional[Any] = None,
        sense_halo: Optional[Dict[str, Any]] = None,
        veteran_ids: Optional[set[int]] = None,
    ) -> Tuple[Dict[str, np.ndarray], np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
        """Exact 1:1 tensor builder for `MicroV7PolicyNet` (`50/51/52/55` self_feat, `[N, 16, 14]`, `[N, 8, 12]`, `[N, 16, 8]`)."""
        sf_dim = int(getattr(self, "self_feat_dim", SELF_FEAT_V7_DIM))
        use_6class = sf_dim >= 55
        vet_set = veteran_ids or set()
        n = len(all_units)
        u_pos = np.zeros((n, 2), dtype=np.float32)
        u_type = np.zeros(n, dtype=np.int64)
        u_is_vet = np.zeros(n, dtype=bool)
        u_hp_r = np.zeros(n, dtype=np.float32)
        u_prio = np.zeros(n, dtype=np.float32)
        u_noise = np.zeros(n, dtype=np.float32)
        u_windup_r = np.zeros(n, dtype=np.float32)
        u_cd_r = np.zeros(n, dtype=np.float32)
        u_moving_est = np.zeros(n, dtype=bool)
        u_range_arr = np.zeros(n, dtype=np.float32)
        u_act_arr = np.zeros(n, dtype=np.float32)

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
            ut_name = str(u["type"])
            ut = (_UNIT_TYPE_TO_IDX_V7 if use_6class else _UNIT_TYPE_TO_IDX).get(ut_name, 0)
            is_v = (uid in vet_set) or bool(u.get("isVeteran", False))
            ux, uy = float(u["x"]), float(u["y"])
            u_pos[i] = (ux, uy)
            u_type[i] = ut
            u_is_vet[i] = is_v
            spec = (_LIVE_UNIT_VET_SPECS.get(ut_name) if is_v else None) or _LIVE_UNIT_SPECS.get(ut_name)
            mhp = spec[0] if spec is not None else float(_F_SPECS[ut, 0])
            u_range_arr[i] = spec[1] if spec is not None else float((_F_VET_SPECS if is_v else _F_SPECS)[ut, 3])
            u_act_arr[i] = spec[2] if spec is not None else float(_F_SPECS[ut, 7])
            u_hp_r[i] = float(np.clip(float(u["hp"]) / max(1.0, mhp), 0.0, 1.0))
            u_prio[i] = float(self.unit_prio.get(uid, 0))
            prev_xy = self.unit_prev_pos.get(uid)
            if prev_xy is not None and dt_s > 0.05:
                u_moving_est[i] = (math.hypot(ux - prev_xy[0], uy - prev_xy[1]) / dt_s) > 0.65
            self.unit_prev_pos[uid] = (ux, uy)
            if "noise" in u and u["noise"] is not None:
                u_noise[i] = float(u["noise"])
            else:
                gx_u, gy_u = int(ux) >> 2, int(uy) >> 2
                u_noise[i] = float(
                    max(
                        self.macro_cell_activity.get((gx_u + dx_n, gy_u + dy_n), 0)
                        for dx_n in (-1, 0, 1)
                        for dy_n in (-1, 0, 1)
                    )
                )

        # Enemy tracking (100% fog-honest velocity on watched enemies only)
        m_e = len(enemies)
        if m_e > 0:
            e_pos = np.array([[float(e[0]), float(e[1])] for e in enemies], dtype=np.float32)
            e_zt = np.array([int(e[2]) for e in enemies], dtype=np.int32)
            e_type = np.array([_LIVE_ZT_TO_ETYPE_V3.get(int(e[2]), 0) for e in enemies], dtype=np.int64)
            e_wat = np.array([float(e[3]) for e in enemies], dtype=np.float32)
            e_hp_r = np.array([float(e[4]) if len(e) >= 5 else 1.0 for e in enemies], dtype=np.float32)
            e_ids = [int(e[5]) if len(e) >= 6 else -1 for e in enemies]
            e_tgt_ids = [int(e[6]) if (len(e) >= 7 and float(e[3]) > 0.5) else 0 for e in enemies]
            e_vel = np.zeros((m_e, 2), dtype=np.float32)
            if any(eid >= 0 for eid in e_ids):
                for ei_k, eid in enumerate(e_ids):
                    if eid < 0 or float(e_wat[ei_k]) <= 0.5:
                        continue
                    ex_k, ey_k = float(e_pos[ei_k, 0]), float(e_pos[ei_k, 1])
                    prev_tr = self._enemy_track.get(eid)
                    if prev_tr is not None and now_t > prev_tr[2]:
                        lx, ly, lt, ax, ay, at, vxe, vye = prev_tr
                        dt_inst = now_t - lt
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
                        dt_anc = now_t - at
                        if 0.50 <= dt_anc <= 2.5:
                            adx, ady = ex_k - ax, ey_k - ay
                            ad = math.hypot(adx, ady)
                            if 0.06 < ad <= 8.0:
                                avx = float(np.clip(adx / dt_anc, -5.5, 5.5))
                                avy = float(np.clip(ady / dt_anc, -5.5, 5.5))
                                if (avx * avx + avy * avy) > (vx_out * vx_out + vy_out * vy_out):
                                    vx_out, vy_out = avx, avy
                        if dt_anc >= 1.25 or dt_inst > 2.5:
                            ax, ay, at = (lx, ly, lt) if dt_inst <= 2.5 else (ex_k, ey_k, now_t)
                        e_vel[ei_k] = (vx_out, vy_out)
                        self._enemy_track[eid] = (ex_k, ey_k, now_t, ax, ay, at, vxe, vye)
                    elif prev_tr is not None and now_t == prev_tr[2]:
                        e_vel[ei_k] = (prev_tr[6], prev_tr[7])
                    else:
                        self._enemy_track[eid] = (ex_k, ey_k, now_t, ex_k, ey_k, now_t, 0.0, 0.0)
                if len(self._enemy_track) > 2048:
                    for k_s in [k for k, v in self._enemy_track.items() if (now_t - v[2]) > 8.0]:
                        self._enemy_track.pop(k_s, None)
            self.prev_enemies_xy = e_pos.copy()
        else:
            e_pos = np.zeros((0, 2), dtype=np.float32)
            e_zt = np.zeros(0, dtype=np.int32)
            e_type = np.zeros(0, dtype=np.int64)
            e_wat = np.zeros(0, dtype=np.float32)
            e_hp_r = np.zeros(0, dtype=np.float32)
            e_ids = []
            e_tgt_ids = []
            e_vel = np.zeros((0, 2), dtype=np.float32)
            self.prev_enemies_xy = None

        # Compute `e_min_b_d` and `e_awake` BEFORE `_select_top_buildings_v7` so building threat / `alert_pos` /
        # `b_tok[:, :, 6]` use ONLY active/imminent threats (exact 1:1 parity with `BatchMicroV7Sandbox.get_obs()`,
        # preventing static sleeping zombie walls at 8..15c from hijacking `alert_pos`!)
        cc_ref = parsed.get("cc")
        cc_x0 = float(cc_ref["x"]) if cc_ref is not None else float(self.home_xy[0])
        cc_y0 = float(cc_ref["y"]) if cc_ref is not None else float(self.home_xy[1])

        if m_e > 0:
            ue_delta = e_pos[None, :, :] - u_pos[:, None, :]
            ue_dist = np.linalg.norm(ue_delta, axis=-1)
            all_vb_pts: List[Tuple[float, float]] = [(cc_x0, cc_y0)]
            skip_vb = {"CommandCenter", "WallWood", "WallStone", "GateWood", "GateStone", "TrapStakes", "TrapBlades"}
            for bt_v, bl_v in (parsed.get("buildings") or {}).items():
                if bt_v in skip_vb:
                    continue
                for bv in bl_v:
                    all_vb_pts.append((float(bv["x"]), float(bv["y"])))
            for _st_rp, rx_rp, ry_rp, ts_rp in self._recent_placed_bldgs:
                if (now_t - ts_rp) <= 8.0 and (now_t + 1.0) >= ts_rp:
                    all_vb_pts.append((rx_rp, ry_rp))
            all_vb_arr = np.asarray(all_vb_pts, dtype=np.float32)
            full_be_d = np.linalg.norm(e_pos[None, :, :] - all_vb_arr[:, None, :], axis=-1)
            full_near_idx = np.argmin(full_be_d, axis=0)
            e_min_b_d = full_be_d[full_near_idx, np.arange(m_e)]
            near_b_xy_for_e = all_vb_arr[full_near_idx]

            e_near_u_idx = np.argmin(ue_dist, axis=0)
            e_min_u_d = ue_dist[e_near_u_idx, np.arange(m_e)]
            to_u_vec = u_pos[e_near_u_idx] - e_pos
            u_app_spd = (e_vel[:, 0] * to_u_vec[:, 0] + e_vel[:, 1] * to_u_vec[:, 1]) / np.maximum(0.5, e_min_u_d)
            e_spd = np.linalg.norm(e_vel, axis=-1)
            to_b_vec = near_b_xy_for_e - e_pos
            b_app_spd = (e_vel[:, 0] * to_b_vec[:, 0] + e_vel[:, 1] * to_b_vec[:, 1]) / np.maximum(0.5, e_min_b_d)
            e_is_wat = e_wat > 0.5
            e_aggro = _E_SPECS[e_type, 4]
            e_has_tgt_vis = e_is_wat & (np.array(e_tgt_ids, dtype=np.int64) > 0)
            # Honest TAB aggro detection: rely on exact native `targetEntityId > 0`, real Runner speed (`>=0.85`),
            # active inward approach inside `<=13.5c` of a building (`>=0.18 c/s`, catching 0.40 c/s Walkers even
            # up to ~60 deg off-axis / during EMA warmup while filtering stationary sleepers!) / `<=7.5c` of a unit
            # (`>=0.22 c/s`), damaged HP, or <=5.0c contact!
            e_awake = (
                e_has_tgt_vis
                | (e_is_wat & (e_spd >= 0.85))
                | (e_is_wat & (e_min_b_d <= 13.5) & (b_app_spd >= 0.18))
                | (e_is_wat & (e_min_u_d <= 7.5) & (u_app_spd >= 0.22))
                | (e_hp_r < 0.99)
                | (e_is_wat & (e_min_u_d <= 5.0))
                | (e_is_wat & (e_min_b_d <= 5.0))
            )
            e_awake = np.where(e_type == 7, e_hp_r < 0.99, e_awake)
            e_active_bldg_m = (e_type != 7) & (e_awake | (e_is_wat & (e_min_b_d <= 4.8)))
        else:
            ue_dist = np.zeros((n, 0), dtype=np.float32)
            e_min_b_d = np.zeros(0, dtype=np.float32)
            e_awake = np.zeros(0, dtype=bool)
            e_active_bldg_m = np.zeros(0, dtype=bool)

        sense_halo_d = sense_halo or {}
        bldg_approach_map = sense_halo_d.get("bldgApproach") or None
        unit_ac_map = sense_halo_d.get("unitAcousticCoeff") or None
        unit_ac_wakes_map = sense_halo_d.get("unitAcousticExpectedWakes") or None
        b_pos, b_hp_r, b_uatk, b_mask, b_kind_code, b_min_e_d = self._select_top_buildings_v7(
            parsed, e_pos[e_active_bldg_m], raw_pickups=raw_pickups, now_t=now_t, bldg_approach=bldg_approach_map
        )
        b_vuln_mask = b_mask & (b_kind_code > -0.25)

        if m_e > 0:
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
                    self._unit_v7_in_combat[uid] = self._unit_v7_in_combat.get(uid, 0.0) * 0.7
                elif bool(u_in_r[i]):
                    self._unit_v7_in_combat[uid] = 1.0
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
                    self._unit_v7_in_combat[uid] = self._unit_v7_in_combat.get(uid, 0.0) * 0.7
                self.unit_windup_est[uid] = cur_wu
                self.unit_cd_est[uid] = cur_cd
                u_windup_r[i] = float(np.clip(cur_wu / w_req, 0.0, 1.0))
                u_cd_r[i] = float(np.clip(cur_cd / c_req, 0.0, 1.0))
            for i, u in enumerate(all_units):
                if "noise" in u and u["noise"] is not None:
                    u_noise[i] = float(u["noise"])
                else:
                    gx_u, gy_u = int(u_pos[i, 0]) >> 2, int(u_pos[i, 1]) >> 2
                    u_noise[i] = float(
                        max(
                            self.macro_cell_activity.get((gx_u + dx_n, gy_u + dy_n), 0)
                            for dx_n in (-1, 0, 1)
                            for dy_n in (-1, 0, 1)
                        )
                    )
        else:
            for i, u in enumerate(all_units):
                uid = int(u["id"])
                u_sp = _LIVE_UNIT_SPECS.get(str(u["type"]))
                c_req = max(0.05, u_sp[4] if u_sp is not None else float(_F_SPECS[u_type[i], 6]))
                cur_cd = max(0.0, self.unit_cd_est.get(uid, 0.0) - max(0.25, min(1.5, dt_s)))
                self.unit_cd_est[uid] = cur_cd
                self.unit_windup_est[uid] = 0.0
                self._unit_v7_in_combat[uid] = self._unit_v7_in_combat.get(uid, 0.0) * 0.7
                u_cd_r[i] = float(np.clip(cur_cd / c_req, 0.0, 1.0))

        global_min_e_b = float(np.where(b_vuln_mask, b_min_e_d, 999.0).min())
        # Steeper pre-contact ramp inside 8.5c (exact 1:1 with `BatchMicroV7Sandbox.get_obs()`)!
        near_ramp_l = np.clip((8.5 - b_min_e_d) / 8.5, 0.0, 1.0) ** 2
        b_threat = np.where(
            b_vuln_mask,
            np.clip((16.0 - b_min_e_d) / 16.0, 0.0, 1.0) + 0.85 * near_ramp_l + b_uatk * 1.5,
            -1.0,
        )
        # Per-unit deconflicted obstacle-aware alert (`v10f`, exact 1:1 with `BatchMicroV7Sandbox.get_obs()`):
        # Compute real around-mountain path distance & heading via fast local BFS for threatened buildings so a
        # Ranger separated by a 6-cell mountain ridge (`DS22`) never looks artificially close or walks into rock!
        n_b_al = int(b_pos.shape[0])
        ub_d_al = np.linalg.norm(b_pos[None, :, :] - u_pos[:, None, :], axis=-1).astype(np.float32)  # [n, n_b_al]
        ub_d_eff = ub_d_al.copy()
        path_dirs_cache: Dict[int, Tuple[np.ndarray, np.ndarray, np.ndarray]] = {}
        if self.blocked_mask is not None:
            for bi_p in range(n_b_al):
                if bool(b_vuln_mask[bi_p]) and float(b_threat[bi_p]) > 0.05:
                    pd_b, pdir_b, pblk_b = self._compute_bldg_path_detour_live(b_pos[bi_p], u_pos)
                    ub_d_eff[:, bi_p] = pd_b
                    if bool(pblk_b.any()):
                        path_dirs_cache[bi_p] = (pd_b, pdir_b, pblk_b)
        if n > 1:
            eye_u_al = np.eye(n, dtype=bool)[:, :, None]
            closer_or_guard_j = (
                (ub_d_eff[None, :, :] < (ub_d_eff[:, None, :] - 0.75))
                | (ub_d_eff[None, :, :] <= 6.5)
            ) & (~eye_u_al)
            other_cov_ib = closer_or_guard_j.sum(axis=1).astype(np.float32)  # [n, n_b_al]
        else:
            other_cov_ib = np.zeros((n, n_b_al), dtype=np.float32)
        b_thr_exp = np.broadcast_to(b_threat[None, :], (n, n_b_al))
        eff_b_thr_u = np.where(
            b_thr_exp > 0.0,
            b_thr_exp / (1.0 + 1.15 * other_cov_ib) - 0.008 * ub_d_eff,
            b_thr_exp,
        )
        top_b_idx_u = np.argmax(eff_b_thr_u, axis=-1)  # [n]
        alert_pos_u = b_pos[top_b_idx_u]  # [n, 2]
        alert_urg_u = (np.clip(b_threat[top_b_idx_u], 0.0, 2.0) / 2.0).astype(np.float32)
        allies_near_alert_u = (
            np.linalg.norm(u_pos[None, :, :] - alert_pos_u[:, None, :], axis=-1) <= 8.5
        ).sum(axis=-1).astype(np.float32)
        self._last_v7_u_pos = u_pos.copy()
        self._last_v7_u_type = u_type.copy()
        self._last_v7_u_range = u_range_arr.copy()
        self._last_v7_u_cd_s = np.array([self.unit_cd_est.get(int(u["id"]), 0.0) for u in all_units], dtype=np.float32)

        # --- 1. Self Feat `[N, self_feat_dim]` (backward-compatible 50/51/52 or 55 with Lucifer/Titan/Veteran!) ---
        sf = np.zeros((n, sf_dim), dtype=np.float32)
        for i_ut in range(n):
            ut_i = int(u_type[i_ut])
            if ut_i < 4:
                sf[i_ut, ut_i] = 1.0
            elif sf_dim >= 55:
                if ut_i == 4:
                    sf[i_ut, 52] = 1.0
                elif ut_i == 5:
                    sf[i_ut, 53] = 1.0
        if sf_dim >= 55:
            sf[:, 54] = u_is_vet.astype(np.float32)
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
        watch_circles = self._build_watch_circles(u_pos, u_type, parsed=parsed)
        solid_b_obs = self._build_solid_bldg_obstacles(parsed=parsed)
        sf[:, 13:29] = self._compute_16ray_passability_live(
            u_pos, explored32=explored32, watch_circles=watch_circles, solid_b_obs=solid_b_obs
        )

        for i, u in enumerate(all_units):
            ug_t, ug_x, ug_y, ug_u = self._resolve_unit_goal(int(u["id"]))
            sf[i, 29 + ug_t] = 1.0
            rgx = ug_x - float(u_pos[i, 0])
            rgy = ug_y - float(u_pos[i, 1])
            sf[i, 33] = float(np.clip(rgx / 28.0, -1.5, 1.5))
            sf[i, 34] = float(np.clip(rgy / 28.0, -1.5, 1.5))
            sf[i, 35] = float(np.clip(math.hypot(rgx, rgy) / 28.0, 0.0, 1.5))
            sf[i, 36] = ug_u

        rel_al = (alert_pos_u - u_pos).astype(np.float32)
        if path_dirs_cache:
            for ui_a in range(n):
                bi_a = int(top_b_idx_u[ui_a])
                pc = path_dirs_cache.get(bi_a)
                if pc is not None and bool(pc[2][ui_a]):
                    rel_al[ui_a, 0] = float(pc[1][ui_a, 0]) * float(pc[0][ui_a])
                    rel_al[ui_a, 1] = float(pc[1][ui_a, 1]) * float(pc[0][ui_a])
        sf[:, 37] = np.clip(rel_al[:, 0] / 28.0, -1.5, 1.5)
        sf[:, 38] = np.clip(rel_al[:, 1] / 28.0, -1.5, 1.5)
        sf[:, 39] = alert_urg_u
        sf[:, 40] = np.clip(allies_near_alert_u / 6.0, 0.0, 2.0)
        self.init_unit_cnt = max(self.init_unit_cnt, float(n))
        sf[:, 41] = float(np.clip(float(n) / max(1.0, self.init_unit_cnt), 0.0, 1.0))
        mobile_aw_cnt = float((e_awake & (e_type != 7)).sum()) if m_e > 0 else 0.0
        sf[:, 42] = float(np.clip(mobile_aw_cnt / 30.0, 0.0, 1.5))
        sf[:, 43] = self.is_wave
        sf[:, 44] = self.noise_mul / 2.0
        sf[:, 45] = float(np.clip(global_min_e_b / 20.0, 0.0, 1.5))
        sf[:, 46] = float(self.wave_dir[0])
        sf[:, 47] = float(self.wave_dir[1])
        sf[:, 48] = float(self.wave_has_dir)
        sf[:, 49] = float(self.wave_countdown)
        if sf_dim >= 51:
            mobile_sleep_cnt = float(((~e_awake) & (e_type != 7)).sum()) if m_e > 0 else 0.0
            sf[:, 50] = float(np.clip(mobile_sleep_cnt / 35.0, 0.0, 1.5))
        if sf_dim >= 52:
            # Exact 1:1 MARGINAL acoustic "next-shot noise wake impact" matching `BatchMicroV7Sandbox.get_obs()`:
            # Computes true incremental wake delta `p_wake(u_noise + shot_act) - p_wake(u_noise)` so an existing
            # building-bite siren (`u_noise = 20..60`) NEVER falsely blames a silent Ranger's `+1` arrow for waking
            # 50 zombies and scaring defenders into holstered `MoveTo` retreats (`VO19 D10 / DS22 D07` root fix!).
            la_cur_l = u_noise
            la_next_l = u_noise + u_act_arr  # [N]
            exp_wakes_l = np.zeros(n, dtype=np.float32)
            if m_e > 0:
                e_slp_vis = ~e_awake  # e_awake already marks undamaged DoomVillage (type 7) as False (asleep)
                if bool(e_slp_vis.any()):
                    vis_mul_live = 1.10 if self.noise_mul >= 1.25 else 1.0
                    e_hear_r_l = _E_SPECS[e_type, 4] * vis_mul_live * 4.0
                    e_alpha_l = _E_SPECS[e_type, 5]
                    eff_nm_l = np.where(e_type == 7, 1.0, float(self.noise_mul)).astype(np.float32)
                    e_risk_w_l = np.where(
                        (e_type == 5) | (e_type == 7),
                        5.0,
                        np.where(e_type == 6, 0.0, np.where(e_type == 0, 1.0, 1.5)),
                    ).astype(np.float32)
                    in_hear_l = e_slp_vis[None, :] & (ue_dist <= e_hear_r_l[None, :])
                    d2_ue_l = np.maximum(1.0, ue_dist * ue_dist)
                    coef_l = (20.0 * e_alpha_l[None, :] * eff_nm_l[None, :]) / (100.0 * d2_ue_l)
                    p_cur_l = np.clip(la_cur_l[:, None] * coef_l, 0.0, 1.0)
                    p_next_l = np.clip(la_next_l[:, None] * coef_l, 0.0, 1.0)
                    dp_wake_l = np.maximum(0.0, p_next_l - p_cur_l)
                    exp_wakes_l += np.where(in_hear_l, dp_wake_l * e_risk_w_l[None, :], 0.0).sum(axis=-1).astype(np.float32)
            if unit_ac_wakes_map:
                # Exact C# per-zombie `[0,1]` clamped marginal expected wakes (`[normWakes, nestWakes]`) — zero Thanatos blowup!
                for ui_ac, u_ac in enumerate(all_units):
                    wk_pair = unit_ac_wakes_map.get(str(int(u_ac["id"])))
                    if wk_pair and len(wk_pair) >= 2:
                        exp_wakes_l[ui_ac] += float(wk_pair[0]) + float(wk_pair[1])
            elif unit_ac_map:
                nm_live = float(self.noise_mul)
                for ui_ac, u_ac in enumerate(all_units):
                    ac_pair = unit_ac_map.get(str(int(u_ac["id"])))
                    if ac_pair and len(ac_pair) >= 2:
                        amb_disc = 1.0 / (1.0 + float(la_cur_l[ui_ac]) / 20.0)
                        exp_wakes_l[ui_ac] += float(u_act_arr[ui_ac]) * amb_disc * (float(ac_pair[0]) * nm_live + float(ac_pair[1]))
            sf[:, 51] = np.clip(np.log1p(exp_wakes_l * 4.0) / 2.5, 0.0, 1.5).astype(np.float32)

        # --- 2. Hybrid Top-16 Enemy Tokens `[N, 16, 14]` ---
        e_tok = np.zeros((n, K_ENEMY, ENEMY_FEAT_V7_DIM), dtype=np.float32)
        e_mask = np.zeros((n, K_ENEMY), dtype=bool)
        top_enemy_xy = np.zeros((n, K_ENEMY, 2), dtype=np.float32)
        top_enemy_id = np.full((n, K_ENEMY), -1, dtype=np.int64)
        player_bldg_ids: set[int] = set()
        cc_o = parsed.get("cc")
        if cc_o is not None and cc_o.get("id") is not None:
            player_bldg_ids.add(int(cc_o["id"]))
        for bl_o in (parsed.get("buildings") or {}).values():
            for bo in bl_o:
                if bo.get("id") is not None:
                    player_bldg_ids.add(int(bo["id"]))

        if m_e > 0:
            mobile_aw = e_awake & (e_type != 7)
            base_thr_d = np.where(e_type != 7, e_min_b_d - np.where(mobile_aw, 4.0, 0.0), e_min_b_d + 25.0)
            thr_order = np.argsort(base_thr_d)
            allies_closer_all = (ue_dist[None, :, :] < (ue_dist[:, None, :] - 0.75)).sum(axis=1).astype(np.float32)
            for i in range(n):
                near_ord = np.argsort(ue_dist[i])
                sel_near = near_ord[: min(8, m_e)]
                used = set(sel_near.tolist())
                sel_haz: List[int] = []
                for ei in near_ord:
                    eii = int(ei)
                    if eii not in used and int(e_type[eii]) >= 5:
                        sel_haz.append(eii)
                        used.add(eii)
                        if len(sel_haz) >= 2:
                            break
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
                for k, ei in enumerate(sel_thr[:6]):
                    slots.append((8 + k, ei))
                tail_pool = list(sel_haz) + list(sel_thr[6:])
                for k, ei in enumerate(tail_pool[:2]):
                    slots.append((14 + k, ei))

                uid_self = int(all_units[i]["id"])
                for sl, ei in slots:
                    e_mask[i, sl] = True
                    ex, ey = float(e_pos[ei, 0]), float(e_pos[ei, 1])
                    top_enemy_xy[i, sl] = (ex, ey)
                    top_enemy_id[i, sl] = int(e_ids[ei]) if ei < len(e_ids) else -1
                    rx, ry = ex - float(u_pos[i, 0]), ey - float(u_pos[i, 1])
                    ed = float(ue_dist[i, ei])
                    et_i = int(e_type[ei])
                    e_tok[i, sl, 0] = float(np.clip(rx / 24.0, -1.5, 1.5))
                    e_tok[i, sl, 1] = float(np.clip(ry / 24.0, -1.5, 1.5))
                    e_tok[i, sl, 2] = float(np.clip(ed / 24.0, 0.0, 1.5))
                    e_tok[i, sl, 3] = float(et_i) / 7.0
                    e_tok[i, sl, 4] = float(e_hp_r[ei])
                    e_tok[i, sl, 5] = 1.0 if bool(e_awake[ei]) else 0.0
                    e_tok[i, sl, 6] = float(e_wat[ei])
                    e_tok[i, sl, 7] = float(_E_SPECS[et_i, 6]) / 10.0
                    e_tok[i, sl, 8] = float(np.clip(e_vel[ei, 0] / 5.0, -1.5, 1.5))
                    e_tok[i, sl, 9] = float(np.clip(e_vel[ei, 1] / 5.0, -1.5, 1.5))
                    e_tok[i, sl, 10] = float(np.clip(e_min_b_d[ei] / 20.0, 0.0, 1.5))
                    e_tok[i, sl, 11] = float(np.clip(allies_closer_all[i, ei] / 4.0, 0.0, 1.5))
                    tgt_e_id = int(e_tgt_ids[ei]) if ei < len(e_tgt_ids) else 0
                    if float(e_wat[ei]) > 0.5 and tgt_e_id > 0:
                        e_tok[i, sl, 12] = 1.0 if (tgt_e_id == uid_self) else 0.0
                        e_tok[i, sl, 13] = 1.0 if (tgt_e_id in player_bldg_ids) else 0.0

        # --- 3. Parallel-Coordination Ally Tokens `[N, 8, 12]` ---
        a_tok = np.zeros((n, K_ALLY, ALLY_FEAT_V7_DIM), dtype=np.float32)
        a_mask = np.zeros((n, K_ALLY), dtype=bool)
        if n > 1:
            uu_delta = u_pos[None, :, :] - u_pos[:, None, :]
            uu_dist = np.linalg.norm(uu_delta, axis=-1)
            np.fill_diagonal(uu_dist, 1e6)
            for i in range(n):
                k_a = min(K_ALLY, n - 1)
                a_ord = np.argsort(uu_dist[i])[:k_a]
                for sl, ai in enumerate(a_ord):
                    a_mask[i, sl] = True
                    aid = int(all_units[int(ai)]["id"])
                    ax, ay = float(u_pos[int(ai), 0]), float(u_pos[int(ai), 1])
                    tgt_a = self._unit_v7_cmd_target.get(aid, (ax, ay))
                    a_tok[i, sl, 0] = float(np.clip(uu_delta[i, ai, 0] / 24.0, -1.5, 1.5))
                    a_tok[i, sl, 1] = float(np.clip(uu_delta[i, ai, 1] / 24.0, -1.5, 1.5))
                    a_tok[i, sl, 2] = float(np.clip(uu_dist[i, ai] / 24.0, 0.0, 1.5))
                    a_tok[i, sl, 3] = float(u_type[ai]) / (float(NUM_UNIT_TYPES_V7 - 1) if use_6class else 3.0)
                    a_tok[i, sl, 4] = float(u_hp_r[ai])
                    a_tok[i, sl, 5] = float(u_prio[ai])
                    a_tok[i, sl, 6] = 1.0
                    a_tok[i, sl, 7] = float(np.clip(u_noise[ai] / 15.0, 0.0, 1.5))
                    a_tok[i, sl, 8] = float(np.clip((tgt_a[0] - ax) / 24.0, -1.5, 1.5))
                    a_tok[i, sl, 9] = float(np.clip((tgt_a[1] - ay) / 24.0, -1.5, 1.5))
                    a_tok[i, sl, 10] = float(self._unit_v7_cmd_kind.get(aid, 0)) / 3.0
                    a_tok[i, sl, 11] = float(self._unit_v7_in_combat.get(aid, 0.0))

        # --- 4. Pure Objective `K_BLDG_V7 = 16` Building Tokens `[N, 16, 8]` ---
        ub_rel = b_pos[None, :, :] - u_pos[:, None, :]
        ub_dist = np.linalg.norm(ub_rel, axis=-1)
        # Intent-aware parallel coverage: count alive allies physically within 7.5c OR heading to a target within 6.5c!
        u_tgt_xy = np.array(
            [self._unit_v7_cmd_target.get(int(u["id"]), (float(u["x"]), float(u["y"]))) for u in all_units],
            dtype=np.float32,
        ).reshape(n, 2)
        u_has_cmd = np.array([self._unit_v7_cmd_kind.get(int(u["id"]), 0) > 0 for u in all_units], dtype=bool)
        u_tgt_b_d = np.linalg.norm(b_pos[None, :, :] - u_tgt_xy[:, None, :], axis=-1)
        allies_guarding_b = ((ub_dist <= 7.5) | (u_has_cmd[:, None] & (u_tgt_b_d <= 6.5))).sum(axis=0).astype(np.float32)
        b_tok = np.zeros((n, K_BLDG_V7, BLDG_FEAT_V7_DIM), dtype=np.float32)
        b_tok[:, :, 0] = np.clip(ub_rel[:, :, 0] / 24.0, -1.5, 1.5)
        b_tok[:, :, 1] = np.clip(ub_rel[:, :, 1] / 24.0, -1.5, 1.5)
        b_tok[:, :, 2] = np.clip(ub_dist / 24.0, 0.0, 1.5)
        b_tok[:, :, 3] = b_hp_r[None, :]
        b_tok[:, :, 4] = b_uatk[None, :]
        b_tok[:, :, 5] = b_kind_code[None, :]
        b_tok[:, :, 6] = np.clip(b_min_e_d[None, :] / 20.0, 0.0, 1.5)
        b_tok[:, :, 7] = np.clip(allies_guarding_b[None, :] / 3.0, 0.0, 1.5)
        b_tok_mask = np.broadcast_to(b_mask[None, :], (n, K_BLDG_V7)).copy()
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
        self._last_top_enemy_id = top_enemy_id
        self._last_explored32 = explored32
        return feed, top_enemy_xy, e_pos, e_zt, e_wat, e_awake, e_min_b_d, e_type

    def _step_v7(
        self,
        all_units: List[Dict[str, Any]],
        enemies: List[Tuple[Any, ...]],
        parsed: Dict[str, Any],
        obs: Dict[str, Any],
        dt_s: float,
        t: float,
        any_bldg_hit: bool,
    ) -> Dict[str, int]:
        """Zero-Rule Micro v7 Parallel Forwarder (1 single batched ONNX call -> pure 1:1 native TAB atomic commands)."""
        raw_vet_ids = obs.get("veteranUnitIds") or []
        vet_id_set = {int(v) for v in raw_vet_ids if str(v).isdigit()}
        theme_live = str(obs.get("theme") or "").upper()
        speed_mul_live = 0.80 if (theme_live == "AL" or self.noise_mul <= 0.65) else 1.0
        feed, top_enemy_xy, e_arr, e_zt_arr, e_wat_arr, e_awake_arr, e_min_b_arr, e_type_arr = self._build_tensors_v7(
            all_units, enemies, parsed, dt_s, now_t=t,
            raw_pickups=(obs.get("pickups") or []),
            explored32=obs.get("explored32"),
            sense_halo=(obs.get("senseHalo") or None),
            veteran_ids=vet_id_set,
        )
        n_u = len(all_units)
        triage_logits_np: Optional[np.ndarray] = None
        if self.has_triage_head:
            eco_t = obs.get("economy") or {}
            gold_t = float(eco_t.get("gold", 0.0))
            wood_t = float(eco_t.get("wood", 0.0))
            has_saw_t = len((parsed.get("buildings") or {}).get("Sawmill") or []) > 0
            can_wall_econ_t = (gold_t >= 10.0) and (wood_t >= 3.0)
            wood_res_ok_t = has_saw_t or (wood_t >= 13.0)
            hx_t, hy_t = float(self.home_xy[0]), float(self.home_xy[1])
            e_any_mob_xy = e_arr[e_type_arr != 7] if e_arr.shape[0] > 0 else np.zeros((0, 2), dtype=np.float32)
            all_civ_xy: List[Tuple[float, float]] = []
            all_wall_xy: List[Tuple[float, float]] = []
            wall_types_t = {"WallWood", "WallStone", "GateWood", "GateStone"}
            skip_nc = {"CommandCenter", "WallWood", "WallStone", "GateWood", "GateStone", "Ballista", "ShockingTower", "Executor", "TrapStakes", "TrapBlades"}
            for bt_c, bl_c in (parsed.get("buildings") or {}).items():
                if bt_c in wall_types_t:
                    for bw_c in bl_c:
                        all_wall_xy.append((float(bw_c["x"]), float(bw_c["y"])))
                    continue
                if bt_c in skip_nc:
                    continue
                for bc in bl_c:
                    all_civ_xy.append((float(bc["x"]), float(bc["y"])))
            self._recent_triage_walls = [(wx_r, wy_r, wt_r) for (wx_r, wy_r, wt_r) in self._recent_triage_walls if (t - wt_r) <= 15.0 and (t + 1.0) >= wt_r]
            for wx_r, wy_r, _wt_r in self._recent_triage_walls:
                all_wall_xy.append((wx_r, wy_r))
            wall_xy_arr = np.asarray(all_wall_xy, dtype=np.float32) if all_wall_xy else np.zeros((0, 2), dtype=np.float32)
            act_b_mask_e = (e_type_arr != 7) & (e_awake_arr | ((e_wat_arr > 0.5) & (e_min_b_arr <= 4.8))) if e_arr.shape[0] > 0 else np.zeros(0, dtype=bool)
            act_e_xy_t = e_arr[act_b_mask_e] if e_arr.shape[0] > 0 else np.zeros((0, 2), dtype=np.float32)
            act_e_ty_t = e_type_arr[act_b_mask_e] if e_arr.shape[0] > 0 else np.zeros(0, dtype=np.int64)
            u_pos_tr = self._last_v7_u_pos
            u_spd_tr = np.maximum(1.5, _F_SPECS[self._last_v7_u_type, 2] * speed_mul_live) if u_pos_tr.shape[0] > 0 else np.zeros(0, dtype=np.float32)
            u_rng_tr = self._last_v7_u_range
            u_cd_tr = self._last_v7_u_cd_s

            ctx_dim_t = int(self.triage_ctx_dim)
            use_vanilla_triage = int(getattr(self, "self_feat_dim", SELF_FEAT_V7_DIM)) >= 55
            triage_ctx_np = np.zeros((K_BLDG_V7, ctx_dim_t), dtype=np.float32)
            triage_mask_np = np.zeros((K_BLDG_V7, 3), dtype=bool)
            triage_mask_np[:, 0] = True
            b_any_ed_arr = np.full(K_BLDG_V7, 999.0, dtype=np.float32)
            for sl_t in range(1, K_BLDG_V7):
                if (not bool(self._last_v7_b_mask[sl_t])) or (not bool(self._last_v7_b_is_civ[sl_t])):
                    continue
                bid_t = int(self._last_v7_b_ids[sl_t])
                bx_t, by_t = float(self._last_v7_b_pos[sl_t, 0]), float(self._last_v7_b_pos[sl_t, 1])
                act_ed_t = float(self._last_v7_b_min_ed[sl_t])
                ua_t = float(self._last_v7_b_uatk[sl_t])
                any_ed_t = float(np.min(np.hypot(e_any_mob_xy[:, 0] - bx_t, e_any_mob_xy[:, 1] - by_t))) if e_any_mob_xy.shape[0] > 0 else 999.0
                b_any_ed_arr[sl_t] = any_ed_t
                if wall_xy_arr.shape[0] > 0:
                    w_d_sl = float(np.min(np.hypot(wall_xy_arr[:, 0] - bx_t, wall_xy_arr[:, 1] - by_t)))
                else:
                    w_d_sl = 999.0
                has_wall_35_t = w_d_sl <= 3.5
                has_wall_32_t = w_d_sl <= 3.2
                # Exact 1:1 pure-physics intercept ETA margin (`zombie_eta - min_defender_eta`) / 5.0 (incl. AL 0.80x!)
                if act_ed_t <= 20.0 and act_e_xy_t.shape[0] > 0:
                    d_ae_sl = np.hypot(act_e_xy_t[:, 0] - bx_t, act_e_xy_t[:, 1] - by_t)
                    ei0_sl = int(np.argmin(d_ae_sl))
                    ex0_sl, ey0_sl = float(act_e_xy_t[ei0_sl, 0]), float(act_e_xy_t[ei0_sl, 1])
                    espd_sl = max(0.35, float(_E_SPECS[int(act_e_ty_t[ei0_sl]), 1]) * speed_mul_live)
                    z_eta_sl = max(0.0, act_ed_t - 1.2) / espd_sl
                    if u_pos_tr.shape[0] > 0:
                        du_e_sl = np.hypot(u_pos_tr[:, 0] - ex0_sl, u_pos_tr[:, 1] - ey0_sl)
                        u_eta_sl = np.maximum(0.0, du_e_sl - u_rng_tr) / u_spd_tr + u_cd_tr
                        min_def_eta_sl = float(np.min(u_eta_sl))
                    else:
                        min_def_eta_sl = 12.0
                    eta_margin_sl = float(np.clip((z_eta_sl - min_def_eta_sl) / 5.0, -1.5, 1.5))
                else:
                    eta_margin_sl = 1.5

                wall_cd_ok = (t - self._triage_wall_cd_t.get(bid_t, -1e9)) >= 15.0
                if use_vanilla_triage:
                    # Pure vanilla `Structure.HasNearEnemies(4.0)` legality (zero non-vanilla 8c / 3.2c / ua masks!)
                    if act_e_xy_t.shape[0] > 0:
                        d_ae_w = np.hypot(act_e_xy_t[:, 0] - bx_t, act_e_xy_t[:, 1] - by_t)
                        e0_w = act_e_xy_t[int(np.argmin(d_ae_w))]
                        vx_c, vy_c = float(e0_w[0]) - bx_t, float(e0_w[1]) - by_t
                    else:
                        vx_c, vy_c = bx_t - hx_t, by_t - hy_t
                    vn_c = max(1e-4, math.hypot(vx_c, vy_c))
                    cwx = float(np.clip(round(bx_t + (vx_c / vn_c) * WALL_WOOD_OFFSET_C), 2, self.n_cells - 3))
                    cwy = float(np.clip(round(by_t + (vy_c / vn_c) * WALL_WOOD_OFFSET_C), 2, self.n_cells - 3))
                    w_ed_c = float(np.min(np.hypot(e_any_mob_xy[:, 0] - cwx, e_any_mob_xy[:, 1] - cwy))) if e_any_mob_xy.shape[0] > 0 else 999.0
                    w_tile_ok = (wall_xy_arr.shape[0] == 0) or (float(np.min(np.hypot(wall_xy_arr[:, 0] - cwx, wall_xy_arr[:, 1] - cwy))) >= 0.95)
                    can_w_sl = can_wall_econ_t and wall_cd_ok and w_tile_ok and (w_ed_c >= HAS_NEAR_ENEMIES_R) and (bid_t > 0)
                    can_d_sl = (bid_t > 0) and (bid_t not in self.demolished_ids) and (any_ed_t >= HAS_NEAR_ENEMIES_R)
                else:
                    has_thr_8 = (act_ed_t <= 8.0) or (ua_t > 0.05)
                    can_w_sl = can_wall_econ_t and wall_cd_ok and (not has_wall_32_t) and has_thr_8 and (bid_t > 0)
                    can_d_sl = (bid_t > 0) and (bid_t not in self.demolished_ids) and (ua_t < 0.05) and (any_ed_t >= 4.8) and has_thr_8
                d_cc_t = math.hypot(bx_t - hx_t, by_t - hy_t)
                n_neigh_t = sum(1 for cx_n, cy_n in all_civ_xy if 0.25 < ((cx_n - bx_t) ** 2 + (cy_n - by_t) ** 2) <= 30.25)
                triage_ctx_np[sl_t, 0] = 1.0 if can_w_sl else 0.0
                triage_ctx_np[sl_t, 1] = 1.0 if can_d_sl else 0.0
                triage_ctx_np[sl_t, 2] = 1.0 if wood_res_ok_t else 0.0
                triage_ctx_np[sl_t, 3] = float(np.clip(d_cc_t / 28.0, 0.0, 1.5))
                triage_ctx_np[sl_t, 4] = float(np.clip(n_neigh_t / 4.0, 0.0, 1.5))
                if ctx_dim_t >= 6:
                    triage_ctx_np[sl_t, 5] = 1.0 if has_wall_35_t else 0.0
                if ctx_dim_t >= 7:
                    triage_ctx_np[sl_t, 6] = eta_margin_sl
                triage_mask_np[sl_t, 1] = can_w_sl
                triage_mask_np[sl_t, 2] = can_d_sl
            feed["bldg_triage_ctx"] = triage_ctx_np
            feed["bldg_triage_mask"] = triage_mask_np
            t0 = time.perf_counter()
            cmd_logits, move_dxdy, atk_dxdy, triage_logits_np = self.sess.run(
                ["cmd_logits", "move_dxdy", "atk_dxdy", "triage_logits"], feed
            )
            self.infer_ms_list.append((time.perf_counter() - t0) * 1000.0)
            # Execute at most 1 emergency WallWood & 1 legal Preemptive Demolish per tick!
            cc_o_t = parsed.get("cc")
            cc_id_t = int(cc_o_t["id"]) if (cc_o_t is not None and cc_o_t.get("id") is not None) else 0
            wall_sent = False
            dem_sent = False
            for sl_t in range(1, K_BLDG_V7):
                if not (bool(triage_mask_np[sl_t, 1]) or bool(triage_mask_np[sl_t, 2])):
                    continue
                t_cmd = int(np.argmax(triage_logits_np[sl_t]))
                bid_t = int(self._last_v7_b_ids[sl_t])
                bx_t, by_t = float(self._last_v7_b_pos[sl_t, 0]), float(self._last_v7_b_pos[sl_t, 1])
                if t_cmd == 1 and (not wall_sent) and bool(triage_mask_np[sl_t, 1]) and cc_id_t > 0:
                    if act_e_xy_t.shape[0] > 0:
                        d_ae_t = np.hypot(act_e_xy_t[:, 0] - bx_t, act_e_xy_t[:, 1] - by_t)
                        e0_t = act_e_xy_t[int(np.argmin(d_ae_t))]
                        vx_w, vy_w = float(e0_t[0]) - bx_t, float(e0_t[1]) - by_t
                    else:
                        vx_w, vy_w = bx_t - hx_t, by_t - hy_t
                    vn_w = max(1e-4, math.hypot(vx_w, vy_w))
                    wx_t = float(np.clip(round(bx_t + (vx_w / vn_w) * 1.8), 2, self.n_cells - 3))
                    wy_t = float(np.clip(round(by_t + (vy_w / vn_w) * 1.8), 2, self.n_cells - 3))
                    self.dispatch(
                        "place_building",
                        {"buildingType": "ZX.Entities.WallWood", "builderId": cc_id_t, "x": wx_t, "y": wy_t, "sizeW": 1, "sizeH": 1},
                    )
                    self._triage_wall_cd_t[bid_t] = t
                    self._recent_triage_walls.append((wx_t, wy_t, t))
                    self.neural_act_counts["TriageWall"] += 1
                    self.stats["cmds_dispatched"] += 1
                    wall_sent = True
                elif t_cmd == 2 and (not dem_sent) and bool(triage_mask_np[sl_t, 2]) and float(b_any_ed_arr[sl_t]) >= (HAS_NEAR_ENEMIES_R if use_vanilla_triage else 4.8):
                    self.dispatch("issue_command", {"type": 1, "commandName": "ZX.Commands.Destroy", "ids": [bid_t]})
                    self.demolished_ids.add(bid_t)
                    self._demolish_sent_t[bid_t] = t
                    self.active_pressure_points.append((bx_t, by_t, 1.5))
                    if len(self.active_pressure_points) > 12:
                        self.active_pressure_points = self.active_pressure_points[-12:]
                    self.neural_act_counts["TriageDemolish"] += 1
                    self.stats["emergency_demolishes"] += 1
                    self.stats["cmds_dispatched"] += 1
                    dem_sent = True
        else:
            t0 = time.perf_counter()
            cmd_logits, move_dxdy, atk_dxdy = self.sess.run(["cmd_logits", "move_dxdy", "atk_dxdy"], feed)
            self.infer_ms_list.append((time.perf_counter() - t0) * 1000.0)
        cmd_logits = np.array(cmd_logits, dtype=np.float32, copy=True)

        # 1:1 training-vs-live mask parity with `MicroV7PolicyNet.encode_flat`:
        # Mask ONLY invalid/unwatched `FocusEnemy` slots! NEVER mask `CMD_SET_STRONGEST`/`CMD_SET_NEAREST`
        # to `-1e9` before `argmax` — in `BatchMicroV7Sandbox` those commands are unmasked and share stationary
        # hold semantics (`moving=False`), so masking them post-hoc falsely redirects "hold still" votes into
        # `#2 = AttackMove` (the `VO19/DS22/FA21` Day-0 outward-march bug!).
        for idx_u in range(n_u):
            for sl_m in range(K_ENEMY):
                if (
                    (not bool(feed["enemy_mask"][idx_u, sl_m]))
                    or (float(feed["enemy_tokens"][idx_u, sl_m, 6]) <= 0.5)
                ):
                    cmd_logits[idx_u, CMD_FOCUS_ENEMY_0 + sl_m] = -1e9

        # Exact Hierarchical-6 MAP decoding (1:1 parity with `MicroV7PolicyNet.act_and_value(deterministic=True)`):
        # Sum the 16 FocusEnemy slot probabilities via `logsumexp(cmd_logits[:, 5:21])` before selecting the
        # semantic action class (`Stop/MoveTo/AttackMove/Strongest/Nearest/FocusEnemy`), then pick the top enemy
        # slot when `FocusEnemy` wins — eliminates flat-21 argmax dilution in crowded swarms (`+1.6% WR, -19% bL`)!
        foc_lg_np = cmd_logits[:, CMD_FOCUS_ENEMY_0:]
        has_foc_np = np.any(foc_lg_np > -500.0, axis=-1)
        foc_max_np = np.where(has_foc_np, np.max(foc_lg_np, axis=-1), 0.0)
        foc_sum_exp = np.where(
            has_foc_np,
            np.sum(np.exp(np.clip(foc_lg_np - foc_max_np[:, None], -60.0, 0.0)), axis=-1),
            1.0,
        )
        foc_lse_np = np.where(has_foc_np, foc_max_np + np.log(np.maximum(foc_sum_exp, 1e-30)), -1e9).astype(np.float32)
        cls_lg_np = np.concatenate([cmd_logits[:, :CMD_FOCUS_ENEMY_0], foc_lse_np[:, None]], axis=-1)
        cls_cmd_np = np.argmax(cls_lg_np, axis=-1)
        best_foc_np = np.argmax(foc_lg_np, axis=-1) + CMD_FOCUS_ENEMY_0
        cmds = np.where(cls_cmd_np == CMD_FOCUS_ENEMY_0, best_foc_np, cls_cmd_np)
        # Forensic observability only (zero behavior impact): keep last ONNX decision snapshot per unit for death traces
        _sf_d = feed["self_feat"]
        _et_d = feed["enemy_tokens"]
        _em_d = feed["enemy_mask"]
        for _di, _du in enumerate(all_units):
            _duid = int(_du["id"])
            _lg = cmd_logits[_di]
            _lmax = float(np.max(_lg))
            _pr = np.exp(np.clip(_lg - _lmax, -40.0, 0.0))
            _pr /= max(1e-9, float(np.sum(_pr)))
            _e0 = _et_d[_di, 0] if bool(_em_d[_di, 0]) else None
            self._unit_last_v7_diag[_duid] = {
                "t": round(t, 2),
                "cmd": int(cmds[_di]),
                "p": [round(float(_pr[0]), 2), round(float(_pr[1]), 2), round(float(_pr[2]), 2), round(float(_pr[5:].sum()), 2)],
                "hp_r": round(float(_sf_d[_di, 4]), 2),
                "wu_cd": [round(float(_sf_d[_di, 5]), 2), round(float(_sf_d[_di, 6]), 2)],
                "noise_wk": [round(float(_sf_d[_di, 12]), 2), round(float(_sf_d[_di, 51]), 2) if _sf_d.shape[1] >= 52 else 0.0],
                "rays_mean": round(float(np.mean(_sf_d[_di, 13:29])), 2),
                "al_urg": round(float(_sf_d[_di, 39]), 2),
                "aw_slp": [round(float(_sf_d[_di, 42] * 30.0), 1), round(float(_sf_d[_di, 50] * 35.0), 1) if _sf_d.shape[1] >= 51 else 0.0],
                "e0": [round(float(_e0[2] * 24.0), 2), round(float(_e0[3] * 7.0), 1), int(_e0[5] > 0.5), int(_e0[6] > 0.5), int(_e0[12] > 0.5), round(float(_e0[10] * 20.0), 1)] if _e0 is not None else None,
                "mv_d": [round(float(move_dxdy[_di, 0]), 1), round(float(move_dxdy[_di, 1]), 1)],
            }
        e_active_cand = ((e_type_arr != 7) & (e_awake_arr | (e_min_b_arr <= 3.2))) if e_arr.shape[0] > 0 else np.zeros(0, dtype=bool)
        self._update_defense_pressure_telemetry(
            all_units, cmds, e_arr, e_zt_arr, e_wat_arr, e_active_cand, e_min_b_arr, dt_s, is_v7=True
        )

        # Pure 1:1 native TAB atomic dispatch with 0.5-cell coordinate batching (NEVER coarsened to 3x3!)
        focus_batches: Dict[int, Tuple[float, float, List[int]]] = {}
        atk_batches: Dict[Tuple[int, int], Tuple[float, float, List[int]]] = {}
        mov_batches: Dict[Tuple[int, int], Tuple[float, float, List[int]]] = {}
        prio_strong_ids: List[int] = []
        prio_near_ids: List[int] = []
        stop_ids: List[int] = []
        top_eid = self._last_top_enemy_id
        self.retreating_ids.clear()

        for i, u in enumerate(all_units):
            uid = int(u["id"])
            if t < self.macro_busy_until.get(uid, 0.0) and (not any_bldg_hit):
                continue
            ux, uy = float(u["x"]), float(u["y"])
            cmd = int(cmds[i])

            if cmd == CMD_SET_STRONGEST:
                self.neural_act_counts["SetStrongest"] += 1
                self._unit_last_neural_act[uid] = "SetStrongest"
                if self.unit_prio.get(uid, 0) != 1 and (t - self.unit_prio_last_t.get(uid, -1e9)) >= 4.0:
                    prio_strong_ids.append(uid)
                    self.unit_prio[uid] = 1
                    self.unit_prio_last_t[uid] = t
                continue

            if cmd == CMD_SET_NEAREST:
                self.neural_act_counts["SetNearest"] += 1
                self._unit_last_neural_act[uid] = "SetNearest"
                if self.unit_prio.get(uid, 0) != 0 and (t - self.unit_prio_last_t.get(uid, -1e9)) >= 4.0:
                    prio_near_ids.append(uid)
                    self.unit_prio[uid] = 0
                    self.unit_prio_last_t[uid] = t
                continue

            if cmd == CMD_MOVE_TO:
                self.neural_act_counts["MoveTo"] += 1
                self._unit_last_neural_act[uid] = "MoveTo"
                tx = float(np.clip(ux + float(move_dxdy[i, 0]), 4.0, self.n_cells - 4.0))
                ty = float(np.clip(uy + float(move_dxdy[i, 1]), 4.0, self.n_cells - 4.0))
                self._unit_v7_cmd_kind[uid] = 1
                self._unit_v7_cmd_target[uid] = (tx, ty)
                self._unit_focus_tgt.pop(uid, None)
                if math.hypot(tx - ux, ty - uy) > 0.35:
                    self.move_mode_counts["MoveToPrecision"] += 1
                    if self._can_issue_unit_cmd(uid, "move", tx, ty, t, cooldown_s=0.35, goal_tol=0.9):
                        bk = (int(round(tx * 2.0)), int(round(ty * 2.0)))
                        if bk not in mov_batches:
                            mov_batches[bk] = (tx, ty, [uid])
                        else:
                            mov_batches[bk][2].append(uid)
                continue

            if cmd == CMD_ATTACK_MOVE:
                self.neural_act_counts["AttackMove"] += 1
                self._unit_last_neural_act[uid] = "AttackMove"
                tx = float(np.clip(ux + float(atk_dxdy[i, 0]), 4.0, self.n_cells - 4.0))
                ty = float(np.clip(uy + float(atk_dxdy[i, 1]), 4.0, self.n_cells - 4.0))
                self._unit_v7_cmd_kind[uid] = 2
                self._unit_v7_cmd_target[uid] = (tx, ty)
                self._unit_focus_tgt.pop(uid, None)
                self.move_mode_counts["AttackMovePrecision"] += 1
                # Pure engine-fidelity RPC dedup (ZERO strategy rules!):
                # Re-issuing `ZX.Commands.Attack` triggers `CBehaviour.ResetMemNodes()` in TAB, wiping a unit's
                # bow/gun windup animation! Avoid redundant resends when already executing `Attack` near the same
                # target, or while actively firing at a watched enemy inside weapon range!
                ut_n_a = str(u["type"])
                sp_a = _LIVE_UNIT_SPECS.get(ut_n_a)
                ur_a = sp_a[1] if sp_a is not None else float(_F_SPECS[_UNIT_TYPE_TO_IDX.get(ut_n_a, 0), 3])
                in_fire_rng_a = bool(
                    e_arr.shape[0] > 0
                    and np.any((e_wat_arr > 0.5) & (e_type_arr != 7) & (np.hypot(e_arr[:, 0] - ux, e_arr[:, 1] - uy) <= ur_a + 0.5))
                )
                atk_cd_s = 2.0 if in_fire_rng_a else 0.75
                atk_tol_c = 5.0 if in_fire_rng_a else 1.5
                if self._can_issue_unit_cmd(uid, "atk", tx, ty, t, cooldown_s=atk_cd_s, goal_tol=atk_tol_c):
                    bk = (int(round(tx * 2.0)), int(round(ty * 2.0)))
                    if bk not in atk_batches:
                        atk_batches[bk] = (tx, ty, [uid])
                    else:
                        atk_batches[bk][2].append(uid)
                continue

            if CMD_FOCUS_ENEMY_0 <= cmd < CMD_FOCUS_ENEMY_0 + K_ENEMY:
                self.neural_act_counts["FocusEnemy"] += 1
                self._unit_last_neural_act[uid] = "FocusEnemy"
                slot = cmd - CMD_FOCUS_ENEMY_0
                if not bool(feed["enemy_mask"][i, slot]):
                    continue
                tx, ty = float(top_enemy_xy[i, slot, 0]), float(top_enemy_xy[i, slot, 1])
                eid_tgt = int(top_eid[i, slot]) if (i < top_eid.shape[0] and slot < top_eid.shape[1]) else -1
                self._unit_v7_cmd_kind[uid] = 3
                self._unit_v7_cmd_target[uid] = (tx, ty)
                if eid_tgt > 0:
                    prev_g = self.unit_last_goal.get(uid)
                    if (
                        self._unit_focus_tgt.get(uid) == eid_tgt
                        and prev_g is not None
                        and prev_g[0] == "focus"
                        and (t - self.unit_last_cmd_t.get(uid, -1e9)) < 4.0
                    ):
                        self.move_mode_counts["FocusDedupSkip"] += 1
                        continue
                    self._unit_focus_tgt[uid] = eid_tgt
                    self.move_mode_counts["FocusEntityLock"] += 1
                    if eid_tgt not in focus_batches:
                        focus_batches[eid_tgt] = (tx, ty, [uid])
                    else:
                        focus_batches[eid_tgt][2].append(uid)
                else:
                    if self._can_issue_unit_cmd(uid, "atk", tx, ty, t, cooldown_s=0.50, goal_tol=1.5):
                        bk = (int(round(tx * 2.0)), int(round(ty * 2.0)))
                        if bk not in atk_batches:
                            atk_batches[bk] = (tx, ty, [uid])
                        else:
                            atk_batches[bk][2].append(uid)
                continue

            # CMD_STOP (0): emit native Stop once on transition from move/atk/focus -> zero windup cancel!
            self.neural_act_counts["StopHold"] += 1
            self._unit_last_neural_act[uid] = "StopHold"
            self._unit_v7_cmd_kind[uid] = 0
            self._unit_v7_cmd_target[uid] = (ux, uy)
            prev_g = self.unit_last_goal.get(uid)
            if prev_g is not None and prev_g[0] in ("move", "atk", "focus"):
                self._unit_focus_tgt.pop(uid, None)
                stop_ids.append(uid)
                self._record_unit_cmds([uid], "hold", ux, uy, t)

        if prio_strong_ids:
            self.dispatch("issue_command", {"type": 1, "commandName": "ZX.Commands.SetTargetPriorityStrongest", "ids": prio_strong_ids})
            self.stats["cmds_dispatched"] += 1
        if prio_near_ids:
            self.dispatch("issue_command", {"type": 1, "commandName": "ZX.Commands.SetTargetPriorityNearest", "ids": prio_near_ids})
            self.stats["cmds_dispatched"] += 1
        if stop_ids:
            self.dispatch("issue_command", {"type": 1, "commandName": "ZX.Commands.Stop", "ids": stop_ids})
            self.stats["cmds_dispatched"] += 1
        for tx, ty, uids in mov_batches.values():
            self.dispatch("move_units", {"ids": uids, "x": round(tx, 2), "y": round(ty, 2)})
            self._record_unit_cmds(uids, "move", tx, ty, t)
            self.stats["cmds_dispatched"] += 1
        for eid_tgt, (tx, ty, uids) in focus_batches.items():
            self.dispatch(
                "issue_command",
                {
                    "type": 1,
                    "commandName": "ZX.Commands.Attack",
                    "ids": uids,
                    "targetEntityId": str(int(eid_tgt)),
                    "x": round(tx, 2),
                    "y": round(ty, 2),
                },
            )
            self._record_unit_cmds(uids, "focus", tx, ty, t)
            self.stats["parallel_intercept_cmds"] += 1
            self.stats["cmds_dispatched"] += 1
        for tx, ty, uids in atk_batches.values():
            self.dispatch(
                "issue_command",
                {"type": 2, "commandName": "ZX.Commands.Attack", "ids": uids, "x": round(tx, 2), "y": round(ty, 2)},
            )
            self._record_unit_cmds(uids, "atk", tx, ty, t)
            self.stats["parallel_intercept_cmds"] += 1
            self.stats["cmds_dispatched"] += 1

        active_groups = len(focus_batches) + len(mov_batches) + len(atk_batches)
        if active_groups >= 2:
            self.stats["multi_front_simultaneous_ticks"] += 1
        if active_groups > self.peak_active_groups:
            self.peak_active_groups = active_groups
        import os as _os_tr
        trace_path = _os_tr.environ.get("TAB_MICRO_TRACE_PATH", "").strip()
        if trace_path and (t - float(getattr(self, "_last_micro_trace_t", -1e9))) >= 2.0:
            self._last_micro_trace_t = float(t)
            try:
                import json as _json_tr
                u_rows = []
                for _ti, _tu in enumerate(all_units[:12]):
                    _tuid = int(_tu["id"])
                    _tdiag = self._unit_last_v7_diag.get(_tuid) or {}
                    u_rows.append({
                        "t": str(_tu.get("type", ""))[:3],
                        "xy": [round(float(_tu["x"]), 1), round(float(_tu["y"]), 1)],
                        "hp": round(float(_tu.get("hp", 0.0)), 0),
                        "act": self._unit_last_neural_act.get(_tuid, ""),
                        "tgt": [round(float(v), 1) for v in self._unit_v7_cmd_target.get(_tuid, (0.0, 0.0))],
                        "nk": _tdiag.get("noise_wk"),
                        "aw": _tdiag.get("aw_slp"),
                        "urg": _tdiag.get("al_urg"),
                        "e0": _tdiag.get("e0"),
                    })
                rec = {
                    "t": round(float(t), 1),
                    "day": int(obs.get("colonyDay", 0)),
                    "hr": int(obs.get("colonyHour", 0)),
                    "n_e_vis": int(len(enemies)),
                    "n_e_aw": int(e_awake_arr.sum()) if e_arr.shape[0] > 0 else 0,
                    "n_e_slp": int((~e_awake_arr).sum()) if e_arr.shape[0] > 0 else 0,
                    "units": u_rows,
                }
                with open(trace_path, "a", encoding="utf-8") as _tf:
                    _tf.write(_json_tr.dumps(rec) + "\n")
            except Exception:
                pass
        return {
            "groups": active_groups,
            "clusters": len(focus_batches) + len(atk_batches),
            "retreating": 0,
            "guards": len(all_units),
        }

    def _update_defense_pressure_telemetry(
        self,
        all_units: List[Dict[str, Any]],
        acts: np.ndarray,
        e_arr: np.ndarray,
        e_zt_arr: np.ndarray,
        e_wat_arr: np.ndarray,
        e_active_cand: np.ndarray,
        e_min_b_arr: np.ndarray,
        dt_s: float,
        is_v7: bool = False,
    ) -> None:
        """Updates fog-honest pre-breach tactical pressure EMAs for Macro (`G[66..67], C[20]`) & Placement (`Ch30`)."""
        dt_c = float(np.clip(dt_s, 0.05, 4.0))
        dec_fast = 0.5 ** (dt_c / 10.0)
        dec_slow = 0.5 ** (dt_c / 22.0)
        self.frontline_pressure_ema *= dec_fast
        self.attrition_pressure_ema *= dec_slow
        self.choke_pressure_ema *= dec_fast
        self.active_pressure_points.clear()

        n_u = len(all_units)
        btk_lut = (1.0, 1.5, 1.8, 6.0, 3.0, 3.0, 65.0, 150.0, 0.0)
        # 1) Active near-building enemy BTK & per-chokepoint active combat pressure (`<= 16c`)
        near_bldg_btk = 0.0
        if e_arr.shape[0] > 0:
            act_wat_m = e_active_cand & (e_wat_arr > 0.5)
            if bool(act_wat_m.any()):
                idxs = np.flatnonzero(act_wat_m)
                for ei in idxs:
                    ex_p, ey_p = float(e_arr[ei, 0]), float(e_arr[ei, 1])
                    zt_p = int(e_zt_arr[ei]) if 0 <= int(e_zt_arr[ei]) < len(btk_lut) else 1
                    w_btk = float(btk_lut[zt_p])
                    mb_d = float(e_min_b_arr[ei])
                    if mb_d <= 11.5:
                        near_bldg_btk += w_btk * (1.35 if mb_d <= 6.0 else 1.0)
                    if mb_d <= 18.0:
                        self.active_pressure_points.append((ex_p, ey_p, w_btk * (1.4 if zt_p >= 1 else 0.9)))
                if self.chk_static.shape[0] > 0:
                    ax_e = e_arr[idxs, 0][:, None]
                    ay_e = e_arr[idxs, 1][:, None]
                    w_vec = np.array(
                        [btk_lut[int(e_zt_arr[ei])] if 0 <= int(e_zt_arr[ei]) < len(btk_lut) else 1.5 for ei in idxs],
                        dtype=np.float32,
                    )[:, None]
                    d2_c = (ax_e - self.chk_static[None, :, 1]) ** 2 + (ay_e - self.chk_static[None, :, 2]) ** 2
                    c_btk = np.where(d2_c <= 256.0, w_vec, 0.0).sum(axis=0)
                    c_inst = np.tanh(c_btk / 9.0).astype(np.float32) * self.chk_valid.astype(np.float32)
                    self.choke_pressure_ema = np.maximum(self.choke_pressure_ema, c_inst)

        # 2) Unit kiting/retreat ratio + wounded/casualty attrition strain
        kiting_cnt = 0
        wounded_cnt = 0
        home_fp_est = 3.0
        for i, u in enumerate(all_units):
            ut_n = str(u.get("type", "Ranger"))
            spec = _LIVE_UNIT_SPECS.get(ut_n)
            max_hp = float(spec[0]) if spec is not None else 60.0
            home_fp_est += 1.3 if ut_n == "Ranger" else (2.3 if ut_n == "SoldierRegular" else (3.2 if ut_n == "Sniper" else 14.0))
            hp_r = float(u.get("hp", max_hp)) / max(1.0, max_hp)
            if hp_r < 0.78 or int(u["id"]) in self.retreating_ids:
                wounded_cnt += 1
            a_i = int(acts[i]) if i < len(acts) else 0
            is_kite_act = (a_i == CMD_MOVE_TO) if is_v7 else (ACT_MOVE_0 <= a_i < ACT_MOVE_0 + 8)
            if is_kite_act and e_arr.shape[0] > 0:
                ux_p, uy_p = float(u["x"]), float(u["y"])
                if float(np.min((e_arr[:, 0] - ux_p) ** 2 + (e_arr[:, 1] - uy_p) ** 2)) <= 64.0:
                    kiting_cnt += 1
                    self.active_pressure_points.append((ux_p, uy_p, 2.0))

        kite_frac = float(kiting_cnt) / float(max(1, n_u))
        btk_load = near_bldg_btk / max(3.0, home_fp_est * 1.25)
        inst_fl = float(np.clip(max(kite_frac * 1.15, btk_load), 0.0, 1.0))
        self.frontline_pressure_ema = max(self.frontline_pressure_ema, inst_fl)

        cur_deaths = len(self.unit_deaths)
        new_deaths = max(0, cur_deaths - self._prev_death_cnt_p)
        self._prev_death_cnt_p = cur_deaths
        wound_frac = float(wounded_cnt) / float(max(1, n_u))
        inst_attr = float(np.clip(wound_frac * 1.15 + 0.45 * float(new_deaths), 0.0, 1.0))
        self.attrition_pressure_ema = max(self.attrition_pressure_ema, inst_attr)

    def get_defense_pressure_snapshot(self) -> Dict[str, Any]:
        return {
            "frontline_pressure": float(np.clip(self.frontline_pressure_ema, 0.0, 1.0)),
            "attrition_pressure": float(np.clip(self.attrition_pressure_ema, 0.0, 1.0)),
            "choke_pressure": np.clip(self.choke_pressure_ema, 0.0, 1.0).copy(),
            "pressure_points": list(self.active_pressure_points),
        }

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
