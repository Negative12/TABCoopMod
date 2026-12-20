"""Exact Vanilla They Are Billions (v1.0.14.29 ZXRules.dat) Economy, Construction, Unit & Score Constants.

100% verified against live `ai_dump_rules` mainMenu memory dump
(`ai_trainer/data/vanilla_zxrules_full.json`: 67 entities, 35 techs, 7 upgrades, 6 themes, 127 mayors)
and decompiled `ZX.Components.CResourceGenerator` / `ZX.Components.CBuildable` / `CLife` / `CMovable` / `ZXBehaviour`:
- 1 in-game day = 60.0 real seconds = 24 in-game hours (1800 ticks @ 30Hz)
- 1 in-game hour = 2.5 real seconds
- Economy settlement period = `GenerationIntervalMs = 28000ms` (28.0s = 11.2 in-game hours, ~2.143 ticks/day)
- Construction / training / research hours = `BuildingTime (seconds) / 2.5`
"""

from __future__ import annotations

# --- Command Center Initial Baseline ---
ECON_TICK_HOURS = 11.2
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

# --- Housing Chain (Total stats & exact `BuildingTime / 2.5` hours) ---
TENT_GOLD_COST = 30.0
TENT_WOOD_COST = 0.0
TENT_BUILD_HOURS = 8.0      # 20s / 2.5
TENT_COLONISTS = 4.0
TENT_WORKERS = 2.0
TENT_FOOD_NEED = 4.0
TENT_ENERGY_NEED = 1.0
TENT_GOLD_8H = 8.0

COTTAGE_GOLD_COST = 120.0
COTTAGE_WOOD_COST = 12.0
COTTAGE_BUILD_HOURS = 13.6  # 34s / 2.5
COTTAGE_COLONISTS = 8.0
COTTAGE_WORKERS = 4.0
COTTAGE_FOOD_NEED = 8.0
COTTAGE_ENERGY_NEED = 3.0
COTTAGE_GOLD_8H = 18.0

STONEHOUSE_GOLD_COST = 300.0
STONEHOUSE_WOOD_COST = 5.0
STONEHOUSE_STONE_COST = 10.0
STONEHOUSE_BUILD_HOURS = 18.0  # 45s / 2.5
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
TESLA_BUILD_HOURS = 11.2                  # 28s / 2.5
TESLA_GOLD_UPKEEP = 4.0

WALL_WOOD_LINE_COST = (110.0, 28.0)       # 6x WallWood (10G,3W) + 1x GateWood (50G,10W)
WALL_WOOD_BUILD_HOURS = 11.2              # GateWood 28s / 2.5 (WallWood 14s = 5.6h)
WALL_WOOD_HP = 400.0                      # Exact ZXRules WallWood Life=400, Armor=0.0
WALL_STONE_HP = 1000.0                    # Exact ZXRules WallStone Life=1000, Armor=0.0 (FireDamageFactor=0.5 only)
GATE_WOOD_HP = 600.0                      # Exact ZXRules GateWood Life=600, Armor=0.0
GATE_STONE_HP = 1500.0                    # Exact ZXRules GateStone Life=1500, Armor=0.0
WALL_ARMOR = 0.0                          # Exact ZXRules: both WallWood & WallStone have 0 physical armor

HUNTER_COST = (80.0, 0.0)                 # Hunter/Fisherman: 80G, 0 wkr, 1 eng, -2G/tick
HUNTER_BUILD_HOURS = 11.2                 # 28s / 2.5
HUNTER_GOLD_UPKEEP = 2.0

FARM_COST = (300.0, 30.0)                 # Farm: 300G, 30W, 0 wkr, 4 eng, -20G/tick
FARM_BUILD_HOURS = 16.8                   # 42s / 2.5
FARM_GOLD_UPKEEP = 20.0

SAWMILL_COST = (300.0, 0.0)               # Sawmill: 300G, 0W, 4 wkr, 4 eng, -4G/tick
SAWMILL_BUILD_HOURS = 14.4                # 36s / 2.5
SAWMILL_GOLD_UPKEEP = 4.0

QUARRY_STONE_COST = (300.0, 30.0)         # Quarry: 300G, 30W, 4 wkr, 4 eng, -6G/tick
QUARRY_IRON_COST = (300.0, 30.0)
QUARRY_BUILD_HOURS = 14.4                 # 36s / 2.5
QUARRY_GOLD_UPKEEP = 6.0

OIL_PLATFORM_COST = (1200.0, 20.0, 20.0)  # (G, S, I), 10 wkr, 30 eng, -80G/tick, +10 Oil/tick
OIL_PLATFORM_BUILD_HOURS = 22.4           # 56s / 2.5
OIL_PLATFORM_GOLD_UPKEEP = 80.0

MILL_COST = (300.0, 20.0)                 # MillWood: 300G, 20W, 4 wkr, 0 eng, -6G/tick, +30E
MILL_BUILD_HOURS = 14.4                   # 36s / 2.5
MILL_GOLD_UPKEEP = 6.0

POWERPLANT_COST = (800.0, 50.0, 30.0)     # (G, W, S), 8 wkr, -40G & -10W/tick, +160E (burns WOOD, not stone!)
POWERPLANT_BUILD_HOURS = 22.4             # 56s / 2.5
POWERPLANT_GOLD_UPKEEP = 40.0
POWERPLANT_WOOD_UPKEEP = 10.0

# --- Tech, Logistics, Military & Defense Facilities ---
# Tuple format: (gold, wood, stone, iron, oil, workers, energy, gold_upkeep, build_hours)
WOOD_WORKSHOP_SPEC = (500.0, 40.0, 0.0, 0.0, 0.0, 10.0, 10.0, 16.0, 33.6)     # 84s / 2.5
STONE_WORKSHOP_SPEC = (1000.0, 40.0, 40.0, 0.0, 0.0, 20.0, 20.0, 40.0, 33.6)  # 84s / 2.5
WAREHOUSE_SPEC = (400.0, 40.0, 40.0, 0.0, 0.0, 10.0, 8.0, 30.0, 28.0)         # 70s / 2.5, +50 storage (+2000G)
WAREHOUSE_STORAGE_ADD = 50.0
FOUNDRY_SPEC = (3000.0, 30.0, 50.0, 50.0, 0.0, 40.0, 50.0, 100.0, 33.6)       # 84s / 2.5
MARKET_SPEC = (400.0, 30.0, 40.0, 0.0, 0.0, 8.0, 8.0, 30.0, 22.4)             # 56s / 2.5
BANK_SPEC = (1000.0, 50.0, 50.0, 0.0, 0.0, 12.0, 20.0, 0.0, 22.4)             # 56s / 2.5, GoldGen = 0!
BARRACKS_SPEC = (450.0, 20.0, 20.0, 0.0, 0.0, 8.0, 6.0, 14.0, 22.4)           # 56s / 2.5
ENG_CENTER_SPEC = (3000.0, 0.0, 40.0, 40.0, 20.0, 30.0, 50.0, 100.0, 22.4)    # 56s / 2.5

LOOKOUT_SPEC = (300.0, 10.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 14.4)              # 36s / 2.5, GoldGen = 0!
BALLISTA_SPEC = (500.0, 20.0, 0.0, 0.0, 0.0, 3.0, 3.0, 15.0, 16.8)            # 42s / 2.5
SHOCK_SPEC = (600.0, 30.0, 30.0, 0.0, 0.0, 2.0, 20.0, 20.0, 16.8)             # 42s / 2.5
EXECUTOR_SPEC = (1200.0, 0.0, 0.0, 20.0, 10.0, 5.0, 10.0, 50.0, 16.8)         # 42s / 2.5

# Exact 1-Market overflow auto-sell rates (G per unit of Wood/Stone/Iron/Oil)
MARKET_SELL_RATES = (1.0, 2.0, 4.0, 8.0)

# Realistic central-plaza effective multipliers (~70-80% inner city coverage in planned Market∩Bank districts)
WAREHOUSE_EFF_RES_MUL = 1.14   # +20% inside WareHouse radius (~70% covered farms/mills/quarries)
BANK_EFF_GOLD_MUL = 1.22       # +30% inside Bank radius (~73% covered housing district)
MARKET_EFF_FOOD_MUL = 0.84     # -20% inside Market radius (~80% covered housing district)

# Authentic facility & infrastructure unlock research costs (`ZX.Commands.Tech*` from vanilla_zxrules_full.json)
TECH_LOOKOUT_TOWER_GOLD = 300.0
TECH_MARKET_GOLD = 450.0
TECH_WAREHOUSE_GOLD = 400.0
TECH_STONE_WORKSHOP_GOLD = 500.0
TECH_BANK_GOLD = 800.0
TECH_FOUNDRY_GOLD = 1000.0     # Exact ZXRules TechFoundry (paid as separate research step prior to 3000G Foundry)
TECH_OIL_PLATFORM_GOLD = 1200.0  # Exact ZXRules TechOilPlatform (paid on 1st OilPlatform)
GOLD_QUARRY_YIELD_8H = 48.0    # Vanilla Quarry on OBJ_GOLD vein (~4-5 gold tiles x 10-12G/tick)

# --- Research Durations & Exact Gold Costs (`ZX.Commands.Tech*`) ---
TECH_RESEARCH_HOURS = 11.2     # 28s / 2.5 for all regular techs
WONDER_RESEARCH_HOURS = 22.4   # 56s / 2.5 for all wonder techs
ECON_TECH_COSTS = (400.0, 350.0, 800.0, 600.0)  # TechFarms, TechWoodHouse, TechPowerPlant, TechStoneHouse
DEF_TECH_COSTS = (700.0, 900.0, 3000.0)         # TechBallista, TechShockingTower, TechExecutor
UNIT_TECH_COSTS = (700.0, 4000.0)               # TechSniper (700), TechAdvancedUnitCenter (2000) + TechThanatos (2000)

# --- Units (Exact Vanilla v1.0.14.29 ZXRules: Train Hours, Upkeep/tick, Speed, Combat) ---
UNIT_RANGER_TRAIN_H = 10.0     # 25s / 2.5
UNIT_SOLDIER_TRAIN_H = 11.2    # 28s / 2.5
UNIT_SNIPER_TRAIN_H = 12.4     # 31s / 2.5
UNIT_HEAVY_TRAIN_H = 14.4      # 36s / 2.5 (Thanatos; Titan is 42s = 16.8h)
UNIT_THANATOS_OIL_UPKEEP = 1.0

# Friendly Euclidean march speeds (cells per 2.5s game hour; CMovable RunSpeed * 2.5s * 0.88 pathing efficiency = * 2.20):
# Exact ZXRules RunSpeed: Ranger=4.00, SoldierRegular=2.40, Sniper=1.80, Thanatos=1.80
UNIT_SPEED_CELLS_PER_HOUR = (
    4.00 * 2.20,
    2.40 * 2.20,
    1.80 * 2.20,
    1.80 * 2.20,
)

# Exact Vanilla Enemy RunSpeeds (cells/second, verified against live `vanilla_zxrules_full.json` & `CMovable.cs`)
ENEMY_SPEED_WALKER = 0.40      # ZombieWeakA/B/C
ENEMY_SPEED_RUNNER = 1.75      # ZombieWorkerA/B, ZombieMediumA/B, ZombieDressedA
ENEMY_SPEED_CHUBBY = 1.75      # ZombieStrongA
ENEMY_SPEED_VENOM = 1.75       # ZombieVenom
ENEMY_SPEED_HARPY = 5.00       # ZombieHarpy
ENEMY_SPEED_GIANT = 4.00       # ZombieGiant
ENEMY_SPEED_MUTANT = 6.00      # ZombieMutant

# Derived from exact sustained `ZXBehaviour` attack cycles `(TimePreAction + TimeAction + TimePostAction)/1000` @ 1h=2.5s:
# Ranger (10@1.0s/12@0.5s), Soldier (16@0.5s/26@0.4s), Sniper (100@2.2s/110@1.1s), Thanatos Rocket (70@3.0s, r=1.8 AOE)
UNIT_FLOOD_BTK_PER_HOUR = (1.15, 2.65, 1.65, 14.00)   # [Ranger, Soldier, Sniper (overkill-capped), Thanatos AOE]
UNIT_ELITE_BTK_PER_HOUR = (0.38, 1.25, 1.95, 0.65)    # Thanatos Rocket = 23.3 single DPS vs Sniper 45.5->100 DPS!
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
