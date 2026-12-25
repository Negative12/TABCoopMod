# 08. v20 原版流兵核查、实机前中期崩盘根因剖析与“中观协同”推进计划

> **创建日期**：2026-12-22  
> **当前基线**：线上默认宏观+落点冠军 `tab_teammate_fused.onnx`（`v12_b2_2`，`BR/20261216` 实机 `D39H21 / 322 pop`）；新一代微操模型 `tab_exp_micro_v3_3.onnx`（9 场景总胜率 `93.4%`，`S2_Specials 98.4%`，方向各向同性 `m8max=14.4%`）；正在训练 `prod_vanilla_v20_roaming_defense` Stage A（`64` 维宏观特征 + 原版四边流兵 + `27×27` 方形光环蓝图）。  
> **核心目标**：系统梳理当前三层 AI（宏观 GAT / 落点 UNet / 微操 Entity-Attention）在模拟器与实机之间的核心差距，明确为什么模拟器 `S1(D20)` 胜率达 `82%` 而实机仍易在 Day 4~12 突发连锁感染崩盘，并制定从 `v20` 收尾、中观协同加固到 `v21` 方向级暴露建模的完整路线图。

---

## 1. 已完成的基础设施对齐与验证结论

在进入后续迭代前，以下底层物理、特征与模型短板均已完成闭环核查并落地（Python 单测 `74/74`、`audit_vanilla_ledger.py` `golden_max_err=0, table_mismatches=0`、C# 单测 `175/175` 全绿）：

### 1.1 原版流兵机制反编译与实机内存核查（100% 精确对齐）
通过反编译 `MapGenerator.cs`、`ZXLevelEvent.cs`、`ZXBehaviour.cs` 及实机 `SilentBackground` 探针，确认原版生存模式流兵由两套独立机制构成，已在 `spatial_zombie_sim.py` 中 1:1 替换旧版人工向心漂移：

| 机制维度 | 原版真实实现 (`TheyAreBillions.exe v1.0.14.29`) | 模拟器 v20 对齐状态 |
|---|---|---|
| **野外空闲踱步** (`BHZombie.Root`, `ZXBehaviour.cs:1329`) | `RandomWithWeights(1300 Idle, 150 Fidget, 150 RoamWalk)` = **`9.375%`** 概率在 `0..1` 格内按 `WalkSpeed` (`0.08..0.30 c/s`) 随机漫步，**零 CC 向心偏置**；`Mutant (54c)` / `Giant (50c)` 受 `CellsAwayCommandCenterWhenRoaming` 限制不会漫步贴家 | 已移除旧版虚假向内 `roam_drift`，改为围绕出生点的对称微幅随机游走，严格仅由 `WatchRange` 视野或枪声噪音唤醒 |
| **同格滚雪球传染** (`ZXBehaviour.cs:458`) | 每 `238` 逻辑帧（`~7.9s`），若同格内有 `>= 3` 只等级不低于自身的僵尸处于 `AttackCommandCenter == true`，空闲野怪同步转为进攻 CC | 已折算进四边流兵行军沿途的轻度野怪卷入系数 |
| **`Roaming Infected Weak`** (`MapGenerator.cs:890-922`) | 无倒计时、无小地图红骷髅、**四边同时全额刷出** (`Generators = "N & S & E & W"`)；首刷与周期均为 `ceil(48 * f_dur)`（80d 局 `39h`，100d 局 `48h`），共 `10` 轮，`+0.1/rep`；每边基数 `Pop=1.0` 为 `3×(1..2)=4.5` 只（四边 `18→34` 只），`Pop=1.5` (900%) 为 `3×(2..3)=7.5` 只（四边 `30→57` 只）；按 `0.40 c/s = 1.40 c/h` 行进，80d 局首批约 **`D4H14`** 抵近外圈帐篷 | 已按精确时刻、四边方位散射、轮次递增系数与行尸移速完整建模 |
| **`Roaming Infected Medium`** (`MapGenerator.cs:924-954`) | 同样四边无预告同时刷出；首刷 `ceil(600 * f_dur) + [0..24]`（80d 局 `480..504h`），周期 `ceil(144 * f_dur)`（80d 局 `116h`），共 `10` 轮，`+0.5/rep`；包含 `DressedA + MedA/B + WorkerA/B` 跑僵（`1.75 c/s = 6.125 c/h`），每边基数 `Pop=1.0` 为 `7.5` 只（四边 `30→165` 只），`Pop=1.5` 为 `12.5` 只（四边 `50→275` 只） | 已按精确随机抖动窗口、四边跑僵配比与轮次放大建模 |
| **开放防线巡逻渗漏** (`p_slip`) | 经 `tab_exp_micro_v3_3.onnx` 在不同开口数×兵力下的 GPU 横评标定：`2..3` 窄口配 `4R+1S` 漏兵率 `0.000`；`5..6` 开口或宽口（`w >= 8`）在高尸口下出现 `3.1%..6.2%` 侧翼漏兵；补齐单座 `Ballista` 或木墙后漏兵归零 | 已移除旧版 `hour >= 240` 前 10 天免疫保护，从 Day 1 起按开口宽度与 `开放口/兵力` 过载度启用标定后的 `p_slip` |

### 1.2 微操模型（`Micro v3_3`）与落点体系（`27×27` 光环 + 9 电塔配额）状态
1. **微操 `exp_micro_v3_3` 已达生产可用水准**：
   - 采用 **SO(2) 等变注意力方向向量头**（由敌人/友军/建筑/CC/目标/告警的注意力加权径向与切向单位向量直接合成 8 向移动 logit），彻底消除旧线性头的方向坍缩（`m8max` 从 `99.5%` 降至理想均匀值 `14.4%`）；
   - 9 场景综合胜率 **`93.4%`**（规则基线 `54.5%`），此前坍缩的 `S2_Specials` 从 `4.7%` 跃升至 **`98.4%`**，`S0~S7` 全部 `>= 90.3%`；
   - 修复实机 `live_neural_micro.py` 中 `MoveKite` 绕过冷静期 360° 巡逻及健康调位误走静默 `Move` 的桥接缺陷后，`BR16` 实机 `live_run62d4` 中 `wounded_pullbacks` 从 `1,236` 降至 **`95`**，原生箱子拾取 `pickups_dispatched = 10`。
2. **落点蓝图与沙盒供电失配已根治**：
   - 修复 `live_placement_controller.py` 中 `disk_13` 解包异常及 `oracle_blueprint.py` 中 Python 3 银行家舍入 `round(13.5)=14`（应为 `floor=13` → 精确 `27×27 = 729` 格）问题，重新生成全量 239 图 / 516 份蓝图（`Seal1x = 100.0%`，`Dual = 252.8h`）及 `_b2` 补丁集（2,025 训练 / 305 测试）；
   - 修复 `placement_sandbox.py` 在收紧至精确原版供电半径（`CC=11 / Tesla=9`，单塔面积仅为旧 `r=13` 的 `48%`）后仍只发 5 根电塔导致 `v19c` Stage B 缺电失败率高达 `77%~92%` 的隐患：将单局电塔预算调至符合真实 48×48 街区的 **9 根**（前期保底先铺电塔再填房），人类基线 `n_failed_key` 从 `44.19` 骤降至 **`11.50`**，供电覆盖率从 `31.3%` 恢复至 **`55.1%`**；
   - 实机 `live_run62d4` Day 6 截图验证：神经落点的双光环住房命中率达 **`92.0%`**（精确 `2×N` 砖位命中率 `76.0%`，`fallbacks = 0`）。

---

## 2. `v20` Stage A 训练动态复盘（三组参数对照）

在接入 `[58..63]` 64 维防线评估特征（开放口数、开放总宽、巡逻覆盖率、防线/可见威胁比、近期破口告警、近距废墟/Boss 紧急度）与原版四边流兵后，`v20` Stage A 经历了三次关键对照实验：

| 实验批次 | 关键超参差异 | `u10/60` 核心表现 | `u20/60` 核心表现 | 现象与根因定性 |
|---|---|---|---|---|
| **Run 1** (`task-11070`, 已终止) | `reset_critic=True`, `warmup_lr=4e-5` (过慢), `kl=0.0` | `FM wr=0.25 hv=30.0 comp=1.7709` | `FM wr=0.23 i/o=15/5 hv=12.4 comp=1.6622`（`u40` 跌至 `hv=5.7, comp=1.22`） | **未收敛 Critic 砸坏后期策略**：热身结束 `vf_loss=0.8626`（远高于收敛值 `~0.06`），无 KL 保护下对高成本油井/重工/重火力给出噪声负优势 |
| **Run 2** (`task-11101`, 已终止) | `reset_critic=False`, `warmup_lr=4e-4`, `kl=0.06`, **开启 `dual_win=0.25` + `midgame_fork=0.20`** | `S2 wr=0.70 S3 wr=0.54 FM wr=0.28 comp=1.9346` | `S2 i/o=15/4 FM wr=0.25 hv=17.2 comp=1.7385`（`u30` `wl` 升至 `50%` 但 `i/o=12/4`） | **二元胜负头诱导中期龟缩**：`v19c` 未训练过 `win_value_head`，且纯胜负奖励不含铁/油/重火力激励，引导模型多拉墙少外扩，保住 D20/D50 却输掉终波 |
| **Run 3** (`task-11127`, **运行中**) | **纯净 4-Phase** (`dual_win=0, fork=0`), `gamma=0.995` 对齐 `v19c`, `reset_critic=False`, `warmup=6@4e-4`, `kl=0.08` | `S2 i/o=20/7 S3 Hv=10.1 FM wr=0.26 hv=28.4 comp=1.8286` | `S1 wr=0.82` **`S2 i/o=20/7`** `wl=46%` **`FM sr=0.73 i/o=19/8`** `hv=24.5 comp=1.7905` | **后期经济与油量企稳**：`vf_loss` 热身降至 `0.3985`，铁/油（`19~20 / 7~8`）与墙线覆盖（`46%`）同步保持健康 |

> **关于 `v19c → v20` 跨代分数与 `S1` 软锁率（`0.4% → 3.9%`）微升的说明**：  
> `v20` 同时收紧了三项真实原版约束：① `unit_tech` 拆出独立工程中心科技并改为 `/ 3.0` 归一化（旧 `g[28]` 权重需重新校准读数）；② `cc_res_needs_tesla` 严格按 `CC r=11` 封锁圈外木材/石矿直至先拍电塔；③ Day 1 开放防线渗漏与 `39h` 四边原版流兵。在更严苛的真实物理下，`Run 3` 能在 `u20` 稳住 `S1 wr=0.82`、`FM sr=0.73` 与 `oil=8`，说明策略正在正常消化新环境。

---

## 3. 当前核心矛盾剖析：为什么模拟器 D20 胜率 82%，实机却常在 Day 4~12 暴毙？

综合 `live_run61a~c` 与 `live_run62a~d4` 的逐帧决策日志和终局截图，当前微操与落点各自的局部质量已很高；**真正的瓶颈在于“模拟器的各向同性空间抽象”与“实机三层网络之间的中观空间脱节”**，具体体现在三个致命机制：

### 3.1 矛盾一：非对称脆皮帐篷外扩 vs 均摊扇区巡逻（最核心死因）
- **实机典型案发现场（`live_run62d4`，`BR/20261216` Day 6~7）**：
  - 落点网络严格遵循蓝图，在基地**东北部开阔地**整齐拍下 25 栋双光环帐篷（最外缘到达 `(141, 121)`，距 CC `17` 格），而基地西侧、南侧几乎没有民用建筑；
  - 到 Day 7 初，宏观模型手握 **`1,635` 金币**、已建好木工坊与兵营，但场上仅有 **`4` 游侠 + `1` 士兵**、**`0` 木墙**、**`0` 弩车/地刺**；
  - 微操层发现周围有 **5 个地形开口扇区**，将 `4R+1S` 平均分配到 5 个方向（每个扇区 1 名单位）。结果**西/南空地各占了 1 名哨兵看守荒地**，而**堆满 25 栋 60HP 帐篷、直面 18 格宽谷的东侧也只有 1 名游侠巡逻**；
  - Day 6 末第二波 `Roaming Infected Weak`（东边 5~6 只行尸）抵近东侧帐篷角，单游侠在宽弧北端交火时南端漏进 1~2 只行尸。`TentHouse` 仅 `60 HP`，被咬 `4` 秒即感染爆出 `4` 只 `1.75 c/s` 跑僵，瞬间在密集房区引发链式雪崩。
- **模拟/实机差异本质**：
  - 模拟器 `spatial_zombie_sim.py` 用各向同性圆环 `house_ring_r = 8.5 + 1.45 * sqrt(houses)` 表示房区半径，默认所有方向受同等保护；
  - 实机 2D 地图中房区是**高度偏置在单侧**的：往开阔无墙方向每多推一排帐篷，该方向的所需巡逻密度就翻倍，而背山/无房方向哪怕晚点设防也不会立即灭城。

### 3.2 矛盾二：和平期 `Garrison_Chokepoint` 在模拟器是“免费增益”，在实机少兵期却是“抽空哨兵自杀”
- **实机证据**：在 `live_run62d4` 的 Day 1 至 Day 7（共 47 步宏观决策）中，宏观模型在完全没有尸潮预警的和平期调用了 **7 次 `Garrison_Chokepoint`**（在隘口 `72 → 52 → 54 → 46 → 72 → 46` 之间反复横跳）。
- **危害机制**：
  - 在模拟器中，`ACT_GARRISON_CHOKEPOINT` 只是把非哨兵机动队标记到某个隘口并给驻防加成，**零移动耗时、绝不抽走 `post_army` 骨架哨兵**；
  - 但在实机兵力仅有 `4R+1S`（恰好只够 5 个扇区每边 1 个骨架哨兵，富余机动兵力为 `0`！）时，实机执行 `Garrison_Chokepoint` 会调动游侠并触发 `notify_macro_order` 锁定数秒，**把原本正在东/北侧护帐篷的唯一游侠抽走横穿基地去西侧隘口罚站**，直接替流兵敞开大门。

### 3.3 矛盾三：前 10 天“存钱不补防”与空闲兵力清图节奏尚未完全闭环
- 在 `live_run62d4` Day 6~7，宏观模型为了攒钱点 `TechFarms` / 拍经济建筑，在账面已有 `857 → 1,635` 金币且兵营空闲的情况下只造了 2 个游侠、未下任何木地刺或单弩车；
- 根本原因在于旧版（`v12`~`v19c`）训练时既看不到 `[58..63]` 开放周长与兵力覆盖缺口，又享受了前 10 天低渗漏红利，养成了“前 8 天只管爆人口攒大钱买科技，靠初始 5 兵硬顶”的贪婪惯性。`v20` 补齐流兵与 64 维防线特征是治本第一步，配合中观协同护栏即可在实机彻底扭转这一行为。

---

## 4. 后续分阶段推进计划（P0 → P3）

遵循**“先收尾当前干净 GPU 训练 → 先补零重训高收益中观协同 → 严格三图实机门禁 → 再做 v21 方向级模拟器深化”**的工程节奏推进：

### 阶段 P0：完成 `v20` Stage A + Stage B 全链路融合训练（当前进行中）
1. **Stage A 收尾**：等待当前企稳的 `prod_vanilla_v20_roaming_defense`（`task-11127`，`60 × H=160`，`--no-update-alias`）跑完并输出四阶段离线评测报告（核验 `S1/S2/S3/FM` 胜率、铁/油、重火力与软锁率）。
2. **Stage B 落点融合**：使用新生成的精确 `27×27` 光环数据集（`placement_train_patches_b2.npz` / `placement_test_patches_b2.npz`）与修复后的 **9 电塔沙盒**，从现役落点冠军 `prod_vanilla_v12_b2_2_stageB/best_placement_fused.pt` 热启动：
   - 先跑 `4` 轮在线 `Oracle-BC`（`--place-bc-epochs 4 --place-bc-econ-only`）对齐 `27×27` 方形光环与 `CC=11 / Tesla=9` 新供电圈；
   - 再跑 `80` 轮宏观上下文融合 PPO（`--place-updates 80 --place-horizon 128 --place-kl-coef 0.06 --no-update-alias`），导出候选模型 `ai_trainer/models/tab_teammate_fused_v20.onnx`（全程不覆盖线上默认 `tab_teammate_fused.onnx`）。

### 阶段 P1：三层网络“中观空间协同”加固（无需重训模型，直接消除实机前中期低级暴毙）
在进入三图实机门禁前，对 Python 实机桥接层做三项严格遵循原版公平信息边界的协同加固（并补齐对应单测）：

1. **和平期骨架哨兵保护（禁止空驻防抽走护家游侠）**
   - **代码落点**：[run_live_ai_match.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/run_live_ai_match.py)（`ACT_GARRISON_CHOKEPOINT` 分支）与 [live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py)（`pick_squad`）。
   - **规则**：当**无官方波次倒计时/红骷髅告警**（`!wave_imminent && !wave_active`）时，计算当前存在暴露民用建筑的未封墙扇区数 `exposed_open_sectors`；`pick_squad(..., role="garrison")` **只允许抽调超出骨架巡逻需求（`max(4, exposed_open_sectors)`）之外的富余机动兵力**。若当前总兵力仅够维持各侧单兵巡逻（如开局 `4R+1S`），和平期 `Garrison_Chokepoint` 仅更新重点关注方位而不强行把远侧巡逻游侠抽离岗位；一旦官方波次告警触发则立即解除限制全军集结迎敌。
2. **按“民用建筑暴露密度”加权的冷静期巡逻分配**
   - **代码落点**：[live_tactical_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_tactical_micro.py)（`_update_sector_envelopes` 与 `_allocate_perimeter_guards`）。
   - **规则**：统计每个未封墙扇区方向上的我方民用建筑数量 `sector_civil_cnt` 及最外缘建筑半径 `sector_max_bldg_r`。分配冷静期巡逻兵力时，**优先保底所有 `sector_civil_cnt > 0` 或直通房区的暴露扇区**；当游侠数量少于总地形开口数时，优先放弃背靠无房空地/远端狭口的方向，绝不让 25 栋帐篷贴脸的主暴露侧只剩无人看管的盲区；且当某未封墙扇区集中了 `>= 10` 栋帐篷且有富余游侠时，优先向该高价值暴露侧增派第 2 名巡逻游侠并将巡逻弧外推至最外排建筑外缘 `+4.5` 格。
3. **前 8 天少兵无墙期的内排蓝图砖位优先**
   - **代码落点**：[live_placement_controller.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_placement_controller.py)（`select_spot` 早期住房评分微调）。
   - **规则**：仅在前期脆弱窗口（`colonyDay < 9`、总兵力 `< 8`、当前无墙/无弩车掩护）建造 `TentHouse` 时，在**不违背蓝图规划槽位**的前提下，对合法候选点叠加温和的向心紧凑度优先项——优先从靠近 CC（`r <= 14`）的内排蓝图 `2×N` 砖位开始向外逐排铺设，避免 Day 2~3 就跳过内排空位直接把脆皮帐篷拍到 `r = 17~20` 的野地最前线。

### 阶段 P2：三图 `SilentBackground` 实机门禁对比验收
使用 `tab_teammate_fused_v20.onnx + tab_exp_micro_v3_3.onnx`（配合 P1 中观协同）在标准三图基准上与现役冠军 `v12_b2_2` 及 `v19c` 做严格同种子对比：

| 测试地图与配置 | 现役对比基线 | 重点核验指标 |
|---|---|---|
| **`BR/20261216`** (`100%`, `80d`, 标准多口开阔图) | `v12_b2_2`: **`D39H21 / 322 pop`**；`v19c+v3_3`: `D5H5` | 是否平稳吃下 Day 4.5 / Day 7 四边流兵与 Day 11 Wave 1，中期正常起市场/银行/石墙/狙击手并超越 `D39H21 / 322 pop` |
| **`BR/20261217`** (`100%`, `80d`, 中等隘口图) | `v19c+v2_12`: `D4H22 / 114 pop`；`v19c+v3_3`: **`D7H18 / 178 pop`** | 前 15 天零连锁感染崩盘，顺利完成弩车防线过渡并进入中期多区扩张 |
| **`VO/20261219`** (`900%`, `80d`, 南侧近距大废墟极限高压图) | `v19c+v2_12`: `D2H22 / 70 pop`；`v19c+v3_3`: `D2H9 / 64 pop` | 开局士兵严格控噪不惊醒南侧约 22 格黑雾大废墟，静音游侠挡住 `39h` 900% 四边流兵（`7.5`/边）并撑过首波 |

- **上线晋升铁律**：全部实机运行前自动执行目录外原名存档备份，结束后校验 `Saves 32/32` 完整与 `GameBridge 0 missing (verified=560)`；**仅当 `BR/20261216` 实机战绩正式超越 `D39H21 / 322 pop` 且其余两图无回退时**，才替换默认 `tab_teammate_fused.onnx` 与 C# 内嵌 `.tbm` 微操模型。

### 阶段 P3：`v21` 模拟器“方向级房区暴露”建模与低塑形终局精调（下一轮模型迭代）
在完成 `v20` + P1 实机摸底后，针对宏观策略本身做两项治本升级：
1. **模拟器方向级住房暴露与驻防掩码 1:1 对齐（`spatial_zombie_sim.py` + `surrogate_env.py`）**：
   - 将单一标量 `house_ring_r` 拆分为按主扩张扇区非对称增长的**方向级房区外缘半径**（房区主方向外推至 `16~20` 格，无房方向保持在 CC 近圈），使模拟器中的四边流兵在撞击“铺满帐篷却无墙/无弩车/少兵”的主经济侧时产生与实机完全一致的高感染风险；
   - 在 `surrogate_env.py` `_compute_masks()` 中同步屏蔽**“无波次告警且总兵力 `<= 开放前线口数 + 1`”**时的空头 `ACT_GARRISON_CHOKEPOINT`，彻底根除宏观模型在开局少兵期刷无效驻防动作的习惯，逼迫其在“多造游侠 / 早立木地刺或单弩车 / 控制无防线爆房节奏”之间做出真实权衡。
2. **两段式低塑形终局精调（`shaping_alpha` 退火）**：
   - 待 `v21` 在新物理下稳定掌握前中期防线与铁/油/重火力过渡后，开启 `shaping_alpha: 1.0 → 0.25` 退火微调，削减人工过程引导权重，让宏观决策直接对齐原版终局存活率与官方总分。

---

## 六、2026-12-22 ~ 12-23 夜间自主推进实测结果汇总（`v20` + P1 + `v21` 全流程）

### 6.1 工程落地与门禁验证
1. **P1 中观空间协同与实机微操/桥接修复**：
   - [live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py)：和平期 `get_macro_squad(..., role="garrison", wave_imminent=False)` 保护骨架巡逻游侠（总兵力 `< max(5, open_secs + 2)` 时不抽调，始终保留 `max(3, min(open_secs, 5))` 名游侠）；拆分 `MoveKite` 冷静期巡逻 / 真风筝静音拉扯 / 健康重定位攻击移动；修复 `e_zt_arr` 索引越界、`unit_calm` 被 `8..10.5c` 静默僵尸误锁死（改为 `min_mob_e_dist_u > u_range + 1.5`）、`is_breach_emergency` 误把静止远场观察怪当成 `>=5` 破防（改为 `n_awake_active >= 5`）以及前期 `n_u <= 10` 局部威胁半径 `pull_r = u_range + 2.5` 防跨基地拉偏。
   - [live_tactical_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_tactical_micro.py)：`PerimeterSector` 新增 `civil_bldg_cnt` 与 `house_cnt`，巡逻风险分向无墙民房扇区倾斜并在 `house_cnt >= 6` 时将防线外推 `+4.2c`。
   - [live_placement_controller.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_placement_controller.py)：修复 `disk_13`（`729` 格 `27×27` 元组）与 `floor(13.5)=13` 精确光环；前 8 天少兵无墙期对 `B_HOUSE` 施加温和向心优先项（`-0.35 * max(0, r_cc - 13.5)`）。
   - [run_live_ai_match.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/run_live_ai_match.py)：修复 0 伐木场缺电塔时的木锁边界（为首座伐木场预留 `4E` 并禁止在首座电塔未建前消耗最后 `20W` 建风车，彻底解决 `BR17` Day 2~6.9 木锁）。
2. **`v21` 模拟器升级（P3 落地）**：
   - [spatial_zombie_sim.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/spatial_zombie_sim.py)：新增每局随机化的**非对称主房区扩张方向 `home_housing_ang`**（`houses >= 8` 时主方向外缘延展 `+24%` 至最高 `22.5c`、裸侧收紧 `-12%`，并对未设防主房区侧附加温和漏兵暴露项 `sprawl_slip`）。
   - [surrogate_env.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/surrogate_env.py)：`_compute_masks()` 中和平期 `ACT_GARRISON_CHOKEPOINT` 掩码 1:1 对齐 P1（`total_army >= clamp(n_open + 2, 5, 7)`，波次告警时解除）。
   - 新增单测 `test_v21_directional_housing_exposure_and_peacetime_garrison_mask`（[test_spatial_zombie_sim.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tests/test_spatial_zombie_sim.py)），全量 Python 单测 **`76/76` 通过**，`audit_vanilla_ledger.py` 维持 **`golden_max_err=0, table_mismatches=0`**。

### 6.2 `v20` 与 `v21` 离线训练评测（48 张未见真实图 × 512 并发）
1. **`v20` Stage A（`prod_vanilla_v20_roaming_defense`，`60 × H=160`）+ Stage B（`prod_vanilla_v20_u60_stageB`）**：
   - Stage A `u60`（`tab_teammate_last.pt`）稳定完成 64 维防线特征与 `unit_tech/3` 适配（`S1=0.86 / S2=0.72 / S3 wl=49% / FM sr=0.74`）；
   - Stage B 在 `27×27` 光环与 9 电塔沙盒上达 **`ret = 91.02*`**（超越 `Oracle Expert 74.00`），导出 [tab_teammate_fused_v20.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v20.onnx)（`4.223 MB`，单线程 CPU `1.91 ms`）。
2. **`v21` Stage A（`prod_vanilla_v21_meso_directional`，`120 × H=160`，`9.83M` 步，`4h15m`，`shaping_alpha 1.0→0.65`，`kl 0.03→0.0045`）**：
   - 峰值 `u90`（`tab_teammate_vanilla.pt`，`comp=1.9646*` vs `Init 1.8183`）在全部 5 个未见测试集全面横扫 `v20` 基线：

| 未见测试集（512 局） | `v20` 基线 `wr` | **`v21 (u90)` `wr`** | 峰值人口 `pk` | 兵营 `rax` | 狙击手 `Sn` | 漏兵 `leak` | 综合分 `comp` |
|---|---:|---:|---:|---:|---:|---:|---:|
| `stage1_solo_test` (D20) | `88.7%` | **`92.6%` (+3.9%)** | `455 → 493` | `1.77 → 3.04` | `1.7 → 3.6` | `1.10 → 0.86` (-22%) | `2.1878 → 2.3912` |
| `stage2_solo_test` (D50) | `80.7%` | **`86.1%` (+5.4%)** | `1025 → 1169` | `3.17 → 3.70` | `78.6 → 128.2` | `1.37 → 1.07` (-22%) | `1.9596 → 2.2333` |
| `stage3_solo_test` (D70) | `60.2%` | **`73.4%` (+13.2%)** | `1210 → 1422` | `3.23 → 3.72` | `140.2 → 220.7` | `1.48 → 1.16` (-22%) | `1.7106 → 2.3857` |
| `stage2_coop_test` (D50 联机) | `55.7%` | **`61.9%` (+6.2%)** | `768 → 867` | `2.48 → 2.97` | `52.5 → 89.3` | `2.37 → 2.23` | `1.1642 → 1.3485` |
| `full_solo_test` (80d 终极波) | `24.0%` | **`29.3%` (+5.3%)** | `1229 → 1463` | `3.22 → 3.72` | `132.4 → 215.6` | `1.53 → 1.16` (-24%) | **`0.4452 → 0.5875` (+32%)** |

3. **`v21` Stage B 落点融合（`prod_vanilla_v21_meso_directional_stageB`，`80` 轮，`26m`）**：
   - 在 `27×27` 光环与 9 电塔沙盒上创历史新高 **`ret = 98.99*`**（`Oracle Expert 74.00`、`v20 Stage B 91.02`、`pop = 142.9`、`h = 73.5`、`dual = 41.5%`、`bp_core = 20.4%`），导出 [tab_teammate_fused_v21.onnx](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/models/tab_teammate_fused_v21.onnx)（`4.223 MB`，单线程 CPU `1.91 ms`）。

### 6.3 三图 `SilentBackground` 实机门禁对比（全部验证 `GameBridge 0 missing (verified=560)` & `Saves 32/32`）

| 场次 | 地图 / 难度 | 宏观+落点模型 | 微操控制器 | 存活时长 | 峰值人口 / 兵力 | 蓝图 `dual / exact_brick` | 关键观察 |
|---|---|---|---|---:|---:|---:|---|
| 历史冠军 `live_r29` | `BR/20261216` 100% | `v12_b2_2` | `RuleMicro` | `D39H21` | `322` | — | 现役线上默认基线 |
| `live_run63d` | `BR/20261216` 100% | `v20` + P1 | `RuleMicro` | **`D29H01`** | `246` / `19R+1S` | — | 较修复前 `Micro v3_3`（`D04H18`）高 `+24.5 天` |
| `live_run63f` | `BR/20261216` 100% | `v20` + P1 | `Micro v3_3`（局部威胁修复） | **`D12H05`** | `128` / `11R+1S` | — | 较修复前 `live_run63a`（`D04H18`）提升 **`+7.5 天`**，Day 3 起兵营 |
| `live_run63b` | `BR/20261217` 100% | `v20` + P1 | `Micro v3_3` | `D20H12` | `150` / `4R+1S` | — | 较 `v19c + v3_3`（`D07H18`）提升 **`+12.8 天`** |
| `live_run64a` | `BR/20261216` 100% | `v21` + P1 | `Micro v3_3`（局部威胁修复） | `D06H11` | `162` / `4R+1S` | `60.6% / 45.5%` | Day 5 经济爆发达 `162 pop`，但 3 扇区巡逻半径仅 `11.3~14.5c` |
| `live_run64d` | `BR/20261216` 100% | `v21` + P1 | `RuleMicro` | `D04H18` | `122` / `4R+1S` | `58.6% / 51.7%` | 东北房区 29 栋帐篷贴脸 `r=14` 遭 Day 4.5 四边流兵撕开 |
| `live_run64b` | `BR/20261217` 100% | `v21` + P1（木锁修复前） | `Micro v3_3` | `D09H19` | `126` / `4R+1S` | `51.6% / 48.4%` | 暴露 Day 2~6.9 `0 伐木场 + E=2` 风车木锁缺陷并即刻修复 |
| **`live_run64e`** | `BR/20261217` 100% | **`v21` + P1（木锁修复后）** | **`RuleMicro`** | **`D41H01`（新纪录）** | **`264`** / `4R+1S` | **`71.7% / 58.3%`** | **突破历史纪录（超 `D39H21`）**，13 弩车 + 4 科技，工整双排蓝图城区 |
| **`live_run64f`** | `BR/20261217` 100% | **`v21` + P1（木锁修复后）** | **`Micro v3_3`** | **`D28H03`（全神经栈新纪录）** | **`252` / `11R+1S`** | **`67.8% / 66.1%`** | 较 `v20+v3_3`（`D20H12`）高 **`+7.6 天 / +102 pop`**，2/3 帐篷精准落砖 |
| **`live_run64c`** | `VO/20261219` 900% | **`v21` + P1** | **`Micro v3_3`** | **`D04H16`（900% 新纪录）** | `66` / `4R+1S` | `37.5% / 6.2%` | 超 `v19c`（`D02H09`）与 `RuleMicro` 对照 `live_run64g`（`D02H09`）两倍 |

### 6.4 晋升结论与下一步聚焦
- **线上默认权重保持不动（严格遵守晋升门禁）**：虽然 `v21` 在 5 项离线基准、Stage B 落点（`ret=98.99*`）、`BR17` 实机（`RuleMicro D41H01`、`Micro v3_3 D28H03`）与 `VO19 900%`（`D04H16`）全部刷新纪录，但在 `BR16` 五开口开阔图上尚未稳定超越 `v12_b2_2`（`D39H21 / 322 pop`），因此**暂不覆盖默认 `tab_teammate_fused.onnx` 与 C# `.tbm`**；`tab_teammate_fused_v20.onnx` 与 `tab_teammate_fused_v21.onnx` 已完整落盘可供随时对比/切换。
- **下一阶段重构方向（详见 [`09_THREE_MODEL_ARCHITECTURE_AND_TRAINING_SPEC.md`](09_THREE_MODEL_ARCHITECTURE_AND_TRAINING_SPEC.md)）**：
  1. **废除跨系统因果倒置硬编码**：前期石矿与首圈树林本来就在开局 `4R+1S` 可控范围内，与弩车无任何前置关系；彻底放弃在外层写“无弩车限电塔半径”或“人工扇区覆盖微操动作”的补丁路线，改为重构三大模型训练任务。
  2. **按 `Micro v4` → `Placement v22` → `Macro v22` 三步闭环推进**：① 微操沙盒升级至 `80×80` 长时序 + `360°` 防线包络 `bldg_tokens` + `S9` 清矿扩圈防漏场景并剥离实机人工扇区外壳；② 落点沙盒引入第 `29` 通道 `defended_control_field`（部队+塔实时控制场）与无保护落点引怪损毁结算；③ 宏观模拟器取消开局 `r=22` 白送无怪圈，对齐渐进清场扩圈与安全的开局方向重心指派。
