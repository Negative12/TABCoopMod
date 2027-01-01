"""Experimental GPU PPO Trainer for the Goal-Conditioned Entity-Attention Micro Policy.

Trains PURE RL from scratch (zero rule-based imitation!) on `BatchMicroSandbox` across all
4 TAB tactical scenarios (Perimeter Breach, Frontier Noise Control, Special Infected, Wave Defense),
benchmarks head-to-head against Random & Rule-Based Baselines, exports dynamic-N ONNX,
and measures single-thread CPU ONNX latency for 5..150 simultaneous units.
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path
import sys
import time
from typing import Any, Callable, Dict, List
import numpy as np
import onnxruntime as ort
import torch
import torch.nn as nn
from torch.distributions import Categorical

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from tab_ai_prep.micro_policy import TacticalMicroPolicyNet, export_micro_onnx
from tab_ai_prep.micro_sandbox import (
    ACT_ATTACK_NEAREST,
    ACT_ENGAGE_ENEMY_0,
    ACT_GUARD_BLDG_0,
    ACT_SET_NEAREST,
    ACT_SET_STRONGEST,
    ALLY_FEAT_DIM,
    BLDG_FEAT_DIM,
    ENEMY_FEAT_DIM,
    K_ALLY,
    K_BLDG,
    K_ENEMY,
    MAX_STEPS,
    NUM_MICRO_ACTIONS,
    NUM_SCENARIOS,
    SCENARIO_NAMES,
    SELF_FEAT_DIM,
    U_MAX,
    BatchMicroSandbox,
    rule_based_micro_actions,
)


@torch.no_grad()
def evaluate_micro_policy(
    val_env: BatchMicroSandbox,
    action_fn: Callable[[BatchMicroSandbox, Dict[str, torch.Tensor]], torch.Tensor],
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
    ptr_e_cnt = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    ptr_b_cnt = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    pickups = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    haz_woken = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    outer_sea_w = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    outward_kite = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    stuck_s = torch.zeros(B, dtype=torch.float32, device=val_env.device)
    move8_cnt = torch.zeros(8, dtype=torch.float32, device=val_env.device)
    scens = val_env.scenario_id.clone()
    ep_ret = torch.zeros(B, dtype=torch.float32, device=val_env.device)

    for _ in range(max_steps):
        acts = action_fn(val_env, obs)
        ua_act = val_env.u_alive & (~done_seen).unsqueeze(-1)
        is_m8 = ua_act & (acts >= 2) & (acts < 10)
        if is_m8.any():
            m8_idx = (acts[is_m8] - 2).clamp(0, 7)
            move8_cnt.scatter_add_(0, m8_idx, torch.ones_like(m8_idx, dtype=torch.float32))
        obs, rew, dones, info = val_env.step(acts)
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
            ptr_e_cnt = torch.where(newly_done, info["ptr_enemy_acts"], ptr_e_cnt)
            ptr_b_cnt = torch.where(newly_done, info["ptr_bldg_acts"], ptr_b_cnt)
            if "pickups_collected" in info:
                pickups = torch.where(newly_done, info["pickups_collected"], pickups)
            if "hazards_woken" in info:
                haz_woken = torch.where(newly_done, info["hazards_woken"], haz_woken)
            if "outer_sea_woken" in info:
                outer_sea_w = torch.where(newly_done, info["outer_sea_woken"], outer_sea_w)
            if "outward_kite_steps" in info:
                outward_kite = torch.where(newly_done, info["outward_kite_steps"], outward_kite)
            if "stuck_steps" in info:
                stuck_s = torch.where(newly_done, info["stuck_steps"], stuck_s)
            done_seen |= newly_done
            if done_seen.all():
                break

    per_scen_wr = {}
    for sc in range(NUM_SCENARIOS):
        m = scens == sc
        per_scen_wr[SCENARIO_NAMES[sc]] = round(float(wins[m].mean().item()), 4) if m.any() else 0.0

    sn_tot_sum = float(sn_tot.sum().item())
    m8_tot = float(move8_cnt.sum().item())
    m8_max_pct = round(100.0 * float(move8_cnt.max().item()) / max(1.0, m8_tot), 1) if m8_tot > 0.5 else 0.0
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
        "mean_outward_kite_steps": round(float(outward_kite.mean().item()), 2),
        "mean_stuck_steps": round(float(stuck_s.mean().item()), 2),
        "mean_pickups_collected": round(float(pickups.mean().item()), 2),
        "mean_windup_cancels": round(float(cancels.mean().item()), 2),
        "sniper_strongest_pct": round(100.0 * float(sn_str.sum().item()) / max(1.0, sn_tot_sum), 1),
        "mean_ptr_enemy_acts": round(float(ptr_e_cnt.mean().item()), 1),
        "mean_ptr_bldg_acts": round(float(ptr_b_cnt.mean().item()), 1),
        "move8_total": int(m8_tot),
        "move8_max_pct": m8_max_pct,
        "move8_counts": [int(x) for x in move8_cnt.cpu().tolist()],
    }


def benchmark_onnx_cpu(onnx_path: Path) -> Dict[str, Dict[str, float]]:
    so = ort.SessionOptions()
    so.intra_op_num_threads = 1
    so.inter_op_num_threads = 1
    sess = ort.InferenceSession(str(onnx_path), sess_options=so, providers=["CPUExecutionProvider"])
    out: Dict[str, Dict[str, float]] = {}
    for n in (5, 25, 100, 150):
        feed = {
            "self_feat": np.zeros((n, SELF_FEAT_DIM), dtype=np.float32),
            "enemy_tokens": np.zeros((n, K_ENEMY, ENEMY_FEAT_DIM), dtype=np.float32),
            "enemy_mask": np.ones((n, K_ENEMY), dtype=bool),
            "ally_tokens": np.zeros((n, K_ALLY, ALLY_FEAT_DIM), dtype=np.float32),
            "ally_mask": np.ones((n, K_ALLY), dtype=bool),
            "bldg_tokens": np.zeros((n, K_BLDG, BLDG_FEAT_DIM), dtype=np.float32),
            "bldg_mask": np.ones((n, K_BLDG), dtype=bool),
        }
        for _ in range(5):
            sess.run(None, feed)
        times = []
        for _ in range(40):
            t0 = time.perf_counter()
            sess.run(None, feed)
            times.append((time.perf_counter() - t0) * 1000.0)
        out[f"N={n}"] = {
            "mean_ms": round(float(np.mean(times)), 3),
            "p95_ms": round(float(np.percentile(times, 95)), 3),
        }
    return out


def main() -> None:
    parser = argparse.ArgumentParser(description="Experimental GPU PPO training for Neural Tactical Micro Policy")
    parser.add_argument("--batch-size", type=int, default=256)
    parser.add_argument("--updates", type=int, default=180)
    parser.add_argument("--horizon", type=int, default=64)
    parser.add_argument("--lr", type=float, default=3.0e-4)
    parser.add_argument("--gamma", type=float, default=0.985)
    parser.add_argument("--gae-lambda", type=float, default=0.95)
    parser.add_argument("--ent-coef", type=float, default=0.015)
    parser.add_argument("--d-model", type=int, default=96)
    parser.add_argument("--s2-prob", type=float, default=0.09, help="Training sampling probability for S2_Specials")
    parser.add_argument("--s3-prob", type=float, default=0.09, help="Training sampling probability for S3_WaveFlank")
    parser.add_argument("--s4-prob", type=float, default=0.16, help="Training sampling probability for S4_GreedyBoom5Flank")
    parser.add_argument("--s5-prob", type=float, default=0.14, help="Training sampling probability for S5_SoldierBurstNoise")
    parser.add_argument("--s6-prob", type=float, default=0.12, help="Training sampling probability for S6_Wave1_KiteTrapOrBallista")
    parser.add_argument("--s7-prob", type=float, default=0.11, help="Training sampling probability for S7_PickupKite")
    parser.add_argument("--s8-prob", type=float, default=0.09, help="Training sampling probability for S8_PeaceExpandClear")
    parser.add_argument("--s9-prob", type=float, default=0.22, help="Training sampling probability for S9_PerimeterScreenAndQuarryClear")
    parser.add_argument("--s10-prob", type=float, default=0.04, help="Training sampling probability for S10_LargeSwarmFreeFire")
    parser.add_argument("--init-checkpoint", type=str, default="", help="Optional .pt state_dict to warm-start from")
    parser.add_argument("--critic-warmup", type=int, default=0, help="Updates to train ONLY critic_head before updating actor (prevents warm-start actor shock on new rewards)")
    parser.add_argument("--kl-coef", type=float, default=0.0, help="Optional gentle KL anchor to init_checkpoint (TR-PPO stability)")
    parser.add_argument("--exact-atomic-cmds", action="store_true", help="Micro v5 exact 1:1 native TAB atomic commands (MoveTo + entity-locked FocusEnemy + AttackMove + Stop + SetStrongest/Nearest)")
    parser.add_argument("--run-name", type=str, default="exp_micro_v4_0")
    args = parser.parse_args()

    device = "cuda" if torch.cuda.is_available() else "cpu"
    run_dir = ROOT / "runs" / args.run_name
    run_dir.mkdir(parents=True, exist_ok=True)
    onnx_out = ROOT / "models" / f"tab_{args.run_name}.onnx"

    s2_p = float(np.clip(args.s2_prob, 0.03, 0.35))
    s3_p = float(np.clip(args.s3_prob, 0.03, 0.35))
    s4_p = float(np.clip(args.s4_prob, 0.04, 0.35))
    s5_p = float(np.clip(args.s5_prob, 0.00, 0.35))
    s6_p = float(np.clip(args.s6_prob, 0.00, 0.35))
    s7_p = float(np.clip(args.s7_prob, 0.00, 0.35))
    s8_p = float(np.clip(args.s8_prob, 0.00, 0.35))
    s9_p = float(np.clip(args.s9_prob, 0.00, 0.45))
    s10_p = float(np.clip(args.s10_prob, 0.00, 0.35))
    rem_p = max(0.06, 1.0 - s2_p - s3_p - s4_p - s5_p - s6_p - s7_p - s8_p - s9_p - s10_p)
    s01_p = rem_p / 2.0
    train_probs = (s01_p, s01_p, s2_p, s3_p, s4_p, s5_p, s6_p, s7_p, s8_p, s9_p, s10_p)
    env = BatchMicroSandbox(
        batch_size=args.batch_size,
        device=device,
        seed=20261223,
        scenario_probs=train_probs,
        exact_atomic_cmds=args.exact_atomic_cmds,
        randomize_dt=bool(args.exact_atomic_cmds),
    )
    val_env = BatchMicroSandbox(batch_size=660, device=device, seed=99991, scenario_probs=None, exact_atomic_cmds=args.exact_atomic_cmds, randomize_dt=False)

    def _prio_block_masks(e: BatchMicroSandbox) -> Tuple[torch.Tensor, torch.Tensor]:
        # Keep priority actions symmetric during PPO training (avoid masking `SetStrongest` while leaving
        # `SetNearest` unmasked after 4s, which caused entropy exploration to 3x flip Snipers back to Nearest!).
        # Live runtime (`live_neural_micro.py` `v5_mode`) handles zero-cost calm/no-op RPC deduplication cleanly.
        z = torch.zeros((e.B, U_MAX), dtype=torch.bool, device=e.device)
        return z, z

    def _mask_logits(
        lg: torch.Tensor,
        blk_str: torch.Tensor | None = None,
        blk_nr: torch.Tensor | None = None,
        e_mask: torch.Tensor | None = None,
        e_tok: torch.Tensor | None = None,
    ) -> torch.Tensor:
        if not args.exact_atomic_cmds:
            return lg
        out = lg.clone()
        if blk_str is not None:
            out[..., ACT_SET_STRONGEST] = torch.where(blk_str, torch.full_like(out[..., ACT_SET_STRONGEST], -1e4), out[..., ACT_SET_STRONGEST])
        if blk_nr is not None:
            out[..., ACT_SET_NEAREST] = torch.where(blk_nr, torch.full_like(out[..., ACT_SET_NEAREST], -1e4), out[..., ACT_SET_NEAREST])
        if e_mask is not None and e_tok is not None:
            # 1:1 fog-honest parity with live TAB: FocusEnemy (`ACT_ENGAGE_ENEMY_0..15`) cannot target empty or
            # unwatched gray-fog (`is_watched == 0`) enemy tokens!
            inv_e = (~e_mask) | (e_tok[..., 6] <= 0.5)
            out[..., ACT_ENGAGE_ENEMY_0:ACT_GUARD_BLDG_0] = torch.where(
                inv_e,
                torch.full_like(out[..., ACT_ENGAGE_ENEMY_0:ACT_GUARD_BLDG_0], -1e4),
                out[..., ACT_ENGAGE_ENEMY_0:ACT_GUARD_BLDG_0],
            )
        return out

    policy = TacticalMicroPolicyNet(d_model=args.d_model, n_heads=4).to(device)
    anchor_policy: TacticalMicroPolicyNet | None = None
    if args.init_checkpoint and Path(args.init_checkpoint).exists():
        raw_sd = torch.load(args.init_checkpoint, map_location=device, weights_only=True)
        if "actor_head.weight" in raw_sd and "scalar_head.weight" not in raw_sd:
            # Smart warm-start from legacy unstructured `actor_head` -> preserve 99.5% of backbone + scalar actions [0,1,10,11,12],
            # while cleanly initializing the new geometric `move_vec_head`/`move_gate_head` to wipe out legacy single-dir collapse!
            cur_sd = policy.state_dict()
            transferred = 0
            for k, v in raw_sd.items():
                if k in cur_sd and cur_sd[k].shape == v.shape:
                    cur_sd[k] = v
                    transferred += 1
            sc_idx = torch.tensor([0, 1, 10, 11, 12], dtype=torch.long, device=device)
            cur_sd["scalar_head.weight"] = raw_sd["actor_head.weight"][sc_idx].clone()
            cur_sd["scalar_head.bias"] = raw_sd["actor_head.bias"][sc_idx].clone()
            policy.load_state_dict(cur_sd)
            print(f"[MicroExp] Migrated legacy actor_head -> geometric move_vec_head ({transferred} tensors from {args.init_checkpoint})", flush=True)
        else:
            cur_sd = policy.state_dict()
            expanded = []
            for k, v in raw_sd.items():
                if k not in cur_sd:
                    continue
                if cur_sd[k].shape == v.shape:
                    cur_sd[k] = v
                elif k == "enemy_enc.0.weight" and v.ndim == 2 and cur_sd[k].shape[0] == v.shape[0] and cur_sd[k].shape[1] > v.shape[1]:
                    # Zero-init new Micro v6 enemy feature columns (`ch12=targeting_me`, `ch13=targeting_bldg`) for exact warm-start!
                    w_new = torch.zeros_like(cur_sd[k])
                    w_new[:, : v.shape[1]] = v
                    cur_sd[k] = w_new
                    expanded.append(f"{k}:{tuple(v.shape)}->{tuple(w_new.shape)}")
            policy.load_state_dict(cur_sd)
            exp_s = f" (expanded {', '.join(expanded)})" if expanded else ""
            print(f"[MicroExp] Warm-started weights from {args.init_checkpoint}{exp_s}", flush=True)
        if args.kl_coef > 0.0:
            anchor_policy = TacticalMicroPolicyNet(d_model=args.d_model, n_heads=4).to(device)
            anchor_policy.load_state_dict(policy.state_dict())
            anchor_policy.eval()
            for p_a in anchor_policy.parameters():
                p_a.requires_grad_(False)
            print(f"[MicroExp] Enabled TR-PPO KL anchor (kl_coef={args.kl_coef:.4f}, critic_warmup={args.critic_warmup})", flush=True)
    n_params = sum(p.numel() for p in policy.parameters())
    print(f"[MicroExp] Device={device}, Batch={args.batch_size}, Params={n_params:,}, Updates={args.updates} x H={args.horizon}", flush=True)

    # 1. Establish Apples-to-Apples Baselines on Held-Out Val Arenas
    rand_eval = evaluate_micro_policy(
        val_env,
        lambda e, _o: torch.randint(0, NUM_MICRO_ACTIONS, (e.B, U_MAX), device=e.device),
    )
    rule_eval = evaluate_micro_policy(val_env, lambda e, _o: rule_based_micro_actions(e))
    print(
        f"[Baseline Random] wr={rand_eval['win_rate']:.3f} kills={rand_eval['mean_kills']:.1f} "
        f"u_lost={rand_eval['mean_units_lost']:.2f} b_lost={rand_eval['mean_bldgs_lost']:.2f} "
        f"woken={rand_eval['mean_woken_sleepers']:.1f} cancels={rand_eval['mean_windup_cancels']:.1f} "
        f"sn_str={rand_eval['sniper_strongest_pct']:.0f}% | {rand_eval['per_scenario_wr']}",
        flush=True,
    )
    print(
        f"[Baseline Rules ] wr={rule_eval['win_rate']:.3f} kills={rule_eval['mean_kills']:.1f} "
        f"u_lost={rule_eval['mean_units_lost']:.2f} b_lost={rule_eval['mean_bldgs_lost']:.2f} "
        f"woken={rule_eval['mean_woken_sleepers']:.1f} cancels={rule_eval['mean_windup_cancels']:.1f} "
        f"sn_str={rule_eval['sniper_strongest_pct']:.0f}% | {rule_eval['per_scenario_wr']}",
        flush=True,
    )

    # 2. Pure RL PPO Loop (CTDE, zero rule imitation!)
    optimizer = torch.optim.AdamW(policy.parameters(), lr=args.lr, eps=1e-5, weight_decay=1e-4)
    H = args.horizon
    B = args.batch_size
    obs = env.reset()
    t0 = time.time()
    best_score = -1e9
    best_eval: Dict[str, Any] = {}
    history: List[Dict[str, Any]] = []

    def neural_greedy_fn(e: BatchMicroSandbox, o: Dict[str, torch.Tensor]) -> torch.Tensor:
        logits, _ = policy(
            o["self_feat"], o["enemy_tokens"], o["enemy_mask"],
            o["ally_tokens"], o["ally_mask"], o["bldg_tokens"], o["bldg_mask"], o["unit_alive"],
        )
        blk_s, blk_n = _prio_block_masks(e)
        return _mask_logits(logits, blk_s, blk_n, o["enemy_mask"], o["enemy_tokens"]).argmax(dim=-1)

    if args.init_checkpoint and Path(args.init_checkpoint).exists():
        policy.eval()
        ev0 = evaluate_micro_policy(val_env, neural_greedy_fn)
        comp0 = (
            ev0["win_rate"] * 100.0
            + ev0["mean_return"] * 0.45
            - ev0["mean_units_lost"] * 3.0
            - ev0["mean_bldgs_lost"] * 6.0
            - ev0.get("mean_outer_sea_woken", 0.0) * 0.35
        )
        best_score = comp0
        best_eval = dict(ev0)
        torch.save(policy.state_dict(), run_dir / "tab_micro_best.pt")
        print(
            f"[MicroPPO   0/{args.updates}] INIT | "
            f"wr={ev0['win_rate']:.3f} ret={ev0['mean_return']:6.1f} kills={ev0['mean_kills']:4.1f} "
            f"u_lost={ev0['mean_units_lost']:.2f} b_lost={ev0['mean_bldgs_lost']:.2f} "
            f"pk={ev0['mean_pickups_collected']:.2f} hazW={ev0['mean_hazards_woken']:.2f} "
            f"seaW={ev0.get('mean_outer_sea_woken', 0.0):.2f} fogK={ev0.get('mean_outward_kite_steps', 0.0):.1f} stk={ev0.get('mean_stuck_steps', 0.0):.1f} "
            f"ptrE={ev0['mean_ptr_enemy_acts']:4.0f} ptrB={ev0['mean_ptr_bldg_acts']:4.0f} "
            f"m8max={ev0['move8_max_pct']:4.1f}% sn_str={ev0['sniper_strongest_pct']:4.1f}% comp={comp0:5.1f} | {ev0['per_scenario_wr']}",
            flush=True,
        )

    for upd in range(1, args.updates + 1):
        in_warmup = upd <= int(args.critic_warmup)
        # Cosine LR decay + gentle entropy annealing (starts after critic warmup)
        eff_u = max(0, upd - int(args.critic_warmup))
        eff_tot = max(1, args.updates - int(args.critic_warmup))
        frac = 1.0 - max(0, eff_u - 1) / eff_tot
        cur_lr = (args.lr * 2.5) if in_warmup else (args.lr * (0.20 + 0.80 * 0.5 * (1.0 + np.cos(np.pi * (1.0 - frac)))))
        for pg in optimizer.param_groups:
            pg["lr"] = cur_lr
        ent_coef = args.ent_coef * (0.30 + 0.70 * frac)
        kl_coef_cur = args.kl_coef * (0.15 + 0.85 * frac)
        for name_p, p_t in policy.named_parameters():
            p_t.requires_grad_(("critic_head" in name_p) if in_warmup else True)

        # Rollout storage on GPU (tiny ~50 MiB!)
        buf_sf = torch.empty((H, B, U_MAX, SELF_FEAT_DIM), dtype=torch.float32, device=device)
        buf_et = torch.empty((H, B, U_MAX, K_ENEMY, ENEMY_FEAT_DIM), dtype=torch.float32, device=device)
        buf_em = torch.empty((H, B, U_MAX, K_ENEMY), dtype=torch.bool, device=device)
        buf_at = torch.empty((H, B, U_MAX, K_ALLY, ALLY_FEAT_DIM), dtype=torch.float32, device=device)
        buf_am = torch.empty((H, B, U_MAX, K_ALLY), dtype=torch.bool, device=device)
        buf_bt = torch.empty((H, B, U_MAX, K_BLDG, BLDG_FEAT_DIM), dtype=torch.float32, device=device)
        buf_bm = torch.empty((H, B, U_MAX, K_BLDG), dtype=torch.bool, device=device)
        buf_al = torch.empty((H, B, U_MAX), dtype=torch.bool, device=device)
        buf_bstr = torch.empty((H, B, U_MAX), dtype=torch.bool, device=device)
        buf_bnr = torch.empty((H, B, U_MAX), dtype=torch.bool, device=device)
        buf_act = torch.empty((H, B, U_MAX), dtype=torch.long, device=device)
        buf_lp = torch.empty((H, B, U_MAX), dtype=torch.float32, device=device)
        buf_val = torch.empty((H, B, U_MAX), dtype=torch.float32, device=device)
        buf_rew = torch.empty((H, B, U_MAX), dtype=torch.float32, device=device)
        buf_done = torch.empty((H, B), dtype=torch.float32, device=device)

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
                blk_s_t, blk_n_t = _prio_block_masks(env)
                buf_bstr[t] = blk_s_t
                buf_bnr[t] = blk_n_t

                logits, vals = policy(
                    obs["self_feat"], obs["enemy_tokens"], obs["enemy_mask"],
                    obs["ally_tokens"], obs["ally_mask"], obs["bldg_tokens"], obs["bldg_mask"], obs["unit_alive"],
                )
                dist = Categorical(logits=_mask_logits(logits, blk_s_t, blk_n_t, obs["enemy_mask"], obs["enemy_tokens"]))
                act = dist.sample()
                lp = dist.log_prob(act)

                buf_act[t] = act
                buf_lp[t] = lp
                buf_val[t] = vals

                obs, rew, dones, _info = env.step(act)
                buf_rew[t] = rew
                buf_done[t] = dones.float()

            _, next_val = policy(
                obs["self_feat"], obs["enemy_tokens"], obs["enemy_mask"],
                obs["ally_tokens"], obs["ally_mask"], obs["bldg_tokens"], obs["bldg_mask"], obs["unit_alive"],
            )

        # GAE across `[H, B, U_MAX]`
        adv = torch.zeros_like(buf_rew)
        last_gae = torch.zeros((B, U_MAX), dtype=torch.float32, device=device)
        for t in reversed(range(H)):
            nxt_nonterm = (1.0 - buf_done[t]).unsqueeze(-1)
            nxt_v = next_val if t == H - 1 else buf_val[t + 1]
            delta = buf_rew[t] + args.gamma * nxt_v * nxt_nonterm - buf_val[t]
            last_gae = delta + args.gamma * args.gae_lambda * nxt_nonterm * last_gae
            adv[t] = last_gae
        ret = adv + buf_val

        # Flatten `[H, B]` -> `N_ar = H * B`, keep `U_MAX` intact for CTDE critic!
        n_ar = H * B
        f_sf = buf_sf.reshape(n_ar, U_MAX, SELF_FEAT_DIM)
        f_et = buf_et.reshape(n_ar, U_MAX, K_ENEMY, ENEMY_FEAT_DIM)
        f_em = buf_em.reshape(n_ar, U_MAX, K_ENEMY)
        f_at = buf_at.reshape(n_ar, U_MAX, K_ALLY, ALLY_FEAT_DIM)
        f_am = buf_am.reshape(n_ar, U_MAX, K_ALLY)
        f_bt = buf_bt.reshape(n_ar, U_MAX, K_BLDG, BLDG_FEAT_DIM)
        f_bm = buf_bm.reshape(n_ar, U_MAX, K_BLDG)
        f_al = buf_al.reshape(n_ar, U_MAX)
        f_bstr = buf_bstr.reshape(n_ar, U_MAX)
        f_bnr = buf_bnr.reshape(n_ar, U_MAX)
        f_act = buf_act.reshape(n_ar, U_MAX)
        f_lp = buf_lp.reshape(n_ar, U_MAX)
        f_adv = adv.reshape(n_ar, U_MAX)
        f_ret = ret.reshape(n_ar, U_MAX)

        # Normalize advantage over alive units only
        al_f = f_al.float()
        al_cnt = al_f.sum().clamp(min=1.0)
        adv_mean = (f_adv * al_f).sum() / al_cnt
        adv_std = (((f_adv - adv_mean) ** 2 * al_f).sum() / al_cnt).sqrt().clamp(min=1e-6)
        f_adv = (f_adv - adv_mean) / adv_std

        policy.train()
        mb_size = 512
        for _ep in range(3):
            perm = torch.randperm(n_ar, device=device)
            for s0 in range(0, n_ar, mb_size):
                mb = perm[s0 : s0 + mb_size]
                logits, vals = policy(f_sf[mb], f_et[mb], f_em[mb], f_at[mb], f_am[mb], f_bt[mb], f_bm[mb], f_al[mb])
                masked_lg = _mask_logits(logits, f_bstr[mb], f_bnr[mb], f_em[mb], f_et[mb])
                dist = Categorical(logits=masked_lg)
                new_lp = dist.log_prob(f_act[mb])
                ent = dist.entropy()

                m_f = f_al[mb].float()
                m_sum = m_f.sum().clamp(min=1.0)
                v_loss = (((vals - f_ret[mb]) ** 2) * m_f).sum() / m_sum
                if in_warmup:
                    loss = 0.5 * v_loss
                else:
                    ratio = torch.exp((new_lp - f_lp[mb]).clamp(-5.0, 5.0))
                    surr1 = ratio * f_adv[mb]
                    surr2 = ratio.clamp(0.8, 1.2) * f_adv[mb]
                    p_loss = -(torch.min(surr1, surr2) * m_f).sum() / m_sum
                    e_loss = (ent * m_f).sum() / m_sum
                    kl_loss = torch.zeros((), dtype=torch.float32, device=device)
                    if anchor_policy is not None and kl_coef_cur > 0.0:
                        with torch.no_grad():
                            anc_lg, _ = anchor_policy(f_sf[mb], f_et[mb], f_em[mb], f_at[mb], f_am[mb], f_bt[mb], f_bm[mb], f_al[mb])
                            anc_dist = Categorical(logits=_mask_logits(anc_lg, f_bstr[mb], f_bnr[mb], f_em[mb], f_et[mb]))
                        kl_per_u = torch.distributions.kl_divergence(dist, anc_dist)
                        kl_loss = (kl_per_u * m_f).sum() / m_sum
                    loss = p_loss + 0.5 * v_loss - ent_coef * e_loss + kl_coef_cur * kl_loss
                optimizer.zero_grad(set_to_none=True)
                loss.backward()
                nn.utils.clip_grad_norm_(policy.parameters(), 0.7)
                optimizer.step()

        if upd % 20 == 0 or upd == args.updates:
            policy.eval()
            ev = evaluate_micro_policy(val_env, neural_greedy_fn)
            # Composite tactical score: win rate + low losses + low woken sleepers
            comp = (
                ev["win_rate"] * 100.0
                + ev["mean_return"] * 0.45
                - ev["mean_units_lost"] * 3.0
                - ev["mean_bldgs_lost"] * 6.0
                - ev.get("mean_outer_sea_woken", 0.0) * 0.35
            )
            star = ""
            if comp > best_score:
                best_score = comp
                best_eval = dict(ev)
                torch.save(policy.state_dict(), run_dir / "tab_micro_best.pt")
                star = "*"
            elapsed = time.time() - t0
            steps_done = upd * H * B
            history.append({"update": upd, "steps": steps_done, "elapsed_s": round(elapsed, 1), "comp": round(comp, 2), **ev})
            print(
                f"[MicroPPO {upd:3d}/{args.updates}] steps={steps_done:,} ({elapsed:5.1f}s) | "
                f"wr={ev['win_rate']:.3f} ret={ev['mean_return']:6.1f} kills={ev['mean_kills']:4.1f} "
                f"u_lost={ev['mean_units_lost']:.2f} b_lost={ev['mean_bldgs_lost']:.2f} "
                f"pk={ev['mean_pickups_collected']:.2f} hazW={ev['mean_hazards_woken']:.2f} "
                f"seaW={ev.get('mean_outer_sea_woken', 0.0):.2f} fogK={ev.get('mean_outward_kite_steps', 0.0):.1f} stk={ev.get('mean_stuck_steps', 0.0):.1f} "
                f"ptrE={ev['mean_ptr_enemy_acts']:4.0f} ptrB={ev['mean_ptr_bldg_acts']:4.0f} "
                f"m8max={ev['move8_max_pct']:4.1f}% sn_str={ev['sniper_strongest_pct']:4.1f}% comp={comp:5.1f}{star} | {ev['per_scenario_wr']}",
                flush=True,
            )

    # 3. Export Best Model to ONNX & Benchmark Single-Thread CPU Inference (N = 5..150 units!)
    policy.load_state_dict(torch.load(run_dir / "tab_micro_best.pt", map_location="cpu", weights_only=True))
    export_micro_onnx(policy, onnx_out)
    onnx_mb = round(onnx_out.stat().st_size / (1024 * 1024), 3)
    cpu_bench = benchmark_onnx_cpu(onnx_out)

    report = {
        "run_name": args.run_name,
        "exact_atomic_cmds": bool(args.exact_atomic_cmds),
        "params": n_params,
        "onnx_path": str(onnx_out),
        "onnx_size_mb": onnx_mb,
        "elapsed_sec": round(time.time() - t0, 1),
        "baseline_random": rand_eval,
        "baseline_rules": rule_eval,
        "best_neural_micro": best_eval,
        "cpu_onnx_latency_ms": cpu_bench,
        "history": history,
    }
    (run_dir / "micro_exp_report.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(f"\n[MicroExp DONE] ONNX={onnx_out} ({onnx_mb} MB) | CPU Bench={cpu_bench}", flush=True)


if __name__ == "__main__":
    main()
