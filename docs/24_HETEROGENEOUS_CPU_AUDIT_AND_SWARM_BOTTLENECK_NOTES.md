# 24 — 单机异构 CPU 压测、跨机高频重载根治与极限尸潮剩余瓶颈研究记录

**版本日期**：2026-12-01  
**适用基线**：`TABCoopMod v0.2.17+`（Release 编译 `0 警告 0 错误`，`GameBridge 0 missing (verified=294)`，Harmony `Classes OK=169, failed-tolerant=0`）  
**前置参考**：
- [`docs/21_BASE_TELEPORT_FIX_AND_DETERMINISM_AUDIT_20261129.md`](21_BASE_TELEPORT_FIX_AND_DETERMINISM_AUDIT_20261129.md)
- [`docs/22_PERF_BREAKDOWN_AND_BOTTLENECK_ANALYSIS_20261130.md`](22_PERF_BREAKDOWN_AND_BOTTLENECK_ANALYSIS_20261130.md)
- [`docs/23_ZOMBIE_DORMANCY_AND_TIERED_SIM_LOD_PLAN.md`](23_ZOMBIE_DORMANCY_AND_TIERED_SIM_LOD_PLAN.md)

---

## 目录

1. [单机模拟异构 CPU 与弱网三级压测体系（`H1 ~ H4`）](#1-单机模拟异构-cpu-与弱网三级压测体系h1--h4)
2. [压测复现并根治的 8 项跨机高频 `Auto-resync` 重载与失步根因](#2-压测复现并根治的-8-项跨机高频-auto-resync-重载与失步根因)
3. [城门开关与墙体损毁的渲染帧（FPS）解耦机制核验](#3-城门开关与墙体损毁的渲染帧fps解耦机制核验)
4. [已实装无损峰值优化：`PrecomputedPerceptionManager` 四重节拍与 `Wait` 门控](#4-已实装无损峰值优化precomputedperceptionmanager-四重节拍与-wait-门控)
5. [剩余极限尸潮峰值瓶颈拆解与有损方案风险留档（待后续研究）](#5-剩余极限尸潮峰值瓶颈拆解与有损方案风险留档待后续研究)

---

## 1. 单机模拟异构 CPU 与弱网三级压测体系（`H1 ~ H4`）

### 1.1 背景：为什么普通本机双开测不出跨机高频重载

常规单机双开时，Host 与 Client 运行在同一颗物理 CPU、相同微架构指令集（`AVX2 + FMA`）、相同多核分片数（`workers=4`）、相近渲染帧率与 `0 ms` Loopback 环回网络上。而在真实玩家跨机联机（如 `Intel Core` vs `AMD Ryzen`、台式机高刷屏 vs 轻薄本低帧切后台、跨省 NAT 抖动丢包）时，四类非对称扰动会同时叠加：

| 探针代号 | 模拟的真实跨机差异维度 | 进程内零减速注入机制（见 [`TestHarnessConfig.cs`](../src/TABCoopMod/Testing/TestHarnessConfig.cs) / [`LockstepClock.cs`](../src/TABCoopMod/Determinism/LockstepClock.cs)） | 算力开销 |
| :---: | :--- | :--- | :---: |
| **H1** | JIT 向量化指令集非对称（新架构 `AVX2/FMA` vs 老架构标量路径） | 主机全开硬件 SIMD；客机注入 `COMPlus_EnableAVX=0`、`COMPlus_EnableAVX2=0`、`COMPlus_EnableFMA=0`、`COMPlus_EnableSSE41=0`，强制 RyuJIT 退回纯标量 `SSE2` 代码生成 | `~5%~15%`，支持 `1.0x` 原速 |
| **H2** | 非托管 `DXPhysicsNative.dll` 跨微架构浮点尾差与 `MXCSR` 非规格化冲刷 | `TABCOOP_HETERO_PHYS_ULP=2`（在 `Space_Step` 原生回读后、`ZombieMidpointCanceller` 采样与 `1/1024` 量化前，按 `SplitMix64(entity.ID ^ simTick)` 注入确定性 `±2 ULP` 尾数微扰）+ `TABCOOP_HETERO_MXCSR=ftz`（置位 SSE `FTZ/DAZ`） | `< 2%`，支持 `1.0x` 原速 |
| **H3** | 多核任务分片与线程调度节奏非对称 | 主机 `TABCOOP_PARALLEL_WORKERS=4`（绑定前段逻辑核）vs 客机 `TABCOOP_PARALLEL_WORKERS=1`（绑定末端逻辑核 + 可选 `ExtraTickMs` 追帧压迫） | `0` 额外损耗 |
| **H4** | 渲染帧率悬殊与切后台/GC 瞬时卡顿脉冲 | `TABCOOP_SIM_MIN_FRAME_MS=55`（压低客机至 `~18 FPS`）+ `TABCOOP_SIM_JANK_SPIKE=140:3000`（每 `3s` 注入 `140ms` 主线程渲染停顿） | `0` 逻辑损耗 |
| **外部扩展** | Intel SDE 跨代 CPU 指令级二进制转译抽检 | 新增 `TABCOOP_TIMEOUT_SCALE` 等比放大 [`CoopSessionManager.cs`](../src/TABCoopMod/Sync/CoopSessionManager.cs) 与 [`DirectFastPath.cs`](../src/TABCoopMod/Networking/DirectFastPath.cs) 握手、快照屏障与直连回退超时阈值，防止 `5x~15x` 指令级仿真误判掉线 | 仅外挂 SDE 时慢放 |

### 1.2 落地的三级自动化回归脚本

1. **Tier 0 — 离线异构确定性审计**：[`scripts/run_hetero_replay_audit.ps1`](../scripts/run_hetero_replay_audit.ps1)  
   对基准组与 `H1 / H2a / H2b / H3 / H4` 逐项跑确定性回放并逐帧比对全部实体坐标与哈希，10 秒级精确定位任何漏网非确定性路径。
2. **Tier 1 — 异构算力 + `ChaosTransport` 弱网长稳压测**：[`scripts/run_hetero_soak.ps1`](../scripts/run_hetero_soak.ps1)  
   主客异构配置 + `65~90ms ± 20~35ms` 抖动 + `1%~2%` 丢包，支持 `-TriggerFinalSwarm`、`-ScoutWakeupPulse` 与 `-UnthrottledCpu` 极限尸潮吞吐采样。
3. **Tier 2 — 独立基地双端同拍并发指令风暴**：[`scripts/run_hetero_concurrent_ops.ps1`](../scripts/run_hetero_concurrent_ops.ps1)  
   在异构 + 弱网下双端同拍并发注入建房、拉墙、撤回建筑（`UndoBuilding`）、产兵、科技坊、选市长、跨阵营转账与奇观众筹，检验多阵营账本与归属零串账。

---

## 2. 压测复现并根治的 8 项跨机高频 `Auto-resync` 重载与失步根因

在 `H1 + H2(ULP=2) + H3 + H4 + Chaos` 组合下，本机 `1.0x` 原速完整复现了实战跨机联机“每隔约 90 秒触发一次全图快照重载（`Auto-resync`）”的全部级联链路，并逐一完成根因清零：

| # | 复现症状（修复前） | 根因机制 | 核心修复方案与代码位置 |
| :---: | :--- | :--- | :--- |
| **1** | 交火期每 `~90s` 触发 `Auto-resync after IdCollision(2)`（`IdCol=95..182`） | 全图波次刷怪器（`CUnitGenerator`）、恶魔村（`CInfectionNest`）、感染建筑共用单一全局 `_syncedEntityIdCounter`；物理 `±2 ULP` 微差使某一巢穴早/晚 1 拍吐出 1 只怪，后续同拍全图波次僵尸的全局 ID 集体错位 `±2`，引发跨区域同 ID 大位移碰撞误判 | 在 [`LockstepClock.cs`](../src/TABCoopMod/Determinism/LockstepClock.cs) 新增 `ScopedSpawnerGuidIsolationPatch`，按所属刷怪源实体 ID 派生独立子空间 `0x6000000000000000UL \| (bucket33 << 28) \| seq28`（纳入哈希/存档/对齐，但与全局计数器彻底隔离） |
| **2** | 5 万怪混战时仍出现 `ID COUNTER DRIFT (delta = -14)` | ① 近战/飙血特效通过对象池生成裸 `DXEntity`（非子类），以及 `Raven` / `Colonist` 出池走 `DXEntityOnPoolNewPatch` 消耗了同步计数器；② `Proyectile` 派生子类（毒液/箭矢/榴弹）对象池未命中走基类 `.ctor` 漏过单类补丁 | 在 [`LockstepClock.cs`](../src/TABCoopMod/Determinism/LockstepClock.cs) 的 `DXEntityOnPoolNewPatch` 与基类构造 `ProjectileCtorGuidIsolationPatch` 统一接入 `ClassifyEntityGuidKind`：全部 `Projectile/Proyectile` 子类入 `0x4000...`，裸 `DXEntity`/`Raven`/`Colonist` 入 `0x8000...`（5 万怪极限混战下全局 ID 漂移压至 `0 ~ -2`） |
| **3** | 玩家狙击手/游侠率先产生 `0.78 -> 3.85` 格位移分叉；万怪尸潮中点抵消丢包饱和 | `ZombieMidpointCanceller` 原先仅覆盖僵尸而排除了玩家动态单位，且每物理步仅发 `3` 包、环形缓冲仅容忍 `6` 步网络延迟 | 在 [`ZombieMidpointCanceller.cs`](../src/TABCoopMod/Determinism/ZombieMidpointCanceller.cs) 纳入非平民玩家作战单位（`TypeUnit`），扩容至 `8` 包/物理步、`16` 槽环形窗口、`10` 物理步延迟容忍 |
| **4** | `3.7w ~ 5.2w` 终极尸潮中，仅 4 只女妖绕山分路（相距 `>24` 格、`IdCounterDrift=0`）即误触发 `IdCollision` 重载 | `suspectedIdShiftCount >= 3` 为小规模对局固定常数，未按同屏比对实体规模缩放，也未区分已隔离无错位的野外僵尸 | 在 [`CoopSessionManager.cs`](../src/TABCoopMod/Sync/CoopSessionManager.cs) 将阈值改为 `Math.Max(16, comparedCount / 80)`，对无 ID 偏移的野外僵尸软对齐上限放宽至 `56` 格，**同时严格保留防线 18 格 `PlayerDefenseCoarseGrid` 防空降安全墙不变** |
| **5** | 消除 `IdCollision` 后，因 `MissingOnClient=35` 连续 6 轮触发重载死锁 | 任意荒野僵尸 `maxDelta >= 8.0` 置位 `exceededThreshold` 时一刀切清空了 `favorKillZombiesForHost`；而防线 18 格内客机已击杀但主机仍存活的僵尸被防空降墙拦截（`blockedNearBase=28`），既禁止客机补生又无法回传主机判死 | 在 [`CoopSessionManager.cs`](../src/TABCoopMod/Sync/CoopSessionManager.cs) 解耦 `favorKillZombiesForHost` 与 `exceededThreshold`（仅在 `idCollisionTrip` 时抑制），并将无 ID 碰撞的 `blockedNearBase` 僵尸直接并入 `FavorKills`（单轮上限 `64`）向玩家有利方向收敛 |
| **6** | 尸潮批量判死后因 `entityDelta=14 x6` 误触发 `HARD DESYNC` 重载 | 僵尸死亡后尸体仍留在 `DXGame.Entities` 中播放 `6` 秒渐隐动画再回池；旧版 `StateHasher.EntityCount` 将 `life <= 0` 的死尸计入存活实体总数，双端回池时间差虚增 `entityDelta` | 在 [`StateHasher.cs`](../src/TABCoopMod/Determinism/StateHasher.cs) 保留死亡僵尸于 `DynamicPositions` 供秒杀对齐，但从 `EntityCount` 与校验累加器中排除 `isZombie && lifeValue <= 0` |
| **7** | 尸潮持续撞墙触发自动维修期间，因 `asyncEconFallback x6` 误触发重载 | 双端人口/电力/产能结构性预留（`Resv`）与训练队列（`Prod`）100% 一致，且 `AsyncEconAlign` 每 2 秒正常拉平差值，但持续撞墙每秒产生新的 `±4~24` 木/石自动维修扣费使库存哈希连续 6 轮非零 | 在 [`StateHasher.cs`](../src/TABCoopMod/Determinism/StateHasher.cs)、[`FactionContextManager.cs`](../src/TABCoopMod/Sync/FactionContextManager.cs) 与 [`CoopSessionManager.cs`](../src/TABCoopMod/Sync/CoopSessionManager.cs) 分离不含库存的结构性 `ReservationChecksum` 与小额在途库存波动（金币 `<= 500`、木石铁油 `<= 150` 交由 `AsyncEconAlign` 静默收敛） |
| **8** | 尸潮过阈值时物理求解轮数（`10 <-> 6`）双端各自按本地刚体数切换存在错拍隐患；旧版多阵营存档读取抛 `EndOfStreamException` | ① `AdaptivePhysicsStepPatch` 未经锁步通道对齐切换拍；② `FactionContextManager.ReadState` 缺少流版本头且先置 `IsInitialized=true` 后中断导致 P1 人口/电力归零 | ① [`NetCommand.cs`](../src/TABCoopMod/Commands/NetCommand.cs) 新增 `SyncPhysicsIterations = 16` 由主机发起锁步同拍切档；② [`FactionContextManager.cs`](../src/TABCoopMod/Sync/FactionContextManager.cs) 与 [`FactionOwnershipTracker.cs`](../src/TABCoopMod/Sync/FactionOwnershipTracker.cs) 增加 `v2` 版本头与旧档容错重建 |

---

## 3. 城门开关与墙体损毁的渲染帧（FPS）解耦机制核验

针对外部反馈“原版城门（`Gate`）开关刷新刚体与墙体（`Wall`）损毁移除由渲染帧驱动，双端 FPS 不一致会导致单位通行分叉”，经反编译 `TheyAreBillions.exe` 与 `DXVision.dll` 核查确认：**该机制在原版异步模式下确实存在，但在当前 Mod 的 `LockstepClock` 确定性沙盒中已与渲染帧率完全解耦，且实测（`H4` `18 FPS + 140ms 卡顿脉冲` vs 主机高帧率）零分叉、零额外性能损耗。**

### 3.1 反编译字节码链路核实

1. **城门开关（`ZX.Entities.Gate`）**：
   - `Gate.OnUpdate` 运行在 30Hz 逻辑步内，按 `IsIAFrameModule(10)`（确定性模式下即 `(IAIterationInt + HashCode) % 5 == 0`）检测门内/门旁单位并切换 `_Opened`：
     - **寻路网格立即更新**：当拍同步调用 `UpdateWorldGrid(!_Opened)` 修改 `DXWorldGrid` 通行阻挡位；
     - **物理刚体延迟队列**：调用 `UpdateGateBody()` 向 `DXPhysicWorld.Invoke(...)` 投递刚体创建（`Body.Create`）或销毁（`Body.Dispose`）委托，原版在 `DXGame.UpdatePhysics` 入口排空该队列。
2. **墙体/建筑损毁销毁（`DXEntity.Dispose` -> `RemoveFromScene`）**：
   - 当城墙或大门 `CLife` 归零调用 `Dispose()` 时，引擎并非当场拆除网格与刚体，而是通过 `DXGame.InvokeOnStartFrame` 投递 `RemoveFromScene()` 闭包；在 `RemoveFromScene()` 执行时才调用 `Structure.OnSceneRemoved -> UpdateWorldGrid(false)` 释放寻路格、`Physics1uGrid` 阻挡与城门附加刚体。

### 3.2 `LockstepClock` 的确定性帧尾排空与性能影响

- **为什么原版会因 FPS 分叉**：原版默认 `IsIADeterministic = false`，逻辑跑在后台线程，而 `UpdatePhysics` 与 `PostMethods_OnStartFrame.ExecuteAll()` 绑定在主线程渲染循环上。60 FPS 机器每 1 拍逻辑就排空一次队列，而 15 FPS 机器可能积压 2~3 拍逻辑才拆掉损毁墙体或打开城门刚体，导致贴门单位一边穿门而过、另一边撞门绕路。
- **Mod 内的零分叉闭环**：
  1. [`LockstepClock.cs`](../src/TABCoopMod/Determinism/LockstepClock.cs) 在模拟副核**每一个逻辑 Tick 内部**按确定性 `ShouldRunPhysicsOnTick` 固定步长调用 `_mUpdatePhysics`，使 `Gate` 的 `DXPhysicWorld.Invoke` 刚体开关严格锚定在相同的 `IAIterationInt`；
  2. 在主线程 `WaitForGameLogic_Postfix` **每一个逻辑 Tick 结束时**（即使单渲染帧追赶多个逻辑 Tick，也是每推进 1 个逻辑 Tick 立即排空 1 次），按严格 FIFO 顺序依次排空 `PostMethods_OnFinishFrame -> OnSafeLogicAndDrawing -> OnStartFrame`（`drain` 阶段），保证墙体损毁释放网格与刚体的时机在任意 FPS 下与逻辑拍 1:1 绑定。
- **性能影响**：只是将原本“每渲染帧排空一次”的同一批事件改为“每逻辑 Tick 尾排空一次”，总执行次数守恒（`O(当拍销毁/挂载事件数)`）；实测 5 万僵尸终极尸潮下 `drain` 仅耗时 **`2.8 ~ 3.4 ms/t`**（日常中后期局 **`0.02 ~ 0.20 ms/t`**），对帧率无负面负担。

---

## 4. 已实装无损峰值优化：`PrecomputedPerceptionManager` 四重节拍与 `Wait` 门控

### 4.1 问题诊断：终极尸潮中段 `precomp` 异常暴涨 `30 ~ 70 ms/tick`

在首轮 `bench_900_mf2p_sep`（2P 900% 终极尸潮）单进程与双开采样中发现：当尸潮推进至防线外围（动态刚体突破 `32,000`）时，虽然单拍真正进入 `CEntityWatcher.UpdateWatch` 的僵尸仅有 **`138 ~ 390` 只/拍**（`watch = 0.22 ~ 0.50 ms`），但并行感知预计算 `PrecomputedPerceptionManager.PrecomputeForTick` 却对 **`2,258 ~ 11,273` 只/拍** 僵尸执行了高开销的 `DXWorldGrid.GetNearestVisibleEntityAtPoint` 视线射线扫描，单拍吃掉 **`30.10 ~ 70.35 ms`**（无效计算率高达 **`94% ~ 96.5%`**）！

反编译 `ZX.Components.CBehaviour`、`ZXBehaviour` 与 `DXVision.DXBehaviour<T>.Wait` 定位到旧版预计算的 4 处漏筛：
1. **漏筛 `CBehaviour` 半频门控**：`CBehaviour.#=z5GPRaBw=()` 首行即检查 `if (!Entity.IsIAFrameModule(4)) return;`，在确定性模式下等价于 `((IAIterationInt + HashCode) & 1) == 0`，每拍天然有 **50%** 的僵尸根本不会运行行为树；
2. **漏筛 Stage 5 距离降频与休眠**：处于 `Zone 1`（`% 6 != 0`）、`Zone 2M`（`& 7 != 0`）行为树降频拍或 `Zone 2D` 静止休眠态的僵尸当拍已被 `ZombieSimulationLodManager` 跳过行为树，预计算却仍在为其做射线扫描；
3. **漏筛无目标僵尸的 `WatchInterval` 节拍门**：反编译 `ZXBehaviour` 全节点图证实，无条件调用 `UpdateWatch(false)` 的节点 `#=ztNf8Y1RYpDKu_s1g7A==` 为未引用的死代码，而 `UpdateWatch(true)` 仅存在于已有目标的近战攻击序列 `#=ziIZTZxrT16VN` 内部；因此当 `prevTarget == null && ExtraAttackCommand == null` 时，僵尸唯一能抵达 `UpdateWatch` 的入口是节拍门 `#=z5O$3wVJdMoVTAfFU1A==(mult = 1 或 2)`（周期 `num * mult * EntityWatchInterval`）；
4. **漏筛处于 `Wait` 动画读条中的前排僵尸**：数千只正在围殴城墙（每次挥爪攻击后进入数百毫秒 `Wait` 动作后摇）或驻足停顿的僵尸，在 `DXBehaviour<T>.Wait` 内直接返回 `DXIAResult.Running`，不会重入索敌节点。
   > **反编译关键陷阱防范**：`DXBehaviour<T>.Wait` 的 `onExit` 回调只清零 `WaitDuration = 0`，**不会清空 `WaitStart`**（`WaitStart` 在首次等待后永久保持 `HasValue == true`）！且 `DXBehaviourData.CurrentFixedNode` 为 `DXVision.dll` 的 `internal` 属性（受铁律 #3 约束，直接访问在 CLR 4.6 JIT 期会抛 `MethodAccessException`）。因此必须通过 `new DynamicMethod("TABCoop_Perc_IsWaiting", ..., skipVisibility: true)` 同时校验 `!NeedReset && WaitDuration > 0 && CurrentFixedNode?.Name == "Wait" && WaitStart.HasValue && gameTime < WaitStart.Value + WaitDuration`。

### 4.2 无损保障机制与代码落地

- **代码位置**：
  - [`ZombieSimulationLodManager.cs`](../src/TABCoopMod/Determinism/ZombieSimulationLodManager.cs)：新增只读线程安全查询 `WillZombieSkipBehaviourInPrecompute(DXEntity entity, Point rawCell, int simTick)`；
  - [`LockstepClock.cs`](../src/TABCoopMod/Determinism/LockstepClock.cs)（`PrecomputedPerceptionManager`）：扩展 `TABCoop_Perc_Cfg` 读取 `EntityWatchInterval` 与 `ExtraAttackCommand != null`，新增 `TABCoop_Perc_IsWaiting` `DynamicMethod`，并在 `PrecomputeRange` 入口串联四道前置过滤门。
- **为什么 100% 数学无损**：
  `PrecomputedPerceptionManager` 本质是同拍只读查询结果缓存。对于任何极少数特殊路径未预计算的僵尸，当其真正执行到 `PrecomputedWatcherPatch` 时，`TryApplyPrecomputed` 返回 `false` 并**自动回退执行原版确定性 `CEntityWatcher.UpdateWatch`**，计算结果、目标决胜排序与随机流与优化前 **bit-for-bit 完全一致**。
- **确定性门禁回归**：`6666_Backup.zxsav` 双进程 180 拍回放校验 **`PASS: 180 ticks identical`（`common=8787, moved(>0.01)=0, maxDx=0, maxDy=0`）**。

### 4.3 优化前后 900% 终极尸潮实测性能对比

在完全相同的 `bench_900_mf2p_sep.zxsav`（2P 独立基地 VO 900% 终极波全图唤醒，`zDorm = 0`）单进程确定性压测下对比同 Tick 窗口指标：

| 终极尸潮采样点 | 动态刚体 / 活跃更新实体 | 指标项 | 优化前基线 | 实装四重门控后 | 净收益 |
| :--- | :---: | :--- | :---: | :---: | :---: |
| **`Tick = 360`**<br>（前锋接触防线） | `32,332` / `35,044` | `precomp` 预计算耗时与次数<br>`logic` 副核逻辑耗时<br>整拍耗时与单机等效 TPS | `30.10 ms` (`2,258`/t)<br>`76.7 ms`<br>`111.7 ms` (**`8.9 TPS`**) | **`1.85 ms` (`56`/t)**<br>**`48.6 ms`**<br>**`83.0 ms` (`12.0 TPS`)** | `precomp` **-93.9%**（射线数 **-97.5%**）<br>`logic` 立省 **`-28.1 ms/t`**<br>TPS 提升 **`+34.8%`** |
| **`Tick = 480`**<br>（多路尸潮合流） | `34,963` / `37,680` | `precomp` 预计算耗时与次数<br>`logic` 副核逻辑耗时<br>整拍耗时与单机等效 TPS | `48.20 ms` (`3,412`/t)<br>`96.4 ms`<br>`132.8 ms` (**`7.5 TPS`**) | **`2.14 ms` (`109`/t)**<br>**`53.5 ms`**<br>**`93.2 ms` (`10.7 TPS`)** | `precomp` **-95.6%**（射线数 **-96.8%**）<br>`logic` 立省 **`-42.9 ms/t`**<br>TPS 提升 **`+42.7%`** |
| **`Tick = 600`**<br>（重兵压城交火） | `37,534` / `40,260` | `precomp` 预计算耗时与次数<br>`watch` 命中率 (`pre / total`)<br>`logic` 副核逻辑耗时<br>整拍耗时与单机等效 TPS | `70.35 ms` (`4,544`/t)<br>`245 / 267` (`91.8%`)<br>`126.9 ms`<br>`162.8 ms` (**`6.1~7.4 TPS`**) | **`2.56 ms` (`235`/t)**<br>**`248 / 271` (`91.5%`)**<br>**`58.4 ms`**<br>**`104.9 ms` (`9.5~9.8 TPS`)** | `precomp` **-96.4%**（立省 **`-67.8 ms/t`**）<br>命中率无损保持 **`91.5%`**<br>`logic` 腰斩 **`-54.0%`**，TPS **`+35%~55%`** |
| **`Tick = 720`**<br>（4 万刚体围城推进） | `40,056` / `42,802`<br>（总实体 `126,524`） | `precomp` / `watch` / `logic` / `TPS` | （优化前 72s 仅推进至 Tick 602） | `precomp = 2.70 ms` (`587`/t)<br>`watch = 0.37 ms` (`284/308`, `92.2%`)<br>`logic = 64.8 ms`, **`8.6 TPS`** | 同等 72 秒真实时间内多推进 **`+128` 个模拟 Tick** |
| **同机双开联机压测**<br>（`Tick = 1200 ~ 1320`，`PhysUlp=2 + Chaos`） | `47,840 ~ 49,620` / `50,404 ~ 52,659`<br>（双实例合计 **`9.9 万`** 刚体） | 主机 `precomp` 耗时与次数<br>主机 `logic` / `frame`<br>同步与重载指标 | `41.7 ~ 68.8 ms` (`9,734 ~ 11,273`/t)<br>`logic = 140 ~ 166 ms` / `frame = 215 ~ 250 ms`<br>`AutoResync = 0`（推进至 Tick 1230） | **`8.15 ~ 9.23 ms` (`2,291 ~ 2,479`/t)**<br>**`logic = 97.2 ~ 103.9 ms` / `frame = 161.5 ~ 191.5 ms`**<br>**`Errors = 0, AutoResync = 0, IdCol = 0, MissingOnClient = 0`** | 双开抢核围城峰值下 `precomp` 仍削减 **`80% ~ 87%`**（单拍省 **`33 ~ 59 ms`**），同等时长多推进 **`+95` Tick** |

---

## 5. 剩余极限尸潮峰值瓶颈拆解与有损方案风险留档（待后续研究）

在砍掉 `precomp` 虚高开销后，以 `40,056 ~ 59,255` 个全图唤醒动态刚体（`zDorm = 0`）的极限状态剖析，Mod 联机同步层（`coopTick`）仅占 **`0.5% ~ 1.2%`**，剩余 **97%+** 的耗时全部集中在以下三大底层引擎硬瓶颈：

### 5.1 剩余三大硬瓶颈全景拆解（以 `40,056` 动态刚体单拍 `~105 ms` 为例）

| 占比排序 | 模块名称 | 单拍均摊耗时 | 底层机制与硬边界 |
| :---: | :--- | :---: | :--- |
| **1** | **单核串行 `DXEntity.Update()` 循环**<br>（`logic` 主体，`42,802` 活跃实体） | **`~60 ~ 62 ms/t`**<br>（占 `~56%`） | 当全图进入终极尸潮总攻时，`zDorm = 0`（无休眠野怪）；尽管 `Zone 1 / Zone 2M` 已跳过 `12,677/t` 次远距行为树，但：① `4.28 万`个实体仍需每拍在 `DedicatedSimWorker` 单核遍历执行 `CMovable` 航点推进、精灵动画步进与迷雾更新；② 压入防线 `12` 格内的上万只 `Zone 0` 交火僵尸必须保持原版全频行为树、受击扣血与近战寻敌。 |
| **2** | **非托管 `Chipmunk2D` 原生求解器 `Space_Step`**<br>（`phys` 内部，`12 Hz × 0.4` 均摊） | 单步 `~56.5 ms`<br>**均摊 `~22.6 ms/t`**<br>（占 `~21%`） | 位于非托管 C 动态库 `DXPhysicsNative.dll` 内部单线程运行。即使已锁步自适应降为 `pIter = 6`，`4 万 ~ 5.9 万`个动态圆形刚体在峡谷隘口与石墙前高密度挤压形成超大型接触约束岛（Contact Island），窄相碰撞检测与脉冲迭代仍是纯 C 单核吞吐瓶颈（受铁律 #1 限制不可修改磁盘 DLL）。 |
| **3** | **托管与原生物理桥接 `physFor1 + physFor2`**<br>（`12 Hz × 0.4` 均摊） | 单步 `25.8 + 17.6 ms`<br>**均摊 `~17.4 ms/t`**<br>（占 `~16%`） | - `physFor1`（单步 `25.8 ms`）：因 `zDorm = 0` 全部刚体在移动（`skip=0/p`），需单核顺序遍历 4 万刚体计算速度推力并跨 P/Invoke 写入 `cpBody`（`cpBodyActivate` 写侵入式 `arbiterList` 链表不可盲目并行）；<br>- `physFor2`（单步 `17.6 ms`）：4 核裸指针回读仅占小头，大头在于 4 万移动实体跨格时单核更新 `DXWorldGrid` 单元格双链表（`UpdateCellPosition`）。 |

---

### 5.2 专项评估留档：为什么不能在 `Zone 2` 直接关闭同阵营刚体互撞（`BodyCollisionMask & ~2u`）

针对“能否在远离防线的 `Zone 2`（`> 32` 格）临时清掉僵尸刚体碰撞掩码中的 `Dynamic (2u)` 位，让赶路尸潮互相穿模以削减 `Space_Step` 窄相开销”这一设想，反编译 `ZX.Entities.Unit`、`ZX.Entities.Zombie` 与 `DXVision.DXPhysicBody` 得出以下精确结论，留档备查，**现阶段不予实装**：

#### 1. 原版碰撞掩码位定义（反编译实证）
- 普通僵尸刚体参数：`CategoryMask = 2u`（动态单位），`BodyCollisionMask = 14339u = 1u (Terrain 山体/树林/水) | 2u (Dynamic 单位互撞) | 2048u (Structure) | 4096u (Building) | 8192u (DefensiveStructure)`。
- 僵尸 A* 寻路阻挡掩码：`Zombie.PathfindingMask` 仅检查静态地形与建筑（`1u | 4096u` 等，女妖翻墙前含 `8192u`），**本就不包含 `2u` 动态单位位**。

#### 2. 虽然不直接破坏 A* 寻路，但会引发 4 项严重玩法失真与视觉/物理副作用

1. **破坏峡谷/桥头“天然物理限流阀（Chokepoint Metering）”，显著放大终极波撞墙瞬时难度（最核心玩法影响）**：
   - 原版《亿万僵尸》的防线承压曲线高度依赖地形瓶颈：当 5,000 只僵尸从地图边缘刷出并途经 `Zone 2` 内的 3~4 格宽林间窄道或山谷口时，依赖 `2u` 同阵营刚体互撞产生排队拥堵，将大军自然拉长成一条绵延 **20 ~ 40 秒** 的纵深长龙，使玩家的狙击塔、震荡塔、泰坦与死神能分批逐波消化；
   - 一旦在 `Zone 2` 关闭 `2u` 互撞，5,000 只僵尸在百格荒野的狭窄山口将**零阻力无限叠成同一个坐标点同步穿行**，原本跨越半分钟的波次流量被压缩成高密度“僵尸炸弹”在同一秒抵达 `Zone 1` 防线前沿，直接击穿震荡塔/AOE 的冷却节奏并改写关卡攻防平衡。
2. **`Zone 2 -> Zone 1` 边界重开碰撞时的“高重叠刚体脉冲爆炸（Impulse Explosion）”**：
   - 当数百只完全重合在同一格内的僵尸跨入 `32` 格边界恢复 `CollisionMask |= 2u` 时，Chipmunk2D 求解器会在下一物理步检测到深度穿透（Penetration Depth 达整个刚体直径），瞬间施加极大的位置修正脉冲（Bias Impulse）：
     - 轻则视野边缘成群僵尸像弹珠一样向四周猛烈炸开；
     - 重则外圈僵尸被高速挤入紧邻窄道的树林/山体静态多边形边缘卡死，或因双端微小的跨界拍差引发剧烈位移跳变。
3. **全图视野（奇观「沉默窥探者」/ 瞭望塔 / 雷达塔）下的严重“纸片人单线”视觉穿帮**：
   - 后期高难对局玩家普遍会建造功能奇观**「沉默窥探者」（`TheGreatTelescope`，`ShowFullMap = true`）**或外扩雷达塔观察远方尸潮动向；
   - 关闭互撞后，原本铺满整个山谷、极具压迫感的尸海洪流，在全图视野下会退化成**一条只有 1 格宽的“贪吃蛇单线”**——几百个奔跑模型完全重影闪烁，且脚底半透明圆形阴影（`CShadow`）叠加成一团漆黑墨点。
4. **动态改写 `cpShape` 掩码的原生维护成本与确定性顺序风险**：
   - 在 `Zone 2 <-> Zone 1` 交界处频繁修改数千个刚体的 `CollisionMask` 需要跨 P/Invoke 改写原生 `cpShape->filter` 并触发碰撞对（`cpArbiter`）批量销毁与重建，不仅抵消部分收益，还可能改变原生哈希桶内碰撞对的建立顺序。

---

### 5.3 后续可进一步探索的低风险优化研究方向

若未来版本希望将 `5 万 ~ 6 万` 刚体极限终极波的单机等效帧率从当前的 `8 ~ 12 TPS` 进一步推高至 `14 ~ 18+ TPS`，建议优先沿以下**不破坏隘口物理限流与可视表现**的方向立项研究：

1. **`physFor1` 两阶段动静分离与恒速短路研究**：
   - 在 `zDorm == 0` 的终极波赶路期，沿长直路线匀速行进且上一物理步未发生碰撞速度偏转的远场僵尸，研究能否在只读预筛阶段判定其目标推力向量未变且 `cpBody` 已处于激活态，跳过冗余的托管层速度重算与跨边界 P/Invoke 调用。
2. **仅限「战争迷雾未探明区（`!ShowFullMap && !IsWatched`）」的超远场流量等效排队模型**：
   - 若未来确需削减百格黑雾外的原生刚体对数，绝不能简单清零碰撞任其无限叠点，而应研究“带单格容量上限（如每 `1×1` 格最多容纳 `2~3` 只）的软格子限流”或“刷怪点分批错峰激活”，在不丢失峡谷限流吞吐率且玩家肉眼完全不可见的前提下降低活跃刚体峰值。
3. **`Zone 2M` 超远距纯直线赶路段 `DXEntity.Update` 组件级精简**：
   - 当前 `Zone 2M` 跳过了 `ZXBehaviour` 与部分 `CMovable` 转向，但每拍仍进出 `DXEntity.Update()` 虚方法遍历组件列表（含无敌/满血状态下的 `CLife`、无音效区组件空转等）。后续可反编译审计远距满血冲锋僵尸在非 LOD 拍真正产生副作用的最小操作集（仅航点距离扣减与位置推进），评估组件级快路径的无损可行性。
