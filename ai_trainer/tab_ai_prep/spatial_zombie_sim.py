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
import torch.nn.functional as F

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
    MAP_GRID_RES,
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
N_SUBSTEPS_PER_HOUR = 1   # 1.0h (3.5s real-time) with radial wall-line anti-tunneling clamp (~1.14x total PPO cost!)

# Exact Vanilla zombie speeds in world cells per 1.0h tick (`RunSpeed * 3.5s`, `vanilla_zxrules_full.json` & `CMovable.cs`):
# [Weak(0.40/s), Med/Worker(1.75/s), Dressed(1.75/s), Chubby(1.75/s), Venom(1.75/s), Harpy(5.00/s)]
TIER_SPEED_1H = (1.40, 6.125, 6.125, 6.125, 6.125, 17.50)
MUTANT_SPEED_1H = 21.00   # 6.00 cells/s * 3.5s
GIANT_SPEED_1H = 14.00    # 4.00 cells/s * 3.5s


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
        micro_surrogate_path: Optional[str | Path] = None,
    ) -> None:
        self.B = int(batch_size)
        self.device = device
        self.gen = torch.Generator(device=device)
        self.gen.manual_seed(int(seed) + 17001)

        self.micro_surrogate = None
        if micro_surrogate_path:
            from .micro_combat_surrogate import load_micro_combat_surrogate
            self.micro_surrogate = load_micro_combat_surrogate(micro_surrogate_path, device)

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
                if "cc_res_needs_tesla" in raw.files:
                    self.c_cc_res_needs_tesla: Optional[torch.Tensor] = torch.tensor(
                        raw["cc_res_needs_tesla"], dtype=torch.bool, device=device
                    )  # [N, 3, 3] = [wood, stone, iron]
                else:
                    self.c_cc_res_needs_tesla = None
                if "reg_cap_2d" in raw.files:
                    self.c_reg_cap_2d: Optional[torch.Tensor] = torch.tensor(raw["reg_cap_2d"], dtype=torch.float32, device=device)
                    self.c_reg_prefarm_y: Optional[torch.Tensor] = torch.tensor(raw["reg_prefarm_y"], dtype=torch.float32, device=device)
                    self.c_reg_prefarm_t: Optional[torch.Tensor] = torch.tensor(raw["reg_prefarm_t"], dtype=torch.long, device=device)
                    self.c_reg_farm_y: Optional[torch.Tensor] = torch.tensor(raw["reg_farm_y"], dtype=torch.float32, device=device)
                    self.c_reg_farm_t: Optional[torch.Tensor] = torch.tensor(raw["reg_farm_t"], dtype=torch.long, device=device)
                    self.c_reg_saw_y: Optional[torch.Tensor] = torch.tensor(raw["reg_saw_y"], dtype=torch.float32, device=device)
                    self.c_reg_saw_t: Optional[torch.Tensor] = torch.tensor(raw["reg_saw_t"], dtype=torch.long, device=device)
                    self.c_reg_quarry_y: Optional[torch.Tensor] = torch.tensor(raw["reg_quarry_y"], dtype=torch.float32, device=device)
                    self.c_reg_quarry_t: Optional[torch.Tensor] = torch.tensor(raw["reg_quarry_t"], dtype=torch.long, device=device)
                else:
                    self.c_reg_cap_2d = None
                    self.c_reg_prefarm_y = None
                    self.c_reg_prefarm_t = None
                    self.c_reg_farm_y = None
                    self.c_reg_farm_t = None
                    self.c_reg_saw_y = None
                    self.c_reg_saw_t = None
                    self.c_reg_quarry_y = None
                    self.c_reg_quarry_t = None
                if "map_static_32" in raw.files and "reg_id_32" in raw.files:
                    self.c_map_static_32: Optional[torch.Tensor] = torch.tensor(
                        raw["map_static_32"], dtype=torch.uint8, device=device
                    )  # [N, 6, 32, 32]
                    self.c_reg_id_32: Optional[torch.Tensor] = torch.tensor(
                        raw["reg_id_32"], dtype=torch.long, device=device
                    ).clamp(0, MAX_REGIONS - 1)  # [N, 32, 32]
                    # v23 precomputed per-region walkable & resource totals for O(1) GPU safe-fraction aggregation
                    n_maps = int(self.c_map_static_32.shape[0])
                    st_f = self.c_map_static_32.float() * (1.0 / 255.0)
                    walk_f = (st_f[:, 0] < 0.85).float().reshape(n_maps, -1)
                    reg_fl = self.c_reg_id_32.reshape(n_maps, -1)
                    walk_sum = torch.zeros((n_maps, MAX_REGIONS), dtype=torch.float32, device=device)
                    walk_sum.scatter_add_(1, reg_fl, walk_f)
                    self.c_reg_walk_sum: Optional[torch.Tensor] = walk_sum
                    res_sum = torch.zeros((n_maps, MAX_REGIONS, 5), dtype=torch.float32, device=device)
                    for rk in range(5):
                        rf = st_f[:, 1 + rk].reshape(n_maps, -1)
                        res_sum[:, :, rk].scatter_add_(1, reg_fl, rf)
                    self.c_reg_res_sum: Optional[torch.Tensor] = res_sum
                else:
                    self.c_map_static_32 = None
                    self.c_reg_id_32 = None
                    self.c_reg_walk_sum = None
                    self.c_reg_res_sum = None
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
            self.c_cc_res_needs_tesla = None
            self.c_reg_cap_2d = None
            self.c_reg_prefarm_y = None
            self.c_reg_prefarm_t = None
            self.c_reg_farm_y = None
            self.c_reg_farm_t = None
            self.c_reg_saw_y = None
            self.c_reg_saw_t = None
            self.c_reg_quarry_y = None
            self.c_reg_quarry_t = None
            self.c_map_static_32 = None
            self.c_reg_id_32 = None
            self.c_reg_walk_sum = None
            self.c_reg_res_sum = None

        # Precomputed 32x32 bin coordinate grid for fast GPU CC-beacon rasterization
        _g_lin = torch.arange(MAP_GRID_RES, dtype=torch.float32, device=device) + 0.5
        _gy, _gx = torch.meshgrid(_g_lin, _g_lin, indexing="ij")
        self._g32_x = _gx.unsqueeze(0)  # [1, 32, 32]
        self._g32_y = _gy.unsqueeze(0)  # [1, 32, 32]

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
        self.last_open_width = torch.zeros((B,), dtype=torch.float32, device=device)
        self.recent_breach_alert = torch.zeros((B,), dtype=torch.float32, device=device)
        self.perimeter_intruder_near = torch.zeros((B,), dtype=torch.bool, device=device)
        self.last_surr_triage_walls = torch.zeros((B,), dtype=torch.float32, device=device)
        # v25.0 Pre-breach tactical defense pressure feedback (1:1 aligned with `NeuralTacticalMicro`!)
        self.frontline_pressure = torch.zeros((B,), dtype=torch.float32, device=device)
        self.attrition_pressure = torch.zeros((B,), dtype=torch.float32, device=device)
        self.choke_pressure = torch.zeros((B, MAX_CHOKEPOINTS), dtype=torch.float32, device=device)
        # v21 asymmetric primary housing-sprawl angle around CC (models real single-flank tent sprawl!)
        self.home_housing_ang = torch.zeros((B,), dtype=torch.float32, device=device)
        # v22 progressive Day 0..5 home-perimeter cleared radius (starts at authentic vanilla Day 0 `r=14.0`, NOT free `22.0`!)
        self.home_cleared_r = torch.full((B,), 14.0, dtype=torch.float32, device=device)
        # v23 real-zombie-position 32x32 progressive safe frontier (`tile_safe_32` -> `reg_safe_frac`, `reg_safe_res_frac`)
        self.tile_safe_32 = torch.zeros((B, MAP_GRID_RES, MAP_GRID_RES), dtype=torch.float32, device=device)
        self.reg_safe_frac = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=device)
        self.reg_safe_res_frac = torch.zeros((B, MAX_REGIONS, 5), dtype=torch.float32, device=device)
        self.reg_init_btk = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=device)

        # Exact Vanilla unannounced 4-edge `ZXLevelEvent` schedules (`Roaming Infected Weak` & `Roaming Infected Medium`)
        self.roam_weak_next_h = torch.full((B,), 48, dtype=torch.long, device=device)
        self.roam_weak_reps = torch.zeros((B,), dtype=torch.long, device=device)
        self.roam_med_next_h = torch.full((B,), 600, dtype=torch.long, device=device)
        self.roam_med_reps = torch.zeros((B,), dtype=torch.long, device=device)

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
        self.last_open_width[idx] = 0.0
        self.recent_breach_alert[idx] = 0.0
        self.perimeter_intruder_near[idx] = False
        self.last_surr_triage_walls[idx] = 0.0
        self.frontline_pressure[idx] = 0.0
        self.attrition_pressure[idx] = 0.0
        self.choke_pressure[idx] = 0.0
        self.home_housing_ang[idx] = torch.rand((n,), generator=self.gen, device=dev) * (2.0 * math.pi) - math.pi
        pop_hi_init = (env.pop_scale[idx] - 1.0).clamp(0.0, 1.0)
        noi_hi_init = (env.noise_mul[idx] - 1.0).clamp(0.0, 0.5)
        self.home_cleared_r[idx] = 14.0

        # Exact Vanilla `MapGenerator.cs` L890-954 `Roaming Infected Weak` & `Roaming Infected Medium` schedules:
        # Low-pop (`factor_pop < 0.85`): Weak start=240h, rep=120h (5 reps); Med start=960h, rep=240h (5 reps)
        # Normal/high-pop: Weak start=48h, rep=48h (10 reps); Med start=600h, rep=144h (10 reps)
        f_dur_r = (env.max_hours[idx].float() / 2400.0).clamp(0.4, 2.0)
        low_pop_r = env.base_pop_factor[idx] < 0.85
        self.roam_weak_next_h[idx] = torch.ceil(torch.where(low_pop_r, torch.full_like(f_dur_r, 240.0), torch.full_like(f_dur_r, 48.0)) * f_dur_r).long()
        self.roam_weak_reps[idx] = 0
        med_base_h = torch.ceil(torch.where(low_pop_r, torch.full_like(f_dur_r, 960.0), torch.full_like(f_dur_r, 600.0)) * f_dur_r).long()
        med_jitter_h = torch.randint(0, 25, (n,), generator=self.gen, device=dev)
        self.roam_med_next_h[idx] = med_base_h + med_jitter_h
        self.roam_med_reps[idx] = 0

        if self.has_baked_spatial:
            self.env_grid_n[idx] = self.c_grid_n[m_idx]
            xy = self.c_init_xy[m_idx, slot]                   # [n, 160, 2]
            cnt = self.c_init_counts[m_idx, slot] * d_scale    # [n, 160, 6]
            boss = self.c_init_boss[m_idx, slot]               # [n, 160]
            reg = self.c_init_reg[m_idx, slot]                 # [n, 160]
            st = self.c_init_state[m_idx, slot]                # [n, 160]

            # Slots `0..31` (`K_INDIV_ROAM`): near-perimeter individual roamers (`PSTATE_ROAM_NEAR`).
            # Exact vanilla TAB ring zoning (`vo19_day0_revealed`): inner ring (`d < 19c`) is strictly slow Walkers;
            # on high-pop (`>= 1.35`, 900% VO) or high-noise (`>= 1.20`, DS) maps, Runners begin at outer near-ring (`d >= 19c`)!
            cc_xy_init = env.reg_cent[idx, env.home_reg[idx]].unsqueeze(1)
            d_cc_init = torch.norm(xy - cc_xy_init, dim=-1)
            indiv_m = (st[:, :K_INDIV_ROAM] == PSTATE_ROAM_NEAR)
            if indiv_m.any():
                c_sub = cnt[:, :K_INDIV_ROAM]
                has_z_sub = c_sub.sum(dim=-1) > 0.05  # [n, 32]
                c_flat = torch.where(c_sub > 0.05, torch.ones_like(c_sub), torch.zeros_like(c_sub))
                hi_danger_n = ((pop_hi_init >= 0.30) | (noi_hi_init >= 0.20)).unsqueeze(1)  # [n, 1]
                if hi_danger_n.any():
                    p_run_n = (0.08 + 0.28 * pop_hi_init + 0.36 * noi_hi_init).clamp(0.0, 0.50).unsqueeze(1)
                    # Deterministic stateless hash (avoids shifting shared `self.gen` RNG stream for seeded suites)
                    s_ar_r = torch.arange(K_INDIV_ROAM, device=dev, dtype=torch.long).unsqueeze(0)
                    h_mix = ((m_idx.unsqueeze(1) * 2654435761 + s_ar_r * 40503 + idx.unsqueeze(1) * 12289) & 0xFFFF).float() / 65536.0
                    promote_run = hi_danger_n & indiv_m & has_z_sub & (d_cc_init[:, :K_INDIV_ROAM] >= 19.0) & (h_mix < p_run_n)
                    c_flat[:, :, 0] = torch.where(promote_run, torch.zeros_like(c_flat[:, :, 0]), c_flat[:, :, 0])
                    c_flat[:, :, 1] = torch.where(promote_run, torch.ones((n, K_INDIV_ROAM), device=dev), c_flat[:, :, 1])
                cnt[:, :K_INDIV_ROAM] = c_flat
            pack_m = st[:, K_INDIV_ROAM:K_NEAR] == PSTATE_ROAM_NEAR
            if pack_m.any():
                st[:, K_INDIV_ROAM:K_NEAR] = torch.where(
                    pack_m,
                    torch.full_like(st[:, K_INDIV_ROAM:K_NEAR], PSTATE_SLEEP_WILD),
                    st[:, K_INDIV_ROAM:K_NEAR],
                )

            # Preserve authentic `.tabmap.bin` near-CC wild zombies (ZERO synthetic deletion ring!).
            # Only strip slots that physically overlap the 5x5 Command Center core (`d_cc < 4.5`) or ally CC core.
            h_reg = env.home_reg[idx].unsqueeze(1)
            a_reg = env.ally_reg[idx].unsqueeze(1)
            in_safe_r = (reg == h_reg) | (env.has_ally_cc[idx].unsqueeze(1) & (reg == a_reg))
            cc_xy = env.reg_cent[idx, env.home_reg[idx]].unsqueeze(1)
            d_cc = torch.norm(xy - cc_xy, dim=-1)
            slot_ar = torch.arange(K_WILD, device=dev).unsqueeze(0)
            kill_m = (d_cc < 4.5) | (in_safe_r & (slot_ar >= K_NEAR))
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
                near_xy = cc_xy + dir_u * torch.clamp(d_norm * 0.65, min=22.0, max=32.0)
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

        # Pure vanilla: ZERO fabricated synthetic free resource crates (`crate_collected=True`, real map pickables
        # are earned strictly by clearing Doom Villages 2/4/6 Pickables on destruction!).
        self.crate_xy[idx] = 0.0
        self.crate_reg[idx] = 0
        self.crate_kind[idx] = 0
        self.crate_amt[idx] = 0.0
        self.crate_collected[idx] = True
        self.ep_crates_collected[idx] = 0.0
        self.tile_safe_32[idx] = 0.0
        self.reg_safe_frac[idx] = 0.0
        self.reg_safe_res_frac[idx] = 0.0
        self.reg_init_btk[idx] = (
            torch.matmul(env.reg_zombies[idx], self.btk_w)
            + env.reg_mutants[idx] * MUTANT_BTK_WEIGHT
            + env.reg_giants[idx] * GIANT_BTK_WEIGHT
            + env.reg_doom_pool[idx] * 1.5
        )
        self.compute_progressive_safe_grid(env, b_idx=idx)

    @torch.no_grad()
    def compute_progressive_safe_grid(
        self,
        env: object,
        b_idx: Optional[torch.Tensor] = None,
    ) -> None:
        """v23 Real-Zombie-Position 32x32 Progressive Safe Frontier:
        Computes exact walkable, explored, zombie-free (`3x3` max-pool ~8-12c safety clearance around every live
        particle & DoomVillage), and core-connected `tile_safe_32 [Ba, 32, 32]`, then aggregates per-region
        walkable & per-resource (`[food, wood, stone, iron, oil]`) unlocked fractions (`0..1`) via `scatter_add_`.
        Enables authentic push-a-bit / build-a-bit expansion without EVER letting buildings spawn in zombies' faces!"""
        dev = self.device
        if b_idx is None:
            b_idx = torch.arange(self.B, device=dev)
        Ba = int(b_idx.numel())
        if Ba == 0:
            return
        R = MAP_GRID_RES
        h_reg = env.home_reg[b_idx]  # [Ba]
        reg_ar = torch.arange(MAX_REGIONS, device=dev).unsqueeze(0)
        is_home = reg_ar == h_reg.unsqueeze(1)
        hi_threat_u = ((env.pop_scale[b_idx] >= 1.35) | (env.noise_mul[b_idx] >= 1.20)).unsqueeze(1)
        home_floor = torch.where(hi_threat_u, torch.full((Ba, 1), 0.35, device=dev), torch.full((Ba, 1), 0.45, device=dev))
        home_unlock = torch.maximum(((self.home_cleared_r[b_idx] - 10.0) / 11.5).clamp(0.35, 1.0).unsqueeze(1), home_floor)

        if self.c_map_static_32 is None or self.c_reg_id_32 is None or self.c_reg_walk_sum is None or self.c_reg_res_sum is None:
            # Analytic fallback for synthetic test corpora without baked 32x32 rasters:
            # Controlled regions are 1.0 (home scaled by progressive `home_unlock`); adjacent explored regions with
            # partial clearing unlock smoothly based on cleared particle fraction while remaining strictly gated on zombies!
            ctrl_f = env.reg_controlled[b_idx].float()
            safe_f = torch.where(is_home, torch.maximum(ctrl_f * home_unlock, home_unlock), ctrl_f)
            # Partial progress on explored adjacent regions whose static pool has been partially cleared
            z_cur = torch.matmul(env.reg_zombies[b_idx], self.btk_w) + env.reg_mutants[b_idx] * MUTANT_BTK_WEIGHT + env.reg_giants[b_idx] * GIANT_BTK_WEIGHT
            adj_ctrl = torch.bmm(env.reg_adj[b_idx].float(), env.reg_controlled[b_idx].float().unsqueeze(-1)).squeeze(-1) > 0
            part_ok = env.reg_valid[b_idx] & (~env.reg_controlled[b_idx]) & adj_ctrl & (env.reg_explored[b_idx] >= 0.25) & (env.reg_doom_hp[b_idx] <= 0.0) & ((env.reg_mutants[b_idx] + env.reg_giants[b_idx]) < 0.2)
            # Unlock partial fraction inversely with remaining zombie density (0 when heavy >= 30 BTK, up to 0.75 near empty)
            part_f = ((30.0 - z_cur) / 35.0).clamp(0.0, 0.75) * part_ok.float()
            safe_f = torch.maximum(safe_f, part_f) * env.reg_valid[b_idx].float()
            safe_res = safe_f.unsqueeze(-1).expand(-1, -1, 5).clone()
            self.reg_safe_frac[b_idx] = safe_f
            self.reg_safe_res_frac[b_idx] = safe_res
            if hasattr(env, "reg_safe_frac"):
                env.reg_safe_frac[b_idx] = safe_f
                env.reg_safe_res_frac[b_idx] = safe_res
            return

        m_idx = env.map_idx[b_idx]
        reg_id = self.c_reg_id_32[m_idx]                     # [Ba, 32, 32]
        flat_reg = reg_id.reshape(Ba, R * R)
        static_f = self.c_map_static_32[m_idx].float() * (1.0 / 255.0)  # [Ba, 6, 32, 32]
        walkable = static_f[:, 0] < 0.85                     # [Ba, 32, 32]
        exp32 = torch.gather(env.reg_explored[b_idx], 1, flat_reg).reshape(Ba, R, R)
        ctrl32 = torch.gather(env.reg_controlled[b_idx].float(), 1, flat_reg).reshape(Ba, R, R) > 0.5

        gn = self.env_grid_n[b_idx].clamp(min=64.0)          # [Ba]
        scale = float(R) / gn                                # [Ba]

        # 1. Rasterize ALL alive 2D enemy particles + DoomVillages onto 32x32, then 3x3 dilate (~8-12c exclusion buffer!)
        z_alive = (self.p_state[b_idx] != PSTATE_DEAD).float()
        z_btk = (torch.matmul(self.p_counts[b_idx], self.btk_w) + self.p_boss_hp[b_idx] * 0.25) * z_alive  # [Ba, K_TOTAL]
        zx = (self.p_xy[b_idx, :, 0] * scale.unsqueeze(1)).long().clamp(0, R - 1)
        zy = (self.p_xy[b_idx, :, 1] * scale.unsqueeze(1)).long().clamp(0, R - 1)
        z_flat = zy * R + zx
        z_grid = torch.zeros((Ba, R * R), dtype=torch.float32, device=dev)
        z_grid.scatter_add_(1, z_flat, z_btk)
        if self.c_doom_xy is not None and self.c_doom_reg is not None:
            d_reg = self.c_doom_reg[m_idx]                   # [Ba, 8]
            d_valid = d_reg >= 0
            d_pool = torch.gather(env.reg_doom_pool[b_idx], 1, d_reg.clamp(0, MAX_REGIONS - 1))
            d_w = torch.where(d_valid & (d_pool > 0.5), torch.full_like(d_pool, 45.0), torch.zeros_like(d_pool))
            d_xy = self.c_doom_xy[m_idx]
            dx_g = (d_xy[:, :, 0] * scale.unsqueeze(1)).long().clamp(0, R - 1)
            dy_g = (d_xy[:, :, 1] * scale.unsqueeze(1)).long().clamp(0, R - 1)
            z_grid.scatter_add_(1, dy_g * R + dx_g, d_w)
        z_grid_2d = z_grid.reshape(Ba, 1, R, R)
        # Regional clearing fraction cap: prevents 6-step flood-fill from snaking between sparse K_WILD=160
        # cluster centroids into untouched wild regions holding 500..1,000+ zombies on Day 0!
        # Clearing the front X% of a region's zombies unlocks BOTH front 32x32 bins AND up to X% of that region!
        cur_reg_btk = (
            torch.matmul(env.reg_zombies[b_idx], self.btk_w)
            + env.reg_mutants[b_idx] * MUTANT_BTK_WEIGHT
            + env.reg_giants[b_idx] * GIANT_BTK_WEIGHT
            + env.reg_doom_pool[b_idx] * 1.5
        )
        init_btk = torch.maximum(self.reg_init_btk[b_idx], cur_reg_btk)
        raw_cleared = torch.where(
            init_btk > 5.0,
            (1.0 - cur_reg_btk / init_btk.clamp(min=5.0)).clamp(0.0, 1.0),
            torch.ones_like(init_btk),
        )
        # Concave inner-fringe unlock curve `1.5 * x / (x + 0.5)`:
        # - Untouched wild region (`x = 0`): `0.00` (ZERO Day-0 flood-fill leakage!)
        # - Clearing inner ~7% border Walkers (`~65 BTK`): `0.184 >= 0.18` unlocks push-a-bit/build-a-bit immediately!
        # - Clearing 25% -> `0.50`, 50% -> `0.75`, remaining `cur_reg_btk < 4.0` -> `1.00`.
        cleared_ratio = torch.where(
            (init_btk <= 5.0) | (cur_reg_btk < 4.0),
            torch.ones_like(raw_cleared),
            ((1.50 * raw_cleared) / (raw_cleared + 0.50)).clamp(0.0, 1.0),
        )
        # Cannot claim >50% of a region while its DoomVillage is still standing
        cleared_ratio = torch.where(env.reg_doom_hp[b_idx] > 0.0, cleared_ratio.clamp(max=0.50), cleared_ratio)
        # Controlled regions & home_reg are unconstrained by wild `cleared_ratio`
        reg_cleared_cap = torch.where(env.reg_controlled[b_idx] | is_home, torch.ones_like(cleared_ratio), cleared_ratio)

        z_center = z_grid_2d.squeeze(1)                      # [Ba, 32, 32]
        z_nb_max = F.max_pool2d(z_grid_2d, kernel_size=3, stride=1, padding=1).squeeze(1)
        is_large_map = (gn >= 384.0).view(Ba, 1, 1)
        zombie_clear = torch.where(
            is_large_map,
            (z_center < 1.5) & (z_nb_max < 12.0),
            (z_center < 1.5) & (z_nb_max < 6.0),
        )
        reg_enterable = env.reg_controlled[b_idx] | is_home | (raw_cleared >= 0.03) | (init_btk <= 5.0)
        enter32 = torch.gather(reg_enterable.float(), 1, flat_reg).reshape(Ba, R, R) > 0.5

        # 2. Seed safe core at CC (`r <= home_cleared_r`) + any controlled zombie-clear tiles, then flood-fill 6 steps
        #    through `(walkable & explored & zombie_clear & enter32)` so untouched wild regions NEVER leak free land!
        home_xy = env.reg_cent[b_idx, h_reg]                 # [Ba, 2]
        hx_g = (home_xy[:, 0] * scale).view(Ba, 1, 1)
        hy_g = (home_xy[:, 1] * scale).view(Ba, 1, 1)
        d2_cc_g = (self._g32_x - hx_g) ** 2 + (self._g32_y - hy_g) ** 2
        cc_r_g = (self.home_cleared_r[b_idx] * scale).clamp(min=1.6).view(Ba, 1, 1)
        cc_core = (d2_cc_g <= (cc_r_g * cc_r_g)) & (z_center < 3.0)

        passable = walkable & (exp32 >= 0.15) & zombie_clear & enter32
        reach = (cc_core & walkable) | (ctrl32 & passable)
        reach_f = reach.float().unsqueeze(1)
        pass_f = passable.float().unsqueeze(1)
        for _ in range(6):
            reach_f = torch.maximum(reach_f, F.max_pool2d(reach_f, kernel_size=3, stride=1, padding=1) * pass_f)
        tile_safe = reach_f.squeeze(1)                       # [Ba, 32, 32] in {0.0, 1.0}
        self.tile_safe_32[b_idx] = tile_safe

        # 3. Fused single-kernel aggregation of walkable + 5 resource channels `[Ba, 6, 32*32]` -> `[Ba, 6, MAX_REGIONS]`
        ch6 = torch.cat([walkable.float().unsqueeze(1), static_f[:, 1:6]], dim=1)  # [Ba, 6, 32, 32]
        weighted6 = (ch6 * tile_safe.unsqueeze(1)).reshape(Ba, 6, R * R)
        acc6 = torch.zeros((Ba, 6, MAX_REGIONS), dtype=torch.float32, device=dev)
        acc6.scatter_add_(2, flat_reg.unsqueeze(1).expand(-1, 6, -1), weighted6)

        tot_w = self.c_reg_walk_sum[m_idx]
        raw_sf = torch.where(tot_w > 0.5, (acc6[:, 0] / tot_w.clamp(min=1.0)).clamp(0.0, 1.0), env.reg_controlled[b_idx].float())
        safe_frac = torch.minimum(raw_sf, reg_cleared_cap)
        safe_frac = torch.where(is_home, torch.maximum(safe_frac, home_unlock), safe_frac) * env.reg_valid[b_idx].float()

        tot_res_all = self.c_reg_res_sum[m_idx]              # [Ba, MAX_REGIONS, 5]
        acc_res = acc6[:, 1:6].transpose(1, 2)               # [Ba, MAX_REGIONS, 5]
        raw_res = torch.where(
            tot_res_all > 0.05,
            (acc_res / tot_res_all.clamp(min=0.05)).clamp(0.0, 1.0),
            safe_frac.unsqueeze(-1).expand(-1, -1, 5),
        )
        res_cap = (reg_cleared_cap * 1.15).clamp(max=1.0).unsqueeze(-1)
        safe_res = torch.minimum(raw_res, res_cap)
        home_v_open = (is_home & (self.home_cleared_r[b_idx].unsqueeze(1) >= 16.2)).unsqueeze(-1)
        safe_res = torch.where(home_v_open, torch.maximum(safe_res, safe_frac.unsqueeze(-1)), safe_res)

        self.reg_safe_frac[b_idx] = safe_frac
        self.reg_safe_res_frac[b_idx] = safe_res
        if hasattr(env, "reg_safe_frac"):
            env.reg_safe_frac[b_idx] = safe_frac
            env.reg_safe_res_frac[b_idx] = safe_res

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

    def sync_clear_particles_2d(
        self,
        c_b: torch.Tensor,
        c_r: torch.Tensor,
        kill_btk: torch.Tensor,
        cc_xy: torch.Tensor,
        cleared_mask: torch.Tensor,
    ) -> None:
        """v23 Nearest-First 2D Particle Clearing:
        Kills static wild/roaming particles in `(c_b, c_r)` starting from the particles CLOSEST to the colony
        (instead of uniform region scaling). Clearing the front 40% of a region immediately empties the front
        32x32 bins so `tile_safe_32` & `reg_safe_frac` advance tile-by-tile while keeping rear zombies blocking!"""
        n_c = int(c_b.numel())
        if n_c == 0:
            return
        dev = self.device
        in_r = (
            (self.p_reg[c_b] == c_r.unsqueeze(1))
            & self.p_in_reg_pool[c_b]
            & ((self.p_state[c_b] == PSTATE_SLEEP_WILD) | (self.p_state[c_b] == PSTATE_ROAM_NEAR))
        )  # [n_c, K_TOTAL]
        if not in_r.any():
            return

        # Distance from each particle to home CC (nearest front particles sorted first!)
        d_cc = torch.norm(self.p_xy[c_b] - cc_xy.unsqueeze(1), dim=-1)  # [n_c, K_TOTAL]
        sort_key = torch.where(in_r, d_cc, torch.full_like(d_cc, 1e6))
        order = torch.argsort(sort_key, dim=1)  # [n_c, K_TOTAL]

        p_btk_all = torch.matmul(self.p_counts[c_b], self.btk_w) + self.p_boss_hp[c_b]  # [n_c, K_TOTAL]
        in_r_ord = torch.gather(in_r, 1, order)
        btk_ord = torch.gather(p_btk_all, 1, order) * in_r_ord.float()
        cum_after = torch.cumsum(btk_ord, dim=1)
        cum_before = cum_after - btk_ord
        rem_budget = (kill_btk.clamp(min=0.0).unsqueeze(1) - cum_before).clamp(min=0.0)
        take_btk = torch.minimum(btk_ord, rem_budget)
        surv_ord = torch.where(btk_ord > 1e-4, ((btk_ord - take_btk) / btk_ord.clamp(min=1e-4)).clamp(0.0, 1.0), torch.ones_like(btk_ord))
        surv_ord = torch.where(cleared_mask.unsqueeze(1) & in_r_ord, torch.zeros_like(surv_ord), surv_ord)

        # Scatter surviving ratio back to original slot order
        surv_orig = torch.ones_like(p_btk_all)
        surv_orig.scatter_(1, order, surv_ord)
        scale = torch.where(in_r, surv_orig, torch.ones_like(surv_orig))

        self.p_counts[c_b] *= scale.unsqueeze(-1)
        self.p_boss_hp[c_b] *= scale

        kill_r = in_r & (cleared_mask.unsqueeze(1) | ((self.p_counts[c_b].sum(dim=-1) + self.p_boss_hp[c_b]) < 0.20))
        if kill_r.any():
            self.p_counts[c_b] = torch.where(kill_r.unsqueeze(-1), torch.zeros_like(self.p_counts[c_b]), self.p_counts[c_b])
            self.p_boss_hp[c_b] = torch.where(kill_r, torch.zeros_like(self.p_boss_hp[c_b]), self.p_boss_hp[c_b])
            self.p_state[c_b] = torch.where(kill_r, torch.zeros_like(self.p_state[c_b]), self.p_state[c_b])
            self.p_in_reg_pool[c_b] = self.p_in_reg_pool[c_b] & (~kill_r)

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

        # Exact decompiled `MapGenerator.cs` regular periodic waves (6 staggered columns along ONE announced direction,
        # Dispersion=8 for Easy / Dispersion=20 for Hard — ZERO fabricated ±45° multi-flank splitting!):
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

            col_shares = torch.tensor([0.18, 0.18, 0.17, 0.17, 0.15, 0.15], dtype=torch.float32, device=dev).unsqueeze(0).expand(rn, 6)
            disp_rad = torch.where(r_wi <= 4.5, torch.full_like(r_wi, 0.08), torch.full_like(r_wi, 0.18))
            ang_offs = torch.stack(
                [-disp_rad, -disp_rad * 0.55, -disp_rad * 0.18, disp_rad * 0.18, disp_rad * 0.55, disp_rad],
                dim=1,
            )  # [rn, 6]
            dist_offs = torch.tensor([22.0, 30.0, 38.0, 46.0, 54.0, 62.0], dtype=torch.float32, device=dev)

            slots = self._alloc_dyn_slots(rwb, 6)  # [rn, 6]
            c_ang = r_ang.unsqueeze(1) + ang_offs  # [rn, 6]
            spawn_r = r_frd.unsqueeze(1) + dist_offs.unsqueeze(0)
            sx = torch.minimum((r_hxy[:, 0:1] + torch.cos(c_ang) * spawn_r).clamp(min=6.0), (r_gn - 7.0).unsqueeze(1))
            sy = torch.minimum((r_hxy[:, 1:2] + torch.sin(c_ang) * spawn_r).clamp(min=6.0), (r_gn - 7.0).unsqueeze(1))
            s_xy = torch.stack([sx, sy], dim=-1)  # [rn, 6, 2]

            # Exact decompiled `MapGenerator.cs` + `MultiWaveSwarmPatches.cs` wave composition:
            # - W1-W4 (`Swarm Easy`): 100% 45HP Runners/Workers (0% DressedA, 0% Chubby, 0% Harpy, 0% Venom!)
            # - W5-W9 (`Swarm Hard` Vanilla): ~52% Runners + ~35% DressedA + ~13% Chubbies (0% Harpy/Venom!)
            # - Co-op `Balanced` W8-W9 (`r_wi >= 7.5`): excess compresses into Chubby + Venom + Harpy + Mutants!
            c_btk = r_btk.unsqueeze(1) * col_shares  # [rn, 6]
            is_hard_w = (r_wi >= 4.5).unsqueeze(1)   # [rn, 1]
            is_coop_comp = (r_wi >= 7.5).unsqueeze(1) if bool(env.coop_interference) else torch.zeros_like(is_hard_w)
            chub_sh = torch.where(is_coop_comp, 0.20, torch.where(is_hard_w, 0.13, 0.0))
            venom_sh = torch.where(is_coop_comp, 0.08, 0.0)
            harpy_sh = torch.where(is_coop_comp, 0.05, 0.0)
            flood_sh = (1.0 - chub_sh - venom_sh - harpy_sh).clamp(min=0.40)
            dressed_frac = torch.where(is_hard_w, torch.full_like(flood_sh, 0.40), torch.zeros_like(flood_sh))

            counts = torch.zeros((rn, 6, NUM_ZOMBIE_TIERS), dtype=torch.float32, device=dev)
            counts[:, :, 1] = (c_btk * flood_sh * (1.0 - dressed_frac)) / 1.6
            counts[:, :, 2] = (c_btk * flood_sh * dressed_frac) / 1.8
            counts[:, :, 3] = (c_btk * chub_sh) / 6.0
            counts[:, :, 4] = (c_btk * venom_sh) / 3.0
            counts[:, :, 5] = (c_btk * harpy_sh) / 3.0

            rb_exp = rwb.unsqueeze(1).expand_as(slots)
            self.p_xy[rb_exp, slots] = s_xy
            self.p_home_xy[rb_exp, slots] = s_xy
            self.p_counts[rb_exp, slots] = counts
            boss_k_w = torch.zeros((rn, 6), dtype=torch.uint8, device=dev)
            boss_hp_w = torch.zeros((rn, 6), dtype=torch.float32, device=dev)
            if bool(env.coop_interference):
                # Co-op `Balanced` W8-W9 overflow compression spawns 1..2 Mutants on the lead wave column
                add_mut_w = (r_wi >= 7.5) & (r_btk >= 2500.0)
                if add_mut_w.any():
                    n_mut_w = torch.where(r_btk[add_mut_w] >= 4800.0, 2.0, 1.0)
                    boss_k_w[add_mut_w, 0] = BOSS_KIND_MUTANT
                    boss_hp_w[add_mut_w, 0] = n_mut_w * MUTANT_BTK_WEIGHT
            self.p_boss_kind[rb_exp, slots] = boss_k_w
            self.p_boss_hp[rb_exp, slots] = boss_hp_w
            self.p_reg[rb_exp, slots] = -1
            self.p_state[rb_exp, slots] = PSTATE_WAVE_MARCH
            self.p_is_wave[rb_exp, slots] = True
            self.p_in_reg_pool[rb_exp, slots] = False

        # 360-degree Final Swarm (16 staggered wave columns around perimeter + wake ALL surviving wild map zombies!)
        if is_final.any():
            fwb = wb[is_final]
            fn = fwb.numel()
            f_btk = total_btk[is_final]
            f_hxy = home_xy[is_final]
            f_gn = gn[is_final]

            slots16 = self._alloc_dyn_slots(fwb, 16)  # [fn, 16]
            angs = torch.linspace(0.0, 2.0 * math.pi * (15.0 / 16.0), 16, device=dev).unsqueeze(0)  # [1, 16]
            # Staggered multi-wave arrival (`75..128c` -> ~12-18h sustained Final Swarm stream!)
            stagger_r = torch.tensor(
                [75.0, 92.0, 110.0, 128.0, 75.0, 92.0, 110.0, 128.0, 75.0, 92.0, 110.0, 128.0, 75.0, 92.0, 110.0, 128.0],
                dtype=torch.float32,
                device=dev,
            ).unsqueeze(0)
            spawn_r = stagger_r.expand(fn, 16)
            sx = torch.minimum((f_hxy[:, 0:1] + torch.cos(angs) * spawn_r).clamp(min=8.0), (f_gn - 9.0).unsqueeze(1))
            sy = torch.minimum((f_hxy[:, 1:2] + torch.sin(angs) * spawn_r).clamp(min=8.0), (f_gn - 9.0).unsqueeze(1))
            s_xy = torch.stack([sx, sy], dim=-1)

            # Exact decompiled Final Swarm composition: ~86% BTK Runners/Dressed + ~14% BTK Chubby/Venom/Harpy
            c_btk = (f_btk / 16.0).unsqueeze(1).expand(fn, 16)
            counts = torch.zeros((fn, 16, NUM_ZOMBIE_TIERS), dtype=torch.float32, device=dev)
            counts[:, :, 1] = (c_btk * 0.52) / 1.6
            counts[:, :, 2] = (c_btk * 0.34) / 1.8
            counts[:, :, 3] = (c_btk * 0.06) / 6.0
            counts[:, :, 4] = (c_btk * 0.04) / 3.0
            counts[:, :, 5] = (c_btk * 0.04) / 3.0

            fb_exp = fwb.unsqueeze(1).expand_as(slots16)
            self.p_xy[fb_exp, slots16] = s_xy
            self.p_home_xy[fb_exp, slots16] = s_xy
            self.p_counts[fb_exp, slots16] = counts
            f_boss_k = torch.zeros((fn, 16), dtype=torch.uint8, device=dev)
            f_boss_hp = torch.zeros((fn, 16), dtype=torch.float32, device=dev)
            if bool(env.coop_interference):
                # Co-op `Balanced` Final Swarm compression adds Mutants + 1 Giant per player
                f_boss_k[:, 0] = BOSS_KIND_GIANT
                f_boss_hp[:, 0] = GIANT_BTK_WEIGHT
                f_boss_k[:, 4] = BOSS_KIND_MUTANT
                f_boss_hp[:, 4] = 2.0 * MUTANT_BTK_WEIGHT
                f_boss_k[:, 8] = BOSS_KIND_MUTANT
                f_boss_hp[:, 8] = 2.0 * MUTANT_BTK_WEIGHT
            self.p_boss_kind[fb_exp, slots16] = f_boss_k
            self.p_boss_hp[fb_exp, slots16] = f_boss_hp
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

            # Exact vanilla Final Swarm: ALL surviving Doom Villages empty their entire garrison toward CC (0% Harpies)!
            doom_tot_f = env.reg_doom_pool[fwb].sum(dim=1)
            has_df = doom_tot_f > 2.0
            if has_df.any():
                dfb = fwb[has_df]
                d_top_r = env.reg_doom_pool[dfb].argmax(dim=1)
                d_xy_f = env.reg_cent[dfb, d_top_r]
                d_btk_f = (doom_tot_f[has_df] * 1.5 * torch.where(env.has_ally_cc[dfb], 0.50, 1.00)).clamp(max=2400.0)
                env.reg_doom_pool[dfb] = 0.0
                self.spawn_raid_particles(dfb, d_btk_f, d_xy_f, is_wave=True, harpy_share=0.0)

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
        if hasattr(env, "sq_reg"):
            is_clr_noise = (
                (
                    ((env.sq_reg[nb] == peak_r.unsqueeze(1)) & (env.sq_transit_h[nb] <= 0.01)).any(dim=1)
                    | ((env.active_clear_reg[nb] == peak_r) & (env.squad_transit_h[nb] <= 0.01))
                )
                & (~env.reg_controlled[nb, peak_r])
            )  # [n]
        else:
            is_clr_noise = (
                (env.active_clear_reg[nb] == peak_r)
                & (env.squad_transit_h[nb] <= 0.01)
                & (~env.reg_controlled[nb, peak_r])
            )  # [n]
        cc_xy_n = env.reg_cent[nb, env.home_reg[nb]].unsqueeze(1)  # [n, 1, 2]
        d2_cc_p = ((pxy - cc_xy_n) ** 2).sum(dim=-1).clamp(min=25.0)  # [n, 160]

        # 1. Exact threshold-free decompiled `ZXEntity.#=zNLBMDZtSEulr` acoustic wake equation:
        #    - Hearing radius = `WatchRange * 4` (`20..32c` for normal zombies -> `d2 <= 1024`; `48c` for Mutants -> `d2 <= 2304`)
        #    - Probability = `A * (20 * AAF) / (100 * d²)` with ZERO artificial `A >= 50/65/80/240` floor thresholds!
        #      Normal zombie AAF=1.0 -> `A * 20 / (100 * d²)`; Mutant AAF=10.0 -> `A * 200 / (100 * d²)`; Giant AAF=0.0!
        p_roam = ((A * 20.0) / (100.0 * d2)).clamp(0.0, 0.95) * (d2 <= 1024.0).float()
        is_small_roam = can_wake & is_norm & (st_w == PSTATE_ROAM_NEAR)
        p_small_wake = (1.0 - torch.pow(1.0 - p_roam, 1.5)).clamp(0.0, 0.95) * is_small_roam.float()

        # Partial pack peel for sleeping wild clusters (exact threshold-free `p_roam` per individual inside cluster,
        # capped at realistic 3.5s walking fringe <= 12%/h with strict zombie mass conservation!)
        is_big_pack = can_wake & is_norm & (st_w == PSTATE_SLEEP_WILD) & (self.p_counts[nb, :K_WILD].sum(dim=-1) >= 4.0)
        peel_frac = (p_roam * 0.12).clamp(0.0, 0.12) * is_big_pack.float()
        peeled_cnt = self.p_counts[nb, :K_WILD] * peel_frac.unsqueeze(-1)  # [n, 160, 6]
        peeled_btk_per_p = (peeled_cnt * self.btk_w.view(1, 1, 6)).sum(dim=-1)  # [n, 160]
        peeled_tot_btk = peeled_btk_per_p.sum(dim=1)  # [n]
        has_peel = peeled_tot_btk >= 1.5
        if has_peel.any():
            pb_loc = torch.nonzero(has_peel, as_tuple=False).squeeze(-1)
            pb = nb[pb_loc]
            clr_m = is_clr_noise[pb_loc]
            # Strict zombie mass conservation: cap raid-spawn peel (<=140 BTK) and cross-region clearing walking
            # flux (<=60 BTK/h) BEFORE deducting from source wild regions so ZERO zombies vanish into thin air!
            tot_pb = peeled_tot_btk[pb_loc].clamp(min=1e-4)
            cap_btk = torch.where(clr_m, torch.full_like(tot_pb, 60.0), torch.full_like(tot_pb, 140.0))
            cons_scale = (cap_btk / tot_pb).clamp(max=1.0)
            eff_peel_cnt = peeled_cnt[pb_loc] * cons_scale.view(-1, 1, 1)
            eff_peel_btk = peeled_tot_btk[pb_loc] * cons_scale

            self.p_counts[pb, :K_WILD] = (self.p_counts[pb, :K_WILD] - eff_peel_cnt).clamp(min=0.0)
            # Deduct strictly conserved peeled zombies from their source wild regions cleanly
            r_p = self.p_reg[pb, :K_WILD].clamp(0, MAX_REGIONS - 1)
            in_pool_p = self.p_in_reg_pool[pb, :K_WILD].float().unsqueeze(-1)
            reg_sub_p = torch.zeros((pb.numel(), MAX_REGIONS, NUM_ZOMBIE_TIERS), dtype=torch.float32, device=dev)
            reg_sub_p.scatter_add_(1, r_p.unsqueeze(-1).expand(-1, -1, NUM_ZOMBIE_TIERS), eff_peel_cnt * in_pool_p)
            env.reg_zombies[pb] = (env.reg_zombies[pb] - reg_sub_p).clamp(min=0.0)

            # Route peeled zombies: clearing gunfire pulls them into `peak_r` frontline; base noise marches them onto CC!
            if clr_m.any():
                c_pb = pb[clr_m]
                c_pr = peak_r[pb_loc[clr_m]]
                added_z = eff_peel_cnt[clr_m].sum(dim=1)  # [nc, 6]
                env.reg_zombies[c_pb, c_pr] += added_z
            if (~clr_m).any():
                h_loc = pb_loc[~clr_m]
                h_pb = nb[h_loc]
                lead_src = peeled_btk_per_p[h_loc].argmax(dim=1)
                src_xy = self.p_xy[h_pb, lead_src]
                self.spawn_raid_particles(h_pb, eff_peel_btk[~clr_m], src_xy, is_wave=False, harpy_share=0.0)

        # 2. Exact threshold-free Mutant acoustic wake (`WatchRange=12 -> 48c` `d2 <= 2304`, `AAF=10.0 -> A*200/(100*d²)`; deaf Giants strictly 0.0!)
        mut_reach = d2 <= 2304.0
        p_mut_1 = ((A * 200.0) / (100.0 * d2)).clamp(0.0, 0.99) * mut_reach.float()
        p_mut_wake = (1.0 - torch.pow(1.0 - p_mut_1, 1.5)) * (can_wake & is_mut).float()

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
            mut_reach_r = d2_reg <= 2304.0
            pm_r = ((A * 200.0) / (100.0 * d2_reg.clamp(min=16.0))).clamp(0.0, 0.99) * mut_reach_r.float()
            P_mr = 1.0 - torch.pow(1.0 - pm_r, 1.5)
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

        # 3. Doom Village noise spits (`ActAware=5.0 -> A*100/(100*d²)`, 0% Harpies/Venoms — exact `CInfectionNest`!)
        p_nest = ((A * 100.0) / (100.0 * d2_reg.clamp(min=16.0))).clamp(0.0, 0.95) * (d2_reg <= 2025.0).float()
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
                env.reg_zombies[c_sb, c_sr, 1] += 0.65 * c_tot
                env.reg_zombies[c_sb, c_sr, 2] += 0.35 * c_tot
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
        pwr_b = (env.energy_free[b_idx] >= 0.0).float().unsqueeze(1)
        is_fort_any = (
            (env.chk_wall_tier[b_idx] >= 0.5)
            | (((env.chk_single_dps[b_idx] + env.chk_aoe_dps[b_idx]) * pwr_b) >= 1.5)
            | (env.chk_trap_hp[b_idx] >= 200.0)
        )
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
        fr_trap_hp = torch.gather(env.chk_trap_hp[b_idx], 1, fr_chk_idx)
        fr_wt_cnt = torch.gather(env.chk_wt_cnt[b_idx], 1, fr_chk_idx)

        # Open home-region patrol ring: starts at authentic Day 0 `r=14.0` and expands progressively (`home_cleared_r -> 23.0`)
        # as Rangers/Snipers clear slow Walkers outward (instead of gifting a free `r=22.0` zombie-free ring on Day 0!).
        is_fort = (fr_wall_tier >= 0.5) | (((fr_sng_dps + fr_aoe_dps) * pwr_b) >= 1.5) | (fr_trap_hp >= 200.0)
        is_home_open = fr_valid & fr_is_outer & (~is_fort) & (fr_inner_reg == env.home_reg[b_idx].unsqueeze(1))
        vec_c = fr_xy_raw - cc_xy.unsqueeze(1)
        dist_c = torch.norm(vec_c, dim=-1, keepdim=True).clamp(min=1.0)
        cur_clr_r = self.home_cleared_r[b_idx].clamp(14.0, 23.5).view(-1, 1, 1)
        patrol_ring_xy = cc_xy.unsqueeze(1) + (vec_c / dist_c) * torch.minimum(dist_c, cur_clr_r)
        fr_xy = torch.where(is_home_open.unsqueeze(-1), patrol_ring_xy, fr_xy_raw)

        # --- Automatic 1:1 `LiveTacticalMicro` Frontier Sentry Splitting ---
        # Priority-ordered open unwalled/unturreted OUTER chokes get 1 whole patrol unit each (closest first),
        # escalating to 2 units/open-choke only once total army > 16! (Never waste sentries on inner chokes.)
        # Rangers are assigned first, then Soldiers, then Snipers.
        is_open = fr_valid & fr_is_outer & (~is_fort)  # [B, 16]
        # Rank open chokes 0, 1, 2, ... (already sorted closest-to-CC first!)
        open_rank = torch.cumsum(is_open.long(), dim=1) - 1  # [B, 12]
        # v23 Honest Multi-Squad Tradeoff: units committed to active offensive squads (`sq_units`) are genuinely GONE
        # from base perimeter defense (over-committing Day 1 troops leaves open home flanks exposed to real roamers!).
        if hasattr(env, "sq_units"):
            deployed_u = env.sq_units[b_idx].sum(dim=1).clamp(min=0.0)
            arm = (env.army[b_idx] - deployed_u).clamp(min=0.0)
            any_sq_active = (env.sq_reg[b_idx] >= 0).any(dim=1)
        else:
            arm = env.army[b_idx].clamp(min=0.0)
            any_sq_active = env.active_clear_reg[b_idx] >= 0
        tot_arm = arm.sum(dim=1)                             # [B]
        n_open = is_open.float().sum(dim=1)                  # [B]

        # Tier-1 skeleton guard: 1 unit per open choke (up to floor(home_avail_army))
        avail_for_guard = torch.floor(tot_arm).long()        # [B]
        got_1 = is_open & (open_rank < avail_for_guard.unsqueeze(1))
        # Authentic Micro v6_2 surplus reinforcement: as soon as home troops exceed 1/choke (e.g. 1st Barracks +
        # Rangers -> tot_arm = 7..12!), spare home defenders immediately reinforce open chokes with a 2nd guard
        # (reserving up to 2 mobile strike units once tot_arm >= 10), instead of leaving chokes at 1.0 until army >= 16!
        used_1 = got_1.long().sum(dim=1)
        reserve_strike = torch.where(tot_arm >= 10.0, torch.full_like(used_1, 2), torch.zeros_like(used_1))
        # On high-noise DS maps (`noise_mul >= 1.15`), only quiet Rangers fill Tier-2 surplus patrol posts so
        # loud Soldiers stay in quiet CC reserve (matching Micro v6_2 acoustic discipline!).
        avail_tier2 = torch.where(
            env.noise_mul[b_idx] >= 1.15,
            torch.floor(arm[:, 0]).long(),
            avail_for_guard,
        )
        rem_after_1 = (avail_tier2 - used_1 - reserve_strike).clamp(min=0)
        got_2 = is_open & (open_rank < rem_after_1.unsqueeze(1))
        sentry_need_f = got_1.float() + got_2.float()        # [B, 12] in {0, 1, 2}
        sentry_tot = sentry_need_f.sum(dim=1)                # [B]

        self.last_open_frontiers[b_idx] = n_open
        self.last_guarded_frontiers[b_idx] = got_1.float().sum(dim=1)
        self.last_sentry_total[b_idx] = sentry_tot
        self.last_open_width[b_idx] = (fr_width * is_open.float()).sum(dim=1)

        # Draw sentry units from home-available Rangers -> Soldiers -> Snipers -> Heavy (preferring fastest quiet scouts!)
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

        # Add home-reserve strike squad to garrisoned frontier post (if not in transit)
        squad_away = (env.squad_transit_h[b_idx] > 0.5) if hasattr(env, "sq_units") else ((env.active_clear_reg[b_idx] >= 0) | (env.squad_transit_h[b_idx] > 0.5))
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
            fr_trap_hp,
            fr_wt_cnt,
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
            fr_trap_hp,
            fr_wt_cnt,
            post_army,
            post_eff_mul,
            post_is_patrol,
            free_strike,
            gar_strike,
            is_gar_f,
            cc_xy,
        ) = self._extract_frontier_posts_and_sentries(env, b_idx)

        # Exact Vanilla brownout (`DisableWithoutEnergy: true` on Ballista, ShockingTower, AND Executor -> 0.0 DPS!)
        pwr_ok = torch.where(env.energy_free[b_idx] >= 0.0, 1.0, 0.0)  # [Ba]
        acid_mul = torch.where(env.coop_tech[b_idx] >= 4, 0.60, 1.00)   # [Ba]
        has_shock_supp = (env.coop_tech[b_idx] >= 2) & (env.energy_free[b_idx] >= 0.0)
        has_spire_boss = has_shock_supp & env.telescope_done[b_idx]
        gn_b = self.env_grid_n[b_idx].unsqueeze(1)  # [Ba, 1]
        v_sq_s = env._army_run_speed_per_sec(b_idx)  # [Ba]
        v_sq_h = env._army_speed_cells_per_hour(b_idx)  # [Ba]
        h_reg = env.home_reg[b_idx]
        home_houses = env.reg_houses[b_idx, h_reg]
        tot_pcov = env.reg_power_cov[b_idx].sum(dim=1)  # 0.45=CC only, ~1.0=compact home, >=1.8=multi-region Tesla sprawl
        # Dynamic outer building/housing perimeter grows naturally with BOTH tents AND outward Tesla grid sprawl!
        house_ring_r = (
            8.5
            + torch.sqrt(home_houses.clamp(min=0.0)) * 1.45
            + (tot_pcov - 0.90).clamp(0.0, 2.5) * 2.2
        ).clamp(8.5, 25.0)  # [Ba]

        # Decay rolling colony breach/damage alert & pre-breach tactical pressures each 1h
        self.recent_breach_alert[b_idx] = (self.recent_breach_alert[b_idx] * 0.75).clamp(0.0, 1.0)
        self.perimeter_intruder_near[b_idx] = False
        self.frontline_pressure[b_idx] = (self.frontline_pressure[b_idx] * 0.68).clamp(0.0, 1.0)
        self.attrition_pressure[b_idx] = (self.attrition_pressure[b_idx] * 0.75).clamp(0.0, 1.0)
        self.choke_pressure[b_idx] = (self.choke_pressure[b_idx] * 0.68).clamp(0.0, 1.0)
        prev_u_lost_step = env.units_lost[b_idx].clone()

        # Pure-physics active clearing only (v39): ZERO free passive hourly `home_cleared_r` expansion!
        # `home_cleared_r` ONLY grows when the agent explicitly issues `ACT_SCOUT_FRONTIER(home_reg)` or `ACT_CLEAR_REGION`;
        # wake any idle near-perimeter roamers (`0..K_INDIV_ROAM`) overtaken by an actively pushed perimeter!
        cur_clr_r_h = self.home_cleared_r[b_idx]
        ind_roam = (self.p_state[b_idx, :K_INDIV_ROAM] == PSTATE_ROAM_NEAR) & (env.hour[b_idx] >= 16).unsqueeze(1)
        if ind_roam.any():
            d_ind = torch.norm(self.p_xy[b_idx, :K_INDIV_ROAM] - cc_xy.unsqueeze(1), dim=-1)
            overtaken = ind_roam & (d_ind <= cur_clr_r_h.unsqueeze(1))
            if overtaken.any():
                ov_full = torch.zeros((Ba, K_TOTAL), dtype=torch.bool, device=dev)
                ov_full[:, :K_INDIV_ROAM] = overtaken
                self._detract_from_region_pool(env, b_idx, ov_full)
                self.p_state[b_idx, :K_INDIV_ROAM] = torch.where(
                    overtaken,
                    torch.full_like(self.p_state[b_idx, :K_INDIV_ROAM], PSTATE_ALERT_MARCH),
                    self.p_state[b_idx, :K_INDIV_ROAM],
                )

        # Exact Vanilla unannounced 4-edge `ZXLevelEvent` raids (`Generators = "N & S & E & W"`, `ShowCountdown = false`):
        # Scattered along 70% of each border (3 independent scattered micro-particles per edge = 12 total, NEVER 1 clumped blob!),
        # scaled by exact `CoopBalanceManager.cs` `roam_event_mul` (`1.0x` 1P, `0.68x` 2P MF, `0.58x` 3P MF)!
        if env.strictness > 0.05:
            f_dur_b = (env.max_hours[b_idx].float() / 2400.0).clamp(0.4, 2.0)
            low_pop_b = env.base_pop_factor[b_idx] < 0.85
            max_roam_reps = torch.where(low_pop_b, torch.full_like(self.roam_weak_reps[b_idx], 5), torch.full_like(self.roam_weak_reps[b_idx], 10))
            # 3 scattered angles per each of the 4 borders (N/S/E/W) = 12 micro-particles spanning 70% of each edge
            edge_base_angs12 = torch.tensor(
                [-0.50, 0.0, 0.50, 0.5 * math.pi - 0.50, 0.5 * math.pi, 0.5 * math.pi + 0.50,
                 math.pi - 0.50, math.pi, math.pi + 0.50, 1.5 * math.pi - 0.50, 1.5 * math.pi, 1.5 * math.pi + 0.50],
                dtype=torch.float32,
                device=dev,
            )

            rep_step_w_all = torch.ceil(torch.where(low_pop_b, torch.full_like(f_dur_b, 120.0), torch.full_like(f_dur_b, 48.0)) * f_dur_b).long().clamp(min=12)
            skip_w = (env.hour[b_idx] > (self.roam_weak_next_h[b_idx] + 12)) & (self.roam_weak_reps[b_idx] < max_roam_reps)
            if skip_w.any():
                swb = b_idx[skip_w]
                jump_w = ((env.hour[swb] - self.roam_weak_next_h[swb]) // rep_step_w_all[skip_w]).clamp(min=1)
                self.roam_weak_reps[swb] = torch.minimum(self.roam_weak_reps[swb] + jump_w, max_roam_reps[skip_w])
                self.roam_weak_next_h[swb] = env.hour[swb] + rep_step_w_all[skip_w]

            due_rw = (env.hour[b_idx] >= self.roam_weak_next_h[b_idx]) & (self.roam_weak_reps[b_idx] < max_roam_reps)
            if due_rw.any():
                rwb = b_idx[due_rw]
                rn = rwb.numel()
                rep_w = self.roam_weak_reps[rwb].float()
                slots12 = self._alloc_dyn_slots(rwb, 12)
                ang12 = edge_base_angs12.unsqueeze(0) + (torch.rand((rn, 12), generator=self.gen, device=dev) - 0.5) * 0.25
                r_gn = self.env_grid_n[rwb].unsqueeze(1)
                rad12 = torch.minimum(r_gn * 0.44, torch.full_like(r_gn, 112.0))
                r_hxy = env.reg_cent[rwb, env.home_reg[rwb]]
                sx12 = torch.minimum((r_hxy[:, 0:1] + torch.cos(ang12) * rad12).clamp(min=6.0), r_gn - 7.0)
                sy12 = torch.minimum((r_hxy[:, 1:2] + torch.sin(ang12) * rad12).clamp(min=6.0), r_gn - 7.0)
                roam_pop_w = env.pop_scale[rwb] * env.roam_event_mul[rwb]
                base_w_edge = torch.round(4.5 * roam_pop_w).clamp(min=2.0)
                cnt_w_part = (base_w_edge * (1.0 + 0.10 * rep_w).clamp(max=21.0) * env.strictness) / 3.0
                cnt12 = torch.zeros((rn, 12, NUM_ZOMBIE_TIERS), dtype=torch.float32, device=dev)
                cnt12[:, :, 0] = cnt_w_part.unsqueeze(1)
                rb_e = rwb.unsqueeze(1).expand_as(slots12)
                self.p_xy[rb_e, slots12] = torch.stack([sx12, sy12], dim=-1)
                self.p_home_xy[rb_e, slots12] = self.p_xy[rb_e, slots12]
                self.p_counts[rb_e, slots12] = cnt12
                self.p_boss_kind[rb_e, slots12] = 0
                self.p_boss_hp[rb_e, slots12] = 0.0
                self.p_reg[rb_e, slots12] = -1
                self.p_state[rb_e, slots12] = PSTATE_ALERT_MARCH
                self.p_is_wave[rb_e, slots12] = False
                self.p_in_reg_pool[rb_e, slots12] = False
                self.roam_weak_next_h[rwb] = env.hour[rwb] + rep_step_w_all[due_rw]
                self.roam_weak_reps[rwb] += 1

            rep_step_m_all = torch.ceil(torch.where(low_pop_b, torch.full_like(f_dur_b, 240.0), torch.full_like(f_dur_b, 144.0)) * f_dur_b).long().clamp(min=24)
            skip_m = (env.hour[b_idx] > (self.roam_med_next_h[b_idx] + 12)) & (self.roam_med_reps[b_idx] < max_roam_reps)
            if skip_m.any():
                smb = b_idx[skip_m]
                jump_m = ((env.hour[smb] - self.roam_med_next_h[smb]) // rep_step_m_all[skip_m]).clamp(min=1)
                self.roam_med_reps[smb] = torch.minimum(self.roam_med_reps[smb] + jump_m, max_roam_reps[skip_m])
                self.roam_med_next_h[smb] = env.hour[smb] + rep_step_m_all[skip_m]

            due_rm = (env.hour[b_idx] >= self.roam_med_next_h[b_idx]) & (self.roam_med_reps[b_idx] < max_roam_reps)
            if due_rm.any():
                rmb = b_idx[due_rm]
                rn = rmb.numel()
                rep_m = self.roam_med_reps[rmb].float()
                slots12 = self._alloc_dyn_slots(rmb, 12)
                ang12 = edge_base_angs12.unsqueeze(0) + (torch.rand((rn, 12), generator=self.gen, device=dev) - 0.5) * 0.25
                r_gn = self.env_grid_n[rmb].unsqueeze(1)
                rad12 = torch.minimum(r_gn * 0.44, torch.full_like(r_gn, 112.0))
                r_hxy = env.reg_cent[rmb, env.home_reg[rmb]]
                sx12 = torch.minimum((r_hxy[:, 0:1] + torch.cos(ang12) * rad12).clamp(min=6.0), r_gn - 7.0)
                sy12 = torch.minimum((r_hxy[:, 1:2] + torch.sin(ang12) * rad12).clamp(min=6.0), r_gn - 7.0)
                roam_pop_m = env.pop_scale[rmb] * env.roam_event_mul[rmb]
                base_m_edge = torch.round(7.5 * roam_pop_m).clamp(min=3.0)
                cnt_m_part = (base_m_edge * (1.0 + 0.50 * rep_m).clamp(max=21.0) * env.strictness) / 3.0
                cnt12 = torch.zeros((rn, 12, NUM_ZOMBIE_TIERS), dtype=torch.float32, device=dev)
                cnt12[:, :, 1] = (cnt_m_part * 0.80).unsqueeze(1)
                cnt12[:, :, 2] = (cnt_m_part * 0.20).unsqueeze(1)
                rb_e = rmb.unsqueeze(1).expand_as(slots12)
                self.p_xy[rb_e, slots12] = torch.stack([sx12, sy12], dim=-1)
                self.p_home_xy[rb_e, slots12] = self.p_xy[rb_e, slots12]
                self.p_counts[rb_e, slots12] = cnt12
                self.p_boss_kind[rb_e, slots12] = 0
                self.p_boss_hp[rb_e, slots12] = 0.0
                self.p_reg[rb_e, slots12] = -1
                self.p_state[rb_e, slots12] = PSTATE_ALERT_MARCH
                self.p_is_wave[rb_e, slots12] = False
                self.p_in_reg_pool[rb_e, slots12] = False
                self.roam_med_next_h[rmb] = env.hour[rmb] + rep_step_m_all[due_rm]
                self.roam_med_reps[rmb] += 1

        # Precompute per-frontier-post external region threat factor `[Ba, K_FR]` so directional over-extension
        # toward high-density Runner/Chubby/Doom/Mutant flanks incurs proportional leak risk & pre-breach pressure!
        u_fr_e = torch.gather(env.chk_edges[b_idx, :, 0].clamp(0, MAX_REGIONS - 1), 1, fr_chk_idx)
        v_fr_e = torch.gather(env.chk_edges[b_idx, :, 1].clamp(0, MAX_REGIONS - 1), 1, fr_chk_idx)
        fr_ext_reg = torch.where(u_fr_e == fr_inner_reg, v_fr_e, u_fr_e).clamp(0, MAX_REGIONS - 1)
        z_btk_reg_all = (
            torch.matmul(env.reg_zombies[b_idx], self.btk_w)
            + env.reg_doom_pool[b_idx] * 1.5
            + env.reg_mutants[b_idx] * MUTANT_BTK_WEIGHT
            + env.reg_giants[b_idx] * GIANT_BTK_WEIGHT
        )
        fr_ext_btk = torch.gather(z_btk_reg_all, 1, fr_ext_reg) * fr_valid.float()  # [Ba, K_FR]
        fr_ext_thr_mul = (0.65 + 0.55 * (torch.log1p(fr_ext_btk) / 5.0)).clamp(0.55, 1.85)  # [Ba, K_FR]

        # Precompute Veteran-interpolated per-env unit DPS constants `[Ba, 4]` & noise `[Ba, 4]`!
        u_flood, u_elite, u_noise_v = env.effective_unit_combat_specs(b_idx)  # [Ba, 4] each
        dt_h = 1.0 / float(N_SUBSTEPS_PER_HOUR)  # 0.5h

        for _sub in range(N_SUBSTEPS_PER_HOUR):
            st = self.p_state[b_idx]           # [Ba, 224]
            alive_m = st != PSTATE_DEAD
            if not alive_m.any():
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
            # v21 asymmetric directional housing sprawl: when a colony grows >= 8 tents, its primary
            # housing-block direction extends outward (+24%, up to 22.5c) while bare flanks stay tighter (-12%).
            p_ang = torch.atan2(p_vec_cc[:, :, 1], p_vec_cc[:, :, 0])
            sprawl_align = torch.cos(p_ang - self.home_housing_ang[b_idx].unsqueeze(1)).clamp(0.0, 1.0)
            has_sprawl = (home_houses >= 8.0).float().unsqueeze(1)
            dir_hr_mul = 1.0 + has_sprawl * (0.24 * (sprawl_align * sprawl_align) - 0.12 * (1.0 - sprawl_align))
            eff_house_r = (house_ring_r.unsqueeze(1) * dir_hr_mul).clamp(8.5, 22.5)  # [Ba, 224]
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

            # Gather nearest frontier post properties per particle (gate real walls on `tier >= 0.5`, turrets on `pwr_ok`!)
            pwr_u_s = pwr_ok.unsqueeze(1)
            eff_fr_sng = fr_sng_dps * pwr_u_s
            eff_fr_aoe = fr_aoe_dps * pwr_u_s
            fr_real_wall_up = (fr_wall_tier >= 0.5) & (fr_wall_hp > 0.0)
            bf_wall_hp = torch.gather(fr_wall_hp, 1, best_f)
            bf_wall_tier = torch.gather(fr_wall_tier, 1, best_f)
            bf_width = torch.gather(fr_width, 1, best_f)
            bf_patrol = torch.gather(post_is_patrol, 1, best_f)
            bf_valid = torch.gather(fr_valid, 1, best_f)
            bf_has_def = torch.gather(
                fr_real_wall_up | ((eff_fr_sng + eff_fr_aoe) >= 0.5) | (fr_trap_hp >= 100.0) | (post_army.sum(dim=-1) >= 0.25),
                1,
                best_f,
            )

            # 2b. Pure Vanilla WatchRange Proximity Wake for `PSTATE_SLEEP_WILD` packs!
            # Real Tent-block radius (~0.75 * eff_house_r) + vanilla WatchRange (2.5 * vis_m_s):
            # normal Day 1-4 inner Tents inside cleared CC core stay quiet, while over-sprawling Tents/Teslas
            # into uncleared r=16..21c packs without clearing first wakes them cleanly via WatchRange!
            is_sleep = st == PSTATE_SLEEP_WILD
            if is_sleep.any():
                vis_m_s = env.vis_mul[b_idx].unsqueeze(1)
                sleep_wake = is_sleep & (d_cc <= (eff_house_r * 0.75 + 3.0 * vis_m_s))
                if sleep_wake.any():
                    self._detract_from_region_pool(env, b_idx, sleep_wake)
                    st = torch.where(sleep_wake, torch.full_like(st, PSTATE_ALERT_MARCH), st)

            active_m = st >= PSTATE_ROAM_NEAR
            if not active_m.any():
                self.p_state[b_idx] = st
                break

            # 3. Near-field Idle Wild Wander (`BHZombie` symmetric 0..1 cell fidget with ZERO artificial CC pull!)
            is_roam = st == PSTATE_ROAM_NEAR
            if is_roam.any():
                # Exact vanilla `BHZombie.Root`: 9.375% idle walk of 0..1 cells at WalkSpeed (0.13..0.30 c/s),
                # symmetric around home position (never biased toward CC; wakes strictly via WatchRange or gunfire noise!).
                j_ang = torch.rand((Ba, K_TOTAL), generator=self.gen, device=dev) * (2.0 * math.pi)
                j_vec = torch.stack([torch.cos(j_ang), torch.sin(j_ang)], dim=-1)
                to_home = self.p_home_xy[b_idx] - pxy
                d_home = torch.norm(to_home, dim=-1, keepdim=True).clamp(min=1e-4)
                tether = torch.where(d_home > 4.0, (to_home / d_home) * 0.40, torch.zeros_like(to_home))
                roam_step = j_vec * 0.65 + tether
                new_rxy = pxy + roam_step
                pxy = torch.where(is_roam.unsqueeze(-1), new_rxy, pxy)

                # Aggro onto colony if roamer spots a frontier defense post/wall line or outer tents (scaled by DS `WatchRange*1.1`)!
                vis_m = env.vis_mul[b_idx].unsqueeze(1)
                at_sector_line = bf_valid & bf_has_def & (bf_cos >= 0.35) & (d_cc <= (bf_r_cc + 11.0 * vis_m))
                aggro_hit = is_roam & (
                    (bf_valid & bf_has_def & (min_d_fr <= 14.5 * vis_m))
                    | at_sector_line
                    | (d_cc <= (eff_house_r + 11.5 * vis_m))
                )
                if aggro_hit.any():
                    self._detract_from_region_pool(env, b_idx, aggro_hit)
                    st = torch.where(aggro_hit, torch.full_like(st, PSTATE_ALERT_MARCH), st)

            # 4. Compute effective particle speed (`cells / dt_h`) & advance `ALERT_MARCH / WAVE_MARCH`
            is_march = st >= PSTATE_ALERT_MARCH
            cnt_sum = pcnt.sum(dim=-1).clamp(min=1e-5)
            norm_spd = ((pcnt * self.tier_speed_1h.view(1, 1, 6)).sum(dim=-1) / cnt_sum) * dt_h
            # Wave columns run at >= 6.125 cells/h (exact vanilla 1.75 c/s runner sprint speed * 3.5s/h)
            norm_spd = torch.where(st == PSTATE_WAVE_MARCH, norm_spd.clamp(min=6.125 * dt_h), norm_spd)
            p_spd = torch.where(
                pboss_k == BOSS_KIND_MUTANT,
                torch.full_like(norm_spd, MUTANT_SPEED_1H * dt_h),
                torch.where(pboss_k == BOSS_KIND_GIANT, torch.full_like(norm_spd, GIANT_SPEED_1H * dt_h), norm_spd),
            ) * env.unit_speed_mul[b_idx].unsqueeze(1)  # Exact vanilla AL `Unit.RunSpeed * 0.80` applies to Zombies too!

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

            # Base sightline detection (`eff_house_r + 10c`, 1:1 with real Tent/CC/Ranger vision for `home_sos` scramble!)
            near_vis_intruder = (is_march & (d_cc <= (eff_house_r + 10.0))).any(dim=1)
            self.perimeter_intruder_near[b_idx] = self.perimeter_intruder_near[b_idx] | near_vis_intruder

            # 5. Frontier Post Firing Range (Seals Entire Guarded/Fortified Sector Line!)
            has_free_strike = free_strike.sum(dim=1) >= 0.5
            post_has_fort = fr_real_wall_up | ((eff_fr_sng + eff_fr_aoe) >= 1.5) | (fr_trap_hp >= 100.0)
            post_has_troops = post_army.sum(dim=-1) >= 0.25
            post_can_fight = fr_valid & (post_is_patrol | post_has_fort | post_has_troops | has_free_strike.unsqueeze(1))
            bf_can_fight = torch.gather(post_can_fight, 1, best_f)
            bf_has_fort = torch.gather(post_has_fort, 1, best_f)
            bf_post_u = torch.gather(post_army.sum(dim=-1), 1, best_f)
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
            # Authentic TAB open-perimeter patrol-gap physics (active from Day 1, calibrated to `Micro v3_3` sweep!):
            # - 2..3 narrow open chokes with 4R+1S (`overload == 0`, `w < 8`) -> ~0% slip (Micro v3_3 holds 99%+ cleanly!).
            # - Wide unwalled/unturreted chokes (`w >= 8`) OR many open flanks overloading sparse mobile sentries
            #   (`n_open / army > 0.70`, e.g. BR16's 5 open approaches or 900% dispersed 4-edge Roaming Weak/Medium!)
            #   allow dispersed zombies to slip past the patrol arc into outer tents.
            # - Deploying 1 standalone Ballista (`sng+aoe >= 1.5`) or Wall eliminates this slip-through completely!
            open_patrol_only = (~pis_wave) & (~bf_has_fort) & (~blocked_by_wall) & (bf_post_u < 2.5)
            flank_overload = (
                (self.last_open_frontiers[b_idx] / env.army[b_idx].sum(dim=1).clamp(min=1.0)) - 0.70
            ).clamp(0.0, 1.5).unsqueeze(1)
            width_slip = ((bf_width - 7.0) / 28.0).clamp(0.0, 0.22)
            overload_slip = 0.06 * flank_overload * env.pop_scale[b_idx].unsqueeze(1)
            # v25.3 directional over-extension physics (zero hard-coded build caps; pure perimeter-vs-threat reality):
            # Stretching unfortified Tents (`>=10`) or Teslas (`tot_pcov > 0.92`) outward toward high-threat outer
            # regions WITHOUT Ballista/Walls (`bf_has_fort`) or sufficient local guards (`bf_post_u < 2.5`) exposes
            # a wider target arc and leaks proportionally — dropping immediately to `0.0` once fortified or reinforced!
            bf_ext_mul = torch.gather(fr_ext_thr_mul, 1, best_f)
            guard_gap = (1.0 - (bf_post_u / 2.0)).clamp(0.0, 1.0)
            sprawl_slip = (
                0.068
                * bf_ext_mul
                * (sprawl_align >= 0.45).float()
                * sprawl_align
                * ((home_houses - 10.0) / 16.0).clamp(0.0, 1.25).unsqueeze(1)
                * guard_gap
            )
            tot_arm_b = env.army[b_idx].sum(dim=1).clamp(min=1.0)
            power_sprawl_slip = (
                0.072
                * bf_ext_mul
                * ((tot_pcov - 0.95).clamp(min=0.0) * (5.0 / tot_arm_b)).clamp(0.0, 1.6).unsqueeze(1)
                * guard_gap
            )
            # Authentic TAB open-perimeter patrol-gap physics (calibrated to `v8_19c` live parity — 11.25d zero breach
            # on 900% VO19 / 800% DS22 / 800% BR17 with 0 Ballistas against slow 0.40 c/s Day 1-14 Walkers!):
            # - Slow Walkers (`0.40 c/s`, 10x slower than 4.0 c/s Rangers): intercepted cleanly (~0.05x residual slip)
            #   whenever a patrolling sentry covers the choke (`bf_post_u >= 0.50`); abandoned flanks (`< 0.50`) still leak!
            # - Fast Runners/Specials (`1.75-5.0 c/s`, Day 15+ `Roaming Medium` / alerted outer Runners / Harpies):
            #   full open-perimeter slip-through applies on wide/overloaded flanks until fortified with Ballistas/Walls
            #   or >=2.5 local defenders — matching vanilla 800%/900% Doc 11 (<=1 Ballista pre-D10, anti-runner D15+)!
            is_fast_z = (pcnt[:, :, 1:].sum(dim=-1) > 0.05) | (pboss_hp > 0.1)
            slow_guarded_mul = torch.where((~is_fast_z) & (bf_post_u >= 0.50), 0.05, 1.0)
            p_slip = (
                (width_slip + overload_slip + sprawl_slip + power_sprawl_slip).clamp(0.0, 0.38)
                * (1.0 - (bf_post_u / 2.8).clamp(0.0, 0.85))
                * slow_guarded_mul
                * env.strictness
                * open_patrol_only.float()
            )
            # Optional Plan-A Empirical Micro v10c Combat & Scramble Surrogate (`0.44 ms / B=256`):
            # Replaces hand-coded `p_slip` + triage-wall + outer-sea wake heuristics on non-wave encounters
            # (`e_tot in (0.5, 55.0]` without major wave siege) with frozen `Micro v10c` empirical predictions!
            surr_active_mask = torch.zeros((Ba,), dtype=torch.bool, device=dev)
            if self.micro_surrogate is not None and env.strictness > 0.05:
                # Only count zombies ACTUALLY engaged at our frontier firing band (NOT distant roamers 16c outside!)
                nw_near_m = (is_march | (is_roam & bf_patrol)) & (~pis_wave) & in_sector_fire_band
                w_near_btk = torch.where(
                    is_march & pis_wave & (d_cc <= (eff_house_r + 22.0)),
                    pcnt.sum(dim=-1),
                    torch.zeros_like(d_cc),
                ).sum(dim=1)
                nw_cnt_vec = (pcnt * nw_near_m.unsqueeze(-1).float()).sum(dim=1)  # [Ba, 6]
                nw_tot = nw_cnt_vec.sum(dim=1)
                surr_active_mask = (nw_tot > 0.5) & (nw_tot <= 55.0) & (w_near_btk < 15.0)
                if surr_active_mask.any():
                    s_loc = torch.nonzero(surr_active_mask, as_tuple=False).squeeze(-1)
                    s_b = b_idx[s_loc]
                    # Home defending units (`post_army + free_strike + gar_strike`) vs nearest away scrambling squad
                    home_u = (
                        post_army[s_loc].sum(dim=1)
                        + free_strike[s_loc]
                        + gar_strike[s_loc]
                    ).clamp(min=0.0)  # [Ks, 4]
                    sq_away_m = (env.sq_reg[s_b] >= 0) & (env.sq_units[s_b].sum(dim=-1) >= 0.25)
                    has_away_sq = sq_away_m.any(dim=1)
                    is_scramble = (home_u.sum(dim=1) < 1.5) & has_away_sq
                    eff_u_s = torch.where(
                        is_scramble.unsqueeze(-1),
                        (home_u + env.sq_units[s_b].sum(dim=1)).clamp(min=0.0),
                        home_u,
                    )
                    sq_r_s = env.sq_reg[s_b].clamp(0, MAX_REGIONS - 1)
                    sq_d_s = torch.gather(env.reg_dist_self[s_b], 1, sq_r_s)
                    sq_d_min = torch.where(sq_away_m, sq_d_s, torch.full_like(sq_d_s, 999.0)).min(dim=1).values
                    d_away_s = torch.where(is_scramble, sq_d_min.clamp(10.0, 38.0), torch.zeros_like(sq_d_min))
                    reg_id_s = torch.where(is_scramble, torch.ones_like(d_away_s), torch.zeros_like(d_away_s))

                    sl_m = (st[s_loc] == PSTATE_SLEEP_WILD) & (d_cc[s_loc] <= 24.0)
                    sl_pack_z = pcnt[s_loc].sum(dim=-1)  # [Ks, K_TOTAL]
                    sl_z_unclamped = (sl_pack_z * sl_m.float()).sum(dim=1)  # True unclamped sleeping zombie headcount!
                    sl_cnt = sl_z_unclamped.clamp(0.0, 24.0)
                    sl_r_min = torch.where(sl_m, d_cc[s_loc], torch.full_like(d_cc[s_loc], 24.0)).min(dim=1).values.clamp(12.5, 24.0)

                    # Distinct attacked flanks (count frontier posts with approaching non-wave zombies)
                    fl_hit = torch.zeros((s_loc.numel(), K_FR), dtype=torch.float32, device=dev)
                    fl_hit.scatter_add_(1, best_f[s_loc], nw_near_m[s_loc].float())
                    n_fl_s = (fl_hit >= 0.5).float().sum(dim=1).clamp(1.0, 4.0)

                    has_bal_s = (eff_fr_sng[s_loc] >= 2.0).any(dim=1).float()
                    has_trp_s = (fr_trap_hp[s_loc] >= 100.0).any(dim=1).float()
                    has_wal_s = fr_real_wall_up[s_loc].any(dim=1).float()
                    has_wood_s = (env.stock[s_b, 1] >= 2.0).float()

                    x_surr = torch.stack([
                        eff_u_s[:, 0].clamp(0.0, 12.0) / 12.0,
                        eff_u_s[:, 1].clamp(0.0, 12.0) / 12.0,
                        eff_u_s[:, 2].clamp(0.0, 12.0) / 12.0,
                        eff_u_s[:, 3].clamp(0.0, 12.0) / 12.0,
                        nw_cnt_vec[s_loc, 0].clamp(0.0, 32.0) / 32.0,
                        (nw_cnt_vec[s_loc, 1] + nw_cnt_vec[s_loc, 2]).clamp(0.0, 32.0) / 32.0,
                        nw_cnt_vec[s_loc, 3].clamp(0.0, 8.0) / 8.0,
                        nw_cnt_vec[s_loc, 5].clamp(0.0, 8.0) / 8.0,
                        nw_cnt_vec[s_loc, 4].clamp(0.0, 8.0) / 8.0,
                        sl_cnt / 24.0,
                        sl_r_min / 24.0,
                        home_houses[s_loc].clamp(1.0, 12.0) / 12.0,
                        eff_house_r[s_loc].mean(dim=1).clamp(7.0, 16.0) / 16.0,
                        has_bal_s,
                        has_trp_s,
                        has_wal_s,
                        env.noise_mul[s_b].clamp(0.5, 1.5),
                        n_fl_s / 4.0,
                        d_away_s / 38.0,
                        reg_id_s / 2.0,
                        has_wood_s,
                    ], dim=-1)  # [Ks, 21]
                    spred = self.micro_surrogate.predict_encounter(x_surr)
                    # Exact Poisson thinning across BOTH substeps (`dt_h / 4.0`) AND active open-patrol particles (`n_nw_open`):
                    # Guarantees total colony 4h breach probability across all `n_nw_open` particles equals `spred["p_breach"]`
                    # (never inflated `1 - (1 - p)^M` by multi-particle count!), applied strictly to engaged `nw_near_m` particles!
                    nw_open_s = nw_near_m[s_loc] & open_patrol_only[s_loc]
                    n_nw_open = nw_open_s.float().sum(dim=1).clamp(min=1.0)
                    p_br_sub = 1.0 - torch.pow(
                        (1.0 - spred["p_breach"]).clamp(min=0.005, max=1.0),
                        dt_h / (4.0 * n_nw_open),
                    )
                    p_slip_surr = (p_br_sub.unsqueeze(1) * env.strictness).clamp(0.0, 0.50)
                    p_slip[s_loc] = torch.where(nw_open_s, p_slip_surr, p_slip[s_loc])

                    # Real Wood economy coupling: deduct actual Wood (2W/wall) when Micro v10c drops Triage Walls!
                    tw_step = spred["triage_walls"] * (dt_h / 4.0) * has_wood_s
                    tw_active = tw_step > 0.05
                    if tw_active.any():
                        tb = s_b[tw_active]
                        w_cost = torch.minimum(env.stock[tb, 1].clamp(min=0.0), tw_step[tw_active] * 2.0)
                        env.stock[tb, 1] = (env.stock[tb, 1] - w_cost).clamp(min=0.0)
                        self.last_surr_triage_walls[tb] += tw_step[tw_active]

                    # Calibrated outer sleeping sea woken by loud gunfire (`Soldiers/Snipers/Thanatos` only):
                    # Dividing by TRUE unclamped `sl_z_unclamped` guarantees `E[woken zombies / 4h] == spred["woken_sea"]`
                    # (eliminating the `sl_cnt.clamp(0,24)` 20-30x whole-pack double-wakeup avalanche!).
                    has_loud_guns = ((eff_u_s[:, 1] + eff_u_s[:, 2] + eff_u_s[:, 3]) >= 0.5).float()
                    ws_rate = (
                        has_loud_guns
                        * (spred["woken_sea"] / sl_z_unclamped.clamp(min=1.0))
                        * (dt_h / 4.0)
                    ).clamp(0.0, 0.08)
                    wake_sea = sl_m & (torch.rand(sl_m.shape, generator=self.gen, device=dev) < ws_rate.unsqueeze(1))
                    if wake_sea.any():
                        wake_full = torch.zeros((Ba, K_TOTAL), dtype=torch.bool, device=dev)
                        wake_full[s_loc] = wake_sea
                        self._detract_from_region_pool(env, b_idx, wake_full)
                        st = torch.where(wake_full, torch.full_like(st, PSTATE_ALERT_MARCH), st)

            patrol_slipped = open_patrol_only & (torch.rand(p_slip.shape, generator=self.gen, device=dev) < p_slip)
            engaged_fr = (is_march | (is_roam & bf_patrol)) & in_sector_fire_band & (~patrol_slipped)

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

            # Total defending army at each frontier post for this 0.5h sub-step.
            # Quiet-fire reserve discipline (1:1 with Micro v4 S5/S9): when a quiet Ranger sentry already covers
            # an open flank against light non-wave roamers, idle loud Soldiers in `free_strike` hold fire (`0.15x`)
            # on high-noise/early-game maps instead of running out from CC to blast loud bullets!
            quiet_covered_light = (
                (post_army[:, :, 0] >= 0.8)
                & (f_wave_flag < 0.5)
                & (f_tot_threat <= 8.0)
                & ((env.noise_mul[b_idx] >= 1.15) | (env.hour[b_idx] < 240)).unsqueeze(1)
            )
            fs_exp = free_strike.unsqueeze(1).expand(-1, K_FR, -1).clone()
            fs_exp[:, :, 1] = torch.where(quiet_covered_light, fs_exp[:, :, 1] * 0.15, fs_exp[:, :, 1])
            eff_post_arm = (
                post_army * post_eff_mul.unsqueeze(-1)
                + rally_oh.unsqueeze(-1) * fs_exp
            )  # [Ba, 12, 4]
            # Exact vanilla `CUnitsHolder.#=zv3e0YjU=` WatchTowerWood: grants `+2` range & melee immunity
            # (`0% DPS` bonus — removed fabricated `+25% DPS`!)
            wt_melee_shield = torch.ones_like(fr_wt_cnt)
            if (fr_wt_cnt >= 0.5).any():
                tot_u_post = eff_post_arm.sum(dim=-1).clamp(min=1e-4)
                wt_manned_frac = ((fr_wt_cnt * 4.0) / tot_u_post).clamp(0.0, 1.0)
                wt_melee_shield = torch.where(
                    (fr_wt_cnt >= 0.5) & (tot_u_post >= 0.20),
                    (1.0 - 0.85 * wt_manned_frac).clamp(min=0.15),
                    torch.ones_like(fr_wt_cnt),
                )

            # Skilled Ranger-Kiting over TrapStakes OR single Ballista (early Wave 1-2 no-Barracks defense!):
            has_kite_rangers = eff_post_arm[:, :, 0] >= 1.5
            early_wave_kite = (
                (fr_trap_hp >= 100.0)
                | ((eff_fr_sng >= 2.5) & has_kite_rangers & (env.hour[b_idx].unsqueeze(1) <= 480))
            )
            no_wall_pen = 0.78 - 0.26 * ((f_tot_threat - 25.0) / 70.0).clamp(0.0, 1.0)
            hold_mul = torch.where(fr_real_wall_up | (f_tot_threat <= 12.0) | early_wave_kite, torch.ones_like(no_wall_pen), no_wall_pen)
            eff_post_arm = eff_post_arm * hold_mul.unsqueeze(-1)

            # Exact TrapStakes carpet flood shred + durability wear
            trap_aoe_add = torch.zeros_like(fr_aoe_dps)
            has_traps_f = (fr_trap_hp > 1.0) & (f_flood > 0.1)
            if has_traps_f.any():
                kite_boost = torch.where(has_kite_rangers, 1.85, 1.00)
                trap_rate_h = torch.where(has_traps_f, 50.4 * kite_boost, torch.zeros_like(fr_aoe_dps))
                trap_cap_btk = (fr_trap_hp * 0.14).clamp(min=0.0)
                trap_shred_sub = torch.minimum(f_flood, torch.minimum(trap_rate_h * dt_h, trap_cap_btk))
                trap_aoe_add = trap_shred_sub / max(1e-4, dt_h)
                new_thp = (fr_trap_hp - trap_shred_sub / 0.14).clamp(min=0.0)
                fr_trap_hp = new_thp
                env.chk_trap_hp[b_idx.unsqueeze(1).expand_as(fr_chk_idx), fr_chk_idx] = torch.where(
                    fr_valid, new_thp, torch.gather(env.chk_trap_hp[b_idx], 1, fr_chk_idx)
                )

            # Per-post 1.0h firepower caps (exact vanilla Rookie/Vet DPS, ZERO Soldier AOE, brownout shutoff!)
            xi = 1.0 + (torch.rand((Ba, K_FR), generator=self.gen, device=dev) * 2.0 - 1.0) * env.dr_scale
            pwr_u = pwr_ok.unsqueeze(1)
            dense_aoe_mul = 1.0 + 3.2 * (f_flood / 350.0).clamp(0.0, 1.0)
            dense_than_mul = 1.0 + 2.2 * (f_flood / 250.0).clamp(0.0, 1.0)
            aoe_h = (
                fr_aoe_dps * pwr_u * dense_aoe_mul
                + trap_aoe_add
                + eff_post_arm[:, :, 3] * u_flood[:, 3:4] * dense_than_mul
            )
            sng_e_h = fr_sng_dps * pwr_u + (eff_post_arm * u_elite.unsqueeze(1)).sum(dim=-1)
            sng_f_h = (
                fr_sng_dps * pwr_u * 0.85
                + eff_post_arm[:, :, 0] * u_flood[:, 0:1]
                + eff_post_arm[:, :, 1] * u_flood[:, 1:2]
                + eff_post_arm[:, :, 2] * u_flood[:, 2:3]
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
            fk_tot = f_killed.sum(dim=1)
            env.killed_btk[b_idx] += fk_tot
            if (fk_tot > 0.1).any():
                env.add_combat_xp(b_idx, fk_tot, eff_post_arm.sum(dim=1))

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

                # Exact vanilla `CMovable.#=zMgpsCOScDEumTw2atg==`: Harpies vault 1-thick Wood (1.0) AND 1-thick Stone (2.0)
                # equally (`<=2.8c`, identical 2048u height); only 2-thick double walls (1.5 DoubleWood / 3.0 DoubleStone) block jump!
                is_single_wall = (fr_wall_tier > 0.5) & ((fr_wall_tier < 1.3) | ((fr_wall_tier >= 1.8) & (fr_wall_tier < 2.5)))
                vault_h = torch.where(is_single_wall, b_harpy * 0.75, torch.zeros_like(b_harpy))
                wall_h = b_harpy - vault_h

                # CoopTech_ShockSuppression (-30% enemy attack speed against walls; >= 16.0 excludes 3 Ballistas!)
                shock_f = (eff_fr_aoe >= 16.0) & has_shock_supp.unsqueeze(1)
                nb_supp = torch.where(shock_f, 0.70, 1.00)
                bo_supp = torch.where(shock_f & has_spire_boss.unsqueeze(1), 0.70, 1.00)

                # Exact vanilla focal-breach wall physics (`vanilla_zxrules_full.json` + `CLife.cs`):
                # Both `WallWood` (`400 HP`, 2-cell breach = `800 HP`) and `WallStone` (`1000 HP`, single = `2000 HP`,
                # double = `4000 HP`) have `Armor = 0.0` (NO fictional stone armor!).
                # Physical contact saturation: ~8-14 front-row melee zombies (`14..26 BTK`) and ~4-6 ranged Venoms
                # (`10..18 BTK`) + ~2 Bosses (`220 BTK`) can physically attack the 2-cell focal breach simultaneously.
                # Exact vanilla wall HP/h per BTK (`1h = 3.5s`, exact 1.4x of 2.5s rates):
                # - Flood (Med 10 DPS=35 HP/h / 1.6 BTK = 21.88; Weak 21/1.0 = 21.0) -> `21.70 HP/h/BTK`
                # - Chubby (40 DPS = 140 HP/h / 6.0 BTK) -> `23.33 HP/h/BTK`
                # - Harpy (100 DPS = 350 HP/h / 3.0 BTK, ~0.78 swing uptime) -> `91.00 HP/h/BTK`
                # - Venom (15 DPS = 52.5 HP/h / 3.0 BTK) -> `17.50 HP/h/BTK`
                # - Boss (Giant 700 HP/h / 150 BTK = 4.67; Mutant 210 HP/h / 65 BTK = 3.23) -> `4.20 HP/h/BTK`
                melee_cap = (12.0 + fr_width * 0.75).clamp(14.0, 26.0)
                melee_tot = (b_flood + b_chub + wall_h).clamp(min=1e-4)
                melee_sat = torch.minimum(torch.ones_like(melee_tot), melee_cap / melee_tot)
                eff_flood = b_flood * melee_sat
                eff_chub = b_chub * melee_sat
                eff_wall_h = wall_h * melee_sat
                eff_venom = torch.minimum(b_venom, (8.0 + fr_width * 0.45).clamp(10.0, 18.0))
                eff_boss = torch.minimum(b_boss, torch.full_like(b_boss, 220.0))

                w_dmg = (
                    (eff_flood * 21.70 + eff_chub * 23.33 + eff_wall_h * 91.00) * nb_supp * xi
                    + eff_venom * 17.50 * acid_mul.unsqueeze(1)
                    + eff_boss * 4.20 * bo_supp * xi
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
                    lost_sng_jb = env.chk_single_dps[jb_b, jb_c] * 0.65
                    lost_aoe_jb = env.chk_aoe_dps[jb_b, jb_c] * 0.65
                    env.chk_single_dps[jb_b, jb_c] *= 0.35
                    env.chk_aoe_dps[jb_b, jb_c] *= 0.35
                    env._refund_breached_turrets(jb_b, lost_sng_jb, lost_aoe_jb)
                    fr_wall_tier = torch.where(just_broke, torch.zeros_like(fr_wall_tier), fr_wall_tier)
                    fr_real_wall_up = (fr_wall_tier >= 0.5) & (fr_wall_hp > 0.0)
                    fr_sng_dps = torch.where(just_broke, fr_sng_dps * 0.35, fr_sng_dps)
                    fr_aoe_dps = torch.where(just_broke, fr_aoe_dps * 0.35, fr_aoe_dps)
                    eff_fr_sng = fr_sng_dps * pwr_u_s
                    eff_fr_aoe = fr_aoe_dps * pwr_u_s
                    # Record wave breach once per wave
                    w_br = (just_broke & (b_wave > 0.5)).any(dim=1) & (~self.wave_breach_logged[b_idx])
                    if w_br.any():
                        self.wave_breach_logged[b_idx[w_br]] = True
                        env.ep_waves_breached[b_idx[w_br]] += 1.0

                # Harpy vault bypass damage inside Tier-1 wall (exact 3.5s/h rate)
                hv_hit = (vault_h >= 6.0) & (~just_broke) & had_wall
                if hv_hit.any():
                    h_b_loc = hv_hit.any(dim=1)
                    h_b = b_idx[h_b_loc]
                    v_tot = vault_h[h_b_loc].sum(dim=1)
                    env._apply_squad_damage(h_b, v_tot * 14.0 * dt_h, torch.zeros_like(v_tot))
                    env._damage_houses_in_region_vec(h_b, env.home_reg[h_b], (v_tot * 0.008).clamp(max=0.12))

            # 7. Frontier Defender Counter-Damage (Honest Wall Protection + Ranger Kiting Avoidance @ 3.5s/h!)
            if env.strictness > 0.05 and (f_tot_threat > 0.1).any():
                # Only surviving zombies at posts WITH actual player units can hurt player units
                has_units_f = eff_post_arm.sum(dim=-1) >= 0.20
                open_f = (~fr_real_wall_up) & has_units_f
                venom_spit_cap = (fr_width * 4.0).clamp(18.0, 72.0)
                eff_rem_v = torch.minimum(rem_v, venom_spit_cap)
                long_rng_share = (eff_post_arm[:, :, 2] + eff_post_arm[:, :, 3]) / eff_post_arm.sum(dim=-1).clamp(min=0.1)
                wall_standoff = torch.where(fr_real_wall_up, 1.0 - 0.45 * long_rng_share, torch.ones_like(long_rng_share))
                acid_f = (eff_rem_v * 5.32 * wall_standoff * acid_mul.unsqueeze(1) * dt_h * has_units_f.float()).sum(dim=1)

                unit_cnt_f = eff_post_arm.sum(dim=-1).clamp(min=0.1)
                runner_kite = ((v_sq_s - 1.80) / (4.00 - 1.80)).clamp(0.05, 0.85).unsqueeze(1)
                runner_kite = torch.where(early_wave_kite & has_kite_rangers, runner_kite.clamp(min=0.78), runner_kite)
                screened_fl = torch.minimum((rem_f - unit_cnt_f * 2.2).clamp(min=0.0), (unit_cnt_f * 5.0).clamp(min=25.0))
                eff_open_c = torch.minimum(rem_c, (unit_cnt_f * 3.0).clamp(min=18.0))
                eff_open_h = torch.minimum(rem_h, (unit_cnt_f * 1.5).clamp(min=12.0))
                eff_open_b = torch.minimum(rem_b, torch.full_like(rem_b, 160.0))
                melee_f = (
                    (
                        screened_fl * 3.36 * (1.0 - runner_kite)
                        + eff_open_c * 1.96 * (1.0 - runner_kite)
                        + eff_open_h * 19.6
                        + eff_open_b * 16.8
                    )
                    * wt_melee_shield
                    * dt_h
                    * open_f.float()
                ).sum(dim=1)

                hurt = (melee_f + acid_f) > 0.25
                if hurt.any():
                    env._apply_squad_damage(b_idx[hurt], melee_f[hurt] * env.strictness, acid_f[hurt] * env.strictness)

                # Exact decompiled 2s half-life steady-state `LayerActivity` frontier weapon noise scaled by
                # true firing duty cycle (`f_tot_threat / post_dps_substep`) so 60 Rangers killing 1 walker
                # emit only the ~3 arrows actually fired instead of 60 full-auto units!
                post_dps_sub = ((eff_post_arm * u_flood.unsqueeze(1)).sum(dim=-1) + eff_fr_sng + eff_fr_aoe) * dt_h
                fire_duty = torch.where(
                    f_tot_threat > 0.5,
                    (f_tot_threat / post_dps_sub.clamp(min=1.0)).clamp(0.02, 1.0),
                    torch.zeros_like(f_tot_threat),
                )
                wep_noise = (
                    (
                        (eff_post_arm * u_noise_v.unsqueeze(1)).sum(dim=-1)
                        + eff_fr_sng * 3.0
                        + eff_fr_aoe * 4.5
                    )
                    * fire_duty
                ).sum(dim=1)
                boss_roar_noise = ((f_boss >= 10.0).float() * 1154.0).sum(dim=1)
                noise_add = ((wep_noise + boss_roar_noise) * dt_h * env.noise_mul[b_idx]).clamp(max=1600.0)
                env.reg_noise[b_idx, h_reg] = (env.reg_noise[b_idx, h_reg] + noise_add).clamp(max=1600.0)

            # 8. Interior Penetration: Unblocked Zombies Reaching Houses (`d_cc <= house_ring_r`) or CC (`d_cc <= 6.5`)
            p_fl_2 = pcnt[:, :, 0] * 1.0 + pcnt[:, :, 1] * 1.6 + pcnt[:, :, 2] * 1.8
            p_ch_2 = pcnt[:, :, 3] * 6.0
            p_ve_2 = pcnt[:, :, 4] * 3.0
            p_ha_2 = pcnt[:, :, 5] * 3.0
            p_bo_2 = pboss_hp
            p_btk_2 = p_fl_2 + p_ch_2 + p_ve_2 + p_ha_2 + p_bo_2

            in_interior = is_march & (~blocked_by_wall) & (p_btk_2 >= 0.25) & (d_cc <= eff_house_r)
            if in_interior.any():
                # Interior reserve defense (`free_strike` + small CC baseline self-defense) fights intruders!
                im_f = in_interior.float()
                int_fl = (p_fl_2 * im_f).sum(dim=1)
                int_ch = (p_ch_2 * im_f).sum(dim=1)
                int_ha = (p_ha_2 * im_f).sum(dim=1)
                int_ve = (p_ve_2 * im_f).sum(dim=1)
                int_bo = (p_bo_2 * im_f).sum(dim=1)

                # Free strike squad defends interior at 0.85x; garrisoned strike squad turns around at 0.75x when
                # its wall broke or faces light threat (< 8 BTK), and peels 0.35x for major interior breaches (>= 6 BTK).
                # Quiet frontier sentries (`post_army` on posts with `f_tot_threat < 2.0`) also scramble inward at 0.65x
                # (1:1 parity with `v8_19c` rapid interior intercept — prevents 1 lone zombie sitting invincible at d=1.1
                # for 14h while all 5 starting units are in `post_army` and `free_strike == 0`! Conserves army during
                # multi-front Final Swarm because engaged posts have `f_tot_threat >= 2.0` -> `0.0` peel!).
                gar_threat = (f_tot_threat * is_gar_f.float()).sum(dim=1)
                gar_wall_up = (fr_real_wall_up & is_gar_f).any(dim=1)
                int_tot_in = int_fl + int_ch + int_ha + int_ve + int_bo
                gar_int_frac = torch.where(
                    (gar_threat < 8.0) | (~gar_wall_up),
                    torch.full_like(gar_threat, 0.75),
                    torch.where(int_tot_in >= 6.0, torch.full_like(gar_threat, 0.35), torch.zeros_like(gar_threat)),
                ).unsqueeze(1)
                # Base-wide interior emergency peel: when zombies are actively inside the base biting Tents or CC,
                # non-wave frontier sentries (`f_wave_flag < 0.5` & `f_tot_threat < 18.0`) collapse inward at `0.78x`
                # (fixes the lockout bug where `f_tot_threat >= 2.0` from outer Walkers froze 6+ home units while
                # Runners killed the CC behind them; conserves army during real waves where `f_wave_flag >= 0.5`!).
                urgent_int = (int_tot_in >= 2.0) | (env.cc_hp[b_idx] < 0.98)
                peel_post_m = torch.where(
                    urgent_int.unsqueeze(1),
                    ((f_wave_flag < 0.5) & (f_tot_threat < 18.0)).float(),
                    (f_tot_threat < 2.0).float(),
                ).unsqueeze(-1)
                peel_post_arm = (post_army * peel_post_m).sum(dim=1)
                peel_eff = torch.where(urgent_int, 0.78, 0.65).unsqueeze(1)
                int_arm = free_strike * 0.85 + gar_strike * gar_int_frac + peel_post_arm * peel_eff
                int_aoe = (int_arm[:, 3] * u_flood[:, 3]) * dt_h
                # Exact vanilla TAB: CommandCenter has ZERO turret weapons (only real defending troops fight intruders!).
                int_sng_e = ((int_arm * u_elite).sum(dim=1)) * dt_h
                int_sng_f = (
                    int_arm[:, 0] * u_flood[:, 0]
                    + int_arm[:, 1] * u_flood[:, 1]
                    + int_arm[:, 2] * u_flood[:, 2]
                ) * dt_h
                ir_f, ir_c, ir_h, ir_v, ir_b, i_killed = self._resolve_combat_btk(
                    env, b_idx, int_fl, int_ch, int_ha, int_ve, int_bo, int_aoe, int_sng_e, int_sng_f
                )
                env.killed_btk[b_idx] += i_killed
                if (i_killed > 0.1).any():
                    env.add_combat_xp(b_idx, i_killed, int_arm)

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
                        int_screened_fl * 3.64 * (1.0 - int_kite)
                        + torch.minimum(ir_c, (int_u_cnt * 3.0).clamp(min=18.0)) * 2.24 * (1.0 - int_kite)
                        + torch.minimum(ir_h, (int_u_cnt * 1.5).clamp(min=12.0)) * 19.6
                        + torch.minimum(ir_b, torch.full_like(ir_b, 160.0)) * 16.8
                    ) * dt_h * env.strictness
                    int_acid = torch.minimum(ir_v, (int_u_cnt * 2.0).clamp(min=20.0)) * 5.32 * acid_mul * dt_h * env.strictness
                    int_hurt = ((int_melee + int_acid) > 0.25) & (int_arm.sum(dim=1) >= 0.25)
                    if int_hurt.any():
                        env._apply_squad_damage(b_idx[int_hurt], int_melee[int_hurt], int_acid[int_hurt])

                    # Surviving intruders infect outer houses -> real TAB chain infection!
                    bite_m = (int_surv_tot >= 0.45) & (env.reg_houses[b_idx, h_reg] >= 0.5)
                    if bite_m.any():
                        bb_loc = torch.nonzero(bite_m, as_tuple=False).squeeze(-1)
                        bb = b_idx[bb_loc]
                        self.recent_breach_alert[bb] = 1.0
                        # Exact vanilla `DeffensesLife` infection rate (Tent 15/60 HP = 1.5s bite, Cottage 50/200, Stone 125/500)
                        # + `NHumansInside * 50` collapse alarm (Tent 200, Cottage 400, Stone 800)!
                        h_c = env.reg_houses[bb, env.home_reg[bb]].clamp(min=1.0)
                        inf_frac = ((int_surv_tot[bb_loc] * 0.40) / h_c).clamp(0.03, 0.38) * env.strictness
                        lost_col = env._damage_houses_in_region_vec(bb, env.home_reg[bb], inf_frac)
                        bite_noise = (lost_col * 50.0).clamp(50.0, 1200.0)
                        env.reg_noise[bb, env.home_reg[bb]] = (env.reg_noise[bb, env.home_reg[bb]] + bite_noise).clamp(max=1600.0)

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

                        # Exact vanilla 8-template building infection spawns: 37.5% Walker, 50.0% Runner, 12.5% DressedA!
                        new_inf = (lost_col * 1.0).clamp(max=64.0)
                        if (new_inf >= 0.5).any():
                            lead_p = (p_btk_2[bb_loc] * in_interior[bb_loc].float()).argmax(dim=1)
                            pcnt[bb_loc, lead_p, 0] += new_inf * 0.375
                            pcnt[bb_loc, lead_p, 1] += new_inf * 0.500
                            pcnt[bb_loc, lead_p, 2] += new_inf * 0.125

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
                            self.recent_breach_alert[ccb] = 1.0
                            # 1 stray walker chips CC slowly (`~0.015/h`), while an unstopped major breach kills
                            # the 3,000-HP CC in ~5h (10 sub-steps), giving a live interior army realistic time to save CC!
                            # Pure vanilla physics: CommandCenter has ZERO weapons/counterfire — only real friendly units/turrets kill zombies!
                            cc_dmg = (cc_btk[hit_cc] * 0.0056 * dt_h * env.strictness).clamp(0.015, 0.14)
                            env.cc_hp[ccb] = (env.cc_hp[ccb] - cc_dmg).clamp(min=0.0)
                            at_cc_sub = at_cc[hit_cc]
                            w_cc_br = (at_cc_sub & pis_wave[hit_cc]).any(dim=1) & (~self.wave_breach_logged[ccb])
                            if w_cc_br.any():
                                self.wave_breach_logged[ccb[w_cc_br]] = True
                                env.ep_waves_breached[ccb[w_cc_br]] += 1.0

            # Update pre-breach per-choke & global frontline combat pressure strictly from REAL engaged combat & breaches
            # (zero synthetic `ambient_overext` pressure when no zombies are actually attacking!).
            post_press = torch.tanh(f_tot_threat / 10.0).clamp(0.0, 1.0) * fr_valid.float()
            cur_chk_p = self.choke_pressure[b_idx]
            upd_chk_p = torch.zeros_like(cur_chk_p)
            upd_chk_p.scatter_add_(1, fr_chk_idx.clamp(0, MAX_CHOKEPOINTS - 1), post_press)
            self.choke_pressure[b_idx] = torch.maximum(cur_chk_p, upd_chk_p.clamp(0.0, 1.0))
            int_btk_now = (p_btk_2 * in_interior.float()).sum(dim=1)
            home_fp_h = (aoe_h + 0.5 * (sng_e_h + sng_f_h)).sum(dim=1) + 3.0
            inst_fl_p = ((f_tot_threat.sum(dim=1) + 2.0 * int_btk_now) / (home_fp_h * 1.35)).clamp(0.0, 1.0)
            self.frontline_pressure[b_idx] = torch.maximum(self.frontline_pressure[b_idx], inst_fl_p)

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

        step_u_lost = (env.units_lost[b_idx] - prev_u_lost_step).clamp(min=0.0)
        tot_home_u = env.army[b_idx].sum(dim=1).clamp(min=2.0)
        inst_attr_p = (
            (step_u_lost * 2.2) / tot_home_u
            + 0.30 * self.frontline_pressure[b_idx] * (self.frontline_pressure[b_idx] >= 0.45).float()
        ).clamp(0.0, 1.0)
        self.attrition_pressure[b_idx] = torch.maximum(self.attrition_pressure[b_idx], inst_attr_p)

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
                if hasattr(env, "sq_reg"):
                    in_any_sq = (env.sq_reg[pb_c].unsqueeze(1) == c_reg_c.unsqueeze(2)).any(dim=2)
                    c_ctrl = torch.gather(env.reg_controlled[pb_c], 1, c_reg_c) | in_any_sq
                else:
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

    @torch.no_grad()
    def build_map_grid_32(self, env: object) -> torch.Tensor:
        """Builds `[B, 12, 32, 32]` fog-honest float32 spatial terrain + live colony/zombie/defense grid in `[0, 1]`.

        Channels (1:1 aligned with live `run_live_ai_match.py`!):
          0..5: fog-masked static `[blocked, grass, tree, stone, iron, oil]`
          6:    exploration mask `exp32` `[0..1]`
          7:    2D Tesla power coverage `eng32` `[0..1]`
          8:    home CC spatial Gaussian beacon `exp(-d^2 / 4.5)`
          9:    colony controlled + housing density footprint `[0..1]`
          10:   fog-masked live 2D zombie BTK heat `[0..1]`
          11:   live 2D fortified chokepoint wall + turret density `[0..1]`
        """
        B = self.B
        R = MAP_GRID_RES
        dev = self.device
        out = torch.zeros((B, 12, R, R), dtype=torch.float32, device=dev)
        b_idx = torch.arange(B, device=dev)
        gn = self.env_grid_n.clamp(min=64.0)  # [B]
        scale = float(R) / gn  # [B]

        # Channel 8: Home CC Gaussian beacon (always visible, tells CNN where home is on any map/slot)
        home_xy = env.reg_cent[b_idx, env.home_reg]  # [B, 2]
        hx_g = (home_xy[:, 0] * scale).view(B, 1, 1)
        hy_g = (home_xy[:, 1] * scale).view(B, 1, 1)
        d2_cc = (self._g32_x - hx_g) ** 2 + (self._g32_y - hy_g) ** 2
        out[:, 8] = torch.exp(-d2_cc / 4.5)

        if self.c_map_static_32 is not None and self.c_reg_id_32 is not None:
            m_idx = env.map_idx
            reg_id = self.c_reg_id_32[m_idx]  # [B, 32, 32]
            flat_reg = reg_id.reshape(B, R * R)
            exp32 = torch.gather(env.reg_explored, 1, flat_reg).reshape(B, R, R).clamp(0.0, 1.0)
            cov_src = env.reg_power_cov if env.strictness > 0.05 else torch.ones_like(env.reg_power_cov)
            eng32 = torch.gather(cov_src, 1, flat_reg).reshape(B, R, R).clamp(0.0, 1.0) * (exp32 >= 0.05).float()
            ctrl32 = torch.gather(env.reg_controlled.float(), 1, flat_reg).reshape(B, R, R)
            house32 = torch.gather((env.reg_houses / 12.0).clamp(0.0, 1.0), 1, flat_reg).reshape(B, R, R)

            static_f = self.c_map_static_32[m_idx].float() * (1.0 / 255.0)  # [B, 6, 32, 32]
            out[:, 0:6] = static_f * exp32.unsqueeze(1)
            out[:, 6] = exp32
            out[:, 7] = eng32
            safe_ch9 = torch.maximum(self.tile_safe_32, ctrl32 * 0.65)
            out[:, 9] = (0.55 * safe_ch9 + 0.45 * house32).clamp(0.0, 1.0)
        else:
            exp32 = torch.ones((B, R, R), dtype=torch.float32, device=dev)
            out[:, 6] = exp32

        # Channel 10: Fog-masked live 2D positioned zombie & DoomVillage BTK heat (1:1 aligned with live `run_live_ai_match.py`!)
        z_alive = (self.p_state != PSTATE_DEAD).float()
        z_btk = (torch.matmul(self.p_counts, self.btk_w) + self.p_boss_hp * 0.25) * z_alive  # [B, K_TOTAL]
        zx = (self.p_xy[:, :, 0] * scale.unsqueeze(1)).long().clamp(0, R - 1)
        zy = (self.p_xy[:, :, 1] * scale.unsqueeze(1)).long().clamp(0, R - 1)
        z_flat_idx = zy * R + zx  # [B, K_TOTAL]
        z_grid = torch.zeros((B, R * R), dtype=torch.float32, device=dev)
        z_grid.scatter_add_(1, z_flat_idx, z_btk)
        if self.c_doom_xy is not None and self.c_doom_reg is not None:
            d_reg = self.c_doom_reg[env.map_idx]  # [B, 8]
            d_valid = d_reg >= 0
            d_reg_c = d_reg.clamp(0, MAX_REGIONS - 1)
            d_pool = torch.gather(env.reg_doom_pool, 1, d_reg_c)
            d_w = torch.where(d_valid & (d_pool > 0.5), torch.full_like(d_pool, 45.0), torch.zeros_like(d_pool))
            d_xy = self.c_doom_xy[env.map_idx]  # [B, 8, 2]
            dx_g = (d_xy[:, :, 0] * scale.unsqueeze(1)).long().clamp(0, R - 1)
            dy_g = (d_xy[:, :, 1] * scale.unsqueeze(1)).long().clamp(0, R - 1)
            z_grid.scatter_add_(1, dy_g * R + dx_g, d_w)
        out[:, 10] = (torch.log1p(z_grid.reshape(B, R, R)) / 6.0).clamp(0.0, 1.0) * exp32

        # Channel 11: Live 2D fortified chokepoint wall + turret strength
        chk_str = (
            ((env.chk_wall_tier / 3.0) + (env.chk_single_dps + env.chk_aoe_dps) / 10.0).clamp(0.0, 1.0)
            * env.chk_valid.float()
        )  # [B, 64]
        cx_c = (env.chk_static[:, :, 1] * scale.unsqueeze(1)).long().clamp(0, R - 1)
        cy_c = (env.chk_static[:, :, 2] * scale.unsqueeze(1)).long().clamp(0, R - 1)
        c_flat_idx = cy_c * R + cx_c
        d_grid = torch.zeros((B, R * R), dtype=torch.float32, device=dev)
        d_grid.scatter_add_(1, c_flat_idx, chk_str)
        out[:, 11] = d_grid.reshape(B, R, R).clamp(0.0, 1.0)
        return out
