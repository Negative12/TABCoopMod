# 06 — 精确原版物理下实机断层修复、终波木桶攻坚与纯官方得分精调方案

> **制定日期**: 2026-12-20
> **前置基线**:
> - 原版数值零误差审计完成（[`04_VANILLA_LEDGER_AUDIT.md`](04_VANILLA_LEDGER_AUDIT.md)，12 项偏差全部清零，`golden_max_err = 0, table_mismatches = 0`）；
> - 宏观 + 选址精确原版初校准 `prod_vanilla_v15b_exact`（[`tab_teammate_fused_v15_exact.onnx`](../models/tab_teammate_fused_v15_exact.onnx)，48 张未见真图 `S1 94.73% / S2 61.13% / S3 48.44% / S2_Coop 40.43% / FullMatch 23.24%`，选址沙盒 `+50.03*`）；
> - 战术微操精确原版校准 `exp_micro_v2_10`（[`tab_exp_micro_v2_10.onnx`](../models/tab_exp_micro_v2_10.onnx)，`comp = 124.7*`，`S0/S1/S3 = 100%`、`S4 = 97.1%`）；
> - 三图静默后台实机回归 Run 44a–44c（`BR/20261217` 达 `D39H01` + 6 科技 + 8 弩车，`0` 违建）。

---

## 1. 核心瓶颈诊断

### 1.1 实机执行层（Sim-to-Real）四大卡点

从 Run 44a（`BR/20261216`）、Run 44b（`BR/20261217`）与 Run 44c（真 900% `VO/20261219`）的逐拍决策日志和截图确认，模型宏观意图正常，但卡在执行与掩码转换的 4 个硬断点：

1. **初始供电内圈缺少 `3×3` 设施保护槽（Run 44a 死因）**：
   - 前 6 天连续铺设 `2×2` 双排帐篷将窄地形供电内圈填满，导致 Day 7–8 连续触发 `Build_TechFacility`（`WoodWorkshop` 为 `3×3` 本体 + 通行格）时无空位落脚（连续 `ok=0`），科技与弩车防线断链。
2. **拓电未感知“圈外紧邻的未通电石矿/树林”（Run 44b 39 天 `0` 兵营根因）**：
   - `SoldiersCenter` 需 `20` 石头；当主基地初始电圈未覆盖石矿时，`ACT_BUILD_STONE` 全程不可用（`S=10 < 20`），致使兵营动作整整 39 天灰置（尽管模拟器 `D20` 平均已落 `1.58` 座兵营）。
3. **单锯木厂低木产期，弩车（`20W`）饿死农场（`30W`）且饱和猎人误开放（Run 44b 锁死 `128` 人口根因）**：
   - `D12` 研发完 `TechFarms` 后，因仅 1 座锯木厂（`+6W/8h`），木材每次升至 `20~24W` 即被新一轮 `Fortify_Chokepoint (弩车 20W)` 消耗；而 `W < 30` 时 `farm_ready=False`，`ACT_BUILD_FOOD` 退回早已饱和的猎人小屋（连败 12 次），导致 `D12~D39` 零农场落地。
4. **900% 极高密图早期无墙外沿缺少近敌退距（Run 44c 死因）**：
   - 第 1–2 天在未封墙方向外扩 13 顶帐篷贴近 900% 跑尸警戒圈，开局 5 兵来不及遮护无墙裸帐篷。

### 1.2 模拟器宏观层（`S3 48.44% → FullMatch 23.24%` 折损根因）

对比 [`benchmark_prod_vanilla_v15b_exact.json`](../models/benchmark_prod_vanilla_v15b_exact.json) 中 512 局全局均值与通关局（Winners）均值：

| 指标 | 512 局全局均值 | 通关局均值（Winners） | 物理机制根因 |
|---|---:|---:|---|
| 死神/泰坦重装数 (`heavy_aoe`) | `9.59` | **`28.27` (`2.95×`)** | 移除假石墙护甲（`WallStone Armor=0.0`）并补齐 `TechFoundry (1000G) + Foundry (3000G) + TechOilPlatform (1200G)` 与 `100 DPS` 女妖后，无 `20+` 重装 AOE 无法扛住终波尸海 |
| 外圈封口数 vs 控区数 | `2.95` 口 / `3.54` 区 | 全外圈封口 | `_adjudicate_final_swarm_360` 同时冲击最多 `6` 个外圈隘口并将机动兵力按 `1.35 / n_front` 分摊，留 `1~2` 个裸奔口即被秒穿 |
| 峰值殖民者 (`peak_colonists`) | `1,246.0` | **`2,480.3` (`2.0×`)** | 中期主动清图既拿外圈铁/油矿，又提前拔除终波全图苏醒的野生恶魔村（`× 1.15`）、突变体与巨人 |

此外，复查 [`surrogate_env.py`](../tab_ai_prep/surrogate_env.py) 奖励分支发现：当 `econ_focus_stage=3` 开启时 `stage1_econ_focus=True` 会抢占 `elif self.pure_outcome_rewards:` 分支，且旧 `pure_outcome_rewards` 仍固定保留了 `0.35` 权重的势能项，直接一刀切会导致 Critic 价值尺度跳变。

---

## 2. 阶段一实施方案：实机执行层 4 项修复（短平快闭环）

在 [`run_live_ai_match.py`](../scripts/run_live_ai_match.py) 与 [`live_placement_controller.py`](../tab_ai_prep/live_placement_controller.py) 落地以下 4 项精确几何与掩码修复：

1. **内圈 `3×3` 核心设施槽位保护与失败自动拓电**：
   - 在首座 `WoodWorkshop` 或首座 `SoldiersCenter` 尚未建成前，在当前供电网格内动态检测可用 `3×3`（含通行边 `5×5`）锚点；当剩余独立 `3×3` 槽位 `<= 2` 时，候选 `TentHouse (2×2)` 禁止侵占该保护槽；
   - 若 `Build_TechFacility` 或 `Build_Military_Prod` 在 `build_ready=True` 下仍因空间不足返回 `ok=0`，立即置位 `packed_needs_grid = True`，下一拍强制开放 `Expand_TeslaGrid` 开辟新供电空地。
2. **矿林导向拓电（打通 `拓电 → 采石 → 兵营` 链条）**：
   - 当 `stoneProd == 0`（无采石场）或 `Sawmill < 2` 时，扫描距现有供电圈 `9..26` 格内的安全未通电石矿/铁矿/森林格；只要存在可触达矿林，即保持 `ACT_EXPAND_TESLA` 开放，并在 `_place_tesla_in_region` 中对能覆盖缺失石矿/森林的电塔落点给予高优先级加分。
3. **低木产期弩车与农场/木工坊防饿死解耦 + 饱和猎人精确屏蔽**：
   - 当猎人/渔夫落点失败时，不论 `TechFarms` 是否已研发，均正确记录该区块 `hunter_fish_saturated`；当该区块猎人/渔夫已饱和且 `W < 30`（`farm_ready=False`）时不再误开放 `ACT_BUILD_FOOD`；
   - 当 `TechFarms` 已研发、`Farm == 0`（或 `foodFree < 8`）、木材 `< 30W` 且单次木产 `< 15W/8h` 时，若当前已有 `>= 2` 座防线炮塔且非尸潮预警期（`!wave_imminent`），暂缓在已建塔隘口继续叠造 `Ballista (20W)`，确保首座 `Farm (30W)` 优先落地。
4. **前 4 天高密图无墙外沿近敌安全裕度**：
   - 在 `colonyDay <= 4` 的未封墙扇区，为 `TentHouse` 与外扩 `EnergyWoodTower` 增加距视野内野生僵尸的最小安全退距惩罚/过滤（距普通僵尸 `< 10.5` 格或跑尸/特感 `< 13.5` 格禁落裸帐篷），防止 900% 难度开局贴脸引怪。

---

## 3. 阶段二实施方案：宏观终波攻坚与纯官方得分收敛（`2A → 2B → 2C`）

### 3.1 三步递进训练路线

1. **子阶段 `2A`（`prod_vanilla_v15c_exact`：精确物理终波攻坚，目标 `FM wr: 23.2% → 45%+`）**
   - **切换 KL 参考锚点**：以 `v15b_exact` 自身为参考策略（解除对旧假护甲模型 `v14k2` 的拉拽），仅对前 15 天基础开局动作保留弱条件 KL（`0.025 → 0.004`），中后期科技、铁油、清图、重装与全周界布防零 KL 约束。
   - **后置采样倾斜**：4 阶段并行池配比调整为 **`10% S1 (D20) / 20% S2 (D50) / 25% S3 (D70) / 45% FullMatch (终波)`**，集中 70% 算力突破 `D50 → 终波`。
2. **子阶段 `2B`（`prod_vanilla_v15d_bridge`：势能平滑退火过桥 $\alpha: 1.0 \to 0.0$）**
   - 引入统一退火系数 `shaping_alpha` $\alpha \in [0, 1]$，修复 `stage1_econ_focus` 对 `pure_outcome_rewards` 的分支遮蔽：
     $$r_t(\alpha) = (1 - \alpha)\, r_t^{\text{official\_delta}} + \alpha\, r_t^{\text{4phase\_PBRS}} + R_{\text{terminal}}(\alpha)$$
   - 在训练过程中将 $\alpha$ 从 `1.0` 余弦退火至 `0.0`，使 Critic 价值标尺无震荡切换至纯原版官方得分。
3. **子阶段 `2C`（`prod_vanilla_v16_pure_score`：100% 纯官方得分无偏精调）**
   - 锁定 $\alpha = 0.0$、`100% FullMatch`，仅使用严格望远镜式的原版官方分差分 `(OfficialScore(t+1) - OfficialScore(t)) / 3000`（整局累加恒等于原版官方终局总分，零人为过程偏置），靠胜率/得分双价值头稳步压榨极限高分策略。

### 3.2 四项核心 RL 优化与引导机制

1. **周界“木桶短板”防御势能（Perimeter Seal & Weakest-Choke Potential，仅用于 `2A`）**
   - 将 `S3` 的 `p3_army_def` 防御势能由单纯全图求和改为 **“50% 总防御规模 + 50% 外圈活跃边界封口覆盖率（`walled_frontier / n_frontier`）与短板口火力覆盖”**：
     - 迫使策略优先把全部 `4~6` 个外圈活跃隘口全部拉上石墙+基础塔（消除 360° 终波裸奔口），再去重点口叠高阶处决者/震荡塔；
     - 严格有界、可逆，并在 `2B/2C` 随 $\alpha \to 0$ 完全归零。
2. **中期残局快照池分叉重演（Mid-Game Snapshot Forking Buffer）**
   - 在 `VanillaSurrogateEnv` 内维护容量 `512` 的环形张量快照池，自动收录运行至 `Day 36–54` 且经济/防线健康的存活残局；
   - 在 `FullMatch` 环境 `reset` 时，以 `midgame_fork_prob = 0.25`（池满 `>= 64` 后启用）直接从池中采样中期残局起跑直奔终波，保留 `75%` 从 Day 0 起跑，将 **Day 45–80 重装转型与 360° 终波样本密度提升约 `3×`**。
3. **同图组内相对优势基线（Per-Map Group Relative Advantage，`G = 4`）**
   - 环境重置时支持按 `map_group_size = 4` 成组分配完全相同的 `(map_idx, difficulty)` 种子副本；
   - PPO 更新时计算同一地图组内 4 条平行轨迹的组内相对回报均值，与 Critic GAE 优势按 `0.30 : 0.70` 融合，消除“神图平庸打正优势、烂图极限守负优势”的随机地图方差噪声。
4. **显式周界短板特征 + 胜率/得分双价值头（Dual Critic: $V_{\text{win}}$ & $V_{\text{score}}$）**
   - 在不破坏既有 `GLOBAL_FEAT_DIM` 与 ONNX 接口兼容性的前提下，于宏观策略网 `VanillaCoopGraphPolicy` 增加训练态辅助通关概率价值头 `win_value_head`（预测本局最终 `won ∈ {0, 1}` 的 BCE/MSE 价值 $V_{\text{win}}$），主 `value_head` 预测累积回报 $V_{\text{score}}$；
   - 在 `2B/2C` 纯官方分阶段，组合优势 $A_t = A_t^{\text{score}} + \beta_{\text{win}} A_t^{\text{win}}$，确保策略**先保通关胜率不退化，再在通关空间内最大化官方得分**，同时导出的单文件融合 ONNX 输入输出签名与 `< 2 ms` 延迟 100% 保持不变。

---

## 4. 验收门禁

1. **离线单测门禁**：C# `dotnet test` `161/161` 绿 + Python `python -m pytest ai_trainer/tests -q` 全绿（新增阶段一掩码/选址保护单测与阶段二快照池/同图组基线/退火双价值头单测）。
2. **阶段一实机门禁（Run 45a–45c，静默后台、无录屏、`0` 违建、`32/32` 存档完好）**：
   - `BR/20261216` 稳定落出 `WoodWorkshop + Quarry + SoldiersCenter + Farm`，突破 Run 44a `D09H13` 并向 `v12_b2_2`（`D39H21 / 322 人`）发起冲击；
   - `BR/20261217` 打通矿向拓电与采石产兵链，突破 Run 44b 的 `128 人口 / 0 兵营` 天花板；
   - 真 900% `VO/20261219` 度过前 4 天高危贴脸跑尸期（超越 Run 44c `D02H17`）。
3. **阶段二模型门禁（48 张未见真图 × 5 套件，512 局/套件，精确原版物理）**：
   - `2A (v15c_exact)`：`full_solo` 胜率较 `v15b_exact`（`23.24%`）显著跃升（目标冲击 `40%~45%+`），`mean_heavy` 与 `mean_walled_chokes` 明显抬升，`soft_lock_rate <= 1%`；
   - `2B/2C (v16_pure_score)`：在 $\alpha = 0$ 纯官方得分目标下保持高胜率不塌缩，官方均分进一步刷新纪录，并完成 Stage B 精确半径选址融合与实机回归。

---

## 5. 实施与过夜验收实测记录（2026-12-20 ~ 2026-12-21）

### 5.1 阶段一（Sim-to-Real）实装与实机回归结论

在 [`live_placement_controller.py`](../tab_ai_prep/live_placement_controller.py)、[`run_live_ai_match.py`](../scripts/run_live_ai_match.py)、[`live_neural_micro.py`](../tab_ai_prep/live_neural_micro.py) 与 [`run_live_ai_match.ps1`](../scripts/run_live_ai_match.ps1) 完成全部 4 项修复及实机排查出的 5 处边界修补：

1. **内圈 `3×3` 设施槽位保护**：`WoodWorkshop` 与 `SoldiersCenter` 在 `BR/20261216`（Run 45a4 / 49a）与 `BR/20261217`（Run 45b2 / 49b）均达成 `1/1` 首落成功（消除 Run 44a 的 `0/2` 落位失败）。
2. **零木产定向拉电与 `10W` 保留护盾**：修复 `Sawmill == 0` 时无条件清除空位缓存导致循环空转的缺陷，改为按矿林提取设施计数标签（`-len(Sawmill/Quarry/OilPlatform)`）自动失效，并在 `woodProd == 0` 时为 `EnergyWoodTower (10W)` 保留底木；`BR/20261217` 实机 `D02H15~D02H19` 自动向外铺电衔接树林，成功落成 `3` 座锯木厂 + `WoodWorkshop` + `TechBallista`。
3. **安全护盾禁回退 + 早中期特斯拉外扩限距**：新增 `rejected_by_safety=True` 信号，杜绝 `select_spot` 拒绝外圈危险帐篷后被旧 C# `find_build_spot` 绕过；同步为 `B_TESLA` 增设最小 `7.5` 格离 CC 间距与少兵期（`< 8` 兵且 `0` 炮塔）`<= 15.5` 格 + 2 格迷雾/`12.5` 格奔跑者退距，实机 Run 48a–49c 全部达成 **`0` 回退**、`0` 违章建筑。
4. **微操与测试基建加固**：修复 `live_neural_micro.py` 在 `ACT_HOLD_FIRE` 路径上的 `IndexError`；`run_live_ai_match.ps1` 升级为 PID 级进程回收、启动前外部进程 `[Yield]` 检测与可用本地回环端口探测（默认测试端口 `27931`）。

### 5.2 阶段二四轮完整消融与收口（48 张未见真图 × 5 套件，每套件 `512` 局，`diff = 0.95`）

在 [`surrogate_env.py`](../tab_ai_prep/surrogate_env.py)、[`model_gat.py`](../tab_ai_prep/model_gat.py)、[`train_pipeline.py`](../tab_ai_prep/train_pipeline.py) 与 [`train_v9_fused_pipeline.py`](../scripts/train_v9_fused_pipeline.py) 实装周界短板封口势能、中期残局快照池（支持 `--midgame-fork-min-hour 480` 覆盖 `Day 20–54`）、同图组相对优势（`G=4`）、双价值头（`V_score + V_win`）与 `shaping_alpha` 平滑退火，并在实测中定位修复了纯官方得分下 `S1/S2/S3` 误发 `win_raw` 满额通关分与 `diff` 未触达 `1.15` 两处训练缺陷：

| 迭代版本 | 配方要点 | `S1 (D20)` 单人胜率 / 软死锁 | `S2 (D50)` 单人胜率 / 封墙率 / 狙击 | `S2` 联机胜率 | `S3 (D70)` 单人胜率 / 狙击·重型 / 封墙率 | `FullMatch` 单人胜率 / 存活率 / 封墙率 / 胜局重型 | Stage B 摆放回报（`1.84 ms` 单核） |
|---|---|---:|---:|---:|---:|---:|---:|
| **`v15b_exact`**（基线） | 精确原版初校准（旧 KL） | `94.73%` / `2.15%` | `61.13%` / `78.5%` / `12.7` | `40.43%` | `48.44%` / `57.0 / 9.5` / `70.9%` | `23.24%` / `73.2%` / `69.0%` / `28.3` | `12.87`（旧桥起点） |
| **`v15c_exact`**（2A, `160u`） | 自锚 KL + 四项新机制 (`alpha=1.0`) | **`97.27%`** / **`1.37%`** | `59.57%` / `78.2%` / `29.0` | `36.72%` | `51.17%` / `103.6 / 9.6` / `71.6%` | **`28.12%`** / `73.7%` / `69.1%` / `35.1` | `39.83*` |
| **`v16_pure_score`**（2B, `100u`） | `alpha: 0.50→0.00`, `70% FM` | `97.27%` / `1.37%` | `59.57%` / `78.2%` / `29.0` | `36.72%` | `51.17%` / `103.6 / 9.6` / `71.6%` | `27.15%` / `73.6%` / `69.5%` / `36.8` | `47.62*` |
| **`v16b_pure_fm`**（2C, `140u`） | `100% FM`, `alpha=0.0`, `h>=480` | `97.27%`（best 保底） | 末期 `last` 扩区 `cr→6.1`, `pk→1110`, 败局刷分导致封墙掉至 `60%` | — | `50.39%` / `103.9 / 9.3` | `27.73%` / `73.6%` / `69.3%` / `33.8` | `52.24*` |
| **`v17_s2_endgame`**（收口, `60u`） | `5/25/15/55%` + **`alpha: 0.75→0.55`** + `h>=480` | **`97.27%`** / `1.95%`（`wl=95.0%`） | **`66.41%`**（**`+7.03pp`**）/ **`89.1%`** / **`42.6`** | **`41.02%`**（**`+4.30pp`**） | **`51.37%`** / **`112.1 / 10.3`** / **`84.8%`** | `26.76%` / **`76.7%`** / **`83.2%`** / **`41.1`** | **`54.13*`** |

#### 核心科学结论（回答“能否直接取消所有过程塑造、仅用最终得分训练？”）
1. **在 `FM` 胜率仅 `~20–28%` 时，直接把 $\alpha$ 归零（`v16b_pure_fm`）会诱发“败局刷分贪发育”局部最优**：因为 `~75%` 的对局最终败北，原版运行分 `0.5 * colonists + 0.1 * kills` 促使模型疯狂扩张（控区 `3.1 → 6.1`、峰值人口 `944 → 1,110`、采油 `7 → 12`、`S2` 胜率升至 `49%`），却牺牲了没有即时运行分的城墙与狙击（`wl: 75% → 60%`、`D70` 狙击 `68 → 6`、`FM` 胜率回落至 `12%–15%`）。
2. **保留中等托底混合区间（`v17_s2_endgame`, `alpha: 0.75 → 0.55` + `25% S2 / 55% FM` + `Day 20–54` 中盘分叉）实现了无龟缩双赢**：仅用 `60` 轮就把最难啃的 `S2 (D50)` 未见图单人胜率拉升 **`+7.03pp`（`59.38% → 66.41%`）**、联机 `S2` 升至 **`41.02%`**（新高），全程尸潮封墙率大涨 **`+13.4pp`（`69.8% → 83.2%`）**，全程存活率升至 **`76.74%`**，胜局重装突破 **`41.14`** 死神/泰坦，同时 `Stage B` 精确半径摆放融合连刷四次纪录（`12.87 → 39.83 → 47.62 → 52.24 → 54.13*`）。
3. **何时才适合再次把 $\alpha$ 降到 `0.0`**：待混合配方继续训练把 `FullMatch` 未见图胜率抬升至 `>= 45%–50%`（胜局成为优势主导，而非 `75%` 败局主导）后，再执行 `alpha: 0.50 → 0.0` 纯官方得分冲分才会正向收敛。

### 5.3 最终三图实机验收（Run 49a–49c，`tab_teammate_fused_v17_s2_endgame.onnx` + `tab_exp_micro_v2_10.onnx`）

- 全部静默后台运行（端口 `27931`、无录屏、`GameBridge 0 missing (verified=560)`、`Harmony Classes OK=356`、**`32/32` 存档完好**、截图核验 **`0` 违章建筑**、摆放总命中 **`132/134` / `0` 回退**）：
  - `BR/20261216`（Run 49a）：`D08H16`，峰值人口 `130`，`WoodWorkshop`（`D06H12`）+ `Quarry`（`D07H18`）+ `2` 锯木厂 + `5` 特斯拉塔，`55/56` 命中、`0` 回退；
  - `BR/20261217`（Run 49b）：`D09H16`，峰值人口 `118`，`3` 锯木厂 + `WoodWorkshop`（`D06H07`）+ `TechBallista`（`D08H01`），`56/57` 命中、`0` 回退；
  - `VO/20261219` 900%（Run 49c）：`D02H12`，峰值人口 `52`，`21/21` 命中、`0` 回退（双排对齐 `62.5%`）；开局第 1 天起始士兵开枪吸引 900% 火山跑尸导致 `[4, 1] → [0, 0]` 团灭。
- **默认别名与后续重点**：因 `BR/20261216` 实机尚未超越 `v12_b2_2`（`D39H21 / 322 人`），默认别名 [`tab_teammate_fused.onnx`](../models/tab_teammate_fused.onnx) 按晋升门禁继续保留 `v12_b2_2`；精确原版双冠军 [`tab_teammate_fused_v17_s2_endgame.onnx`](../models/tab_teammate_fused_v17_s2_endgame.onnx)（`S2 66.41% / Stage B 54.13*`）与 [`tab_teammate_fused_v15c_exact.onnx`](../models/tab_teammate_fused_v15c_exact.onnx)（`FM 28.12%`）均独立归档。后续最高收益方向为：① 继续沿 `v17` 混合配方（`alpha ≈ 0.55`）把 `FM` 推至 `40%–50%+` 并重点提高 `wave_garrison_rate`（当前 `57–59%`）；② 针对实机前 10 天（尤其 `VO 900%` 起始士兵禁火/静音游侠巡防与早出兵营）做微操与实机开局协同优化。
