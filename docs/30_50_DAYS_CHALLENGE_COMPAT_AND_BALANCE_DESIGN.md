# 30 — 50 日挑战（`1559552741`）联机兼容方案与机制/平衡性研究

> **整理日期**: 2026-12-13（增补：第 6~7 章 **通用随机规则地图三层自动兼容架构（L1~L3）**、**`ApplyRules` 全队共享策略** 与 **原版编辑器零侵入通信协议 `TABCoop Map Author SDK v1`**，并同步推进主工程落地开发）
> **参考基线**: `TABCoopMod` `v0.3.4`（`be5fed3`，编译 0 警告 0 错误，离线单测 `55/55` 通过，`GameBridge 0 missing (verified=491)`，Harmony `Classes OK=258`）
> **参考工坊包**: Steam 创意工坊 `1559552741`（《The 50 Days Challenge / 50日挑战》，本机实测目录 `D:\Program Files (x86)\Steam\steamapps\workshop\content\644930\1559552741`）
> **性质与状态**: **方案定稿与主工程实施推进中**（通用自定义关卡锁步引擎 + 50 日标杆配置 + Author SDK v1）
> **关联文档**: [`06_PROJECT_STATUS.md`](06_PROJECT_STATUS.md)、[`09_MULTIPLAYER_BALANCE_DESIGN.md`](09_MULTIPLAYER_BALANCE_DESIGN.md)、[`14_MULTI_FACTION_MODE_DESIGN_AND_ROADMAP.md`](14_MULTI_FACTION_MODE_DESIGN_AND_ROADMAP.md)、[`25_COOP_TECH_MOBILITY_AND_AOE_BALANCE_DESIGN.md`](25_COOP_TECH_MOBILITY_AND_AOE_BALANCE_DESIGN.md)、[`26_SWARM_ALGORITHMIC_OPT_AB_BENCHMARK.md`](26_SWARM_ALGORITHMIC_OPT_AB_BENCHMARK.md)、[`31_SWARM_PERF_OPTIMIZATION_AND_PROFILING_20261209.md`](其他研究记录/31_SWARM_PERF_OPTIMIZATION_AND_PROFILING_20261209.md)

---

## 第 1 章：研究目的、约束前提与调查方法

### 1.1 研究目标
1. 基于本机订阅的官方挑战包 `1559552741`（`CustomLevel.TABLevel`、`Strings.csv`）及 `TheyAreBillions.exe` (v1.0.14.29) / `DXVision.dll` / `ZXGame.dxprj` 反编译结果，完整还原 **50 日挑战** 与原生自定义关卡引擎（`ZXModFileCustomLevel`、`ZXLevelExtension`、`ZXLevelEvent`、`ZXScript`、`ZXAction_*`、`ZXWindow`）的运行期机制与精确数值。
2. 逐项审计 `TABCoopMod v0.3.4` 现有联机底座在 **执政官模式（Archon）** 与 **独立基地多阵营模式（Multi-Faction）** 下运行该挑战的兼容性，明确已就绪基建与阻塞级缺口。
3. 形成可落地的分阶段兼容方案（先执政官模式闭环，再可选扩展多阵营），并对 **50 日挑战本身的机制设计** 与 **联机化后是否需要平衡性适配** 给出定量分析。

### 1.2 绝对工程约束（源自 [`AGENTS.md`](../AGENTS.md)）
1. 绝不修改磁盘上的 `TheyAreBillions.exe` 或 `DXVision.dll` 字节（防 Eazfuscator 反篡改惩罚），仅使用运行时注入与 HarmonyX 内存补丁。
2. 跨程序集 `internal` 成员必须通过 `AccessTools` / 编译委托或 `MethodInfo.Invoke` 调用（防 Desktop CLR 4.6 运行时 `MethodAccessException`）。
3. 所有改变世界状态的操作必须经 `NetCommand` + 携带显式 `ExecutorEntityIds` / 明确目标参数在确定性逻辑上下文回放执行，禁止端侧直接写游戏状态或依赖本地 UI 状态。

---

## 第 2 章：50 日挑战（`1559552741`）底层实现与完整数值拆解

### 2.1 包结构与启动流程（反编译实锤）
`1559552741` 目录包含 `CustomLevel.TABLevel`（`1,090,002 B` 加密 ZIP，内部为 `Info.bin` `699,548 B` 与 `Data.bin` `4,532,686 B` `SharpSerializer` XML）及多语言表 `Strings.csv`（`22,606 B`，含 12 个本地化键）。

1. **静态元数据（`Info.bin` -> `ZX.ZXFileInfo` & `Data.bin` -> `ZX.ZXModFileCustomLevel`）**：
   - `Author = Numantian Games`，`Difficulty = VeryHard`（`200`），`InfectedPopulation = Medium`（`100`），`MapThemeType = None`（由玩家选图时下拉框指定）。
   - `Level.ID = 2163367970851403214`，`Level.NCells = 256`，`PlayableArea = 54;54;148;148`。
   - `Extension.ForceRandomGeneration = True`，`Extension.AllowMayors = True`（引擎类字段 `#=z65dK0oG5wrw2qkr3ONYv_8R1uq2v = true` 默认启用原版市长），`Extension.GoalSurviveLastSwarm = null`，`CustomCommandCenterCommand` 全为空。
2. **原生启动流程（`ZXSystemMainMenu` 自定义关卡入口）**：
   - 玩家选图并选定 `ZXMapTheme` 后，设置 `ZXGameState.GameMode = ZXGameModeType.CustomLevel`，构造 `ZXRandomLevelParams(seed, 256, themeType)` 并将 `FactorZombiePopulation` 置为 `InfectedPopulation / 100f = 1.0f`（即固定 100% `Medium` 难度野怪，不受所选生态的波次缩放；仅 `ScoreFactorFixed` 随 `200 * theme.ScoreFactor / 100f` 计算）。
   - 因 `ForceRandomGeneration == true`，引擎先调用原生生存随机图生成器 `#=zyl_NPjjlA7DRfVtsRJCX1kN4BxSr.#=zEzgd90E=(SurvivalModeParams)` 生成 `256×256` 随机地形、资源、游荡野怪、恶魔村与 4 条边界刷怪器（`N`/`S`/`E`/`W` 各 1 个 `CUnitGenerator`），随后**丢弃生存图自带的 `ZXLevelExtension`，把 50 日挑战预置的 `ZXLevelExtension` 重新挂回新图并接管新图的 `MapDrawer`**。
   - **重要差异**：原版生存生成器的 `levelEvent.#=z0XSLMcBEuHC4(pop, 100)` 与 `#=z6sbTOMQ=(duration)` **不会**作用在 50 日挑战自己的 9 个 `LevelEvents` 上，因此无论选哪种生态，50 日的周期尸潮与终波数量完全恒定。

### 2.2 全局脚本与 9 个 `ZXLevelEvent` 完整时间轴

`50days_Data.bin` 共配置 `ScriptOnGameStart`、`ScriptOnGameWon` 与 **9 个 `ZXLevelEvent`**（无复杂 `Condition_ZXCode` / `Source_ZXCode`）：

- **`ScriptOnGameStart`**：`ZXAction_ShowWindow`（`Header.jpg`、`@WelcomeTitle` / `@WelcomeText`，提示第 46 天终波与邻近聚居地援助）。
- **`ScriptOnGameWon`**：`ZXAction_ShowWindow`（`HeaderGameWon.jpg`、`@EndWonTitle` / `@EndWonText`）。
- **`ZXLevelEvent` 触发规则核实**：反编译 `ZXLevelEvent.ShouldTriggerNow`（`tab_custom_types2.cs:1256-1286`）与 `#=zrITPs$A=()`（`1879-1932`）确认：`Repeteable = RepeatTimeH > 0`，重复事件在 `NTimesTriggered >= MaxRepetitions` 时停止（即 **`MaxRepetitions = 4` 表示总共触发 4 次**），每次兵力规模倍率为 `1 + (NTimesTriggered - 1) * FactorUnitsNumberPerRepetition`。

| 索引 | 名称 | `ID` | 触发时间（小时 / 天） | 随机偏移 / 重复间隔 / 总次数 | 刷怪器与规模公式 / 脚本行为 |
| :---: | :--- | :---: | :--- | :--- | :--- |
| `[0]` | `Gift Low` | `1070522828` | `40h` (Day 1.67) | `±0h` / `+72h` / **4 次** (`40, 112, 184, 256h`) | `ZXAction_Random`（18 分支：17×实体二选一 + 1×资源四选一） |
| `[1]` | `Roaming Infected Weak` | **`2`** | `120h` (Day 5.0) | `±0h` / `+60h` / **5 次** (`5.0d ~ 15.0d`) | `N & S & E & W` 四边同刷；每边 `WeakA/B/C` 各 `1-2`，系数 `+0.1/次`（每次总计约 `12~34` 只） |
| `[2]` | `Swarm Easy` | **`2`** | `156h` (Day 6.5) | `+0~24h` / `+120h` / **4 次** (约 `7/12/17/22d`) | `N \| S \| E \| W` 单边，提前 `8h` 预警；每波 `MediumA/B` + `WorkerA/B` 各 `4-5` × `(1 + 3k)`，四波约 **`18 -> 72 -> 126 -> 180` 只** |
| `[3]` | `Gift Medium` | `583990627` | `384h` (Day 16.0) | `+0~24h` / `+96h` / **4 次** (约 `16/20/24/28d`) | `ZXAction_Random`（25 分支：24×实体二选一 + 1×资源五选一） |
| `[4]` | `Roaming Infected Medium` | `3` | `480h` (Day 20.0) | `+0~24h` / `+120h` / **5 次** (约 `20~40d`) | `N & S & E & W` 四边同刷；每边 `DressedA + MedA/B + WorkerA/B` 各 `1-2`，系数 `+0.5/次` |
| `[5]` | `Swarm Hard` | **`1`** | `600h` (Day 25.0) | `+0~24h` / `+84h` / **5 次** (约 `25.5/29/32.5/36/39.5d`) | `N \| S \| E \| W` 单边，提前 `8h` 预警；基数 `DressedA/MedA/B/WorkerB(20-25) + WorkerA(20-5) + StrongA(3-4)` × `(1 + 3.5k)`，五波均值约 **`104 -> 468 -> 832 -> 1196 -> 1560` 只** |
| `[6]` | `Gift High` | `493983537` | `840h` (Day 35.0) | `+0~24h` / `0` / **1 次** (约 `35~36d`) | `ZXAction_Random`（15 分支，全 6 座奇观两两组合二选一） |
| `[7]` | `Final Swarm` | **`1`** | `1104h` (Day 46.0) | `±0h` / `0` / **1 次** | `N & S & E & W` 四边齐发，提前 `24h`（Day 45）预警，`ShowAllMap=True`，`AllInfectedToCommandCenter=True`；每边 `600 DressedA + 1200 MedB + 600 WorkerA + 600 WorkerB + 60 Chubby + 60 Harpy + 60 Venom = 3,180`，四边合计 **`12,720` 只** |
| `[8]` | `Game Won` | **`1`** | `1200h` (Day 50.0) | `±0h` / `0` / **1 次** | `GameWon = True`（无 `GoalSurviveLastSwarm`，守满 50 天 `1200h` 即判胜） |

> **关键核查结论**：
> 1. `[5] Swarm Hard` 中作者手误写成了 `ZombieWorkerA (20 - 5)`（下限高于上限）。反编译 `DXVision.DXRandom.Next(int minValue, int maxValue)` 确认其内部首行会自动 `swap(minValue, maxValue)`，**不会抛 `ArgumentOutOfRangeException`**。
> 2. 整张地图所有脚本只使用了 **5 种 `ZXAction`** 节点：`ZXAction_Random`（3）、`ZXAction_ChooseOption`（58）、`ZXAction_GiveEnitiesAsBonus`（112）、`ZXAction_GiveResources`（9，均设 `ShowWindow=True, AddExcedingAsPickableResources=True`）、`ZXAction_ShowWindow`（2）。

### 2.3 完整援助奖励池拆解（`Gift Low` / `Gift Medium` / `Gift High`）

通过 `ZXGame.dxprj`（`4,125` 条 `ID -> Name` 映射）解析全部 58 个 `ChooseOption` 分支：

1. **`Gift Low`（前 1~11 天共 4 次；总权重 `21`，实体 `17×1 = 80.95%`、资源 `1×4 = 19.05%`）**：
   - 17 组实体二选一：
     - `WallWood x20` vs `MillWood x1` | `Farm x1` vs `Ballista x1` | `CottageHouse x3` vs `Quarry x1`
     - `MillWood x1` vs `Quarry x1` | `CottageHouse x3` vs `Farm x1` | `CottageHouse x3` vs `EnergyWoodTower x2`
     - `MillWood x1` vs `EnergyWoodTower x2` | `Farm x1` vs `WatchTowerWood x3` | `Farm x1` vs `Quarry x1`
     - `SoldierRegular x3` vs `LookoutTower x3` | `WallWood x20` vs `LookoutTower x3` | `SoldierRegular x3` vs `TrapStakes x20`
     - `Ranger x5` vs `TrapStakes x20` | `Ranger x5` vs `Ballista x1` | `Sniper x2` vs `Quarry x1`
     - `Sniper x2` vs `Ballista x1` | `Lucifer x1` vs `Ballista x1`
   - 第 18 组资源四选一（权重 `4`）：`Gold +1000` | `Wood +50` | `Stone +30` | `Iron +15`。

2. **`Gift Medium`（第 16~28 天共 4 次；总权重 `28`，实体 `24×1 = 85.71%`、资源 `1×4 = 14.29%`）**：
   - 24 组实体二选一：
     - `PowerPlant x1` vs `Market x1` | `AdvancedQuarry x1` vs `Market x1` | `PowerPlant x1` vs `AdvancedQuarry x1`
     - `Bank x1` vs `RadarTower x3` | `AdvancedQuarry x1` vs `RadarTower x3` | `Bank x1` vs `AdvancedFarm x1`
     - `Executor x1` vs `AdvancedFarm x1` | `Executor x1` vs `RadarTower x3` | `ShockingTower x2` vs `WallStone x25`
     - `ShockingTower x2` vs `Thanatos x1` | `Sniper x4` vs `TrapBlades x30` | `Sniper x4` vs `AdvancedFarm x1`
     - `PowerPlant x1` vs `Lucifer x2` | `AdvancedQuarry x1` vs `AdvancedFarm x1` | `AdvancedQuarry x1` vs `MillIron x2`
     - `MillIron x2` vs `Market x1` | `MillIron x2` vs `Ballista x3` | `AdvancedQuarry x1` vs `Ballista x3`
     - `WareHouse x1` vs `Ballista x3` | `OilPlatform x1` vs `Bank x1` | `OilPlatform x1` vs `WareHouse x1`
     - `WareHouse x1` vs `PowerPlant x1` | `WareHouse x1` vs `Thanatos x1` | `SoldierRegular x8` vs `Lucifer x2`
   - 第 25 组资源五选一（权重 `4`）：`Gold +2000` | `Wood +100` | `Stone +60` | `Iron +30` | `Oil +20`。

3. **`Gift High`（第 35 天左右 1 次；总权重 `15`，`15×1` 等概率）**：
   - 覆盖全部 6 座奇观的无序配对 $\binom{6}{2} = 15$ 组二选一（`TheInn`、`TheAcademy`、`TheTransmutator`、`TheCrystalPalace`、`TheSpire`、`TheVictorious`），免费授予到 `BonusEntityTemplates` 中（0 资源造价且免科技前置）。

### 2.4 地图实体、僵尸规模与低级僵尸合并升格必要性评估

1. **地图实体与波次规模基线（`256×256`，可玩 45° 菱形约 `30,932` 格，`InfectedPopulation = Medium [1.0×]`）**：
   - **野区游荡僵尸**：按 `zXMapTheme.InfectedFactor × 1.0` 生成，低/中密度生态约 **`5,000 ~ 7,500` 只**（[`docs/09`](09_MULTIPLAYER_BALANCE_DESIGN.md) `BR 100%` 实测 `5,198` 只），高密度生态切 `Medium 1.0×` 约 **`8,000 ~ 11,000` 只**（显著低于 `900% / 1.5×` 原版 `15,652` 只）。
   - **全图逻辑实体总量**：开局约 `2,000 ~ 4,000`（不含 `High` 档位纯视觉草丛壳体，该层已在 `v0.2.22` 隔离出物理与逻辑循环）；发育至第 45 天殖民地成型后全图通常在 **`15,000 ~ 35,000`** 个实体（远低于多阵营 `360/416` 的 `11万 ~ 15.7万`，亦小于 `6666_Backup` 的 `48,018`）。
   - **第 46 天同屏活跃僵尸峰值**：终波四边同时刷出 `3,180 × 4 = 12,720` 只，叠加地图边角残留的 `1,000 ~ 4,000` 只野怪冲锋，**执政官 50 日峰值约 `13,000 ~ 16,500` 只**。

2. **是否需要应用“低级僵尸合并升格”？—— 结论：执政官完全不需要，多阵营仅高压档可选**：
   - **性能层面无需降刚体**：`TABCoopMod v0.3.4` 已默认开启无损层 `M1~M3 + M4-Sort` 与自适应 `M5-B` 外圈错峰 + `M6` 远场运动学行军（活跃僵尸 `>=10,000` 自动切入）。[`docs/26`](26_SWARM_ALGORITHMIC_OPT_AB_BENCHMARK.md) 与 [`docs/31`](其他研究记录/31_SWARM_PERF_OPTIMIZATION_AND_PROFILING_20261209.md) 实测表明，在 `17,170` 只（`6666_Backup`）与 `20,354` 只（`Survival_Backup`）终波规模下原生不合并亦可稳跑 `18.6 ~ 24.3 TPS`（`cpuMSPT = 29.8 ~ 43.2 ms`）。
   - **玩法阈值与科技匹配**：对照 `MultiWaveSwarmPatches.cs:781-783` 执政官 `BalancedPlus`（按 `pop=1.0` 折算）阈值（周期波 `1,467` / 终波单边 `2,400`），50 日前 8 波全在阈值之下，仅 `Final Swarm` 单边 `3,180` 略溢 `780` 只；且若无配套抗酸科技（[`docs/25`](25_COOP_TECH_MOBILITY_AND_AOE_BALANCE_DESIGN.md)），把溢出杂兵按 `5:1 / 7:1` 换成海量毒液与翻墙女妖会严重失真 46 天发育的防线体验。
   - **野图三环升格同样不用开**：执政官全图仅 `5,000~11,000` 野怪；即便未来多阵营扩图至 `360/416`，在 `Medium (1.0×)` 下也仅 `1.1万~2.2万` 只，靠 Stage 5 休眠即可流畅运行，仅可在外圈 `>=85` 格做少量保底巨人或供 `BalancedPlus` 开启 `50%` 轻度升格。

### 2.5 原生事件主循环与异步弹窗执行链
1. **事件主循环（`ZXSystemGameLevel.#=zYLKxXgACiNx8()`）**：在模拟线程 `OnStartUpdate` 中当 `!DXGame.Current.Paused` 时遍历 `LevelEvents`，对到达通知期或触发期的事件分别调用 `zXLevelEvent.#=zBAspRIo=()` / `#=zrITPs$A=()`，随后调用 **`DXGame.Current.InvokeOnStartFrame(() => zXLevelEvent.Script.#=zfmgzkuw=(action))`**。
2. **弹窗暂停与动画延迟回调链（`ZXWindow` & `#=zzi2cl4h1HYA5cX8aaw==`）**：
   - `ZXAction_ShowWindow`（`#=zhWLC3K8=`）与 `ZXAction_ChooseOption`（`#=zClgjGPK5QiQu`）在构造 `ZXWindow` 时自动把 `DXGame.Current.Paused = true`；
   - 玩家点击确认后调用 `ZXWindow.#=zePbLN$s=(callback)`，先播放 **150ms 渲染淡出动画**（`ZXWindowAnimationType.Blend`），待 `DXAnimation.OnFinished` 触发后再投递 **`DXGame.Current.InvokeOnStartFrame`** 去恢复 `Paused` 并执行 `callback`（写入 `BonusEntityTemplates` 或弹窗/加资源）。
3. **本地化读取（`#=z4RevDP3eECXqXS6JRA==.#=zocz6W6JZ1GcB()`）**：
   - 读取 `CustomLevelFileInfo.CSVStringsFileName`（`Path.Combine(ContentPath, "Strings.csv")`）；若 `CustomLevelFileInfo.ContentPath == null` 直接退回原键名 `@...`；
   - 找到 CSV 后使用 `Rows.Where(k => k.Key.StartsWith(key)).RandomElement().Value` 取行（会经过 `DXRandom.Global`）。
4. **结局入口双段调用（`ZXSystemGameLevel.#=zIoSB3Q$9ZjUF(bool won)`）**：
   - 第 1200h `Event[8]` 置 `EndStatus = Won` 并触发 `#=zIoSB3Q$9ZjUF(true)`；
   - 该方法先触发 `ZXLevelExtension.Current.ScriptOnGameWon.#=zfmgzkuw=(() => #=zIoSB3Q$9ZjUF(true))`；玩家关闭胜利剧情框后，第二次进入 `#=zIoSB3Q$9ZjUF(true)` 才真正调用 `#=zuY2pslm6MYCZNwXKL0J6wWQ=(true, true)`（`Method_LevelSys_ShowSurvivalEnd`）。

---

## 第 3 章：`TABCoopMod v0.3.4` 现有基建与兼容缺口审计

### 3.1 已就绪并可直接复用的基础设施
- **大厅入口与工坊扫盘保护**：`CoopLobbyWindow.cs` 已提供 `自定义地图`（`HostLaunchKind.CustomMap`），`ZipSerializerPasswordGuardPatch.cs` 已阻断自定义地图列表加密密码泄漏闪退。
- **非 Mod 地图强隔离**：`CoopSessionManager.03_SnapshotsAndLevelLifecycle.cs:2051-2060` 强制将 `CustomMap` / Workshop 归为 **Archon + Vanilla**，屏蔽 `CoopBalanceManager` 与 `MultiWaveSwarmPatches`。
- **Mayor 与奖励实体回放链路**：`AllowMayors = true` 由 `MayorSyncPatch.cs` 同步；拿到 `BonusEntityTemplates` 后的建造/刷兵已由 `CommandInterceptorPatch.cs` + `GameBridge.03` + `NetCommand.cs`（`IsBonusBuilding` + `EntityBonusCreation`）完整同步（含多阵营归属传播底座）。
- **事件级部分 RNG/GUID 隔离**：`ScopedLevelEventRngPatch`（`LockstepClock.04:2324-2402`）已包裹 `ZXLevelEvent` 的 `PickGenerators`/`BuildEntityCounts`/`Create`/`Trigger`/`ScaleTime`。

### 3.2 七大兼容缺口清单（按严重度分级）

| 等级 | 缺口 | 触发时机与根因 | 实局后果 |
| :-: | :--- | :--- | :--- |
| **P0** | **1. `ZXAction_ChooseOption` 无同步与无 `NetCommand`** | `#=zClgjGPK5QiQu` 弹出的二选一/四选一窗口完全未拦截；确认后本地直接写入 `BonusEntityTemplates` 或调用 `ZXAction_GiveResources` | **第 40 小时（Day 1 16:00）必爆脱同步**：双端各自选不同选项直接导致资源/奖励实体分叉 |
| **P0** | **2. `ZXWindow` 本地暂停 + `Animation.OnFinished` 异步 Tick 漂移** | 窗口直接写 `DXGame.Current.Paused` 绕过 `PauseSyncController`；150ms 本地淡出后投递 `PostMethods_OnStartFrame` 执行回调 | 即使双端选同一项，关窗动画结束帧不同 -> 回调在不同 `SimTick` 执行、一方先解除 `Paused` 另一方冻结于 `UpdateGameLogic_Prefix`，触发 `EmitHostTurns` 错拍与循环 `Auto-resync` |
| **P1** | **3. `ScriptOnGameStart` 被禁用开场运镜吞掉** | `DisableIntroCinematicInCoopPatch`（`LockstepClock.04:2410`）抑制 `OnSetCamera` 开场运镜，而原版只在运镜完成回调 `#=z40l8bpGCRjt1B7qEA7ARWjc=` 中执行 `ScriptOnGameStart` | 50 日丢失开局欢迎/说明弹窗；泛化自定义图中若 `ScriptOnGameStart` 含变量初始化 (`ZXAction_GenericCode`) 或发兵会直接失效 |
| **P1** | **4. `ScriptOnGameWon` 被结算补丁跳过** | `LevelEndSyncPatch` 在首次进入 `TriggerGameEnd(true)` 时即广播 `PacketType.LevelEnded`；客机收到后直接执行 `GameBridge.ShowSyncedGameEnd(true)`（直调 `ShowSurvivalEnd`） | 第 50 天房主看到 `@EndWonTitle` 剧情窗，客机跳过剧情窗直接跳入生存结算统计界面 |
| **P1** | **5. 未订阅客机资产缺失与 `Strings.csv` 查表 RNG 隐患** | 客机未订阅 `1559552741` 时 `CustomLevelFileInfo.ContentPath == null`；同时 `#=zocz6W6JZ1GcB()` 命中 CSV 后用 `.RandomElement()` 取行 | 未订阅客机全屏显示 `@GiftLowText` 等原始键名且缺 `Header*.jpg`；若一端走 `.RandomElement()`（经 `DXRandom.Global`）而另一端 `ContentPath==null` 提前返回，会造成隐藏 RNG 消耗差（虽 50 日无前缀撞车，1 元素仍可能或在其他图必然抽 RNG） |
| **P1** | **6. `ScopedLevelEventRngPatch` 对脚本作用域与事件 ID 碰撞盲区** | ① `#=zYLKxXgACiNx8()` 在 `#=zrITPs$A=` 外通过 `InvokeOnStartFrame` 排队执行 `Script.#=zfmgzkuw=`，逃出 `ScopedLevelEventRngPatch` 作用域；② 50 日中事件 `[1][2]` 同为 `ID=2`、`[5][7][8]` 同为 `ID=1` | 若脚本内含 `ZXAction_Random` 或实体创建，会缺失独立 `RngScope` 与 `FoldLevelEventGuidBucket`；同 `ID` 事件若在同 Tick 触发（如 `180h`/`300h`）会共享 `scopeId` 与 GUID 桶种子 |
| **P2** | **7. 独立基地多阵营模式（Multi-Faction）5 项结构冲突** | 仅当需要“每人独立基地打 50 日”时涉及：① `CoopSessionManager.03:2051` 硬门控；② `256×256` 扩图需保留 `ZXLevelExtension`；③ 援助与资源只发单账本；④ `Gift High` 免费奇观被 `WonderCrowdfundManager` 众筹门禁拦住；⑤ `MultiWaveSwarmPatches` 受 `IsModCreatedLevel` 门控 | 直接放开会导致 P2/P3 既无空间建基地、也完全收不到 9 次援助，且第 35 天白送奇观无法拍下 |

---

## 第 4 章：联机技术兼容方案（分阶段实施）

### 4.1 阶段一（MVP，高确定性）：打通执政官模式（Archon）下的完整 50 日挑战

定位：不改变 50 日挑战的原版 `256` 地图与事件数值，系统性解决**事件弹窗同步、动画脱钩、开局/结局脚本、工坊文本图片传递与 RNG 作用域加固**，同时天然兼容大多数同类脚本驱动工坊地图。

#### 1. 新增 `CustomLevelPopupSyncPatch` + `NetCommandType.CustomEventChoice`
- **拦截入口**：
  - `ZXAction_ChooseOption` 对话框构造器 `#=zzi2cl4h1HYA5cX8aaw==.#=zClgjGPK5QiQu(bool showCancel, ZXWindowMessage msg, Action<int> onAccept, Action onCancel, string[] optionLabels)`；
  - `ZXAction_ShowWindow` 信息窗构造器 `#=zzi2cl4h1HYA5cX8aaw==.#=zhWLC3K8=(ZXWindowMessage msg, Action onOk)`；
  - `ZXAction_GiveResources` 资源窗入口 `#=zzi2cl4h1HYA5cX8aaw==.#=zEzHDQrd18Wje(...)`（或直接在 `ZXAction_GiveResources.#=zfMM7feQ=()` 中在联机模式下屏蔽阻塞弹窗、直接执行确定性资源发放并以顶部横幅/非阻塞提示呈现）。
- **同步与去异步化设计（复用 `MayorSyncPatch` 成功范式）**：
  1. 在 `Prefix` 中截取参数并给当前待决弹窗分配单调递增的确定性 `ChoiceEpochId`（按触发顺序 + `SimTick` 绑定，不依赖本地随机数）；
  2. 打开 `ZXWindow` 供双方看文本和选项，同时通过 `LockstepClock.SetSessionPause(true)` 同步暂停全房间（或允许双端独立点选，沿用“先到先选 / 房主裁决 / 投票”策略，**必须拦截原按钮事件中写 `DXGame.Current.Paused` 与播放 150ms 动画后再跑逻辑的行为**）；
  3. 玩家确认选项时，不执行本地 `onAccept`，而是关闭本地窗口并发送 **`NetCommandType.CustomEventChoice`**（包含 `ChoiceEpochId`、`SelectedIndex`、`IsCancel`）；
  4. 当所有端在目标 `SimTick` 通过 `CommandExecutor.Execute` 回放该 `NetCommand` 时：
     - 立即关闭所有未点选端的对应模态弹窗（类似 `CloseActiveMayorWindow`）；
     - 在 `InDeterministicContext + PushRngScope(choiceScope) + PushSpawnerGuidBucket + EnterSyncedGuidGrant()` 下**同步直接执行** `onAccept(selectedIndex)`（或 `onCancel()`），**彻底绕过 `ZXWindow` 150ms 本地动画与 `InvokeOnStartFrame`**，确保双端在同一 `SimTick` 完成 `BonusEntityTemplates` 写入或资源/脚本执行；
  5. 对只读提示型的 `ZXAction_ShowWindow`（无分支，且内部无后续状态修改 `Actions`/`Source_ZXCode` 时）可直接降级为非阻塞 HUD 通知或保持“全员确认/房主确认同步关闭后再解除暂停”。

#### 2. 补齐 `ScriptOnGameStart` 与 `ScriptOnGameWon/Lost` 生命周期
- **开局脚本**：在 `CoopSessionManager` 完成 `SessionStart` 进入同步对局的首个安全 Tick（`SimTick == 1` 或进局后首次 `LevelEvents` 检查前），若 `DisableIntroCinematicInCoopPatch` 抑制了原生运镜且 `ZXLevelExtension.Current?.ScriptOnGameStart` 非空（且尚未执行过），由确定性周期同步触发一次 `ScriptOnGameStart`（其中弹窗走上述 `CustomLevelPopupSyncPatch` 同步关闭，变量脚本在同 `SimTick` 执行）。
- **结局脚本**：调整 `LevelEndSyncPatch.cs` 与 `GameBridge.ShowSyncedGameEnd`：
  - 区分“首次触发胜负（允许 `ScriptOnGameWon` / `ScriptOnGameLost` 执行）”与“最终进入结算板（`ShowSurvivalEnd`）”；
  - 仅在 `ScriptOnGameWon/Lost` 不为空且尚未完成时，不急于调用 `ShowSyncedGameEnd` 直跳 `ShowSurvivalEnd`，而是让客机端也在收到同步结束事件时走本地剧情展示（`ScriptOnGameWon` 资源包随下述步骤下发），关闭剧情窗后再双端统一进入生存结算界面。

#### 3. 轻量工坊资源包同步与本地化 RNG 隔离
- **随房传 `Strings.csv` 与小型提示图**：房主加载 `CustomLevelFileInfo != null` 关卡时，打包 `ContentPath` 下的 `Strings.csv` 及脚本引用的小型资源（`Header.jpg`、`HeaderGameWon.jpg` 等，单文件上限如 `2 MB`），通过新控制包在快照阶段同步给未订阅或缺少对应文件的客机写入临时缓存目录，并 Hook `CustomLevelFileInfo.ContentPath` 在原路径为 `null` 时返回该缓存目录。
- **隔离查表 RNG**：为 `#=z4RevDP3eECXqXS6JRA==.#=zocz6W6JZ1GcB(string)` 加上 `LockstepClock.EnterVisualVfxContext()` / `ExitVisualVfxContext()` 保护，切断本地化查表 `.RandomElement()` 对模拟 RNG 流的任何潜在污染。

#### 4. 加固 `ScopedLevelEventRngPatch` 与 `ZXScript` 作用域
- 为 `ZXLevelExtension.LevelEvents` 建立索引映射，在 `ScopedLevelEventRngPatch` 中用 `Hash(eventListIndex, evt.ID)` 替代单独 `evt.ID`，彻底消除 50 日中事件 `ID=1/2` 重复引发的同 Tick 冲突；
- 同时 Patch `ZXScript.#=zfmgzkuw=`（或 `#=zYLKxXgACiNx8()` 排队点），保证事件脚本（含 `ZXAction_Random`、`ZXAction_GenericCode`）运行在独立的 `RngScope` 与 `PushSpawnerGuidBucket` + `EnterSyncedGuidGrant()` 内。

---

### 4.2 阶段二（扩展定稿）：独立基地多阵营（Multi-Faction）50 日挑战完整方案

在阶段一稳定跑通后，多阵营模式采用 **“人数扩图 + 各自独立并行选 `Low/Med` 礼物 + 市长式统一选 `High` 奇观 + 唯一共享旅馆三人独立商店 + 开局自带满档 `电网机动` + 50 天半程波次曲线”** 方案，具体技术改造如下：

#### 1. 生成期扩图与 `ZXLevelExtension` 留存
- 放开 `CoopSessionManager.03_SnapshotsAndLevelLifecycle.cs:2051` 与 `CoopBalanceManager` 对 `CustomMap && ForceRandomGeneration` 的白名单入口；
- **地图尺寸按人数扩大**：沿用 `360×360`（2P，`1.98×`）与 `416×416`（3P，`2.64×`）多基地生成规则及 `Separated / Clustered` 双出生模式与满编初始兵（每家 `4R+1S`）；
- **保持原版 `Medium (1.0×)` 野怪密度**（不开大面积低阶合并升格，仅保留基础环带防贴脸清理及可选外圈保底巨人/`BalancedPlus` 50% 升格），并在 `MultiBaseMapGenerator.PostProcessGeneratedLevel` 完成后**完整保留原 50 日挑战的 `ZXLevelExtension`、`LevelEvents`、`ScriptOnGameStart/Won/Lost` 与 `CustomLevelFileInfo`**。

#### 2. `Gift Low / Medium`：三人各自独立随机 + 并行各自独立选择
- **确定性独立抽支**：触发事件时，在同 `SimTick` 上利用 `Mix64(SyncedRandomSeed, SimTick, eventListIndex, pid)` 为每个存活玩家 `pid = 1..N` 独立抽取属于该玩家的 `ZXAction_ChooseOption` 分支；
- **并行弹窗 + 协同停顿屏障（不串行拉长 3 倍等待）**：
  1. 触发时 `LockstepClock.SetSessionPause(true)` 全房同步暂停；
  2. P1/P2/P3 客户端**仅渲染属于本机 `LocalPlayerSlot` 的选择窗口**（三端同时看、同时选，墙钟仅耗时 3~5s）；
  3. 先点完的玩家立即关闭本地窗口并显示轻量等待横幅（`等待队友选择援助 (1/3)...`），同时发送 `NetCommandType.CustomEventChoice(epochId, pid, optionIdx, isCancel)`；
  4. 所有存活玩家提交完 `CustomEventChoice` 后，统一在同拍解除暂停并按 `pid` 分别回放执行。
- **回放账本与超仓溢出 CC 锚点修正（关键细节）**：
  - 回放时通过 `FactionContextManager.PushContext(pid)` 将 `BonusEntityTemplates` 与资源写入对应玩家 `FactionLedger[pid]`；
  - 经反编译 `ZXResourcesPack.#=zm6khxjKKe8jNioM4Lw==`（`tab_custom_packs.cs:559-594`）确认，50 日挑战全部资源包均设 `AddExcedingAsPickableResources = true`，会在爆仓时在 `CurrentCommandCenter` 旁生成可拾取物。多阵营回放必须确保 `PushContext(pid)` 期间将超仓掉落锚定至 `GetPrimaryCommandCenterForPlayer(pid)`，避免 P2/P3 爆仓资源落到 P1 基地旁。

#### 3. `Gift High`（Day 35 奇观）：按市长模式统一选择 + 共享/独立分流 + 防重校验
- **统一选拔**：沿用 `MayorSyncPatch` 机制，全队看到同一对候选奇观并由先到先选/投票定案，一端确定全端关窗；
- **分流发放规则**：
  - **共享/唯一系（`TheAcademy`、`TheSpire`、`TheInn`）**：只向**领取者（选定/指定玩家）**发放 **1 份**凭证（豁免 `WonderCrowdfundManager` 众筹前置；前两座建成效果按既有规则全队共享）；
  - **独立产出系（`TheCrystalPalace`、`TheTransmutator`、`TheVictorious`）**：向 P1/P2/P3 每位存活玩家的 `BonusEntityTemplates` **各自发放 1 座**。
- **防重复建造校验**：若第 35 天前全队/某玩家已通过常规科技+众筹建成了某座奇观，抽取或发放 `Gift High` 时自动避重或对已持有方回退为等价资源补偿（如 `4000G + 100S + 80I`），避免撞上 `MaxInstances = 1` 导致免费凭证无法放置。

#### 4. 唯一共享 `TheInn`（旅馆）改造为“三人独立商店各自购买”方案
反编译 `ZX.Entities.TheInn`（`tab_theinn.cs`）与 `ZX.Commands.ContractMercenary`（`tab_contract_merc.cs`）确认：原生 `TheInn` 仅维护一份共享清单 `MercenariesAvailable`，购买时 `RemoveAt(NSlot - 1)` 直接删项；而 `TABCoopMod v0.3.4` 的 `Patch_ContractMercenary_InnScope`（[`FactionOwnershipPatches.cs:358-480`](../src/TABCoopMod/Patches/FactionOwnershipPatches.cs#L358)）已完整实现 `ContractMercenary` 的作用域与按槽回放，但所有权层默认仍禁止非建造者点选队友建筑。若 `Gift High` 仅向领取者发放 **1 座** 旅馆，要实现**三家独立商店不抢货**需增加 4 项改造：
1. **三份镜像库存 `CoopInnStore[innEntityId, pid = 1..3]`**：Hook `TheInn.OnUpdate()` 刷出新雇佣兵时，将同一批模板同时写入 P1/P2/P3 三份独立商店槽位；
2. **UI 查询与扣库分流（Hook `Method_TheInn_GetMercenaries`）**：非模拟/非回放主线程查询返回 `CoopInnStore[innId, LocalPlayerSlot]`；`CommandExecutor` 回放 `ContractMercenary` 时返回 `CoopInnStore[innId, netCmd.PlayerId]`，使 `RemoveAt(NSlot - 1)` 仅扣除购买者个人库存并扣购买者账本费用；
3. **只读购买白名单**：在 `FactionOwnershipTracker.CanPlayerControl` / `CommandInterceptorPatch` / `NetCommand` 中仅对共享 `TheInn` 的 `ContractMercenary` 指令放行跨阵营点击（`Destroy`、`SetRallyPoint`、`Repair` 仍严格归建造者本人）；
4. **刷兵落点与持久化**：`ContractMercenary` 原生刷在旅馆旁并走 `Inn.CRallyPoint`；多阵营分居模式下建议当 `购买者 != 建造者` 时直接将雇佣兵出生格重定向至 `GetPrimaryCommandCenterForPlayer(netCmd.PlayerId)` 旁（便利远程商店；或屏蔽 `Inn.CRallyPoint` 改为中心出兵自走），并将 `CoopInnStore` 存入 `ScriptVariables` 且并入 `StateHasher`。
*(备选低成本替代：若不做 `CoopInnStore` 独立商店，也可直接在 `Gift High` 将 `TheInn` 划归独立系每人发 1 座，即可直接零改动复用现有 `Patch_ContractMercenary_InnScope`。)*

#### 5. 开局自带满档 `电网机动`（`+30%`）与波次适配
- 在多阵营 50 日启动期，通过 `CoopTechManager` 直接将 `CoopTech_GridMobility` 置为全员已掌握且启用 **`+30%` 联合电网内移速**（隐藏兵营对应研发按钮），其余 3 项联机科技按正常前置研发（或随预设开关）；
- 在 `MultiWaveSwarmPatches` 与 `CoopBalanceManager` 中为 `ForceRandomGeneration` 多阵营 50 日启用专用 3 阶段压缩倍率（详见第 5.2 节表 5）与 `N` 股分流规则。

### 4.3 门禁与测试规划
- **L1 离线单测（`tests/TABCoopMod.Tests/`）**：补充自定义弹窗 `ChooseOption` 协议编解码、事件索引加盐哈希防碰撞、本地化路径回退、`CustomEventChoice` 回放确定性校验，保持 `dotnet test` 秒级全绿；
- **实机回归脚本**：
  - 双开回环启动 50 日挑战，脚本推进或模拟至 `40h`（`Gift Low`）、`384h`（`Gift Medium`）、`840h`（`Gift High`）、`1104h`（`Final Swarm`）、`1200h`（`Game Won`），断言双端 `ChooseOption` 选定同分支且对端自动关窗、`BonusEntityTemplates` 与资源一致、全程 `StateChecksum MATCH`、客机完整看到开局与结局窗口。

---

## 第 5 章：50 日挑战机制设计剖析与联机平衡性适配探讨

### 5.1 50 日挑战本身的机制设计得失分析

把 `50days_Data.bin` 的全部数字放到一起看，官方设计者的核心意图非常清晰：**用「`100% Medium` 低阻力野区 + 9 次跳科技援助」把 100 天正常发育压缩到 46 天，让玩家用半程时间去硬抗完整强度的第 46 天 100% 终极尸潮（`12,720` 只）**。

1. **核心机制亮点（为什么玩家喜欢这个模式）**：
   - **压缩而不缩水的终局目标**：全图固定只打 50 天（真实游玩时长约正常 100 天的一半），非常适合联机一晚上完结一局；但终波 `Final Swarm` 保留完整 `12,720` 只四面总攻（含 `240 胖子 / 240 女妖 / 240 毒液`），防御成就感没有打折。
   - **`BonusEntityTemplates` 的“跳科技肉鸽引擎”**：传统生存局开局几乎千篇一律（双木工 -> 农田 -> 石工 -> 兵营），而 50 日挑战每 `3~4` 天提供一次二选一或资源急救。`Gift Low` 能在第 1~4 天直接跨过木工坊/兵营门槛空投 `Farm x1`、`Cottage x3`、`Ballista x1`、`Sniper x2` 甚至 `Lucifer x1`；`Gift Medium` 在第 16~28 天直接跳过铸造厂空投 `Bank`、`PowerPlant`、`OilPlatform`、`ShockingTower x2`、`Thanatos x1`；第 35 天再空投 1 座零造价奇观，逼着玩家围绕随机到手的奇特拼图临时重构发展路线。

2. **原版设计的 4 处显性瑕疵**：
   - **奖池同权方差过大（欧非两极分化）**：在 `Gift Low`（每项权重均为 `1`）中，第 1 天抽到 `LookoutTower x3` / `WatchTowerWood x3` / `TrapStakes x20` 与抽到 `Lucifer x1` / `Farm x1` / `Cottage x3`，对前期节奏的影响差出数倍；`Gift High` 中 `TheInn` 与 `TheCrystalPalace`/`TheAcademy`/`TheTransmutator` 同台二选一几乎没有悬念。
   - **中期波次斜率极陡**：`Swarm Hard` 从 Day 25.5 起每 3.5 天一轮，以 `1 + 3.5k` 飙升（第 9 波 Day 39.5 单波高达 `~1,560` 只含胖子），在 100 天模式下这波发生在 Day 70 左右，而在 50 天模式下对前期没拿到强力经济礼物的玩家容错率偏低。
   - **固定 `Medium (100%)` 且不随生态调波次**：波次与野怪写死，导致不同地图生态（例如“平和低地”与“荒凉高地/冰原”）之间体感难度断层极大。
   - **“第 50 天到点判胜”漏洞**：因为 `Event[8]` 在 `1200h` 强制 `GameWon=True` 而无 `GoalSurviveLastSwarm`，第 46 天终波只要能撑 96 小时拖到第 50 天就算赢，漏掉的残怪或未拆完的角落并不影响胜利。

### 5.2 兼容联机后，是否需要做平衡性改动适配？

结论非常明确：**必须按“执政官模式（Archon）”与“独立基地多阵营（Multi-Faction）”严格区别对待——执政官默认零改动原汁原味（可选轻度时间提前量折算），独立基地必须按“扩图+各自发育+限时截断”做定量重构。**

#### 情景 A：执政官模式（Archon）—— **默认维持原版（`Vanilla 50 Days`），可选“兵力扩张折算”方案**

1. **为什么默认不应改数值？**
   - **挑战标尺属性**：50 日挑战本身是固定的“限时竞速考卷”，玩家开这个模式就是为了用双人配合去打原版 50 日数值；一旦擅自扩图或加减波次，就失去了和单人/社区攻略横向对比的意义，也符合 [`docs/09`](09_MULTIPLAYER_BALANCE_DESIGN.md) 对自定义地图“默认零改动”的原则。
   - **单基地单经济天然自限**：执政官下仍然是 **1 个主城、1 套经济、1 份 9 次援助**，多人联机只是把原本单人极其忙碌的“40h 频繁选礼物 + 多线清野 + 极速铺经济”拆给 2~3 个人手操，刚好缓解了 50 日高 APM 压力，不会产生独立基地那种“经济翻倍暴走”的问题。
2. **如果可选启用“开局增兵”（`Co-op Balanced`），扩张能力该如何定量折算为难度加成？**
   - 沿用 [`docs/09`](09_MULTIPLAYER_BALANCE_DESIGN.md) 游侠当量（$\text{RE}$：`1R = 1.0`, `1S = 2.0`）：单人 `4R+1S = 6.0 RE`；`2P (+2R)` = `8.0 RE`（`1.333×`，叠加双人微操 $\eta \approx 1.15 \to$ 清图吞吐 $\Lambda \approx \mathbf{1.53\times}$，推进半径增速 $1.53^{1/3} \approx \mathbf{1.152\times}$）；`3P (+2R+1S)` = `10.0 RE`（`1.667×`，叠加微操 $\eta \approx 1.25 \to \Lambda \approx \mathbf{2.08\times}$，推进半径增速 $2.08^{1/3} \approx \mathbf{1.277\times}$）。
   - **与 100 天扩图生存的本质区别**：若在 50 日中**维持 `256` 原图不扩图**，前 10 天推开绿地后仍受木材、周期金币和矿点上限卡口制约，且后期天花板依然锁定在 `1.00×` 可建面积（外加 `Gift Low` 抽到 `Lucifer x1` 等神卡会进一步稀释初始兵比重）。因此额外初始兵力主要转化为 **“前期 `1.5~2.5` 天的时间提前量（复利领先约 `+10%~15%` [2P] / `+18%~25%` [3P]）”** 与 **“更高的 Day 46 全图清图满建率”**。

| 维度 | 方案 A：**保持 `256` 原图不扩图**（对等时间提前量折算）🎯推荐 | 方案 B：**直接复用 `docs/09` 扩图 `280/304`** |
| :--- | :--- | :--- |
| **地图尺寸与资源上限** | `NCells = 256`（`1.00×` 面积，保留原版 50 日盘面） | `280` (`1.20×`) / `304` (`1.41×`) |
| **开局兵力与维护补偿** | `2P: +2R`（`+2 工人`）/ `3P: +2R+1S`（`+3 工人 +1 食物`） | 同左 |
| **野区游荡僵尸倍率** | **`1.10×` (2P) / `1.18×` (3P)** *(增厚密度吸收多兵火力，不加恶魔村数)* | `1.05×` (2P) / `1.10×` (3P) *(总怪 `1.26×/1.55×`)* |
| **前期波次 (`Swarm Easy`)** | **`+10%` (2P) / `+15%` (3P)** | `+10%` (2P) / `+20%` (3P) |
| **中期波次 (`Swarm Hard`)** | **`+15%` (2P) / `+25%` (3P)** | `+20%` (2P) / `+40%` (3P) |
| **终波 (`Final Swarm` Day 46)** | **`+15%` (2P, ~14,628 只) / `+25%~30%` (3P, ~16,000 只)** | `+20%` (2P, ~15,264) / `+40%` (3P, ~17,808) |

---

#### 情景 B：独立基地多阵营模式（Multi-Faction）—— **全礼物细表、科技补偿与三人限时战力评估**

##### 1. 完整礼物奖池与“是否适合各自独立发”评估表

* **`Gift Low`（Day 1.67 / 4.67 / 7.67 / 10.67 共 4 次；18 分支，总权重 `21`）**：

| 礼物内容 | 类型 | 出现分支数（单次抽中率） | 核心作用与跳科技效应 | 各自独立随机分发评估 |
| :--- | :---: | :---: | :--- | :--- |
| `Ballista x1` / `Farm x1` / `Quarry x1` | 建筑 | 各 `4`（`19.0%`） | 分别跳过弩炮/农场/采石科技与造价，前期核心跳板 | ✅ **极适合**（各家独立守线与建家） |
| `CottageHouse x3` / `MillWood x1` | 建筑 | 各 `3`（`14.3%`） | 跳过木屋科技/免费电力与人口暴涨 | ✅ **适合** |
| `EnergyWoodTower x2` / `LookoutTower x3` | 建筑 | 各 `2`（`9.5%`） | 电塔拉线 / 开视野 | ⚠️ **可发**（多阵营电网与视野共享，略溢但可接受） |
| `WallWood x20` / `TrapStakes x20` / `WatchTowerWood x3` | 建筑 | `2`/`2`/`1`（`9.5%`/`4.8%`） | 早期防御工事 | ✅ **适合** |
| `Ranger x5` / `SoldierRegular x3` / `Sniper x2` / `Lucifer x1` | 单位 | `2`/`2`/`2`/`1`（`9.5%`/`4.8%`） | 无声清图或跳过兵营/工坊神卡（自担维持费） | ✅ **适合**（各自安各自 CC 旁刷出并扣各自维护） |
| **资源四选一** (`Gold +1000 \| Wood +50 \| Stone +30 \| Iron +15`) | 资源 | `1` 支×权`4`（`19.0%`） | 突破木/石/金卡口（爆仓转可拾取） | ✅ **适合每人各 1 份**（各家独立科技税，不能减半） |

* **`Gift Medium`（Day 16 / 20 / 24 / 28 左右共 4 次；25 分支，总权重 `28`）**：

| 礼物内容 | 类型 | 出现分支数（单次抽中率） | 核心作用与跳科技效应 | 各自独立随机分发评估 |
| :--- | :---: | :---: | :--- | :--- |
| `AdvancedQuarry x1` / `AdvancedFarm x1` / `PowerPlant x1` / `WareHouse x1` | 建筑 | `6`/`4`/`4`/`4`（`21.4%`/`14.3%`） | 跳过石工/铸造厂核心中后期经济建筑 | ✅ **极适合**（各家独立产粮/产矿/独立电产） |
| `Bank x1` / `Market x1` / `MillIron x2` / `OilPlatform x1` | 建筑 | `3`/`3`/`3`/`2`（`10.7%`/`7.1%`） | 银行光环/市场解锁互转+减粮/高级风电/免费油井 | ✅ **适合**（第 1 家出 `Market` 后即解锁全队贸易，后拿者吃住宅减粮光环） |
| `Ballista x3` / `RadarTower x3` / `ShockingTower x2` / `Executor x1` / `WallStone x25` / `TrapBlades x30` | 建筑 | `3`/`3`/`2`/`2`/`1`/`1` | 中后期独立防线核心炮塔与石墙 | ✅ **极适合**（三家各自要守独立防线） |
| `Sniper x4` / `Lucifer x2` / `Thanatos x1` / `SoldierRegular x8` | 单位 | `2`/`2`/`2`/`1`（`7.1%`/`3.6%`） | 跳过机械台/高阶兵种科技直接成军 | ✅ **适合** |
| **资源五选一** (`Gold +2000 \| Wood +100 \| Stone +60 \| Iron +30 \| Oil +20`) | 资源 | `1` 支×权`4`（`14.3%`） | 中期资源救急 | ✅ **适合每人各 1 份** |

* **`Gift High`（Day 35 左右 1 次；15 分支，全 6 座奇观两两组合各占 `33.3%` 候选率）**：

| 奇观分类 | 包含实体 | `Gift High` 统一选定后的落地方式 |
| :--- | :--- | :--- |
| **共享/唯一系（仅发 1 份给领取者）** | `TheAcademy`（不朽学院）、`TheSpire`（闪电尖塔）、`TheInn`（旅馆） | 前两者建成即全队共享效果（并豁免众筹门禁）；`TheInn` 仅 1 座但改造为 **3 人各自独立的镜像雇佣兵商店**（详见 §4.2.4） |
| **独立产出系（每人各自发 1 份）** | `TheCrystalPalace`（水晶宫）、`TheTransmutator`（转换器）、`TheVictorious`（胜利者雕像） | 向 P1/P2/P3 各自 `BonusEntityTemplates` 发 1 座（并作前置防重建造检查） |

##### 2. 扩图与限时补偿：为什么开局自带满档 `电网机动 (+30%)`？
- 在 `360×360`（2P）/ `416×416`（3P）下，中心至边界距离扩大为原版 **`1.41× / 1.62×`**（分离基地间距 `85~105` 格），同时发育总时间压缩至 **`0.50×`**（46 天）；
- 如果沿用常规 100 天先造石工坊再点 `+15%`、等建成不朽学院才升 `+30%` 的节奏，在 50 日里绝大部分对局根本享受不到完整机动补偿；
- **机制安全性极高**：`CoopTech_GridMobility` **仅在己方+盟友联合电网内生效**，野区清图依然保持原版移速（`4.0/2.4/1.8`），不破坏开荒难度，只在基地内部换防与会师跨线救火时生效，同时也不影响 `TheAcademy` 的“全军老兵”核心价值；其余 3 项联机科技可维持正常研发解锁。

##### 3. 三人独立发展在 46 天限时内的战力估算与波次增幅表
在 `416×416`（人均可用地 `0.88×` + `Medium 1.0×` 密度）下，46 天内的“可达空间相对充足，但时间不够吃满”呈现明显的双因素博弈：
- **压低战力的约束**：① **3 倍重复科技/建筑基建税**（木工/石工/铸造厂/银行等沉没成本在前 30 天占比显著高于 100 天长局）；② **46 天周期截断**（只能开发出距主城 `35~45` 格核心圈，仅吃透可达空间的 **`70%~80%`**）；③ **三基地独立防线总周长冗余**（相当于单人 `2.3×~2.5×` 防线长度，无法高度集中火力）。
- **抬高战力的红利**：① 3 人合计 **`24` 次 `Gift Low/Med` 独立跳科技与免费建筑/兵力**直接对冲重复基建税；② 市场互通快速填平木/石/铁/油偏科卡口；③ 开局自带 `+30%` 电网移速 + 共用电网飞地借矿。
- **战力折算结论**：Day 7~22 团队等效抗波约 **`1.8×~2.0×`**；Day 25~40 约 **`2.3×~2.5×`**；到 Day 46 终波前夕，扣除防线周长分散冗余与共享奇观 1 座分配后，3 人总有效防守战力约为单人原版 50 日的 **`2.00× ~ 2.30×`**（人均约为单人原版终波的 `67%~77%`）。对比现行 100 天 `Balanced` 3P（`0.58× / 0.82× / 1.55×`），**若直接沿用 `1.55×` 终波对 50 日显然过轻（人均仅打 `6.57k`），需上调至 `2.00× ~ 2.10×`**：

| 波次阶段 | 原版 50 日单人 | 现行 100 天 `Balanced` 3P 参考 | **建议 50 日 3P `Balanced`（默认推荐）** | **建议 50 日 3P `BalancedPlus`（高压）** | **参考 50 日 2P `Balanced`** |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **`Swarm Easy`**<br>*(Day 7~22)* | `1.00×`<br>(`18~180`) | 每股 `0.58×`<br>*(总 `1.74×`)* | **每股 `0.65×`**<br>*(3 股总 **`1.95×`**)* | **每股 `0.75×`**<br>*(3 股总 **`2.25×`**)* | **每股 `0.75×`**<br>*(2 股总 `1.50×`)* |
| **`Swarm Hard`**<br>*(Day 25.5~39.5)* | `1.00×`<br>(`104~1,560`) | 每股 `0.82×`<br>*(总 `2.46×`)* | **每股 `0.80×`**<br>*(3 股总 **`2.40×`**)* | **每股 `0.95×`**<br>*(3 股总 **`2.85×`**)* | **每股 `0.90×`**<br>*(2 股总 `1.80×`)* |
| **`Final Swarm`**<br>*(Day 46)* | `1.00×`<br>(`12,720` 只) | 全图 `1.55×`<br>*(人均 `~6.57k`)* | **全图 `2.00× ~ 2.10×`**<br>*(`25.4k ~ 26.7k` 只，人均 `~8.5k~8.9k`)* | **全图 `2.45× ~ 2.60×`**<br>*(`31.2k ~ 33.1k` 只，人均 `~10.4k~11.0k`)* | **全图 `1.50× ~ 1.60×`**<br>*(`19.1k ~ 20.4k` 只，人均 `~9.5k~10.2k`)* |
| **野区游荡僵尸** | `Medium (1.0×)` | 含三环高阶升格 | **保持 `1.0×` 密度，仅在 `>=85` 格保底 `3~5` 只外圈巨人** | 轻度升格（`50%` 常规强度） | 同 3P `Balanced`（`>=85` 格保底 `2~3` 只巨人） |

> **一言以蔽之**：在技术实现上，50 日挑战是验证 `TABCoopMod` **“通用自定义关卡脚本/弹窗同步框架”** 的最佳试金石（9 个事件、5 种 Action、含随机+选择+资源+实体+开局/结局窗）；在策划平衡上，**执政官模式建议原味优先（可选 `256` 原图不扩图下的 `+2R/+2R1S` 与 `+15%/+25%~30%` 微调），独立基地模式则建议采用“各自独立选 `Low/Med` + 统一选 `High` + 共享 `TheInn` 独立商店 + 自带满档 `电网机动` + `2.00×~2.10×` 终波总量”的 50 日专属体系**。

---

## 第 6 章：通用随机规则地图三层自动兼容架构（L1~L3）与载体分类学

在落地 50 日挑战时，如果把拦截器与平衡推导抽象成 **“通用自定义关卡与随机规则图兼容引擎”**，则工坊内海量同类竞速图（30/40/60 日）、肉鸽抽卡图与随机词条突变图均可自动受益，而无需为每张图硬编码专图补丁。

### 6.1 三类自定义内容载体边界

| 载体分类 | 典型代表 | 底层技术本质 | 兼容与平衡策略 |
| :--- | :--- | :--- | :--- |
| **载体 A：随机地形 + 脚本规则 `.TABLevel`** | **50 日挑战**、30/40/60 日竞速、肉鸽抽卡图、词条突变图、自定义波次生存 | **`ForceRandomGeneration == true`**；地形走原生生存生成器，规则全在 `ZXLevelExtension`（事件表、16 种固定 `ZXAction`、`ZXCode` 与主城第 15 格按钮） | **L1 + L2 + L3 全自动兼容**：执政官默认开箱直通；满足四边刷怪与无定点 `StringID` 条件时自动开放多基地扩图、礼物分流与连续波次启发式推导 |
| **载体 B：手绘地形 + 定点剧情 `.TABLevel`** | **《28 年后》系列**、RPG 闯关、塔防图、定点战役 | **`ForceRandomGeneration == false`**；含手绘迷宫地形及绑定 `CNameID` (`StringID`) 的定点实体 | **默认锁定执政官 L1 自动同步**：严禁对纯手绘单城图强行扩图；仅当作者通过第 7 章 `TABCOOP_CC_P2/P3` 显式埋点占位时，自动开放手绘多基地 |
| **载体 C：`TABModLoader` C# DLL + `ZXRules.dat` 大修 Mod** | **`16200` 整合包**（`16200Core.dll` + `ZXRules.dat` + 独立科技点/主动 Buff UI） | 替换底层参数表并由第三方 DLL 直接改写运行时内存与新增自定义 UI | **必须定向兼容（独立专项）**：需在 `ModLoaderSubModAuditor` 支持双端同版本 `SyncAffecting` 哈希一致放行，并定向逆向桥接其技能/科技点到 `NetCommand` |

### 6.2 原版编辑器封闭原语全集核查

反编译 `TheyAreBillions.exe` 的 `ZX.Editor` 命名空间确认，任何 `.TABLevel` 作者可使用的原生脚本原语是完全封闭的集合：

1. **5 类阻塞模态弹窗（全收敛于 `ZX.GUI.ZXMessageBox` / `#=zzi2cl4h1HYA5cX8aaw==`）**：
   - `AskForOption`（`ZXAction_ChooseOption` 多选一）；
   - `ShowMessage`（`ZXAction_ShowWindow` 信息/剧情确认框）；
   - `GiveResources`（`ZXAction_GiveResources` `ShowWindow=true` 资源奖励窗）；
   - `GiveBonusEntities`（`ZXAction_GiveEnitiesAsBonus` `ShowWindow=true` 免费建筑/单位弹窗）；
   - `GiveBonusTechnologies`（`ZXAction_GrantTechnology` `ShowWindow=true` 赠送科技弹窗）。
2. **4 类直接世界状态变更动作**：
   - `ZXAction_GiveEnitiesAsBonus`、`ZXAction_GenerateUnits`、`ZXAction_InfectRandomHouses`（随机挑未感染 `Dwelling` 挂 `CInfected`，需在确定性模式下按 `Entity.ID` 升序排列候选列表再抽样）、`ZXAction_GenericCode`（执行 `ZXCode`）。
3. **`ZXCode` 动态词条引擎与主城第 15 格按钮**：
   - `ZXCodeVariablesAndFunctions.ApplyRules("WallStone Life +20%; Sniper Damage +15%;")` 通过 `ZXParameterModificator` 直接改写全局静态 `ZXDefaultParams` 并记录到 `ZXLevelState.ModsApplied`；
   - `ZXLevelExtension.CustomCommandCenterCommand` 会在每座 `CommandCenter` 面板第 15 格生成 `ZXCustomCommand`，可配资源消耗、启用/可见条件表达式、计数表达式与点击执行的 `ZXScript`。

### 6.3 L1 ~ L3 通用自动兼容三层架构

1. **L1 层（执政官 100% 通用锁步兼容层）**：
   - 统一拦截上述全部 **5 类 `ZXMessageBox` 脚本弹窗**（仅当处于活跃联机对局且 `ZXScript.Current != null` 或脚本执行栈深度 `> 0` 时生效，绝不误拦大厅或系统报错框），剥离 `150ms` `Blend` 动画回调与本地 `Paused` 直写，统一经 `NetCommandType.CustomEventChoice (22)` 在目标 `SimTick` 同拍同步关窗并执行回调；
   - 拦截 `ZXCustomCommand` 走 `NetCommandType.ExecuteCommand`（`BuildingTypeName = "ZX.Commands.ZXCustomCommand"`），在回放作用域内重放；
   - 补齐 `ScriptOnGameStart` 与 `ScriptOnGameWon/Lost` 双段同步生命周期，通过 `PacketType.CustomLevelAssetBundle (0x1D)` 同步未订阅客机的 `Strings.csv` 与小型提示图片/音效，并以 `(eventListIndex, evt.ID)` 隔离 `ZXLevelEvent` / `ZXScript` / `InfectRandomHouses` RNG 与 GUID 桶。

2. **L2 层（多基地静态 AST 自动准入与 `PerPlayer` / `SharedVote` 自动分流）**：
   - **自动准入判定 (`CustomMapAnalyzer`)**：当 `ForceRandomGeneration == true`、无 `IsDead`/`IsInfected` 定点 `StringID` 引用、且刷怪器仅使用标准四边（`N`/`S`/`E`/`W`）时（除非作者配置显式关闭），允许在大厅直接开启 **独立基地多阵营模式**；
   - **`ChooseOption` / `Random` 自动分类算法**：
     - **`SharedVote`（全队共享、市长式统一决策）**：只要任一候选分支的后代节点或 `Source_ZXCode` 含 **`ApplyRules(...)`**（改写全局 `ZXDefaultParams` 词条，**按玩家决策拍板采用全队共享策略，避免全局参数按阵营隔离引发状态漂移**）、写非 `PerPlayerVar` 的全局 `@UserVariables`、包含功能/共享奇观（`TheAcademy` / `TheSpire` / `TheGreatTelescope` / `TheInn`）或包含 `GenerateUnits` / `EndGame*`，整包自动判为 **`SharedVote`**——全队同看同题，先点/裁决定案后全端同步关闭并统一执行（多阵营下功能奇观豁免众筹门禁且防重校验，产出奇观每位存活玩家各自发 1 座，赠送科技则遍历所有存活阵营解锁）；
     - **`PerPlayer`（每人独立随机 + 并行选择）**：当分支仅由纯 `GiveResources` 与常规 `GiveEnitiesAsBonus`（单位/常规建筑/独立产出奇观）构成且无全局副作用时，自动按 `Mix64(Seed, SimTick, EpochId, pid)` 为各存活玩家 `pid` 独立抽支、各自仅显示本机窗口并并行提交，待全员提交（含掉线/灭国兜底）后同拍按 `pid` 分别写入各自 `FactionLedger[pid]` 并锚定各自 `CommandCenter` 掉落超仓拾取物；
   - **主城第 15 格 `ZXCustomCommand` 隔离**：回放时自动推入点击者 `PlayerId` 的账本上下文，确保谁点击就在谁的基地扣费发奖。

3. **L3 层（$(\tau, \beta_{\text{gift}})$ 启发式自动平衡与 `KnownCustomMapOverrides` 插件式微调）**：
   - 静态提取 **终局时长压缩比** $\tau = \text{Clamp}(T_{\text{end}} / 2400\text{h}, 0.35, 1.50)$ 与 **脚本空投经济对冲率** $\beta_{\text{gift}} \in [0, 1]$（累计终波前 `GiveResources` + `GiveEnitiesAsBonus` 期望等效金币价值）；
   - 当 $\tau \le 0.65$ 时多基地扩图开局自动授予满档 `电网机动 (+30%)`（$0.65 < \tau \le 0.85$ 自动授予 `+15%`）；
   - 多基地 `Balanced` / `BalancedPlus` 下按 $(\tau, \beta_{\text{gift}})$ 连续插值生成早/中/终波倍率，并保留 `MultiWaveSwarmPatches` 单股数量软顶安全阀（`850` / `1400`）防极端海量手写波次炸帧；若遇到特殊规则图，玩家切回 `Vanilla` 预设即可获得 `1/N` 原版总波次安全兜底；
   - 知名地图（如 `50 Days Challenge`，`Level.ID = 2163367970851403214`）挂载于 `KnownCustomMapOverrides` 提供精确到档的波次表与共享 `TheInn` 三人独立商店精修。

---

## 第 7 章：原版地图编辑器零侵入通信协议（`TABCoop Map Author SDK v1`）

### 7.1 设计原则：为什么不发布魔改版地图编辑器？
1. 遵守 `AGENTS.md` 铁律 1，绝不篡改磁盘 `TheyAreBillions.exe`；
2. 原版 `.TABLevel` 使用 `SharpSerializer` 强类型 XML 序列化，若写入自定义 C# 类型，未安装 `TABCoopMod` 的单机玩家与原版编辑器都会在反序列化阶段直接崩溃；
3. 反编译 `ZX.Editor.FMain` 与 `ZXCompiler` 确认两项原版硬限制：① 编辑器禁止放置超过 1 座 `CommandCenter`（勾选 `ForceRandomGeneration` 保存时还会删除除主城外的所有实体）；② 保存前 `ZXCompiler` 会以 `DryRun` 模式校验脚本，所有未收录在 `ZXCodeVariablesAndFunctions` 内的函数名均会报错，且 `UserVariables` 变量名须为字母数字、仅支持 `Number`/`Boolean`。

基于上述事实，本 Mod 采用 **100% 原版兼容的带内通信协议（In-Band SDK）**：地图作者只需在**纯原版地图编辑器**内按约定命名变量、实体 `NameID` 与 `Log(...)` 语句即可完成多阵营与联机规则注册，保存与发布创意工坊零障碍，且单机打开依然完全合法。

### 7.2 四大固定通信接口规范

#### 接口 1：`UserVariables` 双向探针与 `Comments` 配置槽
1. **Mod 自动注入的环境探针变量**（作者在编辑器 `User Variables` 中按默认单机值建表即可，联机进局后由 `TABCoopMod` 在逻辑线程自动刷新）：
   - `TABCoopActive` (`Boolean`，默认 `false`)：联机局置 `true`（可用于单机/联机双栖分支判断）；
   - `TABCoopPlayerCount` (`Number`，默认 `1`)：当前有效玩家数（`1~3`）；
   - `TABCoopMultiFaction` (`Boolean`，默认 `false`)：当前是否为独立基地多阵营模式；
   - `TABCoopInvokerPid` (`Number`，默认 `1`)：触发当前 `ZXCustomCommand` 按钮的阵营槽位（`1~3`）。
2. **作者声明变量 `TABCoopConfig`**（任意类型，推荐 `Boolean = true`）：利用原版无长度/字符限制的 **`Comments`（备注框）** 写入分号分隔键值对覆盖默认识别结果：
   ```text
   allowMultiFaction=true; startGridMobility=2; waveScale2P=1.50; waveScale3P=2.05; goalColonistsScale=1.80
   ```

#### 接口 2：手绘固定地形多阵营占位符（`NameID` / `CNameID` 协议）
在 `ForceRandomGeneration = false` 的手绘地图中，作者使用原版编辑器右侧实体属性栏的 `ID`（底层序列化为 `CNameID.NameID`）标记占位实体，由 `TABCoopMod` 房主端在 `LoadLevel` 前期自动转换：

| 原版编辑器摆放实体 | `ID` (`NameID`) 约定值 | 联机加载期自动转换行为 |
| :--- | :--- | :--- |
| 任意建筑占位（推荐 `TentHouse`） | **`TABCOOP_CC_P2`** / **`TABCOOP_CC_P3`** | 存在对应玩家时原地替换为真实 `CommandCenter` 并绑定归属与初始视野/电网；2P 游玩 3P 图时自动移除未用 `P3` 占位 |
| 预摆单位、矿场、塔、城墙 | **`TABCOOP_OWNER_P2`** / **`TABCOOP_OWNER_P3`** | 初始所有权与资源归属自动划归 P2 / P3（2P 局多余 `P3` 预设实体按规则清理或转为可占领） |
| 边缘或据点刷怪器 (`UnitGenerator`) | **`SPAWN_P1`** / **`SPAWN_P2`** / **`SPAWN_P3`** | `MultiWaveSwarmPatches` 与脚本刷波时自动将对应刷怪器生成的尸潮定向绑定至对应玩家基地 |

#### 接口 3：借道 `Log("TABCOOP:...")` 的运行期扩展指令总线
利用 `ZXCode` 原生内置且支持 `{@Var}` 插值的 `Log(string message)` 函数，通过 Harmony `Prefix` 拦截 `"TABCOOP:"` 前缀调用，在当前确定性 `SimTick` 内同步执行扩展指令（单机未装 Mod 时仅写一行无害日志，100% 过编辑器语法校验）：

```text
// 1. 显式覆写下一级 ChooseOption/Random 的联机分发模式（覆盖 AST 自动判定）
Log("TABCOOP:NextChoiceMode(PerPlayer)");
Log("TABCOOP:NextChoiceMode(SharedVote)");

// 2. 向指定玩家或全队发放资源 / 奖励实体（支持 P1/P2/P3/ALL/INVOKER 与 {@Var} 插值）
Log("TABCOOP:GiveGold(P2, {@BountyAmount})");
Log("TABCOOP:GiveWood(ALL, 50)");
Log("TABCOOP:GiveBonus(INVOKER, Sniper, 2)");

// 3. 在多阵营模式下将指定 UserVariable 注册为按阵营隔离的独立变量（如每人商店刷新次数）
Log("TABCOOP:PerPlayerVar(ShopRefreshLeft)");

// 4. 直接解锁联机扩展科技或发送联机顶部横幅提示
Log("TABCOOP:GrantCoopTech(GridMobility)");
Log("TABCOOP:Banner(警告：P2 方向即将出现变异体突袭！)");
```

#### 接口 4：主城第 15 格 `ZXCustomCommand` 按点击者隔离
在多阵营模式下，任何玩家点击自家主城的第 15 格自定义按钮时，`CommandExecutor` 自动推入该玩家 `FactionContextManager` 上下文并写入 `TABCoopInvokerPid`，配合 `PerPlayerVar(...)` 即可无需任何外部 DLL 在纯原版编辑器内实现“每人独立抽卡商店 / 独立赏金任务”。
