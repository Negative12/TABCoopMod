# `ai_trainer` — 原版联机 AI 队友离线训练引擎、原版数值审计与实机验证工作区

本目录是《They Are Billions》(v1.0.14.29) 原版联机环境（覆盖 6 大生态图 `BR / TM / AL / DS / FA / VO`、单人及 `2P/3P` 协同模式）的 **AI 队友离线数据准备、三模训练（宏观策略 + 空间选址 + 战术微操）与静默后台实机驱动工作区**，架构设计总纲见 [`docs/33_AI_TEAMMATE_ARCHITECTURE_AND_TRAINING_PLAN.md`](../docs/33_AI_TEAMMATE_ARCHITECTURE_AND_TRAINING_PLAN.md)。

> **Git 版本管理边界**：本目录仅提交纯源码、测试、文档与轻量基准 JSON（`models/*.json`）。大数据与二进制产物——包括地图语料与真机规则导出（`ai_trainer/data/`）、训练检查点与实机截图（`ai_trainer/runs/`）以及全部 ONNX/PyTorch 权重（`ai_trainer/models/*.onnx`、`*.pt`）——均已在仓库 [`.gitignore`](../.gitignore) 中屏蔽，不进入 Git 历史。

---

## 1. 当前核心里程碑（2026-12-20）

- **原版数值全量对齐零误差（[`04_VANILLA_LEDGER_AUDIT.md`](docs/04_VANILLA_LEDGER_AUDIT.md)）**：基于 Mod 新增 `ControlServer` 接口 `ai_dump_rules` 提取真机内存表（`67` 实体、`35` 科技、`7` 升级、`6` 主题、`127` 市长）并结合引擎反编译核验，修复全部 12 项与原版偏离的物理/经济/半径设定，达成 `golden_max_err = 0, table_mismatches = 0`。
- **离线单测全绿**：`python -m pytest ai_trainer/tests -q` 共 **`59/59`** 通过（含 `test_v15_exact_vanilla_audit_parity` 原版规则回归门禁）。
- **三类 ONNX 神经网络模型闭环（单核 CPU 实时 `< 2 ms`）**：
  - **宏观 + 空间选址融合**（`prod_vanilla_v15b_exact` → 本地 `models/tab_teammate_fused_v15_exact.onnx`，`3.72 MB`，单核 CPU `1.933 ms`）：在精确原版物理下 48 张未见图 5/5 套件完胜校准前 `v14k2_fm`，精确半径（`CC=11 / Tesla=9 / M·B·W=15`）选址沙盒回报 **`+50.03*`**（超越 `Oracle Expert +3.75`）；
  - **战术微操**（`exp_micro_v2_10` → 本地 `models/tab_exp_micro_v2_10.onnx`，`1.135 MB`，`N=25` `0.556 ms`）：综合分 **`124.7*`**（超规则基线 `105.5` `+19.2`，`S0/S1/S3 = 100.0%`、`S4 = 97.1%`）；
  - **静默实机三图回归（Run 44a–44c，全 `0` 违建、`GameBridge 0 missing (560)`）**：`BR/20261217` 刷新至 **`D39H01`**（较校准前 `+21.7` 天，6 科 + 8 弩车 + `102/102` 选址命中）；默认本地别名 `models/tab_teammate_fused.onnx` 暂保留 `v12_b2_2`（`BR/20261216 D39H21 / 322 人`）。
  - 详细演进与实机战报见 [`docs/05_MICRO_COOPT_AND_LONG_HORIZON_PLAN.md`](docs/05_MICRO_COOPT_AND_LONG_HORIZON_PLAN.md)。

---

## 2. 目录结构

```text
ai_trainer/
  README.md                             本说明文档
  requirements.txt                      本地 / Colab Python 依赖清单
  TRAINING_REPORT.md                    早期 v1~v4 语料、交战校准与协同盲测报告
  PLACEMENT_REPORT.md                   空间选址网络与棋盘蓝图演进报告
  LIVE_MATCH_TEST_REPORT.md             早期实机自动化对局详细记录
  OVERNIGHT_REPORT_20261217.md          v10/v11 夜间长训与实机复盘记录
  docs/
    01_COOP_MARL_AND_HUMAN_SYNERGY_PLAN.md          多智能体协同混训与队友画像规划
    02_SIM_TO_REAL_GAP_AND_MOD_EXPANSION_ROADMAP.md Sim-to-Real 对账与 AiSidecar 路线
    03_NEURAL_SPATIAL_PLACEMENT_DESIGN.md           神经空间选址与全局蓝图设计
    04_VANILLA_LEDGER_AUDIT.md                      原版内存数值与经济账本零误差审计表
    05_MICRO_COOPT_AND_LONG_HORIZON_PLAN.md         微操/宏观/选址融合长程计划与 Run 44 实机记录
    06_PHASE2_EXACT_ENDGAME_AND_PURE_SCORE_PLAN.md  阶段一实机四卡点修复与阶段二终波/纯官方分细化方案
    07_HUMAN_DOCTRINE_TRAPS_OUTPOSTS_AND_WAVE_ALERT_PLAN.md 阶段三人类高玩纪律、真实感染惩罚、诚实波次预警与地刺/哨塔方案
  models/
    benchmark_*.json                    48 张未见实机测试集各版本分层评测 JSON（入库）
    *.onnx / *.pt                       本地二进制模型权重（已 .gitignore，不入库）
  tab_ai_prep/
    map_schema.py                       与 C# 对齐的 .tabmap.bin v1 读写器与 6 大原版主题参数
    vanilla_zxrules.py                  原版 v1.0.14.29 实体/科技/兵种/特感/市长精确常量表
    topology_preprocess.py              EDT 距离变换、区块与真隘口提取及 .npz 打包器
    spatial_preprocess.py               选址/蓝图用高分辨空间特征网格提取
    spatial_zombie_sim.py               带位置个体僵尸、8s 错峰噪音唤醒与焦点击破模拟器
    surrogate_env.py                    4 阶段并行矢量化原版宏观裁决环境（含协防/干扰模式）
    coop_teammate_pool.py               自博弈 + FCP 历史检查点多画像人类队友混训池
    model_gat.py                        B1 轻量异构图注意力宏观策略网与 ONNX 导出器
    oracle_blueprint.py                 全局最优住宅棋盘/双光环商业广场/电网蓝图规划器
    placement_dataset.py / placement_sandbox.py / placement_policy.py
                                        精确原版半径选址沙盒、融合桥接网络与策略训练模块
    micro_sandbox.py / micro_policy.py  个体级战术微操沙盒（风筝/噪音/特感/包抄）与策略网
    live_placement_controller.py        实机融合选址控制器（严格贴合原版建造合法性规则）
    live_tactical_micro.py / live_neural_micro.py
                                        实机多线并行接敌微操与神经微操推理桥接
    coldstart_synthesizer.py / train_pipeline.py
                                        冷启动轨迹合成、Masked PPO、KL 锚定与多阶段训练管线
  scripts/
    export_real_maps.ps1 / batch_export_parallel.ps1  静默批量导出真机随机地图 .tabmap.bin
    prepare_offline_corpus.py           离线生成/打包拓扑语料与烟测 CLI
    build_oracle_blueprints.py          为真机地图预计算全局最优蓝图监督目标
    audit_vanilla_ledger.py             对比真机 vanilla_zxrules_full.json 自动生成审计报告
    train_v9_fused_pipeline.py          Stage A 宏观 + Stage B 选址融合端到端训练与 ONNX 导出
    train_micro_experiment.py           战术微操模型 PPO 训练与多场景基准评估
    train_placement_experiment.py       独立空间选址策略训练与多基线对比
    run_live_ai_match.ps1 / run_live_ai_match.py
                                        静默后台真游戏 ONNX 驱动与自动存档保护/规则导出脚本
    train_and_benchmark_full.py / finetune_v2_strict.py / train_v3_coop.py / run_overnight_v10_v11.ps1 / summarize_overnight_run.py
                                        早期训练、微调与夜间批跑辅助脚本
  notebooks/
    colab_vanilla_coop_train.ipynb      Google Colab 云端 GPU 训练 Notebook
  tests/
    test_training_prep.py               原版规则审计、协议往返、迷雾掩码与宏观训练单测
    test_spatial_zombie_sim.py          个体僵尸、噪音衰减与破墙交火单测
    test_oracle_blueprint.py            全局蓝图双排住宅与广场几何合法性单测
    test_placement_sandbox_and_policy.py 精确原版半径选址沙盒与融合网络单测
    test_micro_sandbox_and_policy.py    微操沙盒、噪音错峰轮询与策略推理单测
    test_live_tactical_micro.py         实机多线微操与指针动作映射单测
```

---

## 3. 快速开始与常用命令

### 3.1 运行全量 Python 离线单测（免开游戏）

```powershell
python -m pytest ai_trainer/tests -q
```

> 若本地尚未生成 `ai_trainer/data/vanilla_zxrules_full.json`，`test_v15_exact_vanilla_audit_parity` 会自动 `skipTest`；可随时运行下方 `3.2` 命令从本机游戏内存一键导出并激活全量零误差比对。

### 3.2 重新导出真机原版规则表并执行审计

先编译并部署 Mod（确保已包含 `ControlServer` 的 `ai_*` 接口）：

```powershell
dotnet build src/TABCoopMod/TABCoopMod.csproj -c Release
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/install_mod.ps1
```

通过静默后台模式一键导出 `ai_trainer/data/vanilla_zxrules_full.json` 并重跑自动化对账：

```powershell
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File ai_trainer/scripts/run_live_ai_match.ps1 -DumpRulesOut ai_trainer/data/vanilla_zxrules_full.json -MaxMinutes 2
python ai_trainer/scripts/audit_vanilla_ledger.py
```

### 3.3 生成离线语料、启动融合训练与静默后台实机验证

```powershell
# 1. 免开游戏生成测试语料并跑端到端烟测
python ai_trainer/scripts/prepare_offline_corpus.py --gen-procedural 48 --smoke-train

# 2. 从真机批量导出真实随机地图语料（导出前脚本会自动备份用户存档）
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File ai_trainer/scripts/export_real_maps.ps1 -Count 240
python ai_trainer/scripts/prepare_offline_corpus.py

# 3. 运行单场静默后台实机验证（无闪烁、无焦点抢占、自动保护 32 份用户存档）
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File ai_trainer/scripts/run_live_ai_match.ps1 `
  -Theme BR -Seed 20261217 -FactorPop 1.0 -FactorDuration 0.8 -SimSpeed 4.0 -MaxMinutes 18.0 -Deterministic `
  -OutDir ai_trainer/runs/live_check `
  -FusedOnnxPath ai_trainer/models/tab_teammate_fused_v15_exact.onnx `
  -MicroOnnxPath ai_trainer/models/tab_exp_micro_v2_10.onnx
```
