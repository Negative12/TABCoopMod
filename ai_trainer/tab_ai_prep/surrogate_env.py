"""PyTorch GPU-vectorized Strict-Vanilla-Economy Adjudicated Surrogate Environment (v2).

100% Tabular-Exact Vanilla Economy, Construction Queues, Barracks Training Timers & Score:
- Exact vanilla `ZXRules.dat` building costs, build durations (hours), worker/food/energy
  reservations, storage caps, Market/Bank/Warehouse bonuses, and 8-hour tax/upkeep cycles;
- Exact negative-energy brownout (ShockTower/Executor offline when energy < 0) and
  negative-gold/oil unit desertion penalties;
- Sequential per-barracks unit training timers (no instant army spawning) and 12-slot
  concurrent building/wall/research construction countdown queue (no instant walling);
- Simplified spatial combat anchored to vanilla stats: geodesic march delay (`dist / Speed`),
  Day 3+ unsealed open-frontier stealth zombie tent-infection leaks, 72%/28% primary+flanking
  wave spillover, decompiled `LayerActivity` inverse-square noise pulls (Roaming, `alpha=10`
  Mutants, deaf vanilla Giants, 4-channel `CInfectionNest` Doom Villages), and potential-based
  `(SurvivalRatio^2 * OfficialVanillaScore)` objective.
"""

from __future__ import annotations

from dataclasses import dataclass
import math
from pathlib import Path
from typing import Dict, Optional, Tuple
import numpy as np
import torch

from .map_schema import (
    GIANT_BTK_WEIGHT,
    MUTANT_BTK_WEIGHT,
    VANILLA_THEMES,
    ZOMBIE_BTK_WEIGHTS,
)
from .natural_chokes import compute_region_expansion_geometry_torch
from .topology_preprocess import MAX_CHOKEPOINTS, MAX_REGIONS
from .vanilla_zxrules import (
    BALLISTA_SPEC,
    BANK_EFF_GOLD_MUL,
    BANK_SPEC,
    BARRACKS_SPEC,
    CC_BASE_STORAGE,
    CC_GOLD_INCOME_8H,
    CC_INIT_COLONISTS,
    CC_INIT_ENERGY,
    CC_INIT_FOOD,
    CC_INIT_GOLD,
    CC_INIT_WOOD,
    CC_INIT_WORKERS,
    COTTAGE_BUILD_HOURS,
    COTTAGE_COLONISTS,
    COTTAGE_ENERGY_NEED,
    COTTAGE_FOOD_NEED,
    COTTAGE_GOLD_8H,
    COTTAGE_GOLD_COST,
    COTTAGE_WOOD_COST,
    COTTAGE_WORKERS,
    DEF_TECH_COSTS,
    ECON_TECH_COSTS,
    ECON_TICK_HOURS,
    ENEMY_SPEED_GIANT,
    ENEMY_SPEED_HARPY,
    ENEMY_SPEED_MUTANT,
    ENEMY_SPEED_RUNNER,
    ENEMY_SPEED_WALKER,
    ENG_CENTER_SPEC,
    EXECUTOR_SPEC,
    FARM_BUILD_HOURS,
    FARM_COST,
    FARM_GOLD_UPKEEP,
    FOUNDRY_SPEC,
    GATE_STONE_COST,
    GATE_WOOD_COST,
    GOLD_PER_STORAGE,
    GOLD_QUARRY_YIELD_8H,
    HUNTER_BUILD_HOURS,
    HUNTER_COST,
    HUNTER_GOLD_UPKEEP,
    LOOKOUT_SPEC,
    MARKET_EFF_FOOD_MUL,
    MARKET_SELL_RATES,
    MARKET_SPEC,
    MILL_BUILD_HOURS,
    MILL_COST,
    MILL_GOLD_UPKEEP,
    OIL_PLATFORM_BUILD_HOURS,
    OIL_PLATFORM_COST,
    OIL_PLATFORM_GOLD_UPKEEP,
    POWERPLANT_BUILD_HOURS,
    POWERPLANT_COST,
    POWERPLANT_GOLD_UPKEEP,
    POWERPLANT_WOOD_UPKEEP,
    QUARRY_BUILD_HOURS,
    QUARRY_GOLD_UPKEEP,
    QUARRY_IRON_COST,
    QUARRY_STONE_COST,
    SAWMILL_BUILD_HOURS,
    SAWMILL_COST,
    SAWMILL_GOLD_UPKEEP,
    SHOCK_SPEC,
    STONEHOUSE_BUILD_HOURS,
    STONEHOUSE_COLONISTS,
    STONEHOUSE_ENERGY_NEED,
    STONEHOUSE_FOOD_NEED,
    STONEHOUSE_GOLD_8H,
    STONEHOUSE_GOLD_COST,
    STONEHOUSE_STONE_COST,
    STONEHOUSE_WOOD_COST,
    STONEHOUSE_WORKERS,
    STONE_WORKSHOP_SPEC,
    TECH_BANK_GOLD,
    TECH_FOUNDRY_GOLD,
    TECH_LOOKOUT_TOWER_GOLD,
    TECH_MARKET_GOLD,
    TECH_OIL_PLATFORM_GOLD,
    TECH_RESEARCH_HOURS,
    TECH_STONE_WORKSHOP_GOLD,
    TECH_WAREHOUSE_GOLD,
    TENT_BUILD_HOURS,
    TENT_COLONISTS,
    TENT_ENERGY_NEED,
    TENT_FOOD_NEED,
    TENT_GOLD_8H,
    TENT_GOLD_COST,
    TENT_WOOD_COST,
    TENT_WORKERS,
    TESLA_BUILD_HOURS,
    TESLA_GOLD_UPKEEP,
    TESLA_TOWER_COST,
    THEME_SCORE_FACTORS,
    UNIT_EFF_HP,
    UNIT_ELITE_BTK_PER_HOUR,
    UNIT_FLOOD_BTK_PER_HOUR,
    UNIT_HEAVY_TRAIN_H,
    UNIT_RANGER_TRAIN_H,
    UNIT_SNIPER_TRAIN_H,
    UNIT_SOLDIER_TRAIN_H,
    UNIT_SPEED_CELLS_PER_HOUR,
    UNIT_SPEED_PATH_FACTOR,
    UNIT_TECH_COSTS,
    UNIT_THANATOS_OIL_UPKEEP,
    UNIT_VENOM_DMG_FACTOR,
    UPG_COTTAGE_TO_STONE_GOLD,
    UPG_COTTAGE_TO_STONE_STONE,
    UPG_COTTAGE_TO_STONE_WOOD,
    UPG_TENT_TO_COTTAGE_GOLD,
    UPG_TENT_TO_COTTAGE_WOOD,
    VANILLA_MAYOR_THRESHOLDS,
    WALL_STONE_HP,
    WALL_STONE_TILE_COST,
    WALL_WOOD_BUILD_HOURS,
    WALL_WOOD_HP,
    WALL_WOOD_LINE_COST,
    WALL_WOOD_TILE_COST,
    WAREHOUSE_EFF_RES_MUL,
    WAREHOUSE_SPEC,
    WAREHOUSE_STORAGE_ADD,
    WOOD_WORKSHOP_SPEC,
)

GLOBAL_FEAT_DIM = 66
REGION_FEAT_DIM = 34
CHOKE_FEAT_DIM = 20
MAP_GRID_CHANNELS = 12
MAP_GRID_RES = 32
NUM_MACRO_ACTIONS = 32
NUM_POINTER_TARGETS = MAX_REGIONS + MAX_CHOKEPOINTS  # 36 + 64 = 100
BUILD_QUEUE_SLOTS = 24
MAX_INSTANT_ACTIONS_PER_TICK = 4  # v24: up to 4 zero-hour commands per timestamp (hits cap -> advances only 1h!)
K_SQUADS = 6  # v23 free multi-front independent combat squads (no 1-front serial lock)

# 32 Macro-Action IDs (slots 0..29 100% backward-compatible; slots 30..31 native PauseProduction/ResumeProduction)
ACT_SCOUT_FRONTIER = 0
ACT_BUILD_VISION_TOWER = 1
ACT_WAIT_SAVE_GOLD = 2
ACT_EXPAND_HOUSING = 3
ACT_BUILD_FOOD = 4
ACT_BUILD_WOOD = 5
ACT_BUILD_STONE = 6
ACT_BUILD_IRON = 7
ACT_BUILD_OIL = 8
ACT_BUILD_POWER = 9
ACT_BUILD_TECH_FACILITY = 10
ACT_RESEARCH_ECON_TECH = 11
ACT_RESEARCH_DEFENSE_TECH = 12
ACT_RESEARCH_UNIT_TECH = 13
ACT_RESEARCH_COOP_TECH = 14
ACT_SELECT_MAYOR_LEFT = 15
ACT_SELECT_MAYOR_RIGHT = 16
ACT_BUILD_MILITARY_PROD = 17
ACT_TRAIN_RANGER = 18
ACT_TRAIN_SOLDIER = 19
ACT_TRAIN_SNIPER = 20
ACT_TRAIN_HEAVY_AOE = 21
ACT_FORTIFY_CHOKEPOINT = 22
ACT_GARRISON_CHOKEPOINT = 23
ACT_CLEAR_REGION = 24
ACT_RETREAT_SILENCE = 25
ACT_EXPAND_TESLA = 26
ACT_EMERGENCY_INNER_WALL = 26  # Backward-compatible alias; slot 26 now drives explicit Tesla Grid expansion!
ACT_DISPATCH_SQUAD_TO_ALLY = 27
ACT_TRANSFER_SURPLUS_TO_ALLY = 28
ACT_CONTRIBUTE_WONDER = 29
ACT_PAUSE_FACILITY = 30
ACT_RESUME_FACILITY = 31

ACTION_NAMES: Tuple[str, ...] = (
    "Scout_Frontier",
    "Build_VisionTower",
    "Wait_SaveGold",
    "Expand_Housing",
    "Build_Food",
    "Build_Wood",
    "Build_Stone",
    "Build_Iron",
    "Build_Oil",
    "Build_PowerBuffer",
    "Build_TechFacility",
    "Research_EconomyTech",
    "Research_DefenseTech",
    "Research_UnitTech",
    "Research_CoopTech",
    "Select_Mayor_Left",
    "Select_Mayor_Right",
    "Build_MilitaryProd",
    "Train_Ranger",
    "Train_Soldier",
    "Train_Sniper",
    "Train_HeavyAoe",
    "Fortify_Chokepoint",
    "Garrison_Chokepoint",
    "Clear_Region",
    "Retreat_Silence",
    "Expand_TeslaGrid",
    "Dispatch_Squad_To_Ally",
    "Transfer_Surplus_To_Ally",
    "Contribute_Active_Wonder",
    "Pause_Facility",
    "Resume_Facility",
)

# Construction queue payload types
Q_NONE = 0
Q_HOUSING = 1
Q_FOOD = 2
Q_WOOD = 3
Q_STONE = 4
Q_IRON = 5
Q_OIL = 6
Q_POWER = 7
Q_FACILITY = 8
Q_ECON_TECH = 9
Q_DEF_TECH = 10
Q_UNIT_TECH = 11
Q_COOP_TECH = 12
Q_BARRACKS = 13
Q_FORTIFY_CHK = 14
Q_VISION_TOWER = 15
Q_TESLA = 16
Q_GOLD_MINE = 17
Q_OUTPOST_CHK = 18
Q_TRAP_CHK = 19

# Exact Vanilla `WatchTowerWood` & `TrapStakes` specs (`vanilla_zxrules_full.json` @ 3.5s/h)
WATCH_TOWER_WOOD_COST = (120.0, 10.0)   # 120G + 10W, 0 workers, 0 energy, Life=800+200, BuildingTime=36 (10.286h)
WATCH_TOWER_BUILD_HOURS = 36.0 / 3.5
TRAP_STAKES_TECH_GOLD = 300.0           # TechTrapStakes at WoodWorkshop (300G, 8.0h)
TRAP_STAKES_PATCH_COST = (300.0, 30.0)  # 10x TrapStakes (30G+3W each), 0 workers, 0 energy, 4.0h, 1500 total HP
TRAP_STAKES_BUILD_HOURS = 14.0 / 3.5
TRAP_STAKES_PATCH_HP = 1500.0


@dataclass
class EnvStepBatch:
    global_feat: torch.Tensor   # [B, 58] float32
    region_feat: torch.Tensor   # [B, 36, 32] float32
    choke_feat: torch.Tensor    # [B, 64, 18] float32
    choke_edges: torch.Tensor   # [B, 64, 2] int64
    region_valid: torch.Tensor  # [B, 36] bool
    choke_valid: torch.Tensor   # [B, 64] bool
    action_mask: torch.Tensor   # [B, 30] bool
    target_mask: torch.Tensor   # [B, 30, 100] bool
    map_grid: Optional[torch.Tensor] = None  # [B, 12, 32, 32] float32 fog-honest spatial map


class BatchVanillaCoopEnv:
    """Strict-Vanilla-Economy GPU-vectorized simulator with construction/training timers & march delay."""

    def __init__(
        self,
        npz_corpus_path: str | Path,
        batch_size: int = 256,
        device: str | torch.device = "cpu",
        decision_interval_hours: int = 4,
        domain_rand_scale: float = 0.30,
        strictness_level: float = 1.0,
        coop_interference: bool = True,
        encroachment_scale: float = 1.0,
        all_bases_lost_rule: bool = True,
        teammate_pool: Optional[object] = None,
        fixed_ally_persona: Optional[int] = None,
        seed: int = 42,
        spatial_zombie_sim: bool = True,
    ) -> None:
        self.device = torch.device(device)
        self.B = int(batch_size)
        self.dt_decision = max(1, int(decision_interval_hours))
        self.dr_scale = float(domain_rand_scale)
        self.strictness = float(np.clip(strictness_level, 0.0, 1.0))
        self.coop_interference = bool(coop_interference)
        self.encroachment_scale = float(max(0.0, encroachment_scale))
        self.all_bases_lost_rule = bool(all_bases_lost_rule)
        self.teammate_pool = teammate_pool
        self.fixed_ally_persona = fixed_ally_persona
        self.spatial_zombie_sim = bool(spatial_zombie_sim)
        self.gen = torch.Generator(device=self.device)
        self.gen.manual_seed(int(seed))

        with np.load(npz_corpus_path) as raw:
            self.corpus_size = int(raw["meta"].shape[0])
            self.c_meta = torch.tensor(raw["meta"], dtype=torch.float32, device=self.device)
            self.c_cc_regions = torch.tensor(raw["cc_regions"], dtype=torch.long, device=self.device)
            self.c_cc_coords = torch.tensor(raw["cc_coords"], dtype=torch.float32, device=self.device)
            self.c_reg_valid = torch.tensor(raw["region_valid"], dtype=torch.bool, device=self.device)
            self.c_reg_cent = torch.tensor(raw["region_centroids"], dtype=torch.float32, device=self.device)
            self.c_reg_static = torch.tensor(raw["region_static"], dtype=torch.float32, device=self.device)
            self.c_reg_hop = torch.tensor(raw["region_cc_hop_dist"], dtype=torch.float32, device=self.device)
            self.c_reg_zombies = torch.tensor(raw["region_zombies"], dtype=torch.float32, device=self.device)
            self.c_reg_bosses = torch.tensor(raw["region_bosses"], dtype=torch.float32, device=self.device)
            self.c_chk_valid = torch.tensor(raw["choke_valid"], dtype=torch.bool, device=self.device)
            self.c_chk_edges = torch.tensor(raw["choke_edges"], dtype=torch.long, device=self.device)
            self.c_chk_static = torch.tensor(raw["choke_static"], dtype=torch.float32, device=self.device)

            # Optional Stage-B3 OracleBlueprint macro summaries (auto-discovered beside the graph corpus; 0 if absent)
            from .oracle_blueprint import load_corpus_blueprint_summaries
            bp_path = Path(npz_corpus_path).parent / "oracle_blueprints.npz"
            bp_g_np, bp_r_np, _bp_matched = load_corpus_blueprint_summaries(
                bp_path, raw["cc_coords"], raw["cc_regions"], raw["region_centroids"], raw["region_valid"]
            )
        self.c_bp_glob = torch.tensor(bp_g_np, dtype=torch.float32, device=self.device)
        self.c_bp_reg = torch.tensor(bp_r_np, dtype=torch.float32, device=self.device)

        # v14 2D Positioned Zombie Particle + 64x64 Flow-Field + Frontier Sentry Simulator
        if self.spatial_zombie_sim:
            from .spatial_zombie_sim import SpatialZombieSimulator
            self.spatial_sim: Optional[SpatialZombieSimulator] = SpatialZombieSimulator(
                graphs_npz_path=npz_corpus_path,
                batch_size=self.B,
                device=self.device,
                seed=seed,
            )
        else:
            self.spatial_sim = None

        self.btk_weights = torch.tensor(ZOMBIE_BTK_WEIGHTS, dtype=torch.float32, device=self.device)
        self.unit_speeds = torch.tensor(UNIT_SPEED_CELLS_PER_HOUR, dtype=torch.float32, device=self.device)
        self.unit_flood_btk_h = torch.tensor(UNIT_FLOOD_BTK_PER_HOUR, dtype=torch.float32, device=self.device)
        self.unit_elite_btk_h = torch.tensor(UNIT_ELITE_BTK_PER_HOUR, dtype=torch.float32, device=self.device)
        self.unit_eff_hp = torch.tensor(UNIT_EFF_HP, dtype=torch.float32, device=self.device)
        self.unit_venom_f = torch.tensor(UNIT_VENOM_DMG_FACTOR, dtype=torch.float32, device=self.device)
        self.mayor_thresholds = torch.tensor(VANILLA_MAYOR_THRESHOLDS, dtype=torch.float32, device=self.device)
        self.unit_train_h = torch.tensor(
            [UNIT_RANGER_TRAIN_H, UNIT_SOLDIER_TRAIN_H, UNIT_SNIPER_TRAIN_H, UNIT_HEAVY_TRAIN_H],
            dtype=torch.float32,
            device=self.device,
        )
        self.econ_tech_cost_lut = torch.tensor(ECON_TECH_COSTS, dtype=torch.float32, device=self.device)
        self.def_tech_cost_lut = torch.tensor(DEF_TECH_COSTS, dtype=torch.float32, device=self.device)
        self.unit_tech_cost_lut = torch.tensor(UNIT_TECH_COSTS, dtype=torch.float32, device=self.device)

        noise_lut = torch.ones(7, dtype=torch.float32, device=self.device)
        energy_lut = torch.ones(7, dtype=torch.float32, device=self.device)
        speed_lut = torch.ones(7, dtype=torch.float32, device=self.device)
        vis_lut = torch.ones(7, dtype=torch.float32, device=self.device)
        score_lut = torch.ones(7, dtype=torch.float32, device=self.device)
        for tid, spec in VANILLA_THEMES.items():
            noise_lut[tid] = spec.noise_sensitivity_mul
            energy_lut[tid] = spec.energy_need_mul
            speed_lut[tid] = spec.unit_speed_mul
            vis_lut[tid] = 1.10 if tid == 4 else 1.00  # Exact vanilla DS `ZXEntity.WatchRange * 1.1`
            score_lut[tid] = THEME_SCORE_FACTORS.get(tid, 1.0)
        self.theme_noise_lut = noise_lut
        self.theme_energy_lut = energy_lut
        self.theme_speed_lut = speed_lut
        self.theme_vis_lut = vis_lut
        self.theme_score_lut = score_lut

        self.difficulty_scale = 1.0
        self.shaping_gamma: float = 0.995       # Synced with PPO `cfg.gamma` for exact Ng et al. (1999) PBRS invariance
        self.wave_stage_cap: int = 0            # 0 = full match; 1..3 = 3-stage wave curriculum (W2 -> W6 -> Full)
        self.wave_lookahead_prob: float = 0.15  # 15% arenas look 1 stage ahead to eliminate short-horizon myopia
        self.wave_fullmatch_prob: float = 0.50  # 50% arenas stay full-match (Day 80-150) to anchor critic V(s_T)
        self.milestone_shaping: bool = False    # Opt-in potential-based bridge shaping + anti-waste guardrails
        self.pure_outcome_rewards: bool = False # When True, uses exact vanilla official score delta + Ng PBRS bridge!
        self.stage1_econ_focus: bool = False    # Opt-in Stage-1 (Wave 2) pure max-economy boom sprint (true terminal at W2+24h)
        self.econ_focus_stage: int = 0          # 0 = off; 1 = Stage 1 (W2); 2 = Stage 1-2 (W2 + W6 + FM); 3 = 4-Phase (D20 Econ / D50 Expand / D70 Army / 73d+ FM)
        self.stage1_mix_prob: float = 0.0       # Fraction of arenas capped at Stage 1 (W2 / ~D20)
        self.stage2_mix_prob: float = 0.0       # When econ_focus_stage == 3, fraction of arenas capped at Stage 2 (D50 Expand)
        self.stage3_mix_prob: float = 0.0       # When econ_focus_stage == 3, fraction of arenas capped at Stage 3 (D70 Army)
        self.tech_shaping_scale: float = 1.0    # Annealable [1.0 -> 0.0] mid/late tech-transition shaping inside econ_focus_stage >= 2
        self.shaping_alpha: float = 1.0         # Phase-2 PBRS -> Pure Official Score anneal [1.0 = full shaping, 0.0 = 100% pure official score]
        self.midgame_fork_prob: float = 0.0     # Fraction [0..0.5] of FullMatch resets forked from Day 36-54 healthy midgame ring buffer
        self.map_group_size: int = 1            # Per-map parallel group size G (e.g. 4) for GRPO-style intra-seed baseline
        self._mid_pool_cap: int = 256
        self._mid_pool_size: int = 0
        self._mid_pool_cursor: int = 0
        self.midgame_fork_min_hour: int = 864
        self._mid_pool_env: Dict[str, torch.Tensor] = {}
        self._mid_pool_sp: Dict[str, torch.Tensor] = {}
        # v10 3-stage curriculum: skips trivial Wave 1 (~60 BTK) and easy Day 30-40 Wave 3-4 lull (~142-218 BTK)
        # Stage 1 = Wave 2 (~Day 20, 20% prog), Stage 2 = Wave 6 (~Day 52, 54% prog, ~517 BTK), Stage 0/3 = Full Match
        self._stage_wave_counts = (0, 2, 6, 0)
        pre_alloc_keys = set(vars(self).keys())
        self._allocate_state_tensors()
        self.ep_snap_captured = torch.zeros(self.B, dtype=torch.bool, device=self.device)
        self._dyn_tensor_names: List[str] = sorted(
            k for k in (set(vars(self).keys()) - pre_alloc_keys)
            if isinstance(getattr(self, k), torch.Tensor) and k != "ep_snap_captured"
        )
        self._sp_dyn_names: List[str] = (
            [
                "env_grid_n", "p_xy", "p_home_xy", "p_counts", "p_boss_kind", "p_boss_hp",
                "p_reg", "p_state", "p_is_wave", "p_in_reg_pool", "p_dyn_cursor",
                "wave_breach_logged", "last_stray_leak_h", "active_wave_remaining_btk",
                "last_sentry_total", "last_open_frontiers", "last_guarded_frontiers",
                "last_open_width", "recent_breach_alert", "home_housing_ang", "home_cleared_r",
                "tile_safe_32", "reg_safe_frac", "reg_safe_res_frac", "reg_init_btk",
                "roam_weak_next_h", "roam_weak_reps", "roam_med_next_h", "roam_med_reps",
                "crate_xy", "crate_kind", "crate_amt", "crate_reg", "crate_collected",
                "ep_crates_collected",
            ]
            if self.spatial_sim is not None
            else []
        )
        self.reset()

    def set_phase2_options(
        self,
        shaping_alpha: Optional[float] = None,
        midgame_fork_prob: Optional[float] = None,
        map_group_size: Optional[int] = None,
        midgame_fork_min_hour: Optional[int] = None,
    ) -> None:
        """Updates Phase-2 reward annealing (`shaping_alpha`), midgame snapshot forking, and map grouping."""
        if shaping_alpha is not None:
            self.shaping_alpha = float(np.clip(shaping_alpha, 0.0, 1.0))
        if midgame_fork_prob is not None:
            self.midgame_fork_prob = float(np.clip(midgame_fork_prob, 0.0, 1.0))
        if map_group_size is not None:
            self.map_group_size = max(1, int(map_group_size))
        if midgame_fork_min_hour is not None:
            self.midgame_fork_min_hour = max(240, min(1200, int(midgame_fork_min_hour)))

    def _ensure_midgame_pool_allocated(self) -> None:
        if self._mid_pool_env:
            return
        cap = self._mid_pool_cap
        for k in self._dyn_tensor_names:
            src = getattr(self, k)
            self._mid_pool_env[k] = torch.empty((cap, *src.shape[1:]), dtype=src.dtype, device=self.device)
        if self.spatial_sim is not None:
            for k in self._sp_dyn_names:
                src = getattr(self.spatial_sim, k)
                self._mid_pool_sp[k] = torch.empty((cap, *src.shape[1:]), dtype=src.dtype, device=self.device)

    def _capture_midgame_snapshots(self) -> None:
        """Records healthy genuine (non-forked) trajectories (`midgame_fork_min_hour..1296`) into the midgame ring buffer."""
        if self.midgame_fork_prob <= 0.0:
            return
        min_h = int(self.midgame_fork_min_hour)
        min_col = 240.0 if min_h < 720 else 420.0
        qual = (
            (~self.done)
            & (~self.ep_snap_captured)
            & (self.hour >= min_h)
            & (self.hour <= 1296)
            & (self.colonists >= min_col)
            & (self.facility_tier >= 1)
            & (self.colonists_infected < 20.0)
        )
        if not qual.any():
            return
        self._ensure_midgame_pool_allocated()
        q_idx = torch.nonzero(qual, as_tuple=False).squeeze(-1)[:8]
        n_cap = int(q_idx.numel())
        cap = self._mid_pool_cap
        slots = (torch.arange(n_cap, device=self.device) + self._mid_pool_cursor) % cap
        for k in self._dyn_tensor_names:
            self._mid_pool_env[k][slots] = getattr(self, k)[q_idx]
        if self.spatial_sim is not None:
            for k in self._sp_dyn_names:
                self._mid_pool_sp[k][slots] = getattr(self.spatial_sim, k)[q_idx]
        self.ep_snap_captured[q_idx] = True
        self._mid_pool_cursor = (self._mid_pool_cursor + n_cap) % cap
        self._mid_pool_size = min(cap, self._mid_pool_size + n_cap)

    def _try_fork_from_midgame_pool(self, idx: torch.Tensor) -> None:
        """Restores a fraction of newly reset FullMatch arenas from the midgame snapshot pool."""
        if self.midgame_fork_prob <= 0.0 or self._mid_pool_size < 16 or idx.numel() == 0:
            return
        is_fm = (self.ep_phase_cap[idx] == 0) & (self.ep_target_waves[idx] == 0)
        if not is_fm.any():
            return
        fm_idx = idx[is_fm]
        u = torch.rand((fm_idx.numel(),), generator=self.gen, device=self.device)
        pick_m = u < self.midgame_fork_prob
        if not pick_m.any():
            return
        fork_idx = fm_idx[pick_m]
        nf = int(fork_idx.numel())
        pool_slots = torch.randint(0, self._mid_pool_size, (nf,), generator=self.gen, device=self.device)
        for k in self._dyn_tensor_names:
            getattr(self, k)[fork_idx] = self._mid_pool_env[k][pool_slots]
        if self.spatial_sim is not None:
            for k in self._sp_dyn_names:
                getattr(self.spatial_sim, k)[fork_idx] = self._mid_pool_sp[k][pool_slots]
        # Force clean FullMatch continuation & mark `ep_snap_captured=True` to prevent pool inbreeding!
        self.done[fork_idx] = False
        self.won[fork_idx] = False
        self.truncated[fork_idx] = False
        self.ep_phase_cap[fork_idx] = 0
        self.ep_target_waves[fork_idx] = 0
        self.stage_clear_hour[fork_idx] = 99999
        self.ep_snap_captured[fork_idx] = True
        self.prev_potential[fork_idx] = self._compute_shaping_potential()[fork_idx]
        self.prev_raw_score[fork_idx] = self._compute_rl_official_raw_score()[fork_idx]
        self.prev_s1_econ[fork_idx] = self._compute_stage1_econ_score()[fork_idx]

    def set_curriculum_difficulty(self, scale: float, strictness: Optional[float] = None) -> None:
        self.difficulty_scale = float(np.clip(scale, 0.30, 1.35))
        if strictness is not None:
            self.strictness = float(np.clip(strictness, 0.0, 1.0))

    def set_wave_stage(
        self,
        stage: int,
        lookahead_prob: float = 0.15,
        fullmatch_prob: float = 0.50,
        milestone_shaping: bool = True,
        pure_outcome_rewards: bool = False,
        stage1_econ_focus: bool = False,
        econ_focus_stage: Optional[int] = None,
        stage1_mix_prob: float = 0.0,
        stage2_mix_prob: float = 0.0,
        stage3_mix_prob: float = 0.0,
        tech_shaping_scale: Optional[float] = None,
    ) -> None:
        """Configures wave/phase curriculum (1=D20, 2=D50/W6, 3=D70 Army or 4-phase parallel mix, 0=full match)."""
        self.wave_stage_cap = int(np.clip(stage, 0, 3))
        self.wave_lookahead_prob = float(np.clip(lookahead_prob, 0.0, 0.50))
        self.wave_fullmatch_prob = float(np.clip(fullmatch_prob, 0.0, 1.0))
        self.stage1_mix_prob = float(np.clip(stage1_mix_prob, 0.0, 0.80))
        self.stage2_mix_prob = float(np.clip(stage2_mix_prob, 0.0, 0.80))
        self.stage3_mix_prob = float(np.clip(stage3_mix_prob, 0.0, 0.80))
        if tech_shaping_scale is not None:
            self.tech_shaping_scale = float(np.clip(tech_shaping_scale, 0.0, 2.0))
        self.milestone_shaping = bool(milestone_shaping)
        self.pure_outcome_rewards = bool(pure_outcome_rewards)
        if econ_focus_stage is not None:
            self.econ_focus_stage = int(np.clip(econ_focus_stage, 0, 3))
        else:
            self.econ_focus_stage = 1 if stage1_econ_focus else 0
        self.stage1_econ_focus = self.econ_focus_stage >= 1

    def _allocate_state_tensors(self) -> None:
        B = self.B
        dev = self.device
        self.map_idx = torch.zeros(B, dtype=torch.long, device=dev)
        self.ai_slot = torch.ones(B, dtype=torch.long, device=dev)
        self.ally_slot = torch.zeros(B, dtype=torch.long, device=dev)
        self.home_reg = torch.zeros(B, dtype=torch.long, device=dev)
        self.ally_reg = torch.zeros(B, dtype=torch.long, device=dev)

        self.hour = torch.zeros(B, dtype=torch.long, device=dev)
        self.settle_accum_h = torch.zeros(B, dtype=torch.float32, device=dev)
        self.max_hours = torch.full((B,), 1920, dtype=torch.long, device=dev)
        self.done = torch.zeros(B, dtype=torch.bool, device=dev)
        self.won = torch.zeros(B, dtype=torch.bool, device=dev)
        self.truncated = torch.zeros(B, dtype=torch.bool, device=dev)

        self.noise_mul = torch.ones(B, dtype=torch.float32, device=dev)
        self.energy_mul = torch.ones(B, dtype=torch.float32, device=dev)
        self.unit_speed_mul = torch.ones(B, dtype=torch.float32, device=dev)
        self.vis_mul = torch.ones(B, dtype=torch.float32, device=dev)
        self.theme_score_mul = torch.ones(B, dtype=torch.float32, device=dev)
        self.base_pop_factor = torch.ones(B, dtype=torch.float32, device=dev)
        self.pop_scale = torch.ones(B, dtype=torch.float32, device=dev)
        self.dur_scale = torch.ones(B, dtype=torch.float32, device=dev)
        self.score_factor = torch.ones(B, dtype=torch.float32, device=dev)

        # Exact Vanilla Economy Ledger: [Gold, Wood, Stone, Iron, Oil]
        self.stock = torch.zeros((B, 5), dtype=torch.float32, device=dev)
        self.housing_gold_8h = torch.zeros(B, dtype=torch.float32, device=dev)
        self.building_upkeep_8h = torch.zeros(B, dtype=torch.float32, device=dev)
        self.building_wood_upkeep_8h = torch.zeros(B, dtype=torch.float32, device=dev)
        self.res_income_8h = torch.zeros((B, 4), dtype=torch.float32, device=dev)  # [Wood, Stone, Iron, Oil]
        self.storage_cap = torch.full((B,), CC_BASE_STORAGE, dtype=torch.float32, device=dev)
        self.gold_cap = torch.full((B,), CC_BASE_STORAGE * GOLD_PER_STORAGE, dtype=torch.float32, device=dev)
        self.colonists = torch.zeros(B, dtype=torch.float32, device=dev)
        self.peak_colonists = torch.zeros(B, dtype=torch.float32, device=dev)
        self.workers_free = torch.zeros(B, dtype=torch.float32, device=dev)
        self.food_free = torch.zeros(B, dtype=torch.float32, device=dev)
        self.energy_free = torch.zeros(B, dtype=torch.float32, device=dev)

        # Construction & Research 12-slot Countdown Queue
        self.q_rem_h = torch.zeros((B, BUILD_QUEUE_SLOTS), dtype=torch.float32, device=dev)
        self.q_kind = torch.zeros((B, BUILD_QUEUE_SLOTS), dtype=torch.long, device=dev)
        self.q_tgt = torch.zeros((B, BUILD_QUEUE_SLOTS), dtype=torch.long, device=dev)
        self.q_val1 = torch.zeros((B, BUILD_QUEUE_SLOTS), dtype=torch.float32, device=dev)
        self.q_val2 = torch.zeros((B, BUILD_QUEUE_SLOTS), dtype=torch.float32, device=dev)
        self.q_upkeep_g = torch.zeros((B, BUILD_QUEUE_SLOTS), dtype=torch.float32, device=dev)
        self.q_upkeep_w = torch.zeros((B, BUILD_QUEUE_SLOTS), dtype=torch.float32, device=dev)
        self.q_meta = torch.zeros((B, BUILD_QUEUE_SLOTS), dtype=torch.float32, device=dev)

        # Sequential Barracks/EngineeringCenter Training Queue: [Rangers, Soldiers, Snipers, HeavyAOE]
        self.train_queued = torch.zeros((B, 4), dtype=torch.float32, device=dev)
        self.train_prog_h = torch.zeros((B, 4), dtype=torch.float32, device=dev)

        self.facility_tier = torch.zeros(B, dtype=torch.long, device=dev)
        self.facility_pending = torch.zeros(B, dtype=torch.bool, device=dev)
        self.facility_paused = torch.zeros(B, dtype=torch.bool, device=dev)
        self.pause_toggle_cd_h = torch.zeros(B, dtype=torch.float32, device=dev)
        self.paused_upkeep_8h = torch.zeros(B, dtype=torch.float32, device=dev)
        self.consec_instant_steps = torch.zeros(B, dtype=torch.long, device=dev)
        self.foundry_tech_done = torch.zeros(B, dtype=torch.bool, device=dev)
        self.oil_tech_done = torch.zeros(B, dtype=torch.bool, device=dev)
        self.lookout_tech_done = torch.zeros(B, dtype=torch.bool, device=dev)
        self.trap_tech_done = torch.zeros(B, dtype=torch.bool, device=dev)
        self.warehouse_count = torch.zeros(B, dtype=torch.float32, device=dev)
        self.market_built = torch.zeros(B, dtype=torch.bool, device=dev)
        self.bank_built = torch.zeros(B, dtype=torch.bool, device=dev)
        self.gold_mine_income_8h = torch.zeros(B, dtype=torch.float32, device=dev)
        self.econ_tech = torch.zeros(B, dtype=torch.long, device=dev)
        self.def_tech = torch.zeros(B, dtype=torch.long, device=dev)
        self.unit_tech = torch.zeros(B, dtype=torch.long, device=dev)
        self.coop_tech = torch.zeros(B, dtype=torch.long, device=dev)
        self.tech_researching = torch.zeros(B, dtype=torch.bool, device=dev)
        self.barracks_count = torch.zeros(B, dtype=torch.float32, device=dev)
        self.eng_center_count = torch.zeros(B, dtype=torch.float32, device=dev)
        self.mayor_pending = torch.zeros(B, dtype=torch.bool, device=dev)
        self.mayor_stage = torch.zeros(B, dtype=torch.long, device=dev)
        self.next_mayor_col = torch.full((B,), 30.0, dtype=torch.float32, device=dev)
        self.sniper_speed_bonus = torch.zeros(B, dtype=torch.float32, device=dev)
        self.tower_aoe_bonus = torch.ones(B, dtype=torch.float32, device=dev)

        # Mobile Army, Multi-Squad (`K_SQUADS=6`) & Geodesic March State
        self.army = torch.zeros((B, 4), dtype=torch.float32, device=dev)
        self.sq_reg = torch.full((B, K_SQUADS), -1, dtype=torch.long, device=dev)
        self.sq_units = torch.zeros((B, K_SQUADS, 4), dtype=torch.float32, device=dev)
        self.sq_transit_h = torch.zeros((B, K_SQUADS), dtype=torch.float32, device=dev)
        self.squad_loc_reg = torch.zeros(B, dtype=torch.long, device=dev)
        self.squad_transit_h = torch.zeros(B, dtype=torch.float32, device=dev)
        self.active_clear_reg = torch.full((B,), -1, dtype=torch.long, device=dev)
        self.garrisoned_chk = torch.full((B,), -1, dtype=torch.long, device=dev)
        self.last_garrison_h = torch.full((B,), -100, dtype=torch.long, device=dev)
        self.last_scout_h = torch.full((B,), -100, dtype=torch.long, device=dev)
        self.last_retreat_h = torch.full((B,), -100, dtype=torch.long, device=dev)
        self.ally_next_act_h = torch.full((B,), 8, dtype=torch.long, device=dev)
        self._ally_batch_tick: int = 0

        # Official Vanilla Score Tracking & Potential Shaping
        self.killed_btk = torch.zeros(B, dtype=torch.float32, device=dev)
        self.colonists_infected = torch.zeros(B, dtype=torch.float32, device=dev)
        self.units_lost = torch.zeros(B, dtype=torch.float32, device=dev)
        self.ally_saves = torch.zeros(B, dtype=torch.float32, device=dev)
        self.prev_potential = torch.zeros(B, dtype=torch.float32, device=dev)
        self.prev_raw_score = torch.zeros(B, dtype=torch.float32, device=dev)
        self.prev_s1_econ = torch.zeros(B, dtype=torch.float32, device=dev)
        self.last_s1_econ = torch.zeros(B, dtype=torch.float32, device=dev)
        self.last_vanilla_score = torch.zeros(B, dtype=torch.float32, device=dev)

        # Ally, Co-op Interference & `AllBasesLost` Triage State
        self.has_ally_cc = torch.zeros(B, dtype=torch.bool, device=dev)
        self.ally_persona = torch.zeros(B, dtype=torch.long, device=dev)
        self.ally_cc_hp = torch.ones(B, dtype=torch.float32, device=dev)
        self.ally_exiled = torch.zeros(B, dtype=torch.bool, device=dev)
        self.ally_revived_need_grant = torch.zeros(B, dtype=torch.bool, device=dev)
        self.ally_revivals = torch.zeros(B, dtype=torch.float32, device=dev)
        self.ally_pressure = torch.zeros(B, dtype=torch.float32, device=dev)
        self.ally_threat_btk = torch.zeros(B, dtype=torch.float32, device=dev)
        self.ally_colonists = torch.zeros(B, dtype=torch.float32, device=dev)
        self.ally_def_btk = torch.zeros(B, dtype=torch.float32, device=dev)
        self.ally_army_btk = torch.zeros(B, dtype=torch.float32, device=dev)
        self.ally_corridor_chk = torch.zeros(B, dtype=torch.long, device=dev)
        self.ally_ping_choke = torch.full((B,), -1, dtype=torch.long, device=dev)
        self.wonder_progress = torch.zeros(B, dtype=torch.float32, device=dev)
        self.telescope_done = torch.zeros(B, dtype=torch.bool, device=dev)
        self.cc_hp = torch.ones(B, dtype=torch.float32, device=dev)

        # Spatial Tensors
        self.reg_valid = torch.zeros((B, MAX_REGIONS), dtype=torch.bool, device=dev)
        self.reg_static = torch.zeros((B, MAX_REGIONS, 12), dtype=torch.float32, device=dev)
        self.reg_cent = torch.zeros((B, MAX_REGIONS, 2), dtype=torch.float32, device=dev)
        self.reg_dist_self = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_dist_ally = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_adj = torch.zeros((B, MAX_REGIONS, MAX_REGIONS), dtype=torch.bool, device=dev)
        self.reg_dist_sq = torch.zeros((B, MAX_REGIONS, MAX_REGIONS), dtype=torch.float32, device=dev)

        self.reg_explored = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_power_cov = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.home_wood_needs_tesla = torch.zeros(B, dtype=torch.bool, device=dev)
        self.home_stone_needs_tesla = torch.zeros(B, dtype=torch.bool, device=dev)
        self.home_iron_needs_tesla = torch.zeros(B, dtype=torch.bool, device=dev)
        self.reg_controlled = torch.zeros((B, MAX_REGIONS), dtype=torch.bool, device=dev)
        self.reg_safe_frac = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_safe_res_frac = torch.zeros((B, MAX_REGIONS, 5), dtype=torch.float32, device=dev)
        self.reg_ally_owned = torch.zeros((B, MAX_REGIONS), dtype=torch.bool, device=dev)
        self.reg_human_voronoi = torch.zeros((B, MAX_REGIONS), dtype=torch.bool, device=dev)
        self.reg_ally_house_grab = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_ally_mine_grab = torch.zeros((B, MAX_REGIONS, 3), dtype=torch.float32, device=dev)  # [stone, iron, oil]
        self.reg_staleness = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_noise = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)

        self.reg_houses = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_tents = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_cottages = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_stonehouses = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_wood_built = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_food_built = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_stone_built = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_iron_built = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_gold_built = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_oil_built = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_mills = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_wood_paused = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_paused_wood_y8h = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_quarry_paused = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_paused_stone_y8h = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_paused_iron_y8h = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_paused_gold_y8h = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_oil_paused = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)

        self.reg_zombies = torch.zeros((B, MAX_REGIONS, 6), dtype=torch.float32, device=dev)
        self.reg_doom_pool = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_doom_hp = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_mutants = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        self.reg_giants = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)

        self.chk_valid = torch.zeros((B, MAX_CHOKEPOINTS), dtype=torch.bool, device=dev)
        self.chk_edges = torch.zeros((B, MAX_CHOKEPOINTS, 2), dtype=torch.long, device=dev)
        self.chk_static = torch.zeros((B, MAX_CHOKEPOINTS, 6), dtype=torch.float32, device=dev)
        self.chk_wall_tier = torch.zeros((B, MAX_CHOKEPOINTS), dtype=torch.float32, device=dev)
        self.chk_wall_hp = torch.zeros((B, MAX_CHOKEPOINTS), dtype=torch.float32, device=dev)
        self.chk_wall_max_hp = torch.ones((B, MAX_CHOKEPOINTS), dtype=torch.float32, device=dev)
        self.chk_single_dps = torch.zeros((B, MAX_CHOKEPOINTS), dtype=torch.float32, device=dev)
        self.chk_aoe_dps = torch.zeros((B, MAX_CHOKEPOINTS), dtype=torch.float32, device=dev)
        self.chk_trap_hp = torch.zeros((B, MAX_CHOKEPOINTS), dtype=torch.float32, device=dev)
        self.chk_wt_cnt = torch.zeros((B, MAX_CHOKEPOINTS), dtype=torch.float32, device=dev)

        self.next_wave_hour = torch.full((B,), 260, dtype=torch.long, device=dev)
        self.last_wave_hour = torch.full((B,), -999, dtype=torch.long, device=dev)
        self.wave_index = torch.zeros(B, dtype=torch.long, device=dev)
        self.wave_angle = torch.zeros(B, dtype=torch.float32, device=dev)
        self.active_wave_angle = torch.zeros(B, dtype=torch.float32, device=dev)
        self.ep_target_waves = torch.zeros(B, dtype=torch.long, device=dev)
        self.ep_phase_cap = torch.zeros(B, dtype=torch.long, device=dev)
        self.stage_clear_hour = torch.full((B,), 99999, dtype=torch.long, device=dev)
        self.stage_milestone_hwm = torch.zeros(B, dtype=torch.float32, device=dev)
        # v12 wave-defense & stray sneak-attack episode telemetry
        self.ep_stray_leaks = torch.zeros(B, dtype=torch.float32, device=dev)
        self.ep_stray_lost_col = torch.zeros(B, dtype=torch.float32, device=dev)
        self.ep_waves_faced = torch.zeros(B, dtype=torch.float32, device=dev)
        self.ep_waves_walled = torch.zeros(B, dtype=torch.float32, device=dev)
        self.ep_waves_garrisoned = torch.zeros(B, dtype=torch.float32, device=dev)
        self.ep_waves_breached = torch.zeros(B, dtype=torch.float32, device=dev)

    def _net_gold_8h(self, sub: Optional[torch.Tensor] = None) -> torch.Tensor:
        if sub is None:
            bank_mul = torch.where(self.bank_built, BANK_EFF_GOLD_MUL, 1.0)
            wh_mul = torch.where(self.warehouse_count >= 1.0, WAREHOUSE_EFF_RES_MUL, 1.0)
            unit_up = (
                self.army[:, 0] * 1.0
                + self.army[:, 1] * 3.0
                + self.army[:, 2] * 5.0
                + self.army[:, 3] * 16.0
            )
            return CC_GOLD_INCOME_8H + self.housing_gold_8h * bank_mul + self.gold_mine_income_8h * wh_mul - self.building_upkeep_8h - unit_up
        bank_mul = torch.where(self.bank_built[sub], BANK_EFF_GOLD_MUL, 1.0)
        wh_mul = torch.where(self.warehouse_count[sub] >= 1.0, WAREHOUSE_EFF_RES_MUL, 1.0)
        unit_up = (
            self.army[sub, 0] * 1.0
            + self.army[sub, 1] * 3.0
            + self.army[sub, 2] * 5.0
            + self.army[sub, 3] * 16.0
        )
        return CC_GOLD_INCOME_8H + self.housing_gold_8h[sub] * bank_mul + self.gold_mine_income_8h[sub] * wh_mul - self.building_upkeep_8h[sub] - unit_up

    @staticmethod
    def _compute_vanilla_score_factor(
        theme_sf: torch.Tensor, f_pop: torch.Tensor, f_dur: torch.Tensor
    ) -> torch.Tensor:
        """Exact decompiled `ZX.GameSystems.ZXRandomLevelParams.ScoreFactor` with piecewise rounding."""
        fp = f_pop.clamp(min=0.1)
        fd = f_dur.clamp(min=0.1)
        pop_quad = torch.where(
            fp > 1.0,
            torch.where(fp > 1.2, 0.91 * fp * fp - 1.0, fp * fp - 1.0),
            torch.zeros_like(fp),
        )
        n_pop = (0.3 + (fp - 0.5) / 0.7 + pop_quad).clamp(min=0.1)
        dur_quad = torch.where(fd < 1.0, 1.0 / (fd * fd) - 1.0, torch.zeros_like(fd))
        n_dur = (0.3 + (1.5 - fd) / 0.7 + dur_quad).clamp(min=0.1)
        raw = n_pop * n_dur * theme_sf
        raw = torch.where((raw - 0.09).abs() < 1e-6, torch.full_like(raw, 0.10), raw).clamp(min=0.01)
        return torch.where(
            raw >= 1.0,
            torch.round(raw * 10.0) / 10.0,
            torch.where(
                raw >= 0.5,
                torch.round(raw * 20.0) / 20.0,
                torch.where(raw >= 0.1, torch.round(raw * 50.0) / 50.0, torch.round(raw * 100.0) / 100.0),
            ),
        )

    def _compute_rl_official_raw_score(self) -> torch.Tensor:
        """Pre-`ScoreFactor` official TAB survival score used for telescoping RL reward deltas.

        Matches decompiled `ZXRandomLevelParams.#=zCq2AD_K7Ea9p` verbatim on full-match victory
        (`+10,000` base + `+0..5,000` low-infection + `+0..5,000` low-casualty + `0.5*colonists`
        + `0.1*kills` + `+1,000` Great Telescope). During play and on defeat, uses surviving
        `colonists` (NOT `peak_colonists`) and caps ongoing infection deduction at 50% of
        `surv_pts` so running score stays `>= 500 * prog` (mathematically blocking early suicide).
        """
        surv_prog = (self.hour.float() / self.max_hours.float().clamp(min=1.0)).clamp(0.0, 1.0)
        # Convert weighted BTK kills back to approximate zombie headcount (`mean BTK/zombie ~= 1.5`)
        est_kills = self.killed_btk * 0.67
        wonder_pts = torch.where(self.telescope_done, torch.full_like(surv_prog, 1000.0), torch.zeros_like(surv_prog))

        surv_pts = 1000.0 * surv_prog
        # Authentic official TAB infection penalty: -10 pts per infected colonist (matching victory card
        # `win_base * 10`), zeroing surviving colonists on CC collapse, while preserving a 20% `surv_pts`
        # anti-suicide floor so surviving to late game ALWAYS beats early-suicide / zero-tent turtling!
        eff_col = torch.where(self.done & (~self.won), torch.zeros_like(self.colonists), self.colonists.clamp(min=0.0))
        inf_cap = 0.80 * surv_pts + 0.5 * eff_col
        inf_ded = torch.minimum(inf_cap, 10.0 * self.colonists_infected.clamp(min=0.0))
        running = (surv_pts - inf_ded) + 0.5 * eff_col + 0.1 * est_kills + wonder_pts

        win_base = (
            1000.0
            + (500.0 - self.colonists_infected.clamp(min=0.0)).clamp(min=0.0)
            + (500.0 - self.units_lost.clamp(min=0.0)).clamp(min=0.0)
            + self.colonists.clamp(min=0.0) / 20.0
            + est_kills / 100.0
        )
        win_raw = win_base * 10.0 + wonder_pts
        is_stage_sub = (self.ep_target_waves > 0) | (self.ep_phase_cap > 0)
        is_full_win = self.won & (~self.truncated) & (~is_stage_sub)
        return torch.where(is_full_win, win_raw, running)

    def compute_official_vanilla_score(self) -> torch.Tensor:
        """Exact decompiled TAB Survival Score Card (`ZXRandomLevelParams.#=zCq2AD_K7Ea9p`)."""
        surv_prog = (self.hour.float() / self.max_hours.float().clamp(min=1.0)).clamp(0.0, 1.0)
        est_kills = self.killed_btk * 0.67
        wonder_pts = torch.where(self.telescope_done, torch.full_like(surv_prog, 1000.0), torch.zeros_like(surv_prog))
        is_full_win = self.won & (~self.truncated)
        base = torch.where(
            is_full_win,
            1000.0
            + (500.0 - self.colonists_infected.clamp(min=0.0)).clamp(min=0.0)
            + (500.0 - self.units_lost.clamp(min=0.0)).clamp(min=0.0),
            surv_prog * 100.0,
        )
        col_term = torch.where(is_full_win, self.colonists.clamp(min=0.0), self.peak_colonists.clamp(min=0.0)) / 20.0
        raw_pts = (base + col_term + est_kills / 100.0) * 10.0 + wonder_pts
        return torch.round(self.score_factor * raw_pts)

    def _econ_gold_8h(self) -> torch.Tensor:
        """Pre-unit-upkeep economic gold income per tick (so training army never double-penalizes econ pace).

        Includes `paused_upkeep_8h` so temporarily pausing a Workshop/Quarry/Sawmill cannot be farmed for fake
        PBRS shaping spikes (while actual 8h `_net_gold_8h` settlement still saves real gold upkeep 1:1 with vanilla!).
        """
        bank_mul = torch.where(self.bank_built, BANK_EFF_GOLD_MUL, 1.0)
        wh_mul = torch.where(self.warehouse_count >= 1.0, WAREHOUSE_EFF_RES_MUL, 1.0)
        return (
            CC_GOLD_INCOME_8H
            + self.housing_gold_8h * bank_mul
            + self.gold_mine_income_8h * wh_mul
            - (self.building_upkeep_8h + self.paused_upkeep_8h)
        )

    def _army_and_defense_value(self) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        """Unit-type-neutral gold-equivalent capital of alive army, fixed defenses & military tech infra.

        Derived strictly from vanilla ZXRules costs + Market midpoint rates (W=10G, S=15G, I=20G, O=25G):
        - Army: Ranger=140G, Soldier=280G, Sniper=360G, Heavy=1300G (queued paid units counted at 0.85x).
        - Infra: WoodWorkshop=900G, StoneWorkshop=+2000G, Foundry=+5050G (incl. paid non-cancellable pending),
          OilPlatform=1900G, Barracks/EngCenter=950G, unit_tech (700/1100G), def_tech (500/900/1300G).
          Bridges the ~20-day `Foundry -> OilPlatform -> Heavy` capital lag without favoring any unit class.
        """
        eff_army = self.army.clamp(min=0.0) + 0.85 * self.train_queued.clamp(min=0.0)
        army_val = (
            eff_army[:, 0] * 140.0
            + eff_army[:, 1] * 280.0
            + eff_army[:, 2] * 360.0
            + eff_army[:, 3] * 1300.0
        )
        def_val = (
            self.chk_wall_tier.sum(dim=1) * 250.0
            + self.chk_aoe_dps.sum(dim=1) * 35.0
            + self.chk_single_dps.sum(dim=1) * 55.0
        )

        ft = self.facility_tier
        z = torch.zeros_like(army_val)
        fac_done = torch.where(ft >= 3, 7950.0, torch.where(ft == 2, 2900.0, torch.where(ft == 1, 900.0, 0.0)))
        fac_pend = torch.where(
            self.facility_pending,
            torch.where(ft == 2, 5050.0, torch.where(ft == 1, 2000.0, torch.where(ft == 0, 900.0, 0.0))),
            z,
        )
        q_act = self.q_rem_h > 0.0
        rax_q_std = (q_act & (self.q_kind == Q_BARRACKS) & (self.q_val1 < 1.5)).float().sum(dim=1)
        eng_q = (q_act & (self.q_kind == Q_BARRACKS) & (self.q_val1 >= 1.5)).float().sum(dim=1)
        # Only bridge capital lag for the 1st SoldiersCenter (450G) and EngineeringCenter (3000G):
        # additional Barracks (#2..#4) must justify themselves strictly via actual trained units & survival!
        rax_val = (
            (self.barracks_count + rax_q_std).clamp(max=1.0) * 450.0
            + (self.eng_center_count + eng_q).clamp(max=2.0) * 3000.0
        )
        oil_val = self.reg_oil_built.sum(dim=1).clamp(max=16.0) * 1900.0

        ut = self.unit_tech
        ut_done = torch.where(ut >= 3, 4700.0, torch.where(ut == 2, 2700.0, torch.where(ut == 1, 700.0, 0.0)))
        ut_pend = torch.where((q_act & (self.q_kind == Q_UNIT_TECH)).any(dim=1), torch.where(ut == 0, 700.0, 2000.0), z)
        dt = self.def_tech
        dt_done = torch.where(dt >= 3, 5100.0, torch.where(dt == 2, 2100.0, torch.where(dt == 1, 700.0, 0.0)))
        dt_pend = torch.where((q_act & (self.q_kind == Q_DEF_TECH)).any(dim=1), torch.where(dt == 0, 700.0, torch.where(dt == 1, 1400.0, 3000.0)), z)
        infra_val = fac_done + fac_pend + rax_val + oil_val + ut_done + ut_pend + dt_done + dt_pend
        return army_val, def_val, infra_val

    def _compute_stage1_econ_score(self) -> torch.Tensor:
        """Duration-normalized real Stage-1 (W2) or Stage-2 (W6) economic scale score.

        - `econ_focus_stage <= 1`: exact Stage-1 (Wave 2, ~Day 20) formula for 1:1 comparability.
        - `econ_focus_stage == 2`: includes full facility tier (`<=6`, StoneWorkshop/WareHouse/Foundry/Market/Bank),
          `econ_tech <= 4`, iron/oil income, and barracks readiness, normalized per target stage (`1000` for W2,
          `2600` for W6/full-match). Strictly reversible when colonists/houses are lost to infection.
        """
        col = self.colonists.clamp(min=0.0)
        eg = (self._econ_gold_8h() - CC_GOLD_INCOME_8H).clamp(min=0.0)
        if self.econ_focus_stage >= 3:
            # v14j 4-Phase Parallel Curriculum (D20 Econ -> D50 Expand/Resources -> D70 Total Fighting Army -> D73+ Final Swarm):
            # All 3 sub-potentials are strictly non-negative, reversible, and capped against infinite spam!
            # v24.4 0h Semi-MDP Queue-Credit Symmetry: credit 75% of paid in-flight housing, iron/oil, EngCenter,
            # unit training, and turret construction directly onto the 0h action that placed the order (strictly
            # reversible potential; remaining 25% lands on completion, eliminating Wait_SaveGold credit theft!).
            q_act_s = self.q_rem_h > 0.0
            has_et_q = (q_act_s & (self.q_kind == Q_ECON_TECH)).any(dim=1).float()
            has_dt_q = (q_act_s & (self.q_kind == Q_DEF_TECH)).any(dim=1).float()
            has_ut_q = (q_act_s & (self.q_kind == Q_UNIT_TECH)).any(dim=1).float()
            qh_m = q_act_s & (self.q_kind == Q_HOUSING)
            if qh_m.any():
                qmc = self.q_val2
                qcnt = torch.where(qh_m, self.q_val1, torch.zeros_like(self.q_val1))
                is_new_stn = qmc >= 12.5
                is_upg_stn = (qmc >= 2.5) & (qmc < 5.0)
                is_new_cot = (qmc >= 10.0) & (qmc < 12.5)
                is_upg_cot = (qmc >= 1.5) & (qmc < 2.5)
                q_col_per = torch.where(
                    is_new_stn,
                    STONEHOUSE_COLONISTS,
                    torch.where(is_upg_stn | is_new_cot, COTTAGE_COLONISTS, TENT_COLONISTS),
                )
                q_g_per = torch.where(
                    is_new_stn,
                    STONEHOUSE_GOLD_8H,
                    torch.where(
                        is_upg_stn,
                        STONEHOUSE_GOLD_8H - COTTAGE_GOLD_8H,
                        torch.where(
                            is_new_cot,
                            COTTAGE_GOLD_8H,
                            torch.where(is_upg_cot, COTTAGE_GOLD_8H - TENT_GOLD_8H, TENT_GOLD_8H),
                        ),
                    ),
                )
                pend_col = (qcnt * q_col_per).sum(dim=1)
                bank_mul_s = torch.where(self.bank_built, BANK_EFF_GOLD_MUL, 1.0)
                pend_eg = (qcnt * q_g_per).sum(dim=1) * bank_mul_s
            else:
                pend_col = torch.zeros_like(col)
                pend_eg = torch.zeros_like(eg)
            eff_col = (col + 0.75 * pend_col).clamp(max=1800.0)
            eff_eg = (eg + 0.75 * pend_eg).clamp(max=2400.0)
            paused_ext_cnt = (self.reg_wood_paused + self.reg_quarry_paused + self.reg_oil_paused).sum(dim=1).clamp(max=4.0)
            eff_fac = (
                self.facility_tier.float()
                - 0.25 * paused_ext_cnt
                + self.market_built.float()
                + self.bank_built.float()
                + self.warehouse_count.clamp(max=1.0)
                + 0.80 * self.facility_pending.float()
            ).clamp(min=0.0, max=6.0)
            eff_et = (self.econ_tech.float() + 0.80 * has_et_q).clamp(max=4.0)
            eff_dt = (self.def_tech.float() + 0.80 * has_dt_q).clamp(max=3.0)
            eff_ut = (self.unit_tech.float() + 0.80 * has_ut_q).clamp(max=3.0)
            pend_iron = torch.where(q_act_s & (self.q_kind == Q_IRON), self.q_val1, torch.zeros_like(self.q_val1)).sum(dim=1)
            pend_oil = torch.where(q_act_s & (self.q_kind == Q_OIL), self.q_val1, torch.zeros_like(self.q_val1)).sum(dim=1)
            pend_eng = (q_act_s & (self.q_kind == Q_BARRACKS) & (self.q_val1 >= 1.5)).float().sum(dim=1)
            eff_iron = (self.res_income_8h[:, 2] + 0.75 * pend_iron).clamp(max=28.0)
            eff_oil = (self.res_income_8h[:, 3] + 0.75 * pend_oil).clamp(max=24.0)
            eff_eng = (self.eng_center_count + 0.75 * pend_eng).clamp(max=2.0)
            ts = float(self.tech_shaping_scale)

            # Phase 1 (D0-D20): Clean early economic engine + smooth early perimeter clearing progress (`area_ctrl`)
            area_ctrl = self.reg_safe_frac.sum(dim=1)
            p1_econ = (
                eff_col * 1.15
                + eff_eg * 1.00
                + eff_fac * 150.0
                + eff_et * 95.0
                + (area_ctrl - 0.6).clamp(0.0, 4.0) * 140.0
            )
            # Phase 2 (D20-D50): Progressive 2D map expansion, clearing kills & capped strategic Iron/Oil/Foundry readiness
            p2_expand = (
                (area_ctrl - 1.0).clamp(0.0, 12.0) * 340.0
                + (self.killed_btk * 0.22).clamp(max=2200.0)
                + eff_iron * 16.0
                + eff_oil * 24.0
                + ts * (eff_dt * 240.0 + eff_ut * 280.0 + eff_eng * 240.0)
            )
            # Phase 3 (D50-D70): Quality-weighted total fighting army value + expansion-friendly perimeter doctrine!
            # Peacetime midgame rewards absolute capped outer outposts (so expanding 2 -> 6 frontier chokes NEVER
            # penalizes `perim_seal_val`!); full stone-wall sealing ramps ONLY in the final 15 days (`prog >= 0.65`)!
            eff_arm = self.army.clamp(min=0.0) + 0.75 * self.train_queued.clamp(min=0.0)
            army_combat_val = (
                eff_arm[:, 0].clamp(max=60.0) * 4.0
                + eff_arm[:, 1].clamp(max=40.0) * 7.0
                + eff_arm[:, 2].clamp(max=180.0) * 18.0
                + eff_arm[:, 3].clamp(max=40.0) * 85.0
            )
            prog_s = (self.hour.float() / self.max_hours.float().clamp(min=1.0)).clamp(0.0, 1.0)
            late_seal_w = ((prog_s - 0.65) / 0.15).clamp(0.0, 1.0)
            q_tur_m = q_act_s & ((self.q_kind == Q_FORTIFY_CHK) | (self.q_kind == Q_OUTPOST_CHK))
            pend_sng = torch.where(q_tur_m, self.q_val2.clamp(min=0.0), torch.zeros_like(self.q_val2)).sum(dim=1)
            pend_aoe = torch.where(q_tur_m, self.q_val1.clamp(min=0.0), torch.zeros_like(self.q_val1)).sum(dim=1)
            turret_val = ((self.chk_single_dps.sum(dim=1) + 0.75 * pend_sng) * 6.0 + (self.chk_aoe_dps.sum(dim=1) + 0.75 * pend_aoe) * 7.0).clamp(max=1500.0)
            wall_val = ((self.chk_wall_max_hp - 1.0).clamp(min=0.0).sum(dim=1) * 0.10).clamp(max=800.0) * late_seal_w
            u_fr = self.chk_edges[:, :, 0].clamp(0, MAX_REGIONS - 1)
            v_fr = self.chk_edges[:, :, 1].clamp(0, MAX_REGIONS - 1)
            fr_chk = self.chk_valid & (torch.gather(self.reg_controlled, 1, u_fr) ^ torch.gather(self.reg_controlled, 1, v_fr))
            n_fr = fr_chk.float().sum(dim=1).clamp(min=1.0)
            fr_outpost_cnt = (
                fr_chk & (((self.chk_single_dps + self.chk_aoe_dps) >= 1.5) | (self.chk_trap_hp >= 200.0) | (self.chk_wt_cnt >= 0.5))
            ).float().sum(dim=1)
            fr_outpost_r = fr_outpost_cnt.clamp(max=4.0) / 4.0
            fr_walled_r = (fr_chk & (self.chk_wall_tier >= 1.0)).float().sum(dim=1) / n_fr
            fr_stone_r = (fr_chk & (self.chk_wall_tier >= 2.0)).float().sum(dim=1) / n_fr
            perim_seal_val = fr_outpost_r * 640.0 + late_seal_w * (fr_walled_r * 420.0 + fr_stone_r * 460.0)
            p3_army_def = (
                army_combat_val
                + turret_val
                + wall_val
                + perim_seal_val
                + eff_eng * 180.0
            )

            ds = self.dur_scale.clamp(0.70, 1.50)
            s1_sc = p1_econ / (1000.0 * ds)
            s2_sc = (0.45 * p1_econ + 1.00 * p2_expand) / (2600.0 * ds)
            s3_sc = (0.25 * p1_econ + 0.50 * p2_expand + 1.00 * p3_army_def) / (3600.0 * ds)
            s_fm = (0.35 * p1_econ + 0.70 * p2_expand + 0.90 * p3_army_def) / (3600.0 * ds)
            pc = self.ep_phase_cap
            return torch.where(pc == 1, s1_sc, torch.where(pc == 2, s2_sc, torch.where(pc == 3, s3_sc, s_fm)))

        if self.econ_focus_stage >= 2:
            # v13.3 Hack-Free Outcome Score: ZERO direct reward for raw extractor production (Sawmill/Quarry/Mill)!
            # Extractors & power ONLY pay off by fueling real Colonists, Net Gold (after upkeep!), Tech, Army & Survival.
            is_s2_plus = (self.ep_target_waves != 2).float()
            q_act_s = self.q_rem_h > 0.0
            has_dt_q = (q_act_s & (self.q_kind == Q_DEF_TECH)).any(dim=1).float()
            has_ut_q = (q_act_s & (self.q_kind == Q_UNIT_TECH)).any(dim=1).float()
            paused_ext_cnt = (self.reg_wood_paused + self.reg_quarry_paused + self.reg_oil_paused).sum(dim=1).clamp(max=4.0)
            eff_fac = (
                self.facility_tier.float()
                - 0.25 * paused_ext_cnt
                + self.market_built.float()
                + self.bank_built.float()
                + self.warehouse_count.clamp(max=1.0)
                + 0.80 * self.facility_pending.float()
            ).clamp(min=0.0, max=6.0)
            eff_dt = (self.def_tech.float() + 0.80 * has_dt_q).clamp(max=3.0)
            eff_ut = (self.unit_tech.float() + 0.80 * has_ut_q).clamp(max=3.0)
            turret_pts = (self.chk_single_dps.sum(dim=1) * 6.0 + self.chk_aoe_dps.sum(dim=1) * 4.5).clamp(max=1200.0)
            kill_pts = (self.killed_btk * 0.16).clamp(max=1400.0)
            ts = float(self.tech_shaping_scale)
            tech_econ = (
                eff_fac * 160.0
                + self.econ_tech.clamp(max=4).float() * 180.0
                + is_s2_plus * (
                    kill_pts
                    + (self.reg_controlled.float().sum(dim=1) - 1.0).clamp(0.0, 10.0) * 260.0
                    + ts * (
                        eff_dt * 260.0
                        + eff_ut * 280.0
                        + turret_pts
                        + self.eng_center_count.clamp(max=2.0) * 180.0
                        + self.army[:, 2].clamp(max=60.0) * 10.0
                        + self.army[:, 3].clamp(max=20.0) * 45.0
                    )
                )
            )
            denom = torch.where(self.ep_target_waves == 2, 1000.0, 2600.0)
            raw_scale = (col * 1.35 + eg * 1.15 + tech_econ) / denom
            return raw_scale / self.dur_scale.clamp(0.70, 1.50)

        res_prod = (
            self.res_income_8h[:, 0] * 10.0
            + self.res_income_8h[:, 1] * 18.0
            + self.res_income_8h[:, 2] * 12.0
        )
        tech_econ = self.facility_tier.clamp(max=2).float() * 140.0 + self.econ_tech.clamp(max=2).float() * 160.0
        raw_scale = (col * 1.2 + eg * 1.0 + res_prod * 0.55 + tech_econ) / 1000.0
        return raw_scale / self.dur_scale.clamp(0.70, 1.50)

    def _compute_econ_pace(self) -> torch.Tensor:
        """Progress-normalized population + per-tick economic-gold pace score (`~1.0` = strong human boom).

        When `pure_outcome_rewards=True`, uses pre-unit-upkeep `_econ_gold_8h()` so converting surplus
        gold into army units is never penalized by upkeep deduction (only actual deficit `< 0` hurts).
        """
        surv_prog = (self.hour.float() / self.max_hours.float().clamp(min=1.0)).clamp(0.0, 1.0)
        p_curve = torch.pow(surv_prog, 1.35)
        target_col = 60.0 + 2140.0 * p_curve
        target_g8h = 220.0 + 2180.0 * p_curve
        col_ratio = (self.colonists / target_col).clamp(0.0, 1.50)
        g_src = self._econ_gold_8h() if self.pure_outcome_rewards else self._net_gold_8h()
        g8h_ratio = (g_src.clamp(min=0.0) / target_g8h).clamp(0.0, 1.50)
        return 0.55 * col_ratio + 0.45 * g8h_ratio

    def _compute_shaping_potential(self) -> torch.Tensor:
        """Multiplicative `(SurvivalProgress^1.6) * ColonyScore` potential (blocks both turtling & greedy suicide).

        When `pure_outcome_rewards=True`, smoothly shifts weight from population/economy (`w_econ: 0.85 -> 0.25`)
        toward unit-type-neutral total alive military value (`w_mil: 0.15 -> 0.75`) over `prog in [0.35, 0.80]`,
        while preserving the exact official terminal score (`compute_official_vanilla_score`) and victory bonus.
        """
        surv_prog = (self.hour.float() / self.max_hours.float().clamp(min=1.0)).clamp(0.0, 1.0)
        diff_factor = (self.theme_score_mul * (0.5 + 0.5 * self.pop_scale)).clamp(0.6, 3.0)

        if self.pure_outcome_rewards:
            # Strictly Markovian, difficulty-normalized phase potential `Phi_phase(s)` (no HWM side effect;
            # zeroed on true terminal states in `step()` for exact Ng et al. PBRS invariance).
            t_shift = ((surv_prog - 0.35) / 0.45).clamp(0.0, 1.0)
            s_curve = 0.5 * (1.0 - torch.cos(t_shift * math.pi))  # 0.0 early -> 1.0 late
            w_mil = 0.15 + 0.60 * s_curve                         # 0.15 early -> 0.75 late
            w_econ = 1.0 - w_mil                                  # 0.85 early -> 0.25 late

            army_val, def_val, infra_val = self._army_and_defense_value()
            mil_val = army_val + def_val + infra_val
            col_w = 10.5 * (0.45 + 0.55 * (1.0 - s_curve))
            mil_pts = ((army_val + infra_val) * 0.10 * (0.25 + 1.25 * s_curve)).clamp(max=20000.0)
            defense_pts = (def_val * 0.12 * (0.40 + 0.80 * s_curve)).clamp(max=6500.0)
            boom_milestone_pts = (
                self.econ_tech.float() * 260.0
                + self.facility_tier.float() * 340.0
                + self.mayor_stage.float() * 420.0
            )
            dev_score = (
                self.colonists * col_w
                + self.killed_btk * 0.40
                + self.reg_safe_frac.sum(dim=1) * 180.0
                + mil_pts
                + defense_pts
                + boom_milestone_pts
                + self.ally_saves * 220.0
                - self.colonists_infected * 6.0
            ).clamp(min=0.0)
            base_pot = torch.pow(surv_prog + 0.08, 1.45) * (dev_score / 16000.0)
            if not self.milestone_shaping:
                return base_pot

            econ_pace = self._compute_econ_pace()
            target_mil = 900.0 + 110000.0 * torch.pow(surv_prog, 2.0)
            mil_ratio = (mil_val / target_mil).clamp(0.0, 1.60)
            net_g8h = self._net_gold_8h()
            bankrupt_pen = torch.where(net_g8h < 0.0, (-net_g8h / 400.0).clamp(max=1.0) * 0.25, torch.zeros_like(net_g8h))
            blended_pace = (w_econ * econ_pace + w_mil * mil_ratio - bankrupt_pen).clamp(0.0, 1.45)
            return base_pot * (0.45 + 0.65 * blended_pace)

        defense_pts = (self.chk_wall_tier.sum(dim=1) * 90.0 + self.chk_aoe_dps.sum(dim=1) * 11.0).clamp(max=4500.0)
        boom_milestone_pts = (
            self.econ_tech.float() * 260.0
            + self.facility_tier.float() * 340.0
            + self.mayor_stage.float() * 420.0
            + self.army[:, 3] * 220.0
        )
        dev_score = (
            self.colonists * 10.5
            + self.killed_btk * 0.40
            + self.reg_safe_frac.sum(dim=1) * 180.0
            + defense_pts
            + boom_milestone_pts
            + self.ally_saves * 450.0
            - self.colonists_infected * 6.0
        ).clamp(min=0.0)
        base_pot = torch.pow(surv_prog + 0.08, 1.6) * (dev_score * diff_factor / 18000.0)
        if not self.milestone_shaping:
            return base_pot
        pace = self._compute_econ_pace()
        net_g8h = self._net_gold_8h().clamp(min=0.0)
        army_hwm = (self.army[:, 2] * 0.004 + self.army[:, 3] * 0.018).clamp(max=0.65)
        hwm_val = (
            self.colonists * 0.00060
            + net_g8h * 0.00032
            + self.facility_tier.float() * 0.055
            + self.econ_tech.float() * 0.045
            + army_hwm
        )
        self.stage_milestone_hwm = torch.maximum(self.stage_milestone_hwm, hwm_val)
        return base_pot * (0.45 + 0.65 * pace.clamp(0.0, 1.35)) + self.stage_milestone_hwm * 0.65

    def _next_facility_specs(self) -> Tuple[torch.Tensor, ...]:
        """Single source of truth for the next `ACT_BUILD_TECH_FACILITY` step matching authentic vanilla unlock order
        and live `_pick_next_facility`:
        WoodWorkshop (1) -> Market (11, at 200+ pop) -> StoneWorkshop (2) -> WareHouse (10, +50 stor/+2000G)
        -> Bank (12, at 400+ pop, 0 upkeep, +22% housing gold!) -> TechFoundry (13, 1000G, 11.2h) -> Foundry (3, 3000G, 33.6h).
        Splitting `TechFoundry (1000G)` prior to `Foundry (3000G)` pays exact vanilla `1000+3000=4000G` without hitting
        the 1-WareHouse 4000G simultaneous gold ceiling and matches live `_pick_next_facility` 1:1."""
        ft = self.facility_tier
        is_ww = ft == 0
        is_mk = (ft >= 1) & (~self.market_built) & (self.colonists >= 200.0)
        is_sw = (ft == 1) & (~is_mk)
        is_wh = (ft >= 2) & (self.warehouse_count < 1.0) & (~is_mk)
        is_bk = (ft >= 2) & (self.warehouse_count >= 1.0) & (~self.bank_built) & (self.colonists >= 400.0) & (~is_mk)
        is_fnt = (ft == 2) & (self.warehouse_count >= 1.0) & (~is_mk) & (~is_bk) & (~self.foundry_tech_done)
        is_fn = (ft == 2) & (self.warehouse_count >= 1.0) & (~is_mk) & (~is_bk) & self.foundry_tech_done
        can_more = is_ww | is_mk | is_sw | is_wh | is_bk | is_fnt | is_fn

        code = torch.where(
            is_ww, 1.0,
            torch.where(is_mk, 11.0,
            torch.where(is_sw, 2.0,
            torch.where(is_wh, 10.0,
            torch.where(is_bk, 12.0,
            torch.where(is_fnt, 13.0, 3.0)))))
        )

        # Effective specs incorporating authentic vanilla `Tech*` prerequisite gold & research duration
        # Note: WareHouse has `CommandRequisite = None` in `vanilla_zxrules_full.json` (no separate research fee!).
        mk_s = (MARKET_SPEC[0] + TECH_MARKET_GOLD, MARKET_SPEC[1], MARKET_SPEC[2], MARKET_SPEC[3], MARKET_SPEC[4], MARKET_SPEC[5], MARKET_SPEC[6], MARKET_SPEC[7], MARKET_SPEC[8] + TECH_RESEARCH_HOURS)
        sw_s = (STONE_WORKSHOP_SPEC[0] + TECH_STONE_WORKSHOP_GOLD, STONE_WORKSHOP_SPEC[1], STONE_WORKSHOP_SPEC[2], STONE_WORKSHOP_SPEC[3], STONE_WORKSHOP_SPEC[4], STONE_WORKSHOP_SPEC[5], STONE_WORKSHOP_SPEC[6], STONE_WORKSHOP_SPEC[7], STONE_WORKSHOP_SPEC[8] + TECH_RESEARCH_HOURS)
        wh_s = WAREHOUSE_SPEC
        bk_s = (BANK_SPEC[0] + TECH_BANK_GOLD, BANK_SPEC[1], BANK_SPEC[2], BANK_SPEC[3], BANK_SPEC[4], BANK_SPEC[5], BANK_SPEC[6], BANK_SPEC[7], BANK_SPEC[8] + TECH_RESEARCH_HOURS)
        fnt_s = (TECH_FOUNDRY_GOLD, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, TECH_RESEARCH_HOURS)
        fn_s = FOUNDRY_SPEC

        def _pick(idx: int) -> torch.Tensor:
            return torch.where(
                is_ww, WOOD_WORKSHOP_SPEC[idx],
                torch.where(is_mk, mk_s[idx],
                torch.where(is_sw, sw_s[idx],
                torch.where(is_wh, wh_s[idx],
                torch.where(is_bk, bk_s[idx],
                torch.where(is_fnt, fnt_s[idx],
                torch.where(is_fn, fn_s[idx], 0.0))))))
            )

        return can_more, code, _pick(0), _pick(1), _pick(2), _pick(3), _pick(5), _pick(6) * self.energy_mul, _pick(7), _pick(8)

    def _enqueue_build(
        self,
        mask: torch.Tensor,
        hours: torch.Tensor | float,
        kind: int,
        tgt: torch.Tensor,
        val1: torch.Tensor | float = 0.0,
        val2: torch.Tensor | float = 0.0,
        upkeep_g: torch.Tensor | float = 0.0,
        upkeep_w: torch.Tensor | float = 0.0,
        meta: torch.Tensor | float = 0.0,
    ) -> None:
        if not mask.any():
            return
        bi = torch.nonzero(mask, as_tuple=False).squeeze(-1)
        # Scale construction delay by `self.strictness` (0.0 = instant greenhouse, 1.0 = exact vanilla float hours)
        if isinstance(hours, (int, float)):
            eff_h = max(0.1, float(hours) * self.strictness) if self.strictness > 0.05 else 0.0
            h_vec = torch.full((bi.numel(),), eff_h, dtype=torch.float32, device=self.device)
        else:
            h_vec = torch.clamp(hours * self.strictness, min=0.1 if self.strictness > 0.05 else 0.0)

        v1_vec = val1 if isinstance(val1, torch.Tensor) else torch.full((bi.numel(),), float(val1), device=self.device)
        v2_vec = val2 if isinstance(val2, torch.Tensor) else torch.full((bi.numel(),), float(val2), device=self.device)
        ug_vec = upkeep_g if isinstance(upkeep_g, torch.Tensor) else torch.full((bi.numel(),), float(upkeep_g), device=self.device)
        uw_vec = upkeep_w if isinstance(upkeep_w, torch.Tensor) else torch.full((bi.numel(),), float(upkeep_w), device=self.device)
        mt_vec = meta if isinstance(meta, torch.Tensor) else torch.full((bi.numel(),), float(meta), device=self.device)

        if self.strictness <= 0.05:
            self._complete_queue_items(bi, torch.full_like(bi, kind), tgt[mask], v1_vec, v2_vec, ug_vec, uw_vec, mt_vec)
            return

        # Pick first free queue slot (or soonest-finishing slot if all 12 are occupied)
        slot = self.q_rem_h[bi].argmin(dim=1)
        # If overwriting an almost-done slot, flush it first so nothing is lost
        existing = self.q_rem_h[bi, slot] > 0.0
        if existing.any():
            eb = bi[existing]
            es = slot[existing]
            self._complete_queue_items(
                eb, self.q_kind[eb, es], self.q_tgt[eb, es], self.q_val1[eb, es], self.q_val2[eb, es],
                self.q_upkeep_g[eb, es], self.q_upkeep_w[eb, es], self.q_meta[eb, es],
            )

        self.q_rem_h[bi, slot] = h_vec
        self.q_kind[bi, slot] = kind
        self.q_tgt[bi, slot] = tgt[mask]
        self.q_val1[bi, slot] = v1_vec
        self.q_val2[bi, slot] = v2_vec
        self.q_upkeep_g[bi, slot] = ug_vec
        self.q_upkeep_w[bi, slot] = uw_vec
        self.q_meta[bi, slot] = mt_vec

    def _complete_queue_items(
        self,
        bi: torch.Tensor,
        kinds: torch.Tensor,
        tgts: torch.Tensor,
        v1: torch.Tensor,
        v2: torch.Tensor,
        up_g: Optional[torch.Tensor] = None,
        up_w: Optional[torch.Tensor] = None,
        meta: Optional[torch.Tensor] = None,
    ) -> None:
        if bi.numel() == 0:
            return
        # Vanilla upkeep begins strictly on construction completion (verified against Run 18 D00H12->D01H00).
        # CRITICAL: Always use `index_add_` / `scatter_add_` (NEVER indexed `+=`) because 2+ queue slots
        # in the same env routinely complete on the exact same hour (e.g. Farm 12h + Hunter 8h)!
        if up_g is not None:
            self.building_upkeep_8h.scatter_add_(0, bi, up_g)
        if up_w is not None:
            self.building_wood_upkeep_8h.scatter_add_(0, bi, up_w)
        m = kinds == Q_HOUSING
        if m.any():
            b, r, cnt, mode_code = bi[m], tgts[m], v1[m], v2[m]
            is_new_tent = mode_code < 1.5
            is_upg_cot = (mode_code >= 1.5) & (mode_code < 2.5)
            is_upg_stn = (mode_code >= 2.5) & (mode_code < 5.0)
            is_new_cot = (mode_code >= 10.0) & (mode_code < 12.5)
            is_new_stn = mode_code >= 12.5

            flat_br = b * MAX_REGIONS + r
            self.reg_tents.view(-1).index_add_(0, flat_br, torch.where(is_new_tent, cnt, torch.zeros_like(cnt)))
            self.reg_cottages.view(-1).index_add_(0, flat_br, torch.where(is_upg_cot | is_new_cot, cnt, torch.zeros_like(cnt)))
            self.reg_stonehouses.view(-1).index_add_(0, flat_br, torch.where(is_upg_stn | is_new_stn, cnt, torch.zeros_like(cnt)))

            col_add = torch.where(
                is_new_stn,
                STONEHOUSE_COLONISTS,
                torch.where(is_upg_stn | is_new_cot, COTTAGE_COLONISTS, TENT_COLONISTS),
            )
            wkr_add = torch.where(
                is_new_stn,
                STONEHOUSE_WORKERS,
                torch.where(is_upg_stn | is_new_cot, COTTAGE_WORKERS, TENT_WORKERS),
            )
            gold_add = torch.where(
                is_new_stn,
                STONEHOUSE_GOLD_8H,
                torch.where(
                    is_upg_stn,
                    STONEHOUSE_GOLD_8H - COTTAGE_GOLD_8H,
                    torch.where(
                        is_new_cot,
                        COTTAGE_GOLD_8H,
                        torch.where(is_upg_cot, COTTAGE_GOLD_8H - TENT_GOLD_8H, TENT_GOLD_8H),
                    ),
                ),
            )
            self.colonists.index_add_(0, b, cnt * col_add)
            self.peak_colonists[b] = torch.maximum(self.peak_colonists[b], self.colonists[b])
            self.workers_free.index_add_(0, b, cnt * wkr_add)
            self.housing_gold_8h.index_add_(0, b, cnt * gold_add)

        m = kinds == Q_FOOD
        if m.any():
            self.food_free.index_add_(0, bi[m], v1[m])

        m = kinds == Q_WOOD
        if m.any():
            self.res_income_8h[:, 0].index_add_(0, bi[m], v1[m])

        m = kinds == Q_STONE
        if m.any():
            self.res_income_8h[:, 1].index_add_(0, bi[m], v1[m])

        m = kinds == Q_IRON
        if m.any():
            self.res_income_8h[:, 2].index_add_(0, bi[m], v1[m])

        m = kinds == Q_OIL
        if m.any():
            self.res_income_8h[:, 3].index_add_(0, bi[m], v1[m])

        m = kinds == Q_GOLD_MINE
        if m.any():
            self.gold_mine_income_8h.index_add_(0, bi[m], v1[m])

        m = kinds == Q_POWER
        if m.any():
            self.energy_free.index_add_(0, bi[m], v1[m])
            flat_mp = bi[m] * MAX_REGIONS + tgts[m].clamp(0, MAX_REGIONS - 1)
            self.reg_mills.view(-1).index_add_(0, flat_mp, v2[m])

        m = kinds == Q_FACILITY
        if m.any():
            b = bi[m]
            code = v1[m]
            is_wh = (code >= 9.5) & (code < 10.5)
            is_mk = (code >= 10.5) & (code < 11.5)
            is_bk = (code >= 11.5) & (code < 12.5)
            is_fnt = code >= 12.5
            is_tier = (~is_wh) & (~is_mk) & (~is_bk) & (~is_fnt)
            if is_wh.any():
                wb = b[is_wh]
                ones_w = torch.ones_like(wb, dtype=torch.float32)
                self.warehouse_count.index_add_(0, wb, ones_w)
                self.storage_cap.index_add_(0, wb, ones_w * WAREHOUSE_STORAGE_ADD)
                self.gold_cap.index_add_(0, wb, ones_w * (WAREHOUSE_STORAGE_ADD * GOLD_PER_STORAGE))
            if is_mk.any():
                mk_b = b[is_mk]
                first_mk = ~self.market_built[mk_b]
                if first_mk.any():
                    fmb = mk_b[first_mk]
                    # Exact vanilla Market completion: retroactively frees food saved on already-built AND
                    # in-flight `Q_HOUSING` houses (which paid full 1.0x food at placement time)!
                    existing_h_food = (
                        self.reg_tents[fmb].sum(dim=1) * TENT_FOOD_NEED
                        + self.reg_cottages[fmb].sum(dim=1) * COTTAGE_FOOD_NEED
                        + self.reg_stonehouses[fmb].sum(dim=1) * STONEHOUSE_FOOD_NEED
                    )
                    qh_m = (self.q_rem_h[fmb] > 0.0) & (self.q_kind[fmb] == Q_HOUSING)
                    if qh_m.any():
                        qmc = self.q_val2[fmb]
                        qcnt = self.q_val1[fmb]
                        q_f_per = torch.where(
                            qmc >= 12.5,
                            STONEHOUSE_FOOD_NEED,
                            torch.where(
                                (qmc >= 2.5) & (qmc < 5.0),
                                STONEHOUSE_FOOD_NEED - COTTAGE_FOOD_NEED,
                                torch.where(
                                    (qmc >= 10.0) & (qmc < 12.5),
                                    COTTAGE_FOOD_NEED,
                                    torch.where((qmc >= 1.5) & (qmc < 2.5), COTTAGE_FOOD_NEED - TENT_FOOD_NEED, TENT_FOOD_NEED),
                                ),
                            ),
                        )
                        existing_h_food = existing_h_food + torch.where(qh_m, qcnt * q_f_per, torch.zeros_like(qcnt)).sum(dim=1)
                    self.food_free.index_add_(0, fmb, existing_h_food * (1.0 - MARKET_EFF_FOOD_MUL))
                self.market_built[mk_b] = True
            if is_bk.any():
                self.bank_built[b[is_bk]] = True
            if is_fnt.any():
                self.foundry_tech_done[b[is_fnt]] = True
            if is_tier.any():
                tb = b[is_tier]
                t_val = code[is_tier].long().clamp(min=1, max=3)
                self.facility_tier[tb] = torch.maximum(self.facility_tier[tb], t_val)
            self.facility_pending[b] = False

        m = kinds == Q_ECON_TECH
        if m.any():
            self.econ_tech[bi[m]] = (self.econ_tech[bi[m]] + 1).clamp(max=4)
            self.tech_researching[bi[m]] = False

        m = kinds == Q_DEF_TECH
        if m.any():
            self.def_tech[bi[m]] = (self.def_tech[bi[m]] + 1).clamp(max=3)
            self.tech_researching[bi[m]] = False

        m = kinds == Q_UNIT_TECH
        if m.any():
            self.unit_tech[bi[m]] = (self.unit_tech[bi[m]] + 1).clamp(max=3)
            self.tech_researching[bi[m]] = False

        m = kinds == Q_COOP_TECH
        if m.any():
            self.coop_tech[bi[m]] = (self.coop_tech[bi[m]] + 1).clamp(max=4)
            self.tech_researching[bi[m]] = False

        m = kinds == Q_BARRACKS
        if m.any():
            b = bi[m]
            is_eng = v1[m] >= 1.5
            self.eng_center_count.index_add_(0, b, torch.where(is_eng, 1.0, 0.0))
            self.barracks_count.index_add_(0, b, torch.where(is_eng, 0.0, 1.0))

        m = kinds == Q_FORTIFY_CHK
        if m.any():
            b, c = bi[m], tgts[m]
            # Exact paid wall tier encoded in `meta` at enqueue time (prevents free Stone Wall if TechStoneWall finishes
            # while a Wood Wall is queued, and distinguishes 1.0 SingleWood, 1.5 DoubleWood, 2.0 SingleStone, 3.0 DoubleStone!)
            cur_t = self.chk_wall_tier[b, c]
            if meta is not None and (meta[m] > 0.1).any():
                paid_t = meta[m]
                new_tier = torch.maximum(cur_t, paid_t).clamp(max=3.0)
            else:
                has_stone_w = self.def_tech[b] >= 2
                step_t = torch.where(
                    has_stone_w,
                    torch.where(cur_t < 1.8, torch.full_like(cur_t, 2.0), torch.full_like(cur_t, 3.0)),
                    torch.where(cur_t < 0.5, torch.full_like(cur_t, 1.0), torch.full_like(cur_t, 1.5)),
                )
                new_tier = step_t.clamp(max=3.0)
            self.chk_wall_tier[b, c] = new_tier
            # Exact Vanilla 2-cell Focal Breach Wall HP (`WallWood=400`, `WallStone=1000`, `Armor=0.0`):
            # 1.0 = Single Wood (800), 1.5 = Double Wood (1600), 2.0 = Single Stone (2000), 3.0 = Double Stone (4000)
            focal_hp = torch.where(
                new_tier >= 2.8,
                WALL_STONE_HP * 4.0,
                torch.where(
                    new_tier >= 1.8,
                    WALL_STONE_HP * 2.0,
                    torch.where(new_tier >= 1.3, WALL_WOOD_HP * 4.0, WALL_WOOD_HP * 2.0),
                ),
            )
            self.chk_wall_max_hp[b, c] = focal_hp
            self.chk_wall_hp[b, c] = focal_hp
            flat_bc = b * MAX_CHOKEPOINTS + c
            self.chk_aoe_dps.view(-1).index_add_(0, flat_bc, v1[m])
            self.chk_single_dps.view(-1).index_add_(0, flat_bc, v2[m])

        m = kinds == Q_OUTPOST_CHK
        if m.any():
            b, c = bi[m], tgts[m]
            # Peacetime standalone outpost (or post-max-wall turret add-on):
            # - WatchTowerWood (`v1 < -0.5`): manned-only (`chk_wt_cnt += 1`, ZERO fake `chk_wall_hp` so melee defense stays honest!)
            # - Ballista / ShockingTower / Executor (`v1 >= 0`): autonomous turret fire without premature walls!
            is_wt = v1[m] < -0.5
            is_tur = ~is_wt
            if is_tur.any():
                flat_t = b[is_tur] * MAX_CHOKEPOINTS + c[is_tur]
                self.chk_aoe_dps.view(-1).index_add_(0, flat_t, v1[m][is_tur])
                self.chk_single_dps.view(-1).index_add_(0, flat_t, v2[m][is_tur])
            if is_wt.any():
                flat_w = b[is_wt] * MAX_CHOKEPOINTS + c[is_wt]
                self.chk_wt_cnt.view(-1).index_add_(0, flat_w, torch.ones_like(flat_w, dtype=torch.float32))

        m = kinds == Q_TRAP_CHK
        if m.any():
            b, c = bi[m], tgts[m]
            self.chk_trap_hp[b, c] = torch.maximum(self.chk_trap_hp[b, c], v1[m])

        m = kinds == Q_VISION_TOWER
        if m.any():
            b, r = bi[m], tgts[m]
            nbs = self.reg_adj[b, r]
            self.reg_explored[b] = torch.where(nbs, torch.ones_like(self.reg_explored[b]), self.reg_explored[b])

        m = kinds == Q_TESLA
        if m.any():
            b, r = bi[m], tgts[m]
            flat_br = b * MAX_REGIONS + r
            self.reg_power_cov.view(-1).index_add_(0, flat_br, torch.full_like(flat_br, 0.45, dtype=torch.float32))
            self.reg_power_cov.clamp_(max=1.0)

    def reset(self, env_mask: Optional[torch.Tensor] = None) -> EnvStepBatch:
        if env_mask is None:
            idx = torch.arange(self.B, device=self.device)
        else:
            idx = torch.nonzero(env_mask, as_tuple=False).squeeze(-1)
            if idx.numel() == 0:
                return self.observe()

        n = idx.numel()
        G = max(1, int(self.map_group_size))
        if env_mask is None and G > 1 and n >= G:
            n_grp = (n + G - 1) // G
            grp_maps = torch.randint(0, self.corpus_size, (n_grp,), generator=self.gen, device=self.device)
            m_idx = grp_maps.repeat_interleave(G)[:n]
        else:
            m_idx = torch.randint(0, self.corpus_size, (n,), generator=self.gen, device=self.device)
        self.map_idx[idx] = m_idx
        self.ep_snap_captured[idx] = False

        meta = self.c_meta[m_idx]
        theme_ids = meta[:, 0].long().clamp(1, 6)
        p_count = meta[:, 1].long().clamp(1, 3)
        preset = meta[:, 4]
        days_win = meta[:, 5]
        f_pop = meta[:, 6] * self.difficulty_scale
        f_dur = meta[:, 7]

        self.noise_mul[idx] = self.theme_noise_lut[theme_ids]
        self.energy_mul[idx] = self.theme_energy_lut[theme_ids]
        self.unit_speed_mul[idx] = self.theme_speed_lut[theme_ids]
        self.vis_mul[idx] = self.theme_vis_lut[theme_ids]
        self.theme_score_mul[idx] = self.theme_score_lut[theme_ids]
        self.base_pop_factor[idx] = meta[:, 6].clamp(min=0.1)
        preset_mul = torch.where(preset >= 1.5, 1.55, torch.where(preset >= 0.5, 1.22, 1.0))
        self.pop_scale[idx] = f_pop * preset_mul
        self.dur_scale[idx] = f_dur
        self.score_factor[idx] = self._compute_vanilla_score_factor(
            self.theme_score_mul[idx], self.base_pop_factor[idx], self.dur_scale[idx]
        )

        self.hour[idx] = 0
        self.settle_accum_h[idx] = 0.0
        self.max_hours[idx] = (days_win * 24.0).long().clamp(960, 3600)
        self.done[idx] = False
        self.won[idx] = False
        self.truncated[idx] = False

        cc_regs = self.c_cc_regions[m_idx]
        has_p2 = cc_regs[:, 1] >= 0
        ai_s = torch.where(has_p2, torch.ones_like(p_count), torch.zeros_like(p_count))
        ally_s = torch.zeros_like(p_count)
        self.ai_slot[idx] = ai_s
        self.ally_slot[idx] = ally_s

        batch_arange = torch.arange(n, device=self.device)
        h_reg = cc_regs[batch_arange, ai_s].clamp(min=0)
        a_reg = cc_regs[batch_arange, ally_s].clamp(min=0)
        self.home_reg[idx] = h_reg
        self.ally_reg[idx] = a_reg

        # Exact Vanilla Command Center start ledger
        self.stock[idx] = torch.tensor([CC_INIT_GOLD, CC_INIT_WOOD, 0.0, 0.0, 0.0], device=self.device)
        self.housing_gold_8h[idx] = 0.0
        self.building_upkeep_8h[idx] = 0.0
        self.building_wood_upkeep_8h[idx] = 0.0
        self.res_income_8h[idx] = 0.0
        self.storage_cap[idx] = CC_BASE_STORAGE
        self.gold_cap[idx] = CC_BASE_STORAGE * GOLD_PER_STORAGE
        self.colonists[idx] = CC_INIT_COLONISTS
        self.peak_colonists[idx] = CC_INIT_COLONISTS
        self.workers_free[idx] = CC_INIT_WORKERS
        self.food_free[idx] = CC_INIT_FOOD
        self.energy_free[idx] = CC_INIT_ENERGY

        self.q_rem_h[idx] = 0.0
        self.q_kind[idx] = Q_NONE
        self.q_upkeep_g[idx] = 0.0
        self.q_upkeep_w[idx] = 0.0
        self.q_meta[idx] = 0.0
        self.train_queued[idx] = 0.0
        self.train_prog_h[idx] = 0.0

        self.facility_tier[idx] = 0
        self.facility_pending[idx] = False
        self.foundry_tech_done[idx] = False
        self.oil_tech_done[idx] = False
        self.lookout_tech_done[idx] = False
        self.trap_tech_done[idx] = False
        self.warehouse_count[idx] = 0.0
        self.market_built[idx] = False
        self.bank_built[idx] = False
        self.gold_mine_income_8h[idx] = 0.0
        self.econ_tech[idx] = 0
        self.def_tech[idx] = 0
        self.unit_tech[idx] = 0
        self.coop_tech[idx] = 0
        self.tech_researching[idx] = False
        self.barracks_count[idx] = 0.0
        self.eng_center_count[idx] = 0.0
        self.mayor_pending[idx] = False
        self.mayor_stage[idx] = 0
        self.next_mayor_col[idx] = 30.0
        self.sniper_speed_bonus[idx] = 0.0
        self.tower_aoe_bonus[idx] = 1.0

        self.army[idx] = torch.tensor([4.0, 1.0, 0.0, 0.0], device=self.device)
        self.sq_reg[idx] = -1
        self.sq_units[idx] = 0.0
        self.sq_transit_h[idx] = 0.0
        self.squad_loc_reg[idx] = h_reg
        self.squad_transit_h[idx] = 0.0
        self.active_clear_reg[idx] = -1
        self.garrisoned_chk[idx] = -1
        self.last_garrison_h[idx] = -100
        self.last_scout_h[idx] = -100
        self.last_retreat_h[idx] = -100
        self.ally_next_act_h[idx] = 8

        self.killed_btk[idx] = 0.0
        self.colonists_infected[idx] = 0.0
        self.units_lost[idx] = 0.0
        self.ally_saves[idx] = 0.0
        self.ep_stray_leaks[idx] = 0.0
        self.ep_stray_lost_col[idx] = 0.0
        self.ep_waves_faced[idx] = 0.0
        self.ep_waves_walled[idx] = 0.0
        self.ep_waves_garrisoned[idx] = 0.0
        self.ep_waves_breached[idx] = 0.0

        has_sep_ally = has_p2 & (a_reg != h_reg)
        self.has_ally_cc[idx] = has_sep_ally
        if self.fixed_ally_persona is not None:
            self.ally_persona[idx] = int(self.fixed_ally_persona)
        elif self.teammate_pool is not None and hasattr(self.teammate_pool, "sample_personas"):
            self.ally_persona[idx] = self.teammate_pool.sample_personas(n, generator=self.gen)
        else:
            p_weights = torch.tensor([0.30, 0.20, 0.20, 0.15, 0.15], device=self.device)
            self.ally_persona[idx] = torch.multinomial(p_weights, num_samples=n, replacement=True, generator=self.gen)

        self.ally_cc_hp[idx] = 1.0
        self.ally_exiled[idx] = False
        self.ally_revived_need_grant[idx] = False
        self.ally_revivals[idx] = 0.0
        self.ally_pressure[idx] = 0.0
        self.ally_threat_btk[idx] = 0.0
        self.ally_colonists[idx] = CC_INIT_COLONISTS
        self.ally_def_btk[idx] = 38.0
        self.ally_army_btk[idx] = 32.0
        self.ally_ping_choke[idx] = -1
        self.wonder_progress[idx] = 0.0
        self.telescope_done[idx] = False
        self.cc_hp[idx] = 1.0

        self.reg_valid[idx] = self.c_reg_valid[m_idx]
        self.reg_static[idx] = self.c_reg_static[m_idx]
        self.reg_cent[idx] = self.c_reg_cent[m_idx]

        hop_all = self.c_reg_hop[m_idx]
        d_self_n = hop_all[batch_arange, ai_s]
        d_ally_n = hop_all[batch_arange, ally_s]
        self.reg_dist_self[idx] = d_self_n
        self.reg_dist_ally[idx] = d_ally_n

        # Voronoi Non-Encroachment Hard Mask: AI never builds civil/mining structures in Human's territory
        reg_ar = torch.arange(MAX_REGIONS, device=self.device).unsqueeze(0)
        cc_sep = d_self_n[batch_arange, a_reg]
        vor_margin = torch.where(cc_sep >= 80.0, 8.0, 0.0).unsqueeze(1)
        vor_strict = has_sep_ally.unsqueeze(1) & (d_ally_n < d_self_n) & (reg_ar != h_reg.unsqueeze(1))
        vor_polite = has_sep_ally.unsqueeze(1) & (d_ally_n <= d_self_n + vor_margin) & (reg_ar != h_reg.unsqueeze(1))
        ai_rem_polite = (self.reg_valid[idx] & (~vor_polite)).sum(dim=1, keepdim=True)
        vor_final = torch.where(ai_rem_polite >= 8, vor_polite, vor_strict)
        if not self.coop_interference:
            vor_final = torch.zeros_like(vor_final)
        self.reg_human_voronoi[idx] = vor_final

        diff = self.reg_cent[idx].unsqueeze(2) - self.reg_cent[idx].unsqueeze(1)
        self.reg_dist_sq[idx] = (diff * diff).sum(dim=-1).clamp(min=16.0)

        self.chk_valid[idx] = self.c_chk_valid[m_idx]
        self.chk_edges[idx] = self.c_chk_edges[m_idx]
        self.chk_static[idx] = self.c_chk_static[m_idx]

        # Identify primary inter-base corridor chokepoint between `home_reg` and `ally_reg`
        home_xy_n = self.reg_cent[idx][batch_arange, h_reg].unsqueeze(1)
        ally_xy_n = self.reg_cent[idx][batch_arange, a_reg].unsqueeze(1)
        chk_xy_n = self.chk_static[idx, :, 1:3]
        cor_dist = torch.norm(chk_xy_n - home_xy_n, dim=-1) + torch.norm(chk_xy_n - ally_xy_n, dim=-1)
        cor_dist = torch.where(self.chk_valid[idx], cor_dist, torch.full_like(cor_dist, 1e6))
        self.ally_corridor_chk[idx] = cor_dist.argmin(dim=1)

        adj = torch.zeros((n, MAX_REGIONS, MAX_REGIONS), dtype=torch.bool, device=self.device)
        edges_n = self.chk_edges[idx]
        c_val = self.chk_valid[idx]
        b_grid = batch_arange.unsqueeze(1).expand_as(c_val)
        u_e = edges_n[:, :, 0].clamp(0, MAX_REGIONS - 1)
        v_e = edges_n[:, :, 1].clamp(0, MAX_REGIONS - 1)
        adj[b_grid[c_val], u_e[c_val], v_e[c_val]] = True
        adj[b_grid[c_val], v_e[c_val], u_e[c_val]] = True
        self.reg_adj[idx] = adj

        exp = torch.zeros((n, MAX_REGIONS), dtype=torch.float32, device=self.device)
        exp[batch_arange, h_reg] = 1.0
        exp[batch_arange, a_reg] = 1.0
        home_nb = adj[batch_arange, h_reg] | adj[batch_arange, a_reg]
        exp = torch.where(home_nb & (exp < 0.35), torch.full_like(exp, 0.35), exp)
        self.reg_explored[idx] = exp

        # Real 2D Tesla Power Coverage: CC only powers inner ~45% of `home_reg` (exact 10-cell EnergyTransferRadius);
        # use exact per-map CC reachability from `_spatial.npz` when available (else empirical rates: 3.5%/20%/76%)!
        pcov = torch.zeros((n, MAX_REGIONS), dtype=torch.float32, device=self.device)
        pcov[batch_arange, h_reg] = 0.45 if self.strictness > 0.05 else 1.0
        self.reg_power_cov[idx] = pcov
        if self.spatial_sim is not None and self.spatial_sim.c_cc_res_needs_tesla is not None:
            needs3 = self.spatial_sim.c_cc_res_needs_tesla[m_idx, ai_s.clamp(0, 2)]  # [n, 3]
            self.home_wood_needs_tesla[idx] = needs3[:, 0]
            self.home_stone_needs_tesla[idx] = needs3[:, 1]
            self.home_iron_needs_tesla[idx] = needs3[:, 2]
        else:
            self.home_wood_needs_tesla[idx] = torch.rand((n,), generator=self.gen, device=self.device) < 0.035
            self.home_stone_needs_tesla[idx] = torch.rand((n,), generator=self.gen, device=self.device) < 0.20
            self.home_iron_needs_tesla[idx] = torch.rand((n,), generator=self.gen, device=self.device) < 0.76

        ctrl = torch.zeros((n, MAX_REGIONS), dtype=torch.bool, device=self.device)
        ctrl[batch_arange, h_reg] = True
        ally_own = torch.zeros((n, MAX_REGIONS), dtype=torch.bool, device=self.device)
        ally_own[batch_arange, a_reg] = has_sep_ally
        self.reg_controlled[idx] = ctrl
        self.reg_safe_frac[idx] = ctrl.float()
        self.reg_safe_res_frac[idx] = ctrl.float().unsqueeze(-1).expand(-1, -1, 5)
        self.reg_ally_owned[idx] = ally_own
        self.reg_ally_house_grab[idx] = 0.0
        self.reg_ally_mine_grab[idx] = 0.0
        self.reg_staleness[idx] = 0.0
        self.reg_noise[idx] = 0.0

        self.reg_houses[idx] = 0.0
        self.reg_tents[idx] = 0.0
        self.reg_cottages[idx] = 0.0
        self.reg_stonehouses[idx] = 0.0
        self.reg_wood_built[idx] = 0.0
        self.reg_food_built[idx] = 0.0
        self.reg_stone_built[idx] = 0.0
        self.reg_iron_built[idx] = 0.0
        self.reg_gold_built[idx] = 0.0
        self.reg_oil_built[idx] = 0.0
        self.reg_mills[idx] = 0.0
        self.reg_wood_paused[idx] = 0.0
        self.reg_paused_wood_y8h[idx] = 0.0
        self.reg_quarry_paused[idx] = 0.0
        self.reg_paused_stone_y8h[idx] = 0.0
        self.reg_paused_iron_y8h[idx] = 0.0
        self.reg_paused_gold_y8h[idx] = 0.0
        self.reg_oil_paused[idx] = 0.0
        self.facility_paused[idx] = False
        self.pause_toggle_cd_h[idx] = 0.0
        self.paused_upkeep_8h[idx] = 0.0
        self.consec_instant_steps[idx] = 0

        z_init = self.c_reg_zombies[m_idx] * self.difficulty_scale
        z_init[batch_arange, h_reg] = 0.0
        z_init[batch_arange, a_reg] = 0.0
        self.reg_zombies[idx] = z_init

        doom_max = self.c_reg_static[m_idx, :, 9] * self.difficulty_scale
        doom_max[batch_arange, h_reg] = 0.0
        doom_max[batch_arange, a_reg] = 0.0
        self.reg_doom_pool[idx] = doom_max
        self.reg_doom_hp[idx] = self.c_reg_static[m_idx, :, 8] * 950.0 * (doom_max > 0).float()

        boss_init = self.c_reg_bosses[m_idx]
        self.reg_mutants[idx] = boss_init[:, :, 0]
        self.reg_giants[idx] = boss_init[:, :, 1]

        self.chk_wall_tier[idx] = 0.0
        self.chk_wall_hp[idx] = 0.0
        self.chk_wall_max_hp[idx] = 1.0
        self.chk_single_dps[idx] = 0.0
        self.chk_aoe_dps[idx] = 0.0
        self.chk_trap_hp[idx] = 0.0
        self.chk_wt_cnt[idx] = 0.0

        # Authentic vanilla Wave 1 timing: ~Day 11.2 on 80d (`336 * 0.8 = 268.8h`), matching live BR16/VO19!
        first_wave = (336.0 * f_dur).long().clamp(180, 520)
        self.next_wave_hour[idx] = first_wave
        self.last_wave_hour[idx] = -999
        self.wave_index[idx] = 0
        self.wave_angle[idx] = torch.rand((n,), generator=self.gen, device=self.device) * (2.0 * np.pi)
        self.active_wave_angle[idx] = self.wave_angle[idx]
        self.stage_clear_hour[idx] = 99999
        self.stage_milestone_hwm[idx] = 0.0
        self.ep_phase_cap[idx] = 0
        if self.econ_focus_stage == 3:
            # 4-Phase Parallel Curriculum: 1=D20(W2 Econ), 2=D50(0.625*max_h Expand/Res), 3=D70(max_h-240 Army/Def), 0=FullMatch(73d+ Final Swarm)
            is_mix = (self.wave_stage_cap == 3) and (
                (self.wave_fullmatch_prob > 0.0) or (self.stage1_mix_prob > 0.0) or (self.stage2_mix_prob > 0.0)
            )
            if is_mix:
                if env_mask is None and G > 1 and n >= G:
                    n_grp = (n + G - 1) // G
                    u_grp = torch.rand((n_grp,), generator=self.gen, device=self.device)
                    u_rand = u_grp.repeat_interleave(G)[:n]
                else:
                    u_rand = torch.rand((n,), generator=self.gen, device=self.device)
                c0 = self.wave_fullmatch_prob
                c1 = c0 + self.stage1_mix_prob
                c2 = c1 + self.stage2_mix_prob
                pc = torch.where(
                    u_rand < c0,
                    torch.zeros((n,), dtype=torch.long, device=self.device),
                    torch.where(
                        u_rand < c1,
                        torch.ones((n,), dtype=torch.long, device=self.device),
                        torch.where(
                            u_rand < c2,
                            torch.full((n,), 2, dtype=torch.long, device=self.device),
                            torch.full((n,), 3, dtype=torch.long, device=self.device),
                        ),
                    ),
                )
            else:
                pc = torch.full((n,), int(self.wave_stage_cap), dtype=torch.long, device=self.device)
            self.ep_phase_cap[idx] = pc
            self.ep_target_waves[idx] = torch.where(pc == 1, torch.full((n,), 2, dtype=torch.long, device=self.device), torch.zeros((n,), dtype=torch.long, device=self.device))
            d50_h = (self.max_hours[idx].float() * 0.625).long().clamp(min=600)
            d70_h = (self.max_hours[idx] - 240).clamp(min=960)  # Exactly Day 70 on 80d maps (3 days before Day 73 Final Wave!)
            inf_h = torch.full((n,), 99999, dtype=torch.long, device=self.device)
            self.stage_clear_hour[idx] = torch.where(pc == 2, d50_h, torch.where(pc == 3, d70_h, inf_h))
        elif self.wave_stage_cap in (1, 2):
            cur_w = int(self._stage_wave_counts[self.wave_stage_cap])
            nxt_w = int(self._stage_wave_counts[self.wave_stage_cap + 1])  # 0 = full match when cap == 2
            u_rand = torch.rand((n,), generator=self.gen, device=self.device)
            full_mask = u_rand < self.wave_fullmatch_prob
            look_mask = (~full_mask) & (u_rand < (self.wave_fullmatch_prob + self.wave_lookahead_prob))
            tgt_w = torch.full((n,), cur_w, dtype=torch.long, device=self.device)
            if self.wave_stage_cap == 2 and self.stage1_mix_prob > 0.0:
                s1_cut = self.wave_fullmatch_prob + self.wave_lookahead_prob + self.stage1_mix_prob
                s1_mask = (~full_mask) & (~look_mask) & (u_rand < s1_cut)
                tgt_w = torch.where(s1_mask, torch.full((n,), int(self._stage_wave_counts[1]), dtype=torch.long, device=self.device), tgt_w)
            tgt_w = torch.where(look_mask, torch.full((n,), nxt_w, dtype=torch.long, device=self.device), tgt_w)
            tgt_w = torch.where(full_mask, torch.zeros((n,), dtype=torch.long, device=self.device), tgt_w)
            self.ep_target_waves[idx] = tgt_w
        else:
            self.ep_target_waves[idx] = 0
        self.prev_potential[idx] = self._compute_shaping_potential()[idx]
        self.prev_raw_score[idx] = self._compute_rl_official_raw_score()[idx]
        self.prev_s1_econ[idx] = self._compute_stage1_econ_score()[idx]
        self.last_s1_econ[idx] = 0.0

        if self.spatial_sim is not None:
            self.spatial_sim.reset_envs(idx, self)

        if env_mask is not None and self.midgame_fork_prob > 0.0:
            self._try_fork_from_midgame_pool(idx)

        # Training-only (`milestone_shaping=True`) restart distribution `\rho_0` (22% Day-12 Power/Worker Crisis & Recovery):
        # - 13% Pre-Pause Crisis `(E <= 0, Wk <= 2, 0 paused)` -> high-density transitions for `ACT_PAUSE_FACILITY` unlock
        # -  9% Post-Recovery Paused `(E = 18..34, Wk = 6..12, 1 Sawmill paused)` -> high-density transitions for `ACT_RESUME_FACILITY`
        if self.milestone_shaping and self.strictness > 0.5 and self.econ_focus_stage >= 3:
            u_cr = torch.rand((n,), generator=self.gen, device=self.device)
            c_roll = u_cr < 0.22
            if c_roll.any():
                ci = idx[c_roll]
                is_rec = u_cr[c_roll] >= 0.13
                chr_i = self.home_reg[ci]
                cn = ci.numel()
                self.hour[ci] = torch.where(is_rec, torch.full((cn,), 316, dtype=torch.long, device=self.device), torch.full((cn,), 288, dtype=torch.long, device=self.device))
                self.wave_index[ci] = 1
                self.last_wave_hour[ci] = 264
                self.next_wave_hour[ci] = (468.0 * self.dur_scale[ci]).long().clamp(360, 620)
                self.colonists[ci] = torch.where(is_rec, torch.full((cn,), 132.0, device=self.device), torch.full((cn,), 112.0, device=self.device))
                self.peak_colonists[ci] = torch.where(is_rec, torch.full((cn,), 132.0, device=self.device), torch.full((cn,), 124.0, device=self.device))
                tents_n = torch.where(is_rec, torch.full((cn,), 31.0, device=self.device), torch.full((cn,), 26.0, device=self.device))
                self.reg_tents[ci, chr_i] = tents_n
                self.reg_houses[ci, chr_i] = tents_n
                self.housing_gold_8h[ci] = tents_n * TENT_GOLD_8H
                self.stock[ci, 0] = 850.0 + 750.0 * torch.rand((cn,), generator=self.gen, device=self.device)
                self.stock[ci, 1] = 28.0 + 22.0 * torch.rand((cn,), generator=self.gen, device=self.device)
                self.stock[ci, 2] = 14.0
                self.food_free[ci] = 14.0
                e_crisis = -8.0 * torch.rand((cn,), generator=self.gen, device=self.device)
                e_rec = 18.0 + 16.0 * torch.rand((cn,), generator=self.gen, device=self.device)
                wk_crisis = torch.floor(3.0 * torch.rand((cn,), generator=self.gen, device=self.device))
                wk_rec = 6.0 + torch.floor(7.0 * torch.rand((cn,), generator=self.gen, device=self.device))
                self.energy_free[ci] = torch.where(is_rec, e_rec, e_crisis)
                self.workers_free[ci] = torch.where(is_rec, wk_rec, wk_crisis)
                self.facility_tier[ci] = 1
                self.def_tech[ci] = 1
                self.unit_tech[ci] = 1
                self.barracks_count[ci] = 1.0
                self.reg_wood_built[ci, chr_i] = 2.0
                self.reg_stone_built[ci, chr_i] = 1.0
                self.reg_food_built[ci, chr_i] = 4.0
                self.reg_mills[ci, chr_i] = torch.where(is_rec, torch.ones((cn,), device=self.device), torch.zeros((cn,), device=self.device))
                self.reg_wood_paused[ci, chr_i] = torch.where(is_rec, torch.ones((cn,), device=self.device), torch.zeros((cn,), device=self.device))
                self.reg_paused_wood_y8h[ci, chr_i] = torch.where(is_rec, torch.full((cn,), 10.0, device=self.device), torch.zeros((cn,), device=self.device))
                self.res_income_8h[ci, 0] = torch.where(is_rec, torch.full((cn,), 10.0, device=self.device), torch.full((cn,), 20.0, device=self.device))
                self.res_income_8h[ci, 1] = 6.0
                base_upk = WOOD_WORKSHOP_SPEC[7] + 2.0 * SAWMILL_GOLD_UPKEEP + QUARRY_GOLD_UPKEEP + BARRACKS_SPEC[7] + 4.0 * HUNTER_GOLD_UPKEEP
                self.building_upkeep_8h[ci] = torch.where(is_rec, torch.full((cn,), base_upk + MILL_GOLD_UPKEEP - SAWMILL_GOLD_UPKEEP, device=self.device), torch.full((cn,), base_upk, device=self.device))
                self.paused_upkeep_8h[ci] = torch.where(is_rec, torch.full((cn,), SAWMILL_GOLD_UPKEEP, device=self.device), torch.zeros((cn,), device=self.device))
                self.army[ci, 0] = 10.0
                self.army[ci, 1] = 1.0
                self.reg_power_cov[ci, chr_i] = 0.85
                self.mayor_stage[ci] = 1
                self.mayor_pending[ci] = False
                self.next_mayor_col[ci] = 200.0
                if self.spatial_sim is not None:
                    self.spatial_sim.home_cleared_r[ci] = 20.0
                    self.spatial_sim.compute_progressive_safe_grid(self, b_idx=ci)
                self.prev_potential[ci] = self._compute_shaping_potential()[ci]
                self.prev_raw_score[ci] = self._compute_rl_official_raw_score()[ci]
                self.prev_s1_econ[ci] = self._compute_stage1_econ_score()[ci]

        return self.observe()

    def _compute_masks(self) -> Tuple[torch.Tensor, torch.Tensor]:
        B = self.B
        dev = self.device
        self._sync_squad_summaries()
        act_mask = torch.zeros((B, NUM_MACRO_ACTIONS), dtype=torch.bool, device=dev)
        tgt_mask = torch.zeros((B, NUM_MACRO_ACTIONS, NUM_POINTER_TARGETS), dtype=torch.bool, device=dev)

        b_idx = torch.arange(B, device=dev)
        gold, wood, stone, iron, oil = self.stock[:, 0], self.stock[:, 1], self.stock[:, 2], self.stock[:, 3], self.stock[:, 4]

        canon_tgt = torch.zeros((B, NUM_POINTER_TARGETS), dtype=torch.bool, device=dev)
        canon_tgt[b_idx, self.home_reg] = True

        act_mask[:, ACT_WAIT_SAVE_GOLD] = True
        tgt_mask[:, ACT_WAIT_SAVE_GOLD] = canon_tgt

        act_mask[:, ACT_SELECT_MAYOR_LEFT] = self.mayor_pending
        act_mask[:, ACT_SELECT_MAYOR_RIGHT] = self.mayor_pending
        tgt_mask[:, ACT_SELECT_MAYOR_LEFT] = canon_tgt
        tgt_mask[:, ACT_SELECT_MAYOR_RIGHT] = canon_tgt

        q_has_slot = (self.q_rem_h <= 0.0).any(dim=1)

        has_explored_nb = torch.bmm(self.reg_adj.float(), (self.reg_explored >= 0.5).float().unsqueeze(-1)).squeeze(-1) > 0
        raw_scout_cand = self.reg_valid & (self.reg_explored < 0.99) & ((self.reg_explored > 0.0) | has_explored_nb)
        # v22 Safe Early Scouting & Home-Perimeter Clearing Focus (`09_THREE_MODEL_ARCHITECTURE_AND_TRAINING_SPEC.md`):
        # - Targeting `home_reg` while `home_cleared_r < 22.5` or `reg_explored < 0.99` directs Micro v4 to push & clear
        #   home-perimeter slow Walkers (e.g. starter Stone/Wood pockets) WITHOUT stripping any frontier sentry (`army[0] >= 2`);
        # - Scouting distant non-home outer regions requires surplus Rangers beyond open frontiers (`>= clamp(n_open + 1, 4, 5)`)
        #   and no imminent/active wave (`hrs_to_wave > 24`), preventing Day 8-9 sentry-stripping suicide treks!
        u_sc = self.chk_edges[:, :, 0].clamp(0, MAX_REGIONS - 1)
        v_sc = self.chk_edges[:, :, 1].clamp(0, MAX_REGIONS - 1)
        is_fr_sc = self.chk_valid & (torch.gather(self.reg_controlled, 1, u_sc) ^ torch.gather(self.reg_controlled, 1, v_sc))
        pwr_sc = (self.energy_free >= 0.0).float().unsqueeze(1)
        is_fort_sc = (self.chk_wall_tier >= 0.5) | (((self.chk_single_dps + self.chk_aoe_dps) * pwr_sc) >= 1.5) | (self.chk_trap_hp >= 200.0)
        n_open_sc = (is_fr_sc & (~is_fort_sc)).float().sum(dim=1)
        min_outer_scout_r = (n_open_sc + 1.0).clamp(4.0, 5.0)
        hrs_w_sc = (self.next_wave_hour - self.hour).clamp(min=0)
        act_w_sc = (self.spatial_sim.active_wave_remaining_btk > 0.5) if self.spatial_sim is not None else torch.zeros(B, dtype=torch.bool, device=dev)
        no_wave_sc = (~act_w_sc) & (hrs_w_sc > 24)
        can_outer_scout = (self.army[:, 0] >= min_outer_scout_r) & no_wave_sc
        home_oh_sc = torch.arange(MAX_REGIONS, device=dev).unsqueeze(0) == self.home_reg.unsqueeze(1)
        home_clr_need = (self.spatial_sim.home_cleared_r < 22.5) if self.spatial_sim is not None else torch.zeros(B, dtype=torch.bool, device=dev)
        home_scout_ok = home_oh_sc & (self.army[:, 0] >= 2.0).unsqueeze(1) & no_wave_sc.unsqueeze(1) & (raw_scout_cand | home_clr_need.unsqueeze(1))
        scout_cand = (raw_scout_cand & (~home_oh_sc) & can_outer_scout.unsqueeze(1)) | home_scout_ok
        scout_cd_ok = (self.hour - self.last_scout_h) >= 4
        act_mask[:, ACT_SCOUT_FRONTIER] = scout_cd_ok & scout_cand.any(dim=1)
        tgt_mask[:, ACT_SCOUT_FRONTIER, :MAX_REGIONS] = scout_cand

        border_fog = torch.bmm(self.reg_adj.float(), (self.reg_explored < 0.85).float().unsqueeze(-1)).squeeze(-1) > 0
        q_is_vis = (self.q_rem_h > 0.0) & (self.q_kind == Q_VISION_TOWER)
        pending_vis_reg = torch.zeros((B, MAX_REGIONS), dtype=torch.bool, device=dev)
        if q_is_vis.any():
            pb_v, ps_v = torch.nonzero(q_is_vis, as_tuple=True)
            pending_vis_reg[pb_v, self.q_tgt[pb_v, ps_v].clamp(0, MAX_REGIONS - 1)] = True
        vis_cand = self.reg_controlled & border_fog & (~pending_vis_reg)
        vis_g_req = LOOKOUT_SPEC[0] + torch.where(self.lookout_tech_done, 0.0, TECH_LOOKOUT_TOWER_GOLD)
        act_mask[:, ACT_BUILD_VISION_TOWER] = (
            q_has_slot & (self.facility_tier >= 1) & (gold >= vis_g_req) & (wood >= LOOKOUT_SPEC[1]) & (self.workers_free >= LOOKOUT_SPEC[5]) & vis_cand.any(dim=1)
        )
        tgt_mask[:, ACT_BUILD_VISION_TOWER, :MAX_REGIONS] = vis_cand

        # v23 Progressive Push-a-Bit, Build-a-Bit Frontier (driven by real 32x32 zombie positions in `spatial_sim`!):
        # Replaces binary `reg_controlled` & heuristic `ring1_foothold` so clearing the front 20..60% of a region
        # immediately unlocks ONLY those cleared front tiles/veins while keeping zombie-occupied rear tiles locked!
        use_tesla = self.strictness > 0.05
        cov_eff = self.reg_power_cov if use_tesla else torch.ones_like(self.reg_power_cov)
        safe_f = self.reg_safe_frac if use_tesla else torch.maximum(self.reg_safe_frac, self.reg_controlled.float())
        safe_res = self.reg_safe_res_frac if use_tesla else torch.maximum(self.reg_safe_res_frac, self.reg_controlled.float().unsqueeze(-1))

        # Strict Voronoi Non-Encroachment: AI never builds civil/economic structures in Human territory
        ai_build_ctrl = self.reg_valid & (safe_f >= 0.18) & (~self.reg_human_voronoi) & (~self.reg_ally_owned)
        ai_gather_ctrl = ai_build_ctrl

        # Effective land, food & mineral capacities gated by BOTH 2D Tesla Power Coverage (`cov_eff`) AND real cleared safe fraction!
        reg_ar = torch.arange(MAX_REGIONS, device=dev).unsqueeze(0)
        is_home_mask = reg_ar == self.home_reg.unsqueeze(1)
        powered_for_build = cov_eff >= 0.35

        if self.spatial_sim is not None and use_tesla:
            h_clr_r = self.spatial_sim.home_cleared_r
            outer_vein_cleared = (h_clr_r >= 16.2).unsqueeze(1)
        else:
            outer_vein_cleared = torch.ones((B, 1), dtype=torch.bool, device=dev)

        # Tesla placed inside the cleared portion of a region powers `min(cov_eff, safe_f)` of the region's buildable land!
        eff_cov_safe = torch.minimum(cov_eff, safe_f)
        eff_house_cap = ((self.reg_static[:, :, 1] - self.reg_ally_house_grab) * eff_cov_safe).clamp(min=0.0)
        eff_open_houses = (eff_house_cap - self.reg_houses).clamp(min=0.0)

        # Real Vanilla Pre-Farm Food Cap: HunterCottage/FishermanCottage have exclusion radius (~2..4 huts in inner core)
        # until `WoodWorkshop -> TechFarms` (`econ_tech >= 1`) unlocks full Farm grassland capacity (always strictly > pre-Farm)!
        food_safe = torch.where(is_home_mask, torch.maximum(safe_res[:, :, 0], safe_f.clamp(min=0.72)), safe_res[:, :, 0])
        eff_food_cov = torch.minimum(cov_eff, food_safe)
        pre_farm_cap = torch.ceil((self.reg_static[:, :, 3].clamp(min=2.0, max=5.0)) * eff_food_cov).clamp(min=0.0) * powered_for_build.float()
        farm_cap = torch.maximum(
            pre_farm_cap + 1.5 * powered_for_build.float() * (food_safe >= 0.25).float(),
            ((self.reg_static[:, :, 3] + 2.0 - 0.30 * self.reg_ally_house_grab) * eff_food_cov).clamp(min=0.0),
        )
        eff_food_cap = torch.where((self.econ_tech >= 1).unsqueeze(1), farm_cap, pre_farm_cap)

        wood_cov_req = torch.where(
            is_home_mask & self.home_wood_needs_tesla.unsqueeze(1),
            torch.full_like(cov_eff, 0.70),
            torch.full_like(cov_eff, 0.35),
        )
        wood_safe = torch.where(is_home_mask & (~self.home_wood_needs_tesla.unsqueeze(1)), torch.maximum(safe_res[:, :, 1], torch.full_like(safe_f, 0.50)), safe_res[:, :, 1])
        wood_powered = (cov_eff >= wood_cov_req) & ((~(is_home_mask & self.home_wood_needs_tesla.unsqueeze(1))) | outer_vein_cleared)
        eff_wood_cap = ((self.reg_static[:, :, 2] / 8.0) * torch.minimum(cov_eff, wood_safe)).clamp(min=0.0) * wood_powered.float()

        # Exact per-map CC energy reachability for Stone / Iron / Gold / Oil + real cleared-vein fraction!
        stone_cov_req = torch.where(
            is_home_mask & self.home_stone_needs_tesla.unsqueeze(1),
            torch.full_like(cov_eff, 0.70),
            torch.full_like(cov_eff, 0.35),
        )
        stone_powered = (cov_eff >= stone_cov_req) & ((~(is_home_mask & self.home_stone_needs_tesla.unsqueeze(1))) | outer_vein_cleared)
        stone_safe = torch.where(is_home_mask & (~self.home_stone_needs_tesla.unsqueeze(1)), torch.ones_like(safe_f), safe_res[:, :, 2])
        iron_cov_req = torch.where(
            is_home_mask & self.home_iron_needs_tesla.unsqueeze(1),
            torch.full_like(cov_eff, 0.70),
            torch.full_like(cov_eff, 0.35),
        )
        iron_powered = (cov_eff >= iron_cov_req) & ((~(is_home_mask & self.home_iron_needs_tesla.unsqueeze(1))) | outer_vein_cleared)
        iron_safe = torch.where(is_home_mask & (~self.home_iron_needs_tesla.unsqueeze(1)), torch.ones_like(safe_f), safe_res[:, :, 3])
        oil_safe = safe_res[:, :, 4]
        raw_stone_rem = (self.reg_static[:, :, 4] - self.reg_ally_mine_grab[:, :, 0]).clamp(min=0.0)
        raw_iron_rem = (self.reg_static[:, :, 5] - self.reg_ally_mine_grab[:, :, 1]).clamp(min=0.0)
        raw_gold_rem = self.reg_static[:, :, 6].clamp(min=0.0)
        raw_oil_rem = (self.reg_static[:, :, 7] - self.reg_ally_mine_grab[:, :, 2]).clamp(min=0.0)
        eff_stone_cap = torch.where(stone_safe >= 0.25, torch.ceil((raw_stone_rem * stone_safe).clamp(min=0.0) - 1e-4).clamp(min=0.0), torch.zeros_like(raw_stone_rem)) * stone_powered.float()
        eff_iron_cap = torch.where(iron_safe >= 0.25, torch.ceil((raw_iron_rem * iron_safe).clamp(min=0.0) - 1e-4).clamp(min=0.0), torch.zeros_like(raw_iron_rem)) * iron_powered.float()
        eff_gold_cap = torch.where(stone_safe >= 0.25, torch.ceil((raw_gold_rem * stone_safe).clamp(min=0.0) - 1e-4).clamp(min=0.0), torch.zeros_like(raw_gold_rem)) * stone_powered.float()
        eff_oil_cap = torch.where(oil_safe >= 0.25, torch.ceil((raw_oil_rem * oil_safe).clamp(min=0.0) - 1e-4).clamp(min=0.0), torch.zeros_like(raw_oil_rem)) * powered_for_build.float()

        # Exact Vanilla Housing: In-Place Upgrade delta (`max(0, target - source)`) OR New Dwelling on open tiles
        mkt_food_mul = torch.where(self.market_built, MARKET_EFF_FOOD_MUL, 1.0)
        aff_upg_stn = (
            (self.econ_tech >= 4)
            & (gold >= UPG_COTTAGE_TO_STONE_GOLD)
            & (wood >= UPG_COTTAGE_TO_STONE_WOOD)
            & (stone >= UPG_COTTAGE_TO_STONE_STONE)
            & (self.food_free >= (STONEHOUSE_FOOD_NEED - COTTAGE_FOOD_NEED) * mkt_food_mul)
            & (self.energy_free >= (STONEHOUSE_ENERGY_NEED - COTTAGE_ENERGY_NEED) * self.energy_mul)
        ).unsqueeze(1) & (self.reg_cottages >= 1.0)
        aff_upg_cot = (
            (self.econ_tech >= 2)
            & (gold >= UPG_TENT_TO_COTTAGE_GOLD)
            & (wood >= UPG_TENT_TO_COTTAGE_WOOD)
            & (self.food_free >= (COTTAGE_FOOD_NEED - TENT_FOOD_NEED) * mkt_food_mul)
            & (self.energy_free >= (COTTAGE_ENERGY_NEED - TENT_ENERGY_NEED) * self.energy_mul)
        ).unsqueeze(1) & (self.reg_tents >= 1.0)

        h1_gold = torch.where(self.econ_tech >= 4, STONEHOUSE_GOLD_COST, torch.where(self.econ_tech >= 2, COTTAGE_GOLD_COST, TENT_GOLD_COST))
        h1_wood = torch.where(self.econ_tech >= 4, torch.full_like(gold, STONEHOUSE_WOOD_COST), torch.where(self.econ_tech >= 2, torch.full_like(gold, COTTAGE_WOOD_COST), torch.full_like(gold, TENT_WOOD_COST)))
        h1_stone = torch.where(self.econ_tech >= 4, torch.full_like(gold, STONEHOUSE_STONE_COST), torch.zeros_like(gold))
        h1_food_eff = torch.where(self.econ_tech >= 4, STONEHOUSE_FOOD_NEED, torch.where(self.econ_tech >= 2, COTTAGE_FOOD_NEED, TENT_FOOD_NEED)) * mkt_food_mul
        h1_eng = torch.where(self.econ_tech >= 4, STONEHOUSE_ENERGY_NEED, torch.where(self.econ_tech >= 2, COTTAGE_ENERGY_NEED, TENT_ENERGY_NEED)) * self.energy_mul
        aff_new_house = (
            (gold >= h1_gold)
            & (wood >= h1_wood)
            & (stone >= h1_stone)
            & (self.food_free >= h1_food_eff)
            & (self.energy_free >= h1_eng)
        ).unsqueeze(1) & (eff_open_houses >= 1.0)

        house_cand = ai_build_ctrl & powered_for_build & (aff_upg_stn | aff_upg_cot | aff_new_house)
        act_mask[:, ACT_EXPAND_HOUSING] = q_has_slot & house_cand.any(dim=1)
        tgt_mask[:, ACT_EXPAND_HOUSING, :MAX_REGIONS] = house_cand

        # Exact Vanilla Food: Farm (300G, 30W, 4E) when TechFarms unlocked & affordable,
        # WITH authentic Hunter/Fisherman (80G, 0W, 1E) fallback when wood < 30 or gold < 300 (1:1 with live!)
        aff_farm = (self.econ_tech >= 1) & (gold >= FARM_COST[0]) & (wood >= FARM_COST[1]) & (self.energy_free >= 4.0 * self.energy_mul)
        aff_hunt = (gold >= HUNTER_COST[0]) & (wood >= HUNTER_COST[1]) & (self.energy_free >= 1.0 * self.energy_mul)
        food_farm_cand = ai_gather_ctrl & powered_for_build & ((eff_food_cap - self.reg_food_built) >= 1.0) & aff_farm.unsqueeze(1)
        food_hunt_cand = ai_gather_ctrl & powered_for_build & ((pre_farm_cap - self.reg_food_built) >= 1.0) & aff_hunt.unsqueeze(1)
        food_cand = food_farm_cand | food_hunt_cand
        act_mask[:, ACT_BUILD_FOOD] = q_has_slot & food_cand.any(dim=1)
        tgt_mask[:, ACT_BUILD_FOOD, :MAX_REGIONS] = food_cand

        wood_cand = ai_gather_ctrl & powered_for_build & ((eff_wood_cap - self.reg_wood_built) >= 1.0)
        act_mask[:, ACT_BUILD_WOOD] = q_has_slot & (gold >= SAWMILL_COST[0]) & (self.workers_free >= 4.0) & (self.energy_free >= 4.0 * self.energy_mul) & wood_cand.any(dim=1)
        tgt_mask[:, ACT_BUILD_WOOD, :MAX_REGIONS] = wood_cand

        stone_cand = ai_gather_ctrl & (((eff_stone_cap - self.reg_stone_built) >= 1.0) | ((eff_gold_cap - self.reg_gold_built) >= 1.0))
        act_mask[:, ACT_BUILD_STONE] = q_has_slot & (gold >= QUARRY_STONE_COST[0]) & (wood >= QUARRY_STONE_COST[1]) & (self.workers_free >= 4.0) & (self.energy_free >= 4.0 * self.energy_mul) & stone_cand.any(dim=1)
        tgt_mask[:, ACT_BUILD_STONE, :MAX_REGIONS] = stone_cand

        iron_cand = ai_gather_ctrl & ((eff_iron_cap - self.reg_iron_built) >= 1.0)
        act_mask[:, ACT_BUILD_IRON] = q_has_slot & (gold >= QUARRY_IRON_COST[0]) & (wood >= QUARRY_IRON_COST[1]) & (self.workers_free >= 4.0) & (self.energy_free >= 4.0 * self.energy_mul) & iron_cand.any(dim=1)
        tgt_mask[:, ACT_BUILD_IRON, :MAX_REGIONS] = iron_cand

        # Oil Platforms strictly require Foundry (`facility_tier >= 3`), heavily cleared region (`>= 65%` safe or controlled), & `TechOilPlatform` (1200G on 1st)!
        oil_g_req = OIL_PLATFORM_COST[0] + torch.where(self.oil_tech_done, 0.0, TECH_OIL_PLATFORM_GOLD)
        oil_safe_ctrl = ai_build_ctrl & (self.reg_controlled | ((safe_f >= 0.65) & (oil_safe >= 0.50)))
        oil_cand = oil_safe_ctrl & (self.facility_tier.unsqueeze(1) >= 3) & ((eff_oil_cap - self.reg_oil_built) >= 1.0)
        act_mask[:, ACT_BUILD_OIL] = q_has_slot & (gold >= oil_g_req) & (stone >= OIL_PLATFORM_COST[1]) & (iron >= OIL_PLATFORM_COST[2]) & (self.workers_free >= 10.0) & (self.energy_free >= 30.0 * self.energy_mul) & oil_cand.any(dim=1)
        tgt_mask[:, ACT_BUILD_OIL, :MAX_REGIONS] = oil_cand

        # Vanilla Energy Menu: PowerPlant (800G,50W,30S,8wkr -> +160E) + MillWood (300G,20W,4wkr -> +30E) ALWAYS available!
        can_pp = (
            (self.econ_tech >= 3)
            & (gold >= POWERPLANT_COST[0])
            & (wood >= POWERPLANT_COST[1])
            & (stone >= POWERPLANT_COST[2])
            & (self.workers_free >= 8.0)
        )
        can_mill = (gold >= MILL_COST[0]) & (wood >= MILL_COST[1]) & (self.workers_free >= 4.0)
        pow_cand = ai_build_ctrl & powered_for_build
        act_mask[:, ACT_BUILD_POWER] = q_has_slot & (can_pp | can_mill) & pow_cand.any(dim=1)
        tgt_mask[:, ACT_BUILD_POWER, :MAX_REGIONS] = pow_cand

        # Exact Vanilla Facilities matching live `_pick_next_facility` (incl. WareHouse & Market separately!)
        fac_more, _fac_code, fac_g, fac_w, fac_s, fac_i, fac_wkr, fac_eng, _fac_upg, _fac_bh = self._next_facility_specs()
        act_mask[:, ACT_BUILD_TECH_FACILITY] = (
            q_has_slot & (~self.facility_pending) & fac_more
            & (gold >= fac_g) & (wood >= fac_w) & (stone >= fac_s) & (iron >= fac_i)
            & (self.workers_free >= fac_wkr) & (self.energy_free >= fac_eng) & pow_cand.any(dim=1)
        )
        tgt_mask[:, ACT_BUILD_TECH_FACILITY, :MAX_REGIONS] = pow_cand

        # Exact Vanilla Research Facility Prerequisites & `ZX.Commands.Tech*` Gold Costs
        # (`AvailableWhenEntityDisabled => false`: pausing the active Workshop disables its tech buttons until resumed!)
        not_res = q_has_slot & (~self.tech_researching)
        econ_req_fac = torch.where(self.econ_tech >= 2, 2, 1)
        econ_fac_ok = (self.facility_tier >= econ_req_fac) & ((~self.facility_paused) | (self.facility_tier > econ_req_fac))
        econ_cost = self.econ_tech_cost_lut[self.econ_tech.clamp(max=len(ECON_TECH_COSTS) - 1)]
        act_mask[:, ACT_RESEARCH_ECON_TECH] = not_res & econ_fac_ok & (self.econ_tech < 4) & (gold >= econ_cost)
        tgt_mask[:, ACT_RESEARCH_ECON_TECH] = canon_tgt

        def_req_fac = torch.where(self.def_tech >= 2, 3, torch.where(self.def_tech >= 1, 2, 1))
        def_fac_ok = (self.facility_tier >= def_req_fac) & ((~self.facility_paused) | (self.facility_tier > def_req_fac))
        def_cost = self.def_tech_cost_lut[self.def_tech.clamp(max=len(DEF_TECH_COSTS) - 1)]
        act_mask[:, ACT_RESEARCH_DEFENSE_TECH] = not_res & def_fac_ok & (self.def_tech < 3) & (gold >= def_cost)
        tgt_mask[:, ACT_RESEARCH_DEFENSE_TECH] = canon_tgt

        # Unbundled unit tech chain:
        # 0->1: TechSniper (700G, 8h, WW); 1->2: TechAdvancedUnitCenter (2000G, 8h, Foundry);
        # 2->3: TechThanatos (2000G, 8h, requires Foundry AND >= 1 AdvancedUnitCenter built!)
        unit_req_fac = torch.where(self.unit_tech >= 1, 3, 1)
        unit_fac_ok = (self.facility_tier >= unit_req_fac) & ((~self.facility_paused) | (self.facility_tier > unit_req_fac))
        unit_cost = self.unit_tech_cost_lut[self.unit_tech.clamp(max=len(UNIT_TECH_COSTS) - 1)]
        unit_can_step = (self.unit_tech < 2) | ((self.unit_tech == 2) & (self.eng_center_count >= 1.0))
        act_mask[:, ACT_RESEARCH_UNIT_TECH] = not_res & unit_fac_ok & unit_can_step & (gold >= unit_cost)
        tgt_mask[:, ACT_RESEARCH_UNIT_TECH] = canon_tgt

        coop_fac_ok = (self.facility_tier >= 2) & ((~self.facility_paused) | (self.facility_tier > 2))
        act_mask[:, ACT_RESEARCH_COOP_TECH] = not_res & coop_fac_ok & (self.coop_tech < 4) & (gold >= 800.0 + self.coop_tech.float() * 400.0)
        tgt_mask[:, ACT_RESEARCH_COOP_TECH] = canon_tgt

        # Exact Vanilla Military Production: SoldiersCenter (max 4 incl. pending) + AdvancedUnitCenter (max 2 incl. pending)
        q_act_m = self.q_rem_h > 0.0
        rax_q_m = (q_act_m & (self.q_kind == Q_BARRACKS) & (self.q_val1 < 1.5)).float().sum(dim=1)
        eng_q_m = (q_act_m & (self.q_kind == Q_BARRACKS) & (self.q_val1 >= 1.5)).float().sum(dim=1)
        can_eng_c = (
            (self.facility_tier >= 3) & (self.unit_tech >= 2) & ((self.eng_center_count + eng_q_m) < 2.0)
            & (gold >= ENG_CENTER_SPEC[0]) & (stone >= ENG_CENTER_SPEC[2]) & (iron >= ENG_CENTER_SPEC[3]) & (oil >= ENG_CENTER_SPEC[4])
            & (self.workers_free >= ENG_CENTER_SPEC[5]) & (self.energy_free >= ENG_CENTER_SPEC[6] * self.energy_mul)
        )
        can_rax_c = (
            ((self.barracks_count + rax_q_m) < 4.0)
            & (gold >= BARRACKS_SPEC[0]) & (wood >= BARRACKS_SPEC[1]) & (stone >= BARRACKS_SPEC[2])
            & (self.workers_free >= BARRACKS_SPEC[5]) & (self.energy_free >= BARRACKS_SPEC[6] * self.energy_mul)
        )
        act_mask[:, ACT_BUILD_MILITARY_PROD] = q_has_slot & (can_eng_c | can_rax_c) & pow_cand.any(dim=1)
        tgt_mask[:, ACT_BUILD_MILITARY_PROD, :MAX_REGIONS] = pow_cand

        # Exact Vanilla Unit Training Costs & `ZXCommand` OilProduction >= -OilGen gate
        has_rax = (self.barracks_count >= 1.0) & (self.train_queued[:, :3].sum(dim=1) < self.barracks_count * 5.0)
        act_mask[:, ACT_TRAIN_RANGER] = has_rax & (gold >= 120.0) & (wood >= 2.0) & (self.workers_free >= 1.0)
        tgt_mask[:, ACT_TRAIN_RANGER] = canon_tgt

        act_mask[:, ACT_TRAIN_SOLDIER] = has_rax & (gold >= 240.0) & (iron >= 2.0) & (self.workers_free >= 1.0) & (self.food_free >= 1.0)
        tgt_mask[:, ACT_TRAIN_SOLDIER] = canon_tgt

        act_mask[:, ACT_TRAIN_SNIPER] = has_rax & (self.unit_tech >= 1) & (gold >= 300.0) & (wood >= 2.0) & (iron >= 2.0) & (self.workers_free >= 1.0) & (self.food_free >= 1.0)
        tgt_mask[:, ACT_TRAIN_SNIPER] = canon_tgt

        oil_unit_up = torch.where(self.coop_tech >= 3, UNIT_THANATOS_OIL_UPKEEP * 0.5, UNIT_THANATOS_OIL_UPKEEP)
        wh_mul_m = torch.where(self.warehouse_count >= 1.0, WAREHOUSE_EFF_RES_MUL, 1.0)
        net_oil_prod = self.res_income_8h[:, 3] * wh_mul_m - (self.army[:, 3] + self.train_queued[:, 3]) * oil_unit_up
        has_eng = (self.eng_center_count >= 1.0) & (self.train_queued[:, 3] < self.eng_center_count * 5.0)
        act_mask[:, ACT_TRAIN_HEAVY_AOE] = (
            has_eng & (self.facility_tier >= 3) & (self.unit_tech >= 3)
            & (gold >= 600.0) & (iron >= 10.0) & (oil >= 20.0)
            & (self.workers_free >= 1.0) & (self.food_free >= 2.0)
            & (net_oil_prod >= oil_unit_up)
        )
        tgt_mask[:, ACT_TRAIN_HEAVY_AOE] = canon_tgt

        # Anti-Dummy-Wall Fog Rule + Real Tesla Power-Grid Edge Reachability (`inner_cov >= 0.65`!)
        u_e = self.chk_edges[:, :, 0].clamp(0, MAX_REGIONS - 1)
        v_e = self.chk_edges[:, :, 1].clamp(0, MAX_REGIONS - 1)
        u_exp = torch.gather(self.reg_explored, 1, u_e)
        v_exp = torch.gather(self.reg_explored, 1, v_e)
        u_ctrl = torch.gather(self.reg_controlled, 1, u_e)
        v_ctrl = torch.gather(self.reg_controlled, 1, v_e)
        u_cov = torch.gather(cov_eff, 1, u_e)
        v_cov = torch.gather(cov_eff, 1, v_e)
        inner_reg_c = torch.where(u_ctrl, u_e, v_e)
        inner_cov = torch.where(u_ctrl, u_cov, v_cov)
        inner_exp = torch.where(u_ctrl, u_exp, v_exp)
        # Home region needs 1 Tesla beyond CC (`>= 0.65` when `home_stone_needs_tesla` else `0.65`);
        # newly cleared outer regions only need 1 Tesla Tower (`>= 0.40`, 11.2h) to fortify their new outer chokes!
        fort_cov_req = torch.where(
            inner_reg_c == self.home_reg.unsqueeze(1),
            torch.full_like(inner_cov, 0.65),
            torch.full_like(inner_cov, 0.40),
        )

        touches_ctrl = u_ctrl | v_ctrl
        is_frontier = u_ctrl ^ v_ctrl
        both_explored = (u_exp >= 0.65) & (v_exp >= 0.65)
        # Every active frontier passage (`is_frontier`) can ALWAYS be walled/fortified in real TAB
        # (wide open plains/wasteland gaps dilute turret coverage `8.5/w_span`, NEVER banned from walling!);
        # interior (`~is_frontier`) anti-dummy-wall guard still requires anchor or narrow gap `<= 14`.
        true_anchored = is_frontier | (self.chk_static[:, :, 3] >= 0.5) | (self.chk_static[:, :, 0] <= 14.0)
        # Honest 24h wave-warning window (matches official ~8-10h HUD countdown banner + ~12-16h march time!)
        hrs_w_now = (self.next_wave_hour - self.hour).clamp(min=0)
        since_w_now = self.hour - self.last_wave_hour
        active_w_now = (
            (self.spatial_sim.active_wave_remaining_btk > 0.5)
            if self.spatial_sim is not None
            else torch.zeros(B, dtype=torch.bool, device=dev)
        )
        wave_warn_m = (hrs_w_now <= 24) | active_w_now
        wave_gar_win = wave_warn_m | ((self.last_wave_hour >= 0) & (since_w_now <= 12))
        eff_wave_ang_m = torch.where(active_w_now, self.active_wave_angle, self.wave_angle)
        home_xy_m = self.reg_cent[b_idx, self.home_reg].unsqueeze(1)
        chk_xy_m = self.chk_static[:, :, 1:3] - home_xy_m
        chk_ang_m = torch.atan2(chk_xy_m[:, :, 1], chk_xy_m[:, :, 0])
        wave_align_m = 0.5 + 0.5 * torch.cos(chk_ang_m - eff_wave_ang_m.unsqueeze(1))

        # Human-Authentic Fortification Mask:
        # - Peacetime (`prog < 0.65` & non-wave flank): deploy standalone WatchTowerWood (`120G+10W`), standalone
        #   Ballista (`def_tech>=1`), OR upgrade outpost with ShockingTower (`def_tech>=2, aoe<12`) / Executor (`def_tech>=3, aoe<24`)
        #   with NO premature walls!
        # - Wave-Time on incoming flank (`wave_warn_m & align >= 0.65`) or Pre-Final-Swarm (`prog >= 0.65`):
        #   allow TrapStakes carpet on Wave 1-2 (`def_tech==0, WW built`) OR direct emergency Wood/Stone Wall + turret!
        prog_m = (self.hour.float() / self.max_hours.float().clamp(min=1.0)).clamp(0.0, 1.0)
        is_late_seal_m = prog_m >= 0.65
        is_wave_chk_m = wave_warn_m.unsqueeze(1) & (wave_align_m >= 0.65)
        needs_wall_m = is_late_seal_m.unsqueeze(1) | is_wave_chk_m

        has_sawmill_m = self.reg_wood_built.sum(dim=1) >= 1.0
        total_army_pre = self.army.sum(dim=1)
        # Never allow Day-1 WatchTowerWood to burn starting 20W before a Sawmill exists or without real troops to man it!
        aff_wt = has_sawmill_m & (total_army_pre >= 8.0) & (gold >= WATCH_TOWER_WOOD_COST[0]) & (wood >= 30.0)
        trap_g_req = TRAP_STAKES_PATCH_COST[0] + torch.where(self.trap_tech_done, 0.0, TRAP_STAKES_TECH_GOLD)
        aff_trap = (self.def_tech == 0) & (self.facility_tier >= 1) & (self.wave_index <= 2) & (gold >= trap_g_req) & (wood >= TRAP_STAKES_PATCH_COST[1])
        # Exact span-scaled Wood & Stone Wall affordability per choke (`WallWood=10G+3W`, `GateWood=50G+10W`, `WallStone=30G+3S`, `GateStone=200G+3W+6S`)
        w_span_m = self.chk_static[:, :, 0].clamp(3.0, 18.0)
        n_w_m = (w_span_m - 3.0).clamp(min=2.0)
        n_w2_m = w_span_m.clamp(min=4.0)
        ww_g = GATE_WOOD_COST[0] + n_w_m * WALL_WOOD_TILE_COST[0]
        ww_w = GATE_WOOD_COST[1] + n_w_m * WALL_WOOD_TILE_COST[1]
        ww2_g = n_w2_m * WALL_WOOD_TILE_COST[0]
        ww2_w = n_w2_m * WALL_WOOD_TILE_COST[1]
        sw1_g = GATE_STONE_COST[0] + n_w_m * WALL_STONE_TILE_COST[0]
        sw1_w = torch.full_like(w_span_m, GATE_STONE_COST[1])
        sw1_s = GATE_STONE_COST[2] + n_w_m * WALL_STONE_TILE_COST[1]
        sw2_g = n_w2_m * WALL_STONE_TILE_COST[0]
        sw2_s = n_w2_m * WALL_STONE_TILE_COST[1]

        has_sw_m = (self.def_tech >= 2).unsqueeze(1)
        need_wall_g = torch.where(
            has_sw_m,
            torch.where(self.chk_wall_tier < 1.8, sw1_g, sw2_g),
            torch.where(self.chk_wall_tier < 0.5, ww_g, ww2_g),
        )
        need_wall_w = torch.where(
            has_sw_m,
            torch.where(self.chk_wall_tier < 1.8, sw1_w, torch.zeros_like(sw1_w)),
            torch.where(self.chk_wall_tier < 0.5, ww_w, ww2_w),
        )
        need_wall_s = torch.where(
            has_sw_m,
            torch.where(self.chk_wall_tier < 1.8, sw1_s, sw2_s),
            torch.zeros_like(sw1_s),
        )
        aff_wall_line = (gold.unsqueeze(1) >= need_wall_g) & (wood.unsqueeze(1) >= need_wall_w) & (stone.unsqueeze(1) >= need_wall_s)

        aff_bal = (self.def_tech >= 1) & (gold >= BALLISTA_SPEC[0]) & (wood >= BALLISTA_SPEC[1]) & (self.workers_free >= BALLISTA_SPEC[5]) & (self.energy_free >= BALLISTA_SPEC[6] * self.energy_mul)
        aff_shk = (self.def_tech >= 2) & (gold >= SHOCK_SPEC[0]) & (wood >= SHOCK_SPEC[1]) & (stone >= SHOCK_SPEC[2]) & (self.workers_free >= SHOCK_SPEC[5]) & (self.energy_free >= SHOCK_SPEC[6] * self.energy_mul)
        aff_exe = (self.def_tech >= 3) & (gold >= EXECUTOR_SPEC[0]) & (iron >= EXECUTOR_SPEC[3]) & (oil >= EXECUTOR_SPEC[4]) & (self.workers_free >= EXECUTOR_SPEC[5]) & (self.energy_free >= EXECUTOR_SPEC[6] * self.energy_mul)
        aff_turret = aff_bal | aff_shk | aff_exe

        outpost_dps = self.chk_single_dps + self.chk_aoe_dps
        turret_upgrade_ok = (
            ((self.def_tech >= 1).unsqueeze(1) & (outpost_dps < 4.5) & aff_turret.unsqueeze(1))
            | ((self.def_tech >= 2).unsqueeze(1) & (self.chk_aoe_dps < 16.8) & (aff_shk | aff_exe).unsqueeze(1))
            | ((self.def_tech >= 3).unsqueeze(1) & (self.chk_aoe_dps < 33.6) & aff_exe.unsqueeze(1))
        )
        peacetime_ok = (
            ((self.def_tech == 0).unsqueeze(1) & (self.chk_wt_cnt < 1.0) & (outpost_dps < 1.2) & (self.chk_wall_tier < 0.5) & aff_wt.unsqueeze(1))
            | turret_upgrade_ok
        )
        # Wall tiers: 0.0=none, 1.0=SingleWood, 1.5=DoubleWood, 2.0=SingleStone, 3.0=DoubleStone
        max_wall_tier = torch.where(self.def_tech == 0, 1.0, torch.where(self.def_tech == 1, 1.5, 3.0)).unsqueeze(1)
        wave_trap_ok = is_wave_chk_m & aff_trap.unsqueeze(1) & (self.chk_trap_hp < 300.0)
        wall_mode_ok = (
            wave_trap_ok
            | ((self.chk_wall_tier < max_wall_tier) & aff_wall_line)
            | ((self.chk_wall_tier >= max_wall_tier) & turret_upgrade_ok)
        )
        chk_mode_ok = torch.where(needs_wall_m, wall_mode_ok, peacetime_ok)
        q_is_fort = (self.q_rem_h > 0.0) & (
            (self.q_kind == Q_FORTIFY_CHK) | (self.q_kind == Q_OUTPOST_CHK) | (self.q_kind == Q_TRAP_CHK)
        )
        pending_fort_chk = torch.zeros((B, MAX_CHOKEPOINTS), dtype=torch.bool, device=dev)
        if q_is_fort.any():
            pb_f, ps_f = torch.nonzero(q_is_fort, as_tuple=True)
            pending_fort_chk[pb_f, self.q_tgt[pb_f, ps_f].clamp(0, MAX_CHOKEPOINTS - 1)] = True
        fort_cand = self.chk_valid & touches_ctrl & both_explored & true_anchored & (inner_cov >= fort_cov_req) & chk_mode_ok & (~pending_fort_chk)
        act_mask[:, ACT_FORTIFY_CHOKEPOINT] = q_has_slot & fort_cand.any(dim=1)
        tgt_mask[:, ACT_FORTIFY_CHOKEPOINT, MAX_REGIONS:] = fort_cand

        not_cur_gar = torch.arange(MAX_CHOKEPOINTS, device=dev).unsqueeze(0) != self.garrisoned_chk.unsqueeze(1)
        gar_cand = self.chk_valid & touches_ctrl & (inner_exp >= 0.30) & not_cur_gar
        total_army = self.army.sum(dim=1)
        has_gar = self.garrisoned_chk >= 0
        cur_gar_idx = self.garrisoned_chk.clamp(0, MAX_CHOKEPOINTS - 1).unsqueeze(1)
        cur_gar_valid_fr = has_gar & torch.gather(self.chk_valid & is_frontier, 1, cur_gar_idx).squeeze(1)
        cur_gar_align = torch.gather(wave_align_m, 1, cur_gar_idx).squeeze(1)
        cur_gar_wave_ok = cur_gar_valid_fr & (cur_gar_align >= 0.72)
        deployed_tot = self.sq_units.sum(dim=(1, 2))
        free_tot_m = (total_army - deployed_tot).clamp(min=0.0)
        gar_needed = (wave_gar_win & (~cur_gar_wave_ok)) | ((~wave_gar_win) & (~cur_gar_valid_fr))
        gar_cd_ok = (self.hour - self.last_garrison_h) >= 8
        # v23 Multi-Squad Garrison: during waves, full army rallies (`>= 4`); during peacetime, free home reserves
        # beyond skeleton sentries can garrison a choke WITHOUT cancelling active offensive clearing squads!
        pwr_gar_m = (self.energy_free >= 0.0).float().unsqueeze(1)
        is_fort_gar = (self.chk_wall_tier >= 0.5) | (((self.chk_single_dps + self.chk_aoe_dps) * pwr_gar_m) >= 1.5) | (self.chk_trap_hp >= 200.0)
        n_open_gar = (self.chk_valid & is_frontier & (~is_fort_gar)).float().sum(dim=1)
        min_peace_gar = (n_open_gar + 2.0).clamp(5.0, 7.0)
        gar_ready = torch.where(wave_gar_win, (total_army >= 4.0) | (hrs_w_now <= 24), free_tot_m >= min_peace_gar)
        act_mask[:, ACT_GARRISON_CHOKEPOINT] = gar_needed & gar_cd_ok & gar_ready & gar_cand.any(dim=1)
        tgt_mask[:, ACT_GARRISON_CHOKEPOINT, MAX_REGIONS:] = gar_cand

        # Explicit 2D Tesla Tower Grid Expansion (`ACT_EXPAND_TESLA = 26`, `300G + 20W + 1 wkr + 6h`)!
        # Progressive safe-frontier cap: unlocks 1 Tesla into any `>=18%` cleared region, and gates additional Teslas
        # strictly on real cleared fraction (`safe_f + 0.15`, never blindly stretching into zombie-occupied tiles!).
        q_is_tesla = (self.q_rem_h > 0) & (self.q_kind == Q_TESLA)
        pending_tesla_cnt = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        if q_is_tesla.any():
            pending_tesla_cnt.scatter_add_(1, self.q_tgt.clamp(0, MAX_REGIONS - 1), q_is_tesla.float())
        eff_tesla_cov = (cov_eff + pending_tesla_cnt * 0.45).clamp(max=1.0)
        has_powered_nb = torch.bmm(self.reg_adj.float(), (eff_tesla_cov >= 0.40).float().unsqueeze(-1)).squeeze(-1) > 0
        home_t_min = torch.where(
            self.home_wood_needs_tesla | self.home_stone_needs_tesla | self.home_iron_needs_tesla,
            torch.full((B,), 0.75, device=dev),
            torch.full((B,), 0.65, device=dev),
        ).unsqueeze(1)
        safe_tesla_cap = torch.where(
            is_home_mask,
            torch.maximum((safe_f + 0.15).clamp(max=0.95), home_t_min),
            (safe_f + 0.15).clamp(min=0.40, max=0.95),
        )
        tesla_cand = (
            ai_build_ctrl
            & (eff_tesla_cov < safe_tesla_cap)
            & ((eff_tesla_cov >= 0.35) | has_powered_nb)
        )
        act_mask[:, ACT_EXPAND_TESLA] = (
            q_has_slot
            & (gold >= TESLA_TOWER_COST[0])
            & (wood >= TESLA_TOWER_COST[1])
            & (self.workers_free >= 1.0)
            & tesla_cand.any(dim=1)
        )
        tgt_mask[:, ACT_EXPAND_TESLA, :MAX_REGIONS] = tesla_cand

        # v23 Completely Free Multi-Squad Clearing (`K_SQUADS = 6`):
        # - ZERO `total_army >= 6.0` hard lock (model may freely send 2 Rangers on Day 1-2 to push a front!)
        # - ZERO serial `active_clear_reg < 0` lock (model may freely split army across up to 6 independent fronts!)
        z_btk_clr = (
            torch.matmul(self.reg_zombies, self.btk_weights)
            + self.reg_mutants * MUTANT_BTK_WEIGHT
            + self.reg_giants * GIANT_BTK_WEIGHT
        )
        safe_adj_src = self.reg_controlled | (safe_f >= 0.18)
        adj_to_safe = torch.bmm(self.reg_adj.float(), safe_adj_src.float().unsqueeze(-1)).squeeze(-1) > 0
        sq_valid_m = self.sq_reg >= 0
        in_active_sq_f = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        if sq_valid_m.any():
            in_active_sq_f.scatter_add_(1, self.sq_reg.clamp(0, MAX_REGIONS - 1), sq_valid_m.float())
        in_active_sq = in_active_sq_f > 0.5
        max_sq_sz = self.sq_units.sum(dim=-1).max(dim=1).values
        can_new_front = (free_tot_m >= 1.0) | (max_sq_sz >= 4.0)
        can_rein_front = free_tot_m >= 2.0
        clear_cand = (
            self.reg_valid
            & (~self.reg_ally_owned)
            & (self.reg_explored >= 0.15)
            & ((z_btk_clr > 0.5) | (self.reg_doom_hp > 0.0))
            & (adj_to_safe | (safe_f >= 0.15))
            & (
                ((~in_active_sq) & can_new_front.unsqueeze(1))
                | (in_active_sq & can_rein_front.unsqueeze(1))
            )
        )
        no_active_wave = (
            (self.spatial_sim.active_wave_remaining_btk <= 5.0)
            if self.spatial_sim is not None
            else torch.ones(B, dtype=torch.bool, device=dev)
        )
        wave_far_enough = (self.next_wave_hour - self.hour) > 24
        act_mask[:, ACT_CLEAR_REGION] = no_active_wave & wave_far_enough & clear_cand.any(dim=1)
        tgt_mask[:, ACT_CLEAR_REGION, :MAX_REGIONS] = clear_cand

        # Per-Squad Retreat-for-Silence: unlocks whenever ANY active squad fights under noise >= 95 (recalls ONLY that squad!)
        sq_has_any = sq_valid_m.any(dim=1)
        sq_noise = torch.where(
            sq_valid_m,
            torch.gather(self.reg_noise, 1, self.sq_reg.clamp(0, MAX_REGIONS - 1)),
            torch.zeros((B, K_SQUADS), dtype=torch.float32, device=dev),
        )
        noisy_sq_f = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        if (sq_valid_m & (sq_noise >= 95.0)).any():
            noisy_sq_f.scatter_add_(1, self.sq_reg.clamp(0, MAX_REGIONS - 1), (sq_valid_m & (sq_noise >= 95.0)).float())
        noisy_sq_reg = noisy_sq_f > 0.5
        noisy_reg = self.reg_valid & (self.reg_noise >= 95.0)
        ret_tgt = torch.where(
            noisy_sq_reg.any(dim=1, keepdim=True),
            noisy_sq_reg,
            torch.where(in_active_sq.any(dim=1, keepdim=True), in_active_sq, canon_tgt[:, :MAX_REGIONS]),
        )
        ret_cd_ok = (self.hour - self.last_retreat_h) >= 2
        act_mask[:, ACT_RETREAT_SILENCE] = ret_cd_ok & sq_has_any & (noisy_sq_reg.any(dim=1) | noisy_reg.any(dim=1))
        tgt_mask[:, ACT_RETREAT_SILENCE, :MAX_REGIONS] = ret_tgt

        u_ally = torch.gather(self.reg_ally_owned, 1, u_e)
        v_ally = torch.gather(self.reg_ally_owned, 1, v_e)
        cor_onehot = torch.arange(MAX_CHOKEPOINTS, device=dev).unsqueeze(0) == self.ally_corridor_chk.unsqueeze(1)
        ally_chk = self.chk_valid & (u_ally | v_ally | cor_onehot)
        act_mask[:, ACT_DISPATCH_SQUAD_TO_ALLY] = (
            self.has_ally_cc
            & (total_army >= 5.0)
            & ((self.ally_pressure > 0.12) | self.ally_exiled)
            & ally_chk.any(dim=1)
        )
        tgt_mask[:, ACT_DISPATCH_SQUAD_TO_ALLY, MAX_REGIONS:] = ally_chk

        act_mask[:, ACT_TRANSFER_SURPLUS_TO_ALLY] = (
            self.has_ally_cc
            & (~self.ally_exiled)
            & (gold >= 650.0)
            & (((self.facility_tier >= 4) & (self.ally_pressure > 0.10)) | self.ally_revived_need_grant)
        )
        tgt_mask[:, ACT_TRANSFER_SURPLUS_TO_ALLY] = canon_tgt

        # Exact `TheGreatTelescope` build cost (7000G / 100W / 100S / 150I) split into 7 installments (`+0.15` each)
        act_mask[:, ACT_CONTRIBUTE_WONDER] = (
            (self.facility_tier >= 3) & (self.wonder_progress < 1.0)
            & (gold >= 1000.0) & (wood >= 15.0) & (stone >= 15.0) & (iron >= 20.0)
        )
        tgt_mask[:, ACT_CONTRIBUTE_WONDER] = canon_tgt

        # Exact Vanilla `ZX.Commands.PauseProduction` (30) & `ZX.Commands.ResumeProduction` (31) (`ZXRules.dat` `CanBeDisabled=Y`):
        # ONLY resource extractors (`Sawmill` 4Wk/4E, `Quarry` 4Wk/4E, `OilPlatform` 10Wk/30E) have `CanBeDisabled=Y`!
        # Workshops (`WoodWorkshop`/`StoneWorkshop`/`Foundry`) and `SoldiersCenter`/`AdvancedUnitCenter` have `CanBeDisabled=False`!
        act_q_r = ((self.reg_stone_built + self.reg_iron_built + self.reg_gold_built) - self.reg_quarry_paused) >= 0.99
        act_w_r = (self.reg_wood_built - self.reg_wood_paused) >= 0.99
        act_o_r = (self.reg_oil_built - self.reg_oil_paused) >= 0.99
        pause_cand = self.reg_valid & self.reg_controlled & (act_q_r | act_w_r | act_o_r)
        cd_ready = self.pause_toggle_cd_h <= 0.01
        act_mask[:, ACT_PAUSE_FACILITY] = cd_ready & pause_cand.any(dim=1)
        tgt_mask[:, ACT_PAUSE_FACILITY, :MAX_REGIONS] = pause_cand

        aff_res_4 = ((self.workers_free >= 4.0) & (self.energy_free >= 4.0 * self.energy_mul)).unsqueeze(1)
        aff_res_oil = ((self.workers_free >= 10.0) & (self.energy_free >= 30.0 * self.energy_mul)).unsqueeze(1)
        res_w_r = (self.reg_wood_paused >= 0.99) & aff_res_4
        res_q_r = (self.reg_quarry_paused >= 0.99) & aff_res_4
        res_o_r = (self.reg_oil_paused >= 0.99) & aff_res_oil
        resume_cand = self.reg_valid & self.reg_controlled & (res_w_r | res_q_r | res_o_r)
        act_mask[:, ACT_RESUME_FACILITY] = cd_ready & resume_cand.any(dim=1)
        tgt_mask[:, ACT_RESUME_FACILITY, :MAX_REGIONS] = resume_cand

        # Vanilla Mayor popup exclusivity (matches live `run_live_ai_match.py` L654)
        if self.mayor_pending.any():
            mp = self.mayor_pending
            act_mask[mp] = False
            act_mask[mp, ACT_SELECT_MAYOR_LEFT] = True
            act_mask[mp, ACT_SELECT_MAYOR_RIGHT] = True

        has_any_tgt = tgt_mask.any(dim=-1)
        act_mask = act_mask & has_any_tgt
        act_mask[:, ACT_WAIT_SAVE_GOLD] = True
        tgt_mask[:, ACT_WAIT_SAVE_GOLD] = canon_tgt
        return act_mask, tgt_mask

    def observe(self) -> EnvStepBatch:
        B = self.B
        dev = self.device
        act_mask, tgt_mask = self._compute_masks()

        g = torch.zeros((B, GLOBAL_FEAT_DIM), dtype=torch.float32, device=dev)
        meta = self.c_meta[self.map_idx]
        wh_mul = torch.where(self.warehouse_count >= 1.0, WAREHOUSE_EFF_RES_MUL, 1.0)
        net_gold = self._net_gold_8h()

        g[:, 0] = self.noise_mul
        g[:, 1] = self.energy_mul
        g[:, 2] = self.max_hours.float() / 2400.0
        hrs_to_wave = (self.next_wave_hour - self.hour).clamp(min=0).float()
        active_w_obs = (
            (self.spatial_sim.active_wave_remaining_btk > 0.5)
            if self.spatial_sim is not None
            else torch.zeros(B, dtype=torch.bool, device=dev)
        )
        # Honest 24h wave-direction warning window + active spatial wave combat tracking
        wave_warn = ((hrs_to_wave <= 24.0) | active_w_obs).float()
        eff_wave_ang = torch.where(active_w_obs, self.active_wave_angle, self.wave_angle)
        g[:, 3] = torch.where(active_w_obs, torch.zeros_like(hrs_to_wave), hrs_to_wave) / 240.0
        g[:, 4] = self.pop_scale
        g[:, 5] = meta[:, 10] / 8.0
        g[:, 6] = meta[:, 11] / 6.0
        g[:, 7] = self.hour.float() / self.max_hours.float().clamp(min=1.0)
        g[:, 8] = torch.cos(eff_wave_ang) * wave_warn
        g[:, 9] = torch.sin(eff_wave_ang) * wave_warn
        g[:, 10:15] = torch.log1p(self.stock.clamp(min=0.0)) / 8.0
        g[:, 15] = net_gold / 400.0
        obs_res_inc = self.res_income_8h * wh_mul.unsqueeze(1)
        obs_res_inc[:, 0] = obs_res_inc[:, 0] - self.building_wood_upkeep_8h
        g[:, 16:20] = obs_res_inc / 40.0
        g[:, 20] = torch.log1p(self.colonists) / 8.0
        g[:, 21] = self.workers_free / 40.0
        g[:, 22] = self.food_free / 50.0
        g[:, 23] = (self.energy_free / self.energy_mul) / 60.0  # Theme-adjusted effective energy headroom!
        g[:, 24] = self.storage_cap / 200.0
        g[:, 25] = (self.facility_tier.float() + self.bank_built.float()) / 4.0
        g[:, 26] = self.econ_tech.float() / 4.0
        g[:, 27] = self.def_tech.float() / 3.0
        g[:, 28] = self.unit_tech.float() / 3.0
        g[:, 29] = self.coop_tech.float() / 4.0
        q_act_o = self.q_rem_h > 0.0
        rax_q_o = (q_act_o & (self.q_kind == Q_BARRACKS)).float().sum(dim=1)
        g[:, 30] = (self.barracks_count + self.eng_center_count + rax_q_o) / 5.0
        g[:, 31:35] = torch.log1p(self.army) / 5.0
        g[:, 35] = self.mayor_pending.float()
        g[:, 36] = self.cc_hp
        g[:, 37] = torch.where(self.has_ally_cc, self.ally_cc_hp, torch.zeros_like(self.ally_cc_hp))
        g[:, 38] = (torch.log1p(self.ally_threat_btk) / 6.8).clamp(0.0, 1.5)
        g[:, 39] = ((self.ally_ping_choke >= 0) | self.ally_exiled).float()
        g[:, 40] = self.wonder_progress
        g[:, 41] = self.telescope_done.float()
        g[:, 42] = self.squad_transit_h / 10.0  # March transit hours remaining!
        g[:, 43] = self.reg_safe_frac.sum(dim=1) / 20.0
        g[:, 44] = self.reg_explored.mean(dim=1)
        g[:, 45] = ((self.q_rem_h > 0).float().sum(dim=1) / 12.0).clamp(max=2.0)
        g[:, 46] = self.train_queued.sum(dim=1) / 15.0
        g[:, 47] = self.ally_persona.float() / 4.0
        # Stage-B3/Path-A fog-honest blueprint macro summary (`[48..53]`, strictly aggregated over explored regions!)
        exp = self.reg_explored
        vis_gate = (exp >= 0.15).float()
        bp_r = self.c_bp_reg[self.map_idx, self.ai_slot]
        t1_vis_mask = vis_gate * (self.reg_dist_self <= 52.0).float()
        vis_t1_h = (bp_r[:, :, 0] * t1_vis_mask).sum(dim=1)
        vis_tot_h = (bp_r[:, :, 0] * vis_gate).sum(dim=1)
        vis_tot_cores = (bp_r[:, :, 1] * vis_gate).sum(dim=1)
        vis_tot_farms = (bp_r[:, :, 2] * vis_gate).sum(dim=1)
        vis_tot_w = (bp_r[:, :, 3] * vis_gate).sum(dim=1)
        has_bp = (vis_tot_h > 0.5).float()
        tot_houses = self.reg_houses.sum(dim=1)
        built_cores = self.warehouse_count + self.market_built.float() + self.bank_built.float()
        g[:, 48] = vis_t1_h / 80.0
        g[:, 49] = vis_tot_h / 240.0
        g[:, 50] = vis_tot_farms / 30.0
        g[:, 51] = vis_tot_w / 60.0
        g[:, 52] = (tot_houses / vis_t1_h.clamp(min=20.0)).clamp(0.0, 2.0) * has_bp
        g[:, 53] = ((vis_tot_cores - built_cores).clamp(min=0.0) / 9.0) * has_bp
        # v19 exact pixel-derived CC terrain-reachability & early wood-lock danger features (`[54..57]`)
        b_idx_g = torch.arange(B, device=dev)
        home_cov_g = self.reg_power_cov[b_idx_g, self.home_reg]
        need_t_cov = home_cov_g < 0.70
        g[:, 54] = (self.home_wood_needs_tesla & need_t_cov).float()
        g[:, 55] = (self.home_stone_needs_tesla & need_t_cov).float()
        g[:, 56] = (self.home_iron_needs_tesla & need_t_cov).float()
        g[:, 57] = ((self.reg_wood_built.sum(dim=1) < 0.5) & (self.stock[:, 1] < 25.0)).float()

        # v20 Real-Time Defense Readiness & Perimeter Exposure Assessment (`[58..63]`, strictly fog-honest, 1:1 with live!)
        u_e_g = self.chk_edges[:, :, 0].clamp(0, MAX_REGIONS - 1)
        v_e_g = self.chk_edges[:, :, 1].clamp(0, MAX_REGIONS - 1)
        u_ctrl_g = torch.gather(self.reg_controlled, 1, u_e_g)
        v_ctrl_g = torch.gather(self.reg_controlled, 1, v_e_g)
        is_fr_g = self.chk_valid & (u_ctrl_g ^ v_ctrl_g)
        pwr_g = (self.energy_free >= 0.0).float().unsqueeze(1)
        is_fort_g = (self.chk_wall_tier >= 0.5) | (((self.chk_single_dps + self.chk_aoe_dps) * pwr_g) >= 1.5) | (self.chk_trap_hp >= 200.0)
        is_open_g = is_fr_g & (~is_fort_g)
        n_open_g = is_open_g.float().sum(dim=1)
        open_w_g = (self.chk_static[:, :, 0].clamp(2.0, 22.0) * is_open_g.float()).sum(dim=1)
        tot_arm_g = (self.army.sum(dim=1) - self.sq_units.sum(dim=(1, 2))).clamp(min=0.0)
        guarded_g = torch.minimum(n_open_g, torch.floor(tot_arm_g))
        guard_ratio_g = torch.where(n_open_g > 0.5, (guarded_g / n_open_g.clamp(min=1.0)).clamp(0.0, 1.0), torch.ones_like(n_open_g))
        z_btk_g = torch.matmul(self.reg_zombies, self.btk_weights)
        ext_reg_g = torch.where(u_ctrl_g, v_e_g, u_e_g)
        ext_exp_g = torch.gather(exp, 1, ext_reg_g)
        ext_btk_g = torch.gather(z_btk_g, 1, ext_reg_g) * ext_exp_g * is_fr_g.float()
        army_dps_g = (self.army * self.unit_flood_btk_h.unsqueeze(0)).sum(dim=1)
        turret_dps_g = ((self.chk_single_dps + self.chk_aoe_dps) * pwr_g * is_fr_g.float()).sum(dim=1)
        def_vs_thr_g = (torch.log1p(army_dps_g + turret_dps_g) / torch.log1p(ext_btk_g.sum(dim=1) + 10.0)).clamp(0.0, 2.0)
        breach_al_g = self.spatial_sim.recent_breach_alert if self.spatial_sim is not None else torch.zeros(B, dtype=torch.float32, device=dev)
        has_haz_r = self.reg_valid & (exp >= 0.30) & ((self.reg_doom_pool > 0.5) | (self.reg_mutants > 0.5) | (self.reg_giants > 0.5))
        haz_d_g = torch.where(has_haz_r, self.reg_dist_self, torch.full_like(self.reg_dist_self, 999.0)).min(dim=1).values
        near_haz_g = (1.0 - haz_d_g / 60.0).clamp(0.0, 1.0)
        g[:, 58] = (n_open_g / 8.0).clamp(0.0, 2.0)
        g[:, 59] = (open_w_g / 60.0).clamp(0.0, 2.0)
        g[:, 60] = guard_ratio_g
        g[:, 61] = def_vs_thr_g
        g[:, 62] = breach_al_g.clamp(0.0, 1.0)
        g[:, 63] = near_haz_g
        # v22.2 Markov Observability of Manually Paused & Pauseable Extractor Workers (`[64..65]`, exact `ZXRules.dat` `CanBeDisabled=Y`!)
        paused_wk_g = (self.reg_wood_paused.sum(dim=1) + self.reg_quarry_paused.sum(dim=1)) * 4.0 + self.reg_oil_paused.sum(dim=1) * 10.0
        act_ext_4_g = (
            (self.reg_wood_built - self.reg_wood_paused).clamp(min=0.0).sum(dim=1)
            + ((self.reg_stone_built + self.reg_iron_built + self.reg_gold_built) - self.reg_quarry_paused).clamp(min=0.0).sum(dim=1)
        )
        act_ext_oil_g = (self.reg_oil_built - self.reg_oil_paused).clamp(min=0.0).sum(dim=1)
        reclaim_wk_g = act_ext_4_g * 4.0 + act_ext_oil_g * 10.0
        g[:, 64] = (paused_wk_g / 20.0).clamp(0.0, 3.0)
        g[:, 65] = (reclaim_wk_g / 20.0).clamp(0.0, 3.0)

        R = torch.zeros((B, MAX_REGIONS, REGION_FEAT_DIM), dtype=torch.float32, device=dev)

        b_idx = torch.arange(B, device=dev)
        home_xy = self.reg_cent[b_idx, self.home_reg].unsqueeze(1)
        rel_xy = self.reg_cent - home_xy
        rel_dist = torch.norm(rel_xy, dim=-1).clamp(min=1.0)

        in_48 = (self.reg_dist_sq <= 2304.0).float() * self.reg_valid.unsqueeze(1).float()
        unexp_48_share = torch.bmm(in_48, (1.0 - exp).unsqueeze(-1)).squeeze(-1) / in_48.sum(dim=-1).clamp(min=1.0)
        unseen_mutants = (self.reg_mutants * (exp < 0.7).float()).sum(dim=1, keepdim=True)
        blind_mutant_risk = (unexp_48_share * (unseen_mutants / 3.0).clamp(0.0, 1.5) * self.noise_mul.unsqueeze(1)).clamp(0.0, 2.0)

        z_btk = torch.matmul(self.reg_zombies, self.btk_weights)
        t3_btk = self.reg_zombies[:, :, 3] * 5.0 + (self.reg_zombies[:, :, 4] + self.reg_zombies[:, :, 5]) * 3.0
        frontier_nb = torch.bmm(self.reg_adj.float(), (exp < 0.5).float().unsqueeze(-1)).squeeze(-1)

        eff_house_rem = (self.reg_static[:, :, 1] - self.reg_ally_house_grab - self.reg_houses).clamp(min=0.0)
        upg_potential = (
            torch.where(self.econ_tech.unsqueeze(1) >= 2, self.reg_tents, torch.zeros_like(self.reg_tents))
            + torch.where(self.econ_tech.unsqueeze(1) >= 4, self.reg_cottages, torch.zeros_like(self.reg_cottages))
        )
        eff_food_rem = (self.reg_static[:, :, 3] - 0.30 * self.reg_ally_house_grab - self.reg_food_built).clamp(min=0.0)
        eff_stone_rem = (self.reg_static[:, :, 4] - self.reg_ally_mine_grab[:, :, 0] - self.reg_stone_built).clamp(min=0.0)
        eff_iron_rem = (self.reg_static[:, :, 5] - self.reg_ally_mine_grab[:, :, 1] - self.reg_iron_built).clamp(min=0.0)
        eff_oil_rem = (self.reg_static[:, :, 7] - self.reg_ally_mine_grab[:, :, 2] - self.reg_oil_built).clamp(min=0.0)

        R[:, :, 0] = self.reg_safe_frac
        R[:, :, 1] = (self.reg_ally_owned | self.reg_human_voronoi).float()
        sq_tot_r = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        sq_sz_o = self.sq_units.sum(dim=-1)
        sq_act_o = (self.sq_reg >= 0) & (sq_sz_o > 0.05)
        if sq_act_o.any():
            sq_tot_r.scatter_add_(1, self.sq_reg.clamp(0, MAX_REGIONS - 1), torch.where(sq_act_o, sq_sz_o, torch.zeros_like(sq_sz_o)))
        arm_tot_o = self.army.sum(dim=1).clamp(min=1.0)
        free_o = (arm_tot_o - sq_sz_o.sum(dim=1)).clamp(min=0.0)
        sq_tot_r.scatter_add_(1, self.squad_loc_reg.clamp(0, MAX_REGIONS - 1).unsqueeze(1), free_o.unsqueeze(1))
        R[:, :, 2] = (sq_tot_r / arm_tot_o.unsqueeze(1)).clamp(0.0, 1.0)
        R[:, :, 3] = exp
        R[:, :, 4] = (frontier_nb / 4.0).clamp(0.0, 1.5) * vis_gate
        cov_obs = self.reg_power_cov if self.strictness > 0.05 else torch.ones_like(self.reg_power_cov)
        R[:, :, 5] = cov_obs * vis_gate  # Exact 2D Tesla Power Coverage [0..1] (aligned 1:1 with real EnergyGrid!)
        R[:, :, 6] = (self.reg_dist_self / 160.0).clamp(0.0, 2.0) * vis_gate
        R[:, :, 7] = torch.where(
            self.has_ally_cc.unsqueeze(1),
            (self.reg_dist_ally / 160.0).clamp(0.0, 2.0),
            torch.full_like(self.reg_dist_ally, 2.0),
        ) * vis_gate
        R[:, :, 8] = (rel_xy[:, :, 0] / rel_dist) * vis_gate
        R[:, :, 9] = (rel_xy[:, :, 1] / rel_dist) * vis_gate
        R[:, :, 10] = (self.reg_static[:, :, 0] / 400.0) * exp
        R[:, :, 11] = ((eff_house_rem + 0.65 * upg_potential) / 25.0) * exp
        R[:, :, 12] = ((self.reg_static[:, :, 2] / 8.0 - self.reg_wood_built).clamp(min=0.0) / 8.0) * exp
        R[:, :, 13] = (eff_food_rem / 8.0) * exp
        R[:, :, 14] = (eff_stone_rem / 4.0) * exp
        R[:, :, 15] = (eff_iron_rem / 4.0) * exp
        R[:, :, 16] = (eff_oil_rem / 2.0) * exp
        R[:, :, 17] = (torch.log1p(z_btk) / 7.0) * exp
        R[:, :, 18] = (t3_btk / (z_btk + 1.0)) * exp
        R[:, :, 19] = (torch.log1p(self.reg_doom_pool) / 6.5) * exp
        R[:, :, 20] = self.reg_mutants * exp
        R[:, :, 21] = self.reg_giants * exp
        R[:, :, 22] = blind_mutant_risk * vis_gate
        R[:, :, 23] = (torch.log1p(self.reg_noise) / 6.5) * vis_gate
        R[:, :, 24] = (self.reg_houses / 25.0) * vis_gate
        R[:, :, 25] = self.reg_static[:, :, 11] * exp
        R[:, :, 26] = (self.reg_static[:, :, 10] / 12.0) * exp
        R[:, :, 27] = self.reg_valid.float() * vis_gate
        # Stage-B3 per-region blueprint summary (`[28..31]`; keeps index 27 `r_vis` untouched!)
        bp_r = self.c_bp_reg[self.map_idx, self.ai_slot]
        R[:, :, 28] = (bp_r[:, :, 0] / 60.0) * vis_gate
        R[:, :, 29] = (bp_r[:, :, 1] / 3.0) * vis_gate
        R[:, :, 30] = (bp_r[:, :, 2] / 8.0) * vis_gate
        R[:, :, 31] = (bp_r[:, :, 3] / 20.0) * vis_gate
        # v24.5 Fog-Honest Exact-Terrain Expansion Perimeter-Delta (`[32]`) & Natural Enclosure Backing (`[33]`)
        perim_gain, nat_backing, choke_narrow_q = compute_region_expansion_geometry_torch(
            self.reg_valid,
            self.reg_controlled,
            exp,
            self.reg_static[:, :, 0],
            self.chk_valid,
            self.chk_edges,
            self.chk_static[:, :, 0],
            self.chk_static[:, :, 3],
        )
        R[:, :, 32] = perim_gain
        R[:, :, 33] = nat_backing

        C = torch.zeros((B, MAX_CHOKEPOINTS, CHOKE_FEAT_DIM), dtype=torch.float32, device=dev)
        u_e = self.chk_edges[:, :, 0].clamp(0, MAX_REGIONS - 1)
        v_e = self.chk_edges[:, :, 1].clamp(0, MAX_REGIONS - 1)
        u_exp = torch.gather(exp, 1, u_e)
        v_exp = torch.gather(exp, 1, v_e)
        c_vis = ((u_exp >= 0.25) | (v_exp >= 0.25)).float() * self.chk_valid.float()
        both_exp = ((u_exp >= 0.65) & (v_exp >= 0.65)).float()

        u_ctrl = torch.gather(self.reg_controlled, 1, u_e)
        v_ctrl = torch.gather(self.reg_controlled, 1, v_e)
        is_frontier_chk = (u_ctrl ^ v_ctrl).float()
        ext_btk = torch.where(u_ctrl, torch.gather(z_btk, 1, v_e), torch.gather(z_btk, 1, u_e))

        chk_xy = self.chk_static[:, :, 1:3] - home_xy
        chk_ang = torch.atan2(chk_xy[:, :, 1], chk_xy[:, :, 0])
        wave_align = (0.5 + 0.5 * torch.cos(chk_ang - eff_wave_ang.unsqueeze(1))) * is_frontier_chk

        C[:, :, 0] = (self.chk_static[:, :, 0] / 20.0) * c_vis
        C[:, :, 1] = self.chk_static[:, :, 3] * both_exp
        C[:, :, 2] = both_exp * c_vis
        C[:, :, 3] = is_frontier_chk * c_vis
        C[:, :, 4] = (self.chk_wall_tier / 3.0) * c_vis
        C[:, :, 5] = (self.chk_wall_hp / self.chk_wall_max_hp.clamp(min=1.0)) * c_vis
        C[:, :, 6] = (torch.log1p(self.chk_single_dps * 8.0) / 6.0) * c_vis
        C[:, :, 7] = (torch.log1p(self.chk_aoe_dps * 8.0) / 6.0) * c_vis
        C[:, :, 8] = torch.where(wave_warn.unsqueeze(1) > 0.5, wave_align, 0.5 * is_frontier_chk) * c_vis
        C[:, :, 9] = (torch.log1p(ext_btk) / 7.0) * both_exp
        C[:, :, 10] = (self.ally_ping_choke.unsqueeze(1) == torch.arange(MAX_CHOKEPOINTS, device=dev).unsqueeze(0)).float()
        C[:, :, 11] = self.chk_static[:, :, 4] * c_vis
        C[:, :, 12] = self.chk_static[:, :, 5] * c_vis
        C[:, :, 13] = (u_ctrl & v_ctrl).float() * c_vis
        cor_chk_flag = torch.arange(MAX_CHOKEPOINTS, device=dev).unsqueeze(0) == self.ally_corridor_chk.unsqueeze(1)
        C[:, :, 14] = (
            torch.gather(self.reg_ally_owned, 1, u_e)
            | torch.gather(self.reg_ally_owned, 1, v_e)
            | (self.has_ally_cc.unsqueeze(1) & cor_chk_flag)
        ).float() * c_vis
        C[:, :, 15] = (self.energy_free.unsqueeze(1) >= 0.0).float() * c_vis
        C[:, :, 16] = (self.def_tech.unsqueeze(1) >= 2).float() * c_vis
        C[:, :, 17] = c_vis
        # v24.5 Natural Narrow Choke Quality (`[18]`) & Inner-Ring Predetermined Defense Choke Candidate (`[19]`)
        C[:, :, 18] = choke_narrow_q
        u_dself = torch.gather(self.reg_dist_self, 1, u_e)
        v_dself = torch.gather(self.reg_dist_self, 1, v_e)
        min_uv_d = torch.minimum(u_dself, v_dself)
        C[:, :, 19] = choke_narrow_q * (min_uv_d <= 58.0).float()

        map_grid = (
            self.spatial_sim.build_map_grid_32(self)
            if self.spatial_sim is not None
            else torch.zeros((B, MAP_GRID_CHANNELS, MAP_GRID_RES, MAP_GRID_RES), dtype=torch.float32, device=dev)
        )
        return EnvStepBatch(
            global_feat=g,
            region_feat=R,
            choke_feat=C,
            choke_edges=self.chk_edges,
            region_valid=self.reg_valid,
            choke_valid=self.chk_valid,
            action_mask=act_mask,
            target_mask=tgt_mask,
            map_grid=map_grid,
        )

    def _squad_speed_cells_per_hour(self, sub: torch.Tensor, counts: torch.Tensor) -> torch.Tensor:
        """Exact vanilla formation march speed (cells per 2.5s game hour) for an arbitrary `[n, 4]` unit group."""
        counts = counts.clamp(min=0.0)
        tot = counts.sum(dim=1).clamp(min=1.0)
        shares = counts / tot.unsqueeze(1)

        # Strict additive Mayor + GridMobility speed per docs/25 §3.2.1, scaled by theme `Unit.RunSpeed` mod (`AL=0.80`)
        theme_spd = self.unit_speed_mul[sub]
        grid_add = torch.where(
            self.coop_tech[sub] >= 1,
            torch.where(self.telescope_done[sub], 0.30, 0.15),
            0.0,
        )
        v_r = self.unit_speeds[0] * theme_spd * (1.0 + grid_add)
        v_so = self.unit_speeds[1] * theme_spd * (1.0 + grid_add)
        v_sn = self.unit_speeds[2] * theme_spd * (1.0 + self.sniper_speed_bonus[sub] + grid_add)
        v_hv = self.unit_speeds[3] * theme_spd * (1.0 + grid_add)
        v_all = torch.stack([v_r, v_so, v_sn, v_hv], dim=1)

        # Formation speed is harmonic-weighted; only drag whole formation down to slow-core cap when Snipers/Heavies
        # constitute >= 30% of the squad (small mixed Sniper detachments don't freeze an agile Ranger/Soldier vanguard!)
        harm_v = 1.0 / ((shares / v_all.clamp(min=1.0)).sum(dim=1).clamp(min=0.05))
        has_slow_core = (shares[:, 2] >= 0.30) | (shares[:, 3] >= 0.30)
        slow_cap = torch.minimum(
            torch.where(shares[:, 2] >= 0.30, v_sn * 1.15, torch.full_like(v_sn, 99.0)),
            torch.where(shares[:, 3] >= 0.30, v_hv * 1.12, torch.full_like(v_hv, 99.0)),
        )
        return torch.where(has_slow_core, torch.minimum(harm_v, slow_cap), harm_v).clamp(min=2.8)

    def _army_speed_cells_per_hour(self, sub: torch.Tensor) -> torch.Tensor:
        return self._squad_speed_cells_per_hour(sub, self.army[sub])

    def _squad_run_speed_per_sec(self, sub: torch.Tensor, counts: torch.Tensor) -> torch.Tensor:
        return self._squad_speed_cells_per_hour(sub, counts) / UNIT_SPEED_PATH_FACTOR

    def _army_run_speed_per_sec(self, sub: torch.Tensor) -> torch.Tensor:
        """Converts formation speed (`cells/h`) back to raw vanilla `ZXRules` `RunSpeed` (`cells/s`) for kiting/pursuit."""
        return self._army_speed_cells_per_hour(sub) / UNIT_SPEED_PATH_FACTOR

    def _sync_squad_summaries(self, sub_b: Optional[torch.Tensor] = None) -> None:
        """Maintains strict `sq_units.sum(dim=1) <= army` invariant, retires depleted slots (`< 0.25`),
        adopts legacy direct `active_clear_reg` writes in unit tests, and syncs `active_clear_reg` / `squad_transit_h`."""
        if sub_b is None:
            adopt = (self.active_clear_reg >= 0) & (self.sq_reg < 0).all(dim=1) & (self.army.sum(dim=1) >= 0.25)
            if adopt.any():
                self.sq_reg[adopt, 0] = self.active_clear_reg[adopt]
                self.sq_units[adopt, 0] = self.army[adopt].clamp(min=0.0)
                self.sq_transit_h[adopt, 0] = self.squad_transit_h[adopt]
            sq_u = self.sq_units
            arm = self.army.clamp(min=0.0)
            dep = sq_u.sum(dim=1)  # [B, 4]
            over = dep > (arm + 1e-5)
            if over.any():
                scale = torch.where(over, arm / dep.clamp(min=1e-5), torch.ones_like(dep))
                self.sq_units = sq_u * scale.unsqueeze(1)
            dead_slot = (self.sq_reg >= 0) & (self.sq_units.sum(dim=-1) < 0.25)
            if dead_slot.any():
                self.sq_reg = torch.where(dead_slot, torch.full_like(self.sq_reg, -1), self.sq_reg)
                self.sq_units = torch.where(dead_slot.unsqueeze(-1), torch.zeros_like(self.sq_units), self.sq_units)
                self.sq_transit_h = torch.where(dead_slot, torch.zeros_like(self.sq_transit_h), self.sq_transit_h)
            valid_sq = self.sq_reg >= 0
            any_sq = valid_sq.any(dim=1)
            first_s = valid_sq.float().argmax(dim=1)
            ar = torch.arange(self.B, device=self.device)
            self.active_clear_reg = torch.where(any_sq, self.sq_reg[ar, first_s], torch.full_like(self.active_clear_reg, -1))
            min_tr = torch.where(valid_sq, self.sq_transit_h, torch.full_like(self.sq_transit_h, 999.0)).min(dim=1).values
            self.squad_transit_h = torch.where(any_sq, min_tr, self.squad_transit_h)
            return
        if sub_b.numel() == 0:
            return
        adopt_s = (self.active_clear_reg[sub_b] >= 0) & (self.sq_reg[sub_b] < 0).all(dim=1) & (self.army[sub_b].sum(dim=1) >= 0.25)
        if adopt_s.any():
            ab = sub_b[adopt_s]
            self.sq_reg[ab, 0] = self.active_clear_reg[ab]
            self.sq_units[ab, 0] = self.army[ab].clamp(min=0.0)
            self.sq_transit_h[ab, 0] = self.squad_transit_h[ab]
        sq_u = self.sq_units[sub_b]
        arm = self.army[sub_b].clamp(min=0.0)
        dep = sq_u.sum(dim=1)
        over = dep > (arm + 1e-5)
        if over.any():
            scale = torch.where(over, arm / dep.clamp(min=1e-5), torch.ones_like(dep))
            self.sq_units[sub_b] = sq_u * scale.unsqueeze(1)
        dead_slot = (self.sq_reg[sub_b] >= 0) & (self.sq_units[sub_b].sum(dim=-1) < 0.25)
        if dead_slot.any():
            self.sq_reg[sub_b] = torch.where(dead_slot, torch.full_like(self.sq_reg[sub_b], -1), self.sq_reg[sub_b])
            self.sq_units[sub_b] = torch.where(dead_slot.unsqueeze(-1), torch.zeros_like(self.sq_units[sub_b]), self.sq_units[sub_b])
            self.sq_transit_h[sub_b] = torch.where(dead_slot, torch.zeros_like(self.sq_transit_h[sub_b]), self.sq_transit_h[sub_b])
        valid_sq = self.sq_reg[sub_b] >= 0
        any_sq = valid_sq.any(dim=1)
        first_s = valid_sq.float().argmax(dim=1)
        ar = torch.arange(sub_b.numel(), device=self.device)
        self.active_clear_reg[sub_b] = torch.where(any_sq, self.sq_reg[sub_b][ar, first_s], torch.full_like(self.active_clear_reg[sub_b], -1))
        min_tr = torch.where(valid_sq, self.sq_transit_h[sub_b], torch.full_like(self.sq_transit_h[sub_b], 999.0)).min(dim=1).values
        self.squad_transit_h[sub_b] = torch.where(any_sq, min_tr, self.squad_transit_h[sub_b])

    def _dispatch_clear_squad(self, bi: torch.Tensor, dest_r: torch.Tensor) -> None:
        """v23 Vectorized Free Multi-Squad Army Splitting (`K_SQUADS = 6`):
        - If `dest_r` already has an active squad, reinforces it from free home reserves;
        - Otherwise opens a new independent front (drawing 50% of free reserves if >=4, or min(2, free) if >=2,
          or all free if >=1, or splitting 50% off the largest active squad if >=4) with exact formation transit time!"""
        n = int(bi.numel())
        if n == 0:
            return
        dev = self.device
        ar = torch.arange(n, device=dev)
        self._sync_squad_summaries(bi)

        sq_r = self.sq_reg[bi]          # [n, K]
        sq_u = self.sq_units[bi]        # [n, K, 4]
        sq_sz = sq_u.sum(dim=-1)        # [n, K]
        deployed = sq_u.sum(dim=1)      # [n, 4]
        free_u = (self.army[bi] - deployed).clamp(min=0.0)  # [n, 4]
        free_tot = free_u.sum(dim=1)    # [n]

        same_m = sq_r == dest_r.unsqueeze(1)
        has_same = same_m.any(dim=1)
        same_slot = same_m.float().argmax(dim=1)

        # Case 1: Reinforce existing front in `dest_r`
        if has_same.any():
            rl = torch.nonzero(has_same, as_tuple=False).squeeze(-1)
            rb = bi[rl]
            rs = same_slot[rl]
            fu = free_u[rl]
            ft = free_tot[rl]
            frac = torch.where(ft >= 4.0, torch.full_like(ft, 0.50), (2.0 / ft.clamp(min=1.0)).clamp(max=1.0))
            add_u = fu * frac.unsqueeze(1)
            ok_r = add_u.sum(dim=1) >= 0.5
            if ok_r.any():
                self.sq_units[rb[ok_r], rs[ok_r]] += add_u[ok_r]

        # Case 2: Open a new independent clearing front on `dest_r`
        new_m = ~has_same
        if new_m.any():
            nl = torch.nonzero(new_m, as_tuple=False).squeeze(-1)
            nb = bi[nl]
            nd = dest_r[nl]
            nsr = sq_r[nl]              # [nn, K]
            nsu = sq_u[nl]              # [nn, K, 4]
            nss = sq_sz[nl]             # [nn, K]
            nfu = free_u[nl]            # [nn, 4]
            nft = free_tot[nl]          # [nn]
            nar = torch.arange(nl.numel(), device=dev)

            empty_m = nsr < 0
            has_empty = empty_m.any(dim=1)
            empty_slot = empty_m.float().argmax(dim=1)
            smallest_slot = nss.argmin(dim=1)
            dst_slot = torch.where(has_empty, empty_slot, smallest_slot)

            # If recycling the smallest active slot (all 6 slots full), release its units back to `nfu` first
            rec = ~has_empty
            if rec.any():
                r_idx = nar[rec]
                r_s = dst_slot[rec]
                nfu[r_idx] = nfu[r_idx] + nsu[r_idx, r_s]
                nft[r_idx] = nfu[r_idx].sum(dim=1)
                self.sq_units[nb[rec], r_s] = 0.0
                self.sq_reg[nb[rec], r_s] = -1
                self.sq_transit_h[nb[rec], r_s] = 0.0
                nsu[r_idx, r_s] = 0.0
                nss[r_idx, r_s] = 0.0

            use_free = nft >= 1.0
            frac_f = torch.where(
                nft >= 4.0,
                torch.full_like(nft, 0.50),
                torch.where(nft >= 2.0, (2.0 / nft.clamp(min=1.0)).clamp(max=1.0), torch.ones_like(nft)),
            )
            take_from_free = nfu * frac_f.unsqueeze(1)

            # If free reserves < 1, split 50% off the largest active squad (if >= 4 units)
            src_slot = nss.argmax(dim=1)
            src_sz = nss[nar, src_slot]
            can_peel = (~use_free) & (src_sz >= 4.0) & (src_slot != dst_slot)
            take_from_sq = nsu[nar, src_slot] * 0.50
            if can_peel.any():
                self.sq_units[nb[can_peel], src_slot[can_peel]] -= take_from_sq[can_peel]

            take_u = torch.where(use_free.unsqueeze(1), take_from_free, torch.where(can_peel.unsqueeze(1), take_from_sq, torch.zeros_like(take_from_free)))
            ok_new = take_u.sum(dim=1) >= 0.5
            if ok_new.any():
                ob = nb[ok_new]
                od = nd[ok_new]
                oslot = dst_slot[ok_new]
                otake = take_u[ok_new]
                origin_r = torch.where(
                    use_free[ok_new],
                    self.home_reg[ob],
                    nsr[nar[ok_new], src_slot[ok_new]].clamp(0, MAX_REGIONS - 1),
                )
                dist_c = torch.sqrt(self.reg_dist_sq[ob, origin_r, od])
                tr_h = (dist_c / self._squad_speed_cells_per_hour(ob, otake)) * self.strictness
                self.sq_reg[ob, oslot] = od
                self.sq_units[ob, oslot] = otake
                self.sq_transit_h[ob, oslot] = tr_h
                self.squad_loc_reg[ob] = od

        self._sync_squad_summaries(bi)

    def step(self, action_id: torch.Tensor, target_id: torch.Tensor) -> Tuple[EnvStepBatch, torch.Tensor, torch.Tensor, Dict[str, float]]:
        B = self.B
        dev = self.device
        event_bonus = torch.zeros(B, dtype=torch.float32, device=dev)
        b_idx = torch.arange(B, device=dev)

        reg_tgt = target_id.clamp(0, MAX_REGIONS - 1)
        chk_tgt = (target_id - MAX_REGIONS).clamp(0, MAX_CHOKEPOINTS - 1)
        is_a = lambda a: (action_id == a) & (~self.done)
        # v24 True 0-Hour Multi-Action Turn + 1h Event-Driven Clock (authentic TAB spacebar-pause parity!):
        # - Every real command (!= ACT_WAIT_SAVE_GOLD) executes in 0 game hours (up to MAX_INSTANT_ACTIONS_PER_TICK=8
        #   consecutive commands per timestamp), completely eliminating the 4h turn-economy distortion!
        # - ACT_WAIT_SAVE_GOLD advances 1h..dt_decision stopping immediately at the exact 1h hour of ANY real event
        #   (8h econ tick, build/tech finish, empty training queue, Mayor, wave<=24h/active, breach);
        # - Hitting the K=8 consecutive command burst cap advances ONLY 1h (3.5s) and immediately hands control back!
        is_wait_act = action_id == ACT_WAIT_SAVE_GOLD
        hit_burst_cap = (~is_wait_act) & (self.consec_instant_steps >= (MAX_INSTANT_ACTIONS_PER_TICK - 1))
        instant_step = (~self.done) & (~is_wait_act) & (~hit_burst_cap)
        clock_adv = (~self.done) & (~instant_step)
        self.consec_instant_steps = torch.where(instant_step, self.consec_instant_steps + 1, torch.zeros_like(self.consec_instant_steps))

        # --- 1. Dispatch Macro-Actions into Exact Vanilla Queues / Resource Reservations ---
        m = is_a(ACT_SCOUT_FRONTIER)
        if m.any():
            sb_sc, sr_sc = b_idx[m], reg_tgt[m]
            self.last_scout_h[sb_sc] = self.hour[sb_sc]
            cur_e = self.reg_explored[sb_sc, sr_sc]
            self.reg_explored[sb_sc, sr_sc] = (cur_e + 0.35 * self.vis_mul[sb_sc]).clamp(max=1.0)
            self.reg_staleness[sb_sc, sr_sc] = 0.0
            is_home_sc = sr_sc == self.home_reg[sb_sc]
            if self.spatial_sim is not None and is_home_sc.any():
                hb_push = sb_sc[is_home_sc]
                self.spatial_sim.home_cleared_r[hb_push] = (self.spatial_sim.home_cleared_r[hb_push] + 1.4).clamp(max=23.5)
            if self.strictness > 0.05 and (~is_home_sc).any():
                # Realistic light scouting friction when peeking dense outer T3/Doom/Mutant zones (`3%` Ranger scratch risk)
                sb_out, sr_out = sb_sc[~is_home_sc], sr_sc[~is_home_sc]
                rz_sc = self.reg_zombies[sb_out, sr_out]
                danger_sc = (rz_sc[:, 3:6].sum(dim=-1) >= 6.0) | (self.reg_doom_pool[sb_out, sr_out] >= 15.0) | (self.reg_mutants[sb_out, sr_out] >= 0.5)
                if danger_sc.any():
                    db_sc = sb_out[danger_sc]
                    dr_sc = sr_out[danger_sc]
                    self.reg_noise[db_sc, dr_sc] = (self.reg_noise[db_sc, dr_sc] + 10.0 * self.noise_mul[db_sc]).clamp(max=420.0)
                    hit_sc = torch.rand(db_sc.numel(), generator=self.gen, device=dev) < (0.03 * self.strictness)
                    if hit_sc.any():
                        hb_sc = db_sc[hit_sc]
                        lost_sc = torch.minimum(self.army[hb_sc, 0], torch.full_like(self.army[hb_sc, 0], 1.0))
                        self.army[hb_sc, 0] -= lost_sc
                        self.units_lost[hb_sc] += lost_sc
                        self.workers_free[hb_sc] += lost_sc

        m = is_a(ACT_BUILD_VISION_TOWER)
        if m.any():
            need_lt = ~self.lookout_tech_done[m]
            self.stock[m, 0] -= LOOKOUT_SPEC[0] + torch.where(need_lt, TECH_LOOKOUT_TOWER_GOLD, 0.0)
            self.stock[m, 1] -= LOOKOUT_SPEC[1]
            self.workers_free[m] -= LOOKOUT_SPEC[5]
            self.lookout_tech_done[m] = True
            self._enqueue_build(
                m,
                LOOKOUT_SPEC[8] + torch.where(need_lt, TECH_RESEARCH_HOURS, 0.0),
                Q_VISION_TOWER,
                reg_tgt,
                upkeep_g=LOOKOUT_SPEC[7],
            )

        m = is_a(ACT_EXPAND_HOUSING)
        if m.any():
            bi, ri = b_idx[m], reg_tgt[m]
            et = self.econ_tech[m]
            mkt_food_mul = torch.where(self.market_built[m], MARKET_EFF_FOOD_MUL, 1.0)
            em = self.energy_mul[m]

            # Priority 1: In-place Cottage -> StoneHouse upgrade delta (180G, 0W, 10S, +8F, +7E)
            can_upg_stn = (
                (et >= 4)
                & (self.reg_cottages[bi, ri] >= 1.0)
                & (self.stock[m, 0] >= UPG_COTTAGE_TO_STONE_GOLD)
                & (self.stock[m, 1] >= UPG_COTTAGE_TO_STONE_WOOD)
                & (self.stock[m, 2] >= UPG_COTTAGE_TO_STONE_STONE)
                & (self.food_free[m] >= (STONEHOUSE_FOOD_NEED - COTTAGE_FOOD_NEED) * mkt_food_mul)
                & (self.energy_free[m] >= (STONEHOUSE_ENERGY_NEED - COTTAGE_ENERGY_NEED) * em)
            )
            # Priority 2: In-place Tent -> Cottage upgrade delta (90G, 12W, +4F, +2E)
            can_upg_cot = (
                (~can_upg_stn)
                & (et >= 2)
                & (self.reg_tents[bi, ri] >= 1.0)
                & (self.stock[m, 0] >= UPG_TENT_TO_COTTAGE_GOLD)
                & (self.stock[m, 1] >= UPG_TENT_TO_COTTAGE_WOOD)
                & (self.food_free[m] >= (COTTAGE_FOOD_NEED - TENT_FOOD_NEED) * mkt_food_mul)
                & (self.energy_free[m] >= (COTTAGE_ENERGY_NEED - TENT_ENERGY_NEED) * em)
            )

            g1 = torch.where(
                can_upg_stn,
                torch.full_like(em, UPG_COTTAGE_TO_STONE_GOLD),
                torch.where(
                    can_upg_cot,
                    torch.full_like(em, UPG_TENT_TO_COTTAGE_GOLD),
                    torch.where(et >= 4, STONEHOUSE_GOLD_COST, torch.where(et >= 2, COTTAGE_GOLD_COST, TENT_GOLD_COST)),
                ),
            )
            w1 = torch.where(
                can_upg_stn,
                torch.full_like(em, UPG_COTTAGE_TO_STONE_WOOD),
                torch.where(
                    can_upg_cot,
                    torch.full_like(em, UPG_TENT_TO_COTTAGE_WOOD),
                    torch.where(et >= 4, STONEHOUSE_WOOD_COST, torch.where(et >= 2, COTTAGE_WOOD_COST, TENT_WOOD_COST)),
                ),
            )
            s1 = torch.where(
                can_upg_stn,
                torch.full_like(em, UPG_COTTAGE_TO_STONE_STONE),
                torch.where(can_upg_cot, torch.zeros_like(em), torch.where(et >= 4, STONEHOUSE_STONE_COST, 0.0)),
            )
            fd1 = torch.where(
                can_upg_stn,
                (STONEHOUSE_FOOD_NEED - COTTAGE_FOOD_NEED) * mkt_food_mul,
                torch.where(
                    can_upg_cot,
                    (COTTAGE_FOOD_NEED - TENT_FOOD_NEED) * mkt_food_mul,
                    torch.where(et >= 4, STONEHOUSE_FOOD_NEED, torch.where(et >= 2, COTTAGE_FOOD_NEED, TENT_FOOD_NEED)) * mkt_food_mul,
                ),
            )
            en1 = torch.where(
                can_upg_stn,
                (STONEHOUSE_ENERGY_NEED - COTTAGE_ENERGY_NEED) * em,
                torch.where(
                    can_upg_cot,
                    (COTTAGE_ENERGY_NEED - TENT_ENERGY_NEED) * em,
                    torch.where(et >= 4, STONEHOUSE_ENERGY_NEED, torch.where(et >= 2, COTTAGE_ENERGY_NEED, TENT_ENERGY_NEED)) * em,
                ),
            )
            mode_code = torch.where(
                can_upg_stn,
                torch.full_like(em, 3.0),
                torch.where(
                    can_upg_cot,
                    torch.full_like(em, 2.0),
                    torch.where(et >= 4, torch.full_like(em, 13.0), torch.where(et >= 2, torch.full_like(em, 12.0), torch.ones_like(em))),
                ),
            )
            bh = torch.where(
                can_upg_stn,
                torch.full_like(em, float(STONEHOUSE_BUILD_HOURS)),
                torch.where(
                    can_upg_cot,
                    torch.full_like(em, float(COTTAGE_BUILD_HOURS)),
                    torch.where(et >= 4, float(STONEHOUSE_BUILD_HOURS), torch.where(et >= 2, float(COTTAGE_BUILD_HOURS), float(TENT_BUILD_HOURS))),
                ),
            )

            open_slots = (self.reg_static[bi, ri, 1] - self.reg_ally_house_grab[bi, ri] - self.reg_houses[bi, ri]).clamp(min=1.0)
            rem_slots = torch.where(
                can_upg_stn,
                self.reg_cottages[bi, ri].clamp(min=1.0),
                torch.where(can_upg_cot, self.reg_tents[bi, ri].clamp(min=1.0), open_slots),
            )
            cap_g = torch.floor(self.stock[m, 0] / g1)
            cap_w = torch.where(w1 > 0.01, torch.floor(self.stock[m, 1] / w1.clamp(min=0.01)), torch.full_like(cap_g, 99.0))
            cap_s = torch.where(s1 > 0.01, torch.floor(self.stock[m, 2] / s1.clamp(min=0.01)), torch.full_like(cap_g, 99.0))
            cap_f = torch.floor(self.food_free[m] / fd1.clamp(min=0.1))
            cap_e = torch.floor(self.energy_free[m] / en1.clamp(min=0.05))
            # v24 0h surgical housing batch (2 new Tents, 3 in-place upgrades, 2 new Cottages/StoneHouses; 1:1 with live!)
            max_h_batch = torch.where(
                can_upg_stn | can_upg_cot,
                torch.full_like(em, 3.0),
                torch.full_like(em, 2.0),
            )
            cnt = torch.minimum(rem_slots, torch.minimum(cap_g, torch.minimum(cap_w, torch.minimum(cap_s, torch.minimum(cap_f, cap_e))))).clamp(min=1.0)
            cnt = torch.minimum(cnt, max_h_batch)

            # Reserve footprints / upgrade source counts immediately so queued actions cannot double-book
            self.reg_cottages[bi, ri] = (self.reg_cottages[bi, ri] - torch.where(can_upg_stn, cnt, torch.zeros_like(cnt))).clamp(min=0.0)
            self.reg_tents[bi, ri] = (self.reg_tents[bi, ri] - torch.where(can_upg_cot, cnt, torch.zeros_like(cnt))).clamp(min=0.0)
            self.reg_houses[bi, ri] += torch.where((~can_upg_stn) & (~can_upg_cot), cnt, torch.zeros_like(cnt))

            self.stock[m, 0] -= cnt * g1
            self.stock[m, 1] -= cnt * w1
            self.stock[m, 2] -= cnt * s1
            self.food_free[m] -= cnt * fd1
            self.energy_free[m] -= cnt * en1
            self._enqueue_build(m, bh, Q_HOUSING, reg_tgt, val1=cnt, val2=mode_code)

        m = is_a(ACT_BUILD_FOOD)
        if m.any():
            bi_f, ri_f = b_idx[m], reg_tgt[m]
            is_farm = (
                (self.econ_tech[m] >= 1)
                & (self.stock[m, 0] >= FARM_COST[0])
                & (self.stock[m, 1] >= FARM_COST[1])
                & (self.energy_free[m] >= 4.0 * self.energy_mul[m])
            )
            self.stock[m, 0] -= torch.where(is_farm, FARM_COST[0], HUNTER_COST[0])
            self.stock[m, 1] -= torch.where(is_farm, FARM_COST[1], HUNTER_COST[1])
            self.energy_free[m] -= torch.where(is_farm, 4.0, 1.0) * self.energy_mul[m]
            self.reg_food_built[bi_f, ri_f] += 1.0
            # Terrain-dependent yield scaling from region grassland score (`reg_static[:, :, 3]`)
            grass_s = self.reg_static[bi_f, ri_f, 3]
            farm_y = (36.0 + grass_s * 2.6).clamp(36.0, 62.0)
            hunt_y = (11.0 + (grass_s * 0.6).clamp(0.0, 6.0)).clamp(11.0, 17.0)
            self._enqueue_build(
                m,
                torch.where(is_farm, FARM_BUILD_HOURS, HUNTER_BUILD_HOURS),
                Q_FOOD,
                reg_tgt,
                val1=torch.where(is_farm, farm_y, hunt_y),
                upkeep_g=torch.where(is_farm, FARM_GOLD_UPKEEP, HUNTER_GOLD_UPKEEP),
            )

        m = is_a(ACT_BUILD_WOOD)
        if m.any():
            bi_w, ri_w = b_idx[m], reg_tgt[m]
            self.stock[m, 0] -= SAWMILL_COST[0]
            self.workers_free[m] -= 4.0
            self.energy_free[m] -= 4.0 * self.energy_mul[m]
            self.reg_wood_built[bi_w, ri_w] += 1.0
            # Terrain-dependent Sawmill yield (`7..15`, mean ~11) scaled from region tree tiles (`reg_static[:, :, 2]`)
            tree_s = self.reg_static[bi_w, ri_w, 2]
            wood_y = (7.0 + tree_s / 10.0).clamp(7.0, 15.0)
            self._enqueue_build(m, SAWMILL_BUILD_HOURS, Q_WOOD, reg_tgt, val1=wood_y, upkeep_g=SAWMILL_GOLD_UPKEEP)

        m = is_a(ACT_BUILD_STONE)
        if m.any():
            bi_s, ri_s = b_idx[m], reg_tgt[m]
            self.stock[m, 0] -= QUARRY_STONE_COST[0]
            self.stock[m, 1] -= QUARRY_STONE_COST[1]
            self.workers_free[m] -= 4.0
            self.energy_free[m] -= 4.0 * self.energy_mul[m]
            st_rem = (self.reg_static[bi_s, ri_s, 4] - self.reg_ally_mine_grab[bi_s, ri_s, 0] - self.reg_stone_built[bi_s, ri_s]).clamp(min=0.0)
            gd_rem = (self.reg_static[bi_s, ri_s, 6] - self.reg_gold_built[bi_s, ri_s]).clamp(min=0.0)
            # Authentic vanilla Quarry on Stone vs Gold veins: prioritize Stone until >=16/tick (or if no Gold vein open),
            # otherwise mine natural OBJ_GOLD veins (+48G/tick)!
            build_gold_q = (gd_rem >= 1.0) & ((st_rem < 1.0) | (self.res_income_8h[bi_s, 1] >= 16.0))
            if (~build_gold_q).any():
                ms = m.clone()
                ms[bi_s[build_gold_q]] = False
                self.reg_stone_built[bi_s[~build_gold_q], ri_s[~build_gold_q]] += 1.0
                self._enqueue_build(ms, QUARRY_BUILD_HOURS, Q_STONE, reg_tgt, val1=6.0, upkeep_g=QUARRY_GOLD_UPKEEP)
            if build_gold_q.any():
                mg = m.clone()
                mg[bi_s[~build_gold_q]] = False
                self.reg_gold_built[bi_s[build_gold_q], ri_s[build_gold_q]] += 1.0
                self._enqueue_build(mg, QUARRY_BUILD_HOURS, Q_GOLD_MINE, reg_tgt, val1=GOLD_QUARRY_YIELD_8H, upkeep_g=QUARRY_GOLD_UPKEEP)

        m = is_a(ACT_BUILD_IRON)
        if m.any():
            self.stock[m, 0] -= QUARRY_IRON_COST[0]
            self.stock[m, 1] -= QUARRY_IRON_COST[1]
            self.workers_free[m] -= 4.0
            self.energy_free[m] -= 4.0 * self.energy_mul[m]
            self.reg_iron_built[b_idx[m], reg_tgt[m]] += 1.0
            self._enqueue_build(m, QUARRY_BUILD_HOURS, Q_IRON, reg_tgt, val1=5.5, upkeep_g=QUARRY_GOLD_UPKEEP)

        m = is_a(ACT_BUILD_OIL)
        if m.any():
            need_ot = ~self.oil_tech_done[m]
            self.stock[m, 0] -= OIL_PLATFORM_COST[0] + torch.where(need_ot, TECH_OIL_PLATFORM_GOLD, 0.0)
            self.stock[m, 2] -= OIL_PLATFORM_COST[1]
            self.stock[m, 3] -= OIL_PLATFORM_COST[2]
            self.workers_free[m] -= 10.0
            self.energy_free[m] -= 30.0 * self.energy_mul[m]
            self.reg_oil_built[b_idx[m], reg_tgt[m]] += 1.0
            self.oil_tech_done[m] = True
            self._enqueue_build(
                m,
                OIL_PLATFORM_BUILD_HOURS + torch.where(need_ot, TECH_RESEARCH_HOURS, 0.0),
                Q_OIL,
                reg_tgt,
                val1=10.0,
                upkeep_g=OIL_PLATFORM_GOLD_UPKEEP,
            )

        m = is_a(ACT_BUILD_POWER)
        if m.any():
            is_pp = (
                (self.econ_tech[m] >= 3)
                & (self.stock[m, 0] >= POWERPLANT_COST[0])
                & (self.stock[m, 1] >= POWERPLANT_COST[1])
                & (self.stock[m, 2] >= POWERPLANT_COST[2])
                & (self.workers_free[m] >= 8.0)
            )
            mill_cap = torch.where(
                self.energy_free[m] < (20.0 * self.energy_mul[m]),
                torch.full_like(self.energy_free[m], 2.0),
                torch.ones_like(self.energy_free[m]),
            )
            mill_aff = torch.minimum(
                torch.floor(self.stock[m, 0] / MILL_COST[0]),
                torch.minimum(
                    torch.floor(self.stock[m, 1] / MILL_COST[1]),
                    torch.floor(self.workers_free[m] / 4.0),
                ),
            ).clamp(min=1.0)
            mill_aff = torch.minimum(mill_aff, mill_cap)
            m_cnt = torch.where(is_pp, torch.ones_like(mill_aff), mill_aff)

            self.stock[m, 0] -= torch.where(is_pp, POWERPLANT_COST[0], MILL_COST[0] * m_cnt)
            self.stock[m, 1] -= torch.where(is_pp, POWERPLANT_COST[1], MILL_COST[1] * m_cnt)
            self.stock[m, 2] -= torch.where(is_pp, POWERPLANT_COST[2], torch.zeros_like(m_cnt))
            w_used = torch.where(is_pp, torch.full_like(m_cnt, 8.0), 4.0 * m_cnt)
            self.workers_free[m] -= w_used
            pow_add = torch.where(is_pp, 160.0, 30.0 * m_cnt)
            self._enqueue_build(
                m,
                torch.where(is_pp, POWERPLANT_BUILD_HOURS, MILL_BUILD_HOURS),
                Q_POWER,
                reg_tgt,
                val1=pow_add,
                val2=torch.where(is_pp, torch.zeros_like(m_cnt), m_cnt),
                upkeep_g=torch.where(is_pp, POWERPLANT_GOLD_UPKEEP, MILL_GOLD_UPKEEP * m_cnt),
                upkeep_w=torch.where(is_pp, POWERPLANT_WOOD_UPKEEP, 0.0),
            )
            if self.milestone_shaping or self.stage1_econ_focus:
                pend_pow = torch.where(
                    (self.q_rem_h[m] > 0.0) & (self.q_kind[m] == Q_POWER),
                    self.q_val1[m],
                    torch.zeros_like(self.q_val1[m]),
                ).sum(dim=1)
                eff_e_before = self.energy_free[m] + pend_pow - pow_add
                over_pow_lim = (45.0 + 0.06 * self.colonists[m].clamp(min=0.0)) * self.energy_mul[m]
                over_pow = eff_e_before > over_pow_lim
                if over_pow.any():
                    event_bonus[b_idx[m][over_pow]] -= 0.035

        m = is_a(ACT_BUILD_TECH_FACILITY)
        if m.any():
            _fm, f_code, fg, fw, fs, fi, fwkr, feng, fupg, fbh = self._next_facility_specs()
            self.stock[m, 0] -= fg[m]
            self.stock[m, 1] -= fw[m]
            self.stock[m, 2] -= fs[m]
            self.stock[m, 3] -= fi[m]
            self.workers_free[m] -= fwkr[m]
            self.energy_free[m] -= feng[m]
            self.facility_pending[m] = True
            self._enqueue_build(m, fbh[m], Q_FACILITY, reg_tgt, val1=f_code[m], upkeep_g=fupg[m])

        m = is_a(ACT_RESEARCH_ECON_TECH)
        if m.any():
            self.stock[m, 0] -= self.econ_tech_cost_lut[self.econ_tech[m].clamp(max=len(ECON_TECH_COSTS) - 1)]
            self.tech_researching[m] = True
            self._enqueue_build(m, TECH_RESEARCH_HOURS, Q_ECON_TECH, self.home_reg)

        m = is_a(ACT_RESEARCH_DEFENSE_TECH)
        if m.any():
            self.stock[m, 0] -= self.def_tech_cost_lut[self.def_tech[m].clamp(max=len(DEF_TECH_COSTS) - 1)]
            self.tech_researching[m] = True
            # Exact vanilla unbundled duration: `def_tech == 1` combines `TechShockingTower` (8h) + `TechStoneWall` (8h) = 16.0h!
            def_dur_h = torch.where(self.def_tech[m] == 1, torch.full((int(m.sum().item()),), TECH_RESEARCH_HOURS * 2.0, device=dev), torch.full((int(m.sum().item()),), TECH_RESEARCH_HOURS, device=dev))
            self._enqueue_build(m, def_dur_h, Q_DEF_TECH, self.home_reg)

        m = is_a(ACT_RESEARCH_UNIT_TECH)
        if m.any():
            self.stock[m, 0] -= self.unit_tech_cost_lut[self.unit_tech[m].clamp(max=len(UNIT_TECH_COSTS) - 1)]
            self.tech_researching[m] = True
            self._enqueue_build(m, TECH_RESEARCH_HOURS, Q_UNIT_TECH, self.home_reg)

        m = is_a(ACT_RESEARCH_COOP_TECH)
        if m.any():
            self.stock[m, 0] -= 800.0 + self.coop_tech[m].float() * 400.0
            self.tech_researching[m] = True
            self._enqueue_build(m, TECH_RESEARCH_HOURS, Q_COOP_TECH, self.home_reg)

        m = is_a(ACT_SELECT_MAYOR_LEFT)
        if m.any():
            st = self.mayor_stage[m]
            self.mayor_pending[m] = False
            # Randomized authentic vanilla Economy/Infra Mayor pool per tier (3 realistic variants, zero deterministic bailout!)
            v_l = torch.randint(0, 3, (st.numel(),), generator=self.gen, device=dev)
            v0, v1, v2 = v_l == 0, v_l == 1, v_l == 2
            self.food_free[m] += torch.where(
                st >= 4, torch.where(v0, 80.0, 0.0),
                torch.where(st == 3, torch.where(v0, 45.0, 0.0),
                torch.where(st == 2, torch.where(v0, 30.0, 0.0), torch.where(v0, 10.0, 0.0))),
            )
            self.energy_free[m] += torch.where(
                st >= 4, torch.where(v0, 80.0, torch.where(v2, 60.0, 0.0)),
                torch.where(st == 3, torch.where(v0, 60.0, torch.where(v2, 30.0, 0.0)),
                torch.where(st == 2, torch.where(v0, 25.0, 0.0), 0.0)),
            )
            self.stock[m, 0] += torch.where(
                st >= 4, torch.where(v1, 1000.0, torch.where(v2, 400.0, 0.0)),
                torch.where(st == 3, torch.where(v1, 300.0, 0.0),
                torch.where(st == 2, torch.where(v1, 200.0, 0.0), torch.where(v2, 200.0, 100.0))),
            )
            self.stock[m, 1] += torch.where(
                st == 2, torch.where(v2, 25.0, 0.0),
                torch.where(st <= 1, torch.where(v1, 15.0, 0.0), 0.0),
            )
            self.stock[m, 2] += torch.where(
                st >= 4, torch.where(v2, 40.0, 0.0),
                torch.where(st == 3, torch.where(v1, 35.0, 0.0),
                torch.where(st == 2, torch.where(v2, 25.0, 0.0), 0.0)),
            )
            self.stock[m, 3] += torch.where(
                st >= 4, torch.where(v1, 30.0, 0.0),
                torch.where(st == 3, torch.where(v2, 30.0, 0.0),
                torch.where(st == 2, torch.where(v1, 20.0, 0.0), 0.0)),
            )

        m = is_a(ACT_SELECT_MAYOR_RIGHT)
        if m.any():
            st = self.mayor_stage[m]
            self.mayor_pending[m] = False
            # Randomized authentic vanilla Military/Combat Mayor pool per tier (3 realistic variants!)
            v_r = torch.randint(0, 3, (st.numel(),), generator=self.gen, device=dev)
            v0, v1, v2 = v_r == 0, v_r == 1, v_r == 2
            m_r = torch.where(st <= 1, torch.where(v0, 2.0, torch.where(v2, 1.0, 0.0)), 0.0)
            m_s = torch.where(
                st == 2, torch.where(v2, 2.0, 0.0),
                torch.where(st <= 1, torch.where(v1, 1.0, 0.0), 0.0),
            )
            m_sn = torch.where(
                st >= 4, torch.where(v2, 6.0, 0.0),
                torch.where(st == 3, torch.where(v1, 4.0, 0.0),
                torch.where(st == 2, torch.where(v0, 3.0, torch.where(v1, 2.0, 0.0)), 0.0)),
            )
            m_h = torch.where(
                st >= 4, torch.where(v0, 3.0, torch.where(v1, 2.0, 0.0)),
                torch.where(st == 3, torch.where(v0, 2.0, torch.where(v2, 1.0, 0.0)), 0.0),
            )
            self.army[m, 0] += m_r
            self.army[m, 1] += m_s
            self.army[m, 2] += m_sn
            self.army[m, 3] += m_h
            # Exact vanilla: Mayor-gifted units consume normal workers & food (preventing phantom refund inflation on death!)
            self.workers_free[m] -= (m_r + m_s + m_sn + m_h)
            self.food_free[m] -= (m_s + m_sn + 2.0 * m_h)
            self.sniper_speed_bonus[m] = torch.where((st == 2) & v1, torch.full_like(self.sniper_speed_bonus[m], 0.50), self.sniper_speed_bonus[m])
            self.tower_aoe_bonus[m] = torch.where((st >= 4) & (v1 | v2), torch.full_like(self.tower_aoe_bonus[m], 1.25), self.tower_aoe_bonus[m])
            self.stock[m, 0] += torch.where(st <= 1, torch.where(v2, 120.0, 0.0), torch.where((st == 2) & v2, 150.0, 0.0))
            self.stock[m, 4] += torch.where(
                st >= 4, torch.where(v2, 25.0, 0.0),
                torch.where(st == 3, torch.where(v2, 20.0, torch.where(v1, 15.0, 0.0)), 0.0),
            )

        m = is_a(ACT_BUILD_MILITARY_PROD)
        if m.any():
            em = self.energy_mul[m]
            eng_q_s = ((self.q_rem_h[m] > 0.0) & (self.q_kind[m] == Q_BARRACKS) & (self.q_val1[m] >= 1.5)).float().sum(dim=1)
            is_eng = (
                (self.facility_tier[m] >= 3) & (self.unit_tech[m] >= 2) & ((self.eng_center_count[m] + eng_q_s) < 2.0)
                & (self.stock[m, 0] >= ENG_CENTER_SPEC[0]) & (self.stock[m, 2] >= ENG_CENTER_SPEC[2])
                & (self.stock[m, 3] >= ENG_CENTER_SPEC[3]) & (self.stock[m, 4] >= ENG_CENTER_SPEC[4])
                & (self.workers_free[m] >= ENG_CENTER_SPEC[5]) & (self.energy_free[m] >= ENG_CENTER_SPEC[6] * em)
            )
            self.stock[m, 0] -= torch.where(is_eng, ENG_CENTER_SPEC[0], BARRACKS_SPEC[0])
            self.stock[m, 1] -= torch.where(is_eng, ENG_CENTER_SPEC[1], BARRACKS_SPEC[1])
            self.stock[m, 2] -= torch.where(is_eng, ENG_CENTER_SPEC[2], BARRACKS_SPEC[2])
            self.stock[m, 3] -= torch.where(is_eng, ENG_CENTER_SPEC[3], BARRACKS_SPEC[3])
            self.stock[m, 4] -= torch.where(is_eng, ENG_CENTER_SPEC[4], BARRACKS_SPEC[4])
            self.workers_free[m] -= torch.where(is_eng, ENG_CENTER_SPEC[5], BARRACKS_SPEC[5])
            self.energy_free[m] -= torch.where(is_eng, ENG_CENTER_SPEC[6], BARRACKS_SPEC[6]) * em
            self._enqueue_build(
                m,
                torch.where(is_eng, ENG_CENTER_SPEC[8], BARRACKS_SPEC[8]),
                Q_BARRACKS,
                reg_tgt,
                val1=torch.where(is_eng, 2.0, 1.0),
                upkeep_g=torch.where(is_eng, ENG_CENTER_SPEC[7], BARRACKS_SPEC[7]),
            )

        # Barracks Training Queues (exact vanilla food/oil costs: Ranger=0F, Soldier=1F+2I, Sniper=1F+2W+2I, Thanatos=2F+10I+20O!)
        for act_code, u_slot, g_c, w_c, i_c, o_c, f_c in (
            (ACT_TRAIN_RANGER, 0, 120.0, 2.0, 0.0, 0.0, 0.0),
            (ACT_TRAIN_SOLDIER, 1, 240.0, 0.0, 2.0, 0.0, 1.0),
            (ACT_TRAIN_SNIPER, 2, 300.0, 2.0, 2.0, 0.0, 1.0),
            (ACT_TRAIN_HEAVY_AOE, 3, 600.0, 0.0, 10.0, 20.0, 2.0),
        ):
            m = is_a(act_code)
            if m.any():
                # v24 0h 5-slot queue batching: 1 Barracks and 2 Barracks have IDENTICAL batch cap (3 units, 2 Heavies),
                # strictly bounded by exact 5*prod_cnt queue room & resources — ZERO fake multi-Barracks bonus AND
                # keeps late-game 120-Sniper macro crisp without 120 redundant single-click steps!
                if u_slot == 3:
                    prod_cnt = self.eng_center_count[m]
                    q_room = (prod_cnt * 5.0 - self.train_queued[m, 3]).clamp(min=1.0)
                    rax_cap = torch.where(prod_cnt >= 2.0, torch.full_like(prod_cnt, 3.0), torch.full_like(prod_cnt, 2.0))
                else:
                    prod_cnt = self.barracks_count[m]
                    q_room = (prod_cnt * 5.0 - self.train_queued[m, :3].sum(dim=1)).clamp(min=1.0)
                    rax_cap = torch.where(prod_cnt >= 3.0, torch.full_like(prod_cnt, 4.0), torch.full_like(prod_cnt, 3.0))
                max_aff = torch.minimum(rax_cap, torch.minimum(q_room, torch.floor(self.stock[m, 0] / g_c)))
                max_aff = torch.minimum(max_aff, torch.floor(self.workers_free[m]))
                if f_c > 0:
                    max_aff = torch.minimum(max_aff, torch.floor(self.food_free[m] / f_c))
                if w_c > 0:
                    max_aff = torch.minimum(max_aff, torch.floor(self.stock[m, 1] / w_c))
                if i_c > 0:
                    max_aff = torch.minimum(max_aff, torch.floor(self.stock[m, 3] / i_c))
                if o_c > 0:
                    max_aff = torch.minimum(max_aff, torch.floor(self.stock[m, 4] / o_c))
                max_aff = max_aff.clamp(min=1.0)
                self.stock[m, 0] -= max_aff * g_c
                self.stock[m, 1] -= max_aff * w_c
                self.stock[m, 3] -= max_aff * i_c
                self.stock[m, 4] -= max_aff * o_c
                self.workers_free[m] -= max_aff
                self.food_free[m] -= max_aff * f_c
                if self.strictness > 0.05:
                    self.train_queued[m, u_slot] += max_aff
                else:
                    self.army[m, u_slot] += max_aff

        m = is_a(ACT_FORTIFY_CHOKEPOINT)
        if m.any():
            bi, ci = b_idx[m], chk_tgt[m]
            dt = self.def_tech[m]
            em = self.energy_mul[m]
            w_span = self.chk_static[bi, ci, 0].clamp(3.0, 18.0)
            cov = (8.5 / w_span).clamp(0.48, 1.0) * self.tower_aoe_bonus[m]

            # Determine fortification doctrine mode for target choke `(bi, ci)`:
            # 1) Wave-time Wave 1-2 TrapStakes carpet (`Q_TRAP_CHK`)
            # 2) Peacetime standalone WatchTowerWood / Ballista / Shock / Exec outpost (`Q_OUTPOST_CHK`, NO wall!)
            # 3) Wave-time temporary walling or pre-Final-Swarm (`prog >= 0.72`) full wall + turret (`Q_FORTIFY_CHK`)
            hrs_w_f = (self.next_wave_hour[m] - self.hour[m]).clamp(min=0)
            act_w_f = (
                (self.spatial_sim.active_wave_remaining_btk[m] > 0.5)
                if self.spatial_sim is not None
                else torch.zeros_like(hrs_w_f, dtype=torch.bool)
            )
            wave_warn_f = (hrs_w_f <= 24) | act_w_f
            eff_ang_f = torch.where(act_w_f, self.active_wave_angle[m], self.wave_angle[m])
            hxy_f = self.reg_cent[bi, self.home_reg[bi]]
            cxy_f = self.chk_static[bi, ci, 1:3] - hxy_f
            cang_f = torch.atan2(cxy_f[:, 1], cxy_f[:, 0])
            w_align_f = 0.5 + 0.5 * torch.cos(cang_f - eff_ang_f)
            is_wave_flank_f = wave_warn_f & (w_align_f >= 0.65)
            prog_f = (self.hour[m].float() / self.max_hours[m].float().clamp(min=1.0)).clamp(0.0, 1.0)
            needs_wall_f = (prog_f >= 0.65) | is_wave_flank_f

            trap_g_need = TRAP_STAKES_PATCH_COST[0] + torch.where(self.trap_tech_done[m], 0.0, TRAP_STAKES_TECH_GOLD)
            do_trap = (
                is_wave_flank_f
                & (dt == 0)
                & (self.wave_index[m] <= 2)
                & (self.facility_tier[m] >= 1)
                & (self.chk_trap_hp[bi, ci] < 300.0)
                & (self.stock[m, 0] >= trap_g_need)
                & (self.stock[m, 1] >= TRAP_STAKES_PATCH_COST[1])
            )
            cur_wt_f = self.chk_wall_tier[bi, ci]
            max_wt_f = torch.where(dt == 0, 1.0, torch.where(dt == 1, 1.5, 3.0))
            wall_already_maxed = cur_wt_f >= max_wt_f
            do_outpost = ((~needs_wall_f) | wall_already_maxed) & (~do_trap)
            do_wall_line = (~do_trap) & (~do_outpost)

            # Exact span-scaled wall line costs (`WallWood=10G+3W`, `GateWood=50G+10W`, `WallStone=30G+3S`, `GateStone=200G+3W+6S`):
            # ZERO free Stone Walls on Ballista/upgrades!
            n_w_f = (w_span - 3.0).clamp(min=2.0)
            n_w2_f = w_span.clamp(min=4.0)
            has_sw_f = dt >= 2
            paid_wall_tier_f = torch.where(
                has_sw_f,
                torch.where(cur_wt_f < 1.8, torch.full_like(cur_wt_f, 2.0), torch.full_like(cur_wt_f, 3.0)),
                torch.where(cur_wt_f < 0.5, torch.full_like(cur_wt_f, 1.0), torch.full_like(cur_wt_f, 1.5)),
            )
            wall_g = torch.where(
                do_wall_line,
                torch.where(
                    has_sw_f,
                    torch.where(cur_wt_f < 1.8, GATE_STONE_COST[0] + n_w_f * WALL_STONE_TILE_COST[0], n_w2_f * WALL_STONE_TILE_COST[0]),
                    torch.where(cur_wt_f < 0.5, GATE_WOOD_COST[0] + n_w_f * WALL_WOOD_TILE_COST[0], n_w2_f * WALL_WOOD_TILE_COST[0]),
                ),
                torch.zeros_like(w_span),
            )
            wall_w = torch.where(
                do_wall_line,
                torch.where(
                    has_sw_f,
                    torch.where(cur_wt_f < 1.8, torch.full_like(w_span, GATE_STONE_COST[1]), torch.zeros_like(w_span)),
                    torch.where(cur_wt_f < 0.5, GATE_WOOD_COST[1] + n_w_f * WALL_WOOD_TILE_COST[1], n_w2_f * WALL_WOOD_TILE_COST[1]),
                ),
                torch.zeros_like(w_span),
            )
            wall_s = torch.where(
                do_wall_line & has_sw_f,
                torch.where(cur_wt_f < 1.8, GATE_STONE_COST[2] + n_w_f * WALL_STONE_TILE_COST[1], n_w2_f * WALL_STONE_TILE_COST[1]),
                torch.zeros_like(w_span),
            )

            # Check turret affordability ON TOP OF any required wall line cost (so wall + turret never spends negative stock!)
            rem_g_t = self.stock[m, 0] - wall_g
            rem_w_t = self.stock[m, 1] - wall_w
            rem_s_t = self.stock[m, 2] - wall_s
            can_exec = (
                (dt >= 3) & (rem_g_t >= EXECUTOR_SPEC[0]) & (self.stock[m, 3] >= EXECUTOR_SPEC[3])
                & (self.stock[m, 4] >= EXECUTOR_SPEC[4]) & (self.workers_free[m] >= EXECUTOR_SPEC[5])
                & (self.energy_free[m] >= EXECUTOR_SPEC[6] * em)
            )
            can_shock = (
                (~can_exec) & (dt >= 2) & (rem_g_t >= SHOCK_SPEC[0]) & (rem_w_t >= SHOCK_SPEC[1])
                & (rem_s_t >= SHOCK_SPEC[2]) & (self.workers_free[m] >= SHOCK_SPEC[5])
                & (self.energy_free[m] >= SHOCK_SPEC[6] * em)
            )
            can_bal = (
                (~can_exec) & (~can_shock) & (dt >= 1)
                & (rem_g_t >= BALLISTA_SPEC[0]) & (rem_w_t >= BALLISTA_SPEC[1])
                & (self.workers_free[m] >= BALLISTA_SPEC[5]) & (self.energy_free[m] >= BALLISTA_SPEC[6] * em)
            )
            has_turret_f = can_exec | can_shock | can_bal
            do_wt = do_outpost & (~has_turret_f)
            is_wall_only = do_wall_line & (~has_turret_f)

            g_tur = torch.where(can_exec, EXECUTOR_SPEC[0], torch.where(can_shock, SHOCK_SPEC[0], torch.where(can_bal, BALLISTA_SPEC[0], 0.0)))
            w_tur = torch.where(can_exec, EXECUTOR_SPEC[1], torch.where(can_shock, SHOCK_SPEC[1], torch.where(can_bal, BALLISTA_SPEC[1], 0.0)))
            s_tur = torch.where(can_exec, EXECUTOR_SPEC[2], torch.where(can_shock, SHOCK_SPEC[2], torch.where(can_bal, BALLISTA_SPEC[2], 0.0)))
            i_tur = torch.where(can_exec, EXECUTOR_SPEC[3], 0.0)
            o_tur = torch.where(can_exec, EXECUTOR_SPEC[4], 0.0)
            wk_tur = torch.where(can_exec, EXECUTOR_SPEC[5], torch.where(can_shock, SHOCK_SPEC[5], torch.where(can_bal, BALLISTA_SPEC[5], 0.0)))
            e_tur = torch.where(can_exec, EXECUTOR_SPEC[6], torch.where(can_shock, SHOCK_SPEC[6], torch.where(can_bal, BALLISTA_SPEC[6], 0.0))) * em
            up_tur = torch.where(can_exec, EXECUTOR_SPEC[7], torch.where(can_shock, SHOCK_SPEC[7], torch.where(can_bal, BALLISTA_SPEC[7], 0.0)))

            g_cost = torch.where(do_trap, trap_g_need, torch.where(do_wt, WATCH_TOWER_WOOD_COST[0], wall_g + g_tur))
            w_cost = torch.where(do_trap, TRAP_STAKES_PATCH_COST[1], torch.where(do_wt, WATCH_TOWER_WOOD_COST[1], wall_w + w_tur))
            s_cost = torch.where(do_trap | do_wt, 0.0, wall_s + s_tur)
            i_cost = torch.where(do_trap | do_wt, 0.0, i_tur)
            o_cost = torch.where(do_trap | do_wt, 0.0, o_tur)
            wk_cost = torch.where(do_trap | do_wt, 0.0, wk_tur)
            e_cost = torch.where(do_trap | do_wt, 0.0, e_tur)
            up_g = torch.where(do_trap | do_wt, 0.0, up_tur)
            # Full exact vanilla build & tech durations (`TechTrapStakes = 8.0h`, `Turrets = 12.0h`, `GateStone = 12.0h`, `GateWood = 8.0h`)
            bh_trap = TRAP_STAKES_BUILD_HOURS + torch.where(self.trap_tech_done[m], 0.0, TECH_RESEARCH_HOURS)
            bh_wall_only = torch.where(has_sw_f, torch.full_like(w_span, 42.0 / 3.5), torch.full_like(w_span, WALL_WOOD_BUILD_HOURS))
            bh_f = torch.where(
                do_trap, bh_trap,
                torch.where(do_wt, WATCH_TOWER_BUILD_HOURS, torch.where(is_wall_only, bh_wall_only, BALLISTA_SPEC[8])),
            )

            if do_trap.any():
                self.trap_tech_done[bi[do_trap]] = True

            self.stock[m, 0] -= g_cost
            self.stock[m, 1] = (self.stock[m, 1] - w_cost).clamp(min=0.0)
            self.stock[m, 2] = (self.stock[m, 2] - s_cost).clamp(min=0.0)
            self.stock[m, 3] = (self.stock[m, 3] - i_cost).clamp(min=0.0)
            self.stock[m, 4] = (self.stock[m, 4] - o_cost).clamp(min=0.0)
            self.workers_free[m] -= wk_cost
            self.energy_free[m] -= e_cost

            # Per-3.5s-hour turret firepower (exact 1.4x of 2.5s rates; wall-only adds 0 turret DPS!)
            add_aoe = torch.where(
                do_trap, TRAP_STAKES_PATCH_HP,
                torch.where(
                    do_wt, torch.full_like(w_span, -1.0),
                    torch.where(
                        is_wall_only, torch.zeros_like(w_span),
                        torch.where(can_exec, 28.0, torch.where(can_shock, 33.6, torch.where(can_bal, 4.48, 0.0))),
                    ) * cov,
                ),
            )
            add_sng = torch.where(
                do_trap | do_wt | is_wall_only, torch.zeros_like(w_span),
                torch.where(can_exec, 7.0, torch.where(can_shock, 0.84, torch.where(can_bal, 5.32, 0.0))) * cov,
            )
            # Enqueue per exact completion payload (TrapStakes / Peacetime Outpost / Full Wall+Turret)
            m_trap_full = torch.zeros(B, dtype=torch.bool, device=dev)
            m_out_full = torch.zeros(B, dtype=torch.bool, device=dev)
            m_wall_full = torch.zeros(B, dtype=torch.bool, device=dev)
            m_trap_full[bi[do_trap]] = True
            m_out_full[bi[do_outpost]] = True
            m_wall_full[bi[(~do_trap) & (~do_outpost)]] = True
            if m_trap_full.any():
                sel_t = do_trap
                self._enqueue_build(m_trap_full, bh_f[sel_t], Q_TRAP_CHK, chk_tgt, val1=add_aoe[sel_t], val2=add_sng[sel_t], upkeep_g=up_g[sel_t])
            if m_out_full.any():
                sel_o = do_outpost
                self._enqueue_build(m_out_full, bh_f[sel_o], Q_OUTPOST_CHK, chk_tgt, val1=add_aoe[sel_o], val2=add_sng[sel_o], upkeep_g=up_g[sel_o])
            if m_wall_full.any():
                sel_w = (~do_trap) & (~do_outpost)
                self._enqueue_build(
                    m_wall_full, bh_f[sel_w], Q_FORTIFY_CHK, chk_tgt,
                    val1=add_aoe[sel_w], val2=add_sng[sel_w], upkeep_g=up_g[sel_w], meta=paid_wall_tier_f[sel_w],
                )

        m = is_a(ACT_GARRISON_CHOKEPOINT)
        if m.any():
            bi, ci = b_idx[m], chk_tgt[m]
            # During active/imminent waves, recall ALL clearing squads to the threatened choke; during peacetime,
            # leave active offensive squads pushing and garrison free home reserves!
            hrs_w_g = (self.next_wave_hour[bi] - self.hour[bi]).clamp(min=0)
            since_w_g = self.hour[bi] - self.last_wave_hour[bi]
            act_w_g = (
                (self.spatial_sim.active_wave_remaining_btk[bi] > 0.5)
                if self.spatial_sim is not None
                else torch.zeros_like(hrs_w_g, dtype=torch.bool)
            )
            recall_all_g = (hrs_w_g <= 24) | act_w_g | ((self.last_wave_hour[bi] >= 0) & (since_w_g <= 12))
            if recall_all_g.any():
                rb_g = bi[recall_all_g]
                self.sq_reg[rb_g] = -1
                self.sq_units[rb_g] = 0.0
                self.sq_transit_h[rb_g] = 0.0
                self.active_clear_reg[rb_g] = -1
            u_c = self.chk_edges[bi, ci, 0].clamp(0, MAX_REGIONS - 1)
            v_c = self.chk_edges[bi, ci, 1].clamp(0, MAX_REGIONS - 1)
            dest_r = torch.where(self.reg_controlled[bi, u_c], u_c, v_c)
            d_cells = torch.sqrt(self.reg_dist_sq[bi, self.squad_loc_reg[bi], dest_r])
            self.squad_transit_h[bi] = (d_cells / self._army_speed_cells_per_hour(bi)) * self.strictness
            self.squad_loc_reg[bi] = dest_r
            self.garrisoned_chk[bi] = ci
            self.last_garrison_h[bi] = self.hour[bi]

        m = is_a(ACT_EXPAND_TESLA)
        if m.any():
            self.stock[m, 0] -= TESLA_TOWER_COST[0]
            self.stock[m, 1] -= TESLA_TOWER_COST[1]
            self.workers_free[m] -= 1.0
            self._enqueue_build(m, TESLA_BUILD_HOURS, Q_TESLA, reg_tgt, upkeep_g=TESLA_GOLD_UPKEEP)

        m = is_a(ACT_CLEAR_REGION)
        if m.any():
            bi, dest_r = b_idx[m], reg_tgt[m]
            self._dispatch_clear_squad(bi, dest_r)

        m = is_a(ACT_RETREAT_SILENCE)
        if m.any():
            bi, tr_ret = b_idx[m], reg_tgt[m]
            self.last_retreat_h[bi] = self.hour[bi]
            self._sync_squad_summaries(bi)
            # Pick the squad in `tr_ret` if present, otherwise the noisiest active squad!
            sq_r_m = self.sq_reg[bi]
            sq_v_m = sq_r_m >= 0
            match_t = sq_v_m & (sq_r_m == tr_ret.unsqueeze(1))
            sq_noi_m = torch.where(
                sq_v_m,
                torch.gather(self.reg_noise[bi], 1, sq_r_m.clamp(0, MAX_REGIONS - 1)),
                torch.full((bi.numel(), K_SQUADS), -1.0, device=dev),
            )
            ret_slot = torch.where(match_t.any(dim=1), match_t.float().argmax(dim=1), sq_noi_m.argmax(dim=1))
            ar_ret = torch.arange(bi.numel(), device=dev)
            has_ret = sq_v_m[ar_ret, ret_slot]
            if has_ret.any():
                rb_all = bi[has_ret]
                rs_all = ret_slot[has_ret]
                rr_all = self.sq_reg[rb_all, rs_all]
                was_fighting = (self.sq_transit_h[rb_all, rs_all] <= 0.1) & (self.strictness > 0.05)
                if was_fighting.any():
                    fb = rb_all[was_fighting]
                    fs = rs_all[was_fighting]
                    fr = rr_all[was_fighting]
                    f_arm = self.sq_units[fb, fs]
                    v_sq_s = self._squad_run_speed_per_sec(fb, f_arm)
                    rz_f = self.reg_zombies[fb, fr]
                    v_enemy_s = torch.where(
                        self.reg_mutants[fb, fr] >= 0.4,
                        ENEMY_SPEED_MUTANT,
                        torch.where(
                            rz_f[:, 5] >= 1.0,
                            ENEMY_SPEED_HARPY,
                            torch.where(
                                self.reg_giants[fb, fr] >= 0.4,
                                ENEMY_SPEED_GIANT,
                                torch.where((rz_f[:, 1] + rz_f[:, 2]) >= 2.0, ENEMY_SPEED_RUNNER, ENEMY_SPEED_WALKER),
                            ),
                        ),
                    )
                    speed_deficit = (v_enemy_s - v_sq_s).clamp(min=0.0)
                    if (speed_deficit > 0.05).any():
                        pm = speed_deficit > 0.05
                        pb, ps, pr = fb[pm], fs[pm], fr[pm]
                        s_def = speed_deficit[pm]
                        fast_threat = (
                            self.reg_mutants[pb, pr] * 18.0
                            + self.reg_giants[pb, pr] * 14.0
                            + self.reg_zombies[pb, pr, 5].clamp(max=12.0) * 3.5
                            + (self.reg_zombies[pb, pr, 1] + self.reg_zombies[pb, pr, 2]).clamp(max=16.0) * 0.6
                        )
                        pursuit_dmg = (s_def * fast_threat * 9.5).clamp(0.0, 480.0)
                        for s_i in range(K_SQUADS):
                            sm_i = ps == s_i
                            if sm_i.any():
                                self._apply_sub_squad_damage(pb[sm_i], s_i, pursuit_dmg[sm_i], torch.zeros_like(pursuit_dmg[sm_i]))
                # Recall ONLY that squad and damp noise in its region cleanly
                self.sq_reg[rb_all, rs_all] = -1
                self.sq_units[rb_all, rs_all] = 0.0
                self.sq_transit_h[rb_all, rs_all] = 0.0
                self.reg_noise[rb_all, rr_all] *= 0.45
                self._sync_squad_summaries(rb_all)

        m = is_a(ACT_DISPATCH_SQUAD_TO_ALLY)
        if m.any():
            bi = b_idx[m]
            self.garrisoned_chk[bi] = -1
            self.sq_reg[bi] = -1
            self.sq_units[bi] = 0.0
            self.sq_transit_h[bi] = 0.0
            dist_c = torch.sqrt(self.reg_dist_sq[bi, self.squad_loc_reg[bi], self.ally_reg[bi]])
            self.squad_transit_h[bi] = (dist_c / self._army_speed_cells_per_hour(bi)) * 0.80 * self.strictness
            self.active_clear_reg[bi] = -1

            # 8-hour rescue battle output calibrated to exact vanilla 3.5s/h unit kill capacities
            ai_power = (
                self.army[bi, 0] * 7.8
                + self.army[bi, 1] * 18.9
                + self.army[bi, 2] * 18.9
                + self.army[bi, 3] * 123.2
            )
            threat = self.ally_threat_btk[bi].clamp(min=10.0)

            suicidal = threat > (ai_power * 1.35)
            if suicidal.any():
                sb_idx = bi[suicidal]
                loss_frac = ((threat[suicidal] - ai_power[suicidal]) / (threat[suicidal] + 40.0)).clamp(0.32, 0.55)
                lost_u = self.army[sb_idx] * loss_frac.unsqueeze(-1)
                self.army[sb_idx] -= lost_u
                self.units_lost[sb_idx] += lost_u.sum(dim=1)
                self._refund_lost_units(sb_idx, lost_u)
                self.ally_threat_btk[sb_idx] = (self.ally_threat_btk[sb_idx] - 0.30 * ai_power[suicidal]).clamp(min=40.0)
                self.squad_loc_reg[sb_idx] = self.home_reg[sb_idx]

            win_rescue = ~suicidal
            if win_rescue.any():
                wb_idx = bi[win_rescue]
                scratch = (threat[win_rescue] / (ai_power[win_rescue] * 4.5 + 30.0)).clamp(0.0, 0.08)
                lost_s = self.army[wb_idx] * scratch.unsqueeze(-1)
                self.army[wb_idx] -= lost_s
                self.units_lost[wb_idx] += lost_s.sum(dim=1)
                self._refund_lost_units(wb_idx, lost_s)
                self.killed_btk[wb_idx] += self.ally_threat_btk[wb_idx]

                was_exiled = self.ally_exiled[wb_idx]
                # Tier-3 Revival (fallen CC cleared & repaired!)
                if was_exiled.any():
                    rev_b = wb_idx[was_exiled]
                    self.ally_exiled[rev_b] = False
                    self.ally_cc_hp[rev_b] = 0.72
                    self.ally_def_btk[rev_b] = 85.0
                    self.ally_colonists[rev_b] = 40.0
                    self.ally_revived_need_grant[rev_b] = True
                    self.ally_revivals[rev_b] += 1.0
                    self.ally_saves[rev_b] += 2.45  # +1,100 pts now (+450 more when rebuild grant sent = +1,550!)
                    event_bonus[rev_b] += 0.22 if self.pure_outcome_rewards else 0.45

                # Tier-1 Flash Save (prevented breach before CC collapse!)
                not_ex = ~was_exiled
                if not_ex.any():
                    sv_b = wb_idx[not_ex]
                    self.ally_cc_hp[sv_b] = (self.ally_cc_hp[sv_b] + 0.22).clamp(max=1.0)
                    self.ally_saves[sv_b] += 1.0
                    event_bonus[sv_b] += 0.09 if self.pure_outcome_rewards else 0.18

                self.ally_threat_btk[wb_idx] = 0.0
                self.ally_pressure[wb_idx] = 0.0
                self.ally_ping_choke[wb_idx] = -1

        m = is_a(ACT_TRANSFER_SURPLUS_TO_ALLY)
        if m.any():
            bi = b_idx[m]
            is_grant = self.ally_revived_need_grant[bi]
            g_send = torch.where(is_grant, torch.full_like(self.stock[bi, 0], 600.0), torch.full_like(self.stock[bi, 0], 400.0))
            self.stock[bi, 0] = (self.stock[bi, 0] - g_send).clamp(min=0.0)
            self.stock[bi, 1] = (self.stock[bi, 1] - torch.where(is_grant, 20.0, 0.0)).clamp(min=0.0)
            self.stock[bi, 2] = (self.stock[bi, 2] - torch.where(is_grant, 15.0, 0.0)).clamp(min=0.0)
            self.ally_revived_need_grant[bi] = False
            self.ally_def_btk[bi] += torch.where(is_grant, 135.0, 65.0)
            self.ally_colonists[bi] += torch.where(is_grant, 110.0, 30.0)
            self.ally_threat_btk[bi] = (self.ally_threat_btk[bi] * 0.65).clamp(min=0.0)
            self.ally_pressure[bi] = (self.ally_pressure[bi] - 0.30).clamp(min=0.0)
            self.ally_saves[bi] += torch.where(is_grant, 1.0, 0.6)
            if self.pure_outcome_rewards:
                event_bonus[bi] += torch.where(is_grant, 0.11, 0.04)
            else:
                event_bonus[bi] += torch.where(is_grant, 0.22, 0.08)

        m = is_a(ACT_CONTRIBUTE_WONDER)
        if m.any():
            self.stock[m, 0] -= 1000.0
            self.stock[m, 1] -= 15.0
            self.stock[m, 2] -= 15.0
            self.stock[m, 3] -= 20.0
            self.wonder_progress[m] = (self.wonder_progress[m] + 0.15).clamp(max=1.0)
            newly_done = (self.wonder_progress[m] >= 1.0) & (~self.telescope_done[m])
            if newly_done.any():
                done_idx = b_idx[m][newly_done]
                self.telescope_done[done_idx] = True
                self.reg_explored[done_idx] = self.reg_valid[done_idx].float()

        m = is_a(ACT_PAUSE_FACILITY)
        if m.any():
            self._exec_pause_facility(b_idx[m], reg_tgt[m])

        m = is_a(ACT_RESUME_FACILITY)
        if m.any():
            self._exec_resume_facility(b_idx[m], reg_tgt[m])

        self.stock = self.stock.clamp(min=0.0)
        prev_inf_step = self.colonists_infected.clone()

        # --- 2. Event-Driven 1h Hourly Simulation Loop (`0h` for instant commands; `1h..dt_decision` for Wait / burst cap!) ---
        still_adv = clock_adv.clone()
        for _ in range(self.dt_decision):
            active = (~self.done) & still_adv
            if not active.any():
                break
            self.hour[active] += 1
            self.settle_accum_h[active] += 1.0
            self.reg_staleness[active] += 1.0
            self.squad_transit_h[active] = (self.squad_transit_h[active] - 1.0).clamp(min=0.0)
            self.sq_transit_h[active] = (self.sq_transit_h[active] - 1.0).clamp(min=0.0)
            self.pause_toggle_cd_h[active] = (self.pause_toggle_cd_h[active] - 1.0).clamp(min=0.0)

            # 2a. Advance Construction & Research Countdown Queue (wake at 1h on major infra/tech completions only, not every Tent!)
            ev_build = torch.zeros(B, dtype=torch.bool, device=dev)
            q_act = active.unsqueeze(1) & (self.q_rem_h > 0.0)
            if q_act.any():
                self.q_rem_h[q_act] -= 1.0
                just_fin = q_act & (self.q_rem_h <= 0.0)
                if just_fin.any():
                    k_fin = self.q_kind
                    major_fin = just_fin & (
                        (k_fin == Q_FACILITY)
                        | (k_fin == Q_ECON_TECH)
                        | (k_fin == Q_DEF_TECH)
                        | (k_fin == Q_UNIT_TECH)
                        | (k_fin == Q_COOP_TECH)
                        | (k_fin == Q_BARRACKS)
                        | (k_fin == Q_TESLA)
                    )
                    ev_build = major_fin.any(dim=1)
                    fb, fs = torch.nonzero(just_fin, as_tuple=True)
                    self._complete_queue_items(
                        fb, self.q_kind[fb, fs], self.q_tgt[fb, fs], self.q_val1[fb, fs], self.q_val2[fb, fs],
                        self.q_upkeep_g[fb, fs], self.q_upkeep_w[fb, fs], self.q_meta[fb, fs],
                    )
                    self.q_kind[fb, fs] = Q_NONE
                    self.q_rem_h[fb, fs] = 0.0
                    self.q_upkeep_g[fb, fs] = 0.0
                    self.q_upkeep_w[fb, fs] = 0.0
                    self.q_meta[fb, fs] = 0.0

            # 2b. Advance Sequential Per-Barracks (slots 0..2) & Per-EngCenter (slot 3) Training Timers
            rax_act = active.unsqueeze(1) & (self.train_queued[:, :3] > 0.0) & (self.barracks_count.unsqueeze(1) >= 1.0)
            if rax_act.any():
                active_types = rax_act.float().sum(dim=1, keepdim=True).clamp(min=1.0)
                rate = self.barracks_count.unsqueeze(1) / active_types
                self.train_prog_h[:, :3] = torch.where(rax_act, self.train_prog_h[:, :3] + rate, self.train_prog_h[:, :3])
                spawn_r = torch.minimum(torch.floor(self.train_prog_h[:, :3] / self.unit_train_h[:3].unsqueeze(0)), self.train_queued[:, :3]) * rax_act.float()
                if (spawn_r > 0.0).any():
                    self.train_prog_h[:, :3] -= spawn_r * self.unit_train_h[:3].unsqueeze(0)
                    self.train_queued[:, :3] -= spawn_r
                    self.army[:, :3] += spawn_r

            eng_act = active & (self.train_queued[:, 3] > 0.0) & (self.eng_center_count >= 1.0)
            if eng_act.any():
                self.train_prog_h[eng_act, 3] += self.eng_center_count[eng_act]
                spawn_e = torch.minimum(torch.floor(self.train_prog_h[eng_act, 3] / self.unit_train_h[3]), self.train_queued[eng_act, 3])
                if (spawn_e > 0.0).any():
                    self.train_prog_h[eng_act, 3] -= spawn_e * self.unit_train_h[3]
                    self.train_queued[eng_act, 3] -= spawn_e
                    self.army[eng_act, 3] += spawn_e

            # 2c. Exact Vanilla 28.0s (`11.2h`) Economy Settlement (`CResourceGenerator.GenerationIntervalMs = 28000`)
            settle = active & (self.settle_accum_h >= ECON_TICK_HOURS)
            if settle.any():
                self.settle_accum_h[settle] -= ECON_TICK_HOURS
                sb = b_idx[settle]
                wh_mul = torch.where(self.warehouse_count[sb] >= 1.0, WAREHOUSE_EFF_RES_MUL, 1.0)
                # Exact Vanilla `SystemForBuildings` negative-energy brownout disables resource extractors proportionally!
                brownout_mul = (1.0 + self.energy_free[sb].clamp(max=0.0) / 24.0).clamp(0.15, 1.0).unsqueeze(1)
                res_add = self.res_income_8h[sb] * wh_mul.unsqueeze(1) * brownout_mul
                res_add[:, 0] -= self.building_wood_upkeep_8h[sb]

                # Exact Thanatos oil upkeep (`-1.0/tick`, halved with CoopTech Oil Conservation)
                oil_up = self.army[sb, 3] * torch.where(self.coop_tech[sb] >= 3, UNIT_THANATOS_OIL_UPKEEP * 0.5, UNIT_THANATOS_OIL_UPKEEP)
                res_add[:, 3] -= oil_up

                new_res = self.stock[sb, 1:5] + res_add
                cap = self.storage_cap[sb].unsqueeze(1)
                # Exact 1-Market overflow auto-sell rates (`1.0 / 2.0 / 4.0 / 8.0 G`)
                overflow = (new_res - cap).clamp(min=0.0)
                has_mkt = self.market_built[sb].float()
                mkt_gold = (
                    overflow[:, 0] * MARKET_SELL_RATES[0]
                    + overflow[:, 1] * MARKET_SELL_RATES[1]
                    + overflow[:, 2] * MARKET_SELL_RATES[2]
                    + overflow[:, 3] * MARKET_SELL_RATES[3]
                ) * has_mkt

                # Oil deficit disables/deserts heavy units (refunding their worker & 2 food slots!)
                oil_def = new_res[:, 3] < 0.0
                if oil_def.any():
                    odb = sb[oil_def]
                    lost_h = self.army[odb, 3] * 0.10
                    self.army[odb, 3] -= lost_h
                    self.units_lost[odb] += lost_h
                    self.workers_free[odb] += lost_h
                    self.food_free[odb] += lost_h * 2.0

                self.stock[sb, 1:5] = torch.minimum(new_res.clamp(min=0.0), cap)
                net_g = self._net_gold_8h(sb) + mkt_gold
                new_g = self.stock[sb, 0] + net_g

                # Negative gold desertion penalty (refunding deserted unit workers & food!)
                g_def = new_g < 0.0
                if g_def.any():
                    gdb = sb[g_def]
                    lost_u = self.army[gdb] * 0.06
                    self.army[gdb] -= lost_u
                    self.units_lost[gdb] += lost_u.sum(dim=1)
                    self._refund_lost_units(gdb, lost_u)

                # Pure anti-waste guardrail: tiny negative feedback on capped gold overflow (`2000G` hoarding)
                if self.milestone_shaping:
                    g_waste = (new_g - self.gold_cap[sb]).clamp(min=0.0)
                    event_bonus[sb] -= 0.015 * (g_waste / 400.0).clamp(max=1.5)

                self.stock[sb, 0] = torch.minimum(new_g.clamp(min=0.0), self.gold_cap[sb])

            # Exact Vanilla Mayor Thresholds: 30 -> 200 -> 600 -> 1200 Colonists
            mayor_hit = active & (~self.mayor_pending) & (self.mayor_stage < 4) & (self.colonists >= self.next_mayor_col)
            if mayor_hit.any():
                self.mayor_pending[mayor_hit] = True
                new_st = (self.mayor_stage[mayor_hit] + 1).clamp(max=4)
                self.mayor_stage[mayor_hit] = new_st
                nxt_idx = new_st.clamp(max=3)
                self.next_mayor_col[mayor_hit] = torch.where(
                    new_st >= 4,
                    torch.full_like(self.next_mayor_col[mayor_hit], 99999.0),
                    self.mayor_thresholds[nxt_idx],
                )

            # 2d. Day 3+ Unsealed Open-Frontier Stray Zombie Sneak-Attacks
            # When v14 `SpatialZombieSimulator` is active, this abstract stochastic dice roll is completely replaced
            # by real 2D roaming walkers + obstacle-avoiding flow fields + `LiveTacticalMicro`-parity frontier sentries!
            if self.spatial_sim is None and self.strictness > 0.05:
                leak_check = active & (self.hour >= 72) & ((self.hour % 4) == 0)
                if leak_check.any():
                    lb = b_idx[leak_check]
                    u_e = self.chk_edges[lb, :, 0].clamp(0, MAX_REGIONS - 1)
                    v_e = self.chk_edges[lb, :, 1].clamp(0, MAX_REGIONS - 1)
                    u_ctrl = torch.gather(self.reg_controlled[lb], 1, u_e)
                    v_ctrl = torch.gather(self.reg_controlled[lb], 1, v_e)
                    fr = self.chk_valid[lb] & (u_ctrl ^ v_ctrl)

                    ext_z = torch.where(
                        u_ctrl,
                        torch.gather(self.reg_zombies[lb].sum(dim=-1), 1, v_e),
                        torch.gather(self.reg_zombies[lb].sum(dim=-1), 1, u_e),
                    )
                    in_r = torch.where(u_ctrl, u_e, v_e)
                    arm_tot_lb = self.army[lb].sum(dim=1)
                    c_ar = torch.arange(MAX_CHOKEPOINTS, device=dev).unsqueeze(0)
                    is_gar_c = c_ar == self.garrisoned_chk[lb].unsqueeze(1)
                    squad_busy = (self.active_clear_reg[lb] >= 0) | (self.squad_transit_h[lb] > 0.5)
                    hrs_w_lb = (self.next_wave_hour[lb] - self.hour[lb]).clamp(min=0)
                    since_w_lb = self.hour[lb] - self.last_wave_hour[lb]
                    wave_distracted = (hrs_w_lb <= 18) | (since_w_lb <= 12)

                    squad_near = (in_r == self.squad_loc_reg[lb].unsqueeze(1)) & (~squad_busy.unsqueeze(1))
                    pwr_lb = (self.energy_free[lb] >= 0.0).float().unsqueeze(1)
                    open_unwalled = fr & (self.chk_wall_tier[lb] < 0.5) & ((self.chk_single_dps[lb] * pwr_lb) < 1.5) & (ext_z > 1.0)
                    n_open_fr = open_unwalled.float().sum(dim=1).clamp(min=1.0)

                    # Realistic TAB patrol coverage: 1.15 Rangers/choke suffices on Day 3-9 (slow T1 walkers only),
                    # ramping smoothly to 3.0 units/choke by Day 18+ (eliminating fake Day 3 inner-basin panic walls!).
                    units_per_choke = 1.15 + 1.85 * ((self.hour[lb].float() - 72.0) / 360.0).clamp(0.0, 1.0)
                    patrol_mul = torch.where(wave_distracted, 0.20, torch.where(squad_busy, 0.25, 1.00))
                    patrol_cap = (arm_tot_lb / units_per_choke) * patrol_mul
                    uncovered_frac = ((n_open_fr - patrol_cap) / n_open_fr).clamp(0.0, 1.0).unsqueeze(1)

                    base_p = (ext_z / 2600.0).clamp(0.005, 0.055) * self.strictness * self.pop_scale[lb].unsqueeze(1)
                    # During a wave/warning, opposite unwalled flanks face extra distraction/noise-pulled walkers
                    home_xy_lb = self.reg_cent[lb, self.home_reg[lb]].unsqueeze(1)
                    chk_xy_lb = self.chk_static[lb, :, 1:3] - home_xy_lb
                    chk_ang_lb = torch.atan2(chk_xy_lb[:, :, 1], chk_xy_lb[:, :, 0])
                    is_wave_front = torch.cos(chk_ang_lb - self.wave_angle[lb].unsqueeze(1)) > 0.65
                    backstab_mul = torch.where(wave_distracted.unsqueeze(1) & (~is_wave_front), 1.45, 1.00)

                    eligible = open_unwalled & (~is_gar_c)
                    p_away = base_p * 1.15 * (~squad_near).float()
                    p_deficit = base_p * 0.68 * uncovered_frac * squad_near.float()
                    p_leak = ((p_away + p_deficit) * backstab_mul).clamp(max=0.14) * eligible.float()

                    leaked = torch.rand(p_leak.shape, generator=self.gen, device=dev) < p_leak
                    if leaked.any():
                        any_l = leaked.any(dim=1)
                        l_b = lb[any_l]
                        l_c = leaked[any_l].float().argmax(dim=1)
                        l_r = in_r[any_l][torch.arange(l_b.numel(), device=dev), l_c]
                        l_uncov = uncovered_frac[any_l, 0]
                        # Real TAB 1-Zombie-Bite Outer Tent Avalanche: even 3..11 houses lose ~1.5-2.5 tents to a stray bite;
                        # `>= 12` houses behind an uncovered unsealed opening trigger a chain infection rushing the CC!
                        h_cnt = self.reg_houses[l_b, l_r].clamp(min=1.0)
                        arm_tot = self.army[l_b].sum(dim=1)
                        dense_unsealed_avalanche = (h_cnt >= 12.0) & ((arm_tot < 8.0) | (l_uncov > 0.45))
                        has_resp = (arm_tot >= 3.0) & (~dense_unsealed_avalanche)
                        inf_frac = torch.where(
                            dense_unsealed_avalanche,
                            torch.full_like(h_cnt, 0.36),
                            torch.where(has_resp, (1.8 / h_cnt).clamp(max=0.30), torch.full_like(h_cnt, 0.42)),
                        )
                        lost_col = self._damage_houses_in_region_vec(l_b, l_r, inf_frac)
                        self.ep_stray_leaks[l_b] += 1.0
                        self.ep_stray_lost_col[l_b] += lost_col
                        self.reg_noise[l_b, l_r] += torch.where(dense_unsealed_avalanche, 95.0, 38.0)
                        if dense_unsealed_avalanche.any():
                            av_b = l_b[dense_unsealed_avalanche]
                            av_dmg = ((lost_col[dense_unsealed_avalanche] * 0.008).clamp(0.16, 0.50)) * self.strictness
                            self.cc_hp[av_b] = (self.cc_hp[av_b] - av_dmg).clamp(min=0.0)
                        no_patrol = (arm_tot < 2.5) & (self.colonists[l_b] <= 32.0)
                        if no_patrol.any():
                            self.cc_hp[l_b[no_patrol]] = (self.cc_hp[l_b[no_patrol]] - 0.18).clamp(min=0.0)

            # 2e. Exact Vanilla `LayerActivity >>= 1` every 2.0s (`0.5**(3.5/2.0) = 0.2973` per 3.5s colony hour!)
            #     + v23 Independent Multi-Squad Combat Loop (`K_SQUADS = 6`) with Nearest-First 2D Particle Clearing!
            self.reg_noise[active] *= 0.2973
            if (self.sq_reg >= 0).any() or (self.active_clear_reg >= 0).any():
                self._sync_squad_summaries()
            for sq_s in range(K_SQUADS):
                if not (self.sq_reg[:, sq_s] >= 0).any():
                    continue
                clearing = active & (self.sq_reg[:, sq_s] >= 0) & (self.sq_transit_h[:, sq_s] <= 0.01) & (self.sq_units[:, sq_s].sum(dim=1) >= 0.25)
                if not clearing.any():
                    continue
                c_b = b_idx[clearing]
                c_r = self.sq_reg[clearing, sq_s]
                arm_c = self.sq_units[clearing, sq_s]
                rz = self.reg_zombies[c_b, c_r]
                mut_c = self.reg_mutants[c_b, c_r]
                gnt_c = self.reg_giants[c_b, c_r]
                pre_btk = torch.matmul(rz, self.btk_weights) + mut_c * MUTANT_BTK_WEIGHT + gnt_c * GIANT_BTK_WEIGHT

                # Exact decompiled `ZXRules.dat` per-hour (`3.5s`) noise (`Activity / AttackCycleTime`, 1.4x of 2.5s):
                raw_w_noise = (
                    arm_c[:, 0] * 1.12
                    + arm_c[:, 1] * 7.00
                    + arm_c[:, 2] * 6.30
                    + arm_c[:, 3] * 33.60
                )
                sat_noise = torch.where(
                    raw_w_noise <= 120.0,
                    raw_w_noise,
                    120.0 + 14.0 * torch.sqrt((raw_w_noise - 120.0).clamp(min=0.0)),
                )
                target_act = ((pre_btk + self.reg_doom_hp[c_b, c_r] * 0.05) / 20.0).clamp(0.15, 1.0)
                w_noise = sat_noise * target_act * self.noise_mul[clearing]
                self.reg_noise[c_b, c_r] = (self.reg_noise[c_b, c_r] + w_noise).clamp(max=420.0)
                self.reg_explored[c_b, c_r] = 1.0
                self.reg_staleness[c_b, c_r] = 0.0

                xi = 1.0 + (torch.rand(c_b.numel(), generator=self.gen, device=dev) * 2.0 - 1.0) * self.dr_scale
                v_sq_s = self._squad_run_speed_per_sec(c_b, arm_c)
                push_tempo = (0.78 + 0.22 * (v_sq_s / 3.0)).clamp(0.84, 1.12)

                aoe_flood_cap = ((arm_c[:, 3] * self.unit_flood_btk_h[3] + arm_c[:, 1] * 0.63) * push_tempo) / xi
                sng_elite_cap = ((arm_c * self.unit_elite_btk_h.unsqueeze(0)).sum(dim=1) * push_tempo) / xi
                sng_flood_max = (
                    (arm_c[:, 0] * self.unit_flood_btk_h[0] + arm_c[:, 1] * self.unit_flood_btk_h[1] + arm_c[:, 2] * self.unit_flood_btk_h[2])
                    * push_tempo
                ) / xi

                has_doom = self.reg_doom_hp[c_b, c_r] > 0.0
                if has_doom.any():
                    db, dr = c_b[has_doom], c_r[has_doom]
                    burst = torch.minimum(self.reg_doom_pool[db, dr], torch.full_like(self.reg_doom_pool[db, dr], 22.0))
                    self.reg_doom_pool[db, dr] -= burst
                    self.reg_zombies[db, dr, 2] += 0.6 * burst
                    self.reg_zombies[db, dr, 5] += 0.4 * burst
                    doom_dps = (sng_elite_cap[has_doom] * 85.0 + aoe_flood_cap[has_doom] * 18.0)
                    self.reg_doom_hp[db, dr] = (self.reg_doom_hp[db, dr] - doom_dps).clamp(min=0.0)
                    destroyed = self.reg_doom_hp[db, dr] <= 0.0
                    if destroyed.any():
                        won_doom_b = db[destroyed]
                        self.stock[won_doom_b, 0] += 400.0
                        self.stock[won_doom_b, 2] += 20.0
                        self.stock[won_doom_b, 3] += 15.0
                    rz = self.reg_zombies[c_b, c_r]
                    pre_btk = torch.matmul(rz, self.btk_weights) + mut_c * MUTANT_BTK_WEIGHT + gnt_c * GIANT_BTK_WEIGHT

                reg_non_boss_btk = torch.matmul(rz, self.btk_weights).clamp(min=0.1)
                cur_noise = self.reg_noise[c_b, c_r]
                front_budget = 6.0 + 0.42 * cur_noise
                front_frac = (front_budget / reg_non_boss_btk).clamp(0.04, 1.0)

                t1_rem = rz[:, 0]
                t12_rem = rz[:, :3].sum(dim=1)
                deep_penetration = (1.0 - (t12_rem / 75.0).clamp(0.0, 1.0))
                noise_t3_pull = ((cur_noise - 140.0) / 240.0).clamp(0.0, 1.0)
                t3_reach = torch.maximum(deep_penetration, noise_t3_pull)
                t3_gate = front_frac * t3_reach
                gnt_engaged = (gnt_c > 0.05) & ((t12_rem < 35.0) | (cur_noise >= 260.0))

                flood_btk_tot = (rz[:, 0] * 1.0 + rz[:, 1] * 1.6 + rz[:, 2] * 1.8).clamp(min=1e-4)
                front_flood_btk = flood_btk_tot * front_frac
                aoe_killed_flood = torch.minimum(front_flood_btk, aoe_flood_cap)

                front_chubby_btk = rz[:, 3] * 6.0 * t3_gate
                front_venom_btk = rz[:, 4] * 3.0 * t3_gate
                front_harpy_btk = rz[:, 5] * 3.0 * t3_gate
                front_mut_btk = mut_c * MUTANT_BTK_WEIGHT * torch.where((t1_rem < 25.0) | (cur_noise >= 110.0), 1.0, 0.25)
                front_gnt_btk = torch.where(gnt_engaged, gnt_c * GIANT_BTK_WEIGHT, torch.zeros_like(gnt_c))

                sng_rem = sng_elite_cap.clone()
                chub_kill_btk = torch.minimum(front_chubby_btk, sng_rem * 0.55)
                sng_rem = (sng_rem - chub_kill_btk).clamp(min=0.0)

                boss_tot_btk = (front_mut_btk + front_gnt_btk).clamp(min=1e-5)
                boss_kill_btk = torch.minimum(front_mut_btk + front_gnt_btk, sng_rem * 0.70)
                sng_rem = (sng_rem - boss_kill_btk).clamp(min=0.0)

                hv_tot_btk = (front_harpy_btk + front_venom_btk).clamp(min=1e-5)
                hv_kill_btk = torch.minimum(front_harpy_btk + front_venom_btk, sng_rem)
                sng_rem = (sng_rem - hv_kill_btk).clamp(min=0.0)

                extra_chub = torch.minimum(front_chubby_btk - chub_kill_btk, sng_rem)
                chub_kill_btk += extra_chub
                sng_rem = (sng_rem - extra_chub).clamp(min=0.0)

                extra_boss = torch.minimum((front_mut_btk + front_gnt_btk) - boss_kill_btk, sng_rem)
                boss_kill_btk += extra_boss
                sng_rem = (sng_rem - extra_boss).clamp(min=0.0)

                spare_shot_ratio = (sng_rem / sng_elite_cap.clamp(min=0.25)).clamp(0.0, 1.0)
                sng_killed_flood = torch.minimum(front_flood_btk - aoe_killed_flood, sng_flood_max * spare_shot_ratio)
                tot_flood_killed = aoe_killed_flood + sng_killed_flood

                f_drop = (tot_flood_killed / flood_btk_tot).clamp(0.0, 1.0)
                rz[:, :3] *= (1.0 - f_drop).unsqueeze(-1)
                rz[:, 3] = (rz[:, 3] - chub_kill_btk / 6.0).clamp(min=0.0)
                hv_drop = (hv_kill_btk / hv_tot_btk).clamp(0.0, 1.0)
                rz[:, 4] = (rz[:, 4] - (front_venom_btk * hv_drop) / 3.0).clamp(min=0.0)
                rz[:, 5] = (rz[:, 5] - (front_harpy_btk * hv_drop) / 3.0).clamp(min=0.0)
                self.reg_zombies[c_b, c_r] = rz

                b_drop = (boss_kill_btk / boss_tot_btk).clamp(0.0, 1.0)
                self.reg_mutants[c_b, c_r] = (mut_c - (front_mut_btk * b_drop) / MUTANT_BTK_WEIGHT).clamp(min=0.0)
                self.reg_giants[c_b, c_r] = torch.where(
                    gnt_engaged,
                    (gnt_c - (front_gnt_btk * b_drop) / GIANT_BTK_WEIGHT).clamp(min=0.0),
                    gnt_c,
                )

                post_btk = (
                    torch.matmul(rz, self.btk_weights)
                    + self.reg_mutants[c_b, c_r] * MUTANT_BTK_WEIGHT
                    + self.reg_giants[c_b, c_r] * GIANT_BTK_WEIGHT
                )
                killed_now_btk = (pre_btk - post_btk).clamp(min=0.0)
                self.killed_btk[c_b] += killed_now_btk

                if self.strictness > 0.05:
                    arm_tot_c = arm_c.sum(dim=1).clamp(min=1.0)
                    eff_range = (
                        arm_c[:, 0] * 6.0
                        + arm_c[:, 1] * 5.0
                        + arm_c[:, 2] * 8.0
                        + arm_c[:, 3] * 10.0
                    ) / arm_tot_c
                    range_adv = ((eff_range - 5.0) / 3.5).clamp(0.0, 1.15)
                    venom_range_mul = (1.18 - 0.72 * range_adv).clamp(min=0.38)
                    harpy_range_mul = (1.15 - 0.50 * range_adv).clamp(min=0.55)

                    walker_share = (rz[:, 0] / (rz[:, :3].sum(dim=1).clamp(min=1.0))).clamp(0.0, 1.0)
                    runner_kite = ((v_sq_s - 1.80) / (4.00 - 1.80)).clamp(0.05, 0.88)
                    eff_flood_avoid = walker_share * 0.92 + (1.0 - walker_share) * runner_kite

                    surv_front_flood = (front_flood_btk - tot_flood_killed).clamp(min=0.0)
                    ranged_walker_screen = arm_c.sum(dim=1) * walker_share * 1.35 * (eff_range / 6.0)
                    melee_reaching_flood = (surv_front_flood - ranged_walker_screen).clamp(min=0.0)
                    surv_front_harpy = ((front_harpy_btk * (1.0 - hv_drop)) / 3.0).clamp(min=0.0)
                    surv_front_venom = ((front_venom_btk * (1.0 - hv_drop)) / 3.0).clamp(min=0.0)
                    surv_front_mut = ((front_mut_btk * (1.0 - b_drop)) / MUTANT_BTK_WEIGHT).clamp(min=0.0)
                    surv_front_gnt = ((front_gnt_btk * (1.0 - b_drop)) / GIANT_BTK_WEIGHT).clamp(min=0.0)

                    if (surv_front_mut > 0.05).any():
                        self.reg_noise[c_b, c_r] += surv_front_mut * 220.0 * self.noise_mul[clearing]

                    phys_dmg = (
                        melee_reaching_flood * 5.32 * (1.0 - eff_flood_avoid)
                        + surv_front_harpy * 189.0 * harpy_range_mul
                        + surv_front_mut * 462.0
                        + surv_front_gnt * 728.0
                    ) * xi * self.strictness
                    acid_mul = torch.where(self.coop_tech[clearing] >= 4, 0.60, 1.00)
                    acid_dmg = (surv_front_venom * 52.5 * venom_range_mul * acid_mul) * xi * self.strictness

                    loss_ratio = self._apply_sub_squad_damage(c_b, sq_s, phys_dmg, acid_dmg)
                    routed = (loss_ratio >= 0.25) | (self.sq_units[c_b, sq_s].sum(dim=1) < 0.25)
                    if routed.any():
                        rb = c_b[routed]
                        self.sq_reg[rb, sq_s] = -1
                        self.sq_units[rb, sq_s] = 0.0
                        self.sq_transit_h[rb, sq_s] = 0.0

                cleared_now = (post_btk < 1.2) & (self.reg_doom_hp[c_b, c_r] <= 0.0)
                if cleared_now.any():
                    cb_win, cr_win = c_b[cleared_now], c_r[cleared_now]
                    self.reg_controlled[cb_win, cr_win] = True
                    self.reg_zombies[cb_win, cr_win] = 0.0
                    self.reg_mutants[cb_win, cr_win] = 0.0
                    self.reg_giants[cb_win, cr_win] = 0.0
                    self.sq_reg[cb_win, sq_s] = -1
                    self.sq_units[cb_win, sq_s] = 0.0
                    self.sq_transit_h[cb_win, sq_s] = 0.0
                    nbs = self.reg_adj[cb_win, cr_win]
                    self.reg_explored[cb_win] = torch.where(
                        nbs & (self.reg_explored[cb_win] < 0.35),
                        torch.full_like(self.reg_explored[cb_win], 0.35),
                        self.reg_explored[cb_win],
                    )
                if self.spatial_sim is not None:
                    cc_xy_c = self.reg_cent[c_b, self.home_reg[c_b]]
                    self.spatial_sim.sync_clear_particles_2d(c_b, c_r, killed_now_btk, cc_xy_c, cleared_now)
            self._sync_squad_summaries()

            # 2f. Decompiled Vanilla `LayerActivity` Inverse-Square Noise Wake
            peak_A, peak_r = self.reg_noise.max(dim=1)
            noisy_matches = active & (peak_A >= 25.0)
            if noisy_matches.any():
                nb = b_idx[noisy_matches]
                nr = peak_r[noisy_matches]
                if self.spatial_sim is not None:
                    self.spatial_sim.wake_by_noise_2d(self, nb, peak_A[noisy_matches], nr)
                else:
                    A_val = peak_A[noisy_matches].unsqueeze(1)
                    d2 = self.reg_dist_sq[nb, nr]

                    p_roam = ((A_val * 60.0) / (100.0 * d2)).clamp(0.0, 0.95) * (d2 <= 2304.0).float()
                    nr_is_ctrl = self.reg_controlled[nb, nr]
                    adj_wild = self.reg_adj[nb, nr] & (~self.reg_controlled[nb])
                    roam_src_mask = torch.where(nr_is_ctrl.unsqueeze(1), adj_wild.float(), (~self.reg_controlled[nb]).float())
                    pulled_frac = (1.0 - torch.pow(1.0 - p_roam, 3.5)) * 0.35 * roam_src_mask
                    pulled_z = self.reg_zombies[nb] * pulled_frac.unsqueeze(-1)
                    self.reg_zombies[nb] -= pulled_z
                    wild_dst = ~nr_is_ctrl
                    if wild_dst.any():
                        self.reg_zombies[nb[wild_dst], nr[wild_dst]] += pulled_z[wild_dst].sum(dim=1)
                    ctrl_raid_btk = torch.zeros(nb.numel(), dtype=torch.float32, device=dev)
                    if nr_is_ctrl.any():
                        ctrl_raid_btk[nr_is_ctrl] += torch.matmul(pulled_z[nr_is_ctrl], self.btk_weights).sum(dim=1) * 0.50

                    p_mut = ((A_val * 200.0) / (100.0 * d2)).clamp(0.0, 0.99) * ((d2 <= 2500.0) | (A_val >= 360.0)).float()
                    P_mut_1h = 1.0 - torch.pow(1.0 - p_mut, 3.0)
                    mut_trig = (torch.rand(P_mut_1h.shape, generator=self.gen, device=dev) < P_mut_1h).float() * (self.reg_mutants[nb] >= 0.5).float()
                    pulled_per_reg = torch.minimum(self.reg_mutants[nb], mut_trig)
                    woken_muts = pulled_per_reg.sum(dim=1)
                    if (woken_muts > 0.1).any():
                        self.reg_mutants[nb] = (self.reg_mutants[nb] - pulled_per_reg).clamp(min=0.0)
                        wm_mask = woken_muts > 0.1
                        w_nb = nb[wm_mask]
                        w_nr = nr[wm_mask]
                        w_btk = woken_muts[wm_mask] * MUTANT_BTK_WEIGHT
                        toward_ally = (
                            self.has_ally_cc[w_nb]
                            & (~self.ally_exiled[w_nb])
                            & (self.reg_dist_ally[w_nb, w_nr] < self.reg_dist_self[w_nb, w_nr])
                        )
                        if toward_ally.any():
                            ab = w_nb[toward_ally]
                            self.ally_threat_btk[ab] += w_btk[toward_ally]
                            self.ally_ping_choke[ab] = self.ally_corridor_chk[ab]
                        if (~toward_ally).any():
                            self._adjudicate_wave_attack(w_nb[~toward_ally], w_btk[~toward_ally], is_mutant_rush=True)

                    p_nest = ((A_val * 70.0) / (100.0 * d2)).clamp(0.0, 0.95) * (d2 <= 2025.0).float()
                    P_nest_1h = 1.0 - torch.pow(1.0 - p_nest, 1.5)
                    nest_trig = (torch.rand(P_nest_1h.shape, generator=self.gen, device=dev) < P_nest_1h).float() * (self.reg_doom_pool[nb] > 1.0).float()
                    spit = torch.minimum(self.reg_doom_pool[nb], 9.0 * nest_trig)
                    self.reg_doom_pool[nb] -= spit
                    if wild_dst.any():
                        self.reg_zombies[nb[wild_dst], nr[wild_dst], 2] += 0.7 * spit[wild_dst].sum(dim=1)
                        self.reg_zombies[nb[wild_dst], nr[wild_dst], 5] += 0.3 * spit[wild_dst].sum(dim=1)
                    if nr_is_ctrl.any():
                        sp_tot = spit[nr_is_ctrl].sum(dim=1)
                        ctrl_raid_btk[nr_is_ctrl] += sp_tot * (0.7 * self.btk_weights[2] + 0.3 * self.btk_weights[5]) * 0.65
                    has_raid = nr_is_ctrl & (ctrl_raid_btk >= 4.0)
                    if has_raid.any():
                        self._adjudicate_wave_attack(
                            nb[has_raid],
                            ctrl_raid_btk[has_raid].clamp(max=180.0),
                            is_mutant_rush=False,
                            count_wave_stat=False,
                        )

            # Authentic vanilla Doom Village passive trickle: unprovoked nests stay quiet early game (noise-provoked
            # spits are already handled above in `wake_by_noise_2d`), then send modest scouting trickles from Day 30+
            # (`hour >= 720`, every 6 days; 0% Harpies before Day 40, 15% Harpies from Day 40+!).
            doom_harass = active & (self.hour >= 720) & ((self.hour % 144) == 0)
            if doom_harass.any():
                hb = b_idx[doom_harass]
                active_nests = (self.reg_doom_pool[hb] > 5.0).float().sum(dim=1).clamp(max=8.0)
                has_n = active_nests > 0
                if has_n.any():
                    h_b2 = hb[has_n]
                    d_btk = (10.0 + active_nests[has_n] * 3.5) * self.pop_scale[h_b2]
                    if self.spatial_sim is not None:
                        d_reg = self.reg_doom_pool[h_b2].argmax(dim=1)
                        d_xy = self.reg_cent[h_b2, d_reg]
                        early_h = self.hour[h_b2] < 960
                        if early_h.any():
                            self.spatial_sim.spawn_raid_particles(h_b2[early_h], d_btk[early_h], d_xy[early_h], is_wave=False, harpy_share=0.0)
                        if (~early_h).any():
                            self.spatial_sim.spawn_raid_particles(h_b2[~early_h], d_btk[~early_h], d_xy[~early_h], is_wave=False, harpy_share=0.15)
                    else:
                        self._adjudicate_wave_attack(h_b2, d_btk, is_mutant_rush=False)

            # v14i: Face-hugging large Doom Villages (`d_self <= 46`, `pool >= 25`, uncontrolled) cannot stay
            # 100% silent until Day 30 (e.g. VO/20261219): emit a modest Day 8-29 scouting trickle every 72h
            # (0% Harpies) that 1 Ballista cleanly shreds while naked sprawling tents suffer leaks.
            close_doom_tick = active & (self.hour >= 192) & (self.hour < 720) & ((self.hour % 72) == 0)
            if close_doom_tick.any():
                cb = b_idx[close_doom_tick]
                close_mask = (
                    (self.reg_doom_pool[cb] >= 25.0)
                    & (~self.reg_controlled[cb])
                    & (self.reg_dist_self[cb] <= 46.0)
                )
                close_cnt = close_mask.float().sum(dim=1).clamp(max=3.0)
                has_cn = close_cnt > 0
                if has_cn.any():
                    cb2 = cb[has_cn]
                    cm2 = close_mask[has_cn]
                    c_btk = (8.0 + close_cnt[has_cn] * 3.0) * self.pop_scale[cb2]
                    if self.spatial_sim is not None:
                        c_dist = torch.where(cm2, self.reg_dist_self[cb2], torch.full_like(self.reg_dist_self[cb2], 999.0))
                        c_reg = c_dist.argmin(dim=1)
                        c_xy = self.reg_cent[cb2, c_reg]
                        self.spatial_sim.spawn_raid_particles(cb2, c_btk, c_xy, is_wave=False, harpy_share=0.0)
                    else:
                        self._adjudicate_wave_attack(cb2, c_btk, is_mutant_rush=False, count_wave_stat=False)

            # 2g. Hourly Coupled Ally Combat, `AllBasesLost` Exile Transition & Corridor Spillover
            if self.coop_interference:
                ally_live = active & self.has_ally_cc & (~self.ally_exiled)
                if ally_live.any():
                    ab = b_idx[ally_live]
                    # Rookie & Greedy Farmer suffer unsealed flank leaks once mid-game Wave 1+ pressure starts (`Day 14+`)
                    p_persona = self.ally_persona[ab]
                    leak_p = torch.where(
                        p_persona == 2,
                        0.024,
                        torch.where(p_persona == 1, 0.018, torch.where(p_persona == 3, 0.012, 0.003)),
                    ) * self.strictness
                    leaked_a = (self.hour[ab] >= 336) & (torch.rand(ab.numel(), generator=self.gen, device=dev) < leak_p)
                    if leaked_a.any():
                        lab = ab[leaked_a]
                        # Greedy Farmer's unprotected sprawling tents snowball into a much larger infection horde!
                        tent_snowball = torch.where(self.ally_persona[lab] == 2, self.ally_colonists[lab] * 0.85, 45.0)
                        self.ally_threat_btk[lab] += (35.0 + tent_snowball) * self.pop_scale[lab]
                        self.ally_ping_choke[lab] = self.ally_corridor_chk[lab]

                    under_atk = self.ally_threat_btk[ab] > 0.5
                    if under_atk.any():
                        ub = ab[under_atk]
                        ally_kill = (self.ally_def_btk[ub] * 0.28 + self.ally_army_btk[ub] * 0.24).clamp(min=6.0)
                        rem_t = (self.ally_threat_btk[ub] - ally_kill).clamp(min=0.0)
                        self.ally_threat_btk[ub] = rem_t
                        over_t = (rem_t - self.ally_def_btk[ub] * 0.85).clamp(min=0.0)
                        if (over_t > 0.0).any():
                            ob = ub[over_t > 0.0]
                            ov = over_t[over_t > 0.0]
                            # Infected ally tents amplify the avalanche!
                            inf_amp = torch.where(self.ally_persona[ob] == 2, 0.14, 0.04) * ov
                            self.ally_threat_btk[ob] = (self.ally_threat_btk[ob] + inf_amp).clamp(max=1800.0)
                            self.ally_cc_hp[ob] = (self.ally_cc_hp[ob] - (0.06 + ov / 650.0)).clamp(min=0.0)
                            self.ally_ping_choke[ob] = self.ally_corridor_chk[ob]

                        just_fell = self.ally_cc_hp[ub] <= 0.0
                        if just_fell.any():
                            fb = ub[just_fell]
                            if self.all_bases_lost_rule:
                                # `AllBasesLost` Exile: match does NOT end! 32% of collapse horde spills down the corridor!
                                self.ally_exiled[fb] = True
                                self.ally_cc_hp[fb] = 0.0
                                spill_btk = (self.ally_threat_btk[fb] * 0.32).clamp(min=45.0, max=520.0)
                                self.ally_threat_btk[fb] = (self.ally_threat_btk[fb] * 0.55).clamp(min=140.0, max=620.0)
                                if self.spatial_sim is not None:
                                    ally_origin = self.reg_cent[fb, self.ally_reg[fb]]
                                    self.spatial_sim.spawn_raid_particles(fb, spill_btk * 0.35, ally_origin, is_wave=False, harpy_share=0.12)
                                else:
                                    self._adjudicate_corridor_spillover(fb, spill_btk)

                # Exiled ally ruins slowly disperse roaming outliers down to steady ruin garrison
                ex_active = active & self.ally_exiled
                if ex_active.any():
                    self.ally_threat_btk[ex_active] = torch.maximum(
                        self.ally_threat_btk[ex_active] * 0.992,
                        torch.full_like(self.ally_threat_btk[ex_active], 130.0),
                    )
                self.ally_pressure[active] = (torch.log1p(self.ally_threat_btk[active]) / 6.8).clamp(0.0, 1.5)
            else:
                self.ally_pressure[active] = 0.0

            # 2h. Periodic Waves (Single-Direction 72%/28%) & 360° All-Perimeter Final Swarm + Uncleaned Map Pull!
            wave_due = active & (self.hour >= self.next_wave_hour)
            if wave_due.any():
                wb = b_idx[wave_due]
                w_idx = self.wave_index[wb] + 1
                self.wave_index[wb] = w_idx
                is_final = self.hour[wb] >= (self.max_hours[wb] - 168)
                base_btk = (26.0 * torch.pow(1.54, w_idx.float().clamp(max=9.0))) * self.pop_scale[wb]

                # Fallen Multi-Faction teammate's wave stream redirects onto surviving base (`MultiWaveSwarmPatches.cs`)!
                exile_redir_mul = torch.where(
                    self.coop_interference & self.has_ally_cc[wb] & self.ally_exiled[wb],
                    1.50,
                    1.00,
                )

                self.active_wave_angle[wb] = self.wave_angle[wb]
                if self.spatial_sim is not None:
                    w_btk = torch.where(is_final, base_btk * 2.55, base_btk) * exile_redir_mul
                    self.spatial_sim.spawn_wave_columns(self, wb, w_btk, self.wave_angle[wb], w_idx, is_final)
                else:
                    reg_w = ~is_final
                    if reg_w.any():
                        rwb = wb[reg_w]
                        r_btk = base_btk[reg_w] * exile_redir_mul[reg_w]
                        flank_share = 0.28 * self.strictness
                        self._adjudicate_wave_attack(rwb, r_btk * (1.0 - flank_share), is_mutant_rush=False, second_best=False)
                        if flank_share > 0.02:
                            self._adjudicate_wave_attack(rwb, r_btk * flank_share, is_mutant_rush=False, second_best=True)

                    if is_final.any():
                        fwb = wb[is_final]
                        self._adjudicate_final_swarm_360(fwb, base_btk[is_final] * 2.55 * exile_redir_mul[is_final])

                # Multi-Faction Ally also receives its own synchronized faction wave (`MultiWaveSwarmPatches.cs`)
                if self.coop_interference:
                    ally_w = self.has_ally_cc[wb] & (~self.ally_exiled[wb])
                    if ally_w.any():
                        awb = wb[ally_w]
                        ally_mult = torch.where(is_final[ally_w], 2.20, 0.80)
                        self.ally_threat_btk[awb] += base_btk[ally_w] * ally_mult
                        self.ally_ping_choke[awb] = self.ally_corridor_chk[awb]

                gap = (200.0 * self.dur_scale[wb]).long().clamp(110, 320)
                self.last_wave_hour[wb] = self.hour[wb]
                self.next_wave_hour[wb] = torch.where(is_final, self.max_hours[wb] + 999, self.hour[wb] + gap)
                self.wave_angle[wb] = torch.rand(wb.numel(), generator=self.gen, device=dev) * (2.0 * np.pi)

                # Wave-stage outcome milestone bonus (compressed under `pure_outcome_rewards` so 6-9 waves
                # sum to ~+0.6..+0.9, strictly dominated by the +5.2..+8.7 official terminal victory score!)
                if self.milestone_shaping:
                    alive_after_w = self.cc_hp[wb] > 0.0
                    if alive_after_w.any():
                        awb_m = wb[alive_after_w]
                        pace_w = self._compute_econ_pace()[awb_m].clamp(0.0, 1.40)
                        if self.stage1_econ_focus:
                            is_fm_w = (self.ep_target_waves[awb_m] == 0) & (self.ep_phase_cap[awb_m] == 0)
                            w_bon = torch.where(is_fm_w, 0.30, 0.15)
                            event_bonus[awb_m] += w_bon
                        elif self.pure_outcome_rewards:
                            event_bonus[awb_m] += 0.06 + 0.06 * pace_w
                        else:
                            event_bonus[awb_m] += 0.22 + 0.38 * pace_w

                # Schedule wave-stage terminal settlement 24h after surviving `ep_target_waves`
                hit_stage_w = (self.ep_target_waves[wb] > 0) & (w_idx >= self.ep_target_waves[wb]) & (self.stage_clear_hour[wb] > 90000)
                if hit_stage_w.any():
                    hwb = wb[hit_stage_w]
                    self.stage_clear_hour[hwb] = self.hour[hwb] + 24

            # 2h.5 Advance 2D Positioned Zombie Particles, Flow-Field Movement & Frontier Sentry Combat (2 x 0.5h)
            if self.spatial_sim is not None:
                self.spatial_sim.step_hour(self, active)

            # 2i. Win / Defeat Terminal Checks (`AllBasesLost`: defeat only when AI's own CC falls, unless `all_bases_lost_rule=False`!)
            if self.all_bases_lost_rule:
                lost = active & (self.cc_hp <= 0.0)
            else:
                lost = active & ((self.cc_hp <= 0.0) | (self.has_ally_cc & (self.ally_cc_hp <= 0.0)))
            if lost.any():
                self.done[lost] = True
                self.won[lost] = False
                self.last_vanilla_score[lost] = self.compute_official_vanilla_score()[lost]
                if self.stage1_econ_focus:
                    self.last_s1_econ[lost] = self._compute_stage1_econ_score()[lost]
                    if self.econ_focus_stage >= 2:
                        surv_l = (self.hour[lost].float() / self.max_hours[lost].float().clamp(min=1.0)).clamp(0.0, 1.0)
                        # v24.4 Semi-MDP Non-Negative Value Shift: strictly non-negative terminal returns (`V(s) >= 0`)
                        # eliminate the `0.998 * V(s) > 1.000 * V(s)` Wait-spam discount sign-flip under 0h/1h clock!
                        # Exact `R(win) - R(loss)` gap is preserved 1:1 via matching `+2.6/+3.0` shift on `survived`/`stage_cleared`.
                        is_fm_l = (self.ep_target_waves[lost] == 0) & (self.ep_phase_cap[lost] == 0)
                        event_bonus[lost] += torch.where(
                            is_fm_l,
                            1.69 * surv_l,
                            torch.zeros_like(surv_l),
                        )
                    else:
                        event_bonus[lost] -= 2.5

            has_stage_cap = (self.ep_target_waves > 0) | (self.ep_phase_cap > 0)
            if self.spatial_sim is not None:
                wave_settled = (self.spatial_sim.active_wave_remaining_btk < 1.0) | (self.hour >= (self.stage_clear_hour + 24))
                stage_cleared = active & (~lost) & has_stage_cap & (self.hour >= self.stage_clear_hour) & wave_settled
            else:
                stage_cleared = active & (~lost) & has_stage_cap & (self.hour >= self.stage_clear_hour)
            if stage_cleared.any():
                self.done[stage_cleared] = True
                self.won[stage_cleared] = True  # Tracks stage pass rate in `evaluate_policy` mastery gates
                if self.stage1_econ_focus:
                    # Dedicated Stage-1 / Stage-1-2 / 4-Phase checkpoint settlement (true terminal)
                    self.truncated[stage_cleared] = False
                    s1_sc = self._compute_stage1_econ_score()[stage_cleared]
                    if self.econ_focus_stage >= 3:
                        pc_c = self.ep_phase_cap[stage_cleared]
                        inf_den = torch.where(pc_c == 1, 180.0, torch.where(pc_c == 2, 340.0, 480.0))
                        inf_mul = (1.0 - self.colonists_infected[stage_cleared] / inf_den).clamp(0.25, 1.0)
                        wf = self.ep_waves_faced[stage_cleared].clamp(min=1.0)
                        wc_rate = ((wf - self.ep_waves_breached[stage_cleared]) / wf).clamp(0.0, 1.0)
                        def_mul = 0.72 + 0.28 * wc_rate
                        base_b = torch.where(pc_c == 1, 5.0, torch.where(pc_c == 2, 5.2, 5.5))
                        scale_b = torch.where(pc_c == 1, 3.4, torch.where(pc_c == 2, 3.6, 3.8))
                        event_bonus[stage_cleared] += base_b + scale_b * s1_sc * inf_mul * def_mul
                    elif self.econ_focus_stage >= 2:
                        inf_den = torch.where(self.ep_target_waves[stage_cleared] == 2, 220.0, 500.0)
                        inf_mul = (1.0 - self.colonists_infected[stage_cleared] / inf_den).clamp(0.30, 1.0)
                        wf = self.ep_waves_faced[stage_cleared].clamp(min=1.0)
                        wc_rate = ((wf - self.ep_waves_breached[stage_cleared]) / wf).clamp(0.0, 1.0)
                        def_mul = 0.72 + 0.28 * wc_rate
                        event_bonus[stage_cleared] += 5.0 + 3.4 * s1_sc * inf_mul * def_mul
                    else:
                        clean_mul = (1.0 - self.colonists_infected[stage_cleared] / 250.0).clamp(0.45, 1.0)
                        event_bonus[stage_cleared] += 2.0 + 3.0 * s1_sc * clean_mul
                    self.last_s1_econ[stage_cleared] = s1_sc
                    self.last_vanilla_score[stage_cleared] = self.compute_official_vanilla_score()[stage_cleared]
                else:
                    self.truncated[stage_cleared] = True
                    self.last_vanilla_score[stage_cleared] = self.compute_official_vanilla_score()[stage_cleared]
                    if not self.pure_outcome_rewards:
                        # Legacy non-bootstrapped stage-end asset valuation
                        pace_sc = self._compute_econ_pace()[stage_cleared]
                        tech_ready = (
                            (self.facility_tier[stage_cleared].float() * 0.22)
                            + (self.econ_tech[stage_cleared].float() * 0.18)
                            + ((self.army[stage_cleared, 2] + self.army[stage_cleared, 3] * 2.5) / 25.0).clamp(max=0.50)
                        ).clamp(0.0, 1.25)
                        event_bonus[stage_cleared] += 0.65 + 0.95 * pace_sc.clamp(0.0, 1.45) + 0.45 * tech_ready

            survived = active & (~lost) & (~stage_cleared) & (self.hour >= self.max_hours)
            if survived.any():
                self.done[survived] = True
                self.won[survived] = True
                self.last_vanilla_score[survived] = self.compute_official_vanilla_score()[survived]
                if self.econ_focus_stage >= 2:
                    s_fm = self._compute_stage1_econ_score()[survived]
                    inf_mul = (1.0 - self.colonists_infected[survived] / 550.0).clamp(0.25, 1.0)
                    off_bon = 0.25 * (self._compute_rl_official_raw_score()[survived] / 3000.0)
                    self.last_s1_econ[survived] = s_fm
                    fm_win_base = 8.6 if self.econ_focus_stage >= 3 else 7.1
                    event_bonus[survived] += fm_win_base + 3.0 * s_fm * inf_mul + off_bon
                elif not self.pure_outcome_rewards:
                    if self.milestone_shaping:
                        pace_win = self._compute_econ_pace()[survived].clamp(0.5, 1.6)
                        event_bonus[survived] += 2.2 * pace_win
                    else:
                        event_bonus[survived] += 2.2  # Official Victory Bonus on top of Survival^2 * Score

            # 2j. v24 Exact 1h Event-Driven Wakeup: stop advancing `still_adv` immediately at this exact 1h mark
            # whenever ANY high-signal game event lands (8h econ tick, major infra/tech finish, Mayor popup,
            # imminent/active wave <=12h, breach/leak alert, or busy K=8 burst continuation)!
            ev_wave_h = ((self.next_wave_hour - self.hour) <= 12) | (
                (self.spatial_sim.active_wave_remaining_btk > 0.5)
                if self.spatial_sim is not None
                else torch.zeros(B, dtype=torch.bool, device=dev)
            )
            ev_breach_h = (
                (self.spatial_sim.recent_breach_alert >= 0.75)
                if self.spatial_sim is not None
                else torch.zeros(B, dtype=torch.bool, device=dev)
            )
            wake_now = settle | ev_build | self.mayor_pending | ev_wave_h | ev_breach_h | hit_burst_cap
            still_adv = still_adv & (~wake_now) & (~self.done)

        # Batched Coupled Co-op Teammate Action (flushed ONCE every 4 steps for all arenas reaching `hour >= ally_next_act_h`
        # — eliminates the 8x FCP neural-net call explosion caused by async `hour % 8 == 0` desynchronization!)
        if self.coop_interference and clock_adv.any():
            self._ally_batch_tick = (self._ally_batch_tick + 1) & 3
            if self._ally_batch_tick == 0:
                self._step_coupled_teammate()

        # Refresh v23 real-zombie-position 32x32 progressive safe frontier ONCE per decision step (4x faster than hourly!)
        if self.spatial_sim is not None and clock_adv.any():
            ca_idx = torch.nonzero(clock_adv, as_tuple=False).squeeze(-1)
            self.spatial_sim.compute_progressive_safe_grid(self, b_idx=ca_idx)
            z_btk_h = torch.matmul(self.reg_zombies[ca_idx], self.btk_weights) + self.reg_mutants[ca_idx] * MUTANT_BTK_WEIGHT + self.reg_giants[ca_idx] * GIANT_BTK_WEIGHT
            auto_ctrl = self.reg_valid[ca_idx] & (~self.reg_controlled[ca_idx]) & (~self.reg_ally_owned[ca_idx]) & (self.reg_safe_frac[ca_idx] >= 0.88) & (z_btk_h < 8.0) & (self.reg_doom_hp[ca_idx] <= 0.0)
            if auto_ctrl.any():
                self.reg_controlled[ca_idx] = self.reg_controlled[ca_idx] | auto_ctrl

        # Pure-outcome economy soft-lock penalty:
        # 1) 0 Sawmills built/queued, Wood < MillWood (20W), and Energy < Sawmill (4E * energy_mul) with no power queued.
        # 2) v12: `Wk < 1 & F < 4 & G >= 120` idle stall with no Food/Housing queued (eliminates v11's 7-day `Wait_SaveGold` loop!).
        q_act_m = self.q_rem_h > 0.0
        has_wood_q = (q_act_m & (self.q_kind == Q_WOOD)).any(dim=1)
        has_pow_q = (q_act_m & (self.q_kind == Q_POWER)).any(dim=1)
        has_tesla_q = (q_act_m & (self.q_kind == Q_TESLA)).any(dim=1)
        has_food_q_sl = (q_act_m & (self.q_kind == Q_FOOD)).any(dim=1)
        has_house_q_sl = (q_act_m & (self.q_kind == Q_HOUSING)).any(dim=1)
        no_wood_prod = (self.reg_wood_built.sum(dim=1) < 0.5) & (~has_wood_q)
        need_tesla_for_wood = self.home_wood_needs_tesla & (self.reg_power_cov[b_idx, self.home_reg] < 0.70) & (~has_tesla_q)
        soft_locked = clock_adv & no_wood_prod & (
            ((self.stock[:, 1] < MILL_COST[1]) & (self.energy_free < 4.0 * self.energy_mul) & (~has_pow_q))
            | (need_tesla_for_wood & (self.stock[:, 1] < TESLA_TOWER_COST[1]))
        )
        if soft_locked.any():
            event_bonus[soft_locked] -= 0.25 if self.stage1_econ_focus else 0.08
        # Energy-Worker deadlock (`E < 1*energy_mul` cannot build Tent + `Wk < 4` cannot build MillWood with none queued):
        # Agent now has native `ACT_PAUSE_FACILITY` (ZX.Commands.PauseProduction) to immediately reclaim +4..10 Wk & E in 0h!
        ew_locked = (
            clock_adv
            & (self.hour >= 24)
            & (self.energy_free < 1.0 * self.energy_mul)
            & (self.workers_free < 4.0)
            & (~has_pow_q)
            & (~has_house_q_sl)
        )
        if ew_locked.any():
            event_bonus[ew_locked] -= 0.22 if self.stage1_econ_focus else 0.12
        if self.stage1_econ_focus:
            food_stall = clock_adv & (self.hour >= 24) & (self.workers_free < 1.0) & (self.food_free < 4.0) & (self.stock[:, 0] >= 120.0) & (~has_food_q_sl) & (~has_house_q_sl)
            if food_stall.any():
                event_bonus[food_stall] -= 0.10
            # Calibrated immediate infection deterrence (complements authentic -10/colonist in official score
            # without 4x over-penalizing midgame expansion!)
            delta_inf_step = (self.colonists_infected - prev_inf_step).clamp(min=0.0)
            if (delta_inf_step > 0.5).any():
                event_bonus -= (delta_inf_step * 0.003).clamp(max=0.35)

        new_pot = self._compute_shaping_potential()
        new_raw_score = self._compute_rl_official_raw_score()
        r_official_delta = (new_raw_score - self.prev_raw_score) / 3000.0
        self.prev_raw_score = new_raw_score

        alpha = float(self.shaping_alpha)
        if alpha <= 1e-6:
            # Phase 2C: 100% Pure Telescoping Official Vanilla Score (zero PBRS, zero artificial event bonuses!)
            new_s1 = self._compute_stage1_econ_score()
            self.prev_s1_econ = new_s1
            self.prev_potential = new_pot
            reward = r_official_delta
        elif self.stage1_econ_focus:
            new_s1 = self._compute_stage1_econ_score()
            raw_r_run = 0.45 * (new_s1 - self.prev_s1_econ)
            # On FullMatch (`ep_target_waves == 0`), cap catastrophic per-step collapse drop at `-0.08` so
            # losing a 1,500-pop colony at Final Swarm NEVER punishes booming more harshly than turtling at 400 pop!
            # (Stage 1/2 stay 100% strictly reversible; FullMatch victory still awards massive `+4.5 + 3.0*s_fm`!)
            is_fm_arena = (self.ep_target_waves == 0) & (self.ep_phase_cap == 0)
            r_run = torch.where(is_fm_arena, raw_r_run.clamp(min=-0.08), raw_r_run)
            self.prev_s1_econ = new_s1
            r_shaped = r_run + event_bonus
            reward = r_shaped if alpha >= 0.9999 else (alpha * r_shaped + (1.0 - alpha) * r_official_delta)
            self.prev_potential = new_pot
        elif self.pure_outcome_rewards:
            # True Ng et al. (1999) PBRS bridge: zero `Phi(s')` ONLY on true terminal states (`done & ~truncated`)
            # so truncated wave-stage exits preserve `Phi(s')` consistently with critic bootstrapping `V(s_T)`.
            true_term = self.done & (~self.truncated)
            next_pot_eff = torch.where(true_term, torch.zeros_like(new_pot), new_pot)
            r_shape = 0.35 * (self.shaping_gamma * next_pot_eff - self.prev_potential)
            reward = r_official_delta + alpha * (r_shape + event_bonus)
            self.prev_potential = next_pot_eff
        else:
            r_shaped = (new_pot - self.prev_potential) + event_bonus
            reward = r_shaped if alpha >= 0.9999 else (alpha * r_shaped + (1.0 - alpha) * r_official_delta)
            self.prev_potential = new_pot

        if self.midgame_fork_prob > 0.0:
            self._capture_midgame_snapshots()

        info = {
            "win_rate": float(self.won[self.done].float().mean().item()) if self.done.any() else 0.0,
            "done_count": int(self.done.sum().item()),
            "truncated": self.truncated.clone(),
            "mean_hour": float(self.hour.float().mean().item()),
            "mean_colonists": float(self.peak_colonists.mean().item()),
            "mean_vanilla_score": float(self.last_vanilla_score[self.done].mean().item()) if self.done.any() else 0.0,
        }
        obs = self.observe()
        return obs, reward, self.done.clone(), info

    def _apply_sub_squad_damage(
        self,
        sub_b: torch.Tensor,
        slot_s: int,
        phys_dmg: torch.Tensor,
        acid_dmg: torch.Tensor,
    ) -> torch.Tensor:
        """Applies physical + armor-ignoring acid damage strictly to offensive squad `slot_s`,
        deducting losses identically from BOTH `sq_units[sub_b, slot_s]` and `army[sub_b]`."""
        if sub_b.numel() == 0:
            return torch.zeros(0, dtype=torch.float32, device=self.device)
        arm = torch.minimum(self.sq_units[sub_b, slot_s].clamp(min=0.0), self.army[sub_b].clamp(min=0.0))
        tot_before = arm.sum(dim=1).clamp(min=1e-4)

        front_so_hp = arm[:, 1] * self.unit_eff_hp[1]
        front_hv_hp = arm[:, 3] * self.unit_eff_hp[3]
        front_pool = front_so_hp + front_hv_hp
        back_pool_raw = arm[:, 0] * self.unit_eff_hp[0] + arm[:, 2] * self.unit_eff_hp[2]
        sustain_shield = front_pool * 0.12

        has_back = back_pool_raw >= 20.0
        has_front = front_pool >= 20.0
        so_acid_share = front_so_hp / front_pool.clamp(min=1.0)
        front_vdf = so_acid_share * self.unit_venom_f[1] + (1.0 - so_acid_share) * self.unit_venom_f[3]
        front_acid = acid_dmg * torch.where(has_back, 0.55, 0.88) * front_vdf
        back_acid = acid_dmg * torch.where(has_front, 0.35, 0.85)

        net_front_dmg = (phys_dmg * torch.where(has_back, 0.82, 1.00) + front_acid - sustain_shield).clamp(min=0.0)
        front_absorbed = torch.minimum(front_pool * 0.72, net_front_dmg)
        back_spill_phys = (net_front_dmg - front_absorbed) + torch.where(has_back, phys_dmg * 0.18, torch.zeros_like(phys_dmg))

        if (front_absorbed > 0.5).any():
            so_share = front_so_hp / front_pool.clamp(min=1.0)
            lost_so = torch.minimum(arm[:, 1], (front_absorbed * so_share) / self.unit_eff_hp[1])
            lost_hv = torch.minimum(arm[:, 3], (front_absorbed * (1.0 - so_share)) / self.unit_eff_hp[3])
        else:
            lost_so = torch.zeros_like(arm[:, 1])
            lost_hv = torch.zeros_like(arm[:, 3])

        back_shield = arm[:, 0] * 7.0 + arm[:, 2] * 18.0
        back_tot_dmg = (back_spill_phys + back_acid - back_shield).clamp(min=0.0)
        back_pool = back_pool_raw.clamp(min=1.0)
        r_share = (arm[:, 0] * self.unit_eff_hp[0]) / back_pool
        lost_r = torch.minimum(arm[:, 0], (back_tot_dmg * r_share) / self.unit_eff_hp[0])
        lost_sn = torch.minimum(arm[:, 2], (back_tot_dmg * (1.0 - r_share)) / self.unit_eff_hp[2])

        lost_vec = torch.minimum(torch.stack([lost_r, lost_so, lost_sn, lost_hv], dim=1).clamp(min=0.0), self.army[sub_b].clamp(min=0.0))
        self.sq_units[sub_b, slot_s] = (arm - lost_vec).clamp(min=0.0)
        self.army[sub_b] = (self.army[sub_b] - lost_vec).clamp(min=0.0)
        lost_sum = lost_vec.sum(dim=1)
        self.units_lost[sub_b] += lost_sum
        self._refund_lost_units(sub_b, lost_vec)
        return (lost_sum / tot_before).clamp(0.0, 1.0)

    def _apply_squad_damage(
        self,
        sub_b: torch.Tensor,
        phys_dmg: torch.Tensor,
        acid_dmg: torch.Tensor,
    ) -> torch.Tensor:
        """Applies physical + armor-ignoring Venom acid damage to `self.army[sub_b]`, routing frontline blows
        to armored Soldiers (`200` eff HP, `0.50` VDF) & Heavy Mechs (`620` eff HP) first before bleeding
        backline Rangers (`63` HP) & Snipers (`158` HP). Returns total unit loss fraction `[0..1]`.
        """
        if sub_b.numel() == 0:
            return torch.zeros(0, dtype=torch.float32, device=self.device)
        arm = self.army[sub_b].clamp(min=0.0)
        tot_before = arm.sum(dim=1).clamp(min=1e-4)

        # Realistic `CLife` regen + wounded-unit micro-rotation shield (~12% eff HP/h for frontline Soldiers/Mechs,
        # ~11% for backline Rangers/Snipers — fixes old 36% Soldier god-mode immunity & prevents deleted acid!).
        front_so_hp = arm[:, 1] * self.unit_eff_hp[1]
        front_hv_hp = arm[:, 3] * self.unit_eff_hp[3]
        front_pool = front_so_hp + front_hv_hp
        back_pool_raw = arm[:, 0] * self.unit_eff_hp[0] + arm[:, 2] * self.unit_eff_hp[2]
        sustain_shield = front_pool * 0.12

        # Acid (`ZXDamageType.ZombieVenom`) ignores armor (`Soldier VDF=0.50`, `Thanatos VDF=1.00` from `UNIT_VENOM_DMG_FACTOR`).
        # Route full acid onto whichever line exists (no 45% acid vanishing into thin air for pure-Soldier armies!).
        has_back = back_pool_raw >= 20.0
        has_front = front_pool >= 20.0
        so_acid_share = front_so_hp / front_pool.clamp(min=1.0)
        front_vdf = so_acid_share * self.unit_venom_f[1] + (1.0 - so_acid_share) * self.unit_venom_f[3]
        front_acid = acid_dmg * torch.where(has_back, 0.55, 0.88) * front_vdf
        back_acid = acid_dmg * torch.where(has_front, 0.35, 0.85)

        net_front_dmg = (phys_dmg * torch.where(has_back, 0.82, 1.00) + front_acid - sustain_shield).clamp(min=0.0)
        # Damage exceeding frontline capacity spills directly onto unscreened backline Rangers & Snipers!
        front_absorbed = torch.minimum(front_pool * 0.72, net_front_dmg)
        back_spill_phys = (net_front_dmg - front_absorbed) + torch.where(has_back, phys_dmg * 0.18, torch.zeros_like(phys_dmg))

        if (front_absorbed > 0.5).any():
            so_share = front_so_hp / front_pool.clamp(min=1.0)
            lost_so = torch.minimum(arm[:, 1], (front_absorbed * so_share) / self.unit_eff_hp[1])
            lost_hv = torch.minimum(arm[:, 3], (front_absorbed * (1.0 - so_share)) / self.unit_eff_hp[3])
        else:
            lost_so = torch.zeros_like(arm[:, 1])
            lost_hv = torch.zeros_like(arm[:, 3])

        back_shield = arm[:, 0] * 7.0 + arm[:, 2] * 18.0
        back_tot_dmg = (back_spill_phys + back_acid - back_shield).clamp(min=0.0)
        back_pool = back_pool_raw.clamp(min=1.0)
        r_share = (arm[:, 0] * self.unit_eff_hp[0]) / back_pool
        lost_r = torch.minimum(arm[:, 0], (back_tot_dmg * r_share) / self.unit_eff_hp[0])
        lost_sn = torch.minimum(arm[:, 2], (back_tot_dmg * (1.0 - r_share)) / self.unit_eff_hp[2])

        lost_vec = torch.stack([lost_r, lost_so, lost_sn, lost_hv], dim=1).clamp(min=0.0)
        self.army[sub_b] = (arm - lost_vec).clamp(min=0.0)
        lost_sum = lost_vec.sum(dim=1)
        self.units_lost[sub_b] += lost_sum
        self._refund_lost_units(sub_b, lost_vec)
        return (lost_sum / tot_before).clamp(0.0, 1.0)

    def _refund_lost_units(self, sub_b: torch.Tensor, lost_vec: torch.Tensor) -> None:
        """Exact vanilla economy refund on unit death: frees `WorkersNeeded` (1 each) and `FoodNeeded` (0/1/1/2)."""
        self.workers_free[sub_b] += lost_vec.sum(dim=1)
        self.food_free[sub_b] += lost_vec[:, 1] + lost_vec[:, 2] + lost_vec[:, 3] * 2.0

    def _adjudicate_final_swarm_360(self, sub_b: torch.Tensor, base_final_btk: torch.Tensor) -> None:
        """Exact 360° All-Direction Final Swarm: awakens remaining wild zombies/DoomPools/Mutants/Giants
        and attacks ALL outer frontier chokepoints simultaneously (splitting mobile army attention!).
        """
        if sub_b.numel() == 0:
            return
        dev = self.device
        # 1. Gather uncleared wild map threat (scaled by 0.52 on 2P/3P Multi-Faction maps so each base takes its hemisphere)
        hemi_mul = torch.where(self.has_ally_cc[sub_b], 0.52, 0.85)
        wild_z_btk = torch.matmul(self.reg_zombies[sub_b], self.btk_weights).sum(dim=1) * 0.42
        wild_doom_btk = self.reg_doom_pool[sub_b].sum(dim=1) * 1.15
        wild_boss_btk = (
            self.reg_mutants[sub_b].sum(dim=1) * MUTANT_BTK_WEIGHT
            + self.reg_giants[sub_b].sum(dim=1) * GIANT_BTK_WEIGHT
        )
        # Wild Mutants & Giants leave their regions to slam into the Final Swarm!
        self.reg_mutants[sub_b] = 0.0
        self.reg_giants[sub_b] = 0.0

        tot_swarm_btk = base_final_btk + (wild_z_btk + wild_doom_btk + wild_boss_btk) * hemi_mul * self.strictness

        u_e = self.chk_edges[sub_b, :, 0].clamp(0, MAX_REGIONS - 1)
        v_e = self.chk_edges[sub_b, :, 1].clamp(0, MAX_REGIONS - 1)
        u_ctrl = torch.gather(self.reg_controlled[sub_b], 1, u_e)
        v_ctrl = torch.gather(self.reg_controlled[sub_b], 1, v_e)
        frontier = self.chk_valid[sub_b] & (u_ctrl ^ v_ctrl)

        # Pick up to `K = 6` active outer frontier chokepoints around the 360° perimeter
        k_max = min(6, MAX_CHOKEPOINTS)
        fr_score = frontier.float() * (1.0 + 0.03 * self.chk_static[sub_b, :, 0]) + 0.01 * torch.rand(
            frontier.shape, generator=self.gen, device=dev
        )
        topk_idx = torch.topk(fr_score, k=k_max, dim=1).indices
        n_front = frontier.sum(dim=1).clamp(1, k_max).float()
        army_split = (1.35 / n_front).clamp(0.24, 1.0)

        for slot_k in range(k_max):
            active_k = (slot_k == 0) | (n_front > float(slot_k))
            if not active_k.any():
                continue
            kb = sub_b[active_k]
            kc = topk_idx[active_k, slot_k]
            share_btk = tot_swarm_btk[active_k] / n_front[active_k]
            self._adjudicate_chokepoint_clash(
                kb,
                kc,
                share_btk,
                clash_hours=15.0,
                is_mutant_rush=False,
                is_final_swarm=True,
                army_split_mul=army_split[active_k],
            )

    def _adjudicate_wave_attack(
        self,
        sub_b: torch.Tensor,
        incoming_btk: torch.Tensor,
        is_mutant_rush: bool,
        second_best: bool = False,
        count_wave_stat: Optional[bool] = None,
    ) -> None:
        dev = self.device
        n = sub_b.numel()
        if n == 0:
            return

        u_e = self.chk_edges[sub_b, :, 0].clamp(0, MAX_REGIONS - 1)
        v_e = self.chk_edges[sub_b, :, 1].clamp(0, MAX_REGIONS - 1)
        u_ctrl = torch.gather(self.reg_controlled[sub_b], 1, u_e)
        v_ctrl = torch.gather(self.reg_controlled[sub_b], 1, v_e)
        frontier = self.chk_valid[sub_b] & (u_ctrl ^ v_ctrl)

        home_xy = self.reg_cent[sub_b, self.home_reg[sub_b]].unsqueeze(1)
        chk_xy = self.chk_static[sub_b, :, 1:3] - home_xy
        ang = torch.atan2(chk_xy[:, :, 1], chk_xy[:, :, 0])
        score = torch.cos(ang - self.wave_angle[sub_b].unsqueeze(1)) - 10.0 * (~frontier).float()
        if second_best:
            top2 = torch.topk(score, k=min(2, MAX_CHOKEPOINTS), dim=1).indices
            hit_c = top2[:, -1]
        else:
            hit_c = score.argmax(dim=1)

        clash_h = 5.0 if is_mutant_rush else 8.0
        self._adjudicate_chokepoint_clash(
            sub_b,
            hit_c,
            incoming_btk,
            clash_hours=clash_h,
            is_mutant_rush=is_mutant_rush,
            is_final_swarm=False,
            army_split_mul=torch.ones(n, dtype=torch.float32, device=dev),
            count_wave_stat=((not is_mutant_rush) and (not second_best)) if count_wave_stat is None else bool(count_wave_stat),
        )

    def _adjudicate_chokepoint_clash(
        self,
        sub_b: torch.Tensor,
        hit_c: torch.Tensor,
        incoming_btk: torch.Tensor,
        clash_hours: float,
        is_mutant_rush: bool,
        is_final_swarm: bool,
        army_split_mul: torch.Tensor,
        count_wave_stat: bool = False,
    ) -> None:
        """Exact Vanilla Chokepoint Siege Adjudicator (`clash_hours` duration):
        - Enforces Sniper single-bullet overkill cap against Flood walkers (forcing ShockTower/Thanatos AOE!);
        - Models Chubby bullet-sponge priority, Harpy single-wall vaulting (`w_tier < 1.8`), Venom armor-bypassing
          acid spit (`CoopTech_AcidResistantCoating` `x0.60`), Boss cleave + Mutant secondary noise cascade,
          and `CoopTech_ShockSuppression` (`-30%` enemy attack speed -> `x1.428` effective wall hold).
        """
        dev = self.device
        n = sub_b.numel()
        if n == 0:
            return
        ar = torch.arange(n, device=dev)
        u_c = self.chk_edges[sub_b, hit_c, 0].clamp(0, MAX_REGIONS - 1)
        v_c = self.chk_edges[sub_b, hit_c, 1].clamp(0, MAX_REGIONS - 1)
        u_ctrl = self.reg_controlled[sub_b, u_c]
        inner_r = torch.where(u_ctrl, u_c, v_c)

        # Geodesic march response factor using exact formation `cells/h` speed (`Sniper = 3.96 cells/h`!)
        is_garrisoned_here = self.garrisoned_chk[sub_b] == hit_c
        w_tier_pre = self.chk_wall_tier[sub_b, hit_c]
        has_wall_pre = w_tier_pre >= 0.5
        d_squad = torch.sqrt(self.reg_dist_sq[sub_b, self.squad_loc_reg[sub_b], inner_r]) + self.squad_transit_h[sub_b] * 6.0
        v_squad = self._army_speed_cells_per_hour(sub_b)
        arrival_lag_h = (d_squad / v_squad) * self.strictness
        raw_march = torch.where(
            is_garrisoned_here,
            torch.full_like(d_squad, 1.15),  # Mounted in towers at this chokepoint: 0 delay + +15% range/elevation!
            torch.where(
                torch.full_like(d_squad, self.strictness) > 0.05,
                ((clash_hours - 0.70 * arrival_lag_h) / clash_hours).clamp(0.08, 0.78),
                torch.full_like(d_squad, 0.75),
            ),
        )
        # v12 Exposed No-Wall Penalty: without a wall (`w_tier < 0.5`), troops cannot stand still shooting for 8h as if
        # an invisible wall held the horde! Tiny Wave 1 (`<=55 BTK`) stays kitable (`0.72x`); larger waves drop to `0.50x`.
        no_wall_mul = 0.72 - 0.22 * ((incoming_btk - 55.0) / 80.0).clamp(0.0, 1.0)
        wall_hold_mul = torch.where(has_wall_pre | (torch.full_like(d_squad, self.strictness) <= 0.05), 1.0, no_wall_mul)
        eff_march = raw_march * army_split_mul * wall_hold_mul

        if count_wave_stat:
            self.ep_waves_faced[sub_b] += 1.0
            self.ep_waves_walled[sub_b] += has_wall_pre.float()
            self.ep_waves_garrisoned[sub_b] += is_garrisoned_here.float()

        # Exact Vanilla brownout (`DisableWithoutEnergy: true` on Ballista, ShockingTower, AND Executor -> 0.0 DPS!)
        pwr_ok = torch.where(self.energy_free[sub_b] >= 0.0, 1.0, 0.0)
        # Unprepared surprise scatter: neither walled, garrisoned, nor powered-turreted against a real wave (`>= 45 BTK`)
        unprepared = (~has_wall_pre) & (~is_garrisoned_here) & (((self.chk_single_dps[sub_b, hit_c] + self.chk_aoe_dps[sub_b, hit_c]) * pwr_ok) < 2.0) & (incoming_btk >= 45.0) & (self.strictness > 0.05)
        if unprepared.any():
            self._damage_houses_in_region(sub_b[unprepared], inner_r[unprepared], 0.14)
        xi = 1.0 + (torch.rand(n, generator=self.gen, device=dev) * 2.0 - 1.0) * self.dr_scale
        arm = self.army[sub_b]

        # Wave composition breakdown: Flood (Weak/Runner) vs Chubby vs Venom vs Harpy vs Boss (Mutant/Giant)
        if is_mutant_rush:
            flood_btk = incoming_btk * 0.20
            chubby_btk = torch.zeros_like(incoming_btk)
            venom_btk = torch.zeros_like(incoming_btk)
            harpy_btk = incoming_btk * 0.05
            boss_btk = incoming_btk * 0.75
        elif is_final_swarm:
            flood_btk = incoming_btk * 0.56
            chubby_btk = incoming_btk * 0.14
            venom_btk = incoming_btk * 0.11
            harpy_btk = incoming_btk * 0.10
            boss_btk = incoming_btk * 0.09
        else:
            e_share = ((self.wave_index[sub_b].float() - 1.5) * 0.065).clamp(0.04, 0.38)
            flood_btk = incoming_btk * (1.0 - e_share)
            chubby_btk = incoming_btk * e_share * 0.44
            venom_btk = incoming_btk * e_share * 0.30
            harpy_btk = incoming_btk * e_share * 0.26
            boss_btk = torch.zeros_like(incoming_btk)

        # 1. AOE Splash (ShockTower/Executor + Thanatos/Titan) vaporizes Flood without overkill cap
        tower_aoe_h = self.chk_aoe_dps[sub_b, hit_c] * pwr_ok
        unit_aoe_h = eff_march * (arm[:, 3] * self.unit_flood_btk_h[3] + arm[:, 1] * 0.49)
        tot_aoe_cap = ((tower_aoe_h + unit_aoe_h) * clash_hours) / xi
        aoe_killed_flood = torch.minimum(flood_btk, tot_aoe_cap)
        spare_aoe = (tot_aoe_cap - aoe_killed_flood).clamp(min=0.0)
        # ShockTower/Thanatos splash also kills 120-HP Harpies/Venoms in range (`35%` splash overlap), barely tickles Chubby/Boss!
        aoe_chip_hv = spare_aoe * 0.35

        # 2. Single-Target Volley (Towers + Snipers/Soldiers/Rangers): Ballista ALSO shuts off in brownout (`* pwr_ok`)!
        tower_sng_h = self.chk_single_dps[sub_b, hit_c] * pwr_ok
        unit_sng_elite_h = eff_march * (arm * self.unit_elite_btk_h.unsqueeze(0)).sum(dim=1)
        sng_elite_cap = ((tower_sng_h + unit_sng_elite_h) * clash_hours) / xi

        sng_rem = sng_elite_cap.clone()
        chub_killed = torch.minimum(chubby_btk, sng_rem * 0.55)
        sng_rem = (sng_rem - chub_killed).clamp(min=0.0)

        boss_killed = torch.minimum(boss_btk, sng_rem * 0.70)
        sng_rem = (sng_rem - boss_killed).clamp(min=0.0)

        hv_in = (harpy_btk + venom_btk - aoe_chip_hv).clamp(min=0.0)
        hv_killed = torch.minimum(hv_in, sng_rem)
        sng_rem = (sng_rem - hv_killed).clamp(min=0.0)

        chub_extra = torch.minimum(chubby_btk - chub_killed, sng_rem)
        chub_killed += chub_extra
        sng_rem = (sng_rem - chub_extra).clamp(min=0.0)

        boss_extra = torch.minimum(boss_btk - boss_killed, sng_rem)
        boss_killed += boss_extra
        sng_rem = (sng_rem - boss_extra).clamp(min=0.0)

        # STRICT OVERKILL CAP: leftover Sniper shots CANNOT kill more than `2.15` walkers per Vet Sniper per hour!
        spare_ratio = (sng_rem / sng_elite_cap.clamp(min=0.25)).clamp(0.0, 1.0)
        max_sng_flood = (
            (
                tower_sng_h * 0.85
                + eff_march
                * (
                    arm[:, 0] * self.unit_flood_btk_h[0]
                    + arm[:, 1] * self.unit_flood_btk_h[1]
                    + arm[:, 2] * self.unit_flood_btk_h[2]
                )
            )
            * clash_hours
            * spare_ratio
        ) / xi
        sng_killed_flood = torch.minimum(flood_btk - aoe_killed_flood, max_sng_flood)

        rem_flood = (flood_btk - aoe_killed_flood - sng_killed_flood).clamp(min=0.0)
        rem_chub = (chubby_btk - chub_killed).clamp(min=0.0)
        hv_surv_frac = ((hv_in - hv_killed) / (harpy_btk + venom_btk).clamp(min=1e-4)).clamp(0.0, 1.0)
        rem_harpy = harpy_btk * hv_surv_frac
        rem_venom = venom_btk * hv_surv_frac
        rem_boss = (boss_btk - boss_killed).clamp(min=0.0)

        rem_total = rem_flood + rem_chub + rem_harpy + rem_venom + rem_boss
        self.killed_btk[sub_b] += (incoming_btk - rem_total).clamp(min=0.0)

        # Mutant secondary noise cascade on wall impact!
        mut_noise_add = (rem_boss * 3.5) if is_mutant_rush else torch.zeros_like(rem_total)
        self.reg_noise[sub_b, inner_r] += ((rem_total * 1.2 + mut_noise_add) * self.noise_mul[sub_b]).clamp(max=480.0)

        # 3. Special-Infected Wall & Defender Damage Mechanics:
        w_tier = self.chk_wall_tier[sub_b, hit_c]
        acid_mul = torch.where(self.coop_tech[sub_b] >= 4, 0.60, 1.00)

        # - Venoms spit armor-ignoring acid over walls at defenders & towers (exact 3.5s/h rate)!
        if (rem_venom > 1.0).any() and self.strictness > 0.05:
            vb = sub_b[rem_venom > 1.0]
            v_acid = rem_venom[rem_venom > 1.0] * 16.8 * acid_mul[rem_venom > 1.0] * eff_march[rem_venom > 1.0]
            self._apply_squad_damage(vb, torch.zeros_like(v_acid), v_acid)

        # - Harpies (`Spd=5.0`) VAULT straight over Tier-1 single walls (`w_tier < 1.8`) without breaking the wall!
        vaulted_harpy_btk = torch.where(w_tier < 1.8, rem_harpy * 0.75, torch.zeros_like(rem_harpy))
        wall_harpy_btk = rem_harpy - vaulted_harpy_btk

        # - CoopTech_ShockSuppression (`-30%` enemy attack speed -> `10/7 = 1.428x` effective wall hold; Spire extends to Bosses!)
        #   Threshold `>= 16.0` (1 ShockingTower at cov>=0.48 = 16.13, prevents 3 Ballistas = 13.44 from false-triggering!)
        has_powered_shock = (self.chk_aoe_dps[sub_b, hit_c] >= 16.0) & (self.energy_free[sub_b] >= 0.0) & (self.coop_tech[sub_b] >= 2)
        non_boss_suppress = torch.where(has_powered_shock, 0.70, 1.00)
        boss_suppress = torch.where(has_powered_shock & self.telescope_done[sub_b], 0.70, 1.00)

        wall_dmg = (
            (rem_flood * 7.28 + rem_chub * 9.52 + wall_harpy_btk * 14.70) * non_boss_suppress * xi
            + rem_venom * 13.30 * acid_mul
            + rem_boss * 20.30 * boss_suppress * xi
        )

        cur_whp = self.chk_wall_hp[sub_b, hit_c]
        self.chk_wall_hp[sub_b, hit_c] = (cur_whp - wall_dmg).clamp(min=0.0)

        # Harpy single-wall vaulting causes interior casualties/infections even if the wood wall itself didn't break!
        harpy_vault_hit = (vaulted_harpy_btk >= 8.0) & (wall_dmg <= cur_whp)
        if harpy_vault_hit.any():
            hb = sub_b[harpy_vault_hit]
            hr_in = inner_r[harpy_vault_hit]
            v_h_btk = vaulted_harpy_btk[harpy_vault_hit]
            self._damage_houses_in_region(hb, hr_in, 0.25)
            self._apply_squad_damage(hb, v_h_btk * 39.2, torch.zeros_like(v_h_btk))

        breached = wall_dmg > cur_whp
        if breached.any():
            bb = sub_b[breached]
            if count_wave_stat:
                self.ep_waves_breached[bb] += 1.0
            br = inner_r[breached]
            bc = hit_c[breached]
            over_btk = (wall_dmg[breached] - cur_whp[breached]) / 8.12 + vaulted_harpy_btk[breached]
            self.chk_wall_tier[bb, bc] = 0.0
            lost_sng_b = self.chk_single_dps[bb, bc] * 0.65
            lost_aoe_b = self.chk_aoe_dps[bb, bc] * 0.65
            self.chk_single_dps[bb, bc] *= 0.35
            self.chk_aoe_dps[bb, bc] *= 0.35
            self._refund_breached_turrets(bb, lost_sng_b, lost_aoe_b)

            lost_col = self._damage_houses_in_region(bb, br, 0.65)
            ally_enc_inf = (self.reg_ally_house_grab[bb, br] * 0.55).clamp(min=0.0)
            self.reg_ally_house_grab[bb, br] -= ally_enc_inf
            self.energy_free[bb] -= 10.0 * self.energy_mul[bb]
            avalanche_btk = over_btk + lost_col * 0.9 + ally_enc_inf * 4.0

            # Surviving mobile army engages the post-breach avalanche (using exact 8h @ 3.5s/h combat equivalents)
            army_buf = (
                self.army[bb, 0] * 7.3
                + self.army[bb, 1] * 18.2
                + self.army[bb, 2] * 17.5
                + self.army[bb, 3] * 119.0
            ) * eff_march[breached]
            unstopped = (avalanche_btk - army_buf).clamp(min=0.0)
            melee_mul = torch.where(has_wall_pre[breached], 1.0, 1.60)
            self._apply_squad_damage(bb, avalanche_btk * 10.5 * melee_mul, rem_venom[breached] * 14.0)

            hit_cc = (br == self.home_reg[bb]) | (unstopped > 30.0)
            if hit_cc.any():
                ccb = bb[hit_cc]
                self.cc_hp[ccb] = (self.cc_hp[ccb] - (0.35 + unstopped[hit_cc] / 170.0)).clamp(min=0.0)

    def _damage_houses_in_region(self, b_sub: torch.Tensor, r_sub: torch.Tensor, frac: float) -> torch.Tensor:
        """Infects `frac` of Tent/Cottage/StoneHouse dwellings in `(b_sub, r_sub)` and returns lost colonists."""
        return self._damage_houses_in_region_vec(
            b_sub, r_sub, torch.full((b_sub.numel(),), float(frac), dtype=torch.float32, device=self.device)
        )

    def _damage_houses_in_region_vec(self, b_sub: torch.Tensor, r_sub: torch.Tensor, frac_vec: torch.Tensor) -> torch.Tensor:
        """Vectorized dwelling infection with per-batch `frac_vec` in `[0..1]` + exact vanilla ledger updates."""
        t_lost = self.reg_tents[b_sub, r_sub] * frac_vec
        c_lost = self.reg_cottages[b_sub, r_sub] * frac_vec
        s_lost = self.reg_stonehouses[b_sub, r_sub] * frac_vec
        self.reg_tents[b_sub, r_sub] -= t_lost
        self.reg_cottages[b_sub, r_sub] -= c_lost
        self.reg_stonehouses[b_sub, r_sub] -= s_lost
        self.reg_houses[b_sub, r_sub] = (self.reg_houses[b_sub, r_sub] - (t_lost + c_lost + s_lost)).clamp(min=0.0)

        lost_col = t_lost * TENT_COLONISTS + c_lost * COTTAGE_COLONISTS + s_lost * STONEHOUSE_COLONISTS
        lost_wkr = t_lost * TENT_WORKERS + c_lost * COTTAGE_WORKERS + s_lost * STONEHOUSE_WORKERS
        mkt_fm = torch.where(self.market_built[b_sub], MARKET_EFF_FOOD_MUL, 1.0)
        freed_food = (t_lost * TENT_FOOD_NEED + c_lost * COTTAGE_FOOD_NEED + s_lost * STONEHOUSE_FOOD_NEED) * mkt_fm
        freed_eng = (t_lost * TENT_ENERGY_NEED + c_lost * COTTAGE_ENERGY_NEED + s_lost * STONEHOUSE_ENERGY_NEED) * self.energy_mul[b_sub]
        lost_gold = t_lost * TENT_GOLD_8H + c_lost * COTTAGE_GOLD_8H + s_lost * STONEHOUSE_GOLD_8H

        self.colonists[b_sub] = (self.colonists[b_sub] - lost_col).clamp(min=CC_INIT_COLONISTS)
        self.colonists_infected[b_sub] += lost_col
        self.workers_free[b_sub] -= lost_wkr
        self.food_free[b_sub] += freed_food
        self.energy_free[b_sub] += freed_eng
        self.housing_gold_8h[b_sub] = (self.housing_gold_8h[b_sub] - lost_gold).clamp(min=0.0)

        # Authentic Vanilla Power Vulnerability: raids hitting a region with unprotected `MillWood` windmills can
        # destroy a windmill (`-30 E`, `+4 Wk`, `-6 G/8h`), reproducing real live `E: 30 -> 0/-20` brownout shocks!
        if self.strictness > 0.05 and (self.reg_mills[b_sub, r_sub] >= 0.99).any():
            p_mill = (frac_vec * 0.80).clamp(0.0, 0.50) * (self.reg_mills[b_sub, r_sub] >= 0.99).float()
            mill_hit = torch.rand(p_mill.shape, generator=self.gen, device=self.device) < p_mill
            if mill_hit.any():
                mb = b_sub[mill_hit]
                mr = r_sub[mill_hit]
                self.reg_mills[mb, mr] = (self.reg_mills[mb, mr] - 1.0).clamp(min=0.0)
                self.energy_free.index_add_(0, mb, torch.full((mb.numel(),), -30.0, dtype=torch.float32, device=self.device))
                self.workers_free.index_add_(0, mb, torch.full((mb.numel(),), 4.0, dtype=torch.float32, device=self.device))
                self.building_upkeep_8h.index_add_(0, mb, torch.full((mb.numel(),), -MILL_GOLD_UPKEEP, dtype=torch.float32, device=self.device))
                self.building_upkeep_8h.clamp_(min=0.0)
        return lost_col

    def _top_facility_pause_specs(self) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        """Returns `(workers, energy_eff, gold_upkeep)` of the top completed tech workshop (`WW=1, SW=2, Foundry>=3`)."""
        ft = self.facility_tier
        z = torch.zeros_like(self.workers_free)
        wk = torch.where(ft >= 3, torch.full_like(z, FOUNDRY_SPEC[5]), torch.where(ft == 2, torch.full_like(z, STONE_WORKSHOP_SPEC[5]), torch.where(ft == 1, torch.full_like(z, WOOD_WORKSHOP_SPEC[5]), z)))
        en_b = torch.where(ft >= 3, torch.full_like(z, FOUNDRY_SPEC[6]), torch.where(ft == 2, torch.full_like(z, STONE_WORKSHOP_SPEC[6]), torch.where(ft == 1, torch.full_like(z, WOOD_WORKSHOP_SPEC[6]), z)))
        up = torch.where(ft >= 3, torch.full_like(z, FOUNDRY_SPEC[7]), torch.where(ft == 2, torch.full_like(z, STONE_WORKSHOP_SPEC[7]), torch.where(ft == 1, torch.full_like(z, WOOD_WORKSHOP_SPEC[7]), z)))
        return wk, en_b * self.energy_mul, up

    def _exec_pause_facility(self, sub_b: torch.Tensor, sub_r: torch.Tensor) -> None:
        """Executes vanilla `ZX.Commands.PauseProduction` on 1 active Quarry / Sawmill / OilPlatform in `(sub_b, sub_r)`
        (exact `ZXRules.dat` `CanBeDisabled=Y` set: Quarry/AdvancedQuarry, Sawmill, OilPlatform ONLY).
        """
        if sub_b.numel() == 0:
            return
        rb, rr = sub_b, sub_r
        tot_q = self.reg_stone_built[rb, rr] + self.reg_iron_built[rb, rr] + self.reg_gold_built[rb, rr]
        act_q = tot_q - self.reg_quarry_paused[rb, rr]
        do_q = act_q >= 0.99
        if do_q.any():
            qb, qr = rb[do_q], rr[do_q]
            aq = act_q[do_q].clamp(min=1.0)
            # Proportional single-quarry share of region Stone (6/tick), Iron (5/tick), Gold (48/tick) active output
            tot_st_y = (self.reg_stone_built[qb, qr] * 6.0 - self.reg_paused_stone_y8h[qb, qr]).clamp(min=0.0)
            tot_ir_y = (self.reg_iron_built[qb, qr] * 5.0 - self.reg_paused_iron_y8h[qb, qr]).clamp(min=0.0)
            tot_gd_y = (self.reg_gold_built[qb, qr] * GOLD_QUARRY_YIELD_8H - self.reg_paused_gold_y8h[qb, qr]).clamp(min=0.0)
            ds_y = torch.minimum(self.res_income_8h[qb, 1], tot_st_y / aq)
            di_y = torch.minimum(self.res_income_8h[qb, 2], tot_ir_y / aq)
            dg_y = torch.minimum(self.gold_mine_income_8h[qb], tot_gd_y / aq)
            self.res_income_8h[qb, 1] = (self.res_income_8h[qb, 1] - ds_y).clamp(min=0.0)
            self.res_income_8h[qb, 2] = (self.res_income_8h[qb, 2] - di_y).clamp(min=0.0)
            self.gold_mine_income_8h[qb] = (self.gold_mine_income_8h[qb] - dg_y).clamp(min=0.0)
            self.reg_paused_stone_y8h[qb, qr] += ds_y
            self.reg_paused_iron_y8h[qb, qr] += di_y
            self.reg_paused_gold_y8h[qb, qr] += dg_y
            self.reg_quarry_paused[qb, qr] += 1.0
            self.workers_free[qb] += 4.0
            self.energy_free[qb] += 4.0 * self.energy_mul[qb]
            self.building_upkeep_8h[qb] = (self.building_upkeep_8h[qb] - QUARRY_GOLD_UPKEEP).clamp(min=0.0)
            self.paused_upkeep_8h[qb] += QUARRY_GOLD_UPKEEP
            self.pause_toggle_cd_h[qb] = 4.0

        rem_w = ~do_q
        if not rem_w.any():
            return
        wb0, wr0 = rb[rem_w], rr[rem_w]
        act_w = self.reg_wood_built[wb0, wr0] - self.reg_wood_paused[wb0, wr0]
        do_w = act_w >= 0.99
        if do_w.any():
            wb, wr = wb0[do_w], wr0[do_w]
            tree_s = self.reg_static[wb, wr, 2]
            per_w_y = (7.0 + tree_s / 10.0).clamp(7.0, 15.0)
            dw_y = torch.minimum(self.res_income_8h[wb, 0], per_w_y)
            self.res_income_8h[wb, 0] = (self.res_income_8h[wb, 0] - dw_y).clamp(min=0.0)
            self.reg_paused_wood_y8h[wb, wr] += dw_y
            self.reg_wood_paused[wb, wr] += 1.0
            self.workers_free[wb] += 4.0
            self.energy_free[wb] += 4.0 * self.energy_mul[wb]
            self.building_upkeep_8h[wb] = (self.building_upkeep_8h[wb] - SAWMILL_GOLD_UPKEEP).clamp(min=0.0)
            self.paused_upkeep_8h[wb] += SAWMILL_GOLD_UPKEEP
            self.pause_toggle_cd_h[wb] = 4.0

        rem_o = ~do_w
        if not rem_o.any():
            return
        ob0, or0 = wb0[rem_o], wr0[rem_o]
        act_o = self.reg_oil_built[ob0, or0] - self.reg_oil_paused[ob0, or0]
        do_o = act_o >= 0.99
        if do_o.any():
            ob, or_i = ob0[do_o], or0[do_o]
            do_y = torch.minimum(self.res_income_8h[ob, 3], torch.full_like(self.res_income_8h[ob, 3], 10.0))
            self.res_income_8h[ob, 3] = (self.res_income_8h[ob, 3] - do_y).clamp(min=0.0)
            self.reg_oil_paused[ob, or_i] += 1.0
            self.workers_free[ob] += 10.0
            self.energy_free[ob] += 30.0 * self.energy_mul[ob]
            self.building_upkeep_8h[ob] = (self.building_upkeep_8h[ob] - OIL_PLATFORM_GOLD_UPKEEP).clamp(min=0.0)
            self.paused_upkeep_8h[ob] += OIL_PLATFORM_GOLD_UPKEEP
            self.pause_toggle_cd_h[ob] = 4.0

    def _exec_resume_facility(self, sub_b: torch.Tensor, sub_r: torch.Tensor) -> None:
        """Executes vanilla `ZX.Commands.ResumeProduction` on 1 paused Sawmill / Quarry / OilPlatform in `(sub_b, sub_r)`."""
        if sub_b.numel() == 0:
            return
        aff_4 = (self.workers_free[sub_b] >= 4.0) & (self.energy_free[sub_b] >= 4.0 * self.energy_mul[sub_b])
        do_w = (self.reg_wood_paused[sub_b, sub_r] >= 0.99) & aff_4
        if do_w.any():
            wb, wr = sub_b[do_w], sub_r[do_w]
            pw_cnt = self.reg_wood_paused[wb, wr].clamp(min=1.0)
            dw_y = self.reg_paused_wood_y8h[wb, wr] / pw_cnt
            self.res_income_8h[wb, 0] += dw_y
            self.reg_paused_wood_y8h[wb, wr] = (self.reg_paused_wood_y8h[wb, wr] - dw_y).clamp(min=0.0)
            self.reg_wood_paused[wb, wr] = (self.reg_wood_paused[wb, wr] - 1.0).clamp(min=0.0)
            self.workers_free[wb] -= 4.0
            self.energy_free[wb] -= 4.0 * self.energy_mul[wb]
            self.building_upkeep_8h[wb] += SAWMILL_GOLD_UPKEEP
            self.paused_upkeep_8h[wb] = (self.paused_upkeep_8h[wb] - SAWMILL_GOLD_UPKEEP).clamp(min=0.0)
            self.pause_toggle_cd_h[wb] = 4.0

        rem_q = ~do_w
        if not rem_q.any():
            return
        rb, rr = sub_b[rem_q], sub_r[rem_q]
        aff_4q = (self.workers_free[rb] >= 4.0) & (self.energy_free[rb] >= 4.0 * self.energy_mul[rb])
        do_q = (self.reg_quarry_paused[rb, rr] >= 0.99) & aff_4q
        if do_q.any():
            qb, qr = rb[do_q], rr[do_q]
            pq_cnt = self.reg_quarry_paused[qb, qr].clamp(min=1.0)
            ds_y = self.reg_paused_stone_y8h[qb, qr] / pq_cnt
            di_y = self.reg_paused_iron_y8h[qb, qr] / pq_cnt
            dg_y = self.reg_paused_gold_y8h[qb, qr] / pq_cnt
            self.res_income_8h[qb, 1] += ds_y
            self.res_income_8h[qb, 2] += di_y
            self.gold_mine_income_8h[qb] += dg_y
            self.reg_paused_stone_y8h[qb, qr] = (self.reg_paused_stone_y8h[qb, qr] - ds_y).clamp(min=0.0)
            self.reg_paused_iron_y8h[qb, qr] = (self.reg_paused_iron_y8h[qb, qr] - di_y).clamp(min=0.0)
            self.reg_paused_gold_y8h[qb, qr] = (self.reg_paused_gold_y8h[qb, qr] - dg_y).clamp(min=0.0)
            self.reg_quarry_paused[qb, qr] = (self.reg_quarry_paused[qb, qr] - 1.0).clamp(min=0.0)
            self.workers_free[qb] -= 4.0
            self.energy_free[qb] -= 4.0 * self.energy_mul[qb]
            self.building_upkeep_8h[qb] += QUARRY_GOLD_UPKEEP
            self.paused_upkeep_8h[qb] = (self.paused_upkeep_8h[qb] - QUARRY_GOLD_UPKEEP).clamp(min=0.0)
            self.pause_toggle_cd_h[qb] = 4.0

        rem_o = ~do_q
        if not rem_o.any():
            return
        ob0, or0 = rb[rem_o], rr[rem_o]
        aff_oil = (self.workers_free[ob0] >= 10.0) & (self.energy_free[ob0] >= 30.0 * self.energy_mul[ob0])
        do_o = (self.reg_oil_paused[ob0, or0] >= 0.99) & aff_oil
        if do_o.any():
            ob, or_i = ob0[do_o], or0[do_o]
            self.res_income_8h[ob, 3] += 10.0
            self.reg_oil_paused[ob, or_i] = (self.reg_oil_paused[ob, or_i] - 1.0).clamp(min=0.0)
            self.workers_free[ob] -= 10.0
            self.energy_free[ob] -= 30.0 * self.energy_mul[ob]
            self.building_upkeep_8h[ob] += OIL_PLATFORM_GOLD_UPKEEP
            self.paused_upkeep_8h[ob] = (self.paused_upkeep_8h[ob] - OIL_PLATFORM_GOLD_UPKEEP).clamp(min=0.0)
            self.pause_toggle_cd_h[ob] = 4.0

    def _refund_breached_turrets(self, b_sub: torch.Tensor, lost_sng: torch.Tensor, lost_aoe: torch.Tensor) -> None:
        """Proportionally refunds upkeep/workers/energy when a chokepoint wall breach destroys turrets."""
        if b_sub.numel() == 0:
            return
        est_bal = (lost_sng / 4.5).clamp(min=0.0)
        est_hvy = ((lost_aoe - est_bal * 3.5).clamp(min=0.0) / 24.0).clamp(min=0.0)
        up_ref = est_bal * BALLISTA_SPEC[7] + est_hvy * SHOCK_SPEC[7]
        wk_ref = est_bal * BALLISTA_SPEC[5] + est_hvy * SHOCK_SPEC[5]
        en_ref = (est_bal * BALLISTA_SPEC[6] + est_hvy * SHOCK_SPEC[6]) * self.energy_mul[b_sub]
        self.building_upkeep_8h.index_add_(0, b_sub, -up_ref)
        self.building_upkeep_8h.clamp_(min=0.0)
        self.workers_free.index_add_(0, b_sub, wk_ref)
        self.energy_free.index_add_(0, b_sub, en_ref)

    def _adjudicate_corridor_spillover(self, sub_b: torch.Tensor, spill_btk: torch.Tensor) -> None:
        """Routes collapse spillover from an exiled teammate onto AI's own frontier chokepoint facing `ally_reg`!"""
        if sub_b.numel() == 0:
            return
        u_e = self.chk_edges[sub_b, :, 0].clamp(0, MAX_REGIONS - 1)
        v_e = self.chk_edges[sub_b, :, 1].clamp(0, MAX_REGIONS - 1)
        u_ctrl = torch.gather(self.reg_controlled[sub_b], 1, u_e)
        v_ctrl = torch.gather(self.reg_controlled[sub_b], 1, v_e)
        frontier = self.chk_valid[sub_b] & (u_ctrl ^ v_ctrl)

        ally_xy = self.reg_cent[sub_b, self.ally_reg[sub_b]].unsqueeze(1)
        d_to_ally = torch.norm(self.chk_static[sub_b, :, 1:3] - ally_xy, dim=-1)
        cor_score = torch.where(frontier, -d_to_ally, torch.full_like(d_to_ally, -1e6))
        hit_c = torch.where(frontier.any(dim=1), cor_score.argmax(dim=1), self.ally_corridor_chk[sub_b])

        u_c = self.chk_edges[sub_b, hit_c, 0].clamp(0, MAX_REGIONS - 1)
        v_c = self.chk_edges[sub_b, hit_c, 1].clamp(0, MAX_REGIONS - 1)
        inner_r = torch.where(self.reg_controlled[sub_b, u_c], u_c, torch.where(self.reg_controlled[sub_b, v_c], v_c, self.home_reg[sub_b]))

        pwr_ok = torch.where(self.energy_free[sub_b] >= 0.0, 1.0, 0.0)
        cor_def = (self.chk_aoe_dps[sub_b, hit_c] * 7.5 + self.chk_single_dps[sub_b, hit_c] * 6.5) * pwr_ok
        rem_spill = (spill_btk - cor_def).clamp(min=0.0)
        self.killed_btk[sub_b] += (spill_btk - rem_spill).clamp(min=0.0)

        wall_dmg = rem_spill * 7.7
        cur_whp = self.chk_wall_hp[sub_b, hit_c]
        self.chk_wall_hp[sub_b, hit_c] = (cur_whp - wall_dmg).clamp(min=0.0)
        breached = wall_dmg > cur_whp
        if breached.any():
            bb = sub_b[breached]
            bc = hit_c[breached]
            br = inner_r[breached]
            over_btk = (wall_dmg[breached] - cur_whp[breached]) / 7.7
            self.chk_wall_tier[bb, bc] = 0.0
            lost_col = self._damage_houses_in_region(bb, br, 0.45)
            army_buf = self.army[bb, 0] * 7.0 + self.army[bb, 1] * 17.5 + self.army[bb, 2] * 16.8 + self.army[bb, 3] * 114.8
            unstopped = (over_btk + lost_col * 0.8 - army_buf).clamp(min=0.0)
            if (unstopped > 25.0).any():
                ccb = bb[unstopped > 25.0]
                u_val = unstopped[unstopped > 25.0]
                is_home_hit = br[unstopped > 25.0] == self.home_reg[ccb]
                cc_dmg = torch.where(is_home_hit, 0.30 + u_val / 220.0, (0.15 + u_val / 520.0).clamp(max=0.42))
                self.cc_hp[ccb] = (self.cc_hp[ccb] - cc_dmg).clamp(min=0.0)

    def _build_ally_obs_mirror(self) -> EnvStepBatch:
        """Constructs a fast mirrored `EnvStepBatch` centered on `ally_reg` for neural FCP/Self-Play inference."""
        base_obs = self.observe()
        g = base_obs.global_feat.clone()
        R = base_obs.region_feat.clone()
        C = base_obs.choke_feat.clone()
        B = self.B
        dev = self.device
        b_idx = torch.arange(B, device=dev)

        g[:, 20] = torch.log1p(self.ally_colonists) / 8.0
        g[:, 36] = self.ally_cc_hp
        g[:, 37] = self.cc_hp
        g[:, 38] = 0.0

        # Swap self/ally ownership and hop distances in region features
        R[:, :, 0] = self.reg_ally_owned.float()
        R[:, :, 1] = self.reg_controlled.float()
        R[:, :, 6] = (self.reg_dist_ally / 160.0).clamp(0.0, 2.0) * (self.reg_explored >= 0.15).float()
        R[:, :, 7] = (self.reg_dist_self / 160.0).clamp(0.0, 2.0) * (self.reg_explored >= 0.15).float()

        am = torch.zeros((B, NUM_MACRO_ACTIONS), dtype=torch.bool, device=dev)
        tm = torch.zeros((B, NUM_MACRO_ACTIONS, NUM_POINTER_TARGETS), dtype=torch.bool, device=dev)
        canon = torch.zeros((B, NUM_POINTER_TARGETS), dtype=torch.bool, device=dev)
        canon[b_idx, self.ally_reg] = True

        for a_code in (
            ACT_WAIT_SAVE_GOLD,
            ACT_EXPAND_HOUSING,
            ACT_BUILD_FOOD,
            ACT_BUILD_WOOD,
            ACT_BUILD_STONE,
            ACT_BUILD_IRON,
            ACT_BUILD_POWER,
            ACT_BUILD_TECH_FACILITY,
            ACT_RESEARCH_ECON_TECH,
            ACT_RESEARCH_DEFENSE_TECH,
            ACT_RESEARCH_UNIT_TECH,
            ACT_BUILD_MILITARY_PROD,
            ACT_TRAIN_RANGER,
            ACT_TRAIN_SOLDIER,
            ACT_TRAIN_SNIPER,
            ACT_FORTIFY_CHOKEPOINT,
            ACT_GARRISON_CHOKEPOINT,
            ACT_CLEAR_REGION,
            ACT_RETREAT_SILENCE,
        ):
            am[:, a_code] = True
            tm[:, a_code] = canon

        am[:, ACT_BUILD_OIL] = self.hour >= 420
        tm[:, ACT_BUILD_OIL] = canon
        am[:, ACT_TRAIN_HEAVY_AOE] = self.hour >= 520
        tm[:, ACT_TRAIN_HEAVY_AOE] = canon
        am[:, ACT_CONTRIBUTE_WONDER] = (self.hour >= 480) & (self.wonder_progress < 1.0)
        tm[:, ACT_CONTRIBUTE_WONDER] = canon

        return EnvStepBatch(
            global_feat=g,
            region_feat=R,
            choke_feat=C,
            choke_edges=self.chk_edges,
            region_valid=self.reg_valid,
            choke_valid=self.chk_valid,
            action_mask=am,
            target_mask=tm,
        )

    def _step_coupled_teammate(self, active_mask: Optional[torch.Tensor] = None) -> None:
        """Executes 1 batched macro-turn of the coupled Co-op Teammate per 8 game hours (`hour >= ally_next_act_h`)."""
        base_live = active_mask if active_mask is not None else (~self.done)
        live = (
            base_live
            & (~self.done)
            & (~self.ally_exiled)
            & (self.hour >= self.ally_next_act_h)
            & (self.has_ally_cc | (self.encroachment_scale > 0.0))
        )
        if not live.any():
            return
        self.ally_next_act_h[live] = self.hour[live] + 8
        dev = self.device
        B = self.B
        b_idx = torch.arange(B, device=dev)

        if self.teammate_pool is not None and hasattr(self.teammate_pool, "act_teammate_batch"):
            live_idx = torch.nonzero(live, as_tuple=False).squeeze(-1)
            ally_obs_full = self._build_ally_obs_mirror()
            ally_obs_sub = EnvStepBatch(
                global_feat=ally_obs_full.global_feat[live_idx],
                region_feat=ally_obs_full.region_feat[live_idx],
                choke_feat=ally_obs_full.choke_feat[live_idx],
                choke_edges=ally_obs_full.choke_edges[live_idx],
                region_valid=ally_obs_full.region_valid[live_idx],
                choke_valid=ally_obs_full.choke_valid[live_idx],
                action_mask=ally_obs_full.action_mask[live_idx],
                target_mask=ally_obs_full.target_mask[live_idx],
            )
            sub_act, _ = self.teammate_pool.act_teammate_batch(ally_obs_sub, self.ally_persona[live_idx], generator=self.gen)
            ally_act = torch.full((B,), ACT_WAIT_SAVE_GOLD, dtype=torch.long, device=dev)
            ally_act[live_idx] = sub_act
        else:
            # Vectorized persona-calibrated distribution when running standalone without checkpoint pool
            probs = torch.zeros((B, NUM_MACRO_ACTIONS), dtype=torch.float32, device=dev)
            p = self.ally_persona
            probs[:, ACT_WAIT_SAVE_GOLD] = torch.where(p == 1, 0.42, 0.06)
            probs[:, ACT_EXPAND_HOUSING] = torch.where(p == 2, 0.36, torch.where(p == 4, 0.24, 0.16))
            probs[:, ACT_BUILD_FOOD] = torch.where(p == 2, 0.22, 0.10)
            probs[:, ACT_BUILD_STONE] = torch.where(p == 4, 0.15, 0.06)
            probs[:, ACT_BUILD_IRON] = torch.where(p == 4, 0.18, 0.07)
            probs[:, ACT_BUILD_OIL] = torch.where((p == 4) & (self.hour >= 360), 0.14, 0.03)
            probs[:, ACT_TRAIN_SOLDIER] = torch.where(p == 3, 0.28, 0.10)
            probs[:, ACT_TRAIN_SNIPER] = torch.where(p == 0, 0.16, 0.06)
            probs[:, ACT_FORTIFY_CHOKEPOINT] = torch.where(p == 0, 0.22, torch.where(p == 2, 0.02, 0.08))
            probs[:, ACT_CLEAR_REGION] = torch.where(p == 3, 0.34, torch.where(p == 4, 0.16, 0.08))
            probs[:, ACT_CONTRIBUTE_WONDER] = torch.where((p == 0) & (self.hour >= 480) & (self.wonder_progress < 1.0), 0.10, 0.0)
            probs = probs / probs.sum(dim=-1, keepdim=True).clamp(min=1e-6)
            ally_act = torch.multinomial(probs, num_samples=1, generator=self.gen).squeeze(-1)

        la = lambda code: live & (ally_act == code)

        # 1. Housing / Food growth + Land-Grabber housing/farm encroachment into AI's territory
        m_h = la(ACT_EXPAND_HOUSING) | la(ACT_BUILD_FOOD)
        if m_h.any():
            self.ally_colonists[m_h] = (self.ally_colonists[m_h] + 24.0).clamp(max=1600.0)
            if self.encroachment_scale > 0.01:
                p_grab = torch.where(self.ally_persona[m_h] == 4, 0.65, torch.where(self.ally_persona[m_h] == 2, 0.20, 0.04))
                do_grab = torch.rand(m_h.sum(), generator=self.gen, device=dev) < (p_grab * min(1.5, self.encroachment_scale))
                if do_grab.any():
                    gb = b_idx[m_h][do_grab]
                    # Prefer encroaching on AI's controlled/explored regions closest to `ally_reg` (border/corridor sprawl!)
                    cand = self.reg_valid[gb] & (~self.reg_human_voronoi[gb]) & (self.reg_explored[gb] >= 0.35)
                    has_c = cand.any(dim=1)
                    if has_c.any():
                        gbb = gb[has_c]
                        d_score = torch.where(cand[has_c], -self.reg_dist_ally[gbb], torch.full_like(self.reg_dist_ally[gbb], -1e6))
                        gr = d_score.argmax(dim=1)
                        rem_cap = (self.reg_static[gbb, gr, 1] - self.reg_houses[gbb, gr] - self.reg_ally_house_grab[gbb, gr]).clamp(min=0.0)
                        grab_amt = torch.minimum(rem_cap, (4.0 + 5.0 * torch.rand(gbb.numel(), generator=self.gen, device=dev)) * self.encroachment_scale)
                        self.reg_ally_house_grab[gbb, gr] += grab_amt

        # 2. Mining + Land-Grabber Stone/Iron/Oil vein snatching inside AI's half
        for act_c, mine_slot, stat_col in (
            (ACT_BUILD_STONE, 0, 4),
            (ACT_BUILD_IRON, 1, 5),
            (ACT_BUILD_OIL, 2, 7),
        ):
            m_m = la(act_c)
            if m_m.any():
                self.ally_def_btk[m_m] += 8.0
                if self.encroachment_scale > 0.01:
                    p_snatch = torch.where(self.ally_persona[m_m] == 4, 0.60, 0.06) * min(1.5, self.encroachment_scale)
                    do_sn = torch.rand(m_m.sum(), generator=self.gen, device=dev) < p_snatch
                    if do_sn.any():
                        sb = b_idx[m_m][do_sn]
                        built_t = self.reg_stone_built if mine_slot == 0 else (self.reg_iron_built if mine_slot == 1 else self.reg_oil_built)
                        rem_v = self.reg_static[sb, :, stat_col] - built_t[sb] - self.reg_ally_mine_grab[sb, :, mine_slot]
                        cand_v = self.reg_valid[sb] & (~self.reg_human_voronoi[sb]) & (rem_v >= 1.0)
                        has_v = cand_v.any(dim=1)
                        if has_v.any():
                            sbb = sb[has_v]
                            v_score = torch.where(cand_v[has_v], -self.reg_dist_ally[sbb], torch.full_like(self.reg_dist_ally[sbb], -1e6))
                            sr = v_score.argmax(dim=1)
                            self.reg_ally_mine_grab[sbb, sr, mine_slot] += 1.0

        # 3. Military & Chokepoint Fortification
        m_tr = la(ACT_TRAIN_RANGER) | la(ACT_TRAIN_SOLDIER) | la(ACT_TRAIN_SNIPER) | la(ACT_TRAIN_HEAVY_AOE) | la(ACT_BUILD_MILITARY_PROD)
        if m_tr.any():
            gain = torch.where(ally_act[m_tr] == ACT_TRAIN_HEAVY_AOE, 42.0, torch.where(ally_act[m_tr] == ACT_TRAIN_SNIPER, 26.0, 16.0))
            self.ally_army_btk[m_tr] = (self.ally_army_btk[m_tr] + gain).clamp(max=1600.0)

        m_ft = la(ACT_FORTIFY_CHOKEPOINT) | la(ACT_GARRISON_CHOKEPOINT)
        if m_ft.any():
            self.ally_def_btk[m_ft] = (self.ally_def_btk[m_ft] + 58.0).clamp(max=2200.0)

        # 4. Loud-Rusher Gunfire Noise Injection into Shared `LayerActivity` Noise Grid!
        m_cl = la(ACT_CLEAR_REGION)
        if m_cl.any():
            cb = b_idx[m_cl]
            self.ally_army_btk[cb] += 6.0
            # Pick a region adjacent to `ally_reg` (or `ally_reg` itself) where gunfire erupts
            nbs = self.reg_adj[cb, self.ally_reg[cb]] & self.reg_valid[cb]
            loud_r = torch.where(nbs.any(dim=1), nbs.float().argmax(dim=1), self.ally_reg[cb])
            gun_loud = torch.where(
                self.ally_persona[cb] == 3,
                280.0 + 180.0 * torch.rand(cb.numel(), generator=self.gen, device=dev),
                55.0 + 45.0 * torch.rand(cb.numel(), generator=self.gen, device=dev),
            ) * self.noise_mul[cb]
            self.reg_noise[cb, loud_r] += gun_loud

        # 5. Co-op Shared Wonder Contribution
        m_w = la(ACT_CONTRIBUTE_WONDER)
        if m_w.any():
            wb = b_idx[m_w]
            self.wonder_progress[wb] = (self.wonder_progress[wb] + 0.34).clamp(max=1.0)
            newly_done = (self.wonder_progress[wb] >= 1.0) & (~self.telescope_done[wb])
            if newly_done.any():
                d_idx = wb[newly_done]
                self.telescope_done[d_idx] = True
                self.reg_explored[d_idx] = self.reg_valid[d_idx].float()
                self.energy_free[d_idx] += 150.0
