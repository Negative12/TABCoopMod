# 25 — 跨机（真实双机 + FRP）不同步排查记录（2026-12-01）

> 目标：定位“两台不同机器、走真实 FRP 网络、零/少操作”下反复不同步（自动同步频发）的根因。
> 状态：**根因已定位并修复（可用版）** —— **植被质量(GrassQuality)差异**会改变 `InitLevel` 地图生成的确定性 RNG/状态，导致两端分叉；当前用“统一强制 VeryLow”修复，已验证同步（详见 §14 定稿）。检测口径澄清：`StateChecksum` 是 **60-tick 摊销窗口复合**（约每 epoch 一份，非瞬时 tick）；`DriftOnset/PosDriftStats` 是**节流+跨 tick** 的观测，不能当作精确的“单 tick 漂移幅度”。
> 本文做记录；§14 为最终定稿，前面各节为排查过程（含若干被否定的假设）。

---

## 0. 结论速览

- 现象：真实双机 + FRP 下，**读档后头几秒（约 +192 tick）就出现真实分叉**，随后被战斗放大成生命/仇恨/实体/ID 分叉，触发大量自动同步（resync）。
- **度量口径（重要，已实测代码修正）**：
  - `StateChecksum` **不是每 tick**：`IncrementalEpochHasher` 以 `EpochTicks=60` 把实体按 `ID%60` 分桶，每 tick 只累加一个桶，**仅 `slot==59` 才 finalize 并上报**（`StateHasher.cs:23/124-210`）→ 约**每 60 tick 一份“60-tick 窗口复合哈希”**。它比较的是窗口，不是瞬时 tick。
  - `DriftOnset/PosDriftStats` 是**节流（2s/8s 冷却）+ 跨 tick** 的观测；`MaxDelta` 来自 `_tickPosCache` 的**epoch 复合样本**（同一实体取自其 `ID%60` 子 tick），而打印的 `Pos` 是客机**应用时的实时位置** → 幅度与坐标都**只能参考**。
- 已排除（有证据）：预感知预计算、异步 tick 重叠、输入延迟数值、CPU 架构、游戏文件/版本、JIT/DynamicMethod 懒编译时机、命令回放/丢失、resync 快照主状态不对称、可见性/迷雾、休眠计数、自适应物理迭代。
- **根因已定位（2026-12-02 决定性复现）：渲染帧率/帧节奏差异**。
- **决定性复现（同一台 Ultra，排除 i7/网络/UDP/CPU）**：同一 `posdump-noudp` 构建、同一存档、UDP 关、无远程、**全程空转**；把 Ultra 客机画质调最低 + 关垂直同步后：
  - 客机 `[Perf] frame≈17–18ms (~55–60fps)`、主机 `≈30–32ms (~31fps)`（客机约 2× 主机）；
  - **首个分叉 tick=197280**（进关卡第一个 epoch），Sniper `MaxDelta=0.2568`（i7 脏局为 `0.2521`，**同签名**）；
  - **108/111 epoch 分叉**；host `SOFT=1/TRANSIENT=23/HARD=4`，客机 `DriftOnset=3/AsyncPosAlign=103`。
- **对照**：同一 Ultra 客机在 ~21–43fps（帧率不高于主机）时**干净**（108/108 全同）。→ 触发条件是**客机渲染帧率明显快于主机**，而非绝对帧率或 120Hz 本身。
- 推论：**CPU 架构、网络、UDP、远程、i7-specific 全部排除**；`AsyncPosAlign`/`DriftOnset` 是分叉的结果/纠正者。
- 机制待定（下一步）：高帧率下哪条“每帧逻辑”泄漏进了模拟——候选：`FlushPendingAsyncTick`/异步 tick 的帧边界、`RenderVisualInterpolationPatch.UpdateFrameAlpha`、物理/销毁的帧驱动路径。组友的“建筑被击破销毁时机随 FPS 不同”是同类子表现，但本次**在战斗前就漂**，说明还有更底层的帧耦合。
- 修正：本机早前用 `SIM_EXTRA_TICK_MS` 把客机**拖慢**时不漂（45/45），与本结论不矛盾——问题出在客机**更快**那一侧。
- 独立且已确认：**resync 后即便零操作，也会在约 60–260 tick（~2–9s）内再次分叉**（用 60-tick 窗口的 StateChecksum 度量；真实起点可能再早 ≤60 tick）。

---

## 1. 测试环境

- 主机：`LAPTOP-4NBANFD0`，**Intel i5-12500H（12C/16T）**，`F:\SteamLibrary\steamapps\common\They Are Billions`，分辨率 2560×1600。
- 客机（朋友）：**Intel i7-12700H（14C/20T）**，`D:\game\222\They Are Billions`。
- 两端游戏版本一致：`TheyAreBillions 1.0.14.29`（`GameAsm/GameFileVer=1.0.14.29`）。
- Mod：`v0.2.18-6p`（precoff 构建：默认关闭预感知；见 §9）。
- 网络：主机 `0.0.0.0:27099` 监听，客机连 `frp-hip.com:11070`；实测 **RTT avg≈115ms / max≈306ms**（测试期间还开了远程软件占带宽）。

日志：
- 主机：`<游戏目录>\TABCoopMod.log`（PID 57288，role=Host）。
- 客机：朋友 `TABCoopMod_Logs` 打包为 `TABCoopMod_Logs-DELL.zip`（最新测试日志 `..._v0.2.18-6p_20261201_222953_p299932.log`）。
- 诊断 dump：`<Saves>\TABCoopMod_Diagnostics\`（本机只有 Host 侧；Client 侧在朋友机器）。

---

## 2. 关键症状（该“脏局”主机日志）

- 统计：`HARD DESYNC=2 / TRANSIENT=125 / Auto-resync=8 / ID COUNTER DRIFT=59`。
- 自动同步触发原因：**IdCollision ×4、MissingOnClient ×1、HARD ×2、PosDrift ×1**。

时间线（以“进入同步关卡” tick=197208 为基准）：

| 事件 | tick | Δtick | 备注 |
|---|---:|---:|---|
| 读档/进入同步关卡 | 197208 | +0 | 校验 **MATCH** |
| 下一次校验 | 197280 | +72 | 仍 **MATCH** |
| **首次不同步(TRANSIENT)** | **197400** | **+192** | ≈6.4s 模拟时间 |
| 自动同步① IdCollision | 200100 | +2892 | |
| ② IdCollision | 205200 | +7992 | |
| ③ MissingOnClient | 208500 | +11292 | |
| ④ IdCollision | 213360 | +16152 | |
| ⑤ IdCollision | 217560 | +20352 | |
| ⑥ HARD | 220620 | +23412 | Proj/Pos 也分叉 |
| ⑦ HARD | 223500 | +26292 | entityDelta 366 |
| ⑧ PosDrift | 227340 | +30132 | MaxDelta 21.8 / Rms 3.4 |

- 之后约每 1.7–3 分钟（≈8000–11000 tick）再触发一次 resync，无法收敛。
- `entityDelta` 从 50→366，`Aggro`、`Proj` 计数两端不同 → 结构性分叉。

---

## 3. 分叉的“精确度量”与两种检测口径

### 3.1 `StateChecksum`（60-tick 窗口复合，非每 tick）
- `OnSimulationTickCompleted` 每 tick 调 `RunEpochHashAndChecksum`，但 `_epochHasher.Step` **只在 `slot==59` 返回 digest**（`EpochTicks=60`，`StateHasher.cs:23`）。所以客机**约每 60 tick 才发一次 `StateChecksumReport`**（`CoopSessionManager.cs:4984`），主机在两端 digest 齐了才 `VerifyTickChecksum`。
- 机制：epoch 起始处按 `entity.ID % 60` 分桶；第 k 个 tick 只哈希 `ID%60==k` 的桶 → 一份 digest 的 `PosChecksum` 由**60 个不同子 tick** 的实体位置拼成，最后在 `slot==59` 的 tick 汇总。`pos` 单点量化仍是 `Math.Round(px*100)`（1/100 格）。
- 因此：
  - **“Tick N MATCH”= 结束于 N 的 60-tick 窗口复合一致**，不是“N 瞬时全量一致”；
  - **“Tick N 首次 mismatch”= 结束于 N 的窗口首次分叉**，真实起点可能早至 N−~60。
- 首分叉（**原始双机日志直接确认**）：197208 `MATCH`；**197280 不是 MATCH，而是 `SOFT POS DRIFT`**（Life/Aggro/Entity/Proj/Econ 都 MATCH，仅位置/Coarse 不同）；随后 197400 起 `TRANSIENT`。原始日志原文：`[22:31:26.161] [StateChecksum] SOFT POS DRIFT Client(2) at Tick 197280 (Life/Aggro/Entity/Proj/Econ MATCH! CoarseDiff=True, mode=async_align)`。故位置分叉从 197280 已开始，早前把 197208 的 MATCH 误记到 197280。
- 重载时 `_lastCheckedSimTick=-1`（`CoopSessionManager.cs:2718`）→ 下次 `_epochHasher.Reset()` 并立刻做一次完整 `ComputeDigest`（`:4929-4936`），然后重开 epoch。**epoch 在重载时确实被重置**，跨重载不会串样本。

### 3.2 `DriftOnset / PosDriftStats`（节流 + epoch 复合 + 跨 tick，不可作精确证据）
- `[DriftOnset]` 在**客机收到主机 `PosDriftSync` 包时**才打印（`CoopSessionManager.cs:7277`，每会话一次）。
- 发送有冷却：`AsyncPosAlignCooldownMs=2000ms`、`AsyncSoftPosAlignCooldownMs=8000ms`、每实体 `EntityPosRealignCooldownTicks=180`；`PosAlignLogIntervalMs=30s`。
- `MaxDelta` 是 `_tickPosCache[simTick]` 上 **host 复合样本 − client 复合样本**（同一实体取自其 `ID%60` 子 tick）；打印的 `Pos` 却是客机**当前实时** `e.Position`（应用时，晚于 simTick）。
- 结论：`Tick / MaxDelta / Drifted001 / Pos` **均不是“某 tick 瞬时”量**，不要用其幅度下结论。此前 `0.25 / 51`、`1.45 / 1755` 均已膨胀/错位。

### 3.3 首次分叉处的实体/坐标（参考，含跨 tick 成分）
- 客机 `[DriftOnset]`（197280）：`EntityId=...833062 Sniper Pos=(209.783,299.903) MaxDelta=0.2521 Drifted001=51`。
- 主机诊断 `Host_197280` 同实体：`pos=(209.7559,299.9248)`。
- 差 ≈ **(+0.027, −0.022)**——但**两边不是同一采样口径**：客机 `Pos` 是应用时实时位置，主机是快照/缓存值；同窗口的 `MaxDelta` 才是复合差。故“0.035”不能当精确数值证据。

### 3.4 其他值得关注的点（今晚同样重要）
1. **resync 后很快又漂（用 StateChecksum 的 epoch 窗口）**：每次重载基线后，首个**结束于**该 tick 的 60-tick 窗口分叉：

| 重载基线 tick | 首个分叉的 epoch 结束 tick | Δtick |
|---|---:|---:|
| 197208（初始） | 197400 | +192 |
| 200434 | 200520 | +86 |
| 205738 | 205800 | +62 |
| 208816 | 208980 | +164 |
| 213875 | 214140 | +265 |
| 217981 | 218100 | +119 |
| 220917 | 220980 | +63 |
| 223792 | 223860 | +68 |
| 227744 | 229320 | +1576 |

→ **即便零操作，resync 后也在约 62–265 tick（~2–9s，epoch≈60 tick 粒度）内再次分叉**（最后一次约 52s）。这是“同步本身有问题”的证据；真实起点在各自 epoch 窗口内，可能更早（≤60 tick）。
2. **后期主要靠 IdCollision / MissingOnClient**：ID COUNTER DRIFT 共 **59 次**，delta 分布 `-1×27, +1×18, +2×6, -2×2, +3×2, +4×1, +5×2, +6×1` → 两端实体创建/销毁数量不一致，累积成 id 冲突/丢失（结构性）。
3. **传输层干净**：`Tick gate waiting=0`、`Snapshot chunk byte mismatch=0`、`Version mismatch=0`、`Exception/NullReference=0`；6 条 `[ERROR]` 全部是 2 次 HARD 的摘要+两端 digest。→ 排除门控超时、快照损坏、版本不一致。
4. **快照很大且频繁**：每次 `Broadcasting Snapshot` 约 **1.16MB → 3.57MB → … → 4.13MB（最多 127 chunks）**，随实体增多变大；高 RTT 下导出+传输+双端重载期间，主机在快照 tick 后又跑 ~300–500 tick（如触发 200100 → 重载基线 200434），可能助长“同步后立刻又漂”。
5. **HARD 时全维度分叉**：例 `entities 7652 vs 7602`、`Proj 1 vs 0`、`Aggro 2979 vs 2928`；后一次 `5913 vs 5547`、`1308 vs 932`。

### 3.5 由 3.4 区分的两种 resync 失败假设
- 重载 tick 本身 **校验 MATCH**（快照加载后、被哈希的状态一致），随后几十~几百 tick 才分叉 → **快照“主状态”确实恢复了**，问题更可能是：
  - **(a) 未进入校验的非哈希状态没有真正重置/未随快照同步**（如单位 target-priority、路径/命令队列、behaviour 状态、RNG scope、dormancy/LOD 计时、物理 warm state 等）；
  - **(b) 每-tick 存在真实不确定**（并行物理/帧率耦合等）。
- 区分方法：在重载 tick 对比**校验之外**的状态（paths/targets/orders 等），或跨机分别关 `async`/`workers` 做对照。当前数据**不足以**排除 (b)。

### 3.6 “MATCH + maxDelta”矛盾：已结案（原始日志），及本机机制复现
- **矛盾不存在（原始双机日志直接证明，非 ULP 实验）**：原始脏局 host 日志 `22:31:26.161` 明确是 `SOFT POS DRIFT ... Tick 197280 (Life/Aggro/Entity/Proj/Econ MATCH! CoarseDiff=True)`，**不是 MATCH**。位置分叉与 `MaxDelta`/`DriftOnset` 自洽。之前“197280 MATCH 却有 0.25”系把 197208 的 MATCH 误读到 197280。
- **本机机制复现（仅证明“可行”，非因果证明）**：给一端设 `TABCOOP_HETERO_PHYS_ULP=16`+`TABCOOP_HETERO_MXCSR=ftz`，另一端干净：
  - 第一个 epoch(197280) 两端 `epochStart/slot/mode/count` 完全一致，但 `cacheHash` 不同 → **真实逐实体数值分叉**，非窗口伪影；
  - maxDelta 0.16→0.97→1.87→7.1…，约 4000 tick 后 `HARD DESYNC`（entityDelta 120、Pos/Proj 也分叉）。
  - **注意**：ULP16 是人为放大的扰动，状态/幅度都与真实双机不同，所以这**不能证明**真实双机的根因就是异构浮点；它只提供一个“同构级联”的可控复现器，用于后续测缓解/回归。
- **尚未定论**：真实双机的主因仍可能是异构浮点、异步 tick、网络导致的 tick 缺口、或非哈希状态之一。需在**真机各带 instrumented 构建**复验，并做 ULP 幅度校准（16→1）来对照真实“首次分叉 ~+192 tick”的量级。
- 另：本机纯帧率差（`SIM_EXTRA_TICK_MS/MIN_FRAME_MS`）不产生任何分叉（45/45 epoch 全同），说明**时序/帧率本身**不足以解释分叉。
- **反对“异构浮点”的反证（用户提出，很有力）**：已有另一台比 i5-12500H **先进 4 年多**的机器做双机是**干净**的。若真是 ULP/微架构浮点差异导致，那么与 i5 差异更大的新机器应当更容易漂，而不是不漂；i5-12500H 与 i7-12700H 属**几乎同期发布**，更不太可能产生 ULP 差异。故“异构浮点”作为主因的可能性进一步降低（需用同构建/同存档复核该反证）。
- ULP 幅度注记：现实误差顶多 ~1–2 ULP；`ULP=16` 是为“加速复现机理”而人为放大，**不代表真实量级**。可另做 ULP=1/2 测试：若在有效时长内仍不漂，则基本可排除 ULP 作为主因。
- **新机对照实验（2026-12-02）**：`i5-12500H × Intel Core Ultra 3 205`，两次主客机交换，**完全同步、无漂移**（当时提交疑为 `b700fe7`/`e040aed`≈v0.2.16，版本存在混淆）。
- **决定性对照（2026-12-02，同一二进制 `Build=2026-12-01 22:13:44`、同一 host i5、同一存档、同一 FRP ~120ms）**：
  - 客机 = **Core Ultra 3 205**（旧 precoff 构建，今天）→ **干净**：host 9×`MATCH`，客机 0 `DriftOnset/AsyncPosAlign/HARD`，两端均停 **tick 203734**。
  - 客机 = **i7-12700H**（旧 precoff 构建，12/1）→ **漂**：197280 `SOFT POS DRIFT` → `TRANSIENT` → `HARD`。
  - → **构建、网络、host、存档全部排除；问题在 i7-12700H 那台机器。** 异构浮点也基本排除（微架构差异更大的 Ultra 反而干净；i5/i7 同为 Alder Lake-P）。
  - 结算统计差异（今天客机“被感染居民”+8；上次“杀死感染者”+3）**均非模拟分叉**：今天两端 max tick 都是 203734（客机没有多跑），+8 属**统计/显示口径**；上次 +3 对应客机多跑 4 tick（203852–203855）。
- 当前 HEAD = `d9a62b3`（v0.2.18-6p），工作区另有未提交改动（含 `[PosDump]` 插桩 + 测试包默认开启）。

---

## 4. 已排除的原因（附证据）

| 候选 | 排除依据 |
|---|---|
| 预感知预计算 | 本版默认关闭（`PrecomputeEnabled=False`，`precomp=0/t`），跨机仍漂 |
| 异步 tick 重叠 | `TABCOOP_DISABLE_ASYNC_TICK=1` 跨机仍漂（单机本可复现 async_off 漂） |
| 输入延迟数值/自适应 | 回环手动改 `InputDelayTicks`（主机 3/4、客机 1）不漂 |
| CPU 架构（ULP/舍入） | 另用“先进 4 年”的机器做双机**干净**；两台均为 Intel 12 代 |
| 游戏文件/版本 | 两端 `GameAsm/GameFileVer=1.0.14.29` 一致（朋友仅路径在 `D:\game\222`） |
| JIT/DynamicMethod 懒编译时机 | 同机干净局与跨机脏局的“编译相对 `Entered synced level`”模式完全一致（见 §5） |
| 命令丢失/回放 | 命令带显式 `TargetSimTick`；开局 0 命令；建造/升级/造兵均干净 |
| resync 快照主状态不对称 | `host-reload` 与 `client-loaded` 同 tick digest 逐位一致（pos/coarse/life/aggro/proj/rng/idCounter）；重载 tick 校验 MATCH |
| 可见性/迷雾 | 两端 `ShowFullMap=True`，`explored/visible` 哈希一致 |
| 休眠/LOD 计数、自适应物理迭代 | `zDorm/behSkip` 计数一致；`pIter` 恒定 10 |

---

## 5. 已排除“JIT 懒编译时机”的验证

对比“`Entered synced level` → `Compiled DynamicMethods for Two-Phase Merged Physics`”相对时机：

| 局 | 主机 enter→编译 | 客机 enter→编译 | 结果 |
|---|---|---|---|
| 同机 precoff | 22:15:29→22:15:29 | 22:15:31→22:15:32 | 干净 |
| 同机 off_pw1 | 21:48:38→21:48:39 | 21:48:40→21:48:41 | 干净 |
| **两机脏局** | 22:31:22→22:31:22 | 22:31:14→22:31:15 | **漂** |

→ 干净/脏模式一致，**不是** JIT 预热时机。（这些 `DynamicMethod` 是**模组**用 `System.Reflection.Emit.DynamicMethod` 自己生成的热路径委托，见 `LockstepClock.EnsureMergedPhysicsAccessors()`、`ZombieSimulationLodManager` “zero-reflection delegates”。）

---

## 6. 位置同步（AsyncPosAlign）——经本机复现后判定为“纠正者”而非“制造者”

> **2026-12-02 更新（重要）**：原始双机日志证明 197280 处是真实的 `SOFT POS DRIFT`（仅位置分叉，非 MATCH），所以“首次漂移纯属 AsyncPosAlign 把跨 tick 伪差写回、无中生有”的说法**缺乏证据**。但**仍不能排除**它在后续放大过程中起推波助澜作用。下面保留原推理仅作历史记录。

> 注意：本节结论是**基于代码行为**（会把 delta 写入 `e.Position`），**不是**基于 DriftOnset 的幅度（其幅度不可靠，见 §3.2）。

### 6.1 为什么校验 MATCH 却有“漂移”报告
- 结束于 197280 的窗口 `FullHash`（含 1/100 的 `PosChecksum`）MATCH；但 `DriftOnset` 报 `MaxDelta=0.25`，且打印的 `Pos` 是客机实时位置。→ 两者**口径不同**（epoch 复合窗口 vs 节流+跨 tick 观测），不能直接比。
- 但注意 §3.6 的**未解矛盾**：同一 `_tickPosCache[197280]` 的复合样本差本应为 0，却测到 0.25。这暗示两端的 **epoch 窗口/分桶相位可能未真正对齐**，需 12/2 dump 核实。

### 6.2 校正会写回权威位置（自我制造偏移）
- `ApplyPosCorrection`（`CoopSessionManager.cs` 约 7040+）对每个 `Delta (Dx,Dy)`：
  - `e.Position = newPos; e.LastPosition = newPos; body.LastPositionComputed = newPos; ...`
  - 即把“漂移纠正”**写入权威 `e.Position`（并改 `LastPosition`/物理侧面）**。
- `EnableAsyncPosAlign => EffectiveResyncMode == "async_align"`（默认开启）。
- 方向仅为 **Host→Client**：`CollectClientOwnedActiveUnits`（client→host 反向）要求 `IsMultiFactionActive`，本局单阵营下**不启用**；因此本局相关的是“主机权威位置覆盖客机”这条。

### 6.3 推论
> 若“漂移/Delta”来自跨 tick 或插值比较，那么 AsyncPosAlign 会把这种**非真实误差**写回权威位置，**人为制造真实偏移**并改变周围碰撞/仇恨 → 放大。与用户长期观察“位置同步反而扩大、影响周围单位”一致。

### 6.4 待验证（12/2 双机）
- 两端 `TABCOOP_RESYNC_MODE=strict`（关闭 AsyncPosAlign，不把位置差写回模拟）：
  - 不漂 ⇒ 该反馈路径是主要来源/放大器；
  - 仍漂 ⇒ 回到“每-tick 数值 / 非哈希状态”继续查。
- 静态：确认客户端上报位置字段与主机算 `Delta` 的 **tick 对齐**，验证 delta 是否真的跨 tick / 含移动位移。

---

## 7. 单机 vs 双机对照（为何单机测不出）

- 单机（loopback / 本机 FRP，两实例算力相同）多为干净：同机帧率/时序接近，代码路径相位一致。
- 双机脏局开局帧节奏差约一倍：Perf 采样 `frame` 主机 21.7–26.7ms（≈40fps）vs 客机 11.7–14.4ms（≈75fps）；主机 `FogSync`(ShowFullMap 重设) 570 次 vs 客机 215 次。
- 但“渲染/逻辑是否耦合”尚未定论；与 §6 并存。

### 五组操作矩阵（单机/FRP 结论）
| 操作 | 结果 |
|---|---|
| 纯待机（新进程3min） | 不漂 |
| 只建造 / 只升级 / 只造兵 | 不漂 |
| 仅切索敌（含战斗中切） | 不漂 |
| 只控制单位（移动+攻击+停止+站岗+切索敌） | 漂（pos 先） |
| 只拆除 | 漂（life 先） |
| 移动/站岗+打巨人 | 漂（目标/位置先） |
| 重同步后空转 | **仍漂** |

---

## 8. 独立问题：重同步不能真正收敛

- 每次 auto-resync 后（快照主状态同 tick 逐位一致、重载 tick 校验 MATCH），**零操作仍在约 60–260 tick（最后一次 ~1576）内再次真实分叉**（§3.4 表）。
- 曾尝试在 `GameBridge.PrepareForProgrammaticLoad()` 里加 `ResetAsyncTickState()`（清异步在途/延迟队列）——**未修好**，已保留为防御（无害）。
- 两种可能：**(a) 非哈希运行时状态未重置/未同步**（paths/orders/target-priority/RNG-scope/dormancy 计时/物理 warm state）；**(b) 每-tick 真实不确定**。当前数据不足以区分，需在重载 tick 对比校验外状态，或跨机做 async/workers 对照。

---

## 9. 本版未提交改动（供后续核对/回滚）

> 当前只在工作区/已安装到游戏目录，**未 commit**。

1. `src/TABCoopMod/Core/GameBridge.cs` — `PrepareForProgrammaticLoad()` 开头调用 `Determinism.DeterministicSandboxPatches.ResetAsyncTickState()`（防御，未修好 resync）。
2. `src/TABCoopMod/Testing/TestHarnessConfig.cs`
   - 新增 `EnablePerceptionPrecompute`（`TABCOOP_ENABLE_PERCEPTION_PRECOMPUTE=1` 才开；**默认关**，预计算短路但保留 watcher/demand 日志）。
   - 启动日志新增 `[Perception] PrecomputeEnabled=` 与 `[TestHarness] flags: ...`（含 asyncTickOff/workers/precompEnabled/resyncMode 等，便于每局核对变量）。
3. `src/TABCoopMod/Determinism/LockstepClock.cs` — `PrecomputeForTick` 短路条件最前面加 `!EnablePerceptionPrecompute`（默认不执行预计算，门控断言前的 demand 计数仍更新）。
4. `src/TABCoopMod/Sync/CoopSessionManager.cs` — 新增测试用 `SetInputDelayTicksForTest` / `InputDelayTestOverride`（配合按钮，会话起止复位）。
5. `src/TABCoopMod/UI/ManualSyncButton.cs` — 游戏内新增「延迟: Nt (点击)」按钮（循环 1→4，冻结自适应，仅测试用）。

已打包：`dist/TABCoopMod-v0.2.18-6p-precoff.zip`（含上述 precoff 默认）。

---

## 10. 关键代码/资料位置

- 校验（60-tick epoch）：`StateHasher.IncrementalEpochHasher`（`EpochTicks=60`，`Step` 按 `ID%60` 分桶、`slot==59` finalize）；`CoopSessionManager.OnSimulationTickCompleted`（4260）→ `RunEpochHashAndChecksum`（4923）→ 客机每 epoch `StateChecksumReport`（4984）→ 主机 `VerifyTickChecksum`（6366）。重载时 `_lastCheckedSimTick=-1`（2718）→ `_epochHasher.Reset()`（4935）。
- 位置校验量化：`src/TABCoopMod/Determinism/StateHasher.cs`（`Math.Round(px*100)`；`CoarsePosChecksum` 用 cell）。
- 漂移观测/节流：`CoopSessionManager.cs` — `[DriftOnset]`（7277）、`PosDriftStats`、`AsyncPosAlignCooldownMs=2000`、`AsyncSoftPosAlignCooldownMs=8000`、`EntityPosRealignCooldownTicks=180`、`PosAlignLogIntervalMs=30s`。
- 位置同步/校正：`EnableAsyncPosAlign => EffectiveResyncMode == "async_align"`；`CollectClientOwnedActiveUnits` / `_tickPosCache` / `CacheTickPositions`；应用纠正写 `e.Position`（7040+）。
- JIT/DynamicMethod（已排除）：`LockstepClock.EnsureMergedPhysicsAccessors()`、`ZombieSimulationLodManager.EnsureMeta`。
- 网络/混沌脚本：`scripts/run_chaos_two_instance.ps1`（`-Chaos "latency=..;jitter=..;loss=.."`、`-ClientMinFrameMs/-ClientExtraTickMs`）。
- 测试手册：`docs/07_TESTING_AND_MCP.md`。

---

## 11. 下一步

> 更新（2026-12-02 晚，已复现）：**根因＝渲染帧率/帧节奏**。同一台 Ultra 客机调低画质+关 vsync 跑到 ~55–60fps（主机 ~31fps）后，几乎完全复刻脏局：首分叉 197280、108/111 epoch 分叉、AsyncPosAlign=103；而同一 Ultra 客机 ~21–43fps（不快于主机）时干净。CPU 架构/网络/UDP/远程/i7 全部排除。

1. **定位帧耦合点（最优先）**：在“Ultra 高帧率复现”这套上做二分：
   - `TABCOOP_DISABLE_ASYNC_TICK=1` 跑高帧率 → 若变干净，则根因是**异步 tick 的帧边界/重叠**；
   - `TABCOOP_PARALLEL_WORKERS=1` 再跑 → 排除并行归约；
   - 若仍漂 ⇒ 查每帧写入模拟的路径：`FlushPendingAsyncTick`、`RenderVisualInterpolationPatch.UpdateFrameAlpha`、物理/销毁/`OnStartUpdate` 是否被帧驱动。
2. **缩小触发条件**：在 Ultra 上把客机帧率逐档提高（30/45/60/90fps，用 vsync/限帧/画质），找出“客机比主机快多少开始漂”的阈值；并测“客机≈主机帧率”是否干净。
3. **i7 侧验证**（今晚）：新 `posdump-noudp`，先限 60fps 再 144Hz 无上限；若与 Ultra 规律一致即闭环。
4. **建筑销毁帧耦合**：组友所述“建筑击破后两端销毁时机/可通行性不同步”是一类子问题；本次战斗前已漂，说明另有更底层帧耦合，修完主因后再复核此项。
5. **度量纪律**：`StateChecksum` 是 **60-tick epoch 窗口**，不是瞬时 tick；`DriftOnset/PosDriftStats` 仅参考。
6. **本机 ULP16 复现器**：仅作回归/修复验证用，非因果证据。
7. **结算统计**：`LevelEnded(endTick=T)` 后忽略/回退 `>T` 的统计（非 desync）。

---

## 12. 帧耦合代码审计（2026-12-02）

> 结论：最可能的帧率泄漏点 = **渲染线程的视觉插值临时改写权威 `DXEntity._Position`** 与 **异步模拟在 worker 线程并发运行** 之间的竞态。

- **异步 tick 与渲染并行**：`LockstepClock` 的 `canOverlapAsync`（约 3315–3390）在 `maxTicksThisFrame==1 && !DisableAsyncTick && GameSpeed<=1.05` 时，把本帧“逻辑+物理”交给 `DedicatedSimWorker` 线程，**与主线程 `RenderFrame`/`SetCamera` 同时进行**；`StartFrame`/`FinishFrame` 只做 flush。
- **视觉插值改写权威位置**：`SetCameraVisualPassPatch`（约 4510）在 `SetCamera` 前置 `BeginSetCamera`；`UpdateVisibleCellsVisualPassPatch`（约 4521）在其内调用 `RenderVisualInterpolationPatch.EnterVisualSceneUpdate`（约 4365），用 `_fastSetRawPos` 把 `ent._Position` 临时改成**插值/视觉补偿后的位置**；`SetCamera` 结束时 `ExitVisualSceneUpdate`（约 4487）改回原值。
- **竞态**：`EnterVisualSceneUpdate` **不持有** `DXPhysicWorld.Sync`；而 worker 的物理/AI 会读写 `_Position`。`PublishSnapshot`（约 4191）虽然 `Monitor.TryEnter(DXPhysicWorld.Sync)`，但视觉改写不取同一把锁 → 两个线程可重叠，worker 在“改写窗口”内会读到插值位置。
- **全局可见泄漏**：`InterpolatedPosition` getter 的 patch（约 3930）用**进程级** `_inVisualSceneUpdate` 判断，worker 线程同样命中 → 跨线程。
- **帧率相关幅度**：`UpdateFrameAlpha`（约 4294）用**墙钟 dt** 计算 `_frameInterpAlpha`；FPS 越高，改写越频繁、相位不同 → 与 worker 重叠概率/时刻不同 → 正好解释“客机越快越漂、从第一个 epoch 就漂、空转也漂”。
- **旁证（组友的建筑问题）**：`UpdateSceneObjectParallel` 只处理**本机相机视口内**的实体（注释约 217/6312/7089）→ 渲染帧/视口驱动；建筑被击破后“销毁时机/可通行性”随 FPS 不同，属同一类渲染帧耦合的子表现。
- **测试 A 的预测**：`DISABLE_ASYNC_TICK=1` 让逻辑/物理同步跑在主线程、视觉改写发生在渲染阶段之后 → 若竞态是主因，应**不再漂**（前提是客机仍保持高帧率，否则不能区分）。
- **修复方向（待 A 验证后）**：
  1. 不要用权威 `_Position` 做渲染插值，改为写 `SceneObject`/独立渲染字段；
  2. 或对“视觉改写窗口”和 worker 逻辑/物理加**互斥**（`DXPhysicWorld.Sync` / `DXGame.SyncLogic`），或在 `_asyncTickInFlight` 时跳过视觉投影；
  3. 确认渲染路径不会经插值位置触发 `SetNewCellFor`、建筑销毁、路径/碰撞等模拟变更。
- **测试 A 结果（2026-12-02）**：`asyncTickOff=True` 且 `wait=0`（同步），客机仍 ~38–48fps vs 主机 ~24–25fps，仍从 197280 首分叉、**109/111 epoch 分叉**（host `SOFT=1/TRANSIENT=22/HARD=2`，client `AsyncPosAlign=105`）。→ **异步 worker 竞态排除**。下一验证：测试包 B 关闭**视觉插值**（`TABCOOP_DISABLE_VISUAL_INTERP`）；若干净则确认是“渲染帧临时改写权威 `_Position`/GameTime”。
- **测试 B/C 结果**：关闭视觉插值（B）仍漂；强制单线程 workers=1（C）仍漂。→ 视觉写回、并行物理/寻路均排除。
- **C2 说明**：直接抑制渲染帧实体更新（`UpdateSceneObjectParallel`、`CheckSceneObjectVisibility`）均因 **Eazfuscator 混淆**导致 Harmony 打补丁失败（启动日志 `Skipped patch class`），故 C2 无效、不计入结论。

---

## 13. 帧率差异实测与阈值（2026-12-02）

- **垂直同步、画质设置均已排除**（用户实测）：问题不是 vsync，也不是画质；i7 昨天与本机画质一致仍漂。**确认是帧率差异本身。**
- **干净局实测（本机降画质拉高 fps 后）**：host `[Perf] frame≈34.4ms → 29.1fps`，客机 `≈23.3ms → 42.8fps`（N=110）；客机约 **1.47×** 主机、帧耗时差约 **11ms** → **111/111 epoch 全同、0 drift**。
- **此前漂移局客机帧率**（各自日志均帧）：r7≈46.4fps、r8≈45.1fps、r9≈43.3fps、r10≈42.8fps；对应 host 日志被覆盖，精确均帧缺失（采样点约 24–32fps）→ 漂移局比值大致 **~1.7×–2.2×**。
- 初步结论：**快/慢机帧率比超过约 1.5–1.7×（帧耗时差 ~12–15ms 以上）开始漂**；1.47× 仍干净。需**受控扫帧率**（保留两端日志）精确定位阈值。
- 实操含义：**限制帧率差**（把快的一方限到接近慢的一方，或两端≈30Hz）可作临时规避；根因修复仍需消除“渲染帧影响模拟”的耦合。

### 13.1 帧率扫描记录（按“早期/无尸潮”窗口重算）

> 方法修正：不同步从读档后第一个 epoch(197280) 开始，那时还没尸潮；整局均值混入了尸潮低帧段。应看**早期窗口**（tick 197208–197808）。下表按开局时间配对 host 归档日志与客机日志。

| 开测时间 | 构建 | 主机早期fps | 客机早期fps | 客/主 | 结果 |
|---|---|---|---|---|---|
| 15:11:19 | noudp | 38.8 | 40.6 | 1.05 | 干净 |
| 15:32:03 | noudp | 45.1 | 60.6 | 1.34 | 漂 |
| 15:51:43 | noasync | 34.8 | 55.4 | 1.59 | 漂 |
| 16:05:59 | nointerp | 37.6 | 57.3 | 1.52 | 漂 |
| 16:20:12 | serial | 34.5 | 57.4 | 1.66 | 漂 |
| 16:34:26 | C2(scene补丁失败) | 35.7 | 38.2 | 1.07 | 漂 |
| 16:53:05 | C2v2 | 39.9 | 56.5 | 1.42 | 漂 |
| 16:59:14 | C2v2 | 40.0 | 54.3 | 1.36 | 干净 |
| 17:17:10 | sweep(16:46) | 39.9 | 58.1 | 1.46 | 干净 |
| 17:25:00 | sweep(16:46) | 39.1 | 58.3 | 1.49 | 漂 |
| 17:33:27 | sweep(16:46) | 41.1 | 58.5 | 1.42 | 漂 |

- **重要结论：帧率比不是阈值。** 干净/漂移在比值上大量重叠：`1.05 干净 vs 1.07 漂`；`1.34 漂 vs 1.36/1.46 干净`；`1.66 漂、1.46 干净`。
- **同构建同配置也间歇**：16:46 sweep 构建上，17:17 干净、17:25 与 17:33 **两次都漂**，而三局早期帧率几乎相同（host ~40、客机 ~58fps）→ **结果是概率性/间歇性的，单次干净不能证明修复**。高帧率客机更常漂，但不是必然。
- **所有漂移局都从 197280（读档后第一个 epoch）开始**，干净局全程不漂。→ 触发点在**进入关卡/最初 ~72 tick 的帧↔tick 相位**（可能是某次瞬时帧/tick 交错），而非稳定帧率比。
- 下一步：固定同一构建/存档/画质，**重复同一条件多局**测抖动率；并对比漂/不漂两局在**进入关卡头 1–2 秒**的帧耗时、进入 tick、相位。

### 13.2 画质设置是否直接影响模拟（2026-12-02 代码排查）
- `TextureQuality` 仅映射到 `DXAtlas.Quality`（贴图集分辨率，纯视觉），全工程仅设置菜单读写。
- 阴影/细节质量是渲染项；`HighPerformanceTiming` 切换后台物理/GameTime 线程，但确定性模式下 `LoadPhysics/LoadPhysicsOld` 被屏蔽 → 不生效。
- 迷雾/可见性已被 `FogAndWatcherSyncPatch` 解耦（CMapWatcher 立即揭示、ZXBehaviour watch 门控改确定性 `ShowFullMap+CoarseGrid`、Zombie 忽略本地 `FogEnabled`），且测试强制 `ShowFullMap=True`。
- 结论：**未发现画质数值直接影响模拟的路径**；“同画质同步/不同画质漂”更可能是**帧节奏/抖动/相位**被画质间接改变（即使平均 FPS 相近），与“间歇性、都从 197280 开始”一致。
- 待验证：记录每局两端**具体画质各项**；做“客机画质高于主机”的反向不对称测试；确认 i7 与本机画质是否一致。

### 13.3 根因：植被质量(GrassQuality) 改变 InitLevel 的确定性 RNG（2026-12-02）
- 用户 15 轮矩阵：**植被质量一致→同步；不一致→明显漂**（含 low vs verylow；9 测两次都漂；其余单项一致均同步）。植被以外的单项（阴影/贴图/捕捉）单独不一致基本不漂。→ **植被质量有决定性影响**。
- 代码定位（`ZXMapDrawer` 的 `#=z0Pkwp_k=(DXLevel)`，`InitLevel` 期间运行）：
  - `grassQuality = ZXGameConfiguration.GrassQuality`；非 VeryLow 时按质量决定每格草数量：
    - High: `max(0, Random.Next(3,8)-2)`；Medium: `max(0, Random.Next(0,7)-2)`；Low: `max(0, Random.Next(0,3)-2)`。
  - 每株草 `TemplateGrassHerb.CreateInstance(Random)` + `GetRandom(...,Random)`，**消耗 `ZXMapDrawer` 的确定性 `DXRandom` 流次数随质量变化**；草实为装饰(`PhysicsDisabled`，进 `ExtraEntities`)。
- 机制：**图形设置(植被质量)改变了地图初始化消耗的确定性随机数**；两端质量不同→初始化后 RNG/装饰状态不同→第一个受随机影响的模拟 tick 起分叉。草不进位置哈希→读档瞬间 197208 仍 MATCH，197280 首漂，完全吻合。
- 修复方向：(1) 联机确定性下**强制统一 GrassQuality**（InitLevel 前后设置/还原）；(2) 让草地 RNG 消耗与画质无关；(3) 同步主机 GrassQuality 给客机。
- **验证结果（2026-12-02 20:01，grassverylow 包）**：把 `ZXGameConfiguration.GrassQuality` 的 getter 强制返回 `VeryLow`（两端植被设置**故意不一致**）→ **36/36 epoch 全同、0 mismatch、无任何 drift**。→ **确认植被质量是根因**（经 `InitLevel` 草地生成的确定性 RNG）；也极可能是最初 i7 跨机不同步的根因（其植被设置未确认一致）。
- 最终修复建议：仅联机/确定性模式下强制 `GrassQuality=VeryLow`（单机保留玩家设置）；或直接全局强制（用户反馈 VeryLow 无明显画面影响）。
- **“独立随机流”修法（2026-12-02 实现，待双机验证）**：`DXRandomCtorPatch` 给每个 `new DXRandom()` 用共享的 `_seedCounter` 播种，且 `IsSimConstruction()` 在 `LoadingLevel && !onMain`（地图绘制 worker）为真 → 草地数量（质量）会推进模拟种子计数器，污染之后实体的 `Random` 种子。改为：`InMapDrawer` 时用独立 `_mapDrawSeedCounter`（不碰模拟计数器），并默认不强制 VeryLow（草照常按画质生成）。若双机验证干净 ⇒ 即为保留原生行为的修复。

---

## 14. 定稿：根因与当前修复（2026-12-02）

### 14.1 根因
**植被质量（GrassQuality）不一致会导致联机不同步。** `ZXMapDrawer` 在 `InitLevel` 生成草地时按 `GrassQuality` 决定每格草数量（High/Medium/Low 不同），从而改变地图初始化阶段消耗的确定性 RNG（`ZXMapDrawer.Random`、实体内 `DXRandom` 的播种、`DXRandom.Global` 抽取），并影响之后的地图对象/实体状态。两端植被设置不同 → 初始化随机/装饰状态不同 → 从读档后第一个 epoch（约 197280）开始分叉。草是视觉装饰（不进位置哈希），所以读档瞬间的即时校验仍 MATCH，随后才漂。

### 14.2 当前实现（可用版，偏粗暴）
- 新增 `src/TABCoopMod/Determinism/GrassQualityDeterminismPatch.cs`：Harmony Prefix 打在 `ZXGameConfiguration.GrassQuality` 的 getter 上，**始终返回 `VeryLow`**（`TABCOOP_FORCE_GRASS_VERYLOW=0` 可关闭）。
- 效果：`VeryLow` 时地图绘制**跳过整段草地生成** → 不再消耗该部分 RNG、不再创建草地实体 → 两端必然一致。
- 验证：两端**植被设置故意不一致**，空转 → **36/36 epoch 全同、0 分叉**；后续多次测试肉眼无可不同步。
- 代价：**全局**生效（单机也不显示草）；用户确认 VeryLow 对画面无明显影响。
- 包：`dist/TABCoopMod-v0.2.18-6p-grassverylow-final.zip`（SHA256 `EB8FC1F364…`）。

### 14.3 曾尝试但不足的“更优雅”方案（记录以免重复）
- 让地图绘制用独立 RNG：新增 `_mapDrawGlobalRandom` 并在 `DXRandom_Global_Prefix` 对 `InMapDrawer` 返回它；`DXRandomCtorPatch` 在 `InMapDrawer` 用独立 `_mapDrawSeedCounter`。**结果：仍漂（14–15/15 分叉）**，说明植被质量的影响不止这几处（还有 `ZXMapDrawer.Random` 在草→矿之间共享、实体创建顺序等）。
- 同步主机 GrassQuality：**不实用**（游戏内改植被质量需重启，客机不便同步）。

### 14.4 后续（等其它问题都解决后再考虑优化）
- 首选仍是“完全隔离/确定性化地图装饰 RNG”，但当前判断不现实（影响点分散、方法混淆难 patch）。
- 次优：把强制 `VeryLow` **只在联机/确定性模式下生效**（单机保留草），需可靠处理 InitLevel 加载期门控时序。
- 现状定位：**“能用就行”**，先保证联机同步；优化留待以后。

### 14.5 附带结论（最初 i7 跨机不同步）
最初 i7 与本机画质不一致（尤其植被）很可能就是其不同步的根因；统一植被质量（VeryLow）应能解决。

### 14.6 涉及改动（工作区，未提交）
- 新增 `src/TABCoopMod/Determinism/GrassQualityDeterminismPatch.cs`（最终修复：getter 强制 VeryLow）。
- `src/TABCoopMod/Determinism/DXRandomCtorPatch.cs`：新增 `_mapDrawSeedCounter`（InMapDrawer 独立播种；当前被 VeryLow 覆盖，属防御/后续优化）。
- `src/TABCoopMod/Determinism/LockstepClock.cs`：新增 `_mapDrawGlobalRandom` / `GetMapDrawGlobalRandom()`、`DXRandom_Global_Prefix` 的 `InMapDrawer` 分支、`ResetSyncedRandomStreamsForInitLevel` 重置它（同上，防御/后续优化）。
