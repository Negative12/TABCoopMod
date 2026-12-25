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

HUNTER_COST = (80.0, 0.0)                 # Hunter/Fisherman: 80G, 0 wkr, 1 eng, -2G/tick
HUNTER_BUILD_HOURS = 28.0 / 3.5           # 8.0h
HUNTER_GOLD_UPKEEP = 2.0

FARM_COST = (300.0, 30.0)                 # Farm: 300G, 30W, 0 wkr, 4 eng, -20G/tick
FARM_BUILD_HOURS = 42.0 / 3.5             # 12.0h
FARM_GOLD_UPKEEP = 20.0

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
MARKET_SELL_RATES = (1.0, 2.0, 4.0, 8.0)

# Realistic central-plaza effective multipliers (~70-80% inner city coverage in planned Market∩Bank districts)
WAREHOUSE_EFF_RES_MUL = 1.14   # +20% inside WareHouse radius (~70% covered farms/mills/quarries)
BANK_EFF_GOLD_MUL = 1.22       # +30% inside Bank radius (~73% covered housing district)
MARKET_EFF_FOOD_MUL = 0.84     # -20% inside Market radius (~80% covered housing district)

# Authentic facility & infrastructure unlock research costs (`ZX.Commands.Tech*` from vanilla_zxrules_full.json)
TECH_LOOKOUT_TOWER_GOLD = 300.0
TECH_MARKET_GOLD = 450.0
TECH_WAREHOUSE_GOLD = 400.0    # Note: TechWareHouse is TechUnavailable in survival (WareHouse has CommandRequisite=None)
TECH_STONE_WORKSHOP_GOLD = 500.0
TECH_STONE_WALL_GOLD = 500.0   # Exact ZXRules TechStoneWall (bundled with TechShockingTower in DEF_TECH_COSTS[1], 16.0h total)
TECH_BANK_GOLD = 800.0
TECH_FOUNDRY_GOLD = 1000.0     # Exact ZXRules TechFoundry (paid as separate research step prior to 3000G Foundry)
TECH_OIL_PLATFORM_GOLD = 1200.0  # Exact ZXRules TechOilPlatform (paid on 1st OilPlatform)
GOLD_QUARRY_YIELD_8H = 48.0    # Vanilla Quarry on OBJ_GOLD vein (~4-5 gold tiles x 10-12G/tick)

# --- Research Durations & Exact Gold Costs (`ZX.Commands.Tech*`) ---
TECH_RESEARCH_HOURS = 8.0      # Exact 28s / 3.5 = 8.0h for all regular techs
WONDER_RESEARCH_HOURS = 16.0   # Exact 56s / 3.5 = 16.0h for all wonder techs
ECON_TECH_COSTS = (400.0, 350.0, 800.0, 600.0)  # TechFarms, TechWoodHouse, TechPowerPlant, TechStoneHouse
DEF_TECH_COSTS = (700.0, 900.0 + TECH_STONE_WALL_GOLD, 3000.0)  # TechBallista (700, 8h), TechShockingTower+TechStoneWall (1400, 16h), TechExecutor (3000, 8h)
UNIT_TECH_COSTS = (700.0, 2000.0, 2000.0)       # Unbundled: TechSniper (700, 8h), TechAdvancedUnitCenter (2000, 8h), TechThanatos (2000, 8h, req EngCenter!)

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

# Derived from exact sustained `ZXBehaviour` attack cycles `(TimePreAction + TimeAction + TimePostAction)/1000` @ 1h=3.5s (1.4x of 2.5s):
# Ranger (10@1.0s/12@0.5s), Soldier (16@0.5s/26@0.4s), Sniper (100@2.2s/110@1.1s), Thanatos Rocket (70@3.0s, r=1.8 AOE)
UNIT_FLOOD_BTK_PER_HOUR = (1.61, 3.71, 2.31, 19.60)   # [Ranger, Soldier, Sniper (overkill-capped), Thanatos AOE]
UNIT_ELITE_BTK_PER_HOUR = (0.53, 1.75, 2.73, 0.91)    # Thanatos Rocket = 23.3 single DPS vs Sniper 45.5->100 DPS!
# Exact physical effective HP = `Life / (1.0 - Armor)` (`CLife.#=zXdArBkQ=`)
UNIT_EFF_HP = (60.0 / 0.95, 120.0 / 0.60, 150.0 / 0.95, 250.0 / 0.75)  # (63.16, 200.0, 157.89, 333.33)
# Exact `VenomDamageFactor` (armor-ignoring `ZXDamageType.ZombieVenom`)
UNIT_VENOM_DMG_FACTOR = (1.00, 0.50, 1.00, 1.00)

# Exact Vanilla Mayor Colonist Thresholds (`30 -> 200 -> 600 -> 1200`)
VANILLA_MAYOR_THRESHOLDS = (30.0, 200.0, 600.0, 1200.0)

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
