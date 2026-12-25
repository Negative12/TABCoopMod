"""Live Real-Game ONNX AI Player Driver (Zero-Interference Vanilla Survival Match).

Connects over loopback TCP to TABCoopMod's in-process `ControlServer`, extracts the
exact region-chokepoint topology via `topology_preprocess.py`, constructs fog-honest
state tensors matching `BatchVanillaCoopEnv`, runs single-thread CPU ONNX Runtime
inference (`ai_trainer/models/tab_teammate_vanilla.onnx`), and translates the model's
macro actions + spatial pointers into genuine native `TheyAreBillions.exe` commands
(Build, Upgrade, Research, Train, Attack-Move, Wall-Line, Mayor Selection) with zero
cheats and zero black-fog peeking.
"""

from __future__ import annotations

import argparse
from collections import Counter
import json
import math
from pathlib import Path
import socket
import sys
import time
from typing import Any, Dict, List, Optional, Tuple
import numpy as np
import onnxruntime as ort

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from tab_ai_prep.live_neural_micro import NeuralTacticalMicro
from tab_ai_prep.live_placement_controller import NeuralPlacementController, find_anchored_wall_line
from tab_ai_prep.live_tactical_micro import UnlimitedTacticalMicro
from tab_ai_prep.natural_chokes import compute_region_expansion_geometry_np
from tab_ai_prep.micro_sandbox import (
    GOAL_CLEAR_PUSH,
    GOAL_GARRISON_CHOKE,
    GOAL_PATROL_DEFEND,
    GOAL_RETREAT_SILENCE,
)
from tab_ai_prep.map_schema import (
    OBJ_GOLD,
    OBJ_IRON,
    OBJ_STONE,
    OBJ_TREE,
    TERRAIN_GRASS,
    VANILLA_THEMES,
    read_tabmap_bin,
)
from tab_ai_prep.placement_sandbox import LIVE_TYPE_TO_CAT
from tab_ai_prep.spatial_preprocess import compute_cc_res_needs_tesla, compute_map_static_32
from tab_ai_prep.surrogate_env import (
    ACT_BUILD_FOOD,
    ACT_BUILD_IRON,
    ACT_BUILD_MILITARY_PROD,
    ACT_BUILD_OIL,
    ACT_BUILD_POWER,
    ACT_BUILD_STONE,
    ACT_BUILD_TECH_FACILITY,
    ACT_BUILD_VISION_TOWER,
    ACT_BUILD_WOOD,
    ACT_CLEAR_REGION,
    ACT_CONTRIBUTE_WONDER,
    ACT_DISPATCH_SQUAD_TO_ALLY,
    ACT_EXPAND_HOUSING,
    ACT_EXPAND_TESLA,
    ACT_FORTIFY_CHOKEPOINT,
    ACT_GARRISON_CHOKEPOINT,
    ACT_PAUSE_FACILITY,
    ACT_RESEARCH_COOP_TECH,
    ACT_RESEARCH_DEFENSE_TECH,
    ACT_RESEARCH_ECON_TECH,
    ACT_RESEARCH_UNIT_TECH,
    ACT_RESUME_FACILITY,
    ACT_RETREAT_SILENCE,
    ACT_SCOUT_FRONTIER,
    ACT_SELECT_MAYOR_LEFT,
    ACT_SELECT_MAYOR_RIGHT,
    ACT_TRAIN_HEAVY_AOE,
    ACT_TRAIN_RANGER,
    ACT_TRAIN_SNIPER,
    ACT_TRAIN_SOLDIER,
    ACT_TRANSFER_SURPLUS_TO_ALLY,
    ACT_WAIT_SAVE_GOLD,
    ACTION_NAMES,
    CHOKE_FEAT_DIM,
    GLOBAL_FEAT_DIM,
    MAP_GRID_CHANNELS,
    MAP_GRID_RES,
    NUM_MACRO_ACTIONS,
    NUM_POINTER_TARGETS,
    REGION_FEAT_DIM,
)
from tab_ai_prep.topology_preprocess import (
    MAX_CHOKEPOINTS,
    MAX_REGIONS,
    ExtractedMapGraph,
    extract_map_graph,
)

ECON_TECH_ORDER = [
    "ZX.Commands.TechFarms",
    "ZX.Commands.TechWoodHouse",
    "ZX.Commands.TechMarket",
    "ZX.Commands.TechStoneWorkshop",
    "ZX.Commands.TechWareHouse",
    "ZX.Commands.TechBank",
    "ZX.Commands.TechPowerPlant",
    "ZX.Commands.TechStoneHouse",
    "ZX.Commands.TechFoundry",
    "ZX.Commands.TechOilPlatform",
]
DEF_TECH_ORDER = [
    "ZX.Commands.TechBallista",
    "ZX.Commands.TechStoneWall",
    "ZX.Commands.TechShockingTower",
    "ZX.Commands.TechExecutor",
    "ZX.Commands.TechRadarTower",
]
UNIT_TECH_ORDER = [
    "ZX.Commands.TechSniper",
    "ZX.Commands.TechAdvancedUnitCenter",
    "ZX.Commands.TechThanatos",
]

ZOMBIE_BTK_W = np.array([1.0, 1.6, 1.8, 6.0, 3.0, 3.0], dtype=np.float32)


class ControlClient:
    def __init__(self, host: str = "127.0.0.1", port: int = 27901) -> None:
        self.host = host
        self.port = port
        self._req_id = 0
        self._sock: Optional[socket.socket] = None
        self._rx_buf = bytearray()

    def _close_sock(self) -> None:
        if self._sock is not None:
            try:
                self._sock.close()
            except Exception:
                pass
            self._sock = None
        self._rx_buf.clear()

    def _ensure_sock(self, timeout: float) -> socket.socket:
        if self._sock is None:
            sock = socket.create_connection((self.host, self.port), timeout=timeout)
            try:
                sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            except Exception:
                pass
            self._sock = sock
            self._rx_buf.clear()
        self._sock.settimeout(timeout)
        return self._sock

    def call(self, tool: str, args: Optional[Dict[str, Any]] = None, timeout: float = 20.0) -> Dict[str, Any]:
        self._req_id += 1
        payload = (json.dumps({"id": self._req_id, "tool": tool, "args": args or {}}, separators=(",", ":")) + "\n").encode("utf-8")
        last_err: Optional[Exception] = None
        for attempt in range(2):
            try:
                sock = self._ensure_sock(timeout)
                sock.sendall(payload)
                while b"\n" not in self._rx_buf:
                    data = sock.recv(65536)
                    if not data:
                        raise ConnectionResetError("ControlServer closed persistent connection")
                    self._rx_buf.extend(data)
                nl_idx = self._rx_buf.index(b"\n")
                line_bytes = bytes(self._rx_buf[:nl_idx])
                del self._rx_buf[: nl_idx + 1]
                raw = line_bytes.decode("utf-8", errors="replace").strip()
                if not raw:
                    raise RuntimeError(f"Empty response from ControlServer for tool '{tool}'")
                resp = json.loads(raw)
                if not resp.get("ok", False):
                    raise RuntimeError(f"ControlServer '{tool}' error: {resp.get('error')}")
                return resp.get("result") or {}
            except (OSError, ConnectionError) as ex:
                last_err = ex
                self._close_sock()
                if attempt == 0:
                    continue
                raise
        raise RuntimeError(f"ControlClient.call('{tool}') failed: {last_err}")

    def try_call(self, tool: str, args: Optional[Dict[str, Any]] = None, timeout: float = 12.0) -> Optional[Dict[str, Any]]:
        try:
            return self.call(tool, args=args, timeout=timeout)
        except Exception:
            return None


def _nearest_region(x: float, y: float, cents: np.ndarray, valid: np.ndarray) -> int:
    d2 = (cents[:, 0] - x) ** 2 + (cents[:, 1] - y) ** 2
    d2 = np.where(valid, d2, 1e12)
    return int(np.argmin(d2))


def _cur_colony_hours(obs: Dict[str, Any]) -> float:
    """Exact vanilla colony hours (ZXLevelState divides GameTimeInt by 1.4f -> 3,500 ms/hour, 84,000 ms/day)."""
    if obs.get("colonyHours") is not None:
        return float(obs["colonyHours"])
    return float(obs.get("gameTimeMs", 0)) / 3500.0


class LiveOnnxAiController:
    def __init__(
        self,
        client: ControlClient,
        onnx_path: Path,
        graph: ExtractedMapGraph,
        wave_hours: List[float],
        n_cells: int,
        shot_dir: Path,
        sim_speed: float = 4.0,
        deterministic: bool = False,
        map_objects: Optional[np.ndarray] = None,
        map_terrain: Optional[np.ndarray] = None,
        map_snap: Optional[Any] = None,
        placement_onnx_path: Optional[Path] = None,
        fused_onnx_path: Optional[Path] = None,
        micro_onnx_path: Optional[Path] = None,
        blueprint: Optional[Any] = None,
        record_video_path: Optional[Path] = None,
        no_shots: bool = False,
    ) -> None:
        self.record_video_path = record_video_path
        self.no_shots = bool(no_shots)
        self.client = client
        self.graph = graph
        self.wave_hours = sorted(wave_hours)
        self.n_cells = int(n_cells)
        self.shot_dir = shot_dir
        self.sim_speed = float(sim_speed)
        self.deterministic = bool(deterministic)
        self.map_objects = map_objects  # Queried STRICTLY on live explored cells (`exp32 > 0`) for Tesla direction!
        self.map_terrain = map_terrain  # Queried STRICTLY on live explored cells (`exp32 > 0`) for Farm meadow expansion!

        so = ort.SessionOptions()
        so.intra_op_num_threads = 1
        so.inter_op_num_threads = 1
        if fused_onnx_path is not None and Path(fused_onnx_path).exists():
            self.is_fused = True
            self._macro_onnx_stem = Path(fused_onnx_path).stem.lower()
            self.ort_sess = ort.InferenceSession(str(fused_onnx_path), sess_options=so, providers=["CPUExecutionProvider"])
        else:
            self.is_fused = False
            self._macro_onnx_stem = Path(onnx_path).stem.lower()
            self.ort_sess = ort.InferenceSession(str(onnx_path), sess_options=so, providers=["CPUExecutionProvider"])
        # v20+ models normalize unbundled `unit_tech` (`0..3`) by `/ 3.0`; legacy v12..v19 models used `/ 2.0`!
        self._v20_unit_tech_norm: bool = any(tag in self._macro_onnx_stem for tag in ("v20", "v21", "v22", "v23", "v24", "v25"))
        # v23+ models use continuous 32x32 real-zombie-position `reg_safe_frac` in `R[:, :, 0]` & free multi-squad `R[:, :, 2]`!
        self._v23_mode: bool = any(tag in self._macro_onnx_stem for tag in ("v23", "v24", "v25"))

        self.home_reg = int(max(0, graph.cc_regions[0]))
        self.home_xy = (float(graph.cc_coords[0, 0]), float(graph.cc_coords[0, 1]))
        self.theme_id = int(round(float(graph.meta[0])))
        spec = VANILLA_THEMES.get(self.theme_id, VANILLA_THEMES[1])
        self.noise_mul = float(spec.noise_sensitivity_mul)
        self.energy_mul = float(spec.energy_need_mul)
        raw_pop = float(graph.meta[6])
        self.pop_scale = (raw_pop / 100.0) if raw_pop > 10.0 else raw_pop
        self.days_to_win = max(20.0, float(graph.meta[5]))
        self.max_hours = self.days_to_win * 24.0

        # Precompute region adjacency, pairwise distances & 32x32 coarse cell -> region lookup
        self.reg_valid = graph.region_valid.astype(bool)
        self.chk_valid = graph.choke_valid.astype(bool)
        self.reg_cent = graph.region_centroids.astype(np.float32)
        self.chk_edges = graph.choke_edges.astype(np.int64)
        self.chk_static = graph.choke_static.astype(np.float32)
        diff_r = self.reg_cent[:, None, :] - self.reg_cent[None, :, :]
        self.reg_dist_sq = np.maximum(16.0, (diff_r * diff_r).sum(axis=-1)).astype(np.float32)
        self.reg_noi_ema = np.zeros(MAX_REGIONS, dtype=np.float32)
        self._last_noi_h: float = 0.0

        self.reg_adj = np.zeros((MAX_REGIONS, MAX_REGIONS), dtype=bool)
        for c in range(MAX_CHOKEPOINTS):
            if self.chk_valid[c]:
                u, v = int(self.chk_edges[c, 0]), int(self.chk_edges[c, 1])
                if 0 <= u < MAX_REGIONS and 0 <= v < MAX_REGIONS:
                    self.reg_adj[u, v] = True
                    self.reg_adj[v, u] = True

        self.cell32_reg = np.zeros((32, 32), dtype=np.int32)
        for gy in range(32):
            wy = (gy + 0.5) * self.n_cells / 32.0
            for gx in range(32):
                wx = (gx + 0.5) * self.n_cells / 32.0
                self.cell32_reg[gy, gx] = _nearest_region(wx, wy, self.reg_cent, self.reg_valid)

        # Persistent live tactical tracking
        self.picked_mayors: set[str] = set()
        self.last_mayor_time: float = 0.0
        self.active_clear_reg: int = -1
        self.active_clear_squads: Dict[int, Dict[str, Any]] = {}  # v23 multi-front independent clearing squads (up to 6)
        self.garrisoned_chk: int = -1
        self.last_scout_reg: int = -1
        self.last_scout_h: float = -10.0
        self.last_garrison_h: float = -10.0
        self.last_clear_order_h: float = -10.0
        self.last_wall_chk_h: Dict[int, float] = {}
        self._unlocked_turret_tier: int = 0
        self.last_macro_h: float = -10.0
        self.failed_act_cooldown_h: Dict[int, float] = {}
        self.region_spot_empty: Dict[Tuple[int, int], Tuple[int, float, int]] = {}
        self.hunter_fish_saturated: Dict[int, Tuple[int, float, int]] = {}
        self._retreat_until_h: float = -100.0
        self._prev_wave_active: bool = False
        self._prev_n_en_teslas: int = 0
        self._tesla_bridge_pend_h: Dict[int, float] = {}
        self._last_place_rejected_by_safety: bool = False
        self._last_housing_unaffordable: bool = False
        self._mayor_open_since_wall: Optional[float] = None
        self._mayor_stuck_warned: bool = False
        self.scout_cursor: int = 0
        self.rng = np.random.default_rng(20261216)
        self._last_parsed: Optional[Dict[str, Any]] = None
        self._last_obs: Optional[Dict[str, Any]] = None
        self._last_macro_ort_in: Optional[Dict[str, np.ndarray]] = None
        grid_ch = 23
        self.expected_global_dim = GLOBAL_FEAT_DIM
        self.expected_region_dim = REGION_FEAT_DIM
        self.expected_choke_dim = CHOKE_FEAT_DIM
        self.expected_num_actions = NUM_MACRO_ACTIONS
        self.expects_map_grid = False
        for inp in self.ort_sess.get_inputs():
            if inp.name == "local_grid" and len(inp.shape) >= 2 and isinstance(inp.shape[1], int):
                grid_ch = int(inp.shape[1])
            elif inp.name == "global_feat" and len(inp.shape) >= 2 and isinstance(inp.shape[1], int):
                self.expected_global_dim = int(inp.shape[1])
            elif inp.name == "region_feat" and len(inp.shape) >= 3 and isinstance(inp.shape[2], int):
                self.expected_region_dim = int(inp.shape[2])
            elif inp.name == "choke_feat" and len(inp.shape) >= 3 and isinstance(inp.shape[2], int):
                self.expected_choke_dim = int(inp.shape[2])
            elif inp.name == "action_mask" and len(inp.shape) >= 2 and isinstance(inp.shape[1], int):
                self.expected_num_actions = int(inp.shape[1])
            elif inp.name == "map_grid":
                self.expects_map_grid = True
        if map_snap is not None:
            self.map_static_32: Optional[np.ndarray] = compute_map_static_32(map_snap, res=MAP_GRID_RES).astype(np.float32) * (1.0 / 255.0)
            self.cc_res_needs_tesla = compute_cc_res_needs_tesla(map_snap, self.home_xy[0], self.home_xy[1])
        else:
            self.map_static_32 = None
            self.cc_res_needs_tesla = np.array([False, False, True], dtype=bool)
        _gl = np.arange(MAP_GRID_RES, dtype=np.float32) + 0.5
        _gy, _gx = np.meshgrid(_gl, _gl, indexing="ij")
        _hx32 = self.home_xy[0] * (float(MAP_GRID_RES) / max(1.0, float(self.n_cells)))
        _hy32 = self.home_xy[1] * (float(MAP_GRID_RES) / max(1.0, float(self.n_cells)))
        self._g32_cc_beacon = np.exp(-(((_gx - _hx32) ** 2 + (_gy - _hy32) ** 2) / 4.5)).astype(np.float32)
        self._dummy_grid48 = np.zeros((1, grid_ch, 48, 48), dtype=np.float32)
        self._dummy_cond42 = np.zeros((1, 42), dtype=np.float32)
        self._dummy_legal48 = np.ones((1, 48, 48), dtype=bool)
        self._last_hrs_to_wave: float = 240.0
        self._last_wave_active: bool = False
        self._recent_breach_alert: float = 0.0
        self._last_breach_h: float = 0.0
        self._prev_damage_alerts: int = 0
        self._prev_cc_hp: float = 5000.0
        self._prev_house_total: float = 0.0
        self._last_wave_ang: Optional[float] = None
        self._last_wave_all_dir: bool = False
        self._last_minimap_skull_xy: Optional[Tuple[float, float]] = None
        self._last_tower_gar_h: float = -100.0
        self._paused_bldg_ids: Dict[int, Dict[str, Any]] = {}
        self._last_pause_toggle_h: float = -100.0
        self._last_tech_start_h: float = -100.0
        self._last_retreat_h: float = -100.0
        self._train_rr_idx: int = 0
        self._hit_burst_cap: bool = False
        self._last_enabled_bldg_cnt: int = 0
        self._last_tech_done_cnt: int = 0
        self._last_train_q_obs: int = 0
        self.tent_placements: List[List[int]] = []
        self.tesla_dists: List[List[float]] = []
        self.blueprint: Optional[Any] = blueprint
        from tab_ai_prep.oracle_blueprint import summarize_blueprint_for_regions
        self.bp_glob, self.bp_reg = summarize_blueprint_for_regions(blueprint, self.reg_cent, self.reg_valid)
        if self.is_fused:
            self.placer: Optional[NeuralPlacementController] = NeuralPlacementController(
                onnx_path=fused_onnx_path, fused_session=self.ort_sess
            )
        elif placement_onnx_path is not None and Path(placement_onnx_path).exists():
            self.placer = NeuralPlacementController(placement_onnx_path)
        else:
            self.placer = None
        if self.placer is not None and self.blueprint is not None:
            self.placer.set_blueprint(self.blueprint)

        # Standalone unlimited dynamic task-group micro (neural ONNX v2 when provided, else rule-based)
        if micro_onnx_path is not None and Path(micro_onnx_path).exists():
            self.micro: UnlimitedTacticalMicro = NeuralTacticalMicro(
                onnx_path=micro_onnx_path,
                home_xy=self.home_xy,
                home_reg=self.home_reg,
                n_cells=self.n_cells,
                chk_valid=self.chk_valid,
                chk_edges=self.chk_edges,
                chk_static=self.chk_static,
                dispatch_fn=lambda tool, a: self.client.try_call(tool, a, timeout=4.0),
                map_terrain=map_terrain,
                map_objects=map_objects,
                noise_mul=self.noise_mul,
            )
            print(f"[LiveAI] Neural Tactical Micro ACTIVE -> {Path(micro_onnx_path).name} (noise_mul={self.noise_mul:.2f})", flush=True)
        else:
            self.micro = UnlimitedTacticalMicro(
                home_xy=self.home_xy,
                home_reg=self.home_reg,
                n_cells=self.n_cells,
                chk_valid=self.chk_valid,
                chk_edges=self.chk_edges,
                chk_static=self.chk_static,
                dispatch_fn=lambda tool, a: self.client.try_call(tool, a, timeout=4.0),
            )

        # Telemetry
        self.action_counts: Counter[str] = Counter()
        self.exec_success: Counter[str] = Counter()
        self.exec_fail: Counter[str] = Counter()
        self.infer_ms_list: List[float] = []
        self.timeline: List[Dict[str, Any]] = []
        self.decision_log: List[str] = []
        self.peak_colonists: int = 0
        self.peak_army: Dict[str, int] = {"Ranger": 0, "Soldier": 0, "Sniper": 0, "Heavy": 0}
        self.techs_researched: List[str] = []
        self.mayors_selected: List[str] = []
        self.shots_taken: List[str] = []

    def _parse_entities(self, obs: Dict[str, Any]) -> Dict[str, Any]:
        ents = obs.get("playerEntities") or []
        cc = None
        units: Dict[str, List[Dict[str, Any]]] = {"Ranger": [], "Soldier": [], "Sniper": [], "Heavy": []}
        buildings: Dict[str, List[Dict[str, Any]]] = {}
        reg_houses = np.zeros(MAX_REGIONS, dtype=np.float32)
        reg_tents = np.zeros(MAX_REGIONS, dtype=np.float32)
        reg_cots = np.zeros(MAX_REGIONS, dtype=np.float32)
        reg_wood_b = np.zeros(MAX_REGIONS, dtype=np.float32)
        reg_food_b = np.zeros(MAX_REGIONS, dtype=np.float32)
        reg_stone_b = np.zeros(MAX_REGIONS, dtype=np.float32)
        reg_iron_b = np.zeros(MAX_REGIONS, dtype=np.float32)
        reg_oil_b = np.zeros(MAX_REGIONS, dtype=np.float32)
        reg_has_bldg = np.zeros(MAX_REGIONS, dtype=bool)
        chk_wall_tier = np.zeros(MAX_CHOKEPOINTS, dtype=np.float32)
        chk_wall_hp = np.zeros(MAX_CHOKEPOINTS, dtype=np.float32)
        chk_wall_max_hp = np.zeros(MAX_CHOKEPOINTS, dtype=np.float32)
        chk_stone_walls = np.zeros(MAX_CHOKEPOINTS, dtype=np.int32)
        chk_sng_dps = np.zeros(MAX_CHOKEPOINTS, dtype=np.float32)
        chk_aoe_dps = np.zeros(MAX_CHOKEPOINTS, dtype=np.float32)
        chk_trap_hp = np.zeros(MAX_CHOKEPOINTS, dtype=np.float32)
        chk_wt_cnt = np.zeros(MAX_CHOKEPOINTS, dtype=np.float32)

        for row in ents:
            eid = int(row[0])
            tn = str(row[1])
            x, y = float(row[2]), float(row[3])
            hp = int(row[4])
            enabled = bool(row[5])
            item = {"id": eid, "type": tn, "x": x, "y": y, "hp": hp, "enabled": enabled}
            if len(row) >= 7 and row[6] is not None:
                item["noise"] = float(row[6])

            if tn == "CommandCenter":
                cc = item
            if tn == "Ranger":
                units["Ranger"].append(item)
                continue
            if tn == "SoldierRegular":
                units["Soldier"].append(item)
                continue
            if tn == "Sniper":
                units["Sniper"].append(item)
                continue
            if tn in ("Lucifer", "Thanatos", "Titan"):
                units["Heavy"].append(item)
                continue

            buildings.setdefault(tn, []).append(item)
            r = _nearest_region(x, y, self.reg_cent, self.reg_valid)
            reg_has_bldg[r] = True
            if tn == "TentHouse":
                reg_houses[r] += 1.0
                reg_tents[r] += 1.0
            elif tn == "CottageHouse":
                reg_houses[r] += 1.0
                reg_cots[r] += 1.0
            elif tn == "StoneHouse":
                reg_houses[r] += 1.0
            elif tn == "Sawmill":
                reg_wood_b[r] += 1.0
            elif tn in ("HunterCottage", "FishermanCottage", "Farm", "AdvancedFarm"):
                reg_food_b[r] += 1.0
            elif tn in ("Quarry", "AdvancedQuarry"):
                # Classify exact mineral vein under this Quarry from static terrain (`OBJ_STONE=4`, `OBJ_IRON=5`, `OBJ_GOLD=3`)
                if self.map_objects is not None:
                    qx = int(np.clip(round(x), 0, self.n_cells - 1))
                    qy = int(np.clip(round(y), 0, self.n_cells - 1))
                    sub_q = self.map_objects[max(0, qy - 3) : min(self.n_cells, qy + 4), max(0, qx - 3) : min(self.n_cells, qx + 4)]
                    n_st = int((sub_q == OBJ_STONE).sum())
                    n_ir = int((sub_q == OBJ_IRON).sum())
                    n_gd = int((sub_q == OBJ_GOLD).sum())
                    if n_ir > 0 and n_ir >= n_st and n_ir >= n_gd:
                        reg_iron_b[r] += 1.0
                    elif n_st > 0 and n_st >= n_gd:
                        reg_stone_b[r] += 1.0
                    elif n_gd > 0:
                        pass  # Gold Quarry does not consume Stone/Iron capacity
                    else:
                        reg_stone_b[r] += 0.5
                        reg_iron_b[r] += 0.5
                else:
                    reg_stone_b[r] += 0.5
                    reg_iron_b[r] += 0.5
            elif tn == "OilPlatform":
                reg_oil_b[r] += 1.0
            elif tn in (
                "WallWood", "WallStone", "GateWood", "GateStone",
                "Ballista", "ShockingTower", "Executor",
                "WatchTowerWood", "WatchTowerStone", "TrapStakes", "TrapBlades",
            ):
                d2 = (self.chk_static[:, 1] - x) ** 2 + (self.chk_static[:, 2] - y) ** 2
                d2 = np.where(self.chk_valid, d2, 1e12)
                ci = int(np.argmin(d2))
                max_d2 = 484.0 if tn in ("WatchTowerWood", "WatchTowerStone", "Ballista", "ShockingTower", "Executor") else 196.0
                if d2[ci] <= max_d2:
                    if tn == "WallWood":
                        chk_wall_tier[ci] = max(chk_wall_tier[ci], 1.0)
                        chk_wall_hp[ci] += float(max(0, hp))
                        chk_wall_max_hp[ci] += 400.0
                    elif tn == "GateWood":
                        chk_wall_tier[ci] = max(chk_wall_tier[ci], 1.0)
                        chk_wall_hp[ci] += float(max(0, hp))
                        chk_wall_max_hp[ci] += 600.0
                    elif tn == "WallStone":
                        chk_stone_walls[ci] += 1
                        span_w = max(2.0, float(self.chk_static[ci, 0]))
                        chk_wall_tier[ci] = max(chk_wall_tier[ci], 3.0 if chk_stone_walls[ci] >= span_w * 1.6 else 2.0)
                        chk_wall_hp[ci] += float(max(0, hp))
                        chk_wall_max_hp[ci] += 1000.0
                    elif tn == "GateStone":
                        chk_stone_walls[ci] += 3
                        span_w = max(2.0, float(self.chk_static[ci, 0]))
                        chk_wall_tier[ci] = max(chk_wall_tier[ci], 3.0 if chk_stone_walls[ci] >= span_w * 1.6 else 2.0)
                        chk_wall_hp[ci] += float(max(0, hp))
                        chk_wall_max_hp[ci] += 1500.0
                    elif tn == "WatchTowerWood":
                        chk_wt_cnt[ci] += 1.0
                    elif tn == "WatchTowerStone":
                        chk_wt_cnt[ci] += 1.0
                    elif tn in ("TrapStakes", "TrapBlades"):
                        chk_trap_hp[ci] += float(max(0, hp))
                    elif tn == "Ballista":
                        chk_sng_dps[ci] += 5.32
                        chk_aoe_dps[ci] += 4.48
                    elif tn == "ShockingTower":
                        chk_aoe_dps[ci] += 33.6
                        chk_sng_dps[ci] += 0.84
                    elif tn == "Executor":
                        chk_aoe_dps[ci] += 28.0
                        chk_sng_dps[ci] += 7.0

        return {
            "cc": cc,
            "units": units,
            "buildings": buildings,
            "reg_houses": reg_houses,
            "reg_tents": reg_tents,
            "reg_cots": reg_cots,
            "reg_wood_b": reg_wood_b,
            "reg_food_b": reg_food_b,
            "reg_stone_b": reg_stone_b,
            "reg_iron_b": reg_iron_b,
            "reg_oil_b": reg_oil_b,
            "reg_has_bldg": reg_has_bldg,
            "chk_wall_tier": chk_wall_tier,
            "chk_wall_hp": chk_wall_hp,
            "chk_wall_max_hp": chk_wall_max_hp,
            "chk_sng_dps": chk_sng_dps,
            "chk_aoe_dps": chk_aoe_dps,
            "chk_trap_hp": chk_trap_hp,
            "chk_wt_cnt": chk_wt_cnt,
        }

    def _nearest_reg(self, x: float, y: float) -> int:
        return _nearest_region(x, y, self.reg_cent, self.reg_valid)

    def build_onnx_inputs(self, obs: Dict[str, Any], parsed: Dict[str, Any]) -> Dict[str, np.ndarray]:
        eco = obs["economy"]
        cur_hours = _cur_colony_hours(obs)
        progress = float(np.clip(cur_hours / max(1.0, self.max_hours), 0.0, 1.0))

        # Coarse 32x32 fog/energy/noise aggregation onto the 36 regions
        exp32 = np.asarray(obs["explored32"], dtype=np.float32).reshape(32, 32) / 100.0
        eng32 = np.asarray(obs["energy32"], dtype=np.float32).reshape(32, 32) / 100.0
        noi32 = np.asarray(obs["noise32"], dtype=np.float32).reshape(32, 32)

        reg_exp = np.zeros(MAX_REGIONS, dtype=np.float32)
        reg_eng = np.zeros(MAX_REGIONS, dtype=np.float32)
        reg_noi = np.zeros(MAX_REGIONS, dtype=np.float32)
        for r in range(MAX_REGIONS):
            if not self.reg_valid[r]:
                continue
            m = self.cell32_reg == r
            if np.any(m):
                reg_exp[r] = float(exp32[m].mean())
                reg_eng[r] = float(eng32[m].mean())
                reg_noi[r] = float(noi32[m].max())

        # Exact 1:1 parity with `surrogate_env.py` `reg_power_cov`:
        # CC provides 0.45 coverage in home_reg; each completed EnergyWoodTower in region r adds +0.45
        # (pending adds +0.45 to eff_cov so the model sees 1 Tesla -> 0.90, 2 Teslas -> 1.00 cleanly!)
        b_dict_pre = parsed["buildings"]
        tesla_built_r = np.zeros(MAX_REGIONS, dtype=np.float32)
        tesla_pend_r = np.zeros(MAX_REGIONS, dtype=np.float32)
        for tw in (b_dict_pre.get("EnergyWoodTower") or []):
            tr = _nearest_region(tw["x"], tw["y"], self.reg_cent, self.reg_valid)
            if tw["enabled"]:
                tesla_built_r[tr] += 1.0
            else:
                tesla_pend_r[tr] += 1.0
        # Credit in-flight bridging Teslas targeting region `r` (even if placed near `home_reg` border)
        # for their exact 8.0h build duration so `Expand_TeslaGrid(t=r)` never double-spams before the bridge finishes!
        cur_h_cov = _cur_colony_hours(obs)
        for br_r, br_until in list(self._tesla_bridge_pend_h.items()):
            if cur_h_cov < br_until and 0 <= br_r < MAX_REGIONS:
                tesla_pend_r[br_r] = max(float(tesla_pend_r[br_r]), 1.0)
            else:
                self._tesla_bridge_pend_h.pop(br_r, None)
        reg_cov = np.clip(0.45 * tesla_built_r, 0.0, 1.0)
        if parsed["cc"] is not None:
            reg_cov[self.home_reg] = min(1.0, 0.45 + 0.45 * tesla_built_r[self.home_reg])
        reg_cov = np.maximum(reg_cov, np.where(reg_eng >= 0.06, np.clip(reg_eng * 3.0, 0.35, 1.0), 0.0))
        eff_cov = np.clip(reg_cov + 0.45 * tesla_pend_r, 0.0, 1.0)
        n_en_teslas = int(tesla_built_r.sum())
        if n_en_teslas > self._prev_n_en_teslas:
            self._prev_n_en_teslas = n_en_teslas
            self.last_wall_chk_h.clear()

        # Fog-honest live visible/explored enemies per region
        reg_z = np.zeros((MAX_REGIONS, 6), dtype=np.float32)
        reg_mut = np.zeros(MAX_REGIONS, dtype=np.float32)
        reg_gnt = np.zeros(MAX_REGIONS, dtype=np.float32)
        reg_doom = np.zeros(MAX_REGIONS, dtype=np.float32)
        for erow in (obs.get("visibleEnemies") or []):
            zt, ex, ey = int(erow[0]), float(erow[1]), float(erow[2])
            r = _nearest_region(ex, ey, self.reg_cent, self.reg_valid)
            if 0 <= zt < 6:
                reg_z[r, zt] += 1.0
            elif zt == 6:
                reg_mut[r] += 1.0
            elif zt == 7:
                reg_gnt[r] += 1.0
            elif zt == 8:
                reg_doom[r] += 60.0

        z_sum = reg_z.sum(axis=1) + reg_mut + reg_gnt
        reg_ctrl = np.zeros(MAX_REGIONS, dtype=bool)
        reg_ctrl[self.home_reg] = True
        for r in range(MAX_REGIONS):
            if r != self.home_reg and self.reg_valid[r] and reg_exp[r] >= 0.65 and (reg_eng[r] >= 0.12 or parsed["reg_has_bldg"][r]) and z_sum[r] < 4.0:
                reg_ctrl[r] = True

        # v23 Real-Zombie-Position 32x32 Progressive Safe Frontier (exact 1:1 counterpart of `SpatialZombieSimulator.compute_progressive_safe_grid`!)
        z_grid_32 = np.zeros((MAP_GRID_RES, MAP_GRID_RES), dtype=np.float32)
        scale32 = float(MAP_GRID_RES) / max(1.0, float(self.n_cells))
        for erow in (obs.get("visibleEnemies") or []):
            zt = int(erow[0])
            gx_z = int(np.clip(float(erow[1]) * scale32, 0, MAP_GRID_RES - 1))
            gy_z = int(np.clip(float(erow[2]) * scale32, 0, MAP_GRID_RES - 1))
            w_z = 45.0 if zt == 8 else (65.0 if zt == 6 else (150.0 if zt == 7 else float(ZOMBIE_BTK_W[min(max(zt, 0), 5)])))
            z_grid_32[gy_z, gx_z] += w_z

        if self.n_cells >= 384:
            z_clear_32 = z_grid_32 < 1.5
        else:
            z_pad = np.pad(z_grid_32, 1, mode="constant", constant_values=0.0)
            z_nb_max = np.maximum.reduce([
                z_pad[0:32, 0:32], z_pad[0:32, 1:33], z_pad[0:32, 2:34],
                z_pad[1:33, 0:32], z_pad[1:33, 1:33], z_pad[1:33, 2:34],
                z_pad[2:34, 0:32], z_pad[2:34, 1:33], z_pad[2:34, 2:34],
            ])
            z_clear_32 = (z_grid_32 < 1.5) & (z_nb_max < 4.0)
        walk32 = (self.map_static_32[0] < 0.85) if self.map_static_32 is not None else np.ones((MAP_GRID_RES, MAP_GRID_RES), dtype=bool)
        ctrl32_pre = reg_ctrl[self.cell32_reg]
        _gl32 = np.arange(MAP_GRID_RES, dtype=np.float32) + 0.5
        _gy32, _gx32 = np.meshgrid(_gl32, _gl32, indexing="ij")
        _cc_d2_32 = (_gx32 - self.home_xy[0] * scale32) ** 2 + (_gy32 - self.home_xy[1] * scale32) ** 2
        _cc_r_32 = max(1.6, 14.0 * scale32)
        # Strictly require >=60% of an 8x8 tile genuinely explored & confirmed zombie-free (never treat 85% black-fog borders as safe!)
        pass32 = walk32 & (exp32 >= 0.60) & z_clear_32
        reach32 = ((_cc_d2_32 <= (_cc_r_32 * _cc_r_32)) & walk32 & (z_grid_32 < 3.0)) | (ctrl32_pre & pass32)
        for _ in range(6):
            rp = np.pad(reach32, 1, mode="constant", constant_values=False)
            dil = (
                rp[0:32, 0:32] | rp[0:32, 1:33] | rp[0:32, 2:34]
                | rp[1:33, 0:32] | rp[1:33, 1:33] | rp[1:33, 2:34]
                | rp[2:34, 0:32] | rp[2:34, 1:33] | rp[2:34, 2:34]
            )
            reach32 = reach32 | (dil & pass32)
        tile_safe_32 = reach32.astype(np.float32)
        reg_safe_frac = np.zeros(MAX_REGIONS, dtype=np.float32)
        for r in range(MAX_REGIONS):
            if not self.reg_valid[r]:
                continue
            rm = (self.cell32_reg == r) & walk32
            if np.any(rm):
                reg_safe_frac[r] = float(tile_safe_32[rm].mean())
            else:
                reg_safe_frac[r] = 1.0 if reg_ctrl[r] else 0.0
        reg_safe_frac[self.home_reg] = max(0.45, float(reg_safe_frac[self.home_reg]))
        for r in range(MAX_REGIONS):
            if r != self.home_reg and self.reg_valid[r] and reg_safe_frac[r] >= 0.88 and z_sum[r] < 4.0 and reg_doom[r] < 0.5:
                reg_ctrl[r] = True

        hrs_to_wave, wave_active_now, wave_ang_est, is_all_dir, skull_xy = self._refresh_wave_alert(obs, cur_hours)

        b_dict = parsed["buildings"]
        u_dict = parsed["units"]
        build_ready = obs.get("buildCmdsReady") or {}
        tech_cmds = obs.get("techCmds") or []

        has_ww = len(b_dict.get("WoodWorkshop", [])) > 0
        has_ww_en = any(b["enabled"] for b in b_dict.get("WoodWorkshop", []))
        has_sw = len(b_dict.get("StoneWorkshop", [])) > 0
        has_fnd = len(b_dict.get("Foundry", [])) > 0
        has_bank = len(b_dict.get("Bank", [])) > 0
        base_fac = 3 if has_fnd else (2 if has_sw else (1 if has_ww else 0))
        fac_tier = base_fac + (1 if has_bank else 0)

        exec_techs: Optional[set[str]] = (
            set(str(x) for x in obs["executedTechs"]) if "executedTechs" in obs and obs["executedTechs"] is not None else None
        )

        def _tech_active(tech_cmd: str, entity_fallback: str) -> bool:
            if exec_techs is not None:
                # Authoritative vanilla ZXLevelState.OnlyOneExecutedCommandsFinished (count > 0):
                # immediately drops to False if the owning Workshop/Foundry is destroyed!
                return tech_cmd in exec_techs
            return bool(build_ready.get(entity_fallback, False))

        has_farm_tech = _tech_active("ZX.Commands.TechFarms", "ZX.Entities.Farm")
        has_cottage_tech = _tech_active("ZX.Commands.TechWoodHouse", "ZX.Entities.CottageHouse")
        has_pp_tech = _tech_active("ZX.Commands.TechPowerPlant", "ZX.Entities.PowerPlant")
        has_sh_tech = _tech_active("ZX.Commands.TechStoneHouse", "ZX.Entities.StoneHouse")
        econ_tech = int(has_farm_tech) + int(has_cottage_tech) + int(has_pp_tech) + int(has_sh_tech)

        has_stone_wall = _tech_active("ZX.Commands.TechStoneWall", "ZX.Entities.WallStone")
        has_ballista_tech = _tech_active("ZX.Commands.TechBallista", "ZX.Entities.Ballista")
        has_shock_tech = _tech_active("ZX.Commands.TechShockingTower", "ZX.Entities.ShockingTower")
        has_exec_tech = _tech_active("ZX.Commands.TechExecutor", "ZX.Entities.Executor")
        def_tech = int(has_ballista_tech) + int(has_shock_tech) + int(has_exec_tech)

        if exec_techs is not None:
            has_sniper_tech = "ZX.Commands.TechSniper" in exec_techs
            has_eng_tech = "ZX.Commands.TechAdvancedUnitCenter" in exec_techs
            has_thanatos_tech = "ZX.Commands.TechThanatos" in exec_techs
        else:
            has_sniper_tech = has_ww_en and ("ZX.Commands.TechSniper" not in [t["cmdName"] for t in tech_cmds])
            has_eng_tech = bool(build_ready.get("ZX.Entities.AdvancedUnitCenter", False))
            has_thanatos_tech = bool(build_ready.get("ZX.Entities.Thanatos", False)) or (
                len(b_dict.get("AdvancedUnitCenter", [])) > 0
                and ("ZX.Commands.TechThanatos" not in [t["cmdName"] for t in tech_cmds])
            )
        unit_tech = int(has_sniper_tech) + int(has_eng_tech) + int(has_thanatos_tech)

        rax_all = b_dict.get("SoldiersCenter", [])
        eng_all = b_dict.get("AdvancedUnitCenter", [])
        rax_enabled = [b for b in rax_all if b["enabled"]]
        eng_enabled = [b for b in eng_all if b["enabled"]]
        # Count BOTH finished and under-construction military prod buildings in `g[0, 30]` (1:1 parity with surrogate_env)
        # so the policy sees an already-building Barracks instead of double-queuing 4h later!
        rax_cnt = float(len(rax_all) + len(eng_all))
        army_vec = np.array(
            [len(u_dict["Ranger"]), len(u_dict["Soldier"]), len(u_dict["Sniper"]), len(u_dict["Heavy"])],
            dtype=np.float32,
        )
        total_army = float(army_vec.sum())

        # Squad centroid region
        all_u = u_dict["Ranger"] + u_dict["Soldier"] + u_dict["Sniper"] + u_dict["Heavy"]
        if all_u:
            sx = float(np.mean([u["x"] for u in all_u]))
            sy = float(np.mean([u["y"] for u in all_u]))
            squad_reg = _nearest_region(sx, sy, self.reg_cent, self.reg_valid)
        else:
            squad_reg = self.home_reg

        # --- Global [1, 48] ---
        g = np.zeros((1, GLOBAL_FEAT_DIM), dtype=np.float32)
        net_gold = float(eco["goldProd"])
        stock_vec = np.array([eco["gold"], eco["wood"], eco["stone"], eco["iron"], eco["oil"]], dtype=np.float32)
        inc_vec = np.array([eco["woodProd"], eco["stoneProd"], eco["ironProd"], eco["oilProd"]], dtype=np.float32)
        cc_hp_ratio = float(parsed["cc"]["hp"]) / 5000.0 if parsed["cc"] else 0.0

        g[0, 0] = self.noise_mul
        g[0, 1] = self.energy_mul
        g[0, 2] = self.max_hours / 2400.0
        g[0, 3] = hrs_to_wave / 240.0
        g[0, 4] = self.pop_scale
        g[0, 5] = float(self.graph.meta[10]) / 8.0
        g[0, 6] = float(self.graph.meta[11]) / 6.0
        g[0, 7] = progress
        # Honest UI wave direction (STRICTLY populated only when official countdown banner or minimap skull is active!)
        if wave_ang_est is not None:
            g[0, 8] = math.cos(wave_ang_est)
            g[0, 9] = math.sin(wave_ang_est)
        else:
            g[0, 8] = 0.0
            g[0, 9] = 0.0
        g[0, 10:15] = np.log1p(np.maximum(0.0, stock_vec)) / 8.0
        g[0, 15] = net_gold / 400.0
        g[0, 16:20] = inc_vec / 40.0
        g[0, 20] = math.log1p(max(0.0, float(eco["colonists"]))) / 8.0
        g[0, 21] = float(eco["workersFree"]) / 40.0
        g[0, 22] = float(eco["foodFree"]) / 50.0
        g[0, 23] = (float(eco["energyFree"]) / self.energy_mul) / 60.0
        g[0, 24] = float(eco["storage"]) / 200.0
        g[0, 25] = fac_tier / 4.0
        g[0, 26] = econ_tech / 4.0
        g[0, 27] = def_tech / 3.0
        g[0, 28] = (unit_tech / 3.0) if self._v20_unit_tech_norm else min(1.0, (int(has_sniper_tech) + int(has_eng_tech)) / 2.0)
        g[0, 29] = 0.0
        g[0, 30] = rax_cnt / 5.0
        g[0, 31:35] = np.log1p(army_vec) / 5.0
        g[0, 35] = 1.0 if obs.get("mayorWindowOpen") else 0.0
        g[0, 36] = np.clip(cc_hp_ratio, 0.0, 1.0)
        g[0, 37] = 0.0  # Pure solo (zero ally)
        g[0, 38] = 0.0
        g[0, 39] = 0.0
        g[0, 40] = 0.0
        g[0, 41] = 0.0
        g[0, 42] = 0.0
        # Prune `_paused_bldg_ids` against live buildings (auto-clean destroyed or already-resumed buildings)
        live_b_by_id = {int(b["id"]): b for bl in b_dict.values() for b in bl if int(b["id"]) > 0}
        for pid in list(self._paused_bldg_ids.keys()):
            lb = live_b_by_id.get(pid)
            if lb is None or bool(lb.get("enabled", False)):
                self._paused_bldg_ids.pop(pid, None)
        in_flight_bldgs = sum(
            1 for bl in b_dict.values() for b in bl if (not b["enabled"]) and (int(b["id"]) not in self._paused_bldg_ids)
        )
        g[0, 43] = float(reg_safe_frac.sum() if self._v23_mode else reg_ctrl.sum()) / 20.0
        g[0, 44] = float(reg_exp.mean())
        g[0, 45] = min(1.0, float(in_flight_bldgs) / 12.0)
        g[0, 46] = min(1.5, float(obs.get("trainQueueCount", 0)) / 15.0)
        g[0, 47] = 0.0
        home_xy_arr = np.array(self.home_xy, dtype=np.float32)
        rel_xy = self.reg_cent - home_xy_arr[None, :]
        rel_dist = np.maximum(1.0, np.linalg.norm(rel_xy, axis=-1))
        d_self = np.minimum(self.graph.region_cc_hop_dist[0], rel_dist)
        vis_gate = (reg_exp >= 0.12).astype(np.float32)
        if GLOBAL_FEAT_DIM >= 54:
            # Fog-honest explored-region blueprint aggregation (1:1 parity with surrogate_env.py & future Path A!)
            t1_vis_mask = vis_gate * (d_self <= 52.0).astype(np.float32)
            vis_t1_h = float((self.bp_reg[:, 0] * t1_vis_mask).sum())
            vis_tot_h = float((self.bp_reg[:, 0] * vis_gate).sum())
            vis_tot_cores = float((self.bp_reg[:, 1] * vis_gate).sum())
            vis_tot_farms = float((self.bp_reg[:, 2] * vis_gate).sum())
            vis_tot_w = float((self.bp_reg[:, 3] * vis_gate).sum())
            has_bp = 1.0 if vis_tot_h > 0.5 else 0.0
            tot_h = float(parsed["reg_houses"].sum())
            built_cores = float(
                len(b_dict.get("WareHouse") or [])
                + len(b_dict.get("Market") or [])
                + len(b_dict.get("Bank") or [])
            )
            g[0, 48] = vis_t1_h / 80.0
            g[0, 49] = vis_tot_h / 240.0
            g[0, 50] = vis_tot_farms / 30.0
            g[0, 51] = vis_tot_w / 60.0
            g[0, 52] = min(2.0, tot_h / max(20.0, vis_t1_h)) * has_bp
            g[0, 53] = max(0.0, vis_tot_cores - built_cores) / 9.0 * has_bp
        if GLOBAL_FEAT_DIM >= 58:
            home_cov_live = float(reg_cov[self.home_reg]) if 0 <= self.home_reg < MAX_REGIONS else 0.45
            need_t_live = home_cov_live < 0.70
            g[0, 54] = 1.0 if (bool(self.cc_res_needs_tesla[0]) and need_t_live) else 0.0
            g[0, 55] = 1.0 if (bool(self.cc_res_needs_tesla[1]) and need_t_live) else 0.0
            g[0, 56] = 1.0 if (bool(self.cc_res_needs_tesla[2]) and need_t_live) else 0.0
            g[0, 57] = 1.0 if (len(b_dict.get("Sawmill", [])) == 0 and float(eco["woodProd"]) <= 0.1 and float(eco["wood"]) < 25.0) else 0.0
        if GLOBAL_FEAT_DIM >= 64:
            # v20 Real-Time Defense Readiness & Perimeter Exposure Assessment (`[58..63]`, 1:1 with `surrogate_env.py`!)
            u_e_g = np.clip(self.chk_edges[:, 0], 0, MAX_REGIONS - 1)
            v_e_g = np.clip(self.chk_edges[:, 1], 0, MAX_REGIONS - 1)
            u_c_g, v_c_g = reg_ctrl[u_e_g], reg_ctrl[v_e_g]
            is_fr_g = self.chk_valid & (u_c_g ^ v_c_g)
            pwr_g = 1.0 if float(eco["energyFree"]) >= 0.0 else 0.0
            is_fort_g = (
                (parsed["chk_wall_tier"] >= 0.5)
                | (((parsed["chk_sng_dps"] + parsed["chk_aoe_dps"]) * pwr_g) >= 1.5)
                | (parsed["chk_trap_hp"] >= 200.0)
            )
            is_open_g = is_fr_g & (~is_fort_g)
            n_open_g = float(is_open_g.sum())
            open_w_g = float((np.clip(self.chk_static[:, 0], 2.0, 22.0) * is_open_g.astype(np.float32)).sum())
            assigned_sq_ids = {int(uid) for sq in self.active_clear_squads.values() for uid in (sq.get("unit_ids") or [])}
            live_u_ids = {int(u["id"]) for u in all_u}
            free_home_u = max(0.0, total_army - float(len(assigned_sq_ids & live_u_ids))) if self._v23_mode else total_army
            guarded_g = min(n_open_g, float(int(free_home_u)))
            guard_ratio_g = (guarded_g / n_open_g) if n_open_g > 0.5 else 1.0
            z_btk_g = reg_z @ ZOMBIE_BTK_W
            ext_reg_g = np.where(u_c_g, v_e_g, u_e_g)
            ext_btk_sum = float((z_btk_g[ext_reg_g] * reg_exp[ext_reg_g] * is_fr_g.astype(np.float32)).sum())
            army_dps_g = float(army_vec @ np.array([1.26, 2.24, 3.08, 22.4], dtype=np.float32))
            turret_dps_g = float(((parsed["chk_sng_dps"] + parsed["chk_aoe_dps"]) * pwr_g * is_fr_g.astype(np.float32)).sum())
            def_vs_thr_g = float(np.clip(math.log1p(army_dps_g + turret_dps_g) / math.log1p(ext_btk_sum + 10.0), 0.0, 2.0))
            dt_br = max(0.0, cur_hours - self._last_breach_h)
            self._last_breach_h = cur_hours
            self._recent_breach_alert *= (0.75 ** min(dt_br, 16.0))
            cur_dmg_al = int(self.micro.stats.get("damage_reflex_alerts", 0))
            cur_cc_hp = float(parsed["cc"]["hp"]) if parsed["cc"] else 0.0
            cur_h_tot = float(parsed["reg_houses"].sum())
            if cur_dmg_al > self._prev_damage_alerts or cur_cc_hp < self._prev_cc_hp - 5.0 or cur_h_tot < self._prev_house_total - 0.5:
                self._recent_breach_alert = 1.0
            self._prev_damage_alerts = cur_dmg_al
            self._prev_cc_hp = cur_cc_hp
            self._prev_house_total = cur_h_tot
            has_haz_r = self.reg_valid & (reg_exp >= 0.30) & ((reg_doom > 0.5) | (reg_mut > 0.5) | (reg_gnt > 0.5))
            haz_d_min = float(np.where(has_haz_r, d_self, 999.0).min()) if has_haz_r.any() else 999.0
            near_haz_g = float(np.clip(1.0 - haz_d_min / 60.0, 0.0, 1.0))
            g[0, 58] = float(np.clip(n_open_g / 8.0, 0.0, 2.0))
            g[0, 59] = float(np.clip(open_w_g / 60.0, 0.0, 2.0))
            g[0, 60] = float(np.clip(guard_ratio_g, 0.0, 1.0))
            g[0, 61] = def_vs_thr_g
            g[0, 62] = float(np.clip(self._recent_breach_alert, 0.0, 1.0))
            g[0, 63] = near_haz_g
        if GLOBAL_FEAT_DIM >= 66:
            paused_wk_live = sum(float(info.get("wk", 4.0)) for info in self._paused_bldg_ids.values())
            reclaim_wk_live = (
                4.0 * sum(1 for b in (b_dict.get("Quarry") or []) if bool(b.get("enabled")))
                + 6.0 * sum(1 for b in (b_dict.get("AdvancedQuarry") or []) if bool(b.get("enabled")))
                + 4.0 * sum(1 for b in (b_dict.get("Sawmill") or []) if bool(b.get("enabled")))
                + 10.0 * sum(1 for b in (b_dict.get("OilPlatform") or []) if bool(b.get("enabled")))
            )
            g[0, 64] = float(np.clip(paused_wk_live / 20.0, 0.0, 3.0))
            g[0, 65] = float(np.clip(reclaim_wk_live / 20.0, 0.0, 3.0))

        # Build fog-honest 12-channel 32x32 spatial grid (1:1 aligned with `SpatialZombieSimulator.build_map_grid_32`!)
        map_grid = np.zeros((1, MAP_GRID_CHANNELS, MAP_GRID_RES, MAP_GRID_RES), dtype=np.float32)
        exp32_c = np.clip(exp32, 0.0, 1.0).astype(np.float32)
        if self.map_static_32 is not None:
            map_grid[0, 0:6] = self.map_static_32 * exp32_c[None, :, :]
        map_grid[0, 6] = exp32_c
        map_grid[0, 7] = np.clip(eng32, 0.0, 1.0).astype(np.float32) * (exp32_c >= 0.05).astype(np.float32)
        map_grid[0, 8] = self._g32_cc_beacon
        ctrl32 = reg_ctrl[self.cell32_reg].astype(np.float32)
        house32 = np.clip(parsed["reg_houses"][self.cell32_reg] / 12.0, 0.0, 1.0).astype(np.float32)
        safe_ch9_live = np.maximum(tile_safe_32, ctrl32 * 0.65) if self._v23_mode else ctrl32
        map_grid[0, 9] = np.clip(0.55 * safe_ch9_live + 0.45 * house32, 0.0, 1.0)
        map_grid[0, 10] = np.clip(np.log1p(z_grid_32) / 6.0, 0.0, 1.0) * exp32_c
        d_grid_32 = np.zeros((MAP_GRID_RES, MAP_GRID_RES), dtype=np.float32)
        for ci_d in range(MAX_CHOKEPOINTS):
            if not self.chk_valid[ci_d]:
                continue
            c_str = min(1.0, float(parsed["chk_wall_tier"][ci_d]) / 3.0 + float(parsed["chk_sng_dps"][ci_d] + parsed["chk_aoe_dps"][ci_d]) / 10.0)
            if c_str > 0.01:
                gx_d = int(np.clip(float(self.chk_static[ci_d, 1]) * scale32, 0, MAP_GRID_RES - 1))
                gy_d = int(np.clip(float(self.chk_static[ci_d, 2]) * scale32, 0, MAP_GRID_RES - 1))
                d_grid_32[gy_d, gx_d] = min(1.0, d_grid_32[gy_d, gx_d] + c_str)
        map_grid[0, 11] = d_grid_32

        # --- Region [1, 36, 32] ---
        R = np.zeros((1, MAX_REGIONS, REGION_FEAT_DIM), dtype=np.float32)
        z_btk = reg_z @ ZOMBIE_BTK_W
        t3_btk = reg_z[:, 3] * 5.0 + (reg_z[:, 4] + reg_z[:, 5]) * 3.0
        front_nb = (self.reg_adj.astype(np.float32) @ (reg_exp < 0.5).astype(np.float32))
        st = self.graph.region_static

        # Count currently saturated build actions per region under live Tesla grid (honest spatial-grid signal).
        # Only genuinely MISSING core capabilities (0 Sawmills, 0 Stone Quarries, 0 Farms w/ tech, or blocked
        # Workshop/Barracks) trigger `fac_or_res_blocked_r` — never let a 3rd Sawmill or 5th Quarry failure
        # spoof `obs_cov = 0.45` and trigger an infinite 10-Tesla sprawl loop on 5 starting units!
        ctrl_reg = reg_ctrl & self.reg_valid
        empty_cnt_r = np.zeros(MAX_REGIONS, dtype=np.int32)
        fac_or_res_blocked_r = np.zeros(MAX_REGIONS, dtype=bool)
        farm_unlocked_pre = has_farm_tech
        has_any_sawmill = len(b_dict.get("Sawmill", [])) > 0
        has_any_quarry = len(b_dict.get("Quarry", [])) > 0
        has_any_farm = len(b_dict.get("Farm", [])) > 0
        need_iron_now = (fac_tier >= 2) and (float(eco.get("ironProd", 0.0)) <= 0.1)
        for (fa, fr), cval in self.region_spot_empty.items():
            ct, exh = cval[0], cval[1]
            if ct == n_en_teslas and cur_hours < exh and fa != ACT_EXPAND_TESLA and 0 <= fr < MAX_REGIONS:
                empty_cnt_r[fr] += 1
                if (
                    fa in (ACT_BUILD_TECH_FACILITY, ACT_BUILD_MILITARY_PROD)
                    or (fa == ACT_BUILD_WOOD and not has_any_sawmill)
                    or (fa == ACT_BUILD_STONE and not has_any_quarry)
                    or (fa == ACT_BUILD_IRON and need_iron_now)
                    or (fa == ACT_BUILD_FOOD and farm_unlocked_pre and not has_any_farm)
                ):
                    fac_or_res_blocked_r[fr] = True
        cur_hf_tag = -(len(b_dict.get("HunterCottage", [])) + len(b_dict.get("FishermanCottage", [])))
        for fr, sat_hf in self.hunter_fish_saturated.items():
            sat_tag = sat_hf[2] if len(sat_hf) >= 3 else cur_hf_tag
            if sat_hf[0] == n_en_teslas and cur_hours < sat_hf[1] and sat_tag >= cur_hf_tag and 0 <= fr < MAX_REGIONS:
                empty_cnt_r[fr] += 1

        # Detect missing critical resource veins (Stone for Barracks 20S, 2nd Sawmill forest, midgame Iron)
        # once initial economy is standing (`day >= 6` or `0` Sawmills) without over-expanding tentacles on Days 1-5!
        missing_res_targets = self._find_priority_unpowered_veins(obs, parsed, exp32, eng32)
        res_needs_home_grid = np.zeros(MAX_REGIONS, dtype=bool)
        cur_day_grid = int(obs.get("colonyDay", 0))
        max_early_tes = 4.0 if total_army < 8.0 else 14.0
        if missing_res_targets and 0 <= self.home_reg < MAX_REGIONS and (cur_day_grid >= 6 or float(eco.get("woodProd", 0.0)) <= 0.1):
            res_needs_home_grid[self.home_reg] = bool(
                ctrl_reg[self.home_reg]
                and tesla_built_r[self.home_reg] < max_early_tes
                and tesla_pend_r[self.home_reg] < 1.0
            )

        wood_starved_grid = (
            ctrl_reg
            & (float(eco.get("woodProd", 0.0)) <= 0.1)
            & (float(eco.get("wood", 0.0)) <= 25.0)
            & (empty_cnt_r >= 1)
            & (tesla_built_r < 8.0)
            & (tesla_pend_r < 1.0)
        )
        space_blocked_grid = (
            ctrl_reg
            & (fac_or_res_blocked_r | ((empty_cnt_r >= 3) & (reg_eng < 0.70)))
            & (tesla_built_r < max_early_tes)
            & (tesla_pend_r < 1.0)
        )
        packed_needs_grid = space_blocked_grid | wood_starved_grid | res_needs_home_grid
        # Keep `obs_cov` honest: never spoof 0-Tesla `0.45` once >= 2 Teslas are already built!
        obs_cov = np.where(packed_needs_grid, np.minimum(eff_cov, np.where(tesla_built_r >= 2.0, 0.72, 0.45)), eff_cov)

        # Update exact vanilla LayerActivity decay (`0.5**(3.5/2.0) = 0.2973` per 3.5s colony hour, peak-hold to avoid
        # double-accumulating the already-accumulated engine `LayerActivity` grid when `dt_noi == 0`!)
        dt_noi = max(0.0, cur_hours - self._last_noi_h)
        self._last_noi_h = cur_hours
        decayed_noi = self.reg_noi_ema * (0.2973 ** min(dt_noi, 12.0)) if dt_noi > 0.0 else self.reg_noi_ema
        self.reg_noi_ema = np.clip(np.maximum(decayed_noi, reg_noi * 2.5 * self.noise_mul), 0.0, 480.0)

        # Fog-honest blind mutant risk (1:1 parity with surrogate_env.py L2224-2227)
        in_48 = (self.reg_dist_sq <= 2304.0).astype(np.float32) * self.reg_valid[None, :].astype(np.float32)
        unexp_48_share = (in_48 @ (1.0 - reg_exp)) / np.maximum(1.0, in_48.sum(axis=-1))
        seen_mutants = float((reg_mut * (reg_exp >= 0.7).astype(np.float32)).sum())
        unseen_mutants = max(0.0, float(self.graph.meta[10]) - seen_mutants)
        blind_mutant_risk = np.clip(unexp_48_share * min(1.5, unseen_mutants / 3.0) * self.noise_mul, 0.0, 2.0)

        upg_potential = (
            (parsed["reg_tents"] if econ_tech >= 2 else 0.0)
            + (parsed["reg_cots"] if econ_tech >= 4 else 0.0)
        )

        R[0, :, 0] = reg_safe_frac if self._v23_mode else reg_ctrl.astype(np.float32)
        R[0, :, 1] = 0.0
        if self._v23_mode and self.active_clear_squads and total_army > 0.5:
            live_u_set = {int(u["id"]) for u in all_u}
            dep_cnt = 0.0
            for sq_r, sq_info in self.active_clear_squads.items():
                if 0 <= sq_r < MAX_REGIONS:
                    n_sq = float(len([uid for uid in (sq_info.get("unit_ids") or []) if int(uid) in live_u_set]))
                    if n_sq > 0.0:
                        R[0, sq_r, 2] = min(1.0, R[0, sq_r, 2] + n_sq / total_army)
                        dep_cnt += n_sq
            rem_f = max(0.0, total_army - dep_cnt) / total_army
            R[0, squad_reg, 2] = min(1.0, R[0, squad_reg, 2] + rem_f)
        else:
            R[0, squad_reg, 2] = 1.0
        R[0, :, 3] = reg_exp
        R[0, :, 4] = np.clip(front_nb / 4.0, 0.0, 1.5) * vis_gate
        R[0, :, 5] = obs_cov * vis_gate  # Exact live 2D Tesla Power Coverage [0..1] (honestly reflects saturated grid!)
        R[0, :, 6] = np.clip(d_self / 160.0, 0.0, 2.0) * vis_gate
        R[0, :, 7] = 2.0 * vis_gate
        R[0, :, 8] = (rel_xy[:, 0] / rel_dist) * vis_gate
        R[0, :, 9] = (rel_xy[:, 1] / rel_dist) * vis_gate
        R[0, :, 10] = (st[:, 0] / 400.0) * reg_exp
        R[0, :, 11] = ((np.maximum(0.0, st[:, 1] - parsed["reg_houses"]) + 0.65 * upg_potential) / 25.0) * reg_exp
        R[0, :, 12] = (np.maximum(0.0, st[:, 2] / 8.0 - parsed["reg_wood_b"]) / 8.0) * reg_exp
        R[0, :, 13] = (np.maximum(0.0, st[:, 3] - parsed["reg_food_b"]) / 8.0) * reg_exp
        R[0, :, 14] = (np.maximum(0.0, st[:, 4] - parsed["reg_stone_b"]) / 4.0) * reg_exp
        R[0, :, 15] = (np.maximum(0.0, st[:, 5] - parsed["reg_iron_b"]) / 4.0) * reg_exp
        R[0, :, 16] = (np.maximum(0.0, st[:, 7] - parsed["reg_oil_b"]) / 2.0) * reg_exp
        R[0, :, 17] = (np.log1p(z_btk) / 7.0) * reg_exp
        R[0, :, 18] = (t3_btk / (z_btk + 1.0)) * reg_exp
        R[0, :, 19] = (np.log1p(reg_doom) / 6.5) * reg_exp
        R[0, :, 20] = reg_mut * reg_exp
        R[0, :, 21] = reg_gnt * reg_exp
        R[0, :, 22] = blind_mutant_risk * vis_gate
        R[0, :, 23] = (np.log1p(self.reg_noi_ema) / 6.5) * vis_gate
        R[0, :, 24] = (parsed["reg_houses"] / 25.0) * vis_gate
        R[0, :, 25] = st[:, 11] * reg_exp
        R[0, :, 26] = (st[:, 10] / 12.0) * reg_exp
        R[0, :, 27] = self.reg_valid.astype(np.float32) * vis_gate
        if REGION_FEAT_DIM >= 32:
            R[0, :, 28] = (self.bp_reg[:, 0] / 60.0) * vis_gate
            R[0, :, 29] = (self.bp_reg[:, 1] / 3.0) * vis_gate
            R[0, :, 30] = (self.bp_reg[:, 2] / 8.0) * vis_gate
            R[0, :, 31] = (self.bp_reg[:, 3] / 20.0) * vis_gate
        perim_gain_np, nat_backing_np, choke_narrow_q_np = compute_region_expansion_geometry_np(
            self.reg_valid,
            reg_ctrl,
            reg_exp,
            st[:, 0],
            self.chk_valid,
            self.chk_edges,
            self.chk_static[:, 0],
            self.chk_static[:, 3],
        )
        if REGION_FEAT_DIM >= 34:
            R[0, :, 32] = perim_gain_np
            R[0, :, 33] = nat_backing_np

        # --- Chokepoint [1, 64, 18] ---
        C = np.zeros((1, MAX_CHOKEPOINTS, CHOKE_FEAT_DIM), dtype=np.float32)
        u_e = np.clip(self.chk_edges[:, 0], 0, MAX_REGIONS - 1)
        v_e = np.clip(self.chk_edges[:, 1], 0, MAX_REGIONS - 1)
        u_exp, v_exp = reg_exp[u_e], reg_exp[v_e]
        u_ctrl, v_ctrl = reg_ctrl[u_e], reg_ctrl[v_e]
        c_vis = (((u_exp >= 0.20) | (v_exp >= 0.20)) & self.chk_valid).astype(np.float32)
        both_exp = ((u_exp >= 0.50) & (v_exp >= 0.50)).astype(np.float32)
        is_fr = (u_ctrl ^ v_ctrl).astype(np.float32)
        ext_btk = np.where(u_ctrl, z_btk[v_e], z_btk[u_e])

        C[0, :, 0] = (self.chk_static[:, 0] / 20.0) * c_vis
        C[0, :, 1] = self.chk_static[:, 3] * both_exp
        C[0, :, 2] = both_exp * c_vis
        C[0, :, 3] = is_fr * c_vis
        C[0, :, 4] = (parsed["chk_wall_tier"] / 3.0) * c_vis
        C[0, :, 5] = np.clip(parsed["chk_wall_hp"] / np.maximum(1.0, parsed["chk_wall_max_hp"]), 0.0, 1.0) * c_vis
        C[0, :, 6] = (np.log1p(parsed["chk_sng_dps"] * 8.0) / 6.0) * c_vis
        C[0, :, 7] = (np.log1p(parsed["chk_aoe_dps"] * 8.0) / 6.0) * c_vis
        if wave_ang_est is not None:
            chk_ang_w = np.arctan2(self.chk_static[:, 2] - self.home_xy[1], self.chk_static[:, 1] - self.home_xy[0])
            C[0, :, 8] = (0.5 + 0.5 * np.cos(chk_ang_w - wave_ang_est)).astype(np.float32) * is_fr * c_vis
        else:
            C[0, :, 8] = 0.5 * is_fr * c_vis
        C[0, :, 9] = (np.log1p(ext_btk) / 7.0) * both_exp
        C[0, :, 10] = 0.0
        C[0, :, 11] = self.chk_static[:, 4] * c_vis
        C[0, :, 12] = self.chk_static[:, 5] * c_vis
        C[0, :, 13] = (u_ctrl & v_ctrl).astype(np.float32) * c_vis
        C[0, :, 14] = 0.0
        C[0, :, 15] = (1.0 if eco["energyFree"] >= 0 else 0.0) * c_vis
        C[0, :, 16] = (1.0 if (def_tech >= 2 or has_stone_wall) else 0.0) * c_vis
        C[0, :, 17] = c_vis
        if CHOKE_FEAT_DIM >= 20:
            C[0, :, 18] = choke_narrow_q_np
            min_uv_d_np = np.minimum(d_self[u_e], d_self[v_e])
            C[0, :, 19] = choke_narrow_q_np * (min_uv_d_np <= 58.0).astype(np.float32)

        # --- Exact Native Action & Target Masks ---
        am = np.zeros((1, NUM_MACRO_ACTIONS), dtype=bool)
        tm = np.zeros((1, NUM_MACRO_ACTIONS, NUM_POINTER_TARGETS), dtype=bool)
        canon = np.zeros(NUM_POINTER_TARGETS, dtype=bool)
        canon[self.home_reg] = True

        # Mayor popup takes absolute priority
        mayor_cands = [
            m for m in (obs.get("mayorCandidates") or [])
            if m.get("active", True) and str(m.get("id")) != "CoopMayor_ZeroTransferFee" and str(m.get("id")) not in self.picked_mayors
        ]
        if obs.get("mayorWindowOpen") and len(mayor_cands) > 0:
            am[0, ACT_SELECT_MAYOR_LEFT] = True
            tm[0, ACT_SELECT_MAYOR_LEFT] = canon
            if len(mayor_cands) >= 2:
                am[0, ACT_SELECT_MAYOR_RIGHT] = True
                tm[0, ACT_SELECT_MAYOR_RIGHT] = canon
            return {
                "global_feat": g,
                "region_feat": R,
                "choke_feat": C,
                "choke_edges": self.chk_edges[None, :, :],
                "action_mask": am,
                "target_mask": tm,
                "map_grid": map_grid,
                "_reg_ctrl": reg_ctrl,
                "_reg_exp": reg_exp,
                "_reg_eng": reg_eng,
                "_reg_z": z_sum,
            }

        gold = float(eco["gold"])
        wood = float(eco["wood"])
        stone = float(eco["stone"])
        iron = float(eco["iron"])
        oil = float(eco["oil"])
        wkr_f = float(eco["workersFree"])
        food_f = float(eco["foodFree"])
        eng_f = float(eco["energyFree"])

        pow_reg = self.reg_valid & (reg_cov >= 0.25)
        if self._v23_mode:
            # Progressive push-a-bit, build-a-bit region mask (real 32x32 zombie clearance!)
            build_reg = self.reg_valid & (reg_safe_frac >= 0.18)
            gather_reg = build_reg & pow_reg
        else:
            build_reg = ctrl_reg
            if total_army <= 6.0:
                gather_reg = ctrl_reg & pow_reg
            else:
                gather_reg = (ctrl_reg | (self.reg_valid & (reg_exp >= 0.45) & (z_sum < 8.0))) & pow_reg

        # 1. Safe Scouting & Home-Perimeter Clearing Focus (1:1 parity with `surrogate_env.py` v22):
        #    - Never send outer scouts during wave alert (`wave_active_now or hrs_to_wave <= 24.0`);
        #    - Allow `home_reg` target (`ACT_SCOUT_FRONTIER(home_reg)`) when >=2 Rangers exist & priority veins need clearing!
        no_wave_scout = (not wave_active_now) and (hrs_to_wave > 24.0)
        adj_exp = (self.reg_adj.astype(np.float32) @ (reg_exp >= 0.25).astype(np.float32)) > 0
        outer_scout_cand = self.reg_valid & (np.arange(MAX_REGIONS) != self.home_reg) & (reg_exp < 0.85) & adj_exp
        scout_pool = self.micro.get_macro_squad(parsed, "scout") if no_wave_scout else []
        rangers_now_sc = len(parsed["units"].get("Ranger") or [])
        pri_veins_sc = self._find_priority_unpowered_veins(obs, parsed, exp32, eng32)
        bldg_alert_now = bool(getattr(self.micro, "bldg_under_atk_map", None))
        home_scout_ready = (
            no_wave_scout
            and (not bldg_alert_now)
            and (rangers_now_sc >= 2)
            and (bool(pri_veins_sc) or float(reg_exp[self.home_reg]) < 0.90)
        )
        eff_scout_cand = np.zeros(MAX_REGIONS, dtype=bool)
        if len(scout_pool) >= 1:
            eff_scout_cand |= outer_scout_cand
        if home_scout_ready and (cur_hours - self.last_scout_h) >= 12.0:
            eff_scout_cand[self.home_reg] = True
        if (cur_hours - self.last_scout_h) >= 4.0 and eff_scout_cand.any():
            am[0, ACT_SCOUT_FRONTIER] = True
            tm[0, ACT_SCOUT_FRONTIER, :MAX_REGIONS] = eff_scout_cand

        # 2. Pure Game-Rule Housing (reserve 4E for the 1st Sawmill while 0 Sawmills exist & wood < 30
        # so Tent spam cannot force a 20W MillWood wood-lock before trees are connected!)
        zero_wood_inc = float(eco.get("woodProd", 0.0)) <= 0.1 and len(b_dict.get("Sawmill", [])) == 0
        house_sawmill_e_lock = zero_wood_inc and (wood < 30.0) and (eng_f <= 4.0 * self.energy_mul)
        can_house = (
            len(obs.get("upgradeableHouses") or []) > 0
            or build_ready.get("ZX.Entities.TentHouse", False)
            or build_ready.get("ZX.Entities.CottageHouse", False)
            or build_ready.get("ZX.Entities.StoneHouse", False)
        )
        if (not house_sawmill_e_lock) and can_house and (build_reg & pow_reg).any():
            am[0, ACT_EXPAND_HOUSING] = True
            tm[0, ACT_EXPAND_HOUSING, :MAX_REGIONS] = build_reg & pow_reg

        # 3. Pure Game-Rule Food (zero artificial food cap; separate Hunter/Fisherman saturation from Farm 30W readiness!)
        farm_ready = bool(build_ready.get("ZX.Entities.Farm", False))
        hf_ready = bool(
            build_ready.get("ZX.Entities.HunterCottage", False)
            or build_ready.get("ZX.Entities.FishermanCottage", False)
        )
        food_reg = np.zeros(MAX_REGIONS, dtype=bool)
        for r in range(MAX_REGIONS):
            if not gather_reg[r]:
                continue
            if farm_ready:
                food_reg[r] = True
            elif hf_ready:
                sat = self.hunter_fish_saturated.get(r)
                sat_tag = sat[2] if (sat is not None and len(sat) >= 3) else cur_hf_tag
                if sat is None or sat[0] != n_en_teslas or cur_hours >= sat[1] or sat_tag < cur_hf_tag:
                    self.hunter_fish_saturated.pop(r, None)
                    food_reg[r] = True
        if food_reg.any():
            am[0, ACT_BUILD_FOOD] = True
            tm[0, ACT_BUILD_FOOD, :MAX_REGIONS] = food_reg

        # 4. Pure Game-Rule Resource Extractors (Sawmill / Stone Quarry / Iron Quarry / OilPlatform)
        if build_ready.get("ZX.Entities.Sawmill", False):
            wood_reg = gather_reg & (st[:, 2] > 0)
            if wood_reg.any():
                am[0, ACT_BUILD_WOOD] = True
                tm[0, ACT_BUILD_WOOD, :MAX_REGIONS] = wood_reg
        if build_ready.get("ZX.Entities.Quarry", False):
            stone_reg = gather_reg & ((st[:, 4] > 0) | (st[:, 6] > 0))
            if stone_reg.any():
                am[0, ACT_BUILD_STONE] = True
                tm[0, ACT_BUILD_STONE, :MAX_REGIONS] = stone_reg
            iron_reg = gather_reg & (st[:, 5] > 0)
            if iron_reg.any():
                am[0, ACT_BUILD_IRON] = True
                tm[0, ACT_BUILD_IRON, :MAX_REGIONS] = iron_reg
        if build_ready.get("ZX.Entities.OilPlatform", False):
            oil_reg = gather_reg & (st[:, 7] > 0)
            if oil_reg.any():
                am[0, ACT_BUILD_OIL] = True
                tm[0, ACT_BUILD_OIL, :MAX_REGIONS] = oil_reg

        # 5. Pure Game-Rule Power Generation (MillWood / PowerPlant — when 0 Sawmills exist, reserve >=10W
        # after 20W MillWood so the colony can never wood-lock itself out of a 10W Tesla Tower to reach trees!)
        need_wood_tesla_first = bool(self.cc_res_needs_tesla[0]) and len(b_dict.get("EnergyWoodTower", [])) == 0
        mill_wood_lock = (
            (not build_ready.get("ZX.Entities.PowerPlant", False))
            and zero_wood_inc
            and wood < 30.0
            and (eng_f >= 4.0 * self.energy_mul or need_wood_tesla_first)
        )
        if (not mill_wood_lock) and (build_ready.get("ZX.Entities.MillWood", False) or build_ready.get("ZX.Entities.PowerPlant", False)) and (ctrl_reg & pow_reg).any():
            am[0, ACT_BUILD_POWER] = True
            tm[0, ACT_BUILD_POWER, :MAX_REGIONS] = ctrl_reg & pow_reg

        # 6. Pure Game-Rule Explicit 2D Tesla Power Grid Expansion (`ACT_EXPAND_TESLA = 26`)
        if build_ready.get("ZX.Entities.EnergyWoodTower", False):
            has_pow_nb = (self.reg_adj.astype(np.float32) @ (eff_cov >= 0.35).astype(np.float32)) > 0
            if self._v23_mode:
                tesla_safe = self.reg_valid & (reg_safe_frac >= 0.18)
                tesla_cap_live = np.clip(reg_safe_frac + 0.15, 0.40, 0.95)
                tesla_cap_live[self.home_reg] = max(float(tesla_cap_live[self.home_reg]), 0.85)
                tesla_reg = (
                    tesla_safe
                    & ((eff_cov < tesla_cap_live) | packed_needs_grid)
                    & ((eff_cov >= 0.35) | has_pow_nb)
                )
            else:
                if total_army <= 6.0:
                    tesla_safe = ctrl_reg
                else:
                    tesla_safe = ctrl_reg | (self.reg_valid & (reg_exp >= 0.65) & (z_sum < 4.0))
                tesla_reg = (
                    tesla_safe
                    & ((eff_cov < 0.95) | packed_needs_grid)
                    & ((eff_cov >= 0.35) | has_pow_nb)
                )
            if tesla_reg.any():
                am[0, ACT_EXPAND_TESLA] = True
                tm[0, ACT_EXPAND_TESLA, :MAX_REGIONS] = tesla_reg

        # 7. Tech Facilities (WoodWorkshop -> StoneWorkshop -> Foundry -> Market -> WareHouse -> Bank)
        next_fac = self._pick_next_facility(b_dict, build_ready)
        ww_wood_lock = zero_wood_inc and next_fac == "ZX.Entities.WoodWorkshop" and wood < 50.0
        if (not ww_wood_lock) and next_fac is not None and (ctrl_reg & pow_reg).any():
            am[0, ACT_BUILD_TECH_FACILITY] = True
            tm[0, ACT_BUILD_TECH_FACILITY, :MAX_REGIONS] = ctrl_reg & pow_reg

        # 8. Research commands directly from live Workshops/Foundry
        if self._pick_tech_cmd(tech_cmds, ECON_TECH_ORDER) is not None:
            am[0, ACT_RESEARCH_ECON_TECH] = True
            tm[0, ACT_RESEARCH_ECON_TECH] = canon
        if self._pick_tech_cmd(tech_cmds, DEF_TECH_ORDER) is not None:
            am[0, ACT_RESEARCH_DEFENSE_TECH] = True
            tm[0, ACT_RESEARCH_DEFENSE_TECH] = canon
        if self._pick_tech_cmd(tech_cmds, UNIT_TECH_ORDER) is not None:
            am[0, ACT_RESEARCH_UNIT_TECH] = True
            tm[0, ACT_RESEARCH_UNIT_TECH] = canon

        # 9. Military Production (SoldiersCenter / AdvancedUnitCenter)
        want_eng = build_ready.get("ZX.Entities.AdvancedUnitCenter", False) and len(b_dict.get("AdvancedUnitCenter", [])) < 2
        want_rax = build_ready.get("ZX.Entities.SoldiersCenter", False) and len(b_dict.get("SoldiersCenter", [])) < 4
        if (want_eng or want_rax) and (ctrl_reg & pow_reg).any():
            am[0, ACT_BUILD_MILITARY_PROD] = True
            tm[0, ACT_BUILD_MILITARY_PROD, :MAX_REGIONS] = ctrl_reg & pow_reg

        # 10. Vision Tower (build Lookout/Radar or auto-research TechLookoutTower when ready)
        lookout_tech_ready = self._pick_tech_cmd(tech_cmds, ["ZX.Commands.TechLookoutTower"]) is not None
        if (
            build_ready.get("ZX.Entities.LookoutTower", False)
            or build_ready.get("ZX.Entities.RadarTower", False)
            or lookout_tech_ready
        ) and (ctrl_reg & pow_reg).any():
            am[0, ACT_BUILD_VISION_TOWER] = True
            tm[0, ACT_BUILD_VISION_TOWER, :MAX_REGIONS] = ctrl_reg & pow_reg

        # 11. Exact Vanilla Unit Training (`vanilla_zxrules_exact.json`: Ranger=0F, Soldier=1F, Sniper=1F, Thanatos=2F+20O!)
        cur_q_obs = int(obs.get("trainQueueCount", 0))
        rax_q_free = (len(eng_enabled) > 0) or (cur_q_obs < len(rax_enabled) * 5)
        if len(rax_enabled) > 0 and rax_q_free and wkr_f >= 1:
            if gold >= 120 and wood >= 2:
                am[0, ACT_TRAIN_RANGER] = True
                tm[0, ACT_TRAIN_RANGER] = canon
            if food_f >= 1 and gold >= 240 and iron >= 2:
                am[0, ACT_TRAIN_SOLDIER] = True
                tm[0, ACT_TRAIN_SOLDIER] = canon
            if food_f >= 1 and has_sniper_tech and gold >= 300 and wood >= 2 and iron >= 2:
                am[0, ACT_TRAIN_SNIPER] = True
                tm[0, ACT_TRAIN_SNIPER] = canon
        if (
            len(eng_enabled) > 0
            and has_thanatos_tech
            and float(eco.get("oilProd", 0.0)) >= 1.0
            and wkr_f >= 1
            and food_f >= 2
            and gold >= 600
            and iron >= 10
            and oil >= 20
        ):
            am[0, ACT_TRAIN_HEAVY_AOE] = True
            tm[0, ACT_TRAIN_HEAVY_AOE] = canon

        # 12. Chokepoint Fortify & Garrison (1:1 Human Doctrine Parity with surrogate_env.py!):
        # - Peacetime (`progress < 0.72` & non-wave flank): standalone WatchTowerWood (`120G+10W`) or standalone
        #   perimeter Ballista/Shock/Exec (NO premature midgame walls!), capped once outpost DPS >= 3.2.
        # - Wave-Time on official announced/red-skull flank OR Pre-Final-Swarm (`progress >= 0.72`):
        #   early Wave 1-2 allows TrapStakes (`300G+30W`) or emergency WoodWall; mid/late seals with Wall+Turret!
        touches_ctrl = u_ctrl | v_ctrl
        inner_cov = np.where(u_ctrl, eff_cov[u_e], eff_cov[v_e])
        has_sawmill_live = (len(b_dict.get("Sawmill", [])) >= 1) and (float(eco.get("woodProd", 0.0)) >= 8.0)
        aff_wt = (
            bool(build_ready.get("ZX.Entities.WatchTowerWood", False))
            and has_sawmill_live
            and (total_army >= 8.0)
            and (gold >= 120.0)
            and (wood >= 30.0)
        )
        trap_tech_avail = (hrs_to_wave >= 6.0) and any(
            t.get("cmdName") == "ZX.Commands.TechTrapStakes" and t.get("canExecute", False)
            for t in tech_cmds
        )
        aff_trap = (
            (bool(build_ready.get("ZX.Entities.TrapStakes", False)) and gold >= 120.0 and wood >= 12.0)
            or (trap_tech_avail and gold >= 300.0)
        )
        # Span-scaled wall line affordability per choke (exact parity with `surrogate_env.py`: WallWood 10G+3W,
        # GateWood 50G+10W, WallStone 30G+3S, GateStone 200G+3W+6S!)
        w_span_l = np.clip(self.chk_static[:, 0], 3.0, 18.0)
        n_w_l = np.maximum(2.0, w_span_l - 3.0)
        n_w2_l = np.maximum(4.0, w_span_l)
        cur_wt_l = parsed["chk_wall_tier"]
        has_sw_l = bool(def_tech >= 2 or has_stone_wall)
        if has_sw_l:
            need_wg_l = np.where(cur_wt_l < 1.8, 200.0 + n_w_l * 30.0, n_w2_l * 30.0)
            need_ww_l = np.where(cur_wt_l < 1.8, 3.0, 0.0)
            need_ws_l = np.where(cur_wt_l < 1.8, 6.0 + n_w_l * 3.0, n_w2_l * 3.0)
        else:
            need_wg_l = np.where(cur_wt_l < 0.5, 50.0 + n_w_l * 10.0, n_w2_l * 10.0)
            need_ww_l = np.where(cur_wt_l < 0.5, 10.0 + n_w_l * 3.0, n_w2_l * 3.0)
            need_ws_l = np.zeros_like(w_span_l)
        aff_wall_vec = (gold >= need_wg_l) & (wood >= need_ww_l) & (stone >= need_ws_l)
        aff_early = True  # Per-choke vector `aff_wall_vec` below handles exact span affordability
        aff_bal = bool(build_ready.get("ZX.Entities.Ballista", False)) and (gold >= 500.0) and (wood >= 20.0) and (eng_f >= 3.0 * self.energy_mul) and (wkr_f >= 3.0)
        aff_shk = bool(build_ready.get("ZX.Entities.ShockingTower", False)) and (gold >= 600.0) and (wood >= 30.0) and (stone >= 30.0) and (eng_f >= 20.0 * self.energy_mul) and (wkr_f >= 2.0)
        aff_exe = bool(build_ready.get("ZX.Entities.Executor", False)) and (gold >= 1200.0) and (iron >= 20.0) and (oil >= 10.0) and (eng_f >= 10.0 * self.energy_mul) and (wkr_f >= 5.0)

        # Low-wood anti-starvation guard: prevent repeated 20W Ballistas / secondary 28W wood walls from
        # wood-locking the colony's first 30W Farm, first 30W Quarry (for 20S Barracks), or first 40W WoodWorkshop!
        cur_day_num = int(obs.get("colonyDay", 0))
        if (not wave_active_now) and hrs_to_wave > 24.0 and float(eco.get("woodProd", 0.0)) < 16.0:
            n_turrets_now = (
                len(b_dict.get("Ballista", []))
                + len(b_dict.get("ShockingTower", []))
                + len(b_dict.get("Executor", []))
            )
            n_walled_now = int((parsed["chk_wall_tier"] >= 1.0).sum())
            tech_farms_done = has_farm_tech
            need_first_farm = tech_farms_done and (len(b_dict.get("Farm", [])) == 0 or food_f < 8.0) and (wood < 30.0)
            need_first_quarry = (cur_day_num >= 5) and (len(b_dict.get("Quarry", [])) == 0) and (stone < 20.0) and (wood < 30.0)
            need_first_ww = (cur_day_num >= 6) and (len(b_dict.get("WoodWorkshop", [])) == 0) and (gold >= 400.0) and (wood < 40.0)
            if (need_first_farm or need_first_quarry) and n_turrets_now >= 2:
                aff_bal = False
            if (need_first_ww or need_first_quarry) and n_walled_now >= 1:
                aff_early = False
                aff_wt = False

        turret_ready = aff_bal or aff_shk or aff_exe
        # Clear choke fortification backoffs the exact tick Ballista / ShockingTower / Executor research finishes!
        cur_turret_tier = (
            3 if build_ready.get("ZX.Entities.Executor", False)
            else (2 if build_ready.get("ZX.Entities.ShockingTower", False)
                  else (1 if build_ready.get("ZX.Entities.Ballista", False) else 0))
        )
        if cur_turret_tier > self._unlocked_turret_tier:
            self._unlocked_turret_tier = cur_turret_tier
            self.last_wall_chk_h.clear()

        is_late_seal = progress >= 0.65
        chk_ang_all = np.arctan2(self.chk_static[:, 2] - self.home_xy[1], self.chk_static[:, 1] - self.home_xy[0])
        if wave_active_now and (is_all_dir or wave_ang_est is not None):
            if is_all_dir:
                is_wave_chk = np.ones(MAX_CHOKEPOINTS, dtype=bool)
            else:
                is_wave_chk = (0.5 + 0.5 * np.cos(chk_ang_all - float(wave_ang_est))) >= 0.65
        else:
            is_wave_chk = np.zeros(MAX_CHOKEPOINTS, dtype=bool)
        needs_wall_chk = is_late_seal | is_wave_chk

        outpost_dps = parsed["chk_sng_dps"] + parsed["chk_aoe_dps"]
        max_wall_tier = 3.0 if (def_tech >= 2 or has_stone_wall) else (1.5 if def_tech == 1 else 1.0)
        turret_upg_chk_ok = (
            ((def_tech >= 1) & (outpost_dps < 4.5) & turret_ready)
            | ((def_tech >= 2) & (parsed["chk_aoe_dps"] < 16.8) & (aff_shk or aff_exe))
            | ((def_tech >= 3) & (parsed["chk_aoe_dps"] < 33.6) & aff_exe)
        )
        peacetime_chk_ok = (
            ((def_tech == 0) & (outpost_dps < 1.2) & (parsed["chk_wt_cnt"] < 1.0) & (parsed["chk_wall_tier"] < 0.5) & aff_wt)
            | turret_upg_chk_ok
        )
        wave_trap_chk_ok = is_wave_chk & (def_tech == 0) & aff_trap & (parsed["chk_trap_hp"] < 300.0)
        wall_mode_chk_ok = (
            wave_trap_chk_ok
            | ((parsed["chk_wall_tier"] < max_wall_tier) & aff_early & aff_wall_vec)
            | ((parsed["chk_wall_tier"] >= max_wall_tier) & turret_upg_chk_ok)
        )
        chk_aff = np.where(needs_wall_chk, wall_mode_chk_ok, peacetime_chk_ok)
        wall_cd_ok = np.array([(cur_hours - self.last_wall_chk_h.get(ci, -100.0)) >= (4.0 if is_wave_chk[ci] else 16.0) for ci in range(MAX_CHOKEPOINTS)], dtype=bool)
        pow_anchors: List[Tuple[float, float, float]] = [(self.home_xy[0], self.home_xy[1], 11.5)]
        for tw in (parsed["buildings"].get("EnergyWoodTower") or []):
            if tw.get("enabled"):
                pow_anchors.append((float(tw["x"]), float(tw["y"]), 9.5))
        chk_powered = np.zeros(MAX_CHOKEPOINTS, dtype=bool)
        chk_d_cc = np.full(MAX_CHOKEPOINTS, 999.0, dtype=np.float32)
        for ci in range(MAX_CHOKEPOINTS):
            if not self.chk_valid[ci]:
                continue
            cx_i, cy_i = float(self.chk_static[ci, 1]), float(self.chk_static[ci, 2])
            chk_d_cc[ci] = math.hypot(cx_i - self.home_xy[0], cy_i - self.home_xy[1])
            for ax_p, ay_p, r_p in pow_anchors:
                if (cx_i - ax_p) ** 2 + (cy_i - ay_p) ** 2 <= r_p * r_p:
                    chk_powered[ci] = True
                    break
        # Walls require the actual choke midpoint to be powered and outer region explored (`outer_exp >= 0.20`);
        # freestanding perimeter outposts (Ballista/Shock/Executor/WatchTowerWood/TrapStakes) can deploy right onto
        # the powered inner edge facing an open frontier choke (`chk_d_cc <= 38`, `inner_exp >= 0.30`, `inner_cov >= 0.45`)!
        # Handle unordered chokepoint endpoints (u, v) symmetrically so v_ctrl & ~u_ctrl chokes are never inverted!
        inner_exp = np.where(u_ctrl & ~v_ctrl, u_exp, np.where(v_ctrl & ~u_ctrl, v_exp, np.maximum(u_exp, v_exp)))
        outer_exp = np.where(u_ctrl & ~v_ctrl, v_exp, np.where(v_ctrl & ~u_ctrl, u_exp, np.minimum(u_exp, v_exp)))
        chk_outpost_ok = np.where(
            needs_wall_chk,
            turret_ready | (is_wave_chk & (def_tech == 0) & aff_trap),
            turret_ready | aff_wt,
        )
        outpost_ready = turret_ready or aff_wt or aff_trap
        geom_fort_ok = (
            (chk_powered & (inner_exp >= 0.35) & (outer_exp >= 0.20) & (inner_cov >= 0.65))
            | (chk_outpost_ok & (chk_powered | (chk_d_cc <= 38.0)) & (inner_exp >= 0.30) & (inner_cov >= 0.45))
        )
        fort_cand = (
            self.chk_valid
            & touches_ctrl
            & geom_fort_ok
            & wall_cd_ok
            & chk_aff
        )
        can_wall = build_ready.get("ZX.Entities.WallWood", False) or build_ready.get("ZX.Entities.WallStone", False)
        if (can_wall or outpost_ready) and fort_cand.any():
            am[0, ACT_FORTIFY_CHOKEPOINT] = True
            tm[0, ACT_FORTIFY_CHOKEPOINT, MAX_REGIONS:] = fort_cand

        is_frontier_c = u_ctrl ^ v_ctrl
        not_cur_gar = np.arange(MAX_CHOKEPOINTS) != self.garrisoned_chk
        gar_cand = self.chk_valid & touches_ctrl & (inner_exp >= 0.30) & not_cur_gar
        # Only pull skeleton perimeter sentries into a full-army wave rally once the wave banner/skull is actually active
        # (`wave_active_now`, or `hrs_to_wave <= 10.0` with known `wave_ang_est`, or `hrs_to_wave <= 6.0`), NEVER 24h early!
        true_wave_rally = bool(wave_active_now or (hrs_to_wave <= 10.0 and wave_ang_est is not None) or hrs_to_wave <= 6.0)
        gar_squad = self.micro.get_macro_squad(parsed, "garrison", wave_imminent=true_wave_rally)
        cur_gar_valid_fr = (0 <= self.garrisoned_chk < MAX_CHOKEPOINTS) and bool(self.chk_valid[self.garrisoned_chk] and is_frontier_c[self.garrisoned_chk])
        cur_gar_wave_ok = False
        if cur_gar_valid_fr:
            if wave_ang_est is None:
                # Incoming swarm direction hasn't appeared on screen yet: hold current frontier post instead of ping-ponging!
                cur_gar_wave_ok = True
            else:
                g_ang = math.atan2(
                    float(self.chk_static[self.garrisoned_chk, 2]) - self.home_xy[1],
                    float(self.chk_static[self.garrisoned_chk, 1]) - self.home_xy[0],
                )
                cur_gar_wave_ok = (0.5 + 0.5 * math.cos(g_ang - wave_ang_est)) >= 0.72
        gar_needed = (true_wave_rally and (not cur_gar_wave_ok)) or ((not true_wave_rally) and (self.active_clear_reg < 0) and (not cur_gar_valid_fr))
        if gar_needed and (len(gar_squad) >= 2) and ((total_army >= 4.0) or true_wave_rally) and (cur_hours - self.last_garrison_h) >= 8.0 and gar_cand.any():
            am[0, ACT_GARRISON_CHOKEPOINT] = True
            tm[0, ACT_GARRISON_CHOKEPOINT, MAX_REGIONS:] = gar_cand

        # Region Clear & Retreat (v23: completely free multi-front army splitting up to 6 squads, zero >=6 lock!)
        if self._v23_mode:
            safe_adj_src = reg_ctrl | (reg_safe_frac >= 0.18)
            adj_safe = (self.reg_adj.astype(np.float32) @ safe_adj_src.astype(np.float32)) > 0
            live_u_ids_c = {int(u["id"]) for u in all_u if int(u["id"]) not in self.micro.retreating_ids}
            assigned_ids_c = {int(uid) for sq in self.active_clear_squads.values() for uid in (sq.get("unit_ids") or [])} & live_u_ids_c
            free_cnt_c = len(live_u_ids_c - assigned_ids_c)
            max_sq_cnt_c = max((len([uid for uid in (sq.get("unit_ids") or []) if int(uid) in live_u_ids_c]) for sq in self.active_clear_squads.values()), default=0)
            can_new_f = (free_cnt_c >= 1) or (max_sq_cnt_c >= 4)
            can_rein_f = free_cnt_c >= 2
            in_sq_mask = np.zeros(MAX_REGIONS, dtype=bool)
            for sr_k in self.active_clear_squads.keys():
                if 0 <= sr_k < MAX_REGIONS:
                    in_sq_mask[sr_k] = True
            clr_cand = (
                self.reg_valid
                & (reg_exp >= 0.15)
                & ((z_sum > 0.5) | (reg_doom > 0.5))
                & (adj_safe | (reg_safe_frac >= 0.15))
                & (((~in_sq_mask) & can_new_f) | (in_sq_mask & can_rein_f))
            )
            if (not wave_active_now) and (hrs_to_wave > 24.0) and (cur_hours - self.last_clear_order_h) >= 4.0 and clr_cand.any():
                am[0, ACT_CLEAR_REGION] = True
                tm[0, ACT_CLEAR_REGION, :MAX_REGIONS] = clr_cand

            has_any_sq = bool(self.active_clear_squads)
            noisy_sq = in_sq_mask & (self.reg_noi_ema >= 95.0)
            if (cur_hours - self._last_retreat_h) >= 2.0 and has_any_sq and (noisy_sq.any() or self.reg_noi_ema.max() >= 95.0):
                am[0, ACT_RETREAT_SILENCE] = True
                tm[0, ACT_RETREAT_SILENCE, :MAX_REGIONS] = noisy_sq if noisy_sq.any() else in_sq_mask
        else:
            not_cur_clr = np.arange(MAX_REGIONS) != self.active_clear_reg
            adj_ctrl = (self.reg_adj.astype(np.float32) @ reg_ctrl.astype(np.float32)) > 0
            clr_cand = self.reg_valid & (~reg_ctrl) & (reg_exp >= 0.20) & adj_ctrl & not_cur_clr
            clr_squad = self.micro.get_macro_squad(parsed, "clear")
            if total_army >= 6.0 and len(clr_squad) >= 3 and (hrs_to_wave > 24.0) and (cur_hours - self.last_clear_order_h) >= 6.0 and clr_cand.any():
                am[0, ACT_CLEAR_REGION] = True
                tm[0, ACT_CLEAR_REGION, :MAX_REGIONS] = clr_cand

            ret_squad = self.micro.get_macro_squad(parsed, "retreat")
            if total_army >= 3.0 and len(ret_squad) >= 1 and (self.active_clear_reg >= 0 and self.reg_noi_ema.max() >= 95.0):
                am[0, ACT_RETREAT_SILENCE] = True
                tm[0, ACT_RETREAT_SILENCE, :MAX_REGIONS] = canon[:MAX_REGIONS]

        # Pure Game-Rule Legality for Vanilla `ZX.Commands.PauseProduction` (30) & `ZX.Commands.ResumeProduction` (31)
        # Exact `ZXRules.dat` `CanBeDisabled=Y` buildings ONLY: `Quarry`, `AdvancedQuarry`, `Sawmill`, `OilPlatform`!
        if NUM_MACRO_ACTIONS > ACT_RESUME_FACILITY and (cur_hours - self._last_pause_toggle_h) >= 4.0:
            pause_reg_mask = np.zeros(MAX_REGIONS, dtype=bool)
            for ext_n in ("Quarry", "AdvancedQuarry", "Sawmill", "OilPlatform"):
                for eb in (b_dict.get(ext_n) or []):
                    if bool(eb.get("enabled")):
                        er_i = self._nearest_reg(float(eb["x"]), float(eb["y"]))
                        if self.reg_valid[er_i]:
                            pause_reg_mask[er_i] = True
            if pause_reg_mask.any():
                am[0, ACT_PAUSE_FACILITY] = True
                tm[0, ACT_PAUSE_FACILITY, :MAX_REGIONS] = pause_reg_mask

            resume_reg_mask = np.zeros(MAX_REGIONS, dtype=bool)
            for pid, pinfo in self._paused_bldg_ids.items():
                req_wk = float(pinfo.get("wk", 4.0))
                req_en = float(pinfo.get("eng", 4.0)) * self.energy_mul
                pr_i = int(pinfo.get("reg", self.home_reg))
                if wkr_f >= req_wk and eng_f >= req_en and 0 <= pr_i < MAX_REGIONS and self.reg_valid[pr_i]:
                    resume_reg_mask[pr_i] = True
            if resume_reg_mask.any():
                am[0, ACT_RESUME_FACILITY] = True
                tm[0, ACT_RESUME_FACILITY, :MAX_REGIONS] = resume_reg_mask

        # Pure spatial geometry cache: mask out (act_id, reg_i) where FindBuildSpot just confirmed
        # no legal green tile exists right now, automatically expiring when a new EnergyWoodTower
        # expands the live grid (`cached_t != n_en_teslas`), when a destroyed extractor drops count,
        # or when a new turret / house-upgrade / army milestone unlocks safe housing spots.
        n_turrets_tag = (
            len(b_dict.get("Ballista", []))
            + len(b_dict.get("ShockingTower", []))
            + len(b_dict.get("Executor", []))
        )
        cur_afford_tags = {
            ACT_BUILD_FOOD: 1 if farm_ready else 0,
            ACT_BUILD_POWER: 1 if bool(build_ready.get("ZX.Entities.PowerPlant", False)) else 0,
            ACT_BUILD_WOOD: -len(b_dict.get("Sawmill", [])),
            ACT_BUILD_STONE: -len(b_dict.get("Quarry", [])),
            ACT_BUILD_IRON: -len(b_dict.get("Quarry", [])),
            ACT_BUILD_OIL: -len(b_dict.get("OilPlatform", [])),
            ACT_EXPAND_HOUSING: (
                (100 if total_army >= 10.0 else 0)
                + 10 * n_turrets_tag
                + (1 if len(obs.get("upgradeableHouses") or []) > 0 else 0)
            ),
        }
        # Note: `cur_afford_tags[ACT_BUILD_WOOD] = -len(Sawmill)` already auto-invalidates if a built Sawmill
        # is destroyed (`cached_tag = -1 < cur_tag = 0`), while preserving `(ACT_BUILD_WOOD, home_reg)` masking
        # when 0 Sawmills fit in initial CC power so the policy immediately bridges a Tesla to trees!
        for (fa, fr), cached_val in list(self.region_spot_empty.items()):
            cached_t, expire_h, cached_tag = cached_val
            cur_tag = cur_afford_tags.get(fa, 0)
            # Only unlock `region_spot_empty` when a NEW EnergyWoodTower expands the powered grid (`n_en_teslas > cached_t`);
            # losing a Tesla during a raid (`n_en_teslas < cached_t`) shrinks the grid and must NOT invalidate the full-grid mask!
            if n_en_teslas <= cached_t and cur_hours < expire_h and cached_tag >= cur_tag:
                tm[0, fa, fr] = False
                if not tm[0, fa].any():
                    am[0, fa] = False
            else:
                self.region_spot_empty.pop((fa, fr), None)

        # Temporarily suppress actions whose real-game placement just failed for 4 in-game hours to avoid retry loops
        for fa, until_h in list(self.failed_act_cooldown_h.items()):
            if cur_hours < until_h:
                am[0, fa] = False
            else:
                self.failed_act_cooldown_h.pop(fa, None)

        am[0, ACT_WAIT_SAVE_GOLD] = True
        tm[0, ACT_WAIT_SAVE_GOLD] = canon

        return {
            "global_feat": g,
            "region_feat": R,
            "choke_feat": C,
            "choke_edges": self.chk_edges[None, :, :],
            "action_mask": am,
            "target_mask": tm,
            "map_grid": map_grid,
            "_reg_ctrl": reg_ctrl,
            "_reg_exp": reg_exp,
            "_reg_eng": reg_eng,
            "_reg_z": z_sum,
            "_exp32": exp32,
            "_eng32": eng32,
            "_n_en_teslas": n_en_teslas,
        }

    def _pick_next_facility(self, b_dict: Dict[str, List[Dict[str, Any]]], build_ready: Dict[str, bool]) -> Optional[str]:
        order = [
            ("ZX.Entities.WoodWorkshop", "WoodWorkshop", 1),
            ("ZX.Entities.Market", "Market", 1),
            ("ZX.Entities.StoneWorkshop", "StoneWorkshop", 1),
            ("ZX.Entities.WareHouse", "WareHouse", 1),
            ("ZX.Entities.Bank", "Bank", 1),
            ("ZX.Entities.Foundry", "Foundry", 1),
            ("ZX.Entities.WareHouse", "WareHouse", 2),
        ]
        for full_n, short_n, max_c in order:
            if len(b_dict.get(short_n, [])) < max_c and build_ready.get(full_n, False):
                return full_n
        return None

    def _pick_tech_cmd(self, tech_cmds: List[Dict[str, Any]], priority_list: List[str]) -> Optional[Dict[str, Any]]:
        ready = {t["cmdName"]: t for t in tech_cmds if t.get("canExecute")}
        for name in priority_list:
            if name in ready:
                return ready[name]
        return None

    def infer_action(self, net_inputs: Dict[str, np.ndarray]) -> Tuple[int, int, float, float]:
        ort_in = {
            "global_feat": net_inputs["global_feat"][:, : self.expected_global_dim],
            "region_feat": net_inputs["region_feat"][:, :, : self.expected_region_dim],
            "choke_feat": net_inputs["choke_feat"][:, :, : self.expected_choke_dim],
            "choke_edges": net_inputs["choke_edges"],
            "action_mask": net_inputs["action_mask"][:, : self.expected_num_actions],
            "target_mask": net_inputs["target_mask"][:, : self.expected_num_actions, :],
        }
        if self.expects_map_grid:
            ort_in["map_grid"] = net_inputs["map_grid"]
        self._last_macro_ort_in = ort_in
        t0 = time.perf_counter()
        if self.is_fused:
            # Pass pre-allocated dummy placement tensors to satisfy ORT input validation;
            # ORT skips executing the UNet subgraph when only macro outputs are requested!
            feed_f = dict(
                ort_in,
                local_grid=self._dummy_grid48,
                cond_vec=self._dummy_cond42,
                legal_mask=self._dummy_legal48,
            )
            act_logits, tgt_logits, val = self.ort_sess.run(["action_logits", "target_logits", "state_value"], feed_f)
        else:
            act_logits, tgt_logits, val = self.ort_sess.run(None, ort_in)
        dt_ms = (time.perf_counter() - t0) * 1000.0
        self.infer_ms_list.append(dt_ms)

        a_log = act_logits[0]
        if self.deterministic:
            act_id = int(np.argmax(a_log))
        else:
            # Low-temperature sampling (T=0.55) prevents greedy repetition loops while preserving policy quality
            scaled = (a_log - np.max(a_log)) / 0.55
            probs = np.exp(np.clip(scaled, -30.0, 0.0))
            probs = np.where(net_inputs["action_mask"][0, : a_log.shape[0]], probs, 0.0)
            s = probs.sum()
            act_id = int(self.rng.choice(int(a_log.shape[0]), p=probs / s)) if s > 1e-8 else ACT_WAIT_SAVE_GOLD

        t_log = tgt_logits[0, act_id]
        tgt_id = int(np.argmax(t_log))
        return act_id, tgt_id, float(val[0]), dt_ms

    def _try_place_near(
        self,
        cc_id: int,
        b_type: str,
        cx: float,
        cy: float,
        max_r: int = 24,
        min_r: int = 2,
        extra: Optional[Dict[str, Any]] = None,
    ) -> bool:
        base_args: Dict[str, Any] = {
            "buildingType": b_type,
            "cx": float(cx),
            "cy": float(cy),
            "maxRadius": int(max_r),
            "minRadius": int(min_r),
        }
        if extra:
            base_args.update(extra)

        # Apply pure geometric enemy-clearance & inner-pocket safety envelope (zero macro override!)
        attempts: List[Dict[str, Any]] = []
        if self._last_parsed is not None:
            primary_safe, fallback_safe = self.micro.get_placement_safety_args(b_type, self._last_parsed, int(max_r))
            a1 = dict(base_args)
            a1.update(primary_safe)
            attempts.append(a1)
            if fallback_safe is not None:
                a2 = dict(base_args)
                a2.update(fallback_safe)
                attempts.append(a2)
        else:
            attempts.append(base_args)

        spot = None
        self._last_place_rejected_by_safety = False
        if self.placer is not None and self._last_obs is not None and self._last_parsed is not None and b_type in LIVE_TYPE_TO_CAT:
            # When placing T1 housing/civic near CC with a persistent MasterBlueprint, gently shift the 48x48
            # probe center midway between CC and T1 Market so the entire r=13 M∩B city fits inside the window!
            probe_cx, probe_cy = float(cx), float(cy)
            if (
                self.blueprint is not None
                and getattr(self.blueprint, "city_hubs", None)
                and getattr(self.blueprint.city_hubs[0], "tier", 0) == 1
                and b_type in ("ZX.Entities.TentHouse", "ZX.Entities.Market", "ZX.Entities.Bank")
                and math.hypot(probe_cx - self.home_xy[0], probe_cy - self.home_xy[1]) <= 10.0
            ):
                t1_m = self.blueprint.city_hubs[0].market_xy
                if math.hypot(t1_m[0] - self.home_xy[0], t1_m[1] - self.home_xy[1]) <= 26.0:
                    probe_cx = 0.50 * self.home_xy[0] + 0.50 * float(t1_m[0])
                    probe_cy = 0.50 * self.home_xy[1] + 0.50 * float(t1_m[1])
            any_rejected_by_safety = False
            for cand_args in attempts:
                probe_args: Dict[str, Any] = {
                    "buildingType": b_type,
                    "cx": float(probe_cx),
                    "cy": float(probe_cy),
                    "maxRadius": min(24, int(cand_args.get("maxRadius", max_r))),
                    "minEnemyClearance": float(cand_args.get("minEnemyClearance", 0.0)),
                }
                for rk in ("minWood", "minFood", "minStone", "minIron", "minOil"):
                    if rk in cand_args:
                        probe_args[rk] = int(cand_args[rk])
                probe = self.client.try_call("ai_local_grid_48", probe_args, timeout=6.0)
                if probe and probe.get("ok") and int(probe.get("legalCount", 0)) > 0:
                    guard_secs = (
                        None
                        if getattr(self.placer, "expected_grid_ch", 28) >= 29
                        else [
                            (float(s.angle), float(s.guard_r), bool(s.has_wall or s.has_tower))
                            for s in getattr(self.micro, "sectors", [])
                        ]
                    )
                    pick = self.placer.select_spot(
                        probe=probe,
                        b_type=b_type,
                        parsed=self._last_parsed,
                        obs=self._last_obs,
                        min_iron=int(probe_args.get("minIron", 0)),
                        days_to_win=self.days_to_win,
                        macro_ort_inputs=self._last_macro_ort_in,
                        guard_sectors=guard_secs,
                    )
                    if pick and pick.get("rejected_by_safety"):
                        any_rejected_by_safety = True
                        continue
                    if pick and pick.get("found"):
                        for px, py in pick.get("candidates", [(pick["x"], pick["y"])]):
                            res = self.client.try_call(
                                "place_building",
                                {
                                    "buildingType": b_type,
                                    "builderId": cc_id,
                                    "x": float(px),
                                    "y": float(py),
                                    "sizeW": int(pick.get("sizeW", 2)),
                                    "sizeH": int(pick.get("sizeH", 2)),
                                },
                                timeout=6.0,
                            )
                            if res and res.get("dispatched"):
                                # Optimistically record placed building so batched Tent #2/#3 see Tent #1 immediately!
                                short_tn = b_type.split(".")[-1]
                                self._last_parsed["buildings"].setdefault(short_tn, []).append(
                                    {"id": -1, "type": short_tn, "x": float(px), "y": float(py), "hp": 1, "enabled": False}
                                )
                                hit = self.placer.record_dispatched_placement(b_type, float(px), float(py))
                                obs_now = self._last_obs or {}
                                d_now = int(obs_now.get("colonyDay", 0))
                                h_now = int(obs_now.get("colonyHour", 0))
                                if short_tn == "TentHouse":
                                    self.tent_placements.append([d_now, int(hit["rx0"]), int(hit["ry0"]), int(hit["exact_brick"])])
                                elif short_tn == "EnergyWoodTower":
                                    d_cc = math.hypot(float(px) - self.home_xy[0], float(py) - self.home_xy[1])
                                    self.tesla_dists.append([round(d_now + h_now / 24.0, 2), round(d_cc, 2)])
                                return True
                        break
            if any_rejected_by_safety:
                self._last_place_rejected_by_safety = True
                return False

        for cand_args in attempts:
            res_s = self.client.try_call("find_build_spot", cand_args, timeout=6.0)
            if res_s and res_s.get("found"):
                spot = res_s
                break
        if not spot:
            return False
        res = self.client.try_call(
            "place_building",
            {
                "buildingType": b_type,
                "builderId": cc_id,
                "x": float(spot["x"]),
                "y": float(spot["y"]),
                "sizeW": int(spot.get("sizeW", 2)),
                "sizeH": int(spot.get("sizeH", 2)),
            },
            timeout=6.0,
        )
        return bool(res and res.get("dispatched"))

    def _find_priority_unpowered_veins(
        self,
        obs: Dict[str, Any],
        parsed: Dict[str, Any],
        exp32: Optional[np.ndarray],
        eng32: Optional[np.ndarray],
        ref_xy: Optional[Tuple[float, float]] = None,
    ) -> List[Tuple[float, float]]:
        """Returns fog-honest `(wx, wy)` targets of critical missing veins (Stone -> Wood -> Iron)
        that are explored (`exp32 >= 0.05`) within 40 tiles but currently lack powered tiles."""
        if self.map_objects is None or exp32 is None or eng32 is None:
            return []
        eco = obs.get("economy") or {}
        b_dict = parsed.get("buildings") or {}
        day = int(obs.get("colonyDay", 0))
        obj = self.map_objects
        rx_c, ry_c = ref_xy if ref_xy is not None else self.home_xy

        wanted_codes: List[int] = []
        # Exact ZXMapLayerObjectType enum codes: OBJ_TREE=2, OBJ_GOLD=3, OBJ_STONE=4, OBJ_IRON=5!
        # 1) Zero Sawmill (immediate emergency — Wood is needed before 30W Quarry / 40W Workshop!)
        if len(b_dict.get("Sawmill", [])) == 0 and float(eco.get("woodProd", 0.0)) <= 0.1:
            wanted_codes.append(OBJ_TREE)
        # 2) Zero Quarries & <20 Stone: unlock as soon as Sawmill #1 exists (or Day >= 3) so Micro v4 proactively
        #    clears slow Walkers around the starter Stone deposit with starting 4R+1S (zero Ballista dependency!)
        if (len(b_dict.get("Sawmill", [])) >= 1 or day >= 3) and len(b_dict.get("Quarry", [])) == 0 and float(eco.get("stoneProd", 0.0)) <= 0.1 and float(eco.get("stone", 0.0)) < 20.0:
            wanted_codes.append(OBJ_STONE)
        # 3) Second Sawmill forest from Day 8+ when woodProd < 14
        if OBJ_TREE not in wanted_codes and day >= 8 and len(b_dict.get("Sawmill", [])) < 2 and float(eco.get("woodProd", 0.0)) < 14.0:
            wanted_codes.append(OBJ_TREE)
        # 4) Midgame Iron for Sniper/Soldier/Foundry
        if day >= 12 and float(eco.get("ironProd", 0.0)) <= 0.1 and float(eco.get("iron", 0.0)) < 20.0:
            wanted_codes.append(OBJ_IRON)

        targets: List[Tuple[float, float]] = []
        for code in wanted_codes:
            ys, xs = np.where(obj == code)
            if xs.size == 0:
                continue
            gxs = np.clip((xs * 32) // self.n_cells, 0, 31)
            gys = np.clip((ys * 32) // self.n_cells, 0, 31)
            vis = exp32[gys, gxs] >= 0.05
            if not np.any(vis):
                continue
            # For Stone/Iron, skip directional pull if >= 4 explored vein tiles are ALREADY powered (and not marked spot-empty)
            pow_tiles = int(np.sum(vis & (eng32[gys, gxs] >= 0.25)))
            act_for_code = ACT_BUILD_STONE if code == OBJ_STONE else (ACT_BUILD_WOOD if code == OBJ_TREE else ACT_BUILD_IRON)
            spot_exhausted = any(fa == act_for_code for (fa, _fr) in self.region_spot_empty.keys())
            if code in (OBJ_STONE, OBJ_IRON) and pow_tiles >= 4 and not spot_exhausted:
                continue
            vis_unpow = vis & (eng32[gys, gxs] < 0.20)
            if not np.any(vis_unpow):
                continue
            vxs = xs[vis_unpow].astype(np.float32)
            vys = ys[vis_unpow].astype(np.float32)
            d2 = (vxs - rx_c) ** 2 + (vys - ry_c) ** 2
            best_k = int(np.argmin(d2))
            if d2[best_k] <= (40.0 ** 2):
                targets.append((float(vxs[best_k]), float(vys[best_k])))

        # 5) Unpowered fertile meadow for Farms once TechFarms is unlocked and food is tight or Build_Food blocked!
        br_v = obs.get("buildCmdsReady") or {}
        ex_v = obs.get("executedTechs")
        has_farm_v = ("ZX.Commands.TechFarms" in ex_v) if ex_v is not None else bool(br_v.get("ZX.Entities.Farm", False))
        food_blocked_v = any(fa == ACT_BUILD_FOOD for (fa, _fr) in self.region_spot_empty.keys())
        need_meadow = has_farm_v and (food_blocked_v or (len(b_dict.get("Farm", [])) < 2 and float(eco.get("foodFree", 20.0)) < 14.0))
        if need_meadow and self.map_terrain is not None:
            open_grass = (self.map_terrain == TERRAIN_GRASS) & (obj == 0)
            # Fast 5x5 local grass count via integral image so we only target genuine Farm-worthy meadows (>=12/25 grass)
            cs = np.pad(open_grass.astype(np.int32), ((1, 0), (1, 0)), mode="constant").cumsum(axis=0).cumsum(axis=1)
            n_g = self.n_cells
            if n_g >= 6:
                g5 = cs[5:, 5:] - cs[:-5, 5:] - cs[5:, :-5] + cs[:-5, :-5]
                ys_m, xs_m = np.where(g5 >= 12)
                if xs_m.size > 0:
                    xs_m = xs_m + 2
                    ys_m = ys_m + 2
                    gxs_m = np.clip((xs_m * 32) // n_g, 0, 31)
                    gys_m = np.clip((ys_m * 32) // n_g, 0, 31)
                    vis_unpow_m = (exp32[gys_m, gxs_m] >= 0.05) & (eng32[gys_m, gxs_m] < 0.20)
                    if np.any(vis_unpow_m):
                        vxm = xs_m[vis_unpow_m].astype(np.float32)
                        vym = ys_m[vis_unpow_m].astype(np.float32)
                        d2m = (vxm - rx_c) ** 2 + (vym - ry_c) ** 2
                        bk_m = int(np.argmin(d2m))
                        if d2m[bk_m] <= (38.0 ** 2):
                            targets.append((float(vxm[bk_m]), float(vym[bk_m])))
        return targets

    def _place_tesla_in_region(
        self,
        cc_id: int,
        reg_i: int,
        parsed: Dict[str, Any],
        net_inputs: Dict[str, np.ndarray],
    ) -> bool:
        """Executes the model's explicit `ACT_EXPAND_TESLA` macro decision on target region `reg_i`.
        First bridges toward any critical missing explored unpowered Stone/Wood/Iron deposit; otherwise
        delegates to SpatialPlacementUNet across the full 48x48 region window."""
        anchors: List[Tuple[float, float]] = [self.home_xy]
        all_teslas: List[Tuple[float, float]] = []
        for tw in (parsed["buildings"].get("EnergyWoodTower") or []):
            tx_w, ty_w = float(tw["x"]), float(tw["y"])
            all_teslas.append((tx_w, ty_w))
            if tw.get("enabled"):
                anchors.append((tx_w, ty_w))

        rx, ry = float(self.reg_cent[reg_i, 0]), float(self.reg_cent[reg_i, 1])
        ref_xy = self.home_xy if reg_i == self.home_reg else (rx, ry)

        # Priority 1: Bridge toward critical missing Stone (for 20S Barracks), 2nd Sawmill forest, or Iron!
        pri_veins = (
            self._find_priority_unpowered_veins(
                self._last_obs or {},
                parsed,
                net_inputs.get("_exp32"),
                net_inputs.get("_eng32"),
                ref_xy=ref_xy,
            )
            if "_exp32" in net_inputs
            else []
        )
        hx_cc, hy_cc = self.home_xy
        tot_units_now = sum(len(v) for v in (parsed.get("units") or {}).values())
        b_now_t = parsed.get("buildings") or {}
        eco_now = (self._last_obs or {}).get("economy") or {}
        day_now_t = int((self._last_obs or {}).get("colonyDay", 0))
        zero_saw_now = len(b_now_t.get("Sawmill") or []) == 0 and float(eco_now.get("woodProd", 0.0)) <= 0.1
        # Zero artificial Ballista <-> Stone/Tesla coupling (`09_THREE_MODEL_ARCHITECTURE_AND_TRAINING_SPEC.md` Rule 1):
        # Starting 4R+1S controls r <= 26.0 once slow Walkers are cleared; `_try_place_near` & `Placement v22` (`ch28`)
        # naturally verify fog & live-enemy clearance without requiring any defensive turret first!
        max_cc_tesla_r = 42.0 if (tot_units_now >= 8 or day_now_t >= 12) else 26.0
        min_sep2 = 36.0 if zero_saw_now else 42.25
        safety_rejects = 0
        for tx, ty in pri_veins:
            best_ax, best_ay = min(anchors, key=lambda p: (p[0] - tx) ** 2 + (p[1] - ty) ** 2)
            dx, dy = tx - best_ax, ty - best_ay
            dist = max(1.0, math.hypot(dx, dy))
            base_ang = math.atan2(dy, dx)
            for ang_off in (0.0, 0.42, -0.42):
                ux, uy = math.cos(base_ang + ang_off), math.sin(base_ang + ang_off)
                for step_d in (9.5, 8.5, 10.5, 11.5):
                    px = float(np.clip(best_ax + ux * min(step_d, dist), 8.0, self.n_cells - 8.0))
                    py = float(np.clip(best_ay + uy * min(step_d, dist), 8.0, self.n_cells - 8.0))
                    d_cc_t = math.hypot(px - hx_cc, py - hy_cc)
                    # NEVER step backward inside CC's own 11-tile power ring (`< 8.5`) or push tentacles beyond guarded ring!
                    if d_cc_t < 8.5 or d_cc_t > max_cc_tesla_r:
                        continue
                    if any((px - ox) ** 2 + (py - oy) ** 2 < min_sep2 for ox, oy in all_teslas):
                        continue
                    if self._try_place_near(cc_id, "ZX.Entities.EnergyWoodTower", px, py, max_r=6, min_r=0):
                        return True
                    if self._last_place_rejected_by_safety:
                        safety_rejects += 1
                        if safety_rejects >= 2:
                            return False

        # Anti-wood-lock guard: when 0 Sawmills exist and spending 10W would drop wood < 10W, NEVER burn the
        # colony's last 10W on a generic open-space Tesla that fails to bridge toward an explored forest!
        if zero_saw_now and float(eco_now.get("wood", 20.0)) < 20.0 and bool(self.cc_res_needs_tesla[0]):
            return False

        # Priority 2: General SpatialPlacementUNet across full 48x48 window (Placement v22 ch28 natively evaluates control field!)
        if self.placer is not None:
            tcx, tcy = self.home_xy if reg_i == self.home_reg else (rx, ry)
            max_r_p2 = 24 if (tot_units_now >= 8 or day_now_t >= 12) else 22
            if self._try_place_near(cc_id, "ZX.Entities.EnergyWoodTower", tcx, tcy, max_r=max_r_p2, min_r=4):
                return True
            if self._last_place_rejected_by_safety:
                return False
        candidate_targets: List[Tuple[float, float]] = []

        # Fog-honest resource direction: check explored cells (`exp32 >= 0.05`) for unpowered Stone(4)/Iron(5)/Tree(2)!
        if self.map_objects is not None and "_exp32" in net_inputs:
            exp32 = net_inputs["_exp32"]
            eng32 = net_inputs["_eng32"]
            obj = self.map_objects
            hx, hy = self.home_xy
            # Priority: Stone (4) > Iron (5) > Tree (2) near home_reg (strictly explored & currently unpowered!)
            for code in (OBJ_STONE, OBJ_IRON, OBJ_TREE):
                ys, xs = np.where(obj == code)
                if xs.size == 0:
                    continue
                gxs = np.clip((xs * 32) // self.n_cells, 0, 31)
                gys = np.clip((ys * 32) // self.n_cells, 0, 31)
                vis_unpow = (exp32[gys, gxs] >= 0.05) & (eng32[gys, gxs] < 0.15)
                if not np.any(vis_unpow):
                    continue
                vxs = xs[vis_unpow].astype(np.float32)
                vys = ys[vis_unpow].astype(np.float32)
                ref_x, ref_y = (hx, hy) if reg_i == self.home_reg else (rx, ry)
                d2 = (vxs - ref_x) ** 2 + (vys - ref_y) ** 2
                best_k = int(np.argmin(d2))
                if d2[best_k] <= (36.0 ** 2):
                    candidate_targets.append((float(vxs[best_k]), float(vys[best_k])))

        if reg_i != self.home_reg:
            candidate_targets.append((rx, ry))
        else:
            hx, hy = self.home_xy
            radial_pts: List[Tuple[float, float]] = []
            for c in range(MAX_CHOKEPOINTS):
                if self.chk_valid[c] and (int(self.chk_edges[c, 0]) == self.home_reg or int(self.chk_edges[c, 1]) == self.home_reg):
                    radial_pts.append((float(self.chk_static[c, 1]), float(self.chk_static[c, 2])))
            for k in range(8):
                ang = k * (math.pi / 4.0)
                radial_pts.append((hx + math.cos(ang) * 18.0, hy + math.sin(ang) * 18.0))
            if all_teslas:
                radial_pts.sort(
                    key=lambda pt: min((pt[0] - tx) ** 2 + (pt[1] - ty) ** 2 for tx, ty in all_teslas),
                    reverse=True,
                )
            candidate_targets.extend(radial_pts[:6])

        for tx, ty in candidate_targets:
            best_ax, best_ay = min(anchors, key=lambda p: (p[0] - tx) ** 2 + (p[1] - ty) ** 2)
            dx, dy = tx - best_ax, ty - best_ay
            dist = max(1.0, math.hypot(dx, dy))
            ux, uy = dx / dist, dy / dist
            for step_d in (11.0, 9.5, 12.5, 8.0):
                px = float(np.clip(best_ax + ux * min(step_d, dist), 8.0, self.n_cells - 8.0))
                py = float(np.clip(best_ay + uy * min(step_d, dist), 8.0, self.n_cells - 8.0))
                d_cc_t = math.hypot(px - hx_cc, py - hy_cc)
                if d_cc_t < 8.5 or d_cc_t > max_cc_tesla_r:
                    continue
                if any((px - ox) ** 2 + (py - oy) ** 2 < 49.0 for ox, oy in all_teslas):
                    continue
                if self._try_place_near(cc_id, "ZX.Entities.EnergyWoodTower", px, py, max_r=6, min_r=0):
                    return True
                if self._last_place_rejected_by_safety:
                    return False
        return False

    def execute_action(
        self,
        act_id: int,
        tgt_id: int,
        obs: Dict[str, Any],
        parsed: Dict[str, Any],
        net_inputs: Dict[str, np.ndarray],
    ) -> bool:
        cc = parsed["cc"]
        if cc is None:
            return False
        cc_id = int(cc["id"])
        cur_h = _cur_colony_hours(obs)
        build_ready = obs.get("buildCmdsReady") or {}
        b_dict = parsed["buildings"]
        u_dict = parsed["units"]

        reg_i = int(np.clip(tgt_id, 0, MAX_REGIONS - 1))
        chk_i = int(np.clip(tgt_id - MAX_REGIONS, 0, MAX_CHOKEPOINTS - 1))
        rx, ry = float(self.reg_cent[reg_i, 0]), float(self.reg_cent[reg_i, 1])
        hx, hy = self.home_xy

        if act_id == ACT_WAIT_SAVE_GOLD:
            return True

        if act_id in (ACT_SELECT_MAYOR_LEFT, ACT_SELECT_MAYOR_RIGHT):
            cands = [
                m for m in (obs.get("mayorCandidates") or [])
                if m.get("active", True) and str(m.get("id")) != "CoopMayor_ZeroTransferFee" and str(m.get("id")) not in self.picked_mayors
            ]
            if not cands:
                return False
            pick_idx = 0 if (act_id == ACT_SELECT_MAYOR_LEFT or len(cands) == 1) else 1
            mid = str(cands[pick_idx]["id"])
            res = self.client.try_call("mayor_select", {"mayorId": mid}, timeout=6.0)
            if res and res.get("dispatched"):
                self.picked_mayors.add(mid)
                self.mayors_selected.append(f"D{obs['colonyDay']}:{mid}")
                self.last_mayor_time = time.time()
                time.sleep(0.25)
                self.client.try_call("set_paused", {"paused": False}, timeout=4.0)
                self.client.try_call("set_game_speed", {"speed": self.sim_speed}, timeout=4.0)
                return True
            return False

        if act_id == ACT_SCOUT_FRONTIER:
            if reg_i == self.home_reg:
                # Home-perimeter clearing focus (`09_THREE_MODEL_ARCHITECTURE_AND_TRAINING_SPEC.md` + `v23` per-unit goals):
                # Assign ONLY the 2 closest non-retreating Rangers (1 if <=2 total) via `set_unit_goals` so opposite-flank
                # defenders remain on `GOAL_PATROL_DEFEND` (eliminating whole-base pull-away!).
                pri_h = (
                    self._find_priority_unpowered_veins(obs, parsed, net_inputs.get("_exp32"), net_inputs.get("_eng32"))
                    if "_exp32" in net_inputs
                    else []
                )
                gx_h, gy_h = pri_h[0] if pri_h else (hx, hy)
                rangers_h = [u for u in (parsed["units"].get("Ranger") or []) if int(u["id"]) not in self.micro.retreating_ids]
                if not rangers_h:
                    return False
                rangers_h.sort(key=lambda u: (float(u["x"]) - gx_h) ** 2 + (float(u["y"]) - gy_h) ** 2)
                n_push_h = 2 if len(rangers_h) >= 3 else 1
                push_u = rangers_h[:n_push_h]
                push_ids = [int(u["id"]) for u in push_u]
                if isinstance(self.micro, NeuralTacticalMicro):
                    self.micro.set_unit_goals(push_ids, GOAL_CLEAR_PUSH, gx_h, gy_h, urgency=0.72, duration_s=6.0)
                    self.last_scout_reg = reg_i
                    self.last_scout_h = cur_h
                    return True
                near_r = push_u[0]
                dx, dy = gx_h - float(near_r["x"]), gy_h - float(near_r["y"])
                d = max(1.0, math.hypot(dx, dy))
                step = min(4.5, d)
                tx = float(np.clip(float(near_r["x"]) + dx / d * step, 8.0, self.n_cells - 8.0))
                ty = float(np.clip(float(near_r["y"]) + dy / d * step, 8.0, self.n_cells - 8.0))
                res = self.client.try_call(
                    "issue_command",
                    {"type": 2, "commandName": "ZX.Commands.Attack", "ids": [near_r["id"]], "x": tx, "y": ty},
                    timeout=5.0,
                )
                self.micro.notify_macro_order([near_r["id"]], duration_s=2.5)
                self.last_scout_reg = reg_i
                self.last_scout_h = cur_h
                return bool(res and res.get("dispatched"))

            scouts = self.micro.get_macro_squad(parsed, "scout")
            if not scouts:
                return False
            scout = scouts[0]
            dx, dy = rx - scout["x"], ry - scout["y"]
            d = max(1.0, math.hypot(dx, dy))
            tot_u_scout = sum(len(v) for v in (parsed.get("units") or {}).values())
            step = min(6.5 if tot_u_scout <= 5 else 12.0, d)
            tx = float(np.clip(scout["x"] + dx / d * step, 8.0, self.n_cells - 8.0))
            ty = float(np.clip(scout["y"] + dy / d * step, 8.0, self.n_cells - 8.0))
            res = self.client.try_call(
                "issue_command",
                {"type": 2, "commandName": "ZX.Commands.Attack", "ids": [scout["id"]], "x": tx, "y": ty},
                timeout=5.0,
            )
            self.micro.notify_macro_order([scout["id"]], duration_s=(2.0 if tot_u_scout <= 5 else 5.0))
            self.last_scout_reg = reg_i
            self.last_scout_h = cur_h
            return bool(res and res.get("dispatched"))

        if act_id == ACT_EXPAND_HOUSING:
            # Prefer in-place Tent -> Cottage -> StoneHouse upgrades when available (v24 0h batch: 3 upgrades)!
            upgs = obs.get("upgradeableHouses") or []
            if upgs:
                u_ids = [int(h["id"]) for h in upgs[:3]]
                res = self.client.try_call("batch_upgrade_probe", {"action": "batch_upgrade", "ids": u_ids}, timeout=6.0)
                if res and int(res.get("attempted", 0)) > 0:
                    return True
            self._last_housing_unaffordable = False
            eco_h = obs.get("economy") or {}
            g_h = float(eco_h.get("gold", 0.0))
            w_h = float(eco_h.get("wood", 0.0))
            s_h = float(eco_h.get("stone", 0.0))
            f_h = float(eco_h.get("foodFree", 0.0))
            e_h = float(eco_h.get("energyFree", 0.0))
            e_h_avail = e_h
            if float(eco_h.get("woodProd", 0.0)) <= 0.1 and len(b_dict.get("Sawmill", [])) == 0 and w_h < 30.0:
                e_h_avail = max(0.0, e_h - 4.0 * self.energy_mul)
            # Exact vanilla_zxrules_full.json housing costs (v24 0h surgical batch: 2 Tents / 2 Cottage / 2 StoneHouse)
            housing_tiers = (
                ("ZX.Entities.StoneHouse", 2, int(min(g_h // 300.0, w_h // 5.0, s_h // 10.0, f_h // 16.0, e_h_avail // max(1.0, 10.0 * self.energy_mul)))),
                ("ZX.Entities.CottageHouse", 2, int(min(g_h // 120.0, w_h // 12.0, f_h // 8.0, e_h_avail // max(1.0, 3.0 * self.energy_mul)))),
                ("ZX.Entities.TentHouse", 2, int(min(g_h // 30.0, f_h // 4.0, e_h_avail // max(1.0, 1.0 * self.energy_mul)))),
            )
            b_type = ""
            max_batch = 0
            for h_name, h_cap, h_aff in housing_tiers:
                if build_ready.get(h_name, False) and h_aff >= 1:
                    b_type = h_name
                    max_batch = min(h_cap, h_aff)
                    break
            if max_batch <= 0:
                self._last_housing_unaffordable = True
                return False
            cx_h, cy_h = (hx, hy) if reg_i == self.home_reg else (rx, ry)
            placed_h = 0
            for _ in range(max_batch):
                ok_one = self._try_place_near(cc_id, b_type, cx_h, cy_h, max_r=24, min_r=3, extra={"houseGrid": True})
                if not ok_one and reg_i != self.home_reg:
                    ok_one = self._try_place_near(cc_id, b_type, hx, hy, max_r=24, min_r=3, extra={"houseGrid": True})
                if ok_one:
                    placed_h += 1
                    time.sleep(0.08)
                else:
                    break
            return placed_h > 0

        if act_id == ACT_BUILD_FOOD:
            cx_f, cy_f = (hx, hy) if reg_i == self.home_reg else (rx, ry)
            if build_ready.get("ZX.Entities.Farm", False):
                if self._try_place_near(cc_id, "ZX.Entities.Farm", cx_f, cy_f, max_r=28, min_r=2, extra={"minFood": 16, "idealFood": 48}):
                    return True
                if self._try_place_near(cc_id, "ZX.Entities.Farm", hx, hy, max_r=34, min_r=3, extra={"minFood": 14, "idealFood": 44}):
                    return True
            if build_ready.get("ZX.Entities.FishermanCottage", False):
                if self._try_place_near(cc_id, "ZX.Entities.FishermanCottage", cx_f, cy_f, max_r=28, min_r=2, extra={"minFood": 10, "idealFood": 18}):
                    return True
            if build_ready.get("ZX.Entities.HunterCottage", False):
                if self._try_place_near(cc_id, "ZX.Entities.HunterCottage", cx_f, cy_f, max_r=28, min_r=2, extra={"minFood": 8, "idealFood": 18}):
                    return True
            return False

        if act_id == ACT_BUILD_WOOD:
            cx_w, cy_w = (hx, hy) if reg_i == self.home_reg else (rx, ry)
            ok = self._try_place_near(cc_id, "ZX.Entities.Sawmill", cx_w, cy_w, max_r=26, min_r=2, extra={"minWood": 5})
            if not ok:
                ok = self._try_place_near(cc_id, "ZX.Entities.Sawmill", cx_w, cy_w, max_r=28, min_r=2, extra={"minWood": 2})
            if not ok and reg_i != self.home_reg:
                ok = self._try_place_near(cc_id, "ZX.Entities.Sawmill", hx, hy, max_r=28, min_r=2, extra={"minWood": 2})
            return ok

        if act_id == ACT_BUILD_STONE:
            ok = self._try_place_near(cc_id, "ZX.Entities.Quarry", rx, ry, max_r=28, min_r=0, extra={"minStone": 2})
            if not ok:
                ok = self._try_place_near(cc_id, "ZX.Entities.Quarry", hx, hy, max_r=36, min_r=2, extra={"minStone": 2})
            if not ok:
                ok = self._try_place_near(cc_id, "ZX.Entities.Quarry", hx, hy, max_r=36, min_r=2, extra={"minStone": 1})
            return ok

        if act_id == ACT_BUILD_IRON:
            ok = self._try_place_near(cc_id, "ZX.Entities.Quarry", rx, ry, max_r=28, min_r=0, extra={"minIron": 2})
            if not ok:
                ok = self._try_place_near(cc_id, "ZX.Entities.Quarry", hx, hy, max_r=36, min_r=2, extra={"minIron": 2})
            if not ok:
                ok = self._try_place_near(cc_id, "ZX.Entities.Quarry", rx, ry, max_r=28, min_r=0, extra={"minIron": 1})
            if not ok:
                ok = self._try_place_near(cc_id, "ZX.Entities.Quarry", hx, hy, max_r=36, min_r=2, extra={"minIron": 1})
            return ok

        if act_id == ACT_BUILD_OIL:
            ok = self._try_place_near(cc_id, "ZX.Entities.OilPlatform", rx, ry, max_r=30, min_r=0, extra={"minOil": 1})
            if not ok:
                ok = self._try_place_near(cc_id, "ZX.Entities.OilPlatform", hx, hy, max_r=44, min_r=2, extra={"minOil": 1})
            return ok

        if act_id == ACT_EXPAND_TESLA:
            return self._place_tesla_in_region(cc_id, reg_i, parsed, net_inputs)

        if act_id == ACT_BUILD_POWER:
            eco_now = obs.get("economy") or {}
            if (
                build_ready.get("ZX.Entities.PowerPlant", False)
                and float(eco_now.get("workersFree", 0.0)) >= 12.0
                and float(eco_now.get("woodProd", 0.0)) >= 14.0
            ):
                if reg_i != self.home_reg and self._try_place_near(cc_id, "ZX.Entities.PowerPlant", rx, ry, max_r=26, min_r=2):
                    return True
                if self._try_place_near(cc_id, "ZX.Entities.PowerPlant", hx, hy, max_r=28, min_r=4):
                    return True
            want_mills = (
                2
                if (
                    float(eco_now.get("energyFree", 30.0)) < 20.0 * self.energy_mul
                    and float(eco_now.get("gold", 0.0)) >= 600.0
                    and float(eco_now.get("wood", 0.0)) >= 40.0
                    and float(eco_now.get("workersFree", 0.0)) >= 8.0
                )
                else 1
            )
            placed_m = 0
            for _ in range(want_mills):
                ok_m = self._try_place_near(cc_id, "ZX.Entities.MillWood", rx, ry, max_r=24, min_r=2)
                if not ok_m:
                    ok_m = self._try_place_near(cc_id, "ZX.Entities.MillWood", hx, hy, max_r=30, min_r=3)
                if ok_m:
                    placed_m += 1
                    time.sleep(0.08)
                else:
                    break
            return placed_m > 0

        if act_id == ACT_BUILD_TECH_FACILITY:
            fac_type = self._pick_next_facility(b_dict, build_ready)
            if fac_type is None:
                return False
            if reg_i != self.home_reg and self._try_place_near(cc_id, fac_type, rx, ry, max_r=26, min_r=2):
                return True
            return self._try_place_near(cc_id, fac_type, hx, hy, max_r=30, min_r=4)

        if act_id in (ACT_RESEARCH_ECON_TECH, ACT_RESEARCH_DEFENSE_TECH, ACT_RESEARCH_UNIT_TECH):
            plist = ECON_TECH_ORDER if act_id == ACT_RESEARCH_ECON_TECH else (DEF_TECH_ORDER if act_id == ACT_RESEARCH_DEFENSE_TECH else UNIT_TECH_ORDER)
            tc = self._pick_tech_cmd(obs.get("techCmds") or [], plist)
            if tc is None:
                return False
            res = self.client.try_call(
                "issue_command",
                {"type": 1, "commandName": tc["cmdName"], "ids": [int(tc["buildingId"])]},
                timeout=6.0,
            )
            if res and res.get("dispatched"):
                self._last_tech_start_h = cur_h
                self.techs_researched.append(f"D{obs['colonyDay']}:{tc['cmdName'].split('.')[-1]}")
                return True
            return False

        if act_id == ACT_BUILD_MILITARY_PROD:
            b_type = (
                "ZX.Entities.AdvancedUnitCenter"
                if (build_ready.get("ZX.Entities.AdvancedUnitCenter", False) and len(b_dict.get("AdvancedUnitCenter", [])) < 2)
                else "ZX.Entities.SoldiersCenter"
            )
            if reg_i != self.home_reg and self._try_place_near(cc_id, b_type, rx, ry, max_r=24, min_r=2):
                return True
            return self._try_place_near(cc_id, b_type, hx, hy, max_r=24, min_r=5)

        if act_id == ACT_BUILD_VISION_TOWER:
            if build_ready.get("ZX.Entities.RadarTower", False):
                return self._try_place_near(cc_id, "ZX.Entities.RadarTower", rx, ry, max_r=22, min_r=2)
            if build_ready.get("ZX.Entities.LookoutTower", False):
                return self._try_place_near(cc_id, "ZX.Entities.LookoutTower", rx, ry, max_r=22, min_r=2)
            tc_lk = self._pick_tech_cmd(obs.get("techCmds") or [], ["ZX.Commands.TechLookoutTower"])
            if tc_lk is not None:
                res_lk = self.client.try_call(
                    "issue_command",
                    {"type": 1, "commandName": tc_lk["cmdName"], "ids": [int(tc_lk["buildingId"])]},
                    timeout=6.0,
                )
                if res_lk and res_lk.get("dispatched"):
                    self._last_tech_start_h = cur_h
                    self.techs_researched.append(f"D{obs['colonyDay']}:TechLookoutTower")
                    return True
            return False

        if act_id in (ACT_TRAIN_RANGER, ACT_TRAIN_SOLDIER, ACT_TRAIN_SNIPER, ACT_TRAIN_HEAVY_AOE):
            eco_tr = obs.get("economy") or {}
            g_tr = float(eco_tr.get("gold", 0.0))
            w_tr = float(eco_tr.get("wood", 0.0))
            i_tr = float(eco_tr.get("iron", 0.0))
            o_tr = float(eco_tr.get("oil", 0.0))
            f_tr = float(eco_tr.get("foodFree", 0.0))
            wk_tr = float(eco_tr.get("workersFree", 0.0))
            if act_id == ACT_TRAIN_HEAVY_AOE:
                prod_b = [b for b in b_dict.get("AdvancedUnitCenter", []) if b["enabled"]]
                u_type = "ZX.Entities.Thanatos"
                max_aff = int(min(g_tr // 600.0, i_tr // 10.0, o_tr // 20.0, f_tr // 2.0, wk_tr // 1.0))
            else:
                prod_b = [b for b in b_dict.get("SoldiersCenter", []) if b["enabled"]]
                if act_id == ACT_TRAIN_RANGER:
                    u_type = "ZX.Entities.Ranger"
                    max_aff = int(min(g_tr // 120.0, w_tr // 2.0, wk_tr // 1.0))
                elif act_id == ACT_TRAIN_SOLDIER:
                    u_type = "ZX.Entities.SoldierRegular"
                    max_aff = int(min(g_tr // 240.0, i_tr // 2.0, f_tr // 1.0, wk_tr // 1.0))
                else:
                    u_type = "ZX.Entities.Sniper"
                    max_aff = int(min(g_tr // 300.0, w_tr // 2.0, i_tr // 2.0, f_tr // 1.0, wk_tr // 1.0))
            if not prod_b or max_aff < 1:
                return False
            # v24 1:1 parity with surrogate_env.py: 1 & 2 Barracks both cap at 3/click (4 for 3+ Barracks; 2..3 Heavy),
            # bounded by exact 5-slot queue room & affordability, round-robin across Barracks!
            cur_q_cnt = int(obs.get("trainQueueCount", 0))
            tot_prod_slots = (
                len([b for b in b_dict.get("SoldiersCenter", []) if b["enabled"]])
                + len([b for b in b_dict.get("AdvancedUnitCenter", []) if b["enabled"]])
            ) * 5
            q_room_live = max(1, tot_prod_slots - cur_q_cnt)
            if act_id == ACT_TRAIN_HEAVY_AOE:
                rax_cap_live = 3 if len(prod_b) >= 2 else 2
            else:
                rax_cap_live = 4 if len(prod_b) >= 3 else 3
            n_want = max(1, min(rax_cap_live, q_room_live, max_aff))
            dispatched = 0
            for _ in range(n_want):
                b = prod_b[self._train_rr_idx % len(prod_b)]
                self._train_rr_idx = (self._train_rr_idx + 1) % max(1, len(prod_b))
                r_tr = self.client.try_call("train_unit", {"barracksId": b["id"], "unitType": u_type}, timeout=5.0)
                if r_tr and r_tr.get("dispatched"):
                    dispatched += 1
            return dispatched > 0

        if act_id == ACT_FORTIFY_CHOKEPOINT:
            cx, cy = float(self.chk_static[chk_i, 1]), float(self.chk_static[chk_i, 2])
            turret_ready = any(
                build_ready.get(t, False)
                for t in ("ZX.Entities.Executor", "ZX.Entities.ShockingTower", "ZX.Entities.Ballista")
            )
            chk_ang = math.atan2(cy - hy, cx - hx)
            is_wave_flank = bool(
                self._last_wave_active
                and (
                    self._last_wave_all_dir
                    or (self._last_wave_ang is not None and (0.5 + 0.5 * math.cos(chk_ang - self._last_wave_ang)) >= 0.65)
                )
            )
            is_late_seal = (cur_h / max(1.0, self.max_hours)) >= 0.65
            needs_wall_here = is_late_seal or is_wave_flank

            anchors_r: List[Tuple[float, float, float]] = [(self.home_xy[0], self.home_xy[1], 11.0)]
            for tw in (parsed["buildings"].get("EnergyWoodTower") or []):
                if tw.get("enabled"):
                    anchors_r.append((float(tw["x"]), float(tw["y"]), 9.0))
            ax, ay, a_rad = min(anchors_r, key=lambda p: (p[0] - cx) ** 2 + (p[1] - cy) ** 2)
            d_a = math.hypot(cx - ax, cy - ay)

            def _project_perimeter_pt() -> Tuple[float, float]:
                if d_a <= a_rad:
                    return cx, cy
                ux_o, uy_o = (cx - ax) / max(1.0, d_a), (cy - ay) / max(1.0, d_a)
                edge_d = max(4.0, a_rad - 1.5)
                px_t, py_t = ax + ux_o * edge_d, ay + uy_o * edge_d
                if math.hypot(px_t - hx, py_t - hy) < 7.0:
                    dx_hc, dy_hc = cx - hx, cy - hy
                    d_hc = max(1.0, math.hypot(dx_hc, dy_hc))
                    px_t, py_t = hx + (dx_hc / d_hc) * 9.5, hy + (dy_hc / d_hc) * 9.5
                return px_t, py_t

            def _try_bridge_tesla_toward_choke() -> bool:
                if not build_ready.get("ZX.Entities.EnergyWoodTower", False):
                    return False
                all_tes_c = [(float(tw["x"]), float(tw["y"])) for tw in (parsed["buildings"].get("EnergyWoodTower") or [])]
                ux_t, uy_t = (cx - ax) / max(1.0, d_a), (cy - ay) / max(1.0, d_a)
                for step_t in (10.5, 9.0, 12.0, 7.5):
                    px_e = float(np.clip(ax + ux_t * min(step_t, d_a), 8.0, self.n_cells - 8.0))
                    py_e = float(np.clip(ay + uy_t * min(step_t, d_a), 8.0, self.n_cells - 8.0))
                    if math.hypot(px_e - hx, py_e - hy) < 7.5:
                        continue
                    if any((px_e - ox) ** 2 + (py_e - oy) ** 2 < 36.0 for ox, oy in all_tes_c):
                        continue
                    if self._try_place_near(cc_id, "ZX.Entities.EnergyWoodTower", px_e, py_e, max_r=6, min_r=0):
                        # Keep choke eligible once the new Tesla finishes powering it!
                        self.last_wall_chk_h[chk_i] = cur_h - 6.0
                        return True
                return False

            # Mode 1 — Peacetime Midgame Perimeter Outpost (NO premature cliff-to-cliff walls!):
            # Deploy standalone outer Ballista/Shock/Executor OR WatchTowerWood!
            if not needs_wall_here:
                px_t, py_t = _project_perimeter_pt()
                placed_outpost = False
                if d_a > a_rad + 2.5 and _try_bridge_tesla_toward_choke():
                    return True
                if turret_ready:
                    d_hc_m = max(1.0, math.hypot(cx - hx, cy - hy))
                    sec_x = float(np.clip(hx + ((cx - hx) / d_hc_m) * 12.5, 8.0, self.n_cells - 8.0))
                    sec_y = float(np.clip(hy + ((cy - hy) / d_hc_m) * 12.5, 8.0, self.n_cells - 8.0))
                    for twr_t in ("ZX.Entities.Executor", "ZX.Entities.ShockingTower", "ZX.Entities.Ballista"):
                        if build_ready.get(twr_t, False):
                            if self._try_place_near(cc_id, twr_t, px_t, py_t, max_r=11, min_r=0):
                                placed_outpost = True
                                break
                            if self._try_place_near(cc_id, twr_t, 0.5 * (px_t + hx), 0.5 * (py_t + hy), max_r=16, min_r=5):
                                placed_outpost = True
                                break
                            if self._try_place_near(cc_id, twr_t, sec_x, sec_y, max_r=14, min_r=4):
                                placed_outpost = True
                                break
                elif build_ready.get("ZX.Entities.WatchTowerWood", False) and float(parsed["chk_wt_cnt"][chk_i]) < 1.0:
                    placed_outpost = self._try_place_near(cc_id, "ZX.Entities.WatchTowerWood", px_t, py_t, max_r=10, min_r=0)
                if (not placed_outpost) and d_a > a_rad + 0.5 and _try_bridge_tesla_toward_choke():
                    return True
                self.last_wall_chk_h[chk_i] = cur_h
                return placed_outpost

            # Mode 2 — Wave 1-2 Early Emergency TrapStakes Carpet (`def_tech == 0`, no Ballista yet!):
            if is_wave_flank and (not is_late_seal) and (not turret_ready):
                if build_ready.get("ZX.Entities.TrapStakes", False) and float(parsed["chk_trap_hp"][chk_i]) < 300.0:
                    px_t, py_t = _project_perimeter_pt()
                    tr_res = self.client.try_call(
                        "ai_place_trap_patch",
                        {
                            "trapType": "ZX.Entities.TrapStakes",
                            "builderId": cc_id,
                            "x": px_t,
                            "y": py_t,
                            "width": 4,
                            "height": 3,
                            "maxTraps": 12,
                        },
                        timeout=6.0,
                    )
                    if tr_res and tr_res.get("ok"):
                        self.last_wall_chk_h[chk_i] = cur_h
                        return True
                else:
                    t_stakes = self._pick_tech_cmd(obs.get("techCmds") or [], ("ZX.Commands.TechTrapStakes",))
                    if t_stakes is not None and self._last_hrs_to_wave >= 6.0:
                        r_st = self.client.try_call(
                            "issue_command",
                            {"type": 1, "commandName": t_stakes["cmdName"], "ids": [int(t_stakes["buildingId"])]},
                            timeout=5.0,
                        )
                        if r_st and r_st.get("dispatched"):
                            self.techs_researched.append(f"D{obs['colonyDay']}:{t_stakes['cmdName'].split('.')[-1]}")
                            self.last_wall_chk_h[chk_i] = cur_h - 10.0
                            return True

            # Mode 3 — Wave-Time Emergency Walling OR Pre-Final-Swarm (`prog >= 0.65`) Full Sealing!
            if d_a > a_rad + 0.5:
                # Choke is outside current EnergyGrid: bridge an EnergyWoodTower toward the choke first so walls & turrets unlock!
                if _try_bridge_tesla_toward_choke():
                    return True
                if not turret_ready:
                    self.last_wall_chk_h[chk_i] = cur_h - 4.0
                    return False
                twr_x, twr_y = _project_perimeter_pt()
                d_hc_3 = max(1.0, math.hypot(cx - hx, cy - hy))
                sec3_x = float(np.clip(hx + ((cx - hx) / d_hc_3) * 12.5, 8.0, self.n_cells - 8.0))
                sec3_y = float(np.clip(hy + ((cy - hy) / d_hc_3) * 12.5, 8.0, self.n_cells - 8.0))
                placed_turret = False
                for twr_t in ("ZX.Entities.Executor", "ZX.Entities.ShockingTower", "ZX.Entities.Ballista"):
                    if build_ready.get(twr_t, False):
                        if self._try_place_near(cc_id, twr_t, twr_x, twr_y, max_r=11, min_r=0):
                            placed_turret = True
                            break
                        if self._try_place_near(cc_id, twr_t, 0.5 * (twr_x + hx), 0.5 * (twr_y + hy), max_r=16, min_r=5):
                            placed_turret = True
                            break
                        if self._try_place_near(cc_id, twr_t, sec3_x, sec3_y, max_r=14, min_r=4):
                            placed_turret = True
                            break
                self.last_wall_chk_h[chk_i] = cur_h
                return placed_turret

            dx_c, dy_c = hx - cx, hy - cy
            d_c = max(1.0, math.hypot(dx_c, dy_c))
            ux_in, uy_in = dx_c / d_c, dy_c / d_c

            wall_t = "ZX.Entities.WallStone" if build_ready.get("ZX.Entities.WallStone", False) else "ZX.Entities.WallWood"
            gate_t = (
                "ZX.Entities.GateStone" if build_ready.get("ZX.Entities.GateStone", False)
                else ("ZX.Entities.GateWood" if build_ready.get("ZX.Entities.GateWood", False) else "")
            )
            w_probe = self.client.try_call(
                "ai_local_grid_48",
                {"buildingType": wall_t, "cx": float(cx), "cy": float(cy), "maxRadius": 14},
                timeout=6.0,
            )
            seg: Optional[Dict[str, Any]] = None
            if w_probe and w_probe.get("ok") and int(w_probe.get("legalCount", 0)) > 0:
                cand_pts: List[Tuple[float, float]] = []
                if self.placer is not None and self._last_obs is not None:
                    w_pick = self.placer.select_spot(
                        w_probe, wall_t, parsed, self._last_obs, days_to_win=self.days_to_win, top_k=24, macro_ort_inputs=self._last_macro_ort_in
                    )
                    if w_pick and w_pick.get("found"):
                        cand_pts.extend(w_pick.get("candidates") or [(float(w_pick["x"]), float(w_pick["y"]))])
                cand_pts.append((float(cx), float(cy)))
                for px_w, py_w in cand_pts:
                    seg = find_anchored_wall_line(w_probe, parsed, px_w, py_w, self.home_xy, min_cc_dist=9.0, min_span=2, max_span=18)
                    if seg is not None:
                        break

            placed_any = False
            if seg is not None:
                w_res = self.client.try_call(
                    "ai_place_wall_line",
                    {
                        "wallType": wall_t,
                        "gateType": gate_t,
                        "builderId": cc_id,
                        "x1": seg["x1"],
                        "y1": seg["y1"],
                        "x2": seg["x2"],
                        "y2": seg["y2"],
                        "maxWalls": min(18, int(seg["span"])),
                    },
                    timeout=8.0,
                )
                placed_any = bool(w_res and w_res.get("ok"))
                if placed_any:
                    cx, cy = float(seg["mid_x"]), float(seg["mid_y"])
                    dx_c, dy_c = hx - cx, hy - cy
                    d_c = max(1.0, math.hypot(dx_c, dy_c))
                    ux_in, uy_in = dx_c / d_c, dy_c / d_c
            if not placed_any and float(parsed["chk_wall_tier"][chk_i]) < 0.5 and not turret_ready:
                self.last_wall_chk_h[chk_i] = cur_h
                return False

            if placed_any or float(parsed["chk_wall_tier"][chk_i]) >= 0.5 or turret_ready:
                offset_in = 4.5 if (placed_any or float(parsed["chk_wall_tier"][chk_i]) >= 0.5) else 2.5
                twr_x = cx + ux_in * offset_in
                twr_y = cy + uy_in * offset_in
                for twr_t in ("ZX.Entities.Executor", "ZX.Entities.ShockingTower", "ZX.Entities.Ballista"):
                    if build_ready.get(twr_t, False):
                        if self._try_place_near(cc_id, twr_t, twr_x, twr_y, max_r=11, min_r=0):
                            placed_any = True
                            break
                        if self._try_place_near(cc_id, twr_t, 0.5 * (twr_x + hx), 0.5 * (twr_y + hy), max_r=16, min_r=5):
                            placed_any = True
                            break
            self.last_wall_chk_h[chk_i] = cur_h
            return placed_any

        if act_id == ACT_GARRISON_CHOKEPOINT:
            wave_imm = bool(
                self._last_wave_active
                or (self._last_hrs_to_wave <= 10.0 and self._last_wave_ang is not None)
                or self._last_hrs_to_wave <= 6.0
            )
            squad = self.micro.get_macro_squad(parsed, "garrison", wave_imminent=wave_imm)
            if not squad:
                return False
            cx, cy = float(self.chk_static[chk_i, 1]), float(self.chk_static[chk_i, 2])
            dx, dy = hx - cx, hy - cy
            d = max(1.0, math.hypot(dx, dy))
            tx = float(np.clip(cx + dx / d * 5.0, 8.0, self.n_cells - 8.0))
            ty = float(np.clip(cy + dy / d * 5.0, 8.0, self.n_cells - 8.0))
            s_ids = [int(u["id"]) for u in squad]
            res = self.client.try_call(
                "issue_command",
                {"type": 2, "commandName": "ZX.Commands.Attack", "ids": s_ids, "x": tx, "y": ty},
                timeout=5.0,
            )
            self.micro.notify_macro_order(s_ids, duration_s=8.0)
            if isinstance(self.micro, NeuralTacticalMicro):
                if wave_imm:
                    # Active/imminent wave: recall all clearing squads and rally the full army to the threatened choke!
                    self.active_clear_squads.clear()
                    self.active_clear_reg = -1
                    self.micro.clear_unit_goals()
                    self.micro.set_macro_goal(
                        GOAL_GARRISON_CHOKE,
                        tx,
                        ty,
                        urgency=0.95,
                        is_wave=True,
                    )
                else:
                    # Peacetime garrison (`live_run71e` fix!): route ONLY the surplus reserve slice `s_ids`
                    # via `set_unit_goals` so perimeter guards stay on `GOAL_PATROL_DEFEND` across ALL flanks!
                    self.micro.set_unit_goals(s_ids, GOAL_GARRISON_CHOKE, tx, ty, urgency=0.70, duration_s=28.0)
            else:
                if wave_imm:
                    self.active_clear_squads.clear()
                    self.active_clear_reg = -1
            self.garrisoned_chk = chk_i
            self.last_garrison_h = cur_h
            return bool(res and res.get("dispatched"))

        if act_id == ACT_CLEAR_REGION:
            if self._v23_mode:
                # v23 Completely Free Multi-Squad Clearing (`K_SQUADS = 6`, per-unit `set_unit_goals`!)
                all_c = [
                    u for u in self.micro._collect_all_units(parsed)
                    if int(u["id"]) not in self.micro.retreating_ids
                ]
                if not all_c:
                    return False
                live_by_id = {int(u["id"]): u for u in all_c}
                assigned_other: set[int] = set()
                for sr_k, sq_i in self.active_clear_squads.items():
                    if sr_k != reg_i:
                        assigned_other.update(int(uid) for uid in (sq_i.get("unit_ids") or []) if int(uid) in live_by_id)
                cur_same_ids = [
                    int(uid) for uid in (self.active_clear_squads.get(reg_i, {}).get("unit_ids") or [])
                    if int(uid) in live_by_id
                ]
                free_pool = [u for u in all_c if int(u["id"]) not in assigned_other and int(u["id"]) not in set(cur_same_ids)]
                free_pool.sort(key=lambda u: (float(u["x"]) - rx) ** 2 + (float(u["y"]) - ry) ** 2)

                new_ids: List[int] = []
                if reg_i in self.active_clear_squads and cur_same_ids:
                    n_add = max(1, len(free_pool) // 2) if len(free_pool) >= 2 else 0
                    new_ids = list(cur_same_ids) + [int(u["id"]) for u in free_pool[:n_add]]
                else:
                    if len(self.active_clear_squads) >= 6:
                        smallest_r = min(self.active_clear_squads.keys(), key=lambda r_k: len(self.active_clear_squads[r_k].get("unit_ids") or []))
                        rel_ids = [int(uid) for uid in (self.active_clear_squads.pop(smallest_r).get("unit_ids") or []) if int(uid) in live_by_id]
                        if isinstance(self.micro, NeuralTacticalMicro) and rel_ids:
                            self.micro.clear_unit_goals(rel_ids)
                        free_pool.extend(live_by_id[uid] for uid in rel_ids if uid not in {int(u["id"]) for u in free_pool})
                        free_pool.sort(key=lambda u: (float(u["x"]) - rx) ** 2 + (float(u["y"]) - ry) ** 2)
                    if len(free_pool) >= 4:
                        n_take = max(2, len(free_pool) // 2)
                        new_ids = [int(u["id"]) for u in free_pool[:n_take]]
                    elif len(free_pool) >= 2:
                        new_ids = [int(u["id"]) for u in free_pool[:2]]
                    elif len(free_pool) == 1:
                        new_ids = [int(free_pool[0]["id"])]
                    elif self.active_clear_squads:
                        big_r = max(self.active_clear_squads.keys(), key=lambda r_k: len(self.active_clear_squads[r_k].get("unit_ids") or []))
                        big_ids = [int(uid) for uid in (self.active_clear_squads[big_r].get("unit_ids") or []) if int(uid) in live_by_id]
                        if len(big_ids) >= 4:
                            big_ids.sort(key=lambda uid: (float(live_by_id[uid]["x"]) - rx) ** 2 + (float(live_by_id[uid]["y"]) - ry) ** 2)
                            half_n = len(big_ids) // 2
                            new_ids = big_ids[:half_n]
                            self.active_clear_squads[big_r]["unit_ids"] = big_ids[half_n:]
                if not new_ids:
                    return False
                combat = [live_by_id[uid] for uid in new_ids if uid in live_by_id]
                mx = float(np.mean([u["x"] for u in combat]))
                my = float(np.mean([u["y"] for u in combat]))
                dx, dy = rx - mx, ry - my
                d = max(1.0, math.hypot(dx, dy))
                step = min(13.0, d)
                tx = float(np.clip(mx + dx / d * step, 8.0, self.n_cells - 8.0))
                ty = float(np.clip(my + dy / d * step, 8.0, self.n_cells - 8.0))
                res = self.client.try_call(
                    "issue_command",
                    {"type": 2, "commandName": "ZX.Commands.Attack", "ids": new_ids, "x": tx, "y": ty},
                    timeout=5.0,
                )
                self.micro.notify_macro_order(new_ids, duration_s=5.0)
                if isinstance(self.micro, NeuralTacticalMicro):
                    self.micro.set_unit_goals(new_ids, GOAL_CLEAR_PUSH, tx, ty, urgency=0.70, duration_s=24.0)
                self.active_clear_squads[reg_i] = {"unit_ids": new_ids, "tx": tx, "ty": ty, "started_h": cur_h}
                self.active_clear_reg = reg_i
                self.last_clear_order_h = cur_h
                return bool(res and res.get("dispatched"))

            combat = self.micro.get_macro_squad(parsed, "clear")
            if len(combat) < 3:
                return False
            mx = float(np.mean([u["x"] for u in combat]))
            my = float(np.mean([u["y"] for u in combat]))
            dx, dy = rx - mx, ry - my
            d = max(1.0, math.hypot(dx, dy))
            step = min(13.0, d)
            tx = float(np.clip(mx + dx / d * step, 8.0, self.n_cells - 8.0))
            ty = float(np.clip(my + dy / d * step, 8.0, self.n_cells - 8.0))
            c_ids = [int(u["id"]) for u in combat]
            res = self.client.try_call(
                "issue_command",
                {"type": 2, "commandName": "ZX.Commands.Attack", "ids": c_ids, "x": tx, "y": ty},
                timeout=5.0,
            )
            self.micro.notify_macro_order(c_ids, duration_s=6.0)
            if isinstance(self.micro, NeuralTacticalMicro):
                self.micro.set_unit_goals(c_ids, GOAL_CLEAR_PUSH, tx, ty, urgency=0.65, duration_s=24.0)
            self.active_clear_reg = reg_i
            self.last_clear_order_h = cur_h
            return bool(res and res.get("dispatched"))

        if act_id == ACT_RETREAT_SILENCE:
            if self._v23_mode and self.active_clear_squads:
                live_u_ids_r = {int(u["id"]) for u in self.micro._collect_all_units(parsed)}
                ret_reg = reg_i if reg_i in self.active_clear_squads else max(
                    self.active_clear_squads.keys(), key=lambda rk: float(self.reg_noi_ema[rk]) if 0 <= rk < MAX_REGIONS else 0.0
                )
                sq_pop = self.active_clear_squads.pop(ret_reg, None)
                s_ids = [int(uid) for uid in ((sq_pop or {}).get("unit_ids") or []) if int(uid) in live_u_ids_r]
                self.active_clear_reg = next(iter(self.active_clear_squads.keys()), -1)
                if not s_ids:
                    return False
                res = self.client.try_call("move_units", {"ids": s_ids, "x": hx, "y": hy}, timeout=5.0)
                self.micro.notify_macro_order(s_ids, duration_s=4.0)
                if isinstance(self.micro, NeuralTacticalMicro):
                    self.micro.set_unit_goals(s_ids, GOAL_RETREAT_SILENCE, hx, hy, urgency=0.90, duration_s=10.0)
                self._retreat_until_h = cur_h + 4.0
                self._last_retreat_h = cur_h
                return bool(res and res.get("dispatched"))

            squad = self.micro.get_macro_squad(parsed, "retreat")
            if not squad:
                return False
            s_ids = [int(u["id"]) for u in squad]
            res = self.client.try_call("move_units", {"ids": s_ids, "x": hx, "y": hy}, timeout=5.0)
            self.micro.notify_macro_order(s_ids, duration_s=4.0)
            if isinstance(self.micro, NeuralTacticalMicro):
                self.micro.set_macro_goal(GOAL_RETREAT_SILENCE, hx, hy, urgency=0.90, is_wave=False)
            self._retreat_until_h = cur_h + 4.0
            self._last_retreat_h = cur_h
            self.active_clear_reg = -1
            return bool(res and res.get("dispatched"))

        if act_id == ACT_PAUSE_FACILITY:
            # Exact `ZXRules.dat` `CanBeDisabled=Y`: ONLY Quarry / AdvancedQuarry / Sawmill / OilPlatform!
            cand_p: Optional[Tuple[Dict[str, Any], float, float, int]] = None
            ext_specs = (
                ("Quarry", 4.0, 4.0),
                ("AdvancedQuarry", 6.0, 15.0),
                ("Sawmill", 4.0, 4.0),
                ("OilPlatform", 10.0, 30.0),
            )
            for ext_n, ewk, een in ext_specs:
                en_ext = [
                    b for b in (b_dict.get(ext_n) or [])
                    if bool(b.get("enabled")) and int(b["id"]) > 0 and self._nearest_reg(float(b["x"]), float(b["y"])) == reg_i
                ]
                if en_ext:
                    chosen_b = min(en_ext, key=lambda b: (float(b["x"]) - rx) ** 2 + (float(b["y"]) - ry) ** 2)
                    cand_p = (chosen_b, ewk, een, self._nearest_reg(float(chosen_b["x"]), float(chosen_b["y"])))
                    break
            if cand_p is None:
                for ext_n, ewk, een in ext_specs:
                    en_ext = [b for b in (b_dict.get(ext_n) or []) if bool(b.get("enabled")) and int(b["id"]) > 0]
                    if en_ext:
                        chosen_b = min(en_ext, key=lambda b: (float(b["x"]) - rx) ** 2 + (float(b["y"]) - ry) ** 2)
                        cand_p = (chosen_b, ewk, een, self._nearest_reg(float(chosen_b["x"]), float(chosen_b["y"])))
                        break
            if cand_p is None:
                return False
            tb, rwk, ren, b_reg = cand_p
            res_p = self.client.try_call(
                "issue_command",
                {"type": 1, "commandName": "ZX.Commands.PauseProduction", "ids": [int(tb["id"])]},
                timeout=5.0,
            )
            if res_p and res_p.get("dispatched"):
                self._paused_bldg_ids[int(tb["id"])] = {"type": tb["type"], "wk": rwk, "eng": ren, "reg": int(b_reg)}
                self._last_pause_toggle_h = cur_h
                return True
            return False

        if act_id == ACT_RESUME_FACILITY:
            eco_rs = obs.get("economy") or {}
            wk_rs = float(eco_rs.get("workersFree", 0.0))
            en_rs = float(eco_rs.get("energyFree", 0.0))
            # Match simulator priority: resume Sawmill -> Quarry -> AdvancedQuarry -> OilPlatform in target region
            type_prio = {"Sawmill": 0, "Quarry": 1, "AdvancedQuarry": 2, "OilPlatform": 3}
            aff_cands: List[Tuple[int, int, int, Dict[str, Any]]] = []
            for pid, pinfo in self._paused_bldg_ids.items():
                rwk = float(pinfo.get("wk", 4.0))
                ren = float(pinfo.get("eng", 4.0)) * self.energy_mul
                if wk_rs >= rwk and en_rs >= ren:
                    reg_miss = 0 if int(pinfo.get("reg", -1)) == reg_i else 1
                    aff_cands.append((reg_miss, type_prio.get(str(pinfo.get("type", "")), 9), int(pid), pinfo))
            if not aff_cands:
                return False
            aff_cands.sort(key=lambda x: (x[0], x[1]))
            chosen_pid = aff_cands[0][2]
            res_r = self.client.try_call(
                "issue_command",
                {"type": 1, "commandName": "ZX.Commands.ResumeProduction", "ids": [chosen_pid]},
                timeout=5.0,
            )
            if res_r and res_r.get("dispatched"):
                self._paused_bldg_ids.pop(chosen_pid, None)
                self._last_pause_toggle_h = cur_h
                return True
            return False

        return False

    def _refresh_wave_alert(
        self, obs: Dict[str, Any], cur_hours: float
    ) -> Tuple[float, bool, Optional[float], bool, Optional[Tuple[float, float]]]:
        """Updates UI-honest wave countdown & minimap red-skull state on EVERY micro/macro tick (<0.01 ms)."""
        wa = obs.get("waveAlert") or {}
        skulls = wa.get("minimapSkulls") or []
        cd_active = bool(wa.get("countdownActive", False))
        cd_hrs = float(wa.get("countdownHoursLeft", -1.0))
        is_all_dir = bool(wa.get("isAllDirections", False))
        ann_vec = wa.get("announcedVec") or [0.0, 0.0]
        next_sw_day = int(wa.get("nextSwarmDay", -1))

        hrs_to_wave = 240.0
        wave_ang_est: Optional[float] = None
        wave_active_now = False
        skull_xy: Optional[Tuple[float, float]] = None
        hx_w, hy_w = self.home_xy

        if len(skulls) > 0:
            wave_active_now = True
            hrs_to_wave = 0.0
            nearest_sk = min(skulls, key=lambda s: (float(s["x"]) - hx_w) ** 2 + (float(s["y"]) - hy_w) ** 2)
            skull_xy = (float(nearest_sk["x"]), float(nearest_sk["y"]))
            dx_s, dy_s = skull_xy[0] - hx_w, skull_xy[1] - hy_w
            if math.hypot(dx_s, dy_s) >= 2.0:
                wave_ang_est = math.atan2(dy_s, dx_s)
        elif cd_active:
            wave_active_now = True
            hrs_to_wave = max(0.0, cd_hrs) if cd_hrs >= 0.0 else 8.0
            if (not is_all_dir) and len(ann_vec) >= 2 and math.hypot(float(ann_vec[0]), float(ann_vec[1])) > 0.1:
                wave_ang_est = math.atan2(float(ann_vec[1]), float(ann_vec[0]))
        else:
            if next_sw_day > 0:
                hrs_to_wave = min(240.0, max(0.0, next_sw_day * 24.0 - cur_hours))
            else:
                for wh in self.wave_hours:
                    if wh > cur_hours:
                        hrs_to_wave = min(240.0, wh - cur_hours)
                        break

        if wave_active_now and (not self._prev_wave_active):
            self.last_wall_chk_h.clear()
            self.failed_act_cooldown_h.pop(ACT_GARRISON_CHOKEPOINT, None)
            self.failed_act_cooldown_h.pop(ACT_FORTIFY_CHOKEPOINT, None)
        self._prev_wave_active = wave_active_now
        self._last_hrs_to_wave = hrs_to_wave
        self._last_wave_active = wave_active_now
        self._last_wave_ang = wave_ang_est
        self._last_wave_all_dir = is_all_dir
        self._last_minimap_skull_xy = skull_xy
        return hrs_to_wave, wave_active_now, wave_ang_est, is_all_dir, skull_xy

    def run_reactive_defense_micro(self, obs: Dict[str, Any], parsed: Dict[str, Any]) -> Dict[str, int]:
        """Delegates live tactical control to `NeuralTacticalMicro` (when loaded) or `UnlimitedTacticalMicro`."""
        cur_h = _cur_colony_hours(obs)
        self._refresh_wave_alert(obs, cur_h)
        # Clear stale peacetime garrison/clear macro goals & prune expired/dead v23 multi-squads!
        if self.garrisoned_chk >= 0 and (not self._last_wave_active) and self._last_hrs_to_wave > 24.0 and (cur_h - self.last_garrison_h) >= 16.0:
            self.garrisoned_chk = -1
        if self.active_clear_squads:
            live_ids_pr = {int(u["id"]) for u in self.micro._collect_all_units(parsed)}
            for sr_p in list(self.active_clear_squads.keys()):
                sq_p = self.active_clear_squads[sr_p]
                alive_sq = [int(uid) for uid in (sq_p.get("unit_ids") or []) if int(uid) in live_ids_pr]
                expired_sq = (cur_h - float(sq_p.get("started_h", cur_h))) >= 24.0
                if (not alive_sq) or expired_sq or self._last_wave_active:
                    if isinstance(self.micro, NeuralTacticalMicro) and alive_sq:
                        self.micro.clear_unit_goals(alive_sq)
                    self.active_clear_squads.pop(sr_p, None)
                else:
                    sq_p["unit_ids"] = alive_sq
            self.active_clear_reg = next(iter(self.active_clear_squads.keys()), -1)
        elif self.active_clear_reg >= 0 and (cur_h - self.last_clear_order_h) >= 24.0:
            self.active_clear_reg = -1
        # Keep enabled midgame WatchTowers manned (1 sentry per empty tower within 22 cells of THAT tower!)
        wt_enabled = [
            b for bt in ("WatchTowerWood", "WatchTowerStone")
            for b in (parsed["buildings"].get(bt) or [])
            if b.get("enabled")
        ]
        n_units = sum(len(v) for v in parsed["units"].values())
        if wt_enabled and n_units >= 8 and (cur_h - self._last_tower_gar_h) >= 24.0:
            self._last_tower_gar_h = cur_h
            all_u_gar = [u for u in self.micro._collect_all_units(parsed) if int(u["id"]) not in self.micro.retreating_ids]
            used_u_gar: set[int] = set()
            for wt_b in wt_enabled:
                wx, wy = float(wt_b["x"]), float(wt_b["y"])
                local_u = [
                    int(u["id"]) for u in all_u_gar
                    if int(u["id"]) not in used_u_gar
                    and (float(u["x"]) - wx) ** 2 + (float(u["y"]) - wy) ** 2 <= 484.0
                ]
                if not local_u:
                    continue
                res_tg = self.client.try_call(
                    "tower_garrison",
                    {
                        "onePerEmpty": True,
                        "radius": 22.0,
                        "ignoreRadiusForPair": False,
                        "towerIds": [int(wt_b["id"])],
                        "unitIds": local_u,
                    },
                    timeout=4.0,
                )
                if res_tg and int(res_tg.get("totalAssigned", 0)) > 0:
                    assigned_ids = [int(x) for x in (res_tg.get("assignedUnitIds") or [])]
                    if assigned_ids:
                        used_u_gar.update(assigned_ids)
                        now_gar_t = float(obs["gameTimeMs"]) / 1000.0 if obs.get("gameTimeMs") is not None else None
                        self.micro.notify_macro_order(assigned_ids, duration_s=4.0, now_t=now_gar_t)

        if isinstance(self.micro, NeuralTacticalMicro):
            self.micro.is_wave = 1.0 if self._last_wave_active else 0.0
            if (
                (not self._last_wave_active)
                and self._last_hrs_to_wave > 24.0
                and self.active_clear_reg < 0
                and self.garrisoned_chk < 0
                and cur_h >= self._retreat_until_h
            ):
                # Respect `self.micro._goal_expire_t` (`duration_s=14.0` set by `Scout_Frontier(home_reg)`):
                # NEVER force GOAL_CLEAR_PUSH back on for 8 full game hours after the timed pulse expires!
                if self.micro.goal_type == GOAL_CLEAR_PUSH:
                    gx_p, gy_p = self.micro.goal_pos
                    hx_p, hy_p = self.home_xy
                    dg_p = math.hypot(gx_p - hx_p, gy_p - hy_p)
                    max_peace_g = 22.0 if n_units <= 7 else 34.0
                    if dg_p > max_peace_g:
                        self.micro.goal_pos = (
                            hx_p + (gx_p - hx_p) / dg_p * max_peace_g,
                            hy_p + (gy_p - hy_p) / dg_p * max_peace_g,
                        )
                else:
                    self.micro.goal_type = GOAL_PATROL_DEFEND
                    self.micro.goal_pos = self.home_xy
                    self.micro.macro_urgency = 0.50
        return self.micro.step(obs, parsed)

    def run_match(self, max_minutes: float = 20.0) -> Dict[str, Any]:
        t_start = time.time()
        last_log_day = -1
        last_log_t = 0.0
        prev_tps_t = t_start
        prev_tps_tick = 0
        est_live_tps = max(30.0, min(450.0, 30.0 * self.sim_speed))
        last_step_wall = t_start
        last_step_tick = 0
        shot_milestones = {0: "01_day0_start.jpg", 6: "01b_day6_prewave.jpg", 12: "02_day12_early.jpg", 25: "03_day25_mid.jpg", 45: "04_day45_late.jpg", 70: "05_day70_endgame.jpg"}
        taken_milestones: set[int] = set()

        # Optional temporary background video capture (opt-in via --record-video only; default OFF)
        rec_tmp_dir: Optional[Path] = None
        if self.record_video_path is not None:
            rec_tmp_dir = self.record_video_path.parent / "_tmp_video_frames"
            rec_tmp_dir.mkdir(parents=True, exist_ok=True)
            rec_start = self.client.try_call(
                "start_recording",
                {"dir": str(rec_tmp_dir), "width": 1280, "height": 720, "fps": 10},
                timeout=10.0,
            )
            print(f"[LiveAI] Temporary video recording started: {rec_start}", flush=True)

        # Unpause and set initial simulation speed
        self.client.try_call("set_paused", {"paused": False}, timeout=5.0)
        self.client.try_call("set_game_speed", {"speed": self.sim_speed}, timeout=5.0)

        stop_reason = "timeout"
        last_obs: Dict[str, Any] = {}
        step_idx = 0
        consec_obs_fail = 0

        while (time.time() - t_start) < max_minutes * 60.0:
            obs = self.client.try_call("ai_live_obs", {}, timeout=12.0)
            if not obs or not obs.get("ok"):
                consec_obs_fail += 1
                if consec_obs_fail >= 8:
                    stop_reason = "control_disconnected"
                    break
                time.sleep(0.5)
                continue
            consec_obs_fail = 0
            last_obs = obs

            if obs.get("levelEnded"):
                stop_reason = f"levelEnded (endStatus={obs.get('endStatus')})"
                break

            parsed = self._parse_entities(obs)
            self._last_obs = obs
            self._last_parsed = parsed
            eco = obs["economy"]
            day = int(obs["colonyDay"])
            hr = int(obs["colonyHour"])
            u_dict = parsed["units"]
            b_dict = parsed["buildings"]

            self.peak_colonists = max(self.peak_colonists, int(eco["colonists"]))
            for k in ("Ranger", "Soldier", "Sniper", "Heavy"):
                self.peak_army[k] = max(self.peak_army[k], len(u_dict[k]))

            # Track Mayor popup state with deadlock watchdog so empty/stuck candidate pools never freeze the match!
            now_wall = time.time()
            mayor_cands_live = [
                m for m in (obs.get("mayorCandidates") or [])
                if m.get("active", True) and str(m.get("id")) != "CoopMayor_ZeroTransferFee" and str(m.get("id")) not in self.picked_mayors
            ]
            if obs.get("mayorWindowOpen"):
                if self._mayor_open_since_wall is None:
                    self._mayor_open_since_wall = now_wall
                    self._mayor_stuck_warned = False
            else:
                self._mayor_open_since_wall = None
                self._mayor_stuck_warned = False
            mayor_stuck = bool(
                obs.get("mayorWindowOpen")
                and len(mayor_cands_live) == 0
                and self._mayor_open_since_wall is not None
                and (now_wall - self._mayor_open_since_wall) >= 4.0
            )
            if mayor_stuck and not self._mayor_stuck_warned:
                self._mayor_stuck_warned = True
                print(
                    f"[LiveAI][WARN] mayorWindowOpen stuck >=4s with 0 selectable candidates "
                    f"(resolved={obs.get('mayorOfferedResolved')}); unpausing to avoid deadlock.",
                    flush=True,
                )

            # Auto-unpause whenever no active selectable Mayor popup is waiting, and keep simulation speed steady!
            if obs.get("paused") and ((not obs.get("mayorWindowOpen")) or mayor_stuck):
                self.client.try_call("set_paused", {"paused": False}, timeout=4.0)
                self.client.try_call("set_game_speed", {"speed": self.sim_speed}, timeout=4.0)
            elif not obs.get("paused") and abs(float(obs.get("gameSpeed", 1.0)) - self.sim_speed) > 0.4:
                self.client.try_call("set_game_speed", {"speed": self.sim_speed}, timeout=4.0)

            # Unlimited dynamic task-group reactive micro (~0.25s cadence)
            self.run_reactive_defense_micro(obs, parsed)

            # v24 1:1 Parity with surrogate_env.py: 0h Multi-Action Burst (up to 8 commands until Wait_SaveGold)
            # + 1h Event-Driven Wakeup (max 4.0h silent wait; wakes at >=1.0h on 8h econ tick, build/tech finish,
            # empty training queue, wave<=24h/active, breach alert, or burst cap; immediately on Mayor popup!)
            cur_h = _cur_colony_hours(obs)
            mayor_trigger = bool(
                obs.get("mayorWindowOpen")
                and len(mayor_cands_live) > 0
                and (now_wall - self.last_mayor_time) >= 1.5
            )
            dt_since_macro = cur_h - self.last_macro_h
            cur_major_bldgs = sum(
                len([b for b in (b_dict.get(k_m) or []) if b.get("enabled")])
                for k_m in (
                    "WoodWorkshop", "StoneWorkshop", "Foundry", "Market", "WareHouse", "Bank",
                    "SoldiersCenter", "AdvancedUnitCenter", "EnergyWoodTower",
                )
            )
            cur_tech_cnt = sum(1 for v in (obs.get("buildCmdsReady") or {}).values() if v)
            wave_urg_now = bool(self._last_wave_active or self._last_hrs_to_wave <= 12.0)
            ev_max_wait = dt_since_macro >= 4.0
            ev_econ_tick = (dt_since_macro >= 0.9) and (int(cur_h // 8.0) > int(max(0.0, self.last_macro_h) // 8.0))
            ev_bldg_or_tech = (dt_since_macro >= 0.9) and (
                (cur_major_bldgs > self._last_enabled_bldg_cnt) or (cur_tech_cnt > self._last_tech_done_cnt)
            )
            ev_wave_or_breach = (dt_since_macro >= 1.0) and (wave_urg_now or self._recent_breach_alert >= 0.75)
            ev_burst_cont = self._hit_burst_cap and (dt_since_macro >= 1.0)

            if mayor_trigger or ev_max_wait or ev_econ_tick or ev_bldg_or_tech or ev_wave_or_breach or ev_burst_cont:
                self.last_macro_h = cur_h
                self._hit_burst_cap = False
                turn_failed_pairs: Set[Tuple[int, int]] = set()
                ok_actions = 0
                prev_cmd_ok = False
                act_name, val, dt_ms = "Wait_SaveGold", 0.0, 0.0

                for chain_i in range(12):
                    if chain_i > 0:
                        if prev_cmd_ok:
                            # Allow real engine ~2-8 ticks to apply dispatched build/train/pause/mayor resource deltas!
                            time.sleep(max(0.012, min(0.08, 0.32 / max(1.0, self.sim_speed))))
                        obs_ref = self.client.try_call("ai_live_obs", {}, timeout=8.0)
                        if obs_ref and obs_ref.get("ok"):
                            obs = obs_ref
                            last_obs = obs
                            if obs.get("levelEnded"):
                                break
                            parsed = self._parse_entities(obs)
                            self._last_obs = obs
                            self._last_parsed = parsed
                            eco = obs["economy"]
                            day = int(obs["colonyDay"])
                            hr = int(obs["colonyHour"])
                            u_dict = parsed["units"]
                            b_dict = parsed["buildings"]
                            cur_h = _cur_colony_hours(obs)

                    net_in = self.build_onnx_inputs(obs, parsed)
                    if turn_failed_pairs:
                        am_c = net_in["action_mask"]
                        tm_c = net_in["target_mask"]
                        for f_act, f_tgt in turn_failed_pairs:
                            if 0 <= f_act < am_c.shape[1] and 0 <= f_tgt < tm_c.shape[2]:
                                tm_c[0, f_act, f_tgt] = False
                                if not tm_c[0, f_act].any():
                                    am_c[0, f_act] = False
                        am_c[0, ACT_WAIT_SAVE_GOLD] = True

                    act_id, tgt_id, val, dt_ms = self.infer_action(net_in)
                    act_name = ACTION_NAMES[act_id]
                    self.action_counts[act_name] += 1
                    step_idx += 1

                    if act_id == ACT_WAIT_SAVE_GOLD:
                        self.exec_success[act_name] += 1
                        break

                    ok = self.execute_action(act_id, tgt_id, obs, parsed, net_in)
                    self.decision_log.append(
                        f"D{day:02d}H{hr:02d} {act_name}(t={tgt_id},ok={int(ok)}) G={int(eco['gold'])} W={int(eco['wood'])} S={int(eco['stone'])} F={int(eco['foodFree'])} E={int(eco['energyFree'])} Wk={int(eco['workersFree'])}"
                    )
                    if ok:
                        if act_id == ACT_EXPAND_TESLA and 0 <= int(tgt_id) < MAX_REGIONS:
                            self._tesla_bridge_pend_h[int(tgt_id)] = cur_h + 8.5
                        prev_cmd_ok = True
                        self.exec_success[act_name] += 1
                        ok_actions += 1
                        if ok_actions >= 4:
                            self._hit_burst_cap = True
                            break
                        continue
                    else:
                        prev_cmd_ok = False
                        self.exec_fail[act_name] += 1
                        turn_failed_pairs.add((int(act_id), int(tgt_id)))
                        br_now = obs.get("buildCmdsReady") or {}
                        n_tes_now = int(net_in.get("_n_en_teslas", 0))
                        if act_id == ACT_BUILD_FOOD and tgt_id < MAX_REGIONS and not br_now.get("ZX.Entities.Farm", False):
                            hf_tag_now = -(len(b_dict.get("HunterCottage", [])) + len(b_dict.get("FishermanCottage", [])))
                            self.hunter_fish_saturated[int(tgt_id)] = (n_tes_now, cur_h + 24.0, hf_tag_now)
                        elif act_id == ACT_EXPAND_HOUSING and self._last_housing_unaffordable:
                            self._last_housing_unaffordable = False
                        elif act_id in (
                            ACT_BUILD_WOOD, ACT_BUILD_STONE, ACT_BUILD_IRON, ACT_BUILD_OIL,
                            ACT_BUILD_FOOD, ACT_BUILD_POWER, ACT_BUILD_TECH_FACILITY,
                            ACT_BUILD_MILITARY_PROD, ACT_EXPAND_HOUSING,
                        ) and tgt_id < MAX_REGIONS:
                            n_turrets_f = (
                                len(b_dict.get("Ballista", []))
                                + len(b_dict.get("ShockingTower", []))
                                + len(b_dict.get("Executor", []))
                            )
                            tot_army_f = sum(len(v) for v in u_dict.values())
                            if act_id == ACT_BUILD_WOOD:
                                a_tag, exp_dur = -len(b_dict.get("Sawmill", [])), 24.0
                            elif act_id in (ACT_BUILD_STONE, ACT_BUILD_IRON):
                                a_tag, exp_dur = -len(b_dict.get("Quarry", [])), 24.0
                            elif act_id == ACT_BUILD_OIL:
                                a_tag, exp_dur = -len(b_dict.get("OilPlatform", [])), 24.0
                            elif act_id == ACT_EXPAND_HOUSING:
                                a_tag = (
                                    (100 if tot_army_f >= 10 else 0)
                                    + 10 * n_turrets_f
                                    + (1 if len(obs.get("upgradeableHouses") or []) > 0 else 0)
                                )
                                exp_dur = 24.0
                            else:
                                a_tag = 1 if (
                                    (act_id == ACT_BUILD_FOOD and br_now.get("ZX.Entities.Farm", False))
                                    or (act_id == ACT_BUILD_POWER and br_now.get("ZX.Entities.PowerPlant", False))
                                ) else 0
                                exp_dur = 16.0
                            self.region_spot_empty[(act_id, int(tgt_id))] = (n_tes_now, cur_h + exp_dur, a_tag)
                        elif act_id == ACT_EXPAND_TESLA and tgt_id < MAX_REGIONS:
                            # Short 6.0h per-region cooldown when all Tesla spots are blocked by zombies/obstacles
                            # (eliminates 22x consecutive retry loops on 900% VO while auto-unlocking once cleared/expanded!)
                            self.region_spot_empty[(ACT_EXPAND_TESLA, int(tgt_id))] = (n_tes_now, cur_h + 6.0, 0)
                        elif act_id in (
                            ACT_FORTIFY_CHOKEPOINT,
                            ACT_GARRISON_CHOKEPOINT,
                            ACT_SELECT_MAYOR_LEFT,
                            ACT_SELECT_MAYOR_RIGHT,
                            ACT_WAIT_SAVE_GOLD,
                        ):
                            pass
                        else:
                            self.failed_act_cooldown_h[act_id] = cur_h + 7.5
                        # Immediately re-query next best legal action in 0h instead of wasting game hours!
                        continue
                self._last_enabled_bldg_cnt = sum(
                    len([b for b in (b_dict.get(k_m) or []) if b.get("enabled")])
                    for k_m in (
                        "WoodWorkshop", "StoneWorkshop", "Foundry", "Market", "WareHouse", "Bank",
                        "SoldiersCenter", "AdvancedUnitCenter", "EnergyWoodTower",
                    )
                )
                self._last_tech_done_cnt = sum(1 for v in (obs.get("buildCmdsReady") or {}).values() if v)
                self._last_train_q_obs = int(obs.get("trainQueueCount", 0))
            else:
                act_name, val, dt_ms = "MicroTick", 0.0, 0.0

            # Capture periodic real offscreen panoramas (and immediately resume speed afterwards)
            if not self.no_shots:
                for m_day, fname in shot_milestones.items():
                    if day >= m_day and m_day not in taken_milestones:
                        taken_milestones.add(m_day)
                        sp = self.shot_dir / fname
                        r_shot = self.client.try_call("capture_panorama", {"path": str(sp), "resolution": 1600, "reveal": False}, timeout=25.0)
                        if r_shot and sp.exists():
                            self.shots_taken.append(str(sp))
                        self.client.try_call("set_paused", {"paused": False}, timeout=4.0)
                        self.client.try_call("set_game_speed", {"speed": self.sim_speed}, timeout=4.0)

            # Log chronological telemetry every Day change or 20s wall time
            now_t = time.time()
            if day != last_log_day or (now_t - last_log_t) >= 20.0:
                last_log_day = day
                last_log_t = now_t
                cur_tick = int(obs["tick"])
                live_tps = float(obs["tps"])
                if live_tps <= 0.01 and (now_t - prev_tps_t) >= 0.5 and cur_tick >= prev_tps_tick:
                    live_tps = (cur_tick - prev_tps_tick) / max(0.1, now_t - prev_tps_t)
                prev_tps_t = now_t
                prev_tps_tick = cur_tick
                exp_pct = float(np.mean(obs["explored32"]))
                row = {
                    "wall_s": round(now_t - t_start, 1),
                    "day": day,
                    "hour": hr,
                    "tick": cur_tick,
                    "tps": round(live_tps, 1),
                    "mspt": float(obs["mspt"]),
                    "colonists": int(eco["colonists"]),
                    "gold": int(eco["gold"]),
                    "gold_8h": int(eco["goldProd"]),
                    "wood": int(eco["wood"]),
                    "stone": int(eco["stone"]),
                    "iron": int(eco["iron"]),
                    "oil": int(eco["oil"]),
                    "food_free": int(eco["foodFree"]),
                    "eng_free": int(eco["energyFree"]),
                    "wkr_free": int(eco["workersFree"]),
                    "army": [len(u_dict["Ranger"]), len(u_dict["Soldier"]), len(u_dict["Sniper"]), len(u_dict["Heavy"])],
                    "explored_pct": round(exp_pct, 1),
                    "cc_hp": int(parsed["cc"]["hp"]) if parsed["cc"] else 0,
                    "last_act": act_name,
                    "value": round(val, 3),
                    "onnx_ms": round(dt_ms, 2),
                }
                self.timeline.append(row)
                print(
                    f"[Day {day:02d}/{int(self.days_to_win)} {hr:02d}h | {live_tps:5.1f} TPS | {row['wall_s']:5.1f}s] "
                    f"Col={eco['colonists']:4d} G={eco['gold']:4d}({row['gold_8h']:+4d}) W={eco['wood']:3d} S={eco['stone']:2d} I={eco['iron']:2d} "
                    f"F={eco['foodFree']:3d} E={eco['energyFree']:3d} | Army(R/So/Sn/Hv)={row['army']} | "
                    f"Exp={exp_pct:4.1f}% CC={row['cc_hp']} | ONNX={act_name}({dt_ms:.2f}ms, V={val:.2f})",
                    flush=True,
                )

            # Sim-speed-adaptive micro loop sleep: uses actual measured TPS so CPU-bound runs never over-poll!
            cur_step_wall = time.time()
            cur_step_tick = int(obs.get("tick", 0))
            dt_wall = cur_step_wall - last_step_wall
            dt_ticks = cur_step_tick - last_step_tick
            if dt_wall >= 0.05 and dt_ticks > 0:
                inst_tps = max(20.0, min(1800.0, dt_ticks / dt_wall))
                est_live_tps = 0.7 * est_live_tps + 0.3 * inst_tps
                last_step_wall = cur_step_wall
                last_step_tick = cur_step_tick
            eff_speed = max(1.0, min(self.sim_speed, est_live_tps / 30.0))
            time.sleep(max(0.008, min(0.25, 0.25 / eff_speed)))

        # Final panorama at match end
        if not self.no_shots:
            final_shot = self.shot_dir / "99_match_end.jpg"
            r_end = self.client.try_call("capture_panorama", {"path": str(final_shot), "resolution": 1600, "reveal": True}, timeout=25.0)
            if r_end and final_shot.exists():
                self.shots_taken.append(str(final_shot))

        video_info: Optional[Dict[str, Any]] = None
        if self.record_video_path is not None and rec_tmp_dir is not None:
            import shutil
            rec_stop = self.client.try_call("stop_recording", {}, timeout=20.0)
            try:
                import cv2
                meta_p = rec_tmp_dir / "frames_meta.jsonl"
                frame_files: List[Path] = []
                if meta_p.exists():
                    for line in meta_p.read_text(encoding="utf-8", errors="ignore").splitlines():
                        parts = line.strip().split("|")
                        if len(parts) >= 5:
                            fp = rec_tmp_dir / parts[4]
                            if fp.exists():
                                frame_files.append(fp)
                if not frame_files:
                    frame_files = sorted(rec_tmp_dir.glob("*.jpg"))
                if frame_files:
                    self.record_video_path.parent.mkdir(parents=True, exist_ok=True)
                    first_im = cv2.imread(str(frame_files[0]))
                    vh, vw = (first_im.shape[0], first_im.shape[1]) if first_im is not None else (720, 1280)
                    play_fps = 20.0
                    writer = cv2.VideoWriter(
                        str(self.record_video_path),
                        cv2.VideoWriter_fourcc(*"mp4v"),
                        play_fps,
                        (vw, vh),
                    )
                    written = 0
                    for fp in frame_files:
                        im = cv2.imread(str(fp))
                        if im is not None:
                            if im.shape[1] != vw or im.shape[0] != vh:
                                im = cv2.resize(im, (vw, vh))
                            writer.write(im)
                            written += 1
                    writer.release()
                    mb = round(self.record_video_path.stat().st_size / (1024 * 1024), 2) if self.record_video_path.exists() else 0.0
                    video_info = {
                        "path": str(self.record_video_path),
                        "frames": written,
                        "fps": play_fps,
                        "duration_sec": round(written / play_fps, 1),
                        "size_mb": mb,
                        "recorder": rec_stop,
                    }
                    print(f"[LiveAI] Encoded temporary video -> {self.record_video_path} ({written} frames, {video_info['duration_sec']}s @ {play_fps:.0f}fps, {mb} MB)", flush=True)
            except Exception as ex:
                print(f"[LiveAI] Temporary video encode error: {ex}", flush=True)
            finally:
                shutil.rmtree(rec_tmp_dir, ignore_errors=True)

        wall_sec = round(time.time() - t_start, 2)
        return {
            "stop_reason": stop_reason,
            "wall_sec": wall_sec,
            "decision_steps": step_idx,
            "final_day": int(last_obs.get("colonyDay", 0)),
            "final_hour": int(last_obs.get("colonyHour", 0)),
            "survival_days_to_win": int(self.days_to_win),
            "final_tick": int(last_obs.get("tick", 0)),
            "end_status": last_obs.get("endStatus"),
            "level_ended": bool(last_obs.get("levelEnded", False)),
            "peak_colonists": self.peak_colonists,
            "peak_army": self.peak_army,
            "mayors_selected": self.mayors_selected,
            "techs_researched": self.techs_researched,
            "onnx_mean_ms": round(float(np.mean(self.infer_ms_list)), 3) if self.infer_ms_list else 0.0,
            "onnx_p95_ms": round(float(np.percentile(self.infer_ms_list, 95)), 3) if self.infer_ms_list else 0.0,
            "action_counts": dict(self.action_counts.most_common()),
            "exec_success": dict(self.exec_success),
            "exec_fail": dict(self.exec_fail),
            "micro_summary": self.micro.get_summary(),
            "placement_summary": self.placer.get_summary() if self.placer is not None else None,
            "live_bp_trace": self._summarize_bp_trace(),
            "shots_taken": self.shots_taken,
            "video": video_info,
            "decision_log": self.decision_log[:120],
            "timeline": self.timeline,
        }

    def _summarize_bp_trace(self) -> Dict[str, Any]:
        """Summarizes dispatched TentHouse coordinates, flush 2x2 pairs, and Tesla radii from CC."""
        pts = [(int(r[1]), int(r[2])) for r in self.tent_placements]
        uniq = list(dict.fromkeys(pts))
        flush_pairs = 0
        for i in range(len(uniq)):
            x1, y1 = uniq[i]
            for j in range(i + 1, len(uniq)):
                dx = abs(uniq[j][0] - x1)
                dy = abs(uniq[j][1] - y1)
                if (dx == 2 and dy == 0) or (dx == 0 and dy == 2):
                    flush_pairs += 1
        return {
            "tent_dispatched": len(self.tent_placements),
            "tent_unique_coords": len(uniq),
            "tent_flush_pairs": flush_pairs,
            "tesla_dists_from_cc": list(self.tesla_dists),
            "tent_coords": list(self.tent_placements[:80]),
        }


def main() -> None:
    parser = argparse.ArgumentParser(description="Run one live zero-interference real-game match driven by ONNX policy")
    parser.add_argument("--port", type=int, default=27901)
    parser.add_argument("--onnx", type=str, default=str(ROOT / "models" / "tab_teammate_vanilla.onnx"))
    parser.add_argument("--placement-onnx", type=str, default="", help="Optional SpatialPlacementUNet ONNX replacing FindBuildSpot")
    parser.add_argument("--fused-onnx", type=str, default="", help="Optional single unified macro+placement ONNX (overrides --onnx & --placement-onnx)")
    parser.add_argument("--micro-onnx", type=str, default="", help="Optional Neural Tactical Micro v2 ONNX replacing rule-based patrol/intercept")
    parser.add_argument("--theme", type=str, default="BR")
    parser.add_argument("--seed", type=int, default=20261216)
    parser.add_argument("--factor-pop", type=float, default=1.0)
    parser.add_argument("--factor-duration", type=float, default=0.8)
    parser.add_argument("--sim-speed", type=float, default=4.0)
    parser.add_argument("--max-minutes", type=float, default=18.0)
    parser.add_argument("--deterministic", action="store_true")
    parser.add_argument("--out-dir", type=str, default=str(ROOT / "runs" / "live_match_test"))
    parser.add_argument("--dump-rules-out", type=str, default="", help="Optional JSON path to dump full live ZXRules via ai_dump_rules")
    parser.add_argument("--no-blueprint", action="store_true", help="Disable static-terrain OracleBlueprint even for 28-channel models")
    parser.add_argument("--bp-device", type=str, default="cuda", help="Device for 1-shot OracleBlueprint solve ('cuda' or 'cpu')")
    parser.add_argument("--no-shots", action="store_true", help="Skip periodic/final capture_panorama offscreen renders (0 GPU 3D usage)")
    parser.add_argument("--record-video", type=str, default="", help="Optional temporary MP4 output path (opt-in; OFF by default)")
    args = parser.parse_args()

    out_dir = Path(args.out_dir).resolve()
    shot_dir = out_dir / "shots"
    shot_dir.mkdir(parents=True, exist_ok=True)
    snap_path = out_dir / "live_match_map.tabmap.bin"

    client = ControlClient(port=args.port)
    print(f"[LiveAI] Waiting for game mainMenuReady on 127.0.0.1:{args.port}...", flush=True)
    t0 = time.time()
    while time.time() - t0 < 90.0:
        ls = client.try_call("lobby_state", {}, timeout=5.0)
        if ls and (ls.get("mainMenuReady") or ls.get("inLevel")):
            break
        time.sleep(0.5)
    else:
        raise TimeoutError("Timed out waiting for game mainMenuReady")

    def _try_dump_rules(stage_tag: str) -> bool:
        if not args.dump_rules_out:
            return True
        res = client.try_call("ai_dump_rules", {}, timeout=20.0)
        if not res or not res.get("ok"):
            print(f"[LiveAI] ai_dump_rules ({stage_tag}) failed or empty", flush=True)
            return False
        dp = Path(args.dump_rules_out).resolve()
        dp.parent.mkdir(parents=True, exist_ok=True)
        dp.write_text(json.dumps(res, indent=2, ensure_ascii=False), encoding="utf-8")
        n_ent = len(res.get("entities") or {})
        n_tech = len(res.get("techs") or {})
        n_may = int(res.get("mayors_count", 0))
        n_thm = len(res.get("themes") or {})
        print(
            f"[LiveAI] Dumped full ZXRules ({stage_tag}) -> {dp} "
            f"(entities={n_ent}, techs={n_tech}, mayors={n_may}, themes={n_thm})",
            flush=True,
        )
        return n_tech > 0 and n_may > 0 and n_thm > 0

    rules_dumped_full = _try_dump_rules("mainMenu")

    ls_now = client.call("lobby_state", {}, timeout=10.0)
    if not ls_now.get("inLevel"):
        print(
            f"[LiveAI] Generating fresh Vanilla zero-interference survival map "
            f"(theme={args.theme}, seed={args.seed}, pop={args.factor_pop}, dur={args.factor_duration})...",
            flush=True,
        )
        gen = client.call(
            "start_survival_gen",
            {
                "theme": args.theme,
                "seed": args.seed,
                "mode": "vanilla",
                "factorPop": args.factor_pop,
                "factorDuration": args.factor_duration,
            },
            timeout=120.0,
        )
        if not gen.get("ok"):
            raise RuntimeError(f"start_survival_gen failed: {gen}")

        t_gen = time.time()
        while time.time() - t_gen < 120.0:
            st = client.try_call("lobby_state", {}, timeout=5.0)
            if st and (not st.get("survivalGenBusy")) and st.get("inLevel") and (not st.get("loading")):
                break
            time.sleep(0.5)
        else:
            raise TimeoutError("Timed out waiting for survival map generation")
        time.sleep(1.0)

    if args.dump_rules_out and not rules_dumped_full:
        _try_dump_rules("inLevel")

    # Export initial map snapshot for exact region-chokepoint topology preprocessing
    exp_res = client.call("export_ai_map_snapshot", {"path": str(snap_path)}, timeout=20.0)
    if not exp_res.get("ok"):
        raise RuntimeError(f"export_ai_map_snapshot failed: {exp_res}")
    snap = read_tabmap_bin(snap_path)
    graph = extract_map_graph(snap)

    probe = client.try_call("map_layout_probe", {}, timeout=10.0) or {}
    wave_hours: List[float] = []
    for ev in (probe.get("levelEvents") or []):
        st_h = float(ev.get("startTimeH", 0.0))
        rep_h = float(ev.get("repeatTimeH", 0.0) or 0.0)
        max_rep = int(ev.get("maxRepetitions", 1) or 1)
        # Filter out minor Day 1-4 roaming events; track genuine major attack waves (`>= Day 5`)!
        if (ev.get("attackCC") or ev.get("isFinalSwarm")) and st_h >= 120.0:
            wave_hours.append(st_h)
            if rep_h > 0.0 and max_rep > 1 and not ev.get("isFinalSwarm"):
                for k_rep in range(1, min(max_rep, 12)):
                    wave_hours.append(st_h + rep_h * k_rep)

    print(
        f"[LiveAI] Topology ready: grid={snap.grid_n}x{snap.grid_n}, regions={int(graph.meta[8])}, "
        f"chokes={int(graph.meta[9])}, home_reg={int(graph.cc_regions[0])}, "
        f"waves={len(wave_hours)} ({[round(w/24.0, 1) for w in sorted(wave_hours)[:8]]} days)",
        flush=True,
    )

    # Optional Path B pure static-terrain MasterBlueprint (zero zombies peeked!) when 28-ch model is loaded
    live_bp = None
    if not bool(args.no_blueprint):
        probe_onnx = Path(args.fused_onnx) if args.fused_onnx else (Path(args.placement_onnx) if args.placement_onnx else None)
        need_bp = False
        if probe_onnx is not None and probe_onnx.exists():
            so_chk = ort.SessionOptions()
            so_chk.intra_op_num_threads = 1
            tmp_s = ort.InferenceSession(str(probe_onnx), sess_options=so_chk, providers=["CPUExecutionProvider"])
            for inp in tmp_s.get_inputs():
                if inp.name == "local_grid" and len(inp.shape) >= 2 and isinstance(inp.shape[1], int) and inp.shape[1] >= 28:
                    need_bp = True
                    break
            del tmp_s
        if need_bp:
            from tab_ai_prep.oracle_blueprint import render_blueprint_png, solve_oracle_blueprint
            t_bp = time.perf_counter()
            live_bp = solve_oracle_blueprint(snap, cc_index=0, device=args.bp_device)
            if not bool(args.no_shots):
                render_blueprint_png(snap, live_bp, out_dir / "oracle_blueprint.png", title=f"Live {args.theme}/{args.seed} OracleBlueprint")
            print(
                f"[LiveAI] OracleBlueprint ready in {(time.perf_counter()-t_bp)*1000:.0f}ms ({args.bp_device}): "
                f"T1={int(live_bp.summary.get('t1_houses',0))}h (g={live_bp.summary.get('t1_grass_pct',0):.0f}%) "
                f"T1w={int(live_bp.summary.get('t1_wall_tiles',0))}t seal={int(live_bp.summary.get('t1_sealed_1x',0))}",
                flush=True,
            )

    ctrl = LiveOnnxAiController(
        client=client,
        onnx_path=Path(args.onnx),
        graph=graph,
        wave_hours=wave_hours,
        n_cells=snap.grid_n,
        shot_dir=shot_dir,
        sim_speed=args.sim_speed,
        deterministic=args.deterministic,
        map_objects=snap.objects,
        map_terrain=snap.terrain,
        map_snap=snap,
        placement_onnx_path=Path(args.placement_onnx) if args.placement_onnx else None,
        fused_onnx_path=Path(args.fused_onnx) if args.fused_onnx else None,
        micro_onnx_path=Path(args.micro_onnx) if args.micro_onnx else None,
        blueprint=live_bp,
        record_video_path=Path(args.record_video).resolve() if args.record_video else None,
        no_shots=bool(args.no_shots),
    )
    report = ctrl.run_match(max_minutes=args.max_minutes)
    out_json = out_dir / "live_match_report.json"
    out_json.write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
    print(f"[LiveAI] Match complete -> {out_json}", flush=True)
    print(json.dumps({k: v for k, v in report.items() if k != "timeline"}, indent=2, ensure_ascii=False), flush=True)


if __name__ == "__main__":
    main()
