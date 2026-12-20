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
    WALL_WOOD_BUILD_HOURS,
    WALL_WOOD_HP,
    WALL_WOOD_LINE_COST,
    WAREHOUSE_EFF_RES_MUL,
    WAREHOUSE_SPEC,
    WAREHOUSE_STORAGE_ADD,
    WOOD_WORKSHOP_SPEC,
)

GLOBAL_FEAT_DIM = 54
REGION_FEAT_DIM = 32
CHOKE_FEAT_DIM = 18
NUM_MACRO_ACTIONS = 30
NUM_POINTER_TARGETS = MAX_REGIONS + MAX_CHOKEPOINTS  # 36 + 64 = 100
BUILD_QUEUE_SLOTS = 12

# 30 Macro-Action IDs (100% identical interface to v1 & docs/33)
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


@dataclass
class EnvStepBatch:
    global_feat: torch.Tensor   # [B, 48] float32
    region_feat: torch.Tensor   # [B, 36, 28] float32
    choke_feat: torch.Tensor    # [B, 64, 18] float32
    choke_edges: torch.Tensor   # [B, 64, 2] int64
    region_valid: torch.Tensor  # [B, 36] bool
    choke_valid: torch.Tensor   # [B, 64] bool
    action_mask: torch.Tensor   # [B, 30] bool
    target_mask: torch.Tensor   # [B, 30, 100] bool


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
        score_lut = torch.ones(7, dtype=torch.float32, device=self.device)
        for tid, spec in VANILLA_THEMES.items():
            noise_lut[tid] = spec.noise_sensitivity_mul
            energy_lut[tid] = spec.energy_need_mul
            speed_lut[tid] = spec.unit_speed_mul
            score_lut[tid] = THEME_SCORE_FACTORS.get(tid, 1.0)
        self.theme_noise_lut = noise_lut
        self.theme_energy_lut = energy_lut
        self.theme_speed_lut = speed_lut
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
        # v10 3-stage curriculum: skips trivial Wave 1 (~60 BTK) and easy Day 30-40 Wave 3-4 lull (~142-218 BTK)
        # Stage 1 = Wave 2 (~Day 20, 20% prog), Stage 2 = Wave 6 (~Day 52, 54% prog, ~517 BTK), Stage 0/3 = Full Match
        self._stage_wave_counts = (0, 2, 6, 0)
        self._allocate_state_tensors()
        self.reset()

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

        # Sequential Barracks/EngineeringCenter Training Queue: [Rangers, Soldiers, Snipers, HeavyAOE]
        self.train_queued = torch.zeros((B, 4), dtype=torch.float32, device=dev)
        self.train_prog_h = torch.zeros((B, 4), dtype=torch.float32, device=dev)

        self.facility_tier = torch.zeros(B, dtype=torch.long, device=dev)
        self.facility_pending = torch.zeros(B, dtype=torch.bool, device=dev)
        self.foundry_tech_done = torch.zeros(B, dtype=torch.bool, device=dev)
        self.oil_tech_done = torch.zeros(B, dtype=torch.bool, device=dev)
        self.lookout_tech_done = torch.zeros(B, dtype=torch.bool, device=dev)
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

        # Mobile Army & Geodesic March State
        self.army = torch.zeros((B, 4), dtype=torch.float32, device=dev)
        self.squad_loc_reg = torch.zeros(B, dtype=torch.long, device=dev)
        self.squad_transit_h = torch.zeros(B, dtype=torch.float32, device=dev)
        self.active_clear_reg = torch.full((B,), -1, dtype=torch.long, device=dev)
        self.garrisoned_chk = torch.full((B,), -1, dtype=torch.long, device=dev)
        self.last_garrison_h = torch.full((B,), -100, dtype=torch.long, device=dev)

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
        self.home_stone_needs_tesla = torch.zeros(B, dtype=torch.bool, device=dev)
        self.reg_controlled = torch.zeros((B, MAX_REGIONS), dtype=torch.bool, device=dev)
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
        inf_ded = torch.minimum(0.50 * surv_pts, 2.0 * self.colonists_infected.clamp(min=0.0))
        running = (surv_pts - inf_ded) + 0.5 * self.colonists.clamp(min=0.0) + 0.1 * est_kills + wonder_pts

        win_base = (
            1000.0
            + (500.0 - self.colonists_infected.clamp(min=0.0)).clamp(min=0.0)
            + (500.0 - self.units_lost.clamp(min=0.0)).clamp(min=0.0)
            + self.colonists.clamp(min=0.0) / 20.0
            + est_kills / 100.0
        )
        win_raw = win_base * 10.0 + wonder_pts
        is_full_win = self.won & (~self.truncated)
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
        """Pre-unit-upkeep economic gold income per tick (so training army never double-penalizes econ pace)."""
        bank_mul = torch.where(self.bank_built, BANK_EFF_GOLD_MUL, 1.0)
        wh_mul = torch.where(self.warehouse_count >= 1.0, WAREHOUSE_EFF_RES_MUL, 1.0)
        return CC_GOLD_INCOME_8H + self.housing_gold_8h * bank_mul + self.gold_mine_income_8h * wh_mul - self.building_upkeep_8h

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
        rax_q = (q_act & (self.q_kind == Q_BARRACKS)).float().sum(dim=1)
        rax_val = (self.barracks_count + rax_q).clamp(max=8.0) * 950.0
        oil_val = self.reg_oil_built.sum(dim=1).clamp(max=16.0) * 1900.0

        ut = self.unit_tech
        ut_done = torch.where(ut >= 2, 1800.0, torch.where(ut == 1, 700.0, 0.0))
        ut_pend = torch.where((q_act & (self.q_kind == Q_UNIT_TECH)).any(dim=1), 700.0 + ut.float() * 400.0, z)
        dt = self.def_tech
        dt_done = torch.where(dt >= 3, 2700.0, torch.where(dt == 2, 1400.0, torch.where(dt == 1, 500.0, 0.0)))
        dt_pend = torch.where((q_act & (self.q_kind == Q_DEF_TECH)).any(dim=1), 500.0 + dt.float() * 400.0, z)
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
            q_act_s = self.q_rem_h > 0.0
            has_dt_q = (q_act_s & (self.q_kind == Q_DEF_TECH)).any(dim=1).float()
            has_ut_q = (q_act_s & (self.q_kind == Q_UNIT_TECH)).any(dim=1).float()
            eff_fac = (
                self.facility_tier.float()
                + self.market_built.float()
                + self.bank_built.float()
                + self.warehouse_count.clamp(max=1.0)
                + 0.80 * self.facility_pending.float()
            ).clamp(max=6.0)
            eff_dt = (self.def_tech.float() + 0.80 * has_dt_q).clamp(max=3.0)
            eff_ut = (self.unit_tech.float() + 0.80 * has_ut_q).clamp(max=2.0)
            ts = float(self.tech_shaping_scale)

            # Phase 1 (D0-D20): Clean early economic engine (`econ_tech` trimmed 180 -> 95 so it never crowds out Iron/Oil/Clear!)
            p1_econ = (
                col.clamp(max=1800.0) * 1.15
                + eg.clamp(max=2400.0) * 1.00
                + eff_fac * 150.0
                + self.econ_tech.clamp(max=4).float() * 95.0
                + self.barracks_count.clamp(max=4.0) * 50.0
            )
            # Phase 2 (D20-D50): Map expansion, clearing kills & capped strategic Iron/Oil/Foundry readiness
            p2_expand = (
                (self.reg_controlled.float().sum(dim=1) - 1.0).clamp(0.0, 10.0) * 340.0
                + (self.killed_btk * 0.22).clamp(max=2200.0)
                + self.res_income_8h[:, 2].clamp(max=28.0) * 16.0
                + self.res_income_8h[:, 3].clamp(max=24.0) * 24.0
                + ts * (eff_dt * 240.0 + eff_ut * 280.0 + self.eng_center_count.clamp(max=2.0) * 240.0)
            )
            # Phase 3 (D50-D70): Quality-weighted total fighting army value + fortified final-wave perimeter
            army_combat_val = (
                self.army[:, 0].clamp(max=60.0) * 4.0
                + self.army[:, 1].clamp(max=40.0) * 7.0
                + self.army[:, 2].clamp(max=180.0) * 18.0
                + self.army[:, 3].clamp(max=40.0) * 85.0
            )
            turret_val = (self.chk_single_dps.sum(dim=1) * 7.0 + self.chk_aoe_dps.sum(dim=1) * 8.0).clamp(max=2200.0)
            wall_val = ((self.chk_wall_max_hp - 1.0).clamp(min=0.0).sum(dim=1) * 0.12).clamp(max=1200.0)
            p3_army_def = (
                army_combat_val
                + turret_val
                + wall_val
                + self.barracks_count.clamp(max=6.0) * 60.0
                + self.eng_center_count.clamp(max=2.0) * 180.0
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
            eff_fac = (
                self.facility_tier.float()
                + self.market_built.float()
                + self.bank_built.float()
                + self.warehouse_count.clamp(max=1.0)
                + 0.80 * self.facility_pending.float()
            ).clamp(max=6.0)
            eff_dt = (self.def_tech.float() + 0.80 * has_dt_q).clamp(max=3.0)
            eff_ut = (self.unit_tech.float() + 0.80 * has_ut_q).clamp(max=2.0)
            turret_pts = (self.chk_single_dps.sum(dim=1) * 6.0 + self.chk_aoe_dps.sum(dim=1) * 4.5).clamp(max=1200.0)
            kill_pts = (self.killed_btk * 0.16).clamp(max=1400.0)
            ts = float(self.tech_shaping_scale)
            tech_econ = (
                eff_fac * 160.0
                + self.econ_tech.clamp(max=4).float() * 180.0
                + self.barracks_count.clamp(max=4.0) * 55.0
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
                + self.reg_controlled.float().sum(dim=1) * 180.0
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
            + self.reg_controlled.float().sum(dim=1) * 180.0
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
        mk_s = (MARKET_SPEC[0] + TECH_MARKET_GOLD, MARKET_SPEC[1], MARKET_SPEC[2], MARKET_SPEC[3], MARKET_SPEC[4], MARKET_SPEC[5], MARKET_SPEC[6], MARKET_SPEC[7], MARKET_SPEC[8] + TECH_RESEARCH_HOURS)
        sw_s = (STONE_WORKSHOP_SPEC[0] + TECH_STONE_WORKSHOP_GOLD, STONE_WORKSHOP_SPEC[1], STONE_WORKSHOP_SPEC[2], STONE_WORKSHOP_SPEC[3], STONE_WORKSHOP_SPEC[4], STONE_WORKSHOP_SPEC[5], STONE_WORKSHOP_SPEC[6], STONE_WORKSHOP_SPEC[7], STONE_WORKSHOP_SPEC[8] + TECH_RESEARCH_HOURS)
        wh_s = (WAREHOUSE_SPEC[0] + TECH_WAREHOUSE_GOLD, WAREHOUSE_SPEC[1], WAREHOUSE_SPEC[2], WAREHOUSE_SPEC[3], WAREHOUSE_SPEC[4], WAREHOUSE_SPEC[5], WAREHOUSE_SPEC[6], WAREHOUSE_SPEC[7], WAREHOUSE_SPEC[8] + TECH_RESEARCH_HOURS)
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

        if self.strictness <= 0.05:
            self._complete_queue_items(bi, torch.full_like(bi, kind), tgt[mask], v1_vec, v2_vec, ug_vec, uw_vec)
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
                self.q_upkeep_g[eb, es], self.q_upkeep_w[eb, es],
            )

        self.q_rem_h[bi, slot] = h_vec
        self.q_kind[bi, slot] = kind
        self.q_tgt[bi, slot] = tgt[mask]
        self.q_val1[bi, slot] = v1_vec
        self.q_val2[bi, slot] = v2_vec
        self.q_upkeep_g[bi, slot] = ug_vec
        self.q_upkeep_w[bi, slot] = uw_vec

    def _complete_queue_items(
        self,
        bi: torch.Tensor,
        kinds: torch.Tensor,
        tgts: torch.Tensor,
        v1: torch.Tensor,
        v2: torch.Tensor,
        up_g: Optional[torch.Tensor] = None,
        up_w: Optional[torch.Tensor] = None,
    ) -> None:
        if bi.numel() == 0:
            return
        # Vanilla upkeep begins strictly on construction completion (verified against Run 18 D00H12->D01H00).
        if up_g is not None:
            self.building_upkeep_8h.scatter_add_(0, bi, up_g)
        if up_w is not None:
            self.building_wood_upkeep_8h.scatter_add_(0, bi, up_w)
        m = kinds == Q_HOUSING
        if m.any():
            b, r, cnt, mode_code = bi[m], tgts[m], v1[m], v2[m]
            # mode_code:
            # 1.0 = new Tent (+4 col, +2 wkr, +7.8G)
            # 2.0 = in-place upgrade Tent -> Cottage (+4 col, +2 wkr, +10.0G)
            # 3.0 = in-place upgrade Cottage -> StoneHouse (+8 col, +4 wkr, +21.7G)
            # 12.0 = new Cottage on open land (+8 col, +4 wkr, +17.8G)
            # 13.0 = new StoneHouse on open land (+16 col, +8 wkr, +39.5G)
            is_new_tent = mode_code < 1.5
            is_upg_cot = (mode_code >= 1.5) & (mode_code < 2.5)
            is_upg_stn = (mode_code >= 2.5) & (mode_code < 5.0)
            is_new_cot = (mode_code >= 10.0) & (mode_code < 12.5)
            is_new_stn = mode_code >= 12.5

            self.reg_tents[b, r] += torch.where(is_new_tent, cnt, torch.zeros_like(cnt))
            self.reg_cottages[b, r] += torch.where(is_upg_cot | is_new_cot, cnt, torch.zeros_like(cnt))
            self.reg_stonehouses[b, r] += torch.where(is_upg_stn | is_new_stn, cnt, torch.zeros_like(cnt))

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
            self.colonists[b] += cnt * col_add
            self.peak_colonists[b] = torch.maximum(self.peak_colonists[b], self.colonists[b])
            self.workers_free[b] += cnt * wkr_add
            self.housing_gold_8h[b] += cnt * gold_add

        m = kinds == Q_FOOD
        if m.any():
            self.food_free[bi[m]] += v1[m]

        m = kinds == Q_WOOD
        if m.any():
            self.res_income_8h[bi[m], 0] += v1[m]

        m = kinds == Q_STONE
        if m.any():
            self.res_income_8h[bi[m], 1] += v1[m]

        m = kinds == Q_IRON
        if m.any():
            self.res_income_8h[bi[m], 2] += v1[m]

        m = kinds == Q_OIL
        if m.any():
            self.res_income_8h[bi[m], 3] += v1[m]

        m = kinds == Q_GOLD_MINE
        if m.any():
            self.gold_mine_income_8h[bi[m]] += v1[m]

        m = kinds == Q_POWER
        if m.any():
            self.energy_free[bi[m]] += v1[m]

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
                self.warehouse_count[wb] += 1.0
                self.storage_cap[wb] += WAREHOUSE_STORAGE_ADD
                self.gold_cap[wb] += WAREHOUSE_STORAGE_ADD * GOLD_PER_STORAGE
            if is_mk.any():
                mk_b = b[is_mk]
                first_mk = ~self.market_built[mk_b]
                if first_mk.any():
                    fmb = mk_b[first_mk]
                    # Exact vanilla Market completion: retroactively frees food saved on already-built housing!
                    existing_h_food = (
                        self.reg_tents[fmb].sum(dim=1) * TENT_FOOD_NEED
                        + self.reg_cottages[fmb].sum(dim=1) * COTTAGE_FOOD_NEED
                        + self.reg_stonehouses[fmb].sum(dim=1) * STONEHOUSE_FOOD_NEED
                    )
                    self.food_free[fmb] += existing_h_food * (1.0 - MARKET_EFF_FOOD_MUL)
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
            self.unit_tech[bi[m]] = (self.unit_tech[bi[m]] + 1).clamp(max=2)
            self.tech_researching[bi[m]] = False

        m = kinds == Q_COOP_TECH
        if m.any():
            self.coop_tech[bi[m]] = (self.coop_tech[bi[m]] + 1).clamp(max=4)
            self.tech_researching[bi[m]] = False

        m = kinds == Q_BARRACKS
        if m.any():
            b = bi[m]
            is_eng = v1[m] >= 1.5
            self.eng_center_count[b] += torch.where(is_eng, 1.0, 0.0)
            self.barracks_count[b] += torch.where(is_eng, 0.0, 1.0)

        m = kinds == Q_FORTIFY_CHK
        if m.any():
            b, c = bi[m], tgts[m]
            new_tier = (self.chk_wall_tier[b, c] + 1.0).clamp(max=3.0)
            self.chk_wall_tier[b, c] = new_tier
            # Exact Vanilla 2-cell Focal Breach Wall HP (`WallWood=400`, `WallStone=1000`, `Armor=0.0`):
            # Tier 1 WoodWall (`2x400=800`), Tier 2 Single Stone (`2x1000=2000`), Tier 3 Double Stone (`4x1000=4000`)
            focal_hp = torch.where(
                new_tier >= 2.8,
                WALL_STONE_HP * 4.0,
                torch.where(new_tier >= 1.8, WALL_STONE_HP * 2.0, WALL_WOOD_HP * 2.0),
            )
            self.chk_wall_max_hp[b, c] = focal_hp
            self.chk_wall_hp[b, c] = focal_hp
            self.chk_aoe_dps[b, c] += v1[m]
            self.chk_single_dps[b, c] += v2[m]

        m = kinds == Q_VISION_TOWER
        if m.any():
            b, r = bi[m], tgts[m]
            nbs = self.reg_adj[b, r]
            self.reg_explored[b] = torch.where(nbs, torch.ones_like(self.reg_explored[b]), self.reg_explored[b])

        m = kinds == Q_TESLA
        if m.any():
            b, r = bi[m], tgts[m]
            self.reg_power_cov[b, r] = (self.reg_power_cov[b, r] + 0.45).clamp(max=1.0)

    def reset(self, env_mask: Optional[torch.Tensor] = None) -> EnvStepBatch:
        if env_mask is None:
            idx = torch.arange(self.B, device=self.device)
        else:
            idx = torch.nonzero(env_mask, as_tuple=False).squeeze(-1)
            if idx.numel() == 0:
                return self.observe()

        n = idx.numel()
        m_idx = torch.randint(0, self.corpus_size, (n,), generator=self.gen, device=self.device)
        self.map_idx[idx] = m_idx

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
        self.train_queued[idx] = 0.0
        self.train_prog_h[idx] = 0.0

        self.facility_tier[idx] = 0
        self.facility_pending[idx] = False
        self.foundry_tech_done[idx] = False
        self.oil_tech_done[idx] = False
        self.lookout_tech_done[idx] = False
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
        self.squad_loc_reg[idx] = h_reg
        self.squad_transit_h[idx] = 0.0
        self.active_clear_reg[idx] = -1
        self.garrisoned_chk[idx] = -1
        self.last_garrison_h[idx] = -100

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

        # Real 2D Tesla Power Coverage: CC only powers inner ~45% of `home_reg` (14-cell radius); outer Stone/Chokepoints
        # and adjacent regions require explicit `ACT_EXPAND_TESLA` (`EnergyWoodTower`: 300G, 20W, 6h)!
        pcov = torch.zeros((n, MAX_REGIONS), dtype=torch.float32, device=self.device)
        pcov[batch_arange, h_reg] = 0.45 if self.strictness > 0.05 else 1.0
        self.reg_power_cov[idx] = pcov
        self.home_stone_needs_tesla[idx] = torch.rand((n,), generator=self.gen, device=self.device) < 0.55

        ctrl = torch.zeros((n, MAX_REGIONS), dtype=torch.bool, device=self.device)
        ctrl[batch_arange, h_reg] = True
        ally_own = torch.zeros((n, MAX_REGIONS), dtype=torch.bool, device=self.device)
        ally_own[batch_arange, a_reg] = has_sep_ally
        self.reg_controlled[idx] = ctrl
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

        first_wave = (288.0 * f_dur).long().clamp(160, 480)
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

        return self.observe()

    def _compute_masks(self) -> Tuple[torch.Tensor, torch.Tensor]:
        B = self.B
        dev = self.device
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
        scout_cand = self.reg_valid & (self.reg_explored < 0.99) & ((self.reg_explored > 0.0) | has_explored_nb)
        act_mask[:, ACT_SCOUT_FRONTIER] = (self.army[:, 0] >= 1.0) & scout_cand.any(dim=1)
        tgt_mask[:, ACT_SCOUT_FRONTIER, :MAX_REGIONS] = scout_cand

        border_fog = torch.bmm(self.reg_adj.float(), (self.reg_explored < 0.85).float().unsqueeze(-1)).squeeze(-1) > 0
        vis_cand = self.reg_controlled & border_fog
        vis_g_req = LOOKOUT_SPEC[0] + torch.where(self.lookout_tech_done, 0.0, TECH_LOOKOUT_TOWER_GOLD)
        act_mask[:, ACT_BUILD_VISION_TOWER] = (
            q_has_slot & (self.facility_tier >= 1) & (gold >= vis_g_req) & (wood >= LOOKOUT_SPEC[1]) & (self.workers_free >= LOOKOUT_SPEC[5]) & vis_cand.any(dim=1)
        )
        tgt_mask[:, ACT_BUILD_VISION_TOWER, :MAX_REGIONS] = vis_cand

        z_sum = self.reg_zombies.sum(dim=-1) + self.reg_mutants + self.reg_giants
        safe_ctrl = self.reg_controlled & (z_sum < 0.5) & (self.reg_explored >= 0.75)
        # Ring-1 Tesla Foothold: natural wood/stone/iron veins on the immediate inner edge of adjacent regions
        # (`d_self <= 52`, lightly guarded `z_sum < 45`, no Bosses) can be tapped via Tesla, while outer Iron/Stone/Gold,
        # Oil Platforms, housing districts & outer chokepoints require real regional clearing (`safe_ctrl`)!
        ring1_foothold = (
            self.reg_valid
            & (self.reg_dist_self <= 52.0)
            & (self.reg_explored >= 0.65)
            & ((self.reg_mutants + self.reg_giants) < 0.2)
            & (z_sum < 45.0)
            & (~self.reg_human_voronoi)
            & (~self.reg_ally_owned)
        )
        # Strict Voronoi Non-Encroachment: AI never builds civil/economic structures in Human territory
        ai_build_ctrl = safe_ctrl & (~self.reg_human_voronoi) & (~self.reg_ally_owned)
        ai_gather_ctrl = ai_build_ctrl | ring1_foothold

        # Effective land, food & mineral capacities gated by REAL 2D Tesla Power Coverage (`reg_power_cov`)!
        use_tesla = self.strictness > 0.05
        cov_eff = self.reg_power_cov if use_tesla else torch.ones_like(self.reg_power_cov)
        reg_ar = torch.arange(MAX_REGIONS, device=dev).unsqueeze(0)
        is_home_mask = reg_ar == self.home_reg.unsqueeze(1)
        powered_for_build = cov_eff >= 0.35

        eff_house_cap = ((self.reg_static[:, :, 1] - self.reg_ally_house_grab) * cov_eff).clamp(min=0.0)
        eff_open_houses = (eff_house_cap - self.reg_houses).clamp(min=0.0)

        # Real Vanilla Pre-Farm Food Cap: HunterCottage/FishermanCottage have exclusion radius (~2..4 huts in inner core)
        # until `WoodWorkshop -> TechFarms` (`econ_tech >= 1`) unlocks full Farm grassland capacity!
        pre_farm_cap = torch.ceil((self.reg_static[:, :, 3].clamp(min=2.0, max=5.0)) * cov_eff).clamp(min=0.0) * powered_for_build.float()
        farm_cap = ((self.reg_static[:, :, 3] + 2.0 - 0.30 * self.reg_ally_house_grab) * cov_eff).clamp(min=0.0)
        eff_food_cap = torch.where((self.econ_tech >= 1).unsqueeze(1), farm_cap, pre_farm_cap)

        eff_wood_cap = ((self.reg_static[:, :, 2] / 8.0) * cov_eff).clamp(min=0.0)
        # On ~55% of maps (like real `Seed 20261216`), nearest Stone deposit sits just outside 14-cell CC radius -> needs 1 Tesla!
        stone_cov_req = torch.where(
            is_home_mask & self.home_stone_needs_tesla.unsqueeze(1),
            torch.full_like(cov_eff, 0.70),
            torch.full_like(cov_eff, 0.35),
        )
        stone_powered = cov_eff >= stone_cov_req
        eff_stone_cap = (self.reg_static[:, :, 4] - self.reg_ally_mine_grab[:, :, 0]).clamp(min=0.0) * stone_powered.float()
        eff_iron_cap = (self.reg_static[:, :, 5] - self.reg_ally_mine_grab[:, :, 1]).clamp(min=0.0) * powered_for_build.float()
        eff_gold_cap = self.reg_static[:, :, 6].clamp(min=0.0) * stone_powered.float()
        eff_oil_cap = (self.reg_static[:, :, 7] - self.reg_ally_mine_grab[:, :, 2]).clamp(min=0.0) * powered_for_build.float()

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

        # Exact Vanilla Food: Hunter/Fisherman (80G, 0W, 0wkr, 1E) vs Farm (300G, 30W, 0wkr, 4E)
        food_cand = ai_gather_ctrl & powered_for_build & ((eff_food_cap - self.reg_food_built) >= 1.0)
        f_gold = torch.where(self.econ_tech >= 1, FARM_COST[0], HUNTER_COST[0])
        f_wood = torch.where(self.econ_tech >= 1, FARM_COST[1], HUNTER_COST[1])
        f_eng = torch.where(self.econ_tech >= 1, 4.0, 1.0) * self.energy_mul
        act_mask[:, ACT_BUILD_FOOD] = q_has_slot & (gold >= f_gold) & (wood >= f_wood) & (self.energy_free >= f_eng) & food_cand.any(dim=1)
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

        # Oil Platforms strictly require Foundry (`facility_tier >= 3`), cleared territory & `TechOilPlatform` (1200G on 1st)!
        oil_g_req = OIL_PLATFORM_COST[0] + torch.where(self.oil_tech_done, 0.0, TECH_OIL_PLATFORM_GOLD)
        oil_cand = ai_build_ctrl & (self.facility_tier.unsqueeze(1) >= 3) & ((eff_oil_cap - self.reg_oil_built) >= 1.0)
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
        not_res = q_has_slot & (~self.tech_researching)
        econ_req_fac = torch.where(self.econ_tech >= 2, 2, 1)
        econ_cost = self.econ_tech_cost_lut[self.econ_tech.clamp(max=len(ECON_TECH_COSTS) - 1)]
        act_mask[:, ACT_RESEARCH_ECON_TECH] = not_res & (self.facility_tier >= econ_req_fac) & (self.econ_tech < 4) & (gold >= econ_cost)
        tgt_mask[:, ACT_RESEARCH_ECON_TECH] = canon_tgt

        def_req_fac = torch.where(self.def_tech >= 2, 3, torch.where(self.def_tech >= 1, 2, 1))
        def_cost = self.def_tech_cost_lut[self.def_tech.clamp(max=len(DEF_TECH_COSTS) - 1)]
        act_mask[:, ACT_RESEARCH_DEFENSE_TECH] = not_res & (self.facility_tier >= def_req_fac) & (self.def_tech < 3) & (gold >= def_cost)
        tgt_mask[:, ACT_RESEARCH_DEFENSE_TECH] = canon_tgt

        unit_req_fac = torch.where(self.unit_tech >= 1, 3, 1)
        unit_cost = self.unit_tech_cost_lut[self.unit_tech.clamp(max=len(UNIT_TECH_COSTS) - 1)]
        act_mask[:, ACT_RESEARCH_UNIT_TECH] = not_res & (self.facility_tier >= unit_req_fac) & (self.unit_tech < 2) & (gold >= unit_cost)
        tgt_mask[:, ACT_RESEARCH_UNIT_TECH] = canon_tgt

        act_mask[:, ACT_RESEARCH_COOP_TECH] = not_res & (self.facility_tier >= 2) & (self.coop_tech < 4) & (gold >= 800.0 + self.coop_tech.float() * 400.0)
        tgt_mask[:, ACT_RESEARCH_COOP_TECH] = canon_tgt

        # Exact Vanilla Military Production: SoldiersCenter (max 4) + AdvancedUnitCenter (max 2, matching live driver)
        can_eng_c = (
            (self.facility_tier >= 3) & (self.unit_tech >= 2) & (self.eng_center_count < 2.0)
            & (gold >= ENG_CENTER_SPEC[0]) & (stone >= ENG_CENTER_SPEC[2]) & (iron >= ENG_CENTER_SPEC[3]) & (oil >= ENG_CENTER_SPEC[4])
            & (self.workers_free >= ENG_CENTER_SPEC[5]) & (self.energy_free >= ENG_CENTER_SPEC[6] * self.energy_mul)
        )
        can_rax_c = (
            (self.barracks_count < 4.0)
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
            has_eng & (self.facility_tier >= 3) & (self.unit_tech >= 2)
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
        # Exact Vanilla Fortify mask: cheap Tier-1 WoodWall (`aff_early`) stays legal on ANY unwalled choke even
        # after unlocking Ballista/Shock/Exec (if turret is affordable -> builds wall+turret; else emergency WoodWall!).
        aff_early = (gold >= WALL_WOOD_LINE_COST[0]) & (wood >= WALL_WOOD_LINE_COST[1])
        aff_bal = (self.def_tech >= 1) & (gold >= BALLISTA_SPEC[0]) & (wood >= BALLISTA_SPEC[1]) & (self.workers_free >= BALLISTA_SPEC[5]) & (self.energy_free >= BALLISTA_SPEC[6] * self.energy_mul)
        aff_shk = (self.def_tech >= 2) & (gold >= SHOCK_SPEC[0]) & (wood >= SHOCK_SPEC[1]) & (stone >= SHOCK_SPEC[2]) & (self.workers_free >= SHOCK_SPEC[5]) & (self.energy_free >= SHOCK_SPEC[6] * self.energy_mul)
        aff_exe = (self.def_tech >= 3) & (gold >= EXECUTOR_SPEC[0]) & (iron >= EXECUTOR_SPEC[3]) & (oil >= EXECUTOR_SPEC[4]) & (self.workers_free >= EXECUTOR_SPEC[5]) & (self.energy_free >= EXECUTOR_SPEC[6] * self.energy_mul)
        aff_turret = aff_bal | aff_shk | aff_exe
        chk_aff = torch.where(self.chk_wall_tier < 0.5, (aff_early | aff_turret).unsqueeze(1), aff_turret.unsqueeze(1))
        # Exact vanilla tech cap: def_tech=0 (wood wall only -> tier 1.0), def_tech=1 (Ballista -> tier 2.0), def_tech>=2 (Stone/Shock/Exec -> tier 3.0)
        max_wall_tier = torch.where(self.def_tech == 0, 1.0, torch.where(self.def_tech == 1, 2.0, 3.0)).unsqueeze(1)
        fort_cand = self.chk_valid & touches_ctrl & both_explored & true_anchored & (inner_cov >= fort_cov_req) & (self.chk_wall_tier < max_wall_tier) & chk_aff
        act_mask[:, ACT_FORTIFY_CHOKEPOINT] = q_has_slot & fort_cand.any(dim=1)
        tgt_mask[:, ACT_FORTIFY_CHOKEPOINT, MAX_REGIONS:] = fort_cand

        not_cur_gar = torch.arange(MAX_CHOKEPOINTS, device=dev).unsqueeze(0) != self.garrisoned_chk.unsqueeze(1)
        gar_cand = self.chk_valid & touches_ctrl & (u_exp >= 0.30) & not_cur_gar
        total_army = self.army.sum(dim=1)
        # Wave-aligned & peacetime anti-ping-pong garrison rule (1:1 parity with live `run_live_ai_match.py`):
        # - Inside 48h wave warning or 12h post-wave defense: unlock ONLY if NOT already garrisoned on a wave-aligned
        #   frontier choke (`wave_align >= 0.72`), eliminating pointless 8h ping-pong off the incoming wave!
        # - Outside wave windows: unlock ONLY when idle (`active_clear_reg < 0`) AND not already on a valid frontier choke.
        hrs_w_now = (self.next_wave_hour - self.hour).clamp(min=0)
        since_w_now = self.hour - self.last_wave_hour
        active_w_now = (
            (self.spatial_sim.active_wave_remaining_btk > 0.5)
            if self.spatial_sim is not None
            else torch.zeros(B, dtype=torch.bool, device=dev)
        )
        wave_gar_win = (hrs_w_now <= 48) | active_w_now | ((self.last_wave_hour >= 0) & (since_w_now <= 12))
        eff_wave_ang_m = torch.where(active_w_now, self.active_wave_angle, self.wave_angle)
        has_gar = self.garrisoned_chk >= 0
        cur_gar_idx = self.garrisoned_chk.clamp(0, MAX_CHOKEPOINTS - 1).unsqueeze(1)
        cur_gar_valid_fr = has_gar & torch.gather(self.chk_valid & is_frontier, 1, cur_gar_idx).squeeze(1)
        home_xy_m = self.reg_cent[b_idx, self.home_reg].unsqueeze(1)
        chk_xy_m = self.chk_static[:, :, 1:3] - home_xy_m
        chk_ang_m = torch.atan2(chk_xy_m[:, :, 1], chk_xy_m[:, :, 0])
        wave_align_m = 0.5 + 0.5 * torch.cos(chk_ang_m - eff_wave_ang_m.unsqueeze(1))
        cur_gar_align = torch.gather(wave_align_m, 1, cur_gar_idx).squeeze(1)
        cur_gar_wave_ok = cur_gar_valid_fr & (cur_gar_align >= 0.72)
        gar_needed = (wave_gar_win & (~cur_gar_wave_ok)) | ((~wave_gar_win) & (self.active_clear_reg < 0) & (~cur_gar_valid_fr))
        gar_cd_ok = (self.hour - self.last_garrison_h) >= 8
        gar_ready = (total_army >= 6.0) | (hrs_w_now <= 24)
        act_mask[:, ACT_GARRISON_CHOKEPOINT] = gar_needed & gar_cd_ok & gar_ready & gar_cand.any(dim=1)
        tgt_mask[:, ACT_GARRISON_CHOKEPOINT, MAX_REGIONS:] = gar_cand

        # Explicit 2D Tesla Tower Grid Expansion (`ACT_EXPAND_TESLA = 26`, `300G + 20W + 1 wkr + 6h`)!
        # Account for in-flight Tesla Towers in build queue so we never over-queue duplicate Teslas on an already-covered region.
        q_is_tesla = (self.q_rem_h > 0) & (self.q_kind == Q_TESLA)
        pending_tesla_cnt = torch.zeros((B, MAX_REGIONS), dtype=torch.float32, device=dev)
        if q_is_tesla.any():
            pending_tesla_cnt.scatter_add_(1, self.q_tgt.clamp(0, MAX_REGIONS - 1), q_is_tesla.float())
        eff_tesla_cov = (cov_eff + pending_tesla_cnt * 0.45).clamp(max=1.0)
        has_powered_nb = torch.bmm(self.reg_adj.float(), (eff_tesla_cov >= 0.40).float().unsqueeze(-1)).squeeze(-1) > 0
        tesla_cand = (
            ai_gather_ctrl
            & (eff_tesla_cov < 0.95)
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

        not_cur_clr = torch.arange(MAX_REGIONS, device=dev).unsqueeze(0) != self.active_clear_reg.unsqueeze(1)
        adj_to_ctrl = torch.bmm(self.reg_adj.float(), self.reg_controlled.float().unsqueeze(-1)).squeeze(-1) > 0
        clear_cand = self.reg_valid & (~self.reg_controlled) & (~self.reg_ally_owned) & (self.reg_explored >= 0.30) & adj_to_ctrl & not_cur_clr
        no_active_wave = (
            (self.spatial_sim.active_wave_remaining_btk <= 5.0)
            if self.spatial_sim is not None
            else torch.ones(B, dtype=torch.bool, device=dev)
        )
        wave_far_enough = (self.next_wave_hour - self.hour) > 24
        # Exact 1:1 parity with live `run_live_ai_match.py`: require >= 6 total army, finish current region clear
        # (prevents stochastic ping-ponging across half-cleared regions), and never abandon walls during a wave!
        act_mask[:, ACT_CLEAR_REGION] = (
            (total_army >= 6.0)
            & (self.active_clear_reg < 0)
            & (self.squad_transit_h <= 0.1)
            & no_active_wave
            & wave_far_enough
            & clear_cand.any(dim=1)
        )
        tgt_mask[:, ACT_CLEAR_REGION, :MAX_REGIONS] = clear_cand

        # Exact 1:1 parity with live `run_live_ai_match.py`: retreat-for-silence only unlocks while clearing AND noise >= 95
        clr_idx = self.active_clear_reg.clamp(0, MAX_REGIONS - 1).unsqueeze(1)
        clr_noise = torch.gather(self.reg_noise, 1, clr_idx).squeeze(1)
        noisy_reg = self.reg_valid & (self.reg_noise >= 95.0)
        act_mask[:, ACT_RETREAT_SILENCE] = (self.active_clear_reg >= 0) & ((clr_noise >= 95.0) | noisy_reg.any(dim=1))
        tgt_mask[:, ACT_RETREAT_SILENCE, :MAX_REGIONS] = torch.where(
            noisy_reg.any(dim=1, keepdim=True), noisy_reg, canon_tgt[:, :MAX_REGIONS]
        )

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
        # Honest 48h wave-direction warning window + active spatial wave combat tracking
        wave_warn = ((hrs_to_wave <= 48.0) | active_w_obs).float()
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
        g[:, 28] = self.unit_tech.float() / 2.0
        g[:, 29] = self.coop_tech.float() / 4.0
        g[:, 30] = (self.barracks_count + self.eng_center_count) / 5.0
        g[:, 31:35] = torch.log1p(self.army) / 5.0
        g[:, 35] = self.mayor_pending.float()
        g[:, 36] = self.cc_hp
        g[:, 37] = torch.where(self.has_ally_cc, self.ally_cc_hp, torch.zeros_like(self.ally_cc_hp))
        g[:, 38] = (torch.log1p(self.ally_threat_btk) / 6.8).clamp(0.0, 1.5)
        g[:, 39] = ((self.ally_ping_choke >= 0) | self.ally_exiled).float()
        g[:, 40] = self.wonder_progress
        g[:, 41] = self.telescope_done.float()
        g[:, 42] = self.squad_transit_h / 10.0  # March transit hours remaining!
        g[:, 43] = self.reg_controlled.float().sum(dim=1) / 20.0
        g[:, 44] = self.reg_explored.mean(dim=1)
        g[:, 45] = (self.q_rem_h > 0).float().sum(dim=1) / float(BUILD_QUEUE_SLOTS)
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

        R[:, :, 0] = self.reg_controlled.float()
        R[:, :, 1] = (self.reg_ally_owned | self.reg_human_voronoi).float()
        R[:, :, 2] = (self.squad_loc_reg.unsqueeze(1) == torch.arange(MAX_REGIONS, device=dev).unsqueeze(0)).float()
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

        return EnvStepBatch(
            global_feat=g,
            region_feat=R,
            choke_feat=C,
            choke_edges=self.chk_edges,
            region_valid=self.reg_valid,
            choke_valid=self.chk_valid,
            action_mask=act_mask,
            target_mask=tgt_mask,
        )

    def _army_speed_cells_per_hour(self, sub: torch.Tensor) -> torch.Tensor:
        """Exact vanilla formation march speed (cells per 2.5s game hour), accounting for slowest substantial group,
        Level-II Sniper Speed Mayor (`+50%` additive), and CoopTech GridMobility (`+15%` / `+30%` Academy additive).
        """
        counts = self.army[sub].clamp(min=0.0)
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
        # constitute >= 30% of the army (small mixed Sniper detachments don't freeze an agile Ranger/Soldier vanguard!)
        harm_v = 1.0 / ((shares / v_all.clamp(min=1.0)).sum(dim=1).clamp(min=0.05))
        has_slow_core = (shares[:, 2] >= 0.30) | (shares[:, 3] >= 0.30)
        slow_cap = torch.minimum(
            torch.where(shares[:, 2] >= 0.30, v_sn * 1.15, torch.full_like(v_sn, 99.0)),
            torch.where(shares[:, 3] >= 0.30, v_hv * 1.12, torch.full_like(v_hv, 99.0)),
        )
        return torch.where(has_slow_core, torch.minimum(harm_v, slow_cap), harm_v).clamp(min=2.8)

    def _army_run_speed_per_sec(self, sub: torch.Tensor) -> torch.Tensor:
        """Converts formation speed (`cells/h`) back to raw vanilla `ZXRules` `RunSpeed` (`cells/s`) for kiting/pursuit."""
        return self._army_speed_cells_per_hour(sub) / 2.20

    def step(self, action_id: torch.Tensor, target_id: torch.Tensor) -> Tuple[EnvStepBatch, torch.Tensor, torch.Tensor, Dict[str, float]]:
        B = self.B
        dev = self.device
        event_bonus = torch.zeros(B, dtype=torch.float32, device=dev)
        b_idx = torch.arange(B, device=dev)

        reg_tgt = target_id.clamp(0, MAX_REGIONS - 1)
        chk_tgt = (target_id - MAX_REGIONS).clamp(0, MAX_CHOKEPOINTS - 1)
        is_a = lambda a: (action_id == a) & (~self.done)

        # --- 0. Coupled Co-op Teammate Action (30% Self-Play + 70% FCP Personas + Encroachment) ---
        if self.coop_interference:
            self._step_coupled_teammate()

        # --- 1. Dispatch Macro-Actions into Exact Vanilla Queues / Resource Reservations ---
        m = is_a(ACT_SCOUT_FRONTIER)
        if m.any():
            cur_e = self.reg_explored[b_idx[m], reg_tgt[m]]
            self.reg_explored[b_idx[m], reg_tgt[m]] = (cur_e + 0.50).clamp(max=1.0)
            self.reg_staleness[b_idx[m], reg_tgt[m]] = 0.0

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
            cnt = torch.minimum(rem_slots, torch.minimum(cap_g, torch.minimum(cap_w, torch.minimum(cap_s, torch.minimum(cap_f, cap_e))))).clamp(1.0, 6.0)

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
            is_farm = self.econ_tech[m] >= 1
            self.stock[m, 0] -= torch.where(is_farm, FARM_COST[0], HUNTER_COST[0])
            self.stock[m, 1] -= torch.where(is_farm, FARM_COST[1], HUNTER_COST[1])
            self.energy_free[m] -= torch.where(is_farm, 4.0, 1.0) * self.energy_mul[m]
            self.reg_food_built[b_idx[m], reg_tgt[m]] += 1.0
            self._enqueue_build(
                m,
                torch.where(is_farm, FARM_BUILD_HOURS, HUNTER_BUILD_HOURS),
                Q_FOOD,
                reg_tgt,
                val1=torch.where(is_farm, 54.0, 14.0),
                upkeep_g=torch.where(is_farm, FARM_GOLD_UPKEEP, HUNTER_GOLD_UPKEEP),
            )

        m = is_a(ACT_BUILD_WOOD)
        if m.any():
            self.stock[m, 0] -= SAWMILL_COST[0]
            self.workers_free[m] -= 4.0
            self.energy_free[m] -= 4.0 * self.energy_mul[m]
            self.reg_wood_built[b_idx[m], reg_tgt[m]] += 1.0
            self._enqueue_build(m, SAWMILL_BUILD_HOURS, Q_WOOD, reg_tgt, val1=11.0, upkeep_g=SAWMILL_GOLD_UPKEEP)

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
            self._enqueue_build(m, TECH_RESEARCH_HOURS, Q_DEF_TECH, self.home_reg)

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
            # Realistic vanilla Stage-1 Mayor (no guaranteed +25E/+25W bailout that hides E=0&W=0 soft-lock!)
            self.food_free[m] += torch.where(st >= 4, 80.0, torch.where(st >= 3, 45.0, torch.where(st >= 2, 30.0, 10.0)))
            self.energy_free[m] += torch.where(st >= 4, 80.0, torch.where(st >= 3, 90.0, torch.where(st >= 2, 25.0, 0.0)))
            self.stock[m, 0] += torch.where(st >= 4, 1000.0, torch.where(st <= 1, 100.0, 0.0))
            self.stock[m, 2] += torch.where(st == 3, 35.0, 0.0)
            self.stock[m, 3] += torch.where(st == 2, 20.0, 0.0)

        m = is_a(ACT_SELECT_MAYOR_RIGHT)
        if m.any():
            st = self.mayor_stage[m]
            self.mayor_pending[m] = False
            # Realistic vanilla Stage-1 Mayor (no guaranteed +25 Stone skipping Stone Quarry on Day 1!)
            self.army[m, 0] += torch.where(st <= 1, 1.0, 0.0)
            self.army[m, 2] += torch.where(st == 2, 3.0, 0.0)
            self.army[m, 3] += torch.where(st >= 4, 3.0, torch.where(st == 3, 2.0, 0.0))
            self.sniper_speed_bonus[m] = torch.where(st == 2, torch.full_like(self.sniper_speed_bonus[m], 0.50), self.sniper_speed_bonus[m])
            self.tower_aoe_bonus[m] = torch.where(st >= 4, torch.full_like(self.tower_aoe_bonus[m], 1.25), self.tower_aoe_bonus[m])
            self.stock[m, 0] += torch.where(st <= 1, 100.0, 0.0)
            self.stock[m, 4] += torch.where(st >= 3, 20.0, 0.0)

        m = is_a(ACT_BUILD_MILITARY_PROD)
        if m.any():
            em = self.energy_mul[m]
            is_eng = (
                (self.facility_tier[m] >= 3) & (self.unit_tech[m] >= 2) & (self.eng_center_count[m] < 2.0)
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
                if u_slot == 3:
                    prod_cnt = self.eng_center_count[m]
                    q_room = (prod_cnt * 5.0 - self.train_queued[m, 3]).clamp(min=1.0)
                else:
                    prod_cnt = self.barracks_count[m]
                    q_room = (prod_cnt * 5.0 - self.train_queued[m, :3].sum(dim=1)).clamp(min=1.0)
                rax_cap = prod_cnt.clamp(1.0, 5.0)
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

            can_exec = (
                (dt >= 3) & (self.stock[m, 0] >= EXECUTOR_SPEC[0]) & (self.stock[m, 3] >= EXECUTOR_SPEC[3])
                & (self.stock[m, 4] >= EXECUTOR_SPEC[4]) & (self.workers_free[m] >= EXECUTOR_SPEC[5])
                & (self.energy_free[m] >= EXECUTOR_SPEC[6] * em)
            )
            can_shock = (
                (~can_exec) & (dt >= 2) & (self.stock[m, 0] >= SHOCK_SPEC[0]) & (self.stock[m, 1] >= SHOCK_SPEC[1])
                & (self.stock[m, 2] >= SHOCK_SPEC[2]) & (self.workers_free[m] >= SHOCK_SPEC[5])
                & (self.energy_free[m] >= SHOCK_SPEC[6] * em)
            )
            can_bal = (
                (~can_exec) & (~can_shock) & (dt >= 1)
                & (self.stock[m, 0] >= BALLISTA_SPEC[0]) & (self.stock[m, 1] >= BALLISTA_SPEC[1])
                & (self.workers_free[m] >= BALLISTA_SPEC[5]) & (self.energy_free[m] >= BALLISTA_SPEC[6] * em)
            )
            is_early_w = (self.chk_wall_tier[bi, ci] < 0.5) & (~(can_exec | can_shock | can_bal))
            # Wider gaps cost more wood/stone (`3W/wall + 10W gate`) AND dilute single-tower radius coverage (`~8.5` cells)!
            wall_mat = torch.where(is_early_w, torch.full_like(w_span, WALL_WOOD_LINE_COST[1]), (w_span * 1.80).clamp(16.0, 30.0))
            g_cost = torch.where(is_early_w, WALL_WOOD_LINE_COST[0], torch.where(can_exec, EXECUTOR_SPEC[0], torch.where(can_shock, SHOCK_SPEC[0], BALLISTA_SPEC[0])))
            w_cost = torch.where(is_early_w, WALL_WOOD_LINE_COST[1], torch.where(can_exec, EXECUTOR_SPEC[1], torch.where(can_shock, SHOCK_SPEC[1], BALLISTA_SPEC[1])))
            s_cost = torch.where(is_early_w, 0.0, torch.where(can_exec, EXECUTOR_SPEC[2], torch.where(can_shock, SHOCK_SPEC[2], BALLISTA_SPEC[2])))
            i_cost = torch.where(can_exec, EXECUTOR_SPEC[3], 0.0)
            o_cost = torch.where(can_exec, EXECUTOR_SPEC[4], 0.0)
            wk_cost = torch.where(is_early_w, 0.0, torch.where(can_exec, EXECUTOR_SPEC[5], torch.where(can_shock, SHOCK_SPEC[5], BALLISTA_SPEC[5])))
            e_cost = torch.where(is_early_w, 0.0, torch.where(can_exec, EXECUTOR_SPEC[6], torch.where(can_shock, SHOCK_SPEC[6], BALLISTA_SPEC[6]))) * em
            up_g = torch.where(is_early_w, 0.0, torch.where(can_exec, EXECUTOR_SPEC[7], torch.where(can_shock, SHOCK_SPEC[7], BALLISTA_SPEC[7])))
            bh_f = torch.where(is_early_w, WALL_WOOD_BUILD_HOURS, BALLISTA_SPEC[8])
            self.stock[m, 0] -= g_cost
            self.stock[m, 1] = (self.stock[m, 1] - w_cost).clamp(min=0.0)
            self.stock[m, 2] = (self.stock[m, 2] - s_cost).clamp(min=0.0)
            self.stock[m, 3] = (self.stock[m, 3] - i_cost).clamp(min=0.0)
            self.stock[m, 4] = (self.stock[m, 4] - o_cost).clamp(min=0.0)
            self.workers_free[m] -= wk_cost
            self.energy_free[m] -= e_cost
            add_aoe = torch.where(is_early_w, 0.2, torch.where(can_exec, 20.0, torch.where(can_shock, 24.0, torch.where(dt >= 1, 3.2, 0.8)))) * cov
            add_sng = torch.where(is_early_w, 0.5, torch.where(can_exec, 5.0, torch.where(can_shock, 0.6, torch.where(dt >= 1, 3.8, 1.5)))) * cov
            self._enqueue_build(m, bh_f, Q_FORTIFY_CHK, chk_tgt, val1=add_aoe, val2=add_sng, upkeep_g=up_g)

        m = is_a(ACT_GARRISON_CHOKEPOINT)
        if m.any():
            bi, ci = b_idx[m], chk_tgt[m]
            # Move mobile squad to inner region of this chokepoint & mount garrison towers (NO phantom turret cloning!)
            u_c = self.chk_edges[bi, ci, 0].clamp(0, MAX_REGIONS - 1)
            v_c = self.chk_edges[bi, ci, 1].clamp(0, MAX_REGIONS - 1)
            dest_r = torch.where(self.reg_controlled[bi, u_c], u_c, v_c)
            d_cells = torch.sqrt(self.reg_dist_sq[bi, self.squad_loc_reg[bi], dest_r])
            self.squad_transit_h[bi] = (d_cells / self._army_speed_cells_per_hour(bi)) * self.strictness
            self.squad_loc_reg[bi] = dest_r
            self.active_clear_reg[bi] = -1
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
            self.garrisoned_chk[bi] = -1
            changed = dest_r != self.squad_loc_reg[bi]
            if changed.any():
                cb = bi[changed]
                cd = dest_r[changed]
                dist_c = torch.sqrt(self.reg_dist_sq[cb, self.squad_loc_reg[cb], cd])
                self.squad_transit_h[cb] = (dist_c / self._army_speed_cells_per_hour(cb)) * self.strictness
                self.squad_loc_reg[cb] = cd
            self.active_clear_reg[bi] = dest_r

        m = is_a(ACT_RETREAT_SILENCE)
        if m.any():
            bi = b_idx[m]
            cur_r = self.squad_loc_reg[bi]
            was_fighting = (self.active_clear_reg[bi] >= 0) & (self.squad_transit_h[bi] <= 0.1) & (self.strictness > 0.05)
            if was_fighting.any():
                fb = bi[was_fighting]
                fr = cur_r[was_fighting]
                # Exact vanilla relative-speed pursuit physics (`vanilla_zxrules_full.json`):
                # `6.0` Mutants, `5.0` Harpies, `4.0` Giants outrun human infantry; `1.75` Runners barely trail `1.8` Snipers!
                v_sq_s = self._army_run_speed_per_sec(fb)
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
                    pb = fb[speed_deficit > 0.05]
                    pr = fr[speed_deficit > 0.05]
                    s_def = speed_deficit[speed_deficit > 0.05]
                    fast_threat = (
                        self.reg_mutants[pb, pr] * 18.0
                        + self.reg_giants[pb, pr] * 14.0
                        + self.reg_zombies[pb, pr, 5].clamp(max=12.0) * 3.5
                        + (self.reg_zombies[pb, pr, 1] + self.reg_zombies[pb, pr, 2]).clamp(max=16.0) * 0.6
                    )
                    pursuit_dmg = (s_def * fast_threat * 9.5).clamp(0.0, 480.0)
                    self._apply_squad_damage(pb, pursuit_dmg, torch.zeros_like(pursuit_dmg))

            dist_c = torch.sqrt(self.reg_dist_sq[bi, cur_r, self.home_reg[bi]])
            self.squad_transit_h[bi] = (dist_c / self._army_speed_cells_per_hour(bi)) * 0.75 * self.strictness
            self.squad_loc_reg[bi] = self.home_reg[bi]
            self.active_clear_reg[m] = -1
            self.reg_noise[m] *= 0.45

        m = is_a(ACT_DISPATCH_SQUAD_TO_ALLY)
        if m.any():
            bi = b_idx[m]
            self.garrisoned_chk[bi] = -1
            dist_c = torch.sqrt(self.reg_dist_sq[bi, self.squad_loc_reg[bi], self.ally_reg[bi]])
            self.squad_transit_h[bi] = (dist_c / self._army_speed_cells_per_hour(bi)) * 0.80 * self.strictness
            self.active_clear_reg[bi] = -1

            # 8-hour rescue battle output calibrated to exact vanilla unit kill capacities
            ai_power = (
                self.army[bi, 0] * 5.6
                + self.army[bi, 1] * 13.5
                + self.army[bi, 2] * 13.5
                + self.army[bi, 3] * 88.0
            )
            threat = self.ally_threat_btk[bi].clamp(min=10.0)

            # 3-Tier Triage Physics:
            # - If `threat > ai_power * 1.35`, rushing in is a Tier-2 suicidal mistake -> heavy squad casualties!
            # - If `ai_power >= threat / 1.35` and `~ally_exiled` -> Tier-1 Flash Save!
            # - If `ai_power >= threat / 1.35` and `ally_exiled` -> Tier-3 Counter-Push & 14s CC Revival!
            suicidal = threat > (ai_power * 1.35)
            if suicidal.any():
                sb_idx = bi[suicidal]
                loss_frac = ((threat[suicidal] - ai_power[suicidal]) / (threat[suicidal] + 40.0)).clamp(0.32, 0.55)
                lost_u = self.army[sb_idx] * loss_frac.unsqueeze(-1)
                self.army[sb_idx] -= lost_u
                self.units_lost[sb_idx] += lost_u.sum(dim=1)
                self.ally_threat_btk[sb_idx] = (self.ally_threat_btk[sb_idx] - 0.30 * ai_power[suicidal]).clamp(min=40.0)
                self.squad_loc_reg[sb_idx] = self.home_reg[sb_idx]

            win_rescue = ~suicidal
            if win_rescue.any():
                wb_idx = bi[win_rescue]
                scratch = (threat[win_rescue] / (ai_power[win_rescue] * 4.5 + 30.0)).clamp(0.0, 0.08)
                lost_s = self.army[wb_idx] * scratch.unsqueeze(-1)
                self.army[wb_idx] -= lost_s
                self.units_lost[wb_idx] += lost_s.sum(dim=1)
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

        self.stock = self.stock.clamp(min=0.0)

        # --- 2. Hourly Simulation Loop (`dt_decision` hours) ---
        for _ in range(self.dt_decision):
            active = ~self.done
            if not active.any():
                break
            self.hour[active] += 1
            self.settle_accum_h[active] += 1.0
            self.reg_staleness[active] += 1.0
            self.squad_transit_h[active] = (self.squad_transit_h[active] - 1.0).clamp(min=0.0)

            # 2a. Advance 12-Slot Construction & Research Countdown Queue
            q_act = active.unsqueeze(1) & (self.q_rem_h > 0.0)
            if q_act.any():
                self.q_rem_h[q_act] -= 1.0
                just_fin = q_act & (self.q_rem_h <= 0.0)
                if just_fin.any():
                    fb, fs = torch.nonzero(just_fin, as_tuple=True)
                    self._complete_queue_items(
                        fb, self.q_kind[fb, fs], self.q_tgt[fb, fs], self.q_val1[fb, fs], self.q_val2[fb, fs],
                        self.q_upkeep_g[fb, fs], self.q_upkeep_w[fb, fs],
                    )
                    self.q_kind[fb, fs] = Q_NONE
                    self.q_rem_h[fb, fs] = 0.0
                    self.q_upkeep_g[fb, fs] = 0.0
                    self.q_upkeep_w[fb, fs] = 0.0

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
                res_add = self.res_income_8h[sb] * wh_mul.unsqueeze(1)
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

                # Oil deficit disables/deserts heavy units
                oil_def = new_res[:, 3] < 0.0
                if oil_def.any():
                    odb = sb[oil_def]
                    lost_h = self.army[odb, 3] * 0.10
                    self.army[odb, 3] -= lost_h
                    self.units_lost[odb] += lost_h

                self.stock[sb, 1:5] = torch.minimum(new_res.clamp(min=0.0), cap)
                net_g = self._net_gold_8h(sb) + mkt_gold
                new_g = self.stock[sb, 0] + net_g

                # Negative gold desertion penalty
                g_def = new_g < 0.0
                if g_def.any():
                    gdb = sb[g_def]
                    lost_u = self.army[gdb] * 0.06
                    self.army[gdb] -= lost_u
                    self.units_lost[gdb] += lost_u.sum(dim=1)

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
                    open_unwalled = fr & (self.chk_wall_tier[lb] < 0.5) & (self.chk_single_dps[lb] < 1.5) & (ext_z > 1.0)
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

            # 2e. Noise Decay & Exact Vanilla Active Region Clearing (`1h = 2.5s` step once `squad_transit_h <= 0`!)
            self.reg_noise[active] *= 0.62
            clearing = active & (self.active_clear_reg >= 0) & (self.squad_transit_h <= 0.01)
            if clearing.any():
                c_b = b_idx[clearing]
                c_r = self.active_clear_reg[clearing]
                arm_c = self.army[clearing]
                rz = self.reg_zombies[c_b, c_r]
                mut_c = self.reg_mutants[c_b, c_r]
                gnt_c = self.reg_giants[c_b, c_r]
                pre_btk = torch.matmul(rz, self.btk_weights) + mut_c * MUTANT_BTK_WEIGHT + gnt_c * GIANT_BTK_WEIGHT

                # Exact decompiled `ZXRules.dat` per-hour (`2.5s`) noise (`Activity / AttackCycleTime`):
                # - Ranger: Activity=1 @ 1.0s (1.0/s) -> 0.8 (silent bow!)
                # - Soldier: Activity=3 @ 0.50s (6.0/s) -> 5.0 (Soldiers are LOUD per second!)
                # - Sniper: Activity=10 @ 2.20s (4.55/s -> Vet 9.09/s) -> 4.5
                # - Thanatos Rocket: Activity=500 @ 3.00s (166.7/s!) -> 24.0 (massive localized burst)
                # With sub-linear saturation past 120 raw noise & target-activity gating.
                raw_w_noise = (
                    arm_c[:, 0] * 0.8
                    + arm_c[:, 1] * 5.0
                    + arm_c[:, 2] * 4.5
                    + arm_c[:, 3] * 24.0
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
                # Intra-region movement/push tempo (`0.84..1.12`): fast Rangers/Soldiers & speed-buffed Snipers
                # sweep scattered pockets faster than unbuffed 1.8-speed Snipers!
                v_sq_s = self._army_run_speed_per_sec(c_b)
                push_tempo = (0.78 + 0.22 * (v_sq_s / 3.0)).clamp(0.84, 1.12)

                # Exact per-hour (`2.5s`) unit kill capacities scaled by intra-region push tempo:
                # - Splash AOE (Thanatos/Titan 16.5 flood BTK/h) clears swarm flood without overkill;
                # - Single-target elite fire (`Sniper 2.35, Heavy 1.65, Soldier 1.55, Ranger 0.42`) hits T3/Bosses;
                # - Leftover single-target fire onto 40-HP walkers is strictly overkill-capped (`Sniper <= 2.15/h`)!
                aoe_flood_cap = ((arm_c[:, 3] * self.unit_flood_btk_h[3] + arm_c[:, 1] * 0.45) * push_tempo) / xi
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

                # Intra-Region Spatial Gradient (Exact Vanilla Ring Physics):
                # Near edge of a region has slow T1 Walkers (`rz[:, 0]`); deeper middle has T2 Runners (`rz[:, 1:3]`);
                # far outer edge has T3 Chubbies/Venoms/Harpies (`rz[:, 3:6]`) & Bosses!
                # Quiet Rangers only pull near-edge Walkers; loud gunfire (`reg_noise >= 90..150`) pulls deep T2/T3 early!
                reg_non_boss_btk = torch.matmul(rz, self.btk_weights).clamp(min=0.1)
                cur_noise = self.reg_noise[c_b, c_r]
                front_budget = 6.0 + 0.42 * cur_noise
                front_frac = (front_budget / reg_non_boss_btk).clamp(0.04, 1.0)

                t1_rem = rz[:, 0]
                t12_rem = rz[:, :3].sum(dim=1)
                # Smooth spatial & acoustic T3 pull curve (avoids binary cliff where 4 Snipers teleport all far-edge Harpies!)
                deep_penetration = (1.0 - (t12_rem / 75.0).clamp(0.0, 1.0))
                noise_t3_pull = ((cur_noise - 140.0) / 240.0).clamp(0.0, 1.0)
                t3_reach = torch.maximum(deep_penetration, noise_t3_pull)
                t3_gate = front_frac * t3_reach
                gnt_engaged = (gnt_c > 0.05) & ((t12_rem < 35.0) | (cur_noise >= 260.0))

                # 1. AOE clears Weak/Med/Strong (`rz[:, :3]`) in the engaged front
                flood_btk_tot = (rz[:, 0] * 1.0 + rz[:, 1] * 1.6 + rz[:, 2] * 1.8).clamp(min=1e-4)
                front_flood_btk = flood_btk_tot * front_frac
                aoe_killed_flood = torch.minimum(front_flood_btk, aoe_flood_cap)

                # 2. Single-target prioritizes Frontline Chubbies (bullet sponge!) & Engaged Bosses, then Harpies & Venoms
                front_chubby_btk = rz[:, 3] * 6.0 * t3_gate
                front_venom_btk = rz[:, 4] * 3.0 * t3_gate
                front_harpy_btk = rz[:, 5] * 3.0 * t3_gate
                front_mut_btk = mut_c * MUTANT_BTK_WEIGHT * torch.where((t1_rem < 25.0) | (cur_noise >= 110.0), 1.0, 0.25)
                front_gnt_btk = torch.where(gnt_engaged, gnt_c * GIANT_BTK_WEIGHT, torch.zeros_like(gnt_c))

                # Chubby body-blocks up to 50% of single-target shots while alive in the front!
                sng_rem = sng_elite_cap.clone()
                chub_kill_btk = torch.minimum(front_chubby_btk, sng_rem * 0.55)
                sng_rem = (sng_rem - chub_kill_btk).clamp(min=0.0)

                boss_tot_btk = (front_mut_btk + front_gnt_btk).clamp(min=1e-5)
                boss_kill_btk = torch.minimum(front_mut_btk + front_gnt_btk, sng_rem * 0.70)
                sng_rem = (sng_rem - boss_kill_btk).clamp(min=0.0)

                # Fast Harpies (`5.0` spd) & Ranged Venoms (`4.5` rng) targeted next
                hv_tot_btk = (front_harpy_btk + front_venom_btk).clamp(min=1e-5)
                hv_kill_btk = torch.minimum(front_harpy_btk + front_venom_btk, sng_rem)
                sng_rem = (sng_rem - hv_kill_btk).clamp(min=0.0)

                # Extra leftover shots finish remaining front Chubbies/Bosses, then overkill-capped Flood
                extra_chub = torch.minimum(front_chubby_btk - chub_kill_btk, sng_rem)
                chub_kill_btk += extra_chub
                sng_rem = (sng_rem - extra_chub).clamp(min=0.0)

                extra_boss = torch.minimum((front_mut_btk + front_gnt_btk) - boss_kill_btk, sng_rem)
                boss_kill_btk += extra_boss
                sng_rem = (sng_rem - extra_boss).clamp(min=0.0)

                spare_shot_ratio = (sng_rem / sng_elite_cap.clamp(min=0.25)).clamp(0.0, 1.0)
                sng_killed_flood = torch.minimum(front_flood_btk - aoe_killed_flood, sng_flood_max * spare_shot_ratio)
                tot_flood_killed = aoe_killed_flood + sng_killed_flood

                # Deduct killed zombies from region pools cleanly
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
                self.killed_btk[c_b] += (pre_btk - post_btk).clamp(min=0.0)

                # 3. Hourly Counter-Attack from Surviving Engaged Enemies (Speed Kiting + Weapon Range First-Strike + Armor vs Acid!)
                if self.strictness > 0.05:
                    # Exact vanilla weapon ranges (`vanilla_zxrules_full.json`):
                    # Ranger=6.0, Soldier=5.0 (outranges 4.0-range Venom by 1.0), Sniper=8.0, Thanatos Rocket=10.0!
                    arm_tot_c = arm_c.sum(dim=1).clamp(min=1.0)
                    eff_range = (
                        arm_c[:, 0] * 6.0
                        + arm_c[:, 1] * 5.0
                        + arm_c[:, 2] * 8.0
                        + arm_c[:, 3] * 10.0
                    ) / arm_tot_c
                    range_adv = ((eff_range - 5.0) / 3.5).clamp(0.0, 1.15)  # 0.0=Soldier(5.0) -> 0.86=Sniper(8.0), 1.15=Thanatos(10.0)
                    venom_range_mul = (1.18 - 0.72 * range_adv).clamp(min=0.38)
                    harpy_range_mul = (1.15 - 0.50 * range_adv).clamp(min=0.55)

                    # Near-edge T1 Walkers (`0.40/s`) are kited by ALL units (`92%` avoidance);
                    # T2 Runners (`1.75/s`) are kited by `4.0` Rangers (`88%`), tightly matched vs `1.8` Snipers!
                    walker_share = (rz[:, 0] / (rz[:, :3].sum(dim=1).clamp(min=1.0))).clamp(0.0, 1.0)
                    runner_kite = ((v_sq_s - 1.80) / (4.00 - 1.80)).clamp(0.05, 0.88)
                    eff_flood_avoid = walker_share * 0.92 + (1.0 - walker_share) * runner_kite

                    surv_front_flood = (front_flood_btk - tot_flood_killed).clamp(min=0.0)
                    # Slow T1 Walkers (`0.40/s`) cannot close ranged distance unless surviving flood exceeds ranged screen!
                    ranged_walker_screen = arm_c.sum(dim=1) * walker_share * 1.35 * (eff_range / 6.0)
                    melee_reaching_flood = (surv_front_flood - ranged_walker_screen).clamp(min=0.0)
                    surv_front_harpy = ((front_harpy_btk * (1.0 - hv_drop)) / 3.0).clamp(min=0.0)
                    surv_front_venom = ((front_venom_btk * (1.0 - hv_drop)) / 3.0).clamp(min=0.0)
                    surv_front_mut = ((front_mut_btk * (1.0 - b_drop)) / MUTANT_BTK_WEIGHT).clamp(min=0.0)
                    surv_front_gnt = ((front_gnt_btk * (1.0 - b_drop)) / GIANT_BTK_WEIGHT).clamp(min=0.0)

                    # Mutant melee swipe generates secondary LayerActivity noise cascade (`Activity=200`)!
                    if (surv_front_mut > 0.05).any():
                        self.reg_noise[c_b, c_r] += surv_front_mut * 220.0 * self.noise_mul[clearing]

                    # Exact vanilla counter-attack DPS (`vanilla_zxrules_full.json`, `1h = 2.5s`):
                    # Harpy = 100 DPS (30@0.30s), Mutant = 60 DPS (30@0.50s, r=2.6), Giant = 200 DPS (160@0.80s, r=3.5), Venom = 15 DPS (30@2.0s, r=0.75)!
                    phys_dmg = (
                        melee_reaching_flood * 3.8 * (1.0 - eff_flood_avoid)
                        + surv_front_harpy * 135.0 * harpy_range_mul  # Harpy: 5.0 speed, 100 DPS melee (range pre-empts!)
                        + surv_front_mut * 330.0                      # Mutant: 6.0 speed, 60 DPS x ~2.2 cleave targets
                        + surv_front_gnt * 520.0                      # Giant: 4.0 speed, 200 DPS wide-cleave (3.33x Mutant!)
                    ) * xi * self.strictness
                    acid_mul = torch.where(self.coop_tech[clearing] >= 4, 0.60, 1.00)
                    acid_dmg = (surv_front_venom * 37.5 * venom_range_mul * acid_mul) * xi * self.strictness  # Venom: 15 DPS, 4.0 range!

                    loss_ratio = self._apply_squad_damage(c_b, phys_dmg, acid_dmg)
                    # Auto-retreat if hourly casualties exceed 20% of squad (prevents feeding entire army one-by-one into a Giant!)
                    routed = loss_ratio >= 0.20
                    if routed.any():
                        rb = c_b[routed]
                        dist_h = torch.sqrt(self.reg_dist_sq[rb, c_r[routed], self.home_reg[rb]])
                        self.squad_transit_h[rb] = (dist_h / self._army_speed_cells_per_hour(rb)) * 0.75 * self.strictness
                        self.active_clear_reg[rb] = -1
                        self.squad_loc_reg[rb] = self.home_reg[rb]

                cleared_now = (post_btk < 1.2) & (self.reg_doom_hp[c_b, c_r] <= 0.0)
                if cleared_now.any():
                    cb_win, cr_win = c_b[cleared_now], c_r[cleared_now]
                    self.reg_controlled[cb_win, cr_win] = True
                    self.reg_zombies[cb_win, cr_win] = 0.0
                    self.reg_mutants[cb_win, cr_win] = 0.0
                    self.reg_giants[cb_win, cr_win] = 0.0
                    self.active_clear_reg[cb_win] = -1
                    nbs = self.reg_adj[cb_win, cr_win]
                    self.reg_explored[cb_win] = torch.where(
                        nbs & (self.reg_explored[cb_win] < 0.35),
                        torch.full_like(self.reg_explored[cb_win], 0.35),
                        self.reg_explored[cb_win],
                    )
                if self.spatial_sim is not None:
                    self.spatial_sim.sync_clear_region(c_b, c_r, post_btk / pre_btk.clamp(min=0.1), cleared_now)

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
                    pulled_frac = (1.0 - torch.pow(1.0 - p_roam, 2.5)) * 0.35 * roam_src_mask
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
                        fm_pen = 2.6 * (1.0 - 0.65 * surv_l)
                        is_fm_l = (self.ep_target_waves[lost] == 0) & (self.ep_phase_cap[lost] == 0)
                        event_bonus[lost] -= torch.where(
                            is_fm_l,
                            fm_pen,
                            torch.full_like(fm_pen, 3.0),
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
                        inf_den = torch.where(pc_c == 1, 220.0, torch.where(pc_c == 2, 480.0, 650.0))
                        inf_mul = (1.0 - self.colonists_infected[stage_cleared] / inf_den).clamp(0.30, 1.0)
                        wf = self.ep_waves_faced[stage_cleared].clamp(min=1.0)
                        wc_rate = ((wf - self.ep_waves_breached[stage_cleared]) / wf).clamp(0.0, 1.0)
                        def_mul = 0.72 + 0.28 * wc_rate
                        base_b = torch.where(pc_c == 1, 2.0, torch.where(pc_c == 2, 2.2, 2.5))
                        scale_b = torch.where(pc_c == 1, 3.4, torch.where(pc_c == 2, 3.6, 3.8))
                        event_bonus[stage_cleared] += base_b + scale_b * s1_sc * inf_mul * def_mul
                    elif self.econ_focus_stage >= 2:
                        inf_den = torch.where(self.ep_target_waves[stage_cleared] == 2, 220.0, 500.0)
                        inf_mul = (1.0 - self.colonists_infected[stage_cleared] / inf_den).clamp(0.30, 1.0)
                        wf = self.ep_waves_faced[stage_cleared].clamp(min=1.0)
                        wc_rate = ((wf - self.ep_waves_breached[stage_cleared]) / wf).clamp(0.0, 1.0)
                        def_mul = 0.72 + 0.28 * wc_rate
                        event_bonus[stage_cleared] += 2.0 + 3.4 * s1_sc * inf_mul * def_mul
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
                            + (self.barracks_count[stage_cleared].clamp(max=3.0) * 0.12)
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
                    inf_mul = (1.0 - self.colonists_infected[survived] / 700.0).clamp(0.35, 1.0)
                    off_bon = 0.25 * (self._compute_rl_official_raw_score()[survived] / 3000.0)
                    self.last_s1_econ[survived] = s_fm
                    fm_win_base = 6.0 if self.econ_focus_stage >= 3 else 4.5
                    event_bonus[survived] += fm_win_base + 3.0 * s_fm * inf_mul + off_bon
                elif not self.pure_outcome_rewards:
                    if self.milestone_shaping:
                        pace_win = self._compute_econ_pace()[survived].clamp(0.5, 1.6)
                        event_bonus[survived] += 2.2 * pace_win
                    else:
                        event_bonus[survived] += 2.2  # Official Victory Bonus on top of Survival^2 * Score

        # Pure-outcome economy soft-lock penalty:
        # 1) 0 Sawmills built/queued, Wood < MillWood (20W), and Energy < Sawmill (4E * energy_mul) with no power queued.
        # 2) v12: `Wk < 1 & F < 4 & G >= 120` idle stall with no Food/Housing queued (eliminates v11's 7-day `Wait_SaveGold` loop!).
        q_act_m = self.q_rem_h > 0.0
        has_wood_q = (q_act_m & (self.q_kind == Q_WOOD)).any(dim=1)
        has_pow_q = (q_act_m & (self.q_kind == Q_POWER)).any(dim=1)
        no_wood_prod = (self.reg_wood_built.sum(dim=1) < 0.5) & (~has_wood_q)
        soft_locked = (~self.done) & no_wood_prod & (self.stock[:, 1] < MILL_COST[1]) & (self.energy_free < 4.0 * self.energy_mul) & (~has_pow_q)
        if soft_locked.any():
            event_bonus[soft_locked] -= 0.25 if self.stage1_econ_focus else 0.08
        if self.stage1_econ_focus:
            has_food_q = (q_act_m & (self.q_kind == Q_FOOD)).any(dim=1)
            has_house_q = (q_act_m & (self.q_kind == Q_HOUSING)).any(dim=1)
            food_stall = (~self.done) & (self.hour >= 24) & (self.workers_free < 1.0) & (self.food_free < 4.0) & (self.stock[:, 0] >= 120.0) & (~has_food_q) & (~has_house_q)
            if food_stall.any():
                event_bonus[food_stall] -= 0.10

        new_pot = self._compute_shaping_potential()
        if self.stage1_econ_focus:
            new_s1 = self._compute_stage1_econ_score()
            raw_r_run = 0.45 * (new_s1 - self.prev_s1_econ)
            # On FullMatch (`ep_target_waves == 0`), cap catastrophic per-step collapse drop at `-0.08` so
            # losing a 1,500-pop colony at Final Swarm NEVER punishes booming more harshly than turtling at 400 pop!
            # (Stage 1/2 stay 100% strictly reversible; FullMatch victory still awards massive `+4.5 + 3.0*s_fm`!)
            is_fm_arena = (self.ep_target_waves == 0) & (self.ep_phase_cap == 0)
            r_run = torch.where(is_fm_arena, raw_r_run.clamp(min=-0.08), raw_r_run)
            self.prev_s1_econ = new_s1
            reward = r_run + event_bonus
            self.prev_potential = new_pot
        elif self.pure_outcome_rewards:
            # 1. Telescoping difficulty-normalized official vanilla TAB score delta (`S_REF = 3000.0`):
            #    Full-match victory delivers the exact +10,000..+20,000 official win + cleanliness bonus.
            new_raw_score = self._compute_rl_official_raw_score()
            r_score = (new_raw_score - self.prev_raw_score) / 3000.0
            self.prev_raw_score = new_raw_score
            # 2. True Ng et al. (1999) PBRS bridge: zero `Phi(s')` ONLY on true terminal states (`done & ~truncated`)
            #    so truncated wave-stage exits preserve `Phi(s')` consistently with critic bootstrapping `V(s_T)`.
            true_term = self.done & (~self.truncated)
            next_pot_eff = torch.where(true_term, torch.zeros_like(new_pot), new_pot)
            r_shape = 0.35 * (self.shaping_gamma * next_pot_eff - self.prev_potential)
            reward = r_score + r_shape + event_bonus
            self.prev_potential = next_pot_eff
        else:
            reward = (new_pot - self.prev_potential) + event_bonus
            self.prev_potential = new_pot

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
        return (lost_sum / tot_before).clamp(0.0, 1.0)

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

        # Unprepared surprise scatter: neither walled, garrisoned, nor turreted against a real wave (`>= 45 BTK`)
        unprepared = (~has_wall_pre) & (~is_garrisoned_here) & ((self.chk_single_dps[sub_b, hit_c] + self.chk_aoe_dps[sub_b, hit_c]) < 2.0) & (incoming_btk >= 45.0) & (self.strictness > 0.05)
        if unprepared.any():
            self._damage_houses_in_region(sub_b[unprepared], inner_r[unprepared], 0.14)

        pwr_ok = torch.where(self.energy_free[sub_b] >= 0.0, 1.0, 0.25)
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
        unit_aoe_h = eff_march * (arm[:, 3] * self.unit_flood_btk_h[3] + arm[:, 1] * 0.35)
        tot_aoe_cap = ((tower_aoe_h + unit_aoe_h) * clash_hours) / xi
        aoe_killed_flood = torch.minimum(flood_btk, tot_aoe_cap)
        spare_aoe = (tot_aoe_cap - aoe_killed_flood).clamp(min=0.0)
        # ShockTower/Thanatos splash also kills 120-HP Harpies/Venoms in range (`35%` splash overlap), barely tickles Chubby/Boss!
        aoe_chip_hv = spare_aoe * 0.35

        # 2. Single-Target Volley (Towers + Snipers/Soldiers/Rangers): Chubbies & Bosses soak shots first!
        tower_sng_h = self.chk_single_dps[sub_b, hit_c]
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

        # - Venoms spit armor-ignoring acid over walls at defenders & towers!
        if (rem_venom > 1.0).any() and self.strictness > 0.05:
            vb = sub_b[rem_venom > 1.0]
            v_acid = rem_venom[rem_venom > 1.0] * 12.0 * acid_mul[rem_venom > 1.0] * eff_march[rem_venom > 1.0]
            self._apply_squad_damage(vb, torch.zeros_like(v_acid), v_acid)

        # - Harpies (`Spd=5.0`) VAULT straight over Tier-1 single walls (`w_tier < 1.8`) without breaking the wall!
        vaulted_harpy_btk = torch.where(w_tier < 1.8, rem_harpy * 0.75, torch.zeros_like(rem_harpy))
        wall_harpy_btk = rem_harpy - vaulted_harpy_btk

        # - CoopTech_ShockSuppression (`-30%` enemy attack speed -> `10/7 = 1.428x` effective wall hold; Spire extends to Bosses!)
        has_powered_shock = (self.chk_aoe_dps[sub_b, hit_c] >= 12.0) & (self.energy_free[sub_b] >= 0.0) & (self.coop_tech[sub_b] >= 2)
        non_boss_suppress = torch.where(has_powered_shock, 0.70, 1.00)
        boss_suppress = torch.where(has_powered_shock & self.telescope_done[sub_b], 0.70, 1.00)

        wall_dmg = (
            (rem_flood * 5.2 + rem_chub * 6.8 + wall_harpy_btk * 10.5) * non_boss_suppress * xi
            + rem_venom * 9.5 * acid_mul
            + rem_boss * 14.5 * boss_suppress * xi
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
            self._apply_squad_damage(hb, v_h_btk * 28.0, torch.zeros_like(v_h_btk))

        breached = wall_dmg > cur_whp
        if breached.any():
            bb = sub_b[breached]
            if count_wave_stat:
                self.ep_waves_breached[bb] += 1.0
            br = inner_r[breached]
            bc = hit_c[breached]
            over_btk = (wall_dmg[breached] - cur_whp[breached]) / 5.8 + vaulted_harpy_btk[breached]
            self.chk_wall_tier[bb, bc] = 0.0
            self.chk_single_dps[bb, bc] *= 0.35
            self.chk_aoe_dps[bb, bc] *= 0.35

            lost_col = self._damage_houses_in_region(bb, br, 0.65)
            ally_enc_inf = (self.reg_ally_house_grab[bb, br] * 0.55).clamp(min=0.0)
            self.reg_ally_house_grab[bb, br] -= ally_enc_inf
            self.energy_free[bb] -= 10.0 * self.energy_mul[bb]
            avalanche_btk = over_btk + lost_col * 0.9 + ally_enc_inf * 4.0

            # Surviving mobile army engages the post-breach avalanche (using exact 8h combat equivalents)
            army_buf = (
                self.army[bb, 0] * 5.2
                + self.army[bb, 1] * 13.0
                + self.army[bb, 2] * 12.5
                + self.army[bb, 3] * 85.0
            ) * eff_march[breached]
            unstopped = (avalanche_btk - army_buf).clamp(min=0.0)
            melee_mul = torch.where(has_wall_pre[breached], 1.0, 1.60)
            self._apply_squad_damage(bb, avalanche_btk * 7.5 * melee_mul, rem_venom[breached] * 10.0)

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
        """Vectorized dwelling infection with per-batch `frac_vec` in `[0..1]`."""
        t_lost = self.reg_tents[b_sub, r_sub] * frac_vec
        c_lost = self.reg_cottages[b_sub, r_sub] * frac_vec
        s_lost = self.reg_stonehouses[b_sub, r_sub] * frac_vec
        self.reg_tents[b_sub, r_sub] -= t_lost
        self.reg_cottages[b_sub, r_sub] -= c_lost
        self.reg_stonehouses[b_sub, r_sub] -= s_lost
        self.reg_houses[b_sub, r_sub] = (self.reg_houses[b_sub, r_sub] - (t_lost + c_lost + s_lost)).clamp(min=0.0)

        lost_col = t_lost * TENT_COLONISTS + c_lost * COTTAGE_COLONISTS + s_lost * STONEHOUSE_COLONISTS
        lost_gold = t_lost * TENT_GOLD_8H + c_lost * COTTAGE_GOLD_8H + s_lost * STONEHOUSE_GOLD_8H
        self.colonists[b_sub] = (self.colonists[b_sub] - lost_col).clamp(min=4.0)
        self.colonists_infected[b_sub] += lost_col + 2.0
        self.housing_gold_8h[b_sub] = (self.housing_gold_8h[b_sub] - lost_gold).clamp(min=0.0)
        return lost_col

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

        pwr_ok = torch.where(self.energy_free[sub_b] >= 0.0, 1.0, 0.25)
        cor_def = (self.chk_aoe_dps[sub_b, hit_c] * pwr_ok * 7.5 + self.chk_single_dps[sub_b, hit_c] * 6.5)
        rem_spill = (spill_btk - cor_def).clamp(min=0.0)
        self.killed_btk[sub_b] += (spill_btk - rem_spill).clamp(min=0.0)

        wall_dmg = rem_spill * 5.5
        cur_whp = self.chk_wall_hp[sub_b, hit_c]
        self.chk_wall_hp[sub_b, hit_c] = (cur_whp - wall_dmg).clamp(min=0.0)
        breached = wall_dmg > cur_whp
        if breached.any():
            bb = sub_b[breached]
            bc = hit_c[breached]
            br = inner_r[breached]
            over_btk = (wall_dmg[breached] - cur_whp[breached]) / 5.5
            self.chk_wall_tier[bb, bc] = 0.0
            lost_col = self._damage_houses_in_region(bb, br, 0.45)
            army_buf = self.army[bb, 0] * 5.0 + self.army[bb, 1] * 12.5 + self.army[bb, 2] * 12.0 + self.army[bb, 3] * 82.0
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

    def _step_coupled_teammate(self) -> None:
        """Executes 1 macro-turn of the coupled Co-op Teammate every 8 game hours (cuts FCP inference cost by 50%)."""
        live = (~self.done) & (~self.ally_exiled) & ((self.hour % 8) == 0) & (self.has_ally_cc | (self.encroachment_scale > 0.0))
        if not live.any():
            return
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
