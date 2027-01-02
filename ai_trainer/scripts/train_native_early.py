"""Pure-outcome GPU Masked Joint PPO trainer for Plan B (`NativeEarlyJointUNet`).

Trains a single shared `48x48` FiLM U-Net backbone to jointly select BOTH economic/military/tech
actions (`0..19`) AND exact spatial build tiles (`0..2303`) on the 191 real training maps
(`has_cc == 1` x D4 = 1,528 real starts), and evaluates deterministically on all 48 held-out
unseen real maps from Day 0 through Day 16 (including Wave 1 at Day 11.0).
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path
import sys
import time
from typing import Any, Dict, List, Tuple
import numpy as np
import onnxruntime as ort
import torch

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from tab_ai_prep.native_early_policy import (
    NativeEarlyJointUNet,
    count_native_early_params,
    export_native_early_onnx,
)
from tab_ai_prep.native_early_sandbox import (
    MAX_STEPS,
    NATIVE_ACTION_NAMES,
    NATIVE_ECON_DIM,
    NATIVE_GRID_CHANNELS,
    NATIVE_V4_ECON_DIM,
    NATIVE_V4_GRID_CHANNELS,
    NUM_NATIVE_ACTIONS,
    NUM_SPATIAL_ACTIONS,
    BatchNativeEarlySandbox,
    random_native_early_policy,
)
from tab_ai_prep.placement_dataset import PATCH_SIZE


@torch.no_grad()
def evaluate_native_early(
    val_npz: Path,
    device: str,
    policy_fn,
    seed: int = 20270105,
    difficulty: float = 0.90,
    use_flow_prior: bool = False,
) -> Dict[str, Any]:
    """Deterministic full Day 0 -> Day 16 evaluation across ALL held-out CC maps in `val_npz`."""
    data = np.load(val_npz)
    n_cc = int((data["has_cc"] > 0).sum())
    n_cc = max(1, n_cc)
    env = BatchNativeEarlySandbox(
        val_npz,
        batch_size=n_cc,
        device=device,
        seed=seed,
        augment_d4=False,
        sequential_eval=True,
        difficulty_range=(difficulty, difficulty),
        use_flow_prior=use_flow_prior,
    )
    obs = env.reset()
    alive = torch.ones(n_cc, dtype=torch.bool, device=env.device)
    ep_ret = torch.zeros(n_cc, dtype=torch.float32, device=env.device)
    fin_day = torch.zeros(n_cc, dtype=torch.float32, device=env.device)
    fin_pop = torch.zeros(n_cc, dtype=torch.float32, device=env.device)
    fin_gold = torch.zeros(n_cc, dtype=torch.float32, device=env.device)
    fin_wood = torch.zeros(n_cc, dtype=torch.float32, device=env.device)
    fin_stone = torch.zeros(n_cc, dtype=torch.float32, device=env.device)
    fin_rng = torch.zeros(n_cc, dtype=torch.float32, device=env.device)
    fin_bal = torch.zeros(n_cc, dtype=torch.float32, device=env.device)
    fin_surv = torch.zeros(n_cc, dtype=torch.float32, device=env.device)
    fin_w1 = torch.zeros(n_cc, dtype=torch.float32, device=env.device)
    fin_outb = torch.zeros(n_cc, dtype=torch.float32, device=env.device)
    act_hist = torch.zeros(NUM_NATIVE_ACTIONS, dtype=torch.long, device=env.device)

    for _ in range(MAX_STEPS):
        if not alive.any():
            break
        grid, econ, am, sm = obs
        act, tile = policy_fn(grid, econ, am, sm)
        if alive.any():
            act_hist.scatter_add_(0, act[alive], torch.ones(int(alive.sum().item()), dtype=torch.long, device=env.device))
        obs, rew, done, info = env.step(act, tile)
        ep_ret += torch.where(alive, rew, torch.zeros_like(rew))
        just_done = alive & done
        if just_done.any():
            fin_day[just_done] = info["final_day"][just_done]
            fin_pop[just_done] = info["colonists"][just_done]
            fin_gold[just_done] = info["net_gold_8h"][just_done]
            fin_wood[just_done] = info["wood_prod_8h"][just_done]
            fin_stone[just_done] = info["stone_prod_8h"][just_done]
            fin_rng[just_done] = info["rangers"][just_done]
            fin_bal[just_done] = info["ballistas"][just_done]
            fin_surv[just_done] = info["survived_day16"][just_done]
            fin_w1[just_done] = info["wave1_survived"][just_done]
            fin_outb[just_done] = info["outbreaks"][just_done]
            alive &= ~just_done

    hist_cpu = act_hist.cpu().tolist()
    top_acts = sorted(
        [(NATIVE_ACTION_NAMES[i], int(hist_cpu[i])) for i in range(NUM_NATIVE_ACTIONS) if hist_cpu[i] > 0],
        key=lambda x: -x[1],
    )[:8]
    return {
        "n_maps": n_cc,
        "mean_ret": round(float(ep_ret.mean().item()), 2),
        "surv16_pct": round(100.0 * float(fin_surv.mean().item()), 1),
        "wave1_pct": round(100.0 * float(fin_w1.mean().item()), 1),
        "mean_day": round(float(fin_day.mean().item()), 2),
        "mean_pop": round(float(fin_pop.mean().item()), 1),
        "mean_gold8h": round(float(fin_gold.mean().item()), 1),
        "mean_wood8h": round(float(fin_wood.mean().item()), 1),
        "mean_stone8h": round(float(fin_stone.mean().item()), 1),
        "mean_rangers": round(float(fin_rng.mean().item()), 1),
        "mean_ballistas": round(float(fin_bal.mean().item()), 2),
        "mean_outbreaks": round(float(fin_outb.mean().item()), 2),
        "top_actions": top_acts,
    }


def _fmt_ev(tag: str, ev: Dict[str, Any]) -> str:
    return (
        f"[{tag:14s}] ret={ev['mean_ret']:+6.2f} | surv16={ev['surv16_pct']:5.1f}% w1={ev['wave1_pct']:5.1f}% "
        f"day={ev['mean_day']:5.2f} | pop={ev['mean_pop']:5.1f} G8={ev['mean_gold8h']:5.1f} "
        f"W8={ev['mean_wood8h']:4.1f} S8={ev['mean_stone8h']:4.1f} | R={ev['mean_rangers']:4.1f} "
        f"Bal={ev['mean_ballistas']:4.2f} outb={ev['mean_outbreaks']:.2f}"
    )


def main() -> None:
    parser = argparse.ArgumentParser(description="Plan B Pure-Outcome GPU Masked Joint PPO (`NativeEarlyJointUNet`)")
    parser.add_argument("--train-npz", type=str, default=str(ROOT / "data" / "placement_train_patches.npz"))
    parser.add_argument("--test-npz", type=str, default=str(ROOT / "data" / "placement_test_patches.npz"))
    parser.add_argument("--batch-size", type=int, default=128)
    parser.add_argument("--horizon", type=int, default=96)
    parser.add_argument("--updates", type=int, default=400)
    parser.add_argument("--epochs", type=int, default=3)
    parser.add_argument("--minibatch", type=int, default=512)
    parser.add_argument("--lr", type=float, default=3.0e-4)
    parser.add_argument("--gamma", type=float, default=0.992)
    parser.add_argument("--gae-lambda", type=float, default=0.95)
    parser.add_argument("--act-ent-coef", type=float, default=0.015)
    parser.add_argument("--act-ent-floor", type=float, default=0.25, help="Final fraction of act-ent-coef at end of schedule (e.g. 0.05 to sharpen greedy argmax)")
    parser.add_argument("--tile-ent-coef", type=float, default=0.004)
    parser.add_argument("--critic-warmup", type=int, default=0)
    parser.add_argument("--eval-every", type=int, default=40)
    parser.add_argument("--eval-temp", type=float, default=0.0, help="Optional action sampling temperature for eval (0.0 = greedy argmax; e.g. 0.65)")
    parser.add_argument("--diff-start", type=float, default=0.80, help="Initial training difficulty slider [0.0..1.0]")
    parser.add_argument("--diff-end", type=float, default=1.00, help="Final training difficulty slider [0.0..1.0]")
    parser.add_argument("--adaptive-curriculum", action="store_true", help="Advance difficulty +0.10 only when rolling train Wave-1 survival >= w1-gate")
    parser.add_argument("--w1-gate", type=float, default=0.55, help="Rolling train Wave-1 survival gate for adaptive curriculum")
    parser.add_argument("--curr-min-hold", type=int, default=12, help="Min updates to hold each difficulty tier before advancing")
    parser.add_argument("--use-flow-prior", action="store_true", help="Enable Plan B v4 28ch static flow-field funnel + 64d outer strategic prior")
    parser.add_argument("--pickup-stone-prob", type=float, default=0.0, help="Prob of vanilla starting Stone/Wood/Gold ground crates during training only (eval always 0S/20W/100G)")
    parser.add_argument("--no-inner-tree-aug", type=float, default=0.0, help="Pure terrain data-balance prob [0..1] clearing inner r<=13 trees in training so agent learns BR17/VO19 Tesla->Sawmill before WoodWorkshop")
    parser.add_argument("--new-col-lr-mul", type=float, default=3.0, help="LR multiplier on input projection layers when warm-expanding v3->v4")
    parser.add_argument("--warm-start", type=str, default="")
    parser.add_argument("--no-amp", action="store_true")
    parser.add_argument("--seed", type=int, default=20270105)
    parser.add_argument("--run-name", type=str, default="exp_native_early_v1")
    args = parser.parse_args()

    torch.manual_seed(int(args.seed))
    device = "cuda" if torch.cuda.is_available() else "cpu"
    use_amp = (device == "cuda") and (not args.no_amp)
    train_npz = Path(args.train_npz)
    test_npz = Path(args.test_npz)
    run_dir = ROOT / "runs" / args.run_name
    run_dir.mkdir(parents=True, exist_ok=True)
    ckpt_out = run_dir / "best_native_early.pt"
    onnx_out = ROOT / "models" / f"tab_{args.run_name}.onnx"

    in_ch = NATIVE_V4_GRID_CHANNELS if args.use_flow_prior else NATIVE_GRID_CHANNELS
    e_dim = NATIVE_V4_ECON_DIM if args.use_flow_prior else NATIVE_ECON_DIM
    policy = NativeEarlyJointUNet(in_channels=in_ch, econ_dim=e_dim).to(device)
    expanded_ws = False
    if args.warm_start and Path(args.warm_start).exists():
        ck = torch.load(args.warm_start, map_location=device, weights_only=False)
        sd = ck.get("state_dict") or ck
        try:
            policy.load_state_dict(sd, strict=True)
            print(f"[NativeEarly] Warm-started (strict) from {args.warm_start}", flush=True)
        except RuntimeError:
            ex_n, exp_n = policy.warm_start_expand(sd)
            expanded_ws = exp_n > 0
            print(f"[NativeEarly] Warm-expanded ({ex_n} exact, {exp_n} expanded -> {in_ch}ch/{e_dim}d) from {args.warm_start}", flush=True)

    print(
        f"[NativeEarly] Device={device} (amp_bf16={use_amp}) FlowPrior={bool(args.use_flow_prior)} ({in_ch}ch/{e_dim}d) "
        f"Params={count_native_early_params(policy):,} "
        f"B={args.batch_size} H={args.horizon} Updates={args.updates} (~{args.batch_size*args.horizon*args.updates/1e6:.2f}M steps)",
        flush=True,
    )

    # Baseline random policy on all held-out unseen real maps
    rand_ev = evaluate_native_early(test_npz, device, random_native_early_policy, use_flow_prior=bool(args.use_flow_prior))
    print(_fmt_ev("Random Legal", rand_ev), flush=True)

    env = BatchNativeEarlySandbox(
        train_npz,
        batch_size=args.batch_size,
        device=device,
        seed=int(args.seed),
        augment_d4=True,
        difficulty_range=(float(args.diff_start), min(1.0, float(args.diff_start) + 0.15)),
        use_flow_prior=bool(args.use_flow_prior),
        pickup_stone_prob=float(args.pickup_stone_prob),
        no_inner_tree_aug_prob=float(args.no_inner_tree_aug),
    )
    if expanded_ws and float(args.new_col_lr_mul) > 1.0:
        fast_keys = ("econ_mlp.0.", "stem.conv1.", "spatial_head.0.")
        fast_p = [p for n, p in policy.named_parameters() if any(n.startswith(k) for k in fast_keys)]
        base_p = [p for n, p in policy.named_parameters() if not any(n.startswith(k) for k in fast_keys)]
        optimizer = torch.optim.AdamW(
            [{"params": base_p, "lr": args.lr, "lr_mul": 1.0}, {"params": fast_p, "lr": args.lr * float(args.new_col_lr_mul), "lr_mul": float(args.new_col_lr_mul)}],
            eps=1e-5,
            weight_decay=1e-4,
        )
    else:
        optimizer = torch.optim.AdamW([{"params": list(policy.parameters()), "lr": args.lr, "lr_mul": 1.0}], eps=1e-5, weight_decay=1e-4)

    H, B = args.horizon, args.batch_size
    buf_g = torch.empty((H, B, in_ch, PATCH_SIZE, PATCH_SIZE), dtype=torch.float16, device=device)
    buf_e = torch.empty((H, B, e_dim), dtype=torch.float32, device=device)
    buf_am = torch.empty((H, B, NUM_NATIVE_ACTIONS), dtype=torch.bool, device=device)
    buf_sm = torch.empty((H, B, NUM_SPATIAL_ACTIONS, PATCH_SIZE, PATCH_SIZE), dtype=torch.bool, device=device)
    buf_act = torch.empty((H, B), dtype=torch.long, device=device)
    buf_tile = torch.empty((H, B), dtype=torch.long, device=device)
    buf_lp = torch.empty((H, B), dtype=torch.float32, device=device)
    buf_val = torch.empty((H, B), dtype=torch.float32, device=device)
    buf_rew = torch.empty((H, B), dtype=torch.float32, device=device)
    buf_done = torch.empty((H, B), dtype=torch.float32, device=device)

    obs = env.reset()
    t0 = time.time()
    best_ret = -1e9
    best_ev: Dict[str, Any] = {}
    history: List[Dict[str, Any]] = []
    d_cur = float(args.diff_start)
    tr_w1_ema = 0.0
    tr_ep_ema = 0.0

    def greedy_fn(g: torch.Tensor, e: torch.Tensor, am: torch.Tensor, sm: torch.Tensor):
        with torch.amp.autocast("cuda", dtype=torch.bfloat16, enabled=use_amp):
            if float(args.eval_temp) > 1e-4:
                al, tl, _ = policy(g, e, am, sm)
                act = torch.distributions.Categorical(logits=al / float(args.eval_temp)).sample()
                b_ar = torch.arange(g.shape[0], device=g.device)
                tile = tl[b_ar, act.clamp(0, NUM_SPATIAL_ACTIONS - 1)].argmax(dim=-1)
                return act, tile
            return policy.greedy_action(g, e, am, sm)

    for upd in range(1, args.updates + 1):
        frac = 1.0 - (upd - 1) / max(1, args.updates)
        if not bool(args.adaptive_curriculum):
            # Linear vanilla difficulty curriculum (reaches full [diff_end-0.15, diff_end] by 65% of training)
            c_prog = min(1.0, (upd - 1) / max(1.0, 0.65 * args.updates))
            d_cur = float(args.diff_start) + (float(args.diff_end) - float(args.diff_start)) * c_prog
        env.diff_lo = max(0.0, d_cur - 0.12) if d_cur >= 0.25 else max(0.0, d_cur - 0.05)
        env.diff_hi = min(1.0, d_cur)
        cur_lr = args.lr * (0.15 + 0.85 * 0.5 * (1.0 + np.cos(np.pi * (1.0 - frac))))
        for pg in optimizer.param_groups:
            pg["lr"] = cur_lr * float(pg.get("lr_mul", 1.0))
        efl = float(args.act_ent_floor)
        cur_a_ent = args.act_ent_coef * (efl + (1.0 - efl) * frac)
        cur_t_ent = args.tile_ent_coef * (0.25 + 0.75 * frac)

        policy.eval()
        ep_done_cnt = 0
        ep_w1_cnt = 0
        with torch.no_grad():
            for t in range(H):
                g, e, am, sm = obs
                buf_g[t] = g.half()
                buf_e[t] = e
                buf_am[t] = am
                buf_sm[t] = sm
                with torch.amp.autocast("cuda", dtype=torch.bfloat16, enabled=use_amp):
                    act, tile, jlp, val = policy.sample_action(g, e, am, sm)
                obs, rew, done, info = env.step(act, tile)
                if done.any():
                    ep_done_cnt += int(done.sum().item())
                    ep_w1_cnt += int((done & (info["wave1_survived"] > 0.5)).sum().item())
                buf_act[t] = act
                buf_tile[t] = tile
                buf_lp[t] = jlp
                buf_val[t] = val
                buf_rew[t] = rew
                buf_done[t] = done.float()
            with torch.amp.autocast("cuda", dtype=torch.bfloat16, enabled=use_amp):
                _, _, next_v = policy(*obs)

        if ep_done_cnt > 0:
            cur_w1 = ep_w1_cnt / float(ep_done_cnt)
            tr_w1_ema = cur_w1 if tr_ep_ema < 0.5 else (0.75 * tr_w1_ema + 0.25 * cur_w1)
            tr_ep_ema += 1.0
            if bool(args.adaptive_curriculum) and tr_ep_ema >= float(args.curr_min_hold) and tr_w1_ema >= float(args.w1_gate) and d_cur < float(args.diff_end) - 1e-4:
                d_prev = d_cur
                d_cur = min(float(args.diff_end), round(d_cur + 0.10, 2))
                tr_w1_ema = 0.25
                tr_ep_ema = 0.0
                print(f"  [AdaptiveCurr upd={upd}] Mastered d={d_prev:.2f} (w1_ema>={args.w1_gate:.2f}) -> advancing to d={d_cur:.2f}!", flush=True)

        # GAE
        adv = torch.zeros((H, B), dtype=torch.float32, device=device)
        last_gae = torch.zeros(B, dtype=torch.float32, device=device)
        for t in reversed(range(H)):
            nonterm = 1.0 - buf_done[t]
            nv = next_v if t == H - 1 else buf_val[t + 1]
            delta = buf_rew[t] + args.gamma * nv * nonterm - buf_val[t]
            last_gae = delta + args.gamma * args.gae_lambda * nonterm * last_gae
            adv[t] = last_gae
        ret = adv + buf_val

        N = H * B
        fg = buf_g.reshape(N, in_ch, PATCH_SIZE, PATCH_SIZE)
        fe = buf_e.reshape(N, e_dim)
        fam = buf_am.reshape(N, NUM_NATIVE_ACTIONS)
        fsm = buf_sm.reshape(N, NUM_SPATIAL_ACTIONS, PATCH_SIZE, PATCH_SIZE)
        fact = buf_act.reshape(N)
        ftile = buf_tile.reshape(N)
        flp = buf_lp.reshape(N)
        fadv = adv.reshape(N)
        fret = ret.reshape(N)
        fold_v = buf_val.reshape(N)
        fadv = (fadv - fadv.mean()) / fadv.std().clamp(min=1e-6)

        policy.train()
        critic_only = upd <= int(args.critic_warmup)
        pg_l_sum, vf_l_sum, aent_sum, tent_sum, n_mb = 0.0, 0.0, 0.0, 0.0, 0
        for _ep in range(args.epochs):
            perm = torch.randperm(N, device=device)
            for s0 in range(0, N, args.minibatch):
                mb = perm[s0 : s0 + args.minibatch]
                with torch.amp.autocast("cuda", dtype=torch.bfloat16, enabled=use_amp):
                    new_lp, a_ent, t_ent, new_v = policy.evaluate_actions(
                        fg[mb].float(), fe[mb], fam[mb], fsm[mb], fact[mb], ftile[mb]
                    )
                v_clipped = fold_v[mb] + (new_v - fold_v[mb]).clamp(-5.0, 5.0)
                vf_unclipped = torch.nn.functional.smooth_l1_loss(new_v, fret[mb], beta=5.0, reduction="none")
                vf_clipped = torch.nn.functional.smooth_l1_loss(v_clipped, fret[mb], beta=5.0, reduction="none")
                vf_loss = 0.5 * torch.maximum(vf_unclipped, vf_clipped).mean()
                if critic_only:
                    loss = 0.5 * vf_loss
                    pg_loss = torch.zeros_like(vf_loss)
                else:
                    ratio = (new_lp - flp[mb]).clamp(-10.0, 10.0).exp()
                    pg1 = -fadv[mb] * ratio
                    pg2 = -fadv[mb] * ratio.clamp(0.8, 1.2)
                    pg_loss = torch.maximum(pg1, pg2).mean()
                    loss = pg_loss + 0.5 * vf_loss - cur_a_ent * a_ent.mean() - cur_t_ent * t_ent.mean()
                optimizer.zero_grad(set_to_none=True)
                loss.backward()
                torch.nn.utils.clip_grad_norm_(policy.parameters(), 1.0)
                optimizer.step()
                pg_l_sum += float(pg_loss.item())
                vf_l_sum += float(vf_loss.item())
                aent_sum += float(a_ent.mean().item())
                tent_sum += float(t_ent.mean().item())
                n_mb += 1

        if upd % args.eval_every == 0 or upd == args.updates:
            policy.eval()
            ev = evaluate_native_early(test_npz, device, greedy_fn, use_flow_prior=bool(args.use_flow_prior))
            dt = time.time() - t0
            is_best = ev["mean_ret"] > best_ret
            torch.save({"state_dict": policy.state_dict(), "eval": ev, "update": upd, "args": vars(args)}, run_dir / "last_native_early.pt")
            if is_best:
                best_ret = ev["mean_ret"]
                best_ev = dict(ev)
                torch.save({"state_dict": policy.state_dict(), "eval": ev, "update": upd, "args": vars(args)}, ckpt_out)
            row = {
                "upd": upd,
                "elapsed_s": round(dt, 1),
                "pg": round(pg_l_sum / max(1, n_mb), 4),
                "vf": round(vf_l_sum / max(1, n_mb), 3),
                "aent": round(aent_sum / max(1, n_mb), 3),
                "tent": round(tent_sum / max(1, n_mb), 3),
                **ev,
            }
            history.append(row)
            star = "*" if is_best else " "
            print(
                f"Upd {upd:4d}/{args.updates} ({dt:5.0f}s d={d_cur:.2f} trW1={100*tr_w1_ema:4.1f}%) | {_fmt_ev('NativeEarly' + star, ev)} "
                f"| aH={row['aent']:.2f} tH={row['tent']:.2f} vf={row['vf']:.2f}",
                flush=True,
            )

    # Load best checkpoint & export FP32 ONNX with parity verification
    if ckpt_out.exists():
        ck_best = torch.load(ckpt_out, map_location=device, weights_only=False)
        policy.load_state_dict(ck_best["state_dict"])
    policy.eval()
    onnx_bytes = export_native_early_onnx(policy, onnx_out)
    sess = ort.InferenceSession(str(onnx_out), providers=["CPUExecutionProvider"])
    g0, e0, am0, sm0 = obs
    with torch.no_grad():
        pa, pt, pv = policy(g0[:1], e0[:1], am0[:1], sm0[:1])
    oa, ot, ov = sess.run(
        None,
        {
            "grid": g0[:1].cpu().numpy(),
            "econ": e0[:1].cpu().numpy(),
            "action_mask": am0[:1].cpu().numpy(),
            "spatial_masks": sm0[:1].cpu().numpy(),
        },
    )
    max_err = max(
        float(np.max(np.abs(pa.cpu().numpy() - oa))),
        float(np.max(np.abs(pt.cpu().numpy() - ot))),
        float(np.max(np.abs(pv.cpu().numpy() - ov))),
    )
    report = {
        "run_name": args.run_name,
        "params": count_native_early_params(policy),
        "onnx_path": str(onnx_out),
        "onnx_kb": round(onnx_bytes / 1024.0, 1),
        "onnx_max_abs_err": round(max_err, 6),
        "elapsed_s": round(time.time() - t0, 1),
        "random_baseline": rand_ev,
        "best_eval": best_ev,
        "history": history,
    }
    (run_dir / "native_early_report.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(f"[NativeEarly DONE] Best={_fmt_ev('Best', best_ev)} | ONNX={onnx_out.name} ({onnx_bytes/1024:.0f} KB, err={max_err:.2e})", flush=True)


if __name__ == "__main__":
    main()
