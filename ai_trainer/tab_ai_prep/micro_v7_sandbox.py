"""Micro v7 GPU-Vectorized 2D Precision-Coordinate Tactical Sandbox (100% Native TAB Atomic Commands).

Zero composite macros, zero hard-coded standoff offsets (`off_b`), zero sector-snapping rules:
  - Every unit executes ONLY TAB's 5 native atomic command families (`NUM_CMD_V7 = 21`):
      * `0`: `Stop` (halts movement -> 0-cost 30Hz native TAB auto-fire)
      * `1`: `MoveTo(x, y)` (pure holstered native move to exact continuous target `(x, y)`)
      * `2`: `AttackMove(x, y)` (pure native ground Attack-Move to exact continuous target `(x, y)`:
             walks toward `(x, y)`, halts automatically to fire at any watched mobile enemy in range, then resumes!)
      * `3`: `SetTargetPriorityStrongest` (instant toggle, zero windup cancel)
      * `4`: `SetTargetPriorityNearest` (instant toggle, zero windup cancel)
      * `5..20`: `FocusEnemy(slot 0..15)` (exact native `TargetEntityId` entity-lock on watched enemy)
  - 100% Parallel Multi-Unit Coordination (`ally_tokens [N, 8, 12]` carry each teammate's real active
    order target `(cmd_dx, cmd_dy, cmd_kind, in_combat)` -> zero `eval_order` loop, zero `claimed_b/e` hacks!)
  - Pure Objective `K_BLDG_V7 = 16` Building/Turret/Pickup Tokenization (no 7-sector re-anchor, no pickup filter!)
  - 16-Ray Terrain & 3-Tier Fog Passability + UI-Honest Wave Direction/Countdown (`self_feat [N, 50]`)
  - Authentic `2.0s` `b_under_atk` half-life + live polling `dt ∈ [0.22, 0.70]s` + `S11_VO900TightWall` (1:1
    mirror of VO 900% solid `13.5..22c` Walker carpet surrounding inner colony!)
"""

from __future__ import annotations

import math
from typing import Dict, Tuple
import torch
import torch.nn.functional as F

from .micro_sandbox import (
    ARENA_SIZE,
    B_MAX,
    BLDG_FEAT_DIM,
    BLDG_KIND_BALLISTA,
    BLDG_KIND_CIVIL,
    BLDG_KIND_PICKUP,
    BLDG_KIND_TRAP_STAKES,
    CC_POS,
    DT,
    E_MAX,
    ENEMY_FEAT_DIM,
    ENEMY_SPECS,
    FRIENDLY_SPECS,
    GOAL_CLEAR_PUSH,
    GOAL_GARRISON_CHOKE,
    GOAL_PATROL_DEFEND,
    GOAL_RETREAT_SILENCE,
    K_ALLY,
    K_ENEMY,
    MAX_STEPS,
    NOISE_CELLS,
    NOISE_DECAY_STEPS,
    NOISE_GRID_N,
    NOISE_POLL_STEPS,
    O_MAX,
    SKIRMISH_STEPS,
    U_MAX,
    BatchMicroSandbox,
)

# --- Micro v7 Exact Tensor Dimensions & Command IDs ---
K_BLDG_V7 = 16
N_RAYS_V7 = 16
NUM_UNIT_TYPES_V7 = 6  # 0=Ranger, 1=SoldierRegular, 2=Sniper, 3=Thanatos, 4=Lucifer, 5=Titan

# 55-dim self_feat (backwards-compatible 0..51 layout + 52=Lucifer, 53=Titan, 54=is_veteran!)
SELF_FEAT_V7_DIM = 55
ENEMY_FEAT_V7_DIM = ENEMY_FEAT_DIM  # 14 (incl. ch12=targeting_me, ch13=targeting_bldg)
ALLY_FEAT_V7_DIM = 12   # 8(base) + 4(cmd_dx/24, cmd_dy/24, cmd_kind_norm, in_combat)
BLDG_FEAT_V7_DIM = BLDG_FEAT_DIM    # 8

# Exact Vanilla v1.0.14.29 Friendly Combat Specs (6 classes, from live `vanilla_zxrules_full.json`):
# [max_hp, armor, speed(c/s), range, dmg, windup_s, cd_s, shot_activity, splash_r, vision, venom_fac, regen_fac]
# Sustained attack timing: `windup = (TimePreAction + TimeFactorAction * TimeAction)/1000`, `cd = total_cycle - windup`.
FRIENDLY_SPECS_V7 = [
    [60.0,  0.05, 4.00,  6.0,  10.0, 0.20, 0.80,   1.0, 0.0,  8.0, 1.00, 0.010],  # 0: Ranger
    [120.0, 0.40, 2.40,  5.0,  16.0, 0.20, 0.30,   3.0, 0.0,  6.0, 0.50, 0.040],  # 1: SoldierRegular
    [150.0, 0.05, 1.80,  8.0, 100.0, 1.66, 0.54,  10.0, 0.0,  9.0, 1.00, 0.005],  # 2: Sniper
    [250.0, 0.25, 1.80, 10.0,  70.0, 2.46, 0.54, 500.0, 1.8, 12.0, 1.00, 0.010],  # 3: Thanatos (Extra Rocket; melee <3c)
    [500.0, 0.25, 1.80,  3.5,  24.0, 0.05, 0.45,  10.0, 3.5,  6.0, 0.35, 0.080],  # 4: Lucifer (flamethrower AOE)
    [800.0, 0.40, 3.00,  9.0,  36.0, 0.08, 0.12,  20.0, 0.8, 12.0, 1.00, 0.010],  # 5: Titan (rapid cannon)
]
# Exact Vanilla `AttackCommandVeteran` (note: Veteran Sniper ActionRange stays 8.0 +0.0c!)
FRIENDLY_VET_SPECS_V7 = [
    [60.0,  0.05, 4.00,  6.5,  12.0, 0.10, 0.40,   1.0, 0.0,  8.0, 1.00, 0.010],  # 0: Ranger Vet (+140% DPS, +0.5c)
    [120.0, 0.40, 2.40,  5.5,  26.0, 0.16, 0.24,   3.0, 0.0,  6.0, 0.50, 0.040],  # 1: Soldier Vet (+103% DPS, +0.5c)
    [150.0, 0.05, 1.80,  8.0, 110.0, 0.83, 0.27,  10.0, 0.0,  9.0, 1.00, 0.005],  # 2: Sniper Vet (+120% DPS, +0.0c)
    [250.0, 0.25, 1.80, 10.0,  70.0, 2.46, 0.54, 500.0, 1.8, 12.0, 1.00, 0.010],  # 3: Thanatos (no vet)
    [500.0, 0.25, 1.80,  3.5,  24.0, 0.05, 0.45,  10.0, 3.5,  6.0, 0.35, 0.080],  # 4: Lucifer (no vet)
    [800.0, 0.40, 3.00,  9.0,  36.0, 0.08, 0.12,  20.0, 0.8, 12.0, 1.00, 0.010],  # 5: Titan (no vet)
]
# Exact Vanilla `TimeLoad / TimeUnload` (basic & veteran), `MinTargetDistance`, `MinFactorDamageInArea`, `ExperienceNeededToVeteran`
# [load_b_s, unload_b_s, load_v_s, unload_v_s, min_tgt_d, min_splash_f, exp_to_vet]
FRIENDLY_TIMINGS_V7 = [
    [0.50, 0.25, 0.30, 0.20, 0.0, 0.00,  60.0],  # 0: Ranger
    [0.20, 0.10, 0.10, 0.06, 0.0, 0.00,  80.0],  # 1: SoldierRegular
    [0.50, 0.25, 0.20, 0.20, 0.0, 0.00, 140.0],  # 2: Sniper
    [1.50, 1.00, 1.50, 1.00, 3.0, 0.20,   0.0],  # 3: Thanatos Rocket (MinTargetDistance=3.0 -> melee fallback!)
    [0.50, 0.25, 0.50, 0.25, 0.0, 1.00,   0.0],  # 4: Lucifer
    [0.50, 0.25, 0.50, 0.25, 0.0, 1.00,   0.0],  # 5: Titan
]
# Exact Vanilla Enemy Specs (`ENEMY_SPECS` with DoomBuilding `ActAware = 5.0`!)
ENEMY_SPECS_V7 = [
    list(row[:5]) + ([5.0] if i == 7 else [row[5]]) + list(row[6:])
    for i, row in enumerate(ENEMY_SPECS)
]
# Exact Vanilla per-enemy [Power, LifeRegenFactor, AttackActivity, AttackCycle_s]
ENEMY_EXTRA_V7 = [
    [1.0,   0.080,   1.0, 1.00],  # 0: ZombieWeakA
    [2.0,   0.080,   2.0, 1.00],  # 1: ZombieMediumA / WorkerA (DressedA override: Power=5, Act=3, Cyc=0.8)
    [10.0,  0.040,  10.0, 1.00],  # 2: ZombieStrongA (Chubby)
    [10.0,  0.080,  10.0, 2.00],  # 3: ZombieVenom
    [10.0,  0.080,  10.0, 0.30],  # 4: ZombieHarpy
    [50.0,  0.040, 200.0, 0.50],  # 5: ZombieMutant (400 Activity/s!)
    [100.0, 0.005,  20.0, 1.30],  # 6: ZombieGiant
    [0.0,   0.000,   0.0, 999.0], # 7: DoomBuilding (CInfectionNest)
]

# Exact Vanilla WallWood construction (`CBuildable`: 20% = 80 HP start, 14.0s to 400 HP -> +22.857 HP/s)
WALL_WOOD_MAX_HP = 400.0
WALL_WOOD_START_HP = 80.0
WALL_WOOD_BUILD_RATE_HPS = (WALL_WOOD_MAX_HP - WALL_WOOD_START_HP) / 14.0
WALL_WOOD_OFFSET_C = 1.80
HAS_NEAR_ENEMIES_R = 4.0

CMD_STOP = 0
CMD_MOVE_TO = 1
CMD_ATTACK_MOVE = 2
CMD_SET_STRONGEST = 3
CMD_SET_NEAREST = 4
CMD_FOCUS_ENEMY_0 = 5   # 5..20 -> watched visible enemy slot 0..15
NUM_CMD_V7 = CMD_FOCUS_ENEMY_0 + K_ENEMY  # 21 native atomic commands

# --- v8_20 Per-Building Neural Triage Action Space (`[16, 3]`, 100% vanilla-legal!) ---
BLDG_KIND_WALL = 4
# [can_wall_legal, can_demolish_legal, wood_reserve_ok, b_d_cc/28, b_neighbors_5c/4, has_wall_3_5c, intercept_eta_margin]
TRIAGE_CTX_DIM = 7
TRIAGE_HOLD = 0
TRIAGE_WALL = 1         # Emergency WallWood (10G + 3W, exact 80 -> 400 HP over 14.0s, vanilla HasNearEnemies >= 4.0c!)
TRIAGE_DEMOLISH = 2     # Legal pre-contact Destroy (exact vanilla Structure.HasNearEnemies >= 4.0c incl. fog!)
NUM_TRIAGE_ACT = 3

NUM_SCENARIOS_V7 = 14
SCENARIO_NAMES_V7 = (
    "S0_Perimeter",
    "S1_ClearNoise",
    "S2_Specials",
    "S3_WaveFlank",
    "S4_GreedyBoom5Flank",
    "S5_SoldierBurstNoise",
    "S6_Wave1_KiteTrapOrBallista",
    "S7_PickupKite",
    "S8_PeaceExpandClear",
    "S9_PerimeterScreenAndQuarryClear",
    "S10_LargeSwarmFreeFire",
    "S11_VO900TightWall",
    "S12_Day0CalmOpening",
    "S13_EdgeTriage",
)

# Exact Real-TAB `b_under_atk` half-life (2.0s: persists across 1.2..1.6s discrete zombie bites at 16x polling!)
BLDG_UATK_HALFLIFE_S = 2.0


class BatchMicroV7Sandbox(BatchMicroSandbox):
    """Pure Native-Atomic Precision-Coordinate Tactical Sandbox (Micro v7)."""

    def __init__(
        self,
        batch_size: int = 256,
        device: str = "cuda",
        seed: int = 20261227,
        scenario_probs: Tuple[float, ...] | None = None,
        randomize_dt: bool = True,
    ) -> None:
        self._v7_ready = False
        self._in_v7_reset = False
        super().__init__(
            batch_size=batch_size,
            device=device,
            seed=seed,
            scenario_probs=None,
            exact_atomic_cmds=True,
            randomize_dt=randomize_dt,
        )
        if scenario_probs is not None:
            plist = list(scenario_probs)
            while len(plist) < NUM_SCENARIOS_V7:
                plist.append(0.0)
            assert len(plist) == NUM_SCENARIOS_V7, f"Expected <= {NUM_SCENARIOS_V7} scenario_probs, got {len(plist)}"
            p = torch.tensor(plist, dtype=torch.float32, device=self.device).clamp(min=0.0)
            p = p / p.sum().clamp(min=1e-6)
            self.scen_cdf_v7: torch.Tensor | None = torch.cumsum(p, dim=0)
            self.scen_cdf_v7[-1] = 1.0
        else:
            self.scen_cdf_v7 = None

        # Replace parent 4-class specs with exact 6-class + Veteran + TimeLoad/Unload + Doom ActAware=5 tables!
        self.f_specs = torch.tensor(FRIENDLY_SPECS_V7, dtype=torch.float32, device=self.device)
        self.f_vet_specs = torch.tensor(FRIENDLY_VET_SPECS_V7, dtype=torch.float32, device=self.device)
        self.f_timings = torch.tensor(FRIENDLY_TIMINGS_V7, dtype=torch.float32, device=self.device)
        self.e_specs = torch.tensor(ENEMY_SPECS_V7, dtype=torch.float32, device=self.device)
        self.e_extra = torch.tensor(ENEMY_EXTRA_V7, dtype=torch.float32, device=self.device)

        angles16 = torch.arange(N_RAYS_V7, dtype=torch.float32, device=self.device) * (2.0 * math.pi / float(N_RAYS_V7))
        self.dir16 = torch.stack([torch.cos(angles16), torch.sin(angles16)], dim=-1)  # [16, 2]

        # Track each unit's real active command, Veteran state, and exact vanilla TimeLoad/TimeUnload state machine!
        self.u_cmd_kind = torch.zeros((self.B, U_MAX), dtype=torch.long, device=self.device)     # 0=Stop,1=Move,2=AtkMove,3=Focus
        self.u_cmd_target = torch.zeros((self.B, U_MAX, 2), dtype=torch.float32, device=self.device)
        self.u_in_combat = torch.zeros((self.B, U_MAX), dtype=torch.float32, device=self.device)
        self.u_has_prev_cmd = torch.zeros((self.B, U_MAX), dtype=torch.bool, device=self.device)
        self.u_is_veteran = torch.zeros((self.B, U_MAX), dtype=torch.bool, device=self.device)
        self.u_exp = torch.zeros((self.B, U_MAX), dtype=torch.float32, device=self.device)
        self.u_weapon_loaded = torch.zeros((self.B, U_MAX), dtype=torch.bool, device=self.device)
        self.u_load_t = torch.zeros((self.B, U_MAX), dtype=torch.float32, device=self.device)
        self.u_unload_t = torch.zeros((self.B, U_MAX), dtype=torch.float32, device=self.device)

        # Real float-second clocks (immune to `randomize_dt=True` step-count drift!)
        self.sim_time_s = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.noise_decay_accum_s = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.e_poll_timer_s = torch.zeros((self.B, E_MAX), dtype=torch.float32, device=self.device)
        self.u_last_dmg_t = torch.full((self.B, U_MAX), -100.0, dtype=torch.float32, device=self.device)
        self.u_regen_accum_s = torch.zeros((self.B, U_MAX), dtype=torch.float32, device=self.device)
        self.e_last_dmg_t = torch.full((self.B, E_MAX), -100.0, dtype=torch.float32, device=self.device)
        self.e_regen_accum_s = torch.zeros((self.B, E_MAX), dtype=torch.float32, device=self.device)
        self.e_atk_noise_timer_s = torch.zeros((self.B, E_MAX), dtype=torch.float32, device=self.device)
        self.b_wall_cd_s = torch.zeros((self.B, B_MAX), dtype=torch.float32, device=self.device)
        self.u_prio_cd_s = torch.zeros((self.B, U_MAX), dtype=torch.float32, device=self.device)
        self.u_last_atk_cmd_t = torch.full((self.B, U_MAX), -10.0, dtype=torch.float32, device=self.device)

        # Exact Vanilla `DeffensesLife` & `NHumansInside` per building + real `e_tgt` lock (1:1 with `TargetEntityRef`)
        self.b_def_hp = torch.full((self.B, B_MAX), 15.0, dtype=torch.float32, device=self.device)
        self.b_nhumans = torch.full((self.B, B_MAX), 4, dtype=torch.long, device=self.device)
        self.e_tgt_kind = torch.zeros((self.B, E_MAX), dtype=torch.long, device=self.device)  # 0=none(noise), 1=unit, 2=bldg
        self.e_tgt_idx = torch.zeros((self.B, E_MAX), dtype=torch.long, device=self.device)

        # UI-honest wave direction & countdown per arena (zero rule-based goal hijacking!)
        self.wave_dir = torch.zeros((self.B, 2), dtype=torch.float32, device=self.device)
        self.wave_has_dir = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.wave_countdown = torch.ones(self.B, dtype=torch.float32, device=self.device)
        self._wave_dir_override = torch.zeros((self.B, 2), dtype=torch.float32, device=self.device)
        self._wave_dir_has_override = torch.zeros(self.B, dtype=torch.bool, device=self.device)

        # Unwatched step counter over all B_MAX buildings (replaces fixed 7-sector counter!)
        self.b_unwatched_all = torch.full((self.B, B_MAX), 20.0, dtype=torch.float32, device=self.device)

        # Episode telemetry for v7 precision coordinates
        self.ep_move_cmds = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_atkmove_cmds = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_stop_cmds = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_focus_cmds = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_move_dist_sum = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_theta_bins = torch.zeros(24, dtype=torch.float32, device=self.device)
        self.ep_noise_avalanches = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.avalanche_cd = torch.zeros(self.B, dtype=torch.long, device=self.device)

        # v8_14 Economy & Neural Building Triage State (exact vanilla WallWood 10G+3W & 0-Sawmill >= 10W reserve!)
        self.col_gold = torch.full((self.B,), 120.0, dtype=torch.float32, device=self.device)
        self.col_wood = torch.full((self.B,), 20.0, dtype=torch.float32, device=self.device)
        self.col_has_sawmill = torch.ones(self.B, dtype=torch.bool, device=self.device)
        self.b_wall_cd = torch.zeros((self.B, B_MAX), dtype=torch.long, device=self.device)  # legacy alias synced from b_wall_cd_s
        self.ep_triage_walls = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_triage_demolishes = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_wood_locks = torch.zeros(self.B, dtype=torch.float32, device=self.device)

        self._last_b_tok_idx = torch.zeros((self.B, K_BLDG_V7), dtype=torch.long, device=self.device)
        self._last_b_tok_mask = torch.zeros((self.B, K_BLDG_V7), dtype=torch.bool, device=self.device)
        self._last_triage_mask = torch.zeros((self.B, K_BLDG_V7, NUM_TRIAGE_ACT), dtype=torch.bool, device=self.device)
        self._last_triage_mask[:, :, TRIAGE_HOLD] = True
        self._last_triage_eta_margin = torch.full((self.B, K_BLDG_V7), 1.5, dtype=torch.float32, device=self.device)
        self._last_b_min_any_vis_e_d = torch.full((self.B, B_MAX), 999.0, dtype=torch.float32, device=self.device)
        self._last_b_min_true_mob_e_d = torch.full((self.B, B_MAX), 999.0, dtype=torch.float32, device=self.device)
        self.s13_mode = torch.full((self.B,), -1, dtype=torch.long, device=self.device)

        self._v7_ready = True
        self.reset()

    def _unit_eff_specs(self) -> torch.Tensor:
        """Returns `[B, U_MAX, 12]` active basic-vs-veteran combat specs per unit."""
        base_s = self.f_specs[self.u_type]
        vet_s = self.f_vet_specs[self.u_type]
        return torch.where(self.u_is_veteran.unsqueeze(-1), vet_s, base_s)

    def _sync_building_vanilla_defense(self, idx: torch.Tensor) -> None:
        """Assigns exact vanilla `CommandCenter=5000(Def=2500)`, `DeffensesLife`, and `NHumansInside` per building."""
        # Fix parent/S11/S12 scaled CC=600 HP -> exact vanilla 5000 HP (DeffensesLife=2500, NHumansInside=10)
        cc_m = self.b_alive[idx, 0]
        if cc_m.any():
            cc_i = idx[cc_m]
            cc_ratio = (self.b_hp[cc_i, 0] / self.b_max_hp[cc_i, 0].clamp(min=1.0)).clamp(0.0, 1.0)
            self.b_max_hp[cc_i, 0] = 5000.0
            self.b_hp[cc_i, 0] = 5000.0 * cc_ratio
        bk = self.b_kind[idx]
        bm = self.b_max_hp[idx]
        # Civil buildings by vanilla max HP: Tent 60(15/4), Hunter 160(40/2), Sawmill/Cottage 200(50/4), Farm 300(75/12), Stone 500(125/16)
        civ_def = torch.where(
            bm <= 80.0, torch.full_like(bm, 15.0),
            torch.where(
                bm <= 180.0, torch.full_like(bm, 40.0),
                torch.where(
                    bm <= 250.0, torch.full_like(bm, 50.0),
                    torch.where(bm <= 350.0, torch.full_like(bm, 75.0), torch.full_like(bm, 125.0)),
                ),
            ),
        )
        civ_nh = torch.where(
            bm <= 80.0, torch.full_like(bk, 4),
            torch.where(
                bm <= 180.0, torch.full_like(bk, 2),
                torch.where(
                    bm <= 250.0, torch.full_like(bk, 4),
                    torch.where(bm <= 350.0, torch.full_like(bk, 12), torch.full_like(bk, 16)),
                ),
            ),
        )
        def_hp = torch.where(
            bk == BLDG_KIND_CIVIL, civ_def,
            torch.where(
                bk == BLDG_KIND_BALLISTA, torch.full_like(bm, 500.0),
                torch.where(
                    (bk == BLDG_KIND_WALL) | (bk == BLDG_KIND_TRAP_STAKES), bm.clamp(min=1.0),
                    torch.ones_like(bm),
                ),
            ),
        )
        nhum = torch.where(
            bk == BLDG_KIND_CIVIL, civ_nh,
            torch.where(bk == BLDG_KIND_BALLISTA, torch.full_like(bk, 3), torch.zeros_like(bk)),
        )
        def_hp[:, 0] = 2500.0
        nhum[:, 0] = 10
        self.b_def_hp[idx] = def_hp
        self.b_nhumans[idx] = nhum

    def _compute_16ray_passability(
        self,
        u_vis: torch.Tensor,
        b_vis: torch.Tensor,
    ) -> torch.Tensor:
        """Exact 16-ray passability * 3-tier fog (`1.0` watched, `0.45` gray fog, `0.30` black fog) `[B, U, 16]`."""
        dists = torch.tensor([1.5, 3.5, 6.0, 9.0], dtype=torch.float32, device=self.device)
        pts = self.u_pos[:, :, None, None, :] + self.dir16[None, None, :, None, :] * dists[None, None, None, :, None]
        in_b = (pts[..., 0] >= 1.5) & (pts[..., 0] <= ARENA_SIZE - 1.5) & (pts[..., 1] >= 1.5) & (pts[..., 1] <= ARENA_SIZE - 1.5)
        blocked = ~in_b
        for o in range(O_MAX):
            oc = self.obs_circles[:, o, :2][:, None, None, None, :]
            rad = (self.obs_circles[:, o, 2] + 0.45)[:, None, None, None]
            d_o = torch.norm(pts - oc, dim=-1)
            blocked = blocked | (d_o < rad)
        # Align 16-ray solid structure radii 1:1 with `live_neural_micro._build_solid_bldg_obstacles` (incl. WallWood!)
        b_sol = self.b_alive & ((self.b_kind == BLDG_KIND_CIVIL) | (self.b_kind == BLDG_KIND_BALLISTA) | (self.b_kind == BLDG_KIND_WALL))
        b_rad = torch.where(
            self.b_kind == BLDG_KIND_WALL,
            torch.full((self.B, B_MAX), 0.87, dtype=torch.float32, device=self.device),
            torch.full((self.B, B_MAX), 1.35, dtype=torch.float32, device=self.device),
        )
        b_rad[:, 0] = 2.10
        pts_flat = pts.reshape(self.B, -1, 2)  # [B, U*16*4, 2]
        d_pb = torch.cdist(pts_flat, self.b_pos)
        hit_b = ((d_pb < b_rad[:, None, :]) & b_sol[:, None, :]).any(dim=-1).reshape(self.B, U_MAX, N_RAYS_V7, 4)
        blocked = blocked | hit_b
        clear_mean = (~blocked).float().mean(dim=-1)  # [B, U, 16]

        # 3-tier fog probe at r = 4.5, 8.5, 13.5 cells along each of the 16 rays
        fog_dists = torch.tensor([4.5, 8.5, 13.5], dtype=torch.float32, device=self.device)
        fpts = self.u_pos[:, :, None, None, :] + self.dir16[None, None, :, None, :] * fog_dists[None, None, None, :, None]
        fin_b = (fpts[..., 0] >= 1.5) & (fpts[..., 0] <= ARENA_SIZE - 1.5) & (fpts[..., 1] >= 1.5) & (fpts[..., 1] <= ARENA_SIZE - 1.5)
        fx = (fpts[..., 0].long() >> 2).clamp(0, NOISE_GRID_N - 1)
        fy = (fpts[..., 1].long() >> 2).clamp(0, NOISE_GRID_N - 1)
        fidx = (fy * NOISE_GRID_N + fx).reshape(self.B, -1)
        pt_exp = self.explored_grid.gather(1, fidx).reshape(self.B, U_MAX, N_RAYS_V7, 3) & fin_b
        fflat = fpts.reshape(self.B, -1, 2)
        d_fu = torch.cdist(fflat, self.u_pos)
        u_wat = ((d_fu <= (u_vis[:, None, :] + 0.5)) & self.u_alive[:, None, :]).any(dim=-1)
        d_fb = torch.cdist(fflat, self.b_pos)
        b_wat = ((d_fb <= (b_vis[:, None, :] + 0.5)) & self.b_alive[:, None, :] & (b_vis[:, None, :] > 0.1)).any(dim=-1)
        pt_watched = (u_wat | b_wat).reshape(self.B, U_MAX, N_RAYS_V7, 3) & fin_b
        fog_tier = torch.where(
            pt_exp & pt_watched,
            torch.ones_like(clear_mean.unsqueeze(-1).expand(-1, -1, -1, 3)),
            torch.where(pt_exp, torch.full((self.B, U_MAX, N_RAYS_V7, 3), 0.45, device=self.device), torch.full((self.B, U_MAX, N_RAYS_V7, 3), 0.30, device=self.device)),
        )
        return clear_mean * fog_tier.mean(dim=-1)

    def reset(
        self,
        mask: torch.Tensor | None = None,
        env_ids: torch.Tensor | None = None,
    ) -> Dict[str, torch.Tensor]:
        if not getattr(self, "_v7_ready", False):
            return {}
        if env_ids is not None:
            idx = env_ids
        elif mask is not None:
            idx = torch.nonzero(mask, as_tuple=False).squeeze(-1)
        else:
            idx = torch.arange(self.B, device=self.device)
        n = int(idx.numel())
        if n == 0:
            return self.get_obs()

        # Draw scenario IDs across all 12 scenarios (`0..11`)
        if self.scen_cdf_v7 is not None:
            u_sc = self._rand((n,))
            scen_v7 = torch.searchsorted(self.scen_cdf_v7, u_sc).clamp(0, NUM_SCENARIOS_V7 - 1)
        else:
            scen_v7 = idx % NUM_SCENARIOS_V7

        # Populate exact scenarios 0..10 via parent reset (once per non-empty bucket) + S11 custom tight wall!
        self._in_v7_reset = True
        try:
            self._populate_v7_scenarios(idx, scen_v7)
        finally:
            self._in_v7_reset = False

        # Initialize v7 state tensors cleanly (exact vanilla clocks, weapon Load/Unload, Veterans, DeffensesLife)
        self.u_cmd_kind[idx] = 0
        self.u_cmd_target[idx] = self.u_pos[idx].clone()
        self.u_in_combat[idx] = 0.0
        self.u_has_prev_cmd[idx] = False
        self.u_is_veteran[idx] = False
        self.u_exp[idx] = 0.0
        self.u_weapon_loaded[idx] = False
        self.u_load_t[idx] = 0.0
        self.u_unload_t[idx] = 0.0

        # Float-second clocks (zero `randomize_dt` step-count drift!)
        self.sim_time_s[idx] = 0.0
        self.noise_decay_accum_s[idx] = 0.0
        is_nest_r = self.e_type[idx] == 7
        self.e_poll_timer_s[idx] = torch.where(
            is_nest_r,
            self._rand((n, E_MAX)) * 2.0,
            self._rand((n, E_MAX)) * 8.0,
        )
        self.u_last_dmg_t[idx] = -100.0
        self.u_regen_accum_s[idx] = 0.0
        self.e_last_dmg_t[idx] = -100.0
        self.e_regen_accum_s[idx] = 0.0
        self.e_atk_noise_timer_s[idx] = 0.0
        self.b_wall_cd_s[idx] = 0.0
        self.u_prio_cd_s[idx] = 0.0
        self.u_last_atk_cmd_t[idx] = -10.0
        self.e_tgt_kind[idx] = 0
        self.e_tgt_idx[idx] = 0

        # Seed authentic late-game unit diversity (Veterans, Lucifer=4, Titan=5) on S2/S3/S10 so 55-dim policy trains on all 6 classes!
        sc_idx = self.scenario_id[idx]
        late_m = (sc_idx == 2) | (sc_idx == 3) | (sc_idx == 10)
        if late_m.any():
            li = idx[late_m]
            ln = int(li.numel())
            # 25% of eligible Ranger/Soldier/Sniper units in mid/late scenarios start as Veterans
            can_vet = self.u_alive[li] & (self.u_type[li] <= 2)
            self.u_is_veteran[li] = can_vet & (self._rand((ln, U_MAX)) < 0.25)
            # 35% of heavy slots (type==3 Thanatos) become Lucifer (4) or Titan (5) for full 6-class mastery!
            is_hv = self.u_alive[li] & (self.u_type[li] == 3)
            if is_hv.any():
                r_hv = self._rand((ln, U_MAX))
                new_t = torch.where(
                    is_hv & (r_hv < 0.22),
                    torch.full_like(self.u_type[li], 4),  # Lucifer
                    torch.where(is_hv & (r_hv < 0.45), torch.full_like(self.u_type[li], 5), self.u_type[li]),  # Titan
                )
                self.u_type[li] = new_t
                mhp_hv = self.f_specs[new_t, 0]
                self.u_max_hp[li] = torch.where(self.u_alive[li], mhp_hv, self.u_max_hp[li])
                self.u_hp[li] = torch.where(self.u_alive[li], mhp_hv, self.u_hp[li])

        # Exact vanilla `CommandCenter=5000 (Def=2500)`, `DeffensesLife`, `NHumansInside`, and `TrapStakes=150`
        self._sync_building_vanilla_defense(idx)

        # OOD Far-Wilderness Return Augmentation (fixes `live_run120a/c` 40-64c outward runaway!):
        # On 30% of peacetime perimeter/pickup/day0 arenas (S0/S4/S5/S7/S9/S12), spawn 1-2 units (including Soldier!)
        # out at `r = 22..36c` from CC (covering full `[0.80, 1.50]` normalized `rel_cc` & `bldg_dist` range!)
        # with an explored return corridor back to CC so Mode 3 learns STRONG INWARD ATTRACTION whenever far from base!
        far_elig = (sc_idx == 0) | (sc_idx == 4) | (sc_idx == 5) | (sc_idx == 7) | (sc_idx == 9) | (sc_idx == 12)
        far_m = far_elig & (self._rand((n,)) < 0.30)
        if far_m.any():
            fi = idx[far_m]
            fn = int(fi.numel())
            # Displace 1 Ranger (slot 0) and/or Soldier (slot 4) to `r = 22..36c`
            for u_sl in (0, 4):
                pick_u = self.u_alive[fi, u_sl] & (self._rand((fn,)) < 0.70)
                if not pick_u.any():
                    continue
                fui = fi[pick_u]
                fun = int(fui.numel())
                f_ang = self._rand((fun,)) * (2.0 * math.pi)
                f_r = 22.0 + self._rand((fun,)) * 14.0  # 22..36c inside 80x80 arena
                fx_u = (CC_POS[0] + torch.cos(f_ang) * f_r).clamp(3.0, ARENA_SIZE - 3.0)
                fy_u = (CC_POS[1] + torch.sin(f_ang) * f_r).clamp(3.0, ARENA_SIZE - 3.0)
                self.u_pos[fui, u_sl, 0] = fx_u
                self.u_pos[fui, u_sl, 1] = fy_u
                self.u_cmd_target[fui, u_sl, 0] = fx_u
                self.u_cmd_target[fui, u_sl, 1] = fy_u
                # Mark the corridor between `(fx_u, fy_u)` and CC explored (mirrors unit having walked out!)
                for frac_c in (0.25, 0.50, 0.75, 1.0):
                    cx_e = (CC_POS[0] + (fx_u - CC_POS[0]) * frac_c).long().clamp(0, int(ARENA_SIZE) - 1) >> 2
                    cy_e = (CC_POS[1] + (fy_u - CC_POS[1]) * frac_c).long().clamp(0, int(ARENA_SIZE) - 1) >> 2
                    self.explored_grid[fui, (cy_e * NOISE_GRID_N + cx_e).clamp(0, NOISE_CELLS - 1)] = True
            self.u_pos[fi] = self._push_out_of_obstacles(self.u_pos[fi], env_idx=fi, pad=0.35, include_buildings=True)
        self.b_unwatched_all[idx] = 20.0
        self.ep_move_cmds[idx] = 0.0
        self.ep_atkmove_cmds[idx] = 0.0
        self.ep_stop_cmds[idx] = 0.0
        self.ep_focus_cmds[idx] = 0.0
        self.ep_move_dist_sum[idx] = 0.0
        self.ep_noise_avalanches[idx] = 0.0
        self.avalanche_cd[idx] = 0
        self.b_wall_cd[idx] = 0
        self.ep_triage_walls[idx] = 0.0
        self.ep_triage_demolishes[idx] = 0.0
        self.ep_wood_locks[idx] = 0.0
        self.s13_mode[idx] = -1
        # Default colony economy for non-S13 arenas (`S13` overrides with exact saveable / wall / wood-tight cases)
        non_s13 = self.scenario_id[idx] != 13
        if non_s13.any():
            nsi = idx[non_s13]
            nn_s = int(nsi.numel())
            self.col_gold[nsi] = 40.0 + self._rand((nn_s,)) * 200.0
            self.col_wood[nsi] = 8.0 + self._rand((nn_s,)) * 24.0
            self.col_has_sawmill[nsi] = self._rand((nn_s,)) < 0.70

        # Populate UI-honest wave direction/countdown for wave scenarios (S3, S6, S10)
        self.wave_dir[idx] = 0.0
        self.wave_has_dir[idx] = 0.0
        self.wave_countdown[idx] = 1.0
        is_w = self.is_wave[idx] > 0.5
        if is_w.any():
            wi = idx[is_w]
            wvec = self.goal_pos[wi] - torch.tensor(CC_POS, device=self.device)[None, :]
            wn = torch.norm(wvec, dim=-1, keepdim=True).clamp(min=1e-4)
            w_from_goal = wvec / wn
            use_ov = self._wave_dir_has_override[wi].unsqueeze(-1)
            self.wave_dir[wi] = torch.where(use_ov, self._wave_dir_override[wi], w_from_goal)
            self.wave_has_dir[wi] = 1.0
            self.wave_countdown[wi] = 0.0

        return self.get_obs()

    def _populate_v7_scenarios(self, idx: torch.Tensor, scen_v7: torch.Tensor) -> None:
        """Cleanly applies `scen_v7` including S11_VO900TightWall (exact mirror of VO 900% Day-0 solid carpet!)."""
        self._wave_dir_override[idx] = 0.0
        self._wave_dir_has_override[idx] = False
        for sc in range(11):
            m_sc = scen_v7 == sc
            if not m_sc.any():
                continue
            sub_idx = idx[m_sc]
            sub_mask = torch.zeros(self.B, dtype=torch.bool, device=self.device)
            sub_mask[sub_idx] = True
            oh = torch.zeros(11, dtype=torch.float32, device=self.device)
            oh[sc] = 1.0
            self.scen_cdf = torch.cumsum(oh, dim=0)
            self.scen_cdf[-1] = 1.0
            super().reset(mask=sub_mask)
        self.scen_cdf = None

        # --- S6_Wave1 v10g Realism Upgrade: Naked Ranger-Line Wave 1 + Close-Quarters Base-Breach Volley Defense ---
        # - 40% classic 4-Ranger Trap/Ballista kiting;
        # - 35% incoming Wave-1 naked 10..12-unit firing line (`er = 21.5..28.5c`);
        # - 25% Close-Quarters Tent-Breach Defense (`VO19 D10H14 / DS22 D07H19` twin): 10..12 Rangers right beside
        #   60-HP Tents with 16..24 Walkers+Runners ALREADY `2.5..7.5c` from Tents + 22 outer sleepers (`18..25c`)
        #   and 50% `is_wave=0.0` (peacetime Day-7/8 roaming pack!) — pure physics: standing & volley-firing saves
        #   the Tents cleanly, whereas holstered `MoveTo` kiting lets Tents collapse into +4 Runners & wipes the base!
        m6 = scen_v7 == 6
        if m6.any():
            s6i = idx[m6]
            m6_n = int(s6i.numel())
            u_s6 = self._rand((m6_n,))
            is_ranger_line = u_s6 < 0.60
            is_cqb_breach = u_s6 < 0.25
            if is_ranger_line.any():
                ri = s6i[is_ranger_line]
                cqb_r = is_cqb_breach[is_ranger_line]
                rn = int(ri.numel())
                gvec6 = self.goal_pos[ri] - torch.tensor(CC_POS, device=self.device)[None, :]
                fa6 = torch.atan2(gvec6[:, 1], gvec6[:, 0])
                fx6, fy6 = torch.cos(fa6), torch.sin(fa6)
                cqb_no_wave = cqb_r & (self._rand((rn,)) < 0.50)
                self.is_wave[ri] = torch.where(cqb_no_wave, torch.zeros(rn, device=self.device), torch.ones(rn, device=self.device))
                self._wave_dir_override[ri, 0] = fx6
                self._wave_dir_override[ri, 1] = fy6
                self._wave_dir_has_override[ri] = ~cqb_no_wave

                # Pure naked Civil Tents (ZERO Ballistas, ZERO TrapStakes!) including 2 outer front-line Tents
                self.b_kind[ri, 1:8] = BLDG_KIND_CIVIL
                self.b_hp[ri, 1:8] = 60.0
                self.b_max_hp[ri, 1:8] = 60.0
                self.b_alive[ri, 1:8] = True
                fl1_r = 10.2 + self._rand((rn,)) * 2.2
                fl2_r = 9.8 + self._rand((rn,)) * 2.2
                fl2_a = fa6 + torch.where(self._rand((rn,)) < 0.5, torch.full((rn,), 0.34, device=self.device), torch.full((rn,), -0.34, device=self.device))
                self.b_pos[ri, 7, 0] = (CC_POS[0] + fx6 * fl1_r).clamp(4.0, ARENA_SIZE - 4.0)
                self.b_pos[ri, 7, 1] = (CC_POS[1] + fy6 * fl1_r).clamp(4.0, ARENA_SIZE - 4.0)
                self.b_pos[ri, 6, 0] = (CC_POS[0] + torch.cos(fl2_a) * fl2_r).clamp(4.0, ARENA_SIZE - 4.0)
                self.b_pos[ri, 6, 1] = (CC_POS[1] + torch.sin(fl2_a) * fl2_r).clamp(4.0, ARENA_SIZE - 4.0)
                self.b_pos[ri, 1:] = self._push_out_of_obstacles(self.b_pos[ri, 1:], env_idx=ri, pad=1.15, include_buildings=False)
                self.b_ever_spawned[ri] = self.b_alive[ri].clone()

                # Spawn 10..12 units (8..10 Rangers + 0..2 Soldiers): on CQB cluster right at the threatened Tents!
                self.u_alive[ri] = False
                self.u_windup[ri] = 0.0
                self.u_cd[ri] = 0.0
                self.u_prio[ri] = 0
                self.u_noise[ri] = 0.0
                self.u_last_dmg_step[ri] = -100
                n_u6 = 10 + self._randint(0, 3, (rn,))
                n_sol6 = self._randint(0, 3, (rn,))
                u_slot_i = torch.arange(U_MAX, device=self.device)[None, :].expand(rn, -1)
                u_al6 = u_slot_i < n_u6[:, None]
                u_is_sol6 = u_al6 & (u_slot_i >= (n_u6 - n_sol6)[:, None])
                u_t6 = torch.where(u_is_sol6, torch.ones_like(u_slot_i), torch.zeros_like(u_slot_i))
                self.u_type[ri] = u_t6
                self.u_alive[ri] = u_al6
                mhp_u6 = self.f_specs[u_t6, 0]
                self.u_max_hp[ri] = mhp_u6
                self.u_hp[ri] = torch.where(u_al6, mhp_u6, torch.zeros_like(mhp_u6))
                cl_front6 = cqb_r | (self._rand((rn,)) < 0.50)
                ang_f6 = fa6[:, None] + (self._rand((rn, U_MAX)) - 0.5) * 0.90
                rad_f6 = torch.where(cqb_r[:, None], 9.2 + self._rand((rn, U_MAX)) * 3.0, 11.2 + (self._rand((rn, U_MAX)) - 0.5) * 2.4)
                ang_s6 = fa6[:, None] + torch.linspace(0.0, 2.0 * math.pi * (11.0 / 12.0), U_MAX, device=self.device)[None, :] + (self._rand((rn, U_MAX)) - 0.5) * 0.30
                rad_s6 = 8.0 + self._rand((rn, U_MAX)) * 4.5
                ang_u6 = torch.where(cl_front6[:, None], ang_f6, ang_s6)
                rad_u6 = torch.where(cl_front6[:, None], rad_f6, rad_s6)
                self.u_pos[ri, :, 0] = (CC_POS[0] + torch.cos(ang_u6) * rad_u6).clamp(3.0, ARENA_SIZE - 3.0)
                self.u_pos[ri, :, 1] = (CC_POS[1] + torch.sin(ang_u6) * rad_u6).clamp(3.0, ARENA_SIZE - 3.0)
                self.u_pos[ri] = self._push_out_of_obstacles(self.u_pos[ri], env_idx=ri, pad=0.35, include_buildings=True)

                # Incoming Wave-1 (36 awake at 21.5..28.5c) OR CQB Breach (20 awake at 13.8..18.8c + 16 outer sleepers at 22..28c)
                self.e_alive[ri, :40] = False
                self.e_awake[ri, :40] = False
                self.e_delay_steps[ri, :40] = 0
                self.e_is_outer_sea[ri, :40] = False
                self.e_armor_override[ri, :40] = -1.0
                self.e_dps_override[ri, :40] = -1.0
                et6 = torch.zeros((rn, 36), dtype=torch.long, device=self.device)
                et6[:, 22:36] = 1
                # On CQB: 0..19 are awake attackers (10 Walkers + 10 Runners right outside Tents!), 20..35 are outer sleepers!
                et6_cqb = torch.zeros((rn, 36), dtype=torch.long, device=self.device)
                et6_cqb[:, 10:20] = 1
                et6_cqb[:, 28:36] = 1
                et6 = torch.where(cqb_r[:, None], et6_cqb, et6)
                self.e_type[ri, :36] = et6
                self.e_alive[ri, :36] = True
                slot36 = torch.arange(36, device=self.device)[None, :].expand(rn, -1)
                e_aw6 = torch.where(cqb_r[:, None], slot36 < 20, torch.ones((rn, 36), dtype=torch.bool, device=self.device))
                self.e_awake[ri, :36] = e_aw6
                self.e_is_outer_sea[ri, :36] = cqb_r[:, None] & (slot36 >= 20)
                mhp_e6 = self.e_specs[et6, 0]
                self.e_max_hp[ri, :36] = mhp_e6
                self.e_hp[ri, :36] = mhp_e6
                is_dr6 = torch.where(cqb_r[:, None], (slot36 >= 15) & (slot36 < 20), slot36 >= 29)
                self.e_max_hp[ri, :36] = torch.where(is_dr6, torch.full_like(mhp_e6, 80.0), self.e_max_hp[ri, :36])
                self.e_hp[ri, :36] = self.e_max_hp[ri, :36]
                self.e_armor_override[ri, :36] = torch.where(is_dr6, torch.full_like(mhp_e6, 0.10), self.e_armor_override[ri, :36])
                self.e_dps_override[ri, :36] = torch.where(is_dr6, torch.full_like(mhp_e6, 15.0), self.e_dps_override[ri, :36])

                ea6_w = fa6[:, None] + (self._rand((rn, 36)) - 0.5) * 0.85
                er6_w = 21.5 + self._rand((rn, 36)) * 7.0
                ea6_cqb_att = fa6[:, None] + (self._rand((rn, 36)) - 0.5) * 0.80
                er6_cqb_att = 13.8 + self._rand((rn, 36)) * 5.0
                ea6_cqb_slp = fa6[:, None] + torch.linspace(0.0, 2.0 * math.pi * (35.0 / 36.0), 36, device=self.device)[None, :] + (self._rand((rn, 36)) - 0.5) * 0.35
                er6_cqb_slp = 22.0 + self._rand((rn, 36)) * 6.0
                ea6 = torch.where(cqb_r[:, None], torch.where(slot36 < 20, ea6_cqb_att, ea6_cqb_slp), ea6_w)
                er6 = torch.where(cqb_r[:, None], torch.where(slot36 < 20, er6_cqb_att, er6_cqb_slp), er6_w)
                self.e_pos[ri, :36, 0] = (CC_POS[0] + torch.cos(ea6) * er6).clamp(2.5, ARENA_SIZE - 2.5)
                self.e_pos[ri, :36, 1] = (CC_POS[1] + torch.sin(ea6) * er6).clamp(2.5, ARENA_SIZE - 2.5)
                self.e_pos[ri] = self._push_out_of_obstacles(self.e_pos[ri], env_idx=ri, pad=0.80)
                self.e_explored[ri, :36] = cqb_r[:, None] & (slot36 < 20)
                self.e_last_seen_pos[ri, :36] = self.e_pos[ri, :36]
                self.e_last_seen_awake[ri, :36] = cqb_r[:, None] & (slot36 < 20)
                # Inject realistic ambient building-hit noise (`u_noise = 15..35`) on 50% of CQB arenas to mirror live breach!
                if cqb_r.any():
                    self.u_noise[ri] = torch.where(
                        (cqb_r & (self._rand((rn,)) < 0.50))[:, None],
                        15.0 + self._rand((rn, U_MAX)) * 20.0,
                        self.u_noise[ri],
                    )

                use_pat6 = cqb_no_wave | (self._rand((rn,)) < 0.35)
                if use_pat6.any():
                    pi6 = ri[use_pat6]
                    self.goal_type[pi6] = GOAL_PATROL_DEFEND
                    self.goal_pos[pi6, 0] = CC_POS[0]
                    self.goal_pos[pi6, 1] = CC_POS[1]
                    self.macro_urgency[pi6] = 0.50

                self.u_init_cnt[ri] = n_u6.float()
                self.e_init_awake_cnt[ri] = torch.where(cqb_r, torch.full((rn,), 20.0, device=self.device), torch.full((rn,), 36.0, device=self.device))

        # --- S7_PickupKite v7.3 Realism Upgrade ---
        # On real TAB survival maps, outer crates (`r=16..24c`) are frequently surrounded by `Dressed Runners` (`zt=2`,
        # 80 HP, 15 DPS, 1.75 c/s) -> Day-1 suicide traps! Convert 35% of S7 arenas into outer Runner/Dressed-Runner
        # trap crates (`b_pickup_safe = False`) so Micro v7 learns to harvest safe inner Walker crates while NEVER
        # sprinting 25-40 cells into outer Runner seas!
        m7 = scen_v7 == 7
        if m7.any():
            s7i = idx[m7]
            m7_n = int(s7i.numel())
            is_outer_trap = self._rand((m7_n,)) < 0.35
            if is_outer_trap.any():
                ti = s7i[is_outer_trap]
                tn = int(ti.numel())
                ang7 = self._rand((tn,)) * (2.0 * math.pi)
                r7 = 17.5 + self._rand((tn,)) * 6.5  # outer wilderness 17.5..24.0c
                px7 = (CC_POS[0] + torch.cos(ang7) * r7).clamp(4.0, ARENA_SIZE - 4.0)
                py7 = (CC_POS[1] + torch.sin(ang7) * r7).clamp(4.0, ARENA_SIZE - 4.0)
                self.b_pos[ti, 6, 0] = px7
                self.b_pos[ti, 6, 1] = py7
                self.b_pickup_safe[ti, 6] = False
                # Surround crate 1 tightly with 6 Dressed Runners (`80 HP, 15 DPS`) + 8 Walkers!
                self.e_type[ti, 0:6] = 1
                self.e_max_hp[ti, 0:6] = 80.0
                self.e_hp[ti, 0:6] = 80.0
                self.e_armor_override[ti, 0:6] = 0.10
                self.e_dps_override[ti, 0:6] = 15.0
                self.e_type[ti, 6:14] = 0
                self.e_max_hp[ti, 6:14] = 35.0
                self.e_hp[ti, 6:14] = 35.0
                self.e_alive[ti, :14] = True
                self.e_awake[ti, :14] = False
                self.e_is_outer_sea[ti, :14] = True
                ca7 = self._rand((tn, 14)) * (2.0 * math.pi)
                cr7 = 1.8 + self._rand((tn, 14)) * 3.8
                self.e_pos[ti, :14, 0] = (px7.unsqueeze(1) + torch.cos(ca7) * cr7).clamp(2.0, ARENA_SIZE - 2.0)
                self.e_pos[ti, :14, 1] = (py7.unsqueeze(1) + torch.sin(ca7) * cr7).clamp(2.0, ARENA_SIZE - 2.0)

        # --- S11_VO900TightWall (1:1 mirror of `vo19_day0_revealed.png`!) ---
        # `4` Rangers + `1` Soldier, `8..12` tight inner buildings at `r=4.8..10.5c`, solid wall of `36` sleeping
        # Walkers packed right at `13.5..22.5c` across 2-3 flanks + `6` staggered approaching roamers (Walkers +
        # Runners) + `noise_mul ∈ [1.0, 1.35]`!
        # Teaches BOTH:
        #   1. Rangers hug tight (`0.5..2.0c`) beside buildings & silently clear incoming strays without poking the 14c wall!
        #   2. Loud Soldier stays disciplined inside CC instead of marching to the northern 10c building & pulling 40 zombies!
        m11 = scen_v7 == 11
        if m11.any():
            si = idx[m11]
            m = int(si.numel())
            self.scenario_id[si] = 11
            self.ep_max_steps[si] = MAX_STEPS
            self.step_idx[si] = 0
            self.ep_kills[si] = 0.0
            self.ep_special_kills[si] = 0.0
            self.ep_units_lost[si] = 0.0
            self.ep_bldgs_lost[si] = 0.0
            self.ep_woken_sleepers[si] = 0.0
            self.ep_hazards_woken[si] = 0.0
            self.ep_pickups_collected[si] = 0.0
            self.ep_windup_cancels[si] = 0.0
            self.ep_sniper_strongest_shots[si] = 0.0
            self.ep_sniper_total_shots[si] = 0.0
            self.ep_ptr_enemy_acts[si] = 0.0
            self.ep_ptr_bldg_acts[si] = 0.0
            self.ep_outer_sea_woken[si] = 0.0
            self.ep_outward_kite_steps[si] = 0.0
            self.ep_stuck_steps[si] = 0.0
            self.explored_grid[si] = False
            self.u_stuck_steps[si] = 0
            self.u_prio_cd[si] = 0
            self.b_unwatched_steps[si] = 20.0
            self.layer_activity[si] = 0
            self.e_poll_phase[si] = self._randint(0, NOISE_POLL_STEPS, (m, E_MAX))
            self.s9_pocket_secured[si] = False
            self._s9_pocket_pos[si] = torch.tensor(CC_POS, dtype=torch.float32, device=self.device)
            self._u_goal_custom[si] = False
            self.goal_type[si] = GOAL_PATROL_DEFEND
            self.goal_pos[si, 0] = CC_POS[0]
            self.goal_pos[si, 1] = CC_POS[1]
            self.macro_urgency[si] = 0.65
            self.is_wave[si] = 0.0

            # Noise sensitivity: 50% VO 1.0x, 50% DS/tight 1.30x
            is_ds11 = self._rand((m,)) < 0.50
            self.map_noise_mul[si] = torch.where(is_ds11, torch.full((m,), 1.30, device=self.device), torch.ones((m,), device=self.device))
            self.map_vis_mul[si] = torch.where(is_ds11, torch.full((m,), 1.10, device=self.device), torch.ones((m,), device=self.device))
            self.map_speed_mul[si] = 1.0

            fa = self._rand((m,)) * (2.0 * math.pi)
            # 1 natural shield volcano/mountain on 1 side (like SW mountain in `vo19_day0_revealed.png`!) + 2 mid rocks
            self.obs_circles[si, 0, 0] = (CC_POS[0] + torch.cos(fa + math.pi) * 11.5).clamp(4.0, ARENA_SIZE - 4.0)
            self.obs_circles[si, 0, 1] = (CC_POS[1] + torch.sin(fa + math.pi) * 11.5).clamp(4.0, ARENA_SIZE - 4.0)
            self.obs_circles[si, 0, 2] = 3.8 + self._rand((m,)) * 1.2
            for oo in (1, 2):
                oa = fa + (self._rand((m,)) - 0.5) * 3.8
                orad = 14.5 + self._rand((m,)) * 6.5
                self.obs_circles[si, oo, 0] = (CC_POS[0] + torch.cos(oa) * orad).clamp(4.0, ARENA_SIZE - 4.0)
                self.obs_circles[si, oo, 1] = (CC_POS[1] + torch.sin(oa) * orad).clamp(4.0, ARENA_SIZE - 4.0)
                self.obs_circles[si, oo, 2] = 2.0 + self._rand((m,)) * 1.3

            # Buildings: slot 0 = CC, slots 1..10 = 10 tight inner Tents & HunterCottages (`r=4.8..10.2c`)!
            self.b_pos[si] = 0.0
            self.b_hp[si] = 0.0
            self.b_max_hp[si] = 1.0
            self.b_alive[si] = False
            self.b_under_atk[si] = 0.0
            self.b_kind[si] = BLDG_KIND_CIVIL
            self.b_turret_cd[si] = 0.0
            self.b_pickup_safe[si] = False
            self.b_spawn_step[si] = 0

            self.b_pos[si, 0, 0] = CC_POS[0]
            self.b_pos[si, 0, 1] = CC_POS[1]
            self.b_hp[si, 0] = 600.0
            self.b_max_hp[si, 0] = 600.0
            self.b_alive[si, 0] = True

            # 50% start with VO19 Day-0/1 tight 1..3 buildings (growing 7 more at steps 18..68) so units NEVER
            # clump 5-deep onto 1 northern HunterCottage & wake the sleeping carpet; 50% start with all 10!
            vo_early_b = self._rand((m,)) < 0.50
            b_a11 = fa.unsqueeze(1) + torch.linspace(-2.2, 2.2, 10, device=self.device).unsqueeze(0) + (self._rand((m, 10)) - 0.5) * 0.22
            b_r11 = torch.zeros((m, 10), dtype=torch.float32, device=self.device)
            b_r11[:, :6] = 4.5 + self._rand((m, 6)) * 2.3    # 6 tight inner 60-HP Tents (`4.5..6.8c`)
            b_r11[:, 6:10] = 6.8 + self._rand((m, 4)) * 1.4  # 4 outer exposed Tents/HunterCottages (`6.8..8.2c`)!
            self.b_pos[si, 1:11, 0] = (CC_POS[0] + torch.cos(b_a11) * b_r11).clamp(4.0, ARENA_SIZE - 4.0)
            self.b_pos[si, 1:11, 1] = (CC_POS[1] + torch.sin(b_a11) * b_r11).clamp(4.0, ARENA_SIZE - 4.0)
            self.b_hp[si, 1:9] = 60.0
            self.b_max_hp[si, 1:9] = 60.0
            self.b_hp[si, 9:11] = 160.0
            self.b_max_hp[si, 9:11] = 160.0
            slot_idx10 = torch.arange(10, device=self.device).unsqueeze(0).expand(m, -1)
            init_alive11 = (~vo_early_b.unsqueeze(1)) | (slot_idx10 < 2) | (slot_idx10 == 9)
            self.b_alive[si, 1:11] = init_alive11
            grow11 = torch.linspace(18.0, 68.0, 10, device=self.device).long().unsqueeze(0).expand(m, -1)
            self.b_spawn_step[si, 1:11] = torch.where(~init_alive11, grow11, torch.zeros_like(grow11))
            self.b_ever_spawned[si] = self.b_alive[si].clone()
            self.b_pos[si, 1:] = self._push_out_of_obstacles(self.b_pos[si, 1:], env_idx=si, pad=1.15, include_buildings=False)

            # Units: 4 Rangers + 1 Soldier clustered on ONE side of CC -> MUST actively fan out across all 3 flanks
            # via parallel `ally_tokens` coordination (all-Stop loses uncovered outer Tents immediately!), while
            # keeping the loud Soldier disciplined inside CC instead of waking the `13.8c` carpet!
            self.u_alive[si] = False
            self.u_windup[si] = 0.0
            self.u_cd[si] = 0.0
            self.u_prio[si] = 0
            self.u_noise[si] = 0.0
            self.u_last_dmg_step[si] = -100
            u_t11 = torch.tensor([0, 0, 0, 0, 1], dtype=torch.long, device=self.device).unsqueeze(0).expand(m, -1)
            self._spawn_units(si, u_t11, center_r=4.2, spread=1.4, base_ang=fa + 1.8, cluster_front=True)
            self.u_pos[si] = self._push_out_of_obstacles(self.u_pos[si], env_idx=si, pad=0.35, include_buildings=True)

            # Enemies:
            #   0..35: 36 dense sleeping Walkers (plus 6 Runners at outer edge) packed at `r = 13.8..22.5c` across
            #          `260 deg` around CC (opposite the volcano shield!) — touching or firing loud wakes the wall!
            #   36..45: 10 staggered approaching roamers (6 Walkers + 4 Runners, `delay=2..155`) across all 3 flanks!
            self.e_alive[si] = False
            self.e_awake[si] = False
            self.e_explored[si] = False
            self.e_last_seen_pos[si] = 0.0
            self.e_last_seen_awake[si] = False
            self.e_armor_override[si] = -1.0
            self.e_dps_override[si] = -1.0
            self.e_vel[si] = 0.0
            self.e_noise_acc[si] = 0.0
            self.e_delay_steps[si] = 0
            self.e_nest_cd[si] = 0.0
            self.e_nest_pool[si] = 0
            self.e_is_outer_sea[si] = False

            e_t11 = torch.zeros((m, 65), dtype=torch.long, device=self.device)
            e_t11[:, :36] = 0     # 36 tight sleeping Walkers (`12.2..18.5c`, VO19 900% dense eastern wall)
            e_t11[:, 36:54] = 1   # 18 tight sleeping Dressed Runners (`14.5..20.5c`, 80 HP / 15 DPS)
            e_t11[:, 54:60] = 0   # 6 approaching roam Walkers
            e_t11[:, 60:64] = 1   # 4 approaching roam Runners
            e_t11[:, 64] = 5      # 1 outer black-fog Mutant on 1.30x high-noise DS maps (`live_run132d` twin!)
            self.e_type[si, :65] = e_t11
            self.e_alive[si, :64] = True
            self.e_alive[si, 64] = is_ds11
            self.e_awake[si, :65] = False
            mhp11 = self.e_specs[e_t11, 0]
            self.e_max_hp[si, :65] = mhp11
            self.e_hp[si, :65] = mhp11
            # Real VO19 900% Dressed Runners (`80 HP, 10% armor, 15 DPS`) behind the Walker fringe!
            self.e_max_hp[si, 36:54] = 80.0
            self.e_hp[si, 36:54] = 80.0
            self.e_armor_override[si, 36:54] = 0.10
            self.e_dps_override[si, 36:54] = 15.0

            m11_ang = fa + (self._rand((m,)) - 0.5) * 3.0
            m11_rad = 23.5 + self._rand((m,)) * 6.5
            self.e_pos[si, 64, 0] = (CC_POS[0] + torch.cos(m11_ang) * m11_rad).clamp(2.5, ARENA_SIZE - 2.5)
            self.e_pos[si, 64, 1] = (CC_POS[1] + torch.sin(m11_ang) * m11_rad).clamp(2.5, ARENA_SIZE - 2.5)
            self.e_is_outer_sea[si, 64] = True

            # Authentic VO19 900% angular concentration (`2.8 rad` dense carpet -> 2.4x higher real density under 8.0s poll!)
            w_ang = fa.unsqueeze(1) + (self._rand((m, 36)) - 0.5) * 2.8
            w_rad = 12.2 + self._rand((m, 36)) * 6.3
            self.e_pos[si, :36, 0] = (CC_POS[0] + torch.cos(w_ang) * w_rad).clamp(2.0, ARENA_SIZE - 2.0)
            self.e_pos[si, :36, 1] = (CC_POS[1] + torch.sin(w_ang) * w_rad).clamp(2.0, ARENA_SIZE - 2.0)
            self.e_is_outer_sea[si, :36] = True

            r_ang = fa.unsqueeze(1) + (self._rand((m, 18)) - 0.5) * 2.8
            r_rad = 14.5 + self._rand((m, 18)) * 6.0
            self.e_pos[si, 36:54, 0] = (CC_POS[0] + torch.cos(r_ang) * r_rad).clamp(2.0, ARENA_SIZE - 2.0)
            self.e_pos[si, 36:54, 1] = (CC_POS[1] + torch.sin(r_ang) * r_rad).clamp(2.0, ARENA_SIZE - 2.0)
            self.e_is_outer_sea[si, 36:54] = True

            # Spread roamers evenly across all 3 flanks (`fa - 2.1 .. fa + 2.1`) so opposite uncovered Tents get hit!
            # 35% start with a 24..56 step calm tight-wall opening (exact VO19 Day-0 Hour-0 sleeping wall!)
            # so units MUST hold calm discipline when watched sleepers sit at r=15.4..22c before roamers arrive!
            rm_ang = fa.unsqueeze(1) + torch.linspace(-2.1, 2.1, 10, device=self.device).unsqueeze(0) + (self._rand((m, 10)) - 0.5) * 0.35
            rm_rad = 14.5 + self._rand((m, 10)) * 3.8
            self.e_pos[si, 54:64, 0] = (CC_POS[0] + torch.cos(rm_ang) * rm_rad).clamp(2.0, ARENA_SIZE - 2.0)
            self.e_pos[si, 54:64, 1] = (CC_POS[1] + torch.sin(rm_ang) * rm_rad).clamp(2.0, ARENA_SIZE - 2.0)
            calm_s11 = self._rand((m,)) < 0.35
            d_base_11 = torch.linspace(2.0, 152.0, 10, device=self.device).long().unsqueeze(0) + self._randint(0, 10, (m, 10))
            d_calm_11 = torch.linspace(28.0, 156.0, 10, device=self.device).long().unsqueeze(0) + self._randint(0, 12, (m, 10))
            self.e_delay_steps[si, 54:64] = torch.where(calm_s11.unsqueeze(1), d_calm_11, d_base_11)

            self.e_pos[si] = self._push_out_of_obstacles(self.e_pos[si], env_idx=si, pad=0.80)
            # Authentic VO19 900% tight-wall proximity: applied AFTER obstacle push so every sleeping Walker/Runner
            # sits right on the razor's edge outside step-0 automatic vision aggro with ZERO step-1 autowakes!
            cc_t11 = torch.tensor(CC_POS, dtype=torch.float32, device=self.device)[None, None, :]
            b_sep_w = torch.where(is_ds11, torch.full((m,), 6.85, device=self.device), torch.full((m,), 6.35, device=self.device))[:, None]
            b_sep_r = torch.where(is_ds11, torch.full((m,), 7.95, device=self.device), torch.full((m,), 7.35, device=self.device))[:, None]
            b_sep_req = torch.cat([b_sep_w.expand(-1, 36), b_sep_r.expand(-1, 18)], dim=1)
            u_sep_req = torch.full((m, 54), 6.95, device=self.device)
            for _ in range(4):
                d_eb11 = torch.norm(self.e_pos[si, :54, None, :] - self.b_pos[si, None, :11, :], dim=-1).min(dim=-1).values
                d_eu11 = torch.norm(self.e_pos[si, :54, None, :] - self.u_pos[si, None, :5, :], dim=-1).min(dim=-1).values
                need_b = (b_sep_req + 0.15 - d_eb11).clamp(min=0.0)
                need_u = (u_sep_req + 0.15 - d_eu11).clamp(min=0.0)
                push_d = torch.maximum(need_b, need_u)
                too_cl = push_d > 0.0
                if too_cl.any():
                    ev_out = self.e_pos[si, :54] - cc_t11
                    ev_n = torch.norm(ev_out, dim=-1, keepdim=True).clamp(min=1e-4)
                    pushed = (self.e_pos[si, :54] + (ev_out / ev_n) * push_d.unsqueeze(-1)).clamp(2.0, ARENA_SIZE - 2.0)
                    self.e_pos[si, :54] = torch.where(too_cl.unsqueeze(-1), pushed, self.e_pos[si, :54])
            self.u_init_cnt[si] = 5.0
            self.e_init_awake_cnt[si] = 10.0

        # --- S12_Day0CalmOpening (Exact 1:1 digital twin of live BR16/BR17/FA21/DS22 Days 0-5!) ---
        # Zero enemies inside `r = 22c` at `t = 0`!
        # 40% start with CC-only (`0` Tents at `t = 0`, dynamically building 6-10 Tents/Hunters across 360 deg at
        # steps 12..56 -> directly eliminates the `tents=0` OOD outward spiral!) and 60% start with a 6..12-building
        # Day 1-4 perimeter.
        # 4 Rangers + 1 Soldier spawn clustered on ONE side of CC -> Rangers MUST fan out 360 deg around the perimeter
        # (`r = 7..12c`) to catch 4..6 delayed slow `Roaming Infected Weak` Walkers arriving from random diagonals,
        # while NEVER wandering past `r = 20c` into the sleeping `r = 23..33c` Walker+Runner ring and keeping the loud
        # Soldier parked quietly near CC!
        m12 = scen_v7 == 12
        if m12.any():
            si = idx[m12]
            m = int(si.numel())
            self.scenario_id[si] = 12
            self.ep_max_steps[si] = MAX_STEPS
            self.step_idx[si] = 0
            self.ep_kills[si] = 0.0
            self.ep_special_kills[si] = 0.0
            self.ep_units_lost[si] = 0.0
            self.ep_bldgs_lost[si] = 0.0
            self.ep_woken_sleepers[si] = 0.0
            self.ep_hazards_woken[si] = 0.0
            self.ep_pickups_collected[si] = 0.0
            self.ep_windup_cancels[si] = 0.0
            self.ep_sniper_strongest_shots[si] = 0.0
            self.ep_sniper_total_shots[si] = 0.0
            self.ep_ptr_enemy_acts[si] = 0.0
            self.ep_ptr_bldg_acts[si] = 0.0
            self.ep_outer_sea_woken[si] = 0.0
            self.ep_outward_kite_steps[si] = 0.0
            self.ep_stuck_steps[si] = 0.0
            self.explored_grid[si] = False
            self.u_stuck_steps[si] = 0
            self.u_prio_cd[si] = 0
            self.b_unwatched_steps[si] = 20.0
            self.layer_activity[si] = 0
            self.e_poll_phase[si] = self._randint(0, NOISE_POLL_STEPS, (m, E_MAX))
            self.s9_pocket_secured[si] = False
            self._s9_pocket_pos[si] = torch.tensor(CC_POS, dtype=torch.float32, device=self.device)
            self._u_goal_custom[si] = False
            self.goal_type[si] = GOAL_PATROL_DEFEND
            self.goal_pos[si, 0] = CC_POS[0]
            self.goal_pos[si, 1] = CC_POS[1]
            self.macro_urgency[si] = 0.50
            self.is_wave[si] = 0.0

            is_ds12 = self._rand((m,)) < 0.45
            self.map_noise_mul[si] = torch.where(is_ds12, torch.full((m,), 1.30, device=self.device), torch.ones((m,), device=self.device))
            self.map_vis_mul[si] = torch.where(is_ds12, torch.full((m,), 1.10, device=self.device), torch.ones((m,), device=self.device))
            self.map_speed_mul[si] = 1.0

            # 3 mid-distance natural rock/lake obstacles at r = 15..24c
            for oo in range(O_MAX):
                oa = self._rand((m,)) * (2.0 * math.pi)
                orad = 15.0 + self._rand((m,)) * 9.0
                self.obs_circles[si, oo, 0] = (CC_POS[0] + torch.cos(oa) * orad).clamp(4.0, ARENA_SIZE - 4.0)
                self.obs_circles[si, oo, 1] = (CC_POS[1] + torch.sin(oa) * orad).clamp(4.0, ARENA_SIZE - 4.0)
                self.obs_circles[si, oo, 2] = 2.0 + self._rand((m,)) * 1.8

            self.b_pos[si] = 0.0
            self.b_hp[si] = 0.0
            self.b_max_hp[si] = 1.0
            self.b_alive[si] = False
            self.b_under_atk[si] = 0.0
            self.b_kind[si] = BLDG_KIND_CIVIL
            self.b_turret_cd[si] = 0.0
            self.b_pickup_safe[si] = False
            self.b_spawn_step[si] = 0

            self.b_pos[si, 0, 0] = CC_POS[0]
            self.b_pos[si, 0, 1] = CC_POS[1]
            self.b_hp[si, 0] = 600.0
            self.b_max_hp[si, 0] = 600.0
            self.b_alive[si, 0] = True

            # 25% bare-CC full 40s (Day-0 Hour-0 zero-runaway anchor),
            # 20% bare-CC growing 10 tents at steps 20..65,
            # 25% 10 inner tents (`r=5.5..12.5c`),
            # 30% Day 5-8 Outpost Expansion (9 inner tents + 1 outer Quarry/Farm outpost at `r=15.5..19.5c` so 1-2
            # quiet Rangers guard it cleanly without panicking all 5 units across the map!).
            u_b12 = self._rand((m,))
            bare_forever = u_b12 < 0.25
            bare_grow = (u_b12 >= 0.25) & (u_b12 < 0.45)
            outpost_exp = u_b12 >= 0.70
            bare_cc = bare_forever | bare_grow
            # 45% Tight Day-0 Sleeping Carpet (`VO19/DS22` digital twin: 28 watched sleeping Walkers packed inside
            # CC's 16c vision ring + 26 Dressed Runners at `16.0..23.5c` with 0 awake for 12-35s!)
            tight_carpet = (~outpost_exp) & (self._rand((m,)) < 0.65)  # 0.70 * 0.65 ~= 45.5% of S12!
            base_ang12 = self._rand((m,)) * (2.0 * math.pi)
            b_ang12 = base_ang12.unsqueeze(1) + torch.linspace(0.0, 2.0 * math.pi * 0.9, 10, device=self.device).unsqueeze(0) + (self._rand((m, 10)) - 0.5) * 0.35
            b_rad12_std = 5.5 + self._rand((m, 10)) * 7.0  # 5.5..12.5c 360-deg perimeter
            b_rad12_tight = 5.2 + self._rand((m, 10)) * 2.5  # 5.2..7.7c compact VO19 core (`>=6.8c` clear of r>=14.5c Walkers!)
            b_rad12 = torch.where(tight_carpet.unsqueeze(1), b_rad12_tight, b_rad12_std)
            out_a1 = base_ang12 + 0.9 + self._rand((m,)) * 4.4
            out_r1 = 15.5 + self._rand((m,)) * 4.0
            b_ang12[:, 9] = torch.where(outpost_exp, out_a1, b_ang12[:, 9])
            b_rad12[:, 9] = torch.where(outpost_exp, out_r1, b_rad12[:, 9])
            self.b_pos[si, 1:11, 0] = (CC_POS[0] + torch.cos(b_ang12) * b_rad12).clamp(4.0, ARENA_SIZE - 4.0)
            self.b_pos[si, 1:11, 1] = (CC_POS[1] + torch.sin(b_ang12) * b_rad12).clamp(4.0, ARENA_SIZE - 4.0)
            self.b_hp[si, 1:9] = 60.0
            self.b_max_hp[si, 1:9] = 60.0
            self.b_hp[si, 9] = 160.0
            self.b_max_hp[si, 9] = 160.0
            self.b_hp[si, 10] = torch.where(outpost_exp, torch.full((m,), 90.0, device=self.device), torch.full((m,), 160.0, device=self.device))
            self.b_max_hp[si, 10] = torch.where(outpost_exp, torch.full((m,), 200.0, device=self.device), torch.full((m,), 160.0, device=self.device))
            self.b_alive[si, 1:11] = (~bare_cc).unsqueeze(1).expand(-1, 10)
            grow_steps = torch.linspace(20.0, 65.0, 10, device=self.device).long().unsqueeze(0).expand(m, -1)
            self.b_spawn_step[si, 1:11] = torch.where(bare_grow.unsqueeze(1), grow_steps, torch.zeros_like(grow_steps))
            self.b_ever_spawned[si] = self.b_alive[si].clone()
            self.b_pos[si, 1:] = self._push_out_of_obstacles(self.b_pos[si, 1:], env_idx=si, pad=1.15, include_buildings=False)

            # Units: 4 Rangers + 1 Soldier clustered on ONE side of CC (exact Day-0 TAB spawn!)
            self.u_alive[si] = False
            self.u_windup[si] = 0.0
            self.u_cd[si] = 0.0
            self.u_prio[si] = 0
            self.u_noise[si] = 0.0
            self.u_last_dmg_step[si] = -100
            u_t12 = torch.tensor([0, 0, 0, 0, 1], dtype=torch.long, device=self.device).unsqueeze(0).expand(m, -1)
            self._spawn_units(si, u_t12, center_r=4.8, spread=1.2, base_ang=base_ang12, cluster_front=True)
            self.u_pos[si] = self._push_out_of_obstacles(self.u_pos[si], env_idx=si, pad=0.35, include_buildings=True)

            # Enemies:
            #   0..27: 28 dense sleeping outer-ring Walkers (`r = 20.5..27.5c`, pushed >=7.5c clear of outer outposts!)
            #   28..47: 20 dense sleeping outer-ring Dressed Runners (`80 HP, 15 DPS`, `r = 22.0..29.5c`)
            #   48..53: 6 delayed slow `Roaming Infected Weak` Walkers (`delay = 14..110`, with 2 aimed at outposts!)
            self.e_alive[si] = False
            self.e_awake[si] = False
            self.e_explored[si] = False
            self.e_last_seen_pos[si] = 0.0
            self.e_last_seen_awake[si] = False
            self.e_armor_override[si] = -1.0
            self.e_dps_override[si] = -1.0
            self.e_vel[si] = 0.0
            self.e_noise_acc[si] = 0.0
            self.e_delay_steps[si] = 0
            self.e_nest_cd[si] = 0.0
            self.e_nest_pool[si] = 0
            self.e_is_outer_sea[si] = False

            e_t12 = torch.zeros((m, 61), dtype=torch.long, device=self.device)
            e_t12[:, :28] = 0
            e_t12[:, 28:54] = 1
            e_t12[:, 54:60] = 0
            e_t12[:, 60] = 5      # 1 outer black-fog Mutant on 1.30x DS (`live_run132d` D2H4 Soldier gunfire twin!)
            self.e_type[si, :61] = e_t12
            self.e_alive[si, :60] = True
            self.e_alive[si, 60] = is_ds12
            self.e_awake[si, :61] = False
            mhp12 = self.e_specs[e_t12, 0]
            self.e_max_hp[si, :61] = mhp12
            self.e_hp[si, :61] = mhp12
            m12_ang = base_ang12 + (self._rand((m,)) - 0.5) * 4.0
            m12_rad = 24.0 + self._rand((m,)) * 6.5
            self.e_pos[si, 60, 0] = (CC_POS[0] + torch.cos(m12_ang) * m12_rad).clamp(2.5, ARENA_SIZE - 2.5)
            self.e_pos[si, 60, 1] = (CC_POS[1] + torch.sin(m12_ang) * m12_rad).clamp(2.5, ARENA_SIZE - 2.5)
            self.e_is_outer_sea[si, 60] = True
            self.e_max_hp[si, 28:54] = 80.0
            self.e_hp[si, 28:54] = 80.0
            self.e_armor_override[si, 28:54] = 0.10
            self.e_dps_override[si, 28:54] = 15.0

            ea_w = torch.linspace(0.0, 2.0 * math.pi * (27.0 / 28.0), 28, device=self.device).unsqueeze(0) + (self._rand((m, 28)) - 0.5) * 0.28
            er_w_std = 20.5 + self._rand((m, 28)) * 7.0
            er_w_tight = torch.where(bare_cc.unsqueeze(1), 13.6 + self._rand((m, 28)) * 5.4, 14.6 + self._rand((m, 28)) * 5.0)
            er_w = torch.where(outpost_exp.unsqueeze(1), 25.5 + self._rand((m, 28)) * 7.0, torch.where(tight_carpet.unsqueeze(1), er_w_tight, er_w_std))
            self.e_pos[si, :28, 0] = (CC_POS[0] + torch.cos(ea_w) * er_w).clamp(2.0, ARENA_SIZE - 2.0)
            self.e_pos[si, :28, 1] = (CC_POS[1] + torch.sin(ea_w) * er_w).clamp(2.0, ARENA_SIZE - 2.0)
            self.e_is_outer_sea[si, :28] = True

            ea_r = torch.linspace(0.0, 2.0 * math.pi * (25.0 / 26.0), 26, device=self.device).unsqueeze(0) + (self._rand((m, 26)) - 0.5) * 0.28
            er_r_std = 21.5 + self._rand((m, 26)) * 7.5
            er_r_tight = 16.5 + self._rand((m, 26)) * 6.5
            er_r = torch.where(outpost_exp.unsqueeze(1), 27.0 + self._rand((m, 26)) * 7.0, torch.where(tight_carpet.unsqueeze(1), er_r_tight, er_r_std))
            self.e_pos[si, 28:54, 0] = (CC_POS[0] + torch.cos(ea_r) * er_r).clamp(2.0, ARENA_SIZE - 2.0)
            self.e_pos[si, 28:54, 1] = (CC_POS[1] + torch.sin(ea_r) * er_r).clamp(2.0, ARENA_SIZE - 2.0)
            self.e_is_outer_sea[si, 28:54] = True

            # 6 staggered slow roamers spread across ALL 360 deg; when `outpost_exp`, aim 2 directly at outer Quarry/Farm!
            rm_a12 = base_ang12.unsqueeze(1) + torch.linspace(0.3, 2.0 * math.pi - 0.3, 6, device=self.device).unsqueeze(0) + (self._rand((m, 6)) - 0.5) * 0.45
            rm_r12 = 15.5 + self._rand((m, 6)) * 3.5
            for slot_o in (0, 1):
                rm_a12[:, slot_o] = torch.where(outpost_exp, out_a1 + (self._rand((m,)) - 0.5) * 0.22, rm_a12[:, slot_o])
                rm_r12[:, slot_o] = torch.where(outpost_exp, (out_r1 + 3.8).clamp(max=30.0), rm_r12[:, slot_o])
            self.e_pos[si, 54:60, 0] = (CC_POS[0] + torch.cos(rm_a12) * rm_r12).clamp(2.0, ARENA_SIZE - 2.0)
            self.e_pos[si, 54:60, 1] = (CC_POS[1] + torch.sin(rm_a12) * rm_r12).clamp(2.0, ARENA_SIZE - 2.0)
            d_rm_std = torch.linspace(14.0, 110.0, 6, device=self.device).long().unsqueeze(0) + self._randint(0, 10, (m, 6))
            d_rm_tight = torch.linspace(36.0, 118.0, 6, device=self.device).long().unsqueeze(0) + self._randint(0, 12, (m, 6))
            self.e_delay_steps[si, 54:60] = torch.where(tight_carpet.unsqueeze(1), d_rm_tight, d_rm_std)
            # Give 1-2 Rangers ~10-14s to reach the 16-20c outpost calmly before 2 Walkers arrive!
            self.e_delay_steps[si, 54:56] = torch.where(outpost_exp.unsqueeze(1), self._randint(32, 56, (m, 2)), self.e_delay_steps[si, 54:56])

            self.e_pos[si] = self._push_out_of_obstacles(self.e_pos[si], env_idx=si, pad=0.80)
            self.u_init_cnt[si] = 5.0
            self.e_init_awake_cnt[si] = 6.0

        # --- S13_EdgeTriage (v8_14 Neural Building Triage Curriculum: 0=HOLD, 1=WALL, 2=DEMOLISH) ---
        # 3 balanced sub-modes (exact 1/3 each):
        #   - Mode 0 (Saveable): 1-2 Walkers at 8..11c, Ranger at 5..7c -> HOLD & Ranger kills cleanly (`0` triage cost!)
        #   - Mode 1 (Wall-Delay Saveable): 2-3 Runners / 3 Walkers at 8.5..11.5c, Ranger 13..18c late (2.5-4.5s!) +
        #     `wood >= 15` -> EMERGENCY_WALL (`-0.30`) buys 8-12s for Ranger intercept & saves building (`+12` vs `-15`!)
        #   - Mode 2 (Unsaveable / Dense Tents or 0-Sawmill Wood-Tight `10..12W`): 3-5 Runners rushing outer Tent
        #     cluster at 6.5..9.5c with defenders 20..25c away (or walling causes `0-Sawmill <10W` wood-lock!) ->
        #     PREEMPTIVE_DEMOLISH (`-1.45`) cuts doomed edge building legally at `>=4.5c`, preventing 4-Runner cascade!
        m13 = scen_v7 == 13
        if m13.any():
            si = idx[m13]
            m = int(si.numel())
            self.scenario_id[si] = 13
            self.ep_max_steps[si] = SKIRMISH_STEPS
            self.step_idx[si] = 0
            self.ep_kills[si] = 0.0
            self.ep_special_kills[si] = 0.0
            self.ep_units_lost[si] = 0.0
            self.ep_bldgs_lost[si] = 0.0
            self.ep_woken_sleepers[si] = 0.0
            self.ep_hazards_woken[si] = 0.0
            self.ep_pickups_collected[si] = 0.0
            self.ep_windup_cancels[si] = 0.0
            self.ep_sniper_strongest_shots[si] = 0.0
            self.ep_sniper_total_shots[si] = 0.0
            self.ep_ptr_enemy_acts[si] = 0.0
            self.ep_ptr_bldg_acts[si] = 0.0
            self.ep_outer_sea_woken[si] = 0.0
            self.ep_outward_kite_steps[si] = 0.0
            self.ep_stuck_steps[si] = 0.0
            self.is_wave[si] = 0.0
            self.goal_type[si] = GOAL_PATROL_DEFEND
            self.goal_pos[si] = torch.tensor(CC_POS, device=self.device)
            self.macro_urgency[si] = 0.65
            self._u_goal_custom[si] = False
            # Discrete vanilla themes ONLY (no continuous [1.0, 1.3] noise_mul fabrication!): 50% BR/VO (1.0/1.0), 50% DS (1.3/1.1)
            is_ds13 = self._rand((m,)) < 0.50
            self.map_noise_mul[si] = torch.where(is_ds13, torch.full((m,), 1.30, device=self.device), torch.ones((m,), device=self.device))
            self.map_speed_mul[si] = 1.0
            self.map_vis_mul[si] = torch.where(is_ds13, torch.full((m,), 1.10, device=self.device), torch.ones((m,), device=self.device))
            self.layer_activity[si] = 0
            self.explored_grid[si] = False
            self.obs_circles[si, :, :2] = 2.0
            self.obs_circles[si, :, 2] = 0.01

            mode13 = self._randint(0, 3, (m,))  # 0=Saveable, 1=WallDelay, 2=Demolish
            self.s13_mode[si] = mode13
            base_a13 = self._rand((m,)) * (2.0 * math.pi)
            # Economy setup per sub-mode:
            #   Mode 2 (Demolish): 50% `0-Sawmill wood=10..12` (wall -> wood-lock!) + 50% `gold=0..8` (cannot afford wall!)
            #   Mode 0 & Mode 1: healthy economy (`gold=50..230, wood=16..32`) so HOLD vs WALL is purely tactical!
            m2_no_gold = (mode13 == 2) & (self._rand((m,)) < 0.50)
            m2_wood_tight = (mode13 == 2) & (~m2_no_gold)
            self.col_gold[si] = torch.where(m2_no_gold, self._rand((m,)) * 8.0, 50.0 + self._rand((m,)) * 180.0)
            self.col_wood[si] = torch.where(m2_wood_tight, 10.0 + self._rand((m,)) * 2.5, 16.0 + self._rand((m,)) * 16.0)
            self.col_has_sawmill[si] = torch.where(m2_wood_tight, torch.zeros(m, dtype=torch.bool, device=self.device), self._rand((m,)) < 0.65)

            # Buildings: CC + 1 exposed outer building along `base_a13` + 3 inner Tents tucked safely behind (`r=6..8c`)!
            #   Mode 2 puts `edge_b` out at `r = 16..18c` so demolishing it gives defenders `9..11c` clearance to intercept
            #   the Runners cleanly before they ever touch the inner Tents (0 cascade, 0 +160 siren -> 100% clean win!).
            self.b_alive[si] = False
            self.b_alive[si, 0] = True
            self.b_kind[si] = BLDG_KIND_CIVIL
            self.b_pos[si, 0] = torch.tensor(CC_POS, device=self.device)
            self.b_max_hp[si, 0] = 5000.0
            self.b_hp[si, 0] = 5000.0
            self.b_under_atk[si] = 0.0
            self.b_turret_cd[si] = 0.0
            self.b_spawn_step[si] = 0
            self.b_pickup_safe[si] = False

            edge_r = torch.where(mode13 == 2, 12.8 + self._rand((m,)) * 1.4, 12.0 + self._rand((m,)) * 3.5)
            edge_x = CC_POS[0] + torch.cos(base_a13) * edge_r
            edge_y = CC_POS[1] + torch.sin(base_a13) * edge_r
            self.b_alive[si, 1] = True
            self.b_pos[si, 1, 0] = edge_x
            self.b_pos[si, 1, 1] = edge_y
            # Exact vanilla outer building types: TentHouse (60HP, Def=15) or HunterCottage (160HP, Def=40) — NO fake 120HP!
            self.b_max_hp[si, 1] = torch.where(mode13 == 2, torch.full((m,), 60.0, device=self.device), torch.full((m,), 160.0, device=self.device))
            self.b_hp[si, 1] = self.b_max_hp[si, 1]
            for bk_i, (r_in_b, da_b) in enumerate([(5.8, 0.25), (5.8, -0.25), (5.0, 0.0)], start=2):
                a_bi = base_a13 + da_b
                self.b_alive[si, bk_i] = True
                self.b_pos[si, bk_i, 0] = CC_POS[0] + torch.cos(a_bi) * r_in_b
                self.b_pos[si, bk_i, 1] = CC_POS[1] + torch.sin(a_bi) * r_in_b
                self.b_max_hp[si, bk_i] = 60.0
                self.b_hp[si, bk_i] = 60.0
            # Plus 2 opposite-flank civil buildings so colony doesn't lose on single demolish!
            for bk_o, da_o in ((5, 2.2), (6, -2.2)):
                self.b_alive[si, bk_o] = True
                self.b_pos[si, bk_o, 0] = CC_POS[0] + torch.cos(base_a13 + da_o) * 9.5
                self.b_pos[si, bk_o, 1] = CC_POS[1] + torch.sin(base_a13 + da_o) * 9.5
                self.b_max_hp[si, bk_o] = 60.0
                self.b_hp[si, bk_o] = 60.0
            self.b_ever_spawned[si] = self.b_alive[si].clone()

            # Units:
            #   Mode 0 & 1: 3 Rangers + 1 Soldier
            #   Mode 2: 3 Rangers + 2 Soldiers standing at `r=6.5..8.0c` (right in front of inner Tents, `6.2..7.5c`
            #           behind `edge_b`!): CANNOT save `60 HP edge_b` from 7 Runners at `4.9..5.6c` outward (2.8s impact,
            #           0.5s collapse -> +4 Runners = 11 Runners + +160 siren -> WIPE!), whereas PREEMPTIVE_DEMOLISH
            #           keeps vision on the 7 Runners and lets the 3R+2So line mow them down cleanly (`0` cascade)!
            self.u_alive[si] = False
            self.u_alive[si, :4] = True
            self.u_alive[si, 4] = (mode13 == 2)
            self.u_type[si, :3] = 0
            self.u_type[si, 3] = 1
            self.u_type[si, 4] = 1
            self.u_max_hp[si, :5] = self.f_specs[self.u_type[si, :5], 0]
            self.u_hp[si, :5] = self.u_max_hp[si, :5]
            self.u_windup[si] = 0.0
            self.u_cd[si] = 0.0
            self.u_prio[si] = 0
            self.u_noise[si] = 0.0
            self.u_last_dmg_step[si] = -100
            for ui_s in range(5):
                m2_u_d = 6.2 + self._rand((m,)) * 1.4 + (ui_s * 0.25)
                u_dist_edge = torch.where(
                    mode13 == 0,
                    5.0 + self._rand((m,)) * 2.0 + (ui_s * 1.5),
                    torch.where(
                        mode13 == 1,
                        13.0 + self._rand((m,)) * 4.0 + (ui_s * 0.8),
                        m2_u_d,
                    ),
                )
                u_ang_s = base_a13 + math.pi + (self._rand((m,)) - 0.5) * 0.45
                self.u_pos[si, ui_s, 0] = (edge_x + torch.cos(u_ang_s) * u_dist_edge).clamp(4.0, ARENA_SIZE - 4.0)
                self.u_pos[si, ui_s, 1] = (edge_y + torch.sin(u_ang_s) * u_dist_edge).clamp(4.0, ARENA_SIZE - 4.0)
            # Mark explored around colony + outer edge so edge vision spots incoming zombies cleanly
            for px_e, py_e in ((CC_POS[0], CC_POS[1]),):
                ex_c0 = max(0, min(NOISE_GRID_N - 1, int(px_e) >> 2))
                ey_c0 = max(0, min(NOISE_GRID_N - 1, int(py_e) >> 2))
                for dx_c in range(-5, 6):
                    for dy_c in range(-5, 6):
                        cx_i = max(0, min(NOISE_GRID_N - 1, ex_c0 + dx_c))
                        cy_i = max(0, min(NOISE_GRID_N - 1, ey_c0 + dy_c))
                        self.explored_grid[si, cy_i * NOISE_GRID_N + cx_i] = True

            # Enemies approaching `edge_b` from outward along `base_a13`:
            #   Mode 0: 2 Walkers at `8.0..10.5c` outward (Ranger 5..7c -> easy HOLD!)
            #   Mode 1: 2 Runners + 1 Walker at `8.5..11.5c` outward (Ranger 13..17c -> WALL buys 9s & saves!)
            #   Mode 2: 7 Runners at `4.9..5.6c` outward (2.8s impact -> legal `>=4.5c` at t=0, unsaveable & un-wallable!)
            self.e_alive[si] = False
            self.e_awake[si] = False
            self.e_explored[si] = False
            self.e_last_seen_pos[si] = 0.0
            self.e_last_seen_awake[si] = False
            self.e_armor_override[si] = -1.0
            self.e_dps_override[si] = -1.0
            self.e_vel[si] = 0.0
            self.e_noise_acc[si] = 0.0
            self.e_delay_steps[si] = 0
            self.e_nest_cd[si] = 0.0
            self.e_nest_pool[si] = 0
            self.e_is_outer_sea[si] = False
            for ek_s in range(7):
                alive_ek = (ek_s < 2) | ((ek_s == 2) & (mode13 >= 1)) | ((ek_s >= 3) & (mode13 == 2))
                self.e_alive[si, ek_s] = alive_ek
                self.e_awake[si, ek_s] = alive_ek
                is_run_ek = (mode13 == 2) | ((mode13 == 1) & (ek_s < 2))
                et_ek = torch.where(is_run_ek, torch.ones(m, dtype=torch.long, device=self.device), torch.zeros(m, dtype=torch.long, device=self.device))
                self.e_type[si, ek_s] = et_ek
                mhp_ek = self.e_specs[et_ek, 0]
                self.e_max_hp[si, ek_s] = mhp_ek
                self.e_hp[si, ek_s] = mhp_ek
                ed_ek = torch.where(
                    mode13 == 2,
                    5.8 + self._rand((m,)) * 1.0,
                    8.0 + self._rand((m,)) * 3.0,
                )
                ea_ek = base_a13 + (self._rand((m,)) - 0.5) * 0.35
                self.e_pos[si, ek_s, 0] = (edge_x + torch.cos(ea_ek) * ed_ek).clamp(2.5, ARENA_SIZE - 2.5)
                self.e_pos[si, ek_s, 1] = (edge_y + torch.sin(ea_ek) * ed_ek).clamp(2.5, ARENA_SIZE - 2.5)
                # Ensure edge building / forward watch sees them on tick 0 so triage decision is fog-honest!
                self.e_explored[si, ek_s] = alive_ek
                self.e_last_seen_pos[si, ek_s] = self.e_pos[si, ek_s]
                self.e_last_seen_awake[si, ek_s] = alive_ek
            # Spawn 16 sleeping outer-ring Runners (`r=22..27c`) so building-collapse `+160` sirens genuinely wake
            # an avalanche (just like live DS22/BR16!), while WALL or legal DEMOLISH keeps the perimeter silent!
            sr13_a = torch.linspace(0.0, 2.0 * math.pi * (15.0 / 16.0), 16, device=self.device).unsqueeze(0) + (self._rand((m, 16)) - 0.5) * 0.25
            sr13_r = 22.0 + self._rand((m, 16)) * 5.0
            self.e_alive[si, 7:23] = True
            self.e_awake[si, 7:23] = False
            self.e_is_outer_sea[si, 7:23] = True
            self.e_type[si, 7:23] = 1
            self.e_max_hp[si, 7:23] = 45.0
            self.e_hp[si, 7:23] = 45.0
            self.e_pos[si, 7:23, 0] = (CC_POS[0] + torch.cos(sr13_a) * sr13_r).clamp(2.0, ARENA_SIZE - 2.0)
            self.e_pos[si, 7:23, 1] = (CC_POS[1] + torch.sin(sr13_a) * sr13_r).clamp(2.0, ARENA_SIZE - 2.0)
            self.u_init_cnt[si] = torch.where(mode13 == 2, torch.full((m,), 5.0, device=self.device), torch.full((m,), 4.0, device=self.device))
            self.e_init_awake_cnt[si] = torch.where(mode13 == 2, torch.full((m,), 7.0, device=self.device), torch.where(mode13 == 1, torch.full((m,), 3.0, device=self.device), torch.full((m,), 2.0, device=self.device)))

    def _select_bldg_tokens_v7(
        self,
        b_min_vis_e_d: torch.Tensor,
    ) -> Tuple[torch.Tensor, torch.Tensor]:
        """Pure objective `K_BLDG_V7 = 16` selection with 360-deg octant anti-blindness (ZERO fake anchors / choke snaps):
          - Slot 0: CommandCenter
          - Remaining 15 slots: real buildings prioritized by under-attack/damaged -> 1 outermost real building per
            populated 45-deg octant (guarantees 360-deg visibility even with 30+ East tents!) -> special -> outer!
        """
        B = self.B
        cc_t = torch.tensor(CC_POS, device=self.device)[None, None, :]
        rel_cc = self.b_pos - cc_t
        d_cc = torch.norm(rel_cc, dim=-1)  # [B, B_MAX]
        b_def_floor = (self.b_max_hp - self.b_def_hp).clamp(min=0.0)
        hp_r = ((self.b_hp - b_def_floor) / self.b_def_hp.clamp(min=1.0)).clamp(0.0, 1.0)
        is_spec = (self.b_kind == BLDG_KIND_BALLISTA) | (self.b_kind == BLDG_KIND_TRAP_STAKES) | (self.b_kind == BLDG_KIND_PICKUP)
        is_civ = self.b_alive & (self.b_kind == BLDG_KIND_CIVIL)
        is_civ[:, 0] = False

        # Guarantee the outermost / most exposed real civil building in each populated 45-deg octant gets +45 visibility boost
        ang = torch.atan2(rel_cc[..., 1], rel_cc[..., 0])  # [-pi, pi]
        oct_id = torch.floor(((ang + math.pi) / (2.0 * math.pi)) * 8.0).long().clamp(0, 7)
        oct_raw = d_cc.clamp(max=28.0) * 1.2 + (20.0 - b_min_vis_e_d).clamp(min=0.0) * 0.5
        oct_boost = torch.zeros((B, B_MAX), dtype=torch.float32, device=self.device)
        b_ar = torch.arange(B, device=self.device)
        for o_i in range(8):
            m_o = is_civ & (oct_id == o_i)
            has_o = m_o.any(dim=-1)
            if has_o.any():
                sc_o = torch.where(m_o, oct_raw, torch.full_like(oct_raw, -1e6))
                best_o = sc_o.argmax(dim=-1)
                hb = b_ar[has_o]
                oct_boost[hb, best_o[has_o]] = 45.0

        score = (
            self.b_under_atk * 100.0
            + (1.0 - hp_r) * 40.0
            + (20.0 - b_min_vis_e_d).clamp(min=0.0) * 2.0
            + is_spec.float() * 25.0
            + d_cc.clamp(max=25.0) * 0.40
            + oct_boost
        )
        # Skip WallWood slots in `bldg_tokens` (exact 1:1 parity with `live_neural_micro._select_top_buildings_v7`!)
        sel_elig = self.b_alive & (self.b_kind != BLDG_KIND_WALL)
        score = torch.where(sel_elig, score, torch.full_like(score, -1e6))
        score[:, 0] = -1e9  # Slot 0 is always CC explicitly
        top15 = score[:, 1:].topk(K_BLDG_V7 - 1, dim=-1).indices + 1  # [B, 15]
        cc_idx = torch.zeros((B, 1), dtype=torch.long, device=self.device)
        sel_idx = torch.cat([cc_idx, top15], dim=-1)  # [B, 16]
        sel_mask = torch.gather(sel_elig, 1, sel_idx)
        return sel_idx, sel_mask

    def get_obs(self) -> Dict[str, torch.Tensor]:
        if getattr(self, "_in_v7_reset", False):
            return {}
        B = self.B
        ue_delta = self.e_pos[:, None, :, :] - self.u_pos[:, :, None, :]
        ue_dist = torch.norm(ue_delta, dim=-1)

        # Strict Vanilla Fog-of-War (`WatchRange * map_vis_mul`: Civil=6.0, Ballista=12.0, CC=16.0!)
        e_present = self.e_alive & (self.e_delay_steps == 0)
        u_eff = self._unit_eff_specs()
        u_vis = u_eff[:, :, 9] * self.map_vis_mul[:, None]
        u_sees_e = (ue_dist <= u_vis.unsqueeze(-1)) & self.u_alive.unsqueeze(-1)
        be_dist = torch.norm(self.e_pos[:, None, :, :] - self.b_pos[:, :, None, :], dim=-1)
        b_vis = torch.where(
            self.b_kind == BLDG_KIND_CIVIL,
            torch.full_like(self.b_hp, 6.0),
            torch.where(self.b_kind == BLDG_KIND_BALLISTA, torch.full_like(self.b_hp, 12.0), torch.zeros_like(self.b_hp)),
        )
        b_vis[:, 0] = 16.0
        b_vis = b_vis * self.map_vis_mul[:, None]
        self._update_explored_grid(u_vis, b_vis)
        b_sees_e = (be_dist <= b_vis.unsqueeze(-1)) & self.b_alive.unsqueeze(-1) & (b_vis.unsqueeze(-1) > 0.1)
        e_watched = e_present & (u_sees_e.any(dim=1) | b_sees_e.any(dim=1))

        lsp_u_d = torch.norm(self.e_last_seen_pos[:, None, :, :] - self.u_pos[:, :, None, :], dim=-1)
        lsp_b_d = torch.norm(self.e_last_seen_pos[:, None, :, :] - self.b_pos[:, :, None, :], dim=-1)
        lsp_watched = (
            ((lsp_u_d <= u_vis.unsqueeze(-1)) & self.u_alive.unsqueeze(-1)).any(dim=1)
            | ((lsp_b_d <= b_vis.unsqueeze(-1)) & self.b_alive.unsqueeze(-1) & (b_vis.unsqueeze(-1) > 0.1)).any(dim=1)
        )
        stale_ghost = self.e_explored & (~e_watched) & lsp_watched
        self.e_explored = (self.e_explored & e_present & (~stale_ghost)) | e_watched
        self.e_last_seen_pos = torch.where(e_watched.unsqueeze(-1), self.e_pos, self.e_last_seen_pos)
        self.e_last_seen_awake = torch.where(e_watched, self.e_awake, torch.where(self.e_explored, self.e_last_seen_awake, torch.zeros_like(self.e_awake)))

        obs_e_pos = torch.where(e_watched.unsqueeze(-1), self.e_pos, self.e_last_seen_pos)
        obs_e_vel = torch.where(e_watched.unsqueeze(-1), self.e_vel, torch.zeros_like(self.e_vel))
        obs_e_awake = torch.where(e_watched, self.e_awake, self.e_last_seen_awake)
        obs_e_awake_tok = torch.where(self.e_type == 7, (self.e_hp / self.e_max_hp.clamp(min=1.0)) < 0.99, obs_e_awake)
        obs_ue_delta = obs_e_pos[:, None, :, :] - self.u_pos[:, :, None, :]
        obs_ue_dist = torch.norm(obs_ue_delta, dim=-1)
        obs_be_dist = torch.norm(obs_e_pos[:, None, :, :] - self.b_pos[:, :, None, :], dim=-1)

        b_vuln = self.b_alive & (self.b_kind != BLDG_KIND_TRAP_STAKES) & (self.b_kind != BLDG_KIND_PICKUP) & (self.b_kind != BLDG_KIND_WALL)
        e_min_b_d = torch.where(b_vuln[:, :, None], obs_be_dist, torch.full_like(obs_be_dist, 999.0)).min(dim=1).values
        gray_remembered = self.e_explored & (~e_watched) & ((self.e_type >= 5) | (e_min_b_d <= 14.0))
        e_vis = e_present & (e_watched | gray_remembered)
        self._last_e_vis = e_vis
        self._last_e_wat = e_watched
        self._last_obs_e_pos = obs_e_pos
        self._last_obs_e_awake = obs_e_awake

        # Distance to ANY mobile enemy (visible & true incl. black-fog sleepers for exact vanilla `HasNearEnemies >= 4.0c`!)
        e_vis_any_mob = e_vis & (self.e_type != 7)
        b_min_any_vis_e_d = torch.where(e_vis_any_mob[:, None, :], obs_be_dist, torch.full_like(obs_be_dist, 999.0)).min(dim=-1).values
        self._last_b_min_any_vis_e_d = b_min_any_vis_e_d
        e_true_any_mob = e_present & (self.e_type != 7)
        b_min_true_mob_e_d = torch.where(e_true_any_mob[:, None, :], be_dist, torch.full_like(be_dist, 999.0)).min(dim=-1).values
        self._last_b_min_true_mob_e_d = b_min_true_mob_e_d

        # Awake-enemy building threat sensor (1:1 with C# `senseHalo.bldgApproach`: civil+CC ONLY, unwatched approaching/locked!):
        b_civ_halo = self.b_alive & (self.b_kind == BLDG_KIND_CIVIL)
        be_vec_halo = self.b_pos[:, :, None, :] - self.e_pos[:, None, :, :]  # [B, B_MAX, E_MAX, 2]
        e_vel_spd2 = (self.e_vel * self.e_vel).sum(dim=-1)
        e_approaching_b = (self.e_tgt_kind[:, None, :] > 0) | ((e_vel_spd2[:, None, :] > 0.04) & ((self.e_vel[:, None, :, :] * be_vec_halo).sum(dim=-1) > 0.0))
        b_halo_hit = b_civ_halo[:, :, None] & (e_present & (self.e_type != 7) & self.e_awake)[:, None, :] & (~e_watched[:, None, :]) & (be_dist <= 8.5) & e_approaching_b
        e_vis_active_bldg = e_vis & (self.e_type != 7) & (obs_e_awake | (e_watched & (e_min_b_d <= 4.8)))
        b_min_vis_e_d = torch.where(e_vis_active_bldg[:, None, :], obs_be_dist, torch.full_like(obs_be_dist, 999.0)).min(dim=-1).values
        b_halo_min_d = torch.where(b_halo_hit, be_dist, torch.full_like(be_dist, 999.0)).min(dim=-1).values
        b_min_vis_e_d = torch.minimum(b_min_vis_e_d, b_halo_min_d)
        global_min_e_b = torch.where(b_vuln, b_min_vis_e_d, torch.full_like(b_min_vis_e_d, 999.0)).min(dim=-1).values

        # Steeper pre-contact threat ramp inside 8.5c so unguarded approaching threats trigger intercept BEFORE first bite!
        near_ramp_b = ((8.5 - b_min_vis_e_d).clamp(min=0.0) / 8.5) ** 2
        b_threat = torch.where(
            b_vuln,
            (16.0 - b_min_vis_e_d).clamp(min=0.0) / 16.0 + 0.85 * near_ramp_b + self.b_under_atk * 1.5,
            torch.full_like(b_min_vis_e_d, -1.0),
        )
        # Per-unit deconflicted obstacle-aware alert (`v10f`, 1:1 with `live_neural_micro.py` 2D path field):
        # Account for solid rock/lake detours (`obs_circles`) so a unit on the far side of a mountain ridge does NOT
        # look artificially close (`6.6c` across rock vs `14c` detour!) or steal defense coverage from open-ground allies.
        ub_vec_al = self.b_pos[:, None, :, :] - self.u_pos[:, :, None, :]  # [B, U, B_MAX, 2]
        ub_d_al = torch.norm(ub_vec_al, dim=-1)  # [B, U, B_MAX]
        ub_d_eff = ub_d_al.clone()
        ub_d2_al = (ub_d_al * ub_d_al).clamp(min=1e-4)
        for o_i in range(O_MAX):
            oc_xy = self.obs_circles[:, o_i, :2][:, None, None, :]  # [B, 1, 1, 2]
            oc_r = self.obs_circles[:, o_i, 2][:, None, None]  # [B, 1, 1]
            u_to_c = oc_xy - self.u_pos[:, :, None, :]
            t_proj = ((u_to_c * ub_vec_al).sum(dim=-1) / ub_d2_al).clamp(0.0, 1.0)
            cl_pt = self.u_pos[:, :, None, :] + t_proj.unsqueeze(-1) * ub_vec_al
            perp_d = torch.norm(oc_xy - cl_pt, dim=-1)
            hit_o = (oc_r > 0.3) & (t_proj > 0.05) & (t_proj < 0.95) & (perp_d < (oc_r + 0.45))
            ub_d_eff = ub_d_eff + torch.where(hit_o, 2.4 * (oc_r + 0.65 - perp_d).clamp(min=0.0), torch.zeros_like(ub_d_eff))
        eye_u_al = torch.eye(U_MAX, dtype=torch.bool, device=self.device)[None, :, :, None]
        other_u_al = self.u_alive[:, None, :, None] & (~eye_u_al)  # [B, U_i, U_j, 1]
        closer_or_guard_j = (
            (ub_d_eff[:, None, :, :] < (ub_d_eff[:, :, None, :] - 0.75))
            | (ub_d_eff[:, None, :, :] <= 6.5)
        ) & other_u_al
        other_cov_ib = closer_or_guard_j.float().sum(dim=2)  # [B, U, B_MAX]
        b_thr_exp = b_threat[:, None, :].expand(-1, U_MAX, -1)
        eff_b_thr_u = torch.where(
            b_thr_exp > 0.0,
            b_thr_exp / (1.0 + 1.15 * other_cov_ib) - 0.008 * ub_d_eff,
            b_thr_exp,
        )
        top_b_idx_u = eff_b_thr_u.argmax(dim=-1)  # [B, U]
        b_ar_u = torch.arange(B, device=self.device)[:, None].expand(-1, U_MAX)
        alert_pos_u = self.b_pos[b_ar_u, top_b_idx_u]  # [B, U, 2]
        alert_eff_d_u = ub_d_eff[b_ar_u, torch.arange(U_MAX, device=self.device)[None, :], top_b_idx_u]  # [B, U]
        alert_urg_u = b_threat[b_ar_u, top_b_idx_u].clamp(0.0, 2.0) / 2.0  # [B, U]
        u_to_alert_u = torch.norm(self.u_pos[:, None, :, :] - alert_pos_u[:, :, None, :], dim=-1)  # [B, U_i, U_j]
        allies_near_alert_u = ((u_to_alert_u <= 8.5) & self.u_alive[:, None, :]).float().sum(dim=-1)  # [B, U]

        # Refresh exact 3x3 macro-cell neighborhood peak `LayerActivity` per unit (matches ControlServer.cs 1:1!)
        la_grid_obs = self.layer_activity.float().view(B, 1, NOISE_GRID_N, NOISE_GRID_N)
        la_3x3_obs = F.max_pool2d(la_grid_obs, kernel_size=3, stride=1, padding=1).view(B, NOISE_CELLS)
        ux_go = (self.u_pos[:, :, 0].long() >> 2).clamp(0, NOISE_GRID_N - 1)
        uy_go = (self.u_pos[:, :, 1].long() >> 2).clamp(0, NOISE_GRID_N - 1)
        self.u_noise = torch.where(self.u_alive, torch.gather(la_3x3_obs, 1, uy_go * NOISE_GRID_N + ux_go), torch.zeros_like(self.u_noise))

        # --- 1. Self Feat `[B, U, 55]` (0..3=R/So/Sn/Th, 52=Lucifer, 53=Titan, 54=is_veteran!) ---
        sf = torch.zeros((B, U_MAX, SELF_FEAT_V7_DIM), dtype=torch.float32, device=self.device)
        is_base4 = self.u_type < 4
        sf.scatter_(2, self.u_type.clamp(0, 3).unsqueeze(-1), is_base4.float().unsqueeze(-1))
        sf[:, :, 52] = (self.u_type == 4).float()
        sf[:, :, 53] = (self.u_type == 5).float()
        sf[:, :, 54] = self.u_is_veteran.float()
        sf[:, :, 4] = (self.u_hp / self.u_max_hp.clamp(min=1.0)).clamp(0.0, 1.0)
        u_windup_req = u_eff[:, :, 5].clamp(min=0.05)
        u_cd_req = u_eff[:, :, 6].clamp(min=0.05)
        sf[:, :, 5] = (self.u_windup / u_windup_req).clamp(0.0, 1.0)
        sf[:, :, 6] = (self.u_cd / u_cd_req).clamp(0.0, 1.0)
        sf[:, :, 7] = self.u_prio.float()
        sf[:, :, 8] = self.u_alive.float()

        rel_cc = torch.tensor(CC_POS, device=self.device)[None, None, :] - self.u_pos
        sf[:, :, 9] = (torch.norm(rel_cc, dim=-1) / 28.0).clamp(0.0, 1.5)
        sf[:, :, 10] = (rel_cc[:, :, 0] / 28.0).clamp(-1.5, 1.5)
        sf[:, :, 11] = (rel_cc[:, :, 1] / 28.0).clamp(-1.5, 1.5)
        sf[:, :, 12] = (self.u_noise / 30.0).clamp(0.0, 2.0)
        sf[:, :, 13:29] = self._compute_16ray_passability(u_vis, b_vis)

        cust_m = self._u_goal_custom.unsqueeze(-1)
        eff_gt = torch.where(cust_m, self.u_goal_type, self.goal_type[:, None].expand(-1, U_MAX))
        eff_gp = torch.where(cust_m.unsqueeze(-1), self.u_goal_pos, self.goal_pos[:, None, :].expand(-1, U_MAX, -1))
        eff_gu = torch.where(cust_m, self.u_goal_urg, self.macro_urgency[:, None].expand(-1, U_MAX))
        sf.scatter_(2, (29 + eff_gt).unsqueeze(-1), 1.0)  # 29..32
        rel_goal = eff_gp - self.u_pos
        sf[:, :, 33] = (rel_goal[:, :, 0] / 28.0).clamp(-1.5, 1.5)
        sf[:, :, 34] = (rel_goal[:, :, 1] / 28.0).clamp(-1.5, 1.5)
        sf[:, :, 35] = (torch.norm(rel_goal, dim=-1) / 28.0).clamp(0.0, 1.5)
        sf[:, :, 36] = eff_gu

        rel_al = alert_pos_u - self.u_pos
        # Deflect `rel_al` tangentially around any blocking rock/lake circle so Micro steers smoothly around
        # mountain ridges instead of walking straight into rock corners (`DS22` ridge fix, 1:1 with live BFS!)
        rel_al_d = torch.norm(rel_al, dim=-1).clamp(min=1e-4)
        rel_al_d2 = (rel_al_d * rel_al_d).clamp(min=1e-4)
        for o_i in range(O_MAX):
            oc_xy = self.obs_circles[:, o_i, :2][:, None, :]  # [B, 1, 2]
            oc_r = self.obs_circles[:, o_i, 2][:, None]  # [B, 1]
            u_to_c = oc_xy - self.u_pos
            t_p = ((u_to_c * rel_al).sum(dim=-1) / rel_al_d2).clamp(0.0, 1.0)
            cl_p = self.u_pos + t_p.unsqueeze(-1) * rel_al
            perp_v = cl_p - oc_xy
            perp_d = torch.norm(perp_v, dim=-1)
            hit_o = (oc_r > 0.3) & (t_p > 0.05) & (t_p < 0.95) & (perp_d < (oc_r + 0.45))
            if hit_o.any():
                # Choose shorter tangent waypoint around the blocking obstacle
                dir_u = rel_al / rel_al_d.unsqueeze(-1)
                side_perp = torch.stack([-dir_u[..., 1], dir_u[..., 0]], dim=-1)
                side_sign = torch.where((perp_v * side_perp).sum(dim=-1, keepdim=True) >= 0.0, torch.ones_like(t_p.unsqueeze(-1)), -torch.ones_like(t_p.unsqueeze(-1)))
                wp = oc_xy + side_perp * side_sign * (oc_r.unsqueeze(-1) + 1.2)
                wp_vec = wp - self.u_pos
                wp_dir = wp_vec / torch.norm(wp_vec, dim=-1, keepdim=True).clamp(min=1e-4)
                rel_al = torch.where(hit_o.unsqueeze(-1), wp_dir * alert_eff_d_u.unsqueeze(-1), rel_al)
        sf[:, :, 37] = (rel_al[:, :, 0] / 28.0).clamp(-1.5, 1.5)
        sf[:, :, 38] = (rel_al[:, :, 1] / 28.0).clamp(-1.5, 1.5)
        sf[:, :, 39] = alert_urg_u
        sf[:, :, 40] = (allies_near_alert_u / 6.0).clamp(0.0, 2.0)

        alive_u_cnt = self.u_alive.float().sum(dim=-1)
        vis_awake_e_cnt = (e_vis & obs_e_awake & (self.e_type != 7)).float().sum(dim=-1)
        vis_sleep_e_cnt = (e_vis & (~obs_e_awake) & (self.e_type != 7)).float().sum(dim=-1)
        sf[:, :, 41] = (alive_u_cnt / self.u_init_cnt.clamp(min=1.0)).clamp(0.0, 1.0)[:, None]
        sf[:, :, 42] = (vis_awake_e_cnt / 30.0).clamp(0.0, 1.5)[:, None]
        sf[:, :, 43] = self.is_wave[:, None]
        sf[:, :, 44] = (self.map_noise_mul / 2.0)[:, None]
        sf[:, :, 45] = (global_min_e_b / 20.0).clamp(0.0, 1.5)[:, None]
        sf[:, :, 46] = self.wave_dir[:, 0:1]
        sf[:, :, 47] = self.wave_dir[:, 1:2]
        sf[:, :, 48] = self.wave_has_dir[:, None]
        sf[:, :, 49] = self.wave_countdown[:, None]
        sf[:, :, 50] = (vis_sleep_e_cnt / 35.0).clamp(0.0, 1.5)[:, None]

        # MARGINAL acoustic "next-shot noise wake impact" (`sf[:, :, 51]`):
        # Exact per-zombie `[0, 1]` clamped marginal delta `max(0, min(1, (la+shot)*k) - min(1, la*k))` across
        # visible sleepers + dark-fog acoustic halo (`<= min(26.0, hearR)`), 1:1 with C# `unitAcousticExpectedWakes`!
        u_shot_n_obs = u_eff[:, :, 7]
        la_cur_obs = self.u_noise
        la_next_obs = self.u_noise + u_shot_n_obs  # [B, U]
        e_slp_vis_obs = e_vis & (~obs_e_awake_tok)
        e_slp_true_obs = e_present & (~torch.where(self.e_type == 7, (self.e_hp / self.e_max_hp.clamp(min=1.0)) < 0.99, self.e_awake))
        e_hear_r_obs = self.e_specs[self.e_type, 4] * self.map_vis_mul[:, None] * 4.0
        e_hear_halo_obs = torch.minimum(e_hear_r_obs, torch.full_like(e_hear_r_obs, 26.0))
        e_alpha_obs = self.e_specs[self.e_type, 5]
        eff_nm_obs = torch.where(self.e_type == 7, torch.ones_like(e_alpha_obs), self.map_noise_mul[:, None])
        e_risk_w = torch.where(
            (self.e_type == 5) | (self.e_type == 7),
            torch.full_like(e_alpha_obs, 5.0),
            torch.where(
                self.e_type == 6,
                torch.zeros_like(e_alpha_obs),
                torch.where(self.e_type == 0, torch.ones_like(e_alpha_obs), torch.full_like(e_alpha_obs, 1.5)),
            ),
        )
        in_vis_h = e_slp_vis_obs[:, None, :] & (obs_ue_dist <= e_hear_r_obs[:, None, :])
        in_dark_h = e_slp_true_obs[:, None, :] & (~e_vis[:, None, :]) & (ue_dist <= e_hear_halo_obs[:, None, :])
        d2_vis_h = (obs_ue_dist * obs_ue_dist).clamp(min=1.0)
        coef_vis = (20.0 * e_alpha_obs[:, None, :] * eff_nm_obs[:, None, :]) / (100.0 * d2_vis_h)
        dp_vis = ((la_next_obs[:, :, None] * coef_vis).clamp(0.0, 1.0) - (la_cur_obs[:, :, None] * coef_vis).clamp(0.0, 1.0)).clamp(min=0.0)
        d2_dark_h = (ue_dist * ue_dist).clamp(min=1.0)
        coef_dark = (20.0 * e_alpha_obs[:, None, :] * eff_nm_obs[:, None, :]) / (100.0 * d2_dark_h)
        dp_dark = ((la_next_obs[:, :, None] * coef_dark).clamp(0.0, 1.0) - (la_cur_obs[:, :, None] * coef_dark).clamp(0.0, 1.0)).clamp(min=0.0)
        exp_wakes_next = (
            torch.where(in_vis_h, dp_vis * e_risk_w[:, None, :], torch.zeros_like(dp_vis)).sum(dim=-1)
            + torch.where(in_dark_h, dp_dark * e_risk_w[:, None, :], torch.zeros_like(dp_dark)).sum(dim=-1)
        )
        sf[:, :, 51] = (torch.log1p(exp_wakes_next * 4.0) / 2.5).clamp(0.0, 1.5)

        # --- 2. Hybrid Top-16 Visible Enemy Tokens `[B, U, 16, 14]` ---
        d_vis_u = torch.where(e_vis[:, None, :], obs_ue_dist, torch.full_like(obs_ue_dist, 1e4))
        near8_d, near8_i = d_vis_u.topk(8, dim=-1, largest=False)

        is_in_near8 = torch.zeros((B, U_MAX, E_MAX), dtype=torch.bool, device=self.device)
        is_in_near8.scatter_(2, near8_i, True)
        is_haz_e = e_vis & (self.e_type >= 5)
        haz_d_u = torch.where(is_haz_e[:, None, :] & (~is_in_near8), obs_ue_dist, torch.full_like(obs_ue_dist, 1e4))
        haz2_d, haz2_i = haz_d_u.topk(2, dim=-1, largest=False)
        haz2_valid = haz2_d < 900.0

        is_taken10 = is_in_near8.clone()
        is_taken10.scatter_(2, haz2_i, is_taken10.gather(2, haz2_i) | haz2_valid)
        base_thr_score = torch.where(
            e_vis & (self.e_type != 7),
            e_min_b_d - torch.where(obs_e_awake, torch.full_like(e_min_b_d, 4.0), torch.zeros_like(e_min_b_d)),
            torch.where(e_vis, e_min_b_d + 25.0, torch.full_like(e_min_b_d, 1e4)),
        )
        thr_cand = torch.where(~is_taken10, base_thr_score[:, None, :].expand(-1, U_MAX, -1), torch.full_like(obs_ue_dist, 1e4))
        thr8_d, thr8_i = thr_cand.topk(8, dim=-1, largest=False)
        top_ei = torch.cat([near8_i, thr8_i[:, :, :6], torch.where(haz2_valid, haz2_i, thr8_i[:, :, 6:8])], dim=-1)
        b_idx_e = torch.arange(B, device=self.device)[:, None, None].expand(-1, U_MAX, K_ENEMY)
        top_e_vis = e_vis[b_idx_e, top_ei]
        top_e_d = torch.gather(obs_ue_dist, 2, top_ei)
        e_mask = top_e_vis & (top_e_d < 900.0)
        # Physical blind-corner LOS dropout (`train_only` when `self.randomize_dt` is True):
        # On 12% of training steps where a building is actively under attack (`b_under_atk > 0.35`),
        # drop `e_mask` while keeping `b_under_atk` & `alert_urg` intact so the policy learns to
        # dispatch `AttackMove` to occluded bitten buildings even when `mE == 0`!
        if self.randomize_dt:
            any_b_uatk = (self.b_alive & (self.b_under_atk > 0.35)).any(dim=1)
            occ_drop = any_b_uatk & (self._rand((B,)) < 0.12)
            if occ_drop.any():
                e_mask = torch.where(occ_drop[:, None, None], torch.zeros_like(e_mask), e_mask)
        self._last_top_ei = top_ei
        self._last_e_mask = e_mask

        top_e_pos = obs_e_pos[b_idx_e, top_ei]
        top_e_rel = top_e_pos - self.u_pos[:, :, None, :]
        top_e_type = self.e_type[b_idx_e, top_ei]
        top_e_hp_r = (self.e_hp[b_idx_e, top_ei] / self.e_max_hp[b_idx_e, top_ei].clamp(min=1.0)).clamp(0.0, 1.0)
        top_e_aw = obs_e_awake_tok[b_idx_e, top_ei].float()
        top_e_wat = e_watched[b_idx_e, top_ei].float()
        top_e_rank = self.e_specs[top_e_type, 6] / 10.0
        top_e_vel = obs_e_vel[b_idx_e, top_ei]
        top_e_bd = e_min_b_d[b_idx_e, top_ei]

        allies_closer_all = (
            (obs_ue_dist[:, None, :, :] < (obs_ue_dist[:, :, None, :] - 0.75))
            & self.u_alive[:, None, :, None]
        ).float().sum(dim=2)
        top_allies_closer = torch.gather(allies_closer_all, 2, top_ei)

        # Real target lock (`e_tgt_kind`: 0=none/noise-walking, 1=locked unit, 2=locked building) — 1:1 with live `BData.TargetEntityRef`!
        u_ar = torch.arange(U_MAX, device=self.device)[None, :, None]
        top_e_tk = self.e_tgt_kind[b_idx_e, top_ei]
        top_e_ti = self.e_tgt_idx[b_idx_e, top_ei]
        top_e_is_mob = top_e_type != 7
        top_e_tgt_me = (
            e_watched[b_idx_e, top_ei]
            & top_e_is_mob
            & (top_e_tk == 1)
            & (top_e_ti == u_ar)
        ).float()
        top_e_tgt_bldg = (
            e_watched[b_idx_e, top_ei]
            & top_e_is_mob
            & (top_e_tk == 2)
        ).float()

        e_tok = torch.zeros((B, U_MAX, K_ENEMY, ENEMY_FEAT_V7_DIM), dtype=torch.float32, device=self.device)
        e_tok[:, :, :, 0] = (top_e_rel[:, :, :, 0] / 24.0).clamp(-1.5, 1.5)
        e_tok[:, :, :, 1] = (top_e_rel[:, :, :, 1] / 24.0).clamp(-1.5, 1.5)
        e_tok[:, :, :, 2] = (top_e_d / 24.0).clamp(0.0, 1.5)
        e_tok[:, :, :, 3] = top_e_type.float() / 7.0
        e_tok[:, :, :, 4] = top_e_hp_r
        e_tok[:, :, :, 5] = top_e_aw
        e_tok[:, :, :, 6] = top_e_wat
        e_tok[:, :, :, 7] = top_e_rank
        e_tok[:, :, :, 8] = (top_e_vel[:, :, :, 0] / 5.0).clamp(-1.5, 1.5)
        e_tok[:, :, :, 9] = (top_e_vel[:, :, :, 1] / 5.0).clamp(-1.5, 1.5)
        e_tok[:, :, :, 10] = (top_e_bd / 20.0).clamp(0.0, 1.5)
        e_tok[:, :, :, 11] = (top_allies_closer / 4.0).clamp(0.0, 1.5)
        e_tok[:, :, :, 12] = top_e_tgt_me
        e_tok[:, :, :, 13] = top_e_tgt_bldg
        e_tok = e_tok * e_mask.unsqueeze(-1).float()

        # --- 3. Parallel-Coordination Ally Tokens `[B, U, 8, 12]` ---
        uu_delta = self.u_pos[:, None, :, :] - self.u_pos[:, :, None, :]
        uu_dist = torch.norm(uu_delta, dim=-1)
        eye_u = torch.eye(U_MAX, dtype=torch.bool, device=self.device)[None, :, :]
        d_ally = torch.where(self.u_alive[:, None, :] & (~eye_u), uu_dist, torch.full_like(uu_dist, 1e4))
        top_ad, top_ai = d_ally.topk(K_ALLY, dim=-1, largest=False)
        a_mask = top_ad < 900.0

        b_idx_a = torch.arange(B, device=self.device)[:, None, None].expand(-1, U_MAX, K_ALLY)
        top_a_pos = self.u_pos[b_idx_a, top_ai]
        top_a_rel = top_a_pos - self.u_pos[:, :, None, :]
        top_a_cmd_rel = self.u_cmd_target[b_idx_a, top_ai] - top_a_pos
        a_tok = torch.zeros((B, U_MAX, K_ALLY, ALLY_FEAT_V7_DIM), dtype=torch.float32, device=self.device)
        a_tok[:, :, :, 0] = (top_a_rel[:, :, :, 0] / 24.0).clamp(-1.5, 1.5)
        a_tok[:, :, :, 1] = (top_a_rel[:, :, :, 1] / 24.0).clamp(-1.5, 1.5)
        a_tok[:, :, :, 2] = (top_ad / 24.0).clamp(0.0, 1.5)
        a_tok[:, :, :, 3] = self.u_type[b_idx_a, top_ai].float() / float(NUM_UNIT_TYPES_V7 - 1)
        a_tok[:, :, :, 4] = (self.u_hp[b_idx_a, top_ai] / self.u_max_hp[b_idx_a, top_ai].clamp(min=1.0)).clamp(0.0, 1.0)
        a_tok[:, :, :, 5] = self.u_prio[b_idx_a, top_ai].float()
        a_tok[:, :, :, 6] = 1.0
        a_tok[:, :, :, 7] = (self.u_noise[b_idx_a, top_ai] / 15.0).clamp(0.0, 1.5)
        a_tok[:, :, :, 8] = (top_a_cmd_rel[:, :, :, 0] / 24.0).clamp(-1.5, 1.5)
        a_tok[:, :, :, 9] = (top_a_cmd_rel[:, :, :, 1] / 24.0).clamp(-1.5, 1.5)
        a_tok[:, :, :, 10] = self.u_cmd_kind[b_idx_a, top_ai].float() / 3.0
        a_tok[:, :, :, 11] = self.u_in_combat[b_idx_a, top_ai]
        a_tok = a_tok * a_mask.unsqueeze(-1).float()

        # --- 4. Pure Objective `K_BLDG_V7 = 16` Building Tokens `[B, U, 16, 8]` ---
        sel_b_idx, sel_b_mask = self._select_bldg_tokens_v7(b_min_vis_e_d)
        self._last_b_tok_idx = sel_b_idx
        self._last_b_tok_mask = sel_b_mask
        b_ar = torch.arange(B, device=self.device)[:, None].expand(-1, K_BLDG_V7)
        sel_b_pos = self.b_pos[b_ar, sel_b_idx]          # [B, 16, 2]
        sel_b_hp = self.b_hp[b_ar, sel_b_idx]
        sel_b_mhp = self.b_max_hp[b_ar, sel_b_idx]
        sel_b_def = self.b_def_hp[b_ar, sel_b_idx]
        sel_b_def_floor = (sel_b_mhp - sel_b_def).clamp(min=0.0)
        sel_b_ua = self.b_under_atk[b_ar, sel_b_idx]
        sel_b_kind = self.b_kind[b_ar, sel_b_idx]
        sel_b_ed = b_min_vis_e_d[b_ar, sel_b_idx]

        ub_rel = sel_b_pos[:, None, :, :] - self.u_pos[:, :, None, :]  # [B, U, 16, 2]
        ub_dist = torch.norm(ub_rel, dim=-1)                           # [B, U, 16]
        # Intent-aware parallel coverage: count alive allies physically within 7.5c OR heading to a target within 6.5c!
        u_tgt_b_d = torch.norm(sel_b_pos[:, None, :, :] - self.u_cmd_target[:, :, None, :], dim=-1)
        u_heading_b = (self.u_cmd_kind > 0).unsqueeze(-1) & (u_tgt_b_d <= 6.5)
        allies_guarding_b = (((ub_dist <= 7.5) | u_heading_b) & self.u_alive.unsqueeze(-1)).float().sum(dim=1)  # [B, 16]
        b_tok = torch.zeros((B, U_MAX, K_BLDG_V7, BLDG_FEAT_V7_DIM), dtype=torch.float32, device=self.device)
        b_tok[:, :, :, 0] = (ub_rel[:, :, :, 0] / 24.0).clamp(-1.5, 1.5)
        b_tok[:, :, :, 1] = (ub_rel[:, :, :, 1] / 24.0).clamp(-1.5, 1.5)
        b_tok[:, :, :, 2] = (ub_dist / 24.0).clamp(0.0, 1.5)
        # Exact vanilla remaining `DeffensesLife` ratio (`1.0` full -> `0.0` at exact infection threshold, ZERO 0.75 cliff!)
        b_tok[:, :, :, 3] = ((sel_b_hp - sel_b_def_floor) / sel_b_def.clamp(min=1.0)).clamp(0.0, 1.0)[:, None, :]
        b_tok[:, :, :, 4] = sel_b_ua[:, None, :]
        kind_code = torch.where(
            sel_b_kind == BLDG_KIND_TRAP_STAKES,
            torch.full_like(sel_b_hp, -1.0),
            torch.where(
                sel_b_kind == BLDG_KIND_BALLISTA,
                torch.full_like(sel_b_hp, 0.5),
                torch.where(sel_b_kind == BLDG_KIND_PICKUP, torch.full_like(sel_b_hp, -0.5), torch.zeros_like(sel_b_hp)),
            ),
        )
        kind_code[:, 0] = 1.0
        b_tok[:, :, :, 5] = kind_code[:, None, :]
        b_tok[:, :, :, 6] = (sel_b_ed / 20.0).clamp(0.0, 1.5)[:, None, :]
        b_tok[:, :, :, 7] = (allies_guarding_b / 3.0).clamp(0.0, 1.5)[:, None, :]
        b_mask = sel_b_mask[:, None, :].expand(-1, U_MAX, -1)
        b_tok = b_tok * b_mask.unsqueeze(-1).float()

        # --- 5. Per-Building Neural Triage Context `[B, 16, 7]` & Pure Vanilla Legality Mask `[B, 16, 3]` ---
        sel_b_true_ed = b_min_true_mob_e_d[b_ar, sel_b_idx]
        sel_b_wcd_s = self.b_wall_cd_s[b_ar, sel_b_idx]
        sel_is_civ = sel_b_mask & (sel_b_kind == BLDG_KIND_CIVIL) & (sel_b_idx > 0)
        sel_b_dcc = torch.norm(sel_b_pos - torch.tensor(CC_POS, device=self.device)[None, None, :], dim=-1)
        bb_d = torch.norm(sel_b_pos[:, :, None, :] - self.b_pos[:, None, :, :], dim=-1)
        b_civ_all_t = self.b_alive & (self.b_kind == BLDG_KIND_CIVIL)
        b_wall_all_t = self.b_alive & (self.b_kind == BLDG_KIND_WALL)
        sel_b_neigh = ((bb_d > 0.5) & (bb_d <= 5.5) & b_civ_all_t[:, None, :]).float().sum(dim=-1)
        sel_has_wall_35 = ((bb_d <= 3.5) & b_wall_all_t[:, None, :]).any(dim=-1)

        # Pure-physics intercept ETA margin `(zombie_eta_to_bldg - min_defender_eta_to_fire_range) / 5.0`
        be_act_d = torch.where(e_vis_active_bldg[:, None, :], obs_be_dist, torch.full_like(obs_be_dist, 999.0))  # [B, B_MAX, E_MAX]
        b_near_ed_all, b_near_ei_all = be_act_d.min(dim=-1)  # [B, B_MAX]
        sel_near_ei = b_near_ei_all[b_ar, sel_b_idx]  # [B, K_BLDG_V7]
        sel_near_epos = obs_e_pos[b_ar, sel_near_ei]  # [B, K_BLDG_V7, 2]
        sel_near_et = self.e_type[b_ar, sel_near_ei]
        sel_near_espd = (self.e_specs[sel_near_et, 1] * self.map_speed_mul[:, None]).clamp(min=0.35)
        z_eta = (sel_b_ed - 1.2).clamp(min=0.0) / sel_near_espd  # [B, K_BLDG_V7]
        u_to_ne_d = torch.norm(self.u_pos[:, :, None, :] - sel_near_epos[:, None, :, :], dim=-1)  # [B, U, K_BLDG_V7]
        u_spd_tr = (u_eff[:, :, 2] * self.map_speed_mul[:, None]).clamp(min=1.5)[:, :, None]
        u_rng_tr = u_eff[:, :, 3][:, :, None]
        u_eta_all = (u_to_ne_d - u_rng_tr).clamp(min=0.0) / u_spd_tr + self.u_cd[:, :, None]
        u_eta_all = torch.where(self.u_alive[:, :, None], u_eta_all, torch.full_like(u_eta_all, 12.0))
        min_def_eta = u_eta_all.min(dim=1).values  # [B, K_BLDG_V7]
        eta_margin = torch.where(sel_b_ed <= 20.0, ((z_eta - min_def_eta) / 5.0).clamp(-1.5, 1.5), torch.full_like(sel_b_ed, 1.5))
        self._last_triage_eta_margin = eta_margin

        # Exact vanilla `Structure.HasNearEnemies(4.0)` legality for BOTH `WallWood` (checked at candidate wall spot)
        # and `Destroy` (checked at building center, incl. fogged enemies — ZERO non-vanilla 8c/3.2c/ua masks!).
        wall_vec = torch.where(
            (sel_b_ed <= 24.0).unsqueeze(-1),
            sel_near_epos - sel_b_pos,
            sel_b_pos - torch.tensor(CC_POS, device=self.device)[None, None, :],
        )
        wall_n = torch.norm(wall_vec, dim=-1, keepdim=True).clamp(min=1e-4)
        cand_wall_xy = (sel_b_pos + (wall_vec / wall_n) * WALL_WOOD_OFFSET_C).clamp(2.0, ARENA_SIZE - 2.0)  # [B, 16, 2]
        w_e_d = torch.norm(cand_wall_xy[:, :, None, :] - self.e_pos[:, None, :, :], dim=-1)
        w_min_true_ed = torch.where(e_true_any_mob[:, None, :], w_e_d, torch.full_like(w_e_d, 999.0)).min(dim=-1).values
        w_b_d = torch.norm(cand_wall_xy[:, :, None, :] - self.b_pos[:, None, :, :], dim=-1)
        w_tile_free = ~((w_b_d < 0.95) & self.b_alive[:, None, :]).any(dim=-1)
        w_obs_free = torch.ones((B, K_BLDG_V7), dtype=torch.bool, device=self.device)
        for o_w in range(O_MAX):
            oc_w = self.obs_circles[:, o_w, :2][:, None, :]
            or_w = self.obs_circles[:, o_w, 2][:, None]
            w_obs_free = w_obs_free & ((or_w <= 0.2) | (torch.norm(cand_wall_xy - oc_w, dim=-1) >= (or_w + 0.5)))

        can_wall_econ = ((self.col_gold >= 10.0) & (self.col_wood >= 3.0))[:, None].expand(-1, K_BLDG_V7)
        wood_res_ok = (self.col_has_sawmill | (self.col_wood >= 13.0))[:, None].expand(-1, K_BLDG_V7)
        can_wall_legal = sel_is_civ & can_wall_econ & (sel_b_wcd_s <= 0.0) & w_tile_free & w_obs_free & (w_min_true_ed >= HAS_NEAR_ENEMIES_R)
        can_dem_legal = sel_is_civ & (sel_b_true_ed >= HAS_NEAR_ENEMIES_R)

        triage_ctx = torch.zeros((B, K_BLDG_V7, TRIAGE_CTX_DIM), dtype=torch.float32, device=self.device)
        triage_ctx[:, :, 0] = can_wall_legal.float()
        triage_ctx[:, :, 1] = can_dem_legal.float()
        triage_ctx[:, :, 2] = wood_res_ok.float()
        triage_ctx[:, :, 3] = (sel_b_dcc / 28.0).clamp(0.0, 1.5)
        triage_ctx[:, :, 4] = (sel_b_neigh / 4.0).clamp(0.0, 1.5)
        triage_ctx[:, :, 5] = sel_has_wall_35.float()
        triage_ctx[:, :, 6] = eta_margin
        triage_ctx = triage_ctx * sel_b_mask.unsqueeze(-1).float()

        triage_mask = torch.zeros((B, K_BLDG_V7, NUM_TRIAGE_ACT), dtype=torch.bool, device=self.device)
        triage_mask[:, :, TRIAGE_HOLD] = True
        triage_mask[:, :, TRIAGE_WALL] = can_wall_legal
        triage_mask[:, :, TRIAGE_DEMOLISH] = can_dem_legal
        self._last_triage_mask = triage_mask

        return {
            "self_feat": sf,
            "enemy_tokens": e_tok,
            "enemy_mask": e_mask,
            "ally_tokens": a_tok,
            "ally_mask": a_mask,
            "bldg_tokens": b_tok,
            "bldg_mask": b_mask,
            "triage_ctx": triage_ctx,
            "triage_mask": triage_mask,
            "unit_alive": self.u_alive.clone(),
        }

    def step_v7(
        self,
        cmd: torch.Tensor,
        move_dxdy: torch.Tensor,
        triage_act: torch.Tensor | None = None,
    ) -> Tuple[Dict[str, torch.Tensor], torch.Tensor, torch.Tensor, Dict[str, torch.Tensor]]:
        """Steps Micro v7 with 100% pure native TAB atomic commands + optional per-building neural triage `[B, 16]`."""
        B = self.B
        self.step_idx += 1

        # Exact Vanilla 30Hz Real-Second Clocks (ZERO `randomize_dt=True` 1.84x timer drift!)
        if self.randomize_dt:
            dt_step = 0.22 + self._rand((B,)) * 0.48  # Live 16x polling range [0.22s, 0.70s]
            u_pad_eff = float(0.35 + self._rand((1,)).item() * 0.10)
        else:
            dt_step = torch.full((B,), DT, dtype=torch.float32, device=self.device)
            u_pad_eff = 0.35
        dt_u = dt_step[:, None]
        dt_e = dt_step[:, None]
        dt_b = dt_step[:, None]
        self.sim_time_s = self.sim_time_s + dt_step
        self.b_wall_cd_s = (self.b_wall_cd_s - dt_b).clamp(min=0.0)
        self.b_wall_cd = torch.ceil(self.b_wall_cd_s / DT).long()

        # Countdown delayed arrivals
        has_delay = self.e_alive & (self.e_delay_steps > 0)
        if has_delay.any():
            self.e_delay_steps = torch.where(has_delay, self.e_delay_steps - 1, self.e_delay_steps)
            just_woke_delay = has_delay & (self.e_delay_steps == 0)
            self.e_awake = self.e_awake | just_woke_delay

        # Progressive colony expansion on S9 / S11 / S12
        due_b = (self.b_spawn_step > 0) & (self.b_spawn_step == self.step_idx[:, None]) & (~self.b_alive)
        if due_b.any():
            db_i, ds_i = torch.nonzero(due_b, as_tuple=True)
            for bi_g, sj_g in zip(db_i.tolist(), ds_i.tolist()):
                site_xy = self.b_pos[bi_g, sj_g]
                e_al_g = self.e_alive[bi_g] & (self.e_type[bi_g] != 7)
                if e_al_g.any():
                    min_ed_g = float(torch.norm(self.e_pos[bi_g, e_al_g] - site_xy.unsqueeze(0), dim=-1).min().item())
                    if min_ed_g < 8.5:
                        continue
                self.b_alive[bi_g, sj_g] = True
                self.b_ever_spawned[bi_g, sj_g] = True
                self.b_spawn_step[bi_g, sj_g] = 0

        # Exact Vanilla 2.0s `LayerActivity >>= 1` via float-second accumulator + 2.0s `b_under_atk` half-life!
        self.noise_decay_accum_s = self.noise_decay_accum_s + dt_step
        decay_due = self.noise_decay_accum_s >= 2.0
        if decay_due.any():
            self.layer_activity[decay_due] = torch.bitwise_right_shift(self.layer_activity[decay_due], 1)
            self.noise_decay_accum_s = torch.where(decay_due, self.noise_decay_accum_s - 2.0, self.noise_decay_accum_s)
        ua_decay = torch.pow(0.5, (dt_step / BLDG_UATK_HALFLIFE_S).clamp(max=4.0))[:, None]
        self.b_under_atk = torch.where(self.b_under_atk * ua_decay >= 0.10, self.b_under_atk * ua_decay, torch.zeros_like(self.b_under_atk))

        unit_rew = torch.zeros((B, U_MAX), dtype=torch.float32, device=self.device)
        team_rew = torch.zeros(B, dtype=torch.float32, device=self.device)
        # Per-building triage credit `[B, 16]` (eliminates arena-broadcast HOLD dilution across unthreatened slots!)
        triage_rew = torch.zeros((B, K_BLDG_V7), dtype=torch.float32, device=self.device)
        b_tok_idx_pre = self._last_b_tok_idx.clone()
        b_tok_mask_pre = self._last_b_tok_mask.clone()

        # 0. Per-Building Neural Triage Execution (`1=WallWood 10G+3W`, `2=Legal Preemptive Destroy >= 4.0c`)
        # Exact Vanilla `CBuildable` WallWood HP ramp: 80 HP start -> +22.857 HP/s over 14.0s to 400 HP!
        is_wall_al = self.b_alive & (self.b_kind == BLDG_KIND_WALL) & (self.b_hp < self.b_max_hp)
        if is_wall_al.any():
            self.b_hp = torch.where(is_wall_al, (self.b_hp + WALL_WOOD_BUILD_RATE_HPS * dt_b).clamp(max=self.b_max_hp), self.b_hp)

        if triage_act is not None:
            want_wall = (triage_act == TRIAGE_WALL) & self._last_triage_mask[:, :, TRIAGE_WALL]
            want_dem = (triage_act == TRIAGE_DEMOLISH) & self._last_triage_mask[:, :, TRIAGE_DEMOLISH]
            if want_wall.any():
                wb_ar, wsl_ar = torch.nonzero(want_wall, as_tuple=True)
                handled_wb: set[int] = set()
                for bi_w, sl_w in zip(wb_ar.tolist(), wsl_ar.tolist()):
                    if bi_w in handled_wb:
                        continue
                    b_slot = int(self._last_b_tok_idx[bi_w, sl_w].item())
                    if b_slot <= 0 or not bool(self.b_alive[bi_w, b_slot].item()):
                        continue
                    if float(self.col_gold[bi_w].item()) < 10.0 or float(self.col_wood[bi_w].item()) < 3.0:
                        continue
                    free_b = torch.nonzero(~self.b_alive[bi_w], as_tuple=False).squeeze(-1)
                    if int(free_b.numel()) == 0:
                        continue
                    src_xy = self.b_pos[bi_w, b_slot]
                    act_em = self.e_alive[bi_w] & self.e_awake[bi_w] & (self.e_type[bi_w] != 7)
                    if act_em.any():
                        d_ae = torch.norm(self.e_pos[bi_w, act_em] - src_xy.unsqueeze(0), dim=-1)
                        e_xy = self.e_pos[bi_w, act_em][d_ae.argmin()]
                        w_vec = e_xy - src_xy
                    else:
                        w_vec = src_xy - torch.tensor(CC_POS, device=self.device)
                    w_n = float(torch.norm(w_vec).item())
                    w_dir = (w_vec / max(1e-4, w_n)) if w_n > 1e-3 else torch.tensor([1.0, 0.0], device=self.device)
                    w_pos_c = (src_xy + w_dir * WALL_WOOD_OFFSET_C).clamp(2.0, ARENA_SIZE - 2.0)
                    # Re-check exact vanilla `Structure.HasNearEnemies(4.0)` at wall cell
                    any_mob_w = self.e_alive[bi_w] & (self.e_delay_steps[bi_w] == 0) & (self.e_type[bi_w] != 7)
                    if any_mob_w.any():
                        min_we = float(torch.norm(self.e_pos[bi_w, any_mob_w] - w_pos_c.unsqueeze(0), dim=-1).min().item())
                        if min_we < HAS_NEAR_ENEMIES_R:
                            continue
                    handled_wb.add(bi_w)
                    w_slot = int(free_b[0].item())
                    self.b_alive[bi_w, w_slot] = True
                    self.b_kind[bi_w, w_slot] = BLDG_KIND_WALL
                    self.b_pos[bi_w, w_slot] = w_pos_c
                    self.b_max_hp[bi_w, w_slot] = WALL_WOOD_MAX_HP
                    self.b_hp[bi_w, w_slot] = WALL_WOOD_START_HP
                    self.b_def_hp[bi_w, w_slot] = WALL_WOOD_MAX_HP
                    self.b_nhumans[bi_w, w_slot] = 0
                    self.b_under_atk[bi_w, w_slot] = 0.0
                    self.b_wall_cd_s[bi_w, b_slot] = 15.0  # matches live 15.0s per-building triage cooldown
                    self.col_gold[bi_w] -= 10.0
                    self.col_wood[bi_w] -= 3.0
                    self.ep_triage_walls[bi_w] += 1.0
                    team_rew[bi_w] -= 0.45
                    triage_rew[bi_w, sl_w] -= 0.45
                    if (not bool(self.col_has_sawmill[bi_w].item())) and float(self.col_wood[bi_w].item()) < 10.0:
                        self.ep_wood_locks[bi_w] += 1.0

            if want_dem.any():
                db_ar, dsl_ar = torch.nonzero(want_dem, as_tuple=True)
                handled_db: set[int] = set()
                for bi_d, sl_d in zip(db_ar.tolist(), dsl_ar.tolist()):
                    if bi_d in handled_db:
                        continue
                    b_slot = int(self._last_b_tok_idx[bi_d, sl_d].item())
                    if b_slot <= 0 or not bool(self.b_alive[bi_d, b_slot].item()):
                        continue
                    if int(self.b_kind[bi_d, b_slot].item()) != BLDG_KIND_CIVIL:
                        continue
                    # Exact vanilla `Structure.HasNearEnemies(4.0)` incl. fogged sleepers (no artificial ua check!)
                    if float(self._last_b_min_true_mob_e_d[bi_d, b_slot].item()) < HAS_NEAR_ENEMIES_R:
                        continue
                    handled_db.add(bi_d)
                    self.b_alive[bi_d, b_slot] = False
                    self.b_hp[bi_d, b_slot] = 0.0
                    self.ep_triage_demolishes[bi_d] += 1.0
                    team_rew[bi_d] -= 1.45
                    triage_rew[bi_d, sl_d] -= 1.45

        u_eff_s = self._unit_eff_specs()
        u_speed = u_eff_s[:, :, 2] * self.map_speed_mul[:, None]
        u_range = u_eff_s[:, :, 3]
        u_dmg = u_eff_s[:, :, 4]
        u_wind_req = u_eff_s[:, :, 5]
        u_cd_req = u_eff_s[:, :, 6]
        u_shot_noise = u_eff_s[:, :, 7]
        u_splash = u_eff_s[:, :, 8]
        u_armor = u_eff_s[:, :, 1]
        u_vfac = u_eff_s[:, :, 10]
        u_regen_fac = u_eff_s[:, :, 11]
        u_t_row = self.f_timings[self.u_type]
        u_load_req = torch.where(self.u_is_veteran, u_t_row[:, :, 2], u_t_row[:, :, 0])
        u_unload_req = torch.where(self.u_is_veteran, u_t_row[:, :, 3], u_t_row[:, :, 1])
        u_min_tgt_d = u_t_row[:, :, 4]
        u_min_spl_f = u_t_row[:, :, 5]
        u_vet_exp_req = u_t_row[:, :, 6]

        # 1. Target Priority Toggles (exact vanilla 4.0s live dedup in float seconds; ZERO windup cancel!)
        self.u_prio_cd_s = (self.u_prio_cd_s - dt_u).clamp(min=0.0)
        sw_strong = (cmd == CMD_SET_STRONGEST) & self.u_alive
        sw_near = (cmd == CMD_SET_NEAREST) & self.u_alive
        real_prio_sw = (sw_strong & (self.u_prio == 0)) | (sw_near & (self.u_prio == 1))
        self.u_prio_cd_s = torch.where(real_prio_sw, torch.full_like(self.u_prio_cd_s, 4.0), self.u_prio_cd_s)
        self.u_prio_cd = torch.ceil(self.u_prio_cd_s / DT).long()
        self.u_prio = torch.where(sw_strong, torch.ones_like(self.u_prio), self.u_prio)
        self.u_prio = torch.where(sw_near, torch.zeros_like(self.u_prio), self.u_prio)

        # 2. Pure Native TAB Movement & Target-Lock Resolution (ZERO fabricated `u_move_commit` or `18% lag_hold`!)
        e_present_step = self.e_alive & (self.e_delay_steps == 0)
        ue_delta = self.e_pos[:, None, :, :] - self.u_pos[:, :, None, :]
        ue_dist = torch.norm(ue_delta, dim=-1)
        # Thanatos (`u_type==3`) has `MinTargetDistance = 3.0c` for Rocket (`ExtraAttack`) & Melee (`1.5c`) below 3c!
        in_main_range = (ue_dist <= u_range.unsqueeze(-1)) & (ue_dist >= u_min_tgt_d.unsqueeze(-1)) & e_present_step[:, None, :]
        in_than_melee = (self.u_type == 3).unsqueeze(-1) & (ue_dist <= 1.5) & e_present_step[:, None, :]
        in_range = in_main_range | in_than_melee
        watched_mob_in_rng = in_range & self._last_e_wat[:, None, :] & (self.e_type[:, None, :] != 7)

        b_idx_u = torch.arange(B, device=self.device)[:, None].expand(-1, U_MAX)

        is_stop = (cmd == CMD_STOP) & self.u_alive
        is_move = (cmd == CMD_MOVE_TO) & self.u_alive
        is_atkm = (cmd == CMD_ATTACK_MOVE) & self.u_alive
        is_focus = (cmd >= CMD_FOCUS_ENEMY_0) & (cmd < NUM_CMD_V7) & self.u_alive

        self.ep_stop_cmds += is_stop.float().sum(dim=-1)
        self.ep_move_cmds += is_move.float().sum(dim=-1)
        self.ep_atkmove_cmds += is_atkm.float().sum(dim=-1)
        self.ep_focus_cmds += is_focus.float().sum(dim=-1)
        self.ep_ptr_enemy_acts += is_focus.float().sum(dim=-1)

        tgt_world = (self.u_pos + move_dxdy).clamp(2.0, ARENA_SIZE - 2.0)
        tgt_delta = tgt_world - self.u_pos
        tgt_dist = torch.norm(tgt_delta, dim=-1)
        self.ep_move_dist_sum += torch.where(is_move | is_atkm, tgt_dist, torch.zeros_like(tgt_dist)).sum(dim=-1)

        f_slot = (cmd - CMD_FOCUS_ENEMY_0).clamp(0, K_ENEMY - 1)
        f_ei = torch.gather(self._last_top_ei, 2, f_slot.unsqueeze(-1)).squeeze(-1)
        f_dist = torch.gather(ue_dist, 2, f_ei.unsqueeze(-1)).squeeze(-1)
        f_valid = (
            is_focus
            & torch.gather(self._last_e_mask, 2, f_slot.unsqueeze(-1)).squeeze(-1)
            & self.e_alive[b_idx_u, f_ei]
            & self._last_e_wat[b_idx_u, f_ei]
        )
        f_in_range = f_valid & (
            ((f_dist <= u_range) & (f_dist >= u_min_tgt_d))
            | ((self.u_type == 3) & (f_dist <= 1.5))
        )

        want_move = is_move & (tgt_dist > 0.35)
        want_atkm = is_atkm & (~watched_mob_in_rng.any(dim=-1)) & (tgt_dist > 0.35)
        want_focus_move = f_valid & (~f_in_range)
        wants_to_move = (want_move | want_atkm | want_focus_move) & self.u_alive

        # Exact Vanilla `ZXBehaviour` `TimeUnload` state machine:
        # A unit with its weapon loaded (`u_weapon_loaded == True`) MUST pay `TimeUnload` before moving!
        need_unload = wants_to_move & self.u_weapon_loaded
        unload_rem_before = (u_unload_req - self.u_unload_t).clamp(min=0.0)
        self.u_unload_t = torch.where(need_unload, self.u_unload_t + dt_u, torch.zeros_like(self.u_unload_t))
        finished_unload = need_unload & (self.u_unload_t >= u_unload_req)
        self.u_weapon_loaded = torch.where(finished_unload, torch.zeros_like(self.u_weapon_loaded), self.u_weapon_loaded)
        self.u_unload_t = torch.where(finished_unload, torch.zeros_like(self.u_unload_t), self.u_unload_t)
        # Effective move dt after paying any remaining unload time
        move_dt = torch.where(
            ~wants_to_move,
            torch.zeros_like(dt_u),
            torch.where(need_unload, (dt_u - unload_rem_before).clamp(min=0.0), dt_u),
        )
        moving = wants_to_move & (move_dt > 1e-5)

        # Exact 1:1 parity with `live_neural_micro.py:5192` + `_can_issue_unit_cmd`:
        # When firing at a watched enemy inside weapon range, live RPC dedup suppresses `Attack` resends for 0.55s
        # unconditionally and up to 2.0s unless `atk_tgt_shift > 5.0c` (preventing artificial `rad12 -> bin 3` collapse!).
        prev_cmd_was_atk = self.u_has_prev_cmd & (self.u_cmd_kind == 2)
        in_fire_rng_s = watched_mob_in_rng.any(dim=-1)
        atk_tgt_shift = torch.norm(tgt_world - self.u_cmd_target, dim=-1)
        dt_since_atk = self.sim_time_s[:, None] - self.u_last_atk_cmd_t
        atk_rpc_sent = is_atkm & (
            (~prev_cmd_was_atk)
            | (
                (dt_since_atk >= 0.55)
                & torch.where(
                    in_fire_rng_s,
                    (atk_tgt_shift > 5.0) | (dt_since_atk >= 2.0),
                    (atk_tgt_shift > 1.5) | (dt_since_atk >= 0.75),
                )
            )
        )
        atkm_spam_reset = atk_rpc_sent & (~wants_to_move) & in_fire_rng_s & prev_cmd_was_atk & (self.u_windup > 0.05)
        self.u_last_atk_cmd_t = torch.where(atk_rpc_sent, self.sim_time_s[:, None], self.u_last_atk_cmd_t)

        focus_xy = self._last_obs_e_pos[b_idx_u, f_ei]
        self.u_cmd_kind = torch.where(
            is_move,
            torch.ones_like(self.u_cmd_kind),
            torch.where(
                is_atkm,
                torch.full_like(self.u_cmd_kind, 2),
                torch.where(f_valid, torch.full_like(self.u_cmd_kind, 3), torch.zeros_like(self.u_cmd_kind)),
            ),
        )
        self.u_cmd_target = torch.where(
            (is_move | is_atkm).unsqueeze(-1),
            tgt_world,
            torch.where(f_valid.unsqueeze(-1), focus_xy, self.u_pos),
        )
        self.u_has_prev_cmd = self.u_alive.clone()

        canceled_windup = (wants_to_move & (self.u_windup > 0.15)) | atkm_spam_reset
        self.ep_windup_cancels += canceled_windup.float().sum(dim=-1)
        self.u_windup = torch.where(wants_to_move | atkm_spam_reset, torch.zeros_like(self.u_windup), self.u_windup)
        self.u_load_t = torch.where(wants_to_move | atkm_spam_reset, torch.zeros_like(self.u_load_t), self.u_load_t)

        tgt_dir = tgt_delta / tgt_dist.unsqueeze(-1).clamp(min=1e-4)
        f_vec = focus_xy - self.u_pos
        f_dir = f_vec / torch.norm(f_vec, dim=-1, keepdim=True).clamp(min=1e-4)
        move_dir = torch.where(want_focus_move.unsqueeze(-1), f_dir, tgt_dir)
        max_step = u_speed * move_dt
        eff_step = torch.where(want_move | want_atkm, torch.minimum(max_step, tgt_dist), max_step)

        u_pos_prev = self.u_pos.clone()
        self.u_pos = torch.where(
            moving.unsqueeze(-1),
            self._push_out_of_obstacles(self.u_pos + move_dir * eff_step.unsqueeze(-1), pad=u_pad_eff, include_buildings=True),
            self.u_pos,
        )

        # Pure telemetry only (obstacle grinding & outward fog kiting — zero artificial step penalties!)
        u_disp = torch.norm(self.u_pos - u_pos_prev, dim=-1)
        is_grinding = moving & (~in_range.any(dim=-1)) & (u_disp < 0.12)
        self.u_stuck_steps = torch.where(is_grinding, self.u_stuck_steps + 1, torch.zeros_like(self.u_stuck_steps))
        stuck_pen = is_grinding & (self.u_stuck_steps >= 4)
        self.ep_stuck_steps += stuck_pen.float().sum(dim=-1)

        if (is_move & self.u_alive).any():
            probe_pt = (u_pos_prev + move_dir * 10.5).clamp(1.0, ARENA_SIZE - 1.0)
            px_g = (probe_pt[..., 0].long() >> 2).clamp(0, NOISE_GRID_N - 1)
            py_g = (probe_pt[..., 1].long() >> 2).clamp(0, NOISE_GRID_N - 1)
            p_exp = self.explored_grid.gather(1, py_g * NOISE_GRID_N + px_g)
            aw_d_pre = torch.where(
                (e_present_step & self.e_awake & (self.e_type != 7))[:, None, :],
                ue_dist,
                torch.full_like(ue_dist, 999.0),
            ).min(dim=-1).values
            in_cc_vec = torch.tensor(CC_POS, device=self.device)[None, None, :] - u_pos_prev
            d_cc_prev = torch.norm(in_cc_vec, dim=-1).clamp(min=1e-4)
            in_cc_dot = (move_dir * (in_cc_vec / d_cc_prev.unsqueeze(-1))).sum(dim=-1)
            wounded_or_pressured = (aw_d_pre <= 6.5) | (self.u_hp < 0.72 * self.u_max_hp)
            kiting_into_fog = is_move & self.u_alive & wounded_or_pressured & (~p_exp) & (in_cc_dot < -0.15)
            self.ep_outward_kite_steps += kiting_into_fog.float().sum(dim=-1)

        # 2b. Ground Pickup Collection (pure objective outcome: +2.5 when safe crate physically collected!)
        pk_slots = self.b_alive & (self.b_kind == BLDG_KIND_PICKUP)
        if pk_slots.any():
            ub_pk_d = torch.norm(self.b_pos[:, None, :, :] - self.u_pos[:, :, None, :], dim=-1)
            min_u_pk_d = torch.where(self.u_alive[:, :, None], ub_pk_d, torch.full_like(ub_pk_d, 999.0)).min(dim=1).values
            collected_pk = pk_slots & (min_u_pk_d <= 1.5)
            if collected_pk.any():
                self.b_alive = self.b_alive & (~collected_pk)
                self.ep_pickups_collected += collected_pk.float().sum(dim=-1)
                # Pure physical outcome (no oracle `b_pickup_safe` label): unsafe crates kill units via real combat!
                team_rew += 2.5 * collected_pk.float().sum(dim=-1)

        # Recompute distances after movement
        ue_delta = self.e_pos[:, None, :, :] - self.u_pos[:, :, None, :]
        ue_dist = torch.norm(ue_delta, dim=-1)
        in_main_range = (ue_dist <= u_range.unsqueeze(-1)) & (ue_dist >= u_min_tgt_d.unsqueeze(-1)) & e_present_step[:, None, :]
        in_than_melee = (self.u_type == 3).unsqueeze(-1) & (ue_dist <= 1.5) & e_present_step[:, None, :]
        in_range = in_main_range | in_than_melee

        # 3. Friendly Firing (Exact TimeLoad, Windup, Cooldown, Power Priority, CanAvoidOverkill, Thanatos Melee & Veterans!)
        self.u_cd = (self.u_cd - dt_u).clamp(min=0.0)
        can_engage = self.u_alive & (~wants_to_move) & in_range.any(dim=-1)
        # Exact vanilla `TimeLoad` before first shot after moving/idle
        need_load = can_engage & (~self.u_weapon_loaded)
        load_rem_before = (u_load_req - self.u_load_t).clamp(min=0.0)
        self.u_load_t = torch.where(need_load, self.u_load_t + dt_u, torch.zeros_like(self.u_load_t))
        just_loaded = need_load & (self.u_load_t >= u_load_req)
        self.u_weapon_loaded = self.u_weapon_loaded | just_loaded
        self.u_load_t = torch.where(just_loaded, torch.zeros_like(self.u_load_t), self.u_load_t)
        aim_dt = torch.where(need_load, (dt_u - load_rem_before).clamp(min=0.0), dt_u)

        can_aim = can_engage & self.u_weapon_loaded & (self.u_cd <= 0.0)
        self.u_windup = torch.where(can_aim, self.u_windup + aim_dt, torch.where(wants_to_move, torch.zeros_like(self.u_windup), self.u_windup * 0.5))
        firing = can_aim & (self.u_windup >= u_wind_req)
        self.u_in_combat = torch.where(firing | can_aim | need_load, torch.ones_like(self.u_in_combat), self.u_in_combat * 0.7)

        # Exact vanilla `CEntityWatcher` Strongest sort: `(Power * 10000) - dist` (DressedA Power=5!)
        base_e_power = self.e_extra[self.e_type, 0]
        is_dressed_e = (self.e_type == 1) & (self.e_max_hp >= 75.0)
        e_power = torch.where(is_dressed_e, torch.full_like(base_e_power, 5.0), base_e_power)
        t_score = torch.where(
            self.u_prio.unsqueeze(-1) == 1,
            e_power[:, None, :] * 10000.0 - ue_dist,
            -ue_dist,
        )
        # Prefer Rocket over Melee for Thanatos when a valid >= 3.0c target exists
        t_score = torch.where(in_main_range, t_score + 100.0, t_score)
        f_bonus = torch.zeros_like(t_score)
        f_bonus.scatter_(2, f_ei.unsqueeze(-1), torch.where(f_valid, 1e6, 0.0).unsqueeze(-1))
        t_score = torch.where(in_range, t_score + f_bonus, torch.full_like(t_score, -1e9))

        # Exact vanilla `CanAvoidOverkill = True` across firing units (sequential over U_MAX=12 prevents Sniper/Ranger waste!)
        base_e_armor = self.e_specs[self.e_type, 10]
        e_armor = torch.where(self.e_armor_override >= 0.0, self.e_armor_override, base_e_armor)
        e_hp_before = self.e_hp.clone()
        e_alive_before = self.e_alive.clone()
        e_dmg_taken = torch.zeros((B, E_MAX), dtype=torch.float32, device=self.device)
        e_dmg_eff = torch.zeros((B, E_MAX), dtype=torch.float32, device=self.device)
        u_shot_act_eff = torch.zeros((B, U_MAX), dtype=torch.float32, device=self.device)
        tgt_e = torch.zeros((B, U_MAX), dtype=torch.long, device=self.device)
        b_ar_1d = torch.arange(B, device=self.device)

        if firing.any():
            e_proj_hp = self.e_hp.clone()
            for ui_f in range(U_MAX):
                f_u = firing[:, ui_f]
                if not f_u.any():
                    continue
                sc_u = t_score[:, ui_f, :]
                # Avoid targets already projected dead (`IsAboutToDie`), unless no other target is in range
                non_ovk = (e_proj_hp > 0.0) & in_range[:, ui_f, :]
                sc_eff = torch.where(non_ovk, sc_u, torch.where(in_range[:, ui_f, :], sc_u - 5e5, sc_u))
                te_u = sc_eff.argmax(dim=-1)
                tgt_e[:, ui_f] = te_u
                d_te = ue_dist[b_ar_1d, ui_f, te_u]
                is_th_melee_shot = f_u & (self.u_type[:, ui_f] == 3) & (d_te < 3.0)
                dmg_u = torch.where(is_th_melee_shot, torch.full_like(u_dmg[:, ui_f], 20.0), u_dmg[:, ui_f])
                spl_u = torch.where(is_th_melee_shot, torch.full_like(u_splash[:, ui_f], 1.0), u_splash[:, ui_f])
                minf_u = torch.where(is_th_melee_shot, torch.full_like(u_min_spl_f[:, ui_f], 0.25), u_min_spl_f[:, ui_f])
                act_u = torch.where(is_th_melee_shot, torch.full_like(u_shot_noise[:, ui_f], 3.0), u_shot_noise[:, ui_f])
                u_shot_act_eff[:, ui_f] = torch.where(f_u, act_u, torch.zeros_like(act_u))

                single_u = f_u & (spl_u <= 0.1)
                if single_u.any():
                    sb = b_ar_1d[single_u]
                    se = te_u[single_u]
                    sdmg = dmg_u[single_u]
                    seff = sdmg * (1.0 - e_armor[sb, se])
                    e_dmg_taken.index_put_((sb, se), sdmg, accumulate=True)
                    e_dmg_eff.index_put_((sb, se), seff, accumulate=True)
                    e_proj_hp.index_put_((sb, se), -seff, accumulate=True)

                splash_u = f_u & (spl_u > 0.1)
                if splash_u.any():
                    sb = b_ar_1d[splash_u]
                    tpos_s = self.e_pos[sb, te_u[splash_u]]  # [M, 2]
                    d_spl = torch.norm(self.e_pos[sb] - tpos_s[:, None, :], dim=-1)  # [M, E]
                    r_s = spl_u[splash_u][:, None]
                    in_s = (d_spl <= r_s) & self.e_alive[sb]
                    mf_s = minf_u[splash_u][:, None]
                    # Exact vanilla `ZXCommand.#=z0kRoq$m_9xs4i3ulhg==` radial falloff (`MinFactor==1` full; else `max(MinF, (1-d/R)/0.75)`)
                    f_rad = (1.0 - d_spl / r_s.clamp(min=0.1)).clamp(0.0, 1.0)
                    spl_fac = torch.where(
                        mf_s >= 0.99,
                        torch.ones_like(f_rad),
                        torch.where(d_spl <= 0.05, torch.ones_like(f_rad), torch.maximum(mf_s, (f_rad / 0.75).clamp(max=1.0))),
                    )
                    add_raw = torch.where(in_s, dmg_u[splash_u][:, None] * spl_fac, torch.zeros_like(d_spl))
                    add_eff = add_raw * (1.0 - e_armor[sb])
                    e_dmg_taken[sb] = e_dmg_taken[sb] + add_raw
                    e_dmg_eff[sb] = e_dmg_eff[sb] + add_eff
                    e_proj_hp[sb] = e_proj_hp[sb] - add_eff

        is_sniper = (self.u_type == 2) & firing
        self.ep_sniper_total_shots += is_sniper.float().sum(dim=-1)
        self.ep_sniper_strongest_shots += (is_sniper & (self.u_prio == 1)).float().sum(dim=-1)

        # 3b. Defensive Kill-Zones (TrapStakes `-50%` speed & Ballista `EffectRadius=0.3`!)
        self.b_turret_cd = (self.b_turret_cd - dt_b).clamp(min=0.0)
        be_dist_cur = torch.norm(self.e_pos[:, None, :, :] - self.b_pos[:, :, None, :], dim=-1)
        e_on_trap = torch.zeros((B, E_MAX), dtype=torch.bool, device=self.device)
        trap_slots = self.b_alive & (self.b_kind == BLDG_KIND_TRAP_STAKES)
        if trap_slots.any():
            in_trap = trap_slots[:, :, None] & e_present_step[:, None, :] & (be_dist_cur <= 2.6)
            e_on_trap = in_trap.any(dim=1)
            e_dmg_eff = e_dmg_eff + in_trap.float().sum(dim=1) * (5.0 * dt_e) * (1.0 - e_armor)
            self.b_hp = torch.where(trap_slots, (self.b_hp - in_trap.float().sum(dim=-1) * (1.0 * dt_b)).clamp(min=0.0), self.b_hp)
            self.b_alive = torch.where(trap_slots, self.b_hp > 0.0, self.b_alive)

        bal_slots = self.b_alive & (self.b_kind == BLDG_KIND_BALLISTA) & (self.b_turret_cd <= 0.0)
        if bal_slots.any():
            bal_in_rng = bal_slots[:, :, None] & e_present_step[:, None, :] & (self.e_type[:, None, :] != 7) & (be_dist_cur <= 9.0)
            bal_fire = bal_in_rng.any(dim=-1)
            if bal_fire.any():
                fb_b, fb_s = torch.nonzero(bal_fire, as_tuple=True)
                d_row = torch.where(bal_in_rng[fb_b, fb_s], be_dist_cur[fb_b, fb_s], torch.full_like(be_dist_cur[fb_b, fb_s], 1e4))
                e0 = d_row.argmin(dim=-1)
                # Ballista `150 dmg`, `EffectRadius=0.3`, `TimeAction=1.0s` (+ Load/Unload = `2.0s` total cycle)
                tpos_b = self.e_pos[fb_b, e0]
                d_bspl = torch.norm(self.e_pos[fb_b] - tpos_b[:, None, :], dim=-1)
                in_bspl = ((d_bspl <= 0.35) | (torch.arange(E_MAX, device=self.device)[None, :] == e0[:, None])) & self.e_alive[fb_b]
                b_raw = torch.where(in_bspl, torch.full_like(d_bspl, 150.0), torch.zeros_like(d_bspl))
                e_dmg_taken.index_put_((fb_b,), b_raw, accumulate=True)
                e_dmg_eff.index_put_((fb_b,), b_raw * (1.0 - e_armor[fb_b]), accumulate=True)
                self.b_turret_cd[fb_b, fb_s] = 2.0
                bx_g = (self.b_pos[fb_b, fb_s, 0].long() >> 2).clamp(0, NOISE_GRID_N - 1)
                by_g = (self.b_pos[fb_b, fb_s, 1].long() >> 2).clamp(0, NOISE_GRID_N - 1)
                self.layer_activity.index_put_((fb_b, by_g * NOISE_GRID_N + bx_g), torch.full_like(bx_g, 5, dtype=torch.int32), accumulate=True)

        self.e_last_dmg_t = torch.where(e_dmg_eff > 0.0, self.sim_time_s[:, None], self.e_last_dmg_t)
        self.e_hp = (self.e_hp - e_dmg_eff).clamp(min=0.0)
        e_actual_dmg = (e_hp_before - self.e_hp).clamp(min=0.0)
        e_killed_now = e_alive_before & (self.e_hp <= 0.0)
        self.e_alive = self.e_alive & (~e_killed_now)

        # Exact Vanilla Veteran XP accumulation (`Human.#=zhUhF$$I=`): add `target.Power` to firing killer
        if (e_killed_now.any() and firing.any()):
            kill_p = torch.where(e_killed_now, e_power, torch.zeros_like(e_power))
            u_got_xp = torch.where(firing, kill_p[b_idx_u, tgt_e], torch.zeros_like(u_dmg))
            self.u_exp = self.u_exp + u_got_xp
            self.u_is_veteran = self.u_is_veteran | ((u_vet_exp_req > 0.5) & (self.u_exp >= u_vet_exp_req))

        # Exact Vanilla Zombie Out-of-Combat 2.0s Pulse Regen (`CLife.#=zzHXxhbjNa0Zf`: 8%/4%/0.5% every 2.0s!)
        e_ooc = self.e_alive & (self.e_type != 7) & ((self.sim_time_s[:, None] - self.e_last_dmg_t) >= 2.0) & (self.e_hp < self.e_max_hp)
        self.e_regen_accum_s = torch.where(e_ooc, self.e_regen_accum_s + dt_e, torch.zeros_like(self.e_regen_accum_s))
        e_reg_pulse = e_ooc & (self.e_regen_accum_s >= 2.0)
        if e_reg_pulse.any():
            e_reg_fac = self.e_extra[self.e_type, 1]
            e_reg_add = torch.ceil(self.e_max_hp * e_reg_fac)
            self.e_hp = torch.where(e_reg_pulse, (self.e_hp + e_reg_add).clamp(max=self.e_max_hp), self.e_hp)
            self.e_regen_accum_s = torch.where(e_reg_pulse, self.e_regen_accum_s - 2.0, self.e_regen_accum_s)

        self.u_windup = torch.where(firing, torch.zeros_like(self.u_windup), self.u_windup)
        self.u_cd = torch.where(firing, u_cd_req, self.u_cd)

        # LayerActivity accumulation
        ux_g = (self.u_pos[:, :, 0].long() >> 2).clamp(0, NOISE_GRID_N - 1)
        uy_g = (self.u_pos[:, :, 1].long() >> 2).clamp(0, NOISE_GRID_N - 1)
        u_gflat = uy_g * NOISE_GRID_N + ux_g
        if firing.any():
            shot_act_i = torch.where(firing, u_shot_act_eff.round().to(torch.int32), torch.zeros_like(u_gflat, dtype=torch.int32))
            self.layer_activity.scatter_add_(1, u_gflat, shot_act_i)
        la_grid_st = self.layer_activity.float().view(B, 1, NOISE_GRID_N, NOISE_GRID_N)
        la_3x3_st = F.max_pool2d(la_grid_st, kernel_size=3, stride=1, padding=1).view(B, NOISE_CELLS)
        self.u_noise = torch.where(self.u_alive, torch.gather(la_3x3_st, 1, u_gflat), torch.zeros_like(self.u_noise))

        wave_m = self.is_wave > 0.5
        is_early_perim = (
            (self.scenario_id == 0) | (self.scenario_id == 4) | (self.scenario_id == 5)
            | (self.scenario_id == 11) | (self.scenario_id == 12)
        )[:, None]
        is_early_perim_b = is_early_perim.squeeze(-1) & (~wave_m)
        is_perim_any = (is_early_perim | (self.scenario_id == 8)[:, None] | (self.scenario_id == 9)[:, None])
        u_al_cnt_f = self.u_alive.float().sum(dim=-1, keepdim=True)
        b_hit_f = (self.b_alive & (self.b_kind != BLDG_KIND_TRAP_STAKES) & (self.b_kind != BLDG_KIND_PICKUP) & (self.b_under_atk > 0.25)).any(dim=-1, keepdim=True)

        # Pure Outcome Kills & Damage (ZERO rule-like shot/noise/overload penalties — safe clearing & defending
        # earn true enemy kill values directly, while over-pulling pays real combat/infection/avalanche consequences!)
        e_kill_val = self.e_specs[self.e_type, 9]
        team_rew += torch.where(e_killed_now, e_kill_val, torch.zeros_like(e_kill_val)).sum(dim=-1)
        self.ep_kills += e_killed_now.float().sum(dim=-1)
        self.ep_special_kills += (e_killed_now & (self.e_type >= 2)).float().sum(dim=-1)
        if wave_m.any():
            team_rew += torch.where(wave_m, 0.004 * e_actual_dmg.sum(dim=-1), torch.zeros_like(team_rew))

        # 4. Zombie & Hazard Awakening (Exact Vanilla 8.0s/2.0s Float-Second Hearing Poll + 1.0c Hit Chain Wake!)
        e_aggro_vis = self.e_specs[self.e_type, 4] * self.map_vis_mul[:, None]
        min_u_to_e = torch.where(self.u_alive[:, :, None], ue_dist, torch.full_like(ue_dist, 999.0)).min(dim=1).values
        be_dist = torch.norm(self.e_pos[:, None, :, :] - self.b_pos[:, :, None, :], dim=-1)
        b_vuln_wake = self.b_alive & (self.b_kind != BLDG_KIND_TRAP_STAKES) & (self.b_kind != BLDG_KIND_PICKUP)
        min_b_to_e = torch.where(b_vuln_wake[:, :, None], be_dist, torch.full_like(be_dist, 999.0)).min(dim=1).values

        e_present_post = self.e_alive & (self.e_delay_steps == 0)
        seen_by_e = (min_u_to_e <= e_aggro_vis) | (min_b_to_e <= e_aggro_vis)
        heard_by_e = torch.zeros((B, E_MAX), dtype=torch.bool, device=self.device)
        self.e_nest_cd = (self.e_nest_cd - dt_e).clamp(min=0.0)
        is_nest_e = self.e_type == 7
        self.e_poll_timer_s = self.e_poll_timer_s - dt_e
        poll_expired = self.e_poll_timer_s <= 0.0
        can_hear_poll = e_present_post & (((~self.e_awake) & (~is_nest_e)) | (is_nest_e & (self.e_nest_pool > 0)))
        poll_due_e = poll_expired & can_hear_poll
        # Reset expired float-second timers (`8.0s` zombies / `2.0s` nests)
        self.e_poll_timer_s = torch.where(
            poll_expired,
            self.e_poll_timer_s + torch.where(is_nest_e, torch.full_like(self.e_poll_timer_s, 2.0), torch.full_like(self.e_poll_timer_s, 8.0)),
            self.e_poll_timer_s,
        )
        poll_due = poll_due_e.any(dim=-1) & (self.layer_activity.max(dim=-1).values > 0)
        if poll_due.any():
            pb = torch.nonzero(poll_due, as_tuple=False).squeeze(-1)
            ep_p = self.e_pos[pb]
            la_p = self.layer_activity[pb].float()
            d_ec = (ep_p[:, :, None, :] - self.noise_cell_xy[None, None, :, :]).abs()
            d2_ec = (d_ec * d_ec).sum(dim=-1).clamp(min=1.0)
            # Exact vanilla `ZXEntity.#=zNLBMDZtSEulr` square search box `[-4W, +4W]^2`!
            hear_r = e_aggro_vis[pb] * 4.0
            in_hear = (d_ec[..., 0] <= hear_r.unsqueeze(-1)) & (d_ec[..., 1] <= hear_r.unsqueeze(-1))
            e_alpha = self.e_specs[self.e_type[pb], 5]
            eff_n_mul = torch.where(self.e_type[pb] == 7, torch.ones_like(e_alpha), self.map_noise_mul[pb].unsqueeze(-1))
            num3 = torch.floor(20.0 * e_alpha * eff_n_mul).unsqueeze(-1)
            cell_score = torch.where(in_hear, torch.floor((la_p[:, None, :] * num3) / d2_ec), torch.zeros_like(d2_ec))
            max_score = cell_score.max(dim=-1).values
            self.e_noise_acc[pb] = max_score
            roll_100 = torch.randint(0, 100, max_score.shape, generator=self.rng, device=self.device).float()
            heard_by_e[pb] = poll_due_e[pb] & (max_score > 0.0) & (roll_100 < max_score)
        else:
            self.e_noise_acc.zero_()

        # Exact Vanilla `Zombie.#=zYgT24UvF4uULJ_0tEQ==`: taking hit wakes ALL sleeping zombies within 1.0c circle!
        hit_e_now = e_dmg_taken > 0.0
        chain_hit_wake = torch.zeros((B, E_MAX), dtype=torch.bool, device=self.device)
        if hit_e_now.any():
            ee_d = torch.norm(self.e_pos[:, :, None, :] - self.e_pos[:, None, :, :], dim=-1)
            chain_hit_wake = (hit_e_now[:, None, :] & (ee_d <= 1.2)).any(dim=-1) & e_present_post & (~is_nest_e)

        newly_woken = e_present_post & (~self.e_awake) & (seen_by_e | heard_by_e | hit_e_now | chain_hit_wake)
        self.e_awake = self.e_awake | newly_woken
        reckless_woken = newly_woken & (~hit_e_now)
        self.ep_woken_sleepers += reckless_woken.float().sum(dim=-1)
        haz_woken = reckless_woken & ((self.e_type == 5) | (self.e_type == 7))
        self.ep_hazards_woken += haz_woken.float().sum(dim=-1)
        outer_woken = newly_woken & self.e_is_outer_sea & (self.e_type != 5) & (self.e_type != 7)
        self.ep_outer_sea_woken += outer_woken.float().sum(dim=-1)
        self.avalanche_cd = (self.avalanche_cd - 1).clamp(min=0)

        # DoomVillage spawning (`CInfectionNest`: 3x burst when hit directly vs normal 0.5x noise trigger!)
        nest_hit = hit_e_now & is_nest_e
        nest_trig = (
            self.e_alive & is_nest_e & (self.e_nest_pool > 0) & (self.e_nest_cd <= 0.0)
            & (heard_by_e | seen_by_e | nest_hit)
        )
        if nest_trig.any():
            nb_idx, ne_idx = torch.nonzero(nest_trig, as_tuple=True)
            for bi_n, ei_n in zip(nb_idx.tolist(), ne_idx.tolist()):
                dead_slots = torch.nonzero(~self.e_alive[bi_n], as_tuple=False).squeeze(-1)
                burst_n = 6 if bool(nest_hit[bi_n, ei_n].item()) else 3
                n_sp = min(burst_n, int(self.e_nest_pool[bi_n, ei_n].item()), int(dead_slots.numel()))
                if n_sp > 0:
                    sp = dead_slots[:n_sp]
                    src_p = self.e_pos[bi_n, ei_n]
                    self.e_alive[bi_n, sp] = True
                    self.e_awake[bi_n, sp] = True
                    self.e_is_outer_sea[bi_n, sp] = False
                    self.e_explored[bi_n, sp] = False
                    self.e_last_seen_awake[bi_n, sp] = False
                    self.e_vel[bi_n, sp] = 0.0
                    self.e_type[bi_n, sp] = 1
                    self.e_max_hp[bi_n, sp] = self.e_specs[1, 0]
                    self.e_hp[bi_n, sp] = self.e_specs[1, 0]
                    self.e_armor_override[bi_n, sp] = -1.0
                    self.e_dps_override[bi_n, sp] = -1.0
                    self.e_pos[bi_n, sp] = (src_p.unsqueeze(0) + (torch.rand((n_sp, 2), generator=self.rng, device=self.device) - 0.5) * 2.5).clamp(1.5, ARENA_SIZE - 1.5)
                    self.e_nest_pool[bi_n, ei_n] -= n_sp
                self.e_nest_cd[bi_n, ei_n] = 1.0

        # 5. Awake Enemy Movement, Harpy Wall-Jump (`<= 2.8c`), Real Target Lock & Exact Vanilla Attack Noise
        active_e = self.e_alive & self.e_awake & (self.e_type != 7)
        e_speed = self.e_specs[self.e_type, 1] * self.map_speed_mul[:, None]
        e_range = self.e_specs[self.e_type, 2]
        base_e_dps = self.e_specs[self.e_type, 3]
        e_dps = torch.where(self.e_dps_override >= 0.0, self.e_dps_override, base_e_dps)
        e_is_venom = self.e_specs[self.e_type, 7] > 0.5
        e_spl_r = self.e_specs[self.e_type, 8]
        e_is_harpy = self.e_type == 4

        u_d_for_e = torch.where(self.u_alive[:, :, None], ue_dist, torch.full_like(ue_dist, 999.0))
        near_u_d, near_u_i = u_d_for_e.min(dim=1)
        b_vuln_step = self.b_alive & (self.b_kind != BLDG_KIND_TRAP_STAKES) & (self.b_kind != BLDG_KIND_PICKUP)
        # Exact vanilla `CMovable.#=zMgpsCOScDEumTw2atg==`: Harpies leap over `<= 2.8c` WallWood directly at civil/units!
        b_elig_for_e = b_vuln_step[:, :, None] & (~((self.b_kind[:, :, None] == BLDG_KIND_WALL) & e_is_harpy[:, None, :]))
        b_d_for_e = torch.where(b_elig_for_e, be_dist, torch.full_like(be_dist, 999.0))
        near_b_d, near_b_i = b_d_for_e.min(dim=1)

        pick_unit = near_u_d <= (near_b_d + 2.5)
        b_idx_e = torch.arange(B, device=self.device)[:, None].expand(-1, E_MAX)
        tgt_pos_u = self.u_pos[b_idx_e, near_u_i]
        tgt_pos_b = self.b_pos[b_idx_e, near_b_i]
        e_tgt_pos = torch.where(pick_unit.unsqueeze(-1), tgt_pos_u, tgt_pos_b)
        e_tgt_d = torch.where(pick_unit, near_u_d, near_b_d)

        # Record real engine-faithful `TargetEntityRef` (locked ONLY when seeing/within aggro or attacking; 0 while walking to noise!)
        locked_target = active_e & ((e_tgt_d <= (e_aggro_vis + 2.0)) | (e_tgt_d <= e_range) | hit_e_now)
        self.e_tgt_kind = torch.where(
            locked_target,
            torch.where(pick_unit, torch.ones_like(self.e_tgt_kind), torch.full_like(self.e_tgt_kind, 2)),
            torch.zeros_like(self.e_tgt_kind),
        )
        self.e_tgt_idx = torch.where(locked_target, torch.where(pick_unit, near_u_i, near_b_i), torch.zeros_like(self.e_tgt_idx))

        e_in_atk = active_e & (e_tgt_d <= e_range)
        e_moving = active_e & (~e_in_atk) & (e_tgt_d < 500.0)
        e_dir = e_tgt_pos - self.e_pos
        e_dir_n = torch.norm(e_dir, dim=-1, keepdim=True).clamp(min=1e-4)
        # Exact vanilla TrapStakes `TerrainSpeedPercentage = -50` -> `0.50x` speed!
        e_eff_spd = torch.where(e_on_trap, e_speed * 0.50, e_speed)
        e_step_v = torch.where(e_moving.unsqueeze(-1), (e_dir / e_dir_n) * e_eff_spd.unsqueeze(-1), torch.zeros_like(self.e_pos))
        self.e_vel = e_step_v
        self.e_pos = torch.where(e_moving.unsqueeze(-1), self._push_out_of_obstacles(self.e_pos + e_step_v * dt_e.unsqueeze(-1)), self.e_pos)

        # Unit damage & exact vanilla 2.0s out-of-combat pulse regen (`CLife.#=zzHXxhbjNa0Zf`)
        u_hp_before = self.u_hp.clone()
        u_alive_before = self.u_alive.clone()
        u_dmg_phys = torch.zeros((B, U_MAX), dtype=torch.float32, device=self.device)
        u_dmg_ven = torch.zeros((B, U_MAX), dtype=torch.float32, device=self.device)

        hit_u = e_in_atk & pick_unit
        hit_u_single_phys = hit_u & (~e_is_venom) & (e_spl_r <= 0.1)
        u_dmg_phys.scatter_add_(1, near_u_i, torch.where(hit_u_single_phys, e_dps * dt_e, torch.zeros_like(e_dps)))

        hit_u_cleave = hit_u & (~e_is_venom) & (e_spl_r > 0.1)
        if hit_u_cleave.any():
            cu_d = torch.norm(self.u_pos[:, :, None, :] - tgt_pos_u[:, None, :, :], dim=-1)
            in_c_spl = (cu_d <= e_spl_r[:, None, :]) & hit_u_cleave[:, None, :] & self.u_alive[:, :, None]
            u_dmg_phys += torch.where(in_c_spl, (e_dps * dt_e)[:, None, :], torch.zeros_like(cu_d)).sum(dim=-1)

        # Exact Vanilla Zombie Attack/Roar Noise in float seconds (`Mutant=200/0.5s`, `Harpy=10/0.3s`, `Venom=10/2s`, `Giant=20/1.3s`)!
        self.e_atk_noise_timer_s = (self.e_atk_noise_timer_s - dt_e).clamp(min=0.0)
        z_atk_due = e_in_atk & (self.e_atk_noise_timer_s <= 0.0) & (self.e_type != 7)
        if z_atk_due.any():
            z_act_base = self.e_extra[self.e_type, 2]
            z_cyc_base = self.e_extra[self.e_type, 3]
            z_act_eff = torch.where(is_dressed_e, torch.full_like(z_act_base, 3.0), z_act_base)
            z_cyc_eff = torch.where(is_dressed_e, torch.full_like(z_cyc_base, 0.80), z_cyc_base)
            cb_n, ce_n = torch.nonzero(z_atk_due, as_tuple=True)
            # Scale emissions if `dt_step > cycle` (e.g., Harpy 0.3s during a 0.6s step emits 2 swings!)
            n_swings = (dt_e[cb_n, 0] / z_cyc_eff[cb_n, ce_n].clamp(min=0.2)).clamp(min=1.0).round()
            z_act_v = (z_act_eff[cb_n, ce_n] * n_swings).round().to(torch.int32)
            ex_g = (self.e_pos[cb_n, ce_n, 0].long() >> 2).clamp(0, NOISE_GRID_N - 1)
            ey_g = (self.e_pos[cb_n, ce_n, 1].long() >> 2).clamp(0, NOISE_GRID_N - 1)
            self.layer_activity.index_put_((cb_n, ey_g * NOISE_GRID_N + ex_g), z_act_v, accumulate=True)
            self.e_atk_noise_timer_s = torch.where(z_atk_due, z_cyc_eff, self.e_atk_noise_timer_s)

        hit_u_ven = hit_u & e_is_venom
        if hit_u_ven.any():
            vu_d = torch.norm(self.u_pos[:, :, None, :] - tgt_pos_u[:, None, :, :], dim=-1)
            in_v_spl = (vu_d <= e_spl_r[:, None, :]) & hit_u_ven[:, None, :] & self.u_alive[:, :, None]
            u_dmg_ven += torch.where(in_v_spl, (e_dps * dt_e)[:, None, :], torch.zeros_like(vu_d)).sum(dim=-1)

        total_u_dmg = u_dmg_phys * (1.0 - u_armor) + u_dmg_ven * u_vfac
        self.u_last_dmg_t = torch.where(total_u_dmg > 0.0, self.sim_time_s[:, None], self.u_last_dmg_t)
        self.u_last_dmg_step = torch.where(total_u_dmg > 0.0, self.step_idx[:, None], self.u_last_dmg_step)
        self.u_hp = (self.u_hp - total_u_dmg).clamp(min=0.0)
        u_ooc = self.u_alive & ((self.sim_time_s[:, None] - self.u_last_dmg_t) >= 2.0) & (self.u_hp < self.u_max_hp)
        self.u_regen_accum_s = torch.where(u_ooc, self.u_regen_accum_s + dt_u, torch.zeros_like(self.u_regen_accum_s))
        u_reg_pulse = u_ooc & (self.u_regen_accum_s >= 2.0)
        if u_reg_pulse.any():
            regen_add = torch.ceil(self.u_max_hp * u_regen_fac)
            self.u_hp = torch.where(u_reg_pulse, (self.u_hp + regen_add).clamp(max=self.u_max_hp), self.u_hp)
            self.u_regen_accum_s = torch.where(u_reg_pulse, self.u_regen_accum_s - 2.0, self.u_regen_accum_s)

        u_died_now = u_alive_before & (self.u_hp <= 0.0)
        self.u_alive = self.u_alive & (~u_died_now)
        self.ep_units_lost += u_died_now.float().sum(dim=-1)

        unit_rew -= 0.035 * (u_hp_before - self.u_hp).clamp(min=0.0) / self.u_max_hp.clamp(min=1.0) * 10.0
        unit_rew -= torch.where(u_died_now, torch.full_like(unit_rew, 3.5), torch.zeros_like(unit_rew))
        team_rew -= 1.2 * u_died_now.float().sum(dim=-1)

        # Building damage & EXACT Vanilla `DeffensesLife` infection threshold (`Tent 15/60`, `Hunter 40/160`, `Ballista 500/1000`, `CC 2500/5000`)!
        b_vuln_end = (self.b_kind != BLDG_KIND_TRAP_STAKES) & (self.b_kind != BLDG_KIND_PICKUP)
        b_vuln_loss = b_vuln_end & (self.b_kind != BLDG_KIND_WALL)
        b_alive_before = self.b_alive.clone()
        b_dmg_taken = torch.zeros((B, B_MAX), dtype=torch.float32, device=self.device)
        hit_b = e_in_atk & (~pick_unit)
        b_dmg_taken.scatter_add_(1, near_b_i, torch.where(hit_b, e_dps * dt_e, torch.zeros_like(e_dps)))
        b_dmg_taken = torch.where(b_vuln_end, b_dmg_taken, torch.zeros_like(b_dmg_taken))
        self.b_under_atk = torch.where(b_vuln_loss & (b_dmg_taken > 0.0), torch.ones_like(self.b_under_atk), self.b_under_atk)
        b_def_floor_st = (self.b_max_hp - self.b_def_hp).clamp(min=0.0)
        self.b_hp = torch.maximum(self.b_hp - b_dmg_taken, b_def_floor_st)
        b_destroyed = b_alive_before & b_vuln_end & (self.b_hp <= (b_def_floor_st + 1e-4))
        b_loss_destroyed = b_destroyed & b_vuln_loss
        self.b_alive = self.b_alive & (~b_destroyed)

        n_b_lost = b_loss_destroyed.float().sum(dim=-1)
        self.ep_bldgs_lost += n_b_lost
        team_rew -= 0.08 * torch.where(b_vuln_loss, b_dmg_taken, torch.zeros_like(b_dmg_taken)).sum(dim=-1)
        team_rew -= 6.5 * n_b_lost
        b_ar_tr = torch.arange(B, device=self.device)[:, None].expand(-1, K_BLDG_V7)
        slot_dmg_loss = torch.where(b_vuln_loss, b_dmg_taken, torch.zeros_like(b_dmg_taken))[b_ar_tr, b_tok_idx_pre]
        slot_inf_dead = b_loss_destroyed[b_ar_tr, b_tok_idx_pre].float()
        triage_rew -= (0.05 * slot_dmg_loss + 8.0 * slot_inf_dead) * b_tok_mask_pre.float()

        # Exact Vanilla Infection Collapse for ALL infectable buildings (`NHumansInside > 0`, incl. Ballista/Hunter/Tent/Cottage/Stone):
        # Siren = `NHumansInside * 50`, Spawns = `NHumansInside` from 8 templates (37.5% Walker, 50% Runner, 12.5% DressedA)!
        infectable_lost = (b_destroyed[:, 1:] & (self.b_nhumans[:, 1:] > 0)).any(dim=-1)
        if infectable_lost.any():
            ci_b = torch.nonzero(infectable_lost, as_tuple=False).squeeze(-1)
            for bi in ci_b.tolist():
                lost_bs = torch.nonzero(b_destroyed[bi, 1:] & (self.b_nhumans[bi, 1:] > 0), as_tuple=False).squeeze(-1) + 1
                for b_slot in lost_bs.tolist():
                    nh_b = int(self.b_nhumans[bi, b_slot].item())
                    src_pos = self.b_pos[bi, b_slot]
                    bx_c = int(max(0, min(NOISE_GRID_N - 1, int(src_pos[0].item()) >> 2)))
                    by_c = int(max(0, min(NOISE_GRID_N - 1, int(src_pos[1].item()) >> 2)))
                    self.layer_activity[bi, by_c * NOISE_GRID_N + bx_c] += nh_b * 50
                    dead_slots = torch.nonzero(~self.e_alive[bi], as_tuple=False).squeeze(-1)
                    n_inf = min(nh_b, int(dead_slots.numel()))
                    if n_inf > 0:
                        sp = dead_slots[:n_inf]
                        self.e_alive[bi, sp] = True
                        self.e_awake[bi, sp] = True
                        self.e_is_outer_sea[bi, sp] = False
                        self.e_explored[bi, sp] = True
                        self.e_last_seen_awake[bi, sp] = True
                        self.e_vel[bi, sp] = 0.0
                        # 8 vanilla templates equally: 3/8 Walker (0), 4/8 Runner (1, 45HP), 1/8 DressedA (1, 80HP/10%Arm/15DPS)
                        r_tpl = self._randint(0, 8, (n_inf,))
                        et_sp = torch.where(r_tpl < 3, torch.zeros_like(r_tpl), torch.ones_like(r_tpl))
                        is_dr_sp = r_tpl == 7
                        self.e_type[bi, sp] = et_sp
                        mhp_sp = torch.where(is_dr_sp, torch.full((n_inf,), 80.0, device=self.device), self.e_specs[et_sp, 0])
                        self.e_max_hp[bi, sp] = mhp_sp
                        self.e_hp[bi, sp] = mhp_sp
                        self.e_armor_override[bi, sp] = torch.where(is_dr_sp, torch.full((n_inf,), 0.10, device=self.device), torch.full((n_inf,), -1.0, device=self.device))
                        self.e_dps_override[bi, sp] = torch.where(is_dr_sp, torch.full((n_inf,), 15.0, device=self.device), torch.full((n_inf,), -1.0, device=self.device))
                        self.e_pos[bi, sp] = (src_pos.unsqueeze(0) + (torch.rand((n_inf, 2), generator=self.rng, device=self.device) - 0.5) * 2.0).clamp(2.0, ARENA_SIZE - 2.0)
                        self.e_last_seen_pos[bi, sp] = self.e_pos[bi, sp]

        # 6. Pure-outcome telemetry ONLY (`b_unwatched_all`) — ZERO step-level goal distance shaping (`near_goal`/`g_prog` removed!)
        ub_all_d = torch.norm(self.b_pos[:, None, 1:, :] - self.u_pos[:, :, None, :], dim=-1)
        civ_watched = ((ub_all_d <= 8.5) & self.u_alive.unsqueeze(-1)).any(dim=1)
        self.b_unwatched_all[:, 1:] = torch.where(
            civ_watched,
            torch.zeros_like(self.b_unwatched_all[:, 1:]),
            (self.b_unwatched_all[:, 1:] + 1.0).clamp(max=120.0),
        )

        # 7. Episode Termination & Outcome Bonus (Exact parity with parent + S11 survival!)
        all_units_dead = ~self.u_alive.any(dim=-1)
        cc_dead = ~self.b_alive[:, 0]
        all_civil_dead = ~(self.b_alive[:, 1:] & (self.b_kind[:, 1:] == BLDG_KIND_CIVIL)).any(dim=-1)
        has_any_civil_ever = (self.b_ever_spawned[:, 1:] & (self.b_kind[:, 1:] == BLDG_KIND_CIVIL)).any(dim=-1)
        lost = all_units_dead | cc_dead | (has_any_civil_ever & all_civil_dead)

        mobile_alive = self.e_alive & (self.e_type != 7) & (~self.e_is_outer_sea)
        no_awake_threat = ~(mobile_alive & (self.e_awake | (self.e_delay_steps > 0))).any(dim=-1)
        s8_cleared = (self.scenario_id == 8) & (mobile_alive.float().sum(dim=-1) <= 2.0)
        e_s9_d = torch.norm(self.e_pos - self._s9_pocket_pos[:, None, :], dim=-1)
        s9_pocket_clear = ~(self.e_alive & (self.e_type != 7) & (e_s9_d <= 7.5)).any(dim=-1)
        s9_done_bonus = (self.scenario_id == 9) & s9_pocket_clear & (~self.s9_pocket_secured)
        if s9_done_bonus.any():
            self.s9_pocket_secured |= s9_done_bonus
            team_rew += torch.where(s9_done_bonus, torch.full_like(team_rew, 4.5), torch.zeros_like(team_rew))

        is_endurance_sc = (
            (self.scenario_id == 4) | (self.scenario_id == 5) | (self.scenario_id == 9)
            | (self.scenario_id == 11) | (self.scenario_id == 12)
        )
        pickups_left = (self.b_alive & (self.b_kind == BLDG_KIND_PICKUP)).any(dim=-1)
        s7_cleared = (self.scenario_id == 7) & no_awake_threat & (~pickups_left) & (self.step_idx >= 12)
        timeout = self.step_idx >= self.ep_max_steps
        # Pure-outcome v10 win criteria (ZERO `s11/s12/s13_clean_ok` binary cliffs & ZERO camping timeout-wins!):
        # - S9 requires clearing the target Quarry pocket ONLY when at least one unit was actually given the quarry goal
        #   (`GOAL_CLEAR_PUSH` or `_u_goal_custom`); on pure-patrol S9 (`goal_pos == CC`), require active combat (`ep_kills >= 4`)!
        # - S4 & S5 MUST actively engage & clear incoming threats (`ep_kills >= 4`), not camp idle!
        # - Surviving buildings & units scale terminal return smoothly via `surv_b_ratio` & `surv_u_ratio`.
        s9_has_q_goal = (self.goal_type == GOAL_CLEAR_PUSH) | self._u_goal_custom
        s9_obj_ok = (self.scenario_id != 9) | torch.where(s9_has_q_goal, self.s9_pocket_secured, self.ep_kills >= 4.0)
        s45_obj_ok = ((self.scenario_id != 4) & (self.scenario_id != 5)) | (self.ep_kills >= 4.0)
        won_early = (~lost) & (~is_endurance_sc) & (
            ((self.scenario_id == 8) & s8_cleared)
            | s7_cleared
            | ((self.scenario_id != 8) & (self.scenario_id != 7) & no_awake_threat & (self.step_idx >= 12))
        )
        won_timeout = (~lost) & timeout & s9_obj_ok & s45_obj_ok & (
            is_endurance_sc | ((self.scenario_id != 7) & (self.ep_bldgs_lost <= 0.5))
        )
        won = won_early | won_timeout
        dones = lost | won | timeout

        # Final terminal rewards
        raw_surv_b = (self.b_alive[:, 1:] & (self.b_kind[:, 1:] == BLDG_KIND_CIVIL)).float().sum(dim=-1) / (
            (self.b_ever_spawned[:, 1:] & (self.b_kind[:, 1:] == BLDG_KIND_CIVIL)).float().sum(dim=-1).clamp(min=1.0)
        )
        surv_b_ratio = torch.where(has_any_civil_ever, raw_surv_b, self.b_alive[:, 0].float())
        surv_u_ratio = self.u_alive.float().sum(dim=-1) / self.u_init_cnt.clamp(min=1.0)
        team_rew += torch.where(won, 8.5 + 3.5 * surv_b_ratio + 2.0 * surv_u_ratio, torch.zeros_like(team_rew))
        team_rew -= torch.where(lost, torch.full_like(team_rew, 10.0), torch.zeros_like(team_rew))
        timeout_loss = dones & (~won) & (~lost)
        team_rew -= torch.where(timeout_loss, torch.full_like(team_rew, 5.0), torch.zeros_like(team_rew))

        # Per-building terminal triage outcome (ZERO hidden `s13_m0_clean` mode bonus!)
        slot_still_al = self.b_alive[b_ar_tr, b_tok_idx_pre] & (self.b_kind[b_ar_tr, b_tok_idx_pre] == BLDG_KIND_CIVIL) & (b_tok_idx_pre > 0)
        t_term = (
            torch.where(won, torch.full_like(team_rew, 4.25), torch.zeros_like(team_rew))
            - torch.where(lost, torch.full_like(team_rew, 5.0), torch.zeros_like(team_rew))
            - torch.where(timeout_loss, torch.full_like(team_rew, 2.5), torch.zeros_like(team_rew))
        )
        triage_rew += (t_term[:, None] + torch.where(won[:, None] & slot_still_al, torch.full_like(triage_rew, 2.5), torch.zeros_like(triage_rew))) * b_tok_mask_pre.float()

        # Exact parity with `micro_sandbox.py`: `0.55 * team_rew` (NEVER divide by squad size, which caused
        # 8-12 unit squads in S2_Specials / S3 / S10 to flee selfishly to protect their own HP!)
        alive_f = u_alive_before.float()
        total_rew = (unit_rew + 0.55 * team_rew.unsqueeze(-1)) * alive_f

        info = {
            "won": won.clone(),
            "lost": lost.clone(),
            "kills": self.ep_kills.clone(),
            "special_kills": self.ep_special_kills.clone(),
            "units_lost": self.ep_units_lost.clone(),
            "bldgs_lost": self.ep_bldgs_lost.clone(),
            "woken_sleepers": self.ep_woken_sleepers.clone(),
            "hazards_woken": self.ep_hazards_woken.clone(),
            "outer_sea_woken": self.ep_outer_sea_woken.clone(),
            "noise_avalanches": self.ep_noise_avalanches.clone(),
            "outward_kite_steps": self.ep_outward_kite_steps.clone(),
            "stuck_steps": self.ep_stuck_steps.clone(),
            "pickups_collected": self.ep_pickups_collected.clone(),
            "windup_cancels": self.ep_windup_cancels.clone(),
            "sniper_strongest_shots": self.ep_sniper_strongest_shots.clone(),
            "sniper_total_shots": self.ep_sniper_total_shots.clone(),
            "ptr_enemy_acts": self.ep_focus_cmds.clone(),
            "move_cmds": self.ep_move_cmds.clone(),
            "atkmove_cmds": self.ep_atkmove_cmds.clone(),
            "stop_cmds": self.ep_stop_cmds.clone(),
            "mean_move_dist": (self.ep_move_dist_sum / (self.ep_move_cmds + self.ep_atkmove_cmds).clamp(min=1.0)).clone(),
            "triage_walls": self.ep_triage_walls.clone(),
            "triage_demolishes": self.ep_triage_demolishes.clone(),
            "wood_locks": self.ep_wood_locks.clone(),
            "triage_rew": triage_rew,
        }

        if dones.any():
            self.reset(mask=dones)

        return self.get_obs(), total_rew, dones, info
