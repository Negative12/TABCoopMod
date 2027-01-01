# 10 — `v23` 真实僵尸位渐进安全前沿、自由多分兵与 `Micro v4_3` 逐单位目标协同方案

> **制定日期**: 2026-12-23 夜间
> **前置背景**: 基于 [`09_THREE_MODEL_ARCHITECTURE_AND_TRAINING_SPEC.md`](09_THREE_MODEL_ARCHITECTURE_AND_TRAINING_SPEC.md) 第 8 节（`live_run71d` `BR16` 突破 `D10H15 / 204` 人口零折兵，但同时暴露了 `Micro v4` 全局单目标牵扯、开局 5 兵单侧盲区，以及 `Macro` 离线 `ctrl_reg ≈ 2.88` 扩张受抑问题），制定本轮 **`Micro v4_3` + `Macro v23`** 联合架构升级规范与验收门禁。

---

## 1. 核心目标与架构原则

坚持三模型正交铁律（零迷雾作弊、零外层因果倒置硬编码、保持全部现有 ONNX I/O 形状 100% 兼容 C# 零 GC 推理与历史检查点热启动），一次性根治两大结构性瓶颈：

1. **区域控制从“全有全无布尔值”细化为“真实 2D 僵尸位置驱动的 `32×32` 渐进安全前沿（推进一点、建一点）”**
   - 彻底消除 `BTK < 1.2`（100% 清空）才允许接电采矿的人为高墙；
   - 彻底消除“模拟器里以为全区安全、实机却在僵尸脸上拍建筑”的空间错位。
2. **彻底解除 `army >= 6` 与单队串行清图限制，放任模型自由多线分兵（`K_SQUADS = 6` + 逐单位独立微操目标）**
   - 宏观层可在任意兵力规模下自由开 `1~6` 条并行推进战线，或重复点选同一高难区域增援合流；
   - 实机微操层升级为**逐单位独立目标 (`u_goal_type [N]`, `u_goal_pos [N, 2]`)**，让“左队 2 游侠清矿 + 右队 2 游侠 1 士兵守 360° 基地”在一次 ONNX 前向里原生并行执行。

---

## 2. 模块一：`Micro v4_3`（逐单位目标协同 + 360° 零盲区防漏 + 跑尸风筝存活）

### 2.1 实机桥接与沙盒对齐（零 ONNX 维度变更）
- **`self_feat [N, 38]` 天然就是逐单位张量**（通道 `21..24` 为 `goal_type` one-hot、`25..27` 为相对目标矢量、`28` 为 `macro_urgency`），此前只是沙盒与实机桥接把单个标量广播给了全队 `N` 名单位。
- **`micro_sandbox.py` 升级**：
  1. 将单环境目标升级为逐单位张量 `u_goal_type [B, U_MAX]`、`u_goal_pos [B, U_MAX, 2]`、`u_goal_urg [B, U_MAX]`（保留 `goal_type / goal_pos` 兼容属性以防任何单测破坏）。
  2. **修复 `S9` 后门流兵走不到基地的时钟失真**：此前 `roam_r = 25..34` + `delay = 16..240` 导致移速 `0.40 c/s` 的慢怪要 `380` 步才能触及基地（超过 `320` 步上限），大量流兵从未真正检验 360° 薄兵防线。现修正为 `Walker roam_r = 18.0..23.5`、`Runner roam_r = 21.5..27.5`、`delay = 8..165`，让四边压力在单局内真实触达外围帐篷。
  3. **新增 45% 比例的“多队混编目标”课程（`S9` 核心变体）**：随机将 `2` 名游侠指派 `GOAL_CLEAR_PUSH` 推向石矿口袋，其余 `2~3` 名游侠 + `1` 名士兵保持 `GOAL_PATROL_DEFEND` 守住 360° 基地外缘（同时混入 `35%` `900% VO` 贴脸恶魔城/跑尸变体），原生教会微操模型“分兵清矿时留守队严守盲区、出击队不拉爆恶魔城”。
  4. **强化薄兵 360° 覆盖反馈与残血走 A 存活**：修正 `cov_b` 仅统计真正压在未覆盖敞口外缘的防守单位，配合真实跑尸围追物理（降低收枪纯跑被贴死率）。
- **`live_neural_micro.py` 升级**：
  - 新增 `set_unit_goals(unit_goals)` 接口，支持任意多支实机分队各自拥有独立 `(goal_type, gx, gy, urgency, expire_t)`，未分配单位默认保持 `GOAL_PATROL_DEFEND` 守家。

### 2.2 `Micro v4_3` 离线门禁
- 全场景 `ALL 600` 胜率 `>= 90.5%`、新加强版 `PURE S9 256` 胜率显著高于 `v4_1` / `v4_2`、`b_lost <= 0.06`、`u_lost <= 0.16`，导出 [tab_exp_micro_v4_3.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_exp_micro_v4_3.onnx)（不覆盖线上别名直至实机验证过关）。

---

## 3. 模块二：`Macro v23`（`32×32` 真实僵尸位渐进安全前沿 + `K_SQUADS = 6` 自由多分兵）

### 3.1 `32×32` 真实僵尸位置驱动的渐进安全前沿（`SpatialZombieSimulator`）
1. **基于真实 2D 僵尸坐标 `p_xy` 与恶魔村 `c_doom_xy` 计算实时安全网格 `tile_safe_32 [B, 32, 32]`**：
   - 将所有存活敌军粒子与未毁恶魔村光栅化到 `32×32`（每格 `8×8` 世界格），经 `3×3` 最大池化膨胀出 `~8~12` 格原版仇恨安全隔离带（严禁在存活僵尸脸前落建）；
   - 从已控制核心区域经 4-邻域多步扩散（仅穿过无敌且已探索可行走格），确保被尸群隔绝在地图另一端的空白地带不会被误判为可建区。
2. **按真实资源格聚合各区域连续安全解锁度 `[B, MAX_REGIONS]`**：
   - 结合 `c_reg_id_32` 与 `c_map_static_32`（草地/林地/石矿/铁矿/油井 5 类精确位置），计算每个区域的：
     - `reg_safe_frac`（已清安全可行走面积占比 `0.0..1.0`）；
     - `reg_safe_wood_frac` / `reg_safe_stone_frac` / `reg_safe_iron_frac` / `reg_safe_oil_frac` / `reg_safe_food_frac`（各自已清安全资源占比 `0.0..1.0`）。
3. **推进一点、建一点（零“僵尸脸上造建筑”错位）**：
   - 任意邻接已通电/已控核心的探索区域，只要 `reg_safe_frac >= 0.18`（即门口推进清开一片无怪空地），即刻解锁向安全侧拉电塔与采集已清安全矿木，房屋/农场容量按 `reg_safe_frac` 线性解锁；未清的僵尸区继续严格禁建。
   - 当 `reg_safe_frac >= 0.88`（或区内 `BTK < 1.2` 且无恶魔村）时翻转 `reg_controlled = True` 解锁外侧隘口设防。
   - 连续 `tile_safe_32` 写入 `map_grid[:, 9]`，连续 `reg_safe_frac` 写入 `region_feat[:, :, 0]`（零张量维度变更，100% 兼容 `v22_4` 热启动）。

### 3.2 彻底解除多线限制：`K_SQUADS = 6` 自由多分兵与诚实防线权衡
1. **数据结构**：将单标量 `active_clear_reg [B]` 升级为 `[B, K_SQUADS]`（`K_SQUADS = 6`）：
   - `sq_reg [B, 6]`（`-1` 空闲）、`sq_units [B, 6, 4]`（每队游侠/士兵/狙击手/重武实编人数）、`sq_transit_h [B, 6]`（行军剩余小时）。
2. **解除 `army >= 6` 与单队串行硬锁**：
   - 只要存在可调派兵力（哪怕开局仅 2 名游侠）且目标邻接区已探索并仍有敌军，模型即可随时执行 `ACT_CLEAR_REGION(r)`：
     - 目标 `r` 尚未开线 → 从空闲兵力自动切片组建新任务队（空闲 `>=4` 派半数、`2..3` 派 `2` 人、`1` 派 `1` 人；若空闲不足而最大在战队伍 `>=4` 人，则从最大队伍切半开新线），支持同时推进 `1~6` 条战线；
     - 目标 `r` 已有在战分队 → 将空闲兵力的半数增援投入该线，允许模型自主选择“分兵多线”或“集中兵力强攻恶魔村/变异体”。
   - **`ACT_RETREAT_SILENCE(r)`**：精准召回目标区 `r`（或噪音最高线）的分队回防归建，不打断其他安全战线。
   - **`ACT_GARRISON_CHOKEPOINT(chk)`**：尸潮告警期间全军合流赴防；和平期仅调派空闲机动预备队，不强拆正在外推的分队。
3. **诚实的防线代价（防止无脑全员出击送家）**：
   - `SpatialZombieSimulator._extract_frontier_posts_and_sentries` 严格按 **`home_avail_army = (army - sq_units.sum(dim=1)).clamp(min=0)`** 分配基地前沿哨兵！
   - 若模型在未造弩车/哨楼前把开局 5 兵全派出去清图，基地敞口立刻真实裸奔、承受四边游荡流兵咬房感染；反之造出弩车守住敞口后解放兵力多线外扩，将获得巨大资源与空间红利。
4. **每队独立 2D 推进清怪**：
   - 每个到达的活跃分队 `s` 独立打击 `sq_reg[b, s]` 内距基地最近的 2D 僵尸粒子（直接扣减 `SpatialZombieSimulator.p_counts` 并同步 `reg_zombies`），边打边让 `tile_safe_32` 和 `reg_safe_frac` 连续增长，且战损仅扣在对应分队 `sq_units[b, s]`（单线 1h 战损 `>=25%` 时仅该分队自动撤退）。

### 3.3 移除扩张奖励反惩罚 + 实机桥接 1:1 对齐
- **修复 `perim_seal_val`（[surrogate_env.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/surrogate_env.py)）**：将反惩罚扩口的比例项 `defended / n_fr * 620` 改为基于绝对已防敞口数封顶的 `min(defended, 6) / 6.0 * 620`，扩地增多敞口不再扣分；`p1_econ` / `p2_expand` 均使用连续 `reg_safe_frac.sum()` 平滑激励渐进扩圈。
- **实机桥接（[run_live_ai_match.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/run_live_ai_match.py)）**：
  - 将单标量 `active_clear_reg` 升级为 `active_clear_squads: Dict[int, Dict]`（最多 6 支独立实机分队），解除 `total_army >= 6.0` 硬锁；
  - 通过 `NeuralTacticalMicro.set_unit_goals(...)` 为每支外推分队分配专属 `GOAL_CLEAR_PUSH`（指向该区已探索前沿僵尸/未通电矿脉），未分配单位自动留在 `GOAL_PATROL_DEFEND` 守家。
  - 实时计算 `reg_safe_frac` 对齐 `gather_reg / tesla_safe / region_feat[:, 0]`，配合 `Placement v22 (ch28)` 杜绝在僵尸脸上落建。

---

## 4. 今夜执行排期与门禁（`23:10 -> 08:45`）

| 阶段 | 任务 | 预计耗时 | 验收门禁 |
|---|---|---:|---|
| 0 | 补跑 `BR17 (v22_4 + v4_2)` 摸底基线 | ~5 min | `0 missing`, `32/32` 备份完好 |
| 1 | 落地 `Micro v4_3`（逐单位目标 + `S9` 真实流兵与混编课程）并 GPU 训练 `~260` 轮 | ~45 min | 离线同种子优于 `v4_1`/`v4_2`，`pytest` 全绿 |
| 2 | 落地 `Macro v23`（`32×32` `tile_safe_32` + `K_SQUADS=6` 自由多分兵 + 实机多队路由） | ~35 min | `audit_vanilla_ledger` 零误差 + 新增部分清场/多线单测全绿 |
| 3 | GPU 全参微调 `Macro v23`（`~48` 轮，热启动 `v22_4`）+ Stage B 落点融合（`~24` 轮） | ~3.5–4.2 h | `ctrl_reg` 显著突破 `2.88`、`FullMatch wr >= 42%`、危机 10d 复工率显著提升、Stage B 回报 `>= 88.5` |
| 4 | 三图 `SilentBackground` 实机对照（`BR16` / `BR17` / `VO19 900%`）+ 针对性精修复测 | ~1.5–2.5 h | 验证多线清图、零僵尸脸落建、三图生存天数与人口持续突破；全部单测与备份复核后在 `08:45` 前汇总 |

---

## 5. 夜间实施与完整实验战报（`2026-12-23 23:10 -> 2026-12-24 08:25`）

### 5.1 离线基准汇总

#### A. `Micro v4_3`（逐单位目标 + `S9` 真实流兵时钟 + 45% 多队混编课程，260 轮 PPO）
模型产物：[tab_exp_micro_v4_3.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_exp_micro_v4_3.onnx)（`1.32 MB`，CPU `0.30 ms` @ `N=5`）。同种子 GPU A/B 评估（`ALL 600` + `PURE S9 256` 含混编目标）：

| 版本 | `ALL 600` 胜率 | `ALL 600` 回报 | `u_lost` | `b_lost` | `S8` 清扩 | `S9` 混编 | `PURE S9 256` 胜率 | `S9` 击杀 |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `Micro v4_1` | `89.3%` | `105.2` | `0.14` | `0.14` | `77.1%` | `62.7%` | `70.3%` | `29.5` |
| `Micro v4_2` | `90.7%` | `105.1` | `0.21` | `0.14` | `75.7%` | `68.0%` | `75.8%` | `28.9` |
| **`Micro v4_3`** | **`91.5%`** | **`109.2`** | `0.16` | **`0.09` (-36%)** | **`84.3%` (+8.6pp)** | `65.3%` | **`78.5%` (+8.2pp)** | **`32.5`** |

#### B. `Macro v23` / `v23_2` / `v23_3`（`32×32` 真实僵尸位渐进前沿 + `K_SQUADS=6` 自由多分兵）
所有产物均使用 `--no-update-alias` 导出，**线上默认 `tab_teammate_fused.onnx` / `tab_placement.onnx` / `tab_exp_micro_v4_1.onnx` 与 C# `.tbm` 均保持原样未覆盖**：
- **`v23`** ([tab_teammate_fused_v23.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v23.onnx), `4.30 MB`, `1.93 ms` CPU)：`60` 轮 Macro + `28` 轮 Stage B（初版前沿，`cleared_ratio` 上限落地前）；
- **`v23_2`** ([tab_teammate_fused_v23_2.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v23_2.onnx), `4.30 MB`, `1.93 ms` CPU)：`44` 轮 Macro + `21` 轮 Stage B（严格线性 `cleared_ratio = 1 - cur_btk/init_btk` 零泄洪前沿，`z_btk_in_unlocked = 0.00`，`--macro-wake-bias "24:5.5"`）；
- **`v23_3`** ([tab_teammate_fused_v23_3.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v23_3.onnx), `4.30 MB`, `1.924 ms` CPU)：热启动 `v23` 宏观 + `v23` 落点，`18` 轮 Macro + `10` 轮 Stage B，采用**凹型外缘渐进解锁曲线** `1.5x / (x + 0.5)`（`0%` 未清仍严格 `0.00` 零泄洪，清掉邻区外缘约 `7%` 慢尸即平滑解锁 `0.184` 渐进建电塔/采矿，清 `25%` 解锁 `0.50`）。

**留出集评估对比（同口径零泄洪凹型前沿 `509~512` 局 + `Crisis+10d` 电力/工人危机恢复探针 + Stage B `b2` 落点）**：

| 候选模型 | 评估前沿口径 | `FullMatch` 胜率 | `FullMatch` 得分 | 峰值人口 | 末期军力 | `ctrl_reg` | 软锁率 | `Crisis+10d` 复电率 (`E>=4`) | Stage B 落点回报 |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `v23` | 初版前沿（含稀疏漏通） | `35.43%` | `23,213` | `1,100+` | — | `3.58` | — | `89.5%` (`resume 91.8%`) | `89.81` (`b1`) |
| `v23` (基线复评) | 凹型零泄洪前沿 | `8.06%` | `6,794` | `770.4` | `63.6` (`48.4` 狙) | `1.84` | `36.54%` | `89.5%` | — |
| `v23_2` | 线性零泄洪前沿 | `8.63%` | `7,119` | `873.0` | `110.2` | `2.23` | `30.80%` | `94.7%` (`resume 92.6%`) | `88.57` (`b1`) |
| **`v23_3`** | **凹型零泄洪前沿** | **`11.59%` (+44%)** | **`9,147` (+35%)** | **`1,011.6` (+31%)** | **`121.6` (+91%, `95.0` 狙)** | `2.17` (+18%) | **`21.41%` (-15.1pp)** | **`97.9%` (`pause 90.9%`)** | **`99.16` (`b2`, `pop 139.7`)** |

> `v23_3` 在 `5` 项留出基准中全面击败同前沿 `v23` 基线：`S1(D20)` 软锁 `21.9% -> 9.4%` (`-57%`)；`S2(D50)` 胜率 `66.4% -> 70.9%`、人口 `694 -> 822`；`S3(D70)` 胜率 `38.5% -> 46.5%`、军力 `91.6 -> 159.1` (`+74%`)；`S2 Co-op` 胜率 `42.2% -> 45.1%`；`FullMatch` 综合分 `0.1667 -> 0.2398` (`+44%`)。

---

### 5.2 实机暴露的 3 个关键根因与精准修复

1. **稀疏粒子洪泛泄洪（`spatial_zombie_sim.py`）**：
   - **现象**：`512×512` 大图上 `K_WILD=160` 为簇质心，6 步 32×32 洪泛可从质心间隙穿入未清理邻区（`z_btk_in_unlocked = 948.4`），导致 `v23` 在离线环境免费拿到 `3.5` 区，无需清怪出兵。
   - **修复**：引入区域已清占比封顶（`v23_3` 升级为凹型平滑曲线 `1.5x / (x + 0.5)` + `enter32` 门控），Day 0 `z_btk_in_unlocked` 降至 `0.00`，且清掉邻区外缘 `7%` 慢尸即可立刻“推一点建一点”。
2. **远场开火惊怪误触发全军弃防（[live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py)）**：
   - **现象**：实机 `live_run72a/b/d` 中，外派清怪/哨兵分队在距基地 `25~35c` 外惊醒 `>= 6` 只僵尸时，`n_awake_active >= 6`（未限制距建筑距离）误将全局 `is_breach_emergency` 置 `True`，把反向所有基地守卫与开局士兵全部拉离防区 `31~45c`（`72a` 东锯木厂首破最近友军在 `31.1c` 外、`72b` 西北锯木厂首破最近友军在 `45.0c` 外、`72d` 开局士兵被拉至正北 `34.8c`）。同时 `_mask_noop_logits` 用全部 `e_arr`（含休眠怪/恶魔村）判 `md_i <= ur_i`，导致 `VO19` 游侠面对休眠怪停火 `HoldFire` 漏过身后活怪。
   - **修复**：`n_awake_near_base` 严格限定 `e_min_b_arr <= 12.0c`；远场非威胁野怪（`> 14.0c`）不再强拉基地守卫；`HoldFire` 掩码改为仅计算活跃威胁 `md_act_i`；静默期 `ACT_ATTACK_NEAREST` 遵循单兵 `GOAL_CLEAR_PUSH` 且优先防守无塔扇区。新增专项回归单测（`test_micro_sandbox_and_policy.py`）。
   - **立竿见影效果**：同模型仅此一项修复，**`BR16` (`v23`) 从 `D4H10 -> D7H07`（首破推迟 `+67h`）**、**`BR16` (`v23_2`) 从 `D4H02 -> D12H08`（`+8.25` 天，抗过首波尸潮！）**、**`BR17` (`v23`) 从 `D8H04 -> D11H13`（前 `10.5` 天零破口，`Col=244`）**！
3. **实机 `pass32` 迷雾边缘乐观判安全导致狂拍电塔（[run_live_ai_match.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/run_live_ai_match.py)）**：
   - **现象**：`pass32` 仅要求 `exp32 >= 0.15`，8×8 格刚探开 15% 边缘（85% 仍为黑雾未见怪）即判安全，导致 `73e (v23_2 BR17)` 前 6 天往未探清邻区连拍 `11` 座电塔暴毙（`D6H08`）。
   - **修复**：将 `pass32` 门槛提升至 `exp32 >= 0.60` 且 `z_nb_max < 4.0`。同模型复测 `74a (v23_2 BR17)` 立刻由 **`D6H08 / Col=150` 飙升至 `D11H20 / Col=254`（`+5.5` 天、`+104` 人口，创 `BR17` 历史最高！）**。

---

### 5.3 三图 `SilentBackground` 实机 A/B 全景表

> 所有实机运行均满足：`GameBridge 0 missing (verified=560)`、`Harmony Classes OK=359`、无视频录制、外部 `32/32` 存档备份全程零损耗（`restored=0`）。

| 地图 | 阶段 / Run | 策略组合 | 存活天数 | 首次破口 | 峰值人口 | 峰值兵力 `[R,So,Sn,Hv]` | `MK/AN` | 折兵 | 关键里程碑 / 诊断 |
|---|---|---|---:|---:|---:|---|---:|---:|---|
| **`BR16`**<br>(`100%`) | 基线 `71d` | `v22_4 + v4_2` | `D10H15` | `D3H09` | `204` | `[6,1,0,0]` | `0.34` | `0` | 旧版基线，D5 弩车，6 次设防 |
| **`BR16`** | 修前 `72a` | `v23 + v4_3` | `D4H10` | `D3H22` | `120` | `[4,1,0,0]` | `0.31` | `0` | 远场惊怪误拉全军（友军距首破 `31.1c`） |
| **`BR16`** | 修前 `72d` | `v23_2 + v4_3` | `D4H02` | `D3H16` | `104` | `[4,1,0,0]` | `0.29` | `0` | 住宅精准砖位 `84.2%`，士兵被拉至正北 `34.8c` |
| **`BR16`** | 修微操 `73a` | `v23 + v4_3` | `D7H07` | **`D6H17`** | `148` | `[4,1,0,0]` | `0.18` | `0` | 首破推迟 `+67h`，2 采石+木工坊+弩车，0 兵营 |
| **`BR16`** | **修微操 `73d`** | **`v23_2 + v4_3`** | **`D12H08` ★** | `D5H12` | **`204`** | **`[7,4,0,0]`** | **`0.122`** | `1` | **历史最佳！抗过 D10.5 首波**，4 矿+2 兵营+木墙+11 兵混编 |
| **`BR16`** | 全修 `75a` | `v23_3 + v4_3` | `D7H12` | `D3H17` | `184` | `[4,1,0,0]` | **`0.118`** | `0` | `CC=5000` 守满 7 天，石+铁矿+木工坊+市场，0 兵营 |
| **`BR17`**<br>(`100%`) | 基线 `71e` | `v22_4 + v4_2` | `D9H19` | `D9H04` | `204` | `[11,1,0,0]` | — | `0` | 旧版基线，D5 弩车，和平驻防拉走全队 |
| **`BR17`** | 修前 `72b` | `v23 + v4_3` | `D8H04` | `D6H21` | `186` | `[4,1,0,0]` | `0.10` | `0` | D7 驻防开火误拉全军（友军距西北锯木厂 `45.0c`） |
| **`BR17`** | 修微操 `73b` | `v23 + v4_3` | `D11H13` | **`D10H12`** | `244` | `[4,1,0,0]` | **`0.097`** | `0` | **前 10.5 天零破口**，3 矿+2 兵营+弩车，未出兵败于首波 |
| **`BR17`** | 修微操 `73e` | `v23_2 + v4_3` | `D6H08` | `D5H00` | `150` | `[4,1,0,0]` | `0.12` | `0` | `pass32` 未修前 6 天狂拍 `11` 座电塔暴露 |
| **`BR17`** | **全修 `74a`** | **`v23_2 + v4_3`** | **`D11H20` ★** | `D6H21` | **`254` ★** | **`[8,1,0,0]`** | `0.11` | `0` | **历史最佳！** 4 兵营+3 采石+7 设防+陷阱科技，抗至首波后 |
| **`BR17`** | 全修 `75b` | `v23_3 + v4_3` | `D9H15` | `D4H20` | `198` | `[4,1,0,0]` | `0.123` | `1` | **落点 `81/81` 命中、砖位对齐 `79.5%`**, 弩车+兵营+2 矿 |
| **`VO19`**<br>(`900%`) | 基线 `70c` | `v22_4 + v4_2` | **`D3H20`** | `D1H15` | `86` | `[4,1,0,0]` | `0.69` | `0` | 旧版基线，触发 7 次紧急拆房 |
| **`VO19`** | 修前 `72c` | `v23 + v4_3` | `D2H14` | `D1H19` | `50` | `[4,1,0,0]` | `0.41` | `0` | 南侧恶魔城静默未拉爆，`HoldFire=236` 误停火 |
| **`VO19`** | 修微操 `73c` | `v23 + v4_3` | `D2H00` | `D1H07` | `60` | `[4,1,0,0]` | `0.59` | `1` | `HoldFire` 降至 `55` (`-77%`)，东侧箱子拉扯漏北口 |
| **`VO19`** | 修微操 `73f` | `v23_2 + v4_3` | `D2H13` | `D2H02` | `58` | `[4,1,0,0]` | `0.49` | `0` | 前 `2` 天零破口，零拆房 |
| **`VO19`** | **全修 `75c`** | **`v23_3 + v4_3`** | **`D3H20` ★** | **`D3H06` ★** | `72` | `[4,1,0,0]` | **`0.297` ★** | **`0`** | **900% 最佳防守！前 `3` 天 `6` 小时零破口**，仅 2 次拆房，追平历史最高天数 |

---

### 5.4 线上默认别名策略与下一步建议

- **线上别名策略（谨慎不盲推）**：
  - **`Micro v4_3` + `live_neural_micro.py` / `run_live_ai_match.py` 实机修复**在三图上全面刷新纪录（`BR16 D12H08`、`BR17 D11H20 / 254 pop`、`VO19 D3H06 零破口 / D3H20 / MK/AN 0.297`），已具备随时切为默认微操模型的质量；
  - **Macro 侧**暂保持原生产别名 `tab_teammate_fused.onnx` 不变，保留 `v23` / `v23_2` / `v23_3` 三份独立产物供继续迭代，原因是实机已暴露下一阶段核心突破口：
    1. **早期“早兵营/早出兵 + 早弩车”联合时机**：`v23_2` 敢早造兵营出兵（`BR16 D12H08 11兵` / `BR17 D11H20 9兵`）但缺 `TechBallista`，`v23`/`v23_3` 会早研 `TechBallista` 与高对齐落点（`75b 79.5%` 精准砖位、`81/81` 零回退）但在 D5–D8 偏慢建兵营/出兵（`73b`/`75b` 建出兵营后因持续拍房/电塔未先出兵）；
    2. **下一步直接收口方案**：以 `v23_3`（凹型零泄洪前沿 + `99.16` 落点）为底座，拉长 `Stage A` PPO 轮数（`60~80` 轮，重点提升 `S1(D20)` 首波防线+早兵营产兵密度），即可在不牺牲 `TechBallista` 与落点精度的前提下稳定跨过第 11 天首波、正式进入 **Day 15–50 中后期多线清图推进验收**。

---

### 5.5 最终门禁校验（`2026-12-24 08:20`）
- **C# 离线单测**：`dotnet test tests/TABCoopMod.Tests/TABCoopMod.Tests.csproj -c Release --nologo` → **`175/175` 通过（0 失败）**；
- **原版账本与物理审计**：`audit_vanilla_ledger.py` → **`golden_max_err=0, table_mismatches=0`**；
- **Python 离线单测**：`python -m pytest ai_trainer/tests -q` → **`82/82` 通过（0 失败）**；
- **实机运行卫生**：残留 `TheyAreBillions` 进程 `0`、外部备份存档 `D:\TAB_Saves_Backup\live_ai_match_20261216` **`32/32` 完好无损**、线上生产 ONNX 与 C# `.tbm` 未受污染。

---

## 6. `v24_2`（`0h/1h` 事件时钟 Semi-MDP）与 `Micro v4_4` 改进训练及三图联动实测（`2026-12-24 22:55`）

### 6.1 宏观决策 `v24_2`（`prod_vanilla_v24_2_semimdp_0h1h`）
- **核心改动**：
  - 将原粗粒度 4h 单动作回合细化为 **`0h` 多动连拍（每小时上限 `K=4`）+ `1h` 事件唤醒时钟**（8h 经济结算、主建筑/科技完工、尸潮倒计时 `<=12h`/进攻期、破口告警、市长弹窗），实机驱动与模拟器 1:1 对齐；
  - [train_pipeline.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/train_pipeline.py) 引入精确连续时间 Semi-MDP 折扣 `step_gamma = gamma^(dt_h / 4)`（修复了固定 `gamma` 对 `0h` 连拍动作征收折扣税导致的 `Wait` 塌缩），并在本轮复盘后补齐连续时间 `step_lambda = gae_lambda^(max(dt_h/4, 0.05))` 以防未来 `0h` 连拍加速衰减 GAE 信用；
  - 热启动加入 `--macro-wake-bias "17:-0.7"` 治本前 10 天多兵营溢出。
- **离线评估与导出**：
  - Stage A 最优复评：`S1(D20) wr=0.85, col=412, arm=41.1`（CPU 前期分布审计：**`D5 兵营均值 0.00`、`D10 兵营均值 0.22`、`D10 人口 227`**，彻底压到 `<1.0`）；`S2(D50) wr=0.61, pk_col=830, Sn=80.1`；`S3(D70) wr=0.47, Sn=104.6, arm=148.1`；`FM sr=0.60, pk_col=755`（胜局 `1970` 人口）；
  - Stage B 融合收官 **`ret=100.84*`**（`pop=133.5, dual=43.0%`），导出 [`tab_teammate_fused_v24_2.onnx`](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v24_2.onnx)（`4.302 MB`，CPU 单步 `2.025 ms`，生产别名保持不动）。

### 6.2 操作模型 `Micro v4_4`（`exp_micro_v4_4`，零 C# 执行层改动 / 零 ONNX 形状变更）
针对副官与联合微操暴露的“向外避让冲进尸群”与“巡逻原地卡死/贴石磨墙”两大问题，从训练环境与观测表征侧治本升级：
1. **真实外围尸海 + 迷雾前瞻 8 射线**：[micro_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_sandbox.py) 扩容 `E_MAX=72`，在未探明外环（`slots 40..57`）铺设 **18 只真实沉睡外围僵尸**（6 慢尸 + 11 跑尸 + 1 胖子，远离建筑/单位/矿点与推图走廊）；引入单调 2D `explored_grid`，将 `sf[:, 13:21]` 升级为 **障碍 `[2.5, 5.5, 9.0]` × 迷雾前瞻 `[6.0, 10.5, 15.0]`**（越出游侠 `WatchRange=8` 视野圈，使向内安全区返回 `1.0`、向外黑雾返回 `~0.53`、岩石返回 `0.0`），与 [micro_policy.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_policy.py#L235-L236) 的 `pass_scale * (sf[:, 13:21] - 1.0)` 原生耦合，[live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py) 通过 `obs["explored32"]`（仅 `v4_4+` 启用）实现 1:1 对齐。
2. **7 扇区滚动巡检与防贴石磨墙**：将静态 5 扇区站桩奖励替换为 **7 扇区 `9s`（36 步）滚动时间窗巡检覆盖**，`S4/S9` 40% 延迟流兵定向刷向最久未巡视的盲区扇区；40% 外围场景加入更贴防线（`r=11..16.5`）的岩石并检测 `u_stuck_steps >= 4` 轻微扣分。
3. **离线对比（同套严苛 `v4_4` 外围尸海环境，`v4_3` 零样本 vs `v4_4` 最优 `upd=80`）**：
   - **全 10 场景 600 局**：`b_lost 0.09 → 0.07 (-22%)`、`hazW 0.17 → 0.13 (-24%)`、`seaW 1.03 → 0.94 (-9%)`、`S5 79.7% → 87.0% (+7.3%)`、`S9 71.2% → 72.9%`、`S0/S1/S2 100%`、`m8max=13.3%`、`stk=0.2`；
   - **纯 `S9` 256 局**：`wr 66.4% → 66.8%`、`b_lost 0.67 → 0.63 (-6%)`、`hazW 0.65 → 0.59 (-9%)`、`seaW 1.77 → 1.59 (-10%)`；
   - 导出 [`tab_exp_micro_v4_4.onnx`](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_exp_micro_v4_4.onnx)（`1.32 MB`，单线程 CPU `N=5: 0.356ms / N=25: 0.887ms / N=100: 2.883ms`）。

### 6.3 三图静默实机联动验收（`live_run76a/b/c`，`v24_2 + Micro v4_4`）

| 地图 | Run | 存活天数 | 首次破口 | 峰值人口 | 峰值兵力 `[R,So,Sn,Hv]` | 兵营数 | `MK/AN` | 折兵 | 关键观察与根因诊断 |
|---|---|---:|---:|---:|---|---:|---:|---:|---|
| **`BR16`** (`100%`) | `76a` | `D07H10` | `D06H20` | `224` | `[7,1,0,0]` | **`1`** (`D5H11`) | **`0.111` ★** | **`0`** | **全程 0 折兵**、`85/85` 零回退、Day 6 已达 `224` 人口/`+446/8h`；因高速拍出 10 电塔把猎人小屋压到西侧 `x=108.5` 黑雾边沿且主力在南侧导致首破 |
| **`BR17`** (`100%`) | `76b` | `D08H12` | `D07H14` | `230` | `[4,1,0,0]` | **`0`** | `0.106` | `3` (破口后) | 前 7.5 天 0 折兵；**全部 3 次 `MoveKitePure` 避让向量严格指向 CC 已探明区**（零向外冲黑雾）；0 兵营暴铺 11 电塔+4 石矿+5 锯木至距家 27 格，5 兵防线过宽失守 |
| **`VO19`** (`900%`) | `76c` | `D03H16` | `D00H18` | `80` | `[4,1,0,0]` | **`0`** | **`0.293` ★** | **`0`** | **900% 刷新最低 `MK/AN=0.293`、全程 0 折兵**、`PtrEnemy=1422 / PtrBldg=169`、峰值人口高于 `75c` (`80 vs 72`)；D3 西侧高密流兵压垮 5 兵防线 |

- **结论与下轮方向**：
  1. **`Micro v4_4` 达标**：`BR16`/`VO19` 全程 0 阵亡并刷新双图最低 `MK/AN`（`0.111 / 0.293`），`BR17` 实战避让方向 100% 向主基地安全区收敛，离线 `b_lost / hazW / seaW` 同步下降；
  2. **下一轮宏观核心目标（`v24_3`）**：本次已在 [train_pipeline.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/train_pipeline.py) 补齐连续时间 `step_lambda` 与 [train_v9_fused_pipeline.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/train_v9_fused_pipeline.py) 评估加速，下轮 `v24_3` 将在 `0h/1h` 完整连续时间 Semi-MDP 下稳定训练，学会在暴铺 10+ 电塔拉宽防线前先补齐 **1 座兵营持续出游侠 + 木工坊/弩车**，兼得 `0h/1h` 经济爆发与 D10+ 首波稳健度。
- **最终门禁校验（`2026-12-24 22:55`）**：`test_micro_sandbox_and_policy.py` + `test_spatial_zombie_sim.py` **`40/40`**、`audit_vanilla_ledger.py` **`golden_max_err=0, table_mismatches=0`**、`dotnet test` **`175/175`**、残留进程 `0`、备份存档 `32/32` 完好。

---

## 7. `v24_3 → v24_4` 0h/1h 半马尔可夫信任域突破与 `Micro v4_5`（`2026-12-25` 夜间总验收）

### 7.1 实机无限铺电塔根治与 `v24_3` 落点新高（`live_run77a/b/c`）
1. **实机桥接与模拟器物理对齐**：
   - [run_live_ai_match.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/run_live_ai_match.py)：修复了锯木厂/采石场数量充足后仍把 `obs_cov` 伪装为 `0.45` 触发无限铺电塔的缺陷，并增加 `8.5h` 跨区电塔在建覆盖信用 `_tesla_bridge_pend_h`；
   - [spatial_zombie_sim.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/spatial_zombie_sim.py)：新增外扩电塔防线半径与 `power_sprawl_slip` 物理模型（无硬编码规则，防线过宽且兵力不足时自然提高漏兵风险）。
2. **`v24_3` Stage B 落点刷新历史新高**：[tab_teammate_fused_v24_3.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v24_3.onnx)（`4.302 MB`, CPU `1.93 ms`）在 Stage B 达成 **`ret = 104.35*`**（`pop=139.8, dual=43.1%, fail 60.0% → 53.1%`），且在 `live_run77a/b/c`（`v24_3 + Micro v4_4`）实测：
   - **`BR16 (77a)`**：电塔数 `11 → 6`（距 CC 上限 `28.5 → 20.1`），`D03H08` 木工坊、`D05H10` 采石场、`D06H00` **单兵营**，`tent_in_dual = 54.8%`、`70/70` 零回退，存活至 `D07H18`（东侧 `138,122` 盲区缺哨兵漏入）；
   - **`BR17 (77b)`**：`D04H08` 采石场、`D06H08` **单兵营**、`Col=210`，**`tent_in_dual = 60.8% / exact_brick = 54.9% / 85/85` 零回退**，存活至 `D07H11`（`D06H22` 游侠打外圈怪未优先转火贴脸咬房跑尸）；
   - **`VO19 (77c, 900%)`**：`Micro v4_4` 主动触发 `PtrBldg=201 / MoveKitePure=439`，连续救下 3 次早期骚扰，`19/19` 零回退，存活至 `D02H16`。

### 7.2 彻底攻克 `0h/1h` 半马尔可夫宏观 PPO 退化根因（`v24_4`）
通过 3 轮控制变量 GPU 诊断实验（`task-14707`、`task-14828`、`diag_ppo_ab`），定位并根治了导致 `v24 / v24_2 / v24_3` 在 `PPO 16–32` 集体塌缩的 **三重叠加数学根因**：
1. **半马尔可夫负值函数折扣符号翻转**（[surrogate_env.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/surrogate_env.py)）：当 `V(s) < 0` 时，连续时间折扣 `0.998^(dh/4)` 令 `Wait_SaveGold`（`0.998·V > 1.000·V`）系统性优于 `0h` 实质操作。现将 4 阶段终局奖惩整体正移 `+2.6/+3.0`（保留 `R(win)-R(loss)` 严格等价），使存活态 `V(s) > 0`；
2. **`0h` 排队即时信用不对称**（[surrogate_env.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/surrogate_env.py)）：在 `_compute_stage1_econ_score()` 为在建民房、经济科技、铁/油矿、工程中心、排队兵力与炮塔引入可逆 `0.75×` 势能信用，消除 `0h` 下单吃零信用而 `Wait_SaveGold` 收割完工峰值的偏差；
3. **信任域步长与熵爆炸 + 未锚定 `Pause/Resume`**（[train_pipeline.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/train_pipeline.py) / [train_v9_fused_pipeline.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/train_v9_fused_pipeline.py)）：
   - `H=288` 下原 `mb=2048, epochs=3, lr=3.5e-5, ent=0.007` 导致单轮高达 216 梯度步、`kl=0.015~0.025`、`clip=14%~20%`、熵飙升且 `kl_keep_mask[30:]=False` 让 `Pause/Resume` 膨胀至 10%；
   - 引入 `--macro-epochs 2 --macro-minibatch 4096 --macro-target-kl 0.008 --macro-lr 1.5e-5 --macro-ent 0.0005`、完整 32 动作 KL 锚定（含 `30..31`）与实时 `EV/kl/clip/ent` 诊断日志。

**`v24_4` Solo 信任域实测成果**（`prod_vanilla_v24_4_semimdp_trppo_solo`，[tab_teammate_fused_v24_4.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v24_4.onnx)，`4.302 MB`，CPU `1.961 ms`）：
- **首次实现 `0h/1h` 半马尔可夫 PPO 全程零塌缩并超越 `Init`**：
  - `Init (upd 0)`: `S1 wr=0.91`, `S2 wr=0.78`, `S3 wr=0.55`, `FM wr=0.13 sr=0.75 pk=868` | `comp=1.4960`
  - `PPO 12/18`: **`S1 wr=0.94`**, `S2 wr=0.79`, `S3 sc=1.38`, **`FM wr=0.15 sr=0.76 pk=913`** | **`comp=1.5424*`**
  - `PPO 18/18`: `S1 wr=0.91`, **`S2 wr=0.80`**, `S3 wr=0.54`, **`FM sr=0.77 pk=928`** | `comp=1.5012 > Init`（信任域 `V=+1.426, EV=0.628, Wait%=41.2%, kl=0.00092, clip=0.7%`）
- **Held-out `full_solo_test` 对比 `v24_3` 基线**：
  - 终局胜率 **`4.96% → 7.32% (+47.6%)`**、生存率 **`75.86% → 77.59%`**、官方分 **`9,537 → 10,175 (+6.7%)`**、波次无损率 **`59.6% → 62.4%`**、胜局重装 AOE **`0.0 → 1.37`**、综合分 **`0.1868 → 0.2263 (+21.1%)`**；
- **Stage B 融合**：`ret = 104.16`、`pop = 137.9`、`dual = 42.8%`，CPU 端到端推理 `1.961 ms`。

### 7.3 `Micro v4_5` 盲区巡防与咬房转火专项升级
针对 `live_run77a/b` 的东侧盲区漏巡与优先转火贴脸咬房跑尸，在 [micro_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_sandbox.py) 强化 `S4/S9` 65% 盲区潜行偏置、`7.0s` 滚动巡防覆盖奖励与 `<=5.0c` 咬房目标转火激励，热启 `v4_4` 训练 `80 × H=64`（7m 38s）导出 [tab_exp_micro_v4_5.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_exp_micro_v4_5.onnx)（`1.32 MB`，CPU `N=5: 0.297 ms / N=25: 0.810 ms / N=100: 2.606 ms`）：
- 对比 `v4_4` 零样本基线（同 65% 盲区新基准 `ALL 600`）：`S4` 盲区伏击 **`96.7% → 100.0%`**、`S9` 巡防与矿袋清理 **`74.6% → 76.3%`**、`S6` **`97.1% → 98.6%`**、`b_lost` **`0.09 → 0.07 (-22%)`**、`seaW` **`1.00 → 0.93`**、`fogK` **`6.8 → 5.1 (-25%)`**、`stk` **`1.0 → 0.3 (-70%)`**、`ptrB` **`21 → 31 (+48%)`**、`sn_str` **`93.9% → 99.0%`**、`comp` **`143.1 → 143.6*`**。

### 7.4 最终门禁与下一步（`2026-12-25 09:02`）
- **全量门禁通过**：Python 单测 **`64/64`**、`audit_vanilla_ledger.py` **`golden_max_err=0, table_mismatches=0`**、C# `dotnet test` **`175/175`**、残留 `TheyAreBillions` 进程 `0`、存档外部备份 `32/32` 完好、未覆盖任何生产 ONNX alias、未触碰 C# 执行层代码。

### 7.5 `live_run78a/b/c/d` 三图实测与 2×2 消融对照（`2026-12-25 09:18`）

| 地图 | Run | 组合 (`Macro + Micro`) | 存活天数 | 首次破口 | 峰值人口 | 峰值兵力 | 兵营数 | 落点表现 (`hits/fb, dual%`) | 关键诊断 |
|---|---|---|---:|---:|---:|---|---:|---|---|
| **`BR16`** | `77a` | `v24_3 + v4_4` | **`D07H18`** | `D04H02` | `196` | `[7,1,0,0]` | `1` (`D6H00`) | `70/0, 54.8%` | `D3H08` 木工坊、`6` 电塔 |
| **`BR16`** | `78a` | `v24_4 + v4_5` | `D03H23` | `D03H07` | `148` | `[4,1,0,0]` | `0` | `48/0, 54.3%` | `v4_5` 西侧追击/轮转留出 13c 空窗 |
| **`BR16`** | **`78d`** | **`v24_4 + v4_4`** | **`D07H11`** | **`D05H16` ★** | **`226` ★** | `[6,1,0,0]` | **`1` (`D5H16`)** | **`83/0, 49.1%`** | **前 5.7 天零擦伤、D5 达 `218` 人口/`+478/8h`**；但仍未建木工坊/农场，8 电塔拉至 27.5 格使猎屋孤悬 |
| **`BR17`** | `78b` | `v24_4 + v4_5` | `D04H19` | `D04H02` | `128` | `[4,1,0,0]` | `0` | **`50/0, 73.3% (brick 70.0%)` ★** | **落点双排/砖块双刷新纪录**；`v4_5` `MK/AN=0.080`，但 D4 前 7 电塔拉至 21 格且东北角风车孤悬 |
| **`VO19`** (`900%`) | `78c` | `v24_4 + v4_5` | `D02H17` | `D01H01` | `56` | `[4,1,0,0]` | `0` | `19/0, 25.0%` | `v4_5` 主动点杀 `PtrEnemy=1596`（3× `v4_4`）、`MoveKitePure -64%`；但 `Expand_TeslaGrid(t=0)` 连续重试失败 22 次 |

- **2×2 消融核心结论**：
  1. **操作模型以 `Micro v4_4` 为当前最优实机版本**：同局 `BR16` 对比 `78d (v4_4)` vs `78a (v4_5)`，`v4_4` 将首次受击从 `D03H07` 推迟至 **`D05H16`**、存活翻倍（`D03H23 → D07H11`）、峰值人口 `148 → 226`；`v4_5` 因在开阔图上过于激进追击 `PtrEnemy` 与快速轮转，反而制造早期 13–19 格侧翼空窗；
  2. **宏观模型 `v24_4` 经济起手更强且落点创新高**（`BR16` D5 达 `218` 人口/`+478/8h`、`BR17` 双排 `73.3% / exact_brick 70.0%`），但仍存在两项实机卡点导致止步 D7–D8：
     - **未建木工坊/农场/弩车**：手握 `724–916G` 仍持续铺电塔（至 27.5 格）+ 造 17 座猎屋/渔屋，强行把脆弱民房/猎屋推到 5–6 游侠无法覆盖的外圈；
     - **实机桥接缺失败冷却**：`VO19` 上 `Expand_TeslaGrid(t=0)` 被尸群挡位后连续 22 次重复尝试，未走短冷却掩码跳过。

---

## 8. `v24_5 / v24_5b` 精确地形自然窄口几何、`Micro v4_6` 与零 GPU `HeadlessNoRender` 极速底座（`2026-12-25 17:20`）

### 8.1 零迷雾作弊自然窄口几何与扩张周长净增量（`ΔPerim`）
- 新增 [natural_chokes.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/natural_chokes.py)（单测 [test_natural_chokes.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tests/test_natural_chokes.py) 通过）：仅读取已探索格（`explored32`）内的地形障碍（森林/山脉/水域）做正交法向射线扫描，计算**精确障碍对障碍自然窄口宽度**、**走廊瓶颈纵横比**及**吞并相邻区域的防线周长净增量 `ΔPerim`**；
- 特征与模型升级（[surrogate_env.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/surrogate_env.py) / [model_gat.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/model_gat.py) / [train_pipeline.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/train_pipeline.py)）：
  - `REGION_FEAT_DIM: 32 → 34`（`R[32]` 外沿最窄自然口宽度、`R[33]` 扩张 `-ΔPerim` 周长收敛收益），`CHOKE_FEAT_DIM: 18 → 20`（`C[18]` 精确障碍窄口宽度、`C[19]` 走廊纵横比）；
  - `VanillaCoopGraphPolicy` 增加基于 `Ch8` 指挥中心高斯信标定位的 `8×8` CNN 空间特征对齐采样桥（`LayerNorm(48) + Linear(48, 128)` + 零初始化门控参数 `spatial_tok_gate`），并在 PPO KL 锚定中补齐条件指针 KL（`+ 0.5 * KL_tgt`）与 `--terrain-adapter-only` 切片冻结微调模式；
  - 启用 `micro_cap=1024` 4 分块精确梯度累积与预分配 Rollout 缓冲区（`7efb1fb`），将 `mb=4096` 训练峰值独立显存从 `11.92 GB + 1.89 GB 共享溢出` 降至 **`3.87~6.82 GB / 12.28 GB`（`0.0 MB` 溢出）**。

### 8.2 `Micro v4_6` 防声东击西与自然窄口锚定 + 零 GPU `HeadlessNoRender` 实机极速底座
- **`Micro v4_6`**（[tab_exp_micro_v4_6.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_exp_micro_v4_6.onnx)，`1.32 MB`，CPU `N=5: 0.326 ms`）：在 `S3/S4` 引入 50% 声东击西双线诱饵陷阱并配合 [live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py) 自然窄口驻防点吸附与扇区隔离警报，全套 600 局评测 **`wr=92.2%, comp=141.8*`**，**`S0/S1/S3/S4` 全部 `100.0%`**，迷雾冒进死亡 `fogK` 下降 `44%`。
- **零 GPU `HeadlessNoRender` + 多核加速底座**（`568b78d`，`dotnet test 177/177` 全绿）：跳过全部 `RenderScene / UpdateSceneObject / DrawScene`（0% 3D GPU 占用），将 `ControlServer.AiLiveObsTool` 从遍历 `58,256` 全实体优化为 `EntitiesOfType` 过滤（`<0.4 ms`），并修复 `ZombieSimulationLodManager` 中立废墟误唤醒。实机在 GPU 后台训练同时跑出 **`BR16` 均值 `386.2 TPS` / 持续峰值 `480~509.6 TPS`（`16x~17x`）**，`VO19` 900% 荒原 `Expand_TeslaGrid` 失败从 `22` 次降至 `1` 次。

### 8.3 `v24_5` / `v24_5b` 训练结果与 `live_run80a/b/c` 三图实测深层诊断
- **`v24_5b` 冻结主干地形 Adapter 训练**（[tab_teammate_fused_v24_5b.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v24_5b.onnx)，`4.36 MB`，CPU `2.007 ms`）：`spatial_tok_gate` 激活至 `[-0.1223, +0.1529]`，`||Wr32||=0.098, ||Wc18||=0.126`；Stage A 标准评测 `S1 wr=94.53%, sl=0.78%`，`S2 ctrl_reg: 1.08 → 1.27`（铁 `+27%`、石油 `3.0×`），`S3 wr: 48.8% → 53.3%`（终局人口 `+109`）；独立测试集 `full_solo_test` 控制区 `2.24 → 2.44`、封墙口数 `0.62 → 0.90 (+45%)`，双人干扰 `stage2_coop_test` 胜率 `50.0% → 50.8%`。
- **`live_run80a/b/c` 三图无头极速实测（`v24_5b + Micro v4_6`，总耗时仅 `3m16s`）**：
  - `BR17`（`80b`，峰值 `509.6 TPS`）：首次破口较 `78b` **推迟整整 `+24h`（`D04H02 → D05H02`）**，存活提升至 `D05H12`，`D3H03` 成功采石并主动向 `t=24/22/16` 指定窄口方向扩张电塔；
  - `BR16`（`80a`，峰值 `480.2 TPS`）：存活至 `D04H18`（首次受击 `D04H07`，较 `78a` `D03H07` 推迟 `+24h`），`D04H00` 存款达 `1,056G`；
  - `VO19`（`80c`，`900%` 荒原）：存活至 `D01H23`，峰值人口 `66`（较 `78c` `56` `+18%`），`Expand_TeslaGrid` 零失败（`1/1` 成功）。
- **核心新发现（解释实机为何手握 `1,000G+` 仍卡住木工坊/兵营的精确机制）**：
  1. **`0h` 瞬时时钟下的“木材截流死循环（Wood-Drain Loop）”**：在 `80a (BR16)` `D04H01~H15`（`G=1035~1056, E=31~68 充裕, W=21~35`）与 `80b (BR17)` `D03H23~D04H19`（`G=968~1054, E=52 充裕, W=16~24`）的决策日志中，因 `W < 40` 使 `WoodWorkshop (40W)` 暂时处于 `action_mask` 掩码不可选状态，而 `0h` 瞬时时钟在每次 `W` 刚攒到 `10~35` 时高频触发决策，`Macro` 连续选中合法的 `Build_PowerBuffer`（风车 `-20W`，尽管余电高达 `31~68`！）和 `Expand_TeslaGrid`（电塔 `-10W`），在 `W` 跨过 `40W` 前反复把木材清零，同时把无兵保护的电塔外推至 `23.5` 格导致渔屋孤悬破口！
  2. **`900%` 高噪图开局士兵开火抽空侧翼**：`VO19` 上开局士兵外圈开火吸走主力，使对侧无墙扇区出现 `0` 游侠空窗。
- **下一步针对性解决方向**：
  - 在 `SurrogateEnv` / 实机混合 Stage-1 Rollout 中对齐锯木厂早期木材产出节奏与余电充裕时盲造风车/裸推无兵电塔的真实代价（不写硬规则，让模型学会 `G>=500, tech=0, W=20..39` 时选 `Wait_SaveGold` 憋出 `40W` 木工坊/兵营，且 `Placement Ch28` 严格绑定实时兵力覆盖包络）；
  - `Micro v4_7` 加入实机地形 `4R+1S` 360° 多扇区保卫战（`S10`），训练士兵高噪静音内卫与非主战扇区单游侠钉哨。

---

## 9. `Micro v4_7` 反调虎离山升级、`v24_6` 融合训练与四项实机根因精修（`2026-12-25 21:05`）

### 9.1 `Micro v4_7` 反跨基地追击踩踏与高噪士兵静音内卫
- 在 [micro_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_sandbox.py) 强化 `S4 / S9` 持续 3 波诱饵牵制（`t=0..40`）+ 对侧延迟偷袭（`t=48..80`）+ `45%~50%` `1.30×` 高噪对局，并加入个体级跨基地追击拥挤惩罚（当目标距自身 `>13c` 且已有 `>=2` 名更近队友接战、同时对侧民房扇区无哨时扣 `-0.050`）、单兵钉哨奖励（`+0.020`）与高噪早期士兵内圈静音预备队激励（`+0.014`）；
- 热启 `v4_6` 训练 `100 × H=64`（`9m37s`）导出 [tab_exp_micro_v4_7.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_exp_micro_v4_7.onnx)（`1.32 MB`，单核 CPU `N=5: 0.305 ms`）：
  - 在更难的新评测集上对比 `v4_6`：总胜率 **`90.8% → 94.0%`**，综合分 **`139.8 → 145.4*`（历史新高）**，**`S0 / S1 / S2 / S4` 全部 `100.0%`**，**`S5`（噪音连锁防卫）`79.7% → 91.3% (+11.6%)`**，**`S9`（诱饵调虎离山）`59.3% → 71.2% (+11.9%)`**，`ptrB: 18 → 44 (2.44×)`，`b_lost: 0.09 → 0.07`；
  - `live_run81c/d/e` 实机 A/B 验证：三图首破点 `6.5c` 内驻防兵力由 `80a/b/c` 的 **`0, 0, 0` 全部升至 `2~3`**，`BR16`（`81e`）存活跳升 `+45h` 至 `D05H07`，`VO19`（`81c`）首破推迟 `+6h` 并安全拾取双物资箱。

### 9.2 `v24_6` 训练产出与 `live_run81/82` 定位的四项深层根因
- **`v24_6` 主干 + 选址融合**（[tab_teammate_fused_v24_6.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v24_6.onnx)，`4.36 MB`，CPU 端到端 `2.153 ms`，详见 [fused_pipeline_report.json](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/runs/prod_vanilla_v24_6_wood_midfork_trppo_stageB/fused_pipeline_report.json)）：
  - 在按原版 `SameBuildingMargin=4` 收紧 `home_reg` 前期锯木厂上限（`eff_wood_cap <= 2..3`）后的真实木材环境下，Stage A 最优策略保持 `S1 wr=90.62%`（盲测 `91.41%, sl=3.91%`）、`S2 wr=75.59%`、`S3 wr=51.18%`（`walled_chokes=1.97`）、`FM wr=12.50%`（`surv=76.23%`），且 `PPO 12/12` 将 4 模态双 Critic 训练至完全收敛（**`EV = 0.684`**）；
  - **Stage B 选址融合创新高**：`ret = 106.31*`（超越 `Init 104.16` 与 `Oracle 71.17`），`pop = 139.0`，`dual = 43.7%`，`hsurv = 42.7%`，`fail = 51.8%`。
- **结合 `live_run81d` 与 `live_run82a/b/c` 决策/伤亡日志定位的四项精确根因（均无硬编码策略规则）**：
  1. **`live_neural_micro.py` 版本号解析漏挂 `v4_7` 迷雾射线**：`self.v4_4_mode` 原先匹配 `("v4_4", "v4_5", "v4_6", "v5")`，导致加载 `tab_exp_micro_v4_7.onnx` 时 `fog_rays` 误置为 `False`，向按 `fog_rays=True` 训练的 `v4_7` 输入全 `1.0` 射线并令黑雾偏转失效；同时残血收枪 `MoveKitePure` 未对前方 `<=5.8c` 可见近敌锥区做偏转/开火回退（导致 `BR17` 残血游侠收枪撞向正东方跑尸）。现已修复并通过单测 `69/69`。
  2. **`run_live_ai_match.py` 二号锯木厂过境电塔 `day >= 8` 盲区与早期过远清图目标**：`82a (BR16)` 与 `82b (BR17)` 中 `Macro` 连续 `6~8` 次下达 `Build_Wood + Expand_TeslaGrid` 请求二号锯木厂，但 `_find_priority_unpowered_veins` 将二号林地桥接锁在 `day >= 8`，反而在 `1` 座锯木厂（`+8W/8h`）耗尽初始林地后优先向 `32.1c` 外的石矿架塔/派 `2` 名开局游侠远征（石矿场需 `30W` 而锯木厂仅需 `0W`），既卡死木材产能又拉空 `4` 游侠防线。现已在 `ACT_BUILD_WOOD` 触发 `region_spot_empty` 且 `woodProd < 12`（或 `day >= 3`）时解锁近距（`<=26c`）已探索林地优先桥接。
  3. **`train_pipeline.py` `free_acts=[9]` 豁免 `ACT_BUILD_POWER` KL 锚定**：`--kl-anchor-after-wakeup` 原先将 `kl_keep_mask[9] = False` 置空，导致 `0h` 瞬时时钟下熵探索单向抬高 `Build_PowerBuffer`（风车 `-20W`）logit，成为 `v24_6` 后期 `comp` 低于 `Init` 的直接原因。现已对齐为全 `32` 动作完整 KL 锚定（`free_acts=[]`）。
  4. **`surrogate_env.py` 木工坊前富余电力造风车 / 无缺口关停采集惩罚校准**：补齐 `facility_tier == 0` 且余电充裕（`>=14~20E`）、木材紧缺（`<45W`）时盲造 `MillWood (-20W)` 以及工电充裕（`Wk>=8, E>=10`）时误调 `Pause_Facility` 关停锯木厂的即时塑形信号，并嫁接已收敛至 `EV=0.684` 的双 Critic 启动 `v24_6b` 精修训练。


---

## 10. `v24_10` 去除被动溢出税、实机摆放安全基线与 `Micro v5_0` 五类纯原生原子指令零规则实测（`2026-12-26 10:45`）

### 10.1 `v24_10` 宏观与融合选址（根治 `v24_9` 被动税塌缩 + 空木塔伪防线分）
- **根因定位与修复（[surrogate_env.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/surrogate_env.py)）**：
  1. 移除每 8h 回合叠加的被动库存税 `unmkt_res_waste`（该项在无市场前 35~45 天对健康 2 锯木厂/2 石矿/2 铁矿经济累积扣减高达 `-3.6`/局，直接导致 `v24_9` `comp` 由 `1.44` 塌缩至 `0.92`）；改为动作触发型即时约束 `over_iron_pre` / `over_iron_cap`，仅对实际溢出建矿动作施压；
  2. 修复 `fr_outpost_cnt` 漏洞：无驻军 0 DPS 空 `WatchTowerWood` 不再计入防线岗哨分（`0.0`），仅驻军木塔计 `0.35`、真实火力塔/陷阱计 `1.0`。
- **`v24_10` 训练与导出结果（[fused_pipeline_report.json](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/runs/prod_vanilla_v24_10_clean_overflow_trppo_stageB/fused_pipeline_report.json)）**：
  - **Stage A 宏观**：彻底消除 `v24_9` 塌缩，标准评估 `S1 wr = 94.53%`（`col = 491.6, wave_clean = 92.6%`）、**`S2 wr = 80.00%`**（`peak = 1050.4, Sn = 89.7, arm = 158.9, sl = 12.0%`）、`S3 wr = 50.83%`（`Sn = 93.2, arm = 162.3`）、整体 `comp = 1.4397`；独立盲测 `full_solo_test` 胜率 `2.56% > 基线 1.72%`（`peak = 1020.0`, `comp = 0.1495 > 0.1373`）；
  - **Stage B 融合选址**：创新高 **`ret = 103.56*`**（`sust_pop = 139.1`, `dual_cov = 45.02%`, `bp_brick = 48.2%`），导出 [tab_teammate_fused_v24_10.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v24_10.onnx)（`4.36 MB`，单核 CPU `2.06 ms`）。
- **实机摆放桥接校准（[live_placement_controller.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_placement_controller.py)）**：
  - 区分静音 `Sawmill`（`5.8c / 7.2c`）与高噪 `Quarry/Oil`（`7.8c / 11.5c`）跑尸净空；
  - 对早期 `B_TESLA` 加入诚实亮视野（`watched_t | defended_m`）与守圈半径约束，消除 4/4 图灰雾孤悬电塔破口；对早期核心功能建筑（木工坊/兵营/市场/银行/仓库）增加内圈软偏好。

### 10.2 `Micro v5_0`：五类纯原生 TAB 原子指令（1:1 透传、零策略规则）
- **核心架构变革（[micro_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_sandbox.py) / [live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py) / [train_micro_experiment.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/train_micro_experiment.py)）**：
  - 零 C# 改动直接复用 [ControlServer.cs](file:///d:/ClaudeCodeProject/TABCoopMod/src/TABCoopMod/Testing/ControlServer.cs#L4974-L4982) 已暴露的 64 位实体 ID（`visibleEnemies[row][5]`）与 [GameBridge.03_CommandsAndAsyncPatching.cs](file:///d:/ClaudeCodeProject/TABCoopMod/src/TABCoopMod/Core/GameBridge.03_CommandsAndAsyncPatching.cs#L2214-L2226) 原生 `ZXCommandTarget.EntityRef` 锁定通路（JSON 以字符串传递 `targetEntityId` 避免 64 位精度丢失）；
  - 绕过 `v4` 逾千行策略翻译规则，在 `v5_mode` 中将全部神经网络输出 1:1 透传为 **5 类纯原生 TAB 原子指令**（兼顾前期精确点杀与中后期百人军团抗大尸潮低开销自由开火）：
    1. `FocusEnemy(slot 0..15)` → `ZX.Commands.Attack` + `targetEntityId`（绕过杂兵锁定指定实体，同目标 4s 去重 `FocusDedupSkip` 零打断前摇）；
    2. `AttackMove(1)` → 地面 `ZX.Commands.Attack(x, y)`（无 `targetEntityId`，`3×3` 格空间合桶，无活动威胁时不唤醒沉睡尸）；
    3. `MoveTo(dir / goal / bldg)` → 纯 `move_units(x, y)`（原生 A* 收枪走位，零 `MoveAtkPos` 越权改写）；
    4. `SetStrongest(10) / SetNearest(11)` → `SetTargetPriorityStrongest / Nearest`（仅对同态或 `<4s` 重复切换去重，支持大尸潮零开销 30Hz 自动狙特感）；
    5. `StopHold(0)` → 仅在打断 `"move" / "atk" / "focus"` 任一进行中指令时发一次 `ZX.Commands.Stop`，站桩零 RPC。
- **GPU 训练表现（`exp_micro_v5_0`，从 `v4_9` 热启 `100 × H=64`，`11m27s`）**：
  - 导出 [tab_exp_micro_v5_0.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_exp_micro_v5_0.onnx)（`1.32 MB`，单核 CPU `N=5: 0.340 ms / N=25: 0.822 ms / N=100: 2.662 ms / N=150: 3.918 ms`）；
  - 600 局验证集曲线单调上升至 `100/100`：**`wr = 91.2%`**, **`comp = 139.9*`**，单位阵亡减半（`u_lost: 0.24 → 0.12`），黑雾外拉减半（`fogK: 4.8 → 2.8`），`sn_str = 99.3%`，`m8max = 13.4%`（`S0/S1/S4=100%`, `S6=98.6%`, `S3=97.9%`, `S5=87.0% (+7.3%)`, `S9=72.9% (+8.5%)`）。

### 10.3 `live_run96a..e`（`v24_10 + v4_9`）vs `live_run97a..e`（`v24_10 + v5_0` 零规则）五图头对头实测

| 地图（官方配置） | Micro 版本 | 存活天数 | 首次破口 | 首次阵亡 | 峰值人口 | 峰值兵力 | 已研科技 | 双排/砖块对齐 |
|---|---|---:|---:|---:|---:|---|---|---|
| **`BR 20261217`** (`1.0 / 0.8`) | `v4_9` (规则翻译) | **`D10H11` ★** | **`D09H21`** (`Farm`) | **`D10H10`** | **`176`** | `14R+1So` | `D6:Ballista, D7:Farms` | `63.4% / 48.8%` |
| **`BR 20261217`** (`1.0 / 0.8`) | `v5_0` (零规则) | `D08H08` | `D07H18` (`MillWood`) | `D07H16` | `158` | `4R+1So` | `[]` | `59.4% / 46.9%` |
| **`BR 20261216`** (`1.0 / 0.8`) | `v4_9` (规则翻译) | `D05H21` | `D05H02` (`Tent`) | `D05H20` | `106` | `4R+1So` | `D5:Ballista` | `57.1% / 47.6%` |
| **`BR 20261216`** (`1.0 / 0.8`) | `v5_0` (零规则) | `D05H12` | `D05H02` (`Tent`) | **`None` ★（零阵亡）** | **`120`** | `4R+1So` | `[]` | `56.0% / 52.0%` |
| **`FA 20261221`** (`1.0 / 0.8`) | `v4_9` (规则翻译) | `D06H18` | `D05H02` (`Tesla`) | `D06H18` | `116` | `4R+1So` | `[]` | `26.1% / 17.4%` |
| **`FA 20261221`** (`1.0 / 0.8`) | `v5_0` (零规则) | `D05H16` | `D04H06` (`Hunter`) | `D05H16` | **`144`** | `4R+1So` | `[]` | `37.9% / 24.1%` |
| **`DS 20261222`** (`1.0 / 0.8`) | `v4_9` (规则翻译) | `D02H10` | `D01H19` (`Tent`) | `D01H21` | `50` | `4R+1So` | `[]` | `57.1% / 50.0%` |
| **`DS 20261222`** (`1.0 / 0.8`) | `v5_0` (零规则) | **`D02H12` ★** | **`D02H01` (+6h)** | **`D02H09` (+12h)** | `50` | `4R+1So` | `[]` | **`77.8% / 77.8%`** |
| **`VO 20261219`** (`900%`: `1.8 / 0.8`) | `v4_9` (规则翻译) | `D01H16` | `D01H05` (`Hunter`) | `D01H13` | `52` | `4R+1So` | `[]` | `40.0% / 40.0%` |
| **`VO 20261219`** (`900%`: `1.8 / 0.8`) | `v5_0` (零规则) | `D01H10` | `D00H19` (`Tent`) | **`None` ★（零阵亡）** | `30` | `4R+1So` | `[]` | `66.7% / 66.7%` |

- **实测关键结论**：
  1. **`v24_10 + v4_9` 在 `BR17` 刷新实机纪录**：**`D10H11`、`176` 人口、`14 游侠 + 1 士兵`、前 `9.88` 天零破口 / `10.42` 天零阵亡**，顺利研发 `D6:TechBallista + D7:TechFarms`；
  2. **`Micro v5_0` 仅凭 100 轮训练、在完全去除 1,000+ 行 `v4` 策略规则的前提下即验证通路可行**：`BR17` 前 `7.75` 天零破口、`DS22` 全面超越 `v4_9`（首破 `+6h`、首死 `+12h`）、`BR16` 与 `VO19 900%` **全程零单位阵亡**（彻底消除 `v4` `MoveAtkPos` 贴脸卡死），零 C# 报错与拒单；
  3. **定位到 `Micro v5_1` 收敛冻结前仅剩的 3 个沙盒 ↔ 实机小缝隙**：
     - **动作退化**：`BR17` 上 `AttackMove` 选中 `2608` 次但仅实际移动 `6` 次，`SetStrongest / SetNearest` 在 4 张非荒原图均来回切换（`43/41`, `18/17`, `30/28`, `13/12`），因沙盒里这两者在无活动敌/站桩时零成本等价于 `Stop`；
     - **大轮数未收敛 + 缺后期大团场景**：`v5_0` 在 `100/100` 步仍在单调爬升（`S9 = 72.9%`、`S5 = 87.0%`），且缺少 20~60 单位 + 百尸混编特感的大团场景；
     - **步长随机化**：沙盒加入 `DT` 抖动（`0.20~0.50s`）与障碍边距随机化后，可一次性拉满 `300~500` 轮至彻底收敛并长期冻结为底层微操模块。

### 10.4 全量门禁与下一阶段路线
- **离线门禁全绿（`2026-12-26 10:45`）**：
  - `python -m pytest ai_trainer/tests -q`：**`91/91` 通过**（`0` 失败）；
  - `python ai_trainer/scripts/audit_vanilla_ledger.py`：**`golden_max_err=0, table_mismatches=0`**；
  - 零残留 `TheyAreBillions` 进程、外部备份 `D:\TAB_Saves_Backup\live_ai_match_20261216` **`32/32` 文件完好**、默认生产 ONNX alias 未改动、零 C# 文件改动。
- **下一步优先级**：
  1. **`Micro v5_1` 一次性收敛冻结**：修补上述 3 项沙盒语义/场景/步长对齐后直接训满 `400~500` 轮至指标趋平，实机超越 `v4_9` 后冻结并同步通知 C# 副官代理升级至 `v5`；
  2. **摆放模型零护栏化**：为 Stage B 新增第 30 通道 `watched`（亮视野 vs 灰雾）并模拟灰雾施工破口风险，随后通过消融移除当前临时摆放距离/视野护栏。


---

## 11. `Micro v5_3` 前中期房区自动防御收敛、五图「死因清零清单」实机验收与主线切回宏观瓶颈（`2026-12-26 14:44`）

### 11.1 `Micro v5_1 ~ v5_3` 训练排障与最终收敛配置
- **四项逐一排除的 RL 训练干扰源**（[micro_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_sandbox.py) / [train_micro_experiment.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/train_micro_experiment.py) / [live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py)）：
  1. `S10_LargeSwarmFreeFire` 由最初 52 尸无墙双面突袭（规则基线仅 `7%`、`0%` 梯度污染）校准为 `12` 混编兵（`5 狙 + 3 兵 + 2 游 + 2 死神` + 弩车 + 双木刺）迎战正面通道 `36` 尸潮（含 `4 口水 + 2 女妖 + 2 胖子`），规则基线 `95.3% wr / u_lost=3.28`；
  2. 修复 `bystander_idle` 装弹误扣 Bug：原 `~firing` 会对射程内正常装弹/前摇的防卫游侠与狙击手倒扣 `-0.045`/步（占周期 75%~89%），修正为仅惩罚真正站在射程外（`u_range < d_hit_prev <= 11.5`）且射程内无目标（`~in_range.any(-1)`）的旁观单位；
  3. 移除了 `loud_outer_sol`（误罚在 `r=10.5~14c` 外圈房前提前击杀流兵的士兵）、修正 `deg_atk_move` 不再误罚射程内开火、移除训练端不对称单边优先级掩码（原导致 `SetNearest` 翻 3 倍、狙击 `sn_str` 跌至 `60%`），并在实机端 `v5_mode` 保留 `u_range + 2.5` 无近敌零切换掩码；
  4. 新增 `--critic-warmup 10` + `--kl-coef 0.010` TR-PPO 锚定 + 对称 `DT ∈ [0.20, 0.30]` 步长随机化，并按实战权重把 **77%** 训练比重集中在**前中期房区自动防御 + 小规模波次**（`S9 25% / S4 16% / S5 15% / S6 11% / S8 10%`），`S10` 仅保留 `4%` 自由开火/AOE 选点防遗忘锚点。
- **`exp_micro_v5_3` 最终收敛指标（导出 [tab_exp_micro_v5_3.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_exp_micro_v5_3.onnx)，`1.32 MB`）**：
  - 第 `160/200` 轮突破基线创新高：**`wr = 92.4%`、`comp = 146.1*`（超越 `INIT 144.5`）、`sn_str = 99.0%`（`180` 轮 `99.4%`）**，`S1/S6 = 100.0%`、`S3 = 98.5%`、`S0 = 98.3%`、`S4 = 98.1%`、`S2 = 96.4%`、`S10 = 94.6%`、`S7 = 90.0% (+8.3%)`、`S8 = 89.0% (+4.1%)`、`S9 = 72.3% (+3.1%)`，建筑协防指针 `ptrB` 翻近一倍（`22 → 39`）。

### 11.2 五图实机「死因清零清单」验收（`live_run99a..e`：`v24_10 + Micro v5_3` 零规则）

| 评估维度 | `v5_0` 状态 | **`v5_3` 实机状态（5/5 图零规则）** |
|---|---|---|
| **首破空防漏口 (`u<=6.5 = 0`)** | 3/5 图爆雷（`VO19/DS22/FA21` 全 `0`） | **✅ 5/5 图全部清零**（`u<=6.5 = 4, 1, 1, 1, 2`） |
| **射程外 `StopHold` 发呆看房被咬** | `FA21` 游侠 `6.94c` 站桩发呆 | **✅ 5/5 图全部清零**（`0` 次射程外旁观破口） |
| **和平巡防期无意义优先级切换** | `BR17 43/41`, `FA21 30/28`, `BR16 18/17` | **✅ 基本清零**（`BR16 0/0`, `FA21 0/0`, `VO19 2/1`, `BR17 10/10`） |
| **开局士兵外冲引爆 `VO19 900%`** | 士兵跑出 `13.3c` 开枪放空北口 | **✅ 已清零**（`VO19` 活至 `D01H18 > v4_9 D01H16`，`u<=6.5=2..4`） |
| **指令吞吐开销** | `BR17` `2,689` 条 | **✅ 减半**（`BR17` 仅 `1,352` 条，`-50%`） |

**逐图真实死因解剖（定位下一步真正卡住阶段里程碑的元凶）**：
1. **`BR17`**（`D08H10`, `168p`, `D7:TechBallista + D8:TechLookoutTower`, `5R+1So`）：首破点 `u<=6.5=4`（非微操漏防），真因是 **宏观研完弩车+起兵营后却 `0` 座弩车**（转去造了望塔 `LookoutTower`）且仅补了 `1` 游侠，东侧房区铺至 `21.5c` 撞上跑尸+大胖子（`zt=2`）硬吃不下。
2. **`BR16`**（`D05H22`, `134p`, `4R+1So`, `0` 科技）：`D05H02` 南侧游侠贴脸 `MoveToDir` 拉扯阵亡引发北矿缺防；同时 **宏观 D5 手握 `991G, 48W, E=58` 仍 `0` 木工坊 / `0` 兵营**。
3. **`FA21`**（`D05H04`, `130p`, `4R+1So`, `0` 科技）：**宏观 `Scout_Frontier` 连续 `4` 次把开局游侠派去 `30.2c` 外（`[154.4, 142.7]`）孤军送死**，且前期连造 `3` 座风车吃掉 `60W` 导致 `0` 木工坊；士兵贴脸 `MoveToDir` 避让过早。
4. **`DS22`**（`D02H04`, `50p`, `4R+1So`, `0` 科技）：**宏观 D1 `0` 锯木厂却连造 `2` 座风车（余电堆到 `E=85`、木材清零 `W=0`）**，且 **`Scout_Frontier` 把 1 名开局游侠派到 `24.5c` 外（`[150.9, 136.7]`）送死**。
5. **`VO19 900%`**（`D01H18`, `52p`, `4R+1So`）：`u<=6.5 = 2..4` 无人空防，主因东侧高密 `900%` 跑尸群逼近贴脸 `d_cc=12.4c` 猎屋硬压死初始 5 人。

### 11.3 全量门禁核验与阶段决策（`2026-12-26 14:44`）
- **离线门禁全绿**：`python -m pytest ai_trainer/tests -q` **`92/92` 通过**；`audit_vanilla_ledger.py` **`golden_max_err=0, table_mismatches=0`**；`0` 残留游戏进程；`D:\TAB_Saves_Backup\live_ai_match_20261216` **`32/32` 完好**；生产 ONNX alias 与 C# 代码零改动。
- **阶段结论**：`Micro v5_3` 零规则五类原生原子指令已清零前期 4 大核心微操死因，**建议暂行冻结为稳定微操基线**，将主线火力切回当前真正卡住“过第一波（D11~D14）/ 转中期（D20+）”里程碑的 4 项宏观/桥接死因：
  1. 根治 D1~D5 零锯木厂/余电充裕时狂造风车清零木材（`DS22 E=85, W=0` / `FA21 3` 风车）与 `991G+48W` 不起木工坊；
  2. 解决 `BR17` 研发 `TechBallista` 后却不造弩车（`Build_DefTower=0`）转造望塔的问题；
  3. 修正 `Scout_Frontier` 在仅有初始 `4R+1So` 时把单兵派去 `24~30c` 外送死的目标半径（`run_live_ai_match.py` 侦察半径对齐当前兵力规模或让模型学会前期慎用远程侦察）；
  4. 摆放模型补充第 30 通道 `watched`（亮视野）并模拟灰雾施工破口，逐步移除临时摆放护栏。


---

## 12. 夜间三模型联动推进：四阶段非对称 Critic（`v25_2b`）、`31` 通道摆放与 `Micro v5_4 / v5_5b` 原版物理对齐（`2026-12-27`）

### 12.1 三模型各自训练突破（零策略硬编码、零生产 alias 覆盖）

1. **宏观决策模型（`v25_1` 地形土地账本校准 + `v25_2 / v25_2b` 四阶段非对称特权 Critic）**：
   - 在 [model_gat.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/model_gat.py) 与 [train_pipeline.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/train_pipeline.py) 新增仅训练期使用的 `phase_value_head[3]` / `phase_win_head[3]`（分别服务 S1/S2/S3 阶段切片，槽位 0 `FullMatch` 直通 `value_head`/`win_value_head`，ONNX 导出签名与推理路径 100% 不变），并按阶段独立归一化优势；
   - 在 [surrogate_env.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/surrogate_env.py) 将 `pause_toggle_cd_h` 校准至 `8.0h`（消除 `9.2%` 启停抖动），在 `p1_econ / p2_expand` 为首座兵营提供有上限的维持中性信用（`first_rax_m <= 1.0`，第 2+ 座兵营零奖励）并将过量兵营罚项 `-0.14 -> -0.055` 精准限定于冗余/前木工坊多兵营；
   - **Stage A `v25_2b`（`PPO 8/21`）**：4 阶段 Critic 解释方差 **`EV 0.45 -> 0.954`**（`[FM:0.79, S1:0.82, S2:0.68, S3:0.86]`，总 `vf_loss=0.0986`），**`comp = 0.9705*`**（超越 `Init 0.9386`）；`full_solo_test` 127 张未见实图整局胜率 **`2.36%` vs `0.79%`（3 倍提升）**，`mean_ctrl_reg 2.15 -> 2.61`，`mean_iron_8h 7.0 -> 11.9`，`S1 rax = 1.54`，防线压力权重 `||W_G66_67|| = 0.00754`（`2.2×`）、`||W_C20|| = 0.00460`（`2.9×`）。

2. **摆放模型（Stage B `31-ch` 亮视野与热侧伏击信号）**：
   - 在 [placement_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/placement_sandbox.py) 将无掩护经济建筑的 `hot_flank_ambush`（`ok_prs >= 0.35, gray_z_7 >= 0.25`）扩展至全部 `is_econ_raw` 建筑；
   - **Stage B `v25_2b_stageB`**：`ret` 从 `Init 101.10 -> 106.05`（**`+4.95`**），人口 `137.8 -> 143.0`，房区存活率 `43.3% -> 44.3%`，草地浪费 `24.1% -> 21.9%`，摆放失败率 `56.1% -> 53.1%`；新通道学得真实非零权重 **`||W_ch29(watched)|| = 0.0290`**、**`||W_ch30(tactical_pressure)|| = 0.0611`**；
   - 导出融合 ONNX：[tab_teammate_fused_v25_2b.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v25_2b.onnx)（`4.364 MB`，CPU 单次 `2.00 ms`）。

3. **微操模型（`Micro v5_4` & `Micro v5_5b` 纯原版物理噪声/防抱团/迷雾对齐）**：
   - **`Micro v5_4`**（[tab_exp_micro_v5_4.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_exp_micro_v5_4.onnx)，`1.32 MB`，CPU `N=5: 0.30 ms`）：新增 35% 紧凑 360° `900% VO/DS` 变体、自适应 `MoveToBldg` 贴防距与健全单位弃房罚项；`PPO 140/180` 达成 **`comp = 146.5*`（`+4.6`）、`wr = 92.3%`（`+2.9%`）**，`S5_SoldierBurstNoise 75.0% -> 89.6% (+14.6%)`、`S3 91.0% -> 98.5%`、`S4/S6 = 100%`；
   - **`Micro v5_5b`**（[tab_exp_micro_v5_5b.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_exp_micro_v5_5b.onnx)，`1.32 MB`，CPU `N=5: 0.306 ms`）：针对实机 `BR16/DS22` 初期士兵开火拉醒黑雾变异体及 4–5 单位抱团的沙盒-实机物理差，在 [micro_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_sandbox.py) 与 [train_micro_experiment.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/train_micro_experiment.py) 补齐：
     - `S0/S4` 真实黑雾变异体（`e_explored=False`）+ `S5` 75% 危险占比 + `LayerActivity >= 6` 声云未完成 `NOISE_POLL_STEPS` 轮询前禁止提前判胜（杜绝“士兵连射 6 枪在变异体听觉轮询前结束回合”的物理漏洞）；
     - 放宽 `overclumped` 生效上限 `n_awake_mob <= 3 -> 8` 适配 900% 常驻活尸密度；
     - 训练与评估端严格屏蔽 `is_watched == 0` 灰雾 `FocusEnemy` 实体锁定，与原版战争迷雾 1:1 对齐。
   - **`exp_micro_v5_5b`（`PPO 140/160`）**：在更严苛的变异体噪声+灰雾物理下刷新 **`comp = 138.4*`**（超越 `INIT 138.3`），**建筑损失下降 `-29%`（`0.24 -> 0.17`）**、**单位阵亡下降 `-17%`（`0.47 -> 0.39`）**、**`ptrB / MoveToBldg` 提升 `+22%`（`51 -> 62`）**、`S5` 在 75% 危险配比下仍升至 **`89.6%`（`+6.3%`）**，`sn_str = 100.0%`。

### 12.2 实机桥接层五项仿真-实机对齐修复（零硬编码策略规则）

- **自适应战术采样限速**（[run_live_ai_match.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/run_live_ai_match.py)）：和平期保持 `16.0×` 极速推进，接战/波次期自动动态限速保障微操采样间隔 **`<= 0.24s`**（解决此前 `16×` 下 `dt = 0.73~1.48s` 采样失明）；
- **区域准入 `enter32` 1:1 对齐**（[run_live_ai_match.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/run_live_ai_match.py)）：实机引入 `watched32` 与持久化 `_confirmed_clear_32`，对齐 `spatial_zombie_sim.py:501`，消除开局 D1–D4 视野擦边泄漏相邻未清野区导致的特斯拉外扩（`BR17` D0–D5 特斯拉由 `5` 座降至 `1` 座）；
- **`e_awake` 环境休眠漂移去噪与 `AttackMove` 实射程原地停火对齐**（[live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py)）：以方向性接近（`e_approaching_b/u`）与奔跑速度（`>=0.65`）取代 `e_spd >= 0.22` 误报；`v5 AttackMove` 在严格实射程内（`u_rng - 0.35`）原地 `Attack(ux, uy)` 30Hz 自由开火（消除 `u_rng + 0.35` 发 `Stop` 导致的 6.15c 射程外冻结与击杀后前冲近战）；
- **灰雾 `FocusEnemy` 非法锁定清零**（[live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py)）：屏蔽 `is_watched == 0` 槽位的 `targetEntityId` 实体锁定，彻底消除 `BR16 (108b)` D3H16–18 全部 4 名游侠追踪灰雾幽灵集体送死的故障；
- **`Scout_Frontier` 破口期门控、单区 20h 冷却与微操托管**（[run_live_ai_match.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/run_live_ai_match.py)）：彻底消除 `BR17 (108a)` D6–D8 对同一 `t=24` 区域连续派探 12 次（含房区与 CC 受击期）并用 `notify_macro_order(5s)` 屏蔽微操的问题。

### 12.3 五图无头实机里程碑与死因归因对照（`FactorPop=1.8, FactorDuration=0.8`）

| 地图（`Pop=1.8 / Dur=0.8`） | `live_run108` (`v25_2b + v5_4`, 修复前) | `live_run111` (`v25_2b + v5_5b`, 全套修复) | 死因与里程碑变化分析 |
|---|---|---|---|
| **`BR 20261217`** | **`D09H05`** (`124p`, `9R+1So`, `WoodWk+Ballista+Rax+TechFarms`, 0 阵亡至 D8) | `D02H18` (`88p`, **`0` 阵亡**, **`0` 变异体**) | `108a` 证明 `v25_2b` 宏观科技链（木工坊→弩车→兵营→10兵→农场）可完整打通；`111a` 暴露非确定性下 D2H2 单跑尸切入南侧单游侠防区引发 60HP 帐篷感染级联 |
| **`BR 20261216`** | `D04H20` (`128p`, `WoodWk`, 4 游侠全死于灰雾 `FocusEnemy`) | `D03H05` (`86p`, **`0` 阵亡**, **`0` 变异体**, `MoveToBldg 4×`) | 灰雾 `FocusEnemy` 4 游侠全灭与 `109b` D2H8 变异体撞基地均彻底清零；残余死因为 D2H17–20 北侧 2 游侠防线遇中级怪+跑尸硬压 |
| **`FA 20261221`** | `D05H17` (`130p`, `WoodWk`, 0 阵亡) | `D04H09` (`102p`, **`0` 阵亡**, **`0` 变异体**, 较 `110c +26h`) | 较同桥接 `110c (D3H7)` 提升 `+26h` 且零阵亡；D3H13 仍出现 `u6.5=5` 东侧抱团致西侧 `MillWood` 短暂空防 |
| **`DS 20261222`** | `D02H04` (`50p`, `WoodWk`, 0 阵亡) | `D01H14` (`50p`, **`0` 变异体**, 1 阵亡) | 清零 `110d` D1H9 变异体直接撞 CC 死因；残余死因为 D1H8 `u6.5=5` 聚集 CC 东南致北侧帐篷空防 |
| **`VO 20261219` (`900%`)** | `D01H14` (`62p`, 0 阵亡) | **`D01H21`** (`36p`, **`0` 变异体**, 触发拆房防火墙) | 持续推进 `D1H14 -> D1H19 -> D1H21`；高密 900% 四面贴脸跑尸对初期 4 游侠火力上限形成刚性考验 |

- **同图严格 `-Deterministic` A/B 对照（`BR 20261217`, `live_run112a_v54` vs `live_run112b_v55b`）**：
  - `v5_4`：`D03H08`、`102p`、`0` 木工坊、`3` 特斯拉，首破 `D02H18` 且西侧锯木厂/渔屋出现 **`u6.5=0`（14.2c 盲区破口）**；
  - **`v5_5b`**：`D03H16 (+8h)`、`110p`、**D02H18 起出 `WoodWorkshop`**、仅 `1` 特斯拉、双排/砖块对齐 **`68.2% / 68.2%`**，首破延后 **`+10h`** 至 `D03H04` 且 **全程 0 次 `u6.5=0` 盲区破口**（`u6.5 = 3, 2, 2, 1`），`FocusEnemy` 提升 `2.7×`（`222 -> 590`）、`StopHold` 下降 `-70%`（`421 -> 126`）、`0` 单位阵亡。

### 12.4 晨间全量门禁与安全核验（`2026-12-27 08:06`）
- **离线单测全绿**：`python -m pytest ai_trainer/tests -q` -> **`96/96` 通过**（`0` 失败）；
- **原版账本审计全绿**：`python ai_trainer/scripts/audit_vanilla_ledger.py` -> **`golden_max_err=0, table_mismatches=0`**；
- **安全与环境卫生**：活跃 `TheyAreBillions` 进程 **`0`**；`D:\TAB_Saves_Backup\live_ai_match_20261216` **`32/32` 文件完好**；生产默认 ONNX alias（`tab_teammate_fused.onnx` / `tab_teammate_vanilla.onnx` / `tab_placement.onnx`）**未触碰**；**0 个 C# 文件改动**、未执行 `git push`。
- **下一步最高杠杆方向**：
  1. 根治 900% 高密实机上 `AttackMove` 在射程内高频粘滞（`FA21/DS22` 仍出现 `u6.5=5` 单侧抱团），在实机微操 `eval_order` 协防通道注入已占敌/已守建筑实时负载并给 `Micro v5_6` 补齐“多线同时接敌时留守薄弱侧”的反粘滞训练场景；
  2. 在 `live_run108a`（已稳定出木工坊→弩车→兵营→10 兵→农场）的基础上，将上述零抱团微操与 `v25_2b` 联合推进突破 **Wave 1（D11–D14）→ 中期 D20+** 里程碑。

---

## 13. `Micro v6_2` + 四层高威胁与扩张可行性教学升级（`v25_3f`）+ 清怪后自动修复实战验收（`2026-12-27`）

### 13.1 四层零硬编码宏观/放置升级与清怪后自动修复
1. **实机桥接层清怪后自动修复与电塔失败退避**：
   - [live_tactical_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_tactical_micro.py) 与 [live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py)：严格遵循原版 `Structure.HasNearEnemies`（4 格近战禁拆锁）规则，保持防火墙拆除只切 `>= 5.2c` 清空区邻房，同时补齐此前完全缺失的 **`ZX.Commands.Repair`** 清怪后批量自动修复（仅当 `0 < hp < max_hp`、`gold >= 10`、周围 `<= 5.5c` 无可见敌人且单建筑冷却 `>= 6.0s` 时触发）。
   - [run_live_ai_match.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/run_live_ai_match.py)：将失败 `Expand_TeslaGrid` 的区域冷却从 `6h` 收紧至 `14h`，并在新电塔落成、`army >= 8` 或首座炮塔落成时自动解除。
2. **代理环境高威胁与扩张物理校准（零硬编码限建）**：
   - [spatial_zombie_sim.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/spatial_zombie_sim.py)：移除虚构的 CC 免费 `0.91` 城防火力；按 `pop_scale` / `noise_mul` 动态收紧近圈游荡/重群距离（`13.2..14.5c` / `16.0..21.0c`）与 DS/VO 单跑尸比例；恢复真实帐篷传染级联（`new_inf = 0.65 * lost_col`，`bite_noise = 1.8 * lost_col`）；按前沿外侧邻区威胁倍率 `fr_ext_thr_mul` 放大无掩护外扩滑脱并回注至 `g[66]` / `C[:, 20]`；1:1 对齐 `Micro v6_2` 哨兵增援机制（起首座兵营补兵后富余静默游侠即可增援第 2 哨兵，采用平滑 `guard_gap = clamp(1 - bf_post_u/2, 0, 1)`，取消旧版 `tot_arm >= 16` 阶跃锁死）。
   - [surrogate_env.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/surrogate_env.py)：新增 `G=4` 同图对齐的 `--contrastive-threat-mix` 四档威胁分层（`40% Standard / 25% Elevated / 20% DS 1.30x / 15% VO 900%`）与训练期特权区域扩张可行性真值 `compute_privileged_region_feasibility()`。
3. **训练期特权辅助头（ONNX 导出自动剥离，零推理开销）**：
   - [model_gat.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/model_gat.py) 与 [train_pipeline.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/train_pipeline.py)：新增 `aux_risk_head`（12h 破防风险预测）与 `aux_reg_feas_head`（每区域真实扩张可行性预测），总参数量 `996,892 < 1M`，ONNX 3 输出契约 100% 不变。
   - **关键训练教训留档（`v25_3 ~ v25_3e` 因果排错）**：
     - 取消阶段结算奖励（`dynamic_trunc_bootstrap`）或对 `lost` 加常数平移都会触发 Semi-MDP 折扣符号翻转（`V < 0` 时 `0.998*V > 1.0*V` 导致 `Wait` 瘫痪，或 `0.998^T * c` 诱发早死套利）；
     - 不可观测随机截断日（`phase_horizon_jitter`）会把 `S2` 解释方差从 `0.81` 压垮到 `0.28`，导致 PPO 在短视 `r0` 噪声下把前期投资动作（`RESEARCH_ECON_TECH`、`BUILD_POWER`）logit 打低 `-1.6..-1.7`；
     - 保留确定性 4-Phase 非对称特权 Critic + `v25_2b` 稳定超参（`H=288, lr=1.5e-5, target_kl=0.005, ent=0.0005, kl_coef=0.020`）+ `G=4` 对齐 `contrastive_threat_mix` + 温和辅助头（`0.04/0.04`）的 **`v25_3f`** 顺利收敛（`CriticWarmup 5/5: EV=0.969 [FM:0.61, S1:0.82, S2:0.81, S3:0.77]`，峰值 `PPO 6/18 comp = 0.7493*` 较 `Init 0.6888` 提升 `+0.0605`）。
4. **摆放模型 31-ch 紧边界热侧翼微调（Stage B）**：
   - [placement_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/placement_sandbox.py)：引入 `threat_tightness` 动态安全深度（未聚焦/滞后侧翼收紧至 `6..10.6c`）、灰雾 `ch29` / 热侧翼 `ch30` 风险项与 `-4.2` 暴露房区传染惩罚；`v25_3f_stageB`（60 updates）在更严苛新沙盒上 `ret` **`90.91 -> 94.73*（+3.82）`**，`dual 39.2% -> 41.4%`，`core_bp 18.2% -> 19.3%`，导出统一融合模型 [tab_teammate_fused_v25_3f.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v25_3f.onnx)（`4.364 MB`，CPU 单次 `2.12 ms`）。
   - **未见测试集 `real_test_graphs.npz`（128 图）全面超越 `v25_2b` 基线**：`S1 wr 75.78% vs 73.44% (+2.34%)`、`S2 wr 48.44% vs 46.88% (+1.56%)`、`S3 wr 25.00% vs 20.16% (+4.84%, comp +26.6%)`、`FullMatch sr 0.5574 vs 0.5322 (comp +9.3%)`。

### 13.2 官方五图无头实机对照验收（`live_run116a..e` vs `live_run115a..e`，`Dur=0.8`）

| 地图（`Pop / Dur=0.8`） | `live_run115` (`v25_2b + Micro v6_2`) | `live_run116` (`v25_3f + Micro v6_2 + Repair`) | 里程碑变化与精确死因归因 |
|---|---|---|---|
| **`BR 20261217` (`1.0`)** | `D05H10`（`120p`，`D5:TechLookoutTower`，`0` 弩车，`0` 修） | **`D41H08`（16min 超时仍存活!!）**（`D3:WoodWk -> D4:TechBallista -> D5:TechFarms -> 2 弩车 + 农场`，**`auto_repairs = 43`**，`dem = 2`，`0` 变异体） | **重大里程碑突破（`+36` 天，连续扛过第 1~8 波尸潮！）**：`v25_3f` 跳过废科技直出双弩车，D6–7 南侧破口触发防火墙 + 清怪后自动修复把 CC 从 `4780` 修回 `5000`；D7 失采石场后 `Build_Stone` 连败 `41` 次卡在 `S=16..19 < 20`，阻断了后续 20 石兵营解锁 |
| **`BR 20261216` (`1.0`)** | `D04H11`（`114p`，木工坊失败，`u6.5=0: 0/12`，`0` 死） | `D04H20`（`134p`，**建成 `WoodWorkshop`**，`0` 单位阵亡，`0` 变异体，`dem = 4`） | **摆放盲区死因**：`WoodWorkshop@[120,131]` 落在了西侧无守卫盲区（最近游侠 **`20.02c`**，`u6.5=0: 12/12`），在建造/初成阶段被咬穿引爆连锁感染 |
| **`FA 20261221` (`1.0`)** | `D10H18`（`148p`，`D9:TechBallista`，`u6.5=0: 4/12`） | `D05H17`（`142p`，D4 建木工坊，`0` 单位阵亡，`rep = 1`，`dem = 2`） | **摆放盲区 + 调兵拉扯**：D4H10 西侧 `HunterCottage@[115.5,145.5]` 牵引部队后，D5H01 东南外置 `HunterCottage@[138.5,148.5]` 处于空防盲区（最近游侠 **`22.31c`**，`u6.5=0: 11/12`）连烧锯木厂与帐篷 |
| **`DS 20261222` (`1.0`)** | `D02H10`（`50p`，`1` 电塔，`0` 死） | `D02H08`（`40p`，D1H16 已建 **`3` 电塔**，`0` 锯木厂，`2` 死） | **荒漠无木裸扩电塔**：在 `Build_Food` 失败（`F=0`）时，宏观连续 3 次 `Expand_TeslaGrid` 把防线拉到 `18.1c` 且耗尽木材（`W=0`），D1H22 跑尸直咬内侧 `TentHouse@[142,138]` |
| **`VO 20261219` (`1.8`)** | `D01H20`（`50p`，`0` 死，`u6.5=0: 0/11`） | `D01H19`（`32p`，`0` 死，`u6.5=0: 0/8`，`rep = 1`） | **900% 首日高密压制**：D1H04 距 CC 仅 `10c` 的 `HunterCottage@[129.5,117.5]` 即遭贴脸咬击（3 单位已在 `6.5c` 内），D1H13 快跑尸直冲 CC，初期 5 兵火力吃紧 |

- **下一轮最高杠杆切入点（由 `live_run116a..e` 死因直接指出）**：
  1. **修复 `BR16`/`FA21` 摆放-微操视野/护卫脱节**：排查为何 `WoodWorkshop@[120,131]` 与 `HunterCottage@[138.5,148.5]` 落在 `u6.5 = 0`（最近部队 `20..22c` 外）且未触发全员回援（检查实机 `Placement ch28/ch29` 构建与微操 `damage_reflex` 响应半径），并修复 `BR17` D7 后 `Build_Stone` 连败 `41` 次卡 `S=16` 无法起兵营的实机选址回退问题；
  2. **治理 `DS22` 零锯木厂前连拍 3 座电塔的开局行为**：确保代理环境与实机对“无木源时提前烧光 20W 建电塔”的经济软锁反馈一致，并继续在多图上把 `BR17` 的 **D41 存活 + 双弩车 + 自动修复** 推广到其余 4 图、打通 **兵营→狙击手→D20+ 全面扩张** 闭环。

### 13.3 `live_run117a..e` 复测与“全面去规则化（Phase 1: Micro v7）”战略转折（`2026-12-27`）

- **本轮实机定位与修复验证**：
  - 修复 `bldg_under_atk_map` 半衰期（`0.25s -> 2.0s` 对齐实机 `1.2..1.6s` 咬合间隔）、单帧暴毙建筑（`lost`）受击钉扎、`MoveToBldg` 外推黑雾/悬崖回缩、Placement 非 Boss 灰雾残影清理与塔防/矿脉放宽、CC 轻微擦伤石材保护、以及荒漠 `minFood` 回退与无木电塔防自锁（离线 `100/100` 通过、`audit_vanilla_ledger` `0` 误差）。
  - 五图实机基准 **`live_run117a..e`** 结果：
    - `u6.5=0` 无守卫盲区破口总量从 **`31/56 (55.4%)` 断崖降至 `3/58 (5.2%)`**（`BR16: 12/12 -> 0/12`, `D04H20 -> D06H12 (+40h)`；`FA21: 11/12 -> 1/12`, `D05H17 -> D06H18 (+25h)`；`BR17: 5/12 -> 2/12`, `Build_Stone fail 41 -> 1`, 建成兵营 + 训练 4 游侠至 `col=136`；`DS22: 3/12 -> 0/10`, 猎人解锁 2 座 + 电塔 `3 -> 2`；`VO19 900%: 0/12`, `col=46`, `0` 阵亡）。
    - **暴露出最后一道核心结构瓶颈（证实“规则补丁治标不治本”）**：
      1. **`MoveToBldg` 规则宏动作在实机中引发“收弓来回散步”**：实机 `_select_top_buildings` 随相邻帐篷逐一被咬不断重锚 `b_pos`，导致模型重复输出 `MoveToBldg` 触发纯 `move_units`（收弓 0 输出）→ `Stop`（打断抬手），在 `FA21/BR16/BR17` 出现游侠距行尸仅 `1.3~3.8c` 却连续 10 秒看行尸啃穿 6 顶帐篷。
      2. **`eval_order` 固定先算士兵后算游侠**：自回归顺序下高噪士兵先抢外圈岗，在 `BR16 (17.5c 北)`、`DS22 (1.3x 东侧)`、`VO19 (正北 106 只行尸墙下)` 开火拉爆全线。
  - **VO 900% 同种子（`VO, Seed=20261219, Pop=1.8, Dur=0.8`）开局去雾测绘**：`[10,14)c` 有 `5` 行尸、`[14,18)c` 有 `85` 行尸、`[18,24)c` 有 `515` 行尸（合计 `<=24c` 压着 **`605` 只贴脸行尸**），跑尸最近 `35.1c`，证明高密开局必须由操作模型自主判断“贴建筑 0.5c 静默点杀 + 士兵后置”而非依赖 `off_b=+4.5c` 固定外推。
  - **战略决策（与用户对齐）**：全面启动四阶段去规则化路线图，**Phase 1 率先启动 `Micro v7`**：彻底废除 `MoveToBldg` / `MoveToDir` / `MoveToGoal`、`off_b`、天然口吸附、`eval_order`、`claimed_b/e`、拾取箱危险过滤与 `AttackMove` 站桩改写，升级为 **100% 原生原子指令 + 高精度多模态连续坐标头（极坐标 24 向 × 12 档非均匀半径 + 连续亚格残差）+ 真并行多单位协同 + 16 射线地形迷雾 + VO 900% 贴脸尸墙/DS 高噪沙盒**。

---

## 14. Phase 1 零规则精确操作模型（`Micro v8_4 ~ v8_6`）+ Phase 2 放置去规则化（`v26_derule`）跨夜里程碑突破与 2×2 消融验收（`2026-12-28`）

### 14.1 三大纯引擎/一致性根因修复（零策略硬编码）
通过实机帧特征抓包（`VO19` 30 秒实机张量回放）与 C# 指令协议逐行核对，一次性根除阻碍零规则 `Micro v7/v8` 发挥的三大实机-训练失配故障：
1. **`FocusEnemy` 原生协议 `type` 字段错填（`2 -> 1`）**（[live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py) 与 [live_tactical_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_tactical_micro.py)）：
   - `ControlServer` 要求实体锁定指令传 `type=1`（`TargetEntity`），此前误传 `type=2` 导致 `targetEntityId` 被游戏丢弃、全部点杀集火退化为空指令，且 `notify_macro_order` 未清理集火缓存；修复后 `BR17` 当场从 `D10H10` 跃升至 **`D42H11` 超时存活**（8 弩车硬抗 1~8 波尸潮）。
2. **`e_awake` 休眠行尸传感器误报去噪**（[live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py)）：
   - 原阈值把 `13.5~15c` 处的静止游荡行尸误标为 `e_awake=1`，诱发 `VO19/DS22` 开局提前拉怪；收敛为以引擎精确 `targetEntityId > 0` 为主，辅以 `e_spd >= 0.85`、`<=11c / <=7.5c` 内 `>=0.32 c/s` 内向接近与 `<=5.0c` 近身接触。
3. **`CMD_SET_NEAREST` 后处理 `-1e9` 屏蔽灾难根治**（[live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py) + [micro_v7_policy.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_v7_policy.py) + [micro_v7_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_v7_sandbox.py)）：
   - 训练期 `CMD_SET_NEAREST(4)` 与 `CMD_STOP(0)` 同具原地静止语义（`moving=False`），实机却在 `argmax` 前将 `4` 强抹为 `-1e9`，导致 `VO19` D0H0 全员“原地静默”投票被强行改道成 `#2 = AttackMove`，`t=0.12s` 全员外冲至 `11.1c` 拉爆 84 只僵尸；
   - 先解除实机错杀并把冗余优先级切换屏蔽内化进模型图本身（`sf[:, 7]` 图内原生合法掩码），随后在 `micro_v7_sandbox.py` 补上优先级切换指令纪律成本（`-0.035` 无特感/冷却内无效切换、`-0.012` 正常切换），彻底消除 `v8_5` 的 `SetStrongest <-> SetNearest` 每 4 秒乒乓，使 `CMD_STOP(0)` 成为唯一零成本静止动作。

### 14.2 零规则操作模型迭代（`v8_4 -> v8_5 -> v8_6`）与 Phase 2 放置去规则化训练（`v26_derule`）
1. **零规则操作模型 `exp_micro_v8_6`**（[tab_exp_micro_v8_6.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_exp_micro_v8_6.onnx) / 当前 [tab_exp_micro_v8.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_exp_micro_v8.onnx)，`3.259 MB`，`max_err=3.34e-06`，CPU `N=5` 单次 `0.979 ms`）：
   - 从 `v8_4`（`wr=0.800, av=0.24, comp=118.2*`）热启训练 180 updates（含 13 场景：`S11_VO900TightWall`、`S12_Day0CalmOpening` 40% 贴脸尸墙、游侠 `u_cd` 走 A 反近战僵直惩罚与优先级切换纪律），最终达 **`comp=107.7*`**、`wr=0.763`、`farRet=40/40`、`S6_Wave1=1.00`、`S10_LargeSwarm=0.983`、`S1_ClearNoise=0.967`、`S2_Specials=0.90`、`md=3.7c`、`sn=0.4%`（对比 `v8_5` `89.1%` 乒乓清零）；
   - 120 点静默探针：**0 次优先级乒乓**、游侠 **`0/60` 外冲脱逃**、平静位 100% 纯 `Stop`，士兵全半径静默收枪回守 CC。
2. **Phase 2 放置模型去规则化（`prod_vanilla_v26_derule` Stage B）**（[tab_teammate_fused_v26_derule.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v26_derule.onnx)，`4.364 MB`，CPU 融合推理 `2.004 ms`）：
   - 在 [placement_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/placement_sandbox.py) 新增真实物理后果：未开采石矿 3 格采掘走廊（`stone_approach_halo`）被埋惩罚、`B_QUARRY_STONE` / `B_WAREHOUSE` 纳入关键设施失败重罚（`-4.2`）、早期无墙 9 格僵尸热区贴脸偷袭惩罚；并在 [live_placement_controller.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_placement_controller.py) 升级 3 格石矿通道保护（覆盖锯木厂/炮塔）、拆除所有全局 `len(tower_pts)==0` 硬门槛、新增 `TAB_DERULE_PLACEMENT=1` 去规则实机消融开关；
   - 在 `placement_train_patches_b2.npz` 热启自 `v25_3f` Stage B 训练 140 updates（29m24s），203 张未见测试图全线突破：**`mean_return 76.05 -> 85.02* (+8.97)`**、**`exposure 8.96 -> 6.60 (-26.3%)`**、**`stone_burial 17.50 -> 14.77 (-15.6%)`**、**`fail_key_pct 57.0% -> 53.8%`**、**`dual_cov 41.0% -> 42.8%`**、`n_houses 71.9 -> 73.5`。
3. **宏观-实机同步修补**：[surrogate_env.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/surrogate_env.py) 与 [run_live_ai_match.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/run_live_ai_match.py) 同步宽口木墙上限（`storage_cap - 5`）及主区锯木厂上限（`home_saw_lim 2/3/99`，根除 `FA21` 5 座锯木厂盲建）。

### 14.3 五图无头实机里程碑进展与 Phase 2 去规则 2×2 因子对照（`live_run126 ~ 130`）

| 地图（`Pop / Dur=0.8`） | `live_run126` (`v25_3f + v8_4`) | `live_run128` (`v26_derule + v8_6`, 护栏开) | `live_run129` (`v26_derule + v8_6`, **`DERULE=1`**) | `live_run130` (`v25_3f + v8_6`, **`DERULE=1` 对照**) | 关键里程碑与死因归因 |
|---|---|---|---|---|---|
| **`BR 20261217` (`1.0`)** | `D18H20` (`402p`, `32R`, `2` 矿, `2` 营, Wave 2) | **`D40H21` 超时存活** (`CC=5000`, `430p`, **`75R`**, `3` 营, `8` 农, `5` 弩, `2` 矿, `1` 仓, **7 科技至石工坊**) | **`D34H20` 超时存活** (`CC=4984`, `258p`, `12R`, **原生 `2` 矿+`2` 营+`1` 木工坊+`8` 弩**, **16 天零破口**) | **`D37H14` 超时存活** (`CC=5000`, **`564p`**, `46R`, **`0` 单位阵亡**, `13` 弩, `2` 矿, `5` 营, `2` 市场) | 连续 3 局 (`128a/129a/130a`) 稳定硬抗第 1~8 波至 D34~41 超时；`v8_6` 零乒乓且 `130a` 达成 **37.5 天 0 阵亡**；残余中期瓶颈为宏观已研狙击手/木屋/石工坊却 **`0` 狙击手 / `0` 木墙 / `0` 升级民居** |
| **`BR 20261216` (`1.0`)** | `D09H00` (`172p`, `9R`) | `D06H06` (`138p`, `2` 矿, D5H11 外矿失守引爆警报) | **`D10H06`** (`170p`, `14R`, **原生 `1` 木工坊+`1` 营+`1` 矿+`2` 弩**, `0` 破口至 D8H15) | `D06H12` (`164p`, **`0` 木工坊 / `0` 弩 / `0` 科技**) | **Phase 2 去规则直接实证**：关闭 `need_3x3`/`st_halo` 后，旧 `v25_3f` (`130b`) 完全丢掉木工坊卡死 D6；新 **`v26_derule` (`129b`) 原生保留木工坊+兵营+石矿多活 +4 天**（注：`127b` `v8_5` 亦曾硬抗 Wave 1 至 `D13H01`） |
| **`FA 20261221` (`1.0`)** | `D08H12` (`0` 阵亡) | **`D10H17` 历史新高** (`136p`, **`1` 矿+`2` 弩**, **9 天零破口 / 零阵亡**, 3 科技) | `D08H09` (`126p`, `0` 矿, `2` 弩, `0` 破口至 D6H21) | `D09H12` (`152p`, `0` 矿, `4` 弩) | **`FA21` 首次突破两位数天数**；D10 死因为宏观先研狙击手/瞭望塔未研农场致 `F=-9` 且无兵营；去规则对照诚实暴露紧石矿图 `FA21` 仍需加强 `stone_burial` 权重并给 `cond_vec` 补 `has_stone_quarry` 标志后方可永久移除 `st_halo` |
| **`DS 20261222` (`1.0`)** | **`D06H15`** (`106p`, `WoodWk+Quarry+Farm`) | `D02H17` (`66p`, D2H4 跑尸咬外侧帐篷) | `D02H04` (`60p`) | — | 1.3× 高噪沙漠下早期外围帐篷遭跑尸突袭，破防级联后游侠为护房在 `0.4~1.4c` 贴脸 `FocusEnemy` 阵亡 |
| **`VO 20261219` (`1.8`)** | `D02H04` (`60p`) | `D02H07` (`52p`, `55h`, `0` 乒乓) | `D02H03` (`38p`) | — | 900% 四面 605 行尸贴脸开局（`127e` 曾达 `D02H16`, 50h 零破口）；D1H3 北侧贴墙猎屋被咬引发次日级联 |

### 14.4 晨间全量回归门禁与安全核验（`2026-12-28 08:02`）
- **Python 离线全量单测**：`python -m pytest ai_trainer/tests -q` -> **`105/105` 通过**（`0` 失败）；
- **原版机制账本审计**：`python ai_trainer/scripts/audit_vanilla_ledger.py` -> **`golden_max_err=0, table_mismatches=0`**；
- **C# L1 离线单测**：`dotnet test tests/TABCoopMod.Tests/TABCoopMod.Tests.csproj -c Release --nologo` -> **`207/207` 通过**（`0` 失败，0 个 C# 文件改动）；
- **环境卫生与安全**：活跃 `TheyAreBillions` 进程 **`0`**；`D:\TAB_Saves_Backup\live_ai_match_20261216` **`32/32` 完好**；生产默认 ONNX alias（`tab_teammate_fused.onnx` / `tab_teammate_vanilla.onnx` / `tab_placement.onnx`）**未触碰**；未执行 `git push`。

### 14.5 下一步精确推进路线（直指 D20+ 转型与全图破 Wave 1/2）
1. **Phase 2 放置彻底去规则收口（`v26_2_derule`）**：在 `placement_sandbox.py` `cond_vec` 显式加入 `has_stone_quarry` 标志并将 `stone_burial` 权重由 `0.85` 提升至 `2.5`（压过蓝图加分），把 `stone_burial` 从 `14.77` 压到 `< 5.0`、彻底解决 `FA21` 无 `st_halo` 时 `Build_Stone` 失败问题，实现实机永久拆除 `need_3x3` 与 `st_halo`；
2. **Phase 3 宏观中期转型打通（`v26_macro`）**：聚焦 `BR17` D15~D40 实机暴露的“已研 `TechSniper`/`TechWoodHouse`/`TechStoneWorkshop` 却 `0` 狙击手 / `0` 石工坊 / `0` 升级木屋 / `0` 封口木墙”与 `FA21` 先研狙击手未研农场致 `F=-9` 问题，核查宏观-实机动作触发条件与经济/兵种转型奖励，打通 **Wave 1 → 兵营+农场 → 石工坊+木屋+狙击手群 → Wave 2+ 清图通关** 完整原版 800% 运营链路；
3. **DS22 / VO19 开局韧性提升**：针对 `DS22` 与 `VO19 900%` 首日高密贴脸场景，结合 `v26_2_derule` 更严苛的早期热区规避（`exposure 8.96 -> < 3.5`）与 `Micro v8_7` 对多跑尸切房时的提前拦截/防包围风筝进一步压低早期破口概率。
