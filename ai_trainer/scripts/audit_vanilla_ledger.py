"""Vanilla They Are Billions (v1.0.14.29) Ledger Audit & Golden-Trace Differential Test.

Compares live `ai_dump_rules` output (`vanilla_zxrules_full.json` or partial
`vanilla_zxrules_exact.json`) and real live Run 18 Day 0-3 golden-trace ticks
against `tab_ai_prep/vanilla_zxrules.py` and `tab_ai_prep/surrogate_env.py`.
CPU-only (zero GPU / zero game launch).
"""

from __future__ import annotations

import argparse
from collections import defaultdict
import json
from pathlib import Path
import sys
from typing import Any, Dict, List, Optional, Tuple

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from tab_ai_prep import map_schema as ms
from tab_ai_prep import micro_sandbox as micro_sb
from tab_ai_prep import placement_sandbox as place_sb
from tab_ai_prep import vanilla_zxrules as vz

def _spec_cost(spec: Tuple[float, ...]) -> Tuple[int, int, int, int, int, int, int, int]:
    return (int(spec[0]), int(spec[1]), int(spec[2]), int(spec[3]), int(spec[4]), 0, int(spec[5]), int(spec[6]))


# Live view of constants imported from `tab_ai_prep/vanilla_zxrules.py` and consumed by `surrogate_env.py`.
SURROGATE_ENTITY_TABLE: Dict[str, Dict[str, Any]] = {
    "CommandCenter": {"gold_gen": vz.CC_GOLD_INCOME_8H, "storage": vz.CC_BASE_STORAGE, "colonists": vz.CC_INIT_COLONISTS, "energy_sup": vz.CC_INIT_ENERGY},
    "TentHouse": {"cost": (int(vz.TENT_GOLD_COST), int(vz.TENT_WOOD_COST), 0, 0, 0, int(vz.TENT_FOOD_NEED), 0, int(vz.TENT_ENERGY_NEED)), "gold_gen": vz.TENT_GOLD_8H, "colonists": vz.TENT_COLONISTS, "workers_sup": vz.TENT_WORKERS, "build_h": vz.TENT_BUILD_HOURS},
    "CottageHouse": {"cost": (int(vz.COTTAGE_GOLD_COST), int(vz.COTTAGE_WOOD_COST), 0, 0, 0, int(vz.COTTAGE_FOOD_NEED), 0, int(vz.COTTAGE_ENERGY_NEED)), "gold_gen": vz.COTTAGE_GOLD_8H, "colonists": vz.COTTAGE_COLONISTS, "workers_sup": vz.COTTAGE_WORKERS, "build_h": vz.COTTAGE_BUILD_HOURS},
    "StoneHouse": {"cost": (int(vz.STONEHOUSE_GOLD_COST), int(vz.STONEHOUSE_WOOD_COST), int(vz.STONEHOUSE_STONE_COST), 0, 0, int(vz.STONEHOUSE_FOOD_NEED), 0, int(vz.STONEHOUSE_ENERGY_NEED)), "gold_gen": vz.STONEHOUSE_GOLD_8H, "colonists": vz.STONEHOUSE_COLONISTS, "workers_sup": vz.STONEHOUSE_WORKERS, "build_h": vz.STONEHOUSE_BUILD_HOURS},
    "EnergyWoodTower": {"cost": (int(vz.TESLA_TOWER_COST[0]), int(vz.TESLA_TOWER_COST[1]), 0, 0, 0, 0, 1, 0), "gold_gen": -vz.TESLA_GOLD_UPKEEP, "build_h": vz.TESLA_BUILD_HOURS},
    "HunterCottage": {"cost": (int(vz.HUNTER_COST[0]), int(vz.HUNTER_COST[1]), 0, 0, 0, 0, 0, 1), "colonists": vz.HUNTER_COLONISTS, "gold_gen": -vz.HUNTER_GOLD_UPKEEP, "build_h": vz.HUNTER_BUILD_HOURS},
    "FishermanCottage": {"cost": (int(vz.HUNTER_COST[0]), int(vz.HUNTER_COST[1]), 0, 0, 0, 0, 0, 1), "colonists": vz.HUNTER_COLONISTS, "gold_gen": -vz.HUNTER_GOLD_UPKEEP, "build_h": vz.HUNTER_BUILD_HOURS},
    "Farm": {"cost": (int(vz.FARM_COST[0]), int(vz.FARM_COST[1]), 0, 0, 0, 0, 0, 4), "colonists": vz.FARM_COLONISTS, "gold_gen": -vz.FARM_GOLD_UPKEEP, "build_h": vz.FARM_BUILD_HOURS},
    "Sawmill": {"cost": (int(vz.SAWMILL_COST[0]), int(vz.SAWMILL_COST[1]), 0, 0, 0, 0, 4, 4), "gold_gen": -vz.SAWMILL_GOLD_UPKEEP, "build_h": vz.SAWMILL_BUILD_HOURS},
    "Quarry": {"cost": (int(vz.QUARRY_STONE_COST[0]), int(vz.QUARRY_STONE_COST[1]), 0, 0, 0, 0, 4, 4), "gold_gen": -vz.QUARRY_GOLD_UPKEEP, "build_h": vz.QUARRY_BUILD_HOURS},
    "OilPlatform": {"cost": (int(vz.OIL_PLATFORM_COST[0]), 0, int(vz.OIL_PLATFORM_COST[1]), int(vz.OIL_PLATFORM_COST[2]), 0, 0, 10, 30), "gold_gen": -vz.OIL_PLATFORM_GOLD_UPKEEP, "build_h": vz.OIL_PLATFORM_BUILD_HOURS},
    "MillWood": {"cost": (int(vz.MILL_COST[0]), int(vz.MILL_COST[1]), 0, 0, 0, 0, 4, 0), "gold_gen": -vz.MILL_GOLD_UPKEEP, "energy_sup": 30, "build_h": vz.MILL_BUILD_HOURS},
    "PowerPlant": {"cost": (int(vz.POWERPLANT_COST[0]), int(vz.POWERPLANT_COST[1]), int(vz.POWERPLANT_COST[2]), 0, 0, 0, 8, 0), "gold_gen": -vz.POWERPLANT_GOLD_UPKEEP, "wood_gen": -vz.POWERPLANT_WOOD_UPKEEP, "stone_gen": 0, "energy_sup": 160, "build_h": vz.POWERPLANT_BUILD_HOURS},
    "WoodWorkshop": {"cost": _spec_cost(vz.WOOD_WORKSHOP_SPEC), "gold_gen": -vz.WOOD_WORKSHOP_SPEC[7], "build_h": vz.WOOD_WORKSHOP_SPEC[8]},
    "StoneWorkshop": {"cost": _spec_cost(vz.STONE_WORKSHOP_SPEC), "gold_gen": -vz.STONE_WORKSHOP_SPEC[7], "build_h": vz.STONE_WORKSHOP_SPEC[8]},
    "WareHouse": {"cost": _spec_cost(vz.WAREHOUSE_SPEC), "gold_gen": -vz.WAREHOUSE_SPEC[7], "storage": vz.WAREHOUSE_STORAGE_ADD, "build_h": vz.WAREHOUSE_SPEC[8]},
    "Foundry": {"cost": _spec_cost(vz.FOUNDRY_SPEC), "gold_gen": -vz.FOUNDRY_SPEC[7], "build_h": vz.FOUNDRY_SPEC[8]},
    "Market": {"cost": _spec_cost(vz.MARKET_SPEC), "gold_gen": -vz.MARKET_SPEC[7], "build_h": vz.MARKET_SPEC[8]},
    "Bank": {"cost": _spec_cost(vz.BANK_SPEC), "gold_gen": -vz.BANK_SPEC[7], "build_h": vz.BANK_SPEC[8]},
    "SoldiersCenter": {"cost": _spec_cost(vz.BARRACKS_SPEC), "gold_gen": -vz.BARRACKS_SPEC[7], "build_h": vz.BARRACKS_SPEC[8]},
    "AdvancedUnitCenter": {"cost": _spec_cost(vz.ENG_CENTER_SPEC), "gold_gen": -vz.ENG_CENTER_SPEC[7], "build_h": vz.ENG_CENTER_SPEC[8]},
    "LookoutTower": {"cost": _spec_cost(vz.LOOKOUT_SPEC), "gold_gen": -vz.LOOKOUT_SPEC[7], "build_h": vz.LOOKOUT_SPEC[8]},
    "Ballista": {"cost": _spec_cost(vz.BALLISTA_SPEC), "gold_gen": -vz.BALLISTA_SPEC[7], "build_h": vz.BALLISTA_SPEC[8]},
    "ShockingTower": {"cost": _spec_cost(vz.SHOCK_SPEC), "gold_gen": -vz.SHOCK_SPEC[7], "build_h": vz.SHOCK_SPEC[8]},
    "Executor": {"cost": _spec_cost(vz.EXECUTOR_SPEC), "gold_gen": -vz.EXECUTOR_SPEC[7], "build_h": vz.EXECUTOR_SPEC[8]},
    "Ranger": {"cost": (120, 2, 0, 0, 0, 0, 1, 0), "gold_gen": -1, "build_h": vz.UNIT_RANGER_TRAIN_H, "speed": 4.0, "vdf": vz.UNIT_VENOM_DMG_FACTOR[0], "eff_hp": vz.UNIT_EFF_HP[0]},
    "SoldierRegular": {"cost": (240, 0, 0, 2, 0, 1, 1, 0), "gold_gen": -3, "build_h": vz.UNIT_SOLDIER_TRAIN_H, "speed": 2.4, "vdf": vz.UNIT_VENOM_DMG_FACTOR[1], "eff_hp": vz.UNIT_EFF_HP[1]},
    "Sniper": {"cost": (300, 2, 0, 2, 0, 1, 1, 0), "gold_gen": -5, "build_h": vz.UNIT_SNIPER_TRAIN_H, "speed": 1.8, "vdf": vz.UNIT_VENOM_DMG_FACTOR[2], "eff_hp": vz.UNIT_EFF_HP[2]},
    "Thanatos": {"cost": (600, 0, 0, 10, 20, 2, 1, 0), "gold_gen": -16, "oil_gen": -vz.UNIT_THANATOS_OIL_UPKEEP, "build_h": vz.UNIT_HEAVY_TRAIN_H, "speed": 1.8, "vdf": vz.UNIT_VENOM_DMG_FACTOR[3], "eff_hp": vz.UNIT_EFF_HP[3]},
    "Titan": {"cost": (2000, 0, 0, 40, 40, 2, 1, 0), "speed": 3.0},
    "WallWood": {"cost": (int(vz.WALL_WOOD_TILE_COST[0]), int(vz.WALL_WOOD_TILE_COST[1]), 0, 0, 0, 0, 0, 0), "life": vz.WALL_WOOD_HP, "armor": vz.WALL_ARMOR},
    "WallStone": {"cost": (int(vz.WALL_STONE_TILE_COST[0]), 0, int(vz.WALL_STONE_TILE_COST[1]), 0, 0, 0, 0, 0), "life": vz.WALL_STONE_HP, "armor": vz.WALL_ARMOR},
    "GateWood": {"cost": (int(vz.GATE_WOOD_COST[0]), int(vz.GATE_WOOD_COST[1]), 0, 0, 0, 0, 0, 0), "life": vz.GATE_WOOD_HP, "armor": vz.WALL_ARMOR, "build_h": vz.WALL_WOOD_BUILD_HOURS},
    "GateStone": {"cost": (int(vz.GATE_STONE_COST[0]), int(vz.GATE_STONE_COST[1]), int(vz.GATE_STONE_COST[2]), 0, 0, 0, 0, 0), "life": vz.GATE_STONE_HP, "armor": vz.WALL_ARMOR},
    "ZombieWeakA": {"speed": vz.ENEMY_SPEED_WALKER},
    "ZombieWeakB": {"speed": vz.ENEMY_SPEED_WALKER},
    "ZombieWeakC": {"speed": vz.ENEMY_SPEED_WALKER},
    "ZombieWorkerA": {"speed": vz.ENEMY_SPEED_RUNNER},
    "ZombieWorkerB": {"speed": vz.ENEMY_SPEED_RUNNER},
    "ZombieMediumA": {"speed": vz.ENEMY_SPEED_RUNNER},
    "ZombieMediumB": {"speed": vz.ENEMY_SPEED_RUNNER},
    "ZombieDressedA": {"speed": vz.ENEMY_SPEED_RUNNER},
    "ZombieStrongA": {"speed": vz.ENEMY_SPEED_CHUBBY},
    "ZombieVenom": {"speed": vz.ENEMY_SPEED_VENOM},
    "ZombieHarpy": {"speed": vz.ENEMY_SPEED_HARPY},
    "ZombieGiant": {"speed": vz.ENEMY_SPEED_GIANT},
    "ZombieMutant": {"speed": vz.ENEMY_SPEED_MUTANT},
}

SURROGATE_TECH_COSTS: Dict[str, float] = {
    "TechLookoutTower": vz.TECH_LOOKOUT_TOWER_GOLD,
    "TechMarket": vz.TECH_MARKET_GOLD,
    "TechWareHouse": vz.TECH_WAREHOUSE_GOLD,
    "TechStoneWorkshop": vz.TECH_STONE_WORKSHOP_GOLD,
    "TechBank": vz.TECH_BANK_GOLD,
    "TechFoundry": vz.TECH_FOUNDRY_GOLD,
    "TechOilPlatform": vz.TECH_OIL_PLATFORM_GOLD,
    "TechFarms": vz.ECON_TECH_COSTS[0],
    "TechWoodHouse": vz.ECON_TECH_COSTS[1],
    "TechPowerPlant": vz.ECON_TECH_COSTS[2],
    "TechStoneHouse": vz.ECON_TECH_COSTS[3],
    "TechBallista": vz.DEF_TECH_COSTS[0],
    "TechStoneWall": vz.DEF_TECH_COSTS[1],
    "TechShockingTower": vz.DEF_TECH_COSTS[2],
    "TechExecutor": vz.DEF_TECH_COSTS[3],
    "TechSniper": vz.UNIT_TECH_COSTS[0],
    "TechAdvancedUnitCenter": vz.UNIT_TECH_COSTS[1],
    "TechThanatos": vz.UNIT_TECH_COSTS[2],
}

COST_KEYS = ("gold", "wood", "stone", "iron", "oil", "food", "workers", "energy")

SURROGATE_UPGRADES: Dict[str, Tuple[int, int, int, int, int, int, int, int]] = {
    "TentHouse_to_CottageHouse": (int(vz.UPG_TENT_TO_COTTAGE_GOLD), int(vz.UPG_TENT_TO_COTTAGE_WOOD), 0, 0, 0, 4, 0, 2),
    "CottageHouse_to_StoneHouse": (int(vz.UPG_COTTAGE_TO_STONE_GOLD), int(vz.UPG_COTTAGE_TO_STONE_WOOD), int(vz.UPG_COTTAGE_TO_STONE_STONE), 0, 0, 8, 0, 7),
}

THEME_CODE_TO_ID = {"BR": 1, "TM": 2, "AL": 3, "DS": 4, "FA": 5, "VO": 6}


# --- Run 18 Exact Live Golden Trace (Seed 20261216, BR, D00H00..D03H15 raw pre-1.4x timestamps) ---
# Source: `ai_trainer/runs/live_match_v9_fused/live_match_report.json` L109-L128.
# NOTE: Run 18 was logged on 2026-12-16 BEFORE `ControlServer.cs` applied `ZXLevelState`'s exact
# 1.4x clock divisor (`GameTimeInt / 1.4f`), so its raw logged hour numbers are 1.4x true vanilla
# colony hours (`11.2 raw = 8.0 true colony hours = 28.0 real seconds`). `simulate_golden_trace`
# normalizes the raw log hours by `RUN18_RAW_CLOCK_SCALE = 1.4` to exact vanilla colony hours!
RUN18_RAW_CLOCK_SCALE = 1.4
# Tuple: (hour_placed, kind, count, food_yield_on_finish)
RUN18_PLACEMENTS: List[Tuple[float, str, int, int]] = [
    (0.0, "tent", 3, 0),
    (12.0, "tesla", 1, 0),
    (24.0, "tesla", 1, 0),
    (26.0, "tent", 1, 0),
    (34.0, "food", 1, 14),
    (36.0, "food", 1, 11),
    (46.0, "tent", 3, 0),
    (48.0, "tent", 3, 0),
    (51.0, "food", 1, 13),  # total F delta across #3-#6 verified at D02H20..D03H08
    (56.0, "food", 1, 11),
    (59.0, "food", 1, 14),
    (61.0, "food", 1, 15),
    (68.0, "tent", 3, 0),
    (71.0, "tent", 3, 0),
    (73.0, "tent", 3, 0),
    (80.0, "food", 1, 0),
    (83.0, "tent", 3, 0),
    (87.0, "tent", 1, 0),
]

# Observed live state right BEFORE executing the logged action at each timestamp:
# (label, hour, gold, wood, energy_free, workers_free, ticks_elapsed)
RUN18_OBSERVATIONS: List[Tuple[str, float, int, int, int, int, int]] = [
    ("D00H00", 0.0, 100, 20, 30, 5, 0),
    ("D00H12", 12.0, 227, 20, 27, 11, 1),
    ("D01H00", 24.0, 244, 10, 27, 10, 2),
    ("D01H02", 26.0, 44, 0, 27, 9, 2),
    ("D01H10", 34.0, 227, 0, 26, 9, 3),
    ("D01H12", 36.0, 147, 0, 25, 11, 3),
    ("D01H22", 46.0, 284, 0, 24, 11, 4),
    ("D02H00", 48.0, 194, 0, 21, 11, 4),
    ("D02H03", 51.0, 104, 0, 18, 11, 4),
    ("D02H08", 56.0, 261, 0, 17, 17, 5),
    ("D02H09", 57.0, 181, 0, 16, 23, 5),
    ("D02H11", 59.0, 181, 0, 16, 23, 5),
    ("D02H13", 61.0, 101, 0, 15, 23, 5),
    ("D02H20", 68.0, 280, 0, 14, 23, 6),
    ("D02H23", 71.0, 190, 0, 11, 23, 6),
    ("D03H01", 73.0, 100, 0, 8, 23, 6),
    ("D03H08", 80.0, 287, 0, 5, 35, 7),
    ("D03H11", 83.0, 207, 0, 4, 41, 7),
    ("D03H13", 85.0, 117, 0, 1, 41, 7),
    ("D03H15", 87.0, 117, 0, 1, 41, 7),
]


def simulate_golden_trace(
    cc_gold: float,
    tick_h: float,
    build_h: Dict[str, float],
    upkeep_on_place: bool,
    food_offset_h: float = 0.0,
) -> Dict[str, Any]:
    """Replay Run 18 D00H00..D03H15 placements under exact discrete-event rules (normalized to true 3.5s/h colony clock)."""
    events: List[Tuple[float, int, str, Any]] = []
    for h_obs in [o[1] for o in RUN18_OBSERVATIONS]:
        events.append((h_obs / RUN18_RAW_CLOCK_SCALE, 0, "obs", h_obs))
    for h_p, kind, cnt, fy in RUN18_PLACEMENTS:
        # Order at exact same timestamp: tick (-1) < obs (0) < place (1) < finish (2)
        h_p_true = h_p / RUN18_RAW_CLOCK_SCALE
        events.append((h_p_true, 1, "place", (kind, cnt, fy)))
        bh = build_h[kind] + (food_offset_h if kind == "food" else 0.0)
        events.append((h_p_true + bh, 2, "finish", (kind, cnt, fy)))
    k = 1
    max_true_h = 87.5 / RUN18_RAW_CLOCK_SCALE
    while k * tick_h <= max_true_h:
        events.append((k * tick_h, -1, "tick", k))
        k += 1
    events.sort(key=lambda x: (x[0], x[1]))

    gold = 100.0
    wood = 20
    energy = 30
    workers = 5
    tents_done = 0
    teslas_done = 0
    foods_done = 0
    upkeep_active = 4 * 1 + 1 * 3  # 4 Rangers + 1 Soldier = 7
    recorded: Dict[float, Tuple[int, int, int, int]] = {}

    for t, _prio, etype, payload in events:
        if etype == "tick":
            net = cc_gold + tents_done * 8 - upkeep_active
            gold = min(2000.0, gold + net)
        elif etype == "obs":
            recorded[payload] = (int(round(gold)), wood, energy, workers)
        elif etype == "place":
            kind, cnt, _fy = payload
            if kind == "tent":
                gold -= 30 * cnt
                energy -= 1 * cnt
            elif kind == "tesla":
                gold -= 200 * cnt
                wood -= 10 * cnt
                workers -= 1 * cnt
                if upkeep_on_place:
                    upkeep_active += 4 * cnt
            elif kind == "food":
                gold -= 80 * cnt
                energy -= 1 * cnt
                if upkeep_on_place:
                    upkeep_active += 2 * cnt
        elif etype == "finish":
            kind, cnt, _fy = payload
            if kind == "tent":
                tents_done += cnt
                workers += 2 * cnt
            elif kind == "tesla":
                teslas_done += cnt
                if not upkeep_on_place:
                    upkeep_active += 4 * cnt
            elif kind == "food":
                foods_done += cnt
                if not upkeep_on_place:
                    upkeep_active += 2 * cnt

    rows = []
    max_g_err = 0
    max_wk_err = 0
    for label, h_obs, g_exp, w_exp, e_exp, wk_exp, _tk in RUN18_OBSERVATIONS:
        g_sim, w_sim, e_sim, wk_sim = recorded[h_obs]
        dg = g_sim - g_exp
        dw = w_sim - w_exp
        de = e_sim - e_exp
        dwk = wk_sim - wk_exp
        max_g_err = max(max_g_err, abs(dg))
        max_wk_err = max(max_wk_err, abs(dwk))
        rows.append((label, g_exp, g_sim, dg, w_exp, w_sim, dw, e_exp, e_sim, de, wk_exp, wk_sim, dwk))
    return {"rows": rows, "max_g_err": max_g_err, "max_wk_err": max_wk_err}


def _extract_build_h(params: Dict[str, Any]) -> Optional[float]:
    bt = params.get("BuildingTime")
    if bt is not None and float(bt) > 0:
        return float(bt) / vz.SECONDS_PER_COLONY_HOUR
    btf = params.get("BuildingTimeFactor")
    if btf is not None and float(btf) > 0:
        return round(1.4 * float(btf) * 20.0) / vz.SECONDS_PER_COLONY_HOUR
    return None


def audit_rules_json(rules_path: Path) -> Tuple[List[str], int]:
    """Compare live `ai_dump_rules` JSON against surrogate constants; return markdown lines & mismatch count."""
    data = json.loads(rules_path.read_text(encoding="utf-8"))
    entities: Dict[str, Any] = data.get("entities") or {}
    techs: Dict[str, Any] = data.get("techs") or {}
    upgrades: Dict[str, Any] = data.get("upgrades") or {}
    themes: Dict[str, Any] = data.get("themes") or {}
    mayors: List[Dict[str, Any]] = data.get("mayors") or []

    has_params = any("params" in v and v["params"] for v in entities.values())
    lines: List[str] = []
    mismatches = 0

    lines.append(
        f"Rules file: `{rules_path.name}` — entities={len(entities)}, "
        f"has_params={has_params}, techs={len(techs)}, upgrades={len(upgrades)}, "
        f"themes={len(themes)}, mayors={len(mayors)}"
    )
    lines.append("")

    # 1. Entity cost & params diff
    lines.append("### 1. Entity Costs & Parameters Diff")
    lines.append("")
    lines.append("| Entity | Field | Vanilla (Live) | Surrogate | Delta / Note |")
    lines.append("|---|---|---:|---:|---|")
    for ename, sspec in SURROGATE_ENTITY_TABLE.items():
        erow = entities.get(ename)
        if not erow:
            lines.append(f"| `{ename}` | *(missing in dump)* | — | — | not found |")
            continue
        if "cost" in sspec and "cost" in erow:
            vc = tuple(int(erow["cost"].get(k, 0)) for k in COST_KEYS)
            sc = sspec["cost"]
            for k, vv, sv in zip(COST_KEYS, vc, sc):
                if vv != sv:
                    mismatches += 1
                    note = sspec.get("note", f"{sv - vv:+d}")
                    lines.append(f"| `{ename}` | `cost.{k}` | {vv} | {sv} | {note} |")

        params = erow.get("params") or {}
        if params:
            checks = [
                ("gold_gen", "GoldGen"),
                ("wood_gen", "WoodGen"),
                ("stone_gen", "StoneGen"),
                ("iron_gen", "IronGen"),
                ("oil_gen", "OilGen"),
                ("colonists", "Colonists"),
                ("workers_sup", "WorkersSupply"),
                ("food_sup", "FoodSupply"),
                ("energy_sup", "EnergySupply"),
                ("storage", "ResourcesStorage"),
                ("speed", "RunSpeed"),
                ("vdf", "VenomDamageFactor"),
                ("life", "Life"),
                ("armor", "Armor"),
            ]
            for sk, vk in checks:
                if sk in sspec and vk in params:
                    vv = float(params[vk])
                    sv = float(sspec[sk])
                    if abs(vv - sv) > 1e-3:
                        mismatches += 1
                        lines.append(f"| `{ename}` | `{vk}` | {vv:g} | {sv:g} | {sv - vv:+g} |")
            if "eff_hp" in sspec and "Life" in params and "Armor" in params:
                v_ehp = float(params["Life"]) / max(0.05, 1.0 - float(params["Armor"]))
                s_ehp = float(sspec["eff_hp"])
                if abs(v_ehp - s_ehp) > 0.2:
                    mismatches += 1
                    lines.append(f"| `{ename}` | `EffHP` (`Life/(1-Arm)`) | {v_ehp:.2f} | {s_ehp:.2f} | {s_ehp - v_ehp:+.2f} |")
            if "build_h" in sspec:
                vbh = _extract_build_h(params)
                if vbh is not None:
                    sbh = float(sspec["build_h"])
                    if abs(vbh - sbh) > 0.25:
                        mismatches += 1
                        ratio = vbh / max(0.1, sbh)
                        lines.append(f"| `{ename}` | `BuildHours` (`BT/{vz.SECONDS_PER_COLONY_HOUR:g}`) | {vbh:.2f}h ({params.get('BuildingTime')}s) | {sbh:.2f}h | vanilla is {ratio:.2f}x |")
    lines.append("")

    # 2. Full BuildTime & Upkeep Reference Table (when params present)
    if has_params:
        lines.append("### 2. Full Live Entity Snapshot (Upkeep / BuildTime / Storage / Score)")
        lines.append("")
        lines.append("| Entity | Cost (G/W/S/I/O/F/Wk/E) | Gen (G/W/S/I/O) | Sup (Col/Wk/F/E/Stor) | BT (s / h) | GenIntMul | Score |")
        lines.append("|---|---|---|---|---|---:|---:|")
        for ename, erow in entities.items():
            c = erow.get("cost") or {}
            p = erow.get("params") or {}
            cs = "/".join(str(int(c.get(k, 0))) for k in COST_KEYS)
            gs = "/".join(str(p.get(k, 0)) for k in ("GoldGen", "WoodGen", "StoneGen", "IronGen", "OilGen"))
            ss = "/".join(str(p.get(k, 0)) for k in ("Colonists", "WorkersSupply", "FoodSupply", "EnergySupply", "ResourcesStorage"))
            bt = p.get("BuildingTime", "")
            bth = _extract_build_h(p)
            bts = f"{bt}s / {bth:.2f}h" if bth is not None else "—"
            gim = p.get("ResourcesGenerationTimeFactor", 1.0)
            sc = p.get("ScorePoints", 0)
            lines.append(f"| `{ename}` | {cs} | {gs} | {ss} | {bts} | {gim} | {sc} |")
        lines.append("")

    # 3. Upgrades delta
    if upgrades:
        lines.append("### 3. Upgrade Delta Costs (`max(0, target - source)`)")
        lines.append("")
        lines.append("| Upgrade | Vanilla (G/W/S/I/O/F/Wk/E) | Surrogate | Status |")
        lines.append("|---|---|---|---|")
        for uname, urow in upgrades.items():
            vc = tuple(int(urow.get(k, 0)) for k in COST_KEYS)
            vs = "/".join(str(x) for x in vc)
            if uname in SURROGATE_UPGRADES:
                sc = SURROGATE_UPGRADES[uname]
                ss = "/".join(str(x) for x in sc)
                ok = vc == sc
                if not ok:
                    mismatches += 1
                lines.append(f"| `{uname}` | {vs} | {ss} | {'OK' if ok else 'MISMATCH'} |")
            else:
                lines.append(f"| `{uname}` | {vs} | *(not modeled)* | info |")
        lines.append("")

    # 4. Techs
    if techs:
        lines.append("### 4. Research Technologies (`ZX.Commands.Tech*`)")
        lines.append("")
        lines.append("| Tech | GoldCost (Live) | Surrogate | BT (s / h) | Status |")
        lines.append("|---|---:|---:|---|---|")
        for tname in sorted(techs.keys()):
            tp = techs[tname]
            gc = float(tp.get("GoldCost", 0))
            bt = tp.get("BuildingTime", 0)
            bth = _extract_build_h(tp)
            bts = f"{bt}s / {bth:.2f}h" if bth is not None else "—"
            if tname in SURROGATE_TECH_COSTS:
                sgc = float(SURROGATE_TECH_COSTS[tname])
                ok = abs(gc - sgc) < 1e-3
                if bth is not None and abs(bth - vz.TECH_RESEARCH_HOURS) > 0.25:
                    ok = False
                if not ok:
                    mismatches += 1
                lines.append(f"| `{tname}` | {gc:g} | {sgc:g} | {bts} | {'OK' if ok else 'MISMATCH'} |")
            else:
                lines.append(f"| `{tname}` | {gc:g} | *(optional/bundled)* | {bts} | info |")
        # Verify Wonder research duration (`WONDER_RESEARCH_HOURS = 40.0h` = 140s)
        if "TechWonder" in techs or "TechTheGreatTelescope" in techs:
            wt_key = "TechTheGreatTelescope" if "TechTheGreatTelescope" in techs else "TechWonder"
            w_bth = _extract_build_h(techs[wt_key])
            if w_bth is not None and abs(w_bth - vz.WONDER_RESEARCH_HOURS) > 0.25:
                mismatches += 1
                lines.append(f"| `{wt_key}` | {techs[wt_key].get('GoldCost')} | {vz.WONDER_TECH_GOLD:g} | {w_bth:.2f}h vs {vz.WONDER_RESEARCH_HOURS:.2f}h | MISMATCH |")
        lines.append("")

    # 5. Themes (ScoreFactor + Exact Live Mods -> `map_schema.VANILLA_THEMES`)
    if themes:
        lines.append("### 5. Map Themes (`ZXMapTheme` vs `map_schema.VANILLA_THEMES`)")
        lines.append("")
        lines.append("| Theme | ScoreFactor | EnergyMul | NoiseMul | UnitSpdMul | Status | Live Mods |")
        lines.append("|---|---:|---:|---:|---:|---|---|")
        for tk, tv in sorted(themes.items()):
            sf = float(tv.get("ScoreFactor", 0.0))
            tid = THEME_CODE_TO_ID.get(tk)
            ssf = vz.THEME_SCORE_FACTORS.get(tid) if tid else None
            tspec = ms.VANILLA_THEMES.get(tid) if tid else None
            mods = tv.get("Mods") or []
            v_eng, v_noi, v_spd = 1.0, 1.0, 1.0
            for m in mods:
                val = float(str(m.get("Value", "1")).replace(",", "."))
                p_name = str(m.get("Parameter", ""))
                t_name = str(m.get("TemplateName", ""))
                if p_name == "EnergyNeeded":
                    v_eng = val
                elif p_name == "ActivityAwarenessFactor":
                    v_noi = val
                elif p_name == "RunSpeed" and t_name == "Unit":
                    v_spd = val
            ok_t = True
            if ssf is not None and abs(sf - ssf) > 1e-4:
                ok_t = False
            if tspec is not None:
                if abs(tspec.energy_need_mul - v_eng) > 1e-4:
                    ok_t = False
                if abs(tspec.noise_sensitivity_mul - v_noi) > 1e-4:
                    ok_t = False
                if abs(tspec.unit_speed_mul - v_spd) > 1e-4:
                    ok_t = False
            if not ok_t:
                mismatches += 1
            ms_str = ", ".join(f"{m.get('TemplateName')}.{m.get('Parameter')}*{m.get('Value')}" for m in mods) or "None"
            lines.append(
                f"| `{tk}` | {sf:.2f} / {ssf:.2f} | {v_eng:.2f} / {tspec.energy_need_mul:.2f} | "
                f"{v_noi:.2f} / {tspec.noise_sensitivity_mul:.2f} | {v_spd:.2f} / {tspec.unit_speed_mul:.2f} | "
                f"{'OK' if ok_t else 'MISMATCH'} | {ms_str} |"
            )
        lines.append("")

    # 5b. Tactical Micro Sandbox & Placement Sandbox Exact Physics Parity
    if has_params:
        lines.append("### 5b. Tactical Micro & Placement Geometry Parity (`micro_sandbox.py` / `placement_sandbox.py`)")
        lines.append("")
        lines.append("| Subsystem / Entity | Check | Vanilla (Live) | Simulator | Status |")
        lines.append("|---|---|---:|---:|---|")
        f_map = [
            (0, "Ranger", "AttackCommandBasic"),
            (1, "SoldierRegular", "AttackCommandBasic"),
            (2, "Sniper", "AttackCommandBasic"),
            (3, "Thanatos", "ExtraAttackCommand"),
        ]
        for idx, ename, atk_key in f_map:
            er = entities.get(ename) or {}
            p = er.get("params") or {}
            atk = (er.get("attacks") or {}).get(atk_key) or {}
            sp = micro_sb.FRIENDLY_SPECS[idx]
            cyc_v = (float(atk.get("TimePreAction", 0)) + float(atk.get("TimeAction", 0)) + float(atk.get("TimePostAction", 0))) / 1000.0
            checks_f = [
                ("HP", float(p.get("Life", 0)), float(sp[0])),
                ("Armor", float(p.get("Armor", 0)), float(sp[1])),
                ("RunSpeed", float(p.get("RunSpeed", 0)), float(sp[2])),
                ("Range", float(atk.get("ActionRange", 0)), float(sp[3])),
                ("Damage", float(atk.get("Damage", 0)), float(sp[4])),
                ("Cycle(s)", cyc_v, float(sp[5] + sp[6])),
                ("Activity", float(atk.get("Activity", 0)), float(sp[7])),
                ("EffectRadius", float(atk.get("EffectRadius", 0)), float(sp[8])),
                ("WatchRange", float(p.get("WatchRange", 0)), float(sp[9])),
                ("VenomDmgFactor", float(p.get("VenomDamageFactor", 0)), float(sp[10])),
                ("LifeRegenFactor", float(p.get("LifeRegenFactor", 0)), float(sp[11])),
            ]
            for ck, vv, sv in checks_f:
                ok = abs(vv - sv) <= 0.02
                if not ok:
                    mismatches += 1
                lines.append(f"| `micro.{ename}` | `{ck}` | {vv:g} | {sv:g} | {'OK' if ok else 'MISMATCH'} |")

        e_map = [
            (0, "ZombieWeakA"),
            (1, "ZombieMediumA"),
            (2, "ZombieStrongA"),
            (3, "ZombieVenom"),
            (4, "ZombieHarpy"),
            (5, "ZombieMutant"),
            (6, "ZombieGiant"),
        ]
        for idx, ename in e_map:
            er = entities.get(ename) or {}
            p = er.get("params") or {}
            atk = (er.get("attacks") or {}).get("AttackCommandBasic") or {}
            sp = micro_sb.ENEMY_SPECS[idx]
            cyc_v = (float(atk.get("TimePreAction", 0)) + float(atk.get("TimeAction", 0)) + float(atk.get("TimePostAction", 0))) / 1000.0
            dps_v = float(atk.get("Damage", 0)) / cyc_v if cyc_v > 0 else 0.0
            checks_e = [
                ("HP", float(p.get("Life", 0)), float(sp[0])),
                ("RunSpeed", float(p.get("RunSpeed", 0)), float(sp[1])),
                ("DPS", dps_v, float(sp[3])),
                ("WatchRange", float(p.get("WatchRange", 0)), float(sp[4])),
                ("ActivityAwareness", float(p.get("ActivityAwarenessFactor", 0)), float(sp[5])),
                ("EffectRadius", float(atk.get("EffectRadius", 0)), float(sp[8])),
                ("Armor", float(p.get("Armor", 0)), float(sp[10])),
            ]
            if ename in ("ZombieVenom", "ZombieMutant", "ZombieGiant"):
                checks_e.append(("ActionRange", float(atk.get("ActionRange", 0)), float(sp[2])))
            for ck, vv, sv in checks_e:
                ok = abs(vv - sv) <= 0.05
                if not ok:
                    mismatches += 1
                lines.append(f"| `micro.{ename}` | `{ck}` | {vv:g} | {sv:g} | {'OK' if ok else 'MISMATCH'} |")

        # Placement radii checks (`UpdateEntityEnergy`: ET + 1; `SameBuildingMargin`: cellSize + SameBM)
        def _sbm_center_dist(ename: str) -> float:
            er = entities.get(ename) or {}
            sz0 = float((er.get("cellSize") or [2, 2])[0])
            return sz0 + float((er.get("params") or {}).get("SameBuildingMargin", 0))

        cc_et = float(((entities.get("CommandCenter") or {}).get("params") or {}).get("EnergyTransferRadius", 0)) + 1.0
        ts_et = float(((entities.get("EnergyWoodTower") or {}).get("params") or {}).get("EnergyTransferRadius", 0)) + 1.0
        ts_sbm = _sbm_center_dist("EnergyWoodTower")
        ml_sbm = _sbm_center_dist("MillWood")
        mk_sbm = _sbm_center_dist("Market")
        bk_sbm = _sbm_center_dist("Bank")
        wh_sbm = _sbm_center_dist("WareHouse")
        bal_rng = float((((entities.get("Ballista") or {}).get("attacks") or {}).get("AttackCommandBasic") or {}).get("ActionRange", 0))
        place_checks = [
            ("CC_ENERGY_R", cc_et, float(place_sb.CC_ENERGY_R)),
            ("TESLA_ENERGY_R", ts_et, float(place_sb.TESLA_ENERGY_R)),
            ("TOWER_RANGE_R", bal_rng, float(place_sb.TOWER_RANGE_R)),
            ("EXCL_RADII[B_TESLA]", ts_sbm, float(place_sb.EXCL_RADII[place_sb.B_TESLA])),
            ("EXCL_RADII[B_MILL]", ml_sbm, float(place_sb.EXCL_RADII[place_sb.B_MILL])),
            ("EXCL_RADII[B_MARKET]", mk_sbm, float(place_sb.EXCL_RADII[place_sb.B_MARKET])),
            ("EXCL_RADII[B_BANK]", bk_sbm, float(place_sb.EXCL_RADII[place_sb.B_BANK])),
            ("EXCL_RADII[B_WAREHOUSE]", wh_sbm, float(place_sb.EXCL_RADII[place_sb.B_WAREHOUSE])),
        ]
        for ck, vv, sv in place_checks:
            ok = abs(vv - sv) <= 0.01
            if not ok:
                mismatches += 1
            lines.append(f"| `placement` | `{ck}` | {vv:g} | {sv:g} | {'OK' if ok else 'MISMATCH'} |")
        lines.append("")

    # 6. Mayors summary
    if mayors:
        lines.append("### 6. Mayors Summary by Tier (`ZXMayor`)")
        lines.append("")
        by_lvl: Dict[int, List[Dict[str, Any]]] = defaultdict(list)
        m002 = None
        for m in mayors:
            if m.get("Active", True):
                by_lvl[int(m.get("Level", 0))].append(m)
            if str(m.get("ID", "")) == "Mayor_002":
                m002 = m
        lines.append("| Level | Active Count | Avg Gold | Avg Wood | Avg Stone | Avg Iron | Avg Oil | w/ Tech | w/ Entities | w/ Mods |")
        lines.append("|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|")
        for lvl in sorted(by_lvl.keys()):
            arr = by_lvl[lvl]
            n = max(1, len(arr))
            ag = sum(float(x.get("ExtraGold", 0)) for x in arr) / n
            aw = sum(float(x.get("ExtraWood", 0)) for x in arr) / n
            ast = sum(float(x.get("ExtraStone", 0)) for x in arr) / n
            ai = sum(float(x.get("ExtraIron", 0)) for x in arr) / n
            ao = sum(float(x.get("ExtraOil", 0)) for x in arr) / n
            wt = sum(1 for x in arr if x.get("IDBonusTechnologies"))
            we = sum(1 for x in arr if x.get("IDBonusEntities"))
            wm = sum(1 for x in arr if x.get("Mods"))
            lines.append(f"| {lvl} | {len(arr)} | {ag:.1f} | {aw:.1f} | {ast:.1f} | {ai:.1f} | {ao:.1f} | {wt} | {we} | {wm} |")
        if m002 is not None:
            lines.append("")
            lines.append(f"- Run 18 picked `Mayor_002`: `{json.dumps(m002, ensure_ascii=False)}`")
        lines.append("")

    # 7. Structural mechanics status (verified via decompilation of ZXLevelState / CLife / CMovable / ZXBehaviour / SysMiniMapUpdater)
    lines.append("### 7. Structural Mechanics Audit Status (v15 Exact Vanilla Calibration)")
    lines.append("")
    lines.append("| # | Subsystem | Vanilla (`TheyAreBillions.exe v1.0.14.29`) | Simulator Status |")
    lines.append("|---:|---|---|---|")
    structural = [
        ("1", "Economy tick & BuildTime", "28s = 8.0h tick (`3.5s/h`), `BT/3.5h`, upkeep on completion", "EXACT (Run 18 golden ΔG=0, ΔWk=0)"),
        ("2", "Market overflow sell (1 Mkt)", "1.0 / 2.0 / 4.0 / 8.0 G per unit", "EXACT (`MARKET_SELL_RATES`)"),
        ("3", "Housing upgrade delta", "`max(0, tgt - src)`: 90G/12W & 180G/0W/10S", "EXACT (`UPG_*` constants)"),
        ("4", "Storage & Gold cap", "CC=50 (2000G), WareHouse=+50 (+2000G) ONLY", "EXACT (`CC_BASE_STORAGE`, `WAREHOUSE_STORAGE_ADD`)"),
        ("5", "WareHouse / Bank / Market aura", "Local enhancer radius `CellArea.Enlarge(12)` (~13.5 half-width)", "EXACT in `placement_sandbox.py`; inner-plaza effective mul (`1.14 / 1.22 / 0.84`) in macro"),
        ("6", "Facility unlock chain & Tech costs", "WoodWk -> Market (450+400) -> StoneWk (500+1000) -> WareHouse (0 tech + 400) -> Bank (800+1000) -> TechFoundry (1000) -> Foundry (3000)", "EXACT (`TechFoundry` split from `Foundry`; `WareHouse` has 0 tech fee!)"),
        ("7", "OilPlatform & LookoutTower tech prereqs", "`TechOilPlatform=1200G` (Foundry); `TechLookoutTower=300G` (WoodWorkshop)", "EXACT (charged on 1st build + gated on `facility_tier`)"),
        ("8", "Engineering Center (`AdvancedUnitCenter`)", "3000G/40S/40I/20O/30Wk/50E required + sequential queue", "EXACT (`eng_center_count` & oil production train gate)"),
        ("9", "Wall HP & Armor (`CLife.cs`)", "WallWood=400, WallStone=1000, BOTH `Armor=0.0` (no stone armor)", "EXACT (2-cell focal 800/2000/4000 HP, fictional stone armor removed)"),
        ("10", "All 13 Zombies `RunSpeed` (`CMovable.cs`)", "Weak 0.40, Worker/Med/Dressed/Chubby/Venom 1.75, Harpy 5.0, Giant 4.0, Mutant 6.0", "EXACT (`vanilla_zxrules.py`, `spatial_zombie_sim.py`, `micro_sandbox.py`)"),
        ("11", "Map Theme Mods (`ZXMapTheme.AllThemes`)", "AL (`Energy*1.3, ActAw*0.5, UnitSpd*0.8`), DS (`ActAw*1.3, Watch*1.1`), BR/TM/FA/VO (`None`)", "EXACT (`map_schema.py`, `surrogate_env.py`, `micro_sandbox.py`)"),
        ("12", "Unit combat cycles & Thanatos Rocket", "Ranger 10@1.0s, Soldier 16@0.5s, Sniper 100@2.2s, Thanatos Rocket 70@3.0s/r=1.8/rng=10/act=500/Arm=0.25/VDF=1.0", "EXACT (`micro_sandbox.py`, `vanilla_zxrules.py`)"),
        ("13", "Noise hearing poll (`ZXBehaviour.cs` L1325)", "Staggered 240 ticks (8.0s), `WatchRange*4` radius, `num3=floor(20*ActAw*theme)`, single-cell max", "EXACT (`micro_sandbox.py` `NOISE_POLL_STEPS=32` + random phase)"),
        ("14", "Energy grid & SameBuildingMargin (`SysMiniMapUpdater`)", "CC `ET+1=11`, Tesla `ET+1=9`, Tesla/Mill `SameBM+2=6`, Market/Bank/WH `SameBM+3=15`", "EXACT (`placement_sandbox.py` & `run_live_ai_match.py`)"),
        ("15", "Live `Executor` resource check & Building `Life`", "`Executor` 1200G/20I/10O/5Wk/10E; exact `Life` table", "EXACT (`run_live_ai_match.py` & `live_neural_micro.py`)"),
        ("16", "Deliberate macro abstractions (documented)", "2D unit micro abstracted to regional/choke combat in macro; `ArmyFoodPenaltyCost` / 2-turn debt desertion approximated; Wonder split into 7x 1000G installments (7000G total)", "Intentional for fast GPU macro rollouts; exact physics enforced in Stage B placement & Stage C micro + live engine"),
    ]
    for row in structural:
        lines.append(f"| {row[0]} | {row[1]} | {row[2]} | {row[3]} |")
    lines.append("")

    return lines, mismatches


def run_golden_report(build_h_override: Optional[Dict[str, float]] = None) -> Tuple[List[str], int]:
    """Compare exact vanilla vs current surrogate vs legacy 400G/8h against Run 18 D00-D03 (normalized to true 3.5s/h clock)."""
    exact_bh = build_h_override or {"tent": 20.0 / vz.SECONDS_PER_COLONY_HOUR, "tesla": 8.0, "food": 8.0}
    res_exact = simulate_golden_trace(cc_gold=200.0, tick_h=8.0, build_h=exact_bh, upkeep_on_place=False)
    curr_bh = {"tent": float(vz.TENT_BUILD_HOURS), "tesla": float(vz.TESLA_BUILD_HOURS), "food": float(vz.HUNTER_BUILD_HOURS)}
    res_curr = simulate_golden_trace(
        cc_gold=vz.CC_GOLD_INCOME_8H,
        tick_h=vz.ECON_TICK_HOURS,
        build_h=curr_bh,
        upkeep_on_place=False,
    )
    res_old = simulate_golden_trace(
        cc_gold=400.0,
        tick_h=8.0 / RUN18_RAW_CLOCK_SCALE,
        build_h={"tent": 5.0 / RUN18_RAW_CLOCK_SCALE, "tesla": 6.0 / RUN18_RAW_CLOCK_SCALE, "food": 5.0 / RUN18_RAW_CLOCK_SCALE},
        upkeep_on_place=True,
    )

    lines: List[str] = []
    lines.append("## Run 18 Golden-Trace Differential Check (D00H00–D03H15, 7 Economy Ticks)")
    lines.append("")
    lines.append(
        f"- **Exact Vanilla (`200G / 8.0h` @ `3.5s/h`, `BT={exact_bh}`, upkeep on completion)**: "
        f"max |ΔGold| = **`{res_exact['max_g_err']}`**, max |ΔWorkers| = **`{res_exact['max_wk_err']}`**"
    )
    lines.append(
        f"- **Current Surrogate (`{vz.CC_GOLD_INCOME_8H:.0f}G / {vz.ECON_TICK_HOURS:.1f}h`, "
        f"`BT={curr_bh}`, upkeep on completion)**: "
        f"max |ΔGold| = **`{res_curr['max_g_err']}`**, max |ΔWorkers| = **`{res_curr['max_wk_err']}`**"
    )
    lines.append(
        f"- **Legacy `v9` Surrogate (`400G / 8.0h`, `BT=5/6/5h`, upkeep on place)**: "
        f"max |ΔGold| = **`{res_old['max_g_err']}`**, max |ΔWorkers| = **`{res_old['max_wk_err']}`**"
    )
    lines.append("")
    lines.append("| Time | Live G | Exact G (Δ) | v10_s1 G (Δ) | Legacy v9 G (Δ) | Live Wk | Exact Wk (Δ) | v10_s1 Wk (Δ) |")
    lines.append("|---|---:|---:|---:|---:|---:|---:|---:|")
    for re_row, rc_row, ro_row in zip(res_exact["rows"], res_curr["rows"], res_old["rows"]):
        lbl = re_row[0]
        if lbl in ("D00H00", "D00H12", "D01H00", "D01H10", "D01H12", "D01H22", "D02H08", "D02H09", "D02H20", "D03H08", "D03H11", "D03H15"):
            lines.append(
                f"| {lbl} | {re_row[1]} | {re_row[2]} ({re_row[3]:+d}) | {rc_row[2]} ({rc_row[3]:+d}) | "
                f"{ro_row[2]} ({ro_row[3]:+d}) | {re_row[10]} | {re_row[11]} ({re_row[12]:+d}) | {rc_row[11]} ({rc_row[12]:+d}) |"
            )
    lines.append("")
    return lines, max(res_exact["max_g_err"], res_exact["max_wk_err"], res_curr["max_g_err"], res_curr["max_wk_err"])


def main() -> None:
    parser = argparse.ArgumentParser(description="Audit vanilla TAB economy ledger vs surrogate_env.py")
    parser.add_argument("--rules", type=str, default=str(ROOT / "data" / "vanilla_zxrules_full.json"))
    parser.add_argument("--golden-only", action="store_true")
    parser.add_argument("--out-md", type=str, default="")
    args = parser.parse_args()

    out: List[str] = ["# Vanilla Economy Ledger Audit", ""]
    rules_path = Path(args.rules)
    bh_override = None
    if rules_path.exists():
        try:
            d = json.loads(rules_path.read_text(encoding="utf-8"))
            ents = d.get("entities") or {}
            t_bh = _extract_build_h((ents.get("TentHouse") or {}).get("params") or {})
            e_bh = _extract_build_h((ents.get("EnergyWoodTower") or {}).get("params") or {})
            f_bh = _extract_build_h((ents.get("HunterCottage") or {}).get("params") or {})
            if t_bh and e_bh and f_bh:
                bh_override = {"tent": t_bh, "tesla": e_bh, "food": f_bh}
        except Exception:
            pass

    golden_lines, golden_err = run_golden_report(build_h_override=bh_override)
    out.extend(golden_lines)

    mismatches = 0
    if not args.golden_only:
        if rules_path.exists():
            out.append("## Live `ai_dump_rules` Comparison")
            out.append("")
            rlines, mismatches = audit_rules_json(rules_path)
            out.extend(rlines)
        else:
            fallback = ROOT / "data" / "vanilla_zxrules_exact.json"
            out.append(f"## Partial Cost-Only Comparison (`{rules_path.name}` not dumped yet)")
            out.append("")
            if fallback.exists():
                rlines, mismatches = audit_rules_json(fallback)
                out.extend(rlines)

    text = "\n".join(out)
    print(text)
    if args.out_md:
        p = Path(args.out_md)
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(text, encoding="utf-8")
        print(f"\n[Audit] Saved markdown report -> {p}")
    print(f"\n[Audit] Summary: golden_max_err={golden_err}, table_mismatches={mismatches}")
    if golden_err != 0 or mismatches != 0:
        sys.exit(2)


if __name__ == "__main__":
    main()
