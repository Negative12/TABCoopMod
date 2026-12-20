"""Batch-solves pure static-terrain `OracleBlueprint`s across all 239 real `.tabmap.bin` maps.

Strictly preserves the exact 191 train / 48 held-out test split from `real_test_graphs.npz`
via `placement_dataset._sig_from_npz` / `_sig_from_snap` (zero map leakage across macro and
spatial models). Also renders diverse held-out PNG previews (and optional live-match snapshot
preview such as `BR/20261217`) for visual review prior to Stage B2 training.
"""

from __future__ import annotations

import argparse
from collections import Counter, defaultdict
from concurrent.futures import ProcessPoolExecutor
import json
import os
from pathlib import Path
import sys
import time
from typing import Dict, List, Optional, Tuple
import numpy as np

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from tab_ai_prep.map_schema import THEME_NAMES, read_tabmap_bin
from tab_ai_prep.oracle_blueprint import (
    MasterBlueprint,
    load_blueprint_at,
    pack_blueprints_to_npz,
    render_blueprint_png,
    solve_oracle_blueprint,
)
from tab_ai_prep.placement_dataset import _sig_from_npz, _sig_from_snap


def _agg_metrics(rows: List[Dict[str, float]]) -> Dict[str, float]:
    if not rows:
        return {"count": 0}
    keys = [
        "n_cities",
        "n_warehouses",
        "n_farms",
        "t1_houses",
        "t1_grass_pct",
        "total_dual_houses",
        "total_single_houses",
        "total_gold_8h",
        "total_food_prod",
        "total_sust_pop",
        "t1_wall_segs",
        "t1_wall_tiles",
        "t1_sealed_1x",
        "t1_sealed_loc",
        "t2_wall_segs",
        "t2_wall_tiles",
        "t2_sealed_loc",
        "grass_ratio_pct",
        "solve_ms",
    ]
    out: Dict[str, float] = {"count": len(rows)}
    for k in keys:
        vals = [float(r.get(k, 0.0)) for r in rows]
        out[k] = round(float(np.mean(vals)), 2)
    return out


def _select_diverse_previews(
    test_candidates: List[Tuple[int, Path, int, int, int, MasterBlueprint]],
    n_previews: int = 6,
) -> List[Tuple[int, Path, int, int, int, MasterBlueprint]]:
    """Selects diverse held-out blueprints covering 1P/2P/3P and distinct themes (BR/TM/AL/DS/FA/VO)."""
    # Tuple: (map_idx, path, cc_index, n_ccs, theme_id, bp)
    # Cover all 6 distinct themes and 1P / 2P / 3P across the exact 48 held-out test maps
    desired_slots = [
        (1, "BR"),
        (1, "VO"),
        (2, "FA"),
        (2, "TM"),
        (3, "DS"),
        (3, "AL"),
    ]
    chosen: List[Tuple[int, Path, int, int, int, MasterBlueprint]] = []
    used_maps = set()
    used_themes = set()

    def _quality_key(item: Tuple[int, Path, int, int, int, MasterBlueprint]) -> Tuple[int, int, float]:
        bp = item[5]
        s = bp.summary
        # Prefer cc_index=0, valid T1 city, good mix (high dual houses)
        return (
            1 if item[2] == 0 else 0,
            1 if s.get("t1_houses", 0.0) >= 25 else 0,
            float(s.get("t1_sealed_1x", 0.0)) * 50.0 + float(s.get("total_dual_houses", 0.0)),
        )

    for want_p, want_theme in desired_slots:
        pool = [
            c for c in test_candidates
            if c[0] not in used_maps and c[3] == want_p and THEME_NAMES.get(c[4], "") == want_theme
        ]
        if not pool:
            # Relax theme first while keeping player count & avoiding duplicate themes
            pool = [
                c for c in test_candidates
                if c[0] not in used_maps and c[3] == want_p and c[4] not in used_themes
            ]
        if not pool:
            # Relax player count while keeping desired theme
            pool = [
                c for c in test_candidates
                if c[0] not in used_maps and THEME_NAMES.get(c[4], "") == want_theme
            ]
        if pool:
            pool.sort(key=_quality_key, reverse=True)
            pick = pool[0]
            chosen.append(pick)
            used_maps.add(pick[0])
            used_themes.add(pick[4])
            if len(chosen) >= n_previews:
                break

    # Fill any remaining slots if fewer than n_previews
    if len(chosen) < n_previews:
        rest = [c for c in test_candidates if c[0] not in used_maps]
        rest.sort(key=_quality_key, reverse=True)
        for c in rest:
            chosen.append(c)
            used_maps.add(c[0])
            if len(chosen) >= n_previews:
                break

    # Also ensure at least one unsealed wide-open map (if any exists) is included for honest inspection
    if chosen and all(c[5].summary.get("t1_sealed_1x", 0.0) >= 0.5 for c in chosen):
        unsealed = [c for c in test_candidates if c[0] not in used_maps and c[2] == 0 and c[5].summary.get("t1_sealed_1x", 0.0) < 0.5]
        if unsealed:
            unsealed.sort(key=lambda c: float(c[5].summary.get("total_dual_houses", 0.0)), reverse=True)
            chosen.append(unsealed[0])

    return chosen


def _solve_one_map(task: Tuple[int, str, bool, str]) -> Tuple[int, str, bool, int, int, List[MasterBlueprint]]:
    import torch
    idx, path_str, is_test, device = task
    if device == "cpu":
        torch.set_num_threads(2)
    snap = read_tabmap_bin(path_str)
    n_ccs = max(1, len(snap.command_centers))
    bps = [solve_oracle_blueprint(snap, cc_index=ci, device=device) for ci in range(n_ccs)]
    return idx, path_str, is_test, n_ccs, int(snap.theme_id), bps


def _solve_one_slot(task: Tuple[int, str, int, bool, str]) -> Tuple[int, int, str, bool, int, int, MasterBlueprint]:
    import torch
    idx, path_str, ci, is_test, device = task
    if device == "cpu":
        torch.set_num_threads(2)
    snap = read_tabmap_bin(path_str)
    n_ccs = max(1, len(snap.command_centers))
    bp = solve_oracle_blueprint(snap, cc_index=ci, device=device)
    return idx, ci, path_str, is_test, n_ccs, int(snap.theme_id), bp


def main() -> None:
    ap = argparse.ArgumentParser(description="Build OracleBlueprint cache for all real TAB maps.")
    ap.add_argument("--real-maps-dir", type=Path, default=ROOT / "data" / "real_maps")
    ap.add_argument("--ref-test-graphs", type=Path, default=ROOT / "data" / "real_test_graphs.npz")
    ap.add_argument("--out-npz", type=Path, default=ROOT / "data" / "oracle_blueprints.npz")
    ap.add_argument("--out-dir", type=Path, default=ROOT / "runs" / "oracle_blueprints")
    ap.add_argument("--live-snap", type=Path, default=ROOT / "runs" / "live_r26_v12_s12_20261217" / "live_match_map.tabmap.bin")
    ap.add_argument("--device", type=str, default="cpu", help="Device for conv ops (`cpu` recommended with --workers > 1).")
    ap.add_argument("--workers", type=int, default=min(6, max(1, (os.cpu_count() or 4) // 2)))
    ap.add_argument("--n-previews", type=int, default=6)
    ap.add_argument("--limit", type=int, default=0, help="Optional max maps to process (0 = all).")
    ap.add_argument("--refresh-unsealed", action="store_true", help="Re-solve only previously unsealed T1/T2 rows from existing --out-npz.")
    args = ap.parse_args()

    t_start = time.perf_counter()
    te = np.load(args.ref_test_graphs)
    te_cnt = Counter(_sig_from_npz(m, c) for m, c in zip(te["meta"], te["cc_coords"]))
    paths = sorted(args.real_maps_dir.glob("*.tabmap.bin"))
    if not paths:
        raise FileNotFoundError(f"No .tabmap.bin files found in {args.real_maps_dir}")
    if args.limit > 0:
        paths = paths[: args.limit]

    # Pre-match exact 191/48 split in deterministic sorted order before dispatching workers
    tasks: List[Tuple[int, str, bool, str]] = []
    n_train_maps = 0
    n_test_maps = 0
    worker_dev = "cpu" if args.workers > 1 else args.device
    for idx, p in enumerate(paths):
        snap = read_tabmap_bin(p)
        sg = _sig_from_snap(snap)
        is_test = te_cnt[sg] > 0
        if is_test:
            te_cnt[sg] -= 1
            n_test_maps += 1
        else:
            n_train_maps += 1
        tasks.append((idx, str(p), is_test, worker_dev))

    print(
        f"[oracle] Found {len(paths)} real maps (train={n_train_maps}, test={n_test_maps}, "
        f"unmatched={sum(te_cnt.values())}) | workers={args.workers} dev={worker_dev}"
    )
    records: List[Tuple[int, int, bool, MasterBlueprint]] = []
    all_rows: List[Dict[str, float]] = []
    train_rows: List[Dict[str, float]] = []
    test_rows: List[Dict[str, float]] = []
    by_theme: Dict[str, List[Dict[str, float]]] = defaultdict(list)
    by_nccs: Dict[str, List[Dict[str, float]]] = defaultdict(list)
    test_candidates: List[Tuple[int, Path, int, int, int, MasterBlueprint]] = []

    def _consume(done_i: int, res: Tuple[int, str, bool, int, int, List[MasterBlueprint]]) -> None:
        idx, p_str, is_test, n_ccs, tid, bps = res
        p = Path(p_str)
        tname = THEME_NAMES.get(tid, str(tid))
        for ci, bp in enumerate(bps):
            records.append((idx, ci, is_test, bp))
            all_rows.append(bp.summary)
            (test_rows if is_test else train_rows).append(bp.summary)
            by_theme[tname].append(bp.summary)
            by_nccs[f"{n_ccs}P_{int(bp.survival_ncells)}"].append(bp.summary)
            if is_test:
                test_candidates.append((idx, p, ci, n_ccs, tid, bp))
        if done_i % 25 == 0 or done_i == len(tasks):
            elapsed = time.perf_counter() - t_start
            cur = _agg_metrics(all_rows)
            print(
                f"[oracle] {done_i:3d}/{len(tasks)} maps | bps={len(records):3d} "
                f"| T1={cur['t1_houses']:.1f}h (g={cur['t1_grass_pct']:.0f}%) "
                f"| Dual={cur['total_dual_houses']:.1f}h Pop={cur['total_sust_pop']:.0f} "
                f"| Seal1x={cur['t1_sealed_1x'] * 100:.1f}% T1w={cur['t1_wall_tiles']:.1f}t T2s={cur['t2_sealed_loc']*100:.1f}% "
                f"| {cur['solve_ms']:.0f}ms/bp | elapsed={elapsed:.1f}s"
            )

    if args.refresh_unsealed and args.out_npz.exists():
        cached = dict(np.load(args.out_npz, allow_pickle=False))
        ck = [str(k) for k in cached["summary_keys"]]
        cki = {k: i for i, k in enumerate(ck)}
        csv = cached["summary_vals"]
        n_rows = len(csv)
        slot_tasks: List[Tuple[int, str, int, bool, str]] = []
        keep_bps: Dict[Tuple[int, int], Tuple[bool, int, MasterBlueprint]] = {}
        for row_i in range(n_rows):
            mi = int(cached["map_idx"][row_i])
            ci = int(cached["cc_index"][row_i])
            te_f = bool(cached["is_test"][row_i])
            need = (csv[row_i, cki["t1_sealed_loc"]] < 0.5) or (csv[row_i, cki["t2_sealed_loc"]] < 0.5)
            if need and mi < len(paths):
                slot_tasks.append((mi, str(paths[mi]), ci, te_f, worker_dev))
            else:
                bp = load_blueprint_at(cached, row_i)
                keep_bps[(mi, ci)] = (te_f, 1 + len(bp.ally_ccs), bp)
        print(f"[oracle] Refreshing {len(slot_tasks)}/{n_rows} unsealed rows (keeping {len(keep_bps)} cached)...")
        if args.workers > 1 and slot_tasks:
            with ProcessPoolExecutor(max_workers=args.workers) as ex:
                for mi, ci, _ps, te_f, n_ccs, _tid, bp in ex.map(_solve_one_slot, slot_tasks):
                    keep_bps[(mi, ci)] = (te_f, n_ccs, bp)
        else:
            for st in slot_tasks:
                mi, ci, _ps, te_f, n_ccs, _tid, bp = _solve_one_slot(st)
                keep_bps[(mi, ci)] = (te_f, n_ccs, bp)
        for (mi, ci) in sorted(keep_bps.keys()):
            te_f, n_ccs, bp = keep_bps[(mi, ci)]
            tname = THEME_NAMES.get(int(bp.theme_id), str(int(bp.theme_id)))
            records.append((mi, ci, te_f, bp))
            all_rows.append(bp.summary)
            (test_rows if te_f else train_rows).append(bp.summary)
            by_theme[tname].append(bp.summary)
            by_nccs[f"{n_ccs}P_{int(bp.survival_ncells)}"].append(bp.summary)
            if te_f:
                test_candidates.append((mi, paths[mi], ci, n_ccs, int(bp.theme_id), bp))
        cur = _agg_metrics(all_rows)
        print(
            f"[oracle] Refresh done in {time.perf_counter()-t_start:.1f}s | bps={len(records)} "
            f"| Seal1x={cur['t1_sealed_1x']*100:.1f}% T1w={cur['t1_wall_tiles']:.1f}t T2s={cur['t2_sealed_loc']*100:.1f}%"
        )
    elif args.workers > 1:
        with ProcessPoolExecutor(max_workers=args.workers) as ex:
            for done_i, res in enumerate(ex.map(_solve_one_map, tasks), start=1):
                _consume(done_i, res)
    else:
        for done_i, t in enumerate(tasks, start=1):
            _consume(done_i, _solve_one_map(t))

    unmatched = int(sum(te_cnt.values()))
    shapes = pack_blueprints_to_npz(records, args.out_npz)
    npz_kb = args.out_npz.stat().st_size / 1024.0
    print(f"[oracle] Saved {args.out_npz} ({npz_kb:.1f} KB), unmatched_test_sigs={unmatched}")

    # Render diverse held-out PNG previews
    args.out_dir.mkdir(parents=True, exist_ok=True)
    for old_png in list(args.out_dir.glob("preview_*.png")) + list(args.out_dir.glob("_check_*.png")):
        old_png.unlink()

    previews_saved: List[Dict[str, object]] = []
    chosen = _select_diverse_previews(test_candidates, n_previews=args.n_previews)
    for k, (mi, p, ci, n_ccs, tid, bp) in enumerate(chosen, start=1):
        snap = read_tabmap_bin(p)
        tname = THEME_NAMES.get(tid, str(tid))
        seal_tag = "sealed" if bp.summary.get("t1_sealed_1x", 0.0) >= 0.5 else "open"
        out_png = args.out_dir / f"preview_{k:02d}_{tname}_{bp.survival_ncells}_p{n_ccs}_{seal_tag}.png"
        title = f"Test #{mi:03d} | {tname} {bp.survival_ncells} {n_ccs}P (slot {bp.slot})"
        render_blueprint_png(snap, bp, out_png, title=title)
        previews_saved.append(
            {
                "file": out_png.name,
                "map_idx": mi,
                "source_file": p.name,
                "cc_index": ci,
                "n_ccs": n_ccs,
                "theme": tname,
                "survival_ncells": bp.survival_ncells,
                "summary": bp.summary,
            }
        )
        print(f"[oracle] Rendered {out_png.name}")

    # Optional live-match BR/20261217 comparison preview
    live_info: Optional[Dict[str, object]] = None
    if args.live_snap and args.live_snap.exists():
        lsnap = read_tabmap_bin(args.live_snap)
        lbp = solve_oracle_blueprint(lsnap, cc_index=0, device=args.device)
        tname = THEME_NAMES.get(int(lsnap.theme_id), str(int(lsnap.theme_id)))
        out_live = args.out_dir / f"preview_live_r26_{tname}_20261217.png"
        render_blueprint_png(
            lsnap,
            lbp,
            out_live,
            title=f"Live Run 26 | {tname} 20261217 ({lbp.survival_ncells})",
        )
        live_info = {
            "file": out_live.name,
            "source_file": str(args.live_snap),
            "theme": tname,
            "survival_ncells": lbp.survival_ncells,
            "summary": lbp.summary,
        }
        print(f"[oracle] Rendered {out_live.name}")

    summary_doc = {
        "total_maps": len(paths),
        "train_maps": n_train_maps,
        "test_maps": n_test_maps,
        "unmatched_test_sigs": unmatched,
        "total_blueprints": len(records),
        "train_blueprints": len(train_rows),
        "test_blueprints": len(test_rows),
        "npz_path": str(args.out_npz),
        "npz_kb": round(npz_kb, 1),
        "shapes": {k: list(v) for k, v in shapes.items()},
        "elapsed_sec": round(time.perf_counter() - t_start, 2),
        "overall": _agg_metrics(all_rows),
        "train": _agg_metrics(train_rows),
        "test": _agg_metrics(test_rows),
        "by_theme": {k: _agg_metrics(v) for k, v in sorted(by_theme.items())},
        "by_player_count": {k: _agg_metrics(v) for k, v in sorted(by_nccs.items())},
        "previews": previews_saved,
        "live_r26_preview": live_info,
    }
    sum_path = args.out_dir / "summary.json"
    sum_path.write_text(json.dumps(summary_doc, indent=2, ensure_ascii=False), encoding="utf-8")
    print(f"[oracle] Wrote {sum_path}")

    # Pretty per-theme table
    print("\nTheme | Count |  T1h | T1Grass% | DualH | Farms | SustPop | Gold8h | Seal1x% | T1Seg(Tiles) | T2+Tiles")
    print("------+-------+------+----------+-------+-------+---------+--------+---------+--------------+---------")
    for tn in ("BR", "TM", "AL", "DS", "FA", "VO"):
        m = summary_doc["by_theme"].get(tn)
        if not m:
            continue
        print(
            f" {tn:2s}   | {m['count']:5d} | {m['t1_houses']:4.1f} | {m['t1_grass_pct']:7.1f}% | "
            f"{m['total_dual_houses']:5.1f} | {m['n_farms']:5.1f} | {m['total_sust_pop']:7.0f} | "
            f"{m['total_gold_8h']:6.0f} | {m['t1_sealed_1x']*100:6.1f}% | "
            f"{m['t1_wall_segs']:4.1f} ({m['t1_wall_tiles']:5.1f}) | {m['t2_wall_tiles']:7.1f}"
        )


if __name__ == "__main__":
    main()
