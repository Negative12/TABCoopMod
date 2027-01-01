"""GPU PPO Trainer for Micro v7 (Pure Native Atomic Precision Coordinates — Zero Rule Shortcuts).

Trains `MicroV7PolicyNet` end-to-end via pure RL (CTDE PPO, zero rule imitation!) on `BatchMicroV7Sandbox`
across all 12 TAB tactical scenarios (`S0..S10` + `S11_VO900TightWall`), evaluates held-out 720-arena
metrics (including 24-bin angular balance `theta24_max_pct` and `S11_VO900TightWall` win rate),
exports dynamic-N ONNX (`cmd_logits [N, 21]`, `move_dxdy [N, 2]`, `atk_dxdy [N, 2]`), verifies
PyTorch-vs-ONNX parity, and benchmarks single-thread CPU latency (`N = 5..150`).
"""

from __future__ import annotations

import argparse
import copy
import json
from pathlib import Path
import sys
import time
from typing import Any, Callable, Dict, List, Tuple
import numpy as np
import onnxruntime as ort
import torch
import torch.nn as nn
import torch.nn.functional as F

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from tab_ai_prep.micro_sandbox import K_ALLY, K_ENEMY, MAX_STEPS, U_MAX
from tab_ai_prep.micro_v7_policy import (
    N_RAD,
    N_THETA,
    MicroV7PolicyNet,
    export_micro_v7_onnx,
)
from tab_ai_prep.micro_v7_sandbox import (
    ALLY_FEAT_V7_DIM,
    BLDG_FEAT_V7_DIM,
    CMD_ATTACK_MOVE,
    CMD_FOCUS_ENEMY_0,
    CMD_MOVE_TO,
    CMD_SET_NEAREST,
    CMD_SET_STRONGEST,
    CMD_STOP,
    ENEMY_FEAT_V7_DIM,
    K_BLDG_V7,
    NUM_CMD_V7,
    NUM_SCENARIOS_V7,
    NUM_TRIAGE_ACT,
    SCENARIO_NAMES_V7,
    SELF_FEAT_V7_DIM,
    TRIAGE_CTX_DIM,
    TRIAGE_DEMOLISH,
    TRIAGE_WALL,
    BatchMicroV7Sandbox,
)


@torch.no_grad()
def evaluate_micro_v7_policy(
    val_env: BatchMicroV7Sandbox,
    act_fn: Callable[[BatchMicroV7Sandbox, Dict[str, torch.Tensor]], Dict[str, torch.Tensor]],
    seed: int = 99991,
    max_steps: int = MAX_STEPS + 2,
) -> Dict[str, Any]:
    val_env.rng.manual_seed(seed)
    obs = val_env.reset()
    B = val_env.B
    done_seen = torch.zeros(B, dtype=torch.bool, device=val_env.device)

    wins = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    kills = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    sp_kills = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    u_lost = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    b_lost = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    woken = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    cancels = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    sn_str = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    sn_tot = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    pickups = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    haz_woken = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    outer_sea_w = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    avalanches = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    outward_kite = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    stuck_s = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    stop_c = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    move_c = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    atkm_c = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    focus_c = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    move_dist = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    tri_walls = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    tri_dems = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    wood_lks = torch.zeros(B, dtype=torch.float32, device=val_env.device)

    theta24_cnt = torch.zeros(N_THETA, dtype=torch.float32, device=val_env.device)
    rad12_cnt = torch.zeros(N_RAD, dtype=torch.float32, device=val_env.device)
    scens = val_env.scenario_id.clone()
    ep_ret = torch.zeros(B, dtype=torch.float32, device=val_env.device)

    for _ in range(max_steps):
        out = act_fn(val_env, obs)
        cmd = out["cmd"]
        dxdy = out["dxdy"]
        ua_act = val_env.u_alive & (~done_seen).unsqueeze(-1)
        need_c = ua_act & ((cmd == CMD_MOVE_TO) | (cmd == CMD_ATTACK_MOVE))
        if need_c.any() and "theta" in out and "rad" in out:
            th_sel = out["theta"][need_c].clamp(0, N_THETA - 1)
            r_sel = out["rad"][need_c].clamp(0, N_RAD - 1)
            theta24_cnt.scatter_add_(0, th_sel, torch.ones_like(th_sel, dtype=torch.float32))
            rad12_cnt.scatter_add_(0, r_sel, torch.ones_like(r_sel, dtype=torch.float32))

        obs, rew, dones, info = val_env.step_v7(cmd, dxdy, triage_act=out.get("triage_act"))
        active = ~done_seen
        ep_ret += torch.where(active, rew.sum(dim=-1), torch.zeros_like(ep_ret))
        newly_done = active & dones
        if newly_done.any():
            wins = torch.where(newly_done, info["won"].float(), wins)
            kills = torch.where(newly_done, info["kills"], kills)
            sp_kills = torch.where(newly_done, info["special_kills"], sp_kills)
            u_lost = torch.where(newly_done, info["units_lost"], u_lost)
            b_lost = torch.where(newly_done, info["bldgs_lost"], b_lost)
            woken = torch.where(newly_done, info["woken_sleepers"], woken)
            cancels = torch.where(newly_done, info["windup_cancels"], cancels)
            sn_str = torch.where(newly_done, info["sniper_strongest_shots"], sn_str)
            sn_tot = torch.where(newly_done, info["sniper_total_shots"], sn_tot)
            pickups = torch.where(newly_done, info["pickups_collected"], pickups)
            haz_woken = torch.where(newly_done, info["hazards_woken"], haz_woken)
            outer_sea_w = torch.where(newly_done, info["outer_sea_woken"], outer_sea_w)
            avalanches = torch.where(newly_done, info["noise_avalanches"], avalanches)
            outward_kite = torch.where(newly_done, info["outward_kite_steps"], outward_kite)
            stuck_s = torch.where(newly_done, info["stuck_steps"], stuck_s)
            stop_c = torch.where(newly_done, info["stop_cmds"], stop_c)
            move_c = torch.where(newly_done, info["move_cmds"], move_c)
            atkm_c = torch.where(newly_done, info["atkmove_cmds"], atkm_c)
            focus_c = torch.where(newly_done, info["ptr_enemy_acts"], focus_c)
            move_dist = torch.where(newly_done, info["mean_move_dist"], move_dist)
            tri_walls = torch.where(newly_done, info["triage_walls"], tri_walls)
            tri_dems = torch.where(newly_done, info["triage_demolishes"], tri_dems)
            wood_lks = torch.where(newly_done, info["wood_locks"], wood_lks)
            done_seen |= newly_done
            if done_seen.all():
                break

    per_scen_wr: Dict[str, float] = {}
    for sc in range(NUM_SCENARIOS_V7):
        m = scens == sc
        per_scen_wr[SCENARIO_NAMES_V7[sc]] = round(float(wins[m].mean().item()), 4) if m.any() else 0.0

    sn_tot_sum = float(sn_tot.sum().item())
    th_tot = float(theta24_cnt.sum().item())
    r_tot = float(rad12_cnt.sum().item())
    th_max_pct = round(100.0 * float(theta24_cnt.max().item()) / max(1.0, th_tot), 1) if th_tot > 0.5 else 0.0
    r_max_pct = round(100.0 * float(rad12_cnt.max().item()) / max(1.0, r_tot), 1) if r_tot > 0.5 else 0.0
    return {
        "win_rate": round(float(wins.mean().item()), 4),
        "per_scenario_wr": per_scen_wr,
        "mean_return": round(float(ep_ret.mean().item()), 2),
        "mean_kills": round(float(kills.mean().item()), 2),
        "mean_special_kills": round(float(sp_kills.mean().item()), 2),
        "mean_units_lost": round(float(u_lost.mean().item()), 2),
        "mean_bldgs_lost": round(float(b_lost.mean().item()), 2),
        "mean_woken_sleepers": round(float(woken.mean().item()), 2),
        "mean_hazards_woken": round(float(haz_woken.mean().item()), 2),
        "mean_outer_sea_woken": round(float(outer_sea_w.mean().item()), 2),
        "mean_noise_avalanches": round(float(avalanches.mean().item()), 2),
        "mean_outward_kite_steps": round(float(outward_kite.mean().item()), 2),
        "mean_stuck_steps": round(float(stuck_s.mean().item()), 2),
        "mean_pickups_collected": round(float(pickups.mean().item()), 2),
        "mean_windup_cancels": round(float(cancels.mean().item()), 2),
        "sniper_strongest_pct": round(100.0 * float(sn_str.sum().item()) / max(1.0, sn_tot_sum), 1),
        "mean_stop_cmds": round(float(stop_c.mean().item()), 1),
        "mean_move_cmds": round(float(move_c.mean().item()), 1),
        "mean_atkmove_cmds": round(float(atkm_c.mean().item()), 1),
        "mean_focus_cmds": round(float(focus_c.mean().item()), 1),
        "mean_move_dist": round(float(move_dist.mean().item()), 2),
        "mean_triage_walls": round(float(tri_walls.mean().item()), 2),
        "mean_triage_demolishes": round(float(tri_dems.mean().item()), 2),
        "mean_wood_locks": round(float(wood_lks.mean().item()), 2),
        "theta24_total": int(th_tot),
        "theta24_max_pct": th_max_pct,
        "rad12_max_pct": r_max_pct,
        "theta24_counts": [int(x) for x in theta24_cnt.cpu().tolist()],
        "rad12_counts": [int(x) for x in rad12_cnt.cpu().tolist()],
    }


@torch.no_grad()
def probe_far_ood_return(policy: MicroV7PolicyNet, device: str) -> Tuple[int, int]:
    """Tests genuinely far-wilderness OOD runaway recovery (`d=35/50c` under `GOAL_PATROL_DEFEND` at CC)
    without penalizing healthy perimeter patrolling or clearing at `d=14..24c`!"""
    ok = 0
    tot = 0
    for ut in (0, 1):
        for dist, has_tents in ((35.0, True), (50.0, True)):
            for ux_d, uy_d in ((1.0, 0.0), (-1.0, 0.0), (0.0, 1.0), (0.0, -1.0)):
                tot += 1
                sf = torch.zeros((1, SELF_FEAT_V7_DIM), device=device)
                sf[0, ut] = 1.0
                sf[0, 4] = 1.0
                sf[0, 8] = 1.0
                rx_cc, ry_cc = -ux_d * dist, -uy_d * dist
                sf[0, 9] = min(1.5, dist / 28.0)
                sf[0, 10] = max(-1.5, min(1.5, rx_cc / 28.0))
                sf[0, 11] = max(-1.5, min(1.5, ry_cc / 28.0))
                sf[0, 13:29] = 1.0
                sf[0, 29] = 1.0  # GOAL_PATROL_DEFEND at CC
                sf[0, 33] = sf[0, 10]
                sf[0, 34] = sf[0, 11]
                sf[0, 35] = sf[0, 9]
                sf[0, 36] = 0.50
                sf[0, 37] = sf[0, 10]
                sf[0, 38] = sf[0, 11]
                sf[0, 41] = 1.0
                sf[0, 44] = 0.5
                sf[0, 45] = 1.5
                sf[0, 49] = 1.0

                et = torch.zeros((1, K_ENEMY, ENEMY_FEAT_V7_DIM), device=device)
                em = torch.zeros((1, K_ENEMY), dtype=torch.bool, device=device)
                at = torch.zeros((1, K_ALLY, ALLY_FEAT_V7_DIM), device=device)
                am = torch.zeros((1, K_ALLY), dtype=torch.bool, device=device)
                bt = torch.zeros((1, K_BLDG_V7, BLDG_FEAT_V7_DIM), device=device)
                bm = torch.zeros((1, K_BLDG_V7), dtype=torch.bool, device=device)
                bm[0, 0] = True
                bt[0, 0, 0] = max(-1.5, min(1.5, rx_cc / 24.0))
                bt[0, 0, 1] = max(-1.5, min(1.5, ry_cc / 24.0))
                bt[0, 0, 2] = min(1.5, dist / 24.0)
                bt[0, 0, 3] = 1.0
                bt[0, 0, 5] = 1.0
                bt[0, 0, 6] = 1.5
                if has_tents:
                    for k, (bx, by) in enumerate([(8, 0), (-8, 0), (0, 8), (0, -8)], start=1):
                        bm[0, k] = True
                        rbx, rby = bx + rx_cc, by + ry_cc
                        bt[0, k, 0] = max(-1.5, min(1.5, rbx / 24.0))
                        bt[0, k, 1] = max(-1.5, min(1.5, rby / 24.0))
                        bt[0, k, 2] = min(1.5, float(np.hypot(rbx, rby)) / 24.0)
                        bt[0, k, 3] = 1.0
                        bt[0, k, 6] = 1.5
                lg, mv, ak = policy.infer_deterministic_flat(sf, et, em, at, am, bt, bm)
                c = int(lg[0].argmax(-1).item())
                if c in (CMD_MOVE_TO, CMD_ATTACK_MOVE):
                    dxy = mv[0] if c == CMD_MOVE_TO else ak[0]
                    dot_in = float(dxy[0].item()) * (-ux_d) + float(dxy[1].item()) * (-uy_d)
                    if dot_in > 0.4:
                        ok += 1
                elif c == CMD_STOP and dist <= 15.0 and ut == 0:
                    ok += 1
    return ok, tot


def verify_and_benchmark_v7_onnx(
    policy: MicroV7PolicyNet,
    onnx_path: Path,
    include_triage: bool = False,
) -> Tuple[float, Dict[str, Dict[str, float]]]:
    so = ort.SessionOptions()
    so.intra_op_num_threads = 1
    so.inter_op_num_threads = 1
    so.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
    sess = ort.InferenceSession(str(onnx_path), sess_options=so, providers=["CPUExecutionProvider"])

    # Numeric parity check across dynamic batch sizes N = 1, 7, 25
    policy_cpu = policy.to("cpu").eval()
    max_err = 0.0
    rng = np.random.default_rng(20261227)
    for n in (1, 7, 25):
        sf = rng.normal(0.0, 0.4, size=(n, SELF_FEAT_V7_DIM)).astype(np.float32)
        sf[:, 13:29] = rng.uniform(0.3, 1.0, size=(n, 16)).astype(np.float32)
        et = rng.normal(0.0, 0.4, size=(n, K_ENEMY, ENEMY_FEAT_V7_DIM)).astype(np.float32)
        et[:, :, 2] = np.hypot(et[:, :, 0], et[:, :, 1])
        et[:, :, 6] = (rng.uniform(0.0, 1.0, size=(n, K_ENEMY)) > 0.3).astype(np.float32)
        em = rng.uniform(0.0, 1.0, size=(n, K_ENEMY)) > 0.2
        at = rng.normal(0.0, 0.4, size=(n, K_ALLY, ALLY_FEAT_V7_DIM)).astype(np.float32)
        at[:, :, 2] = np.hypot(at[:, :, 0], at[:, :, 1])
        am = rng.uniform(0.0, 1.0, size=(n, K_ALLY)) > 0.2
        bt = rng.normal(0.0, 0.4, size=(n, K_BLDG_V7, BLDG_FEAT_V7_DIM)).astype(np.float32)
        bt[:, :, 2] = np.hypot(bt[:, :, 0], bt[:, :, 1])
        bm = rng.uniform(0.0, 1.0, size=(n, K_BLDG_V7)) > 0.2
        tc = rng.uniform(0.0, 1.0, size=(K_BLDG_V7, TRIAGE_CTX_DIM)).astype(np.float32)
        tm = np.ones((K_BLDG_V7, NUM_TRIAGE_ACT), dtype=bool)
        tm[:, 1:] = rng.uniform(0.0, 1.0, size=(K_BLDG_V7, NUM_TRIAGE_ACT - 1)) > 0.4

        feed_v: Dict[str, np.ndarray] = {
            "self_feat": sf, "enemy_tokens": et, "enemy_mask": em,
            "ally_tokens": at, "ally_mask": am, "bldg_tokens": bt, "bldg_mask": bm,
        }
        if include_triage:
            feed_v["bldg_triage_ctx"] = tc
            feed_v["bldg_triage_mask"] = tm
            with torch.no_grad():
                pt_lg, pt_mv, pt_ak, pt_tr = policy_cpu.infer_deterministic_flat_with_triage(
                    torch.from_numpy(sf), torch.from_numpy(et), torch.from_numpy(em),
                    torch.from_numpy(at), torch.from_numpy(am), torch.from_numpy(bt), torch.from_numpy(bm),
                    torch.from_numpy(tc), torch.from_numpy(tm),
                )
            ort_lg, ort_mv, ort_ak, ort_tr = sess.run(["cmd_logits", "move_dxdy", "atk_dxdy", "triage_logits"], feed_v)
            tr_ok = tm
            if tr_ok.any():
                max_err = max(max_err, float(np.max(np.abs(pt_tr.numpy()[tr_ok] - ort_tr[tr_ok]))))
        else:
            with torch.no_grad():
                pt_lg, pt_mv, pt_ak = policy_cpu.infer_deterministic_flat(
                    torch.from_numpy(sf), torch.from_numpy(et), torch.from_numpy(em),
                    torch.from_numpy(at), torch.from_numpy(am), torch.from_numpy(bt), torch.from_numpy(bm),
                )
            ort_lg, ort_mv, ort_ak = sess.run(["cmd_logits", "move_dxdy", "atk_dxdy"], feed_v)
        max_err = max(
            max_err,
            float(np.max(np.abs(pt_lg.numpy() - ort_lg))),
            float(np.max(np.abs(pt_mv.numpy() - ort_mv))),
            float(np.max(np.abs(pt_ak.numpy() - ort_ak))),
        )

    bench: Dict[str, Dict[str, float]] = {}
    for n in (5, 25, 100, 150):
        feed = {
            "self_feat": np.zeros((n, SELF_FEAT_V7_DIM), dtype=np.float32),
            "enemy_tokens": np.zeros((n, K_ENEMY, ENEMY_FEAT_V7_DIM), dtype=np.float32),
            "enemy_mask": np.ones((n, K_ENEMY), dtype=bool),
            "ally_tokens": np.zeros((n, K_ALLY, ALLY_FEAT_V7_DIM), dtype=np.float32),
            "ally_mask": np.ones((n, K_ALLY), dtype=bool),
            "bldg_tokens": np.zeros((n, K_BLDG_V7, BLDG_FEAT_V7_DIM), dtype=np.float32),
            "bldg_mask": np.ones((n, K_BLDG_V7), dtype=bool),
        }
        if include_triage:
            feed["bldg_triage_ctx"] = np.zeros((K_BLDG_V7, TRIAGE_CTX_DIM), dtype=np.float32)
            feed["bldg_triage_mask"] = np.ones((K_BLDG_V7, NUM_TRIAGE_ACT), dtype=bool)
        for _ in range(5):
            sess.run(None, feed)
        times = []
        for _ in range(40):
            t0 = time.perf_counter()
            sess.run(None, feed)
            times.append((time.perf_counter() - t0) * 1000.0)
        bench[f"N={n}"] = {
            "mean_ms": round(float(np.mean(times)), 3),
            "p95_ms": round(float(np.percentile(times, 95)), 3),
        }
    return max_err, bench


def main() -> None:
    parser = argparse.ArgumentParser(description="GPU PPO training for Micro v7 Precision-Coordinate Policy")
    parser.add_argument("--batch-size", type=int, default=256)
    parser.add_argument("--updates", type=int, default=260)
    parser.add_argument("--horizon", type=int, default=64)
    parser.add_argument("--lr", type=float, default=3.0e-4)
    parser.add_argument("--gamma", type=float, default=0.985)
    parser.add_argument("--gae-lambda", type=float, default=0.95)
    parser.add_argument("--ent-coef", type=float, default=0.015)
    parser.add_argument("--d-model", type=int, default=128)
    parser.add_argument("--target-kl", type=float, default=0.045)
    parser.add_argument("--eval-every", type=int, default=20)
    parser.add_argument("--init-checkpoint", type=str, default="", help="Optional Micro v7 .pt state_dict")
    parser.add_argument("--critic-warmup", type=int, default=0, help="Updates to train ONLY critic_head first")
    parser.add_argument("--reset-critic", action="store_true", help="Re-init critic_head when warm-starting onto new reward scale")
    parser.add_argument("--reset-cmd-head", action="store_true", help="Re-init cmd_base_head & focus_cls_head for unbiased 6-class warm-start")
    parser.add_argument("--reset-rad-head", action="store_true", help="Re-init rad_mlp & res_mlp to break prior radial bin collapse")
    parser.add_argument("--train-triage", action="store_true", help="Jointly train & export v8_14 per-building neural triage head [16, 3]")
    parser.add_argument("--triage-only", action="store_true", help="Freeze unit backbone & train ONLY triage_head + triage_critic with per-building GAE (~3 min!)")
    parser.add_argument("--focus-triage-only", action="store_true", help="Freeze v8_8 trunk/coord/base heads & train ONLY focus_cls_head + triage_head + critics (zero rad12/AttackMove drift!)")
    parser.add_argument("--use-flat-focus", action="store_true", help="Use v8_8 native Flat-21 joint cmd+enemy_ptr logits instead of Hierarchical-6 focus_cls_head")
    parser.add_argument("--cmd-kl-coef", type=float, default=0.0, help="Forward-KL anchor weight on 6-way semantic cmd logits against init checkpoint (preserves StopHold>>AttackMove discipline while freeing MoveTo/Focus/Triage!)")
    parser.add_argument("--run-name", type=str, default="exp_micro_v7_0")
    parser.add_argument("--onnx-out", type=str, default="", help="Optional custom ONNX output path")
    args = parser.parse_args()
    if args.triage_only or args.focus_triage_only:
        args.train_triage = True

    device = "cuda" if torch.cuda.is_available() else "cpu"
    run_dir = ROOT / "runs" / args.run_name
    run_dir.mkdir(parents=True, exist_ok=True)
    onnx_out = Path(args.onnx_out) if args.onnx_out else (ROOT / "models" / f"tab_{args.run_name}.onnx")

    # Balanced 14-scenario curriculum grounded in real Day 0-15 TAB forensic evidence!
    if args.triage_only:
        # 55% S13_EdgeTriage + 45% live-critical peacetime/wave defense so triage learns exact HOLD vs WALL vs DEMOLISH!
        train_probs = (
            0.05, 0.00, 0.00, 0.05, 0.10, 0.05, 0.00, 0.00, 0.00, 0.05, 0.00, 0.08, 0.07, 0.55
        )
    elif args.focus_triage_only:
        # 28% S13_EdgeTriage + 72% balanced S0..S12 (heavy S2_Specials / S0 / S4 / S9 / S11 / S12) for focus_cls_head + triage_head!
        train_probs = (
            0.06, 0.02, 0.12, 0.05, 0.07, 0.06, 0.04, 0.04, 0.04, 0.07, 0.03, 0.06, 0.06, 0.28
        )
    elif args.train_triage:
        train_probs = (
            0.08,  # S0_Perimeter (multi-angle early perimeter defense under true 15-DefHP!)
            0.02,  # S1_ClearNoise
            0.06,  # S2_Specials
            0.05,  # S3_WaveFlank
            0.14,  # S4_GreedyBoom5Flank (critical 5-flank simultaneous defense under 15-DefHP!)
            0.07,  # S5_SoldierBurstNoise
            0.07,  # S6_Wave1 (55% 4R Trap/Ballista kite + 45% 10..12-unit naked Ranger-line Wave-1 volley!)
            0.05,  # S7_PickupKite
            0.05,  # S8_PeaceExpandClear (proactive outward slow-Walker expansion clearing!)
            0.14,  # S9_PerimeterScreenAndQuarryClear (must actively clear Quarry pocket while defending flanks!)
            0.03,  # S10_LargeSwarmFreeFire
            0.09,  # S11_VO900TightWall
            0.10,  # S12_Day0CalmOpening
            0.05,  # S13_EdgeTriage
        )
    else:
        train_probs = (
            0.02, 0.02, 0.08, 0.06, 0.10, 0.11, 0.08, 0.06, 0.08, 0.11, 0.04, 0.12, 0.12, 0.00
        )
    env = BatchMicroV7Sandbox(
        batch_size=args.batch_size,
        device=device,
        seed=20261227,
        scenario_probs=train_probs,
        randomize_dt=True,
    )
    val_env = BatchMicroV7Sandbox(
        batch_size=60 * NUM_SCENARIOS_V7,  # Exact 60 arenas x 13 scenarios = 780
        device=device,
        seed=99991,
        scenario_probs=None,
        randomize_dt=False,
    )

    policy = MicroV7PolicyNet(d_model=args.d_model, n_heads=4, use_flat_focus=bool(args.use_flat_focus)).to(device)
    if args.init_checkpoint and Path(args.init_checkpoint).exists():
        sd_load = torch.load(args.init_checkpoint, map_location=device, weights_only=True)
        # Zero-expand `self_enc.0.weight` cleanly when adding new fog-honest self_feat channels (e.g. 50 -> 51 vis_sleep_cnt)
        if "self_enc.0.weight" in sd_load:
            w0 = sd_load["self_enc.0.weight"]
            tgt_in = policy.self_enc[0].weight.shape[1]
            if w0.shape[1] < tgt_in:
                pad_w = torch.zeros((w0.shape[0], tgt_in - w0.shape[1]), dtype=w0.dtype, device=w0.device)
                sd_load["self_enc.0.weight"] = torch.cat([w0, pad_w], dim=1)
                print(f"[MicroV7] Zero-expanded self_enc.0.weight {w0.shape[1]} -> {tgt_in}", flush=True)
        # Zero-expand `triage_head.0.weight` & `triage_critic.0.weight` cleanly when TRIAGE_CTX_DIM grows (e.g. 5 -> 7)
        for tk_w, mod_t in (("triage_head.0.weight", policy.triage_head[0]), ("triage_critic.0.weight", policy.triage_critic[0])):
            if tk_w in sd_load:
                wt0 = sd_load[tk_w]
                tgt_tin = mod_t.weight.shape[1]
                if wt0.shape[1] < tgt_tin:
                    pad_tw = torch.zeros((wt0.shape[0], tgt_tin - wt0.shape[1]), dtype=wt0.dtype, device=wt0.device)
                    sd_load[tk_w] = torch.cat([wt0, pad_tw], dim=1)
                    print(f"[MicroV7] Zero-expanded {tk_w} {wt0.shape[1]} -> {tgt_tin}", flush=True)
        if args.reset_critic:
            sd_load = {k: v for k, v in sd_load.items() if not k.startswith("critic_head.")}
        if args.reset_cmd_head:
            sd_load = {k: v for k, v in sd_load.items() if not (k.startswith("cmd_base_head.") or k.startswith("focus_cls_head."))}
        if args.reset_rad_head:
            sd_load = {k: v for k, v in sd_load.items() if not (k.startswith("rad_mlp.") or k.startswith("res_mlp.") or k == "res_log_std")}
        missing, unexpected = policy.load_state_dict(sd_load, strict=False)
        print(f"[MicroV7] Warm-started from {args.init_checkpoint} (reinit={len(missing)}, unexp={len(unexpected)})", flush=True)

    ref_policy = None
    if float(args.cmd_kl_coef) > 0.0 and args.init_checkpoint and Path(args.init_checkpoint).exists():
        ref_policy = copy.deepcopy(policy).to(device).eval()
        for rp in ref_policy.parameters():
            rp.requires_grad_(False)
        print(f"[MicroV7] Enabled 6-way semantic cmd forward-KL anchor (coef={args.cmd_kl_coef:.3f} -> {args.cmd_kl_coef*0.50:.3f})", flush=True)

    n_params = sum(p.numel() for p in policy.parameters())
    print(
        f"[MicroV7] Device={device}, Batch={args.batch_size}, Params={n_params:,}, "
        f"Updates={args.updates} x H={args.horizon}, d_model={args.d_model}",
        flush=True,
    )

    # 1. Random baseline sanity check across all 12 scenarios
    def _rand_fn(e: BatchMicroV7Sandbox, o: Dict[str, torch.Tensor]) -> Dict[str, torch.Tensor]:
        cmd = torch.randint(0, NUM_CMD_V7, (e.B, U_MAX), device=e.device)
        th = torch.randint(0, N_THETA, (e.B, U_MAX), device=e.device)
        rd = torch.randint(0, N_RAD, (e.B, U_MAX), device=e.device)
        res = torch.zeros((e.B, U_MAX, 2), dtype=torch.float32, device=e.device)
        return {"cmd": cmd, "theta": th, "rad": rd, "dxdy": policy.decode_polar_to_dxdy(th, rd, res)}

    rand_eval = evaluate_micro_v7_policy(val_env, _rand_fn)
    print(
        f"[Baseline Random] wr={rand_eval['win_rate']:.3f} kills={rand_eval['mean_kills']:.1f} "
        f"u_lost={rand_eval['mean_units_lost']:.2f} b_lost={rand_eval['mean_bldgs_lost']:.2f} "
        f"seaW={rand_eval['mean_outer_sea_woken']:.1f} | {rand_eval['per_scenario_wr']}",
        flush=True,
    )

    # 2. Pure RL GPU PPO Loop (CTDE, zero rule imitation!)
    base_params = [p for n, p in policy.named_parameters() if not (n.startswith("triage_head.") or n.startswith("triage_critic."))]
    triage_params = [p for n, p in policy.named_parameters() if (n.startswith("triage_head.") or n.startswith("triage_critic."))]
    optimizer = torch.optim.AdamW(
        [
            {"params": base_params, "lr": args.lr, "lr_mult": 1.0},
            {"params": triage_params, "lr": args.lr * (1.0 if args.triage_only else 5.0), "lr_mult": (1.0 if args.triage_only else 5.0)},
        ],
        eps=1e-5,
        weight_decay=1e-4,
    )
    H = args.horizon
    B = args.batch_size
    obs = env.reset()
    t0 = time.time()
    best_score = -1e9
    best_eval: Dict[str, Any] = {}
    history: List[Dict[str, Any]] = []

    def neural_greedy_fn(_e: BatchMicroV7Sandbox, o: Dict[str, torch.Tensor]) -> Dict[str, torch.Tensor]:
        return policy.act_and_value(o, deterministic=True)

    # Pre-allocate GPU rollout buffers once (reused across all updates -> zero allocator fragmentation)
    buf_sf = torch.empty((H, B, U_MAX, SELF_FEAT_V7_DIM), dtype=torch.float32, device=device)
    buf_et = torch.empty((H, B, U_MAX, K_ENEMY, ENEMY_FEAT_V7_DIM), dtype=torch.float32, device=device)
    buf_em = torch.empty((H, B, U_MAX, K_ENEMY), dtype=torch.bool, device=device)
    buf_at = torch.empty((H, B, U_MAX, K_ALLY, ALLY_FEAT_V7_DIM), dtype=torch.float32, device=device)
    buf_am = torch.empty((H, B, U_MAX, K_ALLY), dtype=torch.bool, device=device)
    buf_bt = torch.empty((H, B, U_MAX, K_BLDG_V7, BLDG_FEAT_V7_DIM), dtype=torch.float32, device=device)
    buf_bm = torch.empty((H, B, U_MAX, K_BLDG_V7), dtype=torch.bool, device=device)
    buf_al = torch.empty((H, B, U_MAX), dtype=torch.bool, device=device)
    buf_cmd = torch.empty((H, B, U_MAX), dtype=torch.long, device=device)
    buf_th = torch.empty((H, B, U_MAX), dtype=torch.long, device=device)
    buf_rad = torch.empty((H, B, U_MAX), dtype=torch.long, device=device)
    buf_res = torch.empty((H, B, U_MAX, 2), dtype=torch.float32, device=device)
    buf_lp = torch.empty((H, B, U_MAX), dtype=torch.float32, device=device)
    buf_val = torch.empty((H, B, U_MAX), dtype=torch.float32, device=device)
    buf_rew = torch.empty((H, B, U_MAX), dtype=torch.float32, device=device)
    buf_done = torch.empty((H, B), dtype=torch.float32, device=device)
    buf_tc = torch.empty((H, B, K_BLDG_V7, TRIAGE_CTX_DIM), dtype=torch.float32, device=device)
    buf_tm = torch.empty((H, B, K_BLDG_V7, NUM_TRIAGE_ACT), dtype=torch.bool, device=device)
    buf_ta = torch.empty((H, B, K_BLDG_V7), dtype=torch.long, device=device)
    buf_tlp = torch.empty((H, B, K_BLDG_V7), dtype=torch.float32, device=device)
    buf_tval = torch.empty((H, B, K_BLDG_V7), dtype=torch.float32, device=device)
    buf_trew = torch.empty((H, B, K_BLDG_V7), dtype=torch.float32, device=device)

    for upd in range(1, args.updates + 1):
        in_warmup = upd <= int(args.critic_warmup)
        eff_u = max(0, upd - int(args.critic_warmup))
        eff_tot = max(1, args.updates - int(args.critic_warmup))
        frac = 1.0 - max(0, eff_u - 1) / float(eff_tot)
        cur_lr = (args.lr * 2.5) if in_warmup else (args.lr * (0.20 + 0.80 * 0.5 * (1.0 + np.cos(np.pi * (1.0 - frac)))))
        for pg in optimizer.param_groups:
            pg["lr"] = cur_lr * float(pg.get("lr_mult", 1.0))
        ent_coef = args.ent_coef * (0.30 + 0.70 * frac)
        for name_p, p_t in policy.named_parameters():
            if args.triage_only:
                is_t_p = name_p.startswith("triage_head.") or name_p.startswith("triage_critic.")
                p_t.requires_grad_(name_p.startswith("triage_critic.") if in_warmup else is_t_p)
            elif args.focus_triage_only:
                is_ft_c = name_p.startswith("critic_head.") or name_p.startswith("triage_critic.")
                is_ft_a = (
                    name_p.startswith("focus_cls_head.")
                    or name_p.startswith("enemy_ptr_q.")
                    or name_p.startswith("enemy_ptr_k.")
                    or name_p.startswith("triage_head.")
                )
                p_t.requires_grad_(is_ft_c if in_warmup else (is_ft_c or is_ft_a))
            else:
                p_t.requires_grad_(("critic_head" in name_p or "triage_critic" in name_p) if in_warmup else True)

        policy.eval()
        with torch.no_grad():
            for t in range(H):
                buf_sf[t] = obs["self_feat"]
                buf_et[t] = obs["enemy_tokens"]
                buf_em[t] = obs["enemy_mask"]
                buf_at[t] = obs["ally_tokens"]
                buf_am[t] = obs["ally_mask"]
                buf_bt[t] = obs["bldg_tokens"]
                buf_bm[t] = obs["bldg_mask"]
                buf_al[t] = obs["unit_alive"]
                buf_tc[t] = obs["triage_ctx"]
                buf_tm[t] = obs["triage_mask"]

                act_out = policy.act_and_value(obs, deterministic=bool(args.triage_only))
                if args.triage_only:
                    # Keep frozen unit backbone deterministic while sampling triage_head stochastically for clean exploration!
                    obs_t_s = policy.act_and_value(obs, deterministic=False)
                    t_act_t = obs_t_s["triage_act"]
                    t_lp_t = obs_t_s["triage_log_prob"]
                    t_val_t = obs_t_s["triage_value"]
                else:
                    t_act_t = act_out["triage_act"] if args.train_triage else torch.zeros((B, K_BLDG_V7), dtype=torch.long, device=device)
                    t_lp_t = act_out["triage_log_prob"] if args.train_triage else torch.zeros((B, K_BLDG_V7), dtype=torch.float32, device=device)
                    t_val_t = act_out["triage_value"] if args.train_triage else torch.zeros((B, K_BLDG_V7), dtype=torch.float32, device=device)
                buf_cmd[t] = act_out["cmd"]
                buf_th[t] = act_out["theta"]
                buf_rad[t] = act_out["rad"]
                buf_res[t] = act_out["res_u"]
                buf_lp[t] = act_out["log_prob"]
                buf_val[t] = act_out["value"]
                buf_ta[t] = t_act_t
                buf_tlp[t] = t_lp_t
                buf_tval[t] = t_val_t

                obs, rew, dones, _info = env.step_v7(act_out["cmd"], act_out["dxdy"], triage_act=(t_act_t if args.train_triage else None))
                buf_rew[t] = rew
                buf_trew[t] = _info["triage_rew"]
                buf_done[t] = dones.float()

            nxt_out = policy.act_and_value(obs, deterministic=True)
            next_val = nxt_out["value"]
            next_tval = nxt_out["triage_value"]

        # GAE across `[H, B, U_MAX]` + dedicated Per-Building Triage GAE across `[H, B, 16]`!
        adv = torch.zeros_like(buf_rew)
        last_gae = torch.zeros((B, U_MAX), dtype=torch.float32, device=device)
        t_adv_buf = torch.zeros_like(buf_trew)
        last_tgae = torch.zeros((B, K_BLDG_V7), dtype=torch.float32, device=device)
        for t in reversed(range(H)):
            nxt_nonterm = (1.0 - buf_done[t]).unsqueeze(-1)
            nxt_v = next_val if t == H - 1 else buf_val[t + 1]
            delta = buf_rew[t] + args.gamma * nxt_v * nxt_nonterm - buf_val[t]
            last_gae = delta + args.gamma * args.gae_lambda * nxt_nonterm * last_gae
            adv[t] = last_gae

            nxt_tv = next_tval if t == H - 1 else buf_tval[t + 1]
            tdelta = buf_trew[t] + args.gamma * nxt_tv * nxt_nonterm - buf_tval[t]
            last_tgae = tdelta + args.gamma * args.gae_lambda * nxt_nonterm * last_tgae
            t_adv_buf[t] = last_tgae
        ret = adv + buf_val
        t_ret_buf = t_adv_buf + buf_tval

        # Flatten `[H, B]` -> `n_ar = H * B`, keeping `U_MAX` intact for CTDE critic
        n_ar = H * B
        f_sf = buf_sf.reshape(n_ar, U_MAX, SELF_FEAT_V7_DIM)
        f_et = buf_et.reshape(n_ar, U_MAX, K_ENEMY, ENEMY_FEAT_V7_DIM)
        f_em = buf_em.reshape(n_ar, U_MAX, K_ENEMY)
        f_at = buf_at.reshape(n_ar, U_MAX, K_ALLY, ALLY_FEAT_V7_DIM)
        f_am = buf_am.reshape(n_ar, U_MAX, K_ALLY)
        f_bt = buf_bt.reshape(n_ar, U_MAX, K_BLDG_V7, BLDG_FEAT_V7_DIM)
        f_bm = buf_bm.reshape(n_ar, U_MAX, K_BLDG_V7)
        f_al = buf_al.reshape(n_ar, U_MAX)
        f_cmd = buf_cmd.reshape(n_ar, U_MAX)
        f_th = buf_th.reshape(n_ar, U_MAX)
        f_rad = buf_rad.reshape(n_ar, U_MAX)
        f_res = buf_res.reshape(n_ar, U_MAX, 2)
        f_lp = buf_lp.reshape(n_ar, U_MAX)
        f_adv = adv.reshape(n_ar, U_MAX)
        f_ret = ret.reshape(n_ar, U_MAX)
        f_tc = buf_tc.reshape(n_ar, K_BLDG_V7, TRIAGE_CTX_DIM)
        f_tm = buf_tm.reshape(n_ar, K_BLDG_V7, NUM_TRIAGE_ACT)
        f_ta = buf_ta.reshape(n_ar, K_BLDG_V7)
        f_tlp = buf_tlp.reshape(n_ar, K_BLDG_V7)
        f_tadv = t_adv_buf.reshape(n_ar, K_BLDG_V7)
        f_tret = t_ret_buf.reshape(n_ar, K_BLDG_V7)
        # Normalize per-building triage advantages strictly over active triage choices (`WALL | DEMOLISH` legal!)
        f_tact_all = f_tm[:, :, TRIAGE_WALL] | f_tm[:, :, TRIAGE_DEMOLISH]
        if f_tact_all.any():
            tf_m = f_tact_all.float()
            tf_c = tf_m.sum().clamp(min=1.0)
            ta_mean = (f_tadv * tf_m).sum() / tf_c
            ta_std = (((f_tadv - ta_mean) ** 2 * tf_m).sum() / tf_c).sqrt().clamp(min=1e-6)
            f_tadv = (f_tadv - ta_mean) / ta_std

        al_f = f_al.float()
        al_cnt = al_f.sum().clamp(min=1.0)
        adv_mean = (f_adv * al_f).sum() / al_cnt
        adv_std = (((f_adv - adv_mean) ** 2 * al_f).sum() / al_cnt).sqrt().clamp(min=1e-6)
        f_adv = (f_adv - adv_mean) / adv_std

        policy.train()
        mb_size = 1024
        last_kl = 0.0
        early_stop_kl = False
        for _ep in range(3):
            if early_stop_kl:
                break
            perm = torch.randperm(n_ar, device=device)
            for s0 in range(0, n_ar, mb_size):
                mb = perm[s0 : s0 + mb_size]
                if args.triage_only:
                    t_active = f_tm[mb, :, TRIAGE_WALL] | f_tm[mb, :, TRIAGE_DEMOLISH]
                    if not t_active.any():
                        continue
                    t_lp_new, t_ent, t_val_new = policy.evaluate_triage_actions(
                        f_sf[mb], f_et[mb], f_em[mb], f_at[mb], f_am[mb], f_bt[mb], f_bm[mb],
                        f_al[mb], f_tc[mb], f_tm[mb], f_ta[mb], detach_backbone=True,
                    )
                    tm_f = t_active.float()
                    tm_sum = tm_f.sum().clamp(min=1.0)
                    tv_loss = (((t_val_new - f_tret[mb]) ** 2) * tm_f).sum() / tm_sum
                    if in_warmup:
                        loss = 0.5 * tv_loss
                    else:
                        t_lr = (t_lp_new - f_tlp[mb]).clamp(-5.0, 5.0)
                        t_ratio = torch.exp(t_lr)
                        with torch.no_grad():
                            last_kl = float((((t_ratio - 1.0) - t_lr) * tm_f).sum().item() / float(tm_sum.item()))
                        t_s1 = t_ratio * f_tadv[mb]
                        t_s2 = t_ratio.clamp(0.8, 1.2) * f_tadv[mb]
                        t_ploss = -(torch.min(t_s1, t_s2) * tm_f).sum() / tm_sum
                        t_eloss = (t_ent * tm_f).sum() / tm_sum
                        loss = t_ploss + 0.5 * tv_loss - ent_coef * t_eloss
                else:
                    if ref_policy is not None and not in_warmup:
                        new_lp, ent, vals, cur_cls_lg = policy.evaluate_actions(
                            f_sf[mb], f_et[mb], f_em[mb], f_at[mb], f_am[mb], f_bt[mb], f_bm[mb],
                            f_al[mb], f_cmd[mb], f_th[mb], f_rad[mb], f_res[mb],
                            return_cls_logits=True,
                        )
                    else:
                        new_lp, ent, vals = policy.evaluate_actions(
                            f_sf[mb], f_et[mb], f_em[mb], f_at[mb], f_am[mb], f_bt[mb], f_bm[mb],
                            f_al[mb], f_cmd[mb], f_th[mb], f_rad[mb], f_res[mb],
                        )
                        cur_cls_lg = None
                    m_f = f_al[mb].float()
                    m_sum = m_f.sum().clamp(min=1.0)
                    v_loss = (((vals - f_ret[mb]) ** 2) * m_f).sum() / m_sum
                    if in_warmup:
                        loss = 0.5 * v_loss
                    else:
                        log_ratio = (new_lp - f_lp[mb]).clamp(-5.0, 5.0)
                        ratio = torch.exp(log_ratio)
                        with torch.no_grad():
                            approx_kl = (((ratio - 1.0) - log_ratio) * m_f).sum() / m_sum
                            last_kl = float(approx_kl.item())
                        if args.target_kl > 0.0 and last_kl > args.target_kl:
                            early_stop_kl = True
                            break

                        surr1 = ratio * f_adv[mb]
                        surr2 = ratio.clamp(0.8, 1.2) * f_adv[mb]
                        p_loss = -(torch.min(surr1, surr2) * m_f).sum() / m_sum
                        e_loss = (ent * m_f).sum() / m_sum
                        loss = p_loss + 0.5 * v_loss - ent_coef * e_loss
                        if ref_policy is not None and cur_cls_lg is not None:
                            cur_cmd_kl = float(args.cmd_kl_coef) * (0.50 + 0.50 * frac)
                            with torch.no_grad():
                                ref_cls_lg = ref_policy.compute_cls_logits_batched(
                                    f_sf[mb], f_et[mb], f_em[mb], f_at[mb], f_am[mb], f_bt[mb], f_bm[mb],
                                )
                            ref_lp_c = F.log_softmax(ref_cls_lg, dim=-1)
                            cur_lp_c = F.log_softmax(cur_cls_lg, dim=-1)
                            ref_p_c = ref_lp_c.exp()
                            kl_cls = (ref_p_c * (ref_lp_c - cur_lp_c).clamp(-20.0, 20.0)).sum(dim=-1)
                            loss = loss + cur_cmd_kl * (kl_cls * m_f).sum() / m_sum
                    if args.train_triage:
                        t_active = f_tm[mb, :, TRIAGE_WALL] | f_tm[mb, :, TRIAGE_DEMOLISH]
                        if t_active.any():
                            t_lp_new, t_ent, t_val_new = policy.evaluate_triage_actions(
                                f_sf[mb], f_et[mb], f_em[mb], f_at[mb], f_am[mb], f_bt[mb], f_bm[mb],
                                f_al[mb], f_tc[mb], f_tm[mb], f_ta[mb],
                            )
                            tm_f = t_active.float()
                            tm_sum = tm_f.sum().clamp(min=1.0)
                            tv_loss = (((t_val_new - f_tret[mb]) ** 2) * tm_f).sum() / tm_sum
                            if in_warmup:
                                loss = loss + 0.5 * tv_loss
                            else:
                                t_ratio = torch.exp((t_lp_new - f_tlp[mb]).clamp(-5.0, 5.0))
                                t_s1 = t_ratio * f_tadv[mb]
                                t_s2 = t_ratio.clamp(0.8, 1.2) * f_tadv[mb]
                                t_ploss = -(torch.min(t_s1, t_s2) * tm_f).sum() / tm_sum
                                t_eloss = (t_ent * tm_f).sum() / tm_sum
                                loss = loss + 0.80 * t_ploss + 0.5 * tv_loss - (0.30 * ent_coef) * t_eloss

                optimizer.zero_grad(set_to_none=True)
                loss.backward()
                if args.triage_only:
                    # Clip actor (`triage_head`) and critic (`triage_critic`) independently so large MSE
                    # return gradients in `triage_critic` never starve `triage_head` PPO updates!
                    nn.utils.clip_grad_norm_(policy.triage_head.parameters(), 0.7)
                    nn.utils.clip_grad_norm_(policy.triage_critic.parameters(), 2.0)
                else:
                    if args.focus_triage_only:
                        nn.utils.clip_grad_norm_(
                            list(policy.focus_cls_head.parameters())
                            + list(policy.enemy_ptr_q.parameters())
                            + list(policy.enemy_ptr_k.parameters()),
                            0.7,
                        )
                        nn.utils.clip_grad_norm_(policy.critic_head.parameters(), 2.0)
                    else:
                        nn.utils.clip_grad_norm_(base_params, 0.7)
                    if args.train_triage:
                        nn.utils.clip_grad_norm_(policy.triage_head.parameters(), 0.7)
                        nn.utils.clip_grad_norm_(policy.triage_critic.parameters(), 2.0)
                optimizer.step()

        if upd % args.eval_every == 0 or upd == args.updates:
            policy.eval()
            ev = evaluate_micro_v7_policy(val_env, neural_greedy_fn)
            far_ok, far_tot = probe_far_ood_return(policy, device)
            # Pure tactical outcome selection (v10: ZERO `-1.5 * outer_sea_woken` anti-clearing penalty!)
            comp = (
                ev["win_rate"] * 100.0
                + ev["mean_return"] * 0.45
                - ev["mean_units_lost"] * 3.0
                - ev["mean_bldgs_lost"] * 6.0
                + (float(far_ok) / float(max(1, far_tot))) * 2.0
            )
            star = ""
            if comp > best_score:
                best_score = comp
                best_eval = dict(ev)
                best_eval["far_ood_return"] = f"{far_ok}/{far_tot}"
                torch.save(policy.state_dict(), run_dir / "tab_micro_v7_best.pt")
                star = "*"
            elapsed = time.time() - t0
            steps_done = upd * H * B
            history.append({"update": upd, "steps": steps_done, "elapsed_s": round(elapsed, 1), "comp": round(comp, 2), "kl": round(last_kl, 4), "far_ood_return": f"{far_ok}/{far_tot}", **ev})
            print(
                f"[MicroV7 {upd:3d}/{args.updates}] steps={steps_done:,} ({elapsed:5.1f}s) kl={last_kl:.3f} | "
                f"wr={ev['win_rate']:.3f} ret={ev['mean_return']:6.1f} kills={ev['mean_kills']:4.1f} "
                f"uL={ev['mean_units_lost']:.2f} bL={ev['mean_bldgs_lost']:.2f} "
                f"pk={ev['mean_pickups_collected']:.2f} hazW={ev['mean_hazards_woken']:.2f} "
                f"seaW={ev['mean_outer_sea_woken']:.2f} av={ev['mean_noise_avalanches']:.2f} tw={ev['mean_triage_walls']:.2f} td={ev['mean_triage_demolishes']:.2f} wl={ev['mean_wood_locks']:.2f} "
                f"stp={ev['mean_stop_cmds']:.0f} mv={ev['mean_move_cmds']:.0f} ak={ev['mean_atkmove_cmds']:.0f} foc={ev['mean_focus_cmds']:.0f} "
                f"md={ev['mean_move_dist']:.1f}c thMax={ev['theta24_max_pct']:4.1f}% farRet={far_ok}/{far_tot} comp={comp:5.1f}{star} | "
                f"{ev['per_scenario_wr']}",
                flush=True,
            )

    # 3. Export Best Model to ONNX, Verify Numeric Parity, & Benchmark CPU Latency
    policy.load_state_dict(torch.load(run_dir / "tab_micro_v7_best.pt", map_location="cpu", weights_only=True))
    export_micro_v7_onnx(policy, onnx_out, include_triage=bool(args.train_triage))
    onnx_mb = round(onnx_out.stat().st_size / (1024 * 1024), 3)
    max_err, cpu_bench = verify_and_benchmark_v7_onnx(policy, onnx_out, include_triage=bool(args.train_triage))

    report = {
        "run_name": args.run_name,
        "params": n_params,
        "onnx_path": str(onnx_out),
        "onnx_size_mb": onnx_mb,
        "onnx_max_abs_err": round(max_err, 6),
        "elapsed_sec": round(time.time() - t0, 1),
        "baseline_random": rand_eval,
        "best_neural_micro_v7": best_eval,
        "cpu_onnx_latency_ms": cpu_bench,
        "history": history,
    }
    (run_dir / "micro_v7_report.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(
        f"\n[MicroV7 DONE] ONNX={onnx_out} ({onnx_mb} MB, max_err={max_err:.2e}) | CPU Bench={cpu_bench}",
        flush=True,
    )


if __name__ == "__main__":
    main()
