# 36. 线程分配差距深度分析、预设顺序（`OrderKey`）确定性并行方案与纯 CPU 初期实验报告

> 日期：2026-12-29  
> 关联前置文档：  
> - `docs/34_DETERMINISTIC_PHYSICS_OVERRIDE_EXPERIMENT_AND_IMPL.md`（实验 · 物理层覆写）  
> - `docs/35_PARALLEL_LOGIC_AND_FIXED_PRIORITY_CACHE_IMPL.md`（实验 · 逻辑层并行与固定节点零 GC 缓存）  
> - `docs/26_SWARM_ALGORITHMIC_OPT_AB_BENCHMARK.md`（M1~M6 极限尸潮算法优化套件）  
> - `docs/29_SYNC_DETERMINISM_GAP_AUDIT_AND_ROADMAP.md`（确定性基线审计）  
>  
> 目标：系统性剖析在同时开启「实验 · 物理层覆写（`ExperimentalPhysicsOverride`）」与「实验 · 逻辑层并行（`ExperimentalParallelLogic`）」后，联机 Mod 与原版多线程在后期极限尸潮下仍存在明显性能差距与掉刻的根因；建立基于**预设创建顺序（`OrderKey`）**的确定性并行理论边界与落地路线；并通过**纯 CPU 零 GPU 隔离基准实验（L1 + Exp 1 ~ Exp 5）**提前验证关键瓶颈与核心原型。

---

## 一、原版多线程 vs 当前双实验开关：线程分配全景对比

### 1.1 架构级线程分配全景对照表

通过对 `DXVision.dll`（`DXGame`、`DXHelper_Task`、`DXPhysicWorld`、`DXWorldGrid`、`DXScene`）与 `TheyAreBillions.exe`（`CMovable`、`CEntityWatcher`、`ZXBehaviour`）反编译核对，以及对 Mod 当前代码的逐行审计，两者在满载战斗期的实际线程调度对比如下：

| 维度 | 原版《They Are Billions》多线程 | 当前 Mod（双实验开关全开） | 核心差距 |
| :--- | :--- | :--- | :--- |
| **顶层并发管线** | **4 条独立管线并发**：主线程渲染 + 独立 `_ThreadPhysic`（12Hz，仅在读写同步处短锁 `DXPhysicWorld.Sync`）+ `_TaskLogic`/`_TaskGameTime`（30Hz）+ 1~4 条后台 `LongRunning` 寻路线程 | **逻辑 + 物理在单条 `DedicatedSimWorker` 上串行串联**（`LockstepClock.02` L344–396）；补拍 Tick #2 在主线程同步硬跑；无异步寻路线程 | 延迟从 `max(Logic, Physics)` 退化为 `Logic + Physics + Pathfinding` |
| **逻辑层并发覆盖面** | `DXGame.UpdateGameLogic()` 对 `_Entities` 全量实体调用 `DXHelper_Task.For(0, count, ..., 100)`，**100% 实体（含交火僵尸、人类、防御塔、弹道、Boss）全核并行** | `ZombieSimulationLodManager.PreClassifyAndExecuteSafeParallelSlots`（L2222–2465）仅将远离防线、非噪音场、非特种/Boss、非路径重算拍、且无失守基地的标准行军僵尸放入 Phase A；**100% 人类/塔/建筑/弹道 + 全部 Zone 0 交火僵尸 + 全噪音场僵尸（36 格半径）均回退到单线程 Phase B** | 后期开火后，最耗时的 Zone 0 交火群与防线人类几乎 **100% 退回单核** |
| **可用工作核上限** | `DXHelper_Task.NCores = Environment.ProcessorCount`（12~32 核直接拉满） | `TestHarnessConfig.ParallelWorkers` 默认 `Math.Min(4, ProcessorCount)`（L310–311）；`DeterministicPhysicsWorkerPool.MaxWorkers = 4` 硬编码写死（L14） | 12 核机器仅用到 33% 核数，16~24 核机器浪费更严重 |
| **线程池隔离** | 渲染与逻辑在 `DXHelper_Task` 内统一走自有分块机制 | 逻辑并行、感知预计算、`physFor1`、`physFor2`、M6 全部提交到 **CLR 4.6 全局 ThreadPool**，与主线程 `DXScene.RenderObject` 每帧派发的 `NCores` 个渲染任务直接争抢同一线程池 | 短屏障阶段出现显著调度抖动与尾延迟放大（Exp 5 实测相差 `2.81×`） |
| **物理引擎查询与步进** | 原生 C++ `DXPhysicsNative`（Chipmunk）内部 C++ 空间哈希加速，增删刚体为局部 `O(1)` 哈希维护 | `DeterministicPhysicsEngine` 的 `Step()` 为 Q16.16 定点 9 色并行（`W<=4`）；但**存在隐藏的 `_dynTopologyDirty` 战斗期查询雪崩缺陷**（见第二节） | 交火期每拍几十次僵尸死亡/弹道生成导致 `QueryRadius`/`RayCastBody` 退化 **23×** |
| **寻路与流场重建** | 独立后台 `PathFinding Thread` 异步计算，不阻塞逻辑拍 | 每次造墙/破墙/失守递增 `_gridMutationVersion`，清空缓存后在逻辑拍内**单线程同步阻塞**执行 `BuildFlowFieldCore` Dijkstra / A* | 城墙破损尖峰期直接制造单拍卡顿尖刺 |

### 1.2 实机后期依然容易掉刻的 6 大核心根因汇总

1. **【P0 首要杀手 · 审计新发现】`DeterministicPhysicsEngine` 战斗期 `_dynTopologyDirty` 退化炸弹**：交火期单拍内只要交替出现僵尸死亡（`DisposeBody`）或弹道/单位生成（`CreateBody`）与范围/射线查询（`QueryRadius` / `RayCastBody` / `QueryArea`），当前实现会反复触发 `EnsureDynamicTopologyReady()`（对 30,000 个动态刚体做全表扫描 + `Array.Sort`）并跌入 `O(N)` 全表线性扫描；同时 `_movedOutsideStepSlots` 硬上限仅为 `256`，一旦 M6 停放/唤醒或女妖跳跃超限，整拍永久退化。实测仅 40 死 + 15 生成即可把查询耗时从 **`5.07 ms/t` 炸到 `117.58 ms/t`（23.2×）**！
2. **逻辑层 Phase A 在后期交火期大面积失守**：`TileFlag_InNoiseField`（`LayerActivity > 0` 周围 36 格）在终波防线全面开火时几乎覆盖半张以上地图；加之 `hasFallenBases == true`（任意玩家基地沦陷或流亡）会直接关闭整个 S4 并行分支（`ZombieSimulationLodManager.cs` L2405），以及 100% 人类/防御塔/Boss/特种远程与 Zone 0 僵尸本就走 Phase B，导致重火力交战时 Phase B 吃掉绝大部分 33.3ms 帧预算。
3. **逻辑与物理严格串行 + 过早刷盘**：`DedicatedSimWorker` 上 `Logic` 与 `Physics` 首尾串联；`FinishFrame_FlushAsyncTick` 在帧尾即阻塞等待异步拍完成，随后又在主线程串行排干 `PostMethods` 与 `StateHasher`（15 万实体在 epoch 槽位 0 的分片遍历），当渲染耗时稍长或出现补拍 Tick #2 时，主线程直接同步执行整拍导致帧率雪崩。
4. **4 核硬天花板 + CLR ThreadPool 渲染争抢**：`MaxWorkers = 4` 与 `defaultWorkers = 4` 封死了现代多核 CPU 的物理求解与逻辑并行吞吐；同时 5 个模拟并行阶段共享 CLR 4.6 ThreadPool，被主线程 `DXScene.RenderObject` 的 `Parallel.For` 持续抢占。
5. **联机确定性额外串行开销与木桶背压**：`OnStartUpdate` 对 `Structure + Human` 的重复扫描、多阵营流亡重算、`M4-Precomp`（`OptHumanWatchPrecomp`）因无法处理 `CanAvoidOverkill` 而默认关闭，以及 `CoopSessionManager` 的 Host 背压机制会把整房锁死在最慢客户端/单核尖刺之上。
6. **高密同步寻路尖刺**：城墙被咬破或补墙瞬间清空 `_exactPathCache` / `_flowCache`，同拍同步重建流场叠加物理/逻辑尖峰直接掉刻。

---

## 二、深度代码审计新发现：`DeterministicPhysicsEngine` 战斗期双重缺陷

审计 `src/TABCoopMod/Determinism/DeterministicPhysics/DeterministicPhysicsEngine.cs` 发现了两个紧密耦合、此前被离线静默测试掩盖的严重问题（均已在 Exp 1 中用真实 `DeterministicPhysicsEngine` 实例复现证实）：

### 2.1 缺陷 A：死亡/生成与查询交替触发 `O(K · N log N)` 性能雪崩

观察以下调用链：
- `CreateBody`（L419）与 `DisposeBody`（L443）对任意动态刚体均直接置位 `_dynTopologyDirty = true`；
- `RayCastBody`（L2427）、`QueryRadius`（L2588）、`QueryArea`（L2722）全部使用：
  ```csharp
  bool useGrid = _dynQueryGridValid && !_dynTopologyDirty && ...;
  ```
- 一旦进入 `else` 分支（L2500 / L2678 / L2900），就会立即调用 `EnsureDynamicTopologyReady()`（L825）——扫描全部 `_nextSlot` 槽位并对全部 ~30,000 个 `_dynSlots` 执行 `Array.Sort`，**清掉 `_dynTopologyDirty = false` 后，当前这次查询却仍然继续执行一次 30,000 刚体的 `O(N)` 全表线性扫描！**
- 紧接着 5 个实体后，另一座震荡塔/狙击手/泰坦击杀了一只僵尸 → `DisposeBody` 再次把 `_dynTopologyDirty = true` → 下一次 AoE/射线查询又重排 30,000 个刚体 + 线性扫 30,000 个刚体！
- **单拍内若有 40 次击杀/15 次生成穿插在 150 次 AoE + 300 次射线之间，单拍就要反复执行数十次 30,000 规模 `Array.Sort` 与 `O(N)` 扫描**。
- 此外，`EntityUpdateBehaviourRandomPatch.Postfix`（`LockstepClock.04` L112）在每个 **30Hz** 逻辑拍开头无条件调用 `PrepareForParallelQueries()`（L817），也在本只需 12Hz 重建的步间反复排序；而 `SetPosition`（L473）跨格移动超过 `_movedOutsideStepSlots[256]`（L209, L361）时，会直接把 `_dynQueryGridValid = false`，导致剩余整拍的全部查询永久回退到 `O(N)` 全表扫描。

### 2.2 缺陷 B：新生成刚体在第二次查询时“静默隐身”的潜在正确性漏洞

走查 L419 → L2588 → L825 发现一条隐蔽的状态机裂隙：
1. `Step()` 完成后，`_dynQueryGridValid = true`，空间网格 `_cellCounts/_sortedToSlot` 缓存的是上一次 `Step()` 时的刚体集合；
2. 逻辑拍中调用 `CreateBody(...)` 新增动态刚体 `B_new`（若后续未调用 `SetPosition` 跨格且未变更 `CollisionMask`），它只置位 `_dynTopologyDirty = true`，**并未把 `B_new` 写入 `_movedOutsideStepSlots`**；
3. **第 1 次 `QueryRadius`**：见到 `_dynTopologyDirty == true` → 走 `else` 全表扫描 → 调用 `EnsureDynamicTopologyReady()` 把 `_dynTopologyDirty` 清回 `false`（**但并未更新空间网格！**）→ 扫描 `_dynSlots`，**命中 `B_new`**；
4. **第 2 次 `QueryRadius`（同拍内，下次 `Step()` 前）**：见到 `_dynQueryGridValid == true && !_dynTopologyDirty` → `useGrid` 翻回 `true` → 只查旧空间网格 + `_movedOutsideStepSlots`，而两边都不含 `B_new` → **`B_new` 神秘失踪！**

> 该漏洞已在下方 **Exp 1 `[Bug Probe]`** 中直接复现：`Query#1 found=True, Query#2 found=False`。

### 2.3 根治方案（零风险、O(1) 增量覆盖）

- **解耦 `_dynTopologyDirty` 与查询网格**：`_dynTopologyDirty` 仅服务于 12Hz `Step()` 与 `ComputeExactFixedHash()`，查询路径不再依赖 `!_dynTopologyDirty` 也不再中途调用 `EnsureDynamicTopologyReady()`；
- **`DisposeBody` 零失效**：`useGrid` 循环本就检查 `if (!ds.Alive) continue;`，删除刚体无需使网格失效，也不需要记录覆盖项；
- **带时间戳去重的可扩容 Delta 覆盖表（`Stamped Growable Delta Overlay`）**：
  - 将固定长度 `256` 的 `_movedOutsideStepSlots` 升级为按需扩容数组 `_outsideDeltaSlots` + `int[] _outsideDeltaStamp`（配合 `int _outsideDeltaEpoch`，在每次 `Step()` 结束时 `++_outsideDeltaEpoch` 零清零成本）；
  - `CreateBody`（非静态、非 cosmetic 动态刚体，含动态矩形）、`SetPosition` 跨格、`SetCollisionMask` 变化时，均 `O(1)` 去重追加到 `_outsideDeltaSlots`，**永不溢出、永不置毁 `_dynQueryGridValid`**；
  - 查询时照常查旧网格（跳过 `!Alive`）+ 追加遍历 `_outsideDeltaSlots`（利用已有 `seenStamp` 去重），保证与全表暴力扫描 **100% 集合等价、100% 顺序一致**（Exp 1D 实测：`exactVsBrute=True`，耗时从 `117.58 ms/t` 骤降至 **`4.22 ms/t`**，加速 **`27.9×`**）。

---

## 三、预设创建顺序（`OrderKey`）确定性并行理论边界与 TAB 隐藏陷阱

针对「能否通过预设规则让不同线程的任务在创建时就自带顺序，从而解决确定性同步问题」展开严谨分析，结论是：**可行且极其有效，但必须严格区分“写-写冲突”与“读-写冲突”，并绕开 TAB 引擎的 3 个隐藏全局陷阱。**

### 3.1 `OrderKey` 的结构与能力边界

为每个并行子任务在创建/派发前赋予全局唯一、跨机跨核完全不变的预设全序键：

```text
OrderKey = (SimTick, PhaseId, PartitionOrColorId, SourceEntityId, LocalSeq)
```

| 冲突类型 | 经典场景 | `OrderKey` 能否直接解决 | 工程实现模式 |
| :--- | :--- | :--- | :--- |
| **写-写冲突（Write-Write）** | 多线程写全局实体表、对象池建毁、扣同一城墙血量、阵营金矿/赏金入账、噪音网格累加、日志/音频事件 | **可以直接根治** | **Reorder Buffer（ROB）模式**：并行阶段只往每瓦片/每线程本地缓冲追加带 `OrderKey` 的意图记录；屏障后按 `OrderKey` 严格升序提交到全局状态。 |
| **随机数 / GUID 派生** | 攻击暴击、方向扰动、粒子/弹道分配 ID | **可以直接根治** | 抛弃共享状态 RNG，改为无状态哈希 `Mix(Tick, Phase, SourceEntityId, LocalSeq)` 直接派生，与执行线程和执行先后彻底无关。 |
| **读-写冲突（Read-Write）** | ① 多个狙击手同拍抢打同一残血僵尸（`CanAvoidOverkill` 会实时改写 `IsAboutToDie`）；② 僵尸移动实时改 `DXWorldGrid` 并被其他单位查询；③ 单位 A 击杀单位 B 影响 B 当拍是否还能反击 | **不能单靠 `OrderKey` 解决**，因为线程 A 的读结果取决于线程 B 是否已写完 | 必须组合三种隔离协议之一：<br>1. **BSP 快照隔离**（全员只读上一拍冻结态，输出写入 `OrderKey` 缓冲统一提交）；<br>2. **4 色空间分块（`24×24` Super-Tile）**（同色块间距 `>= 24` 格 `> 2 × MaxInteractionRadius`，物理上不可能发生跨块读-写，同色内并行、色间按 `OrderKey` 提交）；<br>3. **乐观并行 Top-K + `OrderKey` 串行校验**（并行只读预筛 Top-6 候选，串行按 `OrderKey` 消费并极少回退）。 |

### 3.2 关键架构洞察：调度与提交解耦（`LPT` 动态窃取 × `OrderKey` 严格提交）

传统确定性多线程常为了避免不确定性而采用静态均分切片，导致在“3 基地城墙围攻”这类高度倾斜的空间负载下，个别重负载瓦片拖垮整个屏障（Exp 4 初版静态切片 4 核仅 `2.23×`）。

引入 `OrderKey` 后有一个极佳的工程推论：**只要每个瓦片拥有独立的输出缓冲，且提交阶段严格按升序 `TileId`（进而按瓦片内升序 `EntityId` 与 `LocalSeq`）遍历，那么执行阶段完全可以使用“按负载降序（LPT）+ 原子 `Interlocked.Increment` 动态工作窃取”调度！**
- 哪条核抢到了哪个瓦片、谁先算完谁后算完，**对提交结果零影响**；
- 提交阶段甚至**连排序都不需要**，直接按升序 `TileId` 顺序消费各瓦片缓冲即可天然满足 `(Color, TileId, EntityId, LocalSeq)` 全序（Exp 4B 实测：4 核加速比直接从 `2.23×` 飙升至 **`3.88×`（97% 并行效率）**，`commit` 仅占 `0.014 ms/t`，`W=1/2/4` 哈希比特完全一致！）。

### 3.3 TAB 引擎专有的 3 个隐藏全局陷阱（触碰即竞态或 Desync）

在将任何游戏原版方法推入并行工作线程前，必须绕开以下 3 处非线程安全底层状态：

1. **`FactionContextManager` 单例切槽陷阱（`FactionContextManager.cs` L61–65）**：
   多阵营模式通过 `static Stack<byte> _contextStack` 将当前操作玩家的 `FactionLedger` 切入引擎全局单例 `ZXLevelState.Current`。若两个并行线程同时触发经济/科技/赏金/造兵写操作，会直接破坏全局栈与账本映射。**铁律：一切涉及多阵营经济/科技/建筑计数的写操作必须封装为 `OrderKey` 副作用记录，在主模拟线程串行提交阶段统一切栈入账。**
2. **`DXObjectPool` / `DXGame._Entities` / `DXPhysicWorld.Bodies` 共享容器陷阱**：
   实体与弹道的创建/销毁会直接修改引擎无锁 `List`、对象池栈与全局递增 ID。**铁律：并行阶段禁止直接 `Spawn`/`Dispose`，统一写入 `SpawnCmd` / `DisposeCmd`（带 `OrderKey`），屏障后串行建毁并按 `OrderKey` 确定性分配实体 ID。**
3. **自定义常驻线程池的 `[ThreadStatic]` 初始化陷阱**：
   `DXWorldGrid._CurrentEntitiesAtCellList`、`LockstepClock.IsParallelLogicSubWorker`、`ZombieSimulationLodManager._activeSequentialZombie` 与 `DXBehaviour` 的 RNG 作用域均为 `[ThreadStatic]`。引入统一常驻 `SimWorkerPool` 时，每个 Worker 线程启动与进入任务前必须完成线程局部槽位初始化/清理。

---

## 四、分梯队改进方案、风险矩阵与深水路线

### 4.1 第一梯队（Tier 1）：低风险、高确定性收益、可立即推进

| 优先级 | 方案 | 具体改动 | 预期收益 | 风险与规避 |
| :---: | :--- | :--- | :--- | :--- |
| **T1-1** | **根治 `DeterministicPhysicsEngine` 战斗期查询退化 & 隐身漏洞** | 解耦 `_dynTopologyDirty` 与查询网格；`DisposeBody` 零失效；用 `Stamped Growable Delta Overlay` 替代 256 上限的 `_movedOutsideStepSlots`，覆盖 `CreateBody` / `SetPosition` / `SetCollisionMask`；`PrepareForParallelQueries()` 仅在静态网格脏时重建静态 CSR，不再 30Hz 重复排序动态刚体。 | 消除后期战斗最严重的 **`+20 ~ +110 ms/t`** 隐形性能黑洞，同时修复新生成刚体二次查询失踪 Bug。 | 极低风险：Exp 1D 已验证与全表暴力查询 `100%` 集合与排序一致；可补齐 L1 单元测试全覆盖。 |
| **T1-2** | **统一常驻 `SimWorkerPool` + 释放 `MaxWorkers` 核数上限** | 将 `DeterministicPhysicsWorkerPool` 抽象为通用低延迟常驻 `SimWorkerPool`，将 `MaxWorkers` 从硬编码 `4` 提升至 `Math.Min(8, Math.Max(4, ProcessorCount - 2))`（留 2 核给主线程渲染与系统/网络）；感知预计算、LOD Phase A、`physFor1`、`physFor2`、M6 统一改用 `SimWorkerPool`，彻底脱离与 `DXScene.RenderObject` 的 CLR ThreadPool 争抢。 | 物理 `Step()` 求解（占物理 93% 耗时）在 8~16 核 CPU 上再降 **30~45%**；各并行屏障开销降低 **2.8×**，消除渲染尖刺串扰。 | 低风险：需确保 Worker 线程初始化 `[ThreadStatic]` 模拟态标记；动态调参上限保持与物理分桶数组 `ColorWorkerBuckets = 9 * MaxWorkers` 同步扩容。 |
| **T1-3** | **玩家 `CEntityWatcher` 并行 `Top-K (K=6)` 预筛 + `OrderKey` 串行 `CanAvoidOverkill` 提交** | 取代默认关闭的 `M4-Precomp`：Phase A 在 `SimWorkerPool` 上只读扫描每个防御塔/士兵周围格子，维护按 `(Priority, Dist2, EntityId)` 排序的 `Top-6` 候选列表；Phase B 按实体 `OrderKey` 顺序消费首个 `!IsAboutToDie` 候选，仅当 6 个候选同拍全被前面狙击手秒杀时回退一次实时扫描。 | 彻底解锁 `CanAvoidOverkill` 单位（狙击/游侠/士兵）的并行寻敌，实测 **1.99×** 加速（命中率 **96.9%**）且 **100% 与原版比特一致**。 | 低风险：唯一回退路径天然兜底，数学等价于原版单线程扫描。 |
| **T1-4** | **补齐精细分项性能遥测 + 审慎复核 `physFor2` 真实瓶颈** | 在 `PerfOverlayRenderer` / 压测 JSON 中新增 `detQueryMs`、`detTopoRebuildCnt`、`phys2AMs`、`phys2BMs`、`m6AdvMs`、`seqHumanMs`、`seqZone0Ms`；**暂不盲目并行化 `physFor2` Phase 2B 纯网格增删**（详见 Exp 2B 反直觉发现：纯 `List.Remove/Add` 仅 `0.5~1.1 ms`，盲目 2 阶段分桶反受 Workstation GC Card-Table 争抢拖慢），待遥测定位 `phys2B` 真正热点（如 `ent.Position` 虚拟属性/事件或 `AdvanceKinematicCrowdPostPhysicsStep`）后再精准下手。 | 避免负优化返工，为后续每项改动提供毫秒级精准归因。 | 零风险：纯只读诊断计数（采样门控控制零常规开销）。 |

### 4.2 第二梯队（Tier 2）：高天花板深水路线（需先满足前置条件）

| 路线 | 核心思想 | 理论天花板 | 必须先解决的前置问题 | 潜在风险 |
| :---: | :--- | :--- | :--- | :--- |
| **T2-A：4 色 `24×24` 超级瓦片 + `LPT` 窃取 + `OrderKey` 延迟提交** | 将 Zone 0 战斗僵尸（及后续可扩展至纯近战/标准炮塔）按 `24×24` 格子做 2×2 四色棋盘划分；同色块间距 `>=24` 格无空间交叠，用 `LPT` 动态窃取满核跑完后，按升序 `TileId`（即 `OrderKey`）串行提交扣血/击杀/赏金/弹道生成。 | 攻克后期最顽固的单线程 **Zone 0 交火群**（Exp 4B 实测 4 核 **3.88×**，提交开销仅 **0.4%**）。 | ① 梳理 `BHZombie` / `ZXEntity` 在 Zone 0 攻击/受击路径上所有写全局点，通过 Harmony 拦截转写至当前瓦片 `OrderKey` 缓冲；② 排除射程 `>11` 格的超远程单位（如泰坦/狙击/巨魔）留待 Phase B 或单独处理；③ 严守 `FactionContextManager` 与 `DXObjectPool` 仅在提交阶段触发。 | 中高：需对行为树与攻击回调做完整副作用审计，否则易遗漏隐蔽写共享状态导致 Desync。 |
| **T2-B：逻辑 / 物理 1 拍错位流水线并行** | 将 `Logic(T)` 与 `Physics(T-1)` 放入双缓冲快照同时在两组核心上并行运行，帧尾交换位置缓冲，把关键路径从 `Logic + Physics` 压缩到 `max(Logic, Physics)`。 | 物理与逻辑重叠隐藏，单拍有效预算再涨 **25~40%**。 | ① `DXEntity.Position` / `DXWorldGrid` 必须读双缓冲冻结态而非实时写穿；② 彻底隔离 `Physics(T-1)` 写回与 `Logic(T)` 空间查询；③ 与确定性物理引擎的查询网格严格绑定版本，且全员必须同时启用（改变 1 物理拍语义需纳入握手签名）。 | 高：改变物理与逻辑耦合时序，可能影响贴墙碰撞手感与既有回放校验，需大范围实机回归。 |
| **T2-C：确定性后台寻路线程** | 当 `_gridMutationVersion` 变化时，只读拷贝当前通行网格快照丢给后台线程算流场/A*，规定在固定 `T + K` 拍（如 `K=2`）才将结果原子切入模拟态（超时则该拍阻塞等待完成以保绝对同步）。 | 彻底抹平城墙被毁/补墙瞬间的流场重建卡顿尖刺，贴近原版后台 `PathFinding Thread` 体验。 | 流场对象（`FlowField`）不可变双缓冲 + 版本号确定性生效点协议（防止快机第 1 拍用上新流场、慢机第 2 拍才用上导致 Desync）。 | 中：设计清晰，需严格控制“超前完成也要等到 `T+K` 拍才生效”的确定性纪律。 |
| **T2-D：Zone 0 行为树编译态扁平化** | 类似 M3 `FlatMarch` 但扩展到 Zone 0 追击/近战攻击状态，绕开 `DXNode` 树解释器与 `HashSet` 维护。 | 单核逻辑再降 **30~45%**，且可与 T2-A 叠加。 | 完整复刻 `BHZombie` 攻击冷却、目标切换、噪音响应与击退状态机，防止与原版及第三方 Mod 子类行为分叉。 | 中高：需按实体子类白名单严格隔离，兼容 ModLoader 子模组。 |

---

## 五、纯 CPU 零 GPU 初期实验设计与实测报告

### 5.1 测试隔离与硬件环境说明

为避免干扰宿主机 RTX 4070 SUPER 上正在运行的另一对话 GPU 训练任务，本轮初期验证严格遵循以下隔离纪律：
- **100% 纯 CPU / 零 GPU**：全程**不启动 `TheyAreBillions.exe`**，不创建 D3D9/SlimDX 设备，零显存与 GPU 算力占用；
- **温和并发上限**：构建与 L1 单测限制 `-m:2`，微基准工作线程封顶 **`W <= 4`**（宿主机 12 逻辑核），为 Python 训练数据加载器保留充足 CPU 余量；
- **运行环境**：Windows x64，12 逻辑核，`.NET Framework 4.7.2`（`CLR 4.0.30319.42000 x64`），直接引用编译产物 `TABCoopMod.dll`（Release）与 `lib/DXVision.dll`。

### 5.2 L1 离线单测基线

```powershell
dotnet test tests/TABCoopMod.Tests/TABCoopMod.Tests.csproj -c Release -m:2 --nologo
```

- 结果：**`207 / 207` 全部通过（0 失败，0 跳过，耗时 `4 s`）**。

### 5.3 Exp 1：真实 `DeterministicPhysicsEngine` 步进扩展性与战斗查询雪崩实测

直接实例化生产类 `TABCoopMod.Determinism.DeterministicPhysics.DeterministicPhysicsEngine`，构造后期尸潮场景（**30,000 动态圆形僵尸**，其中 20,000 聚集于 3 座基地防线 + 10,000 行军；**1,500 静态城墙/建筑矩形**）。

#### (1) `Step()` 核数扩展性与跨核比特一致性

| 线程数 `W` | `Step()` 总耗时 | 建网格 (`LastGridMs`) | 9 色求解 (`LastSolveMs`) | 相对 `W=1` 加速比 | 定点状态哈希 (`ComputeExactFixedHash`) |
| :---: | ---: | ---: | ---: | :---: | :---: |
| `W=1` | `21.66 ms` | `0.58 ms` (2.7%) | `21.01 ms` (97.0%) | `1.00×` | `0x8A4FBD9D965AFDEA`（基线） |
| `W=2` | `13.71 ms` | `0.57 ms` (4.2%) | `13.10 ms` (95.6%) | `1.58×` | `0x8A4FBD9D965AFDEA`（**100% 一致**） |
| `W=4` | **`9.36 ms`** | `0.65 ms` (6.9%) | **`8.69 ms` (92.8%)** | **`2.31×`** | `0x8A4FBD9D965AFDEA`（**100% 一致**） |

> 关键发现：`Step()` 阶段 2 单线程建网格仅耗时 **`0.65 ms`**（不到 7%），绝非瓶颈；真正耗时大头是 9 色 LCP 求解（`8.69 ms`，占 93%），因此**放开 `MaxWorkers = 4` 上限至 `6~8`** 远比并行化 Phase 2 建网格收益大得多。

#### (2) 战斗期空间查询雪崩与可见性漏洞复现（每拍 `150 QueryRadius + 300 RayCastBody`）

- **可见性漏洞实锤（`[Bug Probe]`）**：`Step()` 后调用 `CreateBody`（未调 `SetCollisionMask`/`SetPosition`），连续执行两次同位置 `QueryRadius`：
  - `Query#1 found = True`
  - `Query#2 found = False` —— **证实旧网格静默丢刚体 Bug 真实存在！**

| 测试工况（30k 动态 + 1.5k 静态） | 每拍查询总耗时 | 相对干净网格倍率 | 正确性验证 |
| :--- | ---: | :---: | :--- |
| **Case 1A：干净网格**（0 死亡 / 0 生成 / 0 越界移动） | `5.07 ms/t` | `1.00×` | 正常 |
| **Case 1B-Light：轻度交火**（5 死亡 + 2 生成穿插，现行代码） | **`19.18 ms/t`** | **`3.78× 变慢`** | 触发多次 30k 重排 + 线性扫 |
| **Case 1B-Heavy：终波交火**（40 死亡 + 15 生成穿插，现行代码） | **`117.58 ms/t`** | **`23.19× 变慢！`** | 单拍超额烧掉 **3.5 个逻辑拍预算** |
| **Case 1C：300 次跨格 `SetPosition`**（触发 `256` 上限溢出，现行代码） | **`49.32 ms/t`** | **`9.73× 变慢！`** | `_dynQueryGridValid` 翻为 `false`，450 次查询全表线性扫 |
| **Case 1D：拟议 Stamped Delta-Overlay 修复原型**（同时叠加 300 跨格移动 + 40 死亡 + 15 生成） | **`4.22 ms/t`** | **`0.83×`（较 1B-Heavy 快 `27.9×`！）** | **`exactVsBrute = True`（100% 比特与顺序一致）** |

> **核心结论**：`T1-1` 是性价比最高、最紧迫的 P0 修复——单这一项就可能直接挽救后期终波战斗下每拍数十毫秒的严重掉刻。

---

### 5.4 Exp 2（含 2B 稳态复测）：`physFor2` 两阶段并行写回与 Workstation GC 反直觉发现

构造 `512×512` `List<DXEntity>[,]` 网格，35,000 个 1×1 实体中每物理拍有 28,000 个跨格移动，验证两阶段不交分区并行写回（Phase 1 按不交 `OldX` 并行 `Remove` → Barrier → Phase 2 按不交 `NewX` 保持升序 `BodyIndex` 并行 `Add`）的正确性与耗时。

#### (1) 冷态网格（含动态扩容/新槽位分配）vs 稳态零分配网格实测对比

| 测试形态与场景 | 串行基线 | 2 阶段并行 `W=1` | 2 阶段并行 `W=2` | 2 阶段并行 `W=4` | 全格顺序 `100%` 一致 |
| :--- | ---: | ---: | ---: | ---: | :---: |
| **稳态零分配 · 均匀行军（28k 跨格，Gen0=0）** | **`0.513 ms`** | `1.913 ms` (0.27×) | `2.860 ms` (0.18×) | `0.597 ms` (0.86×) | **`True`** |
| **稳态零分配 · 3 基地倾斜城墙（65% 挤在 6 列，Gen0=0）** | `1.163 ms` | `2.992 ms` (0.39×) | **`0.822 ms` (1.41×)** | `1.064 ms` (1.09×) | **`True`** |
| **冷态新建网格 · 均匀行军（含 `List` 分配/扩容）** | `4.577 ms` | `6.402 ms` (0.71×) | `9.047 ms` (0.51×) | `9.502 ms` (0.48×) | **`True`** |

> **极具价值的反直觉工程预警（实测避坑）**：
> 1. 两阶段不交分列写回在数学上确实与原版串行保持 **262,144 格逐元素顺序 100% 一致**；
> 2. **但纯 `DXWorldGrid` 稳态 `List.Remove + Add` 在 28,000 个移动实体上串行本就只需 `0.51 ~ 1.16 ms`！** 此时额外做两次 28,000 元素的计数分桶重排（`~1.4 ms` 间接寻址开销），叠加 `.NET` **Workstation GC 写屏障（Card Table）在多线程写 Gen2 `DXEntity[]` 引用数组时的伪共享争抢**，反而比直接线性串行更慢！
> 3. **工程决策**：切勿盲目并行化 `physFor2` 的纯 `List.Remove/Add`；应先通过 `T1-4` 遥测拆分实机 `physFor2` 内部究竟是 `ent.Position` 虚拟调用/事件回调、长列表线性 `Remove`，还是 `AdvanceKinematicCrowdPostPhysicsStep` 在吃时间，再对症优化。

---

### 5.5 Exp 3：玩家 `CEntityWatcher` 并行 `Top-K` 预筛 + `OrderKey` 串行防溢出提交

模拟 **800 名防线人类/防御塔**（其中 550 名带 `CanAvoidOverkill = true`，混合 `Nearest` 与 `Strongest` 优先级）扫描 **12,000 只前线僵尸**（`25×25` 邻域网格），在常驻 `PersistentPool` 上对比原版串行扫描与两阶段 `Top-K + OrderKey` 提交：

| 场景与参数 | 原版串行 | `W=1` (A / B) | `W=2` (A / B) | `W=4` (A / B) | `W=4` 加速比 | `Top-K` 命中率 (回退/拍) | 800 单位目标 `100%` 一致 |
| :--- | ---: | ---: | ---: | ---: | :---: | :---: | :---: |
| **常规终波混编（30% 一枪死，`K=6`）** | `7.081 ms` | `7.679 ms` (`7.49/0.19`) | `4.803 ms` (`4.62/0.19`) | **`3.550 ms`** (`3.35/0.21`) | **`1.99×`** | **`96.88%`** (25/t) | **`True`** |
| **极端残血齐射（90% 一枪死，`K=6`）** | `8.564 ms` | `8.574 ms` (`7.60/0.98`) | `7.399 ms` (`6.32/1.08`) | **`5.890 ms`** (`4.62/1.27`) | **`1.45×`** | `82.50%` (140/t) | **`True`** |
| **极端残血齐射（90% 一枪死，`K=12`）** | `6.759 ms` | `11.087 ms` (`10.31/0.78`) | `8.161 ms` (`6.80/1.37`) | `5.398 ms` (`4.48/0.92`) | `1.25×` | `87.13%` (103/t) | **`True`** |

> **核心结论**：`K=6` 是最优甜点（`K=12` 导致内层插入维护变重）。在常规终波战斗下 `Top-6` 命中率高达 **`96.88%`**，`W=4` 稳定达到 **`~2×` 加速**且与原版 `CanAvoidOverkill` **100% 逐单位比特一致**，可作为 `T1-3` 直接替换目前默认关闭的 `M4-Precomp`。

---

### 5.6 Exp 4（含 4B `LPT` 窃取对照）：4 色 `24×24` 超级瓦片 + `OrderKey` 延迟全局提交

模拟 **10,000 只 Zone 0 前线战斗单位** 分布在 3 座基地城墙周围（每拍产生 ~2,862 条全局副作用：扣墙血、阵营赏金入账、顺序敏感的弹道/实体生成流，并结合 `OrderKey` 无状态派生 RNG），对比静态前缀切片与 **LPT 动态工作窃取 + 升序 `TileId` `OrderKey` 提交**：

| 调度策略 | `W=1` 总耗时 (并行 / 提交) | `W=2` 总耗时 | `W=4` 总耗时 (并行 / 提交) | `W=4` 加速比 | 跨核最终状态哈希 (`W=1/2/4`) |
| :--- | ---: | ---: | ---: | :---: | :---: |
| **Exp 4A：静态前缀切片 + `OrderKey` 提交** | `10.209 ms` (`10.20 / 0.013`) | `6.001 ms` (`1.70×`) | `4.572 ms` (`4.55 / 0.024`) | `2.23×` | `0x71923280BB9514A7`（**100% 一致**） |
| **Exp 4B：`LPT` 动态窃取 + `OrderKey` 提交** | `12.517 ms` (`12.48 / 0.037`) | `5.993 ms` (`2.09×`) | **`3.222 ms`** (`3.21 / 0.014`) | **`3.88×`（97% 效率！）** | `0xC5F49E0055233D67`（**100% 一致**） |

> **核心结论**：
> 1. **`OrderKey` 延迟提交本身几乎零开销**（每拍 2,862 条全局副作用仅耗时 **`0.014 ~ 0.037 ms`**，占总耗时不足 `0.5%`）；
> 2. 借助 `OrderKey` 将执行顺序与提交顺序解耦后，引入 `LPT` 原子动态窃取彻底消除了 3 基地倾斜负载的长尾效应，4 核实测跑出 **`3.88×` 近似线性加速**，同时保证跨核状态 100% 比特一致——为后续攻克 Zone 0 战斗群（`T2-A`）提供了极其扎实的实验背书。

---

### 5.7 Exp 5：模拟渲染线程争抢下的屏障派发对比（CLR `Parallel.For` vs `PersistentPool`）

在后台开启 2 个轻负载 CLR ThreadPool 任务模拟主线程 `DXScene.RenderObject` 的突发渲染任务，连续执行 40 次短并行派发（`W=4`）：

| 派发器 | 40 次派发总耗时 | 单次派发平均耗时 | 相对加速比 |
| :--- | ---: | ---: | :---: |
| **现行 CLR `Parallel.For`**（与渲染共用线程池） | `10.41 ms` | `0.260 ms` | `1.00×` |
| **独立常驻 `PersistentPool`**（模拟专池隔离） | **`3.70 ms`** | **`0.093 ms`** | **`2.81×`** |

> **核心结论**：单是把逻辑/感知/物理短并行屏障从 CLR `Parallel.For` 迁入独立常驻 `SimWorkerPool`（`T1-2`），即可把单次屏障派发耗时压缩 **`2.81×`**，每拍跨 5~8 个并行阶段直接省出约 **`1~1.5 ms`** 并消除渲染帧突发导致的抖动。

---

## 六、下一阶段落地顺序与验收门禁

### 6.1 推荐实施节奏（先纯 CPU 交付 Tier 1，GPU 空闲后再跑实机回归）

1. **第一批（纯 CPU 可完整编码 + L1 严密单测，零 GPU 依赖）**：
   - **落地 `T1-1`**：修复 `DeterministicPhysicsEngine` 的 `_dynTopologyDirty` 查询退化与新生成刚体二次查询失踪 Bug（引入 `Stamped Growable Delta Overlay` + 解除 `PrepareForParallelQueries` 30Hz 冗余重排），在 `tests/TABCoopMod.Tests/DeterministicPhysicsTests.cs` 新增回归测试（覆盖 `CreateBody -> Query#1/#2`、`DisposeBody` 穿插、`>256` 外部移动、`QueryRadius/RayCastBody/QueryArea` 对比暴力真值 `100%` 一致）。
   - **落地 `T1-2`**：抽出共享常驻 `SimWorkerPool`，将 `MaxWorkers` 上限扩展到 `8`（默认 `Math.Min(8, Math.Max(4, ProcessorCount - 2))`），迁移 `PrecomputedPerceptionManager`、`ZombieSimulationLodManager`、`physFor1`、`physFor2`、M6 脱离 CLR ThreadPool，并补齐 `[ThreadStatic]` 初始化与 L1 跨核（`W=1/2/4/6`）比特一致性单测。
   - **落地 `T1-4`**：补齐细分耗时遥测（`detQueryMs`、`detTopoRebuildCnt`、`phys2AMs`、`phys2BMs`、`m6AdvMs`、`seqHumanMs`、`seqZone0Ms`）。
2. **第二批（纯 CPU 编码 + 待 GPU 训练空闲后实机基准回归）**：
   - 在 `bench_900_mf3p_sep.zxsav`（3P 900% 终波大档，SilentBackground 模式）上先跑一轮基线 vs `T1-1 + T1-2 + T1-4` 的实机前后对比，记录真实 `logicMs` / `physMs` / `detQueryMs` / `phys2BMs` 与零 desync 哈希；
   - 依据新遥测数据落地 **`T1-3`（玩家 `CEntityWatcher` `Top-6` + `OrderKey` 提交）**；
   - 若遥测显示 Zone 0 单线程仍是主要剩余瓶颈，正式立项 **`T2-A`（4 色 `24×24` 超级瓦片 + `LPT` 窃取 + `OrderKey` 延迟全局提交）**。

### 6.2 验收门禁

- **L1（纯 CPU，随时可跑）**：`dotnet build -c Release` 0 错误、`dotnet test -c Release -m:2` 全绿（新增 `T1-1` / `T1-2` / `T1-3` 确定性与边界单测全覆盖）。
- **L2/L3（待 GPU 空闲后执行）**：实机 `GameBridge 0 missing`，`bench_900_mf3p_sep.zxsav` 单机双跑 `identical` + 双开/三开长局零 desync，确认终波期 `logicMs` 与 `physMs` 显著下降且无掉刻。

---

## 七、Tier-1 落地实施记录与纯 CPU 生产前后对比验收（2026-12-29）

第一梯队全部 4 项（`T1-1 ~ T1-4`）均已在纯 CPU 环境下完成编码与 L1 回归验证（严格避开同仓库另一对话 `95f71c6e-df01-44e9-ac61-6acdd8be2bab` 当前修改中的 `LockstepClock.02`、`ControlServer.cs`、`SilentBackgroundPatches.cs` 及 `ai_trainer/`）。

### 7.1 改动清单

| 编号 | 落地文件 | 核心实现 |
| :---: | :--- | :--- |
| **`T1-1`** | `src/TABCoopMod/Determinism/DeterministicPhysics/DeterministicPhysicsEngine.cs`<br>`tests/TABCoopMod.Tests/DeterministicPhysicsTests.cs` | 用带世代时间戳去重的可扩容 `_outsideDeltaSlots` 取代 256 上限的 `_movedOutsideStepSlots`，覆盖 `CreateBody` / `SetPosition` 跨格 / `SetSize` / `SetCollisionMask` / `SetBodyType` / `RefreshEntityMetadata`（含动态矩形）；`DisposeBody` 零失效；`RayCastBody` 改读实时 `ds.CategoryMask` 并统一跳过槽位复用为静态/装饰体/动态矩形的边界；`PrepareForParallelQueries()` 仅在 `_dynQueryGridValid == false` 时才重建动态拓扑。 |
| **`T1-2`** | `src/TABCoopMod/Determinism/SimWorkerPool.cs`（新增）<br>`src/TABCoopMod/Determinism/DeterministicPhysics/DeterministicPhysicsWorkerPool.cs`<br>`src/TABCoopMod/Testing/TestHarnessConfig.cs`<br>`LockstepClock.01 / 03 / 06`、`ZombieSimulationLodManager.cs`、`SwarmAlgorithmicOptManager.cs` | 新增基于无锁 Dekker 唤醒协议的常驻 `SimWorkerPool`（热唤醒 ~1 µs、闲时 0% CPU 休眠、防重入死锁回退、支持 `RunChunks` 原子窃取）；将物理 `MaxWorkers` 从 `4` 提升至 `8`，`ParallelWorkers` 默认值升级为 `Math.Min(8, Math.Max(4, ProcessorCount - 2))`；将全仓库 9 处热循环 `Parallel.For` 全部迁移至 `SimWorkerPool.Shared`，彻底隔离 `DXScene.RenderObject` 的 CLR ThreadPool 争抢。 |
| **`T1-3`** | `src/TABCoopMod/Determinism/PlayerWatcherTopKCore.cs`（新增）<br>`src/TABCoopMod/Determinism/SwarmAlgorithmicOptManager.cs`<br>`src/TABCoopMod/Testing/TestHarnessConfig.cs`<br>`tests/TABCoopMod.Tests/PlayerWatcherTopKTests.cs`（新增） | 实现零分配 `Top-K (K=6)` 候选预筛 + `OrderKey` 串行校验内核，同时覆盖 `Nearest (prio==0)` 与 `Strongest (prio==1)` 及其完整 `CanAvoidOverkill` 防溢出逻辑（`Strongest` 单次圈扫同时产出 `onlyActionRange = false/true` 两份候选，小圆圈多杀回退兜底）；在 `default`/`lossless`/`all` 等预设中默认启用 `OptHumanWatchPrecomp`（仍保留 `TABCOOP_OPT_HUMAN_WATCH_PRECOMP=0` 开关）。 |
| **`T1-4`** | `DeterministicPhysicsEngine.cs`、`LockstepClock.01_CoreAndWorker.cs`、`ZombieSimulationLodManager.cs`、`SwarmAlgorithmicOptManager.cs` | 新增采样门控的细分耗时遥测，经由既有 `SwarmAlgorithmicOptManager.BuildStatusSnapshot()` 自动暴露：`detPhysWorkers/LastStepMs/LastGridMs/LastSolveMs/QueryMs/QueryCount/TopoRebuilds/FullScanFallbacks/OutsideDelta`、`phys2Phase1Ms/Phase2AMs/Phase2BMs/M6AdvMs/CrossedAvg`、`logicPhaseAMs/PhaseBHumanMs/PhaseBZone0Ms/HumanCnt/Zone0Cnt/ADoneCnt` 与 `simPoolAllocatedWorkers`。 |

### 7.2 生产代码实测前后对比（纯 CPU 零 GPU）

- **编译与 L1 离线单测**：`dotnet test tests/TABCoopMod.Tests/TABCoopMod.Tests.csproj -c Release -m:2 --nologo` → **0 错误，0 警告，`212 / 212` 全部通过（4 s）**，新增覆盖：
  - `DeltaOverlay_InterleavedCombatMutations_ZeroTopologyRebuilds_And_ExactMatches`（验证 `CreateBody -> Query#1/#2`、`>256` 跨格移动、60 次释放与跨类型槽位复用、`DiagTopoRebuildCount == 0`、`DiagFallbackFullScanCount == 0`）；
  - `DeterministicPhysics_IsBitExactAcrossWorkers_1_2_4_6_8`（验证 `W=1/2/4/6/8` 比特一致）；
  - `SimWorkerPool_VaryingWorkerCounts_SleepWake_Reentrancy_And_WorkStealing`（验证变核数、Dekker 休眠唤醒、嵌套防死锁、动态窃取与异常恢复）；
  - `PlayerWatcherTopKTests`（`Nearest` 2,000 次 + `Strongest` 2,500 次随机战斗模糊测试，含同拍 `IsAboutToDie` 翻转与击杀，命中结果与原版 `100%` 一致）。

- **真实生产 `DeterministicPhysicsEngine` 前后实测（30,000 动态 + 1,500 静态）**：

| 指标 | Tier-1 改动前 | Tier-1 改动后（真实生产类） | 改进幅度 |
| :--- | ---: | ---: | :---: |
| **`[Bug Probe]` `CreateBody` 后连续两次 `QueryRadius`** | `True / False`（丢失！） | **`True / True`** | 漏洞根治 |
| **`Case 1B-Light`（5 死亡 + 2 生成穿插查询）** | `19.18 ms/t` | **`6.21 ms/t`** | **`3.09×`** |
| **`Case 1B-Heavy`（40 死亡 + 15 生成穿插查询）** | `117.58 ms/t` | **`5.37 ms/t`** | **`21.90×`** |
| **`Case 1C`（300 次跨格移动 >256 上限）** | `49.32 ms/t` | **`6.40 ms/t`** | **`7.71×`** |
| **`Step(30k dyn)` 上限核数耗时（W=4 → W=6 / W=8）** | `9.18 ms`（封顶 `W=4`） | **`6.84 ms` (`W=6`) / `6.56 ms` (`W=8`)** | 再降 **`25.5% ~ 28.5%`**（`W=1..8` 哈希 `0x8A4FBD9D965AFDEA` 全一致） |
| **40 次短屏障派发（模拟渲染负载，`W=4`）** | `6.42 ms` (`CLR Parallel.For`) | **`3.95 ms`** (`SimWorkerPool`) | **`1.63×`** |

### 7.3 实机部署与 `bench_900_mf3p_sep.zxsav`（900% 3P 终极尸潮）A/B 与确定性验收

经向同仓库训练对话（`95f71c6e-df01-44e9-ac61-6acdd8be2bab`）协调确认 35 分钟空闲窗口后，在 `SilentBackground` 模式下完成真实游戏部署与多维度验收（全程零触碰训练方文件与 `live_ai_match_20261216` 备份，结束后已恢复测试存档并清理全部游戏进程、归还窗口）：

#### (1) 注入健康度与异构确定性回放（`TABCOOP_DET_PHYSICS=1` + `TABCOOP_EXP_PAR_LOGIC=1` + `W=8`）

- **注入日志验证**：`[GameBridge] ALL BINDINGS VERIFIED SUCCESSFULLY (0 missing, verified=561)`，`All Harmony patches applied. Classes OK=363, failed-tolerant=0`，`[DetPhysics] Initialized deterministic fixed-point physics world (iters=8, workers=8)`。
- **`1_Backup.zxsav`（120t，异构 1600×900@120fps vs 1280×800@30fps）**：**`PASS: 120 ticks identical`**，`common=2053, moved(>0.01)=0, maxDx=0, maxDy=0`。
- **`6666_Backup.zxsav`（120t，8,775 实体，异构 120fps vs 30fps）**：**`PASS: 120 ticks identical`**，`common=8775, moved(>0.01)=0, maxDx=0, maxDy=0`。

#### (2) `bench_900_mf3p_sep.zxsav`（3P 900% 终极尸潮 `-TriggerFinalSwarm`，240t，32,684+ 活跃/待出怪 49,779）实机 A/B 对比

| 配置档（均 `1280×720` SilentBackground，`default` 预设，`errs=0`） | 实测 TPS | CPU MSPT 估算 | Logic (ms/t) | Phys 总计 (ms/p) | Step 求解 (ms) | `physFor1` (ms) | `physFor2` (ms) | 报告文件 |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | :--- |
| **`v0.3.1` 历史基线**（Native Chipmunk + `W=4`） | `11.57` | `73.52 ms` | `57.05 ms` | `41.15 ms` | `24.01 ms` | `4.50 ms` | `11.92 ms` | `reports/swarm_opt_default_mf3p_v031_stagec.json` |
| **Tier-1 + `W=8` + Native Chipmunk**（`DetPhys=0, ParLogic=1`） | `23.2` | `29.47 ms` | `20.53 ms` | `22.33 ms` | `10.62 ms` | `3.90 ms` | `7.54 ms` | `reports/tier1_mf3p_900_finalswarm_native_w8.json` |
| **Tier-1 + `W=4` + 双实验开关**（`DetPhys=1, ParLogic=1, Precomp=0`） | `22.9` | `29.71 ms` | `22.13 ms` | `18.97 ms` | `4.72 ms` | `5.32 ms` | `8.75 ms` | `reports/tier1_mf3p_900_finalswarm_w4_pre0.json` |
| **Tier-1 全默认（`W=8` + 双实验开关）**（`DetPhys=1, ParLogic=1, Precomp=1`） | **`23.0`** | **`26.28 ms`** | **`20.47 ms`** | **`14.53 ms`** | **`5.17 ms`** | **`3.34 ms`** | **`5.84 ms`** | `reports/tier1_mf3p_900_finalswarm_w8_pre1.json` |

> **关键实机突破**：
> 1. 相对 `v0.3.1` 基线，900% 3P 终极尸潮下的估算 CPU MSPT 从 **`73.52 ms` 骤降至 `26.28 ms`（提速 `2.80×`，已低于 `33.3 ms` 30-TPS 单拍 CPU 预算！）**，实测 TPS 翻倍（`11.57 → 23.0`）；
> 2. 开启 `T1-1` + `T1-2 (W=8)` 后，**定点确定性物理引擎（`phys=14.53 ms`, `step=5.17 ms`）已全面反超原版 C++ Chipmunk（`phys=22.33 ms`, `step=10.62 ms`，求解快 `2.05×`、总物理快 `35%`）**；
> 3. `W=8` 相对 `W=4` 直接将 `physFor1` 从 `5.32 ms → 3.34 ms`（`-37%`）、`physFor2` 从 `8.75 ms → 5.84 ms`（`-33%`）、总物理从 `18.97 ms → 14.53 ms`（`-23%`）。

#### (3) `T1-4` 细粒度 X 光遥测拆解（锁定下一阶段 `T2-A` 精准靶点）

从 `reports/tier1_mf3p_900_finalswarm_w8_pre1.json` 采集到的 `tier1Telemetry` 直接揭示了剩余每一毫秒的去向：

```text
[物理层] detPhysQueryCount = 311,942 (≈1,238 次/拍), detPhysFullScanFallbacks = 0, detPhysTopoRebuilds = 29, detPhysQueryMs = 581.78ms (≈2.31ms/t)
[physFor2 5.84ms] phys2Phase1Ms = 2.34ms (W=4: 5.70ms) | phys2Phase2AMs = 0.00ms | phys2Phase2BMs = 0.26ms (仅 280 跨格体!) | phys2M6AdvMs = 2.84ms (W=4: 4.81ms)
[逻辑层 20.47ms]  logicPhaseAMs = 4.32ms (8核并行 14,975 只僵尸) | logicPhaseBHumanMs = 1.00ms (2,621 人类/建筑) | logicPhaseBZone0Ms = 11.60ms (单核 5,639 只 Zone0/回退僵尸!)
```

- **验证了 `T1-1` 与 `Exp 2B` 全部预判**：31 万次实时物理查询 **0 次全表退化**；`physFor2` Phase 2B 仅占 **`0.26 ms`**（完全证实暂不并行化纯网格增删的正确性）；
- **补充按需迟滞门控（`T1-3` 实机调优）**：在 `6666_Backup` 中观察到低火力期 `hPre=4/69/t`（空扫 `0.22 ms`），随即为 `PrecomputePlayerWatchersForTick` 补上了 `>= 40` 玩家索敌调用/拍的 30 拍迟滞按需门控，确保低交火期 `0.00 ms` 零浪费、高密狙击齐射期自动满核介入；
- **精准锁定下一阶段唯一大头（`T2-A`）**：当前 900% 终波下 **`logicPhaseBZone0Ms = 11.60 ms`**（5,639 只 Zone 0 僵尸单核串行）叠加物理拍（`20.47 + 14.53 = 35.0 ms > 33.3 ms`）是造成 `frameMs = 39~41 ms`（`23 TPS` 而非满速 `30 TPS`）的最后一道关口。下一阶段推进 **`T2-A`（4 色 `24×24` 超级瓦片 + `LPT` 动态窃取 + `OrderKey` 延迟全局提交）** 将这 5,639 只僵尸从单核 `11.60 ms` 压到 ~`3 ms` 后，即使串联物理拍总耗时也将压入 `~26 ms < 33.3 ms`，有望在 900% 3P 终极尸潮下逼近满速 **30 TPS**。

---

## 8. Tier-2A（`T2-A`）实现与实机验收记录（2026-12-29）

### 8.1 实现内容（Phase A2：4 色 `24×24` 超级瓦片 + `LPT` + `OrderKey` 延迟提交）

1. **`Zone0FourColorParallelExecutor`**（`src/TABCoopMod/Determinism/Zone0FourColorParallelExecutor.cs`）：
   - 将地图划分为 `24×24` 格超级瓦片（`22×22 = 484` 瓦片），按奇偶坐标分 4 色（同色任意两瓦片最小间距 `>= 24` 格，远大于僵尸视野/近战/毒液攻击距离 `2×6 = 12 < 24` 与同格唤群半径 `0 < 24`）。
   - 每色波内按瓦片僵尸数降序（`LPT`）经 `SimWorkerPool.Shared` 动态工作窃取执行；全局副作用通过 `[ThreadStatic] IsInZone0Worker` 截留至当前瓦片局部队列：
     - `Zone0DeferredCommandExecutePatch`（截留 `ZXCommand.Execute`）与 `Zone0DeferredCommandPerformEffectPatch`（截留 `ZXCommand.PerformEffect`，值类型 `ZXCommandTarget` 按值快照无别名）；
     - `DeterministicPathfindingPatch`（截留 `DXWorldGrid.FindPathConcurrent*` 并推迟到色屏障提交）；
     - `AudioRngIsolationPatch`（`LockstepClock.04_LifecycleAndRngPatches.cs`）在 `IsInZone0Worker` 下增加轻量级 `_zone0AudioLock` 互斥，防止并发 `CActivitySound` 写 `ZXSystemAudio` 内部字典产生数据竞争（且音频已完全隔离于模拟 PRNG）。
   - 每色波结束后严格按规范升序 **`(Color, TileId, SlotIdx, LocalSeq)`** 在主模拟线程串行提交全部延迟指令、寻路结果与 `SwarmPresence` 瓦片印记；`W=1..8` 走完全同一 `Phase A -> Phase A2 -> Phase B` 序列，天然跨核 bit-exact。
   - 新增开关 `TestHarnessConfig.ExpZone0FourColor`（环境变量 `TABCOOP_EXP_ZONE0_4COLOR`，默认 `true`），依赖 `ExperimentalParallelLogic` 开启且 `!hasFallenBases`。

2. **T1-4 遥测首战立功：定位并根治 `CMovable` 延迟寻路死循环 Bug（`LockstepClock.03_Pathfinding.cs`）**：
   - 首版 T2-A 实测中，T1-4 细粒度遥测立即报警：`pathMs` 由 `0.06ms` 飙升至 `4.13ms`（`69×`），`detPhysQueryCount` 由 `313k` 暴涨至 `1.08M`（`+1.47s / 249t ≈ +6ms/t`）。
   - 反编译 `CMovable.#=zUPt0E_k=` 定位根因：初版 `ConsumePendingPathForDeferred` 构造了 `new PointF(p2.X + 0.5f, p2.Y + 0.5f)`，覆写了 `LastDestinyProcessed`（`#=z9JIKTWpp7Yq$MVAAK977uS0=`），导致与真实 `TargetPosition` 永不相等，每拍触发 `flag = true` 反复发起 `IsFreePhysicPath` 与新寻路。
   - 根治方案：通过 `DynamicMethod` 直接读取 `CMovable` 的 `Field_CMovable_TargetPosition` 与 `Field_CMovable_PendingPathRequest`；提交前先验证 `IsPendingRequestStillActive(movable, req)` 跳过已取消/过期请求，再原样传入 `targetOpt.Value` 消费路径，零 `.5f` 污染，`detPhysQueryCount` 立降回 `305k`（低于基线）。

3. **覆盖率拉满至 `99.76%`（`ZombieSimulationLodManager.cs`）**：
   - 反编译验证 `ZombieHarpy` 与 `ZombieVenom`（`ZombieKind_SpecialRanged`）均未覆写 `OnUpdate`（仅覆写 `FactorDelayPathFindingPerformace`），且 `CheckJumping` 的 `Z_Offset`/`H`/`Body.CollisionMask` 均为线程安全单实体写 → 将其纳入 T2-A 4 色并行。
   - 将 `needKin`（M6 运动学切换）提升到 Phase A 归并后、Phase A2 前按规范升序 `slotIdx` 串行刷新（有变更时调用 O(delta) `PrepareForParallelQueries()`），并纳入 `%60` 拍（`!bypassEndgame` 下 `totalZombies >= 128`，仅剩只读可见性 + 已加锁音频），将串行 Phase B Zone-0 僵尸压至仅剩 **63 只**（巨人/变异体与受伤 `UrgentActive`）。

### 8.2 L1 离线与实机验收结果

- **L1 离线单测**：`dotnet test tests/TABCoopMod.Tests/TABCoopMod.Tests.csproj -c Release -m:2 --nologo` → **`215/215` 全部通过**（含新增 `Zone0FourColorTests`：验证 `24×24` 四色最小间隔、`W=1/2/4/6/8` bit-exact 一致性与真实游戏补丁签名），`0` 警告 `0` 错误。
- **双运行时与补丁健康**：`GameBridge 0 missing (verified=561)`，`Harmony Classes OK=365, failed-tolerant=0`。

#### 900% 3P 终极尸潮实机总对比（`bench_900_mf3p_sep.zxsav`，`-TriggerFinalSwarm`，32,684 活尸，152,363 总实体）

| 版本 / 配置 | 采样拍数 | `achievedTps` | 稳态 `frameMs` | `cpuMSPT` | `logicMs` | `physMs` (`step`) | 串行 `PhaseBZone0` | 并行 `Zone0-4Color` | 备注 |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---|
| `v0.3.1` 原生基线 (`W=4` Native) | 240t | 11.57 | ~86 ms | **73.52 ms** | 57.05 ms | 41.15 ms (24.01) | ~35 ms | 0 | 严重掉刻 |
| Tier-1 (`W=8` DetPhys + ParLogic, T2-A OFF) | 240t | 24.61 | 44.2 ms | 25.93 ms | 20.10 ms | 14.57 ms (4.15) | 12.73 ms (5,641 只) | 0 | `t2a_mf3p_900_finalswarm_w8_z0off.json` |
| **Tier-1 + T2-A v2（修复寻路 + Harpy/Venom）** | 240t | 25.23 | **25.1 ms** (tick 120~180: **24.7~25.5 ms**) | **15.36 ms** (**`4.79×`**) | **10.55 ms** (**`5.41×`**) | **12.05 ms** (3.78) | 2.19 ms (455 只) | **2.08 ms (5,021 只, commit=0.04ms)** | **稳态已压穿 33.3ms (30 TPS) 线！** `t2a_mf3p_900_finalswarm_w8_z0on_v2.json` |
| **Tier-1 + T2-A v3（+ `needKin` 前置 + `%60` 纳入）** | **600t** | **27.94**（含 0~60t 刷怪尖峰） | **33.02 ms** | **16.85 ms** | **11.38 ms** | 13.70 ms (4.47) | **1.57 ms (仅 63 只)** | **5.01 ms (9,370 只, commit=0.56ms)** | **`99.76%` 活跃僵尸并行**，`near35=7,652`，`0` 错误；`t2a_mf3p_900_finalswarm_600t_w8_v3.json` |

#### 跨线程数实机确定性与双开联机验收（`T2-A v3`，`DetPhys=1 + ParLogic=1 + Zone0-4Color=1`）

| 测试项 | 异构/并发配置 | 实机结论 |
|---|---|---|
| `1_Backup.zxsav` (120t) 跨核回放 | Pass 1 (`W=1`, `1600×900 @ 120fps`, Focused) vs Pass 2 (`W=8`, `1280×800 @ 30fps`, Unfocused) | **PASS**：`120/120` 拍哈希全等，`2,053/2,053` 实体 `maxDx=0, maxDy=0`，`0` 错误 |
| `6666_Backup.zxsav` (180t) 跨核回放 | Pass 1 (`W=1`, `1600×900 @ 120fps`, Focused) vs Pass 2 (`W=8`, `1280×800 @ 30fps`, Unfocused) | **PASS**：`180/180` 拍哈希全等，`8,775/8,775` 实体 `maxDx=0, maxDy=0`，`0` 错误 |
| `6666_Backup.zxsav` 30s 双开联机 Chaos | Host (`1600×900 @ 120fps`) + Client (`1280×800 @ 30fps`) + HoverSweep + `latency=60;jitter=15` | **PASS**：`0` 硬失步、`0` Auto-resync、`logic` 中局亦降 `~3.5 ms`（`11.6~15.2ms → 7.7~10.8ms`）；T2-A ON 与 OFF 对照 `PosDriftStats` 精确一致至小数点后 4 位（`2.2796`），零新增漂移 |

### 8.3 后续可选深化方向（Tier-2B / Tier-3）

经过 Tier-1 + Tier-2A，900% 3P 终极尸潮的模拟侧 `cpuMSPT` 已压降至 **`15.36~16.85 ms`**（不到 `33.33 ms` 预算的一半），模拟线程瓶颈基本解除；若后续希望进一步冲击极限峰值（如 600t+ 全面撞墙混战或 `2×` 倍速模式），剩余最高收益点依次为：
1. **`T2-B` 物理后置 `physFor2Ms`（当前 `5.72 ms/物理拍`）**：`phys2M6AdvMs`（`3.05 ms`，M6 运动学僵尸步进）与 `phys2Phase1Ms`（`2.93 ms`）进一步经 `SimWorkerPool` 分片并行，预计再省 `~3 ms/物理拍`（`~1.2 ms/tick`）。
2. **`T3` 渲染/逻辑解耦或逻辑与物理流水分帧（`frameMs 33.0 ms` vs `cpuMSPT 16.85 ms`）**：目前 `frameMs` 中另一半已来自 D3D9 渲染（32,684 只僵尸精灵提交）与引擎主循环 `waitMs`，而非模拟 CPU。

---

## 9. 双独立子代理对抗性审查与全量清零记录（2026-12-29）

在 Tier-1 + Tier-2A 首轮实机验收后，派发两名独立只读审查子代理（**Determinism & Concurrency Auditor** 与 **Physics, WorkerPool & Top-K Auditor**）结合反编译字节码进行全量对抗审计，共定位 **8 项 P0、13 项 P1、5 项 P2** 隐患，现已**离线 100% 清零**并补全回归单测：

| 级别 | 编号与问题 | 根治方案与修改文件 |
|---|---|---|
| **P0** | **`SimWorkerPool` 非原子 `(_epoch, _activeWorkers)` 派发竞争**（双审查员同时命中） | 改为每 worker 独立缓存行对齐 `_workerEpochs[MaxWorkers * 16]`，`Run(w)` 仅递增 `1..w-1` 并等待全部完成；`Dispose()` 加 `_runLock` 防止挂死；`w > 8` 溢出分片及 `Dispose` 后调用均顺序执行不丢片（`SimWorkerPool.cs`、`DeterministicPhysicsWorkerPool.cs`）。 |
| **P0** | **`ShockSlowAtkConsume.Postfix` 在 Zone-0 并发写 `Dictionary` 且二次减速** | `Postfix` 增加 `bool __runOriginal` 与 `IsInZone0Worker` 守卫（`CoopTechPatches.cs`）。 |
| **P0** | **`ZombieHarpy` 跳墙在原生 Chipmunk 下并发改 `Body.CollisionMask`** | `!detPhys` 时将女妖路由至串行 Phase B，`detPhys` 下保留并行（`ZombieSimulationLodManager.cs`）。 |
| **P0** | **Zone-0 内 `%15` 地形溺死/窒息与 `%3600` `<128` 卡死自杀未延迟死亡** | `%15` 拍检查 `Sea`/`Mountain`/`Wood`/越界格回退串行；`%3600` 拍校验 `liveZombieCount < 128` 回退串行（`ZombieSimulationLodManager.cs`）。 |
| **P0** | **`ExpZone0FourColor` 与 `M4Precomp` 未纳入联机握手摘要** | 写入 `SessionStart` `swarmOptFlags` bit 4/5 并自动进入 `ComputeSessionStartConfigDigest`（`CoopSessionManager.01/03`、`ZombieSimulationLodManager.cs`、`SwarmAlgorithmicOptManager.cs`）。 |
| **P0** | **`DeterministicPhysicsEngine` 边界查询回退并发修改 `_dynRectSlots`** | 引入不可变 `DynTopologySnapshot` 原子发布，并区分 `_offMapNearDynCount` / `_offMapFarDynCount` 使地图边缘查询保持 `useGrid=true`（`DeterministicPhysicsEngine.cs`）。 |
| **P0** | **`CLife.IsAboutToDie` 拍内 `true → false` 衰减导致 M4 Top-K 漏选** | 编译 `_fastIsLifeUnstableForOverkill`（`pendingDelta != 0 \|\| !HasFullLife`）与 `%15` 拍保守失效变体，并在 `CLife.ApplyDamage` 接入脏格失效（`SwarmAlgorithmicOptManager.cs`）。 |
| **P0** | **`PlayerWatcherTopKCore.ResolveStrongest` 在 `7+ → 1` AOE 清场时违背原版 `Count==1`** | 增加 `anyEnemyDiedInRange` 参数与敌方死亡脏格追踪，存在拍内范围死亡且无存活未溢出候选时强制 `FallbackLive`（`PlayerWatcherTopKCore.cs`、`SwarmAlgorithmicOptManager.cs`）。 |
| **P1** | **Zone-0 提交期 `AmbientUpdatingEntityId`、`MarkEntityPreSlotDirty`、色间 `PrepareForParallelQueries()`、火焰 VFX 脏框竞态、惰性编译双检锁、自定义图 `InfectedDisabledUntilWatched` 与多阵营 CC 预热** | 逐项补齐：提交期恢复 `AmbientUpdatingEntityId = ex.ID`、开启 `SetPreSlotLoopActive(simTick)` 并在 `ExecuteZone0ParallelPreSlot` 尊重 `PreAct_Fallback`、色间按需刷新 `PrepareForParallelQueries()`、`AddDirtyBox` 加锁且过滤 `BodyCategoryMask==0` VFX、双检锁 + 预热委托、`%30` 拍与 `GetAliveCommandCentersCached()` 预热（`Zone0FourColorParallelExecutor.cs`、`ZombieSimulationLodManager.cs`、`LockstepClock.03/06`、`FactionOwnershipPatches.cs`）。 |
| **P1** | **M4 多格实体（巨人/僵尸村）`CellArea` 判定、全量拍内失效钩子、`CurrentAttackCommand==null` 默认范围、冷启动 `EnsureMeta()`；物理 `BodySlot.GridCell` 与 `QueryAreaCore` 动态矩形** | 实现 `IsEntityWithinCircleCells`、全量接入 `OnPoolFree`/`RecordEntityDead`/`SetNewCellFor`/`SceneChanged`/`Position.set`/`RefreshBodyMask`/`ApplyDamage` 失效、`actionRange` 默认 `watchRange`、冷启动 `EnsureMeta()`；物理新增 `BodySlot.GridCell` 追踪 Phase 4 越格、`QueryAreaCore` 补全 `_dynRectSlots` 循环（`SwarmAlgorithmicOptManager.cs`、`LockstepClock.05/06`、`DeterministicPhysicsEngine.cs`）。 |
| **P2** | **暴力等价单测恢复、ModLoader 远程僵尸 `ActionRange <= 11f` 护栏与全套遥测清零** | `MarkTopologyDirty()` 同步清 `_dynQueryGridValid` 并断言 `engRef.DiagFallbackFullScanCount >= 160`；新增僵尸类型 `ActionRange <= 11f` 缓存护栏；`ResetPerfCounters()` / `InvalidateAllStage4Caches()` 全量重置 `DiagPhys2*`/`DiagLogicPhase*`/`DiagZone0*`/`ResetQueryDiagnostics()`。 |

- **离线验收**：Release 无增量编译 **`0` 警告 `0` 错误**；`dotnet test` **`219/219` 全部通过（4s）**（新增 `SimWorkerPool` 6,000 次交替 `w=2↔8` + `Dispose` + 溢出压测、物理边缘并发查询/`QueryArea` 动态矩形/Phase-4 `SetPosition` 射线测试、AOE `7+ → 1` 回归与 2,500 次含 15% AOE 模糊测试、4 色不等瓦片跨核测试及 `ShockSlowAtk` `__runOriginal` / `SessionStart` 摘要测试）。
- **待实机复验（不干扰当前训练进程）**：本次仅做了纯离线编译与 L1 单测验证，未触发 `install_mod.ps1` 部署或重启游戏；待下次空闲窗口再部署并复跑一次 L2/L3 实机快速回归即可。
