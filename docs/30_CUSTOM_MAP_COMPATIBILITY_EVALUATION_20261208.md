# 30 — 原生自定义地图实现机制、功能全览与通用联机兼容评估（2026-12-08）

> **调研基线**：反编译 `TheyAreBillions.exe`（`v1.0.14.29`）核心类型：`ZX.ZXModFileCustomLevel`、`ZX.GameSystems.ZXLevelExtension`、`ZX.GameSystems.ZXLevelCondition`、`ZX.GameSystems.ZXLevelEvent`、`ZX.Editor.ZXScript`、`ZX.Editor.ZXAction_*`、`ZX.Editor.ZXCodeVariablesAndFunctions`、`ZX.Commands.ZXCustomCommand`、`ZX.Commands.ZXCustomCommandInfo`。

---

## 1. 原生自定义地图实现方式

原版自定义地图由 **序列化文件容器**、**关卡扩展系统** 与 **可视化动作树脚本引擎** 三层组成：

1. **文件格式与容器（`ZX.ZXModFileCustomLevel`）**
   - 继承自 `ZXModFile`，序列化保存 `DXLevel`（地形、网格、实体及组件）与挂载在 `DXLevel.Extension` 上的 `ZXLevelExtension`。
   - 自带元信息 `Difficulty`（9 档难度）与 `InfectedPopulation`（7 档感染者密度），文件名为 `CustomLevel.TABLevel`。
2. **关卡扩展系统（`ZX.GameSystems.ZXLevelExtension`）**
   - 负责关卡类型切换（`ZXTypeOfLevel`：室外殖民 `Exterior` vs 室内英雄探索 `Interior`）、水位、`AllowMayors`、`ForceRandomGeneration`、胜负条件（`VictoryConditions` / `DefeatConditions`）、事件列表（`LevelEvents`）、用户变量（`UserVariables`）、全局脚本钩子（`ScriptOnGameStart` 等）以及主基地自定义按钮（`CustomCommandCenterCommand`）。
3. **脚本与表达式引擎（`ZX.Editor.ZXScript` + `ZXCompiler` + `ZXCodeVariablesAndFunctions`）**
   - **`ZXScript`**：由 `ZXAction` 派生节点组成的可视化动作树，支持顺序块、循环、权重随机、弹窗选择等。
   - **`ZXCode`**：由 `ZXCompiler` 编译执行的表达式语言，通过 `ZXCodeVariablesAndFunctions` 读写全局 `ZXLevelState`（`Day`、`Hour`、`Gold/Wood/Stone/Iron/Oil`、`Workers/Food/Energy/Colonists`、`Count(Type)`、`D100`、`Random(min, max)`、`ApplyRules(...)`、`DamageAll`、`CureAll` 等）。

---

## 2. 自定义地图支持的功能全览

| 类别 | 核心类 / 属性 | 支持能力说明 |
| :--- | :--- | :--- |
| **地图模式与规则** | `ZXTypeOfLevel`（`Exterior` / `Interior`）、`AllowMayors`、`ForceRandomGeneration` | 室内英雄探索图（自动关闭回血、强制全图迷雾、隐藏未观测敌人、`InfectedDisabledUntilWatched` 未看见前冻结僵尸）、开关市长、强制随机地形 |
| **胜负与进度条件** | `VictoryConditions` / `DefeatConditions`（`ZXLevelCondition`）、`GoalColonists`、`GoalSurviveLastSwarm` | 任意 `ZXCode` 布尔表达式判定胜负 + `0~100` 进度条表达式、人口目标、坚持最终尸潮倒计时 |
| **波次与事件** | `LevelEvents`（`ZXLevelEvent`）+ `CUnitGenerator` | 按时间/条件触发定制尸潮、自定义 `ZXUnitsGenerationPack` 兵种组合与提示消息 |
| **主基地自定义指令** | `CustomCommandCenterCommand`（`ZXCustomCommand` + `ZXCustomCommandInfo`） | 在指挥中心第 15 格添加自定义按钮：配置资源消耗、可见/启用条件（`ZXCode`）、动态数字计数器、点击执行 `ZXScript` |
| **流程控制动作** | `ZXAction_Block`、`Loop` / `ExitLoop`、`Random`、`ChooseOption` | 条件等待/轮询、按权重随机分支（`DXRandom`）、**弹出多选项窗口让玩家选择分支** |
| **实体与地图交互** | `GenerateUnits`、`GiveEnitiesAsBonus`、`InfectRandomHouses`、`SendTrain` / `TrainUnloadColonists` | 刷兵/刷怪、奖励单位/建筑、随机感染民居（`RandomElement`）、发火车与卸殖民者 |
| **经济/科技/改规则** | `GiveResources`、`GrantTechnology`、`GenericCode`（`ApplyRules` / `DamageAll` / `CureAll`） | 增减 5 种资源、解锁至多 5 项科技、动态修改全局 `ZXDefaultParams`（如 `WallStone Life +20%`）、全场伤血/回血 |
| **UI 与反馈** | `ShowWindow`、`ShowNotification`、`PlaySound` / `StopSound` | **阻塞式剧情弹窗（玩家点确定才执行后续回调）**、通知条、音效控制 |

---

## 3. 通用联机兼容可行性评估

### 3.1 总体结论
- **「执政官（共控）模式」：可行，通用兼容率可达绝大多数（~90%+）工坊自定义地图**（仅极少数依赖外部 modloader 代码注入的地图除外）。
- **「多阵营独立基地模式」：无法通用兼容**。因为自定义地图脚本、事件、胜利条件与 `ZXCode` 全局变量均按“全图单一玩家殖民地（单一 `ZXLevelState`）”编写，强行拆分多基地与多阵营账本会直接破坏脚本逻辑。

### 3.2 执政官模式下的天然兼容部分 vs 必须补齐的 4 个通用锁步补丁

在双端加载完全一致的 `.TABLevel` 文件且 `LockstepClock` 接管 `DXRandom` 与 `ZXLevelState` 后，静态地形、预设实体、`LevelEvents`、`ZXCode` 变量与 `ApplyRules`、`ZXAction_Random` / `InfectRandomHouses` 均可在双端自动一致运行。

但以下 **4 类通用机制** 在原版中直接在本地 UI 线程/局部状态回调，必须通过统一 Harmony 补丁接入锁步同步，否则遇到即分叉：

| 序号 | 兼容盲区 | 原生行为（反编译实证） | 通用兼容方案（按基类/统一入口拦截） |
| :---: | :--- | :--- | :--- |
| **1** | **`ZXAction_ChooseOption`**（多选一剧情弹窗） | 本地弹窗后直接把玩家点击的 `index` 传给 `list[index]` 执行子脚本，**不经过 `ZXCommand` 队列** | Hook `ZXAction_ChooseOption.#=zfMM7feQ=`：联机时由房主（或投票）选择后，通过 `NetCommand` **锁步广播 `(scriptSeq, index)`**，双端在同一逻辑 Tick 执行对应分支并自动关闭客机弹窗 |
| **2** | **`ZXAction_ShowWindow` & `GrantTechnology(ShowWindow=true)`**（阻塞式弹窗回调） | 将后续脚本回调（`Action`）挂在弹窗「确定」按钮上，主客机点击时间不同导致后续发兵/发钱错拍 | Hook 弹窗入口：联机模式下**弹窗仅作纯展示，不阻塞脚本回调**（或由房主点确定后通过 `NetCommand` 同步触发后续回调） |
| **3** | **`ZXCustomCommand`**（主基地第 15 格自定义指令） | 继承自 `ZXCommand`（`PanelPosition = 15`），执行 `Info.Script` | 在 `CommandInterceptorPatch` 与 `NetCommand` 中核验并放行 `ZXCustomCommand`，按 `Command.ID` 序列化路由至双端同拍执行 |
| **4** | **`ApplyRules` 与脚本状态重连/重开隔离** | `ApplyRules` 修改全局静态 `ZXDefaultParams` 并记录在 `ZXLevelState.ModsApplied` | 确保 `ModsApplied` 与 `UserVariables` 随快照重载完整还原；退出关卡返回主菜单时恢复 `ZXDefaultParams` 默认值防止污染下一局 |
