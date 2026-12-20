# 05 — 宏微协同优化与长视野远视规划（暂缓项归档）

> **创建日期**：2026-12-16 ｜ **关联文档**：[`04_VANILLA_LEDGER_AUDIT.md`](04_VANILLA_LEDGER_AUDIT.md) / [`02_SIM_TO_REAL_GAP_AND_MOD_EXPANSION_ROADMAP.md`](02_SIM_TO_REAL_GAP_AND_MOD_EXPANSION_ROADMAP.md) / [`03_NEURAL_SPATIAL_PLACEMENT_DESIGN.md`](03_NEURAL_SPATIAL_PLACEMENT_DESIGN.md)
> **目的**：记录**经论证有高价值、但当前不宜与“全量精确账本修复 + `v10` 整局基线训练”同时改动**的优化项，避免一次性叠加过多变量导致归因困难或破坏已有 `v10_s1` 权重迁移。

---

## 1. 宏观与操作层（Micro）3 层协同优化

### 1.1 核心动机（为何不硬编码“早采石早兵营”）
- 在高难度原版（如 900%）中，只要能守住且不被空间卡死，前期**零石零兵营**本身是理论最优（Run 16 已实测靠初始 5 兵连过前两波，Run 19 也靠初始 5 兵满血过 Wave 1 并在 Day 12 爆至 `234` 人口）。
- 由 [`../data/vanilla_zxrules_full.json`](../data/vanilla_zxrules_full.json) 确认：`Ballista`（`500G/20W` + 科技 `700G`）、`TrapStakes`（`30G/3W` + 科技 `300G`）、`WallWood`（`10G/3W`）**全部零石零兵营**；真正限制“零石”的是 `Market / WareHouse / StoneWorkshop`（各 `40S`）和清图扩地速度。
- 当前问题的根因是宏观与操作层**解耦**：[`surrogate_env.py`](../tab_ai_prep/surrogate_env.py) 中的 `UNIT_FLOOD_BTK_PER_HOUR` 与漏怪概率 `p_leak` 为写死常数，宏观并不知道下游操作层的真实兜底上限。

### 1.2 三层分层协同路线（不拖慢宏观 GPU 吞吐）
1. **第 1 层：离线能力画像（Micro Capability Surrogate）+ 强度条件化**
   - 用 [`micro_sandbox.py`](../tab_ai_prep/micro_sandbox.py)（配少量实机切片校准）对当前操作层做网格压测：
     - 输入：`兵力配比 × 豁口数/是否封墙 × 是否有弩车/木桩 × 敌军规模与速度 × 守卫半径`
     - 输出：`守住率 p_hold`、`预期战损`、`单位时间清图推进速度`、`漏怪率 p_leak`
   - 用极轻量查表 / 小 MLP 替换 `surrogate_env.py` 写死战力/漏怪常数。
   - 训练宏观时对操作强度向量 `m_skill`（风筝效率、单兵覆盖豁口数、漏怪容忍度）做域随机化并作为条件输入喂给宏观，使宏观根据实际微操实力动态决定“贪多久”，后续换新版微操模型无需重训宏观。
2. **第 2 层：交替协同迭代（Bi-level Alternating Co-Training）**
   - **宏观 → 微操**：冻结最贪的宏观策略，采集低兵力高压残局（如“Day 10–20：4 弓手 + 1 士兵 + 4/5 封墙 + 1 缺口，同时防游荡怪、拉扯 Wave 2 并外推清出第 3 座电塔空地”），导入 [`micro_policy.py`](../tab_ai_prep/micro_policy.py) / [`train_micro_experiment.py`](../scripts/train_micro_experiment.py) 专训（奖励重点：少兵零漏怪 + 零建筑感染 + 安全外扩面积）。
   - **微操 → 宏观**：操作层变强后重跑第 1 层压测表写回 `surrogate_env.py`，宏观自动在新的安全边界内多贪经济；若某图 4 弓手外推速度归零，宏观则会为抢扩张空间主动补石/补兵营。
3. **第 3 层：实机在线压力回传（需新增观测位）**
   - 由 [`live_tactical_micro.py`](../tab_ai_prep/live_tactical_micro.py)（或未来神经微操模型）每步向上汇报 3~4 个轻量标量：`unwalled_gap_load`（未封墙豁口数 / 可用静音弓手数）、`micro_stress`（近 `4h` 受击退避、应急秒拆与交火占空比）、`push_stall_h`（外扩停滞小时数）、`micro_v_margin`（神经微操 critic `V_micro` 估值）。

- **触发时机**：待精确全账本下的 `v10` 整局 `W2 → W6 → Full` 基线跑稳并完成一次实机复验后立项。

---

## 2. 长视野远视规划深化（双时间尺度 Critic 等）

- **当前实测尺度**（`dt = 4h` / `6` 步/天）：
  - 旧 `γ = 0.995, λ = 0.95, H = 96`（16 天）：GAE 直接半衰期 `2.05` 天，理论折扣半衰期 `23` 天，Day 80 → Day 0 仅剩 `9.02%`。
  - **本轮已立刻开放的参数**：在 [`train_v9_fused_pipeline.py`](../scripts/train_v9_fused_pipeline.py) 中暴露 `--gamma` 与 `--gae-lambda`（下一轮正式整局训练先试 `--gamma 0.998 --gae-lambda 0.97 --macro-horizon 160`，将半衰期拉到 `57.7` 天、Day 80 → Day 0 提至 `38.3%`）。
- **暂缓的架构级改动**：
  1. **双时间尺度 Critic**：保留 `γ = 0.995` 负责 `15~30` 天高敏锐度运营，同时在 [`model_gat.py`](../tab_ai_prep/model_gat.py) 的 Critic 旁增加一条 **`γ = 1.0` Monte-Carlo 终局胜率/得分辅助头**（直接用整局真实胜负与官方得分监督），避免终局信号被指数折扣压扁。*（待本轮 `γ = 0.998, H = 160` 实测完再决定是否引入。）*
  2. **Stage B 选址跨街区长视野**：当前选址 `H = 56` 栋、`γ = 0.99`（GAE 半衰期 `11.3` 栋，折扣半衰期 `69` 栋），足以规划 2~3 市场/银行房区，尚无法统筹 300 栋后的终局外圈防线。
  3. **训练/实机决策步长统一**：训练为 `4h/步`，实机 [`run_live_ai_match.py`](../scripts/run_live_ai_match.py) 为 `2.2h/步`（前馈网络不受合法性影响，仅略增 `Wait_SaveGold` 次数）；后续可视情况对齐为同一 `dt` 或把 `dt_since_last_decision` 注入观测。

---

## 3. 暂缓的重型原版规则细化（需改动动作空间或实体级追踪）

本轮已把 `vanilla_zxrules_full.json` 中的**全部精确耗时、维护费（含竣工起算与 `PowerPlant` 耗木）、3 项主题系数、升级差价、市场卖出汇率、仓库/市场/银行/工程中心真实建造成本与门槛、兵营单队列、防御塔工人与 `OilProduction` 门禁**同步进 `surrogate_env.py`。以下细项需新增动作 ID 或高成本空间追踪，暂留后续：

| # | 项目 | 原版机制（实机/反编译确认） | 本轮等效处理 | 暂缓原因 |
|---:|---|---|---|---|
| 1 | `WareHouse / Market / Bank / AdvancedUnitCenter` 独立建造动作 | 各自随时可按需建造多座（如多座 `WareHouse` 扩仓、早 `Market`） | 按与实机一致的顺序复用 `ACT_BUILD_TECH_FACILITY` 与 `ACT_BUILD_MILITARY_PROD` | 避免破坏 `NUM_MACRO_ACTIONS` 与 `v10_s1` 权重迁移 |
| 2 | `Market` 实机自动买入与多市场递减汇率 | 1 市场买入 `20/40/80/160G`，每多 1 市场 `-5%` | 关闭代理里 `2.3×–4.2×` 过便宜的假自动买入（实机驱动亦无此接口） | 需先在 `ControlServer.cs` 与 `run_live_ai_match.py` 接入原生买卖指令 |
| 3 | 增益建筑局部半径 | `WareHouse +20%`、`Bank +30%`、`Market -20%` 仅对半径内建筑生效 | 使用保守等效覆盖系数（`1.08 / 1.12 / 0.90`）替代夸张全局 `1.20 / 1.30 / 0.80` | 代理层为区域聚合图，无单建筑 2D 坐标 |
| 4 | 缺粮 2× 维护费与负金连续 2 跳逃兵 | `ArmyFoodPenaltyCost` + `NTurnsWithNegativeGold >= 2` 按欠款解散单位 | 保留现有轻量惩罚 | 触发率极低，待主账本稳定后补齐 |
| 5 | 完整 `127` 位市长池随机抽样 | 按 4 档（`40/33/27/26`）从 `ZXMayor.All` 抽 2 选 1 | 保留精简均衡版 4 档 2 选 1 | 需把 `Mods` / `IDBonusEntities` / `IDBonusTechnologies` 全部接入观测与状态 |
| 6 | 主题特殊修正 | `AL` `RunSpeed × 0.8`、`DS` `WatchRange × 1.1`、`Earth/Grass/TreesFoodFactor` | 保留既有 `energy_mul` 与 `noise_mul` | 影响相对次要 |
| 7 | `MillIron / AdvancedFarm / AdvancedQuarry`、`TheInn` 与其余 5 座奇观 | 各自完整建造成本、升级差价与 `ScorePoints` | 保留基础链 + 精确化 `TheGreatTelescope` 分期 | 需扩展动作空间与实机驱动对应逻辑 |

---

## 4. 双尺度宏观-选址耦合与僵尸泛洪阻挡沙盒（2026-12-17）

### 4.1 为何不把 2D 选址直接塞进宏观全图端到端 PPO
- **吞吐量坍塌**：当前宏观 `surrogate_env.py` 是 24 节点图拓扑，单张 `RTX 4070 SUPER` 跑 `512` 并行局仅 ~`30s/update`；若每步改为在 `256×256` 栅格上跑 2D `SpatialPlacementUNet` 联合步进与反向传播，显存与算力开销将放大 **`8~15×`**。
- **信用分配稀释**：一局约 `480` 个宏观决策与 `300+` 栋单建筑坐标耦合后，Day 1 的 1 顶帐篷坐标与 Day 80 胜负之间的方差放大约 **`1000×`**，单卡极难收敛。
- **已验证结论**：维持**双尺度解耦 + 宏观 `ctx [128]` 残差桥接**，并通过下述“真实僵尸泛洪阻挡沙盒 + 两尺度交替联合微调”把长期经济与防守结果真正闭环。

### 4.2 本轮已落地的选址沙盒与实机修复（`v11_place2`）
1. **彻底移除预设 `choke_band` 奖惩**（[`placement_sandbox.py`](../tab_ai_prep/placement_sandbox.py)）：
   - 删除经济建筑踏入 `choke_band` 的 `-1.6` 预设扣分、旧 `B_WALL` 贴 `choke_band` 刷分与旧 `B_TOWER` 预览加分；`choke_band` 仅作为通道 `22` 的被动地形几何观测保留。
   - **GPU 向量化二维僵尸泛洪破防模拟（`_simulate_zombie_breach`）**：在每局**中盘（`wave_power=0.72`）**与**终局（`wave_power=1.00`）**各执行一次 **N/S/E/W 四向单波堆叠（`[K×4, 48, 48]`）**的 4 邻域（禁止斜角穿缝，贴合原版）双通道传播——利用 Bellman-Ford 最大存活率对波源并集的分配律，一次传播同时得到原版单向波存活/封口率（`dir_cc_surv / dir_sealed_frac`，封死 1 个隘口即获平滑正向反馈）与四面合围终极波结果（`cc_survived / sealed_house_frac`）：
     - 通道 1（二值自由寻路可达性）：从 `48×48` 四条外边与 `zombie_heat > 0.35` 对应象限出发，被 `static_blocked | b_wall` 阻挡，精确测算 `dir_sealed_frac` 与 `sealed_house_frac`（悬空墙或留 1 格豁口即全线渗漏）。
     - 通道 2（Bellman-Ford 血量-塔伤-墙阻衰减）：步进衰减 `0.018 + 0.040 * tower_cov`，过墙消耗 `0.32 + 0.38*(tc>=1) + 0.16*(tc>=2)`（单塔无法单独守住 1 格豁口，必须封墙配合塔火形成强协同）；触及民房即触发感染（含 2 格无塔覆盖溅射）。**已移除独立空 CC 存活奖（`upd 50` 实测曾诱发“用墙和 4 塔把 5×5 空 CC 包成小盒子、放任 60 户全灭”的经典 reward hack）**，改为：`cc_survived * surv_h_frac`（仅按幸存民房比例计分）+ `dir_surv_h_frac` + `0.65×四向单波平均 + 0.35×终极波` 幸存经济，并对 `has_cc=1` 的 `B_WALL` 同步施加 `rr >= 7.5` 贴 CC 禁区。
   - **整线锚定拉墙（`_expand_anchored_wall_lines`）**：`B_WALL` 从“5 个孤立 1×1 方块”升级为 **9 次整线锚定封口**——仅当两端同时抵死真实地形或已有墙体/城门且不穿过既有建筑/农田时整线展开（跨度 `<= 18`，匹配真实地图 `CC` 周边 `6–18` 格隘口分布：实测 `203` 张留出图上 `CC` 可封口率由 `span<=12` 的 `15.7%` 提至 `span<=18` 的 `43.1%`），否则仅落 1 格且无法封死；按真实墙体格数扣除 `-0.08/格` 材料成本。
   - **高密高竞争房区队列**：将 `MAX_SEQ_LEN` 由 `58` 提至 `108`（单局 `85~103` 栋，其中民房 **`52~68` 栋**，配合 `6~8` 农场与 `4` 电塔），真正填满 `r=13` 市场+银行双光环（`~530` 格）与封墙内安全区，令散乱摆法在物理上爆满/被挤出安全区而被自然淘汰。
2. **实机坐标/黑雾/拉墙 5 项根因修复**（[`live_placement_controller.py`](../tab_ai_prep/live_placement_controller.py) / [`placement_dataset.py`](../tab_ai_prep/placement_dataset.py) / [`run_live_ai_match.py`](../scripts/run_live_ai_match.py)）：
   - 对齐 C# `GameBridge.ResolveBuildCellArea` 的 `Rectangle.Truncate(pos - size * 0.5f)` 截断规则，并将 `AiLocalGrid48Tool` 整数查询网格对齐 `BatchPlacementSandbox` 锚点（消除 `1×1/2×2/3×3` 全部 `1` 格偏移）。
   - 分离 `real_blocked = explored & (...)` 与未探索黑雾，不再把黑雾当作实心山体；近 CC 偏移探测窗以**真实本地 CC 坐标**作为 `compute_choke_band` 与 `dist_map` 圆心。
   - 移除 `ACT_FORTIFY_CHOKEPOINT` 将未供电远隘口硬拉回 `11.0` 格房区内部的逻辑，改为在动作掩码与执行端校验真实电网覆盖，并通过 `find_anchored_wall_line` 仅在两端锚定真实地形/墙体、不穿建筑且距 CC `>= 9` 格时下发整线城墙。
   - 对民房/市场/银行/工坊/仓库/兵营增加纯图拓扑 4 邻域 BFS（`_flood_fill_inside_walls`）：当 CC 周围存在已封口城墙时，不再把民房落到城墙外侧僵尸区（未封口时不拦截）。

### 4.3 后续：双尺度轻量交替联合微调（待 `v11_place2` 实机验收后排期）
- **选址 → 宏观（回传空间效率）**：统计新版选址模型在各主题图上的真实 `dual_cov_pct`（双光环覆盖率）、`mean_farm_food` 与每座隘口实际 `sealed_house_frac` / `wall_tiles`，替换 `surrogate_env.py` 中写死的 `1.08 / 1.12 / 0.90` 增益系数与固定封墙成本，使宏观知道“哪张图值得早拍市场银行/哪些窄口值得 1 段木墙封死”。
- **宏观 → 选址（真实长局残局与 `ctx` 采样）**：在 `v12` 宏观训练的周期检查点中采集真实 `ctx [128]` 与建筑建造顺序（含“早 Market / 晚 Bank / 多电塔先推 / 缺石无兵营”），在 `train_v9_fused_pipeline.py` 中以每轮 `100` 步宏观 + `60` 步 Stage B 的节奏做轻量交替微调；必要时在宏观 `VanillaCoopGraphPolicy` 上仅放开最后 1 层共享投影做极小学习率（`5e-6`）联合适配，兼顾远视规划与单卡吞吐。

---

## 5. 分层全局蓝图（Path B → A，Stage B1 完成，2026-12-17）

### 5.1 架构与零偷看边界
- **核心思路**：将“400 栋单建筑远视规划”拆为两层——**顶层全图持久蓝图 `MasterBlueprint`（`T1 → T2 → T3`）** + **底层 `48×48` 局部填充网络**。先在空静态地形上完成 **Path B（`OracleBlueprint`）**，通过统一数据无关接口 `MasterBlueprint.rasterize_patch_channels(x0, y0, size=48) -> [5, 48, 48]` 驱动 B2 局部选址与 B3 宏观感知，后续只需在同份 `oracle_blueprints.npz` 上蒸馏 **Path A（迷雾诚实 `FogBlueprintStudent`）** 即可无缝替换。
- **严格零偷看**：[`oracle_blueprint.py`](../tab_ai_prep/oracle_blueprint.py) 仅读取 `terrain / objects / playable / command_centers / oil_sources`，**绝不读取 `zombies / bosses / doom_buildings`**（已由单测 [`test_oracle_blueprint.py`](../tests/test_oracle_blueprint.py) 篡改三项后逐字节断言一致）。
- **5 通道接口契约**（对齐局部裁剪 `[x0:x0+size, y0:y0+size]`，`float32 ∈ [0, 1]`）：
  - `ch0`：`planned_city_aura`（`M_i ∩ B_i = 1.0`，`M_i ∪ B_i = 0.5`）
  - `ch1`：`planned_wh_aura`（`W_i` `r=13` 覆盖 `= 1.0`）
  - `ch2`：`reserved_core_slots`（`M_i / B_i / W_i` 精确 `3×3` 预留核心）
  - `ch3`：`planned_farm_zone`（不重叠规划农田的 `6×6` 耕作环）
  - `ch4`：`planned_wall_line`（`T1 / T2` 精确 `1×` 全局最小割城墙线）

### 5.2 求解管线与 B1 验收数据（239 张真实全图 / 516 个基地槽位）
- **核心算法**：精确 `2×` 测地距离 + `2P/3P` Voronoi 领地隔离（近邻聚拢 `d ≤ 45` 算联合外环并按中点归属分配整段隘口，分散开局严格限制在 `own_zone` 内）→ 5 相位水平/垂直精确 `2×N` 双排石屋打包（含 `≥ 2` 自由正交临街格剔除）→ 精确单建筑光环倍率（`Bank 1.30 / Market 0.80 / WareHouse 1.20`）→ `M∩B` 外不重叠 `6×6` 农田 → 覆盖农田+采矿+油井的 `W1~W3` → `3×3` 非草地工业位 → **精确 `1×` 紧致 Dinic 4 邻域 `s-t` 顶点最小割 + 直线 H/V 对齐**（`T1/T2` 城圈 `4` 格缓冲、`T2` 仓库 `r=9` 农田保护圈、`farm_zone` 权重 `2` 引导绕开良田，`T2` 复用未扩张侧 `T1` 城墙）。
- **批处理与缓存**：[`build_oracle_blueprints.py`](../scripts/build_oracle_blueprints.py) 严格沿用 [`real_test_graphs.npz`](../data/real_test_graphs.npz) 的 `191 / 48` 划分（`unmatched_test_sigs = 0`），生成 [`oracle_blueprints.npz`](../data/oracle_blueprints.npz)（`463.9 KB`，`414` 训练 / `102` 留出测试，共 `111,459` 个精确石屋锚点，最大单图墙段 `55 / 96`）与 [`summary.json`](../runs/oracle_blueprints/summary.json)。
- **全量汇总（`516` 蓝图）**：`T1` 均 `65.97` 栋（仅占草地 `14.1%`，全图均值 `32.8%`，`DS 2.6% / AL 5.4% / BR 12.8%`）、三城合计双光环 `216.01` 栋 + 单光环 `66.46` 栋、均 `27.59` 农田、稳态可养人口 `2,230`、8h 金币 `14,290`；**`T1` 精确 `1×` 4 邻域全图边界封口率 `516/516`（`100.0%`）**（均 `11.37` 段 / `41.17` 格，`H/V` 占 `54.1%`），`T2` 外扩封口率 **`503/516`（`97.5%`）**（均 `+47.12` 格）。
- **单测**：全量 `python -m unittest discover -s ai_trainer/tests -p "test_*.py"` **`35/35` 通过**（含 `test_oracle_blueprint.py` 4 项）。待用户审阅留出 PNG 后再启动 **Stage B2**。

### 5.3 Stage B2 蓝图条件选址训练与实机 Run 27（`v12_b2`，2026-12-17）
- **改动**：[`placement_sandbox.py`](../tab_ai_prep/placement_sandbox.py) 与 [`placement_policy.py`](../tab_ai_prep/placement_policy.py) 扩展至 `28` 通道（`23` 实时迷雾通道 + `5` 未遮蔽蓝图通道，同时直连至 `econ_head / defense_head` 保留 1 格精度）；支持 `load_placement_weights_compat` 从 `v11_place2` 的 `23` 通道零扩展无缝热启（第 0 步输出差 `< 1e-5`）；单局队列拉长至 `128` 步（`~75–86` 栋民房）；新增课程化蓝图鲁棒扰动（前 `6` 轮冻结骨干预热 `value_head`，前 `60` 轮无抖动对齐，第 `61` 轮起开启 `±3` 格平移抖动 `p=0.35`、`16×16` 遮蔽 `p=0.10`、整图丢弃 `p=0.06`）；[`live_placement_controller.py`](../tab_ai_prep/live_placement_controller.py) 与 [`run_live_ai_match.py`](../scripts/run_live_ai_match.py) 自动探测 `23/28` 通道 ONNX、开局求解静态 `OracleBlueprint` 并对 `T1` 住宅/市场/银行探测窗做 `0.5×CC + 0.5×M1` 居中偏移。
- **数据集**：`placement_train_patches_b2.npz`（`2,025` 切片，含 CC 中心 + `C1/C2` 整城中心 + 随机扩张）/ `placement_test_patches_b2.npz`（`305` 切片，`unmatched_test_sigs = 0`）。
- **离线训练结果**（冻结 `v12_s12_solo` 宏观，`180 × H=128 × B=128 = 2.95M` 步，`48m19s`，最佳 `upd 180/180`）：`ret` **`130.26 → 141.58*`**（对比 `Human 103.89 / Greedy 102.13`），`bp_house` `40.0% → 47.3%`，`bp_core` `2.3% → 5.4%`，`grass_encr` `25.9% → 23.4%`，`fail` `8.5% → 7.5%`，`hsurv` `49.9%`。导出 [`tab_teammate_fused_v12_b2.onnx`](../models/tab_teammate_fused_v12_b2.onnx)（`3.715 MB`，单线程 CPU `1.895–2.016 ms`），默认 alias 暂保留 `v11`。
- **实机 Run 27**（`BR/20261217`，`4×`，`--deterministic`）：开局 `1,858 ms` 生成同图蓝图；选址 `111/111 (100%, fb=0)`、`Fortify 6/18`（vs Run 26 `2/10`）、二档市长提前至 `D12`（vs `D16`）、自主起兵营训 `12` 游侠；**宏观分区显著成型**（40+ 帐篷统一收拢进南/东南 `T1` 盆地、东北草甸零侵占、工业退居西/北外缘、城芯留出矩形 `M/B` 空地），但单个帐篷仍呈偏松散 `3×3` 间距。下一步可选 **Stage B2.1**（用 `OracleBlueprint` 的 `111,459` 个精确 `2×N` 石屋锚点 + `M/B/W` 核心做 ~10 epoch BC 监督热启，再接 80 轮 PPO 微调，直接锁出笔直紧贴 `2×N` 双排与 `70–90%` `bp_core` 命中）。

### 5.4 Stage B2.1：`2×N` 合法性修复 + `Oracle-BC` 热启与 PPO 局部反超（`v12_b2_1`，2026-12-17）
- **根因定位与核心修复**：
  - **沙盒 `2×N` 双排禁令 Bug**：[`placement_sandbox.py`](../tab_ai_prep/placement_sandbox.py) 原先要求 `perim_free >= 2.5` 且 `tight_hc <= 3.5`；但原版紧贴 `2×N`（`N ≥ 3`）双排的中段 `2×2` 民房贴靠 `3` 个邻居（占 `6` 格），**恰好只剩 `2` 格自由正交临街格**，导致 `v11 / v11_place2 / v12_b2` 在沙盒内物理上无法合法拼出 `2×3+` 双排。放宽至 `perim_free >= 1.5` / `tight_hc <= 2.5` 后彻底解锁（同时仍阻断夹心第 3 排），已由 `test_housing_street_rule_blocks_sealing_and_choke_band_detects_pinch` 端到端覆盖。
  - **D4 等变棋盘/靶心 5 通道编码**（[`oracle_blueprint.py`](../tab_ai_prep/oracle_blueprint.py)，保持 `GRID_CHANNELS = 28` 不变且 `float16` 安全）：`ch0` 用 `1.00 / 0.78` 交替奇偶 `2×2` 棋盘标出精确 `house_anchors`（`0.48` 双光环街道，`0.25` 单光环），`ch2` 用 `1.00` 中心格 + `0.60` 外圈 8 格标出 `M/B/W` `3×3` 靶心，`ch3` 用 `1.00` `2×2` 农舍 + `0.50` `6×6` 耕作环；配合 `conv2d` D4 精确锚点检测（`bp_brick_pct`）与 `p=0.25` 平滑圆盘退化增强（为 Path A 留口），重切 `placement_{train,test}_patches_b2.npz`（`2,025 / 305`）。
  - **在线 `Oracle-BC` + PPO 管线**：在 `placement_sandbox.py` 中向量化实现 `oracle_expert_actions`，于 `v12_b2` 权重上先跑 `15` epoch 在线新鲜 D4 采样 BC（`32,768` 步/ep，关键类别 `3×` 权重，显存 `< 2.5 GB`），再接 `80` 轮 PPO 微调（`H=128, B=128, lr=1.2e-4, ent=0.008, critic_warmup=8, bp_aug_start=10`），总耗时 `1,735s`（`~28.9 min`，最佳 `upd 80/80`）。
- **离线对比（`305` 留出切片，[`fused_pipeline_report.json`](../runs/prod_vanilla_v12_b2_1_stageB/fused_pipeline_report.json)）**：
  - `Oracle Expert`（教师）：`ret=146.52`, `pop=142.8`, `dual=57.6%`, `hsurv=33.3%`, `grass=17.9%`, `fail=10.8%`, `wt=21.1(a=5.2)`, `bp(house/brick/core)=69.9 / 62.2 / 55.7%`
  - `Init (v12_b2)`：`ret=137.30`, `pop=196.1`, `dual=44.0%`, `hsurv=50.5%`, `grass=24.3%`, `fail=5.6%`, `bp=49.1 / 9.3 / 0.0%`
  - `Post Oracle-BC`（`15` ep）：`ret=142.51`, `pop=139.6`, `dual=55.5%`, `hsurv=32.6%`, `grass=17.6%`, `fail=6.9%`, `wt=21.3(a=4.9)`, `bp=69.2 / 51.7 / 49.6%`
  - **`FusedPPO 80/80`（`v12_b2_1`）**：**`ret=142.75*`**, **`pop=149.5`（超教师）**, `dual=48.9%`, **`hsurv=36.5%`（超教师，呈 `32.6→33.2→33.8→35.2→36.5%` 单调攀升）**, **`grass=16.9%`（优于教师）**, **`fail=6.9%`（优于教师）**, `wt=21.6(a=5.2)`, `bp=65.6 / 53.5 / 36.8%`。5 张留出对照图（`compare_patch_{000,001,024,088,150}.png`）在纵/横双轴均呈现笔直 `2×N` 双排与居中 `3×6` 双核广场。导出 [`tab_teammate_fused_v12_b2_1.onnx`](../models/tab_teammate_fused_v12_b2_1.onnx)（`3.715 MB`，单线程 CPU `1.948–2.160 ms`），默认 alias 仍保留 `v11`。
- **实机 Run 28 与后续选项**：`BR/20261217` 选址 `80/80 (100%, fb=0)`、首次实机出现紧贴 `Δ=2` 帐篷对与 `Δ=3` 单格巷道、零悬空墙；但因 Day 6 前激进铺满 `5` 座电塔顶满 `21.0` 格守卫圈且仅 `1/4` 封墙，`D08H15` 外围食物建筑遭漏怪咬破于 `Day 09 08h` 失守（详表见 [`LIVE_MATCH_TEST_REPORT.md`](../LIVE_MATCH_TEST_REPORT.md)）。下一步可选 **Stage B2.2**（KL 锚定 + `bp_shaping` 退火 + 前期电塔安全约束续训冲 `hsurv ~ 50%`、`ret 155–165+`）或直接推进 **Stage B3 / Path A**（蓝图摘要接入 `v13` 宏观 + 迷雾诚实 `FogBlueprintStudent` 蒸馏）。

### 5.5 Stage B2.2：仅经济类 KL 锚定 + `bp_shaping` 退火 + 安全早电塔（`v12_b2_2`，2026-12-17）
- **核心改动**：
  - **训练端**（[`placement_sandbox.py`](../tab_ai_prep/placement_sandbox.py) / [`train_v9_fused_pipeline.py`](../scripts/train_v9_fused_pipeline.py)）：发现 B2.1 的 `Oracle-BC` 连同 `B_WALL / B_TOWER` 一起覆盖，把 `v12_b2` 原本 `50.5%` 的 `defense_head` 拉回了教师 `33.3%`。B2.2 改为：① `--place-bc-econ-only`（`10` ep 仅监督经济类，`M/B/W` `4×` 权重，保留 `defense_head`）；② `oracle_expert_actions` 增强连片 `h_adj=3.5 / dist=-2.4` 与前期未封墙电塔紧缩；③ 沙盒新增 `bp_shaping_scale` 线性退火（`1.0 → 0.40`，评估固定 `1.0`）、前期未封墙（`step_idx < 38 & n_wall_tiles < 4`）电塔越过 `r = 13.5` 或高 `zheat` 的物理暴露惩罚、并将 `w_bp_align` 由 `0.35` 下调至 `0.15`；④ `--place-kl-coef 0.030`（退火至 `15%`）仅作用于民房/农田/M/B/W 五类经济布局的精确掩码前向 KL，**城墙/炮塔/电塔完全放开给 PPO 自由探索**；⑤ `bp_aug_start = 45`。
  - **实机执行与诊断**（[`live_placement_controller.py`](../tab_ai_prep/live_placement_controller.py) / [`run_live_ai_match.py`](../scripts/run_live_ai_match.py)）：修复 3 连拍乐观落位（`id < 0`）未同步扣除 C# `legal` 掩码的重叠格（严格保留 `Δ=2` 贴边合法）；新增 `01b_day6_prewave.jpg` 破口前全景截图与 `bp_alignment` / `live_bp_trace`（含 `tent_in_dual`、`tent_exact_brick`、`tent_flush_pairs` 与 `tesla_dists_from_cc`）；单测增至 **`37/37` 通过**。
- **离线对比（`305` 留出切片，`53m26s`，最佳 `upd 140/140`，`upd 40..140` 连续 6 次刷新新高，[`fused_pipeline_report.json`](../runs/prod_vanilla_v12_b2_2_stageB/fused_pipeline_report.json)）**：
  - `Oracle Expert`（新教师）：`ret=144.45`, `pop=142.8`, `dual=58.5%`, `hsurv=33.1%`, `inf=81.3`, `grass=18.7%`, `fail=9.2%`, `bp=70.3 / 62.6 / 55.8%`
  - `Init (v12_b2_1)`：`ret=141.67`, `pop=148.9`, `dual=49.4%`, `hsurv=36.4%`, `inf=81.3`, `grass=16.7%`, `fail=6.6%`, `bp=65.8 / 53.8 / 37.3%`
  - `Post Oracle-BC`（`10` ep 仅经济，`acc=71.7%`）：`ret=142.15`, `pop=143.6`, `dual=56.5%`, `hsurv=34.1%`, `bp=70.0 / 54.2 / 51.6%`
  - **`FusedPPO 140/140`（`v12_b2_2`）**：**`ret=162.91*`（超教师 `+18.46` / 超 `v12_b2_1` `+21.24`）**, **`pop=197.6`（`+38.4%`）**, **`hsurv=49.4%`（`+16.3%`）**, **`inf=75.8`**, `dual=50.4%`, `grass=18.8%`, `fail=6.9%`, **`bp=64.7 / 50.8 / 40.9%`**。`5/5` 留出对照图（`compare_patch_{000,001,024,088,150}.png`）均在保持纵/横笔直 `2×N` 双排与居中 `M/B` 的同时在存活率上明显胜过教师。导出 [`tab_teammate_fused_v12_b2_2.onnx`](../models/tab_teammate_fused_v12_b2_2.onnx)（`3.715 MB`，单线程 CPU `1.930–2.049 ms`）。
- **实机 Run 29 结论**：**全面刷新项目全部 28 轮历史纪录**——**`Day 39 21h`（`71,806` t）**、峰值人口 **`322`**、峰值兵力 **`[37, 1, 0, 0]`**（连造 `70` 游侠），满血扛过 Wave 1–2；`tent_in_dual = 68/69 (98.6%)`、`tent_flush_pairs = 46/53`、前期 `4` 座电塔（`D1.00–D7.29`）全部自主紧收在 `r = 10.77–12.08` 并在 `D8.79` 后再外扩至 `r = 17.0–19.7`。**Stage B2 选址阶段正式达标收官**，剩余瓶颈已完全转回宏观（`D15–D39` 全程 `S=0`、无石建市场/石工坊/狙击手），下一步直接进入 **Stage B3（蓝图摘要接入 `v13` 宏观）** 或 **Path A（迷雾诚实 `FogBlueprintStudent` 蒸馏）**。

### 5.6 Stage B3：持久蓝图宏观接入 + 100% FullMatch 同策略唤醒 + 融合刷新（`v13_b3`，2026-12-17）
- **核心架构与代理环境修复（`38/38` Python 单测全绿）**：
  - **蓝图宏观特征接线**：[`oracle_blueprint.py`](../tab_ai_prep/oracle_blueprint.py) 新增 `summarize_blueprint_for_regions` / `load_corpus_blueprint_summaries`（`191/191` 训练 + `48/48` 测试图 `100%` `0.0`-tile 精确匹配 `oracle_blueprints.npz`）；[`surrogate_env.py`](../tab_ai_prep/surrogate_env.py) 将宏观观测扩展至 `GLOBAL_FEAT_DIM = 54`（`[48..53]`：`t1_h/80, tot_dual/240, tot_farms/30, t1_wt/60, t1_fill, rem_cores/9`）与 `REGION_FEAT_DIM = 32`（`[28..31]`：`bp_h/60, bp_cores/3, bp_farms/8, bp_w/20`）；[`model_gat.py`](../tab_ai_prep/model_gat.py) 新增 `load_macro_weights_compat` 零扩展热启（第 0 步 `< 1e-6` 等价），[`run_live_ai_match.py`](../scripts/run_live_ai_match.py) 自动探测 `48/28` 与 `54/32` ONNX。
  - **代理环境关键物理与 RL 根因修复**：
    1. **修复幽灵僵尸回灌主区 Bug**（[`surrogate_env.py`](../tab_ai_prep/surrogate_env.py)）：此前已控区漏怪噪音会触发 `LayerActivity` 向 `reg_zombies[home_reg]` 写入野怪，导致 `safe_ctrl` 永久变 `False` 且 `Clear_Region` 禁止清理已控区从而锁死主基地；修复后改为仅拉动相邻未控区野怪并走外围防线裁决（单测回归锁死，仅修复此项就让未重训 `v12_s12` 的 `S2 wr` 从 `39% → 57.8%`、FullMatch 均天从 `46.3 → 61.8`）；
    2. **对齐实机掩码**：补齐 `Garrison_Chokepoint` 8h 冷却与 `mayor_pending` 弹窗独占掩码，并在 `s1_sc` 阶段 2+ 补入防御/兵种科技、扩区与狙击/重装轻度过渡权重；
    3. **消除多视野混叠与离策略裁剪偏置**（[`train_pipeline.py`](../tab_ai_prep/train_pipeline.py)）：改为 **100% 均一 FullMatch** + 按存活进度平滑缩放的战败惩罚（`2.6 × (1 − 0.65 × surv)`）+ 每波 `+0.30` + 平滑难度递进（`0.85 → 0.95 → 1.00`）+ 固定 `_eval_s12()` 评估种子；废弃离策略 `action_eps`（其 `ratio=π/μ < 0.8` 在 PPO 裁剪下对噪声呈单边正梯度），改用冻结前向掩码 KL 锚定 `KL(π_ref ‖ π_new)`（`0.010 → 0.0015`）+ 一次性 **`upd 0` 严格同策略坍塌 logit 唤醒**（针对 `v12` 坍塌至 `-10.48 / -9.63 / -6.43` 的 `Research_DefenseTech / Clear_Region / Research_UnitTech / Stone / Iron` 抬升至 `~2~3%` 初始探索率）。
- **离线实测（`prod_vanilla_v13_b3_full`，Stage A `110×H128` + Stage B `35×H128`，总耗时 `6,400s`，[`benchmark_prod_vanilla_v13_b3_full.json`](../models/benchmark_prod_vanilla_v13_b3_full.json) & [`fused_pipeline_report.json`](../runs/prod_vanilla_v13_b3_full_stageB/fused_pipeline_report.json)）**：
  - **Stage A 宏观（48 张未见测试图，`512` 局/套件，全面反超 `v12_s12` 单人三套件）**：
    - `stage1_solo_test`：胜率 **`81.25%`** vs `80.08%`，软锁率 **`8.79%`** vs `19.92%`（**-55.9%**），官方分 `55,057` vs `53,110`；
    - `stage2_solo_test`：胜率 **`58.79%`** vs `57.23%`，综合分 **`1.0132`** vs `1.0045`，软锁率 **`8.79%`** vs `22.07%`（**-60.2%**），石/铁 `11.1 / 9.5` vs `10.4 / 5.0`，漏怪 `3.33` vs `4.17`；
    - `full_solo_test`：胜率 **`5.08%`** vs `4.30%`，综合分 **`0.0907`** vs `0.0846`，石/铁/油 **`11.8 / 10.2 / 1.9`** vs `10.2 / 5.8 / 1.3`，防御/兵种科技 **`0.15 / 0.37`** vs `0.00 / 0.16`，胜局重装 **`6.99`** vs `1.67`（**4.2×**），漏怪 `4.78` vs `6.27`。
  - **Stage B 融合选址（`305` 留出切片，`v12_b2_2` 权重桥接刷新 `35` upd，再破历史全纪录）**：**`ret = 166.26*`**（vs `v12_b2_2` `162.91` / Oracle `144.45`）、**`pop = 199.8`**、**`dual = 52.5%`**、**`hsurv = 50.4%`**（首次突破 `50%`！）、`inf = 74.8`、`fail = 5.6%`、**`bp = 64.7 / 50.8 / 43.0%`**、`||W_ctx|| = 0.071`。导出 [`tab_teammate_fused_v13_b3.onnx`](../models/tab_teammate_fused_v13_b3.onnx)（`3.72 MB`，单核 CPU `1.991–2.128 ms`）。
- **实机 Run 30 与下阶段精准抓手**：同图 `BR/20261217` 首次实机同时打通 **`2` 座采石场（`D12` 满 `50` 石）+ `1` 仓库（`4,000G` 上限）+ `1` 市场 + `1` 木工坊 + `2` 兵营 + `4/4` 扇区封墙**，精确砖格命中跃升至 **`60.5%`**（vs Run 29 `37.7%`）；因 `D16–D28` 实机 `Build_Food` 在猎屋位满且 `W < 30` 时连续 `36` 次重试农田失败致负粮锁死，于 `Day 28 15h`（`292` 人口）止步，故默认 alias 暂保留 `v12_b2_2`（Day 39 `21h` / `322` pop）。后续两条高杠杆主线已清晰：① **`v13.1` 宏观突破（打通 FullMatch `5% → 30%+`）**：在代理环境与实机同步解除 `Garrison_Chokepoint` 非波次预警期打断 `active_clear_reg` 的冲突（解锁外环清图扩张 `cr > 1.2 → 4~8`）+ 修正实机 `Build_Food` 猎屋饱和/农田 `30W` 掩码，随后在胜率站稳 `> 25%` 后将轻度科技过渡分退火归零切回纯原版结算分；② **Path A 迷雾诚实 `FogBlueprintStudent` 蒸馏**：复用已有 `516` 张 `oracle_blueprints.npz` 静态真值做纯黑雾条件 U-Net 蒸馏，彻底移除实机蓝图求解器的全图静态地形先验。

### 5.7 `v13.1` 清图/驻防对齐 + 原版 `BuildingMargin = 1` (`5×9` 广场) 修正与实机 `400` 人口突破（`v13_b3_m1`，2026-12-18）
- **一、`v13.1` 代理环境与实机 `Build_Food` 同步对齐**：
  - **解除清图自断（[`surrogate_env.py`](../tab_ai_prep/surrogate_env.py)）**：修复 `ACT_RETREAT_SILENCE` 原用 `(active_clear_reg >= 0) | noisy_reg.any()`（零噪音误撤打断 `73%` 清图任务）为 `(active_clear_reg >= 0) & ((clr_noise >= 95.0) | noisy_reg.any())`（与实机 `95.0` 阈值 1:1 严格一致），并在代理与 [`run_live_ai_match.py`](../scripts/run_live_ai_match.py) 同步加入非波次预警期防 `Garrison_Chokepoint` 乒乓规则；仅修复掩码即令零重训 `v13_b3` 的清图胜场跳升 `3.09×`（`91 → 281`）。
  - **修复实机 `Build_Food` 24h 缓存中毒（[`run_live_ai_match.py`](../scripts/run_live_ai_match.py)）**：拆分 `hunter_fish_saturated` 与 `(n_en_teslas, expire_h, afford_tag)` 三元组，防止 `W < 30` 时猎屋满位失败锁死随后攒够 `30W` 的农田建造。
  - **`v13_1` 离线与实机 Run 31（[`benchmark_prod_vanilla_v13_1_full.json`](../models/benchmark_prod_vanilla_v13_1_full.json)）**：`110×H128` 宏观横扫 `4/4` 未见测试套件——`stage1_solo_test` 胜率 **`80.47%`** / 软锁 **`5.47%`**、`stage2_solo_test` 综合分 **`1.0599`**、`stage2_coop_test` 综合分 **`0.6789`**、`full_solo_test` 胜率 **`5.66%`**（`peak_col = 682.9`、`winners_col = 1,978.2`、`winners_hv = 10.82`、`wood/stone/iron/oil = 37.9/22.2/13.1/3.2`、`def/unit_tech = 0.33/0.50`、漏怪 `-53.7%`）。实机 Run 31 验证了 `Build_Food` 修复（`D11/D13` 建成 `2` 农田 → `+71` 粮）与 `tent_in_dual = 45/45 (100.0%)`，但因仅扩 `3` 电塔（`2/4` 封墙）且兵营延后至 `D15H14`，于 `Day 18 00h`（`218` 人口）止步。
- **二、原版 `BuildingMargin = 1` (`5×9` 中心广场) 反编译实证与全链路修正**：
  - **引擎实证**：反编译 `ZX.Entities.Structure.#=z2IRuTX3OAzJgkAHNDKW65bN9UxnV` 并核对 `vanilla_zxrules_full.json` 证实——原版 `Market / Bank / WareHouse / WoodWorkshop / StoneWorkshop / Foundry / SoldiersCenter / Farm / Hunter / Fisherman / Sawmill / Quarry / Mill / PowerPlant / CommandCenter / Ballista / ShockingTower / Executor` 均强制 `BuildingMargin = 1`（对一切非 `IgnoreBuildingsMargin` 建筑对称施加 `CellArea.Enlarge(1)`，不限制地形）；仅民居、电塔、油井与墙/门/陷阱为 `BuildingMargin = 0`。因此 `3×3` 市场/银行必须预留 **5 格宽** 净空带，且市场与银行之间必须留 **1 格街道（`Δ = 4`）**，合并形成 **`5×9` 中心广场**。此前 `3×6` 预留缝在引擎内物理上放不下市场与银行，是 Run 30 市场被迫挤到房区东缘的直接根因。
  - **代码与全量数据重算**：同步改造 [`oracle_blueprint.py`](../tab_ai_prep/oracle_blueprint.py)（`_TWIN_BANK_OFFSETS` 限定 `Δ=4` 正交，强制 `M/B/W/Ind` `5×5` 与 `CC` `7×7` 净空环及农田 1 格间距）与 [`placement_sandbox.py`](../tab_ai_prep/placement_sandbox.py)（新增 `BLDG_MARGIN`、`occ_margin` 与对称 `Enlarge(1)` 合法掩码）；新增端到端回归单测（全套 **`39/39` 通过**）；全量重算 `516` 张 `oracle_blueprints.npz`（`Seal1x = 100.0%`、均值 `T1 = 58.9h / Dual = 191.5h / Pop = 2,200`）与 `2,025 / 305` 张 `placement_*_patches_b2.npz`。
- **三、Stage B 重训 `v13_b3_m1` 与实机 Run 32 突破（[`fused_pipeline_report.json`](../runs/prod_vanilla_v13_b3_m1_stageB/fused_pipeline_report.json)）**：
  - 在严格 `BuildingMargin = 1` 沙盒下，旧 `v13_b3` 的留出关键选址失败率由 `5.6%` 飙升至 `35.1%`；经 `8` ep 仅经济 `Oracle-BC`（`acc=72.7%`）+ `100` 轮 `FusedPPO` 微调（`35m55s`，`upd 25..100` 连续 4 次刷新新高），`v13_b3_m1` 在 `305` 张留出真实补丁上达 **`ret = 121.35*`**（超新 `Oracle Expert` `97.94` 达 `+23.41`、超旧 `v13_b3` `115.47` 达 `+5.88`）、**`sust_pop = 164.0`**、**`hsurv = 41.5%`**、**`fail = 26.9%`（直降 `-8.2%`）**、`bp = 57.2 / 46.5 / 26.1%`；导出 [`tab_teammate_fused_v13_b3_m1.onnx`](../models/tab_teammate_fused_v13_b3_m1.onnx)（`3.72 MB`，单线程 CPU `1.867–1.904 ms`）。
  - **实机 Run 32（`BR/20261217`, `4×`, `--deterministic`）**：**峰值人口跃升至 `400`（刷新全部 32 轮实机历史纪录，超 Run 29 `322` 达 `+24.2%`！）**、净金 `+646 G/8h`、兵力 `[34, 1]`、`4/4` 扇区全线封墙、`3` 座 `6×6` 农田整排落于东侧绿草、`1` 石矿 + `1` 铁矿（`iron=4`），且 **`Market` 首次实机精准落地民居中心 `5×9` 预留广场内（四面紧绕齐平 `2×N` 房区并留出标准 1 格街道与侧旁银行位，见 [`r32_03_day25_tight.png`](../runs/diag_crops/r32_03_day25_tight.png)）**！满血守过 Wave 1–2 至 Day 30 后于 `Day 31 00h` 因外推至 `r=33.24` 格且缺狙击/弩车失守；严守存活门禁，默认 alias 暂留 `v12_b2_2`（Day 39 `21h`）。
- **四、下阶段清晰入口**：
  1. **Path A 迷雾诚实 `FogBlueprintStudent` 蒸馏**：直接基于刚按原版 `BuildingMargin = 1` 重算完毕的 `516` 张 `oracle_blueprints.npz` 做纯黑雾条件 U-Net 蒸馏，彻底移除实机对未探索黑雾地形的任何静态先验；
  2. **`v13.2` 宏观中期科技与清图扩区突破**：针对 Run 32 暴露的 `r=33` 远线缺狙击/弩车问题（及 `v13_1` 前期偏保守问题），冲刺 FullMatch `WR > 25%` 后退火切回纯原版官方分，在实机上同时打破 Day 39 `21h` 存活与 `400+` 人口双纪录。

### 5.8 `v13.2`：全栈迷雾诚实宏观特征 + 波次前线驻防锁定 + 死行校准唤醒（`486` 人口新纪录，2026-12-18）
- **核心诊断与根治（`39/39` Python 单测全绿）**：
  - **逐动作 logit 解剖**：发现 `v13_b3 / v13_1` 的 `ACT_RESEARCH_DEFENSE_TECH (a12)`、`ACT_RESEARCH_UNIT_TECH (a13)` 与 `ACT_CLEAR_REGION (a24)` 权重行深陷 `W·h ≈ -14..-16` 饱和死区（合法采样率仅 `0.16–0.79%`）；同时波次 `48h` 窗口内 `ACT_GARRISON_CHOKEPOINT` 每 8h 反复乒乓占去全局 `8.8%` 步数，且代理 `ACT_CLEAR_REGION` 门槛为 `>= 3.0`（实机为 `>= 6.0`）。
  - **5 项精准修复**：① [`surrogate_env.py`](../tab_ai_prep/surrogate_env.py) 与 [`run_live_ai_match.py`](../scripts/run_live_ai_match.py) 将 `g[:, 48..53]` 全局蓝图特征 1:1 改为仅按已探明区域累加（消除未来接入 Path A 时的分布偏移）；② 同步上线波次对齐前线驻防锁（`wave_align >= 0.72` 锁定不再跳槽）与 `ACT_CLEAR_REGION >= 6.0` 实机对齐；③ 在 `s1_sc` 中加入 `0.80×` 已付费在研零延迟计分、炮塔 DPS、击杀数与可退火 `tech_shaping_scale` 开关；④ [`train_pipeline.py`](../tab_ai_prep/train_pipeline.py) 升级为 `upd 0` 死行缩放（`W[a] *= 0.20`）+ 实测 `gap_to_top` 精准校准唤醒（`a12/a13 → 1.10, a24 → 2.80`），并用唤醒前冻结的健康基线做**豁免 `{10,12,13,20,21,24}` 的条件 KL**；⑤ `gamma = 0.996 / H = 160` 提升 300 步长视野信用 `3.3×`。
- **离线实测（`prod_vanilla_v13_2_full`，Stage A `110×H160` + Stage B `35×H128`，总耗时 `6,865s`，[`benchmark_prod_vanilla_v13_2_full.json`](../models/benchmark_prod_vanilla_v13_2_full.json) & [`fused_pipeline_report.json`](../runs/prod_vanilla_v13_2_full_stageB/fused_pipeline_report.json)）**：
  - **Stage A 宏观横扫 4/4 未见测试套件（512 局/套件）**：`stage1_solo_test` 胜率 **`83.2%`** / 软锁 **`3.12%`（`-60.1%`）** / 波次驻防率 **`51.0%`**；`stage2_solo_test` 胜率 **`64.1%`**（训练期峰值 `76%`）/ 均峰人口 **`528.8`** / `dt = 0.16`（`8×`）；`stage2_coop_test` 胜率 **`45.7%`** / `dt = 0.21`（`10.5×`）；`full_solo_test` 胜率 **`5.86%`**（vs `v13_b3` `3.71%`，`+58.0%`）/ 均峰人口 **`756.7`** / 胜局人口 **`2,169.4`** / 均工坊 **`2.07`** / `dt = 0.56`（`3.1×`）/ 漏怪 **`-58.3%`** / `comp = 0.1176`（`+25.6%`）。
  - **Stage B `BuildingMargin = 1` 选址再创新高**：`ret = 125.69*`（超 `v13_b3_m1` `121.35` 达 `+4.34`，超新 `Oracle Expert` `+27.75`）、`pop = 167.9`、`dual = 30.3%`、`hsurv = 42.9%`、`bp_core = 28.2%`，导出 [`tab_teammate_fused_v13_2.onnx`](../models/tab_teammate_fused_v13_2.onnx)（`3.72 MB`，单核 CPU `1.92–1.96 ms`）。
- **实机 Run 33 与下阶段判断**：`BR/20261217` 实机**峰值人口再破全历史纪录达 `486`**（`+21.5%` vs Run 32 / `+50.9%` vs Run 29），建成 `10` 农田 + `7` 锯木 + `2` 仓库 + `1` 市场 + `3` 矿 + `11` 士兵 + `21` 游侠，`tent_flush_pairs = 55/58 (94.8%)`；同时完成首次静默后台 720p 临时录屏（`run33_temp.mp4`，`4,836` 帧，默认关闭仅按需启用）。由于后期仍卡在 `cr ≈ 1.47`（外推过深但未清外环/未及早出弩车+狙击），下一轮两条清晰主线：① **Path A `FogBlueprintStudent` 蒸馏**完成 100% 迷雾诚实全栈收口；② **终极尸潮/中期转科技破局（`v13.3`）**：解剖 `v13.2` 为何在 `upd 30 → 90` 期间把 `dt` 从 `0.9` 回调至 `0.4` 及 `cr` 停在 `1.1–1.5`，针对性打通“清图控 3–5 区 + 早期弩车/狙击 → 冲破 `FullMatch WR 20%+`”。

### 5.9 `v13.3a` 无刷分死因解剖 + `v14` 2D 带坐标僵尸粒子与地形流场模拟器上线（2026-12-18）
- **一、Run 33 视频复盘与 `v13.3a` 全量死因解剖**：
  - 视频复盘定位三大实机短板：① 过早采集建筑（锯木厂/矿场）与 Day 3 无意义封墙；② 战斗单位在基地与外围间反复折返；③ 中期兵营偏晚。
  - 修复实机微操 [`live_tactical_micro.py`](../tab_ai_prep/live_tactical_micro.py)（删除 `reserve_hold` 回 CC 拉扯、多扇区自动分派哨兵且 `get_essential_guard_ids()` 仅锁每扇区 1 名骨架游侠、小股入侵 `18` 格局域响应、巡逻改 `Patrol`）与墙线锚点 [`live_placement_controller.py`](../tab_ai_prep/live_placement_controller.py)（禁止锚定孤树/孤矿、拒绝 `5` 格内重复平行墙），并在 [`surrogate_env.py`](../tab_ai_prep/surrogate_env.py) 移除 `res_prod` 采集刷分项后训练 `v13.3a`（`prod_vanilla_v13_3a_s2`，`100×H160`）：测试集 `stage2_solo_test` 人口 `+19.4%`（`505 → 603`）、金流 `+29.0%`（`+771 → +995`）、软锁 `-59.4%`（`6.25% → 2.54%`）、防御/兵种科技 `4.1× / 3.0×`、早期铁矿由 `48% @ D15.3` 压至 `20% @ D26.2`。
  - **关键死因解剖发现**：`v13.3a` 在 512 张测试图（`diff=1.0` 确定性测试）上高达 **`76.7%`（`155/202`）** 的 Stage-2 败局死在前两波（Wave 0–2），且波次破防致死局中 `72.7%` 此前吃过随机漏怪。根因是旧代理从 **Day `3.0`（`hour>=72`）** 准点开骰 `p_leak` 且把全军当作单一整团（扩区/预警即把巡逻覆盖打 `0.20×` 折），逼出模型在 **Day `2.8`** 狂建 `3.7` 道无意义早墙、反而把兵营拖延至 **Day `11.7`** / 首游侠拖延至 **Day `13.2`**。
- **二、`v14` 2D 带坐标僵尸粒子 + 离线 `64×64` 地形流场 + 分哨模拟器**：
  - **离线预处理（[`spatial_preprocess.py`](../tab_ai_prep/spatial_preprocess.py)）**：100% 精确 1:1 匹配全部 239 张真实 `512×512` `.tabmap.bin` 与 32 张程序图，生成 `real_train_spatial.npz`（`1.61 MB`，191 图）、`real_test_spatial.npz`（`0.40 MB`，48 图）、`vanilla_coop_spatial.npz`（`0.47 MB`，32 图）：含无切角 8 邻域障碍绕行 Dijkstra `64×64` 流场（`int8`）与 `K_WILD = 160` 初始带坐标僵尸槽位（`0..31` 32 扇区精确 `count=1` 近郊独立游荡个体、`32..55` 近郊静止野怪群、`56..71` 独立异变体/巨人个体、`72..159` 外环守恒野怪子簇，每图守恒 `~19,290` 僵尸）。
  - **GPU 2D 空间引擎（[`spatial_zombie_sim.py`](../tab_ai_prep/spatial_zombie_sim.py)，默认接入 [`surrogate_env.py`](../tab_ai_prep/surrogate_env.py)）**：
    - `K_TOTAL = 224` 槽位（含 `64` 动态槽承载定期波次纵队、360° 终极尸潮+全图野怪苏醒、僵尸村与队友崩盘溢流、感染房区次生奔跑者）；
    - 与实机 `LiveTacticalMicro` 1:1 对齐的自动分哨机制（`K_FR = 12` 活跃前线扇区，每开放口子按距离优先分配 1~2 名巡逻哨兵，余兵归主力驻防/清图/内防回援）；
    - 径向扇区城墙封堵线（零穿墙/零绕点裁角）+ 真实武器噪声（静默游侠弓 `0.15` vs 士兵 `2.8` / 狙击 `7.5` / 重装 `14.0`）+ 噪声按比例剥离野怪群（而非整群瞬醒）+ 完整保留原版 `ZXRules.dat` 狙击溢出上限、胖子挡枪、女妖翻木墙、毒液破甲与 `CoopTech` 加成；上层网络观测与权重 100% 兼容，可从 `v13.3a` 直接热启动。
  - **实测性能与物理校准（RTX 4070 SUPER，`B=512`，`46/46` Python 单测全绿）**：
    - 吞吐：`81,920` 步（`160×512`）实测 **`23.46s`（`3,492 env-steps/s`）** vs 旧抽象版 `14.11s`，叠加 PPO 反向（`~32.6s`/upd）后总训练耗时仅 **`~1.19×`**；
    - 物理标定（64 张真实测试图）：5 兵无墙硬吃 W1 `surv=26.6% / clean=0.0%`；5 兵+前线木墙 `90.6%`；**12 游侠+木墙 `100.0%`（`cc=0.97`）**；18 游侠+4 兵+木墙+弩车抗 W2 **`96.9% / clean=96.9%`**；24 游侠+6 兵+石墙+弩车抗 W2 **`clean=98.4%`**（仅 `DS/VO` 极噪图因 6 名士兵枪声惊醒真实异变体才出现减员）。
- **三、中期推进噪声路由、射程先手与大军噪声饱和修正（为 `v14b` 提前就位）**：
  - **清图噪声路由对齐真机（[`spatial_zombie_sim.py`](../tab_ai_prep/spatial_zombie_sim.py)）**：当噪音源为活跃清图区 `active_clear_reg` 时，剥离出的邻近野怪群、僵尸村出兵及位于清图侧的惊醒异变体**直接投入清图主力正面交火**（而非绕过主力直扑基地）；仅基地防线产噪或背侧异变体冲向 CC；同时将异变体极限声学半径收敛至真实 `60` 格（`d² <= 3600`），杜绝跨 `512` 大图远程拉醒。
  - **射程先手优势、反编译真实每秒噪声、士兵假免疫护盾根治与噪声饱和（[`surrogate_env.py`](../tab_ai_prep/surrogate_env.py) & [`spatial_zombie_sim.py`](../tab_ai_prep/spatial_zombie_sim.py)）**：① 按反编译 [`vanilla_zxrules_full.json`](../data/vanilla_zxrules_full.json) 精确 `Activity / AttackCycleTime` 校准单位每秒产噪——原版士兵 `Activity=3 / 0.45s` 与狙击 `Activity=10 / 1.65s` 每秒噪声几乎持平（修正旧版按单发 `3.2 vs 9.5` 把士兵低估 `3×` 的重大偏差为 `游侠 0.6 / 士兵 5.4 / 狙击 5.8 / 重装 14.5`）；② 按原版射程（游侠 `6.0`、士兵 `5.0`、狙击/重装 `8.5`）对毒液酸液（`1.18× → 0.46×`）与女妖近战（`1.15× → 0.65×`）施加先手白嫖减伤；③ 根治 `_apply_squad_damage` 中旧版前排士兵 `36%` 每小时假无敌回血盾（`72 HP/h`）与纯士兵编队丢失 `45%` 毒液伤害的暗坑，校准为 `12%` 前排 / `11%` 后排微操回血盾并全额分配酸伤；④ 加入区内清图移速节奏系数（`0.84..1.12`）、混编慢速拖累门槛放宽至 `30%` 及超 `120` `sqrt` 亚线性噪声饱和 + 目标活跃度门控（`pre_btk / 20`）。4 兵种实测验证：近环普通区 `20 游侠` 静音零损（`noise=34`）、`20 士兵` 清群最快（`188.1 BTK`）；外环 T3 毒液/女妖巢 `20 狙击` 击杀最高且战损最低（`152.5 BTK / 1.76 损` vs `20 士兵 132.6 BTK / 2.59 损`），彻底还原原版生态。
- **四、修掉遗留 6 个版本的宽隘口禁建墙暗坑并重启 `v14b`**：
  - `v14a` 跑至 `PPO 50/120` 巡检时发现 `S2 wr` 长期锁死在 `3%~7%` 且模型被迫缩城龟缩至 `30` 人口；3 秒掩码解剖抓出遗留多版的致命根因：**[`surrogate_env.py`](../tab_ai_prep/surrogate_env.py) `true_anchored` 原本把宽度 `> 26` 格的平原/废土前线通道直接禁建墙与炮塔**（导致真实地图高达 `90.4%` 的未封波次面根本不合法，`wl` 历史硬封顶在 `~70%`，且在严格 2D 空间下 6 波生存率上限被锁死在 `0.57^6 ≈ 3.4%`！）；同时 `def_tech >= 1` 后禁止在未封口子花 `100G/18W` 应急拉纯木墙。
  - 已立即止损停掉 `v14a` 并双项根治：① 一切活跃前线通道 `is_frontier` 100% 允许封墙与建塔（宽口子仍按 `8.5/w_span` 稀释覆盖、不禁止防守），内部非前线仍保持防乱建墙锚点限制；② `def_tech >= 1` 后未封口子缺钱造弩车时依然允许先应急拉 1 级木墙。现整合上述全部 `v14` 2D 空间 + 兵种/噪声/射程 + 宽口子封墙修正，直接重启 `prod_vanilla_v14b_s2`（`120×H160`）。
- **`v14b` 复盘、空间尸潮 4 项底层物理修正与纯 Stage-1 → Stage-2 课程启动（2026-12-18）**：
  - `v14b` 跑至 `PPO 20/120` 再次出现龟缩退化（`S1 wr 0.26→0.20, col 79→38, S2 col 61→27, arm 12→3`）。对 `v14b PPO 10` 进行 64 局尸检发现 **4 处空间尸潮物理 Bug + 1 处课程顺序问题**：
    1. **Wave 1/2 过早 `±47°` 分兵且刷精英怪**：原版 Wave 1–2 为单一来向、纯 Walkers/Runners（0% 精英），旧版却在 Wave 1 就将 `28%` 兵力劈到 `±0.82 rad` 绕开已封口子，且带 `4%` 胖子/毒液/女妖；已修正为 Wave 1 `100%` 沿预警通道 `hit_ang` 单向来袭且 `0%` 精英，Wave 2 `92%/8%` 紧贴肩部且 `0%` 精英，Wave 3 起逐步放开侧翼（`16%`）与精英（`7%..38%`），Wave 4+ `28%` 多口施压，Final Swarm 360° 全图唤醒。
    2. **开波瞬间 `wave_angle` 立刻改写导致驻防脱岗**：`surrogate_env.py` 在刷出空间尸潮的同一小时就将 `wave_angle` 随机切换为下一波方向，导致 Wave 1 尚在行军/攻墙期间 `wave_warn` 归零且 `ACT_GARRISON_CHOKEPOINT` 误把墙后驻军撤走；已新增 `active_wave_angle`，在 `active_wave_remaining_btk > 0.5` 期间观测与驻防掩码全程锁定当前来袭方向。
    3. **咬帐篷固定 `+45/h` 噪音 + 突变体零门槛唤醒**：旧版漏 1 只散兵咬帐篷每小时叠加 `+45` 噪音且 `p_mut` 无声压底线，导致 Day 11 Wave 1 就拉来 1~2 只突变体（`boss=39..106`）和 `+50 BTK` 野外群，反而倒逼策略缩到 `col=27` 不盖房；已改为按真实损失人口比例增噪 `(lost_col * 1.4).clamp(6, 24)`、野外剥离门槛提高至 `A >= 65`、突变体按原版声压门控（`A>=50 & d<=28` 或 `A>=80 & d<=50` 或 `A>=240 & d<=60`）。
    4. **墙破驻军僵死 + 城内近战 12.5× 无风筝秒杀**：驻防墙倒或城内失守时 `gar_strike` 可按 `0.75×`（持墙时遇重度入侵按 `0.35×`）回防城内，且城内近战反伤改为与 Step 7 同源的速度风筝与掩护公式（修复原 `4.5 * int_surv_tot` 2 小时清空 10 游侠的失真）。
  - **修复后零样本验证（未训 1 步，沿用 `v13.3a` 权重）**：`47/47` 单测全绿（含新增回归测试 `test_wave1_single_corridor_no_elites_active_angle_lock_and_quiet_mutant_floor`）；`S1 (d=0.70)` 零样本胜率立即跃升至 **`43.8%`**、`S1 (d=1.00)` 由 `10.5%` 跃升至 **`31.2%`（3.0×）**，Wave 0 死亡与 Wave 1 突变体误拉全部归零（`0/64`、`boss=0.0`），胜负完全单调对应经济与兵力（胜局 `col=198, arm=21.0` vs 败局 `col=38, arm=5.4`）。
  - 已立即停掉 `v14b` 并改为真正的分阶段课程：先启动纯 **Stage-1 精通训练 `prod_vanilla_v14c_s1`**（`60×H160`, `--stage1-econ-focus`, `diff 0.75→1.00`, `lr=8e-5`, `ent=0.015`）。
- **`v14c_s1` 完工复盘、Day-20 僵尸村伪巨浪 Bug 根治与 `v14d_s1` Stage-1 封顶抛光（2026-12-18）**：
  - `prod_vanilla_v14c_s1` 全程零退化单调攀升（`43m21s, 42.07s/upd`）：训练集 `val wr 42.4% → 70.9%`（`PPO 50→60` 仍在 `+10%` 加速），测试集 `stage1_solo_test` 胜率 `32.8% → 49.8%`、**波次驻防率 `26.5% → 74.5%`（`2.8×`）**、**防卫科技弩车 `def_tech 0.04 → 0.16`（`4.0×`，模型自然萌芽出弩车流）**。
  - 针对 100/120 天测试图异常掉胜率做逐帧追踪（`map 10 / 14 / 25`），抓出第 5 处重大物理失真：**[`surrogate_env.py`](../tab_ai_prep/surrogate_env.py) `doom_harass` 原在 Day 20.0（`hour=480`）起每 5 天将全图所有僵尸村汇总为单股 `135–350 BTK` 且携带 `20%` 女妖（直接翻木墙！）的无预警突袭**——比 Wave 2 还大 `1.5×~3×`，把 Day 20 已爆到 `350` 人口 + `28` 军队的 `map 14` 8 小时打穿至 `123` 人口。已修正为符合原版规律的 Day 30+（`hour>=720`）每 6 天轻度试探（`(10 + 3.5*active_nests)*pop_scale`，Day 40 前 `0%` 女妖、Day 40+ `15%` 女妖；开枪激怒仍保留完整 `wake_by_noise_2d` 最高 `160 BTK` 25% 女妖反扑）。
  - **修复 `doom_harass` 后即时零样本复测（`v14c_s1`，`47/47` 单测全绿）**：
    - 训练集 `S1 (d=0.95)` 胜率立即飙升至 **`91.8%`（`235/256`）**，Wave 0/1 零阵亡（`0/256`）；
    - 未见测试集 `48` 张真图 `S1 (d=0.95)` 胜率飙升至 **`93.4%`（`239/256`）**，**`0%` 胜率地图清零（`0/48`）**、零过拟合（测试高于训练！）；
    - 仅训过 Stage-1 的 `v14c_s1` 零样本直测 `S2 (W6, d=0.95)` 胜率已从 `3.1%` 跃升至 **`28.9%`（`9.3×`，`wl=92.7%, wg=72.5%, dt=1.10`）**！
  - **`prod_vanilla_v14d_s1` 完工（`42m08s, 40.80s/upd`）——模型在零硬编码下自发涌现“高阶少兵营 + 弩车流 + 极限爆经济”**：
    - 未见测试集 `stage1_solo_test`（`512` 局，`d=0.95`）：**`win_rate = 92.58%`**、**`mean_colonists_end = 303.3`（`+72.1%`，胜局 `351.3` 创历史新高！）**、**`mean_econ_g8h = +520.1`（`+41.6%`）**、**`def_tech`（弩车）`0.20 → 0.72`（`3.6×`，72% 对局自发点出弩车！）**、`barracks` 降至 `0.65`（少兵营/零兵营省资源爆经济）、**`wave_walled = 94.2%`、`wave_garrison = 85.8%`、`wave_clean = 77.3%`（`+15.7%`）**、`comp = 2.6141`（`+40.6%`）。
    - 零样本直测 Stage-2（`W6, d=0.95, 256` 局）：`wl = 96.2%`（新高）、`wg = 79.2%`、`wc = 64.3%`、`et/dt/ut = 2.97/1.52/0.74`、`col = 243.8`、`wr = 25.8%`（仅受 `econ_focus_stage=1` 旧版 `res_prod` 项诱导的过量伐木厂 `w=136/8h` 拖累净金与兵力）。
  - **`prod_vanilla_v14d_s2` 完工（`120×H160`, `2h13m58s`, [`benchmark_prod_vanilla_v14d_s2.json`](../models/benchmark_prod_vanilla_v14d_s2.json)）——2D 空间 Stage-2 全面突破**：
    - 未见测试集 `stage1_solo_test`（`512` 局，`d=0.95`）：**`wr = 93.75%`**（vs `v14d_s1` `92.58%`），`col = 266.0`（胜局 `302.5`），`def_tech = 0.93`，木材产出从过量 `83.8` 回归健康 `35.5`，软锁率再降 `-66%`（`8.01% → 2.73%`），`wg = 86.1% / wc = 71.2%`；
    - 未见测试集 `stage2_solo_test`（`512` 局，`d=0.95`）：**`wr = 67.38%`**（vs `25.59%`，**`2.63×`**），**`col = 635.4`（胜局 `1,040.9`！）**，**`econ_g8h = +911.9`（`11.6×`）**，`w/s/i = 50.7/19.0/4.5`，**`arm = 89.4`（`5.73×`）**，`et/dt/ut = 2.49/1.59/0.65`，`wl = 89.0% / wg = 79.8% / wc = 71.6%`，`stray_leaks = 0.26`，**`comp = 1.6095`（`3.21×`）**；
    - `stage2_coop_test` 零样本升至 `wr = 34.38%`（`3.03×`）、`comp = 0.6130`（`3.54×`）；`full_solo_test` 零样本升至 `wr = 1.56%`（`7.8×`）、`sr = 0.676`、`pk = 867.7`（胜局 `2,846.6` 人口 / `30.0` 重装 AOE）。
- **五、实机建筑合法性根治 + 离线选址对齐 + 经济体系 P0/P1 升级与 2D 地图资源箱（2026-12-18）**：
  - **C# 实机整幢建筑合法性校验修复（`147/147` C# 单测全绿 + 已部署）**：反编译确认原版 `ZX.GUI.OCellAreaCursor.#=zwffgY1s=()` 同时执行整幢级规则 `Structure.#=zHioNf2xvLKIpURojtg==`（`CanBeBuiltAtCell`，校验房屋过道 `MaxBuildingsAdjacent`/`MinEmptyCellsAdjacent`、锯木厂 `NearWood`、矿场 `NearMineral`、农田 `NearGrass`、`NearSea`/`OilSource`/CC 连通与附近敌军）与逐格地形校验 `#=z2IRuTX3OAzJgkAHNDKW65bN9UxnV`；旧版 [`GameBridge.CanPlaceBuildingAtTarget`](../../src/TABCoopMod/Core/GameBridge.03_CommandsAndAsyncPatching.cs) 仅调了逐格校验导致实机出现无过道 3×3 实心帐篷块和悬空锯木厂。现默认同时调用已绑定的 `_methodEntityCanPlaceAtCenter`（并在 [`NetCommand.cs`](../../src/TABCoopMod/Commands/NetCommand.cs) 的 `ExecuteForcePlaceBuilding` 测试作弊通道显式传 `checkWholeBuildingRules: false` 保持测试兼容）。
  - **Python 离线选址沙盒对齐**：[`placement_sandbox.py`](../tab_ai_prep/placement_sandbox.py) 新增精确 `4×4` `CellArea.Enlarge(1)` 核 `k_enlarge1_2x2`，强制 `B_SAWMILL` 贴树（`NearWood`）与 `B_FARM` 贴草地（`NearGrass`）。
  - **经济体系 P0/P1 升级 + 2D 地图资源箱（对齐熟练玩家 900% D10 `+400–500` / D20 `>= +700..1,000+` 基准，`48/48` Python 单测全绿）**：
    1. [`vanilla_zxrules.py`](../tab_ai_prep/vanilla_zxrules.py) & [`surrogate_env.py`](../tab_ai_prep/surrogate_env.py) & [`run_live_ai_match.py`](../scripts/run_live_ai_match.py) 修正设施解锁顺序为真实原版 `WoodWorkshop → Market (ft>=1 & col>=200, 850G) → StoneWorkshop → WareHouse → Bank (ft>=2 & wh>=1 & col>=400, 1800G) → Foundry`，市场落成时**追溯返还**已建房屋节约粮食，校准增益倍率（`WareHouse 1.14× / Bank 1.22× / Market 0.84×`）；
    2. 开放 `OBJ_GOLD` 金矿脉开采（`ACT_BUILD_STONE` 在石矿饱和或无石时自动落金矿 `+48G/8h`，且与石矿同受 `stone_powered` 特斯拉覆盖门控）；将单步住房批量上限由 `4 → 6`；
    3. [`spatial_zombie_sim.py`](../tab_ai_prep/spatial_zombie_sim.py) 新增 `K_CRATES = 8` 个带 2D 坐标的地图资源箱（近环 3 个按 Day 0.7..1.5 错峰且 `d >= 10` 格无怪可拾；中/外环 5 个强制映射到非主基地外区，必须 `reg_controlled` 或正在 `active_clear_reg` 清图且 `d >= 14` 格无怪才可拾取）。新环境下 `v14d_s2` 零样本审计已达 Day 10 均净金 `+323`（`P75 +339`，拾箱 `2.77`）、Day 20 均净金 `+463`（`P75 +615`，市场仅 `17.1%`、银行 `0%`、金矿 `0`）。
  - **`prod_vanilla_v14e_s2` 完工（`100×H160`, `2h0m3s`, [`benchmark_prod_vanilla_v14e_s2.json`](../models/benchmark_prod_vanilla_v14e_s2.json)）——Stage-1 逼近满分（`97.1%`）、Stage-2 与前期经济全面跨越**：
    - 未见测试集 `stage1_solo_test`（`512` 局，`d=0.95`）：**`wr = 97.07%`**（`497/512`，vs `v14d_s2` `90.04%`），**`col_end = 370.2`（`+34.7%`，胜局 `399.4`！）**，**`econ_g8h = +619.1`（`+28.6%`）**，`wl = 96.09% / wc = 84.56%`，`stray_leaks = 0.09`（`-44%`），`sl = 2.54%`，`comp = 2.4752`（`+26.1%`）；
    - 未见测试集 `stage2_solo_test`（`512` 局，`d=0.95`）：**`wr = 75.39%`**（`386/512`，vs `v14d_s2` `60.16%`，`+15.23%`），**`col_end = 804.2`（`+31.7%`，均峰 `947.0`，胜局 `1,157.6`！）**，**`econ_g8h = +1,552.5`（`+44.6%`）**，`arm = 107.3`，`et/dt/ut = 2.84/1.78/0.79`，`wl = 96.43% / wc = 79.55%`，`stray_leaks = 0.19`，**`comp = 2.2292`（`+49.8%`）**；
    - `stage2_coop_test` 零样本 `wr = 37.50% / comp = 0.7857 (+19.8%)`；`full_solo_test` 零样本存活率 `0.7393 (+8.0%)`、均峰人口首破 **`1,049.7`**（`+18.6%`）；
    - 未见图 Day 10/20/30/40 分阶段审计（`128` 局，`d=0.95`）：Day 10 存活 `100%` / 净金 `+333`（`P90 +437`）、Day 20 存活 `99.2%` / 净金 `+593`（`P75 +751 / P90 +857`，市场 `25.2%`）、Day 30 净金 `+797`（`P75 +1,081`，市场 `84.9%` / 银行 `13.4%` / 金矿 `+17.7`）、Day 40 净金 `+1,225`（`P90 +2,209`，市场 `96.2%` / 银行 `58.5%` / 金矿 `+47.1`）；全链路在 `cr = 1.08` 下完成前期运营封顶，正式具备切入 **`v14f`（外推扩张 + FullMatch）** 的最优起跑线。
- **六、FullMatch 深度尸检与 `v14f`（扩张能力 + 铁油/铸造厂 + 全长局突破）上线（2026-12-18）**：
  - **对 `v14e_s2` 的 128 局 FullMatch 逐动作解剖（`d = 0.95`）**：
    - 确认“百游侠 + 8 狙击 + 0 重装”确实活不过真后期（`FullMatch wr = 0.0% / 512 局 0.78%`，`72/128` 败局死在 W9/W10/终极尸潮）；
    - 精准抓出卡死后期转型的**精确 3 处动作断链**：① **`a24 CLEAR_REG` 彻底死区**（合法 `41,620` 次仅选 `20` 次 = **`0.05%`**，`mean_gap = 6.03`）；② **`a7 IRON` 严重饥饿**（合法 `14,207` 次仅选 `143` 次 = **`1.01%`**，`mean_gap = 3.31`，导致铁产仅 `3.0/8h`，根本攒不出 `Foundry` 所需的 **`50 铁`**，连带把 `a8 OIL` 压到 128 局总共只合法 `40` 次、`eng = 0.06`、`Hv = 0.0`）；③ **`a13 UNIT_T` 偏压制**（`1.69%`, `mean_gap = 2.52`）；而下游 `a10 FACILITY (99.6%)`、`a8 OIL (57.5%)`、`a20 SNIPER (22.3%)`、`a21 HEAVY (66.1%)` 全部高度健康活跃！
  - **4 项扩张与全长局机制升级（`49/49` Python 单测全绿）**：
    1. [`surrogate_env.py`](../tab_ai_prep/surrogate_env.py)：油井 (`ACT_BUILD_OIL`) 严格要求已清完控区 (`ai_build_ctrl`)，禁止野生据点白嫖；收紧 `ring1_foothold`（`d_self <= 52, z_sum < 45`），外环铁/石/金矿必须真清图拿下；
    2. [`surrogate_env.py`](../tab_ai_prep/surrogate_env.py)：在 `econ_focus_stage >= 2` 中将外区连续击杀进度 `kill_pts` (`0.16 * BTK, cap 1400`) 与控区收益 (`260/区, cap 10`) 补齐（波次撤防保留已清进度，彻底消除清到 80% 白打的 0/1 断层），并计入工程中心就绪度；
    3. [`train_pipeline.py`](../tab_ai_prep/train_pipeline.py)：FullMatch 主导模式（`fm_prob >= 0.45`）下最佳权重挑选切向 `0.10 S1 + 0.25 S2 + 0.65 FM`（终局胜率权重 `4.0×`）并在日志实时打印 `FM cr / i/o / fac`；条件 KL 放行列表扩展至 `{7 IRON, 8 OIL, 10 FACILITY, 12 DEF_T, 13 UNIT_T, 17 MIL_PROD, 20 SNIPER, 21 HEAVY, 24 CLEAR_REG, 26 TESLA}`，既锁住 `v14e` 的 `97.1%` 前期运营开局，又让扩张与后期科技 100% 自由演化；
    4. 启动并完成夜间多轮全长局攻坚（`v14f → v14f2 → v14f3_fm → v14g_fm` + Stage B 融合 + 实机 Run 34–36 验证）。
- **七、夜间终极尸潮 2D 物理校准、内墙保留根治与 `v14g_fm` 全长局历史性突破（2026-12-19 晨）**：
  - **2D 终极尸潮物理 5 项失真根治（`50/50` Python 单测全绿）**：
    - `v14f` 跑至 `PPO 30/120` 时用 11 秒神装测试抓出终极尸潮 4 项数值失真（80 狙击 + 30 死神清图 50% 仅 `3.1%` 胜率），并在 `v14f2` 跑至 `PPO 75/120` 时用控区归因脚本抓出潜伏自 `v13` 的最大反扩张暗坑：
      1. **城墙接敌面宽饱和 + 原版石墙护甲**：补齐单口最大接敌上限、三级石墙护甲（`Armor=3 → 0.55×` 物理减伤，二级 `0.80×`）与原版真实 Boss 拆墙 DPS（`3.20` 修正旧版高估 `3.7–6.6×` 的 `11.50`）；
      2. **毒液隔墙酸液饱和 + 狙击/重装 `8.5` 射程先手（`0.55×`）**：修正旧版上千只毒液隔双层石墙 4 小时打出 `45,600` 酸伤的失真，同步校准破墙/城内接触上限；
      3. **360° 终极尸潮多面自动分兵**：`free_strike` 按各受攻口子威胁权重分派，修复旧版 100% 军队堆单口导致其余 4 面空城被穿；
      4. **`512×512` 多基地地图半区唤醒比例**：终极尸潮野外苏醒与 `>140` 格远象限 Boss 按单人 `0.38/0.45`、双人 `0.25/0.30` 校准；
      5. **扩区保留完整已加固内层二道防线（`K_FR: 12 → 16`, `fr_all = is_outer_all | is_fort_inner`）**：旧版 `fr_all = u_ctrl ^ v_ctrl` 会在清下相邻外区瞬间**凭空删除**该口子上原有的满级石墙与震荡塔，导致扩到 `cr = 2..4` 反而多丢破口（`3.64 → 4.13`），从根源上逼着历代 PPO 把 `ACT_CLEAR_REGION` 压到 `0.05%`！保留内层退守防线后，零样本未训 1 步 `cr = 3..4` 胜率即由 `0.0% → 16.1%`，`cr >= 5` 跃升至 `36.0%`。新增 2 项回归测试后 `50/50` 全绿；物理标定确认：`100 游侠 + 震荡塔（0% 清图）= 0.0%`、`45 狙击 + 15 死神 = 15.6% (0%) → 34.4% (35%) → 78.1% (65%)`、`80 狙击 + 30 死神 = 46.9% (0%) → 81.2% (50%) → 100.0% (95%)`。
  - **`prod_vanilla_v14f3_fm`（`100×H160`, `2h0m2s`, [`benchmark_prod_vanilla_v14f3_fm.json`](../models/benchmark_prod_vanilla_v14f3_fm.json)）**：验证集 `FM wr` 首次冲破 `20%`；同时优化 [`train_pipeline.py`](../tab_ai_prep/train_pipeline.py) FullMatch 主导最佳权重打分（真实 `FM wr` 权重 `6.5×`、`0.10 S1 + 0.20 S2 + 0.70 FM`）并落盘 `tab_teammate_last.pt`。
  - **`prod_vanilla_v14g_fm`（`110×H160`, `2h4m2s`, [`benchmark_prod_vanilla_v14g_fm.json`](../models/benchmark_prod_vanilla_v14g_fm.json)）——全面刷新未见测试集 4 项历史纪录（48 张未见真图，`512` 局/套件，`d = 0.95`）**：
    - `stage1_solo_test`：**`100.00%` 胜率（`512/512` 满分！）**，`sl = 0.59%`、`stray_leaks = 0.09`、`wl = 96.58%`、`col_end = 359.9`、`econ_g8h = +596.3`；
    - `stage2_solo_test`：**`82.81%` 胜率（`424/512`）**、`col_end = 729.8`（均峰 `823.2`、胜局 `933.3`）、`arm = 137.3`、`cr = 1.54`、`wl = 94.91% / wc = 79.05%`、`sl = 3.91%`；
    - `stage2_coop_test`（零样本）：**`49.02%` 胜率（`+11.5%`）**、`comp = 1.1111`（`+37.7%`）；
    - `full_solo_test`（900% 终极尸潮全长局！）：**`19.92%` 胜率（`102/512`，相对 `v14e` `0.78%` 暴涨 `25.5×`！）**、`sr = 0.8430`、`vanilla_score = 10,794.1`（`+33.8%`）、均峰人口 **`1,265.8`**（胜局 **`2,397.8`**）、控区 **`cr = 2.43`**、铁/油 **`17.0 / 6.7`**、`arm = 139.9`、`wl = 90.93%`、**`comp = 0.3910`（`+59.1%`）**；
    - 分阶段时间轴审计（`128` 局，`d = 0.95`）：Day 10 `100%` 存活 / `+318`；Day 20 `100%` 存活 / `+589 (P75 +765)` / `345` 人口；Day 40 `89.1%` / `+869` / `cr=1.29` / 市场 `89%` / 银行 `35%`；Day 65 `73.4%` / **`+1,385 (P75 +1,849)`** / `1,095` 人口 / `cr=2.10` / 市场 `99%` / 银行 `69%` / 铁油 `13.4/2.8` / `146R + 32So + 30Sn + 1.1Hv` / 拾箱 `3.52`。
  - **Stage B 选址融合与实机 Run 34–36 验收（零违建视觉核验 + 实机驱动 2 处根因修复，32/32 存档完好）**：
    - 在严格 `NearWood` / `NearGrass` + `BuildingMargin = 1` 沙盒下完成 Stage B 融合（`13m20s`），导出 [`tab_teammate_fused_v14g.onnx`](../models/tab_teammate_fused_v14g.onnx)（`3.72 MB`，单核 CPU **`1.839 ms`** 均耗 / `1.963 ms` P95），`ret = 124.29`（超 `Oracle Expert` `100.86` 达 `+23.43`）、`pop = 162.8`、`dual = 30.6%`、`hsurv = 43.0%`；
    - **Run 34–36（`BR / Seed 20261217`，全静默后台，无录屏，`GameBridge 0 missing (verified=552)`）**：
      - 截图逐帧视觉核验确认 **C# `CanBeBuiltAtCell` 合法性修复 100% 生效**：实机已彻底消除无过道 3×3 实心帐篷块与悬空锯木厂，房屋呈清晰 `2×N` 并排+1 格过道（Run 35 `tent_in_dual = 89.5%` / `tent_exact_brick = 89.5%`、Day 10 金流达 **`+420 G/8h`**；Run 36 `82.9% / 77.6%`），锯木厂紧贴树林、农田落在草地；
      - 实机连续排查并修复两处 [`run_live_ai_match.py`](../scripts/run_live_ai_match.py) 真实执行瓶颈：① 1 特斯拉网格饱和时 `R[:, 5]` 虚报 `0.90` 导致拒扩 2 号特斯拉（改为仅在 `tesla_built_r < 3` 且多动作受阻时诚实降权至 `<= 0.45`，并增设锯木厂 `minWood 5→2` 回退）；② 宽阔平原口子无法拉 `<=18` 格贴崖城墙时 `Fortify_Chokepoint` 提前 `return False` 卡死独立弩车部署（Run 35 连续失败 24 次 → 修复允许防御塔独立落位并研发防御科技后清空冷却）。修复后 **Run 36 稳健撑过 W1/W2 存活至 Day 39 04h（`+21.7` 天 vs Run 34）**，成功部署 **3 座弩车 + 24 游侠**并自发完成 **`7` 项科技研发**（`TechBallista / TechSniper / TechFarms / TechWoodHouse / TechMarket / TechStoneWorkshop / TechLookoutTower`）。默认 ONNX 别名暂按约定保持 `v12_b2_2`（`BR/20261216 Day 39 21h / 322 pop`），待下一轮针对实机 `1` 锯木厂/负粮卡点做完 `v14h` 或 `20261216` 对标后切换。
- **八、多地图实机差异诊断 + 神经微操 v2 → v2.5（实体指针 + 顺序去扎堆 + 真 900% `VO` 实测，2026-12-19）**：
  - **跨主题实机横评（Run 37a–d：`BR/20261216`、`FA/20261219`、`AL/20261219`、`DS/20261219`，`FactorPop=1.0, 80d`，5/5 零违建）**：反编译确认原版 `ZXRandomLevelParams.ScoreFactor` 真 900% 必须为 `VO (1.75×) + FactorPop=1.5 + 80d`。Run 37 精准暴露规则微操在 5 扇区开阔/高噪图上的共性死因（固定扇区死守、零兵营纯 5 兵罩不住外扩裸帐篷）及 `AL` 上两处驱动小 Bug（弩车漏查 `workersFree >= 2`、零木产未拉电塔死锁，已同步在 [`run_live_ai_match.py`](../scripts/run_live_ai_match.py) 修复）。
  - **神经微操 v2 → v2.5 升级与实机接管（[`micro_sandbox.py`](../tab_ai_prep/micro_sandbox.py) / [`micro_policy.py`](../tab_ai_prep/micro_policy.py) / [`live_neural_micro.py`](../tab_ai_prep/live_neural_micro.py)，`6/6` 微操单测全绿）**：
    - 架构升级为 **Hybrid 威胁观测（`8` 近身敌 + `8` 距建筑最危敌，含 `dist_to_nearest_bldg`、`allies_closer_count`、`map_noise_mul`）+ 双指针动作头（`37` 动作：`13` 基础 + `16` 敌人指针 + `8` 建筑护卫指针，`306K` 参数，`1.135 MB`）**，新增 `S4_EarlyExpand5Flank` 场景；`v2.5` 进一步区分静音单点清圈 vs 噪音乱拉怪、加入 `15` 格内环清障收益，并在实机 [`live_neural_micro.py`](../tab_ai_prep/live_neural_micro.py) 引入 `N <= 20` **逐单位顺序自回归推理**（彻底打散多单位同帧 `argmax` 对称扎堆，`5` 兵总耗时 `1.42–1.66 ms`）与 `5.0` 格视野前推。
    - 离线评测（[v2 report](../runs/exp_micro_v2/micro_exp_report.json) / [v2.5 report](../runs/exp_micro_v2_5/micro_exp_report.json)）：`v2` 达 `S1 93.1% / S3 97.9% / S4 69.6%`（全面碾压规则基线 `26.4% / 29.8% / 49.3%`）；`v2.5` 在含 6 只内环堵路怪的新 `S4` 上首度取得正均值回报 `+10.2`、`S0 95.7% / S1 86.1% / S3 97.9% / S4 46.4%`（超规则 `44.9%`，建筑损毁 `-55%`），`PtrEnemy` 频次暴涨 `7.6×`。
    - **实机 A/B 全面超越规则基线（含真 900% 腐蚀荒原 `VO`）**：
      - `BR/20261216`（190%，5 扇区）：规则 `D09H04` → `v2 D17H09 (92 人, 0 科)` → **`v2.5 D14H09 (152 人, +363 G/8h, 3 锯木, 2 农田, 木工坊 + 4 科技 TechBallista/Farms/Sniper/Lookout, PtrEnemy 447 → 1,406)`**；
      - `DS/20261219`（295%，`1.65×` 噪）：`v2 D07H16` → 规则 `D09H13` → **`v2.5 D10H16 (144 人, +357 G/8h, 5 锯木, 2 封墙, PtrEnemy 165 → 948 彻底清空北口荒漠僵尸)`**；
      - **真 900% `VO/20261219`（`FactorPop=1.5, 80d`，贴脸大僵尸村 + 4 巨人）**：`v2 D09H02 (82 人, 0 墙)` → **`v2.5 D12H20 (102 人, +329 G/8h, 1 封墙, 25+ 帐篷, PtrEnemy 525 → 1,168)`**，零兵营纯 5 兵在真 900% 上成功静音清出西北走廊并撑过 Wave 1！
  - **`S2_Specials` 根因修复 + `exp_micro_v2_6` + 实机建筑/弩车修复与 Run 40a/40b + `v14h_fm` 启动（2026-12-19）**：
    - 2 秒诊断定位 `S2_Specials` 原 `0/64` 归零源于 `ACT_GUARD_BLDG_0` 把 8 兵叠在 `(28, 28)` 同像素点遭毒液 AOE 一口团灭；已在 [`micro_sandbox.py`](../tab_ai_prep/micro_sandbox.py) 与 [`live_neural_micro.py`](../tab_ai_prep/live_neural_micro.py) 改为 `r = 4.2` CC 外环散开站位。[`exp_micro_v2_6`](../runs/exp_micro_v2_6/micro_exp_report.json)（`220` upd, `11m28s`）验证 `S2_Specials` 由 `0% → 32.3%`、`sniper_strongest` 由 `67% → 82.5%`，但 `lr=2.5e-4` 偏大导致 `S4` 回落至 `33.3%`，实机暂继续沿用综合更强的 `tab_exp_micro_v2_5.onnx`（`wr 67.8%, ret +10.2, S4 46.4%`）。
    - **实机两处卡点修复 + 宏观高噪图标定（`53/53` Python 单测全绿）**：① [`live_tactical_micro.py`](../tab_ai_prep/live_tactical_micro.py) 将 `HOUSING_BUILDING_TYPES`（`13.5 → 11.0`）与 `CORE_INFRA_BUILDING_TYPES`（`WoodWorkshop / SoldiersCenter / MillWood / Foundry / Market / Bank`，`10.5 → 6.5`）及 `TURRET_BUILDING_TYPES`（`Ballista / Shock / Exec`，`7.5 → 4.5`）分层；② [`run_live_ai_match.py`](../scripts/run_live_ai_match.py) 解锁防御塔后允许向通电前缘投影独立弩车，消除 `BR/20261216` 点出 `TechBallista` 后整局禁掉 `Fortify_Chokepoint` 的掩码锁死；③ [`spatial_zombie_sim.py`](../tab_ai_prep/spatial_zombie_sim.py) 补齐 `DS/VO` 高噪图（`noise_mul >= 1.25`）在裸露防线超出静音游侠数、迫使士兵/狙击守口开枪时的局部枪声噪声峰（普通图与全游侠/封墙守口保持 `0` 额外噪声）。
    - **实机 Run 40a/40b（`32/32` 存档完好，`0` 违建，`GameBridge 0 missing`）**：Run 40a（真 900% `VO/20261219`）`MillWood` 落位成功率由 `1/5` 升至 **`4/4`（100%）**（`D09H20`）；Run 40b（`BR/20261216`）在宏观 `D03` 触发 `W=0, E=1` 罕见软锁（0 墙 0 弩车 0 兵营）的情况下，**`v2.5 + r=4.2` 纯 5 兵（`peak_active_groups=5`, `PtrEnemy=2,072`）硬扛 5 面开阔口与 Wave 1 撑至 `D17H10`（超规则 `+8.3` 天、超此前 `v2.5` `+3.0` 天）**！
    - **`prod_vanilla_v14h_fm` 完工（`120×H160`, `2h29m42s`, [`benchmark_prod_vanilla_v14h_fm.json`](../models/benchmark_prod_vanilla_v14h_fm.json)）——全面刷新未见 48 张真图 4 套件历史新高（同新物理基线 `v14g_fm` → `v14h_fm`，`512` 局/套件，`d=0.95`）**：
      - `stage1_solo_test`：`wr 97.07% → 97.66%`，`col_end 344.6 → 361.1`（胜局 `391.3`），**`stray_leaks 0.62 → 0.47 (-24.2%)`**、`wc 80.1% → 83.0%`、`barracks 1.30 → 1.47`（验证高噪图哨兵枪声标定已转化为真实防漏兵纪律）；
      - `stage2_solo_test`：均峰人口 **`791.1 → 1,001.0 (+26.5%，首破千人！)`**、`col_end 714.1 → 926.6 (+29.8%)`、`econ_g8h +1,181.6 → +1,632.9 (+38.2%)`、`cr 1.48 → 1.85 (+25.0%)`、`sl 3.12% → 1.95%`、`comp 2.3831 → 2.6310 (+10.4%)`；
      - `stage2_coop_test`（零样本）：`wr 48.44% → 48.63%`、`col_end 478.9 → 538.3`、`comp 1.0923 → 1.1542 (+5.7%)`；
      - **`full_solo_test`（80–100d + 360° 终极尸潮）**：**`wr 20.12% → 25.39%`（`130/512`，相对 `+26.2%`，首破 25%！）**、官方分 **`10,285 → 12,800 (+24.5%)`**、均峰人口 **`1,209.5 → 1,685.6 (+39.4%，胜局 2,856.7！)`**、终局人口 **`576.1 → 1,116.9 (+93.9%)`**、净金 **`+328 → +1,523 (4.64×)`**、产油 **`6.0 → 10.7 (+78.3%)`**、控区 **`2.29 → 2.65`**、均军力 **`139.2 → 239.8 (+72.3%)`**、胜局死神 **`4.46 → 4.92`**、软锁 **`0.00%`**、`comp 0.3766 → 0.4750 (+26.1%)`；ONNX 单核 CPU 仅 **`0.923 ms`**（`3.11 MB`）。
    - **1:1 原版 `4×4` `LayerActivity` 宏格噪音引擎 + 弩车精确 3 工人修复（CPU 侧并行完工，`54/54` 单测全绿）**：依据反编译 `ZX.ZXLevelState` / `ZXSystemGameLevel` / `ZXEntity.#=zNLBMDZtSEulr()`，将 [`micro_sandbox.py`](../tab_ai_prep/micro_sandbox.py) 升级为精确 `14×14`（`4×4` 宏格）`int32 LayerActivity`（每 `2.0s` = `8` 步整格 `>>= 1`、原版 `ZXRules` 单发 `Activity` `Ranger=1 / Soldier=3@0.45s / Sniper=10@1.65s / Thanatos=20@2.60s`、僵尸听觉按半径 `WatchRange*4` 取**单宏格 `max(floor(cell * floor(20*alpha) / d²))`** 而非多格求和，单位噪声观测 `sf[:,12]` 直读脚下 `4×4` 宏格，横移 `4` 格换格即降 `0`），并同步更新 [`live_neural_micro.py`](../tab_ai_prep/live_neural_micro.py) 的实机 `4×4` 宏格追踪器与 [`run_live_ai_match.py`](../scripts/run_live_ai_match.py) 的原版精确防御塔成本掩码（`Ballista 3Wk / Shock 2Wk / Executor 5Wk`）、精确 `4.0h` 宏观决策节拍及移除 `TechLookoutTower` 伪抢跑。
    - **`v14h` Stage B 选址融合 + `exp_micro_v2_7` + 实机 Run 41a–e 联测（`32/32` 存档完好，`0` 违建）**：
      - Stage B（`14m07s`）导出 [`tab_teammate_fused_v14h.onnx`](../models/tab_teammate_fused_v14h.onnx)（`3.72 MB`，单核 CPU `1.96 ms`），选址回报创新高 **`ret = 124.94*` / `dual = 32.5%` / `‖W_ctx‖ = 0.079`**；实机 `BR/20261216` 双排砖块对齐由 `51.9%/25.9%` 跃升至 **`64.2%/47.2%`**；
      - [`exp_micro_v2_7`](../runs/exp_micro_v2_7/micro_exp_report.json)（`11m46s`, `lr=8e-5`）在 1:1 原版 `4×4` 噪音沙盒上以 **`wr 77.5% / ret +37.6 / comp 82.5*`** 超越新物理规则基线（`76.2%`），其中 **`S1 100.0% / S2 51.6% / S3 95.7% / S4 47.8%`**；
      - **Run 41a–e 实机 A/B 关键结论**：① `MillWood` 在 `VO/BR/DS` 全部达到 **`18/18`（100%）**、`4.0h` 节拍根治 `BR` Day 3 `W=0/E=1` 软锁并将木工坊提速至 `D07`（`154` 人口）；② 精准定位 `v2.7` 在 `Run 41d`（`VO 900% D05H06`）回退的根因为 [`live_neural_micro.py`](../tab_ai_prep/live_neural_micro.py) 中 `ACT_ATTACK_NEAREST` 未过滤 `e_awake` 且绕开了顺序防扎堆，并同步修补 [`micro_sandbox.py`](../tab_ai_prep/micro_sandbox.py) 零唤醒时 `argmin=0` 边界（Python 全量单测升至 **`56/56` 全绿**）。
      - **Run 42a 实机复测（真 900% `VO/20261219`，`v14h + v2.7 修复版`，无录屏，`32/32` 存档完好，`0` 违建）**：10 行修复后 `v2.7` 无需重训即从 `D05H06` 飙升至 **`D11H01`（`+5.8` 天）**、人口 **`110`**（超 `v2.5` 的 `102` 人）、`Day 03 21h` 落木工坊、`2` 科技（`TechWoodHouse` D5 / `TechFarms` D6）、`MillWood 4/4 (100%)`、前 10 天 `CC=5000` 无伤且 5 兵满编（`PtrBldg=1,116 / PtrEnemy=996 / AttackNearest=497`, `1.75 ms` CPU），正式实机验收 `tab_exp_micro_v2_7.onnx`。
      - **`v14h_fm` 256 局 FullMatch 逐动作解剖、`v14i` 偏置唤醒未见图暴涨与 4 阶段并行架构 `prod_vanilla_v14j_fm` 上线**：
        - 确认 `v14h_fm` 败局（`188/256`, `71.8%` 死于 Day 60+）卡死在 **`a24 Clear_Region`（`0.52%`, `gap 3.62`）** 与 **`a7 Build_Iron`（`1.06%`, `gap 2.17`）**，已在 [`surrogate_env.py`](../tab_ai_prep/surrogate_env.py) 新增贴脸大僵尸村（`d<=46, pool>=25`）Day 8–29 零女妖试探流与随人口自适应的冗余风车软惩罚（`> 45 + 0.06*col`）；
        - 4 项偏置唤醒（`7:1.2,13:0.8,21:0.6,24:1.8`）零步即把 48 张未见测试图 `full_solo_test` 胜率由 **`22.85% → 34.18%`（`+49.6%` 相对增幅，`175/512`，官方分 `11,283 → 16,189`，铁/油 `11.2/10.1 → 41.8/20.1`，胜局重装 `5.98 → 32.80`）**；
        - 通过 CPU 优势 X-Ray 拆解彻底破案 `v14i/i2/j` 连降根因：固定偏置 `{7: 1.2, 24: 1.8}` 触发了 `138` 次高铁爆建（`i>=28`, `adv=-0.464`）与 `80` 次清图空转/波期弃防（`adv=-0.054/-0.176`），以 7:1 淹没了正优势样本；现已修补 [`surrogate_env.py`](../tab_ai_prep/surrogate_env.py) 与 [`run_live_ai_match.py`](../scripts/run_live_ai_match.py) 的 `ACT_CLEAR_REGION` 掩码（禁清图中途来回拉扯、禁波前 `<=24h` 及尸潮进攻期弃防，全量 Python CPU 单测 **`58/58` 绿**），CPU 对照验证 **零人工偏置 + 4 阶段 + 新掩码** 下 5 项后期关键动作 GAE 优势**全部翻正**（`Iron +0.065 / Oil +0.192 / UnitT +0.022 / Hv +0.060 / Clear +0.495`，爆建铁矿降至 `10`）。
        - **`prod_vanilla_v14k_fm → v14k2_fm` 4 阶段并行架构大捷（`2h33m`, [`benchmark_prod_vanilla_v14k2_fm.json`](../models/benchmark_prod_vanilla_v14k2_fm.json)）——零偏置 5 套件全面刷新未见 48 张真图历史纪录（`512` 局/套件，`d=0.95`）**：
          - `stage1_solo_test (D20)`：`wr 96.48%`、**`soft_lock = 0.00%`**、`pk = 358.8`、`comp 1.9700`；
          - `stage2_solo_test (D50 扩张)`：`wr 74.41%`、`pk 1,091`、`cr 2.88`、`i/o 13.4/8.9`、`sl 0.39%`、`comp 1.9533`；
          - `stage3_solo_test (D70 兵力)`：`wr 65.62%`、**`Sn/Hv = 92 / 13.2`（`3.7×` 重装）**、`oil 17.3`、`comp 2.0929 (+14.0%)`；
          - `stage2_coop_test`（零样本）：`wr 42.77%`、`pk 639`、`comp 0.8180`；
          - **`full_solo_test (80–100d + 360° 终极尸潮)`**：**`wr = 39.84%`（`204/512`，相对 `v14h_fm` `22.85%` 暴涨 `+74.4%`！超越带人工偏置的 `v14i_upd0` `34.18%`）**、官方分 **`18,495.3 (+63.9%)`**、均军力 **`302.6`**（`Sn 100.8 / Hv 15.68`，胜局重装 **`34.57`**）、产油 **`19.6`**、控区 **`3.76`**（胜局 **`5.52`**）、**`soft_lock = 0.00%`**、**`comp = 0.7088 (+72.2%)`**，单核 CPU 推理 **`0.858 ms`**；
          - **`prod_vanilla_v14k3_fm` 夜间二段精调收尾与冠军选型（`100×H160`, `2h33m`, [`benchmark_prod_vanilla_v14k3_fm.json`](../models/benchmark_prod_vanilla_v14k3_fm.json)）**：训练验证集 `S2/S3` 虽冲高至 `89% / 77%`，但 48 张未见真图评测显示其最佳点（`FM wr 39.65% / comp 0.7042`）与 `v14k2_fm` 持平而末期 `last.pt` 回落至 `34.77%`，因此最终选定 **`prod_vanilla_v14k2_fm`**（`FM wr 39.84% / comp 0.7088 / soft_lock 0.00% / 0.858 ms`）为当前零偏置 4 阶段宏观冠军。
        - **Stage B 选址融合创新高 + `exp_micro_v2_8` 对标 + 5 图实机回归（Run 43a–43i，全静默后台，0 违建，`58/58` 单测全绿，`32/32` 存档完好，2026-12-20 晨）**：
          - **Stage B 融合（`29m36s`, [`fused_pipeline_report.json`](../runs/prod_vanilla_v14k2_fm_stageB/fused_pipeline_report.json)）**：导出单文件融合模型 [`tab_teammate_fused_v14k2.onnx`](../models/tab_teammate_fused_v14k2.onnx)（`3.72 MB`，单核 CPU **`1.831 ms`** 均耗 / `1.94 ms` P95），创下选址沙盒全历史最高回报 **`ret = 125.83*`**（超越 `v14h` `124.94` 与 `Oracle Expert` `100.86`）、`sust_pop = 165.5`、`n_houses = 80.9`、`dual = 31.8%`、`hsurv = 43.3%`、**`fail_key = 39.34%`（历史最低）**、`‖W_ctx‖ = 0.1105`；
          - **微操 `exp_micro_v2_8` 精调对标（`5m29s`, [`micro_exp_report.json`](../runs/exp_micro_v2_8/micro_exp_report.json)）**：无 KL 锚定冷启 Adam 在 `upd 20` 止步于 `wr 70.3% / comp 69.88`（低于 `v2.7` 的 `wr 77.5% / comp 82.5*`），已果断弃用并保留 **`tab_exp_micro_v2_7.onnx`** 为微操冠军；
          - **4 处实机执行驱动修复（[`run_live_ai_match.py`](../scripts/run_live_ai_match.py) / [`live_tactical_micro.py`](../tab_ai_prep/live_tactical_micro.py)）与 5 图实机验证（Run 43a–43i，全静默、`GameBridge 0 missing (verified=552)`、`0` 违建）**：
            1. 放宽 `Fortify_Chokepoint` 锚定墙阈值（`min_cc_dist 13.0→9.0, min_span 3→2`）+ 宽域炮塔回退 + 失败口子 `40h` 退避 → **Run 43b（`BR/20261216`）第 6 天首次实机贴崖封死西口 `t=52`**（`D06H06 Fortify_Chokepoint ok=1`，截图目视核验），并同步解决采石场 `<8` 兵安全距离 `8.5→5.5` 死锁（Run 43g 成功落采石场，油井保持 `8.5`）；
            2. 修复 `wood_starved_grid` 的 `wood < 20` 严格不等号（改 `<= 25`）并拦截零锯木厂且 `E >= 8` 时风车烧光最后 `20W` + 在 `Ballista/ShockingTower/Executor` **研发完成**瞬间清空 `last_wall_chk_h` → **Run 43h（`BR/20261217`）锯木厂由 `D09` 提前 6 天至 `D03H09`，人口峰值由 `118 → 154 (+30.5%)`，`tent_in_dual 87.5% / exact_brick 72.5%`（`57/57` 选址命中、`0` 回退）**；
            3. 跨图总览：`AL/20261219`（Run 43f）纯 5 兵存活至 **`D27H14`**（`4` 项科技 `TechBallista/Sniper/Farms/WoodHouse`，`PtrEnemy 2,789`）；`BR/20261217`（Run 43g/h）达 `D17H19 (118人, 2科)` / `D17H09 (154人, 87.5% 双排)`；`BR/20261216`（Run 43a/b/c/i）`D09–D13H04`（`130–140` 人、`D07–D08` 木工坊、`D09–D10` `TechBallista`）；`DS/20261219`（Run 43e）`D07H03 (98人, D05木工坊)`；真 900% `VO/20261219`（Run 43d）`D05H13 (40人, D04木工坊，第 2 天北方裸帐篷拉跑尸掉 2 游侠)`。按晋升规则，默认别名 [`tab_teammate_fused.onnx`](../models/tab_teammate_fused.onnx) 仍保留 `v12_b2_2`（`BR/20261216 D39H21 / 322 人`），`v14k2` 作为独立高胜率融合模型归档待下一阶段对标实机早期兵营/风车配比后切换。
        - **`v15_exact` 全量原版内存数值复核（12 项实证修正）+ 精确原版三联校准（`exp_micro_v2_10` / `prod_vanilla_v15b_exact` Stage A+B）+ 实机三图回归（Run 44a–44c，2026-12-20 午）**：
          - **原版权威数据抓取与反编译审计（[`04_VANILLA_LEDGER_AUDIT.md`](04_VANILLA_LEDGER_AUDIT.md)）**：扩展 `ControlServer.cs` 的 `ai_dump_rules`（C# 单测 `147/147` 全绿、`GameBridge 0 missing (verified=560)`、`Harmony Classes OK=359`），导出真机内存 [`vanilla_zxrules_full.json`](../data/vanilla_zxrules_full.json)（`67` 实体、`35` 科技、`7` 升级、`6` 主题、`127` 市长），并反编译核验 `CLife`、`CMovable`、`CEnergyTransferer`、`SysMiniMapUpdater`、`Building` 与 `ZXBehaviour`，定位并修复 **12 项与原版偏离的数值设定**（核心项：拆除虚构石墙护甲 `WallStone Armor=0.0`、补齐 `TechFoundry 1000G / TechOilPlatform 1200G / TechLookoutTower 300G` 科技前置、对齐精确 `RunSpeed` `Weak 0.40 / Runner·Chubby·Venom 1.75`、精确 `Harpy 100 DPS` / `Giant 200 DPS` / `Sniper 1.66s` 前摇 / `Thanatos Rocket 70 dmg, rng=10, act=500, VDF=1.0`、精确 `240` ticks = `8.0s` 错峰噪音轮询、精确主题系数 `AL noise=0.50/energy=1.30/spd=0.80`·`DS noise=1.30`·`VO noise=1.00`、精确供电/互斥半径 `CC=11.0 / Tesla=9.0 / Market·Bank·Warehouse=15.0 / Aura=13.5`）。自动化审计 [`audit_vanilla_ledger.py`](../scripts/audit_vanilla_ledger.py) 达成 **`golden_max_err = 0, table_mismatches = 0`**，Python 全量单测 **`59/59` 全绿**（新增 `test_v15_exact_vanilla_audit_parity`）。
          - **微操精确原版校准（`exp_micro_v2_10`，[`tab_exp_micro_v2_10.onnx`](../models/tab_exp_micro_v2_10.onnx)，`1.135 MB`，CPU `N=5: 0.183 ms / N=25: 0.556 ms / N=100: 1.987 ms`）**：精确物理下 `v2_7` 的 `S2_Specials` 骤降至 `27.4%`（`comp 98.6`）；经 `v2_9 → v2_10` 校准后综合分飙升至 **`comp = 124.7*`（超 `v2_7` `+26.1`、超规则基线 `105.5` `+19.2`）**，`S0_Perimeter = 100.0%`、`S1_ClearNoise = 100.0%`、`S3_WaveFlank = 100.0%`（规则 `68.1%`）、`S4_EarlyExpand5Flank = 97.1%`（规则 `76.8%`）、`S2_Specials = 37.1%`（末期 `41.9%`），战损建筑 `0.26`（规则 `0.78` 的 `1/3`）。
          - **宏观 + 选址精确原版校准（`prod_vanilla_v15b_exact`，`3h 24m`，反塌缩配方 `LR=3.5e-5 / KL=0.08 / ent=0.005 / warmup=14 / H=160`）**：
            - **Stage A（48 张未见图 × 5 套件，`512` 局/套件，`d=0.95`，[`benchmark_prod_vanilla_v15b_exact.json`](../models/benchmark_prod_vanilla_v15b_exact.json)）5/5 完胜校准前 `v14k2_fm`**：`stage1_solo (D20)` 胜率 `93.55% → 94.73%`（**早期兵营 `0.95 → 1.58 (+66%)`、兵力 `12.1 → 16.9 (+40%)`**）；`stage2_solo (D50)` 胜率 **`54.10% → 61.13% (+7.03%)`**（金收入 `1,088 → 1,215`、`comp 1.200 → 1.410`）；`stage3_solo (D70)` 胜率 **`43.55% → 48.44% (+4.89%)`**（产铁 `12.7 → 16.7 (+31%)`、军力 `212 → 246`、`comp 1.139 → 1.320`）；`stage2_coop`（零样本）胜率 **`31.05% → 40.43% (+9.38%)`**（官方分 `14,279 → 20,434 (+43.1%)`）；`full_solo (80–100d)` 胜率 `22.07% → 23.24%`、存活进度 **`67.7% → 73.2% (+5.54%)`**、官方分 **`9,633 → 11,035 (+14.5%)`**、`soft_lock = 0.00%`、单核 CPU `0.923 ms`。
            - **Stage B 精确半径融合（[`tab_teammate_fused_v15_exact.onnx`](../models/tab_teammate_fused_v15_exact.onnx)，`3.72 MB`，单核 CPU `1.933 ms` 均耗 / `2.138 ms` P95，[`fused_pipeline_report.json`](../runs/prod_vanilla_v15b_exact_stageB/fused_pipeline_report.json)）**：精确半径 `CC=11 / Tesla=9 / M·B·W=15` 沙盒下最佳点（`upd 100`）回报 **`+50.03*`**（较未校准 `v14k2` `+41.70` 提升 `+8.33`，超 `Oracle Expert +3.75` 达 **`+46.28`**），`sust_pop = 133.9`、`n_houses = 71.1`、`dual = 28.0%`（`upd 120` 达 `30.2%`）、`fail_key = 79.7%`（`upd 120` 降至 `77.1%`）、`‖W_ctx‖ = 0.1572`。
          - **3 图静默后台实机回归（Run 44a–44c，全 `0` 违建、`GameBridge 0 missing (verified=560)`、`Harmony 359/359`、`32/32` 存档完好，无录屏）**：
            - **Run 44b（`BR/20261217`，`FactorPop=1.0, 80d`）重大突破**：存活至 **`D39H01`（`70,275` ticks，较 Run 43h `D17H09` 暴涨 `+21.7` 天 / `2.25×`！）**，仅靠开局 5 兵 + **8 座弩车 + 3/4 封口墙** 稳守前 4 波，研发 6 项科技（`D10 Ballista / D11 Sniper / D12 Farms / D14 WoodHouse / D15 Market / D16 StoneWorkshop`）；选址 **`102/102` 全命中（`0` 回退，双排 `70.8%` / 精确砖块 `50.0%`）**；`v2_10` 微操 `1,518` 次（均耗 `1.138 ms`，`AttackNearest=2672 / PtrEnemy=1411 / MoveKite=176`）。瓶颈定位：仅 1 座锯木厂（`+6W/8h`）且 `S=10 < 20` 未拓电采石落兵营，木材每次到 `20–24W` 即落新弩车（`20W`）导致凑不够农场（`30W`）。
            - **Run 44a（`BR/20261216`，`FactorPop=1.0, 80d`）**：`D09H13`（峰值 `102` 人、`D01H09` 锯木厂、`D05H06` 东北口贴崖封墙、`D08` 双采石场；选址 `74/74` 全命中、精确砖块率由 Run 43i 的 `39.6%` 升至 **`49.1%`**、`Tesla` 距 CC `[9.85, 10.77, 13.04]`）；`D07–D08` 两次 `Build_TechFacility` 因前期高密住宅占满内圈缺少 `3×3` 空位失败，随后东北湖角漏进感染源滚雪球破防。
            - **Run 44c（真 900% `VO/20261219`，`FactorPop=1.5, 80d`）**：`D02H17`（峰值 `58` 人，选址 `19/19` 全命中、`Tesla 9.06`、`0` 违建），因开局南侧贴脸巨型僵尸村 + 900% 高密跑尸圈，第 1–2 天快速外扩 13 帐篷后无墙防线被 900% 跑尸压垮。
            - **默认别名策略**：因 `BR/20261216` 尚未超越 `v12_b2_2`（`D39H21 / 322` 人），按晋升规则保留 [`tab_teammate_fused.onnx`](../models/tab_teammate_fused.onnx) 指向 `v12_b2_2`；精确原版校准组合 [`tab_teammate_fused_v15_exact.onnx`](../models/tab_teammate_fused_v15_exact.onnx) + [`tab_exp_micro_v2_10.onnx`](../models/tab_exp_micro_v2_10.onnx) 独立归档，为下一轮 `v15c` 精确原版长程冲刺（把 `FM wr` 从 `23.2%` 推至 `45%+` 再切 `pure_outcome` 纯官方分训练）提供干净零误差底座。
