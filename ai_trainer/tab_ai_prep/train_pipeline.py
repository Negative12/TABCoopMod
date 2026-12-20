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
from .surrogate_env import GLOBAL_FEAT_DIM, REGION_FEAT_DIM, BatchVanillaCoopEnv, EnvStepBatch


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
    ent_coef: float = 0.015
    macro_kl_coef: float = 0.0     # Masked forward-KL anchor KL(pi_ref || pi_new) vs init policy (annealed to 15%)
    kl_anchor_after_wakeup: bool = False  # If True, capture KL ref AFTER upd-0 wakeup and anchor all actions (except a9 Power)
    wake_collapsed_logits: bool = False  # One-time upd-0 on-policy bias wake-up for collapsed late-game tech/clear logits
    macro_wake_bias: str = ""            # Optional custom "act_id:delta,..." shifts (overrides default wake_shifts when non-empty)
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
    )
    # Dedicated validation environment (never resets training `env` progress mid-episode!)
    val_env = BatchVanillaCoopEnv(
        npz_corpus_path=cfg.npz_corpus_path,
        batch_size=min(cfg.env_batch_size, 512),
        device=dev,
        decision_interval_hours=cfg.decision_interval_hours,
        coop_interference=cfg.coop_interference,
        encroachment_scale=cfg.encroachment_scale,
        teammate_pool=fcp_pool,
        seed=cfg.seed + 99991,
    )
    env.shaping_gamma = float(cfg.gamma)
    val_env.shaping_gamma = float(cfg.gamma)
    if env.spatial_sim is not None:
        print(
            f"[SpatialSim v14] Active: baked={env.spatial_sim.has_baked_spatial}, "
            f"flow_res={env.spatial_sim.flow_res}x{env.spatial_sim.flow_res}, B={cfg.env_batch_size}",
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
            for m in policy.value_head.modules():
                if isinstance(m, nn.Linear):
                    nn.init.orthogonal_(m.weight, gain=1.0)
                    nn.init.zeros_(m.bias)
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
                def _cap_hook(_mod, inp, _out):
                    captured_h.append(inp[0].detach().float())
                hk = policy.action_head[-1].register_forward_hook(_cap_hook)
                samples_h: Dict[int, List[torch.Tensor]] = {a_i: [] for a_i in target_gaps}
                samples_top: Dict[int, List[torch.Tensor]] = {a_i: [] for a_i in target_gaps}
                samples_old_l: Dict[int, List[torch.Tensor]] = {a_i: [] for a_i in target_gaps}
                samples_old_p: Dict[int, List[torch.Tensor]] = {a_i: [] for a_i in target_gaps}
                b_ar = torch.arange(env.B, device=dev)
                with torch.no_grad():
                    for _ps in range(120):
                        captured_h.clear()
                        al_p, tl_p, _ = policy(
                            p_obs.global_feat, p_obs.region_feat, p_obs.choke_feat,
                            p_obs.choke_edges, p_obs.action_mask, p_obs.target_mask,
                        )
                        al_f = al_p.float()
                        h_f = captured_h[-1]
                        probs_f = torch.softmax(al_f, dim=-1)
                        top_f = al_f.max(dim=-1).values
                        for a_i in target_gaps:
                            m_a = p_obs.action_mask[:, a_i]
                            if m_a.any() and sum(x.shape[0] for x in samples_h[a_i]) < 2048:
                                samples_h[a_i].append(h_f[m_a][:256])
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
                        al_p, _, _ = policy(
                            p_obs2.global_feat, p_obs2.region_feat, p_obs2.choke_feat,
                            p_obs2.choke_edges, p_obs2.action_mask, p_obs2.target_mask,
                        )
                        al_f = al_p.float()
                        h_f = captured_h[-1]
                        probs_f = torch.softmax(al_f, dim=-1)
                        top_f = al_f.max(dim=-1).values
                        for a_i in target_gaps:
                            m_a = p_obs2.action_mask[:, a_i]
                            if m_a.any() and sum(x.shape[0] for x in samples_h[a_i]) < 32:
                                samples_h[a_i].append(h_f[m_a])
                                samples_top[a_i].append(top_f[m_a])
                                samples_old_l[a_i].append(al_f[m_a, a_i])
                                samples_old_p[a_i].append(probs_f[m_a, a_i])
                hk.remove()
                policy.train()
                w_mat = policy.action_head[-1].weight
                b_vec = policy.action_head[-1].bias
                cal_log: List[str] = []
                with torch.no_grad():
                    for a_i, t_gap in target_gaps.items():
                        if not samples_h[a_i]:
                            continue
                        hh = torch.cat(samples_h[a_i], dim=0)
                        tt = torch.cat(samples_top[a_i], dim=0)
                        ol = torch.cat(samples_old_l[a_i], dim=0)
                        op = torch.cat(samples_old_p[a_i], dim=0)
                        old_gap = float((tt - ol).mean().item())
                        old_p = float(op.mean().item()) * 100.0
                        if old_gap > t_gap + 1.0:
                            w_mat[a_i].mul_(0.20)
                            b_vec[a_i].zero_()
                            new_l0 = hh @ w_mat[a_i].float()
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
    use_bf16 = (dev.type == "cuda") and torch.cuda.is_bf16_supported()
    ppo_opt = torch.optim.AdamW(policy.parameters(), lr=cfg.ppo_lr, eps=1e-5)
    critic_params = [p for n, p in policy.named_parameters() if n.startswith("value_head.")]
    critic_opt = (
        torch.optim.AdamW(critic_params, lr=float(cfg.critic_warmup_lr), eps=1e-5)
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
        val_env.gen.manual_seed(cfg.seed + 99991)
        val_env.set_wave_stage(1, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=3)
        val_env.set_curriculum_difficulty(0.95, strictness=cfg.strictness_end)
        e1 = evaluate_policy(policy, val_env, episodes_batches=1, difficulty=0.95)
        val_env.gen.manual_seed(cfg.seed + 99992)
        val_env.set_wave_stage(2, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=3)
        val_env.set_curriculum_difficulty(0.95, strictness=cfg.strictness_end)
        e2 = evaluate_policy(policy, val_env, episodes_batches=1, difficulty=0.95)
        val_env.gen.manual_seed(cfg.seed + 99994)
        val_env.set_wave_stage(3, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=3)
        val_env.set_curriculum_difficulty(0.95, strictness=cfg.strictness_end)
        e3 = evaluate_policy(policy, val_env, episodes_batches=1, difficulty=0.95)
        val_env.gen.manual_seed(cfg.seed + 99993)
        val_env.set_wave_stage(0, lookahead_prob=0.0, fullmatch_prob=1.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=3)
        val_env.set_curriculum_difficulty(0.95, strictness=cfg.strictness_end)
        ef = evaluate_policy(policy, val_env, episodes_batches=1, difficulty=0.95)
        c1 = e1["win_rate"] * (1.0 + e1["mean_s1_econ"]) * (0.75 + 0.25 * e1["wave_clean_rate"])
        c2 = e2["win_rate"] * (1.0 + e2["mean_s1_econ"]) * (0.75 + 0.25 * e2["wave_clean_rate"])
        c3 = e3["win_rate"] * (1.0 + e3["mean_s1_econ"]) * (0.75 + 0.25 * e3["wave_clean_rate"])
        cf = ef["win_rate"] * 6.5 + ef["mean_survival_ratio"] * (0.60 + 0.30 * ef["mean_s1_econ"])
        merged = dict(e3)
        merged["stage1"] = e1
        merged["stage2"] = e2
        merged["stage3"] = e3
        merged["fullmatch"] = ef
        merged["composite_rank_score"] = round(0.05 * c1 + 0.10 * c2 + 0.15 * c3 + 0.70 * cf, 4)
        return merged

    def _fmt_s123(ev: Dict[str, object]) -> str:
        e1 = ev["stage1"]  # type: ignore[index]
        e2 = ev["stage2"]  # type: ignore[index]
        e3 = ev["stage3"]  # type: ignore[index]
        ef = ev["fullmatch"]  # type: ignore[index]
        return (
            f"S1(D20: wr={e1['win_rate']:.2f} col={e1['mean_colonists_end']:.0f} sl={e1['soft_lock_rate']*100:.1f}%) | "
            f"S2(D50: wr={e2['win_rate']:.2f} cr={e2.get('mean_ctrl_reg',1):.1f} i/o={e2.get('mean_iron_8h',0):.0f}/{e2.get('mean_oil_8h',0):.0f} fac={e2['mean_fac_tier']:.1f} sc={e2['mean_s1_econ']:.2f}) | "
            f"S3(D70: wr={e3['win_rate']:.2f} Sn/Hv={e3.get('mean_snipers',0):.0f}/{e3.get('mean_heavy',0):.1f} arm={e3['mean_army']:.0f} wl={e3['wave_walled_rate']*100:.0f}% sc={e3['mean_s1_econ']:.2f}) | "
            f"FM(wr={ef['win_rate']:.2f} sr={ef['mean_survival_ratio']:.2f} pk={ef['mean_peak_colonists']:.0f} cr={ef.get('mean_ctrl_reg',1):.1f} i/o={ef.get('mean_iron_8h',0):.0f}/{ef.get('mean_oil_8h',0):.0f} hv={ef['winners_mean_heavy_aoe']:.1f})"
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
    if econ_st == 3:
        eval_after_bc = _eval_s123()
    elif econ_st == 2:
        eval_after_bc = _eval_s12()
    else:
        if econ_st == 1:
            val_env.set_wave_stage(1, lookahead_prob=0.0, fullmatch_prob=0.0, milestone_shaping=False, pure_outcome_rewards=False, econ_focus_stage=1)
        val_env.set_curriculum_difficulty(0.95, strictness=cfg.strictness_end)
        eval_after_bc = evaluate_policy(policy, val_env, episodes_batches=1, difficulty=0.95)
    best_score = eval_after_bc["composite_rank_score"]
    torch.save(
        {"state_dict": best_state, "config": asdict(cfg), "eval": eval_after_bc, "update": 0, "wave_stage": econ_st if is_econ_focus else 0},
        out_dir / "tab_teammate_vanilla.pt",
    )
    if econ_st == 3:
        print(f"[Init 4-Phase Eval] {_fmt_s123(eval_after_bc)} | comp={best_score:.4f}", flush=True)
    elif econ_st == 2:
        print(f"[Init S1-2 Eval] {_fmt_s12(eval_after_bc)} | comp={best_score:.4f}", flush=True)
    elif econ_st == 1:
        print(
            f"[Init S1 Eval] wr={eval_after_bc['win_rate']:.3f} col={eval_after_bc['mean_colonists_end']:.0f} "
            f"eg={eval_after_bc['mean_econ_g8h']:.0f} w={eval_after_bc['mean_wood_8h']:.1f} s={eval_after_bc['mean_stone_8h']:.1f} "
            f"fac={eval_after_bc['mean_fac_tier']:.2f} et={eval_after_bc['mean_econ_tech']:.2f} "
            f"rax={eval_after_bc['mean_barracks']:.2f} arm={eval_after_bc['mean_army']:.1f} "
            f"sl={eval_after_bc['soft_lock_rate']*100:.1f}% s1={eval_after_bc['mean_s1_econ']:.3f} comp={best_score:.4f}",
            flush=True,
        )
    else:
        print(
            f"[Init Eval] wr={eval_after_bc['win_rate']:.3f} surv={eval_after_bc['mean_survival_ratio']:.3f} "
            f"col={eval_after_bc['mean_peak_colonists']:.0f}(win:{eval_after_bc['winners_mean_colonists']:.0f}) "
            f"hv={eval_after_bc['winners_mean_heavy_aoe']:.1f} saves={eval_after_bc['mean_ally_saves']:.2f} "
            f"score={eval_after_bc['mean_vanilla_score']:.0f} comp={best_score:.4f}",
            flush=True,
        )

    # Conditional KL keep-mask:
    # - `kl_anchor_after_wakeup=True`: anchor ALL actions gently to post-wakeup basin (only a9 Power free for over-power trim);
    # - default (`False`): anchor early-econ opening ratios while leaving expansion, Iron/Oil, Power trim, mid/late tech, Snipers, Heavy & Tesla 100% free!
    kl_keep_mask = torch.ones(30, dtype=torch.bool, device=dev)
    if cfg.kl_anchor_after_wakeup:
        kl_keep_mask[9] = False
        if ref_policy is not None:
            print(f"[MacroKL] Post-wakeup full-basin KL enabled (kl_coef={cfg.macro_kl_coef:.4f} -> {cfg.macro_kl_coef*0.15:.4f}, free_acts=[9])", flush=True)
    else:
        for free_act in (7, 8, 9, 10, 12, 13, 17, 20, 21, 24, 26):
            kl_keep_mask[free_act] = False
        if ref_policy is not None:
            print(f"[MacroKL] Frozen pre-wakeup conditional early-econ KL enabled (kl_coef={cfg.macro_kl_coef:.4f} -> {cfg.macro_kl_coef*0.15:.4f}, free_acts=[7,8,9,10,12,13,17,20,21,24,26])", flush=True)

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

    env.set_curriculum_difficulty(0.85 if (has_init and not cfg.bc_rewarm_on_init) else 0.60, strictness=cfg.strictness_start)
    obs = env.reset()
    total_env_steps = 0

    for upd in range(cfg.ppo_updates):
        if fcp_pool is not None and upd > 0 and (upd % 12) == 0:
            fcp_pool.sync_selfplay_weights(policy)

        in_critic_warmup = upd < cfg.critic_warmup_updates
        for name, p in policy.named_parameters():
            p.requires_grad = (not in_critic_warmup) or name.startswith("value_head.")

        frac = upd / max(1, cfg.ppo_updates - 1)
        cur_strict = cfg.strictness_start + (cfg.strictness_end - cfg.strictness_start) * min(1.0, frac / 0.35)
        if has_init and (not cfg.bc_rewarm_on_init) and cfg.strictness_start >= 0.99:
            if econ_st in (2, 3) and (fm_p_econ >= 0.55 or cfg.stage1_mix_prob <= 0.01):
                # Smooth non-oscillating difficulty progression for FullMatch-heavy / 4-Phase continuation (low critic variance)
                diff = 0.85 if frac < 0.30 else (0.95 if frac < 0.75 else 1.00)
            elif econ_st == 1:
                # Smooth monotonic Stage-1 transfer ramp onto v14 2D spatial physics (`0.75 -> 1.00`, zero critic oscillation)
                diff = 0.75 if frac < 0.25 else (0.88 if frac < 0.55 else (0.95 if frac < 0.80 else 1.00))
            elif econ_st == 2 and cfg.stage1_mix_prob > 0.01:
                # Smooth monotonic Stage-1+2 transfer ramp (ideal for adapting legacy checkpoints to v14 2D spatial physics)
                diff = 0.70 if frac < 0.25 else (0.85 if frac < 0.55 else (0.95 if frac < 0.80 else 1.00))
            else:
                # Pure continuation mode: continuously mix Standard / Hard / Extreme tiers without stalling early epochs
                slot5 = upd % 5
                diff = 0.55 if slot5 == 0 else (0.85 if slot5 in (1, 2) else 1.15)
        else:
            if frac < 0.20:
                diff = 0.55
            elif frac < 0.60:
                diff = 0.85
            else:
                diff = 1.15 if (upd % 3 != 0) else 0.65
        env.set_curriculum_difficulty(diff, strictness=cur_strict)

        b_g = torch.empty((H, B, GLOBAL_FEAT_DIM), dtype=torch.float32, device=dev)
        b_r = torch.empty((H, B, 36, REGION_FEAT_DIM), dtype=torch.float32, device=dev)
        b_c = torch.empty((H, B, 64, 18), dtype=torch.float32, device=dev)
        b_e = torch.empty((H, B, 64, 2), dtype=torch.long, device=dev)
        b_am = torch.empty((H, B, 30), dtype=torch.bool, device=dev)
        b_tm = torch.empty((H, B, 30, 100), dtype=torch.bool, device=dev)
        b_act = torch.empty((H, B), dtype=torch.long, device=dev)
        b_tgt = torch.empty((H, B), dtype=torch.long, device=dev)
        b_logp = torch.empty((H, B), dtype=torch.float32, device=dev)
        b_val = torch.empty((H, B), dtype=torch.float32, device=dev)
        b_rew = torch.empty((H, B), dtype=torch.float32, device=dev)
        b_done = torch.empty((H, B), dtype=torch.float32, device=dev)
        b_trunc = torch.zeros((H, B), dtype=torch.bool, device=dev)
        b_trunc_val = torch.zeros((H, B), dtype=torch.float32, device=dev)

        cur_ent = float(cfg.ent_coef) * (0.25 + 0.75 * (1.0 - frac))
        cur_kl = float(cfg.macro_kl_coef) * (0.15 + 0.85 * (1.0 - frac)) if ref_policy is not None else 0.0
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

            with torch.no_grad(), torch.amp.autocast(device_type=dev.type, dtype=torch.bfloat16, enabled=use_bf16):
                if cur_eps > 0.0:
                    al, tl, val = policy(
                        obs.global_feat, obs.region_feat, obs.choke_feat, obs.choke_edges, obs.action_mask, obs.target_mask
                    )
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
                    act_id, tgt_id, logp, val = policy.act_batch(obs, deterministic=False)
            b_act[t] = act_id
            b_tgt[t] = tgt_id
            b_logp[t] = logp.float()
            b_val[t] = val.float()

            obs, rew, done, info = env.step(act_id, tgt_id)
            b_rew[t] = rew
            b_done[t] = done.float()
            total_env_steps += B
            if info["done_count"] > 0:
                wins_this_rollout.append(info["win_rate"])
            # Partial-episode bootstrapping (Pardo et al. 2018): evaluate V(s_{t+1}) BEFORE reset on truncated exits
            trunc = info.get("truncated")
            if trunc is not None and trunc.any():
                t_idx = torch.nonzero(trunc, as_tuple=False).squeeze(-1)
                with torch.no_grad(), torch.amp.autocast(device_type=dev.type, dtype=torch.bfloat16, enabled=use_bf16):
                    _, _, tv = policy(
                        obs.global_feat[t_idx],
                        obs.region_feat[t_idx],
                        obs.choke_feat[t_idx],
                        obs.choke_edges[t_idx],
                        obs.action_mask[t_idx],
                        obs.target_mask[t_idx],
                    )
                b_trunc[t, t_idx] = True
                b_trunc_val[t, t_idx] = tv.float()
            if done.any():
                obs = env.reset(done)

        with torch.no_grad():
            _, _, next_val = policy(
                obs.global_feat,
                obs.region_feat,
                obs.choke_feat,
                obs.choke_edges,
                obs.action_mask,
                obs.target_mask,
            )
            adv = torch.zeros_like(b_rew)
            last_gae = torch.zeros(B, dtype=torch.float32, device=dev)
            for t in reversed(range(H)):
                nv = next_val if t == H - 1 else b_val[t + 1]
                is_trunc = b_trunc[t]
                boot_nv = torch.where(is_trunc, b_trunc_val[t], nv)
                td_non_term = torch.where(is_trunc, torch.ones_like(b_done[t]), 1.0 - b_done[t])
                gae_non_term = 1.0 - b_done[t]
                delta = b_rew[t] + cfg.gamma * boot_nv * td_non_term - b_val[t]
                last_gae = delta + cfg.gamma * cfg.gae_lambda * gae_non_term * last_gae
                adv[t] = last_gae
            ret = adv + b_val

        # Flatten [H * B]
        N = H * B
        f_g = b_g.reshape(N, GLOBAL_FEAT_DIM)
        f_r = b_r.reshape(N, 36, REGION_FEAT_DIM)
        f_c = b_c.reshape(N, 64, 18)
        f_e = b_e.reshape(N, 64, 2)
        f_am = b_am.reshape(N, 30)
        f_tm = b_tm.reshape(N, 30, 100)
        f_act = b_act.reshape(N)
        f_tgt = b_tgt.reshape(N)
        f_old_logp = b_logp.reshape(N)
        f_adv = adv.reshape(N)
        f_adv = (f_adv - f_adv.mean()) / (f_adv.std() + 1e-8)
        f_ret = ret.reshape(N)

        pg_loss_val = 0.0
        vf_loss_val = 0.0
        use_kl = (cur_kl > 0.0) and (ref_policy is not None) and (not in_critic_warmup)
        for _ in range(cfg.ppo_epochs):
            perm = torch.randperm(N, device=dev)
            for start in range(0, N, cfg.ppo_minibatch_size):
                mb = perm[start : start + cfg.ppo_minibatch_size]
                if use_kl:
                    with torch.amp.autocast(device_type=dev.type, dtype=torch.bfloat16, enabled=use_bf16):
                        act_logits, tgt_logits, new_val = policy(
                            f_g[mb], f_r[mb], f_c[mb], f_e[mb], f_am[mb], f_tm[mb]
                        )
                        with torch.no_grad():
                            ref_act_logits, _, _ = ref_policy(
                                f_g[mb], f_r[mb], f_c[mb], f_e[mb], f_am[mb], f_tm[mb]
                            )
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
                else:
                    with torch.amp.autocast(device_type=dev.type, dtype=torch.bfloat16, enabled=use_bf16):
                        new_logp, ent, new_val = policy.evaluate_actions(
                            f_g[mb], f_r[mb], f_c[mb], f_e[mb], f_am[mb], f_tm[mb], f_act[mb], f_tgt[mb]
                        )
                    new_logp = new_logp.float()
                    ent = ent.float()
                    new_val = new_val.float()
                    kl_loss = None
                ratio = (new_logp - f_old_logp[mb]).clamp(-10.0, 10.0).exp()
                mb_adv = f_adv[mb]
                pg1 = -mb_adv * ratio
                pg2 = -mb_adv * torch.clamp(ratio, 1.0 - cfg.clip_coef, 1.0 + cfg.clip_coef)
                pg_loss = torch.max(pg1, pg2).mean()
                vf_loss = 0.5 * F.mse_loss(new_val, f_ret[mb])
                if in_critic_warmup:
                    loss = cfg.vf_coef * vf_loss
                else:
                    loss = pg_loss + cfg.vf_coef * vf_loss - cur_ent * ent.mean()
                    if kl_loss is not None:
                        loss = loss + cur_kl * kl_loss

                use_c_opt = in_critic_warmup and (critic_opt is not None)
                active_opt = critic_opt if use_c_opt else ppo_opt
                active_opt.zero_grad(set_to_none=True)
                loss.backward()
                nn.utils.clip_grad_norm_(critic_params if use_c_opt else policy.parameters(), cfg.max_grad_norm)
                active_opt.step()

                pg_loss_val = float(pg_loss.item())
                vf_loss_val = float(vf_loss.item())

        if not (in_critic_warmup and critic_opt is not None):
            lr_sched.step()
        if in_critic_warmup and (upd == cfg.critic_warmup_updates - 1 or (upd + 1) % 4 == 0):
            c_lr_show = float(cfg.critic_warmup_lr) if critic_opt is not None else float(cfg.ppo_lr)
            print(f"[CriticWarmup {upd+1}/{cfg.critic_warmup_updates}] vf_loss={vf_loss_val:.4f} (lr={c_lr_show:.1e}, elapsed={time.perf_counter()-t0:.1f}s)", flush=True)
        policy.train()
        val_every = (
            max(10, cfg.ppo_updates // 16)
            if is_econ_focus
            else (max(12, cfg.ppo_updates // 16) if cfg.wave_curriculum else (max(15, cfg.ppo_updates // 11) if cfg.ppo_updates >= 60 else max(8, cfg.ppo_updates // 4)))
        )
        if (upd + 1) % val_every == 0 or upd == cfg.ppo_updates - 1:
            for p in policy.parameters():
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
            is_best = ck_eval["composite_rank_score"] >= best_score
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
    use_bf16 = (dev.type == "cuda") and torch.cuda.is_bf16_supported()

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
    max_steps = int(3600 // env.dt_decision) + 5

    for _ in range(episodes_batches):
        obs = env.reset()
        finished = torch.zeros(env.B, dtype=torch.bool, device=dev)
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
            )
            with torch.amp.autocast(device_type=dev.type, dtype=torch.bfloat16, enabled=use_bf16):
                sub_a, sub_t, _, _ = policy.act_batch(sub_obs, deterministic=True)
            act_id = torch.full((env.B,), 2, dtype=torch.long, device=dev)
            tgt_id = env.home_reg.clone()
            act_id[live_idx] = sub_a
            tgt_id[live_idx] = sub_t

            obs, _rew, done, _info = env.step(act_id, tgt_id)
            if env.stage1_econ_focus:
                wood_sl = (env.reg_wood_built.sum(dim=1) < 0.5) & (env.stock[:, 1] < 20.0) & (env.energy_free < 4.0 * env.energy_mul)
                food_sl = (env.hour >= 24) & (env.workers_free < 1.0) & (env.food_free < 4.0) & (env.stock[:, 0] >= 120.0) & (~((env.q_rem_h > 0.0) & (env.q_kind == 2)).any(dim=1)) & (~((env.q_rem_h > 0.0) & (env.q_kind == 1)).any(dim=1))
                sl_acc |= (~finished) & (~done) & (wood_sl | food_sl)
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
        "composite_rank_score": comp,
    }
