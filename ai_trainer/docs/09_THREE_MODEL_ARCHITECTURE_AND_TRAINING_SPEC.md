# 09 — 三模型职责正交架构原则与训练任务重构规范 (`v22 / Micro v4`)

> **制定日期**: 2026-12-23
> **前置背景**: 基于 `v20` / `v21` 全量离线基准与 `BR16` / `BR17` / `VO19` 实机复盘（见 [`08_V20_ROAMING_AUDIT_MESO_GAP_AND_ROADMAP.md`](08_V20_ROAMING_AUDIT_MESO_GAP_AND_ROADMAP.md)），针对前期开局兵力控矿、全周防漏换防与外扩选址中暴露的“模拟器乐观假设 + 外层人工规则打补丁”问题，确立三大神经网络（**Macro / Placement / Micro**）的正交职责边界、核心设计铁律与训练任务重构规范。

---

## 1. 核心架构设计铁律（Design Iron Rules）

1. **铁律一：严禁因果倒置的跨系统人工硬编码耦合**
   - 禁止在实机桥接层（`run_live_ai_match.py`、`live_placement_controller.py`、`live_neural_micro.py`）编写违背原版战术逻辑的跨系统死规矩（例如“没有造出弩车前禁止电塔外扩到 `r > 15.5~16.5`”“把采石场与防御塔前置绑定”“按固定天数硬锁民居/电塔半径”“用外层人工扇区强行覆盖微操网络动作”）。
   - 在《They Are Billions》原版地图生成规则下，主基地首处石矿与首圈林地几乎必然位于开局 `4 游侠 + 1 士兵` 可控圈（`r ≈ 14~22`）内，**采石场与弩车没有任何前置依赖关系**。正确的因果链条只能是：**微操模型主动清理慢速僵尸将安全控制圈从 `r ≈ 13` 推至 `r ≈ 22+` → 落点模型感知部队已控制安全场后精准落电塔与采石场**。
2. **铁律二：100% 迷雾诚实与原版玩家信息对等（Fog & UI Honesty）**
   - 三大模型的全部输入特征必须严格取自原版玩家合法可见状态（已探索地形/矿脉、当前视野 `isWatched` 敌军、已探索灰雾内记住的静止恶魔村与高危 Boss 最后目击点、建筑受击告警、小地图尸潮方向预警），零透视黑雾野怪分布或底层隐藏寻路。
3. **铁律三：纯结果驱动学习，模拟器与实机物理 1:1 对齐**
   - 拒绝在奖励函数中堆砌教条式剧本分；所有战术行为必须从与原版 `v1.0.14.29` 物理严格对齐的沙盒结果反馈中自然涌现（漏怪咬房触发连锁感染 = 重罚终止；高噪枪声惊醒跑尸群/恶魔村/变异体 = 真实战损；安全清开资源区与高产无损落建 = 持续产出与存活收益）。
   - 当实机出现异常行为时，**优先定位并修复对应训练沙盒的观测盲区或物理失真**，绝不在外层堆叠与神经网络抢控制权的 `if-else` 补丁。
4. **铁律四：三层职责正交与单向清晰接口**
   - **宏观（Macro）管“做什么与战略重心方向”**，**落点（Placement）管“在当前已保护安全区内选哪一格”**，**微操（Micro）管“用现有兵力守住 360° 包络并清开目标方向慢怪”**，三者各司其职、互不越权。

---

## 2. 根因复盘：旧版训练任务的三大结构性错位

| 模块 | 旧版训练任务 / 实机桥接中的失真点 | 导致的实机后果 |
|---|---|---|
| **宏观模拟器**<br>(`spatial_zombie_sim.py` / `surrogate_env.py`) | 1. Day 0 第 0 小时直接清空 `d_cc < 21.0` 内全部僵尸，并将哨兵环固定架在 `r = 22.0`（白送整个 `r <= 22` 无怪安全区）；<br>2. 日常巡防由环境后台自动均分，开局 5 兵力时既无方向扩圈重心，一旦执行 `Scout_Frontier` / `Garrison_Chokepoint` 又会抽走底线巡逻游侠。 | 宏观模型误以为开局 `r <= 22` 的石矿和空地天生无怪可直接拍建筑；实机 Day 8~9 抽走 1 名游侠探路或单点集结时另一侧立刻漏怪崩盘。 |
| **空间落点沙盒**<br>(`placement_sandbox.py` / `live_placement_controller.py`) | 1. `28` 个输入通道只有静态 `zombie_heat` 与墙塔像素 `b_def`，**完全看不见我方部队的实际控制圈**；<br>2. 离线沙盒未结算“在无部队/塔保护且距存活僵尸 `5~8` 格处拍高噪采石场或脆皮帐篷会立即引怪被拆”的后果，迫使实机外层用 `not tower_pts -> d <= 15.5` 等死规矩兜底。 | 落点模型离线刷出 `98.99` 高分，实机却要么贴着未清僵尸脸前盲拍送死，要么被外层死规矩卡住无法连接已清开的石矿。 |
| **战术微操沙盒**<br>(`micro_sandbox.py` / `live_neural_micro.py`) | 1. 场地仅 `56×56`（半径 `<= 24`）、单局仅 `40s (160步)`，且仅输入 `K_BLDG = 8` 个单体建筑 token，30+ 建筑时无法表达 `360°` 基地包络线；<br>2. 缺少“维持 360° 零漏怪警戒的同时，抽调游侠渐进清开 `r = 15~23` 石矿/林地慢怪并由士兵安静换防内线”的长时序联合课程；<br>3. 实机 `live_neural_micro.py` 在 `unit_calm` 时回退到人工扇区巡逻，与神经网络互相争夺单位控制权。 | 前期不会主动把石矿与扩建区周围的慢速僵尸清开扩圈，扇区接缝或扩张期建筑外推后极易被 `39h` 四边游荡流兵擦边偷家。 |

---

## 3. 重构后的三模型职责边界与训练任务规范

```mermaid
flowchart TD
    Macro["1. 宏观决策模型 (SpatialMacroPolicyValueNet)\n• 经济/科技/征兵/市长/波次布防时机\n• 区域级方向重心 (优先扩圈清矿侧 / 重点协防隘口)"]
    Place["2. 空间落点模型 (SpatialPlacementUNet v22, 29ch)\n• 27×27 光环双排街区 + 高产矿木农选址 + 隘口墙塔\n• 新增 ch28 友军与防御塔控制场：仅在已清场保护圈内落子"]
    Micro["3. 战术微操模型 (TacticalMicroPolicyNet v4)\n• 80×80 长时序 360° 动态包络防漏与游侠/士兵安静换防\n• 空闲顺宏观目标方向主动点杀慢怪外推控制圈 (r: 13 → 24+)\n• 地刺/单弩车波次拉扯 & 慢怪群风筝拾取"]

    Macro -- "待建建筑类别 + 目标区域" --> Place
    Macro -- "goal_type + goal_pos (扩张/驻防方向重心)" --> Micro
    Micro -- "实际清场视野 + 友军实时控制光环 (ch28)" --> Place
```

### 3.1 任务一：战术微操模型 `Micro v4`（全周包络巡防换防 + 主动清慢怪扩圈）
1. **保持零开销推理契约，升级语义表达**：
   - 严格保持输入输出张量形状 `self_feat [N, 38]`、`enemy_tokens [N, 16, 12]`、`ally_tokens [N, 8, 8]`、`bldg_tokens [N, 8, 8]` → `action_logits [N, 37]`，**100% 兼容 Python ONNX 与 C# `TacticalMicroPolicyNet.cs` 零 GC 推理引擎**。
   - **重构 `bldg_tokens [N, 8, 8]` 为全周 360° 防线包络锚点 + 战术功能锚点**：
     不再把宝贵的 8 个槽位浪费在基地中心（`self_feat[9:12]` 已有精确 `CC` 相对矢量）或随机单体帐篷上，而是由**全周各方向最外缘裸露建筑外推锚点**（携带该防区最外缘建筑坐标、最低血量比、受击警报、是否已有防御塔覆盖 `kind`、该防区距最近可见僵尸距离 `b_min_e_d`、以及当前驻守该防区的友军数 `allies_guarding_b`）加上活跃地刺区（`-1.0`）/ 物资箱（`-0.5`）组成。
   - 单兵网络由此直接看清整圈 `360°` 殖民地哪怕 60+ 栋建筑的完整外缘轮廓与兵力缺口，通过 `ACT_GUARD_BLDG_0..7`、`ACT_ENGAGE_ENEMY_0..15` 与 `SO(2)` 移动头原生完成**全周无死角分散驻防、游侠/士兵按噪音风险换防、邻侧遇袭补位**。
2. **升级 `BatchMicroSandbox` 时空尺度与核心课程**：
   - 场地升级至 **`80×80`（`CC = (40, 40)`，覆盖半径 `r <= 38`）**，单局步长升级至 **`320` 步（`80s` 连续多波次流兵 + 渐进扩张）**，4×4 噪音宏格同步升级为 `20×20`。
   - **新增核心主场景 `S9_PerimeterScreenAndQuarryClear`**：
     - 基地随时间从 `r = 9` 向外生长出多方向外围帐篷群（模拟 Day 1~6 暴铺 20~30 栋帐篷）；
     - `goal_pos` 指向 `r = 15~23` 的目标石矿/林地资源口袋，周边盘踞 `6~14` 只慢速僵尸（Walker），而更外圈 `r = 25~35` 分布休眠跑尸群、恶魔村或变异体，且四边按原版节奏持续渗入游荡流兵；
     - **纯结果奖励**：① 任意民居被咬感染即重罚终止（强制全周 360° 防漏优先级高于一切）；② 目标资源口袋 `r = 6.5` 内僵尸清零且有友军控制时发放持续清场控图奖励（引导游侠空闲时安全点杀慢怪、把控制圈推过石矿）；③ 士兵高噪开火惊醒外圈休眠跑尸/恶魔村将自然承受围攻战损（引导士兵守内线/低噪侧，游侠顶外扩/高敏侧）。
3. **精简 `live_neural_micro.py` 实机包装层**：
   - 去除 `unit_calm` 下强制把单位拉回人工扇区死巡逻的越权接管，仅保留底层指令节流防抖（避免打断攻击前摇）与建筑残血合法急拆防火墙兜底。

### 3.2 任务二：空间落点模型 `Placement v22`（部队控制场感知与引怪真实结算）
1. **显式观测部队与防御塔控制场（`GRID_CHANNELS: 28 -> 29`）**：
   - 保留 `0..22` 基础迷雾通道与 `23..27` 蓝图通道语义不变（支持从 `v21` 零损热启动：前 28 通道权重原样继承，第 29 通道首层卷积零初始化）。
   - 新增 **`ch28: defended_control_field [48, 48]`**：由当前友军单位实时控制光环（游侠/士兵/狙击手有效护卫半径）与已通电防御塔火力覆盖场叠加而成（迷雾外为 `0`）。
2. **沙盒内加入真实的“无保护落点引怪损毁”结果结算**：
   - 在 `placement_sandbox.py` 中动态生成随进度与方向外推的友军控制圈（模拟前期 `4R+1S` 清开特定资源侧、其余未清侧仍有近距慢怪/跑尸的真实非对称态势）；
   - 当在 `defended_control_field` 保护之外、且处于存活僵尸视觉仇恨或高噪建筑（如采石场/伐木场/风车）惊醒半径内直接落建经济建筑时，沙盒直接判定触发僵尸扑咬损毁并扣除对应产出与生存分。
3. **清理实机外层人工耦合规则**：
   - 彻底删除 `run_live_ai_match.py` 中 `n_turrets_t >= 1` 才放开电塔半径的耦合逻辑，以及 `live_placement_controller.py` 中 `not tower_pts -> d_tes_cc <= 15.5` 的死锁限制，统一交由迷雾边界、真实近敌碰撞安全底线与 `Placement v22` 控制场感知原生决策。

### 3.3 任务三：宏观决策模型 `Macro v22`（取消开局 `r=22` 白送安全圈 + 轻量方向重心指派）
1. **还原 Day 0~6 渐进清场扩圈物理**：
   - 在 `spatial_zombie_sim.py` 中取消开局直接抹除 `d_cc < 21.0` 近距僵尸与固定 `r = 22.0` 哨兵环的设定；开局初始无怪圈回归原版 `r ≈ 13.5`，主基地外缘（`r = 14~22`）的慢速游荡僵尸与可安全动工面积随驻防/扩圈兵力的实际清理进度渐进外推。
2. **安全的早期方向重心指派（不抽空全周底线防线）**：
   - 宏观模型在开局 `4R+1S` 阶段即可通过方向动作（`Scout_Frontier` / `Garrison_Chokepoint` / 近点扩圈目标）向 `Micro v4` 下发 `goal_pos` 优先扩圈或协防重心；
   - 无论模拟器还是实机桥接，非波次期的方向重心指派**只作为机动余量与外推清场的方向偏置信号，严禁把其他未设防敞口的底线警戒降为 0**。

---

## 4. 推进与验收门禁顺序

1. **阶段一（微操地基）**：完成 `micro_sandbox.py` (`80×80`, 360° 包络 `bldg_tokens`, `S9` 清矿防漏场景) + `live_neural_micro.py` 去壳对齐 → GPU 训练并评测 `Micro v4` → 导出 `tab_exp_micro_v4_1.onnx` 并通过全量单元测试。
2. **阶段二（落点对齐）**：完成 `placement_sandbox.py` + `placement_policy.py` + `live_placement_controller.py` 的 `29` 通道 `defended_control_field` 与引怪损毁结算，移除弩车-电塔/采石人工耦合规则。
3. **阶段三（宏观与联合导出）**：完成 `spatial_zombie_sim.py` / `surrogate_env.py` 开局渐进扩圈、原版采集暂停/复工物理与安全方向重心对齐 → 训练 Stage A (`Macro v22_3`) + Stage B (`Placement v22_3`) → 导出 `tab_teammate_fused_v22_3.onnx`。
4. **阶段四（实机全神经栈验收与迭代）**：在 `SilentBackground` 模式下跑通 `BR16`、`BR17`、`VO19 (900%)` 实机门禁（验证零弩车前期自主清慢怪采石、360° 换防防漏与长局存活），达标前保持线上默认 `tab_teammate_fused.onnx` 与 C# `.tbm` 不动。

---

## 5. 第一轮闭环落地进展与三图实机摸底复盘（`v22_3 + Micro v4_1`）

### 5.1 原版 `ZXRules.dat` 建筑暂停/拆除权限核对与纯 RL 破局验证

反编译 `ZX.Entities.Building` / `ZX.Commands.ModifyProduction` 并解密核对原版 `ZXRules.dat` (`Entities` 表 `CanBeDisabled` 与 `CanBeDestroyed` 列) 后确认：
- **唯一可暂停生产 (`CanBeDisabled = Y`) 的 4 类资源采集建筑**：
  - `Sawmill`（伐木场：`4 工 / 4 电`）、`Quarry`（采石场：`4 工 / 4 电`）、`AdvancedQuarry`（高级采石场：`6 工 / 15 电`）、`OilPlatform`（石油平台：`10 工 / 30 电`）；暂停期间全额退回占用工人、电力与每 8h 金币维护费，可随时复工。
- **不可暂停 (`CanBeDisabled = False`) 的研发与功能/产兵建筑**：
  - `WoodWorkshop`、`StoneWorkshop`、`Foundry` 同时满足 `CanBeDisabled = False` 且 `CanBeDestroyed = N`（既不可暂停也不可手动拆除）；
  - `SoldiersCenter`、`AdvancedUnitCenter`、农场、猎人/渔夫小屋、市场、仓库、银行均为 `CanBeDisabled = False`、`CanBeDestroyed = Y`（不可暂停，仅支持拆除返还 50% 造价与全部工人/电力）。

据此在 [surrogate_env.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/surrogate_env.py) 与 [run_live_ai_match.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/run_live_ai_match.py) 中严格按采集建筑限定扩展了 `GLOBAL_FEAT_DIM: 64 -> 66`（新增 `[paused_wk/20, reclaimable_wk/20]`）与 `NUM_MACRO_ACTIONS: 30 -> 32`（`ACT_PAUSE_FACILITY = 30`, `ACT_RESUME_FACILITY = 31`），补齐风车遇袭损毁断电（`-30 E`）与负电力降产物理，并移除全部外层 `(E, Wk, F)` 硬编码消费面具。

- **阶段一微操 `Micro v4_1`**（[tab_exp_micro_v4_1.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_exp_micro_v4_1.onnx)）：离线全场景胜率 **`91.2%`**（规则基线 `51.7%`），`S9_PerimeterScreenAndQuarryClear` 胜率 **`67.8%`**，`b_lost = 0.05`。
- **阶段二/三融合模型 `v22_3`**（[tab_teammate_fused_v22_3.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v22_3.onnx)，冻结 `v22` 主干与 `0..29` 动作头、仅训练 `30..31` 读出头）：
  - **常规对局零遗忘**：`Stage 2 (D50)` 胜率 `82.2% -> 83.4%`，全流程软锁率 `9.57% -> 8.79%`，全流程存活率 `83.12% -> 83.26%`，融合落点回报刷新至 **`90.22*`**（双排街区率 `37.6%`，蓝图违规 `0.0%`）；
  - **512 局未见测试图 Day-12 `(E=0, Wk=0)` 危机 10 天纯 RL 恢复对比**：

| 模型版本 | 危机暂停触发率 (`pause_any`) | 10 天破局率 (`Mill + >=150人口`) | 10 天主动复工率 (`resume`) | 10 天存活率 | 10 天峰值人口 |
|---|---|---|---|---|---|
| `v22_30`（无暂停动作） | `0.0%` | `0.8%` | `0.0%` | `86.1%` | `124.5`（彻底锁死） |
| `v22_3`（纯 RL 冻结主干） | **`100.0%`** | **`89.1% ~ 90.6%`** | `20.3% ~ 28.9%` | **`98.8%`** | **`296.5 ~ 299.4`** |

### 5.2 三图 `SilentBackground` 实机摸底账单与根因定位（`live_run68a ~ 68c`）

| 地图与设置 | 实机运行目录 | 存活天数 | 峰值人口 | 关键验证结果与暴露根因 |
|---|---|---|---|---|
| `BR / 20261216`<br>(`Pop=1.0, Dur=0.8`) | [live_match_report.json](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/runs/live_run68a_v22_3_v41_br16/live_match_report.json) | `Day 4 08h` | `108` | 双排帐篷率 `63.6%`；前 3 天拾取物资箱 12 次，但 Day 3 游侠收剑 `Move` 冲向跑尸旁物资箱阵亡 1 人（`[4,1]->[3,1]`），东北侧随即漏怪。 |
| `BR / 20261217`<br>(`Pop=1.0, Dur=0.8`) | [live_match_report.json](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/runs/live_run68b_v22_3_v41_br17/live_match_report.json) | `Day 12 06h` | **`246`**<br>（上轮 `134`） | **正向验证**：Day 2 零弩车采上石矿；Day 5 `E=3` 时自动 `Pause_Facility(ok=1)`，12h 后风车落成 (`E=67`) 自动 `Resume_Facility(ok=1)` 复工，前 11 天零流兵漏家、人口翻倍。<br>**失败根因**：Day 9~12 共 8 次落点失败 (`ok=0`) 白吞 **32 游戏小时**（4 次北侧尸潮口未通电 `Fortify_Chokepoint(t=37,ok=0)` + 4 次电网塞满重撞大建筑 `ok=0`），怀揣 `2000 金 / 50 木 / 49 石` 与 2 座空闲兵营未补出北口墙塔与部队。 |
| `VO / 20261219`<br>(`Pop=1.5, Dur=0.8`, **900%**) | [live_match_report.json](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/runs/live_run68c_v22_3_v41_vo19/live_match_report.json) | `Day 2 08h` | `60` | 基地正南 `r ≈ 18~22` 紧贴 25+ 栋巨型恶魔城与 900% 跑尸群；Day 1 触发 3 次捡箱子及永不过期的 `GOAL_CLEAR_PUSH`，惊醒近距跑尸群冲入南侧。 |

**定位到的三大精确根因**：
1. **单回合单动作 + `ok=0` 吞回合瓶颈**：宏观层每 `4.0h` 仅能尝试 1 次动作，一旦空间满格或隘口未通电返回 `ok=0`，或执行了暂停/复工/调防等 0 耗时瞬发动作，就会白白消耗整整 `4.0h` 建设窗口；且 `region_spot_empty` 满格缓存错误使用 `cached_t == n_en_teslas`（电塔被毁减少时反而误清空满格屏蔽），北侧未通电尸潮口也缺少自动朝隘口递进 `EnergyWoodTower` 的供电衔接。
2. **微操物资箱跑尸枚举偏移 + 900% 近距高危分布差**：[live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py) 物资箱陷阱过滤误写为 `e_type >= 2`，漏掉了 `v3/v4` 中 **`e_type == 1` 的 `1.75 c/s` 高速跑尸**，且 `Scout_Frontier(home_reg)` 切入 `GOAL_CLEAR_PUSH` 后缺少自动过期归位；同时 [micro_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_sandbox.py) `S9` 原先仅在 `r = 26.5~35.0` 生成休眠跑尸/恶魔村，未覆盖 900% 地图 `r = 16.5~22.5` 贴脸恶魔城与跑尸群态势。
3. **重度危机后复工率偏低（`20%~29%`）**：冻结 `v22` 主干时 `global_proj[:, 64:66]` 为 `0`，导致 `ctx` 看不见 `paused_wk`（当前已暂停工人数），且复工与常规高收益建造抢占同一个 `4h` 动作槽。

---

## 6. 同帧多动作链改造与后续详细推进计划（`v22_4 + Micro v4_2`）

```mermaid
flowchart LR
    Step0["已完成代码改造与单测对齐\n• 0h 瞬发动作链 + ok=0 零耗时重选\n• 未通电隘口自动递进电塔 + 满格缓存修正\n• global_action_skip 直连旁路\n• 跑尸物资箱过滤 + S9 900% 贴脸课程"] --> Step1["阶段 A：训练 Micro v4_2\n• 热启动 v4_1，混入 35% 900% 近距跑尸/恶魔城\n• 门禁：全场景 wr >= 91%, S9 >= 70%, b_lost <= 0.05"]
    Step1 --> Step2["阶段 B：训练 Macro v22_4 + Placement 融合\n• 0h 瞬发暂停/复工 + global_action_skip 直读 ch64..65\n• 门禁：危机破局 >= 92%, 10d 复工率 >= 85%, FM wr >= 39.5%"]
    Step2 --> Step3["阶段 C：三图 SilentBackground 实机复测\n• BR16 / BR17 / VO19 (900%) 零吞回合冲破前中期\n• 提取 Day 25~80 中后期真实瓶颈账单"]
    Step3 --> Step4["阶段 D：中后期 30~80 天与联机终局攻坚\n• 20~60 狙击手抱团清图 vs 全周留守防漏\n• 终极波双石墙 + 震荡/死神/泰坦封口 & 极端拆除破局"]
```

### 6.1 本轮已完成落地的代码改造清单

1. **模拟器与实机对齐的 `0h` 瞬发动作链与高金钱连发**：
   - [surrogate_env.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/surrogate_env.py)：将原版 `0.0s` UI 瞬发动作（`ACT_SELECT_MAYOR_LEFT/RIGHT`、`ACT_PAUSE_FACILITY`、`ACT_RESUME_FACILITY`，单时刻上限 2 次）升级为 **`dt = 0h` 零时钟推进步**（不推进 `hour`、不重复结算时间惩罚与队友回合），彻底消除暂停/复工采集与选市长的建设回合机会成本。
   - [run_live_ai_match.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/run_live_ai_match.py)：
     - **失败零耗时重选**：任何动作 `ok=False` 时当场记入 `turn_failed_pairs` 屏蔽并在同帧 **`0h` 立即重查 ONNX**（单回合最多 7 次链式尝试，彻底杜绝 `ok=0` 白吞 4 小时）；
     - **瞬发动作 `0h` 串联 + 富余资金/波次连动**：瞬发动作（市长、暂停/复工、侦察、驻防、清区、静默撤退）执行后立即刷新 `ai_live_obs` 并继续执行当回合主建造/产兵动作；当波次预警（`<=18h`）或库存金币充裕（`>=900G` / `>=1200G`）时，同回合允许连发最多 2 个主建设/产兵动作并将宏观节拍自适应加密至 `2.0h`；
     - **未通电尸潮口自动递进电塔 & 满格缓存修正**：`Fortify_Chokepoint` 目标隘口位于电网外（`d_a > a_rad + 0.5`）时自动朝隘口延伸 1 根 `EnergyWoodTower` 打通防线供电；`region_spot_empty` 改为 `n_en_teslas <= cached_t` 保持屏蔽，仅在新电塔落成扩网（`n_en_teslas > cached_t`）时解锁。
2. **宏观 `global_action_skip` 零初始化直连残差旁路**：
   - [model_gat.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/model_gat.py) & [train_pipeline.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/train_pipeline.py)：在 `VanillaCoopGraphPolicy` 中新增末层零初始化的 `global_action_skip`（`66 -> 32 -> 32`），旧检查点热启动第 0 步保持 `< 1e-6` 严格等价；开启 `--freeze-base-macro-actions` 时锁定主干 `ctx` 与前 30 动作行（`0..29`）比特级不变，同时允许 `30..31` 行通过 `global_action_skip` 直接非线性读取 `global_feat[:, 64:66]`（`paused_wk` / `reclaimable_wk`）与实时电力/工人。
3. **微操跑尸物资箱过滤、目标定时归位与 900% 近距高压课程**：
   - [live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py)：将物资箱看守过滤修正为 `e_type >= 1`（覆盖 `1.75 c/s` 高速跑尸 `9.5c` 警戒圈，且 `<=6` 兵力开局期限制拾取半径 `<=17.5c`、箱旁 `5.0c` 零敌军）；拾取途中若有移动僵尸逼近射程（`<= u_range + 1.2`）自动切为 `Attack-Move` 边打边进；为 `set_macro_goal` 增加 `duration_s=14.0` 自动超时归位 `GOAL_PATROL_DEFEND`。
   - [micro_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_sandbox.py)：在 `S9_PerimeterScreenAndQuarryClear` 中新增 **35% 比例的 `900% VO` 近距高危变体**，在非矿侧 `r = 16.5~22.5` 生成休眠跑尸群与近距恶魔村，训练开局兵力在高危贴脸侧严控噪音与前压半径。

### 6.2 后续分阶段执行路线图与量化门禁

| 阶段 | 任务内容 | 关键参数 / 执行命令规划 | 量化验收门禁 |
|---|---|---|---|
| **阶段 A**<br>微操精修 (`Micro v4_2`) | 从 `tab_exp_micro_v4_1.pt` 热启动，在含 35% `900% VO` 近距跑尸/恶魔城分布的 `80×80` 沙盒微调，强化贴脸高敏侧静默驻防与安全侧清矿分离。 | `train_micro_experiment.py` 热启动追加 `80~100` 轮 PPO，导出 `tab_exp_micro_v4_2.onnx`（不覆盖默认微操别名直至实机过关）。 | • 离线全场景均胜率 `>= 91.0%`<br>• `S9` 清矿防漏胜率 `>= 70.0%`<br>• 平均建筑损失 `b_lost <= 0.05` |
| **阶段 B**<br>宏观 `0h` 瞬发破局/复工精修与融合 (`v22_4`) | 基于 `0h` 瞬发暂停/复工物理与 `global_action_skip` 直连旁路，从 `v22` 热启动执行 `--freeze-base-macro-actions` 训练 `16` 轮宏观 + `4` 轮 Stage B 落点融合。 | `train_v9_fused_pipeline.py --run-name prod_vanilla_v22_4_instant_chain --fused-tag v22_4 --no-update-alias --freeze-base-macro-actions` | • 512 局 `(E=0, Wk=0)` 10d 破局率 `>= 92%`<br>• **10d 自动复工率从 `25%` 提升至 `>= 85%`**（残余暂停建筑 `< 0.25`）<br>• 全流程 `FullMatch` 胜率 `>= 39.5%`、落点回报 `>= 89.0` |
| **阶段 C**<br>三图 `SilentBackground` 实机复测 | 使用 `tab_teammate_fused_v22_4.onnx` + `tab_exp_micro_v4_2.onnx` 串行跑 `BR16`、`BR17`、`VO19 (900%)` 实机长局。 | `run_live_ai_match.ps1` 串行单开（`SilentBackground`，无视频录制，运行前后校验 32 份外部备份存档）。 | • `BR16` / `VO19` 消除开局捡箱折兵与贴脸引怪暴毙<br>• `BR17` 零 `ok=0` 吞回合、北口自动接电成墙上塔突破 Day 20 进入 Day 35+ 中后期 |
| **阶段 D**<br>中后期（Day 30~80）与极端破局深化 | 针对阶段 C 进入中后期后暴露的实机问题专项收口：① 中期 `20~60` 狙击手成团外推清恶魔村/变异体 vs 留守各敞口防漏配比；② `prog >= 0.65` 全周双排石墙 + 震荡塔/死神/泰坦重武封口衔接；③ 按需补充无采集建筑可停时的 `CanBeDestroyed=Y` 非采集建筑手动拆除（`Demolish`）退电与残损防线自动维修。 | 按阶段 C 实机战报定位第一瓶颈模块定向强化；全部三图门禁通过后同步更新默认 `tab_teammate_fused.onnx` 与 C# 端内嵌模型。 | • `100%` 生存图（`BR16`/`BR17`）稳定推进至终极尸潮（Day 73~80）并争胜<br>• `900%` 高压图（`VO19`）稳定突破前期进入中期兵团运营 |

---

## 7. 阶段 A/B/C 执行结果与根因复盘（`v22_4 + Micro v4_2`）

> **执行状态**: 阶段 A/B/C 全部实测完成（外部存档备份 `32/32` 完好，默认线上 `tab_teammate_fused.onnx`、`tab_exp_micro_v4_1.onnx` 与 C# `.tbm` **均未覆盖**）。

### 7.1 阶段 A：`Micro v4_2` 微操精修与同种子对照

从 `ai_trainer/runs/exp_micro_v4_1/tab_micro_best.pt` 热启动，以 `--lr 6.0e-5 --ent-coef 0.006 --s9-prob 0.34` 完成 `100` 轮 PPO 微调（耗时 `527.5s`），导出 [tab_exp_micro_v4_2.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_exp_micro_v4_2.onnx)（`1.32 MB`，单线程 CPU `N=5: 0.308ms / N=25: 0.846ms / N=100: 2.75ms / N=150: 4.077ms`）。

- **独立评估报告**（[micro_exp_report.json](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/runs/exp_micro_v4_2/micro_exp_report.json)，最佳 `upd 20`）：全场景胜率 **`90.17%`**（规则基线 `51.33%`）、`S9` **`57.63%`**、`mean_return = 105.26`、`b_lost = 0.05`、`u_lost = 0.17`、`comp = 136.73`（未达阶段 A 预定的 `>= 91.0% / S9 >= 70.0%` 上线门禁，仅作阶段 C 诊断对照）。
- **含 35% `900% VO` 近距跑尸/恶魔城新 `S9` 同种子对照**：

| 评测集合 | 模型 | 胜率 (`wr`) | 回报 (`ret`) | 阵亡兵 (`u_lost`) | 损毁建筑 (`b_lost`) | 惊醒高危 (`hazW`) | `S9` 胜率 | 综合分 (`comp`) |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| `ALL 600` (新 S9) | `v4_1` | `89.17%` | `103.76` | `0.13` | `0.09` | `0.17` | `47.46%` | `134.93` |
| `ALL 600` (新 S9) | **`v4_2`** | `89.17%` | **`104.41`** | `0.19` | **`0.06`** (`-33%`) | **`0.16`** | **`49.15%`** (`+1.7%`) | **`135.22`** |
| `PURE S9 256` | `v4_1` | `54.30%` | `87.85` | `0.31` | `0.75` | `0.63` | `54.30%` | — |
| `PURE S9 256` | **`v4_2`** | **`57.03%`** (`+2.7%`) | **`95.62`** (`+7.8`) | **`0.26`** (`-16%`) | **`0.62`** (`-17%`) | **`0.58`** (`-8%`) | **`57.03%`** | — |

### 7.2 阶段 B：`Macro v22_4` + Stage B 融合与离线危机/日常暂停纪律探针

执行 `prod_vanilla_v22_4_instant_chain`（`16` 轮 `--freeze-base-macro-actions` + `4` 轮 Stage B 落点融合，总耗时 `4087.6s`），导出 [tab_teammate_fused_v22_4.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v22_4.onnx)（`4.302 MB`，单线程 CPU `fused_all_B1: mean=2.015ms / p95=2.255ms`；详表见 [fused_pipeline_report.json](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/runs/prod_vanilla_v22_4_instant_chain_stageB/fused_pipeline_report.json)）。

- **Stage A 宏观（`1,048,576` 环境步）**：
  - 4-PhaseEval `eval_standard_diff.composite_rank_score` = **`2.1068`**（`stage1=2.0720`、`stage2=1.9703`、`stage3=1.7622`、`fullmatch=0.9236` / `1022` 局）。
  - 留出测试集 `full_solo_test`（`511` 局）：`wr =` **`41.29%`**（旧 `v22_3` `37.50%`，`+3.8%`；同新 `0h` 瞬发市长模拟器下的 `v22` 基线为 `41.99%`），`surv = 84.28%`、`pk_col = 1645.5`、`econ_g8h = 1493.1`、`stone_8h = 15.0`、`iron_8h = 17.1`、`oil_8h = 12.3`、`ctrl_reg = 2.88`、`heavy = 13.19`、`comp = 0.8034`；`stage2_coop_test` 提升至 `wr =` **`58.79%`**（基线 `55.47%`）、`comp =` **`1.3753`**（基线 `1.2702`）、软锁率 `11.33% -> 8.59%`。
- **Stage B 落点融合**：`Init v1 + Bridge 0` 回报 `87.371`（`upd 1: 83.089`，`upd 4: 83.146`），最终最优权重保留 `best_update = 0`（`87.371`，未达 `>= 89.0` 门禁，说明融合桥接仍待针对新控场分布单独精修）。
- **512 局 `(E=0, Wk=0)` Day-12 危机 +10 天与日常 `D30` 暂停纪律离线探针**：

| 模型 | 日常 `D30` 暂停频次（低电/缺工占比） | 危机首步暂停 (`p_t0`) | 危机暂停率 (`p_any`) | 10d 破局率 (`unlock`) | 10d 自动复工率 (`resume`) | 10d 存活率 | 10d 峰值人口 | 末尾残余暂停 |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| `v22_30`（无暂停动作） | — | `0.0%` | `0.0%` | `0.8%` | `0.0%` | `86.1%` | `124.5` | `0.00` |
| `v22_3_bst`（冻结主干无直连） | — | `7.6%` | `100.0%` | `85.7%` | `15.4%` | `99.4%` | `293.3` | `1.49` |
| **`v22_4_bst`**（`best`, `0h`+直连） | `0.11 次/局` (**`93.1%`**, `27/29`) | `0.0%` | `95.5%` | `84.8%` | **`29.3%`** | `94.3%` | `252.2` | **`0.91`** |
| **`v22_4_lst`**（`upd 16`, `0h`+直连） | `0.20 次/局` (**`96.0%`**, `48/50`) | **`11.3%`** | **`100.0%`** | `85.7%` | **`42.8%`** (`2.8×`) | `97.9%` | **`294.8`** | `1.07` |

> 尽管 `global_action_skip` 与 `0h` 瞬发链将复工率从 `15.4%` 提升至 `42.8%`（且日常误停极低，`93.1%–96.0%` 均精准落在低电/缺工时刻），但距阶段 B 预设的 `resume >= 85%` / 残余暂停 `< 0.25` 仍有明显差距，且 `skip30_31` 权重仅学习到 `~0.10–0.13`。

### 7.3 阶段 C：三图 `SilentBackground` 实机对照账单（`live_run68` vs `live_run69`）

全部 6 局均以 `GameBridge 0 missing (verified=560)`、`Harmony Classes OK=359` 正常注入并收尾，外部备份 `32/32` 完整。

| 地图 | 组合 | 目录 | 存活时间 | 峰值人口 | 双排帐篷率 (`exact`) | 拾箱 | 急拆 | 微操 `MK / AN / PE` (`MK/AN`) | 电塔半径 (`[Day, d]`) 与关键事件 |
|---|---|---|---|---:|---:|---:|---:|---|---|
| `BR16` | `v22_3 + v4_1` | `live_run68a` | `D4H8` | `108` | `63.6%` (`36.4%`) | `12` | `9` | `1746 / 1192 / 498` (`1.46`) | `3` 电塔 (`10.6..13.0`)；Day 3 捡箱折损 1 游侠漏怪。 |
| `BR16` | **`v22_4 + v4_2`** | **`live_run69a`** | **`D6H12`** (`+2d4h`) | **`180`** (`+67%`) | **`74.4%`** (`46.2%`) | `3` | `5` | `1366 / 3206 / 565` (**`0.43`**) | **`5` 电塔 (`9.0..15.1`)**、零折兵、造出 `WoodWorkshop`+`Quarry`+`TechBallista`+`Fortify_Chokepoint(t=46,ok=1)`；但 `0` 兵营、`5` 兵力覆盖 5 敞口且 `D06H00 E=0` 时被破。 |
| `BR17` | `v22_3 + v4_1` | `live_run68b` | **`D12H6`** | **`246`** | `68.5%` (`61.1%`) | `0` | `12` | `2149 / 7643 / 565` (**`0.28`**) | Day 2 采石、Day 5 暂停/复工成功；Day 9~12 因 `8` 次 `ok=0` 吞 `32h` 死于第 1 波。 |
| `BR17` | `v22_4 + v4_2` | `live_run69b` | `D4H3` | `112` | `68.2%` (`68.2%`) | **`7`** | `0` | `1590 / 1380 / 201` (`1.15`) | `D03H17` 第 4 电塔推至 `d=16.28`、`Build_MilitaryProd(ok=1)`，同期东南侧帐篷被感染（`col 110->14, CC 5000->3896`，损失 1 游侠）。 |
| `VO19`<br>(`900%`) | `v22_3 + v4_1` | `live_run68c` | `D2H8` | `60` | `72.7%` (`54.5%`) | `3` | `3` | `1796 / 973 / 150` (`1.85`) | `1` 电塔 (`10.63`)，`SetStrongest=14 / SetNearest=12`，南侧近距跑尸群破口。 |
| `VO19`<br>(`900%`) | `v22_4 + v4_2` | `live_run69c` | `D2H10` | `64` | `38.5%` (`30.8%`) | `0` | `1` | `2071 / 458 / 320` (**`4.52`**) | `3` 电塔 (`9.22..9.49`)；`0h` 链内连发 `5` 次 `Scout_Frontier(t=0)`，`SetStrongest=22 / SetNearest=21` 高频抖动，`CC=4878`。 |

### 7.4 关键诊断结论与下一步精准动作

1. **已实锤的正向收益**：`0h` 同帧动作链已彻底消除 `ok=0` 白吞 4 小时问题（`live_run69a` `D00H20` 失败立即重选，`D06H02 Fortify_Chokepoint(t=46,ok=1)` 通电成功；`live_run69c` `D02H06 Expand_Housing(ok=0) -> Scout_Frontier -> Build_Food(ok=1)`）；`BR16` 存活与人口分别提升 `+2d4h` 与 `+67%`，`FullMatch` 胜率升至 `41.29%`，日常误暂停极低（`93.1%–96.0%` 精准）。
2. **`MoveKite / AttackNearest` 比率与实机存活强相关**：`68b (D12H6)` 为 **`0.28`**、`69a (D6H12)` 为 **`0.43`**，而早崩局 `69b (1.15)`、`68a (1.46)`、`68c (1.85)`、`69c (4.52)` 均明显偏高。初步假设：`v4_2` 混入 35% 贴脸 `900% VO` 恶魔城/跑尸后放大了风筝倾向与目标切换抖动（`VO19` 上 `SetStrongest=22 / SetNearest=21`），导致开局兵力反复风筝拉扯而未能稳定点杀贴脸慢/跑怪。
3. **缺少精确首破日志（Observability Gap）**：当前 `live_match_report.json` 未记录 `first_breach`（时间、敌种、坐标、最近友军距离与动作、被咬建筑）与 `first_unit_death` 事件，导致 Day 2~6 漏怪原因只能依赖终局截图反推。
4. **下一步建议顺序（不覆盖默认线上模型前）**：
   - 在 [run_live_ai_match.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/run_live_ai_match.py) 与 [live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py) 补齐 `first_breach` / `first_unit_death` / `emergency_demolish` 轻量事件埋点；
   - 限制 `0h` 瞬发链内重复触发 `Scout_Frontier(home_reg)` 的频次/防抖（避免 `VO19` 两日内 5 次切目标），并排查 `v4_2` 在 `900%` 下 `MoveKite/AttackNearest=4.52` 及 `SetStrongest/SetNearest` 震荡的观测/奖励成因；
   - 用单变量对照复测 `v22_4 (best vs last)` × `Micro (v4_1 vs v4_2)`，拿到确切 `first_breach` 账单后决定下一轮微操与 Stage B 融合微调目标；待三图稳定突破 Day 25~80+ 再晋升默认生产模型。

---

## 8. 桥接/急拆根因修复与 `live_run70 / 71` 实机突破复盘

> **执行状态**: 全部 `81/81` AI 离线单测（含新增回归断言）通过；`live_run70a–c` 与 `live_run71a–d` 均 `GameBridge 0 missing (verified=560)`、`Harmony Classes OK=359`、外部存档 `32/32` 完整；默认线上 ONNX 与 C# `.tbm` 仍未覆盖。

### 8.1 定位并修复的 5 项工程/桥接 Bug

1. **`_emergency_demolish_bitten_buildings` 无破口预算上限**（[live_tactical_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_tactical_micro.py)）：此前“每 tick 最多拆 2 栋”缺少按破口区域总量上限，导致 `live_run70a/b/c` 在 `1.2~5.2s` 内自拆 **`11 / 8 / 7` 栋健康帐篷**。现已改为**按破口 `10c` 半径内 `30s` 合计最多拆 `2` 栋**并补回归单测（`test_live_tactical_micro.py 10/10`）。
2. **`Scout_Frontier(home_reg)` `8h` 覆写与 `duration_s=14.0` 过长**（[run_live_ai_match.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/run_live_ai_match.py)）：删除 `run_reactive_defense_micro` 强行重设 `GOAL_CLEAR_PUSH` `8.0h` 的覆写逻辑；将 `home_reg` 冷却从 `4h` 提至 `12h`（受击告警期间不触发）；实测原版 `1` 游戏小时 ≈ `3.45` 游戏秒，将脉冲从 `14.0s`（`4.1h`）缩至 **`5.0s`（`~1.45h`）**。
3. **`SetStrongest / SetNearest` 无冷却震荡**（[live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py)）：加入单单位 `4.0s` 切换冷却（`test_micro_sandbox_and_policy.py 16/16`）。
4. **`away_haz` 误把北移重位切为收枪纯走**（[live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py)）：仅在高危实体 `<= 10.5c` 或受损且射程内无移动敌军时 suppress shooting，并拆分 `move_modes`（`MoveAtkPos` vs `MoveKitePure`）。
5. **结构化战报埋点**：补齐 `first_breach`、`breach_events`（含瞬间消失建筑）、`first_unit_death`、`unit_deaths`、`demolish_events`（含跳过原因）与 `pickup_events`。

### 8.2 `live_run70a–c` 与 `live_run71a–d` 全量对照表

| 批次 | 地图 | 组合 | 存活时间 | 峰值人口 | 峰值兵力 `[R,So,Sn,Hv]` | 双排率 (`exact`) | `MK/AN` (`Pure`) | 急拆 | 首破 (`first_breach`) / 首亡 (`first_unit_death`) 与里程碑 |
|---|---|---|---:|---:|---|---:|---|---:|---|
| `70a` | `BR16` | `v22_4 + v4_2` | `D5H11` | `128` | `[4,1,0,0]` | `45.2%` (`29.0%`) | `0.45` (`124/1246`) | `12` | `Pause/Resume` 各成功 `2` 次；`D05H01` `4.25s` 连拆 `11` 栋帐篷崩盘；`0` 折兵。 |
| `70b` | `BR17` | `v22_4 + v4_1` | `D8H10` | `176` | `[5,1,0,0]` | `75.5%` (`61.2%`) | `0.39` (`50/1824`) | `9` | `D04H06` `GOAL_CLEAR_PUSH` 时游侠拉出 `28.1c` 漏怪并 `5.17s` 连拆 `8` 栋帐篷，仍恢复出 `Ballista + 兵营 + 采石场 + 6 电塔`；`0` 折兵。 |
| `70c` | `VO19` | `v22_4 + v4_2` | **`D3H20`** | **`86`** | `[4,1,0,0]` | `42.1%` (`31.6%`) | **`0.69`** (`168/1679`) | `7` | `MK/AN` 从 `4.52` 骤降至 `0.69`，`4` 电塔 + `2` 伐木场；`D03H04` `1.19s` 连拆 `7` 栋帐篷；`0` 折兵。 |
| `71a` | `BR16` | `v22_4 + v4_1` | `D4H8` | `128` | `[4,1,0,0]` | `81.2%` (`46.9%`) | `0.42` (`50/916`) | **`2`** | 急拆成功限流；`D04H06` 游侠 `MoveKitePure` 被跑尸 (`zt=1, d=1.4`) 追死。 |
| `71b` | `BR17` | `v22_4 + v4_1` | **`D10H00`** | **`244`** | `[4,1,0,0]` | `70.4%` (`64.8%`) | **`0.28`** (`155/1689`) | `6` | 首破推迟至 **`D07H17`**；建出 `54 帐篷 + 8 电塔 + 4 弩车 + 3 伐木 + 3 风车 + TechBallista + TechSniper`，但全程 `0` 采石 `0` 兵营；`D09H18` 游侠 `MoveKitePure` 阵亡。 |
| `71c` | `VO19` | `v22_4 + v4_1` | `D1H23` | `54` | `[4,1,0,0]` | `75.0%` (`33.3%`) | `2.98` (`228/1484`) | **`2`** | `D01H10` `goal_type=0` 纯巡防下最近游侠在东侧 `13.87c` (`hold`)，西北侧空防。 |
| **`71d`** | **`BR16`** | **`v22_4 + v4_2`** | **`D10H15`** | **`204`** | **`[6,1,0,0]`** | **`76.6%`** (`42.6%`) | **`0.34`** (`71/1910`) | `8` | **`BR16` 新纪录（`+6d7h / +89%` 人口，全程 `0` 折兵）**：`D03H12` `CC` 掉至 `4325` 后稳住 7 天，造出 **`2 采石场 + 1 兵营 + 4 弩车 + 9 电塔 + 3 伐木场 + 2 风车 + 木工坊 + TechBallista`**，实机 `Pause/Resume` 成功（`D08H17->21`）并连续训练 `5` 游侠；`D10H08` 因破口断电 (`E: 6->-19`) 崩盘。 |

### 8.3 核心结论与下一阶段攻坚方向

1. **修复后 `Micro v4_2` 在同图对照中全面优于 `v4_1`**：`BR16`（`71d D10H15 / 0 折兵` vs `71a D4H8 / 死 1 游侠`）与 `VO19`（`70c D3H20 / MK/AN 0.69` vs `71c D1H23 / MK/AN 2.98`）；待补跑 `BR17 (v22_4 + v4_2)` 即可完成三图同配验证。
2. **当下瓶颈归因**：
   - **前期 Day 0–5（约 65% 微操 `Micro v4`）**：`goal_type=0` 纯巡防仍会在开局 5 兵下漏空西北/南侧敞口（`71c D1H10 d=13.87`、`71d D3H09 d=17.59`），且 `v4_1` 两次首亡均死于 `MoveKitePure` 纯收枪。
   - **中早期 Day 5–12（约 35% 宏观 `surrogate_env.py` 扩张抑制）**：核查代码确认 `ctrl_reg = 2.88` 受四项机制压制——① `p1_econ`（D0–D20）零权重覆盖控制区/石矿/兵力，`perim_seal_val` 用 `有塔敞口 / 总敞口 n_fr` 比例奖励反惩罚扩口；② `0` 石头科技线（帐篷/伐木/风车/木工坊/弩车/狙击科技全 `0` 石）延迟采石紧迫感（`71b` 直到 `D09H10` 才试拍 `Build_Stone`）；③ `ACT_CLEAR_REGION` 硬门槛 `army>=6` + 单队串行 + `BTK<1.2`（100% 清空）才允许接电；④ 单队噪音拉怪触发 `>=20%` 撤退风险高于龟缩 2.5 区。
3. **下一步建议**：
   - 先补跑 `BR17 (v22_4 + v4_2)` 验证 `v4_2` 在 `BR17` 上是否突破 Day 12+；
   - **`Micro v4_3` 定向强化**：提升 `S9` 早期 `4R+1S` 多敞口分散防漏与 `900% VO` 近距控线训练，降低 `MoveKitePure` 被贴死概率；
   - **`Macro v23` 扩张机制解绑**：将 `reg_controlled` 升级为按已清进度提前外扩电网/采矿 + 多队并行清图，并将 `perim_seal_val` 敞口比例反惩罚改为绝对空间/矿产收益均衡，让模型在塔防稳线后自然转向造兵扩张。

