"""Two-stage sequential GPU training pipeline for `v9` Unified Fused Macro + Placement Policy.

Runs strictly ONE CUDA PPO trainer at a time (zero Windows WDDM TDR risk!):
  - Stage A (`v9` Macro PPO):
      Warm-starts from `v8` `tab_teammate_vanilla.pt` on `191` real maps (`real_train_graphs.npz`)
      with `wave_fullmatch_prob=0.50` anti-forgetting mix, `pure_outcome_rewards=True`,
      calibrated stage gates + per-stage LR warm-refresh, `def_tech` fortify tier cap, and
      `0-sawmill + E<4 + W<20` soft-lock penalty. Evaluates apples-to-apples vs `v8` on `48`
      held-out unseen real maps.
  - Stage B (Joint Macro-Conditioned Placement Continuation & Single-ONNX Fusion):
      Freezes the trained `v9` macro policy, harvests genuine `v9` strategic context vectors
      `ctx [128]` grouped by `(theme_id, progress_bin)` from train & held-out test real maps,
      warm-starts `SpatialPlacementUNet` from `exp_placement_v1/best_placement.pt` with a
      zero-initialized `macro_ctx_proj` residual bridge, continues Masked PPO (`+200` updates
      with 70% live `v9` `ctx` / 30% zero dropout), compares vs `exp_placement_v1` & 3 baselines
      on all `203` held-out real-map patches, and exports ONE unified single-entry ONNX model:
      `ai_trainer/models/tab_teammate_fused_v9.onnx`.
"""

from __future__ import annotations

import argparse
import copy
import gc
import json
from pathlib import Path
import shutil
import sys
import time
from typing import Any, Dict, List, Tuple
import numpy as np
import onnxruntime as ort
import torch
from torch.distributions import Categorical
import torch.nn.functional as F

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from scripts.train_and_benchmark_full import benchmark_onnx_runtime_cpu
from scripts.train_placement_experiment import _fmt_eval, evaluate_placement_policy, save_comparison_strip
from scripts.train_v3_coop import evaluate_v3_coop_and_solo_suite
from tab_ai_prep.coop_teammate_pool import PersonaTeammatePool
from tab_ai_prep.model_gat import (
    FusedMacroPlacementPolicy,
    VanillaCoopGraphPolicy,
    count_parameters,
    export_fused_policy_to_onnx,
    export_policy_to_onnx,
    load_macro_weights_compat,
)
from tab_ai_prep.placement_dataset import PATCH_SIZE
from tab_ai_prep.placement_policy import (
    SpatialPlacementUNet,
    export_placement_onnx,
    greedy_placement_action,
    load_placement_weights_compat,
)
from tab_ai_prep.placement_sandbox import (
    B_BANK,
    B_FARM,
    B_HOUSE,
    B_MARKET,
    B_TESLA,
    B_WALL,
    B_WAREHOUSE,
    COND_DIM,
    COND_MACRO_END,
    COND_MACRO_START,
    GRID_CHANNELS,
    NUM_ECON_TYPES,
    BatchPlacementSandbox,
    greedy_find_build_spot_actions,
    human_heuristic_actions,
    oracle_expert_actions,
    random_legal_actions,
)
from tab_ai_prep.surrogate_env import (
    CHOKE_FEAT_DIM,
    GLOBAL_FEAT_DIM,
    MAP_GRID_CHANNELS,
    MAP_GRID_RES,
    NUM_MACRO_ACTIONS,
    NUM_POINTER_TARGETS,
    REGION_FEAT_DIM,
    BatchVanillaCoopEnv,
)
from tab_ai_prep.topology_preprocess import MAX_CHOKEPOINTS, MAX_REGIONS
from tab_ai_prep.train_pipeline import TrainConfig, evaluate_policy, run_training_pipeline

NUM_THEMES = 6
NUM_PROG_BINS = 10
NUM_CTX_BUCKETS = NUM_THEMES * NUM_PROG_BINS


@torch.no_grad()
def harvest_macro_ctx_bank(
    macro: VanillaCoopGraphPolicy,
    graphs_npz: Path,
    runs_dir: Path,
    device: torch.device,
    batch_size: int = 256,
    rollout_steps: int = 180,
    stride: int = 4,
    cap_per_bucket: int = 256,
    seed: int = 2026901,
) -> torch.Tensor:
    """Collects genuine strategic `ctx [128]` vectors from `macro` grouped by `(theme_id, progress_bin)`.

    Returns a dense `[NUM_CTX_BUCKETS, cap_per_bucket, 128]` float32 tensor (empty slots filled from
    the same progress bin or global pool mean so indexing is always branchless and fast on GPU).
    """
    macro.eval()
    fcp_pool = PersonaTeammatePool.from_runs_dir(runs_dir, device=device)
    fcp_pool.sync_selfplay_weights(macro)
    env = BatchVanillaCoopEnv(
        graphs_npz,
        batch_size=batch_size,
        device=device,
        decision_interval_hours=4,
        strictness_level=1.0,
        coop_interference=True,
        encroachment_scale=1.0,
        all_bases_lost_rule=True,
        teammate_pool=fcp_pool,
        seed=seed,
    )
    env.set_curriculum_difficulty(0.85, strictness=1.0)
    obs = env.reset()
    use_bf16 = (device.type == "cuda") and torch.cuda.is_bf16_supported()

    buckets: List[List[torch.Tensor]] = [[] for _ in range(NUM_CTX_BUCKETS)]
    bucket_counts = [0] * NUM_CTX_BUCKETS
    all_samples: List[torch.Tensor] = []

    for step in range(rollout_steps):
        with torch.amp.autocast(device_type=device.type, dtype=torch.bfloat16, enabled=use_bf16):
            a_log, t_log, _val, ctx = macro.forward_with_ctx(
                obs.global_feat, obs.region_feat, obs.choke_feat, obs.choke_edges, obs.action_mask, obs.target_mask, obs.map_grid
            )
        ctx_f = ctx.float()
        if step % stride == 0:
            themes = (env.c_meta[env.map_idx, 0].long() - 1).clamp(0, NUM_THEMES - 1)
            prog = (env.hour.float() / env.max_hours.float().clamp(min=1.0)).clamp(0.0, 0.999)
            pbin = (prog * NUM_PROG_BINS).long().clamp(0, NUM_PROG_BINS - 1)
            bids = themes * NUM_PROG_BINS + pbin
            for b_i in torch.unique(bids).tolist():
                if bucket_counts[b_i] >= cap_per_bucket:
                    continue
                sel = ctx_f[bids == b_i].cpu()
                take = min(int(sel.shape[0]), cap_per_bucket - bucket_counts[b_i])
                buckets[b_i].append(sel[:take])
                bucket_counts[b_i] += take
                all_samples.append(sel[: min(take, 16)])

        a_id = a_log.float().argmax(dim=-1)
        b_idx = torch.arange(batch_size, device=device)
        t_id = t_log.float()[b_idx, a_id].argmax(dim=-1)
        obs, _r, done, _info = env.step(a_id, t_id)
        if done.any():
            obs = env.reset(env_mask=done)

    global_pool = torch.cat(all_samples, dim=0) if all_samples else torch.zeros((1, 128), dtype=torch.float32)
    bank = torch.empty((NUM_CTX_BUCKETS, cap_per_bucket, 128), dtype=torch.float32)
    filled = 0
    for b_i in range(NUM_CTX_BUCKETS):
        if buckets[b_i]:
            cat_b = torch.cat(buckets[b_i], dim=0)
            filled += 1
        else:
            cat_b = global_pool
        rep = (cap_per_bucket + cat_b.shape[0] - 1) // cat_b.shape[0]
        bank[b_i] = cat_b.repeat(rep, 1)[:cap_per_bucket]

    del env, fcp_pool
    print(f"[CtxBank] Harvested {sum(bucket_counts):,} ctx vectors across {filled}/{NUM_CTX_BUCKETS} (theme,prog) buckets from {graphs_npz.name}", flush=True)
    return bank.to(device)


def sample_ctx_for_env(
    bank: torch.Tensor,
    env: BatchPlacementSandbox,
    deterministic: bool = False,
    dropout_prob: float = 0.0,
) -> torch.Tensor:
    """Samples `[B, 128]` macro `ctx` vectors matching each arena's `(theme_id, progress_bin)`."""
    B = env.B
    cap = bank.shape[1]
    th = (env.cur_theme_id - 1).clamp(0, NUM_THEMES - 1)
    prog = (env.step_idx.float() / env.seq_len.float().clamp(min=1.0)).clamp(0.0, 0.999)
    pbin = (prog * NUM_PROG_BINS).long().clamp(0, NUM_PROG_BINS - 1)
    bid = th * NUM_PROG_BINS + pbin
    if deterministic:
        slot = (torch.arange(B, device=bank.device) * 17 + env.step_idx * 7) % cap
    else:
        slot = torch.randint(0, cap, (B,), device=bank.device)
    ctx = bank[bid, slot]
    if dropout_prob > 0.0 and not deterministic:
        keep = (torch.rand((B, 1), device=bank.device) >= dropout_prob).float()
        ctx = ctx * keep
    return ctx


def benchmark_fused_onnx_cpu(onnx_path: Path) -> Dict[str, Dict[str, float]]:
    so = ort.SessionOptions()
    so.intra_op_num_threads = 1
    so.inter_op_num_threads = 1
    sess = ort.InferenceSession(str(onnx_path), sess_options=so, providers=["CPUExecutionProvider"])
    in_names = {inp.name for inp in sess.get_inputs()}
    m_feed = {
        "global_feat": np.zeros((1, GLOBAL_FEAT_DIM), dtype=np.float32),
        "region_feat": np.ones((1, MAX_REGIONS, REGION_FEAT_DIM), dtype=np.float32),
        "choke_feat": np.ones((1, MAX_CHOKEPOINTS, CHOKE_FEAT_DIM), dtype=np.float32),
        "choke_edges": np.zeros((1, MAX_CHOKEPOINTS, 2), dtype=np.int64),
        "action_mask": np.ones((1, NUM_MACRO_ACTIONS), dtype=bool),
        "target_mask": np.ones((1, NUM_MACRO_ACTIONS, NUM_POINTER_TARGETS), dtype=bool),
    }
    if "map_grid" in in_names:
        m_feed["map_grid"] = np.zeros((1, MAP_GRID_CHANNELS, MAP_GRID_RES, MAP_GRID_RES), dtype=np.float32)
    full_feed = dict(
        m_feed,
        local_grid=np.zeros((1, GRID_CHANNELS, PATCH_SIZE, PATCH_SIZE), dtype=np.float32),
        cond_vec=np.zeros((1, COND_DIM), dtype=np.float32),
        legal_mask=np.ones((1, PATCH_SIZE, PATCH_SIZE), dtype=bool),
    )
    out: Dict[str, Dict[str, float]] = {}
    for label, outs, feed in (
        ("macro_only_B1", ["action_logits", "target_logits", "state_value"], full_feed),
        ("fused_place_B1", ["placement_logits"], full_feed),
        ("fused_all_B1", None, full_feed),
    ):
        for _ in range(10):
            sess.run(outs, feed)
        ts = []
        for _ in range(80):
            t0 = time.perf_counter()
            sess.run(outs, feed)
            ts.append((time.perf_counter() - t0) * 1000.0)
        out[label] = {"mean_ms": round(float(np.mean(ts)), 3), "p95_ms": round(float(np.percentile(ts, 95)), 3)}
    return out


def run_stage_b_fusion(
    macro: VanillaCoopGraphPolicy,
    init_place_pt: Path,
    train_patches_npz: Path,
    test_patches_npz: Path,
    train_graphs_npz: Path,
    test_graphs_npz: Path,
    runs_dir: Path,
    run_dir: Path,
    models_dir: Path,
    device: torch.device,
    updates: int = 200,
    batch_size: int = 128,
    horizon: int = 96,
    lr: float = 1.6e-4,
    ent_coef_start: float = 0.014,
    eval_every: int = 25,
    ctx_dropout: float = 0.30,
    fused_tag: str = "v9",
    update_alias: bool = True,
    reset_defense_head: bool = False,
    bp_aug_start: int = 60,
    place_critic_warmup: int = 6,
    place_bc_epochs: int = 0,
    place_bc_lr: float = 1.0e-3,
    place_bc_econ_only: bool = False,
    place_kl_coef: float = 0.0,
    bp_shaping_end: float = 0.0,
    place_cc_prob: float = 0.0,
    zero_blueprint: bool = False,
    enable_skip_action: bool = False,
) -> Dict[str, Any]:
    run_dir.mkdir(parents=True, exist_ok=True)
    use_amp = (device.type == "cuda")
    # Hardware BF16 requires Ampere/Ada/Hopper (SM >= 8.0); T4 (SM 7.5) software-emulates BF16 so use FP16 TensorCores!
    amp_dtype = torch.bfloat16 if (use_amp and torch.cuda.get_device_capability(device)[0] >= 8 and torch.cuda.is_bf16_supported()) else torch.float16
    use_fp16_scaler = use_amp and (amp_dtype == torch.float16)
    scaler = torch.amp.GradScaler("cuda", enabled=use_fp16_scaler)
    if use_amp:
        print(f"[StageB] CUDA AMP enabled: dtype={amp_dtype} (GradScaler={use_fp16_scaler})", flush=True)

    for p in macro.parameters():
        p.requires_grad_(False)
    macro.eval()

    ck_init = torch.load(init_place_pt, map_location=device, weights_only=False) if init_place_pt.exists() else None
    ck_sd = ck_init["state_dict"] if isinstance(ck_init, dict) and "state_dict" in ck_init else ck_init
    has_skip_ckpt = isinstance(ck_sd, dict) and any(k.startswith("skip_econ_head.") for k in ck_sd.keys())
    use_skip = bool(enable_skip_action or has_skip_ckpt)
    place = SpatialPlacementUNet(enable_skip_action=use_skip).to(device)
    if ck_sd is not None:
        expanded = load_placement_weights_compat(place, ck_sd)
        print(f"[StageB] Loaded pretrained placement weights from {init_place_pt} (enable_skip_action={use_skip})", flush=True)
        if expanded:
            print(f"[StageB] Zero-expanded new placement heads/channels: {expanded}", flush=True)
            fresh_v = SpatialPlacementUNet(enable_skip_action=use_skip).to(device)
            place.value_head.load_state_dict(fresh_v.value_head.state_dict())
            print("[StageB] Reset value_head for new horizon/reward scale", flush=True)
        if reset_defense_head:
            fresh = SpatialPlacementUNet(enable_skip_action=use_skip).to(device)
            place.defense_head.load_state_dict(fresh.defense_head.state_dict())
            place.value_head.load_state_dict(fresh.value_head.state_dict())
            print("[StageB] Reset defense_head & value_head from scratch (kept econ backbone)", flush=True)
    fused = FusedMacroPlacementPolicy(macro=macro, placement=place, zero_init_bridge=True).to(device)
    n_place_params = count_parameters(place)
    n_total_params = sum(p.numel() for p in fused.parameters())
    print(f"[StageB] Fused total params={n_total_params:,} (trainable placement+bridge={n_place_params:,})", flush=True)

    if updates <= 0:
        fused_onnx = models_dir / f"tab_teammate_fused_{fused_tag}.onnx"
        fused_alias = models_dir / "tab_teammate_fused.onnx"
        fused.eval()
        fused_bytes = export_fused_policy_to_onnx(fused, fused_onnx)
        if update_alias:
            shutil.copy2(fused_onnx, fused_alias)
        torch.save({"macro_state_dict": macro.state_dict(), "placement_state_dict": place.state_dict()}, run_dir / f"tab_teammate_fused_{fused_tag}.pt")
        lat = benchmark_fused_onnx_cpu(fused_onnx)
        print(f"[StageB FastExport] updates=0 -> {fused_onnx.name} ({fused_bytes/1048576:.3f} MB, zero_init_bridge=True) CPU={lat}", flush=True)
        return {"total_params": n_total_params, "fused_onnx": str(fused_onnx), "fused_onnx_mb": round(fused_bytes/1048576, 3), "fused_onnx_cpu_latency_1thread": lat, "fast_export_only": True}

    train_bank = harvest_macro_ctx_bank(macro, train_graphs_npz, runs_dir, device, batch_size=256, rollout_steps=460, stride=8, seed=2026901)
    val_bank = harvest_macro_ctx_bank(macro, test_graphs_npz, runs_dir, device, batch_size=128, rollout_steps=460, stride=8, seed=2026902)

    n_test_p = int(np.load(test_patches_npz)["terrain"].shape[0])
    vis_ids = tuple(i for i in (0, 1, 24, 88, 150) if i < n_test_p)
    rand_ev, rand_rgb = evaluate_placement_policy(test_patches_npz, str(device), lambda e, g, c, m: random_legal_actions(e, m), capture_rgb_indices=vis_ids, zero_blueprint=zero_blueprint)
    greedy_ev, greedy_rgb = evaluate_placement_policy(test_patches_npz, str(device), lambda e, g, c, m: greedy_find_build_spot_actions(e, g, m), capture_rgb_indices=vis_ids, zero_blueprint=zero_blueprint)
    human_ev, human_rgb = evaluate_placement_policy(test_patches_npz, str(device), lambda e, g, c, m: human_heuristic_actions(e, g, m), capture_rgb_indices=vis_ids, zero_blueprint=zero_blueprint)
    oracle_ev, oracle_rgb = evaluate_placement_policy(test_patches_npz, str(device), lambda e, g, c, m: oracle_expert_actions(e, g, m), capture_rgb_indices=vis_ids, zero_blueprint=zero_blueprint)
    print(_fmt_eval("Random Legal", rand_ev), flush=True)
    print(_fmt_eval("Greedy FindSpot", greedy_ev), flush=True)
    print(_fmt_eval("Human Heuristic", human_ev), flush=True)
    print(
        _fmt_eval("Oracle Expert", oracle_ev)
        + f" bp={oracle_ev.get('bp_house_pct',0):.1f}/{oracle_ev.get('bp_brick_pct',0):.1f}/{oracle_ev.get('bp_core_pct',0):.1f}%",
        flush=True,
    )

    def fused_greedy(e: BatchPlacementSandbox, g: torch.Tensor, c: torch.Tensor, m: torch.Tensor) -> torch.Tensor:
        ctx = sample_ctx_for_env(val_bank, e, deterministic=True, dropout_prob=0.0)
        with torch.amp.autocast("cuda", dtype=amp_dtype, enabled=use_amp):
            lg, _ = fused.place_with_ctx(g, c, m, ctx)
        return greedy_placement_action(lg)

    fused.eval()
    init_ev, _ = evaluate_placement_policy(test_patches_npz, str(device), fused_greedy, zero_blueprint=zero_blueprint)
    print(
        _fmt_eval("Init v1+Bridge0", init_ev)
        + f" bp={init_ev.get('bp_house_pct',0):.1f}/{init_ev.get('bp_brick_pct',0):.1f}/{init_ev.get('bp_core_pct',0):.1f}%",
        flush=True,
    )

    # Optional online Oracle-BC warm-start: rolls out fresh D4-augmented `OracleExpert` episodes each epoch
    # (low peak VRAM ~2.2 GB, zero overfitting) to lock flush 2xN double-row strips & exact M/B/W bullseyes!
    if place_bc_epochs > 0:
        bc_env = BatchPlacementSandbox(
            train_patches_npz,
            batch_size=128,
            device=str(device),
            seed=20261288,
            augment_d4=True,
            fog_progressive=True,
            ally_interference_prob=0.20,
            include_defense=True,
            blueprint_aug=False,
        )
        bc_opt = torch.optim.AdamW(place.parameters(), lr=place_bc_lr, eps=1e-5, weight_decay=1e-4)
        bc_chunks = 2  # 2 x 128 x 128 = 32,768 fresh transitions per epoch
        t_bc = time.time()
        core_cats = (B_MARKET, B_BANK, B_WAREHOUSE)
        key_cats = (B_MARKET, B_BANK, B_WAREHOUSE, B_FARM, B_TESLA) if place_bc_econ_only else (B_MARKET, B_BANK, B_WAREHOUSE, B_FARM, B_WALL, B_TESLA)
        for ep in range(1, place_bc_epochs + 1):
            frac_bc = 1.0 - (ep - 1) / max(1, place_bc_epochs)
            for pg in bc_opt.param_groups:
                pg["lr"] = place_bc_lr * (0.20 + 0.80 * frac_bc)
            tot_loss, tot_acc, tot_ok, tot_key_acc, tot_n, tot_kn = 0.0, 0.0, 0.0, 0.0, 0.0, 0.0
            for _ck in range(bc_chunks):
                g_e, c_e, m_e = bc_env.reset()
                H_bc = 128
                bg = torch.empty((H_bc, 128, GRID_CHANNELS, PATCH_SIZE, PATCH_SIZE), dtype=torch.float16, device=device)
                bc = torch.empty((H_bc, 128, COND_DIM), dtype=torch.float32, device=device)
                bm = torch.empty((H_bc, 128, PATCH_SIZE, PATCH_SIZE), dtype=torch.bool, device=device)
                bctx = torch.empty((H_bc, 128, 128), dtype=torch.float32, device=device)
                ba = torch.empty((H_bc, 128), dtype=torch.long, device=device)
                bw = torch.empty((H_bc, 128), dtype=torch.float32, device=device)
                bk = torch.empty((H_bc, 128), dtype=torch.bool, device=device)
                with torch.no_grad():
                    for t_i in range(H_bc):
                        ctx_i = sample_ctx_for_env(train_bank, bc_env, deterministic=False, dropout_prob=ctx_dropout)
                        act_i = oracle_expert_actions(bc_env, g_e, m_e)
                        bg[t_i] = g_e.half()
                        bc[t_i] = c_e
                        bm[t_i] = m_e
                        bctx[t_i] = ctx_i
                        ba[t_i] = act_i
                        has_ok = m_e.view(128, -1).any(dim=1)
                        if place_bc_econ_only:
                            has_ok = has_ok & (bc_env.cur_type < NUM_ECON_TYPES)
                        is_core = torch.zeros(128, dtype=torch.bool, device=device)
                        for cc in core_cats:
                            is_core |= (bc_env.cur_type == cc)
                        is_k = torch.zeros(128, dtype=torch.bool, device=device)
                        for kc in key_cats:
                            is_k |= (bc_env.cur_type == kc)
                        bk[t_i] = is_k & has_ok
                        cat_w = torch.where(is_core, 4.0, torch.where(is_k, 2.5 if place_bc_econ_only else 3.0, 1.0))
                        bw[t_i] = torch.where(has_ok, cat_w, torch.zeros(128, device=device))
                        (g_e, c_e, m_e), _, _, _ = bc_env.step(act_i)
                N_bc = H_bc * 128
                fg_b = bg.reshape(N_bc, GRID_CHANNELS, PATCH_SIZE, PATCH_SIZE)
                fc_b = bc.reshape(N_bc, COND_DIM)
                fm_b = bm.reshape(N_bc, PATCH_SIZE, PATCH_SIZE)
                fctx_b = bctx.reshape(N_bc, 128)
                fa_b = ba.reshape(N_bc)
                fw_b = bw.reshape(N_bc)
                fk_b = bk.reshape(N_bc)
                place.train()
                perm = torch.randperm(N_bc, device=device)
                for s0 in range(0, N_bc, 512):
                    mb = perm[s0 : s0 + 512]
                    with torch.amp.autocast("cuda", dtype=amp_dtype, enabled=use_amp):
                        lg_b, _ = fused.place_with_ctx(fg_b[mb].float(), fc_b[mb], fm_b[mb], fctx_b[mb])
                    ce = F.cross_entropy(lg_b.float(), fa_b[mb], reduction="none")
                    w_m = fw_b[mb]
                    loss_b = (ce * w_m).sum() / w_m.sum().clamp(min=1.0)
                    bc_opt.zero_grad(set_to_none=True)
                    if use_fp16_scaler:
                        scaler.scale(loss_b).backward()
                        scaler.unscale_(bc_opt)
                        torch.nn.utils.clip_grad_norm_(place.parameters(), 1.0)
                        scaler.step(bc_opt)
                        scaler.update()
                    else:
                        loss_b.backward()
                        torch.nn.utils.clip_grad_norm_(place.parameters(), 1.0)
                        bc_opt.step()
                    with torch.no_grad():
                        pred = lg_b.float().argmax(dim=-1)
                        ok_m = w_m > 0.5
                        tot_loss += float((ce * w_m).sum().item())
                        tot_n += float(w_m.sum().item())
                        tot_acc += float(((pred == fa_b[mb]) & ok_m).sum().item())
                        tot_ok += float(ok_m.sum().item())
                        km = fk_b[mb]
                        tot_key_acc += float(((pred == fa_b[mb]) & km).sum().item())
                        tot_kn += float(km.sum().item())
                del bg, bc, bm, bctx, ba, bw, bk, fg_b, fc_b, fm_b, fctx_b, fa_b, fw_b, fk_b
            if ep == 1 or ep % 3 == 0 or ep == place_bc_epochs:
                print(
                    f"[OracleBC {ep:2d}/{place_bc_epochs}] loss={tot_loss/max(1.0,tot_n):.4f} "
                    f"acc={100.0*tot_acc/max(1.0, tot_ok):.1f}% "
                    f"key_acc={100.0*tot_key_acc/max(1.0,tot_kn):.1f}% ({time.time()-t_bc:.1f}s)",
                    flush=True,
                )
        del bc_env, bc_opt
        # Reset value_head cleanly before PPO after BC shifts the policy distribution
        fresh_v_bc = SpatialPlacementUNet().to(device)
        place.value_head.load_state_dict(fresh_v_bc.value_head.state_dict())
        place.eval()
        init_ev, bc_rgb = evaluate_placement_policy(test_patches_npz, str(device), fused_greedy, capture_rgb_indices=vis_ids[:2])
        for ci in vis_ids[:2]:
            if ci in bc_rgb and ci in oracle_rgb:
                save_comparison_strip([("Oracle", oracle_rgb[ci]), ("PostBC", bc_rgb[ci])], run_dir / f"preview_postbc_p{ci:03d}.png")
        print(
            _fmt_eval("Post Oracle-BC", init_ev)
            + f" bp={init_ev.get('bp_house_pct',0):.1f}/{init_ev.get('bp_brick_pct',0):.1f}/{init_ev.get('bp_core_pct',0):.1f}%",
            flush=True,
        )

    best_ret = init_ev["mean_return"]
    best_ev = dict(init_ev)
    best_ckpt = run_dir / "best_placement_fused.pt"
    torch.save({"state_dict": place.state_dict(), "update": 0, "eval": init_ev}, best_ckpt)

    env = BatchPlacementSandbox(
        train_patches_npz,
        batch_size=batch_size,
        device=str(device),
        seed=20261299,
        augment_d4=True,
        fog_progressive=True,
        ally_interference_prob=0.25,
        include_defense=True,
        blueprint_aug=(bp_aug_start <= 0 and not zero_blueprint),
        cc_patch_prob=float(place_cc_prob),
        zero_blueprint=bool(zero_blueprint),
    )
    optimizer = torch.optim.AdamW(place.parameters(), lr=lr, eps=1e-5, weight_decay=1e-4)
    # Optional frozen reference policy for masked forward-KL anchoring on econ blueprint categories
    # (keeps 2xN strips & M/B/W bullseyes crisp while leaving B_WALL / B_TOWER / B_TESLA free for PPO!)
    ref_place = None
    if place_kl_coef > 0.0:
        ref_place = copy.deepcopy(place).to(device).eval()
        for rp in ref_place.parameters():
            rp.requires_grad_(False)

    H, B = horizon, batch_size
    buf_g = torch.empty((H, B, GRID_CHANNELS, PATCH_SIZE, PATCH_SIZE), dtype=torch.float16, device=device)
    buf_c = torch.empty((H, B, COND_DIM), dtype=torch.float32, device=device)
    buf_m = torch.empty((H, B, PATCH_SIZE, PATCH_SIZE), dtype=torch.bool, device=device)
    buf_ctx = torch.empty((H, B, 128), dtype=torch.float32, device=device)
    buf_act = torch.empty((H, B), dtype=torch.long, device=device)
    buf_lp = torch.empty((H, B), dtype=torch.float32, device=device)
    buf_val = torch.empty((H, B), dtype=torch.float32, device=device)
    buf_rew = torch.empty((H, B), dtype=torch.float32, device=device)
    buf_done = torch.empty((H, B), dtype=torch.float32, device=device)
    buf_ok = torch.empty((H, B), dtype=torch.float32, device=device)

    grid, cond, legal = env.reset()
    t0 = time.time()
    history: List[Dict[str, Any]] = []
    gamma, gae_lambda = 0.995, 0.97
    mb_size = 512

    for upd in range(1, updates + 1):
        if bp_aug_start > 0 and upd == bp_aug_start + 1:
            env.blueprint_aug = True
            print(f"[StageB] Enabled blueprint robustness aug (jitter/mask/drop) at upd {upd}", flush=True)
        # Keep actor backbone frozen during critic-only warmup so fresh value_head never perturbs pretrained v11_place2
        if place_critic_warmup > 0 and upd in (1, place_critic_warmup + 1):
            train_actor = upd > place_critic_warmup
            for pname, p in place.named_parameters():
                p.requires_grad_(True if pname.startswith("value_head") else train_actor)
        frac = 1.0 - (upd - 1) / max(1, updates)
        cur_lr = lr * (0.18 + 0.82 * 0.5 * (1.0 + np.cos(np.pi * (1.0 - frac))))
        for pg in optimizer.param_groups:
            pg["lr"] = cur_lr
        ent_coef = ent_coef_start * (0.30 + 0.70 * frac)
        if bp_shaping_end <= 0.0:
            env.bp_shaping_scale = 0.0
        elif bp_shaping_end != 1.0:
            env.bp_shaping_scale = float(bp_shaping_end + (1.0 - bp_shaping_end) * frac)
        kl_coef = float(place_kl_coef) * (0.15 + 0.85 * frac) if ref_place is not None else 0.0

        place.eval()
        with torch.no_grad():
            for t in range(H):
                ctx_t = sample_ctx_for_env(train_bank, env, deterministic=False, dropout_prob=ctx_dropout)
                buf_g[t] = grid.half()
                buf_c[t] = cond
                buf_m[t] = legal
                buf_ctx[t] = ctx_t
                buf_ok[t] = legal.view(B, -1).any(dim=1).float()

                with torch.amp.autocast("cuda", dtype=amp_dtype, enabled=use_amp):
                    logits, vals = fused.place_with_ctx(grid, cond, legal, ctx_t)
                dist = Categorical(logits=logits.float())
                act = dist.sample()
                buf_act[t] = act
                buf_lp[t] = dist.log_prob(act)
                buf_val[t] = vals.float()

                (grid, cond, legal), rew, done, _info = env.step(act)
                buf_rew[t] = rew
                buf_done[t] = done.float()

            ctx_end = sample_ctx_for_env(train_bank, env, deterministic=False, dropout_prob=ctx_dropout)
            with torch.amp.autocast("cuda", dtype=amp_dtype, enabled=use_amp):
                _, next_val = fused.place_with_ctx(grid, cond, legal, ctx_end)
            next_val = next_val.float()

        adv = torch.zeros_like(buf_rew)
        last_gae = torch.zeros(B, dtype=torch.float32, device=device)
        for t in reversed(range(H)):
            nt = 1.0 - buf_done[t]
            nv = next_val if t == H - 1 else buf_val[t + 1]
            delta = buf_rew[t] + gamma * nv * nt - buf_val[t]
            last_gae = delta + gamma * gae_lambda * nt * last_gae
            adv[t] = last_gae
        ret = adv + buf_val

        N = H * B
        fg = buf_g.reshape(N, GRID_CHANNELS, PATCH_SIZE, PATCH_SIZE)
        fc = buf_c.reshape(N, COND_DIM)
        fm = buf_m.reshape(N, PATCH_SIZE, PATCH_SIZE)
        fctx = buf_ctx.reshape(N, 128)
        fa = buf_act.reshape(N)
        flp = buf_lp.reshape(N)
        fok = buf_ok.reshape(N)
        fadv = adv.reshape(N)
        fret = ret.reshape(N)

        ok_cnt = fok.sum().clamp(min=1.0)
        am = (fadv * fok).sum() / ok_cnt
        astd = (((fadv - am) ** 2 * fok).sum() / ok_cnt).sqrt().clamp(min=1e-6)
        fadv = (fadv - am) / astd

        place.train()
        for _ep in range(3):
            perm = torch.randperm(N, device=device)
            for s0 in range(0, N, mb_size):
                mb = perm[s0 : s0 + mb_size]
                with torch.amp.autocast("cuda", dtype=amp_dtype, enabled=use_amp):
                    logits, vals = fused.place_with_ctx(fg[mb].float(), fc[mb], fm[mb], fctx[mb])
                logits_f = logits.float()
                logp_all = F.log_softmax(logits_f, dim=-1)
                new_lp = logp_all.gather(1, fa[mb].unsqueeze(1)).squeeze(1)
                p_all = logp_all.exp()
                m_flat = fm[mb].reshape(-1, PATCH_SIZE * PATCH_SIZE)
                if logits_f.shape[-1] == PATCH_SIZE * PATCH_SIZE + 1:
                    m_flat = torch.cat([m_flat, torch.ones((m_flat.shape[0], 1), dtype=torch.bool, device=device)], dim=-1)
                ent = -(p_all * torch.where(m_flat, logp_all, torch.zeros_like(logp_all))).sum(dim=-1)

                w_ok = fok[mb]
                w_sum = w_ok.sum().clamp(min=1.0)
                ratio = torch.exp((new_lp - flp[mb]).clamp(-5.0, 5.0))
                pg_loss = -(torch.minimum(ratio * fadv[mb], ratio.clamp(0.8, 1.2) * fadv[mb]) * w_ok).sum() / w_sum
                v_loss = 0.5 * ((vals.float() - fret[mb]) ** 2).mean()
                ent_loss = -(ent * w_ok).sum() / w_sum

                if upd <= place_critic_warmup:
                    loss = 0.45 * v_loss
                else:
                    loss = pg_loss + 0.45 * v_loss + ent_coef * ent_loss
                    if ref_place is not None and kl_coef > 0.0:
                        kl_cat_mask = (
                            fc[mb, B_HOUSE] + fc[mb, B_FARM] + fc[mb, B_MARKET] + fc[mb, B_BANK] + fc[mb, B_WAREHOUSE]
                        ) > 0.5
                        w_kl = w_ok * kl_cat_mask.float()
                        kl_den = w_kl.sum()
                        if float(kl_den.item()) > 0.5:
                            with torch.no_grad(), torch.amp.autocast("cuda", dtype=amp_dtype, enabled=use_amp):
                                ref_h = ref_place.macro_ctx_proj(fctx[mb])
                                ref_c = torch.cat([fc[mb, :COND_MACRO_START], fc[mb, COND_MACRO_START:COND_MACRO_END] + ref_h, fc[mb, COND_MACRO_END:]], dim=-1)
                                ref_lg, _ = ref_place(fg[mb].float(), ref_c, fm[mb])
                            ref_lp_all = F.log_softmax(ref_lg.float(), dim=-1)
                            ref_p_all = ref_lp_all.exp()
                            safe_diff = (ref_lp_all - logp_all).clamp(-30.0, 30.0)
                            kl_vec = torch.where(m_flat, ref_p_all * safe_diff, torch.zeros_like(logp_all)).sum(dim=-1)
                            loss = loss + kl_coef * (kl_vec * w_kl).sum() / kl_den
                optimizer.zero_grad(set_to_none=True)
                if use_fp16_scaler:
                    scaler.scale(loss).backward()
                    scaler.unscale_(optimizer)
                    torch.nn.utils.clip_grad_norm_(place.parameters(), 0.7)
                    scaler.step(optimizer)
                    scaler.update()
                else:
                    loss.backward()
                    torch.nn.utils.clip_grad_norm_(place.parameters(), 0.7)
                    optimizer.step()

        if upd == 1 or upd % eval_every == 0 or upd == updates:
            place.eval()
            ev, prev_rgb = evaluate_placement_policy(
                test_patches_npz, str(device), fused_greedy,
                capture_rgb_indices=vis_ids[:2] if (upd in (40, 80, 120)) else (),
                zero_blueprint=zero_blueprint,
            )
            if upd in (40, 80, 120) and prev_rgb:
                for ci in vis_ids[:2]:
                    if ci in prev_rgb and ci in human_rgb:
                        save_comparison_strip(
                            [("Human", human_rgb[ci]), (f"B2_u{upd}", prev_rgb[ci])],
                            run_dir / f"preview_upd{upd:03d}_p{ci:03d}.png",
                        )
            star = ""
            if ev["mean_return"] > best_ret:
                best_ret = ev["mean_return"]
                best_ev = dict(ev)
                torch.save({"state_dict": place.state_dict(), "update": upd, "eval": ev}, best_ckpt)
                star = "*"
            bnorm = float(place.macro_ctx_proj.weight.detach().norm().item())
            elapsed = time.time() - t0
            print(
                f"[FusedPPO {upd:3d}/{updates}] ret={ev['mean_return']:6.2f}{star:<1} "
                f"pop={ev['sust_pop']:5.1f} h={ev['n_houses']:4.1f} dual={ev['dual_cov_pct']:5.1f}% "
                f"seal={ev.get('dir_seal_pct', 0.0):4.1f}/{ev.get('sealed_pct', 0.0):4.1f}% "
                f"hsurv={ev.get('dir_hsurv_pct', 0.0):4.1f}% "
                f"inf={ev.get('inf_houses', 0.0):4.1f} wt={ev.get('wall_tiles', 0.0):4.1f}(a={ev.get('wall_anchored', 0.0):.1f}) "
                f"farm={ev['mean_farm_food']:4.1f} grass={ev['grass_encr_pct']:4.1f}% "
                f"exp={ev.get('exposure', 0.0):4.2f} stBur={ev.get('stone_burial', 0.0):4.2f} fail={ev['fail_key_pct']:4.1f}% "
                f"tesR={ev.get('tes_mean_r', 0.0):4.2f}({ev.get('tes_lt7_pct', 0.0):3.0f}%<7) "
                f"bp={ev.get('bp_house_pct', 0.0):4.1f}/{ev.get('bp_brick_pct', 0.0):4.1f}/{ev.get('bp_core_pct', 0.0):4.1f}% "
                f"| ||W_ctx||={bnorm:.3f} lr={cur_lr:.1e} {elapsed:.0f}s",
                flush=True,
            )
            history.append({"update": upd, "elapsed_s": round(elapsed, 1), "bridge_norm": round(bnorm, 4), **ev})

    # Reload best placement checkpoint, render strips, export BOTH unified fused ONNX & standalone placement ONNX
    ck_best = torch.load(best_ckpt, map_location=device, weights_only=False)
    place.load_state_dict(ck_best["state_dict"])
    fused.eval()
    final_ev, neural_rgb = evaluate_placement_policy(test_patches_npz, str(device), fused_greedy, capture_rgb_indices=vis_ids, zero_blueprint=zero_blueprint)
    for ci in vis_ids:
        if ci in neural_rgb and ci in rand_rgb and ci in greedy_rgb and ci in human_rgb:
            save_comparison_strip(
                [("Random", rand_rgb[ci]), ("Human", human_rgb[ci]), ("Oracle", oracle_rgb[ci]), ("Fused", neural_rgb[ci])],
                run_dir / f"compare_patch_{ci:03d}.png",
            )

    fused_onnx = models_dir / f"tab_teammate_fused_{fused_tag}.onnx"
    fused_alias = models_dir / "tab_teammate_fused.onnx"
    place_onnx = models_dir / f"tab_exp_placement_{fused_tag}.onnx"
    place_alias = models_dir / "tab_placement.onnx"

    fused_bytes = export_fused_policy_to_onnx(fused, fused_onnx)
    place_bytes = export_placement_onnx(place, place_onnx)
    if update_alias:
        shutil.copy2(fused_onnx, fused_alias)
        shutil.copy2(place_onnx, place_alias)
    torch.save(
        {"macro_state_dict": macro.state_dict(), "placement_state_dict": place.state_dict(), "eval": final_ev},
        run_dir / f"tab_teammate_fused_{fused_tag}.pt",
    )

    lat = benchmark_fused_onnx_cpu(fused_onnx)
    summary = {
        "total_params": n_total_params,
        "trainable_placement_params": n_place_params,
        "fused_onnx": str(fused_onnx),
        "fused_onnx_mb": round(fused_bytes / (1024.0 * 1024.0), 3),
        "place_onnx_mb": round(place_bytes / (1024.0 * 1024.0), 3),
        "fused_onnx_cpu_latency_1thread": lat,
        "bridge_weight_norm": round(float(place.macro_ctx_proj.weight.detach().norm().item()), 4),
        "best_update": int(ck_best["update"]),
        "wall_sec": round(time.time() - t0, 1),
        "baselines": {"random": rand_ev, "greedy": greedy_ev, "human": human_ev, "init_v1_bridge0": init_ev},
        "best_fused": final_ev,
        "history": history,
    }
    print(f"[StageB Done] FusedONNX={fused_onnx.name} ({summary['fused_onnx_mb']} MB) CPU={lat}", flush=True)
    return summary


def main() -> None:
    parser = argparse.ArgumentParser(description="Sequential Stage A (v9 Macro) + Stage B (Fused Placement) pipeline")
    parser.add_argument("--macro-updates", type=int, default=120)
    parser.add_argument("--macro-batch-size", type=int, default=512)
    parser.add_argument("--macro-horizon", type=int, default=96)
    parser.add_argument("--macro-epochs", type=int, default=3)
    parser.add_argument("--macro-minibatch", type=int, default=2048)
    parser.add_argument("--macro-target-kl", type=float, default=0.0, help="Early-stop PPO epochs when mean approx_kl exceeds this threshold (0 = off)")
    parser.add_argument("--macro-lr", type=float, default=4.5e-5)
    parser.add_argument("--global-skip-lr-mul", type=float, default=1.0, help="Dedicated LR multiplier on global_action_skip & global_proj.0 (e.g. 10.0 for newly expanded g[88..89])")
    parser.add_argument("--macro-ent", type=float, default=0.006)
    parser.add_argument("--macro-kl-coef", type=float, default=0.0, help="Masked forward-KL anchor KL(pi_ref||pi_new) vs init macro policy (annealed to 15%%)")
    parser.add_argument("--kl-anchor-after-wakeup", action="store_true", help="Freeze KL reference AFTER upd-0 wakeup and anchor full basin (except a9 Power)")
    parser.add_argument("--kl-uniform", action="store_true", help="Apply uniform symmetric KL across ALL legal actions (zero hand-picked exemptions)")
    parser.add_argument("--wake-collapsed-logits", action="store_true", help="One-time upd-0 on-policy bias wake-up for collapsed late-game tech/clear logits")
    parser.add_argument("--macro-wake-bias", type=str, default="", help="Optional custom upd-0 bias shifts 'act_id:delta,...' (e.g. '12:3.0,24:1.6,13:1.0')")
    parser.add_argument("--freeze-base-macro-actions", action="store_true", help="Freeze GAT/CNN trunk and base actions 0..29 bit-exact while training rows 30..31")
    parser.add_argument("--terrain-adapter-only", action="store_true", help="Freeze Transformer trunk & action_head; train R[32..33], C[18..19], 8x8 spatial bridges & pointer readout")
    parser.add_argument("--macro-action-eps", type=float, default=0.0, help="Deprecated (keep 0.0); retained for CLI compat")
    parser.add_argument("--gamma", type=float, default=0.995, help="PPO discount factor (e.g. 0.998 for Day 80 long horizon)")
    parser.add_argument("--gae-lambda", type=float, default=0.95, help="GAE lambda (e.g. 0.97 with H=160)")
    parser.add_argument("--max-train-diff", type=float, default=1.15, help="Upper cap on Macro curriculum difficulty")
    parser.add_argument("--eval-every", type=int, default=0, help="Explicit periodic eval cadence for Stage A (0 = auto)")
    parser.add_argument("--seed", type=int, default=20261229, help="Random seed for macro PPO training")
    parser.add_argument("--critic-warmup", type=int, default=12)
    parser.add_argument("--critic-warmup-lr", type=float, default=0.0, help="Dedicated value_head LR during critic warmup (0.0 = share macro-lr)")
    parser.add_argument("--no-reset-critic", action="store_true", help="Preserve warm-start checkpoint's value_head weights instead of re-initializing to 0")
    parser.add_argument("--wave-curriculum", action="store_true", help="Enable 3-stage bootstrapped wave curriculum (W2 -> W6 -> Full)")
    parser.add_argument("--wave-start-stage", type=int, default=1)
    parser.add_argument("--wave-fullmatch-prob", type=float, default=-1.0, help="FullMatch mix prob (-1 = auto: remainder in --four-phase-focus, 0.0 in stage1, else 1.0)")
    parser.add_argument("--stage1-econ-focus", action="store_true", help="Lock 100%% Stage 1 (Wave 2) max-economy boom sprint")
    parser.add_argument("--stage12-econ-focus", action="store_true", help="Focused Stage 1-2 (Wave 2 + Wave 6 + full-match anchor) economy + wave-defense + stray-leak training")
    parser.add_argument("--four-phase-focus", action="store_true", help="4-Phase parallel curriculum: D20 Econ / D50 Expand+IronOil / D70 Total Army+Def / D73+ Final Swarm")
    parser.add_argument("--stage1-mix-prob", type=float, default=0.35, help="Stage 1 (W2 / ~D20) arena mix fraction")
    parser.add_argument("--stage2-mix-prob", type=float, default=0.15, help="Stage 2 (D50 Expand) arena mix fraction when --four-phase-focus is enabled")
    parser.add_argument("--stage3-mix-prob", type=float, default=0.20, help="Stage 3 (D70 Army) arena mix fraction when --four-phase-focus is enabled")
    parser.add_argument("--tech-shaping-scale", type=float, default=1.0, help="Annealable [1.0 -> 0.0] mid/late tech-transition shaping inside --stage12-econ-focus")
    parser.add_argument("--shaping-alpha-start", type=float, default=1.0, help="Initial PBRS shaping weight [1.0=full shaping, 0.0=100%% pure official score]")
    parser.add_argument("--shaping-alpha-end", type=float, default=1.0, help="Final PBRS shaping weight after linear anneal across --macro-updates")
    parser.add_argument("--midgame-fork-prob", type=float, default=0.0, help="Fraction [0..0.5] of FullMatch resets forked from snapshot buffer")
    parser.add_argument("--midgame-fork-min-hour", type=int, default=864, help="Min in-game hour for snapshot capture (864=D36, 480=D20)")
    parser.add_argument("--map-group-size", type=int, default=1, help="Per-map parallel group size G (e.g. 4) for intra-seed baseline")
    parser.add_argument("--group-adv-coef", type=float, default=0.0, help="Weight [0..0.6] of per-(map, phase) relative advantage baseline subtraction")
    parser.add_argument("--dual-win-critic-coef", type=float, default=0.0, help="Weight [0..0.6] of auxiliary survival/win critic V_win advantage blend")
    parser.add_argument("--dynamic-trunc-bootstrap", action="store_true", help="Randomize S1/S2/S3 truncation horizons & bootstrap cleanly from unified FullMatch V_FM")
    parser.add_argument("--phase-horizon-jitter", action="store_true", help="Jitter S1/S2/S3 cutoff days (D14..26/D42..56/D62..72) while keeping 4-Phase Asymmetric Critic")
    parser.add_argument("--contrastive-threat-mix", action="store_true", help="Stratify each batch across Standard Pop=1.0, Elevated, DS high-noise & 900% Pop=1.8 regimes")
    parser.add_argument("--wood-tesla-aug-prob", type=float, default=0.0, help="Pure data-sampling balance raising 0-Sawmill needs-Tesla exposure (e.g. 0.35)")
    parser.add_argument("--aux-risk-coef", type=float, default=0.0, help="Training-only BCE loss weight for 12h breach-risk prediction head")
    parser.add_argument("--aux-feas-coef", type=float, default=0.0, help="Training-only BCE loss weight for privileged per-region expansion feasibility head")
    parser.add_argument("--micro-surrogate", type=str, default="", help="Optional MicroCombatSurrogateV2 checkpoint path for empirical Micro v10b perimeter defense")
    parser.add_argument("--solo-only", action="store_true", help="Disable co-op ally interference for clean opening training")
    parser.add_argument("--init-macro-ckpt", type=str, default="", help="Optional macro warm-start checkpoint (defaults to v8)")
    parser.add_argument("--init-place-ckpt", type=str, default="", help="Optional placement warm-start checkpoint (defaults to exp_placement_v1)")
    parser.add_argument("--train-patches", type=str, default="", help="Optional training placement patches .npz")
    parser.add_argument("--test-patches", type=str, default="", help="Optional held-out test placement patches .npz")
    parser.add_argument("--place-updates", type=int, default=180)
    parser.add_argument("--place-horizon", type=int, default=96)
    parser.add_argument("--place-lr", type=float, default=1.6e-4)
    parser.add_argument("--place-ent", type=float, default=0.014)
    parser.add_argument("--place-eval-every", type=int, default=25)
    parser.add_argument("--no-update-alias", action="store_true", help="Do not overwrite tab_teammate_fused.onnx / tab_placement.onnx aliases")
    parser.add_argument("--reset-defense-head", action="store_true", help="When warm-starting placement, reset defense_head & value_head cleanly")
    parser.add_argument("--bp-aug-start", type=int, default=60, help="Enable blueprint jitter/mask/drop augmentation after this Stage B update (0 = immediately)")
    parser.add_argument("--place-critic-warmup", type=int, default=6, help="Critic-only warmup updates when starting Stage B with a freshly reset value_head")
    parser.add_argument("--place-bc-epochs", type=int, default=0, help="Optional online Oracle-BC warm-start epochs before Stage B PPO")
    parser.add_argument("--place-bc-lr", type=float, default=1.0e-3, help="Learning rate for online Oracle-BC warm-start")
    parser.add_argument("--place-bc-econ-only", action="store_true", help="Exclude B_WALL/B_TOWER from Oracle-BC so defense_head is preserved for PPO")
    parser.add_argument("--place-kl-coef", type=float, default=0.0, help="Masked forward-KL anchor weight on econ layout categories vs post-BC reference (annealed to 15%%)")
    parser.add_argument("--bp-shaping-end", type=float, default=0.0, help="Final blueprint shaping scale (default 0.0 = pure outcome, zero Oracle shaping)")
    parser.add_argument("--zero-blueprint", action="store_true", help="Zero out ch23..27 MasterBlueprint channels in Stage B training/eval to match zero-rule live inference")
    parser.add_argument("--enable-skip-action", action="store_true", help="Enable v51 2305th learnable SKIP/ABORT veto action in Stage B placement")
    parser.add_argument("--place-cc-prob", type=float, default=0.0, help="Optional starting-CC patch oversampling probability [0..1] during Stage B PPO training")
    parser.add_argument("--skip-macro", action="store_true", help="Skip Stage A and reuse existing v9 macro checkpoint")
    parser.add_argument("--skip-placement", action="store_true", help="Skip Stage B placement fusion (macro-only phase)")
    parser.add_argument("--run-name", type=str, default="prod_vanilla_v9_fused")
    parser.add_argument("--fused-tag", type=str, default="v9")
    args = parser.parse_args()

    t_all = time.perf_counter()
    runs_dir = ROOT / "runs"
    models_dir = ROOT / "models"
    models_dir.mkdir(parents=True, exist_ok=True)
    train_graphs = ROOT / "data" / "real_train_graphs.npz"
    test_graphs = ROOT / "data" / "real_test_graphs.npz"
    train_patches = Path(args.train_patches) if args.train_patches else (ROOT / "data" / "placement_train_patches.npz")
    test_patches = Path(args.test_patches) if args.test_patches else (ROOT / "data" / "placement_test_patches.npz")

    v8_pt = Path(args.init_macro_ckpt) if args.init_macro_ckpt else (runs_dir / "prod_vanilla_v8_wave_curriculum" / "tab_teammate_vanilla.pt")
    init_place_pt = Path(args.init_place_ckpt) if args.init_place_ckpt else (runs_dir / "exp_placement_v1" / "best_placement.pt")
    macro_dir = runs_dir / args.run_name
    fusion_dir = runs_dir / f"{args.run_name}_stageB"
    macro_pt = (
        Path(args.init_macro_ckpt)
        if (args.skip_macro and args.init_macro_ckpt and not (macro_dir / "tab_teammate_vanilla.pt").exists())
        else (macro_dir / "tab_teammate_vanilla.pt")
    )

    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    stage_a_report: Dict[str, Any] = {}

    # === STAGE A: v9 Macro PPO ===
    econ_focus_st = 3 if args.four_phase_focus else (2 if args.stage12_econ_focus else (1 if args.stage1_econ_focus else 0))
    if args.wave_fullmatch_prob >= 0.0:
        resolved_fm_prob = float(args.wave_fullmatch_prob)
    elif econ_focus_st == 3:
        resolved_fm_prob = max(0.0, 1.0 - float(args.stage1_mix_prob) - float(args.stage2_mix_prob) - float(args.stage3_mix_prob))
    elif econ_focus_st == 1:
        resolved_fm_prob = 0.0
    else:
        resolved_fm_prob = 1.0
    if not args.skip_macro:
        print(f"=== [STAGE A] Starting {args.run_name} Macro PPO ({args.macro_updates} x H={args.macro_horizon}) ===", flush=True)
        cfg = TrainConfig(
            npz_corpus_path=str(train_graphs),
            out_dir=str(macro_dir),
            env_batch_size=int(args.macro_batch_size),
            decision_interval_hours=4,
            synth_rollout_steps=660,
            bc_epochs=6,
            bc_minibatch_size=2048,
            bc_lr=1.2e-3,
            ppo_updates=args.macro_updates,
            ppo_horizon=args.macro_horizon,
            ppo_epochs=int(args.macro_epochs),
            ppo_minibatch_size=int(args.macro_minibatch),
            target_kl=float(args.macro_target_kl),
            ppo_lr=args.macro_lr,
            global_skip_lr_mul=float(args.global_skip_lr_mul),
            gamma=float(args.gamma),
            gae_lambda=float(args.gae_lambda),
            ent_coef=args.macro_ent,
            macro_kl_coef=float(args.macro_kl_coef),
            kl_anchor_after_wakeup=bool(args.kl_anchor_after_wakeup),
            kl_uniform=bool(args.kl_uniform),
            wake_collapsed_logits=bool(args.wake_collapsed_logits),
            macro_wake_bias=str(args.macro_wake_bias),
            freeze_base_macro_actions=bool(args.freeze_base_macro_actions),
            terrain_adapter_only=bool(args.terrain_adapter_only),
            action_eps_start=float(args.macro_action_eps),
            init_checkpoint_path=str(v8_pt),
            reset_critic_on_init=not bool(args.no_reset_critic),
            bc_rewarm_on_init=False,
            critic_warmup_updates=int(args.critic_warmup),
            critic_warmup_lr=float(args.critic_warmup_lr),
            strictness_start=1.00,
            strictness_end=1.00,
            coop_interference=not bool(args.solo_only),
            encroachment_scale=1.05,
            use_fcp_teammate_pool=not bool(args.solo_only),
            fcp_runs_root=str(runs_dir),
            wave_curriculum=bool(args.wave_curriculum) and (econ_focus_st == 0),
            wave_start_stage=int(args.wave_start_stage),
            wave_fullmatch_prob=0.0 if econ_focus_st == 1 else resolved_fm_prob,
            milestone_shaping=True,
            pure_outcome_rewards=(econ_focus_st == 0),
            stage1_econ_focus=(econ_focus_st == 1),
            econ_focus_stage=econ_focus_st,
            stage1_mix_prob=float(args.stage1_mix_prob) if econ_focus_st in (2, 3) else 0.0,
            stage2_mix_prob=float(args.stage2_mix_prob) if econ_focus_st == 3 else 0.0,
            stage3_mix_prob=float(args.stage3_mix_prob) if econ_focus_st == 3 else 0.0,
            tech_shaping_scale=float(args.tech_shaping_scale),
            shaping_alpha_start=float(args.shaping_alpha_start),
            shaping_alpha_end=float(args.shaping_alpha_end),
            max_train_diff=float(args.max_train_diff),
            eval_every_override=int(args.eval_every),
            midgame_fork_prob=float(args.midgame_fork_prob),
            midgame_fork_min_hour=int(args.midgame_fork_min_hour),
            map_group_size=int(args.map_group_size),
            group_adv_coef=float(args.group_adv_coef),
            dual_win_critic_coef=float(args.dual_win_critic_coef),
            dynamic_trunc_bootstrap=bool(args.dynamic_trunc_bootstrap),
            phase_horizon_jitter=bool(args.phase_horizon_jitter),
            contrastive_threat_mix=bool(args.contrastive_threat_mix),
            wood_tesla_aug_prob=float(args.wood_tesla_aug_prob),
            aux_risk_coef=float(args.aux_risk_coef),
            aux_feas_coef=float(args.aux_feas_coef),
            micro_surrogate_path=str(args.micro_surrogate),
            seed=int(args.seed),
        )
        t_a = time.perf_counter()
        train_sum = run_training_pipeline(cfg)
        sec_per_upd = train_sum["elapsed_sec"] / max(1, cfg.ppo_updates)
        print(f"[StageA] Done in {train_sum['elapsed_sec']:.1f}s ({sec_per_upd:.2f}s/upd)", flush=True)

        v9_pol = VanillaCoopGraphPolicy().to(device)
        load_macro_weights_compat(v9_pol, torch.load(macro_pt, map_location=device, weights_only=False))
        v8_pol = VanillaCoopGraphPolicy().to(device)
        v8_ckpt_raw = torch.load(v8_pt, map_location=device, weights_only=False)
        v8_sd_raw = v8_ckpt_raw["state_dict"] if ("state_dict" in v8_ckpt_raw and isinstance(v8_ckpt_raw["state_dict"], dict)) else v8_ckpt_raw
        load_macro_weights_compat(v8_pol, v8_ckpt_raw)
        if "action_head.2.bias" in v8_sd_raw and v8_sd_raw["action_head.2.bias"].shape[0] < NUM_MACRO_ACTIONS:
            with torch.no_grad():
                v8_pol.action_head[2].bias[v8_sd_raw["action_head.2.bias"].shape[0] :] = -1e4

        v9_onnx = models_dir / f"tab_teammate_vanilla_{args.run_name.replace('prod_vanilla_', '')}.onnx"
        prod_onnx = models_dir / "tab_teammate_vanilla.onnx"
        export_policy_to_onnx(v9_pol, v9_onnx)
        if not bool(args.no_update_alias):
            shutil.copy2(v9_onnx, prod_onnx)
        ort_bench = benchmark_onnx_runtime_cpu(v9_pol, v9_onnx)
        if econ_focus_st in (1, 2, 3):
            suite_eval = {}
            if econ_focus_st == 1:
                eval_specs = (("stage1_solo_test", 1, False), ("stage1_coop_test", 1, True))
            elif econ_focus_st == 2:
                eval_specs = (("stage1_solo_test", 1, False), ("stage2_solo_test", 2, False), ("stage2_coop_test", 2, True), ("full_solo_test", 0, False))
            else:
                eval_specs = (
                    ("stage1_solo_test", 1, False),
                    ("stage2_solo_test", 2, False),
                    ("stage3_solo_test", 3, False),
                    ("stage2_coop_test", 2, True),
                    ("full_solo_test", 0, False),
                )
            for m_name, st_id, coop_flag in eval_specs:
                if bool(args.solo_only) and coop_flag:
                    continue
                ev_t = BatchVanillaCoopEnv(test_graphs, batch_size=128, device=device, decision_interval_hours=4, strictness_level=1.0, coop_interference=coop_flag, seed=202699, micro_surrogate_path=str(args.micro_surrogate) or None)
                ev_t.set_wave_stage(st_id, lookahead_prob=0.0, fullmatch_prob=1.0 if st_id == 0 else 0.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=econ_focus_st if st_id > 0 else 0)
                tr_res = evaluate_policy(v9_pol, ev_t, episodes_batches=1, difficulty=0.95)
                del ev_t
                ev_b = BatchVanillaCoopEnv(test_graphs, batch_size=128, device=device, decision_interval_hours=4, strictness_level=1.0, coop_interference=coop_flag, seed=202699, micro_surrogate_path=str(args.micro_surrogate) or None)
                ev_b.set_wave_stage(st_id, lookahead_prob=0.0, fullmatch_prob=1.0 if st_id == 0 else 0.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=econ_focus_st if st_id > 0 else 0)
                bs_res = evaluate_policy(v8_pol, ev_b, episodes_batches=1, difficulty=0.95)
                del ev_b
                if device.type == "cuda":
                    torch.cuda.empty_cache()
                suite_eval[m_name] = {
                    "trained_policy": tr_res,
                    "baseline_policy": bs_res,
                }
        else:
            suite_eval = evaluate_v3_coop_and_solo_suite(v9_pol, v8_pol, test_graphs, runs_dir, device)

        stage_a_report = {
            "run_name": args.run_name,
            "baseline_checkpoint": str(v8_pt),
            "training": train_sum,
            "sec_per_ppo_update": round(sec_per_upd, 2),
            "onnx_runtime_cpu": ort_bench,
            "heldout_coop_and_solo_evaluation": suite_eval,
            "wall_sec": round(time.perf_counter() - t_a, 1),
        }
        (models_dir / f"benchmark_{args.run_name}.json").write_text(json.dumps(stage_a_report, indent=2, ensure_ascii=False), encoding="utf-8")
        print(f"[StageA Eval]\n" + json.dumps(suite_eval if econ_focus_st in (1, 2, 3) else suite_eval.get("coop_difficulty_tiers", suite_eval.get("coop_tiers", list(suite_eval.keys()))), indent=2, ensure_ascii=False), flush=True)

        del v8_pol, v9_pol
        gc.collect()
        if device.type == "cuda":
            torch.cuda.empty_cache()

    # === STAGE B: Joint Macro-Conditioned Placement Continuation & Unified ONNX Export ===
    if bool(args.skip_placement):
        print(f"\n[StageA Only DONE] Skipping Stage B as requested (--skip-placement). Macro ckpt -> {macro_pt} ({time.perf_counter()-t_all:.0f}s total)", flush=True)
        return
    print(f"\n=== [STAGE B] Starting Macro-Conditioned Placement Fusion ({args.place_updates} updates) ===", flush=True)
    macro_frozen = VanillaCoopGraphPolicy().to(device)
    load_macro_weights_compat(macro_frozen, torch.load(macro_pt, map_location=device, weights_only=False))
    stage_b_report = run_stage_b_fusion(
        macro=macro_frozen,
        init_place_pt=init_place_pt,
        train_patches_npz=train_patches,
        test_patches_npz=test_patches,
        train_graphs_npz=train_graphs,
        test_graphs_npz=test_graphs,
        runs_dir=runs_dir,
        run_dir=fusion_dir,
        models_dir=models_dir,
        device=device,
        updates=args.place_updates,
        horizon=args.place_horizon,
        lr=args.place_lr,
        ent_coef_start=args.place_ent,
        eval_every=args.place_eval_every,
        fused_tag=args.fused_tag,
        update_alias=not bool(args.no_update_alias),
        reset_defense_head=bool(args.reset_defense_head),
        bp_aug_start=int(args.bp_aug_start),
        place_critic_warmup=int(args.place_critic_warmup),
        place_bc_epochs=int(args.place_bc_epochs),
        place_bc_lr=float(args.place_bc_lr),
        place_bc_econ_only=bool(args.place_bc_econ_only),
        place_kl_coef=float(args.place_kl_coef),
        bp_shaping_end=float(args.bp_shaping_end),
        place_cc_prob=float(args.place_cc_prob),
        zero_blueprint=bool(args.zero_blueprint),
        enable_skip_action=bool(args.enable_skip_action),
    )

    combined = {
        "pipeline": args.run_name,
        "total_wall_sec": round(time.perf_counter() - t_all, 1),
        "stage_a_macro": stage_a_report,
        "stage_b_fusion": stage_b_report,
    }
    rep_path = fusion_dir / "fused_pipeline_report.json"
    rep_path.write_text(json.dumps(combined, indent=2, ensure_ascii=False), encoding="utf-8")
    print(f"\n[ALL DONE] Combined report -> {rep_path} ({combined['total_wall_sec']:.0f}s total)", flush=True)


if __name__ == "__main__":
    main()
