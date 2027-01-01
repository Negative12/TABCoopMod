# 14 — 全栈实机桥接与三套训练沙盒独立审计报告及彻底重构方案

> **审计日期**: 2026-12-30  
> **审计方式**: 两名独立只读子代理分别对 **实机执行栈（C# + Python Bridge）** 与 **三套 RL 训练沙盒（Macro / Placement / Micro）** 逐行代码审查，全部结论均核验至精确 `file:line`。  
> **核心原则**: 零硬编码运行期限制、零类规则步骤级奖励塑形，只保留原版引擎合法性与真实物理结果。

---

## 一、实机执行栈（Live Bridge）关键问题清单

> 审查范围：`run_live_ai_match.py`、`live_placement_controller.py`、`live_neural_micro.py`、`live_tactical_micro.py`、`ControlServer.cs`、`NetCommand.cs`、`GameBridge.03_CommandsAndAsyncPatching.cs`。

### P0 — 导致 `<200` 人口 / `2000` 金爆仓 / `Exp=2%~3%` / `ok=0` 死循环的致命硬伤

| 编号 | 精确位置 | 问题与机制 | 类型 |
|---|---|---|---|
| **L-P0-1** | `run_live_ai_match.py:697, 1138-1180, 1548-1557, 2285, 2806, 4128-4141` | **5 重主城扩张死锁（逃逸去规则开关）**：`Expand_Housing` 限于 `max_r=24`（`L2285` 拦截 `max_req_r<=24` 与 `tot_u_p<8` 回退），满后写 **24h 冷却**；`home_reg` 造 2 座电塔即达 `reg_cov=1.0 >= tesla_cap_live(0.95)` 永久锁死电塔，且 `fac_or_res_blocked_r` **漏掉 `ACT_EXPAND_HOUSING`**；外区要求 `_reg_enterable`（45% 确认清空）；`_pick_next_facility_step` 要求 `wkr_f>=12 & stone>=25 & wood>=25` 才让点石工坊（`L2035`）→ 余工归零、金币顶满 2000 停滞。 | 合成硬锁 + 死锁 |
| **L-P0-2** | `live_placement_controller.py:629-636` | **`_INSIDE_WALL_CATS` 泛洪笼子逃逸 `TAB_DERULE_PLACEMENT=1`**：只要场上 `>=2` 块木墙（含应急 `TriageWall`），就从 CC 做泛洪（把树/矿/墙全算阻挡），直接屏蔽门外所有住宅/兵营/工坊/市场格。 | 合成硬锁 |
| **L-P0-3** | `live_neural_micro.py:3652-3711`; `run_live_ai_match.py:1384-1425, 1873-1895, 2656-2718, 3415-3520, 3730` | **`Scout_Frontier` / `Clear_Region` 三重锁死 + 秒/小时单位 Bug（逃逸 `TAB_DERULE_MACRO=1`）**：① `get_macro_squad("scout")` 仍强制保留每口子 1~2 哨兵并要求 `>=5~6` 游侠，导致 4 游侠开局连续 `Scout(ok=0)`；② `ACT_CLEAR_REGION` 要求 `reg_exp>=0.15`（探索 `2%~3%` 时死锁所有外区），且 `home_reg` 清图把部队派向 **`reg_cent[home_reg]`（基地 CC 中心！）**；③ `set_unit_goals(..., duration_s=24.0)` 是 **24 秒（6.86 游戏小时）**，但 `expired_sq` 按 **24 小时（84 秒）** 判过期，Micro 提前 17.1h 撤回守家、Macro 却以为还在清图；`Scout(home_reg)` `duration_s=6.0s` 仅 1.7h 且 `cur_h>=36` 后硬拒。 | 合成硬锁 + 逻辑/单位 Bug |
| **L-P0-4** | `live_neural_micro.py:4708-4714` | **实机微操残留 `18c` `FocusEnemy` 硬掩码**：`enemy_tokens[..., 2] > 0.75`（18 格）仍被置 `-1e9`，而训练端 `micro_v7_policy.py:303` 已移除该限制。 | 训练/实机不一致 Bug |
| **L-P0-5** | `live_placement_controller.py:235-372`; `run_live_ai_match.py:1681-1689, 1758-1834, 3299, 4164-4172` | **`Fortify_Chokepoint(ok=0)` 死循环 + 永假死代码**：① `find_anchored_wall_line`（`L362`）拒绝在 `>=3` 块已有墙 5 格内修墙，与 Macro `max_wall_tier=1.5/3.0`（双层墙/石墙升级）直接矛盾，且 `ACT_FORTIFY_CHOKEPOINT` 显式免冷却（`L4165`）；② `aff_wt` 要求 `def_tech >= 1`（`L1685`）而 `peacetime_chk_ok` 要求 `def_tech == 0 & aff_wt`（`L1777`），和平期哨塔永不可达。 | 逻辑矛盾 Bug + 合成硬锁 |
| **L-P0-6** | `run_live_ai_match.py:2476-2580, 2785-2786, 2823-2868, 3559-3566` | **多处执行端硬锁未跟 `derule_macro` / `derule_mode` 同步**：`skeleton_f / skel_w / skel_s`（`tot_u<8 & day<12` 劫持坐标并截半径 20~24）；`_place_tesla_in_region` 强限 `max_cc_tesla_r=18.5/21.5/42.0` 与 `skeleton_ring_t`；`ACT_EXPAND_HOUSING`（`L2785` `e_h_avail` 扣 4 电）与 `ACT_PAUSE_FACILITY`（`L3559` `skip_sole_saw`）在 `derule_macro=1` 下与掩码不一致导致 `ok=0` 循环。 | 掩码/执行冲突 + 合成硬锁 |

### P1 / P2 — 其余实机硬规则与隐蔽 Bug
- **P1 合成门槛**：`Power/TechFacility/MilitaryProd/VisionTower` 被锁在 `ctrl_reg` 而非 `build_reg`（`L1536, 1600, 1618, 1636`）；`TechMarket/TechStoneWorkshop/TechBank/TechOilPlatform/TechLookoutTower` 被加了非原版木/石/铁/工人前置；`PowerPlant` 要求 `wkr>=12 & woodProd>=14`（原版 6 工人 0 木产）；`Train_Heavy` 要求 `oilProd>=1`；`Farm/Hunter/Sawmill/Quarry` 硬设高产门槛（非原版 `>=1`）；`ACT_GARRISON` 剥离单士兵并减半编队。
- **P2 执行与观测陷阱**：
  - `ACT_BUILD_STONE` 掩码含金矿 `st[:, 6] > 0`（`L1495`），执行只查 `minStone=2->1` 必 `ok=0`；
  - `region_spot_empty` 冷却 16~24h 且不随清怪解除，还会把 `20~24c` 局部失败误扩散到 `28~32c` 邻区；
  - `frontline_pressure` 字段名拼错（`L1389`，真实为 `frontline_pressure_ema`）恒读 `0.0`；
  - `B_TESLA` 预览权重实机（`live_placement_controller.py:1076-1086`, `open_w=0.35, need_wd=14.0`）与沙盒（`placement_sandbox.py:1091`, `open_w=1.0, w_tree=6.0`）不一致；
  - `PlaceBuilding` 异步发包即返回 `dispatched:true`，若引擎拒建会留 `id=-1` 假幽灵实体污染后续批次；`TriageWall` 未查合法性/资源即记 15s 冷却与幽灵墙。
- **C# `ControlServer.cs` 核查清白**：当 `minEnemyClearance=0f` 且 `preferSafeInner=false` 时，C# 不施加任何隐藏敌距滤波，严格只走原版 `Entity.CanBeBuiltAtCell`；仅 `FindBuildSpot` 默认 `minWood=4`（Sawmill）和 `houseGrid=True` 跳过 `x%5==0 || y%5==0` 道路格。

---

## 二、三套 RL 训练沙盒（Macro / Placement / Micro）关键问题清单

> 标注：`[A]` 类规则细则奖励/合成掩码；`[B]` Sim-to-Real 物理/观测/目标失真。

### 1. Macro 沙盒（`surrogate_env.py` + `spatial_zombie_sim.py` + `spatial_preprocess.py`）

| 编号 | 精确位置 | 问题与机制 |
|---|---|---|
| **M-P0-0 [B]** | `surrogate_env.py:4988, 5024`; `spatial_zombie_sim.py:774-855` | **原版/联机均衡波次体量与 AOE 物理失真（已反编译 `TheyAreBillions.exe` 实证）**：80 天 800%/900% 下 W2~W4 偏弱 `2.2×~2.5×`、W6~W9 偏弱 `3.9×~5.6×`（且漏刷 W8/W9）、终极波边刷偏弱 `6.5×`；W3 起误塞女妖毒液（原版与联机 `Balanced` W1~W7 均 0% 女妖毒液，联机 `Balanced` 仅在 W8/W9/终波按 `8:1/5:1/7:1`+变异体压缩）；缺 `Roaming Medium` 四边静默偷袭波；配套电塔 AOE 写死 `33.6 BTK/h` 且波次流压在 `~3h` 需同步按真实流式时长与密集 AOE 校准。 |
| **M-P0-1 [A]** | `surrogate_env.py:967, 1023-1190, 5296-5304` | **`_compute_stage1_econ_score` 残留清单式建筑/兵种/炮塔加分**：免除前 35G 军队维护费、惩罚暂停采矿（`-0.25*paused_ext_cnt`）、硬给 `first_saw/ww/rax/market/bank/p1_army_ready/turret_val/perim_seal_val` 分值；非 `dynamic_trunc` 分支仍有非望远镜 `.clamp(min=-0.08)`。 |
| **M-P0-2 [A]** | `surrogate_env.py:4496-4502, 5033-5043, 5226-5281` | **残留步骤级 `event_bonus` 细则罚分 + `w_bon` 刷怪即发奖 Bug**：`g_waste / stalled_cap / soft_locked / ew_locked / food_stall / wk_zero_stall / delta_inf_step` 仍在扣分；**`w_bon` 在波次刚刷出当小时（怪离基地还有 24~36 格）就发奖**，必死局也能白领波次奖。 |
| **M-P0-3 [A]** | `surrogate_env.py:2648-2745, 3980-4155` | **`ACT_FORTIFY_CHOKEPOINT` 和平期 `prog < 0.65` 禁墙 + 自动路由 + 免费木石 Bug**：第 52 天前硬禁非波次口修墙；`WatchTower` 硬要求 `army>=8 & wood>=30`；掩码封顶城墙木石消耗但执行扣完 `clamp>=0` 等于送免费大跨度墙。 |
| **M-P0-4 [A]** | `surrogate_env.py:2270-2293, 2805-2858` | **`Scout / Clear / Retreat` 合成掩码**：外探硬锁 `4~5` 游侠；`Clear_Region` 距离下波 `<=24h` 硬锁；**`Retreat_Silence` 必须 `noise>=95` 才解锁**（遇到静默怪或打不过不能撤兵！）。 |
| **M-P0-5 [B]** | `spatial_preprocess.py:230-235` | **烘焙数据时 `keep = d_cc >= 20.0` 删光了基地 20 格内所有僵尸**：Macro 训练从未见过 `VO900 / DS800` `r=12..19` 的真实贴脸怪圈！ |
| **M-P0-6 [B]** | `spatial_zombie_sim.py:296-300, 1607` | **`PSTATE_SLEEP_WILD` 怪完全跳过视野/接近唤醒**：贴脸拍电塔/民房只要没开枪就不拉怪，与实机 `WatchRange` 立刻唤醒严重失真。 |
| **M-P0-7 [B]** | `spatial_zombie_sim.py:1471-1481` | **免费自动外扩 `home_cleared_r`（`14 -> 23.5c`）**：不发任何 `Clear_Region` / `Scout_Frontier`，只要家里有 4R+1S 每小时就白嫖清空外圈，直接导致 Macro 在实机里完全不发清图指令。 |
| **M-P0-8 [B]** | `spatial_zombie_sim.py:1787-1848, 2131-2133` | **瞬移哨兵 + `slow_guarded_mul=0.05` + 瞬移回援**：所有开阔口子 0 小时瞬移补哨兵、有 0.5 兵即免除 95% 慢尸漏怪，让 Macro 严重低估前期多面漏怪风险。 |
| **M-P0-9 [B]** | `surrogate_env.py:2100-2258` | **34% 人工编造的中局重置状态**：`home_cleared_r=22` 配 `4R+1S` 等现实不可能达到的假开局污染前 12 天状态分布。 |
| **M-P1 [A+B]** | `spatial_zombie_sim.py:2189-2237`; `surrogate_env.py:1298-1370, 2876` | **无武装 CC 每 0.5h 幻影反杀 32% 僵尸 & 15% Boss 血量（`L2235-2237`）**；被咬房屋噪音上限仅 `28`（远低于真实 `+160` 警报）且感染只转化 65%；`ACT_TRANSFER_SURPLUS` 查 `facility_tier >= 4` 永假 Bug；`WareHouse` 误挂石工坊（原版为木工坊 `TechWareHouse`）且单实例锁死；地箱全自动瞬移拾取；`ambient_overext` 伪造无怪压力。 |

### 2. Placement 沙盒（`placement_sandbox.py`）

| 编号 | 精确位置 | 问题与机制 |
|---|---|---|
| **P-P0-1 [A]** | `placement_sandbox.py:219, 1524-1715` | **默认 `bp_shaping_scale = 1.0` 上帝视角全图蓝图抄作业奖**：Market/Bank/WH 踩蓝图给 `+4.50`、农场 `+0.65`、帐篷 `+0.55`、墙重叠蓝图净赚正分，导致模型依赖全图 Oracle 蓝图，上实机迷雾后退化。 |
| **P-P0-2 [A]** | `placement_sandbox.py:1352-1408, 1460-1501` | **规则式 `bitten_unguarded`（`-9/-5` 直接删楼）+ 双重计罚 `exp_pen` + `stone_burial` 细则扣分**：且均基于光滑解析圆盘而非真实离散单位防守圈，与实机 `VO900` `r=9..11` 近点怪分布严重脱节（解释了 `live_run171` 拆 C# 笼子后 D1 直接把帐篷拍在无兵看守的 `r=9.4` 上被啃穿）。 |
| **P-P0-3 [B]** | `placement_sandbox.py:468-666, 739-765, 1145-1208` | **`sealed_pct = 0.1%` 根本原因**：① `_simulate_zombie_breach`（`L568`）用 **Day-0 静态 `zombie_heat` 在 `r>=13` 刷怪——等于直接在玩家修好的墙里面刷僵尸**；② 单段直线 `max_span=18` + 强要求整段已通电 + 360° 全向零缺口才计封口；③ 沙盒把单棵树/矿脉也当墙锚点（实机只认峭壁/水/密林）；④ `ch28..30` 解析圆盘 vs 实机离散单位圆、`ch21` 电塔权重不对齐。 |
| **P-P1-1 [A]** | `placement_sandbox.py:143-152, 1005-1125` | `B_WALL` 硬设 `rr_center >= 7.5`；`EXCL_RADII` 用圆盘而非原版切比雪夫方框且错误对 `IgnoreBuildingsMargin=true` 的电塔施加重叠禁区；人工产额下限（`Farm>=8, Hunter>=3, Sawmill>=2` 而非原版 `>=1`）；`fail_key` 双重计罚。 |

### 3. Micro v7 沙盒（`micro_v7_sandbox.py` + `train_micro_v7.py`）

| 编号 | 精确位置 | 问题与机制 |
|---|---|---|
| **U-P0-1 [A+B]** | `micro_v7_sandbox.py:293-325, 546, 757, 2111, 2145-2171`; `train_micro_v7.py:185-248, 775-785` | **为什么 Micro 死守 `r~14` 11 天零阵亡却绝不外推清慢尸（5 环锁死）**：① `S4/S5/S9/S11/S12`（占 52% 训练权重）挂机超时直接给满额 `+14.0` 胜场奖（`S9` 不清矿也算赢）；② `train_micro_v7.py:782` 选优直接扣 **`-1.5 * mean_outer_sea_woken`** 把主动清 `r=12..20` 慢尸的模型淘汰，并对 `d=14c` 给 **`+10.0` 向内回撤奖**；③ 推 1 只慢尸 `+0.12` vs 触发 `avalanche/clean_ok` 亏 `-19.0~-23.2`（190:1 不对称悬崖）；④ 加上实机 `Scout(6s) / Clear(24s vs 24h)` 断联，Macro 从不持续给 `GOAL_CLEAR_PUSH`。 |
| **U-P0-2 [B]** | `micro_v7_sandbox.py:1366` & `live_neural_micro.py:4616` | **致命列索引 Bug**：把 `ENEMY_SPECS[:, 2]`（射程 `range`）当成移动速度 `speed`（应为列 `1`）并 `.clamp(min=1.2)`——把慢尸(`0.40`)、跑尸(`1.75`)、女妖(`5.00`) 全当 `1.2 c/s`，把毒液(`1.75`, 射程 `4.0`) 当 `4.0 c/s`，直接破坏急救 `eta_margin` 特征！ |
| **U-P0-3 [A]** | `micro_v7_sandbox.py:1886-1940, 2152-2162, 2194-2195` | **人造 `avalanche_trig` 凭空刷怪 + `clean_ok` 二元悬崖 + 隐藏子模式 `s13_m0_clean`**：真实游戏无噪声阈值凭空刷怪，仅靠真实地图外圈怪的 `LayerActivity` 听觉轮询触发；删除二元悬崖与隐藏模式加分。 |
| **U-P1 [A+B]** | `micro_v7_sandbox.py:1379, 1519-1546, 1563, 1599-1615, 1727, 1783-1880, 1986` | 残留步骤细则奖惩（`-2.5*haz_woken`, `-2.2*wood_lock`, `b_pickup_safe` 上帝标记、`in_trap/bal_fire` 微额贿赂）；实机 `live_neural_micro.py:4712` 残留 `18c` `FocusEnemy` 掩码；物理缺失（无单位碰撞、无视线阻挡 LOS、0.25s 全局瞬间换仇恨、无老兵晋升、`ARENA_SIZE=80` 在 `r>42` 饱和）。 |

---

## 三、分阶段彻底修复路线（按实机收益与依赖顺序）

1. **阶段 1 — 零重训代码 Bug 与实机真·去规则闭环**（立即修复 + 单测门禁）：
   - 修复全部确凿代码 Bug：`e_specs[:, 2] -> [:, 1]`、删实机 `18c` `FocusEnemy` 掩码、删 CC 幻影反击、修 `facility_tier>=4` / `aff_wt` 永假 / `ACT_BUILD_STONE` 金矿掩码 / `duration_s` 秒与小时错配 / `home_reg` 清图指向 CC / `frontline_pressure_ema` 拼写 / `find_anchored_wall_line` 双层墙自矛盾；
   - 彻底收口实机 18 处逃逸 `TAB_DERULE_PLACEMENT=1 / TAB_DERULE_MACRO=1` 的硬锁，让“开/关去规则”成为 100% 干净可控的真·原版接口。
2. **阶段 2 — 三套沙盒物理真值对齐与残留细则清零**（按模块逐个过单测与探针）：
   - **Macro (`v39`)**：`spatial_preprocess` 保留 `d_cc < 20` 真实近点怪；删免费自动 `home_cleared_r` 外扩；给 `PSTATE_SLEEP_WILD` 开视野唤醒；1:1 写入反编译的原版 + 联机均衡 `W1~W9 + FinalSwarm + Roaming` 波次与真实流式刷怪/电塔 AOE；清空残留清单势能/步骤 `event_bonus` 细则/`prog>=0.65` 禁墙/`noise>=95` 禁撤/34% 假开局；改用同目标难度渐进（`0.60 -> 0.80 -> 0.95 -> 1.00`）。
   - **Placement (`v39`)**：修 `_simulate_zombie_breach` 墙内刷静态怪 Bug、支持多段封口墙并注入 `VO900` 真实 `r=9..12` 近点怪与离散 `unit_cov`、统一 `ch21` 电塔预览、设 `bp_shaping_scale=0` 并移除 `bitten_unguarded / exp_pen / stone_burial` 规则罚分。
   - **Micro (`v10`)**：删 `avalanche_trig` 与 `clean_ok` 二元悬崖、删选优器 `-1.5*outer_sea_woken` 与 `d=14c` 强回撤奖、取消 `S4/S5/S9` 挂机超时白赢并补齐持续外推清慢尸任务，与 Macro `GOAL_CLEAR_PUSH` 打通。
3. **阶段 3 — 双 GPU 并行重训 + 全真零规则实机 5 图验收**（本地 4070S + Colab T4 并行，最终在 `100%` 空闲 CPU 与零硬规则下检验 `D10` 人口、探索率、防线封口与高难存活天数）。

---

## 四、2026-12-30 ~ 2026-12-31 推进落盘与实机真零规则验收汇总

> 所有代码修改均严守 **零硬编码运行期限制、零类规则步骤级奖励塑形**，仅保留原版引擎物理合法性、纯物理结果与观测/传感器 1:1 校准；所有默认 ONNX 别名（`tab_teammate_fused.onnx` / `tab_teammate_vanilla.onnx` / `tab_placement.onnx` / `tab_exp_micro_v8.onnx`）均保持原样未覆写。

### 1. 关键物理真值、观测校准与算法根因修复（已单测全绿）

| 模块 | 文件 | 根因与修复要点 | 验证指标 |
|---|---|---|---|
| **Placement 物理真值** | `placement_sandbox.py` | 补齐 28 步跑尸连锁感染洪水 + CC 失陷立即 Game Over（零步骤扣分）；引入纯数据采样均衡参数 `--place-cc-prob`（0.75→0.85），解决 48×48 训练片以纯空地为主导致的 CC 周边失守。 | `test_placement_sandbox_and_policy.py` **`19/19`**；`Placement v42` 贪心 `CC_GameOver` **`27.9% → 14.0%`（减半）**，`ret 125.53 → 130.11`，`pop 152.1 → 165.9` |
| **Placement 迷雾前线传感** | `live_placement_controller.py` | 修复单只/两只前沿可见僵尸在 `_GAUSS_9 / 1.8` 下被稀释 `30×–60×`（`z_heat = 0.014` vs 训练 `p50=0.31, p90=0.81`）的观测失真，加入单怪 WatchRange 前沿热力 `z_spot`（Walker `0.85` / Runner `0.95` + 迷雾诚实 `0.55×` 已探记忆）。 | 同 ONNX A/B（`live_run173 → 174`）**5/5 地图全面提升**、`0/5` 灰雾破口、首次真零规则造出木工坊与兵营 |
| **Macro 战斗代理与纯原版电塔** | `spatial_zombie_sim.py`、`surrogate_env.py` | ① 修复 `MicroCombatSurrogateV3` 多粒子 `6× p_slip` 膨胀（精确泊松稀释 `dt_h/(4*n_nw_open)`）与 `20–30× woken_sea` 双重唤醒雪崩（除数改用未截断 `sl_z_unclamped`）；② `dynamic_trunc_bootstrap` 下 `ACT_EXPAND_TESLA` 改为 1:1 原版合法性（去 `safe_tesla_cap`/`ai_build_ctrl`，未清区拍电塔触发真实 `+160` 警报）；③ `_compute_dtb_u()` + CC 失陷 70% 势能抹除彻底根治 `Wait=83%` 早死刷分漏洞；④ 新增 `--wood-tesla-aug-prob` 纯数据采样均衡（3.8%→45%），教导缺木无锯木厂时优先拉电塔而非花光最后 20 木建风车木锁死。 | `test_spatial_zombie_sim.py` **`30/30`** + `test_training_prep.py` **`15/15`**；`Macro v42` 未掩码电塔占比 **`19.2% → 2.5%（-87%）`**；`Macro v44`（零 KL）`S1 soft_lock_rate` **`7.0% → 0.0%`**、`D10 col 146 → 170`、`Wait% 47.8% → 42.3%` |
| **Micro Wave-1 裸游侠齐射** | `micro_v7_sandbox.py`、`train_micro_v7.py` | 原 `S6/S3/S10` 所有波次场景均配弩车/木刺/狙击/死神，导致实机 `10–35` 游侠裸守 Wave-1 时全员 `MoveTo` 放风筝取消拉弓零输出。在 `S6` 中以 45% 概率纳入 `10~12` 兵（`8~10R+0~2S`）0 弩车 0 木刺裸帐篷 Wave-1 纯物理齐射场景（含 35% 仅靠 `wave_dir` 响应），零塑形。 | `test_micro_v7.py` **`11/11`**；`Micro v10e` 创全项目历史新高 **`comp=125.5*`、`ret=77.7`、`wr=0.905`、`bL=0.10`**，**8/14 场景 `100.0%`**（含 `S6=100%`、`S10=100%`、`S11=100%`），`CPU N=5 = 2.33ms` |
| **实机桥接纯合法性与观测对齐** | `run_live_ai_match.py` | ① `v7_mode` 下 `ACT_GARRISON_CHOKEPOINT` 不再向全军直发盲目 `Attack` 并冻结 `Micro` 8 秒，改为纯目标观测通道同步；② 波次刚触发时清理战前旧和平驻防目标，消除与 `wave_dir` 反向冲突；③ 移除 `derule_macro=1` 下 `not_cur_gar` 强迫驻防口每 8h 东西乒乓切换的人工限制；④ `region_spot_empty` / `hunter_fish_saturated` 统一为 96h 纯引擎物理失效缓存（新电塔/建筑减少/科技解锁立即失效），消除 `FA21` 44× 6 天自旋与 `BR17` 30× `Fortify(ok=0)` 自旋。 | `audit_vanilla_ledger.py` **`golden_max_err=0, table_mismatches=0`**；实机 `DS22` / `BR16` Wave-1 彻底消除 `MoveTo` 放风筝与 8h 乒乓 |

### 2. 新增版本化训练产物（不覆盖默认别名）

| 模型阶段 | 产物路径 | 关键指标 |
|---|---|---|
| Micro v10d（Colab T4） | `ai_trainer/models/tab_exp_micro_v10d_pure.onnx` | `wr=0.906, ret=74.0, comp=123.8*, uL=0.46, bL=0.11, av=0.00, farRet=16/16, CPU N=5=2.67ms` |
| **Micro v10e（Colab T4，最新最优）** | `ai_trainer/models/tab_exp_micro_v10e_pure.onnx` | **`wr=0.905, ret=77.7*, comp=125.5*, uL=0.45, bL=0.10, av=0.00, farRet=16/16, S6/S10/S11=100%, CPU N=5=2.33ms`** |
| Placement v42（Colab T4） | `ai_trainer/runs/prod_vanilla_v42_place_pure_stageB/best_placement_fused.pt` | 贪心 `ret=130.11, pop=165.9, CC_GameOver=14.0%`（vs `v40b 27.9%` 减半） |
| Fused v42full_pure（Macro v42 × Place v42） | `ai_trainer/models/tab_teammate_fused_v42full_pure.onnx` | Stage B `ret=131.19*, pop=169.0, h=71.2, hsurv=50.7%, exp=0.29` |
| Fused v44full_pure（Macro v44 × Place v42） | `ai_trainer/models/tab_teammate_fused_v44full_pure.onnx` | Macro `S1 soft_lock=0.0%`、`D10 col=170`、`Wait%=42.3%`；Stage B `ret=129.09, pop=163.1, CPU fused_all=2.00ms` |

### 3. 五图真零规则（`TAB_DERULE_PLACEMENT=1 & TAB_DERULE_MACRO=1`）空闲硬件实机演进表

| 轮次 | 模型组合 & 改动 | `VO19 900%` | `DS22 800%` | `FA21` | `BR16` | `BR17` | 5 图均值（天数 / 峰值人口） |
|---|---|---|---|---|---|---|---|
| `live_run172` | `v39_pure + v10c`（旧基线） | `D01H12` / `42` | `D04H10` / `56` | `D05H21` / `154` | `D06H02` / `120` | `D11H19` / `116` | `5.83d` / `97.6` |
| `live_run173` | `v41_macro + v42_place + v10d`（修 `z_heat` 前） | `D01H06` / `30` | `D03H00` / `56` | `D05H06` / `96` | `D04H22` / `106` | `D06H16` / `206` | `4.12d` / `98.8` |
| `live_run174` | 同 `173` ONNX + `30× z_heat` 传感校准 | `D01H08` / `44` | `D03H10` / `56` | `D08H17` / `104` | `D06H09` / `166` | `D07H06` / `186` | `5.33d` / `111.2`（5/5 全面提升，0 灰雾破口） |
| **`live_run175`** | **`v42full_pure + v10d` + `z_spot`** | **`D11H15` / `68`**（`10R+1S`, 3 科技） | `D05H04` / `56` | **`D11H21` / `92`** | **`D12H06` / `234`**（`28R+4S`） | **`D12H02` / `224`**（`31R+2S`, 10.7d 零破口） | **`10.58d (+81.5%)` / `134.8 (+38.1%)`** |
| `live_run176` | 同 `175` + 非冻结驻防 + 96h 合法性缓存 | `D11H14` / `82` | **`D11H03` / `140`**（10.3d 零破口, `26R+1S`） | `D08H14` / `92` | `D11H22` / `166`（`35R+1S`） | `D10H14` / `112` | `10.64d` / `118.4`（`DS22 +6.0d`） |
| `live_run177` | `v42full_pure + Micro v10e`（Wave-1 齐射） | `D01H18` / `60` | **`D11H22` / `190`**（`27R+1S`, 3 科技） | `D06H18` / `102` | **`D12H15` / `196`**（`32R+1S`） | `D08H22` / `116` | `8.33d` / `132.8`（`DS22/BR16` 均创新高且 Wave-1 全员齐射） |
| `live_run178` | `v44full_pure + Micro v10e` + 去 `not_cur_gar` 乒乓 | `D01H21` / `52` | `D03H07` / `56` | `D05H05` / `98` | `D06H06` / `76` | `D11H21` / `106`（10.8d 零破口） | `5.65d` / `77.6`（`kl=0` 致兵营下降 `0.98→0.56`、电塔仍仅 `0.026`，不晋升，保留 **`v42full_pure`** 为当前最优融合权重） |

### 4. 当前最佳零规则权重与下一步聚焦方向（2026-12-31 午间更新见第五节）

- （见第五节：新增窄范围模糊 `senseHalo` + 0.72ms 2D 绕山寻路 + `Micro v10f` + `Macro v45` 已全面刷新 5 图零规则基线。）

---

## 五、2026-12-31 窄范围模糊感应（`senseHalo`）、2D 绕山寻路与 `Micro v10f / Macro v45` 验收

> 经用户确认批准，在严格禁止任何“精确迷雾狙击”与“宏观开图”的前提下，仅为 **Micro + Placement** 引入略大于人类可视圈的**窄范围模糊直觉感应**（训练沙盒与实机引擎 1:1 同步），并补齐实机 2D 绕山寻路与提前威胁爬坡，彻底根治早死（`<D7`）三大现场死因。

### 1. 改动与单测落地

| 编号 | 模块与文件 | 核心改动 | 离线单测 / 性能 |
|---|---|---|---|
| **P1** | C# `ControlServer.cs`、`live_placement_controller.py`、`live_neural_micro.py`、`micro_v7_sandbox.py` | 新增零反射 AABB 裁剪 `senseHalo`：① `bldgApproach`（未监视移动僵尸正朝脆弱建筑逼近的最近标量距离 `<= 8.5c`，零精确坐标）；② `unitAcousticCoeff`（黑雾 `<= min(26c, hearR)` 沉睡怪/巢穴按原版听觉公式聚合的单标量噪音唤醒系数，写入 `sf[:, 51]`）；③ `colonyOuterHeat`（殖民地外沿 `<= 14.5c` 的 `4×4` 粗粒度热力晕，以 `0.65×` 注入 Placement `_GAUSS_9` 模糊前 `raw_h` 再乘 `exp_f`，与 `placement_sandbox.py` 训练集 `live_zh * exp_f` 1:1 对齐，零 `legal` 改动）。**全程零敌方 token 泄漏（`enemy_mask.sum()==0` 零迷雾狙击）、宏观零开图。** | `dotnet test` **`242/242`**，`GameBridge 0 missing (verified=561)`，`Harmony 378 OK` |
| **P2** | `live_neural_micro.py`、`micro_v7_sandbox.py`、`test_micro_v7.py` | ① `8.5c` 内新增更陡触边前威胁爬坡 `+0.85*((8.5-d)/8.5)^2`（根治 `FA21` 平地 13s 目送慢尸啃房不拦截）；② 实机 `_compute_bldg_path_detour_live` 用 NumPy 向量化 `37×37` 无切角 8 邻域波前扩散 + 静态建筑格缓存计算精确绕山距离 `ub_d_eff` 与绕山航向 `rel_al`（根治 `DS22` 6 格山脊卡拐角），沙盒 1:1 对齐 `obs_circles` 绕障分量。 | 绕山寻路 **`158.36ms -> 0.72ms` 冷启（`220×` 提速）/ `0.077ms` 缓存（`2,056×` 提速）**；`test_micro_v7.py` **`12/12`**（全套 `117/117` 绿） |
| **P3** | Colab T4 `Micro v10f`（`tab_exp_micro_v10f_pure.onnx`） | 基于 `v10e` 在同步 `senseHalo + 8.5c 爬坡 + 绕障` 沙盒上续训 60 updates（纯结果奖励，零塑形）。 | **`wr=0.905, comp=124.9*, ret=76.7, uL=0.44`（历史新低）**, `av=0.00, farRet=16/16, CPU N=5=2.15ms`；`S0=91.7%, S12=86.7%, S9=68.3%, S6=100%` |
| **P4** | 本地 4070S `Macro v45 + Fused v45full_pure`（`tab_teammate_fused_v45full_pure.onnx`） | 纯 on-policy PPO（`--kl-uniform --macro-kl-coef 0.0020`, `--wood-tesla-aug-prob 0.65`, `--macro-ent 0.020`, `--macro-lr 5.0e-5`, 32 updates）+ Stage B 融合 Placement v42。 | 4-Phase **`comp=0.3512*`**（vs `v42 0.3156, +11.3%`）、**`FM D10 col=198.2`（`+50%`）**、**`S3 wr=9%`**（`v42/v44=0%`）；`g[54]=1` **`P(Tesla) 0.012 -> 0.049`（`4.1×`）**，`P(Mill) 0.524 -> 0.403` |

### 2. 五图真零规则实机 A/B 验收（`live_run179` & `live_run180`，`100%` 空闲本地硬件）

| 轮次 | 模型组合 | `VO19 900%` | `DS22 800%` | `FA21` | `BR16` | `BR17` | 5 图均值（天数 / 峰值人口 / 首次受击日 / `<D7` 暴毙） |
|---|---|---|---|---|---|---|---|
| `live_run177` | `v42full + v10e`（基线，无 `senseHalo`） | `D01H18` / `60` (`FB D01H03`) | `D11H22` / `190` (`FB D04H07`) | `D06H18` / `102` (`FB D04H16`) | `D12H15` / `196` (`FB D06H18`) | `D08H22` / `116` (`FB D08H09`) | `8.39d` / `132.8` / `FB 5.04d` / **`2/5`**（最短 `1.75d`） |
| **`live_run179`** | **`v42full + v10f + senseHalo + 2D 绕山`** | **`D07H22` / `86`** (`FB D03H04 r=9.4`, 8R) | **`D08H13` / `102`** (**`FB D07H14`**, 15R) | **`D11H21` / `92`** (`FB D04H18`, 4R+1S) | **`D12H09` / `164`** (`FB D05H16`, 33R) | **`D11H11` / `112`** (**`FB D11H00`**, 4R+1S) | **`10.43d (+2.04d)` / `111.2` / `FB 6.43d` / `0/5`**（最短 **`7.92d`**，`4.5×`） |
| **`live_run180`** | **`v45full + v10f + senseHalo + 2D 绕山`** | **`D11H04` / `160`**（**20R**, 2 科技, 抵 Wave-1！） | **`D12H00` / `152`**（**`FB D11H05`**, **29R**, 4 科技！） | **`D08H04` / `90`**（**`FB D07H12`**, 锯木+石矿） | **`D11H16` / `136`**（**30R**, 3 电塔） | **`D08H11` / `106`**（`FB D07H22`, 4R+1S） | **`10.30d` / `128.8 (+16%)` / `FB 6.69d*` / `0/5`**（最短 **`8.17d`**，**全图 >8 天**） |

### 3. 核心结论与下一轮主攻点

- **重大里程碑**：跨 `live_run179 + live_run180` 共 **10 局全真零规则 800%/900% 实机对局实现 `0/10` 早死（`<D7` 暴毙率归零）**，最短存活从 `1.75d` 跃升至 **`8.17d`**，首次受击均值创新高 **`6.69d`**；`VO19 900%` 首次零规则健康发育至 **`D11H04 / 160 人口 / 20 游侠`** 挺进 Wave-1，`DS22 800%` 达成 **前 11 天零破口（`D12H00 / 152 人口 / 29 游侠`）**。
- **当前最优零规则组合**：**`tab_teammate_fused_v45full_pure.onnx`**（高人口/双高难推进最优，`VO19=160`、`DS22=152`、最短存活 `8.17d`、`FB=6.69d`）或 **`tab_teammate_fused_v42full_pure.onnx`** + **`tab_exp_micro_v10f_pure.onnx`** + C# `senseHalo` + 0.72ms 2D 绕山寻路。
- **下一轮冲破 Wave-1（迈向 D20–D35+）的两个精准瓶颈**：
  1. **Macro `Expand_TeslaGrid` 解锁**：`v45` 已把 `g[54]=1` 下 `P(Tesla)` 拉升 `4.1×`（`0.012 -> 0.049`），但在 `BR17` 仍以 `0.403` 拍风车木锁死，且在 `FA21`（已有锯木厂 `W=50, S=21, G=2000`）主城 11c 圈内 3×3 空地占满导致 `Build_MilitaryProd(ok=0)` 时未能主动拉电塔扩地；下轮需继续抬升缺木/缺 3×3 建地时的电塔扩展概率。
  2. **`Fortify_Chokepoint` 实机部署成功率**：`VO19`（`5/5` 失败）、`BR16`（`3/6` 失败）在 Wave-1 前未成功修出城墙/木刺/弩车，需排查 `Fortify_Chokepoint` 在去规则下目标口选点/建造失败根因，让 `20–30` 游侠配合 1 座弩车或单段木刺稳过 Wave-1。


