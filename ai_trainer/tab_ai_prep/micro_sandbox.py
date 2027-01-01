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
ARENA_SIZE = 80.0
CC_POS = (40.0, 40.0)
DT = 0.25  # 0.25s per micro step -> 320 steps = 80s continuous defense + expansion horizon
MAX_STEPS = 320
SKIRMISH_STEPS = 200  # 50s cap for short tactical skirmishes (S0..S3, S5..S7); S4/S8/S9 run full 320 steps (80s)

# Exact Vanilla `ZXLevelState.LayerActivity` 4x4 macro-cell noise grid (`80 / 4 = 20x20 = 400` cells)
NOISE_CELL_SIZE = 4
NOISE_GRID_N = int(ARENA_SIZE) // NOISE_CELL_SIZE  # 20
NOISE_CELLS = NOISE_GRID_N * NOISE_GRID_N          # 400
NOISE_DECAY_STEPS = 8   # 60 IA ticks @ 30Hz = 2.0s (`layerActivity[x, y] >>= 1`)
NOISE_POLL_STEPS = 32   # 240 IA ticks @ 30Hz = 8.0s staggered per-zombie perception check (`ZXBehaviour.cs` L1325)

U_MAX = 12   # Max friendly units per skirmish arena
E_MAX = 72   # Max zombies per skirmish arena (scenario threats + 16 outer wilderness sea slots 40..55 + 20 cascade/nest slots)
B_MAX = 24   # Full colony structures (0 = CC, 1..7 = 360-deg sector envelope / tactical anchors, 8..23 = sprawling/growing houses)
O_MAX = 3    # Impassable rock/lake circular obstacles per arena

K_ENEMY = 16
K_ALLY = 8
K_BLDG = 8

SELF_FEAT_DIM = 38
ENEMY_FEAT_DIM = 14  # v6: +ch12(is_targeting_me), +ch13(is_targeting_bldg) strictly for watched enemies!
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

NUM_SCENARIOS = 11
SCENARIO_NAMES = (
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
)

# Building slot semantic kinds encoded into `b_tok[..., 5]` (zero ONNX shape change!):
# 0 = Civil/CC (slot 0 -> +1.0, slots 1..7 -> 0.0), 1 = TrapStakes (-1.0), 2 = Ballista (+0.5), 3 = Pickup (-0.5)
BLDG_KIND_CIVIL = 0
BLDG_KIND_TRAP_STAKES = 1
BLDG_KIND_BALLISTA = 2
BLDG_KIND_PICKUP = 3

# Macro Goal Types (4-way one-hot in self_feat)
GOAL_PATROL_DEFEND = 0
GOAL_CLEAR_PUSH = 1
GOAL_GARRISON_CHOKE = 2
GOAL_RETREAT_SILENCE = 3

# Exact Vanilla v1.0.14.29 Friendly Unit Combat Specs (`vanilla_zxrules_full.json` + `ZXBehaviour.cs` L474-532):
# [max_hp, armor, speed(c/s), range, dmg, windup(s), cooldown(s), shot_activity, splash_r, vision, venom_factor, life_regen_factor]
# Sustained cycle = (TimePreAction + TimeAction + TimePostAction)/1000:
# - Ranger: 10@1.00s (0.20w+0.80c), act=1, Wat=8, Regen=0.01 (0.6 HP/s)
# - SoldierRegular: 16@0.50s (0.20w+0.30c), act=3, Wat=6, VDF=0.50, Regen=0.04 (4.8 HP/s)
# - Sniper: 100@2.20s (1.66w+0.54c), act=10, Wat=9, Regen=0.005 (0.75 HP/s)
# - Thanatos ExtraAttackCommand (Rocket): 70@3.00s (2.46w+0.54c), rng=10, rad=1.8, act=500, Arm=0.25, Wat=12, VDF=1.00, Regen=0.01 (2.5 HP/s)
FRIENDLY_SPECS = [
    [60.0,  0.05, 4.00,  6.0,  10.0, 0.20, 0.80,   1.0, 0.0,  8.0, 1.00, 0.010],  # 0: Ranger
    [120.0, 0.40, 2.40,  5.0,  16.0, 0.20, 0.30,   3.0, 0.0,  6.0, 0.50, 0.040],  # 1: SoldierRegular
    [150.0, 0.05, 1.80,  8.0, 100.0, 1.66, 0.54,  10.0, 0.0,  9.0, 1.00, 0.005],  # 2: Sniper
    [250.0, 0.25, 1.80, 10.0,  70.0, 2.46, 0.54, 500.0, 1.8, 12.0, 1.00, 0.010],  # 3: Thanatos (Rocket)
]

# Exact Vanilla v1.0.14.29 Enemy Combat Specs (`vanilla_zxrules_full.json`, 8 types 0..7):
# [max_hp, speed(c/s), range, dps, aggro_vis(WatchRange), activity_awareness, priority_rank, is_venom, splash_r, reward_kill, armor]
ENEMY_SPECS = [
    [35.0,    0.40, 0.85,   6.0,  5.0,  2.0,  1.0, 0.0, 0.00, 0.22, 0.00],  # 0: ZombieWeakA (Walker)
    [45.0,    1.75, 0.95,  10.0,  6.0,  3.0,  2.0, 0.0, 0.00, 0.35, 0.05],  # 1: ZombieMediumA / WorkerA (Runner)
    [500.0,   1.75, 1.05,  40.0,  5.0,  3.0,  5.0, 0.0, 0.00, 1.20, 0.15],  # 2: ZombieStrongA (Chubby)
    [120.0,   1.75, 4.00,  15.0,  8.0,  4.0,  6.0, 1.0, 0.75, 1.50, 0.10],  # 3: ZombieVenom (ranged AOE, ignores armor!)
    [120.0,   5.00, 1.10, 100.0,  9.0,  8.0,  7.0, 0.0, 0.00, 1.60, 0.10],  # 4: ZombieHarpy (ultra-fast jumper!)
    [4000.0,  6.00, 2.00,  60.0, 12.0, 10.0,  9.0, 0.0, 2.60, 4.00, 0.10],  # 5: ZombieMutant (48c hear, melee cleave + Act=200!)
    [10000.0, 4.00, 3.00, 200.0, 10.0,  0.0, 10.0, 0.0, 3.50, 5.00, 0.30],  # 6: ZombieGiant (ActAware=0 DEAF to gunfire!)
    [1000.0,  0.00, 0.00,   0.0,  8.0,  6.0,  8.0, 0.0, 0.00, 3.00, 0.00],  # 7: DoomVillage (CInfectionNest, spawns Runners on noise!)
]


class BatchMicroSandbox:
    """Batched 2D continuous tactical micro environment on GPU/CPU (v2 Pointer + Noise-Aware)."""

    def __init__(
        self,
        batch_size: int = 256,
        device: str = "cuda",
        seed: int = 20261216,
        scenario_probs: Tuple[float, ...] | None = None,
        exact_atomic_cmds: bool = False,
        randomize_dt: bool = False,
    ) -> None:
        self.B = int(batch_size)
        self.exact_atomic_cmds = bool(exact_atomic_cmds)
        self.randomize_dt = bool(randomize_dt)
        self.device = torch.device(device if (device == "cuda" and torch.cuda.is_available()) else "cpu")
        self.rng = torch.Generator(device=self.device)
        self.rng.manual_seed(int(seed))
        if scenario_probs is not None:
            probs_list = list(scenario_probs)
            while len(probs_list) < NUM_SCENARIOS:
                probs_list.append(0.0)
            assert len(probs_list) == NUM_SCENARIOS, f"Expected <= {NUM_SCENARIOS} scenario_probs, got {len(probs_list)}"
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
        # Micro v4_3 per-unit goal tensors (enables native multi-squad clear + defend in 1 batched forward pass!)
        self.u_goal_type = torch.zeros((self.B, U_MAX), dtype=torch.long, device=self.device)
        self.u_goal_pos = torch.zeros((self.B, U_MAX, 2), dtype=torch.float32, device=self.device)
        self.u_goal_urg = torch.zeros((self.B, U_MAX), dtype=torch.float32, device=self.device)
        self._u_goal_custom = torch.zeros(self.B, dtype=torch.bool, device=self.device)
        self.is_wave = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.map_noise_mul = torch.ones(self.B, dtype=torch.float32, device=self.device)
        self.map_speed_mul = torch.ones(self.B, dtype=torch.float32, device=self.device)  # AL Unit.RunSpeed = 0.80
        self.map_vis_mul = torch.ones(self.B, dtype=torch.float32, device=self.device)    # DS ZXEntity.WatchRange = 1.10

        # Obstacles [B, O_MAX, 3] = (cx, cy, radius)
        self.obs_circles = torch.zeros((self.B, O_MAX, 3), dtype=torch.float32, device=self.device)

        # Buildings [B, B_MAX]
        self.b_pos = torch.zeros((self.B, B_MAX, 2), dtype=torch.float32, device=self.device)
        self.b_hp = torch.zeros((self.B, B_MAX), dtype=torch.float32, device=self.device)
        self.b_max_hp = torch.zeros((self.B, B_MAX), dtype=torch.float32, device=self.device)
        self.b_alive = torch.zeros((self.B, B_MAX), dtype=torch.bool, device=self.device)
        self.b_under_atk = torch.zeros((self.B, B_MAX), dtype=torch.float32, device=self.device)
        self.b_kind = torch.zeros((self.B, B_MAX), dtype=torch.long, device=self.device)
        self.b_turret_cd = torch.zeros((self.B, B_MAX), dtype=torch.float32, device=self.device)
        self.b_pickup_safe = torch.zeros((self.B, B_MAX), dtype=torch.bool, device=self.device)
        self.b_ever_spawned = torch.zeros((self.B, B_MAX), dtype=torch.bool, device=self.device)
        self.b_spawn_step = torch.zeros((self.B, B_MAX), dtype=torch.long, device=self.device)
        self.s9_pocket_secured = torch.zeros(self.B, dtype=torch.bool, device=self.device)
        self._s9_pocket_pos = torch.zeros((self.B, 2), dtype=torch.float32, device=self.device)
        self.ep_max_steps = torch.full((self.B,), MAX_STEPS, dtype=torch.long, device=self.device)

        # Friendly units [B, U_MAX]
        self.u_pos = torch.zeros((self.B, U_MAX, 2), dtype=torch.float32, device=self.device)
        self.u_type = torch.zeros((self.B, U_MAX), dtype=torch.long, device=self.device)
        self.u_hp = torch.zeros((self.B, U_MAX), dtype=torch.float32, device=self.device)
        self.u_max_hp = torch.zeros((self.B, U_MAX), dtype=torch.float32, device=self.device)
        self.u_alive = torch.zeros((self.B, U_MAX), dtype=torch.bool, device=self.device)
        self.u_windup = torch.zeros((self.B, U_MAX), dtype=torch.float32, device=self.device)
        self.u_cd = torch.zeros((self.B, U_MAX), dtype=torch.float32, device=self.device)
        self.u_prio = torch.zeros((self.B, U_MAX), dtype=torch.long, device=self.device)  # 0=Nearest, 1=Strongest
        self.u_prio_cd = torch.zeros((self.B, U_MAX), dtype=torch.long, device=self.device)
        self.u_noise = torch.zeros((self.B, U_MAX), dtype=torch.float32, device=self.device)
        self.u_last_dmg_step = torch.full((self.B, U_MAX), -100, dtype=torch.long, device=self.device)
        self.u_init_cnt = torch.ones(self.B, dtype=torch.float32, device=self.device)

        # Enemy zombies & hazards [B, E_MAX]
        self.e_pos = torch.zeros((self.B, E_MAX, 2), dtype=torch.float32, device=self.device)
        self.e_vel = torch.zeros((self.B, E_MAX, 2), dtype=torch.float32, device=self.device)
        self.e_type = torch.zeros((self.B, E_MAX), dtype=torch.long, device=self.device)
        self.e_hp = torch.zeros((self.B, E_MAX), dtype=torch.float32, device=self.device)
        self.e_max_hp = torch.zeros((self.B, E_MAX), dtype=torch.float32, device=self.device)
        self.e_armor_override = torch.full((self.B, E_MAX), -1.0, dtype=torch.float32, device=self.device)
        self.e_dps_override = torch.full((self.B, E_MAX), -1.0, dtype=torch.float32, device=self.device)
        self.e_alive = torch.zeros((self.B, E_MAX), dtype=torch.bool, device=self.device)
        self.e_awake = torch.zeros((self.B, E_MAX), dtype=torch.bool, device=self.device)
        self.e_explored = torch.zeros((self.B, E_MAX), dtype=torch.bool, device=self.device)
        self.e_last_seen_pos = torch.zeros((self.B, E_MAX, 2), dtype=torch.float32, device=self.device)
        self.e_last_seen_awake = torch.zeros((self.B, E_MAX), dtype=torch.bool, device=self.device)
        self.e_noise_acc = torch.zeros((self.B, E_MAX), dtype=torch.float32, device=self.device)
        self.e_poll_phase = torch.zeros((self.B, E_MAX), dtype=torch.long, device=self.device)
        self.e_delay_steps = torch.zeros((self.B, E_MAX), dtype=torch.long, device=self.device)
        self.e_nest_cd = torch.zeros((self.B, E_MAX), dtype=torch.float32, device=self.device)
        self.e_nest_pool = torch.zeros((self.B, E_MAX), dtype=torch.long, device=self.device)
        self.e_is_outer_sea = torch.zeros((self.B, E_MAX), dtype=torch.bool, device=self.device)
        self.e_init_awake_cnt = torch.ones(self.B, dtype=torch.float32, device=self.device)

        # Micro v4_4 monotonic explored 4x4 grid (`[B, 400]` aligned with `noise_cell_xy`),
        # per-sector unwatched step counter (rolling patrol sweep), and obstacle-grinding detector
        self.explored_grid = torch.zeros((self.B, NOISE_CELLS), dtype=torch.bool, device=self.device)
        self.b_unwatched_steps = torch.full((self.B, K_BLDG), 20.0, dtype=torch.float32, device=self.device)
        self.u_stuck_steps = torch.zeros((self.B, U_MAX), dtype=torch.long, device=self.device)

        # Exact Vanilla 4x4 macro-cell `LayerActivity` noise grid `[B, 14*14]` (`int32`, `>>= 1` every 2.0s!)
        self.layer_activity = torch.zeros((self.B, NOISE_CELLS), dtype=torch.int32, device=self.device)
        gy_c = torch.arange(NOISE_GRID_N, dtype=torch.float32, device=self.device) * float(NOISE_CELL_SIZE) + 2.0
        gx_c = torch.arange(NOISE_GRID_N, dtype=torch.float32, device=self.device) * float(NOISE_CELL_SIZE) + 2.0
        yy_c, xx_c = torch.meshgrid(gy_c, gx_c, indexing="ij")
        self.noise_cell_xy = torch.stack([xx_c.reshape(-1), yy_c.reshape(-1)], dim=-1)  # [196, 2]

        # Cached pointer index table from the most recent `get_obs()` call `[B, U_MAX, K_ENEMY]`
        self._last_top_ei = torch.zeros((self.B, U_MAX, K_ENEMY), dtype=torch.long, device=self.device)
        self._last_e_mask = torch.zeros((self.B, U_MAX, K_ENEMY), dtype=torch.bool, device=self.device)
        self._last_e_vis = torch.zeros((self.B, E_MAX), dtype=torch.bool, device=self.device)
        self._last_obs_e_pos = torch.zeros((self.B, E_MAX, 2), dtype=torch.float32, device=self.device)
        self._last_obs_e_awake = torch.zeros((self.B, E_MAX), dtype=torch.bool, device=self.device)
        self._last_b_min_ed = torch.full((self.B, K_BLDG), 999.0, dtype=torch.float32, device=self.device)

        # Episode telemetry accumulators
        self.ep_kills = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_special_kills = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_units_lost = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_bldgs_lost = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_woken_sleepers = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_hazards_woken = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_pickups_collected = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_windup_cancels = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_sniper_strongest_shots = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_sniper_total_shots = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_ptr_enemy_acts = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_ptr_bldg_acts = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_outer_sea_woken = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_outward_kite_steps = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_stuck_steps = torch.zeros(self.B, dtype=torch.float32, device=self.device)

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
        self.ep_hazards_woken[idx] = 0.0
        self.ep_pickups_collected[idx] = 0.0
        self.ep_windup_cancels[idx] = 0.0
        self.ep_sniper_strongest_shots[idx] = 0.0
        self.ep_sniper_total_shots[idx] = 0.0
        self.ep_ptr_enemy_acts[idx] = 0.0
        self.ep_ptr_bldg_acts[idx] = 0.0
        self.ep_outer_sea_woken[idx] = 0.0
        self.ep_outward_kite_steps[idx] = 0.0
        self.ep_stuck_steps[idx] = 0.0
        self.explored_grid[idx] = False
        self.b_unwatched_steps[idx] = 20.0
        self.u_stuck_steps[idx] = 0
        self.u_prio_cd[idx] = 0

        # Sample across all 9 tactical scenarios (uniform when `scen_cdf is None`)
        if self.scen_cdf is None:
            scen = self._randint(0, NUM_SCENARIOS, (n,))
        else:
            scen = torch.searchsorted(self.scen_cdf, self._rand((n,))).clamp(0, NUM_SCENARIOS - 1)
        self.scenario_id[idx] = scen

        # Exact vanilla theme modifiers (`vanilla_zxrules_full.json`):
        # 0=AL (Noise=0.50, UnitSpeed=0.80, Vis=1.00), 1..3=BR/FA/TM/VO (1.0/1.0/1.0), 4=DS (Noise=1.30, UnitSpeed=1.00, Vis=1.10)
        theme_pick = self._randint(0, 5, (n,))
        noise_table = torch.tensor([0.50, 1.00, 1.00, 1.00, 1.30], dtype=torch.float32, device=self.device)
        speed_table = torch.tensor([0.80, 1.00, 1.00, 1.00, 1.00], dtype=torch.float32, device=self.device)
        vis_table = torch.tensor([1.00, 1.00, 1.00, 1.00, 1.10], dtype=torch.float32, device=self.device)
        self.map_noise_mul[idx] = noise_table[theme_pick]
        self.map_speed_mul[idx] = speed_table[theme_pick]
        self.map_vis_mul[idx] = vis_table[theme_pick]
        self.e_poll_phase[idx] = self._randint(0, NOISE_POLL_STEPS, (n, E_MAX))

        # Obstacles: 3 rock/lake circles around CC; on 40% of perimeter arenas (S0/S4/S8/S9), place slot 0 closer
        # (`r = 11.0..16.5`) so units encounter realistic rocks/chokes near `b_pos + 4.5c` guard arcs and learn to route around!
        obs_ang = self._rand((n, O_MAX)) * (2.0 * math.pi)
        obs_rad_d = 14.5 + self._rand((n, O_MAX)) * 7.5
        obs_r = 2.0 + self._rand((n, O_MAX)) * 1.5
        near_obs_m = ((scen == 0) | (scen == 4) | (scen == 8) | (scen == 9)) & (self._rand((n,)) < 0.40)
        if near_obs_m.any():
            obs_rad_d[:, 0] = torch.where(near_obs_m, 11.0 + self._rand((n,)) * 5.5, obs_rad_d[:, 0])
            obs_r[:, 0] = torch.where(near_obs_m, 1.8 + self._rand((n,)) * 0.8, obs_r[:, 0])
        self.obs_circles[idx, :, 0] = CC_POS[0] + torch.cos(obs_ang) * obs_rad_d
        self.obs_circles[idx, :, 1] = CC_POS[1] + torch.sin(obs_ang) * obs_rad_d
        self.obs_circles[idx, :, 2] = obs_r

        # Buildings: slot 0 = CC (5000 HP vanilla, 600 scaled here for skirmish urgency -> keep 600 HP),
        # slots 1..7 = 7 primary 360-deg perimeter envelope / tactical anchors (60-HP TentHouses by default),
        # slots 8..23 = sprawling/growing colony houses (populated in S9 full-colony expansion!)
        self.b_pos[idx] = 0.0
        self.b_hp[idx] = 0.0
        self.b_max_hp[idx] = 1.0
        self.b_alive[idx] = False
        self.b_ever_spawned[idx] = False
        self.b_spawn_step[idx] = 0
        self.s9_pocket_secured[idx] = False
        self._s9_pocket_pos[idx] = torch.tensor(CC_POS, dtype=torch.float32, device=self.device)
        is_long_sc = (scen == 4) | (scen == 8) | (scen == 9)
        self.ep_max_steps[idx] = torch.where(
            is_long_sc,
            torch.full((n,), MAX_STEPS, dtype=torch.long, device=self.device),
            torch.full((n,), SKIRMISH_STEPS, dtype=torch.long, device=self.device),
        )

        self.b_pos[idx, 0, 0] = CC_POS[0]
        self.b_pos[idx, 0, 1] = CC_POS[1]
        self.b_hp[idx, 0] = 600.0
        self.b_max_hp[idx, 0] = 600.0
        b_ang = torch.linspace(0.0, 2.0 * math.pi * (1.0 - 1.0 / (K_BLDG - 1)), K_BLDG - 1, device=self.device).unsqueeze(0) + self._rand((n, 1)) * 6.28
        b_dist = 5.5 + self._rand((n, K_BLDG - 1)) * 4.5
        self.b_pos[idx, 1:K_BLDG, 0] = CC_POS[0] + torch.cos(b_ang) * b_dist
        self.b_pos[idx, 1:K_BLDG, 1] = CC_POS[1] + torch.sin(b_ang) * b_dist
        self.b_hp[idx, 1:K_BLDG] = 60.0
        self.b_max_hp[idx, 1:K_BLDG] = 60.0
        self.b_alive[idx, :K_BLDG] = True
        self.b_under_atk[idx] = 0.0
        self.b_kind[idx] = BLDG_KIND_CIVIL
        self.b_turret_cd[idx] = 0.0
        self.b_pickup_safe[idx] = False
        self._u_goal_custom[idx] = False

        # Clear units & enemies before scenario population
        self.u_alive[idx] = False
        self.u_windup[idx] = 0.0
        self.u_cd[idx] = 0.0
        self.u_prio[idx] = 0
        self.u_noise[idx] = 0.0
        self.u_last_dmg_step[idx] = -100

        self.e_alive[idx] = False
        self.e_awake[idx] = False
        self.e_explored[idx] = False
        self.e_last_seen_pos[idx] = 0.0
        self.e_last_seen_awake[idx] = False
        self.e_armor_override[idx] = -1.0
        self.e_dps_override[idx] = -1.0
        self.e_vel[idx] = 0.0
        self.e_noise_acc[idx] = 0.0
        self.e_delay_steps[idx] = 0
        self.e_nest_cd[idx] = 0.0
        self.e_nest_pool[idx] = 0
        self.e_is_outer_sea[idx] = False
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

                e_types = torch.zeros((m, 27), dtype=torch.long, device=self.device)
                e_types[:, :6] = 0    # 6 Walkers
                e_types[:, 6:10] = 1  # 4 Runners
                e_types[:, 10:18] = 0
                e_types[:, 18:24] = 1
                e_types[:, 24:26] = 2  # 2 outer sleeping Chubbies
                e_types[:, 26] = 5     # 1 outer black-fog Mutant (60% active on realistic high-pop survival maps!)
                awake_m = torch.zeros((m, 27), dtype=torch.bool, device=self.device)
                awake_m[:, :10] = True
                self._spawn_enemies_ring(si, e_types, awake_m, awake_r=(14.5, 21.0), sleep_r=(18.5, 25.0), front_ang=fa, multi_angle=True)
                has_mut0 = self._rand((m,)) < 0.60
                m0_ang = fa + (self._rand((m,)) - 0.5) * 2.4
                m0_rad = 22.5 + self._rand((m,)) * 6.5
                self.e_pos[si, 26, 0] = (CC_POS[0] + torch.cos(m0_ang) * m0_rad).clamp(2.5, ARENA_SIZE - 2.5)
                self.e_pos[si, 26, 1] = (CC_POS[1] + torch.sin(m0_ang) * m0_rad).clamp(2.5, ARENA_SIZE - 2.5)
                self.e_alive[si, 26] = has_mut0
                self.e_awake[si, 26] = False
                self.e_explored[si, 26] = False
                self.e_is_outer_sea[si, 26] = True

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
                # Scenario 2: Special Infected Skirmish (4 Snipers + 2 Soldiers + 2 Rangers vs Venoms + Harpies + Chubbies + Dressed!)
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
                self._spawn_enemies_ring(si, e_types, awake_m, awake_r=(18.0, 24.5), sleep_r=(21.0, 25.0), front_ang=fa, multi_angle=False)
                # Authentic ZombieDressedA variant (80 HP, 10% armor, 15.0 DPS) on half of S2 Runners
                self.e_max_hp[si, 11:14] = 80.0
                self.e_hp[si, 11:14] = 80.0
                self.e_armor_override[si, 11:14] = 0.10
                self.e_dps_override[si, 11:14] = 15.0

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
                self._spawn_enemies_ring(si, e_types, awake_m, awake_r=(17.5, 22.0), sleep_r=(21.0, 25.5), front_ang=fa, multi_angle=False, backdoor_n=4)
                self.e_max_hp[si, 15:20] = 80.0
                self.e_hp[si, 15:20] = 80.0
                self.e_armor_override[si, 15:20] = 0.10
                self.e_dps_override[si, 15:20] = 15.0

            elif sc == 4:
                # Scenario 4: Greedy Econ-Boom 5-Flank Naked Defense (Days 3-6: 23-29 naked 60-HP Tents, 0 walls, 4R+1S!)
                # Strict vanilla fog (Tent=6, Ranger=8, Soldier=6, CC=16) + unannounced delayed multi-flank roams +
                # inner slow Walkers + optional distant DoomVillage! Units must project vision & cover all flanks!
                self.goal_type[si] = GOAL_PATROL_DEFEND
                self.goal_pos[si, 0] = CC_POS[0] + f_x * 12.0
                self.goal_pos[si, 1] = CC_POS[1] + f_y * 12.0
                self.macro_urgency[si] = 0.70
                self.is_wave[si] = 0.0

                s4_th = self._randint(0, 4, (m,))
                s4_noise = torch.tensor([1.00, 1.00, 1.30, 1.30], dtype=torch.float32, device=self.device)
                s4_vis = torch.tensor([1.00, 1.00, 1.10, 1.10], dtype=torch.float32, device=self.device)
                self.map_noise_mul[si] = s4_noise[s4_th]
                self.map_vis_mul[si] = s4_vis[s4_th]
                self.map_speed_mul[si] = 1.0

                # 3 inner tents (r=6..9) + 4 exposed outer naked 60-HP tents (r=11.5..16.5 across asymmetric sectors!)
                b_a4 = fa.unsqueeze(1) + torch.linspace(0.0, 2.0 * math.pi * (6.0 / 7.0), K_BLDG - 1, device=self.device).unsqueeze(0) + (self._rand((m, K_BLDG - 1)) - 0.5) * 0.45
                b_d4 = torch.zeros((m, K_BLDG - 1), dtype=torch.float32, device=self.device)
                b_d4[:, :3] = 6.0 + self._rand((m, 3)) * 3.0
                b_d4[:, 3:] = 11.5 + self._rand((m, K_BLDG - 4)) * 5.0
                self.b_pos[si, 1:K_BLDG, 0] = (CC_POS[0] + torch.cos(b_a4) * b_d4).clamp(4.0, ARENA_SIZE - 4.0)
                self.b_pos[si, 1:K_BLDG, 1] = (CC_POS[1] + torch.sin(b_a4) * b_d4).clamp(4.0, ARENA_SIZE - 4.0)

                u_types = torch.tensor([0, 0, 0, 0, 1], dtype=torch.long, device=self.device).unsqueeze(0).expand(m, -1)
                self._spawn_units(si, u_types, center_r=9.5, spread=5.0, base_ang=fa + 0.55)

                e_types = torch.zeros((m, 30), dtype=torch.long, device=self.device)
                e_types[:, :5] = 0     # 5 creeping Walkers
                e_types[:, 5:7] = 1    # 2 creeping Runners
                e_types[:, 7:11] = 0   # 4 inner-ring space-blocking slow Walkers
                e_types[:, 11:13] = 1  # 2 inner-ring space-blocking Runners
                e_types[:, 13:21] = 0  # 8 outer sleeping Walkers
                e_types[:, 21:27] = 1  # 6 outer sleeping Runners
                e_types[:, 27:28] = 2  # 1 outer sleeping Chubby
                e_types[:, 28:29] = 7  # 1 outer DoomVillage (explored edge landmark on one flank!)
                e_types[:, 29:30] = 5  # 1 unexplored black-fog Mutant (55% active -> authentic early Soldier noise risk!)
                awake_m = torch.zeros((m, 30), dtype=torch.bool, device=self.device)
                awake_m[:, :7] = True
                self._spawn_enemies_s4_5flank(si, e_types, awake_m, front_ang=fa)
                has_mut4 = self._rand((m,)) < 0.55
                m4_ang = fa - 1.35 + (self._rand((m,)) - 0.5) * 1.4
                m4_rad = 23.0 + self._rand((m,)) * 6.5
                self.e_pos[si, 29, 0] = (CC_POS[0] + torch.cos(m4_ang) * m4_rad).clamp(2.5, ARENA_SIZE - 2.5)
                self.e_pos[si, 29, 1] = (CC_POS[1] + torch.sin(m4_ang) * m4_rad).clamp(2.5, ARENA_SIZE - 2.5)
                self.e_alive[si, 29] = has_mut4
                self.e_awake[si, 29] = False
                self.e_explored[si, 29] = False
                self.e_is_outer_sea[si, 29] = True
                # Position DoomVillage on the nest flank at r=22.0..25.5 & seed its Runner spawn pool
                s4_high_n = self._rand((m,)) < 0.45
                self.map_noise_mul[si] = torch.where(s4_high_n, torch.full((m,), 1.30, device=self.device), torch.ones((m,), device=self.device))
                self.map_vis_mul[si] = torch.where(s4_high_n, torch.full((m,), 1.10, device=self.device), torch.ones((m,), device=self.device))
                dv_ang = fa + 1.25
                dv_rad = 22.0 + self._rand((m,)) * 3.5
                self.e_pos[si, 28, 0] = (CC_POS[0] + torch.cos(dv_ang) * dv_rad).clamp(2.5, ARENA_SIZE - 2.5)
                self.e_pos[si, 28, 1] = (CC_POS[1] + torch.sin(dv_ang) * dv_rad).clamp(2.5, ARENA_SIZE - 2.5)
                self.e_nest_pool[si, 28] = 10
                self.e_explored[si, 28] = True
                self.e_last_seen_pos[si, 28] = self.e_pos[si, 28]
                if s4_high_n.any():
                    h_si4 = si[s4_high_n]
                    hm4 = int(h_si4.numel())
                    hr_a4 = fa[s4_high_n, None] + torch.tensor([0.75, 0.95, -0.80, -1.05], device=self.device).unsqueeze(0)
                    hr_d4 = 15.5 + self._rand((hm4, 4)) * 3.5
                    self.e_pos[h_si4, 21:25, 0] = (CC_POS[0] + torch.cos(hr_a4) * hr_d4).clamp(2.5, ARENA_SIZE - 2.5)
                    self.e_pos[h_si4, 21:25, 1] = (CC_POS[1] + torch.sin(hr_a4) * hr_d4).clamp(2.5, ARENA_SIZE - 2.5)
                # 50% of S4 episodes open with a 12..24-step quiet perimeter-setup window before black-fog creeps arrive!
                # Micro v6_1 Simultaneous Dual-Flank Anti-Clump Trap (75% of S4 arenas): continuous East trickle
                # (`t=0, 8, 18, 30`) keeps East units engaged IN-RANGE right at t=0 WHILE 4 opposite-flank Runners/Walkers
                # strike the unguarded West/North Tents at `t=12..40` — staying clumped 5-deep on East guarantees defeat!
                decoy_s4 = self._rand((m,)) < 0.75
                if decoy_s4.any():
                    d_si = si[decoy_s4]
                    dm = int(d_si.numel())
                    d_fa = fa[decoy_s4]
                    d_r_dec = 15.5 + self._rand((dm,)) * 3.0
                    self.b_pos[d_si, 6, 0] = (CC_POS[0] + torch.cos(d_fa) * d_r_dec).clamp(4.0, ARENA_SIZE - 4.0)
                    self.b_pos[d_si, 6, 1] = (CC_POS[1] + torch.sin(d_fa) * d_r_dec).clamp(4.0, ARENA_SIZE - 4.0)
                    self.e_pos[d_si, 0:3, 0] = (CC_POS[0] + torch.cos(d_fa[:, None] + (self._rand((dm, 3)) - 0.5) * 0.28) * (d_r_dec[:, None] + 2.5)).clamp(2.5, ARENA_SIZE - 2.5)
                    self.e_pos[d_si, 0:3, 1] = (CC_POS[1] + torch.sin(d_fa[:, None] + (self._rand((dm, 3)) - 0.5) * 0.28) * (d_r_dec[:, None] + 2.5)).clamp(2.5, ARENA_SIZE - 2.5)
                    self.e_awake[d_si, 0] = True
                    self.e_awake[d_si, 1:3] = False
                    self.e_delay_steps[d_si, 0] = 0
                    self.e_delay_steps[d_si, 1] = self._randint(8, 15, (dm,))
                    self.e_delay_steps[d_si, 2] = self._randint(18, 30, (dm,))
                    opp_a = d_fa[:, None] + math.pi + (self._rand((dm, 4)) - 0.5) * 0.85
                    opp_r = 13.5 + self._rand((dm, 4)) * 3.5
                    self.e_pos[d_si, 3:7, 0] = (CC_POS[0] + torch.cos(opp_a) * opp_r).clamp(2.5, ARENA_SIZE - 2.5)
                    self.e_pos[d_si, 3:7, 1] = (CC_POS[1] + torch.sin(opp_a) * opp_r).clamp(2.5, ARENA_SIZE - 2.5)
                    self.e_awake[d_si, 3:7] = False
                    self.e_delay_steps[d_si, 3:7] = self._randint(10, 38, (dm, 4))
                quiet_s4 = (~decoy_s4) & (self._rand((m,)) < 0.60)
                if quiet_s4.any():
                    q_si = si[quiet_s4]
                    self.e_awake[q_si, :7] = False
                    self.e_delay_steps[q_si, :7] = self._randint(12, 24, (int(q_si.numel()), 7))

            elif sc == 5:
                # Scenario 5: Situational Soldier Burst-Pause & Sidestep Noise Control!
                # 50% DANGEROUS (close DoomVillage r=16.5..20 or Mutant r=22..25 + dense Runners -> Soldier must hold/use Rangers);
                # 50% SAFE/DEAF (far DoomVillage or DEAF Giant ActAware=0 at r=19..23 + Walkers -> Soldier bursts & sidesteps 4 cells!)
                self.goal_type[si] = GOAL_PATROL_DEFEND
                self.goal_pos[si, 0] = CC_POS[0] + f_x * 11.0
                self.goal_pos[si, 1] = CC_POS[1] + f_y * 11.0
                self.macro_urgency[si] = 0.75
                self.is_wave[si] = 0.0

                s5_th = self._randint(0, 3, (m,))
                s5_noise = torch.tensor([1.00, 1.00, 1.30], dtype=torch.float32, device=self.device)
                s5_vis = torch.tensor([1.00, 1.00, 1.10], dtype=torch.float32, device=self.device)
                self.map_noise_mul[si] = s5_noise[s5_th]
                self.map_vis_mul[si] = s5_vis[s5_th]
                self.map_speed_mul[si] = 1.0

                b_a5 = fa.unsqueeze(1) + torch.linspace(0.0, 2.0 * math.pi * (6.0 / 7.0), K_BLDG - 1, device=self.device).unsqueeze(0) + (self._rand((m, K_BLDG - 1)) - 0.5) * 0.40
                b_d5 = 5.0 + self._rand((m, K_BLDG - 1)) * 4.5
                self.b_pos[si, 1:K_BLDG, 0] = (CC_POS[0] + torch.cos(b_a5) * b_d5).clamp(4.0, ARENA_SIZE - 4.0)
                self.b_pos[si, 1:K_BLDG, 1] = (CC_POS[1] + torch.sin(b_a5) * b_d5).clamp(4.0, ARENA_SIZE - 4.0)

                u_types = torch.tensor([0, 0, 0, 0, 1], dtype=torch.long, device=self.device).unsqueeze(0).expand(m, -1)
                self._spawn_units(si, u_types, center_r=7.5, spread=2.5, base_ang=fa)

                is_safe_s5 = self._rand((m,)) < 0.25
                is_mutant_haz = (~is_safe_s5) & (self._rand((m,)) < 0.55)

                e_types = torch.zeros((m, 26), dtype=torch.long, device=self.device)
                e_types[:, :6] = 0     # 6 inner Walkers
                e_types[:, 6:9] = 1    # 3 inner/creeping Runners
                e_types[:, 9:17] = 0   # 8 mid/outer Walkers
                # Dangerous half has dense outer Runners; safe half has slow Walkers!
                e_types[:, 17:25] = torch.where(is_safe_s5.unsqueeze(1), torch.zeros((m, 8), dtype=torch.long, device=self.device), torch.ones((m, 8), dtype=torch.long, device=self.device))
                # Slot 25: Hazard! Dangerous -> DoomVillage(7) or Mutant(5); Safe -> DEAF Giant(6, ActAware=0!)
                haz_t = torch.where(is_safe_s5, torch.full((m,), 6, dtype=torch.long, device=self.device), torch.where(is_mutant_haz, torch.full((m,), 5, dtype=torch.long, device=self.device), torch.full((m,), 7, dtype=torch.long, device=self.device)))
                e_types[:, 25] = haz_t

                awake_m = torch.zeros((m, 26), dtype=torch.bool, device=self.device)
                awake_m[:, :5] = True
                self._spawn_enemies_s5_noisy_day1(si, e_types, awake_m, front_ang=fa)
                # Place slot 25 hazard at realistic explored flank distance so policy sees Mutant/DoomVillage vs Giant!
                h_ang = fa + (self._rand((m,)) - 0.5) * 0.8
                h_rad = torch.where(is_safe_s5, 19.5 + self._rand((m,)) * 4.0, torch.where(is_mutant_haz, 21.5 + self._rand((m,)) * 3.5, 16.5 + self._rand((m,)) * 3.5))
                self.e_pos[si, 25, 0] = (CC_POS[0] + torch.cos(h_ang) * h_rad).clamp(2.5, ARENA_SIZE - 2.5)
                self.e_pos[si, 25, 1] = (CC_POS[1] + torch.sin(h_ang) * h_rad).clamp(2.5, ARENA_SIZE - 2.5)
                self.e_awake[si, 25] = False
                self.e_explored[si, 25] = True
                self.e_last_seen_pos[si, 25] = self.e_pos[si, 25]
                self.e_nest_pool[si, 25] = torch.where(haz_t == 7, torch.full((m,), 12, dtype=torch.long, device=self.device), torch.zeros((m,), dtype=torch.long, device=self.device))
                # v5.4 Tight 360-deg 900% VO / DS early perimeter-pressure sub-variant (35% of S5 arenas):
                # 16 close ring sleepers at `r=14.5..18.5c` around all 360 deg + 4 staggered approaching Runners
                # -> teaches silent 4-Ranger 360-deg Tent screening while Soldier stays disciplined inside CC!
                is_tight_vo = (~is_safe_s5) & (self._rand((m,)) < 0.65)
                if is_tight_vo.any():
                    tv_si = si[is_tight_vo]
                    tvm = int(tv_si.numel())
                    tv_a = torch.linspace(0.0, 2.0 * math.pi * (15.0 / 16.0), 16, device=self.device).unsqueeze(0) + (self._rand((tvm, 16)) - 0.5) * 0.30
                    tv_r = 14.5 + self._rand((tvm, 16)) * 4.0
                    self.e_pos[tv_si, 9:25, 0] = (CC_POS[0] + torch.cos(tv_a) * tv_r).clamp(2.5, ARENA_SIZE - 2.5)
                    self.e_pos[tv_si, 9:25, 1] = (CC_POS[1] + torch.sin(tv_a) * tv_r).clamp(2.5, ARENA_SIZE - 2.5)
                    self.e_awake[tv_si, 9:25] = False
                    self.e_delay_steps[tv_si, 5:9] = self._randint(12, 48, (tvm, 4))
                    self.e_awake[tv_si, 5:9] = False

            elif sc == 6:
                # Scenario 6: Skilled Day-10 No-Barracks Wave 1 Kiting over TrapStakes OR Single Ballista!
                self.goal_type[si] = GOAL_GARRISON_CHOKE
                self.macro_urgency[si] = 1.0
                self.is_wave[si] = 1.0

                b_a6 = fa.unsqueeze(1) + math.pi * 0.35 + torch.linspace(0.0, 2.0 * math.pi * (5.0 / 6.0), K_BLDG - 2, device=self.device).unsqueeze(0)
                b_d6 = 5.0 + self._rand((m, K_BLDG - 2)) * 3.5
                self.b_pos[si, 1:7, 0] = (CC_POS[0] + torch.cos(b_a6) * b_d6).clamp(4.0, ARENA_SIZE - 4.0)
                self.b_pos[si, 1:7, 1] = (CC_POS[1] + torch.sin(b_a6) * b_d6).clamp(4.0, ARENA_SIZE - 4.0)

                kz_r = 12.5 + self._rand((m,)) * 2.0
                kz_x = (CC_POS[0] + f_x * kz_r).clamp(6.0, ARENA_SIZE - 6.0)
                kz_y = (CC_POS[1] + f_y * kz_r).clamp(6.0, ARENA_SIZE - 6.0)
                self.b_pos[si, 7, 0] = kz_x
                self.b_pos[si, 7, 1] = kz_y
                # Pro 800%/900% Wave 1 doctrine: 65% pure 0-Ballista Wooden Stakes Trap kiting, 35% single Ballista!
                is_bal = self._rand((m,)) >= 0.65
                self.b_kind[si, 7] = torch.where(is_bal, torch.full((m,), BLDG_KIND_BALLISTA, dtype=torch.long, device=self.device), torch.full((m,), BLDG_KIND_TRAP_STAKES, dtype=torch.long, device=self.device))
                kz_hp = torch.where(is_bal, torch.full((m,), 1000.0, device=self.device), torch.full((m,), 1500.0, device=self.device))
                self.b_hp[si, 7] = kz_hp
                self.b_max_hp[si, 7] = kz_hp
                self.goal_pos[si, 0] = kz_x
                self.goal_pos[si, 1] = kz_y

                u_types = torch.tensor([0, 0, 0, 0], dtype=torch.long, device=self.device).unsqueeze(0).expand(m, -1)
                self._spawn_units(si, u_types, center_r=11.0, spread=3.0, base_ang=fa, cluster_front=True)

                e_types = torch.zeros((m, 34), dtype=torch.long, device=self.device)
                e_types[:, :22] = 0    # 22 Wave 1 Walkers
                e_types[:, 22:34] = 1  # 12 Wave 1 Runners
                awake_m = torch.ones((m, 34), dtype=torch.bool, device=self.device)
                self._spawn_enemies_ring(si, e_types, awake_m, awake_r=(21.5, 26.5), sleep_r=(23.0, 26.5), front_ang=fa, multi_angle=False)

            elif sc == 7:
                # Scenario 7: Pickup Harvesting + Kiting Pulled Zombie Packs!
                # Slots 1..5 = 5 Tents, Slots 6..7 = 1..2 Pickup Crates (`BLDG_KIND_PICKUP`, b_kind_code=-0.5).
                # 45% Walker-cluster crate (safe to sprint-steal & kite-clear!), 35% mixed Walker+Runner crate,
                # 20% hazard-guarded trap crate (Mutant/DoomVillage right next to crate -> do NOT suicide!).
                self.goal_type[si] = GOAL_PATROL_DEFEND
                self.goal_pos[si, 0] = CC_POS[0] + f_x * 14.0
                self.goal_pos[si, 1] = CC_POS[1] + f_y * 14.0
                self.macro_urgency[si] = 0.60
                self.is_wave[si] = 0.0

                b_a7 = fa.unsqueeze(1) + math.pi * 0.4 + torch.linspace(0.0, 2.0 * math.pi * (4.0 / 5.0), 5, device=self.device).unsqueeze(0)
                b_d7 = 5.5 + self._rand((m, 5)) * 4.0
                self.b_pos[si, 1:6, 0] = (CC_POS[0] + torch.cos(b_a7) * b_d7).clamp(4.0, ARENA_SIZE - 4.0)
                self.b_pos[si, 1:6, 1] = (CC_POS[1] + torch.sin(b_a7) * b_d7).clamp(4.0, ARENA_SIZE - 4.0)

                u_roll = self._rand((m,))
                is_walker_pk = u_roll < 0.45
                is_mixed_pk = (u_roll >= 0.45) & (u_roll < 0.80)
                is_trap_pk = u_roll >= 0.80

                # Slot 6: primary pickup crate along front_ang at r=12.5..17.5
                pk1_r = 12.5 + self._rand((m,)) * 5.0
                pk1_x = (CC_POS[0] + f_x * pk1_r).clamp(5.0, ARENA_SIZE - 5.0)
                pk1_y = (CC_POS[1] + f_y * pk1_r).clamp(5.0, ARENA_SIZE - 5.0)
                self.b_pos[si, 6, 0] = pk1_x
                self.b_pos[si, 6, 1] = pk1_y
                self.b_kind[si, 6] = BLDG_KIND_PICKUP
                self.b_hp[si, 6] = 100.0
                self.b_max_hp[si, 6] = 100.0
                self.b_pickup_safe[si, 6] = ~is_trap_pk

                # Slot 7: second pickup crate on another flank (always Walker-guarded safe crate in 60% of arenas, else dead slot)
                has_pk2 = self._rand((m,)) < 0.60
                pk2_ang = fa + 2.0 + self._rand((m,)) * 1.2
                pk2_r = 12.0 + self._rand((m,)) * 4.5
                self.b_pos[si, 7, 0] = (CC_POS[0] + torch.cos(pk2_ang) * pk2_r).clamp(5.0, ARENA_SIZE - 5.0)
                self.b_pos[si, 7, 1] = (CC_POS[1] + torch.sin(pk2_ang) * pk2_r).clamp(5.0, ARENA_SIZE - 5.0)
                self.b_kind[si, 7] = BLDG_KIND_PICKUP
                self.b_hp[si, 7] = 100.0
                self.b_max_hp[si, 7] = 100.0
                self.b_alive[si, 7] = has_pk2
                self.b_pickup_safe[si, 7] = has_pk2

                u_types = torch.tensor([0, 0, 0, 0, 1], dtype=torch.long, device=self.device).unsqueeze(0).expand(m, -1)
                self._spawn_units(si, u_types, center_r=8.0, spread=3.0, base_ang=fa)

                # Spawn 14 Walkers/Runners around crate 1 + 4 Walkers around crate 2 + 1 hazard on trap variant + 3 stray roams!
                e_types = torch.zeros((m, 22), dtype=torch.long, device=self.device)
                e_types[:, :10] = 0  # 10 Walkers clustered near crate 1
                e_types[:, 10:14] = torch.where(is_walker_pk.unsqueeze(1), torch.zeros((m, 4), dtype=torch.long, device=self.device), torch.ones((m, 4), dtype=torch.long, device=self.device))
                e_types[:, 14:18] = 0  # 4 Walkers near crate 2 / opposite flank
                e_types[:, 18:21] = 0  # 3 roaming Walkers approaching base
                e_types[:, 21] = torch.where(is_trap_pk, torch.where(self._rand((m,)) < 0.5, torch.full((m,), 5, dtype=torch.long, device=self.device), torch.full((m,), 7, dtype=torch.long, device=self.device)), torch.zeros((m,), dtype=torch.long, device=self.device))

                self.e_type[si, :22] = e_types
                self.e_alive[si, :22] = True
                self.e_alive[si, 21] = is_trap_pk
                self.e_awake[si, :22] = False
                self.e_awake[si, 18:21] = True  # 3 slow roaming Walkers
                mhp7 = self.e_specs[e_types, 0]
                self.e_max_hp[si, :22] = mhp7
                self.e_hp[si, :22] = mhp7

                # Cluster slots 0..13 tightly around crate 1 (r=2.0..5.5 from crate 1)
                c1_a = self._rand((m, 14)) * (2.0 * math.pi)
                c1_r = 2.0 + self._rand((m, 14)) * 3.5
                self.e_pos[si, :14, 0] = (pk1_x.unsqueeze(1) + torch.cos(c1_a) * c1_r).clamp(2.0, ARENA_SIZE - 2.0)
                self.e_pos[si, :14, 1] = (pk1_y.unsqueeze(1) + torch.sin(c1_a) * c1_r).clamp(2.0, ARENA_SIZE - 2.0)
                # Cluster slots 14..17 near crate 2
                c2_a = self._rand((m, 4)) * (2.0 * math.pi)
                c2_r = 2.5 + self._rand((m, 4)) * 3.5
                self.e_pos[si, 14:18, 0] = (self.b_pos[si, 7, 0].unsqueeze(1) + torch.cos(c2_a) * c2_r).clamp(2.0, ARENA_SIZE - 2.0)
                self.e_pos[si, 14:18, 1] = (self.b_pos[si, 7, 1].unsqueeze(1) + torch.sin(c2_a) * c2_r).clamp(2.0, ARENA_SIZE - 2.0)
                # Slots 18..20 roaming Walkers
                r_a = self._rand((m, 3)) * (2.0 * math.pi)
                r_r = 15.0 + self._rand((m, 3)) * 4.5
                self.e_pos[si, 18:21, 0] = (CC_POS[0] + torch.cos(r_a) * r_r).clamp(2.0, ARENA_SIZE - 2.0)
                self.e_pos[si, 18:21, 1] = (CC_POS[1] + torch.sin(r_a) * r_r).clamp(2.0, ARENA_SIZE - 2.0)
                # Slot 21 trap hazard right behind crate 1 (explored landmark so policy can inspect & abort!)
                self.e_pos[si, 21, 0] = (pk1_x + f_x * 4.0).clamp(2.5, ARENA_SIZE - 2.5)
                self.e_pos[si, 21, 1] = (pk1_y + f_y * 4.0).clamp(2.5, ARENA_SIZE - 2.5)
                self.e_explored[si, 21] = is_trap_pk
                self.e_last_seen_pos[si, 21] = self.e_pos[si, 21]
                self.e_nest_pool[si, 21] = torch.where(e_types[:, 21] == 7, torch.full((m,), 12, dtype=torch.long, device=self.device), torch.zeros((m,), dtype=torch.long, device=self.device))

            elif sc == 8:
                # Scenario 8: Peacetime Active Outward Slow-Walker Clearing & Vision Expansion!
                # Zero initial awake zombies! 50% directional expansion wedge (`GOAL_CLEAR_PUSH` toward `goal_pos` at r=17,
                # clearing 15 slow Walkers + 3 Runners in fog before outer Giant/DoomVillage); 50% 360° perimeter slow-Walker
                # ring (`GOAL_PATROL_DEFEND`, r=11.5..16.5 around outer tents so units fan out & clear safe building room)!
                is_push8 = self._rand((m,)) < 0.50
                self.goal_type[si] = torch.where(
                    is_push8,
                    torch.full((m,), GOAL_CLEAR_PUSH, dtype=torch.long, device=self.device),
                    torch.full((m,), GOAL_PATROL_DEFEND, dtype=torch.long, device=self.device),
                )
                self.goal_pos[si, 0] = CC_POS[0] + f_x * 16.5
                self.goal_pos[si, 1] = CC_POS[1] + f_y * 16.5
                self.macro_urgency[si] = torch.where(is_push8, torch.full((m,), 0.70, device=self.device), torch.full((m,), 0.50, device=self.device))
                self.is_wave[si] = 0.0

                b_a8 = fa.unsqueeze(1) + torch.linspace(0.0, 2.0 * math.pi * (6.0 / 7.0), K_BLDG - 1, device=self.device).unsqueeze(0) + (self._rand((m, K_BLDG - 1)) - 0.5) * 0.4
                b_d8 = 6.0 + self._rand((m, K_BLDG - 1)) * 5.5
                self.b_pos[si, 1:K_BLDG, 0] = (CC_POS[0] + torch.cos(b_a8) * b_d8).clamp(4.0, ARENA_SIZE - 4.0)
                self.b_pos[si, 1:K_BLDG, 1] = (CC_POS[1] + torch.sin(b_a8) * b_d8).clamp(4.0, ARENA_SIZE - 4.0)

                u_types = torch.tensor([0, 0, 0, 0, 1], dtype=torch.long, device=self.device).unsqueeze(0).expand(m, -1)
                self._spawn_units(si, u_types, center_r=9.0, spread=3.5, base_ang=fa)

                e_types = torch.zeros((m, 18), dtype=torch.long, device=self.device)
                e_types[:, :14] = 0    # 14 slow Walkers
                e_types[:, 14:17] = 1  # 3 light Runners
                e_types[:, 17] = torch.where(self._rand((m,)) < 0.5, torch.full((m,), 7, dtype=torch.long, device=self.device), torch.full((m,), 6, dtype=torch.long, device=self.device))
                self.e_type[si, :18] = e_types
                self.e_alive[si, :18] = True
                self.e_awake[si, :18] = False
                mhp8 = self.e_specs[e_types, 0]
                self.e_max_hp[si, :18] = mhp8
                self.e_hp[si, :18] = mhp8

                # Push variant: cluster Walkers/Runners in `front_ang ± 0.90 rad` wedge at r=12.0..19.5;
                # Perimeter variant: 360° inner ring at r=11.5..16.5 discoverable around outer tents!
                e_a8_wedge = fa.unsqueeze(1) + (self._rand((m, 17)) - 0.5) * 1.8
                e_r8_wedge = 12.0 + self._rand((m, 17)) * 7.5
                e_a8_ring = self._rand((m, 17)) * (2.0 * math.pi)
                e_r8_ring = 11.5 + self._rand((m, 17)) * 5.0
                e_a8 = torch.where(is_push8.unsqueeze(1), e_a8_wedge, e_a8_ring)
                e_r8 = torch.where(is_push8.unsqueeze(1), e_r8_wedge, e_r8_ring)
                self.e_pos[si, :17, 0] = (CC_POS[0] + torch.cos(e_a8) * e_r8).clamp(2.0, ARENA_SIZE - 2.0)
                self.e_pos[si, :17, 1] = (CC_POS[1] + torch.sin(e_a8) * e_r8).clamp(2.0, ARENA_SIZE - 2.0)
                # Place outer DoomVillage or Giant beyond the wedge / far side at r=23.5..26.0 (explored edge landmark)
                hz_a8 = torch.where(is_push8, fa + (self._rand((m,)) - 0.5) * 0.4, fa + math.pi + (self._rand((m,)) - 0.5) * 0.6)
                hz_r8 = 23.5 + self._rand((m,)) * 2.5
                self.e_pos[si, 17, 0] = (CC_POS[0] + torch.cos(hz_a8) * hz_r8).clamp(2.5, ARENA_SIZE - 2.5)
                self.e_pos[si, 17, 1] = (CC_POS[1] + torch.sin(hz_a8) * hz_r8).clamp(2.5, ARENA_SIZE - 2.5)
                self.e_explored[si, 17] = True
                self.e_last_seen_pos[si, 17] = self.e_pos[si, 17]
                self.e_nest_pool[si, 17] = torch.where(e_types[:, 17] == 7, torch.full((m,), 10, dtype=torch.long, device=self.device), torch.zeros((m,), dtype=torch.long, device=self.device))

            elif sc == 9:
                # Scenario 9 (`S9_PerimeterScreenAndQuarryClear`, 80x80 long-horizon Micro v4_3 keystone task):
                # 4R+1S (75%) or 5R+1S (25%) defending a sprawling 16->24 building colony across 7 angular sectors
                # against staggered 360° roaming leakers WHILE clearing slow Walkers from a Stone/Wood Quarry pocket
                # at `goal_pos` (r=16.5..22.5) without waking outer sleeping Runner packs / DoomVillage / Mutant!
                # Micro v4_3 goal split:
                # - 45% Mixed Multi-Squad: 2 Rangers assigned `GOAL_CLEAR_PUSH(qx9,qy9)`, rest hold `GOAL_PATROL_DEFEND(CC)`!
                # - 25% Full Squad Push: all units assigned `GOAL_CLEAR_PUSH(qx9,qy9)`
                # - 30% Full Patrol Defend: all units assigned `GOAL_PATROL_DEFEND(CC)`
                r_mode9 = self._rand((m,))
                is_mixed9 = r_mode9 < 0.45
                is_push9 = (r_mode9 >= 0.45) & (r_mode9 < 0.70)
                self.goal_type[si] = torch.where(
                    is_push9,
                    torch.full((m,), GOAL_CLEAR_PUSH, dtype=torch.long, device=self.device),
                    torch.full((m,), GOAL_PATROL_DEFEND, dtype=torch.long, device=self.device),
                )
                r_quarry = 17.5 + self._rand((m,)) * 5.0
                qx9 = CC_POS[0] + f_x * r_quarry
                qy9 = CC_POS[1] + f_y * r_quarry
                self.goal_pos[si, 0] = torch.where(is_push9, qx9, torch.full_like(qx9, CC_POS[0]))
                self.goal_pos[si, 1] = torch.where(is_push9, qy9, torch.full_like(qy9, CC_POS[1]))
                self.macro_urgency[si] = torch.where(is_push9, torch.full((m,), 0.72, device=self.device), torch.full((m,), 0.50, device=self.device))
                self.is_wave[si] = 0.0
                # Populate per-unit mixed goals on `is_mixed9` (units 0..1 push quarry, units 2..5 patrol home!)
                if is_mixed9.any():
                    msi = si[is_mixed9]
                    self._u_goal_custom[msi] = True
                    self.u_goal_type[msi] = GOAL_PATROL_DEFEND
                    self.u_goal_pos[msi, :, 0] = CC_POS[0]
                    self.u_goal_pos[msi, :, 1] = CC_POS[1]
                    self.u_goal_urg[msi] = 0.50
                    self.u_goal_type[msi, :2] = GOAL_CLEAR_PUSH
                    self.u_goal_pos[msi, :2, 0] = qx9[is_mixed9].unsqueeze(1)
                    self.u_goal_pos[msi, :2, 1] = qy9[is_mixed9].unsqueeze(1)
                    self.u_goal_urg[msi, :2] = 0.72

                s9_th = self._randint(0, 4, (m,))
                s9_noise = torch.tensor([1.00, 1.00, 1.30, 1.30], dtype=torch.float32, device=self.device)
                s9_vis = torch.tensor([1.00, 1.00, 1.10, 1.10], dtype=torch.float32, device=self.device)
                self.map_noise_mul[si] = s9_noise[s9_th]
                self.map_vis_mul[si] = s9_vis[s9_th]
                self.map_speed_mul[si] = 1.0

                # Slots 1..7: 7 angular sector envelope anchors around CC (3 expanded housing sectors r=10.5..14.0,
                # 4 inner sectors r=5.5..8.5; 25% of arenas fortify sector 4 with 1 Ballista -> teaches flank rotation!)
                sec7 = torch.linspace(0.0, 2.0 * math.pi * (6.0 / 7.0), 7, device=self.device).unsqueeze(0)
                b_a9 = fa.unsqueeze(1) + sec7 + (self._rand((m, 7)) - 0.5) * 0.28
                b_d9 = torch.zeros((m, 7), dtype=torch.float32, device=self.device)
                b_d9[:, 0] = 8.5 + self._rand((m,)) * 3.0   # Quarry-facing sector
                b_d9[:, 1:3] = 10.5 + self._rand((m, 2)) * 3.5  # Primary housing sprawl sectors
                b_d9[:, 3] = 11.5 + self._rand((m,)) * 2.5  # Opposite flank (sometimes Ballista-fortified)
                b_d9[:, 4:] = 5.5 + self._rand((m, 3)) * 3.0
                self.b_pos[si, 1:8, 0] = (CC_POS[0] + torch.cos(b_a9) * b_d9).clamp(5.0, ARENA_SIZE - 5.0)
                self.b_pos[si, 1:8, 1] = (CC_POS[1] + torch.sin(b_a9) * b_d9).clamp(5.0, ARENA_SIZE - 5.0)

                has_bal9 = self._rand((m,)) < 0.25
                if has_bal9.any():
                    bsi = si[has_bal9]
                    self.b_kind[bsi, 4] = BLDG_KIND_BALLISTA
                    self.b_hp[bsi, 4] = 1000.0
                    self.b_max_hp[bsi, 4] = 1000.0

                # Slots 8..15: 8 initial inner colony houses across housing sectors (alive at t=0)
                in_sec_pick = self._randint(0, 7, (m, 8))
                in_ang9 = torch.gather(b_a9, 1, in_sec_pick) + (self._rand((m, 8)) - 0.5) * 0.35
                in_rad9 = 5.5 + self._rand((m, 8)) * 4.5
                self.b_pos[si, 8:16, 0] = (CC_POS[0] + torch.cos(in_ang9) * in_rad9).clamp(5.0, ARENA_SIZE - 5.0)
                self.b_pos[si, 8:16, 1] = (CC_POS[1] + torch.sin(in_ang9) * in_rad9).clamp(5.0, ARENA_SIZE - 5.0)
                self.b_hp[si, 8:16] = 60.0
                self.b_max_hp[si, 8:16] = 60.0
                self.b_alive[si, 8:16] = True

                # Slots 16..23: 8 progressive outward expansion houses spawning at steps 64, 128, 192, 240!
                gr_sec_pick = self._randint(0, 7, (m, 8))
                gr_ang9 = torch.gather(b_a9, 1, gr_sec_pick) + (self._rand((m, 8)) - 0.5) * 0.30
                gr_rad9 = 11.5 + self._rand((m, 8)) * 4.5
                self.b_pos[si, 16:24, 0] = (CC_POS[0] + torch.cos(gr_ang9) * gr_rad9).clamp(5.0, ARENA_SIZE - 5.0)
                self.b_pos[si, 16:24, 1] = (CC_POS[1] + torch.sin(gr_ang9) * gr_rad9).clamp(5.0, ARENA_SIZE - 5.0)
                self.b_hp[si, 16:24] = 60.0
                self.b_max_hp[si, 16:24] = 60.0
                self.b_alive[si, 16:24] = False
                sched_steps = torch.tensor([64, 64, 128, 128, 192, 192, 240, 240], dtype=torch.long, device=self.device)
                self.b_spawn_step[si, 16:24] = sched_steps.unsqueeze(0).expand(m, -1)

                # Starting troops: 75% 4R+1S, 25% 5R+1S (spawned near inner CC r=5.8 so quiet flanks start in genuine black fog!)
                u_types9 = torch.tensor([0, 0, 0, 0, 1, 0], dtype=torch.long, device=self.device).unsqueeze(0).expand(m, -1)
                self._spawn_units(si, u_types9, center_r=5.8, spread=2.4, base_ang=fa)
                only_5u = self._rand((m,)) < 0.75
                self.u_alive[si[only_5u], 5] = False

                # Enemies (36 slots):
                # 0..9: 10 Quarry-pocket slow Walkers (+1..2 light Mediums) clustered around `(qx9, qy9)` (r=1.5..5.5)
                # 10..21: 12 staggered 360° roaming leakers (6 Walkers + 6 fast 1.75c/s Workers/Runners, r=25..34, invisible until delay==0!)
                # 22..33: 12 outer sleeping danger packs (6 Runners + 5 Walkers + 1 Chubby at r=27..35.5)
                # 34: DoomVillage (r=27.5..33.5, 50% unexplored in dark fog!); 35: Mutant/DEAF Giant (50% unexplored in dark fog!)
                e_types9 = torch.zeros((m, 36), dtype=torch.long, device=self.device)
                e_types9[:, :8] = 0
                e_types9[:, 8:10] = (self._rand((m, 2)) < 0.40).long()
                e_types9[:, 10:16] = 0
                e_types9[:, 16:22] = 1
                e_types9[:, 22:27] = 0
                e_types9[:, 27:33] = 1
                e_types9[:, 33] = 2
                e_types9[:, 34] = 7
                e_types9[:, 35] = torch.where(self._rand((m,)) < 0.50, torch.full((m,), 5, dtype=torch.long, device=self.device), torch.full((m,), 6, dtype=torch.long, device=self.device))

                self.e_type[si, :36] = e_types9
                self.e_alive[si, :36] = True
                self.e_awake[si, :36] = False
                mhp9 = self.e_specs[e_types9, 0]
                self.e_max_hp[si, :36] = mhp9
                self.e_hp[si, :36] = mhp9

                # 0..9 around Quarry pocket `(qx9, qy9)` (save pocket coords in `goal_pos` for S9 pocket check via `_s9_pocket_pos`!)
                self._s9_pocket_pos[si, 0] = qx9
                self._s9_pocket_pos[si, 1] = qy9
                qp_a = self._rand((m, 10)) * (2.0 * math.pi)
                qp_r = 1.5 + self._rand((m, 10)) * 4.0
                self.e_pos[si, :10, 0] = (qx9.unsqueeze(1) + torch.cos(qp_a) * qp_r).clamp(2.5, ARENA_SIZE - 2.5)
                self.e_pos[si, :10, 1] = (qy9.unsqueeze(1) + torch.sin(qp_a) * qp_r).clamp(2.5, ARENA_SIZE - 2.5)

                # 10..21 staggered multi-edge roamers (absent/invisible in dark fog until `e_delay_steps == 0`!)
                # Micro v4_3 timing fix: Walkers (`0.40 c/s`) start at `r=18.0..23.5` and Runners (`1.75 c/s`) at `r=21.5..27.5`
                # with `delay=8..165` so 100% of multi-flank leakers genuinely reach the colony inside the 320-step episode!
                roam_bias = self._rand((m, 12)) < 0.35
                roam_a_uni = self._rand((m, 12)) * (2.0 * math.pi)
                roam_a_hse = b_a9[:, 1:2] + (self._rand((m, 12)) - 0.25) * 1.45
                roam_a = torch.where(roam_bias, roam_a_hse, roam_a_uni)
                is_roam_runner = torch.arange(12, device=self.device).unsqueeze(0) >= 6
                roam_r = torch.where(
                    is_roam_runner,
                    21.5 + self._rand((m, 12)) * 6.0,
                    18.0 + self._rand((m, 12)) * 5.5,
                )
                self.e_pos[si, 10:22, 0] = (CC_POS[0] + torch.cos(roam_a) * roam_r).clamp(2.0, ARENA_SIZE - 2.0)
                self.e_pos[si, 10:22, 1] = (CC_POS[1] + torch.sin(roam_a) * roam_r).clamp(2.0, ARENA_SIZE - 2.0)
                base_del = torch.linspace(8.0, 165.0, 12, device=self.device).long().unsqueeze(0) + self._randint(0, 14, (m, 12))
                self.e_delay_steps[si, 10:22] = base_del

                # 22..33 outer sleepers (35% 900% VO close-proximity variant places DoomVillage & sleeping Runner pack
                # at authentic `r = 16.5..22.5` on non-quarry flank `fa + 1.45` so early troops learn NEVER to over-extend
                # or fire loud weapons toward close-in 900% Runner/DoomVillage flanks while clearing the safe Quarry side!)
                is_vo900 = self._rand((m,)) < 0.45
                dv_a9 = torch.where(
                    is_vo900,
                    fa + 1.45 + (self._rand((m,)) - 0.5) * 0.45,
                    fa + 1.05 + (self._rand((m,)) - 0.5) * 0.40,
                )
                dv_r9 = torch.where(
                    is_vo900,
                    17.8 + self._rand((m,)) * 4.5,
                    27.5 + self._rand((m,)) * 5.5,
                )
                sl_a_ring = self._rand((m, 12)) * (2.0 * math.pi)
                sl_a_nest = dv_a9.unsqueeze(1) + (self._rand((m, 12)) - 0.5) * 0.45
                is_nest_sl = torch.arange(12, device=self.device).unsqueeze(0) >= 6
                sl_a9 = torch.where(is_nest_sl, sl_a_nest, sl_a_ring)
                sl_r_vo = torch.where(is_nest_sl, 16.5 + self._rand((m, 12)) * 5.5, 22.0 + self._rand((m, 12)) * 9.0)
                sl_r_std = 26.5 + self._rand((m, 12)) * 8.5
                sl_r9 = torch.where(is_vo900.unsqueeze(1), sl_r_vo, sl_r_std)
                self.e_pos[si, 22:34, 0] = (CC_POS[0] + torch.cos(sl_a9) * sl_r9).clamp(2.5, ARENA_SIZE - 2.5)
                self.e_pos[si, 22:34, 1] = (CC_POS[1] + torch.sin(sl_a9) * sl_r9).clamp(2.5, ARENA_SIZE - 2.5)

                # 34: DoomVillage; 35: Mutant or DEAF Giant (50% start unexplored so t=0 can have 0 visible enemies!)
                haz_exp9 = self._rand((m,)) < 0.50
                self.e_pos[si, 34, 0] = (CC_POS[0] + torch.cos(dv_a9) * dv_r9).clamp(3.0, ARENA_SIZE - 3.0)
                self.e_pos[si, 34, 1] = (CC_POS[1] + torch.sin(dv_a9) * dv_r9).clamp(3.0, ARENA_SIZE - 3.0)
                self.e_nest_pool[si, 34] = 12
                self.e_explored[si, 34] = haz_exp9
                self.e_last_seen_pos[si, 34] = self.e_pos[si, 34]

                hz2_a = fa - 1.35 + (self._rand((m,)) - 0.5) * 0.50
                hz2_r = torch.where(e_types9[:, 35] == 5, 31.5 + self._rand((m,)) * 4.5, 28.0 + self._rand((m,)) * 4.5)
                self.e_pos[si, 35, 0] = (CC_POS[0] + torch.cos(hz2_a) * hz2_r).clamp(3.0, ARENA_SIZE - 3.0)
                self.e_pos[si, 35, 1] = (CC_POS[1] + torch.sin(hz2_a) * hz2_r).clamp(3.0, ARENA_SIZE - 3.0)
                self.e_explored[si, 35] = haz_exp9
                self.e_last_seen_pos[si, 35] = self.e_pos[si, 35]

            elif sc == 10:
                # S10: Mid/Late-Game Large Mixed-Army Chokepoint Swarm Defense (12 units vs 36-zombie mixed horde + Specials!)
                # Trains scalable swarm free-fire (`StopHold` / `AttackMove` + one-shot `SetStrongest` on Snipers)
                # combined with Thanatos rocket AOE, surgical `FocusEnemy(eid)` on Harpies/Spitters, and kiting Venom splash!
                self.goal_type[si] = GOAL_GARRISON_CHOKE
                self.is_wave[si] = 1.0
                self.macro_urgency[si] = 0.95
                self.goal_pos[si, 0] = CC_POS[0] + torch.cos(fa) * 10.5
                self.goal_pos[si, 1] = CC_POS[1] + torch.sin(fa) * 10.5

                # Structures: slot 0 = CC, slot 1 = Front Ballista (r=12.5), slots 2..3 = dual TrapStakes killzone (r=15.0),
                # slots 4..7 = 4 vulnerable civil houses behind the defense line (r=6.5..9.0)
                self.b_pos[si, 1, 0] = CC_POS[0] + torch.cos(fa) * 12.5
                self.b_pos[si, 1, 1] = CC_POS[1] + torch.sin(fa) * 12.5
                self.b_kind[si, 1] = BLDG_KIND_BALLISTA
                self.b_hp[si, 1] = 1000.0
                self.b_max_hp[si, 1] = 1000.0

                self.b_pos[si, 2, 0] = CC_POS[0] + torch.cos(fa - 0.16) * 15.2
                self.b_pos[si, 2, 1] = CC_POS[1] + torch.sin(fa - 0.16) * 15.2
                self.b_kind[si, 2] = BLDG_KIND_TRAP_STAKES
                self.b_hp[si, 2] = 150.0
                self.b_max_hp[si, 2] = 150.0

                self.b_pos[si, 3, 0] = CC_POS[0] + torch.cos(fa + 0.16) * 15.2
                self.b_pos[si, 3, 1] = CC_POS[1] + torch.sin(fa + 0.16) * 15.2
                self.b_kind[si, 3] = BLDG_KIND_TRAP_STAKES
                self.b_hp[si, 3] = 150.0
                self.b_max_hp[si, 3] = 150.0

                civ_a10 = fa.unsqueeze(1) + math.pi + torch.linspace(-1.2, 1.2, 4, device=self.device).unsqueeze(0)
                civ_r10 = 6.5 + self._rand((m, 4)) * 2.5
                self.b_pos[si, 4:8, 0] = (CC_POS[0] + torch.cos(civ_a10) * civ_r10).clamp(4.0, ARENA_SIZE - 4.0)
                self.b_pos[si, 4:8, 1] = (CC_POS[1] + torch.sin(civ_a10) * civ_r10).clamp(4.0, ARENA_SIZE - 4.0)
                self.b_kind[si, 4:8] = BLDG_KIND_CIVIL
                self.b_hp[si, 4:8] = 60.0
                self.b_max_hp[si, 4:8] = 60.0

                # Full 12-unit mixed late-mid army: 5 Snipers + 3 Soldiers + 2 Rangers + 2 Thanatos behind killzone
                u_types10 = torch.tensor([2, 2, 2, 2, 2, 1, 1, 1, 0, 0, 3, 3], dtype=torch.long, device=self.device).unsqueeze(0).expand(m, -1)
                self._spawn_units(si, u_types10, center_r=10.0, spread=2.4, base_ang=fa)

                # 36-zombie staggered chokepoint wave (slots 0..35; leaves 36..71 free for cascades):
                # 14 Walkers (0) + 14 Runners (1) + 2 Chubbies (2) + 4 Spitters/Venom (3) + 2 Harpies (4)
                e_types10 = torch.tensor(
                    [0] * 14 + [1] * 14 + [2] * 2 + [3] * 4 + [4] * 2,
                    dtype=torch.long,
                    device=self.device,
                ).unsqueeze(0).expand(m, -1)
                self.e_type[si, :36] = e_types10
                self.e_alive[si, :36] = True
                self.e_awake[si, :36] = True
                self.e_explored[si, :36] = True
                mhp10 = self.e_specs[e_types10, 0]
                self.e_max_hp[si, :36] = mhp10
                self.e_hp[si, :36] = mhp10

                # Surge down main chokepoint corridor (`fa +- 0.55`) from authentic wave standoff `r = 24.0..34.5c`
                e_ang10 = fa.unsqueeze(1) + (self._rand((m, 36)) - 0.5) * 1.10
                e_rad10 = 24.0 + self._rand((m, 36)) * 10.5
                self.e_pos[si, :36, 0] = (CC_POS[0] + torch.cos(e_ang10) * e_rad10).clamp(2.5, ARENA_SIZE - 2.5)
                self.e_pos[si, :36, 1] = (CC_POS[1] + torch.sin(e_ang10) * e_rad10).clamp(2.5, ARENA_SIZE - 2.5)
                self.e_last_seen_pos[si, :36] = self.e_pos[si, :36]
                del10 = torch.where(
                    torch.arange(36, device=self.device).unsqueeze(0) < 16,
                    torch.zeros((m, 36), dtype=torch.long, device=self.device),
                    self._randint(10, 49, (m, 36)),
                )
                self.e_delay_steps[si, :36] = del10

        # Push spawned outer buildings/pickups, units, and enemies outside `obs_circles` (with extra clearance so
        # no S7 pickup crate or unit can ever spawn trapped inside an impassable rock/lake!)
        self.b_ever_spawned[idx] = self.b_alive[idx].clone()
        self.b_pos[idx, 1:] = self._push_out_of_obstacles(self.b_pos[idx, 1:], env_idx=idx, pad=1.15, include_buildings=False)
        self.u_pos[idx] = self._push_out_of_obstacles(self.u_pos[idx], env_idx=idx, pad=0.35, include_buildings=True)
        # Micro v4_4: Populate real 360-deg unexplored outer wilderness sleeping zombie sea (slots 40..55)
        # AFTER buildings & units are finalized so kiting outward into black fog hits real TAB zombie packs!
        self._spawn_outer_wilderness_sea(idx, scen, front_ang)
        self.e_pos[idx] = self._push_out_of_obstacles(self.e_pos[idx], env_idx=idx, pad=0.80)
        self.e_last_seen_pos[idx] = torch.where(self.e_explored[idx].unsqueeze(-1), self.e_pos[idx], self.e_last_seen_pos[idx])

        # Micro v4_8: Pre-mark scouted gray-fog outer arcs (`r=15..29c`) on 55% of S2/S3/S4/S5/S9 episodes so
        # outer sleeping packs (`e_is_outer_sea` & outer sleepers) frequently sit inside explored-but-unwatched
        # GRAY FOG (`0.45`), teaching the policy never to treat previously-glimpsed gray fog as safe base interior (`1.0`)!
        n_res = int(idx.numel())
        gray_seed_m = ((scen == 2) | (scen == 3) | (scen == 4) | (scen == 5) | (scen == 9)) & (self._rand((n_res,)) < 0.55)
        if gray_seed_m.any():
            g_idx = idx[gray_seed_m]
            gn = int(g_idx.numel())
            c_xy = self.noise_cell_xy.unsqueeze(0)  # [1, 400, 2]
            c_dx = c_xy[..., 0] - CC_POS[0]
            c_dy = c_xy[..., 1] - CC_POS[1]
            c_r = torch.hypot(c_dx, c_dy)
            c_ang = torch.atan2(c_dy, c_dx)
            scout_a = front_ang[gray_seed_m].unsqueeze(1) + (self._rand((gn, 1)) - 0.5) * 1.4
            ang_diff = torch.remainder(c_ang - scout_a + math.pi, 2.0 * math.pi) - math.pi
            full_ring = self._rand((gn, 1)) < 0.45
            arc_ok = full_ring | (ang_diff.abs() <= 1.35)
            pre_gray = (c_r >= 15.0) & (c_r <= 29.5) & arc_ok
            self.explored_grid[g_idx] = self.explored_grid[g_idx] | pre_gray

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

    def _spawn_enemies_s5_noisy_day1(
        self,
        si: torch.Tensor,
        e_types: torch.Tensor,
        awake_m: torch.Tensor,
        front_ang: torch.Tensor,
    ) -> None:
        """Spawns dense 900% Day-1 perimeter sleepers (r=13.5..19.5) + 6 creeping leakers across 4 flanks."""
        m, ne = e_types.shape
        self.e_type[si, :ne] = e_types
        self.e_alive[si, :ne] = True
        self.e_awake[si, :ne] = awake_m
        max_hp = self.e_specs[e_types, 0]
        self.e_max_hp[si, :ne] = max_hp
        self.e_hp[si, :ne] = max_hp

        flank4 = torch.linspace(0.0, 2.0 * math.pi * 0.75, 4, device=self.device)
        pick4 = self._randint(0, 4, (m, ne))
        a_ang = front_ang.unsqueeze(1) + flank4[pick4] + (self._rand((m, ne)) - 0.5) * 0.45
        a_rad = 13.5 + self._rand((m, ne)) * 4.0

        slot_idx = torch.arange(ne, device=self.device).unsqueeze(0)
        is_inner_idle = (slot_idx >= 6) & (slot_idx < 10)
        in_ang = front_ang.unsqueeze(1) + flank4[pick4] + (self._rand((m, ne)) - 0.5) * 0.55
        in_rad = 11.5 + self._rand((m, ne)) * 2.5

        s_ang = self._rand((m, ne)) * (2.0 * math.pi)
        s_rad = 13.5 + self._rand((m, ne)) * 6.0
        s_ang = torch.where(is_inner_idle, in_ang, s_ang)
        s_rad = torch.where(is_inner_idle, in_rad, s_rad)

        ang = torch.where(awake_m, a_ang, s_ang)
        rad = torch.where(awake_m, a_rad, s_rad)
        self.e_pos[si, :ne, 0] = (CC_POS[0] + torch.cos(ang) * rad).clamp(1.5, ARENA_SIZE - 1.5)
        self.e_pos[si, :ne, 1] = (CC_POS[1] + torch.sin(ang) * rad).clamp(1.5, ARENA_SIZE - 1.5)

    def _spawn_outer_wilderness_sea(self, idx: torch.Tensor, scen: torch.Tensor, front_ang: torch.Tensor) -> None:
        """Populates slots `40..57` (18 real sleeping outer zombies: 6 Walkers + 11 Runners + 1 Chubby) around
        the unexplored outer perimeter ring so kiting blindly outward into black fog triggers authentic TAB
        wilderness aggro instead of hitting an empty safe arena boundary!"""
        # S10 fills enemy slots 0..51 with a 52-zombie swarm wave -> skip outer wilderness sea on S10 completely!
        keep_sea = scen != 10
        if not keep_sea.any():
            return
        idx = idx[keep_sea]
        scen = scen[keep_sea]
        front_ang = front_ang[keep_sea]
        n = int(idx.numel())
        n_sea = 18
        sl0, sl1 = 40, 40 + n_sea
        base_ang = torch.linspace(0.0, 2.0 * math.pi * (1.0 - 1.0 / n_sea), n_sea, device=self.device).unsqueeze(0)
        sea_ang = front_ang.unsqueeze(1) + base_ang + (self._rand((n, n_sea)) - 0.5) * 0.25
        is_s9 = scen == 9
        r_min = torch.where(is_s9, torch.full((n,), 24.5, device=self.device), torch.full((n,), 21.0, device=self.device)).unsqueeze(1)
        r_span = torch.where(is_s9, torch.full((n,), 9.5, device=self.device), torch.full((n,), 10.0, device=self.device)).unsqueeze(1)
        sea_r = r_min + self._rand((n, n_sea)) * r_span
        sx = (CC_POS[0] + torch.cos(sea_ang) * sea_r).clamp(2.0, ARENA_SIZE - 2.0)
        sy = (CC_POS[1] + torch.sin(sea_ang) * sea_r).clamp(2.0, ARENA_SIZE - 2.0)
        s_pos = torch.stack([sx, sy], dim=-1)  # [n, 18, 2]

        # Guarantee zero accidental spawn-overlap with alive buildings, units, clear-push objectives, quarry pockets, or pickups!
        sb_d = torch.cdist(s_pos, self.b_pos[idx])  # [n, 18, B_MAX]
        sb_d = torch.where(self.b_alive[idx][:, None, :], sb_d, torch.full_like(sb_d, 999.0))
        too_close_b = sb_d.min(dim=-1).values < 9.0

        su_d = torch.cdist(s_pos, self.u_pos[idx])  # [n, 18, U_MAX]
        su_d = torch.where(self.u_alive[idx][:, None, :], su_d, torch.full_like(su_d, 999.0))
        too_close_u = su_d.min(dim=-1).values < 9.0

        # Keep clear corridor around push goals (S1/S2/S6/S8) & S9 Quarry pocket so legitimate GOAL_CLEAR_PUSH isn't sabotaged
        need_goal_clr = (self.goal_type[idx] == GOAL_CLEAR_PUSH) | (scen == 6)
        sg_d = torch.norm(s_pos - self.goal_pos[idx][:, None, :], dim=-1)
        too_close_g = need_goal_clr.unsqueeze(1) & (sg_d < 7.5)

        sq_d = torch.norm(s_pos - self._s9_pocket_pos[idx][:, None, :], dim=-1)
        too_close_q = is_s9.unsqueeze(1) & (sq_d < 8.5)

        valid_sea = ~(too_close_b | too_close_u | too_close_g | too_close_q)

        # Authentic wilderness mix: 6 Walkers (0) + 11 Runners (1) + 1 Chubby (2)
        base_types = torch.tensor([0, 1, 1, 0, 1, 1, 0, 1, 1, 0, 1, 1, 0, 1, 2, 0, 1, 1], dtype=torch.long, device=self.device)
        sea_types = base_types.unsqueeze(0).expand(n, -1).clone()
        sea_mhp = self.e_specs[sea_types, 0]

        self.e_pos[idx, sl0:sl1] = s_pos
        self.e_type[idx, sl0:sl1] = sea_types
        self.e_max_hp[idx, sl0:sl1] = sea_mhp
        self.e_hp[idx, sl0:sl1] = sea_mhp
        self.e_alive[idx, sl0:sl1] = valid_sea
        self.e_awake[idx, sl0:sl1] = False
        self.e_explored[idx, sl0:sl1] = False
        self.e_delay_steps[idx, sl0:sl1] = 0
        self.e_is_outer_sea[idx, sl0:sl1] = valid_sea

    def _update_explored_grid(self, u_vis: torch.Tensor, b_vis: torch.Tensor) -> None:
        """Monotonically updates the 20x20 (4x4 cell) explored fog mask using exact vanilla unit/building WatchRanges."""
        cells = self.noise_cell_xy.unsqueeze(0).expand(self.B, -1, -1)  # [B, 400, 2]
        uc_d = torch.cdist(self.u_pos, cells)  # [B, U, 400]
        u_exp = ((uc_d <= (u_vis + 0.5).unsqueeze(-1)) & self.u_alive.unsqueeze(-1)).any(dim=1)
        bc_d = torch.cdist(self.b_pos, cells)  # [B, B_MAX, 400]
        b_exp = ((bc_d <= (b_vis + 0.5).unsqueeze(-1)) & self.b_alive.unsqueeze(-1) & (b_vis.unsqueeze(-1) > 0.1)).any(dim=1)
        self.explored_grid = self.explored_grid | u_exp | b_exp

    def _compute_8ray_passability(self) -> torch.Tensor:
        """Computes 3-tier fog-honest normalized clearance [0..1] along 8 compass rays from each unit:
          - Obstacle passability checked at `[2.5, 5.5, 9.0]` cells (`clear_obs_mean` in `[0..1]`);
          - 3-tier fog & active vision lookahead checked at `[6.0, 10.5, 15.0]` cells (extending beyond Ranger `Watch=8`):
            * `1.00`: explored AND currently inside alive friendly unit/building `WatchRange` (bright vision);
            * `0.45`: explored in history (`explored_grid`) but currently OUTSIDE friendly `WatchRange` (gray fog — unseen roamers/packs can hide here!);
            * `0.30`: unexplored black fog;
          - Returns `clear_obs_mean * fog_mean` (Rock=`0.0`, Black fog=`0.30..0.53`, Gray fog=`0.45..0.63`, Watched safe=`1.0`).
        """
        B = self.B
        obs_dists = torch.tensor([2.5, 5.5, 9.0], dtype=torch.float32, device=self.device)
        pts = self.u_pos[:, :, None, None, :] + self.dir8[None, None, :, None, :] * obs_dists[None, None, None, :, None]
        in_bounds = (pts[..., 0] >= 1.5) & (pts[..., 0] <= ARENA_SIZE - 1.5) & (pts[..., 1] >= 1.5) & (pts[..., 1] <= ARENA_SIZE - 1.5)
        oc = self.obs_circles[:, None, None, None, :, :2]
        orad = self.obs_circles[:, None, None, None, :, 2] + 0.6
        d_obs = torch.norm(pts.unsqueeze(-2) - oc, dim=-1)
        clear_obs = (d_obs > orad).all(dim=-1)
        # Micro v4_9: Solid colony buildings (CC r=1.55+0.35, civil/Ballista r=0.95+0.35; excluding walkable TrapStakes/Pickups)
        # fold near+mid (`2.5c, 5.5c`) hits into 1 of the 3 passability slots (`1.0 -> 0.67`), preferring open streets (`1.0`)
        # over building walls (`0.67`) while keeping dense inner housing (`0.67 >= 0.50`) strictly preferred over gray/black fog (`0.45/0.30`)!
        b_solid = self.b_alive & ((self.b_kind == BLDG_KIND_CIVIL) | (self.b_kind == BLDG_KIND_BALLISTA))
        b_rad_ray = torch.full((B, B_MAX), 1.30, dtype=torch.float32, device=self.device)
        b_rad_ray[:, 0] = 1.90
        d_bldg_01 = torch.norm(pts[:, :, :, 0:2, :].unsqueeze(-2) - self.b_pos[:, None, None, None, :, :], dim=-1)
        clear_bldg_01 = ((d_bldg_01 > b_rad_ray[:, None, None, None, :]) | (~b_solid[:, None, None, None, :])).all(dim=-1).all(dim=-1)
        clear_bldg = torch.ones_like(clear_obs)
        clear_bldg[:, :, :, 0] = clear_bldg_01
        clear_mean = (in_bounds & clear_obs & clear_bldg).float().mean(dim=-1)

        fog_dists = torch.tensor([6.0, 10.5, 15.0], dtype=torch.float32, device=self.device)
        fpts = self.u_pos[:, :, None, None, :] + self.dir8[None, None, :, None, :] * fog_dists[None, None, None, :, None]
        f_in_b = (fpts[..., 0] >= 1.5) & (fpts[..., 0] <= ARENA_SIZE - 1.5) & (fpts[..., 1] >= 1.5) & (fpts[..., 1] <= ARENA_SIZE - 1.5)
        gx = (fpts[..., 0].long() >> 2).clamp(0, NOISE_GRID_N - 1)
        gy = (fpts[..., 1].long() >> 2).clamp(0, NOISE_GRID_N - 1)
        gflat = (gy * NOISE_GRID_N + gx).reshape(B, -1)
        pt_exp = self.explored_grid.gather(1, gflat).reshape(B, U_MAX, 8, 3) & f_in_b

        # Exact live WatchRange check for each lookahead sample `[B, U_MAX*8*3, 2]`
        fpts_flat = fpts.reshape(B, -1, 2)
        u_vis_r = (self.f_specs[self.u_type, 9] * self.map_vis_mul[:, None] + 0.5).unsqueeze(-1)
        b_vis_r = torch.where(
            self.b_kind == BLDG_KIND_CIVIL,
            torch.full_like(self.b_hp, 4.0),
            torch.where(self.b_kind == BLDG_KIND_BALLISTA, torch.full_like(self.b_hp, 12.0), torch.zeros_like(self.b_hp)),
        )
        b_vis_r[:, 0] = 16.0
        b_vis_r = (b_vis_r * self.map_vis_mul[:, None] + 0.5).unsqueeze(-1)
        u_wat_pt = ((torch.cdist(self.u_pos, fpts_flat) <= u_vis_r) & self.u_alive.unsqueeze(-1)).any(dim=1)
        b_wat_pt = ((torch.cdist(self.b_pos, fpts_flat) <= b_vis_r) & self.b_alive.unsqueeze(-1) & (b_vis_r > 0.6)).any(dim=1)
        pt_watched = (u_wat_pt | b_wat_pt).reshape(B, U_MAX, 8, 3)

        base_f = fpts[..., 0]
        fog_tier = torch.where(
            pt_exp & pt_watched,
            torch.ones_like(base_f),
            torch.where(pt_exp, torch.full_like(base_f, 0.45), torch.full_like(base_f, 0.30)),
        )
        fog_mean = fog_tier.mean(dim=-1)
        return clear_mean * fog_mean

    def _push_out_of_obstacles(
        self,
        pos: torch.Tensor,
        env_idx: torch.Tensor | None = None,
        pad: float = 0.45,
        include_buildings: bool = False,
    ) -> torch.Tensor:
        pos = pos.clamp(1.2, ARENA_SIZE - 1.2)
        obs_c = self.obs_circles if env_idx is None else self.obs_circles[env_idx]
        for o in range(O_MAX):
            oc = obs_c[:, o : o + 1, :2]
            rad = obs_c[:, o : o + 1, 2:3] + pad
            delta = pos - oc
            d = torch.norm(delta, dim=-1, keepdim=True).clamp(min=1e-4)
            inside = d < rad
            pushed = oc + (delta / d) * rad
            pos = torch.where(inside, pushed, pos)
        if include_buildings:
            b_pos_c = self.b_pos if env_idx is None else self.b_pos[env_idx]
            b_al_c = self.b_alive if env_idx is None else self.b_alive[env_idx]
            b_kd_c = self.b_kind if env_idx is None else self.b_kind[env_idx]
            b_sol = b_al_c & ((b_kd_c == BLDG_KIND_CIVIL) | (b_kd_c == BLDG_KIND_BALLISTA))
            for bi_c in range(B_MAX):
                bc = b_pos_c[:, bi_c : bi_c + 1, :]
                brad = (1.55 if bi_c == 0 else 0.95) + pad
                delta_b = pos - bc
                d_b = torch.norm(delta_b, dim=-1, keepdim=True).clamp(min=1e-4)
                inside_b = (d_b < brad) & b_sol[:, bi_c : bi_c + 1].unsqueeze(-1)
                pushed_b = bc + (delta_b / d_b) * brad
                pos = torch.where(inside_b, pushed_b, pos)
        return pos.clamp(1.2, ARENA_SIZE - 1.2)

    def get_obs(self) -> Dict[str, torch.Tensor]:
        B = self.B
        ue_delta = self.e_pos[:, None, :, :] - self.u_pos[:, :, None, :]  # [B, U, E, 2]
        ue_dist = torch.norm(ue_delta, dim=-1)  # [B, U, E]

        # Strict Vanilla Fog-of-War (`WatchRange` * DS `1.1x`, ZERO +4.0 unit / 13.0 tent / 24-cell black-fog cheat!):
        # - Units: Ranger=8, Soldier=6, Sniper=9, Thanatos=12
        # - Buildings: CC(slot 0)=16, Civil(TentHouse WatchRange=3+1=4.0!)=4.0, Ballista=12, TrapStakes/Pickup=0
        # - Delayed edge roamers (`e_delay_steps > 0`) are physically absent/unseen until their arrival step (`delay == 0`)!
        e_present = self.e_alive & (self.e_delay_steps == 0)
        u_vis = self.f_specs[self.u_type, 9] * self.map_vis_mul[:, None]  # [B, U]
        u_sees_e = (ue_dist <= u_vis.unsqueeze(-1)) & self.u_alive.unsqueeze(-1)
        be_dist = torch.norm(self.e_pos[:, None, :, :] - self.b_pos[:, :, None, :], dim=-1)  # [B, B_MAX, E]
        b_vis = torch.where(
            self.b_kind == BLDG_KIND_CIVIL,
            torch.full_like(self.b_hp, 4.0),
            torch.where(self.b_kind == BLDG_KIND_BALLISTA, torch.full_like(self.b_hp, 12.0), torch.zeros_like(self.b_hp)),
        )
        b_vis[:, 0] = 16.0
        b_vis = b_vis * self.map_vis_mul[:, None]
        self._update_explored_grid(u_vis, b_vis)
        b_sees_e = (be_dist <= b_vis.unsqueeze(-1)) & self.b_alive.unsqueeze(-1) & (b_vis.unsqueeze(-1) > 0.1)
        e_watched = e_present & (u_sees_e.any(dim=1) | b_sees_e.any(dim=1))  # [B, E]

        # Clear stale gray-fog ghosts whenever a friendly unit/building actively watches `e_last_seen_pos` and sees it empty!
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
        # Immobile DoomVillage (`e_type == 7`) reports awake only when damaged (1:1 parity with `live_neural_micro.py`)
        obs_e_awake_tok = torch.where(self.e_type == 7, (self.e_hp / self.e_max_hp.clamp(min=1.0)) < 0.99, obs_e_awake)
        obs_ue_delta = obs_e_pos[:, None, :, :] - self.u_pos[:, :, None, :]
        obs_ue_dist = torch.norm(obs_ue_delta, dim=-1)
        obs_be_dist = torch.norm(obs_e_pos[:, None, :, :] - self.b_pos[:, :, None, :], dim=-1)

        # Per-enemy distance to nearest alive vulnerable building (exclude TrapStakes & Pickups!)
        b_vuln = self.b_alive & (self.b_kind != BLDG_KIND_TRAP_STAKES) & (self.b_kind != BLDG_KIND_PICKUP)
        e_min_b_d = torch.where(b_vuln[:, :, None], obs_be_dist, torch.full_like(obs_be_dist, 999.0)).min(dim=1).values  # [B, E]
        # Gray-fog memory: explored static DoomVillages (e_type==7) & explored hazards/enemies near base (<=14c) stay remembered with e_wat=0!
        gray_remembered = self.e_explored & (~e_watched) & ((self.e_type >= 5) | (e_min_b_d <= 14.0))
        e_vis = e_present & (e_watched | gray_remembered)
        self._last_e_vis = e_vis
        self._last_obs_e_pos = obs_e_pos
        self._last_obs_e_awake = obs_e_awake

        # Exclude immobile DoomVillages (`e_type == 7`) from building-proximity base breach alerts!
        e_vis_mobile = e_vis & (self.e_type != 7)
        b_min_vis_e_d = torch.where(e_vis_mobile[:, None, :], obs_be_dist, torch.full_like(obs_be_dist, 999.0)).min(dim=-1).values  # [B, B_MAX]
        global_min_e_b = torch.where(b_vuln, b_min_vis_e_d, torch.full_like(b_min_vis_e_d, 999.0)).min(dim=-1).values  # [B]

        # Global Emergency Alert Summary (civil & turret buildings only)
        b_threat = torch.where(b_vuln, (16.0 - b_min_vis_e_d).clamp(min=0.0) / 16.0 + self.b_under_atk * 1.5, torch.full_like(b_min_vis_e_d, -1.0))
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

        # Sync per-unit goal tensors for standard single-goal arenas (preserves 100% compatibility with tests mutating `env.goal_*`)
        cust = self._u_goal_custom.unsqueeze(-1)
        eff_u_gt = torch.where(cust, self.u_goal_type, self.goal_type[:, None].expand(-1, U_MAX))
        eff_u_gp = torch.where(cust.unsqueeze(-1), self.u_goal_pos, self.goal_pos[:, None, :].expand(-1, U_MAX, -1))
        eff_u_gu = torch.where(cust, self.u_goal_urg, self.macro_urgency[:, None].expand(-1, U_MAX))

        goal_oh = torch.zeros((B, U_MAX, 4), dtype=torch.float32, device=self.device)
        goal_oh.scatter_(2, eff_u_gt.unsqueeze(-1), 1.0)
        sf[:, :, 21:25] = goal_oh
        rel_goal = eff_u_gp - self.u_pos
        goal_d = torch.norm(rel_goal, dim=-1)
        sf[:, :, 25] = (rel_goal[..., 0] / 28.0).clamp(-1.5, 1.5)
        sf[:, :, 26] = (rel_goal[..., 1] / 28.0).clamp(-1.5, 1.5)
        sf[:, :, 27] = (goal_d / 28.0).clamp(0.0, 1.5)
        sf[:, :, 28] = eff_u_gu

        rel_al = alert_pos[:, None, :] - self.u_pos
        sf[:, :, 29] = (rel_al[..., 0] / 28.0).clamp(-1.5, 1.5)
        sf[:, :, 30] = (rel_al[..., 1] / 28.0).clamp(-1.5, 1.5)
        sf[:, :, 31] = alert_urg[:, None].expand(-1, U_MAX)
        sf[:, :, 32] = (allies_near_alert[:, None] / 6.0).clamp(0.0, 2.0).expand(-1, U_MAX)
        sf[:, :, 33] = (self.u_alive.float().sum(dim=-1, keepdim=True) / self.u_init_cnt.unsqueeze(-1)).clamp(0.0, 1.0).expand(-1, U_MAX)
        sf[:, :, 34] = ((e_vis & obs_e_awake & (self.e_type != 7)).float().sum(dim=-1, keepdim=True) / 30.0).clamp(0.0, 1.5).expand(-1, U_MAX)
        sf[:, :, 35] = self.is_wave[:, None].expand(-1, U_MAX)
        sf[:, :, 36] = (self.map_noise_mul[:, None] / 2.0).expand(-1, U_MAX)
        sf[:, :, 37] = (global_min_e_b[:, None] / 20.0).clamp(0.0, 1.5).expand(-1, U_MAX)

        # --- 2. Hybrid Top-16 Visible Enemy Tokens [B, U, 16, 12] ---
        # Slots 0..7: 8 closest visible zombies to *self*
        # Slots 8..13: 6 most base-threatening visible zombies (deduplicated from 0..7)
        # Slots 14..15: up to 2 high-impact hazards (Mutant/Giant/DoomVillage, e_type>=5), falling back to #7/#8 base-threatening!
        masked_ue_d = torch.where(e_vis[:, None, :], obs_ue_dist, torch.full_like(obs_ue_dist, 1e4))
        near_d, near_i = torch.topk(masked_ue_d, k=8, dim=-1, largest=False)
        valid_near = near_d < 9000.0

        haz_mask = e_vis & (self.e_type >= 5)
        haz_d_u = torch.where(haz_mask[:, None, :], obs_ue_dist, torch.full_like(obs_ue_dist, 1e4)).clone()
        haz_cur = haz_d_u.gather(2, near_i)
        haz_d_u.scatter_(2, near_i, torch.where(valid_near, torch.full_like(near_d, 1e4), haz_cur))
        haz_d, haz_i = torch.topk(haz_d_u, k=2, dim=-1, largest=False)
        valid_haz = haz_d < 9000.0

        is_mobile_awake = obs_e_awake & (self.e_type != 7)
        base_thr_d = torch.where(e_vis, e_min_b_d - torch.where(is_mobile_awake, 4.0, 0.0), torch.full_like(e_min_b_d, 1e4))
        base_d_u = base_thr_d[:, None, :].expand(-1, U_MAX, -1).clone()
        cur_vals = base_d_u.gather(2, near_i)
        base_d_u.scatter_(2, near_i, torch.where(valid_near, torch.full_like(near_d, 1e4), cur_vals))
        cur_hvals = base_d_u.gather(2, haz_i)
        base_d_u.scatter_(2, haz_i, torch.where(valid_haz, torch.full_like(haz_d, 1e4), cur_hvals))
        thr_d, thr_i = torch.topk(base_d_u, k=8, dim=-1, largest=False)
        valid_thr = thr_d < 9000.0

        # Slot 14 = haz[0] if valid else thr[6]; Slot 15 = haz[1] if valid else (thr[6] if haz[0] valid else thr[7])
        s14_i = torch.where(valid_haz[..., 0], haz_i[..., 0], thr_i[..., 6])
        s14_v = torch.where(valid_haz[..., 0], valid_haz[..., 0], valid_thr[..., 6])
        s15_fb_i = torch.where(valid_haz[..., 0], thr_i[..., 6], thr_i[..., 7])
        s15_fb_v = torch.where(valid_haz[..., 0], valid_thr[..., 6], valid_thr[..., 7])
        s15_i = torch.where(valid_haz[..., 1], haz_i[..., 1], s15_fb_i)
        s15_v = torch.where(valid_haz[..., 1], valid_haz[..., 1], s15_fb_v)

        top_ei = torch.cat([near_i, thr_i[..., :6], s14_i.unsqueeze(-1), s15_i.unsqueeze(-1)], dim=-1)  # [B, U, 16]
        top_ed = torch.gather(masked_ue_d, 2, top_ei)
        e_tok_mask = torch.cat([valid_near, valid_thr[..., :6], s14_v.unsqueeze(-1), s15_v.unsqueeze(-1)], dim=-1)  # [B, U, 16]

        # Cache pointer targets for next `step()`
        self._last_top_ei = top_ei
        self._last_e_mask = e_tok_mask
        self._last_e_wat = e_watched

        # Count how many alive teammates are strictly closer to each selected enemy than self!
        u_eff_d = torch.where(self.u_alive[:, :, None], obs_ue_dist, torch.full_like(obs_ue_dist, 1e4))  # [B, U, E]
        allies_closer_all = (u_eff_d[:, None, :, :] < (obs_ue_dist[:, :, None, :] - 0.75)).sum(dim=2).float()  # [B, U, E]
        sel_allies_closer = torch.gather(allies_closer_all, 2, top_ei)

        flat_b = torch.arange(B, device=self.device)[:, None, None].expand(-1, U_MAX, K_ENEMY)
        sel_e_pos = obs_e_pos[flat_b, top_ei]
        sel_e_vel = obs_e_vel[flat_b, top_ei]
        sel_e_type = self.e_type[flat_b, top_ei]
        sel_e_hp = self.e_hp[flat_b, top_ei] / self.e_max_hp[flat_b, top_ei].clamp(min=1.0)
        sel_e_aw = obs_e_awake_tok[flat_b, top_ei].float()
        sel_e_wat = e_watched[flat_b, top_ei].float()
        sel_e_prio = self.e_specs[sel_e_type, 6] / 10.0
        sel_e_bdist = e_min_b_d[flat_b, top_ei]
        sel_e_rel = sel_e_pos - self.u_pos[:, :, None, :]

        # Micro v6 Fog-Honest Zombie Target-Lock Features (`ch12 = is_targeting_me`, `ch13 = is_targeting_bldg`):
        # Matches `step()` exact zombie aggro priority (`pick_unit = near_u_d <= near_b_d + 2.5`) and TAB's
        # `BData.TargetEntityRef`, strictly masked to currently watched (`e_watched`) awake mobile zombies!
        u_d_obs_e = torch.where(self.u_alive[:, :, None], obs_ue_dist, torch.full_like(obs_ue_dist, 999.0))
        near_u_d_obs, near_u_i_obs = u_d_obs_e.min(dim=1)  # [B, E]
        e_pick_u_obs = near_u_d_obs <= (e_min_b_d + 2.5)
        e_act_wat_obs = e_watched & obs_e_awake & (self.e_type != 7)
        u_ar_obs = torch.arange(U_MAX, device=self.device)[None, :, None]
        e_tgt_me_all = e_act_wat_obs[:, None, :] & e_pick_u_obs[:, None, :] & (near_u_i_obs[:, None, :] == u_ar_obs)
        e_tgt_bldg_all = (e_act_wat_obs[:, None, :] & (~e_pick_u_obs[:, None, :]) & (e_min_b_d[:, None, :] < 500.0)).expand(-1, U_MAX, -1)
        sel_e_tgt_me = torch.gather(e_tgt_me_all, 2, top_ei).float()
        sel_e_tgt_bldg = torch.gather(e_tgt_bldg_all, 2, top_ei).float()

        e_tok = torch.zeros((B, U_MAX, K_ENEMY, ENEMY_FEAT_DIM), dtype=torch.float32, device=self.device)
        e_tok[..., 0] = (sel_e_rel[..., 0] / 24.0).clamp(-1.5, 1.5)
        e_tok[..., 1] = (sel_e_rel[..., 1] / 24.0).clamp(-1.5, 1.5)
        e_tok[..., 2] = (top_ed / 24.0).clamp(0.0, 1.5)
        e_tok[..., 3] = sel_e_type.float() / 7.0
        e_tok[..., 4] = sel_e_hp.clamp(0.0, 1.0)
        e_tok[..., 5] = sel_e_aw
        e_tok[..., 6] = sel_e_wat
        e_tok[..., 7] = sel_e_prio
        e_tok[..., 8] = (sel_e_vel[..., 0] / 5.0).clamp(-1.5, 1.5)
        e_tok[..., 9] = (sel_e_vel[..., 1] / 5.0).clamp(-1.5, 1.5)
        e_tok[..., 10] = (sel_e_bdist / 20.0).clamp(0.0, 1.5)
        e_tok[..., 11] = (sel_allies_closer / 4.0).clamp(0.0, 1.5)
        e_tok[..., 12] = sel_e_tgt_me
        e_tok[..., 13] = sel_e_tgt_bldg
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

        # --- 4. 360-Degree Perimeter Envelope & Tactical Building Tokens [B, U, 8, 8] ---
        b_pos_k = self.b_pos[:, :K_BLDG, :]  # [B, 8, 2]
        b_hp_r_all = (self.b_hp / self.b_max_hp.clamp(min=1.0)).clamp(0.0, 1.0)
        tok_hp_r = b_hp_r_all[:, :K_BLDG].clone()
        tok_uatk = self.b_under_atk[:, :K_BLDG].clone()
        tok_min_ed = b_min_vis_e_d[:, :K_BLDG].clone()

        # Roll up sprawling interior/mid-ring colony structures (`slots 8..23`) into their nearest angular
        # perimeter sector envelope token (`1..7`) so any scratch or approaching zombie on a 24-house colony
        # is immediately visible in the 8-token observation!
        if B_MAX > K_BLDG and self.b_alive[:, K_BLDG:].any():
            cc_xy_t = torch.tensor(CC_POS, device=self.device)[None, None, :]
            anc_v = b_pos_k[:, 1:K_BLDG, :] - cc_xy_t                                  # [B, 7, 2]
            anc_u = anc_v / torch.norm(anc_v, dim=-1, keepdim=True).clamp(min=1e-4)
            ext_v = self.b_pos[:, K_BLDG:, :] - cc_xy_t                                 # [B, 16, 2]
            ext_u = ext_v / torch.norm(ext_v, dim=-1, keepdim=True).clamp(min=1e-4)
            # Cosine similarity `[B, 16, 7]`, masking dead or non-struct anchor slots (e.g. Pickup/Trap)
            anc_valid = self.b_alive[:, 1:K_BLDG] & (self.b_kind[:, 1:K_BLDG] != BLDG_KIND_PICKUP) & (self.b_kind[:, 1:K_BLDG] != BLDG_KIND_TRAP_STAKES)
            cos_sim = torch.einsum("bei,bai->bea", ext_u, anc_u)
            cos_sim = torch.where(anc_valid[:, None, :], cos_sim, torch.full_like(cos_sim, -10.0))
            best_anc = cos_sim.argmax(dim=-1) + 1  # [B, 16] in 1..7
            ext_alive = self.b_alive[:, K_BLDG:]
            for ej in range(B_MAX - K_BLDG):
                ea_m = ext_alive[:, ej]
                if not ea_m.any():
                    continue
                bi_e = torch.nonzero(ea_m, as_tuple=False).squeeze(-1)
                sl_e = best_anc[bi_e, ej]
                j_abs = K_BLDG + ej
                tok_hp_r[bi_e, sl_e] = torch.minimum(tok_hp_r[bi_e, sl_e], b_hp_r_all[bi_e, j_abs])
                tok_uatk[bi_e, sl_e] = torch.maximum(tok_uatk[bi_e, sl_e], self.b_under_atk[bi_e, j_abs])
                tok_min_ed[bi_e, sl_e] = torch.minimum(tok_min_ed[bi_e, sl_e], b_min_vis_e_d[bi_e, j_abs])

        ub_rel = b_pos_k[:, None, :, :] - self.u_pos[:, :, None, :]  # [B, U, 8, 2]
        ub_dist = torch.norm(ub_rel, dim=-1)  # [B, U, 8]
        # Count alive teammates currently guarding each perimeter anchor (within 7.5 cells of b_pos_k)
        allies_guarding_b = ((ub_dist <= 7.5) & self.u_alive.unsqueeze(-1)).float().sum(dim=1)  # [B, 8]
        b_tok_mask = self.b_alive[:, None, :K_BLDG].expand(-1, U_MAX, -1)
        b_tok = torch.zeros((B, U_MAX, K_BLDG, BLDG_FEAT_DIM), dtype=torch.float32, device=self.device)
        b_tok[..., 0] = (ub_rel[..., 0] / 24.0).clamp(-1.5, 1.5)
        b_tok[..., 1] = (ub_rel[..., 1] / 24.0).clamp(-1.5, 1.5)
        b_tok[..., 2] = (ub_dist / 24.0).clamp(0.0, 1.5)
        b_tok[..., 3] = tok_hp_r[:, None, :].expand(-1, U_MAX, -1)
        b_tok[..., 4] = tok_uatk[:, None, :].expand(-1, U_MAX, -1)
        # Semantic building kind code in channel 5 (zero ONNX shape change!):
        # Slot 0 = CC (+1.0), Civil = 0.0, TrapStakes = -1.0, Friendly Ballista = +0.5, Ground Pickup = -0.5
        b_kind_k = self.b_kind[:, :K_BLDG]
        b_hp_k = self.b_hp[:, :K_BLDG]
        b_kind_code = torch.where(
            b_kind_k == BLDG_KIND_TRAP_STAKES,
            torch.full_like(b_hp_k, -1.0),
            torch.where(
                b_kind_k == BLDG_KIND_BALLISTA,
                torch.full_like(b_hp_k, 0.5),
                torch.where(b_kind_k == BLDG_KIND_PICKUP, torch.full_like(b_hp_k, -0.5), torch.zeros_like(b_hp_k)),
            ),
        )
        b_kind_code[:, 0] = 1.0
        b_tok[..., 5] = b_kind_code[:, None, :].expand(-1, U_MAX, -1)
        self._last_b_min_ed = tok_min_ed.clone()
        b_tok[..., 6] = (tok_min_ed[:, None, :] / 20.0).clamp(0.0, 1.5).expand(-1, U_MAX, -1)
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
        # Advance delayed quiet-start leaker timers (S4/S5/S9 perimeter setup phase -> sudden multi-flank creeps!)
        # Micro v4_4: On S4/S9, bias 40% of newly arriving delayed roamers toward the currently blindest
        # (most unwatched) alive civil sector so static parking on 5/7 sectors is genuinely punished!
        has_delay = self.e_delay_steps > 0
        if has_delay.any():
            self.e_delay_steps = torch.where(has_delay, self.e_delay_steps - 1, self.e_delay_steps)
            just_woke_delay = has_delay & (self.e_delay_steps == 0) & self.e_alive
            bias_cand = just_woke_delay & (~self.e_is_outer_sea) & ((self.scenario_id == 4) | (self.scenario_id == 9)).unsqueeze(-1)
            if bias_cand.any():
                b_civ_unw = self.b_alive[:, 1:K_BLDG] & (self.b_kind[:, 1:K_BLDG] == BLDG_KIND_CIVIL)
                unw_scores = torch.where(b_civ_unw, self.b_unwatched_steps[:, 1:K_BLDG], torch.full_like(self.b_unwatched_steps[:, 1:K_BLDG], -1.0))
                blind_sec = unw_scores.argmax(dim=-1) + 1  # [B] in 1..7
                cc_t_bl = torch.tensor(CC_POS, device=self.device)
                blind_vec = self.b_pos[torch.arange(B, device=self.device), blind_sec] - cc_t_bl
                blind_ang = torch.atan2(blind_vec[:, 1], blind_vec[:, 0])  # [B]
                do_bias = bias_cand & (self._rand((B, E_MAX)) < 0.45)
                if do_bias.any():
                    ba_jit = blind_ang[:, None] + (self._rand((B, E_MAX)) - 0.5) * 0.50
                    br_jit = 21.5 + self._rand((B, E_MAX)) * 4.5
                    bx_new = (CC_POS[0] + torch.cos(ba_jit) * br_jit).clamp(2.0, ARENA_SIZE - 2.0)
                    by_new = (CC_POS[1] + torch.sin(ba_jit) * br_jit).clamp(2.0, ARENA_SIZE - 2.0)
                    new_ep = torch.stack([bx_new, by_new], dim=-1)
                    self.e_pos = torch.where(do_bias.unsqueeze(-1), self._push_out_of_obstacles(new_ep, pad=0.80), self.e_pos)
            self.e_awake = self.e_awake | just_woke_delay
        # Progressive colony expansion on S9 (`b_spawn_step == step_idx`): when a scheduled outer Tent site is clear
        # of zombies (>= 8.5c), spawn it and advance that sector's perimeter envelope anchor outward!
        due_b = (self.b_spawn_step > 0) & (self.b_spawn_step == self.step_idx[:, None]) & (~self.b_alive)
        if due_b.any():
            db_i, ds_i = torch.nonzero(due_b, as_tuple=True)
            cc_xy_s = torch.tensor(CC_POS, device=self.device)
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
                # If further from CC than the closest civil perimeter anchor in 1..7, swap outward so 1..7 stays the hull!
                v_new = site_xy - cc_xy_s
                r_new = float(torch.norm(v_new).item())
                best_m = -1
                best_dot = -1e9
                for m_s in range(1, K_BLDG):
                    if bool(self.b_alive[bi_g, m_s]) and int(self.b_kind[bi_g, m_s].item()) == BLDG_KIND_CIVIL:
                        v_m = self.b_pos[bi_g, m_s] - cc_xy_s
                        dot_m = float((v_new * v_m).sum().item()) / max(1e-4, r_new * float(torch.norm(v_m).item()))
                        if dot_m > best_dot:
                            best_dot = dot_m
                            best_m = m_s
                if best_m >= 1 and r_new > float(torch.norm(self.b_pos[bi_g, best_m] - cc_xy_s).item()) + 0.5:
                    old_pos = self.b_pos[bi_g, best_m].clone()
                    old_hp = float(self.b_hp[bi_g, best_m].item())
                    old_mhp = float(self.b_max_hp[bi_g, best_m].item())
                    old_ua = float(self.b_under_atk[bi_g, best_m].item())
                    self.b_pos[bi_g, best_m] = site_xy
                    self.b_hp[bi_g, best_m] = self.b_hp[bi_g, sj_g]
                    self.b_max_hp[bi_g, best_m] = self.b_max_hp[bi_g, sj_g]
                    self.b_under_atk[bi_g, best_m] = 0.0
                    self.b_pos[bi_g, sj_g] = old_pos
                    self.b_hp[bi_g, sj_g] = old_hp
                    self.b_max_hp[bi_g, sj_g] = old_mhp
                    self.b_under_atk[bi_g, sj_g] = old_ua

        # Exact Vanilla `ZXSystemGameLevel`: every 60 IA ticks (`2.0s = 8 * 0.25s`), `LayerActivity[gx, gy] >>= 1`!
        decay_due = (self.step_idx % NOISE_DECAY_STEPS) == 0
        if decay_due.any():
            self.layer_activity[decay_due] = torch.bitwise_right_shift(self.layer_activity[decay_due], 1)
        self.b_under_atk.mul_(0.50)

        unit_rew = torch.zeros((B, U_MAX), dtype=torch.float32, device=self.device)
        team_rew = torch.zeros(B, dtype=torch.float32, device=self.device)
        if self.randomize_dt:
            dt_step = 0.20 + self._rand((B,)) * 0.10  # [B] in [0.20s, 0.30s], symmetric mean = 0.25s = DT!
            u_pad_eff = float(0.35 + self._rand((1,)).item() * 0.10)
        else:
            dt_step = torch.full((B,), DT, dtype=torch.float32, device=self.device)
            u_pad_eff = 0.35
        dt_u = dt_step[:, None]      # [B, 1]
        dt_e = dt_step[:, None]      # [B, 1]
        dt_b = dt_step[:, None]      # [B, 1]

        u_speed = self.f_specs[self.u_type, 2] * self.map_speed_mul[:, None]  # Exact AL Unit.RunSpeed * 0.80
        u_range = self.f_specs[self.u_type, 3]
        u_dmg = self.f_specs[self.u_type, 4]
        u_wind_req = self.f_specs[self.u_type, 5]
        u_cd_req = self.f_specs[self.u_type, 6]
        u_shot_noise = self.f_specs[self.u_type, 7]
        u_splash = self.f_specs[self.u_type, 8]
        u_armor = self.f_specs[self.u_type, 1]
        u_vfac = self.f_specs[self.u_type, 10]
        u_regen_fac = self.f_specs[self.u_type, 11]

        # 1. Target Priority Switches (Actions 10 & 11 — instant, do NOT cancel windup!)
        # Cooldown `u_prio_cd` (16 steps = 4.0s) mirrors `live_neural_micro.py` legal-action masking 1:1
        # (never applies negative reward penalty so Sniper `SetStrongest` logit is never globally suppressed!).
        self.u_prio_cd = (self.u_prio_cd - 1).clamp(min=0)
        sw_strong = (actions == ACT_SET_STRONGEST) & self.u_alive
        sw_near = (actions == ACT_SET_NEAREST) & self.u_alive
        real_prio_sw = (sw_strong & (self.u_prio == 0)) | (sw_near & (self.u_prio == 1))
        self.u_prio_cd = torch.where(real_prio_sw, torch.full_like(self.u_prio_cd, 16), self.u_prio_cd)
        self.u_prio = torch.where(sw_strong, torch.ones_like(self.u_prio), self.u_prio)
        self.u_prio = torch.where(sw_near, torch.zeros_like(self.u_prio), self.u_prio)

        # 2. Movement vs Combat Windup Resolution (Base + Enemy Pointer + Building Guard Pointer!)
        e_present_step = self.e_alive & (self.e_delay_steps == 0)
        ue_delta = self.e_pos[:, None, :, :] - self.u_pos[:, :, None, :]
        ue_dist = torch.norm(ue_delta, dim=-1)
        in_range = (ue_dist <= u_range.unsqueeze(-1)) & e_present_step[:, None, :]
        awake_in_range = in_range & self.e_awake[:, None, :] & (self.e_type[:, None, :] != 7)

        b_idx_u = torch.arange(B, device=self.device)[:, None].expand(-1, U_MAX)

        # Pointer action decoding
        is_ptr_e = (actions >= ACT_ENGAGE_ENEMY_0) & (actions < ACT_GUARD_BLDG_0) & self.u_alive
        is_ptr_b = (actions >= ACT_GUARD_BLDG_0) & (actions < NUM_MICRO_ACTIONS) & self.u_alive
        self.ep_ptr_enemy_acts += is_ptr_e.float().sum(dim=-1)
        self.ep_ptr_bldg_acts += is_ptr_b.float().sum(dim=-1)

        ptr_e_slot = (actions - ACT_ENGAGE_ENEMY_0).clamp(0, K_ENEMY - 1)
        ptr_e_idx = torch.gather(self._last_top_ei, 2, ptr_e_slot.unsqueeze(-1)).squeeze(-1)  # [B, U]
        ptr_e_valid = is_ptr_e & torch.gather(self._last_e_mask, 2, ptr_e_slot.unsqueeze(-1)).squeeze(-1) & self.e_alive[b_idx_u, ptr_e_idx]
        if self.exact_atomic_cmds and hasattr(self, "_last_e_wat"):
            # Authentic TAB fog physics: FocusEnemy (`targetEntityId`) can ONLY lock currently watched (`is_watched==1`) enemies!
            ptr_e_valid = ptr_e_valid & self._last_e_wat[b_idx_u, ptr_e_idx]
        ptr_e_dist = torch.gather(ue_dist, 2, ptr_e_idx.unsqueeze(-1)).squeeze(-1)
        ptr_e_in_range = ptr_e_valid & (ptr_e_dist <= u_range)
        # In v5 `exact_atomic_cmds` mode: `ACT_ENGAGE_ENEMY_0..15` is 1:1 TAB entity-locked `TargetEntityId` focus-fire:
        # unit walks directly toward `ptr_e_idx` IGNORING decoy blockers until `ptr_e_idx` enters `u_range`, then fires
        # exclusively at `ptr_e_idx`! Legacy v4 mode models ground Attack-Move stopping on any awake blocker <= 0.85*range.
        awake_blocker = (ue_dist <= (u_range * 0.85).unsqueeze(-1)) & self.e_alive[:, None, :] & self.e_awake[:, None, :] & (self.e_type[:, None, :] != 7)
        if self.exact_atomic_cmds:
            want_ptr_e_move = ptr_e_valid & (~ptr_e_in_range)
        else:
            want_ptr_e_move = ptr_e_valid & (~ptr_e_in_range) & (~awake_blocker.any(dim=-1))

        # Building / Pickup guard pointer (1:1 parity with `live_neural_micro.py`):
        # - Slot 0 (CC): stand on the unit's own side of the 5x5 CC exterior (r=4.2) so units never stack;
        # - TrapStakes / Ballista kill-zone: stand -1.8 cells INWARD toward CC so enemies cross the kill-zone;
        # - Ground Pickup (-0.5): sprint straight onto crate (`offset = 0.0`, silent move, ignores awake_blocker!);
        # - Civil outer buildings: stand +4.5 cells OUTWARD to screen leakers before they bite!
        ptr_b_slot = (actions - ACT_GUARD_BLDG_0).clamp(0, K_BLDG - 1)
        ptr_b_valid = is_ptr_b & self.b_alive[b_idx_u, ptr_b_slot]
        b_sel_pos = self.b_pos[b_idx_u, ptr_b_slot]  # [B, U, 2]
        b_sel_kind = self.b_kind[b_idx_u, ptr_b_slot]  # [B, U]
        cc_t = torch.tensor(CC_POS, device=self.device)[None, None, :]
        b_out_vec = b_sel_pos - cc_t
        b_out_n = torch.norm(b_out_vec, dim=-1, keepdim=True).clamp(min=1e-4)
        u_cc_vec = self.u_pos - cc_t
        u_cc_n = torch.norm(u_cc_vec, dim=-1, keepdim=True).clamp(min=1e-4)
        cc_ring_pt = cc_t + (u_cc_vec / u_cc_n) * 4.2
        is_killzone_b = (b_sel_kind == BLDG_KIND_TRAP_STAKES) | (b_sel_kind == BLDG_KIND_BALLISTA)
        is_pickup_b = b_sel_kind == BLDG_KIND_PICKUP
        b_sel_ua = self.b_under_atk[b_idx_u, ptr_b_slot]
        b_sel_ed = self._last_b_min_ed[b_idx_u, ptr_b_slot]
        civ_off_b = torch.where(
            b_sel_ua >= 0.25,
            torch.full_like(b_sel_ed, 0.5),
            torch.where(b_sel_ed <= 10.5, (b_sel_ed - 6.0).clamp(0.8, 4.5), torch.full_like(b_sel_ed, 4.5)),
        ).unsqueeze(-1)
        b_offset = torch.where(
            is_pickup_b.unsqueeze(-1),
            torch.zeros_like(b_out_n),
            torch.where(is_killzone_b.unsqueeze(-1), torch.full_like(b_out_n, -1.8), civ_off_b),
        )
        guard_pt = torch.where((ptr_b_slot == 0).unsqueeze(-1), cc_ring_pt, b_sel_pos + (b_out_vec / b_out_n) * b_offset)
        guard_pt = guard_pt.clamp(2.0, ARENA_SIZE - 2.0)
        guard_delta = guard_pt - self.u_pos
        guard_dist = torch.norm(guard_delta, dim=-1)
        # In v5 `exact_atomic_cmds`: `ACT_GUARD_BLDG_0..7` is pure `move_units(guard_pt)` (ignores decoy blockers, stops at <=2.0c).
        if self.exact_atomic_cmds:
            want_ptr_b_move = ptr_b_valid & torch.where(is_pickup_b, guard_dist > 0.8, guard_dist > 2.0)
        else:
            want_ptr_b_move = ptr_b_valid & torch.where(is_pickup_b, guard_dist > 0.8, (guard_dist > 2.5) & (~awake_blocker.any(dim=-1)))

        cust_st = self._u_goal_custom.unsqueeze(-1)
        eff_u_gt_st = torch.where(cust_st, self.u_goal_type, self.goal_type[:, None].expand(-1, U_MAX))
        eff_u_gp_st = torch.where(cust_st.unsqueeze(-1), self.u_goal_pos, self.goal_pos[:, None, :].expand(-1, U_MAX, -1))

        is_dir_move = (actions >= ACT_MOVE_0) & (actions < ACT_MOVE_0 + 8)
        vis_awake_mobile = self._last_e_vis & self.e_alive & self._last_obs_e_awake & (self.e_type != 7)
        has_awake_enemy = vis_awake_mobile.any(dim=-1, keepdim=True)
        goal_delta = eff_u_gp_st - self.u_pos
        goal_dist = torch.norm(goal_delta, dim=-1)
        if self.exact_atomic_cmds:
            want_atk_enemy = (actions == ACT_ATTACK_NEAREST) & (~in_range.any(dim=-1)) & has_awake_enemy
            want_atk_push = (actions == ACT_ATTACK_NEAREST) & (~in_range.any(dim=-1)) & (~has_awake_enemy) & (eff_u_gt_st == GOAL_CLEAR_PUSH) & (goal_dist > 2.5)
            want_atk_move = want_atk_enemy | want_atk_push
            # Only penalize truly idle calm `AttackMove` (no enemy in range AND not moving!) — NEVER penalize shooting in range!
            deg_atk_move = (actions == ACT_ATTACK_NEAREST) & (~want_atk_move) & (~in_range.any(dim=-1)) & self.u_alive
            unit_rew -= torch.where(deg_atk_move, torch.full_like(unit_rew, 0.004), torch.zeros_like(unit_rew))
            want_goal_move = (actions == ACT_MOVE_GOAL) & (goal_dist > 2.5)
        else:
            want_atk_enemy = (actions == ACT_ATTACK_NEAREST) & (~in_range.any(dim=-1)) & has_awake_enemy
            want_atk_push = torch.zeros_like(want_atk_enemy)
            want_atk_move = want_atk_enemy
            want_goal_move = (actions == ACT_MOVE_GOAL) & ((goal_dist > 3.5) | (~in_range.any(dim=-1)))

        moving = (is_dir_move | want_atk_move | want_goal_move | want_ptr_e_move | want_ptr_b_move) & self.u_alive

        # Track real windup cancellation
        canceled_windup = moving & (self.u_windup > 0.15)
        self.ep_windup_cancels += canceled_windup.float().sum(dim=-1)
        self.u_windup = torch.where(moving, torch.zeros_like(self.u_windup), self.u_windup)

        # Compute movement displacement vectors (strictly fog-honest: march toward `_last_obs_e_pos`, never live gray-fog pos!)
        move_vec = torch.zeros((B, U_MAX, 2), dtype=torch.float32, device=self.device)
        dir_idx = (actions - ACT_MOVE_0).clamp(0, 7)
        move_vec = torch.where(is_dir_move.unsqueeze(-1), self.dir8[dir_idx], move_vec)

        obs_ue_d_step = torch.norm(self._last_obs_e_pos[:, None, :, :] - self.u_pos[:, :, None, :], dim=-1)
        e_cand_d = torch.where(vis_awake_mobile[:, None, :], obs_ue_d_step, torch.full_like(obs_ue_d_step, 1e4))
        near_e_idx = e_cand_d.argmin(dim=-1)
        near_e_vec = self._last_obs_e_pos[b_idx_u, near_e_idx] - self.u_pos
        near_e_norm = torch.norm(near_e_vec, dim=-1, keepdim=True).clamp(min=1e-4)
        move_vec = torch.where(want_atk_enemy.unsqueeze(-1), near_e_vec / near_e_norm, move_vec)

        goal_norm = goal_dist.unsqueeze(-1).clamp(min=1e-4)
        move_vec = torch.where((want_goal_move | want_atk_push).unsqueeze(-1), goal_delta / goal_norm, move_vec)

        ptr_e_vec = self._last_obs_e_pos[b_idx_u, ptr_e_idx] - self.u_pos
        ptr_e_norm = torch.norm(ptr_e_vec, dim=-1, keepdim=True).clamp(min=1e-4)
        move_vec = torch.where(want_ptr_e_move.unsqueeze(-1), ptr_e_vec / ptr_e_norm, move_vec)

        guard_norm = guard_dist.unsqueeze(-1).clamp(min=1e-4)
        move_vec = torch.where(want_ptr_b_move.unsqueeze(-1), guard_delta / guard_norm, move_vec)

        u_pos_prev = self.u_pos.clone()
        self.u_pos = torch.where(
            moving.unsqueeze(-1),
            self._push_out_of_obstacles(self.u_pos + move_vec * (u_speed * dt_u).unsqueeze(-1), pad=u_pad_eff, include_buildings=True),
            self.u_pos,
        )

        # Micro v4_4 telemetry & anti-obstacle-grinding:
        # 1) Measure outward-into-black-fog kiting (moving via dir8 toward unexplored cell while awake enemy <= 6.5c)
        # 2) Detect rock/border grinding (< 0.12c displacement while trying to move out of combat for >= 4 consecutive steps)
        u_disp = torch.norm(self.u_pos - u_pos_prev, dim=-1)
        is_grinding = moving & (~in_range.any(dim=-1)) & (u_disp < 0.12)
        self.u_stuck_steps = torch.where(is_grinding, self.u_stuck_steps + 1, torch.zeros_like(self.u_stuck_steps))
        stuck_pen = is_grinding & (self.u_stuck_steps >= 4)
        self.ep_stuck_steps += stuck_pen.float().sum(dim=-1)
        unit_rew -= torch.where(stuck_pen, torch.full_like(unit_rew, 0.015), torch.zeros_like(unit_rew))

        if (is_dir_move & self.u_alive).any():
            # Probe 11.5 cells ahead (strictly beyond Ranger WatchRange=8) so we detect kiting into BOTH
            # unexplored black fog AND unwatched gray fog outside the colony perimeter!
            probe_pt = (u_pos_prev + move_vec * 11.5).clamp(1.0, ARENA_SIZE - 1.0)
            px_g = (probe_pt[..., 0].long() >> 2).clamp(0, NOISE_GRID_N - 1)
            py_g = (probe_pt[..., 1].long() >> 2).clamp(0, NOISE_GRID_N - 1)
            p_exp = self.explored_grid.gather(1, py_g * NOISE_GRID_N + px_g)
            u_vis_p = (self.f_specs[self.u_type, 9] * self.map_vis_mul[:, None] + 0.5).unsqueeze(-1)
            b_vis_p = torch.where(
                self.b_kind == BLDG_KIND_CIVIL,
                torch.full_like(self.b_hp, 4.0),
                torch.where(self.b_kind == BLDG_KIND_BALLISTA, torch.full_like(self.b_hp, 12.0), torch.zeros_like(self.b_hp)),
            )
            b_vis_p[:, 0] = 16.0
            b_vis_p = (b_vis_p * self.map_vis_mul[:, None] + 0.5).unsqueeze(-1)
            p_wat = (
                ((torch.cdist(u_pos_prev, probe_pt) <= u_vis_p) & self.u_alive.unsqueeze(-1)).any(dim=1)
                | ((torch.cdist(self.b_pos, probe_pt) <= b_vis_p) & self.b_alive.unsqueeze(-1) & (b_vis_p > 0.6)).any(dim=1)
            )
            aw_d_pre = torch.where(
                (e_present_step & self.e_awake & (self.e_type != 7))[:, None, :],
                ue_dist,
                torch.full_like(ue_dist, 999.0),
            ).min(dim=-1).values
            in_cc_vec = torch.tensor(CC_POS, device=self.device)[None, None, :] - u_pos_prev
            d_cc_prev = torch.norm(in_cc_vec, dim=-1).clamp(min=1e-4)
            in_cc_dot = (move_vec * (in_cc_vec / d_cc_prev.unsqueeze(-1))).sum(dim=-1)
            wounded_or_pressured = (aw_d_pre <= 6.5) | (self.u_hp < 0.72 * self.u_max_hp)
            kiting_into_fog = is_dir_move & self.u_alive & wounded_or_pressured & (
                (~p_exp) | ((~p_wat) & (d_cc_prev >= 10.5) & (in_cc_dot < -0.15))
            )
            self.ep_outward_kite_steps += kiting_into_fog.float().sum(dim=-1)
            unit_rew -= torch.where(kiting_into_fog, torch.full_like(unit_rew, 0.045), torch.zeros_like(unit_rew))

        # Micro v6 Safe-Distance Non-Targeted Retreat Suppression:
        # With explicit `ch12 (is_targeting_me)` & `ch13 (is_targeting_bldg)` features, a unit that is NOT targeted by
        # any close threat (e.g. zombie is biting a TentHouse or chasing another ally) must stand ground & burn down
        # active targets in range instead of kiting away unnecessarily!
        b_vuln_pre = self.b_alive & (self.b_kind != BLDG_KIND_TRAP_STAKES) & (self.b_kind != BLDG_KIND_PICKUP)
        be_d_pre = torch.norm(self.e_pos[:, None, :, :] - self.b_pos[:, :, None, :], dim=-1)
        e_min_b_pre = torch.where(b_vuln_pre[:, :, None], be_d_pre, torch.full_like(be_d_pre, 999.0)).min(dim=1).values
        u_d_pre_e = torch.where(self.u_alive[:, :, None], ue_dist, torch.full_like(ue_dist, 999.0))
        near_u_d_pre, near_u_i_pre = u_d_pre_e.min(dim=1)
        e_pick_u_pre = near_u_d_pre <= (e_min_b_pre + 2.5)
        u_ar_pre = torch.arange(U_MAX, device=self.device)[None, :, None]
        e_targeting_me_pre = (
            e_present_step[:, None, :]
            & self.e_awake[:, None, :]
            & (self.e_type[:, None, :] != 7)
            & (
                (e_pick_u_pre[:, None, :] & (near_u_i_pre[:, None, :] == u_ar_pre))
                | (self.e_type[:, None, :] == 3)
                | (self.e_type[:, None, :] == 5)
                | (self.e_type[:, None, :] == 6)
            )
        )
        min_tgt_me_d = torch.where(e_targeting_me_pre, ue_dist, torch.full_like(ue_dist, 999.0)).min(dim=-1).values
        e_is_biter = e_present_step & self.e_awake & (self.e_type != 7) & ((e_min_b_pre <= 3.5) | (~e_pick_u_pre))
        if e_is_biter.any():
            biter_d_prev = torch.where(e_is_biter[:, None, :], ue_dist, torch.full_like(ue_dist, 999.0)).min(dim=-1).values
            ue_dist_post = torch.norm(self.e_pos[:, None, :, :] - self.u_pos[:, :, None, :], dim=-1)
            biter_d_post = torch.where(e_is_biter[:, None, :], ue_dist_post, torch.full_like(ue_dist_post, 999.0)).min(dim=-1).values
            abandon_biter = (
                is_dir_move
                & self.u_alive
                & (self.u_hp >= 0.35 * self.u_max_hp)
                & (biter_d_prev <= u_range)
                & (biter_d_post > biter_d_prev + 0.15)
                & (min_tgt_me_d > 3.2)
                & ((biter_d_post > u_range) | (self.u_cd <= 0.15))
            )
            # Micro v6_1: Also discourage holstered `MoveToDir` walking CLOSER into melee of an enemy ALREADY well
            # inside weapon range (`<= u_range - 0.8`) while weapon is ready (fixes walking holstered into biters!).
            walk_into_melee = (
                self.exact_atomic_cmds
                & is_dir_move
                & self.u_alive
                & (biter_d_prev <= (u_range - 0.8))
                & (biter_d_post < biter_d_prev - 0.15)
                & (self.u_cd <= 0.15)
            )
            unit_rew -= torch.where(abandon_biter | walk_into_melee, torch.full_like(unit_rew, 0.055), torch.zeros_like(unit_rew))

        # 2b. Ground Pickup Collection: any alive unit stepping within <= 1.5 cells collects the crate!
        pk_slots = self.b_alive & (self.b_kind == BLDG_KIND_PICKUP)
        if pk_slots.any():
            ub_pk_d = torch.norm(self.b_pos[:, None, :, :] - self.u_pos[:, :, None, :], dim=-1)  # [B, U, B_MAX]
            min_u_pk_d = torch.where(self.u_alive[:, :, None], ub_pk_d, torch.full_like(ub_pk_d, 999.0)).min(dim=1).values
            collected_pk = pk_slots & (min_u_pk_d <= 1.5)
            if collected_pk.any():
                self.b_alive = self.b_alive & (~collected_pk)
                n_col_pk = collected_pk.float().sum(dim=-1)
                n_safe_pk = (collected_pk & self.b_pickup_safe).float().sum(dim=-1)
                self.ep_pickups_collected += n_col_pk
                # Grant +2.5 pickup reward ONLY for safe crates (prevents suicide-farming Mutant/DoomVillage trap crates!)
                team_rew += 2.5 * n_safe_pk

        # Recompute distances after friendly movement
        ue_delta = self.e_pos[:, None, :, :] - self.u_pos[:, :, None, :]
        ue_dist = torch.norm(ue_delta, dim=-1)
        in_range = (ue_dist <= u_range.unsqueeze(-1)) & e_present_step[:, None, :]

        # 3. Friendly Firing (Respecting Exact Windup, Cooldown, Target Priority & Explicit Enemy Pointer!)
        self.u_cd = (self.u_cd - dt_u).clamp(min=0.0)
        # Allow a unit holding inner CC (`ACT_GUARD_BLDG_0`) to shoot ONLY awake threats in legacy v4 mode;
        # in v5 `exact_atomic_cmds`, stationary units follow authentic TAB `Stop` / `FocusEnemy` physics!
        hold_cc_silent = (not self.exact_atomic_cmds) & ptr_b_valid & (ptr_b_slot == 0) & (~awake_in_range.any(dim=-1))
        can_aim = self.u_alive & (~moving) & (~hold_cc_silent) & (self.u_cd <= 0.0) & in_range.any(dim=-1)
        self.u_windup = torch.where(can_aim, self.u_windup + dt_u, torch.where(moving, torch.zeros_like(self.u_windup), self.u_windup * 0.5))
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
        if self.exact_atomic_cmds:
            max_rank_in_r = torch.where(in_range, e_rank, torch.full_like(e_rank, -1.0)).max(dim=-1).values
            picked_rank = torch.gather(e_rank, 2, tgt_e.unsqueeze(-1)).squeeze(-1)
            self.ep_sniper_strongest_shots += (sniper_fire & (picked_rank >= max_rank_in_r - 0.1)).float().sum(dim=-1)
        else:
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
        base_e_armor = self.e_specs[self.e_type, 10]
        e_armor = torch.where(self.e_armor_override >= 0.0, self.e_armor_override, base_e_armor)
        e_dmg_eff = e_dmg_taken * (1.0 - e_armor)

        # 3b. Friendly Defensive Kill-Zones: Exact Vanilla `TrapStakes` (armor-mitigated dmg + slow) & `Ballista` (150 dmg @ 2.0s)!
        self.b_turret_cd = (self.b_turret_cd - dt_b).clamp(min=0.0)
        be_dist_cur = torch.norm(self.e_pos[:, None, :, :] - self.b_pos[:, :, None, :], dim=-1)  # [B, B_MAX, E]
        e_on_trap = torch.zeros((B, E_MAX), dtype=torch.bool, device=self.device)
        trap_slots = self.b_alive & (self.b_kind == BLDG_KIND_TRAP_STAKES)
        if trap_slots.any():
            in_trap = trap_slots[:, :, None] & e_present_step[:, None, :] & (be_dist_cur <= 2.6)
            e_on_trap = in_trap.any(dim=1)
            trap_dmg = in_trap.float().sum(dim=1) * (5.0 * dt_e) * (1.0 - e_armor)
            e_dmg_eff = e_dmg_eff + trap_dmg
            trap_wear = in_trap.float().sum(dim=-1) * (1.0 * dt_b)
            self.b_hp = torch.where(trap_slots, (self.b_hp - trap_wear).clamp(min=0.0), self.b_hp)
            self.b_alive = torch.where(trap_slots, self.b_hp > 0.0, self.b_alive)
            team_rew += (in_trap.float().sum(dim=(1, 2)) * 0.008).clamp(max=0.30)

        bal_slots = self.b_alive & (self.b_kind == BLDG_KIND_BALLISTA) & (self.b_turret_cd <= 0.0)
        if bal_slots.any():
            # Real vanilla Ballista fires at ANY present enemy (sleeping or awake, excl. DoomVillage) within ActionRange <= 9.0
            bal_in_rng = bal_slots[:, :, None] & e_present_step[:, None, :] & (self.e_type[:, None, :] != 7) & (be_dist_cur <= 9.0)
            bal_fire = bal_in_rng.any(dim=-1)  # [B, B_MAX]
            if bal_fire.any():
                fb_b, fb_s = torch.nonzero(bal_fire, as_tuple=True)
                d_row = torch.where(bal_in_rng[fb_b, fb_s], be_dist_cur[fb_b, fb_s], torch.full_like(be_dist_cur[fb_b, fb_s], 1e4))
                # Primary target: closest enemy in range <= 9.0
                e0 = d_row.argmin(dim=-1)
                b_xy = self.b_pos[fb_b, fb_s]          # [K, 2]
                p0 = self.e_pos[fb_b, e0]              # [K, 2]
                e_dmg_taken.index_put_((fb_b, e0), torch.full((fb_b.numel(),), 150.0, dtype=torch.float32, device=self.device), accumulate=True)
                dmg_p0 = 150.0 * (1.0 - e_armor[fb_b, e0])
                e_dmg_eff.index_put_((fb_b, e0), dmg_p0, accumulate=True)
                # Tight impact/collinear bolt splash: hit up to 1 secondary tightly clumped/collinear enemy (perp <= 0.6c, proj [-0.4, 2.2])
                ray = p0 - b_xy
                ray_len = torch.norm(ray, dim=-1, keepdim=True).clamp(min=1e-4)
                ray_hat = ray / ray_len                # [K, 2]
                rel_all = self.e_pos[fb_b] - p0.unsqueeze(1)  # [K, E, 2]
                proj = (rel_all * ray_hat.unsqueeze(1)).sum(dim=-1)  # [K, E] along bolt past p0
                perp = torch.abs(rel_all[..., 0] * ray_hat[:, 1:2] - rel_all[..., 1] * ray_hat[:, 0:1])
                not_p0 = torch.arange(E_MAX, device=self.device).unsqueeze(0) != e0.unsqueeze(1)
                pierce_ok = (
                    self.e_alive[fb_b] & not_p0
                    & (self.e_type[fb_b] != 7)
                    & (be_dist_cur[fb_b, fb_s] <= 9.5)
                    & (proj >= -0.4) & (proj <= 2.2) & (perp <= 0.6)
                )
                if pierce_ok.any():
                    p_score = torch.where(pierce_ok, proj.abs() + perp, torch.full_like(proj, 1e4))
                    e1 = p_score.argmin(dim=-1)
                    has_p1 = pierce_ok.any(dim=-1)
                    vb1 = fb_b[has_p1]
                    ve1 = e1[has_p1]
                    e_dmg_taken.index_put_((vb1, ve1), torch.full((vb1.numel(),), 150.0, dtype=torch.float32, device=self.device), accumulate=True)
                    dmg_p1 = 150.0 * (1.0 - e_armor[vb1, ve1])
                    e_dmg_eff.index_put_((vb1, ve1), dmg_p1, accumulate=True)
                self.b_turret_cd[fb_b, fb_s] = 2.0
                bx_g = (self.b_pos[fb_b, fb_s, 0].long() >> 2).clamp(0, NOISE_GRID_N - 1)
                by_g = (self.b_pos[fb_b, fb_s, 1].long() >> 2).clamp(0, NOISE_GRID_N - 1)
                self.layer_activity.index_put_((fb_b, by_g * NOISE_GRID_N + bx_g), torch.full_like(bx_g, 5, dtype=torch.int32), accumulate=True)
                team_rew.index_put_((fb_b,), torch.full((fb_b.numel(),), 0.06, dtype=torch.float32, device=self.device), accumulate=True)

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
        # Micro v6 Anti-Clump Surplus-Blob Detection: when >=3 defenders stack within 6.5c on a light skirmish
        # (`<=5` local awake zombies) while >=1 civil sector sits completely unguarded (unwatched >=12 steps or
        # enemy approaching <=14c), suppress redundant individual shot-farm rewards so surplus units peel off!
        _surplus_blob_u = torch.zeros_like(firing)
        _has_unguarded_flank_u = torch.zeros_like(firing)
        _unguarded_thr_sec = torch.zeros((B, K_BLDG - 1), dtype=torch.bool, device=self.device)
        if self.exact_atomic_cmds:
            _is_early_perim = ((self.scenario_id == 0) | (self.scenario_id == 4) | (self.scenario_id == 5) | (self.scenario_id == 8) | (self.scenario_id == 9))[:, None]
            _u_al_cnt_f = self.u_alive.float().sum(dim=-1, keepdim=True)
            _b_hit_f = (self.b_alive & (self.b_kind != BLDG_KIND_TRAP_STAKES) & (self.b_kind != BLDG_KIND_PICKUP) & (self.b_under_atk > 0.25)).any(dim=-1, keepdim=True)
            _calm_early_sol = _is_early_perim & (~wave_m.unsqueeze(-1)) & (self.u_type == 1) & (_u_al_cnt_f <= 6.0) & (~_b_hit_f)
            _uu_d_f = torch.norm(self.u_pos[:, :, None, :] - self.u_pos[:, None, :, :], dim=-1)
            _allies_near_me = (((_uu_d_f <= 6.5) & self.u_alive[:, None, :]).float().sum(dim=-1) - 1.0).clamp(min=0.0)
            _local_aw_e = ((ue_dist <= 9.5) & e_present_step[:, None, :] & self.e_awake[:, None, :] & (self.e_type[:, None, :] != 7)).float().sum(dim=-1)
            _b_civ_f = self.b_alive[:, 1:K_BLDG] & (self.b_kind[:, 1:K_BLDG] == BLDG_KIND_CIVIL)
            _ub_d_f = torch.norm(self.b_pos[:, None, 1:K_BLDG, :] - self.u_pos[:, :, None, :], dim=-1)
            _sec_g_f = ((_ub_d_f <= 8.5) & self.u_alive.unsqueeze(-1)).any(dim=1)  # [B, 7]
            _be_mob_f = torch.where((e_present_step & (self.e_type != 7))[:, None, :], be_d_pre[:, 1:K_BLDG, :], torch.full_like(be_d_pre[:, 1:K_BLDG, :], 999.0)).min(dim=-1).values
            _unguarded_thr_sec = _b_civ_f & (~_sec_g_f) & ((_be_mob_f <= 14.0) | (self.b_under_atk[:, 1:K_BLDG] > 0.20))
            _unguarded_any_sec = _b_civ_f & (~_sec_g_f) & ((self.b_unwatched_steps[:, 1:K_BLDG] >= 12.0) | _unguarded_thr_sec)
            _has_unguarded_flank_u = _unguarded_any_sec.any(dim=-1, keepdim=True).expand(-1, U_MAX)
            _surplus_blob_u = (
                _is_early_perim
                & (~wave_m.unsqueeze(-1))
                & (eff_u_gt_st == GOAL_PATROL_DEFEND)
                & self.u_alive
                & (_allies_near_me >= 2.0)
                & (_local_aw_e <= 5.0)
                & _has_unguarded_flank_u
            )
            shot_bonus = torch.where(_calm_early_sol | _surplus_blob_u, torch.zeros_like(u_dmg), 0.05 + 0.025 * tgt_rank)
            unit_rew += torch.where(firing, shot_bonus, torch.zeros_like(u_dmg))
        else:
            unit_rew += torch.where(firing, 0.05 + 0.025 * tgt_rank, torch.zeros_like(u_dmg))
        if wave_m.any():
            wm_u = wave_m.unsqueeze(-1)
            unit_rew += torch.where(wm_u & firing, 0.06 + 0.12 * splash_hits, torch.zeros_like(u_dmg))
            team_rew += torch.where(wave_m, 0.004 * e_actual_dmg.sum(dim=-1), torch.zeros_like(team_rew))

        # 4. Zombie & Hazard Awakening (Exact DS WatchRange*1.1 + Vanilla 4x4 `LayerActivity` Single-Cell `max(cell*num3/d^2)`!)
        e_aggro_vis = self.e_specs[self.e_type, 4] * self.map_vis_mul[:, None]
        min_u_to_e = torch.where(self.u_alive[:, :, None], ue_dist, torch.full_like(ue_dist, 999.0)).min(dim=1).values
        be_dist = torch.norm(self.e_pos[:, None, :, :] - self.b_pos[:, :, None, :], dim=-1)
        b_vuln_wake = self.b_alive & (self.b_kind != BLDG_KIND_TRAP_STAKES) & (self.b_kind != BLDG_KIND_PICKUP)
        min_b_to_e = torch.where(b_vuln_wake[:, :, None], be_dist, torch.full_like(be_dist, 999.0)).min(dim=1).values

        # Outcome-driven clearing credit: killing inner perimeter / expanding slow-Walker clearance (`r <= 21` on S8, `_s9_pocket_pos <= 8.0` on S9, `r <= 15.8` elsewhere)
        # Micro v4_6: Gentle building-biter focus credit (prioritize threats <= 5.0c from any vulnerable structure)
        tgt_b_d = min_b_to_e[b_idx_u, tgt_e]
        has_biter_in_rng = (in_range & (min_b_to_e[:, None, :] <= 5.0) & (self.e_type[:, None, :] != 7)).any(dim=-1)
        unit_rew += torch.where(firing & (tgt_b_d <= 5.0) & (~_surplus_blob_u), torch.full_like(u_dmg, 0.08), torch.zeros_like(u_dmg))
        unit_rew -= torch.where(firing & has_biter_in_rng & (tgt_b_d > 7.5), torch.full_like(u_dmg, 0.04), torch.zeros_like(u_dmg))

        e_cc_d = torch.norm(self.e_pos - torch.tensor(CC_POS, device=self.device)[None, None, :], dim=-1)
        e_s9_pk_d_kill = torch.norm(self.e_pos - self._s9_pocket_pos[:, None, :], dim=-1)
        clr_r = torch.where((self.scenario_id == 8).unsqueeze(-1), torch.full_like(e_cc_d, 21.0), torch.full_like(e_cc_d, 15.8))
        is_s9_pocket_kill = (self.scenario_id == 9).unsqueeze(-1) & (e_s9_pk_d_kill <= 8.0)
        close_b_killed = e_killed_now & ((min_b_to_e <= 10.5) | (e_cc_d <= clr_r) | is_s9_pocket_kill)
        team_rew += 0.45 * close_b_killed.float().sum(dim=-1)

        e_present_post = self.e_alive & (self.e_delay_steps == 0)
        seen_by_e = (min_u_to_e <= e_aggro_vis) | (min_b_to_e <= (e_aggro_vis + 1.0))
        heard_by_e = torch.zeros((B, E_MAX), dtype=torch.bool, device=self.device)
        # Exact vanilla `ZXBehaviour.cs` L1325: staggered per-zombie 240-tick (8.0s) `LayerActivity` hearing poll!
        # `CInfectionNest` (`e_type == 7`) polls every 60 IA ticks (2.0s = 8 steps, cooldown 1.0s) and is a Building (no AL/DS Zombie noise mod).
        self.e_nest_cd = (self.e_nest_cd - dt_e).clamp(min=0.0)
        is_nest_e = self.e_type == 7
        poll_period_e = torch.where(is_nest_e, torch.full_like(self.e_poll_phase, 8), torch.full_like(self.e_poll_phase, NOISE_POLL_STEPS))
        can_hear_poll = e_present_post & (((~self.e_awake) & (~is_nest_e)) | (is_nest_e & (self.e_nest_pool > 0)))
        poll_due_e = (((self.step_idx[:, None] + self.e_poll_phase) % poll_period_e) == 0) & can_hear_poll
        poll_due = poll_due_e.any(dim=-1) & (self.layer_activity.max(dim=-1).values > 0)
        if poll_due.any():
            pb = torch.nonzero(poll_due, as_tuple=False).squeeze(-1)
            ep_p = self.e_pos[pb]  # [Bp, E, 2]
            la_p = self.layer_activity[pb].float()  # [Bp, 196]
            d2_ec = ((ep_p[:, :, None, :] - self.noise_cell_xy[None, None, :, :]) ** 2).sum(dim=-1).clamp(min=1.0)
            hear_r = e_aggro_vis[pb] * 4.0  # Exact vanilla WatchRange * 4 (Walker=20, Runner=24, DoomVillage=32, Mutant=48!)
            in_hear = d2_ec <= (hear_r * hear_r).unsqueeze(-1)
            # Giant has ActivityAwarenessFactor = 0.0 -> num3 = 0 -> 100% DEAF to gunfire!
            # DoomVillage is a Building (`ActAware=5`), NOT a Zombie, so AL/DS Zombie noise modifier does not scale it.
            e_alpha = self.e_specs[self.e_type[pb], 5]
            eff_n_mul = torch.where(self.e_type[pb] == 7, torch.ones_like(e_alpha), self.map_noise_mul[pb].unsqueeze(-1))
            num3 = torch.floor(20.0 * e_alpha * eff_n_mul).unsqueeze(-1)
            cell_score = torch.where(in_hear, torch.floor((la_p[:, None, :] * num3) / d2_ec), torch.zeros_like(d2_ec))
            max_score = cell_score.max(dim=-1).values  # [Bp, E]
            self.e_noise_acc[pb] = max_score
            roll_100 = torch.randint(0, 100, max_score.shape, generator=self.rng, device=self.device).float()
            heard_by_e[pb] = poll_due_e[pb] & (max_score > 0.0) & (roll_100 < max_score)
        else:
            self.e_noise_acc.zero_()

        newly_woken = e_present_post & (~self.e_awake) & (seen_by_e | heard_by_e | (e_dmg_taken > 0.0))
        self.e_awake = self.e_awake | newly_woken
        # Outcome-driven: ZERO blanket penalty for waking normal Walkers/Runners (pulling slow Walkers to clear or grab
        # crates is valid!). Track woken sleepers for telemetry, and penalize ONLY recklessly waking a high-impact hazard
        # (Mutant or DoomVillage) via gunfire/bump when NOT actively trying to damage it!
        reckless_woken = newly_woken & (~(e_dmg_taken > 0.0))
        self.ep_woken_sleepers += reckless_woken.float().sum(dim=-1)
        haz_woken = reckless_woken & ((self.e_type == 5) | (self.e_type == 7))
        n_haz_w = haz_woken.float().sum(dim=-1)
        self.ep_hazards_woken += n_haz_w
        team_rew -= 1.5 * n_haz_w
        # Micro v4_4: Track outer wilderness sea wakes & penalize proximity-bumping unexplored outer hordes (e.g. outward kiting!)
        outer_woken = newly_woken & self.e_is_outer_sea
        self.ep_outer_sea_woken += outer_woken.float().sum(dim=-1)
        outer_bump = outer_woken & seen_by_e & (~(e_dmg_taken > 0.0))
        team_rew -= 0.25 * outer_bump.float().sum(dim=-1)

        # 4b. DoomVillage (`CInfectionNest`, e_type == 7) Runner Spawning on noise / proximity / damage trigger!
        nest_trig = (
            self.e_alive & (self.e_type == 7) & (self.e_nest_pool > 0) & (self.e_nest_cd <= 0.0)
            & (heard_by_e | seen_by_e | (e_dmg_taken > 0.0))
        )
        if nest_trig.any():
            nb_idx, ne_idx = torch.nonzero(nest_trig, as_tuple=True)
            for bi_n, ei_n in zip(nb_idx.tolist(), ne_idx.tolist()):
                dead_slots = torch.nonzero(~self.e_alive[bi_n], as_tuple=False).squeeze(-1)
                n_sp = min(3, int(self.e_nest_pool[bi_n, ei_n].item()), int(dead_slots.numel()))
                if n_sp > 0:
                    sp = dead_slots[:n_sp]
                    src_p = self.e_pos[bi_n, ei_n]
                    self.e_alive[bi_n, sp] = True
                    self.e_awake[bi_n, sp] = True
                    self.e_is_outer_sea[bi_n, sp] = False
                    self.e_explored[bi_n, sp] = False
                    self.e_last_seen_awake[bi_n, sp] = False
                    self.e_vel[bi_n, sp] = 0.0
                    self.e_type[bi_n, sp] = 1  # Awake Runners!
                    self.e_max_hp[bi_n, sp] = self.e_specs[1, 0]
                    self.e_hp[bi_n, sp] = self.e_specs[1, 0]
                    self.e_armor_override[bi_n, sp] = -1.0
                    self.e_dps_override[bi_n, sp] = -1.0
                    self.e_pos[bi_n, sp] = (src_p.unsqueeze(0) + (torch.rand((n_sp, 2), generator=self.rng, device=self.device) - 0.5) * 2.5).clamp(1.5, ARENA_SIZE - 1.5)
                    self.e_nest_pool[bi_n, ei_n] -= n_sp
                self.e_nest_cd[bi_n, ei_n] = 1.0

        # 5. Awake Enemy Movement & Attacks (Melee + Boss Cleave + Venom Ranged AOE + 4-Runner Infection Cascade!)
        active_e = self.e_alive & self.e_awake & (self.e_type != 7)
        # Exact vanilla `AL.Mods`: `Unit.RunSpeed * 0.80` slows BOTH Humans and Zombies (`Zombie : Unit`)!
        e_speed = self.e_specs[self.e_type, 1] * self.map_speed_mul[:, None]
        e_range = self.e_specs[self.e_type, 2]
        base_e_dps = self.e_specs[self.e_type, 3]
        e_dps = torch.where(self.e_dps_override >= 0.0, self.e_dps_override, base_e_dps)
        e_is_venom = self.e_specs[self.e_type, 7] > 0.5
        e_spl_r = self.e_specs[self.e_type, 8]

        u_d_for_e = torch.where(self.u_alive[:, :, None], ue_dist, torch.full_like(ue_dist, 999.0))
        near_u_d, near_u_i = u_d_for_e.min(dim=1)
        b_vuln_step = self.b_alive & (self.b_kind != BLDG_KIND_TRAP_STAKES) & (self.b_kind != BLDG_KIND_PICKUP)
        b_d_for_e = torch.where(b_vuln_step[:, :, None], be_dist, torch.full_like(be_dist, 999.0))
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
        e_eff_spd = torch.where(e_on_trap, e_speed * 0.60, e_speed)
        e_step_v = torch.where(e_moving.unsqueeze(-1), (e_dir / e_dir_n) * e_eff_spd.unsqueeze(-1), torch.zeros_like(self.e_pos))
        self.e_vel = e_step_v
        self.e_pos = torch.where(e_moving.unsqueeze(-1), self._push_out_of_obstacles(self.e_pos + e_step_v * dt_e.unsqueeze(-1)), self.e_pos)

        # Zombie damage to units (single melee + Boss physical cleave + Venom armor-ignoring acid splash)
        u_hp_before = self.u_hp.clone()
        u_alive_before = self.u_alive.clone()
        u_dmg_phys = torch.zeros((B, U_MAX), dtype=torch.float32, device=self.device)
        u_dmg_ven = torch.zeros((B, U_MAX), dtype=torch.float32, device=self.device)

        hit_u = e_in_atk & pick_unit
        hit_u_single_phys = hit_u & (~e_is_venom) & (e_spl_r <= 0.1)
        u_dmg_phys.scatter_add_(1, near_u_i, torch.where(hit_u_single_phys, e_dps * dt_e, torch.zeros_like(e_dps)))

        # Boss melee cleave (Mutant r=2.6 + Activity=200/0.5s -> 100/step; Giant r=3.5 + Activity=20/0.8s -> 6/step)
        hit_u_cleave = hit_u & (~e_is_venom) & (e_spl_r > 0.1)
        if hit_u_cleave.any():
            cu_d = torch.norm(self.u_pos[:, :, None, :] - tgt_pos_u[:, None, :, :], dim=-1)
            in_c_spl = (cu_d <= e_spl_r[:, None, :]) & hit_u_cleave[:, None, :] & self.u_alive[:, :, None]
            u_dmg_phys += torch.where(in_c_spl, (e_dps * dt_e)[:, None, :], torch.zeros_like(cu_d)).sum(dim=-1)
        boss_swiping = e_in_atk & (~e_is_venom) & (e_spl_r > 0.1)
        if boss_swiping.any():
            # Mutant / Giant melee swipe generates authentic LayerActivity noise (whether hitting units OR buildings)!
            cb_n, ce_n = torch.nonzero(boss_swiping, as_tuple=True)
            boss_act = torch.where(self.e_type[cb_n, ce_n] == 5, torch.full_like(cb_n, 100, dtype=torch.int32), torch.full_like(cb_n, 6, dtype=torch.int32))
            ex_g = (self.e_pos[cb_n, ce_n, 0].long() >> 2).clamp(0, NOISE_GRID_N - 1)
            ey_g = (self.e_pos[cb_n, ce_n, 1].long() >> 2).clamp(0, NOISE_GRID_N - 1)
            self.layer_activity.index_put_((cb_n, ey_g * NOISE_GRID_N + ex_g), boss_act, accumulate=True)

        hit_u_ven = hit_u & e_is_venom
        if hit_u_ven.any():
            v_center = tgt_pos_u
            vu_d = torch.norm(self.u_pos[:, :, None, :] - v_center[:, None, :, :], dim=-1)
            in_v_spl = (vu_d <= e_spl_r[:, None, :]) & hit_u_ven[:, None, :] & self.u_alive[:, :, None]
            u_dmg_ven += torch.where(in_v_spl, (e_dps * dt_e)[:, None, :], torch.zeros_like(vu_d)).sum(dim=-1)

        total_u_dmg = u_dmg_phys * (1.0 - u_armor) + u_dmg_ven * u_vfac
        self.u_last_dmg_step = torch.where(total_u_dmg > 0.0, self.step_idx[:, None], self.u_last_dmg_step)
        self.u_hp = (self.u_hp - total_u_dmg).clamp(min=0.0)
        # Exact vanilla `CLife.OnUpdate`: 2.0s out-of-combat delay (`>= 8` steps) + `ceil(Life * LifeRegenFactor)` per 2.0s!
        # Ranger=0.50 HP/s, Soldier=2.50 HP/s, Sniper=0.50 HP/s, Thanatos=1.50 HP/s.
        out_of_dmg = self.u_alive & ((self.step_idx[:, None] - self.u_last_dmg_step) >= 8) & (self.u_hp < self.u_max_hp)
        regen_add = torch.ceil(self.u_max_hp * u_regen_fac) * (dt_u / 2.0)
        self.u_hp = torch.where(out_of_dmg, (self.u_hp + regen_add).clamp(max=self.u_max_hp), self.u_hp)

        u_died_now = u_alive_before & (self.u_hp <= 0.0)
        self.u_alive = self.u_alive & (~u_died_now)
        self.ep_units_lost += u_died_now.float().sum(dim=-1)

        unit_rew -= 0.035 * (u_hp_before - self.u_hp).clamp(min=0.0) / self.u_max_hp.clamp(min=1.0) * 10.0
        unit_rew -= torch.where(u_died_now, torch.full_like(unit_rew, 3.5), torch.zeros_like(unit_rew))
        team_rew -= 1.2 * u_died_now.float().sum(dim=-1)

        # Zombie damage to buildings + Authentic 4-Runner Infection Cascade (TrapStakes & Pickups are NOT vulnerable buildings!)
        b_vuln_end = (self.b_kind != BLDG_KIND_TRAP_STAKES) & (self.b_kind != BLDG_KIND_PICKUP)
        b_alive_before = self.b_alive.clone()
        b_dmg_taken = torch.zeros((B, B_MAX), dtype=torch.float32, device=self.device)
        hit_b = e_in_atk & (~pick_unit)
        b_dmg_taken.scatter_add_(1, near_b_i, torch.where(hit_b, e_dps * dt_e, torch.zeros_like(e_dps)))
        b_dmg_taken = torch.where(b_vuln_end, b_dmg_taken, torch.zeros_like(b_dmg_taken))
        self.b_under_atk = torch.where(b_dmg_taken > 0.0, torch.ones_like(self.b_under_atk), self.b_under_atk)
        self.b_hp = (self.b_hp - b_dmg_taken).clamp(min=0.0)
        b_destroyed = b_alive_before & b_vuln_end & (self.b_hp <= 0.0)
        self.b_alive = self.b_alive & (~b_destroyed)

        n_b_lost = b_destroyed.float().sum(dim=-1)
        self.ep_bldgs_lost += n_b_lost
        team_rew -= 0.08 * b_dmg_taken.sum(dim=-1)
        team_rew -= 6.5 * n_b_lost

        # Authentic vanilla TentHouse infection cascade: each destroyed civil building spawns 4 fresh awake Runners!
        civil_lost = (b_destroyed[:, 1:] & (self.b_kind[:, 1:] == BLDG_KIND_CIVIL)).any(dim=-1)
        if civil_lost.any():
            ci_b = torch.nonzero(civil_lost, as_tuple=False).squeeze(-1)
            for bi in ci_b.tolist():
                lost_bs = torch.nonzero(b_destroyed[bi, 1:] & (self.b_kind[bi, 1:] == BLDG_KIND_CIVIL), as_tuple=False).squeeze(-1) + 1
                for b_slot in lost_bs.tolist():
                    dead_slots = torch.nonzero(~self.e_alive[bi], as_tuple=False).squeeze(-1)
                    n_inf = min(4, int(dead_slots.numel()))
                    if n_inf > 0:
                        src_pos = self.b_pos[bi, b_slot]
                        sp = dead_slots[:n_inf]
                        self.e_alive[bi, sp] = True
                        self.e_awake[bi, sp] = True
                        self.e_is_outer_sea[bi, sp] = False
                        self.e_explored[bi, sp] = True
                        self.e_last_seen_awake[bi, sp] = True
                        self.e_vel[bi, sp] = 0.0
                        self.e_type[bi, sp] = 1
                        self.e_max_hp[bi, sp] = self.e_specs[1, 0]
                        self.e_hp[bi, sp] = self.e_specs[1, 0]
                        self.e_armor_override[bi, sp] = -1.0
                        self.e_dps_override[bi, sp] = -1.0
                        self.e_pos[bi, sp] = (src_pos.unsqueeze(0) + (torch.rand((n_inf, 2), generator=self.rng, device=self.device) - 0.5) * 2.0).clamp(2.0, ARENA_SIZE - 2.0)
                        self.e_last_seen_pos[bi, sp] = self.e_pos[bi, sp]

        # 6. Macro Goal Alignment & Subtle Perimeter Spread Shaping (ZERO dead S5 "stay at CC without firing" shaping!)
        no_immediate_fight = (~in_range.any(dim=-1)) & self.u_alive
        goal_active = (eff_u_gt_st != GOAL_PATROL_DEFEND).float()
        near_goal = (goal_dist <= 9.0).float()
        unit_rew += goal_active * torch.where(no_immediate_fight, 0.012 * near_goal - 0.002 * (goal_dist / 28.0), torch.zeros_like(unit_rew))

        # Track rolling per-sector unwatched step counter across all arenas (`1..7` civil envelope sectors)
        ub_d_post = torch.norm(self.b_pos[:, None, 1:K_BLDG, :] - self.u_pos[:, :, None, :], dim=-1)  # [B, U, 7]
        b_civil_al = self.b_alive[:, 1:K_BLDG] & (self.b_kind[:, 1:K_BLDG] == BLDG_KIND_CIVIL)
        sec_watched = ((ub_d_post <= 8.5) & self.u_alive.unsqueeze(-1)).any(dim=1)  # [B, 7]
        self.b_unwatched_steps[:, 1:K_BLDG] = torch.where(
            sec_watched,
            torch.zeros_like(self.b_unwatched_steps[:, 1:K_BLDG]),
            (self.b_unwatched_steps[:, 1:K_BLDG] + 1.0).clamp(max=120.0),
        )

        is_perim_sc = (self.scenario_id == 0) | (self.scenario_id == 4) | (self.scenario_id == 5) | (self.scenario_id == 8) | (self.scenario_id == 9)
        if is_perim_sc.any():
            # Micro v4_6: Stable 9.0s (`<= 36` steps) 360-deg rolling patrol sweep + Anti-Overclump Flank Discipline:
            # Penalize stacking >= 3 defenders within 6.5c of a minor <= 2-zombie skirmish while >= 2 civil flanks sit
            # completely unguarded (> 16 steps unwatched) during non-wave defense (eliminates 5v1 decoy stampedes!).
            n_swept = ((self.b_unwatched_steps[:, 1:K_BLDG] <= 36.0) & b_civil_al).float().sum(dim=-1)
            n_civil = b_civil_al.float().sum(dim=-1).clamp(min=1.0)
            team_rew += torch.where(is_perim_sc, 0.018 * (n_swept / n_civil), torch.zeros_like(team_rew))

            u_uu_d = torch.norm(self.u_pos[:, :, None, :] - self.u_pos[:, None, :, :], dim=-1)
            clump_cnt = ((u_uu_d <= 6.0) & self.u_alive[:, None, :]).float().sum(dim=-1).max(dim=-1).values
            n_awake_mob = (self.e_alive & self.e_awake & (self.e_type != 7)).float().sum(dim=-1)
            n_blind_flanks = ((self.b_unwatched_steps[:, 1:K_BLDG] >= 16.0) & b_civil_al).float().sum(dim=-1)
            overclump_mob_cap = 8.0 if self.exact_atomic_cmds else 3.0
            overclump_pen = 0.032 if self.exact_atomic_cmds else 0.018
            overclumped = is_perim_sc & (self.is_wave < 0.5) & (clump_cnt >= 3.0) & (n_awake_mob <= overclump_mob_cap) & (n_blind_flanks >= 2.0)
            team_rew -= torch.where(overclumped, torch.full_like(team_rew, overclump_pen), torch.zeros_like(team_rew))

            # Micro v4_7 Individual Multi-Sector Flank Integrity & High-Noise Soldier Reserve Credit:
            # 1) Direct per-unit penalty when a defender on `GOAL_PATROL_DEFEND` abandons open flanks to sprint >13c
            #    across the colony toward an enemy that ALREADY has >=2 closer alive teammates!
            # 2) Direct per-unit sole-sentry reward for holding/sweeping an otherwise unguarded civil flank during
            #    active skirmishes, and quiet inner-reserve discipline for the loud starting Soldier on high-noise maps.
            patrol_def_u = is_perim_sc[:, None] & (self.is_wave[:, None] < 0.5) & (eff_u_gt_st == GOAL_PATROL_DEFEND) & self.u_alive
            has_unwatched_civ = ((~sec_watched) & b_civil_al).any(dim=-1, keepdim=True)
            chase_tgt_idx = torch.where(want_ptr_e_move, ptr_e_idx, near_e_idx)
            chase_d = torch.gather(obs_ue_d_step, 2, chase_tgt_idx.unsqueeze(-1)).squeeze(-1)
            u_eff_obs_d = torch.where(self.u_alive[:, :, None], obs_ue_d_step, torch.full_like(obs_ue_d_step, 1e4))
            tgt_allies_d = torch.gather(u_eff_obs_d, 2, chase_tgt_idx[:, None, :].expand(-1, U_MAX, -1))
            n_closer_teammates = (tgt_allies_d < (chase_d.unsqueeze(1) - 1.0)).float().sum(dim=1)
            cross_base_stampede = (
                patrol_def_u
                & (want_ptr_e_move | want_atk_move)
                & (chase_d > 13.0)
                & (n_closer_teammates >= 2.0)
                & has_unwatched_civ
            )
            unit_rew -= torch.where(cross_base_stampede, torch.full_like(unit_rew, 0.050), torch.zeros_like(unit_rew))

            sec_guard_cnt = ((ub_d_post <= 8.5) & self.u_alive.unsqueeze(-1)).float().sum(dim=1)  # [B, 7]
            sole_sec_mask = (ub_d_post <= 8.5) & (sec_guard_cnt[:, None, :] == 1.0) & b_civil_al[:, None, :]
            is_sole_sentry = patrol_def_u & (self.u_type == 0) & (n_awake_mob[:, None] >= 1.0) & sole_sec_mask.any(dim=-1)
            ptr_b_civ_idx = (ptr_b_slot - 1).clamp(0, K_BLDG - 2)
            ptr_b_to_unwatched = (
                patrol_def_u
                & ptr_b_valid
                & (ptr_b_slot >= 1)
                & torch.gather(b_civil_al & (~sec_watched), 1, ptr_b_civ_idx)
            )
            if self.exact_atomic_cmds:
                ptr_b_to_thr_unw = (
                    patrol_def_u
                    & ptr_b_valid
                    & (ptr_b_slot >= 1)
                    & torch.gather(_unguarded_thr_sec, 1, ptr_b_civ_idx)
                )
                # Anti-farming scope (`Micro v6_2` fix): ONLY pay `MoveToBldg` peel bonus when unit is either
                # idle (`~in_range`) OR a surplus unit peeling out of an overstacked blob (`_surplus_blob_u`),
                # and keep per-step bonus strictly modest (`0.025 + 0.020`) so it can NEVER out-pay actual combat!
                can_peel_u = (~in_range.any(dim=-1)) | _surplus_blob_u
                any_unw_thr_u = _unguarded_thr_sec.any(dim=-1, keepdim=True)
                unit_rew += torch.where(is_sole_sentry, torch.full_like(unit_rew, 0.022), torch.zeros_like(unit_rew))
                unit_rew += torch.where(ptr_b_to_unwatched & want_ptr_b_move & can_peel_u, torch.full_like(unit_rew, 0.025), torch.zeros_like(unit_rew))
                unit_rew += torch.where(ptr_b_to_thr_unw & want_ptr_b_move & can_peel_u, torch.full_like(unit_rew, 0.020), torch.zeros_like(unit_rew))
                blob_pen_amt = torch.where(any_unw_thr_u, torch.full_like(unit_rew, 0.055), torch.full_like(unit_rew, 0.035))
                unit_rew -= torch.where(_surplus_blob_u & (~ptr_b_to_unwatched), blob_pen_amt, torch.zeros_like(unit_rew))
            else:
                unit_rew += torch.where(is_sole_sentry | ptr_b_to_unwatched, torch.full_like(unit_rew, 0.020), torch.zeros_like(unit_rew))

            u_alive_cnt = self.u_alive.float().sum(dim=-1, keepdim=True)
            u_cc_d_post = torch.norm(self.u_pos - torch.tensor(CC_POS, device=self.device)[None, None, :], dim=-1)
            any_b_hit_now = (self.b_alive & b_vuln_end & (self.b_under_atk > 0.25)).any(dim=-1, keepdim=True)
            noise_sol_ok = torch.ones_like(patrol_def_u) if self.exact_atomic_cmds else (self.map_noise_mul[:, None] >= 1.20)
            quiet_inner_soldier = (
                patrol_def_u
                & (self.u_type == 1)
                & noise_sol_ok
                & (u_alive_cnt <= 6.0)
                & (u_cc_d_post <= 7.8)
                & (~awake_in_range.any(dim=-1))
                & (~any_b_hit_now)
            )
            quiet_sol_rew = 0.026 if self.exact_atomic_cmds else 0.014
            unit_rew += torch.where(quiet_inner_soldier, torch.full_like(unit_rew, quiet_sol_rew), torch.zeros_like(unit_rew))

        # Micro v5_1 Bitten-Building Bystander Neglect & Precision Rescue Credit (fixes FA21/BR16 StopHold/flee-while-chewed!):
        if self.exact_atomic_cmds:
            b_hit_m = self.b_alive & b_vuln_end & (self.b_under_atk > 0.25)  # [B, B_MAX]
            if b_hit_m.any():
                ub_hit_prev = torch.norm(self.b_pos[:, None, :, :] - u_pos_prev[:, :, None, :], dim=-1)
                ub_hit_post = torch.norm(self.b_pos[:, None, :, :] - self.u_pos[:, :, None, :], dim=-1)
                ub_hit_prev_m = torch.where(b_hit_m[:, None, :], ub_hit_prev, torch.full_like(ub_hit_prev, 1e4))
                near_hit_b_i = ub_hit_prev_m.argmin(dim=-1)  # [B, U]
                d_hit_prev = torch.gather(ub_hit_prev_m, 2, near_hit_b_i.unsqueeze(-1)).squeeze(-1)
                d_hit_post = torch.gather(ub_hit_post, 2, near_hit_b_i.unsqueeze(-1)).squeeze(-1)
                u_hp_r_now = self.u_hp / self.u_max_hp.clamp(min=1.0)
                # Strictly penalize healthy units standing *outside* firing range (`u_range < d <= 11.5`) with nothing
                # in range who still fail to step closer — NEVER penalize a defender already in range aiming/reloading!
                bystander_idle = (
                    self.u_alive
                    & (d_hit_prev > u_range)
                    & (d_hit_prev <= 11.5)
                    & (~in_range.any(dim=-1))
                    & (d_hit_post >= d_hit_prev - 0.10)
                    & (u_hp_r_now >= 0.35)
                )
                unit_rew -= torch.where(bystander_idle, torch.full_like(unit_rew, 0.045), torch.zeros_like(unit_rew))
                # Precision rescue reward for firing directly at an enemy chewing a bitten building (<= 2.8c)
                tgt_e_pos = self.e_pos[b_idx_u, tgt_e]  # [B, U, 2]
                tgt_to_hit_b = torch.norm(self.b_pos[:, None, :, :] - tgt_e_pos[:, :, None, :], dim=-1)
                tgt_to_hit_b = torch.where(b_hit_m[:, None, :], tgt_to_hit_b, torch.full_like(tgt_to_hit_b, 1e4))
                rescue_shot = firing & (tgt_to_hit_b.min(dim=-1).values <= 2.8)
                unit_rew += torch.where(rescue_shot, torch.full_like(unit_rew, 0.060), torch.zeros_like(unit_rew))

        # 7. Episode Termination & Terminal Bonus
        cc_dead = ~self.b_alive[:, 0]
        all_units_dead = ~self.u_alive.any(dim=-1)
        pending_delays = (self.e_delay_steps > 0).any(dim=-1)
        # Immobile DoomVillages (`e_type == 7`) do not block `all_awake_cleared` once their spawned Runners are cleared!
        # Untouched sleeping outer wilderness sea slots (`e_is_outer_sea & ~e_awake`) never block peaceful objectives;
        # woken outer sea zombies (`e_awake == True`) DO block `all_awake_cleared` and must be fought off!
        all_awake_cleared = (~(self.e_alive & self.e_awake & (self.e_type != 7)).any(dim=-1)) & (~pending_delays)
        # Per-scenario clearing / pickup objectives (recompute post-movement / post-infection `e_cc_d`!):
        non_sleep_outer = (~self.e_is_outer_sea) | self.e_awake
        e_cc_d_post = torch.norm(self.e_pos - torch.tensor(CC_POS, device=self.device)[None, None, :], dim=-1)
        e_goal_d_post = torch.norm(self.e_pos - self.goal_pos[:, None, :], dim=-1)
        inner_r_lim = torch.where((self.scenario_id == 5).unsqueeze(-1), torch.full_like(e_cc_d_post, 15.0), torch.full_like(e_cc_d_post, 15.8))
        inner_blockers_left = (self.e_alive & non_sleep_outer & (self.e_type < 5) & (e_cc_d_post <= inner_r_lim)).any(dim=-1)
        is_s8_push = (self.scenario_id == 8) & (self.goal_type == GOAL_CLEAR_PUSH)
        expand_in_zone = torch.where(is_s8_push.unsqueeze(-1), e_goal_d_post <= 10.5, e_cc_d_post <= 17.0)
        expand_targets_left = (self.e_alive & non_sleep_outer & (self.e_type < 5) & expand_in_zone).any(dim=-1)
        safe_pickups_left = (self.b_alive & (self.b_kind == BLDG_KIND_PICKUP) & self.b_pickup_safe).any(dim=-1)

        # S9 Quarry-Pocket Secured Outcome: slow Walkers within 7.0c of `_s9_pocket_pos` cleared & friendly unit present (<= 8.0c)
        is_s9 = self.scenario_id == 9
        e_s9_pk_post = torch.norm(self.e_pos - self._s9_pocket_pos[:, None, :], dim=-1)
        s9_pocket_enemies_left = (self.e_alive & non_sleep_outer & (self.e_delay_steps == 0) & (self.e_type < 5) & (e_s9_pk_post <= 7.0)).any(dim=-1)
        u_s9_pk_post = torch.norm(self.u_pos - self._s9_pocket_pos[:, None, :], dim=-1)
        s9_unit_at_pocket = (self.u_alive & (u_s9_pk_post <= 8.0)).any(dim=-1)
        newly_sec_s9 = is_s9 & (~self.s9_pocket_secured) & (~s9_pocket_enemies_left) & s9_unit_at_pocket & (self.ep_bldgs_lost < 0.5)
        if newly_sec_s9.any():
            self.s9_pocket_secured = self.s9_pocket_secured | newly_sec_s9
            team_rew += torch.where(newly_sec_s9, torch.full_like(team_rew, 5.0), torch.zeros_like(team_rew))
        s9_holding_clean = is_s9 & self.s9_pocket_secured & (~s9_pocket_enemies_left) & (self.ep_bldgs_lost < 0.5)
        team_rew += torch.where(s9_holding_clean, torch.full_like(team_rew, 0.025), torch.zeros_like(team_rew))

        need_inner_clr = (self.scenario_id == 4) | (self.scenario_id == 5)
        is_s7 = self.scenario_id == 7
        is_s8 = self.scenario_id == 8
        has_extra_obj = need_inner_clr | is_s7 | is_s8 | is_s9
        objective_cleared = torch.where(
            need_inner_clr,
            all_awake_cleared & (~inner_blockers_left),
            torch.where(
                is_s7,
                all_awake_cleared & (~safe_pickups_left),
                torch.where(
                    is_s8,
                    all_awake_cleared & (~expand_targets_left),
                    torch.where(is_s9, all_awake_cleared & self.s9_pocket_secured & (~s9_pocket_enemies_left), all_awake_cleared),
                ),
            ),
        )
        timeout = self.step_idx >= self.ep_max_steps
        # Anti-noise-escape guard (`v5_5`): on early noise-sensitive perimeter scenarios (`S0/S4/S5`), if loud gunfire
        # spiked `LayerActivity >= 6`, do NOT allow early `objective_cleared` victory before 1-2 `NOISE_POLL_STEPS`
        # cycles pass (`step_idx < 64`), so reckless Soldier gunfire genuinely faces its real Mutant/Medium wake risk!
        noise_cloud_hot = (
            self.exact_atomic_cmds
            & ((self.scenario_id == 0) | (self.scenario_id == 4) | (self.scenario_id == 5))
            & (self.layer_activity.max(dim=-1).values >= 6)
            & (self.step_idx < 64)
        )
        dones = cc_dead | all_units_dead | (objective_cleared & (~noise_cloud_hot) & (self.step_idx >= 12)) | timeout

        # Clear victory condition (count only spawned civil/turret buildings; TrapStakes & Pickups excluded!)
        # CRITICAL: Timeout fallback applies ONLY to non-objective defense scenarios (S0/S1/S2/S3/S6) — S4/S5/S7/S8/S9
        # MUST actually satisfy `objective_cleared` so AFK timeout can NEVER farm clean wins!
        b_is_struct = (self.b_kind != BLDG_KIND_TRAP_STAKES) & (self.b_kind != BLDG_KIND_PICKUP)
        alive_b_cnt = (self.b_alive & b_is_struct).float().sum(dim=-1)
        tot_vuln_b = (self.b_ever_spawned & b_is_struct).float().sum(dim=-1)
        min_b_win = torch.where(
            is_s9,
            tot_vuln_b + 0.5,  # S9 requires strictly ZERO lost houses (`alive_b_cnt >= tot_vuln_b - 0.5`)!
            torch.where(
                (self.scenario_id == 4) | (self.scenario_id == 5) | (self.scenario_id == 6) | is_s7 | is_s8,
                (tot_vuln_b - 1.0).clamp(min=4.0),
                torch.full_like(alive_b_cnt, 5.0),
            ),
        )
        won = (~cc_dead) & (~all_units_dead) & (
            (objective_cleared & (alive_b_cnt >= min_b_win - 1.0))
            | (timeout & (~has_extra_obj) & all_awake_cleared & (alive_b_cnt >= min_b_win))
        )
        clean_win = dones & won & (self.ep_bldgs_lost < 0.5)
        team_rew += torch.where(dones & won, torch.full_like(team_rew, 8.5), torch.zeros_like(team_rew))
        team_rew += torch.where(clean_win, torch.full_like(team_rew, 3.5), torch.zeros_like(team_rew))
        team_rew -= torch.where(dones & (cc_dead | all_units_dead), torch.full_like(team_rew, 10.0), torch.zeros_like(team_rew))
        # Penalize stalling out the episode clock with uncleared awake enemies / objectives so units actively finish fights!
        timeout_loss = dones & (~won) & timeout & (~(cc_dead | all_units_dead))
        team_rew -= torch.where(timeout_loss, torch.full_like(team_rew, 5.0), torch.zeros_like(team_rew))

        rewards = (unit_rew + 0.55 * team_rew.unsqueeze(-1)) * u_alive_before.float()

        info = {
            "won": won & dones,
            "kills": self.ep_kills.clone(),
            "special_kills": self.ep_special_kills.clone(),
            "units_lost": self.ep_units_lost.clone(),
            "bldgs_lost": self.ep_bldgs_lost.clone(),
            "woken_sleepers": self.ep_woken_sleepers.clone(),
            "hazards_woken": self.ep_hazards_woken.clone(),
            "pickups_collected": self.ep_pickups_collected.clone(),
            "windup_cancels": self.ep_windup_cancels.clone(),
            "sniper_strongest_shots": self.ep_sniper_strongest_shots.clone(),
            "sniper_total_shots": self.ep_sniper_total_shots.clone(),
            "ptr_enemy_acts": self.ep_ptr_enemy_acts.clone(),
            "ptr_bldg_acts": self.ep_ptr_bldg_acts.clone(),
            "outer_sea_woken": self.ep_outer_sea_woken.clone(),
            "outward_kite_steps": self.ep_outward_kite_steps.clone(),
            "stuck_steps": self.ep_stuck_steps.clone(),
            "scenario_id": self.scenario_id.clone(),
        }

        if dones.any():
            self.reset(mask=dones)

        return self.get_obs(), rewards, dones, info


def rule_based_micro_actions(env: BatchMicroSandbox) -> torch.Tensor:
    """Faithful vectorized rule-based baseline matching our live `UnlimitedTacticalMicro`."""
    B = env.B
    actions = torch.full((B, U_MAX), ACT_HOLD_FIRE, dtype=torch.long, device=env.device)

    obs_pos = env._last_obs_e_pos
    ue_delta = obs_pos[:, None, :, :] - env.u_pos[:, :, None, :]
    ue_dist = torch.norm(ue_delta, dim=-1)
    u_range = env.f_specs[env.u_type, 3]
    in_range = (ue_dist <= u_range.unsqueeze(-1)) & env.e_alive[:, None, :] & env._last_e_vis[:, None, :]

    awake_d = torch.where(
        env.e_alive[:, None, :] & env._last_e_vis[:, None, :] & env._last_obs_e_awake[:, None, :] & (env.e_type[:, None, :] != 7),
        ue_dist,
        torch.full_like(ue_dist, 999.0),
    )
    min_ed, min_ei = awake_d.min(dim=-1)
    b_idx_u = torch.arange(B, device=env.device)[:, None].expand(-1, U_MAX)
    near_e_pos = obs_pos[b_idx_u, min_ei]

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
