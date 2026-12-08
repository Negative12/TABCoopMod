# 26 — 后期极限尸潮可开关算法替换模块设计与对比实测报告

> **关联代码与脚本**：
> - 核心模块实现：[`SwarmAlgorithmicOptManager.cs`](../src/TABCoopMod/Determinism/SwarmAlgorithmicOptManager.cs)、[`LockstepClock.cs`](../src/TABCoopMod/Determinism/LockstepClock.cs)、[`ZombieSimulationLodManager.cs`](../src/TABCoopMod/Determinism/ZombieSimulationLodManager.cs)、[`FogAndWatcherSyncPatch.cs`](../src/TABCoopMod/Determinism/FogAndWatcherSyncPatch.cs)、[`DeterministicTaskPatch.cs`](../src/TABCoopMod/Determinism/DeterministicTaskPatch.cs)
> - 开关与联机会话同步：[`TestHarnessConfig.cs`](../src/TABCoopMod/Testing/TestHarnessConfig.cs)、[`CoopSessionManager.cs`](../src/TABCoopMod/Sync/CoopSessionManager.cs)、[`ControlServer.cs`](../src/TABCoopMod/Testing/ControlServer.cs)
> - 自动化对比压测脚本与原始结果：[`run_swarm_opt_ab_bench.ps1`](../scripts/run_swarm_opt_ab_bench.ps1)、[`swarm_opt_ab_6666_combat.json`](../reports/swarm_opt_ab_6666_combat.json)、[`swarm_opt_ab_mf3p_extreme.json`](../reports/swarm_opt_ab_mf3p_extreme.json)、[`swarm_opt_default_6666.json`](../reports/swarm_opt_default_6666.json)、[`swarm_opt_default_mf3p.json`](../reports/swarm_opt_default_mf3p.json)

---

## 1. 背景与模块分层架构

在前中期（`zDorm ≈ 80%~86%`）已通过 Stage 5 远场野怪静止休眠实现高帧率后，后期终极尸潮（Final Swarm）的唯一硬瓶颈在于：**全图 2.5 万~3.5 万游荡僵尸与地图边缘 1.5 万~2.5 万刷怪波次在同一帧全部转入 `AttackCommandCenter = true` 活跃冲锋态（`zDorm -> 0%`）**，导致 `35,000 ~ 50,000` 个活跃动态刚体同时压向逻辑主循环、C#/C++ P/Invoke 物理桥接与 `DXPhysicsNative.Space_Step` 碰撞求解器。

为严格兼顾**数学零误差无损加速**与**极限同屏刚体削峰**，我们将 6 个算法替换方案实现为**完全可独立开关**的两层模块体系：

### 1.1 第一层（Tier 1）：100% 数学/字节码严格无损替换（单端可独立开关，默认 `lossless` 开启）

| 模块 | 环境变量开关 | 原算法瓶颈 | 等效替换算法 | 数学无损性保证 |
| :--- | :--- | :--- | :--- | :--- |
| **M1** | `TABCOOP_OPT_PHYS1U_REJECT` | `EntityFree1uPathFastPatch` 此前仅能快放空旷射线；行军拐角 `Path[1]` 与拉直检测撞山时，`false` 分支 100% 退回 2 次原生 `Space_RayCast` | 在 `Physics1uGrid` 构建静态轴对齐 `1u` 矩形的内缩 1 格实心核 `_erodedSolid1u`；当起点位于所有 `1u` 外扩安全区（`_cellRefCount == 0`）且中心线采样/DDA 穿入实心核时直接 $O(1)$ 返回 `false` | 由介值定理保证 $\pm\min(0.5, r)$ 两条平行射线必从外部穿入静态 `1u` 凸多边形边界，与 Chipmunk `cpSegmentQuery` 100% 等价 |
| **M2** | `TABCOOP_OPT_PHYS_BRIDGE_PAR` | `physFor1`（`CMovable.StartUpdatePhysics`）在单核上逐实体执行 4 次 P/Invoke + Harmony 跳板（3.7 万刚体耗时 `28.2ms`）；`physFor2` 对带活跃碰撞对刚体退回串行队列 | **两阶段无锁并行桥接**：在 `physFor1` 用零反射编译委托并行求值 `CMovable` 转向力（严格对齐原版 `IL_0089..IL_0093` 右结合浮点乘法 `prog * ((prog * 2.5f) * num)`）并直接写入 `cpBody->f` 与清醒邻居 `idleTime = 0f`；仅 `<1%` 休眠岛刚体归并至主核顺序阶段 | x64 对齐 32 位 `0.0f` 写入原子且幂等；510 tick 对拍与 `w=1` 单核基线 **逐帧哈希 100% 比特级一致** |
| **M3** | `TABCOOP_OPT_FLAT_MARCH` | 活跃僵尸每 tick 均走虚方法 `DXEntity.Update()` + 4 路多播委托闭包遍历，其中非 `%3` 帧（占 2/3）的组件帧门控全部空跑返回 | 对标准 `Zombie` 子类在 `(simTick + HashCode) % 3 != 0` 且无需跑行为树/视野淡入的帧，直接执行扁平编译委托完成路点弹出、移速刷新与朝向插值 | `3` 整除 `3`（小地图）、`15`（地形/回血）与 `30`（`Zombie.OnUpdate`），被绕过分支在原版中 100% 为空操作 |
| **M4-Sort** | `TABCOOP_OPT_HUMAN_WATCH_PAR` | 玩家狙击手/泰坦/防御塔索敌对射程内 $K$（500~2000）只僵尸做完整 $O(K \log K)$ `List.Sort`，仅取前 1~2 名 | 用单趟 $O(K)$ 线性扫描精确选出 `(主指标, CellDist, Entity.ID)` 字典序第 1/2 名置换到 `entities[0..1]` | 字典序全序集上的线性最小元选择与完整排序首元素 100% 同一引用（**默认常驻开启**） |
| **M4-Precomp** | `TABCOOP_OPT_HUMAN_WATCH_PRECOMP` | 非过量伤害（`!CanAvoidOverkill`）最近索敌单位串行查询 | 阶段 0 多核并行预计算（排除 `CanAvoidOverkill` 单位并回退渲染依赖 `Scene == null` 边界） | 实测主力作战兵种多启用防过量伤害导致命中率低，**默认关闭**以省去每 tick ~0.1ms 空扫，保留开关按需启用 |

### 1.2 第二层（Tier 2）：游戏机制等效的原生 `Space_Step` 负载削峰（由主机通过 `SessionStart` 强制全房间同步）

| 模块 | 环境变量开关 | 参数开关 | 机制设计与守恒约束 |
| :--- | :--- | :--- | :--- |
| **M5-A** | `TABCOOP_OPT_WAVE_METERING` | `TABCOOP_WAVE_ACTIVE_CAP`（生产默认 `25000`） | **刷怪点蓄水池高水位安全阀**：当场上活跃清醒僵尸 $\ge$ 上限时，`SwarmWaveGeneratorMeterPatch` 在 `CUnitGenerator` 入口暂缓本帧出怪，`GenerationRequest.Count` 与小地图骷髅预警 100% 原地保留，前线每阵亡 1 只立即 1:1 补出。生产默认上限设为 **`25,000`**（常规单人/双人执政官 `<25k` 全程零触发，仅在多阵营 360×360~512×512 超大终波兜底）。 |
| **M5-B** | `TABCOOP_OPT_ROAMER_STAGGER` | 自适应门槛 `>= 8,000` 总僵尸 | **终极尸潮外圈野怪径向分批动员**：`AllInfectedToCommandCenter` 触发且全图同步僵尸 $\ge 8,000$ 时，距基地 $\le 52$ 格内中圈与全部 Giant/Mutant 0 延迟冲锋，外圈（$>52$ 格）按切比雪夫距离在 `0~30s` 内径向错峰唤醒（`60s` 硬截止保底 100% 唤醒），消除第 0 帧全图外圈峡谷自锁堵死。 |
| **M6** | `TABCOOP_OPT_FAR_KINEMATIC` | `TABCOOP_FAR_KIN_MIN_BODIES`（生产默认 `10000`） | **远场（$>40$ 格）元胞软密度（$\le 3$/格）运动学行军（带滞回水位自动启停）**：生产默认仅在全图活跃清醒僵尸 **`>= 10,000`** 时自动激活，回落至 **`< 8,000`** 时自动解绑回退原版物理（早中期与中小型波次 0 开销、100% 原版物理）。激活期间距所有玩家单位/建筑 $>40$ 格的行军僵尸在物理线程统一切为 `CollisionMask = 0u`（保留 `CategoryMask` 使空间查询完全透明），脱离 `cpArbiter` 碰撞对求解并以 12Hz 沿 `CMovable` 路点推进；目标格基于 `DXWorldGrid._EntitiesAtCell` 实施 $O(1)$ 软密度上限（$\le 3$ 只/格）与侧翼分流/原地排队（保留**峡口限流 Chokepoint Metering**）；一旦进入距玩家 $\le 35$ 格（`Zone 1`）或受到任意伤害（`CLife.ApplyDamage`）或存档写入前，立即无损恢复刚体碰撞。 |

### 1.3 预设档位与运行时控制接口

- **环境变量一键预设**：
  - `TABCOOP_SWARM_OPT_PRESET=default`（或 `adaptive`，**生产默认**）：开启自适应分级组合（`M1 + M2 + M3 + M4-Sort` 常驻，`M4-Precomp` 关闭，`M5-B` 外圈错峰开启，`M6` 按 `>=10,000`/`<8,000` 滞回水位自动启停，`M5-A` 按 `25,000` 高水位安全阀开启）
  - `TABCOOP_SWARM_OPT_PRESET=baseline`：`M1..M6` 全部关闭（纯 `v0.2.30` 基线）
  - `TABCOOP_SWARM_OPT_PRESET=lossless`：仅开启 `M1 + M2 + M3 + M4-Sort`（100% 纯无损层，`M5`/`M6` 关闭）
  - `TABCOOP_SWARM_OPT_PRESET=metering`：开启 `M1..M4 + M5-A@22000 + M5-B`（A/B 对照档）
  - `TABCOOP_SWARM_OPT_PRESET=kinematic`：开启 `M1..M4 + M6@0` 无门槛全开（A/B 对照档）
  - `TABCOOP_SWARM_OPT_PRESET=all`：开启 `M1..M6` 无门槛全开（`WaveActiveCap=22000, FarKinematicMinActive=0`，A/B 对照档）
- **ControlServer 在线切换与遥测工具**：`swarm_opt_config` 指令支持运行时查询/覆盖 `preset`、`m1`~`m6`、`m4Precomp`、`m5RoamerStagger`、`waveActiveCap`、`farKinematicMinActive`，并实时返回 `farKinematicEngaged`、活跃僵尸、生成器待出怪数、径向错峰待唤醒数、远场运动学托管数、距基地 35/60 格前线密度及累计击杀守恒指标。

---

## 2. 严格确定性与联机同步验证结果

1. **单核 `baseline` vs 四核 `lossless` 逐实体坐标对拍（`6666_Backup.zxsav`）**：
   - `w=1 baseline` vs `w=4 lossless`（120 tick + 坐标快照）：**120/120 tick 哈希 100% 一致**，`8,787` 个实体 **`moved(>0.01) = 0, maxDx = 0, maxDy = 0`**。
   - `baseline` vs `lossless` 长程跨刷怪波次对拍（510 tick，覆盖第 400+ tick 边缘刷怪与交火）：**510/510 tick 哈希 100% 比特级一致**。
2. **双开 Loopback 异构预设联机同步测试（Host=`all` vs Client=`baseline`）**：
   - 主机配置 `TABCOOP_SWARM_OPT_PRESET=all`（`M1..M6` 全开），客机本地配置 `TABCOOP_SWARM_OPT_PRESET=baseline`（本地 `M1..M4` 关闭，`M5..M6` 由主机 `SessionStart` 报文自动同步开启）。
   - 连续运行 800+ tick 跨越多波刷怪与运动学托管/解绑（主客机 `fKin = 146 -> 204 -> 249 -> 271` 逐帧同步）：全程 **`0 HARD DESYNC`、`0 TRANSIENT STATE DRIFT`、`0 [ERROR]`**，生命/仇恨/实体数/投射物/经济校验和 100% 匹配，证明 `M1..M4` 允许单机按自身硬件独立开关而不破坏联机锁步，`M5..M6` 跨进程严格确定性一致。

---

## 3. 对比压测结果（性能指标 + 游戏机制表现）

所有测试均在独立全新游戏进程、`TABCOOP_DET_SOLO=1`、`TABCOOP_PARALLEL_WORKERS=4`、`TABCOOP_CC_INVULN=1` 下执行，跳过首个唤醒瞬态窗口后取稳态 `[Perf]` 窗口均值（CPU 耗时由高精度 `Stopwatch` 直接测量，不受渲染帧率限制）。

### 3.1 场景二：极限三阵营 512×512 终极尸潮（`bench_900_mf3p_sep.zxsav` + `TriggerFinalSwarm`，240 ticks，`WaveActiveCap=22000`）

> 规模特征：开局即有 `30,676` 只地图僵尸 + 终极尸潮多路涌入，活跃实体总数突破 `40,190`（总实体 `157,292`，活跃动态刚体 `35,038 ~ 36,880`），代表多阵营后期最极端的全图尸潮冲锋瓶颈。

#### （A）性能指标对比

| 预设配置 | 开启模块 | 实测 TPS | CPU MSPT (ms) | Logic (ms/t) | Phys 总计 (ms/p) | `Space_Step` (ms/p) | `physFor1` (ms/p) | `physFor2` (ms/p) | 相对基线收益 |
| :--- | :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | :--- |
| **`baseline`** | 无 (`v0.2.30`) | 6.08 | 127.77 | 78.60 | 122.90 | 67.18 | 28.24 | 24.39 | 基准 (`0 errors`) |
| **`lossless`** | `M1+M2+M3+M4` | **7.43** | **103.00** | **66.60** | **91.17** | 58.79 | **6.72** | 22.86 | **MSPT -19.4% / TPS +22.2% / `physFor1` 4.20×** |
| **`kinematic`** | `Tier1 + M6` | **8.29** | **87.53** | 67.20 | **50.90** | **23.87** | **2.81** | 23.59 | **MSPT -31.5% / Phys -58.6% / `Space_Step` 2.81×** |
| **`metering`** | `Tier1 + M5` | **10.62** | **70.20** | **47.63** | **56.50** | **36.05** | **5.19** | **13.73** | **MSPT -45.1% / TPS +74.7% / Logic -39.4%** |
| **`all`** | `M1..M6` 全开 | **10.94** | **67.39** | **49.13** | **45.70** | **26.08** | **3.95** | **14.85** | **MSPT -47.3% / TPS +79.9% / Phys -62.8% (2.69×)** |

- **关键子系统遥测佐证**：
  - **`M1` 地形射线快拒**：唤醒首窗口每 tick 直接在 $O(1)$ 内拦截 **`1,465` 次**撞山 `IsFreePhysicPath(1u)` 检测（稳态 `128/t`），单窗口省去约 `17.5 万` 次原生 `Space_RayCast`。
  - **`M2` 物理桥接并行**：`36,862 / 36,964`（**`99.72%`**）的动态刚体在 `physFor1` 走无锁并行直写，耗时从 **`28.24 ms` 骤降至 `6.72 ms`（`lossless`）/ `2.81 ms`（`kinematic`）**，同时 `movSync` 从 `1.70 ms` 降至 `0.34 ms`。
  - **`M3` 扁平行军更新**：稳态每 tick 有 **`20,728 ~ 21,850` 只僵尸**绕过虚方法与多播委托闭包，`logicMs` 纯逻辑耗时直接下降 **`12.00 ms/tick`**。

#### （B）游戏机制表现对比

| 预设配置 | 结束存活僵尸 | 待唤醒外圈野怪 (`M5`) | 运动学托管数 (`M6`) | 峡口排队步数/p (`M6`) | 距基地 $\le 35$ 格前线僵尸数 | 场上僵尸总生命值 | 机制一致性评价 |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: | :--- |
| **`baseline`** | 38,189 | 0 | 0 | 0 | **5,687** | 7,669,836 | 原版物理拥挤基线 |
| **`lossless`** | 38,200 | 0 | 0 | 0 | **5,684** | 7,671,062 | **100% 数学无损**（采样差 1 tick） |
| **`kinematic`** | 38,201 | 0 | 29,329 | 4,232 | **5,674** (`99.77%`) | 7,671,662 (`99.98%`) | 刷怪总量与总血量 100% 守恒；远场 $\le 3$/格排队精准复现峡口限流，前线到达数偏差仅 `0.23%` |
| **`metering`** | 36,780 | 15,893 | 0 | 0 | **5,619** (`98.80%`) | 7,490,647 | 内中圈与 Boss 0 延迟冲锋，前线 35 格压迫感保留 **`98.80%`**，外圈后排错峰抵达避免峡谷无效互挤 |
| **`all`** | 36,763 | 16,042 | 12,132 | 1,719 | **5,615** (`98.73%`) | 7,489,115 | 兼具 `M5` 逻辑削峰与 `M6` 远场物理卸载，前线实战密度与基线几乎无感差异 |

---

### 3.2 场景一：成型防线基地 420-tick 终极尸潮实战交火（`6666_Backup.zxsav` + `TriggerFinalSwarm`，`WaveActiveCap=11000`）

> 规模特征：含完整石墙、防御塔与狙击手/士兵防线的成型生存基地，僵尸规模从 `8,163` 攀升至 `17,170`，重点检验防线交火击杀效率、战损与近场物理手感。

| 预设配置 | 实测 TPS | CPU MSPT (ms) | Logic (ms/t) | Phys 总计 (ms/p) | `Space_Step` (ms/p) | `physFor1` (ms/p) | 距基地 $\le 35$ 格僵尸 | 420t 击杀数 (`NZombiesDead`) | 阵亡士兵 / 损毁建筑 |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | :---: |
| **`baseline`** | 15.21 | 52.73 | 38.78 | 34.88 | 16.94 | 10.26 | 2,529 | **+300** | 1 / 0 |
| **`lossless`** | **18.20** | **43.48** | **33.25** | **25.58** | 15.75 | **2.58** | 2,552 | **+321** | 1 / 0 |
| **`kinematic`** | **17.80** | **44.12** | 35.47 | **21.63** | **11.81** | **2.06** | 2,538 (`100.3%`) | **+299** (`99.7%`) | 1 / 0 |
| **`metering`** | **20.80** | **36.88** | **28.78** | **20.25** | **12.53** | **2.32** | 2,473 (`97.8%`) | **+272** | 1 / 0 |
| **`all`** | **20.31** | **36.99** | **29.58** | **18.52** | **10.30** | **2.02** | 2,444 (`96.6%`) | **+264** | 2 / 0 |

- **实战机制结论**：
  1. **`lossless`（`M1..M4`）**：在 100% 保持原版机制与确定性哈希一致的前提下，直接将 `physFor1` 压缩 **3.98 倍**（`10.26ms -> 2.58ms`），单 tick CPU 耗时降低 **`17.5%`**（`52.73ms -> 43.48ms`），TPS 提升 **`+19.7%`**，适合作为**全局常驻默认档位**。
  2. **`kinematic`（`M6`）**：在 `8,163 -> 17,170` 规模下托管了 `7,247` 只 $>40$ 格远场僵尸，近场 $\le 35$ 格全部恢复原版刚体碰撞，420 tick 防线击杀数 **`+299` vs 基线 `+300`（偏差仅 1 只）**、士兵阵亡 `1 vs 1`、建筑损毁 `0 vs 0`，物理总耗时降低 **`38.0%`**。
  3. **`metering`（`M5`）与 `all`（`M1..M6`）**：当同时从逻辑侧（`M5` 活跃上限 + 外圈径向错峰）与物理侧（`M6` 远场运动学行军）削峰时，即使在 512×512 三阵营 900% 终极尸潮下也能将总 CPU MSPT 砍半（**`127.77ms -> 67.39ms`，TPS `+80%`**），在中大型生存基地（`6666_Backup`）下将 CPU MSPT 压至 **`36.9ms`**（逼近 `33.3ms` 满速 30 TPS 线），且总波次怪物数量、总生命值、小地图预警与前线攻城压迫感均得到完整保留。

---

## 4. 生产环境分级自适应实装方案（`default` 预设）与回归验收

基于上述消融与对比数据，生产环境默认预设（`TABCOOP_SWARM_OPT_PRESET=default`）采用**“无损层常驻 + 负载层按确定性水位自动切入”**的三档分级策略，并通过 `PacketType.SessionStart`（`swarmOptFlags` bit `0..2` + `waveCapDiv10` + `farKinMinDiv10`）由房主向全房间严格对齐：

1. **无条件常驻开启**：`M1`（`OptPhys1uReject`）+ `M2`（`OptPhysBridgePar`）+ `M3`（`OptFlatMarch`）+ `M4-Sort`（`OptHumanWatchPar` $O(K)$ 线性 Top-2 选择），默认关闭 `M4-Precomp`（省去空扫开销）。
2. **智能水位自动激活**：
   - **`M5-B`（`OptRoamerStagger`）**：仅当触发 `AllInfectedToCommandCenter` 终极尸潮事件且全图同步僵尸数 **`>= 8,000`** 时，对 `>52` 格外圈野怪施加 `0~30s` 径向错峰唤醒（内中圈与全部 Giant/Mutant 0 延迟冲锋）。
   - **`M6`（`OptFarKinematic`）**：按全图活跃清醒僵尸数（`LastTickTotalZombieCount - LastTickDormantZombieCount`，不受已托管刚体数影响、彻底杜绝边界振荡）执行 **`>= 10,000` 自动介入 / `< 8,000` 自动解绑回退**；早中期与中小型袭击波次 `fKin = 0`，100% 保持原版 Chipmunk2D 物理。
3. **极端多阵营高水位保护阀**：
   - **`M5-A`（`OptWaveMetering`）**：默认 `WaveActiveCap = 25,000`，常规单人/2P 执政官生存（峰值 `1.5 万~2.0 万`）全程 **`pendGen = 0`** 零延迟出怪；仅在 2P/3P 多阵营 360×360~512×512 超大终波活跃僵尸突破 `2.5 万` 时平滑介入兜底。

### 4.1 `default` 生产预设实测验收汇总

| 验收场景 | 实测行为与水位切换表现 | 关键性能与同步指标 |
| :--- | :--- | :--- |
| **`1_Backup.zxsav` 双进程 120t 回放** | 早中期常规规模（`<10,000`），`M6` 全程静默不介入（`farKinematicEngaged=false`） | **`120/120 ticks identical`**，`2,053` 实体 `maxDx=0, maxDy=0`；`GameBridge 0 missing (380)`，`Classes OK=210` |
| **`6666_Backup.zxsav` 420t 终极尸潮** | 触发终波时 `M5-B` 错峰外圈 `6,057` 只野怪；`tick=144847`（`activeZombies=10,027 >= 10,000`）自动激活 `M6`（峰值托管 `7,210` 只）；`WaveActiveCap=25,000` 全程 **`pendGen = 0`** | `cpuMSPT` **`52.73ms -> 43.22ms`**（前段 `<10k` 仅 `29.52ms`），`phys` **`34.88ms -> 21.13ms` (`-39.4%`)**，`physFor1` **`10.26ms -> 2.29ms` (`4.48×`)**，TPS **`15.21 -> 18.59` (`+22.2%`)**，`0 errors` |
| **`bench_900_mf3p_sep.zxsav` 240t 3P 终波** | `M5-B` 错峰外圈 `22,179` 只野怪；`tick=1`（`activeZombies=11,980 >= 10,000`）立即激活 `M6`（托管 `14,286` 只）；边缘刷怪未触发限流，总存活达 `37,064` 只 | `cpuMSPT` **`127.77ms -> 84.04ms` (`-34.2%`)**，`phys` **`122.90ms -> 56.37ms` (`-54.1% / 2.18×`)**，TPS **`6.08 -> 8.96` (`+47.4%`)**，距基地 $\le 35$ 格前线密度 **`5,615`（基线 `98.73%`）**，`0 errors` |
| **`6666_Backup` 双开 Loopback 25s 联机门禁** | `SessionStart` 精确同步 `swarmOpt=(M5A=True@25000,M5B=True,M6=True>=10000)`；常规波次 `hPre=0/0/t`、`fKin=0`、`p1Par=4612/5250`（`physFor1=1.29ms`） | Tick `144699 -> 145419` 全程 **`StateChecksum MATCH`**，**`0 DESYNC`、`0 AsyncPosAlign`、`0 Auto-resync`、`0 [ERROR]`** |
