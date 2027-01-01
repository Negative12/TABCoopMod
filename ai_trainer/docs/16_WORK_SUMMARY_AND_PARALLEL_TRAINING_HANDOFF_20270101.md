# TABCoopMod AI 队友训练：当前工作总结与并行协作交接文档（2027-01-01）

> **用途**：汇总截至 `2027-01-01` 的纯原版零规则（Pure-Vanilla Zero-Rule）三模型 AI 栈进展、最新实机五图基线（**`live_run197` 均值 `10.54d`，`VO19 900% = 11.71d` 全史新高**）、核心瓶颈归因、刚落地的 **方案 B（`48×48` 精确地形原生联合决策）** 实验框架，以及供协作者直接上手并行训练的环境、门禁与任务分工清单。

---

## 1. 铁律与红线（协作者必读）

1. **零硬编码策略规则、零经验标量帽、零类规则细则奖励**：
   - 实机验证必须开启 `TAB_DERULE_PLACEMENT=1`、`TAB_DERULE_MACRO=1`；
   - 训练必须保持 `zero_blueprint=True`、`bp_shaping_scale=0.0`，只使用**原版真实合法性掩码 + 纯结果奖励（生存/波次/人口/经济结果）**；
   - AI 学不会某个行为时，**优先排查模拟器物理失真或观测盲区**，严禁写 `if day < 10` 规则或步骤级“该造什么就加分”的塑形奖励。
2. **已批准的信息观测边界（训练沙盒与实机 1:1 对齐）**：
   - **规划脑（Macro / 开局预规划 / 方案 B / 后续多方向前线窗）**：允许开局静默读取全图静态地形、资源（草地/森林/水/石/铁/油）、天然隘口拓扑、Boss（巨人/突变体，原版小地图本就可见）、僵尸村与黑雾模糊密度分布（实机由 `export_ai_map_snapshot` 静默导出，不掀玩家屏幕迷雾）；
   - **严格守住的两条线**：① Micro 单位级目标 `enemy_mask` 仅含真实可见单体（严禁隔盲角追隐形怪，可配窄范围模糊 `senseHalo`）；② **严禁提前剧透未播报的未来尸潮来袭方向**；③ **所有建造合法性仍严格要求真实已探索视野 + 真实电网覆盖**。
3. **代码与权重域隔离**：
   - AI 训练迭代仅修改 `ai_trainer/**`，**不改 C#（`src/TABCoopMod/`、`tests/TABCoopMod.Tests/`）**；
   - 严禁覆盖默认在线别名（`tab_teammate_fused.onnx`、`tab_teammate_vanilla.onnx`、`tab_placement.onnx`、`tab_exp_micro_v8.onnx`），每次实验一律使用带版本号的新文件名；
   - Windows 下运行 PowerShell 脚本一律使用 `pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File ...`；
   - 跑实机前必须确认 `D:\TAB_Saves_Backup\live_ai_match_20261216` 备份完整（原版战败会 `File.Delete` 连删存档），并使用 `SilentBackground`（`-HeadlessTurbo -Deterministic`）。

---

## 2. 当前架构全景（两套架构并行演进）

### 2.1 主力线上三模型栈（两段式 Macro × Placement + Micro）
1. **Macro 战略脑（`VanillaCoopGraphPolicy`, `model_gat.py` + `surrogate_env.py`）**：
   - 输入：`90`-dim 全局特征（含新增 `g[88..89]` 电网空间/食物饱和观测，向下兼容 `88`-dim 权重零扩展）、`36×34` 区域图节点、`64×21` 隘口边、`12×32×32` 粗网格 CNN；
   - 输出：`32` 类宏观动作 × `100` 指针目标 + 128 维战略上下文 `ctx`（注入 Placement）。
   - 当前主力权重：`ai_trainer/runs/prod_vanilla_v48g_sharpen_v48elast/tab_teammate_vanilla.pt`（88→90 无损兼容，无特斯拉狂刷，Day 10 节奏最稳）。
2. **Spatial Placement 选址脑（`SpatialPlacementUNet`, `placement_policy.py` + `placement_sandbox.py`）**：
   - 输入：`48×48×31` 逐格特征（纯原版零蓝图 `ch23..27 = 0`，含精确地形/矿产/电网/光环/僵尸热度/控制场/压力场）+ `44`-dim 条件向量 + 精确原版合法性掩码；
   - 输出：`2304` 空间格或 `2305`（含 v51b 层次化 `tile_lse + skip_raw` 尺度不变 SKIP 否决与贝叶斯贪心解码 `greedy_placement_action`）；
   - 当前主力融合 ONNX：**`ai_trainer/models/tab_teammate_fused_v48g_v51b_pure.onnx`**（`4.43 MB`, `2.29ms` CPU，Stage B 全史最高 `ret=70.94*, pop=60.5, dual=47.1%`）。
3. **Tactical Micro 微操脑（`MicroV7PolicyNet`, `micro_v7_policy.py` + `micro_v7_sandbox.py`）**：
   - 输入：`52`-dim（`v10f`）或 `55`-dim（`v11e`/`v11f`，新增 `Lucifer`、`Titan`、`is_veteran`）单体特征 + Top-16 可见敌人 token + Top-8 友军协同 token + Top-16 建筑/防御/资源包 token + 16 射线障碍/迷雾；
   - 输出：原子原生指令（`MoveTo / StopHold / AttackMove / FocusEnemy(0..15) / SetNearest / SetStrongest`）+ 精确偏移坐标 + 边缘急救 `triage_head`。
   - 当前双主力：
     - **全图稳健冠军（含 900% 推荐）**：`ai_trainer/models/tab_exp_micro_v10f_pure.onnx`（`52`-dim，风筝与控噪最稳，`VO19 900% = 11.71d`）；
     - **800% 团战上限冠军**：`ai_trainer/models/tab_exp_micro_v11e_vanilla_pure.onnx`（`55`-dim，`BR17 800% = 19.58d / 49R+4S` 打穿第 1 波，但 `VO19 900%` 贴脸易站桩 `FocusEnemy`）；
     - **正在 Colab 训练的融合升级版**：`Micro v11f`（从 `v10f` `52 -> 55` 热启 + `cmd_kl=0.015` + 盲角遮挡救火 `b_uatk > 0.35 & mE == 0`）。

### 2.2 新增实验路线：方案 B —— `48×48` 精确地形原生联合决策（`NativeEarlyJointUNet`）
- **核心动机**：两段式（Macro 提案 → Placement 落点/否决）在跨建筑边际性价比（如一眼比较 `+18 木伐木场` vs `+8 粮高危猎人屋`）、城建—城防联合拓扑与“否决即退钱改建”上存在结构上限；我们在 `placement_v51b` 上已实测证实固定序列下外挂 `SKIP` 头因“跳过不退钱”难以自发越过 0.5 阈值。
- **代码落地**（`test_native_early.py` `3/3` 通过，纯结果奖励，零硬编码规则）：
  - [native_early_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/native_early_sandbox.py)：Day 0 → Day 16（`192` 步 × `2h`）真实 191 训练图 / 48 测试图 `48×48` 联合沙盒，包含精确原版经济账本、建造队列耗时、8h 结算、市场自动溢出售卖、`BuildingMargin=0/1` 与住宅街道规则、黑雾/贴脸感染爆发、部队清野半径与第 1 波次（Day 10.5~12.0）；
  - [native_early_policy.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/native_early_policy.py)：`411K` 参数单主干共享 FiLM U-Net，单次前向输出 `13` 类空间热图 `[B, 13, 48, 48]` 并回灌 `20` 维动作头，自回归联合梯度 `log P(a, xy) = log P(a) + I(a < 13) log P(xy | a)`，支持 FP32 ONNX 导出（误差 `<1e-3`）；
  - [train_native_early.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/scripts/train_native_early.py)：纯结果 GPU Masked Joint PPO，支持 `--diff-start 0.10 --diff-end 1.00` 原版难度渐变课程（已证实从零仅 40 轮即把 48 张未见真图早期暴毙从 `0.75` 压到 **`0.00`**，低难 `w1=29.4%`）。
- **远期扩展方向（Core-Frontier）**：方案 B 若在前 16 天显著胜过两段式，可直接扩展为 **Day 15+「内区拓扑安全区简化装箱 + 外围多方向 `K×48×48` 滑动原生前线窗 + 全图 `256×256` 四边静态寻路汇流通道（Flow-Field Funnel）」**，以 `1/7 ~ 1/28` 像素算力打通全图 80 天精确决策。

---

## 3. 近期实机五图真零规则演进榜单（`VO19 900%`, `DS22/FA21/BR16/BR17 800%`）

全部实机运行在 `TAB_DERULE_PLACEMENT=1, TAB_DERULE_MACRO=1, -HeadlessTurbo -Deterministic` 下：

| 批次 | 模型组合（Macro × Placement × Micro） | `VO19 900%` | `DS22 800%` | `FA21 800%` | `BR16 800%` | `BR17 800%` | **5 图均值** | 均峰值人口 / 游侠 |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| `live_run191` | `v48g × v47 × v10g` | `2.71d` | `7.96d` | `5.25d` | `5.08d` | `12.88d` | `6.78d` | `136.4 / 12.2R` |
| `live_run193` | `v48g × v48 × v10f` | `1.62d` | `8.67d` | `5.96d` | `6.29d` | `8.42d` | `6.19d` | — |
| `live_run194` | `v48g × v49 × v10f` | `1.54d` | `9.33d` | `7.21d` | `11.75d` | `11.33d` | `8.23d` | — |
| `live_run195` | `v48g × v50b × v10f` | `8.00d` | `9.62d` | `11.62d` | `12.08d` | `9.42d` | `10.15d` | `117.2 / 12.4R` |
| `live_run196` | `v48g × v50b × v11e` | `1.92d` | `6.21d` | `10.00d` | `10.54d` | **`19.58d`** *(49R+4S)* | `9.65d` *(800% 4图 `11.58d`)* | `120.4 / 16.4R` |
| **`live_run197`** | **`v48g × v51b × v10f`** | **`11.71d`** *(27R)* | **`12.17d`** *(1stB 11.25d)* | `5.17d` | **`11.58d`** *(pk 220, 29R)* | **`12.08d`** *(pk 252, 31R)* | **`10.54d` (新高)** | **`150.4 / 21.2R`** |

### 关键实证进展与剩余核心瓶颈
1. **前期暴毙已基本攻克（4/5 图直抵第 1 波）**：`Placement v48 -> v50b -> v51b` 经 EX 块 `clr_scale` 修复与黑雾爆发对齐，实测 `Hunter blackFogZ7` 危险率从 `26.0% -> 10.4% -> 7.2%`、`Tesla blackFogZ7` 从 `17.3% -> 7.1% -> 5.0%`，实机 `VO19 900%` 从 `1.54d` 跃升至 **`11.71d`（`27R+1S`，7.25 天零破口）**，`DS22` 创 **`12.17d`（前 `11.25d` 零破口）**。
2. **当前头号拦路虎已前移至「第 1 波次防守（Day 10.5~12.5）」**：
   - `live_run197` 中 `VO19 / DS22 / BR16 / BR17` 全部在 Day 11.6~12.2 阵亡，共同特征是 **`techs=[]`（0 木工坊 / 0 弩车 / 0 城墙）**，全靠裸游侠正面硬吃第 1 波跑尸；
   - `Macro v48k`（`90-dim` 新增 `g[88..89]` 电网饱和观测）仅训 24 轮（`lr=4.5e-5`），新增两列权重范数仅 `0.019`（前 88 列 `9.04`）尚未推开，需针对性提高新增列学习率或独立线性跳连再训。
3. **Micro 两条腿合一需求**：`v10f` 稳守 `VO19 900%`（`11.71d`），`v11e` 在 `BR17` 打穿第 1 波活到 `19.58d`，但 `v11e` 在 `VO19 D1H08` 贴脸（`d=0.50c`）时输出 `P(FocusEnemy)=0.70~0.91` 未拉扯；此外隔壁 C# 副官会话发现 `b_uatk=1.0 & mE=0` 盲角遮挡 OOD 样本输出 `Stop` —— 这两项已一并合入当前 Colab 在训的 **`Micro v11f`**。

---

## 4. 当前后台在跑任务快照（导出时刻）

1. **本地 RTX 4070 SUPER (`bf16`)**：`exp_native_early_v2_curr`（方案 B 原版难度渐变课程 `0.10 -> 1.00`, `400` 轮），`Upd 40/400` 已实现 48 张未见真图 `outb=0.00`、`d=0.10` `w1=29.4%`、`W8=20.9`，`Upd 80` 已开始探索采石场（`S8=0.2`），正继续爬坡至高难突破第 1 波。
2. **Colab GPU**：`exp_micro_v11f_v10fbase_pure`（55 维 `Micro v11f`，从 `v10f` 热启 + 盲角救火 + `80+80` 轮两阶段），正在运行第 1 阶段。

---

## 5. 协作者快速上手与并行分工指南

### 5.1 环境与必跑门禁（改完任何代码训练前必须先过）
```powershell
# 1. Python 依赖（建议 Python 3.11~3.13 + CUDA PyTorch + onnxruntime + onnx + pillow + pytest）
pip install torch onnxruntime onnx pillow numpy pytest

# 2. L1 离线全套单测 + 原版数值账本 0 误差校验（~3 分钟，必须 100% PASS）
$env:CUDA_VISIBLE_DEVICES=""
python -m pytest ai_trainer/tests/test_placement_sandbox_and_policy.py ai_trainer/tests/test_micro_v7.py ai_trainer/tests/test_spatial_zombie_sim.py ai_trainer/tests/test_training_prep.py ai_trainer/tests/test_native_early.py -q
python ai_trainer/scripts/audit_vanilla_ledger.py
```

### 5.2 推荐 4 条互不冲突的并行训练轨道（直接认领即可，零合并冲突）

| 轨道 | 目标与痛点 | 推荐起步脚本与权重 | 预计耗时（4070S / L4 / A100） | 验收标准 |
|---|---|---|---|---|
| **轨道 1（高优先级）：方案 B 深化 & 四边寻路汇流** | 验证单主干 `48×48` 原生联合决策突破 800%/900% 第 1 波（`Quarry->Barracks->Rangers` 或 `WW->Ballista`），并扩展 `256×256` 四边静态寻路汇流通道（Flow-Field Funnel） | `ai_trainer/scripts/train_native_early.py --diff-start 0.10 --diff-end 1.00 --updates 600`（可调长课程前段占比或增大 `gamma=0.995`） | 4070S ~90m / A100 ~45m | 48 测试图 `d=0.90` `w1 >= 60%`, `surv16 >= 50%`, `pop >= 180`, `outb <= 0.02` |
| **轨道 2（高优先级）：Macro `90-dim` 突破第 1 波科技/电网** | 解决 `v48k` 新增 `g[88..89]` 梯度被前 88 列淹没问题（建议把 `g[88..89]` 走单独高 lr 参数组或残差门控直连 `action_head`），并在零规则下把 Day 10 木工坊+弩车/城墙做出来打破 `12d` 天花板 | `ai_trainer/scripts/train_v9_fused_pipeline.py --skip-placement --no-update-alias --init-macro-ckpt ai_trainer/runs/prod_vanilla_v48g_sharpen_v48elast/tab_teammate_vanilla.pt` | 4070S ~2~3h（40~60 upd） | 探针 `SAT` 状态 `P(Tesla) > 85%`、`UNSAT` 无狂刷、`S1 D10 ww >= 0.70, tur >= 0.70` |
| **轨道 3（中优先级）：Micro `v11f / v12` 900% 拉扯 + 第 1 波风筝** | 结合 `v10f`（`VO19 11.71d` 控噪拉扯）与 `v11e`（`BR17 19.58d` 强团战），提升 `S6_Wave1`（裸游侠风筝第 1 波）与 `S4_GreedyBoom5Flank`（多路防漏） | `ai_trainer/scripts/train_micro_v7.py --init-checkpoint ai_trainer/runs/exp_micro_v10f_sense_pure/tab_micro_v7_best.pt --use-flat-focus --train-triage --cmd-kl-coef 0.015` | L4 ~40m / T4 ~95m（80+80 upd） | 780 场景 `wr >= 0.85`, `S6 >= 0.95`, `S11 >= 0.98`, `S4 >= 0.50`, 实机 `VO19 >= 11d & BR17 >= 15d` |
| **轨道 4（融合与实机回测）**：Stage B 融合 + 五图零规则实机验收 | 将轨道 2/3 新产出模型通过 Stage B 融合为单一 `.onnx`，在真机五图（`VO19/DS22/FA21/BR16/BR17`）跑 `TAB_DERULE_PLACEMENT=1, TAB_DERULE_MACRO=1` 对比 `live_run197 (10.54d)` | `ai_trainer/scripts/run_live_ai_match.ps1`（参考本包内置实机配置，开启 `-HeadlessTurbo -Deterministic`） | ~15 分钟 / 轮（5 图） | 5 图均值突破 **`12.0d+`** 且至少 3/5 图活着打穿第 1 波 |

### 5.3 打包清单说明（Google Drive 并行协作包内含项）
本次上传至 Google Drive 的压缩包已精简剔除 `bin/`、`obj/`、历史过期日志与上百份旧实验中间权重（原 `runs/ + models/` 共 3.1 GB），**完整保留协作训练所需的全部核心资产**：
- 全套最新仓库源码（`src/`、`tests/`、`scripts/`、`docs/`、`ai_trainer/{tab_ai_prep,scripts,tests,docs}`）；
- 完整真实地图训练集与测试集（`ai_trainer/data/` 全部 `.npz` 与 `vanilla_zxrules_full.json`，`28.7 MB`）；
- 当前全部最新主力 `.pt` 训练检查点与 `.onnx` 推理模型：
  - Macro：`prod_vanilla_v48g_sharpen_v48elast/tab_teammate_vanilla.pt`
  - Placement：`prod_placement_v50b_clean_outbreak_pure/best_placement.pt`、`prod_placement_v51b_skip_veto_pure/best_placement.pt`
  - Fused ONNX：`tab_teammate_fused_v48g_v50b_pure.onnx`、`tab_teammate_fused_v48g_v51b_pure.onnx`
  - Micro：`exp_micro_v10f_sense_pure/tab_micro_v7_best.pt`、`exp_micro_v11e_vanilla_pure/tab_micro_v7_best.pt`、`tab_exp_micro_v10f_pure.onnx`、`tab_exp_micro_v11e_vanilla_pure.onnx`
  - Micro 战斗代理模型：`exp_micro_v10c_surrogate_v3/micro_combat_surrogate_v3.pt`
  - Plan B 当前检查点（如有最新 `exp_native_early_v2_curr/best_native_early.pt`）
- `git` 完整提交历史包（`TABCoopMod_git_history.bundle`）或最新工作区提交，方便协作者直接拉起分支并行开发、回合 PR。
