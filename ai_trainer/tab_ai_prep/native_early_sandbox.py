"""GPU-vectorized Native Exact-Terrain Early-Game (Day 0 -> Day 16) Joint Economy + Spatial Sandbox.

Plan B research environment comparing single-backbone native exact-terrain joint decision making
(`P(action_type, y, x) = P(action_type | grid_48x48, econ) * P(y, x | action_type, grid_48x48, econ)`)
against two-stage Macro + Placement architectures on the exact 191 training / 48 held-out real
`They Are Billions v1.0.14.29` maps (`has_cc == 1` starting command-center patches).

Key fidelity properties (100% pure-vanilla physics, ZERO hardcoded rules or build-order shaping):
- Exact `vanilla_zxrules.py` costs, upkeep, build hours (`BuildingTime / 3.5`), 8.0h economy ticks,
  `CC_BASE_STORAGE = 50` (2000G cap), Market overflow auto-sell, Cottage upgrade delta, `AL` 1.3x
  energy rounding, and theme-specific HunterCottage food factors.
- Exact `placement_sandbox.py` `48x48` footprints, `BuildingMargin`, `SameBuildingMargin`, CC `<11`
  and Tesla `<9` energy circles, housing street-access rule, exact `ActivityArea` Hunter/Fish/Farm/
  Sawmill/Quarry yields, Market `-20%` food aura, and Ballista `r=9` coverage.
- Exact Day-0 `16c` fog + army-driven perimeter clearing (training Rangers directly accelerates
  clearing & Wave 1 survival!) + vanilla black-fog / close-bite siren & Runner outbreak cascade +
  Wave 1 (`Day 10.5..12.0`) cardinal-direction assault.
- 100% pure-outcome rewards: telescoping colonist growth + Wave 1 survival + Day-16 macroeconomic
  prosperity - CC-fall death penalty.
"""

from __future__ import annotations

import math
from pathlib import Path
from typing import Dict, List, Tuple
import numpy as np
import torch
import torch.nn.functional as F

from .map_schema import (
    OBJ_GOLD,
    OBJ_IRON,
    OBJ_MOUNTAIN,
    OBJ_STONE,
    OBJ_TREE,
    TERRAIN_ABYSS,
    TERRAIN_EARTH,
    TERRAIN_GRASS,
    TERRAIN_NONE,
    TERRAIN_SKY,
    TERRAIN_WATER,
)
from .native_early_flow import D4_DIR_PERM, D4_SEC_PERM, FLOW_CHANNELS, OUTER_PRIOR_DIM
from .placement_dataset import PATCH_SIZE
from .placement_sandbox import (
    B_MARKET,
    B_MILL,
    B_TESLA,
    CC_ENERGY_R,
    EXCL_RADII,
    THEME_FOOD_FACTORS,
    TOWER_RANGE_R,
    _make_disk_kernel,
    _make_footprint_kernel,
    _make_square_kernel,
    _make_strict_disk_kernel,
)
from .vanilla_zxrules import (
    BALLISTA_SPEC,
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
    COTTAGE_WORKERS,
    DEF_TECH_COSTS,
    ECON_TECH_COSTS,
    ECON_TICK_HOURS,
    FARM_BUILD_HOURS,
    FARM_COLONISTS,
    FARM_COST,
    FARM_GOLD_UPKEEP,
    FISHERMAN_COLONISTS,
    GOLD_PER_STORAGE,
    HUNTER_BUILD_HOURS,
    HUNTER_COLONISTS,
    HUNTER_COST,
    HUNTER_GOLD_UPKEEP,
    MARKET_MIN_COLONISTS,
    MARKET_SELL_RATES,
    MARKET_SPEC,
    MILL_BUILD_HOURS,
    MILL_COST,
    MILL_GOLD_UPKEEP,
    QUARRY_BUILD_HOURS,
    QUARRY_GOLD_UPKEEP,
    QUARRY_STONE_COST,
    SAWMILL_BUILD_HOURS,
    SAWMILL_COST,
    SAWMILL_GOLD_UPKEEP,
    TECH_MARKET_GOLD,
    TECH_RESEARCH_HOURS,
    TENT_BUILD_HOURS,
    TENT_COLONISTS,
    TENT_ENERGY_NEED,
    TENT_FOOD_NEED,
    TENT_GOLD_8H,
    TENT_GOLD_COST,
    TENT_WORKERS,
    TESLA_BUILD_HOURS,
    TESLA_GOLD_UPKEEP,
    TESLA_TOWER_COST,
    UNIT_RANGER_TRAIN_H,
    UPG_TENT_TO_COTTAGE_GOLD,
    UPG_TENT_TO_COTTAGE_WOOD,
    WALL_WOOD_TILE_COST,
    WOOD_WORKSHOP_SPEC,
)

# --- Native Joint Action Indices (0..12 = Spatial on 48x48, 13..19 = Non-Spatial) ---
NA_TENT = 0
NA_HUNTER = 1
NA_FISHER = 2
NA_FARM = 3
NA_SAWMILL = 4
NA_QUARRY = 5
NA_TESLA = 6
NA_MILL = 7
NA_WORKSHOP = 8
NA_BARRACKS = 9
NA_MARKET = 10
NA_WALL = 11
NA_BALLISTA = 12

NUM_SPATIAL_ACTIONS = 13

NA_UPG_COTTAGE = 13
NA_TECH_FARMS = 14
NA_TECH_COTTAGE = 15
NA_TECH_BALLISTA = 16
NA_TECH_MARKET = 17
NA_TRAIN_RANGER = 18
NA_WAIT = 19

NUM_NATIVE_ACTIONS = 20

NATIVE_ACTION_NAMES: Tuple[str, ...] = (
    "Build_Tent", "Build_Hunter", "Build_Fisher", "Build_Farm", "Build_Sawmill",
    "Build_Quarry", "Build_Tesla", "Build_Mill", "Build_WoodWorkshop", "Build_Barracks",
    "Build_Market", "Build_WallWood", "Build_Ballista",
    "Upg_Cottage", "Tech_Farms", "Tech_WoodHouse", "Tech_Ballista", "Tech_Market",
    "Train_Ranger", "Wait",
)

# Footprints & margin rules matching `vanilla_zxrules_full.json` for spatial actions 0..12
NA_FOOTPRINT: Tuple[int, ...] = (2, 1, 1, 2, 2, 2, 1, 2, 4, 3, 3, 1, 2)
NA_MARGIN: Tuple[int, ...] = (0, 1, 1, 1, 1, 1, 0, 1, 1, 1, 1, 0, 1)
NA_IGNORE_MARGIN: Tuple[bool, ...] = (
    False, False, False, False, False, False, True, False, False, False, False, True, False
)

# Observation layout
NATIVE_GRID_CHANNELS = 24
NATIVE_ECON_DIM = 32
NATIVE_V4_GRID_CHANNELS = NATIVE_GRID_CHANNELS + FLOW_CHANNELS     # 28
NATIVE_V4_ECON_DIM = NATIVE_ECON_DIM + OUTER_PRIOR_DIM             # 64
STEP_HOURS = 2.0
MAX_HOURS = 384.0          # Exact 16 full days (192 steps @ 2h/step)
MAX_STEPS = int(MAX_HOURS / STEP_HOURS)  # 192
MAX_BUILD_QUEUE = 16       # Max concurrent under-construction sites tracked per arena

# Exact Vanilla Ranger train cost (`vanilla_zxrules_full.json`: 120G, 2W, 1Wk, 0F, 1G upkeep)
RANGER_GOLD_COST = 120.0
RANGER_WOOD_COST = 2.0
RANGER_WORKERS = 1.0
RANGER_GOLD_UPKEEP = 1.0
SOLDIER_GOLD_UPKEEP = 3.0
WALL_BUILD_HOURS = 14.0 / 3.5  # Exact 4.0h


class BatchNativeEarlySandbox:
    """Batched GPU/CPU Day 0..16 exact-terrain joint economy + spatial sandbox on real `48x48` maps."""

    def __init__(
        self,
        patches_npz: str | Path,
        batch_size: int = 128,
        device: str = "cuda",
        seed: int = 20270105,
        augment_d4: bool = True,
        sequential_eval: bool = False,
        difficulty_range: Tuple[float, float] = (0.80, 1.00),
        use_flow_prior: bool = False,
        pickup_stone_prob: float = 0.0,
        no_inner_tree_aug_prob: float = 0.0,
    ) -> None:
        self.B = int(batch_size)
        self.device = torch.device(device if (device == "cuda" and torch.cuda.is_available()) else "cpu")
        self.augment_d4 = bool(augment_d4)
        self.sequential_eval = bool(sequential_eval)
        self.diff_lo = float(difficulty_range[0])
        self.diff_hi = float(difficulty_range[1])
        self.use_flow_prior = bool(use_flow_prior)
        self.pickup_stone_prob = max(0.0, min(1.0, float(pickup_stone_prob)))
        self.no_inner_tree_aug_prob = max(0.0, min(1.0, float(no_inner_tree_aug_prob)))
        self._eval_cursor = 0

        self.rng = torch.Generator(device=self.device)
        self.rng.manual_seed(int(seed))

        # Load ONLY starting Command-Center patches (`has_cc > 0`) from real `.tabmap.bin` patch corpus
        data = np.load(patches_npz)
        has_cc_np = data["has_cc"] > 0
        cc_ids = np.nonzero(has_cc_np)[0]
        if cc_ids.size == 0:
            cc_ids = np.arange(data["terrain"].shape[0])
        self.pool_n = int(cc_ids.size)
        self.pool_terrain = torch.from_numpy(data["terrain"][cc_ids]).to(self.device)
        self.pool_objects = torch.from_numpy(data["objects"][cc_ids]).to(self.device)
        self.pool_playable = torch.from_numpy(data["playable"][cc_ids]).to(self.device)
        self.pool_zheat = torch.from_numpy(data["zombie_heat"][cc_ids].astype(np.float32)).to(self.device)
        self.pool_choke = torch.from_numpy(data["choke_band"][cc_ids].astype(np.float32)).to(self.device)
        self.pool_theme_id = torch.from_numpy(data["theme_id"][cc_ids]).long().to(self.device)
        self.has_pool_flow = ("flow_funnel" in data) and ("outer_prior" in data)
        if self.use_flow_prior:
            if not self.has_pool_flow:
                raise ValueError(f"use_flow_prior=True requires `flow_funnel` and `outer_prior` in {patches_npz}")
            self.pool_flow = torch.from_numpy(data["flow_funnel"][cc_ids].astype(np.float32)).to(self.device)
            self.pool_outer_prior = torch.from_numpy(data["outer_prior"][cc_ids].astype(np.float32)).to(self.device)
            self.d4_dir_perm = torch.from_numpy(D4_DIR_PERM).long().to(self.device)
            self.d4_sec_perm = torch.from_numpy(D4_SEC_PERM).long().to(self.device)
        else:
            self.pool_flow = None
            self.pool_outer_prior = None
            self.d4_dir_perm = None
            self.d4_sec_perm = None
        self.grid_channels = NATIVE_V4_GRID_CHANNELS if self.use_flow_prior else NATIVE_GRID_CHANNELS
        self.econ_dim = NATIVE_V4_ECON_DIM if self.use_flow_prior else NATIVE_ECON_DIM

        # Precompute exact vanilla convolution kernels on device
        self.fp_ker = {s: _make_footprint_kernel(s)[0].to(self.device) for s in (1, 2, 3, 4)}
        self.fp_stamp_ker = {s: torch.flip(self.fp_ker[s], dims=(-2, -1)) for s in (1, 2, 3, 4)}
        self.theme_food_lut = torch.tensor(THEME_FOOD_FACTORS, dtype=torch.float32, device=self.device)

        # 2x2 orthogonal 8-cell perimeter kernel (housing street-access & Quarry NearMineral)
        hp = torch.zeros((1, 1, 5, 5), dtype=torch.float32, device=self.device)
        hp[0, 0, 1, 2:4] = 1.0
        hp[0, 0, 4, 2:4] = 1.0
        hp[0, 0, 2:4, 1] = 1.0
        hp[0, 0, 2:4, 4] = 1.0
        self.k_house_perim = hp
        self.k_adj_2x2 = hp.clone()

        self.k_house_touch = torch.ones((1, 1, 5, 5), dtype=torch.float32, device=self.device)
        self.k_house_touch[0, 0, 0, 0] = 0.0
        self.k_house_touch[0, 0, 0, 4] = 0.0
        self.k_house_touch[0, 0, 4, 0] = 0.0
        self.k_house_touch[0, 0, 4, 4] = 0.0

        self.k_nbr4 = torch.tensor([[0, 1, 0], [1, 0, 1], [0, 1, 0]], dtype=torch.float32, device=self.device).view(1, 1, 3, 3)
        self.k_nbr4_self = torch.tensor([[0, 1, 0], [1, 1, 1], [0, 1, 0]], dtype=torch.float32, device=self.device).view(1, 1, 3, 3)
        self.k_nbr8_self = torch.ones((1, 1, 3, 3), dtype=torch.float32, device=self.device)

        # Exact vanilla ActivityAreas (`Enlarge(RCR) - CellArea`)
        kh = torch.ones((1, 1, 7, 7), dtype=torch.float32, device=self.device)
        kh[0, 0, 3, 3] = 0.0
        self.k_hunter = kh
        kf = torch.zeros((1, 1, 7, 7), dtype=torch.float32, device=self.device)
        kf[0, 0, 1:7, 1:7] = 1.0
        kf[0, 0, 3:5, 3:5] = 0.0
        self.k_farm = kf
        self.k_farm_stamp = torch.flip(kf, dims=(-2, -1))
        ks = torch.zeros((1, 1, 9, 9), dtype=torch.float32, device=self.device)
        ks[0, 0, 1:9, 1:9] = 1.0
        ks[0, 0, 4:6, 4:6] = 0.0
        self.k_sawmill = ks
        self.k_sawmill_stamp = torch.flip(ks, dims=(-2, -1))

        # Exact energy, aura, tower & SameBuildingMargin exclusion kernels
        self.k_tesla_pow = _make_strict_disk_kernel(9).to(self.device)
        self.k_aura_mkt = torch.ones((1, 1, 27, 27), dtype=torch.float32, device=self.device)
        self.k_tower_rng = _make_disk_kernel(TOWER_RANGE_R, center_offset=0.5).to(self.device)
        self.k_tower_stamp = torch.flip(self.k_tower_rng, dims=(-2, -1))
        self.k_excl_tesla = _make_square_kernel(max(1, int(round(EXCL_RADII[B_TESLA])) - 1)).to(self.device)
        self.k_excl_mill = _make_square_kernel(max(1, int(round(EXCL_RADII[B_MILL])) - 1)).to(self.device)
        self.k_excl_mkt = _make_square_kernel(max(1, int(round(EXCL_RADII[B_MARKET])) - 1)).to(self.device)

        # Fixed coordinate & cardinal-direction masks
        yy, xx = torch.meshgrid(
            torch.arange(PATCH_SIZE, device=self.device),
            torch.arange(PATCH_SIZE, device=self.device),
            indexing="ij",
        )
        self.yy = yy
        self.xx = xx
        self.rr_center = torch.hypot(xx.float() - 23.5, yy.float() - 23.5)
        self.dist_center = (self.rr_center / 24.0).clamp(0.0, 1.5)
        self.cc_core_mask = (yy >= 21) & (yy <= 25) & (xx >= 21) & (xx <= 25)
        self.cc_init_energy = ((xx - 23) ** 2 + (yy - 23) ** 2) < int(CC_ENERGY_R * CC_ENERGY_R)

        dy_c = yy.float() - 23.5
        dx_c = xx.float() - 23.5
        self.quad_dir_mask = torch.stack(
            [
                (dy_c <= 0.0) & (dy_c.abs() >= dx_c.abs()),  # 0: North
                (dy_c > 0.0) & (dy_c.abs() >= dx_c.abs()),   # 1: South
                (dx_c <= 0.0) & (dx_c.abs() > dy_c.abs()),   # 2: West
                (dx_c > 0.0) & (dx_c.abs() > dy_c.abs()),    # 3: East
            ],
            dim=0,
        )  # [4, 48, 48]

        self._alloc_state()

    def _alloc_state(self) -> None:
        B, S, dev = self.B, PATCH_SIZE, self.device
        # Static patch tensors
        self.terrain = torch.zeros((B, S, S), dtype=torch.uint8, device=dev)
        self.objects = torch.zeros((B, S, S), dtype=torch.uint8, device=dev)
        self.playable = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.zombie_heat = torch.zeros((B, S, S), dtype=torch.float32, device=dev)
        self.choke_band = torch.zeros((B, S, S), dtype=torch.float32, device=dev)
        self.flow_funnel = torch.zeros((B, FLOW_CHANNELS, S, S), dtype=torch.float32, device=dev)
        self.outer_prior = torch.zeros((B, OUTER_PRIOR_DIM), dtype=torch.float32, device=dev)
        self.theme_id = torch.ones(B, dtype=torch.long, device=dev)
        self.energy_mul = torch.ones(B, dtype=torch.float32, device=dev)
        self.difficulty = torch.ones(B, dtype=torch.float32, device=dev)

        self.static_earth = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.static_grass = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.static_water = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.static_tree = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.static_stone = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.static_iron = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.static_gold = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.static_blocked = torch.zeros((B, S, S), dtype=torch.bool, device=dev)

        # Dynamic spatial grids
        self.occ = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.occ_non_ign = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.occ_margin1 = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.under_const_grid = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.energy = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.b_house = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.house_centers = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.cottage_centers = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.b_prod = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.b_wall = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.b_wall_done = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.bal_centers = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.tower_cov = torch.zeros((B, S, S), dtype=torch.float32, device=dev)
        self.market_aura = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.claimed_farm = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.claimed_wood = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.claimed_hunter = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.tesla_centers = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.mill_centers = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.mkt_centers = torch.zeros((B, S, S), dtype=torch.bool, device=dev)
        self.prod_food_map = torch.zeros((B, S, S), dtype=torch.float32, device=dev)
        self.prod_wood_map = torch.zeros((B, S, S), dtype=torch.float32, device=dev)
        self.prod_stone_map = torch.zeros((B, S, S), dtype=torch.float32, device=dev)

        # Dynamic clearing / vision / fog state
        self.clear_radius = torch.full((B,), 10.5, dtype=torch.float32, device=dev)
        self.explored_radius = torch.full((B,), 16.0, dtype=torch.float32, device=dev)

        # Construction queue `[B, MAX_BUILD_QUEUE]`
        Q = MAX_BUILD_QUEUE
        self.q_active = torch.zeros((B, Q), dtype=torch.bool, device=dev)
        self.q_type = torch.zeros((B, Q), dtype=torch.long, device=dev)
        self.q_y = torch.zeros((B, Q), dtype=torch.long, device=dev)
        self.q_x = torch.zeros((B, Q), dtype=torch.long, device=dev)
        self.q_rem_h = torch.zeros((B, Q), dtype=torch.float32, device=dev)
        self.q_yield = torch.zeros((B, Q), dtype=torch.float32, device=dev)
        self.q_yield2 = torch.zeros((B, Q), dtype=torch.float32, device=dev)

        # Exact vanilla economy & progression ledger
        self.hour = torch.zeros(B, dtype=torch.float32, device=dev)
        self.step_idx = torch.zeros(B, dtype=torch.long, device=dev)
        self.gold = torch.zeros(B, dtype=torch.float32, device=dev)
        self.wood = torch.zeros(B, dtype=torch.float32, device=dev)
        self.stone = torch.zeros(B, dtype=torch.float32, device=dev)
        self.iron = torch.zeros(B, dtype=torch.float32, device=dev)
        self.colonists = torch.zeros(B, dtype=torch.float32, device=dev)
        self.workers_free = torch.zeros(B, dtype=torch.float32, device=dev)
        self.food_supply = torch.zeros(B, dtype=torch.float32, device=dev)
        self.food_used = torch.zeros(B, dtype=torch.float32, device=dev)
        self.energy_supply = torch.zeros(B, dtype=torch.float32, device=dev)
        self.energy_used = torch.zeros(B, dtype=torch.float32, device=dev)
        self.gold_income_8h = torch.zeros(B, dtype=torch.float32, device=dev)
        self.gold_upkeep_8h = torch.zeros(B, dtype=torch.float32, device=dev)
        self.wood_prod_8h = torch.zeros(B, dtype=torch.float32, device=dev)
        self.stone_prod_8h = torch.zeros(B, dtype=torch.float32, device=dev)
        self.iron_prod_8h = torch.zeros(B, dtype=torch.float32, device=dev)

        # Completed & pending counts
        self.n_tents = torch.zeros(B, dtype=torch.float32, device=dev)
        self.n_cottages = torch.zeros(B, dtype=torch.float32, device=dev)
        self.n_hunters_fish = torch.zeros(B, dtype=torch.float32, device=dev)
        self.n_farms = torch.zeros(B, dtype=torch.float32, device=dev)
        self.n_sawmills = torch.zeros(B, dtype=torch.float32, device=dev)
        self.n_quarries = torch.zeros(B, dtype=torch.float32, device=dev)
        self.n_teslas = torch.zeros(B, dtype=torch.float32, device=dev)
        self.n_mills = torch.zeros(B, dtype=torch.float32, device=dev)
        self.n_ww = torch.zeros(B, dtype=torch.float32, device=dev)
        self.n_ww_pend = torch.zeros(B, dtype=torch.float32, device=dev)
        self.n_barracks = torch.zeros(B, dtype=torch.float32, device=dev)
        self.n_markets = torch.zeros(B, dtype=torch.float32, device=dev)
        self.n_markets_pend = torch.zeros(B, dtype=torch.float32, device=dev)
        self.n_walls_done = torch.zeros(B, dtype=torch.float32, device=dev)
        self.n_ballistas = torch.zeros(B, dtype=torch.float32, device=dev)

        # Research state (sequential WoodWorkshop tech queue)
        self.tech_farms = torch.zeros(B, dtype=torch.bool, device=dev)
        self.tech_cottage = torch.zeros(B, dtype=torch.bool, device=dev)
        self.tech_ballista = torch.zeros(B, dtype=torch.bool, device=dev)
        self.tech_market = torch.zeros(B, dtype=torch.bool, device=dev)
        self.research_rem_h = torch.zeros(B, dtype=torch.float32, device=dev)
        self.research_cur = torch.full((B,), -1, dtype=torch.long, device=dev)

        # Army & Barracks training queue
        self.rangers = torch.zeros(B, dtype=torch.float32, device=dev)
        self.soldiers = torch.zeros(B, dtype=torch.float32, device=dev)
        self.train_rem_h = torch.zeros(B, dtype=torch.float32, device=dev)
        self.train_queued = torch.zeros(B, dtype=torch.long, device=dev)

        # Wave 1 & Day 14.5 Cross-Flank Raid state (exact vanilla 800/900% multi-flank pressure)
        self.wave1_hour = torch.zeros(B, dtype=torch.float32, device=dev)
        self.wave1_dir = torch.zeros(B, dtype=torch.long, device=dev)
        self.wave1_done = torch.zeros(B, dtype=torch.bool, device=dev)
        self.wave1_survived = torch.zeros(B, dtype=torch.bool, device=dev)
        self.raid2_hour = torch.zeros(B, dtype=torch.float32, device=dev)
        self.raid2_dir = torch.zeros(B, dtype=torch.long, device=dev)
        self.raid2_done = torch.zeros(B, dtype=torch.bool, device=dev)
        self.raid2_survived = torch.zeros(B, dtype=torch.bool, device=dev)
        self.cc_dead = torch.zeros(B, dtype=torch.bool, device=dev)
        self.outbreak_count = torch.zeros(B, dtype=torch.float32, device=dev)
        self.prev_colonists = torch.zeros(B, dtype=torch.float32, device=dev)

        # Cached legal spatial masks, yields & action masks
        self._cached_spatial_masks = torch.zeros((B, NUM_SPATIAL_ACTIONS, S, S), dtype=torch.bool, device=dev)
        self._cached_action_mask = torch.zeros((B, NUM_NATIVE_ACTIONS), dtype=torch.bool, device=dev)
        self._cached_y_hunter = torch.zeros((B, S, S), dtype=torch.float32, device=dev)
        self._cached_y_fisher = torch.zeros((B, S, S), dtype=torch.float32, device=dev)
        self._cached_y_farm = torch.zeros((B, S, S), dtype=torch.float32, device=dev)
        self._cached_y_saw = torch.zeros((B, S, S), dtype=torch.float32, device=dev)
        self._cached_y_qstone = torch.zeros((B, S, S), dtype=torch.float32, device=dev)
        self._cached_y_qiron = torch.zeros((B, S, S), dtype=torch.float32, device=dev)
        self._cached_y_tesla = torch.zeros((B, S, S), dtype=torch.float32, device=dev)

    @staticmethod
    def _conv2d_same(x: torch.Tensor, k: torch.Tensor) -> torch.Tensor:
        kh, kw = k.shape[-2], k.shape[-1]
        return F.conv2d(x.unsqueeze(1), k, padding=(kh // 2, kw // 2)).squeeze(1)

    @staticmethod
    def _round_energy(base: float, emul: torch.Tensor) -> torch.Tensor:
        return torch.floor(base * emul + 0.5)

    def _d4_transform_2d(self, t: torch.Tensor, d4: torch.Tensor) -> torch.Tensor:
        out = t.clone()
        for k in range(1, 8):
            m = d4 == k
            if not m.any():
                continue
            sub = t[m]
            rot = k % 4
            if k >= 4:
                sub = torch.flip(sub, dims=(-1,))
            if rot > 0:
                sub = torch.rot90(sub, k=rot, dims=(-2, -1))
            out[m] = sub
        return out

    def reset(self, env_mask: torch.Tensor | None = None) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor]:
        B, S, dev = self.B, PATCH_SIZE, self.device
        if env_mask is None:
            idx = torch.arange(B, device=dev)
        else:
            idx = torch.nonzero(env_mask, as_tuple=False).squeeze(-1)
            if idx.numel() == 0:
                return self._build_obs()
        n = int(idx.numel())

        if self.sequential_eval:
            pids = (torch.arange(n, device=dev) + self._eval_cursor) % self.pool_n
            self._eval_cursor = (self._eval_cursor + n) % self.pool_n
            d4 = torch.zeros(n, dtype=torch.long, device=dev)
            diff = torch.full((n,), 0.5 * (self.diff_lo + self.diff_hi), dtype=torch.float32, device=dev)
        else:
            pids = torch.randint(0, self.pool_n, (n,), generator=self.rng, device=dev)
            d4 = (
                torch.randint(0, 8, (n,), generator=self.rng, device=dev)
                if self.augment_d4
                else torch.zeros(n, dtype=torch.long, device=dev)
            )
            diff = self.diff_lo + torch.rand(n, generator=self.rng, device=dev) * max(0.0, self.diff_hi - self.diff_lo)

        self.terrain[idx] = self._d4_transform_2d(self.pool_terrain[pids], d4)
        objs_tr = self._d4_transform_2d(self.pool_objects[pids], d4)
        if (not self.sequential_eval) and self.no_inner_tree_aug_prob > 0.0:
            # Pure data-sampling balance for rare (~3.9%) `BR17/VO19`-style openings where all forests sit
            # outside CC's Day-0 energy circle (`r >= 12`), requiring a 10W Tesla bridge before Sawmill!
            aug_m = torch.rand(n, generator=self.rng, device=dev) < self.no_inner_tree_aug_prob
            if aug_m.any():
                inner_tree = (objs_tr[aug_m] == OBJ_TREE) & (self.rr_center.unsqueeze(0) <= 13.0)
                objs_tr[aug_m] = torch.where(inner_tree, torch.zeros_like(objs_tr[aug_m]), objs_tr[aug_m])
        self.objects[idx] = objs_tr
        self.playable[idx] = self._d4_transform_2d(self.pool_playable[pids] > 0, d4)
        self.zombie_heat[idx] = self._d4_transform_2d(self.pool_zheat[pids], d4)
        self.choke_band[idx] = self._d4_transform_2d(self.pool_choke[pids], d4)
        if self.use_flow_prior and self.pool_flow is not None and self.pool_outer_prior is not None:
            ff_raw = self.pool_flow[pids]          # [n, 4, 48, 48]
            op_raw = self.pool_outer_prior[pids]   # [n, 32]
            ff_out = ff_raw.clone()
            op_out = op_raw.clone()
            for k in range(1, 8):
                m = d4 == k
                if not m.any():
                    continue
                sub_f = ff_raw[m]
                rot = k % 4
                if k >= 4:
                    sub_f = torch.flip(sub_f, dims=(-1,))
                if rot > 0:
                    sub_f = torch.rot90(sub_f, k=rot, dims=(-2, -1))
                # Permute cardinal channels (N,S,W,E) equivariantly under D4
                ff_out[m] = sub_f[:, self.d4_dir_perm[k]]
                # Permute all 4 groups of 8 radial sectors equivariantly under D4
                sub_op = op_raw[m].view(-1, 4, 8)
                op_out[m] = sub_op[:, :, self.d4_sec_perm[k]].reshape(-1, OUTER_PRIOR_DIM)
            self.flow_funnel[idx] = ff_out
            self.outer_prior[idx] = op_out
        self.theme_id[idx] = self.pool_theme_id[pids].clamp(0, 6)
        # Exact AL theme 1.3x energy multiplier (`theme_id == 3`)
        self.energy_mul[idx] = torch.where(self.theme_id[idx] == 3, torch.full((n,), 1.3, device=dev), torch.ones(n, device=dev))
        self.difficulty[idx] = diff

        t = self.terrain[idx]
        o = self.objects[idx]
        self.static_earth[idx] = t == TERRAIN_EARTH
        self.static_grass[idx] = t == TERRAIN_GRASS
        self.static_water[idx] = t == TERRAIN_WATER
        self.static_tree[idx] = o == OBJ_TREE
        self.static_stone[idx] = o == OBJ_STONE
        self.static_iron[idx] = o == OBJ_IRON
        self.static_gold[idx] = o == OBJ_GOLD
        bad_t = (t == TERRAIN_WATER) | (t == TERRAIN_SKY) | (t == TERRAIN_ABYSS) | (t == TERRAIN_NONE)
        bad_o = (o == OBJ_MOUNTAIN) | (o == OBJ_TREE) | (o == OBJ_STONE) | (o == OBJ_IRON) | (o == OBJ_GOLD)
        self.static_blocked[idx] = (~self.playable[idx]) | bad_t | bad_o

        # Clear dynamic spatial grids & place exact 5x5 CC + CC energy disk (<11)
        for grid_t in (
            self.occ, self.occ_non_ign, self.occ_margin1, self.under_const_grid, self.b_house, self.house_centers,
            self.cottage_centers, self.b_prod, self.b_wall, self.b_wall_done, self.bal_centers, self.market_aura,
            self.claimed_farm, self.claimed_wood, self.claimed_hunter, self.tesla_centers,
            self.mill_centers, self.mkt_centers,
        ):
            grid_t[idx] = False
        for fmap in (self.tower_cov, self.prod_food_map, self.prod_wood_map, self.prod_stone_map):
            fmap[idx] = 0.0

        self.occ[idx] = self.cc_core_mask.unsqueeze(0)
        self.occ_non_ign[idx] = self.cc_core_mask.unsqueeze(0)
        self.occ_margin1[idx] = self.cc_core_mask.unsqueeze(0)
        self.energy[idx] = self.cc_init_energy.unsqueeze(0)

        # Day-0 perimeter & fog (exact vanilla starting 4R + 1S circle)
        self.clear_radius[idx] = 10.5
        self.explored_radius[idx] = 16.0

        # Clear queues
        self.q_active[idx] = False
        self.q_rem_h[idx] = 0.0

        # Exact vanilla D00H00 Command Center ledger
        self.hour[idx] = 0.0
        self.step_idx[idx] = 0
        self.gold[idx] = CC_INIT_GOLD
        self.wood[idx] = CC_INIT_WOOD
        if (not self.sequential_eval) and self.pickup_stone_prob > 0.0:
            # Exact vanilla Day-0 starting ground pickup crates (`VO19/DS22/BR17/BR16` live parity):
            # - ~50% starts pick up +20W..+30W (so agent learns NOT to blow Day-0 40W on WoodWorkshop before Sawmill!)
            # - ~40% starts pick up +200G..+400G
            # - `pickup_stone_prob` starts pick up +10S/+20S (`DS22=10S`, `BR16=20S`, eval always exact 0S/20W/100G!)
            u_st = torch.rand(n, generator=self.rng, device=dev)
            st_init = torch.where(
                u_st < 0.40 * self.pickup_stone_prob,
                torch.full((n,), 20.0, device=dev),
                torch.where(u_st < self.pickup_stone_prob, torch.full((n,), 10.0, device=dev), torch.zeros(n, device=dev)),
            )
            self.stone[idx] = st_init
            u_wd = torch.rand(n, generator=self.rng, device=dev)
            wd_add = torch.where(
                u_wd < 0.25,
                torch.full((n,), 30.0, device=dev),
                torch.where(u_wd < 0.55, torch.full((n,), 20.0, device=dev), torch.zeros(n, device=dev)),
            )
            self.wood[idx] = (CC_INIT_WOOD + wd_add).clamp(0.0, CC_BASE_STORAGE)
            u_gd = torch.rand(n, generator=self.rng, device=dev)
            gd_add = torch.where(
                u_gd < 0.20,
                torch.full((n,), 400.0, device=dev),
                torch.where(u_gd < 0.45, torch.full((n,), 200.0, device=dev), torch.zeros(n, device=dev)),
            )
            self.gold[idx] = CC_INIT_GOLD + gd_add
        else:
            self.stone[idx] = 0.0
        self.iron[idx] = 0.0
        self.colonists[idx] = CC_INIT_COLONISTS
        self.prev_colonists[idx] = CC_INIT_COLONISTS
        self.workers_free[idx] = CC_INIT_WORKERS
        self.food_supply[idx] = CC_INIT_FOOD + 1.0   # 20 CC total (-1 Soldier = 19 free)
        self.food_used[idx] = 1.0                     # 1 Soldier
        self.energy_supply[idx] = CC_INIT_ENERGY
        self.energy_used[idx] = 0.0
        self.gold_income_8h[idx] = CC_GOLD_INCOME_8H
        self.gold_upkeep_8h[idx] = 4.0 * RANGER_GOLD_UPKEEP + 1.0 * SOLDIER_GOLD_UPKEEP  # 7G -> net 193G/8h!
        self.wood_prod_8h[idx] = 0.0
        self.stone_prod_8h[idx] = 0.0
        self.iron_prod_8h[idx] = 0.0

        for cnt in (
            self.n_tents, self.n_cottages, self.n_hunters_fish, self.n_farms, self.n_sawmills,
            self.n_quarries, self.n_teslas, self.n_mills, self.n_ww, self.n_ww_pend,
            self.n_barracks, self.n_markets, self.n_markets_pend, self.n_walls_done, self.n_ballistas,
        ):
            cnt[idx] = 0.0

        self.tech_farms[idx] = False
        self.tech_cottage[idx] = False
        self.tech_ballista[idx] = False
        self.tech_market[idx] = False
        self.research_rem_h[idx] = 0.0
        self.research_cur[idx] = -1

        self.rangers[idx] = 4.0
        self.soldiers[idx] = 1.0
        self.train_rem_h[idx] = 0.0
        self.train_queued[idx] = 0

        # Wave 1 arrival (`Day 10.5..12.0`) + unannounced Day 14.0..15.0 cross-flank raid (different direction!)
        if self.sequential_eval:
            self.wave1_hour[idx] = 264.0  # Fixed Day 11.0 for deterministic apples-to-apples eval
            self.wave1_dir[idx] = (pids % 4).long()
            self.raid2_hour[idx] = 348.0  # Fixed Day 14.5 cross-flank pressure check
            self.raid2_dir[idx] = ((pids % 4) + 1).long() % 4
        else:
            self.wave1_hour[idx] = 252.0 + torch.randint(0, 19, (n,), generator=self.rng, device=dev).float() * 2.0
            self.wave1_dir[idx] = torch.randint(0, 4, (n,), generator=self.rng, device=dev)
            self.raid2_hour[idx] = 336.0 + torch.randint(0, 13, (n,), generator=self.rng, device=dev).float() * 2.0
            r2_off = torch.randint(1, 4, (n,), generator=self.rng, device=dev)
            self.raid2_dir[idx] = (self.wave1_dir[idx] + r2_off) % 4
        self.wave1_done[idx] = False
        self.wave1_survived[idx] = False
        self.raid2_done[idx] = False
        self.raid2_survived[idx] = False
        self.cc_dead[idx] = False
        self.outbreak_count[idx] = 0.0

        self._refresh_masks_and_yields()
        return self._build_obs()

    def _compute_fog_and_control(self) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        """Returns `(explored [B,48,48] bool, ctrl [B,48,48] float, live_zh [B,48,48] float)`."""
        rr = self.rr_center.unsqueeze(0)
        exp_b = (rr <= self.explored_radius.view(-1, 1, 1)) | self.energy
        # Defended control radius = current army clearing radius (tightly coupled to Rangers + Walls + Ballistas!)
        ctrl_r = self.clear_radius.view(-1, 1, 1)
        ctrl = torch.sigmoid((ctrl_r - rr) * 0.95).clamp(0.0, 1.0)
        ctrl = torch.maximum(ctrl, (self.tower_cov > 0.5).float() * 0.95)
        # Cleared inner circle has reduced live zombie density; outside `clear_radius`, zombie carpet remains intact!
        clr_fade = torch.sigmoid((rr - ctrl_r + 1.0) * 1.1).clamp(0.0, 1.0)
        live_zh = (self.zombie_heat * clr_fade).clamp(0.0, 1.0)
        return exp_b, ctrl, live_zh

    def _refresh_masks_and_yields(self) -> None:
        """Computes exact 13 spatial legality masks, exact per-tile yield maps, and 20-way action legality mask."""
        B, S, dev = self.B, PATCH_SIZE, self.device
        exp_b, _ctrl, _live_zh = self._compute_fog_and_control()
        blocked_any = (self.static_blocked | self.occ | (~exp_b)).float()
        # Exact vanilla BuildingMargin rules (`Structure.CanBePlacedAtSubCell`):
        # - Margin=1 buildings cannot touch ANY non-ignore-margin building (`occ_non_ign`)
        # - Margin=0 buildings (`Tent`) CAN touch other Tents (2xN blocks!), cannot touch `occ_margin1`
        # - IgnoreMargin buildings (`Tesla`, `Wall`) can touch any building
        margin_any_blk = (self._conv2d_same(self.occ_non_ign.float(), self.k_nbr8_self) > 0.5).float()
        margin1_only_blk = (self._conv2d_same(self.occ_margin1.float(), self.k_nbr8_self) > 0.5).float()
        blk_m1 = torch.maximum(blocked_any, margin_any_blk)
        unpow = (~self.energy).float()

        # Footprint legality for sizes 1, 2, 3, 4 (both margin=0 and margin=1)
        ok1_m0 = (blocked_any < 0.5) & (unpow < 0.5)
        ok1_m1 = (blk_m1 < 0.5) & (unpow < 0.5)
        ok2_m0 = (self._conv2d_same(blocked_any, self.fp_ker[2]) < 0.5) & (self._conv2d_same(unpow, self.fp_ker[2]) < 0.5)
        ok2_m1 = (self._conv2d_same(blk_m1, self.fp_ker[2]) < 0.5) & (self._conv2d_same(unpow, self.fp_ker[2]) < 0.5)
        ok3_m1 = (self._conv2d_same(blk_m1, self.fp_ker[3]) < 0.5) & (self._conv2d_same(unpow, self.fp_ker[3]) < 0.5)
        ok4_m1 = (self._conv2d_same(blk_m1, self.fp_ker[4]) < 0.5) & (self._conv2d_same(unpow, self.fp_ker[4]) < 0.5)

        # Keep footprints strictly inside the 48x48 patch (no edge clip)
        in2 = torch.ones((S, S), dtype=torch.bool, device=dev)
        in2[-1, :] = False
        in2[:, -1] = False
        in3 = torch.ones((S, S), dtype=torch.bool, device=dev)
        in3[0, :] = False
        in3[-1, :] = False
        in3[:, 0] = False
        in3[:, -1] = False
        in4 = torch.ones((S, S), dtype=torch.bool, device=dev)
        in4[0, :] = False
        in4[-2:, :] = False
        in4[:, 0] = False
        in4[:, -2:] = False

        ok2_m0 &= in2
        ok2_m1 &= in2
        ok3_m1 &= in3
        ok4_m1 &= in4

        # 0: Tent (2x2, margin=0, exact vanilla housing street-access rule: no 3-row solid sealing)
        h_blk_f = (self.static_blocked | self.occ).float()
        cur_open = 8.0 - self._conv2d_same(h_blk_f, self.k_house_perim)
        tight_existing = self.house_centers & (cur_open <= 2.5)
        near_tight = self._conv2d_same(tight_existing.float(), self.k_house_touch) > 0.5
        cand_open = cur_open >= 2.0
        # Also prevent placing a 2x2 house directly adjacent to a margin=1 building (CC/Hunter/Sawmill/etc.)
        house_legal = ok2_m0 & (self._conv2d_same(margin1_only_blk, self.fp_ker[2]) < 0.5) & cand_open & (~near_tight)

        # 1: HunterCottage (1x1, margin=1, exact theme Earth/Grass/Tree 48-cell food yield >= 4)
        tf = self.theme_food_lut[self.theme_id]  # [B, 3]
        free_h_cell = (~self.claimed_hunter) & (~self.occ)
        food_tile_w = (
            self.static_earth.float() * tf[:, 0:1].unsqueeze(-1)
            + self.static_grass.float() * tf[:, 1:2].unsqueeze(-1)
            + self.static_tree.float() * tf[:, 2:3].unsqueeze(-1)
        ) * free_h_cell.float()
        y_hunter = torch.floor(self._conv2d_same(food_tile_w, self.k_hunter)).clamp(0.0, 28.0)
        hunter_legal = ok1_m1 & (y_hunter >= 4.0)

        # 2: FishermanCottage (1x1, margin=1, NearSea & water-cell food yield >= 4)
        near_water = self._conv2d_same(self.static_water.float(), self.k_nbr4) >= 0.5
        water_free = (self.static_water & (~self.claimed_hunter)).float()
        y_fisher = torch.floor(self._conv2d_same(water_free, self.k_hunter) * 0.70).clamp(0.0, 24.0)
        fisher_legal = ok1_m1 & near_water & (y_fisher >= 4.0)

        # 3: Farm (2x2, margin=1, exact 32-cell grass*2 + earth*1 yield >= 12)
        farm_free = (~self.claimed_farm) & (~self.occ) & (~self.static_blocked)
        farm_cell_w = (self.static_grass.float() * 2.0 + self.static_earth.float() * 1.0) * farm_free.float()
        y_farm = self._conv2d_same(farm_cell_w, self.k_farm).clamp(0.0, 64.0)
        near_grass = self._conv2d_same(self.static_grass.float(), self.k_adj_2x2) >= 0.5
        farm_legal = ok2_m1 & near_grass & (y_farm >= 12.0)

        # 4: Sawmill (2x2, margin=1, exact 60-cell unclaimed tree yield >= 3)
        tree_free = (self.static_tree & (~self.claimed_wood)).float()
        y_saw = torch.floor(self._conv2d_same(tree_free, self.k_sawmill) * 0.75).clamp(0.0, 24.0)
        saw_legal = ok2_m1 & (y_saw >= 3.0)

        # 5: Quarry (2x2, margin=1, exact 8-cell adjacent Stone/Iron ore yield >= 2)
        adj_stone = self._conv2d_same(self.static_stone.float(), self.k_adj_2x2)
        adj_iron = self._conv2d_same(self.static_iron.float(), self.k_adj_2x2)
        y_qstone = (adj_stone * 2.0).clamp(0.0, 12.0)
        y_qiron = (adj_iron * 2.0).clamp(0.0, 12.0)
        quarry_legal = ok2_m1 & ((y_qstone + y_qiron) >= 2.0)

        # 6: TeslaTower (1x1, IgnoreBuildingsMargin=True, SameBuildingMargin excl radius 5)
        excl_tes = self._conv2d_same(self.tesla_centers.float(), self.k_excl_tesla) > 0.5
        tesla_legal = ok1_m0 & (~excl_tes)
        unpow_buildable = ((~self.energy) & (~self.static_blocked) & exp_b).float()
        y_tesla = (self._conv2d_same(unpow_buildable, self.k_tesla_pow) / 140.0).clamp(0.0, 1.0)

        # 7: MillWood (2x2, margin=1, SameBuildingMargin excl radius 6)
        excl_mill = self._conv2d_same(self.mill_centers.float(), self.k_excl_mill) > 0.5
        mill_legal = ok2_m1 & (~excl_mill)

        # 8: WoodWorkshop (4x4, margin=1)
        ww_legal = ok4_m1

        # 9: Barracks (3x3, margin=1)
        bar_legal = ok3_m1

        # 10: Market (3x3, margin=1, SameBuildingMargin excl radius 15)
        excl_mkt = self._conv2d_same(self.mkt_centers.float(), self.k_excl_mkt) > 0.5
        mkt_legal = ok3_m1 & (~excl_mkt)

        # 11: WallWood (1x1, IgnoreBuildingsMargin=True)
        wall_legal = ok1_m0

        # 12: Ballista (2x2, margin=1)
        bal_legal = ok2_m1

        sm = torch.stack(
            [
                house_legal, hunter_legal, fisher_legal, farm_legal, saw_legal,
                quarry_legal, tesla_legal, mill_legal, ww_legal, bar_legal,
                mkt_legal, wall_legal, bal_legal,
            ],
            dim=1,
        )  # [B, 13, 48, 48]
        self._cached_spatial_masks = sm
        self._cached_y_hunter = y_hunter
        self._cached_y_fisher = y_fisher
        self._cached_y_farm = y_farm
        self._cached_y_saw = y_saw
        self._cached_y_qstone = y_qstone
        self._cached_y_qiron = y_qiron
        self._cached_y_tesla = y_tesla

        # Exact Vanilla Resource + Prereq + Spatial-Feasibility Action Mask `[B, 20]`
        has_q = (~self.q_active).any(dim=1)
        any_sp = sm.view(B, NUM_SPATIAL_ACTIONS, -1).any(dim=-1)  # [B, 13]
        f_free = self.food_supply - self.food_used
        e_free = self.energy_supply - self.energy_used
        em = self.energy_mul

        e1 = self._round_energy(1.0, em)
        e3 = self._round_energy(3.0, em)
        e4 = self._round_energy(4.0, em)
        e6 = self._round_energy(6.0, em)
        e8 = self._round_energy(8.0, em)
        e10 = self._round_energy(10.0, em)

        am = torch.zeros((B, NUM_NATIVE_ACTIONS), dtype=torch.bool, device=dev)
        am[:, NA_TENT] = has_q & any_sp[:, NA_TENT] & (self.gold >= TENT_GOLD_COST) & (f_free >= TENT_FOOD_NEED) & (e_free >= e1)
        am[:, NA_HUNTER] = has_q & any_sp[:, NA_HUNTER] & (self.gold >= HUNTER_COST[0]) & (e_free >= e1)
        am[:, NA_FISHER] = has_q & any_sp[:, NA_FISHER] & (self.gold >= HUNTER_COST[0]) & (e_free >= e1)
        am[:, NA_FARM] = has_q & any_sp[:, NA_FARM] & self.tech_farms & (self.gold >= FARM_COST[0]) & (self.wood >= FARM_COST[1]) & (e_free >= e4)
        am[:, NA_SAWMILL] = has_q & any_sp[:, NA_SAWMILL] & (self.gold >= SAWMILL_COST[0]) & (self.workers_free >= 4.0) & (e_free >= e4)
        am[:, NA_QUARRY] = has_q & any_sp[:, NA_QUARRY] & (self.gold >= QUARRY_STONE_COST[0]) & (self.wood >= QUARRY_STONE_COST[1]) & (self.workers_free >= 4.0) & (e_free >= e4)
        am[:, NA_TESLA] = has_q & any_sp[:, NA_TESLA] & (self.gold >= TESLA_TOWER_COST[0]) & (self.wood >= TESLA_TOWER_COST[1]) & (self.workers_free >= 1.0)
        am[:, NA_MILL] = has_q & any_sp[:, NA_MILL] & (self.gold >= MILL_COST[0]) & (self.wood >= MILL_COST[1]) & (self.workers_free >= 4.0)
        am[:, NA_WORKSHOP] = (
            has_q & any_sp[:, NA_WORKSHOP] & ((self.n_ww + self.n_ww_pend) < 1.0)
            & (self.gold >= WOOD_WORKSHOP_SPEC[0]) & (self.wood >= WOOD_WORKSHOP_SPEC[1])
            & (self.workers_free >= WOOD_WORKSHOP_SPEC[5]) & (e_free >= e10)
        )
        am[:, NA_BARRACKS] = (
            has_q & any_sp[:, NA_BARRACKS]
            & (self.gold >= BARRACKS_SPEC[0]) & (self.wood >= BARRACKS_SPEC[1]) & (self.stone >= BARRACKS_SPEC[2])
            & (self.workers_free >= BARRACKS_SPEC[5]) & (e_free >= e6)
        )
        am[:, NA_MARKET] = (
            has_q & any_sp[:, NA_MARKET] & self.tech_market & (self.colonists >= MARKET_MIN_COLONISTS[0])
            & ((self.n_markets + self.n_markets_pend) < 1.0)
            & (self.gold >= MARKET_SPEC[0]) & (self.wood >= MARKET_SPEC[1]) & (self.stone >= MARKET_SPEC[2])
            & (self.workers_free >= MARKET_SPEC[5]) & (e_free >= e8)
        )
        am[:, NA_WALL] = has_q & any_sp[:, NA_WALL] & (self.gold >= WALL_WOOD_TILE_COST[0]) & (self.wood >= WALL_WOOD_TILE_COST[1])
        am[:, NA_BALLISTA] = (
            has_q & any_sp[:, NA_BALLISTA] & self.tech_ballista
            & (self.gold >= BALLISTA_SPEC[0]) & (self.wood >= BALLISTA_SPEC[1])
            & (self.workers_free >= BALLISTA_SPEC[5]) & (e_free >= e3)
        )

        # Non-spatial actions (13..19)
        e_cot_delta = self._round_energy(COTTAGE_ENERGY_NEED, em) - e1
        am[:, NA_UPG_COTTAGE] = (
            self.tech_cottage & (self.n_tents >= 1.0)
            & (self.gold >= UPG_TENT_TO_COTTAGE_GOLD) & (self.wood >= UPG_TENT_TO_COTTAGE_WOOD)
            & (f_free >= (COTTAGE_FOOD_NEED - TENT_FOOD_NEED)) & (e_free >= e_cot_delta)
        )
        res_idle = (self.n_ww >= 1.0) & (self.research_rem_h <= 0.0)
        am[:, NA_TECH_FARMS] = res_idle & (~self.tech_farms) & (self.gold >= ECON_TECH_COSTS[0])
        am[:, NA_TECH_COTTAGE] = res_idle & (~self.tech_cottage) & (self.gold >= ECON_TECH_COSTS[1])
        am[:, NA_TECH_BALLISTA] = res_idle & (~self.tech_ballista) & (self.gold >= DEF_TECH_COSTS[0])
        am[:, NA_TECH_MARKET] = res_idle & (~self.tech_market) & (self.gold >= TECH_MARKET_GOLD)
        am[:, NA_TRAIN_RANGER] = (
            (self.n_barracks >= 1.0) & (self.train_queued < 5)
            & (self.gold >= RANGER_GOLD_COST) & (self.wood >= RANGER_WOOD_COST) & (self.workers_free >= RANGER_WORKERS)
        )
        am[:, NA_WAIT] = True
        self._cached_action_mask = am

    def _build_obs(self) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor]:
        """Returns `(grid [B,24,48,48], econ [B,32], action_mask [B,20], spatial_masks [B,13,48,48])`."""
        B, S, dev = self.B, PATCH_SIZE, self.device
        exp_b, ctrl, live_zh = self._compute_fog_and_control()
        exp_f = exp_b.float()

        # Approved Day-0 pre-planning observability (1:1 with silent live `export_ai_map_snapshot`):
        # - Static terrain, resources, and chokepoint topology (`ch 0..6, 16`) are visible for pre-planning
        # - `ch 7` (`explored`) still marks real explored cells & build legality strictly requires `explored & energy`
        # - `ch 15` (`zh_vis`) shows exact live zombie heat where explored + blurred density prior in black fog
        zh_blur = F.avg_pool2d(live_zh.unsqueeze(1), kernel_size=5, stride=1, padding=2).squeeze(1)
        zh_vis = torch.where(exp_b, live_zh, zh_blur * 0.85)

        sm = self._cached_spatial_masks
        y_hf = torch.maximum(
            self._cached_y_hunter * sm[:, NA_HUNTER].float(),
            self._cached_y_fisher * sm[:, NA_FISHER].float(),
        ) / 20.0
        y_fm = (self._cached_y_farm * sm[:, NA_FARM].float()) / 64.0
        y_sw = (self._cached_y_saw * sm[:, NA_SAWMILL].float()) / 20.0
        y_qr = ((self._cached_y_qstone + self._cached_y_qiron) * sm[:, NA_QUARRY].float()) / 12.0
        h_aura = sm[:, NA_TENT].float() * (0.6 + 0.4 * self.market_aura.float())
        y_ts = self._cached_y_tesla * sm[:, NA_TESLA].float()

        grid = torch.stack(
            [
                self.static_earth.float(),
                self.static_grass.float(),
                self.static_water.float(),
                self.static_tree.float(),
                self.static_stone.float(),
                (self.static_iron | self.static_gold).float(),
                self.static_blocked.float(),
                exp_f,
                self.energy.float(),
                self.occ.float(),
                self.b_house.float(),
                self.b_prod.float(),
                torch.maximum(self.b_wall.float(), (self.tower_cov > 0.5).float() * 0.6),
                self.under_const_grid.float(),
                ctrl,
                zh_vis,
                self.choke_band,
                self.dist_center.unsqueeze(0).expand(B, S, S),
                y_hf.clamp(0.0, 1.5),
                y_fm.clamp(0.0, 1.5),
                y_sw.clamp(0.0, 1.5),
                y_qr.clamp(0.0, 1.5),
                h_aura,
                y_ts,
            ],
            dim=1,
        )  # [B, 24, 48, 48]

        f_free = self.food_supply - self.food_used
        e_free = self.energy_supply - self.energy_used
        net_gold = self.gold_income_8h - self.gold_upkeep_8h
        w1_eta = ((self.wave1_hour - self.hour) / 96.0).clamp(0.0, 1.5)
        w1_warn = ((self.wave1_hour - self.hour) <= 24.0) & (~self.wave1_done)
        econ = torch.stack(
            [
                (self.hour / MAX_HOURS).clamp(0.0, 1.0),
                (torch.remainder(self.hour, ECON_TICK_HOURS) / ECON_TICK_HOURS),
                (self.gold / 2000.0).clamp(0.0, 1.5),
                (self.wood / CC_BASE_STORAGE).clamp(0.0, 1.5),
                (self.stone / CC_BASE_STORAGE).clamp(0.0, 1.5),
                (self.iron / CC_BASE_STORAGE).clamp(0.0, 1.5),
                (net_gold / 800.0).clamp(-1.0, 2.5),
                (self.wood_prod_8h / 40.0).clamp(0.0, 2.0),
                (self.stone_prod_8h / 20.0).clamp(0.0, 2.0),
                (self.colonists / 400.0).clamp(0.0, 2.5),
                (self.workers_free / 30.0).clamp(-0.5, 2.0),
                (f_free / 40.0).clamp(-0.5, 2.0),
                (e_free / 40.0).clamp(-0.5, 2.0),
                (self.n_tents / 40.0).clamp(0.0, 2.0),
                (self.n_cottages / 20.0).clamp(0.0, 2.0),
                (self.n_hunters_fish / 10.0).clamp(0.0, 2.0),
                (self.n_farms / 6.0).clamp(0.0, 2.0),
                (self.n_sawmills / 4.0).clamp(0.0, 2.0),
                (self.n_quarries / 3.0).clamp(0.0, 2.0),
                (self.n_teslas / 10.0).clamp(0.0, 2.0),
                (self.n_mills / 6.0).clamp(0.0, 2.0),
                (self.n_ww >= 1.0).float(),
                (self.n_barracks / 2.0).clamp(0.0, 2.0),
                (self.n_markets >= 1.0).float(),
                self.tech_farms.float(),
                self.tech_cottage.float(),
                self.tech_ballista.float(),
                self.tech_market.float(),
                (self.rangers / 30.0).clamp(0.0, 2.0),
                (self.n_ballistas / 6.0).clamp(0.0, 2.0),
                torch.where(self.wave1_done, torch.zeros_like(w1_eta), w1_eta),
                torch.where(w1_warn, (self.wave1_dir.float() + 1.0) / 4.0, torch.zeros_like(w1_eta)),
            ],
            dim=1,
        )  # [B, 32]
        if self.use_flow_prior:
            grid = torch.cat([grid, self.flow_funnel], dim=1)          # [B, 28, 48, 48]
            econ = torch.cat([econ, self.outer_prior], dim=1)          # [B, 64]
        return grid, econ, self._cached_action_mask.clone(), sm.clone()

    def _stamp_building_start(
        self,
        bi: torch.Tensor,
        act: torch.Tensor,
        ay: torch.Tensor,
        ax: torch.Tensor,
    ) -> None:
        """Deducts exact vanilla upfront resources, stamps footprint & enqueues build_hours."""
        if bi.numel() == 0:
            return
        S, dev = PATCH_SIZE, self.device
        em = self.energy_mul[bi]

        # Check outbreak exposure BEFORE finalizing placement (exact vanilla black-fog / close-bite cascade!)
        exp_b, ctrl, live_zh = self._compute_fog_and_control()
        exp_f = exp_b[bi].float()
        zh_sub = live_zh[bi]
        ar = torch.arange(bi.numel(), device=dev)
        z_near_5 = F.max_pool2d(zh_sub.unsqueeze(1), 11, 1, 5).squeeze(1)[ar, ay, ax]
        z_near_2 = F.max_pool2d(zh_sub.unsqueeze(1), 5, 1, 2).squeeze(1)[ar, ay, ax]
        bf_z7 = F.max_pool2d((self.zombie_heat[bi] * (1.0 - exp_f)).unsqueeze(1), 15, 1, 7).squeeze(1)[ar, ay, ax]
        ok_ctrl = ctrl[bi, ay, ax]
        in_twr = self.tower_cov[bi, ay, ax] > 0.5
        is_civ = (act == NA_TENT) | (act == NA_HUNTER) | (act == NA_FISHER)
        is_econ = (act != NA_WALL) & (act != NA_BALLISTA) & (act != NA_TESLA)
        is_scaff = act != NA_WALL
        # Defended inner territory (`ok_ctrl >= 0.55`, behind patrolling Rangers) or Ballista coverage
        # is only vulnerable to direct close-range enemies (`z_near_2`), never sleeping zombies 7c away
        # in black fog beyond the guard ring. However:
        # - Placing ANY non-wall building (including Tesla/Ballista scaffolding) on uncleared close zombies
        #   (`z_near_2 >= 0.45`, or `>= 0.55` even under a Ballista's 2.6s reload) gets bitten!
        # - Exposed frontier builds (`~is_prot`) trigger full black-fog/straggler cascade!
        is_prot = (ok_ctrl >= 0.55) | in_twr
        bitten = (
            ((~in_twr) & (z_near_2 >= 0.45))
            | (is_scaff & in_twr & (z_near_2 >= 0.55))
            | (is_scaff & (~is_prot) & (z_near_5 >= 0.65))
            | (is_econ & (~is_prot) & is_civ & (z_near_5 >= 0.45))
            | (is_econ & (~is_prot) & (bf_z7 >= 0.45))
        )
        if bitten.any():
            bit_idx = bi[bitten]
            bit_y = ay[bitten]
            bit_x = ax[bitten]
            self.outbreak_count[bit_idx] += 1.0
            # Siren/Runner flood from bitten site: blocked only by terrain, completed walls, or Ballistas
            n_inf = int(bit_idx.numel())
            seed_m = torch.zeros((n_inf, S, S), dtype=torch.float32, device=dev)
            seed_m[torch.arange(n_inf, device=dev), bit_y, bit_x] = 1.0
            r_pass = (
                (~self.static_blocked[bit_idx]) & (~self.b_wall_done[bit_idx]) & (self.tower_cov[bit_idx] == 0)
            ).float()
            r_flood = seed_m
            for _ in range(32):
                nxt = (self._conv2d_same(r_flood, self.k_nbr4_self) > 0.5).float() * r_pass
                if torch.equal(nxt, r_flood):
                    break
                r_flood = nxt
            flood_m = r_flood > 0.5
            siren_mass = (
                F.avg_pool2d(live_zh[bit_idx].unsqueeze(1), 19, 1, 9).squeeze(1)[
                    torch.arange(n_inf, device=dev), bit_y, bit_x
                ]
                * 361.0
            )
            # Army defense resistance scales naturally with real trained Rangers + Soldier + Ballistas
            army_res = self.rangers[bit_idx] * 1.0 + self.soldiers[bit_idx] * 2.2 + self.n_ballistas[bit_idx] * 6.0
            # Uncovered CC OR uncovered housing block reached by Runner flood triggers colony cascade
            vuln_core = (self.cc_core_mask.unsqueeze(0) | self.b_house[bit_idx]) & (self.tower_cov[bit_idx] == 0)
            cc_reached = (flood_m & vuln_core).any(dim=(-2, -1))
            # Unarmed / small-army colony collapses under dense siren wave or house chain infection!
            overwhelmed = cc_reached & ((siren_mass >= (8.0 + 0.8 * army_res)) | ((self.n_tents[bit_idx] >= 3.0) & (army_res < 11.0)))
            self.cc_dead[bit_idx[overwhelmed]] = True

            # Exact vanilla upfront resource loss: player already paid upfront Gold/Wood/Stone on placement
            # before zombies ate the construction scaffolding (workers/energy free up upon destruction).
            bit_act = act[bitten]
            for a_t, gc, wc, sc in (
                (NA_TENT, TENT_GOLD_COST, 0.0, 0.0),
                (NA_HUNTER, HUNTER_COST[0], 0.0, 0.0),
                (NA_FISHER, HUNTER_COST[0], 0.0, 0.0),
                (NA_FARM, FARM_COST[0], FARM_COST[1], 0.0),
                (NA_SAWMILL, SAWMILL_COST[0], 0.0, 0.0),
                (NA_QUARRY, QUARRY_STONE_COST[0], QUARRY_STONE_COST[1], 0.0),
                (NA_TESLA, TESLA_TOWER_COST[0], TESLA_TOWER_COST[1], 0.0),
                (NA_MILL, MILL_COST[0], MILL_COST[1], 0.0),
                (NA_WORKSHOP, WOOD_WORKSHOP_SPEC[0], WOOD_WORKSHOP_SPEC[1], 0.0),
                (NA_BARRACKS, BARRACKS_SPEC[0], BARRACKS_SPEC[1], BARRACKS_SPEC[2]),
                (NA_MARKET, MARKET_SPEC[0], MARKET_SPEC[1], MARKET_SPEC[2]),
                (NA_WALL, WALL_WOOD_TILE_COST[0], WALL_WOOD_TILE_COST[1], 0.0),
                (NA_BALLISTA, BALLISTA_SPEC[0], BALLISTA_SPEC[1], 0.0),
            ):
                mb = bit_act == a_t
                if mb.any():
                    sb = bit_idx[mb]
                    if gc > 0.0:
                        self.gold[sb] = (self.gold[sb] - gc).clamp(min=0.0)
                    if wc > 0.0:
                        self.wood[sb] = (self.wood[sb] - wc).clamp(min=0.0)
                    if sc > 0.0:
                        self.stone[sb] = (self.stone[sb] - sc).clamp(min=0.0)

        # Destroyed/bitten construction sites are lost to zombies (do NOT award completed building/colonists!)
        surv_b = ~bitten
        if not surv_b.any():
            return
        bi = bi[surv_b]
        act = act[surv_b]
        ay = ay[surv_b]
        ax = ax[surv_b]
        em = em[surv_b]
        ar = torch.arange(bi.numel(), device=dev)

        # Deduct upfront costs, stamp footprint, claim exclusive activity areas, enqueue completion
        imp = torch.zeros((bi.numel(), S, S), dtype=torch.float32, device=dev)
        imp[ar, ay, ax] = 1.0
        free_q_slot = (~self.q_active[bi]).float().argmax(dim=1)

        for a_type in range(NUM_SPATIAL_ACTIONS):
            m = act == a_type
            if not m.any():
                continue
            sub_b = bi[m]
            sub_y = ay[m]
            sub_x = ax[m]
            sub_imp = imp[m]
            sub_q = free_q_slot[m]
            sub_em = em[m]
            fp_s = NA_FOOTPRINT[a_type]
            fp = self._conv2d_same(sub_imp, self.fp_stamp_ker[fp_s]) > 0.5
            self.occ[sub_b] |= fp
            self.under_const_grid[sub_b] |= fp
            if not NA_IGNORE_MARGIN[a_type]:
                self.occ_non_ign[sub_b] |= fp
                if NA_MARGIN[a_type] >= 1:
                    self.occ_margin1[sub_b] |= fp

            y1 = torch.zeros(sub_b.numel(), dtype=torch.float32, device=dev)
            y2 = torch.zeros(sub_b.numel(), dtype=torch.float32, device=dev)
            bh = 8.0

            if a_type == NA_TENT:
                self.gold[sub_b] -= TENT_GOLD_COST
                self.food_used[sub_b] += TENT_FOOD_NEED
                self.energy_used[sub_b] += self._round_energy(TENT_ENERGY_NEED, sub_em)
                self.b_house[sub_b] |= fp
                self.house_centers[sub_b, sub_y, sub_x] = True
                bh = TENT_BUILD_HOURS
            elif a_type == NA_HUNTER:
                self.gold[sub_b] -= HUNTER_COST[0]
                self.energy_used[sub_b] += self._round_energy(1.0, sub_em)
                self.b_prod[sub_b] |= fp
                self.claimed_hunter[sub_b] |= self._conv2d_same(sub_imp, self.k_hunter) > 0.5
                y1 = self._cached_y_hunter[sub_b, sub_y, sub_x]
                bh = HUNTER_BUILD_HOURS
            elif a_type == NA_FISHER:
                self.gold[sub_b] -= HUNTER_COST[0]
                self.energy_used[sub_b] += self._round_energy(1.0, sub_em)
                self.b_prod[sub_b] |= fp
                self.claimed_hunter[sub_b] |= self._conv2d_same(sub_imp, self.k_hunter) > 0.5
                y1 = self._cached_y_fisher[sub_b, sub_y, sub_x]
                bh = HUNTER_BUILD_HOURS
            elif a_type == NA_FARM:
                self.gold[sub_b] -= FARM_COST[0]
                self.wood[sub_b] -= FARM_COST[1]
                self.energy_used[sub_b] += self._round_energy(4.0, sub_em)
                self.b_prod[sub_b] |= fp
                self.claimed_farm[sub_b] |= self._conv2d_same(sub_imp, self.k_farm_stamp) > 0.5
                y1 = self._cached_y_farm[sub_b, sub_y, sub_x]
                bh = FARM_BUILD_HOURS
            elif a_type == NA_SAWMILL:
                self.gold[sub_b] -= SAWMILL_COST[0]
                self.workers_free[sub_b] -= 4.0
                self.energy_used[sub_b] += self._round_energy(4.0, sub_em)
                self.b_prod[sub_b] |= fp
                self.claimed_wood[sub_b] |= self._conv2d_same(sub_imp, self.k_sawmill_stamp) > 0.5
                y1 = self._cached_y_saw[sub_b, sub_y, sub_x]
                bh = SAWMILL_BUILD_HOURS
            elif a_type == NA_QUARRY:
                self.gold[sub_b] -= QUARRY_STONE_COST[0]
                self.wood[sub_b] -= QUARRY_STONE_COST[1]
                self.workers_free[sub_b] -= 4.0
                self.energy_used[sub_b] += self._round_energy(4.0, sub_em)
                self.b_prod[sub_b] |= fp
                y1 = self._cached_y_qstone[sub_b, sub_y, sub_x]
                y2 = self._cached_y_qiron[sub_b, sub_y, sub_x]
                bh = QUARRY_BUILD_HOURS
            elif a_type == NA_TESLA:
                self.gold[sub_b] -= TESLA_TOWER_COST[0]
                self.wood[sub_b] -= TESLA_TOWER_COST[1]
                self.workers_free[sub_b] -= 1.0
                self.tesla_centers[sub_b, sub_y, sub_x] = True
                bh = TESLA_BUILD_HOURS
            elif a_type == NA_MILL:
                self.gold[sub_b] -= MILL_COST[0]
                self.wood[sub_b] -= MILL_COST[1]
                self.workers_free[sub_b] -= 4.0
                self.b_prod[sub_b] |= fp
                self.mill_centers[sub_b, sub_y, sub_x] = True
                bh = MILL_BUILD_HOURS
            elif a_type == NA_WORKSHOP:
                self.gold[sub_b] -= WOOD_WORKSHOP_SPEC[0]
                self.wood[sub_b] -= WOOD_WORKSHOP_SPEC[1]
                self.workers_free[sub_b] -= WOOD_WORKSHOP_SPEC[5]
                self.energy_used[sub_b] += self._round_energy(WOOD_WORKSHOP_SPEC[6], sub_em)
                self.b_prod[sub_b] |= fp
                self.n_ww_pend[sub_b] += 1.0
                bh = WOOD_WORKSHOP_SPEC[8]
            elif a_type == NA_BARRACKS:
                self.gold[sub_b] -= BARRACKS_SPEC[0]
                self.wood[sub_b] -= BARRACKS_SPEC[1]
                self.stone[sub_b] -= BARRACKS_SPEC[2]
                self.workers_free[sub_b] -= BARRACKS_SPEC[5]
                self.energy_used[sub_b] += self._round_energy(BARRACKS_SPEC[6], sub_em)
                self.b_prod[sub_b] |= fp
                bh = BARRACKS_SPEC[8]
            elif a_type == NA_MARKET:
                self.gold[sub_b] -= MARKET_SPEC[0]
                self.wood[sub_b] -= MARKET_SPEC[1]
                self.stone[sub_b] -= MARKET_SPEC[2]
                self.workers_free[sub_b] -= MARKET_SPEC[5]
                self.energy_used[sub_b] += self._round_energy(MARKET_SPEC[6], sub_em)
                self.b_prod[sub_b] |= fp
                self.mkt_centers[sub_b, sub_y, sub_x] = True
                self.n_markets_pend[sub_b] += 1.0
                bh = MARKET_SPEC[8]
            elif a_type == NA_WALL:
                self.gold[sub_b] -= WALL_WOOD_TILE_COST[0]
                self.wood[sub_b] -= WALL_WOOD_TILE_COST[1]
                self.b_wall[sub_b] |= fp
                bh = WALL_BUILD_HOURS
            elif a_type == NA_BALLISTA:
                self.gold[sub_b] -= BALLISTA_SPEC[0]
                self.wood[sub_b] -= BALLISTA_SPEC[1]
                self.workers_free[sub_b] -= BALLISTA_SPEC[5]
                self.energy_used[sub_b] += self._round_energy(BALLISTA_SPEC[6], sub_em)
                bh = BALLISTA_SPEC[8]

            self.q_active[sub_b, sub_q] = True
            self.q_type[sub_b, sub_q] = a_type
            self.q_y[sub_b, sub_q] = sub_y
            self.q_x[sub_b, sub_q] = sub_x
            self.q_rem_h[sub_b, sub_q] = bh
            self.q_yield[sub_b, sub_q] = y1
            self.q_yield2[sub_b, sub_q] = y2

    def _advance_constructions_and_queues(self, dt_h: float) -> None:
        """Advances build queues, WoodWorkshop research, Barracks training, and army clearing by `dt_h` hours."""
        B, S, dev = self.B, PATCH_SIZE, self.device
        # 1. Construction completions
        self.q_rem_h = torch.where(self.q_active, self.q_rem_h - dt_h, self.q_rem_h)
        fin = self.q_active & (self.q_rem_h <= 1e-4)
        if fin.any():
            fin_b, fin_q = torch.nonzero(fin, as_tuple=True)
            fin_t = self.q_type[fin_b, fin_q]
            fin_y = self.q_y[fin_b, fin_q]
            fin_x = self.q_x[fin_b, fin_q]
            fin_y1 = self.q_yield[fin_b, fin_q]
            fin_y2 = self.q_yield2[fin_b, fin_q]
            self.q_active[fin_b, fin_q] = False

            ar = torch.arange(fin_b.numel(), device=dev)
            imp = torch.zeros((fin_b.numel(), S, S), dtype=torch.float32, device=dev)
            imp[ar, fin_y, fin_x] = 1.0

            for a_type in range(NUM_SPATIAL_ACTIONS):
                m = fin_t == a_type
                if not m.any():
                    continue
                sb = fin_b[m]
                sy = fin_y[m]
                sx = fin_x[m]
                sy1 = fin_y1[m]
                sy2 = fin_y2[m]
                simp = imp[m]
                fp = self._conv2d_same(simp, self.fp_stamp_ker[NA_FOOTPRINT[a_type]]) > 0.5
                self.under_const_grid[sb] &= ~fp

                # Accumulate scalar updates safely with index_add_ (multiple buildings may finish in same env!)
                ones = torch.ones_like(sy1)
                if a_type == NA_TENT:
                    self.n_tents.index_add_(0, sb, ones)
                    self.colonists.index_add_(0, sb, ones * TENT_COLONISTS)
                    self.workers_free.index_add_(0, sb, ones * TENT_WORKERS)
                    self.gold_income_8h.index_add_(0, sb, ones * TENT_GOLD_8H)
                    # Market `-20%` food refund if completed inside existing Market aura (exact whole-2x2 containment)
                    in_mkt = (self._conv2d_same(self.market_aura[sb].float(), self.fp_ker[2])[torch.arange(sb.numel(), device=dev), sy, sx] >= 3.5).float()
                    self.food_used.index_add_(0, sb, -in_mkt * (TENT_FOOD_NEED * 0.20))
                elif a_type == NA_HUNTER:
                    self.n_hunters_fish.index_add_(0, sb, ones)
                    self.colonists.index_add_(0, sb, ones * HUNTER_COLONISTS)
                    self.food_supply.index_add_(0, sb, sy1)
                    self.gold_upkeep_8h.index_add_(0, sb, ones * HUNTER_GOLD_UPKEEP)
                    self.prod_food_map[sb, sy, sx] += sy1
                elif a_type == NA_FISHER:
                    self.n_hunters_fish.index_add_(0, sb, ones)
                    self.colonists.index_add_(0, sb, ones * FISHERMAN_COLONISTS)
                    self.food_supply.index_add_(0, sb, sy1)
                    self.gold_upkeep_8h.index_add_(0, sb, ones * HUNTER_GOLD_UPKEEP)
                    self.prod_food_map[sb, sy, sx] += sy1
                elif a_type == NA_FARM:
                    self.n_farms.index_add_(0, sb, ones)
                    self.colonists.index_add_(0, sb, ones * FARM_COLONISTS)
                    self.food_supply.index_add_(0, sb, sy1)
                    self.gold_upkeep_8h.index_add_(0, sb, ones * FARM_GOLD_UPKEEP)
                    self.prod_food_map[sb, sy, sx] += sy1
                elif a_type == NA_SAWMILL:
                    self.n_sawmills.index_add_(0, sb, ones)
                    self.wood_prod_8h.index_add_(0, sb, sy1)
                    self.gold_upkeep_8h.index_add_(0, sb, ones * SAWMILL_GOLD_UPKEEP)
                    self.prod_wood_map[sb, sy, sx] += sy1
                elif a_type == NA_QUARRY:
                    self.n_quarries.index_add_(0, sb, ones)
                    self.stone_prod_8h.index_add_(0, sb, sy1)
                    self.iron_prod_8h.index_add_(0, sb, sy2)
                    self.gold_upkeep_8h.index_add_(0, sb, ones * QUARRY_GOLD_UPKEEP)
                    self.prod_stone_map[sb, sy, sx] += sy1
                elif a_type == NA_TESLA:
                    self.n_teslas.index_add_(0, sb, ones)
                    self.gold_upkeep_8h.index_add_(0, sb, ones * TESLA_GOLD_UPKEEP)
                    new_e = self._conv2d_same(simp, self.k_tesla_pow) > 0.5
                    for k_i in range(sb.numel()):
                        self.energy[sb[k_i]] |= new_e[k_i]
                elif a_type == NA_MILL:
                    self.n_mills.index_add_(0, sb, ones)
                    self.energy_supply.index_add_(0, sb, ones * 30.0)
                    self.gold_upkeep_8h.index_add_(0, sb, ones * MILL_GOLD_UPKEEP)
                elif a_type == NA_WORKSHOP:
                    self.n_ww.index_add_(0, sb, ones)
                    self.n_ww_pend.index_add_(0, sb, -ones)
                    self.gold_upkeep_8h.index_add_(0, sb, ones * WOOD_WORKSHOP_SPEC[7])
                elif a_type == NA_BARRACKS:
                    self.n_barracks.index_add_(0, sb, ones)
                    self.gold_upkeep_8h.index_add_(0, sb, ones * BARRACKS_SPEC[7])
                elif a_type == NA_MARKET:
                    self.n_markets.index_add_(0, sb, ones)
                    self.n_markets_pend.index_add_(0, sb, -ones)
                    self.gold_upkeep_8h.index_add_(0, sb, ones * MARKET_SPEC[7])
                    new_a = self._conv2d_same(simp, self.k_aura_mkt) > 0.5
                    for k_i in range(sb.numel()):
                        eb = int(sb[k_i].item())
                        fresh = new_a[k_i] & (~self.market_aura[eb])
                        self.market_aura[eb] |= new_a[k_i]
                        # Retroactive `-20%` food savings on existing houses inside Market aura
                        h_cov = self.house_centers[eb] & fresh
                        c_cov = self.cottage_centers[eb] & fresh
                        n_hc = float(h_cov.float().sum().item())
                        n_cc = float(c_cov.float().sum().item())
                        self.food_used[eb] -= n_hc * (TENT_FOOD_NEED * 0.20) + n_cc * ((COTTAGE_FOOD_NEED - TENT_FOOD_NEED) * 0.20)
                elif a_type == NA_WALL:
                    self.n_walls_done.index_add_(0, sb, ones)
                    self.b_wall_done[sb, sy, sx] = True
                elif a_type == NA_BALLISTA:
                    self.n_ballistas.index_add_(0, sb, ones)
                    self.gold_upkeep_8h.index_add_(0, sb, ones * BALLISTA_SPEC[7])
                    self.bal_centers[sb, sy, sx] = True
                    cov = self._conv2d_same(simp, self.k_tower_stamp) > 0.5
                    for k_i in range(sb.numel()):
                        self.tower_cov[sb[k_i]] += cov[k_i].float()

        # 2. WoodWorkshop Research completion
        r_act = self.research_rem_h > 0.0
        self.research_rem_h = torch.where(r_act, (self.research_rem_h - dt_h).clamp(min=0.0), self.research_rem_h)
        r_fin = r_act & (self.research_rem_h <= 1e-4)
        if r_fin.any():
            self.tech_farms |= r_fin & (self.research_cur == NA_TECH_FARMS)
            self.tech_cottage |= r_fin & (self.research_cur == NA_TECH_COTTAGE)
            self.tech_ballista |= r_fin & (self.research_cur == NA_TECH_BALLISTA)
            self.tech_market |= r_fin & (self.research_cur == NA_TECH_MARKET)
            self.research_cur = torch.where(r_fin, torch.full_like(self.research_cur, -1), self.research_cur)

        # 3. Barracks Ranger training queue (scaled by Barracks count)
        t_act = self.train_queued > 0
        if t_act.any():
            rate = self.n_barracks.clamp(min=1.0)
            self.train_rem_h = torch.where(t_act, self.train_rem_h - dt_h * rate, self.train_rem_h)
            t_fin = t_act & (self.train_rem_h <= 1e-4)
            if t_fin.any():
                self.rangers[t_fin] += 1.0
                self.gold_upkeep_8h[t_fin] += RANGER_GOLD_UPKEEP
                self.train_queued[t_fin] -= 1
                more = t_fin & (self.train_queued > 0)
                self.train_rem_h[more] += UNIT_RANGER_TRAIN_H
                self.train_rem_h[t_fin & (~more)] = 0.0

        # 4. Army perimeter clearing & fog expansion (pure physics: Rangers + Soldier push perimeter outward
        #    proportionally to firepower / local zombie density!)
        army_dps = self.rangers * 1.0 + self.soldiers * 1.8
        ring_m = (self.rr_center.unsqueeze(0) >= (self.clear_radius.view(-1, 1, 1) - 1.5)) & (
            self.rr_center.unsqueeze(0) <= (self.clear_radius.view(-1, 1, 1) + 4.0)
        )
        ring_z = (self.zombie_heat * ring_m.float()).sum(dim=(-2, -1)) / ring_m.float().sum(dim=(-2, -1)).clamp(min=1.0)
        # Harder difficulty & denser carpet slow clearing proportionally; equilibrium clearing radius
        # is governed purely by MOBILE army firepower (stationary Ballistas defend locally but cannot
        # march into black fog to clear territory — expanding outward requires training Rangers!).
        army_cap_r = (
            12.2
            + 0.60 * (self.rangers - 4.0).clamp(min=0.0)
            - 1.00 * self.difficulty
        ).clamp(10.8, 25.0)
        d_clr = (0.012 * army_dps * dt_h) / (0.35 + 1.8 * ring_z * self.difficulty)
        self.clear_radius = torch.minimum(self.clear_radius + d_clr, army_cap_r).clamp(10.5, 25.0)
        self.explored_radius = torch.maximum(self.explored_radius, (self.clear_radius + 5.5).clamp(16.0, 29.0))

    def _eval_corridor_defense(self, env_idx: torch.Tensor, dirs: torch.Tensor) -> torch.Tensor:
        """Pure-physics corridor defense power for a cardinal attack direction.

        - Counts exact completed Ballistas whose `r=9` firing range covers the approach corridor
          (fixing the prior `area/90` triple-counting bug where 1 Ballista disk = 254 cells -> 2.8x!).
        - Walls amplify real defender firing time (`1 + 0.045 * min(walls_q, 10)` up to `1.45x`)
          instead of dealing phantom DPS with zero defenders!
        """
        q_masks = self.quad_dir_mask[dirs]  # [K, 48, 48]
        if self.use_flow_prior:
            f_corridor = self.flow_funnel[env_idx, dirs] >= 0.25  # [K, 48, 48]
            has_f = f_corridor.sum(dim=(-2, -1)) >= 16
            q_masks = torch.where(has_f.view(-1, 1, 1), f_corridor, q_masks)
        walls_q = (self.b_wall_done[env_idx] & q_masks).float().sum(dim=(-2, -1))
        bal_reach_q = self._conv2d_same(q_masks.float(), self.k_tower_rng) > 0.5
        exact_bal_q = (self.bal_centers[env_idx] & bal_reach_q).float().sum(dim=(-2, -1))
        cov_bal_q = ((self.tower_cov[env_idx] > 0.5) & q_masks).float().sum(dim=(-2, -1)) / 254.0
        n_bal_q = torch.maximum(exact_bal_q, cov_bal_q).clamp(0.0, 3.0)
        # Truthful vanilla 400 HP WoodWall stall multiplier (up to 1.16x with 8 walls; prevents 80-wall wood drain!)
        wall_mult = 1.0 + 0.020 * walls_q.clamp(0.0, 8.0)
        return (
            self.rangers[env_idx] * 1.15
            + self.soldiers[env_idx] * 2.5
            + n_bal_q * 10.5
        ) * wall_mult

    def step(
        self,
        action_types: torch.Tensor,
        tile_indices: torch.Tensor,
    ) -> Tuple[Tuple[torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor], torch.Tensor, torch.Tensor, Dict[str, torch.Tensor]]:
        """Executes joint `(action_type [B] in 0..19, tile_idx [B] in 0..2303)` and advances `STEP_HOURS = 2.0h`."""
        B, S, dev = self.B, PATCH_SIZE, self.device
        act = action_types.long()
        tile = tile_indices.long().clamp(0, S * S - 1)
        ay = tile // S
        ax = tile % S
        b_ar = torch.arange(B, device=dev)

        # Validate legality cleanly (fallback to Wait if caller passed illegal action)
        legal_a = self._cached_action_mask[b_ar, act]
        is_sp = act < NUM_SPATIAL_ACTIONS
        legal_t = torch.where(
            is_sp,
            self._cached_spatial_masks[b_ar, act.clamp(0, NUM_SPATIAL_ACTIONS - 1), ay, ax],
            torch.ones(B, dtype=torch.bool, device=dev),
        )
        valid = legal_a & legal_t
        eff_act = torch.where(valid, act, torch.full_like(act, NA_WAIT))

        # 1. Apply Spatial Build Action
        sp_m = eff_act < NUM_SPATIAL_ACTIONS
        if sp_m.any():
            self._stamp_building_start(b_ar[sp_m], eff_act[sp_m], ay[sp_m], ax[sp_m])

        # 2. Apply Non-Spatial Actions (13..18)
        upg_m = eff_act == NA_UPG_COTTAGE
        if upg_m.any():
            em_u = self.energy_mul[upg_m]
            self.gold[upg_m] -= UPG_TENT_TO_COTTAGE_GOLD
            self.wood[upg_m] -= UPG_TENT_TO_COTTAGE_WOOD
            self.n_tents[upg_m] -= 1.0
            self.n_cottages[upg_m] += 1.0
            self.colonists[upg_m] += (COTTAGE_COLONISTS - TENT_COLONISTS)
            self.workers_free[upg_m] += (COTTAGE_WORKERS - TENT_WORKERS)
            self.gold_income_8h[upg_m] += (COTTAGE_GOLD_8H - TENT_GOLD_8H)
            f_delta = COTTAGE_FOOD_NEED - TENT_FOOD_NEED
            has_m = (self.n_markets[upg_m] >= 1.0).float()
            self.food_used[upg_m] += f_delta * (1.0 - 0.16 * has_m)
            self.energy_used[upg_m] += self._round_energy(COTTAGE_ENERGY_NEED, em_u) - self._round_energy(TENT_ENERGY_NEED, em_u)
            for eb in torch.nonzero(upg_m, as_tuple=False).squeeze(-1).tolist():
                cand_t = self.house_centers[eb] & (~self.cottage_centers[eb])
                if cand_t.any():
                    flat_i = int(cand_t.view(-1).float().argmax().item())
                    self.cottage_centers[eb, flat_i // S, flat_i % S] = True

        for r_act_id, r_cost in (
            (NA_TECH_FARMS, ECON_TECH_COSTS[0]),
            (NA_TECH_COTTAGE, ECON_TECH_COSTS[1]),
            (NA_TECH_BALLISTA, DEF_TECH_COSTS[0]),
            (NA_TECH_MARKET, TECH_MARKET_GOLD),
        ):
            rm = eff_act == r_act_id
            if rm.any():
                self.gold[rm] -= r_cost
                self.research_rem_h[rm] = TECH_RESEARCH_HOURS
                self.research_cur[rm] = r_act_id

        tr_m = eff_act == NA_TRAIN_RANGER
        if tr_m.any():
            self.gold[tr_m] -= RANGER_GOLD_COST
            self.wood[tr_m] = (self.wood[tr_m] - RANGER_WOOD_COST).clamp(min=0.0)
            self.workers_free[tr_m] -= RANGER_WORKERS
            was_idle = tr_m & (self.train_queued == 0)
            self.train_queued[tr_m] += 1
            self.train_rem_h[was_idle] = UNIT_RANGER_TRAIN_H

        # 3. Advance clock by `STEP_HOURS = 2.0h`
        prev_h = self.hour.clone()
        self.hour += STEP_HOURS
        self.step_idx += 1
        self._advance_constructions_and_queues(STEP_HOURS)

        # 4. Exact Vanilla 8.0h Economy Settlement Tick (every 4 steps)
        econ_tick = torch.floor(self.hour / ECON_TICK_HOURS) > torch.floor(prev_h / ECON_TICK_HOURS)
        if econ_tick.any():
            et = econ_tick
            net_g = self.gold_income_8h[et] - self.gold_upkeep_8h[et]
            cap_r = CC_BASE_STORAGE
            cap_g = CC_BASE_STORAGE * GOLD_PER_STORAGE
            has_mkt = self.n_markets[et] >= 1.0
            new_w = self.wood[et] + self.wood_prod_8h[et]
            new_s = self.stone[et] + self.stone_prod_8h[et]
            new_i = self.iron[et] + self.iron_prod_8h[et]
            ov_w = (new_w - cap_r).clamp(min=0.0)
            ov_s = (new_s - cap_r).clamp(min=0.0)
            ov_i = (new_i - cap_r).clamp(min=0.0)
            sell_g = torch.where(
                has_mkt,
                ov_w * MARKET_SELL_RATES[0] + ov_s * MARKET_SELL_RATES[1] + ov_i * MARKET_SELL_RATES[2],
                torch.zeros_like(ov_w),
            )
            self.wood[et] = new_w.clamp(0.0, cap_r)
            self.stone[et] = new_s.clamp(0.0, cap_r)
            self.iron[et] = new_i.clamp(0.0, cap_r)
            self.gold[et] = (self.gold[et] + net_g + sell_g).clamp(-1000.0, cap_g)

        # 5. Wave 1 Resolution (`Day 10.5..12.0`, announced 24h early) + Day 14.0..15.0 Cross-Flank Raid
        w1_trig = (~self.wave1_done) & (~self.cc_dead) & (self.hour >= self.wave1_hour)
        w1_just_won = torch.zeros(B, dtype=torch.bool, device=dev)
        if w1_trig.any():
            wi = torch.nonzero(w1_trig, as_tuple=False).squeeze(-1)
            self.wave1_done[wi] = True
            # Vanilla Wave 1 power scaled across difficulty slider [0.0..1.0]:
            # diff=0.90 (800% eval): req=27.6 (~18R+walls OR 1 Ballista + 6-8R + walls OR 2 Ballistas + walls)
            # diff=1.00 (900% eval): req=30.0 (~20R+walls OR 1 Ballista + 10R + walls OR 2 Ballistas + walls)
            wave_req = 6.0 + 24.0 * self.difficulty[wi]
            def_pow = self._eval_corridor_defense(wi, self.wave1_dir[wi])
            held = def_pow >= wave_req
            self.wave1_survived[wi[held]] = True
            w1_just_won[wi[held]] = True
            self.cc_dead[wi[~held]] = True

        # Unannounced Day 14.0..15.0 cross-flank assault from a DIFFERENT cardinal direction (`raid2_dir != wave1_dir`):
        # mirrors real 800/900% post-Wave-1 multi-flank Runner/Executive pressure (mobile Rangers defend ALL flanks!).
        r2_trig = (~self.raid2_done) & (~self.cc_dead) & (self.hour >= self.raid2_hour)
        r2_just_won = torch.zeros(B, dtype=torch.bool, device=dev)
        if r2_trig.any():
            ri = torch.nonzero(r2_trig, as_tuple=False).squeeze(-1)
            self.raid2_done[ri] = True
            raid2_req = 5.0 + 18.0 * self.difficulty[ri]
            def_pow2 = self._eval_corridor_defense(ri, self.raid2_dir[ri])
            held2 = def_pow2 >= raid2_req
            self.raid2_survived[ri[held2]] = True
            r2_just_won[ri[held2]] = True
            self.cc_dead[ri[~held2]] = True

        # 6. 100% Pure-Outcome Reward (telescoping colonist growth + Wave 1 / Raid 2 hold + Day-16 prosperity - CC death)
        time_up = self.hour >= MAX_HOURS - 1e-4
        dones = self.cc_dead | time_up

        delta_pop = (self.colonists - self.prev_colonists).clamp(-50.0, 50.0)
        self.prev_colonists = self.colonists.clone()
        rewards = (
            0.02 * delta_pop
            + torch.where(w1_just_won, torch.full((B,), 8.0, device=dev), torch.zeros(B, device=dev))
            + torch.where(r2_just_won, torch.full((B,), 4.0, device=dev), torch.zeros(B, device=dev))
        )

        if dones.any():
            surv_frac = (self.hour / MAX_HOURS).clamp(0.0, 1.0)
            # Early CC collapse terminal penalty
            death_pen = torch.where(self.cc_dead, -10.0 * (1.0 - 0.5 * surv_frac), torch.zeros(B, device=dev))
            # Day-16 surviving colony pure macroeconomic & combined-arms outcome
            alive_end = time_up & (~self.cc_dead)
            net_g_end = (self.gold_income_8h - self.gold_upkeep_8h).clamp(min=0.0)
            end_score = (
                14.0 * torch.log1p(self.colonists / 100.0)
                + 6.0 * torch.log1p(net_g_end / 300.0)
                + 3.5 * torch.log1p(self.wood_prod_8h / 20.0)
                + 4.5 * torch.log1p(self.stone_prod_8h / 8.0)
                + 7.0 * torch.log1p((self.rangers + 2.0 * self.soldiers) / 15.0)
                + 3.0 * torch.log1p(self.n_ballistas / 3.0)
            )
            rewards = rewards + death_pen + torch.where(alive_end, end_score, torch.zeros(B, device=dev))

        info = {
            "survived_day16": (time_up & (~self.cc_dead)).float(),
            "wave1_survived": self.wave1_survived.float(),
            "raid2_survived": self.raid2_survived.float(),
            "final_day": self.hour / 24.0,
            "colonists": self.colonists.clone(),
            "net_gold_8h": (self.gold_income_8h - self.gold_upkeep_8h).clone(),
            "wood_prod_8h": self.wood_prod_8h.clone(),
            "stone_prod_8h": self.stone_prod_8h.clone(),
            "rangers": self.rangers.clone(),
            "ballistas": self.n_ballistas.clone(),
            "outbreaks": self.outbreak_count.clone(),
        }

        if dones.any():
            self.reset(env_mask=dones)
        else:
            self._refresh_masks_and_yields()
        return self._build_obs(), rewards, dones, info


def random_native_early_policy(
    grid: torch.Tensor,
    econ: torch.Tensor,
    action_mask: torch.Tensor,
    spatial_masks: torch.Tensor,
) -> Tuple[torch.Tensor, torch.Tensor]:
    """Uniform random legal baseline for sanity benchmarking."""
    B = action_mask.shape[0]
    dev = action_mask.device
    a_probs = action_mask.float()
    a_probs = a_probs / a_probs.sum(dim=-1, keepdim=True).clamp(min=1.0)
    act = torch.multinomial(a_probs, 1).squeeze(-1)
    tiles = torch.zeros(B, dtype=torch.long, device=dev)
    b_ar = torch.arange(B, device=dev)
    sp = act < NUM_SPATIAL_ACTIONS
    if sp.any():
        sm = spatial_masks[b_ar[sp], act[sp]].view(-1, PATCH_SIZE * PATCH_SIZE).float()
        sm = sm / sm.sum(dim=-1, keepdim=True).clamp(min=1.0)
        tiles[sp] = torch.multinomial(sm, 1).squeeze(-1)
    return act, tiles
