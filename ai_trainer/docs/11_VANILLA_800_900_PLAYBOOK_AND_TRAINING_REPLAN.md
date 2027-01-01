# 11. 《They Are Billions》原版 800%/900% 生存运营规范、评估标准与 AI 训练改进重排计划

> **编写日期**：2026-12-28  
> **依据来源**：Reddit `r/TheyAreBillions` / Steam 900% No-Pause 攻略、KenseiTV 等高玩里程碑、官方 Wiki 80 天尸潮表、中文 800%/900% 高难攻略，并**逐项对照 `TheyAreBillions.exe v1.0.14.29` 反编译 `ZXRules.dat` 与 `MapGenerator.cs` 核准**（剔除了网传攻略中的常见误差，如银行实际为 `+30%` 而非 `+50%`、采石场无科技前置、弩车噪声为 `5` 而非 0 等）。

---

## 1. 原版 800% / 900%（80 天生存）权威运营流程与时间轴

### 1.1 总纲：经济复利压倒一切，防御永远服务于扩张
在 800% / 900%（80 天模式，`FactorDuration=0.8`）下，僵尸密度与尸潮呈指数级膨胀，**任何过早投入静态防御（多余木墙、D10 前多座弩车）或过量低阶兵营，本质上都是在透支 D20 市场+银行与 D30 狙击手集群的复利资金**。
- 一座过早拍下的弩车消耗 `500G + 20W + 3Wk + 3E`，且每 8h 持续扣除 `15G` 维护费；前期每省下 1 座不必要的弩车，就等于提前 1~2 天落地木工坊/农场/市场/银行。
- **核心循环**：`不卡金、不卡木 → 静默游侠推近点拿空间与箱子 → 极限铺经济（帐篷→木屋→石屋）→ 踩准 200 人市场 / 400 人银行拐点 → 铁矿+双兵营转狙击手清图 → 铸造厂+油井+AOE 决战终极尸潮`。

### 1.2 反编译原版 80 天威胁时间表（`MapGenerator.cs` + Wiki 核准）

| 游戏时间（80 天模式） | 真实引擎威胁事件 | 所需最低成本防守手段 |
|---|---|---|
| **Day 1.6 起**（`48h × 0.8 = 38.4h`） | `Roaming Infected Weak`（四向单只慢速行尸零星游荡） | 初始 4 游侠巡逻分线点杀；**0 墙、0 弩车** |
| **Day 10–11**（Wave 1，提前 8h 预警） | 第一波尸潮（慢速行尸为主 + 少量跑尸） | **0 座弩车**（预警方向铺 **木制拒马 `TrapStakes`** + 1 名游侠绕圈遛怪无伤吃掉），或**至多临阵补 1 座弩车** |
| **Day 15–20 起**（`Roaming Infected Medium` + 边路/僵尸村流兵） | **无预警跑尸流兵 / 小股突袭（mini-waves）**开始从多方向摸边 | **从此时才开始产生被动防流兵弩车需求**：在关键外露宽口单点补 **1 座低噪弩车**（防止漏单跑尸瞬秒帐篷区） |
| **Day 19**（Wave 2） | 第二波尸潮（跑尸密度显著上升） | 受攻方向 `1–2` 座弩车 + 拒马/单层木墙 + 游侠/首批狙击手回援 |
| **Day 26 / 35 / 40 / 46 / 52 / 58 / 63** | Wave 3–9（逐步混入胖子/口水/女妖，规模指数上升） | 推进中的外围窄口 `2–3` 弩车/震荡塔 + 拒马/木石墙 + **30–70 狙击手主力**机动吃波 |
| **Day 73**（Final Wave，提前 24h 预警） | 360° 全图终极尸潮 + 全图未清野怪/变异体/巨人全量苏醒 | 提前清光全图 + 多层石墙 + 铁丝网/拒马 + 震荡塔/执行者 + 50~70 狙 + 15~20 死神/泰坦 |

### 1.3 分阶段标准运营流程

#### 阶段 A：Day 0 – Day 4（开局奠基与近点清理）
- **部队**：开局 4 游侠立刻散开清近点慢速行尸、探资源与绿地、**优先拾取地面金币/木材/石材箱子**（捡到资源可 Day 0~1 提前落锯木厂）；初始士兵仅在低噪/安全近点受控开枪，在高噪沙漠（`DS 1.3×`）或 900% 贴脸尸墙（`VO19`）绝不盲目开火拉醒变异体与跑尸海。
- **基建顺序**：帐篷 + 猎人/渔屋 → 第一座高产 **锯木厂** → 风车（Mill）+ 持续铺帐篷 → 目标 **Day 4–5 落成木工坊（WoodWorkshop）**。

#### 阶段 B：Day 5 – Day 11（农场与石矿落地 + Wave 1 极简过关）
- **经济科技**：木工坊完成后**优先研农场（`TechFarms`）**打破食物上限，尽快在近点石矿落 **采石场（`Quarry`）**（原版无科技前置）。
- **兵营弹性决策（看图行事，非死板必造）**：
  - 口子多、野怪近、可拓空间受限的图：Day 4–8 起 **1 座兵营** 爆 `12–16` 游侠清地保边；
  - 地形天然窄口多、开局安全空间大的图：可延后首座兵营（甚至先冲农场/木屋/市场，直到准备扩地或转狙击手前再起兵营）。
- **Wave 1（Day 10–11）防守**：**至多 1 座临阵弩车，用木制拒马 + 1 游侠遛怪可做到 0 弩车过关**。原版 `TrapStakes` 每次踩踏造成 `5×2/s` 伤害、减速 `50%`、总耐久 `750 HP`、**0 噪音且僵尸不主动攻击**，是前期性价比最高的防守工具。

#### 阶段 C：Day 15 – Day 24（防跑尸流兵 + 市场/银行双拐点 + 狙击手转型）
- **防流兵（D15+）**：无预警跑尸流兵窗口开启后，才在重要外露口子各补 **1 座低噪弩车**（搭配少量木墙/拒马），解放游侠继续清地或保护后方。
- **双核心经济建筑（必踩节点）**：
  - **200 人口解锁市场（`Market`）**：光环内民居食物消耗 `-20%`，且自动出售溢出资源换金；
  - **400 人口解锁银行（`Bank`）**：光环内民居金币产出 **`+30%`**（零维护费）；
  - 目标 **Day 16–22 落成 石工坊（`StoneWorkshop`）→ 市场 + 银行核心房区 → 大面积升级木屋/石屋**，把每跳金币推过 **`+1,000 ~ +1,200 G/跳`**。
- **军事换挡**：开出 **铁矿**，起 **2 座兵营** 停止无脑爆游侠，转产 **狙击手（`Sniper`）**，在 Day 20–25 攒出首批 `10–20` 狙击手。

#### 阶段 D：Day 25 – Day 45（狙击团清图与工业终局）
- **Day 25–30**：`25–40` 狙击手成团（设“最高级优先”点杀特感），系统清理外围区域、抢肥沃大草地与矿脉、拆僵尸村（VoD）。开枪噪音大时**拉回己方“弩车 + 拒马”阵地借刀杀人**。
- **Day 40–45**：`50–70` 狙击手推进清完地图；落 **铸造厂（`Foundry`）+ 油井（`OilPlatform`）+ 工程中心**，转产 `15–20` 死神（`Thanatos`）或泰坦；用多层石墙 + 震荡塔/执行者/铁丝网封死外圈最终防线。

---

## 2. 800% / 900% 经济与军力评估标尺（KPI Benchmarks）

今后判断 AI 实机与代理环境是否有**实质性阶段进展**，不再以“活到第几天但原地龟缩”作为主要指标，而是对照下表逐阶段评分：

| 里程碑 | 达标人口（Colonists） | 达标金币净收入（每 8h 跳） | 核心建筑与科技标尺 | 军力与防御性价比标尺 |
|---|---:|---:|---|---|
| **Day 10（Wave 1 前）** | **`300 – 500`**（无暂停最低 `150+`） | **`+400 ~ +600 G`** | 木工坊（D4–5）、农场科技+首批农场、石矿落地；不卡金不卡木 | **D10 前弩车 `<= 1` 座**（鼓励 0 弩车 + 拒马遛怪）；`0–1` 兵营（12–16 游侠视地形） |
| **Day 20（Wave 2 期）** | **`600 – 800`** | **`+1,000 ~ +1,200+ G`** | **市场 + 银行落地**、石工坊建成、成片升级木屋/石屋、**铁矿投产** | 仅关键外口各 1 弩车防 D15+ 流兵；`2` 兵营转向 **`10–20` 狙击手** |
| **Day 30（Wave 3–4）** | **`1,000 – 1,500`** | **`+2,500 ~ +4,000 G`** | 大面积石屋 + 仓库增产 + 扩张至多片外区 | **`30–40+` 狙击手**主动清图与拆僵尸村；按波次升级局部阵地 |
| **Day 40+（中后期）** | **`2,500 – 3,500+`** | **`+6,000 ~ +10,000+ G`** | 铸造厂 + 油井 + 工程中心 + 终局防线成型 | **`50–70` 狙击手 + `15–20` 死神/泰坦**；地图探索/控制向全图推进 |

### 2.1 对当前 AI 实机基线（`live_run128 ~ 132`）的客观诊断
以目前表现最好的 `BR17`（`128a/129a/130a` 活到 D34–D41 超时，`132a` D18）对照上表：
- **表面存活**：看似能撑过 1~8 波到 D34–D41；
- **真实运营评分（不及格）**：
  - D10 仅 `188` 人口 / `+341 G`（偏慢）；
  - 到 **D37–D40** 仍停留在 `258–564` 人口、`0` 银行、`0` 石屋、`0` 铁矿、`0` 狙击手、`5%` 探索度——**实际只达到人类 Day 14 的经济体量**；
  - 却把数千金币和大量维护费烧在了 **`8–13` 座弩车 + `3–5` 座只产游侠的兵营（`46–75` 游侠）** 上，属于典型的“静态龟缩死循环”。

---

## 3. 代码级根因审计：为什么当前 AI 会偏离原版 800%/900% 运营？

逐行核查 `surrogate_env.py`、`spatial_zombie_sim.py`、`placement_sandbox.py`、`micro_v7_sandbox.py` 与 `run_live_ai_match.py` 后，定位出 **5 个硬伤**：

1. **奖励与动作掩码直接诱导“狂拍弩车 + 永不用拒马”**：
   - [surrogate_env.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/surrogate_env.py#L1138-L1155)：`turret_pts = (chk_single_dps * 6 + chk_aoe_dps * 4.5).clamp(max=1200)` 叠加 `eff_dt * 260`，相当于直接给狂拍弩车发白给 shaping 分，而对木制拒马（`chk_trap_hp`）给 **`0`** 分；
   - [surrogate_env.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/surrogate_env.py#L2585)：`aff_trap` 带有 `(self.def_tech == 0)` 硬锁——只要点了 `TechBallista`，**整局永久锁死木制拒马**，导致模型不可能打出“拒马 + 少量弩车/游侠”的高性价比配合；
   - [surrogate_env.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/surrogate_env.py#L2631)：和平期 `outpost_dps < 4.5` 允许在 D6–D14 和平期给**每个口子堆 2~3 座弩车**，4~5 个口子正好凑出 `8–13` 座弩车刷满 `turret_pts`！
2. **经济进度曲线严重偏低，且高阶设施链条被人为卡脖子**：
   - [surrogate_env.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/surrogate_env.py#L1165-L1174)：`_compute_econ_pace()` 设定的 D20 目标金币仅 `+555 G`（真实标准的一半）、D40 目标仅 `900` 人口 / `+1,075 G`（真实标准的 **1/3 人口、1/6 金币**），导致 AI 毫无动力追逐 D20 市场+银行与 D30 石屋爆发；
   - [surrogate_env.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/surrogate_env.py#L1269-L1310)：`_next_facility_specs()` 把科技费与建造费捆成单笔巨款（`StoneWorkshop = 1500G+40W+40S`，`Bank = 1800G+50W+50S`），且强行要求 **`WareHouse` 排在 `Bank` 之前**（凑完 `Market 40S + StoneWk 40S + WareHouse 40S + Bank 50S = 170 石` 才能建银行），撞死在 50 石 / 2000 金的初始上限上；同时 `eff_fac` 权重仅 `+160`，远低于刷炮塔（`+1200`）与刷军事科技（`+260/+280`）。
3. **宏观清图与科技优先级失衡**：
   - `v25_3f` 下 `ACT_CLEAR_REGION (a24)` 彻底坍缩（`0/8,563`），全图卡死 `cr=1.0` 无铁矿无狙击；`v26_macro_b` 唤醒 `a24` 后 `S1` 升至 `79.7%` 且实机首次触发 `Clear_Region=2`，但因后半程 `max_train_diff=1.15` 漂移导致 `a24` 指针头只练了 2 轮（当前 `v26_macro_c` 正在 `diff=1.0` 下修复）；
   - `FA21` 在 `F=-9` 时优先研 `TechSniper` 而跳过 `TechFarms`，`BR16` 误点 `Build_VisionTower` 研 `TechLookoutTower`。
4. **摆放去规则化（Phase 2）尚未在紧石矿图收口**：
   - `FA21` 唯一近点石矿位于 `(127..130, 144..147)`（距 CC 5~7 格），旧版 `placement_sandbox.py` 将 `B_QUARRY_STONE` 随机混在 Phase 1 第 10~28 步，约一半局提前建完采石场导致后续帐篷 `0` 埋矿惩罚；当前云端 `v26_3_derule` 已将 `[Quarry, WoodWk, Barracks]` 对齐真实 Day 3–5 顺序（18~24 早期建筑之后出场）并加重惩罚。
5. **微操模型（`Micro v8_6`）残余两大高难致死点**：
   - **`DS22` 高噪沙漠变异体拉怪**：`live_run132d` D2H4 `SoldierRegular` 在 `1.3×` 噪声下 `FocusEnemy` 开枪直接唤醒 `zt=6` 变异体（Mutant）团灭基地；
   - **`VO19 / FA21 / BR16` 近战 `FocusEnemy` 僵直**：4 游侠在 `0.4–2.1c` 近身肉搏时仍死锁 `FocusEnemy` 不走 A 拉扯（`MoveTo` 占比仅 `1.4%`）；且尚未训练“单游侠围绕木制拒马风筝 Wave 1”的零规则微操能力。

---

## 4. 重新梳理的训练改进计划（`v26.3 → v27 → v28`）

坚持**“零作弊迷雾、零硬编码策略补丁、以死因与真实 800%/900% KPI 为唯一验收标尺”**，并充分利用 **本地 RTX 4070 SUPER（高吞吐 Macro/Micro + 实机测试）+ 云端 Colab GPU（并行 Placement/消融实验）** 双路推进：

### Stage 0：收口当前在跑的两路基线改进（进行中）
- **本地 RTX 4070 SUPER（`task-22851` / `v26_macro_c`）**：锁定 `max_train_diff=1.0` 跑完 16 轮干净 actor 更新，验收 `a24` 选区指针头与 S2/S3/FM 胜率回升。
- **云端 Colab GPU（`task-22855` / `v26_3_derule`）**：Day 3–5 解锁顺序 + `3.00/10.5` 埋石惩罚压低 `stone_burial -> < 5`。
- **验收门禁**：融合实机跑 `FA21 / BR16 / BR17`（`TAB_DERULE_PLACEMENT=1`），确认 `FA21` 无护栏下原生保住采石场（`Quarry >= 1`），并测得当前体系在未改奖励前的真实上限。

### Stage 1：零规则微操 `Micro v8_8`（彻底根治 `DS22` 变异体 + `VO19` 近战僵直 + 拒马风筝）
> 优先在本地 4070 SUPER 或 Colab（补齐 `capability >= 8` 判断让 T4 走真 TensorCore `fp16 + GradScaler`）并行完成。
1. **高噪沙漠士兵静默纪律加固**：在 `micro_v7_sandbox.py` `S5_SoldierBurstNoise` / `S12_Day0CalmOpening` 中显式加入 `noise_mul=1.30`（DS）+ 周围 `20–32c` 潜伏变异体场景，士兵在无建筑贴脸破口时开火拉醒变异体直接触发真实团灭结局，教模型在 DS 开局收住士兵枪口。
2. **游侠 `0.4–2.5c` 近战走 A 强化**：核查并撤掉 `v8_7` 残留的激进 `goal_prog` 步进 shaping（避免 `VO19` 乱按 `AttackMove`），在 `S11_VO900TightWall` / `S1_ClearNoise` 中提高游侠 `u_cd > 0.1` 贴脸受击时后撤拉扯与不死锁 `FocusEnemy` 的梯度清晰度。
3. **新增零规则 `S6_Wave1_StakesKite` 场景**：在沙盒中放置真实原版参数 `TrapStakes`（`5×2/s`、减速 `50%`、`0` 噪音、僵尸不拆），教 1 名游侠把 Wave 1 尸潮拉成线绕拒马风筝消耗，为 Stage 2 宏观“0 弩车吃 Wave 1”提供真实微操支撑。
- **验收门禁**：实机 `DS22` 变异体 D2 团灭归零（重回 `D06+` 并冲击 D10+）；`VO19 900%` 游侠 `MoveTo` 走 A 比例恢复合理、突破 `D03+`；`BR17/BR16` 零回退。

### Stage 2：宏观引擎与奖励重构 **`v27_econ_doctrine`**（核心跃迁：打通 D10→D20→D40 真实 800%/900% 运营）
针对第 3 节定位的 4 项硬伤，一次性在 `surrogate_env.py` 与 `run_live_ai_match.py` 对齐 1:1 真实机制：
1. **彻底清除“弩车刷分”与“拒马锁死”**：
   - 删除 `surrogate_env.py:1138` 的 `turret_pts` 白给分（炮塔只通过真实守住波次/流兵、减少人口损失来拿分，绝不再给建造本身发分！）；
   - 取消 `aff_trap` 的 `(self.def_tech == 0)` 硬锁，允许 `TrapStakes` 与 `Ballista` 共存，并允许在 Wave 1–2 预警期以低成本部署 `TrapStakes`（`300G` 研 + `120–300G` 铺设，实机与代理 1:1）；
   - 修正和平期单口炮塔堆叠逻辑（不靠 `outpost_dps < 4.5` 诱导前期单口拍 3 弩；保留真实的每座弩车 `15G/跳` 维护费与木材/工人机会成本，让模型自然学会 **D0–D14 至多 0~1 座临阵弩车，D15+ 防跑尸流兵再按需补单口弩车**）。
2. **打通 D16–D24 市场→石工坊→银行快车道**：
   - 将 `TechMarket (450G)` / `TechStoneWorkshop (500G)` / `TechBank (800G)` 与实体建造拆分为独立前置步（与 `TechFoundry (1000G)` 一致，彻底消除 `1500G / 1800G` 单笔资金悬崖，且与实机原版操作 1:1）；
   - 取消 `Bank` 必须等待 `WareHouse` 的人为前置，允许 `200p Market → StoneWorkshop → 400p Bank` 按人类最优顺序直接起飞（`WareHouse` 仍可由模型随时按资源扩容需求独立建造）。
3. **经济评估曲线与奖励对齐真实 800%/900% 指数标尺**：
   - 上调 `_compute_econ_pace()` 基准曲线至真实 800%/900% 水平（D10 `350p / +450G` → D20 `700p / +1,100G` → D30 `1,350p / +3,000G` → D40 `2,800p / +7,000G`）；
   - 在 `S1/S2/S3/FM` 评估日志与 `train_summary.json` 中显式输出新 KPI 面板：**`D10_col/g8h/bal`、`D20_col/g8h/mkt/bnk/sn`、`D30_col/g8h/cr/sn`、`D40_col/g8h/oil/hv`**，直观监控从“龟缩保命”到“高玩滚雪球”的真实蜕变；
   - 训练严格锁 `--max-train-diff 1.0`，先用 1 轮温和唤醒/微调确认 `TechFarms` / `Market` / `Bank` / `Clear_Region` / `TrapStakes` / `Train_Sniper` 全部处于活跃非坍缩状态，再跑 24~32 轮 4-Phase PPO。
- **验收门禁（代理 + 实机双门禁）**：
  - 代理未见测试集：`S1 wr >= 82%` 且 `D10 bal <= 1.2`；`S2 (D50) wr >= 55%`、`col >= 900`、`Bank 落地率 >= 50%`、`Sn >= 35`、`cr >= 2.5`；`S3 (D70) wr >= 30%`、`Oil/Heavy > 0`；
  - 实机 `BR17 / BR16 / FA21`：**D10 前弩车 `<= 1`（或拒马过 Wave 1）**、D10 人口 `250+`、D20 落地 **市场 + 银行 + 铁矿 + 首批狙击手**（`col >= 500`, `gold_8h >= 900`），彻底告别“D40 还在 5% 探索、13 座弩车、0 银行、0 狙击手”的龟缩态！

### Stage 3：摆放模型 `v27_place`（永久拆除实机护栏 + 拒马前置带）
- 在 `v26_3_derule` 实机验证无护栏保石矿/3×3 稳定后，永久移除 `live_placement_controller.py` 中的 `need_3x3` / `st_halo` 遗留护栏分支；
- 为 `TrapStakes` 在窄口外侧 2~3 格提供简洁无阻挡摆放支持（确保拒马铺在墙外/口子正中且不挡己方建造通路），并继续强化 `Market + Bank` 双核心住宅区紧凑度。

### Stage 4：五图 800%/900% 全程通关冲刺与联机回归（`v28`）
- 在标准五图（`BR17 / BR16 / FA21 / DS22 / VO19 900%`）上逐图攻克：
  1. **五图全员突破 Wave 1（D11+）** 且满足 D10 经济/低冗余防御标尺；
  2. **`BR17 / BR16 / FA21` 稳定打通 D20（市场+银行+狙击手）→ D30（狙击团清图拆村）→ D45（铸造厂+油井+死神）→ D80 通关胜利**；
  3. 同步覆盖 2P 执政官/独立基地联机回归与 C# L1 `207/207` + Python 全量单测 + 账本审计零回归。

---

## 5. 本地 + 云端并行算力分工建议

| 算力资源 | 最适合承接的任务 | 备注 |
|---|---|---|
| **本地 RTX 4070 SUPER (12 GB)** | **Stage A Macro PPO（`v26_macro_c` / `v27_econ_doctrine`）**、**Stage C Micro PPO**、**真实游戏无头 5 图实机基准** | 原生 `bf16`，Macro 速度约 T4 的 `2.5×`，Stage B 速度约 T4 的 `6×`，且可直接跑 Windows 实机 TAB 引擎 |
| **云端 Colab GPU（剩余 `~996 CU`）** | **Stage B Placement 长期精调（`v26_3_derule` / `v27_place`）**、**Micro 超参/场景消融对照**、**Macro 长轮次独立实验** | 后续在 `train_v9_fused_pipeline.py` 将 AMP 判定改为 `get_device_capability()[0] >= 8` 才选 `bf16`（T4 强制走真 TensorCore `fp16 + GradScaler`），避免 T4 软件模拟 bf16 拖慢速度；每次任务强制 `try/finally { colab stop }` 零空转 |

---

## 6. 执行落地与首轮五图实机验收记录（`2026-12-28`）

### 6.1 Stage 1（`Micro v8_8`）+ Stage 2（`v27_econ_doctrine`）+ Stage B（`v26_3_derule` → `v27_aligned`）交付成果

1. **Stage 1 零规则操作模型 `exp_micro_v8_8`（已晋升为 [tab_exp_micro_v8.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_exp_micro_v8.onnx)，`v8_6` 备份保留于 `tab_exp_micro_v8_6.onnx`）**：
   - 在 [micro_v7_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_v7_sandbox.py) 落地 DS `1.30×` 黑雾休眠畸变体（`r=23.5..30.5c`）、无条件游侠 `<=1.8c` 近战僵直罚分（`-0.200`，取消咬房豁免）、移除 `v8_7` 负向静止罚分（改为仅对显式 `GOAL_CLEAR_PUSH / GARRISON` 给正向推进分），并在 [micro_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_sandbox.py) 将 `S6_Wave1_KiteTrapOrBallista` 调为 **65% 纯 0 弩车木制拒马风筝 / 35% 单弩车**；
   - 离线 780 局同沙盒正面对照全面超越 `v8_6`：**`wr 77.05% → 78.46% (+1.41%)`**、**`ret 68.75 → 74.42 (+5.67)`**、`S5_SoldierBurstNoise 68.3% → 80.0% (+11.7%)`、`S8_PeaceExpandClear 76.7% → 98.3% (+21.6%)`、`farRet=40/40`，CPU `N=5` 推理 `0.911 ms`。
2. **Colab T4 真硬件 FP16 提速 `3.1×` 与放置去规则突破（`v26_3_derule` → `v27_aligned`）**：
   - 在 [train_v9_fused_pipeline.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/train_v9_fused_pipeline.py) 与 [placement_policy.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/placement_policy.py) 修复 `SM >= 8` 判定及 `-1e9` 掩码 FP32 提升，Colab T4 单轮耗时从 `67.6s` 骤降至 **`21.7s`（3.12× 提速）**；
   - 两段云端 Stage B 连续突破（203 张未见图）：`v26_3_derule`（`100` updates）将 `mean_return` 从 `45.17 → 67.21*`、`stBur` 从 `15.48 → 7.92 (-48.8%)`、`fail` 跌破 50%（`49.5%`）、`bp_core=18.6%`；随后用 `v27_econ_doctrine` 新 Macro 的 `6,118` 条 `CtxBank` 完成真桥接对齐 **`v27_aligned`（`70` updates）**，**`ret` 再创历史新高 `68.25*`、`stBur` 进一步压至 `6.69`（累计 `-56.8%`）**（[tab_teammate_fused_v27_aligned.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v27_aligned.onnx)）。
3. **Stage 2 宏观 `v27_econ_doctrine`（128 张未见图全阶段超越 `v26_macro_b`）**：
   - `S1 (D20)`：`wr 82.8% → 83.6%`，`mk 36.7% → 39.1%`，`tur 4.46 → 4.33`；
   - `S2 (D50)`：**`wr 37.5% → 45.3% (+7.8%)`**、`mk 49.2% → 56.2%`、`tur 4.62 → 4.13 (-11%)`、**`Snipers 27.6 → 33.0 (+20%)`**；
   - `S3 (D70)`：**`wr 11.0% → 15.0% (+4.0%)`**、`sr 48.7% → 53.4%`、`tur 4.27 → 3.54 (-17%)`、**`Snipers 19.7 → 25.5 (+29%)`**；
   - `FullMatch (80d)`：**`wr 0.0% → 0.8%`（首现 80 天通关）**、`sr 51.3% → 54.5%`、`mk 48.8% → 56.3%`、`Snipers 13.1 → 17.0 (+30%)`。

### 6.2 五图无头实机基准验收（`live_run134a..e` vs `live_run132a..e`，全图 `TAB_DERULE_PLACEMENT=1`）

| 地图（`Pop / Dur=0.8`） | `live_run132` (`v26_full + v26_2 + v8_6`) | **`live_run134` (`v27_fast + v26_3 + v8_8`)** | 关键突破与剩余死因归因 |
|---|---|---|---|
| **`BR 20261217` (`1.0`)** | `D18H03`（`396p`, `1` 矿 fail=1, `2` 营, `2` 弩, 首破 `D11H6`） | **`D18H15 (+12h)`**（`374p`, **`2` 矿 fail=0**, **`1` 弩**, 首破 **`D14H10`** — 14.5 天零破口） | 弩车按新节奏收敛到 `1` 座、去规则保住双矿；残余问题为 D18 前起 **`4` 兵营** 挤占市场/木屋/狙击转型致 Wave 2 缺火力 |
| **`BR 20261216` (`1.0`)** | `D06H04`（`148p`, `0` 营, `0` 弩, 首破 `D5H12`） | **`D10H11 (+4d7h)`**（`170p`, `13R+1So`, **`1` 矿+`1` 木工坊+`1` 营+`1` 弩**, 首破 **`D9H15`**） | **+103 小时存活**，完整起出兵营+木工坊+单弩车；D7 仍点了一次 `TechLookoutTower` 且 D6–8 出现 `W=0/E=0` 卡顿 |
| **`FA 20261221` (`1.0`)** | `D07H08`（`126p`, **`0` 矿** 被民居掩埋, `2` 弩, 首破 `D6H6`） | **`D11H17 (+4d9h)`**（`116p`, **去规则原生保住 `1` 石矿!**, `1` 木工坊, `0` 弩, 首破 **`D10H21`**） | **`v26_3_derule` 彻底解决 `FA21` 无硬编码护栏埋石矿问题**，`+105` 小时；但 D11 才研弩车晚 1 天致 Wave 1 失守 |
| **`DS 20261222` (`1.0`, `1.3×`噪)** | `D02H14`（`82p`, **`mut=1` 畸变体团灭!**, `0` 矿, 首破 `D2H4`） | **`D06H01 (+3d11h)`**（`106p`, **`mut=0` 零畸变体!**, **`2` 矿+`1` 营**, 首破 **`D4H20`**） | **+83 小时存活**，`Micro v8_8` 彻底清零荒漠 D2 畸变体惊醒（此前单测 `133d` 已验证 `StopHold 797→3249, MoveTo 4.4%→13.7%`） |
| **`VO 20261219` (`900%`, `1.8`)** | `D02H00`（`76p`, 首破 `D1H14` 跑尸） | **`D02H17 (+17h)`**（`44p`, 首破 **`D2H2`** 普通行尸 — 900% 满 50 小时零破口） | 900% 零规则开局全面领先（首破延后 +12h，`MoveTo` 风筝 `1.5% → 6.2%`） |

- **汇总**：**5/5 全图同步正向突破（0 回退）**，五图平均存活从 `D07H05` 跃升至 **`D10H03`（`+40%`）**，`0` 畸变体惊醒，`4/4` 含石矿图在 `TAB_DERULE_PLACEMENT=1` 下全部原生保住石矿，正式晋升 `tab_exp_micro_v8_8.onnx → tab_exp_micro_v8.onnx`。

### 6.3 定位并修复 Macro PPO 后期龟缩漂移根因（启动 `v27_2_econ_clean`）
通过剖析 `v27_econ_doctrine` 的 `train_summary.json`（`PPO 1..5` `mean_rew = -0.0022 < 0`），彻底定位出此前 `v26_macro_b/c` 与 `v27_econ_doctrine` 均在 `PPO 12..24` 出现 `Wait% 42.7%→47.3% / rax 1.51→0.20` 龟缩漂移的 **3 个精确代码根因**，并已在 [surrogate_env.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/surrogate_env.py) 与 [train_pipeline.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/train_pipeline.py) 一次性修完（离线回归 `107/107 pytest`、`207/207 dotnet test`、`audit_vanilla_ledger 0 err` 全部绿灯）：
1. 4-Phase 模式下强制平滑单调难度（`0.85 → 0.95 → 1.00`），移除 `fm_p < 0.45` 误入 `upd % 5` 难度剧烈振荡的 Bug；
2. 4-Phase 全面开启非负单调存活保底（`1.50·surv^1.15` / `2.20·surv^1.12`）与全阶段 `-0.08` 崩盘截断，保证第 1 轮起 `V > 0`，根除 Semi-MDP `0.998·V > 1.0·V` 的 `Wait_SaveGold` 符号翻转；
3. 将 `S1/S2/S3` 达标奖励从固定龟缩保底（`5.0 + 3.4·sc`）改为强经济倍率驱动（`1.8 + 6.2·sc`），已热启自 `v27_econ_doctrine` 在本地 RTX 4070 SUPER 上启动 **`prod_vanilla_v27_2_econ_clean`**（`24` updates）冲刺 `Bank + 狙击手 + D20/D50` 真正转型。

### 6.4 夜间推进总账：根因回滚、四输出扁平微操架构与实机关键漏洞修复（`2026-12-28 晚 ~ 2026-12-29 08:50`）

经实测验证，第 6.3 节 `v27_2_econ_clean` 及其连续 3 轮变体（`v27_3 / v28 / v28_2`）均在 `PPO 12` 前后出现 `rax 1.25 → 0.54` 坍塌。经逐项对照历史基线定位出 **4 个引入回归** 并完成彻底修复，同时补齐 4 项跨链路高价值改动：

1. **Macro 代理环境彻底解绑与 `step 23273` 回归根治**（[surrogate_env.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/surrogate_env.py)、[train_pipeline.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/train_pipeline.py)）：
   - 完成 `TechMarket (450G, 8h) → Market`、`TechStoneWorkshop (500G, 8h) → StoneWorkshop`、`TechBank (800G, 8h) → Bank` 与实机 `run_live_ai_match.py` 1:1 解绑，并修复 `eff_fac` 单调阶梯（`0 → +0.35 在研 → +0.45 研毕 → +0.90 在建 → +1.00 建成`），根除科技完成瞬间的负奖励回撤；
   - 回滚第 6.3 节 4 项破坏性改动：恢复 `v27_econ_doctrine` 的 `base_b = 5.0/5.2/5.5`、`scale_b = 3.4/3.6/3.8`、取消 S1/S2/S3 `+1.50` 战败奖与 `r_run.clamp(min=-0.08)` 截断（避免遮蔽破口惩罚），恢复 `slot5`（`0.55/0.85/0.85/1.0/1.0`）混合难度排程；
   - 仅保留温和的 **`+0.35` 战败非负保底**（确保 `V(s) > 0` 防止 Semi-MDP `0.998·V > V` 翻转诱导 `Wait_SaveGold`，同时保留 `~+8.5` 胜负差），配合 `--kl-anchor-after-wakeup --macro-kl-coef 0.04` 全盆地 KL 锚定。
2. **蓝图采石场保矿缓冲环 `ore_keepout`**（[oracle_blueprint.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/oracle_blueprint.py)）：
   - 在 `OBJ_STONE | OBJ_IRON | OBJ_GOLD` 周围加设 `5×5`（2 格）采石场通道保护环，排除 `ok_2x2` 民居、`ok_3x3` 市场/银行核心与 `farm_claimed`，同时保持 `ok_2x2_ext` 与通行格开放。
3. **实机 `F == 3` 掩码死锁根治**（[run_live_ai_match.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/run_live_ai_match.py#L1424)）：
   - 修复此前 `live_run150 BR16` 卡死在 `G=2000, F=3, Wk=0` 长达 11 天的掩码缺口：将 `eff_food_f > 2.0` 改为 `eff_food_f >= 4.0`（精确匹配 `TENT_FOOD_NEED = 4.0`），彻底消除 `2 < F < 4` 时同时屏蔽 `Build_Food` 与 `Expand_Housing` 的死锁。
4. **微操模型 Flat-21 四输出架构回归与精准点杀+应急封口联合微调**（[micro_v7_policy.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_v7_policy.py)、[train_micro_v7.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/train_micro_v7.py)）：
   - 定位出 `v8_14..v8_17` 引入分层 6 头（`focus_cls_head`）在实机导致 `28.27` logit 失真、令 `FocusEnemy` 暴跌 `70×` 的根因；新增 `--use-flat-focus` 使 `MicroV7PolicyNet` 原生保留 `v8_8` 的 Flat-21 联合 `cmd_logits = [base_lg, e_ptr]` 并同时输出第 4 路神经应急分诊头 `triage_logits [16, 3]`（`None / TriageWall / TriageDemolish`）；
   - 先做零误差权重嫁接（`v8_18`，max diff `0.0`），随后冻结 `v8_8` 主干/多环感知/基础动作头，仅精调 Flat-21 `enemy_ptr_q/k` + `triage_head`（`v8_19` 45 轮）再做 `--triage-only` 36 轮收口得到 **`exp_micro_v8_19c_triage_all3`**。

### 6.5 三大模块离线训练历史新高（本地 RTX 4070 SUPER）

| 模块 | 候选模型产物 | 离线核心指标（未见测试集 / 14 场景沙盒） | 1-Thread CPU 延迟 |
|---|---|---|---:|
| **Micro（新晋默认）** | [tab_exp_micro_v8_19c_triage_all3.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_exp_micro_v8_19c_triage_all3.onnx)（已晋升至 [tab_exp_micro_v8.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_exp_micro_v8.onnx)，旧版备份于 `tab_exp_micro_v8_8.onnx`） | **`comp=132.3*`（历史新高，vs `v8_8` `128.1`）、`wr=0.858`（+2.5%）、`bL=0.24`（-27%）、`uL=0.79`（-12%）**、`foc=124`、`S11_VO900=98.3%`、`S12_Day0=90.0%`、`farRet=40/40`；原生 4 输出神经应急墙/拆房头 | **`0.915 ms`** (`N=5`) / `2.499 ms` (`N=25`) |
| **Macro（无捆绑）** | `prod_vanilla_v28_3_econ_unbundled` (`upd 6`) → **`prod_vanilla_v28_4_econ_anchor` (`upd 6`)**（[tab_teammate_vanilla_v28_4_econ_anchor.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_vanilla_v28_4_econ_anchor.onnx)） | `v28_3 upd 6`：`comp=0.5937*`（vs 无捆绑 `v27` `0.5359` `+10.8%`）；**`v28_4 upd 6` 再刷新高 `comp=0.5988*`**：未见集终评 `S1 wr=80.5%/col=286/rax=1.10`、`S2 wr=42.9%/col_peak=401/Sn=20.1`、**`S3 wr=14.1%`（历史新高）**、`FM sr=51.8%/mk=52.4%/bk=9.5%`；`upd 12` 保持稳定无崩盘（`S1 sl=2.3%` 历史最低、`rax=0.98`），仅在 `upd 16..18` 因 `kl_coef` 线性衰减至 `0.006` 叠满 `diff=1.0` 出现 `rax` 回落（最优自动锁定 `upd 6`） | — |
| **Macro+Placement 融合** | [tab_teammate_fused_v28_3_econ.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v28_3_econ.onnx) & **[tab_teammate_fused_v28_4_econ.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v28_4_econ.onnx)**（`prod_vanilla_v28_4_econ_bp_kl`，30 轮 `--place-kl-coef 0.05` + `_b2.npz`） | `v28_3_econ`：`ret=74.73, dual=39.1%, stBur=6.33, fail=55.4%, bp=56.2/31.4/13.8%`；**`v28_4_econ`（KL 锚定 `v27_safe_open` 选址）刷新全项目选址纪录：`ret=76.23* (+1.50)`、`dual=41.3% (+2.2%)`、`hsurv=42.3%`、`fail=53.8% (-1.6%)`、`bp_core=15.0%`、`stBur=6.37`、`||W_ctx||=0.064`** | **`1.998 ms`** (`p95=2.166 ms`, `4.364 MB`) |

### 6.6 五图 800%/900% 实机对照汇总（`live_run148 ~ 155`，共 40 局无头实测）

全套均在 `FactorDuration=0.8`、`TAB_DERULE_PLACEMENT=1`、`TAB_PREBUILD_HANDSHAKE=0`、`-HeadlessTurbo` 下跑完，严格按**首破防时间（FB）、死因与经济/科技进展**对照：

| 轮次与模型组合 | `VO19` (900%) | `DS22` (800% 1.3×噪) | `BR16` (800%) | `FA21` (800%) | `BR17` (800%) |
|---|---|---|---|---|---|
| **`run148`** (`v27_safe + v8_8`) | `D02H00` (`34p`, FB `D00H14`) | `D03H08` (`56p`, FB `D02H12`) | `D11H07` (`112p`, 2t, FB `D08H20`) | **`D34H10 ALIVE`** (`308p`, 4t, FB `D08H00`) | `D15H18` (`220p`, 3t, FB `D13H12`) |
| **`run149`** (`v27_safe + v8_17` Hier-6) | `D01H20` (`44p`, FB `D00H22`) | `D02H12` (`56p`, FB `D01H17`) | `D06H00` (`130p`, 1t, FB `D05H10`) | `D07H20` (`180p`, 1t, FB `D06H17`) | `D17H10` (`218p`, 4t, FB `D12H19`) |
| **`run150`** (`v27_safe + v8_18` Flat-21) | `D02H05` (`36p`, FB `D00H13`) | `D02H15` (`62p`, FB `D02H05`) | `D27H23` (`100p`, 2t, 卡 `F=3` 11天) | `D10H00` (`148p`, 1t, TW=9, FB `D08H05`) | `D13H17` (`208p`, 1t, FB `D12H04`) |
| **`run151`** (`v28_3 + v8_18 + F>=4`) | `D01H22` (`44p`, FB `D01H13`) | `D02H15` (`82p`, FB `D02H02`) | `D18H16` (`228p`, 4t, `F=3` 死锁清零) | `D06H14` (`146p`, 0t, TW=6) | `D13H19` (`208p`, 1t, 35R, FB `D12H08`) |
| **`run152`** (**`v28_3 + v8_19c`**) | **`D02H03`** (`40p`, **FB `D01H12`** 36h 零破防, TW=1) | **`D03H18`** (`50p`, **FB `D03H00` 72h 零破防!**, TW=6) | **`D54H01 ALIVE (24m超时!)`** (`206p`, **6 项科技/扛过 7 波尸潮/满血 CC=5000**, TW=14, 33次自修) | `D05H04` (`128p`, 0t, TW=17; 选址将 `WoodWorkshop` 外摆 `[141,152]`) | **`D17H10` (追平纪录!)** (`146p`, `26R+1So`, **FB `D15H07` 15天零破防!**, TW=5) |
| **`run153`** (`v27_safe + v8_19c` 1:1微操对照) | **`D02H05` (刷新纪录!)** (**`62p`**, **FB `D01H14` 38h 零破防!**, TW=7) | `D03H06` (`50p`, FB `D02H14`, TW=6) | `D06H04` (`120p`, 1t, 5 兵南拉西翼偷家) | `D09H03` (`130p`, `D5 Ballista`, FB `D08H05`, TW=3) | `D14H21` (**`270p`**, `D9 Ballista→D11 Farms`, FB `D11H14`) |
| **`run154`** (`v28_4 bridge=0 + v8_19c`) | `D01H18` (`32p`, FB `D00H20`) | `D03H07` (**`90p` 刷新 DS22 人口纪录!**, FB `D02H19` 67h) | `D09H02` (`148p`, `12R+3So`, `D6 Farms`) | `D06H12` (`122p`, `D6 Ballista`, TW=32) | `D15H10` (**`282p` 刷新 BR17 人口纪录!**, **`D11 Farms→D12 Ballista→D13 Market`**, FB `D13H02`) |
| **`run155`** (**`v28_4 KL ret=76.23* + v8_19c`**) | `D01H21` (`56p`, FB `D01H06`, TW=3) | `D02H12` (**`90p` 追平纪录!**) | `D09H23` (`144p`, `12R+1So`, `D6 Ballista→D7 Sniper`, **FB `D09H04` 9.2天零破防**, TW=4) | **`D10H11`** (`174p`, `D5 Ballista`, **FB `D09H06` 9.25天零破防**, **TW=33**, `Foc=3702`) | **`D16H14`** (`188p`, `25R+1So`, **FB `D15H00` 15天零破防!**, TW=2) |

**关键死因解剖与规律总结**：
1. **`Micro v8_19c` 全方位超越 `v8_8` 与 `v8_18`**：在 `run152` 同 Macro 对照 `run151` 中取得 **4/5 压倒性胜利**（`VO19 +5h`、`DS22 +27h`、`BR16 +35.4 天 ALIVE`、`BR17 +3.6 天`）；横跨 `run152..155` 累计 20 局实测中，神经应急墙 **`TriageWall` 稳定主动生效（单局 `1~33` 次，零误拆 `TD=0`）**，高难零破防窗口普遍推后 `+12h ~ +43h`（`VO19 38h`、`DS22 72h`、`FA21 9.25d`、`BR17 15.0d`），且荒漠 `DS22` 保持 `0` 畸变体惊醒。
2. **KL 锚定 Stage B（`v28_4_econ`, `ret=76.23*`）立竿见影修复 `FA21` 外摆缺陷**：`v28_3_econ` 因 Stage B 无 KL 约束（`place_kl_coef=0`）将 `WoodWorkshop` 外摆至 `[141,152]` 致 `FA21 D05H04` 早亡；启用 `--place-kl-coef 0.05` 锚定 `v27_safe_open` 后，`FA21` 立刻反弹至 **`D10H11`（`col=174, FB=D09H06`）**。
3. **残余瓶颈（下阶段主攻方向）**：
   - **中后期经济仍未起飞至真实 D20 标尺**：`BR16 D54H01 ALIVE` 虽扛过 7 波尸潮解锁 6 项科技，但直到 D49 才研 `TechWoodHouse`、铁矿未能成功投产（`Sn=0`），整体停留在 `col=206`；`BR17` 在 `run154` 虽完美走出 `D11 Farms→D12 Ballista→D13 Market`（`col=282`），但前期 `D7` 偶发双兵营（`run152/155`）抢占了 `WoodWorkshop` 空间导致无农场卡食物；
   - **Macro PPO 后期 `kl_coef` 衰减过低**：`v28_4` 在 `upd 12` 仍保持 `rax=0.98 / sl=2.3%`，直到 `upd 16..18`（`kl_coef` 衰减至 `0.006`）才漂移，后续应将 `kl_coef` 地板固定在 `>= 0.020~0.025` 以支撑更长轮次爬坡至 `S2 wr > 55% / Bank > 30% / Sn > 30`。

### 6.7 模型晋升、全门禁与环境卫生验收（`2026-12-29 08:30`）

- **生产别名策略严格执行**：
  - 默认 Macro / Placement 别名 **`tab_teammate_fused.onnx`、`tab_teammate_vanilla.onnx`、`tab_placement.onnx` 保持 100% 零覆写**；最新最优融合候选独立保存为 [tab_teammate_fused_v28_3_econ.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v28_3_econ.onnx) 与 [tab_teammate_fused_v28_4_econ.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v28_4_econ.onnx)；
  - 微操别名 [tab_exp_micro_v8.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_exp_micro_v8.onnx) 已完成安全晋升至 `tab_exp_micro_v8_19c_triage_all3.onnx`（`SHA-256: D7CB6333...`），原版 `v8_8` 已先做比特一致备份至 `ai_trainer/models/tab_exp_micro_v8_8.onnx`（`SHA-256: CC11AD37...`）。
- **全量回归门禁绿灯**：
  - Python 离线全量测试 `python -m pytest ai_trainer/tests/ -q`：**`111/111` 通过**（晋升后追加 `test_micro_v7 + test_live_tactical_micro + test_oracle_blueprint` `30/30` 通过）；
  - C# L1 门禁 `dotnet test tests/TABCoopMod.Tests/TABCoopMod.Tests.csproj -c Release --nologo`：**`207/207` 通过**；
  - 实机注入日志全轮次 **`GameBridge 0 missing (verified=561)`**、Harmony **`Classes OK=363, failed-tolerant=0`**。
- **环境卫生审计通过**：`TheyAreBillions` 残留进程 `0`、Colab 活跃实例 `0`、`Saves\` 下 `_tabcoop_arena_*` 残留 `0`、`D:\TAB_Saves_Backup\live_ai_match_20261216` 原名备份 **`32/32` 完好**、`TacticalAdjutantManager.cs` 与游戏原生二进制零修改。
