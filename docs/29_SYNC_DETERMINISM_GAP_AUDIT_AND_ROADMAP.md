# 29 — 帧同步确定性漏洞全量审计（85 项基线核对）与后续推进计划

> **编写日期**: 2026-12-08（**2026-12-30 已同步 `v0.3.15+` 全量复核、纯 C# 定点物理可选后端与 7 项托管残余闭环修复验收结果**）  
> **核对来源**: [`其他研究记录/联机帧同步确定性修复汇总.md`](其他研究记录/联机帧同步确定性修复汇总.md)（85 项社区源码级修复清单）、[`其他研究记录/28_PEER_SYNC_CHECKLIST_20261208.md`](其他研究记录/28_PEER_SYNC_CHECKLIST_20261208.md)（旧版三态核对草稿），并与 [`28_FULL_NATURAL_MATCH_STRESS_AND_DRIFT_AUDIT.md`](28_FULL_NATURAL_MATCH_STRESS_AND_DRIFT_AUDIT.md)、[`34_DETERMINISTIC_PHYSICS_OVERRIDE_EXPERIMENT_AND_IMPL.md`](34_DETERMINISTIC_PHYSICS_OVERRIDE_EXPERIMENT_AND_IMPL.md)、[`36_THREADING_GAP_ANALYSIS_AND_ORDERKEY_PARALLEL_PLAN.md`](36_THREADING_GAP_ANALYSIS_AND_ORDERKEY_PARALLEL_PLAN.md) 及 [`06_PROJECT_STATUS.md`](06_PROJECT_STATUS.md)（`v0.3.15+` 项目总览）交叉对齐。

---

## 1. 审计总览与对旧核对草稿的纠偏结论

群友代码库具备直接修改游戏托管源码与重新编译 C++ `cpSpaceStep.cpp` 的前提，其 85 项改造偏“逐子系统独立随机流 + 源码级全局延迟变更队列”。本库受**无损注入铁律**约束（严禁修改磁盘上 `TheyAreBillions.exe` / `DXVision.dll` 字节），采用 **AppDomainManager + HarmonyX 运行时沙盒（SplitMix64 作用域流 + 四轨 `DXGuid` + `IDThreadDrawing=0` & 帧末 `PostMethods` 16 轮排空）+ 可选纯 C# Q16.16 定点物理后端 + 原生存档流 `Auto-resync` 自愈** 路线实现等价锁步。

对当前 **`v0.3.15+`（2026-12-30 托管残余 7 项闭环后）** 实际代码与 34 个核心原版类反编译复核后，**85 项同步偏移来源的实际覆盖情况**为：

| 分类 | 数量 | 编号清单（对应《联机帧同步确定性修复汇总》#1–#85） | 核心说明 |
| :--- | :---: | :--- | :--- |
| **一、已定位并彻底 / 等价修复** | **68 项** | `#1–#12, #14–#17, #19–#31, #33–#36, #38–#40, #42–#47, #49–#53, #55–#58, #60, #64, #66–#78, #80, #83` | `v0.3.7~v0.3.15+` 陆续收口了 `IDThreadDrawing=0` + 16 轮排空（`#24–#28/#31/#33/#76/#77`）、城门物理（`#46`）、进塔/出塔（`#29/#30`）、巢穴连锁排序（`#58`）、客栈/佣兵反编译确认闭合（`#15/#16`），并于 2026-12-30 补齐 `#10/#21/#30/#35/#38/#39/#45` 全部 7 项托管残余 |
| **二、部分覆盖 / 可选后端或策略取舍** | **10 项** | `#13, #18, #32, #41, #48, #54, #59, #63, #79, #82` | `#63/#82` 已提供纯 C# Q16.16「实验 · 物理层覆写」可选根除（默认关闭走原生 Chipmunk）；`#13/#18/#32/#59` 由 `0x8000...` 本地视觉轨彻底隔离；`#54` 全图搜敌靠同格 ID 有序兜底；`#41/#48/#79` 属体验策略取舍（非不同步漏洞） |
| **三、长期搁置（经反编译证实无实质同步风险）** | **7 项** | `#37, #61, #62, #65, #81, #84, #85` | `#61/#62` 经反编译证实仅由 `0x8000...` 平民行为树调用；`#37` 单调取大建图幂等；`#65/#81/#84/#85` 在现有架构下天然一致，强改反而增加兼容风险 |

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

## 2. 全量 85 项核对台账（`v0.3.15+` 实证状态）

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
| **10** | 噪声阈值抽样受全局流干扰→独立威胁流 | **✅ 已修复** | 新增 [`ScopedNoiseActivityRngPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L3569-L3600)（独立 `RngDomainTag.NoiseActivityDetect` 域）隔离 `ZXEntity.DetectCellWithActivity`，避免与 `CInfectionNest.GenerateUnits`（`EntityUpdate` 域）冲突，叠加 [`Patch_ZXEntity_NoiseGate_Scheduled`](../src/TABCoopMod/Patches/WorldSpawnSchedulePatches.cs#L1450) Host 主控 `InfectedHole` |
| **11** | 命中点燃概率 (`BurnFactor`) 受全局干扰 | **✅ 已修复** | [`ScopedCommandDamageRngPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L2292) 按 `(executor.ID, target.ID)` 拆出伤害子流 |
| **12** | 乌鸦 (`CBird`) 高度与航线消耗全局随机 | **✅ 已修复** | `VisualVfxIsolationPatch`（[`LockstepClock.04`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L816-L826)）直接覆盖 `CBird.StartFlight / GetRandomHeight`，在加载期与关闭 LOD 时均隔入本地视觉流 |
| **13** | 居民模板实例化消耗全局随机 | **🟡 部分覆盖** | `Colonist` 已彻底隔入 `0x8000...` 本地视觉轨，`VisualVfxIsolationPatch` 包 `Building.SpawnColonists`，`DwellingTrainSyncGuardPatch` 与 `Dwelling.GetColonistStartPos` 已隔离；不影响同步 |
| **14** | 随机居民编号使分帧不同→序列编号 | **✅ 已修复** | `DXEntityOnPoolNewPatch` 与 `VisualVfxIsolationPatch` 隔离装饰居民进 `0x8000...` 轨道，`StateHasher` 不纳入计算 |
| **15** | 客栈 (`TheInn`) 阵容从共享随机抽取 | **✅ 已修复** | 反编译证实 `TheInn` 仅 `OnUpdate` 一处刷新阵容，已受 `ScopedEntityAndComponentRngPatch`、`DeterministicSavePayload` v7 `ZXGameState.Random` 全状态还原与 `CoopSharedInnStore` 完整覆盖 |
| **16** | 佣兵 (`ContractMercenary`) 随机号和落点 | **✅ 已修复** | `ContractMercenary` 全程走 `NetCommand` + `CommandExecutor`（含 `FoldCommandGuidBucket` 与确定性 RNG 作用域）及 `TheInn.OnUpdate` `ScopedSpawnerGuidIsolationPatch` |
| **17** | 遗迹 (`DoomBuilding`) 掉落全局随机 | **✅ 已修复** | 反编译证实 `DoomBuildingSmall.get_EntitiesToCreateOnDestroy` 执行随机抽取与实例化，已被 `ScopedEntityAndComponentRngPatch` & `ScopedSpawnerGuidIsolationPatch` 完整覆盖 |
| **18** | 居民等待和工作格共用随机 | **🟡 部分覆盖** | `0x8000...` 本地装饰居民由 `VisualVfxContext` 与 `ZombieSimulationLodManager` 隔离，不触碰同步随机流 |
| **19** | 火焰 (`Fire`) 和爆炸 (`ZXExplosion`) 随机号 | **✅ 已修复** | `DXEntityOnPoolNewPatch`（`kind=1` -> `0x4000...` 同步轨）已同时覆盖 `ZXExplosion` 与 `Fire`，并在 `StateHasher` 纳入 `FlagProjectile` 校验 |
| **20** | 加载线程播种致模拟线程沿用旧序列 | **✅ 已修复** | `EnsureBehaviourRandomOnCurrentThread` 用 `_behaviourResetGeneration` 强绑定工作线程 TLS `_GlobalRandom`，叠加 `ResetSyncedRandomStreamsForInitLevel` |
| **21** | 视觉动画/灯/履带消耗模拟随机数 | **✅ 已修复** | 已覆盖 `AudioRngIsolationPatch`、`CRotatingEngine.OnUpdate`（作用域流）、渲染线程 `DXRandom_Global_Prefix` 自动隔流（覆盖 `CSwitchableLight`），并补齐 `VisualVfxIsolationPatch`（`DXComponentAtlasClip.OnSceneAdded` + `DXProjectObject_Sprite.GetClip`）与 [`ProyectileVenomVfxRngIsolationPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L3518-L3561) |
| **22** | 树木位置偏移消耗全局随机→建图流 | **✅ 已修复** | 位于 [`DeterministicMapDrawerPatch`](../src/TABCoopMod/Determinism/DeterministicTaskPatch.cs#L18-L174) 串行化建图作用域内，重抽双次一致 |

---

### 2.2 二、模拟时机与本机状态（#23–#48）

> 共性说明（#24–#33, #76, #77）：`v0.3.7` 补齐 [`EnterNonDrawingLogicContext()`](../src/TABCoopMod/Determinism/LockstepClock.02_SandboxAndVisualPatches.cs#L204-L234)（主线程同步步置零 `DXGame.IDThreadDrawing`），`v0.3.11` 将 `FlushStartFramePostMethods` 改为最多 16 轮排空直到空，配合 `PostMethodInvokeContextPatch` + `PostMethodExecuteAsyncGuardPatch` + 拍末排空形成完整闭环；反编译证实下列子系统进度均由 30Hz 固定逻辑步驱动，不依赖显示帧动画时长。

| # | 偏移来源简述 | 当前状态 | `TABCoopMod` 现状、关键符号与缺口核查 |
| :---: | :--- | :---: | :--- |
| **23** | 单位移动读上次绘制动画相位 | **✅ 已修复** | [`CMovableSpriteProgressSyncPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L278-L490) 按逻辑时钟 `LastGameTimeIAUpdate` 重算 `CSprite.AnimProgress` |
| **24** | 建筑感染随绘制生效→逻辑帧队列 | **✅ 已修复** | `IDThreadDrawing=0` + 拍末排空 + `WorldSpawnScheduler` 锁步爆发，且 `v0.3.15` 补齐 [`Patch_DXEntity_DeferInfectedBeingBuiltDispose`](../src/TABCoopMod/Patches/WorldSpawnSchedulePatches.cs#L1435-L1447) 覆盖在建建筑感染竞态 |
| **25** | 爆炸 (`ZXExplosion`) 入退场受显示帧影响 | **✅ 已修复** | 反编译证实 `CurrentRadius += Params.Speed / 30f` 完全为逻辑步驱动（`DXClip` 仅视觉光环），入退场由 `IDThreadDrawing=0` + 拍末 `PostMethods` 排空 + `0x4000...` 轨 + `ZXExplosionDeterministicSortPatch` 闭环 |
| **26** | 尸体由绘制回调清理，补帧早晚不同 | **✅ 已修复** | 反编译证实 `DXComponentAnimation.Entity_EventOnUpdate` 按固定 `33.333333333333336ms` 逻辑拍倒计时，`IDThreadDrawing=0` + 拍末排空 + `DXEntityOnPoolNewPatch` 清残余视觉已闭环 |
| **27** | 尸潮和巢穴出怪曾等绘制回调入场 | **✅ 已修复** | `IDThreadDrawing=0` + 拍末排空 + `WorldSpawnScheduler`（含 `v0.3.13` 跳过空 `CInfectionNest.SpawnToScene` 防双生）完全锁步 |
| **28** | 投射物绘制帧入场或回收时机不同 | **✅ 已修复** | 反编译证实 `Proyectile.OnUpdate` 仅用逻辑坐标 `Position`/`DTime`，不读插值坐标；配合 `IDThreadDrawing=0` + 拍末排空 + `0x4000...` 轨 + `ProyectileLoadPreservePatch` + `ProyectileVenomVfxRngIsolationPatch` 闭环 |
| **29** | 进塔席位/高度等绘制刷新→物理回调 | **✅ 已修复** | `v0.3.13` [`CUnitsHolderEnterUnitDeterministicPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L3360-L3510) 调用点 Transpiler 在同逻辑拍立即禁刚体、销毁刚体并执行 `LayoutUnits` |
| **30** | 出塔后绘制回调还能改碰撞/布位 | **✅ 已修复** | 新增 [`CUnitsHolderExtractDeterministicPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L4052-L4154) 逻辑拍即时完成 `PhysicsDisabled=false` 与 `CSelectable.Enabled=true`（原生 `ExtractUnit` 已同步执行 `LayoutUnits`），叠加 [`EntityPhysicsDisabledInsideBuildingGuardPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L4161-L4176) 与 [`SelectableEnabledInsideBuildingGuardPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L4183-L4210) 阻断陈旧回调污染重新进塔单位 |
| **31** | 升级完成与建筑替换受绘制时机影响 | **✅ 已修复** | 反编译证实 `Upgrade` 进度由逻辑拍递增，`ScopedCommandCompletionIsolationPatch` + `IDThreadDrawing=0` + 拍末排空确保同拍完成替换 |
| **32** | 居民按绘制帧入场回收→逻辑集中 | **🟡 部分覆盖** | 通过 `0x8000...` 本地视觉轨 + `CosmeticColonistSpawnThrottlePatch` 视口节流彻底隔离，不影响同步 |
| **33** | 遗迹掉落异步入场致拾取时机不同 | **✅ 已修复** | 反编译证实 `CLife` 掉落仅走 `InvokeAddToScene()`，在 `IDThreadDrawing=0` + 拍末 16 轮排空与 `ScopedSpawnerGuidIsolationPatch` 下同拍落地 |
| **34** | 火焰依赖绘制回调入场清理 | **✅ 已修复** | `FireOnDisposedFromPoolDeterministicPatch` + `FireOnUpdateDeterministicPatch` 用确定性 34-tick 倒计时替代 `SceneObject.Opacity <= 0f` 释放 `Fire` 并销毁 `TrapPetrol` |
| **35** | 死亡动画绘制回写单位模拟高度 | **✅ 已修复** | 新增 [`SpriteDeathLiftIsolationPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L3609-L3827)（无锁 `EpochState` + `ConditionalWeakTable` + 退场/销毁/复用/析构四路释放）+ [`CShadowDeathLiftIsolationPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L3834-L3915) 独立渲染抬升 `DeathDrawingLift` 不回写逻辑 `Entity.H`，并在 `DXEntityOnPoolNewPatch` 非投射物复用时清零 `H/LastH` |
| **36** | 跨局沿用原生物理空间或计时 | **✅ 已修复** | `DXPhysicWorldClearPatch` 与 `ZXGameResetWorldStatePatch` 销毁重建 `cpSpace` 并清 `DXEntityPool / DXPool / Iteration` |
| **37** | 资源格由视觉对象创建时登记 | **❌ 未修复** | 反编译证实 `CTerrainResource` 为开局静态地形单调取大写入（交换/结合律成立），局内无动态新增，维持搁置 |
| **38** | 平面场景对象尺寸回写实体范围 | **✅ 已修复** | 新增 [`DXComponentVisualUpdateAreaGuardPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L3922-L3957) Transpiler 在确定性模式下拦截 `DXComponentVisual.UpdateArea` 的 `Free2D` 分支写回 `Entity.Area` |
| **39** | 望远镜全图揭示依赖绘制回调 | **✅ 已修复** | 除奇观完工置位外，新增 [`CommandCenterTelescopeRenderGuardPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L3965-L4013) + [`CommandCenterTelescopeLogicSyncPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L4020-L4042)（复用 `GameBridge.GetCommandCenterTelescopeEnabled` / `IsBuildingBeingBuilt`）将 `CommandCenter.TelescopeEnabled` 置位从 `OnUpdateSceneObject` 完整迁至 `OnUpdate` 逻辑拍 |
| **40** | 本机迷雾与阴影影响探索与僵尸更新 | **✅ 已修复** | `FogAndWatcherSyncPatch.cs` 改写 `CMapWatcher`、`ZXBehaviour` 视野门控与 `Zombie.OnUpdate` 依赖为共享 `ShowFullMap` 与粗网格 |
| **41** | 本机弹出菜单跳过玩法系统更新 | **🟡 部分覆盖** | 采用 `Patch_LevelSys_OpenGameMenu`“先同步暂停再开 ESC 菜单”及 `MayorSyncPatch` 冻结市长弹窗，保证同步绝对一致（单人开 ESC 不暂停队友属体验策略项） |
| **42** | 最小化或失焦停帧→后台定时消费帧 | **✅ 已修复** | `BackgroundPump` / `RunHeadlessBackgroundPumpStep` 使用 16ms Timer 在最小化/失焦时继续推进联机逻辑步 |
| **43** | 建筑经济加成随绘制计数更新 | **✅ 已修复** | `Patch_ZXLevelState_Determinism_EnhancerCacheReset` `Prefix` 已在全确定性模式 8h 结算前统一调用 `InvalidateAllBuildingsEnhancerCache()` |
| **44** | 农民工作格受作物视觉入场影响 | **✅ 已修复** | `DeterministicFarmerTargetPatch` 替换为固定坐标顺序遍历逻辑草格 |
| **45** | 木墙销毁随绘制释放阻挡→逻辑帧末 | **✅ 已修复** | 新增 [`StaticEntityDisposeGridSyncPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L4221-L4280)（校验 `DXWorldGrid.Initialized`、跳过已感染建筑与并行子工作线程）+ [`StaticEntityUpdateWorldGridDedupPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L4288-L4336)（`TargetMethods()` 同时覆盖 `DXEntity.UpdateWorldGrid` 与 `ZX.Entities.Gate` 等重写并保护 `SceneChanged(null)` 双次清格），在 `Dispose()` 同步清占格且兼顾 `Upgrade` 与同拍重建安全 |
| **46** | 城门 (`Gate`) 建造动画重建碰撞体 | **✅ 已修复** | `v0.3.7` + `v0.3.11` 已实装 [`GatePhysicsRebuildIsolationPatch`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs#L3176-L3305) 与 `GateVisualUpdateIsolationPatch`，彻底阻断建造动画渲染帧重建门柱刚体递增 `shapeIDCounter` |
| **47** | 禁本地暂停，由中继封帧标记暂停边界 | **✅ 已修复** | `PauseSyncController` + `PauseAndSpeedInputPatch` 禁本地暂停，`CoopSessionManager.04` 含 `_hostSealedPauseAtTick` 封帧 |
| **48** | 暂停后指令集中提交额度→顺延后续帧 | **🟡 部分覆盖** | `FlushPausedTurnCommands` 暂停期即时按批排空（已配合 `#74` 全模式排序与 `LocalPendingResourceLedger` 预扣消除分叉，未做单批限额） |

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
| **58** | 巢穴受击连锁召增援按巢穴编号序 | **✅ 已修复** | [`Patch_CInfectionNest_OnMessage_Scheduled`](../src/TABCoopMod/Patches/WorldSpawnSchedulePatches.cs#L1284-L1341) 已 Transpile `ComponentsOfType<CInfectionNest>()` 经 `SortInfectionNestsEnumerable` 按 ID 排序并锁步调度 |
| **59** | 多住宅同帧增减居民按住宅/居民号 | **🟡 部分覆盖** | 通过 `Colonist` `0x8000...` 本地视觉轨彻底规避同步影响 |
| **60** | 居民选工作建筑依赖共享遍历顺序 | **✅ 已修复** | 除加载期 `ResetColonistSystem` 外，新增 `SysColonistsRebuildOrderPatch` 在每 60t `UpdateWorkingBuildings()` 结束即按 ID 重排 |
| **61** | 仓库与避难建筑多同距候选→按建筑号 | **❌ 未修复** | 反编译证实 `GetNearestStore`/`GetNearestNonInfectedBuilding` 仅被 `0x8000...` 平民行为树调用，对同步零影响，维持搁置 |
| **62** | 多基地居民选本机席位 CC→按住宅席位 | **❌ 未修复** | 反编译证实仅影响 `0x8000...` 本地装饰平民，对同步零影响，维持搁置 |
| **63** | 原生碰撞接触顺序随刚体遍历变化 | **🟡 部分覆盖** | `v0.3.11~v0.3.15+` 已落地纯 C# `unsafe` Q16.16 定点 2D 碰撞引擎（[`DeterministicPhysicsEngine.cs`](../src/TABCoopMod/Determinism/DeterministicPhysics/DeterministicPhysicsEngine.cs)，大厅「实验 · 物理层覆写」可选开启，开启后彻底根除且跨核/跨 CPU 比特一致）；默认关闭走原生 `DXPhysicsNative.dll` 时仍存在 |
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
| **76** | 建筑完工等绘制回调→模拟帧执行 | **✅ 已修复** | 反编译证实 `CBuildable` 进度由逻辑步累加，`IDThreadDrawing=0` + 拍末 16 轮排空 + `ScopedCommandCompletionIsolationPatch` + `Patch_Structure_WonderCompletion` 完整闭合 |
| **77** | 兵营训练完成异步入场→完工顺序编号 | **✅ 已修复** | 反编译证实 `Train` 仅走 `InvokeAddToScene()`，`ScopedCommandCompletionIsolationPatch`（`0x6000...` 桶）+ `IDThreadDrawing=0` + 拍末 16 轮排空确保同拍顺序落地 |
| **78** | 欠费离队同级按等级再按编号决定顺序 | **✅ 已修复** | 多阵营 `Execute8HourStepForPlayer` 与全模式 `Patch_ZXLevelState_Determinism_EnhancerCacheReset`（`DeterministicOrderUnitsByLevelThenId`）已统一按 `(Level asc, ID asc)` 排序 |
| **79** | 同帧胜负先判负再判胜 | **🟡 部分覆盖** | `LevelEndSyncPatch.cs` 采用主机权威广播 + `AllBasesLost` 防提前判负（不会产生双端一胜一负分叉），未添加同 tick“先判负后判胜”显式次序门控 |
| **80** | 多基地地图共用大厅共同种子 | **✅ 已修复** | 强制同步 `CurrentSessionSeed` 并由 `MultiBaseMapGenerator` 使用确定性 `Mix64` |
| **81** | 脚本同帧多波尸潮按文件序+种子洗牌 | **❌ 未修复** | 反编译 `ProcessLevelEvents` 证实原版即按 `LevelEvents` 列表序触发，`v0.3.5` + `26407c3` 已补全脚本/事件 RNG/GUID 与 `ScriptOnGameStart` 门控，维持搁置 |
| **82** | 开局无主地形刚体跳过排序防异常 | **🟡 部分覆盖** | 加载期 `SortEntitiesById` 与可选「实验 · 物理层覆写」（`DeterministicPhysicsEngine`）均已规范排序无主静态体；仅默认原生 Chipmunk 路径未改写 |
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

推进策略严守 `AGENTS.md` 无损注入铁律与门禁纪律：Stage A~C 与 Stage D2（托管残余 7 项闭环）均已落地并完成回归验收；Stage D（`#63/#82` 纯 C# Q16.16 定点物理层覆写）已作为大厅可选实验后端上线；当前重心收敛至 **Stage E 物理层覆写转正评估、多阵营长局压测与跨机真网终验**。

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

### Stage D：确定性物理后端（`#63 + #82` — ✅ 可选纯 C# Q16.16 后端已落地，详见 [`docs/34`](34_DETERMINISTIC_PHYSICS_OVERRIDE_EXPERIMENT_AND_IMPL.md)）

- **进展结论**：
  1. `v0.3.11 ~ v0.3.15+` 放弃了重型自编译 C++ Chipmunk DLL 路线，转而落地纯 C# `unsafe` Q16.16 定点 2D 碰撞物理引擎（[`DeterministicPhysicsEngine.cs`](../src/TABCoopMod/Determinism/DeterministicPhysics/DeterministicPhysicsEngine.cs) + [`DeterministicPhysicsPatches.cs`](../src/TABCoopMod/Determinism/DeterministicPhysics/DeterministicPhysicsPatches.cs)），并于 `f259957` 根治战斗期查询退化与新体二次查询失踪；
  2. 大厅以「实验 · 物理层覆写」可选提供（房主下发同步全员），开启后 4 核 AVX vs 1 核无 AVX+FTZ 终波联机漂移下降 **`99.97%`** 且 `W=1 == W=2 == W=4` 比特一致；后续重点为稳定性打磨与评估默认转正。

### Stage D2：托管层残余 7 项闭环收口（`#10 / #21 / #30 / #35 / #38 / #39 / #45` — ✅ 2026-12-30 已完成并验收）

- **已落地范围**：
  1. **`#10` 噪声抽样隔离**：新增 `ScopedNoiseActivityRngPatch`（独立 `RngDomainTag.NoiseActivityDetect` 域）隔离 `ZXEntity.DetectCellWithActivity`，避免与 `CInfectionNest.GenerateUnits`（`EntityUpdate` 域）发生同拍抽样碰撞；
  2. **`#21` 漏网视觉 RNG**：`VisualVfxIsolationPatch` 纳入 `DXComponentAtlasClip.OnSceneAdded` 与 `DXProjectObject_Sprite.GetClip`，新增 `ProyectileVenomVfxRngIsolationPatch` 隔离毒液溅射 `DXRandom.Global`；
  3. **`#30` 出塔确定性收尾**：新增 `CUnitsHolderExtractDeterministicPatch`（逻辑拍即时完成 `PhysicsDisabled=false` 与 `CSelectable.Enabled=true`）、`EntityPhysicsDisabledInsideBuildingGuardPatch` 与 `SelectableEnabledInsideBuildingGuardPatch`（位置参数 `__0` 适配 Eazfuscator 混淆）；
  4. **`#35` 死亡动画独立渲染高度**：新增无锁 `EpochState` 架构 `SpriteDeathLiftIsolationPatch`（`[HarmonyFinalizer]` + 退场/销毁/复用/析构四路释放，零并行锁竞争、零计数泄漏）+ `CShadowDeathLiftIsolationPatch`（`DeathDrawingLift` 不回写逻辑 `Entity.H`）及 `DXEntityOnPoolNewPatch` 非投射物复用清零 `H/LastH`；
  5. **`#38` 平面对象防回写**：新增 `DXComponentVisualUpdateAreaGuardPatch` 阻断 `Free2D` 模式下渲染回写 `Entity.Area`；
  6. **`#39` CC 望远镜逻辑迁入**：新增 `CommandCenterTelescopeRenderGuardPatch` + `CommandCenterTelescopeLogicSyncPatch`（复用 `GameBridge` 访问器）将 `TelescopeEnabled` 置位迁入 `CommandCenter.OnUpdate`；
  7. **`#45` 静态阻挡 `Dispose` 确定性清格**：新增 `StaticEntityDisposeGridSyncPatch`（`DXWorldGrid.Initialized` + 跳过已感染建筑与并行子工作线程）+ `StaticEntityUpdateWorldGridDedupPatch`（`TargetMethods()` 同步覆盖 `DXEntity.UpdateWorldGrid` 与 `ZX.Entities.Gate` 等重写，无锁 `ConditionalWeakTable` 保护 `SceneChanged(null)` 双次调用及同拍原地重建）。
- **验收结论（2026-12-30 同一最终二进制实测）**：
  - Release 编译 **`0 警告 0 错误`**，`dotnet test` **`236/236` 通过（4s）**（含新增 7 项专项契约/行为回归测试）；
  - 实机静默注入 **`GameBridge 0 missing (verified=561)`**、Harmony **`Classes OK=377, failed-tolerant=0`**、**`0 [ERROR]`**；
  - 异构静默 `1_Backup` 120 拍双进程回放（`1600×900@120fps Focused` vs `1280×800@30fps Unfocused`）**`PASS: 120 ticks identical`**（`common=2053, moved(>0.01)=0, maxDx=0, maxDy=0`）；
  - 异构静默 `6666_Backup` 180 拍重度尸潮双进程回放**`PASS: 180 ticks identical`**（`common=8775, moved(>0.01)=0, maxDx=0, maxDy=0`）。

### Stage E：物理层覆写转正评估、多阵营长局压测与跨机真网终验（🎯 当前主攻方向，对接 `docs/06`）

- **执行安排**：
  1. 推进「实验 · 物理层覆写（`#63/#82`）」长局多阵营/自定义图/ModLoader 实玩稳定性验收与默认转正评估；
  2. 持续运行 `mf2p / mf3p` 长局压测与真机跨网（Steam SDR / LAN / 虚拟局域网 / `TABModLoader` 混合环境）通关验收；
  3. `#37 / #61 / #62 / #65 / #81 / #84 / #85` 维持长期搁置（经反编译证实无实质不同步风险）；`#41`（单人 ESC 不暂停队友）等体验项按产品需求独立排期。
