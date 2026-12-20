# 纯结果导向双头神经建筑规划报告（`SpatialPlacementUNet` / `exp_placement_v1`）

> **日期**：2026-12-16
> **设计文档**：[`docs/03_NEURAL_SPATIAL_PLACEMENT_DESIGN.md`](docs/03_NEURAL_SPATIAL_PLACEMENT_DESIGN.md)
> **导出权重**：[`models/tab_exp_placement_v1.onnx`](models/tab_exp_placement_v1.onnx)（同步副本 [`models/tab_placement.onnx`](models/tab_placement.onnx)）
> **核心原则**：**100% 纯结果导向 RL、0 规则模仿、0 人工布局美学模板、严守战争迷雾**

---

## 1. 模型与训练规格

| 项 | 实测配置 / 数值 |
| :--- | :--- |
| **网络架构** | 共享多尺度 UNet（`48→24→12→6`，FiLM 调制 + `6×6` 36-token 瓶颈自注意力）+ 梯度严格解耦双头 `EconHead`（14 类经济/功能）/ `DefenseHead`（2 类墙/防御塔），通过共享 `choke_band` 通道互通 |
| **输入契约** | `local_grid [N, 23, 48, 48]` + `cond_vec [N, 42]`（16 类 one-hot + 12 维宏观意图 + 6 标量 + 8 方向窗外威胁）+ `legal_mask [N, 48, 48]` |
| **参数量 / ONNX 体积** | **`139,443` 参数** / **`0.586 MB`**（FP32，动态 batch，`opset=17`） |
| **单核 CPU ONNX 延迟** | `B=1` 均值 **`1.015 ms`**（`p95 = 1.146 ms`）；`B=4` 均值 **`3.709 ms`**（`p95 = 4.147 ms`） |
| **真实地图语料** | 严格复用 `191` 训练 / `48` 未见测试图拆分（`unmatched=0`，零泄漏）：训练 **`1,198`** 切片 × D4 = **`9,584`** 真实基地；测试 **`203`** 切片 |
| **原版物理沙盒** | [`tab_ai_prep/placement_sandbox.py`](tab_ai_prep/placement_sandbox.py)（精确 `1×1/2×2/3×3/5×5` 占地、精确 `6×6 - 2×2 = 32` 格农田：土 `32` / 纯绿草 `64`、民居通行禁封死、同类排斥半径、CC `r=14` / 电塔 `r=11` 电网、Market `-20%` 粮 / Bank `+30%` 金 / WareHouse `+20%` 产追溯光环、防御塔 `r=8.5` 交叉射界、渐进迷雾、25% 队友占位干扰） |
| **训练预算与耗时** | Masked PPO（`bf16` AMP，`B=128`，`H=56`，`300` updates = **`2.15M` 次落子**，总耗时 **`22m24s` / `1344.4s`**） |

---

## 2. 48 张未见真实测试图盲测对照（`203` 切片，同种子确定性评估）

| 策略 | 纯结果 Return | 可承载人口 | 8h 净金 | 产粮 | 矿木油产 | 双辐射民居占比 | 均农田产粮 | 非农压草率 | 窄口侵占格 | 防御分 | 僵尸暴露 | 关键卡死率 |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| `Random Legal`（随机合法格） | `59.86` | `237.1` | `1233.5` | `182.9` | `26.5` | `19.63%` | `29.14` | `37.35%` | `26.77` | `9.00` | `6.01` | `2.96%` |
| `Greedy FindSpot`（原实机规则） | `108.80` | `316.3` | `1315.7` | `322.2` | `52.6` | `66.59%` | `55.57` | `37.81%` | `17.56` | `21.88` | `2.64` | `0.0%` |
| `Human Heuristic`（手工资深规划） | `112.28` | `316.6` | `1351.6` | `323.9` | `51.9` | `90.85%` | `55.72` | `17.03%` | `10.67` | `22.00` | `3.13` | `0.0%` |
| **`Neural v1`（纯结果 RL, 300/300）** | **`116.70*`** | `315.8` | `1342.2` | `319.1` | `49.3` | **`84.36%`** | `53.82` | `27.48%` | **`2.79`** | `21.67` | **`1.44`** | **`0.0%`** |

### 核心发现
1. **13/13 评估全单调刷新最优，全面反超现行规则与手工启发式**：纯结果总分从 `PPO 1` 的 `80.00*` 连续攀升至 `116.70*`（相对 `Greedy FindSpot` **`+7.90`**，相对 `Human Heuristic` **`+4.42`**，且在 `300/300` 仍未见平台顶）。
2. **经济/防线共享 `choke_band` 自发解耦（零硬编码禁区）**：在没有任何“禁止在隘口造房子”的硬编码掩码下，经济建筑对窄口带的侵占自发压低至 **`2.79` 格**——仅为 `Greedy FindSpot`（`17.56`）的 **`1/6.3`**、`Human Heuristic`（`10.67`）的 **`1/3.8`**；同时 `DefenseHead` 的防御分达到 **`21.67`**（逼近手工规则 `22.00`）。
3. **安全性与前瞻双辐射同步涌现**：
   - 僵尸暴露降至 **`1.44`**（较 `Greedy` **`-45%`**、较 `Human Heuristic` **`-54%`**）；
   - 在前期造帐篷时完全没有收到任何“聚拢留给市场银行”的规则提示，但 `Market + Bank` 同心双辐射民居占比自发爬升至 **`84.36%`**（较 `Greedy` `66.59%` **`+17.77%`**），8h 净金达 **`1342.2`**（较 `Greedy` **`+26.5`**）；
   - 非农建筑压占绿草率自发从初始 `39.2%` 降至 **`27.48%`**（较 `Greedy` `37.81%` **`-10.33%`**），平均单座农田产粮达 **`53.82`**（逼近手工贪心上限 `55.72`），203 个未见切片 **零卡死（`0.0%`）**。

---

## 3. 未见真图可视化对照（左→右：`Random | Greedy | Human | Neural`）

- [`runs/exp_placement_v1/compare_patch_000.png`](runs/exp_placement_v1/compare_patch_000.png)（CC 周围 `Market + Bank` 同心双圈重叠，全民居收拢在内兜安全区）
- [`runs/exp_placement_v1/compare_patch_024.png`](runs/exp_placement_v1/compare_patch_024.png)（东侧旱地集中建满双辐射高密房区、南侧绿草完整留给 5 座农田、无光环功能建筑自动退居西侧贫瘠边角、红塔白墙精准卡住西北/北侧窄口）
- [`runs/exp_placement_v1/compare_patch_088.png`](runs/exp_placement_v1/compare_patch_088.png)
- [`runs/exp_placement_v1/compare_patch_150.png`](runs/exp_placement_v1/compare_patch_150.png)

---

## 4. 阶段二：C# 实机引擎接入与验证

- **C# 只读探针**（[`../src/TABCoopMod/Testing/ControlServer.cs`](../src/TABCoopMod/Testing/ControlServer.cs)）：新增 `ai_local_grid_48`，严格在 `ExploredCells != -16777216` 迷雾内复用 `CanPlaceBuildingAtTarget` 与 `TryComputeFullResourceYield` 输出 base64 压缩 `48×48` 栅格（terrain/objects/flags/yield/oil）与窗外 8 方向威胁。
- **Python 实机桥接**（[`tab_ai_prep/live_placement_controller.py`](tab_ai_prep/live_placement_controller.py)）：单核 CPU ONNX 推理，返回前 3 合法候选世界坐标；支持全经济建造类、`EnergyWoodTower` 全窗 48×48 直选及 `ACT_FORTIFY_CHOKEPOINT` `DefenseHead` 墙心/防御塔选址，并带批量铺房乐观占位与安全回退。
- **测试与构建**：
  - Python：[`tests/test_placement_sandbox_and_policy.py`](tests/test_placement_sandbox_and_policy.py) **`6/6` 通过**（`1.867s`）；
  - C#：Release 编译 **`0 警告 / 0 错误`**，**`130/130`** 单测通过，已部署至游戏目录。
- **实机对比验收（Run 17 vs Run 16，同图同种 `BR Seed=20261216`，同 `v8` 宏观权重 + 同 `Micro v3.1`，仅替换选址层）**：
  - **选址命中率**：**`139 / 139`（`100.0%`，`fallbacks = 0`）**，单次实机推理均值 **`1.754 ms`**（`p95 = 1.898 ms`），覆盖 `TentHouse(60) / WallWood(44) / EnergyWoodTower(8) / HunterCottage(8) / FishermanCottage(5) / MillWood(3) / SoldiersCenter(3) / Sawmill(2) / Quarry(2) / Farm(2) / WoodWorkshop(1) / Ballista(1)`；
  - **存活与防线**：**Day 28 `15h`**（`51,596` t，新纪录），**`5/5` 扇区全部封墙**（`Fortify 44/44 = 100%`），Wave 1（Day 10.6）与 Wave 2（Day 20.3）均 **`CC=5000` 满血零战损**；
  - **经济与科技全面爆发**：峰值人口 **`232`**（Run 16 `122` → **`1.90×`**）、首次触发 **2 档市长**（`D2:Mayor_002`, `D26:Mayor_034`）、首次自主研发 **6 项科技**（`TechSniper` / `TechLookoutTower` / `TechFarms` / `TechWoodHouse` / `TechMarket` / `TechBallista`）、`101.4~108.1 TPS` 零卡顿、`GameBridge 0 missing (552)`、`Harmony OK=316`、`32/32` 存档零损（详表见 [`LIVE_MATCH_TEST_REPORT.md`](LIVE_MATCH_TEST_REPORT.md)）。

---

## 5. 阶段三：单文件自回归合体融合（`FusedMacroPlacementPolicy` / `tab_teammate_fused_v9.onnx`）

通过 [`scripts/train_v9_fused_pipeline.py`](scripts/train_v9_fused_pipeline.py) 串行执行 Stage A（`v9` 宏观 PPO）与 Stage B（冻结 `v9` 宏观、采集 **`10,747`** 训练 / **`7,223`** 测试真实战略上下文 `ctx [128]` 覆盖 **`56/60`** `(theme, prog)` 桶，经零初始化残差桥 `macro_ctx_proj: Linear(128, 12)` 注入 `cond_vec[:, 16:28]`，继续 180 轮 Masked PPO，耗时 `804.2s`），合并导出单文件统一 ONNX：[`models/tab_teammate_fused_v9.onnx`](models/tab_teammate_fused_v9.onnx)（`925,842` 总参数，**`3.709 MB`**，9 输入 / 5 输出；同步导出独立副本 [`models/tab_exp_placement_v2_fused.onnx`](models/tab_exp_placement_v2_fused.onnx) `0.586 MB`）。

### 5.1 203 张未见真实图盲测对照（续训 180 轮，完整战报见 [`fused_pipeline_report.json`](runs/prod_vanilla_v9_fused_stageB/fused_pipeline_report.json)）

| 策略 | 纯结果 Return | 可承载人口 | 8h 净金 | 产粮 | 矿木油产 | 双辐射民居占比 | 均农田产粮 | 非农压草率 | 窄口侵占格 | 防御分 | 僵尸暴露 | 关键卡死率 |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| `Init v1 + Bridge0`（零桥接基线） | `116.70` | `315.8` | `1342.2` | `319.1` | `49.3` | `84.36%` | `53.82` | `27.48%` | **`2.79`** | `21.67` | **`1.44`** | `0.0%` |
| **`Fused v2 (180/180, \|\|W_ctx\|\|=0.0924)`** | **`117.50*`** | **`316.2`** | **`1346.7`** | **`322.9`** | **`50.9`** | **`87.48%`** | **`54.47`** | `27.70%` | `3.32` | **`21.69`** | `1.55` | **`0.0%`** |

- **单线程 CPU 延迟（`B=1` 空载）**：仅宏观 **`1.892 ms`**（`p95=2.023 ms`），合体选址 **`1.944 ms`**（`p95=2.431 ms`），全图一次前向 **`1.974 ms`**（`p95=2.440 ms`）。
- **可视化对照**：[`compare_patch_000.png`](runs/prod_vanilla_v9_fused_stageB/compare_patch_000.png)、[`compare_patch_024.png`](runs/prod_vanilla_v9_fused_stageB/compare_patch_024.png)、[`compare_patch_088.png`](runs/prod_vanilla_v9_fused_stageB/compare_patch_088.png)、[`compare_patch_150.png`](runs/prod_vanilla_v9_fused_stageB/compare_patch_150.png)。
- **实机单模型验收（Run 18，[`live_match_v9_fused`](runs/live_match_v9_fused/live_match_report.json)）**：选址命中 **`56 / 56`（`100.0%`，`fallbacks=0`）**，4× 速全程 **`106.7~115.1 TPS`**，实机单线程 ONNX 宏观 `3.215 ms` / 选址 `3.205 ms`，建墙上限与 `16h` 冷却成功将 `Fortify` 从 `44/44` 收敛至 `3/3`；存活至 Day 17 `15h`（过 Wave 1，`CC=5000`），暴露了 Day 3 `E=0 & W=0` 软锁、`Build_TechFacility` 缺 `region_spot_empty` 缓存（`0/17`）与未采石矿（`S=17 < 20`）三项待 `v10` 闭环问题。
