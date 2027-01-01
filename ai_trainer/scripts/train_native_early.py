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
    parser.add_argument("--tile-ent-coef", type=float, default=0.004)
    parser.add_argument("--critic-warmup", type=int, default=0)
    parser.add_argument("--eval-every", type=int, default=40)
    parser.add_argument("--diff-start", type=float, default=0.80, help="Initial training difficulty slider [0.0..1.0]")
    parser.add_argument("--diff-end", type=float, default=1.00, help="Final training difficulty slider [0.0..1.0]")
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

    policy = NativeEarlyJointUNet().to(device)
    if args.warm_start and Path(args.warm_start).exists():
        ck = torch.load(args.warm_start, map_location=device, weights_only=False)
        sd = ck.get("state_dict") or ck
        policy.load_state_dict(sd, strict=True)
        print(f"[NativeEarly] Warm-started from {args.warm_start}", flush=True)

    print(
        f"[NativeEarly] Device={device} (amp_bf16={use_amp}) Params={count_native_early_params(policy):,} "
        f"B={args.batch_size} H={args.horizon} Updates={args.updates} (~{args.batch_size*args.horizon*args.updates/1e6:.2f}M steps)",
        flush=True,
    )

    # Baseline random policy on all 48 held-out unseen real maps
    rand_ev = evaluate_native_early(test_npz, device, random_native_early_policy)
    print(_fmt_ev("Random Legal", rand_ev), flush=True)

    env = BatchNativeEarlySandbox(
        train_npz,
        batch_size=args.batch_size,
        device=device,
        seed=int(args.seed),
        augment_d4=True,
        difficulty_range=(float(args.diff_start), min(1.0, float(args.diff_start) + 0.15)),
    )
    optimizer = torch.optim.AdamW(policy.parameters(), lr=args.lr, eps=1e-5, weight_decay=1e-4)

    H, B = args.horizon, args.batch_size
    buf_g = torch.empty((H, B, NATIVE_GRID_CHANNELS, PATCH_SIZE, PATCH_SIZE), dtype=torch.float16, device=device)
    buf_e = torch.empty((H, B, NATIVE_ECON_DIM), dtype=torch.float32, device=device)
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

    def greedy_fn(g: torch.Tensor, e: torch.Tensor, am: torch.Tensor, sm: torch.Tensor):
        with torch.amp.autocast("cuda", dtype=torch.bfloat16, enabled=use_amp):
            return policy.greedy_action(g, e, am, sm)

    for upd in range(1, args.updates + 1):
        frac = 1.0 - (upd - 1) / max(1, args.updates)
        # Smooth vanilla difficulty curriculum (reaches full [diff_end-0.15, diff_end] by 65% of training)
        c_prog = min(1.0, (upd - 1) / max(1.0, 0.65 * args.updates))
        d_cur = float(args.diff_start) + (float(args.diff_end) - float(args.diff_start)) * c_prog
        env.diff_lo = max(0.0, d_cur - 0.15) if d_cur >= 0.30 else max(0.0, d_cur - 0.05)
        env.diff_hi = min(1.0, d_cur)
        cur_lr = args.lr * (0.15 + 0.85 * 0.5 * (1.0 + np.cos(np.pi * (1.0 - frac))))
        for pg in optimizer.param_groups:
            pg["lr"] = cur_lr
        cur_a_ent = args.act_ent_coef * (0.25 + 0.75 * frac)
        cur_t_ent = args.tile_ent_coef * (0.25 + 0.75 * frac)

        policy.eval()
        with torch.no_grad():
            for t in range(H):
                g, e, am, sm = obs
                buf_g[t] = g.half()
                buf_e[t] = e
                buf_am[t] = am
                buf_sm[t] = sm
                with torch.amp.autocast("cuda", dtype=torch.bfloat16, enabled=use_amp):
                    act, tile, jlp, val = policy.sample_action(g, e, am, sm)
                obs, rew, done, _info = env.step(act, tile)
                buf_act[t] = act
                buf_tile[t] = tile
                buf_lp[t] = jlp
                buf_val[t] = val
                buf_rew[t] = rew
                buf_done[t] = done.float()
            with torch.amp.autocast("cuda", dtype=torch.bfloat16, enabled=use_amp):
                _, _, next_v = policy(*obs)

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
        fg = buf_g.reshape(N, NATIVE_GRID_CHANNELS, PATCH_SIZE, PATCH_SIZE)
        fe = buf_e.reshape(N, NATIVE_ECON_DIM)
        fam = buf_am.reshape(N, NUM_NATIVE_ACTIONS)
        fsm = buf_sm.reshape(N, NUM_SPATIAL_ACTIONS, PATCH_SIZE, PATCH_SIZE)
        fact = buf_act.reshape(N)
        ftile = buf_tile.reshape(N)
        flp = buf_lp.reshape(N)
        fadv = adv.reshape(N)
        fret = ret.reshape(N)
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
                vf_loss = 0.5 * ((new_v - fret[mb]) ** 2).mean()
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
            ev = evaluate_native_early(test_npz, device, greedy_fn)
            dt = time.time() - t0
            is_best = ev["mean_ret"] > best_ret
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
                f"Upd {upd:4d}/{args.updates} ({dt:5.0f}s d={d_cur:.2f}) | {_fmt_ev('NativeEarly' + star, ev)} "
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
