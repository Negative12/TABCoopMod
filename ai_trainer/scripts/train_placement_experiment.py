"""Pure-outcome GPU Masked PPO training for Dual-Head `SpatialPlacementUNet`.

Trains strictly on the 191 real `.tabmap.bin` training maps (`placement_train_patches.npz`,
1,198 patches x D4 = 9,584 real-map bases) with ZERO rule imitation, and evaluates apples-to-apples
against `Random Legal`, `Greedy FindBuildSpot`, and `Human Heuristic` on the 48 held-out real
test maps (`placement_test_patches.npz`, 203 patches).
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path
import sys
import time
from typing import Any, Callable, Dict, List, Tuple
import numpy as np
import onnxruntime as ort
from PIL import Image, ImageDraw
import torch
from torch.distributions import Categorical
import torch.nn.functional as F

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from tab_ai_prep.placement_dataset import PATCH_SIZE
from tab_ai_prep.placement_policy import (
    SpatialPlacementUNet,
    count_parameters,
    export_placement_onnx,
    greedy_placement_action,
    load_placement_weights_compat,
)
from tab_ai_prep.placement_sandbox import (
    B_TESLA,
    COND_DIM,
    GRID_CHANNELS,
    MAX_SEQ_LEN,
    BatchPlacementSandbox,
    greedy_find_build_spot_actions,
    human_heuristic_actions,
    random_legal_actions,
)


def evaluate_placement_policy(
    val_npz: Path,
    device: str,
    action_fn: Callable[[BatchPlacementSandbox, torch.Tensor, torch.Tensor, torch.Tensor], torch.Tensor],
    seed: int = 77777,
    fog_progressive: bool = True,
    capture_rgb_indices: Tuple[int, ...] = (),
    zero_blueprint: bool = False,
) -> Tuple[Dict[str, float], Dict[int, np.ndarray]]:
    """Evaluates across ALL held-out test patches in a single deterministic pass."""
    n_val = int(np.load(val_npz)["terrain"].shape[0])
    env = BatchPlacementSandbox(
        val_npz,
        batch_size=n_val,
        device=device,
        seed=seed,
        augment_d4=False,
        fog_progressive=fog_progressive,
        ally_interference_prob=0.20,
        include_defense=True,
        sequential_eval=True,
        blueprint_aug=False,
        zero_blueprint=bool(zero_blueprint),
    )
    B = env.B
    grid, cond, legal = env.reset()
    ep_ret = torch.zeros(B, dtype=torch.float32, device=env.device)
    done_seen = torch.zeros(B, dtype=torch.bool, device=env.device)
    tes_r_sum = 0.0
    tes_lt7_cnt = 0.0
    tes_tot_cnt = 0.0

    metrics: Dict[str, torch.Tensor] = {
        k: torch.zeros(B, dtype=torch.float32, device=env.device)
        for k in (
            "dual_cov_pct", "mean_farm_food", "grass_encr_pct", "sust_pop",
            "total_gold_8h", "total_food_prod", "total_res_prod",
            "econ_choke_cells", "n_failed_key", "ep_skips", "ep_exposure", "stone_burial", "ep_def_score", "n_houses", "n_farms",
            "sealed_house_frac", "dir_sealed_frac", "dir_surv_h_frac", "dir_cc_surv", "cc_survived", "infected_houses", "n_wall_tiles", "n_wall_anchored",
            "bp_house_pct", "bp_brick_pct", "bp_core_hit", "bp_has_city",
        )
    }
    captured: Dict[int, np.ndarray] = {}

    with torch.no_grad():
        for _ in range(MAX_SEQ_LEN + 2):
            # Capture RGB immediately before the terminal step resets captured arenas
            for ci in capture_rgb_indices:
                if ci not in captured and int(env.step_idx[ci].item()) == int(env.seq_len[ci].item()) - 1:
                    captured[ci] = env.render_layout_rgb(ci)

            acts = action_fn(env, grid, cond, legal)
            t_m = (~done_seen) & (env.cur_type == B_TESLA) & (env.has_cc > 0.5) & legal.view(B, -1).any(dim=1) & (acts < PATCH_SIZE * PATCH_SIZE)
            if t_m.any():
                ta = acts[t_m]
                tr = env.rr_center[ta // PATCH_SIZE, ta % PATCH_SIZE]
                tes_r_sum += float(tr.sum().item())
                tes_lt7_cnt += float((tr < 7.0).float().sum().item())
                tes_tot_cnt += float(tr.numel())
            (grid, cond, legal), rew, done, info = env.step(acts)
            ep_ret += torch.where(~done_seen, rew, torch.zeros_like(rew))
            newly = done & (~done_seen)
            if newly.any():
                for k in metrics:
                    metrics[k] = torch.where(newly, info[k].float(), metrics[k])
                done_seen |= newly
                if done_seen.all():
                    break

    farm_mask = metrics["n_farms"] > 0.5
    out = {
        "mean_return": round(float(ep_ret.mean().item()), 3),
        "sust_pop": round(float(metrics["sust_pop"].mean().item()), 1),
        "gold_8h": round(float(metrics["total_gold_8h"].mean().item()), 1),
        "food_prod": round(float(metrics["total_food_prod"].mean().item()), 1),
        "res_prod": round(float(metrics["total_res_prod"].mean().item()), 1),
        "dual_cov_pct": round(float(metrics["dual_cov_pct"].mean().item()) * 100.0, 2),
        "mean_farm_food": round(float(metrics["mean_farm_food"][farm_mask].mean().item()) if farm_mask.any() else 0.0, 2),
        "grass_encr_pct": round(float(metrics["grass_encr_pct"].mean().item()) * 100.0, 2),
        "econ_choke_cells": round(float(metrics["econ_choke_cells"].mean().item()), 2),
        "def_score": round(float(metrics["ep_def_score"].mean().item()), 2),
        "exposure": round(float(metrics["ep_exposure"].mean().item()), 2),
        "stone_burial": round(float(metrics["stone_burial"].mean().item()), 2),
        "fail_key_pct": round(float((metrics["n_failed_key"] > 0.5).float().mean().item()) * 100.0, 2),
        "mean_fail_key": round(float(metrics["n_failed_key"].mean().item()), 3),
        "mean_skips": round(float(metrics["ep_skips"].mean().item()), 2),
        "n_houses": round(float(metrics["n_houses"].mean().item()), 1),
        "sealed_pct": round(float(metrics["sealed_house_frac"].mean().item()) * 100.0, 1),
        "dir_seal_pct": round(float(metrics["dir_sealed_frac"].mean().item()) * 100.0, 1),
        "dir_hsurv_pct": round(float(metrics["dir_surv_h_frac"].mean().item()) * 100.0, 1),
        "dir_cc_pct": round(float(metrics["dir_cc_surv"].mean().item()) * 100.0, 1),
        "cc_surv_pct": round(float(metrics["cc_survived"].mean().item()) * 100.0, 1),
        "inf_houses": round(float(metrics["infected_houses"].mean().item()), 1),
        "wall_tiles": round(float(metrics["n_wall_tiles"].mean().item()), 1),
        "wall_anchored": round(float(metrics["n_wall_anchored"].mean().item()), 2),
        "bp_house_pct": round(
            float(metrics["bp_house_pct"][metrics["bp_has_city"] > 0.5].mean().item()) * 100.0
            if (metrics["bp_has_city"] > 0.5).any() else 0.0,
            1,
        ),
        "bp_brick_pct": round(
            float(metrics["bp_brick_pct"][metrics["bp_has_city"] > 0.5].mean().item()) * 100.0
            if (metrics["bp_has_city"] > 0.5).any() else 0.0,
            1,
        ),
        "bp_core_pct": round(float(metrics["bp_core_hit"].mean().item()) * 100.0, 1),
        "tes_mean_r": round(tes_r_sum / max(1.0, tes_tot_cnt), 2),
        "tes_lt7_pct": round(tes_lt7_cnt / max(1.0, tes_tot_cnt) * 100.0, 1),
    }
    return out, captured


def benchmark_onnx_cpu(onnx_path: Path) -> Dict[str, Dict[str, float]]:
    so = ort.SessionOptions()
    so.intra_op_num_threads = 1
    so.inter_op_num_threads = 1
    sess = ort.InferenceSession(str(onnx_path), sess_options=so, providers=["CPUExecutionProvider"])
    out: Dict[str, Dict[str, float]] = {}
    for bs in (1, 4):
        feed = {
            "local_grid": np.zeros((bs, GRID_CHANNELS, PATCH_SIZE, PATCH_SIZE), dtype=np.float32),
            "cond_vec": np.zeros((bs, COND_DIM), dtype=np.float32),
            "legal_mask": np.ones((bs, PATCH_SIZE, PATCH_SIZE), dtype=bool),
        }
        for _ in range(10):
            sess.run(None, feed)
        times = []
        for _ in range(80):
            t0 = time.perf_counter()
            sess.run(None, feed)
            times.append((time.perf_counter() - t0) * 1000.0)
        out[f"B={bs}"] = {
            "mean_ms": round(float(np.mean(times)), 3),
            "p95_ms": round(float(np.percentile(times, 95)), 3),
        }
    return out


def save_comparison_strip(panels: List[Tuple[str, np.ndarray]], out_path: Path, scale: int = 8) -> None:
    pad = 8
    header = 24
    pw = PATCH_SIZE * scale
    w = len(panels) * pw + (len(panels) + 1) * pad
    h = pw + header + pad
    canvas = Image.new("RGB", (w, h), (22, 22, 26))
    draw = ImageDraw.Draw(canvas)
    for i, (label, rgb) in enumerate(panels):
        x_off = pad + i * (pw + pad)
        draw.text((x_off + 6, 5), str(label), fill=(235, 235, 240))
        im = Image.fromarray(rgb).resize((pw, pw), resample=Image.NEAREST)
        canvas.paste(im, (x_off, header))
    canvas.save(out_path)


def _fmt_eval(tag: str, ev: Dict[str, float]) -> str:
    return (
        f"[{tag:<15}] ret={ev['mean_return']:6.2f} pop={ev['sust_pop']:5.1f} h={ev['n_houses']:4.1f} "
        f"dual={ev['dual_cov_pct']:5.1f}% seal={ev.get('dir_seal_pct', 0.0):4.1f}/{ev.get('sealed_pct', 0.0):4.1f}% "
        f"hsurv={ev.get('dir_hsurv_pct', 0.0):4.1f}% "
        f"inf={ev.get('inf_houses', 0.0):4.1f} wt={ev.get('wall_tiles', 0.0):4.1f}(a={ev.get('wall_anchored', 0.0):.1f}) "
        f"farm={ev['mean_farm_food']:4.1f} grass={ev['grass_encr_pct']:4.1f}% "
        f"exp={ev.get('exposure', 0.0):4.2f} stBur={ev.get('stone_burial', 0.0):4.2f} fail={ev['fail_key_pct']:4.1f}%"
    )


def main() -> None:
    parser = argparse.ArgumentParser(description="Pure-outcome GPU Masked PPO for Dual-Head SpatialPlacementUNet")
    parser.add_argument("--train-npz", type=str, default=str(ROOT / "data" / "placement_train_patches.npz"))
    parser.add_argument("--test-npz", type=str, default=str(ROOT / "data" / "placement_test_patches.npz"))
    parser.add_argument("--batch-size", type=int, default=128)
    parser.add_argument("--horizon", type=int, default=96)
    parser.add_argument("--updates", type=int, default=320)
    parser.add_argument("--epochs", type=int, default=3)
    parser.add_argument("--minibatch", type=int, default=256)
    parser.add_argument("--lr", type=float, default=3.5e-4)
    parser.add_argument("--gamma", type=float, default=0.99)
    parser.add_argument("--gae-lambda", type=float, default=0.95)
    parser.add_argument("--ent-coef", type=float, default=0.014)
    parser.add_argument("--eval-every", type=int, default=20)
    parser.add_argument("--no-amp", action="store_true")
    parser.add_argument("--run-name", type=str, default="exp_placement_v1")
    parser.add_argument("--zero-blueprint", action="store_true", help="Zero ch23..27 blueprint channels for pure-vanilla zero-blueprint parity")
    parser.add_argument("--bp-shaping-scale", type=float, default=0.0, help="Blueprint shaping multiplier (default 0.0 = pure vanilla)")
    parser.add_argument("--warm-start", type=str, default="", help="Optional legacy/v45 placement .pt checkpoint (auto-expanded 42->44)")
    parser.add_argument("--critic-warmup", type=int, default=0, help="Updates to train value head only before actor PPO updates")
    parser.add_argument("--cc-patch-prob", type=float, default=0.0, help="Sampling probability of CC patches (0.0 = uniform dataset mix)")
    parser.add_argument("--enable-skip-action", action="store_true", help="Enable v51 2305th learnable SKIP/ABORT veto action")
    args = parser.parse_args()

    device = "cuda" if torch.cuda.is_available() else "cpu"
    use_amp = (device == "cuda") and (not args.no_amp)
    train_npz = Path(args.train_npz)
    test_npz = Path(args.test_npz)
    run_dir = ROOT / "runs" / args.run_name
    run_dir.mkdir(parents=True, exist_ok=True)
    onnx_out = ROOT / "models" / f"tab_{args.run_name}.onnx"
    ckpt_out = run_dir / "best_placement.pt"

    policy = SpatialPlacementUNet(enable_skip_action=bool(args.enable_skip_action)).to(device)
    if args.warm_start and Path(args.warm_start).exists():
        ck_ws = torch.load(args.warm_start, map_location=device, weights_only=False)
        sd_ws = ck_ws.get("placement_state_dict") or ck_ws.get("state_dict") or ck_ws
        exp_ws = load_placement_weights_compat(policy, sd_ws)
        print(f"[PlaceExp] Warm-started from {args.warm_start} (expanded={exp_ws})", flush=True)
    n_params = count_parameters(policy)
    print(
        f"[PlaceExp] Device={device} (amp_bf16={use_amp}) Params={n_params:,} zero_bp={args.zero_blueprint} bp_sh={args.bp_shaping_scale} "
        f"B={args.batch_size} H={args.horizon} Updates={args.updates} (~{args.batch_size*args.horizon*args.updates/1e6:.2f}M placements)",
        flush=True,
    )

    vis_ids = (0, 24, 88, 150)

    # 1. Apples-to-apples baselines on ALL 203 held-out test patches (48 unseen real maps!)
    rand_ev, rand_rgb = evaluate_placement_policy(test_npz, device, lambda e, g, c, m: random_legal_actions(e, m), capture_rgb_indices=vis_ids, zero_blueprint=args.zero_blueprint)
    greedy_ev, greedy_rgb = evaluate_placement_policy(test_npz, device, lambda e, g, c, m: greedy_find_build_spot_actions(e, g, m), capture_rgb_indices=vis_ids, zero_blueprint=args.zero_blueprint)
    human_ev, human_rgb = evaluate_placement_policy(test_npz, device, lambda e, g, c, m: human_heuristic_actions(e, g, m), capture_rgb_indices=vis_ids, zero_blueprint=args.zero_blueprint)
    print(_fmt_eval("Random Legal", rand_ev), flush=True)
    print(_fmt_eval("Greedy FindSpot", greedy_ev), flush=True)
    print(_fmt_eval("Human Heuristic", human_ev), flush=True)

    # 2. Training environment (1,198 real-map patches x D4 = 9,584 bases)
    env = BatchPlacementSandbox(
        train_npz,
        batch_size=args.batch_size,
        device=device,
        seed=20261216,
        augment_d4=True,
        fog_progressive=True,
        ally_interference_prob=0.25,
        include_defense=True,
        bp_shaping_scale=float(args.bp_shaping_scale),
        zero_blueprint=bool(args.zero_blueprint),
        cc_patch_prob=float(args.cc_patch_prob),
    )
    optimizer = torch.optim.AdamW(policy.parameters(), lr=args.lr, eps=1e-5, weight_decay=1e-4)

    H, B = args.horizon, args.batch_size
    grid, cond, legal = env.reset()
    t0 = time.time()
    best_ret = -1e9
    best_ev: Dict[str, float] = {}
    history: List[Dict[str, Any]] = []

    # Rollout buffers in GPU memory (`56 * 128 * 23 * 48 * 48 * 2 bytes` ~= 760 MB in fp16)
    buf_g = torch.empty((H, B, GRID_CHANNELS, PATCH_SIZE, PATCH_SIZE), dtype=torch.float16, device=device)
    buf_c = torch.empty((H, B, COND_DIM), dtype=torch.float32, device=device)
    buf_m = torch.empty((H, B, PATCH_SIZE, PATCH_SIZE), dtype=torch.bool, device=device)
    buf_act = torch.empty((H, B), dtype=torch.long, device=device)
    buf_lp = torch.empty((H, B), dtype=torch.float32, device=device)
    buf_val = torch.empty((H, B), dtype=torch.float32, device=device)
    buf_rew = torch.empty((H, B), dtype=torch.float32, device=device)
    buf_done = torch.empty((H, B), dtype=torch.float32, device=device)
    buf_ok = torch.empty((H, B), dtype=torch.float32, device=device)

    def neural_greedy(_e: BatchPlacementSandbox, g: torch.Tensor, c: torch.Tensor, m: torch.Tensor) -> torch.Tensor:
        with torch.amp.autocast("cuda", dtype=torch.bfloat16, enabled=use_amp):
            lg, _ = policy(g, c, m)
        return greedy_placement_action(lg)

    for upd in range(1, args.updates + 1):
        frac = 1.0 - (upd - 1) / max(1, args.updates)
        cur_lr = args.lr * (0.15 + 0.85 * 0.5 * (1.0 + np.cos(np.pi * (1.0 - frac))))
        for pg in optimizer.param_groups:
            pg["lr"] = cur_lr
        ent_coef = args.ent_coef * (0.28 + 0.72 * frac)

        policy.eval()
        with torch.no_grad():
            for t in range(H):
                buf_g[t] = grid.half()
                buf_c[t] = cond
                buf_m[t] = legal
                buf_ok[t] = legal.view(B, -1).any(dim=1).float()

                with torch.amp.autocast("cuda", dtype=torch.bfloat16, enabled=use_amp):
                    logits, vals = policy(grid, cond, legal)
                logits_f = logits.float()
                dist = Categorical(logits=logits_f)
                act = dist.sample()
                lp = dist.log_prob(act)

                buf_act[t] = act
                buf_lp[t] = lp
                buf_val[t] = vals.float()

                (grid, cond, legal), rew, done, _info = env.step(act)
                buf_rew[t] = rew
                buf_done[t] = done.float()

            with torch.amp.autocast("cuda", dtype=torch.bfloat16, enabled=use_amp):
                _, next_val = policy(grid, cond, legal)
            next_val = next_val.float()

        # GAE
        adv = torch.zeros_like(buf_rew)
        last_gae = torch.zeros(B, dtype=torch.float32, device=device)
        for t in reversed(range(H)):
            nt = 1.0 - buf_done[t]
            nv = next_val if t == H - 1 else buf_val[t + 1]
            delta = buf_rew[t] + args.gamma * nv * nt - buf_val[t]
            last_gae = delta + args.gamma * args.gae_lambda * nt * last_gae
            adv[t] = last_gae
        ret = adv + buf_val

        # Flatten `[H, B]` -> `[N]`
        N = H * B
        fg = buf_g.reshape(N, GRID_CHANNELS, PATCH_SIZE, PATCH_SIZE)
        fc = buf_c.reshape(N, COND_DIM)
        fm = buf_m.reshape(N, PATCH_SIZE, PATCH_SIZE)
        fa = buf_act.reshape(N)
        flp = buf_lp.reshape(N)
        fok = buf_ok.reshape(N)
        fadv = adv.reshape(N)
        fret = ret.reshape(N)

        ok_cnt = fok.sum().clamp(min=1.0)
        am = (fadv * fok).sum() / ok_cnt
        astd = (((fadv - am) ** 2 * fok).sum() / ok_cnt).sqrt().clamp(min=1e-6)
        fadv = (fadv - am) / astd

        policy.train()
        for _ep in range(args.epochs):
            perm = torch.randperm(N, device=device)
            for s0 in range(0, N, args.minibatch):
                mb = perm[s0 : s0 + args.minibatch]
                with torch.amp.autocast("cuda", dtype=torch.bfloat16, enabled=use_amp):
                    logits, vals = policy(fg[mb].float(), fc[mb], fm[mb])
                logits_f = logits.float()
                logp_all = F.log_softmax(logits_f, dim=-1)
                new_lp = logp_all.gather(1, fa[mb].unsqueeze(1)).squeeze(1)
                # Masked entropy over legal cells (+ optional 2305th SKIP action slot)
                p_all = logp_all.exp()
                m_flat = fm[mb].reshape(-1, PATCH_SIZE * PATCH_SIZE)
                if logits_f.shape[-1] == PATCH_SIZE * PATCH_SIZE + 1:
                    m_flat = torch.cat([m_flat, torch.ones((m_flat.shape[0], 1), dtype=torch.bool, device=device)], dim=-1)
                ent = -(p_all * torch.where(m_flat, logp_all, torch.zeros_like(logp_all))).sum(dim=-1)

                w_ok = fok[mb]
                w_sum = w_ok.sum().clamp(min=1.0)
                ratio = torch.exp((new_lp - flp[mb]).clamp(-5.0, 5.0))
                surr1 = ratio * fadv[mb]
                surr2 = ratio.clamp(0.8, 1.2) * fadv[mb]
                pg_loss = -(torch.minimum(surr1, surr2) * w_ok).sum() / w_sum
                v_loss = 0.5 * ((vals.float() - fret[mb]) ** 2).mean()
                ent_loss = -(ent * w_ok).sum() / w_sum

                if upd <= args.critic_warmup:
                    loss = 0.45 * v_loss
                else:
                    loss = pg_loss + 0.45 * v_loss + ent_coef * ent_loss
                optimizer.zero_grad(set_to_none=True)
                loss.backward()
                torch.nn.utils.clip_grad_norm_(policy.parameters(), 0.7)
                optimizer.step()

        if upd == 1 or upd % args.eval_every == 0 or upd == args.updates:
            policy.eval()
            ev, _ = evaluate_placement_policy(test_npz, device, neural_greedy, zero_blueprint=args.zero_blueprint)
            star = ""
            if ev["mean_return"] > best_ret:
                best_ret = ev["mean_return"]
                best_ev = dict(ev)
                torch.save({"state_dict": policy.state_dict(), "update": upd, "eval": ev}, ckpt_out)
                star = "*"
            elapsed = time.time() - t0
            steps_m = upd * H * B / 1e6
            print(
                f"[PPO {upd:3d}/{args.updates}] {steps_m:4.2f}M | ret={ev['mean_return']:6.2f}{star:<1} "
                f"pop={ev['sust_pop']:5.1f} gold={ev['gold_8h']:6.1f} res={ev['res_prod']:5.1f} "
                f"dual={ev['dual_cov_pct']:5.1f}% farm={ev['mean_farm_food']:4.1f} grass={ev['grass_encr_pct']:4.1f}% "
                f"chk={ev['econ_choke_cells']:4.1f} def={ev['def_score']:5.2f} cc={ev.get('cc_surv_pct', 0.0):4.1f}% exp={ev['exposure']:4.2f} "
                f"skp={ev.get('mean_skips', 0.0):4.1f} fail={ev['fail_key_pct']:4.1f}% | lr={cur_lr:.1e} {elapsed:.0f}s",
                flush=True,
            )
            history.append({"update": upd, "steps_m": round(steps_m, 3), "elapsed_s": round(elapsed, 1), **ev})

    # 3. Reload best checkpoint, export ONNX, capture visual comparison strips, benchmark CPU latency
    if ckpt_out.exists():
        ck = torch.load(ckpt_out, map_location=device, weights_only=False)
        policy.load_state_dict(ck["state_dict"])
    policy.eval()
    final_ev, neural_rgb = evaluate_placement_policy(test_npz, device, neural_greedy, capture_rgb_indices=vis_ids, zero_blueprint=args.zero_blueprint)
    for ci in vis_ids:
        if ci in neural_rgb and ci in rand_rgb and ci in greedy_rgb and ci in human_rgb:
            save_comparison_strip(
                [("Random", rand_rgb[ci]), ("Greedy", greedy_rgb[ci]), ("Human", human_rgb[ci]), ("Neural", neural_rgb[ci])],
                run_dir / f"compare_patch_{ci:03d}.png",
            )

    onnx_bytes = export_placement_onnx(policy, onnx_out)
    lat = benchmark_onnx_cpu(onnx_out)
    report = {
        "run_name": args.run_name,
        "params": n_params,
        "onnx_path": str(onnx_out),
        "onnx_mb": round(onnx_bytes / (1024.0 * 1024.0), 3),
        "onnx_cpu_latency_1thread": lat,
        "wall_sec": round(time.time() - t0, 1),
        "config": vars(args),
        "baselines": {
            "random": rand_ev,
            "greedy_find_spot": greedy_ev,
            "human_heuristic": human_ev,
        },
        "best_neural": final_ev,
        "history": history,
    }
    rep_path = run_dir / "placement_exp_report.json"
    rep_path.write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
    print(f"[Done] ONNX={onnx_out.name} ({report['onnx_mb']} MB) CPU={lat} -> {rep_path}", flush=True)


if __name__ == "__main__":
    main()
