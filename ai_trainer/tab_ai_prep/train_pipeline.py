"""3-Stage Curriculum Training Pipeline (BC Warm-Up + Masked PPO + ONNX Export).

Designed to run identically on local CUDA/CPU for smoke checks and on Google Colab
L4/A100 GPUs for full-scale vanilla co-op policy training.
"""

from __future__ import annotations

import copy
from dataclasses import asdict, dataclass
import json
from pathlib import Path
import time
from typing import Dict, List
import torch
import torch.nn as nn
import torch.nn.functional as F

from .coldstart_synthesizer import synthesize_coldstart_trajectories
from .coop_teammate_pool import PersonaTeammatePool
from .model_gat import VanillaCoopGraphPolicy, count_parameters, export_policy_to_onnx, load_macro_weights_compat
from .surrogate_env import (
    CHOKE_FEAT_DIM,
    GLOBAL_FEAT_DIM,
    MAP_GRID_CHANNELS,
    MAP_GRID_RES,
    NUM_MACRO_ACTIONS,
    Q_FOOD,
    Q_HOUSING,
    Q_POWER,
    Q_WOOD,
    REGION_FEAT_DIM,
    BatchVanillaCoopEnv,
    EnvStepBatch,
)


@dataclass
class TrainConfig:
    npz_corpus_path: str
    out_dir: str
    device: str = "cuda" if torch.cuda.is_available() else "cpu"
    env_batch_size: int = 256
    decision_interval_hours: int = 4
    # Stage 1: Cold-start synthesis + Behavior Cloning
    synth_rollout_steps: int = 120
    augment_d4: bool = True
    bc_epochs: int = 4
    bc_minibatch_size: int = 1024
    bc_lr: float = 1e-3
    # Stage 2: 3-Phase Curriculum Masked PPO (Easy -> Medium -> 900% + Replay Anchor)
    ppo_updates: int = 24
    ppo_horizon: int = 32
    ppo_epochs: int = 3
    ppo_minibatch_size: int = 1024
    ppo_lr: float = 3e-4
    gamma: float = 0.992
    gae_lambda: float = 0.95
    clip_coef: float = 0.20
    target_kl: float = 0.0         # Optional per-epoch mean approx_kl early-stop guard (e.g. 0.008 for 0h/1h Semi-MDP PPO)
    ent_coef: float = 0.015
    macro_kl_coef: float = 0.0     # Masked forward-KL anchor KL(pi_ref || pi_new) vs init policy (annealed to 15%)
    kl_anchor_after_wakeup: bool = False  # If True, capture KL ref AFTER upd-0 wakeup and anchor all actions (except a9 Power)
    kl_uniform: bool = False       # If True, apply uniform symmetric KL across ALL legal actions (zero hand-picked exemptions)
    wake_collapsed_logits: bool = False  # One-time upd-0 on-policy bias wake-up for collapsed late-game tech/clear logits
    macro_wake_bias: str = ""            # Optional custom "act_id:delta,..." shifts (overrides default wake_shifts when non-empty)
    freeze_base_macro_actions: bool = False  # Freeze GAT/CNN trunk + base actions 0..29 so only newly added rows 30..31 & critic train
    terrain_adapter_only: bool = False   # Freeze Transformer trunk & action_head; train only R[32..33], C[18..19], 8x8 spatial bridges & pointer readout
    action_eps_start: float = 0.0  # Keep 0.0 (off-policy eps biases standard clipped PPO); retained for API compat
    vf_coef: float = 0.50
    max_grad_norm: float = 1.0
    seed: int = 20261215
    # Optional Stage-2/3 Dynamics & Co-op MARL Transfer
    init_checkpoint_path: str = ""
    reset_critic_on_init: bool = True
    bc_rewarm_on_init: bool = False
    critic_warmup_updates: int = 0
    critic_warmup_lr: float = 0.0        # Dedicated value_head AdamW LR during critic warmup (0.0 = share ppo_lr)
    strictness_start: float = 1.0
    strictness_end: float = 1.0
    coop_interference: bool = True
    encroachment_scale: float = 1.0
    use_fcp_teammate_pool: bool = False
    fcp_runs_root: str = ""
    # Progressive Wave-Stage Curriculum + Stage Population/Income High-Watermark Shaping (v8/v9)
    wave_curriculum: bool = False
    wave_start_stage: int = 1
    wave_lookahead_prob: float = 0.15
    wave_fullmatch_prob: float = 0.50
    milestone_shaping: bool = False
    pure_outcome_rewards: bool = False
    stage1_econ_focus: bool = False
    econ_focus_stage: int = 0          # 0 = off; 1 = Stage 1 (W2); 2 = Stage 1-2 (W2 + W6 + FM); 3 = 4-Phase (D20/D50/D70/FM)
    stage1_mix_prob: float = 0.0       # Fraction of arenas capped at Stage 1 (W2 / ~D20)
    stage2_mix_prob: float = 0.0       # When econ_focus_stage == 3, fraction of arenas capped at Stage 2 (D50 Expand)
    stage3_mix_prob: float = 0.0       # When econ_focus_stage == 3, fraction of arenas capped at Stage 3 (D70 Army)
    tech_shaping_scale: float = 1.0    # Annealable [1.0 -> 0.0] mid/late tech-transition shaping inside econ_focus_stage >= 2
    # Phase-2 Exact Endgame & Pure-Score Extensions (06_PHASE2_EXACT_ENDGAME_AND_PURE_SCORE_PLAN.md)
    shaping_alpha_start: float = 1.0   # 1.0 = full 4-phase PBRS, 0.0 = 100% pure official score delta
    shaping_alpha_end: float = 1.0     # Smoothly annealed across ppo_updates (set 1.0->0.0 for 2B, 0.0->0.0 for 2C)
    max_train_diff: float = 1.15       # Upper curriculum difficulty cap (e.g. 1.00 for smooth 0h/1h Semi-MDP fine-tuning)
    eval_every_override: int = 0       # Optional explicit periodic eval cadence (0 = auto)
    midgame_fork_prob: float = 0.0     # Fraction [0..0.5] of FullMatch resets forked from snapshot buffer
    midgame_fork_min_hour: int = 864   # Min in-game hour for snapshot capture (864=D36, 480=D20)
    map_group_size: int = 1            # Per-map parallel group size G (e.g. 4) for intra-seed baseline
    group_adv_coef: float = 0.0        # Weight [0..0.6] of per-(map, phase) relative advantage baseline subtraction
    dual_win_critic_coef: float = 0.0  # Weight [0..0.6] of auxiliary survival/win critic V_win advantage blend
    # v25.3 Threat & Expansion-Feasibility Teaching Extensions (0 hard-coded rules, 0 ONNX overhead!)
    dynamic_trunc_bootstrap: bool = False  # Randomize S1/S2/S3 truncations & bootstrap cleanly from unified FullMatch V_FM
    phase_horizon_jitter: bool = False     # Jitter S1/S2/S3 stop days (D14..26/D42..56/D62..72) while keeping 4-Phase Critic
    contrastive_threat_mix: bool = False   # Stratify each batch across calm Pop=1.0, elevated, DS high-noise & 900% Pop=1.8
    wood_tesla_aug_prob: float = 0.0       # Pure data-sampling balance for 0-Sawmill needs-Tesla opening exposure
    aux_risk_coef: float = 0.0             # Training-only BCE weight for 12h breach-risk prediction head
    aux_feas_coef: float = 0.0             # Training-only BCE weight for privileged per-region expansion feasibility head
    global_skip_lr_mul: float = 1.0        # Optional LR multiplier on global_action_skip & global_proj.0 (e.g. 10x for newly expanded g[88..89])
    micro_surrogate_path: str = ""         # Optional distilled MicroCombatSurrogateV2 checkpoint for empirical perimeter defense


def run_training_pipeline(cfg: TrainConfig) -> Dict[str, object]:
    torch.manual_seed(cfg.seed)
    out_dir = Path(cfg.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    dev = torch.device(cfg.device)

    t0 = time.perf_counter()
    fcp_pool = None
    if cfg.coop_interference and cfg.use_fcp_teammate_pool:
        runs_dir = Path(cfg.fcp_runs_root) if cfg.fcp_runs_root else out_dir.parent
        fcp_pool = PersonaTeammatePool.from_runs_dir(runs_dir, device=dev)

    env = BatchVanillaCoopEnv(
        npz_corpus_path=cfg.npz_corpus_path,
        batch_size=cfg.env_batch_size,
        device=dev,
        decision_interval_hours=cfg.decision_interval_hours,
        coop_interference=cfg.coop_interference,
        encroachment_scale=cfg.encroachment_scale,
        teammate_pool=fcp_pool,
        seed=cfg.seed,
        micro_surrogate_path=cfg.micro_surrogate_path or None,
    )
    # Dedicated validation environment (never resets training `env` progress mid-episode!)
    val_env = BatchVanillaCoopEnv(
        npz_corpus_path=cfg.npz_corpus_path,
        batch_size=min(cfg.env_batch_size, 128),
        device=dev,
        decision_interval_hours=cfg.decision_interval_hours,
        coop_interference=cfg.coop_interference,
        encroachment_scale=cfg.encroachment_scale,
        teammate_pool=fcp_pool,
        seed=cfg.seed + 99991,
        micro_surrogate_path=cfg.micro_surrogate_path or None,
    )
    env.shaping_gamma = float(cfg.gamma)
    val_env.shaping_gamma = float(cfg.gamma)
    if env.spatial_sim is not None:
        print(
            f"[SpatialSim v14] Active: baked={env.spatial_sim.has_baked_spatial}, "
            f"flow_res={env.spatial_sim.flow_res}x{env.spatial_sim.flow_res}, B={cfg.env_batch_size}, "
            f"micro_surrogate={env.spatial_sim.micro_surrogate is not None}",
            flush=True,
        )
    policy = VanillaCoopGraphPolicy().to(dev)
    n_params = count_parameters(policy)
    n_samples = 0
    bc_losses: List[float] = []

    has_init = bool(cfg.init_checkpoint_path and Path(cfg.init_checkpoint_path).exists())
    ref_policy = None
    if has_init:
        ckpt = torch.load(cfg.init_checkpoint_path, map_location=dev, weights_only=False)
        sd = ckpt["state_dict"] if "state_dict" in ckpt else ckpt
        exp_flag = load_macro_weights_compat(policy, sd)
        if exp_flag:
            print(f"[Transfer Init] Zero-expanded legacy macro weights -> ({GLOBAL_FEAT_DIM}/{REGION_FEAT_DIM})", flush=True)
        # Capture frozen reference BEFORE any upd-0 wake-up unless `kl_anchor_after_wakeup=True`
        if cfg.macro_kl_coef > 0.0 and (not cfg.bc_rewarm_on_init) and (not cfg.kl_anchor_after_wakeup):
            ref_policy = copy.deepcopy(policy).to(dev).eval()
            for rp in ref_policy.parameters():
                rp.requires_grad_(False)
        if cfg.reset_critic_on_init:
            for head_mod in (policy.value_head, policy.win_value_head, policy.phase_value_head, policy.phase_win_head):
                for m in head_mod.modules():
                    if isinstance(m, nn.Linear):
                        nn.init.orthogonal_(m.weight, gain=1.0)
                        nn.init.zeros_(m.bias)
            if cfg.phase_horizon_jitter and cfg.econ_focus_stage >= 3:
                with torch.no_grad():
                    policy.value_head[-1].bias.fill_(1.8)
                    policy.phase_value_head[-1].bias.copy_(torch.tensor([4.5, 2.8, 2.2], device=dev))
        if cfg.bc_rewarm_on_init:
            for m in policy.action_head.modules():
                if isinstance(m, nn.Linear):
                    nn.init.orthogonal_(m.weight, gain=0.5)
                    nn.init.zeros_(m.bias)
        if (cfg.wake_collapsed_logits or bool(cfg.macro_wake_bias.strip())) and not cfg.bc_rewarm_on_init:
            # Strictly on-policy upd-0 init calibration: rescues saturated dead weight rows (`W[a]·h ~= -15`)
            # by dampening `W[a] *= 0.20` and calibrating `b[a]` so each target action starts at `target_gap`
            # (~12-18% stochastic exploration when legal), leaving healthy early-econ rows 100% untouched!
            if cfg.macro_wake_bias.strip() and (not cfg.wake_collapsed_logits):
                wake_shifts = {}
                for part in cfg.macro_wake_bias.split(","):
                    part = part.strip()
                    if not part:
                        continue
                    k_s, v_s = part.split(":")
                    wake_shifts[int(k_s.strip())] = float(v_s.strip())
                with torch.no_grad():
                    b_vec = policy.action_head[-1].bias
                    for a_i, dv in wake_shifts.items():
                        b_vec[a_i] += dv
                print(f"[Transfer Init] Applied explicit upd-0 bias shifts: {wake_shifts}", flush=True)
            else:
                target_gaps: Dict[int, float] = {12: 1.1, 13: 1.1, 24: 2.8}
                if cfg.macro_wake_bias.strip():
                    target_gaps = {}
                    for part in cfg.macro_wake_bias.split(","):
                        part = part.strip()
                        if not part:
                            continue
                        k_s, v_s = part.split(":")
                        target_gaps[int(k_s.strip())] = float(v_s.strip())
                policy.eval()
                env.set_curriculum_difficulty(0.85, strictness=cfg.strictness_start)
                p_obs = env.reset()
                captured_h: List[torch.Tensor] = []
                captured_gs: List[torch.Tensor] = []
                def _cap_hook(_mod, inp, _out):
                    captured_h.append(inp[0].detach().float())
                def _cap_gs_hook(_mod, inp, _out):
                    captured_gs.append(inp[0].detach().float())
                hk = policy.action_head[-1].register_forward_hook(_cap_hook)
                hk_gs = policy.global_action_skip[-1].register_forward_hook(_cap_gs_hook)
                samples_h: Dict[int, List[torch.Tensor]] = {a_i: [] for a_i in target_gaps}
                samples_gs: Dict[int, List[torch.Tensor]] = {a_i: [] for a_i in target_gaps}
                samples_top: Dict[int, List[torch.Tensor]] = {a_i: [] for a_i in target_gaps}
                samples_old_l: Dict[int, List[torch.Tensor]] = {a_i: [] for a_i in target_gaps}
                samples_old_p: Dict[int, List[torch.Tensor]] = {a_i: [] for a_i in target_gaps}
                b_ar = torch.arange(env.B, device=dev)
                with torch.no_grad():
                    for _ps in range(120):
                        captured_h.clear()
                        captured_gs.clear()
                        al_p, tl_p, _ = policy(
                            p_obs.global_feat, p_obs.region_feat, p_obs.choke_feat,
                            p_obs.choke_edges, p_obs.action_mask, p_obs.target_mask, p_obs.map_grid,
                        )
                        al_f = al_p.float()
                        h_f = captured_h[-1]
                        gs_f = captured_gs[-1]
                        probs_f = torch.softmax(al_f, dim=-1)
                        top_f = al_f.max(dim=-1).values
                        for a_i in target_gaps:
                            m_a = p_obs.action_mask[:, a_i]
                            if m_a.any() and sum(x.shape[0] for x in samples_h[a_i]) < 2048:
                                samples_h[a_i].append(h_f[m_a][:256])
                                samples_gs[a_i].append(gs_f[m_a][:256])
                                samples_top[a_i].append(top_f[m_a][:256])
                                samples_old_l[a_i].append(al_f[m_a, a_i][:256])
                                samples_old_p[a_i].append(probs_f[m_a, a_i][:256])
                        a_s = torch.distributions.Categorical(probs=probs_f).sample()
                        t_s = torch.distributions.Categorical(logits=tl_p.float()[b_ar, a_s]).sample()
                        p_obs, _, p_done, _ = env.step(a_s, t_s)
                        if p_done.any():
                            p_obs = env.reset(p_done)
                    if any(sum(x.shape[0] for x in samples_h[a_i]) < 32 for a_i in target_gaps):
                        env.facility_tier.clamp_(min=1)
                        env.stock[:, 0].clamp_(min=900.0)
                        env.army[:, 0].clamp_(min=8.0)
                        env.reg_explored.clamp_(min=0.40)
                        p_obs2 = env.observe()
                        captured_h.clear()
                        captured_gs.clear()
                        al_p, _, _ = policy(
                            p_obs2.global_feat, p_obs2.region_feat, p_obs2.choke_feat,
                            p_obs2.choke_edges, p_obs2.action_mask, p_obs2.target_mask, p_obs2.map_grid,
                        )
                        al_f = al_p.float()
                        h_f = captured_h[-1]
                        gs_f = captured_gs[-1]
                        probs_f = torch.softmax(al_f, dim=-1)
                        top_f = al_f.max(dim=-1).values
                        for a_i in target_gaps:
                            m_a = p_obs2.action_mask[:, a_i]
                            if m_a.any() and sum(x.shape[0] for x in samples_h[a_i]) < 32:
                                samples_h[a_i].append(h_f[m_a])
                                samples_gs[a_i].append(gs_f[m_a])
                                samples_top[a_i].append(top_f[m_a])
                                samples_old_l[a_i].append(al_f[m_a, a_i])
                                samples_old_p[a_i].append(probs_f[m_a, a_i])
                hk.remove()
                hk_gs.remove()
                policy.train()
                w_mat = policy.action_head[-1].weight
                b_vec = policy.action_head[-1].bias
                sw_mat = policy.global_action_skip[-1].weight
                sb_vec = policy.global_action_skip[-1].bias
                cal_log: List[str] = []
                with torch.no_grad():
                    for a_i, t_gap in target_gaps.items():
                        if not samples_h[a_i]:
                            continue
                        hh = torch.cat(samples_h[a_i], dim=0)
                        gg = torch.cat(samples_gs[a_i], dim=0)
                        tt = torch.cat(samples_top[a_i], dim=0)
                        ol = torch.cat(samples_old_l[a_i], dim=0)
                        op = torch.cat(samples_old_p[a_i], dim=0)
                        old_gap = float((tt - ol).mean().item())
                        old_p = float(op.mean().item()) * 100.0
                        if old_gap > t_gap + 1.0:
                            w_mat[a_i].mul_(0.20)
                            b_vec[a_i].zero_()
                            sw_mat[a_i].mul_(0.20)
                            sb_vec[a_i].zero_()
                            new_l0 = hh @ w_mat[a_i].float() + gg @ sw_mat[a_i].float()
                            new_gap0 = float((tt - new_l0).mean().item())
                            b_vec[a_i].fill_(new_gap0 - t_gap)
                            new_l1 = new_l0 + b_vec[a_i].float()
                            after_gap = float((tt - new_l1).mean().item())
                            cal_log.append(f"a{a_i}:gap {old_gap:.2f}->{after_gap:.2f} (old_p={old_p:.2f}%, new_b={b_vec[a_i].item():+.2f})")
                        else:
                            cal_log.append(f"a{a_i}:healthy(gap={old_gap:.2f}, p={old_p:.1f}%)")
                print(f"[Transfer Init] Calibrated collapsed-row wake-up: {', '.join(cal_log)}", flush=True)
        if cfg.macro_kl_coef > 0.0 and (not cfg.bc_rewarm_on_init) and cfg.kl_anchor_after_wakeup:
            ref_policy = copy.deepcopy(policy).to(dev).eval()
            for rp in ref_policy.parameters():
                rp.requires_grad_(False)
        if fcp_pool is not None:
            fcp_pool.sync_selfplay_weights(policy)
        print(f"[Transfer Init] Loaded base weights from {cfg.init_checkpoint_path} (reset_critic={cfg.reset_critic_on_init}, bc_rewarm={cfg.bc_rewarm_on_init}).", flush=True)

    if (not has_init) or cfg.bc_rewarm_on_init:
        # --- Phase 1: Cold-Start / Combined-Arms Re-Warm Synthesis & Behavior Cloning ---
        env.set_curriculum_difficulty(0.60, strictness=min(0.85, cfg.strictness_start))
        ds = synthesize_coldstart_trajectories(
            env, rollout_steps=cfg.synth_rollout_steps, augment_d4=cfg.augment_d4
        )
        n_samples = int(ds.actions.shape[0])

        bc_use_bf16 = (dev.type == "cuda") and torch.cuda.is_bf16_supported()
        bc_opt = torch.optim.AdamW(policy.parameters(), lr=cfg.bc_lr, weight_decay=1e-4)
        policy.train()
        for _ep in range(cfg.bc_epochs):
            perm = torch.randperm(n_samples)
            ep_loss_sum = 0.0
            n_mb = 0
            for start in range(0, n_samples, cfg.bc_minibatch_size):
                mb = perm[start : start + cfg.bc_minibatch_size]
                g_b = ds.global_feat[mb].to(dev)
                r_b = ds.region_feat[mb].to(dev)
                c_b = ds.choke_feat[mb].to(dev)
                e_b = ds.choke_edges[mb].to(dev)
                am_b = ds.action_mask[mb].to(dev)
                tm_b = ds.target_mask[mb].to(dev)
                a_b = ds.actions[mb].to(dev)
                t_b = ds.targets[mb].to(dev)

                with torch.amp.autocast(device_type=dev.type, dtype=torch.bfloat16, enabled=bc_use_bf16):
                    act_logits, tgt_logits, _val = policy(g_b, r_b, c_b, e_b, am_b, tm_b)
                    loss_a = F.cross_entropy(act_logits.float(), a_b)
                    chosen_tgt_logits = tgt_logits[torch.arange(mb.numel(), device=dev), a_b].float()
                    loss_t = F.cross_entropy(chosen_tgt_logits, t_b)
                    loss = loss_a + 0.75 * loss_t

                bc_opt.zero_grad(set_to_none=True)
                loss.backward()
                nn.utils.clip_grad_norm_(policy.parameters(), cfg.max_grad_norm)
                bc_opt.step()

                ep_loss_sum += float(loss.item())
                n_mb += 1
            bc_losses.append(ep_loss_sum / max(1, n_mb))
        if fcp_pool is not None:
            fcp_pool.sync_selfplay_weights(policy)
        print(f"[BC Warm-Up] {n_samples} D4 samples | loss {bc_losses[0]:.4f} -> {bc_losses[-1]:.4f} ({time.perf_counter()-t0:.1f}s)", flush=True)
        del ds
        if torch.cuda.is_available():
            torch.cuda.empty_cache()

    # --- Phase 2: 3-Stage Curriculum Masked PPO (with Cosine LR & Best Checkpoint Tracking) ---
    use_bf16 = (dev.type == "cuda") and (torch.cuda.get_device_capability(dev)[0] >= 8) and torch.cuda.is_bf16_supported()
    critic_params = [
        p for n, p in policy.named_parameters()
        if (
            n.startswith("value_head.")
            or n.startswith("win_value_head.")
            or n.startswith("phase_value_head.")
            or n.startswith("phase_win_head.")
            or n.startswith("aux_risk_head.")
            or n.startswith("aux_reg_feas_head.")
        )
    ]
    head_ext_params = [
        p for n, p in policy.named_parameters()
        if n.startswith("action_head.2.") or n.startswith("action_query_proj.") or n.startswith("global_action_skip.")
    ]
    def _is_terrain_adapter_param(p_name: str) -> bool:
        return (
            p_name in ("region_proj.0.weight", "choke_proj.0.weight", "spatial_tok_gate")
            or p_name.startswith("spatial_encoder.")
            or p_name.startswith("region_spatial_proj.")
            or p_name.startswith("choke_spatial_proj.")
            or p_name.startswith("action_query_proj.")
            or p_name.startswith("target_key_proj.")
        )

    orig_base_slices = None
    orig_terrain_slices = None
    if cfg.freeze_base_macro_actions and NUM_MACRO_ACTIONS > 30:
        pd_freeze = policy.ptr_dim
        orig_base_slices = (
            policy.action_head[2].weight.detach()[:30].clone(),
            policy.action_head[2].bias.detach()[:30].clone(),
            policy.action_query_proj.weight.detach()[: 30 * pd_freeze].clone(),
            policy.action_query_proj.bias.detach()[: 30 * pd_freeze].clone(),
            policy.global_action_skip[2].weight.detach()[:30].clone(),
            policy.global_action_skip[2].bias.detach()[:30].clone(),
        )
        ppo_opt = torch.optim.AdamW(
            [
                {"params": head_ext_params, "lr": cfg.ppo_lr, "weight_decay": 0.0},
                {"params": critic_params, "lr": min(float(cfg.ppo_lr), 3.0e-4), "weight_decay": 0.0},
            ],
            eps=1e-5,
        )
        ppo_grad_params = head_ext_params + critic_params
        print(
            f"[FreezeBase30] Trunk & base actions 0..29 frozen bit-exact; training rows 30..{NUM_MACRO_ACTIONS-1} "
            f"(lr={cfg.ppo_lr:.2e}) + critic (lr={min(float(cfg.ppo_lr), 3.0e-4):.2e})",
            flush=True,
        )
    elif cfg.terrain_adapter_only and REGION_FEAT_DIM >= 34 and CHOKE_FEAT_DIM >= 20:
        orig_terrain_slices = (
            policy.region_proj[0].weight.detach()[:, :32].clone(),
            policy.region_proj[0].bias.detach().clone(),
            policy.choke_proj[0].weight.detach()[:, :18].clone(),
            policy.choke_proj[0].bias.detach().clone(),
        )
        terr_fast_params = [
            p for n, p in policy.named_parameters()
            if (
                n in ("region_proj.0.weight", "choke_proj.0.weight")
                or n.startswith("spatial_encoder.")
                or n.startswith("region_spatial_proj.")
                or n.startswith("choke_spatial_proj.")
            )
        ]
        terr_gate_params = [policy.spatial_tok_gate]
        terr_ptr_params = [
            p for n, p in policy.named_parameters()
            if n.startswith("action_query_proj.") or n.startswith("target_key_proj.")
        ]
        ppo_opt = torch.optim.AdamW(
            [
                {"params": terr_fast_params, "lr": cfg.ppo_lr, "weight_decay": 0.0},
                {"params": terr_gate_params, "lr": cfg.ppo_lr * 4.0, "weight_decay": 0.0},
                {"params": terr_ptr_params, "lr": cfg.ppo_lr * 0.10, "weight_decay": 0.0},
                {"params": critic_params, "lr": min(float(cfg.ppo_lr), 2.0e-4), "weight_decay": 1e-2},
            ],
            eps=1e-5,
        )
        ppo_grad_params = terr_fast_params + terr_gate_params + terr_ptr_params + critic_params
        print(
            f"[TerrainAdapterOnly] Frozen Transformer trunk & action_head; training R[32..33]/C[18..19]/8x8-CNN "
            f"(lr={cfg.ppo_lr:.2e}, gate_lr={cfg.ppo_lr*4.0:.2e}, ptr_lr={cfg.ppo_lr*0.10:.2e})",
            flush=True,
        )
    else:
        critic_id_set = {id(p) for p in critic_params}
        critic_track_lr = max(float(cfg.ppo_lr), min(2.0e-4, float(cfg.ppo_lr) * 4.0))
        if float(cfg.global_skip_lr_mul) > 1.0:
            gskip_params = [
                p for n, p in policy.named_parameters()
                if (id(p) not in critic_id_set) and (n.startswith("global_action_skip.") or n.startswith("global_proj.0."))
            ]
            gskip_id_set = {id(p) for p in gskip_params}
            actor_params = [p for p in policy.parameters() if (id(p) not in critic_id_set) and (id(p) not in gskip_id_set)]
            gskip_lr = float(cfg.ppo_lr) * float(cfg.global_skip_lr_mul)
            ppo_opt = torch.optim.AdamW(
                [
                    {"params": actor_params, "lr": cfg.ppo_lr},
                    {"params": gskip_params, "lr": gskip_lr},
                    {"params": critic_params, "lr": critic_track_lr},
                ],
                eps=1e-5,
            )
            print(
                f"[GlobalSkipLR] Dedicated {float(cfg.global_skip_lr_mul):.1f}x LR on global_action_skip & global_proj.0 "
                f"({len(gskip_params)} tensors, lr={gskip_lr:.2e}, base={cfg.ppo_lr:.2e})",
                flush=True,
            )
        else:
            actor_params = [p for p in policy.parameters() if id(p) not in critic_id_set]
            ppo_opt = torch.optim.AdamW(
                [
                    {"params": actor_params, "lr": cfg.ppo_lr},
                    {"params": critic_params, "lr": critic_track_lr},
                ],
                eps=1e-5,
            )
        ppo_grad_params = list(policy.parameters())
    critic_opt = (
        torch.optim.AdamW(critic_params, lr=float(cfg.critic_warmup_lr), eps=1e-5, weight_decay=0.0 if cfg.freeze_base_macro_actions else 1e-2)
        if (cfg.critic_warmup_updates > 0 and float(cfg.critic_warmup_lr) > 0.0 and critic_params)
        else None
    )
    actor_updates = max(1, cfg.ppo_updates - (cfg.critic_warmup_updates if critic_opt is not None else 0))
    lr_sched = torch.optim.lr_scheduler.CosineAnnealingLR(ppo_opt, T_max=actor_updates, eta_min=cfg.ppo_lr * 0.12)
    H = cfg.ppo_horizon
    B = cfg.env_batch_size

    econ_st = int(cfg.econ_focus_stage) if int(cfg.econ_focus_stage) > 0 else (1 if cfg.stage1_econ_focus else 0)
    is_econ_focus = econ_st >= 1

    def _eval_s12() -> Dict[str, float]:
        val_env.gen.manual_seed(cfg.seed + 99991)
        val_env.set_wave_stage(1, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=2)
        val_env.set_curriculum_difficulty(0.95, strictness=cfg.strictness_end)
        e1 = evaluate_policy(policy, val_env, episodes_batches=1, difficulty=0.95)
        val_env.gen.manual_seed(cfg.seed + 99992)
        val_env.set_wave_stage(2, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=2)
        val_env.set_curriculum_difficulty(0.95, strictness=cfg.strictness_end)
        e2 = evaluate_policy(policy, val_env, episodes_batches=1, difficulty=0.95)
        val_env.gen.manual_seed(cfg.seed + 99993)
        val_env.set_wave_stage(0, lookahead_prob=0.0, fullmatch_prob=1.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=2)
        val_env.set_curriculum_difficulty(0.95, strictness=cfg.strictness_end)
        ef = evaluate_policy(policy, val_env, episodes_batches=1, difficulty=0.95)
        c1 = e1["win_rate"] * (1.0 + e1["mean_s1_econ"]) * (0.75 + 0.25 * e1["wave_clean_rate"])
        c2 = e2["win_rate"] * (1.0 + e2["mean_s1_econ"]) * (0.75 + 0.25 * e2["wave_clean_rate"])
        fm_heavy_mode = float(cfg.wave_fullmatch_prob) >= 0.45
        cf = (
            ef["win_rate"] * (6.5 if fm_heavy_mode else 2.5)
            + ef["mean_survival_ratio"] * (0.60 + 0.30 * ef["mean_s1_econ"])
        )
        merged = dict(e2)
        merged["stage1"] = e1
        merged["stage2"] = e2
        merged["fullmatch"] = ef
        if fm_heavy_mode:
            merged["composite_rank_score"] = round(0.10 * c1 + 0.20 * c2 + 0.70 * cf, 4)
        else:
            merged["composite_rank_score"] = round(0.20 * c1 + 0.35 * c2 + 0.45 * cf, 4)
        return merged

    def _eval_s123() -> Dict[str, float]:
        te0 = time.perf_counter()
        val_env.gen.manual_seed(cfg.seed + 99991)
        val_env.set_wave_stage(1, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=3)
        val_env.set_curriculum_difficulty(0.95, strictness=cfg.strictness_end)
        e1 = evaluate_policy(policy, val_env, episodes_batches=1, difficulty=0.95)
        print(f"  [Eval S1 {time.perf_counter()-te0:.0f}s] wr={e1['win_rate']:.2f} col={e1['mean_colonists_end']:.0f} rax={e1.get('mean_barracks',0):.2f} arm={e1['mean_army']:.1f} sl={e1['soft_lock_rate']*100:.1f}%", flush=True)
        val_env.gen.manual_seed(cfg.seed + 99992)
        val_env.set_wave_stage(2, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=3)
        val_env.set_curriculum_difficulty(0.95, strictness=cfg.strictness_end)
        e2 = evaluate_policy(policy, val_env, episodes_batches=1, difficulty=0.95)
        print(f"  [Eval S2 {time.perf_counter()-te0:.0f}s] wr={e2['win_rate']:.2f} cr={e2.get('mean_ctrl_reg',1):.1f} rax={e2.get('mean_barracks',0):.2f} sc={e2['mean_s1_econ']:.2f}", flush=True)
        val_env.gen.manual_seed(cfg.seed + 99994)
        val_env.set_wave_stage(3, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=3)
        val_env.set_curriculum_difficulty(0.95, strictness=cfg.strictness_end)
        e3 = evaluate_policy(policy, val_env, episodes_batches=1, difficulty=0.95)
        print(f"  [Eval S3 {time.perf_counter()-te0:.0f}s] wr={e3['win_rate']:.2f} Sn/Hv={e3.get('mean_snipers',0):.0f}/{e3.get('mean_heavy',0):.1f} arm={e3['mean_army']:.0f} sc={e3['mean_s1_econ']:.2f}", flush=True)
        val_env.gen.manual_seed(cfg.seed + 99993)
        val_env.set_wave_stage(0, lookahead_prob=0.0, fullmatch_prob=1.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=3)
        val_env.set_curriculum_difficulty(0.95, strictness=cfg.strictness_end)
        ef = evaluate_policy(policy, val_env, episodes_batches=1, difficulty=0.95)
        c1 = e1["win_rate"] * (1.0 + e1["mean_s1_econ"]) * (0.75 + 0.25 * e1["wave_clean_rate"])
        c2 = e2["win_rate"] * (1.0 + e2["mean_s1_econ"]) * (0.75 + 0.25 * e2["wave_clean_rate"])
        c3 = e3["win_rate"] * (1.0 + e3["mean_s1_econ"]) * (0.75 + 0.25 * e3["wave_clean_rate"])
        cf = ef["win_rate"] * 4.5 + ef["mean_survival_ratio"] * (0.60 + 0.35 * ef["mean_s1_econ"])
        merged = dict(e3)
        merged["stage1"] = e1
        merged["stage2"] = e2
        merged["stage3"] = e3
        merged["fullmatch"] = ef
        merged["composite_rank_score"] = round(0.10 * c1 + 0.15 * c2 + 0.20 * c3 + 0.55 * cf, 4)
        return merged

    def _fmt_s123(ev: Dict[str, object]) -> str:
        e1 = ev["stage1"]  # type: ignore[index]
        e2 = ev["stage2"]  # type: ignore[index]
        e3 = ev["stage3"]  # type: ignore[index]
        ef = ev["fullmatch"]  # type: ignore[index]
        return (
            f"S1(D10:c={e1.get('d10_col',0):.0f}/g={e1.get('d10_g8h',0):.0f}/ww={e1.get('d10_ww',0):.2f}/et={e1.get('d10_et',0):.2f}/tur={e1.get('d10_tur',0):.2f} | "
            f"D20: wr={e1['win_rate']:.2f} col={e1['mean_colonists_end']:.0f} eg={e1['mean_econ_g8h']:.0f} mk/bk={e1.get('mean_market',0):.2f}/{e1.get('mean_bank',0):.2f} tur={e1.get('mean_turrets',0):.1f} rax={e1.get('mean_barracks',0):.2f} sl={e1['soft_lock_rate']*100:.1f}%) | "
            f"S2(D50: wr={e2['win_rate']:.2f} col={e2['mean_colonists_end']:.0f} eg={e2['mean_econ_g8h']:.0f} bk={e2.get('mean_bank',0):.2f} cr={e2.get('mean_ctrl_reg',1):.1f} i/o={e2.get('mean_iron_8h',0):.0f}/{e2.get('mean_oil_8h',0):.0f} sc={e2['mean_s1_econ']:.2f}) | "
            f"S3(D70: wr={e3['win_rate']:.2f} Sn/Hv={e3.get('mean_snipers',0):.0f}/{e3.get('mean_heavy',0):.1f} arm={e3['mean_army']:.0f} tur={e3.get('mean_turrets',0):.1f} wl={e3['wave_walled_rate']*100:.0f}% sc={e3['mean_s1_econ']:.2f}) | "
            f"FM(wr={ef['win_rate']:.2f} sr={ef['mean_survival_ratio']:.2f} pk={ef['mean_peak_colonists']:.0f} eg={ef['mean_econ_g8h']:.0f} bk={ef.get('mean_bank',0):.2f} cr={ef.get('mean_ctrl_reg',1):.1f} hv={ef['winners_mean_heavy_aoe']:.1f})"
        )

    def _fmt_s12(ev: Dict[str, object]) -> str:
        e1 = ev["stage1"]  # type: ignore[index]
        e2 = ev["stage2"]  # type: ignore[index]
        ef = ev.get("fullmatch") or e2  # type: ignore[assignment]
        return (
            f"S1(wr={e1['win_rate']:.2f} col={e1['mean_colonists_end']:.0f} sl={e1['soft_lock_rate']*100:.1f}%) | "
            f"S2(wr={e2['win_rate']:.2f} col={e2['mean_colonists_end']:.0f} "
            f"w/s/i={e2['mean_wood_8h']:.0f}/{e2['mean_stone_8h']:.0f}/{e2['mean_iron_8h']:.0f} "
            f"fac={e2['mean_fac_tier']:.1f} et/dt/ut={e2['mean_econ_tech']:.1f}/{e2.get('mean_def_tech',0):.1f}/{e2.get('mean_unit_tech',0):.1f} "
            f"cr={e2.get('mean_ctrl_reg',1):.1f} arm={e2['mean_army']:.0f} wl={e2['wave_walled_rate']*100:.0f}% sc={e2['mean_s1_econ']:.2f}) | "
            f"FM(wr={ef['win_rate']:.2f} sr={ef['mean_survival_ratio']:.2f} pk={ef['mean_peak_colonists']:.0f} "
            f"cr={ef.get('mean_ctrl_reg',1):.1f} i/o={ef.get('mean_iron_8h',0):.0f}/{ef.get('mean_oil_8h',0):.0f} "
            f"fac={ef.get('mean_fac_tier',0):.1f} dt/ut={ef.get('mean_def_tech',0):.1f}/{ef.get('mean_unit_tech',0):.1f} hv={ef['winners_mean_heavy_aoe']:.1f})"
        )

    best_score = -1.0
    best_state = {k: v.detach().cpu().clone() for k, v in policy.state_dict().items()}
    if cfg.freeze_base_macro_actions:
        eval_after_bc = {"composite_rank_score": 0.0}
        torch.save(
            {"state_dict": best_state, "config": asdict(cfg), "eval": eval_after_bc, "update": 0, "wave_stage": econ_st if is_econ_focus else 0},
            out_dir / "tab_teammate_vanilla.pt",
        )
        print("[Init Eval] Skipped pre-PPO 4-phase eval (freeze_base_macro_actions=True; best_score=-1.0)", flush=True)
    else:
        if econ_st == 3:
            eval_after_bc = _eval_s123()
        elif econ_st == 2:
            eval_after_bc = _eval_s12()
        else:
            if econ_st == 1:
                val_env.set_wave_stage(1, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=1)
            val_env.set_curriculum_difficulty(0.95, strictness=cfg.strictness_end)
            eval_after_bc = evaluate_policy(policy, val_env, episodes_batches=1, difficulty=0.95)
        init_score = eval_after_bc["composite_rank_score"]
        best_score = -1.0 if orig_terrain_slices is not None else init_score
        torch.save(
            {"state_dict": best_state, "config": asdict(cfg), "eval": eval_after_bc, "update": 0, "wave_stage": econ_st if is_econ_focus else 0},
            out_dir / "tab_teammate_vanilla.pt",
        )
        if econ_st == 3:
            print(f"[Init 4-Phase Eval] {_fmt_s123(eval_after_bc)} | comp={init_score:.4f}", flush=True)
        elif econ_st == 2:
            print(f"[Init S1-2 Eval] {_fmt_s12(eval_after_bc)} | comp={init_score:.4f}", flush=True)
        elif econ_st == 1:
            print(
                f"[Init S1 Eval] wr={eval_after_bc['win_rate']:.3f} col={eval_after_bc['mean_colonists_end']:.0f} "
                f"eg={eval_after_bc['mean_econ_g8h']:.0f} w={eval_after_bc['mean_wood_8h']:.1f} s={eval_after_bc['mean_stone_8h']:.1f} "
                f"fac={eval_after_bc['mean_fac_tier']:.2f} et={eval_after_bc['mean_econ_tech']:.2f} "
                f"rax={eval_after_bc['mean_barracks']:.2f} arm={eval_after_bc['mean_army']:.1f} "
                f"sl={eval_after_bc['soft_lock_rate']*100:.1f}% s1={eval_after_bc['mean_s1_econ']:.3f} comp={init_score:.4f}",
                flush=True,
            )
        else:
            print(
                f"[Init Eval] wr={eval_after_bc['win_rate']:.3f} surv={eval_after_bc['mean_survival_ratio']:.3f} "
                f"col={eval_after_bc['mean_peak_colonists']:.0f}(win:{eval_after_bc['winners_mean_colonists']:.0f}) "
                f"hv={eval_after_bc['winners_mean_heavy_aoe']:.1f} saves={eval_after_bc['mean_ally_saves']:.2f} "
                f"score={eval_after_bc['mean_vanilla_score']:.0f} comp={init_score:.4f}",
                flush=True,
            )

    # Conditional KL keep-mask:
    # - `kl_anchor_after_wakeup=True`: anchor opening/econ stability while leaving Iron (`7`), EconTech (`11`),
    #   DefTech (`12`), UnitTech (`13`), Sniper (`20`), Fortify (`22`), ClearRegion (`24`), and Pause/Resume (`30, 31`)
    #   FREE so PPO can prioritize TechFarms before Ballistas, clear outer grass, unlock Snipers & recover deadlocks!
    # - default (`False`): anchor early-econ opening ratios while leaving expansion, Iron/Oil, Power trim, mid/late tech, Snipers, Heavy & Tesla 100% free!
    kl_keep_mask = torch.ones(NUM_MACRO_ACTIONS, dtype=torch.bool, device=dev)
    if cfg.kl_uniform:
        if ref_policy is not None:
            print(f"[MacroKL] Uniform symmetric KL across ALL {NUM_MACRO_ACTIONS} actions (kl_coef={cfg.macro_kl_coef:.4f} -> {cfg.macro_kl_coef*0.50:.4f})", flush=True)
    elif cfg.kl_anchor_after_wakeup:
        for free_act in (0, 7, 11, 12, 13, 17, 18, 20, 22, 24, 26, 30, 31):
            if free_act < NUM_MACRO_ACTIONS:
                kl_keep_mask[free_act] = False
        if ref_policy is not None:
            print(f"[MacroKL] Post-wakeup KL enabled (kl_coef={cfg.macro_kl_coef:.4f} -> {cfg.macro_kl_coef*0.55:.4f}, free_acts=[0,7,11,12,13,17,18,20,22,24,26,30,31])", flush=True)
    else:
        if NUM_MACRO_ACTIONS > 30:
            kl_keep_mask[30:] = False
        for free_act in (2, 7, 8, 9, 10, 11, 12, 13, 17, 18, 19, 20, 21, 24, 26):
            kl_keep_mask[free_act] = False
        if ref_policy is not None:
            print(f"[MacroKL] Frozen pre-wakeup conditional early-econ KL enabled (kl_coef={cfg.macro_kl_coef:.4f} -> {cfg.macro_kl_coef*0.15:.4f}, free_acts=[2,7,8,9,10,11,12,13,17,18,19,20,21,24,26,30,31])", flush=True)

    ppo_history: List[Dict[str, float]] = []
    cur_wave_stage = econ_st if is_econ_focus else (max(1, min(3, int(cfg.wave_start_stage))) if cfg.wave_curriculum else 0)
    # v10 3-stage curriculum (skips trivial W1 & easy Day 30-40 W3-W4 lull; Stage 3 = Full Match gets >=55% budget)
    stage_gates = {} if is_econ_focus else {
        1: (0.85, 380.0, 0.18),   # Stage 1 (Wave 2, ~Day 20 / 20% prog): wr>=85% & col>=380 (or 18% budget) -> Stage 2
        2: (0.68, 950.0, 0.45),   # Stage 2 (Wave 6, ~Day 52 / 54% prog): wr>=68% & col>=950 (or 45% budget) -> Stage 3 (Full!)
    }
    stage_transitions: List[Dict[str, object]] = []
    fm_p_econ = 0.0
    if econ_st == 3:
        fm_p_econ = max(0.0, min(1.0, float(cfg.wave_fullmatch_prob)))
        s1_p = max(0.0, min(float(cfg.stage1_mix_prob), 1.0 - fm_p_econ))
        s2_p = max(0.0, min(float(cfg.stage2_mix_prob), 1.0 - fm_p_econ - s1_p))
        s3_p = max(0.0, 1.0 - fm_p_econ - s1_p - s2_p)
        env.set_wave_stage(
            0 if fm_p_econ >= 0.999 else 3,
            lookahead_prob=0.0,
            fullmatch_prob=fm_p_econ,
            milestone_shaping=True,
            pure_outcome_rewards=False,
            econ_focus_stage=3,
            stage1_mix_prob=s1_p,
            stage2_mix_prob=s2_p,
            stage3_mix_prob=s3_p,
            tech_shaping_scale=cfg.tech_shaping_scale,
        )
        print(
            f"[4-PhaseParallel] Mix: {int(round(s1_p*100))}% S1(D20 Econ) / {int(round(s2_p*100))}% S2(D50 Expand) / "
            f"{int(round(s3_p*100))}% S3(D70 Army) / {int(round(fm_p_econ*100))}% FullMatch(73d+) "
            f"(coop={cfg.coop_interference}, critic_warmup={cfg.critic_warmup_updates}, kl={cfg.macro_kl_coef:.4f})",
            flush=True,
        )
    elif econ_st == 2:
        fm_p_econ = max(0.0, min(1.0, float(cfg.wave_fullmatch_prob)))
        s1_p = max(0.0, min(float(cfg.stage1_mix_prob), 1.0 - fm_p_econ))
        s2_p = max(0.0, 1.0 - s1_p - fm_p_econ)
        env.set_wave_stage(
            0 if fm_p_econ >= 0.999 else 2,
            lookahead_prob=0.0,
            fullmatch_prob=fm_p_econ,
            milestone_shaping=True,
            pure_outcome_rewards=False,
            econ_focus_stage=2,
            stage1_mix_prob=s1_p,
            tech_shaping_scale=cfg.tech_shaping_scale,
        )
        print(
            f"[Stage12EconDefFocus] Mix: {int(round(s1_p*100))}% Stage1(W2) / {int(round(s2_p*100))}% Stage2(W6) / "
            f"{int(round(fm_p_econ*100))}% FullMatch (honest 48h wave warn, smooth FM survival curve, "
            f"coop={cfg.coop_interference}, critic_warmup={cfg.critic_warmup_updates}, kl={cfg.macro_kl_coef:.4f})",
            flush=True,
        )
    elif econ_st == 1:
        env.set_wave_stage(1, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=True, pure_outcome_rewards=False, econ_focus_stage=1)
        print(
            f"[Stage1EconFocus] Locked 100% Stage 1 (Wave 2 + 24h true terminal, exact 200G/11.2h vanilla economy), "
            f"coop={cfg.coop_interference}, critic_warmup={cfg.critic_warmup_updates}",
            flush=True,
        )
    elif cfg.wave_curriculum:
        env.set_wave_stage(
            cur_wave_stage,
            lookahead_prob=cfg.wave_lookahead_prob,
            fullmatch_prob=cfg.wave_fullmatch_prob,
            milestone_shaping=True,
            pure_outcome_rewards=cfg.pure_outcome_rewards,
        )
        cur_pct = int(round((1.0 - cfg.wave_fullmatch_prob - cfg.wave_lookahead_prob) * 100))
        print(
            f"[WaveCurriculum] Enabled: Stage {cur_wave_stage}/3 "
            f"({cur_pct}% cur-stage / {int(cfg.wave_lookahead_prob*100)}% next-stage / {int(cfg.wave_fullmatch_prob*100)}% full-match replay, "
            f"pure_outcome={cfg.pure_outcome_rewards}, bootstrapped_trunc=True)",
            flush=True,
        )
    elif cfg.milestone_shaping:
        env.set_wave_stage(0, lookahead_prob=0.0, fullmatch_prob=1.0, milestone_shaping=True, pure_outcome_rewards=cfg.pure_outcome_rewards)
        print(
            f"[FullMatchMode] 100% full-match episodes (no early-wave truncation), "
            f"milestone_shaping=True, pure_outcome={cfg.pure_outcome_rewards}, critic_warmup={cfg.critic_warmup_updates}",
            flush=True,
        )

    env.set_phase2_options(
        shaping_alpha=cfg.shaping_alpha_start,
        midgame_fork_prob=cfg.midgame_fork_prob,
        map_group_size=cfg.map_group_size,
        midgame_fork_min_hour=cfg.midgame_fork_min_hour,
        dynamic_trunc_bootstrap=cfg.dynamic_trunc_bootstrap,
        phase_horizon_jitter=cfg.phase_horizon_jitter,
        contrastive_threat_mix=cfg.contrastive_threat_mix,
        wood_tesla_aug_prob=cfg.wood_tesla_aug_prob,
    )
    env.set_curriculum_difficulty(0.95 if (cfg.dynamic_trunc_bootstrap and cfg.contrastive_threat_mix) else (0.85 if (has_init and not cfg.bc_rewarm_on_init) else 0.60), strictness=cfg.strictness_start)
    obs = env.reset()
    # Stationary FullMatch Arena Staggering: when training 100% FullMatch (`wave_fullmatch_prob >= 0.80`) with
    # `critic_warmup_updates > 0`, desynchronize the B arenas into 4 equal age cohorts (`0 / 1 / 2 / 3 x stag_len`
    # steps) BEFORE CriticWarmup 1 so Critic immediately observes the true stationary Day 0..Day 80+ return
    # distribution (eliminating the 5.7x non-stationary V/Ret bootstrap drift across PPO updates 5..16!).
    if float(cfg.wave_fullmatch_prob) >= 0.80 and cfg.critic_warmup_updates > 0 and (not cfg.freeze_base_macro_actions) and B >= 16:
        t_stag = time.perf_counter()
        stag_len = min(H, 240)
        policy.eval()
        with torch.no_grad():
            for seg_k in range(3):
                for _st in range(stag_len):
                    sa, stg, _, _ = policy.act_batch(obs, deterministic=False)
                    obs, _sr, s_done, _si = env.step(sa, stg)
                    if s_done.any():
                        obs = env.reset(s_done)
                # Reset the later cohorts so surviving cohorts sit at 3x / 2x / 1x / 0x `stag_len`
                cut_b = ((seg_k + 1) * B) // 4
                rst_m = torch.arange(B, device=dev) >= cut_b
                obs = env.reset(rst_m)
        policy.train()
        print(
            f"[StationaryStagger] Desynchronized {B} FullMatch arenas (3 x {stag_len} steps in "
            f"{time.perf_counter()-t_stag:.1f}s): mean_h={float(env.hour.float().mean().item()):.0f}, "
            f"p90_h={float(torch.quantile(env.hour.float(), 0.90).item()):.0f}, max_h={int(env.hour.max().item())}",
            flush=True,
        )
    total_env_steps = 0
    use_dual_win = float(cfg.dual_win_critic_coef) > 0.0
    # Under `dynamic_trunc_bootstrap=True`, ALL truncated slices share ONE unified FullMatch Critic (`V_FM` / `V_win_FM`)
    # so D14..D74 truncations bootstrap cleanly into exact 80-day colony value instead of isolated phase horizons!
    use_phase_critic = (econ_st >= 3) and (not cfg.dynamic_trunc_bootstrap)
    use_aux_risk = float(cfg.aux_risk_coef) > 0.0
    use_aux_feas = float(cfg.aux_feas_coef) > 0.0
    use_aux = use_aux_risk or use_aux_feas
    if use_phase_critic:
        print(
            f"[AsymmetricPhaseCritic] Enabled 4-phase privileged critic (FM/S1/S2/S3) + per-phase advantage normalization "
            f"(horizon_jitter={cfg.phase_horizon_jitter}, contrastive_threat={cfg.contrastive_threat_mix}, "
            f"aux_risk={cfg.aux_risk_coef:.2f}, aux_feas={cfg.aux_feas_coef:.2f})",
            flush=True,
        )
    elif cfg.dynamic_trunc_bootstrap:
        print(
            f"[DynamicTruncBootstrap] Unified FullMatch Critic V_FM across randomized S1..S3 truncations "
            f"(contrastive_threat={cfg.contrastive_threat_mix}, aux_risk={cfg.aux_risk_coef:.2f}, aux_feas={cfg.aux_feas_coef:.2f})",
            flush=True,
        )
    if (
        cfg.shaping_alpha_start < 0.999
        or cfg.shaping_alpha_end < 0.999
        or cfg.midgame_fork_prob > 0.0
        or cfg.map_group_size > 1
        or cfg.group_adv_coef > 0.0
        or use_dual_win
    ):
        print(
            f"[Phase2Opts] alpha={cfg.shaping_alpha_start:.2f}->{cfg.shaping_alpha_end:.2f}, "
            f"midgame_fork={cfg.midgame_fork_prob:.2f}(h>={cfg.midgame_fork_min_hour}), map_G={cfg.map_group_size}, "
            f"grp_adv={cfg.group_adv_coef:.2f}, dual_win={cfg.dual_win_critic_coef:.2f}",
            flush=True,
        )

    # Pre-allocate ALL rollout buffers ONCE outside the update loop (eliminates ~1.15 GB duplicate buffer
    # overlap when flattened f_* views hold the previous update's tensors alive, and prevents CUDA fragmentation!)
    b_grid = torch.zeros((H, B, MAP_GRID_CHANNELS, MAP_GRID_RES, MAP_GRID_RES), dtype=torch.uint8, device=dev)
    b_g = torch.empty((H, B, GLOBAL_FEAT_DIM), dtype=torch.float32, device=dev)
    b_r = torch.empty((H, B, 36, REGION_FEAT_DIM), dtype=torch.float32, device=dev)
    b_c = torch.empty((H, B, 64, CHOKE_FEAT_DIM), dtype=torch.float32, device=dev)
    b_e = torch.empty((H, B, 64, 2), dtype=torch.long, device=dev)
    b_am = torch.empty((H, B, NUM_MACRO_ACTIONS), dtype=torch.bool, device=dev)
    b_tm = torch.empty((H, B, NUM_MACRO_ACTIONS, 100), dtype=torch.bool, device=dev)
    b_act = torch.empty((H, B), dtype=torch.long, device=dev)
    b_tgt = torch.empty((H, B), dtype=torch.long, device=dev)
    b_logp = torch.empty((H, B), dtype=torch.float32, device=dev)
    b_val = torch.empty((H, B), dtype=torch.float32, device=dev)
    b_rew = torch.empty((H, B), dtype=torch.float32, device=dev)
    b_done = torch.empty((H, B), dtype=torch.float32, device=dev)
    b_dh = torch.empty((H, B), dtype=torch.float32, device=dev)
    b_trunc = torch.zeros((H, B), dtype=torch.bool, device=dev)
    b_trunc_val = torch.zeros((H, B), dtype=torch.float32, device=dev)
    b_map = torch.empty((H, B), dtype=torch.long, device=dev)
    b_pcap = torch.empty((H, B), dtype=torch.long, device=dev)
    b_hour = torch.empty((H, B), dtype=torch.long, device=dev)
    b_wval = torch.zeros((H, B), dtype=torch.float32, device=dev) if use_dual_win else None
    b_wrew = torch.zeros((H, B), dtype=torch.float32, device=dev) if use_dual_win else None
    b_wtrunc_val = torch.zeros((H, B), dtype=torch.float32, device=dev) if use_dual_win else None
    b_breach_ev = torch.zeros((H, B), dtype=torch.float32, device=dev) if use_aux_risk else None
    b_reg_feas = torch.zeros((H, B, 36), dtype=torch.float32, device=dev) if use_aux_feas else None
    b_reg_val = torch.zeros((H, B, 36), dtype=torch.float32, device=dev) if use_aux_feas else None

    for upd in range(cfg.ppo_updates):
        if fcp_pool is not None and upd > 0 and (upd % 12) == 0:
            fcp_pool.sync_selfplay_weights(policy)

        in_critic_warmup = upd < cfg.critic_warmup_updates
        for name, p in policy.named_parameters():
            is_crit_p = (
                name.startswith("value_head.")
                or (use_phase_critic and name.startswith("phase_value_head."))
                or (use_dual_win and (name.startswith("win_value_head.") or (use_phase_critic and name.startswith("phase_win_head."))))
                or (use_aux_risk and name.startswith("aux_risk_head."))
                or (use_aux_feas and name.startswith("aux_reg_feas_head."))
            )
            if in_critic_warmup:
                p.requires_grad = is_crit_p
            elif orig_base_slices is not None:
                p.requires_grad = (
                    is_crit_p
                    or name.startswith("action_head.2.")
                    or name.startswith("action_query_proj.")
                    or name.startswith("global_action_skip.")
                )
            elif orig_terrain_slices is not None:
                p.requires_grad = is_crit_p or _is_terrain_adapter_param(name)
            else:
                p.requires_grad = True

        frac = upd / max(1, cfg.ppo_updates - 1)
        cw = max(0, int(cfg.critic_warmup_updates))
        alpha_frac = 0.0 if upd < cw else ((upd - cw) / max(1, cfg.ppo_updates - 1 - cw))
        cur_alpha = float(cfg.shaping_alpha_start) + (float(cfg.shaping_alpha_end) - float(cfg.shaping_alpha_start)) * alpha_frac
        env.set_phase2_options(shaping_alpha=cur_alpha)
        cur_strict = cfg.strictness_start + (cfg.strictness_end - cfg.strictness_start) * min(1.0, frac / 0.35)
        if cfg.dynamic_trunc_bootstrap:
            # v39c Observable Threat Curriculum: when `contrastive_threat_mix=True`, every batch already stratifies
            # observable `pop_scale` (`1.0 .. 1.8`) & `noise_mul` (`1.0 .. 1.3`) visible in `global_feat`, so keep
            # `difficulty_scale` steady (`0.95 -> 1.00`) to avoid hidden non-stationarity & V-bootstrap inflation!
            if cfg.contrastive_threat_mix:
                diff_raw = 0.95 if frac < 0.70 else 1.00
            else:
                diff_raw = 0.75 if frac < 0.30 else (0.90 if frac < 0.70 else 1.00)
            diff = min(float(cfg.max_train_diff), diff_raw)
        elif has_init and (not cfg.bc_rewarm_on_init) and cfg.strictness_start >= 0.99:
            if econ_st == 3 or (econ_st == 2 and (fm_p_econ >= 0.45 or cfg.stage1_mix_prob <= 0.01)):
                # Smooth non-oscillating difficulty progression capped at `cfg.max_train_diff`
                # (Fixes `fm_p_econ=0.35 < 0.45` silently falling into `upd % 5` sawtooth `0.55 <-> 1.00`!)
                if cfg.contrastive_threat_mix:
                    diff_raw = 0.90 if frac < 0.25 else (0.95 if frac < 0.60 else 1.00)
                else:
                    diff_raw = 0.85 if frac < 0.15 else (0.95 if frac < 0.40 else (1.05 if frac < 0.70 else 1.15))
                diff = min(float(cfg.max_train_diff), diff_raw)
            elif econ_st == 1:
                # Smooth monotonic Stage-1 transfer ramp onto v14 2D spatial physics (`0.75 -> 1.00`, zero critic oscillation)
                diff = min(float(cfg.max_train_diff), 0.75 if frac < 0.25 else (0.88 if frac < 0.55 else (0.95 if frac < 0.80 else 1.00)))
            elif econ_st == 2 and cfg.stage1_mix_prob > 0.01:
                # Smooth monotonic Stage-1+2 transfer ramp (ideal for adapting legacy checkpoints to v14 2D spatial physics)
                diff = min(float(cfg.max_train_diff), 0.70 if frac < 0.25 else (0.85 if frac < 0.55 else (0.95 if frac < 0.80 else 1.00)))
            else:
                # Pure continuation mode: continuously mix Standard / Hard / Extreme tiers capped by `max_train_diff`
                slot5 = upd % 5
                diff_raw = 0.55 if slot5 == 0 else (0.85 if slot5 in (1, 2) else 1.15)
                diff = min(float(cfg.max_train_diff), diff_raw)
        else:
            if frac < 0.20:
                diff = min(float(cfg.max_train_diff), 0.55)
            elif frac < 0.60:
                diff = min(float(cfg.max_train_diff), 0.85)
            else:
                diff = min(float(cfg.max_train_diff), 1.15 if (upd % 3 != 0) else 0.65)
        env.set_curriculum_difficulty(diff, strictness=cur_strict)

        b_trunc.zero_()
        b_trunc_val.zero_()
        if use_dual_win:
            if b_wval is not None:
                b_wval.zero_()
            if b_wrew is not None:
                b_wrew.zero_()
            if b_wtrunc_val is not None:
                b_wtrunc_val.zero_()

        cur_ent = float(cfg.ent_coef) * (0.25 + 0.75 * (1.0 - frac))
        kl_min_ratio = 0.50 if cfg.kl_uniform else (0.55 if cfg.kl_anchor_after_wakeup else 0.15)
        cur_kl = float(cfg.macro_kl_coef) * (kl_min_ratio + (1.0 - kl_min_ratio) * (1.0 - frac)) if ref_policy is not None else 0.0
        cur_eps = (
            float(cfg.action_eps_start) * (0.10 + 0.90 * (1.0 - frac))
            if (cfg.action_eps_start > 0.0 and not in_critic_warmup)
            else 0.0
        )

        wins_this_rollout: List[float] = []
        b_arange = torch.arange(B, device=dev)
        for t in range(H):
            b_g[t] = obs.global_feat
            b_r[t] = obs.region_feat
            b_c[t] = obs.choke_feat
            b_e[t] = obs.choke_edges
            b_am[t] = obs.action_mask
            b_tm[t] = obs.target_mask
            b_map[t] = env.map_idx
            b_pcap[t] = env.ep_phase_cap
            b_hour[t] = env.hour
            if use_aux_feas and b_reg_feas is not None and b_reg_val is not None:
                b_reg_feas[t] = env.compute_privileged_region_feasibility()
                b_reg_val[t] = env.reg_valid.float()
            if obs.map_grid is not None:
                b_grid[t] = (obs.map_grid.clamp(0.0, 1.0) * 255.0).to(torch.uint8)
            else:
                b_grid[t].zero_()

            with torch.no_grad(), torch.amp.autocast(device_type=dev.type, dtype=torch.bfloat16, enabled=use_bf16):
                if cur_eps > 0.0 or use_dual_win or use_phase_critic:
                    al, tl, val, ctx_t = policy.forward_with_ctx(
                        obs.global_feat, obs.region_feat, obs.choke_feat, obs.choke_edges, obs.action_mask, obs.target_mask, obs.map_grid
                    )
                    if use_phase_critic:
                        val_p, wval_p = policy.predict_phase_values_from_ctx(ctx_t, env.ep_phase_cap)
                        val = val_p
                        if use_dual_win and b_wval is not None:
                            b_wval[t] = wval_p.float()
                    elif use_dual_win and b_wval is not None:
                        b_wval[t] = policy.predict_win_value_from_ctx(ctx_t).float()
                    if cur_eps > 0.0:
                        p_pi = torch.softmax(al.float(), dim=-1)
                        am_f = obs.action_mask.float()
                        k_leg = am_f.sum(dim=-1, keepdim=True).clamp(min=1.0)
                        mu_act = (1.0 - cur_eps) * p_pi + cur_eps * (am_f / k_leg)
                        act_id = torch.distributions.Categorical(probs=mu_act).sample()
                        sel_tl = tl[b_arange, act_id].float()
                        tgt_dist = torch.distributions.Categorical(logits=sel_tl)
                        tgt_id = tgt_dist.sample()
                        logp = mu_act[b_arange, act_id].clamp(min=1e-8).log() + tgt_dist.log_prob(tgt_id)
                    else:
                        act_lp = F.log_softmax(al.float(), dim=-1)
                        act_id = torch.multinomial(act_lp.exp(), num_samples=1).squeeze(-1)
                        sel_tl = tl[b_arange, act_id].float()
                        tgt_lp = F.log_softmax(sel_tl, dim=-1)
                        tgt_id = torch.multinomial(tgt_lp.exp(), num_samples=1).squeeze(-1)
                        logp = act_lp[b_arange, act_id] + tgt_lp[b_arange, tgt_id]
                else:
                    act_id, tgt_id, logp, val = policy.act_batch(obs, deterministic=False)
            b_act[t] = act_id
            b_tgt[t] = tgt_id
            b_logp[t] = logp.float()
            b_val[t] = val.float()

            prev_h_roll = env.hour.clone()
            obs, rew, done, info = env.step(act_id, tgt_id)
            b_dh[t] = (env.hour - prev_h_roll).float().clamp(min=0.0)
            b_rew[t] = rew
            b_done[t] = done.float()
            if use_aux_risk and b_breach_ev is not None:
                be_t = info.get("breach_event")
                b_breach_ev[t] = be_t.float() if be_t is not None else 0.0
            total_env_steps += B
            if info["done_count"] > 0:
                wins_this_rollout.append(info["win_rate"])
            # Partial-episode bootstrapping (Pardo et al. 2018): evaluate V(s_{t+1}) BEFORE reset on truncated exits
            trunc = info.get("truncated")
            if use_dual_win and b_wrew is not None:
                is_true_done = done & (~trunc if trunc is not None else torch.ones_like(done))
                b_wrew[t] = (is_true_done & env.won).float()
            if trunc is not None and trunc.any():
                t_idx = torch.nonzero(trunc, as_tuple=False).squeeze(-1)
                t_mg = obs.map_grid[t_idx] if obs.map_grid is not None else None
                with torch.no_grad(), torch.amp.autocast(device_type=dev.type, dtype=torch.bfloat16, enabled=use_bf16):
                    if use_phase_critic:
                        _, _, _, t_ctx = policy.forward_with_ctx(
                            obs.global_feat[t_idx],
                            obs.region_feat[t_idx],
                            obs.choke_feat[t_idx],
                            obs.choke_edges[t_idx],
                            obs.action_mask[t_idx],
                            obs.target_mask[t_idx],
                            t_mg,
                        )
                        tv, twv = policy.predict_phase_values_from_ctx(t_ctx, env.ep_phase_cap[t_idx])
                        if use_dual_win and b_wtrunc_val is not None:
                            b_wtrunc_val[t, t_idx] = twv.float()
                    elif use_dual_win and b_wtrunc_val is not None:
                        _, _, tv, twv = policy.forward_dual_values(
                            obs.global_feat[t_idx],
                            obs.region_feat[t_idx],
                            obs.choke_feat[t_idx],
                            obs.choke_edges[t_idx],
                            obs.action_mask[t_idx],
                            obs.target_mask[t_idx],
                            t_mg,
                        )
                        b_wtrunc_val[t, t_idx] = twv.float()
                    else:
                        _, _, tv = policy(
                            obs.global_feat[t_idx],
                            obs.region_feat[t_idx],
                            obs.choke_feat[t_idx],
                            obs.choke_edges[t_idx],
                            obs.action_mask[t_idx],
                            obs.target_mask[t_idx],
                            t_mg,
                        )
                b_trunc[t, t_idx] = True
                b_trunc_val[t, t_idx] = tv.float()
            if done.any():
                obs = env.reset(done)

        with torch.no_grad():
            if use_phase_critic:
                _, _, _, n_ctx = policy.forward_with_ctx(
                    obs.global_feat,
                    obs.region_feat,
                    obs.choke_feat,
                    obs.choke_edges,
                    obs.action_mask,
                    obs.target_mask,
                    obs.map_grid,
                )
                nv_p, nwv_p = policy.predict_phase_values_from_ctx(n_ctx, env.ep_phase_cap)
                next_val = nv_p.float()
                next_wval = nwv_p.float() if use_dual_win else None
            elif use_dual_win:
                _, _, next_val, next_wval = policy.forward_dual_values(
                    obs.global_feat,
                    obs.region_feat,
                    obs.choke_feat,
                    obs.choke_edges,
                    obs.action_mask,
                    obs.target_mask,
                    obs.map_grid,
                )
                next_val = next_val.float()
                next_wval = next_wval.float()
            else:
                _, _, next_val = policy(
                    obs.global_feat,
                    obs.region_feat,
                    obs.choke_feat,
                    obs.choke_edges,
                    obs.action_mask,
                    obs.target_mask,
                    obs.map_grid,
                )
                next_wval = None
            adv = torch.zeros_like(b_rew)
            last_gae = torch.zeros(B, dtype=torch.float32, device=dev)
            gamma_f = float(cfg.gamma)
            for t in reversed(range(H)):
                nv = next_val if t == H - 1 else b_val[t + 1]
                is_trunc = b_trunc[t]
                boot_nv = torch.where(is_trunc, b_trunc_val[t], nv)
                td_non_term = torch.where(is_trunc, torch.ones_like(b_done[t]), 1.0 - b_done[t])
                gae_non_term = 1.0 - b_done[t]
                # Exact Semi-MDP continuous-time discounting: gamma_t = gamma^(dt_h / 4.0)
                # - 0h instant commands pay ZERO discount tax (gamma_t = 1.0), eliminating the Wait-spam bias!
                # - 1h wave wakeups and 4h peacetime Waits stay 100% time-invariant over the full 80-day horizon!
                step_gamma = torch.pow(torch.full_like(b_dh[t], gamma_f), b_dh[t] * 0.25)
                step_lam = torch.pow(torch.full_like(b_dh[t], float(cfg.gae_lambda)), torch.clamp(b_dh[t] * 0.25, min=0.05))
                delta = b_rew[t] + step_gamma * boot_nv * td_non_term - b_val[t]
                last_gae = delta + step_gamma * step_lam * gae_non_term * last_gae
                adv[t] = last_gae
            ret = adv + b_val

            wadv = None
            wret = None
            if use_dual_win and b_wval is not None and b_wrew is not None and b_wtrunc_val is not None and next_wval is not None:
                wadv = torch.zeros_like(b_wrew)
                last_wgae = torch.zeros(B, dtype=torch.float32, device=dev)
                gamma_w = max(float(cfg.gamma), 0.996)
                for t in reversed(range(H)):
                    wnv = next_wval if t == H - 1 else b_wval[t + 1]
                    is_trunc = b_trunc[t]
                    boot_wnv = torch.where(is_trunc, b_wtrunc_val[t], wnv)
                    td_non_term = torch.where(is_trunc, torch.ones_like(b_done[t]), 1.0 - b_done[t])
                    gae_non_term = 1.0 - b_done[t]
                    step_gamma_w = torch.pow(torch.full_like(b_dh[t], gamma_w), b_dh[t] * 0.25)
                    step_lam_w = torch.pow(torch.full_like(b_dh[t], float(cfg.gae_lambda)), torch.clamp(b_dh[t] * 0.25, min=0.05))
                    wdelta = b_wrew[t] + step_gamma_w * boot_wnv * td_non_term - b_wval[t]
                    last_wgae = wdelta + step_gamma_w * step_lam_w * gae_non_term * last_wgae
                    wadv[t] = last_wgae
                wret = wadv + b_wval

            # Per-(map_idx, phase_cap) Group Relative Advantage baseline subtraction (eliminates easy-vs-brutal seed variance)
            if float(cfg.group_adv_coef) > 0.0:
                n_buckets = max(1, int(env.corpus_size)) * 4
                b_key = (b_map.clamp(0, env.corpus_size - 1) * 4 + b_pcap.clamp(0, 3)).reshape(-1)
                flat_a = adv.reshape(-1)
                b_cnt = torch.zeros(n_buckets, dtype=torch.float32, device=dev)
                b_sum = torch.zeros(n_buckets, dtype=torch.float32, device=dev)
                b_cnt.scatter_add_(0, b_key, torch.ones_like(flat_a))
                b_sum.scatter_add_(0, b_key, flat_a)
                b_mean = b_sum / b_cnt.clamp(min=1.0)
                min_grp_steps = float(max(32, 2 * H))
                has_peer = (b_cnt[b_key] >= min_grp_steps).float()
                g_coef = float(min(0.80, max(0.0, cfg.group_adv_coef)))
                adv = (flat_a - g_coef * has_peer * b_mean[b_key]).reshape(H, B)
                if wadv is not None:
                    flat_wa = wadv.reshape(-1)
                    wb_sum = torch.zeros(n_buckets, dtype=torch.float32, device=dev)
                    wb_sum.scatter_add_(0, b_key, flat_wa)
                    wb_mean = wb_sum / b_cnt.clamp(min=1.0)
                    wadv = (flat_wa - g_coef * has_peer * wb_mean[b_key]).reshape(H, B)

        # Compute exact forward-12h real breach/leak/defeat labels `[H, B]` (masking right-censored rollout tail!)
        f_breach_12h = None
        f_breach_valid = None
        if use_aux_risk and b_breach_ev is not None:
            b_br12 = torch.zeros((H, B), dtype=torch.float32, device=dev)
            b_brv = torch.zeros((H, B), dtype=torch.float32, device=dev)
            hrs_to_br = torch.full((B,), 1e6, dtype=torch.float32, device=dev)
            hrs_to_tail = torch.zeros((B,), dtype=torch.float32, device=dev)
            seen_done = torch.zeros((B,), dtype=torch.bool, device=dev)
            for t in reversed(range(H)):
                d_t = b_done[t] > 0.5
                hrs_to_br = torch.where(d_t, torch.full_like(hrs_to_br, 1e6), hrs_to_br)
                hrs_to_tail = torch.where(d_t, torch.zeros_like(hrs_to_tail), hrs_to_tail)
                seen_done = seen_done | d_t
                ev_t = b_breach_ev[t] > 0.5
                hrs_to_br = torch.where(ev_t, torch.zeros_like(hrs_to_br), hrs_to_br + b_dh[t])
                hrs_to_tail = hrs_to_tail + b_dh[t]
                b_br12[t] = (hrs_to_br <= 12.0).float()
                b_brv[t] = ((hrs_to_br <= 12.0) | (hrs_to_tail >= 12.0) | seen_done).float()
            f_breach_12h = b_br12.reshape(H * B)
            f_breach_valid = b_brv.reshape(H * B)
        f_reg_feas = b_reg_feas.reshape(H * B, 36) if (use_aux_feas and b_reg_feas is not None) else None
        f_reg_val = b_reg_val.reshape(H * B, 36) if (use_aux_feas and b_reg_val is not None) else None

        # Flatten [H * B]
        N = H * B
        f_g = b_g.reshape(N, GLOBAL_FEAT_DIM)
        f_r = b_r.reshape(N, 36, REGION_FEAT_DIM)
        f_c = b_c.reshape(N, 64, CHOKE_FEAT_DIM)
        f_e = b_e.reshape(N, 64, 2)
        f_am = b_am.reshape(N, NUM_MACRO_ACTIONS)
        f_tm = b_tm.reshape(N, NUM_MACRO_ACTIONS, 100)
        f_grid = b_grid.reshape(N, MAP_GRID_CHANNELS, MAP_GRID_RES, MAP_GRID_RES)
        f_act = b_act.reshape(N)
        f_tgt = b_tgt.reshape(N)
        f_old_logp = b_logp.reshape(N)
        f_pcap = b_pcap.reshape(N)
        f_hour = b_hour.reshape(N)
        f_dh = b_dh.reshape(N)
        f_adv = adv.reshape(N)
        if use_phase_critic:
            # Per-phase advantage standardization: keeps each phase (FM/S1/S2/S3) zero-mean unit-variance
            # so dense S1 D0-D20 rewards cannot distort FM/S2/S3 advantage scale or sign!
            f_adv_norm = torch.empty_like(f_adv)
            g_mean = f_adv.mean()
            g_std = f_adv.std() + 1e-8
            for pc_i in range(4):
                pm = f_pcap == pc_i
                n_pm = int(pm.sum().item())
                if n_pm >= 32:
                    sub_a = f_adv[pm]
                    f_adv_norm[pm] = (sub_a - sub_a.mean()) / (sub_a.std() + 1e-8)
                elif n_pm > 0:
                    f_adv_norm[pm] = (f_adv[pm] - g_mean) / g_std
            f_adv = f_adv_norm
        else:
            # Unbiased state-conditioned hour-bucket baseline centering (`E_a[b(s) grad log pi(a|s)] == 0`):
            # Prevents any residual TD lag between Day 0..15 openings and Day 40..80 late-game states from
            # shifting all opening actions negative and rewarding late-game Wait_SaveGold!
            h_edges = (0, 120, 240, 480, 720, 1200, 999999)
            f_adv_c = f_adv.clone()
            for hi in range(len(h_edges) - 1):
                hm = (f_hour >= h_edges[hi]) & (f_hour < h_edges[hi + 1])
                if int(hm.sum().item()) >= 64:
                    f_adv_c[hm] = f_adv_c[hm] - f_adv_c[hm].mean()
            f_adv = (f_adv_c - f_adv_c.mean()) / (f_adv_c.std() + 1e-8)
        f_ret = ret.reshape(N)
        f_wret = wret.reshape(N) if wret is not None else None
        has_real_wins = (b_wrew is not None) and (float(b_wrew.sum().item()) >= 1.0)
        if use_dual_win and wadv is not None and has_real_wins:
            f_wadv = wadv.reshape(N)
            wc = float(min(0.80, max(0.0, cfg.dual_win_critic_coef)))
            if use_phase_critic:
                f_wadv_n = torch.zeros_like(f_wadv)
                any_w_sig = False
                for pc_i in range(4):
                    pm = f_pcap == pc_i
                    if int(pm.sum().item()) >= 32:
                        sub_w = f_wadv[pm]
                        sw_std = float(sub_w.std().item())
                        if sw_std > 1e-4:
                            f_wadv_n[pm] = (sub_w - sub_w.mean()) / (sw_std + 1e-8)
                            any_w_sig = True
                if any_w_sig:
                    f_adv = (1.0 - wc) * f_adv + wc * f_wadv_n
                    f_adv = (f_adv - f_adv.mean()) / (f_adv.std() + 1e-8)
            else:
                w_std = float(f_wadv.std().item())
                if w_std > 1e-6:
                    f_wadv_n = (f_wadv - f_wadv.mean()) / (w_std + 1e-8)
                    f_adv = (1.0 - wc) * f_adv + wc * f_wadv_n
                    f_adv = (f_adv - f_adv.mean()) / (f_adv.std() + 1e-8)

        pg_loss_val = 0.0
        vf_loss_val = 0.0
        aux_r_loss_val = 0.0
        aux_f_loss_val = 0.0
        ev_roll = 1.0 - float(((ret - b_val).var() / (ret.var() + 1e-8)).item())
        ev_phase_str = ""
        if use_phase_critic:
            ev_parts: List[str] = []
            for pc_i, pc_nm in ((0, "FM"), (1, "S1"), (2, "S2"), (3, "S3")):
                pm = f_pcap == pc_i
                if int(pm.sum().item()) >= 32:
                    r_p = f_ret[pm]
                    v_p = b_val.reshape(N)[pm]
                    ev_p = 1.0 - float(((r_p - v_p).var() / (r_p.var() + 1e-8)).item())
                    ev_parts.append(f"{pc_nm}:{ev_p:.2f}")
            if ev_parts:
                ev_phase_str = f" [{','.join(ev_parts)}]"
        val_mean_roll = float(b_val.mean().item())
        ret_mean_roll = float(ret.mean().item())
        wait_pct_roll = float((b_act == 2).float().mean().item()) * 100.0
        ep_kls: List[float] = []
        ep_clips: List[float] = []
        ep_ents: List[float] = []
        use_kl = (cur_kl > 0.0) and (ref_policy is not None) and (not in_critic_warmup)
        n_ppo_ep = 6 if in_critic_warmup else int(cfg.ppo_epochs)
        mb_sz_eff = min(2048, int(cfg.ppo_minibatch_size)) if in_critic_warmup else int(cfg.ppo_minibatch_size)
        # Micro-batch gradient accumulation cap (1024 samples per forward/backward chunk):
        # 100% mathematically identical gradient to mb_sz_eff=4096 while cutting peak activation VRAM by 4x (-2.4 GB),
        # preventing Windows WDDM Shared GPU Memory PCIe spillover on 12 GB GPUs!
        micro_cap = 1024
        use_c_opt = in_critic_warmup and (critic_opt is not None)
        active_opt = critic_opt if use_c_opt else ppo_opt
        for _ep_i in range(n_ppo_ep):
            perm = torch.randperm(N, device=dev)
            this_ep_kls: List[float] = []
            for start in range(0, N, mb_sz_eff):
                mb_full = perm[start : start + mb_sz_eff]
                mb_n = int(mb_full.numel())
                if mb_n == 0:
                    continue
                active_opt.zero_grad(set_to_none=True)
                mb_pg_acc = 0.0
                mb_vf_acc = 0.0
                mb_ar_acc = 0.0
                mb_af_acc = 0.0
                mb_ak_acc = 0.0
                mb_cl_acc = 0.0
                mb_en_acc = 0.0
                for sub_off in range(0, mb_n, micro_cap):
                    mb = mb_full[sub_off : sub_off + micro_cap]
                    sub_w = float(mb.numel()) / float(mb_n)
                    mb_grid = f_grid[mb].float() * (1.0 / 255.0)
                    mb_risk_logit = None
                    mb_feas_logit = None
                    if use_kl or use_dual_win or use_phase_critic or use_aux:
                        with torch.amp.autocast(device_type=dev.type, dtype=torch.bfloat16, enabled=use_bf16):
                            if use_aux:
                                act_logits, tgt_logits, raw_val_a, mb_ctx, mb_risk_logit, mb_feas_logit = policy.forward_with_aux(
                                    f_g[mb], f_r[mb], f_c[mb], f_e[mb], f_am[mb], f_tm[mb], mb_grid
                                )
                                if use_phase_critic:
                                    new_val, new_wval_p = policy.predict_phase_values_from_ctx(mb_ctx, f_pcap[mb])
                                    new_wval = new_wval_p if use_dual_win else None
                                else:
                                    new_val = raw_val_a
                                    new_wval = policy.predict_win_value_from_ctx(mb_ctx) if use_dual_win else None
                            elif use_phase_critic:
                                act_logits, tgt_logits, _, mb_ctx = policy.forward_with_ctx(
                                    f_g[mb], f_r[mb], f_c[mb], f_e[mb], f_am[mb], f_tm[mb], mb_grid
                                )
                                new_val, new_wval_p = policy.predict_phase_values_from_ctx(mb_ctx, f_pcap[mb])
                                new_wval = new_wval_p if use_dual_win else None
                            elif use_dual_win:
                                act_logits, tgt_logits, new_val, new_wval = policy.forward_dual_values(
                                    f_g[mb], f_r[mb], f_c[mb], f_e[mb], f_am[mb], f_tm[mb], mb_grid
                                )
                            else:
                                act_logits, tgt_logits, new_val = policy(
                                    f_g[mb], f_r[mb], f_c[mb], f_e[mb], f_am[mb], f_tm[mb], mb_grid
                                )
                                new_wval = None
                            if use_kl:
                                with torch.no_grad():
                                    ref_act_logits, ref_tgt_logits, _ = ref_policy(
                                        f_g[mb], f_r[mb], f_c[mb], f_e[mb], f_am[mb], f_tm[mb], mb_grid
                                    )
                            else:
                                ref_act_logits = None
                                ref_tgt_logits = None
                        mb_am = f_am[mb]
                        b_mb = torch.arange(mb.numel(), device=dev)
                        act_logp_all = F.log_softmax(act_logits.float(), dim=-1)
                        act_p_all = act_logp_all.exp()
                        act_ent = -(act_p_all * torch.where(mb_am, act_logp_all, torch.zeros_like(act_logp_all))).sum(dim=-1)
                        chosen_tl = tgt_logits[b_mb, f_act[mb]].float()
                        chosen_tm = f_tm[mb][b_mb, f_act[mb]]
                        tgt_logp_all = F.log_softmax(chosen_tl, dim=-1)
                        tgt_p_all = tgt_logp_all.exp()
                        tgt_ent = -(tgt_p_all * torch.where(chosen_tm, tgt_logp_all, torch.zeros_like(tgt_logp_all))).sum(dim=-1)
                        new_logp = act_logp_all[b_mb, f_act[mb]] + tgt_logp_all[b_mb, f_tgt[mb]]
                        ent = act_ent + 0.5 * tgt_ent
                        new_val = new_val.float()
                        if use_kl and ref_act_logits is not None:
                            kl_act_m = mb_am & kl_keep_mask.unsqueeze(0)
                            kl_valid_row = kl_act_m.sum(dim=-1) >= 2
                            if kl_valid_row.any():
                                neg_inf = torch.full_like(act_logits.float(), -1e9)
                                sub_new = F.log_softmax(torch.where(kl_act_m, act_logits.float(), neg_inf), dim=-1)
                                sub_ref = F.log_softmax(torch.where(kl_act_m, ref_act_logits.float(), neg_inf), dim=-1)
                                sub_ref_p = torch.where(kl_act_m, sub_ref.exp(), torch.zeros_like(sub_ref))
                                kl_row = torch.where(kl_act_m, sub_ref_p * (sub_ref - sub_new), torch.zeros_like(sub_ref)).sum(dim=-1).clamp(min=0.0)
                                kl_loss = kl_row[kl_valid_row].mean()
                            else:
                                kl_loss = None
                            # Also anchor conditional spatial pointer distribution p(target | s, a) so new
                            # region/chokepoint features refine targeting smoothly without unpenalized pointer drift!
                            if ref_tgt_logits is not None:
                                chosen_ref_tl = ref_tgt_logits[b_mb, f_act[mb]].float()
                                tgt_valid_row = chosen_tm.sum(dim=-1) >= 2
                                if tgt_valid_row.any():
                                    neg_inf_t = torch.full_like(chosen_tl, -1e9)
                                    t_new = F.log_softmax(torch.where(chosen_tm, chosen_tl, neg_inf_t), dim=-1)
                                    t_ref = F.log_softmax(torch.where(chosen_tm, chosen_ref_tl, neg_inf_t), dim=-1)
                                    t_ref_p = torch.where(chosen_tm, t_ref.exp(), torch.zeros_like(t_ref))
                                    kl_t_row = torch.where(chosen_tm, t_ref_p * (t_ref - t_new), torch.zeros_like(t_ref)).sum(dim=-1).clamp(min=0.0)
                                    kl_tgt = kl_t_row[tgt_valid_row].mean()
                                    kl_loss = (kl_loss + 0.5 * kl_tgt) if kl_loss is not None else (0.5 * kl_tgt)
                        else:
                            kl_loss = None
                    else:
                        with torch.amp.autocast(device_type=dev.type, dtype=torch.bfloat16, enabled=use_bf16):
                            new_logp, ent, new_val = policy.evaluate_actions(
                                f_g[mb], f_r[mb], f_c[mb], f_e[mb], f_am[mb], f_tm[mb], f_act[mb], f_tgt[mb], mb_grid
                            )
                        new_logp = new_logp.float()
                        ent = ent.float()
                        new_val = new_val.float()
                        new_wval = None
                        kl_loss = None
                    ratio = (new_logp - f_old_logp[mb]).clamp(-10.0, 10.0).exp()
                    mb_adv = f_adv[mb]
                    pg1 = -mb_adv * ratio
                    pg2 = -mb_adv * torch.clamp(ratio, 1.0 - cfg.clip_coef, 1.0 + cfg.clip_coef)
                    pg_loss = torch.max(pg1, pg2).mean()
                    vf_loss = 0.5 * F.mse_loss(new_val, f_ret[mb])
                    if use_dual_win and new_wval is not None and f_wret is not None:
                        vf_loss = vf_loss + 0.5 * F.mse_loss(new_wval.float(), f_wret[mb])
                    aux_r_loss = torch.zeros((), dtype=torch.float32, device=dev)
                    if use_aux_risk and mb_risk_logit is not None and f_breach_12h is not None and f_breach_valid is not None:
                        bv_m = f_breach_valid[mb]
                        bv_sum = bv_m.sum().clamp(min=1.0)
                        per_r = F.binary_cross_entropy_with_logits(mb_risk_logit.float(), f_breach_12h[mb], reduction="none")
                        aux_r_loss = (per_r * bv_m).sum() / bv_sum
                    aux_f_loss = torch.zeros((), dtype=torch.float32, device=dev)
                    if use_aux_feas and mb_feas_logit is not None and f_reg_feas is not None and f_reg_val is not None:
                        rv_m = f_reg_val[mb]
                        rv_sum = rv_m.sum().clamp(min=1.0)
                        per_f = F.binary_cross_entropy_with_logits(mb_feas_logit.float(), f_reg_feas[mb], reduction="none")
                        aux_f_loss = (per_f * rv_m).sum() / rv_sum
                    aux_tot = float(cfg.aux_risk_coef) * aux_r_loss + float(cfg.aux_feas_coef) * aux_f_loss
                    if in_critic_warmup:
                        loss = cfg.vf_coef * vf_loss + aux_tot
                    else:
                        # Semi-MDP time-proportional entropy weighting: prevents 0h reversible toggles (e.g. vanilla 0h
                        # Pause/Resume_Facility or redundant Scout/Clear clicks) from multiplying entropy harvest 8x/hour!
                        ent_w = (f_dh[mb] / 4.0).clamp(min=0.25, max=1.0)
                        loss = pg_loss + cfg.vf_coef * vf_loss + aux_tot - cur_ent * (ent * ent_w).mean()
                        if kl_loss is not None:
                            loss = loss + cur_kl * kl_loss
                    (loss * sub_w).backward()
                    with torch.no_grad():
                        mb_pg_acc += float(pg_loss.item()) * sub_w
                        mb_vf_acc += float(vf_loss.item()) * sub_w
                        mb_ar_acc += float(aux_r_loss.item()) * sub_w
                        mb_af_acc += float(aux_f_loss.item()) * sub_w
                        mb_ak_acc += float(((ratio - 1.0) - (new_logp - f_old_logp[mb])).mean().item()) * sub_w
                        mb_cl_acc += float(((ratio - 1.0).abs() > cfg.clip_coef).float().mean().item()) * sub_w
                        mb_en_acc += float(ent.mean().item()) * sub_w

                if orig_base_slices is not None and not use_c_opt:
                    pd_f = policy.ptr_dim
                    if policy.action_head[2].weight.grad is not None:
                        policy.action_head[2].weight.grad[:30].zero_()
                    if policy.action_head[2].bias.grad is not None:
                        policy.action_head[2].bias.grad[:30].zero_()
                    if policy.action_query_proj.weight.grad is not None:
                        policy.action_query_proj.weight.grad[: 30 * pd_f].zero_()
                    if policy.action_query_proj.bias.grad is not None:
                        policy.action_query_proj.bias.grad[: 30 * pd_f].zero_()
                    if policy.global_action_skip[2].weight.grad is not None:
                        policy.global_action_skip[2].weight.grad[:30].zero_()
                    if policy.global_action_skip[2].bias.grad is not None:
                        policy.global_action_skip[2].bias.grad[:30].zero_()
                if orig_terrain_slices is not None and not use_c_opt:
                    if policy.region_proj[0].weight.grad is not None:
                        policy.region_proj[0].weight.grad[:, :32].zero_()
                    if policy.choke_proj[0].weight.grad is not None:
                        policy.choke_proj[0].weight.grad[:, :18].zero_()
                nn.utils.clip_grad_norm_(critic_params if use_c_opt else ppo_grad_params, cfg.max_grad_norm)
                active_opt.step()
                if orig_base_slices is not None and not use_c_opt:
                    pd_f = policy.ptr_dim
                    with torch.no_grad():
                        policy.action_head[2].weight.data[:30].copy_(orig_base_slices[0])
                        policy.action_head[2].bias.data[:30].copy_(orig_base_slices[1])
                        policy.action_query_proj.weight.data[: 30 * pd_f].copy_(orig_base_slices[2])
                        policy.action_query_proj.bias.data[: 30 * pd_f].copy_(orig_base_slices[3])
                        policy.global_action_skip[2].weight.data[:30].copy_(orig_base_slices[4])
                        policy.global_action_skip[2].bias.data[:30].copy_(orig_base_slices[5])
                if orig_terrain_slices is not None and not use_c_opt:
                    with torch.no_grad():
                        policy.region_proj[0].weight.data[:, :32].copy_(orig_terrain_slices[0])
                        policy.region_proj[0].bias.data.copy_(orig_terrain_slices[1])
                        policy.choke_proj[0].weight.data[:, :18].copy_(orig_terrain_slices[2])
                        policy.choke_proj[0].bias.data.copy_(orig_terrain_slices[3])

                pg_loss_val = mb_pg_acc
                vf_loss_val = mb_vf_acc
                aux_r_loss_val = mb_ar_acc
                aux_f_loss_val = mb_af_acc
                this_ep_kls.append(mb_ak_acc)
                ep_kls.append(mb_ak_acc)
                ep_clips.append(mb_cl_acc)
                ep_ents.append(mb_en_acc)
            if (not in_critic_warmup) and float(cfg.target_kl) > 0.0 and this_ep_kls and ((sum(this_ep_kls) / len(this_ep_kls)) > float(cfg.target_kl)):
                break

        if not (in_critic_warmup and critic_opt is not None):
            lr_sched.step()
        if in_critic_warmup:
            c_lr_show = float(cfg.critic_warmup_lr) if critic_opt is not None else float(cfg.ppo_lr)
            print(
                f"[CriticWarmup {upd+1}/{cfg.critic_warmup_updates}] V={val_mean_roll:.3f} Ret={ret_mean_roll:.3f} "
                f"gap={ret_mean_roll - val_mean_roll:+.3f} EV={ev_roll:.3f}{ev_phase_str} vf_loss={vf_loss_val:.4f} "
                f"(lr={c_lr_show:.1e}, elapsed={time.perf_counter()-t0:.1f}s)",
                flush=True,
            )
        elif (not in_critic_warmup) and ((upd + 1) % 4 == 0 or upd == cfg.critic_warmup_updates):
            m_kl = sum(ep_kls) / max(1, len(ep_kls))
            m_cl = sum(ep_clips) / max(1, len(ep_clips))
            m_en = sum(ep_ents) / max(1, len(ep_ents))
            terr_note = ""
            if orig_terrain_slices is not None:
                with torch.no_grad():
                    g0 = float(policy.spatial_tok_gate[0].item())
                    g1 = float(policy.spatial_tok_gate[1].item())
                    nr = float(policy.region_proj[0].weight[:, 32:34].norm().item())
                    nc = float(policy.choke_proj[0].weight[:, 18:20].norm().item())
                terr_note = f" gate=[{g0:.4f},{g1:.4f}] ||Wr32||={nr:.3f} ||Wc18||={nc:.3f}"
            aux_note = ""
            if use_aux:
                pos_r = float(f_breach_12h.mean().item()) * 100.0 if f_breach_12h is not None else 0.0
                aux_note = f" auxR={aux_r_loss_val:.3f}({pos_r:.1f}%) auxF={aux_f_loss_val:.3f}"
            print(
                f"  [PPO {upd+1}/{cfg.ppo_updates} diag] V={val_mean_roll:.3f} Ret={ret_mean_roll:.3f} "
                f"gap={ret_mean_roll - val_mean_roll:+.3f} EV={ev_roll:.3f}{ev_phase_str} "
                f"Wait%={wait_pct_roll:.1f}% kl={m_kl:.5f} clip={m_cl*100:.1f}% "
                f"ent={m_en:.3f} vf={vf_loss_val:.4f}{aux_note}{terr_note} (elapsed={time.perf_counter()-t0:.1f}s)",
                flush=True,
            )
        policy.train()
        val_every = (
            int(cfg.eval_every_override)
            if int(cfg.eval_every_override) > 0
            else (
                max(12, cfg.ppo_updates // 16)
                if is_econ_focus
                else (max(12, cfg.ppo_updates // 16) if cfg.wave_curriculum else (max(15, cfg.ppo_updates // 11) if cfg.ppo_updates >= 60 else max(8, cfg.ppo_updates // 4)))
            )
        )
        if (not in_critic_warmup) and ((upd + 1) % val_every == 0 or upd == cfg.ppo_updates - 1):
            if dev.type == "cuda":
                torch.cuda.empty_cache()
            for name, p in policy.named_parameters():
                if orig_base_slices is not None:
                    is_crit_p = name.startswith("value_head.") or (use_dual_win and name.startswith("win_value_head."))
                    p.requires_grad = (
                        is_crit_p
                        or name.startswith("action_head.2.")
                        or name.startswith("action_query_proj.")
                        or name.startswith("global_action_skip.")
                    )
                elif orig_terrain_slices is not None:
                    is_crit_p = name.startswith("value_head.") or (use_dual_win and name.startswith("win_value_head."))
                    p.requires_grad = is_crit_p or _is_terrain_adapter_param(name)
                else:
                    p.requires_grad = True
            stage_note = ""
            if cfg.wave_curriculum and cur_wave_stage in stage_gates:
                # Evaluate exact current wave stage mastery (`lookahead_prob=0.0, fullmatch_prob=0.0`) on dedicated val_env
                val_env.set_wave_stage(cur_wave_stage, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=False)
                val_env.set_curriculum_difficulty(0.85, strictness=cfg.strictness_end)
                st_eval = evaluate_policy(policy, val_env, episodes_batches=1, difficulty=0.85)
                req_wr, req_col, max_frac = stage_gates[cur_wave_stage]
                stage_note = f" | St{cur_wave_stage}(wr={st_eval['win_rate']:.2f},col={st_eval['mean_peak_colonists']:.0f})"
                promoted_by_skill = (st_eval["win_rate"] >= req_wr) and (st_eval["mean_peak_colonists"] >= req_col)
                promoted_by_budget = ((upd + 1) / max(1, cfg.ppo_updates)) >= max_frac
                if (promoted_by_skill or promoted_by_budget) and (upd < cfg.ppo_updates - 1):
                    reason = "MASTERY" if promoted_by_skill else "BUDGET"
                    old_s = cur_wave_stage
                    cur_wave_stage += 1
                    env.set_wave_stage(
                        cur_wave_stage,
                        lookahead_prob=cfg.wave_lookahead_prob,
                        fullmatch_prob=cfg.wave_fullmatch_prob,
                        milestone_shaping=True,
                        pure_outcome_rewards=cfg.pure_outcome_rewards,
                    )
                    # Warm-refresh LR schedule on promotion so Stage 3 enters with healthy learning capacity!
                    rem_upds = max(1, cfg.ppo_updates - (upd + 1))
                    new_lr = cfg.ppo_lr * (0.90 ** (cur_wave_stage - 1))
                    for pg in ppo_opt.param_groups:
                        pg["lr"] = new_lr
                        pg["initial_lr"] = new_lr
                    lr_sched = torch.optim.lr_scheduler.CosineAnnealingLR(ppo_opt, T_max=rem_upds, eta_min=cfg.ppo_lr * 0.12)
                    obs = env.reset()
                    stage_transitions.append({
                        "update": upd + 1,
                        "from_stage": old_s,
                        "to_stage": cur_wave_stage,
                        "reason": reason,
                        "stage_wr": st_eval["win_rate"],
                        "stage_col": st_eval["mean_peak_colonists"],
                        "refreshed_lr": round(new_lr, 7),
                    })
                    print(
                        f"  >>> [WaveGate PROMOTE ({reason})] Stage {old_s} -> Stage {cur_wave_stage}/3 "
                        f"(stage_wr={st_eval['win_rate']:.3f} vs {req_wr:.2f}, col={st_eval['mean_peak_colonists']:.0f} vs {req_col:.0f}, lr={new_lr:.1e})",
                        flush=True,
                    )

            # Evaluate Stage-1 / Stage-1-2 / 4-Phase or full-match checkpoint score on val_env!
            if econ_st == 3:
                ck_eval = _eval_s123()
            elif econ_st == 2:
                ck_eval = _eval_s12()
            else:
                if econ_st == 1:
                    val_env.set_wave_stage(1, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=1)
                else:
                    val_env.set_wave_stage(0, lookahead_prob=0.0, fullmatch_prob=1.0, milestone_shaping=False)
                val_env.set_curriculum_difficulty(0.95, strictness=cfg.strictness_end)
                ck_eval = evaluate_policy(policy, val_env, episodes_batches=1, difficulty=0.95)
            policy.train()
            is_best = (not in_critic_warmup) and (ck_eval["composite_rank_score"] >= best_score)
            if is_best:
                best_score = ck_eval["composite_rank_score"]
                best_state = {k: v.detach().cpu().clone() for k, v in policy.state_dict().items()}
                torch.save(
                    {"state_dict": best_state, "config": asdict(cfg), "eval": ck_eval, "update": upd + 1, "wave_stage": cur_wave_stage},
                    out_dir / "tab_teammate_vanilla.pt",
                )
            torch.save(
                {"state_dict": {k: v.detach().cpu().clone() for k, v in policy.state_dict().items()}, "config": asdict(cfg), "eval": ck_eval, "update": upd + 1, "wave_stage": cur_wave_stage},
                out_dir / "tab_teammate_last.pt",
            )
            if econ_st == 3:
                print(
                    f"[PPO {upd+1}/{cfg.ppo_updates}] 4-Phase diff={diff:.2f} | steps={total_env_steps:,} | "
                    f"{_fmt_s123(ck_eval)} | comp={ck_eval['composite_rank_score']:.4f}{'*' if is_best else ''} | elapsed={time.perf_counter()-t0:.1f}s",
                    flush=True,
                )
            elif econ_st == 2:
                print(
                    f"[PPO {upd+1}/{cfg.ppo_updates}] S1-2 diff={diff:.2f} | steps={total_env_steps:,} | "
                    f"{_fmt_s12(ck_eval)} | comp={ck_eval['composite_rank_score']:.4f}{'*' if is_best else ''} | elapsed={time.perf_counter()-t0:.1f}s",
                    flush=True,
                )
            elif econ_st == 1:
                print(
                    f"[PPO {upd+1}/{cfg.ppo_updates}] S1 diff={diff:.2f} | steps={total_env_steps:,} | "
                    f"wr={ck_eval['win_rate']:.3f} col={ck_eval['mean_colonists_end']:.0f} "
                    f"eg={ck_eval['mean_econ_g8h']:.0f} w={ck_eval['mean_wood_8h']:.1f} s={ck_eval['mean_stone_8h']:.1f} "
                    f"fac={ck_eval['mean_fac_tier']:.2f} et={ck_eval['mean_econ_tech']:.2f} "
                    f"rax={ck_eval['mean_barracks']:.2f} arm={ck_eval['mean_army']:.1f} "
                    f"sl={ck_eval['soft_lock_rate']*100:.1f}% s1={ck_eval['mean_s1_econ']:.3f} "
                    f"comp={ck_eval['composite_rank_score']:.4f}{'*' if is_best else ''} | elapsed={time.perf_counter()-t0:.1f}s",
                    flush=True,
                )
            else:
                print(
                    f"[PPO {upd+1}/{cfg.ppo_updates}] st={cur_wave_stage} strict={cur_strict:.2f} diff={diff:.2f} | steps={total_env_steps:,} | "
                    f"wr={ck_eval['win_rate']:.3f} surv={ck_eval['mean_survival_ratio']:.3f} "
                    f"col={ck_eval['mean_peak_colonists']:.0f}(win:{ck_eval['winners_mean_colonists']:.0f}) "
                    f"hv={ck_eval['winners_mean_heavy_aoe']:.1f} saves={ck_eval['mean_ally_saves']:.2f} "
                    f"score={ck_eval['mean_vanilla_score']:.0f} comp={ck_eval['composite_rank_score']:.4f}{'*' if is_best else ''}{stage_note} | elapsed={time.perf_counter()-t0:.1f}s",
                    flush=True,
                )

        ppo_history.append(
            {
                "update": float(upd + 1),
                "difficulty": diff,
                "pg_loss": round(pg_loss_val, 4),
                "vf_loss": round(vf_loss_val, 4),
                "mean_rew": round(float(b_rew.mean().item()), 4),
                "win_rate": round(sum(wins_this_rollout) / len(wins_this_rollout), 4) if wins_this_rollout else 0.0,
            }
        )

    # --- Phase 3: Save Final + Restore Best Validation Checkpoint, Evaluate & Export ONNX ---
    torch.save({"state_dict": {k: v.detach().cpu().clone() for k, v in policy.state_dict().items()}, "config": asdict(cfg), "update": cfg.ppo_updates}, out_dir / "tab_teammate_last.pt")
    policy.load_state_dict(best_state)
    if econ_st == 3:
        eval_stats = _eval_s123()
    elif econ_st == 2:
        eval_stats = _eval_s12()
    else:
        if econ_st == 1:
            val_env.set_wave_stage(1, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=1)
        else:
            val_env.set_wave_stage(0, lookahead_prob=0.0, fullmatch_prob=1.0, milestone_shaping=False)
        eval_stats = evaluate_policy(policy, val_env, episodes_batches=1, difficulty=0.95 if econ_st == 1 else 1.0)
    pt_path = out_dir / "tab_teammate_vanilla.pt"
    torch.save({"state_dict": policy.state_dict(), "config": asdict(cfg), "eval": eval_stats}, pt_path)

    onnx_path = out_dir / "tab_teammate_vanilla.onnx"
    onnx_bytes = 0
    onnx_error = None
    try:
        onnx_bytes = export_policy_to_onnx(policy, onnx_path)
    except Exception as ex:  # Graceful fallback if `onnx` wheel is not yet installed locally
        onnx_error = str(ex)

    elapsed = time.perf_counter() - t0
    summary = {
        "parameters": n_params,
        "bc_samples": n_samples,
        "bc_initial_loss": round(bc_losses[0], 4) if bc_losses else None,
        "bc_final_loss": round(bc_losses[-1], 4) if bc_losses else None,
        "ppo_total_env_steps": total_env_steps,
        "ppo_history": ppo_history,
        "wave_stage_transitions": stage_transitions,
        "ppo_last_update": ppo_history[-1] if ppo_history else None,
        "eval_standard_diff": eval_stats,
        "pt_checkpoint": str(pt_path),
        "onnx_path": str(onnx_path) if onnx_bytes > 0 else None,
        "onnx_size_bytes": onnx_bytes,
        "onnx_export_note": onnx_error,
        "elapsed_sec": round(elapsed, 2),
    }
    (out_dir / "train_summary.json").write_text(json.dumps(summary, indent=2, ensure_ascii=False), encoding="utf-8")
    del env, val_env, b_grid, b_g, b_r, b_c, b_e, b_am, b_tm
    if dev.type == "cuda":
        torch.cuda.empty_cache()
    return summary


@torch.no_grad()
def evaluate_policy(
    policy: VanillaCoopGraphPolicy,
    env: BatchVanillaCoopEnv,
    episodes_batches: int = 1,
    difficulty: float = 1.0,
) -> Dict[str, float]:
    policy.eval()
    env.set_curriculum_difficulty(difficulty)
    dev = env.device
    use_bf16 = (dev.type == "cuda") and (torch.cuda.get_device_capability(dev)[0] >= 8) and torch.cuda.is_bf16_supported()

    total_done = 0
    total_won = 0
    surv_ratios: List[float] = []
    v_scores: List[float] = []
    peak_cols: List[float] = []
    win_cols: List[float] = []
    win_hv: List[float] = []
    ally_saves_list: List[float] = []
    ally_revivals_list: List[float] = []
    s1_list: List[float] = []
    end_col_list: List[float] = []
    eg_list: List[float] = []
    w8_list: List[float] = []
    s8_list: List[float] = []
    i8_list: List[float] = []
    o8_list: List[float] = []
    fac_list: List[float] = []
    mk_list: List[float] = []
    bk_list: List[float] = []
    tur_list: List[float] = []
    et_list: List[float] = []
    dt_list: List[float] = []
    ut_list: List[float] = []
    cr_list: List[float] = []
    rax_list: List[float] = []
    arm_list: List[float] = []
    sn_list: List[float] = []
    hv_all_list: List[float] = []
    sl_list: List[float] = []
    leak_list: List[float] = []
    wchk_list: List[float] = []
    br_list: List[float] = []
    wf_sum = 0.0
    ww_sum = 0.0
    wg_sum = 0.0
    wb_sum = 0.0
    d10_col_list: List[float] = []
    d10_g8h_list: List[float] = []
    d10_tur_list: List[float] = []
    d10_ww_list: List[float] = []
    d10_et_list: List[float] = []
    max_steps = max(1800, int(3600 // env.dt_decision) + 5)

    for _ in range(episodes_batches):
        obs = env.reset()
        finished = torch.zeros(env.B, dtype=torch.bool, device=dev)
        d10_cap = torch.zeros(env.B, dtype=torch.bool, device=dev)
        d10_col_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        d10_g8h_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        d10_tur_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        d10_ww_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        d10_et_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        won_acc = torch.zeros(env.B, dtype=torch.bool, device=dev)
        sl_acc = torch.zeros(env.B, dtype=torch.bool, device=dev)
        sr_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        sc_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        col_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        end_col_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        s1_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        eg_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        w8_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        s8_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        i8_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        o8_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        leak_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        wchk_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        br_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        wf_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        ww_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        wg_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        fac_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        mk_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        bk_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        tur_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        et_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        dt_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        ut_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        cr_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        rax_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        arm_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        sn_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        hv_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        sav_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        rev_acc = torch.zeros(env.B, dtype=torch.float32, device=dev)
        for _step in range(max_steps):
            live_idx = torch.nonzero(~finished, as_tuple=False).squeeze(-1)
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
                map_grid=obs.map_grid[live_idx] if obs.map_grid is not None else None,
            )
            with torch.amp.autocast(device_type=dev.type, dtype=torch.bfloat16, enabled=use_bf16):
                sub_a, sub_t, _, _ = policy.act_batch(sub_obs, deterministic=True)
            act_id = torch.full((env.B,), 2, dtype=torch.long, device=dev)
            tgt_id = env.home_reg.clone()
            act_id[live_idx] = sub_a
            tgt_id[live_idx] = sub_t

            prev_h_ev = env.hour.clone()
            obs, _rew, done, _info = env.step(act_id, tgt_id)
            dh_ev = (env.hour - prev_h_ev).clamp(min=0)
            h_adv_ev = dh_ev > 0
            q_act_ev = env.q_rem_h > 0.0
            has_w_q_ev = (q_act_ev & (env.q_kind == Q_WOOD)).any(dim=1)
            has_p_q_ev = (q_act_ev & (env.q_kind == Q_POWER)).any(dim=1)
            has_f_q_ev = (q_act_ev & (env.q_kind == Q_FOOD)).any(dim=1)
            has_h_q_ev = (q_act_ev & (env.q_kind == Q_HOUSING)).any(dim=1)
            has_t_q_ev = (q_act_ev & (env.q_kind == 16)).any(dim=1)  # Q_TESLA = 16
            has_fac_q_ev = (q_act_ev & (env.q_kind == 8)).any(dim=1)  # Q_FACILITY = 8
            has_et_q_ev = (q_act_ev & (env.q_kind == 9)).any(dim=1)   # Q_ECON_TECH = 9
            prog_food_ev = has_f_q_ev | has_h_q_ev | has_p_q_ev | has_t_q_ev | ((env.econ_tech == 0) & (has_fac_q_ev | has_et_q_ev))
            wood_sl = (env.reg_wood_built.sum(dim=1) < 0.5) & (~has_w_q_ev) & (~has_p_q_ev) & (~has_t_q_ev) & (env.stock[:, 1] < 20.0) & (env.energy_free < 4.0 * env.energy_mul)
            food_sl = (env.hour >= 24) & (env.workers_free < 1.0) & (env.food_free < 4.0) & (env.stock[:, 0] >= 120.0) & (~prog_food_ev)
            ew_sl = (env.hour >= 24) & (env.energy_free < 1.0 * env.energy_mul) & (env.workers_free < 4.0) & (~has_p_q_ev) & (~has_h_q_ev)
            cur_sl = (~finished) & (~done) & (wood_sl | food_sl | ew_sl)
            if "sl_hours" not in locals():
                sl_hours = torch.zeros(env.B, dtype=torch.long, device=dev)
            sl_hours = torch.where(h_adv_ev, torch.where(cur_sl, sl_hours + dh_ev, torch.zeros_like(sl_hours)), sl_hours)
            # Persistent soft-lock (`>= 12` consecutive deadlocked game hours = 1.5 econ ticks without recovery!)
            sl_acc |= sl_hours >= 12
            hit_d10 = (~d10_cap) & (~finished) & ((env.hour >= 240) | done)
            if hit_d10.any():
                d10_cap |= hit_d10
                d10_col_acc[hit_d10] = env.colonists[hit_d10]
                d10_g8h_acc[hit_d10] = env._econ_gold_8h()[hit_d10]
                d10_tur_acc[hit_d10] = ((env.chk_single_dps[hit_d10] + env.chk_aoe_dps[hit_d10]) >= 1.5).float().sum(dim=1)
                d10_ww_acc[hit_d10] = (env.facility_tier[hit_d10] >= 1).float()
                d10_et_acc[hit_d10] = env.econ_tech[hit_d10].float()
            newly = done & (~finished)
            if newly.any():
                finished |= newly
                won_acc |= newly & env.won
                sr_acc[newly] = (env.hour[newly].float() / env.max_hours[newly].float().clamp(min=1.0)).clamp(0.0, 1.0)
                sc_acc[newly] = env.last_vanilla_score[newly]
                col_acc[newly] = env.peak_colonists[newly]
                end_col_acc[newly] = env.colonists[newly]
                s1_acc[newly] = env._compute_stage1_econ_score()[newly]
                eg_acc[newly] = env._econ_gold_8h()[newly]
                w8_acc[newly] = env.res_income_8h[newly, 0]
                s8_acc[newly] = env.res_income_8h[newly, 1]
                i8_acc[newly] = env.res_income_8h[newly, 2]
                o8_acc[newly] = env.res_income_8h[newly, 3]
                leak_acc[newly] = env.ep_stray_leaks[newly]
                wchk_acc[newly] = (env.chk_wall_tier[newly] >= 0.5).float().sum(dim=1)
                br_acc[newly] = env.ep_waves_breached[newly]
                wf_acc[newly] = env.ep_waves_faced[newly]
                ww_acc[newly] = env.ep_waves_walled[newly]
                wg_acc[newly] = env.ep_waves_garrisoned[newly]
                fac_acc[newly] = env.facility_tier[newly].float()
                mk_acc[newly] = env.market_built[newly].float()
                bk_acc[newly] = env.bank_built[newly].float()
                tur_acc[newly] = ((env.chk_single_dps[newly] + env.chk_aoe_dps[newly]) >= 1.5).float().sum(dim=1)
                et_acc[newly] = env.econ_tech[newly].float()
                dt_acc[newly] = env.def_tech[newly].float()
                ut_acc[newly] = env.unit_tech[newly].float()
                cr_acc[newly] = env.reg_controlled[newly].float().sum(dim=1)
                rax_acc[newly] = env.barracks_count[newly]
                arm_acc[newly] = env.army[newly].sum(dim=1)
                sn_acc[newly] = env.army[newly, 2]
                hv_acc[newly] = env.army[newly, 3]
                sav_acc[newly] = env.ally_saves[newly]
                rev_acc[newly] = env.ally_revivals[newly]
            if finished.all():
                break
        total_done += int(finished.sum().item())
        total_won += int(won_acc.sum().item())
        if finished.any():
            surv_ratios.append(float(sr_acc[finished].mean().item()))
            v_scores.append(float(sc_acc[finished].mean().item()))
            peak_cols.append(float(col_acc[finished].mean().item()))
            end_col_list.append(float(end_col_acc[finished].mean().item()))
            s1_list.append(float(s1_acc[finished].mean().item()))
            eg_list.append(float(eg_acc[finished].mean().item()))
            w8_list.append(float(w8_acc[finished].mean().item()))
            s8_list.append(float(s8_acc[finished].mean().item()))
            i8_list.append(float(i8_acc[finished].mean().item()))
            o8_list.append(float(o8_acc[finished].mean().item()))
            leak_list.append(float(leak_acc[finished].mean().item()))
            wchk_list.append(float(wchk_acc[finished].mean().item()))
            br_list.append(float(br_acc[finished].mean().item()))
            wf_sum += float(wf_acc[finished].sum().item())
            ww_sum += float(ww_acc[finished].sum().item())
            wg_sum += float(wg_acc[finished].sum().item())
            wb_sum += float(br_acc[finished].sum().item())
            fac_list.append(float(fac_acc[finished].mean().item()))
            mk_list.append(float(mk_acc[finished].mean().item()))
            bk_list.append(float(bk_acc[finished].mean().item()))
            tur_list.append(float(tur_acc[finished].mean().item()))
            et_list.append(float(et_acc[finished].mean().item()))
            dt_list.append(float(dt_acc[finished].mean().item()))
            ut_list.append(float(ut_acc[finished].mean().item()))
            cr_list.append(float(cr_acc[finished].mean().item()))
            rax_list.append(float(rax_acc[finished].mean().item()))
            arm_list.append(float(arm_acc[finished].mean().item()))
            sn_list.append(float(sn_acc[finished].mean().item()))
            hv_all_list.append(float(hv_acc[finished].mean().item()))
            sl_list.append(float(sl_acc[finished].float().mean().item()))
            ally_saves_list.append(float(sav_acc[finished].mean().item()))
            ally_revivals_list.append(float(rev_acc[finished].mean().item()))
        if won_acc.any():
            win_cols.append(float(col_acc[won_acc].mean().item()))
            win_hv.append(float(hv_acc[won_acc].mean().item()))
        if d10_cap.any():
            d10_col_list.append(float(d10_col_acc[d10_cap].mean().item()))
            d10_g8h_list.append(float(d10_g8h_acc[d10_cap].mean().item()))
            d10_tur_list.append(float(d10_tur_acc[d10_cap].mean().item()))
            d10_ww_list.append(float(d10_ww_acc[d10_cap].mean().item()))
            d10_et_list.append(float(d10_et_acc[d10_cap].mean().item()))

    wr = total_won / max(1, total_done)
    msr = float(sum(surv_ratios) / max(1, len(surv_ratios)))
    msc = float(sum(v_scores) / max(1, len(v_scores)))
    mcol = float(sum(peak_cols) / max(1, len(peak_cols)))
    mecol = float(sum(end_col_list) / max(1, len(end_col_list)))
    ms1 = float(sum(s1_list) / max(1, len(s1_list)))
    meg = float(sum(eg_list) / max(1, len(eg_list)))
    mw8 = float(sum(w8_list) / max(1, len(w8_list)))
    ms8 = float(sum(s8_list) / max(1, len(s8_list)))
    mi8 = float(sum(i8_list) / max(1, len(i8_list)))
    mo8 = float(sum(o8_list) / max(1, len(o8_list)))
    mleak = float(sum(leak_list) / max(1, len(leak_list)))
    mwchk = float(sum(wchk_list) / max(1, len(wchk_list)))
    mbr = float(sum(br_list) / max(1, len(br_list)))
    ww_rate = ww_sum / max(1.0, wf_sum)
    wg_rate = wg_sum / max(1.0, wf_sum)
    wc_rate = max(0.0, (wf_sum - wb_sum) / max(1.0, wf_sum))
    mfac = float(sum(fac_list) / max(1, len(fac_list)))
    mmk = float(sum(mk_list) / max(1, len(mk_list)))
    mbk = float(sum(bk_list) / max(1, len(bk_list)))
    mtur = float(sum(tur_list) / max(1, len(tur_list)))
    met = float(sum(et_list) / max(1, len(et_list)))
    mdt = float(sum(dt_list) / max(1, len(dt_list)))
    mut = float(sum(ut_list) / max(1, len(ut_list)))
    mcr = float(sum(cr_list) / max(1, len(cr_list)))
    mrax = float(sum(rax_list) / max(1, len(rax_list)))
    marm = float(sum(arm_list) / max(1, len(arm_list)))
    msn = float(sum(sn_list) / max(1, len(sn_list)))
    mhv_all = float(sum(hv_all_list) / max(1, len(hv_all_list)))
    msl = float(sum(sl_list) / max(1, len(sl_list)))
    wcol = float(sum(win_cols) / len(win_cols)) if win_cols else mcol
    whv = float(sum(win_hv) / len(win_hv)) if win_hv else 0.0
    msav = float(sum(ally_saves_list) / max(1, len(ally_saves_list)))
    mrev = float(sum(ally_revivals_list) / max(1, len(ally_revivals_list)))
    comp = round(wr * (1.0 + ms1), 4) if env.stage1_econ_focus else round(wr * 1.0 + (msr ** 2) * (msc / 40000.0), 4)
    return {
        "evaluated_matches": float(total_done),
        "win_rate": round(wr, 4),
        "mean_survival_ratio": round(msr, 4),
        "mean_vanilla_score": round(msc, 1),
        "mean_peak_colonists": round(mcol, 1),
        "mean_colonists_end": round(mecol, 1),
        "mean_s1_econ": round(ms1, 4),
        "mean_econ_g8h": round(meg, 1),
        "mean_wood_8h": round(mw8, 1),
        "mean_stone_8h": round(ms8, 1),
        "mean_iron_8h": round(mi8, 1),
        "mean_oil_8h": round(mo8, 1),
        "mean_fac_tier": round(mfac, 2),
        "mean_market": round(mmk, 3),
        "mean_bank": round(mbk, 3),
        "mean_turrets": round(mtur, 2),
        "mean_econ_tech": round(met, 2),
        "mean_def_tech": round(mdt, 2),
        "mean_unit_tech": round(mut, 2),
        "mean_ctrl_reg": round(mcr, 2),
        "mean_barracks": round(mrax, 2),
        "mean_army": round(marm, 1),
        "mean_snipers": round(msn, 1),
        "mean_heavy": round(mhv_all, 2),
        "soft_lock_rate": round(msl, 4),
        "mean_stray_leaks": round(mleak, 2),
        "mean_walled_chokes": round(mwchk, 2),
        "mean_wave_breaches": round(mbr, 2),
        "wave_walled_rate": round(ww_rate, 4),
        "wave_garrison_rate": round(wg_rate, 4),
        "wave_clean_rate": round(wc_rate, 4),
        "winners_mean_colonists": round(wcol, 1),
        "winners_mean_heavy_aoe": round(whv, 2),
        "mean_ally_saves": round(msav, 2),
        "mean_ally_revivals": round(mrev, 2),
        "d10_col": round(float(sum(d10_col_list) / max(1, len(d10_col_list))), 1) if d10_col_list else 0.0,
        "d10_g8h": round(float(sum(d10_g8h_list) / max(1, len(d10_g8h_list))), 1) if d10_g8h_list else 0.0,
        "d10_tur": round(float(sum(d10_tur_list) / max(1, len(d10_tur_list))), 2) if d10_tur_list else 0.0,
        "d10_ww": round(float(sum(d10_ww_list) / max(1, len(d10_ww_list))), 2) if d10_ww_list else 0.0,
        "d10_et": round(float(sum(d10_et_list) / max(1, len(d10_et_list))), 2) if d10_et_list else 0.0,
        "composite_rank_score": comp,
    }
