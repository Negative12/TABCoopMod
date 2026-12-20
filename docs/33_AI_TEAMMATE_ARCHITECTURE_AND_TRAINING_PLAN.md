# 33 — AI 队友分层架构、裁决式简化训练引擎与云端流水线设计方案

> **整理日期**: 2026-12-15（**进度更新**: 2026-12-20）
> **参考基线**: `TABCoopMod v0.3.10+`（Release 0 警告 0 错误，C# 离线单测 `161/161` 通过，Python 离线单测 `59/59` 通过，`GameBridge 0 missing (verified=560)`，Harmony `Classes OK=359, failed-tolerant=0`）
> **性质与状态**: **架构定稿 + 离线训练引擎 / 原版数值审计 / 静默实机 Python 驱动已落地**（工作区位于 [`ai_trainer/`](../ai_trainer/README.md)；C# `TABCoopMod.AiSidecar` 伴生进程与虚拟 AI 席位正式集成待后续推进）
> **关联文档**: [`02_ARCHITECTURE_DESIGN.md`](02_ARCHITECTURE_DESIGN.md)、[`04_NETWORK_PROTOCOL.md`](04_NETWORK_PROTOCOL.md)、[`06_PROJECT_STATUS.md`](06_PROJECT_STATUS.md)、[`07_TESTING_AND_MCP.md`](07_TESTING_AND_MCP.md)、[`14_MULTI_FACTION_MODE_DESIGN_AND_ROADMAP.md`](14_MULTI_FACTION_MODE_DESIGN_AND_ROADMAP.md)、[`16_ZOMBIE_PROMOTION_BTK_AND_DENSITY_OPTIMIZATION.md`](16_ZOMBIE_PROMOTION_BTK_AND_DENSITY_OPTIMIZATION.md)、[`22_PERF_BREAKDOWN_AND_BOTTLENECK_ANALYSIS_20261130.md`](22_PERF_BREAKDOWN_AND_BOTTLENECK_ANALYSIS_20261130.md)

---

## 第 1 章：项目目标、核心矛盾与总体架构选型

### 1.1 玩法定位与目标场景

在 `TABCoopMod` 现有的 **独立基地模式（Multi-Faction Mode，主场景）** 与 **执政官模式（Archon Mode，辅助分工场景）** 基础上，引入无需启动额外游戏客户端的 **低开销、高泛化本地 AI 队友**：

1. **单人 + 1~2 名 AI 队友（离线合作开局）**：单名玩家无需组队等待，即可直接开启 `2P (360×360)` 或 `3P (416×416)` 多基地合作生存局，体验多基地会师、市场跨阵营贸易、功能奇观众筹、联机扩展科技树（`CoopTech`）与多路尸潮联防。
2. **2 名真人 + 1 名 AI 队友（混合联机补位）**：在 Steam P2P 或局域网房间中补齐第 3 号阵营席位；或当真人队友中途掉线且一时无法重连时，允许房主在 `DisconnectNoticeOverlay` 选择由 AI 临时托管其基地防线。
3. **类真人协同交互体验**：
   - **地图信号响应**：监听现有协议中的 `PacketType.TacticalPing (0x41)`，真人玩家在某隘口打信号时，AI 可派遣机动小队前往协防或联合推进；
   - **经济与奇观互动**：根据真人队友经济压力与众筹面板状态，主动发起 `TransferResource (Type=9)` 资源援助或 `WonderContribute (Type=10)` 奇观出资；
   - **可视化焦点同步**：AI 每次切换关注扇区或建造区域时，同步广播虚拟的 `AllyCursorAndCamera (0x40)`，让真人玩家在小地图和场景覆盖层（`AllyOverlayRenderer`）中直观看到 AI 队友当前的运营/作战焦点。

---

### 1.2 三大核心技术矛盾与工程解法

| 核心矛盾 | 若采用天真方案的后果 | 本方案的工程选型 |
| :--- | :--- | :--- |
| **1. 性能与帧同步矛盾**<br>后期 900% 尸潮 `DedicatedSimWorker` 单核预算已贴近 `33.3ms`（30Hz），且跨机浮点推理存在非确定性 | 在游戏模拟线程内同步调用神经网络会直接拖垮 TPS；若主客机各自跑模型推理，微小浮点差异将引发立即 Desync | **Host 单端异步伴生进程（Sidecar）+ `NetCommand` 回注**：AI 运行在独立进程 `TABCoopMod.AiSidecar.exe`（绑定空闲 CPU 核或闲置 GPU），每 `0.5~1.5s` 异步推理一次，输出标准 `NetCommand` 注入房主锁步队列统一广播。对游戏 TPS 损耗 **`< 0.15 ms/tick`**，跨机 **100% 零失步**。 |
| **2. 随机地图泛化与“一格漏怪雪崩”矛盾**<br>TAB 具有极端的指数级感染链（墙少封 1 格、电网断 1 格、建筑堵死兵营、前期噪音引爆恶魔村 = 直接灭团） | 让低参数小模型端到端输出 `(x, y)` 建墙坐标或接管单位寻路，因神经网络的统计近似性，在未知随机地形窄口上必然漏缝或卡死 | **分层混合架构（Hierarchical Hybrid AI）**：<br>• **底层（0 参数确定性 C# 算法）**：负责区块/隘口拓扑提取、100% 严丝合缝封口摆墙、棋盘格不堵路建房、电网续接、原版确定性 A* 寻路与无伤拉扯/一键上塔。<br>• **高层（`< 5 MB` 结构化图注意力 ONNX 小模型）**：仅在坐标无关的**区块-隘口语义动作空间**做宏观经济与兵力调度决策，天然具备旋转/平移泛化能力。 |
| **3. 0 人类数据起步与训练速度矛盾**<br>原版引擎强耦合 D3D9 与 Chipmunk2D，静默 `20x` 倍速跑完一局仍需 `5~8 分钟`，无法在真游戏内直接从零跑几万局纯强化学习 | 靠人工手打几百局录数据成本过高；直接在真游戏里裸跑 PPO 需数千小时，调一次奖励函数就要等数天 | **“真游戏导出静态地形 + 矢量化裁决式简化引擎 + Colab 云端训练”闭环**：<br>本地 5 分钟从真游戏导出 `10,000` 张真实随机种子的地形/资源/僵尸网格；在 Google Colab GPU 上用 PyTorch 矢量化运行**允许可控误差（域随机化）的区块级裁决式简化引擎**（`>2,000 局/秒`），1~2 小时完成 **MCTS 前瞻合成数据 + Masked PPO 训练**，导出 `.onnx` 回传本地。 |

---

### 1.3 全系统架构总览（离线云端训练态 + 在线联机运行态）

```mermaid
flowchart TD
    subgraph Cloud["阶段一：离线数据生成与 Google Colab 云端训练流水线"]
        MGen["本地真游戏地图批量导出器 (ZXLevelGenerator + MultiBaseMapGenerator)"] -->|"导出 10,000 张 .tabmap.bin 至 Google Drive"| Topo["离线拓扑预处理器 (提取 20~36 个区块与天然隘口无向图)"]
        Topo --> Sim["Colab GPU 矢量化裁决式简化引擎 (Δt=1h, 8h 经济 + BTK/AOE/噪音/雪崩 + 域随机化)"]
        Sim -->|"路径 A: MCTS 前瞻搜索 / 开源大模型蒸馏"| Synth["高质量合成专家轨迹库 (含破口回滚纠错样本)"]
        Synth -->|"行为克隆 (BC) 冷启动"| Policy["B1 轻量图注意力策略网 (0.5M~1.2M 参数)"]
        Sim <-->|"路径 B: 4096 并行环境 Masked PPO + 随机队友画像"| Policy
        Policy -->|"导出 FP32/INT8 权重 (< 3 MB)"| Onnx["tab_teammate_policy.onnx"]
    end

    subgraph Runtime["阶段二：在线联机零 TPS 侵入运行闭环 (仅 Host 单端运行 Sidecar)"]
        Game["TheyAreBillions.exe (Host 主进程: MainThread + DedicatedSimWorker 30Hz)"] -->|"每 30 ticks 帧末拷贝紧凑二进制快照 (~6 KB, <0.12ms)"| Pipe["Named Pipe 本地进程间管道"]
        Pipe --> Sidecar["TABCoopMod.AiSidecar.exe (独立空闲核伴生进程)"]
        Onnx -.->|"加载模型"| Brain["ONNX Runtime 宏观策略推理 (~2ms) -> (MacroAction, Target)"]
        Sidecar --> Geo["确定性空间几何与微操执行器 (隘口墙线 / 住宅电网棋盘 / 噪音风筝 / 一键上塔)"]
        Sidecar --> Brain
        Brain --> Geo
        Geo -->|"翻译为携带 PlayerId=aiSlot 与显式 ExecutorEntityIds 的指令"| CmdBack["IPC 指令回传队列"]
        CmdBack --> Gate["CoopSessionManager 锁步回合门控 (TurnInputBroadcast 0x21 / SymmetricTurnInput 0x24)"]
        Gate -->|"Host 与全体真人 Client 确定性同步回放"| Exec["CommandExecutor (全端 100% 一致)"]
    end
```

---

## 第 2 章：游戏内虚拟 AI 席位与零侵入锁步接入（Mod 侧设计）

严格遵守 `AGENTS.md` 五大铁律：**所有 AI 改变游戏世界的操作 100% 走携带显式 `ExecutorEntityIds` 的 `NetCommand`**，绝不直接改写内存状态。

### 2.1 虚拟席位（Virtual AI Seat）与会话生命周期

1. **席位模型扩展（[`INetworkTransport.cs`](../src/TABCoopMod/Networking/INetworkTransport.cs) & [`CoopLobbyWindow.cs`](../src/TABCoopMod/UI/CoopLobbyWindow.cs)）**：
   - 在 `PeerInfo` 中新增：
     - `public bool IsAiBot { get; set; }`
     - `public byte AiPersona { get; set; }`（`0 = 均衡协同`, `1 = 铁桶防守/优先众筹`, `2 = 激进清图/资源输血`）
   - **单人免联机直开（`VirtualSoloCoop`）**：当玩家在联机大厅不创建外部网络监听或仅一人在房时，点击空席位的 **`+ 添加 AI 队友`** 即可挂载 1~2 个虚拟 `PeerInfo`（分配 `PlayerId = 2/3` 及对应 `FactionSlot = 2(绿)/3(橙)`，`IsReady = true`）。若房间内无其他真人客机，传输层自动使用零网络开销的内存回环适配器 `InMemoryHostOnlyTransport`，`InputDelayTicks` 锁定为 `1`，实现 **0 网络延迟的单机多阵营合作体验**。
   - **真人 + AI 混合房间**：在 `2` 真人 + `1` AI 的 `3P` 房间中，`LobbyRosterSync (0x08)` 将 AI 席位标记同步展示给真人客机；换位功能（`LobbySeatSwapRequest 0x0E`）同样支持调换真人与 AI 的出生颜色/方位槽位。

2. **锁步门控与快照分流豁免（[`CoopSessionManager`](../src/TABCoopMod/Sync/CoopSessionManager.04_TurnLoopAndFastSync.cs)）**：
   - **免快照发送**：在 `SnapshotBegin (0x10)` / `SnapshotChunk (0x11)` 广播与 `SnapshotLoadedAck (0x12)` 屏障等待中，跳过所有 `peer.IsAiBot == true` 的席位（AI 没有独立游戏画面进程，直接共享房主世界状态视图）。
   - **免输入等待阻塞**：在 `TurnInputTickGate` 与 `PosDriftSync` / `StateChecksumReport (0x30)` 收集器中，过滤掉 `IsAiBot` 席位；房主在打包每一拍的权威回合输入时，直接从本地 `_aiInboundCommandQueue[aiPlayerId]` 非阻塞取出当前已到达的 AI 指令并入广播包，**AI 推理快慢绝不卡顿任何一帧游戏模拟**。
   - **存/读档自动续接**：在 `TABCoop_MF_Data` 持久化元数据中记录各 `FactionSlot` 的 `IsAiBot` 与 `AiPersona` 标志；房主读取含 AI 的存档时自动在大厅还原 AI 席位并拉起 `AiSidecar`。

### 2.2 主进程 ↔ `TABCoopMod.AiSidecar` 隔离通信、迷雾公平限制与性能预算

为了彻底杜绝 `.NET Framework 4.6` 程序集依赖冲突、GC 停顿与 CPU L3 缓存争抢，推理与空间求解全部放在独立子进程 `TABCoopMod.AiSidecar.exe`（`net8.0/net10.0 x64`，与 [`TABCoopMod.Mcp`](../src/TABCoopMod.Mcp/) 同级构建），且**严格遵循战争迷雾限制（不透视未探索黑雾）**：

- **OS 级硬件资源硬隔离**：
  - `AiSidecar` 启动时自动读取系统逻辑核数 $K$，当 $K \ge 6$ 时将自身 `Process.ProcessorAffinity` 绑定至最后 2 个逻辑核，并将 `PriorityClass` 设为 `BelowNormal`；
  - ONNX Runtime 配置 `intra_op_num_threads = 1, inter_op_num_threads = 1`（CPU 模式仅需 `~2 ms`），彻底避开游戏 `MainThread`、`DedicatedSimWorker` 与 `ParallelWorkers(4)`。
- **严格迷雾受限的双频二进制 IPC 管道（Named Pipe `\\.\pipe\TABCoop_AiSidecar_<PID>`）**：
  1. **开局初始可见包（每局/重载发 1 次，`~16 KB`）**：仅导出网格尺寸 `NCells`、地图主题参数（如 `VO` 生态噪音系数、法定 Boss 数量与最小安全距先验，这与真人玩家开局已知的地图难度设定完全一致），以及开局 `ExploredCells` 已揭开视野圈内的地形/资源/实体；当大望远镜奇观落成（`ShowFullMap == true`）时再同步全图。
  2. **局内增量状态帧（分两档节拍在 `FinishFrame` 排空后导出，单次主线程耗时 `< 0.12 ms`）**：
     - **微操快帧（每 `10 ticks ≈ 0.33s`，`~2 KB`）**：包含 AI 机动部队状态、当前实时视野（`VisibleCells`）内的近敌/Boss/废墟列表，以及部队与防线所在 `4×4` 宏格的当前真实噪音值 `ZXLevelState.LayerActivity[x >> 2, y >> 2]`；
     - **宏观慢帧（每 `30 ticks = 1.0s` 或尸潮/市长事件触发，`~6 KB`）**：本秒**新揭开黑雾的格子差集（Delta Newly Explored Cells）**、全阵营账本快照（`FactionContextManager.GetLedger(pid)`）、建筑简表、待选市长对、奇观众筹进度与 `TacticalPing`。

---

## 第 3 章：底层确定性空间几何与微操执行器（0 参数防翻车层）

小模型**不触碰任何具体格子坐标**。所有几何合法性与微操零失误均由 `AiSidecar` 内置的确定性 C# 几何算法保障。

### 3.1 增量迷雾拓扑提取：已探明区块、真隘口与黑雾前沿（Region-Chokepoint-Frontier Graph）

利用 TAB **“黑雾一旦揭开（`ExploredCells`），静态地形、资源与恶魔村废墟即永久已知”** 的特性，`AiSidecar` 将 `ExploredCells` 作为天然空间记忆账本，每当新增揭开格数 `>= 64` 格（约每 `3~5s`）在后台空闲核增量重算拓扑（单次 `< 10 ms`）：
1. **严格区分“真地形锚点”与“黑雾前沿（Frontier）”，杜绝贴黑雾修半截假墙**：
   - 对已揭开区域的真实不可通行格（山脉、水域、深渊、禁建边界）计算欧氏距离变换 $D(x, y)$ 并提取分水岭鞍点；
   - **真隘口（`Chokepoint` $c_j$）硬判定铁律**：仅当鞍点截面**左右两侧锚点均为已探明的真实不可通行障碍物**（宽度 $w \in [2, 18]$）时，才注册为允许修筑防线的 `Chokepoint`；
   - **待侦察黑雾前沿（`Frontier` $f_k$）**：凡是一端或两端搭在未探索黑雾（`!ExploredCells`）边界上的缺口弧段，一律归类为 `Frontier`，在动作掩码中**硬性禁止修正式城墙**，强制引导模型先执行侦察揭开对面山体。
2. **战术区块聚合与灰雾陈旧度追踪（Tactical Regions $r_i$，约 `20 ~ 36` 个）**：
   - 预计算每个已探明/半探明区块的测地距离、已见木材/矿脉坑位、油井、农田面积、住宅净容量，以及**已探明的恶魔村废墟（`DoomBuilding`）坐标与等级**；
   - 对已揭开黑雾但当前无部队驻留的**灰雾区块（`Explored && !Visible`）**，保留最后一次目击的游荡怪与 Boss（高达/巨人）快照，并累加视野丢失时长 `staleness_sec`。

### 3.2 四大执行器子模块（高层语义 → 精确 `NetCommand`）

| 子模块 | 接收的高层指令示例 | 确定性几何与规则逻辑 | 产出的 `NetCommand` |
| :--- | :--- | :--- | :--- |
| **1. 隘口筑防求解器**<br>`ChokepointFortifier` | `Fortify_Chokepoint(c_j, tier)` | 沿隘口截面与法向内退方向生成标准分层蓝图：<br>• `Tier 1`：单层木墙 + 墙后木塔/游侠驻点；<br>• `Tier 2`：双层木/石墙 + 弩车/震荡塔 + 电塔接力；<br>• `Tier 3`：双层石墙 + 外铺铁丝网/木刺陷阱 + 石塔（满编狙击）+ 执行者/震荡塔 + 掠夺者维修塔。<br>**硬性防呆校验**：落建前跑局部连通检测，保证防线闭合无 `1` 格漏缝，且若有己方部队仍在防线外侧，自动预留侧翼集结缓冲或待撤回后封口。 | `PlaceBuilding (3)`<br>`ExecuteCommand (1)` (升级/驻塔) |
| **2. 分区棋盘摆位器**<br>`DistrictLayoutSolver` | `Build_Economy(r_i, kind)` | • **住宅区模板**：以预留的 `Market + Bank` 中心 `3×3` 槽位为核，按 **`2×2` 住宅成对排列 + 周围必留 `1` 格通行十字街** 铺设，数学上 100% 杜绝封死兵营出兵口或制造无法通行的死胡同；<br>• **电网自动续接**：若目标最佳矿点/隘口未通电，自动沿基地至目标的最短安全折线插值前置 `TeslaTower`；<br>• **采集不抢位**：维护已建采集建筑包围盒，贪心选取当前已控安全区块内单产最高格。 | `PlaceBuilding (3)` |
| **3. 噪音预算与小队微操器**<br>`SquadMicroController` | 每 `0.33s` 自动运行 + 接收 `Scout_Frontier` / `Clear_Region` / `Retreat` | • **基于 `LayerActivity[x>>2, y>>2]` 的实时噪音熔断**：实时监控交战 `4×4` 宏格累计噪音 $A$，结合已见废墟/Boss 精确唤醒率 $P = A \cdot 20\alpha / d^2$ 及 48 格内黑雾盲区高达先验风险；在防线未成形前若预测引出高达或废墟连续暴兵概率超标，立即切停高噪枪械单位后撤消音，仅用游侠静默削边或主动清掉抓挠木墙的零散怪（消除抓墙结构噪音）；<br>• **禁止误伤废墟**：未下达总攻拆村指令前，锁死攻击目标过滤，严禁流弹擦碰 `DoomBuilding` 触发 `MsgEntityDamaged` `3.0×` 瞬发暴兵与 10 格连锁；<br>• **探路与拉扯**：`Scout_Frontier` 单游侠擦黑雾边扇形开图遇敌即退；残血 `< 55%` 后撤或调用 [`TowerGarrisonManager`](../src/TABCoopMod/Sync/TowerGarrisonManager.cs) 一键进塔。 | `GroupMoveOrPatrol (2)`<br>`ExecuteCommand (1)` (Attack/Hold/上塔) |
| **4. 盟友协同执行器**<br>`CoopSynergyExecutor` | `Aid_Ally_Resource` / `Defend_Ally_Ping` / `Fund_Wonder` | • 市场建成后，若真人队友某项关键筑防资源紧缺且 AI 有盈余，调用 `TransferResource (9)` 定量输血；<br>• 响应功能奇观阶段读条，按闲置资金比例调用 `WonderContribute (10)`；<br>• 弹出市长窗口时，按高层策略评估两个候选 `MayorId` 价值并发送 `MayorVoteOrSelect (8)`。 | `TransferResource (9)`<br>`WonderContribute (10)`<br>`MayorVoteOrSelect (8)` |

---

## 第 4 章：高层策略小模型设计（`B1` 结构化图注意力网络）

放弃高维易过拟合的 `64×64` 原始栅格 CNN，采用数据效率高出 `3~5 倍`、对任意地图尺寸（`256` ~ `416`）自适应的 **`B1` 区块-隘口异构图注意力架构**。

### 4.1 状态特征定义（天然旋转/镜像对称不变）

所有空间特征均以**相对己方主基地的极坐标/测地距离**编码，消除绝对世界坐标依赖：

1. **全局向量 $g \in \mathbb{R}^{48}$**：
   - 时间与波次进度：`colonyDay / survivalDaysToWin`、距下一波周期尸潮小时数、终极尸潮标志、当前尸潮预警方位（相对于己方基地的 $\cos\theta, \sin\theta$）；
   - 己方账本：五维资源库存归一化值（$\log(1 + x)$）、五维 8h 净收入、人口数、空闲工人数、空闲电力、粮食余量、存储上限比；
   - 科技与兵力汇总：木工坊/石工坊/铸造厂/银行/市场/奇观解锁布尔位、`4` 项 `CoopTech` 解锁位、各兵种（游侠/士兵/狙击/泰坦/死神/路西法/变异者）当前存量与在训队列数；
   - 盟友摘要：存活盟友基地数、盟友最低基地血量比、盟友最近 `30s` 是否有破口告警或 `TacticalPing`、当前活跃众筹奇观缺口比。
2. **区块节点特征矩阵 $R \in \mathbb{R}^{N_R \times 28}$（仅输入已揭开/半揭开区块，$N_R \le 40$）**：
   - 控制与视野状态（己方腹地 / 前线交界 / 正在清理 / 已探野区 / 盟友领地、`explored_ratio` 已揭开占比、`frontier_arc_width` 邻接黑雾缺口弧宽、`staleness_sec` 灰雾陈旧度）；
   - 拓扑位置：距己方主城 A* 距离、距最近盟友主城 A* 距离、相对方位 $(\cos\phi_i, \sin\phi_i)$、区块面积；
   - 经济剩余潜力：已探明剩余住宅槽位数、未开发木/石/铁/油/农田产出上限；
   - 军事与噪音风险态势：区块内已见僵尸 **BTK 威胁分**、特感占比、**已探明废墟（`CInfectionNest`）剩余刷怪容量与距离**、**48 格听音圈内已见 Boss 唤醒概率 + 黑雾盲区高达先验唤醒风险（`blind_mutant_pull_risk`）**、己方与盟友驻军 DPS。
3. **隘口边特征矩阵 $C \in \mathbb{R}^{N_C \times 18}$（仅输入两端真地形已探明的合法隘口，$N_C \le 64$）**：
   - 连接关系 $(u, v)$ 区块索引、开口宽度 $w_j$、是否为当前己方控制区外边界（Frontier Flag）；
   - 防御完备度：当前墙体层数（`0/1/2`）、墙体最低血量百分比、单点驻防 DPS、AOE 防御塔覆盖评分、是否通电、是否有维修塔；
   - 威胁紧迫度：历史与当前尸潮路径途经权重、口外相邻野区僵尸 BTK 压强、真人盟友在此处的 `TacticalPing` 热度衰减值。

### 4.2 网络结构、双头指针输出与硬掩码（Action Masking）

```text
Global g [48] ──► MLP(48→128) ───────────────────────┐
Region R [Nr,28] ► MLP(28→128) ─┐                    ▼
Choke  C [Nc,18] ► MLP(18→128) ─┴► 3× GraphTransformer(d=128, heads=4)
                                                     │
                    ┌────────────────────────────────┴────────────────────────────────┐
                    ▼                                                                 ▼
        Head 1: MacroAction Logits [30]                                   Head 2: Target Pointer Scores [Nr + Nc]
      (+ Invalid Action Mask 置 -∞ 屏蔽非法项)                          (条件依赖于 Head 1 选中的动作去点选目标区块或隘口)
```

- **模型体量与耗时指标**：
  - 总参数量：**`~0.80M`**（无需 LSTM/RNN，直接以 `ExploredCells` 增量拓扑图作为外部空间记忆）；
  - ONNX 文件大小：**FP32 约 `3.0 MB`**（INT8 量化后 **`< 1.0 MB`**，可直接随 Mod 发行包分发）；
  - 单次推理耗时：单核 CPU 仅 **`1.5 ~ 4.0 ms`**。
- **30 类离散高层动作表（`MacroAction`）**：
  - **侦察与开图（0..1）**：`Scout_Frontier(r)`（单游侠擦黑雾边扇形无声探路）、`Build_VisionTower(r)`（插瞭望塔/雷达塔撕开大片黑雾排查高达与恶魔村）；
  - **经济与基建（2..9）**：`Wait_SaveGold`、`Expand_Housing(r)`、`Build_Food(r)`、`Build_Wood(r)`、`Build_Stone(r)`、`Build_Iron(r)`、`Build_Oil(r)`、`Build_PowerBuffer(r)`；
  - **科技与工坊（10..16）**：`Build_TechFacility(Workshop/Foundry/Market/Bank)`、`Research_EconomyTech`、`Research_DefenseTech(StoneWall/ShockTower/Executor)`、`Research_UnitTech(Sniper/Titan/Thanatos)`、`Research_CoopTech`、`Select_Mayor_Left`、`Select_Mayor_Right`；
  - **暴兵生产（17..21）**：`Build_MilitaryProd(Barracks/SoldierCenter)`、`Train_Ranger`、`Train_Soldier`、`Train_Sniper`、`Train_HeavyAoe(Titan/Thanatos)`；
  - **战术、消音清图与筑防（22..26）**：`Fortify_Chokepoint(c)`、`Garrison_Chokepoint(c)`、`Clear_Region(r)`（含攻拆已探明恶魔村）、`Retreat_Silence_Region(r)`（主动停火后撤降噪）、`Emergency_Fallback_InnerWall(c)`；
  - **联机队友协同（27..29）**：`Dispatch_Squad_To_Ally(c_ally)`、`Transfer_Surplus_To_Ally`、`Contribute_Active_Wonder`。
- **100% 合法动作硬掩码（Invalid Action Masking）**：推理前由 `AiSidecar` 根据当前账本资源、电力工人余量、科技前置表生成布尔掩码 `mask[28]` 与目标掩码 `target_mask[N_R + N_C]`，未满足条件的动作在 Softmax 前直接置为 `-1e9`，彻底杜绝卡死在买不起的建筑或重复研发科技上。

---

## 第 5 章：真实地形导出与“裁决式”简化训练引擎（0 数据起步核心）

### 5.1 本地真游戏地图语料库批量导出

无需在 Python 中重新逆向原版柏林噪声生图细节：
1. 在测试控制层（扩展 [`ControlServer.cs`](../src/TABCoopMod/Testing/ControlServer.cs) 或离线命令行开关 `TABCOOP_EXPORT_MAPS=<count>`）循环调用原版生图器与 [`MultiBaseMapGenerator.PostProcessGeneratedLevel`](../src/TABCoopMod/Sync/MultiBaseMapGenerator.cs)；
2. 在 `ZXMapDrawer` 实例化成万级 `DXEntity` **之前**（纯内存数组阶段，单张耗时仅 `~25 ms`），直接将静态栅格与初始野怪分布落盘为紧凑二进制 `.tabmap.bin`；
3. **5 分钟即可在本地导出 `10,000` 张 100% 原汁原味的随机种子地图**（涵盖 `2P/3P`、`Separated/Clustered`、不同主题），经第 3.1 节拓扑提取器批量转换为 `10,000` 张“区块-隘口图 JSON/NPZ 数据集”（压缩后仅 `~120 MB`），上传至 Google Drive 供 Colab 直接挂载读取。

---

### 5.2 矢量化简化引擎核心机制（`Δt = 1 游戏小时`，`1,920 步/局`）

简化引擎完全在“区块-隘口图”上做张量代数演化，**跳过全部逐帧寻路与刚体碰撞**，将一局 80 天从 `172,800 ticks` 压缩为 **`1,920` 个小时步**：

1. **精确经济与生产演进（误差 `< 2%`）**：
   - 每满 `8` 步执行一次与 [`FactionEconomyAndWonderPatches`](../src/TABCoopMod/Patches/FactionEconomyAndWonderPatches.cs) 一致的工资税收与部队/建筑维护费结算；
   - 精确扣减施工/研发/训练倒计时，严守工人、粮食、电力与仓库容量硬上限。

2. **图级迷雾遮罩 + 原版反编译级精确噪音概率与三大裁决规则 + 域随机化**：
   - **图级迷雾遮罩（零射线开销）**：每个区块维护 `explored_ratio ∈ [0, 1]`，开局仅主城区块 `= 1.0`、邻接圈 `= 0.3`，未揭开区块的特征与深处隘口在观测张量中严格置 Mask 隐藏，唯有执行 `Scout_Frontier` / `Build_VisionTower` / `Clear_Region` 才逐步揭开。
   - **规则 ①：原版反编译 `LayerActivity` 距离平方反比噪音概率核（游荡怪 / Boss / 废墟三路差异化抽样）**
     反编译 `ZXEntity.#=zNLBMDZtSEulr()`（`DetectCellWithActivity`）与 `CInfectionNest` 确认：原版在 `4×4` 宏格 `LayerActivity[x>>2, y>>2]` 上累积噪音 $A$，实体在半径 $R_m = 4 \cdot \text{WatchRange}_m$ 内按距离平方反比计算单次检定唤醒率：
     $$p_{i \to m} = \text{clamp}\!\left(\frac{A_i \cdot \lfloor 20 \cdot \alpha_m \rfloor}{100 \cdot \max(1, d_{i,m}^2)},\, 0,\, 1\right), \quad P_{\text{1h}}(i \to m) = 1 - (1 - p_{i \to m})^{k_m}$$
     其中 $\alpha_m = \text{ActivityAwarenessFactor}$，$k_m$ 为 `1 游戏小时（90 ticks）` 内的行为检定次数，且区块总噪音**同时包含武器开火、爆炸与墙体/建筑挨打结构噪音**：
     $$A_i(t) = \gamma_{\text{decay}} A_i(t-1) + A_{\text{weapon}}(i) + A_{\text{explosion}}(i) + A_{\text{wall\_hit}}(i) + A_{\text{infect}}(i)$$
     据此在简化引擎中按真实模板参数对三类目标分别做伯努利抽样（避免一刀切阈值）：
     1. **游荡僵尸群（Roaming）**：近圈慢尸 $\alpha$ 低、听距 `24~32` 格；中/外圈跑尸与女妖 $\alpha$ 高、听距 `36~48` 格，被吸来后迫使守军继续开枪推高 $A_i$，自然复现“越打越吵”的正反馈拉怪潮；
     2. **Boss 差异化唤醒（高达 `ZombieMutant` vs 巨人 `ZombieGiant`）**：直接读取当前规则集模板的 `(WatchRange, ActivityAwarenessFactor)`——原版高达 $\alpha = 10.0$（$\lfloor 20\alpha \rfloor = 200$）、常规听距 `48` 格（另有 `20 × WatchRange = 240` 格全局峰值追踪），即使隔着 `45` 格未探索黑雾，只要前线士兵团连续开枪或**木墙被小怪持续抓挠产噪**（$A_i \ge 200$），单次唤醒率即达 `20%`、数秒内大概率跨半图拍家；而原版巨人 $\alpha = 0$（耳聋，仅进视野或受击唤醒），在 `16200` 等改版规则下 $\alpha = 5$ 则自动生效听音概率；
     3. **废墟/恶魔村（`CInfectionNest`）四通道复刻**：① **每 `60 ticks (2s)` 噪音抽卡**（1 小时检定 $k=1.5$ 次，命中即从剩余 `InfectionNestMaxUnits` 池吐出 `0.5×` 编制跑尸/特感直扑噪音源）；② **每 `12h` 周边守卫补满**；③ **`Day >= 20` 起每 `5 天` 定向刷 `1.0×` 怪冲主城**；④ **受击暴走与连锁**（执行拆村攻击命中建筑本体时，立即触发 `3.0×` 暴兵并唤醒 `10` 格内同村其他废墟）。
     **作用：逼迫模型学会 ① 前期用游侠无声清掉抓木墙的零散怪（防抓墙噪音引来高达）、② 未用游侠或雷达探清 48 格黑雾盲区前绝不贸然拉士兵/机枪塔突突、③ 攒够成型部队前绝不擦碰恶魔村建筑。**

   - **规则 ②：AOE 洪流抹除 + 单点 BTK 轮次双通道结算**
     直接复用项目已实测验证的 **BTK 威胁权重体系**（见 [`docs/16`](16_ZOMBIE_PROMOTION_BTK_AND_DENSITY_OPTIMIZATION.md)：`Weak=1.0, Med/Strong=1.6, Chubby=5.0, Venom=3.0, Harpy=3.0, Giant=120.0`）。在隘口 $c_j$ 迎击尸潮或交战时：
     1. **AOE 通道**（震荡塔/死神/执行者/路西法）：优先对 `Weak/Med/Strong` 低阶洪流池造成按覆盖宽度上限截断的群体清除 $\Delta B_{\text{aoe}}$；
     2. **单点通道**（狙击手/士兵/游侠/弩车）：按本小时总有效开火轮次 $S_{\text{shots}}$，优先点杀高阶特感池（`Chubby/Venom/Harpy/Giant`），剩余轮次再消减残余低阶池。
     **作用：防止模型训出“只堆 60 个狙击手不造震荡塔结果被上万小怪淹死”或“只造震荡塔不造狙击结果被胖子/巨人拆光”的偏科策略。**

   - **规则 ③：墙体破口判定与感染雪崩（Breach & Infection Avalanche）**
     本小时未被双通道击杀的残存贴墙僵尸对墙体（或无墙裸露小队）施加伤害：
     $$D_{\text{wall}}(c_j) = \xi_{\text{focus}} \cdot \left( \sum_{z \in \text{Alive}(c_j)} \text{DPS}_z \right) \cdot \Delta t - \text{Repair}(c_j)$$
     （其中女妖 `Harpy` 在单层墙且驻军单点火力不足时有额外越墙穿刺损耗系数）。一旦墙体 HP 归零判定 **破口（Breach）**，残余尸潮涌入后方区块 $r_{\text{in}}$；若 $r_{\text{in}}$ 内驻军未能当步全歼漏入僵尸，该区块内所有住宅/经济建筑立即按比例转化为新增高移速感染跑尸（$Z_{\text{Med}} \leftarrow Z_{\text{Med}} + 2.5 \times N_{\text{infected\_buildings}}$）并继续向主基地方向连锁冲击。**作用：叠加 $\xi_{\text{focus}} \in [0.8, 1.45]$ 随机集中冲击系数后，模型为了避免雪崩负奖励，会自动学会留足安全冗余（双层墙 + 提前布防 + 机动救火队）。**

---

### 5.3 Colab 云端 0 数据冷启动三步训练法与算力预算

整个云端训练管线为纯 Python + PyTorch，直接运行在你的 **Google Colab（L4 / A100）** 上，通过挂载 Google Drive 读写地形包与输出权重：

| 训练阶段 | 执行方法 | Colab (单卡 L4/A100) 耗时 | 产出效果 |
| :---: | :--- | :---: | :--- |
| **Step 1**<br>**合成冷启动**<br>*(Behavior Cloning)* | 利用简化引擎单局 `< 1 ms` 的速度优势，用 **参数化启发式基线 + 关键波次前 MCTS 前瞻回滚搜索**（推演未来 5 天分支，筛出零破口且经济最高轨迹），在 `10,000` 张真地图上自动合成 **`40,000` 局高分通关 + 破口回滚纠错轨迹**（叠乘 D4 旋转/镜像 8 倍增强），做交叉熵监督预训练。 | **约 `25 ~ 40` 分钟** | 模型立即掌握不卡电、不卡粮、游侠开局、按时拉墙封口与常规守波基本功（约等于 300%~500% 难度稳定通关水平），跳过 95% 强化学习盲搜期。 |
| **Step 2**<br>**大规模协同强化**<br>*(Masked PPO)* | 开启 PyTorch 矢量化环境（单卡并行 `2,048 ~ 4,096` 局），在预训练权重基础上运行 **Masked PPO**（输入含 `±35%` 战损域随机化）。同时随机采样 **虚拟队友画像**（稳健型队友 / 贪经济破口求援型队友 / 高频打 Ping 进攻型队友 / 众筹奇观型队友），奖励函数由 `团队终波存活 (+10) + 阶段经济里程碑 + 救活队友濒危防线奖励 - 破口感染惩罚` 构成。 | **约 `1.0 ~ 2.0` 小时**<br>*(累计模拟 > 30 万局)* | 模型突破死板脚本上限，学会看随机地形贫富动态切换贪经济/暴兵节奏、提前应对 800%/900% 高压多路尸潮，并主动配合/救援人类队友。 |
| **Step 3**<br>**真机误差校准**<br>*(Sim-to-Game)* | 将导出的 `tab_teammate_policy.onnx` 拉回本地，使用现有 `SilentBackground` 静默后台 + `20x` 倍速自动跑 **`50 ~ 100` 局真游戏实测**：自动比对简化引擎与真机在各天数的经济曲线、清图速度与波次掉墙血量，用最小二乘法校准简化引擎的 3~5 个战损系数后在 Colab 快速微调一轮（可选对高频翻车残局叠加少量存档分叉纠错样本）。 | 本地挂机 **`2 ~ 4` 小时**<br>+ Colab 微调 **`20` 分钟** | 彻底抹平简化裁决与真游戏 Chipmunk2D 物理碰撞之间的系统偏差。 |

> **算力成本估算**：全套 Step 1 ~ Step 3 在 Google Colab L4 GPU 上总计仅消耗约 **`2 ~ 3` 小时运行时（约 `10 ~ 20` Compute Units）**，无需任何外部商业大模型 API 账单。

---

## 第 6 章：代码目录规划、分阶段实施路线图与验收门禁

### 6.1 代码落点规划（零污染核心联机稳定性）

```text
src/
  TABCoopMod/
    AI/
      AiSessionController.cs          虚拟 AI 席位管理、Named Pipe 生命周期与锁步回合队列桥接
      AiObservationExporter.cs        帧末低开销 (<0.12ms) 紧凑二进制快照与开局静态图层导出
      MapCorpusBatchExporter.cs       离线批量导出 10,000 张真游戏静态随机地形 .tabmap.bin 工具
  TABCoopMod.AiSidecar/               独立 net10.0 x64 伴生进程（绑定空闲核，崩溃隔离）
    Topology/
      RegionChokepointBuilder.cs      EDT 距离变换、分水岭窄口提取与区块拓扑图构建
      ChokepointFortifier.cs          隘口双层墙/塔/陷阱/维修几何封堵求解器（含连通防呆）
      DistrictLayoutSolver.cs         2x2 十字街住宅棋盘、不抢位矿点与特斯拉电网自动续接
    Micro/
      SquadMicroController.cs         0.33s 噪音红线风筝、游侠残血拉扯与一键上塔调度
    Brain/
      FeatureExtractor.cs             48维全局 + 区块/隘口旋转不变特征编码与合法动作掩码生成
      OnnxPolicyRunner.cs             Microsoft.ML.OnnxRuntime 单核推理封装 (+ 启发式规则兜底模式)
    Program.cs                        Named Pipe 收发主循环与 NetCommand 序列化回传

tools/
  tab_ai_trainer/                     Python / PyTorch 离线与 Colab 云端训练工程
    topology_preprocess.py            将 .tabmap.bin 批量预处理为区块-隘口图 NPZ 数据集
    surrogate_env.py                  PyTorch GPU 矢量化裁决式简化引擎 (支持 4096 并行局 + 域随机化)
    mcts_synthesizer.py               前瞻搜索批量生成冷启动合成专家数据 (+ D4 8倍对称增强)
    model_gat.py                      B1 轻量 Graph Transformer + Target Pointer 双头策略网络
    train_bc_and_ppo.py               行为克隆冷启动 + Masked PPO 协同训练 + ONNX 导出校验
    colab_train_pipeline.ipynb        一键挂载 Google Drive 运行全流程训练并回写 .onnx 的 Notebook
```

---

### 6.2 分阶段实施路线图与自动化验收门禁（Phase A ~ Phase E）

| 阶段 | 里程碑名称 | 核心交付内容 | 量化验收门禁（Gate） |
| :---: | :--- | :--- | :--- |
| **Phase A** | **虚拟席位、IPC 管道与几何执行底座** | 1. 实装 `PeerInfo.IsAiBot`、大厅添加 AI 按钮、免客户端单机直开多阵营（`InMemoryHostOnlyTransport`）与混合联机锁步豁免；<br>2. 打通主进程 ↔ `TABCoopMod.AiSidecar` 二进制管道；<br>3. 完成 `RegionChokepointBuilder` + 四大几何/微操执行器，先挂载一个**零神经网络的纯启发式效用评分大脑（Rule/Utility Fallback）**跑通全流程。 | • `dotnet test` 全量离线单测 `100%` 通过，`GameBridge 0 missing`；<br>• `MainThread` 快照导出耗时实测 **`< 0.15 ms`**，900% 终极尸潮开启 AI 前后 TPS 差值 **`< 0.3 TPS`**；<br>• `1 真人 + 1 AI` 与 `2 真人 + 1 AI` 双端联机 `30 分钟` 全程 **`StateChecksum MATCH`（0 Desync / 0 Auto-resync）**；<br>• 几何防呆审计：随机抽测 50 张地图，堵死兵营出兵口次数 `= 0`、封口墙线漏 1 格缝隙次数 `= 0`。 |
| **Phase B** | **真实地图批量导出与矢量化简化引擎** | 1. 实装 `MapCorpusBatchExporter`，本地导出 `10,000` 张 `2P/3P` 真随机地形包；<br>2. 完成 Python/PyTorch `surrogate_env.py`（8h 经济 + 噪音连锁 + AOE/BTK 双通道 + 破口雪崩 + 域随机化）与 `model_gat.py`。 | • 本地导出 `10,000` 张地形包耗时 `< 10 分钟`；<br>• 简化引擎与真游戏跑相同固定脚本序列时，前 40 天经济曲线误差 **`< 8%`**；<br>• Colab L4 GPU 上 `2,048` 并行环境吞吐量 **`>= 1,500 局/秒`**。 |
| **Phase C** | **Colab 云端冷启动合成与 PPO 训练** | 1. 完成 `colab_train_pipeline.ipynb`（通过 Google Drive 同步地形包与产出权重）；<br>2. 执行 MCTS/启发式冷启动数据合成 + `B1` 模型行为克隆 + `Masked PPO` 多队友画像协同强化，导出 `< 3 MB` `tab_teammate_policy.onnx`。 | • 模型在简化引擎未见过的 `1,000` 张测试集随机真地形图（含 `±35%` 战损噪声）上，标准难度通关率 **`>= 85%`**，高压（等效 800%/900%）通关率 **`>= 60%`**；<br>• `AiSidecar` 加载 ONNX 单次 CPU 推理耗时 **`< 5 ms`**。 |
| **Phase D** | **真机 Sim-to-Game 静默回归与参数校准** | 1. 使用 `SilentBackground` 静默后台 + `20x` 倍速在本地真游戏自动跑 `100` 局（覆盖 `Balanced` 预设 300% / 500% / 900%）；<br>2. 采集死因日志（漏怪、卡电、噪音引爆恶魔村、特感破墙），校准微操参数与简化引擎系数并迭代一轮权重。 | • 真游戏 `2P` 独立基地模式（双 AI 互测或单静默挂机）：<br>  - `100%~300%` 难度实机完赛胜率 **`>= 80%`**；<br>  - `500%~800%` 难度实机完赛胜率 **`>= 50%`**；<br>  - 900% 难度稳定存活进入中后期并能有效分担尸潮与众筹奇观。 |
| **Phase E** | **协同交互打磨与玩家体验收口** | 1. 完善 `TacticalPing (0x41)` 信号集结反馈气泡（AI 回复“正在派兵协防北口 / 正在筹集奇观木材”本地化提示）；<br>2. 接入 `AllyCursorAndCamera (0x40)` 虚拟视口广播、三种 AI 性格倾向切换与存读档/断线托管闭环。 | • 真人发信号、F7 请求资源、众筹奇观、存读档重进与断线接管全流程冒烟验证通过；<br>• 发行打包增量体积 **`< 6 MB`**。 |

---

### 6.3 为什么建议严格按 Phase A → B → C → D 递进？

**Phase A 本身就是一个可独立交付的完整最小闭环（MVP）**：先把虚拟席位、独立 `AiSidecar` 进程、区块-隘口拓扑提取和四大零翻车几何执行器写好，配上一个百余行代码的启发式评分大脑，你就能**立即在真游戏里零 TPS 损耗跑起一个不会卡地形、会自动建房封口出兵的 60 分 AI 队友**，同时一次性验证完所有联机同步确定性与空间几何正确性；随后 Phase B/C 在 Colab 云端训出的 `2.6 MB` ONNX 策略网只需直接替换掉 `AiSidecar` 里的启发式打分函数，即可平滑升级为高泛化智能队友。

---

## 第 7 章：落地实施进度快照（2026-12-20）

相较原始规划，实际推进采取了**先打通离线训练引擎 + 真机静默 Python 驱动（Phase B/C/D 前置验证）**、待模型达标后再接入 C# `AiSidecar`（Phase A/E）的务实路径，当前已落地交付如下：

1. **Mod C# 侧控制接口与建造校验加固（已并入 `master`）**：
   - [`ControlServer.cs`](../src/TABCoopMod/Testing/ControlServer.cs) 与 [`GameBridge.04_MayorLobbyAndMapGen.cs`](../src/TABCoopMod/Core/GameBridge.04_MayorLobbyAndMapGen.cs) 新增无 UI 启动指定主题/种子/倍率的生存局、实时观测抓取、批量微操与 `ai_dump_rules` 真机规则内存导出接口；
   - [`GameBridge.03_CommandsAndAsyncPatching.cs`](../src/TABCoopMod/Core/GameBridge.03_CommandsAndAsyncPatching.cs) 与 [`NetCommand.cs`](../src/TABCoopMod/Commands/NetCommand.cs) 补齐严格整栋原版规则校验，彻底杜绝 AI 实机落出无过道住宅或零树林锯木厂（实机回归 `0` 违建）。
2. **离线训练与评测工程（实际落点：[`ai_trainer/`](../ai_trainer/README.md)，替代早期草案 `tools/tab_ai_trainer/`）**：
   - 完成原版全量内存数值复核（[`04_VANILLA_LEDGER_AUDIT.md`](../ai_trainer/docs/04_VANILLA_LEDGER_AUDIT.md)，修复 12 项偏差，`golden_max_err = 0, table_mismatches = 0`，Python 单测 `59/59` 通过）；
   - 在原始宏观策略网基础上，进一步扩展出 **宏观 + 全局蓝图空间选址融合网**（`tab_teammate_fused_v15_exact.onnx`，`3.72 MB`，单核 CPU `1.933 ms`）与 **个体级神经战术微操网**（`tab_exp_micro_v2_10.onnx`，`1.135 MB`），并在静默后台实机 `BR/20261217` 达成 `D39H01`（`0` 违建、`102/102` 选址命中，详细记录见 [`05_MICRO_COOPT_AND_LONG_HORIZON_PLAN.md`](../ai_trainer/docs/05_MICRO_COOPT_AND_LONG_HORIZON_PLAN.md)）。
   - 为避免仓库历史膨胀，`.gitignore` 已隔离 `ai_trainer/data/`、`ai_trainer/runs/` 与 `ai_trainer/models/*.onnx` / `*.pt`，仓库仅保留源码、测试、文档与 `models/*.json` 基准数据。
3. **后续重点**：
   - 在精确原版模拟器下完成 `v15c_exact` 长程宏观训练（将 `full_solo` 胜率推升至 `45%+` 后切 `pure_outcome` 纯官方分精调）并修补实机两处执行细节（前期 `WoodWorkshop` `3×3` 内圈留空与低木产期避免弩车饿死农场）；
   - 达标后按第 2~3 章设计落地 `PeerInfo.IsAiBot` 虚拟席位与 C# `TABCoopMod.AiSidecar` 伴生进程，实现联机房间零 TPS 损耗 AI 队友。
