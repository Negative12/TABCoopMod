# 12. 高难地图个位数天死亡与应急墙超标：全景根因解剖、阶段目标与零规则整改计划

> **编写日期**：2026-12-29  
> **前置依据**：[11_VANILLA_800_900_PLAYBOOK_AND_TRAINING_REPLAN.md](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/docs/11_VANILLA_800_900_PLAYBOOK_AND_TRAINING_REPLAN.md)（原版 800%/900% 运营规范与 KPI 标尺）+ `live_run148 ~ live_run155` 共 40 局无头实机遥测与逐行代码审计。  
> **核心原则**：**拒绝“多活几小时但死在个位数天”的虚高指标，拒绝硬编码策略补丁，以“消除具体死因 + 达成原版运营里程碑 + 应急墙回归正常低频”为唯一验收标准。**

---

## 1. 现状直面：为什么离线创新高，高难实机却仍在个位数天稳定死亡？

对照 [Doc 11 第 2 节 KPI 标尺](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/docs/11_VANILLA_800_900_PLAYBOOK_AND_TRAINING_REPLAN.md)（D10 需 `300+` 人口 / `+400~600G` / `<=1` 弩车且稳过 Wave 1；D20 需 `600+` 人口 / 市场+银行+铁矿+狙击手），客观复盘 `live_run152 ~ 155`（采用离线全纪录组合 `v28_3/v28_4 + v8_19c`）：

| 地图（`FactorDuration=0.8`） | `live_run152~155` 实机表现 | 相对 D10 阶段门禁的真实评价 | 异常指标 |
|---|---|---|---|
| **`VO19` (900%, `Pop=1.8`)** | `D01H18 ~ D02H05`（首破 `D00H20 ~ D01H14`） | **完全未过关**：开局 48h 内稳定暴毙，无任何阶段进展 | **连续 6 轮 100% 死在同一座 `D00H00` 拍下的 `HunterCottage@[136.5, 119.5]`** |
| **`DS22` (800%, `1.3×` 噪)** | `D02H12 ~ D03H18`（首破 `D02H01 ~ D03H00`） | **完全未过关**：D2~D3 稳定团灭，连木工坊/兵营门槛都未摸到 | 单位扎堆致反侧翼 `u=0` 偷家，或士兵外扩至 `15.6c` 阵亡 |
| **`FA21` (800%)** | `D05H04 ~ D10H11`（仅 `run148` 曾偶发 D34） | **未过关**：D5~D10 被外缘建筑拖死，且 `run155` 到 D9 仍仅 5 兵 | **应急墙 `TW=17 / 32 / 33` 严重超标**（正常前 10 天应 `0~2` 次） |
| **`BR16` (800%)** | `run152` 达 `D54H01 ALIVE`，但 `run153/154/155` 仅 `D06H04 ~ D09H23` | **极不稳定**：3/4 局仍死于 D6~D9，且 D54 局仍停在 `206p / 0 狙击` | `run153` 5 兵全聚南口致西口真空；`run155` 7/12 游侠贴脸仍被普通行尸咬穿 |
| **`BR17` (800%)** | `D14H21 ~ D17H10`（人口最高 `282p`） | **仅跨过 Wave 1**：`run154` 走出 `Farms→Ballista→Market`，但未站稳 Wave 2 | `run152/155` D7 连拍双兵营挤占木工坊导致无农场卡食物 |

---

## 2. 逐项代码级根因剖析（精准归责：谁的问题？）

### 根因 A（操作模型 Micro — 头号主因）：全队共享单点全局警报导致“扎堆 + 反侧翼真空”
- **实机铁证**：
  - `BR16_153` `D05H16` 首破防时 **`u<=6.5 = 5/5`**（5 个兵全挤在南口），仅 2 小时后西口 `FishermanCottage@[118.5, 128.5]` 被单只普通行尸咬穿，最近单位在 **`12.59c` 外 (`u=0`)**；
  - `DS22_154` `D02H19` 西北 `TentHouse@[125, 129]` 被咬时 **`u<=6.5 = 0/4`**，全部单位扎堆在 **`13.15c` 外**的西南角；
  - `FA21_155` `D09H06` `WoodWorkshop@[119, 151]` 被咬时 **`u<=6.5 = 0/5`**。
- **代码位置**：[micro_v7_sandbox.py:1075](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_v7_sandbox.py#L1075) 与 [live_neural_micro.py:4262](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py#L4262)。
  - 两处均计算 **单一全局最高威胁点** `alert_pos = b_pos[argmax(b_threat)]` 并原样广播给所有单位的 `sf[:, 37:40]`。只要任意一个方向出现警报，所有空闲单位的观测指向**同一个坐标**，必然把全队吸成一团、留出 180°~270° 无兵空档。

### 根因 B（操作模型 Micro — 致命硬伤）：贴脸有兵却大步 `MoveTo 10~13c` 弃防逃跑 / 呆立
- **实机铁证**：
  - `VO19_152` `D01H12` `HunterCottage@[136.5, 119.5]` 被普通行尸咬时，最近游侠在 `1.57c` 处执行 **`StopHold`**；
  - `VO19_153`（`3/5` 兵在侧）、`VO19_155`（`4/5` 兵在侧）：最近游侠仅 **`0.71~1.12c`**，却直接执行 **`MoveTo [145.1, 127.4]`（朝东侧尸海一步跑出 10 格！）**；
  - `FA21_154` `D05H04`：`4/5` 兵在侧，最近游侠 `0.73c`，直接执行 **`MoveTo [115.4, 158.2]`（往正南尸海冲 13 格！）**；
  - `BR16_155` `D09H04`：**`7/12` 游侠都在 `6.5c` 内**，最近游侠 `0.71c` 仍执行 `MoveTo [124.8, 122.5]` 撤离 10 格，让普通行尸咬爆建筑引发 45+ 僵尸雪崩（所有死亡局首死兵瞬间均记录到 `aw_slp = [45.0, 52.5]`）。
- **代码与训练根因**：
  1. `v8_19 / v8_19c` 冻结了 `v8_8` 的主干和 `MoveTo` 坐标头，导致 **`v8_8` 的“受压即抽大半径 `rad12` 桶一口气跑 10~13 格”缺陷原样保留**；
  2. [micro_v7_sandbox.py:2165](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_v7_sandbox.py#L2165) 的 `ranger_melee_freeze` 只罚“近身站着不动”，却**从未惩罚“在建筑受威胁时大步逃离射程（`> 6.5c`）或朝外围沉睡尸海撤退”**，导致游侠宁可一口气跑 10 格放弃建筑/撞进尸墙，也不做 `1.5~3.0c` 的侧向/内收微步走 A。

### 根因 C（应急分诊头 `triage_head` + 实机桥接 — 应急墙超标 `TW=32/33` 的首要原因）
正常前 10 天绝大多数零星僵尸都应由巡逻单位直接拦杀，真正需要拍应急墙的场景极少（`<= 0~2 次/10天`）。当前 `TW=17 / 32 / 33` 暴涨源于 **4 项设计缺陷叠加**：
1. **缺少两个最核心的物理判据**：[micro_v7_policy.py:546-556](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_v7_policy.py#L546-L556) 与 [micro_v7_sandbox.py:1314-1343](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_v7_sandbox.py#L1314-L1343) 中 `triage_ctx`（5 维）**既看不到“该建筑威胁侧是否已有木墙”，也看不到“最近可用单位抵达射程的时间 vs 僵尸触达建筑的时间（`intercept_eta_margin`）”**，模型根本无从区分“游侠 1 秒就能射死”与“游侠 8 秒赶不到”。
2. **40:1 失衡的“廉价保险”奖励**：[micro_v7_sandbox.py:1463](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_v7_sandbox.py#L1463) 拍一面墙只扣 `-0.30`，而失守扣 `-8.0 ~ -13.0`。沙盒 30 秒短局均值已达 `tw=0.63/局`，换算 10 天实机必然刷爆 20~33 次。
3. **触发窗口过宽（`10.5c`）且冷却过短（6 秒）**：僵尸离建筑还有 10 格、且正在被游侠射击时就解锁拍墙；且实机 [live_neural_micro.py:4531-4577](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py#L4531-L4577) 每隔 6 游戏秒（`0.4` 游戏小时）就可对同一建筑反复派发，**不检查前方是否已有墙，也不区分派发失败与真实建墙成功**。
4. **外摆建筑常驻触发圈**：`FA21` 上 Placement 把 `HunterCottage / WoodWorkshop` 放到 `15~16c` 贴近尸群，使其整局泡在 `8~10.5c` 警戒圈内，直接放大了 `triage_head` 的误触频次。

### 根因 D（放置模型 Placement + 实机传感器失真 — `VO19` 连续 6 轮同点暴毙的元凶）
- **实机铁证**：`VO19` 连续 6 轮（`run148/149/150/152/153/155`）全部在 `D00H00` 就把第一座 `HunterCottage` 拍在 **`[136.5, 119.5]`（CC 东北 `10.6c` 紧贴 900% 尸墙）**，随后 100% 在此点首次破防；`FA21` 把 `WoodWorkshop` 拍到 `15.6~16.3c`、`HunterCottage` 拍到 `16.4c`；`BR16_155` 把 `HunterCottage` 拍到 `16.1c`。
- **两处直接代码根因**：
  1. **实机 `ch28 (defended_control_field)` 传感器造假**：[live_placement_controller.py:647](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_placement_controller.py#L647) 写死 `np.clip((12.5 - d_cc_u0) / 2.5, 0.0, 1.0)`，向神经网络谎报“CC 周围 `12.5c` 整圈全由部队控制（`r=10.6c` 处高达 `0.76` 控制度！）”——而原版 CC **没有任何武器**！在 `VO19` `D00H00` 全部 5 个兵都在 CC 南侧时，模型被骗以为东北 `10.6c` 尸墙脚下高度安全！
  2. **沙盒奖励遗漏非民居建筑**：[placement_sandbox.py:1456](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/placement_sandbox.py#L1456) 的 `is_fragile` 漏掉了 `B_HUNTER / B_FISHER`，且 `bitten_unguarded`（line 1389）对非民居仅罚 `-3.0`（民居 `-5.2`），而猎人小屋贪外围高产草地有 `+1.76` 正奖；同时 `placement_sandbox.py:1151` 对高危图（`tg_v=1`）默认给出 `base_r = 10.6c` 假想控制圈，导致 Placement UNet 在无兵侧照样敢往 `10.6~16c` 尸群边拍猎人小屋和木工坊。

### 根因 E（决策模型 Macro — 中期转型瓶颈与 KL 衰减过低）
- `FA21_155` 扩到 `16~23c` 半径、到 Day 9 仍 `0` 兵营只靠 5 初始兵；`BR17` D7 偶发双兵营挤占 `WoodWorkshop`；`BR16 D54` 未开铁矿转狙击；
- 代码根因：[train_pipeline.py:855](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/train_pipeline.py#L855) 的 `cur_kl = macro_kl_coef * (0.15 + 0.85 * (1 - frac))` 在后期把 KL 锚定衰减 `6.7×`（`0.04 → 0.006`），导致 `v28_4` 在 `upd 16..18` 突然崩掉 `rax`，阻碍更长轮次冲刺 `Bank + 狙击手`。

---

## 3. 阶段目标与硬性验收门禁（以“死因消除 + 真实阶段跃迁”为准）

不再以“多活 5 小时”作为成功标准，以下 **3 级门禁逐级过关**：

| 阶段 | 必须消除的核心死因 | 五图实机硬性过关标准（`TAB_DERULE_PLACEMENT=1`, `Dur=0.8`） | 应急墙与操作健康指标 |
|---|---|---|---|
| **Milestone 1：彻底消灭个位数天开局暴毙**（当前最高优先级） | ① `VO19` 不再 `D00H00` 贴东北尸墙拍猎人小屋；② 贴脸有兵不再 `MoveTo 10c` 逃离防线；③ 多口巡逻不再全队扎堆留 `u=0` 真空；④ `DS22` 士兵严守安全区 | **`VO19 900%` 突破 `D04+`（首破 `>= D03`）**；**`DS22 800%` 突破 `D07+`（首破 `>= D05`, `0` 畸变体）**；**`FA21 / BR16 / BR17` 全部稳过 Wave 1（`>= D12+`）** | 10 天内应急墙 **`TW <= 3` 次/局**（非危机局 `0~1` 次），**`0` 误拆（`TD=0`）**，高难首破防时“贴脸有兵但 `MoveTo > 6c` 逃跑”事件归零 |
| **Milestone 2：达标 Doc 11 D10 → D20 真实运营** | 消除“0 兵营扩超大防线”“D7 双兵营挤占木工坊”“D40 仍无银行/狙击手”的龟缩态 | `BR16 / BR17 / FA21` 稳定达成：**D10 `220~350p` / `<= 1` 弩车 / 木工坊+农场+采石场**；**D20 `500~700p` / `+900~1200G` / 市场+银行+铁矿+首批 `10+` 狙击手** | `VO19 / DS22` 突破 Wave 1（`D11+`）进入真实运营期 |
| **Milestone 3：五图 800%/900% 通关冲刺与联机回归** | 解决中后期清图、终局防线与 2P 联机回归 | `BR16 / BR17 / FA21` 推进至 **D30 (`30+` 狙击清图) → D45 (铸造厂+油井+AOE) → D80 胜利**；`VO19 / DS22` 推进至 `D20+` | Python + C# 全单测 100% 绿灯，零硬编码规则回归 |

---

## 4. 零规则整改执行计划（按根因优先级三线推进）

### 第一阶段（立即执行）：Micro 去扎堆 + 防弃防乱跑 + 应急墙 ETA 重做 → 训练 `exp_micro_v8_20`
1. **逐单位去冲突警报（Zero-Rule 观测对齐）**（[micro_v7_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_v7_sandbox.py) + [live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py) 1:1）：
   - 取消全队共享单点 `alert_pos`，改为对每个单位 `i` 按**其他更近/已驻守友军数量**折减各建筑威胁：`eff_b_threat[i, b] = b_threat[b] / (1.0 + 1.15 * closer_or_guarding_allies[i, b])`，再取该单位专属 `argmax` 填入 `sf[i, 37:40]`（保持 `self_feat = 52` 维零兼容成本）；
   - 效果：双线同时来怪时，近侧单位自动锁定近口、远侧单位自动锁定另一侧无人防口；单只普通行尸不再把全队 5 人吸成一团。
2. **根治贴脸 `MoveTo 10~13c` 弃防逃跑 & 解冻全网联合微调**：
   - 沙盒新增两项纯物理后果惩罚：① **弃防长跳罚分**：当建筑 `<= 5.5c` 有苏醒怪且单位已在 `6.5c` 防守圈内且血量健康（`> 35%`）时，若发出大步 `MoveTo` 逃离建筑至 `> 7.0c` 或向更远外围尸海撤退（`d_cc_post > d_cc_pre + 1.0`），扣 `-0.14/步`（鼓励 `1.5~3.5c` 侧向/内收走 A 留在射程内拦截）；② **强化 `S11_VO900TightWall`（含 `r=10.5c` 贴脸外缘建筑场景）与 `S12_Day0CalmOpening` 巡逻覆盖**；
   - 训练 **`exp_micro_v8_20`** 时**不再冻结主干与 `MoveTo` 坐标头**，热启自 `v8_19c` 并配合低学习率 + KL 锚定联合微调全网（主干 + `MoveTo/FocusEnemy` + `triage_head`），彻底拔除 `v8_8` 遗留的大步逃跑习惯。
3. **重做应急分诊头 `triage_head`（`TRIAGE_CTX_DIM: 5 → 7`，向后兼容零扩展）**（[micro_v7_policy.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_v7_policy.py)、[micro_v7_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/micro_v7_sandbox.py)、[live_neural_micro.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_neural_micro.py)）：
   - 新增 2 维纯物理特征：
     - `ctx[5] = has_wall_3_5c`（建筑 `3.5c` 内是否已有己方墙体，避免重复叠加拍墙）；
     - `ctx[6] = intercept_eta_margin = clip((zombie_eta_to_bldg - min_defender_eta_to_range) / 5.0, -1.5, 1.5)`（正值表示友军完全来得及射杀，负值表示友军真赶不到！）；
   - 1:1 收紧合法性与防刷屏约束：触发窗口 `10.5c → 8.0c`（或 `b_uatk > 0.05`）、已有墙（`3.2c` 内）直接屏蔽重复拍墙、单建筑冷却 `6s (24步) → 15s (60步)`、实机分离统计 `TriageWall` 与失败重试；
   - 重平衡沙盒奖惩：基础墙成本 `-0.30 → -1.10`，若在 **`intercept_eta_margin >= 0.25`**（单位来得及拦截）或 `S13 Mode 0` 滥拍应急墙额外重罚 **`-1.80`**，迫使模型把应急墙严格收敛到“真来不及回防时的少数关键时刻”（目标沙盒 `tw <= 0.12/局`，实机 10 天 `TW <= 0~3` 次）。

### 第二阶段（并行实施）：Placement 传感器去假 + 非民居安全对齐 → 训练 `v28_5_safeplace`
1. **消除实机 `ch28` 假防区谎报**（[live_placement_controller.py:647](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/live_placement_controller.py#L647)）：
   - 将 CC 无兵保底控制半径从虚假的 `12.5c` 收回至真实建筑核心 **`6.0c`**，让 `ch28 (defended_control_field)` 100% 诚实反映**真实部队与防御塔覆盖**。在 `VO19` `D00H00` 部队尚未北上清理前，东北 `10.6c` 尸墙脚下的 `ch28` 自然归零，不再骗神经网络去送人头。
2. **补齐沙盒非民居防裸拍惩罚**（[placement_sandbox.py](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/placement_sandbox.py)）：
   - 将 `B_HUNTER / B_FISHER` 纳入 `is_fragile` 同等暴露风险惩罚，并在开局无墙期（`step < 28`）将 `B_HUNTER / B_WORKSHOP / B_MILL / B_SAWMILL` 的无兵贴怪咬穿惩罚对齐民居（`-5.2`）；
   - 将高危紧凑图（`threat_tightness = 1`, `DS/VO 900%`）的无聚焦侧默认控制半径从 `10.6c` 压实至 `8.0c`（热翼 `5.5c`），与真实 900% 开局空间 1:1 对齐；
   - 在 `b2` 蓝图数据上对 `v28_4 upd 6` 做 KL 锚定 Stage B 微调导出 `tab_teammate_fused_v28_5_safe.onnx`（不覆写默认生产别名）。

### 第三阶段（随后推进）：Macro KL 下限修复与 D10→D20 经济转换冲刺 → `v28_5_macro`
1. 在 [train_pipeline.py:855](file:///d:/ClaudeCodeProject/TABCoopMod/ai_trainer/tab_ai_prep/train_pipeline.py#L855) 将 `kl_anchor_after_wakeup` 模式的 `cur_kl` 下限从 `0.15×` 抬高至 **`0.55×`**（`0.04 → 0.022`），根除 `upd 16..18` 后半程失锚回落；
2. 结合 Milestone 1 实机验收后的真实存活深度，把训练重心彻底压向 `D10 1 Rax → WoodWorkshop → TechFarms → Quarry/Iron → D20 Market+Bank+Sniper` 完整经济链。

---

## 5. 执行追踪记录（实时更新）

- **2026-12-29 09:15**：完成根因代码审计与本文档落盘，启动第一/二/三阶段改造与三路并行训练（本地 RTX 4070 SUPER + Colab T4 + 本地 CPU）。
- **2026-12-29 10:11**：
  - **Placement `prod_vanilla_v28_5_safeplace_kl`（Colab T4, 60 upds）**：最终 **`ret = 76.86* (+3.95)`**，暴露度 **`exp: 6.88 → 6.25` (-9.2%)**，埋石 **`stBur: 6.62 → 5.23` (-21%)**；实机 `VO19` 验证已消除持续 6 轮的东北 `[136.5, 119.5]` 猎人小屋首破点。
  - **Micro `exp_micro_v8_20`（本地 RTX 4070 SUPER, 90 upds）**：沙盒创纪录 `comp=135.0* / tw=0.20 / md=2.7c`，但 `live_run156` 1:1 对照发现无 KL 锚定时 `AttackMove` 暴涨（`187 → 299`）导致 `S0_Perimeter` 从 `88.3% → 80.0%`、实机 `FA21/BR16/BR17` 回退 3~5 天；随即改为 **6 类语义指令前向 KL 锚定 `--cmd-kl-coef 0.06` + 校准 7 维 ETA 分诊代价（`-0.55` vs `-2.80`）**，在 Colab T4 启动 **`exp_micro_v8_21_kl_deconflict`**（`upd 15/75` 即达 **`S13_EdgeTriage = 86.7%`** 历史新高、`S11_VO900 = 96.7%`、`S12_Day0 = 90.0%`）。
- **2026-12-29 10:48（重大引擎级测试台 Bug 定位与根治 — 根因 F）**：
  - 通过逐 2 秒 X 光遥测（`xray_vo19.jsonl` / `xray_ds22.jsonl`）与 `TheyAreBillions.exe` / `DXVision.dll` 反编译，定位到此前数百局 `-HeadlessTurbo` 自动化实机中隐藏的**致命引擎测试台 Bug**：
    1. 在 [SilentBackgroundPatches.cs](file:///d:/ClaudeCodeProject/TABCoopMod/src/TABCoopMod/Testing/SilentBackgroundPatches.cs) 的 `ShouldSkipHeadlessSceneDraw` 中，`-HeadlessTurbo` 跳过了 `DXScene.RenderObject(RootObject)`；
    2. 当人口首次达到 `30`（约 `D00H18~22`）弹出 1 级市长窗口并由 AI 选中调用 `CloseZXWindow` 时，原版 `ZXWindow.Close()` 依赖 `DXAnimation` 的 `150ms` 淡出动画（在 `RenderObject` 中推进）结束后才调用 `DXModalScreen.RemoveModal(this)`；
    3. 因 `RenderObject` 被跳过，该淡出动画**永不完成**，`DXModalScreen.IsInModal` 在 **Day 0 Hour 20 之后整局永久卡死在 `true`**！
    4. 原版 `ZXSystemGameLevel.OnStartUpdate()` 第一行即为 `if (DXModalScreen.IsInModal) return;`，导致 **Day 0 选完首个市长后，全图噪音衰减 `LayerActivity[x, y] >>= 1` 永久停摆（每支游侠箭矢噪音无限叠加不衰减，在 `DS22` 形成持续 105 秒的 `32` 噪音灯塔拉来 794 僵尸、在 `VO19` 拉来 672 僵尸），且 200/600/1200 人口市长 100% 永不弹出**（复核 `live_run150~157` 全部 8 局 200+ 人口对局，8/8 均只选了 `D0:Mayor_021`）。
  - **已根治**：在 [SilentBackgroundPatches.cs](file:///d:/ClaudeCodeProject/TABCoopMod/src/TABCoopMod/Testing/SilentBackgroundPatches.cs) `ShouldSkipHeadlessSceneDraw` 新增 `if (DXVision.GUI.DXModalScreen.IsInModal) return false;`，确保任意模态弹窗打开/淡出期间（仅 `~150ms`）正常推进 `RenderObject` 并彻底退出模态；`dotnet test` **`207/207` 全绿**并已部署，正在运行 **`live_run158_modalfix_v285safe_v819c`** 五图真实噪音衰减复测！
