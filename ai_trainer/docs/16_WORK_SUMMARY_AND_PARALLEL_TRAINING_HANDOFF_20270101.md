# TABCoopMod AI 队友训练：当前工作总结与并行协作交接文档（2027-01-02 更新）

> **用途**：汇总截至 `2027-01-02` 的纯原版零规则（Pure-Vanilla Zero-Rule）AI 栈进展、最新实机五图突破（**Plan B 原生精确地形联合决策将五图均值从 `10.54d` 暴力拉升至 `15.54d` (+4.66d)，并在 `live_run209` 达成史上首个 5/5 全员双位数零早死大满贯，单项五图天花板已达 `24.58d`：`BR16 35.62d / FA21 27.83d / BR17 27.50d / DS22 19.75d / VO19 12.17d`！**），以及 **Track B `Macro v48m`（`90-dim` + `10× global_skip LR` + Day 16 `midgame_fork`，16 轮完整收敛）** 突破与供协作者直接上手并行训练的环境、门禁与任务分工清单。

---

## 1. 铁律与红线（协作者必读）

1. **零硬编码策略规则、零经验标量帽、零类规则细则奖励**：
   - 实机验证必须开启 `TAB_DERULE_PLACEMENT=1`、`TAB_DERULE_MACRO=1`；
   - 训练必须保持 `zero_blueprint=True`、`bp_shaping_scale=0.0`，只使用**原版真实合法性掩码 + 纯结果奖励（生存/波次/人口/经济结果）**；
   - AI 学不会某个行为时，**优先排查模拟器物理失真、观测盲区或训练采样不均衡**，严禁写 `if day < 10` 规则或步骤级“该造什么就加分”的塑形奖励。
2. **已批准的信息观测边界（训练沙盒与实机 1:1 对齐）**：
   - **规划脑（Macro / 开局预规划 / 方案 B / 后续多方向前线窗）**：允许开局静默读取全图静态地形、资源（草地/森林/水/石/铁/油）、天然隘口与四边静态寻路汇流拓扑（Flow-Field Funnel）、Boss（巨人/突变体，原版小地图本就可见）、僵尸村与黑雾模糊密度分布（实机由 `export_ai_map_snapshot` 静默导出，不掀玩家屏幕迷雾）；
   - **严格守住的三条线**：① Micro 单位级目标 `enemy_mask` 仅含真实可见单体（严禁隔盲角追隐形怪，可配窄范围模糊 `senseHalo`）；② **严禁提前剧透未播报的未来尸潮来袭方向**；③ **所有建造合法性仍严格要求真实已探索视野 + 真实电网覆盖**。
3. **代码与权重域隔离**：
   - AI 训练迭代仅修改 `ai_trainer/**`，**不改 C#（`src/TABCoopMod/`、`tests/TABCoopMod.Tests/`）**；
   - 严禁覆盖默认在线别名（`tab_teammate_fused.onnx`、`tab_teammate_vanilla.onnx`、`tab_placement.onnx`、`tab_exp_micro_v8.onnx`），每次实验一律使用带版本号的新文件名；
   - Windows 下运行 PowerShell 脚本一律使用 `pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File ...`；
   - 跑实机前必须确认 `D:\TAB_Saves_Backup\live_ai_match_20261216` 备份完整（原版战败会 `File.Delete` 连删存档），并使用 `SilentBackground`（`-HeadlessTurbo -Deterministic`）。

---

## 2. 当前架构全景（方案 B Day 0–16 + 两段式 Day 16–80 接力 + 微操）

### 2.1 方案 B（主力前期脑）：`48×48` 精确地形原生联合决策（`NativeEarlyJointUNet` v4/v5）
- **核心突破**：用单一 `416K` 参数共享 FiLM U-Net 直接输出 `20` 类动作 × `48×48` 精确落点，彻底打破两段式在 Day 0–16 “跨建筑性价比比较 / 城建—城防拓扑联合规划 / 0 木工坊 0 弩车死锁”上的结构天花板。
- **核心模块**：
  - [native_early_flow.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/native_early_flow.py)：`256×256` 2× 粗网格保连通静态四边寻路汇流通道 `flow_funnel [4, 48, 48]`（零尸潮剧透，精准标出绕山真隘口）+ 8 扇区外围战略先验 `outer_prior [32]`（Boss / 僵尸村 / 黑雾模糊密度 / 外围地形资源）+ 精确代数 `D4` 等变置换；配套语料 `ai_trainer/data/native_early_v4_{train,test}.npz`（414 训练 / 102 测试 CC 切片）。
  - [native_early_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/native_early_sandbox.py)：`28ch` 网格 / `64d` 经济向量，含全部实机对齐的纯物理修复（精确游侠 `2W` 耗木、仅机动部队清雾、精确单弩车 `bal_centers` 计数、400 HP 真实木墙拖延倍率、脚手架被咬扣除预付金/木/石、Day `14.0–15.0` 未剧透跨方向突袭、训练期 Day 0 拾取木/金/石箱分布与 `--no-inner-tree-aug` 纯数据平衡）。
  - [live_native_early_controller.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_native_early_controller.py)：实机 1:1 桥接（自动识别 `24ch/32d` 与 `28ch/64d` ONNX），接入 C# `ControlServer.cs` 原版 `CanBuildAt` 落点复验（`pick_engine_verified_tile` + `empty_action_cache` + 1-pass 重评），纯 Plan B 阶段实机落点准确率高达 **`99.9%+`**；支持确定性定种温度采样 `--native-early-temp`（实测 `T=0.50` 忠实还原 PPO 混合蓄资源策略，彻底解决平铺 `argmax` 坍缩成无限 `Wait` 的解码失真）。
- **主力 ONNX 资产**：
  - **五图均值总冠军 (`15.54d`) & 5/5 双位数零早死冠军 (`live_run209`)**：`ai_trainer/models/tab_exp_native_early_v4b_truephysics.onnx`（推荐 `T=0.50`）；
  - **双 27.5d+ 爆发力亚军 (`15.38d`, `FA21 27.83d / BR17 27.50d`)**：`ai_trainer/models/tab_exp_native_early_v4b_sharp.onnx`（`T=0.35..0.50`，`12.2` 木屋/图）；
  - **单图 `35.62d` 历史纪录保持者 (`BR16 35.62d`, 7 弩车连穿 4 波)**：`ai_trainer/models/tab_exp_native_early_v5d_s2.onnx`（干净 `v4b` 直迁真实损资 `H=192`）；
  - **VO19 900% `12.00d` 纪录保持者 & 物理最全版**：`ai_trainer/models/tab_exp_native_early_v5e_crate_wall_parity.onnx` / `tab_exp_native_early_v5e_p2_sharp.onnx`（`surv16=81.4..83.3%, w1=83.3..85.3%, outb=0.51`）。

### 2.2 中后期接力脑（Day 16–80）：Macro × Placement 融合网络
1. **Macro 战略脑（`VanillaCoopGraphPolicy`, `model_gat.py` + `surrogate_env.py` + `train_pipeline.py`）**：
   - `90`-dim 全局特征（含 `g[88..89]` 电网空间/食物饱和观测）+ `36×34` 区域图 + `64×21` 隘口边 + `12×32×32` 粗网格 CNN；
   - **最新升级 `Macro v48m`（`--global-skip-lr-mul 10.0` + Day 16 `midgame_fork=0.35`，16 轮 / `1.05M` 步完整完成）**：第 8 轮即实现 `comp 0.2002 → 0.2511 (+25.4%)`、**S2(D50) 胜率 6 倍跃升（`1% → 6%`）**；第 15 轮训练胜率在 `diff=1.0` 冲高至 **`40.52%`**，16 轮终版评估 **`S1 wr=59.02% / S2 wr=4.55% (winners_col=474.0, winners_heavy_aoe=0.25) / d10_col=214.5, d10_g8h=480.0, d10_ww=0.69`**，`g[88..89]` 权重范数 `0.0592`（较 `v48k` 24 轮快 **3.1 倍**）；首次实机接力（`live_run215` / `live_run216`）连续在 `DS22 800%` 打出 **`19.75d` / `19.58d`**、在 `FA21 800%` 打出 **`19.92d` / `19.58d`**，并在 `live_run216` 创下 **`VO19 900% = 12.17d`** 全史新高与 `14.50d` 五图均值！
   - 融合 ONNX：`ai_trainer/models/tab_teammate_fused_v48g_v51b_pure.onnx`（基线）、`ai_trainer/models/tab_teammate_fused_v48m_u8_v51b_pure.onnx`（Upd 8）与终版 **`ai_trainer/models/tab_teammate_fused_v48m_v51b_pure.onnx`**（`4.394 MB`，`2.15ms` CPU）。
2. **Spatial Placement 选址脑（`SpatialPlacementUNet`, `placement_policy.py`）**：
   - `48×48×31` 纯原版零蓝图（`ch23..27=0`）+ 层次化 `2305` 维尺度不变 `SKIP` 否决头（`v51b`，Stage B `ret=70.94*`）。

### 2.3 战术微操脑（`MicroV7PolicyNet`）
- **稳健防早死/5/5 全双位数首选**：`ai_trainer/models/tab_exp_micro_v10f_pure.onnx`（`52`-dim，风筝与控噪最稳，配 Plan B `v4b` 达成项目首个 **5/5 全双位数零早死** `live_run209`）；
- **高上限团战/波次首选**：`ai_trainer/models/tab_exp_micro_v11f_v10fbase_pure.onnx`（`55`-dim，`comp=106.9*`，配 Plan B 创下 **`15.54d`** 五图均值、`BR16 35.62d`、`FA21 27.83d`、`BR17 27.50d`、`DS22 19.75d`、`VO19 12.00d` 等多项纪录，但 900% 首日偶发贴脸 `FocusEnemy` 团灭）。

---

## 3. 五图真零规则实机演进榜单（`VO19 900%`, `DS22/FA21/BR16/BR17 800%`）

全部实机运行在 `TAB_DERULE_PLACEMENT=1, TAB_DERULE_MACRO=1, -HeadlessTurbo -Deterministic` 下：

| 批次 | 架构与模型组合 | `VO19 900%` | `DS22 800%` | `FA21 800%` | `BR16 800%` | `BR17 800%` | **5 图均值** | 关键亮点 |
|---|---|---:|---:|---:|---:|---:|---:|---|
| `live_run197` | 两段式 `v48g × v51b × v10f` | `11.71d` | `12.17d` | `5.17d` | `11.58d` | `12.08d` | `10.54d` | 两段式旧冠军（0 木工坊 / 0 弩车） |
| `live_run198` | 两段式 `v48g × v51b × v11f` | `8.83d` | `11.88d` | `10.12d` | `11.92d` | `11.67d` | `10.88d` | 两段式最高均值（`FA21 +4.95d`） |
| `live_run200` | Plan B `v3b_p1 (24ch) + v11f` | `7.96d` | `12.88d` | `10.46d` | `11.17d` | `19.62d` | `12.42d` | 方案 B 首胜两段式（`+1.54d`） |
| `live_run204` | Plan B `v4b (T=0.65) + v11f` | `10.04d` | `18.83d` | `27.38d` | `5.08d` | `10.08d` | `14.28d` | `DS22 5` 弩车、`FA21 3` 弩车打穿 3 波 |
| **`live_run205`** | **Plan B `v4b (T=0.50) + v11f`** | `11.75d` | `6.33d` | `19.75d` | `20.21d` *(30R)* | `19.67d` | **`15.54d` (均值冠军)** | **4/5 图破双位数/Day 20，`+4.66d` 超越两段式！** |
| `live_run206` | Plan B `v4b_sharp (T=0.35) + v11f` | `11.79d` | `6.67d` | `27.33d` *(6 Bal)* | `11.54d` *(4 Bal)* | `11.96d` *(23R)* | `13.86d` | `VO19 250/0`、`BR16 290/0` 零落点失败 |
| `live_run207` | Plan B `v4b_sharp (T=0.50) + v11f` | `6.83d` | `3.00d` | **`27.83d`** *(6 Bal)* | `11.75d` *(28R)* | **`27.50d`** *(5 Bal)* | `15.38d` | **`FA21` & `BR17` 双双刷新 27.5d+ 纪录！** |
| **`live_run209`** | **Plan B `v4b (T=0.50) + v10f`** | `10.50d` | `12.54d` | `19.50d` | `13.12d` *(34R)* | `10.79d` | **`13.29d` (5/5 大满贯)** | **史上首个 5/5 全员 `>=10.5d` 零早死！落点 99.91%** |
| `live_run211` | Plan B `v5d_s2 (T=0.50) + v11f` | `2.62d` | `6.21d` | `8.04d` | **`35.62d`** *(7 Bal)* | `11.88d` | `12.88d` | **`BR16 35.62d` 全史单图纪录（连穿 4 波，仅 15 堵墙！）** |
| `live_run213` | Plan B `v5e (T=0.50) + v11f` | **`12.00d`** | `4.92d` | `5.71d` | `12.08d` *(33R)* | `11.88d` | `9.32d` | **`VO19 900%` 史上首次摸到整 `12.00d`（`325/0` 零失败）** |
| `live_run214` | Plan B `v4b_sharp (T=0.50) + v10f` | `3.46d` | `11.58d` | `27.42d` | `21.17d` *(5 Bal)* | `4.71d` | `13.67d` | `FA21 27.42d` + `BR16 21.17d` 双前 11.4d 零破口 |
| `live_run215` | Plan B `v4b` → **`Macro v48m_u8`** + `v11f` | `2.67d` | **`19.75d`** *(37R)* | `19.92d` *(4 Bal)* | `11.67d` *(34R)* | `12.71d` | `13.34d` *(800% 4图 `16.01d`)* | **`DS22` 创 `19.75d` 全史新高！`v48m` 交接提效显著** |
| **`live_run216`** | **Plan B `v4b` → `Macro v48m_u8` + `v10f`** | **`12.17d`** | `19.58d` *(5 Bal)* | `19.58d` *(4 Bal)* | `11.75d` *(25R)* | `9.42d` | **`14.50d`** | **`VO19 900%` 刷新 `12.17d` 纪录！全五图均 `>=9.42d` 零早崩** |
| **五图单项天花板** | **Plan B + Macro 接力体系** | **`12.17d`** | **`19.75d`** | **`27.83d`** | **`35.62d`** | **`27.50d`** | **`24.58d`** | **较旧两段式均值 `10.88d` 翻倍以上！** |

---

## 4. 关键科学发现与下一阶段攻坚痛点

1. **Plan B 解码与物理闭环已验证 4 个决定性杠杆**：
   - **随机策略温度解码（`T=0.35..0.50`）**：PPO 优化的 192 步蓄资源策略是混合分布，直接 `argmax` 会退化为死等/刷墙；定种 `T=0.50` 配合 `CanBuildAt` 空间 `argmax` 将 `v4b` 实机均值从 `8.47d` 推升至 **`15.54d`**。
   - **被咬脚手架真实损资**：未扣除预付金木石会导致高塔防下白嫖点黑雾（`outb=4.37` → 实机 `VO19/DS22` 第 2 天暴毙）；修复后 `outb` 暴降 **7–35 倍（`0.12..0.58`）**，并在 `BR16` 砍出 **`35.62d`（仅拍 15 堵墙 + 7 弩车）**。
   - **Day 0 拾取箱 + 稀有无内树图（`3.9%`）**：`BR17/VO19` 开局游侠拾取 `+20W` 使 `W=40` 且 `r<11` 无树；热启权重对 `WoodWorkshop` logit 过深，需从零或高熵重置 `action_head` 配合 `--no-inner-tree-aug 0.30` 才能让模型学会先拉 10W 特斯拉。
   - **Day 0 贴东侧怪墙锯木厂噪音**：`VO19 900%` 若在 Day 0 于东侧怪墙边下锯木厂，持续噪音会拉来 45+ 尸群引发无建筑受损的纯兵团灭（`first_breach=null`）。
2. **中后期破 40 天 → 80 天通关的头号瓶颈**：
   - Plan B 已能稳定交出 Day 16 `5–7` 弩车 + `150–200` 人口要塞（连穿第 1、2、3 甚至第 4 波），但多数无开局石箱图在 Day 16 时仍为 **`0` 采石场 / `0` 兵营 / `4R+1S`**；
   - 第 2 波消耗掉开局 5 兵后，旧 `Macro v48g` 会因缺石/缺兵在 Day 20–35 满 2000 金发呆；新晋 **`Macro v48m`**（`10× global_skip` + Day 16 `midgame_fork`）已将 S2(D50) 胜率提升 **6 倍**，继续放大训练步数并做 Stage B 精调融合即可直接把 `35.62d` 推向 **50–80 天通关**！

---

## 5. 协作者快速上手与并行分工指南

### 5.1 必跑离线门禁（改完任何代码训练前必须 100% PASS）
```powershell
pip install torch onnxruntime onnx pillow numpy pytest
$env:CUDA_VISIBLE_DEVICES=""
python -m pytest ai_trainer/tests -q                     # 130/130 全部通过 (~3.5m)
python ai_trainer/scripts/audit_vanilla_ledger.py        # golden_max_err=0, table_mismatches=0
```

### 5.2 推荐 4 条零冲突并行轨道（2027-01-02 更新）

| 轨道 | 目标与痛点 | 推荐起步命令与权重 | 验收标准 |
|---|---|---|---|
| **轨道 1（最高优先级）：Macro `v48m -> v48n` Day 16–80 突破** | 延续 `Macro v48m`（`10× global_skip` + Day 16 `midgame_fork=0.35`，8 轮即让 S2 胜率 6×、实机 `DS22` 破 `19.75d`）继续训 32–48 轮，打通 `石工坊 → 兵营 → 狙击手 → 铸造厂 → 泰坦/塔纳托斯` 并做 Stage B 融合 | `train_v9_fused_pipeline.py --global-skip-lr-mul 10.0 --midgame-fork-prob 0.35 --midgame-fork-min-hour 384 --init-macro-ckpt ai_trainer/runs/prod_vanilla_v48m_90dim_midgame_pure/tab_teammate_vanilla.pt` | `S2(D50) wr >= 25%`, `FM survival >= 0.50`, 接力 Plan B 实机五图突破 **`20d+` / 单图 50d+** |
| **轨道 2（高优先级）：Plan B `v6`（Day 0 拾取箱 + 联合兵种 + 噪声感知）** | 解决 `Plan B` 两大遗留：① 用从零或重置 `action_head` 训练配合 `--no-inner-tree-aug 0.30 --pickup-stone-prob 0.30` 学会 `BR17` 无内树 `Tesla → Sawmill → WoodWorkshop`；② 在 `native_early_sandbox.py` 加入真实锯木厂噪音牵引物理以保护 `VO19 900%` Day 1；③ 引入低熵蒸馏/模仿学习把 `v5b` 采石爆兵与 `v4b` 弩车融合 | `train_native_early.py --train-npz ai_trainer/data/native_early_v4_train.npz --test-npz ai_trainer/data/native_early_v4_test.npz --use-flow-prior --pickup-stone-prob 0.30 --no-inner-tree-aug 0.30 --batch-size 64 --horizon 192 --gamma 0.996` | `NO_INNER_SAW 40W` 探针 `P(Tesla) > 80%`、`102` 测试图 `surv16 >= 85%`, `S8 >= 3.0`, `R >= 15`, `Bal >= 2.5` |
| **轨道 3（中优先级）：Micro `v12` 消除 `v11f` 900% 首日贴脸阵亡** | 合并 `v10f`（`live_run209` **5/5 全双位数零早死**）与 `v11f`（`15.54d` / `BR16 35.62d` 强波次团战），专门补强 900% `aw>=25, d<1.5c` 时的 `MoveTo` 风筝概率 | `train_micro_v7.py --init-checkpoint ai_trainer/runs/exp_micro_v10f_sense_pure/tab_micro_v7_best.pt --use-flat-focus --train-triage --cmd-kl-coef 0.025` | 900% `VO19` 首日零团灭（5/5 连跑 ≥10d）且 `BR16/FA21/BR17` 稳过第 1~3 波 |
| **轨道 4（远期架构）：Day 15+ Core-Frontier 多方向滑动原生前线窗** | 将已大获成功的方案 B `48×48` 原生联合决策通过 `K×48×48` 滑动前线窗延伸至 Day 16–80 全图扩张 | 基于 `native_early_flow.py` + `live_native_early_controller.py` 扩展多窗路由 | 全程零规则原生精确地形打穿 80 天 |

### 5.3 Google Drive 增量协作包说明（`2027-01-02`）
Google Drive 共享目录中除既有基线包外，已新增增量压缩包 **`TABCoopMod_PlanB_v4b_v5_Macro_v48m_Update_20270102.tar.gz`**，解压覆盖至仓库根目录即可直接复现全部最新结果或接力微调：
- **最新代码与测试**：全部 `2027-01-02` 更新后的 `ai_trainer/tab_ai_prep/`、`ai_trainer/scripts/`、`ai_trainer/tests/test_native_early.py` 与本交接文档；
- **Plan B v4/v5 语料与主力权重**：`ai_trainer/data/native_early_v4_{train,test}.npz`（`1.53 MB`）、`tab_exp_native_early_{v4b_truephysics,v4b_sharp,v5d_s2,v5e_p2_sharp}.onnx` 以及 `exp_native_early_{v4b_truephysics,v5e_p2_sharp}/best_native_early.pt`；
- **Macro v48m 16 轮终版权重**：`tab_teammate_fused_v48m_v51b_pure.onnx`（`4.39 MB`）、`prod_vanilla_v48m_90dim_midgame_pure/{tab_teammate_vanilla.pt,train_summary.json}`。
