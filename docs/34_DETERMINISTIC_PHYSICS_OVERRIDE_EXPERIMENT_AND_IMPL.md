# 34 — 实验性跨 CPU 确定性碰撞物理后端（物理层覆写）实验记录与实现文档

> **时效与落地状态（截至 `2026-12-17`）**：路线 A（纯 C# `unsafe` 跨 CPU 确定性定点数 2D 碰撞物理后端）已完成离线沙箱 V1~V6 迭代验证、`TABCoopMod` 本体核心实现、全仓原生指针排雷、联机大厅 **「实验 · 物理层覆写」** 开关（含本地持久化与双阶段协议同步）以及 **142/142 L1 单元与契约测试全绿**；默认关闭，待实机环境空闲后执行真机生存终波与跨机联机验收。
>
> **关联代码与测试**：
> - 确定性物理核心模块：
>   - [`FixedMath.cs`](../src/TABCoopMod/Determinism/DeterministicPhysics/FixedMath.cs)
>   - [`DeterministicPhysicsWorkerPool.cs`](../src/TABCoopMod/Determinism/DeterministicPhysics/DeterministicPhysicsWorkerPool.cs)
>   - [`DeterministicPhysicsEngine.cs`](../src/TABCoopMod/Determinism/DeterministicPhysics/DeterministicPhysicsEngine.cs)
>   - [`DeterministicPhysicsWorld.cs`](../src/TABCoopMod/Determinism/DeterministicPhysics/DeterministicPhysicsWorld.cs)
>   - [`DeterministicPhysicsPatches.cs`](../src/TABCoopMod/Determinism/DeterministicPhysics/DeterministicPhysicsPatches.cs)
> - 全仓指针安全与管线适配：
>   - [`LockstepClock.01_CoreAndWorker.cs`](../src/TABCoopMod/Determinism/LockstepClock.01_CoreAndWorker.cs)、[`LockstepClock.04_LifecycleAndRngPatches.cs`](../src/TABCoopMod/Determinism/LockstepClock.04_LifecycleAndRngPatches.cs)、[`LockstepClock.05_SpatialGridsAndActiveList.cs`](../src/TABCoopMod/Determinism/LockstepClock.05_SpatialGridsAndActiveList.cs)
>   - [`GameBridge.02_CoreAndDeterminism.cs`](../src/TABCoopMod/Core/GameBridge.02_CoreAndDeterminism.cs)、[`SwarmAlgorithmicOptManager.cs`](../src/TABCoopMod/Determinism/SwarmAlgorithmicOptManager.cs)、[`ZombieSimulationLodManager.cs`](../src/TABCoopMod/Determinism/ZombieSimulationLodManager.cs)
> - 实验性开关、持久化、协议同步与大厅 UI：
>   - [`TestHarnessConfig.cs`](../src/TABCoopMod/Testing/TestHarnessConfig.cs)、[`LocalPreferencesStore.cs`](../src/TABCoopMod/Core/LocalPreferencesStore.cs)
>   - [`CoopSessionManager.01_StateAndReset.cs`](../src/TABCoopMod/Sync/CoopSessionManager.01_StateAndReset.cs)、[`CoopSessionManager.02_LobbyAndSessionSetup.cs`](../src/TABCoopMod/Sync/CoopSessionManager.02_LobbyAndSessionSetup.cs)、[`CoopSessionManager.03_SnapshotsAndLevelLifecycle.cs`](../src/TABCoopMod/Sync/CoopSessionManager.03_SnapshotsAndLevelLifecycle.cs)、[`CoopSessionManager.05_PacketRouterAndChecksum.cs`](../src/TABCoopMod/Sync/CoopSessionManager.05_PacketRouterAndChecksum.cs)
>   - [`CoopLobbyWindow.cs`](../src/TABCoopMod/UI/CoopLobbyWindow.cs)、[`LocTable.Lobby.cs`](../src/TABCoopMod/Localization/LocTable.Lobby.cs)
> - 单元测试：[`DeterministicPhysicsTests.cs`](../tests/TABCoopMod.Tests/DeterministicPhysicsTests.cs)

---

## 1. 背景与原版物理底层摸底

### 1.1 为什么原生碰撞物理是最难根除的不同步源

在完成了随机数沙箱、多线程确定性化、A* 寻路确定性化与实体遍历排序后，联机同步中残余的最顽固漂移源来自原生 `DXPhysicsNative.dll`（静态链接的 Chipmunk2D 7.0，x64 单精度 `float`）：

1. **ASLR 指针序与空间哈希接触序漂移**：Chipmunk2D 内部 `cpSpace` 的接触对缓存、动态树/空间哈希遍历和求解顺序与堆内存分配顺序及句柄历史耦合，跨机或存读档重建后容易产生微弱接触序差异。
2. **跨 CPU / UCRT 单精度浮点尾差**：不同代 Intel/AMD 微架构及不同版本 Windows UCRT 的超越函数、乘加舍入在 2~4 万动态刚体高频迭代下被指数放大（此前只能通过坐标/速度量化与 `ZombieMidpointCanceller` 事后压制）。
3. **`cpArbiter` 暖启冲量隐藏状态**：原版 Chipmunk 跨步保留 `cpArbiter.jnAcc`（`collisionPersistence = 3`），存档不保存这份内部接触缓存，导致读档后与未读档对端在高压尸潮前排产生瞬态分叉。
4. **单核吞吐硬瓶颈**：原生 `Space_Step` 严格单线程，3 万活跃僵尸时单步耗时高达 `54 ~ 59 ms`（直接拉垮 12Hz 逻辑帧预算）。

### 1.2 全量反编译与实机结构探测结论

对 `DXVision.dll`（419 个类）、`TheyAreBillions.exe`（742 个类）的全量反编译，以及对游戏目录 `DXPhysicsNative.dll`（全部 44 个导出函数）的实机探针表明，《亿万僵尸》实际使用的物理特性子集极其收敛：

| 维度 | 原版实测参数 / 行为 | 对替换设计的影响 |
| :--- | :--- | :--- |
| **步长与动力学** | `dt = 1/12s`，`gravity = (0, 0)`，`elasticity = 0`，`friction = 0`，`damping = 0.001f`（每步速度衰减 `0.001^(1/12) ≈ 0.56234131`） | 纯无重力、无弹性、无摩擦的强过阻尼顶视角 2D 碰撞 |
| **旋转动力学** | 所有 `ApplyForceAtWorldPoint` 均作用在实体中心（力臂为 0），逻辑层不读取圆形单位 `PhysicAngle` | 无需角速度/转动惯量求解；仅保留 `Angle` 存储与旋转 OBB 几何变换 |
| **几何类型** | 常态仅 **动态圆**（僵尸/士兵/居民）+ **静态轴对齐矩形/极少静态圆**（地形/建筑/城墙/门柱/门板）；唯一动态旋转矩形特例为战役 **`TrainCarriage`**（质量 `1000`） | 可用高度特化的 Circle-vs-Circle + Circle-vs-AABB/OBB 内核 |
| **强耦合游戏机制** | ① `CMovable` 推力积分 `F = (v_des - v) * m / dt`（稳态速度精确等于 `0.90425 * speed`）；<br>② 攻击/驻守单位质量临时提至 **`500×`** 实现“定桩”；<br>③ `Body.Velocity` 被 `CMovable`/`CSprite`/`ZXCommand` 提前量预瞄直接读取；<br>④ 掩码切换（`StuckOnBuildings` 置 `CollisionMask = 0`、`CUnitsHolder` 上下塔、休眠野怪、M6 运动学行军、城门开关） | 替换后端必须精确复现 `0.001^(1/12)` 阻尼、`500×` 质量比、无污染 `Velocity` 读数与完整掩码语义 |
| **碰撞回调** | `OnBodyCollision` / `OnBodySeparation` 仅 `Fire` 与 `TrapLava` 开启，且无实质刚体阻挡依赖 | 零回调阻挡耦合 |
| **空间查询面** | `GetEntityInPath`、`IsFreePath`（3/4 参）、`Space_GetAvailableSpace`、`GetNearestEntity`、`EntitiesAt`（含泛型 `EntitiesAt<ZXEntity>(RectangleF, ...)`）、`FastEntitiesAt` | 必须提供确定性定点射线与范围查询 |

### 1.3 路线选型：路线 A（纯 C# `unsafe` 确定性定点数求解器）胜出

相较于“路线 B：改造并交叉编译确定性 C++ Chipmunk DLL”，最终选定 **路线 A（纯 C# `unsafe` Q16.16 定点数并行求解器）**：
- **纯整型跨 CPU 确定性**：零 `float/double` 求解迭代、零 `libm` 超越函数依赖，Intel/AMD/不同 UCRT 比特级一致。
- **天生无状态**：无跨帧 `cpArbiter` 隐藏缓存，存读档与重连天然零物理状态漂移。
- **确定性多核并行**：采用 9 色棋盘格隔离并行，`W=1 == W=2 == W=4` 比特级一致，实测 4 核速度反超原生 C++ 单核 **6×**。
- **零额外原生二进制维护**：随 `TABCoopMod.dll` 一并编译分发，默认关闭、可开关切换。

---

## 2. 离线原型实验与 V1 → V6 迭代实测记录

为避免干扰同机 `agy` 的模拟训练任务，所有原型实验均在完全隔离的临时沙箱目录（`tab_phys_spike`）中执行，直接使用 `.NET 10` 自带 Roslyn `csc.dll` 编译为与游戏一致的 **`.NET Framework 4.0.30319 x64`（`/optimize+ /unsafe /nostdlib`）** 可执行程序，并在同进程中直调真实游戏 **`DXPhysicsNative.dll`** 作为对照基准，线程数严格限制 `≤ 4` 核。

### 2.1 四个对照测试场景

1. **`1-Chokepoint`（峡口限流）**：1,500 只僵尸 + 15 只巨人（`r=0.72, m=25`）冲过 3 格宽峡口，模拟 120 步（10 秒），观测通过数（`pass`）、穿墙数（`tun`）、巨人推进位置（`bossX`）及 `W=1 == W=4` 哈希。
2. **`2-WallSiege`（石墙围攻）**：2,000 只不死僵尸在 22 格窄道全速硬顶 1 格厚石墙 100 步，观测穿墙数（`tun`）、墙前 1/2/5 格密度（`w1/w2/w5`）、最大重叠度（`maxOv`）与墙前抖动 RMS（`jit`）。
3. **`3-Mass500x`（500× 质量定桩）**：12 名架枪狙击手（`m=500`）与 4 名巨人（`m=25`）混战 80 步，观测狙击手最大被挤偏位移（`snp`）与巨人挤入深度（`bossX`）。
4. **`4-Swarm30k`（30,000 动态刚体终极尸潮）**：1.5 万近墙高压 + 1.5 万行军共 30,000 动态体跑 40 步，观测单步耗时（`grid + solve`）、多核扩展比、穿墙数与 `W=1 == W=2 == W=4` 64 位 FNV-1a 状态哈希。

### 2.2 V1 → V6 迭代演进与关键排坑

| 版本 | 核心求解方案 | 暴露的问题 / 关键发现 |
| :--- | :--- | :--- |
| **V1** | Gather-Jacobi 位置投影 + 普通最近轴推挤 | Gather-Jacobi 需按接触数除权防震荡，导致墙前过软（1 格挤入 `1,056` 只，单格内 $O(K^2)$ 反而把 4 核耗时拖至 `27.85 ms`）；普通最近轴推出导致 1 格薄墙穿墙 `222` 只 |
| **V2** | 9 色棋盘格 PBD（`Pbd9ColorGS`）+ 膨胀边界 `SweptClamp` | 3 万怪 4 核提速至 `7.91 ms` 且 `W1==W2==W4` 一致；但场景 2 暴露两大缺陷：① 膨胀边界侧判定在 1 子像素皮肤重叠时失效导致穿墙 `56~94` 只；② 纯 PBD 将排斥位移反算为负向 `Velocity`，被游戏 `CMovable` 推力公式 `F=(v_des - v)*m/dt` 放大成双倍撞墙**弹弓效应**与**爆米花震荡**（`jit = 1.25 ~ 1.39`） |
| **V3~V4** | 修复 `SweptClampStatics`（基于步初相对**真实实体墙面**判定侧边）+ `DeriveCleanVelocity` 投影 | 4 个场景穿墙全部清零（`tun = 0`），验证了扫掠滑动钳位对 1 格薄墙的绝对有效性；但纯位置投影在超密格内动态重算法线仍有残留高频抖动 |
| **V5** | 两阶段分离式 `Split9C`（9 色速度 LCP + 独立 Jacobi 位置偏置 + `SweptClamp`） | 穿墙 `0`、抖动压至 `0.024 ~ 0.033`，但两阶段遍历使 3 万怪 W4 耗时增至 `18.62 ms`，且峡口通量偏低（`41` vs `54`） |
| **V6（最终选定）** | **融合对称 9 色 Split-Impulse LCP（`FusedSplit9CSolver`）+ `SweptClampStatics`** | 在单次交替方向（偶数轮 `0→8`，奇数轮 `8→0`）9 色遍历中，基于**步初固定法线 `n0/dist0`**同步求解非弹性速度约束（`e=0`）与不污染 `Velocity` 的分离位置偏置（Split-Impulse Bias），彻底消除爆米花抖动、弹弓效应与方向偏置 |

### 2.3 最终实测基准数据（.NET CLR 4.0.30319 x64）

#### A. 30,000 动态刚体吞吐与线程数无关确定性（`4-Swarm30k`）

| 求解器配置 | 线程数 | 单步耗时 (`grid + solve`) | 相对原版加速 | 穿墙数 (`tun`) | 64 位状态哈希 (FNV-1a) |
| :--- | :---: | :---: | :---: | :---: | :--- |
| **原版 `DXPhysicsNative.dll` (`iter=10`)** | 1 核 | **59.19 ms** | 1.00× | **206** | 非确定（依赖指针/UCRT） |
| 原版 `DXPhysicsNative.dll` (`iter=6`) | 1 核 | 54.06 ms | 1.09× | 307 | 非确定 |
| 淘汰方案：`PbdJacobi (k=8)` | 4 核 | 27.85 ms | 2.13× | 0 | 确定（墙前软塌且慢） |
| 淘汰方案：`Split9C (v=6, p=3)` | 4 核 | 18.62 ms | 3.18× | 0 | `0x489CD8618ADA3E3F` (`W1==W2==W4`) |
| **V6 `Fused9C (k=6, b=0.55)`** | 1 核 | 32.29 ms `(0.32 + 31.65)` | 1.83× | **0** | `0x6551EF25BDF20F2A` |
| **V6 `Fused9C (k=6, b=0.55)`** | 2 核 | 17.49 ms `(0.30 + 17.01)` | 3.38× | **0** | `0x6551EF25BDF20F2A` (**一致**) |
| **V6 `Fused9C (k=6, b=0.55)`** | **4 核** | **9.69 ms** `(0.30 + 9.27)` | **6.11×** | **0** | **`0x6551EF25BDF20F2A` (一致)** |
| V6 `Fused9C (k=10, b=0.55)` | 4 核 | **15.45 ms** `(0.36 + 14.97)` | **3.83×** | **0** | `0x43A141A13FD0914B` (**一致**) |

#### B. 三个玩法手感场景横向对照（配合交互式可视化回放 `compare.html` 核验）

| 场景与核心指标 | 原版 Chipmunk (`iter=10`) | V6 `Fused9C (k=6, W=4)` | V6 `Fused9C (k=10, W=4)` |
| :--- | :---: | :---: | :---: |
| **1. 峡口限流 (`1-Chokepoint`)** | | | |
| 单步耗时 | 0.80 ms | **0.43 ms** (`W1==W4: 0xBAB335A3C680F9E5`) | 0.65 ms |
| 10 秒通过数 (`pass`) | 54 | 46 | 47 |
| 穿墙数 (`tun`) | 0 | **0** | **0** |
| 巨人推进均 X (`bossX`) | 114.91 | 115.03 | 115.03 |
| **2. 石墙围攻 (`2-WallSiege`)** | | | |
| 单步耗时 | 2.28 ms | **1.34 ms** | 1.77 ms |
| 穿墙数 (`tun`) | **14** | **0** | **0** |
| 墙前抖动 RMS (`jit`) | 0.055 | 0.093 | **0.074** (`b=0.45` 为 **0.062**) |
| 墙前 1 / 2 / 5 格人数 (`w1/w2/w5`) | 192 / 344 / 795 | 446 / 750 / 1281 | 347 / 609 / 1174 |
| **3. 500× 质量定桩 (`3-Mass500x`)** | | | |
| 单步耗时 | 0.25 ms | 0.26 ms | 0.39 ms |
| 狙击手最大被挤偏位移 (`snp`) | 0.001 格 | 0.043 格 | 0.047 格 |
| 巨人挤入均 X (`bossX`) | 143.39 | 144.10 | 143.87 |

#### C. 场景二（石墙围攻）无状态微调扫测（`omega` 与贴墙首排支撑 `useWallSupport`）

针对可视化回放中场景 2 墙前略紧（原版靠跨帧 `cpArbiter.jnAcc` 暖启将城墙反力传透 20 排），补跑了一轮无状态参数扫测：

| 档位 | 墙前 1 / 2 / 5 格人数 | 墙前抖动 `jit` | 峡口通过数 | 穿墙 | 3 万怪 (4核) | 跨帧隐藏状态 |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: |
| 原版 Chipmunk (`iter=10`) | 192 / 344 / 795 | 0.055 | 54 | 14 | 59 ms | 有（`cpArbiter`） |
| **V6 顺滑无状态** (`k=10, slop=.05, b=.55, ω=.85`) | 347 / 609 / 1174 | **0.074** | 47 | **0** | 15.4 ms | **无** |
| **V6b 紧实无状态** (`k=10, slop=.01, b=1.0, ω=1.0`) | **250 / 446 / 927** | 0.226 | **52** | **0** | ~15 ms | **无** |
| **V6c + 无状态贴墙支撑** (`k=10, slop=.02, b=.95, ω=1.15`) | **198 / 401 / 890** | 0.285 | 48 | **0** | 17.8 ms | **无** |

**工程折中结论**：正式版采用**纯无状态中庸甜点默认参数**（`Iterations = 8, SpecMargin = 0.08, Slop = 0.02, Bias = 0.78, Omega = 0.95, UseWallSupport = true`，其中 `UseWallSupport` 仅对当步贴墙且 `sMass < 256*10` 的常规单位临时给予 4× 抗推支撑权重，不跨步留状态，不干扰巨人/500× 狙击手）。真实局中僵尸贴墙即停步攻击并受塔防/兵种清场，无状态方案可在 0 存读档漂移前提下兼顾观感与 4 核 `~10~13 ms` 高性能。同时测试中观察到宿主机高负载下纯自旋会遇 OS 抢占抖动，正式线程池改用**极短自旋 + `Yield`/`ManualResetEventSlim` 退让休眠**。

---

## 3. `TABCoopMod` 正式落地实现清单

### 3.1 核心物理子系统（`src/TABCoopMod/Determinism/DeterministicPhysics/`）

1. **`FixedMath.cs`**
   - Q16.16 坐标/速度（1 格 = `65536`，精度 `1/65536` 格）、Q24 时间/阻尼（`DtQ24 = 1398101L`，`DampQ24 = 9434521L`）、Q8 质量（`mass * 256`，最小值 `1`）；
   - 纯整数二进制恢复开方 `ISqrt64(ulong)` 与 1/4 象限多项式 `SinCosDegQ16(int degQ16)`（零 `Math.Sin`/`Cos`/`Sqrt` 依赖，最大误差 `< 0.0005`）。
2. **`DeterministicPhysicsWorkerPool.cs`**
   - 常驻低延迟工作线程池，硬上限 `MaxWorkers = 4`（按需启动 1~4 线程，小场景 `< 256` 动态体直接单线程零唤醒开销）；
   - 短自旋后自动 `Thread.Yield()` 并调用 `Park()` 进入事件休眠，避免空转抢占主渲染线程或后台进程 CPU。
3. **`DeterministicPhysicsEngine.cs`**
   - 可独立实例化的固定点数碰撞与空间查询引擎（便于单元测试完全隔离）：
     - **句柄编码**：64 位句柄高 32 位固定签名 `0x44504859`（`"DPHY"`），低 32 位打包 `12-bit generation + 20-bit slot index`（支持百万级动态槽位，销毁后旧句柄自动失效）；
     - **规范排序**：动态体与静态体均按 `(EntityId, CreationSeq)` / `(EntityId, MinX, MinY, MaxX, MaxY)` 规范排序，彻底消除实体创建顺序或读档重建顺序对物理求解的影响；
     - **完整几何与机制支持**：动态圆、`r > 0.5` 大体型单位独立分桶、静态 AABB/静态圆/静态旋转 OBB、动态旋转 OBB（战役 `TrainCarriage`）、双向 `(CategoryMask & CollisionMask) != 0` 掩码校验、`CollisionMask == 0` 自由积分脱困、步末 `SweptClampStatics` 实墙面扫描防穿墙；
     - **本地视觉实体隔离**：`EntityId` 最高位为 `1`（`0x8000...`，如 `Colonist`、`Raven`）的本地动态体独立排在 Phase 5 仅对静态墙单向钳位，**永不进入同步网格、永不影响任何同步动态体与哈希**；
     - **确定性空间查询**：基于整数 DDA 与静态 CSR 网格实现 `RayCastBody`、`QueryRadius`、`QueryArea`、`GetNearestEntity`，同距严格按 `(EntityId, CreationSeq)` 破平。
4. **`DeterministicPhysicsWorld.cs`**
   - 持有游戏全局引擎单例与合成空间句柄 `SyntheticSpaceHandle = 0x44504859_FFFFFFFF`；
   - 提供通用安全探针 `HasCollisionShape(DXPhysicBody / IntPtr)`（自动识别合成句柄 vs 原生 Chipmunk `Marshal.ReadIntPtr(h, 0x88)`）；
   - 实现 `EnsureBackendMatchesPolicy()` 及其底层 `MigrateNativeWorldToDeterministic()` / `MigrateDeterministicWorldToNative()`，使房主/客机在 `SessionStart` 对齐后端时可对当前已加载关卡做无损热迁移。
5. **`DeterministicPhysicsPatches.cs`**
   - 全量托管层 Harmony 前置补丁（严禁直接补丁 `[DllImport]` 外部方法，100% 兼容 Vanilla 与 `TABModLoader`）：
     - `DXPhysicWorld`：`Init`、`Step`、`GetEntityInPath`、`IsFreePath`、`Space_GetAvailableSpace`、`GetNearestEntity`、`EntitiesAt`（圆半径）、`FastEntitiesAt`、以及通过 `[HarmonyTargetMethod]` 精准拦截的闭泛型 `EntitiesAt<ZXEntity>(RectangleF, uint, List<ZXEntity>)`；
     - `DXPhysicBody`：`Create`、`CreateCircle`、`CreateRectangle`、`Dispose`、`CreateSensor`、`ApplyForceAtWorldPoint`、`ApplyImpulseAtWorldPoint`、以及全部属性读写（`UserData`、`PhysicPosition`、`PhysicVelocity`、`PhysicForce`、`PhysicAngle`、`PhysicMass`、`BodyType`、`PhysicSize`、`CategoryMask`、`CollisionMask`）；
   - 未启用时全部补丁仅执行 1 次静态字段/句柄高 32 位比对即透传原版 Chipmunk2D，零副作用。

### 3.2 全仓原生指针排雷与管线解耦

为杜绝合成句柄被既有优化模块当成原生 `cpBody*` / `cpSpace*` 裸指针解引用导致 `AccessViolationException`，完成了全仓 `Marshal.ReadIntPtr(..., 0x88)` 与 `DXPhysicWorld.Handle + 0x58` 审计与改造：

| 文件 | 改动摘要 |
| :--- | :--- |
| `LockstepClock.01_CoreAndWorker.cs` | ① 启用确定性物理时 `EffectivePhysicsPosQuantScale = 0`、`EffectivePhysicsVelQuantScale = 0`（Q16.16 自身已精确确定，无需浮点量化）；<br>② `NativePhysicsDirectAccessor.IsEnabled` 在确定性物理启用时返回 `false`；<br>③ `TryRunMergedPhysicsReadbackAndQuantize`（`physFor2`）自动关闭 `ZombieMidpointCanceller` 与 `MaskVelocityMantissa`，直接并行调用 `TryGetPosVelFast` 回写实体坐标与速度；<br>④ 2 处快照读写 `Marshal.ReadIntPtr(b.Handle, 0x88)` 改为 `HasCollisionShape` 并跳过原生 `idleTime` 读取 |
| `LockstepClock.04_LifecycleAndRngPatches.cs` | `DXPhysicWorldClearPatch` 在合成空间句柄下跳过 `Handle + 0x58` 读取并调用 `ResetOnClear()`；`AdaptivePhysicsStepPatch` 对合成空间句柄直接早退 |
| `LockstepClock.05_SpatialGridsAndActiveList.cs` | `Physics1uGrid` 内全部 4 处 `Marshal.ReadIntPtr(..., 0x88)` 替换为 `HasCollisionShape`（且 `DeterministicPhysicsEngine.GetSize` 遵循原版矩形负 `Height` 约定，`Physics1uGrid` 无缝复用） |
| `GameBridge.02_CoreAndDeterminism.cs` | `SortAndRebuildPhysics` 在确定性物理启用时跳过耗时的原生动态刚体销毁重建与 `shapeIDCounter` 写入，改为直接 `SortCanonicalOrder()` |
| `SwarmAlgorithmicOptManager.cs` | M6 远场运动学行军 2 处 `Marshal.ReadIntPtr(..., 0x88)` 替换为 `HasCollisionShape`；`physFor1` 因 `NativePhysicsDirectAccessor.IsEnabled == false` 安全回退至零 P/Invoke 托管调用 |
| `ZombieSimulationLodManager.cs` | 休眠/唤醒掩码恢复 2 处 `Marshal.ReadIntPtr(..., 0x88)` 替换为 `HasCollisionShape` |

### 3.3 实验性功能开关（物理层覆写）与联机同步链路

| 层级 | 文件 | 设计与交互逻辑 |
| :--- | :--- | :--- |
| **本地持久化** | `Core/LocalPreferencesStore.cs` | 在 `My Games\They Are Billions\TABCoopMod_Prefs.txt` 中读写 `experimental_physics_override=0/1`（默认 `0` 关闭），房主切换后跨重启记住 |
| **环境变量覆盖** | `Testing/TestHarnessConfig.cs` | 支持 `TABCOOP_DET_PHYSICS=0/1`（显式设置时 `HasDeterministicPhysicsEnv = true`，优先并锁定大厅开关，便于自动化回归测试）、`TABCOOP_DET_PHYSICS_ITERS`（默认 `8`）、`TABCOOP_DET_PHYSICS_WORKERS`（默认沿用并行线程数，上限 `4`） |
| **大厅与对局协议同步** | `Sync/CoopSessionManager.01/02/03/05_*.cs` | ① 房主建房时从环境变量或本地偏好初始化 `ExperimentalPhysicsOverride`，并提供 `Set/ToggleExperimentalPhysicsOverride()`；<br>② **`LobbyRosterSync`** 末尾追加向后兼容可选布尔位，房主在大厅点击切换后客机实时同步显示；<br>③ **`SessionStart`** 使用空闲位 `SessionStartProtoFlag_DetPhysics = 1 << 7` 权威下发，入局由 `EnsureBackendMatchesPolicy()` 对齐，`StopSession()` 自动复位 |
| **大厅 UI 与双语** | `UI/CoopLobbyWindow.cs`、`Localization/LocTable.Lobby.cs` | **房主侧**：右侧规则面板底部新增分隔线 + **「实验 · 物理层覆写」** 开关按钮（`已开启` 翡翠高亮 / `已关闭` 银灰；对局中、加载中或被环境变量锁定时自动禁用并展示提示）+ 自适应高度防与「解散房间」重叠，同时支持测试动作 `toggle_physics_override`；<br>**客机侧**：右侧提示卡片实时展示当前房间的物理覆写状态（中/英双语 7 个词条全部入库） |

---

## 4. 构建与 L1 单元测试验证

执行 `dotnet test tests/TABCoopMod.Tests/TABCoopMod.Tests.csproj -c Release -m:2 --no-restore`：
- **构建状态**：`TABCoopMod.dll`（`net46 / x64`）与 `TABCoopMod.Tests.dll`（`net472 / x64`）均 **0 错误、0 警告**；
- **测试结果**：**142 / 142 全部通过**（含全部既有 Harmony 目标契约、Vanilla/ModLoader 双运行时、双语词条占位符、网络协议与状态复位测试）。

新增 [`DeterministicPhysicsTests.cs`](../tests/TABCoopMod.Tests/DeterministicPhysicsTests.cs) 8 项核心覆盖：

| 测试用例 | 验证目标 | 结果 |
| :--- | :--- | :---: |
| `FixedMath_ISqrt64_And_SinCos_AreExactAndDeterministic` | `ISqrt64` 边界精确性（含 `ulong.MaxValue`）与 `-360°..720°` 定点三角精度 `< 0.0005` | 通过 |
| `CMovable_SteadyStateSpeed_MatchesChipmunkDampingFormula` | `CMovable` 推力闭环 40 步稳态速度与 Chipmunk 解析解 `0.904248 * speed` 误差 `< 0.5%` | 通过 |
| `ParallelSolver_W1_W2_W4_BitIdentical_And_ZeroWallTunneling` | 612 动态体混合场景 `W=1 == W=2 == W=4` 64 位哈希比特级一致、1 格石墙 **0 穿墙**、500× 狙击手定桩位移 `< 0.15` 格、巨人正常推进 | 通过 |
| `CreationOrderIndependence_Forward_Reversed_Shuffled_BitIdentical` | 正序 / 倒序 / 随机乱序插入刚体 60 步后状态哈希 **100% 比特一致**（存读档零顺序漂移） | 通过 |
| `LocalCosmeticEntities_0x8000_HaveZeroEffectOnSyncedSimulationHash` | 在密集尸潮中注入 150 个 `0x8000...` 本地实体，同步动态体状态哈希 **100% 不变** | 通过 |
| `CollisionMaskZero_GateToggle_And_RotatedTrainObb_WorkCorrectly` | 城门开关阻挡、`CollisionMask = 0` 脱困穿越、以及 45° 旋转动态 OBB（`TrainCarriage`）正常挤开重叠单位 | 通过 |
| `SpatialQueries_RayCast_QueryRadius_QueryArea_And_HandleSafety` | 射线命中/掩码过滤/分数精度、`QueryRadius`/`QueryArea`、`GetSize` 负高约定、无形状体 `HasShape == false` 与销毁后代际失效 | 通过 |
| `CoopSessionManager_ExperimentalPhysicsOverride_SyncsAndResetsCleanly` | 联机同步标志位写入与 `StopSession()` 完整复位 | 通过 |

---

## 5. 待开展的实机验收与后续可选增强

待同机训练环境空闲可拉起游戏进程后，按以下顺序完成实机验证（测试前务必先目录外原名备份存档）：

1. **单机冒烟与体感对照（`TABCOOP_DET_PHYSICS=1` 或大厅开启开关）**：
   - 加载 `6666_Backup` / 后期终波生存档，对比原版与确定性物理的 `Space_Step` / `physFor2` 帧耗时、峡口清怪曲线、城墙承压观感；
   - 专项验证城门开关、`CUnitsHolder` 上下警戒塔、战役火车（`TrainCarriage`）、`Human.StuckOnBuildings` 脱困、以及建筑放置/寻路射线无异常。
2. **存读档 0 误差与跨机联机验收**：
   - 跑 `ReplayVerifier` / 1000t 存读档对拍，验证开启物理层覆写后彻底消除 `cpArbiter` 暖启导致的读档物理分叉；
   - 双端联机测试大厅开关实时同步、入局自动后端迁移（含主机开/客机未设环境变量，以及主机关/客机本地偏好为开两种组合）。
3. **第二阶段可选优化（按实机反馈决定）**：
   - 为 `physFor1`（`CMovable.StartUpdatePhysics`）补充直接写 `DeterministicPhysicsEngine` 槽位的并行快速通道；
   - 若实机终波压墙密度仍需进一步贴近原版 Chipmunk，可在不破坏确定性的前提下增补按规范 `(minId, maxId)` 存储并随读档快照序列化的整型确定性暖启缓存。
