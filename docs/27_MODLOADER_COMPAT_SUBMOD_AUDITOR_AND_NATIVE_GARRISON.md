# 27 — `TABModLoader` 单包双运行时兼容、子模组同步安全自动审计与原生一键上塔技术文档 (`v0.3.0`)

> **关联代码与脚本**：
> - **双运行时探测与符号适配**：[`ModLoaderCompat.cs`](../src/TABCoopMod/Core/ModLoaderCompat.cs)、[`ObfuscatedSymbols.cs`](../src/TABCoopMod/Core/ObfuscatedSymbols.cs)、[`ModAppDomainManager.cs`](../src/TABCoopMod/Bootstrap/ModAppDomainManager.cs)、[`EnergyGridMultiBasePatch.cs`](../src/TABCoopMod/Patches/EnergyGridMultiBasePatch.cs)、[`CoopTechPatches.cs`](../src/TABCoopMod/Patches/CoopTechPatches.cs)、[`LockstepClock.cs`](../src/TABCoopMod/Determinism/LockstepClock.cs)、[`generate_modloader_symbol_map.ps1`](../scripts/generate_modloader_symbol_map.ps1)
> - **子模组同步安全静态审计与大厅门控**：[`ModLoaderSubModAuditor.cs`](../src/TABCoopMod/Core/ModLoaderSubModAuditor.cs)、[`ModInfo.cs`](../src/TABCoopMod/Core/ModInfo.cs)、[`INetworkTransport.cs`](../src/TABCoopMod/Networking/INetworkTransport.cs)、[`SteamP2PTransport.cs`](../src/TABCoopMod/Networking/SteamP2PTransport.cs)、[`CoopSessionManager.cs`](../src/TABCoopMod/Sync/CoopSessionManager.cs)、[`CoopLobbyWindow.cs`](../src/TABCoopMod/UI/CoopLobbyWindow.cs)
> - **原生同步一键上塔与多阵营跨塔撤兵**：[`TowerGarrisonManager.cs`](../src/TABCoopMod/Sync/TowerGarrisonManager.cs)、[`GameBridge.cs`](../src/TABCoopMod/Core/GameBridge.cs)、[`NetCommand.cs`](../src/TABCoopMod/Commands/NetCommand.cs)、[`PauseAndSpeedInputPatch.cs`](../src/TABCoopMod/Patches/PauseAndSpeedInputPatch.cs)、[`LocalPreferencesStore.cs`](../src/TABCoopMod/Core/LocalPreferencesStore.cs)、[`ControlServer.cs`](../src/TABCoopMod/Testing/ControlServer.cs)、[`verify_tower_garrison.ps1`](../scripts/verify_tower_garrison.ps1)

---

## 1. 背景与 `v0.3.0` 架构目标

社区中相当一部分《They Are Billions》玩家使用反混淆定制版主程序 **`TABModLoader`（`AX.ModLoader v1.1.9+`）** 来挂载各类快捷操作子模组，而另一部分玩家使用 Steam 原版（Eazfuscator 混淆版 `v1.0.14.29`）。此前两者之间存在三道壁垒：
1. 原版符号全为 `#=z...` 混淆名，而 `TABModLoader` 将全部类型、方法、字段还原为明文名称并改写了供电网等子系统，导致原版联机 Mod 无法在 `TABModLoader` 下注入；
2. 异构环境（一方原版、一方 `TABModLoader`，或单方挂载了修改战斗/数值的子模组）若直接联机，必然在几秒内发生严重 `StateChecksum` 失步；
3. 社区使用率最高的功能——**一键上塔（Auto Tower Garrison）** 在第三方小助手模组中采用了非多阵营感知逻辑且存在提前在本地改写 `CCommandable` 状态的行为，无法安全用于联机（尤其是独立基地多阵营模式）。

`v0.3.0` 通过**同一份发行包（免改覆盖根目录安装方式）**一次性解决了以上全部问题，并与 `docs/26` 的**后期极限尸潮分级自适应算法替换体系（`SwarmAlgorithmicOptManager`）**共同构成 `v0.3.0` 大版本基线。

---

## 2. `TABModLoader` 内部机制与单包双运行时适配细节

### 2.1 `TABModLoader` 运行时结构（供后续维护备查）

经离线元数据拆解与沙盒实测，`TABModLoader`（以 `v1.1.9` 为基准）的核心事实如下：
- **本质是重编译反混淆版 `TheyAreBillions.exe`**：它并非外置加载器 DLL，而是直接替换了 `TheyAreBillions.exe`（并移除 Eazfuscator 反篡改壳），在主程序集内嵌了 `AX.ModLoader` 命名空间（核心类为 `AX.ModLoader.ModManager`、`AX.ModLoader.Mod`、`AX.ModLoader.ModInfo`）。
- **子模组加载目录与时机**：游戏启动进入 `Main` 初始化时，`ModManager.Instance` 扫描 `<游戏根目录>\Mods\<子目录>\manifest.json`，加载外部 `.dll` 并实例化继承自 `AX.ModLoader.Mod` 的入口类（列表保存在 `ModManager.Instance` 的 `Mods` / `_loadedMods` 中）。
- **内嵌 Harmony 版本**：`TABModLoader v1.1.9` 内置 `0Harmony.dll` **`2.4.2.0`**。为避免同一 AppDomain 内出现 `2.3.3` 与 `2.4.2` 双版本程序集绑定冲突，`TABCoopMod.csproj` 已统一升级 `Lib.Harmony` 至 **`2.4.2`**。

### 2.2 免改安装方式的双运行时自动探测流程

得益于 `.NET Framework 4.6` 的 `AppDomainManager` 注入机制（由 `TheyAreBillions.exe.config` 引导），**无论玩家是否安装了 `TABModLoader`，安装方式完全一致（直接解压覆盖到游戏根目录）**：

1. CLR 创建默认域时最先实例化 [`ModAppDomainManager`](../src/TABCoopMod/Bootstrap/ModAppDomainManager.cs)，早于 `TheyAreBillions.exe` 的 `Main()` 与 `AX.ModLoader.ModManager`；
2. 当 `AppDomain.CurrentDomain.AssemblyLoad` 捕获到 `TheyAreBillions` 程序集加载时：
   - [`ModLoaderCompat.Initialize(loaded)`](../src/TABCoopMod/Core/ModLoaderCompat.cs) 通过纯反射检查 `loaded.GetType("AX.ModLoader.ModManager", throwOnError: false)`（**零编译期硬引用**，原版环境下绝不触发 `TypeLoadException`）；
   - [`ObfuscatedSymbols.ApplyRuntimeProfile(ModLoaderCompat.IsModLoaderRuntime)`](../src/TABCoopMod/Core/ObfuscatedSymbols.cs) 将全部 `418` 项符号常量一次性切换至 `TABModLoader` 明文符号配置（原版环境下保持默认 `#=z...` 常量，`diffs = 0`）；
   - [`GameBridge.InitializeAndValidate()`](../src/TABCoopMod/Core/GameBridge.cs) 执行全量反射自检，在原版与 `TABModLoader` 双环境下均达成 **`0 missing (verified=387)`**、Harmony **`failed-tolerant=0`**。

### 2.3 重要踩坑备忘：`Lib.Harmony 2.4.2` 触发 `DXEntityTemplate..cctor()` 冷启动异常

> [!CAUTION]
> **未来升级 Harmony 或新增 `DXEntity` 构造器补丁时必读**：
> 从 `Lib.Harmony 2.3.3` 升级至 `2.4.2` 后，Harmony 在 `PatchAll()` 阶段编译 `DXEntity..ctor` 补丁跳板时会提前触发 `DXVision.DXEntityTemplate` 的静态构造函数 `..cctor()`。
> `DXEntityTemplate..cctor()` 内部会调用 `DXProject.get_EntityTypes()` -> `Enumerable.Where(DXProject.GameTypes, ...)`；但在 `ModEntry.Initialize()` 执行时，引擎尚未运行 `DXProject.LoadFromFile()`，`DXProject.GameTypes` 仍为 `null`，导致抛出 `ArgumentNullException("source")` 并把 `DXEntityTemplate` 永久锁死在 `TypeInitializationException` 状态！
>
> **根因修复**（位于 [`ModAppDomainManager.cs`](../src/TABCoopMod/Bootstrap/ModAppDomainManager.cs) `ModEntry.Initialize` 顶部）：在执行任何 `Harmony` 补丁前，若检测到 `DXProject.GameTypes == null`，先预填最小非空占位列表 `new List<Type> { typeof(DXEntity) }`；数毫秒后引擎原生的 `DXProject.LoadFromFile()` 会用完整实体类型表正常覆盖 `DXProject.GameTypes`，无任何残留副作用。

### 2.4 `TABModLoader` 重写的三大核心模拟差异与专门适配

`TABModLoader` 并非单纯“重命名符号”，还重构了以下三处底层逻辑（这也是**为什么坚决不放行“原版 ↔ `TABModLoader` 跨运行时混联”**的根本技术原因）：

| 子系统 | Steam 原版 (`v1.0.14.29`) | `TABModLoader` (`v1.1.9`) | `TABCoopMod` 双运行时兼容策略 |
|---|---|---|---|
| **供电网拓扑与增量更新** | `ZXSystemMapLayers` 维护二维 `int[,]` 引用计数网格，由 4 个增量增减方法更新 | 完全重写为 `SysMiniMapUpdater`：无增量引用计数，改为 0 参 `UpdateEntitiesEnergy()` 驱动 `RebuildReachability(List<Point> ccCells)` BFS + 2 参 `RebuildEnergyMap(List<CEnergyTransferer>, List<Point>)` | 在 `ModLoader` 下短路原版 4 个增量 Prefix，改由 `ModLoaderMultiBaseEnergyPatch` Hook `RebuildReachability(List<Point>)` 注入多阵营全部存活 `CommandCenter.Cell` 种子，并在 `CoopTechPatches` 同时兼容 2 参 `RebuildEnergyMap` 快照同步 |
| **逻辑帧实体遍历调用** | `DXGame.UpdateGameLogic` 内直接生成 `callvirt DXEntity.Update()` | 改写为外包异常隔离静态调用 `call DXGame.UpdateEntityIsolated(DXEntity)` | `LockstepClock.GameUpdateLogicActiveEntitiesTranspiler` 同时识别 `DXEntity.Update` 与 `DXGame.UpdateEntityIsolated` 两种锚点指令 |
| **血条/状态条渲染坐标** | `OEntityMeter.OnRender` 读取 `DXEntity.get_Position()` | 改写为读取 `DXEntity.get_SpriteAnchor()` | `LockstepClock.OEntityMeterOnRenderVisualPosPatch` 同时匹配 `get_Position` 与 `get_SpriteAnchor`（对非偏移雪碧图二者等价） |

> **为什么不开放“原版 ↔ `TABModLoader` 跨运行时混联”**：
> 除上述供电网 BFS 遍历顺序与异常隔离包装外，`TABModLoader` 后续版本随时可能继续调整内部辅助实现。**同为原版**或**同为同一版本 `TABModLoader`** 联机时，双端字节码 100% 对称，实测帧同步偏移率与性能表现和原版完全一致；而跨运行时混联存在长局隐性分叉风险。因此 [`ModInfo.HandshakeVersionTag`](../src/TABCoopMod/Core/ModInfo.cs) 在原版保持纯 `"0.3.0"`（100% 向下兼容线上协议格式），在 `TABModLoader` 端生成 `"0.3.0+ModLoader-1.1.9"`，由 Steam 大厅 `"tab_coop_ver"` 与 TCP/P2P 握手层自动拦截异构混联并在大厅给出中文红框修正指引。

---

## 3. 子模组两级静态同步安全自动审计器 (`ModLoaderSubModAuditor`)

为了让 `TABModLoader` 玩家在不破坏联机帧同步的前提下自由使用纯客户端辅助（QoL）子模组，[`ModLoaderSubModAuditor.cs`](../src/TABCoopMod/Core/ModLoaderSubModAuditor.cs) 在进入联机大厅时对所有已加载外部子模组执行**两级静态审计**（8 个模组总耗时仅 `~40 ms`，结果按子模组列表缓存）：

### 3.1 两级判定流水线

1. **Stage 1（目录与清单扫描）**：
   - 检查 `manifest.json` 与模组目录文件：凡声明修改战役/规则，或携带 `ZXRules.dat`、`ZXCampaign.dat`、`*.dxprj`、`*.zxlvl` 数据表覆盖的模组，立即判定为 **`SyncAffecting`（拦截）**；
   - 若目录不含任何 `.dll` 且无上述规则数据文件（纯文本翻译、UI 贴图、本地音效包），直接判定为 **`ClientSafe`（放行）**。
2. **Stage 2（类型继承 + Harmony 落点白名单 + ECMA-335 CIL 字节码扫描）**：
   - **自定义模拟类型检查**：若子模组定义了继承自 `DXEntity`、`DXComponent`、`ZXCommand`、`ZXMayor` 的新类型（对端无此类型无法序列化/回放），判定为 **`SyncAffecting`**；
   - **Harmony 补丁落点白名单**：通过 `Harmony.GetAllPatchedMethods()` 枚举该子模组程序集实际挂载的全部补丁目标方法。目标必须严格位于客户端表现层（GUI 控件、`VibrateCamera` / 镜头缩放平移、`ZXControlCommandsManager` 按键面板、本地 `CSelectable` 选区、本地化文本 `ZXGame.W`、`DXSoundSystem` 音效）；凡 Hook `CEntityWatcher`、`Proyectile`、`Build.PerformBuild`、`ZXLevelGenerator`、`ZXLevelState`、`ZXLevelEvent`、`CBuildable` 等模拟/生成逻辑的，直接定位并输出具体被 Hook 的类名与方法名予以拦截；
   - **CIL 方法体写操作扫描**：逐方法扫描子模组全部 CIL 指令流：
     - **拦截**：改写非值类型游戏世界字段（`stfld` / `stsfld`）、反射调用/反射写（`MethodBase.Invoke` / `FieldInfo.SetValue` / `PropertyInfo.SetValue`）、消耗同步随机数或全局 ID（`DXRandom` / `DXGuid` / `CreateInstance`）、直接改写 `DXGame.set_Paused` / `set_GameSpeed`、以及调用非只读世界变更方法（如 `AddGold`、`AddDamage`、`CCommandable.set_Command`）；
     - **放行关键点**：子模组只读读取游戏状态，并最终通过正规 **`ZXCommand.Execute` / `ZXControlCommandsManager.ManageKey`** 触发指令的行为是安全的——因为 `TABCoopMod` 已在 `ZXCommand.Execute` 挂载锁步拦截器，所有经正规命令入口触发的操作都会被自动捕获并广播为 `NetCommand`，不会产生单端平行世界。

### 3.2 握手协议与大厅非对称放行策略

- **`ClientSafe` 子模组不计入握手冲突后缀**：例如主机装有 `NoShake` + `Custom Command Keys` + `Mesugaki`，客机未装任何子模组，双端 `HandshakeVersionTag` 均为 `"0.3.0+ModLoader-1.1.9"`，可直接准备并开启联机，大厅绿框提示 `✓ 已自动放行客户端辅助模组：...`。
- **`SyncAffecting` 子模组精确阻断**：一旦任一端存在 `SyncAffecting` 子模组，本端锁死准备/开局按钮，并在握手标签附加 `"+Mods(ModName)"` 通知对端，大厅红框精确列出是哪一个子模组的哪一处 Hook 或写操作影响了同步（提示纯客户端辅助模组无需关闭）。

### 3.3 社区真实子模组审计参考档案（供日后玩家支持与规则维护查阅）

| 社区子模组 (`Id` / 版本) | 功能概述 | 审计分类 | 静态审计命中的底层依据 |
|---|---|---|---|
| `NoShake` (`v1.0.0`) | 禁用屏幕震动 | `ClientSafe` ✅ | 仅 Hook `ZXSystem_GameLevel.VibrateCamera`，无世界写操作 |
| `Custom Command Keys` (`v1.0.0`) | 自定义命令面板快捷键 | `ClientSafe` ✅ | 仅 Hook `ZXControlCommandsManager.ManageKey`/`OnKeyDown`，走标准指令触发 |
| `Mesugaki` (`v1.0.0`) | 结算界面文本与本地音效 | `ClientSafe` ✅ | 仅 Hook `ZXGame.W` 与 `DXSoundSystem.PlaySound`（使用 `System.Random` 而非 `DXRandom`） |
| `TABHelper` (`v1.0.12`) | 一键上塔 / 快捷键小助手 | `ClientSafe` ✅ | 仅 Hook `ZXSystem_GameLevel.OnKeyDown` 与选区查询；注：`F` 键在 `v0.3.0` 中已被本 Mod 高优先级多阵营原生上塔接管 |
| `Confident Archer` (`v1.0.0`) | 弓箭手防过量射击 AI | `SyncAffecting` ❌ | Hook 模拟索敌 `CEntityWatcher.UpdateNearestEnemy` 与 `Proyectile` |
| `Building Alignment` (`v1.0.3`) | 建造网格吸附与撤销重做 | `SyncAffecting` ❌ | Hook `Build.PerformBuild` / `CanPayResources` 且调用 `CreateInstance` 消耗 `DXGuid` |
| `Auto Pause On Payday` (`v1.0.0`) | 发工资自动暂停 | `SyncAffecting` ❌ | Hook `ZXLevelState.OnCommandCenterGoldGenerated` 并直接调用 `DXGame.set_Paused` |
| `高级地图设置` (`v1.0.4`) | 地图尺寸与生成参数扩展 | `SyncAffecting` ❌ | Hook 地图生成器 `ZXLevelGenerator.Create` |
| `亿万人类 (WeAreBillions)` (`v1.1.4`) | 资源/伤害/秒建修改器 | `SyncAffecting` ❌ | Hook `ZXLevelEvent` / `CBuildable` 并直接调用 `AddGold` / `AddDamage` |

---

## 4. 原生同步一键上塔与多阵营跨塔撤兵 (`TowerGarrisonManager`)

为让 Steam 原版与 `TABModLoader` 玩家无需依赖任何外部插件即可获得完美适配联机（尤其是多阵营独立基地模式）的驻塔体验，内置了 [`TowerGarrisonManager`](../src/TABCoopMod/Sync/TowerGarrisonManager.cs)。

### 4.1 原版驻塔/卸兵底层反编译关键事实（供后续维护备查）

1. **`CUnitsHolder` 槽位结构**：
   - `ZX.Components.CUnitsHolder` 内部持有定长 `DXEntityRef[4]` 数组（属性名 `Slots`、`NTotalSlots`、`NSlotsUsed`、`HasFreeSlots`、`UnitsInside` 在原版与 `TABModLoader` 中**均未混淆**）。
   - 卸下第 `k` 槽单位时，引擎仅将 `Slots[k]` 置空（`null`），**不会左移紧凑后续槽位**。
2. **进塔指令必须取塔旁可达邻格而非塔中心**：
   - 防卫塔本身占据 `1×1` 阻挡格，原版右键进塔在 `_OWorld_MouseRightDown` 中并非直接把 `tower.Position` 赋给 `Travel` 的 `_Position`，而是计算 `DXWorldGrid.GetNearestAvailablePositionNearToDestiny(1, unit.Cell, tower.Position, 10) ?? tower.Position`，同时将 `ZXCommandTarget._Entity` 设为该防卫塔。按每个士兵所在方位计算邻接可达点还能让多方向士兵自然停靠在塔四周最近边缘进塔。
3. **`ExtractFromUnitHolderSlot` 的落点陷阱**：
   - 原版 `ExtractFromUnitHolderSlot`（`TargetType = Position`）在把士兵移出塔后，不仅根据 `target._Position` 寻找塔周落点格，**还会紧接着对该士兵执行一次 `Travel.Execute(unit, target)`**！
   - 若程序化派发卸兵指令时把 `TargetPosition` 误传为 `(0, 0)` 或远端鼠标点，出塔士兵会立刻离开防线长途跋涉。因此 `TowerGarrisonManager` 按槽位索引 `0..3` 沿塔四周四个正交方向调用 `DXWorldGrid.GetNearestAvailableCellAroundAreaNearToDestiny(1, tower.CellArea, desiredCell, 10)` 计算紧贴塔边的独立落点格，使 1~4 名出塔士兵均匀散开并原地驻守在塔旁。

### 4.2 多阵营双层优先级匹配与跨阵营兵主撤兵

- **一键上塔（默认 `F`，`Ctrl+F` 每座完全空塔仅进 1 人，`Shift+F` 追加队列，默认半径 `40` 格）**：
  - **三种触发上下文**：① 仅选中部队 → 自动搜寻半径内空位塔；② 仅选中防卫塔 → 自动拉取半径内己方闲置可进塔步兵（严禁拉取队友步兵）；③ 同时框选部队与塔 → 仅在所选部队与所选塔之间配对。
  - **在途预占扣减**：统计全图当前正以 `Travel` 走向某座塔的在途步兵数并计入该塔已用名额，连续多次框选不同小队按 `F` 时会自动分流至下一座空塔，杜绝 8 名狙击手同抢一座 4 人塔。
  - **多阵营双层优先级**：第 1 优先级仅匹配半径内的**己方防卫塔**；仅当己方塔空位全部填满且仍有剩余未分配步兵时，第 2 优先级自动借用半径内的**队友空位塔**，并在顶部弹出提示 `一键上塔: 己方塔 X 人，借用队友塔 Y 人 (按 V / Alt+F 可撤回)`。
- **一键下塔撤回己方兵（默认 `V` 或 `Alt+F`）**：
  - **三级目标解析**：① 当前选中的防卫塔 → ② **鼠标悬停指向的防卫塔**（绕过 `CSelectable` 队友建筑禁选限制，通过 `DXWorldGrid` 坐标命中直接定位不可选中的队友塔！）→ ③ 鼠标/当前相机视野中心 `40` 格内的全部防卫塔。
  - **严格的兵主归属隔离与双重鉴权**：仅提取槽位内属于本人的士兵（同塔混驻的队友士兵完好保留）；指令标签编码为 `"ZX.Commands.ExtractFromUnitHolderSlot|<expectedUnitId>"`，[`CommandExecutor`](../src/TABCoopMod/Commands/NetCommand.cs) 与 [`GameBridge.ResolveReplayCommand`](../src/TABCoopMod/Core/GameBridge.cs) 在锁步执行拍按 `expectedUnitId` 精确定位实时槽位，并校验「执行玩家是塔主 **或** 执行玩家是该槽位士兵主人」，彻底杜绝网络延迟窗口内误踢队友驻兵的竞态。
- **原版键位零冲突与外部小助手兼容**：
  - 未选中可进塔步兵且未选中防卫塔（如选中指挥中心或空选）时按 `F` 直接放行给原版打开「防御建筑栏（`CategoryDeffense`）」；同时通过 `GameBridge.IsKeyBoundToCommand` 动态避让玩家在 `Standard / WASD / Custom` 中绑定的镜头、暂停、编队及当前单位技能热键。
  - `Patch_LevelSys_PauseKey` 标记 `[HarmonyPriority(Priority.High)]`，即使 `TABModLoader` 玩家同时启用了 `TABHelper`，也会由本 Mod 的多阵营同步上塔优先接管 `F` 键，避免双触发。
  - 玩家可在 `我的文档\My Games\They Are Billions\TABCoopMod_Prefs.txt` 自定义 `tower_garrison_key`（默认 `F`）、`tower_ungarrison_key`（默认 `V`，设 `None` 可单独关闭）与 `tower_garrison_radius`（默认 `40`，设 `0` 为全图不限距）。

---

## 5. 后续维护与排障速查清单（Future Playbook）

1. **新增游戏反射符号时的双运行时铁律**：
   - 以后在 [`ObfuscatedSymbols.cs`](../src/TABCoopMod/Core/ObfuscatedSymbols.cs) 每新增一个原版 `#=z...` 字段/方法常量，**必须同时在 `ApplyRuntimeProfile(bool isModLoader)` 的 `isModLoader == true` 分支填入 `TABModLoader` 对应的明文名称**，并在 `GameBridge.InitializeAndValidate()` 中加入 `Check(...)` 断言。
   - 若不确定 `TABModLoader` 中的对应明文名，可直接运行离线对齐脚本：
     ```powershell
     pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/generate_modloader_symbol_map.ps1 -TmlExePath "<ModLoader版TheyAreBillions.exe路径>"
     ```
2. **`TABModLoader` 发布新版本时的 3 步回归检查**：
   - 第 1 步：用新版本 `TABModLoader` 启动游戏，检查 `TABCoopMod.log` 中 `[ModLoaderCompat]` 识别状态、`[GameBridge]` 是否 `0 missing`、`[Harmony]` 是否 `failed-tolerant=0`；
   - 第 2 步：重点检查 `ModLoaderMultiBaseEnergyPatch`（`SysMiniMapUpdater.RebuildReachability` / `UpdateEntitiesEnergy`）签名是否变动；
   - 第 3 步：运行双开多阵营回归脚本（如 `scripts/verify_tower_garrison.ps1` 与 `scripts/verify_multifaction_m1.ps1`）确认 `StateChecksum MATCH`。
3. **玩家反馈某个 `TABModLoader` 子模组被拦截时的排查方法**：
   - 查看玩家 `TABCoopMod.log` 中 `[ModLoaderSubModAuditor]` 开头的日志行，日志会直接打印该模组每个子程序集的判定分类（`ClientSafe` / `SyncAffecting`）以及命中的精确类名、被 Hook 目标方法或违规 CIL 调用点；
   - 只有确认被命中的方法**在任何情况下都不会改变模拟线程状态、`DXRandom`、`DXGuid` 或实体生命周期**时，才可将其加入 `ModLoaderSubModAuditor.cs` 的客户端表面白名单。
