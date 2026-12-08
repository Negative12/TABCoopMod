# 22 — `v0.2.16` 性能退化复盘、全链路计算耗时拆解与当前瓶颈分析（2026-11-30）

> **对应版本基线**：`v0.2.17`（Release 编译 `0 警告 0 错误`，`GameBridge 0 missing (verified=291)`，`Classes OK=166, failed-tolerant=0`）
> **实测对照存档**（单机双开 2 实例同跑，开启 `TABCOOP_PERF_DIAG=1` 连续 60-tick 窗口采样）：
> - `6666_Backup.zxsav`：基地成形局，总实体 `48,018` / 活跃更新实体 `10,240` / 动态物理刚体 `8,822` / 建筑 `204`
> - `servivalm2.zxsav`：独立基地高压尸潮局（`512×512` 大图，开启战争迷雾），总实体 `84,823` / 活跃更新实体 `21,434` / 动态物理刚体 `21,020`

---

## 1. `v0.2.16` 相对 `v0.2.15` 掉帧根因复盘与 `v0.2.17` 修复结果

玩家反馈 `v0.2.16` 后期对局相对 `v0.2.15` 从约 `23 TPS`（`~43.5 ms`）跌至 `17 TPS`（`~58.8 ms`，单拍/单帧净增 `+12~15 ms`）。全量对比 `3d1b496`（`v0.2.15`）→ `124c6a6`（`v0.2.16`）并结合实机采样，确认根因来自 4 处高频热路径反射/锁争用与 1 处快照重传状态机回归，均已在 `v0.2.17` 零行为变更根除：

| # | `v0.2.16` 引入的热路径退化点 | 退化机制与调用量级 | `v0.2.17` 修复方案 |
| :---: | :--- | :--- | :--- |
| **1** | `FogAndWatcherSyncPatch.IsCellWatchedForVisibility`（`CInvisibleWhenNotWatched.OnUpdate` Transpiler） | 迷雾开启时每拍对全图 25% 僵尸（`5,000~8,500` 只/拍）调用 `GameBridge.GetLevelStateShowFullMap()`，触发 `_mLevelStateCurrent.Invoke` + `_pLsShowFullMap.GetValue` 双重裸反射与 `bool` 装箱（`1~1.7 万`次反射/拍，副核净增 `+5~10 ms/t`） | 编译 `_fastCurrentLevelState` 与 `_fastGetShowFullMap` / `_fastSetShowFullMap` 强类型 `DynamicMethod` 委托（单次 `<2 ns`，零反射零装箱），同时加速仇恨迷雾检查 |
| **2** | `Patch_LevelSys_ArmyUnitPortraits_StableAndOwned`（右侧兵种头像栏） | 在 `OnStartFrame` 每个渲染帧抢占 `lock (DXGame.SyncLogic)` 遍历全场 `HumanArmyUnit`，逐单位反射调用 `IsEntityAlive`（`9 万`次反射/秒）与 `GetOwner` 加锁查询，并无条件重绑槽位贴图与文本 | 编译 `_fastIsEntityAlive` / `_fastGetPortraitImage` 委托；按 `IAIterationInt` 节流（暂停态保留 `120 ms` 兜底），缓存模板肖像并按槽位 `(TemplateId, Count, Visible)` 做脏检查 |
| **3** | `Patch_SystemForBuildings_EnergyDisable_MultiFaction` 与 `RecalculateAllFactions` | 每 10 拍及每次经济重算遍历全量 `TypeStructure`（含 `3,000~6,000+` 块木/石墙与陷阱），先做反射判活与加锁查归属（重算内重复扫 `3 × N` 遍）再反射查 `_mCurCmd`；执政官分支每 10 拍强刷全量 `Recalculate()` | 新增 `HasActiveOrQueuedOrders`（基于 `_fastGetCmdable` / `_fastGetCurCmd` / `_fastGetOrdersQueued` 内联判空），闲置墙体 3 ns 直接跳过，重算改为单遍按归属分桶；执政官分支改调 `_fastGetEnergyFree` 按需重算 |
| **4** | `Patch_CommandVisibility_OwnerContext_MultiFaction`（命令面板可见性） | 框选建筑/部队时对数十个命令按钮无条件压栈/弹栈上下文 | 当模拟副核空闲且 `CurrentActiveOwner == owner` 时直接零开销短路返回 |
| **5** | `CoopSessionManager` 迟到重复 `SnapshotBegin` 重新武装分片计数 | 加载超 5s 触发探测后，主机补发的重复 `SnapshotBegin` 在客机组装归零 `_expectedChunks` 后到达，导致局内每 3s 刷出 `Snapshot stalled` 警告（高延迟下若晚于 `IsInSyncedLevel` 到达还会误停客机输入与时钟） | 记录最近组装生效的快照签名 `(saveBytes, chunks, checkContent, seed, idCounter)` 拦截重复 `SnapshotBegin`，并将 `HostLoadingLevel` 探测阈值放宽至 `12s` |

**修复前后同机双开实测对比**：
- `servivalm2.zxsav`（`84,823` 实体 / `21,020` 刚体，迷雾开启，开局无兵无墙基线）：主机副核 `logic` 从 **`34.2~35.6 ms` 降至 `29.6~31.9 ms`**（单靠消除僵尸迷雾反射即立省 `~4.5 ms/tick`，回落至 `33.3 ms` 30 Hz 预算内；中后期千军万墙场景还将叠加省去头像栏与墙体扫描的 `+5~10 ms`）。
- `6666_Backup.zxsav`（`48,018` 实体 / `204` 建筑）：`logic` 从 **`18.9~20.7 ms` 降至 `16.8~17.5 ms`**，`wait = 0.0 ms`。
- 两组双开客机日志 `Snapshot stalled` 警告从每 3 秒 1 次降至 **`0` 次**，全程 `StateChecksum MATCH`。

---

## 2. 当前双线程并行架构与全链路计算耗时拆解

Mod 运行在 **`MainThread`（D3D9 渲染 + 网络锁步门控）与 `TABCoop.DedicatedSimWorker`（高优先级模拟副核）帧间异步重叠**架构下，物理回读量化与大规模索敌/寻路预热进一步由 `ParallelWorkers`（默认最多 4 核）分摊：

```text
Frame N (MainThread):    [ 渲染场景精灵 / 迷雾 / UI / 插值平滑 ] ──► [wait] ─► [drain + coopTick] ─► 启动 Tick N+1
Worker  (SimWorker):     [ ────── logic (IA 30Hz) ────── ] ──► [ phys (12Hz, 均摊 0.4x) ] ──┘
                                                                 ├─ Space_Step (Chipmunk2D C 原生)
                                                                 ├─ physFor1   (单核保序推入刚体)
                                                                 └─ physFor2   (4 核并行指针回读 + 1/1024 量化)
```

### 全链路实测耗时明细表（`v0.2.17`）

| 阶段 / 指标 | 执行线程 | 触发频率 | `6666_Backup` (`8.8k` 刚体) | `servivalm2` (`21.0k` 刚体) | 占单拍总开销比例 | 说明与对应代码 |
| :--- | :--- | :---: | :---: | :---: | :---: | :--- |
| **`logic` 总计（IA 逻辑步）** | `DedicatedSimWorker` | 30 Hz（每拍必跑） | **`16.8~17.5 ms/t`** | **`29.6~31.9 ms/t`** | **~68% ~ 72%** | 模拟副核顺序执行单拍全部游戏逻辑（含下方 4 个子项） |
| ├─ 原版实体 `OnUpdate` 与 AI 状态机 | `DedicatedSimWorker` | 30 Hz | `~15.8~16.4 ms/t` | `~29.0~31.2 ms/t` | **~65% ~ 70%** | 遍历 `10.2k~21.4k` 个 `ActiveUpdateEntities`（`ActiveUpdateEntityManager` 已剔除约 `65%~75%` 静态非活跃实体），依次执行 `ZXBehaviour` 状态机、`CMovable` 转向推进、`CInvisibleWhenNotWatched` 与无状态确定性 `RngScope`（`230~735` 次/t），见 `Determinism/LockstepClock.cs` |
| ├─ `path`（A* 寻路 + `1u` 网格短路） | `DedicatedSimWorker` (+预热副核) | 按需（30 Hz 统计） | `0.05~0.71 ms/t`<br>（首拍峰值 `2.7 ms`） | `0.01~0.18 ms/t` | `0.1% ~ 2%`<br>（冲锋波次可达 `10%+`） | 含 `Physics1uGrid` DDA 静态地形直线短路、连通分量剪枝与 `2×2` 远距簇共享缓存 |
| ├─ `movSync`（移动精灵进度同步） | `DedicatedSimWorker` | 30 Hz | `0.15~0.25 ms/t`<br>(`1.7k~2.6k`/t) | `0.28~0.45 ms/t`<br>(`3.1k~4.8k`/t) | `~0.8%` | `CMovableSpriteProgressSyncPatch` 8192 槽直接映射去重同步 |
| └─ `watch` + `precomp`（索敌感知扫描） | `DedicatedSimWorker` (+4 核预计算) | 30 Hz | `0.24~0.30 ms/t`<br>(`34`/t, 跳过 `38`/t) | `0.01~0.04 ms/t`<br>(`1`/t, 跳过 `112`/t) | `< 0.8%`<br>（短兵交火时 `3~6%`） | `ZombieWatcherCoarseGrid` `8×8` 粗网格短路无玩家区域 + `PrecomputedPerceptionManager` 按需并行感知预计算 |
| **`phys` 总计（确定性物理步）** | `DedicatedSimWorker` + `ParallelWorkers(4)` | **12 Hz**（每 60 拍跑 24 次，均摊 `×0.4`） | 单步 `8.0~9.2 ms`<br>**均摊 `3.2~3.7 ms/t`** | 单步 `22.1~25.6 ms`<br>**均摊 `8.8~10.2 ms/t`** | **~16% ~ 23%** | 串联在副核 `logic` 之后执行，含下方 4 个子项 |
| ├─ 原生 `DXPhysicsNative.Space_Step` | `DedicatedSimWorker`（C 原生单核） | 12 Hz | 单步 `~3.8~4.5 ms`<br>均摊 `~1.6 ms/t` | 单步 `~12.0~13.8 ms`<br>均摊 `~5.1 ms/t` | **~8% ~ 12%** | Chipmunk2D 原生空间哈希宽相、窄相碰撞点生成与 `pIter=10` 脉冲约束求解（`phys - physFor1 - physFor2 - pullSync`） |
| ├─ `physFor1`（物理步前刚体写入） | `DedicatedSimWorker`（单核保序） | 12 Hz | 单步 `2.5~3.3 ms`<br>均摊 `~1.2 ms/t` | 单步 `5.7~7.1 ms`<br>均摊 `~2.5 ms/t` | **~5% ~ 6%** | 将托管层速度/位移推入原生 `cpBody`（因 `cpBodyActivate` 写跨刚体 `arbiterList` 链表必须单核保序） |
| ├─ `physFor2` + `quant`（并行回读+量化） | `ParallelWorkers(4)` 多核并行 | 12 Hz | 单步 `1.2~1.5 ms`<br>均摊 `~0.5 ms/t` | 单步 `3.0~4.8 ms`<br>均摊 `~1.5 ms/t` | **~2.5% ~ 3.5%** | `NativePhysicsDirectAccessor` 裸指针融合回读 + `1/1024` 格坐标定点量化（`quant=0.00ms` 已内联融合） |
| └─ `pullSync`（单位重叠软推挤） | `ParallelWorkers(4)` + 主核提交 | 12 Hz | 单步 `0.10~0.14 ms` | 单步 `0.20~0.29 ms` | `< 0.3%` | `CSpritePullIsolationPatch` 两阶段候选筛选与确定性提交 |
| **主线程 D3D9 渲染 + 本地 UI/插值** | `MainThread`（与副核**并行重叠**） | 渲染帧率 | `~10~18 ms/f`（被副核重叠掩盖） | `~12~20 ms/f`（大部分被副核掩盖） | 并行掩盖（非重叠尾差 `~4~6 ms`） | 原版场景精灵批次提交、地形迷雾、双缓冲无锁插值平滑、按拍节流头像栏与队友覆盖层（`UI/AllyOverlayRenderer.cs`） |
| **`wait`（主线程等待副核收尾）** | `MainThread` 阻塞等待 | 每渲染帧 | **`0.0~0.4 ms`** | **`6.6~9.6 ms`** | 取决于副核是否超帧 | 当副核 `logic + 0.4 × phys` 超过主线程自身渲染耗时时产生的帧末等待差值 |
| **`drain`（帧末延迟回调排空）** | `MainThread` | 30 Hz | `0.09~0.20 ms/t` | `0.02~0.07 ms/t` | `< 0.4%` | 按 `OnFinishFrame -> OnSafeLogicAndDrawing -> OnStartFrame` FIFO 顺序排空组件挂载/卸载与建造结算 |
| **`coopTick`（Mod 同步编排层）** | `MainThread` (+后台对齐线程) | 30 Hz | **`0.19~0.35 ms/t`** | **`0.51~0.76 ms/t`** | **`1.0% ~ 1.5%`** | 60-tick 分桶均摊 `StateHasher`、`PosDriftSync`/`ZombieMidpoint` 采集与网络回合门控（`Sync/CoopSessionManager.cs`） |

---

## 3. 当前主要性能瓶颈排序与工程边界（Top 4）

在消除全部反射与 UI 退化后，Mod 自身联机同步开销（`coopTick` + `drain`）已压低至 **`0.3~0.8 ms/tick`（占比 `< 1.5%`）**。当前决定极限尸潮 TPS 上限的 4 个核心瓶颈全部位于引擎模拟与原生物理层：

| 排名 | 瓶颈模块 | 量级（`21k` 刚体局） | 为什么是瓶颈 / 确定性硬边界 | 后续可挖潜方向 |
| :---: | :--- | :---: | :--- | :--- |
| **1** | **原版托管实体单核逻辑循环（`ActiveUpdateEntities`：`ZXBehaviour` + `CMovable.OnUpdate`）** | **`~29~31 ms/t`**（终波 `34k` 刚体可达 `50~60 ms/t`） | 在 `IsIADeterministic = true` 下，2 万+ 活跃僵尸与单位必须单线程按确定性顺序执行行为树、移动推进与组件事件；任意跨实体写状态（攻击扣血、仇恨唤醒、死亡生怪、局部随机流）直接多线程化会立即引发锁步分叉。静态非活跃实体（树木、矿脉、城墙、民居等）已由 `ActiveUpdateEntityManager` 剥离（`84,823` 总实体仅跑 `21,434` 个）。 | **最大剩余可挖潜空间**：对远离所有玩家视野/防线且处于静止或低速游荡态的远场僵尸做**按实体 ID 确定性分桶降频**（例如将远场无交火僵尸的 `CMovable` / 非关键组件更新由每拍降至每 2~4 拍并按步长补偿），可在不改变近战手感与确定性的前提下再削减约 `20%~30%` 的 `logic` 耗时。 |
| **2** | **非托管 `Chipmunk2D` 原生碰撞求解器（`DXPhysicsNative.Space_Step`）** | **`~12~14 ms/物理步`**（均摊 `~5.1 ms/t`，终波密集挤压可达 `20+ ms/步`） | C 原生引擎内部单线程执行空间哈希宽相、窄相接触点计算与默认 `10` 轮脉冲迭代；引擎未暴露原生分岛并行接口，且铁律禁止修改磁盘 `DXVision.dll`。 | 已实装支持通过 `SessionStart` 双端同步的自适应求解器迭代（`AdaptivePhysicsIterations`）；后续可在超大规模尸潮（如活跃动态刚体 `> 18,000`）时默认开启同步动态降轮（如 `pIter: 10 -> 6`），预计可削减 `25%~35%` 原生求解耗时。 |
| **3** | **物理步前单核同步循环 `physFor1`（托管状态推入原生 `cpBody`）** | **`~5.7~7.1 ms/物理步`**（均摊 `~2.5 ms/t`） | 每次物理步前需遍历 2 万+ 刚体执行速度计算、P/Invoke 写入与唤醒；[`docs/19`](19_DETERMINISTIC_RNG_AND_FORK_JOIN_MULTICORE_PLAN.md) Stage 2 反汇编已证实 `cpBodyActivate` 会修改跨刚体共享的 `arbiterList` 侵入式链表，直接多线程并行会导致碰撞对求解顺序微差。 | 可拆分为“Phase A 多核只读并行预计算目标速度向量与是否越过唤醒阈值 + Phase B 单核紧凑循环仅对速度实际变化/需唤醒的活跃刚体执行原生写入”，跳过大量休眠远场僵尸的无意义跨边界调用。 |
| **4** | **尸潮集中冲锋时的瞬时寻路（`path`）与全屏拉远镜头 D3D9 提交** | 日常 `< 0.5 ms/t`，破墙/刷怪拍瞬时峰值 **`5~12 ms/t`** | 数千僵尸同拍重新请求跨半图 A*，或玩家将镜头缩放到最大视野同屏提交上万骨骼精灵时受限于 Direct3D 9 单线程 DrawCall 吞吐。 | 寻路层已具备波次并发预热、反向流场与 `2×2` 簇共享缓存；渲染层属于 DX9 API 物理上限（拉近镜头至常规作战视距即可立即释放主线程帧率）。 |

### 总体性能刻度参考
- **`<= 15,000` 活跃刚体**（常规中后期及普通波次）：`logic + 0.4 × phys < 33.3 ms`，主副核完全重叠（`wait ≈ 0 ms`），可稳定跑满 **`30 TPS`**。
- **`~21,000` 活跃刚体**（大图高密度野怪 + 多路波次）：副核单拍总工时约 `39~41 ms`，稳态约 **`21~24 TPS`**。
- **`28,000 ~ 34,000` 活跃刚体**（VO 900% 2P/3P 终极尸潮全图总攻）：副核单拍总工时约 `60~78 ms`，稳态约 **`13~17 TPS`**。

---

## 4. `v0.3.0-6p` 实机联机日志与极限尸潮瓶颈重评估（2026-12-08）

在实装 Stage 5 休眠分级（[`docs/23`](23_ZOMBIE_DORMANCY_AND_TIERED_SIM_LOD_PLAN.md)）、`PrecomputedPerceptionManager` 四重节拍过滤（[`docs/24`](24_HETEROGENEOUS_CPU_AUDIT_AND_SWARM_BOTTLENECK_NOTES.md)）及 `M1~M6` 极限尸潮算法替换套件（[`docs/26`](26_SWARM_ALGORITHMIC_OPT_AB_BENCHMARK.md)）后，结合真实多人 FRP 联机日志（`TABCoopMod_Logs-DELL2.zip` 内 `v0.2.22-6p`，421 个采样窗口）与 `v0.3.0` 最新 `default` 预设压测（`reports/swarm_opt_default_*.json`、`reports/swarm_opt_ab_*.json`），当前瓶颈分布更新如下：

### 4.1 真实联机与 `v0.3.0 default` 实测基线

- **真实多人 LAN/FRP 联机中后期（`v0.2.22-6p`，`actEnt` 均值 `5,377` / 峰值 `17,662`）**：
  - `frame` 均值 `12.64 ms`（P95 `30.40 ms`，峰值 `83.70 ms`），`logic` 均值 `11.21 ms`（P95 `38.30 ms`），`phys` 均值 `7.05 ms`（P95 `37.70 ms`），`wait` 均值 `9.60 ms`（P95 `44.10 ms`）。
  - Mod 联机同步自身耗时极低：`coopTick` 均值 `0.11 ms`（峰值 `0.54 ms`），`drain` 均值 `0.25 ms`（峰值 `1.79 ms`）。
- **`v0.3.0 default` 极限终极波压测**：
  - `6666_Backup`（成形基地，8.1k→17.1k 僵尸）：`cpuMSPT = 43.22 ms`（`logic = 34.77 ms/t`, `phys = 21.13 ms/p`, `18.59 TPS`）。
  - `bench_900_mf3p_sep`（3P 512×512 终波，30.7k→37.1k 僵尸）：`cpuMSPT = 84.04 ms`（`logic = 61.63 ms/t`, `phys = 56.37 ms/p`, `8.96 TPS`）。

### 4.2 当前瓶颈排序表（`v0.3.0 default`）

| 排名 | 瓶颈模块 | 执行线程 / 对应代码 | `6666` 实测 | `mf3p` 极限实测 | 占单拍 CPU 比例 | 核心成因与边界 |
| :---: | :--- | :--- | :---: | :---: | :---: | :--- |
| **1** | **原版托管实体单核逻辑循环**（`DXEntity.Update` / `ZXBehaviour` / `CMovable`） | `DedicatedSimWorker` 单核<br>`LockstepClock.cs` / `SwarmAlgorithmicOptManager.cs` | `34.77 ms/t` | `61.63 ms/t` | **~68% ~ 73%** | `M3` 绕过了非 `%3` 帧标准僵尸虚方法，但 `%3==0` 帧仍需全量执行；`Zone 0` 近战交火圈（`5.6k+` 只）与非标准单位必须单核全频保序；终波全图唤醒后 `zDorm -> 0`。 |
| **2** | **原生 Chipmunk2D 碰撞求解器**（`DXPhysicsNative.Space_Step`） | `DedicatedSimWorker` C 原生单核<br>原版 `DXPhysicsNative.dll` | 单步 `11.26 ms`<br>均摊 `~4.50 ms/t` | 单步 `32.70 ms`<br>均摊 `~13.08 ms/t` | **~11% ~ 16%** | `M6` 与 `pIter=4` 已减半，但进入防线 `<=40` 格后恢复真刚体，数千上万僵尸在墙外/隘口挤压形成超大接触约束岛，受限不可修改原版 C DLL。 |
| **3** | **物理步后格网同步**（`physFor2`：`DXWorldGrid.UpdateCellPosition`） | `ParallelWorkers(4)` + 单核提交<br>`LockstepClock.cs` | 单步 `6.99 ms`<br>均摊 `~2.80 ms/t` | 单步 `18.10 ms`<br>均摊 `~7.24 ms/t` | **~6.5% ~ 9%** | 裸指针回读与量化（`quant=0.00ms`）已几乎零耗时，残留大头为大量移动实体跨格时单核更新 `DXWorldGrid` 单元格侵入式双链表。 |
| **4** | **主线程帧末等待（`wait`）与 D3D9 渲染上限** | `MainThread` | `2.7~3 ms`<br>(日常 P95 `44.1 ms`) | `10.1 → 42.3 ms/f` | **帧率上限** | 副核超过 `33.3 ms` 时主线程空等；拉远全屏同屏绘制上万骨骼精灵受 D3D9 单线程 DrawCall 上限约束。 |
| **5** | **物理步前写入（`physFor1`）与运动学排队（`M6`）** | `ParallelWorkers(4)` + `DedicatedSimWorker` | 单步 `2.29 ms` | 单步 `4.61 ms` | **~2% ~ 2.5%** | `M2` 提速 `4~6×`，仅少量带活跃 `cpArbiter` 刚体回退单核顺序写入。 |
| **6** | **瞬时寻路 / 索敌预计算 / 帧末排空**（`path` / `precomp` / `drain`） | `DedicatedSimWorker` / `MainThread` | `path 0.26 ms`<br>`precomp 1.34 ms` | `path 0.39 ms`<br>`precomp 0.11 ms` | **~1% ~ 4%** | 稳态极低，仅第 0 帧破墙冲锋或密集交火时有瞬时毛刺。 |
| **7** | **Mod 联机同步与网络 RTT**（`coopTick` + 传输层） | `MainThread` + 网络线程 | `0.11~0.35 ms/t` | `< 0.76 ms/t` | **< 1.5%** | 非 CPU 瓶颈；若仅走单路 TCP（FRP UDP 未通），易出现 TCP 队头阻塞长尾（`cmdMax=135ms`）。（已于 `v0.3.0-6p` 补充固定本地 UDP 端口与显式公网 FRP UDP 候选注入。） |

### 4.3 后续可挖潜优化方向

1. **压缩 `%3==0` 帧与 `Zone 1` 拥堵后排逻辑**：对 `%3==0` 帧的远场满血赶路僵尸裁剪无副作用组件（`CLife`、无音效组件），并对 `Zone 1`（`12~32` 格）墙外拥堵后排降频转向插值与朝向更新。
2. **削减 `physFor2` 跨格链表写入**：在 4 核并行回读阶段先比对 `(newCellX, newCellY) == (oldCellX, oldCellY)`，仅将真正跨格的实体收集进紧凑队列交由单核更新 `DXWorldGrid`，其余直接跳过。
3. **动态收紧 `M6` 边界与 `M5-A` 按图自适应上限**：超高压局（活跃僵尸 `>25,000`）可将 `M6` 边界从 `40` 格微缩至 `28~30` 格，并按玩家数/大图尺寸动态下调 `WaveActiveCap` 至 `18,000~20,000`（保持击杀 1:1 补怪）。
4. **工程结构解耦**：拆分 `CoopSessionManager.cs`（`~680 KB`）、`GameBridge.cs`（`~673 KB`）、`LockstepClock.cs`（`~607 KB`）等超大单文件，降低热路径耦合度与 GC 分配压力。
