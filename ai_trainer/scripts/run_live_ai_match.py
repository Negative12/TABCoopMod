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
from tab_ai_prep.micro_sandbox import (
    GOAL_CLEAR_PUSH,
    GOAL_GARRISON_CHOKE,
    GOAL_PATROL_DEFEND,
    GOAL_RETREAT_SILENCE,
)
from tab_ai_prep.map_schema import VANILLA_THEMES, read_tabmap_bin
from tab_ai_prep.placement_sandbox import LIVE_TYPE_TO_CAT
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
    ACT_RESEARCH_COOP_TECH,
    ACT_RESEARCH_DEFENSE_TECH,
    ACT_RESEARCH_ECON_TECH,
    ACT_RESEARCH_UNIT_TECH,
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
    "ZX.Commands.TechAdvancedFarm",
    "ZX.Commands.TechAdvancedQuarry",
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
    "ZX.Commands.TechTitan",
]

ZOMBIE_BTK_W = np.array([1.0, 1.6, 1.8, 6.0, 3.0, 3.0], dtype=np.float32)


class ControlClient:
    def __init__(self, host: str = "127.0.0.1", port: int = 27901) -> None:
        self.host = host
        self.port = port
        self._req_id = 0

    def call(self, tool: str, args: Optional[Dict[str, Any]] = None, timeout: float = 20.0) -> Dict[str, Any]:
        self._req_id += 1
        payload = json.dumps({"id": self._req_id, "tool": tool, "args": args or {}}, separators=(",", ":")) + "\n"
        with socket.create_connection((self.host, self.port), timeout=timeout) as sock:
            sock.settimeout(timeout)
            sock.sendall(payload.encode("utf-8"))
            chunks: List[bytes] = []
            while True:
                data = sock.recv(65536)
                if not data:
                    break
                chunks.append(data)
                if b"\n" in data:
                    break
        raw = b"".join(chunks).decode("utf-8", errors="replace").strip()
        if not raw:
            raise RuntimeError(f"Empty response from ControlServer for tool '{tool}'")
        resp = json.loads(raw.splitlines()[0])
        if not resp.get("ok", False):
            raise RuntimeError(f"ControlServer '{tool}' error: {resp.get('error')}")
        return resp.get("result") or {}

    def try_call(self, tool: str, args: Optional[Dict[str, Any]] = None, timeout: float = 12.0) -> Optional[Dict[str, Any]]:
        try:
            return self.call(tool, args=args, timeout=timeout)
        except Exception:
            return None


def _nearest_region(x: float, y: float, cents: np.ndarray, valid: np.ndarray) -> int:
    d2 = (cents[:, 0] - x) ** 2 + (cents[:, 1] - y) ** 2
    d2 = np.where(valid, d2, 1e12)
    return int(np.argmin(d2))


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
        placement_onnx_path: Optional[Path] = None,
        fused_onnx_path: Optional[Path] = None,
        micro_onnx_path: Optional[Path] = None,
        blueprint: Optional[Any] = None,
        record_video_path: Optional[Path] = None,
    ) -> None:
        self.record_video_path = record_video_path
        self.client = client
        self.graph = graph
        self.wave_hours = sorted(wave_hours)
        self.n_cells = int(n_cells)
        self.shot_dir = shot_dir
        self.sim_speed = float(sim_speed)
        self.deterministic = bool(deterministic)
        self.map_objects = map_objects  # Queried STRICTLY on live explored cells (`exp32 > 0`) for Tesla direction!

        so = ort.SessionOptions()
        so.intra_op_num_threads = 1
        so.inter_op_num_threads = 1
        if fused_onnx_path is not None and Path(fused_onnx_path).exists():
            self.is_fused = True
            self.ort_sess = ort.InferenceSession(str(fused_onnx_path), sess_options=so, providers=["CPUExecutionProvider"])
        else:
            self.is_fused = False
            self.ort_sess = ort.InferenceSession(str(onnx_path), sess_options=so, providers=["CPUExecutionProvider"])

        self.home_reg = int(max(0, graph.cc_regions[0]))
        self.home_xy = (float(graph.cc_coords[0, 0]), float(graph.cc_coords[0, 1]))
        self.theme_id = int(round(float(graph.meta[0])))
        spec = VANILLA_THEMES.get(self.theme_id, VANILLA_THEMES[1])
        self.noise_mul = float(spec.noise_sensitivity_mul)
        self.energy_mul = float(spec.energy_need_mul)
        self.pop_scale = float(graph.meta[6]) / 100.0
        self.days_to_win = max(20.0, float(graph.meta[5]))
        self.max_hours = self.days_to_win * 24.0

        # Precompute region adjacency & 32x32 coarse cell -> region lookup
        self.reg_valid = graph.region_valid.astype(bool)
        self.chk_valid = graph.choke_valid.astype(bool)
        self.reg_cent = graph.region_centroids.astype(np.float32)
        self.chk_edges = graph.choke_edges.astype(np.int64)
        self.chk_static = graph.choke_static.astype(np.float32)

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
        self.hunter_fish_saturated: Dict[int, Tuple[int, float]] = {}
        self.scout_cursor: int = 0
        self.rng = np.random.default_rng(20261216)
        self._last_parsed: Optional[Dict[str, Any]] = None
        self._last_obs: Optional[Dict[str, Any]] = None
        self._last_macro_ort_in: Optional[Dict[str, np.ndarray]] = None
        grid_ch = 23
        self.expected_global_dim = GLOBAL_FEAT_DIM
        self.expected_region_dim = REGION_FEAT_DIM
        for inp in self.ort_sess.get_inputs():
            if inp.name == "local_grid" and len(inp.shape) >= 2 and isinstance(inp.shape[1], int):
                grid_ch = int(inp.shape[1])
            elif inp.name == "global_feat" and len(inp.shape) >= 2 and isinstance(inp.shape[1], int):
                self.expected_global_dim = int(inp.shape[1])
            elif inp.name == "region_feat" and len(inp.shape) >= 3 and isinstance(inp.shape[2], int):
                self.expected_region_dim = int(inp.shape[2])
        self._dummy_grid48 = np.zeros((1, grid_ch, 48, 48), dtype=np.float32)
        self._dummy_cond42 = np.zeros((1, 42), dtype=np.float32)
        self._dummy_legal48 = np.ones((1, 48, 48), dtype=bool)
        self._last_hrs_to_wave: float = 240.0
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
        chk_sng_dps = np.zeros(MAX_CHOKEPOINTS, dtype=np.float32)
        chk_aoe_dps = np.zeros(MAX_CHOKEPOINTS, dtype=np.float32)

        for row in ents:
            eid = int(row[0])
            tn = str(row[1])
            x, y = float(row[2]), float(row[3])
            hp = int(row[4])
            enabled = bool(row[5])
            item = {"id": eid, "type": tn, "x": x, "y": y, "hp": hp, "enabled": enabled}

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
                reg_stone_b[r] += 0.5
                reg_iron_b[r] += 0.5
            elif tn == "OilPlatform":
                reg_oil_b[r] += 1.0
            elif tn in ("WallWood", "WallStone", "GateWood", "GateStone", "Ballista", "ShockingTower", "Executor"):
                d2 = (self.chk_static[:, 1] - x) ** 2 + (self.chk_static[:, 2] - y) ** 2
                d2 = np.where(self.chk_valid, d2, 1e12)
                ci = int(np.argmin(d2))
                if d2[ci] <= 196.0:
                    if tn in ("WallWood", "GateWood"):
                        chk_wall_tier[ci] = max(chk_wall_tier[ci], 1.0)
                    elif tn in ("WallStone", "GateStone"):
                        chk_wall_tier[ci] = max(chk_wall_tier[ci], 2.5)
                    elif tn == "Ballista":
                        chk_wall_tier[ci] = max(chk_wall_tier[ci], 2.0)
                        chk_sng_dps[ci] += 3.8
                        chk_aoe_dps[ci] += 3.2
                    elif tn == "ShockingTower":
                        chk_wall_tier[ci] = max(chk_wall_tier[ci], 3.0)
                        chk_aoe_dps[ci] += 24.0
                        chk_sng_dps[ci] += 0.6
                    elif tn == "Executor":
                        chk_wall_tier[ci] = max(chk_wall_tier[ci], 3.0)
                        chk_aoe_dps[ci] += 20.0
                        chk_sng_dps[ci] += 5.0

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
            "chk_sng_dps": chk_sng_dps,
            "chk_aoe_dps": chk_aoe_dps,
        }

    def build_onnx_inputs(self, obs: Dict[str, Any], parsed: Dict[str, Any]) -> Dict[str, np.ndarray]:
        eco = obs["economy"]
        cur_hours = float(obs["gameTimeMs"]) / 2500.0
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
        reg_cov = np.clip(0.45 * tesla_built_r, 0.0, 1.0)
        if parsed["cc"] is not None:
            reg_cov[self.home_reg] = min(1.0, 0.45 + 0.45 * tesla_built_r[self.home_reg])
        reg_cov = np.maximum(reg_cov, np.where(reg_eng >= 0.06, np.clip(reg_eng * 3.0, 0.35, 1.0), 0.0))
        eff_cov = np.clip(reg_cov + 0.45 * tesla_pend_r, 0.0, 1.0)
        n_en_teslas = int(tesla_built_r.sum())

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

        # Next wave timer from real LevelEvents schedule
        hrs_to_wave = 240.0
        for wh in self.wave_hours:
            if wh > cur_hours:
                hrs_to_wave = min(240.0, wh - cur_hours)
                break
        self._last_hrs_to_wave = hrs_to_wave

        b_dict = parsed["buildings"]
        u_dict = parsed["units"]
        build_ready = obs.get("buildCmdsReady") or {}
        tech_cmds = obs.get("techCmds") or []

        has_ww = len(b_dict.get("WoodWorkshop", [])) > 0
        has_ww_en = any(b["enabled"] for b in b_dict.get("WoodWorkshop", []))
        has_sw = len(b_dict.get("StoneWorkshop", [])) > 0
        has_fnd = len(b_dict.get("Foundry", [])) > 0
        has_mkt = len(b_dict.get("Market", [])) > 0
        fac_tier = 4 if (has_fnd and has_mkt) else (3 if has_fnd else (2 if has_sw else (1 if has_ww else 0)))

        econ_tech = (
            (1 if build_ready.get("ZX.Entities.Farm", False) or len(b_dict.get("Farm", [])) > 0 else 0)
            + (1 if build_ready.get("ZX.Entities.CottageHouse", False) or len(b_dict.get("CottageHouse", [])) > 0 else 0)
            + (1 if build_ready.get("ZX.Entities.PowerPlant", False) or len(b_dict.get("PowerPlant", [])) > 0 else 0)
            + (1 if build_ready.get("ZX.Entities.StoneHouse", False) or len(b_dict.get("StoneHouse", [])) > 0 else 0)
        )
        def_tech = (
            (1 if build_ready.get("ZX.Entities.Ballista", False) or len(b_dict.get("Ballista", [])) > 0 else 0)
            + (1 if build_ready.get("ZX.Entities.ShockingTower", False) or len(b_dict.get("ShockingTower", [])) > 0 else 0)
            + (1 if build_ready.get("ZX.Entities.Executor", False) or len(b_dict.get("Executor", [])) > 0 else 0)
        )
        unit_tech = (
            (1 if (has_ww_en and ("ZX.Commands.TechSniper" not in [t["cmdName"] for t in tech_cmds])) else 0)
            + (1 if len(b_dict.get("AdvancedUnitCenter", [])) > 0 or build_ready.get("ZX.Entities.AdvancedUnitCenter", False) else 0)
        )

        rax_enabled = [b for b in b_dict.get("SoldiersCenter", []) if b["enabled"]]
        eng_enabled = [b for b in b_dict.get("AdvancedUnitCenter", []) if b["enabled"]]
        rax_cnt = float(len(rax_enabled) + len(eng_enabled))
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
        # Honest 48h wave-direction estimate from visible incoming swarm cluster (matches surrogate_env.py `wave_warn`)
        wave_ang_est: Optional[float] = None
        if hrs_to_wave <= 48.0:
            ve = obs.get("visibleEnemies") or []
            sw_dx: List[float] = []
            sw_dy: List[float] = []
            hx_w, hy_w = self.home_xy
            for row in ve:
                dx_e = float(row[1]) - hx_w
                dy_e = float(row[2]) - hy_w
                d_e = math.hypot(dx_e, dy_e)
                if 8.0 <= d_e <= 65.0:
                    sw_dx.append(dx_e / d_e)
                    sw_dy.append(dy_e / d_e)
            if len(sw_dx) >= 5:
                mx, my = float(np.mean(sw_dx)), float(np.mean(sw_dy))
                if math.hypot(mx, my) >= 0.25:
                    wave_ang_est = math.atan2(my, mx)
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
        g[0, 28] = unit_tech / 2.0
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
        in_flight_bldgs = sum(
            1 for bl in b_dict.values() for b in bl if not b["enabled"]
        )
        g[0, 43] = float(reg_ctrl.sum()) / 20.0
        g[0, 44] = float(reg_exp[self.reg_valid].mean()) if self.reg_valid.any() else 0.0
        g[0, 45] = min(1.0, float(in_flight_bldgs) / 12.0)
        g[0, 46] = 0.0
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

        # --- Region [1, 36, 32] ---
        R = np.zeros((1, MAX_REGIONS, REGION_FEAT_DIM), dtype=np.float32)
        z_btk = reg_z @ ZOMBIE_BTK_W
        t3_btk = reg_z[:, 3] * 6.0 + (reg_z[:, 4] + reg_z[:, 5]) * 3.0
        front_nb = (self.reg_adj.astype(np.float32) @ (reg_exp < 0.5).astype(np.float32))
        st = self.graph.region_static

        # Count currently saturated build actions per region under live Tesla grid (honest spatial-grid signal)
        ctrl_reg = reg_ctrl & self.reg_valid
        empty_cnt_r = np.zeros(MAX_REGIONS, dtype=np.int32)
        for (fa, fr), cval in self.region_spot_empty.items():
            ct, exh = cval[0], cval[1]
            if ct == n_en_teslas and cur_hours < exh and fa != ACT_EXPAND_TESLA and 0 <= fr < MAX_REGIONS:
                empty_cnt_r[fr] += 1
        for fr, sat_hf in self.hunter_fish_saturated.items():
            if sat_hf[0] == n_en_teslas and cur_hours < sat_hf[1] and 0 <= fr < MAX_REGIONS:
                empty_cnt_r[fr] += 1
        wood_starved_grid = (
            ctrl_reg
            & (float(eco.get("woodProd", 0.0)) <= 0.1)
            & (float(eco.get("wood", 0.0)) <= 25.0)
            & (empty_cnt_r >= 1)
            & (tesla_built_r < 5.0)
            & (tesla_pend_r < 0.5)
        )
        packed_needs_grid = (
            (ctrl_reg & (empty_cnt_r >= 2) & (tesla_built_r < 3.0) & (reg_eng < 0.55) & (tesla_pend_r < 0.5))
            | wood_starved_grid
        )
        obs_cov = np.where(packed_needs_grid, np.minimum(eff_cov, 0.45), eff_cov)

        R[0, :, 0] = reg_ctrl.astype(np.float32)
        R[0, :, 1] = 0.0
        R[0, squad_reg, 2] = 1.0
        R[0, :, 3] = reg_exp
        R[0, :, 4] = np.clip(front_nb / 4.0, 0.0, 1.5) * vis_gate
        R[0, :, 5] = obs_cov * vis_gate  # Exact live 2D Tesla Power Coverage [0..1] (honestly reflects saturated grid!)
        R[0, :, 6] = np.clip(d_self / 160.0, 0.0, 2.0) * vis_gate
        R[0, :, 7] = 2.0 * vis_gate
        R[0, :, 8] = (rel_xy[:, 0] / rel_dist) * vis_gate
        R[0, :, 9] = (rel_xy[:, 1] / rel_dist) * vis_gate
        R[0, :, 10] = (st[:, 0] / 400.0) * reg_exp
        R[0, :, 11] = (np.maximum(0.0, st[:, 1] - parsed["reg_houses"]) / 25.0) * reg_exp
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
        R[0, :, 22] = 0.0
        R[0, :, 23] = (np.log1p(reg_noi) / 6.5) * vis_gate
        R[0, :, 24] = (parsed["reg_houses"] / 25.0) * vis_gate
        R[0, :, 25] = st[:, 11] * reg_exp
        R[0, :, 26] = (st[:, 10] / 12.0) * reg_exp
        R[0, :, 27] = self.reg_valid.astype(np.float32) * vis_gate
        if REGION_FEAT_DIM >= 32:
            R[0, :, 28] = (self.bp_reg[:, 0] / 60.0) * vis_gate
            R[0, :, 29] = (self.bp_reg[:, 1] / 3.0) * vis_gate
            R[0, :, 30] = (self.bp_reg[:, 2] / 8.0) * vis_gate
            R[0, :, 31] = (self.bp_reg[:, 3] / 20.0) * vis_gate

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
        C[0, :, 5] = (parsed["chk_wall_tier"] > 0).astype(np.float32) * c_vis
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
        C[0, :, 16] = (1.0 if def_tech >= 2 else 0.0) * c_vis
        C[0, :, 17] = c_vis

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
        gather_reg = (ctrl_reg | (self.reg_valid & (reg_exp >= 0.45) & (z_sum < 8.0))) & pow_reg

        # 1. Pure Game-Rule Scouting (delegate guard-safe scout selection to UnlimitedTacticalMicro)
        adj_exp = (self.reg_adj.astype(np.float32) @ (reg_exp >= 0.25).astype(np.float32)) > 0
        scout_cand = self.reg_valid & (reg_exp < 0.85) & adj_exp
        scout_pool = self.micro.get_macro_squad(parsed, "scout")
        if len(scout_pool) >= 1 and (cur_hours - self.last_scout_h) >= 4.0 and scout_cand.any():
            am[0, ACT_SCOUT_FRONTIER] = True
            tm[0, ACT_SCOUT_FRONTIER, :MAX_REGIONS] = scout_cand

        # 2. Pure Game-Rule Housing (zero artificial wood/colonist lock — model decides!)
        can_house = (
            len(obs.get("upgradeableHouses") or []) > 0
            or build_ready.get("ZX.Entities.TentHouse", False)
            or build_ready.get("ZX.Entities.CottageHouse", False)
            or build_ready.get("ZX.Entities.StoneHouse", False)
        )
        if can_house and (ctrl_reg & pow_reg).any():
            am[0, ACT_EXPAND_HOUSING] = True
            tm[0, ACT_EXPAND_HOUSING, :MAX_REGIONS] = ctrl_reg & pow_reg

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
                if sat is None or sat[0] != n_en_teslas or cur_hours >= sat[1]:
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
            stone_reg = gather_reg & (st[:, 4] > 0)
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

        # 5. Pure Game-Rule Power Generation (MillWood / PowerPlant — guard against burning last 20W on an
        # unnecessary early Mill when 0 Sawmills exist and E_free >= 8, which would wood-lock Tesla expansion!)
        mill_wood_lock = (
            (not build_ready.get("ZX.Entities.PowerPlant", False))
            and float(eco.get("woodProd", 0.0)) <= 0.1
            and len(b_dict.get("Sawmill", [])) == 0
            and wood <= 25.0
            and eng_f >= 8.0
        )
        if (not mill_wood_lock) and (build_ready.get("ZX.Entities.MillWood", False) or build_ready.get("ZX.Entities.PowerPlant", False)) and (ctrl_reg & pow_reg).any():
            am[0, ACT_BUILD_POWER] = True
            tm[0, ACT_BUILD_POWER, :MAX_REGIONS] = ctrl_reg & pow_reg

        # 6. Pure Game-Rule Explicit 2D Tesla Power Grid Expansion (`ACT_EXPAND_TESLA = 26`)
        if build_ready.get("ZX.Entities.EnergyWoodTower", False):
            has_pow_nb = (self.reg_adj.astype(np.float32) @ (eff_cov >= 0.35).astype(np.float32)) > 0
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
        if next_fac is not None and (ctrl_reg & pow_reg).any():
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

        # 10. Vision Tower
        if (build_ready.get("ZX.Entities.LookoutTower", False) or build_ready.get("ZX.Entities.RadarTower", False)) and (ctrl_reg & pow_reg).any():
            am[0, ACT_BUILD_VISION_TOWER] = True
            tm[0, ACT_BUILD_VISION_TOWER, :MAX_REGIONS] = ctrl_reg & pow_reg

        # 11. Exact Vanilla Unit Training (`vanilla_zxrules_exact.json`: Ranger=0F, Soldier=1F, Sniper=1F, Thanatos=2F+20O!)
        if len(rax_enabled) > 0 and wkr_f >= 1:
            if gold >= 120 and wood >= 2:
                am[0, ACT_TRAIN_RANGER] = True
                tm[0, ACT_TRAIN_RANGER] = canon
            if food_f >= 1 and gold >= 240 and iron >= 2:
                am[0, ACT_TRAIN_SOLDIER] = True
                tm[0, ACT_TRAIN_SOLDIER] = canon
            if food_f >= 1 and unit_tech >= 1 and gold >= 300 and wood >= 2 and iron >= 2:
                am[0, ACT_TRAIN_SNIPER] = True
                tm[0, ACT_TRAIN_SNIPER] = canon
        if len(eng_enabled) > 0 and wkr_f >= 1 and food_f >= 2 and gold >= 600 and iron >= 10 and oil >= 20:
            am[0, ACT_TRAIN_HEAVY_AOE] = True
            tm[0, ACT_TRAIN_HEAVY_AOE] = canon

        # 12. Chokepoint Fortify & Garrison (exact vanilla ZXRules parity: WoodWall line 110G+28W;
        # Ballista 500G+20W+3E+3Wk; ShockingTower 600G+30W+30S+20E+2Wk; Executor 1200G+20I+10O+10E+5Wk!)
        touches_ctrl = u_ctrl | v_ctrl
        inner_cov = np.where(u_ctrl, eff_cov[u_e], eff_cov[v_e])
        aff_early = (gold >= 110.0) & (wood >= 28.0)
        aff_bal = bool(build_ready.get("ZX.Entities.Ballista", False)) and (gold >= 500.0) and (wood >= 20.0) and (eng_f >= 3.0 * self.energy_mul) and (wkr_f >= 3.0)
        aff_shk = bool(build_ready.get("ZX.Entities.ShockingTower", False)) and (gold >= 600.0) and (wood >= 30.0) and (stone >= 30.0) and (eng_f >= 20.0 * self.energy_mul) and (wkr_f >= 2.0)
        aff_exe = bool(build_ready.get("ZX.Entities.Executor", False)) and (gold >= 1200.0) and (iron >= 20.0) and (oil >= 10.0) and (eng_f >= 10.0 * self.energy_mul) and (wkr_f >= 5.0)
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
        chk_aff = np.where(parsed["chk_wall_tier"] < 0.5, aff_early | turret_ready, turret_ready)
        max_wall_tier = 1.0 if def_tech == 0 else (2.0 if def_tech == 1 else 3.0)
        wall_cd_ok = np.array([(cur_hours - self.last_wall_chk_h.get(ci, -100.0)) >= 16.0 for ci in range(MAX_CHOKEPOINTS)], dtype=bool)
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
        # Walls require the actual choke midpoint to be powered and outer region explored (`v_exp >= 0.20`);
        # unlocked freestanding perimeter turrets (Ballista/Shock/Executor) can also deploy right onto the
        # powered inner edge facing an open frontier choke (`chk_d_cc <= 38`, `u_exp >= 0.30`, `inner_cov >= 0.45`)!
        geom_fort_ok = (
            (chk_powered & (u_exp >= 0.35) & (v_exp >= 0.20) & (inner_cov >= 0.65))
            | (turret_ready & (chk_powered | (chk_d_cc <= 38.0)) & (u_exp >= 0.30) & (inner_cov >= 0.45))
        )
        fort_cand = (
            self.chk_valid
            & touches_ctrl
            & geom_fort_ok
            & (parsed["chk_wall_tier"] < max_wall_tier)
            & wall_cd_ok
            & chk_aff
        )
        can_wall = build_ready.get("ZX.Entities.WallWood", False) or build_ready.get("ZX.Entities.WallStone", False)
        if (can_wall or turret_ready) and fort_cand.any():
            am[0, ACT_FORTIFY_CHOKEPOINT] = True
            tm[0, ACT_FORTIFY_CHOKEPOINT, MAX_REGIONS:] = fort_cand

        is_frontier_c = u_ctrl ^ v_ctrl
        not_cur_gar = np.arange(MAX_CHOKEPOINTS) != self.garrisoned_chk
        gar_cand = self.chk_valid & touches_ctrl & (u_exp >= 0.30) & not_cur_gar
        gar_squad = self.micro.get_macro_squad(parsed, "garrison", wave_imminent=(hrs_to_wave < 24.0))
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
        gar_needed = ((hrs_to_wave <= 48.0) and (not cur_gar_wave_ok)) or ((hrs_to_wave > 48.0) and (self.active_clear_reg < 0) and (not cur_gar_valid_fr))
        if gar_needed and (len(gar_squad) >= 2) and ((total_army >= 6.0) or (hrs_to_wave < 24.0)) and (cur_hours - self.last_garrison_h) >= 8.0 and gar_cand.any():
            am[0, ACT_GARRISON_CHOKEPOINT] = True
            tm[0, ACT_GARRISON_CHOKEPOINT, MAX_REGIONS:] = gar_cand

        # Region Clear & Retreat
        not_cur_clr = np.arange(MAX_REGIONS) != self.active_clear_reg
        adj_ctrl = (self.reg_adj.astype(np.float32) @ reg_ctrl.astype(np.float32)) > 0
        clr_cand = self.reg_valid & (~reg_ctrl) & (reg_exp >= 0.20) & adj_ctrl & not_cur_clr
        if total_army >= 6.0 and (hrs_to_wave > 24.0) and (cur_hours - self.last_clear_order_h) >= 6.0 and clr_cand.any():
            am[0, ACT_CLEAR_REGION] = True
            tm[0, ACT_CLEAR_REGION, :MAX_REGIONS] = clr_cand

        if total_army >= 3.0 and (self.active_clear_reg >= 0 and reg_noi.max() >= 95.0):
            am[0, ACT_RETREAT_SILENCE] = True
            tm[0, ACT_RETREAT_SILENCE, :MAX_REGIONS] = canon[:MAX_REGIONS]

        # Pure spatial geometry cache: mask out (act_id, reg_i) where FindBuildSpot just confirmed
        # no legal green tile exists right now, automatically expiring after 10 in-game hours OR when
        # a new EnergyWoodTower expands the live grid (so cleared forests / rebuilt Sawmills unlock immediately!).
        cur_afford_tags = {
            ACT_BUILD_FOOD: 1 if farm_ready else 0,
            ACT_BUILD_POWER: 1 if bool(build_ready.get("ZX.Entities.PowerPlant", False)) else 0,
        }
        for (fa, fr), cached_val in list(self.region_spot_empty.items()):
            cached_t, expire_h, cached_tag = cached_val
            cur_tag = cur_afford_tags.get(fa, 0)
            if cached_t == n_en_teslas and cur_hours < expire_h and cached_tag >= cur_tag:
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
            "choke_feat": net_inputs["choke_feat"],
            "choke_edges": net_inputs["choke_edges"],
            "action_mask": net_inputs["action_mask"],
            "target_mask": net_inputs["target_mask"],
        }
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
            probs = np.where(net_inputs["action_mask"][0], probs, 0.0)
            s = probs.sum()
            act_id = int(self.rng.choice(NUM_MACRO_ACTIONS, p=probs / s)) if s > 1e-8 else ACT_WAIT_SAVE_GOLD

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
        if self.placer is not None and self._last_obs is not None and self._last_parsed is not None and b_type in LIVE_TYPE_TO_CAT:
            # When placing T1 housing/civic near CC with a persistent MasterBlueprint, gently shift the 48x48
            # probe center midway between CC and T1 Market so the entire r=13 M∩B city fits inside the window!
            probe_cx, probe_cy = float(cx), float(cy)
            if (
                self.blueprint is not None
                and getattr(self.blueprint, "city_hubs", None)
                and b_type in ("ZX.Entities.TentHouse", "ZX.Entities.Market", "ZX.Entities.Bank")
                and math.hypot(probe_cx - self.home_xy[0], probe_cy - self.home_xy[1]) <= 10.0
            ):
                t1_m = self.blueprint.city_hubs[0].market_xy
                if math.hypot(t1_m[0] - self.home_xy[0], t1_m[1] - self.home_xy[1]) <= 26.0:
                    probe_cx = 0.50 * self.home_xy[0] + 0.50 * float(t1_m[0])
                    probe_cy = 0.50 * self.home_xy[1] + 0.50 * float(t1_m[1])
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
                    pick = self.placer.select_spot(
                        probe=probe,
                        b_type=b_type,
                        parsed=self._last_parsed,
                        obs=self._last_obs,
                        min_iron=int(probe_args.get("minIron", 0)),
                        days_to_win=self.days_to_win,
                        macro_ort_inputs=self._last_macro_ort_in,
                    )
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

    def _place_tesla_in_region(
        self,
        cc_id: int,
        reg_i: int,
        parsed: Dict[str, Any],
        net_inputs: Dict[str, np.ndarray],
    ) -> bool:
        """Executes the model's explicit `ACT_EXPAND_TESLA` macro decision on target region `reg_i`.
        Pure spatial placement: expands 10..12 cells from the nearest enabled powered anchor toward
        the nearest explored unpowered Stone/Iron/Wood vein or chokepoint in `reg_i`!"""
        anchors: List[Tuple[float, float]] = [self.home_xy]
        all_teslas: List[Tuple[float, float]] = []
        for tw in (parsed["buildings"].get("EnergyWoodTower") or []):
            tx_w, ty_w = float(tw["x"]), float(tw["y"])
            all_teslas.append((tx_w, ty_w))
            if tw.get("enabled"):
                anchors.append((tx_w, ty_w))

        rx, ry = float(self.reg_cent[reg_i, 0]), float(self.reg_cent[reg_i, 1])
        # When neural spatial placement is active, let SpatialPlacementUNet inspect the full 48x48
        # window around the target region (or home CC) in one shot before falling back to radial hints!
        if self.placer is not None:
            tcx, tcy = self.home_xy if reg_i == self.home_reg else (rx, ry)
            if self._try_place_near(cc_id, "ZX.Entities.EnergyWoodTower", tcx, tcy, max_r=24, min_r=4):
                return True
        candidate_targets: List[Tuple[float, float]] = []

        # Fog-honest resource direction: check explored cells (`exp32 >= 0.05`) for unpowered Stone(3)/Iron(4)/Forest(2)!
        if self.map_objects is not None and "_exp32" in net_inputs:
            exp32 = net_inputs["_exp32"]
            eng32 = net_inputs["_eng32"]
            obj = self.map_objects
            hx, hy = self.home_xy
            # Priority: Stone (3) > Iron (4) > Wood (2) near home_reg (strictly explored & currently unpowered!)
            for code in (3, 4, 2):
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
                if any((px - ox) ** 2 + (py - oy) ** 2 < 49.0 for ox, oy in all_teslas):
                    continue
                if self._try_place_near(cc_id, "ZX.Entities.EnergyWoodTower", px, py, max_r=6, min_r=0):
                    return True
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
        cur_h = float(obs["gameTimeMs"]) / 2500.0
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
            scouts = self.micro.get_macro_squad(parsed, "scout")
            if not scouts:
                return False
            scout = scouts[0]
            dx, dy = rx - scout["x"], ry - scout["y"]
            d = max(1.0, math.hypot(dx, dy))
            step = min(12.0, d)
            tx = float(np.clip(scout["x"] + dx / d * step, 8.0, self.n_cells - 8.0))
            ty = float(np.clip(scout["y"] + dy / d * step, 8.0, self.n_cells - 8.0))
            res = self.client.try_call(
                "issue_command",
                {"type": 2, "commandName": "ZX.Commands.Attack", "ids": [scout["id"]], "x": tx, "y": ty},
                timeout=5.0,
            )
            self.micro.notify_macro_order([scout["id"]], duration_s=5.0)
            self.last_scout_reg = reg_i
            self.last_scout_h = cur_h
            return bool(res and res.get("dispatched"))

        if act_id == ACT_EXPAND_HOUSING:
            # Prefer in-place Tent -> Cottage -> StoneHouse upgrades when available!
            upgs = obs.get("upgradeableHouses") or []
            if upgs:
                u_ids = [int(h["id"]) for h in upgs[:3]]
                res = self.client.try_call("batch_upgrade_probe", {"action": "batch_upgrade", "ids": u_ids}, timeout=6.0)
                if res and int(res.get("attempted", 0)) > 0:
                    return True
            b_type = (
                "ZX.Entities.StoneHouse" if build_ready.get("ZX.Entities.StoneHouse", False)
                else ("ZX.Entities.CottageHouse" if build_ready.get("ZX.Entities.CottageHouse", False) else "ZX.Entities.TentHouse")
            )
            max_batch = 4 if b_type == "ZX.Entities.TentHouse" else 2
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
                ok = self._try_place_near(cc_id, "ZX.Entities.Quarry", hx, hy, max_r=40, min_r=2, extra={"minIron": 2})
            return ok

        if act_id == ACT_BUILD_OIL:
            ok = self._try_place_near(cc_id, "ZX.Entities.OilPlatform", rx, ry, max_r=30, min_r=0, extra={"minOil": 1})
            if not ok:
                ok = self._try_place_near(cc_id, "ZX.Entities.OilPlatform", hx, hy, max_r=44, min_r=2, extra={"minOil": 1})
            return ok

        if act_id == ACT_EXPAND_TESLA:
            return self._place_tesla_in_region(cc_id, reg_i, parsed, net_inputs)

        if act_id == ACT_BUILD_POWER:
            if build_ready.get("ZX.Entities.PowerPlant", False) and obs["economy"]["workersFree"] >= 12:
                if self._try_place_near(cc_id, "ZX.Entities.PowerPlant", hx, hy, max_r=28, min_r=4):
                    return True
            ok = self._try_place_near(cc_id, "ZX.Entities.MillWood", rx, ry, max_r=24, min_r=2)
            if not ok:
                ok = self._try_place_near(cc_id, "ZX.Entities.MillWood", hx, hy, max_r=30, min_r=3)
            return ok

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
                self.techs_researched.append(f"D{obs['colonyDay']}:{tc['cmdName'].split('.')[-1]}")
                if act_id == ACT_RESEARCH_DEFENSE_TECH:
                    self.last_wall_chk_h.clear()
                return True
            return False

        if act_id == ACT_BUILD_MILITARY_PROD:
            b_type = (
                "ZX.Entities.AdvancedUnitCenter"
                if (build_ready.get("ZX.Entities.AdvancedUnitCenter", False) and len(b_dict.get("AdvancedUnitCenter", [])) < 2)
                else "ZX.Entities.SoldiersCenter"
            )
            return self._try_place_near(cc_id, b_type, hx, hy, max_r=24, min_r=5)

        if act_id == ACT_BUILD_VISION_TOWER:
            b_type = "ZX.Entities.RadarTower" if build_ready.get("ZX.Entities.RadarTower", False) else "ZX.Entities.LookoutTower"
            return self._try_place_near(cc_id, b_type, rx, ry, max_r=22, min_r=2)

        if act_id in (ACT_TRAIN_RANGER, ACT_TRAIN_SOLDIER, ACT_TRAIN_SNIPER, ACT_TRAIN_HEAVY_AOE):
            if act_id == ACT_TRAIN_HEAVY_AOE:
                prod_b = [b for b in b_dict.get("AdvancedUnitCenter", []) if b["enabled"]]
                u_type = "ZX.Entities.Thanatos"
            else:
                prod_b = [b for b in b_dict.get("SoldiersCenter", []) if b["enabled"]]
                u_type = (
                    "ZX.Entities.Ranger" if act_id == ACT_TRAIN_RANGER
                    else ("ZX.Entities.SoldierRegular" if act_id == ACT_TRAIN_SOLDIER else "ZX.Entities.Sniper")
                )
            if not prod_b:
                return False
            dispatched = 0
            for b in prod_b[:2]:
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
            # Require the actual chokepoint to lie within live powered grid for walling (NEVER yank distant walls
            # back into the housing core!); for unlocked turrets (Ballista/Shock/Executor), if the graph choke
            # midpoint lies slightly outside current Tesla reach, deploy the turret on our powered perimeter edge
            # facing that exact flank (`r >= 9.0` from CC)!
            anchors_r: List[Tuple[float, float, float]] = [(self.home_xy[0], self.home_xy[1], 16.0)]
            for tw in (parsed["buildings"].get("EnergyWoodTower") or []):
                if tw.get("enabled"):
                    anchors_r.append((float(tw["x"]), float(tw["y"]), 13.5))
            ax, ay, a_rad = min(anchors_r, key=lambda p: (p[0] - cx) ** 2 + (p[1] - cy) ** 2)
            d_a = math.hypot(cx - ax, cy - ay)
            if d_a > 16.0:
                if not turret_ready:
                    self.last_wall_chk_h[chk_i] = cur_h - 4.0
                    return False
                # Project turret anchor onto the outer edge of the nearest power anchor facing `(cx, cy)`
                ux_out, uy_out = (cx - ax) / max(1.0, d_a), (cy - ay) / max(1.0, d_a)
                edge_d = max(4.0, a_rad - 2.5)
                twr_x = ax + ux_out * edge_d
                twr_y = ay + uy_out * edge_d
                # Keep freestanding perimeter turret outside inner CC housing pocket (`r >= 9.0`)
                d_h_t = math.hypot(twr_x - hx, twr_y - hy)
                if d_h_t < 9.0:
                    dx_hc, dy_hc = cx - hx, cy - hy
                    d_hc = max(1.0, math.hypot(dx_hc, dy_hc))
                    twr_x = hx + (dx_hc / d_hc) * 11.5
                    twr_y = hy + (dy_hc / d_hc) * 11.5
                placed_turret = False
                for twr_t in ("ZX.Entities.Executor", "ZX.Entities.ShockingTower", "ZX.Entities.Ballista"):
                    if build_ready.get(twr_t, False):
                        if self._try_place_near(cc_id, twr_t, twr_x, twr_y, max_r=11, min_r=0):
                            placed_turret = True
                            break
                        if self._try_place_near(cc_id, twr_t, 0.5 * (twr_x + hx), 0.5 * (twr_y + hy), max_r=16, min_r=5):
                            placed_turret = True
                            break
                self.last_wall_chk_h[chk_i] = cur_h if placed_turret else (cur_h + 24.0)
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
            # Place Ballista / ShockingTower / Executor behind an anchored/existing wall line,
            # OR directly as a freestanding perimeter turret on wide open plains where cliff-to-cliff <=18 walling is impossible!
            if not placed_any and float(parsed["chk_wall_tier"][chk_i]) < 0.5 and not turret_ready:
                # No cliff-to-cliff anchored wall segment exists here yet and no turret is unlocked: do NOT drop a floating stub!
                # Apply a 40h backoff on this choke so Fortify_Chokepoint immediately serves other open flanks.
                self.last_wall_chk_h[chk_i] = cur_h + 24.0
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
            self.last_wall_chk_h[chk_i] = cur_h if placed_any else (cur_h + 24.0)
            return placed_any

        if act_id == ACT_GARRISON_CHOKEPOINT:
            squad = self.micro.get_macro_squad(parsed, "garrison", wave_imminent=(self._last_hrs_to_wave < 24.0))
            if not squad:
                return False
            cx, cy = float(self.chk_static[chk_i, 1]), float(self.chk_static[chk_i, 2])
            dx, dy = hx - cx, hy - cy
            d = max(1.0, math.hypot(dx, dy))
            tx = float(np.clip(cx + dx / d * 5.0, 8.0, self.n_cells - 8.0))
            ty = float(np.clip(cy + dy / d * 5.0, 8.0, self.n_cells - 8.0))
            s_ids = [u["id"] for u in squad]
            res = self.client.try_call(
                "issue_command",
                {"type": 2, "commandName": "ZX.Commands.Attack", "ids": s_ids, "x": tx, "y": ty},
                timeout=5.0,
            )
            self.micro.notify_macro_order(s_ids, duration_s=8.0)
            if isinstance(self.micro, NeuralTacticalMicro):
                self.micro.set_macro_goal(GOAL_GARRISON_CHOKE, tx, ty, urgency=0.95 if self._last_hrs_to_wave < 24.0 else 0.70, is_wave=(self._last_hrs_to_wave < 18.0))
            self.garrisoned_chk = chk_i
            self.last_garrison_h = cur_h
            self.active_clear_reg = -1
            return bool(res and res.get("dispatched"))

        if act_id == ACT_CLEAR_REGION:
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
            c_ids = [u["id"] for u in combat]
            res = self.client.try_call(
                "issue_command",
                {"type": 2, "commandName": "ZX.Commands.Attack", "ids": c_ids, "x": tx, "y": ty},
                timeout=5.0,
            )
            self.micro.notify_macro_order(c_ids, duration_s=6.0)
            if isinstance(self.micro, NeuralTacticalMicro):
                self.micro.set_macro_goal(GOAL_CLEAR_PUSH, tx, ty, urgency=0.65, is_wave=False)
            self.active_clear_reg = reg_i
            self.last_clear_order_h = cur_h
            return bool(res and res.get("dispatched"))

        if act_id == ACT_RETREAT_SILENCE:
            squad = self.micro.get_macro_squad(parsed, "retreat")
            if not squad:
                return False
            s_ids = [u["id"] for u in squad]
            res = self.client.try_call("move_units", {"ids": s_ids, "x": hx, "y": hy}, timeout=5.0)
            self.micro.notify_macro_order(s_ids, duration_s=4.0)
            if isinstance(self.micro, NeuralTacticalMicro):
                self.micro.set_macro_goal(GOAL_RETREAT_SILENCE, hx, hy, urgency=0.90, is_wave=False)
            self.active_clear_reg = -1
            return bool(res and res.get("dispatched"))

        return False

    def run_reactive_defense_micro(self, obs: Dict[str, Any], parsed: Dict[str, Any]) -> Dict[str, int]:
        """Delegates live tactical control to `NeuralTacticalMicro` (when loaded) or `UnlimitedTacticalMicro`."""
        if isinstance(self.micro, NeuralTacticalMicro):
            cur_h = float(obs["gameTimeMs"]) / 2500.0
            hrs_w = 240.0
            for wh in self.wave_hours:
                if wh > cur_h:
                    hrs_w = min(240.0, wh - cur_h)
                    break
            self.micro.is_wave = 1.0 if hrs_w <= 16.0 else 0.0
            if hrs_w > 36.0 and self.active_clear_reg < 0 and self.garrisoned_chk < 0:
                self.micro.goal_type = GOAL_PATROL_DEFEND
                self.micro.goal_pos = self.home_xy
                self.micro.macro_urgency = 0.55
        return self.micro.step(obs, parsed)

    def run_match(self, max_minutes: float = 20.0) -> Dict[str, Any]:
        t_start = time.time()
        last_log_day = -1
        last_log_t = 0.0
        prev_tps_t = t_start
        prev_tps_tick = 0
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

        while (time.time() - t_start) < max_minutes * 60.0:
            obs = self.client.try_call("ai_live_obs", {}, timeout=12.0)
            if not obs or not obs.get("ok"):
                time.sleep(0.5)
                continue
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

            self.peak_colonists = max(self.peak_colonists, int(eco["colonists"]))
            for k in ("Ranger", "Soldier", "Sniper", "Heavy"):
                self.peak_army[k] = max(self.peak_army[k], len(u_dict[k]))

            # Auto-unpause whenever no Mayor popup is waiting, and keep simulation speed steady!
            if obs.get("paused") and not obs.get("mayorWindowOpen"):
                self.client.try_call("set_paused", {"paused": False}, timeout=4.0)
                self.client.try_call("set_game_speed", {"speed": self.sim_speed}, timeout=4.0)
            elif not obs.get("paused") and abs(float(obs.get("gameSpeed", 1.0)) - self.sim_speed) > 0.4:
                self.client.try_call("set_game_speed", {"speed": self.sim_speed}, timeout=4.0)

            # Unlimited dynamic task-group reactive micro (~0.25s cadence)
            self.run_reactive_defense_micro(obs, parsed)

            # Macro ONNX inference runs at exact trained 4.0h in-game cadence (`decision_interval_hours=4`,
            # or immediately on Mayor popup!) so Gold accumulates cleanly between 8h ticks just like training.
            cur_h = float(obs["gameTimeMs"]) / 2500.0
            if obs.get("mayorWindowOpen") or (cur_h - self.last_macro_h) >= 4.0:
                self.last_macro_h = cur_h
                net_in = self.build_onnx_inputs(obs, parsed)
                act_id, tgt_id, val, dt_ms = self.infer_action(net_in)
                act_name = ACTION_NAMES[act_id]
                self.action_counts[act_name] += 1

                ok = self.execute_action(act_id, tgt_id, obs, parsed, net_in)
                if act_id != ACT_WAIT_SAVE_GOLD:
                    self.decision_log.append(
                        f"D{day:02d}H{hr:02d} {act_name}(t={tgt_id},ok={int(ok)}) G={int(eco['gold'])} W={int(eco['wood'])} S={int(eco['stone'])} F={int(eco['foodFree'])} E={int(eco['energyFree'])} Wk={int(eco['workersFree'])}"
                    )
                if ok:
                    self.exec_success[act_name] += 1
                else:
                    self.exec_fail[act_name] += 1
                    br_now = obs.get("buildCmdsReady") or {}
                    n_tes_now = int(net_in.get("_n_en_teslas", 0))
                    if act_id == ACT_BUILD_FOOD and tgt_id < MAX_REGIONS and not br_now.get("ZX.Entities.Farm", False):
                        # Hunter/Fisherman exhausted while Farm is unaffordable (W<30): mark HF saturated WITHOUT poisoning Farm!
                        self.hunter_fish_saturated[int(tgt_id)] = (n_tes_now, cur_h + 72.0)
                    elif act_id in (
                        ACT_BUILD_WOOD, ACT_BUILD_STONE, ACT_BUILD_IRON, ACT_BUILD_OIL,
                        ACT_BUILD_FOOD, ACT_BUILD_POWER, ACT_BUILD_TECH_FACILITY,
                        ACT_BUILD_MILITARY_PROD, ACT_EXPAND_HOUSING, ACT_EXPAND_TESLA,
                    ) and tgt_id < MAX_REGIONS:
                        a_tag = 1 if (
                            (act_id == ACT_BUILD_FOOD and br_now.get("ZX.Entities.Farm", False))
                            or (act_id == ACT_BUILD_POWER and br_now.get("ZX.Entities.PowerPlant", False))
                        ) else 0
                        self.region_spot_empty[(act_id, int(tgt_id))] = (n_tes_now, cur_h + 72.0, a_tag)
                    else:
                        self.failed_act_cooldown_h[act_id] = cur_h + 4.0
                step_idx += 1
            else:
                act_name, val, dt_ms = "MicroTick", 0.0, 0.0

            # Capture periodic real offscreen panoramas (and immediately resume speed afterwards)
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

            time.sleep(0.25)

        # Final panorama at match end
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
        # Filter out minor Day 1-4 roaming events; track genuine major attack waves (`>= Day 5`)!
        if (ev.get("attackCC") or ev.get("isFinalSwarm")) and st_h >= 120.0:
            wave_hours.append(st_h)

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
            live_bp = solve_oracle_blueprint(snap, cc_index=0, device="cuda")
            render_blueprint_png(snap, live_bp, out_dir / "oracle_blueprint.png", title=f"Live {args.theme}/{args.seed} OracleBlueprint")
            print(
                f"[LiveAI] OracleBlueprint ready in {(time.perf_counter()-t_bp)*1000:.0f}ms: "
                f"T1={int(live_bp.summary.get('t1_houses',0))}h (g={live_bp.summary.get('t1_grass_pct',0):.0f}%) "
                f"T1w={int(live_bp.summary.get('t1_wall_tiles',0))}t seal={int(live_bp.summary.get('t1_sealed_1x',0))} "
                f"-> {out_dir / 'oracle_blueprint.png'}",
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
        placement_onnx_path=Path(args.placement_onnx) if args.placement_onnx else None,
        fused_onnx_path=Path(args.fused_onnx) if args.fused_onnx else None,
        micro_onnx_path=Path(args.micro_onnx) if args.micro_onnx else None,
        blueprint=live_bp,
        record_video_path=Path(args.record_video).resolve() if args.record_video else None,
    )
    report = ctrl.run_match(max_minutes=args.max_minutes)
    out_json = out_dir / "live_match_report.json"
    out_json.write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
    print(f"[LiveAI] Match complete -> {out_json}", flush=True)
    print(json.dumps({k: v for k, v in report.items() if k != "timeline"}, indent=2, ensure_ascii=False), flush=True)


if __name__ == "__main__":
    main()
