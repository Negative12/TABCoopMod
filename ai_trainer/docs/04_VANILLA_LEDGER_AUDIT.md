# Vanilla Economy Ledger Audit

## Run 18 Golden-Trace Differential Check (D00H00–D03H15, 7 Economy Ticks)

- **Exact Vanilla (`200G / 11.2h`, `BT={'tent': 8.0, 'tesla': 11.2, 'food': 11.2}`, upkeep on completion)**: max |ΔGold| = **`0`**, max |ΔWorkers| = **`0`**
- **Current Surrogate (`200G / 11.2h`, `BT={'tent': 8.0, 'tesla': 11.2, 'food': 11.2}`, upkeep on completion)**: max |ΔGold| = **`0`**, max |ΔWorkers| = **`0`**
- **Legacy `v9` Surrogate (`400G / 8.0h`, `BT=5/6/5h`, upkeep on place)**: max |ΔGold| = **`1900`**, max |ΔWorkers| = **`6`**

| Time | Live G | Exact G (Δ) | v10_s1 G (Δ) | Legacy v9 G (Δ) | Live Wk | Exact Wk (Δ) | v10_s1 Wk (Δ) |
|---|---:|---:|---:|---:|---:|---:|---:|
| D00H00 | 100 | 100 (+0) | 100 (+0) | 100 (+0) | 5 | 5 (+0) | 5 (+0) |
| D00H12 | 227 | 227 (+0) | 227 (+0) | 427 (+200) | 11 | 11 (+0) | 11 (+0) |
| D01H00 | 244 | 244 (+0) | 244 (+0) | 1053 (+809) | 10 | 10 (+0) | 10 (+0) |
| D01H10 | 227 | 227 (+0) | 227 (+0) | 1240 (+1013) | 9 | 9 (+0) | 9 (+0) |
| D01H12 | 147 | 147 (+0) | 147 (+0) | 1160 (+1013) | 11 | 11 (+0) | 11 (+0) |
| D01H22 | 284 | 284 (+0) | 284 (+0) | 1493 (+1209) | 11 | 11 (+0) | 11 (+0) |
| D02H08 | 261 | 261 (+0) | 261 (+0) | 2000 (+1739) | 17 | 17 (+0) | 17 (+0) |
| D02H09 | 181 | 181 (+0) | 181 (+0) | 1920 (+1739) | 23 | 23 (+0) | 23 (+0) |
| D02H20 | 280 | 280 (+0) | 280 (+0) | 2000 (+1720) | 23 | 23 (+0) | 23 (+0) |
| D03H08 | 287 | 287 (+0) | 287 (+0) | 2000 (+1713) | 35 | 35 (+0) | 35 (+0) |
| D03H11 | 207 | 207 (+0) | 207 (+0) | 1920 (+1713) | 41 | 41 (+0) | 41 (+0) |
| D03H15 | 117 | 117 (+0) | 117 (+0) | 1830 (+1713) | 41 | 41 (+0) | 41 (+0) |

## Live `ai_dump_rules` Comparison

Rules file: `vanilla_zxrules_full.json` — entities=67, has_params=True, techs=35, upgrades=7, themes=6, mayors=127

### 1. Entity Costs & Parameters Diff

| Entity | Field | Vanilla (Live) | Surrogate | Delta / Note |
|---|---|---:|---:|---|

### 2. Full Live Entity Snapshot (Upkeep / BuildTime / Storage / Score)

| Entity | Cost (G/W/S/I/O/F/Wk/E) | Gen (G/W/S/I/O) | Sup (Col/Wk/F/E/Stor) | BT (s / h) | GenIntMul | Score |
|---|---|---|---|---|---:|---:|
| `CommandCenter` | 2000/50/50/0/0/0/0/0 | 200/0/0/0/0 | 10/10/20/30/50 | 28s / 11.20h | 1 | 0 |
| `TentHouse` | 30/0/0/0/0/4/0/1 | 8/0/0/0/0 | 4/2/0/0/0 | 20s / 8.00h | 0 | 0 |
| `CottageHouse` | 120/12/0/0/0/8/0/3 | 18/0/0/0/0 | 8/4/0/0/0 | 34s / 13.60h | 0 | 0 |
| `StoneHouse` | 300/5/10/0/0/16/0/10 | 40/0/0/0/0 | 16/8/0/0/0 | 45s / 18.00h | 0 | 0 |
| `EnergyWoodTower` | 200/10/0/0/0/0/1/0 | -4/0/0/0/0 | 0/0/0/0/0 | 28s / 11.20h | 0 | 0 |
| `MillWood` | 300/20/0/0/0/0/4/0 | -6/0/0/0/0 | 0/0/0/30/0 | 36s / 14.40h | 0 | 0 |
| `MillIron` | 800/0/0/20/0/0/6/0 | -30/0/0/0/0 | 0/0/0/60/0 | 42s / 16.80h | 0 | 0 |
| `PowerPlant` | 800/50/30/0/0/0/8/0 | -40/-10/0/0/0 | 0/0/0/160/0 | 56s / 22.40h | 1 | 0 |
| `HunterCottage` | 80/0/0/0/0/0/0/1 | -2/0/0/0/0 | 2/0/0/0/0 | 28s / 11.20h | 0 | 0 |
| `FishermanCottage` | 80/0/0/0/0/0/0/1 | -2/0/0/0/0 | 2/0/0/0/0 | 28s / 11.20h | 0 | 0 |
| `Farm` | 300/30/0/0/0/0/0/4 | -20/0/0/0/0 | 12/0/0/0/0 | 42s / 16.80h | 0 | 0 |
| `AdvancedFarm` | 1200/30/20/20/20/0/0/30 | -50/0/0/0/0 | 24/0/0/0/0 | 56s / 22.40h | 0 | 0 |
| `Sawmill` | 300/0/0/0/0/0/4/4 | -4/0/0/0/0 | 0/0/0/0/0 | 36s / 14.40h | 1 | 0 |
| `Quarry` | 300/30/0/0/0/0/4/4 | -6/0/0/0/0 | 0/0/0/0/0 | 36s / 14.40h | 1 | 0 |
| `AdvancedQuarry` | 1200/30/0/20/20/0/6/15 | -30/0/0/0/0 | 0/0/0/0/0 | 42s / 16.80h | 1 | 0 |
| `OilPlatform` | 1200/0/20/20/0/0/10/30 | -80/0/0/0/10 | 0/0/0/0/0 | 56s / 22.40h | 1 | 0 |
| `WareHouse` | 400/40/40/0/0/0/10/8 | -30/0/0/0/0 | 0/0/0/0/50 | 70s / 28.00h | 0 | 0 |
| `Market` | 400/30/40/0/0/0/8/8 | -30/0/0/0/0 | 0/0/0/0/0 | 56s / 22.40h | 0 | 0 |
| `Bank` | 1000/50/50/0/0/0/12/20 | 0/0/0/0/0 | 0/0/0/0/0 | 56s / 22.40h | 0 | 0 |
| `TheInn` | 2000/100/100/0/0/100/0/50 | 0/-30/0/0/0 | 0/100/0/0/0 | 84s / 33.60h | 0 | 0 |
| `WoodWorkshop` | 500/40/0/0/0/0/10/10 | -16/0/0/0/0 | 0/0/0/0/0 | 84s / 33.60h | 0 | 0 |
| `StoneWorkshop` | 1000/40/40/0/0/0/20/20 | -40/0/0/0/0 | 0/0/0/0/0 | 84s / 33.60h | 0 | 0 |
| `Foundry` | 3000/30/50/50/0/0/40/50 | -100/0/0/0/0 | 0/0/0/0/0 | 84s / 33.60h | 0 | 0 |
| `SoldiersCenter` | 450/20/20/0/0/0/8/6 | -14/0/0/0/0 | 0/0/0/0/0 | 56s / 22.40h | 0 | 0 |
| `AdvancedUnitCenter` | 3000/0/40/40/20/0/30/50 | -100/0/0/0/0 | 0/0/0/0/0 | 56s / 22.40h | 0 | 0 |
| `WallWood` | 10/3/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | 14s / 5.60h | 0 | 0 |
| `GateWood` | 50/10/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | 28s / 11.20h | 0 | 0 |
| `WallStone` | 30/0/3/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | 28s / 11.20h | 0 | 0 |
| `GateStone` | 200/3/6/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | 42s / 16.80h | 0 | 0 |
| `WatchTowerWood` | 120/10/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | 36s / 14.40h | 0 | 0 |
| `WatchTowerStone` | 450/10/10/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | 56s / 22.40h | 0 | 0 |
| `TrapStakes` | 30/3/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | 14s / 5.60h | 0 | 0 |
| `TrapBlades` | 100/0/0/3/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | 14s / 5.60h | 0 | 0 |
| `Ballista` | 500/20/0/0/0/0/3/3 | -15/0/0/0/0 | 0/0/0/0/0 | 42s / 16.80h | 0 | 0 |
| `ShockingTower` | 600/30/30/0/0/0/2/20 | -20/0/0/0/0 | 0/0/0/0/0 | 42s / 16.80h | 0 | 0 |
| `Executor` | 1200/0/0/20/10/0/5/10 | -50/0/0/0/0 | 0/0/0/0/0 | 42s / 16.80h | 0 | 0 |
| `MachineGun` | 320/0/0/10/0/0/0/1 | -2/0/0/0/0 | 0/0/0/0/0 | 28s / 11.20h | 0 | 0 |
| `LookoutTower` | 300/10/0/0/0/0/1/0 | 0/0/0/0/0 | 0/0/0/0/0 | 36s / 14.40h | 0 | 0 |
| `RadarTower` | 800/10/10/10/0/0/2/10 | -30/0/0/0/0 | 0/0/0/0/0 | 42s / 16.80h | 0 | 0 |
| `TheGreatTelescope` | 7000/100/100/150/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | 28s / 11.20h | 0 | 1000 |
| `TheAcademy` | 7000/200/200/100/0/0/50/50 | -120/0/0/0/0 | 0/0/0/0/0 | 84s / 33.60h | 0 | 1000 |
| `TheSpire` | 8000/0/150/200/100/0/60/0 | -100/0/0/0/0 | 0/0/0/800/0 | 84s / 33.60h | 0 | 1500 |
| `TheTransmutator` | 8000/0/100/200/200/0/50/100 | -120/-20/-20/-10/40 | 0/0/0/0/0 | 84s / 33.60h | 0 | 2000 |
| `TheCrystalPalace` | 6000/150/200/150/0/0/0/0 | -100/0/0/0/0 | 60/0/800/0/0 | 84s / 33.60h | 0 | 1500 |
| `TheVictorious` | 7000/0/100/200/100/0/50/50 | -120/0/0/0/-10 | 0/0/0/0/0 | 84s / 33.60h | 0 | 2000 |
| `Ranger` | 120/2/0/0/0/0/1/0 | -1/0/0/0/0 | 0/0/0/0/0 | 25s / 10.00h | 0 | 0 |
| `SoldierRegular` | 240/0/0/2/0/1/1/0 | -3/0/0/0/0 | 0/0/0/0/0 | 28s / 11.20h | 0 | 0 |
| `Sniper` | 300/2/0/2/0/1/1/0 | -5/0/0/0/0 | 0/0/0/0/0 | 31s / 12.40h | 0 | 0 |
| `Lucifer` | 600/0/0/0/15/2/1/0 | -12/0/0/0/-1 | 0/0/0/0/0 | 34s / 13.60h | 0 | 0 |
| `Thanatos` | 600/0/0/10/20/2/1/0 | -16/0/0/0/-1 | 0/0/0/0/0 | 36s / 14.40h | 0 | 0 |
| `Titan` | 2000/0/0/40/40/2/1/0 | -40/0/0/0/-2 | 0/0/0/0/0 | 42s / 16.80h | 0 | 0 |
| `ZombieWeakA` | 0/0/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | — | 0 | 0 |
| `ZombieWeakB` | 0/0/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | — | 0 | 0 |
| `ZombieWeakC` | 0/0/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | — | 0 | 0 |
| `ZombieWorkerA` | 0/0/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | — | 0 | 0 |
| `ZombieWorkerB` | 0/0/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | — | 0 | 0 |
| `ZombieMediumA` | 0/0/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | — | 0 | 0 |
| `ZombieMediumB` | 0/0/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | — | 0 | 0 |
| `ZombieDressedA` | 0/0/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | — | 0 | 0 |
| `ZombieStrongA` | 0/0/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | — | 0 | 0 |
| `ZombieVenom` | 0/0/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | — | 0 | 0 |
| `ZombieHarpy` | 0/0/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | — | 0 | 0 |
| `ZombieGiant` | 0/0/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | — | 0 | 0 |
| `ZombieMutant` | 0/0/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | — | 0 | 0 |
| `DoomBuildingSmall` | 0/0/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | — | 0 | 0 |
| `DoomBuildingMedium` | 0/0/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | — | 0 | 0 |
| `DoomBuildingLarge` | 0/0/0/0/0/0/0/0 | 0/0/0/0/0 | 0/0/0/0/0 | — | 0 | 0 |

### 3. Upgrade Delta Costs (`max(0, target - source)`)

| Upgrade | Vanilla (G/W/S/I/O/F/Wk/E) | Surrogate | Status |
|---|---|---|---|
| `TentHouse_to_CottageHouse` | 90/12/0/0/0/4/0/2 | 90/12/0/0/0/4/0/2 | OK |
| `CottageHouse_to_StoneHouse` | 180/0/10/0/0/8/0/7 | 180/0/10/0/0/8/0/7 | OK |
| `MillWood_to_MillIron` | 500/0/0/20/0/0/2/0 | *(not modeled)* | info |
| `Farm_to_AdvancedFarm` | 900/0/20/20/20/0/0/26 | *(not modeled)* | info |
| `Quarry_to_AdvancedQuarry` | 900/0/0/20/20/0/2/11 | *(not modeled)* | info |
| `WallWood_to_WallStone` | 20/0/3/0/0/0/0/0 | *(not modeled)* | info |
| `GateWood_to_GateStone` | 150/0/6/0/0/0/0/0 | *(not modeled)* | info |

### 4. Research Technologies (`ZX.Commands.Tech*`)

| Tech | GoldCost (Live) | Surrogate | BT (s / h) | Status |
|---|---:|---:|---|---|
| `TechAdvancedFarm` | 1500 | *(optional/bundled)* | 28s / 11.20h | info |
| `TechAdvancedQuarry` | 1500 | *(optional/bundled)* | 28s / 11.20h | info |
| `TechAdvancedUnitCenter` | 2000 | *(optional/bundled)* | 28s / 11.20h | info |
| `TechBallista` | 700 | 700 | 28s / 11.20h | OK |
| `TechBank` | 800 | 800 | 28s / 11.20h | OK |
| `TechExecutor` | 3000 | 3000 | 28s / 11.20h | OK |
| `TechFarms` | 400 | 400 | 28s / 11.20h | OK |
| `TechFoundry` | 1000 | 1000 | 28s / 11.20h | OK |
| `TechIronMill` | 1400 | *(optional/bundled)* | 28s / 11.20h | info |
| `TechLookoutTower` | 300 | 300 | 28s / 11.20h | OK |
| `TechMachineGun` | 800 | *(optional/bundled)* | 28s / 11.20h | info |
| `TechMarket` | 450 | 450 | 28s / 11.20h | OK |
| `TechOilPlatform` | 1200 | 1200 | 28s / 11.20h | OK |
| `TechPowerPlant` | 800 | 800 | 28s / 11.20h | OK |
| `TechRadarTower` | 1000 | *(optional/bundled)* | 28s / 11.20h | info |
| `TechShockingTower` | 900 | 900 | 28s / 11.20h | OK |
| `TechSniper` | 700 | 700 | 28s / 11.20h | OK |
| `TechStoneHouse` | 600 | 600 | 28s / 11.20h | OK |
| `TechStoneWall` | 500 | *(optional/bundled)* | 28s / 11.20h | info |
| `TechStoneWorkshop` | 500 | 500 | 28s / 11.20h | OK |
| `TechThanatos` | 2000 | *(optional/bundled)* | 28s / 11.20h | info |
| `TechTheCrystalPalace` | 6000 | *(optional/bundled)* | 56s / 22.40h | info |
| `TechTheElectricSpire` | 8000 | *(optional/bundled)* | 56s / 22.40h | info |
| `TechTheGreatTelescope` | 7000 | *(optional/bundled)* | 56s / 22.40h | info |
| `TechTheInn` | 1000 | *(optional/bundled)* | 42s / 16.80h | info |
| `TechTheSoldierAcademy` | 7000 | *(optional/bundled)* | 56s / 22.40h | info |
| `TechTheTransmutator` | 8000 | *(optional/bundled)* | 56s / 22.40h | info |
| `TechTheVictorious` | 7000 | *(optional/bundled)* | 56s / 22.40h | info |
| `TechTitan` | 6000 | *(optional/bundled)* | 28s / 11.20h | info |
| `TechTrapBlades` | 900 | *(optional/bundled)* | 28s / 11.20h | info |
| `TechTrapStakes` | 300 | *(optional/bundled)* | 28s / 11.20h | info |
| `TechWareHouse` | 400 | 400 | 28s / 11.20h | OK |
| `TechWatchTowerStone` | 500 | *(optional/bundled)* | 28s / 11.20h | info |
| `TechWatchTowerWood` | 250 | *(optional/bundled)* | 28s / 11.20h | info |
| `TechWoodHouse` | 350 | 350 | 28s / 11.20h | OK |
| `TechAdvancedUnitCenter+TechThanatos` | 4000 | 4000 | 56s / 22.4h | OK |

### 5. Map Themes (`ZXMapTheme` vs `map_schema.VANILLA_THEMES`)

| Theme | ScoreFactor | EnergyMul | NoiseMul | UnitSpdMul | Status | Live Mods |
|---|---:|---:|---:|---:|---|---|
| `AL` | 1.35 / 1.35 | 1.30 / 1.30 | 0.50 / 0.50 | 0.80 / 0.80 | OK | Building.EnergyNeeded*1,3, Zombie.ActivityAwarenessFactor*0,5, Unit.RunSpeed*0,8 |
| `BR` | 1.00 / 1.00 | 1.00 / 1.00 | 1.00 / 1.00 | 1.00 / 1.00 | OK | None |
| `DS` | 1.55 / 1.55 | 1.00 / 1.00 | 1.30 / 1.30 | 1.00 / 1.00 | OK | Zombie.ActivityAwarenessFactor*1,3, ZXEntity.WatchRange*1,1 |
| `FA` | 0.80 / 0.80 | 1.00 / 1.00 | 1.00 / 1.00 | 1.00 / 1.00 | OK | None |
| `TM` | 1.15 / 1.15 | 1.00 / 1.00 | 1.00 / 1.00 | 1.00 / 1.00 | OK | None |
| `VO` | 1.75 / 1.75 | 1.00 / 1.00 | 1.00 / 1.00 | 1.00 / 1.00 | OK | None |

### 5b. Tactical Micro & Placement Geometry Parity (`micro_sandbox.py` / `placement_sandbox.py`)

| Subsystem / Entity | Check | Vanilla (Live) | Simulator | Status |
|---|---|---:|---:|---|
| `micro.Ranger` | `HP` | 60 | 60 | OK |
| `micro.Ranger` | `Armor` | 0.05 | 0.05 | OK |
| `micro.Ranger` | `RunSpeed` | 4 | 4 | OK |
| `micro.Ranger` | `Range` | 6 | 6 | OK |
| `micro.Ranger` | `Damage` | 10 | 10 | OK |
| `micro.Ranger` | `Cycle(s)` | 1 | 1 | OK |
| `micro.Ranger` | `Activity` | 1 | 1 | OK |
| `micro.Ranger` | `EffectRadius` | 0 | 0 | OK |
| `micro.Ranger` | `WatchRange` | 8 | 8 | OK |
| `micro.Ranger` | `VenomDmgFactor` | 1 | 1 | OK |
| `micro.SoldierRegular` | `HP` | 120 | 120 | OK |
| `micro.SoldierRegular` | `Armor` | 0.4 | 0.4 | OK |
| `micro.SoldierRegular` | `RunSpeed` | 2.4 | 2.4 | OK |
| `micro.SoldierRegular` | `Range` | 5 | 5 | OK |
| `micro.SoldierRegular` | `Damage` | 16 | 16 | OK |
| `micro.SoldierRegular` | `Cycle(s)` | 0.5 | 0.5 | OK |
| `micro.SoldierRegular` | `Activity` | 3 | 3 | OK |
| `micro.SoldierRegular` | `EffectRadius` | 0 | 0 | OK |
| `micro.SoldierRegular` | `WatchRange` | 6 | 6 | OK |
| `micro.SoldierRegular` | `VenomDmgFactor` | 0.5 | 0.5 | OK |
| `micro.Sniper` | `HP` | 150 | 150 | OK |
| `micro.Sniper` | `Armor` | 0.05 | 0.05 | OK |
| `micro.Sniper` | `RunSpeed` | 1.8 | 1.8 | OK |
| `micro.Sniper` | `Range` | 8 | 8 | OK |
| `micro.Sniper` | `Damage` | 100 | 100 | OK |
| `micro.Sniper` | `Cycle(s)` | 2.2 | 2.2 | OK |
| `micro.Sniper` | `Activity` | 10 | 10 | OK |
| `micro.Sniper` | `EffectRadius` | 0 | 0 | OK |
| `micro.Sniper` | `WatchRange` | 9 | 9 | OK |
| `micro.Sniper` | `VenomDmgFactor` | 1 | 1 | OK |
| `micro.Thanatos` | `HP` | 250 | 250 | OK |
| `micro.Thanatos` | `Armor` | 0.25 | 0.25 | OK |
| `micro.Thanatos` | `RunSpeed` | 1.8 | 1.8 | OK |
| `micro.Thanatos` | `Range` | 10 | 10 | OK |
| `micro.Thanatos` | `Damage` | 70 | 70 | OK |
| `micro.Thanatos` | `Cycle(s)` | 3 | 3 | OK |
| `micro.Thanatos` | `Activity` | 500 | 500 | OK |
| `micro.Thanatos` | `EffectRadius` | 1.8 | 1.8 | OK |
| `micro.Thanatos` | `WatchRange` | 12 | 12 | OK |
| `micro.Thanatos` | `VenomDmgFactor` | 1 | 1 | OK |
| `micro.ZombieWeakA` | `HP` | 35 | 35 | OK |
| `micro.ZombieWeakA` | `RunSpeed` | 0.4 | 0.4 | OK |
| `micro.ZombieWeakA` | `DPS` | 6 | 6 | OK |
| `micro.ZombieWeakA` | `WatchRange` | 5 | 5 | OK |
| `micro.ZombieWeakA` | `ActivityAwareness` | 2 | 2 | OK |
| `micro.ZombieWeakA` | `EffectRadius` | 0 | 0 | OK |
| `micro.ZombieWeakA` | `Armor` | 0 | 0 | OK |
| `micro.ZombieMediumA` | `HP` | 45 | 45 | OK |
| `micro.ZombieMediumA` | `RunSpeed` | 1.75 | 1.75 | OK |
| `micro.ZombieMediumA` | `DPS` | 10 | 10 | OK |
| `micro.ZombieMediumA` | `WatchRange` | 6 | 6 | OK |
| `micro.ZombieMediumA` | `ActivityAwareness` | 3 | 3 | OK |
| `micro.ZombieMediumA` | `EffectRadius` | 0 | 0 | OK |
| `micro.ZombieMediumA` | `Armor` | 0.05 | 0.05 | OK |
| `micro.ZombieStrongA` | `HP` | 500 | 500 | OK |
| `micro.ZombieStrongA` | `RunSpeed` | 1.75 | 1.75 | OK |
| `micro.ZombieStrongA` | `DPS` | 40 | 40 | OK |
| `micro.ZombieStrongA` | `WatchRange` | 5 | 5 | OK |
| `micro.ZombieStrongA` | `ActivityAwareness` | 3 | 3 | OK |
| `micro.ZombieStrongA` | `EffectRadius` | 0 | 0 | OK |
| `micro.ZombieStrongA` | `Armor` | 0.15 | 0.15 | OK |
| `micro.ZombieVenom` | `HP` | 120 | 120 | OK |
| `micro.ZombieVenom` | `RunSpeed` | 1.75 | 1.75 | OK |
| `micro.ZombieVenom` | `DPS` | 15 | 15 | OK |
| `micro.ZombieVenom` | `WatchRange` | 8 | 8 | OK |
| `micro.ZombieVenom` | `ActivityAwareness` | 4 | 4 | OK |
| `micro.ZombieVenom` | `EffectRadius` | 0.75 | 0.75 | OK |
| `micro.ZombieVenom` | `Armor` | 0.1 | 0.1 | OK |
| `micro.ZombieVenom` | `ActionRange` | 4 | 4 | OK |
| `micro.ZombieHarpy` | `HP` | 120 | 120 | OK |
| `micro.ZombieHarpy` | `RunSpeed` | 5 | 5 | OK |
| `micro.ZombieHarpy` | `DPS` | 100 | 100 | OK |
| `micro.ZombieHarpy` | `WatchRange` | 9 | 9 | OK |
| `micro.ZombieHarpy` | `ActivityAwareness` | 8 | 8 | OK |
| `micro.ZombieHarpy` | `EffectRadius` | 0 | 0 | OK |
| `micro.ZombieHarpy` | `Armor` | 0.1 | 0.1 | OK |
| `placement` | `CC_ENERGY_R` | 11 | 11 | OK |
| `placement` | `TESLA_ENERGY_R` | 9 | 9 | OK |
| `placement` | `TOWER_RANGE_R` | 9 | 9 | OK |
| `placement` | `EXCL_RADII[B_TESLA]` | 6 | 6 | OK |
| `placement` | `EXCL_RADII[B_MILL]` | 6 | 6 | OK |
| `placement` | `EXCL_RADII[B_MARKET]` | 15 | 15 | OK |
| `placement` | `EXCL_RADII[B_BANK]` | 15 | 15 | OK |
| `placement` | `EXCL_RADII[B_WAREHOUSE]` | 15 | 15 | OK |

### 6. Mayors Summary by Tier (`ZXMayor`)

| Level | Active Count | Avg Gold | Avg Wood | Avg Stone | Avg Iron | Avg Oil | w/ Tech | w/ Entities | w/ Mods |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 40 | 40.0 | 1.9 | 1.6 | 0.2 | 0.0 | 7 | 12 | 14 |
| 2 | 33 | 90.9 | 3.6 | 2.4 | 1.2 | 0.0 | 2 | 14 | 13 |
| 3 | 27 | 0.0 | 1.1 | 6.7 | 4.1 | 2.6 | 4 | 12 | 7 |
| 4 | 26 | 0.0 | 0.0 | 0.0 | 7.7 | 3.8 | 0 | 10 | 14 |

- Run 18 picked `Mayor_002`: `{"ID": "Mayor_002", "Level": 1, "Active": true, "Custom": false, "ExtraGold": 0, "ExtraWood": 0, "ExtraStone": 0, "ExtraIron": 0, "ExtraOil": 0, "IDBonusEntities": "Ranger(2)"}`

### 7. Structural Mechanics Audit Status (v15 Exact Vanilla Calibration)

| # | Subsystem | Vanilla (`TheyAreBillions.exe v1.0.14.29`) | Simulator Status |
|---:|---|---|---|
| 1 | Economy tick & BuildTime | 28s = 11.2h tick, `BT/2.5h`, upkeep on completion | EXACT (Run 18 golden ΔG=0, ΔWk=0) |
| 2 | Market overflow sell (1 Mkt) | 1.0 / 2.0 / 4.0 / 8.0 G per unit | EXACT (`MARKET_SELL_RATES`) |
| 3 | Housing upgrade delta | `max(0, tgt - src)`: 90G/12W & 180G/0W/10S | EXACT (`UPG_*` constants) |
| 4 | Storage & Gold cap | CC=50 (2000G), WareHouse=+50 (+2000G) ONLY | EXACT (`CC_BASE_STORAGE`, `WAREHOUSE_STORAGE_ADD`) |
| 5 | WareHouse / Bank / Market aura | Local enhancer radius `CellArea.Enlarge(12)` (~13.5 half-width) | EXACT in `placement_sandbox.py`; inner-plaza effective mul (`1.14 / 1.22 / 0.84`) in macro |
| 6 | Facility unlock chain & Tech costs | WoodWk -> Market (450+400) -> StoneWk (500+1000) -> WareHouse (400+400) -> Bank (800+1000) -> TechFoundry (1000) -> Foundry (3000) | EXACT (`TechFoundry` split from `Foundry`!) |
| 7 | OilPlatform & LookoutTower tech prereqs | `TechOilPlatform=1200G` (Foundry); `TechLookoutTower=300G` (WoodWorkshop) | EXACT (charged on 1st build + gated on `facility_tier`) |
| 8 | Engineering Center (`AdvancedUnitCenter`) | 3000G/40S/40I/20O/30Wk/50E required + sequential queue | EXACT (`eng_center_count` & oil production train gate) |
| 9 | Wall HP & Armor (`CLife.cs`) | WallWood=400, WallStone=1000, BOTH `Armor=0.0` (no stone armor) | EXACT (2-cell focal 800/2000/4000 HP, fictional stone armor removed) |
| 10 | All 13 Zombies `RunSpeed` (`CMovable.cs`) | Weak 0.40, Worker/Med/Dressed/Chubby/Venom 1.75, Harpy 5.0, Giant 4.0, Mutant 6.0 | EXACT (`vanilla_zxrules.py`, `spatial_zombie_sim.py`, `micro_sandbox.py`) |
| 11 | Map Theme Mods (`ZXMapTheme.AllThemes`) | AL (`Energy*1.3, ActAw*0.5, UnitSpd*0.8`), DS (`ActAw*1.3, Watch*1.1`), BR/TM/FA/VO (`None`) | EXACT (`map_schema.py`, `surrogate_env.py`, `micro_sandbox.py`) |
| 12 | Unit combat cycles & Thanatos Rocket | Ranger 10@1.0s, Soldier 16@0.5s, Sniper 100@2.2s, Thanatos Rocket 70@3.0s/r=1.8/rng=10/act=500/Arm=0.25/VDF=1.0 | EXACT (`micro_sandbox.py`, `vanilla_zxrules.py`) |
| 13 | Noise hearing poll (`ZXBehaviour.cs` L1325) | Staggered 240 ticks (8.0s), `WatchRange*4` radius, `num3=floor(20*ActAw*theme)`, single-cell max | EXACT (`micro_sandbox.py` `NOISE_POLL_STEPS=32` + random phase) |
| 14 | Energy grid & SameBuildingMargin (`SysMiniMapUpdater`) | CC `ET+1=11`, Tesla `ET+1=9`, Tesla/Mill `SameBM+2=6`, Market/Bank/WH `SameBM+3=15` | EXACT (`placement_sandbox.py` & `run_live_ai_match.py`) |
| 15 | Live `Executor` resource check & Building `Life` | `Executor` 1200G/20I/10O/5Wk/10E; exact `Life` table | EXACT (`run_live_ai_match.py` & `live_neural_micro.py`) |
| 16 | Deliberate macro abstractions (documented) | 2D unit micro abstracted to regional/choke combat in macro; `ArmyFoodPenaltyCost` / 2-turn debt desertion approximated; Wonder split into 7x 1000G installments (7000G total) | Intentional for fast GPU macro rollouts; exact physics enforced in Stage B placement & Stage C micro + live engine |
