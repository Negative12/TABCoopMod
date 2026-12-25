# 07. 阶段三设计方案：人类高玩战术纪律、真实感染惩罚、诚实波次预警与地刺/哨塔体系

> **创建日期**：2026-12-21  
> **前置基线**：`prod_vanilla_v17_s2_endgame`（`S1 97.27% / S2 66.41% / S2_Coop 41.02% / S3 51.37% / FM 26.76%`；Stage B `54.13*`；微操 `exp_micro_v2_10` `124.7*`）  
> **核心原则**：**100% 保持原版公平信息边界（绝不偷读隐藏 A\* 寻路路径或未公告波次方向）**、**100% 零改动保留现有 ONNX 接口签名**（宏观 `54/32/18 -> 30/100`，微操 `38/16×12/8×8/8×8 -> 37`，支持无损热启动），并将高玩实战纪律 1:1 写入模拟器、微操沙盒与 C#/Python 实机链路。

---

## 1. 问题诊断与四大高玩战术目标

基于 `v16b_pure_fm` / `v17_s2_endgame` 消融数据、`Run 49a–49c` 三图实机回放，以及原版高难度（含 900%）熟练玩家经验，当前存在 4 个核心差距：

| # | 现状问题（精确代码定位） | 高玩实战标准 | 本阶段整改目标 |
|---|---|---|---|
| **A** | **感染惩罚被人为削弱 `20×` 且基地陷落不清空现存人口**（`surrogate_env.py:768` 限制 `inf_ded <= 0.50 * surv_pts = 250`，`colonists` 在 `cc_hp <= 0` 时未归零，且 `FullMatch` 截断单步跌幅 `-0.08`），导致模型在中期扩张时“裸奔掉人口也不痛” | 任何一路失守引发的感染雪崩都是毁灭性代价；原版计分卡每感染 1 名殖民者扣 `10` 分（上限 `-5,000`） | 还原真实官方感染扣分（`-10.0 * colonists_infected`，上限 `-5,000`）、战败归零现存人口，并接入逐小时增量感染实时反馈，彻底杜绝“弃防盲扩” |
| **B** | **实机未接入官方 UI 红骷髅波次预警，模拟器预警过早**（`run_live_ai_match.py:556` 用 8–65 格可见野怪均向盲猜方向；`surrogate_env.py:2082` 提前 `48h` 给方向） | 人类玩家只能看到：① 右上角“下波天数”预告（无方向）；② 官方倒计时红条（约 `8h` 提前公告来袭方位 `N/E/S/W`）；③ 出兵后小地图实时移动红骷髅图标（靠红骷髅轨迹自行判断落点隘口） | C# `AiLiveObsTool` **仅暴露官方 UI 可见信息**（`ZXLevelEvent.IsCurrentlyBeingNotified` 倒计时方向 + `ZXLevelState.MiniMapIndicators` 中的 `ZXMiniMapIndicatorInfectedSwarn.Cell` 实时红骷髅坐标）；模拟器预警窗收紧至真实 `24h` |
| **C** | **和平期中期盲目拉墙，缺乏外围哨塔/单弩车防线概念**（`surrogate_env.py:910` `perim_seal_val` 在和平期强奖 `fr_walled_r/fr_stone_r`；`run_live_ai_match.py:1748` 每次 `Fortify_Chokepoint` 必先拉满整条墙） | 中期清完 Boss 方向通常**不拉满墙**，而是在外围放一圈**独立弩车**或**木哨塔 + 少量哨兵**防游荡僵尸，仅在波次来袭方向临时拉墙/布防，到终波前才全图封石墙 | 拆解和平期与波次期布防：和平期 `prog < 0.72` 建独立弩车 / `WatchTowerWood`（0 工人 0 电力，`120G+10W`）即可免拉墙并获得 `perim_seal_val` 岗哨覆盖；仅在**波次告警方位**或**终波前封边期（`prog >= 0.72`）**触发满墙 + 双层石墙与电塔/处决者 |
| **D** | **前 10 天缺乏“免兵营发育 + 游侠拉扯地刺/单弩车守首波”与 900% 开局静音控噪能力**（`p1_econ` 人为奖励早下兵营；`TrapStakes` 缺失；`VO/20261219` 900% 首日士兵开枪引爆贴脸快跑） | 除口子过多守不住的极端图外，前 10 天不下兵营靠 4 游侠巡逻，靠**木地刺（`TrapStakes`）或单弩车 + 游侠兜圈拉扯**无损吃掉 10 天首波，15 天前后再起弩车环；900% 开局牢牢管住高噪声士兵 | ① 模拟器与实机双端接入精确原版 `TrapStakes`（`30G+3W`，0 工人 0 电力，`Life=150`，每 1s 对踩中僵尸造 `5` 真伤并减速，`TechTrapStakes=300G`）与游侠风筝乘数，移除 `p1_econ` 早下兵营奖励；② 微操沙盒新增 `S5_Day1_NoisySpawn` + `S6_Wave1_KiteTrapOrBallista`，训练 `exp_micro_v2_11` |

---

## 2. 四大工程工作流详细设计

### 工作流 A：C# `ControlServer.cs` 诚实官方波次 UI 告警与陷阱/哨塔支持

1. **`AiTrackedBuildingTypes` 增补**：
   - 新增 `"ZX.Entities.TrapStakes"` 与 `"ZX.Entities.TrapBlades"`（`WatchTowerWood` / `WatchTowerStone` 已在列表内）。
2. **`AiLiveObsTool` 新增 `"waveAlert"` 字段（100% 严格等价人类屏幕 UI）**：
   - **右上角“下波天数”**：扫描 `ZXLevelState.LevelEvents` 中满足 `ShowCountdown && ShowAsNextSwarm && !Finished` 的最近事件，仅输出整数天数 `nextSwarmDay`（**严禁在 `IsCurrentlyBeingNotified == false` 前读取任何生成器或方向**）。
   - **官方红条倒计时公告**：仅当 `ev.IsCurrentlyBeingNotified && ev.ShowCountdown` 为 `true`（即游戏已正式弹窗/播音公告方向与倒计时）时，置 `countdownActive = true`，输出 `countdownHoursLeft`、`isFinalSwarm`、`announcedDirs`（`CurrentIDGenerators`，如 `["E"]`）及世界网格单位方向向量 `announcedVec`（经 `MultiWaveSwarmPatches.cs` 实测确认：`N=(0,-1)`、`S=(0,+1)`、`E=(+1,0)`、`W=(-1,0)`）。
   - **官方小地图实时红骷髅图标**：读取 `ZXLevelState.MiniMapIndicators` 中所有 `ZX.ZXMiniMapIndicatorInfectedSwarn` 实例的 `Cell` 坐标与 `IsFinished` 状态，输出 `minimapSkulls = [{x, y, finished}, ...]`。AI 像人类看小地图一样，根据移动红骷髅的坐标与朝向自行推导最可能受袭的前线隘口。
   - **双运行时零风险**：所有用到的属性（`ShowCountdown`、`ShowAsNextSwarm`、`IsCurrentlyBeingNotified`、`NTimesTriggered`、`StartTimeH`、`RepeatTimeH`、`FinalSwarm`、`CurrentIDGenerators`、`MiniMapIndicators`、`Cell`、`IsFinished`）均为未混淆公开成员，原版与 `TABModLoader` 原生兼容。
3. **新增 `ai_place_trap_patch` 工具**：
   - 在指定中心 `(x, y)` 周围按 `3×4`（默认最多 `12` 格）紧密铺设 `ZX.Entities.TrapStakes`（或指定陷阱类型），每格均严格校验 `DXWorldGrid.ExistCell`、`DXWorldGrid.IsCellAvailable` 与原生 `GameBridge.CanPlaceBuildingAtTarget`，经 `CommandInterceptor.Dispatch(NetCommandType.PlaceBuilding)` 确定性下发。
4. **门禁**：`dotnet build -c Release` 0 错误、`dotnet test` 100% 通过、无活跃游戏进程时执行 `scripts/install_mod.ps1`。

---

### 工作流 B：微操沙盒 `S5 + S6` 扩展与 `exp_micro_v2_11` 训练

保持 ONNX 签名 `self=38, enemy=16×12, ally=8×8, bldg=8×8 -> actions=37` **零改动**，复用 `bldg_tokens[..., 5]` 标志位编码基地/陷阱/炮台语义：
- `bldg_tokens[..., 5] == +1.0`：指挥中心 `CommandCenter`（槽位 `0`）；
- `bldg_tokens[..., 5] ==  0.0`：普通民用/经济建筑（帐篷、锯木厂、电塔等）；
- `bldg_tokens[..., 5] == -1.0`：我方 **`TrapStakes` 地刺区中心**（僵尸不攻击陷阱、直接踩过并承受精确原版 `5` 点/秒无视护甲真伤 + `0.60×` 减速，耐久池 `150 × 10 = 1500` 踩踏）；
- `bldg_tokens[..., 5] == +0.5`：我方 **单座 `Ballista` 弩车**（精确原版 `Life=1000`、`Range=9.0`、`Damage=150` 穿透 2 目标、`2.0s` 冷却、`Activity=5` 低噪）。

新增两个专训场景（`NUM_SCENARIOS: 5 -> 7`，兼容旧 4/5 元组 `scenario_probs`）：
1. **`S5_Day1_NoisySpawn`（900% 贴脸高噪首日开局）**：
   - `4` 游侠 + `1` 高噪声士兵（`Activity=3 @ 0.50s`），`map_noise_mul ∈ {1.0, 1.3}`；外围 `r = 10.5..16.5` 密布睡眠行尸/快跑，另有 `6` 只已唤醒渗透僵尸。
   - 奖励引导士兵自觉退守 CC 静默（仅在贴身危机时开火），由 4 名静音游侠分路拉扯清掉威胁与内圈占格僵尸，严惩噪声唤醒大批睡怪。
2. **`S6_Wave1_KiteTrapOrBallista`（免兵营首波 4 游侠拉扯地刺/单弩车）**：
   - `4` 游侠 + `1` 处 `TrapStakes` 阵（50% 概率）或 `1` 座 `Ballista`（50% 概率），直面 `36` 只波次僵尸（`24` 行尸 + `12` 快跑，4 游侠硬刚必灭）。
   - 僵尸经过地刺阵或被弩车击杀计入团队击杀与零损奖励，直接教会游侠把波次僵尸反复拉过地刺/弩车射界兜圈清空。

同步更新 `live_neural_micro.py`：在 `_select_top_buildings` 中自动识别实机存活的 `TrapStakes` 集群中心（标记 `-1.0`）与近战区 `Ballista`（标记 `+0.5`）填入 `bldg_tokens` 空余槽位，确保实机微操 1:1 激活 `S6` 风筝策略。  
从 `exp_micro_v2_10/best_micro.pt` 热启动训练 `exp_micro_v2_11`（~12 分钟 RTX 4070 SUPER），导出 `ai_trainer/models/tab_exp_micro_v2_11.onnx`，验收全部 7 场景胜率全面超越规则基线。

---

### 工作流 C：宏观模拟器（`surrogate_env.py` + `spatial_zombie_sim.py`）与实机驱动（`run_live_ai_match.py`）高玩纪律升级

1. **真实感染扣分与弃防惩戒（`surrogate_env.py`）**：
   - `_compute_rl_official_raw_score()`：
     - 感染扣分改为 `inf_ded = torch.minimum(5000.0, 10.0 * self.colonists_infected.clamp(min=0.0))`（取消 `0.50 * surv_pts` 封顶）；
     - 战败时（`done & ~won`）现存 `colonists` 归零，杜绝靠战败瞬间残存人口套利；
   - `step()` 逐小时感染实时惩罚：`delta_inf = (self.colonists_infected - prev_inf).clamp(min=0.0)`，扣 `event_bonus -= (delta_inf * 0.012).clamp(max=1.50)`；同时收紧各阶段过关 `inf_mul` 分母（`S1: 150, S2: 280, S3: 400, FM: 450`）。
2. **诚实 `24h` 波次预警窗（`surrogate_env.py` + `run_live_ai_match.py`）**：
   - `surrogate_env.py` 中 `wave_warn` 与 `wave_gar_win` 从 `48.0h` 收紧至 `24.0h`；
   - `run_live_ai_match.py` 彻底移除旧的野怪均向盲猜逻辑，完全由 C# `obs["waveAlert"]` 驱动：
     - 小地图有存活 `minimapSkulls` 时：`hrs_to_wave = 0.0`，追踪红骷髅位置并动态锁定其最逼近的前线隘口；
     - 官方红条倒计时 `countdownActive` 时：按 `countdownHoursLeft` 与 `announcedVec` 触发该方位临时布防与集结；
     - 和平期仅读 `nextSwarmDay` 显示剩余小时数，`g[0, 8:10] = 0.0`（绝不提前偷看方向）。
3. **和平期岗哨/弩车环 vs 波次期临时拉墙 vs 终波封边（1:1 模拟器与实机对齐）**：
   - **模拟器 `ACT_FORTIFY_CHOKEPOINT` 语义细分**（复用原动作 ID，0 维数变化）：
     - **和平期（`prog < 0.72` 且非当前波次告警方位）**：
       - `def_tech >= 1`（弩车/电塔/处决者已解锁）：部署**独立外围弩车/电塔（不拉墙、`chk_wall_tier` 保持 `0`、`chk_single_dps / chk_aoe_dps` 提升）**，单口和平期已有 `>= 3.0` 炮台 DPS 时屏蔽重复堆塔；
       - `def_tech == 0`（早期未出弩车）：修建**木哨塔 `WatchTowerWood`（`120G + 10W`，0 工人 0 电力，`14.4h`）**，给该隘口 `+1.6` 单体哨兵火力增益与 `450` 塔体掩护 HP（不拉满墙），使少量巡逻兵即可低损守口；
     - **波次期紧急布防（`wave_warn` 激活且处于来袭方位 `wave_align >= 0.65`）**：
       - 若 `def_tech == 0` 且 `facility_tier >= 1`（已建木工坊）且 `wave_index <= 2`：优先使用 **地刺阵 `TrapStakes`**（首次自动含 `300G` `TechTrapStakes` 研发 + `300G + 30W` 10 格地刺，0 工人 0 电力，`5.6h` 极速成型；写入 `chk_trap_hp = 1500`）；无木工坊时退回紧急木墙 `WallWood`；
       - 若 `def_tech >= 1`：该来袭隘口立刻起**临时墙 + 弩车/电塔/处决者**封死；
     - **终波封边期（`prog >= 0.72`）**：全外围开放满级双层石墙（`Tier 2 -> Tier 3`）+ 电塔/处决者无缝封死。
   - **游侠风筝地刺/单弩车物理（`spatial_zombie_sim.py`）**：
     - 当 `chk_trap_hp > 0` 时，经过该隘口的普通波次/游荡僵尸额外承受地刺真伤（与游侠在场风筝联动：`>= 2` 游侠在场时拉扯放大 `1.8×` 有效停留时间，无兵营 4 游侠 + 10 格地刺可稳守 10 天首波！），并等比例消耗 `chk_trap_hp`；
     - 单座 `Ballista` + `>= 2` 游侠在早期波次（`hour <= 480`）同样享有风筝停滞增益，消除“未拉墙必受 `0.52×` 火力折扣”的假惩（当有地刺或游侠风筝配合单弩车时无火力折损）。
   - **奖励与塑形去偏（`surrogate_env.py`）**：
     - `p1_econ` 移除 `+ self.barracks_count * 50.0`（不再强迫安全图前 10 天下兵营；口子 `>= 5` 的难图因巡逻覆盖不足仍会自然下兵营）；
     - `perim_seal_val` 拆分为 `fr_outpost_r * 600.0`（全期奖励外围弩车/哨塔岗哨覆盖）+ `late_seal_w * (fr_walled_r * 400.0 + fr_stone_r * 450.0)`（`late_seal_w` 在 `prog < 0.65` 时为 `0.0`，`0.65 -> 0.80` 平滑升至 `1.0`，彻底消除和平期拉墙偏置）。
   - **实机驱动 `run_live_ai_match.py` 1:1 执行**：
     - 和平期（非波次告警且 `day < 0.72 * days_to_win`）收到 `ACT_FORTIFY_CHOKEPOINT` 时：有弩车/电塔/处决者则直接部署**独立外围炮台（不调用 `ai_place_wall_line`）**；未解锁炮台时优先部署 **`ZX.Entities.WatchTowerWood`**（并让周边哨兵驻守）；
     - 波次告警期（`wave_imminent` 且命中红条方向 / 红骷髅逼近隘口）：早期未解锁弩车且有木工坊时自动研 `TechTrapStakes`（`300G`）并调用 `ai_place_trap_patch` 铺设 `3×4` 地刺阵，同时将游侠调往该隘口由 `exp_micro_v2_11` 接管拉扯；已解锁弩车/中后期则即刻调用 `ai_place_wall_line` 拉临时墙 + 补弩车/电塔；
     - 终波前（`day >= 0.72 * days_to_win`）：全外围正常拉石墙 + 门 + 电塔/处决者。

---

### 工作流 D：`prod_vanilla_v18_human_doctrine` 长训、Stage B 融合与三图静默实机验收

1. **前置核查**：确认 `python -m pytest ai_trainer/tests -q`（含全部新增单测）100% 通过、且本机 `0` 活跃 `TheyAreBillions` 进程。
2. **Stage A 宏观续训（`prod_vanilla_v18_human_doctrine`）**：
   - 热启动：`prod_vanilla_v17_s2_endgame/tab_teammate_vanilla.pt`；
   - 课程配比：`S1 10% / S2 25% / S3 15% / FM 50%`（提升 `S1` 与 `S2` 占比以充分吸收前 10 天免兵营发育与中期岗哨防线纪律），`midgame_fork_min_hour=480`，`shaping_alpha: 0.70 -> 0.50`，`G=4`，`V_win=0.35`，`120` updates，48 张未见图全套件评测；
   - 重点观测指标：`S1` 10 天免兵营经济/人口、`S2` 感染人数下降与胜率提升、`FM` 胜率与和平期墙体/弩车比。
3. **Stage B 空间选址融合（`prod_vanilla_v18_human_doctrine_stageB`）**：
   - 热启动：`prod_vanilla_v17_s2_endgame_stageB/best_placement_fused.pt`，`60` updates，导出 `ai_trainer/models/tab_teammate_fused_v18_human_doctrine.onnx`。
4. **三图静默实机验证（无录屏、`-Port 27931`、32 份用户存档零损）**：
   - `BR/20261216`（对照 `v12_b2_2` `D39H21 / 322 人` 晋升门禁）、`BR/20261217`（零木开局对照 `D39H01`）、`VO/20261219`（900% 贴脸开局验证 `S5_Day1_NoisySpawn` + `waveAlert` + 零违建）。
   - 验证日志中真实触发：`waveAlert` 官方红条/红骷髅识别、和平期独立弩车/哨塔、波次期临时墙/地刺，以及 `0` 违建、`32/32` 用户存档完好。

---

## 3. 实施记录与验收结果（持续更新）

- **状态**：启动实施（工作流 A → B → C → D 依次推进）。
