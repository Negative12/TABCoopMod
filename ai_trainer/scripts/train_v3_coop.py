"""Stage-3 Co-op MARL & Human-Interference Training + Full v2-vs-v3 Generalization Benchmark.

Trains `v3` (`prod_vanilla_v3_coop`) starting from `v2` (`prod_vanilla_v2_extended`) on the
expanded 239-map genuine `512x512` real-game corpus with:
- 30% Live Self-Play + 70% Fictitious Co-Play (FCP early/greenhouse/mid checkpoints + 5 Human Personas:
  Steady, Rookie 38% APM-dropout, Greedy Farmer tent-avalanche, Loud Rusher Mutant-waker, Land Grabber);
- Strict Voronoi Non-Encroachment mask + dynamic Ally Mine/Housing Spatial Encroachment + Market trade;
- Exact `AL` Frozen Highlands (+30% energy) pre-placement energy guard, Mill fallback & effective headroom;
- Exact Vanilla In-Place Housing Upgrades (`Tent -> Cottage -> StoneHouse`, breaking the 320-colonist cap);
- `AllBasesLost` 3-Tier Triage, Corridor Quarantine Firewall & Late-Game CC Revival (`+1,550` synergy score).
"""

from __future__ import annotations

import argparse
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
from tab_ai_prep.coop_teammate_pool import NUM_PERSONAS, PERSONA_NAMES, PersonaTeammatePool
from tab_ai_prep.map_schema import THEME_NAMES
from tab_ai_prep.model_gat import VanillaCoopGraphPolicy, export_policy_to_onnx, load_macro_weights_compat
from tab_ai_prep.surrogate_env import BatchVanillaCoopEnv, EnvStepBatch
from tab_ai_prep.train_pipeline import TrainConfig, evaluate_policy, run_training_pipeline


@torch.no_grad()
def evaluate_v3_coop_and_solo_suite(
    v3_policy: VanillaCoopGraphPolicy,
    v2_policy: VanillaCoopGraphPolicy,
    test_npz: Path,
    runs_dir: Path,
    device: torch.device,
) -> Dict[str, object]:
    v3_policy.eval()
    v2_policy.eval()
    use_bf16 = (device.type == "cuda") and torch.cuda.is_bf16_supported()

    fcp_pool = PersonaTeammatePool.from_runs_dir(runs_dir, device=device)
    fcp_pool.sync_selfplay_weights(v3_policy)

    # 1. Held-out Unseen Real Maps under Full Co-op Interference (B=512 single-pass BF16 active-sliced!)
    coop_env = BatchVanillaCoopEnv(
        test_npz,
        batch_size=512,
        device=device,
        decision_interval_hours=4,
        strictness_level=1.0,
        coop_interference=True,
        encroachment_scale=1.0,
        all_bases_lost_rule=True,
        teammate_pool=fcp_pool,
        seed=202699,
    )
    max_steps = int(3600 // coop_env.dt_decision) + 5

    diff_tiers = {
        "standard_100_300pct": 0.55,
        "hard_500_800pct": 0.88,
        "extreme_900pct_plus": 1.15,
    }
    coop_tier_results: Dict[str, Dict[str, object]] = {}
    for tier_name, diff_val in diff_tiers.items():
        coop_env.set_curriculum_difficulty(diff_val, strictness=1.0)
        v3_ev = evaluate_policy(v3_policy, coop_env, episodes_batches=1, difficulty=diff_val)
        v2_ev = evaluate_policy(v2_policy, coop_env, episodes_batches=1, difficulty=diff_val)

        # Heuristic baseline in Co-op Interference environment
        obs = coop_env.reset()
        fin_h = torch.zeros(coop_env.B, dtype=torch.bool, device=device)
        won_h = torch.zeros(coop_env.B, dtype=torch.bool, device=device)
        sr_h = torch.zeros(coop_env.B, dtype=torch.float32, device=device)
        sc_h = torch.zeros(coop_env.B, dtype=torch.float32, device=device)
        col_h = torch.zeros(coop_env.B, dtype=torch.float32, device=device)
        for _ in range(max_steps):
            a_h, t_h = heuristic_utility_policy(obs)
            obs, _, d_h, _ = coop_env.step(a_h, t_h)
            nw = d_h & (~fin_h)
            if nw.any():
                fin_h |= nw
                won_h |= nw & coop_env.won
                sr_h[nw] = (coop_env.hour[nw].float() / coop_env.max_hours[nw].float().clamp(min=1.0)).clamp(0.0, 1.0)
                sc_h[nw] = coop_env.last_vanilla_score[nw]
                col_h[nw] = coop_env.peak_colonists[nw]
            if fin_h.all():
                break

        coop_tier_results[tier_name] = {
            "trained_policy": v3_ev,
            "baseline_v2_policy": v2_ev,
            "heuristic_in_coop": {
                "win_rate": round(float(won_h.sum().item()) / max(1, int(fin_h.sum().item())), 4),
                "mean_survival_ratio": round(float(sr_h[fin_h].mean().item()), 4),
                "mean_vanilla_score": round(float(sc_h[fin_h].mean().item()), 1),
                "mean_peak_colonists": round(float(col_h[fin_h].mean().item()), 1),
            },
        }
        print(f"  [Eval Tier {tier_name}] trained wr={v3_ev['win_rate']:.3f} (win_col={v3_ev['winners_mean_colonists']:.0f}, hv={v3_ev['winners_mean_heavy_aoe']:.1f}) vs v2={v2_ev['win_rate']:.3f}", flush=True)

    # 2. Combined Per-Theme + Per-Persona + Army Composition Telemetry in ONE Stratified B=1024 Pass!
    per_theme: Dict[str, Dict[str, object]] = {}
    persona_results: Dict[str, Dict[str, object]] = {p: {} for p in PERSONA_NAMES}
    army_telemetry: Dict[str, object] = {}
    strat_env = BatchVanillaCoopEnv(
        test_npz,
        batch_size=768,
        device=device,
        decision_interval_hours=4,
        strictness_level=1.0,
        coop_interference=True,
        encroachment_scale=1.15,
        all_bases_lost_rule=True,
        teammate_pool=fcp_pool,
        seed=30300,
    )
    for model_tag, pol in (("trained_policy", v3_policy), ("baseline_v2_policy", v2_policy)):
        strat_env.set_curriculum_difficulty(0.85, strictness=1.0)
        obs = strat_env.reset()
        init_themes = strat_env.c_meta[strat_env.map_idx.clone(), 0].long().cpu().tolist()
        init_personas = strat_env.ally_persona.clone().cpu().tolist()
        fin = torch.zeros(strat_env.B, dtype=torch.bool, device=device)
        won = torch.zeros(strat_env.B, dtype=torch.bool, device=device)
        sr = torch.zeros(strat_env.B, dtype=torch.float32, device=device)
        sc = torch.zeros(strat_env.B, dtype=torch.float32, device=device)
        col = torch.zeros(strat_env.B, dtype=torch.float32, device=device)
        sav = torch.zeros(strat_env.B, dtype=torch.float32, device=device)
        rev = torch.zeros(strat_env.B, dtype=torch.float32, device=device)
        arm_snap = torch.zeros((strat_env.B, 4), dtype=torch.float32, device=device)
        for _s in range(max_steps):
            live_idx = torch.nonzero(~fin, as_tuple=False).squeeze(-1)
            if live_idx.numel() == 0:
                break
            sub_obs = EnvStepBatch(
                global_feat=obs.global_feat[live_idx],
                region_feat=obs.region_feat[live_idx],
                choke_feat=obs.choke_feat[live_idx],
                choke_edges=obs.choke_edges[live_idx],
                region_valid=obs.region_valid[live_idx],
                choke_valid=obs.choke_valid[live_idx],
                action_mask=obs.action_mask[live_idx],
                target_mask=obs.target_mask[live_idx],
            )
            with torch.amp.autocast(device_type=device.type, dtype=torch.bfloat16, enabled=use_bf16):
                sub_a, sub_t, _, _ = pol.act_batch(sub_obs, deterministic=True)
            a_p = torch.full((strat_env.B,), 2, dtype=torch.long, device=device)
            t_p = strat_env.home_reg.clone()
            a_p[live_idx] = sub_a
            t_p[live_idx] = sub_t
            obs, _, d_p, _ = strat_env.step(a_p, t_p)
            nw = d_p & (~fin)
            if nw.any():
                fin |= nw
                won |= nw & strat_env.won
                sr[nw] = (strat_env.hour[nw].float() / strat_env.max_hours[nw].float().clamp(min=1.0)).clamp(0.0, 1.0)
                sc[nw] = strat_env.last_vanilla_score[nw]
                col[nw] = strat_env.peak_colonists[nw]
                sav[nw] = strat_env.ally_saves[nw]
                rev[nw] = strat_env.ally_revivals[nw]
                arm_snap[nw] = strat_env.army[nw]
            if fin.all():
                break

        if won.any():
            wa = arm_snap[won].mean(dim=0).cpu().tolist()
            army_telemetry[model_tag] = {
                "winners_mean_colonists": round(float(col[won].mean().item()), 1),
                "winners_max_colonists": round(float(col[won].max().item()), 1),
                "winners_mean_army_R_So_Sn_Hv": [round(x, 2) for x in wa],
            }
        else:
            fa = arm_snap[fin].mean(dim=0).cpu().tolist() if fin.any() else [0.0, 0.0, 0.0, 0.0]
            army_telemetry[model_tag] = {
                "winners_mean_colonists": 0.0,
                "winners_max_colonists": 0.0,
                "all_mean_army_R_So_Sn_Hv": [round(x, 2) for x in fa],
            }

        t_stats: Dict[str, List[tuple]] = defaultdict(list)
        p_stats: Dict[int, List[tuple]] = defaultdict(list)
        for tid, pid, w_f, sr_v, sc_v, c_v, sv_v, rv_v in zip(
            init_themes, init_personas, won.cpu().tolist(), sr.cpu().tolist(), sc.cpu().tolist(), col.cpu().tolist(), sav.cpu().tolist(), rev.cpu().tolist()
        ):
            row = (1.0 if w_f else 0.0, sr_v, sc_v, c_v, sv_v, rv_v)
            t_stats[THEME_NAMES.get(tid, f"T{tid}")].append(row)
            p_stats[int(pid)].append(row)

        for t_code, rows in sorted(t_stats.items()):
            if t_code not in per_theme:
                per_theme[t_code] = {}
            win_rows = [x[3] for x in rows if x[0] > 0.5]
            per_theme[t_code][model_tag] = {
                "matches": len(rows),
                "win_rate": round(float(np.mean([x[0] for x in rows])), 4),
                "mean_survival_ratio": round(float(np.mean([x[1] for x in rows])), 4),
                "mean_vanilla_score": round(float(np.mean([x[2] for x in rows])), 1),
                "mean_peak_colonists": round(float(np.mean([x[3] for x in rows])), 1),
                "winners_mean_colonists": round(float(np.mean(win_rows)), 1) if win_rows else 0.0,
            }

        for p_id in range(NUM_PERSONAS):
            p_name = PERSONA_NAMES[p_id]
            rows = p_stats.get(p_id, [])
            if not rows:
                continue
            win_rows = [x[3] for x in rows if x[0] > 0.5]
            persona_results[p_name][model_tag] = {
                "matches": len(rows),
                "win_rate": round(float(np.mean([x[0] for x in rows])), 4),
                "mean_survival_ratio": round(float(np.mean([x[1] for x in rows])), 4),
                "mean_vanilla_score": round(float(np.mean([x[2] for x in rows])), 1),
                "mean_peak_colonists": round(float(np.mean([x[3] for x in rows])), 1),
                "winners_mean_colonists": round(float(np.mean(win_rows)), 1) if win_rows else 0.0,
                "mean_ally_saves": round(float(np.mean([x[4] for x in rows])), 2),
                "mean_ally_revivals": round(float(np.mean([x[5] for x in rows])), 2),
            }

    # 4. Pure Solo / Zero-Interference Check (`coop_interference = False`, Hard `0.88`, B = 512)
    solo_env = BatchVanillaCoopEnv(
        test_npz,
        batch_size=512,
        device=device,
        decision_interval_hours=4,
        strictness_level=1.0,
        coop_interference=False,
        encroachment_scale=0.0,
        seed=40400,
    )
    solo_hard = {
        "trained_in_solo_hard": evaluate_policy(v3_policy, solo_env, episodes_batches=1, difficulty=0.88),
        "baseline_v2_in_solo_hard": evaluate_policy(v2_policy, solo_env, episodes_batches=1, difficulty=0.88),
    }

    return {
        "coop_difficulty_tiers": coop_tier_results,
        "army_and_colonist_telemetry_hard_085": army_telemetry,
        "coop_per_theme_hard_085": per_theme,
        "per_persona_synergy_hard_085": persona_results,
        "solo_no_interference_hard_088": solo_hard,
    }


def main() -> None:
    parser = argparse.ArgumentParser(description="Stage-3/4/5/6/7 Sim-to-Real Co-op MARL Training + Fast Benchmark")
    parser.add_argument("--ppo-updates", type=int, default=220)
    parser.add_argument("--ppo-horizon", type=int, default=128)
    parser.add_argument("--gamma", type=float, default=0.995)
    parser.add_argument("--ppo-lr", type=float, default=1.0e-4)
    parser.add_argument("--ent-coef", type=float, default=0.008)
    parser.add_argument("--strictness-start", type=float, default=1.00)
    parser.add_argument("--bc-rewarm", action="store_true")
    parser.add_argument("--reset-critic", action="store_true")
    parser.add_argument("--run-name", type=str, default="prod_vanilla_v7_converged")
    parser.add_argument("--init-ckpt", type=str, default="")
    parser.add_argument("--wave-curriculum", action="store_true")
    parser.add_argument("--wave-start-stage", type=int, default=1)
    parser.add_argument("--wave-fullmatch-prob", type=float, default=0.50)
    parser.add_argument("--milestone-shaping", action="store_true")
    parser.add_argument("--pure-outcome", action="store_true")
    args = parser.parse_args()

    train_npz = ROOT / "data" / "real_train_graphs.npz"
    test_npz = ROOT / "data" / "real_test_graphs.npz"
    runs_dir = ROOT / "runs"
    v8_prev_pt = runs_dir / "prod_vanilla_v8_wave_curriculum" / "tab_teammate_vanilla.pt"
    v7_prev_pt = runs_dir / "prod_vanilla_v7_part2" / "tab_teammate_vanilla.pt"
    v6_prev_pt = runs_dir / "prod_vanilla_v6_exact_zxrules" / "tab_teammate_vanilla.pt"
    v5_prev_pt = runs_dir / "prod_vanilla_v5_sim2real" / "tab_teammate_vanilla.pt"
    v4_prev_pt = runs_dir / "prod_vanilla_v4_calibrated" / "tab_teammate_vanilla.pt"
    v3_prev_pt = runs_dir / "prod_vanilla_v3_coop" / "tab_teammate_vanilla.pt"
    v2_pt = runs_dir / "prod_vanilla_v2_extended" / "tab_teammate_vanilla.pt"
    if not v2_pt.exists():
        v2_pt = runs_dir / "prod_vanilla_v2_strict" / "tab_teammate_vanilla.pt"
    baseline_pt = (
        v8_prev_pt if v8_prev_pt.exists()
        else (v7_prev_pt if v7_prev_pt.exists()
              else (v6_prev_pt if v6_prev_pt.exists()
                    else (v5_prev_pt if v5_prev_pt.exists()
                          else (v4_prev_pt if v4_prev_pt.exists()
                                else (v3_prev_pt if v3_prev_pt.exists() else v2_pt)))))
    )
    init_pt = Path(args.init_ckpt) if args.init_ckpt else baseline_pt

    v3_run_dir = runs_dir / args.run_name
    models_dir = ROOT / "models"
    models_dir.mkdir(parents=True, exist_ok=True)

    prod_onnx = models_dir / "tab_teammate_vanilla.onnx"
    v6_archive_onnx = models_dir / "tab_teammate_vanilla_v6_exact_zxrules.onnx"
    if prod_onnx.exists() and not v6_archive_onnx.exists():
        shutil.copy2(prod_onnx, v6_archive_onnx)

    t0 = time.perf_counter()
    cfg = TrainConfig(
        npz_corpus_path=str(train_npz),
        out_dir=str(v3_run_dir),
        env_batch_size=512,
        decision_interval_hours=4,
        synth_rollout_steps=660,
        bc_epochs=6,
        bc_minibatch_size=2048,
        bc_lr=1.2e-3,
        ppo_updates=args.ppo_updates,
        ppo_horizon=args.ppo_horizon,
        ppo_epochs=3,
        ppo_minibatch_size=2048,
        ppo_lr=args.ppo_lr,
        gamma=args.gamma,
        ent_coef=args.ent_coef,
        init_checkpoint_path=str(init_pt),
        reset_critic_on_init=bool(args.reset_critic),
        bc_rewarm_on_init=bool(args.bc_rewarm),
        critic_warmup_updates=4 if args.reset_critic else 0,
        strictness_start=args.strictness_start,
        strictness_end=1.00,
        coop_interference=True,
        encroachment_scale=1.05,
        use_fcp_teammate_pool=True,
        fcp_runs_root=str(runs_dir),
        wave_curriculum=bool(args.wave_curriculum),
        wave_start_stage=int(args.wave_start_stage),
        wave_fullmatch_prob=float(args.wave_fullmatch_prob),
        milestone_shaping=bool(args.milestone_shaping or args.wave_curriculum),
        pure_outcome_rewards=bool(args.pure_outcome),
        seed=20261220,
    )
    v3_train_summary = run_training_pipeline(cfg)
    sec_per_upd = v3_train_summary["elapsed_sec"] / max(1, cfg.ppo_updates)
    print(f"[{args.run_name}] Done in {v3_train_summary['elapsed_sec']:.1f}s ({sec_per_upd:.2f}s / PPO update)", flush=True)

    dev = torch.device(cfg.device)
    v3_policy = VanillaCoopGraphPolicy().to(dev)
    v3_ckpt = torch.load(v3_run_dir / "tab_teammate_vanilla.pt", map_location=dev, weights_only=False)
    load_macro_weights_compat(v3_policy, v3_ckpt)

    v2_policy = VanillaCoopGraphPolicy().to(dev)
    v2_ckpt = torch.load(baseline_pt, map_location=dev, weights_only=False)
    load_macro_weights_compat(v2_policy, v2_ckpt)

    export_policy_to_onnx(v3_policy, prod_onnx)
    ort_bench = benchmark_onnx_runtime_cpu(v3_policy, prod_onnx)
    suite_eval = evaluate_v3_coop_and_solo_suite(v3_policy, v2_policy, test_npz, runs_dir, dev)
    print(f"[{args.run_name} Held-Out Evaluation]\n" + json.dumps(suite_eval, indent=2, ensure_ascii=False), flush=True)

    corpus_info = {}
    split_json = ROOT / "data" / "corpus_v3_split.json"
    if split_json.exists():
        corpus_info = json.loads(split_json.read_text(encoding="utf-8"))

    out_report = {
        "run_name": args.run_name,
        "baseline_checkpoint": str(baseline_pt),
        "corpus_v3": corpus_info,
        "v3_training": v3_train_summary,
        "v3_sec_per_ppo_update": round(sec_per_upd, 2),
        "onnx_runtime_cpu": ort_bench,
        "heldout_coop_and_solo_evaluation": suite_eval,
        "total_wall_sec": round(time.perf_counter() - t0, 2),
    }
    report_json = json.dumps(out_report, indent=2, ensure_ascii=False)
    (models_dir / f"benchmark_{args.run_name}.json").write_text(report_json, encoding="utf-8")
    (models_dir / "benchmark_v3_coop.json").write_text(report_json, encoding="utf-8")


if __name__ == "__main__":
    main()
