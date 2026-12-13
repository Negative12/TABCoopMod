# TABCoopMod 多人地图开发者示例包接入指南（Author SDK v1）

> **核心原则**：**不需要任何修改版地图编辑器！**  
> 地图作者只需使用《They Are Billions》**原版自带地图编辑器**（主菜单 → 更多 → 地图编辑器），通过标准的 `UserVariables`（用户变量）、`LevelEvents` / `ZXAction` 脚本节点、`CustomCommandCenterCommand`（指挥中心自定义指令）与实体 `NameID` 命名约定，即可完整设计与发布支持 **执政官模式（Archon）** 与 **独立基地模式（Multi-Faction）** 的多人联机自定义地图，并天然兼容单人模式回退。

本示例包**不做数值平衡缩放设计**（所有波次、人口与初始科技示例配置均为 `1.0` / `0` 中性原版值），专注示范“如何在原版编辑器中声明模式支持、执行多人内容对齐通信、以及构建预设多基地固定地图”。

---

## 1. 示例包目录结构与使用方法

```text
TABCoop_MapAuthor_SDK_v1/
├── README_多人地图开发者接入指南.md                               ← 本指南
├── 01_RandomRules_ModeSelect_CommDemo/                           ← 示例 1：允许模式选择的规则随机地图 + 对齐通信示范
│   ├── Projects/TABCoop_SDK_Demo1_RandomRules/
│   │   ├── TABCoop_SDK_Demo1_RandomRules.TABProject              ← 原版编辑器工程文件（可直接打开编辑）
│   │   └── Strings.csv                                           ← 多语言本地化文本表
│   └── CustomLevels/TABCoop_SDK_Demo1_RandomRules/
│       ├── TABCoop_SDK_Demo1_RandomRules.TABLevel                ← 可直接游玩/联机的打包关卡
│       └── Strings.csv
└── 02_PresetMultiBase_FixedMap_Demo/                             ← 示例 2：预设多基地固定地形多人图示范
    ├── Projects/TABCoop_SDK_Demo2_PresetMultiBase/
    │   ├── TABCoop_SDK_Demo2_PresetMultiBase.TABProject          ← 原版编辑器工程文件（可直接打开编辑）
    │   └── Strings.csv
    └── CustomLevels/TABCoop_SDK_Demo2_PresetMultiBase/
        ├── TABCoop_SDK_Demo2_PresetMultiBase.TABLevel            ← 可直接游玩/联机的打包关卡
        └── Strings.csv
```

### 1.1 如何在原版地图编辑器中打开查看示例工程
1. 将任意示例的 `Projects\<目录名>` 整个文件夹复制到：  
   `我的文档\My Games\They Are Billions\Projects\`
2. 启动游戏，进入 `更多（More） -> 地图编辑器（Map Editor）`，选择 `File -> Open` 并打开对应的 `.TABProject` 文件即可查看所有变量、脚本动作、事件触发器与地图实体标签。
3. 在编辑器中修改保存后，点击 `Project -> Publish`（或生成本地测试包）即可导出到 `CustomLevels\`。

### 1.2 如何在游戏中直接游玩 / 联机实测示例地图
1. 将任意示例的 `CustomLevels\<目录名>` 整个文件夹复制到：  
   `我的文档\My Games\They Are Billions\CustomLevels\`
2. **单人测试**：主菜单 `新游戏 -> 自定义关卡` 中即可直接启动（内置的单人回退与 P2/P3 占位自动清理会立即生效）。
3. **联机测试**：主菜单点击 `CO-OP MULTIPLAYER` 建立房间（或本地双开），房主在房间右上角点击 **`自定义地图`** 选择对应地图启动；客机**无需事先订阅或手动复制地图/`Strings.csv`**（游戏地图状态与小尺寸辅助资源会自动同步）。

---

## 2. 模式声明与规则配置接口（`TABCoopConfig`）

在原版地图编辑器右侧面板中打开：`Level -> Extension -> Scripts -> UserVariables`，新建名为 **`TABCoopConfig`** 的用户变量（`Type` 选 `Number`，`InitialValue` 填 `0`），在其 **`Comments`** 文本框中使用 `键=值`（分号 `;` 或换行分隔）即可向 `TABCoopMod` 声明本图的联机兼容策略：

| 配置键 | 可选值 / 类型 | 默认行为（未写时） | 作用说明 |
|---|---|---|---|
| `allowMultiFaction` | `true` / `false` | 随机规则图若无固定 `NameID` 引用与非边界刷怪器，AST 自动允许 | 显式允许/禁止大厅玩家在加载本图时选择**独立基地模式（Multi-Faction）** |
| `forceMultiFaction` | `true` / `false` | `false` | 当房主开启本图时**强制自动切换到独立基地模式**（适合预设多基地专属地图，防止玩家忘记在大厅切换模式；若设为 `false` 或省略，则允许玩家在大厅自由选执政官或独立基地） |
| `forceSpawnMode` | `Separated` / `Clustered` | 跟随房间下拉框设置 | 当本图走自动多基地地图生成时，强制指定分散选址（`Separated`）或相邻抱团（`Clustered`） |
| `startGridMobility` | `0` / `1` / `2` | 按地图总时长 $\tau$ 自动推导 | 控制多阵营开局是否自动解锁联机扩展科技《电网机动》：`0`=不赠送，`1`=赠送基础版，`2`=赠送强化移动版 |
| `waveScale2P` | 浮点数（如 `1.0`） | 启发动平衡时由 $(\tau,\beta)$ 自动估算 | 覆盖 2 人独立基地模式终波倍率；周期波按 `waveScale2P / 2` 分流（如保持 `1.0` 即按原版总量 1.0x 平均分流） |
| `waveScale3P` | 浮点数（如 `1.0`） | 启发动平衡时由 $(\tau,\beta)$ 自动估算 | 覆盖 3 人独立基地模式终波倍率；周期波按 `waveScale3P / 3` 分流 |
| `goalColonistsScale` | `1.0 ~ 3.5` | `1.0`（全队总人口汇总校验） | 独立基地模式下 `Colonists` 总人口目标校验除数；默认按全队各阵营人口之和校验 |

### 2.1 多人平衡性缩放边界说明（作者设计 vs 房间平衡预设）

`TABCoopMod` 不会对自定义地图无差别套用原版生存的人数缩放，而是按 **“脚本规则 / 地图类型 / 作者配置 / 房间预设（`Balanced` / `BalancedPlus` / `Vanilla`）”** 分层处理：

1. **脚本与规则层（始终 100% 按作者原设计，不做人数乘算缩放）**：
   - `ApplyRules` 属性修改、`GiveResources` / `GiveEntitiesAsBonus` / `TABCOOP:Give*` 奖励数值，以及人口胜利目标（默认 `goalColonistsScale=1.0`，按全队各阵营人口之和比对）均保持作者设定原值；
   - 在独立基地模式的 `SharedVote`（全队共享）分支下，原生资源包按存活人数平分、单位奖励包轮转分摊，**全队拿到的总和严格等于作者设定的 1 份**。
2. **预设固定地形图（`ForceRandomGeneration = false`，如示例 2）**：
   - **地形、矿脉与手摆实体**：不经过随机地图生成器，地图尺寸、手摆野怪、各基地手摆初始建筑与兵力 **100% 按作者原设计**（零扩图、零额外补兵、零野怪升格）。
   - **尸潮波次与开局科技**：无多基地占位的固定图在执政官模式下波次固定 `1.0x`；带 `TABCOOP_CC_P2/P3` 的多基地图在写入 `waveScale2P=1.0; waveScale3P=1.0; startGridMobility=0`（或房间选择 `Vanilla` 原版纯净）时，终波与开局科技完全遵循作者设计，独立基地倒计时周期波按 `1 / N` 等分到各路（**全队总怪量 = 作者设计的 `1.0x`**）。仅当作者**未填写** `waveScale2P/3P` 且房间处于 `Balanced` / `BalancedPlus` 时，才会启用基于关卡总时长与脚本赠礼占比的启发式波次缩放及短局《电网机动》自动赠送。
   - 注：在 `Balanced` / `BalancedPlus` 下，若单路单波有效低阶僵尸超过防卡顿阈值（周期波 `850` / 终波 `1400`），会自动触发等价特感浓缩；若房间选 `Vanilla`，连浓缩也会关闭。
3. **规则随机生成图（`ForceRandomGeneration = true`，如示例 1）**：
   - **地图底盘（调用原版随机生成器）**：当房间预设为 `Balanced` / `BalancedPlus`（默认）时，会执行与原版生存联机一致的人数扩图——执政官扩至 `280`（2P）/ `304`（3P）并按面积放大拾取物与补少量开局游侠/工人；独立基地扩至 `360`（2P）/ `416`（3P）容纳多座基地并放大恶魔村与拾取物，但当作者设定的僵尸人口 `<= 105%` 时，`Balanced` 下会自动跳过中/外圈野怪特感升格。若希望地图底盘也零额外缩放，玩家可在房间选择 `Vanilla`（原版纯净）预设（执政官保持 256 零改动；独立基地仅扩图放置多基地，不放大物资系数且不做野怪升格）。
   - **尸潮波次**：不套用原版生存固定波次公式。独立基地模式下优先严格执行作者配置的 `waveScale2P` / `waveScale3P`（填 `1.0` 即总波量 `1.0x`、周期波按 `1 / N` 分流，未填才走特调表或启发式估算）；执政官模式在 `Balanced` / `BalancedPlus` 下会对随机图施加轻度人数倍率（周期波 `1.10x~1.25x`、终波 `1.15x` / `1.28x`），房间选 `Vanilla` 则保持 `1.0x`。

> **如何像示例地图那样关闭 Mod 自动数值缩放？**  
> 在 `TABCoopConfig` 的 `Comments` 中写入：
> ```text
> allowMultiFaction=true; waveScale2P=1.0; waveScale3P=1.0; startGridMobility=0; goalColonistsScale=1.0
> ```
> 即可确保脚本规则、独立基地波次总量与开局科技完全遵循地图自身设定；若希望随机地形底盘（如示例 1 的执政官地图尺寸/额外兵或独立基地物资倍率）也完全零改动，联机时在房间下拉框选择 **`Vanilla（原版纯净）`** 即可。

---

## 3. 运行期环境探针（`UserVariables` 自动注入）

只要作者在 `UserVariables` 中预先声明下列变量名，**即使代码写死给单人玩，在 `TABCoopMod` 联机加载及每次执行脚本前也会由 Mod 自动写入实时状态**；而在未装 Mod 的原版单人游戏中，它们将安全地保持作者填写的 `InitialValue`！

| 变量名 | 推荐类型 | 推荐初始值 | 运行期自动写入值 | 典型用法 |
|---|---|---|---|---|
| `TABCoopActive` | `Boolean` | `false` | 单人=`false`；多人会话=`true` | 在 `Condition_ZXCode` 中写 `TABCoopActive` 或 `!TABCoopActive` 分流单/多人提示与逻辑 |
| `TABCoopMultiFaction` | `Boolean` | `false` | 独立基地模式=`true`；执政官/单人=`false` | 判断当前处于执政官（共控一基地）还是独立基地模式 |
| `TABCoopPlayerCount` | `Number` | `1` | 当前参与联机玩家数（`1`~`3`） | 按人数调节逻辑或弹窗插值显示 `Players={TABCoopPlayerCount}` |
| `TABCoopInvokerPid` | `Number` | `1` | **即将执行** `CustomCommandCenterCommand` 的玩家槽位（`1`~`3`） | 区分是 P1、P2 还是 P3 点击了指挥中心自定义按钮 |

---

## 4. 自定义内容对齐与通信总线（对应示例 1）

在多人联机中，地图脚本（`ZXScript` / `ZXLevelEvent`）里的弹窗（`ZXAction_ChooseOption`）、随机分支（`ZXAction_Random`）和全局奖励分为两类语义。`TABCoopMod` 提供 **AST 自动识别 + `Log("TABCOOP:...")` 显式通信总线**：

### 4.1 两类分支对齐模式：`PerPlayer` vs `SharedVote`

| 对齐模式 | 适用场景 | 行为机制 | 自动识别条件（AST） |
|---|---|---|---|
| **`PerPlayer`**（玩家独立并行） | 个人补给选择、个人兵种奖励、个人独立分支变量 | **仅独立基地模式**启用。P1/P2/P3 各自弹出独立窗口互不干扰，选中后仅修改发起者所属阵营的仓库/奖励队列与 `PerPlayerVar` 私有变量，并将确定性 RNG 折叠到 `(playerId, eventId, tick)` | 分支子树**不含** `ApplyRules`、`EndGame`、`DamageAll`、`CureAll`、刷怪、改全队共享变量或共享奇观/酒馆，且包含有效个体奖励或写入已注册 `PerPlayerVar` |
| **`SharedVote`**（全队共享对齐） | 修改全局参数（`ApplyRules`）、全队共享科技、胜负触发、全图刷怪、全局变量修改、执政官模式一切选择 | 所有端同步弹出共享窗口，任一玩家点击确认后**首个到达锁步时间轴的选择即作为全队统一决策提交**，自动关闭全队所有端的弹窗（避免个别队友挂机卡死全队），并在全队/所有存活基地确定性统一回放 | **默认兜底**：只要分支包含 `ApplyRules`、写未注册的全局变量、刷怪/全图伤害，或处于执政官模式即自动走 `SharedVote` |

> 若作者需要**强制指定**下一次 `ChooseOption` 或 `Random` 使用哪一种对齐模式，可在紧邻其前的 `ZXAction_GenericCode` 中调用：
> ```text
> Log("TABCOOP:NextChoiceMode(PerPlayer)");
> ```
> 或：
> ```text
> Log("TABCOOP:NextChoiceMode(SharedVote)");
> ```

### 4.2 `Log("TABCOOP:...")` 系统调用速查表

由于原版编辑器的 `ZXCompiler` 只开放了固定白名单函数，作者可以通过原版内置的 `Log("...")` 函数向 `TABCoopMod` 发送确定性指令（**单人未装 Mod 时只会被原版引擎无害地写入普通日志，不会报错崩溃**）：

| 指令语法 | 参数说明 | 运行效果 |
|---|---|---|
| `Log("TABCOOP:PerPlayerVar(变量名)")` | 需在 `UserVariables` 已定义 | 将该变量登记为**每位玩家独立隔离**的变量；进入任意玩家的 `PerPlayer` 上下文或按钮回调时自动切为对应玩家的副本，防止互相覆盖 |
| `Log("TABCOOP:NextChoiceMode(PerPlayer)")` | 固定关键字 `PerPlayer` | 强制紧随其后的下一次 `ChooseOption` / `Random` 走玩家独立分支 |
| `Log("TABCOOP:NextChoiceMode(SharedVote)")` | 固定关键字 `SharedVote` | 强制紧随其后的下一次 `ChooseOption` / `Random` 走全队共享首确认对齐 |
| `Log("TABCOOP:GiveGold(TARGET, 数量)")` | `TARGET` 支持 `ALL`、`INVOKER`、`P1`、`P2`、`P3` | 在锁步内按目标槽位发放（或扣除负数）金币并同步重算各阵营经济；支持 `GiveWood`、`GiveStone`、`GiveIron`、`GiveOil` |
| `Log("TABCOOP:GiveBonus(TARGET, 符号, 数量)")` | 如 `Soldier` / `SoldierRegular` / `Ranger` | 向指定目标（`ALL`/`INVOKER`/`P1..P3`）的“指挥中心奖励包”发放指定数量单位/建筑 |
| `Log("TABCOOP:GrantCoopTech(科技)")` | `GridMobility` / `ShockOverload` / `OilConservation` / `AcidPlating` / `VeteranAura` / `ALL` | 为全队解锁指定联机扩展科技（或直接激活全图老兵光环） |
| `Log("TABCOOP:Banner(文本)")` | 支持 `{变量名}` 插值（不支持 `@StringsKey` 查表） | 在屏幕上方弹出确定性金色提示横幅 |

### 4.3 指挥中心自定义按钮与 `INVOKER` 上下文
在原版编辑器设置 `Level -> Extension -> Extra Commands -> CustomCommandCenterCommand`（只要填写了非空 `ID`，游戏内所有指挥中心右下角第 15 槽位会自动显示该按钮）：
- 当某个玩家点击该按钮时，`TABCoopMod` 会通过 `NetCommand` 把发起者槽位与按钮动作同步到所有对端；
- 在执行按钮 `Script` 前，Mod 会**自动压栈对应玩家的资源/私有变量环境**，并更新探针变量 `TABCoopInvokerPid`；
- 配合 `Condition_ZXCode = "TABCoopActive"` 与 `Log("TABCOOP:GiveWood(INVOKER, 10)")`，即可精准做到“谁按按钮扣谁的金、只给谁发奖”，而在 `!TABCoopActive` 的单人模式下则平滑退回普通 `ZXAction_GiveResources`。

### 4.4 本地化文件 `Strings.csv` 与小素材自动下发
只要在 `.TABProject` / `.TABLevel` 同目录存放标准分号分隔的 `Strings.csv`（示例包已附带包含 `EN / CHS / CHT` 等列的标准表头格式）：
- `ZXWindowMessage` 的 `Title`、`Text`、选项按钮文本与关卡 `Title` / `Description` 均可填写 `@Key`（如 `@LevelName`、`@PerPlayerTitle`）；
- 联机进入关卡时，**房主会自动打包本目录 `Strings.csv` 及小图/音频素材并同步下发给缺失本地文件的客机**，无需所有玩家预先手动拷贝。

---

## 5. 预设多基地固定地图制作方法（对应示例 2）

若地图作者希望**手动摆好固定地形、资源矿脉、初始建筑与多条固定路线进攻**，而不是由 Mod 随机生成 2~3 座基地，只需按以下三步在原版地图编辑器内完成：

### 5.1 多指挥中心占位约定（`TABCOOP_CC_P2`、`TABCOOP_CC_P3`）
原版游戏强制每张固定地图只能拥有 **1 座 `CommandCenter`**（否则原版编辑器或引擎逻辑会冲突）。因此：
1. 在地图上正常放置 **1 座** 原版 `CommandCenter`，代表 **P1 主基地**；
2. 在打算设为 **P2 基地** 与 **P3 基地** 的中心位置，各放置 1 座普通占位建筑（如 `TentHouse` 帐篷），选中该实体后在其组件 `CNameID` 的 **`NameID`** 属性分别填入：
   - **`TABCOOP_CC_P2`**（2 人或 3 人独立基地模式时生效）
   - **`TABCOOP_CC_P3`**（仅 3 人独立基地模式时生效）
3. **场地尺寸重要提示**：`CommandCenter` 本体占地为 **5×5 格**，且周围需保持可通行建造空间，建议围绕 `TABCOOP_CC_P2` / `TABCOOP_CC_P3` 中心至少预留 **7×7 ~ 9×9 的无山体、无森林、无矿脉平地**。
4. **自动生命周期管理**：
   - 当 3 人开局时，`TABCOOP_CC_P2` 与 `TABCOOP_CC_P3` 会被自动替换为真实的 P2、P3 指挥中心；
   - 当 2 人开局时，只升级 `TABCOOP_CC_P2`，未使用的 `TABCOOP_CC_P3` 会被自动移除；
   - 当在**单人模式或执政官模式**试玩时，所有未用到的 `TABCOOP_CC_P2/P3`（及下方 `TABCOOP_OWNER_P2/P3`）都会被自动清理干净，不会在地图上留下奇怪的占位建筑。

### 5.2 显式绑定初始单位与建筑归属（`TABCOOP_OWNER_P1` / `P2` / `P3`）
虽然未加标签的玩家单位默认按距离归属最近的指挥中心，但对于中立前沿哨塔、特殊初始部队或紧密相邻的建筑群，推荐直接为实体的 `CNameID -> NameID` 填入：
- **`TABCOOP_OWNER_P1`**
- **`TABCOOP_OWNER_P2`**
- **`TABCOOP_OWNER_P3`**

加载关卡时 Mod 会严格按标签赋予对应玩家槽位控制权与阵营染色（蓝 / 绿 / 橙）；若某槽位本局未启用（例如 2 人局里的 P3），对应的 `TABCOOP_OWNER_P2/P3` 实体也会随同未占用基地一起自动清理。

### 5.3 按玩家分流的定向刷怪生成器（`SPAWN_P1` / `SPAWN_P2` / `SPAWN_P3`）
对于固定多基地地图上的周期波事件（`ShowCountdown = true` 且 `AttackCommandCenter = true`）：
1. 在原版编辑器中照常放置 `UnitGenerator` 刷怪区实体，其原生属性 **`Generator ID`（`CUnitGenerator -> Configuration.Name`）仍选择合法的原版字母**（例如分别设为 `A`、`B`、`C`，事件中写 `Generators = "A | B | C"`），保证原版编辑器验证无任何报错；
2. 同时为这些 `UnitGenerator` 实体的 **`CNameID -> NameID`** 分别填入 **`SPAWN_P1`**、**`SPAWN_P2`**、**`SPAWN_P3`**；
3. 联机在独立基地模式下运行周期波时，`TABCoopMod` 会自动按当前**存活玩家槽位**（如 2 人局仅激活 P1、P2）把周期波分别派发到 `SPAWN_P1`、`SPAWN_P2`，并各自攻击对应玩家的指挥中心；若在单人/执政官下，则按事件原版写法正常刷怪。
4. **终极尸潮（`FinalSwarm = true`）与漫游波（`ShowCountdown = false`）**：建议同时保留地图四角的 `N / S / E / W` 标准边界生成器供最终全图决战使用。

---

## 6. 两份示例地图核心配置速查表

| 对比维度 | 示例 1：`01_RandomRules_ModeSelect_CommDemo` | 示例 2：`02_PresetMultiBase_FixedMap_Demo` |
|---|---|---|
| **地形方式** | `ForceRandomGeneration = true`（随机地图生成） | `ForceRandomGeneration = false`（固定 256×256 手绘对称盆地与走廊） |
| **模式选择** | `allowMultiFaction=true`（允许大厅任选执政官或独立基地） | `forceMultiFaction=true`（开局自动启用独立基地模式；单人试玩自动清占位） |
| **平衡缩放** | `waveScale2P=1.0; waveScale3P=1.0; startGridMobility=0`（独立基地波次与开局科技无缩放；随机图底盘跟随房间预设，选 `Vanilla` 可完全零改动） | `waveScale2P=1.0; waveScale3P=1.0; startGridMobility=0`（固定地形、初始基地与波次总量 100% 按作者原设计） |
| **开局探测** | `ScriptOnGameStart` 注册 `PerPlayerVar(PlayerSupplyChoice)` 并按 `TABCoopActive`/`TABCoopMultiFaction` 弹出对应欢迎窗 | `ScriptOnGameStart` 播报已升级的基地数量 `{TABCoopPlayerCount}` |
| **核心演示点** | ① **6H `PerPlayer`**：玩家各自二选一资源/游侠并写 `PlayerSupplyChoice`<br>② **12H `SharedVote`**：全队共享弹窗首确认统一对齐 `ApplyRules` / `GiveGold(ALL)` / `GiveBonus(ALL)`<br>③ **CC 第 15 槽按钮**：`GiveWood(INVOKER, 10)` 与 `TABCoopInvokerPid` | ① 唯一主 `CommandCenter` + `TABCOOP_CC_P2` / `TABCOOP_CC_P3` 占位<br>② 每基地 2 帐篷 + 1 木塔 + 4 游侠挂接 `TABCOOP_OWNER_P1..P3`<br>③ 3 个刷怪区（`A/B/C` + `SPAWN_P1..P3`）在第 8 天触发定向分流周期波 |

---

## 7. 常见问题排查（FAQ）

1. **为什么在编辑器里打开示例 2，只看到 1 个 `CommandCenter`，另外两个是帐篷？**  
   这是刻意遵循原版编辑器的单指挥中心限制。另外两个底座挂接了 `CNameID = TABCOOP_CC_P2 / TABCOOP_CC_P3`，进入联机对局的瞬间 Mod 会自动将其原位替换为真正属于 P2 / P3 的 `CommandCenter`。
2. **`Log("TABCOOP:Banner(...)")` 传入 `@StringsKey` 可以查 `Strings.csv` 吗？**  
   目前 `Banner(...)` 会直接对括号内字符串做 `{变量}` 插值并在顶部横幅显示，**不经过 `@Key` 查表**（请直接填写直观提示文字，可用 `{TABCoopInvokerPid}`、`{PlayerSupplyChoice}` 等变量）；而 `ZXWindowMessage` 的标题、正文与选项文本会自动查 `Strings.csv`。
3. **我在固定地图中还使用了原版 `IsDead(MyBoss)` 或非边界生成器，会被自动强制开启独立基地吗？**  
   不会。随机地图若含固定 `NameID` 或非 `N/S/E/W` 刷怪器，AST 默认只允许执政官模式以保证安全；只有作者明确验证兼容后，才应在 `TABCoopConfig` 写 `allowMultiFaction=true` 或配合 `SPAWN_P1..P3` 接管。
