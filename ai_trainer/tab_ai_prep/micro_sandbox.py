"""GPU-Vectorized 2D Continuous Tactical Micro Sandbox v2 (Exact Vanilla v1.0.14.29 Physics).

Models exact unit movement speeds, attack ranges, attack windup cancellation (`AttackTime`),
attack cooldowns, target priority (`Nearest` vs `Strongest`), map-theme noise multiplier
(`BR 1.0x` -> `DS 1.65x`), gunfire noise waking idle frontier zombies / Doom Village packs,
obstacle geometry (8-ray passability), and building infection cascades.

v2 Upgrades (Autonomous Clearing Order & Multi-Flank Defense):
  1. Hybrid visible-enemy token selection (`K_ENEMY = 16`):
     - Slots `0..7`: 8 closest visible zombies to *this unit* (local kiting & combat)
     - Slots `8..15`: 8 most threatening visible zombies closest to *ANY friendly building*
       (strictly deduplicated -> cross-base interception & proactive perimeter clearing!)
     - Each enemy token carries `dist_to_nearest_bldg` and `allies_closer_count` so units
       decentralize clearing order cleanly without clumping or hard-coded patrol sectors.
  2. Unified Base + Entity-Pointer Action Space (`NUM_MICRO_ACTIONS = 37`):
     - `0..12`: local micro (Hold, AttackNearest, 8-dir Move/Kite, Strongest/Nearest, MoveGoal)
     - `13..28`: `ACT_ENGAGE_ENEMY_0..15` (target / attack-move specific visible enemy `k`)
     - `29..36`: `ACT_GUARD_BLDG_0..7` (reposition to guard specific exposed building `m`)
  3. 5-Scenario Training Curriculum including `S4_EarlyExpand5Flank` (4 Rangers + 1 Soldier
     defending 7 spread-out outer Tents/Sawmills across 5 open flanks under `1.0x..1.65x`
     noise sensitivity & sleeping outer packs — 1:1 mirror of live `BR/FA/DS/VO` openings!).
"""

from __future__ import annotations

import math
from typing import Dict, Tuple
import torch


# --- Constants & Tensor Shapes ---
ARENA_SIZE = 56.0
CC_POS = (28.0, 28.0)
DT = 0.25  # 0.25s per micro step -> 160 steps = 40s intense skirmish
MAX_STEPS = 160

# Exact Vanilla `ZXLevelState.LayerActivity` 4x4 macro-cell noise grid (`56 / 4 = 14x14 = 196` cells)
NOISE_CELL_SIZE = 4
NOISE_GRID_N = int(ARENA_SIZE) // NOISE_CELL_SIZE  # 14
NOISE_CELLS = NOISE_GRID_N * NOISE_GRID_N          # 196
NOISE_DECAY_STEPS = 8   # 60 IA ticks @ 30Hz = 2.0s (`layerActivity[x, y] >>= 1`)
NOISE_POLL_STEPS = 32   # 240 IA ticks @ 30Hz = 8.0s staggered per-zombie perception check (`ZXBehaviour.cs` L1325)

U_MAX = 12   # Max friendly units per skirmish arena
E_MAX = 48   # Max zombies per skirmish arena
B_MAX = 8    # Base / outer buildings (slot 0 = CommandCenter, 1..7 = Tents/Sawmills/Teslas)
O_MAX = 3    # Impassable rock/lake circular obstacles per arena

K_ENEMY = 16
K_ALLY = 8
K_BLDG = 8

SELF_FEAT_DIM = 38
ENEMY_FEAT_DIM = 12
ALLY_FEAT_DIM = 8
BLDG_FEAT_DIM = 8

# Per-unit discrete action space (shared weights across unlimited units)
ACT_HOLD_FIRE = 0
ACT_ATTACK_NEAREST = 1
ACT_MOVE_0 = 2   # 8 compass directions: 2..9 (0, 45, 90, ..., 315 deg)
ACT_SET_STRONGEST = 10
ACT_SET_NEAREST = 11
ACT_MOVE_GOAL = 12
NUM_BASE_ACTIONS = 13

ACT_ENGAGE_ENEMY_0 = NUM_BASE_ACTIONS                      # 13..28: point at visible enemy token k
ACT_GUARD_BLDG_0 = ACT_ENGAGE_ENEMY_0 + K_ENEMY            # 29..36: guard building token m
NUM_MICRO_ACTIONS = ACT_GUARD_BLDG_0 + K_BLDG              # 37 total actions

NUM_SCENARIOS = 5
SCENARIO_NAMES = (
    "S0_Perimeter",
    "S1_ClearNoise",
    "S2_Specials",
    "S3_WaveFlank",
    "S4_EarlyExpand5Flank",
)

# Macro Goal Types (4-way one-hot in self_feat)
GOAL_PATROL_DEFEND = 0
GOAL_CLEAR_PUSH = 1
GOAL_GARRISON_CHOKE = 2
GOAL_RETREAT_SILENCE = 3

# Exact Vanilla v1.0.14.29 Friendly Unit Combat Specs (`vanilla_zxrules_full.json` + `ZXBehaviour.cs` L474-532):
# [max_hp, armor, speed(c/s), range, dmg, windup(s), cooldown(s), shot_activity, splash_r, vision, venom_factor]
# Sustained cycle = (TimePreAction + TimeAction + TimePostAction)/1000:
# - Ranger: 10@1.00s (0.20w+0.80c), act=1, Wat=8
# - SoldierRegular: 16@0.50s (0.20w+0.30c), act=3, Wat=6, VDF=0.50
# - Sniper: 100@2.20s (1.66w+0.54c), act=10, Wat=9
# - Thanatos ExtraAttackCommand (Rocket): 70@3.00s (2.46w+0.54c), rng=10, rad=1.8, act=500, Arm=0.25, Wat=12, VDF=1.00
FRIENDLY_SPECS = [
    [60.0,  0.05, 4.00,  6.0,  10.0, 0.20, 0.80,   1.0, 0.0,  8.0, 1.00],  # 0: Ranger
    [120.0, 0.40, 2.40,  5.0,  16.0, 0.20, 0.30,   3.0, 0.0,  6.0, 0.50],  # 1: SoldierRegular
    [150.0, 0.05, 1.80,  8.0, 100.0, 1.66, 0.54,  10.0, 0.0,  9.0, 1.00],  # 2: Sniper
    [250.0, 0.25, 1.80, 10.0,  70.0, 2.46, 0.54, 500.0, 1.8, 12.0, 1.00],  # 3: Thanatos (Rocket)
]

# Exact Vanilla v1.0.14.29 Enemy Zombie Combat Specs (`vanilla_zxrules_full.json`):
# [max_hp, speed(c/s), range, dps, aggro_vis(WatchRange), activity_awareness, priority_rank, is_venom, splash_r, reward_kill, armor]
ENEMY_SPECS = [
    [35.0,  0.40, 0.85,   6.0, 5.0, 2.0, 1.0, 0.0, 0.00, 0.22, 0.00],  # 0: ZombieWeakA
    [45.0,  1.75, 0.95,  10.0, 6.0, 3.0, 2.0, 0.0, 0.00, 0.35, 0.05],  # 1: ZombieMediumA / WorkerA
    [500.0, 1.75, 1.05,  40.0, 5.0, 3.0, 5.0, 0.0, 0.00, 1.20, 0.15],  # 2: ZombieStrongA (Chubby)
    [120.0, 1.75, 4.00,  15.0, 8.0, 4.0, 6.0, 1.0, 0.75, 1.50, 0.10],  # 3: ZombieVenom (ranged AOE, ignores armor!)
    [120.0, 5.00, 1.10, 100.0, 9.0, 8.0, 7.0, 0.0, 0.00, 1.60, 0.10],  # 4: ZombieHarpy (ultra-fast jumper!)
]


class BatchMicroSandbox:
    """Batched 2D continuous tactical micro environment on GPU/CPU (v2 Pointer + Noise-Aware)."""

    def __init__(
        self,
        batch_size: int = 256,
        device: str = "cuda",
        seed: int = 20261216,
        scenario_probs: Tuple[float, ...] | None = None,
    ) -> None:
        self.B = int(batch_size)
        self.device = torch.device(device if (device == "cuda" and torch.cuda.is_available()) else "cpu")
        self.rng = torch.Generator(device=self.device)
        self.rng.manual_seed(int(seed))
        if scenario_probs is not None:
            probs_list = list(scenario_probs)
            if len(probs_list) == 4:
                probs_list.append(0.0)
            assert len(probs_list) == NUM_SCENARIOS, f"Expected 4 or {NUM_SCENARIOS} scenario_probs, got {len(probs_list)}"
            p = torch.tensor(probs_list, dtype=torch.float32, device=self.device).clamp(min=0.0)
            p = p / p.sum().clamp(min=1e-6)
            self.scen_cdf: torch.Tensor | None = torch.cumsum(p, dim=0)
            self.scen_cdf[-1] = 1.0
        else:
            self.scen_cdf = None

        self.f_specs = torch.tensor(FRIENDLY_SPECS, dtype=torch.float32, device=self.device)
        self.e_specs = torch.tensor(ENEMY_SPECS, dtype=torch.float32, device=self.device)

        angles8 = torch.arange(8, dtype=torch.float32, device=self.device) * (math.pi / 4.0)
        self.dir8 = torch.stack([torch.cos(angles8), torch.sin(angles8)], dim=-1)  # [8, 2]

        # Pre-allocate state tensors
        self.step_idx = torch.zeros(self.B, dtype=torch.long, device=self.device)
        self.scenario_id = torch.zeros(self.B, dtype=torch.long, device=self.device)
        self.goal_type = torch.zeros(self.B, dtype=torch.long, device=self.device)
        self.goal_pos = torch.zeros((self.B, 2), dtype=torch.float32, device=self.device)
        self.macro_urgency = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.is_wave = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.map_noise_mul = torch.ones(self.B, dtype=torch.float32, device=self.device)

        # Obstacles [B, O_MAX, 3] = (cx, cy, radius)
        self.obs_circles = torch.zeros((self.B, O_MAX, 3), dtype=torch.float32, device=self.device)

        # Buildings [B, B_MAX]
        self.b_pos = torch.zeros((self.B, B_MAX, 2), dtype=torch.float32, device=self.device)
        self.b_hp = torch.zeros((self.B, B_MAX), dtype=torch.float32, device=self.device)
        self.b_max_hp = torch.zeros((self.B, B_MAX), dtype=torch.float32, device=self.device)
        self.b_alive = torch.zeros((self.B, B_MAX), dtype=torch.bool, device=self.device)
        self.b_under_atk = torch.zeros((self.B, B_MAX), dtype=torch.float32, device=self.device)

        # Friendly units [B, U_MAX]
        self.u_pos = torch.zeros((self.B, U_MAX, 2), dtype=torch.float32, device=self.device)
        self.u_type = torch.zeros((self.B, U_MAX), dtype=torch.long, device=self.device)
        self.u_hp = torch.zeros((self.B, U_MAX), dtype=torch.float32, device=self.device)
        self.u_max_hp = torch.zeros((self.B, U_MAX), dtype=torch.float32, device=self.device)
        self.u_alive = torch.zeros((self.B, U_MAX), dtype=torch.bool, device=self.device)
        self.u_windup = torch.zeros((self.B, U_MAX), dtype=torch.float32, device=self.device)
        self.u_cd = torch.zeros((self.B, U_MAX), dtype=torch.float32, device=self.device)
        self.u_prio = torch.zeros((self.B, U_MAX), dtype=torch.long, device=self.device)  # 0=Nearest, 1=Strongest
        self.u_noise = torch.zeros((self.B, U_MAX), dtype=torch.float32, device=self.device)
        self.u_init_cnt = torch.ones(self.B, dtype=torch.float32, device=self.device)

        # Enemy zombies [B, E_MAX]
        self.e_pos = torch.zeros((self.B, E_MAX, 2), dtype=torch.float32, device=self.device)
        self.e_vel = torch.zeros((self.B, E_MAX, 2), dtype=torch.float32, device=self.device)
        self.e_type = torch.zeros((self.B, E_MAX), dtype=torch.long, device=self.device)
        self.e_hp = torch.zeros((self.B, E_MAX), dtype=torch.float32, device=self.device)
        self.e_max_hp = torch.zeros((self.B, E_MAX), dtype=torch.float32, device=self.device)
        self.e_alive = torch.zeros((self.B, E_MAX), dtype=torch.bool, device=self.device)
        self.e_awake = torch.zeros((self.B, E_MAX), dtype=torch.bool, device=self.device)
        self.e_noise_acc = torch.zeros((self.B, E_MAX), dtype=torch.float32, device=self.device)
        self.e_poll_phase = torch.zeros((self.B, E_MAX), dtype=torch.long, device=self.device)
        self.e_init_awake_cnt = torch.ones(self.B, dtype=torch.float32, device=self.device)

        # Exact Vanilla 4x4 macro-cell `LayerActivity` noise grid `[B, 14*14]` (`int32`, `>>= 1` every 2.0s!)
        self.layer_activity = torch.zeros((self.B, NOISE_CELLS), dtype=torch.int32, device=self.device)
        gy_c = torch.arange(NOISE_GRID_N, dtype=torch.float32, device=self.device) * float(NOISE_CELL_SIZE) + 2.0
        gx_c = torch.arange(NOISE_GRID_N, dtype=torch.float32, device=self.device) * float(NOISE_CELL_SIZE) + 2.0
        yy_c, xx_c = torch.meshgrid(gy_c, gx_c, indexing="ij")
        self.noise_cell_xy = torch.stack([xx_c.reshape(-1), yy_c.reshape(-1)], dim=-1)  # [196, 2]

        # Cached pointer index table from the most recent `get_obs()` call `[B, U_MAX, K_ENEMY]`
        self._last_top_ei = torch.zeros((self.B, U_MAX, K_ENEMY), dtype=torch.long, device=self.device)
        self._last_e_mask = torch.zeros((self.B, U_MAX, K_ENEMY), dtype=torch.bool, device=self.device)

        # Episode telemetry accumulators
        self.ep_kills = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_special_kills = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_units_lost = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_bldgs_lost = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_woken_sleepers = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_windup_cancels = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_sniper_strongest_shots = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_sniper_total_shots = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_ptr_enemy_acts = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_ptr_bldg_acts = torch.zeros(self.B, dtype=torch.float32, device=self.device)

        self.reset()

    def _rand(self, shape: Tuple[int, ...]) -> torch.Tensor:
        return torch.rand(shape, generator=self.rng, device=self.device, dtype=torch.float32)

    def _randint(self, low: int, high: int, shape: Tuple[int, ...]) -> torch.Tensor:
        return torch.randint(low, high, shape, generator=self.rng, device=self.device, dtype=torch.long)

    def reset(self, mask: torch.Tensor | None = None) -> Dict[str, torch.Tensor]:
        if mask is None:
            idx = torch.arange(self.B, device=self.device)
        else:
            idx = torch.nonzero(mask, as_tuple=False).squeeze(-1)
            if idx.numel() == 0:
                return self.get_obs()

        n = int(idx.numel())
        self.step_idx[idx] = 0
        self.ep_kills[idx] = 0.0
        self.ep_special_kills[idx] = 0.0
        self.ep_units_lost[idx] = 0.0
        self.ep_bldgs_lost[idx] = 0.0
        self.ep_woken_sleepers[idx] = 0.0
        self.ep_windup_cancels[idx] = 0.0
        self.ep_sniper_strongest_shots[idx] = 0.0
        self.ep_sniper_total_shots[idx] = 0.0
        self.ep_ptr_enemy_acts[idx] = 0.0
        self.ep_ptr_bldg_acts[idx] = 0.0

        # Sample across all 5 tactical scenarios (uniform when `scen_cdf is None`)
        if self.scen_cdf is None:
            scen = self._randint(0, NUM_SCENARIOS, (n,))
        else:
            scen = torch.searchsorted(self.scen_cdf, self._rand((n,))).clamp(0, NUM_SCENARIOS - 1)
        self.scenario_id[idx] = scen

        # Exact vanilla theme `ActivityAwarenessFactor` mod (`AL 0.50`, `BR/FA/TM/VO 1.00`, `DS 1.30`)
        noise_table = torch.tensor([0.50, 1.00, 1.00, 1.00, 1.30], dtype=torch.float32, device=self.device)
        self.map_noise_mul[idx] = noise_table[self._randint(0, 5, (n,))]
        self.e_poll_phase[idx] = self._randint(0, NOISE_POLL_STEPS, (n, E_MAX))

        # Obstacles: 3 rock/lake circles at r = 14..22 around CC (never blocking CC itself)
        obs_ang = self._rand((n, O_MAX)) * (2.0 * math.pi)
        obs_rad_d = 14.5 + self._rand((n, O_MAX)) * 7.5
        obs_r = 2.0 + self._rand((n, O_MAX)) * 1.5
        self.obs_circles[idx, :, 0] = CC_POS[0] + torch.cos(obs_ang) * obs_rad_d
        self.obs_circles[idx, :, 1] = CC_POS[1] + torch.sin(obs_ang) * obs_rad_d
        self.obs_circles[idx, :, 2] = obs_r

        # Buildings: slot 0 = CC (600 HP), slots 1..7 = Tents/Sawmills/Teslas
        self.b_pos[idx, 0, 0] = CC_POS[0]
        self.b_pos[idx, 0, 1] = CC_POS[1]
        self.b_hp[idx, 0] = 600.0
        self.b_max_hp[idx, 0] = 600.0
        b_ang = torch.linspace(0.0, 2.0 * math.pi * (1.0 - 1.0 / (B_MAX - 1)), B_MAX - 1, device=self.device).unsqueeze(0) + self._rand((n, 1)) * 6.28
        b_dist = 5.5 + self._rand((n, B_MAX - 1)) * 4.5
        self.b_pos[idx, 1:, 0] = CC_POS[0] + torch.cos(b_ang) * b_dist
        self.b_pos[idx, 1:, 1] = CC_POS[1] + torch.sin(b_ang) * b_dist
        self.b_hp[idx, 1:] = 65.0
        self.b_max_hp[idx, 1:] = 65.0
        self.b_alive[idx] = True
        self.b_under_atk[idx] = 0.0

        # Clear units & enemies before scenario population
        self.u_alive[idx] = False
        self.u_windup[idx] = 0.0
        self.u_cd[idx] = 0.0
        self.u_prio[idx] = 0
        self.u_noise[idx] = 0.0

        self.e_alive[idx] = False
        self.e_awake[idx] = False
        self.e_vel[idx] = 0.0
        self.e_noise_acc[idx] = 0.0
        self.layer_activity[idx] = 0

        # Random primary front angle per episode for full rotational invariance!
        front_ang = self._rand((n,)) * (2.0 * math.pi)
        fx = torch.cos(front_ang)
        fy = torch.sin(front_ang)

        for sc in range(NUM_SCENARIOS):
            sm = scen == sc
            if not sm.any():
                continue
            si = idx[sm]
            m = int(si.numel())
            fa = front_ang[sm]
            f_x, f_y = fx[sm], fy[sm]

            if sc == 0:
                # Scenario 0: Early Perimeter Defense (4 Rangers + 1 Soldier vs 3 flank breaches + 16 sleepers!)
                self.goal_type[si] = GOAL_PATROL_DEFEND
                self.goal_pos[si, 0] = CC_POS[0] + f_x * 11.0
                self.goal_pos[si, 1] = CC_POS[1] + f_y * 11.0
                self.macro_urgency[si] = 0.45
                self.is_wave[si] = 0.0

                u_types = torch.tensor([0, 0, 0, 0, 1], dtype=torch.long, device=self.device).unsqueeze(0).expand(m, -1)
                self._spawn_units(si, u_types, center_r=8.5, spread=3.5, base_ang=fa)

                e_types = torch.zeros((m, 26), dtype=torch.long, device=self.device)
                e_types[:, :6] = 0    # 6 Walkers
                e_types[:, 6:10] = 1  # 4 Runners
                e_types[:, 10:18] = 0
                e_types[:, 18:24] = 1
                e_types[:, 24:26] = 2  # 2 outer sleeping Chubbies
                awake_m = torch.zeros((m, 26), dtype=torch.bool, device=self.device)
                awake_m[:, :10] = True
                self._spawn_enemies_ring(si, e_types, awake_m, awake_r=(14.5, 21.0), sleep_r=(18.5, 25.0), front_ang=fa, multi_angle=True)

            elif sc == 1:
                # Scenario 1: Frontier Push & Noise Control (3 Rangers + 2 Soldiers + 3 Snipers -> macro clear goal)
                self.goal_type[si] = GOAL_CLEAR_PUSH
                self.goal_pos[si, 0] = CC_POS[0] + f_x * 19.0
                self.goal_pos[si, 1] = CC_POS[1] + f_y * 19.0
                self.macro_urgency[si] = 0.65
                self.is_wave[si] = 0.0

                u_types = torch.tensor([0, 0, 0, 1, 1, 2, 2, 2], dtype=torch.long, device=self.device).unsqueeze(0).expand(m, -1)
                self._spawn_units(si, u_types, center_r=10.0, spread=2.5, base_ang=fa, cluster_front=True)

                e_types = torch.zeros((m, 30), dtype=torch.long, device=self.device)
                e_types[:, :10] = 0
                e_types[:, 10:16] = 1
                e_types[:, 16:18] = 2  # Chubbies
                e_types[:, 18:20] = 3  # Venoms
                e_types[:, 20:28] = 1  # Sleeping flank Runners
                e_types[:, 28:30] = 4  # Sleeping outer Harpies
                awake_m = torch.zeros((m, 30), dtype=torch.bool, device=self.device)
                awake_m[:, :12] = True
                self._spawn_enemies_ring(si, e_types, awake_m, awake_r=(17.0, 23.0), sleep_r=(20.0, 26.0), front_ang=fa, multi_angle=False)

            elif sc == 2:
                # Scenario 2: Special Infected Skirmish (4 Snipers + 2 Soldiers + 2 Rangers vs Venoms + Harpies + Chubbies!)
                self.goal_type[si] = GOAL_CLEAR_PUSH
                self.goal_pos[si, 0] = CC_POS[0] + f_x * 15.0
                self.goal_pos[si, 1] = CC_POS[1] + f_y * 15.0
                self.macro_urgency[si] = 0.85
                self.is_wave[si] = 0.0

                u_types = torch.tensor([2, 2, 2, 2, 1, 1, 0, 0], dtype=torch.long, device=self.device).unsqueeze(0).expand(m, -1)
                self._spawn_units(si, u_types, center_r=10.5, spread=3.0, base_ang=fa, cluster_front=True)

                e_types = torch.zeros((m, 22), dtype=torch.long, device=self.device)
                e_types[:, :8] = 0
                e_types[:, 8:14] = 1
                e_types[:, 14:17] = 2  # 3 Chubbies
                e_types[:, 17:20] = 3  # 3 Venoms
                e_types[:, 20:22] = 4  # 2 Harpies
                awake_m = torch.ones((m, 22), dtype=torch.bool, device=self.device)
                self._spawn_enemies_ring(si, e_types, awake_m, awake_r=(18.0, 24.5), sleep_r=(22.0, 26.0), front_ang=fa, multi_angle=False)

            elif sc == 3:
                # Scenario 3: Wave Defense + Backdoor Flank Leakers (4 Rangers + 4 Snipers + 1 Soldier + 1 Thanatos)
                self.goal_type[si] = GOAL_GARRISON_CHOKE
                self.goal_pos[si, 0] = CC_POS[0] + f_x * 12.5
                self.goal_pos[si, 1] = CC_POS[1] + f_y * 12.5
                self.macro_urgency[si] = 1.0
                self.is_wave[si] = 1.0

                u_types = torch.tensor([0, 0, 0, 0, 1, 2, 2, 2, 2, 3], dtype=torch.long, device=self.device).unsqueeze(0).expand(m, -1)
                self._spawn_units(si, u_types, center_r=10.0, spread=3.5, base_ang=fa, cluster_front=True)

                e_types = torch.zeros((m, 28), dtype=torch.long, device=self.device)
                e_types[:, :11] = 0    # Wave Walkers
                e_types[:, 11:20] = 1  # Wave Runners
                e_types[:, 20:22] = 2  # Wave Chubbies
                e_types[:, 22:23] = 3  # Wave Venom
                e_types[:, 23:24] = 4  # Wave Harpy
                e_types[:, 24:28] = 1  # 4 backdoor flank Runners approaching opposite side!
                awake_m = torch.ones((m, 28), dtype=torch.bool, device=self.device)
                self._spawn_enemies_ring(si, e_types, awake_m, awake_r=(20.5, 26.5), sleep_r=(22.0, 26.5), front_ang=fa, multi_angle=False, backdoor_n=4)

            else:
                # Scenario 4: Early 5-Flank Expansion & Noise Discipline (1:1 mirror of live BR/FA/DS/VO Days 3-10!)
                # 4 Rangers + 1 Soldier defending 7 spread-out outer Tents/Sawmills (up to r=16.5) against
                # 5-direction creeping threats + dense outer sleeping packs (high DS/VO noise sensitivity!).
                self.goal_type[si] = GOAL_PATROL_DEFEND
                self.goal_pos[si, 0] = CC_POS[0] + f_x * 12.0
                self.goal_pos[si, 1] = CC_POS[1] + f_y * 12.0
                self.macro_urgency[si] = 0.70
                self.is_wave[si] = 0.0

                # Exact vanilla S4 noise weights (`BR/FA/TM/VO 1.00`, `DS 1.30`) so Soldier learns DS noise restraint!
                s4_noise = torch.tensor([1.00, 1.00, 1.30, 1.30], dtype=torch.float32, device=self.device)
                self.map_noise_mul[si] = s4_noise[self._randint(0, 4, (m,))]

                # Place 3 inner tents (r=6..9) + 4 exposed outer tents/sawmills (r=11.5..16.5 across asymmetric sectors!)
                b_a4 = fa.unsqueeze(1) + torch.linspace(0.0, 2.0 * math.pi * (6.0 / 7.0), B_MAX - 1, device=self.device).unsqueeze(0) + (self._rand((m, B_MAX - 1)) - 0.5) * 0.45
                b_d4 = torch.zeros((m, B_MAX - 1), dtype=torch.float32, device=self.device)
                b_d4[:, :3] = 6.0 + self._rand((m, 3)) * 3.0
                b_d4[:, 3:] = 11.5 + self._rand((m, B_MAX - 4)) * 5.0
                self.b_pos[si, 1:, 0] = (CC_POS[0] + torch.cos(b_a4) * b_d4).clamp(4.0, ARENA_SIZE - 4.0)
                self.b_pos[si, 1:, 1] = (CC_POS[1] + torch.sin(b_a4) * b_d4).clamp(4.0, ARENA_SIZE - 4.0)

                # Spawn 4 Rangers + 1 Soldier at randomized positions (some initially far from the hottest outer tent!)
                u_types = torch.tensor([0, 0, 0, 0, 1], dtype=torch.long, device=self.device).unsqueeze(0).expand(m, -1)
                self._spawn_units(si, u_types, center_r=9.5, spread=5.0, base_ang=fa + 0.55)

                # 7 creeping awake zombies from 5 flanks + 6 inner-ring idle build-blockers (r=12.5..15.5,
                # mirroring true 900% VO!) + 17 outer sleeping zombies (incl. tight Doom-Village pack!)
                e_types = torch.zeros((m, 30), dtype=torch.long, device=self.device)
                e_types[:, :5] = 0     # 5 creeping Walkers
                e_types[:, 5:7] = 1    # 2 creeping Runners
                e_types[:, 7:11] = 0   # 4 inner-ring space-blocking idle Walkers
                e_types[:, 11:13] = 1  # 2 inner-ring space-blocking idle Runners
                e_types[:, 13:20] = 0  # 7 outer sleeping Walkers
                e_types[:, 20:27] = 1  # 7 outer sleeping Runners (tight Doom-Village pack!)
                e_types[:, 27:30] = 2  # 3 outer sleeping Chubbies
                awake_m = torch.zeros((m, 30), dtype=torch.bool, device=self.device)
                awake_m[:, :7] = True
                self._spawn_enemies_s4_5flank(si, e_types, awake_m, front_ang=fa)

        self.u_init_cnt[idx] = self.u_alive[idx].float().sum(dim=-1).clamp(min=1.0)
        self.e_init_awake_cnt[idx] = (self.e_alive[idx] & self.e_awake[idx]).float().sum(dim=-1).clamp(min=1.0)
        return self.get_obs()

    def _spawn_units(
        self,
        si: torch.Tensor,
        u_types: torch.Tensor,
        center_r: float,
        spread: float,
        base_ang: torch.Tensor,
        cluster_front: bool = False,
    ) -> None:
        m, nu = u_types.shape
        self.u_type[si, :nu] = u_types
        self.u_alive[si, :nu] = True
        max_hp = self.f_specs[u_types, 0]
        self.u_max_hp[si, :nu] = max_hp
        self.u_hp[si, :nu] = max_hp
        if cluster_front:
            ang = base_ang.unsqueeze(1) + (self._rand((m, nu)) - 0.5) * 0.95
            rad = center_r + (self._rand((m, nu)) - 0.5) * spread
        else:
            ang = base_ang.unsqueeze(1) + torch.linspace(0.0, 2.0 * math.pi * (1.0 - 1.0 / max(1, nu)), nu, device=self.device).unsqueeze(0)
            rad = torch.full((m, nu), center_r, device=self.device) + (self._rand((m, nu)) - 0.5) * spread
            is_sol = u_types == 1
            rad = torch.where(is_sol, torch.full_like(rad, 6.0) + self._rand((m, nu)) * 5.0, rad)
        self.u_pos[si, :nu, 0] = (CC_POS[0] + torch.cos(ang) * rad).clamp(3.0, ARENA_SIZE - 3.0)
        self.u_pos[si, :nu, 1] = (CC_POS[1] + torch.sin(ang) * rad).clamp(3.0, ARENA_SIZE - 3.0)

    def _spawn_enemies_ring(
        self,
        si: torch.Tensor,
        e_types: torch.Tensor,
        awake_m: torch.Tensor,
        awake_r: Tuple[float, float],
        sleep_r: Tuple[float, float],
        front_ang: torch.Tensor,
        multi_angle: bool = False,
        backdoor_n: int = 0,
    ) -> None:
        m, ne = e_types.shape
        self.e_type[si, :ne] = e_types
        self.e_alive[si, :ne] = True
        self.e_awake[si, :ne] = awake_m
        max_hp = self.e_specs[e_types, 0]
        self.e_max_hp[si, :ne] = max_hp
        self.e_hp[si, :ne] = max_hp

        if multi_angle:
            breach_offsets = torch.tensor([0.0, 2.1, -2.1], device=self.device)
            b_pick = self._randint(0, 3, (m, ne))
            a_ang = front_ang.unsqueeze(1) + breach_offsets[b_pick] + (self._rand((m, ne)) - 0.5) * 0.45
        else:
            a_ang = front_ang.unsqueeze(1) + (self._rand((m, ne)) - 0.5) * 0.85

        s_ang = self._rand((m, ne)) * (2.0 * math.pi)
        ang = torch.where(awake_m, a_ang, s_ang)

        if backdoor_n > 0:
            ang[:, -backdoor_n:] = front_ang.unsqueeze(1) + math.pi + (self._rand((m, backdoor_n)) - 0.5) * 0.6

        a_rad = awake_r[0] + self._rand((m, ne)) * (awake_r[1] - awake_r[0])
        s_rad = sleep_r[0] + self._rand((m, ne)) * (sleep_r[1] - sleep_r[0])
        rad = torch.where(awake_m, a_rad, s_rad)
        if backdoor_n > 0:
            rad[:, -backdoor_n:] = 15.0 + self._rand((m, backdoor_n)) * 4.0

        self.e_pos[si, :ne, 0] = (CC_POS[0] + torch.cos(ang) * rad).clamp(1.5, ARENA_SIZE - 1.5)
        self.e_pos[si, :ne, 1] = (CC_POS[1] + torch.sin(ang) * rad).clamp(1.5, ARENA_SIZE - 1.5)

    def _spawn_enemies_s4_5flank(
        self,
        si: torch.Tensor,
        e_types: torch.Tensor,
        awake_m: torch.Tensor,
        front_ang: torch.Tensor,
    ) -> None:
        """Spawns 5-direction creeping leakers + a tight outer Doom-Village-like sleeper pack."""
        m, ne = e_types.shape
        self.e_type[si, :ne] = e_types
        self.e_alive[si, :ne] = True
        self.e_awake[si, :ne] = awake_m
        max_hp = self.e_specs[e_types, 0]
        self.e_max_hp[si, :ne] = max_hp
        self.e_hp[si, :ne] = max_hp

        flank5 = torch.linspace(0.0, 2.0 * math.pi * 0.8, 5, device=self.device)
        pick5 = self._randint(0, 5, (m, ne))
        a_ang = front_ang.unsqueeze(1) + flank5[pick5] + (self._rand((m, ne)) - 0.5) * 0.35
        a_rad = 18.0 + self._rand((m, ne)) * 5.5

        # Inner-ring idle build-blockers (slots 7..12): hovering at r=12.5..15.8 across 5 flanks (true 900% VO!)
        slot_idx = torch.arange(ne, device=self.device).unsqueeze(0)
        is_inner_idle = (slot_idx >= 7) & (slot_idx < 13)
        in_ang = front_ang.unsqueeze(1) + flank5[pick5] + (self._rand((m, ne)) - 0.5) * 0.55
        in_rad = 12.5 + self._rand((m, ne)) * 3.3

        # Outer sleepers (slots 13..29): half spread 360 deg at r=19.5..26, half tight Doom-Village pack (20..29)!
        s_ang = self._rand((m, ne)) * (2.0 * math.pi)
        s_rad = 19.5 + self._rand((m, ne)) * 6.0
        nest_ang = front_ang.unsqueeze(1) + 1.25 + (self._rand((m, ne)) - 0.5) * 0.35
        nest_rad = 18.5 + self._rand((m, ne)) * 4.0
        is_nest_slot = slot_idx >= 20
        s_ang = torch.where(is_nest_slot, nest_ang, s_ang)
        s_rad = torch.where(is_nest_slot, nest_rad, s_rad)
        s_ang = torch.where(is_inner_idle, in_ang, s_ang)
        s_rad = torch.where(is_inner_idle, in_rad, s_rad)

        ang = torch.where(awake_m, a_ang, s_ang)
        rad = torch.where(awake_m, a_rad, s_rad)
        self.e_pos[si, :ne, 0] = (CC_POS[0] + torch.cos(ang) * rad).clamp(1.5, ARENA_SIZE - 1.5)
        self.e_pos[si, :ne, 1] = (CC_POS[1] + torch.sin(ang) * rad).clamp(1.5, ARENA_SIZE - 1.5)

    def _compute_8ray_passability(self) -> torch.Tensor:
        """Computes normalized clearance [0..1] along 8 compass rays (max 10 cells) from each unit."""
        dists = torch.tensor([2.5, 5.5, 9.0], dtype=torch.float32, device=self.device)
        pts = self.u_pos[:, :, None, None, :] + self.dir8[None, None, :, None, :] * dists[None, None, None, :, None]
        in_bounds = (pts[..., 0] >= 1.5) & (pts[..., 0] <= ARENA_SIZE - 1.5) & (pts[..., 1] >= 1.5) & (pts[..., 1] <= ARENA_SIZE - 1.5)
        oc = self.obs_circles[:, None, None, None, :, :2]
        orad = self.obs_circles[:, None, None, None, :, 2] + 0.6
        d_obs = torch.norm(pts.unsqueeze(-2) - oc, dim=-1)
        clear_obs = (d_obs > orad).all(dim=-1)
        return (in_bounds & clear_obs).float().mean(dim=-1)

    def _push_out_of_obstacles(self, pos: torch.Tensor) -> torch.Tensor:
        pos = pos.clamp(1.2, ARENA_SIZE - 1.2)
        for o in range(O_MAX):
            oc = self.obs_circles[:, o : o + 1, :2]
            rad = self.obs_circles[:, o : o + 1, 2:3] + 0.45
            delta = pos - oc
            d = torch.norm(delta, dim=-1, keepdim=True).clamp(min=1e-4)
            inside = d < rad
            pushed = oc + (delta / d) * rad
            pos = torch.where(inside, pushed, pos)
        return pos.clamp(1.2, ARENA_SIZE - 1.2)

    def get_obs(self) -> Dict[str, torch.Tensor]:
        B = self.B
        ue_delta = self.e_pos[:, None, :, :] - self.u_pos[:, :, None, :]  # [B, U, E, 2]
        ue_dist = torch.norm(ue_delta, dim=-1)  # [B, U, E]

        # Strict Fog/Vision gate: enemy visible if within vision range of ANY alive unit OR building!
        u_vis = self.f_specs[self.u_type, 9]  # [B, U]
        u_sees_e = (ue_dist <= (u_vis.unsqueeze(-1) + 4.0)) & self.u_alive.unsqueeze(-1)
        be_dist = torch.norm(self.e_pos[:, None, :, :] - self.b_pos[:, :, None, :], dim=-1)  # [B, B_MAX, E]
        b_sees_e = (be_dist <= 13.0) & self.b_alive.unsqueeze(-1)
        e_watched = u_sees_e.any(dim=1) | b_sees_e.any(dim=1)  # [B, E]
        e_vis = self.e_alive & (e_watched | (self.e_awake & (ue_dist.min(dim=1).values <= 24.0)))

        # Per-enemy distance to nearest alive building `[B, E]` & per-building nearest visible enemy `[B, B_MAX]`
        e_min_b_d = torch.where(self.b_alive[:, :, None], be_dist, torch.full_like(be_dist, 999.0)).min(dim=1).values  # [B, E]
        b_min_vis_e_d = torch.where(e_vis[:, None, :], be_dist, torch.full_like(be_dist, 999.0)).min(dim=-1).values  # [B, B_MAX]
        global_min_e_b = torch.where(self.b_alive, b_min_vis_e_d, torch.full_like(b_min_vis_e_d, 999.0)).min(dim=-1).values  # [B]

        # Global Emergency Alert Summary
        b_threat = torch.where(self.b_alive, (16.0 - b_min_vis_e_d).clamp(min=0.0) / 16.0 + self.b_under_atk * 1.5, torch.full_like(b_min_vis_e_d, -1.0))
        top_b_val, top_b_idx = b_threat.max(dim=-1)
        alert_pos = self.b_pos[torch.arange(B, device=self.device), top_b_idx]
        alert_urg = top_b_val.clamp(0.0, 2.0) / 2.0
        u_to_alert = torch.norm(self.u_pos - alert_pos[:, None, :], dim=-1)
        allies_near_alert = ((u_to_alert <= 8.5) & self.u_alive).float().sum(dim=-1)

        # --- 1. Self + Macro Goal + Global Summary Features [B, U, 38] ---
        sf = torch.zeros((B, U_MAX, SELF_FEAT_DIM), dtype=torch.float32, device=self.device)
        sf.scatter_(2, self.u_type.unsqueeze(-1), 1.0)  # 0..3
        sf[:, :, 4] = (self.u_hp / self.u_max_hp.clamp(min=1.0)).clamp(0.0, 1.0)
        u_windup_req = self.f_specs[self.u_type, 5].clamp(min=0.1)
        u_cd_req = self.f_specs[self.u_type, 6].clamp(min=0.1)
        sf[:, :, 5] = (self.u_windup / u_windup_req).clamp(0.0, 1.0)
        sf[:, :, 6] = (self.u_cd / u_cd_req).clamp(0.0, 1.0)
        sf[:, :, 7] = self.u_prio.float()
        sf[:, :, 8] = self.u_alive.float()

        rel_cc = torch.tensor(CC_POS, device=self.device)[None, None, :] - self.u_pos
        cc_d = torch.norm(rel_cc, dim=-1)
        sf[:, :, 9] = (cc_d / 28.0).clamp(0.0, 1.5)
        sf[:, :, 10] = (rel_cc[..., 0] / 28.0).clamp(-1.5, 1.5)
        sf[:, :, 11] = (rel_cc[..., 1] / 28.0).clamp(-1.5, 1.5)
        sf[:, :, 12] = (self.u_noise / 30.0).clamp(0.0, 2.0)
        sf[:, :, 13:21] = self._compute_8ray_passability()

        goal_oh = torch.zeros((B, 4), dtype=torch.float32, device=self.device)
        goal_oh.scatter_(1, self.goal_type.unsqueeze(-1), 1.0)
        sf[:, :, 21:25] = goal_oh[:, None, :].expand(-1, U_MAX, -1)
        rel_goal = self.goal_pos[:, None, :] - self.u_pos
        goal_d = torch.norm(rel_goal, dim=-1)
        sf[:, :, 25] = (rel_goal[..., 0] / 28.0).clamp(-1.5, 1.5)
        sf[:, :, 26] = (rel_goal[..., 1] / 28.0).clamp(-1.5, 1.5)
        sf[:, :, 27] = (goal_d / 28.0).clamp(0.0, 1.5)
        sf[:, :, 28] = self.macro_urgency[:, None].expand(-1, U_MAX)

        rel_al = alert_pos[:, None, :] - self.u_pos
        sf[:, :, 29] = (rel_al[..., 0] / 28.0).clamp(-1.5, 1.5)
        sf[:, :, 30] = (rel_al[..., 1] / 28.0).clamp(-1.5, 1.5)
        sf[:, :, 31] = alert_urg[:, None].expand(-1, U_MAX)
        sf[:, :, 32] = (allies_near_alert[:, None] / 6.0).clamp(0.0, 2.0).expand(-1, U_MAX)
        sf[:, :, 33] = (self.u_alive.float().sum(dim=-1, keepdim=True) / self.u_init_cnt.unsqueeze(-1)).clamp(0.0, 1.0).expand(-1, U_MAX)
        sf[:, :, 34] = ((self.e_alive & self.e_awake).float().sum(dim=-1, keepdim=True) / 30.0).clamp(0.0, 1.5).expand(-1, U_MAX)
        sf[:, :, 35] = self.is_wave[:, None].expand(-1, U_MAX)
        sf[:, :, 36] = (self.map_noise_mul[:, None] / 2.0).expand(-1, U_MAX)
        sf[:, :, 37] = (global_min_e_b[:, None] / 20.0).clamp(0.0, 1.5).expand(-1, U_MAX)

        # --- 2. Hybrid Top-16 Visible Enemy Tokens [B, U, 16, 12] ---
        # Slots 0..7: 8 closest visible zombies to *self*
        # Slots 8..15: 8 most threatening visible zombies closest to *ANY building* (deduplicated!)
        masked_ue_d = torch.where(e_vis[:, None, :], ue_dist, torch.full_like(ue_dist, 1e4))
        near_d, near_i = torch.topk(masked_ue_d, k=8, dim=-1, largest=False)
        valid_near = near_d < 9000.0

        base_thr_d = torch.where(e_vis, e_min_b_d - torch.where(self.e_awake, 4.0, 0.0), torch.full_like(e_min_b_d, 1e4))
        base_d_u = base_thr_d[:, None, :].expand(-1, U_MAX, -1).clone()
        cur_vals = base_d_u.gather(2, near_i)
        base_d_u.scatter_(2, near_i, torch.where(valid_near, torch.full_like(near_d, 1e4), cur_vals))
        thr_d, thr_i = torch.topk(base_d_u, k=8, dim=-1, largest=False)
        valid_thr = thr_d < 9000.0

        top_ei = torch.cat([near_i, thr_i], dim=-1)  # [B, U, 16]
        top_ed = torch.gather(masked_ue_d, 2, top_ei)
        e_tok_mask = torch.cat([valid_near, valid_thr], dim=-1)  # [B, U, 16]

        # Cache pointer targets for next `step()`
        self._last_top_ei = top_ei
        self._last_e_mask = e_tok_mask

        # Count how many alive teammates are strictly closer to each selected enemy than self!
        u_eff_d = torch.where(self.u_alive[:, :, None], ue_dist, torch.full_like(ue_dist, 1e4))  # [B, U, E]
        allies_closer_all = (u_eff_d[:, None, :, :] < (ue_dist[:, :, None, :] - 0.75)).sum(dim=2).float()  # [B, U, E]
        sel_allies_closer = torch.gather(allies_closer_all, 2, top_ei)

        flat_b = torch.arange(B, device=self.device)[:, None, None].expand(-1, U_MAX, K_ENEMY)
        sel_e_pos = self.e_pos[flat_b, top_ei]
        sel_e_vel = self.e_vel[flat_b, top_ei]
        sel_e_type = self.e_type[flat_b, top_ei]
        sel_e_hp = self.e_hp[flat_b, top_ei] / self.e_max_hp[flat_b, top_ei].clamp(min=1.0)
        sel_e_aw = self.e_awake[flat_b, top_ei].float()
        sel_e_wat = e_watched[flat_b, top_ei].float()
        sel_e_prio = self.e_specs[sel_e_type, 6] / 7.0
        sel_e_bdist = e_min_b_d[flat_b, top_ei]
        sel_e_rel = sel_e_pos - self.u_pos[:, :, None, :]

        e_tok = torch.zeros((B, U_MAX, K_ENEMY, ENEMY_FEAT_DIM), dtype=torch.float32, device=self.device)
        e_tok[..., 0] = (sel_e_rel[..., 0] / 24.0).clamp(-1.5, 1.5)
        e_tok[..., 1] = (sel_e_rel[..., 1] / 24.0).clamp(-1.5, 1.5)
        e_tok[..., 2] = (top_ed / 24.0).clamp(0.0, 1.5)
        e_tok[..., 3] = sel_e_type.float() / 5.0
        e_tok[..., 4] = sel_e_hp.clamp(0.0, 1.0)
        e_tok[..., 5] = sel_e_aw
        e_tok[..., 6] = sel_e_wat
        e_tok[..., 7] = sel_e_prio
        e_tok[..., 8] = (sel_e_vel[..., 0] / 5.0).clamp(-1.5, 1.5)
        e_tok[..., 9] = (sel_e_vel[..., 1] / 5.0).clamp(-1.5, 1.5)
        e_tok[..., 10] = (sel_e_bdist / 20.0).clamp(0.0, 1.5)
        e_tok[..., 11] = (sel_allies_closer / 4.0).clamp(0.0, 1.5)
        e_tok = e_tok * e_tok_mask.unsqueeze(-1).float()

        # --- 3. Top-K Nearest Alive Ally Tokens [B, U, 8, 8] ---
        uu_delta = self.u_pos[:, None, :, :] - self.u_pos[:, :, None, :]
        uu_dist = torch.norm(uu_delta, dim=-1)
        eye_u = torch.eye(U_MAX, dtype=torch.bool, device=self.device).unsqueeze(0)
        ally_valid = self.u_alive[:, None, :] & (~eye_u)
        masked_uu_d = torch.where(ally_valid, uu_dist, torch.full_like(uu_dist, 1e4))
        top_ad, top_ai = torch.topk(masked_uu_d, k=K_ALLY, dim=-1, largest=False)
        a_tok_mask = top_ad < 9000.0

        flat_ba = torch.arange(B, device=self.device)[:, None, None].expand(-1, U_MAX, K_ALLY)
        sel_a_pos = self.u_pos[flat_ba, top_ai]
        sel_a_type = self.u_type[flat_ba, top_ai]
        sel_a_hp = self.u_hp[flat_ba, top_ai] / self.u_max_hp[flat_ba, top_ai].clamp(min=1.0)
        sel_a_prio = self.u_prio[flat_ba, top_ai].float()
        sel_a_loud = (self.u_noise[flat_ba, top_ai] / 15.0).clamp(0.0, 1.5)
        sel_a_rel = sel_a_pos - self.u_pos[:, :, None, :]

        a_tok = torch.zeros((B, U_MAX, K_ALLY, ALLY_FEAT_DIM), dtype=torch.float32, device=self.device)
        a_tok[..., 0] = (sel_a_rel[..., 0] / 24.0).clamp(-1.5, 1.5)
        a_tok[..., 1] = (sel_a_rel[..., 1] / 24.0).clamp(-1.5, 1.5)
        a_tok[..., 2] = (top_ad / 24.0).clamp(0.0, 1.5)
        a_tok[..., 3] = sel_a_type.float() / 3.0
        a_tok[..., 4] = sel_a_hp.clamp(0.0, 1.0)
        a_tok[..., 5] = sel_a_prio
        a_tok[..., 6] = a_tok_mask.float()
        a_tok[..., 7] = sel_a_loud
        a_tok = a_tok * a_tok_mask.unsqueeze(-1).float()

        # --- 4. Building Tokens [B, U, 8, 8] ---
        ub_rel = self.b_pos[:, None, :, :] - self.u_pos[:, :, None, :]  # [B, U, 8, 2]
        ub_dist = torch.norm(ub_rel, dim=-1)  # [B, U, 8]
        # Count alive teammates currently guarding each building (within 7.5 cells of b_pos)
        allies_guarding_b = ((ub_dist <= 7.5) & self.u_alive.unsqueeze(-1)).float().sum(dim=1)  # [B, 8]
        b_tok_mask = self.b_alive[:, None, :].expand(-1, U_MAX, -1)
        b_tok = torch.zeros((B, U_MAX, K_BLDG, BLDG_FEAT_DIM), dtype=torch.float32, device=self.device)
        b_tok[..., 0] = (ub_rel[..., 0] / 24.0).clamp(-1.5, 1.5)
        b_tok[..., 1] = (ub_rel[..., 1] / 24.0).clamp(-1.5, 1.5)
        b_tok[..., 2] = (ub_dist / 24.0).clamp(0.0, 1.5)
        b_tok[..., 3] = (self.b_hp / self.b_max_hp.clamp(min=1.0))[:, None, :].expand(-1, U_MAX, -1)
        b_tok[..., 4] = self.b_under_atk[:, None, :].expand(-1, U_MAX, -1)
        b_tok[:, :, 0, 5] = 1.0  # Slot 0 = CommandCenter
        b_tok[..., 6] = (b_min_vis_e_d[:, None, :] / 20.0).clamp(0.0, 1.5).expand(-1, U_MAX, -1)
        b_tok[..., 7] = (allies_guarding_b[:, None, :] / 3.0).clamp(0.0, 1.5).expand(-1, U_MAX, -1)
        b_tok = b_tok * b_tok_mask.unsqueeze(-1).float()

        return {
            "self_feat": sf,
            "enemy_tokens": e_tok,
            "enemy_mask": e_tok_mask,
            "ally_tokens": a_tok,
            "ally_mask": a_tok_mask,
            "bldg_tokens": b_tok,
            "bldg_mask": b_tok_mask,
            "unit_alive": self.u_alive.clone(),
        }

    def step(self, actions: torch.Tensor) -> Tuple[Dict[str, torch.Tensor], torch.Tensor, torch.Tensor, Dict[str, torch.Tensor]]:
        """Advances all `B` arenas by `dt = 0.25s`.
        `actions`: Long tensor `[B, U_MAX]` in `0..36`.
        Returns `(obs, rewards [B, U_MAX], dones [B], info)`.
        """
        B = self.B
        self.step_idx += 1
        # Exact Vanilla `ZXSystemGameLevel`: every 60 IA ticks (`2.0s = 8 * 0.25s`), `LayerActivity[gx, gy] >>= 1`!
        decay_due = (self.step_idx % NOISE_DECAY_STEPS) == 0
        if decay_due.any():
            self.layer_activity[decay_due] = torch.bitwise_right_shift(self.layer_activity[decay_due], 1)
        self.b_under_atk.mul_(0.50)

        unit_rew = torch.zeros((B, U_MAX), dtype=torch.float32, device=self.device)
        team_rew = torch.zeros(B, dtype=torch.float32, device=self.device)

        u_speed = self.f_specs[self.u_type, 2]
        u_range = self.f_specs[self.u_type, 3]
        u_dmg = self.f_specs[self.u_type, 4]
        u_wind_req = self.f_specs[self.u_type, 5]
        u_cd_req = self.f_specs[self.u_type, 6]
        u_shot_noise = self.f_specs[self.u_type, 7]
        u_splash = self.f_specs[self.u_type, 8]
        u_armor = self.f_specs[self.u_type, 1]
        u_vfac = self.f_specs[self.u_type, 10]

        # 1. Target Priority Switches (Actions 10 & 11 — instant, do NOT cancel windup!)
        sw_strong = (actions == ACT_SET_STRONGEST) & self.u_alive
        sw_near = (actions == ACT_SET_NEAREST) & self.u_alive
        self.u_prio = torch.where(sw_strong, torch.ones_like(self.u_prio), self.u_prio)
        self.u_prio = torch.where(sw_near, torch.zeros_like(self.u_prio), self.u_prio)

        # 2. Movement vs Combat Windup Resolution (Base + Enemy Pointer + Building Guard Pointer!)
        ue_delta = self.e_pos[:, None, :, :] - self.u_pos[:, :, None, :]
        ue_dist = torch.norm(ue_delta, dim=-1)
        in_range = (ue_dist <= u_range.unsqueeze(-1)) & self.e_alive[:, None, :]
        awake_in_range = in_range & self.e_awake[:, None, :]

        b_idx_u = torch.arange(B, device=self.device)[:, None].expand(-1, U_MAX)

        # Pointer action decoding
        is_ptr_e = (actions >= ACT_ENGAGE_ENEMY_0) & (actions < ACT_GUARD_BLDG_0) & self.u_alive
        is_ptr_b = (actions >= ACT_GUARD_BLDG_0) & (actions < NUM_MICRO_ACTIONS) & self.u_alive
        self.ep_ptr_enemy_acts += is_ptr_e.float().sum(dim=-1)
        self.ep_ptr_bldg_acts += is_ptr_b.float().sum(dim=-1)

        ptr_e_slot = (actions - ACT_ENGAGE_ENEMY_0).clamp(0, K_ENEMY - 1)
        ptr_e_idx = torch.gather(self._last_top_ei, 2, ptr_e_slot.unsqueeze(-1)).squeeze(-1)  # [B, U]
        ptr_e_valid = is_ptr_e & torch.gather(self._last_e_mask, 2, ptr_e_slot.unsqueeze(-1)).squeeze(-1) & self.e_alive[b_idx_u, ptr_e_idx]
        ptr_e_dist = torch.gather(ue_dist, 2, ptr_e_idx.unsqueeze(-1)).squeeze(-1)
        ptr_e_in_range = ptr_e_valid & (ptr_e_dist <= u_range)
        # Attack-move toward pointed enemy `k`: stops to shoot if pointed enemy is in range OR an awake blocker is within 0.85*range
        awake_blocker = (ue_dist <= (u_range * 0.85).unsqueeze(-1)) & self.e_alive[:, None, :] & self.e_awake[:, None, :]
        want_ptr_e_move = ptr_e_valid & (~ptr_e_in_range) & (~awake_blocker.any(dim=-1))

        # Building guard pointer: stand 4.5 cells outward from outer building `m`,
        # or on the unit's own side of the 5x5 CommandCenter exterior (r=4.2) so units never stack into 1 Venom pixel!
        ptr_b_slot = (actions - ACT_GUARD_BLDG_0).clamp(0, K_BLDG - 1)
        ptr_b_valid = is_ptr_b & self.b_alive[b_idx_u, ptr_b_slot]
        b_sel_pos = self.b_pos[b_idx_u, ptr_b_slot]  # [B, U, 2]
        cc_t = torch.tensor(CC_POS, device=self.device)[None, None, :]
        b_out_vec = b_sel_pos - cc_t
        b_out_n = torch.norm(b_out_vec, dim=-1, keepdim=True).clamp(min=1e-4)
        u_cc_vec = self.u_pos - cc_t
        u_cc_n = torch.norm(u_cc_vec, dim=-1, keepdim=True).clamp(min=1e-4)
        cc_ring_pt = cc_t + (u_cc_vec / u_cc_n) * 4.2
        guard_pt = torch.where((ptr_b_slot == 0).unsqueeze(-1), cc_ring_pt, b_sel_pos + (b_out_vec / b_out_n) * 4.5)
        guard_pt = guard_pt.clamp(2.0, ARENA_SIZE - 2.0)
        guard_delta = guard_pt - self.u_pos
        guard_dist = torch.norm(guard_delta, dim=-1)
        # Move to guard building if > 2.5 cells away (and not blocked by close awake enemy)
        want_ptr_b_move = ptr_b_valid & (guard_dist > 2.5) & (~awake_blocker.any(dim=-1))

        is_dir_move = (actions >= ACT_MOVE_0) & (actions < ACT_MOVE_0 + 8)
        has_awake_enemy = (self.e_alive & self.e_awake).any(dim=-1, keepdim=True)
        want_atk_move = (actions == ACT_ATTACK_NEAREST) & (~in_range.any(dim=-1)) & has_awake_enemy
        goal_delta = self.goal_pos[:, None, :] - self.u_pos
        goal_dist = torch.norm(goal_delta, dim=-1)
        want_goal_move = (actions == ACT_MOVE_GOAL) & ((goal_dist > 3.5) | (~in_range.any(dim=-1)))

        moving = (is_dir_move | want_atk_move | want_goal_move | want_ptr_e_move | want_ptr_b_move) & self.u_alive

        # Track real windup cancellation
        canceled_windup = moving & (self.u_windup > 0.15)
        self.ep_windup_cancels += canceled_windup.float().sum(dim=-1)
        self.u_windup = torch.where(moving, torch.zeros_like(self.u_windup), self.u_windup)

        # Compute movement displacement vectors
        move_vec = torch.zeros((B, U_MAX, 2), dtype=torch.float32, device=self.device)
        dir_idx = (actions - ACT_MOVE_0).clamp(0, 7)
        move_vec = torch.where(is_dir_move.unsqueeze(-1), self.dir8[dir_idx], move_vec)

        e_cand_d = torch.where(self.e_alive[:, None, :] & self.e_awake[:, None, :], ue_dist, torch.full_like(ue_dist, 1e4))
        near_e_idx = e_cand_d.argmin(dim=-1)
        near_e_vec = self.e_pos[b_idx_u, near_e_idx] - self.u_pos
        near_e_norm = torch.norm(near_e_vec, dim=-1, keepdim=True).clamp(min=1e-4)
        move_vec = torch.where(want_atk_move.unsqueeze(-1), near_e_vec / near_e_norm, move_vec)

        goal_norm = goal_dist.unsqueeze(-1).clamp(min=1e-4)
        move_vec = torch.where(want_goal_move.unsqueeze(-1), goal_delta / goal_norm, move_vec)

        ptr_e_vec = self.e_pos[b_idx_u, ptr_e_idx] - self.u_pos
        ptr_e_norm = torch.norm(ptr_e_vec, dim=-1, keepdim=True).clamp(min=1e-4)
        move_vec = torch.where(want_ptr_e_move.unsqueeze(-1), ptr_e_vec / ptr_e_norm, move_vec)

        guard_norm = guard_dist.unsqueeze(-1).clamp(min=1e-4)
        move_vec = torch.where(want_ptr_b_move.unsqueeze(-1), guard_delta / guard_norm, move_vec)

        self.u_pos = torch.where(
            moving.unsqueeze(-1),
            self._push_out_of_obstacles(self.u_pos + move_vec * (u_speed * DT).unsqueeze(-1)),
            self.u_pos,
        )

        # Recompute distances after friendly movement
        ue_delta = self.e_pos[:, None, :, :] - self.u_pos[:, :, None, :]
        ue_dist = torch.norm(ue_delta, dim=-1)
        in_range = (ue_dist <= u_range.unsqueeze(-1)) & self.e_alive[:, None, :]

        # 3. Friendly Firing (Respecting Exact Windup, Cooldown, Target Priority & Explicit Enemy Pointer!)
        self.u_cd = (self.u_cd - DT).clamp(min=0.0)
        # Allow a unit holding inner CC (`ACT_GUARD_BLDG_0`) to shoot ONLY awake threats (noise discipline for Soldier!)
        hold_cc_silent = ptr_b_valid & (ptr_b_slot == 0) & (~awake_in_range.any(dim=-1))
        can_aim = self.u_alive & (~moving) & (~hold_cc_silent) & (self.u_cd <= 0.0) & in_range.any(dim=-1)
        self.u_windup = torch.where(can_aim, self.u_windup + DT, torch.where(moving, torch.zeros_like(self.u_windup), self.u_windup * 0.5))
        firing = can_aim & (self.u_windup >= u_wind_req)

        e_rank = self.e_specs[self.e_type, 6][:, None, :].expand(-1, U_MAX, -1)
        score_near = -ue_dist
        score_strong = e_rank * 50.0 - ue_dist
        t_score = torch.where(self.u_prio.unsqueeze(-1) == 1, score_strong, score_near)
        # Explicit enemy pointer focus-fire boost if pointed enemy is in range!
        ptr_bonus = torch.zeros_like(t_score)
        ptr_bonus.scatter_(2, ptr_e_idx.unsqueeze(-1), torch.where(ptr_e_valid, 500.0, 0.0).unsqueeze(-1))
        t_score = t_score + ptr_bonus
        t_score = torch.where(in_range, t_score, torch.full_like(t_score, -1e6))
        tgt_e = t_score.argmax(dim=-1)

        sniper_fire = firing & (self.u_type == 2)
        self.ep_sniper_total_shots += sniper_fire.float().sum(dim=-1)
        self.ep_sniper_strongest_shots += (sniper_fire & (self.u_prio == 1)).float().sum(dim=-1)

        e_dmg_taken = torch.zeros((B, E_MAX), dtype=torch.float32, device=self.device)
        e_hp_before = self.e_hp.clone()
        e_alive_before = self.e_alive.clone()

        shot_dmg = torch.where(firing, u_dmg, torch.zeros_like(u_dmg))
        e_dmg_taken.scatter_add_(1, tgt_e, shot_dmg)

        has_splash = firing & (u_splash > 0.1)
        splash_hits = torch.zeros((B, U_MAX), dtype=torch.float32, device=self.device)
        if has_splash.any():
            tgt_pos = self.e_pos[b_idx_u, tgt_e]
            spl_d = torch.norm(self.e_pos[:, None, :, :] - tgt_pos[:, :, None, :], dim=-1)
            in_spl = (spl_d <= u_splash.unsqueeze(-1)) & has_splash.unsqueeze(-1) & self.e_alive[:, None, :]
            not_direct = torch.arange(E_MAX, device=self.device)[None, None, :] != tgt_e.unsqueeze(-1)
            spl_mask = in_spl & not_direct
            splash_hits = spl_mask.float().sum(dim=-1)
            spl_add = torch.where(spl_mask, (u_dmg * 0.60).unsqueeze(-1), torch.zeros_like(spl_d))
            e_dmg_taken += spl_add.sum(dim=1)

        # Exact vanilla `CLife.#=zXdArBkQ=` physical armor mitigation (`max(1, dmg * (1 - Armor))`)
        e_armor = self.e_specs[self.e_type, 10]
        e_dmg_eff = e_dmg_taken * (1.0 - e_armor)
        self.e_hp = (self.e_hp - e_dmg_eff).clamp(min=0.0)
        e_actual_dmg = (e_hp_before - self.e_hp).clamp(min=0.0)
        e_killed_now = e_alive_before & (self.e_hp <= 0.0)
        self.e_alive = self.e_alive & (~e_killed_now)

        self.u_windup = torch.where(firing, torch.zeros_like(self.u_windup), self.u_windup)
        self.u_cd = torch.where(firing, u_cd_req, self.u_cd)

        # Exact Vanilla `ZXLevelState.#=zyCDkSQE=`: accumulate per-shot `Activity` into shooter's 4x4 macro-cell!
        ux_g = (self.u_pos[:, :, 0].long() >> 2).clamp(0, NOISE_GRID_N - 1)
        uy_g = (self.u_pos[:, :, 1].long() >> 2).clamp(0, NOISE_GRID_N - 1)
        u_gflat = uy_g * NOISE_GRID_N + ux_g  # [B, U]
        if firing.any():
            shot_act_i = torch.where(
                firing,
                u_shot_noise.round().to(torch.int32),
                torch.zeros_like(u_gflat, dtype=torch.int32),
            )
            self.layer_activity.scatter_add_(1, u_gflat, shot_act_i)

        # Unit noise readout (`sf[:, :, 12]` & ally token) = live `LayerActivity[ux>>2, uy>>2]` of the unit's current
        # 4x4 macro-cell -> immediately drops to 0 when the unit sidesteps 4 cells into a clean adjacent macro-cell!
        self.u_noise = torch.where(
            self.u_alive,
            torch.gather(self.layer_activity, 1, u_gflat).float(),
            torch.zeros_like(self.u_noise),
        )

        # Compute kill rewards
        e_kill_val = self.e_specs[self.e_type, 9]
        kill_rew = torch.where(e_killed_now, e_kill_val, torch.zeros_like(e_kill_val)).sum(dim=-1)
        team_rew += kill_rew
        self.ep_kills += e_killed_now.float().sum(dim=-1)
        self.ep_special_kills += (e_killed_now & (self.e_type >= 2)).float().sum(dim=-1)

        tgt_rank = self.e_specs[self.e_type[b_idx_u, tgt_e], 6]
        wave_m = self.is_wave > 0.5
        unit_rew += torch.where(firing, 0.05 + 0.025 * tgt_rank, torch.zeros_like(u_dmg))
        if wave_m.any():
            wm_u = wave_m.unsqueeze(-1)
            unit_rew += torch.where(wm_u & firing, 0.06 + 0.12 * splash_hits, torch.zeros_like(u_dmg))
            team_rew += torch.where(wave_m, 0.004 * e_actual_dmg.sum(dim=-1), torch.zeros_like(team_rew))

        # 4. Zombie Awakening (Aggro Vision OR Exact Vanilla 4x4 `LayerActivity` Single-Cell `max(cell*num3/d^2)`!)
        e_aggro_vis = self.e_specs[self.e_type, 4]
        min_u_to_e = torch.where(self.u_alive[:, :, None], ue_dist, torch.full_like(ue_dist, 999.0)).min(dim=1).values
        be_dist = torch.norm(self.e_pos[:, None, :, :] - self.b_pos[:, :, None, :], dim=-1)
        min_b_to_e = torch.where(self.b_alive[:, :, None], be_dist, torch.full_like(be_dist, 999.0)).min(dim=1).values

        # Bonus for intercepting OR silently clearing zombies inside the inner build-clearance ring!
        e_cc_d = torch.norm(self.e_pos - torch.tensor(CC_POS, device=self.device)[None, None, :], dim=-1)
        close_b_killed = e_killed_now & ((min_b_to_e <= 10.5) | (e_cc_d <= 15.8))
        team_rew += 0.45 * close_b_killed.float().sum(dim=-1)

        seen_by_e = (min_u_to_e <= e_aggro_vis) | (min_b_to_e <= (e_aggro_vis + 1.0))
        heard_by_e = torch.zeros((B, E_MAX), dtype=torch.bool, device=self.device)
        # Exact vanilla `ZXBehaviour.cs` L1325: staggered per-zombie 240-tick (8.0s) `LayerActivity` hearing poll!
        poll_due_e = (((self.step_idx[:, None] + self.e_poll_phase) % NOISE_POLL_STEPS) == 0) & self.e_alive & (~self.e_awake)
        poll_due = poll_due_e.any(dim=-1) & (self.layer_activity.max(dim=-1).values > 0)
        if poll_due.any():
            pb = torch.nonzero(poll_due, as_tuple=False).squeeze(-1)
            ep_p = self.e_pos[pb]  # [Bp, E, 2]
            la_p = self.layer_activity[pb].float()  # [Bp, 196]
            # Exact vanilla `Cell.Distance2To(point)` (`>= 1`) & `WatchRange * 4` hearing radius (20..36 cells)
            d2_ec = ((ep_p[:, :, None, :] - self.noise_cell_xy[None, None, :, :]) ** 2).sum(dim=-1).clamp(min=1.0)
            hear_r = e_aggro_vis[pb] * 4.0
            in_hear = d2_ec <= (hear_r * hear_r).unsqueeze(-1)
            # Exact vanilla `num3 = (int)(20f * ActivityAwarenessFactor)` scaled by map theme `map_noise_mul`
            e_alpha = self.e_specs[self.e_type[pb], 5]
            num3 = torch.floor(20.0 * e_alpha * self.map_noise_mul[pb].unsqueeze(-1)).unsqueeze(-1)
            # Exact vanilla integer division `num6 * num3 / num7`, taking MAX single macro-cell (NEVER sum!)
            cell_score = torch.where(in_hear, torch.floor((la_p[:, None, :] * num3) / d2_ec), torch.zeros_like(d2_ec))
            max_score = cell_score.max(dim=-1).values  # [Bp, E]
            self.e_noise_acc[pb] = max_score
            roll_100 = torch.randint(0, 100, max_score.shape, generator=self.rng, device=self.device).float()
            heard_by_e[pb] = poll_due_e[pb] & (max_score > 0.0) & (roll_100 < max_score)
        else:
            self.e_noise_acc.zero_()
        newly_woken = self.e_alive & (~self.e_awake) & (seen_by_e | heard_by_e | (e_dmg_taken > 0.0))
        self.e_awake = self.e_awake | newly_woken
        # ONLY penalize reckless noise/bump pulls (`heard_by_e | seen_by_e` without intentional silent pick)
        # so silent Rangers proactively sniping lone inner-ring build-blockers are rewarded, not punished!
        reckless_woken = newly_woken & (~(e_dmg_taken > 0.0))
        n_woken = reckless_woken.float().sum(dim=-1)
        self.ep_woken_sleepers += n_woken
        team_rew -= (0.16 + 0.10 * (self.map_noise_mul - 1.0).clamp(min=0.0)) * n_woken

        # 5. Awake Zombie Movement & Attacks (Melee + Venom Ranged AOE + Building Infection Cascade!)
        active_e = self.e_alive & self.e_awake
        e_speed = self.e_specs[self.e_type, 1]
        e_range = self.e_specs[self.e_type, 2]
        e_dps = self.e_specs[self.e_type, 3]
        e_is_venom = self.e_specs[self.e_type, 7] > 0.5
        e_spl_r = self.e_specs[self.e_type, 8]

        u_d_for_e = torch.where(self.u_alive[:, :, None], ue_dist, torch.full_like(ue_dist, 999.0))
        near_u_d, near_u_i = u_d_for_e.min(dim=1)
        b_d_for_e = torch.where(self.b_alive[:, :, None], be_dist, torch.full_like(be_dist, 999.0))
        near_b_d, near_b_i = b_d_for_e.min(dim=1)

        pick_unit = near_u_d <= (near_b_d + 2.5)
        b_idx_e = torch.arange(B, device=self.device)[:, None].expand(-1, E_MAX)
        tgt_pos_u = self.u_pos[b_idx_e, near_u_i]
        tgt_pos_b = self.b_pos[b_idx_e, near_b_i]
        e_tgt_pos = torch.where(pick_unit.unsqueeze(-1), tgt_pos_u, tgt_pos_b)
        e_tgt_d = torch.where(pick_unit, near_u_d, near_b_d)

        e_in_atk = active_e & (e_tgt_d <= e_range)
        e_moving = active_e & (~e_in_atk) & (e_tgt_d < 500.0)
        e_dir = e_tgt_pos - self.e_pos
        e_dir_n = torch.norm(e_dir, dim=-1, keepdim=True).clamp(min=1e-4)
        e_step_v = torch.where(e_moving.unsqueeze(-1), (e_dir / e_dir_n) * e_speed.unsqueeze(-1), torch.zeros_like(self.e_pos))
        self.e_vel = e_step_v
        self.e_pos = torch.where(e_moving.unsqueeze(-1), self._push_out_of_obstacles(self.e_pos + e_step_v * DT), self.e_pos)

        # Zombie damage to units
        u_hp_before = self.u_hp.clone()
        u_alive_before = self.u_alive.clone()
        u_dmg_phys = torch.zeros((B, U_MAX), dtype=torch.float32, device=self.device)
        u_dmg_ven = torch.zeros((B, U_MAX), dtype=torch.float32, device=self.device)

        hit_u = e_in_atk & pick_unit
        hit_u_phys = torch.where(hit_u & (~e_is_venom), e_dps * DT, torch.zeros_like(e_dps))
        u_dmg_phys.scatter_add_(1, near_u_i, hit_u_phys)

        hit_u_ven = hit_u & e_is_venom
        if hit_u_ven.any():
            v_center = tgt_pos_u
            vu_d = torch.norm(self.u_pos[:, :, None, :] - v_center[:, None, :, :], dim=-1)
            in_v_spl = (vu_d <= e_spl_r[:, None, :]) & hit_u_ven[:, None, :] & self.u_alive[:, :, None]
            u_dmg_ven += torch.where(in_v_spl, (e_dps * DT)[:, None, :], torch.zeros_like(vu_d)).sum(dim=-1)

        total_u_dmg = u_dmg_phys * (1.0 - u_armor) + u_dmg_ven * u_vfac
        self.u_hp = (self.u_hp - total_u_dmg).clamp(min=0.0)
        out_of_dmg = self.u_alive & (total_u_dmg <= 0.0) & (self.u_hp < self.u_max_hp)
        self.u_hp = torch.where(out_of_dmg, (self.u_hp + 1.2 * DT).clamp(max=self.u_max_hp), self.u_hp)

        u_died_now = u_alive_before & (self.u_hp <= 0.0)
        self.u_alive = self.u_alive & (~u_died_now)
        self.ep_units_lost += u_died_now.float().sum(dim=-1)

        unit_rew -= 0.035 * (u_hp_before - self.u_hp).clamp(min=0.0) / self.u_max_hp.clamp(min=1.0) * 10.0
        unit_rew -= torch.where(u_died_now, torch.full_like(unit_rew, 3.5), torch.zeros_like(unit_rew))
        team_rew -= 1.2 * u_died_now.float().sum(dim=-1)

        # Zombie damage to buildings + Infection Cascade!
        b_alive_before = self.b_alive.clone()
        b_dmg_taken = torch.zeros((B, B_MAX), dtype=torch.float32, device=self.device)
        hit_b = e_in_atk & (~pick_unit)
        b_dmg_taken.scatter_add_(1, near_b_i, torch.where(hit_b, e_dps * DT, torch.zeros_like(e_dps)))
        self.b_under_atk = torch.where(b_dmg_taken > 0.0, torch.ones_like(self.b_under_atk), self.b_under_atk)
        self.b_hp = (self.b_hp - b_dmg_taken).clamp(min=0.0)
        b_destroyed = b_alive_before & (self.b_hp <= 0.0)
        self.b_alive = self.b_alive & (~b_destroyed)

        n_b_lost = b_destroyed.float().sum(dim=-1)
        self.ep_bldgs_lost += n_b_lost
        team_rew -= 0.08 * b_dmg_taken.sum(dim=-1)
        team_rew -= 6.5 * n_b_lost

        # Infection cascade: each destroyed civil building (slots 1..7) spawns 2 fresh awake Runners!
        civil_lost = b_destroyed[:, 1:].any(dim=-1)
        if civil_lost.any():
            ci_b = torch.nonzero(civil_lost, as_tuple=False).squeeze(-1)
            for bi in ci_b.tolist():
                dead_slots = torch.nonzero(~self.e_alive[bi], as_tuple=False).squeeze(-1)
                if dead_slots.numel() >= 2:
                    lost_bs = torch.nonzero(b_destroyed[bi, 1:], as_tuple=False).squeeze(-1) + 1
                    src_pos = self.b_pos[bi, lost_bs[0]]
                    sp = dead_slots[:2]
                    self.e_alive[bi, sp] = True
                    self.e_awake[bi, sp] = True
                    self.e_type[bi, sp] = 1
                    self.e_max_hp[bi, sp] = self.e_specs[1, 0]
                    self.e_hp[bi, sp] = self.e_specs[1, 0]
                    self.e_pos[bi, sp] = (src_pos.unsqueeze(0) + (torch.rand((2, 2), generator=self.rng, device=self.device) - 0.5) * 2.0).clamp(2.0, ARENA_SIZE - 2.0)

        # 6. Macro Goal Alignment Shaping (ONLY on clear/garrison scenarios, NOT fighting multi-flank S0/S4!)
        no_immediate_fight = (~in_range.any(dim=-1)) & self.u_alive
        goal_active = (self.goal_type != GOAL_PATROL_DEFEND).float().unsqueeze(-1)
        near_goal = (goal_dist <= 9.0).float()
        unit_rew += goal_active * torch.where(no_immediate_fight, 0.012 * near_goal - 0.002 * (goal_dist / 28.0), torch.zeros_like(unit_rew))

        # 7. Episode Termination & Terminal Bonus
        cc_dead = ~self.b_alive[:, 0]
        all_units_dead = ~self.u_alive.any(dim=-1)
        all_awake_cleared = ~(self.e_alive & self.e_awake).any(dim=-1)
        # On S4 (EarlyExpand5Flank), require clearing BOTH awake threats AND inner 15-cell build-blockers!
        inner_blockers_left = (self.e_alive & (e_cc_d <= 15.2)).any(dim=-1)
        objective_cleared = torch.where(self.scenario_id == 4, all_awake_cleared & (~inner_blockers_left), all_awake_cleared)
        timeout = self.step_idx >= MAX_STEPS
        dones = cc_dead | all_units_dead | (objective_cleared & (self.step_idx >= 12)) | timeout

        # Clear victory condition (S4 also requires keeping >=6/8 buildings intact — zero collapse!)
        alive_b_cnt = self.b_alive.float().sum(dim=-1)
        min_b_win = torch.where(self.scenario_id == 4, torch.full_like(alive_b_cnt, 7.0), torch.full_like(alive_b_cnt, 5.0))
        won = (~cc_dead) & (~all_units_dead) & (
            (objective_cleared & (alive_b_cnt >= min_b_win - 1.0))
            | (timeout & all_awake_cleared & (alive_b_cnt >= min_b_win))
        )
        # Clean zero-loss bonus!
        clean_win = dones & won & (self.ep_bldgs_lost < 0.5)
        team_rew += torch.where(dones & won, torch.full_like(team_rew, 8.5), torch.zeros_like(team_rew))
        team_rew += torch.where(clean_win, torch.full_like(team_rew, 3.5), torch.zeros_like(team_rew))
        team_rew -= torch.where(dones & (cc_dead | all_units_dead), torch.full_like(team_rew, 10.0), torch.zeros_like(team_rew))

        rewards = (unit_rew + 0.55 * team_rew.unsqueeze(-1)) * u_alive_before.float()

        info = {
            "won": won & dones,
            "kills": self.ep_kills.clone(),
            "special_kills": self.ep_special_kills.clone(),
            "units_lost": self.ep_units_lost.clone(),
            "bldgs_lost": self.ep_bldgs_lost.clone(),
            "woken_sleepers": self.ep_woken_sleepers.clone(),
            "windup_cancels": self.ep_windup_cancels.clone(),
            "sniper_strongest_shots": self.ep_sniper_strongest_shots.clone(),
            "sniper_total_shots": self.ep_sniper_total_shots.clone(),
            "ptr_enemy_acts": self.ep_ptr_enemy_acts.clone(),
            "ptr_bldg_acts": self.ep_ptr_bldg_acts.clone(),
            "scenario_id": self.scenario_id.clone(),
        }

        if dones.any():
            self.reset(mask=dones)

        return self.get_obs(), rewards, dones, info


def rule_based_micro_actions(env: BatchMicroSandbox) -> torch.Tensor:
    """Faithful vectorized rule-based baseline matching our live `UnlimitedTacticalMicro`."""
    B = env.B
    actions = torch.full((B, U_MAX), ACT_HOLD_FIRE, dtype=torch.long, device=env.device)

    ue_delta = env.e_pos[:, None, :, :] - env.u_pos[:, :, None, :]
    ue_dist = torch.norm(ue_delta, dim=-1)
    u_range = env.f_specs[env.u_type, 3]
    in_range = (ue_dist <= u_range.unsqueeze(-1)) & env.e_alive[:, None, :]

    awake_d = torch.where(env.e_alive[:, None, :] & env.e_awake[:, None, :], ue_dist, torch.full_like(ue_dist, 999.0))
    min_ed, min_ei = awake_d.min(dim=-1)
    b_idx_u = torch.arange(B, device=env.device)[:, None].expand(-1, U_MAX)
    near_e_pos = env.e_pos[b_idx_u, min_ei]

    # 1. Snipers immediately set Strongest priority once
    need_strong = (env.u_type == 2) & (env.u_prio == 0) & env.u_alive
    actions = torch.where(need_strong, torch.full_like(actions, ACT_SET_STRONGEST), actions)

    # 2. Shoot-and-step kiting for wounded units
    hp_ratio = env.u_hp / env.u_max_hp.clamp(min=1.0)
    danger_r = torch.where(env.u_type == 1, torch.full_like(min_ed, 3.6), torch.full_like(min_ed, 4.6))
    need_kite = env.u_alive & (~need_strong) & (hp_ratio < 0.55) & (min_ed <= danger_r)
    if need_kite.any():
        away = env.u_pos - near_e_pos
        to_cc = torch.tensor(CC_POS, device=env.device)[None, None, :] - env.u_pos
        away_n = away / torch.norm(away, dim=-1, keepdim=True).clamp(min=1e-4)
        cc_n = to_cc / torch.norm(to_cc, dim=-1, keepdim=True).clamp(min=1e-4)
        ret_v = 0.6 * away_n + 0.4 * cc_n
        dots = torch.einsum("bui,di->bud", ret_v, env.dir8)
        best_dir = dots.argmax(dim=-1) + ACT_MOVE_0
        actions = torch.where(need_kite, best_dir, actions)

    # 3. Healthy units out of range: attack awake threats within 14 cells, else march to macro goal
    not_decided = env.u_alive & (~need_strong) & (~need_kite) & (~in_range.any(dim=-1))
    chase_near = not_decided & (min_ed <= 14.0)
    go_goal = not_decided & (~chase_near)
    actions = torch.where(chase_near, torch.full_like(actions, ACT_ATTACK_NEAREST), actions)
    actions = torch.where(go_goal, torch.full_like(actions, ACT_MOVE_GOAL), actions)
    return actions
