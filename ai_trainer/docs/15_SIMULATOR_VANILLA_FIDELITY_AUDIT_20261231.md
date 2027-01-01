# 全栈模拟器原版真实性逐机制溯源审计报告（2026-12-31）

> **审计基准**：直接反编译 `lib/TheyAreBillions.exe`（v1.0.14.29，含解码 `MapGenerator` 全部 32 条 Eazfuscator 字符串）与 `lib/DXVision.dll`、未加密原版资产 `ZXGame.dxprj`（`EntityTemplates` 精确 `Entity.Size` 与感染产尸表）、内存转储 [vanilla_zxrules_full.json](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/data/vanilla_zxrules_full.json)，以及 `TABCoopMod` C# 源码（[CoopBalanceManager.cs](file:///d:/ClaudeCodeProject/TABCoopMod/src/TABCoopMod/Sync/CoopBalanceManager.cs)、[ControlServer.cs](file:///d:/ClaudeCodeProject/TABCoopMod/src/TABCoopMod/Testing/ControlServer.cs)、[NetCommand.cs](file:///d:/ClaudeCodeProject/TABCoopMod/src/TABCoopMod/Commands/NetCommand.cs)、[GameBridge.04_MayorLobbyAndMapGen.cs](file:///d:/ClaudeCodeProject/TABCoopMod/src/TABCoopMod/Core/GameBridge.04_MayorLobbyAndMapGen.cs)）。
>
> **审计执行方式**：4 个完全独立的子代理并行只读审查全部 3 套模拟器 + 实机桥接代码，逐条给出“模拟器源码位置与公式 ↔ 反编译原版确切类/方法/ZXRules 键与公式”映射。

---

## 一、全栈总览统计（共 158 项机制）

| 子系统 | 审计文件范围 | 总项数 | EXACT | APPROX | MISMATCH | FABRICATED | UNVERIFIED |
|---|---|---:|---:|---:|---:|---:|---:|
| **1. 宏观经济 / 科技 / 土地 / 市长 / 评分** | `surrogate_env.py`, `vanilla_zxrules.py`, `spatial_preprocess.py`, `run_live_ai_match.py` | **46** | 13 | 6 | 21 | 6 | 0 |
| **2. 宏观波次 / 僵尸 / 噪音 / 空间战斗** | `spatial_zombie_sim.py`, `surrogate_env.py`, `map_schema.py`, `micro_combat_surrogate.py` | **25** | 4 | 6 | 12 | 3 | 0 |
| **3. 2D 建筑选址沙盒与实机桥** | `placement_sandbox.py`, `placement_dataset.py`, `live_placement_controller.py`, `natural_chokes.py`, `ControlServer.cs` | **44** | 7 | 8 | 25 | 4 | 0 |
| **4. 2D 战术微操沙盒与实机桥** | `micro_sandbox.py`, `micro_v7_sandbox.py`, `live_neural_micro.py`, `ControlServer.cs`, `NetCommand.cs`, `GameBridge` | **43** | 3 | 8 | 29 | 2 | 1* |
| **全栈合计** | **全部 3 模型模拟器 + 实机桥 + C# 接口** | **158** | **27 (17.1%)** | **28 (17.7%)** | **87 (55.1%)** | **15 (9.5%)** | **1 (0.6%)\*** |

> \* 唯一的 1 项 `UNVERIFIED`（微操 #43）为 7 个原版表字段（`Params.Power`、`ExtraUnitsWhenInfected`、`TerrainSpeedPercentage`、`MinTargetDistance`、`ProyectileSpeed`、`CanAvoidOverkill`、`EntityWatchInterval`）：其类定义与调用公式均已反编译确认，仅需在 `ControlServer.cs` 的 `AiDumpRulesTool` 一次性补导具体数值行写入 `vanilla_zxrules_full.json`。

---

## 二、因果闭环：本次审计一次性定位了全部历史顽疾的底层真因

### 1. 为什么 `hf_reg_max` / `home_plot_cap` 等属于必须清除的捏造经验常数？
- 在 `surrogate_env.py:2408-2492` 中，`hf_reg_max`（原 `4.0`、后改 `10.0`）、`home_plot_cap (21/46)`、`reg_power_cov (0.45+0.45)`、`home_saw_lim (2/3)`、`eff_mill_cap (/55)`、`eff_large3_cap`、`plaza_res_plots (0.42)` 全部是**无原版来源的手工抽象经验上限**。
- 原版《亿万僵尸》**不存在任何标量建筑上限**：每个区域能放几座猎屋/农场/民房/风车，100% 由 2D 地图网格的地形可建性、`EnergyLayer`（CC `dx²+dy² < 121` / Tesla `< 81` 且被海/山/林 4 邻阻断）、`SameBuildingMargin` 与 `ActivityArea` 资源不重叠决定。
- 正确做法不是把 `4.0` 调成 `10.0`，而是**彻底删除全部手工标量上限**，在 `.tabmap.bin` 预处理阶段直接用精确原版 2D 几何扫描出每张图、每个区域在 `0/1/2` 座特斯拉下的真实可放格数与按降序排列的 Top-K 猎屋/渔屋/农场/伐木场/采矿场产值表。

### 2. 为什么实机前 10 天人口偏低（<150–200）且宏观模型狂造 25–30 游侠？
在 `real_train_graphs.npz`（191 图，加载真实 `micro_combat_surrogate_v3.pt`，80d W1、零墙零弩塔、15 帐篷）上的只读定量扫描直接锁死 6 重失真共振：
- **W1 与游荡波规模倒挂膨胀 `1.79×–2.50×`**（`surrogate_env.py:1944,1782`）：`CoopBalanceManager.cs:572-625` 规定多基地 `Balanced/BalancedPlus` 单基地 `Swarm Easy` 与 `Roaming` 为 **`0.68× (2P) / 0.58× (3P)`**（单人原版 `1.0×`），模拟器反写为 `1.22× / 1.55×`（`contrastive` 下高达 `2.87×`）！叠加四边 `Roaming Weak` 被压成**每边 1 个单点抱团突击队**（实机沿 70% 边界散刷）+ 捏造的 W1–4 `40% DressedA` + W2–4 多翼包夹，导致 `4R+1S` 在模拟器 D13 存活率仅 **`50.0%`**，唯有暴到 **`25R+1S`** 才能达到 `100%` 零损通关（`stray_leaks=0.02`）。
- **新兵游侠在模拟器虚强 `1.5×–2.0×` + 噪音低估 `4×–8×` + 88% 免伤清图**：无老兵机制，D1 新兵游侠拿到 `1.61 BTK/h`（真实新兵仅 `0.88–1.12`）。
- **科技耗时快了 `2.5×` + 同一木工坊非法双研**（`vanilla_zxrules.py:149`）：`ZX.Commands.Technology.#=zzwd2afLmAtDw` 重写了基类计时，常规科技 **`70s = 20.0h`**（奇观 **`40.0h`**），模拟器错当 `8.0h`；前 5 项科技模拟器仅需 `24–40h`，实机需 **`100h`（慢 2.5 整天）**！
- **食物建筑少算 `+44` 人口**（`surrogate_env.py:1545`）：原版 `Hunter/Fisherman +2`、`Farm +12`、`AdvFarm +24` 人口，模拟器全给 `0`。
- **食物产出与 CC 供电面积失真**：`spatial_preprocess.py:488` 把 CC 供电圆面积多算 **`+44%`**（`12.25c` vs `<11c`）；猎屋在 `DS/AL` 实机仅 `4–9` 粮却被硬保底 `11`，农场硬保底 `36`；漏渔屋；仓库错锁在石工坊+银行后且漏食物 `+20%`；冻土 `AL` 电力浮点直乘（原版帐篷/猎屋取整仍 `1E`）。
- **市长系统 100% 捏造**：模拟器硬编码 `左=经济 / 右=军事` 3 变体，原版 `ZXGame.#=zcITiOSD6YNmD` 随机抽 **1 男（左）+ 1 女（右）**（126 名池含免费农场/箭塔/科技），导致实机选市长等于随机乱点。

### 3. 为什么 Placement 实机频繁卡 4×4 空地、偏爱非法斜墙、贴怪塌房？
- **7 类建筑 `CellSize` 全链路错误**（实测 `ZXGame.dxprj`）：`HunterCottage`/`FishermanCottage`/`EnergyWoodTower` 为 **`1×1`**（模拟器/实机错写 `2×2` = 4× 面积）；`WoodWorkshop`/`StoneWorkshop`/`Foundry`/`WareHouse` 为 **`4×4`**（含边距需 `6×6=36` 格，非 `3×3=25` 格），且 `live_placement_controller.py:534` `if probe_sz in (1,2,3,5)` **主动丢弃了 C# 返回的 `sizeW=4`**！`PowerPlant=3×3`，`Gate=3×1/1×3`，`Tesla SBM=4(最小距5)` 且 `IgnoreBuildingsMargin=True`。
- **4 类采集公式全错 + 缺矿场重叠锁 + `farm_claimed` 伪阻挡**：`Farm` 原版 `Earth=0`（模拟器送 `+32` 粮达 `16.5×` 误差）且从不阻挡放楼；`Hunter` 原版 `Water=0`（模拟器送 `+1.6/Water`）；`Sawmill` 原版 `60` 格 `*0.5`（模拟器 `2×` 虚高）；`Quarry` 原版 `32` 格 `*0.5` / `Gold*10` 且有交集重叠锁。
- **电网穿山穿海穿林 + `B_TESLA ch21` 黑雾透视 + `Market/Bank` 多算 53 虚假锚点 + `ch29/cond[34:42]` 漂移**：`ControlServer.cs` 已有精确 `visibleArr` 却未导出 `bit 16`；`outer_dir` 训练端透视全图黑雾而实机全 0；`bitten_unguarded` 忽略己方 5 兵并秒杀 5000HP 主城。

### 4. 为什么 Micro 在 D8–D12 边缘帐篷暴毙、过度信赖应急墙、高频微幅抖动打不出箭？
- **建筑感染阈值 `DeffensesLife` 缺失**：原版 `Damage >= DeffensesLife` 立即感染——帐篷 **`15/60 HP`（25%，1 跑尸咬 1.5s 爆尸！）**，CC `2500/5000`；模拟器按 `0 HP` 算（6.0s），抗咬度虚高 **`4.0×`**，且实机 `b_tok[3]` 到 `0.75` 就消失。
- **应急木墙 `WallWood` 建造速度虚高 `10.5×`**：原版 `80 HP` 起步、`+22.86 HP/s`（**14.0s** 满 400HP）；模拟器 `40 HP` 起步、`+240 HP/s`（**1.5s** 满）。
- **`randomize_dt=True`（均值 `0.46s` vs `0.25s`）使 6 处固定步数时钟整体漂移 `1.84×`**：噪音衰减变 `3.68s`、听觉轮询变 `14.7s`、回血变 `3.68s`、建墙 CD 变 `27.6s`（实机 `15s`）、切优 CD 变 `7.36s`（实机 `4s`）、爪击发声变 `1.84s`。
- **缺失 `TimeLoad`/`TimeUnload` 拔枪收枪状态机**：游侠停下首箭需 `0.50s Load + 0.20s PreAction = 0.70s`，起跑需 `0.25s Unload`（每次微操漏算 `0.75s`）；且实机 `GameBridge.NotifyUnitCommandExecuted:1751` 无条件调用 `_mBehavSetResetMem(true)`，误把 `Stop`/`SetTargetPriority*` 的前摇打断！
- **民房真实视野为 `WatchRange=6`（~7c）而非 `4.0c`**；`sf[51]` 实机未对黑雾单僵尸截断 `<=1.0`；Mutant/Harpy 攻击噪音低估 `6×–7.2×`，建筑塌陷噪音应为 `NHumansInside * 50`（帐篷 `200`、木屋 `400`、石屋 `800`）。

---

## 三、分模块全量机制明细表

### 模块 1：宏观经济 / 产出 / 土地电力 / 科技 / 市长 / 评分（46 项）

| # | 机制 | 模拟器位置与数值 | 原版确切来源（类/方法/ZXRules） | 判定 | 核心偏差 |
|---:|---|---|---|---|---|
| 1 | 时钟与 8h 经济周期 | `vanilla_zxrules.py:16-17` `3.5s/h, 8h/tick` | `ZXLevelState.#=zUACAEMZ9C31RPNXHQg23RJo=`; `CResourceGenerator 28000ms` | **EXACT** | — |
| 2 | 经济结算相位 | `surrogate_env.py:4555` 全局批结算 | `CResourceGenerator.#=zzHXxhbjNa0Zf` 每栋建筑独立 28s 周期 | **APPROX** | ±4h 相位平滑 |
| 3 | 初始库存/人口/兵力 | `vanilla_zxrules.py:18-27` `100G,20W,4R+1S` | `ZXLevelState.#=zf9PbDap0F6OC` + `CommandCenter` + `ZXLevelGenerator` | **EXACT** | 野外另刷物资箱与废弃塔 |
| 4 | 6 主题 `ScoreFactor` 与 Mods 表 | `vanilla_zxrules.py:194-201` | `ZXMapTheme.AllThemes` | **EXACT** | 表本身精确 |
| 5 | 冻土 `AL` 电力 `×1.3` 取整 | `surrogate_env.py:1751,3657` 浮点直乘（Tent `1.3E`） | `ZXDefaultParams.#=zhaOpNqEJbvyv`: `base + Round(base*0.3)`（Tent/Hunter 仍 `1E`！） | **MISMATCH** | **P0**：冻土前 20 房+4 猎多扣 `+7.2E` |
| 6 | 占用与维护生效时机 | `surrogate_env.py:1512,3680` | `ZXLevelState.#=zBpC6By32LAqv` | **EXACT** | — |
| 7 | 建造/训练 1h 整步倒计时 | `surrogate_env.py:1430,4491` | `CBuildable.#=zzHXxhbjNa0Zf` 33.33ms 连续累加 | **APPROX** | 非整数小时偏慢 3–7% |
| 8 | 住房链造价/时间/产出/升级 | `vanilla_zxrules.py:29-61` | `vanilla_zxrules_full.json` + `Upgrade.#=zcPu1$70ruiRE` | **EXACT** | 29 项 0 误差 |
| 9 | 已建模经济/防御/兵种基础表 | `vanilla_zxrules.py:63-163` | `vanilla_zxrules_full.json` | **EXACT** | 100+ 字段 0 误差 |
| 10 | 缺失中后期升级/兵种/奇观 | `surrogate_env.py` 未实现 | `MillIron/AdvFarm/AdvQuarry/Radar/WTStone/TrapBlades/Lucifer/Titan/TheInn/5 Wonders` | **MISMATCH** | 限制中后期上限 |
| 11 | 拆除退款 / 零进度撤单 | `surrogate_env.py` 无 | `Destroy` 退 50%，`UndoBuilding` 退 100% | **MISMATCH** | 无法拆旧腾地或解死锁 |
| 12 | 暂停/恢复生产 | `surrogate_env.py:2982,6053` 8h CD、停铁扣 5.0(建 5.5)、停主林 `/10`(建 `/14`) | `ModifyProduction` 0h CD，精确扣该栋建筑真实产量 | **MISMATCH** | 漏产 + CD 与实机(4h)/原版(0h)错位 |
| 13 | 欠电断电与采集降产 | `surrogate_env.py:4560` `brownout_mul` 全图减产 + 全炮塔停 | `SystemForBuildings.#=zODytuS1LHM4E_N3DvA==`: 仅 4 炮塔按耗电降序关停，**采集永不降产** | **FABRICATED** | 纯捏造降产 |
| 14 | 发电厂木产前置 | `surrogate_env.py:2572` 无前置、负木归零 | `ZXCommand.#=z$HW1u2avGI2so0TLg6a61YZoudmtV6$W8A==`: 强制 `WoodProduction >= 10` | **MISMATCH** | 允许低木产白嫖 `+160E` |
| 15 | 负金币欠债与逃兵 | `surrogate_env.py:4596` 0 截断，首跳逃 6% 全军 | `Gold >= -10000`；`NTurns==1` 宽限；`>=2` 按 `Level` 升序驱散塔外单位全额抵债 | **MISMATCH** | 过罚短暂赤字、未保塔内驻军 |
| 16 | 负食物惩罚 | `surrogate_env.py` 无 | `ZXLevelState.#=zBpC6By32LAqv`: 超额单位 `ArmyFoodPenaltyCost`（军费翻倍） | **MISMATCH** | 缺负粮经济雪崩 |
| 17 | 负石油逃兵 | `surrogate_env.py:4580` 逃 10% 重甲 | 原版全局无任何负石油逃兵（仅禁新建耗油兵） | **FABRICATED** | 纯捏造机制 |
| 18 | 食物建筑提供人口 | `surrogate_env.py:1545` `colonists += 0` | `Hunter +2`, `Fisherman +2`, `Farm +12`, `AdvFarm +24`, `CrystalPalace +60` | **MISMATCH** | **P0**：D10 少算 `+44` 人口 |
| 19 | 猎屋食物产量公式 | `surrogate_env.py:3748` `clamp(11,17)` 无树/主题 | `SysTerrainResources`: `R=3` `ceil((W*TreesF+G*GrassF+E*EarthF)*0.8)`（`DS/AL EarthF=0`） | **MISMATCH** | **P0**：DS/AL 实机 `4–9` 被硬抬至 `11` |
| 20 | 渔屋采集 | `surrogate_env.py` 缺失 | `80G,1E,-2G,+2Col,8h`, `R=3 ceil(Sea*0.66)` | **MISMATCH** | 有水图开局粮产被低估 |
| 21 | 农场食物产量公式 | `surrogate_env.py:3748` `clamp(36,62)` | `R=2` 32 格 `ceil(Grass*2.0)`，区间 `2~64` | **MISMATCH** | **P0**：贫瘠草皮硬抬至 `>=36` |
| 22 | 伐木场产出近似 | `surrogate_env.py:3767` 线性 `/14` `/10` | `R=3` 60 格 `ceil(Wood*0.5)` | **APPROX** | 稀疏林略高、密林略低 |
| 23 | 采矿场混采与金矿 | `surrogate_env.py:3775` 纯石6/纯铁5.5/自动金48 | `R=2` 可双采石铁 + 金×10；实机 `:1735` 却禁采金矿 | **MISMATCH** | 单矿产量失真且与实机反向 |
| 24 | 油井固定产油 | `surrogate_env.py:3822` `10.0` | `OilPlatform.OilGen = 10` | **EXACT** | — |
| 25 | 单市场溢出卖价 | `vanilla_zxrules.py:131` `1/2/4/8` | `20*(0.05+(N-1)*0.02)`，`N=1` 精确 | **EXACT** | 多市场见 #26 |
| 26 | 市场折扣/3 座上限/交易 | `surrogate_env.py:1341,1572` 限 1 座、全图 `0.84` | `Max=3, MinCol=200/400/600`, `Round(Food*0.8)`（帐/农 `-25%`, 石 `-18.75%`）, `1.4x/1.8x` 卖价 + 5 单位手动买卖 | **MISMATCH** | 住宅省粮低估 36%、外区白嫖 |
| 27 | 银行加成与 3 座上限 | `surrogate_env.py:793,1345` 限 1 座、全图 `1.22` | `Max=3, MinCol=400/800/1200`, `27×27` 完整包含内 `+30%` 取整 | **MISMATCH** | 缺 2/3 银行、外区白嫖 |
| 28 | 仓库储量与金币上限 | `vanilla_zxrules.py:113,27` `+50 / +2000G` | `Max(50, sum(Storage))*40` | **EXACT** | — |
| 29 | 仓库零前置与 `+20%` 食物 | `surrogate_env.py:1348,4558` 锁石工坊+银行、限 2 座、漏食物 | **Day 0 可建**、无数量上限、范围内含 **Farm/Hunter/Fisherman 食物 `+20%`** | **MISMATCH** | **P1**：漏 20% 粮产且封死早期仓库流 |
| 30 | **科技研发耗时** | `vanilla_zxrules.py:149` 常规 **`8.0h`**、奇观 `16.0h` | `ZX.Commands.Technology.#=zzwd2afLmAtDw`: `Round(1.4*f*50)` → 常规 **`20.0h`**、TheInn `30.0h`、奇观 **`40.0h`** | **MISMATCH** | **最高危 P0**：快 **2.5×**，前 5 科技差 2.5 天 |
| 31 | 16 项科技金币费用 | `vanilla_zxrules.py:139-153` | `vanilla_zxrules_full.json` | **EXACT** | 0 误差 |
| 32 | 跨工坊并行/同工坊互斥 | `surrogate_env.py:1373,2604` 全局单锁 + 设施科技独立双研 | 3 座工坊可跨工坊 3 并行，同一工坊内严格串行 | **MISMATCH** | **P0**：前期木工坊双研白嫖、后期禁并行 |
| 33 | 设施解锁链与石墙拆分 | `surrogate_env.py:1335,2604` 强制单线 + 捆绑石墙与电塔 | 互不前置；石墙与电塔独立；工坊被毁撤销对应科技 | **MISMATCH** | 与实机 `def_tech` 错位 |
| 34 | 兵营/工坊 5 槽训练队列 | `surrogate_env.py:2650,4515` | `CCommandable.#=zRQYIK_o=` (`OrdersQueued<4` + 1 = 5 槽) | **EXACT** | — |
| 35 | CoopTech 与队友动作 | `surrogate_env.py:2627,2955` | TABCoopMod 联机自定义，单人无 | **FABRICATED** | 单人需隔离 |
| 36 | 奇观 7 期分期与前置 | `surrogate_env.py:2974,4447` Foundry 前置、7 期共 7000G | `WoodWorkshop` 前置；Tech(`7000G,40h`)+本体(`7000G,8h`)=`14000G/200W/200S/300I` + 3 仓库门 | **FABRICATED** | 成本减半且前置错误 |
| 37 | **CC (`11c`) 与特斯拉 (`9c`) 半径** | `spatial_preprocess.py:488` 从 5×5 外缘 `<=10.25`（中心 `12.25c`） | `DXHelper_Circle.ProcessCells`: `dx²+dy² < 121`（CC 中心 `<11c`，距外缘 `8.95c`）；Tesla `<81` | **MISMATCH** | **P0**：CC 面积多算 **`+44%`** |
| 38 | **区域供电与土地/槽位上限** | `surrogate_env.py:2408-2492` `hf_reg_max/home_plot_cap/reg_power_cov/...` | 原版无任何标量上限，全由 2D 网格几何与连通性决定 | **FABRICATED** | **P0**：纯经验捏造，必须改 2D 预计算 |
| 39 | 特斯拉基础参数与野区破坏 | `vanilla_zxrules.py:64`, `surrogate_env.py:1703` | `200G/10W/1wkr/8h/-4G` 精确；野区 `0.18` 为聚合近似 | **APPROX** | 另见模块 2 #25 |
| 40 | 市长人口阈值 | `vanilla_zxrules.py:189` `30/200/600/1200` | `ZXMayor.#=zKoAL_0mX1HQ$MX4xl4QSR18=` | **EXACT** | — |
| 41 | 市长弹窗延迟 | `surrogate_env.py:4605` 立即 | `ZXSystemGameLevel` `6000ms` 现实延迟 | **APPROX** | 极小偏差 |
| 42 | **市长候选池与左右抽样** | `surrogate_env.py:3928` 左=经济/右=军事 3 变体 | `ZXGame.#=zcITiOSD6YNmD`: 126 名池随机抽 **1 男(左) + 1 女(右)**，含免费科技/建筑/千金 | **FABRICATED** | **P0**：实机策略选市长等同盲点 |
| 43 | 官方 `ScoreFactor` | `surrogate_env.py:809-837` | `ZXRandomLevelParams.ScoreFactor` | **EXACT** | — |
| 44 | 官方结算分数 | `surrogate_env.py:874-890` | `ZXRandomLevelParams.#=zCq2AD_K7Ea9p` | **APPROX** | 漏 5 奇观、用估算杀敌数 |
| 45 | RL 过程评分战败扣感染 | `surrogate_env.py:839-872` | 原版战败不扣 `NColonistsInfected`，按 `MaxColonists/20` | **MISMATCH** | 非原版战败扣分斜率 |
| 46 | `run_live_ai_match.py` 错位 | `MillIron=50`, `def_tech` 顺序, 禁金矿, 暂停 4h CD, 缺野外箱 | 原版 `MillIron=60`, 可采金矿, 0h CD, 野外箱/废弃塔 | **MISMATCH** | 实机多处语义脱节 |

---

### 模块 2：宏观波次 / 僵尸 / 噪音 / 空间战斗（25 项）

| # | 机制 | 模拟器位置与数值 | 原版确切来源（类/方法/ZXRules） | 判定 | 核心偏差 |
|---:|---|---|---|---|---|
| 1 | 时钟与 8h 结算 | `vanilla_zxrules.py:16-17` | `ZXLevelState` + `CResourceGenerator` | **EXACT** | — |
| 2 | 主题倍率与奇观分 | `surrogate_env.py:820-900` | `ZXMapTheme` + 6 座奇观 `1000..2000` | **APPROX** | 漏 5 奇观分 |
| 3 | 周期波次时刻表 | `surrogate_env.py:2038,5157` | `MapGenerator` + `ScaleTime` + 不缩放 `0..24h RandomOffset` | **APPROX** | 100d/150d 终波偏移、缺随机抖动 |
| 4 | 波次提前预警时间 | `surrogate_env.py:2659` W1–9 全 `24h` | `MapGenerator`: `Swarm Easy/Hard` **`8h`**，仅 `Final = 24h` | **MISMATCH** | **P0**：提前 3× 暴露方向 |
| 5 | **波次规模与 `preset_mul`** | `surrogate_env.py:1944,1782` `preset=1/2 → 1.22x/1.55x` | `CoopBalanceManager.cs:572-625`: 多基地 `Early/Roaming` 为 **`0.68x(2P)/0.58x(3P)`**，1P `1.0x` | **MISMATCH** | **最高危 P0**：高估 **`1.79×–2.50×`**，直接推高 D10 游侠至 25–30 只 |
| 6 | 波次兵种构成 | `spatial_zombie_sim.py:846` W1–4 含 **40% `DressedA`** | `MapGenerator`: `Swarm Easy` 100% 45HP 跑尸；`Final` 全图末日村泄洪 | **MISMATCH** | **P0**：W1–4 虚难、终波漏末日村泄洪 |
| 7 | 周期波次多翼包夹 | `spatial_zombie_sim.py:800` W2–4 拆 8%–28% 至 ±45° | `MapGenerator`: 单边 `Dispersion=8/20`，**0% 侧翼分流** | **FABRICATED** | **P0**：无依据强迫早期多向修墙 |
| 8 | **四边 `Roaming` 游荡波** | `spatial_zombie_sim.py:1539` 每边压成 **1 单点团**；低人口错周期 | `MapGenerator`: 沿 **70% 边界 (~170 格)** 散刷；低人口 `240h/120h`, `960h/240h` | **MISMATCH** | **P0**：每边变成 `7–14` 只抱团突击队 |
| 9 | 合成图 Boss 倍率/距离 | `map_schema.py:456` `1.0/1.2/1.5x`, `>=58c` | `MapGenerator`: 分档 `0.5/1/2/3x`；Mutant `>=64c`、Giant `>=70c` | **MISMATCH** | 仅影响合成图 |
| 10 | 噪音半衰衰减 | `surrogate_env.py:4701` `*=0.2973/h` | `ZXSystemGameLevel` 每 2s `>>=1` (`0.5^(3.5/2)=0.29730`) | **EXACT** | — |
| 11 | **噪音唤醒方程与半径** | `spatial_zombie_sim.py:1058` `A*22/(100*d²)` + `A>=50/65/80/240` 门槛 | `ZXEntity.#=zNLBMDZtSEulr`: 半径 `WatchRange*4` (`20..48c`)，`A*(20*AAF)/(100*d²)`，**无门槛** | **MISMATCH** | **P0**：普尸半径 2×/灵敏度低 2–7.3×，Mutant 错加门槛 |
| 12 | **武器开火与 Mutant 噪音** | `surrogate_env.py:4761`, `spatial_zombie_sim.py:2241` Thanatos `30.8`、缺 Mutant 咆哮 | 2s 半衰稳态：**Thanatos `773.5`**、**Mutant `1154`**、Ranger `3.4/6.3`、Soldier `18.9/23.2`、Sniper `18.7/31.5` | **MISMATCH** | **P0**：Thanatos 低估 **`16×–18×`**、游侠低估 **`4×–8×`** |
| 13 | 末日村出兵/周期/掉落 | `surrogate_env.py:4788,4944` 含 15–40% Harpy、D8–29 近巢、掉 400G | `CInfectionNest`: **0% Harpy/Venom**；D20 起每 5d；摧毁掉 **2/4/6 Pickables** (`1000G/20res`) | **MISMATCH** | **P1**：凭空刷女妖、掉落低估 3×–6× |
| 14 | 建筑感染/警报/产尸 | `spatial_zombie_sim.py:2365` 200HP/160声/100%跑尸 | `DeffensesLife` (Tent `15`, CC `2500`), `NHumansInside*50` (Tent `200`, Tesla `50`), 37.5%慢+50%跑+12.5%着装 | **MISMATCH** | **P1**：帐篷警报低 4×、特斯拉高 3.2× |
| 15 | **女妖跳石墙** | `spatial_zombie_sim.py:2131` 石墙免疫跳墙 | `CMovable.#=zMgpsCOScDEumTw2atg==`: 木/石墙均 `2048u`，`<=2.8c` **同等被跳过** | **MISMATCH** | **P1**：误导“升石墙防女妖” |
| 16 | 城墙/城门基础属性 | `vanilla_zxrules.py:67-76` | `vanilla_zxrules_full.json` | **EXACT** | — |
| 17 | 木刺/铁刺陷阱 | `surrogate_env.py:277,4244` | `Trap.OnUpdate` 5/10 伤、1HP/s 损 + 减速 | **APPROX** | 缺铁刺与减速 |
| 18 | 木瞭望塔增益 | `spatial_zombie_sim.py:1994` `+25% DPS` | `CUnitsHolder.#=zv3e0YjU=`: 仅 **`+2` 射程 + 免疫近战，`0% DPS`** | **MISMATCH** | **P2**：凭空 +25% 火力 |
| 19 | 三大防御塔 | `vanilla_zxrules.py:118-120` | `Ballista/ShockingTower/Executor` | **APPROX** | 缺转向耗时与脉冲特征 |
| 20 | 兵营 5 槽与造价 | `surrogate_env.py:2600,4565` | `CCommandable.#=zRQYIK_o=` | **EXACT** | — |
| 21 | **老兵晋升与兵种 DPS/AOE** | `vanilla_zxrules.py:183` 无老兵、D1 游侠 `1.61`、机枪 `0.49–0.63` AOE | `Human.#=zhUhF$$I=` 老兵 `+103%–140%`；D1 游侠真实 `0.88–1.12`；**机枪 `EffectRadius=0` 无 AOE** | **MISMATCH** | **P0**：D1 游侠虚强 1.5–2×，后期老兵偏弱 35–45% |
| 22 | 野外清图抽象公式 | `surrogate_env.py:4798` `front_budget/runner_kite=0.88` | 原版无抽象清图公式 | **FABRICATED** | **P2**：纯游侠近乎零战损扫图 |
| 23 | 开放防线 `p_slip` & V3 | `spatial_zombie_sim.py:1800` | V3 源自实机拟合（`12R` 饱和），其余为启发式 | **APPROX** | V3 在 12R 饱和 |
| 24 | 野生僵尸游荡与雪球 | `spatial_zombie_sim.py:1240` | `ZXBehaviour` 9.375% 游荡 + 238t 同格 ≥3 只雪球 | **APPROX** | 缺雪球物理 |
| 25 | 特斯拉 `safe_f<0.18` 必毁 | `surrogate_env.py:1704` `+160` 声 | 原版需实体咬掉 `35 DefHP`，仅 `+50` 声 | **FABRICATED** | 硬阈值 + 警报 3.2× |

---

### 模块 3：2D Spatial Placement 沙盒与实机桥（44 项）

| # | 机制/通道 | 模拟器/实机位置与数值 | 原版确切来源（反编译 / `ZXGame.dxprj`） | 判定 | 核心偏差 |
|---:|---|---|---|---|---|
| 1 | 建筑尺寸（13 类匹配项） | `placement_sandbox.py:66` CC5/房农林矿塔2/营市银3/墙1 | `ZXGame.dxprj` `EntityTemplates` | **EXACT** | — |
| 2 | **建筑尺寸（7 类失配项）** | `placement_sandbox.py:66`, `live_placement_controller.py:67,534` `Hunter/Fish/Tesla=2`, `Wk/Foundry/WH=3`, `L534` 丢弃 `sizeW=4` | `ZXGame.dxprj`: **`Hunter/Fisherman/Tesla=1×1`**; **`WW/SW/Foundry/WareHouse=4×4`**; **`PowerPlant=3×3`**; `Gate=3×1/1×3` | **MISMATCH** | **最高危 P0**：4× 膨胀 / 44% 缩水 + 实机丢 `sizeW=4` |
| 3 | `BuildingMargin` 表 | `placement_sandbox.py:76` | `vanilla_zxrules_full.json` | **EXACT** | — |
| 4 | `IgnoreBuildingsMargin` 互免 | `placement_sandbox.py:1029` 仅豁免墙 | `Structure.#=z2IRuTX3OAzJgkAHNDKW65bN9UxnV`: `Tesla/Oil/Wall/Gate` 均互相跳过边距 | **MISMATCH** | **P0**：沙盒错禁电塔/油井贴建筑放 |
| 5 | `SameBuildingMargin`（匹配） | `Mill=6, Market/Bank=15` | `Structure` + `PowerMill` | **EXACT** | — |
| 6 | `SameBuildingMargin`（失配） | `Tesla=6, WH=15, PP=6, Shock=0` | **`Tesla=5(SBM=4)`**, **`WH=16(SBM=12)`**, `PP=0`, **`Shock=5(SBM=3)`** | **MISMATCH** | **P0**：封杀 `d=5` 合法电塔、放行非法仓库 |
| 7 | 采集建筑重叠规则 | `placement_sandbox.py:141,1049` 圆盘 + **无矿场重叠检查** | 方形 `ActivityArea` 交集内**是否存在匹配资源格**（含矿场！） | **MISMATCH** | **P0**：沙盒允许无限双采同矿脉 |
| 8 | 采集前置与油井禁建圈 | `k_enlarge1_2x2`(含角), 油井 `r=2.2`, 无 `NearSea` | `NearWood/Grass/Mineral` **仅 8 正交邻**；油井须与 `OilSource` 精确重合 + 1 格禁建圈 | **MISMATCH** | 放行非法对角贴树/草与错位油井 |
| 9 | 民房过道规则 | `placement_sandbox.py:1054` 8 邻 + 5×5 核 | `Structure` 12 格含角 `MinEmpty` + `MaxBuildingsAdjacent` | **APPROX** | 主行为相近，细节缺四角与豁免 |
| 10 | 城墙斜线与厚度上限 | `placement_sandbox.py:390` 允许纯斜线 1 格墙 | `DisableDiagonalBuilding` **严禁纯斜墙**；禁 `3×3` 实心墙（最多 2 层） | **MISMATCH** | **P1**：斜口封墙成本低估一半 |
| 11 | `HasNearEnemies` 与 `farm_claimed` 伪阻挡 | `placement_sandbox.py:1022` `farm_claimed` 永久锁死 32 格；无近敌检查 | 原版距敌 `<=4c` 禁建、须通 CC；**农田从不阻挡其他建筑** | **MISMATCH** | **P0**：锁死农田外围泥土不让放楼/修墙 |
| 12 | **电网 `<r²` 与海/山/林 4 邻阻断** | `placement_sandbox.py:135,916` `<=11/<=9` 穿山穿海穿林 | `ZXSystemMapLayers`: 整数中心 `<11/<9` (`373/249` 格)，`Sea/Mountain/Wood` 清零 + **4 邻连通** | **MISMATCH** | **P0**：沙盒穿山穿林供电、对称差 25–31 格 |
| 13 | `HunterCottage` 产粮公式 | `placement_sandbox.py:1050` `2×2, r=3.2`, **`Water*1.6`** | `TerrainSystem`: `1×1, 7×7-1=48` 方框 `ceil((W*TreesF+G*GrassF+E*EarthF)*0.8)` (**`Water=0`**) | **FABRICATED** | **P0**：把水域当猎场、权重虚高 2.3–3.8× |
| 14 | `FishermanCottage` | 混入 `B_HUNTER` 未训练 | `1×1, 7×7-1=48` 方框 `ceil(Sea*0.66)`, `NearSea` | **MISMATCH** | 实机渔屋调用错误 `2×2` 类别 |
| 15 | **`Farm` 产粮公式** | `placement_sandbox.py:1057` `Grass*2 + Earth*1` | `TerrainSystem`: `6×6-4=32` 方框 **仅 `ceil(Grass*2)`，`Earth=0`！** | **MISMATCH** | **P0**：纯泥土送 `+32` 粮（最高 `16.5×` 误差） |
| 16 | `Sawmill` 产木公式 | `placement_sandbox.py:1064` `r=3.8(44格) Tree*1.0` | `8×8-4=60` 方框 **`ceil(Wood*0.5)`** | **MISMATCH** | **P0**：单树产木 `2×` 虚高 |
| 17 | `Quarry` 采矿公式 | `placement_sandbox.py:1070` 仅 **8 正交邻**、`*2.0` | **`6×6-4=32` 方框** `ceil(S*0.5), ceil(I*0.5), Gold*10` | **MISMATCH** | **P0**：格数错 4×、权重错 4×–6.7× |
| 18 | `OilPlatform` 产出与仓库加成 | `10.0`, `+20%` | `OilGen=10`, `Round(10*1.2)=12` | **EXACT** | — |
| 19 | Market/Bank/WH 倍率 | `-20%/+30%/+20%` 混阶民房 | 同百分比（整幢去重 + `Math.Round`） | **APPROX** | 未做整数取整 |
| 20 | **光环边界与整幢包含** | `27×27` 且仅查目标左上角 | `EnhancerCellArea.Contains(cellArea)`: Market/Bank 对 `2×2` 有效锚点 **`26×26`**；`WareHouse(4×4)` 为 **`28×28`** | **MISMATCH** | **P0**：多出 **53 个虚假锚点**，仓库少 1 行 1 列 |
| 21 | `_simulate_zombie_breach` | `0.018/格` 空气蒸发 + `36` 步截断 + 墙塔公式矛盾 | Wall 400/1000HP + 塔真实 DPS、无空气蒸发 | **FABRICATED** | **P1**：空地蒸发 43%、绕山 36 步白赢 |
| 22 | **`bitten_unguarded` 感染泛洪** | 无视 `ctrl_field` 5 兵，28 步全灭民房秒杀 CC | `DeffensesLife` (CC `2500/5000`), `NHumansInside*50`, 己方驻军拦截 | **MISMATCH** | **P0**：导致 14% 假 Game Over |
| 23 | 步骤照亮奖 & 拓扑封口奖 | `B_TESLA` 照亮步奖 + 终局 `+42` 纯拓扑封口奖 | 原版无 | **FABRICATED** | **P1**：违背零类规则塑形原则 |
| 24 | `ch0..ch6` 地形/矿/油 | 两端一致 | `AiLocalGrid48Tool` | **EXACT** | — |
| 25 | `ch7 explored` | 沙盒 `r=21.5+14*prog` 无 LOS vs 实机真实 `exploredArr` | `ZXSystemMapLayers` 含 LOS | **APPROX** | 沙盒开局视野偏大 |
| 26 | `ch8..ch12` 建筑占据 | 实机错把 `1×1` 标 `2×2`、`4×4` 标 `3×3`、哨塔归类错 | `ZXGame.dxprj` | **MISMATCH** | 随 #2 根治 |
| 27 | `ch13 energy` | 沙盒穿山 vs 实机 C# 真实电网 | `ZXSystemMapLayers` | **MISMATCH** | 随 #12 根治 |
| 28 | `ch14..ch16` 光环通道 | 两端均 `27×27` | 随 #20 根治 | **MISMATCH** | — |
| 29 | **`ch17 z_heat`** | 实机叠 `z_spot` 尖锥 + 全栈 4 套不一致 BTK 权重 | `ControlServer` / `map_schema` / `live_placement` 权重差 5–11× | **MISMATCH** | **P1**：分布漂移 + 权重分裂 |
| 30 | `ch18 farm_claimed` | 沙盒排除已建楼、实机未排除，且均含泥土 | 原版无阻挡层 | **MISMATCH** | — |
| 31 | `ch19 dist_center` | 偏窗时中心略异 | 非引擎量 | **APPROX** | — |
| 32 | `ch20 legal` | 实机 `L534` 丢 `sizeW=4`；`ControlServer:6077` `1×1` SE 雾边漏探 | `Structure` 合法性 | **MISMATCH** | **P0** |
| 33 | **`ch21 preview`** | 4 采集全错 + **`B_TESLA L1089` 漏乘 `explored` 透视黑雾** + `B_WALL` 锚点/跨度(`22` vs `18`)不一致 + `B_WH` 实机硬编码 `50/22` | `TerrainSystem` | **MISMATCH** | **P0**：黑雾透视泄漏 + 分布大漂移 |
| 34 | `ch22 choke_band` | 沙盒预烘焙透雾 vs 实机仅已探 | 非引擎量 | **APPROX** | 边界差异 |
| 35 | `ch23..ch27 blueprint` | 训练 94% Oracle 蓝图 vs 零规则实机全 0 | 非引擎量 | **MISMATCH** | **P1**：零蓝图分布漂移 |
| 36 | `ch28 ctrl_field` | 沙盒按 `prog` 外扩；实机 CC 坐标 **`+0.5` 双偏移 Bug** | 射程/视野 `6/8, 5/6, 8/9` | **MISMATCH** | **P1** |
| 37 | **`ch29 watched_field`** | 实机未读 C# `visibleArr`，错算民房 `4.2c`/空哨塔 `12c`/雷达 `12c` + `+0.5` 偏移 | `CMapWatcher`: 精确 `<(WR+1)²` 含 LOS（CC `16`, 民房 `6–7`, 电塔 `8`, 哨塔 `0`, 雷达 `40`） | **MISMATCH** | **P0**：C# 已有精确真值只需导出 bit 16 |
| 38 | `ch30 pressure_field` | 沙盒人工 `lag_sector` vs 实机 Micro 交战点 | 非引擎量 | **FABRICATED** | 两端不同构 |
| 39 | `cond[0..15,29,30]` | 两端一致 | — | **EXACT** | — |
| 40 | `cond[16..28,31..33]` | `food_scarc` 相对 vs 绝对；分母含雾 vs 已探 | 非引擎量 | **APPROX** | 大人口偏移 |
| 41 | **`cond[34..41] outer_dir`** | 训练全图无雾泄漏 (`0.3..1.0`) vs 实机前 10 天全 `0.0` | `ControlServer.cs:6028` 迷雾诚实 | **MISMATCH** | **P0**：严重 Oracle 泄漏 |
| 42 | `natural_chokes.py` | NumPy `0.20` vs Torch `0.25`；`samples` 死代码 | 几何辅助 | **APPROX** | 阈值不一致 |
| 43 | `SpatialPlacementUNet` | 纯网络与 `-1e9` 掩码 | 无硬规则 | **EXACT** | — |
| 44 | `ControlServer` `AiLocalGrid48Tool` | 缺 bit 16 `watched`、`:6077` `1×1` SE 雾边跳过、BTK 不一致 | `GameBridge` + 引擎真值 | **APPROX** | 3 处确定性缺口 |

---

### 模块 4：2D 战术微操沙盒与实机桥（43 项）

| # | 机制/通道 | 模拟器/实机位置与数值 | 原版确切来源（反编译 / `ZXRules`） | 判定 | 核心偏差 |
|---:|---|---|---|---|---|
| 1 | 友军基础面板 | `micro_sandbox.py:101-106` | `vanilla_zxrules_full.json` | **EXACT** | 非老兵 100% 吻合 |
| 2 | **拔枪/收枪 (`TimeLoad`/`TimeUnload`)** | `micro_v7_sandbox.py:1994` 完全缺失 | `ZXBehaviour`: 游侠 `500/250ms`、士兵 `200/100ms`、狙击 `500/250ms`、死神 `1500/1000ms` | **MISMATCH** | **P0**：游侠每次走A少付 `0.75s` |
| 3 | 死神最小射程与近战回退 | 允许 0c 轰火箭 | `AttackCommandBasic` 近战 `20伤/1.5c` + `MinTargetDistance` | **MISMATCH** | 贴脸物理错误 |
| 4 | 老兵晋升 | 缺失，`live` 硬编码非老兵 | 游侠 `2.4×`、士兵 `2.03×`、狙击 `2.2×` DPS + `+0.5c` 射程 | **MISMATCH** | 实机中后期节拍错位 |
| 5 | Lucifer / Titan 映射 | `live_neural_micro.py:86` 并入 `u_type=3`(死神) | `Lucifer` (3.5c/10声)、`Titan` (9c/0.2s/20声) | **MISMATCH** | 当 500 噪慢炮微操 |
| 6 | 友军脱战回血 | `step-last_dmg >= 8` 连续滴灌 | `CLife`: 2.0s 无伤后每 2.0s 脉冲 `ceil(hp*reg)` | **MISMATCH** | 叠加 #23 拖长至 `3.68s` |
| 7 | 护甲与毒伤绕甲 | `phys*(1-arm)+ven*vfac` | `CLife.#=zXdArBkQ=` 仅缺 `max(1, round)` | **APPROX** | 基本精确 |
| 8 | 13 种僵尸归并 | 7 档，缺 `ZombieDressedA`(80HP/10%甲/15DPS) | `ZXRules` | **APPROX** | DressedA 被压为 45HP |
| 9 | 僵尸脱战回血 | 完全缺失 | 脱战 2s 后每 2s 回血 `8% / 4% / 0.5%` | **MISMATCH** | **P1**：放生残血实机秒回满 |
| 10 | 女妖翻墙 | 完全缺失 | `CMovable.#=zMgpsCOScDEumTw2atg==` 跃过 `<=2.8c` 墙 | **MISMATCH** | **P1**：木墙无限拦女妖 |
| 11 | 僵尸攻击距离 | `0.85..4.0` | `ActionRange + target.Radius` | **APPROX** | 对大建筑略紧 |
| 12 | AOE 衰减与弩塔射速/溅射 | v6 60% vs v7 100%；弩塔 0 溅射/2s | `ZXCommand.#=z0kRoq$m_9xs4i3ulhg==`; Ballista `r=0.3` + Load/Unload | **MISMATCH** | 溅射与周期不对齐 |
| 13 | 木刺陷阱 | `r<=2.6c`, `5*dt`, S6 `1500HP` | `Trap.OnUpdate` 单格 1×1, `5伤/1s`, `150HP` | **APPROX** | 大圆近似 |
| 14 | **僵尸攻击/咆哮噪音** | `[1,2,10,4,10,100,6,0]` 每 4 步发 1 次 | **Mutant `200/0.5s` (`400/s`)**、**Harpy `10/0.3s` (`33.3/s`)**、Venom `10`、Giant `20` | **MISMATCH** | **P1**：Mutant 低估 **7.2×**、Harpy **6×** |
| 15 | 毁灭村 (`CInfectionNest`) | `ActAware=6.0`, 单档 1000HP | 三档 `400/1500/4000`, **`ActAware=5.0`**, 受击 3× + 邻巢连锁 | **MISMATCH** | **P1**：`ActAware` 高 20%，缺连锁 |
| 16 | 僵尸视野、受击连锁与跟群 | 无 LOS、受击只醒自身 | `CEntityWatcher` 有 LOS；**受击唤醒 1c 圆内所有休眠僵尸**；238t 跟群 | **MISMATCH** | **P1**：模拟器可无痛单抽尸群 |
| 17 | **建筑感染阈值 `DeffensesLife`** | `b_hp <= 0` 才陷落（Tent 60 = 6.0s） | **`Damage >= DeffensesLife` 立即感染！** Tent **`15/60`** (1.5s)、Hunter `40/160`、Saw/Cot `50/200`、Stone `125/500`、Ballista `500/1000`、CC `2500/5000` | **MISMATCH** | **最高危 P0**：抗咬度虚高 **4.0×** + `b_tok[3]` 在 `0.75` 断裂 |
| 18 | **应急 `WallWood` 建造速率** | `40HP` 起步、`+240HP/s` (**1.5s** 满) | `CBuildable`: **`80HP` 起步、`+22.86HP/s` (14.0s 满)** | **MISMATCH** | **最高危 P0**：建墙虚快 **10.5×** |
| 19 | 建筑塌陷刷怪与警报噪音 | 固定 4 跑尸 + `+160` 声 | `NHumansInside*50` (Tent **`200`**, Cot `400`, Stone `800`) + 8 模板含慢尸 | **MISMATCH** | **P1**：木/石屋警报低估 2.5–5× |
| 20 | **建筑视野 `WatchRange`** | 民房 `4.0`；live 雷达 `12`/瞭望 `4`/哨塔 `12` | 民房/伐木/猎屋 **`6`** (~7c)、Radar **`40`**、Lookout **`24`**、Shock `8`、WatchTower **`0`** | **MISMATCH** | **P1**：民房缩水 33–43%、雷达/瞭望大错 |
| 21 | 拆除 `Destroy` 合法距 | 模拟器 `4.5c` / 实机 `4.8c` + `ua<0.05` | `HasNearEnemies`: **4.0c 含黑雾全僵尸**，不检 `ua` | **MISMATCH** | 三方口径不等 |
| 22 | `LayerActivity` 4×4 网格与右移 | `micro_v7` & `ControlServer` | `int[N>>2,N>>2]` 每 60t `>>=1` | **EXACT** | — |
| 23 | **`randomize_dt=True` 6 处步数时钟漂移** | `dt` 均值 `0.46s` 却用 `%8/%32/>=8/16/60` | 原版 30Hz 精确秒钟：`2s/8s/2s/15s/4s` | **MISMATCH** | **最高危 P0**：全时钟拉长 **`1.84×`** |
| 24 | 听觉范围形状与概率公式 | 圆形 `4W`、`240t` 公式精确 | 正方形 `[-4W,+4W]²` 步进 4 格 | **APPROX** | 缺四角 + 叠加 #23 |
| 25 | 6 主题环境倍率 | `micro_sandbox.py:315` | `vanilla_zxrules_full.json` | **EXACT** | — |
| 26 | **`sf[:, 51]` 与 `unitAcousticCoeff`** | live L4612 **未逐僵尸截断 `<=1.0`**；CS 只扫 `!isExplored`、缺 DS `1.1×`、`alphaLut[8]=6` | 单僵尸唤醒概率封顶 `<=1.0`；Doom `ActAware=5` | **MISMATCH** | **P1**：高噪单位爆炸 **5–10×** + 灰雾不齐 |
| 27 | `senseHalo.bldgApproach` | 模拟器含弩塔+远离怪 vs 实机仅民房/CC+朝向接近 | 项目批准的窄模糊感应 | **MISMATCH** | **P1**：两端触发集合不一致 |
| 28 | **指令前摇打断 (`ResetMem`)** | `GameBridge.NotifyUnitCommandExecuted:1751` 无条件 `ResetMem(true)` | 原版 `Stop`/`SetTargetPriority*` `ResetMem=false` **不打断前摇** | **MISMATCH** | **P1**：实机切优/停火被 Mod 误打断前摇 |
| 29 | `SetTargetPriorityStrongest` 与防溢出 | 人造 `e_rank`、无 `CanAvoidOverkill` | `(Power_A-Power_B)*10000+d_B-d_A` + 狙击防溢出 | **MISMATCH** | 缺原版 `Power` 与狙击分火 |
| 30 | `u_move_commit` + `18% lag_hold` | `micro_v7_sandbox.py:1739` 合成延迟 | 原版立即生效；实机源于 `TimeUnload` + 去重 | **FABRICATED** | 应用真实 `TimeLoad/Unload` 替代 |
| 31 | 弹道飞行时间 | 全部瞬发 | `ProyectileSpeed` 实体飞行 | **MISMATCH** | 缺风筝躲毒液与在途过杀 |
| 32 | 攻击与视野 LOS 遮挡 | 穿树/山/墙对射 | `opaqueMask=2u/6146u` + `IsPointVisibleFrom` | **MISMATCH** | 模拟器鼓励穿树对射 |
| 33 | 实体碰撞体积与寻路 | 无单位碰撞、3 圆障碍推离 | `CMovable` + `DXWorldGrid` | **APPROX** | 12 单位可叠点 |
| 34 | `self_feat[0..12]` | Lucifer/Titan 混并、实机 `[5..6]` 盲估 | — | **MISMATCH** | — |
| 35 | `self_feat[13..28]` 16 射线 | 障碍半径不一 + 模拟器缺木墙 + 建筑视野错 | — | **MISMATCH** | 随 #20 对齐 |
| 36 | `self_feat[29..50]` | `wave_countdown` 模拟器恒 0；绕障算法不一 | Wave UI 100% 诚实 | **APPROX** | — |
| 37 | `enemy_tokens[16, 14]` | **`ch12..13` 错位**（模拟器合成 vs 实机 `TargetEntityRef`） | `BData.TargetEntityRef` | **MISMATCH** | **P2** |
| 38 | `ally_tokens[8, 12]` | 仅 `ch3/ch11` 轻微偏差 | — | **APPROX** | — |
| 39 | `bldg_tokens[16, 8]` | **`ch3` 在 0.75 断裂**（见 #17） | — | **MISMATCH** | **P0** |
| 40 | `triage_ctx[16, 7]` & mask | 墙 CD 27.6s vs 15s；拆距三方不一；**live 漏乘 `AL 0.80×` 移速** | — | **MISMATCH** | **P1** |
| 41 | `micro_sandbox.py` 基类遗留 | 0.25s `b_under_atk`、单格噪音、0 塌陷噪音 | — | **MISMATCH** | v7 已覆盖大部分 |
| 42 | 场景人工缩放 | CC 600HP、S13 120HP 屋、S6 1500HP 刺、连续噪音倍率 | CC 5000(Def2500)、Tent 60(Def15)、离散主题 | **FABRICATED** | **P2** |
| 43 | 7 个原版表字段待转储 | `Power`/`ExtraUnitsWhenInfected`/`TerrainSpeedPercentage`/`MinTargetDistance`/`ProyectileSpeed`/`CanAvoidOverkill`/`EntityWatchInterval` | 字段/公式已反编译确认，待 `AiDumpRulesTool` 导出表行 | **UNVERIFIED** | 阶段 A 一次性补导 |

---

## 四、纯原版物理校准五阶段实施路线（零硬编码规则、零类规则塑形）

### 阶段 A：C# 真值转储与实机观测接口补齐
1. **扩展 `ControlServer.cs` `AiDumpRulesTool`**：修正科技耗时公式（`Technology` 走 `*50f` = `70s/105s/140s`），补导出全部实体的 `Entity.Size`（`CellSizeW/H`）与 7 项缺失原版字段（`Power`、`ExtraUnitsWhenInfected`、`TerrainSpeedPercentage`、`MinTargetDistance`、`ProyectileSpeed`、`CanAvoidOverkill`、`EntityWatchInterval`）至 [vanilla_zxrules_full.json](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/data/vanilla_zxrules_full.json)。
2. **修补 `ControlServer.cs` 观测缺口**：
   - `AiLocalGrid48Tool` 的 `flagsB64` 新增 `bit 16 = isWatched`（直读引擎 `visibleArr`），修复 `L6077` `1×1` SE 迷雾边跳过 Bug，统一 4 处 BTK 权重表；
   - `AiGetMicroStateTool` 的 `senseHalo` 修正 `DoomBuilding alphaLut[8] = 5.0`、补入 DS 主题 `WatchRange * 1.1`、并返回**逐僵尸截断 `<=1.0`** 的边际唤醒期望。
3. **修复 `GameBridge.NotifyUnitCommandExecuted:1751`**：按原版 `cmd.ResetMemModesAfterSelectingTarget` 门控 `_mBehavSetResetMem`，停止无条件打断 `Stop` 与 `SetTargetPriority*` 的攻击前摇。
4. 构建、跑全量 `dotnet test` 并部署。

### 阶段 B：Micro 沙盒与实机微操桥 1:1 纯物理对齐
- `micro_v7_sandbox.py` + `live_neural_micro.py`：
  1. 补齐 **`DeffensesLife` 感染阈值**（Tent `15/60`、Hunter `40/160`、Sawmill/Cottage `50/200`、Stone `125/500`、Ballista `500/1000`、CC `2500/5000`），同步将 `b_tok[3]` 统一为剩余防线血量比；
  2. 修正 **`WallWood` 起步 `80 HP` + `+22.86 HP/s`（14.0s 满）** 及落点碰撞校验；
  3. 将 **`randomize_dt=True` 下的 6 处步数计数器全部改为浮点秒级累计计时**（2.0s 噪音衰减、8.0s 听觉轮询、2.0s 回血、15.0s 墙 CD、4.0s 切优 CD、原版攻击周期发声）；
  4. 加入 **`TimeLoad`/`TimeUnload` 拔枪收枪状态机**（替换合成的 `u_move_commit` + `18% lag_hold`）、老兵面板、死神 `MinTargetDistance` 近战回退、Lucifer/Titan 面板；
  5. 修正民房 `WatchRange=6`（~7c）、Radar `40`、Lookout `24`、WatchTower `0` 及 16 射线障碍半径；
  6. 补齐僵尸精确攻击/咆哮噪音（Mutant `200/0.5s`、Harpy `10/0.3s`、Venom `10`、Giant `20`）、建筑塌陷 `NHumansInside*50`、僵尸 2s 脱战回血、受击 1c 连锁唤醒、女妖 `<=2.8c` 跳墙、真实 `e_target_id`、`Destroy` 4.0c（含黑雾）及实机 `triage_ctx[6]` 补乘 `AL 0.80×` 移速；移除 CC `600HP`/外屋 `120HP` 等人工缩放。

### 阶段 C：Placement 沙盒与实机选址桥 1:1 纯物理对齐
- `placement_sandbox.py` + `placement_dataset.py` + `live_placement_controller.py` + `natural_chokes.py`：
  1. 严格按 `ZXGame.dxprj` 修复 **7 类建筑 `CellSize`**（`1×1` 猎/渔/特斯拉、`4×4` 三工坊/仓库、`3×3` 发电厂），修复 `live_placement_controller.py:534` `probe_sz in (1,2,3,4,5)`，补齐 `IgnoreBuildingsMargin`（Tesla/Oil）与精确 `SameBuildingMargin`（Tesla=5, WH=16, Shock=5）；
  2. 1:1 复现 `TerrainSystem` 全部 5 类采集公式与方形 `ActivityArea` 资源交集重叠锁（含矿场！），移除 `farm_claimed` 伪碰撞锁，用 8 正交邻核与精确油坑重合替代；
  3. 电网改为整数中心 `<11/<9` + `Sea/Mountain/Wood` 清零 + 4 邻连通；修复 `B_TESLA ch21` 漏乘 `explored` 黑雾透视；
  4. 修复 `Market/Bank` `26×26` 整幢包含光环与 `WareHouse` `4×4 → 28×28` 光环；
  5. 对齐 `ch29 watched`（直读 C# `bit 16` + 沙盒精确 `WatchRange`）、`cond[34:42] outer_dir` 迷雾诚实、`ch17 z_heat` 统一 BTK 与形态、`ch21 B_WALL`（4 连通防斜墙 + 统一锚点/跨度）、`live` `cc_local_yx` `+0.5` 双偏移 Bug 与 `natural_chokes.py` `0.20/0.25` 阈值；
  6. 替换捏造的 `_simulate_zombie_breach`（移除 `0.018/格` 蒸发与 36 步截断）与 `bitten_unguarded`（计入己方驻军拦截与真实 `DeffensesLife`/CC 2500 DefHP），删除 `B_TESLA` 照亮步奖与 `+42` 纯拓扑封口奖，并对齐零蓝图分布。

### 阶段 D：Macro 经济与空间战斗 1:1 纯物理对齐
- `spatial_preprocess.py` + `surrogate_env.py` + `spatial_zombie_sim.py` + `vanilla_zxrules.py` + `run_live_ai_match.py`：
  1. **彻底废除全部手工标量上限**（`hf_reg_max`、`home_plot_cap`、`home_saw_lim`、`reg_power_cov`、`eff_mill_cap`、`plaza_res_plots`）：在 `.tabmap.bin` 离线预处理中用精确原版 `<11/<9` + 4 邻阻断电网与 `SysTerrainResources` 卷积核（含主题系数与渔屋）直接预计算每区域在 `0/1/2` 特斯拉下的真实可放格数与降序 Top-K 产值表（并修复 `spatial_preprocess.py:488` `+44%` CC 面积误差）；
  2. 修正 **`TECH_RESEARCH_HOURS = 20.0`（奇观 `40.0`）** 及 3 工坊独立队列 `ws_busy[3]`（同工坊串行、跨工坊 3 并行），拆分 `TechStoneWall` 与 `TechShockingTower`；
  3. 补齐**食物建筑人口**（`+2/+12/+24`）、**冻土 `AL` 整数取整电力**、**仓库零前置 + `+20%` 食物增产**、**市场/银行 3 座上限 + `Round(Food*0.8)`/`Round(Gold*1.3)` 区域生效**、**发电厂 `WoodProduction >= 10` 前置**；移除捏造的 `brownout_mul` 采集降产与负石油逃兵，按原版还原负电 4 炮塔降序停机、负金币 `-10000`+宽限+升序驱散、负食物双倍军费；
  4. **替换捏造的市长系统**：加载 `vanilla_zxrules_full.json` 真实 126 名市长池，按原版每档随机抽 **1 男（左）+ 1 女（右）**，并将左右候选真实效果向量编码进观测（实机同步）；
  5. **修复波次与战斗**：按 `CoopBalanceManager.cs` 按事件类型精确乘倍率（根治 `preset_mul` `1.79×–2.50×` 倒挂）；将四边 `Roaming` 拆为沿 70% 边界散刷的独立微粒子并修低人口周期；清零 W1–4 伪造多翼包夹与 40% `DressedA`，W1–9 预警改 `8h`；引入新兵/老兵分离 `vet_frac[4]`（删机枪 AOE）；对齐精确武器噪音（Thanatos `773.5`、Mutant `1154`）与 `ZXEntity` 无门槛听觉方程；修复女妖跳石墙、末日村（0% Harpy、D20/5d、2/4/6 Pickables）、木瞭望塔（`+2` 射程 `0% DPS`）及 `run_live_ai_match.py`（`MillIron=60`、金矿、0h 暂停 CD）。

### 阶段 E：离线单测回归 + 三模型纯结果重训 + 5 图零规则实机盲测
- 先补全所有物理公式的单元测试与 `audit_vanilla_ledger.py` 全量断言（0 偏差），随后利用本地 RTX 4070 SUPER + Colab T4 并行重训 Micro / Placement / Macro（+ Stage B Fused），最终在闲置硬件上跑 5 图纯零规则实机盲测对照 `live_run180`（`10.30d / 128.8 pk`）。

---

## 五、独立技术复审意见与修订补充（`PASS_WITH_CORRECTIONS`）

由新建独立复审子代理对本文 158 项机制与五阶段方案执行字节码交叉复核，确认全部核心失真根因 100% 属实，并补充以下 **8 项必避坑修正**（已全部并入阶段 A–E 执行）：

1. **科技耗时按 `BuildingTimeFactor` 查表**：35 项生存科技中 28 项为 `1.0 (20.0h)`、**`TechTheInn` 为 `1.5 (30.0h)`**、6 项奇观为 `2.0 (40.0h)`；并删除 `ControlServer.cs` 死项 `ZX.Commands.TechLucifer`（`Lucifer` 无科技前置）。
2. **`4×4` 建筑三处联动必防错位与崩溃**：`placement_sandbox.py` 补 `_make_footprint_kernel(size=4)` 与 `bounds_mask[4]`；`live_placement_controller.py` **同时修 `L153`（`cur_sz in (1,2,3,4,5)`）与 `L534`（`probe_sz in (1,2,3,4,5)`）** 防 `(-1,-1)` 偏移；并将 `LookoutTower`/`RadarTower`/`WatchTowerWood`/`WatchTowerStone` 同归 `1×1`。
3. **`GameBridge.NotifyUnitCommandExecuted` 确定性确认**：`ResetMemModesAfterSelectingTarget` 为确定性公共虚属性（仅 `Stop`/`Hold`/`Chase`/`SetTargetPriorityCommand` 返回 `false`），按其门控完全保持联机锁步确定性；同时对 `SetTargetPriority*` 跳过 `L1762-1780` 额外早醒 tick。
4. **`AiDumpRulesTool` 与 `AiLiveObsTool` 补导**：`mProps` 补 `"Gender"`（126 市长 1 男 1 女抽样必需）；`entProps` 补 `Power`/`ExperienceNeededToVeteran`/`NHumansInside`/`CanAvoidOverkill`/`TerrainSpeedPercentage`/`ExtraUnitsWhenInfected` + `cellSize`；`cmdProps` 补 `MinTargetDistance`/`ProyectileSpeed`；`AiLiveObsTool` 新增 `veteranUnitIds`、`theme`、`senseHalo.unitAcousticExpectedWakes`（逐僵尸截断 `<=1.0`，保持 `<=26c` 模糊边界）。
5. **光环与采集细节**：`WareHouse (4×4)` `28×28` 光环对 `1×1` 猎/渔屋有效锚点 `28×28`，对 `2×2` 农/林/矿/油有效锚点 **`27×27`**；去除 `farm_claimed` 阻挡同时，采集计算须遵循 `SysTerrainResources` 跳过已有建筑占格；老兵狙击手射程为 `8.0 (+0.0c)`。
6. **`preset_mul` 1P 误乘与 `BalancedPlus Final` 低估**：239 张图里 40 张 `1P` 图 `meta[:,4]=1.0` 被误乘 `1.22×`，且 `2P BalancedPlus Final` 真实为 `2.10×`（原 `1.55×` 低估 `-26%`），须严格按 `CoopBalanceManager.cs` 结合 `player_count`/`game_mode`/`preset`/事件类型精确分乘。
7. **遗漏隐藏塑形与失真同步清除**：
   - 根治 `surrogate_env.py:1149-1169` 的 `pure_raw`（删除 `pure_army_g * 0.12` 与忽略维护费的 `gross_inc_8h` 扭曲）；
   - 同步修复第二处女妖石墙免疫 `surrogate_env.py:5982`、残余 `L6006/L6064/L2390` 经验规则，以及 `spatial_zombie_sim.py:324-330` 删真实近主城野怪与 `L383` 假物资箱；
   - 清理 `placement_sandbox.py` 隐藏的 `res_unlock_bon`、`w_tree/w_ore` 规则预览、中局 `+6*dir_sealed_frac`、`tight_vo_m` 假热力环，并将 `train_v9_fused_pipeline.py` 的 `bp_shaping_end` 默认清零；
   - 清理 `micro_v7_sandbox.py:2177` 步级距离塑形、`L1625` 非原版 `8.0c/3.2c` mask，并将塌陷噪音/刷怪覆盖到全部可感染建筑。
8. **三模型一次性升维与防开图铁律**：Micro `52→55`（`Lucifer/Titan + is_veteran`）、Placement `16→18`（`Fisherman/PowerPlant`, `COND_DIM 42→44` 索引常量化、零蓝图）、Macro `68→88`（左右市长 16 维 + `vet_frac[4]`）；`.tabmap.bin` 2D 预计算表严格仅作内部物理真值，绝不泄入未探观测。

---

## 六、2027-01-01 夜间纯原版三模型推进与 5 图零规则实机验收

> **约束核验**：全程严格遵守零硬编码运行时规则（`TAB_DERULE_PLACEMENT=1`、`TAB_DERULE_MACRO=1`）、零经验标量上限、零类规则步级奖励塑形，且与隔壁同步确定性修复会话严格分域（仅改动 `ai_trainer/**`，不修改任何 C# 源码或执行 `install_mod.ps1`）。

### 6.1 模拟器纯物理修补与回归门禁
1. **`surrogate_env.py` `t2d` 特斯拉-木材前置与几何饱和对齐**（[surrogate_env.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/surrogate_env.py)）：
   - 修复 `_region_2d_caps_and_yields()` 在 `t2d is not None` 时忽略 `home_wood_needs_tesla` / `home_stone_needs_tesla` / `home_iron_needs_tesla` 的漏洞（此前导致 `wood_tesla_aug_prob` 实际失效、无木图 93.8% 软锁），并使 `g[:, 54..56]` 与 [run_live_ai_match.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/run_live_ai_match.py) 的 `| no_*_spot` 1:1 对齐；
   - 在 `dynamic_trunc_bootstrap=True` 路径补齐纯 2D 几何饱和约束 `eff_tesla_cov < 0.95 & reg_tesla_cnt < 3`（对齐实机 `reg_eng < 0.95` 与 `t2d` 0..3 阶梯表），根治训练期无限刷幽灵特斯拉。
2. **Micro & Placement 沙盒纯物理补充**：
   - [micro_v7_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_v7_sandbox.py) 补入高密尸毯场景 `S11/S12`；
   - [placement_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/placement_sandbox.py) 补齐 Day-0 聚拢 5 兵初始站位与精确原版 `z_near_7`（7 格近尸视野）。
3. **实机遥测增强与跨会话 P0 C# 回归协查**：
   - [run_live_ai_match.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/run_live_ai_match.py) 新增 `wood_8h`、`stone_8h`、`n_saw`、`n_tes` 日志与 timeline 遥测（零行为改动）；
   - 借此在 `live_run185/186` 中捕获隔壁会话 `6985bffc` 引入的 P0 回归（`GameBridge.StartSurvivalAsync` 重置 `_realEnergyGrid=null`，导致首座特斯拉完工后重建全零电网、木/石建筑永久停产但面板产量仍为正）。通知隔壁会话并在 `commit a03edc7` 修复部署后，经 `live_run187–189` 全部 15 场对局验证（最高 10 座特斯拉、`w8=29` 零停产）。
4. **离线回归门禁全绿**：
   - `pytest` 四套全量单测（含新增回归用例 [test_spatial_zombie_sim.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tests/test_spatial_zombie_sim.py) `test_v48e_t2d_home_wood_needs_tesla_gates_sawmill_until_tesla_built`）：**`80 passed, 0 failed`**；
   - [audit_vanilla_ledger.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/audit_vanilla_ledger.py)：**`golden_max_err=0, table_mismatches=0`**。

### 6.2 新训练与融合交付模型（纯原版、零蓝图、零硬规则）
- **Micro v11c**（[tab_exp_micro_v11c_vanilla_dense.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_exp_micro_v11c_vanilla_dense.onnx)，`3.34 MB`）：`comp=104.0*`, `wr=0.826`, `farRet=16/16`, `S11=0.967`。
- **Placement v46b**（[tab_prod_placement_v46b_vanilla_pure.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_prod_placement_v46b_vanilla_pure.onnx)，`0.59 MB`）：`PPO 30/120`, `ret=82.80*`, `pop=102.6`, `dual=50.8%`, `exp=1.14 (-23.5% vs Init 1.49)`。
- **Macro v48e / v48f / v48g / v48h**（本地 4070S + Colab T4/L4 并行训练，均已导出独立与 Stage B 融合 ONNX，不覆盖默认别名）：
  - **v48g**（[tab_teammate_fused_v48g_v46b_pure.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v48g_v46b_pure.onnx)，`4.38 MB`）：`t2d` + `tesla_geo_ok` 双修 + `--macro-ent 0.0`，`S1 test wr=54.7%, D10 col=176.6, peak=329.1, army=23.0, wave_clean=73.5%`，且 Day 0 保持 `P(Hs)=34.4%, P(Tes)=3.3%`（无乱拍电塔）。
  - **v48h**（[tab_teammate_fused_v48h_v46b_pure.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v48h_v46b_pure.onnx)，`4.38 MB`，Colab L4）：**验证集历史新高 `comp=0.3885`**（`S1 wr=0.71, col=488, rax=2.20, sl=0.8%`）；留出全图 `full_solo_test` 相对 `v48d` 基线实现 **`mean_vanilla_score 1604 → 3214 (+100.4%)`、`peak_colonists 165 → 469 (+184%)`、`sr 0.279 → 0.385 (+38%)`、`barracks 0.09 → 1.61 (18×)`、`army 5.7 → 23.3 (4.1×)`**。

### 6.3 5 图 TRUE ZERO-RULE 实机盲测演进（`VO19 900%`, `DS22/FA21/BR16/BR17 800%`）

| 批次 | 模型组合（Macro × Place × Micro） | 游戏版本 | 均值存活 | 均值峰值人口 | 均值峰值游侠 | 关键实机表现与诊断 |
|---|---|---|---:|---:|---:|---|
| `run180` | `v45full × v46 × v10f` | 修复前基线 | `10.29d` | `128.8` | `17.4` | 昨夜基线（`BR17` 0 电塔 0 伐木场木软锁） |
| `run183` | `v45full × v46 × v11c` | 修复前基线 | **`11.94d`** | `88.4` | `6.0` | **均值存活历史新高**（`FA21 19.42d, DS22 15.17d, BR17 11.88d`），4/5 图 0 电塔 |
| `run184` | `v48d × v46b × v11c` | `6985bffc` | `7.67d` | `87.6` | `5.2` | `t2d` 修复前（`VO19 8.12d, BR17 12.08d`） |
| `run185` | `v48f × v46b × v11c` | `6985bffc`* | `9.24d` | `71.2` | `4.0` | **`VO19 900%` 新高 `11.58d`**（W1 前零漏怪）；触发 `6985bffc` 产木冻结 |
| `run186` | `v48g × v46b × v11c` | `6985bffc`* | `9.88d` | `81.6` | `5.8` | **`BR17` 新高 `19.50d`**（击退 W1）；靠遥测定位 `6985bffc` 电网冻结根因 |
| `run187` | `v48g × v46b × v11c` | **`a03edc7`** | `7.38d` | `124.4` | `12.6` | **修复验证**：5/5 图建伐木场、0 冻结；**`BR17 236 Col / 32 R`**, **`VO19 8.92d / 132 Col / 16 R`** |
| `run188` | `v48h × v46b × v11c` | **`a03edc7`** | `7.69d` | **`153.6`** | `6.8` | **纯零规则经济历史新高**：5/5 图 `saw=2..3, w8=12..29` 零软锁；**`BR17 294 Col (2 阶市长)`**, **`BR16 190 Col`**, **`FA21 148 Col`** |
| `run189` | `v48g × v46b × v10f` | **`a03edc7`** | `10.00d` | `126.8` | `15.4` | **控制变量 Micro A/B（对比 `run187` +2.62d / +35.5%）**：**`BR16` 新高 `13.42d / 208 Col / 37 R (2 兵营)`**、**`DS22 11.67d / 126 Col / 18 R`**、**`BR17 11.83d`**，全程 `em_walls=0` |

*\* `run185/186` 运行于存在电网冻结缺陷的 `6985bffc`，`run187–189` 运行于已修复的 `a03edc7`。*

### 6.4 明确暴露的下一优先级瓶颈与后续路线
1. **外扩电塔后 `HunterCottage` 暴露在无驻军侧（`run187/188` 9/10 次首破均发生于 `r_cc = 14.6..20.0c`）**：
   - `v48g/v48h` 成功打通了特斯拉扩电 → 多伐木场 → 经济起飞（峰值人口从 `88` 跃升至 `153.6`，单图达 `294`），但早期仅 4–7 兵分守四向时，Placement 将外扩猎屋落在无单位驻守的新通电外圈（`ch28` 低区），容易在 D5–D8 被单只慢尸/跑尸啃穿。
   - **对照实验结论（`run187` vs `run189`）**：外扩提速后，主动清边型 `Micro v10f` 比保守守家型 `Micro v11c` 均值多活 **`+2.62d`**（`BR16 5.08d→13.42d`、`DS22 5.08d→11.67d`），而 `v11c` 仅在保守不开电塔的 `v45full`（`run183`）下表现最优。
2. **下一轮纯物理推进重点（零规则）**：
   - **Placement 沙盒外圈驻军风险真实化**：在 `placement_sandbox.py` 中对 `prog < 0.25` 时落在外圈特斯拉供电区（`r=14..22c`）且远离己方驻军侧的 `B_HUNTER`/`B_SAWMILL` 按真实原版慢尸接近物理结算感染风险，让 `SpatialPlacementUNet` 原生学会沿有兵清线的方向外放建筑；
   - **Micro 与外扩 Macro 联调**：用 `v48h × v46b × v10f` 补测对照，并在 `micro_v7_sandbox.py` 中结合已推进的纯原版物理校准（阶段 B：`DeffensesLife`、`TimeLoad/TimeUnload`、秒级计时器）训练兼具“主动清外圈 + 防守零失误”的下一代微操策略。


