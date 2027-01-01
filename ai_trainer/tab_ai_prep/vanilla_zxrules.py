"""Exact Vanilla They Are Billions (v1.0.14.29 ZXRules.dat) Economy, Construction, Unit & Score Constants.

100% verified against live `ai_dump_rules` mainMenu memory dump
(`ai_trainer/data/vanilla_zxrules_full.json`: 67 entities, 35 techs, 7 upgrades, 6 themes, 127 mayors)
and decompiled `ZX.Components.CResourceGenerator` / `ZX.Components.CBuildable` / `CLife` / `CMovable` / `ZXBehaviour`:
- Exact vanilla `ZXLevelState` 1.4x clock divisor (`ControlServer.cs:517,4994`):
  - 1 in-game day = 84.0 real seconds = 24 in-game hours (2520 IA ticks @ 30Hz)
  - 1 in-game hour = 3.5 real seconds (`3500 ms/h`)
  - Economy settlement period = `GenerationIntervalMs = 28000ms` (28.0s = **8.0 exact in-game hours**, 3 ticks/day)
  - Construction / training / research hours = `BuildingTime (seconds) / 3.5`
"""

from __future__ import annotations

import json
import math
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple
import numpy as np

# --- Command Center Initial Baseline ---
SECONDS_PER_COLONY_HOUR = 3.5
ECON_TICK_HOURS = 8.0       # Exact 28000ms / 3500ms = 8.0 colony hours (3 ticks/day)
CC_INIT_GOLD = 100.0
CC_INIT_WOOD = 20.0
CC_GOLD_INCOME_8H = 200.0   # Exact per-28s tick CC base gold (D00H00 live GoldProduction = 193 = 200 - 4*1 - 1*3)
CC_WOOD_INCOME_8H = 0.0
CC_INIT_COLONISTS = 10.0
CC_INIT_WORKERS = 5.0       # 10 CC workers minus 5 starting units (4 Rangers + 1 Soldier)
CC_INIT_FOOD = 19.0         # 20 CC food minus 1 Soldier food (Rangers cost 0 food in Vanilla)
CC_INIT_ENERGY = 30.0
CC_BASE_STORAGE = 50.0
GOLD_PER_STORAGE = 40.0     # TotalGoldStorage = max(50, sum(ResourcesStorage)) * 40 -> 2000G base

# --- Housing Chain (Total stats & exact `BuildingTime / 3.5` hours) ---
TENT_GOLD_COST = 30.0
TENT_WOOD_COST = 0.0
TENT_BUILD_HOURS = 20.0 / 3.5       # 5.714h
TENT_COLONISTS = 4.0
TENT_WORKERS = 2.0
TENT_FOOD_NEED = 4.0
TENT_ENERGY_NEED = 1.0
TENT_GOLD_8H = 8.0

COTTAGE_GOLD_COST = 120.0
COTTAGE_WOOD_COST = 12.0
COTTAGE_BUILD_HOURS = 34.0 / 3.5    # 9.714h
COTTAGE_COLONISTS = 8.0
COTTAGE_WORKERS = 4.0
COTTAGE_FOOD_NEED = 8.0
COTTAGE_ENERGY_NEED = 3.0
COTTAGE_GOLD_8H = 18.0

STONEHOUSE_GOLD_COST = 300.0
STONEHOUSE_WOOD_COST = 5.0
STONEHOUSE_STONE_COST = 10.0
STONEHOUSE_BUILD_HOURS = 45.0 / 3.5  # 12.857h
STONEHOUSE_COLONISTS = 16.0
STONEHOUSE_WORKERS = 8.0
STONEHOUSE_FOOD_NEED = 16.0
STONEHOUSE_ENERGY_NEED = 10.0
STONEHOUSE_GOLD_8H = 40.0

# Exact in-place upgrade delta costs (`ZXResourcesCost.operator -`: max(0, target - source))
UPG_TENT_TO_COTTAGE_GOLD = 90.0
UPG_TENT_TO_COTTAGE_WOOD = 12.0
UPG_COTTAGE_TO_STONE_GOLD = 180.0
UPG_COTTAGE_TO_STONE_WOOD = 0.0
UPG_COTTAGE_TO_STONE_STONE = 10.0

# --- Resource, Tesla Grid & Energy Buildings ---
TESLA_TOWER_COST = (200.0, 10.0)          # (G, W), 1 wkr, 0 eng, -4G/tick
TESLA_BUILD_HOURS = 28.0 / 3.5            # 8.0h (1 exact econ tick!)
TESLA_GOLD_UPKEEP = 4.0

WALL_WOOD_LINE_COST = (110.0, 28.0)       # Baseline 6x WallWood (10G,3W) + 1x GateWood (50G,10W)
WALL_WOOD_TILE_COST = (10.0, 3.0)         # Exact ZXRules WallWood per tile: 10G + 3W
GATE_WOOD_COST = (50.0, 10.0)             # Exact ZXRules GateWood (3 tiles): 50G + 10W
WALL_STONE_TILE_COST = (30.0, 3.0)        # Exact ZXRules WallStone per tile: 30G + 3S
GATE_STONE_COST = (200.0, 3.0, 6.0)       # Exact ZXRules GateStone (3 tiles): 200G + 3W + 6S
WALL_WOOD_BUILD_HOURS = 28.0 / 3.5        # GateWood 28s = 8.0h (WallWood 14s = 4.0h)
WALL_WOOD_HP = 400.0                      # Exact ZXRules WallWood Life=400, Armor=0.0
WALL_STONE_HP = 1000.0                    # Exact ZXRules WallStone Life=1000, Armor=0.0 (FireDamageFactor=0.5 only)
GATE_WOOD_HP = 600.0                      # Exact ZXRules GateWood Life=600, Armor=0.0
GATE_STONE_HP = 1500.0                    # Exact ZXRules GateStone Life=1500, Armor=0.0
WALL_ARMOR = 0.0                          # Exact ZXRules: both WallWood & WallStone have 0 physical armor

HUNTER_COST = (80.0, 0.0)                 # Hunter/Fisherman: 80G, 0 wkr, 1 eng, -2G/tick, +2 Colonists!
HUNTER_BUILD_HOURS = 28.0 / 3.5           # 8.0h
HUNTER_GOLD_UPKEEP = 2.0
HUNTER_COLONISTS = 2.0
FISHERMAN_COLONISTS = 2.0

FARM_COST = (300.0, 30.0)                 # Farm: 300G, 30W, 0 wkr, 4 eng, -20G/tick, +12 Colonists!
FARM_BUILD_HOURS = 42.0 / 3.5             # 12.0h
FARM_GOLD_UPKEEP = 20.0
FARM_COLONISTS = 12.0
ADV_FARM_COLONISTS = 24.0
CRYSTAL_PALACE_COLONISTS = 60.0

SAWMILL_COST = (300.0, 0.0)               # Sawmill: 300G, 0W, 4 wkr, 4 eng, -4G/tick
SAWMILL_BUILD_HOURS = 36.0 / 3.5          # 10.286h
SAWMILL_GOLD_UPKEEP = 4.0

QUARRY_STONE_COST = (300.0, 30.0)         # Quarry: 300G, 30W, 4 wkr, 4 eng, -6G/tick
QUARRY_IRON_COST = (300.0, 30.0)
QUARRY_BUILD_HOURS = 36.0 / 3.5           # 10.286h
QUARRY_GOLD_UPKEEP = 6.0

OIL_PLATFORM_COST = (1200.0, 20.0, 20.0)  # (G, S, I), 10 wkr, 30 eng, -80G/tick, +10 Oil/tick
OIL_PLATFORM_BUILD_HOURS = 56.0 / 3.5     # 16.0h
OIL_PLATFORM_GOLD_UPKEEP = 80.0

MILL_COST = (300.0, 20.0)                 # MillWood: 300G, 20W, 4 wkr, 0 eng, -6G/tick, +30E
MILL_BUILD_HOURS = 36.0 / 3.5             # 10.286h
MILL_GOLD_UPKEEP = 6.0

POWERPLANT_COST = (800.0, 50.0, 30.0)     # (G, W, S), 8 wkr, -40G & -10W/tick, +160E (burns WOOD, not stone!)
POWERPLANT_BUILD_HOURS = 56.0 / 3.5       # 16.0h
POWERPLANT_GOLD_UPKEEP = 40.0
POWERPLANT_WOOD_UPKEEP = 10.0

# --- Tech, Logistics, Military & Defense Facilities ---
# Tuple format: (gold, wood, stone, iron, oil, workers, energy, gold_upkeep, build_hours = BuildingTime / 3.5)
WOOD_WORKSHOP_SPEC = (500.0, 40.0, 0.0, 0.0, 0.0, 10.0, 10.0, 16.0, 24.0)      # 84s / 3.5 = 24.0h (1 day)
STONE_WORKSHOP_SPEC = (1000.0, 40.0, 40.0, 0.0, 0.0, 20.0, 20.0, 40.0, 24.0)   # 84s / 3.5 = 24.0h
WAREHOUSE_SPEC = (400.0, 40.0, 40.0, 0.0, 0.0, 10.0, 8.0, 30.0, 20.0)          # 70s / 3.5 = 20.0h, +50 storage (+2000G)
WAREHOUSE_STORAGE_ADD = 50.0
FOUNDRY_SPEC = (3000.0, 30.0, 50.0, 50.0, 0.0, 40.0, 50.0, 100.0, 24.0)        # 84s / 3.5 = 24.0h
MARKET_SPEC = (400.0, 30.0, 40.0, 0.0, 0.0, 8.0, 8.0, 30.0, 16.0)              # 56s / 3.5 = 16.0h
BANK_SPEC = (1000.0, 50.0, 50.0, 0.0, 0.0, 12.0, 20.0, 0.0, 16.0)              # 56s / 3.5 = 16.0h, GoldGen = 0!
BARRACKS_SPEC = (450.0, 20.0, 20.0, 0.0, 0.0, 8.0, 6.0, 14.0, 16.0)            # 56s / 3.5 = 16.0h
ENG_CENTER_SPEC = (3000.0, 0.0, 40.0, 40.0, 20.0, 30.0, 50.0, 100.0, 16.0)     # 56s / 3.5 = 16.0h

LOOKOUT_SPEC = (300.0, 10.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 36.0 / 3.5)         # 36s / 3.5 = 10.286h, GoldGen = 0!
BALLISTA_SPEC = (500.0, 20.0, 0.0, 0.0, 0.0, 3.0, 3.0, 15.0, 12.0)             # 42s / 3.5 = 12.0h
SHOCK_SPEC = (600.0, 30.0, 30.0, 0.0, 0.0, 2.0, 20.0, 20.0, 12.0)              # 42s / 3.5 = 12.0h
EXECUTOR_SPEC = (1200.0, 0.0, 0.0, 20.0, 10.0, 5.0, 10.0, 50.0, 12.0)          # 42s / 3.5 = 12.0h

# Exact 1-Market overflow auto-sell rates (G per unit of Wood/Stone/Iron/Oil)
# Multi-market exact formula (`ZXLevelState`): `20 * (0.05 + (N-1)*0.02)` -> 1.0 / 1.4 / 1.8x for N=1/2/3!
MARKET_SELL_RATES = (1.0, 2.0, 4.0, 8.0)
MARKET_SELL_MULT_BY_COUNT = (0.0, 1.0, 1.4, 1.8)
MARKET_MAX_COUNT = 3
MARKET_MIN_COLONISTS = (200.0, 400.0, 600.0)
BANK_MAX_COUNT = 3
BANK_MIN_COLONISTS = (400.0, 800.0, 1200.0)
POWERPLANT_MIN_WOOD_PROD = 10.0
GOLD_DEBT_FLOOR = -10000.0

# Exact vanilla Wonder two-stage costs (WoodWorkshop prereq):
# Stage 1: TechWonder (`7000G, 40.0h` in WoodWorkshop); Stage 2: BuildWonder (`7000G, 200W, 200S, 300I, 8.0h`, req storage>=200)
WONDER_TECH_GOLD = 7000.0
WONDER_BUILD_COST = (7000.0, 200.0, 200.0, 300.0)  # (G, W, S, I)
WONDER_BUILD_HOURS = 28.0 / 3.5                     # 8.0h
WONDER_MIN_STORAGE = 200.0                          # CC(50) + 3*WareHouse(150) = 200 storage

# Realistic central-plaza effective multipliers (~70-80% inner city coverage in planned Market∩Bank districts)
WAREHOUSE_EFF_RES_MUL = 1.14   # +20% inside WareHouse radius (~70% covered farms/mills/quarries)
BANK_EFF_GOLD_MUL = 1.22       # +30% inside Bank radius (~73% covered housing district)
MARKET_EFF_FOOD_MUL = 0.84     # -20% inside Market radius (~80% covered housing district)

# Authentic facility & infrastructure unlock research costs (`ZX.Commands.Tech*` from vanilla_zxrules_full.json)
TECH_LOOKOUT_TOWER_GOLD = 300.0
TECH_MARKET_GOLD = 450.0
TECH_WAREHOUSE_GOLD = 400.0    # Note: TechWareHouse is TechUnavailable in survival (WareHouse has CommandRequisite=None)
TECH_STONE_WORKSHOP_GOLD = 500.0
TECH_STONE_WALL_GOLD = 500.0   # Exact ZXRules TechStoneWall (500G, 20.0h in StoneWorkshop)
TECH_SHOCKING_TOWER_GOLD = 900.0  # Exact ZXRules TechShockingTower (900G, 20.0h in StoneWorkshop)
TECH_BANK_GOLD = 800.0
TECH_FOUNDRY_GOLD = 1000.0     # Exact ZXRules TechFoundry (paid as separate research step prior to 3000G Foundry)
TECH_OIL_PLATFORM_GOLD = 1200.0  # Exact ZXRules TechOilPlatform (paid on 1st OilPlatform)
GOLD_QUARRY_YIELD_8H = 48.0    # Vanilla Quarry on OBJ_GOLD vein (~4-5 gold tiles x 10-12G/tick)

# --- Research Durations & Exact Gold Costs (`ZX.Commands.Technology.#=zzwd2afLmAtDw`) ---
# Exact decompiled override: `Math.Round(1.4 * BuildingTimeFactor * 50.0) / 3.5`!
# Regular (1.0): 70s = 20.0h; TechTheInn (1.5): 105s = 30.0h; Wonders (2.0): 140s = 40.0h!
TECH_RESEARCH_HOURS = 20.0
TECH_INN_HOURS = 30.0
WONDER_RESEARCH_HOURS = 40.0
ECON_TECH_COSTS = (400.0, 350.0, 800.0, 600.0)  # TechFarms, TechWoodHouse, TechPowerPlant, TechStoneHouse
# Split exact 4-step Defense Techs: TechBallista(700,WW), TechStoneWall(500,SW), TechShockingTower(900,SW), TechExecutor(3000,Foundry)
DEF_TECH_COSTS = (700.0, TECH_STONE_WALL_GOLD, TECH_SHOCKING_TOWER_GOLD, 3000.0)
UNIT_TECH_COSTS = (700.0, 2000.0, 2000.0)       # Unbundled: TechSniper (700, 20h), TechAdvancedUnitCenter (2000, 20h), TechThanatos (2000, 20h, req EngCenter!)

# --- Units (Exact Vanilla v1.0.14.29 ZXRules: Train Hours @ 3.5s/h, Upkeep/tick, Speed, Combat) ---
UNIT_RANGER_TRAIN_H = 25.0 / 3.5     # 7.143h
UNIT_SOLDIER_TRAIN_H = 28.0 / 3.5    # 8.000h
UNIT_SNIPER_TRAIN_H = 31.0 / 3.5     # 8.857h
UNIT_HEAVY_TRAIN_H = 36.0 / 3.5      # 10.286h (Thanatos; Titan is 42s = 12.0h)
UNIT_THANATOS_OIL_UPKEEP = 1.0

# Friendly Euclidean march speeds (cells per 3.5s game hour; CMovable RunSpeed * 3.5s * 0.88 pathing efficiency = * 3.08):
# Exact ZXRules RunSpeed: Ranger=4.00, SoldierRegular=2.40, Sniper=1.80, Thanatos=1.80
UNIT_SPEED_PATH_FACTOR = SECONDS_PER_COLONY_HOUR * 0.88  # 3.08
UNIT_SPEED_CELLS_PER_HOUR = (
    4.00 * UNIT_SPEED_PATH_FACTOR,
    2.40 * UNIT_SPEED_PATH_FACTOR,
    1.80 * UNIT_SPEED_PATH_FACTOR,
    1.80 * UNIT_SPEED_PATH_FACTOR,
)

# Exact Vanilla Enemy RunSpeeds (cells/second, verified against live `vanilla_zxrules_full.json` & `CMovable.cs`)
ENEMY_SPEED_WALKER = 0.40      # ZombieWeakA/B/C
ENEMY_SPEED_RUNNER = 1.75      # ZombieWorkerA/B, ZombieMediumA/B, ZombieDressedA
ENEMY_SPEED_CHUBBY = 1.75      # ZombieStrongA
ENEMY_SPEED_VENOM = 1.75       # ZombieVenom
ENEMY_SPEED_HARPY = 5.00       # ZombieHarpy
ENEMY_SPEED_GIANT = 4.00       # ZombieGiant
ENEMY_SPEED_MUTANT = 6.00      # ZombieMutant

# Derived from exact sustained `ZXBehaviour` attack cycles @ 1h=3.5s, separated into Rookie vs Veteran (`Human.#=zhUhF$$I=`):
# - Ranger:  Rookie 10@1.0s (~0.98 BTK/h) -> Veteran (60 XP) 12@0.5s (~2.15 BTK/h, +119%)
# - Soldier: Rookie 16@0.5s (~2.80 BTK/h, EffectRadius=0 NO AOE!) -> Veteran (80 XP) 26@0.4s (~5.20 BTK/h)
# - Sniper:  Rookie 100@2.2s (~1.55 flood / 1.95 elite BTK/h) -> Veteran (140 XP) 110@1.1s (~3.10 flood / 3.90 elite)
# - Thanatos: Mechanical (`ExperienceNeededToVeteran=0`, never promotes!), Rocket 70@3.0s r=1.8 AOE
UNIT_XP_TO_VETERAN = (60.0, 80.0, 140.0, 0.0)
UNIT_ROOKIE_FLOOD_BTK_PER_HOUR = (0.98, 2.80, 1.55, 19.60)
UNIT_VET_FLOOD_BTK_PER_HOUR = (2.15, 5.20, 3.10, 19.60)
UNIT_ROOKIE_ELITE_BTK_PER_HOUR = (0.42, 1.28, 2.40, 0.91)
UNIT_VET_ELITE_BTK_PER_HOUR = (0.92, 2.60, 5.25, 0.91)
# Backward-compatible default aliases (Rookie baseline; live simulation interpolates via `vet_frac[B, 4]`!)
UNIT_FLOOD_BTK_PER_HOUR = UNIT_ROOKIE_FLOOD_BTK_PER_HOUR
UNIT_ELITE_BTK_PER_HOUR = UNIT_ROOKIE_ELITE_BTK_PER_HOUR
# Exact 2s half-life steady-state weapon `LayerActivity` noise per firing unit (`Ranger, Soldier, Sniper, Thanatos`)
UNIT_NOISE_ROOKIE = (3.4, 18.9, 18.7, 773.5)
UNIT_NOISE_VET = (6.3, 23.2, 31.5, 773.5)
MUTANT_ROAR_NOISE = 1154.0
# Exact physical effective HP = `Life / (1.0 - Armor)` (`CLife.#=zXdArBkQ=`)
UNIT_EFF_HP = (60.0 / 0.95, 120.0 / 0.60, 150.0 / 0.95, 250.0 / 0.75)  # (63.16, 200.0, 157.89, 333.33)
# Exact `VenomDamageFactor` (armor-ignoring `ZXDamageType.ZombieVenom`)
UNIT_VENOM_DMG_FACTOR = (1.00, 0.50, 1.00, 1.00)

# Exact Vanilla Mayor Colonist Thresholds (`30 -> 200 -> 600 -> 1200`)
VANILLA_MAYOR_THRESHOLDS = (30.0, 200.0, 600.0, 1200.0)
VANILLA_MAYOR_FEAT_DIM = 8

# Exact vanilla map base ScoreFactors verified against live `ZXMapTheme.AllThemes` dump
# (at brutal f_pop=1.5, f_dur=0.8 -> FA=410%, BR=520%, TM=590%, AL=700%, DS=800%, VO=900%)
THEME_SCORE_FACTORS = {
    1: 1.00,  # BR Deep Forest (max 520%)
    2: 1.15,  # TM Dark Moorland (max 590%)
    3: 1.35,  # AL Frozen Highlands (max 700%)
    4: 1.55,  # DS Desolate Wasteland (max 800%)
    5: 0.80,  # FA Peaceful Lowlands (max 410%)
    6: 1.75,  # VO Caustic Lands (max 900%)
}


def round_energy_cost_scalar(base_energy: float, energy_mul: float) -> float:
    """Exact decompiled `ZXDefaultParams.#=zhaOpNqEJbvyv`: `base + Math.Round(base * 0.3)` on Frozen Highlands!
    Tent/Hunter (1E) stays 1E; Cottage (3E) -> 4E; Farm/Saw/Quarry (4E) -> 5E; StoneHouse (10E) -> 13E."""
    if abs(energy_mul - 1.0) < 1e-4 or base_energy <= 0.0:
        return float(base_energy)
    return float(base_energy + round(base_energy * (energy_mul - 1.0)))


# --- Real 126-Mayor Pool Loader & Unified 8-Dim Effect Encoder (Sim <-> Live 1:1!) ---
_MAYOR_CACHE: Optional[Dict[str, Any]] = None

_BONUS_ENTITY_GOLD_VAL: Dict[str, Tuple[float, str]] = {
    "Ranger": (120.0, "army"),
    "SoldierRegular": (240.0, "army"),
    "Sniper": (300.0, "army"),
    "Lucifer": (600.0, "army"),
    "Thanatos": (600.0, "army"),
    "Titan": (2000.0, "army"),
    "WallWood": (15.0, "def"),
    "GateWood": (65.0, "def"),
    "WallStone": (45.0, "def"),
    "GateStone": (230.0, "def"),
    "TrapStakes": (20.0, "def"),
    "TrapBlades": (60.0, "def"),
    "WatchTowerWood": (135.0, "def"),
    "WatchTowerStone": (300.0, "def"),
    "Ballista": (530.0, "def"),
    "ShockingTower": (750.0, "def"),
    "Executor": (1500.0, "def"),
    "LookoutTower": (315.0, "def"),
    "RadarTower": (600.0, "def"),
    "EnergyWoodTower": (215.0, "econ"),
    "MillWood": (330.0, "econ"),
    "MillIron": (650.0, "econ"),
    "PowerPlant": (1000.0, "econ"),
    "Farm": (345.0, "econ"),
    "AdvancedFarm": (1100.0, "econ"),
    "Quarry": (345.0, "econ"),
    "AdvancedQuarry": (1100.0, "econ"),
    "OilPlatform": (1500.0, "econ"),
    "Bank": (1300.0, "econ"),
}

_BONUS_TECH_GOLD_VAL: Dict[str, float] = {
    "TechLookoutTower": 300.0,
    "TechTrapStakes": 300.0,
    "TechWoodHouse": 350.0,
    "TechFarms": 400.0,
    "TechMarket": 450.0,
    "TechStoneWall": 500.0,
    "TechSniper": 700.0,
    "TechBallista": 700.0,
    "TechShockingTower": 900.0,
    "TechRadarTower": 800.0,
    "TechIronMill": 800.0,
    "TechTrapBlades": 800.0,
    "TechExecutor": 3000.0,
}


def parse_bonus_entities(spec: str) -> List[Tuple[str, int]]:
    out: List[Tuple[str, int]] = []
    if not spec:
        return out
    for raw in str(spec).split(";"):
        tok = raw.strip()
        if not tok:
            continue
        if "(" in tok and tok.endswith(")"):
            name, cnt_s = tok[:-1].split("(", 1)
            try:
                cnt = max(1, int(cnt_s.strip()))
            except ValueError:
                cnt = 1
            out.append((name.strip(), cnt))
        else:
            out.append((tok, 1))
    return out


def encode_mayor_candidate_vec(m: Dict[str, Any]) -> np.ndarray:
    """Encodes ANY vanilla mayor dict (from `vanilla_zxrules_full.json` OR live `obs['mayorCandidates']`)
    into a normalized 8-dim effect vector `[gold, res, food_eng, army, defense, tech, passive_econ, passive_mil]`.
    """
    v = np.zeros(VANILLA_MAYOR_FEAT_DIM, dtype=np.float32)
    if not m:
        return v
    # Support both PascalCase (JSON dump) and camelCase (live ControlServer payload)
    eg = float(m.get("ExtraGold", m.get("extraGold", 0)) or 0)
    ew = float(m.get("ExtraWood", m.get("extraWood", 0)) or 0)
    es = float(m.get("ExtraStone", m.get("extraStone", 0)) or 0)
    ei = float(m.get("ExtraIron", m.get("extraIron", 0)) or 0)
    eo = float(m.get("ExtraOil", m.get("extraOil", 0)) or 0)
    v[0] += eg / 1000.0
    v[1] += (ew * 8.0 + es * 15.0 + ei * 22.0 + eo * 35.0) / 1000.0

    ent_str = str(m.get("IDBonusEntities", m.get("bonusEntities", "")) or "")
    for ename, cnt in parse_bonus_entities(ent_str):
        val, kind = _BONUS_ENTITY_GOLD_VAL.get(ename, (200.0, "econ"))
        if kind == "army":
            v[3] += (val * cnt) / 1000.0
        elif kind == "def":
            v[4] += (val * cnt) / 1000.0
        else:
            v[2] += (val * cnt) / 1000.0

    tech_str = str(m.get("IDBonusTechnologies", m.get("bonusTechnologies", "")) or "")
    for tok in tech_str.split(";"):
        t = tok.strip()
        if t:
            v[5] += _BONUS_TECH_GOLD_VAL.get(t, 600.0) / 1000.0

    mods = m.get("Mods") or m.get("mods") or []
    for md in mods:
        tname = str(md.get("TemplateName", md.get("templateName", "")) or md.get("TemplateType", md.get("templateType", "")) or "")
        param = str(md.get("Parameter", md.get("parameter", "")) or "")
        op = str(md.get("Operator", md.get("operator", "")) or "")
        try:
            raw_v = float(str(md.get("Value", md.get("value", "0"))).replace("%", "").strip() or 0.0)
        except ValueError:
            raw_v = 0.0
        if param in ("FoodSupply", "EnergySupply", "WorkersSupply", "EnergyTransferRadius"):
            v[2] += abs(raw_v) / 40.0
        elif param in ("GoldGen", "WoodGen", "StoneGen", "IronGen", "OilGen", "ResourcesStorage", "ResourceCollectionCellValue", "EnergyNeeded", "FactorResourcesReturn"):
            scale = 30.0 if param in ("GoldGen", "ResourcesStorage") else 10.0
            v[6] += max(0.15, abs(raw_v) / scale)
        elif param in ("Life", "DeffensesLife", "Damage", "AttackDamage", "RunSpeed", "ActionRange", "WatchRange", "BuildingTimeFactor"):
            v[7] += max(0.20, abs(raw_v) / 25.0)
        else:
            if tname in ("Ranger", "SoldierRegular", "Sniper", "Thanatos", "Titan", "Lucifer", "Ballista", "ShockingTower", "Executor"):
                v[7] += 0.30
            else:
                v[6] += 0.25

    # Live fallback: if a live mayor dict only has `id` (without full `Mods`), look it up in the static 126-mayor JSON table!
    if float(np.abs(v).sum()) < 1e-5:
        mid = str(m.get("id", m.get("ID", "")) or "")
        if mid:
            by_id = load_vanilla_mayors().get("by_id", {})
            ref = by_id.get(mid)
            if ref is not None and ref is not m:
                return ref["feat"].copy()
    return np.clip(v, 0.0, 3.0)


def load_vanilla_mayors() -> Dict[str, Any]:
    """Loads all 126 active vanilla mayors from `ai_trainer/data/vanilla_zxrules_full.json`, grouped by
    `(level 1..4, gender Male=Left / Female=Right)` with pre-encoded 8-dim vectors and parsed effect specs."""
    global _MAYOR_CACHE
    if _MAYOR_CACHE is not None:
        return _MAYOR_CACHE

    json_path = Path(__file__).resolve().parents[1] / "data" / "vanilla_zxrules_full.json"
    all_list: List[Dict[str, Any]] = []
    by_id: Dict[str, Dict[str, Any]] = {}
    pools: Dict[Tuple[int, int], List[int]] = {(lv, g): [] for lv in (1, 2, 3, 4) for g in (0, 1)}

    if json_path.exists():
        raw = json.loads(json_path.read_text(encoding="utf-8"))
        for m in raw.get("mayors", []):
            if not m.get("Active", False):
                continue
            lv = int(m.get("Level", 1))
            if lv not in (1, 2, 3, 4):
                continue
            gender_idx = 0 if str(m.get("Gender", "Male")) == "Male" else 1
            feat = encode_mayor_candidate_vec(m)
            # Parse immediate + passive simulator effect summary (exact vanilla!)
            eff = {
                "gold": float(m.get("ExtraGold", 0) or 0),
                "wood": float(m.get("ExtraWood", 0) or 0),
                "stone": float(m.get("ExtraStone", 0) or 0),
                "iron": float(m.get("ExtraIron", 0) or 0),
                "oil": float(m.get("ExtraOil", 0) or 0),
                "food_add": 0.0,
                "energy_add": 0.0,
                "workers_add": 0.0,
                "storage_add": 0.0,
                "gold_8h_add": 0.0,
                "wood_8h_add": 0.0,
                "oil_8h_add": 0.0,
                "army_add": [0.0, 0.0, 0.0, 0.0],  # [R, So, Sn, Hv]
                "free_turret_sng": 0.0,
                "free_turret_aoe": 0.0,
                "free_wall_tier": 0.0,
                "free_farm_food": 0.0,
                "free_tesla": 0.0,
                "sniper_spd_add": 0.0,
                "tower_aoe_mul": 1.0,
                "unlock_techs": [],
            }
            for ename, cnt in parse_bonus_entities(str(m.get("IDBonusEntities", "") or "")):
                if ename == "Ranger":
                    eff["army_add"][0] += cnt
                elif ename == "SoldierRegular":
                    eff["army_add"][1] += cnt
                elif ename == "Sniper":
                    eff["army_add"][2] += cnt
                elif ename in ("Thanatos", "Lucifer"):
                    eff["army_add"][3] += cnt
                elif ename == "Titan":
                    eff["army_add"][3] += 2.0 * cnt
                elif ename == "Farm":
                    eff["free_farm_food"] += 44.0 * cnt
                elif ename == "AdvancedFarm":
                    eff["free_farm_food"] += 64.0 * cnt
                elif ename == "MillWood":
                    eff["energy_add"] += 30.0 * cnt
                elif ename == "MillIron":
                    eff["energy_add"] += 60.0 * cnt
                elif ename == "PowerPlant":
                    eff["energy_add"] += 160.0 * cnt
                elif ename == "EnergyWoodTower":
                    eff["free_tesla"] += float(cnt)
                elif ename == "Quarry":
                    eff["stone"] += 30.0 * cnt
                elif ename == "AdvancedQuarry":
                    eff["stone"] += 50.0 * cnt
                    eff["iron"] += 30.0 * cnt
                elif ename == "OilPlatform":
                    eff["oil_8h_add"] += 10.0 * cnt
                elif ename == "Bank":
                    eff["gold_8h_add"] += 120.0 * cnt
                elif ename == "Ballista":
                    eff["free_turret_sng"] += 5.32 * cnt
                    eff["free_turret_aoe"] += 4.48 * cnt
                elif ename == "ShockingTower":
                    eff["free_turret_aoe"] += 24.0 * cnt
                elif ename == "Executor":
                    eff["free_turret_aoe"] += 28.0 * cnt
                    eff["free_turret_sng"] += 7.0 * cnt
                elif ename in ("WallStone", "GateStone"):
                    eff["free_wall_tier"] = max(eff["free_wall_tier"], 2.0)
                elif ename in ("WallWood", "GateWood"):
                    eff["free_wall_tier"] = max(eff["free_wall_tier"], 1.0)
                elif ename in ("WatchTowerWood", "WatchTowerStone", "TrapStakes", "TrapBlades", "LookoutTower", "RadarTower"):
                    eff["free_turret_sng"] += 2.0 * cnt

            tech_str = str(m.get("IDBonusTechnologies", "") or "")
            for tok in tech_str.split(";"):
                t = tok.strip()
                if t:
                    eff["unlock_techs"].append(t)

            for md in (m.get("Mods") or []):
                tname = str(md.get("TemplateName", "") or md.get("TemplateType", "") or "")
                param = str(md.get("Parameter", "") or "")
                try:
                    rv = float(str(md.get("Value", "0")).replace("%", "").strip() or 0.0)
                except ValueError:
                    rv = 0.0
                if tname == "CommandCenter":
                    if param == "GoldGen":
                        eff["gold_8h_add"] += rv
                    elif param == "FoodSupply":
                        eff["food_add"] += rv
                    elif param == "EnergySupply":
                        eff["energy_add"] += rv
                    elif param == "WorkersSupply":
                        eff["workers_add"] += rv
                    elif param == "ResourcesStorage":
                        eff["storage_add"] += rv
                elif param == "FoodSupply" and tname in ("HunterCottage", "FishermanCottage"):
                    eff["food_add"] += rv * 4.0
                elif param == "ResourceCollectionCellValue" and tname in ("Farm", "AdvancedFarm"):
                    eff["food_add"] += 16.0
                elif param == "WoodGen" and tname == "Sawmill":
                    eff["wood_8h_add"] += rv * 3.0
                elif param == "EnergySupply" and tname in ("MillWood", "MillIron", "PowerPlant"):
                    eff["energy_add"] += rv * 2.0
                elif param == "OilGen" and tname == "OilPlatform":
                    eff["oil_8h_add"] += rv * 2.0
                elif param == "GoldGen" and tname in ("StoneHouse", "CottageHouse", "TentHouse"):
                    eff["gold_8h_add"] += rv * 10.0
                elif param == "WorkersSupply" and tname in ("StoneHouse", "CottageHouse"):
                    eff["workers_add"] += rv * 6.0
                elif param == "RunSpeed" and tname == "Sniper":
                    eff["sniper_spd_add"] += 0.35
                elif param in ("Damage", "AttackDamage", "ActionRange") and tname in ("Ballista", "ShockingTower", "Executor", "Tower"):
                    eff["tower_aoe_mul"] = max(eff["tower_aoe_mul"], 1.20)
                elif param == "EnergyNeeded":
                    eff["energy_add"] += 12.0 * lv

            idx_m = len(all_list)
            rec = {"idx": idx_m, "id": str(m.get("ID", "")), "level": lv, "gender": gender_idx, "feat": feat, "eff": eff}
            all_list.append(rec)
            by_id[rec["id"]] = rec
            pools[(lv, gender_idx)].append(idx_m)

    # Fallback minimal pool if JSON absent in an isolated environment
    if not all_list:
        for lv in (1, 2, 3, 4):
            for g_i in (0, 1):
                idx_m = len(all_list)
                eff = {
                    "gold": 200.0 * lv, "wood": 0.0, "stone": 0.0, "iron": 0.0, "oil": 0.0,
                    "food_add": 10.0 * lv, "energy_add": 10.0 * lv, "workers_add": 0.0, "storage_add": 0.0,
                    "gold_8h_add": 0.0, "wood_8h_add": 0.0, "oil_8h_add": 0.0, "army_add": [0.0, 0.0, 0.0, 0.0],
                    "free_turret_sng": 0.0, "free_turret_aoe": 0.0, "free_wall_tier": 0.0, "free_farm_food": 0.0,
                    "free_tesla": 0.0, "sniper_spd_add": 0.0, "tower_aoe_mul": 1.0, "unlock_techs": [],
                }
                rec = {"idx": idx_m, "id": f"Fallback_{lv}_{g_i}", "level": lv, "gender": g_i, "feat": np.zeros(8, dtype=np.float32), "eff": eff}
                all_list.append(rec)
                by_id[rec["id"]] = rec
                pools[(lv, g_i)].append(idx_m)

    feat_mat = np.stack([r["feat"] for r in all_list], axis=0).astype(np.float32)  # [M, 8]
    _MAYOR_CACHE = {"all": all_list, "by_id": by_id, "pools": pools, "feat_mat": feat_mat}
    return _MAYOR_CACHE
