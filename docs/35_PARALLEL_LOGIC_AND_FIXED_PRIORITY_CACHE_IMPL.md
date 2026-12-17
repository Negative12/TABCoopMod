# 35. 逻辑层两阶段并行分流、行为树固定节点零 GC 缓存与 `physFor1` 确定性直写

> 日期：2026-12-17  
> 关联前置文档：`docs/34_DETERMINISTIC_PHYSICS_OVERRIDE_EXPERIMENT_AND_IMPL.md`（物理层定点覆写，提交 `356811d`）  
> 目标：继物理层定点后端之后，进一步攻克大规模尸潮下的逻辑层 CPU 瓶颈（`bench_900_mf3p_sep.zxsav` 下 `logic = 49~67 ms/t`），在保持 100% 跨核/跨机确定性前提下完成：
> 1. **`physFor1` 确定性物理并行直写补齐**（消除确定性物理模式下 `physFor1` 退化回串行与休眠静止判定盲区）；
> 2. **原版引擎 GC 缺陷的全局无损修复**（`DXBehaviour<BData>.Run` 静态缓存 `FixedNodesWithHigherPriority`）；
> 3. **可开关的实验性逻辑层两阶段并行执行器**（`S4`，新增大厅「实验 · 逻辑层并行」开关并与「实验 · 物理层覆写」并排同步）。

---

## 一、实机遥测复盘与隔离沙箱实验

### 1.1 为什么“只把 M3 扁平行军放进并行阶段”收益有限？

核查最新实机压测数据 `reports/swarm_opt_default_mf3p_v031_stagec.json`（`tick=180`，`actEnt=37,867`，`zTotal=34,911`，`zDorm=9,633`）：
- `watchMs = 0.31 ms`、`pathMs = 0.17 ms`、`precompMs = 0.08 ms`、`movSyncMs = 0.40 ms`，此前优化的专项合计不足 `1 ms`；
- `ZombieSimulationLodManager.PreClassifySlots` 在 `v0.3.1` 已经跑在 `Parallel.For` 上；
- 剩余 **`~50+ ms`** 实际几乎全部花在逃出 M3 快路径、每拍仍调用完整 `InvokeEntityUpdate(ent)` 的 **`~11,400` 只僵尸 + `~2,950` 个人类/建筑** 上，核心开销来自两部分：
  1. **`DXBehaviour<BData>.Run` 行为树解释器**：单次 `BHZombie.Root` 遍历 15~25 个 `DXNode`，每节点带嵌套 `try/catch`、委托跳转与 `HashSet<uint>`（`OpenNodes/RunningNodes`）增删；
  2. **原版隐藏 GC 炸弹（`DXNode.cs:79-94` + `DXBehaviour.cs:124`）**：凡实体处于固定节点（`data.CurrentFixedNode != null`，如攻击中的僵尸、射击/等待中的人类与防御塔），原版每拍都调用 `NodesWithHigherPriority.Where(node => node.IsFixed)`——对一棵运行期永不变更的静态树反复递归分配 `List`、`new DXNode[1]` 及多层 LINQ `.Take().Union().Union().Where()` 迭代器。

### 1.2 隔离沙箱 `.NET CLR 4.0.30319 x64` 对照实验

在隔离沙箱（40,000 实体：36,000 活跃僵尸 + 4,000 人类/建筑，真实复现 `DXNode<TData>` / `DXBehaviour<TData>.Run` 解释器 + 5 组件 `EventOnUpdate` 多播，60 ticks，限制 `≤4` 核）测得：

| 策略 | 线程数 | 总耗时 (ms/t) | Phase A (并行) | Phase B (串行) | 加速比 | 60t Gen0 GC | 跨核/对照哈希 (FNV-1a) |
| :--- | :---: | ---: | ---: | ---: | ---: | ---: | :--- |
| **`S0` 当前 `v0.3.1` 基线**（并行预分类 → 全量串行） | 4 | 16.21 | 0.66 | 15.55 | 1.00× | **38** | `0xF3AECEAE1EBDDDC5` |
| **`S0c` 仅加 `CacheFixedPriority`**（不改并行） | 4 | **12.89** | 0.79 | 12.10 | **1.26×** | **0** | `0xF3AECEAE1EBDDDC5` (一致) |
| **`S1` 仅把 M3 `Flat+Fog` 移进 Phase A 并行** | 4 | 14.51 | 1.57 | 12.95 | 1.12× | 39 | `0xF3AECEAE1EBDDDC5` (一致) |
| **`S2` 并行执行非 Zone 0 安全僵尸真实 `DXBehaviour.Run`** | 1 | 19.75 | 10.26 | 9.49 | 0.82× | 38 | `0xF3AECEAE1EBDDDC5` (一致) |
| **`S2` 并行执行非 Zone 0 安全僵尸真实 `DXBehaviour.Run`** | 4 | **9.54** | **2.59** | 6.95 | **1.70×** | 38 | `0xF3AECEAE1EBDDDC5` (一致) |
| **`S4` = `S2` + `CacheFixedPriority`（100% 无损）** | **4** | **7.91** | 3.15 | **4.76** | **2.05×** | **0** | **`0xF3AECEAE1EBDDDC5` (与原版比特一致)** |
| **`S5` = 非 Zone 0 行军绕过 `DXNode` 树 + `CacheFixedPriority`** | 2 | **6.92** | 2.64 | 4.29 | **2.34×** | **0** | `0xAE9D8CF3061A730F` (跨核一致) |

> 实验结论：
> 1. 单纯并行化 M3 仅有 ~12% 收益；
> 2. 缓存 `FixedNodesWithHigherPriority` 单项即可将 2 秒内 `38` 次 Gen0 GC 压到 **`0`** 并带来 **26%** 纯加速，且 100% 数学无损，应作为**全局默认补丁**；
> 3. 将非 Zone 0 安全僵尸的真实更新推入 Phase A（`S4`）可与原版单核保持 **100% 比特级一致**并将总逻辑耗时压半（**2.05×**），作为新的实验性开关落地。

---

## 二、本次工程改动明细

### 2.1 `physFor1` 确定性物理并行直写与休眠静止判定补齐

- **`src/TABCoopMod/Determinism/DeterministicPhysics/DeterministicPhysicsEngine.cs`** & **`DeterministicPhysicsWorld.cs`**
  - 新增 4 个无锁单刚体读写接口（每个刚体句柄映射独立 `BodySlot`，多核写互不重叠槽位零竞争）：
    - `IsBodyAtRestZeroVelAndForce(IntPtr handle)`
    - `TryReadVelFast(IntPtr handle, out PointF vel)`
    - `TryReadStateForPhys1(IntPtr handle, out PointF vel, out float mass, out PointF force)`
    - `WriteForceDirect(IntPtr handle, PointF force)`
- **`src/TABCoopMod/Determinism/SwarmAlgorithmicOptManager.cs`**
  - `TryRunParallelStartUpdatePhysics` 与 `RunParallelPhys1Worker` 新增 `detPhys = DeterministicPhysicsWorld.IsActive` 分支，在开启物理层覆写时直接走定点引擎无锁读写路径，不再要求原生 `NativePhysicsDirectAccessor.IsEnabled` 或退化到串行回退队列。
- **`src/TABCoopMod/Determinism/ZombieSimulationLodManager.cs`**
  - `PreClassifySlots`、`PreClassifyAndExecuteSafeParallelSlots` 与串行休眠检查统一在 `DeterministicPhysicsWorld.IsActive` 时通过 `TryReadVelFast` 读取速度判定静止。

### 2.2 全局默认无损补丁：`DXBehaviourFixedPriorityCachePatch`

- **归类说明**：原版 `DXNode<TData>.NodesWithHigherPriority` 的每拍 LINQ 堆分配属于确定性无关的引擎性能/GC 缺陷，静态缓存后行为 100% 数学等价，因此作为**全局默认开启补丁**（与 M1/M2/M3/M4 同级，不放进实验开关；保留 `TABCOOP_OPT_BEH_FIXED_CACHE=0` 环境变量供 A/B 回归关闭）。
- **新增 `src/TABCoopMod/Determinism/DXBehaviourFixedPriorityCachePatch.cs`**
  - `DXBehaviourDataAccessors`：遵循跨程序集 `internal` 成员访问铁律，通过 `DynamicMethod(..., skipVisibility: true)` 编译 `DXBehaviourData` 的 `CurrentFixedNode`（get/set）、`OpenNodes`、`RunningNodes`、`_TempList` 零开销访问器。
  - `DXBehaviourFixedPriorityRunner<TData>`：使用线程安全 `ConcurrentDictionary<DXNode<TData>, DXNode<TData>[]>` 按节点对象引用缓存 `NodesWithHigherPriority.Where(n => n != null && n.IsFixed).ToArray()`（兼容第三方 ModLoader 自定义行为树节点），并用零分配 `for` 循环精确复现原版 `DXBehaviour<TData>.Run` 固定节点分支（含高优先级抢占后 `Close(data)` 早退及 `OpenNodes`/`RunningNodes` 逆序关闭清理）。
  - `DXBehaviourFixedPriorityCachePatch`：补丁闭泛型 `DXBehaviour<ZX.Behaviours.BData>.Run(DXNode<BData>, BData)`；当 `CurrentFixedNode == null` 或开关关闭时单分支快速放行。

### 2.3 实验性功能开关「实验 · 逻辑层并行」与 `S4` 两阶段并行执行器

#### A. 配置、持久化与协议同步
- **`src/TABCoopMod/Testing/TestHarnessConfig.cs`**
  - 新增 `OptBehFixedCache`（默认 `true`，`TABCOOP_OPT_BEH_FIXED_CACHE`）；
  - 新增 `ExperimentalParallelLogic`（默认 `false`，`TABCOOP_EXP_PAR_LOGIC`）与 `HasExperimentalParallelLogicEnv`。
- **`src/TABCoopMod/Core/LocalPreferencesStore.cs`**
  - 新增 `ExperimentalParallelLogic`（默认 `false`）、`SetExperimentalParallelLogic`、`ToggleExperimentalParallelLogic`，持久化至 `TABCoopMod_Prefs.txt` 的 `experimental_parallel_logic=0/1`。
- **`src/TABCoopMod/Sync/CoopSessionManager.01/02/03/05`**
  - 新增 `SyncedExperimentalParallelLogic`、`ExperimentalParallelLogic`、`IsExperimentalParallelLogicLockedByEnv`、`SetExperimentalParallelLogic`、`ToggleExperimentalParallelLogic`、`ApplySyncedExperimentalParallelLogic`；
  - 大厅同步：`LobbyRosterSync` 尾部追加可选布尔字段（向后兼容旧包长度检查）；
  - 开局同步：`SessionStart` 复用 `swarmOptFlags` 空闲位 `SessionStartSwarmFlag_ExpParLogic = 1 << 3`（同步纳入 `ComputeSessionStartConfigDigest`）；
  - `StopSession()` 自动将开关状态清零复位。

#### B. 大厅 UI 与双语本地化
- **`src/TABCoopMod/UI/CoopLobbyWindow.cs`** & **`src/TABCoopMod/Localization/LocTable.Lobby.cs`**
  - 右侧设置面板第 3 行实验区改为与第 1、2 行完全对齐的两列网格：左列「实验 · 物理层覆写」，右列「实验 · 逻辑层并行」（含环境变量锁定提示与 `toggle_parallel_logic` 控制命令）；
  - 客机只读提示框（`hintH = 212f * u`）同步展示物理层覆写与逻辑层并行两项实验开关状态；
  - 补全 `lobby.lbl_exp_par_logic`、`lobby.exp_par_logic_desc`、`lobby.exp_par_logic_desc_env`、`lobby.client_hint_par_logic_on/off` 等中英文词条。

#### C. `S4` 两阶段并行逻辑执行与安全边界
- **`src/TABCoopMod/Determinism/LockstepClock.01_CoreAndWorker.cs`**
  - 新增 `[ThreadStatic] internal static bool IsParallelLogicSubWorker`，`IsLogicWorkerActive()` 对并行 Phase A 子 Worker 放行，确保 `DXRandom` 作用域、时间读取与 `ZXBehaviourRunRngScopePatch` 正确识别模拟线程上下文。
- **`src/TABCoopMod/Determinism/LockstepClock.03_Pathfinding.cs`**
  - 为 `FindPath*` 补丁增加 `if (LockstepClock.IsParallelLogicSubWorker) lock (_parallelSubWorkerPathLock)` 兜底互斥保护，防止极端场景下意外触发寻路写竞争。
- **`src/TABCoopMod/Determinism/SwarmAlgorithmicOptManager.cs`**
  - 新增无共享计数器副作用的 `RunFlatZombieStepDirectNoStats(DXEntity)` 供 Phase A 多核直接调用。
- **`src/TABCoopMod/Determinism/ZombieSimulationLodManager.cs`**
  - 将 `_activeSequentialZombie` 与 `_activeSequentialSkipStep` 升级为 `[ThreadStatic]`，`ShouldSkipZombieBehaviourThisTick` 在子 Worker 上改用 `Interlocked.Increment` 计数；
  - 在 `_fastInspectZombie` 编译的 IL 中新增 `StateBit_SafeParallelMov = 1 << 5`（验证 `CMovable._LastDestinyProcessed == TargetPosition.Value` 且 `DirectPath || Path.Count > 1`，数学保证非 `%180` 拍不触发 A* 寻路请求）；
  - 开启 `EffectiveExperimentalParallelLogicEnabled` 时进入两阶段并行主循环：
    - **Phase A（`Parallel.For` 多核执行）**：仅对严格满足安全不变量的僵尸在当拍直接并行执行：
      1. 标准僵尸更新类型（`isStdZombieUpdate`），排除 Boss、特种远程及第三方覆写子类；
      2. 远离全部玩家实体与防御塔（`(flags & (TileFlag_Zone0Inner | TileFlag_Zone0Special)) == 0`，且 `ZombieWatcherCoarseGrid.IsAreaEmptyAroundZombie(cellX, cellY, 15.0f)` 为真），确保不可能被 Phase B 任何武器/单位伤杀或交火；
      3. 无紧急状态、无禁用状态、无需更新运动学托管状态（`!needKin`）；
      4. 满足上述条件时，并行执行 `M3 Flat+Fog`、`PreAct_InvokeSkipStep`（排除 `%30` 音效拍与多阵营基地沦陷态）以及 `PreAct_InvokeFull`（额外要求 `AttackCC`、`MovableMarchFar`、`SafeParallelMov`、不在噪音场 `(flags & TileFlag_InNoiseField) == 0` 且排除 `%119` 呼叫周边拍与 `%180` 路径复检拍）；
      5. 每 Worker 独立累加统计与局部去重 `touchedSwarmTiles`，仅把剩余未完成槽位压入每 Worker 紧凑 `seqQueue`。
    - **Phase B（单核保序提交）**：合并局部 `swarmTiles` 与统计指标，仅按 Worker `0..wCount-1` 的严格升序索引遍历 `seqQueue`（覆盖全部 Zone 0 交火、人类、防御塔、建筑、休眠装箱与边界回退），最后处理本拍新生成实体。
  - 关闭开关时走原逻辑路径，零额外开销、零行为变更。
- **`src/TABCoopMod/Determinism/LockstepClock.02_SandboxAndVisualPatches.cs`**
  - `[Perf]` 日志在 `parLogic > 0` 时追加 `parLogic=<N>/t` 观测指标。

---

## 三、单元测试与验证状态

运行 `dotnet test tests/TABCoopMod.Tests/TABCoopMod.Tests.csproj -c Release -m:2 --no-restore --verbosity normal`：
- 编译：**0 错误、0 警告**（同步修复 `DeterministicPhysicsTests.cs:201` 原先的 `CS0675` 警告）；
- 测试：**`147 / 147` 全部通过**（`6.36s`），新增 5 项测试（见 `tests/TABCoopMod.Tests/DeterministicPhysicsTests.cs`）：
  1. `DeterministicPhysics_Phys1DirectAccessors_ParallelForceWriteMatchesSequentialBitExact`：512 刚体 4 核并行写力与单核串行 20 步后状态哈希 100% 一致；
  2. `DXBehaviourFixedPriorityRunner_MatchesVanillaSemantics_AndZeroAllocates`：与原版 `DXBehaviour<T>.Run` 执行轨迹/返回值/高优先级打断与关闭计数 100% 一致，且连续 25,000 次调用 **Gen0 GC = 0**；
  3. `DXBehaviourFixedPriorityCachePatch_ResolvesRealGameTargetMethod`：在真实 `TheyAreBillions.exe` 上精准解析 `DXBehaviour<BData>.Run`（同步通过 `AllHarmonyPatchClasses_ResolveNonNullTargets_AndValidHookMethods` 全量契约测试）；
  4. `CoopSessionManager_ExperimentalParallelLogic_SyncsAndResetsCleanly`：验证同步与 `StopSession` 复位；
  5. `LockstepClock_ParallelLogicSubWorker_IsThreadStaticIsolated`：验证 `[ThreadStatic]` 子 Worker 标记跨线程隔离。

### 待实机验收项
- 待本地训练环境空闲后，在 `bench_900_mf3p_sep.zxsav` 上实机对比以下 4 组开关组合的 `logic` / `phys` / `physFor1` / `parLogic` 实测帧时及双机联机一致性：
  1. 原版物理 + 串行逻辑（含默认 `OptBehFixedCache` 全局补丁）；
  2. 物理层覆写 + 串行逻辑；
  3. 原版物理 + 逻辑层并行；
  4. 物理层覆写 + 逻辑层并行全开。
