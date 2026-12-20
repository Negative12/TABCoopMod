# 夜间长任务训练与实机验收报告（2026-12-16 → 2026-12-17）

> **开始时间**：2026-12-16 23:22:03 ｜ **最后更新**：2026-12-17 08:13:24 ｜ **累计耗时**：`8.83 h`
> **硬件与环境**：RTX 4070 SUPER（全量精确 `vanilla_zxrules_full.json` 账本，`golden_max_err=0, table_mismatches=0`，严格串行防 WDDM TDR，实机全静默无声）
> **自动胜出宏观权重**：`prod_vanilla_v11_long_polish` ｜ **存档安全**：32/32 intact (restored=0)

---

## 1. 阶段执行总览

| 阶段 | 状态 | 耗时 (min) | 产物 / 备注 |
|---|---|---:|---|
| Phase 0: 预检与存档备份 | **DONE** | 0.0 | backup=32 saves, audit_exit=0 |
| Phase 1: v10_solo_exact (140xH160 纯单人) | **DONE** | 93.8 | exit=0, log=phase1_solo.log |
| Phase 2: Run 20 实机 (BR/20261216) | **DONE** | 5.3 | Day 17 11h · col=182 · techs=5 · levelEnded (endStatus=2) |
| Phase 3: v10_exact_coop (255xH160 三阶段合作) | **DONE** | 198.6 | exit=0, ~45.6s/upd |
| Phase 4: v11_long_polish (240xH160 整局精修) | **DONE** | 191.5 | exit=0, gamma=0.9985 |
| Phase 5: Stage B 合体选址对齐 (360 updates) | **DONE** | 26.5 | winner=prod_vanilla_v11_long_polish, exit=0 |
| Phase 6a: Run 21 实机 (BR/20261216) | **DONE** | 5.3 | Day 17 09h · col=152 · techs=2 · levelEnded (endStatus=2) |
| Phase 6b: Run 22 实机 (BR/20261217) | **DONE** | 5.3 | Day 17 15h · col=142 · techs=0 · levelEnded (endStatus=2) |
| Phase 6c: Run 23 实机 (TM/20261218) | **DONE** | 3.5 | Day 10 08h · col=138 · techs=1 · levelEnded (endStatus=2) |

## 2. 宏观模型 48 未见真图留出集对比（每档 512 局，精确全账本口径）

指标格式：`胜率 / 存活率 / 峰值人口 / 胜局重装(hv)`

| 模型 / 轮次 | 耗时 (min) | s/upd | Solo Hard (`0.88`) | Coop Std (`100–300%`) | Coop Hard (`500–800%`) | Coop Ext (`900%+`) | 综合选型分 |
|---|---:|---:|---|---|---|---|---:|
| `v10_s1` *(初始热启动基线)* | — | — | 0.0% / 36.4% / 258 / hv=0.0 | 0.0% / 42.5% / 262 / hv=0.0 | 0.0% / 31.5% / 200 / hv=0.0 | 0.0% / 28.4% / 174 / hv=0.0 | `0.8386` |
| `v10_solo_exact` (Phase 1 纯单人) | 93.7 | 35.88 | 2.1% / 37.4% / 236 / hv=6.5 | 1.0% / 42.8% / 230 / hv=0.8 | 0.0% / 29.4% / 120 / hv=0.0 | 0.2% / 26.7% / 88 / hv=0.0 | **`0.9037`** |
| `v10_exact_coop` (Phase 3 三阶段合作) | 198.6 | 43.95 | 5.3% / 52.7% / 545 / hv=1.3 | 9.4% / 56.6% / 561 / hv=2.9 | 2.9% / 43.8% / 382 / hv=0.1 | 2.5% / 35.6% / 273 / hv=0.5 | **`1.5521`** |
| `v11_long_polish` (Phase 4 长视野精修) ★ | 191.5 | 44.61 | 6.2% / 55.4% / 523 / hv=0.6 | 12.1% / 58.3% / 555 / hv=0.7 | 2.3% / 43.6% / 345 / hv=0.8 | 2.1% / 37.8% / 298 / hv=0.3 | **`1.6557`** |

## 3. Stage B 合体选址 UNet 再对齐（`tab_teammate_fused_v11.onnx`）

- **模型体积**：`3.709 MB`（总参数 `925842`）
- **单线程 CPU 延迟 (`B=1`)**：`macro_only=1.838 ms`、`fused_place=1.886 ms`、`fused_all=1.906 ms`
- **最优 `best_fused`**：`ret=118.809`（对比 `init=117.312`、`human=112.278`），`dual_cov=93.45%`，`fail=0.0%`

## 4. 静默实机对局验收汇总（4× 速、零宏观硬编码、真实迷雾）

| 轮次 | 地图 / 种子 | 模型 | 存活天数 (Ticks) | 峰值人口 | 峰值军队 | 科技数 / 列表 | 市长 | 选址命中 | 均值 TPS / ONNX | 终局截屏 |
|---|---|---|---:|---:|---|---|---|---|---|---|
| **Run 19 *(对照)*** | `BR / 20261216` | `v10_s1` | Day 17 `19h` (`32,025`) | **`234`** | `[4,1,0,0]` | 5 (D6:TechFarms, D7:TechWoodHouse, D9:TechMarket, D10:TechSniper...) | D2:Mayor_002, D11:Mayor_034 | 71/71 (fb=0) | 110.7 / 3.156 ms | [终局图](runs/live_match_v10_s1_econ/shots/99_match_end.jpg) |
| **Run 20** | `BR / 20261216` | `v10_solo` | Day 17 `11h` (`31,498`) | **`182`** | `[4,1,0,0]` | 5 (D10:TechFarms, D12:TechWoodHouse, D13:TechMarket, D14:TechSniper...) | D6:Mayor_002 | 55/55 (fb=0) | 102.9 / 3.048 ms | [终局图](runs/live_match_v10_solo_exact/shots/99_match_end.jpg) |
| **Run 21** | `BR / 20261216` | `v11` 合体 | Day 17 `09h` (`31,345`) | **`152`** | `[4,1,0,0]` | 2 (D13:TechFarms, D14:TechWoodHouse) | D11:Mayor_002 | 74/74 (fb=0) | 109.2 / 3.012 ms | [终局图](runs/live_match_v11_br_20261216/shots/99_match_end.jpg) |
| **Run 22** | `BR / 20261217` | `v11` 合体 | Day 17 `15h` (`31,763`) | **`142`** | `[7,1,0,0]` | 0 | D9:Mayor_002 | 78/78 (fb=0) | 108.3 / 3.068 ms | [终局图](runs/live_match_v11_br_20261217/shots/99_match_end.jpg) |
| **Run 23** | `TM / 20261218` | `v11` 合体 | Day 10 `08h` (`18,628`) | **`138`** | `[4,1,0,0]` | 1 (D9:TechFarms) | D4:Mayor_002 | 58/58 (fb=0) | 92.6 / 3.074 ms | [终局图](runs/live_match_v11_tm_20261218/shots/99_match_end.jpg) |

## 5. 产物清单（均已独立留档，不会覆盖旧版 `v9`/`v10_s1`）

- [`models/tab_teammate_fused_v10_solo.onnx`](models/tab_teammate_fused_v10_solo.onnx) — `3.709 MB`
- [`models/tab_teammate_fused_v10_exact.onnx`](models/tab_teammate_fused_v10_exact.onnx) — `3.709 MB`
- [`models/tab_teammate_fused_v11_polish.onnx`](models/tab_teammate_fused_v11_polish.onnx) — `3.709 MB`
- [`models/tab_teammate_fused_v11.onnx`](models/tab_teammate_fused_v11.onnx) — `3.709 MB`
- [`models/tab_teammate_fused.onnx`](models/tab_teammate_fused.onnx) — `3.709 MB`
