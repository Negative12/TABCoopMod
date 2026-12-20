"""GPU-Vectorized 2D Positioned Zombie Particle & Sentry-Post Simulator (v14).

Replaces abstract stochastic `p_leak` dice rolls and instantaneous wave-damage teleportation
with a lightweight, physically honest 2D spatial simulation:
- `K_TOTAL = 224` positioned zombie entities/clusters per parallel environment:
    - `0..31`   : exact `count=1` individual near-perimeter roaming zombies (32 angular sectors);
    - `32..55`  : near-perimeter roaming mini-packs (`d_cc <= 58` cells);
    - `56..71`  : exact individual Bosses (Mutants & Giants) at real `(x, y)` map coordinates;
    - `72..159` : mid/outer wild spatial sub-clusters (sleeping until noise-woken or Final Swarm);
    - `160..223`: dynamic wave columns, Doom Village raids, ally-collapse spillovers, and
                  infected-house avalanche spawns;
- Offline precomputed `64x64` obstacle-avoiding Dijkstra flow field (`O(1)` lookup, zero runtime A*);
- `1:1` parity with `LiveTacticalMicro` automatic frontier sentry splitting (`K_FR = 12` active
  frontier posts): open flanks automatically receive 1..2 patrolling units from the standing army
  (Rangers prioritized), while leftover army forms the mobile strike/garrison squad.
- Zero physical collision or per-zombie target loops: per-post vectorized `scatter_add_` combat
  preserving exact `ZXRules.dat` DPS, Chubby body-blocking, Sniper overkill caps, Harpy Tier-1
  wall vaulting, Venom armor-bypassing acid spit, and `CoopTech` bonuses.
"""

from __future__ import annotations

import math
from pathlib import Path
from typing import Optional, Tuple
import numpy as np
import torch

from .map_schema import (
    BOSS_KIND_GIANT,
    BOSS_KIND_MUTANT,
    GIANT_BTK_WEIGHT,
    MUTANT_BTK_WEIGHT,
    NUM_ZOMBIE_TIERS,
)
from .spatial_preprocess import (
    FLOW_RES,
    K_DOOM,
    K_INDIV_ROAM,
    K_NEAR,
    K_WILD,
    PSTATE_ALERT_MARCH,
    PSTATE_DEAD,
    PSTATE_ROAM_NEAR,
    PSTATE_SLEEP_WILD,
    PSTATE_WAVE_MARCH,
)
from .topology_preprocess import MAX_CHOKEPOINTS, MAX_PLAYERS, MAX_REGIONS

K_DYN = 64
K_TOTAL = K_WILD + K_DYN  # 224 positioned zombie entities / clusters per env
K_FR = 16                 # Up to 16 active frontier + intact inner fallback defense posts per env
K_CRATES = 8              # Authentic 2D ground pickup crates (3 near, 3 mid, 2 outer)
N_SUBSTEPS_PER_HOUR = 1   # 1.0h (2.5s real-time) with 3-point segment anti-tunneling clamp (~1.14x total PPO cost!)

# Exact Vanilla zombie speeds in world cells per 1.0h tick (`RunSpeed * 2.5s`, `vanilla_zxrules_full.json` & `CMovable.cs`):
# [Weak(0.40/s), Med/Worker(1.75/s), Dressed(1.75/s), Chubby(1.75/s), Venom(1.75/s), Harpy(5.00/s)]
TIER_SPEED_1H = (1.00, 4.38, 4.38, 4.38, 4.38, 12.50)
MUTANT_SPEED_1H = 15.00   # 6.00 cells/s * 2.5s
GIANT_SPEED_1H = 10.00    # 4.00 cells/s * 2.5s


def resolve_spatial_companion_path(graphs_npz_path: str | Path) -> Optional[Path]:
    """Finds `<stem>_spatial.npz` next to `<stem>_graphs.npz`, if present on disk."""
    p = Path(graphs_npz_path)
    cand1 = p.with_name(p.name.replace("_graphs.npz", "_spatial.npz")) if p.name.endswith("_graphs.npz") else None
    if cand1 is not None and cand1.exists():
        return cand1
    cand2 = p.with_name(p.stem + "_spatial.npz")
    if cand2.exists():
        return cand2
    return None


class SpatialZombieSimulator:
    """Batched GPU 2D spatial zombie particle & frontier-sentry simulation layer."""

    def __init__(
        self,
        graphs_npz_path: str | Path,
        batch_size: int,
        device: torch.device,
        seed: int = 42,
        spatial_npz_path: Optional[str | Path] = None,
    ) -> None:
        self.B = int(batch_size)
        self.device = device
        self.gen = torch.Generator(device=device)
        self.gen.manual_seed(int(seed) + 17001)

        sp_path = Path(spatial_npz_path) if spatial_npz_path is not None else resolve_spatial_companion_path(graphs_npz_path)
        self.has_baked_spatial = (sp_path is not None) and sp_path.exists()

        if self.has_baked_spatial:
            with np.load(sp_path) as raw:
                self.flow_res = int(raw["flow_res"])
                self.c_grid_n = torch.tensor(raw["grid_n"], dtype=torch.float32, device=device)  # [N]
                # Keep flow_field in int8 in VRAM (~3-5 MB), convert on lookup
                self.c_flow_i8 = torch.tensor(raw["flow_field"], dtype=torch.int8, device=device)  # [N, 3, 2, R, R]
                self.c_init_xy = torch.tensor(raw["init_xy"], dtype=torch.float32, device=device)  # [N, 3, 160, 2]
                self.c_init_counts = torch.tensor(raw["init_counts"], dtype=torch.float32, device=device)  # [N, 3, 160, 6]
                self.c_init_boss = torch.tensor(raw["init_boss_kind"], dtype=torch.uint8, device=device)  # [N, 3, 160]
                self.c_init_reg = torch.tensor(raw["init_reg"], dtype=torch.long, device=device)  # [N, 3, 160]
                self.c_init_state = torch.tensor(raw["init_state"], dtype=torch.uint8, device=device)  # [N, 3, 160]
                self.c_doom_xy = torch.tensor(raw["doom_xy"], dtype=torch.float32, device=device)  # [N, 8, 2]
                self.c_doom_reg = torch.tensor(raw["doom_reg"], dtype=torch.long, device=device)  # [N, 8]
        else:
            self.flow_res = FLOW_RES
            self.c_grid_n = None
            self.c_flow_i8 = None
            self.c_init_xy = None
            self.c_init_counts = None
            self.c_init_boss = None
            self.c_init_reg = None
            self.c_init_state = None
            self.c_doom_xy = None
            self.c_doom_reg = None

        # Constant LUTs
        self.tier_speed_1h = torch.tensor(TIER_SPEED_1H, dtype=torch.float32, device=device)  # [6]
        self.btk_w = torch.tensor([1.0, 1.6, 1.8, 6.0, 3.0, 3.0], dtype=torch.float32, device=device)  # [6]

        # Dynamic per-env particle tensors [B, K_TOTAL, ...]
        B = self.B
        self.env_grid_n = torch.full((B,), 512.0, dtype=torch.float32, device=device)
        self.p_xy = torch.zeros((B, K_TOTAL, 2), dtype=torch.float32, device=device)
        self.p_home_xy = torch.zeros((B, K_TOTAL, 2), dtype=torch.float32, device=device)
        self.p_counts = torch.zeros((B, K_TOTAL, NUM_ZOMBIE_TIERS), dtype=torch.float32, device=device)
        self.p_boss_kind = torch.zeros((B, K_TOTAL), dtype=torch.uint8, device=device)
        self.p_boss_hp = torch.zeros((B, K_TOTAL), dtype=torch.float32, device=device)
        self.p_reg = torch.full((B, K_TOTAL), -1, dtype=torch.long, device=device)
        self.p_state = torch.zeros((B, K_TOTAL), dtype=torch.uint8, device=device)
        self.p_is_wave = torch.zeros((B, K_TOTAL), dtype=torch.bool, device=device)
        self.p_in_reg_pool = torch.zeros((B, K_TOTAL), dtype=torch.bool, device=device)
        self.p_dyn_cursor = torch.zeros((B,), dtype=torch.long, device=device)

        # Debounce telemetry flags so 1 multi-substep wave breach or stray bite counts cleanly once
        self.wave_breach_logged = torch.zeros((B,), dtype=torch.bool, device=device)
        self.last_stray_leak_h = torch.full((B,), -99, dtype=torch.long, device=device)
        self.active_wave_remaining_btk = torch.zeros((B,), dtype=torch.float32, device=device)

        # Cached frontier defense geometry & sentry counts (updated once per 1h)
        self.last_sentry_total = torch.zeros((B,), dtype=torch.float32, device=device)
        self.last_open_frontiers = torch.zeros((B,), dtype=torch.float32, device=device)
        self.last_guarded_frontiers = torch.zeros((B,), dtype=torch.float32, device=device)

        # Authentic 2D map ground resource pickups (`Gold/Wood/Stone/Iron` crates; safe-collected only when explored & zombie-free!)
        self.crate_xy = torch.zeros((B, K_CRATES, 2), dtype=torch.float32, device=device)
        self.crate_kind = torch.zeros((B, K_CRATES), dtype=torch.long, device=device)
        self.crate_amt = torch.zeros((B, K_CRATES), dtype=torch.float32, device=device)
        self.crate_reg = torch.zeros((B, K_CRATES), dtype=torch.long, device=device)
        self.crate_collected = torch.ones((B, K_CRATES), dtype=torch.bool, device=device)
        self.ep_crates_collected = torch.zeros((B,), dtype=torch.float32, device=device)

    def reset_envs(
        self,
        idx: torch.Tensor,
        env: object,
    ) -> None:
        """Initializes all `K_TOTAL = 224` particle slots for reset batch indices `idx`."""
        n = idx.numel()
        if n == 0:
            return
        dev = self.device
        m_idx = env.map_idx[idx]
        slot = env.ai_slot[idx].clamp(0, MAX_PLAYERS - 1)
        d_scale = env.difficulty_scale

        # Clear all slots first
        self.p_xy[idx] = 0.0
        self.p_home_xy[idx] = 0.0
        self.p_counts[idx] = 0.0
        self.p_boss_kind[idx] = 0
        self.p_boss_hp[idx] = 0.0
        self.p_reg[idx] = -1
        self.p_state[idx] = PSTATE_DEAD
        self.p_is_wave[idx] = False
        self.p_in_reg_pool[idx] = False
        self.p_dyn_cursor[idx] = 0
        self.wave_breach_logged[idx] = False
        self.last_stray_leak_h[idx] = -99
        self.active_wave_remaining_btk[idx] = 0.0

        if self.has_baked_spatial:
            self.env_grid_n[idx] = self.c_grid_n[m_idx]
            xy = self.c_init_xy[m_idx, slot]                   # [n, 160, 2]
            cnt = self.c_init_counts[m_idx, slot] * d_scale    # [n, 160, 6]
            boss = self.c_init_boss[m_idx, slot]               # [n, 160]
            reg = self.c_init_reg[m_idx, slot]                 # [n, 160]
            st = self.c_init_state[m_idx, slot]                # [n, 160]

            # Slots `0..31` (`K_INDIV_ROAM`): exact count=1 individual near-perimeter roamers (`PSTATE_ROAM_NEAR`).
            # Slots `32..55` (near-perimeter packs of 30..100 zombies): start `PSTATE_SLEEP_WILD` like real TAB
            # (they stand still until noise-woken, cleared, or Final Swarm; lone walkers detach from them over time!).
            indiv_m = (st[:, :K_INDIV_ROAM] == PSTATE_ROAM_NEAR)
            if indiv_m.any():
                c_sub = cnt[:, :K_INDIV_ROAM]
                c_sub = torch.where(c_sub > 0.05, torch.ones_like(c_sub), torch.zeros_like(c_sub))
                cnt[:, :K_INDIV_ROAM] = c_sub
            pack_m = st[:, K_INDIV_ROAM:K_NEAR] == PSTATE_ROAM_NEAR
            if pack_m.any():
                st[:, K_INDIV_ROAM:K_NEAR] = torch.where(
                    pack_m,
                    torch.full_like(st[:, K_INDIV_ROAM:K_NEAR], PSTATE_SLEEP_WILD),
                    st[:, K_INDIV_ROAM:K_NEAR],
                )

            # Zero out any slot that landed on home_reg or ally_reg
            h_reg = env.home_reg[idx].unsqueeze(1)
            a_reg = env.ally_reg[idx].unsqueeze(1)
            in_safe_r = (reg == h_reg) | (env.has_ally_cc[idx].unsqueeze(1) & (reg == a_reg))
            # Only kill outer/boss slots inside home_reg; keep near-perimeter roamers (`0..55`) outside 22 cells!
            cc_xy = env.reg_cent[idx, env.home_reg[idx]].unsqueeze(1)
            d_cc = torch.norm(xy - cc_xy, dim=-1)
            kill_m = (d_cc < 21.0) | (in_safe_r & (torch.arange(K_WILD, device=dev).unsqueeze(0) >= K_NEAR))
            st = torch.where(kill_m, torch.zeros_like(st), st)
            cnt = torch.where(kill_m.unsqueeze(-1), torch.zeros_like(cnt), cnt)
            boss = torch.where(kill_m, torch.zeros_like(boss), boss)

            boss_hp = torch.where(
                boss == BOSS_KIND_MUTANT,
                torch.full_like(d_cc, MUTANT_BTK_WEIGHT),
                torch.where(boss == BOSS_KIND_GIANT, torch.full_like(d_cc, GIANT_BTK_WEIGHT), torch.zeros_like(d_cc)),
            )

            self.p_xy[idx, :K_WILD] = xy
            self.p_home_xy[idx, :K_WILD] = xy
            self.p_counts[idx, :K_WILD] = cnt
            self.p_boss_kind[idx, :K_WILD] = boss
            self.p_boss_hp[idx, :K_WILD] = boss_hp
            self.p_reg[idx, :K_WILD] = reg
            self.p_state[idx, :K_WILD] = st
            self.p_in_reg_pool[idx, :K_WILD] = st != PSTATE_DEAD
        else:
            # Analytic fallback from region_centroids / region_zombies / region_bosses (for ad-hoc test corpora)
            rc = env.reg_cent[idx]             # [n, 36, 2]
            max_coord = rc.amax(dim=(1, 2))
            self.env_grid_n[idx] = torch.where(max_coord <= 132.0, 128.0, torch.where(max_coord <= 264.0, 256.0, 512.0))
            rz = env.reg_zombies[idx]          # [n, 36, 6]
            r_valid = env.reg_valid[idx]       # [n, 36]
            h_reg = env.home_reg[idx]
            cc_xy = rc[torch.arange(n, device=dev), h_reg]  # [n, 2]
            # Place one roaming slot per adjacent wild region at 28 cells toward it + wild cluster at centroid
            for r_i in range(MAX_REGIONS):
                valid_r = r_valid[:, r_i] & (h_reg != r_i) & (rz[:, r_i].sum(dim=-1) > 1.0)
                if not valid_r.any():
                    continue
                d_vec = rc[:, r_i] - cc_xy
                d_norm = torch.norm(d_vec, dim=-1, keepdim=True).clamp(min=1.0)
                dir_u = d_vec / d_norm
                near_xy = cc_xy + dir_u * torch.minimum(d_norm * 0.65, torch.full_like(d_norm, 32.0))
                slot_near = r_i % K_INDIV_ROAM
                slot_out = K_NEAR + K_DOOM + (r_i % 64)
                # 1 lone walker near edge
                w_cnt = torch.zeros((n, NUM_ZOMBIE_TIERS), dtype=torch.float32, device=dev)
                w_cnt[:, 0] = 1.0
                self.p_xy[idx[valid_r], slot_near] = near_xy[valid_r]
                self.p_home_xy[idx[valid_r], slot_near] = near_xy[valid_r]
                self.p_counts[idx[valid_r], slot_near] = w_cnt[valid_r]
                self.p_reg[idx[valid_r], slot_near] = r_i
                self.p_state[idx[valid_r], slot_near] = PSTATE_ROAM_NEAR
                self.p_in_reg_pool[idx[valid_r], slot_near] = True
                # Remaining region cluster at centroid
                self.p_xy[idx[valid_r], slot_out] = rc[valid_r, r_i]
                self.p_home_xy[idx[valid_r], slot_out] = rc[valid_r, r_i]
                self.p_counts[idx[valid_r], slot_out] = rz[valid_r, r_i]
                self.p_reg[idx[valid_r], slot_out] = r_i
                self.p_state[idx[valid_r], slot_out] = PSTATE_SLEEP_WILD
                self.p_in_reg_pool[idx[valid_r], slot_out] = True

        # Initialize 8 authentic 2D map resource crates across 3 rings (3 near 15..26, 3 mid 28..50, 2 outer 52..80)
        cc_xy_c = env.reg_cent[idx, env.home_reg[idx]].unsqueeze(1)  # [n, 1, 2]
        gn_c = self.env_grid_n[idx].unsqueeze(1)                      # [n, 1]
        r_min = torch.tensor([15.0, 16.0, 18.0, 28.0, 32.0, 36.0, 52.0, 60.0], dtype=torch.float32, device=dev).unsqueeze(0)
        r_max = torch.tensor([22.0, 24.0, 26.0, 38.0, 44.0, 50.0, 68.0, 80.0], dtype=torch.float32, device=dev).unsqueeze(0)
        c_rad = r_min + torch.rand((n, K_CRATES), generator=self.gen, device=dev) * (r_max - r_min)
        # Spread crates evenly around 360 deg with jitter
        base_ang = torch.linspace(0.0, 2.0 * math.pi * ((K_CRATES - 1.0) / K_CRATES), K_CRATES, device=dev).unsqueeze(0)
        c_ang = base_ang + torch.rand((n, 1), generator=self.gen, device=dev) * (2.0 * math.pi) + (torch.rand((n, K_CRATES), generator=self.gen, device=dev) - 0.5) * 0.55
        cx = torch.minimum((cc_xy_c[:, :, 0] + torch.cos(c_ang) * c_rad).clamp(min=8.0), gn_c - 9.0)
        cy = torch.minimum((cc_xy_c[:, :, 1] + torch.sin(c_ang) * c_rad).clamp(min=8.0), gn_c - 9.0)
        c_xy = torch.stack([cx, cy], dim=-1)  # [n, 8, 2]
        # Map each crate to its nearest valid graph region; mid/outer crates (3..7) strictly map to non-home regions
        # so fog-of-war & regional clearing honestly gate outer resource piles!
        rc_n = env.reg_cent[idx]  # [n, 36, 2]
        d2_cr = ((c_xy.unsqueeze(2) - rc_n.unsqueeze(1)) ** 2).sum(dim=-1)  # [n, 8, 36]
        valid_m = env.reg_valid[idx].unsqueeze(1).expand(n, K_CRATES, MAX_REGIONS).clone()
        r_arange = torch.arange(MAX_REGIONS, device=dev).view(1, 1, MAX_REGIONS)
        is_home_r = r_arange == env.home_reg[idx].view(n, 1, 1)
        has_other = (valid_m[:, 3:, :] & (~is_home_r)).any(dim=-1, keepdim=True)
        valid_m[:, 3:, :] = torch.where(has_other, valid_m[:, 3:, :] & (~is_home_r), valid_m[:, 3:, :])
        d2_cr = torch.where(valid_m, d2_cr, torch.full_like(d2_cr, 1e9))
        c_reg = d2_cr.argmin(dim=-1)  # [n, 8]
        self.crate_xy[idx] = c_xy
        self.crate_reg[idx] = c_reg
        self.crate_kind[idx] = torch.tensor([0, 1, 2, 0, 1, 2, 3, 0], dtype=torch.long, device=dev).unsqueeze(0).expand(n, -1)
        self.crate_amt[idx] = torch.tensor([120.0, 16.0, 12.0, 150.0, 20.0, 14.0, 12.0, 200.0], dtype=torch.float32, device=dev).unsqueeze(0).expand(n, -1)
        self.crate_collected[idx] = False
        self.ep_crates_collected[idx] = 0.0

    def _lookup_flow(
        self,
        env: object,
        b_idx: torch.Tensor,
        xy: torch.Tensor,
    ) -> torch.Tensor:
        """Returns `[B, K, 2]` unit obstacle-avoiding flow vector toward each env's CC."""
        dev = self.device
        cc_xy = env.reg_cent[b_idx, env.home_reg[b_idx]].unsqueeze(1)  # [B, 1, 2]
        if not self.has_baked_spatial:
            vec = cc_xy - xy
            nrm = torch.norm(vec, dim=-1, keepdim=True).clamp(min=1e-4)
            return vec / nrm

        R = self.flow_res
        gn = self.env_grid_n[b_idx].view(-1, 1)  # [B, 1]
        scale = gn / float(R)
        gx = (xy[:, :, 0] / scale).long().clamp(0, R - 1)  # [B, K]
        gy = (xy[:, :, 1] / scale).long().clamp(0, R - 1)  # [B, K]

        m_b = env.map_idx[b_idx].unsqueeze(1).expand_as(gx)
        s_b = env.ai_slot[b_idx].clamp(0, MAX_PLAYERS - 1).unsqueeze(1).expand_as(gx)
        fx = self.c_flow_i8[m_b, s_b, 0, gy, gx].float() / 127.0
        fy = self.c_flow_i8[m_b, s_b, 1, gy, gx].float() / 127.0
        fvec = torch.stack([fx, fy], dim=-1)  # [B, K, 2]
        # Near CC (< 14 cells), point smoothly straight to exact CC coordinate
        vec_cc = cc_xy - xy
        d_cc = torch.norm(vec_cc, dim=-1, keepdim=True).clamp(min=1e-4)
        direct = vec_cc / d_cc
        use_direct = (d_cc < 14.0) | (torch.norm(fvec, dim=-1, keepdim=True) < 0.15)
        return torch.where(use_direct, direct, fvec)

    def _detract_from_region_pool(
        self,
        env: object,
        b_idx: torch.Tensor,
        woke_mask: torch.Tensor,
    ) -> None:
        """When wild particles wake into ALERT_MARCH (leaving their home region), subtract once from `reg_zombies/bosses`."""
        to_pull = woke_mask & self.p_in_reg_pool[b_idx] & (self.p_reg[b_idx] >= 0)
        if not to_pull.any():
            return
        dev = self.device
        B = b_idx.numel()
        self.p_in_reg_pool[b_idx] = self.p_in_reg_pool[b_idx] & (~to_pull)

        r_ids = self.p_reg[b_idx].clamp(0, MAX_REGIONS - 1)  # [B, K]
        m_f = to_pull.float().unsqueeze(-1)
        pull_cnt = self.p_counts[b_idx] * m_f  # [B, K, 6]
        reg_sub = torch.zeros((B, MAX_REGIONS, NUM_ZOMBIE_TIERS), dtype=torch.float32, device=dev)
        reg_sub.scatter_add_(1, r_ids.unsqueeze(-1).expand(-1, -1, NUM_ZOMBIE_TIERS), pull_cnt)
        env.reg_zombies[b_idx] = (env.reg_zombies[b_idx] - reg_sub).clamp(min=0.0)

        # Also deduct woken individual Mutants / Giants from region boss counts
        mut_m = (to_pull & (self.p_boss_kind[b_idx] == BOSS_KIND_MUTANT)).float()
        if mut_m.any():
            m_sub = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
            m_sub.scatter_add_(1, r_ids, mut_m)
            env.reg_mutants[b_idx] = (env.reg_mutants[b_idx] - m_sub).clamp(min=0.0)
        gnt_m = (to_pull & (self.p_boss_kind[b_idx] == BOSS_KIND_GIANT)).float()
        if gnt_m.any():
            g_sub = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
            g_sub.scatter_add_(1, r_ids, gnt_m)
            env.reg_giants[b_idx] = (env.reg_giants[b_idx] - g_sub).clamp(min=0.0)

    def sync_clear_region(
        self,
        c_b: torch.Tensor,
        c_r: torch.Tensor,
        surv_ratio: torch.Tensor,
        cleared_mask: torch.Tensor,
    ) -> None:
        """Keeps wild sleeping/roaming particles locked in sync when `ACT_CLEAR_REGION` kills zombies in `(c_b, c_r)`."""
        if c_b.numel() == 0:
            return
        # Particles still belonging to cleared region's static wild pool
        in_r = (
            (self.p_reg[c_b] == c_r.unsqueeze(1))
            & self.p_in_reg_pool[c_b]
            & ((self.p_state[c_b] == PSTATE_SLEEP_WILD) | (self.p_state[c_b] == PSTATE_ROAM_NEAR))
        )
        if not in_r.any():
            return
        sr = surv_ratio.clamp(0.0, 1.0).unsqueeze(1)
        scale = torch.where(in_r, sr, torch.ones_like(sr))
        self.p_counts[c_b] *= scale.unsqueeze(-1)
        self.p_boss_hp[c_b] *= scale

        # If region completely cleared, mark remaining static wild particles in that region DEAD
        kill_r = in_r & (cleared_mask.unsqueeze(1) | ((self.p_counts[c_b].sum(dim=-1) + self.p_boss_hp[c_b]) < 0.20))
        if kill_r.any():
            self.p_counts[c_b] = torch.where(kill_r.unsqueeze(-1), torch.zeros_like(self.p_counts[c_b]), self.p_counts[c_b])
            self.p_boss_hp[c_b] = torch.where(kill_r, torch.zeros_like(self.p_boss_hp[c_b]), self.p_boss_hp[c_b])
            self.p_state[c_b] = torch.where(kill_r, torch.zeros_like(self.p_state[c_b]), self.p_state[c_b])
            self.p_in_reg_pool[c_b] = self.p_in_reg_pool[c_b] & (~kill_r)

    def _alloc_dyn_slots(self, sub_b: torch.Tensor, count_per_env: int) -> torch.Tensor:
        """Ring-allocates `count_per_env` dynamic particle slot indices in `[K_WILD, K_TOTAL)` for each env in `sub_b`."""
        cur = self.p_dyn_cursor[sub_b]  # [n]
        offs = torch.arange(count_per_env, device=self.device).unsqueeze(0)  # [1, C]
        slots = K_WILD + ((cur.unsqueeze(1) + offs) % K_DYN)
        self.p_dyn_cursor[sub_b] = (cur + count_per_env) % K_DYN
        return slots

    def spawn_wave_columns(
        self,
        env: object,
        wb: torch.Tensor,
        total_btk: torch.Tensor,
        wave_angle: torch.Tensor,
        wave_idx: torch.Tensor,
        is_final: torch.Tensor,
    ) -> None:
        """Spawns real 2D moving wave columns outside the colony frontier along `wave_angle` (or 360 deg for Final Swarm)."""
        n = wb.numel()
        if n == 0:
            return
        dev = self.device
        self.wave_breach_logged[wb] = False

        # Log standard wave-front preparedness telemetry (`ep_waves_faced/walled/garrisoned`) on primary target choke
        u_e = env.chk_edges[wb, :, 0].clamp(0, MAX_REGIONS - 1)
        v_e = env.chk_edges[wb, :, 1].clamp(0, MAX_REGIONS - 1)
        u_ctrl = torch.gather(env.reg_controlled[wb], 1, u_e)
        v_ctrl = torch.gather(env.reg_controlled[wb], 1, v_e)
        frontier = env.chk_valid[wb] & (u_ctrl ^ v_ctrl)
        home_xy = env.reg_cent[wb, env.home_reg[wb]]  # [n, 2]
        chk_xy = env.chk_static[wb, :, 1:3]           # [n, 64, 2]
        chk_ang = torch.atan2(chk_xy[:, :, 1] - home_xy[:, 1:2], chk_xy[:, :, 0] - home_xy[:, 0:1])
        align = torch.cos(chk_ang - wave_angle.unsqueeze(1))
        align = torch.where(frontier, align, torch.full_like(align, -1e6))
        hit_c = align.argmax(dim=1)
        ar = torch.arange(n, device=dev)
        has_w = env.chk_wall_tier[wb, hit_c] >= 0.5
        is_gar = env.garrisoned_chk[wb] == hit_c
        env.ep_waves_faced[wb] += 1.0
        env.ep_waves_walled[wb] += has_w.float()
        env.ep_waves_garrisoned[wb] += is_gar.float()

        # Estimate frontier radius & corridor axis along announced wave chokepoint `hit_c`
        hit_ang = chk_ang[ar, hit_c]
        fr_d = torch.norm(chk_xy[ar, hit_c] - home_xy, dim=-1).clamp(24.0, 140.0)
        gn = self.env_grid_n[wb]

        # Regular periodic waves (6 columns):
        # Authentic vanilla progression:
        # - Wave 1: 100% single-corridor approach along `hit_ang` (0% flank split, 0% elites -> pure Walkers/Runners)
        # - Wave 2: 92% primary + 8% tight shoulder (`+-0.28 rad`), 0% elites
        # - Wave 3: 84% primary + 16% flank (`+-0.48 rad`), elites begin (`7%`)
        # - Wave 4+: 72% primary + 28% multi-corridor flank (`+-0.78 rad`), full elite ramp (`14%..38%`)
        reg_m = ~is_final
        if reg_m.any():
            rwb = wb[reg_m]
            rn = rwb.numel()
            r_btk = total_btk[reg_m]
            r_ang = hit_ang[reg_m]
            r_wi = wave_idx[reg_m].float()
            r_hxy = home_xy[reg_m]
            r_frd = fr_d[reg_m]
            r_gn = gn[reg_m]

            flank_s = torch.where(
                r_wi <= 1.5,
                torch.zeros_like(r_wi),
                torch.where(
                    r_wi <= 2.5,
                    torch.full_like(r_wi, 0.08 * env.strictness),
                    torch.where(
                        r_wi <= 3.5,
                        torch.full_like(r_wi, 0.16 * env.strictness),
                        torch.full_like(r_wi, 0.28 * env.strictness),
                    ),
                ),
            )  # [rn]
            prim_s = 1.0 - flank_s
            col_shares = torch.stack(
                [
                    prim_s * 0.28,
                    prim_s * 0.26,
                    prim_s * 0.24,
                    prim_s * 0.22,
                    flank_s * 0.50,
                    flank_s * 0.50,
                ],
                dim=1,
            )  # [rn, 6]
            # Wave 1 uses all 6 columns cleanly along the primary corridor (`flank_s == 0 -> cols 4..5 get small share`)
            w1_m = (r_wi <= 1.5).unsqueeze(1)
            w1_shares = torch.tensor([0.18, 0.18, 0.17, 0.17, 0.15, 0.15], dtype=torch.float32, device=dev).unsqueeze(0)
            col_shares = torch.where(w1_m, w1_shares, col_shares)

            flank_rad = torch.where(
                r_wi <= 1.5,
                torch.full_like(r_wi, 0.12),
                torch.where(
                    r_wi <= 2.5,
                    torch.full_like(r_wi, 0.28),
                    torch.where(r_wi <= 3.5, torch.full_like(r_wi, 0.48), torch.full_like(r_wi, 0.78)),
                ),
            )  # [rn]
            prim_rad = torch.where(r_wi <= 1.5, torch.full_like(r_wi, 0.08), torch.full_like(r_wi, 0.14))
            ang_offs = torch.stack(
                [-prim_rad, -prim_rad * 0.35, prim_rad * 0.35, prim_rad, -flank_rad, flank_rad],
                dim=1,
            )  # [rn, 6]
            dist_offs = torch.tensor([24.0, 28.0, 32.0, 36.0, 30.0, 34.0], dtype=torch.float32, device=dev)

            slots = self._alloc_dyn_slots(rwb, 6)  # [rn, 6]
            c_ang = r_ang.unsqueeze(1) + ang_offs  # [rn, 6]
            spawn_r = r_frd.unsqueeze(1) + dist_offs.unsqueeze(0)
            sx = torch.minimum((r_hxy[:, 0:1] + torch.cos(c_ang) * spawn_r).clamp(min=6.0), (r_gn - 7.0).unsqueeze(1))
            sy = torch.minimum((r_hxy[:, 1:2] + torch.sin(c_ang) * spawn_r).clamp(min=6.0), (r_gn - 7.0).unsqueeze(1))
            s_xy = torch.stack([sx, sy], dim=-1)  # [rn, 6, 2]

            # Authentic vanilla wave tier composition: Wave 1-2 = 0% elites (pure Walkers/Runners); Wave 3+ ramps elites
            e_share = torch.where(r_wi <= 2.5, torch.zeros_like(r_wi), ((r_wi - 2.0) * 0.07).clamp(0.0, 0.38)).unsqueeze(1)  # [rn, 1]
            c_btk = r_btk.unsqueeze(1) * col_shares                          # [rn, 6]
            # Early waves (W1-W2): mostly Weak/Med runners; mid/late waves: Strong/Chubby/Venom/Harpy
            w_runner_frac = ((r_wi - 1.0) * 0.22).clamp(0.15, 0.72).unsqueeze(1)
            flood_b = c_btk * (1.0 - e_share)
            counts = torch.zeros((rn, 6, NUM_ZOMBIE_TIERS), dtype=torch.float32, device=dev)
            counts[:, :, 0] = (flood_b * (1.0 - w_runner_frac)) / 1.0
            counts[:, :, 1] = (flood_b * w_runner_frac * 0.65) / 1.6
            counts[:, :, 2] = (flood_b * w_runner_frac * 0.35) / 1.8
            counts[:, :, 3] = (c_btk * e_share * 0.44) / 6.0
            counts[:, :, 4] = (c_btk * e_share * 0.30) / 3.0
            counts[:, :, 5] = (c_btk * e_share * 0.26) / 3.0

            rb_exp = rwb.unsqueeze(1).expand_as(slots)
            self.p_xy[rb_exp, slots] = s_xy
            self.p_home_xy[rb_exp, slots] = s_xy
            self.p_counts[rb_exp, slots] = counts
            self.p_boss_kind[rb_exp, slots] = 0
            self.p_boss_hp[rb_exp, slots] = 0.0
            self.p_reg[rb_exp, slots] = -1
            self.p_state[rb_exp, slots] = PSTATE_WAVE_MARCH
            self.p_is_wave[rb_exp, slots] = True
            self.p_in_reg_pool[rb_exp, slots] = False

        # 360-degree Final Swarm (16 wave columns around perimeter + wake ALL surviving wild map zombies!)
        if is_final.any():
            fwb = wb[is_final]
            fn = fwb.numel()
            f_btk = total_btk[is_final]
            f_hxy = home_xy[is_final]
            f_gn = gn[is_final]

            slots16 = self._alloc_dyn_slots(fwb, 16)  # [fn, 16]
            angs = torch.linspace(0.0, 2.0 * math.pi * (15.0 / 16.0), 16, device=dev).unsqueeze(0)  # [1, 16]
            spawn_r = torch.full((fn, 16), 95.0, dtype=torch.float32, device=dev)
            sx = torch.minimum((f_hxy[:, 0:1] + torch.cos(angs) * spawn_r).clamp(min=8.0), (f_gn - 9.0).unsqueeze(1))
            sy = torch.minimum((f_hxy[:, 1:2] + torch.sin(angs) * spawn_r).clamp(min=8.0), (f_gn - 9.0).unsqueeze(1))
            s_xy = torch.stack([sx, sy], dim=-1)

            c_btk = (f_btk / 16.0).unsqueeze(1).expand(fn, 16)
            counts = torch.zeros((fn, 16, NUM_ZOMBIE_TIERS), dtype=torch.float32, device=dev)
            counts[:, :, 0] = (c_btk * 0.14) / 1.0
            counts[:, :, 1] = (c_btk * 0.24) / 1.6
            counts[:, :, 2] = (c_btk * 0.24) / 1.8
            counts[:, :, 3] = (c_btk * 0.15) / 6.0
            counts[:, :, 4] = (c_btk * 0.12) / 3.0
            counts[:, :, 5] = (c_btk * 0.11) / 3.0

            fb_exp = fwb.unsqueeze(1).expand_as(slots16)
            self.p_xy[fb_exp, slots16] = s_xy
            self.p_home_xy[fb_exp, slots16] = s_xy
            self.p_counts[fb_exp, slots16] = counts
            self.p_boss_kind[fb_exp, slots16] = 0
            self.p_boss_hp[fb_exp, slots16] = 0.0
            self.p_reg[fb_exp, slots16] = -1
            self.p_state[fb_exp, slots16] = PSTATE_WAVE_MARCH
            self.p_is_wave[fb_exp, slots16] = True
            self.p_in_reg_pool[fb_exp, slots16] = False

            # Authentic TAB Final Swarm: ALL surviving wild zombies & Bosses on the map march inward!
            # Matches exact `_adjudicate_final_swarm_360` hemisphere/arrival attrition (`0.38` solo / `0.25` 2P co-op)
            # on our huge 512x512 Balanced/BalancedPlus maps (~42,000 raw wild BTK -> ~16,000 solo / ~10,500 co-op
            # if 0% cleared; drops linearly as the player clears outer regions!), while keeping 100% of Mutants/Giants!
            wild_alive = (self.p_state[fwb, :K_WILD] == PSTATE_SLEEP_WILD) | (self.p_state[fwb, :K_WILD] == PSTATE_ROAM_NEAR)
            if wild_alive.any():
                woke_full = torch.zeros((fn, K_TOTAL), dtype=torch.bool, device=dev)
                woke_full[:, :K_WILD] = wild_alive
                self._detract_from_region_pool(env, fwb, woke_full)
                is_norm_w = wild_alive & (self.p_boss_kind[fwb, :K_WILD] == 0)
                is_boss_w = wild_alive & (self.p_boss_kind[fwb, :K_WILD] > 0)
                hemi_scale = torch.where(env.has_ally_cc[fwb], 0.25, 0.38).view(fn, 1, 1)
                self.p_counts[fwb, :K_WILD] = torch.where(
                    is_norm_w.unsqueeze(-1),
                    self.p_counts[fwb, :K_WILD] * hemi_scale,
                    self.p_counts[fwb, :K_WILD],
                )
                # On huge 512x512 2P/3P maps (~16-22 Bosses total across all quadrants), keep 100% of local-hemisphere
                # Bosses (d <= 140) and scale remote-quadrant Bosses by hemisphere attrition so solo Final Swarm has
                # authentic 900% 1P Boss density (~5-8 Mutants/Giants unless cleared!).
                d_w_cc = torch.norm(self.p_xy[fwb, :K_WILD] - f_hxy.unsqueeze(1), dim=-1)
                boss_far_scale = torch.where(env.has_ally_cc[fwb], 0.30, 0.45).view(fn, 1)
                self.p_boss_hp[fwb, :K_WILD] = torch.where(
                    is_boss_w & (d_w_cc > 140.0),
                    self.p_boss_hp[fwb, :K_WILD] * boss_far_scale,
                    self.p_boss_hp[fwb, :K_WILD],
                )
                self.p_state[fwb, :K_WILD] = torch.where(
                    wild_alive,
                    torch.full_like(self.p_state[fwb, :K_WILD], PSTATE_WAVE_MARCH),
                    self.p_state[fwb, :K_WILD],
                )
                self.p_is_wave[fwb, :K_WILD] = self.p_is_wave[fwb, :K_WILD] | wild_alive

    def spawn_raid_particles(
        self,
        sub_b: torch.Tensor,
        raid_btk: torch.Tensor,
        origin_xy: torch.Tensor,
        is_wave: bool = False,
        harpy_share: float = 0.15,
    ) -> None:
        """Spawns a moving raid cluster (Doom Village harass, noise spit, or exiled-ally spillover) at exact `origin_xy`."""
        n = sub_b.numel()
        if n == 0:
            return
        dev = self.device
        slots = self._alloc_dyn_slots(sub_b, 1).squeeze(1)  # [n]
        gn = self.env_grid_n[sub_b]
        ox = torch.minimum(origin_xy[:, 0].clamp(min=6.0), gn - 7.0)
        oy = torch.minimum(origin_xy[:, 1].clamp(min=6.0), gn - 7.0)
        oxy = torch.stack([ox, oy], dim=-1)

        cnt = torch.zeros((n, NUM_ZOMBIE_TIERS), dtype=torch.float32, device=dev)
        cnt[:, 1] = (raid_btk * (0.45 - 0.5 * harpy_share)) / 1.6
        cnt[:, 2] = (raid_btk * (0.55 - 0.5 * harpy_share)) / 1.8
        cnt[:, 5] = (raid_btk * harpy_share) / 3.0

        self.p_xy[sub_b, slots] = oxy
        self.p_home_xy[sub_b, slots] = oxy
        self.p_counts[sub_b, slots] = cnt
        self.p_boss_kind[sub_b, slots] = 0
        self.p_boss_hp[sub_b, slots] = 0.0
        self.p_reg[sub_b, slots] = -1
        self.p_state[sub_b, slots] = PSTATE_WAVE_MARCH if is_wave else PSTATE_ALERT_MARCH
        self.p_is_wave[sub_b, slots] = is_wave
        self.p_in_reg_pool[sub_b, slots] = False

    def wake_by_noise_2d(
        self,
        env: object,
        nb: torch.Tensor,
        peak_A: torch.Tensor,
        peak_r: torch.Tensor,
    ) -> None:
        """Exact 2D inverse-square `LayerActivity` noise pull on wild positioned zombies & individual Mutants."""
        n = nb.numel()
        if n == 0:
            return
        dev = self.device
        ar = torch.arange(n, device=dev)
        noise_xy = env.reg_cent[nb, peak_r].unsqueeze(1)  # [n, 1, 2]
        pxy = self.p_xy[nb, :K_WILD]                      # [n, 160, 2]
        d2 = ((pxy - noise_xy) ** 2).sum(dim=-1).clamp(min=25.0)  # [n, 160]
        A = peak_A.unsqueeze(1)                           # [n, 1]

        st_w = self.p_state[nb, :K_WILD]
        can_wake = (st_w == PSTATE_SLEEP_WILD) | (st_w == PSTATE_ROAM_NEAR)
        is_mut = self.p_boss_kind[nb, :K_WILD] == BOSS_KIND_MUTANT
        is_gnt = self.p_boss_kind[nb, :K_WILD] == BOSS_KIND_GIANT
        is_norm = (~is_mut) & (~is_gnt)

        # Determine whether the triggering noise comes from an active wild-region clearing squad (`is_clr_noise`)
        # vs colony-side defense (`~is_clr_noise`). In real TAB, gunfire from an advancing Sniper/Soldier ball
        # pulls surrounding zombies & nearby Mutants INTO that clearing squad's frontline (where it harvests them!),
        # NOT magically bypassing the squad straight into the player's home Command Center!
        is_clr_noise = (
            (env.active_clear_reg[nb] == peak_r)
            & (env.squad_transit_h[nb] <= 0.01)
            & (~env.reg_controlled[nb, peak_r])
        )  # [n]
        cc_xy_n = env.reg_cent[nb, env.home_reg[nb]].unsqueeze(1)  # [n, 1, 2]
        d2_cc_p = ((pxy - cc_xy_n) ** 2).sum(dim=-1).clamp(min=25.0)  # [n, 160]

        # 1. Normal wild/roaming slots:
        #    - Individual roamers (`0..31`, count<=4): flip whole entity to `ALERT_MARCH` when noise hits;
        #    - Large wild clusters (`32..159`, count>4): peel ONLY the realistic noise-pulled fraction
        #      (4..22% of pack) instead of atomically waking 100+ zombies on noise=35!
        p_roam = ((A * 22.0) / (100.0 * d2)).clamp(0.0, 0.35) * (d2 <= 2304.0).float()
        is_small_roam = can_wake & is_norm & (st_w == PSTATE_ROAM_NEAR)
        p_small_wake = (p_roam * 1.25).clamp(0.0, 0.50) * is_small_roam.float()

        # Partial pack peel for sleeping wild clusters (`slots 32..159`, strict `A >= 65` threshold so tiny scuffs don't pull!)
        is_big_pack = can_wake & is_norm & (st_w == PSTATE_SLEEP_WILD) & (self.p_counts[nb, :K_WILD].sum(dim=-1) >= 4.0)
        peel_gate = (A >= 65.0).float()
        peel_frac = (p_roam * 0.24 * peel_gate).clamp(0.0, 0.22) * is_big_pack.float()
        peeled_cnt = self.p_counts[nb, :K_WILD] * peel_frac.unsqueeze(-1)  # [n, 160, 6]
        peeled_btk_per_p = (peeled_cnt * self.btk_w.view(1, 1, 6)).sum(dim=-1)  # [n, 160]
        peeled_tot_btk = peeled_btk_per_p.sum(dim=1)  # [n]
        has_peel = peeled_tot_btk >= 2.5
        if has_peel.any():
            pb_loc = torch.nonzero(has_peel, as_tuple=False).squeeze(-1)
            pb = nb[pb_loc]
            self.p_counts[pb, :K_WILD] = (self.p_counts[pb, :K_WILD] - peeled_cnt[pb_loc]).clamp(min=0.0)
            # Deduct peeled zombies from their source wild regions cleanly
            r_p = self.p_reg[pb, :K_WILD].clamp(0, MAX_REGIONS - 1)
            in_pool_p = self.p_in_reg_pool[pb, :K_WILD].float().unsqueeze(-1)
            reg_sub_p = torch.zeros((pb.numel(), MAX_REGIONS, NUM_ZOMBIE_TIERS), dtype=torch.float32, device=dev)
            reg_sub_p.scatter_add_(1, r_p.unsqueeze(-1).expand(-1, -1, NUM_ZOMBIE_TIERS), peeled_cnt[pb_loc] * in_pool_p)
            env.reg_zombies[pb] = (env.reg_zombies[pb] - reg_sub_p).clamp(min=0.0)

            # Route peeled zombies: clearing gunfire pulls them into `peak_r` frontline; base noise marches them onto CC!
            clr_m = is_clr_noise[pb_loc]
            if clr_m.any():
                c_pb = pb[clr_m]
                c_pr = peak_r[pb_loc[clr_m]]
                added_z = peeled_cnt[pb_loc[clr_m]].sum(dim=1)  # [nc, 6]
                env.reg_zombies[c_pb, c_pr] += added_z
            if (~clr_m).any():
                h_loc = pb_loc[~clr_m]
                h_pb = nb[h_loc]
                lead_src = peeled_btk_per_p[h_loc].argmax(dim=1)
                src_xy = self.p_xy[h_pb, lead_src]
                self.spawn_raid_particles(h_pb, peeled_tot_btk[h_loc].clamp(max=140.0), src_xy, is_wave=False, harpy_share=0.05)

        # 2. Individual Mutants (`alpha=10` acoustic wake with realistic activation threshold & 60-cell acoustic cap; deaf Giants strictly 0.0!)
        # Quiet early scuffs (`A < 50`) NEVER wake distant Mutants; close gunfire (`A>=50, d<=28`), loud combat (`A>=80, d<=50`),
        # and massive barrages (`A>=240, d<=60`) wake Mutants realistically!
        mut_reach = ((A >= 50.0) & (d2 <= 784.0)) | ((A >= 80.0) & (d2 <= 2500.0)) | ((A >= 240.0) & (d2 <= 3600.0))
        p_mut_1 = ((A * 200.0) / (100.0 * d2)).clamp(0.0, 0.99) * mut_reach.float()
        p_mut_wake = (1.0 - torch.pow(1.0 - p_mut_1, 3.0)) * (can_wake & is_mut).float()

        u_r = torch.rand((n, K_WILD), generator=self.gen, device=dev)
        woke_w = u_r < (p_small_wake + p_mut_wake)
        if woke_w.any():
            # Route woken Mutants:
            # (a) Toward ally base if ally generated closer noise;
            # (b) Straight into the active clearing squad's frontline (`env.reg_mutants[b, peak_r]`) if the clearing squad
            #     generated the noise AND the Mutant is on the clearing side (not behind the opposite side of CC)!
            # (c) Otherwise (`base defense noise` or `opposite-side Mutant`), sprint toward CC along `flow_field`!
            woke_mut = woke_w & is_mut
            if woke_mut.any() and env.coop_interference:
                toward_ally = (
                    env.has_ally_cc[nb]
                    & (~env.ally_exiled[nb])
                    & (env.reg_dist_ally[nb, peak_r] < env.reg_dist_self[nb, peak_r])
                ).unsqueeze(1)
                to_ally_mut = woke_mut & toward_ally
                if to_ally_mut.any():
                    cnt_a = to_ally_mut.float().sum(dim=1)
                    ab_m = cnt_a > 0.5
                    env.ally_threat_btk[nb[ab_m]] += cnt_a[ab_m] * MUTANT_BTK_WEIGHT
                    env.ally_ping_choke[nb[ab_m]] = env.ally_corridor_chk[nb[ab_m]]
                    woke_full_a = torch.zeros((n, K_TOTAL), dtype=torch.bool, device=dev)
                    woke_full_a[:, :K_WILD] = to_ally_mut
                    self._detract_from_region_pool(env, nb, woke_full_a)
                    self.p_state[nb, :K_WILD] = torch.where(to_ally_mut, torch.zeros_like(st_w), self.p_state[nb, :K_WILD])
                    self.p_boss_hp[nb, :K_WILD] = torch.where(to_ally_mut, torch.zeros_like(self.p_boss_hp[nb, :K_WILD]), self.p_boss_hp[nb, :K_WILD])
                    woke_w = woke_w & (~to_ally_mut)
                    woke_mut = woke_w & is_mut

            if woke_mut.any() and is_clr_noise.any():
                # Frontline mutant engagement: clearing squad intercepts Mutants woken on its side of the map!
                on_clr_side = is_clr_noise.unsqueeze(1) & (torch.sqrt(d2) <= (torch.sqrt(d2_cc_p) + 12.0))
                to_clr_mut = woke_mut & on_clr_side
                if to_clr_mut.any():
                    woke_full_c = torch.zeros((n, K_TOTAL), dtype=torch.bool, device=dev)
                    woke_full_c[:, :K_WILD] = to_clr_mut
                    self._detract_from_region_pool(env, nb, woke_full_c)
                    self.p_state[nb, :K_WILD] = torch.where(to_clr_mut, torch.zeros_like(st_w), self.p_state[nb, :K_WILD])
                    self.p_boss_hp[nb, :K_WILD] = torch.where(to_clr_mut, torch.zeros_like(self.p_boss_hp[nb, :K_WILD]), self.p_boss_hp[nb, :K_WILD])
                    add_m = to_clr_mut.float().sum(dim=1)
                    cm_b = add_m > 0.5
                    env.reg_mutants[nb[cm_b], peak_r[cm_b]] += add_m[cm_b]
                    woke_w = woke_w & (~to_clr_mut)

            if woke_w.any():
                woke_full = torch.zeros((n, K_TOTAL), dtype=torch.bool, device=dev)
                woke_full[:, :K_WILD] = woke_w
                self._detract_from_region_pool(env, nb, woke_full)
                self.p_state[nb, :K_WILD] = torch.where(
                    woke_w,
                    torch.full_like(self.p_state[nb, :K_WILD], PSTATE_ALERT_MARCH),
                    self.p_state[nb, :K_WILD],
                )

        # 2b. Sync fallback for any env/region holding `env.reg_mutants >= 0.5` without a baked sleeping Mutant particle
        # (e.g., analytic fallback corpus or test-injected Mutants); Giants stay 100% deaf!
        d2_reg = env.reg_dist_sq[nb, peak_r]  # [n, 36]
        has_part_mut = torch.zeros((n, MAX_REGIONS), dtype=torch.bool, device=dev)
        sm_m = can_wake & is_mut & (self.p_reg[nb, :K_WILD] >= 0)
        if sm_m.any():
            r_sm = self.p_reg[nb, :K_WILD].clamp(0, MAX_REGIONS - 1)
            has_part_mut.scatter_(1, r_sm, sm_m)
        extra_mut = (env.reg_mutants[nb] >= 0.5) & (~has_part_mut)
        if extra_mut.any():
            mut_reach_r = ((A >= 50.0) & (d2_reg <= 784.0)) | ((A >= 80.0) & (d2_reg <= 2500.0)) | ((A >= 240.0) & (d2_reg <= 3600.0))
            pm_r = ((A * 200.0) / (100.0 * d2_reg.clamp(min=16.0))).clamp(0.0, 0.99) * mut_reach_r.float()
            P_mr = 1.0 - torch.pow(1.0 - pm_r, 3.0)
            trig_r = (torch.rand(P_mr.shape, generator=self.gen, device=dev) < P_mr) & extra_mut
            if trig_r.any():
                pulled_r = torch.minimum(env.reg_mutants[nb], trig_r.float())
                env.reg_mutants[nb] = (env.reg_mutants[nb] - pulled_r).clamp(min=0.0)
                w_cnt_r = pulled_r.sum(dim=1)
                hm = w_cnt_r > 0.1
                if hm.any():
                    h_nb = nb[hm]
                    h_clr = is_clr_noise[hm]
                    if h_clr.any():
                        env.reg_mutants[h_nb[h_clr], peak_r[hm][h_clr]] += w_cnt_r[hm][h_clr]
                    if (~h_clr).any():
                        hb_cc = h_nb[~h_clr]
                        h_reg_src = pulled_r[hm][~h_clr].argmax(dim=1)
                        h_xy = env.reg_cent[hb_cc, h_reg_src]
                        slots_m = self._alloc_dyn_slots(hb_cc, 1).squeeze(1)
                        self.p_xy[hb_cc, slots_m] = h_xy
                        self.p_home_xy[hb_cc, slots_m] = h_xy
                        self.p_counts[hb_cc, slots_m] = 0.0
                        self.p_boss_kind[hb_cc, slots_m] = BOSS_KIND_MUTANT
                        self.p_boss_hp[hb_cc, slots_m] = w_cnt_r[hm][~h_clr] * MUTANT_BTK_WEIGHT
                        self.p_reg[hb_cc, slots_m] = -1
                        self.p_state[hb_cc, slots_m] = PSTATE_ALERT_MARCH
                        self.p_is_wave[hb_cc, slots_m] = False
                        self.p_in_reg_pool[hb_cc, slots_m] = False

        # 3. Doom Village noise spits: reinforce clearing battle if clearing triggered them, else march on CC!
        p_nest = ((A * 70.0) / (100.0 * d2_reg)).clamp(0.0, 0.95) * (d2_reg <= 2025.0).float()
        P_nest = 1.0 - torch.pow(1.0 - p_nest, 1.5)
        nest_trig = (torch.rand(P_nest.shape, generator=self.gen, device=dev) < P_nest).float() * (env.reg_doom_pool[nb] > 1.0).float()
        spit = torch.minimum(env.reg_doom_pool[nb], 9.0 * nest_trig)
        sp_tot = spit.sum(dim=1)
        if (sp_tot >= 1.5).any():
            env.reg_doom_pool[nb] -= spit
            sp_m = sp_tot >= 1.5
            sp_b = nb[sp_m]
            sp_clr = is_clr_noise[sp_m]
            if sp_clr.any():
                c_sb = sp_b[sp_clr]
                c_sr = peak_r[sp_m][sp_clr]
                c_tot = sp_tot[sp_m][sp_clr]
                env.reg_zombies[c_sb, c_sr, 2] += 0.70 * c_tot
                env.reg_zombies[c_sb, c_sr, 5] += 0.30 * c_tot
            if (~sp_clr).any():
                h_sb = sp_b[~sp_clr]
                sp_r = spit[sp_m][~sp_clr].argmax(dim=1)
                sp_btk = sp_tot[sp_m][~sp_clr] * (0.7 * 1.8 + 0.3 * 3.0) * 0.65
                sp_xy = env.reg_cent[h_sb, sp_r]
                self.spawn_raid_particles(h_sb, sp_btk.clamp(max=160.0), sp_xy, is_wave=False, harpy_share=0.25)

    def _extract_frontier_posts_and_sentries(
        self,
        env: object,
        b_idx: torch.Tensor,
    ) -> Tuple[
        torch.Tensor,  # fr_valid [B, 12]
        torch.Tensor,  # fr_chk_idx [B, 12]
        torch.Tensor,  # fr_inner_reg [B, 12]
        torch.Tensor,  # fr_xy [B, 12, 2]
        torch.Tensor,  # fr_width [B, 12]
        torch.Tensor,  # fr_wall_tier [B, 12]
        torch.Tensor,  # fr_wall_hp [B, 12]
        torch.Tensor,  # fr_sng_dps [B, 12]
        torch.Tensor,  # fr_aoe_dps [B, 12]
        torch.Tensor,  # post_army [B, 12, 4]  (sentries + garrisoned strike squad)
        torch.Tensor,  # post_eff_mul [B, 12]  (1.0 for sentries/garrison, elevation bonus on garrison)
        torch.Tensor,  # post_is_patrol [B, 12] (True when open unwalled choke with >= 0.5 patrolling sentry)
        torch.Tensor,  # free_strike_army [B, 4] (unallocated strike squad available for wave response / CC interior)
        torch.Tensor,  # cc_xy [B, 2]
    ]:
        """Builds up to `K_FR = 12` 2D frontier posts & distributes sentries with 1:1 `LiveTacticalMicro` parity."""
        dev = self.device
        B = b_idx.numel()
        u_e = env.chk_edges[b_idx, :, 0].clamp(0, MAX_REGIONS - 1)
        v_e = env.chk_edges[b_idx, :, 1].clamp(0, MAX_REGIONS - 1)
        u_ctrl = torch.gather(env.reg_controlled[b_idx], 1, u_e)
        v_ctrl = torch.gather(env.reg_controlled[b_idx], 1, v_e)
        is_outer_all = env.chk_valid[b_idx] & (u_ctrl ^ v_ctrl)  # [B, 64]
        # CRITICAL AUTHENTIC TAB PHYSICS: Fortified inner fallback lines (`u_ctrl & v_ctrl` WITH built wall/turret)
        # DO NOT vanish when the player clears an adjacent outer region! Keeping them in `fr_all` preserves real
        # multi-layer defense-in-depth while the player extends Tesla towers and walls the new outer frontier!
        is_fort_any = (env.chk_wall_tier[b_idx] >= 0.5) | ((env.chk_single_dps[b_idx] + env.chk_aoe_dps[b_idx]) >= 1.5)
        is_fort_inner = env.chk_valid[b_idx] & (u_ctrl & v_ctrl) & is_fort_any
        fr_all = is_outer_all | is_fort_inner  # [B, 64]

        cc_xy = env.reg_cent[b_idx, env.home_reg[b_idx]]   # [B, 2]
        chk_xy_all = env.chk_static[b_idx, :, 1:3]         # [B, 64, 2]
        d_cc_chk = torch.norm(chk_xy_all - cc_xy.unsqueeze(1), dim=-1)  # [B, 64]

        # Prioritize closest valid frontier & intact inner fallback posts (always keeps garrisoned choke + fortified lines!)
        is_gar_all = torch.arange(MAX_CHOKEPOINTS, device=dev).unsqueeze(0) == env.garrisoned_chk[b_idx].unsqueeze(1)
        prio = torch.where(
            fr_all,
            -d_cc_chk + torch.where(is_gar_all, 500.0, 0.0) + torch.where(is_fort_inner, 120.0, 0.0),
            torch.full_like(d_cc_chk, -1e6),
        )
        top_v, fr_chk_idx = torch.topk(prio, k=K_FR, dim=1)  # [B, 16]
        fr_valid = top_v > -1e5
        fr_is_outer = torch.gather(is_outer_all, 1, fr_chk_idx)

        fr_u = torch.gather(u_e, 1, fr_chk_idx)
        fr_v = torch.gather(v_e, 1, fr_chk_idx)
        fr_u_ctrl = torch.gather(u_ctrl, 1, fr_chk_idx)
        fr_inner_reg = torch.where(fr_u_ctrl, fr_u, fr_v)

        fr_xy_raw = torch.gather(chk_xy_all, 1, fr_chk_idx.unsqueeze(-1).expand(-1, -1, 2))  # [B, 12, 2]
        fr_width = torch.gather(env.chk_static[b_idx, :, 0], 1, fr_chk_idx).clamp(2.0, 22.0)
        fr_wall_tier = torch.gather(env.chk_wall_tier[b_idx], 1, fr_chk_idx)
        fr_wall_hp = torch.gather(env.chk_wall_hp[b_idx], 1, fr_chk_idx)
        fr_sng_dps = torch.gather(env.chk_single_dps[b_idx], 1, fr_chk_idx)
        fr_aoe_dps = torch.gather(env.chk_aoe_dps[b_idx], 1, fr_chk_idx)

        # Open home-region patrol ring: match `LiveTacticalMicro` early 19..24-cell radial patrol perimeter
        is_fort = (fr_wall_tier >= 0.5) | ((fr_sng_dps + fr_aoe_dps) >= 1.5)
        is_home_open = fr_valid & fr_is_outer & (~is_fort) & (fr_inner_reg == env.home_reg[b_idx].unsqueeze(1))
        vec_c = fr_xy_raw - cc_xy.unsqueeze(1)
        dist_c = torch.norm(vec_c, dim=-1, keepdim=True).clamp(min=1.0)
        patrol_ring_xy = cc_xy.unsqueeze(1) + (vec_c / dist_c) * torch.minimum(dist_c, torch.full_like(dist_c, 22.0))
        fr_xy = torch.where(is_home_open.unsqueeze(-1), patrol_ring_xy, fr_xy_raw)

        # --- Automatic 1:1 `LiveTacticalMicro` Frontier Sentry Splitting ---
        # Priority-ordered open unwalled/unturreted OUTER chokes get 1 whole patrol unit each (closest first),
        # escalating to 2 units/open-choke only once total army > 16! (Never waste sentries on inner chokes.)
        # Rangers are assigned first, then Soldiers, then Snipers.
        is_open = fr_valid & fr_is_outer & (~is_fort)  # [B, 16]
        # Rank open chokes 0, 1, 2, ... (already sorted closest-to-CC first!)
        open_rank = torch.cumsum(is_open.long(), dim=1) - 1  # [B, 12]
        arm = env.army[b_idx].clamp(min=0.0)                 # [B, 4]
        tot_arm = arm.sum(dim=1)                             # [B]
        n_open = is_open.float().sum(dim=1)                  # [B]

        # Tier-1 skeleton guard: 1 unit per open choke (up to floor(tot_arm))
        avail_for_guard = torch.floor(tot_arm).long()        # [B]
        got_1 = is_open & (open_rank < avail_for_guard.unsqueeze(1))
        # Optional 2nd patrol unit per open choke when army is large (> 16 units) and not clearing
        rem_after_1 = (avail_for_guard - got_1.long().sum(dim=1)).clamp(min=0)
        want_2 = (tot_arm >= 16.0) & (env.active_clear_reg[b_idx] < 0)
        got_2 = is_open & want_2.unsqueeze(1) & (open_rank < rem_after_1.unsqueeze(1))
        sentry_need_f = got_1.float() + got_2.float()        # [B, 12] in {0, 1, 2}
        sentry_tot = sentry_need_f.sum(dim=1)                # [B]

        self.last_open_frontiers[b_idx] = n_open
        self.last_guarded_frontiers[b_idx] = got_1.float().sum(dim=1)
        self.last_sentry_total[b_idx] = sentry_tot

        # Draw sentry units from Rangers -> Soldiers -> Snipers -> Heavy (preferring fastest quiet scouts!)
        take_r = torch.minimum(arm[:, 0], sentry_tot)
        rem_s = (sentry_tot - take_r).clamp(min=0.0)
        take_so = torch.minimum(arm[:, 1], rem_s)
        rem_s = (rem_s - take_so).clamp(min=0.0)
        take_sn = torch.minimum(arm[:, 2], rem_s)
        rem_s = (rem_s - take_sn).clamp(min=0.0)
        take_hv = torch.minimum(arm[:, 3], rem_s)
        sentry_pool = torch.stack([take_r, take_so, take_sn, take_hv], dim=1)  # [B, 4]
        strike_army = (arm - sentry_pool).clamp(min=0.0)                       # [B, 4]

        # Distribute sentry_pool proportionally across sentry_need_f slots
        sentry_share = sentry_need_f / sentry_tot.clamp(min=1.0).unsqueeze(1)  # [B, 12]
        post_army = sentry_share.unsqueeze(-1) * sentry_pool.unsqueeze(1)      # [B, 12, 4]
        post_is_patrol = is_open & (sentry_need_f >= 0.5)

        # Add garrisoned strike squad to its garrisoned frontier post (if not currently away clearing!)
        squad_away = (env.active_clear_reg[b_idx] >= 0) | (env.squad_transit_h[b_idx] > 0.5)
        is_gar_f = fr_valid & (fr_chk_idx == env.garrisoned_chk[b_idx].unsqueeze(1)) & (~squad_away.unsqueeze(1))
        has_gar = is_gar_f.any(dim=1)
        post_army = post_army + is_gar_f.float().unsqueeze(-1) * strike_army.unsqueeze(1)
        # Garrisoned troops get +15% elevation/preparedness bonus; sentries get 1.0
        post_eff_mul = torch.where(is_gar_f, torch.full_like(fr_wall_tier, 1.15), torch.ones_like(fr_wall_tier))

        # Strike army remaining free to dynamically respond to any attacked frontier or interior breach.
        # Keep `gar_strike` separately so if `garrisoned_chk` has ZERO enemies while zombies breach the interior/backside,
        # the garrisoned strike squad can turn around and defend the CC (just like real `LiveTacticalMicro`!).
        free_strike = torch.where((squad_away | has_gar).unsqueeze(1), torch.zeros_like(strike_army), strike_army)
        gar_strike = torch.where((has_gar & (~squad_away)).unsqueeze(1), strike_army, torch.zeros_like(strike_army))

        return (
            fr_valid,
            fr_chk_idx,
            fr_inner_reg,
            fr_xy,
            fr_width,
            fr_wall_tier,
            fr_wall_hp,
            fr_sng_dps,
            fr_aoe_dps,
            post_army,
            post_eff_mul,
            post_is_patrol,
            free_strike,
            gar_strike,
            is_gar_f,
            cc_xy,
        )

    def _resolve_combat_btk(
        self,
        env: object,
        b_idx: torch.Tensor,
        flood_in: torch.Tensor,   # [...]
        chub_in: torch.Tensor,    # [...]
        harpy_in: torch.Tensor,   # [...]
        venom_in: torch.Tensor,   # [...]
        boss_in: torch.Tensor,    # [...]
        aoe_cap: torch.Tensor,    # [...]
        sng_elite_cap: torch.Tensor,  # [...]
        sng_flood_max: torch.Tensor,  # [...]
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor]:
        """Exact vanilla priority & Sniper overkill-capped combat solver (shape-agnostic `[B, 12]` or `[B]`).

        Returns:
            (rem_flood, rem_chub, rem_harpy, rem_venom, rem_boss, killed_btk)
        """
        aoe_kill_f = torch.minimum(flood_in, aoe_cap)
        spare_aoe = (aoe_cap - aoe_kill_f).clamp(min=0.0)
        aoe_chip_hv = spare_aoe * 0.35

        sng_rem = sng_elite_cap.clone()
        chub_k = torch.minimum(chub_in, sng_rem * 0.55)
        sng_rem = (sng_rem - chub_k).clamp(min=0.0)

        boss_k = torch.minimum(boss_in, sng_rem * 0.70)
        sng_rem = (sng_rem - boss_k).clamp(min=0.0)

        hv_tot = harpy_in + venom_in
        hv_in = (hv_tot - aoe_chip_hv).clamp(min=0.0)
        hv_k = torch.minimum(hv_in, sng_rem)
        sng_rem = (sng_rem - hv_k).clamp(min=0.0)

        chub_ex = torch.minimum(chub_in - chub_k, sng_rem)
        chub_k = chub_k + chub_ex
        sng_rem = (sng_rem - chub_ex).clamp(min=0.0)

        boss_ex = torch.minimum(boss_in - boss_k, sng_rem)
        boss_k = boss_k + boss_ex
        sng_rem = (sng_rem - boss_ex).clamp(min=0.0)

        spare_r = (sng_rem / sng_elite_cap.clamp(min=0.15)).clamp(0.0, 1.0)
        sng_kill_f = torch.minimum(flood_in - aoe_kill_f, sng_flood_max * spare_r)

        rem_f = (flood_in - aoe_kill_f - sng_kill_f).clamp(min=0.0)
        rem_c = (chub_in - chub_k).clamp(min=0.0)
        hv_surv_f = ((hv_in - hv_k) / hv_tot.clamp(min=1e-4)).clamp(0.0, 1.0)
        rem_h = harpy_in * hv_surv_f
        rem_v = venom_in * hv_surv_f
        rem_b = (boss_in - boss_k).clamp(min=0.0)

        tot_in = flood_in + chub_in + harpy_in + venom_in + boss_in
        tot_rem = rem_f + rem_c + rem_h + rem_v + rem_b
        killed = (tot_in - tot_rem).clamp(min=0.0)
        return rem_f, rem_c, rem_h, rem_v, rem_b, killed

    def step_hour(
        self,
        env: object,
        active_mask: torch.Tensor,
    ) -> None:
        """Advances all positioned 2D zombies, patrolling sentries, walls, turrets, and waves by 1 game hour (2 x 0.5h)."""
        if not active_mask.any():
            return
        dev = self.device
        b_idx = torch.nonzero(active_mask, as_tuple=False).squeeze(-1)  # [Ba]
        Ba = b_idx.numel()
        ar_b = torch.arange(Ba, device=dev)

        (
            fr_valid,
            fr_chk_idx,
            fr_inner_reg,
            fr_xy,
            fr_width,
            fr_wall_tier,
            fr_wall_hp,
            fr_sng_dps,
            fr_aoe_dps,
            post_army,
            post_eff_mul,
            post_is_patrol,
            free_strike,
            gar_strike,
            is_gar_f,
            cc_xy,
        ) = self._extract_frontier_posts_and_sentries(env, b_idx)

        pwr_ok = torch.where(env.energy_free[b_idx] >= 0.0, 1.0, 0.25)  # [Ba]
        acid_mul = torch.where(env.coop_tech[b_idx] >= 4, 0.60, 1.00)   # [Ba]
        has_shock_supp = (env.coop_tech[b_idx] >= 2) & (env.energy_free[b_idx] >= 0.0)
        has_spire_boss = has_shock_supp & env.telescope_done[b_idx]
        gn_b = self.env_grid_n[b_idx].unsqueeze(1)  # [Ba, 1]
        v_sq_s = env._army_run_speed_per_sec(b_idx)  # [Ba]
        v_sq_h = env._army_speed_cells_per_hour(b_idx)  # [Ba]
        h_reg = env.home_reg[b_idx]
        home_houses = env.reg_houses[b_idx, h_reg]
        # Dynamic outer housing radius grows naturally as colony builds more tents/cottages
        house_ring_r = (8.5 + torch.sqrt(home_houses.clamp(min=0.0)) * 1.45).clamp(8.5, 20.5)  # [Ba]

        # Theme roaming drift factor scaled cleanly from `pop_scale` & `strictness`
        roam_active = (env.hour[b_idx] >= 48) & (env.strictness > 0.05)
        roam_drift = torch.where(roam_active, 0.42 * env.pop_scale[b_idx] * env.strictness, torch.zeros_like(v_sq_s))

        # Authentic TAB continuous perimeter roaming: every 12h after Day 2, detach 1 lone walker from an
        # alive near-perimeter wild pack (`slots 32..55`) into any dead individual roamer slot (`slots 0..31`)
        repl_m = roam_active & ((env.hour[b_idx] % 12) == 0)
        if repl_m.any():
            rb = b_idx[repl_m]
            roam_dead = self.p_state[rb, :K_INDIV_ROAM] == PSTATE_DEAD
            pack_alive = (self.p_state[rb, K_INDIV_ROAM:K_NEAR] == PSTATE_SLEEP_WILD) & (
                self.p_counts[rb, K_INDIV_ROAM:K_NEAR].sum(dim=-1) >= 2.0
            )
            can_repl = roam_dead.any(dim=1) & pack_alive.any(dim=1)
            if can_repl.any():
                r_b = rb[can_repl]
                rn = r_b.numel()
                r_ar = torch.arange(rn, device=dev)
                # Pick first dead individual roamer slot & random alive near-perimeter wild pack
                dst_s = roam_dead[can_repl].float().argmax(dim=1)
                p_scores = torch.rand((rn, K_NEAR - K_INDIV_ROAM), generator=self.gen, device=dev) * pack_alive[can_repl].float()
                src_s = K_INDIV_ROAM + p_scores.argmax(dim=1)
                # Detach 1 T1/T2 walker from src pack to dst lone-roamer slot
                src_xy = self.p_xy[r_b, src_s]
                self.p_xy[r_b, dst_s] = src_xy
                self.p_home_xy[r_b, dst_s] = src_xy
                self.p_counts[r_b, dst_s] = 0.0
                # Pick tier 0 if available else tier 1
                has_t0 = self.p_counts[r_b, src_s, 0] >= 1.0
                t_pick = torch.where(has_t0, torch.zeros(rn, dtype=torch.long, device=dev), torch.ones(rn, dtype=torch.long, device=dev))
                self.p_counts[r_b, dst_s, t_pick] = 1.0
                self.p_counts[r_b, src_s, t_pick] = (self.p_counts[r_b, src_s, t_pick] - 1.0).clamp(min=0.0)
                self.p_boss_kind[r_b, dst_s] = 0
                self.p_boss_hp[r_b, dst_s] = 0.0
                self.p_reg[r_b, dst_s] = self.p_reg[r_b, src_s]
                self.p_state[r_b, dst_s] = PSTATE_ROAM_NEAR
                self.p_is_wave[r_b, dst_s] = False
                self.p_in_reg_pool[r_b, dst_s] = False

        # Precompute unit DPS constants
        u_flood = env.unit_flood_btk_h  # [4]
        u_elite = env.unit_elite_btk_h  # [4]
        dt_h = 1.0 / float(N_SUBSTEPS_PER_HOUR)  # 0.5h

        for _sub in range(N_SUBSTEPS_PER_HOUR):
            st = self.p_state[b_idx]           # [Ba, 224]
            alive_m = st != PSTATE_DEAD
            active_m = st >= PSTATE_ROAM_NEAR  # Only roamers, alerted, and waves move or fight!
            if not active_m.any():
                break

            pxy = self.p_xy[b_idx]             # [Ba, 224, 2]
            pcnt = self.p_counts[b_idx]        # [Ba, 224, 6]
            pboss_k = self.p_boss_kind[b_idx]  # [Ba, 224]
            pboss_hp = self.p_boss_hp[b_idx]   # [Ba, 224]
            pis_wave = self.p_is_wave[b_idx]   # [Ba, 224]

            # 1. Obstacle-avoiding flow vector toward CC
            flow = self._lookup_flow(env, b_idx, pxy)  # [Ba, 224, 2]

            # 2. Match each particle to its nearest/sector frontier defense post & compute distances to post & CC
            diff_fr = pxy.unsqueeze(2) - fr_xy.unsqueeze(1)  # [Ba, 224, 12, 2]
            d2_fr = (diff_fr * diff_fr).sum(dim=-1)          # [Ba, 224, 12]
            # Radial-sector tie-breaking: combine Euclidean distance with angular alignment around CC so a wall
            # seals its ENTIRE terrain passage (never letting zombies clip sideways around an 8-cell point dot!).
            p_vec_cc = pxy - cc_xy.unsqueeze(1)              # [Ba, 224, 2]
            d_cc = torch.norm(p_vec_cc, dim=-1).clamp(min=1e-4)  # [Ba, 224]
            fr_vec_cc = fr_xy - cc_xy.unsqueeze(1)           # [Ba, 12, 2]
            fr_r_cc = torch.norm(fr_vec_cc, dim=-1).clamp(min=1.0)  # [Ba, 12]
            p_dir = p_vec_cc / d_cc.unsqueeze(-1)            # [Ba, 224, 2]
            fr_dir = fr_vec_cc / fr_r_cc.unsqueeze(-1)       # [Ba, 12, 2]
            cos_sec = torch.bmm(p_dir, fr_dir.transpose(1, 2))  # [Ba, 224, 12] in [-1, 1]
            # Sector cost: heavily penalize posts on opposite side of base (`cos < 0.2`), favor true sector choke
            sec_cost = d2_fr + (1.0 - cos_sec).clamp(min=0.0) * 1600.0
            sec_cost = torch.where(fr_valid.unsqueeze(1), sec_cost, torch.full_like(sec_cost, 1e9))
            best_f = sec_cost.argmin(dim=-1)                 # [Ba, 224]
            min_d_fr = torch.sqrt(torch.gather(d2_fr, 2, best_f.unsqueeze(-1)).squeeze(-1).clamp(min=0.0))
            bf_r_cc = torch.gather(fr_r_cc, 1, best_f)       # [Ba, 224] radial wall line distance from CC!
            bf_cos = torch.gather(cos_sec, 2, best_f.unsqueeze(-1)).squeeze(-1)

            # Gather nearest frontier post properties per particle
            bf_wall_hp = torch.gather(fr_wall_hp, 1, best_f)
            bf_wall_tier = torch.gather(fr_wall_tier, 1, best_f)
            bf_width = torch.gather(fr_width, 1, best_f)
            bf_patrol = torch.gather(post_is_patrol, 1, best_f)
            bf_valid = torch.gather(fr_valid, 1, best_f)
            bf_has_def = torch.gather(
                (fr_wall_hp > 0.0) | ((fr_sng_dps + fr_aoe_dps) >= 0.5) | (post_army.sum(dim=-1) >= 0.25),
                1,
                best_f,
            )

            # 3. Near-field Roamer Wander & Aggro Trigger (`ROAM_NEAR -> ALERT_MARCH`)
            is_roam = st == PSTATE_ROAM_NEAR
            if is_roam.any():
                # Gentle random wander + gradual inward drift toward base after Day 2
                j_ang = torch.rand((Ba, K_TOTAL), generator=self.gen, device=dev) * (2.0 * math.pi)
                j_vec = torch.stack([torch.cos(j_ang), torch.sin(j_ang)], dim=-1)
                to_home = self.p_home_xy[b_idx] - pxy
                d_home = torch.norm(to_home, dim=-1, keepdim=True).clamp(min=1e-4)
                tether = torch.where(d_home > 14.0, (to_home / d_home) * 0.45, torch.zeros_like(to_home))
                roam_step = j_vec * 1.10 + tether + flow * roam_drift.view(Ba, 1, 1)
                new_rxy = pxy + roam_step
                pxy = torch.where(is_roam.unsqueeze(-1), new_rxy, pxy)

                # Aggro onto colony if roamer spots a frontier defense post/wall line or outer tents!
                at_sector_line = bf_valid & bf_has_def & (bf_cos >= 0.35) & (d_cc <= (bf_r_cc + 11.0))
                aggro_hit = is_roam & (
                    (bf_valid & bf_has_def & (min_d_fr <= 14.5))
                    | at_sector_line
                    | (d_cc <= (house_ring_r.unsqueeze(1) + 11.5))
                )
                if aggro_hit.any():
                    self._detract_from_region_pool(env, b_idx, aggro_hit)
                    st = torch.where(aggro_hit, torch.full_like(st, PSTATE_ALERT_MARCH), st)

            # 4. Compute effective particle speed (`cells / dt_h`) & advance `ALERT_MARCH / WAVE_MARCH`
            is_march = st >= PSTATE_ALERT_MARCH
            cnt_sum = pcnt.sum(dim=-1).clamp(min=1e-5)
            norm_spd = ((pcnt * self.tier_speed_1h.view(1, 1, 6)).sum(dim=-1) / cnt_sum) * dt_h
            # Wave columns run at >= 4.38 cells/h (exact vanilla 1.75 c/s runner sprint speed)
            norm_spd = torch.where(st == PSTATE_WAVE_MARCH, norm_spd.clamp(min=4.38 * dt_h), norm_spd)
            p_spd = torch.where(
                pboss_k == BOSS_KIND_MUTANT,
                torch.full_like(norm_spd, MUTANT_SPEED_1H * dt_h),
                torch.where(pboss_k == BOSS_KIND_GIANT, torch.full_like(norm_spd, GIANT_SPEED_1H * dt_h), norm_spd),
            )

            # Physical wall-line blocking across the entire sealed frontier sector (`bf_wall_hp > 0` seals `r <= bf_r_cc + 5`)
            is_wall_up = bf_valid & (bf_wall_tier >= 0.5) & (bf_wall_hp > 0.0)
            wall_line_r = bf_r_cc + 5.0
            blocked_by_wall = is_march & is_wall_up & (d_cc <= wall_line_r)

            # Move unblocked marching particles along obstacle-avoiding flow field
            cand_xy = pxy + flow * p_spd.unsqueeze(-1)
            cand_xy_x = torch.minimum(cand_xy[:, :, 0].clamp(min=2.0), gn_b - 3.0)
            cand_xy_y = torch.minimum(cand_xy[:, :, 1].clamp(min=2.0), gn_b - 3.0)
            cand_xy = torch.stack([cand_xy_x, cand_xy_y], dim=-1)

            # Exact radial wall-line anti-tunneling clamp: if moving crosses `d_cc <= wall_line_r` against a walled
            # frontier sector, clamp particle cleanly onto the outer wall face (`r = wall_line_r`)!
            cand_d_cc = torch.norm(cand_xy - cc_xy.unsqueeze(1), dim=-1).clamp(min=1e-4)
            crossed_wall = is_march & is_wall_up & (~blocked_by_wall) & (cand_d_cc <= wall_line_r)
            blocked_by_wall = blocked_by_wall | crossed_wall
            cand_dir = (cand_xy - cc_xy.unsqueeze(1)) / cand_d_cc.unsqueeze(-1)
            wall_snap_xy = cc_xy.unsqueeze(1) + cand_dir * wall_line_r.unsqueeze(-1)

            can_move = is_march & (~blocked_by_wall) & (d_cc > 4.5)
            pxy = torch.where(can_move.unsqueeze(-1), cand_xy, torch.where(crossed_wall.unsqueeze(-1), wall_snap_xy, pxy))

            # Post-move distances to sector wall line & CC
            bf_xy_post = torch.gather(fr_xy, 1, best_f.unsqueeze(-1).expand(-1, -1, 2))
            min_d_fr = torch.norm(pxy - bf_xy_post, dim=-1)
            d_cc = torch.norm(pxy - cc_xy.unsqueeze(1), dim=-1)

            # 5. Frontier Post Firing Range (Seals Entire Guarded/Fortified Sector Line!)
            has_free_strike = free_strike.sum(dim=1) >= 0.5
            post_has_fort = (fr_wall_hp > 0.0) | ((fr_sng_dps + fr_aoe_dps) >= 0.5)
            post_has_troops = post_army.sum(dim=-1) >= 0.25
            post_can_fight = fr_valid & (post_is_patrol | post_has_fort | post_has_troops | has_free_strike.unsqueeze(1))
            bf_can_fight = torch.gather(post_can_fight, 1, best_f)
            # Engaged at sector post `best_f` when particle is blocked at wall OR within firing band of that frontier line!
            # (`d_cc <= bf_r_cc + 11.5` and `d_cc >= bf_r_cc - 10.0` OR directly within 15 cells of post center)
            in_sector_fire_band = (
                bf_can_fight
                & (
                    blocked_by_wall
                    | (min_d_fr <= 15.0)
                    | ((bf_cos >= 0.35) & (d_cc <= (bf_r_cc + 11.5)) & (d_cc >= (bf_r_cc - 12.0)))
                )
            )
            engaged_fr = (is_march | (is_roam & bf_patrol)) & in_sector_fire_band

            # Particle BTK breakdown by class
            p_flood = pcnt[:, :, 0] * 1.0 + pcnt[:, :, 1] * 1.6 + pcnt[:, :, 2] * 1.8
            p_chub = pcnt[:, :, 3] * 6.0
            p_venom = pcnt[:, :, 4] * 3.0
            p_harpy = pcnt[:, :, 5] * 3.0
            p_boss = pboss_hp
            p_tot_btk = p_flood + p_chub + p_venom + p_harpy + p_boss

            # Aggregate engaged BTK per frontier post [Ba, 12]
            ef = engaged_fr.float()
            f_flood = torch.zeros((Ba, K_FR), dtype=torch.float32, device=dev)
            f_chub = torch.zeros((Ba, K_FR), dtype=torch.float32, device=dev)
            f_harpy = torch.zeros((Ba, K_FR), dtype=torch.float32, device=dev)
            f_venom = torch.zeros((Ba, K_FR), dtype=torch.float32, device=dev)
            f_boss = torch.zeros((Ba, K_FR), dtype=torch.float32, device=dev)
            f_wave_flag = torch.zeros((Ba, K_FR), dtype=torch.float32, device=dev)

            f_flood.scatter_add_(1, best_f, p_flood * ef)
            f_chub.scatter_add_(1, best_f, p_chub * ef)
            f_harpy.scatter_add_(1, best_f, p_harpy * ef)
            f_venom.scatter_add_(1, best_f, p_venom * ef)
            f_boss.scatter_add_(1, best_f, p_boss * ef)
            f_wave_flag.scatter_add_(1, best_f, (engaged_fr & pis_wave).float())

            f_tot_threat = f_flood + f_chub + f_harpy + f_venom + f_boss  # [Ba, 12]

            # Dynamic free_strike response: rally idle strike squad across attacked frontier posts proportional
            # to threat (single-choke wave -> 100% on that choke; 360-deg Final Swarm -> proportional multi-front
            # defense matching real `LiveTacticalMicro`, with honest geodesic march efficiency `rally_eff`!).
            atk_w = torch.where(f_tot_threat > 0.25, f_tot_threat, torch.zeros_like(f_tot_threat))
            atk_sum = atk_w.sum(dim=1, keepdim=True)
            rally_mask = (atk_sum.squeeze(1) > 0.25) & has_free_strike
            rally_oh = torch.zeros((Ba, K_FR), dtype=torch.float32, device=dev)
            if rally_mask.any():
                d_rally_all = torch.norm(fr_xy - cc_xy.unsqueeze(1), dim=-1)  # [Ba, K_FR]
                rally_eff_all = (1.0 - (d_rally_all / (v_sq_h.unsqueeze(1) * 4.5)).clamp(0.0, 0.72)).clamp(0.28, 0.85)
                share_all = atk_w / atk_sum.clamp(min=1e-4)
                rally_oh = torch.where(rally_mask.unsqueeze(1), share_all * rally_eff_all, rally_oh)

            # Total defending army at each frontier post for this 0.5h sub-step
            eff_post_arm = (
                post_army * post_eff_mul.unsqueeze(-1)
                + rally_oh.unsqueeze(-1) * free_strike.unsqueeze(1)
            )  # [Ba, 12, 4]

            # Without a wall against large hordes (>= 35 BTK), kiting/disruption reduces static firing rate (`0.72 -> 0.52`)
            no_wall_pen = 0.78 - 0.26 * ((f_tot_threat - 25.0) / 70.0).clamp(0.0, 1.0)
            hold_mul = torch.where((fr_wall_hp > 0.0) | (f_tot_threat <= 12.0), torch.ones_like(no_wall_pen), no_wall_pen)
            eff_post_arm = eff_post_arm * hold_mul.unsqueeze(-1)

            # Per-post 0.5h firepower caps (exact vanilla DPS & overkill cap)
            xi = 1.0 + (torch.rand((Ba, K_FR), generator=self.gen, device=dev) * 2.0 - 1.0) * env.dr_scale
            aoe_h = fr_aoe_dps * pwr_ok.unsqueeze(1) + eff_post_arm[:, :, 3] * u_flood[3] + eff_post_arm[:, :, 1] * 0.35
            sng_e_h = fr_sng_dps + (eff_post_arm * u_elite.view(1, 1, 4)).sum(dim=-1)
            sng_f_h = (
                fr_sng_dps * 0.85
                + eff_post_arm[:, :, 0] * u_flood[0]
                + eff_post_arm[:, :, 1] * u_flood[1]
                + eff_post_arm[:, :, 2] * u_flood[2]
            )
            rem_f, rem_c, rem_h, rem_v, rem_b, f_killed = self._resolve_combat_btk(
                env,
                b_idx,
                f_flood,
                f_chub,
                f_harpy,
                f_venom,
                f_boss,
                (aoe_h * dt_h) / xi,
                (sng_e_h * dt_h) / xi,
                (sng_f_h * dt_h) / xi,
            )
            env.killed_btk[b_idx] += f_killed.sum(dim=1)

            # Propagate exact survival fractions back to engaged particles
            sr_f = torch.where(f_flood > 1e-4, rem_f / f_flood.clamp(min=1e-4), torch.ones_like(f_flood))
            sr_c = torch.where(f_chub > 1e-4, rem_c / f_chub.clamp(min=1e-4), torch.ones_like(f_chub))
            sr_h = torch.where(f_harpy > 1e-4, rem_h / f_harpy.clamp(min=1e-4), torch.ones_like(f_harpy))
            sr_v = torch.where(f_venom > 1e-4, rem_v / f_venom.clamp(min=1e-4), torch.ones_like(f_venom))
            sr_b = torch.where(f_boss > 1e-4, rem_b / f_boss.clamp(min=1e-4), torch.ones_like(f_boss))

            p_sr_f = torch.where(engaged_fr, torch.gather(sr_f, 1, best_f), torch.ones_like(p_flood))
            p_sr_c = torch.where(engaged_fr, torch.gather(sr_c, 1, best_f), torch.ones_like(p_chub))
            p_sr_h = torch.where(engaged_fr, torch.gather(sr_h, 1, best_f), torch.ones_like(p_harpy))
            p_sr_v = torch.where(engaged_fr, torch.gather(sr_v, 1, best_f), torch.ones_like(p_venom))
            p_sr_b = torch.where(engaged_fr, torch.gather(sr_b, 1, best_f), torch.ones_like(p_boss))

            pcnt[:, :, :3] *= p_sr_f.unsqueeze(-1)
            pcnt[:, :, 3] *= p_sr_c
            pcnt[:, :, 4] *= p_sr_v
            pcnt[:, :, 5] *= p_sr_h
            pboss_hp *= p_sr_b

            # 6. Wall Damage, Wall Breaches & Harpy Tier-1 Vaulting
            blk_f = blocked_by_wall.float()
            if blocked_by_wall.any():
                b_flood = torch.zeros((Ba, K_FR), dtype=torch.float32, device=dev)
                b_chub = torch.zeros((Ba, K_FR), dtype=torch.float32, device=dev)
                b_harpy = torch.zeros((Ba, K_FR), dtype=torch.float32, device=dev)
                b_venom = torch.zeros((Ba, K_FR), dtype=torch.float32, device=dev)
                b_boss = torch.zeros((Ba, K_FR), dtype=torch.float32, device=dev)
                b_wave = torch.zeros((Ba, K_FR), dtype=torch.float32, device=dev)

                p_fl_post = pcnt[:, :, 0] * 1.0 + pcnt[:, :, 1] * 1.6 + pcnt[:, :, 2] * 1.8
                b_flood.scatter_add_(1, best_f, p_fl_post * blk_f)
                b_chub.scatter_add_(1, best_f, pcnt[:, :, 3] * 6.0 * blk_f)
                b_venom.scatter_add_(1, best_f, pcnt[:, :, 4] * 3.0 * blk_f)
                b_harpy.scatter_add_(1, best_f, pcnt[:, :, 5] * 3.0 * blk_f)
                b_boss.scatter_add_(1, best_f, pboss_hp * blk_f)
                b_wave.scatter_add_(1, best_f, (blocked_by_wall & pis_wave).float())

                # Harpies vault over Tier-1 Wood Walls (`w_tier < 1.8`)
                vault_h = torch.where(fr_wall_tier < 1.8, b_harpy * 0.75, torch.zeros_like(b_harpy))
                wall_h = b_harpy - vault_h

                # CoopTech_ShockSuppression (-30% enemy attack speed against walls)
                shock_f = (fr_aoe_dps >= 12.0) & has_shock_supp.unsqueeze(1)
                nb_supp = torch.where(shock_f, 0.70, 1.00)
                bo_supp = torch.where(shock_f & has_spire_boss.unsqueeze(1), 0.70, 1.00)

                # Exact vanilla focal-breach wall physics (`vanilla_zxrules_full.json` + `CLife.cs`):
                # Both `WallWood` (`400 HP`, 2-cell breach = `800 HP`) and `WallStone` (`1000 HP`, single = `2000 HP`,
                # double = `4000 HP`) have `Armor = 0.0` (NO fictional stone armor!).
                # Physical contact saturation: ~8-14 front-row melee zombies (`14..26 BTK`) and ~4-6 ranged Venoms
                # (`10..18 BTK`) + ~2 Bosses (`220 BTK`) can physically attack the 2-cell focal breach simultaneously.
                # Exact vanilla wall HP/h per BTK (`1h = 2.5s`):
                # - Flood (Med 10 DPS=25 HP/h / 1.6 BTK = 15.6; Weak 15/1.0 = 15.0) -> `15.5 HP/h/BTK`
                # - Chubby (40 DPS = 100 HP/h / 6.0 BTK) -> `16.7 HP/h/BTK`
                # - Harpy (100 DPS = 250 HP/h / 3.0 BTK, ~0.78 swing uptime) -> `65.0 HP/h/BTK`
                # - Venom (15 DPS = 37.5 HP/h / 3.0 BTK) -> `12.5 HP/h/BTK`
                # - Boss (Giant 500 HP/h / 150 BTK = 3.33; Mutant 150 HP/h / 65 BTK = 2.31) -> `3.00 HP/h/BTK`
                melee_cap = (12.0 + fr_width * 0.75).clamp(14.0, 26.0)
                melee_tot = (b_flood + b_chub + wall_h).clamp(min=1e-4)
                melee_sat = torch.minimum(torch.ones_like(melee_tot), melee_cap / melee_tot)
                eff_flood = b_flood * melee_sat
                eff_chub = b_chub * melee_sat
                eff_wall_h = wall_h * melee_sat
                eff_venom = torch.minimum(b_venom, (8.0 + fr_width * 0.45).clamp(10.0, 18.0))
                eff_boss = torch.minimum(b_boss, torch.full_like(b_boss, 220.0))

                w_dmg = (
                    (eff_flood * 15.50 + eff_chub * 16.70 + eff_wall_h * 65.00) * nb_supp * xi
                    + eff_venom * 12.50 * acid_mul.unsqueeze(1)
                    + eff_boss * 3.00 * bo_supp * xi
                ) * dt_h * env.strictness

                had_wall = (fr_wall_hp > 0.0) & (fr_wall_tier >= 0.5)
                new_whp = (fr_wall_hp - w_dmg).clamp(min=0.0)
                just_broke = had_wall & (new_whp <= 0.0)
                fr_wall_hp = new_whp

                # Write updated wall HP back to env.chk_wall_hp
                env.chk_wall_hp[b_idx.unsqueeze(1).expand_as(fr_chk_idx), fr_chk_idx] = torch.where(
                    fr_valid, new_whp, torch.gather(env.chk_wall_hp[b_idx], 1, fr_chk_idx)
                )

                if just_broke.any():
                    jb_b_loc, jb_f_loc = torch.nonzero(just_broke, as_tuple=True)
                    jb_b = b_idx[jb_b_loc]
                    jb_c = fr_chk_idx[jb_b_loc, jb_f_loc]
                    env.chk_wall_tier[jb_b, jb_c] = 0.0
                    env.chk_single_dps[jb_b, jb_c] *= 0.35
                    env.chk_aoe_dps[jb_b, jb_c] *= 0.35
                    fr_wall_tier = torch.where(just_broke, torch.zeros_like(fr_wall_tier), fr_wall_tier)
                    fr_sng_dps = torch.where(just_broke, fr_sng_dps * 0.35, fr_sng_dps)
                    fr_aoe_dps = torch.where(just_broke, fr_aoe_dps * 0.35, fr_aoe_dps)
                    # Record wave breach once per wave
                    w_br = (just_broke & (b_wave > 0.5)).any(dim=1) & (~self.wave_breach_logged[b_idx])
                    if w_br.any():
                        self.wave_breach_logged[b_idx[w_br]] = True
                        env.ep_waves_breached[b_idx[w_br]] += 1.0

                # Harpy vault bypass damage inside Tier-1 wall
                hv_hit = (vault_h >= 6.0) & (~just_broke) & had_wall
                if hv_hit.any():
                    h_b_loc = hv_hit.any(dim=1)
                    h_b = b_idx[h_b_loc]
                    v_tot = vault_h[h_b_loc].sum(dim=1)
                    env._apply_squad_damage(h_b, v_tot * 10.0 * dt_h, torch.zeros_like(v_tot))
                    env._damage_houses_in_region_vec(h_b, env.home_reg[h_b], (v_tot * 0.008).clamp(max=0.12))

            # 7. Frontier Defender Counter-Damage (Honest Wall Protection + Ranger Kiting Avoidance!)
            if env.strictness > 0.05 and (f_tot_threat > 0.1).any():
                # Only surviving zombies at posts WITH actual player units can hurt player units
                has_units_f = eff_post_arm.sum(dim=-1) >= 0.20
                open_f = (fr_wall_hp <= 0.0) & has_units_f
                # Venom acid hits over walls too, physically bounded by how many Venoms fit within 4.5-cell spit range
                # along `fr_width` (prevents 1,000 stacked Final Swarm Venoms from insta-nuking Snipers behind stone walls!)
                # Plus authentic range standoff behind intact walls (`0.55x` for long-range Snipers/Heavies at 8.5 range!).
                venom_spit_cap = (fr_width * 4.0).clamp(18.0, 72.0)
                eff_rem_v = torch.minimum(rem_v, venom_spit_cap)
                long_rng_share = (eff_post_arm[:, :, 2] + eff_post_arm[:, :, 3]) / eff_post_arm.sum(dim=-1).clamp(min=0.1)
                wall_standoff = torch.where(fr_wall_hp > 0.0, 1.0 - 0.45 * long_rng_share, torch.ones_like(long_rng_share))
                acid_f = (eff_rem_v * 3.8 * wall_standoff * acid_mul.unsqueeze(1) * dt_h * has_units_f.float()).sum(dim=1)

                # Exact speed-based kiting + physical frontline contact cap (a 3,000-BTK mob through 1 open breach
                # cannot simultaneously melee all 100 ranged units 8 cells behind in a single 0.5h tick!)
                unit_cnt_f = eff_post_arm.sum(dim=-1).clamp(min=0.1)
                runner_kite = ((v_sq_s - 1.80) / (4.00 - 1.80)).clamp(0.05, 0.85).unsqueeze(1)
                screened_fl = torch.minimum((rem_f - unit_cnt_f * 2.2).clamp(min=0.0), (unit_cnt_f * 5.0).clamp(min=25.0))
                eff_open_c = torch.minimum(rem_c, (unit_cnt_f * 3.0).clamp(min=18.0))
                eff_open_h = torch.minimum(rem_h, (unit_cnt_f * 1.5).clamp(min=12.0))
                eff_open_b = torch.minimum(rem_b, torch.full_like(rem_b, 160.0))
                melee_f = (
                    (
                        screened_fl * 2.4 * (1.0 - runner_kite)
                        + eff_open_c * 1.4 * (1.0 - runner_kite)
                        + eff_open_h * 14.0
                        + eff_open_b * 12.0
                    )
                    * dt_h
                    * open_f.float()
                ).sum(dim=1)

                hurt = (melee_f + acid_f) > 0.25
                if hurt.any():
                    env._apply_squad_damage(b_idx[hurt], melee_f[hurt] * env.strictness, acid_f[hurt] * env.strictness)

                # Exact decompiled `ZXRules.dat` `Activity / AttackCycleTime` frontier weapon noise:
                # Ranger (1@1.0s=1.0/s -> 0.35), Soldier (3@0.50s=6.0/s -> 4.80),
                # Sniper (10@2.20s=4.55/s -> 4.20), Thanatos Rocket (500@3.00s=166.7/s -> 22.0)!
                fighting_f = (f_tot_threat > 0.5).float()
                wep_noise = (
                    (
                        eff_post_arm[:, :, 0] * 0.35
                        + eff_post_arm[:, :, 1] * 4.80
                        + eff_post_arm[:, :, 2] * 4.20
                        + eff_post_arm[:, :, 3] * 22.0
                        + fr_sng_dps * 0.70
                        + fr_aoe_dps * 0.45
                    )
                    * fighting_f
                ).sum(dim=1)
                noise_add = (wep_noise * dt_h * env.noise_mul[b_idx]).clamp(max=220.0)
                # Authentic high-noise (DS 1.65x / VO 1.85x) loud-sentry perimeter aggro:
                # When open unwalled flanks exceed silent Rangers (forcing a loud Soldier/Sniper onto an open
                # flank on a high-noise map), firing bullets at perimeter roamers produces sharp local gunshot
                # spikes on that frontier (`0.0` on calm FA/BR/AL maps OR when all open flanks are covered by
                # silent Rangers or walls/Ballistas!).
                high_noise_map = (env.noise_mul[b_idx] >= 1.25) & (env.hour[b_idx] < 600)
                loud_open_post = (
                    open_f
                    & post_is_patrol
                    & (f_tot_threat >= 0.40)
                    & ((post_army[:, :, 1] + post_army[:, :, 2] + post_army[:, :, 3]) >= 0.10)
                )
                loud_posts_cnt = loud_open_post.float().sum(dim=1).clamp(max=3.0)
                loud_sentry_spike = torch.where(
                    high_noise_map & (loud_posts_cnt >= 0.5),
                    loud_posts_cnt * 50.0 * (env.noise_mul[b_idx] - 1.0) * dt_h * env.strictness,
                    torch.zeros_like(noise_add),
                )
                env.reg_noise[b_idx, h_reg] = (env.reg_noise[b_idx, h_reg] + noise_add + loud_sentry_spike).clamp(max=480.0)

            # 8. Interior Penetration: Unblocked Zombies Reaching Houses (`d_cc <= house_ring_r`) or CC (`d_cc <= 6.5`)
            p_fl_2 = pcnt[:, :, 0] * 1.0 + pcnt[:, :, 1] * 1.6 + pcnt[:, :, 2] * 1.8
            p_ch_2 = pcnt[:, :, 3] * 6.0
            p_ve_2 = pcnt[:, :, 4] * 3.0
            p_ha_2 = pcnt[:, :, 5] * 3.0
            p_bo_2 = pboss_hp
            p_btk_2 = p_fl_2 + p_ch_2 + p_ve_2 + p_ha_2 + p_bo_2

            in_interior = is_march & (~blocked_by_wall) & (p_btk_2 >= 0.25) & (d_cc <= house_ring_r.unsqueeze(1))
            if in_interior.any():
                # Interior reserve defense (`free_strike` + small CC baseline self-defense) fights intruders!
                im_f = in_interior.float()
                int_fl = (p_fl_2 * im_f).sum(dim=1)
                int_ch = (p_ch_2 * im_f).sum(dim=1)
                int_ha = (p_ha_2 * im_f).sum(dim=1)
                int_ve = (p_ve_2 * im_f).sum(dim=1)
                int_bo = (p_bo_2 * im_f).sum(dim=1)

                # Free strike squad defends interior at 0.85x; garrisoned strike squad turns around at 0.75x when
                # its wall broke or faces light threat (< 8 BTK), and peels 0.35x for major interior breaches (>= 6 BTK)
                # even while holding a wall (1:1 parity with real `LiveTacticalMicro` interior defense!)
                gar_threat = (f_tot_threat * is_gar_f.float()).sum(dim=1)
                gar_wall_up = ((fr_wall_hp > 0.0) & is_gar_f).any(dim=1)
                int_tot_in = int_fl + int_ch + int_ha + int_ve + int_bo
                gar_int_frac = torch.where(
                    (gar_threat < 8.0) | (~gar_wall_up),
                    torch.full_like(gar_threat, 0.75),
                    torch.where(int_tot_in >= 6.0, torch.full_like(gar_threat, 0.35), torch.zeros_like(gar_threat)),
                ).unsqueeze(1)
                int_arm = free_strike * 0.85 + gar_strike * gar_int_frac
                int_aoe = (int_arm[:, 3] * u_flood[3] + int_arm[:, 1] * 0.35) * dt_h
                int_sng_e = (0.65 + (int_arm * u_elite.unsqueeze(0)).sum(dim=1)) * dt_h
                int_sng_f = (
                    0.65
                    + int_arm[:, 0] * u_flood[0]
                    + int_arm[:, 1] * u_flood[1]
                    + int_arm[:, 2] * u_flood[2]
                ) * dt_h
                ir_f, ir_c, ir_h, ir_v, ir_b, i_killed = self._resolve_combat_btk(
                    env, b_idx, int_fl, int_ch, int_ha, int_ve, int_bo, int_aoe, int_sng_e, int_sng_f
                )
                env.killed_btk[b_idx] += i_killed

                # Apply interior survival ratio back to interior particles
                isr_f = torch.where(int_fl > 1e-4, ir_f / int_fl.clamp(min=1e-4), torch.ones_like(int_fl)).unsqueeze(1)
                isr_c = torch.where(int_ch > 1e-4, ir_c / int_ch.clamp(min=1e-4), torch.ones_like(int_ch)).unsqueeze(1)
                isr_h = torch.where(int_ha > 1e-4, ir_h / int_ha.clamp(min=1e-4), torch.ones_like(int_ha)).unsqueeze(1)
                isr_v = torch.where(int_ve > 1e-4, ir_v / int_ve.clamp(min=1e-4), torch.ones_like(int_ve)).unsqueeze(1)
                isr_b = torch.where(int_bo > 1e-4, ir_b / int_bo.clamp(min=1e-4), torch.ones_like(int_bo)).unsqueeze(1)

                pcnt[:, :, :3] *= torch.where(in_interior, isr_f, torch.ones_like(p_fl_2)).unsqueeze(-1)
                pcnt[:, :, 3] *= torch.where(in_interior, isr_c, torch.ones_like(p_ch_2))
                pcnt[:, :, 4] *= torch.where(in_interior, isr_v, torch.ones_like(p_ve_2))
                pcnt[:, :, 5] *= torch.where(in_interior, isr_h, torch.ones_like(p_ha_2))
                pboss_hp *= torch.where(in_interior, isr_b, torch.ones_like(p_bo_2))

                int_surv_tot = ir_f + ir_c + ir_h + ir_v + ir_b
                if env.strictness > 0.05:
                    # Defender losses during interior defense: exact same speed-based kiting & contact cap as Step 7!
                    int_u_cnt = int_arm.sum(dim=1).clamp(min=0.1)
                    int_kite = ((v_sq_s - 1.80) / (4.00 - 1.80)).clamp(0.05, 0.85)
                    int_screened_fl = torch.minimum((ir_f - int_u_cnt * 1.5).clamp(min=0.0), (int_u_cnt * 5.0).clamp(min=25.0))
                    int_melee = (
                        int_screened_fl * 2.6 * (1.0 - int_kite)
                        + torch.minimum(ir_c, (int_u_cnt * 3.0).clamp(min=18.0)) * 1.6 * (1.0 - int_kite)
                        + torch.minimum(ir_h, (int_u_cnt * 1.5).clamp(min=12.0)) * 14.0
                        + torch.minimum(ir_b, torch.full_like(ir_b, 160.0)) * 12.0
                    ) * dt_h * env.strictness
                    int_acid = torch.minimum(ir_v, (int_u_cnt * 2.0).clamp(min=20.0)) * 3.8 * acid_mul * dt_h * env.strictness
                    int_hurt = ((int_melee + int_acid) > 0.25) & (int_arm.sum(dim=1) >= 0.25)
                    if int_hurt.any():
                        env._apply_squad_damage(b_idx[int_hurt], int_melee[int_hurt], int_acid[int_hurt])

                    # Surviving intruders infect outer houses -> real TAB chain infection!
                    bite_m = (int_surv_tot >= 0.45) & (env.reg_houses[b_idx, h_reg] >= 0.5)
                    if bite_m.any():
                        bb_loc = torch.nonzero(bite_m, as_tuple=False).squeeze(-1)
                        bb = b_idx[bb_loc]
                        # 1 lone walker infects ~1.2 tents; big breach infects up to 28% of houses per 0.5h!
                        h_c = env.reg_houses[bb, env.home_reg[bb]].clamp(min=1.0)
                        inf_frac = ((int_surv_tot[bb_loc] * 0.95) / h_c).clamp(0.02, 0.28) * env.strictness
                        lost_col = env._damage_houses_in_region_vec(bb, env.home_reg[bb], inf_frac)
                        # Proportional local infection noise (small tent scratch = 6..12; major colony breach = up to 24/h)
                        bite_noise = (lost_col * 1.4).clamp(6.0, 24.0)
                        env.reg_noise[bb, env.home_reg[bb]] = (env.reg_noise[bb, env.home_reg[bb]] + bite_noise).clamp(max=480.0)

                        # Debounced telemetry: stray leak vs wave breach
                        is_w_int = (in_interior[bb_loc] & pis_wave[bb_loc]).any(dim=1)
                        is_stray = (~is_w_int) & ((env.hour[bb] - self.last_stray_leak_h[bb]) >= 4)
                        if is_stray.any():
                            sb = bb[is_stray]
                            env.ep_stray_leaks[sb] += 1.0
                            env.ep_stray_lost_col[sb] += lost_col[is_stray]
                            self.last_stray_leak_h[sb] = env.hour[sb]
                        w_new_br = is_w_int & (~self.wave_breach_logged[bb])
                        if w_new_br.any():
                            wb_br = bb[w_new_br]
                            self.wave_breach_logged[wb_br] = True
                            env.ep_waves_breached[wb_br] += 1.0

                        # Infected colonists turn into live Med Runners right inside the base!
                        new_inf = (lost_col * 0.25).clamp(max=28.0)
                        if (new_inf >= 0.5).any():
                            # Add directly into the strongest invading interior particle
                            lead_p = (p_btk_2[bb_loc] * in_interior[bb_loc].float()).argmax(dim=1)
                            pcnt[bb_loc, lead_p, 1] += new_inf

                    # Direct Command Center damage when zombies physically reach `d_cc <= 7.0`!
                    at_cc = in_interior & (d_cc <= 7.0)
                    if at_cc.any():
                        p_btk_3 = (
                            pcnt[:, :, 0] * 1.0
                            + pcnt[:, :, 1] * 1.6
                            + pcnt[:, :, 2] * 1.8
                            + pcnt[:, :, 3] * 6.0
                            + pcnt[:, :, 4] * 3.0
                            + pcnt[:, :, 5] * 3.0
                            + pboss_hp
                        )
                        cc_btk = (p_btk_3 * at_cc.float()).sum(dim=1)
                        hit_cc = cc_btk >= 0.35
                        if hit_cc.any():
                            ccb = b_idx[hit_cc]
                            # 1 stray walker chips CC slowly (`~0.015/h`), while an unstopped major breach kills
                            # the 3,000-HP CC in ~5h (10 sub-steps), giving a live interior army realistic time to save CC!
                            cc_dmg = (cc_btk[hit_cc] * 0.0040 * dt_h * env.strictness).clamp(0.012, 0.10)
                            env.cc_hp[ccb] = (env.cc_hp[ccb] - cc_dmg).clamp(min=0.0)
                            # CC citadel counterfire & melee attrition wears down zombies chewing directly on CC
                            at_cc_sub = at_cc[hit_cc]
                            pcnt[hit_cc] = torch.where(at_cc_sub.unsqueeze(-1), pcnt[hit_cc] * 0.68, pcnt[hit_cc])
                            pboss_hp[hit_cc] = torch.where(at_cc_sub, pboss_hp[hit_cc] * 0.85, pboss_hp[hit_cc])
                            w_cc_br = (at_cc_sub & pis_wave[hit_cc]).any(dim=1) & (~self.wave_breach_logged[ccb])
                            if w_cc_br.any():
                                self.wave_breach_logged[ccb[w_cc_br]] = True
                                env.ep_waves_breached[ccb[w_cc_br]] += 1.0

            # 9. Clean up dead particles (`btk < 0.15`) & commit updated particle tensors
            rem_tot = (
                pcnt[:, :, 0] * 1.0
                + pcnt[:, :, 1] * 1.6
                + pcnt[:, :, 2] * 1.8
                + pcnt[:, :, 3] * 6.0
                + pcnt[:, :, 4] * 3.0
                + pcnt[:, :, 5] * 3.0
                + pboss_hp
            )
            now_dead = alive_m & (rem_tot < 0.15)
            if now_dead.any():
                # If a roaming wild particle died without waking first, deduct from region pool too
                self._detract_from_region_pool(env, b_idx, now_dead)
                st = torch.where(now_dead, torch.zeros_like(st), st)
                pcnt = torch.where(now_dead.unsqueeze(-1), torch.zeros_like(pcnt), pcnt)
                pboss_hp = torch.where(now_dead, torch.zeros_like(pboss_hp), pboss_hp)
                pis_wave = pis_wave & (~now_dead)

            self.p_xy[b_idx] = pxy
            self.p_counts[b_idx] = pcnt
            self.p_boss_hp[b_idx] = pboss_hp
            self.p_state[b_idx] = st
            self.p_is_wave[b_idx] = pis_wave

        # Track remaining active wave BTK so Stage-1/2 settlement waits cleanly for wave combat completion
        wave_btk_now = (
            (
                self.p_counts[b_idx, :, 0] * 1.0
                + self.p_counts[b_idx, :, 1] * 1.6
                + self.p_counts[b_idx, :, 2] * 1.8
                + self.p_counts[b_idx, :, 3] * 6.0
                + self.p_counts[b_idx, :, 4] * 3.0
                + self.p_counts[b_idx, :, 5] * 3.0
                + self.p_boss_hp[b_idx]
            )
            * ((self.p_state[b_idx] == PSTATE_WAVE_MARCH) & self.p_is_wave[b_idx]).float()
        ).sum(dim=1)
        self.active_wave_remaining_btk[b_idx] = wave_btk_now

        # 10. Authentic 2D Map Resource Crate Pickup (every 4h from hour >= 16 when scouted & zombie-free!)
        # Near crates (0..2) unlock staggered Day 0.7..1.5 as starting Rangers scout (`d >= 10` cells clear);
        # Mid/Outer crates (3..7) require region control OR active push into that region (`d >= 14` cells clear)!
        if env.strictness > 0.05:
            can_pick_env = (env.hour[b_idx] >= 16) & ((env.hour[b_idx] % 4) == 0) & (env.army[b_idx, :2].sum(dim=1) >= 1.0) & (~self.crate_collected[b_idx]).any(dim=1)
            if can_pick_env.any():
                pb_c = b_idx[can_pick_env]
                c_uncol = ~self.crate_collected[pb_c]  # [np, 8]
                c_reg_c = self.crate_reg[pb_c].clamp(0, MAX_REGIONS - 1)
                c_exp = torch.gather(env.reg_explored[pb_c], 1, c_reg_c) >= 0.35
                c_ctrl = torch.gather(env.reg_controlled[pb_c], 1, c_reg_c) | (env.active_clear_reg[pb_c].unsqueeze(1) == c_reg_c)
                min_h_req = torch.tensor([16, 24, 36, 48, 48, 48, 72, 72], dtype=torch.long, device=dev).unsqueeze(0)
                time_ok = env.hour[pb_c].unsqueeze(1) >= min_h_req
                is_outer = torch.tensor([False, False, False, True, True, True, True, True], dtype=torch.bool, device=dev).unsqueeze(0)
                reg_ok = torch.where(is_outer, c_exp & c_ctrl, c_exp)
                cand_c = c_uncol & time_ok & reg_ok  # [np, 8]
                if cand_c.any():
                    z_alive = self.p_state[pb_c] != PSTATE_DEAD  # [np, K_TOTAL]
                    diff_cz = self.crate_xy[pb_c].unsqueeze(2) - self.p_xy[pb_c].unsqueeze(1)  # [np, 8, K_TOTAL, 2]
                    d2_cz = (diff_cz * diff_cz).sum(dim=-1)  # [np, 8, K_TOTAL]
                    d2_cz = torch.where(z_alive.unsqueeze(1), d2_cz, torch.full_like(d2_cz, 1e9))
                    d2_req = torch.where(is_outer, 196.0, 100.0)  # 10 cells near / 14 cells outer
                    safe_c = d2_cz.min(dim=-1).values >= d2_req
                    picked = cand_c & safe_c
                    if picked.any():
                        self.crate_collected[pb_c] = self.crate_collected[pb_c] | picked
                        self.ep_crates_collected[pb_c] += picked.float().sum(dim=1)
                        p_loc, c_loc = torch.nonzero(picked, as_tuple=True)
                        p_env = pb_c[p_loc]
                        p_kind = self.crate_kind[p_env, c_loc]
                        p_amt = self.crate_amt[p_env, c_loc]
                        for k_i in range(4):
                            km = p_kind == k_i
                            if km.any():
                                ke = p_env[km]
                                ka = p_amt[km]
                                env.stock[:, k_i].scatter_add_(0, ke, ka)
                        env.stock[pb_c, 0] = torch.minimum(env.stock[pb_c, 0], env.gold_cap[pb_c])
                        env.stock[pb_c, 1:5] = torch.minimum(env.stock[pb_c, 1:5], env.storage_cap[pb_c].unsqueeze(1))
