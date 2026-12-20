"""Stage-2 Dynamics Curriculum Transfer: Fine-tune Greenhouse v1 Base Weights in Strict Vanilla v2 Engine.

1. Measures pre-transfer zero-shot performance of `v1` base weights, Heuristic Script, and
   Random Masked Policy inside the 100% Strict Vanilla Economy + Queues + March Delay + Stealth Leak
   + 72/28 Spillover environment (`strictness = 1.0`) on unseen held-out real maps;
2. Executes Critic-Warmed Masked PPO Transfer (`critic_warmup_updates = 6`, ramping `strictness`
   `0.40 -> 1.00`, optimizing `SurvivalRatio^2 * OfficialVanillaScore`);
3. Exports final `ai_trainer/models/tab_teammate_vanilla.onnx` (and archives `tab_teammate_vanilla_v1_greenhouse.onnx`),
   verifies single-core CPU ONNX Runtime latency, and writes full `v1 vs v2` benchmark comparison.
"""

from __future__ import annotations

from collections import defaultdict
import json
from pathlib import Path
import shutil
import sys
import time
from typing import Dict, List
import numpy as np
import torch

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from scripts.train_and_benchmark_full import benchmark_onnx_runtime_cpu
from tab_ai_prep.coldstart_synthesizer import heuristic_utility_policy
from tab_ai_prep.map_schema import THEME_NAMES
from tab_ai_prep.model_gat import VanillaCoopGraphPolicy, export_policy_to_onnx
from tab_ai_prep.surrogate_env import BatchVanillaCoopEnv
from tab_ai_prep.train_pipeline import TrainConfig, evaluate_policy, run_training_pipeline


@torch.no_grad()
def evaluate_strict_suite(
    policy: VanillaCoopGraphPolicy,
    v1_policy: VanillaCoopGraphPolicy,
    test_npz: Path,
    device: torch.device,
) -> Dict[str, object]:
    policy.eval()
    v1_policy.eval()
    test_env = BatchVanillaCoopEnv(
        test_npz, batch_size=256, device=device, decision_interval_hours=4, strictness_level=1.0, seed=9999
    )
    max_steps = int(3600 // test_env.dt_decision) + 5

    diff_tiers = {
        "standard_100_300pct": 0.55,
        "hard_500_800pct": 0.88,
        "extreme_900pct_plus": 1.15,
    }
    tier_results: Dict[str, Dict[str, object]] = {}

    for tier_name, diff_val in diff_tiers.items():
        test_env.set_curriculum_difficulty(diff_val, strictness=1.0)
        v2_ev = evaluate_policy(policy, test_env, episodes_batches=2, difficulty=diff_val)
        v1_ev = evaluate_policy(v1_policy, test_env, episodes_batches=2, difficulty=diff_val)

        # Heuristic script in strict v2 engine
        obs = test_env.reset()
        fin_h = torch.zeros(test_env.B, dtype=torch.bool, device=device)
        won_h = torch.zeros(test_env.B, dtype=torch.bool, device=device)
        sr_h = torch.zeros(test_env.B, dtype=torch.float32, device=device)
        sc_h = torch.zeros(test_env.B, dtype=torch.float32, device=device)
        col_h = torch.zeros(test_env.B, dtype=torch.float32, device=device)
        for _ in range(max_steps):
            a_h, t_h = heuristic_utility_policy(obs)
            obs, _, d_h, _ = test_env.step(a_h, t_h)
            nw = d_h & (~fin_h)
            if nw.any():
                fin_h |= nw
                won_h |= nw & test_env.won
                sr_h[nw] = (test_env.hour[nw].float() / test_env.max_hours[nw].float().clamp(min=1.0)).clamp(0.0, 1.0)
                sc_h[nw] = test_env.last_vanilla_score[nw]
                col_h[nw] = test_env.peak_colonists[nw]
            if fin_h.all():
                break

        # Random legal masked policy in strict v2 engine
        obs = test_env.reset()
        fin_r = torch.zeros(test_env.B, dtype=torch.bool, device=device)
        won_r = torch.zeros(test_env.B, dtype=torch.bool, device=device)
        sr_r = torch.zeros(test_env.B, dtype=torch.float32, device=device)
        sc_r = torch.zeros(test_env.B, dtype=torch.float32, device=device)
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
                sr_r[nw] = (test_env.hour[nw].float() / test_env.max_hours[nw].float().clamp(min=1.0)).clamp(0.0, 1.0)
                sc_r[nw] = test_env.last_vanilla_score[nw]
            if fin_r.all():
                break

        tier_results[tier_name] = {
            "v2_finetuned": v2_ev,
            "v1_zeroshot_in_strict": v1_ev,
            "heuristic_in_strict": {
                "win_rate": round(float(won_h.sum().item()) / max(1, int(fin_h.sum().item())), 4),
                "mean_survival_ratio": round(float(sr_h[fin_h].mean().item()), 4),
                "mean_vanilla_score": round(float(sc_h[fin_h].mean().item()), 1),
                "mean_peak_colonists": round(float(col_h[fin_h].mean().item()), 1),
            },
            "random_masked_in_strict": {
                "win_rate": round(float(won_r.sum().item()) / max(1, int(fin_r.sum().item())), 4),
                "mean_survival_ratio": round(float(sr_r[fin_r].mean().item()), 4),
                "mean_vanilla_score": round(float(sc_r[fin_r].mean().item()), 1),
            },
        }

    # Per-Theme breakdown at Hard/Co-op Balanced difficulty (`diff = 0.85, strictness = 1.0`)
    test_env.set_curriculum_difficulty(0.85, strictness=1.0)
    theme_stats: Dict[str, List[tuple]] = defaultdict(list)
    for _ in range(3):
        obs = test_env.reset()
        init_themes = test_env.c_meta[test_env.map_idx.clone(), 0].long().cpu().tolist()
        fin = torch.zeros(test_env.B, dtype=torch.bool, device=device)
        won = torch.zeros(test_env.B, dtype=torch.bool, device=device)
        sr = torch.zeros(test_env.B, dtype=torch.float32, device=device)
        sc = torch.zeros(test_env.B, dtype=torch.float32, device=device)
        for _s in range(max_steps):
            a_p, t_p, _, _ = policy.act_batch(obs, deterministic=True)
            obs, _, d_p, _ = test_env.step(a_p, t_p)
            nw = d_p & (~fin)
            if nw.any():
                fin |= nw
                won |= nw & test_env.won
                sr[nw] = (test_env.hour[nw].float() / test_env.max_hours[nw].float().clamp(min=1.0)).clamp(0.0, 1.0)
                sc[nw] = test_env.last_vanilla_score[nw]
            if fin.all():
                break
        for tid, w_f, sr_v, sc_v in zip(init_themes, won.cpu().tolist(), sr.cpu().tolist(), sc.cpu().tolist()):
            theme_stats[THEME_NAMES.get(tid, f"T{tid}")].append((1.0 if w_f else 0.0, sr_v, sc_v))

    per_theme = {
        k: {
            "matches": len(v),
            "win_rate": round(float(np.mean([x[0] for x in v])), 4),
            "mean_survival_ratio": round(float(np.mean([x[1] for x in v])), 4),
            "mean_vanilla_score": round(float(np.mean([x[2] for x in v])), 1),
        }
        for k, v in sorted(theme_stats.items())
    }
    return {"strict_difficulty_tiers": tier_results, "strict_per_theme_hard_085": per_theme}


def main() -> None:
    import argparse

    parser = argparse.ArgumentParser(description="Strict Vanilla Co-op Extended Transfer Fine-Tuning")
    parser.add_argument("--ppo-updates", type=int, default=240)
    parser.add_argument("--init-ckpt", type=str, default="")
    parser.add_argument("--run-name", type=str, default="prod_vanilla_v2_extended")
    parser.add_argument("--strict-start", type=float, default=1.0)
    args = parser.parse_args()

    train_npz = ROOT / "data" / "real_train_graphs.npz"
    test_npz = ROOT / "data" / "real_test_graphs.npz"
    v1_pt = ROOT / "runs" / "prod_vanilla_v1" / "tab_teammate_vanilla.pt"
    prev_v2_pt = ROOT / "runs" / "prod_vanilla_v2_strict" / "tab_teammate_vanilla.pt"
    init_pt = Path(args.init_ckpt) if args.init_ckpt else (prev_v2_pt if prev_v2_pt.exists() else v1_pt)
    v2_run_dir = ROOT / "runs" / args.run_name
    models_dir = ROOT / "models"
    models_dir.mkdir(parents=True, exist_ok=True)

    prod_onnx = models_dir / "tab_teammate_vanilla.onnx"
    v1_archive_onnx = models_dir / "tab_teammate_vanilla_v1_greenhouse.onnx"
    if prod_onnx.exists() and not v1_archive_onnx.exists():
        shutil.copy2(prod_onnx, v1_archive_onnx)

    t0 = time.perf_counter()
    cfg = TrainConfig(
        npz_corpus_path=str(train_npz),
        out_dir=str(v2_run_dir),
        env_batch_size=512,
        decision_interval_hours=4,
        ppo_updates=args.ppo_updates,
        ppo_horizon=64,
        ppo_epochs=3,
        ppo_minibatch_size=2048,
        ppo_lr=1.5e-4,
        ent_coef=0.006,
        init_checkpoint_path=str(init_pt),
        critic_warmup_updates=6,
        strictness_start=args.strict_start,
        strictness_end=1.00,
    )
    v2_train_summary = run_training_pipeline(cfg)
    sec_per_upd = v2_train_summary["elapsed_sec"] / max(1, cfg.ppo_updates)
    print(f"[v2 Strict Fine-Tune] Done in {v2_train_summary['elapsed_sec']:.1f}s ({sec_per_upd:.2f}s / PPO update, vs v1 ~14.7s / PPO update!)", flush=True)

    dev = torch.device(cfg.device)
    v2_policy = VanillaCoopGraphPolicy().to(dev)
    v2_ckpt = torch.load(v2_run_dir / "tab_teammate_vanilla.pt", map_location=dev, weights_only=False)
    v2_policy.load_state_dict(v2_ckpt["state_dict"])

    v1_policy = VanillaCoopGraphPolicy().to(dev)
    v1_ckpt = torch.load(v1_pt, map_location=dev, weights_only=False)
    v1_policy.load_state_dict(v1_ckpt["state_dict"])

    export_policy_to_onnx(v2_policy, prod_onnx)
    ort_bench = benchmark_onnx_runtime_cpu(v2_policy, prod_onnx)
    strict_eval = evaluate_strict_suite(v2_policy, v1_policy, test_npz, dev)
    print("[v2 Strict Held-Out Evaluation]\n" + json.dumps(strict_eval, indent=2, ensure_ascii=False), flush=True)

    out_report = {
        "v2_training": v2_train_summary,
        "v2_sec_per_ppo_update": round(sec_per_upd, 2),
        "v1_sec_per_ppo_update": 14.67,
        "onnx_runtime_cpu": ort_bench,
        "heldout_strict_evaluation": strict_eval,
        "total_wall_sec": round(time.perf_counter() - t0, 2),
    }
    (models_dir / "benchmark_v2_strict.json").write_text(
        json.dumps(out_report, indent=2, ensure_ascii=False), encoding="utf-8"
    )


if __name__ == "__main__":
    main()
