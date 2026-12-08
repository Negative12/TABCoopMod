# 29 — 帧同步确定性漏洞全量审计（85 项基线核对）与后续推进计划

> **编写日期**: 2026-12-08（已同步 `v0.3.1+` Stage A~C 全套确定性修复、存读档对齐补强与终验结果）  
> **核对来源**: [`其他研究记录/联机帧同步确定性修复汇总.md`](其他研究记录/联机帧同步确定性修复汇总.md)（85 项社区源码级修复清单）、[`其他研究记录/28_PEER_SYNC_CHECKLIST_20261208.md`](其他研究记录/28_PEER_SYNC_CHECKLIST_20261208.md)（旧版三态核对草稿），并与 [`28_FULL_NATURAL_MATCH_STRESS_AND_DRIFT_AUDIT.md`](28_FULL_NATURAL_MATCH_STRESS_AND_DRIFT_AUDIT.md)（2P 执政官全自然长局时序取证）及 [`06_PROJECT_STATUS.md`](06_PROJECT_STATUS.md)（`v0.3.1+` 项目总览）交叉对齐。

---

## 1. 审计总览与对旧核对草稿的纠偏结论

群友代码库具备直接修改游戏托管源码与重新编译 C++ `cpSpaceStep.cpp` 的前提，其 85 项改造偏“逐子系统独立随机流 + 源码级全局延迟变更队列”。本库受**无损注入铁律**约束（严禁修改磁盘上 `TheyAreBillions.exe` / `DXVision.dll` 字节），采用 **AppDomainManager + HarmonyX 运行时沙盒（SplitMix64 作用域流 + 四轨 `DXGuid` + 帧末 `PostMethods` 统一排空）+ 原生存档流 `Auto-resync` 自愈** 路线实现等价锁步。

对当前 **`v0.3.1+`（Stage A~C 闭环后）** 实际代码与关键游戏类反编译验证后，**85 项同步偏移来源的实际覆盖情况**为：

| 分类 | 数量 | 编号清单（对应《联机帧同步确定性修复汇总》#1–#85） | 核心说明 |
| :--- | :---: | :--- | :--- |
| **一、已定位并彻底 / 等价修复** | **47 项** | `#1–#9, #11, #12, #14, #17, #19, #20, #22, #23, #34, #36, #40, #42–#44, #47, #49–#53, #55–#57, #60, #64, #66–#75, #78, #80, #83` | Stage A~C 补齐了火焰/AOE/全图选组/反击/拦路墙/殖民工作列表/8h离队/全模式指令排序及 `DeterministicSavePayload` v7 存读档精还原 |
| **二、部分覆盖 / 替代机制缓解但仍有缺口** | **26 项** | `#10, #13, #15, #16, #18, #21, #24–#33, #39, #41, #48, #54, #58, #59, #76, #77, #79, #82` | 依赖 `PostMethods` 帧末兜底、本地 `0x8000...` 视觉轨隔离、或常规/近距已修而全图极边缘分支尚未拆写 |
| **三、目前尚未被发现或尚未修复** | **12 项** | `#35, #37, #38, #45, #46, #61, #62, #63, #65, #81, #84, #85` | 代码库尚无对应改写（含原生 Chipmunk `cpSpaceStep` 接触序 `#63`、木墙/城门建造销毁、地形重演与脚本/浮点次要项，均经实测评估可按需留置） |

### 1.1 对旧草稿 `28_PEER_SYNC_CHECKLIST_20261208.md` 的关键纠偏

该草稿成文于旧版本（且引用了本库不存在的 `docs/27_REPLAY_FROM_SAVE_AND_MAPREGEN_20261206.md`），对照当前 `v0.3.1` 代码有以下 5 项重大实锤纠偏：

1. **#52（流场同距同席位按格索引破平）已实装**：旧草稿标“部分实现”。当前 [`BuildFlowFieldCore`](../src/TABCoopMod/Determinism/LockstepClock.03_Pathfinding.cs#L543-L703) 已显式把最小堆键编码为 `((ulong)(uint)dist << 20) | (uint)ni`，严格以格索引 `ni` 破平。
2. **#69（`CNeutralJoinable` 多席位同时靠近归属）已实装**：旧草稿标“未实现”。当前 [`Patch_CNeutralJoinable_PropagateOwner`](../src/TABCoopMod/Patches/FactionOwnershipPatches.cs#L676-L754) 已按距离最近 + `u.ID < bestId` 破平选主。
3. **#17（`DoomBuilding` 遗迹掉落）实际已修复**：旧草稿标“未实现”。反编译 `ZX.Entities.DoomBuildingSmall` 确认随机抽样（`DXRandom.Global.Next(100)` + `CreateInstance()`）全部位于 `get_EntitiesToCreateOnDestroy`；而 [`ScopedEntityAndComponentRngPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2001-L2022) 与 [`ScopedSpawnerGuidIsolationPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2090-L2111) 已覆盖 `DoomBuildingLarge/Medium/Small` 及全部 `ZXEntity` 子类 `get_EntitiesToCreateOnDestroy`。
4. **#3 / #9 / #27（巢穴 / 地道 / 建筑感染刷怪）在 `v0.3.1` 大幅加固**：新增 [`WorldSpawnSchedulePatches.cs`](../src/TABCoopMod/Patches/WorldSpawnSchedulePatches.cs)（`WorldSpawnScheduler` + `NetCommandType.ScheduledWorldSpawn (18)`）将巢穴、地道与非 CC 建筑感染爆发收口至统一锁步计划帧，并附带 `BossTickSnapshot` 根除 `BOSS_INTENT` 首波漂移。
5. **Stage B 彻底根除反向漏洞 —— #19/#34 火焰 (`ZX.Entities.Fire`)**：
   - 旧版（`v0.3.1` 修复前）将 `Fire` 误划入 `kind = 2`（`0x8000...` 本地视觉轨）且受 `SceneObject.Opacity <= 0f` 销毁 `TrapPetrol`；
   - **Stage B 已完成闭环修复**：[`DXEntityOnPoolNewPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L1650) 将 `Fire` 移回 `kind = 1`（`0x4000...` 同步轨）并在 [`StateHasher`](../src/TABCoopMod/Determinism/StateHasher.cs#L302) 重新纳入 `FlagProjectile` 校验；新增 [`FireOnDisposedFromPoolDeterministicPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2584) 与 [`FireOnUpdateDeterministicPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2607-L2766) 将 `TrapPetrol` 清理改为确定性 **34-tick** 逻辑倒计时，并将 `GetEntitiesInCircle` 伤害/蔓延目标按 `Entity.ID` 降序排序（配合原生逆序循环实现 ID 升序生效）。

---

## 2. 全量 85 项核对台账（`v0.3.1` 实证状态）

> 状态记号：**✅ 已修复**（已定位且完整/等价覆盖）、**🟡 部分覆盖**（替代缓解但仍有已知缺口）、**❌ 未修复**（尚未发现或尚未处理）。

### 2.1 一、随机源与实体编号（#1–#22）

| # | 偏移来源简述 | 当前状态 | `TABCoopMod` 现状、关键符号与缺口核查 |
| :---: | :--- | :---: | :--- |
| **1** | 新单位取随机编号→创建时按序编号 | **✅ 已修复** | [`DXGuid_New_Prefix`](../src/TABCoopMod/Determinism/LockstepClock.02_SandboxAndVisualPatches.cs#L25-L37) + 确定性序列号 & 分轨计数器，双端创建同 ID |
| **2** | 对象池返回箭矢编号各端不同→分配对局编号 | **✅ 已修复** | [`DXEntityOnPoolNewPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L1586-L1680)（`kind=1` -> `0x4000...`）、`ProjectileCtorGuidIsolationPatch`、`DXEntityCloneGuidSymmetryPatch`、`ProyectileLoadPreservePatch` |
| **3** | 感染派生用全局随机→感染随机流 | **✅ 已修复** | `ScopedEntityAndComponentRngPatch` + `ScopedSpawnerGuidIsolationPatch` 覆盖 `ZXEntity.SpawnInfectedUnits` / `InfectedHole` / `DoomBuilding*`，`v0.3.1` 由 [`WorldSpawnSchedulePatches.cs`](../src/TABCoopMod/Patches/WorldSpawnSchedulePatches.cs#L1172-L1194) 锁步化 |
| **4** | 并行建图争抢随机与入场顺序→按固定行序 | **✅ 已修复** | [`DeterministicMapDrawerPatch` / `DeterministicTaskPatch`](../src/TABCoopMod/Determinism/DeterministicTaskPatch.cs#L18-L327) 串行化 `DXHelper_Task`；`MultiBaseMapGenerator` 全单线程 `Mix64` |
| **5** | 本机草簇画质改变随机消耗→隔离密度 | **✅ 已修复** | [`DeterministicTaskPatch.cs`](../src/TABCoopMod/Determinism/DeterministicTaskPatch.cs#L96-L174) 设 `TemplateGrassHerb.CacheWorldPosition = false` 并隔离草簇 RNG 与 `VisualVfxContext` |
| **6** | 尸潮缩放时间用全局随机→事件随机流 | **✅ 已修复** | [`ScopedLevelEventRngPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2337-L2395) 显式覆盖 `ScaleTime` 等 5 个 `ZXLevelEvent` 方法并按事件 ID 分流 |
| **7** | 尸潮落点与模板取共享随机→请求种子顺序号 | **✅ 已修复** | `CUnitGenerator.Update` 同时接入 `ScopedEntityAndComponentRngPatch`（L1990）与 `ScopedSpawnerGuidIsolationPatch`（L2082） |
| **8** | 尸潮小地图标记用随机号→对局关联编号 | **✅ 已修复** | `ZXLevelEvent.Trigger` 已受 `ScopedLevelEventRngPatch`（SplitMix64 + `0x6000...` 桶）覆盖，`ZXMapEvent` 与 `OMessageQueue` 由 [`VisualVfxIsolationPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L760-L774) 隔入 `0x8000...` |
| **9** | 巢穴刷怪数量/兵种/落点→感染流顺序号 | **✅ 已修复** | `CInfectionNest.OnUpdate / GenerateUnits` 已双接入 RNG/ID 隔离，且 `v0.3.1` [`Patch_CInfectionNest_*_Scheduled`](../src/TABCoopMod/Patches/WorldSpawnSchedulePatches.cs#L1069-L1149) 升级为 `ScheduledWorldSpawn (18)` |
| **10** | 噪声阈值抽样受全局流干扰→独立威胁流 | **🟡 部分覆盖** | 逻辑拍走 Synced 流且 [`Patch_ZXEntity_NoiseGate_Scheduled`](../src/TABCoopMod/Patches/WorldSpawnSchedulePatches.cs#L1197-L1218) 由 Host 主控 `InfectedHole` 噪声（Boss 双端同算）；通用 `DetectCellWithActivity` 未单拆实体流 |
| **11** | 命中点燃概率 (`BurnFactor`) 受全局干扰 | **✅ 已修复** | [`ScopedCommandDamageRngPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2246-L2291) 按 `(executor.ID, target.ID)` 拆出伤害子流 |
| **12** | 乌鸦 (`CBird`) 高度与航线消耗全局随机 | **✅ 已修复** | `VisualVfxIsolationPatch`（[`LockstepClock.04#L785-L795`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L785-L795)）直接覆盖 `CBird.StartFlight / GetRandomHeight`，在加载期与关闭 LOD 时均隔入本地视觉流 |
| **13** | 居民模板实例化消耗全局随机 | **🟡 部分覆盖** | `Colonist` 隔入 `0x8000...` 本地轨，[`VisualVfxIsolationPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L778-L783) 包 `Building.SpawnColonists`，[`DwellingTrainSyncGuardPatch`](../src/TABCoopMod/Patches/DwellingTrainSyncGuardPatch.cs) 与 `L2000` 覆 `Dwelling.GetColonistStartPos`；其余 `Colonist` 路径依赖运行外层包装 |
| **14** | 随机居民编号使分帧不同→序列编号 | **✅ 已修复** | `DXEntityOnPoolNewPatch`（L1634）与 `VisualVfxIsolationPatch`（L778）隔离装饰居民进 `0x8000...` 轨道，`StateHasher`（L299）不纳入计算 |
| **15** | 客栈 (`TheInn`) 阵容从共享随机抽取 | **🟡 部分覆盖** | `TheInn.OnUpdate` 已覆于 `ScopedEntityAndComponentRngPatch`（L1996）且 [`SeedLevelRandom`](../src/TABCoopMod/Core/GameBridge.02_CoreAndDeterminism.cs#L1597-L1615) 同步 `ZXGameState.Random`；非 `OnUpdate` 刷新口未核查 |
| **16** | 佣兵 (`ContractMercenary`) 随机号和落点 | **🟡 部分覆盖** | `TheInn.OnUpdate` 在 `ScopedSpawnerGuidIsolationPatch`（L2085）且 `ContractMercenary` 走 `NetCommand` 与 [`FactionOwnershipPatches`](../src/TABCoopMod/Patches/FactionOwnershipPatches.cs#L358-L480) 作用域修复，未针对雇佣出兵格单独重锁桶 |
| **17** | 遗迹 (`DoomBuilding`) 掉落全局随机 | **✅ 已修复** | 反编译证实 `DoomBuildingSmall.get_EntitiesToCreateOnDestroy` 执行随机抽取与实例化，已被 [`L2001-L2022` & `L2090-L2111`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2001-L2111) 完整覆盖 |
| **18** | 居民等待和工作格共用随机 | **🟡 部分覆盖** | [`ZXBehaviourRunRngScopePatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L1945) 对 `0x8000...` 居民直接跳过；靠 `ZombieSimulationLodManager` 在 `OnUpdate` 包 `VisualVfxContext` 缓解 |
| **19** | 火焰 (`Fire`) 和爆炸 (`ZXExplosion`) 随机号 | **✅ 已修复** | [`DXEntityOnPoolNewPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L1649-L1655)（`kind=1` -> `0x4000...` 同步轨）已同时覆盖 `ZXExplosion` 与 `Fire`，并在 [`StateHasher`](../src/TABCoopMod/Determinism/StateHasher.cs#L300-L303) 纳入 `FlagProjectile` 校验 |
| **20** | 加载线程播种致模拟线程沿用旧序列 | **✅ 已修复** | [`EnsureBehaviourRandomOnCurrentThread`](../src/TABCoopMod/Determinism/LockstepClock.01_CoreAndWorker.cs#L1044-L1065) 用 `_behaviourResetGeneration` 强绑定工作线程 TLS `_GlobalRandom`，叠加 `ResetSyncedRandomStreamsForInitLevel` |
| **21** | 视觉动画/灯/履带消耗模拟随机数 | **🟡 部分覆盖** | 已覆 `AudioRngIsolationPatch`、`VisualVfxIsolationPatch` 与 `CRotatingEngine.OnUpdate`（L1993）；极少数冷门灯效/粒子未全量逐帧调用栈普查 |
| **22** | 树木位置偏移消耗全局随机→建图流 | **✅ 已修复** | 位于 [`DeterministicMapDrawerPatch`](../src/TABCoopMod/Determinism/DeterministicTaskPatch.cs#L18-L174) 串行化建图作用域内，重抽双次一致 |

---

### 2.2 二、模拟时机与本机状态（#23–#48）

> 共性说明（#24–#33, #76, #77）：本库通过 [`WaitForGameLogic_Postfix`](../src/TABCoopMod/Determinism/LockstepClock.02_SandboxAndVisualPatches.cs#L994-L996) + `PostMethodInvokeContextPatch` + `PostMethodExecuteAsyncGuardPatch` 在每个逻辑 tick 末确定性排空 `PostMethods_OnFinishFrame / OnSafeLogicAndDrawing / OnStartFrame`。

| # | 偏移来源简述 | 当前状态 | `TABCoopMod` 现状、关键符号与缺口核查 |
| :---: | :--- | :---: | :--- |
| **23** | 单位移动读上次绘制动画相位 | **✅ 已修复** | [`CMovableSpriteProgressSyncPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L266-L476) 按逻辑时钟 `LastGameTimeIAUpdate` 重算 `CSprite.AnimProgress` |
| **24** | 建筑感染随绘制生效→逻辑帧队列 | **🟡 部分覆盖** | `PostMethods` 拍末统一排空 + `v0.3.1` [`Patch_ZXEntity_SpawnInfectedUnits_Scheduled`](../src/TABCoopMod/Patches/WorldSpawnSchedulePatches.cs#L1172-L1194)；未拆解原版动画回调 |
| **25** | 爆炸 (`ZXExplosion`) 入退场受显示帧影响 | **🟡 部分覆盖** | 反编译证实 `ZXExplosion.Spawn`/`OnUpdate` 通过 `InvokeOnStartFrame` 入退场并受 `PostMethods` 排空与 `0x4000...` 约束；未全盘脱离 `DXAnimation` 时长钩子 |
| **26** | 尸体由绘制回调清理，补帧早晚不同 | **🟡 部分覆盖** | `DXEntityOnPoolNewPatch` 清复用残余状态 + [`StateHasher`](../src/TABCoopMod/Determinism/StateHasher.cs#L344-L347) 忽略死尸；未将尸体清理从渲染动画倒计时改为纯逻辑 tick |
| **27** | 尸潮和巢穴出怪曾等绘制回调入场 | **🟡 部分覆盖** | `InvokeOnStartFrame` 由 `PostMethods` 排空 + `v0.3.1` [`WorldSpawnScheduler`](../src/TABCoopMod/Patches/WorldSpawnSchedulePatches.cs#L45-L120) 锁定生成批次；非异步渲染插队窗口边界仍需守严 |
| **28** | 投射物绘制帧入场或回收时机不同 | **🟡 部分覆盖** | 受 `PostMethods` 拍末排空 + `ProyectileLoadPreservePatch`（L151）+ `0x4000...` 轨道控制；未验证所有投射物命中是否完全隔绝插值坐标 |
| **29** | 进塔席位/高度等绘制刷新→物理回调 | **🟡 部分覆盖** | `CUnitsHolder.LayoutUnits` 已纳入 `ScopedSpawnerGuidIsolationPatch`（L2089）+ `NormalizeGarrisonedUnits`；未强制把进塔禁用刚体并入同一逻辑帧末 |
| **30** | 出塔后绘制回调还能改碰撞/布位 | **🟡 部分覆盖** | 一键撤塔走 `TowerGarrisonManager` + `CommandExecutor`；原生右键出塔依赖 `PostMethods` 排空而非回放后即刻单点刷新 |
| **31** | 升级完成与建筑替换受绘制时机影响 | **🟡 部分覆盖** | `ScopedCommandCompletionIsolationPatch` + `PostMethods` 排空覆盖升级完工，未单独在完工点同步立即替换实例 |
| **32** | 居民按绘制帧入场回收→逻辑集中 | **🟡 部分覆盖** | 通过 `0x8000...` 本地轨道 + `CosmeticColonistSpawnThrottlePatch` 视口节流规避，未采用全局逻辑集中队列 |
| **33** | 遗迹掉落异步入场致拾取时机不同 | **🟡 部分覆盖** | 依赖 `PostMethods` 拍末统一排空落地，未专门核查 `CLife` 掉落与拾取同拍竞态 |
| **34** | 火焰依赖绘制回调入场清理 | **✅ 已修复** | [`FireOnDisposedFromPoolDeterministicPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2584-L2597) + [`FireOnUpdateDeterministicPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2607-L2766) 用确定性 34-tick 倒计时替代 `SceneObject.Opacity <= 0f` 释放 `Fire` 并销毁 `TrapPetrol` |
| **35** | 死亡动画绘制回写单位模拟高度 | **❌ 未修复** | 未做 `DeathDrawingLift` 独立渲染高度剥离，渲染插值若改动逻辑 `H` 尚无前缀拦截 |
| **36** | 跨局沿用原生物理空间或计时 | **✅ 已修复** | [`DXPhysicWorldClearPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L1361-L1393) 与 `ZXGameResetWorldStatePatch` 销毁重建 `cpSpace` 并清 `DXEntityPool / DXPool / Iteration` |
| **37** | 资源格由视觉对象创建时登记 | **❌ 未修复** | 未改写 `CTerrainResource` 运行期登记逻辑（依赖开局一致地图与快照兜底） |
| **38** | 平面场景对象尺寸回写实体范围 | **❌ 未修复** | 已隔离 `CSpritePullIsolationPatch` 与 `RenderVisualInterpolationPatch`，但未专门拦截平面对象 `UpdateArea` 回写 `Entity.Area` |
| **39** | 望远镜全图揭示依赖绘制回调 | **🟡 部分覆盖** | [`LevelStateShowFullMapSyncPatch`](../src/TABCoopMod/Determinism/LockstepClock.05_SpatialGridsAndActiveList.cs#L519) 与 [`Patch_Structure_WonderCompletion`](../src/TABCoopMod/Patches/FactionEconomyAndWonderPatches.cs#L1709) 已使奇观望远镜 100% 完工时直接逻辑置 `ShowFullMap=true`；未核查 CC 其他非奇观绘制触发入口 |
| **40** | 本机迷雾与阴影影响探索与僵尸更新 | **✅ 已修复** | [`FogAndWatcherSyncPatch.cs`](../src/TABCoopMod/Determinism/FogAndWatcherSyncPatch.cs#L25-L601) 改写 `CMapWatcher`、`ZXBehaviour` 视野门控与 `Zombie.OnUpdate` 依赖为共享 `ShowFullMap` 与粗网格 |
| **41** | 本机弹出菜单跳过玩法系统更新 | **🟡 部分覆盖** | 采用 [`Patch_LevelSys_OpenGameMenu`](../src/TABCoopMod/Patches/PauseAndSpeedInputPatch.cs#L137-L179)“先同步暂停再开 ESC 菜单”及 [`MayorSyncPatch`](../src/TABCoopMod/Patches/MayorSyncPatch.cs) 冻结市长弹窗，未允许单人独立打开不暂停局势的菜单 |
| **42** | 最小化或失焦停帧→后台定时消费帧 | **✅ 已修复** | [`BackgroundPump` / `RunHeadlessBackgroundPumpStep`](../src/TABCoopMod/Determinism/LockstepClock.02_SandboxAndVisualPatches.cs#L1461-L1581) 使用 16ms Timer 在最小化/失焦时继续推进联机逻辑步 |
| **43** | 建筑经济加成随绘制计数更新 | **✅ 已修复** | [`Patch_ZXLevelState_Determinism_EnhancerCacheReset`](../src/TABCoopMod/Patches/FactionEconomyAndWonderPatches.cs#L215-L295) `Prefix` 已在全确定性模式（执政官 + 多阵营）8h 结算前统一调用 `InvalidateAllBuildingsEnhancerCache()` |
| **44** | 农民工作格受作物视觉入场影响 | **✅ 已修复** | [`DeterministicFarmerTargetPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L592-L718) 替换为固定坐标顺序遍历逻辑草格 |
| **45** | 木墙销毁随绘制释放阻挡→逻辑帧末 | **❌ 未修复** | 未针对木墙/建筑 `Dispose` 清 `DXWorldGrid` 阻挡做逻辑拍末原子延迟清理（仅部分依赖 `PostMethods_OnStartFrame` 排空） |
| **46** | 城门 (`Gate`) 建造动画重建碰撞体 | **❌ 未修复** | 反编译 `ZX.Entities.Gate` 证实 `#=zjW0eE04hU68t()` 与 `OnUpdateSceneObjectParallel` 仍走原版；本库无专门补丁（仅靠开/关门在逻辑 `IsIAFrameModule(10)` 缓解） |
| **47** | 禁本地暂停，由中继封帧标记暂停边界 | **✅ 已修复** | [`PauseSyncController`](../src/TABCoopMod/Sync/PauseSyncController.cs) + [`PauseAndSpeedInputPatch`](../src/TABCoopMod/Patches/PauseAndSpeedInputPatch.cs) 禁本地暂停，[`CoopSessionManager.04`](../src/TABCoopMod/Sync/CoopSessionManager.04_TurnLoopAndFastSync.cs#L766-L779) 含 `_hostSealedPauseAtTick` 封帧 |
| **48** | 暂停后指令集中提交额度→顺延后续帧 | **🟡 部分覆盖** | [`FlushPausedTurnCommands`](../src/TABCoopMod/Sync/CoopSessionManager.03_SnapshotsAndLevelLifecycle.cs#L1216-L1251) 在暂停期即时按批执行，但未设单批上限，且受 #74 执政官排序门控影响 |

---

### 2.3 三、同帧处理顺序与读档（#49–#69）

| # | 偏移来源简述 | 当前状态 | `TABCoopMod` 现状、关键符号与缺口核查 |
| :---: | :--- | :---: | :--- |
| **49** | 缺电调度绘制帧触发→逻辑帧逐席 | **✅ 已修复** | [`Patch_SystemForBuildings_EnergyDisable_MultiFaction`](../src/TABCoopMod/Patches/FactionEconomyAndWonderPatches.cs#L2403-L2700) 阻断渲染线程停机 |
| **50** | 建筑耗电相同时按实体编号第二排序 | **✅ 已修复** | 同上，排序键 `b.EngNeed.CompareTo(a.EngNeed)` 后接 `a.Bldg.ID.CompareTo(b.Bldg.ID)` |
| **51** | 多 CC 可达代价相同统一选低席位 | **✅ 已修复** | [`PickTargetCommandCenterForZombie`](../src/TABCoopMod/Sync/FactionOwnershipTracker.cs#L1320-L1356) 与 [`SelectNearestCommandCenterIndex`](../src/TABCoopMod/Sync/FactionOwnershipTracker.cs#L1362-L1394) 近距等距严格按 `(PlayerId asc, CC.ID asc)` 破平，远距（`>35` 格）按 `zombie.ID % ccs.Count` 分流 |
| **52** | 流场同距同席位按格索引破平出队 | **✅ 已修复** | [`BuildFlowFieldCore`](../src/TABCoopMod/Determinism/LockstepClock.03_Pathfinding.cs#L543-L703) 使用 `((ulong)(uint)dist << 20) | (uint)ni` 最小堆键按格索引破平 |
| **53** | 拾取物 (`PickableItem`) 按距/编号择唯一 | **✅ 已修复** | [`PickableItemOnUpdateDeterministicSortPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2857-L2869) + [`SortPickableCandidatesByDistSqAndId`](../src/TABCoopMod/Core/GameBridge.02_CoreAndDeterminism.cs#L1412) 按 `(distSq asc, Entity.ID asc)` 排序并转 `PickupItem (14)` 锁步执行 |
| **54** | 全图索敌/找拦路墙同距取较小编号 | **🟡 部分覆盖** | [`CEntityWatcherDeterministicSortPatch`](../src/TABCoopMod/Determinism/FogAndWatcherSyncPatch.cs#L850-L1253)（常规索敌 + [`FindDefensiveStructureDeterministic`](../src/TABCoopMod/Determinism/FogAndWatcherSyncPatch.cs#L1107-L1149) 拦路墙破平）、[`CEntityWatcherAlertOnAttackDeterministicPatch`](../src/TABCoopMod/Determinism/FogAndWatcherSyncPatch.cs#L1260-L1268) 与 [`DXWorldGridSetNewCellForDeterministicPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2842-L2850) 已按 ID 破平；仅通用 `GetNearestEnemyOnWholeMap` 未另行拆写 |
| **55** | 全图追击读本机编组→从自身格搜索 | **✅ 已修复** | [`LevelStateSelectionGroupsDeterministicPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2549-L2578) 在 `ZXBehaviour.Run()` 期间拦截 `GetSelectionGroups()` 返回空数组，保留 HUD/热键本地编队 100% 独立 |
| **56** | 同时受击感染者反击通知先后→按 ID | **✅ 已修复** | [`ZombieOnAttackedDeterministicSortPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2827-L2835) 将 `Zombie.OnAttacked` 唤醒列表按 `Entity.ID` 升序排序，配合 `AlertOnAttack` 拦路墙破平 |
| **57** | 范围攻击/爆炸/火焰按目标 ID 结算 | **✅ 已修复** | [`ZXCommandGetTargetsDeterministicPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2775-L2784)、[`ZXExplosionDeterministicSortPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2790-L2802)、[`ShockingTowerDeterministicSortPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2808-L2820) 与 [`FireOnUpdateDeterministicPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2607-L2766) 完整覆平 AOE/爆炸/电塔/火焰序 |
| **58** | 巢穴受击连锁召增援按巢穴编号序 | **🟡 部分覆盖** | `v0.3.1` [`Patch_CInfectionNest_OnMessage_Scheduled`](../src/TABCoopMod/Patches/WorldSpawnSchedulePatches.cs#L1087-L1111) 已锁步调度刷怪，但连锁唤醒周围巢穴遍历自身尚未按 `nest.ID` 排序 |
| **59** | 多住宅同帧增减居民按住宅/居民号 | **🟡 部分覆盖** | 通过 `Colonist` `0x8000...` 本地轨道规避同步影响，未按住宅/居民编号排序重构人口遍历 |
| **60** | 居民选工作建筑依赖共享遍历顺序 | **✅ 已修复** | 除加载期 [`ResetColonistSystem`](../src/TABCoopMod/Determinism/LockstepClock.01_CoreAndWorker.cs#L1259-L1282) 外，新增 [`SysColonistsRebuildOrderPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2454-L2471) 在每 60t `UpdateWorkingBuildings()` 结束即按 ID 重排 |
| **61** | 仓库与避难建筑多同距候选→按建筑号 | **❌ 未修复** | 未拦截 `GetNearestStore` / `GetNearestNonInfectedBuilding` 按 `(distSq, building.ID)` 破平 |
| **62** | 多基地居民选本机席位 CC→按住宅席位 | **❌ 未修复** | 反编译 `SysColonists` 兜底仍读全局 `CurrentCommandCenter`，目前依赖 `Colonist` `0x8000...` 与视口外短距离剪枝隔离风险 |
| **63** | 原生碰撞接触顺序随刚体遍历变化 | **❌ 未修复** | 受不改磁盘 DLL 约束，运行期 `DXPhysicsNative.dll` 内部 `cpSpaceStep` 刚体/arbiter 遍历顺序仍无确定性重排（仅加载期 `SortEntitiesById` + 步末量化；关联 `docs/28` P1） |
| **64** | 读档恢复 `MT19937` 完整随机流状态 | **✅ 已修复** | [`DeterministicSavePayload`](../src/TABCoopMod/Determinism/LockstepClock.01_CoreAndWorker.cs#L4220-L4449)（`v7`，`TABCoop_DetState`）完整序列化与还原 `SyncedGlobal / AuxGlobal / SyncedScene / LevelRandom / GameStateRandom / BehaviourRandoms / LevelEventRandoms` 全部 624 槽 `MT19937` 数组（L1 单测已验 `StageC_SavePayloadRoundTrip_Mt19937Restore_And_TieBreakers_AreDeterministic`） |
| **65** | 读档重建地形恢复地形随机态与编号 | **❌ 未修复** | 未按旧地形随机流完整重演，目前靠 `LoadingLevel` + `CalibrateEntityIdCounterFromLoadedLevel` 校准最大 ID 替代 |
| **66** | 旧时钟折算不符→恢复存档帧号与物理计数 | **✅ 已修复** | `DeterministicSavePayload` 持久化与恢复 `IAIteration / IAIterationInt / GameTime / LastGameTimeIAUpdate / LogicOrigin` 与 `DXPhysicWorld` `Iteration / NUpdates` 等计数；`ManualResync` 门禁实测 `tick 32958->32852` / `postTick 32863` 对称连续，消除 `+11.1%` 跳帧 |
| **67** | 读档驻军槽位引用旧对象→按塔号重绑 | **✅ 已修复** | [`NormalizeGarrisonedUnits`](../src/TABCoopMod/Determinism/LockstepClock.01_CoreAndWorker.cs#L1297-L1330) 按 `holder.Entity.ID` 升序清理残留刚体并重排槽位 |
| **68** | 行为目标缓存指向上一场景→按 ID 校 | **✅ 已修复** | [`NormalizeBehaviourAndWatcherTargets`](../src/TABCoopMod/Core/GameBridge.02_CoreAndDeterminism.cs#L2181-L2265) 清理失效 `CEntityWatcher / BData` 目标缓存；`DeterministicSavePayload` v6~v7 并保存/还原物理体、`CMovable`、全 `BData`（含 `SerialActionTarget` / `CmdTarget`）、`Proyectile`、`CRallyPoint.Path` 及 `_flowCache / _targetQueryCounts` 流场种子并修正 `InvalidateAllStage4Caches()` 加载时序 |
| **69** | 多席位同时靠近污染建筑归属不明 | **✅ 已修复** | [`Patch_CNeutralJoinable_PropagateOwner`](../src/TABCoopMod/Patches/FactionOwnershipPatches.cs#L676-L754) 按就近距离优先、同距 `u.ID < bestId` 破平 |

---

### 2.4 四、帧同步基础与预防性改造（#70–#85）

| # | 偏移来源简述 | 当前状态 | `TABCoopMod` 现状、关键符号与缺口核查 |
| :---: | :--- | :---: | :--- |
| **70** | 墙钟步进→固定 30 逻辑帧 / 12 物理步 | **✅ 已修复** | [`LockstepClock.01`](../src/TABCoopMod/Determinism/LockstepClock.01_CoreAndWorker.cs#L192-L257) 固定 `33.333333333333336ms` / `83.33333333333333ms` 并在 Stage C 接入 `AnchorLogicTimeOrigin` + 整数乘法步进 (`AdvanceStepDeterministicGameTime` / `FinalizeStepDeterministicGameTime`) |
| **71** | 多线程实体更新→固定模拟可控调度 | **✅ 已修复** | `DXGame.IsIADeterministic = true` 收归 `_TaskLogic` 顺序执行，[`DeterministicTaskPatch`](../src/TABCoopMod/Determinism/DeterministicTaskPatch.cs#L221-L327) 串行化建图与 Physics Loop 1，多线程仅限只读预计算/定片合并量化 |
| **72** | 迷雾跟绘制帧→统一逻辑帧末提交 | **✅ 已修复** | `CMapWatcherOnSceneAddedPatch` + `FogAndWatcherSyncPatch` + `LevelStateShowFullMapSyncPatch` 已剥离渲染迷雾时机 |
| **73** | 大厅参数冻结及校验初始状态后开局 | **✅ 已修复** | [`AreLobbySettingsLocked`](../src/TABCoopMod/Sync/CoopSessionManager.02_LobbyAndSessionSetup.cs#L53-L54) 配合 [`CoopLobbyWindow`](../src/TABCoopMod/UI/CoopLobbyWindow.cs#L1075) 冻结全部房间控件与操作，[`ComputeSessionStartConfigDigest`](../src/TABCoopMod/Sync/CoopSessionManager.03_SnapshotsAndLevelLifecycle.cs#L774-L894) 随 `SessionStart` 下发并在客机 [`L997-L1025`](../src/TABCoopMod/Sync/CoopSessionManager.03_SnapshotsAndLevelLifecycle.cs#L997-L1025) 执行 15 项全参 FNV-1a 校验 |
| **74** | 各端收令不一→按席位和序号排序 | **✅ 已修复** | [`CompareSymmetricTurnCommand`](../src/TABCoopMod/Sync/CoopSessionManager.04_TurnLoopAndFastSync.cs#L510) 已移除 `IsMultiFactionActive` 限制，[`L594`](../src/TABCoopMod/Sync/CoopSessionManager.04_TurnLoopAndFastSync.cs#L594) 与 [`L768`](../src/TABCoopMod/Sync/CoopSessionManager.04_TurnLoopAndFastSync.cs#L768) 对执政官与多阵营全模式统一强制排序 |
| **75** | 建造用普通实例化→指令帧按对局号创建 | **✅ 已修复** | 建筑放置经 `NetCommandType.PlaceBuilding (3)` 在确定性上下文回放并走 `DXGuid.New` 同步计数器 |
| **76** | 建筑完工等绘制回调→模拟帧执行 | **🟡 部分覆盖** | 依赖 `PostMethods` 拍末排空 + `ScopedCommandCompletionIsolationPatch` + `Patch_Structure_WonderCompletion`；未逐个排查非奇观建筑完工是否绑定绘制回调 |
| **77** | 兵营训练完成异步入场→完工顺序编号 | **🟡 部分覆盖** | `ScopedCommandCompletionIsolationPatch`（`0x6000...` 桶）+ `PostMethods` 排空，尚未显式消解全部异步动画过渡边界 |
| **78** | 欠费离队同级按等级再按编号决定顺序 | **✅ 已修复** | 多阵营 [`Execute8HourStepForPlayer`](../src/TABCoopMod/Sync/FactionContextManager.cs) 与全模式 [`Patch_ZXLevelState_Determinism_EnhancerCacheReset`](../src/TABCoopMod/Patches/FactionEconomyAndWonderPatches.cs#L215-L271)（`DeterministicOrderUnitsByLevelThenId`）已统一按 `(Level asc, ID asc)` 排序 |
| **79** | 同帧胜负先判负再判胜 | **🟡 部分覆盖** | [`LevelEndSyncPatch.cs`](../src/TABCoopMod/Patches/LevelEndSyncPatch.cs#L9-L120) 采用主机权威广播 + `AllBasesLost` 防提前判负，未添加同 tick“先判负后判胜”显式次序门控 |
| **80** | 多基地地图共用大厅共同种子 | **✅ 已修复** | 强制同步 `CurrentSessionSeed` 并由 [`MultiBaseMapGenerator`](../src/TABCoopMod/Sync/MultiBaseMapGenerator.cs#L118-L128) 使用确定性 `Mix64` |
| **81** | 脚本同帧多波尸潮按文件序+种子洗牌 | **❌ 未修复** | 未针对自定义图/战役脚本同拍触发多个 `ZXLevelEvent` 做触发排序与洗牌 |
| **82** | 开局无主地形刚体跳过排序防异常 | **🟡 部分覆盖** | 加载期 [`SortEntitiesById`](../src/TABCoopMod/Core/GameBridge.02_CoreAndDeterminism.cs#L1470-L1531) 已显式跳过并保留无 `GameEntity` 地形/城门刚体；但运行期原生 `cpSpaceStep` 排序（同 #63）未落地 |
| **83** | 窗口循环单独调用模拟防渲染拖慢 | **✅ 已修复** | [`BackgroundPump`](../src/TABCoopMod/Determinism/LockstepClock.02_SandboxAndVisualPatches.cs#L1461-L1581) 独立后台泵与 `FPS/TPS` 解耦追帧机制 |
| **84** | 经济周期浮点数按整数帧向上取整 | **❌ 未修复** | 未改写 `CBuildable / Technology / Train / Repair / CResourceGenerator / TheInn` 的浮点进度终点除法为整数 tick 计数 |
| **85** | 高难度增量高级感染者改用独立种子流 | **❌ 未修复** | [`SurvivalBalancePatch.cs`](../src/TABCoopMod/Patches/SurvivalBalancePatch.cs) 与 [`CoopBalanceManager.cs`](../src/TABCoopMod/Sync/CoopBalanceManager.cs) 未对原版高难度地图生成器内部增量刷高级感染者循环独立切流（双端因共种本身仍一致） |

---

## 3. 与当前 2P 长局实测痛点（[`docs/28`](28_FULL_NATURAL_MATCH_STRESS_AND_DRIFT_AUDIT.md)）的因果映射（Stage A~C 修复收口）

对照 [`28_FULL_NATURAL_MATCH_STRESS_AND_DRIFT_AUDIT.md`](28_FULL_NATURAL_MATCH_STRESS_AND_DRIFT_AUDIT.md) 记录的两轮 `archon2p` 7 万~11 万拍自然长局问题，Stage A~C 验证收口对照如下：

1. **`docs/28` [P1] 普通僵尸早期位移微偏 -> 已压平至 105k+ 拍零重载；原生 `cpSpaceStep` 仅影响“连续直跑 vs 读档重启”极端微差**：
   - *原现象*：Run #1 在 `t=2400 (D01)` 首现 `ZombieMediumB MaxDelta=0.3115`；Run #2 在 `t=36360` 偏移并在 `t=53640` 触发重载。
   - *Stage A~C 修复与验证*：修复 `#19/#34`（火焰）、`#54/#55/#56/#57`（AOE/反击/拦路墙/选组隔离）及 `#12/#43/#60/#74/#78` 后，`archon2p` 全自然长局实测跑通 **`105,979` ticks（`79.5 TPS`，`0` errors、`0` Auto-resync、`0` DESYNC、`0` `ID_DRIFT`）**；1000t 存读档对照亦彻底消除 `R125` 路径/流场分叉，通过 `PRE/POST DXPhysicWorld.Step()` 二分实证最后 1 员 `SoldierRegular` `0.116` 格差异源自原生 `cpSpaceStep()`（`#63`）在连续跑与重载 `cpSpace` 暖启 arbiter / `shapeIdCnt` 上的微差（联机双端走对称重载时不存在该差异）。
2. **`docs/28` [P2] 高压防线破防 / 连续感染时 `ID COUNTER DRIFT (delta=-1)` -> ✅ 已清零**：
   - 经火焰迁移回 `0x4000...` 同步轨与全模式 AOE/反击/全图选组确定性收敛，`archon2p` 105,979 拍长局 `ID_DRIFT = 0`。
3. **`docs/28` [P3] `CancelQueuedOrder` 陈旧队列索引越界 `[ERROR]` -> ✅ 已清零**：
   - [`GameBridge.TryCancelQueueSlotObject`](../src/TABCoopMod/Core/GameBridge.02_CoreAndDeterminism.cs#L1207-L1223) 加锁并校验 `slotIndex >= orders.Count` 安全忽略陈旧队列索引，重测实现 `0` `[ERROR]`。
4. **额外实证现象 —— 重载后 `IAIterationInt` 跳跃 `+11.1%`（`#66`）-> ✅ 已彻底消除**：
   - `DeterministicSavePayload` 持久化并精准恢复帧号、`GameTime` 与物理迭代计数，`ManualResync` 双端回退实测 `tick 32958->32852` / `postTick 32863/32863` 对称无跳变。

---

## 4. 后续推进计划安排（Stage A ~ Stage E 路线图与收口进度）

推进策略严守 `AGENTS.md` 无损注入铁律与门禁纪律：Stage A~C 已全数落地并完成回归验收；Stage D 经 1000t 对照与 `PRE/POST` 物理二分实证后评估为**按需留置**；当前重心收敛至 **Stage E 多阵营长局压测与跨机真网终验**。

### Stage A：低风险托管缺口与报错即时清零（✅ 已完成并验收）

- **已落地范围**：`docs/28` P3（`TryCancelQueueSlotObject` 越界保护）、`#74`（全模式 `CompareSymmetricTurnCommand`）、`#78`（全模式 8h 欠费离队 `(Level asc, ID asc)` 排序）、`#12`（`CBird` 移入 `VisualVfxIsolationPatch`）、`#60`（`SysColonistsRebuildOrderPatch` 60t 重建排序）、`#73`（`AreLobbySettingsLocked` + `ComputeSessionStartConfigDigest` 15 参开局校验）、`#43`（全确定性模式 `InvalidateAllBuildingsEnhancerCache`）。
- **验收结论**：`dotnet test` 全通、`1_Backup` / `6666_Backup` 回放 `identical`，`archon2p` 长局实测 `Errors = 0`。

### Stage B：火焰修轨、范围伤害按 ID 排序与 `ID COUNTER DRIFT` 堵漏（✅ 已完成并验收）

- **已落地范围**：`#19/#34`（`Fire` 移入 `0x4000...` 同步轨、`StateHasher` `FlagProjectile` 校验与 `FireOnUpdateDeterministicPatch` 34-tick 确定性倒计时销毁 `TrapPetrol`）、`#57`（`ZXCommandGetTargetsDeterministicPatch` / `ZXExplosionDeterministicSortPatch` / `ShockingTowerDeterministicSortPatch` / `FireOnUpdateDeterministicPatch`）、`#54/#55/#56`（`FindDefensiveStructureDeterministic` / `CEntityWatcherAlertOnAttackDeterministicPatch` / `DXWorldGridSetNewCellForDeterministicPatch` / `LevelStateSelectionGroupsDeterministicPatch` / `ZombieOnAttackedDeterministicSortPatch`）。
- **验收结论**：`archon2p` 全自然长局实测跑通 **`105,979` ticks（`79.5 TPS`、`0` errors、`0` Auto-resync、`0` DESYNC、`0` `ID_DRIFT`）**。

### Stage C：存读档精度对齐（`#66 + #64 + #68`）与经济/事件边角收口（✅ 已完成并验收）

- **已落地范围**：
  1. **`#66 + #70` 无损帧号、物理计数与整数乘法时钟**：[`DeterministicSavePayload`](../src/TABCoopMod/Determinism/LockstepClock.01_CoreAndWorker.cs#L4220) 持久化恢复 `IAIteration / IAIterationInt / GameTime / LastGameTimeIAUpdate / LogicOrigin` 与 `DXPhysicWorld` 迭代计数，并用 `AnchorLogicTimeOrigin` + 乘法步进消除尾差；
  2. **`#64` `MT19937` 状态保存与还原**：完整保存/还原全核心随机实例 624 槽 `MT19937` 状态数组（L1 单测覆盖）；
  3. **`#68 + #51/#53` 全量行为/寻路状态续连与次键破平**：[`DeterministicSavePayload`](../src/TABCoopMod/Determinism/LockstepClock.01_CoreAndWorker.cs#L4220)（`v7`）保留动态物理体、`CMovable`、全 `BData`（`SerialActionTarget` / `CmdTarget`）、`PhysicsType==None` `Proyectile`、`CRallyPoint.Path` 及 [`ExportFlowStateForSave`](../src/TABCoopMod/Determinism/LockstepClock.03_Pathfinding.cs) / `ImportFlowStateFromSave` 流场状态并修正 `InvalidateAllStage4Caches()` 加载时序，[`NormalizeBehaviourAndWatcherTargets`](../src/TABCoopMod/Core/GameBridge.02_CoreAndDeterminism.cs#L2181) 清理失效引用，[`SelectNearestCommandCenterIndex`](../src/TABCoopMod/Sync/FactionOwnershipTracker.cs#L1362) 与 [`PickableItemOnUpdateDeterministicSortPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2857) 补齐次键破平；`#81/#84/#85` 经评估暂不作侵入式改动。
- **验收结论**：
  - `verify_stage_c_resync_tick_continuity.ps1`：Host+Client 回环 `1_Backup` +900t@8x -> `ManualResync`（`tick 32958->32852` / `postTick 32863/32863`，零 `+11.1%` 跳帧）并继续 +180t，全程 `StateChecksum MATCH`、`0 [ERROR]`；
  - `verify_stage_c_saveload_replay.ps1 -ReplayTicks 1000`：5t `identical`；1000t 末 `res=(772,70,65,8,0)`、`ents=2030/2030`、`prod=1000/1000`、`resv=1000/1000`、`pos=678/1000` 全部对齐，消除 `R125` 路径分叉；最后 1 员 `SoldierRegular` `0.116` 格差异经 `PRE/POST DXPhysicWorld.Step()` 实证源于原生 `cpSpaceStep()` `#63`。

### Stage D：原生 Chipmunk2D 确定性求解器原型（⏸️ 经实证评估按需留置）

- **评估结论**：
  1. Stage B/C 收口后，**`archon2p` 全自然长局已达成 105,979 拍零重载零漂移**；
  2. 1000t 存读档残留的唯一单兵 `0.116` 格微差已通过 `PRE/POST` 物理二分确认为原生 `cpSpaceStep()` `cpArbiter` 暖启与 `shapeIdCnt` 差异（`#63`），而**真实联机双端走对称快照重载、均重建等价 `cpSpace`，不存在“连续 vs 读档”非对称差**；
  3. 故暂不引入自编译替代 `DXPhysicsNative.dll` 的重型原生分支；若后续 Stage E 大规模多阵营压测发现显著 `#63` 密集物理飘移，再按此路线激活（对齐导出 ABI、按 `(stableEntityId, shapeOrder)` 排序 `dynamicBodies`/`arbiters` `#82`、运行期可回退 P/Invoke 重定向）。

### Stage E：多阵营全长局自动化压测与跨机真网终验（🎯 当前主攻方向，对接 `docs/06`）

- **解决范围**：[`docs/28`](28_FULL_NATURAL_MATCH_STRESS_AND_DRIFT_AUDIT.md) `mf2p / mf3p` 长局压测、剩余低风险项（`#24–#33, #35, #37, #38, #45, #46, #76, #77` 按实测按需定量补洞）及 [`docs/06`](06_PROJECT_STATUS.md) 规划的真机跨网通关。
- **执行安排**：
  1. 启用 `scripts/run_sniper_full_match.ps1 -Mode mf2p` 与 `-Mode mf3p`（及外围发电余量加强后的 `archon2p` 80 天终波）全自然高并发压测，验证独立基地经济、奇观众筹、扩展科技、一键上塔及流亡恢复在数万拍内的确定性；
  2. 根据 Stage E 长局实测中实际复现的残差，按需对 `#24–#33 / #35 / #37 / #38 / #45 / #46` 做精准定点修补，不做无实证依据的大面积改动；
  3. 按 `docs/06` Next Steps 推进 **2~3 人真机跨 Steam P2P / LAN / 虚拟局域网 & `TABModLoader` 混合环境通关长局与 900% 终极尸潮实玩验收**。
