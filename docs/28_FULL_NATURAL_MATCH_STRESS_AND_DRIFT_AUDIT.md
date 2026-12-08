# 全自然长局高密指令压测方法、工具留档与 2P 执政官漂移基线报告

> 状态：2P 执政官模式（`archon2p`）已完成工具链搭建、`BOSS_INTENT` 首波缺陷定位修复及两次全自然对局时序取证；按既定节奏暂不推进 `mf2p`/`mf3p` 下一阶段，本文先对方法论、脚本/工具资产与实测漂移/重载基线做完整留档，供后续逐项修复参考。

---

## 1. 背景与测试方法论设计

### 1.1 问题背景
常规数十秒至数分钟的确定性回放（120~180 tick）或短时 `Chaos` 测试，能够高效守住单拍逻辑一致性，但难以充分暴露跨多游戏日、数万 tick、上百次波次与高并发操作叠加后的长尾问题（例如跨拍状态缓漂、连续 `ClientZombieKill` 触发条件、`L2 Auto-resync` 累积触发点、高密感染/破防下的 `ID COUNTER DRIFT` 与队列边界异常）。与此同时，手写脚本试图通过常规开局发育通关 80 天几乎不可维护，而依靠人工或视觉模型逐步降速暂停手操完一局成本与耗时极高。

### 1.2 核心架构原则（备用骨骼 + 自然时间 + 高频并发操作）
针对上述痛点，确立了**“预设开局战力与备用经济骨架 + 不催波自然全时长跑 + 双端高频指令注入 + 时序取证分析”**四位一体方法：

1. **预设开局狙击手与备用资源骨架（非平衡性约束）**
   - 从预先备好、通过确定性快照分发主客机的开局存档出发（当前 2P 执政官基线为 `coop_sniper_archon2p`，`80` 天生存图），配置约 `240` 名开局狙击手配合自动索敌清图与基础防线，并注入充足的备用资源、人口/食物/供电额度；
   - **明确不做资源均衡性校验**：资源池仅作为“能让自动化脚本毫无卡顿地持续执行建造、强建、撤回、拆除、修理、练兵、科技研发的备用环境”，不以常规发育经济模型作为本压测的断言条件。
2. **禁止主动推进地图时间或强催波次**
   - 全程**严禁调用** `trigger_final_swarm` 等强制触发波次或跳天数的作弊接口，让地图按原版时钟自然演化（日夜经济结算、野怪自然唤醒、周期波与最终波按原生调度自然触发），以 `16x` 等高倍速连续跑完整个自然对局，直到触发 `levelEnded=true`（胜利或指挥中心归零战败）或达到安全超时上限。
3. **双端高频并发混合指令注入**
   - 主、客机在自然运行期间每约 `1.2s` 现实时间并发注入混合 `NetCommand` 指令流，覆盖：单位移动（`unit`）、真实扣费建造（`realBuild`）、备用布局建造（`forceBuild`）、取消建造/命令（`undo`）、拆除建筑（`destroy`）、修理（`repair`）、兵营队列训练与退列（`train` / `cancelQ`）、驻塔/撤塔（`garrison`）、科技研发（`tech`）、市长选择弹窗处理（`mayors`）、倍速调节（`speed`）及同步暂停/恢复（`pauses`）。
4. **对原版机制的关键认知修正（避免错误建模）**
   - **生存模式无“移民列车入住等待”**：生存模式中住宅类建筑在建造完成的瞬间即生效人口与周期产出，不存在部分战役关卡中依赖火车的入住延迟；
   - **住宅金币产出不受电力直接制约，制约住宅建造与产出上限的是食物与工人**：电力主要用于支撑高耗能防御塔与工业建筑，而备用高耗能外围防线若未配套充足发电设施，中后期极易因整体掉电导致防御塔停摆进而自然崩盘（Run #2 即于 Day 59 因 `Eng=-220/-116` 掉电破防）。

### 1.3 为什么“开局作弊预设 + 高频注入”不会掩盖真实同步缺陷
只要预设部队、防线与备用资源是在开局即刻写入并通过统一快照同步给 Host 与 Client（双方共享比特一致的 `Tick 0` 世界快照），后续对局便与正常人类玩家游玩完全相同地运行于 `LockstepClock`、`DeterministicTaskPatch`、`StateHasher` 与 `NetCommand` 通道之上。高频自动清图 + 外围建造拆除/感染破坏 + 大规模交战反而比前期保守龟缩能更早、更密集地暴露并发操作与长程战斗中的同步隐患；唯一差异仅在于开局初始战力与资金冗余较高，不影响任何确定性逻辑路径的真实性。

---

## 2. 沉淀工具链与自动化资产清单

### 2.1 核心编排脚本：[`scripts/run_sniper_full_match.ps1`](../scripts/run_sniper_full_match.ps1)
统一的全自然对局压测、监控与时序取证总控脚本，已针对后续 `mf2p`/`mf3p` 扩展完成静态修复与报表细分：

- **主要 CLI 参数**：
  - `-Mode`：`archon2p` | `mf2p` | `mf3p`（默认 `archon2p`，自动匹配默认预设名 `coop_sniper_<mode>` 与 `2`/`3` 实例端口 `27901`..`27903`）；
  - `-SaveName`：自定义预设存档名；
  - `-SpawnMode` / `-Theme` / `-Seed` / `-FactorDuration` / `-TotalStarterSnipers`：当目标预设不存在且 `-CreatePresetIfMissing` 为 `$true` 时，自动从 Day 0 初始化备用资源与开局狙击手并立即将 `.zxsav` / `.zxcheck` 备份至 `D:\TAB_Saves_Backup\`；
  - `-SimSpeed`：目标运行倍速（默认 `16`，且循环监控在 Mayor 弹窗结束或重载后掉回 `1x` 时自动拉回目标倍速）；
  - `-MaxMinutes` / `-BootTimeoutSec` / `-LoadTimeoutSec`：安全时间窗与启/读档超时门槛（默认 `55m` / `70s` / `140s`）；
  - `-Chaos`：可选注入 `ChaosTransport` 网络延迟/丢包故障参数；
- **执行流程与内建取证**：
  - **阶段 1（防线布置与 Day 0 取证）**：连结主客机完成大厅读档与快照握手，部署外围防御/测压建筑并拍下 `01_setup_day0.jpg` 全景图；
  - **阶段 2（自然长跑与持续操作）**：不触碰波次时间控制器，持续每 `1.2s` 并发投喂 13+ 类指令，同时记录精确 `(tick, ms)` 样本并按 `survivalDaysToWin` 的 `35%` 与 `80%` 自动抓取 `02_mid_game.jpg` 与 `03_late_waves.jpg`，在自然结算（`levelEnded=true`）后输出终局截图；
  - **阶段 3（全量日志分析与 Markdown 时序报告）**：提取主、客机全部 `Reload & Resync Events`（`Auto-resync` / `Exporting Host snapshot` / `Receiving Snapshot` 等）、`Drift Events`（`HARD_DESYNC`、`MISMATCH`、`TRANSIENT`、`PROJ_DIFF`、`SOFT_AGGRO`、`SOFT_POS`、`ID_DRIFT`、`DRIFT_ONSET`、`CLIENT_KILL`、`ASYNC_ALIGN`）以及报错列表（**已区分 `NonCancelQ` 真实异常与 `CancelQueuedOrder` 陈旧队列异常**），落盘为 `reports/full_match_<mode>_<timestamp>.md`。
- **脚本内已固化修复的工程细节**：
  - 修复了多阵营预设创建分支中的 PowerShell `$pid` 只读自动变量赋值错误（已改为 `$plId`）；
  - 区分统计 `[ERROR]` 中的 `CancelQueuedOrder` 与 `NonCancelQ` 真实错误，防止真报错被大量取消空队列堆栈挤出报告上限；
  - 规避了 PowerShell 逗号 `,` 优先级高于 `+` 的坐标数组拼装陷阱与 `Hashtable` 字符串插值格式化问题（已在 Run #2 前修复并验证输出格式正常）。

### 2.2 其他配套脚本、控件与档案位置

| 类别 | 名称 / 路径 | 职责与用途 |
| :--- | :--- | :--- |
| **场景预验脚本** | [`scripts/verify_sniper_archon2p_scenario.ps1`](../scripts/verify_sniper_archon2p_scenario.ps1) | 2P 执政官狙击手预设存档与基础操作链路专项验证脚本 |
| **ControlServer 只读进度字段** | [`src/TABCoopMod/Testing/ControlServer.cs`](../src/TABCoopMod/Testing/ControlServer.cs) | `game_state` 新增返回 `colonyDay`、`colonyHour`、`survivalDaysToWin`，精确映射 Tick 与游戏日历/胜负进度 |
| **ControlServer 预设注入动作** | `test_grant_resources` / `test_spawn_units` / `place_building` / `list_entities` / `tower_garrison` / `capture_panorama` / `map_metrics` / `set_game_speed` | 供外部测试编排器注入备用资源与部队、读取实时态势、自动截全景与采集指标 |
| **目录外原名存档备份** | `D:\TAB_Saves_Backup\coop_sniper_archon2p.zxsav` & `.zxcheck` | 受《They Are Billions》战败自动 `File.Delete`（连删主档/`_Backup`/`_Crash`/`.zxcheck` 并通知 Steam Cloud `Forget`）制约，测试前必须保留目录外原名备份并在运行后写回 |
| **2P 执政官基准报告** | [`reports/full_match_archon2p_20261208_141749.md`](../reports/full_match_archon2p_20261208_141749.md)（Run #1）<br>[`reports/full_match_archon2p_20261208_143854.md`](../reports/full_match_archon2p_20261208_143854.md)（Run #2） | 完整保留两轮自然长局的逐事件时序表、主客机统计摘要、报错采样与 `reports/full_match_archon2p_shots/` 全景截图 |

---

## 3. 已完成修复验证：`BOSS_INTENT` 首波漂移根除（`IA t=2514`）

在早先启动预设全长局前，压测曾稳定在游戏极早期（`IA t=2514`）遇到 `ZombieMutant`（`9063091133885794201`）触发的 `BOSS_INTENT` / `BossFastSync` 漂移。通过诊断定位并在正式压测前完成根治，且已全面清理所有临时 `[DIAG-HARPY]` / `[DIAG-M6]` 探针代码：

- **定位根因**：
  1. `ExecuteScheduledBossIntent` 将 Host 较早捕获拍（`captureTick`）的 `TargetOrigin`（如 `t=2512` 时的 `(224.9990, 229.0146)`）直接与 Client 已经仿真推进至下一拍的当前坐标（如 `t=2513` 时的 `(225.3008, 229.3154)`）直接计算距离（`dist=0.4261 >= 0.35f`），实际上两端在 `t=2511..2513` 本就完全一致，却被误判超限并强制把 Client 回拉 1 拍，反而人造破坏了锁步；
  2. `DrainHostBossFastSyncQueue` 历史缓冲仅存 `PointF`，缺少同拍生命值与索敌状态对齐比较，会误覆写包抵达后的正常伤害结算与换标。
- **修复落点**：
  - [`src/TABCoopMod/Patches/WorldSpawnSchedulePatches.cs`](../src/TABCoopMod/Patches/WorldSpawnSchedulePatches.cs)：新增 64 拍 `BossTickSnapshot` 环形缓冲（`RecordBossTickSnapshot`），令 `CommandId = captureTick`；Host 侧直接提前返回（以自身为参考权威）；Client 侧按同 `captureTick` 计算相对差值（`histDx` / `histDy`）并据此门控 `TryAlignEntityCombatAndMoveTarget`。
  - [`src/TABCoopMod/Sync/CoopSessionManager.01_StateAndReset.cs`](../src/TABCoopMod/Sync/CoopSessionManager.01_StateAndReset.cs)、`04_TurnLoopAndFastSync.cs`、`06_AsyncAlignDrain.cs`：双端于每拍结束接入 `RecordBossTickSnapshot(completedTick)`，并将 `_bossPosHistory` 升级为 `BossHistEntry`（含 `Pos`、`Life`、`IsAlerted`、`TargetEntityId`）以支持同拍精确对比。
- **回归验证结果**：
  - 修复上线前经连续两次独立实机复验突破 `t=2711+` / `t=2774+` 均 **0 触发**；
  - 随后的两次完整自然长局（Run #1 `72,771 ticks` 与 Run #2 `113,335 ticks`）中 **再未出现任何 `BOSS_INTENT` / `BossFastSync` 漂移**，且 Run #2 在 `Day 0..Day 20`（前 `36,300` 拍）保持全程零漂移、零重载。

---

## 4. 2P 执政官（`archon2p`）自然全长局实测数据总览

### 4.1 两轮压测总览对比（均基于洁净无探针 Release `v0.3.1` 产物，`31/31` L1 单测通过）

| 指标 | Run #1（初期无加固围墙+内圈含测试帐篷） | Run #2（8震荡塔 + 8处决塔 + 44石墙加固，移除内圈易感染帐篷） |
| :--- | :--- | :--- |
| **报告文件** | [`full_match_archon2p_20261208_141749.md`](../reports/full_match_archon2p_20261208_141749.md) | [`full_match_archon2p_20261208_143854.md`](../reports/full_match_archon2p_20261208_143854.md) |
| **终局状态与自然停止原因** | `Natural levelEnded=true (endStatus=2)`, `aliveCC=0`（Day 39 外围帐篷连环破防） | `Natural levelEnded=true (endStatus=2)`, `aliveCC=0`（Day 59 电网欠压 `Eng=-220/-116` 防御停摆失守） |
| **对局跨度 / 实际时长 / 均速** | `Tick 31 -> 72771`（`Day 39 / 80 22h`），`1066.8s`（均速 `68.2 TPS`） | `Tick 29 -> 113335`（`Day 59 / 80 15h`），`1372.7s`（均速 `82.5 TPS`，峰值 `112 TPS`） |
| **并发注入总指令量** | `unit=698, realBuild=557, forceBuild=95, undo=56, destroy=26, repair=138, train=458, cancelQ=114, garrison=30/28, tech=85, mayors=3, speed=62, pauses=19` | `unit=912, realBuild=776, forceBuild=129, undo=145, destroy=18, repair=179, train=516, cancelQ=64, garrison=39/36, tech=112, mayors=3, speed=82, pauses=25` |
| **Host 核心计数** | `Errors=105, MATCH=36, Resyncs=1, HardDesync=0, Mismatch=0, Transient=20, Proj=0, SoftAggro=1, SoftPos=0, IdDrift=1, ClientKills=33, AsyncAlign=0` | `Errors=63 (NonCancelQErrors=0), MATCH=41, Resyncs=1, HardDesync=0, Mismatch=0, Transient=58, Proj=0, SoftAggro=0, SoftPos=1, IdDrift=0, ClientKills=18, AsyncAlign=0` |
| **Client 核心计数** | `Errors=105, AsyncAlign=6` | `Errors=63, AsyncAlign=0` |
| **最先完全洁净无漂移区间** | `Tick 0..2340` | **`Tick 0..36300`（整整 20 个游戏日！）** |
| **重载后洁净长稳区间** | `Tick 9107..71880`（跨 35 天、超 `6.2 万` 拍 0 新漂移） | `Tick 59675..112800`（跨 29 天、超 `5.3 万` 拍 0 新漂移） |

---

### 4.2 Run #1 关键时序漂移与重载明细（[`141749.md`](../reports/full_match_archon2p_20261208_141749.md)）

| 游戏日 | Tick | 墙上时间 | 事件类别 | 关键内容与观测数据 |
| :--- | :--- | :--- | :--- | :--- |
| 开局 | `0` | `14:18:16~22` | `Snapshot` | 主机导出并广播初始快照 `585,373 bytes`（18 chunks, `seed=-1527246530`, `idCounter=4611440910351525388`），客机完成加载对齐 |
| — | `0..2340` | — | `CLEAN` | 双端同步推进零漂移 |
| `D01 08h` | `2400` | `14:19:34~35` | `DRIFT_ONSET` + `TRANSIENT` | 客机报告 `[DriftOnset] EntityId=8648577136740794394, Type=ZombieMediumB, Pos=(247.539,238.745), MaxDelta=0.3115, Drifted001=69, Rms=0.0954`；主机同步报 `TRANSIENT STATE DRIFT (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=1)` |
| `D01 11h..D04 11h` | `2640..8040` | `14:19:39..14:21:30` | `TRANSIENT` / `CLIENT_KILL` / `ASYNC_ALIGN` | 持续产生 `TRANSIENT` 至 `streak=95`（并发出现 `Life=True Aggro=True Entity=True(d=2..16) CoarseDiff=True`）；累计触发 `33` 批 `ClientZombieKill`；客机于 `t=3120` 触发 `AsyncStructAlign(infAligned=1)`，并于 `t=3240 / 3480 / 4320 / 5160 / 8160` 触发 5 次 `AsyncEconAlign`（`t=3240 Gold=+30 Stone=+3`，中间三次 `Gold=-5`，`t=8160 Stone=-49 Iron=-46 Oil=-50`） |
| `D04 12h` | `8160` -> `9107` | `14:21:31~46` | **`L2 Auto-resync`** | 主机报 `L2 Auto-resync triggered after PosDrift(2) at Tick 8160 (MaxDelta=6.3128, NearD2=49, NearD5=679)` -> 重载并广播 `1,092,747 bytes`（34 chunks），主客机于 `tick=9107` 恢复齐步 |
| `D05..D39` | `9107..71880` | — | `CLEAN` | **连续 35 天（超 6.2 万拍）0 新漂移、0 重载、0 异步对齐** |
| `D39 11h` | `71940` | `14:37:08.580` | **`ID_DRIFT`** + `SOFT_AGGRO` | `ID COUNTER DRIFT at Tick 71940: Host=4611440910351525388, Client(2)=4611440910351525389, delta=-1`（客机多递增 1 次 synced ID）；同拍出现 `SOFT AGGRO/POS DRIFT (AggroCount=194/194; Life/Entity/Proj/Econ/Coarse MATCH, mode=async_align)` |
| `D39 22h` | `72771` | `14:37:21` | `END` | 外围压测帐篷连环破防感染引发指挥中心被毁，自然结束（`endStatus=2, aliveCC=0`） |

---

### 4.3 Run #2 关键时序漂移与重载明细（[`143854.md`](../reports/full_match_archon2p_20261208_143854.md)）

| 游戏日 | Tick | 墙上时间 | 事件类别 | 关键内容与观测数据 |
| :--- | :--- | :--- | :--- | :--- |
| 开局 | `0` | `14:39:24~39` | `Snapshot` | 主机导出并广播初始快照 `585,214 bytes`（18 chunks, `seed=1958118793`, `idCounter=4611440910351525388`），客机完成加载对齐 |
| `D00..D20` | `0..36300` | — | `CLEAN` | **连续 20 个游戏日、36,300 拍 0 漂移、0 重载、0 ClientKills** |
| `D20 04h` | `36360` | `14:50:18.293` | `SOFT_POS` | 主机首次触发 `SOFT POS DRIFT Client(2) at Tick 36360 (Life/Aggro/Entity/Proj/Econ MATCH! CoarseDiff=True, mode=async_align)` |
| `D20 09h` | `36720` | `14:50:23.527` | `DRIFT_ONSET` | 客机报告 `[DriftOnset] First observed pos drift at Tick=36720: EntityId=7833920026326335557, Type=ZombieWeakC, Pos=(325.372,236.958), MaxDelta=0.2229, Drifted001=31, Rms=0.0755` |
| `D20 13h..D29 16h` | `37020..53460` | `14:50:27..14:54:08` | `TRANSIENT` + `CLIENT_KILL` | 触发 `56` 条连续 `TRANSIENT STATE DRIFT`（`streak=1..275`，均呈 `Aggro=True, CoarseDiff=True`，间歇出现 `Life=True, Entity=True(d=1..4)`），其间产生 `16` 批 `ClientZombieKill` |
| `D29 19h` | `53640` -> `59675` | `14:54:11~25` | **`L2 Auto-resync`** | 主机触发 `L2 Auto-resync triggered after PosDrift(2) at Tick 53640 (MaxDelta=3.8072, NearD2=15, NearD5=296)` -> 重载并广播 `801,803 bytes`（25 chunks），主客机于 `tick=59675` 完成同步重入 |
| `D30..D59` | `59675..112800` | — | `CLEAN` | **连续 29 天（超 5.3 万拍）0 新漂移、0 重载、0 ClientKills** |
| `D59 09h..12h` | `112860..113100` | `15:03:35~40` | `DRIFT_ONSET` + `TRANSIENT` + `CLIENT_KILL` | `ZombieWeakB Id=9127956748508856344 Pos=(269.321,240.512) MaxDelta=0.7492 Drifted001=4 Rms=0.4763` + `TRANSIENT (streak=1..5, Life=True Aggro=True Entity=True d=3..4 CoarseDiff=True)` + `2` 批 `ClientZombieKill` |
| `D59 15h` | `113335` | `15:03:43` | `END` | 防线供电跌负（`Eng=-220/-116`）后指挥中心失守，自然战败（`endStatus=2, aliveCC=0`，全程 **`NonCancelQErrors=0`**） |

---

## 5. 待排查与后续修复参考清单

以下为两轮自然全长局明确暴露出的真实缺陷与场景改善点（按影响优先级排序，作为后续修复工作直接输入）：

1. **[P1] 普通僵尸早期位移微偏引发的 `Aggro=True, CoarseDiff=True` 长期漂移链（最终诱发 `L2 Auto-resync`）**
   - **现象特征**：Run #1 起于 `Tick 2400 (D01 08h)` 的 `ZombieMediumB (MaxDelta=0.3115)`；Run #2 在历经 20 天洁净运行后于 Day 20 迎敌期（`Tick 36360` `SOFT_POS` -> `Tick 36720` `ZombieWeakC MaxDelta=0.2229`）暴发并持续 `275` 帧 `streak`（`Aggro=True, CoarseDiff=True`）。两轮均由 `L2 Auto-resync` 彻底洗清并在随后 30~35 天保持完全零漂移，且全程未再出现早期 Boss 意图错配或硬 desync。
   - **排查方向**：聚焦普通僵尸巡逻/交战前夕首个 `SOFT_POS` 与 `[DriftOnset]` 实体在物理推挤、粗网格（`ZombieWatcherCoarseGrid` / `CoarseDiff`）更新拍序或 A*/转向意图上的微差放大机制。
2. **[P2] 高压防线被破防/连续感染时的 `ID COUNTER DRIFT`（`delta=-1`）**
   - **现象特征**：Run #1 `Tick 71940 (D39 11h)` 记录 `Host=4611440910351525388` vs `Client=4611440910351525389`（Client 多消耗 1 个 synced Entity ID）与同拍 `SOFT AGGRO/POS DRIFT`。
   - **排查方向**：审计建筑/单位被感染转化、破防批量生成新单位及异步结构对齐前后，是否有某个非锁步路径或视觉/补救分支意外消耗了 `_syncedEntityIdCounter`。
3. **[P3] `CancelQueuedOrder` 陈旧队列槽位越界 `[ERROR]`**
   - **现象特征**：[`src/TABCoopMod/Commands/NetCommand.cs`](../src/TABCoopMod/Commands/NetCommand.cs) 中 `ExecuteCancelQueuedOrder` 在生产队列已经于先发指令与执行拍之间自然耗尽或被取消后，仍调用 `GameBridge.CancelQueueSlotObject(cmdComp, netCmd.QueueSlotIndex)`，分别在 Run #1 与 Run #2 刷出 `105` 条与 `63` 条 `[ERROR]` 日志（Run #2 除该项外真实异常 **`NonCancelQErrors=0`**）。
   - **修复方案**：在 `ExecuteCancelQueuedOrder` / `CancelQueueSlotObject` 前增加队列当前长度与索引合法性检查，越界时作为无害过期指令直接忽略并返回，避免无意义异常处理与日志污染。
4. **[P4] 预设场景后续补强与待续模式路线（暂缓执行）**
   - 若后续需要无断电稳跑至 `Day 80` 通关全波次，可在脚本阶段 1 外圈防线补足供电建筑余量（消除 Day 59 级 `Eng=-220/-116` 掉电崩溃）；
   - 按用户当前指令，现阶段先止步于 2P 执政官报告整理与工具归档，待后续完成上述 P1~P3 诊断修复后，再启用 `run_sniper_full_match.ps1 -Mode mf2p` 与 `-Mode mf3p` 验证独立基地全长局自然压测。
