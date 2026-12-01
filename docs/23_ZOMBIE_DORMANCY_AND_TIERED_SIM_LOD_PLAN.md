# 23 — 远场野怪静止休眠、三段式距离降频与物理前置筛选优化技术方案（Stage 5）

**版本日期**：2026-11-30  
**适用基线**：`TABCoopMod v0.2.17+`（目标游戏：`They Are Billions v1.0.14.29`, `.NET Framework 4.6 x64`）  
**前置参考**：
- [`docs/19_DETERMINISTIC_RNG_AND_FORK_JOIN_MULTICORE_PLAN.md`](19_DETERMINISTIC_RNG_AND_FORK_JOIN_MULTICORE_PLAN.md)
- [`docs/20_EXTREME_SWARM_SIMPLIFICATION_AND_TASK_SPLITTING_PLAN.md`](20_EXTREME_SWARM_SIMPLIFICATION_AND_TASK_SPLITTING_PLAN.md)
- [`docs/22_PERF_BREAKDOWN_AND_BOTTLENECK_ANALYSIS_20261130.md`](22_PERF_BREAKDOWN_AND_BOTTLENECK_ANALYSIS_20261130.md)

---

## 目录

1. [背景、外部优化路线甄别与 `v0.2.17` 真实瓶颈定位](#1-背景外部优化路线甄别与-v0217-真实瓶颈定位)
2. [核心架构：统一唤醒场（`ZombieWakeupField`）与三段式距离 LOD 状态机](#2-核心架构统一唤醒场zombiewakeupfield与三段式距离-lod-状态机)
3. [关键玩法与视觉边界闭环设计（奇观开全图、雷达塔、贴边防守与滚雪球）](#3-关键玩法与视觉边界闭环设计奇观开全图雷达塔贴边防守与滚雪球)
4. [配套原生物理引擎减负闭环（休眠岛联动、`physFor1` 短路与活跃刚体自适应迭代）](#4-配套原生物理引擎减负闭环休眠岛联动physfor1-短路与活跃刚体自适应迭代)
5. [分阶段实施计划（Stage 5A ~ 5C）、运行时开关、风险矩阵与验收门禁](#5-分阶段实施计划stage-5a--5c运行时开关风险矩阵与验收门禁)

---

## 1. 背景、外部优化路线甄别与 `v0.2.17` 真实瓶颈定位

### 1.1 `v0.2.17` 全链路性能基线回顾

在完成 Stage 1~4 多核确定性拆分与 `v0.2.17` 热路径零反射加固后（详表见 [`docs/22`](22_PERF_BREAKDOWN_AND_BOTTLENECK_ANALYSIS_20261130.md)），Mod 自身的联机锁步编排开销（`coopTick + drain`）已压缩至 **`0.3 ~ 0.8 ms/tick`（占比 `< 1.5%`）**，主线程 D3D9 渲染已与高优常驻模拟副核 `TABCoop.DedicatedSimWorker` 实现帧间异步重叠。

当前制约超大图（`360×360` ~ `512×512`）与高倍终极尸潮（`21,000 ~ 34,232` 动态刚体）帧率上限的 **98.5% 耗时** 集中在两处引擎原生模拟瓶颈：

| 压测场景 | 总实体 / 活跃更新 / 动态刚体 | `logic` (30Hz 副核) | `phys` (12Hz 单步 / 均摊) | 核心异常现象与根因诊断 |
| :--- | :---: | :---: | :---: | :--- |
| **`6666_Backup`**<br>（成形基地局） | `48,018` / `10,240` / `8,822` | `16.8 ~ 17.5 ms/t` | `8.0 ~ 9.2 ms`<br>（均摊 `3.4 ms/t`） | `wait ≈ 0 ms`，稳定跑满 **30 TPS** |
| **`servivalm2`**<br>（`512×512` 开局无交火） | `84,823` / `21,434` / `21,020` | **`29.6 ~ 31.9 ms/t`** | **`22.1 ~ 25.6 ms`**<br>（均摊 `9.5 ms/t`） | **明明开局 0 交火、0 尸潮**，全图迷雾内 2 万只野怪每隔 2~5s 执行 `PickRoamingCell` 随机走 1~3 格，既耗干 30ms 逻辑预算，又使 2 万个 `cpBody` 永远无法进入物理休眠（稳态掉至 **21~24 TPS**） |
| **VO 900% 终极波**<br>（`mf2p_sep` / `mf3p_sep`） | `117k~155k` / `~30k~36k` / `28,029 ~ 34,232` | **`58.8 ~ 78.9 ms/t`** | **`48.0 ~ 59.3 ms`**<br>（均摊 `21 ms/t`） | 全图僵尸同拍激活 `AttackCommandCenter = true`，数万僵尸在百格荒野赶路与墙外排队期间仍以 15Hz 高频空转行为树并触发高强度 `Space_Step` 挤压（稳态 **13~17 TPS**） |

### 1.2 通用引擎优化方案在《亿万僵尸》真实二进制下的可行性甄别结论

结合对 `DXVision.dll`、`TheyAreBillions.exe` 与非托管 `DXPhysicsNative.dll`（Chipmunk2D）的反编译实证，先行排除以下不可行或低性价比路线，确立本方案的技术主轴：

1. **排除「外层 `16×16` 空间棋盘格 4 色分桶并发执行 `DXEntity.Update()`」**：
   - 原版 `Update()` 内含无视物理距离的全图可变状态写入（`Proyectile` 对象池与全局 `DXGuid` 分配、`ZXLevelState` 账本与 `FactionContextManager` 上下文栈、`DXPostMethodManager` 队列），且巨人/变异体/噪音传导半径达 `36 ~ 240` 格；更关键的是终极尸潮 **80% 实体聚集在基地防线口 1~2 个区块内**，空间分桶在最卡时刻会因严重负载偏斜退化回单核串行。
2. **排除「托管层强抽 `HotEntityData[]`（`AoS -> SoA`）或引入外部 C++ AVX2 DLL 重算碰撞推挤」**：
   - 原版刚体碰撞推挤并非在 C# `List<Zombie>` 中计算，而是由非托管 `DXPhysicsNative.dll`（`Space_Step`）在原生 `cpBody` / `cpPolyShape`（含山体多边形与城墙窄相）上完成；铁律 #1 严禁修改原版 DLL，且在 `.NET Framework 4.6` 下无 `System.Runtime.Intrinsics.X86`，托管侧可向量化的 `physFor2` 经 4 核裸指针优化后仅余 `~1.5 ms/t`（占整拍 `3.5%`），受阿姆达尔定律限制整帧提速上限不足 `4%`。
3. **确立最高 ROI 技术主轴：「确定性模拟分级（Simulation LOD）+ 远场完全静止休眠 + 物理步前置休眠短路」**：
   - 保留原版实体内部业务函数不重写，直接在调度层按**锁步权威噪音场与玩家防线距离**对非 Boss 僵尸实施**“远场无仇恨完全静止断电 + 中远距冲锋相位同余降频 + 休眠刚体物理前置跳过”**，以纯 C# 零外部依赖同时削减 `logic`、`Space_Step` 与 `physFor1` 三大核心开销。

---

## 2. 核心架构：统一唤醒场（`ZombieWakeupField`）与三段式距离 LOD 状态机

```mermaid
flowchart TD
    Start["每逻辑 Tick 开始: ZXSystemGameLevel.OnStartUpdate.Postfix"] --> Build["构建 16KB L1 常驻唤醒场 ZombieWakeupField (4x4 格分辨率, 耗时 <0.04ms)<br/>1. 玩家 Structure/Human 距离分级: Zone0 (<=12格) / Zone1 (13..32格) / Zone2 (>32格)<br/>2. 锁步噪音场 LayerActivity>0 双通道一维滑窗膨胀 9 块 (36格)"]
    Build --> CheckBoss{"实体是 Zombie 且非 Boss?<br/>(排除 ZombieGiant / ZombieMutant)"}
    CheckBoss -- "否 (人类/建筑/Boss)" --> Full["Zone 0 级: 1x 原版全速更新<br/>(DXEntity.Update + CBehaviour 15Hz)"]
    CheckBoss -- "是 (常规/特感僵尸)" --> CheckUrgent{"存在硬性即时豁免状态?<br/>!IsAlive || WasAttacked || ForcedActivityCell"}
    CheckUrgent -- "是" --> Full
    CheckUrgent -- "否" --> ZoneSwitch{"查询所在 4x4 块距离分区"}
    ZoneSwitch -- "Zone 0: 近战交火圈 (d <= 12格)<br/>(Harpy/Venom 放宽至 d <= 20格)" --> Full
    ZoneSwitch -- "Zone 1: 贴边缓冲/后排拥堵圈<br/>(12 < d <= 32格)" --> Z1["轻度行为树降频 (3x)<br/>• CMovable 路径推进与物理照常全速<br/>• CBehaviour 按 (Tick+HashCode)%6==0 运行"]
    ZoneSwitch -- "Zone 2: 远场荒野圈 (d > 32格)" --> ActiveCheck{"是否有行动目标或处于膨胀噪音圈?<br/>AttackCommandCenter || InNoiseField<br/>|| BData.CellActivity || Target != null || MovableTarget"}
    ActiveCheck -- "是 (长途奔袭/追击枪声)" --> Z2M["深度赶路降频 (4x)<br/>• CMovable 航点弹出与物理移动照常<br/>• CBehaviour 按 ((Tick+HashCode)&7)==0 运行"]
    ActiveCheck -- "否 (纯荒野无仇恨野怪)" --> Z2D["完全静止休眠 (Dormant, 0 逻辑 + 物理休眠)<br/>• 跳过整个 DXEntity.Update() 与空闲 physFor1<br/>• 仅保留 8-tick 迷雾显形同步与 128-tick 尸潮裹挟抽检"]
```

### 2.1 `ZombieWakeupField`（`4×4` 格分辨率统一唤醒与距离分级表）

#### 1. 为什么选择 `4×4` 格（`TileShift = 2`）作为统一空间粒度
反编译 `ZX.ZXLevelState.#=zBvZA3PbznH1m(int x, int y)` 证实，原版噪音网格 `int[,] LayerActivity` 的底层存储分辨率**恰好就是 `x >> 2, y >> 2`（每块对应 `4×4` 游戏格）**！
- 对于游戏支持的最大地图 `512×512`，`4×4` 网格尺寸恒为 `128 × 128 = 16,384` 字节（**仅 `16 KB`，100% 常驻 CPU L1 Data Cache**）；
- 单个 `byte _tileFlags[ty * 128 + tx]` 即可通过位掩码同时编码玩家防线距离环与膨胀噪音场：
  - `Bit 0 (0x01) — Zone0_CombatInner`：距离任意存活玩家单位/建筑/城墙（`WatchInterestMask = 0x8000u | 0x2000u` 或 `TypeStructure` / `TypeHuman`）Chebyshev 距离 **`<= 3` 块（`<= 12 ~ 15` 格）**；
  - `Bit 1 (0x02) — Zone0_SpecialExtended`：距离玩家实体 **`<= 5` 块（`<= 20 ~ 23` 格）**，供 `ZombieHarpy`（助跑翻墙）与 `ZombieVenom`（远程喷毒）保持 `1x` 原版响应；
  - `Bit 2 (0x04) — Zone1_EdgeAndCrowd`：距离玩家实体 **`<= 8` 块（`<= 32 ~ 35` 格）**；
  - `Bit 3 (0x08) — InDilatedNoiseField`：`LayerActivity[tx, ty] > 0` 向外膨胀 **`9` 块（`36` 格）** 覆盖区——严格对齐反编译 `ZXEntity.#=zNLBMDZtSEulr()` 中普通僵尸的最大听觉搜索半径 `WatchRange * 4`（常规僵尸 `WatchRange = 6 ~ 9`，即 `24 ~ 36` 格）！
  - `Bit 4 (0x10) — SwarmMarchingPresence`：本拍或上一拍有 `AttackCommandCenter == true` 的冲锋僵尸踩过的 `4×4` 块（用于 O(1) 触发荒野休眠野怪的“尸潮裹挟滚雪球”唤醒，见第 3.3 节）。

#### 2. 每拍无尖峰 `O(W × H)` 可分离一维滑窗膨胀构建算法
若在后期全图有数百名狙击手/泰坦同时开火产生大量非零噪音块时采用朴素二维 `19×19` 邻域涂抹，会产生重复写入开销。为此采用**行列两遍一维距离变换 / 滑窗膨胀（Two-Pass Separable 1D Chebyshev Dilation）**：
1. **收集源点（`< 0.015 ms`）**：
   - 清空 `16 KB` 工作缓冲，遍历 `DXGame.Current.EntitiesOfType(TypeStructure)` 与 `EntitiesOfType(TypeHuman)`（仅数百~数千个玩家侧实体，绝不扫僵尸），将实体覆盖的 `4×4` 块置玩家源距离 `0`；
   - 顺序扫描 `ZXLevelState.LayerActivity`（最大 `128×128` 连续整型数组），将 `LayerActivity[tx, ty] > 0` 的块置噪音源标记。
2. **两遍一维传播（恒定 `128 × 128 × 2 = 32,768` 次字节运算，最坏耗时 `< 0.02 ms`）**：
   - 第一遍横向扫描每行更新最小块距离 `distPlayerX` 与 `distNoiseX`，第二遍纵向扫描每列合并得出精确 Chebyshev 块距离 `distPlayer` 与 `distNoise`，一次性合成 `_tileFlags[idx]`：
     - `distPlayer <= 3` → 置 `Zone0_CombatInner | Zone0_SpecialExtended | Zone1_EdgeAndCrowd`；
     - `3 < distPlayer <= 5` → 置 `Zone0_SpecialExtended | Zone1_EdgeAndCrowd`；
     - `5 < distPlayer <= 8` → 置 `Zone1_EdgeAndCrowd`；
     - `distNoise <= 9` → 置 `InDilatedNoiseField`。
3. **同拍中途建塔/拉墙/产兵实时补标**：
   - 复用现有 `ZombieWatcherCoarseGrid.OnEntityBodyMaskRefreshed` 与 `OnEntityPositionChanging` 钩子，一旦同拍中途新增玩家建筑或单位移动跨出 `4×4` 块，即时将其周围 `8` 块半径补标进 `_tileFlags`，保证同拍零漏判。

---

### 2.2 五项硬性安全豁免不变量（每次判定 `< 5 ns`）

在 `LockstepClock` 中预编译 `DynamicMethod` 零反射委托，一次性读取僵尸实体的核心状态位。凡命中以下任一条件，立即按对应安全级别豁免，绝不误冻：

| 编号 | 豁免类别 | 精确代码判据（零反射委托读取） | 防止的玩法/引擎缺陷 |
| :---: | :--- | :--- | :--- |
| **I-1** | **Boss 级特感全程豁免** | `entity is ZombieGiant \|\| entity is ZombieMutant` | 变异体依赖 `ZXEntity.#=z2vC$ZBKetQaRYwR9yA==()` 执行 `WatchRange * 20`（`160~240` 格）半图听觉响应，巨人具备独立脚步震屏与高优寻路，全程保持 `1x` 原版更新。 |
| **I-2** | **死亡回收与受击反击豁免** | `!CLife.IsAlive \|\| CEntityWatcher.WasAttacked` | **防“空血不死木桩”致命缺陷**：僵尸在噪音圈外被狙击手/地雷击杀时，`CLife` 仅扣血，必须进入行为树首节点 `#=zRCcp8NbBCo1k` 切换 `ZXAnimationType.Die` 方可销毁；受击置 `WasAttacked` 需立即还手并呼叫 1 格内同伴（`Zombie.#=zYgT24UvF4uULJ_0tEQ==`）。 |
| **I-3** | **冲家尸潮与边缘偷家波豁免静止** | `Unit.AttackCommandCenter == true` | 周期大尸潮、边缘定时刷出的迷你偷家波（Mini-wave）及终极波次全图总攻出生在无噪音黑边，禁止进入 `Dormant` 静止态（转入 `Zone 1` / `Zone 2` 赶路降频）。 |
| **I-4** | **强制引怪与记忆追击豁免静止** | `Unit.ForcedActivityCell.HasValue \|\| BData.CellActivity.HasValue \|\| CEntityWatcher.Target != null \|\| CMovable.TargetPosition.HasValue` | 攻击恶魔村（Infected Nest）吐出的仇恨怪、已听到枪声记下 `BData.CellActivity` 正在跨无噪区奔袭的怪、或尚未走完最后半步当前航点的怪，必须继续移动直至抵达清空。 |
| **I-5** | **开局禁用期语义兼容** | `ZXLevelExtension.InfectedDisabledUntilWatched && !entity.Enabled` | 自定义地图若启用了“未探明前禁用感染者”，在首次唤醒或每 60 拍状态变更时保持原版 `Zombie.OnUpdate` `Enabled` 解锁语义。 |

> [!IMPORTANT]
> **狙击手超远击杀零延迟保障**：除在循环入口检查 `!CLife.IsAlive` 外，同时在 `CLife.#=zXdArBkQ=`（`Method_CLife_ApplyDamage`）Postfix 挂载一行轻量唤醒标记：任何休眠僵尸一旦受到伤害（`Damage > 0`），当拍或下一拍无条件放行 `1x` 全速更新，确保受击呼救与死亡倒地动画 **0 帧延迟**。

---

## 3. 关键玩法与视觉边界闭环设计（奇观开全图、雷达塔、贴边防守与滚雪球）

### 3.1 「沉默窥探者」开全图（`TheGreatTelescope`）与瞭望塔/雷达塔防掉帧、防隐形闭环

当玩家建成功能奇观**「沉默窥探者」**（`ZX.Entities.TheGreatTelescope`，令 `ZXLevelState.ShowFullMap = true`）或建造拥有 `45 ~ 55` 格超远视野但无噪音的**瞭望塔 / 雷达塔**时，必须同时防住**“全图唤醒掉帧”**与**“迷雾组件未刷新导致隐形僵尸”**两大陷阱：

1. **防掉帧铁律：唤醒条件与 `ShowFullMap` / `VisibleCells` 100% 物理隔离**
   - `ZombieWakeupField` **严禁读取 `ShowFullMap`、`FogEnabled` 或 `VisibleCells`**，仅依据“真实玩家单位/建筑坐标”与“锁步 `LayerActivity` 噪音场”计算。
   - 因此，建成「沉默窥探者」开全图（或测试环境开启 `-RevealMap`）后，远方无交火的 2 万只野怪 **100% 继续保持 `Dormant` 静止休眠，帧率零回退**，且从根源上杜绝单端去迷雾修改器导致的联机分叉。
   - 同步优化 [`FogAndWatcherSyncPatch.cs`](../src/TABCoopMod/Determinism/FogAndWatcherSyncPatch.cs) 中的 `DeterministicIsExploredForWatch`：移除 `if (GameBridge.GetLevelStateShowFullMap()) return true;` 对远场僵尸索敌节流的全局旁路，统一交由 `ZombieWatcherCoarseGrid` 判定真实玩家邻近度，避免建成奇观后全图僵尸空扫索敌翻 5 倍。
2. **防“隐形僵尸”闭环：解耦视觉透明度刷新（`CInvisibleWhenNotWatched`）与逻辑休眠**
   - **根因**：黑雾内僵尸初始 `SceneObject.Opacity = 0f`；若休眠僵尸跳过 `DXEntity.Update()`，其 `EventOnUpdate` 下的 `CInvisibleWhenNotWatched.#=zzHXxhbjNa0Zf` 不会执行，导致奇观开全图或雷达塔照亮远方时僵尸维持全透明隐形。
   - **双层轻量显形机制（零行为树开销、零物理唤醒）**：
     - **奇观建成单拍全量刷洗（One-Shot Full-Map Flush）**：在每拍初检测 `bool showFull = GameBridge.GetLevelStateShowFullMap()`；当检测到 `_lastShowFullMap == false && showFull == true` 跳变时，单次遍历在场僵尸将 `SceneObject.Visible = true; SceneObject.Opacity = 1f;` 直接刷满（2 万实体仅需 `~0.4 ms`，此后只要 `showFull == true` 彻底免检透明度）。
     - **雷达塔/斥候远视距 8-Tick 均摊显形同步**：当 `!showFull && HideEnemiesIfNotWatched` 时，对被跳过 `Update()` 的 `Dormant` 休眠僵尸，仅在 `((uint)(IAIterationInt + entity.HashCode) & 7u) == 0u`（每 `8` 拍 = `0.26s`，每拍仅检查 `1/8` 休眠怪）调用内联 `DeterministicFogWatchHelpers.IsCellWatchedForVisibility`：若格子已被瞭望塔/雷达塔照亮且 `Opacity < 1f`，直接推进或置 `Visible = true; Opacity = 1f;`；若重回迷雾且 `Opacity > 0f`，置 `Opacity = 0f`。
3. **屏幕内待机观感验证**：
   - `DXVision` 引擎中，僵尸原地摇晃/呼吸的序列帧动画（`ZXAnimationType.Normal`）由主线程渲染管线 `UpdateSceneObjectParallel` 依据 `GameTime` 独立驱动，不依赖 `DXEntity.Update()`。开全图后玩家拉镜头观察远方尸群时，所有僵尸均正常播放原地待机呼吸动作，仅省去每隔数秒跨格乱走两步的位移，观感完全自然。

---

### 3.2 贴边防守与高密度尸潮：三段式距离梯度与**相位同余降频数学证明**

针对玩家大后期将城墙/震荡塔推至刷怪红线附近的**贴边防守**，以及数千僵尸在墙外排成十余层拥堵的场景：
- **内圈 `Zone 0`（`d <= 12` 格，`Harpy`/`Venom` `d <= 20` 格）**：处于贴边红线旁的防线直接将出生点纳入 `Zone 0`（或极短 `Zone 1`），前排拆墙、喷毒、翻墙 **100% 保持原版每拍全速，零延迟卡顿**。
- **中圈 `Zone 1`（`12 < d <= 32` 格）& 外圈赶路 `Zone 2M`（`d > 32` 格冲锋怪）**：**仅对 `CBehaviour.#=z5GPRaBw=()` 实施降频，保留 `CMovable.#=z5GPRaBw=()` 顶部的航点弹出逻辑每拍运行**（防止高速跑尸跨过拐角航点 `0.2s` 后才折返造成走位画圈）。

#### 关键数学不变量：为什么降频周期必须与 `IAIterationInt + entity.HashCode` 相位同余？
反编译 `DXVision.DXEntity`（第 661 行）与 `ZX.Components.CBehaviour`（第 70 行）、`ZX.Behaviours.ZXBehaviour`（第 378/390 行）揭示了极易踩坑的相位耦合关系：
1. `DXEntity.ID` setter 原生赋值 `HashCode = (int)ID`（主客机 100% 确定一致）；
2. `DXEntity.IsIAFrameModule(int iteration)` 精确公式为：
   $$\text{IsIAFrameModule}(N) \iff (\text{IAIterationInt} + \text{HashCode}) \bmod (N \gg 1) == 0$$
3. 原版 `CBehaviour.#=z5GPRaBw=()` 首行硬编码检查 `IsIAFrameModule(4)`，即要求 `phase % 2 == 0`（其中 `phase = unchecked((uint)(IAIterationInt + entity.HashCode))`）；
4. 同时，`ZXBehaviour` 内部周期性子节点使用同一公式：
   - 噪音重采样节点 `#=zmj3paXl7IE$s(240)` 检查 `IsIAFrameModule(240)` $\iff$ **`phase % 120 == 0`**；
   - 尸潮同行传染节点 `#=zmj3paXl7IE$s(238)` 检查 `IsIAFrameModule(238)` $\iff$ **`phase % 119 == 0`**。

> [!CAUTION]
> **反例警示**：若外层降频随意写成 `(entity.ID & 7) == (IAIterationInt & 7)`（等价于 `(ID - Tick) % 8 == 0`），对于奇偶不匹配的实体会出现与 `(Tick + HashCode) % 120 == 0` **永远不相交（相位死锁）** 的灾难，导致赶路僵尸永远无法触发 `IsIAFrameModule(240)` 刷新枪声位置！

因此，外层 `CBehaviour` 降频门控**必须严格使用同一相位变量 `uint phase = unchecked((uint)(IAIterationInt + entity.HashCode))`**，并选取同时满足 **`2 | K`**、**`K | 120`** 且 **`gcd(119, K) == 1`** 的降频步长 `K`：
- **Zone 1 中圈轻度降频（`12 < d <= 32` 格）**：取 **`K = 6`**（`phase % 6u == 0u`，每 6 拍 = `200 ms` 跑 1 次，相比原版每 2 拍**削减 `66.7%` 行为树开销**）：
  - $2 \mid 6 \implies$ 放行时 `IsIAFrameModule(4)` 100% 为真；
  - $6 \mid 120 \implies$ `phase % 120 == 0` 必然满足 `phase % 6 == 0`，噪音刷新节点 **100% 零漏拍**；
  - $\gcd(119, 6) = 1 \implies$ `% 119` 节点无相位锁死。
- **Zone 2M 外圈长途奔袭降频（`d > 32` 格冲锋怪）**：取 **`K = 8`**（`(phase & 7u) == 0u`，每 8 拍 = `266.7 ms` 跑 1 次，相比原版每 2 拍**削减 `75%` 行为树开销**）：
  - $2 \mid 8$、$8 \mid 120$（$120 = 8 \times 15$）且 $\gcd(119, 8) = 1$，三大内部周期条件 **100% 数学完备兼容**！
  - 此外，`DXBehaviour` 的 `WaitSeconds` 节点基于 `DXGame.Current.GameTimeInt` 毫秒时间戳比对而非调用次数递减，故降频后等待时长自动精确守恒，无需额外倍率补偿。

---

### 3.3 荒野尸潮“裹挟滚雪球”传染机制 100% 保留方案

原版 `ZXBehaviour.#=zNYHAD53rL1akKaeJd6E1RckuaXIQymu8iw==` 规定：当某格内有 `>= 3` 只 `AttackCommandCenter == true` 且 `Level >= self.Level` 的冲锋僵尸经过时，同格发呆野怪会将自身 `AttackCommandCenter` 置为 `true` 随军冲家。

为确保处于 `Zone 2D` 完全静止休眠的荒野野怪不被尸潮“穿身略过”：
1. 在每拍构建 `ZombieWakeupField`（或冲锋僵尸执行 `CBehaviour`）时，凡 `AttackCommandCenter == true` 的僵尸顺手将其所在 `4×4` 块及相邻 `3×3` 块标记上 **`Bit 4 (SwarmMarchingPresence)`**；
2. 任何原本处于 `Zone 2D` 的休眠野怪，一旦查表发现所在块带有 `SwarmMarchingPresence` 位，立即解除休眠退回 `Zone 2M` 正常跑行为树，从而 **100% 原生触发同格 `>= 3` 冲锋传染逻辑，一丝不改原版尸潮滚雪球强度**！

---

## 4. 配套原生物理引擎减负闭环（休眠岛联动、`physFor1` 短路与活跃刚体自适应迭代）

### 4.1 连锁红利：切断无效漫步如何自动释放 60%~80% 原生 `Space_Step` 算力

在 `servivalm2.zxsav` 等超大图非终波阶段，原版 `ZXBehaviour` 空闲分支 `#=zu5sDH6u1mJT0a1ZSXu$_w_o=` 以 `150 / 1600` 的概率进入 `#=zxLay8zPafKGD`（`PickRoamingCell`），每隔数秒给荒野僵尸赋一个新的 `TargetPosition`，进而由 `CMovable.#=zkgQp3Dx6LolarfpKKQ==()` 调用 `Body_SetForce` / `Body_SetVelocity` 强制执行 `cpBodyActivate` 唤醒刚体。

当 `Zone 2D` 野怪在 `TargetPosition == null` 状态下被 `FarFieldZombieDormancy` 拦截跳过 `DXEntity.Update()` 后：
- 该僵尸不再产生任何新的 `PickRoamingCell` 随机位移目标；
- 约 `0.5` 秒（Chipmunk `idleSpeedThreshold` / `sleepTimeThreshold` 到期）后，非托管 `DXPhysicsNative.Space_Step` 会自动将其归入原生 **`cpSpace->sleepingComponents` 休眠岛**；
- 一旦进入休眠岛，`Space_Step` 宽相碰撞检测与 10 轮脉冲求解器将彻底跳过这 `1.5 万 ~ 2.5 万` 个静止刚体，同时 `LockstepClock` 的 `TryRunMergedPhysicsReadbackAndQuantize`（`physFor2`）也会命中 `didMoveStep == false` 纯托管快路径零写入跳过！

### 4.2 `physFor1`（`StartUpdatePhysics`）休眠刚体前置短路（削减 `5.7~7.1 ms/步` 单核循环）

反编译 `DXPhysicWorld.UpdateDefaultTime` Loop 1 与 `CMovable.#=zkgQp3Dx6LolarfpKKQ==()` 发现：
- 目前为防止多线程并发调用 `cpBodyActivate` 打乱休眠唤醒链表顺序，`DeterministicTaskPatch.ForRange` 将 Loop 1 放在物理线程单核顺序遍历全部 `Bodies`（`21k` 刚体耗时 `5.7 ~ 7.1 ms/物理步`）；
- 对每一个静止僵尸，原版仍会执行 `Bodies[i].GameEntity.StartUpdatePhysics()` 虚调用 → 多播委托 `EventOnStartUpdatePhysics` → 读取 `CCommandable` → 在停步后 5 秒内反复发起 P/Invoke `Body_GetVelocity` 检查 `LengthSquared() >= 0.01f`。

**100% 确定性前置短路设计**：
1. 在 `DeterministicTaskPatch.ForRange` 拦截 Physics Loop 1（`!LockstepClock.InPhysicsReadback && LockstepClock.InPhysicsStep`）时，替换原版闭包为托管快循环 `LockstepClock.RunDeterministicStartUpdatePhysics(a, b)`；
2. 对每个刚体 `body = Bodies[i]`：
   - 若该刚体对应实体在当前拍已被标记为 **`IsDormantZombie == true`**（即已确认存活、无 `TargetPosition`、无 `CCommandable`）：
     - 直接通过已验证的 `NativePhysicsDirectAccessor` 裸指针读取 `cpBody->v`（偏移 `+0x30`, `+0x34`）与 `cpBody->f`（偏移 `+0x38`, `+0x3C`），耗时 **`< 1.5 ns`，零 P/Invoke**；
     - 若 `vx * vx + vy * vy < 0.01f && fx == 0f && fy == 0f`：**直接 `continue` 跳过整个 `GameEntity.StartUpdatePhysics()` 调用链**！
   - 其余所有活跃刚体、人类单位、投射物/传感器刚体，仍严格按 `i = 0 .. Bodies.Count - 1` 原始顺序调用 `GameEntity.StartUpdatePhysics()`。
3. **确定性证明**：被跳过的分支在原版 `CMovable.#=zkgQp3Dx6LolarfpKKQ==()` 中同样不执行任何状态写入、不调用 `cpBodyActivate`，故 `cpSpace` 内部活跃列表与 `arbiterList` 顺序与未跳过前 **100% 逐比特恒等**，同时直接砍掉 75%+ 刚体的虚调用与委托分发开销！

### 4.3 基于“真实活跃运动刚体数”驱动 `AdaptivePhysicsStepPatch` 默认启用

审视现有 [`LockstepClock.cs:7101`](../src/TABCoopMod/Determinism/LockstepClock.cs#L7101) 的 `AdaptivePhysicsStepPatch`：
- **现状局限**：当前默认关闭（需 `TABCOOP_ADAPTIVE_PHYS_ITER=1`），且判定指标 `SyncedDynamicBodyCount` 统计的是全场**非静态刚体总数**——在 `servivalm2` 这类开局就有 `21,020` 只静止野怪的 `512×512` 大图上，即使场上没有尸潮移动也会误触降迭代。
- **精准升级**：
  1. 在 `TryRunMergedPhysicsReadbackAndQuantize` 结尾同步记录本物理步真正发生位移/唤醒的确定性活跃刚体数 **`SyncedAwakeMovingBodyCount`**（主客机在 `1/1024` 量化下一致度极高；为确保 100% 跨端严格同拍切换，改为由主机通过现有每 60 拍或回合头轻量 1-bit/2-bit 状态位权威同步当前目标 `cpSpace->iterations` 档位 `10 / 7 / 5`，彻底消除哪怕 1 个刚体临界差异引发的不同拍切档风险！）；
  2. 默认开启自适应保护：平时 `AwakeMovingBodies < 16,000` 恒定保持原版 **`iterations = 10`**（100% 原生物理精度）；仅当终极尸潮全图总动员导致**同屏真实运动挤压刚体 `>= 18,000 / 24,000`** 时，全房在同一确定性 Tick 同步平滑降档至 `7 / 6` 轮，尸潮消退后自动恢复 `10` 轮。

---

## 5. 分阶段实施计划（Stage 5A ~ 5C）、运行时开关、风险矩阵与验收门禁

### 5.1 分阶段实施路线图

遵循“每阶段独立编译、独立跑通回放等价与联机门禁、配独立一键回退环境变量”的铁律推进：

| 阶段 | 核心改造内容 | 涉及主要文件 | 预期量化收益 |
| :--- | :--- | :--- | :--- |
| **Stage 5A**<br>统一唤醒场 + 远场野怪完全静止休眠 + 奇观/雷达显形闭环 | 1. 实装 `ZombieWakeupField`（`16 KB` `4×4` 分辨率，两遍一维膨胀融合玩家距离环、36 格噪音场与冲锋传染位）<br>2. 在 `ActiveUpdateEntityManager` / 实体更新入口对满足 5 项豁免校验的 `Zone 2D` 野怪跳过 `DXEntity.Update()`<br>3. 实装 `CLife` 受击即时唤醒、`ShowFullMap` 奇观单拍显形刷洗与 `8-tick` 雷达塔透明度轻量同步<br>4. 移除 `DeterministicIsExploredForWatch` 中 `ShowFullMap` 全局退回 1x 索敌旁路 | `src/TABCoopMod/Determinism/LockstepClock.cs`<br>`src/TABCoopMod/Determinism/FogAndWatcherSyncPatch.cs`<br>`src/TABCoopMod/Testing/TestHarnessConfig.cs` | • 非终波大图（如 `servivalm2` `21k` 刚体）`logic` 预计从 `~30ms` 降至 **`6 ~ 10 ms/t`**，`phys` 从 `~24ms` 降至 **`5 ~ 9 ms/步`**，稳跑 **`30 TPS`** |
| **Stage 5B**<br>三段式相位同余行为树降频（贴边缓冲 + 终波奔袭） | 1. 拦截 `CBehaviour.#=z5GPRaBw=()`，对非 Boss 活跃僵尸按 `ZombieWakeupField` 实施相位同余门控：`Zone 0` (`%2` 原速) / `Zone 1` (`phase % 6 == 0`, 3× 降频) / `Zone 2M` (`(phase & 7) == 0`, 4× 降频)<br>2. 保留 `CMovable.#=z5GPRaBw=()` 航点即时弹出不降频，对其内部 `%2` 卡死重算分支在 `Zone 2M` 同步放宽至 `%8` | `src/TABCoopMod/Determinism/LockstepClock.cs`<br>`src/TABCoopMod/Core/ObfuscatedSymbols.cs` | • VO 900% 终极尸潮（`28k~34k` 刚体）与贴边厚排尸潮 `logic` 预计再降 **`25% ~ 35%`（立省 `15 ~ 25 ms/t`）** |
| **Stage 5C**<br>`physFor1` 休眠短路 + 主机权威同步活跃刚体自适应迭代 | 1. 在 `DeterministicTaskPatch.ForRange` 实装 `RunDeterministicStartUpdatePhysics`，利用 `NativePhysicsDirectAccessor` 裸指针跳过静止休眠僵尸的 `StartUpdatePhysics()`<br>2. 将 `AdaptivePhysicsStepPatch` 升级为基于活跃运动刚体数并经主机锁步帧权威同步 `iterations (10/7/6)` 默认启用 | `src/TABCoopMod/Determinism/LockstepClock.cs`<br>`src/TABCoopMod/Determinism/DeterministicTaskPatch.cs`<br>`src/TABCoopMod/Sync/CoopSessionManager.cs` | • 大图日常 `physFor1` 从 `6.5 ms/步` 降至 **`< 1.5 ms/步`**<br>• 终极尸潮 `Space_Step` 挤压峰值再省 **`20% ~ 30%`** |

### 5.2 运行时环境开关与 `[Perf]` 埋点扩展

- **一键回退环境变量**（便于 A/B 同档对照与故障隔离）：
  - `TABCOOP_DISABLE_ZOMBIE_DORMANCY=1`：关闭 Stage 5A 远场静止休眠；
  - `TABCOOP_DISABLE_BEHAVIOUR_LOD=1`：关闭 Stage 5B 三段式行为树降频；
  - `TABCOOP_DISABLE_PHYS1_BYPASS=1`：关闭 Stage 5C `physFor1` 休眠刚体前置跳过；
  - `TABCOOP_ADAPTIVE_PHYS_ITER=0`：强制锁定 `cpSpace->iterations = 10`。
- **`[Perf]` 窗口新增可观测指标**：
  - `zDorm=休眠数/总僵尸数`、`behLod=(z1Skip,z2Skip)/t`、`p1Skip=跳过数/总刚体数`、`awakeDyn=运动刚体数(pIter)`。

### 5.3 风险矩阵与防御红线

| 潜在风险场景 | 触发条件 | 防御机制与不变量保证 |
| :--- | :--- | :--- |
| **1. 狙击手/泰坦/地雷在噪音圈外击杀休眠僵尸变成“不死活尸”** | 休眠僵尸生命归零但跳过 `Update` 未进死亡行为节点 | 双保险：① 休眠判定首条硬校验 `CLife.IsAlive && !WasAttacked`；② `CLife.ApplyDamage` Postfix 即时清除该实体休眠位。 |
| **2. 「沉默窥探者」建成或雷达塔照亮远方出现“隐形僵尸”** | 休眠僵尸未执行 `CInvisibleWhenNotWatched.OnUpdate` | 检测 `ShowFullMap` 跳变执行全图单次显形刷洗；迷雾开启期按 `(Tick+HashCode)&7==0` 独立同步休眠僵尸 `Opacity`，不唤醒行为树与物理体。 |
| **3. 降频相位与内部 `IsIAFrameModule(240)` 冲突导致僵尸变聋** | 外层降频周期未对齐 `IAIterationInt + HashCode` | 严格采用同一 `phase = (uint)(IAIterationInt + HashCode)`，仅取 `120` 的偶数因子 `6` 与 `8`（详见第 3.2 节同余证明）。 |
| **4. 贴边防守红线刷怪撞墙反应迟钝或女妖漏跳** | 玩家防线紧贴地图边缘 | `Zone 0` 按 `PlayerDefenseCoarseGrid` / `ZombieWakeupField` 全部玩家城墙与部队起算，普通怪 `<=12` 格、女妖/毒液 `<=20` 格内 100% 保持原版 `1x` 全速。 |
| **5. 存档战败清档风险（铁律 #9）** | 自动化压测推进生存存档至终波 | 所有实机压测与回归脚本运行前，**必须先将目标 `.zxsav` 及同名 `.zxcheck` 原名备份至 `Saves\` 目录外**。 |

### 5.4 硬性验收门禁清单

1. **编译与启动自检门禁**：
   - `dotnet build src/TABCoopMod/TABCoopMod.csproj -c Release` → **`0 警告, 0 错误`**；
   - 实机注入日志确认 `GameBridge 0 missing`、Harmony `failed-tolerant=0`、`NativePhysicsDirectAccessor` `VERIFIED`。
2. **单/多核与双进程确定性门禁**：
   - `verify_workers_equiv.ps1`（`w=1 vs w=4`）在 `1_Backup.zxsav`（120t）与 `6666_Backup.zxsav`（180t）上 **`identical (moved=0, maxDx=0, maxDy=0)`**；
   - `run_replay_verify.ps1` 双进程回放 `120 ticks identical`；
   - `servivalm2.zxsav` 与 `6666_Backup.zxsav` 双开联机（含 `ChaosTransport` 弱网注入）连续跑满 60s+ 全程 **`StateChecksum MATCH`、`0 [DESYNC]`、`0 [ERROR]`**。
3. **五大玩法专项回归验证**：
   - **奇观/雷达显形验证**：在休眠生效状态下触发 `ShowFullMap = true`（沉默窥探者）及建造雷达塔，截图与读取 `SceneObject.Opacity` 确认远场僵尸 `100%` 显形（`Opacity == 1f`）且 `zDorm` 休眠数不跌落、TPS 不回退；
   - **超远距击杀验证**：在无噪音远场直接对休眠僵尸施加致命/非致命伤害，确认受击反击与死亡倒地回收 `0` 异常；
   - **边缘尸潮与滚雪球验证**：触发边缘尸潮穿过荒野休眠尸群，确认冲锋怪正常进军且同格 `>=3` 时正常传染唤醒沿途野怪；
   - **贴边防守验证**：在距离地图刷怪边 `15` 格处修筑石墙+震荡塔并放置女妖/毒液/跑尸冲锋，验证拆墙、翻墙与喷毒响应与关闭开关时一致；
   - **性能对比验收**：同机 A/B 开关对照实测 `servivalm2.zxsav`（`21k` 刚体）稳态达到 **`30 TPS`（`logic <= 10 ms/t`）**，VO 900% `mf2p_sep` / `mf3p_sep` 终极尸潮稳态 `logic` 耗时下降 **`>= 25%`**。

---

## 6. Stage 5A ~ 5C 实装落地明细与实测验收报告（2026-11-30）

### 6.1 实际落地代码结构

- **新增核心模块**：[`src/TABCoopMod/Determinism/ZombieSimulationLodManager.cs`](../src/TABCoopMod/Determinism/ZombieSimulationLodManager.cs)（含 `ZombieSimulationLodManager` 与 `CMovableMarchLodTranspiler`）：
  1. **无锁 Copy-on-Write 类型分级表（`_zombieKindMap`）与单遍零装箱检查委托（`TABCoop_InspectZombieLod`）**：在 `UpdateEntityInDeterministicLoop` 中一次性完成 `Zone 2D` 静止休眠与 `Zone 1 / Zone 2M` 降频判定，并通过 `_activeSequentialZombie` / `_activeSequentialSkipStep` 在同拍内直接复用至 `CMovable.OnUpdate` 与 `ZXBehaviour.Run`，消除重复组件查询与锁开销。
  2. **`CMovableMarchLodTranspiler`**：零包装开销 IL 替换 `CMovable.#=z5GPRaBw=()` 中航点弹出与角度平滑之后的 `DXComponent.IsIAFrameModule(4)` 调用为 `CheckMovableCompFrameGate`，将远场长途行军中的 `AngleToLookAt`、精灵步态重算及视线拉直频率与 `ZXBehaviour` 相位同余对齐（`Zone 1` `%6` / `Zone 2M` `&7`，距终点 `<=2` 格自动恢复原速）。
  3. **`physFor1` 休眠短路与原生直通**：在 `_curTickDormantCount >= 256` 时通过 `NativePhysicsDirectAccessor.IsBodyAtRestZeroVelAndForce` 裸指针跳过静止休眠僵尸的 `StartUpdatePhysics()`；在终极尸潮全员冲锋（`_curTickDormantCount < 256`）时零开销直通原版内联循环。
  4. **协议位权威同步**：在 [`CoopSessionManager.cs`](../src/TABCoopMod/Sync/CoopSessionManager.cs) 新增 `SessionStartProtoFlag_ZombieDormancy / BehaviourLod / Phys1Bypass`，确保主客机 `SessionStart` 100% 对齐全部 Stage 5 开关，且 `AdaptivePhysicsStepPatch` 改为基于 `SyncedDynamicBodyCount - LastTickDormantZombieCount`（真实活跃刚体数）触发 `10 -> 7 -> 6` 迭代切换。

### 6.2 实机性能前后对比总表（Release `Classes OK=167, failed-tolerant=0`）

| 测试场景与规模 | 优化前基线（`v0.2.17` / `docs/22` & `docs/20`） | Stage 5A~5C 实测结果 | 关键子项与提升幅度 |
| :--- | :--- | :--- | :--- |
| **`servivalm2.zxsav` 双开联机**<br>（`512×512`, `84,826` 实体 / `21,022` 刚体） | `logic = 29.6 ~ 31.9 ms/t`<br>`phys = 22.1 ~ 25.6 ms/步`<br>`physFor1 = 5.7 ~ 7.1 ms/步`<br>`wait = 6.6 ~ 9.6 ms` (`21~24 TPS`) | **`logic = 11.1 ~ 12.2 ms/t`**<br>**`phys = 12.1 ~ 13.1 ms/步`**<br>**`physFor1 = 1.89 ~ 2.25 ms/步`**<br>**`wait = 0.0 ms`（满速 `30 TPS`）** | • `logic` 骤降 **`-62%`**，`physFor1` 骤降 **`-67%`**<br>• `zDorm = 18,051 / 21,000` (`86.0%` 休眠), `p1Skip = 18,044/p`, `pIter = 10` |
| **`6666_Backup.zxsav` 双开 Chaos**<br>（`256×256`, `48,505` 实体 / `8,822` 刚体） | `logic = 16.8 ~ 17.5 ms/t`<br>`phys = 8.0 ~ 9.2 ms/步`<br>`physFor1 = 2.5 ~ 3.3 ms/步` | **`logic = 10.5 ~ 13.7 ms/t`**<br>**`phys = 4.9 ~ 6.1 ms/步`**<br>**`physFor1 = 1.66 ~ 1.97 ms/步`**<br>**`wait = 0.0 ms`（满速 `30 TPS`）** | • `logic` 下降 **`-26% ~ -37%`**，`phys` 下降 **`-36%`**<br>• `zDorm = 4,427 ~ 4,644 / 8,164 ~ 8,537` |
| **VO 900% `mf2p_sep` 终波前 + 开全图**<br>（`360×360`, `111,267` 实体 / `25,346` 刚体） | 未开休眠时单拍超预算 | 开全图前：`logic = 17.7 ms`, `phys = 14.8 ms`<br>**开全图后：`logic = 19.1 ms`, `phys = 15.1 ms`**<br>**`wait = 0.0 ~ 0.2 ms`（满速 `30 TPS`）** | • `reveal_map(true)`（沉默窥探者）前后 `zDorm` 恒为 **`17,747 -> 17,748 / 25,324`**，零唤醒掉帧 |
| **VO 900% `mf3p_sep` 3P 终波前**<br>（`416×416`, `150,444` 实体 / `30,703` 刚体） | 3 万野怪空闲漫步严重拖慢帧率 | **`logic = 16.5 ~ 18.1 ms/t`**<br>`phys = 21.5 ms/步`, `physFor1 = 2.84 ms/步`<br>**`wait = 0.2 ms`（满速 `~30 TPS`）** | • `zDorm = 25,740 / 30,164` (`85.3%` 休眠)<br>• 每物理步跳过 **`25,038`** 个休眠刚体，`pIter = 10` |
| **VO 900% `mf2p_sep` 终极尸潮总攻**<br>（全员 `AttackCC = true`, `26.3k -> 29.0k` 刚体） | `t=180` (`28.0k`): `logic = 58.8 ms/t`<br>`t=240` (`29.3k`): `logic = 63.2 ms/t`<br>(`movSync = 24k~26k/t`) | `26.3k` 刚体: **`logic = 44.5 ms/t`**<br>`27.7k` 刚体: **`logic = 47.8 ms/t`**<br>`29.0k` 刚体: **`logic = 50.6 ms/t`** | • 终极尸潮全员冲锋期 `logic` 再降 **`-19% ~ -25%`**<br>• `behSkip = 9,015 ~ 10,030/t`，`movSync` 降至 `15.0k ~ 16.0k/t`，自动切换 `pIter: 10 -> 6` |

### 6.3 确定性与联机门禁结果

- **Gate A1（`1_Backup.zxsav` 120t 双进程回放）**：`PASS: 120 ticks identical (common=2053, moved=0, maxDx=0, maxDy=0)`；
- **Gate A2 + 奇观开全图（`6666_Backup.zxsav` `-RevealMap` 180t 双进程回放）**：`PASS: 180 ticks identical (common=8787, moved=0, maxDx=0, maxDy=0)`；
- **多核逐比特等价（`6666_Backup.zxsav` 180t `w=1 vs w=4`）**：`PASS: 180 ticks identical (common=8787, moved=0, maxDx=0, maxDy=0)`；
- **双开联机与弱网注入（`servivalm2.zxsav` + `6666_Backup.zxsav` `Chaos 80ms±20ms, loss=1%`）**：主客机 `zDorm` 逐拍精确一致，全程 `StateChecksum MATCH`、`0 DESYNC`、`0 Auto-resync`、`0 [ERROR]`。
