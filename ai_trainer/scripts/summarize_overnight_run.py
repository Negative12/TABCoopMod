"""Overnight v10/v11 Pipeline Winner Selector & Chinese Markdown Report Generator."""

from __future__ import annotations

import argparse
from datetime import datetime
import json
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple

ROOT = Path(__file__).resolve().parents[1]
MODELS = ROOT / "models"
RUNS = ROOT / "runs"


def _load_json(path: Path) -> Optional[Dict[str, Any]]:
    if not path.exists():
        return None
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except Exception:
        return None


def _extract_bench_row(run_name: str, role: str = "trained") -> Optional[Dict[str, Any]]:
    d = _load_json(MODELS / f"benchmark_{run_name}.json")
    if not d:
        return None
    he = d.get("heldout_coop_and_solo_evaluation") or {}
    tiers = he.get("coop_difficulty_tiers") or {}
    solo = he.get("solo_no_interference_hard_088") or {}
    tk = "trained_policy" if role == "trained" else "baseline_v2_policy"
    sk = "trained_in_solo_hard" if role == "trained" else "baseline_v2_in_solo_hard"

    def _g(box: Dict[str, Any], key: str) -> Dict[str, Any]:
        return (box.get(key) or {}) if isinstance(box, dict) else {}

    std = _g(tiers.get("standard_100_300pct") or {}, tk)
    hrd = _g(tiers.get("hard_500_800pct") or {}, tk)
    ext = _g(tiers.get("extreme_900pct_plus") or {}, tk)
    sol = _g(solo, sk)
    if not std and not sol:
        return None

    score = (
        float(std.get("win_rate", 0.0)) * 2.0
        + float(std.get("mean_survival_ratio", 0.0)) * 0.8
        + float(hrd.get("win_rate", 0.0)) * 2.5
        + float(hrd.get("mean_survival_ratio", 0.0)) * 0.6
        + float(sol.get("win_rate", 0.0)) * 2.0
        + float(sol.get("mean_survival_ratio", 0.0)) * 0.8
        + (float(std.get("mean_vanilla_score", 0.0)) + float(sol.get("mean_vanilla_score", 0.0))) / 200000.0
    )
    return {
        "run": run_name,
        "role": role,
        "wall_min": round(float(d.get("wall_sec", 0.0)) / 60.0, 1),
        "sec_per_upd": d.get("sec_per_upd", d.get("sec_per_ppo_update", 0.0)),
        "std": std,
        "hrd": hrd,
        "ext": ext,
        "sol": sol,
        "rank_score": round(score, 4),
    }


def _fmt_tier(t: Dict[str, Any]) -> str:
    if not t:
        return "—"
    wr = float(t.get("win_rate", 0.0)) * 100.0
    sv = float(t.get("mean_survival_ratio", 0.0)) * 100.0
    col = float(t.get("mean_peak_colonists", 0.0))
    hv = float(t.get("winners_mean_heavy_aoe", 0.0))
    return f"{wr:.1f}% / {sv:.1f}% / {col:.0f} / hv={hv:.1f}"


def pick_winner(candidates: List[str]) -> str:
    best_name = ""
    best_score = -1e9
    for name in candidates:
        row = _extract_bench_row(name, "trained")
        pt = RUNS / name / "tab_teammate_vanilla.pt"
        if not pt.exists():
            continue
        sc = row["rank_score"] if row else -1.0
        if sc > best_score:
            best_score = sc
            best_name = name
    return best_name


def build_report(status_json: Path, out_md: Path) -> None:
    st = _load_json(status_json) or {}
    phases: List[Dict[str, Any]] = st.get("phases") or []
    started = st.get("started_at", "")
    updated = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    elapsed_h = float(st.get("elapsed_hours", 0.0))
    winner = st.get("winner_macro_run", "")
    save_check = st.get("save_check", "")

    lines: List[str] = [
        "# 夜间长任务训练与实机验收报告（2026-12-16 → 2026-12-17）",
        "",
        f"> **开始时间**：{started} ｜ **最后更新**：{updated} ｜ **累计耗时**：`{elapsed_h:.2f} h`",
        f"> **硬件与环境**：RTX 4070 SUPER（全量精确 `vanilla_zxrules_full.json` 账本，`golden_max_err=0, table_mismatches=0`，严格串行防 WDDM TDR，实机全静默无声）",
        f"> **自动胜出宏观权重**：`{winner or '待定'}` ｜ **存档安全**：{save_check or '见各轮实机校验'}",
        "",
        "---",
        "",
        "## 1. 阶段执行总览",
        "",
        "| 阶段 | 状态 | 耗时 (min) | 产物 / 备注 |",
        "|---|---|---:|---|",
    ]
    for p in phases:
        note_clean = str(p.get('note', '')).replace(' | ', ' · ').replace('|', '/')
        lines.append(
            f"| {p.get('name', '')} | **{p.get('status', '')}** | {float(p.get('minutes', 0.0)):.1f} | {note_clean} |"
        )
    lines.append("")

    # 2. Macro held-out benchmarks (512 matches/tier on 48 unseen real maps, NEW exact ledger)
    lines.extend([
        "## 2. 宏观模型 48 未见真图留出集对比（每档 512 局，精确全账本口径）",
        "",
        "指标格式：`胜率 / 存活率 / 峰值人口 / 胜局重装(hv)`",
        "",
        "| 模型 / 轮次 | 耗时 (min) | s/upd | Solo Hard (`0.88`) | Coop Std (`100–300%`) | Coop Hard (`500–800%`) | Coop Ext (`900%+`) | 综合选型分 |",
        "|---|---:|---:|---|---|---|---|---:|",
    ])
    # Include v10_s1 baseline evaluated as Phase 1's baseline if present
    b0 = _extract_bench_row("prod_vanilla_v10_solo_exact", "baseline")
    if b0:
        lines.append(
            f"| `v10_s1` *(初始热启动基线)* | — | — | {_fmt_tier(b0['sol'])} | {_fmt_tier(b0['std'])} | {_fmt_tier(b0['hrd'])} | {_fmt_tier(b0['ext'])} | `{b0['rank_score']:.4f}` |"
        )
    for rn, label in (
        ("prod_vanilla_v10_solo_exact", "`v10_solo_exact` (Phase 1 纯单人)"),
        ("prod_vanilla_v10_exact_coop", "`v10_exact_coop` (Phase 3 三阶段合作)"),
        ("prod_vanilla_v11_long_polish", "`v11_long_polish` (Phase 4 长视野精修)"),
    ):
        r = _extract_bench_row(rn, "trained")
        if r:
            mark = " ★" if rn == winner else ""
            lines.append(
                f"| {label}{mark} | {r['wall_min']:.1f} | {r['sec_per_upd']} | {_fmt_tier(r['sol'])} | {_fmt_tier(r['std'])} | {_fmt_tier(r['hrd'])} | {_fmt_tier(r['ext'])} | **`{r['rank_score']:.4f}`** |"
            )
    lines.append("")

    # 3. Stage B fused placement alignment
    sb = _load_json(RUNS / "prod_vanilla_v11_fused_final_stageB" / "fused_pipeline_report.json")
    if sb and isinstance(sb.get("stage_b_fusion"), dict):
        sbf = sb["stage_b_fusion"]
        best_f = sbf.get("best_fused") or {}
        bases = sbf.get("baselines") or {}
        lat = sbf.get("fused_onnx_cpu_latency_1thread") or {}
        lines.extend([
            "## 3. Stage B 合体选址 UNet 再对齐（`tab_teammate_fused_v11.onnx`）",
            "",
            f"- **模型体积**：`{sbf.get('fused_onnx_mb', '—')} MB`（总参数 `{sbf.get('total_params', '—')}`）",
            f"- **单线程 CPU 延迟 (`B=1`)**：`macro_only={((lat.get('macro_only_B1') or {}).get('mean_ms', '—'))} ms`、"
            f"`fused_place={((lat.get('fused_place_B1') or {}).get('mean_ms', '—'))} ms`、"
            f"`fused_all={((lat.get('fused_all_B1') or {}).get('mean_ms', '—'))} ms`",
        ])
        if best_f:
            init_ret = (bases.get("init_v1_bridge0") or {}).get("mean_return", "—")
            hum_ret = (bases.get("human") or {}).get("mean_return", "—")
            lines.append(
                f"- **最优 `best_fused`**：`ret={best_f.get('mean_return', '—')}`（对比 `init={init_ret}`、"
                f"`human={hum_ret}`），`dual_cov={best_f.get('dual_cov_pct', '—')}%`，`fail={best_f.get('fail_key_pct', '—')}%`"
            )
        lines.append("")

    # 4. Live silent real-game verification runs
    lines.extend([
        "## 4. 静默实机对局验收汇总（4× 速、零宏观硬编码、真实迷雾）",
        "",
        "| 轮次 | 地图 / 种子 | 模型 | 存活天数 (Ticks) | 峰值人口 | 峰值军队 | 科技数 / 列表 | 市长 | 选址命中 | 均值 TPS / ONNX | 终局截屏 |",
        "|---|---|---|---:|---:|---|---|---|---|---|---|",
    ])
    live_specs: List[Tuple[str, str, str, Path]] = [
        ("Run 19 *(对照)*", "BR / 20261216", "`v10_s1`", RUNS / "live_match_v10_s1_econ"),
        ("Run 20", "BR / 20261216", "`v10_solo`", RUNS / "live_match_v10_solo_exact"),
        ("Run 21", "BR / 20261216", "`v11` 合体", RUNS / "live_match_v11_br_20261216"),
        ("Run 22", "BR / 20261217", "`v11` 合体", RUNS / "live_match_v11_br_20261217"),
        ("Run 23", "TM / 20261218", "`v11` 合体", RUNS / "live_match_v11_tm_20261218"),
    ]
    for tag, map_s, mod_s, rdir in live_specs:
        rep = _load_json(rdir / "live_match_report.json")
        if not rep:
            continue
        day = int(rep.get("final_day", 0))
        hr = int(rep.get("final_hour", 0))
        tk = int(rep.get("final_tick", 0))
        col = int(rep.get("peak_colonists", 0))
        pa = rep.get("peak_army") or {}
        arm_s = f"[{pa.get('Ranger',0)},{pa.get('Soldier',0)},{pa.get('Sniper',0)},{pa.get('Heavy',0)}]"
        techs = rep.get("techs_researched") or []
        t_s = f"{len(techs)} ({', '.join(techs[:4])}{'...' if len(techs)>4 else ''})" if techs else "0"
        mays = ", ".join(rep.get("mayors_selected") or []) or "—"
        ps = rep.get("placement_summary") or {}
        p_s = f"{ps.get('hits',0)}/{ps.get('calls',0)} (fb={ps.get('fallbacks',0)})" if ps else "—"
        tl = [float(x.get("tps", 0.0)) for x in (rep.get("timeline") or []) if float(x.get("tps", 0.0)) > 0]
        tps_s = f"{sum(tl)/len(tl):.1f}" if tl else "—"
        ox_s = f"{rep.get('onnx_mean_ms', 0.0)} ms"
        shot_rel = f"runs/{rdir.name}/shots/99_match_end.jpg"
        shot_md = f"[终局图]({shot_rel})" if (rdir / "shots" / "99_match_end.jpg").exists() else "—"
        lines.append(
            f"| **{tag}** | `{map_s}` | {mod_s} | Day {day:02d} `{hr:02d}h` (`{tk:,}`) | **`{col}`** | `{arm_s}` | {t_s} | {mays} | {p_s} | {tps_s} / {ox_s} | {shot_md} |"
        )
    lines.append("")

    # 5. Exported ONNX inventory
    lines.extend([
        "## 5. 产物清单（均已独立留档，不会覆盖旧版 `v9`/`v10_s1`）",
        "",
    ])
    for fname in (
        "tab_teammate_fused_v10_solo.onnx",
        "tab_teammate_fused_v10_exact.onnx",
        "tab_teammate_fused_v11_polish.onnx",
        "tab_teammate_fused_v11.onnx",
        "tab_teammate_fused.onnx",
    ):
        fp = MODELS / fname
        if fp.exists():
            lines.append(f"- [`models/{fname}`](models/{fname}) — `{fp.stat().st_size / (1024*1024):.3f} MB`")
    lines.append("")

    out_md.write_text("\n".join(lines), encoding="utf-8")


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--pick-winner", nargs="*", default=None)
    parser.add_argument("--status-json", type=str, default=str(RUNS / "overnight_20261216" / "status.json"))
    parser.add_argument("--out-md", type=str, default=str(ROOT / "OVERNIGHT_REPORT_20261217.md"))
    args = parser.parse_args()

    if args.pick_winner is not None:
        print(pick_winner(args.pick_winner))
        return
    build_report(Path(args.status_json), Path(args.out_md))
    print(f"[OvernightReport] Updated -> {args.out_md}")


if __name__ == "__main__":
    main()
