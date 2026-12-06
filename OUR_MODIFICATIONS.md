# 我们的修改跟踪文档（OUR MODIFICATIONS）

> **用途**：跟踪我们对官方 TABCoopMod 的所有自定义修改，与官方更新严格分离。
> **使用时机**：官方每次发布新版本后，按本文「整合流程」章节，把我们的修改合并到新版本。
> **为什么需要本文**：对话上下文会丢失，但本文跟着 git 仓库走，永久留存。后续任何 AI / 开发者只需读本文，即可知道"改了什么、为什么改、怎么整合"。

---

## 0. 当前状态快照

| 项目 | 值 |
|---|---|
| 官方最新版本 | v0.2.29（commit `0727464`） |
| 我们的分支 | `our-v029`（= 官方 v0.2.29 + 我们的修改） |
| 我们的提交 | `e59b9c3`（前 3 个修复）+ `7c02932`（修复 4）+ `d21b33a`（修复 5）+ `bfb23e5`（撤销 EmitHostTurns）+ `592b51a`（布防改会话暂停） |
| 已部署位置 | **主机游戏目录** `\\SHIELD-MIAO\They Are Billions\`（直接同步 dll/pdb）+ 本机游戏目录 `D:\steam\...\They Are Billions\` + 桌面 `TABCoopMod战役修复版（同步官方v0.2.29）` |
| 编译状态 | 0 警告 0 错误 |
| PR 状态 | 已提 PR #7 到官方（v0.2.28 时代），作者同意整合，待审核；修复 4/5 尚未推 PR |

> **部署约定（2026-12-06）**：主机游戏目录就是网络共享 `\\SHIELD-MIAO\They Are Billions`（本机 bash 路径 `//SHIELD-MIAO/They Are Billions`）。以后构建完直接 `cp` 新 dll/pdb 到该目录即可，不用再问主机路径。客机（本机）游戏目录是 `D:\steam\steamapps\common\They Are Billions`。

---

## 1. 修改总览（5 个修复）

我们基于官方 v0.2.27 做了 5 类修复，均已整合到 v0.2.29。官方 v0.2.28/v0.2.29 本身**未包含**这些修复。

### 修复 1：机关交互（战役 RPG 地图）
- **症状**：执政官模式战役 RPG 地图中，主机和客机都无法与机关（CInteractiveObject）交互。
- **根因**：`Interact` 是纯标记命令（空 `ExecuteImpl`）。原版游戏在 `ZXSystemGameLevel.OnSceneRightClick` 里通过 `CCommandable.SetCurrentCmd(Interact)` + 设置 `CCommandable.Target` **直接改字段**触发交互，而 TABCoopMod 的锁步回放只调用了 `Interact.Execute()`（空实现），导致这两个副作用在所有 peer 上丢失。
- **修复**：在锁步回放 `Interact` 命令时，重现 `SetCurrentCmd + SetTarget` 副作用。

### 修复 2：科技点/科技树同步
- **症状**：执政官战役，主客机科技点（ResearchPoints）、科技树解锁状态不同步。
- **根因**：科技点存在 `ZXCampaignState`（世界地图系统 `ZXSystemCampaign` 的全局状态，运行在锁步沙盒**之外**），mod 从不同步它。
- **修复**：拦截解锁/撤销科技的方法，操作后广播**全量状态**；远程应用后刷新科技树 UI。
- **重要补充（修复 6，2026-12-06）**：`ZXCampaignState`（含科技树 `IDResearchUnlocked`、科技点 `ResearchPoints`）存在**单独的 per-campaign 文件**里，不在关卡快照 `.zxsav` 里（`ZXGame.WriteSaveFile` 只存 ZXGameState；ZXCampaignState 用 `ZipSerializer.Write` 单独存，文件名由 campaign ID 生成）。所以客机加载主机关卡快照后，客机的科技树还是它自己那份（可能是旧的/空的）。此后客机一解锁，`BroadcastCampaignTechState` 就会把这份旧状态**覆盖**到主机上 → 主机科技树被清空、但 ResearchPoints 已是花过的值，表现为「科技树全丢、科技点却花出去了」。修复：在**进关卡（EnterSyncedLevel）和出关卡回世界地图（OnExitedSyncedLevelToNonMainMenu）**两个时机都由**主机重新广播一次权威科技树**，让主客机在每次关卡进出后都对齐，避免旧状态覆盖（实测：只广播进关卡不够，出关卡后客机科技树会从自己旧 campaign 文件退回，仍需再对齐一次）。

### 修复 3：英雄特长（HeroPerks）同步
- **症状**：执政官战役，主客机英雄特长界面不同步（主机点升级客机不显示，反之亦然）。
- **根因**：初版漏拦了英雄特长的选择/撤销方法。
- **修复**：拦截英雄特长方法，操作后广播全量状态；远程应用后刷新英雄面板 UI。

### 修复 4：尸潮关卡「布置防御」阶段被跳过
- **症状**：战役尸潮关卡（用帝国点数布防、点「开始」后中途不能再加单位、守完所有丧尸才结束），联机下系统自动跳过布防阶段、直接开打，玩家来不及布防而卡关。
- **根因**：布防阶段的暂停 `DXGame.Paused = true` 由 `ZXLevelExtension.StartNewLevelPaused`（`MissionType == Swarm` 时 true）提供，但这个值**只在「新游戏开场动画结束回调」里被写入**——而本 mod 为了锁步确定性主动取消了开场动画（`DisableCameraIntroAnimation`），存档加载时更是根本没有开场动画，所以 `DXGame.Paused` 一直是 false，tick 一路推进、波次按时间表触发，等于跳过了布防阶段。
- **最终方案（2026-12-06 实测确认）**：把布防阶段整体按「会话暂停」处理——
  1. `EnterSyncedLevel` 检测 `InCampaignSwarmMissionDeploymentMode`，为 true 时强制 `startPaused=true`（会话暂停 `PausedBySession=true` + `DXGame.Paused=true`）。会话暂停路径既冻结 tick（波次不触发），又会把摆放命令在当前 tick 立即 flush（防御立即落位），正好满足布防阶段需求。标志是确定性的（主客机都从任务初始化重算），所以两端同步进入暂停。
  2. 拦截 `ZXLevelState.InCampaignSwarmMissionDeploymentMode` 的 setter，在 true→false（点「开始」）时本地 `SetSessionPause(false)` 并广播 `SwarmDeploymentSync`；对端收到后清标志 + `SetSessionPause(false)`，两端一起结束暂停进入波次。
- **踩坑记录**：初版（`LockstepClock` 加 `!IsInCampaignSwarmMissionDeploymentMode()` 守卫、`EmitHostTurns` 把布防当会话暂停）方向是错的——那时误以为 `Paused` 是被 mod 清掉的，实际它从来没被设置过；`EmitHostTurns` 的会话暂停分支在「关卡刚进入、`_hostLastBroadcastTargetTick` 还停在 cur+delay」时会卡住客机 `ReadyThrough`。均已撤销，最终收敛为「EnterSyncedLevel 直接以会话暂停进入」。

### 修复 5：布防摆放命令「帝国点数」越界报错（主机无法摆放任何单位）
- **症状**：进入布防阶段后（修复 4 生效），主机端点帝国点数摆放军队/防御，单位摆不出来，日志大量 `ContractEmpireResource.get_EntityTemplate()` 抛 `ArgumentOutOfRangeException`（索引越界），并提示「主机算力导致游戏进度慢」。
- **根因**：帝国点数摆放命令 `ZX.Commands.ContractEmpireResource`（子类 `ContractEmpireArmy` 军队 / `ContractEmpireDefense` 防御）是**按槽位索引**的命令——它有个 `NSlot` 字段，`get_EntityTemplate()` 里做 `AvailableEntityTemplates[NSlot - 1]`，NSlot 从 1 开始。但 `CommandInterceptor` 没把它识别成「槽位敏感命令」（只识别了 `EntityBonusCreation`/`ExtractFromUnitHolderSlot`/`ContractMercenary` 三种），于是序列化时只存了 `CommandId`、丢了 `NSlot`，回放时 `GetCommandById` 拿到 NSlot=0 的共享实例，`[0-1]=[-1]` 越界。
- **修复**：把 `ContractEmpireResource` 也当作槽位敏感命令——
  1. `GameBridge.TryGetEmpireResourceInfo`：读 NSlot + 具体子类类型名；
  2. `CommandInterceptor` 新增分支，序列化 `BuildingTypeName = "ZX.Commands.ContractEmpireResource|{子类全名}"` + `QueueSlotIndex = NSlot`；
  3. `GameBridge.ResolveReplayCommand` 新增分支，回放时按子类类型 + NSlot 用 `Activator.CreateInstance(子类, NSlot)` 重建正确命令实例。

---

## 2. 按文件的修改清单

> 整合时，逐文件检查官方新版本是否动了这些位置。若动了，需手动合并。

### 2.1 `src/TABCoopMod/Commands/NetCommand.cs`
- **位置**：`ExecuteSingleOrBatchCommand` 方法内，`GameBridge.ExecuteCommandOnEntity(...)` 调用**之前**。
- **改动**：新增 Interact 特殊处理（8 行）。
- **代码**：
```csharp
// Interact is a pure marker command (Inmediate + empty ExecuteImpl): vanilla issues it
// via CCommandable.SetCurrentCmd + Target in OnSceneRightClick, and its base Execute does
// nothing. Reproduce that side-effect so campaign RPG "机关" interaction fires on every peer.
if (string.Equals(cmd.GetType().Name, "Interact", StringComparison.Ordinal))
{
    GameBridge.SetCommandableTargetAndCurrentCommand(executor, target, cmd);
}
```
- **识别关键字**：`SetCommandableTargetAndCurrentCommand`。

### 2.2 `src/TABCoopMod/Core/GameBridge.cs`（改动最多，共 186 行）
分 5 处改动：

**改动 A**：新增字段声明 `_mSetCurCmd`（在 `_mCurCmd` 字段附近）：
```csharp
private static MethodInfo _mSetCurCmd;
```

**改动 B**：主初始化方法里解析 `_mSetCurCmd` + Check（在 `_mCurCmd` 解析附近）：
```csharp
_mSetCurCmd = AccessTools.Method(typeof(CCommandable), ObfuscatedSymbols.Method_CCommandable_SetCurrentCmd, new[] { typeof(ZXCommand) });
...
Check(_mSetCurCmd, "CCommandable.SetCurrentCommand");
```

**改动 C**：新增方法 `SetCommandableTargetAndCurrentCommand`（重现机关交互副作用，放在 `CancelQueueSlotObject` 附近）。
- 识别关键字：`SetCommandableTargetAndCurrentCommand`。

**改动 D**：新增 CampaignTechState 相关方法（放在 `GetGameStateProperty` 之后）：
- `GetCampaignStateObject()` / `GetCampaignStateValue()` / `SetCampaignStateValue()`
- `SerializeCampaignTechState(BinaryWriter)` / `ApplyCampaignTechState(BinaryReader)`
- `WriteCampaignStringList` / `ReadCampaignStringList`
- `RefreshCampaignTechPanel()` / `TryRefreshCampaignPanel()`
- 字段：`_campaignStatePropCache`、`_mCampaignRefreshResearchPanel`、`_mCampaignRefreshHeroPanel`
- 识别关键字：`SerializeCampaignTechState`、`ApplyCampaignTechState`、`RefreshCampaignTechPanel`。

**改动 E**：新增 `TypeZXSystemCampaign` 类型声明 + 解析 + Check。
```csharp
public static Type TypeZXSystemCampaign { get; private set; }   // 声明
TypeZXSystemCampaign = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXSystemCampaign);  // 解析
Check(TypeZXSystemCampaign, $"Type ZXSystemCampaign (...)");  // Check
```

### 2.3 `src/TABCoopMod/Core/ObfuscatedSymbols.cs`（新增 6 个常量）
在 `Method_ZXGameState_SetCurrent` 附近新增：
```csharp
public const string Method_CampaignState_UnlockResearch = "#=zYQOmNDl3GrLXjDZeOA==";
public const string Method_CampaignState_UndoResearch   = "#=zbkVHqZ9cKv04ViPqdDFWadE=";
public const string Method_CampaignState_SelectHeroPerk = "#=znl8geUq8H$xB";
public const string Method_CampaignState_UndoHeroPerk   = "#=zwrsw9ZH2_NKyfHF$cQ==";
public const string Method_ZXSystemCampaign_RefreshResearchPanel = "#=zrP3F5pMF_YpL4hPZKg==";
public const string Method_ZXSystemCampaign_RefreshHeroPanel = "#=zOdOGS0vo1owb";
```
- 识别关键字：`Method_CampaignState_`、`Method_ZXSystemCampaign_Refresh`。

### 2.4 `src/TABCoopMod/Patches/CampaignTechSyncPatch.cs`（**新增文件**，94 行）
4 个 Harmony Patch 类，Postfix 触发 `CoopSessionManager.BroadcastCampaignTechState()`：
1. `Patch_CampaignState_UnlockResearch_Sync`（拦截解锁科技，参数 `string`）
2. `Patch_CampaignState_UndoResearch_Sync`（拦截撤销科技，参数 `string`）
3. `Patch_CampaignState_SelectHeroPerk_Sync`（拦截选择英雄特长，参数 `ZX.ZXHeroPerk`）
4. `Patch_CampaignState_UndoHeroPerk_Sync`（拦截撤销英雄特长，参数 `ZX.ZXHeroPerk`）

### 2.5 `src/TABCoopMod/Networking/INetworkTransport.cs`
`PacketType` 枚举新增（在 `RttPong = 0x43` 之后）：
```csharp
CampaignTechSync = 0x44
```
- **注意**：官方 v0.2.28 新增了 `PauseSyncControl = 0x25`。两者不冲突（0x25 与 0x44 不同）。

### 2.6 `src/TABCoopMod/Sync/CoopSessionManager.cs`（2 处）
**改动 A**：`OnPacketReceived` 的 switch 里新增 case（在 `RttPong` case 之后）：
```csharp
case PacketType.CampaignTechSync:
{
    if (GameBridge.ApplyCampaignTechState(r))
    {
        ModLogger.Info($"[CoopSessionManager] Applied campaign tech state from P{senderId}.");
        GameBridge.RefreshCampaignTechPanel();
    }
    break;
}
```
**改动 B**：新增公开方法 `BroadcastCampaignTechState()`（放在 `OnPacketReceived` 之后）：
```csharp
public static void BroadcastCampaignTechState()
{
    if (!IsSessionActive || Transport == null) return;
    if (Transport.ConnectedPeers == null || Transport.ConnectedPeers.Count <= 1) return;
    if (GameBridge.GetCampaignStateObject() == null) return;
    Transport.Broadcast(SendChannel.ReliableCommand, PacketType.CampaignTechSync, w =>
    {
        GameBridge.SerializeCampaignTechState(w);
    });
    ModLogger.Info("[CoopSessionManager] Broadcast campaign tech state.");
}
```
- 识别关键字：`BroadcastCampaignTechState`、`CampaignTechSync`。

### 2.7 `src/TABCoopMod/Core/GameBridge.cs`（修复 4，新增 2 个方法 + 1 个字段）
- **位置**：`IsZXWindow` 方法之后。
- **改动**：新增 `IsInCampaignSwarmMissionDeploymentMode()`、`SetCampaignSwarmMissionDeploymentMode(bool)`、私有字段 `_propSwarmDeploymentMode`。
- **说明**：通过 `typeof(ZXLevelState).GetProperty("InCampaignSwarmMissionDeploymentMode")` 读写（属性名**未混淆**，公开 auto-property）。
- 识别关键字：`IsInCampaignSwarmMissionDeploymentMode`、`SwarmDeploymentModeProperty`。

### 2.8 `src/TABCoopMod/Determinism/LockstepClock.cs`（修复 4）—— **已全部撤销，恢复原状**
- 初版在此加过 `!IsInCampaignSwarmMissionDeploymentMode()` 守卫，方向错误（误以为 Paused 被 mod 清掉，实际它从没被设置过），已撤销。最终方案不在此文件，改在 `EnterSyncedLevel`（见 2.11）。

### 2.9 `src/TABCoopMod/Patches/SwarmDeploymentSyncPatch.cs`（**新增文件**）
- **内容**：`Patch_ZXLevelState_set_SwarmDeploymentMode`，Harmony 拦截 `set_InCampaignSwarmMissionDeploymentMode`，true→false（点「开始」）时本地 `LockstepClock.SetSessionPause(false)` + 调 `CoopSessionManager.BroadcastSwarmDeploymentEnded()`；`SuppressBroadcast` 重入守卫。
- 识别关键字：`SwarmDeploymentSyncPatch`、`SuppressBroadcast`、`SetSessionPause(false)`。

### 2.10 `src/TABCoopMod/Networking/INetworkTransport.cs`（修复 4）
- `PacketType` 新增 `SwarmDeploymentSync = 0x45`。

### 2.11 `src/TABCoopMod/Sync/CoopSessionManager.cs`（修复 4，3 处）
1. `EnterSyncedLevel` 开头：`if (GameBridge.IsInCampaignSwarmMissionDeploymentMode()) startPaused = true;`（布防阶段以会话暂停进入）。
2. `OnPacketReceived` switch 新增 `case PacketType.SwarmDeploymentSync`（清标志 + `SetSessionPause(false)`，`SuppressBroadcast` 包裹）。
3. 新增公开方法 `BroadcastSwarmDeploymentEnded()`。
- 识别关键字：`SwarmDeploymentSync`、`BroadcastSwarmDeploymentEnded`。

### 2.12 `src/TABCoopMod/Core/GameBridge.cs`（修复 5，4 处）
1. 字段：`_typeContractEmpireResource`、`_propEmpireCmdNSlot`（在 `_propMercCmdEntity` 附近）。
2. 初始化：`_typeContractEmpireResource = GameAssembly.GetType("ZX.Commands.ContractEmpireResource")` + `_propEmpireCmdNSlot`（类名**未混淆**）；`Check(_typeContractEmpireResource, ...)`。
3. 新增方法 `TryGetEmpireResourceInfo(command, out slot, out subTypeName)`（只读 NSlot 和 `GetType().FullName`，**绝不读 Entity**，避免 NSlot<=0 时触发 `EntityTemplate` 越界）。
4. `ResolveReplayCommand` 新增分支：`typeOrSlotTag.StartsWith("ZX.Commands.ContractEmpireResource|")` → `Activator.CreateInstance(子类, (int)slotIndex)` 重建。
- 识别关键字：`TryGetEmpireResourceInfo`、`ContractEmpireResource`、`_propEmpireCmdNSlot`。

### 2.13 `src/TABCoopMod/Patches/CommandInterceptorPatch.cs`（修复 5，1 处）
- 在 `ContractMercenary` 分支后新增 `else if (TryGetEmpireResourceInfo(...))`：`extraTypeOrSlotTag = $"ZX.Commands.ContractEmpireResource|{子类全名}"`，`extraSlotIndex = NSlot`；NSlot<=0 时忽略。
- 识别关键字：`TryGetEmpireResourceInfo`、`ContractEmpireResource`。

---

## 3. 关键混淆符号精确清单（⚠️ 极易看错，必须字节级核对）

> Eazfuscator 混淆名的**末尾等号数量**极易看错（`=` vs `==`），一旦少写/多写，patch 会**静默失效**（编译通过但运行时不匹配）。整合后必须重新用 `ilspycmd` 反编译核对。

| 常量名 | 精确值 | 末尾 | 用途 |
|---|---|---|---|
| `Method_CCommandable_SetCurrentCmd` | `#=zQKpiMFU=` | 1 个 `=` | 机关交互（官方已有常量） |
| `Method_CampaignState_UnlockResearch` | `#=zYQOmNDl3GrLXjDZeOA==` | **2 个 `=`** | 解锁科技 |
| `Method_CampaignState_UndoResearch` | `#=zbkVHqZ9cKv04ViPqdDFWadE=` | 1 个 `=` | 撤销科技 |
| `Method_CampaignState_SelectHeroPerk` | `#=znl8geUq8H$xB` | 无 | 选择英雄特长 |
| `Method_CampaignState_UndoHeroPerk` | `#=zwrsw9ZH2_NKyfHF$cQ==` | **2 个 `=`** | 撤销英雄特长 |
| `Method_ZXSystemCampaign_RefreshResearchPanel` | `#=zrP3F5pMF_YpL4hPZKg==` | **2 个 `=`** | 科技树 UI 刷新 |
| `Method_ZXSystemCampaign_RefreshHeroPanel` | `#=zOdOGS0vo1owb` | 无 | 英雄面板 UI 刷新 |

**字段（GameBridge 已有，机关交互依赖，非我们新增）**：
| 字段 | 精确值 | 类型 |
|---|---|---|
| CCommandable.CurrentCmd | `#=z8dbvOmM=` | ZXCommand |
| CCommandable.Target | `#=zyCiF7Lo=` | ZXCommandTarget（struct） |

**类型**：
| 类型 | 完整名 |
|---|---|
| ZXCampaignState | `ZX.ZXCampaignState` |
| ZXHeroPerk | `ZX.ZXHeroPerk` |
| ZXSystemCampaign | `#=zUsJtyOzSfYDnqdeHjCSzszBbekLj`（`Type_ZXSystemCampaign` 常量） |

**非混淆符号（修复 4 用，无需字节级核对）**：
| 符号 | 值 |
|---|---|
| 属性 `ZXLevelState.InCampaignSwarmMissionDeploymentMode` | 公开 auto-property，**名字未混淆**，直接用 `GetProperty` 按名访问 |
| 其 backing field | `#=zREH5BKQkRhNBMpXgGEWz3sbZrLQw3YrKjNXA5qcWA2s8YeK_7g==`（仅 setter/getter 内部访问，**不序列化**，每次载入由任务初始化重算） |

---

## 4. 整合流程（每次官方更新后照此操作）

### 步骤
```bash
cd "E:/自己开发的各类东西/亿万僵尸/TABCoopMod"

# 1. 拉取官方最新代码（只读，不推送到官方）
git fetch origin

# 2. 看官方新版本改了哪些 commit（以 v0.2.28 为基准举例）
git log --oneline v0.2.28..origin/master

# 3. 查看官方是否动了我们修改的文件（重点）
git diff --stat v0.2.28 origin/master

# 4. 建新分支（基于官方最新 master）
git checkout -b our-v0.2.XX origin/master

# 5. cherry-pick 我们的提交（把我们的 commit 重放到新版本）
git cherry-pick 78af722   # 若后续有多个 commit，按顺序逐个 cherry-pick

# 6. 若有冲突，手动解决后 git add + git cherry-pick --continue

# 7. 编译验证
dotnet build src/TABCoopMod/TABCoopMod.csproj -c Release
```

### 冲突处理要点
- 我们的修改和官方改动**位置错开**时，cherry-pick 会**零冲突**自动合并（v0.2.27→v0.2.28 就是零冲突）。
- 若冲突，逐个文件看：官方改了什么、我们改了什么，保留双方逻辑。

### 整合后必须做的验证（⚠️ 关键，别跳过）
1. **编译**：`dotnet build` 必须 0 错误。
2. **符号核对**：官方若改动过 `ZXCampaignState` / `ZXSystemCampaign` / `CCommandable`，用 `ilspycmd` 重新反编译，核对第 3 节的混淆名是否仍匹配（尤其末尾等号）：
   ```bash
   cd "D:/steam/steamapps/common/They Are Billions"
   DOTNET_ROLL_FORWARD=Major ilspycmd TheyAreBillions.exe -t ZX.ZXCampaignState > /tmp/zxcampaignstate.txt
   grep -oP 'void #=zYQOmNDl3GrLXjDZeOA=*' /tmp/zxcampaignstate.txt | head -1 | cat -A
   ```
   （`cat -A` 会显示行尾 `$`，可精确看出末尾几个等号。）
3. **双方改动都在**：grep 确认我们的关键字（`SetCommandableTargetAndCurrentCommand`、`CampaignTechSync` 等）和官方新功能关键字都存在。

---

## 5. Git 策略说明（重要）

- **`commit` ≠ `push`**：我们所有提交都在**本机** git 仓库（`E:\...\TABCoopMod\.git`），**从不 push 到官方 GitHub**（没有权限）。
- 官方代码通过 `git fetch origin` 拉取（只读）。
- 我们的修改以**独立 commit** 形式存在，用清晰的 commit message 标记（前缀建议 `fix:` 或 `our:`）。
- 维护分支命名：`our-vX.Y.Z`（= 官方 vX.Y.Z + 我们的修改）。
- 本文档 `OUR_MODIFICATIONS.md` 也属于"我们的修改"，应随整合一起保留。

---

## 6. 注意事项 / 历史坑

1. **混淆名末尾等号**：`#=zYQOmNDl3GrLXjDZeOA==`（2 个 `=`）曾误写为 1 个 `=`，导致解锁科技 patch 静默失效。**任何混淆名必须 cat -A 核对**。
2. **`Check()` 是安全的**：GameBridge 里的 `Check(obj, desc)` 不抛异常，只记日志（`MISSING BINDING`），可放心给新符号加 Check 做诊断。
3. **Harmony Patch 容错**：`ModAppDomainManager.Initialize()` 逐个 try-catch patch 类，单个 patch 失败只 `failed++` 跳过，不中断 mod。
4. **ilspycmd 版本问题**：需 `DOTNET_ROLL_FORWARD=Major`（.NET 6 vs 8）。
5. **lib 引用目录**：构建前需先跑 `extract_sdk.ps1` 生成 `lib/`（从游戏 exe 解密内嵌 dll），否则报 1029 错。
6. **广播是「全量状态」而非逐条操作**：对端 `ApplyCampaignTechState` 直接写字段，不经过解锁/撤销方法，故无回环。撤销科技会递归触发多次广播，冗余但最终一致。
7. **尸潮布防阶段**：`InCampaignSwarmMissionDeploymentMode` 是**非混淆**公开属性。布防的暂停由 `EnterSyncedLevel` 检测该标志后以「会话暂停」进入（`startPaused=true`），「开始」由拦截 setter true→false 广播 `SwarmDeploymentSync` 并两端 `SetSessionPause(false)`。**不要再在 LockstepClock / EmitHostTurns 里对布防做特殊处理**（那是错误的初版方向）。

---

## 7. 变更历史

| 日期 | 内容 |
|---|---|
| 2026-12-05 | 初次整合：官方 v0.2.28 + 3 个修复（机关交互、科技同步、英雄特长同步），零冲突 |
| 2026-12-05 | 整合官方 v0.2.29（多阵营建筑归属修复 + 快照重载加固），cherry-pick 零冲突，编译 0 错误 |
| 2026-12-06 | 新增修复 4：尸潮关卡「布置防御」阶段被跳过（LockstepClock 保留布防暂停 + setter 广播「开始」+ EmitHostTurns 按会话暂停处理），编译 0 错误 |
| 2026-12-06 | 新增修复 5：帝国点数布防命令 NSlot 越界（ContractEmpireResource 纳入槽位敏感命令序列化 + ResolveReplayCommand 重建实例），编译 0 错误 |
| 2026-12-06 | 撤销修复 4 第 3 点（EmitHostTurns 把布防当会话暂停）——实测布防阶段 Paused=false、tick 在推进，该改动会让客机 ReadyThrough 停住而脱节；布防摆放命令走正常广播路径即可同步 |
| 2026-12-06 | 修复 4 最终收敛：布防阶段改为 `EnterSyncedLevel` 以「会话暂停」进入（startPaused=true），「开始」两端 `SetSessionPause(false)`；撤销 LockstepClock 守卫，恢复原状 |
| 2026-12-06 | 修复 6：科技树丢失——ZXCampaignState 存在单独 per-campaign 文件（不在关卡快照里），客机加载快照后科技树是旧值，解锁时用旧状态覆盖主机导致科技树清空；`EnterSyncedLevel` 时主机重新广播权威科技树对齐 |
| 2026-12-06 | 修复 6 补充：只广播进关卡不够，出关卡回世界地图（`OnExitedSyncedLevelToNonMainMenu`）也要主机重发一次权威科技树，否则客机退出关卡后科技树从自己旧 campaign 文件退回、解锁时仍会覆盖主机 |
