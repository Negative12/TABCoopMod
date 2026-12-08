# 群友联机同步修复清单 — 本库逐条核对与修复可行性评估（三态表）

来源：群友另一代码库《联机帧同步确定性修复汇总》共 85 条。
核查依据：对照本库源码（`LockstepClock.cs` 全文、`DeterministicTaskPatch.cs`、`FogAndWatcherSyncPatch.cs`、`ZombieSimulationLodManager.cs`、`FactionEconomyAndWonderPatches.cs`、`FactionContextManager.cs`、`CoopSessionManager.cs`、`PauseSyncController.cs`、`LevelEndSyncPatch.cs`、`MultiWaveSwarmPatches.cs`、`TowerGarrisonManager.cs`）、`AGENTS.md`、`README.md`、`docs/00_DEV_GUIDE.md`、`docs/27_REPLAY_FROM_SAVE_AND_MAPREGEN_20261206.md`。

状态只用三种：**已实现 / 部分实现 / 未实现**。部分实现注明“做了什么 / 没做什么”。
可行性分为五级：**无需修复**（已等价覆盖）/ **高**（HarmonyX 单点补丁，低风险）/ **中**（需反编译定位或兼顾双模式/性能）/ **低**（与无损架构冲突或改动面过大，建议替代方案）/ **特殊-原生层**（涉及 `DXPhysicsNative.dll`）。

> **架构差异与本库铁律提示**：
> 1. **无损注入红线**（`docs/00_DEV_GUIDE.md`）：严禁修改磁盘上的 `TheyAreBillions.exe` / `DXVision.dll`（Eazfuscator 完整性与调用栈校验）；运行时统一走 `AppDomainManager` + HarmonyX，含 Eazfuscator 异常块的方法需走外层包装，`internal` 成员需反射/`DynamicMethod`。
> 2. **根目录防误报与上游约定**（`AGENTS.md`）：禁止往游戏根目录写散落日志或禁词文件名；保留 4 项上游同步约定（LAN `ConnectTcpFastest→Legacy` 回退、玩家利好同步默认关、远端 LOD 默认 60 tick、预感知默认关仅保留日志）。
> 3. **与群友方案差异**：群友库具备源码/原生 `cpSpaceStep.cpp` 重编能力，偏向“逐子系统独立流 + 源码级全局变更队列”；本库采用 **运行时 HarmonyX 确定性沙盒（SplitMix64 作用域随机流 + 四轨 `DXGuid` + `DXPostMethodManager` 帧末排空）+ 原生存档流快照自愈**，因此无需机械照搬群友源码封装。

---

## 复核纠偏摘要（2026-12-08）

初版核对漏看了 `LockstepClock.cs` 后半段（L7569–L10503）、`DeterministicTaskPatch.cs`、`FogAndWatcherSyncPatch.cs`、`FactionEconomyAndWonderPatches.cs` 与 `FactionContextManager.cs` 中的大量补丁，本次逐条代码复核后订正如下：
- **误判为未实现/部分、实际已等价实现（+17 条）**：#2、#3、#4、#6、#7、#9、#11、#14、#22、#23、#36、#40、#44、#49、#50、#67、#74。
- **事实纠偏**：
  - **#40/#72**：`_hasLocalCamSceneBounds`（`ZombieSimulationLodManager.cs:1198-1230`）实测**仅作用于 `ZombieKind_CosmeticLocal`（高位 `0x8000...` 本地装饰实体）**，不作用于真僵尸 dormancy。
  - **#12（隐藏小坑）**：`ScopedEntityAndComponentRngPatch` 已 hook `CBird.StartFlight / GetRandomHeight`，但因 `Raven` 在 `DXEntityOnPoolNewPatch` 被分入 `0x8000...` 轨道导致 L9618 直接跳过；建议改为纳入 `VisualVfxIsolationPatch` 走 `Render` 随机流。
  - **#24–#34/#76/#77**：本库并非“无队列”，而是通过 `PostMethodInvokeContextPatch` + `PostMethodExecuteAsyncGuardPatch` + `WaitForGameLogic_Postfix` 在每逻辑 tick 末统一排空 `PostMethods_OnFinishFrame / OnSafeLogicAndDrawing / OnStartFrame`。

---

## 一、随机源与实体编号（#1–#22）

| # | 群友修复点 | 状态 | 可行性 | 本库现状 / 核查修正与修复建议 |
|---|---|---|---|---|
| 1 | 新单位随机编号→按生成顺序编号 | 部分实现 | 无需修复 | `DXGuid.New`（`LockstepClock.cs:3072-3128`）已实现同步顺序分配 + 分桶隔离，两端同 ID；无群友 `CreateInstanceWithId` 源码封装，保持当前拦截架构即可。 |
| 2 | 投射物对象池编号不同→对局编号 | 已实现 | 无需修复 | `DXEntityOnPoolNewPatch` + `ProjectileCtorGuidIsolationPatch` + `DXEntityCloneGuidSymmetryPatch`（`LockstepClock.cs:9221-9426`）已实现投射物 `0x4000...` 轨道与池命中/未命中 100% GUID 对称。 |
| 3 | 感染派生全局随机→按局种子/模板 | 已实现 | 无需修复 | `ScopedEntityAndComponentRngPatch` + `ScopedSpawnerGuidIsolationPatch`（`LockstepClock.cs:9567-9703`）已覆盖 `ZXEntity.SpawnInfectedUnits` / `InfectedHole` / `DoomBuilding*`，提供按实体 SplitMix64 独立流与 `0x6000...` 编号桶。 |
| 4 | 并行建图争随机/顺序→固定行序 | 已实现 | 无需修复 | `DeterministicMapDrawerPatch` + `DeterministicTaskPatch`（`DeterministicTaskPatch.cs:18-279`）在 `InMapDrawer` 期间强制 `DXHelper_Task.For` 串行按序执行；顺带确认 `MultiBaseMapGenerator.cs` 无并行乱序循环即可。 |
| 5 | 本机草簇画质改随机消耗→固定中等密度 | 已实现 | 无需修复 | `DeterministicMapDrawerPatch`（`DeterministicTaskPatch.cs:96-174`）隔离草簇 RNG 并设 `TemplateGrassHerb.CacheWorldPosition=false`，保留玩家画质选项且零污染，优于强锁中等画质。 |
| 6 | 尸潮缩放时间用全局→事件随机流 | 已实现 | 无需修复 | `ScopedLevelEventRngPatch`（`LockstepClock.cs:9848-9932`）已显式覆盖 `ZXLevelEvent.ScaleTime` 等 5 个方法，按 `ZXLevelEvent.ID` 拆出独立 SplitMix64 流。 |
| 7 | 尸潮落点/模板共享随机→请求种子+顺序编号 | 已实现 | 无需修复 | `CUnitGenerator.Update` 已同时纳入 `ScopedEntityAndComponentRngPatch`（L9585）与 `ScopedSpawnerGuidIsolationPatch`（L9658）；若后续发现同生成器多请求串扰，可再混入 `IDEvent`。 |
| 8 | 尸潮小地图标记随机号→对局编号关联 | 未实现 | 高 | `ZXMapEvent` 已被 `VisualVfxIsolationPatch`（L8395-8402）隔离到 `0x8000...` UI 轨道；反编译排查是否另有独立小地图指示器实体，直接纳入 `VisualVfxIsolationPatch` 即可。 |
| 9 | 巢穴刷怪数量/兵种/落点→感染随机+顺序编号 | 已实现 | 无需修复 | `CInfectionNest.OnUpdate / GenerateUnits` 已同时纳入 `ScopedEntityAndComponentRngPatch`（L9586-9587）与 `ScopedSpawnerGuidIsolationPatch`（L9659-9660）。 |
| 10 | 噪声阈值抽样→地图种子威胁流 | 部分实现 | 高 | 逻辑线程 Synced 流一致，无 `SurvivalThreatRandom`；如需防其他抽样串扰，将对应噪声判定方法加入 `ScopedEntityAndComponentRngPatch` 或按 `(Entity.ID, tick)` Push 作用域流即可。 |
| 11 | 点燃概率→伤害随机流 | 已实现 | 无需修复 | `ScopedCommandDamageRngPatch`（`LockstepClock.cs:9803-9841`）已专门针对 `ApplyDamageToTarget` 内 `BurnFactor` 点燃概率按 `(executor.ID, target.ID)` 拆出子流。 |
| 12 | 乌鸦高度/航线→独立鸟流 | 部分实现 | 高 | 已 hook `CBird.StartFlight / GetRandomHeight`，但因 `Raven` 被分入 `0x8000...` 轨道导致 L9618 跳过；因乌鸦不参与模拟（校验和已排除），建议直接把 `CBird` 方法纳入 `VisualVfxIsolationPatch` 走 Render 流。 |
| 13 | 居民模板实例化→居民随机流 | 部分实现 | 高 | `Dwelling.GetColonistStartPos` 已隔离、普通装饰居民走 `VisualVfxIsolationPatch`；补查 `SysColonists` 其余实例化入口，按需包 `EnterVisualVfxContext()` 或按住宅 ID Push `RngScope`。 |
| 14 | 随机居民编号→序列编号 | 已实现 | 无需修复 | `DXEntityOnPoolNewPatch`（L9267）与 `VisualVfxIsolationPatch`（L8416）已将装饰居民隔离至 `0x8000...` 本地轨道，不污染共享 ID 计数器。 |
| 15 | 客栈阵容共享随机→按种子/编号/帧播种 | 部分实现 | 高 | `ScopedEntityAndComponentRngPatch`（L9591）已覆盖 `TheInn.OnUpdate`；反编译核查客栈在非 `OnUpdate`（如构造/周期回调）处是否刷阵容，补入该补丁即可。 |
| 16 | 佣兵随机编号/落点→顺序编号+可用格 | 部分实现 | 高 | `ScopedSpawnerGuidIsolationPatch`（L9661）已覆盖 `TheInn.OnUpdate`；核查雇佣指令执行回调内佣兵生成是否被 `ScopedCommandCompletionIsolationPatch` / `CommandExecutor` 完整包裹。 |
| 17 | 遗迹掉落→遗迹编号播种+顺序编号 | 未实现 | 高 | 反编译遗迹销毁/探索掉落方法，直接加入 `ScopedEntityAndComponentRngPatch` 与 `ScopedSpawnerGuidIsolationPatch`（以遗迹 `Entity.ID` 为 key），改动极小。 |
| 18 | 居民等待/工作格共用随机→按居民编号 | 部分实现 | 高 | `ZXBehaviourRunRngScopePatch`（L9435-9559）已提供按实体 SplitMix64 行为流，但 `0x8000...` 居民在 L9540 被跳过；装饰居民应统一包 `VisualVfxContext` 走 Render 流，避免混入 Synced。 |
| 19 | 火焰/爆炸随机编号→对局编号 | 未实现 | 高 | 反编译火焰/爆炸实体创建点：参与伤害模拟者参照投射物纳入 `0x4000...` 或调用方 `SpawnerGuidScope`；纯视觉爆炸确保纳入 `VisualVfxIsolationPatch`。 |
| 20 | 加载线程播种致沿用上局→首帧重置 | 部分实现 | 高 | 已有每 tick 重播种子 + `ResetSyncedRandomStreamsForInitLevel`；在 `OnLevelLoadComplete / EnterSyncedLevel` 首帧补一次对 `DXRandom.Global`、`DXScene.GlobalRandom`、`DXHelper_Random` 与工作线程 TLS 随机源的显式重置。 |
| 21 | 视觉动画/灯/履带耗模拟随机→独立流 | 部分实现 | 中 | 已有 `AudioRngIsolationPatch`（L8182）与 `VisualVfxIsolationPatch`（L8362）；结合 `DiagRngGlobalCalls` 调用栈采样排查灯光/履带/烟尘等漏网视觉方法，逐一补入 `VisualVfxIsolationPatch`。 |
| 22 | 树木位置偏移→建图随机流 | 已实现 | 无需修复 | 树木位于 `ZXMapDrawer.Apply` 串行化作用域内（`DeterministicMapDrawerPatch`），`docs/27` 实测双次同参建图比特一致。 |

---

## 二、模拟时机与本机状态（#23–#48）

> 共性说明（#24–#34、#45、#76、#77）：本库通过 `PostMethodInvokeContextPatch` + `PostMethodExecuteAsyncGuardPatch` + `WaitForGameLogic_Postfix` 在逻辑 tick 末排空三大 `DXPostMethodManager` 队列。剩余风险集中在两类：① 逻辑直接绑定渲染动画进度/结束回调；② 非异步单步下渲染帧在 tick 间隙提前排空。建议优先加固现有 `PostMethods` 排空闭环，而非重建全套源码级队列。

| # | 群友修复点 | 状态 | 可行性 | 本库现状 / 核查修正与修复建议 |
|---|---|---|---|---|
| 23 | 单位移动读上次绘制动画相位→按逻辑时钟取样 | 已实现 | 无需修复 | `CMovableSpriteProgressSyncPatch`（`LockstepClock.cs:7901-8111`）已用 `DynamicMethod` 在 `CheckJumping`/`MoveTo` 按逻辑时钟 `LastGameTimeIAUpdate` 重算 `CSprite.AnimProgress`。 |
| 24 | 建筑感染随绘制生效→逻辑帧队列 | 部分实现 | 中 | 经 `PostMethods` 排空的部分已受控；反编译核查建筑感染生效是否绑定渲染动画回调，若是则改为在逻辑 tick 末强制触发或用逻辑倒计时替代。 |
| 25 | 爆炸入退场受显示帧→逻辑队列 | 部分实现 | 中 | 同 #24；反编译核查爆炸伤害/退场是否依赖 `DXAnimation` 渲染时长（类比 #44 小麦淡出），若涉及伤害则改为逻辑 `GameTime` 驱动。 |
| 26 | 尸体绘制回调清理→逻辑帧倒计时 | 部分实现 | 中 | `DXEntityOnPoolNewPatch` 已清尸体淡出残余视觉且池 GUID 对称；若尸体清理仍影响 `Entities` 遍历或寻路，可用逻辑 tick 计时器统一回收。 |
| 27 | 尸潮/巢穴出怪等绘制回调→固定逻辑帧提交 | 部分实现 | 中 | `InvokeOnStartFrame` 已由 `PostMethodInvokeContextPatch` 捕获并 tick 末排空；补齐“非异步单步下禁止渲染帧在 tick 间隙插队排空”即可彻底对齐。 |
| 28 | 投射物绘制帧入场/回收→逻辑变更队列 | 部分实现 | 中 | `PostMethods` 排空已受控，且 `ProyectileLoadPreservePatch`（L7786）已修读档重入；核查投射物命中/消失是否读渲染插值坐标而非逻辑坐标。 |
| 29 | 进塔席位/高度绘制刷新→物理回调处理 | 部分实现 | 中 | `CUnitsHolder.LayoutUnits` 已纳入 `ScopedSpawnerGuidIsolationPatch`（L9665）且读档有 `NormalizeGarrisonedUnits`；核查进塔瞬间禁用刚体回调是否在逻辑帧末/命令回放后立即排空。 |
| 30 | 出塔绘制回调改碰撞→逻辑完成 | 部分实现 | 中 | 出塔经 `CommandExecutor` / `TowerGarrisonManager`；核查重建刚体回调是否挂在绘制帧，改为在回放后立即 `FlushStartFramePostMethods`（同 `EntityBonusCreation`）。 |
| 31 | 升级完成/建筑替换受绘制→逻辑帧完成+排队替换 | 部分实现 | 中 | `ScopedCommandCompletionIsolationPatch` + `PostMethodInvokeContextPatch` 已覆盖升级完工；核查新旧建筑替换是否跨帧，必要时在升级完成 Postfix 立即排空。 |
| 32 | 居民按绘制帧入场/回收→逻辑帧集中 | 部分实现 | 高 | 装饰居民已走 `0x8000...` 本地轨道并由 `CosmeticColonistSpawnThrottlePatch`（L8433）按视口节流，不影响共享同步；无需强行集中到逻辑帧。 |
| 33 | 遗迹掉落异步入场→逻辑帧定位入场 | 未实现 | 高 | 反编译遗迹掉落入场点，若经 `InvokeOnStartFrame` 与拾取竞态，在触发点 Postfix 立即排空或延迟至当前 tick 末统一排空。 |
| 34 | 火焰依赖绘制回调→逻辑帧提交+编号 | 未实现 | 中 | 同 #19/#25，反编译火焰生成/熄灭点，迁移到逻辑 tick 末排空并赋予确定性 ID 轨道。 |
| 35 | 死亡动画绘制回写模拟高度→独立绘制抬升 | 未实现 | 高 | 反编译确认死亡动画是否回写实体逻辑高度 `H`；若 `H` 被模拟读取，则用 Prefix 屏蔽渲染线程写回逻辑 `H`，改在渲染插值层叠加抬升。 |
| 36 | 跨局沿用原生物理空间→换局重置空间 | 已实现 | 无需修复 | `DXPhysicWorldClearPatch`（`LockstepClock.cs:8996-9028`）已调用 `DXPhysicWorld.Init(10)` 重建原生 `cpSpace` 并清零计数与对象池，`ZXGameResetWorldStatePatch` 同步清 `PostMethods` 与时钟。 |
| 37 | 资源格由视觉对象创建登记→逻辑占格 | 未实现 | 低 | 建图期资源格已通过确定性建图/快照同步一致；仅当存在局内动态视觉对象改写资源格时才需 Harmony 改为逻辑登记，优先级低。 |
| 38 | 平面对象尺寸回写实体范围→固定逻辑范围 | 未实现 | 中 | 反编译核查是否存在 `DXPlaneObject` / `CSprite` 渲染时回写实体碰撞或逻辑尺寸（类似 `CSpritePullIsolationPatch`）；若有则屏蔽渲染回写并在逻辑初始化期设固定值。 |
| 39 | 望远镜全图揭示依赖绘制回调→逻辑更新开启 | 部分实现 | 高 | `LevelStateShowFullMapSyncPatch`（L10481）已同步 `ShowFullMap`；反编译望远镜完工路径，若全图揭示仍挂在绘制回调，改为在 `OnFinishProgress` / CC 逻辑更新中直接置位。 |
| 40 | 本机迷雾/阴影影响探索感染→模拟统一读关卡 | 已实现 | 无需修复 | `FogAndWatcherSyncPatch.cs` 已将僵尸索敌与唤醒从本地 `FogEnabled/VisibleCells` 剥离；核查确认 `_hasLocalCamSceneBounds` 仅作用于 `0x8000...` 装饰实体，不影响真僵尸。 |
| 41 | 本机菜单跳过玩法更新→联机照常更新 | 部分实现 | 中 | 目前 ESC 菜单采用“同步暂停再开菜单”，市长弹窗走专用冻结/转发；若希望允许单人开设置菜单不暂停全队，可调整 `UpdateGameLogic_Prefix`（L3681）对非同步弹窗的门控（需保留市长弹窗同步）。 |
| 42 | 最小化/失焦停帧→后台固定帧 | 部分实现 | 高 | `BackgroundPump`（`LockstepClock.cs:4455-4573`）已用 16ms WinForms Timer 在最小化/失焦/限帧时跑 `RunHeadlessBackgroundPumpStep`；核对与正常帧 `PostMethods` 排空顺序完全一致即可。 |
| 43 | 建筑加成随绘制计数→按编号/逻辑覆盖重算 | 部分实现 | 高 | `Patch_ZXLevelState_Determinism_EnhancerCacheReset`（`FactionEconomyAndWonderPatches.cs:185-199`）在 8h 前清缓存，多阵营 `FactionContextManager.cs:464-466` 已按 ID 排 `enhancers`；补查执政官单阵营建筑增删时是否按 ID 排序重算。 |
| 44 | 农民工作格受作物视觉→固定顺序遍历逻辑草格 | 已实现 | 无需修复 | `DeterministicFarmerTargetPatch`（`LockstepClock.cs:8227-8353`）已完全替换为按 `(x,y)` 固定顺序遍历逻辑草格。 |
| 45 | 木墙销毁随绘制释放阻挡→逻辑帧末清占格 | 未实现 | 高 | 反编译木墙/建筑 `Dispose` 释放 `DXWorldGrid` 阻挡路径，确保统一在逻辑 tick 末（而非渲染帧间隙）清理占格，避免双端寻路/碰撞错帧。 |
| 46 | 城门建造动画重建碰撞→刚体入场/逻辑开关门 | 未实现 | 中 | 反编译城门建造动画与开关门状态机，若刚体/阻挡切换挂在绘制动画回调，改为逻辑 `GameTime` 驱动并在逻辑帧内原子切换。 |
| 47 | 本机暂停独自停帧→禁本地暂停+中继封帧 | 部分实现 | 高 | `PauseSyncController` + `PauseAndSpeedInputPatch` 已转 `SetPaused` 指令，且 `CoopSessionManager.cs:5974-5980` 已有 `_hostSealedPauseAtTick` 封帧；建议审计极端高延迟下连按暂停/恢复的边界态。 |
| 48 | 暂停后指令集中提交额度→按席位原序排后续帧 | 部分实现 | 中 | 当前暂停态微操经 `FlushPausedTurnCommands` 在冻结 tick 实时执行，与群友“解暂后顺延后续帧”策略不同；可增加单批额度上限并确保全模式按 `(PlayerId, TraceId)` 排序。 |

---

## 三、同帧处理顺序与读档（#49–#69）

| # | 群友修复点 | 状态 | 可行性 | 本库现状 / 核查修正与修复建议 |
|---|---|---|---|---|
| 49 | 缺电调度绘制帧触发→逻辑帧逐席 | 已实现 | 无需修复 | `Patch_SystemForBuildings_EnergyDisable_MultiFaction`（`FactionEconomyAndWonderPatches.cs:2517-2550`）已拦截渲染线程调用，仅在逻辑线程逐席执行。 |
| 50 | 建筑耗电相同→按ID第二排序 | 已实现 | 无需修复 | 同文件 `ApplyEnergyBudgetToGroup`（L2410-2414）已实现 `EngNeed desc, Bldg.ID asc` 二级排序。 |
| 51 | 多CC可达代价相同→低编号席位 | 部分实现 | 高 | `MultiWaveSwarmPatches.cs` 已实现多基地分流；在多 CC 目标选择/等距判定处补按 `PlayerId`（低编号席位）或 `CC.ID` 破平即可。 |
| 52 | 流场候选距离/席位相等→格索引固定出队 | 部分实现 | 高 | `BuildFlowFieldCore`（`LockstepClock.cs:6340-6545`）为自研确定性流场；检查其优先队列/BFS 出队比较器，在代价相等时补 `cellIndex` 破平。 |
| 53 | 拾取物多合格单位→按距离同距按编号 | 部分实现 | 高 | `Patch_PickableItem_Consume_Context`（`FactionEconomyAndWonderPatches.cs:312-385`）已转为锁步 `PickupItem` 指令；在触发检测端补按 `(distSq, unit.ID)` 选唯一发起单位，防双端同帧争抢。 |
| 54 | 全图索敌/拦路墙同距→较小实体编号 | 部分实现 | 高 | 常规索敌已在 `CEntityWatcherDeterministicSortPatch`（`FogAndWatcherSyncPatch.cs:894-970`）按 `Entity.ID` 破平；补查全图索敌/拦路墙搜索方法并加相同 `Entity.ID` 二级比较。 |
| 55 | 全图追击读本机编组→从自身格搜索 | 未实现 | 中 | 反编译全图追击逻辑，排查是否存在读取本机编组/全局缓存列表的路径；若有则用 Prefix 替换为从自身当前格做确定性搜索。 |
| 56 | 同时受击反击受通知先后→收集按双方编号 | 未实现 | 中 | 反编译受击反击通知（`OnAttacked` / 仇恨传播），若同 tick 多方互击受通知顺序影响，改为同 tick 收集后按 `(attacker.ID, victim.ID)` 排序提交。 |
| 57 | 范围攻击/爆炸/火焰按场景查询→按目标ID | 未实现 | 高 | 反编译 AOE 范围伤害（泰坦/塔纳托斯/毒液/爆炸/火焰对 `DXWorldGrid` 查询结果的遍历），用 Harmony 对目标列表按 `Entity.ID` 排序后再逐个扣血（收益高）。 |
| 58 | 巢穴受击连锁召增援→按巢穴编号 | 部分实现 | 高 | `CInfectionNest` 已接入 RNG/ID 隔离；反编译连锁召增援路径，遍历附近巢穴前按 `nest.Entity.ID` 升序排序即可。 |
| 59 | 多住宅同帧增减居民→入场按住宅/退场按居民 | 未实现 | 高 | 装饰居民已走 `0x8000...` 本地轨道不影响同步；若特指多住宅逻辑人口/感染居民增减，确保相关遍历按 `Building.ID` / `Entity.ID` 排序。 |
| 60 | 居民选工作建筑依赖共享遍历→按建筑号排序 | 部分实现 | 高 | `ResetColonistSystem`（`LockstepClock.cs:1176-1199`）仅在加载/重置时排序；给 `SysColonists.UpdateWorkingBuildings` 加 Postfix，使局内每次动态重建列表后均按 `Entity.ID` 排序。 |
| 61 | 仓库/避难多同距→按建筑编号 | 未实现 | 高 | 反编译仓库/避难所搜索方法，在候选建筑比较时补 `(distSq, building.ID)` 破平。 |
| 62 | 居民选本机席位CC→按住宅席位找基地 | 未实现 | 高 | 多阵营模式下反编译居民选 CC 逻辑，通过 `FactionOwnershipTracker` + `MultiFactionCurrentCcScopeHelper` 按所属住宅席位定位 CC，禁止读本机席位。 |
| 63 | 接触处理顺序随刚体遍历→按稳定号+部件号排序碰撞对 | 未实现 | **特殊-原生层（中~高）** | `docs/27` 已高置信定位为当前 Day 31 微漂移核心根因（原生 Chipmunk `cpSpaceStep` 接触/刚体迭代顺序，托管排序无效）。**两条无损可行路线**：① **自编译开源 Chipmunk2D 7.x（x64 float）为独立 `TABCoopChipmunk.dll`**（放子目录避开根目录禁词规则），在 `cpSpaceStep` 的 broadphase 与 impulse solver 之间按 `(stableEntityId, shapeOrder)` 排序 `dynamicBodies` 与 `arbiters`，再用 Harmony 重定向 `DXVision.DXPhysicsNative` 的 P/Invoke（0 修改游戏 exe/dll）；② 获取群友原生补丁并以同等无损 P/Invoke 重定向接入。 |
| 64 | 读档仅按种子启动丢失抽样→序列化恢复随机流 | 未实现 | 高 | 在 `SnapshotBegin` / `SessionStart` 协议包（及离线读档旁路 `.coopmeta`）中附带 `SyncedGlobal / Aux / DXLevel.Random` 的完整 MT19937 内部状态（每流 ~2.5KB），加载完成后反射写回。 |
| 65 | 读档重建地形消耗随机/改编号→恢复地形随机态+原编号 | 未实现 | 低/中 | 参照 `LoadingLevel` + `DeterministicMapDrawerPatch` 做法：读档期把地形视觉重建隔离在独立 RNG 与 `0x8000...` 轨道中，避免改动原存档实体编号，无需完整重现地形随机态。 |
| 66 | 旧时钟折算帧号不符→恢复存档帧号/物理计数 | 未实现 | **高** | `docs/27` 已知读档按 `GameTime/30` 推算导致 `+3940 tick` 漂移且未恢复 `DXPhysicWorld.Iteration / NUpdates`；在快照包与存盘元数据中显式保存并恢复 `(IAIterationInt, GameTime, LastGameTimeIAUpdate, DXPhysicWorld.Iteration, DXPhysicWorld.NUpdates)`。 |
| 67 | 读档驻军槽位引用旧对象→按塔编号重绑 | 已实现 | 无需修复 | `NormalizeGarrisonedUnits`（`LockstepClock.cs:1214-1287`）已在读档/重载后按塔 ID 顺序清理驻军刚体并重排槽位；若仍发现 `UnitsInside` 含幽灵旧引用，补一次按 ID 查表重绑即可。 |
| 68 | 行为目标缓存指向上一场景→按编号查有效实体 | 未实现 | 高 | 在 `OnLevelLoadComplete` 归一化流程（类比 `NormalizeMovablesAndPhysicsState`）中遍历 `BData` / `CEntityWatcher` / `CAttacker` 的目标引用，按 `Entity.ID` 校验有效性并清理/重绑悬空引用。 |
| 69 | 多席位靠近污染建筑→近者同距按单位编号 | 未实现 | 高 | 反编译感染建筑/靠近污染触发逻辑，将候选单位遍历改为按 `(distSq, unit.ID)` 排序破平。 |

---

## 四、帧同步基础与预防性改造（#70–#85）

| # | 群友修复点 | 状态 | 可行性 | 本库现状 / 核查修正与修复建议 |
|---|---|---|---|---|
| 70 | 墙钟步进→固定30逻辑帧/12物理步 | 部分实现 | 无需修复/高 | `LockstepClock.cs:23` 已固定 `MsPerLogicTick = 33.333333333333336`（30Hz）+ 物理 12 步；建议把长期 `GameTime` 累加改为 `tick * (1000.0 / 30.0)` 乘法以防浮点尾数漂移（同时注意统一 `AGENTS.md` 中的 30ms 口径）。 |
| 71 | 多线程实体更新改共享写入顺序→串行更新 | 部分实现 | 高 | 已有 `DeterministicTaskPatch` 与 `TABCOOP_PARALLEL_WORKERS=1` 开关；`docs/27` 证实单独 workers=1 仍漂移，且全串行严重损伤后期 3 万僵尸帧率，不建议无证据一刀切取消 4 线程，应先做 `docs/27` 干净组合的二分定位。 |
| 72 | 迷雾跟绘制帧→逻辑帧末提交 | 部分实现 | 高 | `CMapWatcherOnSceneAddedPatch` + `FogAndWatcherSyncPatch` 已消除迷雾渲染时机对模拟的影响；复查其余迷雾刷新回调是否均已收口在逻辑帧末即可。 |
| 73 | 大厅开局参数变动→中继冻结/校验 | 部分实现 | 高 | `SessionStart`（`CoopSessionManager.cs:561-572`）已同步种子/ID/延迟/量化/workers/预设；补全“点击开局立即冻结大厅 UI 参数 + 首 tick 对初始全参做哈希核验”成本很低。 |
| 74 | 各端收到指令先后不一→按席位/序号排序 | 已实现 | 无需修复 | `CompareSymmetricTurnCommand`（`CoopSessionManager.cs:5874-5884`）已按 `(TargetSimTick, PlayerId, TraceId)` 严格排序；建议去掉 L5953 等处的 `if (IsMultiFactionActive)` 门控，令执政官模式同样无条件排序。 |
| 75 | 建造用普通实例化随机编号→封存指令帧按对局编号 | 部分实现 | 高 | 建造走 `NetCommand` 在确定性上下文回放并自动落入同步 `DXGuid.New`；复查地基/覆盖替换等附带实体是否全部不串轨。 |
| 76 | 建筑完工等绘制回调→逻辑帧执行 | 部分实现 | 中 | `PostMethods` 已在 tick 末排空；反编译核查是否有建筑完工效果（人口/光环/资源）绑在绘制动画结束回调，若有则迁移到逻辑进度 100% 时立即触发。 |
| 77 | 兵营训练完成异步入场随机编号→完工逻辑内顺序编号入场 | 部分实现 | 高 | `ScopedCommandCompletionIsolationPatch`（L9713-9753）已为 `Train` 完工分配按兵营 ID 隔离的 `0x6000...` 编号与 RNG 流并经 `PostMethodInvokeContextPatch` 透传；核查异步入场是否存在 1-tick 边界竞态即可。 |
| 78 | 欠费离队多同级→按等级再按ID | 部分实现 | 高 | 多阵营 `FactionContextManager.Execute8HourStepForPlayer`（`FactionContextManager.cs:910-913`）已实现 `Level asc, ID asc` 排序；把同款排序补丁到执政官单阵营原版 8h 欠费离队路径即可（极小改动）。 |
| 79 | 同帧胜负→场景变更提交后先判负再判胜 | 部分实现 | 高 | `LevelEndSyncPatch.cs` 采用房主权威广播 `PacketType.LevelEnded`；可在房主 `OnSimulationTickCompleted`（`PostMethods` 排空后）增加显式“先判负再判胜”结算门控。 |
| 80 | 多基地地图种子→大厅共同种子 | 已实现 | 无需修复 | 已强制大厅共同种子，实测同参建图比特一致。 |
| 81 | 脚本同帧多波尸潮→按文件顺序+种子洗牌 | 未实现 | 中 | 反编译自定义地图/战役脚本 `ZXLevelEvent` 触发队列，同 tick 多事件触发前按固定键（事件名/文件序/ID）排序，再以确定性流洗牌。 |
| 82 | 开局无主地形刚体无实体号→跳过排序 | 未实现 | **特殊-原生层（随 #63 一并解决）** | 实施 #63 原生 Chipmunk 排序时，对无主地形刚体（`GameEntity == null`）跳过排序或按固定创建序号排至末尾，与 #63 同一处实现。 |
| 83 | 绘制回调驱动联机帧→窗口循环单独调模拟 | 部分实现 | 中 | `RunHeadlessBackgroundPumpStep`（L4540-4573）已在渲染暂停时由 WinForms Timer 独立驱动模拟；完全脱离 `OnRender` 改造 `DXGame` 主循环风险高且收益有限，维持当前混合机制更稳妥。 |
| 84 | 浮点周期结束边界不一致→经济周期按整数帧向上取整 | 未实现 | 高 | 反编译 8 小时经济周期 / `CResourceGenerator` 周期浮点除法，改为按整数逻辑 tick 计数或向上取整判定边界（与 `Patch_CResourceGenerator_PreserveCounterOnLoad` 协同）。 |
| 85 | 高难度增量刷高级感染者改建图随机→增量独立种子 | 未实现 | 高 | 反编译高难度增量刷高级感染者循环（参见 `SurvivalBalancePatch.cs` / `MultiBaseMapGenerator.cs`），前后包一层独立派生 `DXRandom(EffectiveLoadSeed ^ const)`，防止改写主建图 RNG 序列。 |

---

## 统计（复核后）
- **已实现（19 条）**：#2、#3、#4、#5、#6、#7、#9、#11、#14、#22、#23、#36、#40、#44、#49、#50、#67、#74、#80
- **部分实现（40 条）**：#1、#10、#12、#13、#15、#16、#18、#20、#21、#24、#25、#26、#27、#28、#29、#30、#31、#32、#39、#41、#42、#43、#47、#48、#51、#52、#53、#54、#58、#60、#70、#71、#72、#73、#75、#76、#77、#78、#79、#83
- **未实现（26 条）**：#8、#17、#19、#33、#34、#35、#37、#38、#45、#46、#55、#56、#57、#59、#61、#62、#63、#64、#65、#66、#68、#69、#81、#82、#84、#85

---

## 推荐修复优先级路线图（ROI 排序）

1. **P0 — 直击当前实测漂移（`docs/27`）**
   - **#63 + #82（原生 Chipmunk 接触/刚体顺序）**：评估“自编开源 Chipmunk2D 7.x（带 body/arbiter 稳定排序）+ Harmony 重定向 `DXPhysicsNative` P/Invoke”或接入群友原生补丁；同时先对 `docs/27` L444-453 已得 3/3 干净组合做二分，确认是否叠加 `M1/M3/M4/M5B/M6/quant`。
   - **#66 + #64（读档 tick/物理计数 + MT19937 随机态恢复）**：消除 `+3940 tick` 漂移与读档后 RNG 相位丢失。
2. **P1 — 高可行、高确定性收益（单点 Harmony 补丁可批量清完）**
   - **Tie-break 补齐**：#57（AOE 目标按 ID）、#54（全图索敌/拦路墙按 ID）、#61（搜仓库按 ID）、#58（巢穴连锁增援按 ID）、#56（同帧反击按 ID）、#60（`SysColonists` 动态重建排序）、#74（去掉执政官排序门控）、#78（执政官单阵营补欠费离队排序）。
   - **随机/ID 边角补洞**：#12（修正 `Raven` 改走 `VisualVfxContext`）、#15/#16/#17/#19/#85、#68（读档目标引用校验）、#84（经济周期整数帧化）。
3. **P2 — 时机边界与多阵营健壮性**
   - 先反编译核实 #24/#25/#28/#29/#30/#31/#34/#45/#46/#76 是否真正绑定渲染动画回调；优先通过“逻辑 tick 末统一排空 `PostMethods` + 禁止非异步帧渲染间隙插队”一揽子兜底。
   - 补齐 #51/#52/#53/#62/#69/#73/#79/#81。
4. **验证纪律（按 `AGENTS.md`）**
   - 任何修复测试前必先查日志确认补丁加载且目标路径实际命中；测试遇首次 RawFP（排除 `rngR`）差异即停；宣称干净至少做 **3 次同参重复** 并保留完整归档日志。
