# 29 — 多基地阵营自由分组（6 人共控多基地）与可配置阵营数可行性分析

> **日期**：2026-12-08  
> **状态**：**Phase 1–3 已实施完成**（用户确认：空阵营不生成基地、流亡交接并入存活阵营协同；待实机多人联机与 `MaxFactions = 4` 冒烟验证）  
> **目标需求**：
> 1. 多基地（Multi-Faction）模式下支持最多 **6 名玩家**自由选择阵营，每个阵营**无人数上限**；同阵营玩家共同操控同一个基地（类似阵营内执政官），各阵营之间**仍为合作关系**（无友伤、共享视野、可市场贸易与奇观众筹）。
> 2. 房间界面增加**阵营选择框**供玩家自由选择阵营，并增加**【随机均匀分配】**按钮将房间内玩家自动随机均匀分配到各阵营。
> 3. 默认保持 **3 个基地 / 3 个阵营**（不新增基地），但将阵营数抽象为**单一可修改变量**（如改为 `4` 即可直接适配 4 基地），消除全仓硬编码 `3`，便于后续拓展。

---

## 一、总体可行性结论：**高度可行（推荐分阶段实施）**

从现有代码架构评估，该功能与 `TABCoopMod` 的底层设计**高度契合**，无任何引擎层硬阻塞（完全符合 `docs/00_DEV_GUIDE.md` 无损运行时注入铁律，也不破坏 `AGENTS.md` 的四项上游同步约定）：

1. **核心玩法底座已天然具备**：
   - 多基地模式本来就是 **全员 `ZXTeamType.Player`（零友伤、共享迷雾）+ 虚拟归属层（`FactionOwnershipTracker`）+ 经济/科技上下文切换（`FactionContextManager`）**，各阵营之间已是合作关系。
   - `PeerInfo`（`INetworkTransport.cs:94-106`）已将 **传输玩家 ID（`PlayerId`）** 与 **局内阵营槽位（`FactionSlot`）** 拆成两个字段；且 `CoopSessionManager.SyncLocalFactionSlotFromRoster()`（`CoopSessionManager.cs:2132-2150`）会将 `CommandInterceptor.LocalPlayerId` 设为 `FactionSlot`。
   - 这意味着当多名玩家拥有相同的 `FactionSlot` 时，选控过滤（`CanLocalPlayerSelect`）、账本静态镜像（`GetRestingPlayerId`）、建造/训练上下文切换（`CommandExecutor`）、F7 市场贸易与奇观众筹**在概念上天然等同于“阵营内执政官共控”**。
2. **真正需要工程化改造的两大核心**：
   - **改造 A（多对一解耦）**：现有代码隐含“1 个玩家 ↔ 1 个阵营槽位”的 1:1 假设（排他换座、指令来源等于阵营 ID、视野框/断线保留/存档绑定按槽位覆盖），必须把 **玩家身份（`TransportPlayerId`，1..6）** 与 **阵营归属（`FactionId`，1..`MaxFactions`）** 彻底解耦。
   - **改造 B（去硬编码 `3` 与 4 基地算法泛化）**：全仓约 14 个文件散落 `<= 3` / `new T[4]` 硬编码；其中 `MultiBaseMapGenerator.TryPickCompatibleTuple` 硬编码了 `n==2`/`n==3` 循环、`CoopBalanceManager` 硬编码了 2/3 档位参数、`CoopTechManager` 序列化硬写了 3 个掩码字节，均需泛化才能真正实现“改一个常量即可适配 4 基地”。

---

## 二、核心架构改造：双 ID 语义解耦（`TransportPlayerId` vs `FactionId`）

将当前混用的 `PlayerId` 明确拆分为两套正交语义：

- **`TransportPlayerId`（`1..CoopLimits.MaxPlayers`，默认 `1..6`）**：标识物理玩家连接（谁连进来、谁发了包、谁的视角、谁按了暂停、谁断线了）。
- **`FactionId`（`1..CoopLimits.MaxFactions`，默认 `1..3`）**：标识游戏内基地/阵营（基地归属、经济账本、科技树、能源配额、奇观贡献、市场贸易对象、尸潮分流目标、流亡状态）。

### 2.1 各子系统 ID 归属对照与改动点

| 子系统 | 应使用的 ID | 当前现状 / 共享阵营时的冲突点 | 改造方案 |
|---|---|---|---|
| **单位/建筑归属、选控、经济、科技、能源、奇观、尸潮** | `FactionId` | 已通过 `CommandInterceptor.LocalPlayerId = FactionSlot` 驱动 | 保持按 `FactionId` 工作；把 `CommandInterceptor.LocalPlayerId` 语义明确为 `LocalFactionId`（或新增 `LocalTransportPlayerId` 与之区分）。 |
| **`NetCommand` 与回放去重**（`Commands/NetCommand.cs`） | **两者皆需** | 当前仅有一个 `PlayerId`。若 P1 与 P4 同属阵营 1，两者发出的 `NetCommand.PlayerId` 均为 `1`：<br>1) `IsReplayingLocalBuild`（`NetCommand.cs:478`）会把同阵营队友的建造误判为自己发起，误清本地幽灵框与静音；<br>2) `CompareSymmetricTurnCommand`（`CoopSessionManager.cs:5881`）用 `(TargetSimTick, PlayerId, TraceId)` 排序，两人 `PlayerId` 相同且 `TraceId` 各自自增，可能碰撞破坏确定性排序。 | **推荐方案（最小改动）**：保留 `NetCommand.PlayerId` 表示执行归属 `FactionId`（不动所有业务补丁），在 `NetCommand` 增加可选字段 `byte SenderPlayerId`（传输层 `TransportPlayerId` 1..6）：<br>- `IsReplayingLocalBuild` 与本地幽灵框/语音去重比对 `SenderPlayerId == Transport.LocalPlayerId`；<br>- `CompareSymmetricTurnCommand` 改为按 `(TargetSimTick, SenderPlayerId, TraceId)` 排序；<br>- `PauseSyncController` / 日志显示实际发起人 `SenderPlayerId`。 |
| **小地图视野框、Ping、玩家颜色**（`UI/AllyOverlayRenderer.cs`） | 视野框/Ping 用 `TransportPlayerId`；基地/单位色环用 `FactionId` | 若按 `FactionSlot` 存视野框，同阵营两位玩家的视野框会互相覆盖 | `AllyVisualState` 严格按 `TransportPlayerId`（1..6）建索引；颜色策略建议：**基地/单位色环/小地图建筑点**用阵营色（`GetFactionColor(factionId)`），**大厅玩家行 & 视野框**用玩家色或“阵营色框 + `P4` 标签”区分同阵营队友。 |
| **大厅换座 / 自由选阵营**（`CoopSessionManager.cs:2282-2320`） | `TransportPlayerId -> FactionId`（多对一） | `ApplyHostSeatSwap` 找原占位者并与其互换；`AllocateFreeFactionSlotForJoiningPeer` 用 `used` 排他占位 | 废除多基地模式下的排他换座，改为 **`RequestFactionSelect(byte targetFaction)` / `ApplyHostFactionSelect(requesterTransportId, targetFaction)`**：直接设置 `requester.FactionSlot = targetFaction`，**不踢走/互换**同阵营已有玩家；新玩家加入多基地房间时自动分配到当前人数最少的阵营（均匀默认）。 |
| **存档玩家-阵营绑定**（`FactionOwnershipTracker.cs:52-76, 256, 2076`） | 多对一映射 | `_slotBindings` 目前是 `Dictionary<byte, SlotPlayerBinding>`，以 `Slot` 为主键，同阵营第 2 名玩家会覆盖第 1 名！ | 改为 `List<SlotPlayerBinding>`（每条记录 `{ SteamId64, PlayerName, FactionSlot }`），序列化保持向后兼容，读档重连时按 `SteamId64` / `PlayerName` 恢复对应 `FactionSlot`，不再检查 `!assignedSlots.Contains(slot)`。 |
| **断线保留与重连**（`CoopSessionManager.cs:2897-3100`） | `TransportPlayerId` 记录断线者，结合 `FactionId` 判空 | 当前假设某人断线其基地即无人管，重连要求 `!occupied.Contains(slot)` | 重连匹配 `SteamId64` / `PlayerName` 后直接恢复其原 `FactionSlot`（允许该阵营已有队友在线）；断线横幅提示“阵营 X 仍有队友在线”或“阵营 X 已无人操控”。 |

---

## 三、房间界面（大厅 UI）与随机均匀分配可行性

### 3.1 解除人数硬拦截
当前 [CoopSessionManager.cs](file:///E:/github/TABCoopMod/src/TABCoopMod/Sync/CoopSessionManager.cs#L1783-L1833) 在 `SetGameMode` 和 `EnforceMultiFactionPlayerCap` 中强制 `players > CoopLimits.MaxFactionPlayers (3)` 时拒绝或自动回退到执政官模式，且 `CoopLobbyWindow.cs` 相应联动隐藏配置。
- **改动**：多基地模式允许最多 `CoopLimits.MaxPlayers`（6 人）加入，不再因人数 >3 回退到执政官；改为在房主点击【新建生存游戏 / 从存档加载】前校验：**当前房间内至少有 2 个不同阵营有人选择**（见第五节空阵营策略）。

### 3.2 阵营选择框设计（`UI/CoopLobbyWindow.cs`）
目前 6 槽房间视图（`BuildRoomView`，`CoopLobbyWindow.cs:640-692`）采用紧凑行高 `slotH = 38u, slotGap = 6u`，每行右侧已有宽 `68u` 的 `SwapButton`（“移至此”），且类内已封装原生下拉框 `CreateNativeComboBox`（`DXTextComboBox` + `StyleLobbyComboBox`，L1974）及关闭清理 `ListView?.RemoveFromScene()`。

提供两种可行 UI 方案对比：

| 方案 | 界面形态 | 优点 | 风险与注意 |
|---|---|---|---|
| **方案 A（推荐）：左侧每行紧凑阵营下拉框（或点击切换按钮） + 右侧【我的阵营】原生 `DXTextComboBox`** | 1) 在右侧“房间操作”区（多基地模式对**所有玩家**可见）放一个标准原生 `DXTextComboBox`：**`选择阵营: [阵营1 (蓝) / 阵营2 (绿) / 阵营3 (橙) ...]`**，供本地玩家自由切换；<br>2) 左侧 6 个玩家行内：左侧色条显示**阵营色**，名字旁显示 `[阵营1]` 徽章；行尾按钮在房主视角可点击循环切换任意玩家的阵营（`换阵营`），或在本人行直接点击循环切换。 | 完全规避 6 个 `DXTextComboBox` 叠放在 `38u` 紧凑列表内可能触发的 `DXVision` 下拉层 Z 序遮挡与焦点穿透问题；代码量小、稳定性最高；动态支持 `1..MaxFactions`。 | 房主给指定客机调阵营需要点击循环，不如每行独立下拉一步到位。 |
| **方案 B：左侧 6 行每行嵌入一个 `DXTextComboBox`** | 每个已占用的玩家行右侧直接放一个 `DXTextComboBox`（本人可改自己，房主可改所有人）。 | 直观，与需求字面“加一个选择框”完全贴合。 | 需验证 `DXTextComboBox` 在 `38u` 行高下的渲染裁切、向下展开是否被下方行或窗口底边遮挡，并在 `RefreshRoomView` / 隐藏视图时对 6 个 `ListView` 统一调用 `RemoveFromScene()`，避免弹窗残留。 |

> **实施建议**：优先验证 **方案 B**（若 `DXTextComboBox` 缩放后无裁切且 Z 序置顶正常则直接采用），若引擎原生下拉框在 `38u` 行内出现渲染/遮挡瑕疵，立即无痛退回 **方案 A**（保留“我的阵营”原生选择框 + 每行快捷切换按钮）。

### 3.3 【随机均匀分配】按钮设计
- **可见性与权限**：仅在 `GameMode == CoopGameMode.MultiFaction` 且为 **房主（Host）**、状态处于 `LobbyRoomPhase.InLobby` 时显示在右侧“房间操作”区（位置紧邻出生方式/战败规则下拉框下方）。
- **分配算法（确定性均匀 + 真随机洗牌）**：
  1. 收集当前房间在线玩家列表 `peers`（共 `N` 人，`1 <= N <= MaxPlayers`）。
  2. 目标阵营数 `K = Math.Min(N, CoopLimits.MaxFactions)`（注：若房间仅 2 人则分配到 2 个阵营而非强行产生空阵营；若 `N >= MaxFactions`，则覆盖全部 `1..MaxFactions` 个阵营）。
  3. 对 `peers` 执行 Fisher-Yates 洗牌（使用系统 `Random` 即可，在大厅阶段由房主决定并广播结果，不涉及局内模拟确定性）；可选对阵营编号 `[1..K]` 也做一次洗牌，避免当 `N % K != 0` 时永远是阵营 1 多 1 人。
  4. 按轮询 `peers[i].FactionSlot = shuffledFactions[i % K]` 赋值，保证任意两个阵营人数差 **严格 `≤ 1`**。
  5. 调用 `BroadcastLobbyRoster()` 同步至所有客机并触发 `LobbyStateChanged`。
- **分配效果示例**：

| 房间人数 `N` | `MaxFactions = 3` 分配结果 | `MaxFactions = 4` 分配结果 |
| :---: | :---: | :---: |
| 2 人 | `1 / 1`（2 基地） | `1 / 1`（2 基地） |
| 3 人 | `1 / 1 / 1`（3 基地） | `1 / 1 / 1`（3 基地） |
| 4 人 | `2 / 1 / 1`（3 基地） | `1 / 1 / 1 / 1`（4 基地） |
| 5 人 | `2 / 2 / 1`（3 基地） | `2 / 1 / 1 / 1`（4 基地） |
| 6 人 | `2 / 2 / 2`（3 基地） | `2 / 2 / 1 / 1`（4 基地） |

---

## 四、可配置阵营数（`MaxFactions = 3` → 改为 `4` 即适配 4 基地）深度审计

### 4.1 单点常量重构（`Core/CoopLimits.cs`）
现有 `CoopLimits.cs:16` 定义了 `public const int MaxFactionPlayers = 3;`，命名将“人数”和“阵营数”混为一谈。建议重构为：

```csharp
public static class CoopLimits
{
    // 房间最大玩家总数（执政官与多基地共用）
    public const int MaxPlayers = 6;

    // 多基地模式最大阵营/基地数：默认 3；改为 4 即可直接适配 4 基地（上限受地图 512 网格与协议位宽约束，建议 <= 4）
    public const int MaxFactions = 3;

    // 执政官平衡增强档位上限（保持 3）
    public const int MaxBalanceEnhancementPlayers = 3;
}
```
> 颜色表 `PlayerColors` 已有 6 色（蓝/绿/橙/紫/金/品红），改为 `4` 阵营时自动获得第 4 色（紫 `MediumPurple`），无需额外补色。

### 4.2 全仓硬编码 `3` / `[4]` 逐文件盘点
以下所有位置必须全部改为引用 `CoopLimits.MaxFactions`（或 `CoopLimits.MaxFactions + 1`）：

| 模块 / 文件 | 当前硬编码点 | 改为可配置后的做法 |
|---|---|---|
| `Networking/INetworkTransport.cs` | `EffectiveFactionSlot` 校验 `<= 3`（L99） | 校验 `<= CoopLimits.MaxFactions`（非多基地模式按 `PlayerId`）。 |
| `Sync/CoopSessionManager.cs` | `MaxFactionSlots`、`GetOccupiedFactionSlotsSorted`（L2119）、`SyncLocalFactionSlotFromRoster`（L2140）、`AllocateFreeFactionSlotForJoiningPeer`（L2162-2175）、`RestoreRosterSlotsFromSavedBindings`（L2229, 2261）、`RequestSeatSwap`（L2284, 2304） | 全部改为 `CoopLimits.MaxFactions`，并改为多对一自由选阵营逻辑。 |
| `Sync/FactionContextManager.cs` | `_factions = new FactionLedger[4]`（L63）、`GetLedger`（L118）、`maxP = 3`、`for (byte p = 1; p <= 3; p++)`、`new int[4]`（L469-475）、`new List<DXEntity>[4]`（L528） | 数组统一 `new T[CoopLimits.MaxFactions + 1]`，循环上限统一 `CoopLimits.MaxFactions`。 |
| `Sync/FactionOwnershipTracker.cs` | `RegisterPendingCcOwners`（L170 `<= 3`）、流亡交接与参与阵营判定、序列化/反序列化 | 上限全部改为 `CoopLimits.MaxFactions`；`_slotBindings` 改多对一列表。 |
| `Sync/WonderCrowdfundManager.cs` | `PlayerResearchContrib = new CostBundle[4]`、`PlayerBuildContrib = new CostBundle[4]`（L107-108）、多处 `p <= 3` | 数组改为 `new CostBundle[CoopLimits.MaxFactions + 1]`；成本公式 `(2 + factionCount - 1) / 2` 天然泛化（2→1.5x, 3→2.0x, 4→2.5x）；序列化写 `byte factionCount` 长度前缀。 |
| `Sync/CoopTechManager.cs` | `_unlockedMask = new byte[4]`（L194）、`Save/Load` 硬写 `[1][2][3]`（L991-993, 1039-1041）、`ComputeHash`（L1083-1085）、`GetAuthorityState(m1,m2,m3)`（L1106）、`GetAuthorityDigestU64`（L1114-1121） | **重点改动**：数组改为 `new byte[MaxFactions + 1]`；`StateFormatVersion` 升版，写入 `byte count` 后循环读写 `1..count`（保持对旧版 v1 存档兼容读 3 字节）；`GetAuthorityDigestU64()` 用 64-bit 中高 56 bit，天然可容纳最多 **7 个阵营**的 8-bit 掩码；`GetAuthorityState` / `ApplyAuthoritativeStateFromAsync` 改为 `byte[] masks` 长度前缀传输。 |
| `Patches/FactionEconomyAndWonderPatches.cs` | 缺电调度 `new int[4]` / `for (byte p = 1; p <= 3; p++)`（L2536-2543）等 | 统一改为 `CoopLimits.MaxFactions + 1` 与 `<= CoopLimits.MaxFactions`。 |
| `Patches/MultiWaveSwarmPatches.cs` | `CollectAlivePlayerSlots`（L107 `for (byte pid = 1; pid <= 3; pid++)`） | 改为 `<= CoopLimits.MaxFactions`；其余 `BuildDispatchPlan`（L1143-1209）已基于 `alivePids` 列表动态运行，**4 基地天然对应地图 N/S/E/W 四边**，极度契合！ |
| `Determinism/StateHasher.cs` | `for (byte pid = 1; pid <= 3; pid++)`（L568） | 改为 `<= CoopLimits.MaxFactions`（`int exiledMask` 支持到 31 阵营）。 |
| `Core/GameBridge.cs` & `LocalPreferencesStore.cs` | 多处 `owner <= 3` / `for (byte pid = 1; pid <= 3; pid++)` | 统一替换为 `<= CoopLimits.MaxFactions`。 |
| `UI/MultiFactionPanel.cs` | `_recipientButtons = new NativeActionButton[3]`（L42）、`EnsureDefaultRecipient`（L104-111） | 按钮数组按 `CoopLimits.MaxFactions` 动态创建，按钮宽度按 `(panelW / (factionCount - 1))` 自适应排布。 |
| `Testing/ControlServer.cs` | `faction_state` 等调试接口的 `1..3` 循环 | 改为 `<= CoopLimits.MaxFactions`。 |

### 4.3 改为 `MaxFactions = 4` 时的非平凡技术难点（必须提前解决）

仅仅替换常量 `3 -> MaxFactions` **不足以**让 `MaxFactions = 4` 直接可用，必须同步改造以下 2 处核心算法：

1. **`MultiBaseMapGenerator.TryPickCompatibleTuple`（`MultiBaseMapGenerator.cs:799-860`）硬编码 2/3 元组**：
   - 现状：`if (n == 2)` 走 2 层 `for` 循环，否则硬写 `lim0 / lim1 / lim2` 的 **3 层嵌套循环**。如果直接把 `MaxFactions` 改为 `4`，`sectorLists[3]` 会被彻底忽略或越界！
   - **解决方案**：将 `TryPickCompatibleTuple` 重写为**通用深度优先回溯搜索（`SearchTuple(int depth, int n, ...)`）**，附带两两距离 `minCcDistSq` 剪枝与近城镇配额 `closeCount <= maxClose` 剪枝；`n = 4`、每扇区 `capPerSector = 10~12` 在剪枝后仅需数毫秒，且天然支持 `n = 2, 3, 4, ...`。
   - 同步核查 `MultiBaseMapGenerator.cs` L124 的 `Math.Min(3, profile.PlayerCount)` 改为 `Math.Min(CoopLimits.MaxFactions, profile.PlayerCount)`，以及 `targetRing`（L617）、`minCcDist`（L682）、`targetMinClusters`（L1404）按 `n` 公式化或查表。

2. **地图尺寸 `NCells` 与原版世界网格 `512` 硬上限（`CoopBalanceManager.cs:70-93`）**：
   - 原版世界网格固定为 **`levelNCells = 512`**（见 `AGENTS.md`），可玩区域为 `[0, survivalNCells]`，其外侧到 `512` 之间需要保留足够缓冲区供尸潮从四边刷出并向内行进。
   - 现状 `GetMultiFactionProfileForPlayerCount` 写死了二元三目：`n >= 3 ? 416 : 360`。
   - **4 基地推荐参数（查表 + 公式兜底）**：
     - `n = 2`：`NCells = 360`（可玩菱形 `210×210`，`AreaScale = 1.98`）
     - `n = 3`：`NCells = 416`（可玩菱形 `242×242`，`AreaScale = 2.64`）
     - `n = 4`：**建议 `NCells = 464`**（可玩菱形约 `270×270`，距离 `512` 边界仍有每侧 ~24 格缓冲，`AreaScale ≈ 3.25`，`EarlySwarmScale ≈ 0.50`，`LateSwarmScale ≈ 0.90`；切忌超过 `480` 以免边外刷怪坐标越界或贴脸刷怪）。
   - **性能提醒**：4 基地 `464×464` 地图游荡僵尸预计达 `42,000+`，对主机算力与物理步进压力显著高于 3 基地；因此默认保持 `MaxFactions = 3` 非常合理，改为 `4` 属于显式可拓展能力，开启后需实测主机 MSPT 与后期尸潮浓缩阈值。

---

## 五、关键边界规则与产品决策建议

实施前建议确认以下 5 项边界行为（已给出推荐默认值）：

1. **空阵营（某阵营 0 人选择）的处理**：
   - **推荐（方案 A）**：**只为有人选择的阵营生成基地**（复用现有的 `GetOccupiedFactionSlotsSorted()` 思路）。若 6 人选了阵营 1/2/3 则生成 3 基地；若只选了阵营 1/2（阵营 3 没人）则只生成 2 基地，避免空基地无人操作被僵尸推平（尤其在 `AnyBaseLost` 下会直接判负）。若全员都选了同一个阵营（仅 1 个阵营有人），房主点开局时弹窗提示“多基地模式至少需要 2 个不同阵营有玩家，或切换为执政官模式”。
   - 备选（方案 B）：始终强制生成全部 `MaxFactions` 个基地并要求每个阵营至少 1 人才能开局。体验上不如方案 A 灵活（如 4 人只想打 2v2 双基地时方案 A 可直接满足）。
2. **开局平衡缩放口径**：
   - 地图尺寸、基地数、奇观众筹倍率、尸潮分流路数应按 **实际激活的阵营/基地数 `activeFactions`**（而非总玩家数 6）计算，这样 6 人分 3 阵营时地图仍为 3 基地 `416×416`，符合“基地数量依然为三个，不新增”的核心要求。
   - 若担心 6 人双人共控同一基地导致发育过快，可保留现有 `Vanilla / Balanced / BalancedPlus` 预设，后续视实测再决定是否增加“人均压力微调”。
3. **同阵营玩家间的操作体验**：
   - 各自拥有独立的摄像机视角、鼠标框选、1~8 编队、本地建造幽灵框与语音提示（与执政官模式一致）；资源池、科技树、能源、人口、市场、奇观众筹额度由同阵营共享。
   - 同一阵营的两名玩家同时建造/训练时，经锁步 `CommandExecutor` 顺序执行并做资源/占格复验，后到达者若资源不足或格子已占则安全拒绝并退回本地幽灵框。
4. **流亡交接（`AllBasesLost`）下的多玩家处理**：
   - 当阵营 1 的最后一座指挥中心沦陷、剩余资产交接给存活阵营（如阵营 2）时，原属阵营 1 的所有在线玩家应同步将其 `FactionSlot` 切换为接管阵营（如阵营 2）并刷新 `CommandInterceptor.LocalPlayerId` 与账本镜像，从而直接加入存活队友阵营继续协同作战，避免沦为无法操作的旁观者。
5. **中途加入（Late Join）**：
   - 首期保持多基地模式仅支持大厅配阵营与断线原玩家重连；后续若需要，可极低成本解锁“新玩家中途加入任意存活阵营成为执政官队友”。

---

## 六、分阶段实施路线与工作量估算

| 阶段 | 核心内容 | 主要涉及文件 | 预估风险 |
|---|---|---|---|
| **Phase 1：双 ID 解耦与常量泛化** | 引入 `CoopLimits.MaxFactions = 3`；`NetCommand` 新增 `SenderPlayerId` 并修正 `IsReplayingLocalBuild` 与 `CompareSymmetricTurnCommand`；`AllyOverlayRenderer` 按 `TransportPlayerId` 跟踪视野框/Ping；`_slotBindings` 改多对一；消除全仓 `<= 3` / `[4]` 硬编码；`CoopTechManager` 升级版本化序列化与 64-bit 摘要。 | `CoopLimits.cs`, `NetCommand.cs`, `INetworkTransport.cs`, `CoopSessionManager.cs`, `FactionContextManager.cs`, `FactionOwnershipTracker.cs`, `WonderCrowdfundManager.cs`, `CoopTechManager.cs`, `FactionEconomyAndWonderPatches.cs`, `MultiWaveSwarmPatches.cs`, `StateHasher.cs`, `GameBridge.cs`, `LocalPreferencesStore.cs`, `AllyOverlayRenderer.cs`, `MultiFactionPanel.cs`, `ControlServer.cs` | **中**（触及文件较多，但均属机械清晰的参数化与字段解耦，不碰确定性内核与物理层） |
| **Phase 2：大厅选阵营与随机均匀分配** | 解除 `>3` 人禁多基地限制；新增 `LobbyFactionSelectRequest`（多对一非排他）与房主端【随机均匀分配】算法及按钮；`CoopLobbyWindow` 增加阵营选择框与阵营色/人数统计显示；开局前校验激活阵营数 `>= 2`。 | `CoopSessionManager.cs`, `CoopLobbyWindow.cs`, `INetworkTransport.cs` | **低~中**（主要关注 `DXTextComboBox` 在紧凑 6 槽下的布局与弹窗清理） |
| **Phase 3：4 基地通用化引擎适配** | 将 `MultiBaseMapGenerator.TryPickCompatibleTuple` 重构为通用 DFS `n`-元组搜索；`CoopBalanceManager.GetMultiFactionProfileForPlayerCount` 改为表驱动并预设 4 基地 `NCells=464` 参数；流亡交接同步切换同阵营全员 `FactionSlot`。 | `MultiBaseMapGenerator.cs`, `CoopBalanceManager.cs`, `FactionOwnershipTracker.cs` | **中**（4 基地全景图连通性、边界刷怪距离与帧率需实机回归验证） |
| **Phase 4：验证与回归门禁** | 1) 2P/3P 原多基地与 6P 执政官回归；<br>2) 4P/6P 多基地（2/2/2、3/2/1、同阵营并发建造/训练/奇观/市场贸易、同阵营单人断线重连、流亡交接）联机实测；<br>3) 临时改 `MaxFactions = 4` 跑 4 基地地图生成与冒烟测试验证“改单常量即可适配”；<br>4) 按 `AGENTS.md` 保留完整日志，遵循首次 RawFP 差异即停与 `≥3` 次干净重复准则。 | `scripts/verify_*.ps1`, `docs/06_PROJECT_STATUS.md` | **低** |

---

## 七、结论摘要

- **可行性**：**完全可行**，与现有“合作虚拟归属 + `FactionSlot` 分离”架构天然顺滑。
- **最核心架构要点**：务必在 `NetCommand`、指令排序、本地幽灵框去重、视野框/Ping、断线重连与存档绑定中彻底分离 **`TransportPlayerId (1..6)`** 与 **`FactionId (1..MaxFactions)`**，防止同阵营队友互相覆盖或触发排序碰撞。
- **最关键拓展要点**：单改常量 `MaxFactions = 4` 生效的前提是同步泛化 **`MultiBaseMapGenerator.TryPickCompatibleTuple`（去 2/3 硬编码循环）**、**`CoopBalanceManager`（预设 `NCells=464` 避开 512 网格边界挤压）**、**`CoopTechManager`（长度前缀序列化）** 与全仓 `<= 3` / `[4]` 数组。
