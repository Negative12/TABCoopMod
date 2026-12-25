"""Zero-human-data Cold-Start Trajectory Synthesizer & D4 8x Symmetry Augmentation.

Generates expert-guided trajectories inside `BatchVanillaCoopEnv` using a domain-aware
utility controller (scouting black fog before walling, silencing gunfire when blind Mutant
pull risk spikes, balancing 8h economy vs chokepoint defense & ally synergy) and applies
exact D4 dihedral 8x rotational/mirror augmentation for Behavior Cloning warm-up.
"""

from __future__ import annotations

from dataclasses import dataclass
from typing import Tuple
import torch

from .surrogate_env import (
    ACT_BUILD_FOOD,
    ACT_BUILD_IRON,
    ACT_BUILD_MILITARY_PROD,
    ACT_BUILD_OIL,
    ACT_BUILD_POWER,
    ACT_BUILD_STONE,
    ACT_BUILD_TECH_FACILITY,
    ACT_BUILD_VISION_TOWER,
    ACT_BUILD_WOOD,
    ACT_CLEAR_REGION,
    ACT_CONTRIBUTE_WONDER,
    ACT_DISPATCH_SQUAD_TO_ALLY,
    ACT_EXPAND_HOUSING,
    ACT_EXPAND_TESLA,
    ACT_FORTIFY_CHOKEPOINT,
    ACT_GARRISON_CHOKEPOINT,
    ACT_PAUSE_FACILITY,
    ACT_RESEARCH_COOP_TECH,
    ACT_RESEARCH_DEFENSE_TECH,
    ACT_RESEARCH_ECON_TECH,
    ACT_RESEARCH_UNIT_TECH,
    ACT_RESUME_FACILITY,
    ACT_RETREAT_SILENCE,
    ACT_SCOUT_FRONTIER,
    ACT_SELECT_MAYOR_LEFT,
    ACT_SELECT_MAYOR_RIGHT,
    ACT_TRAIN_HEAVY_AOE,
    ACT_TRAIN_RANGER,
    ACT_TRAIN_SNIPER,
    ACT_TRAIN_SOLDIER,
    ACT_TRANSFER_SURPLUS_TO_ALLY,
    ACT_WAIT_SAVE_GOLD,
    CHOKE_FEAT_DIM,
    GLOBAL_FEAT_DIM,
    NUM_MACRO_ACTIONS,
    REGION_FEAT_DIM,
    BatchVanillaCoopEnv,
    EnvStepBatch,
)
from .topology_preprocess import MAX_REGIONS


@dataclass
class SynthesizedDataset:
    global_feat: torch.Tensor   # [N, 48]
    region_feat: torch.Tensor   # [N, 36, 28]
    choke_feat: torch.Tensor    # [N, 64, 18]
    choke_edges: torch.Tensor   # [N, 64, 2]
    action_mask: torch.Tensor   # [N, 30]
    target_mask: torch.Tensor   # [N, 30, 100]
    actions: torch.Tensor       # [N]
    targets: torch.Tensor       # [N]


def heuristic_utility_policy(obs: EnvStepBatch) -> Tuple[torch.Tensor, torch.Tensor]:
    """Vectorized 65-point domain utility policy respecting fog, noise pull risk, and wave timers."""
    g = obs.global_feat
    R = obs.region_feat
    C = obs.choke_feat
    am = obs.action_mask
    tm = obs.target_mask
    B = g.shape[0]
    dev = g.device

    scores = torch.full((B, am.shape[1]), -1e9, device=dev)
    scores[:, ACT_WAIT_SAVE_GOLD] = 0.05

    hrs_to_wave = g[:, 3] * 240.0
    progress = g[:, 7]
    workers_free = g[:, 21] * 40.0
    food_free = g[:, 22] * 50.0
    energy_free = g[:, 23] * 60.0
    ally_press = g[:, 38]

    # 1. Mayor popup immediate resolution
    scores[:, ACT_SELECT_MAYOR_LEFT] = torch.where(progress < 0.35, 9.5, 8.8)
    scores[:, ACT_SELECT_MAYOR_RIGHT] = torch.where(progress >= 0.35, 9.5, 8.8)

    # 2. Noise safety熔断: if actively clearing an enemy region & gunfire noise + blind Mutant risk spikes, silence & retreat!
    already_clearing = ((R[:, :, 2] > 0.5) & (R[:, :, 0] < 0.5)).any(dim=1)
    max_noise = R[:, :, 23].max(dim=1).values
    max_blind_mut = R[:, :, 22].max(dim=1).values
    snipers = torch.expm1(g[:, 33] * 5.0)
    danger_noise = already_clearing & (max_noise > 0.72) & (max_blind_mut > 0.48) & (snipers < 14.0)
    scores[:, ACT_RETREAT_SILENCE] = torch.where(danger_noise, 8.5, -1.0)

    # 3. Early scouting & mid-game radar vision (uses low-gold ticks + opening Ring-1 reveal)
    explored_mean = g[:, 44]
    gold_now = torch.expm1(g[:, 10] * 8.0)
    scores[:, ACT_SCOUT_FRONTIER] = torch.where(
        explored_mean < 0.22,
        6.35,
        torch.where((explored_mean < 0.65) & (gold_now < 260.0), 6.20, torch.where(explored_mean < 0.65, 3.8, 1.5)),
    )
    scores[:, ACT_BUILD_VISION_TOWER] = torch.where((explored_mean < 0.78) & (progress > 0.22), 4.1, 1.2)

    # 4. Pre-wave fortification & sealing unwalled frontier gaps first before upgrading walls!
    wave_urgent = hrs_to_wave < 38.0
    unwalled_front = ((C[:, :, 3] > 0.5) & (C[:, :, 4] < 0.10)).any(dim=1)
    scores[:, ACT_FORTIFY_CHOKEPOINT] = torch.where(
        wave_urgent,
        7.95,
        torch.where(unwalled_front & (progress > 0.04), 7.25, 4.4),
    )
    scores[:, ACT_GARRISON_CHOKEPOINT] = torch.where(hrs_to_wave < 16.0, 7.1, -0.5)

    # 5. Bottleneck-driven economy growth + Sawmill-first Wood pacing + explicit 2D Tesla Grid Expansion!
    fac_tier = (g[:, 25] * 4.0).round()
    econ_tech = (g[:, 26] * 4.0).round()
    unit_tech = (g[:, 28] * 3.0).round()
    wood_now = torch.expm1(g[:, 11] * 8.0)
    rangers = torch.expm1(g[:, 31] * 5.0)
    soldiers = torch.expm1(g[:, 32] * 5.0)
    heavies = torch.expm1(g[:, 34] * 5.0)
    rax_cnt = (g[:, 30] * 5.0).round()
    rax_idle = g[:, 46] < 0.12
    has_sawmill = g[:, 16] >= 0.22
    has_stone_inc = g[:, 17] >= 0.10

    saving_for_tech = (
        (~wave_urgent)
        & (progress > 0.25)
        & (
            ((fac_tier == 2) & (gold_now >= 1200.0) & (gold_now < 3050.0))
            | ((unit_tech == 1) & (fac_tier >= 3) & (gold_now >= 900.0) & (gold_now < 2050.0))
            | ((unit_tech == 2) & (fac_tier >= 3) & (gold_now >= 1200.0) & (gold_now < 3050.0))
        )
    )
    saving_wood_core = (
        (~wave_urgent)
        & has_sawmill
        & (wood_now < 32.0)
        & (workers_free >= 4.0)
        & (food_free >= 8.0)
        & (energy_free >= 12.0)
        & ((~has_stone_inc) | ((fac_tier == 0) & (food_free < 18.0)))
        & (~am[:, ACT_BUILD_STONE])
        & (~am[:, ACT_EXPAND_TESLA])
        & (~am[:, ACT_BUILD_TECH_FACILITY])
        & (~am[:, ACT_BUILD_POWER])
    )
    scores[:, ACT_WAIT_SAVE_GOLD] = torch.where(saving_for_tech, 6.3, torch.where(saving_wood_core, 5.2, 0.05))

    # Explicit Tesla Tower Grid expansion (`R[:, :, 5]` = real 2D power coverage `[0..1]`, exact 200G+10W)
    tesla_tm = tm[:, ACT_EXPAND_TESLA, :MAX_REGIONS]
    low_cov_ctrl = ((R[:, :, 0] > 0.5) & (R[:, :, 5] < 0.72) & tesla_tm).any(dim=1)
    unpow_res = ((R[:, :, 5] < 0.40) & ((R[:, :, 14] > 0.10) | (R[:, :, 15] > 0.10) | (R[:, :, 12] > 0.15)) & tesla_tm).any(dim=1)
    scores[:, ACT_EXPAND_TESLA] = torch.where(
        has_sawmill & (energy_free >= 10.0) & (low_cov_ctrl & ((~has_stone_inc) | unwalled_front | (food_free < 16.0))),
        7.55,
        torch.where(has_sawmill & (energy_free >= 12.0) & (low_cov_ctrl | unpow_res), 6.65, 3.60),
    )

    # Exact Vanilla Energy Discipline (Tent=1E, Cottage=3E, StoneHouse=10E, Foundry=50E): NEVER let Energy drop near 0!
    scores[:, ACT_BUILD_POWER] = torch.where(
        energy_free < 12.0,
        8.20,
        torch.where(energy_free < 28.0, 7.65, torch.where((fac_tier == 2) & (energy_free < 62.0), 7.45, 1.4)),
    )
    scores[:, ACT_BUILD_FOOD] = torch.where(food_free < 18.0, 7.40, 1.6)
    scores[:, ACT_EXPAND_HOUSING] = torch.where(
        (~wave_urgent) & (~saving_for_tech) & (~saving_wood_core) & (energy_free >= 6.0),
        torch.where((workers_free < 10.0) & (food_free >= 6.0), 7.25, 6.15),
        2.2,
    )
    scores[:, ACT_BUILD_WOOD] = torch.where(g[:, 16] < 0.22, 7.75, torch.where(g[:, 16] < 0.55, 6.85, torch.where(g[:, 16] < 0.80, 5.2, 1.9)))
    scores[:, ACT_BUILD_STONE] = torch.where(g[:, 17] < 0.14, 7.60, torch.where(g[:, 17] < 0.35, 5.8, 2.3))
    scores[:, ACT_BUILD_IRON] = torch.where((progress > 0.08) & (g[:, 18] < 0.14), 6.85, torch.where(g[:, 18] < 0.32, 5.5, 2.3))
    scores[:, ACT_BUILD_OIL] = 7.75

    # 6. Tech progression & Combined-Arms military scaling (First Barracks -> Rangers/Soldiers -> Snipers -> Foundry/AdvUnitCenter/Thanatos!)
    need_eng_center = (fac_tier >= 3) & (unit_tech >= 2) & (heavies < 1.0)
    scores[:, ACT_BUILD_MILITARY_PROD] = torch.where(
        need_eng_center,
        7.60,
        torch.where(
            rax_cnt < 1.0,
            7.85,
            torch.where((rax_cnt < 2.0) & (progress > 0.22), 6.95, torch.where((rax_cnt < 4.0) & (progress > 0.42), 6.45, 2.6)),
        ),
    )
    need_ww_for_farms = (fac_tier == 0) & ((food_free < 14.0) | (rax_cnt >= 1.0) | (progress > 0.08))
    scores[:, ACT_BUILD_TECH_FACILITY] = torch.where(need_ww_for_farms | (rax_cnt >= 1.0), 7.45, 5.80)
    scores[:, ACT_RESEARCH_DEFENSE_TECH] = 6.90
    scores[:, ACT_RESEARCH_UNIT_TECH] = 7.25
    scores[:, ACT_RESEARCH_ECON_TECH] = torch.where(econ_tech == 0, 7.50, 6.75)
    scores[:, ACT_RESEARCH_COOP_TECH] = 5.50
    if scores.shape[1] > ACT_RESUME_FACILITY:
        ew_starved = (energy_free < 1.5) & (workers_free < 4.0)
        paused_wk = g[:, 64] * 20.0 if g.shape[1] > 64 else torch.zeros_like(workers_free)
        scores[:, ACT_PAUSE_FACILITY] = torch.where(ew_starved, 8.90, -1.50)
        scores[:, ACT_RESUME_FACILITY] = torch.where((paused_wk >= 3.5) & (energy_free >= 14.0) & (workers_free >= 10.0), 7.80, -1.00)

    has_mutants = g[:, 5] > 0.05
    scores[:, ACT_TRAIN_RANGER] = torch.where((rangers < 10.0) & (progress < 0.32), torch.where(rax_idle, 6.60, 5.2), 0.6)
    scores[:, ACT_TRAIN_SOLDIER] = torch.where(
        soldiers < 14.0,
        torch.where(has_mutants & (progress < 0.14), 3.4, torch.where(rax_idle, 6.68, 5.4)),
        2.4,
    )
    scores[:, ACT_TRAIN_SNIPER] = torch.where((~saving_for_tech) & (snipers < 48.0), torch.where(rax_idle, 6.78, 5.6), 2.5)
    scores[:, ACT_TRAIN_HEAVY_AOE] = torch.where(heavies < 18.0, 7.85, 5.8)

    # 7. Non-interrupting Territory Expansion (only dispatch when squad has >= 6 units & is NOT already clearing!)
    army_ready = (rangers + soldiers * 1.6 + snipers * 1.8 + heavies * 6.0) >= 8.5
    idle_clear = am[:, ACT_CLEAR_REGION] & (~already_clearing) & army_ready & (~wave_urgent) & (~danger_noise)
    scores[:, ACT_CLEAR_REGION] = torch.where(idle_clear, 6.05, -1.0)
    ally_threat_est = torch.expm1(ally_press * 6.8)
    own_rescue_pwr = rangers * 7.8 + soldiers * 18.9 + snipers * 18.9 + heavies * 123.2
    safe_to_rescue = (ally_press > 0.25) & (own_rescue_pwr >= ally_threat_est * 0.85)
    scores[:, ACT_DISPATCH_SQUAD_TO_ALLY] = torch.where(safe_to_rescue, 7.0, -1.0)
    scores[:, ACT_TRANSFER_SURPLUS_TO_ALLY] = torch.where(ally_press > 0.20, 5.2, 1.0)
    scores[:, ACT_CONTRIBUTE_WONDER] = 4.9

    # Mask illegal actions + small Gumbel exploration jitter for trajectory diversity
    jitter = torch.rand_like(scores) * 0.45
    masked_scores = torch.where(am, scores + jitter, torch.full_like(scores, -1e9))
    act_id = masked_scores.argmax(dim=-1)

    # Pick highest-value valid spatial target for chosen action
    b_idx = torch.arange(B, device=dev)
    valid_t = tm[b_idx, act_id]  # [B, 100]

    reg_pref = (
        R[:, :, 11] * 1.5
        + R[:, :, 12]
        + R[:, :, 14] * 1.5
        + R[:, :, 15] * 1.5
        + R[:, :, 4] * 1.2
        - R[:, :, 6] * 0.8
        - R[:, :, 22] * 1.1
    )
    tesla_reg_pref = (
        (1.0 - R[:, :, 5]) * 4.0
        + R[:, :, 0] * 2.5
        + R[:, :, 14] * 3.0
        + R[:, :, 15] * 2.0
        + R[:, :, 11] * 1.4
        + R[:, :, 12] * 1.0
        - R[:, :, 6] * 0.6
    )
    is_tesla_act = (act_id == ACT_EXPAND_TESLA).unsqueeze(1)
    reg_pref_eff = torch.where(is_tesla_act, tesla_reg_pref, reg_pref)
    unwalled_bonus = ((C[:, :, 3] > 0.5) & (C[:, :, 4] < 0.10)).float() * 4.5
    chk_pref = C[:, :, 8] * 3.0 + C[:, :, 3] * 2.5 + unwalled_bonus + C[:, :, 10] * 3.5 - C[:, :, 4] * 2.2
    all_t_pref = torch.cat([reg_pref_eff, chk_pref], dim=1) + torch.rand_like(valid_t, dtype=torch.float32) * 0.15
    masked_t_pref = torch.where(valid_t, all_t_pref, torch.full_like(all_t_pref, -1e9))
    tgt_id = masked_t_pref.argmax(dim=-1)
    return act_id, tgt_id


def apply_d4_symmetry_augmentation(ds: SynthesizedDataset) -> SynthesizedDataset:
    """Applies all 8 D4 dihedral symmetries (4 rotations x 2 mirror flips) to 2D directional features."""
    g_list, r_list, c_list = [], [], []
    for flip in (False, True):
        for rot_k in range(4):
            g_aug = ds.global_feat.clone()
            r_aug = ds.region_feat.clone()
            c_aug = ds.choke_feat.clone()

            for arr, ix, iy in ((g_aug, 8, 9), (r_aug, 8, 9), (c_aug, 11, 12)):
                vx = arr[..., ix].clone()
                vy = -arr[..., iy].clone() if flip else arr[..., iy].clone()
                if rot_k == 1:
                    nx, ny = -vy, vx
                elif rot_k == 2:
                    nx, ny = -vx, -vy
                elif rot_k == 3:
                    nx, ny = vy, -vx
                else:
                    nx, ny = vx, vy
                arr[..., ix] = nx
                arr[..., iy] = ny

            g_list.append(g_aug)
            r_list.append(r_aug)
            c_list.append(c_aug)

    return SynthesizedDataset(
        global_feat=torch.cat(g_list, dim=0),
        region_feat=torch.cat(r_list, dim=0),
        choke_feat=torch.cat(c_list, dim=0),
        choke_edges=ds.choke_edges.repeat(8, 1, 1),
        action_mask=ds.action_mask.repeat(8, 1),
        target_mask=ds.target_mask.repeat(8, 1, 1),
        actions=ds.actions.repeat(8),
        targets=ds.targets.repeat(8),
    )


@torch.no_grad()
def synthesize_coldstart_trajectories(
    env: BatchVanillaCoopEnv,
    rollout_steps: int = 160,
    augment_d4: bool = True,
    filter_winners: bool = True,
    max_augmented_samples: int = 128_000,
) -> SynthesizedDataset:
    """Vectorized trajectory rollout retaining winning/high-survival episodes and applying D4x8 symmetry."""
    obs = env.reset()
    B = env.B
    T = int(rollout_steps)

    # Pre-allocate compact CPU trajectory ring [T, B, ...] (zero Python per-env loops!)
    hist_g = torch.empty((T, B, GLOBAL_FEAT_DIM), dtype=torch.float32)
    hist_r = torch.empty((T, B, 36, REGION_FEAT_DIM), dtype=torch.float32)
    hist_c = torch.empty((T, B, 64, CHOKE_FEAT_DIM), dtype=torch.float32)
    hist_e = torch.empty((T, B, 64, 2), dtype=torch.long)
    hist_am = torch.empty((T, B, NUM_MACRO_ACTIONS), dtype=torch.bool)
    hist_tm = torch.empty((T, B, NUM_MACRO_ACTIONS, 100), dtype=torch.bool)
    hist_a = torch.empty((T, B), dtype=torch.long)
    hist_t = torch.empty((T, B), dtype=torch.long)
    hist_ep_id = torch.empty((T, B), dtype=torch.long)

    cur_ep_id = torch.arange(B, dtype=torch.long)
    next_ep_counter = B
    winning_ep_ids = set()

    for step_t in range(T):
        act_id, tgt_id = heuristic_utility_policy(obs)
        hist_g[step_t].copy_(obs.global_feat, non_blocking=True)
        hist_r[step_t].copy_(obs.region_feat, non_blocking=True)
        hist_c[step_t].copy_(obs.choke_feat, non_blocking=True)
        hist_e[step_t].copy_(obs.choke_edges, non_blocking=True)
        hist_am[step_t].copy_(obs.action_mask, non_blocking=True)
        hist_tm[step_t].copy_(obs.target_mask, non_blocking=True)
        hist_a[step_t].copy_(act_id, non_blocking=True)
        hist_t[step_t].copy_(tgt_id, non_blocking=True)
        hist_ep_id[step_t] = cur_ep_id

        obs, _rew, done, _info = env.step(act_id, tgt_id)
        if done.any():
            done_cpu = done.cpu()
            if filter_winners:
                qual_cpu = (env.won | ((env.hour.float() / env.max_hours.float().clamp(min=1.0)) >= 0.82)).cpu()
                for b_done in torch.nonzero(done_cpu & qual_cpu, as_tuple=False).squeeze(-1).tolist():
                    winning_ep_ids.add(int(cur_ep_id[b_done].item()))
            for b_done in torch.nonzero(done_cpu, as_tuple=False).squeeze(-1).tolist():
                cur_ep_id[b_done] = next_ep_counter
                next_ep_counter += 1
            obs = env.reset(done)

    if torch.cuda.is_available():
        torch.cuda.synchronize()

    N_all = T * B
    flat_ep = hist_ep_id.reshape(N_all)
    if filter_winners and len(winning_ep_ids) > 0:
        win_tensor = torch.tensor(sorted(winning_ep_ids), dtype=torch.long)
        keep_mask = torch.isin(flat_ep, win_tensor)
        if int(keep_mask.sum().item()) < max(512, B * 2):
            keep_mask = torch.ones(N_all, dtype=torch.bool)
    else:
        keep_mask = torch.ones(N_all, dtype=torch.bool)

    kept_indices = torch.nonzero(keep_mask, as_tuple=False).squeeze(-1)
    max_base = max(1024, max_augmented_samples // (8 if augment_d4 else 1))
    if kept_indices.numel() > max_base:
        perm = torch.randperm(kept_indices.numel())[:max_base]
        kept_indices = kept_indices[perm]

    base_ds = SynthesizedDataset(
        global_feat=hist_g.reshape(N_all, GLOBAL_FEAT_DIM)[kept_indices],
        region_feat=hist_r.reshape(N_all, 36, REGION_FEAT_DIM)[kept_indices],
        choke_feat=hist_c.reshape(N_all, 64, CHOKE_FEAT_DIM)[kept_indices],
        choke_edges=hist_e.reshape(N_all, 64, 2)[kept_indices],
        action_mask=hist_am.reshape(N_all, NUM_MACRO_ACTIONS)[kept_indices],
        target_mask=hist_tm.reshape(N_all, NUM_MACRO_ACTIONS, 100)[kept_indices],
        actions=hist_a.reshape(N_all)[kept_indices],
        targets=hist_t.reshape(N_all)[kept_indices],
    )
    return apply_d4_symmetry_augmentation(base_ds) if augment_d4 else base_ds
