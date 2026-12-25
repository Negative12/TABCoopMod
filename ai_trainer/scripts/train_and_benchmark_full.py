"""End-to-end Production Training & Held-Out Real-Map ONNX Generalization Benchmark.

1. Splits exported real `.tabmap.bin` maps by theme (80% Train / 20% Unseen Held-Out Test);
2. Trains the B1 Graph Transformer policy on GPU (Outcome-filtered D4x8 BC + 3-Stage Curriculum Masked PPO);
3. Exports `ai_trainer/models/tab_teammate_vanilla.onnx`;
4. Verifies PyTorch vs ONNXRuntime numerical parity, single-core CPU inference latency (`ms`),
   and held-out real-map win rates across difficulty tiers and all 6 vanilla map themes.
"""

from __future__ import annotations

import argparse
from collections import defaultdict
import json
from pathlib import Path
import sys
import time
from typing import Dict, List
import numpy as np
import onnxruntime as ort
import torch

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from tab_ai_prep.coldstart_synthesizer import heuristic_utility_policy
from tab_ai_prep.map_schema import THEME_NAMES, read_tabmap_bin
from tab_ai_prep.model_gat import VanillaCoopGraphPolicy, export_policy_to_onnx, load_macro_weights_compat
from tab_ai_prep.surrogate_env import (
    CHOKE_FEAT_DIM,
    GLOBAL_FEAT_DIM,
    MAP_GRID_CHANNELS,
    MAP_GRID_RES,
    NUM_MACRO_ACTIONS,
    REGION_FEAT_DIM,
    BatchVanillaCoopEnv,
)
from tab_ai_prep.topology_preprocess import ExtractedMapGraph, extract_map_graph, pack_graphs_to_npz
from tab_ai_prep.train_pipeline import TrainConfig, evaluate_policy, run_training_pipeline


def build_stratified_train_test_npz(
    real_maps_dir: Path,
    train_npz: Path,
    test_npz: Path,
    test_ratio: float = 0.20,
) -> Dict[str, object]:
    paths = sorted(real_maps_dir.glob("*.tabmap.bin"))
    if len(paths) < 6:
        raise RuntimeError(f"Expected >= 6 real .tabmap.bin files in {real_maps_dir}, found {len(paths)}")

    t0 = time.perf_counter()
    by_theme: Dict[int, List[ExtractedMapGraph]] = defaultdict(list)
    reg_counts, chk_counts, anc_counts, z_counts, boss_counts = [], [], [], [], []

    for p in paths:
        snap = read_tabmap_bin(p)
        g = extract_map_graph(snap, target_regions=30)
        tid = int(round(float(g.meta[0])))
        by_theme[tid].append(g)
        reg_counts.append(int(g.region_valid.sum()))
        chk_counts.append(int(g.choke_valid.sum()))
        anc_counts.append(int((g.choke_static[:, 3] > 0.5).sum()))
        z_counts.append(float(g.region_zombies.sum()))
        boss_counts.append(float(g.meta[10] + g.meta[11]))

    train_graphs: List[ExtractedMapGraph] = []
    test_graphs: List[ExtractedMapGraph] = []
    per_theme_split: Dict[str, Dict[str, int]] = {}

    for tid, glist in sorted(by_theme.items()):
        n_total = len(glist)
        n_test = max(1, int(round(n_total * test_ratio))) if n_total >= 3 else 0
        if n_test > 0:
            train_graphs.extend(glist[:-n_test])
            test_graphs.extend(glist[-n_test:])
        else:
            train_graphs.extend(glist)
        tcode = THEME_NAMES.get(tid, f"T{tid}")
        per_theme_split[tcode] = {"total": n_total, "train": n_total - n_test, "test": n_test}

    if not test_graphs:
        test_graphs = train_graphs[-max(2, len(train_graphs) // 5) :]
        train_graphs = train_graphs[: -len(test_graphs)]

    pack_graphs_to_npz(train_graphs, train_npz)
    pack_graphs_to_npz(test_graphs, test_npz)

    return {
        "total_real_maps": len(paths),
        "train_maps": len(train_graphs),
        "heldout_test_maps": len(test_graphs),
        "preprocess_sec": round(time.perf_counter() - t0, 2),
        "per_theme_split": per_theme_split,
        "corpus_stats": {
            "mean_regions": round(float(np.mean(reg_counts)), 1),
            "mean_chokepoints": round(float(np.mean(chk_counts)), 1),
            "mean_anchored_chokepoints": round(float(np.mean(anc_counts)), 1),
            "mean_initial_zombies": round(float(np.mean(z_counts)), 0),
            "mean_bosses": round(float(np.mean(boss_counts)), 1),
        },
    }


def benchmark_onnx_runtime_cpu(policy: VanillaCoopGraphPolicy, onnx_path: Path) -> Dict[str, float]:
    """Verifies ONNX parity vs PyTorch and measures single-core CPU latency (future AiSidecar profile)."""
    sess_opts = ort.SessionOptions()
    sess_opts.intra_op_num_threads = 1
    sess_opts.inter_op_num_threads = 1
    sess_opts.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
    sess = ort.InferenceSession(str(onnx_path), sess_options=sess_opts, providers=["CPUExecutionProvider"])

    cpu_pol = VanillaCoopGraphPolicy(d_model=policy.d_model, ptr_dim=policy.ptr_dim).cpu()
    cpu_pol.load_state_dict(policy.state_dict())
    cpu_pol.eval()

    torch.manual_seed(77)
    g = torch.randn(1, GLOBAL_FEAT_DIM, dtype=torch.float32)
    r = torch.randn(1, 36, REGION_FEAT_DIM, dtype=torch.float32)
    r[:, :, 27] = 1.0
    c = torch.randn(1, 64, CHOKE_FEAT_DIM, dtype=torch.float32)
    c[:, :, 17] = 1.0
    e = torch.zeros(1, 64, 2, dtype=torch.long)
    am = torch.ones(1, NUM_MACRO_ACTIONS, dtype=torch.bool)
    tm = torch.ones(1, NUM_MACRO_ACTIONS, 100, dtype=torch.bool)
    mg = torch.rand(1, MAP_GRID_CHANNELS, MAP_GRID_RES, MAP_GRID_RES, dtype=torch.float32)

    in_names = {inp.name for inp in sess.get_inputs()}
    with torch.no_grad():
        pt_a, pt_t, pt_v = cpu_pol(g, r, c, e, am, tm, mg if "map_grid" in in_names else None)

    ort_inputs = {
        "global_feat": g.numpy(),
        "region_feat": r.numpy(),
        "choke_feat": c.numpy(),
        "choke_edges": e.numpy(),
        "action_mask": am.numpy(),
        "target_mask": tm.numpy(),
    }
    if "map_grid" in in_names:
        ort_inputs["map_grid"] = mg.numpy()
    ort_a, ort_t, ort_v = sess.run(None, ort_inputs)
    max_diff_a = float(np.max(np.abs(pt_a.numpy() - ort_a)))
    max_diff_t = float(np.max(np.abs(pt_t.numpy() - ort_t)))
    max_diff_v = float(np.max(np.abs(pt_v.numpy() - ort_v)))

    # Warm-up 30 runs, then measure 400 single-thread CPU inferences
    for _ in range(30):
        sess.run(None, ort_inputs)
    lat_ms: List[float] = []
    for _ in range(400):
        t0 = time.perf_counter()
        sess.run(None, ort_inputs)
        lat_ms.append((time.perf_counter() - t0) * 1000.0)

    arr = np.array(lat_ms, dtype=np.float64)
    return {
        "onnx_size_bytes": float(onnx_path.stat().st_size),
        "onnx_size_mb": round(onnx_path.stat().st_size / (1024.0 * 1024.0), 3),
        "max_abs_diff_action_logits": round(max_diff_a, 6),
        "max_abs_diff_target_logits": round(max_diff_t, 6),
        "max_abs_diff_value": round(max_diff_v, 6),
        "cpu_1thread_mean_ms": round(float(arr.mean()), 3),
        "cpu_1thread_p50_ms": round(float(np.percentile(arr, 50)), 3),
        "cpu_1thread_p95_ms": round(float(np.percentile(arr, 95)), 3),
    }


@torch.no_grad()
def evaluate_baselines_and_themes(
    policy: VanillaCoopGraphPolicy,
    test_npz: Path,
    device: torch.device,
) -> Dict[str, object]:
    policy.eval()
    test_env = BatchVanillaCoopEnv(test_npz, batch_size=256, device=device, decision_interval_hours=4, seed=9999)
    max_steps = int(3600 // test_env.dt_decision) + 5

    # 1. Difficulty tier comparison: Trained B1 Policy vs Heuristic Baseline vs Random Masked Policy
    diff_tiers = {
        "standard_100_300pct": 0.55,
        "hard_500_800pct": 0.88,
        "extreme_900pct_plus": 1.15,
    }
    tier_results: Dict[str, Dict[str, float]] = {}

    for tier_name, diff_val in diff_tiers.items():
        pol_eval = evaluate_policy(policy, test_env, episodes_batches=2, difficulty=diff_val)

        # Heuristic baseline on exact same difficulty
        test_env.set_curriculum_difficulty(diff_val)
        obs = test_env.reset()
        fin_h = torch.zeros(test_env.B, dtype=torch.bool, device=device)
        won_h = torch.zeros(test_env.B, dtype=torch.bool, device=device)
        for _ in range(max_steps):
            a_h, t_h = heuristic_utility_policy(obs)
            obs, _, d_h, _ = test_env.step(a_h, t_h)
            nw = d_h & (~fin_h)
            if nw.any():
                fin_h |= nw
                won_h |= nw & test_env.won
            if fin_h.all():
                break
        heur_wr = float(won_h.sum().item()) / max(1, int(fin_h.sum().item()))

        # Random legal action baseline
        obs = test_env.reset()
        fin_r = torch.zeros(test_env.B, dtype=torch.bool, device=device)
        won_r = torch.zeros(test_env.B, dtype=torch.bool, device=device)
        b_idx = torch.arange(test_env.B, device=device)
        for _ in range(max_steps):
            am_f = obs.action_mask.float()
            a_r = torch.multinomial(am_f / am_f.sum(dim=-1, keepdim=True), 1).squeeze(-1)
            tm_f = obs.target_mask[b_idx, a_r].float()
            t_r = torch.multinomial(tm_f / tm_f.sum(dim=-1, keepdim=True), 1).squeeze(-1)
            obs, _, d_r, _ = test_env.step(a_r, t_r)
            nw = d_r & (~fin_r)
            if nw.any():
                fin_r |= nw
                won_r |= nw & test_env.won
            if fin_r.all():
                break
        rand_wr = float(won_r.sum().item()) / max(1, int(fin_r.sum().item()))

        tier_results[tier_name] = {
            "trained_b1_win_rate": pol_eval["win_rate"],
            "heuristic_win_rate": round(heur_wr, 4),
            "random_masked_win_rate": round(rand_wr, 4),
        }

    # 2. Per-Theme breakdown at Hard/Co-op Balanced difficulty (`diff = 0.85`)
    test_env.set_curriculum_difficulty(0.85)
    theme_wins: Dict[str, List[float]] = defaultdict(list)
    for _ in range(3):
        obs = test_env.reset()
        init_map_idx = test_env.map_idx.clone()
        init_themes = test_env.c_meta[init_map_idx, 0].long().cpu().tolist()
        fin = torch.zeros(test_env.B, dtype=torch.bool, device=device)
        won = torch.zeros(test_env.B, dtype=torch.bool, device=device)
        for _s in range(max_steps):
            a_p, t_p, _, _ = policy.act_batch(obs, deterministic=True)
            obs, _, d_p, _ = test_env.step(a_p, t_p)
            nw = d_p & (~fin)
            if nw.any():
                fin |= nw
                won |= nw & test_env.won
            if fin.all():
                break
        won_list = won.cpu().tolist()
        for tid, w_flag in zip(init_themes, won_list):
            theme_wins[THEME_NAMES.get(tid, f"T{tid}")].append(1.0 if w_flag else 0.0)

    per_theme_wr = {
        k: {"matches": len(v), "win_rate": round(float(np.mean(v)), 4)}
        for k, v in sorted(theme_wins.items())
    }
    return {"difficulty_tiers": tier_results, "per_theme_hard_085": per_theme_wr}


def main() -> None:
    parser = argparse.ArgumentParser(description="Full Vanilla Co-op Training & Held-Out ONNX Benchmark")
    parser.add_argument("--real-dir", type=str, default=str(ROOT / "data" / "real_maps"))
    parser.add_argument("--ppo-updates", type=int, default=96)
    parser.add_argument("--batch-size", type=int, default=1024)
    args = parser.parse_args()

    real_dir = Path(args.real_dir)
    train_npz = ROOT / "data" / "real_train_graphs.npz"
    test_npz = ROOT / "data" / "real_test_graphs.npz"
    run_dir = ROOT / "runs" / "prod_vanilla_v1"
    models_dir = ROOT / "models"
    models_dir.mkdir(parents=True, exist_ok=True)

    if train_npz.exists() and test_npz.exists():
        tr_d = np.load(train_npz)
        te_d = np.load(test_npz)
        split_info = {
            "total_real_maps": int(tr_d["meta"].shape[0] + te_d["meta"].shape[0]),
            "train_maps": int(tr_d["meta"].shape[0]),
            "heldout_test_maps": int(te_d["meta"].shape[0]),
            "reused_cached_npz": True,
        }
    else:
        split_info = build_stratified_train_test_npz(real_dir, train_npz, test_npz, test_ratio=0.20)
    print("[1/4] Real-Map Corpus Split:\n" + json.dumps(split_info, indent=2, ensure_ascii=False), flush=True)

    cfg = TrainConfig(
        npz_corpus_path=str(train_npz),
        out_dir=str(run_dir),
        env_batch_size=512,
        decision_interval_hours=4,
        synth_rollout_steps=640,
        augment_d4=True,
        bc_epochs=10,
        bc_minibatch_size=1024,
        bc_lr=1.5e-3,
        ppo_updates=args.ppo_updates,
        ppo_horizon=64,
        ppo_epochs=3,
        ppo_minibatch_size=1024,
        ppo_lr=2.0e-4,
        ent_coef=0.008,
    )
    train_summary = run_training_pipeline(cfg)
    print("[2/4] GPU Training Completed:\n" + json.dumps(train_summary, indent=2, ensure_ascii=False))

    dev = torch.device(cfg.device)
    policy = VanillaCoopGraphPolicy().to(dev)
    ckpt = torch.load(run_dir / "tab_teammate_vanilla.pt", map_location=dev, weights_only=False)
    load_macro_weights_compat(policy, ckpt)

    final_onnx = models_dir / "tab_teammate_vanilla.onnx"
    export_policy_to_onnx(policy, final_onnx)
    ort_bench = benchmark_onnx_runtime_cpu(policy, final_onnx)
    print("[3/4] ONNX Runtime CPU Verification:\n" + json.dumps(ort_bench, indent=2, ensure_ascii=False))

    gen_bench = evaluate_baselines_and_themes(policy, test_npz, dev)
    print("[4/4] Held-Out Unseen Real-Map Generalization:\n" + json.dumps(gen_bench, indent=2, ensure_ascii=False))

    full_report = {
        "corpus": split_info,
        "training": train_summary,
        "onnx_runtime_cpu": ort_bench,
        "heldout_generalization": gen_bench,
    }
    (models_dir / "benchmark_results.json").write_text(
        json.dumps(full_report, indent=2, ensure_ascii=False), encoding="utf-8"
    )


if __name__ == "__main__":
    main()
