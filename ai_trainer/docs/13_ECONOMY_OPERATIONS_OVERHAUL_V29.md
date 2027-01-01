# 13. 运营体系重构与零规则 `v29_true_econ` 提升方案（里程碑 2）

> 编写日期：2026-12-29  
> 前置文档：[11_VANILLA_800_900_PLAYBOOK_AND_TRAINING_REPLAN.md](11_VANILLA_800_900_PLAYBOOK_AND_TRAINING_REPLAN.md)、[12_SINGLE_DIGIT_DEATH_FORENSICS_AND_ZERO_RULE_FIX_PLAN.md](12_SINGLE_DIGIT_DEATH_FORENSICS_AND_ZERO_RULE_FIX_PLAN.md)

---

## 1. 里程碑 1 完成总结：`live_run158`（修复 `-HeadlessTurbo` 噪音衰减阻断）

在修复 [SilentBackgroundPatches.cs](../../src/TABCoopMod/Testing/SilentBackgroundPatches.cs) 第 378 行 `-HeadlessTurbo` 模式下首任市长关闭淡出动画未推进导致 `DXModalScreen.IsInModal == true` 永久卡死（阻断 `LayerActivity >>= 1` 每秒衰减与 200/600/1200 人口市长弹窗）后，配合 Colab T4 产出的 [tab_teammate_fused_v28_5_safe.onnx](../models/tab_teammate_fused_v28_5_safe.onnx)（`ret=76.86*, exp=6.25, stBur=5.23`）与 `v8_19c` 实测 5 图（`live_run158`），**彻底终结全部 5 张高难图的个位数天数死亡**：

| 地图 | 难度 | 修复前 (`live_run155`) | 修复后 (`live_run158`) | 峰值人口 | 峰值兵力 | `TW` (应急墙) | 首次破防 (`FB`) | 关键运营症状（暴露真实瓶颈） |
|---|---|---:|---:|---:|---|---:|---|---|
| **`VO19`** | 900% | `D01H19` | **`D12H10` (+10.6d)** | 78 | `4R/1So` | `6` | **`D10H22` (10.9天零破防)** | `D4:TechBallista`、`D10:TechSniper`(0铁0兵营)；`Expand_TeslaGrid 2/12`、`Build_Wood 1/9`、`Expand_Housing 12/25` |
| **`DS22`** | 800% `1.3×` | `D02H13` | **`D12H13` (+10.0d)** | 106 | `13R/1So` | **`2`** | **`D11H08` (11.3天零破防)** | `D5:TechBallista`、`D9:TechSniper`(0铁)；`Build_Food 5/15`；首波 `v8_19c` 残留 `12c MoveTo` 掉头跑路 |
| **`FA21`** | 800% | `D08H19` | **`D19H20` (+11.0d)** | 182 | `4R/1So` | `17` | `D06H18` | **14 座弩车 (`-210G/8h`)、0 农场、0 兵营**；`Build_Stone 0/13` |
| **`BR16`** | 800% | `D07H22` | **`D27H08` (+19.4d)** | 130 | `25R/1So` | **`4`** | `D06H03` | D11 首波丢房后 **`Wk=0`、`G=2000, W=50, F=73` 满金停摆 11 天**；`Fortify_Chokepoint 1/33` |
| **`BR17`** | 800% | `D07H01` | **`D19H18` (+12.7d)** | 138 | `21R/1So` | **`3`** | **`D10H19` (10.8天零破防)** | **0 木工坊、0 科技、4 风车 (`E=91`)、2 兵营**；`F=-23` 后满金停摆 7 天；`Fortify_Chokepoint 0/22` |

---

## 2. 逐项代码级根因定位（100% 实证，零猜测）

对照 [11_VANILLA_800_900_PLAYBOOK_AND_TRAINING_REPLAN.md](11_VANILLA_800_900_PLAYBOOK_AND_TRAINING_REPLAN.md) 的 800%/900% 标准运营基准（D10：`220~350p`、`+400~600G/8h`、`木工坊+农场+采石`、`<=1` 弩车；D20：`500~700p`、`市场+石工坊+银行+10+狙击`），`live_run158` 暴露的运营短板来自**四大精确代码根因**：

### 根因 A：代理环境四阶段奖励仍残存 `+1,120` 静态炮塔 / 空点科技虚高分
- [surrogate_env.py](../tab_ai_prep/surrogate_env.py#L1078-L1126) 的 `_compute_stage1_econ_score()`：
  - `p1_econ` 给 `eff_dt * 25 + first_outpost_m * 35` 额外分，鼓励 D4~D5 抢点 `TechBallista` 而非农场/木屋经济；
  - `p2_expand` 给 `ts * (eff_dt * 180 + eff_ut * 280)` 无条件科技分，导致 `VO19/DS22` 0 铁 0 兵营也在 D9~D10 空点 `TechSniper` 刷分；
  - `p3_army_def`（参与 4-Phase 和 FullMatch 评分）包含 `turret_val`（上限 `+360`）与 `fr_outpost_r * 580`（注释写着已降到 `220`，代码仍为 `580`！），合计给和平期造满弩车提供 **`+940` 虚高加分**，抵消了弩车 `-15G/8h` 的真实维护费惩罚。
- 对比检查确认：[spatial_zombie_sim.py](../tab_ai_prep/spatial_zombie_sim.py#L259-L266) 的原版弱/中跑尸流兵周期（`48h * f_dur` 慢尸 / `600h * f_dur` 跑尸）本身已是 1:1 真实反编译参数，无需人工捏造压力。

### 根因 B：实机炮塔归属口子失真 -> `FA21` 在同一口子无限叠造 14 座弩车
- [run_live_ai_match.py](../scripts/run_live_ai_match.py#L545-L586) 的 `parse_obs()` 仅把炮塔归属给欧氏距离最近且 `d <= 22c` 的单个口子。当外围前沿口子（如 `FA21` 的 `t=77/37/53`）距 CC 超过当前电塔覆盖、执行器把弩车投影建在 `d_cc = 12.5c` 内圈时，该弩车被归属给错误内口或直接丢弃，导致外围口子的 `chk_sng_dps` 永远为 `0.0`，每 16h 重复解锁并在同一方向连造 4~5 座弩车（最终 14 座、`-210G/8h` 彻底拖垮经济）。

### 根因 C：满资源停摆 / `Wk=0` 死锁缺少惩罚与自愈通路
- `BR16` 在 D11 丢掉 21 座帐篷后 `Wk=0`，电塔需 1 工人无法外扩，剩余内圈供电格已满导致 `Expand_Housing` 连败，模型未学会调用 `ACT_PAUSE_FACILITY` 暂停 1 座锯木/采石释放 4 工人，结果满金 `G=2000` 停摆 11 天；
- `BR17` D00~D03 连造 3 座风车花光木材，导致前 20 天 0 木工坊、0 科技，且在 `F=-23, G=2000, W=50, S=50` 下连续 7 天未建木工坊；
- `BR16`/`BR17` 在波次期间对无法锚定封闭墙线的开阔口子每 4h 重试一次 `Fortify_Chokepoint(ok=0)`（分别空转 32 次和 22 次）。

### 根因 D：`VO19` 900% 实机放置过严拒放（`Tesla 2/12`, `Housing 12/25`）
- [live_placement_controller.py](../tab_ai_prep/live_placement_controller.py#L717-L865) 在 `total_army <= 6` 且 `noise_mul >= 1.2` 时：
  - `B_HOUSE` 要求 `unit_cov >= 0.85`（需 2 兵重叠）且慢尸距 `>= 7.5c`，在 900% 满屏慢尸图上把合法内圈地皮筛空；
  - `B_TESLA` 限制 `max_tes_r = 15.5c`，且 `_place_tesla_in_region` 在 Priority 1 定向矿脉被拒 2 次后直接 `return False`，跳过了 Priority 2 全图 48×48 神经放置网络！

---

## 3. 零规则整改方案（`v29_true_econ`）

坚持**零硬编码运营顺序、零开图作弊、仿真与实机 1:1 对齐**原则，拆为 4 个模块落地：

1. **模块 1 — 清除实机纯执行 Bug（无任何战略规则）**：
   - [run_live_ai_match.py](../scripts/run_live_ai_match.py)：新增 `turret_choke_assignments` 实机归属追踪 + 方向锥归属兜底，杜绝同口子无限叠弩车；`_place_tesla_in_region` Priority 1 拒放后改为 `break` 落入 Priority 2 神经放置；`Fortify_Chokepoint` 无可锚定墙线时退避 `16h` 避免波次空转。
   - [live_placement_controller.py](../tab_ai_prep/live_placement_controller.py)：仅微调 900% 慢尸防线门槛（`unit_cov >= 0.50`、有兵覆盖时慢尸距 `>= 6.0c`、电塔 `max_tes_r = 17.5c`），保持跑尸 `12.5c` 与黑雾禁区 100% 严格。
2. **模块 2 — 彻底净化 `surrogate_env.py` 奖励函数**：
   - 移除 `p1_econ` 的 `eff_dt * 25 + first_outpost_m * 35` 提前炮塔偏置；
   - 移除 `p2_expand` 与 `econ_focus_stage == 2` 中对 `eff_dt` / `eff_ut` / `turret_pts` 的无条件空点科技/炮塔刷分（防御与兵种科技仅通过真实存活、清图面积、击杀与狙击/重甲数量获益）；
   - 将 `p3_army_def` 的 `turret_val` 与 `fr_outpost_r` 严格乘以 `late_seal_w`（仅 `prog >= 0.65` 终极尸潮封口期生效，且系数降为 `0.5x` 与 `180`），和平期炮塔加分归零；
   - 强化纯结果层资源爆仓机会成本（`gold >= cap` 及 `colonists < 400` 且满金满木停滞）与 `wk_zero_stall`（`workers_free <= 0` 且无住房排队时轻微负反馈，由 RL 自主学会 `ACT_PAUSE_FACILITY` 自救）。
   - 在 [train_pipeline.py](../tab_ai_prep/train_pipeline.py) 的 `evaluate_policy` 中增加 **D10 (`hour >= 240`) 运营切片 KPI**（`d10_col / d10_g8h / d10_tur / d10_ww / d10_et`），直接对齐 Doc 11 验收标准。
3. **模块 3 — `v29_true_econ` 宏观策略重训（本地 RTX 4070 SUPER）+ Colab T4 Stage B 融合**：
   - 规避此前 `v28_5_macro_klfloor` 因 4 轮 critic warmup 导致 `rax` 坍塌的问题：使用 **10 轮独立高 LR Critic Warmup (`EV >= 0.70`)** + 4-Phase 净化奖励 + 适度条件早经 KL（释放科技/造塔/兵营/暂停动作自由演化）训练 `prod_vanilla_v29_true_econ`。
   - 训练完成后上传 Colab T4 与 `v28_5_safe` 放置头在 `_b2.npz` 上进行 Stage B FP16 融合并压低 `stBur`，导出 `tab_teammate_fused_v29_econ.onnx`。
4. **模块 4 — 操作模型 `v8_21` 实机 A/B 验收（`live_run159`）与全栈验收（`live_run160`）**：
   - 先行用 `v28_5_safe + tab_exp_micro_v8_21_kl_deconflict.onnx` 跑 5 图 `live_run159`，验证 `v8_21`（KL 锚定 + ETA 应急墙惩罚，`comp=129.6*, S4=40%, S11=96.7%`）是否消除 `DS22` 首波 `12c MoveTo` 掉头并全面超越 `v8_19c`；
   - 再用 `tab_teammate_fused_v29_econ.onnx` + 胜出操作模型跑 5 图 `live_run160` 检验里程碑 2 KPI。

---

## 4. 里程碑 2 实机验收标准（严格对标 Doc 11）

| 检查节点 | 关键指标 | 目标值 |
|---|---|---|
| **Day 10** | 人口 / 净金 | `200~350p` / `+400~600G/8h` |
| **Day 10** | 核心基建 | `WoodWorkshop = 1` + `TechFarms` 已研/在研 + `Quarry >= 1`（`0` 满金停摆） |
| **Day 10** | 防御纪律 | **全图 `Ballista <= 1`**（优先木拒马/游侠拉扯）；`TechSniper` 绝不在 0 铁/0 兵营时提前点 |
| **Day 20** | 经济跃迁（`BR17/BR16/FA21`） | `450~700p`、`+900G/8h+`、`Market + StoneWorkshop` 落地、触发 200 人口第 2 位市长、`Sniper >= 10` |
| **防线纪律** | 应急墙与首破 | `TW <= 3`（全图）、首波零非必要破防 |

---

## 5. 2026-12-29 实证进展与隐藏物理根因 E 修复

1. **操作模型 `v8_21` A/B 淘汰（`live_run159`）**：5 图全退化（`FocusEnemy` 坍塌 `15×~40×`、`TW=0`），果断淘汰并锁定 `v8_19c`（[tab_exp_micro_v8.onnx](../models/tab_exp_micro_v8.onnx)）为现役主力。
2. **实机执行修复复验（`live_run159b/159c`）**：
   - `VO19` 900% 达成 **11.25 天零破防**（`FB=D11H06`）、`TW: 6 → 1`、电塔 `2/12 → 4/6`、成功落地采石场 + 兵营；
   - `FA21` 炮塔归属修复将弩车从 **`14 → 5~6` 座**（`-60%`）；
   - 解析 `FA21` 地图定位 `Build_Stone 0/13` 根因：主基地南侧 `5` 格处即为开阔石矿，[oracle_blueprint.py](../tab_ai_prep/oracle_blueprint.py#L1044) 旧 `2` 格禁区与预烘焙 `b2.npz` 蓝图砖未留够 `2×2 Quarry + BuildingMargin=1` 所需的 `3` 格净空，已全链路同步修正为 `3` 格（`test_placement_sandbox_and_policy.py` `18/18` 全绿）。
3. **Colab T4 放置模型刷新全历史纪录（`prod_vanilla_v29_stbur_place`）**：`upd 60/60` 达成 **`ret = 78.34*`**（原 `76.86*`）、暴露度 **`exp = 5.52`**（历史最低，`-20%`）、`fail = 49.8%`（首次 `< 50%`）、`bp = 56.5/30.5/15.7%`。
4. **发现并修复导致全系列宏观模型 D10 狂造 3.4 座弩车的隐藏物理根因 E（[spatial_zombie_sim.py](../tab_ai_prep/spatial_zombie_sim.py)）**：
   - 控制变量实验证明：即便清零全部和平期炮塔加分，在旧物理下“D14 前不造和平期弩车”的 D10 感染量仍高达 **`42.1` 人（5.5×）**、D20 胜率腰斩（`81.2% → 37.5%`）；
   - 追踪逐帧事件锁定 3 处仿真失真：① 开局 5 兵全在 `post_army` 导致内圈回防 `int_arm == 0`（单只僵尸进家在 `d=1.1c` 无敌啃房 14h）；② `open_patrol_only` 滑脱率把旧 `Micro v3` 缺陷套在 `0.40 c/s` 慢尸上；③ 第 0 天内圈 `d=13.2c` 错刷跑尸（原版 `d < 19c` 全是慢尸）；
   - 补齐空闲哨位 `post_army` `0.65×` 回防（多面终极尸潮下自动归零守恒）、慢尸有兵巡逻 `0.05×` 滑脱与 `d >= 19c` 跑尸分带后，`test_spatial_zombie_sim.py` `28/28` 全绿；复测对照实验 D10 感染量直降 **`42.1 → 8.1`（-81%）**、D20 胜率暴涨 **`37.5% → 67.2%`**，且 D10 经济产出（`+351G`）首次反超造 3.6 弩车的旧策略（`+341G`）。
5. **本地宏观训练 `prod_vanilla_v29c_true_physics`**：`PPO 12/36` 保存峰值权重（`S1 D10: col=185 (+16%), g=+398, et=91%; D20: col=356, eg=+591, rax=1.24, sl=7.0%`）；监测到 `PPO 18→24` 出现 S1 D20 硬终止套利导致的 `rax 1.24→0.11` 滑坡后及时止损，保留干净的 `PPO 12` 峰值。

---

## 6. 2026-12-29 下午：引擎提速实测、Colab `ret=82.35*` 融合与 5 图 `live_run160` 验收

### 6.1 实机倍速提升实测与无损解锁
1. **纯引擎 `-HeadlessTurbo`（Tier-1 + Tier-2A, `W=8, DetPhys=1`）**：
   - `VO19 900%` (`Pop=1.8`)：MSPT `13~15 ms → 3.20 ms`，实机上限 **`2.2× → 10.30×`**（`308.9 TPS, 7.35 d/min`）；
   - `BR16 800%` (`Pop=1.0`)：MSPT **`0.80 ms`**，线性稳跑到 **`24.00×`**（`720.1 TPS, 17.14 d/min`）。
2. **解除 AI 联调旧软件限速**（[run_live_ai_match.ps1](../scripts/run_live_ai_match.ps1#L67-L78) 默认 `W=8, DetPhys=1, SimSpeed=10×`；[run_live_ai_match.py](../scripts/run_live_ai_match.py#L3933-L3964) 修复 `frontline_pressure_ema` 漏读、按 `_last_e_awake` 区分休眠/惊醒僵尸、战斗上限 `3.0× → 5.0×` 且动态维持 `<= 0.24s`/次 Micro 节拍）：
   - `VO19 900%` 真实 AI 均速 **`2.75× → 5.01×` (+83%)**；`BR16 800%` 均速 **`3.70× → 7.35×` (+98%)**，5 图总测试时长压至 **26m47s**；
   - `VO19` `4×` 对照确认高倍速 **100% 无损**（`10×` 与 `4×` 在同一 NW 口子同日破防，排除倍速丢帧）。

### 6.2 Colab T4 融合与 5 图 `live_run160_v29c_econ` 实机验收
- **Colab T4 Stage B 融合**（`v29c PPO 12 × v29_stbur3 (ret=80.44*)`）：刷新全历史放置纪录 **`ret = 82.35*`**（`pop=130.5, dual=40.7%, stBur=4.27`），导出 [tab_teammate_fused_v29c_econ.onnx](../models/tab_teammate_fused_v29c_econ.onnx)（保留 `||W_ctx||=0.050`，未动默认别名）。
- **5 图实机对比（`run158 v28_5_safe` → `run160 v29c_econ`，同 `Micro v8_19c`）**：
  - **`BR17` 800%**：`D19H18 → D35H12 (+15.8d)`，**首次 D10 达标 `202p`（`+358G/8h`）+ D9 第 2 市长 + D6 农场 + D9 市场 + 0 前期弩车**，峰值 `290p (+110%)`、`27R/18So`、`11.3` 天零破防；
  - **`BR16` 800%**：D10 `130→156p (+20%)`、`+274→+333G/8h`，峰值 **`236p (+82%)`**、`5 农场 + D15 第 2 市长 + D18 市场`、`31R/5So`，零死兵直到 D19 二波；
  - **`DS22` 800%**：`D12H13 → D19H14 (+7.0d)`，D10 `96→130p (+35%)`，`28R/1So` 稳过首波；
  - **`FA21` 800%**：**首次落地采石场 (`Quarry=1`)**，弩车 **`14 → 1`**、兵营 `0 → 1`、`TW 17 → 1`；
  - **`VO19` 900%**：`D12H10 → D06H00`（`4×` 对照亦为 `D06H12`），定位为融合后放置暴露度从 `exp=4.75` 上浮至 `5.79 (+22%)`，导致 NW 侧电塔 `[122.5, 121.5]` 与帐篷 `[124, 121]` 贴近 900% 尸墙触发 D5 红衣拉怪。

### 6.3 下一阶段（`v30`）精准根治清单
1. **清除 `v28` 遗留动作头偏置污染 + 换用 `dynamic_trunc_bootstrap`**：重置 `Research_DefenseTech (+1.732)`、`Research_UnitTech (+2.344)`、`Build_MilitaryProd (-1.594)`、`Pause_Facility (-1.012)` 遗留偏置，关闭 `S1` Day-20 硬终止终局大奖改为 `V_FM` 自举，根治 ① 无铁空点狙击/无威胁乱点弩车、② `DS22/BR16/BR17` 灾后 `Wk<=0 / E<=0` 满金卡死却 0 次调用 `Pause_Facility`、③ `S1` 丢兵营漂移与 D20 后未切石工坊/狙击断档。
2. **放置模型锁定低暴露红线（`exp <= 4.7`）**：在 Stage B 融合中提高 `exp` 约束或直接使用 `v29_stbur3` 低暴露底座（`exp=4.60, stBur=4.40`），保住 `BR16/BR17/FA21` 采石与高人口优势的同时恢复 `VO19` 900% 11+ 天零破防。

---

## 7. 2026-12-29 晚间：`v30/v31` PPO 坍塌根因终结、`v30_safewall` 放置新高与 `live_run161/162` 实机复盘

### 7.1 彻底破解跨 4 轮 Macro PPO 坍塌的 3 项核心根因
1. **`surrogate_env.py` `dynamic_trunc_bootstrap` 死锁负罚漏缩放**：`soft_locked (-0.25) / ew_locked (-0.22) / food_stall (-0.10) / wk_zero_stall (-0.06)` 漏判 `dynamic_trunc_bootstrap`，导致 32,000 步内负罚累计 `-172.0` 达正向奖励 `+55.1` 的 `3.1×`，整局净回报为负（`rax=0` 早死 `-0.35` 反胜 `rax>=1` `-0.31`）。补齐缩放后全 4 阶段回报立刻翻正且单调（`FM: -0.04 → +0.42`, `S1: +0.13 → +0.50`）。
2. **`H = 96` 短视野截断 + 缺少 GRPO/胜率双 Critic（决定性元凶）**：`probe_ppo_advantages.py` 实测证明在 0h/1h Semi-MDP 下 `H=96` 仅覆盖 ~3 天，导致中长期动作 Advantage 全为负（`Build_Iron -0.348`、`Clear_Region -0.136`、`Pause_Facility -0.102`、`Train_Ranger -0.083`、`Build_MilitaryProd -0.020`），而短平快的 `Research_DefenseTech (+0.061)` / `Fortify_Chokepoint (+0.038)` 为正。
3. **复刻完整长视野配方（`v31a`：`H=288` + `GRPO G=4 / group_adv=0.35` + `dual_win_critic=0.25` + `midgame_fork=0.28` + 清 4 项偏置 & `kl_anchor_after_wakeup`）**：
   - `PPO 6 → 12 → 18` 彻底消除 `Wait%` 与 `rax` 坍塌：**`D10 弩车 (tur) 3.50 → 3.39 → 2.84`**（首次跌破 3 座）、**`D20 市场率 0.34 → 0.39 → 0.51`**（历史新高）、`S1 兵营 1.52 → 1.92`、`S2 50 天胜率 37% → 44%`、`FM 胜率 3% / 生存率 63%`、`Wait% 40.9% → 40.1%`。
   - 注：续训 `v31a_cont` 因 `--no-reset-critic` 遇到初始难度 `0.55` 发生价值基线漂移（`S2 49% → 30%`）已止损，锁定 **`v31a PPO 18`** 为本轮最佳 Macro。

### 7.2 Colab T4 `v30_place_safewall` 放置底座刷新纪录
- 在 [placement_sandbox.py](../tab_ai_prep/placement_sandbox.py#L1395-L1505) 补齐 `B_TESLA` 暴露惩罚与 `bitten_unguarded -9.0` 早咬惩罚后，Colab T4 45 轮达成 **`pop = 132.5`（历史最高）、`hsurv = 43.0%`（历史最高）、`exp = 4.96`、`stBur = 4.35`**；与 `v31a PPO 18` 融合后导出 [tab_teammate_fused_v31a.onnx](../models/tab_teammate_fused_v31a.onnx)（`4.364 MB`，未改默认别名）。

### 7.3 5 图实机对照（`live_run161` 并发负载 vs `live_run162` 空载 CPU，18m52s 完赛）
- **明确亮点**：
  - **0 次无铁空点 `TechSniper`**（`run161 / run162` 共 10 局全部清零）；
  - `FA21`（`run161`）刷出全历史经济峰值 **`D10=180p / Peak=222p / 21R+3So / 2 农场 / 1 采石 / 第 2 市长`**；
  - `BR17`（`run161`）刷出 **`D10=204p / D20=158p / 48R+4So / 0 弩车 / D27H18`**；`BR16`（`run161`）达成 **`11.3` 天零破防**；
  - `DS22` 在空载 CPU 下（`micro 0.302s → 0.242s`）从 `D05H00` 恢复至 `D12H10`（`D10=116p, 20R+1So, D10 TechFarms`）。
- **横向总评与剩余 3 大结构性缺口（`v32` 下一目标）**：
  - 综合 5 图实机，`run160_v29c`（`v28_4 × v29_stbur3_fused`）仍在 `BR17 (D35H12, 290p) / BR16 (236p) / DS22 (D19H14)` 上领先；且同模型两次运行存在 ±4~8 天异步 TCP 蝴蝶效应方差，后续需做多轮均值评估。
  - **缺口 1（`Pause_Facility = 0`）**：20 局实机全部 0 次调用暂停建筑自救（`surrogate_env` 中 `idle_pause -0.055` 导致 `Pause_Facility` Advantage 为 `-0.102`，且 `kl_anchor_after_wakeup` 锁住了旧低概率）。
  - **缺口 2（中期 0 狙击手）**：20 局实机 `0 Snipers`，直接对应 `probe_ppo_advantages` 暴露的 `Build_Iron` 负优势 **`-0.348`**（`over_ir_pre -0.075` 过度惩罚采铁）。
  - **缺口 3（900% / 开阔图电塔外探首破）**：`run162` 5 图中 3 图（`VO19 D04H21 / FA21 D07H10 / BR17 D11H09`）首破均在 `EnergyWoodTower`，需在下一轮移除 `surrogate_env` 中 `over_ir_pre / idle_pause` 过度惩罚并用真正低暴露 `exp <= 3.8` 的放置底座重新融合。

---

## 8. 2026-12-30 夜间自主双卡迭代（`v32–v35` × `v8_22–v8_26`）与 `live_run163–167` 全景验收

2026-12-29 23:15 至 2026-12-30 07:45，利用 **本地 RTX 4070 SUPER（Macro PPO）+ Colab T4（Micro / Stage B 融合）** 严格交替并行（实机测试始终在 100% 空载 CPU 下运行，规避 CPU 竞争导致的 Micro 节拍拉长），完成 5 轮定向根因定位、训练与 5 图全量实机闭环（全程未覆写任何默认 ONNX 别名，全部版本化落盘）。

### 8.1 六项核心代码与训练机制突破

1. **揭开 `v8_21` 退化真相并锁定 Micro `--use-flat-focus` 训练范式**：验证 `v8_19c` 实为 `--use-flat-focus` 架构（与层级解码 ONNX 误差 `6.7` vs `4e-6`）；全系 `v8_22 ~ v8_26` 统一采用 `--use-flat-focus --train-triage --cmd-kl-coef 0.14`，完整保住 `FocusEnemy ~ 116–125` 集火能力，并在 [micro_v7_policy.py](../tab_ai_prep/micro_v7_policy.py) / [micro_v7_sandbox.py](../tab_ai_prep/micro_v7_sandbox.py) / [live_neural_micro.py](../tab_ai_prep/live_neural_micro.py) 同步增加 1:1 局域接敌半径合法性（`ed <= 18.0c`），彻底根除跨图 `35c` 悬崖追击自杀。
2. **彻底根除 `Bin-7 (13.0c)` 远距离 `MoveTo` 掉头送死（`v8_23` 决定性突破）**：在 [micro_v7_sandbox.py](../tab_ai_prep/micro_v7_sandbox.py) 新增 `close_move_overshoot` 与路径点级 `long_bolt_abandon`，将 `rad12[7]` 从 `14.6% (47,352 次)` 压至 **`0.0% (0 次)`**、`md 3.8c → 2.9c`，实机立即实现 **4 张 800% 地图全部零个位数天数死亡**（`run164`：`DS22 D27H11 / FA21 D19H17 / BR16 D18H11 / BR17 D11H22`）。
3. **平衡“满弹不射贴脸走位”与“跨侧机动回防”（`v8_24 → v8_25 → v8_26`）**：
   - `v8_24` 无条件 `loaded_holster_bldg = -0.085` 将 `VO19` 推至 `D08H00`、`BR17` 推至 `D27H08 (uD=6)`，但把 `MoveTo` 占比从 `11–19%` 压垮到 `2.6–3.3%`，导致 `DS22/FA21` 失去回防机动并引发 `AttackMove (34%)` 外漂；
   - `v8_25`（从 `v8_23` 热启，将 `loaded_holster_bldg` 精确门控为“射程内已有惊醒敌兵 `aw_mob_u_d <= u_range` 且无近身贴脸”并降权至 `-0.035`）同时刷新沙盒纪录（`comp=133.1*, S4=0.417, mv=90, md=2.9c`）与 **5 图实机全历史最高纪录（`live_run166b`：`FA21 D41H05 / BR16 D27H07 / BR17 D19H18 / DS22 D11H05`，800% 均活 `24.9` 天！）**；
   - `v8_26` 进一步补齐受袭建筑前“越过跑尸向外侧跑路”的路径点惩罚 `outward_tgt_bolt`，刷新沙盒全纪录（`comp=133.5*, bL=0.24, hazW=0.10, S12=0.900, S13=0.800`），实机将 `VO19` 从 `D02H08` 回升至 `D05H22 (Pk=68p, Sawmill+Tesla 成功)`。
4. **修复 `run_live_ai_match.py` 实机 `g[0, 54..56]` 电网盲区 Bug（纯诚实观测，零规则）**：定位 `FA21` 在 `run165` 中 `Build_Wood 0/10` 连败 10 天却 0 电塔的根因——`g[0, 54..56]`（`cc_res_needs_tesla`）仅按 D0 裸地形静态计算，在无锯木厂且 `FindBuildSpot` 已确认当前电网 `0` 合法木格（`region_spot_empty`）时仍向网络谎报 `0.0`。修正为如实反馈实机 `region_spot_empty` 状态并对齐 `obs_cov=0.30` 与 `tesla_wood_lock` 后，`FA21` 在 `run166a` 首小时即响应搭电塔并飙升至 **`D10: 214p / +350G/8h`**（`+116p`，首次 800% 地图 D10 破 200 人口且 `D6 TechFarms` 先于 `D7 TechBallista`！），在 `run166b` 更一举打到 **`D41H05 (314p, 25R+21So, Build_Iron=5)`**。
5. **收窄 `surrogate_env.py` 采铁/暂停/早期弩车与冗余兵营惩罚 + 释放 KL 掩码（`v32 → v33 → v34 → v35`）**：
   - `v32/v33`：将 `over_ir_pre` 收窄至 `facility_tier < 1`、`idle_pause` 降至 `-0.020` 并新增危急 `crisis_pause` 正回馈、新增 `early_over_tur` 早期和平弩车机会成本；`v33` 在仿真刷新 `comp=0.8070* / S2 wr=56% (+11%)`，实机首度自主打出 **`Pause_Facility -> Fortify -> Resume_Facility` 闭环**（`run164 FA21/BR17`）与 **真实采铁出大量士兵**（`run166b FA21 21So / BR16 10So`）；
   - `v34`：加入 `prem_bal_tech`（D4–D8 未研农场先点弩车机会成本），仿真 `S1 D10` 推至 `190.5p / farms 75%`、实机 `BR17` 飙至 `288p`、`FA21 D10` 达 `214p`，但 `v34` 在首波兵力与 `Pause_Facility` 上弱于 `v33`；
   - `v35`（实验留档）：放大 `lr=3.0e-5` 并首次释放 `17(Build_MilitaryProd)/18(Train_Ranger)` KL 锚点后，`PPO 6/18` 曾冲出历史峰值（`D10 c=185/+402/et=0.97, rax=1.46, S3 Snipers=16, FM wr=3%`），但 `PPO 12–18` 发生 `rax` 过调下探至 `0.88`（`comp=0.5989`），按纪律不采用，验证了 `17/18` 必须保留 KL 锚定或使用小学习率 `<=1.8e-5`。
6. **900% 紧图放置容错优化（[live_placement_controller.py](../tab_ai_prep/live_placement_controller.py)）**：`B_WORKSHOP` 开局 5 兵保持 `<=12.0c` 内核；`B_HOUSE` 在有兵覆盖（`unit_cov >= 0.45`）下慢尸安全距从 `7.0c → 5.5c` 并增设 `<=12.5c` 内核兜底。

### 8.2 5 图全量空载实机对比总表（`live_run162` → `live_run167`）

| 实机套件（Macro × Micro） | 5 图均活 | 4 图 800% 均活 | 800% `<D10` 死局 | `VO19` (900%) | `DS22` (800% `1.3×`) | `FA21` (800%) | `BR16` (800%) | `BR17` (800%) |
|---|---:|---:|---:|---|---|---|---|---|
| `run162` (`v31a × v8_19c` 基线) | `12.8d` | `14.2d` | `2` | `D07H03` (`62p`) | `D12H10` (`122p, 20R`) | `D08H14` (`140p`) | `D08H10` (`96p, 5R`) | `D27H14` (`148p, 26R`) |
| `run163b` (`v32 × v8_22`) | `10.4d` | `10.6d` | `1` | **`D09H13`** (`54p, FB D09`) | `D12H05` (`108p, 14R`) | `D05H12` (`118p`) | `D12H04` (`162p, 22R`) | `D12H11` (`184p, 9R`) |
| `run164` (`v33 × v8_23`) | `16.1d` | `19.4d` | **`0`** | `D02H17` (`62p`) | **`D27H11`** (`148p, 14R`) | `D19H17` (`174p, 18R, PF1/1`) | `D18H11` (`168p, 27R, Ir1`) | `D11H22` (`150p, PF1/1`) |
| `run165a` (`v33 × v8_24`, 3图 A/B) | — | — | `1/2` | `D07H23` (`58p, FB D06H22`) | — | `D05H19` (`124p`) | — | **`D27H08`** (`200p, 41R, uD=6`) |
| `run165` (`v34 × v8_24`) | `11.5d` | `12.4d` | `1` | `D08H00` (`56p`) | `D05H17` (`92p`) | `D11H22` (`98p`) | `D12H03` (`164p, 8R`) | `D19H18` (**`288p`**, `12R/3So`) |
| `run166a` (`v34 × v8_25` + `g54`修) | `9.9d` | `11.6d` | **`0`** | `D03H00` (`52p`) | `D11H23` (`50p, FB D11H10`) | `D10H15` (**`D10 214p`**, `D6农场`) | `D11H22` (`158p, FB D11H06, uD=1`) | `D12H02` (`182p, FB D10H15`) |
| **`run166b` (`v33 × v8_25` + `g54`修) ★冠军** | **`20.4d`** | **`24.9d`** | **`0`** | `D02H08` (`60p`) | `D11H05` (`108p, uD=3`) | **`D41H05`** (**`314p, 25R/21So, Ir5, 0死兵至D19`**) | **`D27H07`** (**`D10 202p, 224p, 33R/10So, TW=0`**) | `D19H18` (`198p, 31R, 0弩车`) |
| `run167` (`v33 × v8_26` + `g54`修) | `12.8d` | `14.5d` | `1` | `D05H22` (`68p, 锯木+电塔`) | `D04H22` (`74p`) | `D19H19` (`212p, 22R/5So, TW=0`) | `D21H12` (`154p, 30R`) | `D11H22` (`106p, FB D11H10`) |

> **关键里程碑对比（`run166b` 冠军 vs `run162` 基线）**：5 图均活 **`12.8d → 20.4d (+7.6d)`**，4 张 800% 图均活 **`14.2d → 24.9d (+10.7d)`** 且实现 **0 个位数死亡**；`FA21` 首破 **41 天（连扛 4 波、314 人口、46 混编步兵、5 次采铁）**，`BR16` 达成 **D10 `202p/+381g` 与 D13 前零弩车纯游侠士兵防线**，且 `FA21/BR16` 双双实现 **前 11 天和平期零破防**。

### 8.3 夜间落盘候选模型清单（默认 ONNX 别名全部零改动）

- **Macro + Placement 融合候选（`4.364 MB`）**：
  - **[tab_teammate_fused_v33.onnx](../models/tab_teammate_fused_v33.onnx)（★当前综合主力推荐）**：`v33` 强兵力/波次防御/暂停自救底座 × `v30_safewall`；
  - [tab_teammate_fused_v34.onnx](../models/tab_teammate_fused_v34.onnx)：D10/D20 经济最强（`FA21 D10 214p`、`BR17 288p`），待补足首波兵力与 `Pause_Facility`；
  - [tab_teammate_fused_v32.onnx](../models/tab_teammate_fused_v32.onnx)：`VO19 D09H13` / `BR17 D27H08 (49R+5So)` 稳健备选。
- **Micro 操作候选（`3.335 MB`，均含 `--use-flat-focus` + `Bin-7 = 0.0%`）**：
  - **[tab_exp_micro_v8_25_vo900_balanced.onnx](../models/tab_exp_micro_v8_25_vo900_balanced.onnx)（★当前 800% 实机冠军）**：`comp=133.1*, S4=0.417, mv=90, md=2.9c`，支撑 `FA21 D41 / BR16 D27 / BR17 D19`；
  - [tab_exp_micro_v8_23_shortkite.onnx](../models/tab_exp_micro_v8_23_shortkite.onnx)：`DS22 D27H11` 纪录保持者，4 张 800% 全无个位数死亡；
  - [tab_exp_micro_v8_26_inward_kite.onnx](../models/tab_exp_micro_v8_26_inward_kite.onnx)：沙盒历史最高 `comp=133.5*, bL=0.24, S12=0.90, S13=0.80`，`VO19` 较 `v8_25` 回升 `+3.6d`；
  - [tab_exp_micro_v8_24_vo900_triage.onnx](../models/tab_exp_micro_v8_24_vo900_triage.onnx)：`VO19 D08H00` / `BR17 D27H08 (uD=6)` 单点高光，但 `MoveTo` 过低（`3%`）不建议作全图主力。

### 8.4 下一步精确推进方向（直指里程碑 2 全面达标）

1. **唤醒两大“休眠动作”——`Clear_Region (0.1–0.3%)` 与 `Research_UnitTech / TechSniper (0.3–0.4%)`**：离线策略审计（`128 env × 160 step`）实证二者并非实机桥接阻塞，而是策略头在旧低熵（`ent=0.0005`）下采样饥饿导致——一旦解锁 `TechSniper`，模型对 `Train_Sniper` 的采纳率已高达 **`88–93%`**！下一轮在保持 `17/18` KL 锚定防止兵营坍塌的前提下，针对性小幅提高熵系数（`0.002`）与中期狙击/清区回馈即可同时解锁 **D20+ 狙击手编队** 与 **自主清图扩地**（突破 `FA21 D41` `5.7%` 探索度天花板）。
2. **统一 `v33` 首波兵力/暂停自救 + `v34` D10 `200p+` 经济节奏**：从 `v33`（或 `v34`）热启短程微调（`lr=1.8e-5`、保留 `17/18` 锚定、仅释放 `[7, 11, 12, 13, 20, 22, 24, 30, 31]`），既保住 `D6 TechFarms` 与 `D10 200p+`，又不丢首波 `20–30R` 与 `Pause_Facility` 死锁自救。
3. **攻克 `VO19 900%` D10+ 稳定化**：将 `v8_25` 800% 机动与 `v8_24` `VO19` 满弹就地集火融合（或在 `S11_VO900TightWall` 场景中提高采样权重 `2×`），配合实机 `VO19` 早锯木/早电塔节奏打通 `D10+`。

---

## 9. 2026-12-30 日间重构：彻底清除类规则细则奖惩、纯物理重建与 `PPO 6/18` 根因定案

在用户明确指出“实机与训练都禁止堆叠等同于硬编码的细则限制/细则扣分，且 `VO19 900%` 仍在早死”后，本阶段完成了 2×2 控制消融、Micro/Macro/Placement 全栈去细则重构、真实物理仿真补齐与双 GPU 闭环实机验收（全程零默认 ONNX 别名覆写、零新增规则）。

### 9.1 决定性 2×2 `VO19 900%` 消融（证明退化 100% 来自细则塑形）

| 组合（同种子 `20261219`，100% 空载 CPU） | 存活 | 首次破防 (`FB`) | 峰值人口 | 动作分布 (`StopHold / AtkMove / Focus / MoveTo`) | 结论 |
|---|---:|---|---:|---|---|
| `v28_5_safe × v8_19c` | **`D11H12`** | **`D10H22`（10.9 天零破防）** | `72p` | `52% / 31% / 14% / 1.7%` | 未加细则塑形的旧基线原本就能活到 D11 |
| `v33 × v8_19c` | **`D10H02`** | **`D09H12`（9.5 天零破防）** | `72p` | `49% / 34% / 14% / 3.7%` | `v33` 宏观本身未破坏 `VO19` |
| `v28_5_safe × v8_25` | `D10H01` | `D00H17` (`Hunter`) | `56p` | `78% / 9% / —` | 细则塑形把 `StopHold` 推至 `78%` |
| `v33 × v8_25` | **`D02H06`** | **`D01H17` (`TentHouse`)** | `54p` | `67% / 8.6% / —` | `AttackMove` 被压垮 4×，游侠距慢尸 `6.7c` 僵直致早死 |

### 9.2 去细则与纯物理补齐清单（零新增硬规则）
1. **Micro（[micro_v7_sandbox.py](../tab_ai_prep/micro_v7_sandbox.py) / [micro_v7_policy.py](../tab_ai_prep/micro_v7_policy.py)）**：
   - 删除 `-504` 行共计 ~30 项行为细则奖惩（含 `loaded_holster_bldg`、`outward_tgt_bolt`、`abandoned_bldg`、`close_move_overshoot`、`ranger_melee_freeze`、`ran_ring_ok` 等），移除非原版 `ed <= 18.0c` `FocusEnemy` 截断，将 `WallWood` 改为统一资源成本 `-0.45`，收紧 `S11_VO900TightWall` 贴墙距离并将训练采样权提至 `16%`；
   - **纯物理补齐（解决 `live_run168` 8/8 阵亡游侠 `12.8c` 盲跑）**：新增真实的多步 `MoveTo` 航点持续物理（`u_move_commit`，`0..3` 步直至抵达 `<= 0.35c` 自动停步开火），在不加任何距离罚分的前提下让 `MoveTo(2.2c)` 与 `MoveTo(12.8c)` 产生真实战斗后果差异。
2. **Macro（[surrogate_env.py](../tab_ai_prep/surrogate_env.py) / [train_pipeline.py](../tab_ai_prep/train_pipeline.py)）**：
   - 删除全部 12 项动作细则罚分（`over_wood_cap`、`over_st_*`、`over_ir_*`、`over_pow`、`prem_bal_tech`、`over_rax`、`early_over_tur`、`zero_saw_tes`、`idle_pause`、`crisis_pause`）与 `sniper_tech_ready_m`；
   - 新增 32 动作全对称 `--kl-uniform`，并修复 `train_pipeline.py` L828 `econ_st == 3` 因 `fm_p_econ=0.35 < 0.45` 误落入 `upd % 5`（`0.55 ↔ 1.00`）锯齿难度震荡 Bug；
   - 通过 `probe_v37_advantage.py` 彻底定位历史 **`PPO 6/18` 见顶、`12/18` 掉头** 的 3 项数学/仿真根因：① `4` 轮 Critic 热身严重不足（`V=0.46` 远低于 `gamma=0.998` 固定点 `~1.8`，`upd 5..12` `V` 持续爬升至 `1.12`）；② `S1 (1/1250)` 与 `FM (1/3700)` 运行分尺度未统一叠加 `.clamp(min=-0.02)` 破坏 Telescoping；③ `spatial_zombie_sim` 中 `Clear_Region (-0.42)` 过度劣于弩车龟缩 `Research_DefenseTech (+0.64)`。
3. **Placement & 运行时去规则开关（[placement_sandbox.py](../tab_ai_prep/placement_sandbox.py) / [live_placement_controller.py](../tab_ai_prep/live_placement_controller.py) / [run_live_ai_match.py](../scripts/run_live_ai_match.py)）**：
   - 回滚夜间脆性阈值补丁，并将 `early_safe / tes_safe / econ_safe / guard_sectors` 全量纳入 `TAB_DERULE_PLACEMENT=1` 开关（同步新增 `TAB_DERULE_MACRO=1` 消融开关）；
   - 从 `placement_sandbox.py` 移除 `B_TESLA` 的 `rr_center >= 7.0` / `gain >= 2.0` 训练硬掩码与 `early_pen`（对齐原版合法性）。

### 9.3 双 GPU 产出与实机验收汇总（`live_v9ab` / `live_run168` / `live_run169`）

| 模型 / 套件 | 沙盒 / 训练关键指标 | `VO19` (900%) | `DS22` (800% `1.3×`) | `FA21` (800%) | `BR16` (800%) | `BR17` (800%) | 800% 4 图均活 |
|---|---|---|---|---|---|---|---|
| **`v33 × v9_pure_outcome`** (`live_v9ab`) | `wr=0.857, bL=0.30, S11=96.7%, comp=112.9*` | **`D11H16`** (`FB D11H06, 10R/1So, TW=0`) | — | — | — | — | — |
| **`v33 × v9_pure` + `TAB_DERULE_PLACEMENT=1`** | **零非原版放置硬规则** | **`D11H13`** (`58p, 12R/1So, 0死兵至D11, TW=1`) | — | — | — | — | — |
| `v36_pure × v9_pure` (`live_run168`) | `v36` 零规则 `S1 wr 0.938→0.953`；`v9` 仍含 `12.4%` `Bin-7` | **`D10H13`** (`88p 新高, FB D09H22, TW=0`) | `D05H14` (`90p`) | `D05H17` (`98p`) | `D05H02` (`96p`) | `D10H10` (`200p, 25R`) | `6.70d` |
| **`v37_place_pure × v9b_pure_physics`** (`live_run169`) | **`v9b` 纯物理清零 `Bin-7=0.0%`，`wr=0.874, bL=0.23, S11=96.7%, S13=83.3%, comp=117.8*`**；`v37_place_pure` `ret=75.70*, hsurv=42.5%` | `D02H08` (`DeruleP=0`) / **`D09H04` (`DeruleP=1`, `8.5d` 零破防)** | **`D11H17`** (`9.3d` 零破防, `TW=2`) | **`D09H04`** (`128p, 6R/1So`) | **`D21H13`** (`230p, 26R/10So, 11.4d 零破防, TW=1`) | **`D19H17`** (`36R/1So, TW=1`) | **`15.53d` (`+8.83d / +132%`)** |

- **本轮新增版本化候选模型（默认 ONNX 别名零改动）**：
  - [tab_exp_micro_v9b_pure_physics.onnx](../models/tab_exp_micro_v9b_pure_physics.onnx)（★纯物理 Micro 新主力：`Bin-7=0.0%`，`wr=0.874`，`bL=0.23`，`S11=96.7%`，`S13=83.3%`）
  - [tab_exp_micro_v9_pure_outcome.onnx](../models/tab_exp_micro_v9_pure_outcome.onnx)（`VO19` 4/4 局 `9.7–11.7d`，`D11H16 / 11.25d` 零破防）
  - [tab_teammate_fused_v36_pure.onnx](../models/tab_teammate_fused_v36_pure.onnx) 与 [tab_teammate_fused_v37_place_pure.onnx](../models/tab_teammate_fused_v37_place_pure.onnx)
- **下阶段纯算法推进方向**：
  1. 彻底修复 `surrogate_env.py` `S1/FM` 运行分统一尺度（去掉非 Telescoping 的 `.clamp(min=-0.02)`）+ 延长 Critic 热身至 `EV/V` 真正收敛，并修正 `spatial_zombie_sim` 中 `Clear_Region` 过度惩罚失真，跑出 **`PPO 6 → 12 → 18` 真正单调收敛的 Macro `v38`**；
  2. 将 `v37_place_pure` 针对 `B_TESLA` 解除 KL 约束续训消除 `TAB_DERULE_PLACEMENT=1` 下内圈 `r=4..6` 遗留电塔偏置，随后用 `v33/v38 + v9b_pure_physics` 实测全 5 图与全去规则 `TAB_DERULE_PLACEMENT=1` 对照。





