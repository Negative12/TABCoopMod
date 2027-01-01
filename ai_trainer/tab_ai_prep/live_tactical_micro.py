"""Unlimited Dynamic Task-Group Tactical Micro & Safe-Perimeter Placement Engine.

Standalone operations layer decoupled from the macro ONNX policy (`LiveOnnxAiController`)
so it can be tested immediately against any frozen macro checkpoint (e.g. v6 ONNX) and
later ported 1:1 into an in-process C# `AiSidecar`.

Design principles:
1. ZERO macro decision overrides: never changes what to build/research/train.
2. Unlimited dynamic task groups: no 1..8 or 3-squad cap; spawns as many simultaneous
   perimeter sectors, parallel intruder intercept clusters, single-unit wounded pullbacks,
   and wave/clearing task groups as the battlefield requires, batching units per target
   into 1 `NetCommand` for minimal lockstep bandwidth.
3. Windup-friendly throttling: TAB units (Snipers, Soldiers, Thanatos, Rangers) have long
   attack windups; never re-issue redundant commands to units safely firing on target.
4. Fog-honest live bright vision (`isWatched == 1`) + explored memory (`exploredArr`),
   zero black-fog peeking.
"""

from __future__ import annotations

from collections import Counter
from dataclasses import dataclass, field
import math
import time
from typing import Any, Callable, Dict, List, Optional, Set, Tuple
import numpy as np


# Exact Vanilla v1.0.14.29 max HP values (from `vanilla_zxrules_exact.json`)
UNIT_MAX_HP: Dict[str, int] = {
    "Ranger": 60,
    "SoldierRegular": 120,
    "Sniper": 150,
    "Lucifer": 500,
    "Thanatos": 250,
    "Titan": 800,
}

# Building emergency breach thresholds (completed `enabled == True` buildings actively bitten by adjacent zombies)
BUILDING_DEMOLISH_HP_THRESH: Dict[str, int] = {
    "TentHouse": 54,       # vanilla max 60
    "CottageHouse": 118,   # vanilla max 200
    "StoneHouse": 210,     # vanilla max 500
    "Sawmill": 55,         # vanilla max 200 (prevents 4 infected workers spawning inside perimeter)
    "MillWood": 55,        # vanilla max 200
    "Quarry": 55,          # vanilla max 200
    "HunterCottage": 45,   # vanilla max 160
    "FishermanCottage": 45,# vanilla max 160
    "Farm": 80,            # vanilla max 300
}

# Only high-cascade civil housing may be legally demolished to cut an infection firewall
# (strictly NEVER workshops, barracks, power, walls, or turrets).
FIREWALL_DEMOLISH_NAMES: Set[str] = {
    "TentHouse",
    "CottageHouse",
    "StoneHouse",
}

# Exact vanilla max HP for post-clear `ZX.Commands.Repair` checks (supplemented by live `bldg_peak_hp[bid]` tracking)
VANILLA_BLDG_MAX_HP: Dict[str, int] = {
    "CommandCenter": 5000,
    "TentHouse": 60,
    "CottageHouse": 200,
    "StoneHouse": 500,
    "EnergyWoodTower": 140,
    "Sawmill": 200,
    "HunterCottage": 160,
    "FishermanCottage": 160,
    "Farm": 300,
    "Quarry": 200,
    "MillWood": 200,
    "MillIron": 400,
    "PowerPlant": 600,
    "WoodWorkshop": 500,
    "StoneWorkshop": 700,
    "Foundry": 900,
    "SoldiersCenter": 600,
    "AdvancedUnitCenter": 800,
    "Market": 500,
    "WareHouse": 500,
    "Bank": 600,
    "WallWood": 400,
    "GateWood": 600,
    "WallStone": 1000,
    "GateStone": 1500,
    "Ballista": 500,
    "ShockingTower": 600,
    "Executor": 800,
    "WatchTowerWood": 300,
    "WatchTowerStone": 600,
    "LookoutTower": 300,
    "RadarTower": 400,
}

# Threat priority weights per enemy category (`zt` from `AiLiveObsTool`: 0..7 zombies, 8 nest)
ZOMBIE_THREAT_WEIGHT: Dict[int, float] = {
    0: 1.0,   # Weak / Slow
    1: 1.4,   # Medium / Worker
    2: 1.8,   # Runner / Dressed
    3: 3.5,   # Chubby / Strong
    4: 4.5,   # Venom
    5: 5.5,   # Harpy
    6: 9.0,   # Mutant
    7: 12.0,  # Giant
}

HOUSING_BUILDING_TYPES: Set[str] = {
    "ZX.Entities.TentHouse",
    "ZX.Entities.CottageHouse",
    "ZX.Entities.StoneHouse",
}

CORE_INFRA_BUILDING_TYPES: Set[str] = {
    "ZX.Entities.MillWood",
    "ZX.Entities.PowerPlant",
    "ZX.Entities.WoodWorkshop",
    "ZX.Entities.StoneWorkshop",
    "ZX.Entities.Foundry",
    "ZX.Entities.SoldiersCenter",
    "ZX.Entities.AdvancedUnitCenter",
    "ZX.Entities.Market",
    "ZX.Entities.WareHouse",
    "ZX.Entities.Bank",
}

CIVIL_BUILDING_TYPES: Set[str] = HOUSING_BUILDING_TYPES | CORE_INFRA_BUILDING_TYPES

TURRET_BUILDING_TYPES: Set[str] = {
    "ZX.Entities.Ballista",
    "ZX.Entities.ShockingTower",
    "ZX.Entities.Executor",
    "ZX.Entities.WatchTowerWood",
    "ZX.Entities.WatchTowerStone",
}

RESOURCE_BUILDING_TYPES: Set[str] = {
    "ZX.Entities.Sawmill",
    "ZX.Entities.HunterCottage",
    "ZX.Entities.FishermanCottage",
    "ZX.Entities.Farm",
    "ZX.Entities.Quarry",
    "ZX.Entities.OilPlatform",
}

DEFENSE_BUILDING_NAMES: Set[str] = {
    "WallWood",
    "WallStone",
    "GateWood",
    "GateStone",
    "Ballista",
    "ShockingTower",
    "Executor",
}

TOWER_DEFENSE_NAMES: Set[str] = {
    "Ballista",
    "ShockingTower",
    "Executor",
}


def _angle_diff(a: float, b: float) -> float:
    return math.atan2(math.sin(a - b), math.cos(a - b))


@dataclass
class PerimeterSector:
    sector_id: int
    angle: float
    choke_x: float
    choke_y: float
    choke_dist: float
    guard_r: float = 12.0
    max_bldg_r: float = 8.0
    nearest_enemy_r: float = 999.0
    has_wall: bool = False
    has_tower: bool = False
    civil_bldg_cnt: int = 0
    house_cnt: int = 0
    patrol_p1: Tuple[float, float] = (0.0, 0.0)
    patrol_p2: Tuple[float, float] = (0.0, 0.0)
    assigned_unit_ids: List[int] = field(default_factory=list)


@dataclass
class ThreatCluster:
    cluster_id: int
    cx: float
    cy: float
    min_bldg_dist: float
    size: int
    watched_count: int
    threat_weight: float
    points: List[Tuple[float, float, int, int]]  # (x, y, zt, is_watched)


class UnlimitedTacticalMicro:
    """Unlimited dynamic task-group tactical controller for live TAB gameplay."""

    def __init__(
        self,
        home_xy: Tuple[float, float],
        home_reg: int,
        n_cells: int,
        chk_valid: np.ndarray,
        chk_edges: np.ndarray,
        chk_static: np.ndarray,
        dispatch_fn: Callable[[str, Dict[str, Any]], Any],
        windup_cooldown_s: float = 1.85,
        retreat_hp_ratio: float = 0.48,
        rejoin_hp_ratio: float = 0.80,
    ) -> None:
        self.home_xy = (float(home_xy[0]), float(home_xy[1]))
        self.home_reg = int(home_reg)
        self.n_cells = int(n_cells)
        self.dispatch = dispatch_fn
        self.windup_cooldown_s = float(windup_cooldown_s)
        self.retreat_hp_ratio = float(retreat_hp_ratio)
        self.rejoin_hp_ratio = float(rejoin_hp_ratio)

        # Build unlimited open-perimeter sectors from real topology chokepoints + angular gap fill
        self.sectors: List[PerimeterSector] = self._discover_sectors(chk_valid, chk_edges, chk_static)

        # Per-unit state (no fixed squad cap!)
        self.priority_assigned_ids: Set[int] = set()
        self.retreating_ids: Set[int] = set()
        self.demolished_ids: Set[int] = set()
        self._demolish_sent_t: Dict[int, float] = {}
        self.bldg_peak_hp: Dict[int, int] = {}
        self._repair_sent_t: Dict[int, float] = {}
        self._last_game_t: Optional[float] = None
        self.unit_sector_map: Dict[int, int] = {}            # unit_id -> sector_id
        self.unit_last_cmd_t: Dict[int, float] = {}          # unit_id -> wall time of last micro cmd
        self.unit_last_goal: Dict[int, Tuple[str, float, float]] = {}  # unit_id -> (kind, gx, gy)
        self.sector_last_guard_r: Dict[int, float] = {}      # sector_id -> last dispatched patrol radius
        self.scout_unit_id: Optional[int] = None
        self.macro_busy_until: Dict[int, float] = {}         # unit_id -> wall time protected for macro order
        self.prev_bldg_hp: Dict[int, int] = {}              # building_id -> previous tick HP for damage reflex
        self.last_cluster_count: int = 0
        self.peak_active_groups: int = 0

        # Diagnostic telemetry counters & structured breach/death/demolish logs
        self.stats: Counter[str] = Counter()
        self.breach_events: List[Dict[str, Any]] = []
        self.unit_deaths: List[Dict[str, Any]] = []
        self.demolish_events: List[Dict[str, Any]] = []
        self.pickup_events: List[Dict[str, Any]] = []
        self._prev_bldg_meta: Dict[int, Dict[str, Any]] = {}
        self._prev_unit_meta: Dict[int, Dict[str, Any]] = {}
        self._cur_day: int = 0
        self._cur_hour: int = 0
        self._last_dem_skip_t: float = -1e9
        self._breach_event_ids: Set[int] = set()
        self._breach_cut_history: List[Tuple[float, float, float, int]] = []  # (bx, by, last_t, total_cuts)

    def _reset_clock_state(self) -> None:
        self.unit_last_cmd_t.clear()
        self.unit_last_goal.clear()
        self.macro_busy_until.clear()
        self.prev_bldg_hp.clear()
        self.demolished_ids.clear()
        self._demolish_sent_t.clear()
        self.bldg_peak_hp.clear()
        self._repair_sent_t.clear()
        self._prev_bldg_meta.clear()
        self._prev_unit_meta.clear()
        self._last_dem_skip_t = -1e9
        self._breach_event_ids.clear()
        self._breach_cut_history.clear()
        self._last_game_t = None

    def _discover_sectors(
        self,
        chk_valid: np.ndarray,
        chk_edges: np.ndarray,
        chk_static: np.ndarray,
    ) -> List[PerimeterSector]:
        hx, hy = self.home_xy
        raw_chks: List[Tuple[float, float, float, float]] = []
        n_chk = int(chk_valid.shape[0])
        for c in range(n_chk):
            if not bool(chk_valid[c]):
                continue
            u, v = int(chk_edges[c, 0]), int(chk_edges[c, 1])
            if u == self.home_reg or v == self.home_reg:
                cx, cy = float(chk_static[c, 1]), float(chk_static[c, 2])
                d = math.hypot(cx - hx, cy - hy)
                ang = math.atan2(cy - hy, cx - hx)
                raw_chks.append((d, ang, cx, cy))
        raw_chks.sort(key=lambda t: t[0])

        sectors: List[PerimeterSector] = []
        # Keep EVERY distinct real opening (>= 57 deg apart so initial 4 Rangers don't over-fragment into 6+ wedges!)
        for d, ang, cx, cy in raw_chks:
            if all(abs(_angle_diff(ang, s.angle)) >= 1.00 for s in sectors):
                sectors.append(
                    PerimeterSector(
                        sector_id=len(sectors),
                        angle=ang,
                        choke_x=cx,
                        choke_y=cy,
                        choke_dist=max(12.0, d),
                    )
                )

        # Ensure zero blind arcs (> 85 deg uncovered wedge) by inserting virtual perimeter arcs
        if not sectors:
            for k in range(4):
                ang = -math.pi + (k + 0.5) * (math.pi / 2.0)
                sectors.append(
                    PerimeterSector(
                        sector_id=len(sectors),
                        angle=ang,
                        choke_x=hx + math.cos(ang) * 18.0,
                        choke_y=hy + math.sin(ang) * 18.0,
                        choke_dist=18.0,
                    )
                )
        else:
            changed = True
            while changed and len(sectors) < 12:
                changed = False
                ordered = sorted(sectors, key=lambda s: s.angle)
                for i in range(len(ordered)):
                    a1 = ordered[i].angle
                    a2 = ordered[(i + 1) % len(ordered)].angle
                    gap = (a2 - a1) % (2.0 * math.pi)
                    if gap > 1.88:  # > ~108 degrees blind spot -> insert virtual guard sector
                        mid = math.atan2(math.sin(a1 + 0.5 * gap), math.cos(a1 + 0.5 * gap))
                        sectors.append(
                            PerimeterSector(
                                sector_id=len(sectors),
                                angle=mid,
                                choke_x=hx + math.cos(mid) * 18.0,
                                choke_y=hy + math.sin(mid) * 18.0,
                                choke_dist=18.0,
                            )
                        )
                        changed = True
                        break

        # Stable deterministic ordering by angle
        sectors.sort(key=lambda s: s.angle)
        for idx, s in enumerate(sectors):
            s.sector_id = idx
            self._compute_sector_arc(s, guard_r=min(13.5, max(11.5, s.choke_dist * 0.68)))
        return sectors

    def _clamp_pt(self, x: float, y: float) -> Tuple[float, float]:
        return (
            round(float(np.clip(x, 7.0, self.n_cells - 7.0)), 1),
            round(float(np.clip(y, 7.0, self.n_cells - 7.0)), 1),
        )

    def _compute_sector_arc(self, sec: PerimeterSector, guard_r: float) -> None:
        hx, hy = self.home_xy
        ux, uy = math.cos(sec.angle), math.sin(sec.angle)
        tx, ty = -uy, ux
        sec.guard_r = float(guard_r)
        mx = hx + ux * guard_r
        my = hy + uy * guard_r
        arc_half = float(np.clip(guard_r * 0.30, 3.6, 5.5))
        sec.patrol_p1 = self._clamp_pt(mx - tx * arc_half, my - ty * arc_half)
        sec.patrol_p2 = self._clamp_pt(mx + tx * arc_half, my + ty * arc_half)

    def _collect_all_units(self, parsed: Dict[str, Any]) -> List[Dict[str, Any]]:
        u_dict = parsed["units"]
        return list(u_dict["Ranger"]) + list(u_dict["Soldier"]) + list(u_dict["Sniper"]) + list(u_dict["Heavy"])

    def _update_sector_envelopes(
        self,
        parsed: Dict[str, Any],
        enemies: List[Tuple[float, float, int, int]],
    ) -> None:
        """Dynamically updates each perimeter sector's outward building radius, wall/tower
        coverage, and nearest explored/watched enemy distance so guards ALWAYS stay in front
        of outer buildings (Sawmills, MillWoods, Tents, Teslas)!"""
        hx, hy = self.home_xy
        wedge_half = 0.68  # ~39 degrees half-angle

        for sec in self.sectors:
            sec.max_bldg_r = 7.5
            sec.nearest_enemy_r = 999.0
            sec.has_wall = False
            sec.has_tower = False
            sec.civil_bldg_cnt = 0
            sec.house_cnt = 0

        for b_name, b_list in parsed["buildings"].items():
            if b_name == "CommandCenter":
                continue
            is_def = b_name in DEFENSE_BUILDING_NAMES
            is_twr = b_name in TOWER_DEFENSE_NAMES
            is_house = b_name in ("TentHouse", "CottageHouse", "StoneHouse")
            for b in b_list:
                bx, by = float(b["x"]), float(b["y"])
                dist = math.hypot(bx - hx, by - hy)
                if dist < 2.0 or dist > 38.0:
                    continue
                ang = math.atan2(by - hy, bx - hx)
                matched_any = False
                for sec in self.sectors:
                    if abs(_angle_diff(ang, sec.angle)) <= wedge_half:
                        matched_any = True
                        if is_def:
                            if b.get("enabled", True):
                                sec.has_wall = True
                                if is_twr:
                                    sec.has_tower = True
                        else:
                            sec.civil_bldg_cnt += 1
                            if is_house:
                                sec.house_cnt += 1
                            if dist > sec.max_bldg_r:
                                sec.max_bldg_r = dist
                # Guarantee zero angular-crack blind spots: a building sitting in the seam between two
                # >78 deg sectors MUST still register on its nearest sector so guards cover it!
                if (not matched_any) and self.sectors:
                    near_sec = min(self.sectors, key=lambda s: abs(_angle_diff(ang, s.angle)))
                    if is_def:
                        if b.get("enabled", True):
                            near_sec.has_wall = True
                            if is_twr:
                                near_sec.has_tower = True
                    else:
                        near_sec.civil_bldg_cnt += 1
                        if is_house:
                            near_sec.house_cnt += 1
                        if dist > near_sec.max_bldg_r:
                            near_sec.max_bldg_r = dist

        for ex, ey, _zt, _wat in enemies:
            dist = math.hypot(ex - hx, ey - hy)
            if dist > 45.0:
                continue
            ang = math.atan2(ey - hy, ex - hx)
            for sec in self.sectors:
                if abs(_angle_diff(ang, sec.angle)) <= wedge_half:
                    if dist < sec.nearest_enemy_r:
                        sec.nearest_enemy_r = dist

        total_army = sum(len(v) for v in parsed["units"].values())
        max_guard_r = 16.5 if total_army < 10 else 26.0

        for sec in self.sectors:
            # Stand ~3.2 cells outside our outermost building in this wedge.
            # Normally cap at <= 16.5 early game so lone Day 1-8 Rangers never walk into r=25 runner packs,
            # EXCEPT when an outer building (e.g. Quarry/Sawmill at r=17..20) exists in this sector:
            # extend the cap up to `min(21.0, sec.max_bldg_r + 2.5)` so no building sits exposed in front of its guard!
            sec_max_r = max_guard_r
            if total_army < 10 and sec.max_bldg_r > 14.5:
                sec_max_r = max(max_guard_r, min(21.0, sec.max_bldg_r + 2.5))
            # Give exposed unwalled housing blocks (>= 4 houses) a genuine +3.0..+4.2 cell standoff buffer
            # so patrolling Rangers intercept Roaming Weak/Medium walkers BEFORE they reach 60-HP tents!
            is_exposed_housing = (not sec.has_wall) and sec.house_cnt >= 4
            standoff_pad = 4.2 if ((not sec.has_wall) and sec.house_cnt >= 6) else (3.8 if is_exposed_housing else 3.2)
            min_bldg_clear = 3.0 if is_exposed_housing else 1.8
            desired_r = max(11.0, sec.max_bldg_r + standoff_pad)
            safe_cap = max(min(sec_max_r, sec.max_bldg_r + min_bldg_clear), min(sec_max_r, sec.nearest_enemy_r - 3.8))
            choke_cap = max(min(sec_max_r, sec.max_bldg_r + max(2.0, min_bldg_clear)), sec.choke_dist - 1.5)
            guard_r = float(np.clip(desired_r, 11.0, min(safe_cap, choke_cap, sec_max_r)))
            self._compute_sector_arc(sec, guard_r)

    def _cluster_intruders(
        self,
        enemies: List[Tuple[float, float, int, int]],
        bldg_pts: List[Tuple[float, float]],
        damaged_bldg_pts: Optional[List[Tuple[float, float]]] = None,
        cluster_radius: float = 9.0,
    ) -> List[ThreatCluster]:
        """Clusters all genuine perimeter intruders (plus any actively damaged buildings) into
        an UNLIMITED number of distinct fronts without chasing passive frontier zombies!"""
        hx, hy = self.home_xy
        intruders: List[Tuple[float, float, int, int, float]] = []
        for ex, ey, zt, is_wat in enemies:
            min_d2 = min((ex - bx) ** 2 + (ey - by) ** 2 for bx, by in bldg_pts)
            min_d = math.sqrt(min_d2)
            # Tight non-suicidal intruder perimeter:
            # - Live bright-vision zombies within 12.0 cells of ANY player building (or 15.5 of CC)
            # - Explored gray-fog zombies within 9.5 cells of ANY player building
            # Avoids pulling patrol units 16+ cells outward into passive frontier runner packs!
            cc_d = math.hypot(ex - hx, ey - hy)
            thresh = 12.0 if is_wat else 9.5
            if min_d <= thresh or (is_wat and cc_d <= 15.5):
                intruders.append((ex, ey, zt, is_wat, min_d))

        # Damage-triggered defense reflex: any building actively losing HP injects a Priority-0 alert!
        for dbx, dby in (damaged_bldg_pts or []):
            intruders.append((dbx, dby, 2, 1, 0.0))

        if not intruders:
            return []

        # Single-linkage clustering within `cluster_radius` cells (no cap on cluster count!)
        n = len(intruders)
        visited = [False] * n
        r2 = cluster_radius * cluster_radius
        clusters: List[ThreatCluster] = []

        for i in range(n):
            if visited[i]:
                continue
            queue = [i]
            visited[i] = True
            members: List[Tuple[float, float, int, int, float]] = []
            while queue:
                cur = queue.pop()
                m = intruders[cur]
                members.append(m)
                for j in range(n):
                    if not visited[j]:
                        dx = intruders[j][0] - m[0]
                        dy = intruders[j][1] - m[1]
                        if dx * dx + dy * dy <= r2:
                            visited[j] = True
                            queue.append(j)

            # Target centroid biased slightly toward the closest-to-building zombie in the cluster
            members.sort(key=lambda t: t[4])
            cx = 0.65 * members[0][0] + 0.35 * (sum(t[0] for t in members) / len(members))
            cy = 0.65 * members[0][1] + 0.35 * (sum(t[1] for t in members) / len(members))
            wat_cnt = sum(1 for t in members if t[3] > 0)
            tw = sum(ZOMBIE_THREAT_WEIGHT.get(t[2], 1.0) for t in members)
            clusters.append(
                ThreatCluster(
                    cluster_id=len(clusters),
                    cx=round(cx, 1),
                    cy=round(cy, 1),
                    min_bldg_dist=members[0][4],
                    size=len(members),
                    watched_count=wat_cnt,
                    threat_weight=tw,
                    points=[(t[0], t[1], t[2], t[3]) for t in members],
                )
            )

        # Most urgent clusters first: closer to buildings, watched, higher threat weight
        clusters.sort(key=lambda c: (c.min_bldg_dist - (2.5 if c.watched_count > 0 else 0.0) - min(4.0, 0.35 * c.threat_weight)))
        return clusters

    def _can_issue_unit_cmd(
        self,
        uid: int,
        kind: str,
        gx: float,
        gy: float,
        now_t: float,
        cooldown_s: Optional[float] = None,
        goal_tol: float = 3.5,
    ) -> bool:
        """Windup-friendly command throttle: avoids spamming move/attack commands onto units
        whose attack animation is already in progress on the same target!"""
        cd = self.windup_cooldown_s if cooldown_s is None else cooldown_s
        last_t = self.unit_last_cmd_t.get(uid, -1e9)
        prev = self.unit_last_goal.get(uid)
        if prev is not None and prev[0] == kind:
            dist_goal = math.hypot(prev[1] - gx, prev[2] - gy)
            if dist_goal <= goal_tol and (now_t - last_t) < cd:
                return False
            # Prevent 12x-SimSpeed `atk <-> atk` pointer/reposition oscillation (`> goal_tol` apart every 0.15s)
            # from perpetually cancelling 0.20s..1.66s weapon windups before a single shot fires (`live_run91c` fix)!
            if kind == "atk" and (now_t - last_t) < min(cd, 0.55):
                return False
        elif prev is not None and prev[0] == "hold" and kind == "atk" and (now_t - last_t) < min(cd, 0.45):
            return False
        elif prev is not None and kind == "patrol" and (now_t - last_t) < 0.75:
            # Never override an active intercept/retreat immediately back to patrol;
            # conversely, escalating from patrol -> intercept/retreat executes immediately!
            return False
        return True

    def _record_unit_cmds(self, uids: List[int], kind: str, gx: float, gy: float, now_t: float) -> None:
        for uid in uids:
            self.unit_last_cmd_t[uid] = now_t
            self.unit_last_goal[uid] = (kind, gx, gy)

    def _assign_target_priorities(self, all_units: List[Dict[str, Any]]) -> None:
        """One-shot automatic target priority assignment for every newly trained unit:
        Snipers -> `SetTargetPriorityStrongest` (auto-snipes Chubbies/Venoms/Harpies/Mutants);
        Rangers/Soldiers/Heavies -> `SetTargetPriorityNearest`."""
        new_strongest: List[int] = []
        new_nearest: List[int] = []
        for u in all_units:
            uid = int(u["id"])
            if uid in self.priority_assigned_ids:
                continue
            self.priority_assigned_ids.add(uid)
            if u["type"] == "Sniper":
                new_strongest.append(uid)
            else:
                new_nearest.append(uid)

        if new_strongest:
            self.dispatch(
                "issue_command",
                {"type": 1, "commandName": "ZX.Commands.SetTargetPriorityStrongest", "ids": new_strongest},
            )
            self.stats["set_priority_strongest_units"] += len(new_strongest)
            self.stats["cmds_dispatched"] += 1

        if new_nearest:
            self.dispatch(
                "issue_command",
                {"type": 1, "commandName": "ZX.Commands.SetTargetPriorityNearest", "ids": new_nearest},
            )
            self.stats["set_priority_nearest_units"] += len(new_nearest)
            self.stats["cmds_dispatched"] += 1

    def _emergency_demolish_bitten_buildings(
        self,
        parsed: Dict[str, Any],
        enemies: List[Tuple[float, float, int, int]],
        now_t: Optional[float] = None,
    ) -> None:
        """Option A — Legal Firewall Demolish (100% vanilla-compliant with `Structure.HasNearEnemies`, radius 4):
        Never wastes rejected `Destroy` orders on buildings with zombies within <= 4 cells.
        Instead, when a building is actively bitten below its breach threshold AND has no friendly
        defender within <= 6.5 cells to rescue it, legally demolishes up to 2 adjacent civil houses
        (`2.0..7.5` cells behind the breach) that are safely `>= 5.2` cells from ALL visible zombies,
        cutting an authentic human-style firebreak to halt infection cascades."""
        self.last_demolished_pts: List[Tuple[float, float]] = []
        self.last_breached_pts: List[Tuple[float, float]] = []
        cur_t = float(now_t) if now_t is not None else (float(self._last_game_t) if self._last_game_t is not None else float(time.time()))
        if self.demolished_ids:
            alive_b_ids = {int(b["id"]) for bl in (parsed.get("buildings") or {}).values() for b in bl}
            for bid in list(self.demolished_ids):
                sent_t = self._demolish_sent_t.get(bid)
                if bid not in alive_b_ids or (sent_t is not None and (cur_t - sent_t) >= 3.0):
                    self.demolished_ids.discard(bid)
                    self._demolish_sent_t.pop(bid, None)
        if not enemies:
            return

        all_units = self._collect_all_units(parsed)
        unit_pts = [(float(u["x"]), float(u["y"])) for u in all_units]
        enemy_pts = [(float(ex), float(ey)) for ex, ey, _zt, _w in enemies]

        # 1. Detect actively bitten, unrescued buildings (zombie <= 4.5 cells, no defender <= 6.5 cells)
        doomed_breaches: List[Tuple[int, float, float]] = []
        for b_name, hp_thresh in BUILDING_DEMOLISH_HP_THRESH.items():
            for b in (parsed["buildings"].get(b_name) or []):
                bid = int(b["id"])
                if not b.get("enabled") or not (0 < int(b["hp"]) < hp_thresh):
                    continue
                bx, by = float(b["x"]), float(b["y"])
                if not any((ex - bx) ** 2 + (ey - by) ** 2 <= 20.25 for ex, ey in enemy_pts):  # <= 4.5 cells
                    continue
                self.last_breached_pts.append((bx, by))
                # If a friendly unit is already within 6.5 cells fighting/rescuing, do NOT tear down neighbor housing!
                if any((ux - bx) ** 2 + (uy - by) ** 2 <= 42.25 for ux, uy in unit_pts):
                    continue
                doomed_breaches.append((bid, bx, by))

        if not doomed_breaches:
            if self.last_breached_pts and len(self.demolish_events) < 25 and (cur_t - self._last_dem_skip_t) >= 2.0:
                self._last_dem_skip_t = cur_t
                self.demolish_events.append({
                    "day": self._cur_day,
                    "hour": self._cur_hour,
                    "game_t": round(cur_t, 2),
                    "breach_xy": [round(self.last_breached_pts[0][0], 1), round(self.last_breached_pts[0][1], 1)],
                    "cut_ids": [],
                    "cut_count": 0,
                    "skip_reason": "defender_within_6.5",
                })
            return

        # Prune expired per-breach firebreak budgets (30s game time per breach zone; max 2 houses per breach!)
        self._breach_cut_history = [row for row in self._breach_cut_history if (cur_t - row[2]) < 30.0]

        def _budget_remaining(bx_c: float, by_c: float) -> int:
            for hx_b, hy_b, _ht, used in self._breach_cut_history:
                if (hx_b - bx_c) ** 2 + (hy_b - by_c) ** 2 <= 100.0:  # <= 10.0 cells = same breach zone
                    return max(0, 2 - used)
            return 2

        eligible_breaches = [b for b in doomed_breaches if _budget_remaining(b[1], b[2]) > 0]
        if not eligible_breaches:
            if len(self.demolish_events) < 25 and (cur_t - self._last_dem_skip_t) >= 2.0:
                self._last_dem_skip_t = cur_t
                self.demolish_events.append({
                    "day": self._cur_day,
                    "hour": self._cur_hour,
                    "game_t": round(cur_t, 2),
                    "breach_xy": [round(doomed_breaches[0][1], 1), round(doomed_breaches[0][2], 1)],
                    "cut_ids": [],
                    "cut_count": 0,
                    "skip_reason": "breach_budget_exhausted_max2",
                })
            return

        # 2. Find legal firewall housing candidates adjacent to the doomed breach (`2.0..7.5` cells)
        #    that are strictly `>= 5.2` cells from EVERY visible enemy (guarantees `Structure.HasNearEnemies == false`, r=4!).
        doomed_ids = {b[0] for b in doomed_breaches}
        max_cut_now = min(2, max(_budget_remaining(b[1], b[2]) for b in eligible_breaches))
        fw_cands: List[Tuple[float, int, float, float]] = []
        for b_name in FIREWALL_DEMOLISH_NAMES:
            for b in (parsed["buildings"].get(b_name) or []):
                bid = int(b["id"])
                if bid in doomed_ids or bid in self.demolished_ids or not b.get("enabled"):
                    continue
                cx, cy = float(b["x"]), float(b["y"])
                min_b_d2 = min((cx - bx) ** 2 + (cy - by) ** 2 for _dbid, bx, by in eligible_breaches)
                if min_b_d2 < 4.0 or min_b_d2 > 56.25:  # strictly within [2.0, 7.5] cells of breach
                    continue
                min_e_d2 = min((ex - cx) ** 2 + (ey - cy) ** 2 for ex, ey in enemy_pts)
                if min_e_d2 < 27.04:  # < 5.2 cells -> vanilla HasNearEnemies (r=4 + 2x2 cell offset) would reject!
                    continue
                fw_cands.append((min_b_d2, bid, cx, cy))

        if not fw_cands:
            if len(self.demolish_events) < 25 and (cur_t - self._last_dem_skip_t) >= 2.0:
                self._last_dem_skip_t = cur_t
                self.demolish_events.append({
                    "day": self._cur_day,
                    "hour": self._cur_hour,
                    "game_t": round(cur_t, 2),
                    "breach_xy": [round(eligible_breaches[0][1], 1), round(eligible_breaches[0][2], 1)],
                    "cut_ids": [],
                    "cut_count": 0,
                    "skip_reason": "no_legal_cut_ge_5.2c",
                })
            return

        fw_cands.sort(key=lambda r: r[0])
        chosen = fw_cands[:max_cut_now]  # Surgical cut: max 2 houses TOTAL per breach zone per 30s!
        fw_ids = [bid for _d2, bid, _cx, _cy in chosen]
        for _d2, bid, cx, cy in chosen:
            self.demolished_ids.add(bid)
            self._demolish_sent_t[bid] = cur_t
            self.last_demolished_pts.append((cx, cy))

        b_ref_x, b_ref_y = eligible_breaches[0][1], eligible_breaches[0][2]
        merged_hist = False
        for idx_h, (hx_b, hy_b, _ht, used) in enumerate(self._breach_cut_history):
            if (hx_b - b_ref_x) ** 2 + (hy_b - b_ref_y) ** 2 <= 100.0:
                self._breach_cut_history[idx_h] = (hx_b, hy_b, cur_t, used + len(fw_ids))
                merged_hist = True
                break
        if not merged_hist:
            self._breach_cut_history.append((b_ref_x, b_ref_y, cur_t, len(fw_ids)))

        self.dispatch("issue_command", {"type": 1, "commandName": "ZX.Commands.Destroy", "ids": fw_ids})
        self.stats["emergency_demolishes"] += len(fw_ids)
        self.stats["cmds_dispatched"] += 1
        if len(self.demolish_events) < 25:
            self.demolish_events.append({
                "day": self._cur_day,
                "hour": self._cur_hour,
                "game_t": round(cur_t, 2),
                "breach_xy": [round(b_ref_x, 1), round(b_ref_y, 1)],
                "cut_ids": fw_ids,
                "cut_count": len(fw_ids),
                "skip_reason": "executed",
            })

    def _auto_repair_cleared_buildings(
        self,
        parsed: Dict[str, Any],
        enemies: List[Tuple[float, float, int, int]],
        now_t: Optional[float] = None,
        gold_avail: Optional[float] = None,
        stone_avail: Optional[float] = None,
    ) -> None:
        """Vanilla-compliant post-clear auto-repair (`ZX.Commands.Repair`):
        Once enemies have been cleared (`> 5.5` cells away, safely outside vanilla `HasNearEnemies`),
        repairs damaged completed buildings so surviving tents/walls/towers don't stay one bite from infection."""
        cur_t = float(now_t) if now_t is not None else (float(self._last_game_t) if self._last_game_t is not None else float(time.time()))
        enemy_pts = [(float(ex), float(ey)) for ex, ey, _zt, _w in enemies]
        repair_ids: List[int] = []

        all_b_entries: List[Tuple[str, Dict[str, Any]]] = []
        cc_ent = parsed.get("cc")
        if cc_ent is not None:
            all_b_entries.append(("CommandCenter", cc_ent))
        for b_name, b_list in (parsed.get("buildings") or {}).items():
            if b_name == "CommandCenter":
                continue
            for b in b_list:
                all_b_entries.append((b_name, b))

        alive_ids: Set[int] = set()
        for b_name, b in all_b_entries:
            bid = int(b["id"])
            alive_ids.add(bid)
            if not b.get("enabled") or bid in self.demolished_ids:
                continue
            hp = int(b.get("hp", 0))
            if hp <= 0:
                continue
            prev_pk = self.bldg_peak_hp.get(bid, 0)
            if hp > prev_pk:
                self.bldg_peak_hp[bid] = hp
                prev_pk = hp
            max_hp = max(prev_pk, VANILLA_BLDG_MAX_HP.get(b_name, 0))
            if max_hp <= 0 or hp >= max_hp:
                continue
            # Preserve scarce early Stone (< 30S, needed for 20S SoldiersCenter) instead of spending Stone to
            # top off minor CommandCenter scratches (> 85% of 5000 HP)!
            if b_name == "CommandCenter" and hp >= int(max_hp * 0.85) and (stone_avail is not None and stone_avail < 30.0):
                continue
            if gold_avail is not None and gold_avail < 10.0:
                continue
            if (cur_t - self._repair_sent_t.get(bid, -1e9)) < 6.0:
                continue
            bx, by = float(b["x"]), float(b["y"])
            if enemy_pts and any((ex - bx) ** 2 + (ey - by) ** 2 <= 30.25 for ex, ey in enemy_pts):  # <= 5.5 cells
                continue
            repair_ids.append(bid)
            self._repair_sent_t[bid] = cur_t

        if len(self.bldg_peak_hp) > len(alive_ids) + 32:
            for stale_id in list(self.bldg_peak_hp.keys()):
                if stale_id not in alive_ids:
                    self.bldg_peak_hp.pop(stale_id, None)
                    self._repair_sent_t.pop(stale_id, None)

        if repair_ids:
            self.dispatch("issue_command", {"type": 1, "commandName": "ZX.Commands.Repair", "ids": repair_ids[:8]})
            self.stats["auto_repairs"] += min(8, len(repair_ids))
            self.stats["cmds_dispatched"] += 1

    def _handle_wounded_pullbacks(
        self,
        all_units: List[Dict[str, Any]],
        enemies: List[Tuple[float, float, int, int]],
        now_t: float,
    ) -> Set[int]:
        """True TAB Shoot-and-Step Kiting:
        Detaches ONLY an injured unit (< 55% HP) whose closest zombie has closed into melee
        danger (`<= 4.5` cells for ranged, `<= 3.5` cells for Soldier). As soon as the unit
        opens `> 5.2` cells of breathing room, it IMMEDIATELY rejoins combat to fire instead
        of being locked out of shooting for 30s waiting for slow HP regen!"""
        hx, hy = self.home_xy
        alive_ids = {int(u["id"]) for u in all_units}
        self.retreating_ids.intersection_update(alive_ids)

        for u in all_units:
            uid = int(u["id"])
            hp = int(u["hp"])
            u_type = str(u["type"])
            max_hp = UNIT_MAX_HP.get(u_type, 100)
            ux, uy = float(u["x"]), float(u["y"])

            nearest_e: Optional[Tuple[float, float, float]] = None
            for ex, ey, _zt, _w in enemies:
                d2 = (ex - ux) ** 2 + (ey - uy) ** 2
                if nearest_e is None or d2 < nearest_e[0]:
                    nearest_e = (d2, ex, ey)
            e_dist = math.sqrt(nearest_e[0]) if nearest_e is not None else 999.0

            danger_r = 3.6 if u_type == "SoldierRegular" else 4.6
            safe_shoot_r = 4.8 if u_type == "SoldierRegular" else 5.6
            is_low_hp = 0 < hp < int(max_hp * max(self.retreat_hp_ratio, 0.55))

            if uid in self.retreating_ids:
                # Immediately release back to firing the moment distance > safe_shoot_r or HP healed!
                if (not is_low_hp) or e_dist >= safe_shoot_r:
                    self.retreating_ids.discard(uid)
                    continue
            else:
                if is_low_hp and e_dist <= danger_r:
                    self.retreating_ids.add(uid)
                else:
                    continue

            # Short 4.5-cell step-back: 55% directly away from closest zombie + 45% toward CC
            if nearest_e is not None:
                ax, ay = ux - nearest_e[1], uy - nearest_e[2]
                ad = max(0.5, math.hypot(ax, ay))
                ax, ay = ax / ad, ay / ad
            else:
                ax, ay = 0.0, 0.0
            cx_v, cy_v = hx - ux, hy - uy
            cd = max(0.5, math.hypot(cx_v, cy_v))
            cx_v, cy_v = cx_v / cd, cy_v / cd

            vx = 0.55 * ax + 0.45 * cx_v
            vy = 0.55 * ay + 0.45 * cy_v
            vd = max(0.5, math.hypot(vx, vy))
            # Tight 3.4-cell local step-back with 2.0s cooldown (avoids base<->perimeter Yo-Yo!)
            rx, ry = self._clamp_pt(ux + (vx / vd) * 3.4, uy + (vy / vd) * 3.4)

            if self._can_issue_unit_cmd(uid, "retreat", rx, ry, now_t, cooldown_s=2.0, goal_tol=2.2):
                self.dispatch("move_units", {"ids": [uid], "x": rx, "y": ry})
                self._record_unit_cmds([uid], "retreat", rx, ry, now_t)
                self.stats["wounded_pullbacks"] += 1
                self.stats["cmds_dispatched"] += 1

        return set(self.retreating_ids)

    def _allocate_perimeter_guards(
        self,
        all_units: List[Dict[str, Any]],
        retreating_ids: Set[int],
    ) -> Dict[int, PerimeterSector]:
        """Dynamically maps perimeter guards across ALL open sectors (unlimited sector count),
        automatically freeing guards from tower-fortified sectors and assigning extra early troops
        to the most exposed / widest sectors."""
        alive_by_id = {int(u["id"]): u for u in all_units if int(u["id"]) not in retreating_ids}

        # Prune dead/retreating units from sector map
        for uid in list(self.unit_sector_map.keys()):
            if uid not in alive_by_id:
                self.unit_sector_map.pop(uid, None)

        # Reset sector lists
        for sec in self.sectors:
            sec.assigned_unit_ids.clear()

        # Re-populate surviving assignments (drop assignment if sector is now fully walled+towered,
        # or if an early-game inner goalkeeper Soldier can be relieved by enough Rangers to cover all open sectors)
        rangers_avail_cnt = sum(1 for u in all_units if int(u["id"]) not in retreating_ids and u["type"] == "Ranger")
        open_sec_cnt = sum(1 for s in self.sectors if not (s.has_wall and s.has_tower))
        for uid, sid in list(self.unit_sector_map.items()):
            u_obj = alive_by_id.get(uid)
            relieve_early_sol = (
                u_obj is not None
                and u_obj["type"] == "SoldierRegular"
                and len(all_units) <= 10
                and rangers_avail_cnt >= open_sec_cnt
            )
            if (not relieve_early_sol) and 0 <= sid < len(self.sectors) and not (self.sectors[sid].has_wall and self.sectors[sid].has_tower):
                self.sectors[sid].assigned_unit_ids.append(uid)
            else:
                self.unit_sector_map.pop(uid, None)

        # P1 Meso-Coordination: weight sector urgency by unwalled civil/housing exposure so sparse Rangers
        # ALWAYS prioritize exposed tent blocks over bare wasteland approaches!
        def _sec_risk_margin(s: PerimeterSector) -> float:
            expo_bonus = min(14.0, s.house_cnt * 0.90 + s.civil_bldg_cnt * 0.35) if (not s.has_wall) else 0.0
            return min(s.nearest_enemy_r, 40.0) - 0.85 * s.max_bldg_r - expo_bonus

        # Determine required guards per open sector: 1 guard per open sector (or 2 if exposed housing / close enemy)
        open_sectors = [s for s in self.sectors if not (s.has_wall and s.has_tower)]
        open_sectors.sort(key=lambda s: (_sec_risk_margin(s), s.choke_dist))

        # Outer perimeter patrol MUST use silent Rangers only (noise = 1)!
        # Putting the noisy SoldierRegular (noise = 8) on an outer Day 0-5 patrol arc pulls runner packs!
        # Soldiers/Snipers/Heavies stay in the mobile reserve / rapid-intercept pool near CC.
        guard_candidates = [
            u for u in all_units
            if int(u["id"]) not in retreating_ids
            and int(u["id"]) not in self.unit_sector_map
            and u["type"] == "Ranger"
        ]

        # Pass 1: guarantee at least 1 silent Ranger on every open sector (prioritizing closest enemy / widest base footprint)
        for sec in open_sectors:
            if sec.assigned_unit_ids or not guard_candidates:
                continue
            mx = 0.5 * (sec.patrol_p1[0] + sec.patrol_p2[0])
            my = 0.5 * (sec.patrol_p1[1] + sec.patrol_p2[1])
            best_u = min(
                guard_candidates,
                key=lambda u: math.hypot(float(u["x"]) - mx, float(u["y"]) - my),
            )
            uid = int(best_u["id"])
            guard_candidates.remove(best_u)
            sec.assigned_unit_ids.append(uid)
            self.unit_sector_map[uid] = sec.sector_id

        # Pass 1b: distribute excess Rangers (up to 3/sector) AND mid/late Soldiers/Snipers/Heavies (when army > 10)
        # onto steady perimeter posts instead of leaving 20+ units idling at CC and oscillating across the base!
        extra_pool = list(guard_candidates)
        if len(all_units) > 10:
            for u in all_units:
                uid = int(u["id"])
                if uid not in retreating_ids and uid not in self.unit_sector_map and u["type"] != "Ranger":
                    extra_pool.append(u)
        cap_per_sec = max(3, int(math.ceil(len(all_units) / max(1, len(open_sectors)))))
        while extra_pool and open_sectors:
            need_s = [s for s in open_sectors if len(s.assigned_unit_ids) < cap_per_sec]
            if not need_s:
                break
            # Fill fewest-guarded high-exposure/high-risk sector first
            need_s.sort(key=lambda s: (len(s.assigned_unit_ids), _sec_risk_margin(s)))
            sec = need_s[0]
            mx = 0.5 * (sec.patrol_p1[0] + sec.patrol_p2[0])
            my = 0.5 * (sec.patrol_p1[1] + sec.patrol_p2[1])
            best_u = min(extra_pool, key=lambda u: math.hypot(float(u["x"]) - mx, float(u["y"]) - my))
            uid = int(best_u["id"])
            extra_pool.remove(best_u)
            sec.assigned_unit_ids.append(uid)
            self.unit_sector_map[uid] = sec.sector_id

        # Pass 2: if open sectors outnumber Rangers (e.g. 5 sectors, 4 starting Rangers), first station an idle
        # early-game Soldier as a conservative INNER goalkeeper on the 5th uncovered flank (never pushing out into
        # sleeper aggro range!); then re-balance spare Rangers with hysteresis if any outer sector remains blind.

        unguarded_init = [s for s in open_sectors if not s.assigned_unit_ids]
        if unguarded_init and len(all_units) <= 10:
            idle_soldiers = [
                u for u in all_units
                if int(u["id"]) not in retreating_ids
                and int(u["id"]) not in self.unit_sector_map
                and u["type"] == "SoldierRegular"
            ]
            unguarded_init.sort(key=_sec_risk_margin)
            for need_sec in unguarded_init:
                if not idle_soldiers:
                    break
                sol = idle_soldiers.pop(0)
                suid = int(sol["id"])
                need_sec.assigned_unit_ids.append(suid)
                self.unit_sector_map[suid] = need_sec.sector_id

        # P1++ Soldier-Ranger Exposed-Housing Swap (5-sector / 4R+1S maps like BR16!):
        # Never leave a growing unwalled housing block (house_cnt >= 2 or max_bldg_r > 11.0) guarded ONLY by
        # the inner-goalkeeper Soldier (who must stay <= 11c to avoid waking packs) while a silent Ranger
        # patrols an empty bare sector! Swap them so Rangers ALWAYS shield exposed tents from the front!
        if len(all_units) <= 10:
            sol_exposed_secs = [
                s for s in open_sectors
                if (not s.has_wall)
                and (s.house_cnt >= 2 or s.max_bldg_r > 11.0)
                and len(s.assigned_unit_ids) == 1
                and alive_by_id.get(s.assigned_unit_ids[0], {}).get("type") == "SoldierRegular"
            ]
            if sol_exposed_secs:
                ranger_bare_secs = [
                    s for s in open_sectors
                    if len(s.assigned_unit_ids) == 1
                    and alive_by_id.get(s.assigned_unit_ids[0], {}).get("type") == "Ranger"
                    and (s.house_cnt < 2 and s.max_bldg_r <= 11.5)
                ]
                sol_exposed_secs.sort(key=_sec_risk_margin)
                ranger_bare_secs.sort(key=lambda s: (s.house_cnt, s.civil_bldg_cnt, -_sec_risk_margin(s)))
                for exp_s, bare_s in zip(sol_exposed_secs, ranger_bare_secs):
                    sol_uid = exp_s.assigned_unit_ids[0]
                    rng_uid = bare_s.assigned_unit_ids[0]
                    exp_s.assigned_unit_ids[0] = rng_uid
                    bare_s.assigned_unit_ids[0] = sol_uid
                    self.unit_sector_map[rng_uid] = exp_s.sector_id
                    self.unit_sector_map[sol_uid] = bare_s.sector_id
                    # Clear stale patrol goals so both immediately re-station on their swapped sectors
                    self.unit_last_goal.pop(rng_uid, None)
                    self.unit_last_goal.pop(sol_uid, None)

        unguarded = [s for s in open_sectors if not s.assigned_unit_ids and (s.max_bldg_r > 10.5 or s.nearest_enemy_r < 20.0)]
        unguarded.sort(key=_sec_risk_margin)
        for need_sec in unguarded:
            donors = [
                s for s in open_sectors
                if s.assigned_unit_ids
                and (len(s.assigned_unit_ids) > 1 or (_sec_risk_margin(s) - _sec_risk_margin(need_sec) >= 4.5 and s.max_bldg_r <= 11.5))
            ]
            if not donors:
                break
            donor_sec = max(donors, key=lambda s: (len(s.assigned_unit_ids) > 1, _sec_risk_margin(s)))
            moved_uid = donor_sec.assigned_unit_ids.pop()
            need_sec.assigned_unit_ids.append(moved_uid)
            self.unit_sector_map[moved_uid] = need_sec.sector_id

        return {uid: self.sectors[sid] for uid, sid in self.unit_sector_map.items() if 0 <= sid < len(self.sectors)}

    def _dispatch_parallel_intercepts(
        self,
        clusters: List[ThreatCluster],
        all_units: List[Dict[str, Any]],
        retreating_ids: Set[int],
        now_t: float,
    ) -> Set[int]:
        """Dispatches an UNLIMITED number of simultaneous intruder intercept squads in parallel,
        batching each cluster's responders into 1 `Attack` command and respecting unit windups."""
        if not clusters:
            return set()

        avail = [u for u in all_units if int(u["id"]) not in retreating_ids]
        if not avail:
            return set()

        engaged_ids: Set[int] = set()
        remaining = list(avail)

        for cl in clusters:
            if not remaining:
                break
            # How many units to commit to this cluster?
            if cl.size >= 6 or cl.threat_weight >= 10.0:
                want = min(len(remaining), max(4, int(math.ceil(cl.threat_weight * 0.8))))
            elif cl.size >= 3 or cl.threat_weight >= 4.5:
                want = min(len(remaining), max(3, cl.size + 1))
            else:
                want = min(len(remaining), max(2, cl.size + 1))

            # If multiple clusters exist simultaneously, avoid starving remaining clusters of at least 1 unit!
            clusters_left = len(clusters) - clusters.index(cl) - 1
            if clusters_left > 0 and len(remaining) > clusters_left:
                want = min(want, max(1, len(remaining) - clusters_left))

            # Local-first dispatch: for small/medium stray intrusions (not an emergency breach/wave),
            # ONLY pull nearby responders within 18 cells instead of yanking guards across the whole colony!
            is_emergency = (cl.size >= 6) or (cl.threat_weight >= 10.0) or (cl.min_bldg_dist <= 1.5)
            max_pull_d2 = 1e9 if is_emergency else (18.0 * 18.0)
            local_cands = [u for u in remaining if (float(u["x"]) - cl.cx) ** 2 + (float(u["y"]) - cl.cy) ** 2 <= max_pull_d2]
            pool_cands = local_cands if local_cands else (remaining if is_emergency else [])
            if not pool_cands:
                continue
            pool_cands.sort(key=lambda u: (float(u["x"]) - cl.cx) ** 2 + (float(u["y"]) - cl.cy) ** 2)
            chosen = pool_cands[:want]
            chosen_ids_set = {int(u["id"]) for u in chosen}
            remaining = [u for u in remaining if int(u["id"]) not in chosen_ids_set]

            cmd_ids: List[int] = []
            for u in chosen:
                uid = int(u["id"])
                engaged_ids.add(uid)
                # Windup protection: if unit is already within firing range of this cluster
                # and already tasked to this cluster recently, do NOT re-command!
                u_dist = math.hypot(float(u["x"]) - cl.cx, float(u["y"]) - cl.cy)
                cd_s = 2.4 if u_dist <= 7.5 else self.windup_cooldown_s
                if self._can_issue_unit_cmd(uid, "intercept", cl.cx, cl.cy, now_t, cooldown_s=cd_s, goal_tol=3.8):
                    cmd_ids.append(uid)

            if cmd_ids:
                self.dispatch(
                    "issue_command",
                    {"type": 2, "commandName": "ZX.Commands.Attack", "ids": cmd_ids, "x": cl.cx, "y": cl.cy},
                )
                self._record_unit_cmds(cmd_ids, "intercept", cl.cx, cl.cy, now_t)
                self.stats["parallel_intercept_cmds"] += 1
                self.stats["cmds_dispatched"] += 1

        if len(clusters) >= 2:
            self.stats["multi_front_simultaneous_ticks"] += 1
        return engaged_ids

    def _maintain_perimeter_patrols(
        self,
        all_units: List[Dict[str, Any]],
        guard_map: Dict[int, PerimeterSector],
        busy_ids: Set[int],
        enemies: List[Tuple[float, float, int, int]],
        now_t: float,
    ) -> None:
        """Initializes patrols, dynamically pushes patrol arcs outward whenever outer buildings
        expand, and smoothly re-homes guards once local fighting ends (never interrupting active shots!)."""
        for u in all_units:
            uid = int(u["id"])
            sec = guard_map.get(uid)
            if sec is None or uid in busy_ids:
                continue
            if now_t < self.macro_busy_until.get(uid, 0.0):
                continue

            ux, uy = float(u["x"]), float(u["y"])
            # Never interrupt a guard currently fighting a nearby zombie!
            if any((ex - ux) ** 2 + (ey - uy) ** 2 <= 90.25 for ex, ey, _zt, _w in enemies):  # <= 9.5 cells
                continue

            p1x, p1y = sec.patrol_p1
            p2x, p2y = sec.patrol_p2
            mx, my = 0.5 * (p1x + p2x), 0.5 * (p1y + p2y)
            # Early-game loud Soldier covering a 5th open sector acts as a conservative INNER goalkeeper
            # (`<= 11.0` cells from CC and `>= 7.5` cells clear of any known sleeper) so it never wakes packs!
            is_early_inner_sol = (u["type"] == "SoldierRegular") and (len(all_units) <= 10)
            if is_early_inner_sol:
                hx, hy = self.home_xy
                inner_r = min(11.0, max(6.5, sec.max_bldg_r + 1.0))
                if sec.nearest_enemy_r < 900.0:
                    inner_r = min(inner_r, max(4.5, sec.nearest_enemy_r - 7.5))
                mx, my = self._clamp_pt(hx + math.cos(sec.angle) * inner_r, hy + math.sin(sec.angle) * inner_r)

            prev = self.unit_last_goal.get(uid)
            prev_r = self.sector_last_guard_r.get(sec.sector_id, -999.0)
            radius_pushed = (not is_early_inner_sol) and abs(sec.guard_r - prev_r) >= 3.5
            drifted_away = math.hypot(ux - mx, uy - my) > (5.0 if is_early_inner_sol else 12.5)
            needs_init = prev is None or prev[0] != "patrol"

            if needs_init or radius_pushed or drifted_away:
                cd_s = 1.5 if needs_init else (4.0 if radius_pushed else 8.0)
                if self._can_issue_unit_cmd(uid, "patrol", mx, my, now_t, cooldown_s=cd_s, goal_tol=3.0):
                    # Use Patrol (which auto-engages enemies along the path — never passive move_units!)
                    # for Rangers; early inner goalkeeper Soldier walks silently (`move_units`) to inner post;
                    # mid/late Soldiers/Snipers/Heavies hold steady Attack-Move perimeter posts.
                    if u["type"] == "Ranger":
                        d1 = (ux - p1x) ** 2 + (uy - p1y) ** 2
                        d2 = (ux - p2x) ** 2 + (uy - p2y) ** 2
                        a_pt, b_pt = (sec.patrol_p1, sec.patrol_p2) if d1 <= d2 else (sec.patrol_p2, sec.patrol_p1)
                        self.dispatch(
                            "issue_command",
                            {"type": 2, "commandName": "ZX.Commands.Patrol", "ids": [uid], "x": a_pt[0], "y": a_pt[1]},
                        )
                        self.dispatch(
                            "issue_command",
                            {"type": 2, "commandName": "ZX.Commands.Patrol", "ids": [uid], "x": b_pt[0], "y": b_pt[1], "shift": True},
                        )
                        self.stats["cmds_dispatched"] += 2
                    elif is_early_inner_sol:
                        self.dispatch(
                            "move_units",
                            {"ids": [uid], "x": round(mx, 1), "y": round(my, 1)},
                        )
                        self.stats["cmds_dispatched"] += 1
                    else:
                        self.dispatch(
                            "issue_command",
                            {"type": 2, "commandName": "ZX.Commands.Attack", "ids": [uid], "x": round(mx, 1), "y": round(my, 1)},
                        )
                        self.stats["cmds_dispatched"] += 1
                    self._record_unit_cmds([uid], "patrol", mx, my, now_t)
                    self.sector_last_guard_r[sec.sector_id] = sec.guard_r
                    if radius_pushed and not needs_init:
                        self.stats["dynamic_patrol_pushes"] += 1
                    else:
                        self.stats["patrol_assignments"] += 1

    def step(self, obs: Dict[str, Any], parsed: Dict[str, Any], now_t: Optional[float] = None) -> Dict[str, int]:
        """Runs one fast reactive micro tick (~0.25s cadence). Returns active dynamic group counts."""
        if now_t is not None:
            t = float(now_t)
        elif obs.get("gameTimeMs") is not None:
            t = float(obs["gameTimeMs"]) / 1000.0
        else:
            t = float(time.time())
        if self._last_game_t is not None and t < self._last_game_t:
            self._reset_clock_state()
        if obs.get("paused"):
            return {"groups": 0, "clusters": 0, "retreating": len(self.retreating_ids), "guards": 0}
        self._last_game_t = t
        all_units = self._collect_all_units(parsed)
        if not all_units:
            return {"groups": 0, "clusters": 0, "retreating": 0, "guards": 0}

        # Normalize enemy rows to 4-tuples `(x, y, zt, is_watched)` (backward-compatible with 3-element rows!)
        enemies: List[Tuple[float, float, int, int]] = []
        for erow in (obs.get("visibleEnemies") or []):
            zt = int(erow[0])
            if zt == 8:  # skip Doom Village building entries for unit combat clustering
                continue
            ex, ey = float(erow[1]), float(erow[2])
            is_wat = int(erow[3]) if len(erow) >= 4 else 1
            enemies.append((ex, ey, zt, is_wat))

        # 0. One-shot target priority assignment (Snipers -> Strongest, others -> Nearest)
        self._assign_target_priorities(all_units)

        # 1. Emergency bitten-building firewall demolish + post-clear auto-repair
        self._emergency_demolish_bitten_buildings(parsed, enemies, now_t=t)
        eco_r = obs.get("economy") or {}
        self._auto_repair_cleared_buildings(
            parsed,
            enemies,
            now_t=t,
            gold_avail=(float(eco_r["gold"]) if "gold" in eco_r else None),
        )

        # 2. Update live outward building envelope & wall/tower status per open sector
        self._update_sector_envelopes(parsed, enemies)

        # 3. Surgical single-unit wounded pullback
        retreating_ids = self._handle_wounded_pullbacks(all_units, enemies, t)

        # 4. Allocate dynamic perimeter guards across all open sectors
        guard_map = self._allocate_perimeter_guards(all_units, retreating_ids)

        # 5. Collect building points, detect freshly damaged buildings, & cluster ALL perimeter intruders
        bldg_pts: List[Tuple[float, float]] = [self.home_xy]
        damaged_bldg_pts: List[Tuple[float, float]] = []
        cur_bldg_hp: Dict[int, int] = {}
        cc_ent = parsed.get("cc")
        if cc_ent is not None:
            cid = int(cc_ent["id"])
            chp = int(cc_ent["hp"])
            cur_bldg_hp[cid] = chp
            if cid in self.prev_bldg_hp and chp < self.prev_bldg_hp[cid]:
                damaged_bldg_pts.append((float(cc_ent["x"]), float(cc_ent["y"])))
                self.stats["damage_reflex_alerts"] += 1
        for b_name, b_list in parsed["buildings"].items():
            if b_name == "CommandCenter":
                continue
            for b in b_list:
                bid = int(b["id"])
                bhp = int(b["hp"])
                bx, by = float(b["x"]), float(b["y"])
                bldg_pts.append((bx, by))
                cur_bldg_hp[bid] = bhp
                if bid in self.prev_bldg_hp and bhp < self.prev_bldg_hp[bid]:
                    damaged_bldg_pts.append((bx, by))
                    self.stats["damage_reflex_alerts"] += 1
        self.prev_bldg_hp = cur_bldg_hp

        clusters = self._cluster_intruders(enemies, bldg_pts, damaged_bldg_pts=damaged_bldg_pts)
        self.last_cluster_count = len(clusters)

        # 6. Parallel multi-front intruder interception (windup-safe!)
        engaged_ids = self._dispatch_parallel_intercepts(clusters, all_units, retreating_ids, t)

        # 7. Maintain & dynamically push outward perimeter patrol arcs for non-busy guards
        busy_ids = retreating_ids | engaged_ids
        self._maintain_perimeter_patrols(all_units, guard_map, busy_ids, enemies, t)

        active_groups = len(clusters) + len(retreating_ids) + len({s.sector_id for s in guard_map.values()})
        if active_groups > self.peak_active_groups:
            self.peak_active_groups = active_groups
        return {
            "groups": active_groups,
            "clusters": len(clusters),
            "retreating": len(retreating_ids),
            "guards": len(guard_map),
        }

    # ------------------------------------------------------------------
    # Coordination API for Macro Controller (`LiveOnnxAiController`)
    # ------------------------------------------------------------------
    def get_guard_unit_ids(self) -> Set[int]:
        return set(self.unit_sector_map.keys())

    def get_essential_guard_ids(self) -> Set[int]:
        """Returns ONLY the primary skeleton Ranger guard (1 per open sector) so excess perimeter-stationed
        troops remain available for macro scout/garrison/clear orders instead of getting locked out."""
        essential: Set[int] = set()
        for sec in self.sectors:
            if sec.assigned_unit_ids:
                essential.add(int(sec.assigned_unit_ids[0]))
        return essential

    def get_macro_squad(
        self,
        parsed: Dict[str, Any],
        role: str,
        wave_imminent: bool = False,
        derule_macro: bool = False,
    ) -> List[Dict[str, Any]]:
        """Selects units for macro-level orders (`scout`, `clear`, `garrison`, `retreat`)
        while protecting actively wounded units and essential 1-per-sector perimeter guards."""
        u_dict = parsed["units"]
        non_ret_all = [u for u in self._collect_all_units(parsed) if int(u["id"]) not in self.retreating_ids]
        if derule_macro:
            if role == "scout":
                rangers = [u for u in u_dict["Ranger"] if int(u["id"]) not in self.retreating_ids]
                if rangers:
                    self.scout_unit_id = int(rangers[0]["id"])
                    return [rangers[0]]
                return []
            return non_ret_all
        essential_ids = self.get_essential_guard_ids()

        if role == "scout":
            rangers = [u for u in u_dict["Ranger"] if int(u["id"]) not in self.retreating_ids]
            if not rangers:
                return []
            # Strictly use a non-essential Ranger so we NEVER strip the lone perimeter guard of a sector!
            reserves = [u for u in rangers if int(u["id"]) not in essential_ids]
            if reserves:
                self.scout_unit_id = int(reserves[0]["id"])
                return [reserves[0]]
            return []

        # Mobile strike / garrison / retreat force:
        # All Snipers + Heavies + Soldiers + excess Rangers (or ALL healthy units if wave is imminent!)
        if wave_imminent and role == "garrison":
            return non_ret_all

        squad = (
            [u for u in u_dict["Soldier"] if int(u["id"]) not in self.retreating_ids]
            + [u for u in u_dict["Sniper"] if int(u["id"]) not in self.retreating_ids]
            + [u for u in u_dict["Heavy"] if int(u["id"]) not in self.retreating_ids]
            + [u for u in u_dict["Ranger"] if int(u["id"]) not in essential_ids and int(u["id"]) not in self.retreating_ids]
        )
        return squad

    def notify_macro_order(self, unit_ids: List[int], duration_s: float = 6.0, now_t: Optional[float] = None) -> None:
        if now_t is not None:
            t = float(now_t)
        elif self._last_game_t is not None:
            t = float(self._last_game_t)
        else:
            return  # Avoid poisoning game-time `macro_busy_until` with wall-clock `time.time()` before first step!
        focus_map = getattr(self, "_unit_focus_tgt", None)
        for uid in unit_ids:
            u_i = int(uid)
            self.macro_busy_until[u_i] = max(self.macro_busy_until.get(u_i, 0.0), t + duration_s)
            self.unit_last_goal.pop(u_i, None)
            if focus_map is not None:
                focus_map.pop(u_i, None)

    def get_placement_safety_args(
        self,
        building_type: str,
        parsed: Dict[str, Any],
        default_max_r: int,
    ) -> Tuple[Dict[str, Any], Optional[Dict[str, Any]]]:
        """Returns `(primary_extra_args, fallback_extra_args)` for `find_build_spot`.
        Pure geometric placement safety — ZERO macro decision override!"""
        total_army = sum(len(v) for v in parsed["units"].values())
        walled_sectors = sum(1 for s in self.sectors if s.has_wall)

        if building_type in HOUSING_BUILDING_TYPES:
            # Fragile 60-HP Tents/Cottages: keep strictly tucked inside the guarded inner perimeter
            # (`r <= 17`, `>= 13.5` primary / `>= 11.5` fallback from explored zombies) to prevent chain infection!
            tight_r = min(default_max_r, 17) if (total_army <= 10 and walled_sectors < 2) else default_max_r
            primary = {
                "maxRadius": tight_r,
                "minEnemyClearance": 13.5,
                "preferSafeInner": True,
            }
            fallback = {
                "maxRadius": default_max_r,
                "minEnemyClearance": 11.5,
                "preferSafeInner": True,
            }
            return primary, fallback

        if building_type in CORE_INFRA_BUILDING_TYPES:
            # Sturdy 2x2/3x3 core buildings (WoodWorkshop, SoldiersCenter, MillWood, Foundry, Market, Bank):
            # keep >= 8.0 cells clear of visible zombies (strictly outside vanilla Runner WatchRange = 6.0 + footprint!).
            tight_r = min(default_max_r, 17) if (total_army <= 10 and walled_sectors < 2) else default_max_r
            primary = {
                "maxRadius": tight_r,
                "minEnemyClearance": 11.0,
                "preferSafeInner": True,
            }
            fallback = {
                "maxRadius": default_max_r,
                "minEnemyClearance": 8.0,
                "preferSafeInner": True,
            }
            return primary, fallback

        if building_type in TURRET_BUILDING_TYPES:
            # Defensive turrets (Ballista/ShockingTower/Executor) belong on active perimeters (`7.5` -> `4.5` fallback)!
            return (
                {"maxRadius": default_max_r, "minEnemyClearance": 7.5},
                {"maxRadius": default_max_r, "minEnemyClearance": 4.5},
            )

        if building_type in RESOURCE_BUILDING_TYPES:
            # Vanilla Runners (`ZombieMedium/Worker/Dressed`) have `WatchRange = 6.0`!
            # While army < 10, keep fallback clearance strictly >= 7.2 cells so brand-new 20-HP Sawmills /
            # HunterCottages / Quarries NEVER drop inside a visible Runner's aggro radius and trigger D1-6 breaches.
            tight_r = min(default_max_r, 17) if total_army < 8 else default_max_r
            if total_army < 10:
                fb_clear = 9.0 if building_type == "ZX.Entities.OilPlatform" else 7.2
            else:
                fb_clear = 5.5
            primary = {
                "maxRadius": tight_r,
                "minEnemyClearance": 10.0,
            }
            fallback = {
                "maxRadius": default_max_r,
                "minEnemyClearance": fb_clear,
            }
            return primary, fallback

        if building_type == "ZX.Entities.EnergyWoodTower":
            # Early Tesla Towers must also stay outside Runner `WatchRange = 6.0` (`>= 7.5` fallback while army < 10)!
            fb_tes = 7.5 if total_army < 10 else 6.0
            return {"maxRadius": default_max_r, "minEnemyClearance": 10.0}, {"maxRadius": default_max_r, "minEnemyClearance": fb_tes}

        return {"maxRadius": default_max_r, "minEnemyClearance": 9.0}, None

    def get_summary(self) -> Dict[str, Any]:
        return {
            "sectors_discovered": len(self.sectors),
            "sector_guard_radii": [round(s.guard_r, 1) for s in self.sectors],
            "sector_walled": [bool(s.has_wall) for s in self.sectors],
            "peak_active_groups": self.peak_active_groups,
            "stats": dict(self.stats),
            "first_breach": self.breach_events[0] if self.breach_events else None,
            "breach_events": list(self.breach_events),
            "first_unit_death": self.unit_deaths[0] if self.unit_deaths else None,
            "unit_deaths": list(self.unit_deaths),
            "demolish_events": list(self.demolish_events),
            "pickup_events": list(self.pickup_events),
        }

