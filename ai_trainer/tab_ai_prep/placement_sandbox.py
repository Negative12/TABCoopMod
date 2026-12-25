"""GPU-vectorized 2D pure-outcome building placement & defense sandbox on real `48x48` maps.

Implements 1:1 vanilla `They Are Billions v1.0.14.29` spatial geometry rules:
- 14 economy/functional categories routed to `EconHead` + 2 defense categories (`Wall`, `Tower`)
  routed to `DefenseHead` via a shared `choke_band` channel (zero hardcoded forbidden zones).
- Exact footprints (`1x1`, `2x2`, `3x3`, `5x5` CC), Tesla (`r=11`) & CC (`r=14`) energy grids,
  vanilla housing block street-access rule (no 3-row solid sealing), per-type exclusion radii
  (`Hunter r=6`, `Sawmill r=5`, `Mill r=6`, `Tesla r=4`, `Market/Bank/WareHouse r=8`),
  Farm tilled-plot claiming (`grass +2`, `earth +1`, cap `64`), Quarry adjacent ore yields,
  Market (`r=13`, `-20%` food), Bank (`r=13`, `+30%` gold), WareHouse (`r=13`, `+20%` prod),
  and Defense Tower (`r=8.5`) crossfire coverage over `choke_band` + `zombie_heat`.
- Full D4 8-fold symmetry augmentation (including exact permutation of the 8-dir outer summary).
- 100% pure-outcome rewards (no hand-crafted aesthetic layout scoring).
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
from .placement_dataset import PATCH_SIZE

# --- Building Categories (0..13 = EconHead, 14..15 = DefenseHead) ---
B_HOUSE = 0
B_HUNTER = 1
B_FARM = 2
B_SAWMILL = 3
B_QUARRY_STONE = 4
B_QUARRY_IRON = 5
B_OIL = 6
B_TESLA = 7
B_MILL = 8
B_WORKSHOP = 9
B_BARRACKS = 10
B_MARKET = 11
B_BANK = 12
B_WAREHOUSE = 13
B_WALL = 14
B_TOWER = 15

NUM_ECON_TYPES = 14
NUM_BLDG_TYPES = 16

BLDG_NAMES: Tuple[str, ...] = (
    "House", "Hunter", "Farm", "Sawmill", "QuarryStone", "QuarryIron", "OilPlatform",
    "TeslaTower", "Mill", "Workshop", "Barracks", "Market", "Bank", "WareHouse",
    "Wall", "Tower",
)

# Footprint sizes `S` (center-floor indexing: `off = (S - 1) // 2`, slice `[y-off : y-off+S, x-off : x-off+S]`)
BLDG_FOOTPRINT: Tuple[int, ...] = (
    2, 2, 2, 2, 2, 2, 2,
    2, 2, 3, 3, 3, 3, 3,
    1, 2,
)

# Exact vanilla `BuildingMargin` from decompiled `ZX.Entities.Structure.CanBePlacedAtSubCell` (`vanilla_zxrules_full.json`):
# 0 = House / OilPlatform / TeslaTower / Wall (`IgnoreBuildingsMargin=True`);
# 1 = Market / Bank / WareHouse / Farm / Hunter / Sawmill / Quarry / Mill / Workshop / Barracks / Tower & CC!
# Symmetric: a `BuildingMargin=1` building (e.g. 3x3 Market/Bank) needs a 5x5 building-free plaza (1-tile street on all sides).
BLDG_MARGIN: Tuple[int, ...] = (
    0, 1, 1, 1, 1, 1, 0,
    0, 1, 1, 1, 1, 1, 1,
    0, 1,
)

# Mapping from live `ZX.Entities.*` class name -> placement category ID
LIVE_TYPE_TO_CAT: Dict[str, int] = {
    "ZX.Entities.TentHouse": B_HOUSE,
    "ZX.Entities.CottageHouse": B_HOUSE,
    "ZX.Entities.StoneHouse": B_HOUSE,
    "ZX.Entities.HunterCottage": B_HUNTER,
    "ZX.Entities.FishermanCottage": B_HUNTER,
    "ZX.Entities.Farm": B_FARM,
    "ZX.Entities.AdvancedFarm": B_FARM,
    "ZX.Entities.Sawmill": B_SAWMILL,
    "ZX.Entities.Quarry": B_QUARRY_STONE,
    "ZX.Entities.AdvancedQuarry": B_QUARRY_STONE,
    "ZX.Entities.OilPlatform": B_OIL,
    "ZX.Entities.EnergyWoodTower": B_TESLA,
    "ZX.Entities.MillWood": B_MILL,
    "ZX.Entities.MillIron": B_MILL,
    "ZX.Entities.PowerPlant": B_MILL,
    "ZX.Entities.WoodWorkshop": B_WORKSHOP,
    "ZX.Entities.StoneWorkshop": B_WORKSHOP,
    "ZX.Entities.Foundry": B_WORKSHOP,
    "ZX.Entities.SoldiersCenter": B_BARRACKS,
    "ZX.Entities.AdvancedUnitCenter": B_BARRACKS,
    "ZX.Entities.Market": B_MARKET,
    "ZX.Entities.Bank": B_BANK,
    "ZX.Entities.WareHouse": B_WAREHOUSE,
    "ZX.Entities.WallWood": B_WALL,
    "ZX.Entities.WallStone": B_WALL,
    "ZX.Entities.GateWood": B_WALL,
    "ZX.Entities.GateStone": B_WALL,
    "ZX.Entities.Ballista": B_TOWER,
    "ZX.Entities.Executor": B_TOWER,
    "ZX.Entities.ShockingTower": B_TOWER,
}

# Observation dimensions (exact contract shared with `SpatialPlacementUNet` and `NeuralPlacementController`)
BASE_GRID_CHANNELS = 23
BLUEPRINT_CHANNELS = 5
CONTROL_CHANNELS = 1
GRID_CHANNELS = BASE_GRID_CHANNELS + BLUEPRINT_CHANNELS + CONTROL_CHANNELS  # 23 local + 5 MasterBlueprint + 1 DefendedControlField (29)
COND_DIM = 42
MAX_SEQ_LEN = 128

# Exact mid-game upgraded-city house equivalent (blended Cottage/StoneHouse so Market -20% & Bank +30% reflect full game value)
HOUSE_BASE_GOLD_8H = 28.0
HOUSE_BASE_FOOD_NEED = 10.0
HOUSE_COLONISTS = 12.0

# Exact vanilla aura & exclusion radii (cells; decompiled `SysMiniMapUpdater` + `Building.cs` + `vanilla_zxrules_full.json`)
# - `UpdateEntityEnergy` stamps `DXHelper_Circle(Entity.Cell, EnergyTransferRadius + 1)`: CC=10+1=11.0, Tesla=8+1=9.0
# - `EnhancerCellArea = CellArea.Enlarge(SameBuildingMargin=12)` on 3x3 Market/Bank/WareHouse -> 27x27 (half-width 13.5)
# - `Ballista` / `Executor` `ActionRange = 9.0`
CC_ENERGY_R = 11.0
TESLA_ENERGY_R = 9.0
AURA_RADIUS = 13.5
TOWER_RANGE_R = 9.0

# Center-to-center same-building exclusion (`footprint + SameBuildingMargin`):
# EnergyWoodTower (2+4=6), MillWood (2+4=6), Market/Bank/WareHouse (3+12=15);
# HunterCottage/Sawmill/Farm approximate non-overlapping `ResourceCollectionRadius` (3 / 3 / 2).
EXCL_RADII: Dict[int, float] = {
    B_HUNTER: 6.0,
    B_FARM: 4.5,
    B_SAWMILL: 5.0,
    B_TESLA: 6.0,
    B_MILL: 6.0,
    B_MARKET: 15.0,
    B_BANK: 15.0,
    B_WAREHOUSE: 15.0,
}


def _make_disk_kernel(radius: float, center_offset: float = 0.0) -> torch.Tensor:
    """Returns a `[1, 1, K, K]` float32 circular binary kernel for `F.conv2d`."""
    r_int = int(math.ceil(radius + abs(center_offset)))
    k = 2 * r_int + 1
    yy, xx = torch.meshgrid(torch.arange(-r_int, r_int + 1), torch.arange(-r_int, r_int + 1), indexing="ij")
    d = torch.hypot(xx.float() - center_offset, yy.float() - center_offset)
    return (d <= radius).float().view(1, 1, k, k)


def _make_footprint_kernel(size: int) -> Tuple[torch.Tensor, int]:
    """Returns `[1, 1, K, K]` binary kernel checking the footprint centered at `(y, x)` (with `off=(S-1)//2`)."""
    # Use odd K = 2*r + 1 so padding=r preserves exact 48x48 spatial size
    if size == 1:
        return torch.ones((1, 1, 1, 1), dtype=torch.float32), 0
    if size == 2:
        # Footprint is [y..y+1, x..x+1] -> in 3x3 kernel centered at (1,1), positions [1:3, 1:3]
        ker = torch.zeros((1, 1, 3, 3), dtype=torch.float32)
        ker[0, 0, 1:3, 1:3] = 1.0
        return ker, 1
    if size == 3:
        return torch.ones((1, 1, 3, 3), dtype=torch.float32), 1
    raise ValueError(f"Unsupported footprint size {size}")


def _make_d4_dir_perm() -> torch.Tensor:
    """Computes exact `[8, 8]` permutation of 8 compass sectors (`0=+x, 1=+x+y, 2=+y, ...`)
    under `torch.rot90(img, k, dims=(-2,-1))` followed by optional `torch.flip(img, dims=(-1,))`."""
    # NOTE: for image tensor `[H, W]` where y=row (down), x=col (right),
    # `torch.rot90(k=1, dims=(-2,-1))` moves `(y, x) -> (H-1-x, y)`, so vector `(dx, dy) -> (dy, -dx)`.
    dirs = [(1, 0), (1, 1), (0, 1), (-1, 1), (-1, 0), (-1, -1), (0, -1), (1, -1)]
    perm = torch.zeros((8, 8), dtype=torch.long)
    for d4_id in range(8):
        k_rot = d4_id % 4
        do_flip = d4_id >= 4
        for old_s, (dx, dy) in enumerate(dirs):
            nx, ny = dx, dy
            for _ in range(k_rot):
                nx, ny = ny, -nx
            if do_flip:
                nx = -nx
            new_s = dirs.index((nx, ny))
            # `out[:, new_s] = inp[:, old_s]` -> `perm[d4_id, new_s] = old_s`
            perm[d4_id, new_s] = old_s
    return perm


D4_DIR_PERM = _make_d4_dir_perm()


class BatchPlacementSandbox:
    """Batched GPU/CPU `48x48` pure-outcome building placement & defense environment."""

    def __init__(
        self,
        patches_npz: str | Path,
        batch_size: int = 128,
        device: str = "cuda",
        seed: int = 20261216,
        augment_d4: bool = True,
        fog_progressive: bool = True,
        ally_interference_prob: float = 0.25,
        include_defense: bool = True,
        sequential_eval: bool = False,
        blueprint_aug: bool = False,
        bp_shaping_scale: float = 1.0,
    ) -> None:
        self.B = int(batch_size)
        self.device = torch.device(device if (device == "cuda" and torch.cuda.is_available()) else "cpu")
        self.augment_d4 = bool(augment_d4)
        self.fog_progressive = bool(fog_progressive)
        self.ally_interference_prob = float(ally_interference_prob)
        self.include_defense = bool(include_defense)
        self.sequential_eval = bool(sequential_eval)
        self.blueprint_aug = bool(blueprint_aug)
        self.bp_shaping_scale = float(bp_shaping_scale)
        self._eval_cursor = 0

        self.rng = torch.Generator(device=self.device)
        self.rng.manual_seed(int(seed))

        # Load cached `48x48` patch corpus onto target device (tiny: ~25 MB for 1,200 patches!)
        data = np.load(patches_npz)
        self.pool_n = int(data["terrain"].shape[0])
        self.pool_terrain = torch.from_numpy(data["terrain"]).to(self.device)            # [P, 48, 48] uint8
        self.pool_objects = torch.from_numpy(data["objects"]).to(self.device)            # [P, 48, 48] uint8
        self.pool_playable = torch.from_numpy(data["playable"]).to(self.device)          # [P, 48, 48] uint8
        self.pool_oil = torch.from_numpy(data["oil"]).to(self.device)                    # [P, 48, 48] uint8
        self.pool_zheat = torch.from_numpy(data["zombie_heat"].astype(np.float32)).to(self.device)
        self.pool_choke = torch.from_numpy(data["choke_band"].astype(np.float32)).to(self.device)
        self.pool_outer = torch.from_numpy(data["outer_dir"].astype(np.float32)).to(self.device)
        self.pool_has_cc = torch.from_numpy(data["has_cc"]).to(self.device)              # [P] uint8
        self.pool_theme_id = torch.from_numpy(data["theme_id"]).long().to(self.device)    # [P] int64 (1..6)
        if "blueprint" in data:
            self.pool_blueprint = torch.from_numpy(data["blueprint"].astype(np.float32)).to(self.device)  # [P, 5, 48, 48]
        else:
            self.pool_blueprint = torch.zeros((self.pool_n, BLUEPRINT_CHANNELS, PATCH_SIZE, PATCH_SIZE), dtype=torch.float32, device=self.device)

        # Precompute fixed convolution kernels on device
        self.d4_perm = D4_DIR_PERM.to(self.device)
        self.fp_ker = {s: _make_footprint_kernel(s)[0].to(self.device) for s in (1, 2, 3)}
        # Stamping from a one-hot impulse requires the 180-deg flipped kernel (`conv2d` is cross-correlation!)
        self.fp_stamp_ker = {s: torch.flip(self.fp_ker[s], dims=(-2, -1)) for s in (1, 2, 3)}

        # 2x2 orthogonal 8-cell perimeter kernel (for vanilla housing street-access rule)
        # Footprint occupies [1:3, 1:3] inside 4x4 -> embed in 5x5 centered at (2,2), footprint at [2:4, 2:4]
        hp = torch.zeros((1, 1, 5, 5), dtype=torch.float32, device=self.device)
        hp[0, 0, 1, 2:4] = 1.0  # top
        hp[0, 0, 4, 2:4] = 1.0  # bottom
        hp[0, 0, 2:4, 1] = 1.0  # left
        hp[0, 0, 2:4, 4] = 1.0  # right
        self.k_house_perim = hp

        # 5x5 kernel marking 2x2 candidate centers that touch an existing tight house's 8-cell perimeter
        self.k_house_touch = torch.ones((1, 1, 5, 5), dtype=torch.float32, device=self.device)
        self.k_house_touch[0, 0, 0, 0] = 0.0
        self.k_house_touch[0, 0, 0, 4] = 0.0
        self.k_house_touch[0, 0, 4, 0] = 0.0
        self.k_house_touch[0, 0, 4, 4] = 0.0

        # Same 8-cell orthogonal perimeter kernel for Quarry adjacent-ore check
        self.k_adj_2x2 = hp.clone()
        # Exact vanilla `CellArea.Enlarge(1)` 4x4 kernel (16 cells: 2x2 footprint + 1-cell border incl. corners)
        # matching `Structure.CanBeBuiltAtCell` `BuildingTarget.NearWood` & `NearGrass` checks!
        ke1 = torch.zeros((1, 1, 5, 5), dtype=torch.float32, device=self.device)
        ke1[0, 0, 1:5, 1:5] = 1.0
        self.k_enlarge1_2x2 = ke1

        # 1-cell 4-neighbor kernel for Wall continuity (touches wall or obstacle)
        k4 = torch.tensor([[0, 1, 0], [1, 0, 1], [0, 1, 0]], dtype=torch.float32, device=self.device).view(1, 1, 3, 3)
        self.k_nbr4 = k4
        k4s = torch.tensor([[0, 1, 0], [1, 1, 1], [0, 1, 0]], dtype=torch.float32, device=self.device).view(1, 1, 3, 3)
        self.k_nbr4_self = k4s

        # Harvesting / aura / exclusion kernels (plus flipped stamp kernels for `center_offset=0.5`)
        # Exact vanilla Farm: 2-cell ring around 2x2 building = 6x6 - 2x2 = 32 harvested tiles (32 earth / 64 pure grass!)
        self.k_hunter = _make_disk_kernel(3.2, center_offset=0.5).to(self.device)
        kf = torch.zeros((1, 1, 7, 7), dtype=torch.float32, device=self.device)
        kf[0, 0, 1:7, 1:7] = 1.0
        kf[0, 0, 3:5, 3:5] = 0.0
        self.k_farm = kf
        self.k_farm_stamp = torch.flip(self.k_farm, dims=(-2, -1))
        self.k_sawmill = _make_disk_kernel(3.8, center_offset=0.5).to(self.device)
        self.k_oil_touch = _make_disk_kernel(2.2, center_offset=0.5).to(self.device)
        self.k_oil_stamp = torch.flip(self.k_oil_touch, dims=(-2, -1))
        self.k_tesla_pow = _make_disk_kernel(TESLA_ENERGY_R, center_offset=0.5).to(self.device)
        self.k_tesla_stamp = torch.flip(self.k_tesla_pow, dims=(-2, -1))
# Exact Vanilla `PlacementSandbox` 27x27 Square Enhancer Aura (`CellArea.Enlarge(SameBuildingMargin=12)` on 3x3 = 729 cells)
        self.k_aura_13 = torch.ones((1, 1, 27, 27), dtype=torch.float32, device=self.device)
        self.k_tower_rng = _make_disk_kernel(TOWER_RANGE_R, center_offset=0.5).to(self.device)
        self.k_tower_stamp = torch.flip(self.k_tower_rng, dims=(-2, -1))
        self.k_excl = {cat: _make_disk_kernel(r, center_offset=0.0).to(self.device) for cat, r in EXCL_RADII.items()}

        # Fixed coordinate & radial maps
        yy, xx = torch.meshgrid(
            torch.arange(PATCH_SIZE, device=self.device),
            torch.arange(PATCH_SIZE, device=self.device),
            indexing="ij",
        )
        self.yy = yy
        self.xx = xx
        self.dist_center = (torch.hypot(xx.float() - 23.5, yy.float() - 23.5) / 24.0).clamp(0.0, 1.5)
        self.rr_center = torch.hypot(xx.float() - 23.5, yy.float() - 23.5)
        self.ang_center = torch.atan2(yy.float() - 23.5, xx.float() - 23.5)
        bm_edge = torch.zeros((PATCH_SIZE, PATCH_SIZE), dtype=torch.bool, device=self.device)
        bm_edge[0, :] = True
        bm_edge[-1, :] = True
        bm_edge[:, 0] = True
        bm_edge[:, -1] = True
        self.border_mask = bm_edge
        bm_dir = torch.zeros((4, PATCH_SIZE, PATCH_SIZE), dtype=torch.bool, device=self.device)
        bm_dir[0, 0, :] = True   # North wave
        bm_dir[1, -1, :] = True  # South wave
        bm_dir[2, :, 0] = True   # West wave
        bm_dir[3, :, -1] = True  # East wave
        self.border_dir_mask = bm_dir
        dy_c = yy.float() - 23.5
        dx_c = xx.float() - 23.5
        self.quad_dir_mask = torch.stack(
            [
                (dy_c <= 0.0) & (dy_c.abs() >= dx_c.abs()),
                (dy_c > 0.0) & (dy_c.abs() >= dx_c.abs()),
                (dx_c <= 0.0) & (dx_c.abs() > dy_c.abs()),
                (dx_c > 0.0) & (dx_c.abs() > dy_c.abs()),
            ],
            dim=0,
        )  # [4, 48, 48]
        self.cc_core_mask = self.rr_center <= 3.0

        # In-bounds legal placement mask for each footprint size `S` (`[S, 48, 48]` bool)
        self.bounds_mask = {}
        for s in (1, 2, 3):
            off = (s - 1) // 2
            bm = torch.zeros((PATCH_SIZE, PATCH_SIZE), dtype=torch.bool, device=self.device)
            bm[off : PATCH_SIZE - (s - 1 - off), off : PATCH_SIZE - (s - 1 - off)] = True
            self.bounds_mask[s] = bm

        # Pre-allocate per-arena static & dynamic state tensors
        S = PATCH_SIZE
        self.static_blocked = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.static_grass = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.static_earth = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.static_water = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.static_tree = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.static_stone = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.static_iron = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.static_gold = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.oil_free = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.zombie_heat = torch.zeros((self.B, S, S), dtype=torch.float32, device=self.device)
        self.choke_band = torch.zeros((self.B, S, S), dtype=torch.float32, device=self.device)
        self.outer_dir = torch.zeros((self.B, 8), dtype=torch.float32, device=self.device)
        self.has_cc = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.cur_theme_id = torch.ones(self.B, dtype=torch.long, device=self.device)
        self.blueprint = torch.zeros((self.B, BLUEPRINT_CHANNELS, S, S), dtype=torch.float32, device=self.device)
        self.bp_wall_dil = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.bp_house_exact = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.bp_farm_exact = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)

        # Dynamic placement occupancy & auras
        self.occ = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.occ_margin = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.b_house = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.house_centers = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.b_prod = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.prod_food_map = torch.zeros((self.B, S, S), dtype=torch.float32, device=self.device)
        self.prod_res_map = torch.zeros((self.B, S, S), dtype=torch.float32, device=self.device)
        self.b_func = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.b_power = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.b_def = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.b_wall = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.energy = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.farm_claimed = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.market_aura = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.bank_aura = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.wh_aura = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.tower_cov = torch.zeros((self.B, S, S), dtype=torch.int8, device=self.device)
        self.cat_centers = torch.zeros((self.B, NUM_BLDG_TYPES, S, S), dtype=torch.bool, device=self.device)

        # Sequence & scalar telemetry
        self.seq = torch.zeros((self.B, MAX_SEQ_LEN), dtype=torch.long, device=self.device)
        self.seq_len = torch.full((self.B,), 52, dtype=torch.long, device=self.device)
        self.step_idx = torch.zeros(self.B, dtype=torch.long, device=self.device)
        self.cur_type = torch.zeros(self.B, dtype=torch.long, device=self.device)

        self.total_gold_8h = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.total_food_prod = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.total_food_saved = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.total_res_prod = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.n_houses = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.n_farms = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.farm_food_sum = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.nonfarm_grass_cells = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.nonfarm_total_cells = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.econ_choke_cells = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.n_failed_key = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_exposure = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_def_score = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.n_placed = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.n_wall_tiles = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.n_wall_anchored = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.bp_core_hits = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.bp_core_total = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.mid_wave_done = torch.zeros(self.B, dtype=torch.bool, device=self.device)
        self.ctrl_focus_ang = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ctrl_lag_ang = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        # Cached anchored-wall span preview (recomputed ONLY on reset & B_WALL placement -> 10x faster env.step!)
        self._wall_preview = torch.zeros((self.B, S, S), dtype=torch.float32, device=self.device)

        # Cached observation masks for current step
        self._cached_legal = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self._cached_preview = torch.zeros((self.B, S, S), dtype=torch.float32, device=self.device)
        self._cached_obs: Tuple[torch.Tensor, torch.Tensor, torch.Tensor] | None = None

        self.reset()

    def _conv2d_same(self, x: torch.Tensor, ker: torch.Tensor) -> torch.Tensor:
        """Applies `[1, 1, K, K]` kernel to `[N, H, W]` float tensor preserving `[N, H, W]`."""
        pad = ker.shape[-1] // 2
        return F.conv2d(x.unsqueeze(1), ker, padding=pad).squeeze(1)

    def _compute_wall_span_preview(self, anchor_solid: torch.Tensor, max_half: int = 9) -> torch.Tensor:
        """Pure-geometry `[N, 48, 48]` preview of the shortest cliff-to-cliff wall span (`<= 18`) through each cell."""
        n, S, _ = anchor_solid.shape
        pad = max_half
        sp = F.pad(anchor_solid, (pad, pad, pad, pad), value=False)
        walk = ~anchor_solid
        best_span = torch.full((n, S, S), 99, dtype=torch.int16, device=self.device)
        for dy, dx in ((1, 0), (0, 1), (1, 1), (1, -1)):
            hp = torch.full((n, S, S), 99, dtype=torch.int16, device=self.device)
            hn = torch.full((n, S, S), 99, dtype=torch.int16, device=self.device)
            for k in range(1, pad + 1):
                p_hit = sp[:, pad + dy * k : pad + dy * k + S, pad + dx * k : pad + dx * k + S]
                n_hit = sp[:, pad - dy * k : pad - dy * k + S, pad - dx * k : pad - dx * k + S]
                hp = torch.where((hp == 99) & p_hit, k, hp)
                hn = torch.where((hn == 99) & n_hit, k, hn)
            span = hp + hn - 1
            valid = walk & (hp <= pad) & (hn <= pad) & (span >= 1) & (span <= 2 * max_half)
            best_span = torch.where(valid, torch.minimum(best_span, span), best_span)
        max_s = float(2 * max_half)
        # De-emphasize 1-tile rock crevices (0.20) so previews highlight real 2..18-tile chokepoints (1-tile sealing still works!)
        choke_val = ((max_s + 1.0 - best_span.float()) / max(1.0, max_s - 1.0)).clamp(0.20, 1.0)
        choke_val = torch.where(best_span == 1, torch.full_like(choke_val, 0.20), choke_val)
        return torch.where(
            best_span <= 2 * max_half,
            choke_val,
            torch.zeros((n, S, S), dtype=torch.float32, device=self.device),
        )

    def _expand_anchored_wall_lines(
        self, bi: torch.Tensor, y_seed: torch.Tensor, x_seed: torch.Tensor, max_half: int = 9
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        """Expands each `B_WALL` seed along the shortest straight axis anchored on BOTH ends to `static_blocked | b_wall`.

        Stops cleanly before any existing non-wall building (`occ & ~b_wall`), claimed farm plot, or unpowered tile
        so a wall placed inside a housing block CANNOT anchor or seal; if no axis anchors both ends, only the single
        seed tile is placed (zero protection against flood-fill).
        Returns `(wall_mask [N,48,48], tile_counts [N], anchored [N] bool)`.
        """
        n = int(bi.numel())
        S = PATCH_SIZE
        anchor = self.static_blocked[bi] | self.b_wall[bi]
        forbid = (self.occ[bi] & (~self.b_wall[bi])) | self.farm_claimed[bi] | (~self.energy[bi])
        arange_n = torch.arange(n, device=self.device)

        axes = ((0, 1, 0.0), (1, 0, 0.0), (1, 1, 1.5), (1, -1, 1.5))
        best_score = torch.full((n,), 1e6, dtype=torch.float32, device=self.device)
        best_axis = torch.full((n,), -1, dtype=torch.long, device=self.device)
        best_neg = torch.zeros(n, dtype=torch.long, device=self.device)
        best_pos = torch.zeros(n, dtype=torch.long, device=self.device)
        max_span = 2 * max_half

        for ai, (dy, dx, pen) in enumerate(axes):
            neg_len = torch.zeros(n, dtype=torch.long, device=self.device)
            neg_open = torch.ones(n, dtype=torch.bool, device=self.device)
            neg_hit = torch.zeros(n, dtype=torch.bool, device=self.device)
            pos_len = torch.zeros(n, dtype=torch.long, device=self.device)
            pos_open = torch.ones(n, dtype=torch.bool, device=self.device)
            pos_hit = torch.zeros(n, dtype=torch.bool, device=self.device)

            for k in range(1, max_span + 1):
                ny = y_seed - dy * k
                nx = x_seed - dx * k
                inb = (ny >= 0) & (ny < S) & (nx >= 0) & (nx < S)
                ny_c = ny.clamp(0, S - 1)
                nx_c = nx.clamp(0, S - 1)
                is_anc = inb & anchor[arange_n, ny_c, nx_c]
                is_bad = (~inb) | forbid[arange_n, ny_c, nx_c]
                neg_hit |= neg_open & is_anc
                adv = neg_open & (~is_anc) & (~is_bad)
                neg_len += adv.long()
                neg_open &= adv

                py = y_seed + dy * k
                px = x_seed + dx * k
                inb_p = (py >= 0) & (py < S) & (px >= 0) & (px < S)
                py_c = py.clamp(0, S - 1)
                px_c = px.clamp(0, S - 1)
                is_anc_p = inb_p & anchor[arange_n, py_c, px_c]
                is_bad_p = (~inb_p) | forbid[arange_n, py_c, px_c]
                pos_hit |= pos_open & is_anc_p
                adv_p = pos_open & (~is_anc_p) & (~is_bad_p)
                pos_len += adv_p.long()
                pos_open &= adv_p

            span = neg_len + pos_len + 1
            valid = neg_hit & pos_hit & (span >= 1) & (span <= max_span)
            sc = span.float() + pen
            better = valid & (sc < best_score)
            best_score = torch.where(better, sc, best_score)
            best_axis = torch.where(better, torch.full_like(best_axis, ai), best_axis)
            best_neg = torch.where(better, neg_len, best_neg)
            best_pos = torch.where(better, pos_len, best_pos)

        wall_mask = torch.zeros((n, S, S), dtype=torch.bool, device=self.device)
        wall_mask[arange_n, y_seed, x_seed] = True
        anchored = best_axis >= 0
        if anchored.any():
            for ai, (dy, dx, _) in enumerate(axes):
                am = best_axis == ai
                if not am.any():
                    continue
                for k in range(1, max_span + 1):
                    mn = am & (k <= best_neg)
                    if mn.any():
                        wall_mask[arange_n[mn], y_seed[mn] - dy * k, x_seed[mn] - dx * k] = True
                    mp = am & (k <= best_pos)
                    if mp.any():
                        wall_mask[arange_n[mp], y_seed[mp] + dy * k, x_seed[mp] + dx * k] = True

        tile_cnt = wall_mask.float().sum(dim=(-2, -1)).clamp(min=1.0)
        return wall_mask, tile_cnt, anchored

    def _simulate_zombie_breach(
        self, idx: torch.Tensor, wave_power: float = 1.0, n_iters: int = 36
    ) -> Dict[str, torch.Tensor]:
        """GPU-vectorized 2D zombie flood-fill, tower-DPS attrition, wall resistance, and infection cascade.

        Propagates the 4 cardinal waves (N/S/E/W, matching real TAB single-direction Waves 1..7) stacked as
        `[K*4, 48, 48]` in ONE 4-neighbor pass (no diagonal corner-squeezing — exact TAB physics). Because
        max-survival Bellman-Ford distributes over union of sources, taking `.amax(dim=1)` / `.any(dim=1)`
        yields the exact all-border Final Wave for free alongside smooth per-choke `dir_cc_surv` (0..1)!
        """
        k_n = int(idx.numel())
        S = PATCH_SIZE
        static_blk = self.static_blocked[idx]              # [K, S, S]
        is_wall = self.b_wall[idx]
        tc = self.tower_cov[idx].float().clamp(max=3.0)
        walk_ok_4 = (~static_blk).unsqueeze(1).expand(k_n, 4, S, S).reshape(k_n * 4, S, S).float()

        z_src = (self.zombie_heat[idx] > 0.35) & (self.rr_center.unsqueeze(0) >= 13.0)
        sources_4 = (
            self.border_dir_mask.unsqueeze(0)
            | (z_src.unsqueeze(1) & self.quad_dir_mask.unsqueeze(0))
        ) & (~static_blk.unsqueeze(1)) & (~self.cc_core_mask.unsqueeze(0).unsqueeze(0))
        src_flat = sources_4.reshape(k_n * 4, S, S)

        # Pass 1: binary 4-neighbor free-walk reachability per cardinal direction
        passable_4 = ((~static_blk) & (~is_wall)).unsqueeze(1).expand(k_n, 4, S, S).reshape(k_n * 4, S, S).float()
        reach = src_flat.float() * passable_4
        for _ in range(n_iters):
            reach = (self._conv2d_same(reach, self.k_nbr4_self) > 0.5).float() * passable_4
        free_reach_4 = (reach > 0.5).view(k_n, 4, S, S)
        free_reach = free_reach_4.any(dim=1)  # exact all-border hermetic seal

        # Pass 2: HP-weighted breach with tower-DPS decay and wall-hold synergy (1 tower alone cannot hold an open gap;
        # a sealed wall covered by 1 tower stops the wave completely — matching real TAB Ballista + Wall physics!)
        wall_cost = is_wall.float() * (
            0.32 + 0.38 * (tc > 0.5).float() + 0.16 * (tc > 1.5).float()
        )
        step_cost_4 = (0.018 + 0.040 * tc + wall_cost).unsqueeze(1).expand(k_n, 4, S, S).reshape(k_n * 4, S, S)
        swarm = src_flat.float() * float(wave_power)
        for _ in range(n_iters):
            p = F.pad(swarm, (1, 1, 1, 1), value=0.0)
            nb_max = torch.maximum(
                torch.maximum(p[:, :-2, 1:-1], p[:, 2:, 1:-1]),
                torch.maximum(p[:, 1:-1, :-2], p[:, 1:-1, 2:]),
            )
            swarm = torch.maximum(swarm, (nb_max - step_cost_4).clamp(min=0.0)) * walk_ok_4
        swarm_4 = swarm.view(k_n, 4, S, S)
        swarm_all = swarm_4.amax(dim=1)  # exact all-border Final Wave

        # House sealing & infection (checking all 4 cells of each 2x2 house + 2-tile unguarded spillover)
        hc = self.house_centers[idx]
        nh = hc.float().sum(dim=(-2, -1)).clamp(min=1.0)
        exposed_h = hc & (self._conv2d_same(free_reach.float(), self.fp_ker[2]) > 0.5)
        sealed_house_frac = (hc & (~exposed_h)).float().sum(dim=(-2, -1)) / nh

        # Per-direction house & CC survival (rewards sealing EACH choke for the city, NOT wrapping an empty 5x5 CC!)
        dir_cc_swarm = (swarm_4 * self.cc_core_mask.view(1, 1, S, S).float()).amax(dim=(-2, -1))  # [K, 4]
        dir_cc_surv = (dir_cc_swarm <= 0.12).float().mean(dim=1)
        h_exp_4 = self._conv2d_same(free_reach_4.reshape(k_n * 4, S, S).float(), self.fp_ker[2]).view(k_n, 4, S, S) > 0.5
        dir_sealed_frac = ((hc.unsqueeze(1) & (~h_exp_4)).float().sum(dim=(-2, -1)) / nh.unsqueeze(1)).mean(dim=1)

        breached_h_4 = self._conv2d_same((swarm_4 > 0.12).reshape(k_n * 4, S, S).float(), self.fp_ker[2]).view(k_n, 4, S, S) > 0.5
        dir_surv_h_4 = hc.unsqueeze(1) & (~breached_h_4)  # [K, 4, S, S]
        dir_surv_h_frac = (dir_surv_h_4.float().sum(dim=(-2, -1)) / nh.unsqueeze(1)).mean(dim=1)
        house_waves_survived = dir_surv_h_4.to(torch.int8).sum(dim=1)  # [K, S, S] in 0..4

        breached_h = hc & (self._conv2d_same((swarm_all > 0.12).float(), self.fp_ker[2]) > 0.5)
        inf_tile = self.b_house[idx] & (swarm_all > 0.12)
        inf_splash = F.max_pool2d(inf_tile.float().unsqueeze(1), kernel_size=5, stride=1, padding=2).squeeze(1) > 0.5
        infected_h = hc & (breached_h | (inf_splash & (tc < 0.5) & (swarm_all > 0.04)))
        surv_h = hc & (~infected_h)

        # Average house exposure across all 4 single-direction waves (gives crisp gradient even if 1 of 4 sides is open!)
        house_swarm_4 = self._conv2d_same(swarm_4.reshape(k_n * 4, S, S), self.fp_ker[2]).view(k_n, 4, S, S) / 4.0
        mean_house_swarm = (house_swarm_4.mean(dim=1) * hc.float()).sum(dim=(-2, -1)) / nh
        cc_swarm = dir_cc_swarm.mean(dim=1)
        cc_survived = (dir_cc_swarm.amax(dim=1) <= 0.12).float()

        # Surviving colony economy: blend 65% single-direction wave average + 35% 4-sided final wave
        # (so sealing 1..3 of 4 chokes smoothly rescues 25%..75% of real surviving gold, food, and population!)
        bank_mul = (1.0 + 0.30 * self.bank_aura[idx].float()).unsqueeze(1)
        mkt_sav = (0.20 * self.market_aura[idx].float()).unsqueeze(1)
        wh_mul = (1.0 + 0.20 * self.wh_aura[idx].float()).unsqueeze(1)
        d_sh_f = dir_surv_h_4.float()
        d_sh_cnt = d_sh_f.sum(dim=(-2, -1))  # [K, 4]
        d_sp = (swarm_4 <= 0.18).float()
        d_gold = 200.0 + (d_sh_f * HOUSE_BASE_GOLD_8H * bank_mul).sum(dim=(-2, -1))
        d_fsav = (d_sh_f * HOUSE_BASE_FOOD_NEED * mkt_sav).sum(dim=(-2, -1))
        d_fprod = 20.0 + (self.prod_food_map[idx].unsqueeze(1) * d_sp * wh_mul).sum(dim=(-2, -1))
        d_rprod = (self.prod_res_map[idx].unsqueeze(1) * d_sp * wh_mul).sum(dim=(-2, -1))
        d_efph = ((d_sh_cnt * HOUSE_BASE_FOOD_NEED - d_fsav) / d_sh_cnt.clamp(min=1.0)).clamp(min=4.0)
        d_spop = torch.minimum(d_sh_cnt, d_fprod / d_efph) * HOUSE_COLONISTS

        surv_p = (swarm_all <= 0.18).float()
        surv_h_f = surv_h.float()
        surv_h_cnt = surv_h_f.sum(dim=(-2, -1))
        inf_h_cnt = infected_h.float().sum(dim=(-2, -1))
        a_gold = 200.0 + (surv_h_f * HOUSE_BASE_GOLD_8H * (1.0 + 0.30 * self.bank_aura[idx].float())).sum(dim=(-2, -1))
        a_fsav = (surv_h_f * HOUSE_BASE_FOOD_NEED * 0.20 * self.market_aura[idx].float()).sum(dim=(-2, -1))
        a_fprod = 20.0 + (self.prod_food_map[idx] * surv_p * (1.0 + 0.20 * self.wh_aura[idx].float())).sum(dim=(-2, -1))
        a_rprod = (self.prod_res_map[idx] * surv_p * (1.0 + 0.20 * self.wh_aura[idx].float())).sum(dim=(-2, -1))
        a_efph = ((surv_h_cnt * HOUSE_BASE_FOOD_NEED - a_fsav) / surv_h_cnt.clamp(min=1.0)).clamp(min=4.0)
        a_spop = torch.minimum(surv_h_cnt, a_fprod / a_efph) * HOUSE_COLONISTS

        surv_gold = 0.65 * d_gold.mean(dim=1) + 0.35 * a_gold
        surv_food_prod = 0.65 * d_fprod.mean(dim=1) + 0.35 * a_fprod
        surv_res_prod = 0.65 * d_rprod.mean(dim=1) + 0.35 * a_rprod
        surv_sust_pop = 0.65 * d_spop.mean(dim=1) + 0.35 * a_spop

        return {
            "swarm": swarm_all,
            "free_reach": free_reach,
            "infected_h": infected_h,
            "house_waves_survived": house_waves_survived,
            "sealed_house_frac": sealed_house_frac,
            "dir_sealed_frac": dir_sealed_frac,
            "dir_surv_h_frac": dir_surv_h_frac,
            "dir_cc_surv": dir_cc_surv,
            "mean_house_swarm": mean_house_swarm,
            "cc_swarm": cc_swarm,
            "cc_survived": cc_survived,
            "surv_h_cnt": surv_h_cnt,
            "surv_h_frac": surv_h_cnt / nh,
            "inf_h_cnt": inf_h_cnt,
            "surv_gold": surv_gold,
            "surv_food_prod": surv_food_prod,
            "surv_res_prod": surv_res_prod,
            "surv_sust_pop": surv_sust_pop,
        }

    def _build_episode_sequences(self, idx: torch.Tensor) -> None:
        """Generates randomized realistic Day 0 -> Day 55 sequences tailored to available veins."""
        cpu_rng = np.random.default_rng(int(torch.randint(0, 2**31 - 1, (1,), generator=self.rng, device=self.device).item()))
        has_stone = self.static_stone[idx].any(dim=(-2, -1)).cpu().numpy()
        has_iron = self.static_iron[idx].any(dim=(-2, -1)).cpu().numpy()
        has_oil = self.oil_free[idx].any(dim=(-2, -1)).cpu().numpy()
        has_tree = (self.static_tree[idx].sum(dim=(-2, -1)) >= 4).cpu().numpy()

        seqs = np.zeros((len(idx), MAX_SEQ_LEN), dtype=np.int64)
        lens = np.zeros(len(idx), dtype=np.int64)
        for i in range(len(idx)):
            # Phase 1: Early opening (~29..33 builds, compact strips inside planned T1/CC pocket)
            # With exact vanilla `CC_ENERGY_R=11` / `TESLA_ENERGY_R=9`, guarantee 1 Tesla early before 18+ houses
            # saturate the small CC circle, and budget 9 Teslas across the 48x48 district (matching real TAB!).
            early_core: List[int] = [B_HOUSE] * 6 + [B_HUNTER] * 2 + [B_TESLA] * 2
            cpu_rng.shuffle(early_core)
            early_rest: List[int] = [B_HOUSE] * int(cpu_rng.integers(11, 16)) + [B_TESLA] + [B_MILL] * 2
            if has_tree[i]:
                early_rest += [B_SAWMILL] * 2
            if has_stone[i]:
                early_rest += [B_QUARRY_STONE]
            early_rest += [B_WORKSHOP, B_BARRACKS]
            if self.include_defense:
                early_rest += [B_WALL] * 2
            cpu_rng.shuffle(early_rest)
            early = early_core + early_rest

            # Phase 2: Mid-game core expansion (~47..53 builds: Market + Bank + WareHouse + 5..7 Farms + 26..32 Houses)
            mid: List[int] = [B_HOUSE] * int(cpu_rng.integers(26, 33)) + [B_FARM] * int(cpu_rng.integers(5, 8))
            mid += [B_MARKET, B_BANK, B_WAREHOUSE, B_MILL, B_WORKSHOP] + [B_TESLA] * 4
            if has_iron[i]:
                mid += [B_QUARRY_IRON]
            if has_oil[i]:
                mid += [B_OIL]
            if self.include_defense:
                mid += [B_WALL] * 4 + [B_TOWER] * 2
            cpu_rng.shuffle(mid)

            # Phase 3: Late-game high-density fill (total ~72..82 houses forces dense 2xN strips inside 27x27 aura!)
            late: List[int] = [B_HOUSE] * int(cpu_rng.integers(22, 30)) + [B_FARM] * 2 + [B_MILL] * 2 + [B_TESLA] * 2 + [B_BARRACKS]
            if self.include_defense:
                late += [B_WALL] * 3 + [B_TOWER] * 2
            cpu_rng.shuffle(late)

            # Synchronize episode length to exact 128 (matching PPO horizon=128) so mid/terminal GPU zombie-breach
            # executes in 2 batched calls per rollout instead of fragmented calls!
            target_len = 128
            full = early + mid + late
            if len(full) < target_len:
                full += [B_HOUSE] * (target_len - len(full))
            full = full[:target_len]
            seqs[i, :target_len] = full
            lens[i] = target_len

        self.seq[idx] = torch.from_numpy(seqs).to(self.device)
        self.seq_len[idx] = torch.from_numpy(lens).to(self.device)

    def reset(self, mask: torch.Tensor | None = None) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        if mask is None:
            idx = torch.arange(self.B, device=self.device)
        else:
            idx = torch.nonzero(mask, as_tuple=False).squeeze(-1)
            if idx.numel() == 0:
                assert self._cached_obs is not None
                return self._cached_obs

        n = int(idx.numel())
        if self.sequential_eval and mask is None:
            p_idx = (torch.arange(n, device=self.device) + self._eval_cursor) % self.pool_n
            self._eval_cursor = (self._eval_cursor + n) % self.pool_n
        else:
            p_idx = torch.randint(0, self.pool_n, (n,), generator=self.rng, device=self.device)

        terr = self.pool_terrain[p_idx].clone()
        objs = self.pool_objects[p_idx].clone()
        play = self.pool_playable[p_idx].clone()
        oil = self.pool_oil[p_idx].clone()
        zh = self.pool_zheat[p_idx].clone()
        ch = self.pool_choke[p_idx].clone()
        od = self.pool_outer[p_idx].clone()
        hcc = self.pool_has_cc[p_idx].float()
        bp = self.pool_blueprint[p_idx].clone()

        # Vectorized D4 8-fold augmentation (grouped by d4_id 0..7)
        if self.augment_d4:
            d4_ids = torch.randint(0, 8, (n,), generator=self.rng, device=self.device)
            for d4 in range(1, 8):
                m = d4_ids == d4
                if not m.any():
                    continue
                k_rot = d4 % 4
                do_flip = d4 >= 4
                for arr in (terr, objs, play, oil, zh, ch, bp):
                    sub = arr[m]
                    if k_rot > 0:
                        sub = torch.rot90(sub, k_rot, dims=(-2, -1))
                    if do_flip:
                        sub = torch.flip(sub, dims=(-1,))
                    arr[m] = sub
                od[m] = od[m][:, self.d4_perm[d4]]

        # Blueprint robustness augmentation (training only): prepares policy for Path A fog-student jitter,
        # blocked districts (Giants/Mutants/ally encroachment), or occasional missing blueprint!
        if self.blueprint_aug and bool((bp > 0.0).any().item()):
            # 1. p=0.35 integer translation jitter in [-3, +3] (zero-padded, no wrap-around!)
            jm = torch.rand(n, generator=self.rng, device=self.device) < 0.35
            if jm.any():
                j_idx = torch.nonzero(jm, as_tuple=False).squeeze(-1)
                dys = torch.randint(-3, 4, (j_idx.numel(),), generator=self.rng, device=self.device)
                dxs = torch.randint(-3, 4, (j_idx.numel(),), generator=self.rng, device=self.device)
                for k_j in range(j_idx.numel()):
                    ji = int(j_idx[k_j].item())
                    dy_v, dx_v = int(dys[k_j].item()), int(dxs[k_j].item())
                    if dy_v == 0 and dx_v == 0:
                        continue
                    src = bp[ji]
                    dst = torch.zeros_like(src)
                    sy0, sy1 = max(0, -dy_v), min(PATCH_SIZE, PATCH_SIZE - dy_v)
                    sx0, sx1 = max(0, -dx_v), min(PATCH_SIZE, PATCH_SIZE - dx_v)
                    dst[:, sy0 + dy_v : sy1 + dy_v, sx0 + dx_v : sx1 + dx_v] = src[:, sy0:sy1, sx0:sx1]
                    bp[ji] = dst
            # 2. p=0.10 mask out one random 16x16 block (simulates Giant/ally blocking a planned zone)
            bm = torch.rand(n, generator=self.rng, device=self.device) < 0.10
            if bm.any():
                b_i = torch.nonzero(bm, as_tuple=False).squeeze(-1)
                bys = torch.randint(0, PATCH_SIZE - 16, (b_i.numel(),), generator=self.rng, device=self.device)
                bxs = torch.randint(0, PATCH_SIZE - 16, (b_i.numel(),), generator=self.rng, device=self.device)
                for k_b in range(b_i.numel()):
                    bi_v = int(b_i[k_b].item())
                    by_v, bx_v = int(bys[k_b].item()), int(bxs[k_b].item())
                    bp[bi_v, :, by_v : by_v + 16, bx_v : bx_v + 16] = 0.0
            # 3. p=0.25 flatten ch0 checkerboard into a smooth 0.70 disk (prepares policy for Path A FogBlueprintStudent!)
            sm = torch.rand(n, generator=self.rng, device=self.device) < 0.25
            if sm.any():
                c0s = bp[sm, 0]
                bp[sm, 0] = torch.where(c0s >= 0.40, torch.full_like(c0s, 0.70), torch.where(c0s >= 0.15, torch.full_like(c0s, 0.25), torch.zeros_like(c0s)))
            # 4. p=0.06 full blueprint dropout (ensures policy stays strong without blueprint)
            dm = torch.rand(n, generator=self.rng, device=self.device) < 0.06
            if dm.any():
                bp[dm] = 0.0

        bad_t = (terr == TERRAIN_WATER) | (terr == TERRAIN_SKY) | (terr == TERRAIN_ABYSS) | (terr == TERRAIN_NONE)
        bad_o = (objs == OBJ_MOUNTAIN) | (objs == OBJ_TREE) | (objs == OBJ_GOLD) | (objs == OBJ_STONE) | (objs == OBJ_IRON)
        self.static_blocked[idx] = (play == 0) | bad_t | bad_o
        self.static_grass[idx] = (terr == TERRAIN_GRASS) & (~self.static_blocked[idx])
        self.static_earth[idx] = (terr == TERRAIN_EARTH) & (~self.static_blocked[idx])
        self.static_water[idx] = terr == TERRAIN_WATER
        self.static_tree[idx] = objs == OBJ_TREE
        self.static_stone[idx] = objs == OBJ_STONE
        self.static_iron[idx] = objs == OBJ_IRON
        self.static_gold[idx] = objs == OBJ_GOLD
        self.oil_free[idx] = (oil > 0) & (play > 0)
        self.zombie_heat[idx] = zh
        self.choke_band[idx] = ch
        self.outer_dir[idx] = od
        self.has_cc[idx] = hcc
        self.cur_theme_id[idx] = self.pool_theme_id[p_idx]
        self.blueprint[idx] = bp
        self.bp_wall_dil[idx] = self._conv2d_same((bp[:, 4] > 0.5).float(), self.fp_ker[3]) > 0.5
        bp0 = bp[:, 0]
        b1 = self._conv2d_same((bp0 > 0.90).float(), self.fp_ker[2]) > 3.5
        b2 = self._conv2d_same(((bp0 > 0.68) & (bp0 < 0.88) & ((bp0 - 0.78).abs() < 0.05)).float(), self.fp_ker[2]) > 3.5
        self.bp_house_exact[idx] = b1 | b2
        self.bp_farm_exact[idx] = self._conv2d_same((bp[:, 3] > 0.90).float(), self.fp_ker[2]) > 3.5

        # Clear dynamic grids
        for t in (
            self.occ, self.occ_margin, self.b_house, self.house_centers, self.b_prod, self.b_func,
            self.b_power, self.b_def, self.b_wall, self.energy, self.farm_claimed,
            self.market_aura, self.bank_aura, self.wh_aura,
        ):
            t[idx] = False
        self.prod_food_map[idx] = 0.0
        self.prod_res_map[idx] = 0.0
        self.tower_cov[idx] = 0
        self.cat_centers[idx] = False

        # Place initial center Command Center (5x5, r=14 energy) or anchor Tesla Tower (2x2, r=13 energy) for expansions
        is_cc_m = hcc > 0.5
        cc_idx = idx[is_cc_m]
        ex_idx = idx[~is_cc_m]
        if cc_idx.numel() > 0:
            self.occ[cc_idx, 21:26, 21:26] = True
            self.occ_margin[cc_idx, 21:26, 21:26] = True  # CommandCenter has BuildingMargin=1 in vanilla ZXRules
            self.b_power[cc_idx, 21:26, 21:26] = True
            self.static_blocked[cc_idx, 21:26, 21:26] = False
            self.energy[cc_idx] = (self.rr_center <= CC_ENERGY_R).unsqueeze(0).expand(cc_idx.numel(), -1, -1)
        if ex_idx.numel() > 0:
            # For expansion / city-hub-centered patches, avoid stamping the anchor Tesla right on top of a
            # reserved M/B/W 3x3 core so the policy can build Market & Bank squarely on the planned cores!
            cand_offs = ((0, 0), (-5, 0), (5, 0), (0, -5), (0, 5), (-4, -4), (4, 4), (-4, 4), (4, -4), (-7, 0), (7, 0))
            for k_e in range(ex_idx.numel()):
                bi = int(ex_idx[k_e].item())
                res_m = self.blueprint[bi, 2] > 0.5
                blk_m = self.static_blocked[bi]
                ty, tx = 23, 23
                if res_m[23:25, 23:25].any():
                    for dy_o, dx_o in cand_offs[1:]:
                        ny, nx = 23 + dy_o, 23 + dx_o
                        if not (blk_m[ny : ny + 2, nx : nx + 2].any() or res_m[ny : ny + 2, nx : nx + 2].any()):
                            ty, tx = ny, nx
                            break
                self.occ[bi, ty : ty + 2, tx : tx + 2] = True
                self.b_power[bi, ty : ty + 2, tx : tx + 2] = True
                self.static_blocked[bi, ty : ty + 2, tx : tx + 2] = False
                rr_t = torch.hypot(self.xx.float() - (tx + 0.5), self.yy.float() - (ty + 0.5))
                self.energy[bi] = rr_t <= TESLA_ENERGY_R

        # Optional 25% co-op ally interference: sprinkle 1..2 pre-existing 3x3/2x2 ally structures on valid powered land
        if self.ally_interference_prob > 0.0:
            ally_m = torch.rand(n, generator=self.rng, device=self.device) < self.ally_interference_prob
            a_idx = idx[ally_m]
            if a_idx.numel() > 0:
                for _ in range(2):
                    ay = torch.randint(10, 36, (a_idx.numel(),), generator=self.rng, device=self.device)
                    ax = torch.randint(10, 36, (a_idx.numel(),), generator=self.rng, device=self.device)
                    for k in range(a_idx.numel()):
                        bi = int(a_idx[k].item())
                        y0, x0 = int(ay[k].item()), int(ax[k].item())
                        if not (self.static_blocked[bi, y0 : y0 + 2, x0 : x0 + 2].any() or self.occ[bi, y0 : y0 + 2, x0 : x0 + 2].any()):
                            if self.energy[bi, y0, x0]:
                                self.occ[bi, y0 : y0 + 2, x0 : x0 + 2] = True
                                self.occ_margin[bi, y0 : y0 + 2, x0 : x0 + 2] = True
                                self.b_func[bi, y0 : y0 + 2, x0 : x0 + 2] = True

        # Reset episode accumulators & build sequence
        self.step_idx[idx] = 0
        self.total_gold_8h[idx] = 200.0
        self.total_food_prod[idx] = 20.0
        self.total_food_saved[idx] = 0.0
        self.total_res_prod[idx] = 0.0
        self.n_houses[idx] = 0.0
        self.n_farms[idx] = 0.0
        self.farm_food_sum[idx] = 0.0
        self.nonfarm_grass_cells[idx] = 0.0
        self.nonfarm_total_cells[idx] = 0.0
        self.econ_choke_cells[idx] = 0.0
        self.n_failed_key[idx] = 0.0
        self.ep_exposure[idx] = 0.0
        self.ep_def_score[idx] = 0.0
        self.n_placed[idx] = 0.0
        self.n_wall_tiles[idx] = 0.0
        self.n_wall_anchored[idx] = 0.0
        self.bp_core_hits[idx] = 0.0
        self.bp_core_total[idx] = 0.0
        self.mid_wave_done[idx] = False

        # Sample asymmetric troop-clearing focus direction (`ctrl_focus_ang`) — 70% aligned toward nearby Stone/Tree
        # or M∩B blueprint hub (mirroring Micro v4 clearing the priority resource pocket early with 0 Ballistas!),
        # and an opposite/flank lagging sector (`ctrl_lag_ang`) that stays uncleared until midgame or fortified!
        rand_focus = (torch.rand(n, generator=self.rng, device=self.device) * 2.0 - 1.0) * math.pi
        res_cue = self.static_stone[idx].float() * 3.0 + self.static_tree[idx].float() * 1.2 + (self.blueprint[idx, 0] >= 0.40).float() * 0.5
        in_ring = ((self.rr_center >= 10.0) & (self.rr_center <= 23.0)).float().unsqueeze(0)
        w_cue = res_cue * in_ring
        has_cue = w_cue.sum(dim=(-2, -1)) > 1.0
        cue_vx = (w_cue * torch.cos(self.ang_center).unsqueeze(0)).sum(dim=(-2, -1))
        cue_vy = (w_cue * torch.sin(self.ang_center).unsqueeze(0)).sum(dim=(-2, -1))
        cue_ang = torch.atan2(cue_vy, cue_vx) + (torch.rand(n, generator=self.rng, device=self.device) - 0.5) * 0.45
        use_cue = has_cue & (torch.rand(n, generator=self.rng, device=self.device) < 0.70)
        self.ctrl_focus_ang[idx] = torch.where(use_cue, cue_ang, rand_focus)
        lag_off = math.pi * (0.65 + 0.70 * torch.rand(n, generator=self.rng, device=self.device))
        self.ctrl_lag_ang[idx] = self.ctrl_focus_ang[idx] + lag_off

        self._wall_preview[idx] = self._compute_wall_span_preview(self.static_blocked[idx], max_half=9)

        self._build_episode_sequences(idx)
        self.cur_type[idx] = self.seq[idx, 0]

        self._refresh_legal_and_preview()
        self._cached_obs = self._build_obs()
        return self._cached_obs

    def _refresh_legal_and_preview(self) -> None:
        """Vectorized computation of exact `legal_mask` and vanilla mouse-hover `hover_preview` per active category."""
        B, S = self.B, PATCH_SIZE
        legal = torch.zeros((B, S, S), dtype=torch.bool, device=self.device)
        preview = torch.zeros((B, S, S), dtype=torch.float32, device=self.device)

        solid = (self.static_blocked | self.occ | self.farm_claimed).float()
        solid_house = (self.static_blocked | self.occ).float()
        energy_f = self.energy.float()
        # Exact vanilla `BuildingMargin=1` symmetric check (`Structure.CanBePlacedAtSubCell`):
        # - `forbid_by_existing_margin`: Enlarge(1) of already-placed `BuildingMargin=1` structures (CC/Market/Bank/etc.)
        # - `forbid_for_margin_new`: Enlarge(1) of ALL already-placed non-wall buildings (so 3x3 Market/Bank requires 5x5 clear!)
        k_m1 = self.fp_ker[3]
        forbid_by_existing_margin = (self._conv2d_same(self.occ_margin.float(), k_m1) > 0.5).float()
        forbid_for_margin_new = (self._conv2d_same((self.occ & (~self.b_wall)).float(), k_m1) > 0.5).float()

        for cat in range(NUM_BLDG_TYPES):
            m = self.cur_type == cat
            if not m.any():
                continue
            sub_idx = torch.nonzero(m, as_tuple=False).squeeze(-1)
            fp = BLDG_FOOTPRINT[cat]
            ker = self.fp_ker[fp]
            fp_area = float(fp * fp)

            # 1. Footprint in-bounds, completely unobstructed, and inside energy grid (Walls may span 1 cell outside? Keep powered!)
            # Note: OilPlatform may overlap the oil tile (which is walkable), Farm cannot overlap already-claimed Farm plots
            sol_sum = self._conv2d_same(solid[sub_idx], ker)
            eng_sum = self._conv2d_same(energy_f[sub_idx], ker)
            ok = self.bounds_mask[fp].unsqueeze(0) & (sol_sum < 0.5) & (eng_sum >= (fp_area - 0.5 if cat != B_WALL else 0.5))
            if cat != B_WALL:
                m_blk = forbid_for_margin_new[sub_idx] if BLDG_MARGIN[cat] > 0 else forbid_by_existing_margin[sub_idx]
                ok = ok & (self._conv2d_same(m_blk, ker) < 0.5)

            # 2. Category-specific exclusion radii
            if cat in self.k_excl:
                ex_cnt = self._conv2d_same(self.cat_centers[sub_idx, cat].float(), self.k_excl[cat])
                ok = ok & (ex_cnt < 0.5)

            # 3. Category-specific legality + vanilla mouse-hover instant yield preview
            prev = torch.zeros_like(sol_sum)
            if cat == B_HOUSE:
                # Exact vanilla housing street-access rule: an interior house in a flush 2xN double-row strip
                # touches 3 neighbors (6 blocked cells) leaving EXACTLY 2 free orthogonal street cells!
                # (`>= 1.5` allows 2xN strips of unlimited length N; `<= 2.5` blocks any 3rd sandwiched row.)
                free_for_walk = (1.0 - solid_house[sub_idx])
                perim_free = self._conv2d_same(free_for_walk, self.k_house_perim)
                ok = ok & (perim_free >= 1.5)
                ex_hc = self.house_centers[sub_idx]
                if ex_hc.any():
                    tight_hc = (ex_hc & (perim_free <= 2.5)).float()
                    if tight_hc.any():
                        near_tight = self._conv2d_same(tight_hc, self.k_house_touch)
                        ok = ok & (near_tight < 0.5)
                # Subtle hover cue for already-built Market/Bank aura (vanilla highlights green circle when hovering a tent!)
                prev = 0.5 * self.market_aura[sub_idx].float() + 0.5 * self.bank_aura[sub_idx].float()

            elif cat == B_HUNTER:
                food_pot = (
                    self.static_grass[sub_idx].float() * 0.9
                    + self.static_tree[sub_idx].float() * 1.1
                    + self.static_water[sub_idx].float() * 1.6
                ) * (1.0 - self.occ[sub_idx].float())
                fy = self._conv2d_same(food_pot, self.k_hunter).clamp(0.0, 22.0)
                ok = ok & (fy >= 3.0)
                prev = fy / 22.0

            elif cat == B_FARM:
                farm_avail = (~self.static_blocked[sub_idx]) & (~self.occ[sub_idx]) & (~self.farm_claimed[sub_idx])
                cell_val = (self.static_grass[sub_idx].float() * 2.0 + self.static_earth[sub_idx].float() * 1.0) * farm_avail.float()
                fy = self._conv2d_same(cell_val, self.k_farm).clamp(0.0, 64.0)
                near_grass = self._conv2d_same(self.static_grass[sub_idx].float(), self.k_enlarge1_2x2)
                ok = ok & (fy >= 8.0) & (near_grass >= 0.5)
                prev = fy / 64.0

            elif cat == B_SAWMILL:
                wy = self._conv2d_same(self.static_tree[sub_idx].float(), self.k_sawmill).clamp(0.0, 20.0)
                near_tree = self._conv2d_same(self.static_tree[sub_idx].float(), self.k_enlarge1_2x2)
                ok = ok & (wy >= 2.0) & (near_tree >= 0.5)
                prev = wy / 20.0

            elif cat == B_QUARRY_STONE:
                sy = self._conv2d_same(self.static_stone[sub_idx].float(), self.k_adj_2x2) * 2.0
                gy = self._conv2d_same(self.static_gold[sub_idx].float(), self.k_adj_2x2) * 1.5
                qy = (sy + gy).clamp(0.0, 14.0)
                ok = ok & (qy >= 1.5)
                prev = qy / 14.0

            elif cat == B_QUARRY_IRON:
                iy = (self._conv2d_same(self.static_iron[sub_idx].float(), self.k_adj_2x2) * 2.0).clamp(0.0, 12.0)
                ok = ok & (iy >= 1.5)
                prev = iy / 12.0

            elif cat == B_OIL:
                oy = self._conv2d_same(self.oil_free[sub_idx].float(), self.k_oil_touch)
                ok = ok & (oy >= 0.5)
                prev = (oy >= 0.5).float()

            elif cat == B_TESLA:
                # Never waste Teslas inside CC's inner core (`r < 7.0`, matching exact `CC_ENERGY_R=11.0`) when outer spots exist!
                is_cc_t = (self.has_cc[sub_idx] > 0.5).view(-1, 1, 1)
                ok_outer_t = ok & ((~is_cc_t) | (self.rr_center.unsqueeze(0) >= 7.0))
                has_outer_t = ok_outer_t.view(sub_idx.numel(), -1).any(dim=1).view(-1, 1, 1)
                ok = torch.where(has_outer_t, ok_outer_t, ok)

                unpow = (~self.energy[sub_idx]).float()
                zero_saw_t = (~self.cat_centers[sub_idx, B_SAWMILL].view(sub_idx.numel(), -1).any(dim=1)).view(-1, 1, 1)
                zero_qry_t = (
                    ~(self.cat_centers[sub_idx, B_QUARRY_STONE] | self.cat_centers[sub_idx, B_QUARRY_IRON])
                    .view(sub_idx.numel(), -1)
                    .any(dim=1)
                ).view(-1, 1, 1)
                need_fm_t = (self.n_farms[sub_idx] < 2.0).view(-1, 1, 1)
                w_tree = torch.where(zero_saw_t, 6.0, 0.8)
                w_ore = torch.where(zero_qry_t, 5.0, 2.0)
                w_grass = torch.where(need_fm_t, 2.2, 0.5)
                val_tile = unpow * (
                    (~self.static_blocked[sub_idx]).float() * 1.0
                    + self.static_grass[sub_idx].float() * w_grass
                    + self.static_tree[sub_idx].float() * w_tree
                    + (self.static_stone[sub_idx] | self.static_iron[sub_idx]).float() * w_ore
                    + self.oil_free[sub_idx].float() * 3.0
                )
                gain = self._conv2d_same(val_tile, self.k_tesla_pow)
                ok = ok & (gain >= 2.0)
                prev = (gain / 220.0).clamp(0.0, 1.0)

            elif cat == B_MARKET:
                uncov_h = (self.house_centers[sub_idx] & (~self.market_aura[sub_idx])).float()
                cov = self._conv2d_same(uncov_h, self.k_aura_13)
                prev = (cov / 80.0).clamp(0.0, 1.0)

            elif cat == B_BANK:
                uncov_h = (self.house_centers[sub_idx] & (~self.bank_aura[sub_idx])).float()
                cov = self._conv2d_same(uncov_h, self.k_aura_13)
                prev = (cov / 80.0).clamp(0.0, 1.0)

            elif cat == B_WAREHOUSE:
                uncov_p = (~self.wh_aura[sub_idx]).float() * (self.prod_food_map[sub_idx] + self.prod_res_map[sub_idx] * 2.5)
                cov = self._conv2d_same(uncov_p, self.k_aura_13)
                prev = (cov / 160.0).clamp(0.0, 1.0)

            elif cat == B_WALL:
                # Match live `find_anchored_wall_line` clearance from CC so walls defend the city instead of hugging the 5x5 CC
                is_cc_sub = (self.has_cc[sub_idx] > 0.5).view(-1, 1, 1)
                ok = ok & ((~is_cc_sub) | (self.rr_center.unsqueeze(0) >= 7.5))
                # Pure-geometry preview cached on reset & wall placement: shortest cliff-to-cliff span (`<= 18`)
                prev = self._wall_preview[sub_idx]

            elif cat == B_TOWER:
                tc = self.tower_cov[sub_idx]
                w_cov = torch.where(tc == 0, 1.0, torch.where(tc == 1, 0.35, 0.0))
                tgt_val = w_cov * (self.b_wall[sub_idx].float() * 2.0 + self.zombie_heat[sub_idx] * 0.9 + self.choke_band[sub_idx] * 0.4)
                prev = (self._conv2d_same(tgt_val, self.k_tower_rng) / 30.0).clamp(0.0, 1.0)

            legal[sub_idx] = ok
            preview[sub_idx] = prev * ok.float()

        self._cached_legal = legal
        self._cached_preview = preview

    def _compute_control_and_live_zheat(self, prog: torch.Tensor, exp_f: torch.Tensor) -> Tuple[torch.Tensor, torch.Tensor]:
        """Computes `[B, 48, 48]` `defended_control_field` (`ch28`, friendly troop guard + tower coverage)
        and dynamically cleared `live_zheat` (troops/towers clear wild zombies inside their active perimeter!)."""
        B = self.B
        p_v = prog.view(B, 1, 1)
        ang_g = self.ang_center.unsqueeze(0)  # [1, 48, 48]
        cos_foc = torch.cos(ang_g - self.ctrl_focus_ang.view(B, 1, 1))
        cos_lag = torch.cos(ang_g - self.ctrl_lag_ang.view(B, 1, 1))

        # Starting 4R+1S clears outward along `ctrl_focus_ang` to r=19..22 early (unlocking starter Stone/Wood with 0 turrets!),
        # while `ctrl_lag_ang` stays conservative (r=11.5..14) until army grows (`prog`) or towers/walls fortify it!
        base_r = 13.8 + 11.0 * p_v
        foc_push = 5.2 * (cos_foc - 0.15).clamp(min=0.0) * (1.0 - 0.35 * p_v)
        lag_drag = 3.2 * (cos_lag - 0.25).clamp(min=0.0) * (1.0 - 1.45 * p_v).clamp(min=0.0)
        r_troop_cc = base_r + foc_push - lag_drag

        # Expansion patches (`has_cc < 0.5`): troop vanguard covers powered hub + progressive perimeter
        pow_dil = (F.max_pool2d(self.energy.float().unsqueeze(1), kernel_size=7, stride=1, padding=3).squeeze(1) > 0.5).float()
        troop_cc = ((r_troop_cc - self.rr_center.unsqueeze(0)) / 2.5).clamp(0.0, 1.0)
        troop_ex = torch.maximum(((13.0 + 11.0 * p_v - self.rr_center.unsqueeze(0)) / 2.5).clamp(0.0, 1.0), pow_dil * 0.85)
        is_cc_v = (self.has_cc > 0.5).view(B, 1, 1)
        troop_ctrl = torch.where(is_cc_v, troop_cc, troop_ex)

        twr_f = (self.tower_cov > 0).float()
        raw_ctrl = torch.maximum(troop_ctrl, twr_f)
        # Active troop/tower control clears wild static zombies deep inside the controlled ring (`raw_ctrl >= 0.72`),
        # while zombies outside troop cover (`raw_ctrl < 0.45`) remain live threats!
        clr_atten = (1.0 - ((raw_ctrl - 0.40) / 0.45).clamp(0.0, 1.0))
        live_zh = self.zombie_heat * clr_atten
        # Subtract residual border threat pressure from unfortified troop fringe (1:1 with `live_placement_controller.py`)
        ctrl_field = (raw_ctrl - 0.75 * live_zh * (1.0 - twr_f)).clamp(0.0, 1.0) * exp_f
        return ctrl_field, live_zh

    def _build_obs(self) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        B, S = self.B, PATCH_SIZE
        prog = (self.step_idx.float() / self.seq_len.float().clamp(min=1.0)).clamp(0.0, 1.0)

        if self.fog_progressive:
            vis_r = (16.5 + 15.0 * prog).view(B, 1, 1)
            explored = (self.rr_center.unsqueeze(0) <= vis_r) | self.energy
        else:
            explored = torch.ones((B, S, S), dtype=torch.bool, device=self.device)
        exp_f = explored.float()
        ctrl_field, live_zh = self._compute_control_and_live_zheat(prog, exp_f)

        # Stack 29 local channels: 23 fog-masked live channels + 5 MasterBlueprint channels (23..27) + 1 DefendedControlField (28)
        grid = torch.stack(
            [
                self.static_blocked.float() * exp_f,
                self.static_grass.float() * exp_f,
                self.static_tree.float() * exp_f,
                self.static_stone.float() * exp_f,
                self.static_iron.float() * exp_f,
                self.static_gold.float() * exp_f,
                self.oil_free.float() * exp_f,
                exp_f,
                self.b_house.float(),
                self.b_prod.float(),
                self.b_func.float(),
                self.b_power.float(),
                self.b_def.float(),
                self.energy.float(),
                self.market_aura.float(),
                self.bank_aura.float(),
                self.wh_aura.float(),
                live_zh * exp_f,
                self.farm_claimed.float(),
                self.dist_center.unsqueeze(0).expand(B, -1, -1),
                self._cached_legal.float(),
                self._cached_preview,
                self.choke_band * exp_f,
                self.blueprint[:, 0],
                self.blueprint[:, 1],
                self.blueprint[:, 2],
                self.blueprint[:, 3],
                self.blueprint[:, 4],
                ctrl_field,
            ],
            dim=1,
        )  # [B, 29, 48, 48]

        # Build 42-dim conditioning vector
        cond = torch.zeros((B, COND_DIM), dtype=torch.float32, device=self.device)
        b_idx = torch.arange(B, device=self.device)
        cond[b_idx, self.cur_type] = 1.0

        # Remaining queue counts (12-dim standalone macro-intent proxy -> replaced by projected `h_macro` in Stage-2 fusion)
        pos = torch.arange(MAX_SEQ_LEN, device=self.device).unsqueeze(0)
        rem_mask = (pos >= self.step_idx.unsqueeze(1)) & (pos < self.seq_len.unsqueeze(1))
        rem_types = self.seq
        def _rem(cats: Tuple[int, ...], scale: float) -> torch.Tensor:
            cm = torch.zeros_like(rem_mask)
            for c in cats:
                cm = cm | (rem_types == c)
            return ((cm & rem_mask).float().sum(dim=1) / scale).clamp(0.0, 2.0)

        cond[:, 16] = _rem((B_HOUSE,), 80.0)
        cond[:, 17] = _rem((B_HUNTER,), 4.0)
        cond[:, 18] = _rem((B_FARM,), 5.0)
        cond[:, 19] = _rem((B_SAWMILL,), 3.0)
        cond[:, 20] = _rem((B_QUARRY_STONE, B_QUARRY_IRON), 3.0)
        cond[:, 21] = _rem((B_OIL,), 2.0)
        cond[:, 22] = _rem((B_TESLA,), 9.0)
        cond[:, 23] = _rem((B_MILL,), 4.0)
        cond[:, 24] = _rem((B_WORKSHOP, B_BARRACKS), 4.0)
        cond[:, 25] = _rem((B_MARKET,), 1.0)
        cond[:, 26] = _rem((B_BANK,), 1.0)
        cond[:, 27] = _rem((B_WAREHOUSE, B_WALL, B_TOWER), 6.0)

        # 6 global progress/scarcity scalars
        walk_cnt = (~self.static_blocked).float().sum(dim=(-2, -1)).clamp(min=100.0)
        food_need = (self.n_houses * HOUSE_BASE_FOOD_NEED - self.total_food_saved).clamp(min=1.0)
        food_scarc = (1.0 - self.total_food_prod / (food_need + 20.0)).clamp(0.0, 1.0)
        cond[:, 28] = prog
        cond[:, 29] = self.has_cc
        cond[:, 30] = (self.cur_type >= NUM_ECON_TYPES).float()
        cond[:, 31] = food_scarc
        cond[:, 32] = (1.0 - self.energy.float().sum(dim=(-2, -1)) / (walk_cnt + 200.0)).clamp(0.0, 1.0)
        cond[:, 33] = (self.occ.float().sum(dim=(-2, -1)) / walk_cnt).clamp(0.0, 1.0)

        # 8-direction outer-window threat summary
        cond[:, 34:42] = self.outer_dir
        return grid, cond, self._cached_legal.clone()

    def step(self, actions: torch.Tensor) -> Tuple[Tuple[torch.Tensor, torch.Tensor, torch.Tensor], torch.Tensor, torch.Tensor, Dict[str, torch.Tensor]]:
        """Executes flat cell index actions `[B]` in `0..2303` (`y = a // 48, x = a % 48`)."""
        B, S = self.B, PATCH_SIZE
        rewards = torch.zeros(B, dtype=torch.float32, device=self.device)
        is_def_step = self.cur_type >= NUM_ECON_TYPES

        ay = (actions // S).clamp(0, S - 1)
        ax = (actions % S).clamp(0, S - 1)
        has_any_legal = self._cached_legal.view(B, -1).any(dim=1)
        b_idx = torch.arange(B, device=self.device)
        chosen_ok = self._cached_legal[b_idx, ay, ax]

        # If a caller passed an illegal cell while at least one legal cell exists, snap to first legal cell
        need_snap = has_any_legal & (~chosen_ok)
        if need_snap.any():
            first_ok = self._cached_legal[need_snap].view(-1, S * S).float().argmax(dim=1)
            ay[need_snap] = first_ok // S
            ax[need_snap] = first_ok % S

        # Batch-level loops by building category (<= 16 fast ops; disk stamps vectorized via conv2d!)
        # 1. Placement failure penalty (no legal spot left on map)
        fail_m = ~has_any_legal
        if fail_m.any():
            is_key = (self.cur_type == B_HOUSE) | (self.cur_type == B_FARM) | (self.cur_type == B_MARKET) | (self.cur_type == B_BANK) | (self.cur_type == B_WORKSHOP) | (self.cur_type == B_BARRACKS)
            rewards[fail_m] -= torch.where(is_key[fail_m], 2.5, 0.8)
            self.n_failed_key[fail_m & is_key] += 1.0

        ok_m = has_any_legal
        if ok_m.any():
            ok_idx = torch.nonzero(ok_m, as_tuple=False).squeeze(-1)
            # Authentic troop-control & WatchRange / Quarry-noise aggro destruction check BEFORE stamping buildings:
            # Dropping an unguarded economy/power building outside `defended_control_field` within 5 cells of live
            # uncleared zombies wakes them and gets the building bitten/destroyed (zero yield + -2.2 outcome loss),
            # whereas a troop-cleared Stone pocket (`ctrl >= 0.45`) with 0 Ballistas builds 100% safely!
            prog_s = (self.step_idx.float() / self.seq_len.float().clamp(min=1.0)).clamp(0.0, 1.0)
            if self.fog_progressive:
                vis_rs = (16.5 + 15.0 * prog_s).view(B, 1, 1)
                exp_s = ((self.rr_center.unsqueeze(0) <= vis_rs) | self.energy).float()
            else:
                exp_s = torch.ones((B, S, S), dtype=torch.float32, device=self.device)
            ctrl_all, live_zh_all = self._compute_control_and_live_zheat(prog_s, exp_s)
            ar_ok = torch.arange(ok_idx.numel(), device=self.device)
            ok_cats_raw = self.cur_type[ok_idx]
            ok_ctrl = ctrl_all[ok_idx, ay[ok_idx], ax[ok_idx]]
            ok_in_twr_raw = self.tower_cov[ok_idx, ay[ok_idx], ax[ok_idx]] > 0
            z_near_5 = F.max_pool2d(live_zh_all[ok_idx].unsqueeze(1), kernel_size=11, stride=1, padding=5).squeeze(1)[
                ar_ok, ay[ok_idx], ax[ok_idx]
            ]
            is_econ_raw = ok_cats_raw < NUM_ECON_TYPES
            is_noisy_ext = (
                (ok_cats_raw == B_QUARRY_STONE)
                | (ok_cats_raw == B_QUARRY_IRON)
                | (ok_cats_raw == B_SAWMILL)
                | (ok_cats_raw == B_OIL)
                | (ok_cats_raw == B_MILL)
            )
            is_prot_raw = (ok_ctrl >= 0.45) | ok_in_twr_raw
            aggro_thresh = torch.where(is_noisy_ext, torch.full_like(z_near_5, 0.34), torch.full_like(z_near_5, 0.42))
            bitten_unguarded = is_econ_raw & (~is_prot_raw) & (z_near_5 >= aggro_thresh)
            if bitten_unguarded.any():
                bit_bi = ok_idx[bitten_unguarded]
                rewards[bit_bi] -= 2.2
                self.ep_exposure[bit_bi] += 1.5
                ok_idx = ok_idx[~bitten_unguarded]

        if ok_m.any() and ok_idx.numel() > 0:
            # Vectorized one-hot center impulse map `[N_ok, 48, 48]`
            imp_all = torch.zeros((ok_idx.numel(), S, S), dtype=torch.float32, device=self.device)
            imp_all[torch.arange(ok_idx.numel(), device=self.device), ay[ok_idx], ax[ok_idx]] = 1.0
            ok_cats = self.cur_type[ok_idx]
            ok_prev = self._cached_preview[ok_idx, ay[ok_idx], ax[ok_idx]]
            ok_zh = live_zh_all[ok_idx, ay[ok_idx], ax[ok_idx]]
            ok_ctrl_surv = ctrl_all[ok_idx, ay[ok_idx], ax[ok_idx]]
            ok_in_twr = (self.tower_cov[ok_idx, ay[ok_idx], ax[ok_idx]] > 0) | (ok_ctrl_surv >= 0.45)

            # Stamp footprints per size (only 3 fast `conv2d` calls!)
            fp_mask_all = torch.zeros((ok_idx.numel(), S, S), dtype=torch.bool, device=self.device)
            for s in (1, 2, 3):
                sm = torch.zeros(ok_idx.numel(), dtype=torch.bool, device=self.device)
                for c in range(NUM_BLDG_TYPES):
                    if BLDG_FOOTPRINT[c] == s:
                        sm = sm | (ok_cats == c)
                if sm.any():
                    fp_mask_all[sm] = self._conv2d_same(imp_all[sm], self.fp_stamp_ker[s]) > 0.5

            self.occ[ok_idx] |= fp_mask_all
            has_m1 = torch.zeros(ok_idx.numel(), dtype=torch.bool, device=self.device)
            for c in range(NUM_BLDG_TYPES):
                if BLDG_MARGIN[c] > 0:
                    has_m1 = has_m1 | (ok_cats == c)
            if has_m1.any():
                self.occ_margin[ok_idx[has_m1]] |= fp_mask_all[has_m1]
            self.n_placed[ok_idx] += 1.0

            # Record per-category center impulses
            self.cat_centers[ok_idx, ok_cats, ay[ok_idx], ax[ok_idx]] = True

            # Shared pure-outcome grass & choke-band stats for non-farm econ buildings
            fp_f = fp_mask_all.float()
            fp_area_v = fp_f.sum(dim=(-2, -1)).clamp(min=1.0)
            is_nonfarm_econ = (ok_cats < NUM_ECON_TYPES) & (ok_cats != B_FARM)
            if is_nonfarm_econ.any():
                g_cov = (fp_mask_all[is_nonfarm_econ] & self.static_grass[ok_idx[is_nonfarm_econ]]).float().sum(dim=(-2, -1))
                self.nonfarm_grass_cells[ok_idx[is_nonfarm_econ]] += g_cov
                self.nonfarm_total_cells[ok_idx[is_nonfarm_econ]] += fp_area_v[is_nonfarm_econ]

            is_econ = ok_cats < NUM_ECON_TYPES
            if is_econ.any():
                ec_i = ok_idx[is_econ]
                # Track telemetry only — ZERO preset choke-band penalty! Blocking a choke hurts naturally in the zombie breach simulation.
                self.econ_choke_cells[ec_i] += (fp_f[is_econ] * (self.choke_band[ec_i] > 0.35).float()).sum(dim=(-2, -1))

            # Mild immediate aggro penalty for dropping uncovered fragile buildings directly on top of active zombies
            is_fragile = is_econ & (
                (ok_cats == B_HOUSE) | (ok_cats == B_MILL) | (ok_cats == B_WORKSHOP) | (ok_cats == B_BARRACKS)
                | (ok_cats == B_MARKET) | (ok_cats == B_BANK) | (ok_cats == B_WAREHOUSE)
            )
            is_ext = is_econ & (~is_fragile) & (ok_cats != B_TESLA)
            exp_pen = torch.zeros(ok_idx.numel(), dtype=torch.float32, device=self.device)
            exp_pen = torch.where(is_fragile & (~ok_in_twr), 0.75 * ok_zh, exp_pen)
            exp_pen = torch.where(is_ext & (~ok_in_twr), 0.30 * ok_zh, exp_pen)
            rewards[ok_idx] -= exp_pen
            self.ep_exposure[ok_idx] += torch.where(is_econ & (~ok_in_twr), ok_zh, torch.zeros_like(ok_zh))

            # Category-specific state updates & pure-outcome delta rewards
            def _sub(cat_id: int):
                cm = ok_cats == cat_id
                if not cm.any():
                    return None
                return cm, ok_idx[cm], imp_all[cm], fp_mask_all[cm], ok_prev[cm]

            r = _sub(B_HOUSE)
            if r is not None:
                cm, bi, imp, fpm, _ = r
                self.b_house[bi] |= fpm
                self.house_centers[bi, ay[bi], ax[bi]] = True
                in_m = self.market_aura[bi, ay[bi], ax[bi]].float()
                in_b = self.bank_aura[bi, ay[bi], ax[bi]].float()
                dg = HOUSE_BASE_GOLD_8H * (1.0 + 0.30 * in_b)
                dfs = HOUSE_BASE_FOOD_NEED * (0.20 * in_m)
                self.n_houses[bi] += 1.0
                self.total_gold_8h[bi] += dg
                self.total_food_saved[bi] += dfs
                bp_dual = (self.blueprint[bi, 0, ay[bi], ax[bi]] >= 0.40).float()
                bp_exact = self.bp_house_exact[bi, ay[bi], ax[bi]].float()
                bps = float(self.bp_shaping_scale)
                rewards[bi] += 0.025 * dg + 0.09 * dfs + bps * (0.15 * bp_dual + 0.40 * bp_exact)

            r = _sub(B_HUNTER)
            if r is not None:
                _, bi, _, fpm, pv = r
                fy = pv * 22.0
                in_w = self.wh_aura[bi, ay[bi], ax[bi]].float()
                df = fy * (1.0 + 0.20 * in_w)
                self.b_prod[bi] |= fpm
                self.prod_food_map[bi, ay[bi], ax[bi]] += fy
                self.total_food_prod[bi] += df
                rewards[bi] += 0.045 * df

            r = _sub(B_FARM)
            if r is not None:
                _, bi, imp, fpm, pv = r
                fy = pv * 64.0
                in_w = self.wh_aura[bi, ay[bi], ax[bi]].float()
                df = fy * (1.0 + 0.20 * in_w)
                self.b_prod[bi] |= fpm
                self.prod_food_map[bi, ay[bi], ax[bi]] += fy
                # Claim all unoccupied non-blocked tiles in the Farm's r=4.2 tilled ring (matches vanilla!)
                ring = self._conv2d_same(imp, self.k_farm_stamp) > 0.5
                self.farm_claimed[bi] |= ring & (~self.static_blocked[bi]) & (~self.occ[bi])
                self.n_farms[bi] += 1.0
                self.farm_food_sum[bi] += fy
                self.total_food_prod[bi] += df
                bp_fm = (self.blueprint[bi, 3, ay[bi], ax[bi]] >= 0.40).float()
                bp_fex = self.bp_farm_exact[bi, ay[bi], ax[bi]].float()
                bps = float(self.bp_shaping_scale)
                rewards[bi] += 0.055 * df + bps * (0.25 * bp_fm + 0.65 * bp_fex)

            r = _sub(B_SAWMILL)
            if r is not None:
                _, bi, _, fpm, pv = r
                wy = pv * 20.0
                in_w = self.wh_aura[bi, ay[bi], ax[bi]].float()
                dr = wy * (1.0 + 0.20 * in_w)
                self.b_prod[bi] |= fpm
                self.prod_res_map[bi, ay[bi], ax[bi]] += wy
                self.total_res_prod[bi] += dr
                rewards[bi] += 0.08 * dr

            for q_cat, q_scale, q_w in ((B_QUARRY_STONE, 14.0, 1.4), (B_QUARRY_IRON, 12.0, 1.5)):
                r = _sub(q_cat)
                if r is not None:
                    _, bi, _, fpm, pv = r
                    qy = pv * q_scale
                    in_w = self.wh_aura[bi, ay[bi], ax[bi]].float()
                    dr = qy * q_w * (1.0 + 0.20 * in_w)
                    self.b_prod[bi] |= fpm
                    self.prod_res_map[bi, ay[bi], ax[bi]] += qy * q_w
                    self.total_res_prod[bi] += dr
                    rewards[bi] += 0.08 * dr

            r = _sub(B_OIL)
            if r is not None:
                _, bi, imp, fpm, _ = r
                oy = torch.full((bi.numel(),), 10.0, dtype=torch.float32, device=self.device)
                in_w = self.wh_aura[bi, ay[bi], ax[bi]].float()
                dr = oy * 1.5 * (1.0 + 0.20 * in_w)
                self.b_prod[bi] |= fpm
                self.prod_res_map[bi, ay[bi], ax[bi]] += oy * 1.5
                claimed_oil = self._conv2d_same(imp, self.k_oil_stamp) > 0.5
                self.oil_free[bi] &= ~claimed_oil
                self.total_res_prod[bi] += dr
                rewards[bi] += 0.08 * dr

            r = _sub(B_TESLA)
            if r is not None:
                _, bi, imp, fpm, pv = r
                self.b_power[bi] |= fpm
                new_pow = (self._conv2d_same(imp, self.k_tesla_stamp) > 0.5) & (~self.energy[bi])
                self.energy[bi] |= new_pow
                bps = float(self.bp_shaping_scale)
                new_dual = (new_pow & (self.blueprint[bi, 0] >= 0.40)).float().sum(dim=(-2, -1))
                new_res = (new_pow & (self.blueprint[bi, 2] > 0.45)).float().sum(dim=(-2, -1))
                # Pure-outcome critical resource unlocking: powering unpowered trees/ore/meadow while extractors are missing!
                zero_saw_r = (~self.cat_centers[bi, B_SAWMILL].view(bi.numel(), -1).any(dim=1)).float()
                zero_qry_r = (
                    ~(self.cat_centers[bi, B_QUARRY_STONE] | self.cat_centers[bi, B_QUARRY_IRON])
                    .view(bi.numel(), -1)
                    .any(dim=1)
                ).float()
                need_fm_r = (self.n_farms[bi] < 2.0).float()
                new_trees = (new_pow & self.static_tree[bi]).float().sum(dim=(-2, -1)).clamp(max=25.0)
                new_ore = (new_pow & (self.static_stone[bi] | self.static_iron[bi])).float().sum(dim=(-2, -1)).clamp(max=16.0)
                new_grass = (new_pow & self.static_grass[bi]).float().sum(dim=(-2, -1)).clamp(max=60.0)
                res_unlock_bon = (
                    0.035 * new_trees * zero_saw_r
                    + 0.045 * new_ore * zero_qry_r
                    + 0.012 * new_grass * need_fm_r
                )
                # Physical early-game exposure risk: before walls are up, stretching Teslas beyond r=13.5 or
                # into high zombie heat exposes undefended structures to stray-zombie leaks (mirrors live Run 28).
                early_t = ((self.has_cc[bi] > 0.5) & (self.step_idx[bi] < 38) & (self.n_wall_tiles[bi] < 4)).float()
                r_t = self.rr_center[ay[bi], ax[bi]]
                zh_t = self.zombie_heat[bi, ay[bi], ax[bi]]
                early_pen = early_t * (0.30 * (r_t - 13.5).clamp(min=0.0) + 1.80 * (zh_t - 0.12).clamp(min=0.0))
                rewards[bi] += 0.009 * (pv * 220.0) + res_unlock_bon + bps * 0.004 * (new_dual + 3.0 * new_res) - early_pen

            bps_all = float(self.bp_shaping_scale)
            for f_cat in (B_MILL, B_WORKSHOP, B_BARRACKS):
                r = _sub(f_cat)
                if r is not None:
                    _, bi, _, fpm, _ = r
                    self.b_func[bi] |= fpm
                    # Keep industrial/military buildings out of planned M∩B dual-aura housing districts
                    in_bp_dual = (self.blueprint[bi, 0, ay[bi], ax[bi]] >= 0.40).float()
                    rewards[bi] -= bps_all * 0.80 * in_bp_dual

            # Blueprint reserved-core preservation & non-farm meadow respect (balanced vs real economy/breach!)
            is_civic_core = (ok_cats == B_MARKET) | (ok_cats == B_BANK) | (ok_cats == B_WAREHOUSE)
            bp_res_ok = (self.blueprint[ok_idx, 2] > 0.45).float()
            bp_frm_ok = (self.blueprint[ok_idx, 3] > 0.40).float()
            non_civic = (~is_civic_core) & (ok_cats < NUM_ECON_TYPES)
            if non_civic.any():
                nc_i = ok_idx[non_civic]
                ov_res = (fp_f[non_civic] * bp_res_ok[non_civic]).sum(dim=(-2, -1))
                rewards[nc_i] -= bps_all * (1.80 * (ov_res > 0.5).float() + 0.30 * ov_res)
            non_farm_ec = (ok_cats < NUM_ECON_TYPES) & (ok_cats != B_FARM)
            if non_farm_ec.any():
                nf_i = ok_idx[non_farm_ec]
                hit_fm = (fp_f[non_farm_ec] * bp_frm_ok[non_farm_ec]).sum(dim=(-2, -1))
                rewards[nf_i] -= bps_all * 0.18 * hit_fm

            r = _sub(B_MARKET)
            if r is not None:
                _, bi, imp, fpm, pv = r
                self.b_func[bi] |= fpm
                aura = self._conv2d_same(imp, self.k_aura_13) > 0.5
                newly_h = (self.house_centers[bi] & (~self.market_aura[bi]) & aura).float().sum(dim=(-2, -1))
                self.market_aura[bi] |= aura
                dfs = newly_h * (HOUSE_BASE_FOOD_NEED * 0.20)
                self.total_food_saved[bi] += dfs
                on_core = (self.blueprint[bi, 2, ay[bi], ax[bi]] > 0.85).float()
                core_frac = (fpm.float() * (self.blueprint[bi, 2] > 0.45).float()).sum(dim=(-2, -1)) / 9.0
                has_core = (self.blueprint[bi, 2].amax(dim=(-2, -1)) > 0.85).float()
                self.bp_core_hits[bi] += on_core * has_core
                self.bp_core_total[bi] += has_core
                rewards[bi] += 0.10 * dfs + bps_all * 4.50 * core_frac

            r = _sub(B_BANK)
            if r is not None:
                _, bi, imp, fpm, _ = r
                self.b_func[bi] |= fpm
                aura = self._conv2d_same(imp, self.k_aura_13) > 0.5
                newly_h = (self.house_centers[bi] & (~self.bank_aura[bi]) & aura).float().sum(dim=(-2, -1))
                self.bank_aura[bi] |= aura
                dg = newly_h * (HOUSE_BASE_GOLD_8H * 0.30)
                self.total_gold_8h[bi] += dg
                on_core = (self.blueprint[bi, 2, ay[bi], ax[bi]] > 0.85).float()
                core_frac = (fpm.float() * (self.blueprint[bi, 2] > 0.45).float()).sum(dim=(-2, -1)) / 9.0
                has_core = (self.blueprint[bi, 2].amax(dim=(-2, -1)) > 0.85).float()
                self.bp_core_hits[bi] += on_core * has_core
                self.bp_core_total[bi] += has_core
                rewards[bi] += 0.030 * dg + bps_all * 4.50 * core_frac

            r = _sub(B_WAREHOUSE)
            if r is not None:
                _, bi, imp, fpm, _ = r
                self.b_func[bi] |= fpm
                aura = self._conv2d_same(imp, self.k_aura_13) > 0.5
                mask_new = (~self.wh_aura[bi]) & aura
                df = (self.prod_food_map[bi] * mask_new.float()).sum(dim=(-2, -1)) * 0.20
                dr = (self.prod_res_map[bi] * mask_new.float()).sum(dim=(-2, -1)) * 0.20
                self.wh_aura[bi] |= aura
                self.total_food_prod[bi] += df
                self.total_res_prod[bi] += dr
                on_core = (self.blueprint[bi, 2, ay[bi], ax[bi]] > 0.85).float()
                core_frac = (fpm.float() * (self.blueprint[bi, 2] > 0.45).float()).sum(dim=(-2, -1)) / 9.0
                has_core = (self.blueprint[bi, 2].amax(dim=(-2, -1)) > 0.85).float()
                self.bp_core_hits[bi] += on_core * has_core
                self.bp_core_total[bi] += has_core
                rewards[bi] += 0.055 * df + 0.08 * dr + bps_all * 4.50 * core_frac

            r = _sub(B_WALL)
            if r is not None:
                _, bi, _, _fpm, _ = r
                # Whole-line anchored cliff-to-cliff expansion (ZERO preset choke-band reward — scored purely by zombie breach!)
                w_mask, w_cnt, w_anc = self._expand_anchored_wall_lines(bi, ay[bi], ax[bi], max_half=9)
                self.occ[bi] |= w_mask
                self.b_def[bi] |= w_mask
                self.b_wall[bi] |= w_mask
                self._wall_preview[bi] = self._compute_wall_span_preview(self.static_blocked[bi] | self.b_wall[bi], max_half=9)
                self.n_wall_tiles[bi] += w_cnt
                self.n_wall_anchored[bi] += w_anc.float()
                # Physical wood/gold material cost of wall tiles placed + mild symmetry-breaker near planned Dinic wall line
                w_cost = 0.08 * w_cnt
                w_bp_align = (w_mask & self.bp_wall_dil[bi]).float().sum(dim=(-2, -1))
                rewards[bi] += -w_cost + bps_all * 0.15 * w_bp_align
                self.ep_def_score[bi] -= w_cost

            r = _sub(B_TOWER)
            if r is not None:
                _, bi, imp, fpm, _pv = r
                self.b_def[bi] |= fpm
                rng_m = self._conv2d_same(imp, self.k_tower_stamp) > 0.5
                self.tower_cov[bi] = (self.tower_cov[bi].to(torch.int16) + rng_m.to(torch.int16)).clamp(0, 4).to(torch.int8)
                # Pure physical upkeep cost; actual defense value is scored by tower-DPS attrition in `_simulate_zombie_breach`!
                rewards[bi] -= 0.12
                self.ep_def_score[bi] -= 0.12

        # Advance step & run mid-episode + terminal GPU zombie-breach simulation
        self.step_idx += 1
        dones = self.step_idx >= self.seq_len

        if self.include_defense:
            mid_due = (~self.mid_wave_done) & (~dones) & (self.step_idx >= (self.seq_len // 2))
            if mid_due.any():
                mi = torch.nonzero(mid_due, as_tuple=False).squeeze(-1)
                self.mid_wave_done[mi] = True
                mb = self._simulate_zombie_breach(mi, wave_power=0.72, n_iters=36)
                mid_def = (
                    8.0 * mb["dir_surv_h_frac"]
                    + 6.0 * mb["dir_sealed_frac"]
                    - 6.0 * mb["mean_house_swarm"]
                )
                rewards[mi] += mid_def
                self.ep_def_score[mi] += mid_def

        dual_cov_pct = torch.zeros(B, dtype=torch.float32, device=self.device)
        mean_farm_food = torch.zeros(B, dtype=torch.float32, device=self.device)
        grass_encr_pct = torch.zeros(B, dtype=torch.float32, device=self.device)
        sust_pop = torch.zeros(B, dtype=torch.float32, device=self.device)
        sealed_house_frac = torch.zeros(B, dtype=torch.float32, device=self.device)
        dir_sealed_frac = torch.zeros(B, dtype=torch.float32, device=self.device)
        dir_surv_h_frac = torch.zeros(B, dtype=torch.float32, device=self.device)
        dir_cc_surv = torch.zeros(B, dtype=torch.float32, device=self.device)
        cc_survived = torch.zeros(B, dtype=torch.float32, device=self.device)
        infected_houses = torch.zeros(B, dtype=torch.float32, device=self.device)
        mean_house_swarm = torch.zeros(B, dtype=torch.float32, device=self.device)

        if dones.any():
            di = torch.nonzero(dones, as_tuple=False).squeeze(-1)
            nh = self.n_houses[di].clamp(min=1.0)
            both_h = (self.house_centers[di] & self.market_aura[di] & self.bank_aura[di]).float().sum(dim=(-2, -1))
            dual_cov_pct[di] = both_h / nh
            mean_farm_food[di] = self.farm_food_sum[di] / self.n_farms[di].clamp(min=1.0)
            grass_encr_pct[di] = self.nonfarm_grass_cells[di] / self.nonfarm_total_cells[di].clamp(min=1.0)

            if self.include_defense:
                tb = self._simulate_zombie_breach(di, wave_power=1.00, n_iters=36)
                sealed_house_frac[di] = tb["sealed_house_frac"]
                dir_sealed_frac[di] = tb["dir_sealed_frac"]
                dir_surv_h_frac[di] = tb["dir_surv_h_frac"]
                dir_cc_surv[di] = tb["dir_cc_surv"]
                cc_survived[di] = tb["cc_survived"]
                infected_houses[di] = tb["inf_h_cnt"]
                mean_house_swarm[di] = tb["mean_house_swarm"]
                sust_pop[di] = tb["surv_sust_pop"]
                # NO standalone empty-CC-box bonus! CC survival only counts proportional to surviving houses.
                def_term = (
                    30.0 * tb["dir_surv_h_frac"]
                    + 24.0 * tb["dir_sealed_frac"]
                    + 18.0 * tb["sealed_house_frac"]
                    - 22.0 * tb["mean_house_swarm"]
                    + 12.0 * tb["cc_survived"] * tb["surv_h_frac"]
                    - 0.35 * tb["inf_h_cnt"]
                )
                self.ep_def_score[di] += def_term
                # Pure-outcome terminal reward: ONLY surviving colony economy + true breach defense outcome!
                term = (
                    0.055 * tb["surv_sust_pop"]
                    + 0.022 * (tb["surv_gold"] - 200.0)
                    + 0.045 * tb["surv_res_prod"]
                    + def_term
                    - 1.5 * self.n_failed_key[di]
                )
            else:
                eff_food_per_house = ((self.n_houses[di] * HOUSE_BASE_FOOD_NEED - self.total_food_saved[di]) / nh).clamp(min=4.0)
                max_houses_by_food = self.total_food_prod[di] / eff_food_per_house
                sust_pop[di] = torch.minimum(self.n_houses[di], max_houses_by_food) * HOUSE_COLONISTS
                term = (
                    0.045 * sust_pop[di]
                    + 0.016 * (self.total_gold_8h[di] - 200.0)
                    + 0.045 * self.total_res_prod[di]
                    - 1.5 * self.n_failed_key[di]
                )
            rewards[di] += term

        info = {
            "is_defense": is_def_step,
            "dual_cov_pct": dual_cov_pct,
            "mean_farm_food": mean_farm_food,
            "grass_encr_pct": grass_encr_pct,
            "sust_pop": sust_pop,
            "total_gold_8h": self.total_gold_8h.clone(),
            "total_food_prod": self.total_food_prod.clone(),
            "total_res_prod": self.total_res_prod.clone(),
            "econ_choke_cells": self.econ_choke_cells.clone(),
            "n_failed_key": self.n_failed_key.clone(),
            "ep_exposure": self.ep_exposure.clone(),
            "ep_def_score": self.ep_def_score.clone(),
            "n_houses": self.n_houses.clone(),
            "n_farms": self.n_farms.clone(),
            "sealed_house_frac": sealed_house_frac,
            "dir_sealed_frac": dir_sealed_frac,
            "dir_surv_h_frac": dir_surv_h_frac,
            "dir_cc_surv": dir_cc_surv,
            "cc_survived": cc_survived,
            "infected_houses": infected_houses,
            "mean_house_swarm": mean_house_swarm,
            "n_wall_tiles": self.n_wall_tiles.clone(),
            "n_wall_anchored": self.n_wall_anchored.clone(),
            "bp_house_pct": ((self.house_centers & (self.blueprint[:, 0] >= 0.40)).float().sum(dim=(-2, -1)) / self.n_houses.clamp(min=1.0)),
            "bp_brick_pct": ((self.house_centers & self.bp_house_exact).float().sum(dim=(-2, -1)) / self.n_houses.clamp(min=1.0)),
            "bp_core_hit": (self.bp_core_hits / self.bp_core_total.clamp(min=1.0)),
            "bp_has_city": ((self.blueprint[:, 0] >= 0.40).float().sum(dim=(-2, -1)) >= 20.0).float(),
        }

        # Always advance `cur_type` for surviving arenas BEFORE `reset(mask=dones)` refreshes legal masks!
        self.cur_type = self.seq[b_idx, self.step_idx.clamp(max=MAX_SEQ_LEN - 1)]
        if dones.any():
            self.reset(mask=dones)
        else:
            self._refresh_legal_and_preview()
            self._cached_obs = self._build_obs()

        assert self._cached_obs is not None
        return self._cached_obs, rewards, dones, info

    def render_layout_rgb(self, bi: int = 0) -> np.ndarray:
        """Renders arena `bi` as a crisp `[48, 48, 3]` uint8 RGB image for visual inspection."""
        S = PATCH_SIZE
        img = np.full((S, S, 3), (88, 72, 54), dtype=np.uint8)  # Earth brown
        g = self.static_grass[bi].cpu().numpy()
        w = self.static_water[bi].cpu().numpy()
        tr = self.static_tree[bi].cpu().numpy()
        st = self.static_stone[bi].cpu().numpy()
        ir = self.static_iron[bi].cpu().numpy()
        gd = self.static_gold[bi].cpu().numpy()
        blk = self.static_blocked[bi].cpu().numpy()
        ch = self.choke_band[bi].cpu().numpy()
        ma = self.market_aura[bi].cpu().numpy()
        ba = self.bank_aura[bi].cpu().numpy()
        fc = self.farm_claimed[bi].cpu().numpy()
        zh = self.zombie_heat[bi].cpu().numpy()

        img[g] = (74, 142, 62)       # Lush grass
        img[fc] = (148, 178, 66)     # Tilled farm field
        img[blk] = (46, 46, 52)      # Mountain / abyss
        img[w] = (38, 102, 148)      # Water
        img[tr] = (24, 82, 34)       # Forest
        img[st] = (165, 165, 172)    # Stone
        img[ir] = (118, 128, 145)    # Iron
        img[gd] = (232, 198, 56)     # Gold
        # Soft Market/Bank aura tint on ground
        dual = ma & ba
        img[ma & (~ba)] = (img[ma & (~ba)].astype(np.int32) * 3 + np.array([255, 220, 80])) // 4
        img[ba & (~ma)] = (img[ba & (~ma)].astype(np.int32) * 3 + np.array([100, 210, 255])) // 4
        img[dual] = (img[dual].astype(np.int32) * 2 + np.array([210, 140, 255])) // 3
        # Subtle red zombie threat & cyan choke band tint
        z_m = zh > 0.25
        img[z_m, 0] = np.clip(img[z_m, 0].astype(np.int32) + (zh[z_m] * 90).astype(np.int32), 0, 255)
        c_m = (ch > 0.35) & (~blk)
        img[c_m] = (img[c_m].astype(np.int32) * 3 + np.array([60, 240, 240])) // 4

        # Dynamic structures (color houses by cardinal waves survived: 4/4=gold, 2-3/4=amber, 0-1/4=magenta-red)
        bh_np = self.b_house[bi].cpu().numpy()
        img[bh_np] = (255, 222, 100)   # All 4/4 waves survived (bright gold)
        if self.include_defense and bool(self.house_centers[bi].any().item()):
            br = self._simulate_zombie_breach(torch.tensor([bi], device=self.device, dtype=torch.long), wave_power=1.00, n_iters=36)
            ws = br["house_waves_survived"][0].cpu().numpy()
            hc_np = self.house_centers[bi].cpu().numpy()
            ys, xs = np.nonzero(hc_np)
            for y, x in zip(ys, xs):
                cnt = int(ws[y, x])
                if cnt <= 1:
                    img[y : min(S, y + 2), x : min(S, x + 2)] = (255, 58, 128)   # 0-1/4 survived (magenta-red)
                elif cnt <= 3:
                    img[y : min(S, y + 2), x : min(S, x + 2)] = (255, 178, 62)   # 2-3/4 survived (amber)
        img[self.b_prod[bi].cpu().numpy()] = (224, 128, 42)     # Prod (orange)
        img[self.b_func[bi].cpu().numpy()] = (186, 86, 228)     # Func / Market / Bank (violet)
        img[self.b_power[bi].cpu().numpy()] = (64, 226, 255)    # CC / Tesla (cyan)
        img[self.b_def[bi].cpu().numpy()] = (235, 62, 62)       # Towers (red)
        img[self.b_wall[bi].cpu().numpy()] = (245, 245, 245)    # Walls (white)
        # Subtle overlay of unoccupied planned blueprint wall lines & reserved M/B/W cores for visual inspection
        bp_w = (self.blueprint[bi, 4].cpu().numpy() > 0.5) & (~self.b_wall[bi].cpu().numpy())
        if bp_w.any():
            img[bp_w] = (img[bp_w].astype(np.int32) * 2 + np.array([255, 255, 160])) // 3
        bp_r = (self.blueprint[bi, 2].cpu().numpy() > 0.5) & (~self.occ[bi].cpu().numpy())
        if bp_r.any():
            img[bp_r] = (img[bp_r].astype(np.int32) + np.array([255, 90, 210])) // 2
        return img


# --- Three Apples-to-Apples Held-Out Baselines ---

def random_legal_actions(env: BatchPlacementSandbox, legal: torch.Tensor) -> torch.Tensor:
    B, S, _ = legal.shape
    noise = torch.rand((B, S * S), generator=env.rng, device=legal.device) + 0.01
    scores = torch.where(legal.view(B, -1), noise, torch.full_like(noise, -1.0))
    return scores.argmax(dim=1)


def greedy_find_build_spot_actions(env: BatchPlacementSandbox, grid: torch.Tensor, legal: torch.Tensor) -> torch.Tensor:
    """Faithful replica of current `ControlServer.cs` `FindBuildSpot` (`preferSafeInner` + max preview)."""
    B, S, _ = legal.shape
    prev = grid[:, 21]
    dist = grid[:, 19]
    zheat = grid[:, 17]
    # Resource/aura/def pick max instant preview; civil/func pick closest safe inner spot
    use_prev = (
        (env.cur_type == B_HUNTER) | (env.cur_type == B_FARM) | (env.cur_type == B_SAWMILL)
        | (env.cur_type == B_QUARRY_STONE) | (env.cur_type == B_QUARRY_IRON) | (env.cur_type == B_OIL)
        | (env.cur_type == B_MARKET) | (env.cur_type == B_BANK) | (env.cur_type == B_WAREHOUSE)
        | (env.cur_type == B_WALL) | (env.cur_type == B_TOWER)
    ).view(B, 1, 1)
    is_tesla = (env.cur_type == B_TESLA).view(B, 1, 1)
    safe_inner = -1.6 * dist - 2.0 * zheat
    prev_score = 4.0 * prev - 0.8 * zheat - 0.25 * dist
    tesla_score = 3.0 * prev - 0.5 * zheat
    score = torch.where(use_prev, prev_score, torch.where(is_tesla, tesla_score, safe_inner))
    score = torch.where(legal, score, torch.full_like(score, -1e9))
    return score.view(B, -1).argmax(dim=1)


def human_heuristic_actions(env: BatchPlacementSandbox, grid: torch.Tensor, legal: torch.Tensor) -> torch.Tensor:
    """Strong hand-crafted 'veteran human' baseline:
    - Reserves best flat non-grass pocket near CC for Market+Bank, keeping Houses clustered in r<=13 around it;
    - Protects fertile grass (`-1.8` penalty for non-farm buildings);
    - Avoids choke-band for econ buildings; pushes Mill/Workshop/Barracks to outer non-grass safe edges;
    - Places Market/Bank at max existing-house coverage, WareHouse at max prod coverage, Farms at max grass yield;
    - Places Walls on narrowest choke adjacent to obstacle/wall, Towers at max coverage behind choke."""
    B, S, _ = legal.shape
    grass = grid[:, 1]
    blk = grid[:, 0]
    prev = grid[:, 21]
    dist = grid[:, 19]
    zheat = grid[:, 17]
    choke = grid[:, 22]

    # Pick anchor center slightly off CC (flat, non-grass, safe) — shared per step via local openness
    flat = (1.0 - blk) * (1.0 - grass * 0.65) * (1.0 - choke * 0.7) * (1.0 - zheat * 0.8)
    open_score = F.avg_pool2d(flat.unsqueeze(1), kernel_size=9, stride=1, padding=4).squeeze(1) - 0.35 * (dist - 0.40).abs()
    anchor_idx = open_score.view(B, -1).argmax(dim=1)
    ay0 = (anchor_idx // S).float().view(B, 1, 1)
    ax0 = (anchor_idx % S).float().view(B, 1, 1)
    d_anchor = torch.hypot(env.xx.float().unsqueeze(0) - ax0, env.yy.float().unsqueeze(0) - ay0) / 13.0

    # 2x2 grass overlap penalty
    grass_2x2 = F.avg_pool2d(grass.unsqueeze(1), kernel_size=3, stride=1, padding=1).squeeze(1)

    ct = env.cur_type.view(B, 1, 1)
    score = 4.0 * prev - 1.2 * zheat - 0.9 * choke - 0.3 * dist

    # Houses: cluster inside Market+Bank radius of anchor, avoid grass & zombies & chokes, leave center 3x3 for Market
    h_score = -1.8 * (d_anchor - 0.35).abs() + 1.2 * prev - 1.6 * grass_2x2 - 2.4 * zheat - 1.5 * choke - 0.8 * (d_anchor < 0.22).float()
    score = torch.where(ct == B_HOUSE, h_score, score)

    # Non-aura functional buildings (Mill/Workshop/Barracks): push to non-grass safe fringe outside anchor core
    fn_score = 1.4 * d_anchor - 0.9 * dist - 2.2 * grass_2x2 - 2.5 * zheat - 1.8 * choke
    score = torch.where((ct == B_MILL) | (ct == B_WORKSHOP) | (ct == B_BARRACKS), fn_score, score)

    # Farms/Sawmills/Hunters/Quarries/Oil: pure max yield minus severe exposure
    f_score = 6.0 * prev - 0.8 * zheat - 0.8 * choke
    score = torch.where(ct == B_FARM, f_score, score)

    # Market/Bank/WareHouse: max coverage preview
    m_score = 8.0 * prev - 0.6 * grass_2x2 - 2.0 * zheat - 1.2 * choke
    score = torch.where((ct == B_MARKET) | (ct == B_BANK) | (ct == B_WAREHOUSE), m_score, score)

    # Tesla: max newly powered value tiles
    t_score = 4.5 * prev - 0.7 * zheat - 0.5 * grass_2x2
    score = torch.where(ct == B_TESLA, t_score, score)

    # Wall: shortest cliff-to-cliff anchored span (`prev`), preferring outer chokes
    w_score = 4.5 * prev + 1.5 * choke + 0.4 * dist
    score = torch.where(ct == B_WALL, w_score, score)

    # Tower: max coverage preview behind zombies
    tw_score = 5.0 * prev - 1.8 * (zheat - 0.25).clamp(min=0.0)
    score = torch.where(ct == B_TOWER, tw_score, score)

    score = torch.where(legal, score, torch.full_like(score, -1e9))
    return score.view(B, -1).argmax(dim=1)


def oracle_expert_actions(env: BatchPlacementSandbox, grid: torch.Tensor, legal: torch.Tensor) -> torch.Tensor:
    """Fast vectorized blueprint-following expert used as BC teacher & held-out ceiling benchmark.

    Reads the 5 persistent `MasterBlueprint` channels (`23..27`) plus exact hover preview to:
      - Pack `B_HOUSE` squarely onto exact `2xN` checkerboard bricks (`bp_house_exact`) nearest existing/center;
      - Drop `B_MARKET` / `B_BANK` dead-center on reserved `3x3` bullseyes inside `M∩B`, `B_WAREHOUSE` on `W` bullseyes;
      - Drop `B_FARM` squarely on planned `2x2` Farm barns (`bp_farm_exact`);
      - Keep ALL non-civic buildings off reserved `3x3` cores & planned farms, and industrial outside `M∩B`;
      - Stretch `B_TESLA` aggressively into unpowered planned `M∩B` / `M/B/W` cores / `T1` wall lines;
      - Place `B_WALL` along `bp_wall_dil` on the best anchored cliff-to-cliff span.
    """
    B, S, _ = legal.shape
    bp0 = grid[:, 23]  # city aura + 2xN checkerboard (1.00 / 0.78 bricks, 0.48 street, 0.25 single)
    bp1 = grid[:, 24]  # WH aura
    bp2 = grid[:, 25]  # reserved 3x3 cores (1.00 exact center, 0.60 rim)
    bp3 = grid[:, 26]  # planned farms (1.00 exact 2x2 barn, 0.50 ring)
    bp4 = grid[:, 27]  # planned wall line
    prev = grid[:, 21]
    dist = grid[:, 19]
    zheat = grid[:, 17]
    grass = grid[:, 1]
    choke = grid[:, 22]
    ctrl = grid[:, 28] if grid.shape[1] >= 29 else torch.ones_like(zheat)
    z_near = F.max_pool2d(zheat.unsqueeze(1), kernel_size=11, stride=1, padding=5).squeeze(1)
    unguarded_risk = (1.0 - (ctrl / 0.50).clamp(0.0, 1.0)) * z_near

    in_dual = (bp0 >= 0.40).float()
    in_sing = ((bp0 >= 0.15) & (bp0 < 0.40)).float()
    res_mask = (bp2 > 0.45).float()
    res_ctr = (bp2 > 0.85).float()
    farm_mask = (bp3 > 0.40).float()

    # Exact footprint overlap penalties with reserved 3x3 cores & planned farm zones
    res_ov_2 = (env._conv2d_same(res_mask, env.fp_ker[2]) > 0.5).float()
    res_ov_3 = (env._conv2d_same(res_mask, env.fp_ker[3]) > 0.5).float()
    farm_ov_2 = (env._conv2d_same(farm_mask, env.fp_ker[2]) > 0.5).float()
    farm_ov_3 = (env._conv2d_same(farm_mask, env.fp_ker[3]) > 0.5).float()
    dual_ov_3 = (env._conv2d_same(in_dual, env.fp_ker[3]) > 0.5).float()

    h_exact = env.bp_house_exact.float()
    f_exact = env.bp_farm_exact.float()
    w_dil = env.bp_wall_dil.float()

    # Prefer filling 2xN bricks contiguously row-by-row outward from CC / existing houses
    h_adj = env._conv2d_same(env.b_house.float(), env.k_house_perim) / 8.0
    h_score = (
        18.0 * h_exact
        + 4.0 * in_dual
        + 1.0 * in_sing
        + 3.5 * h_adj
        + 1.5 * ctrl
        - 12.0 * res_ov_2
        - 6.0 * farm_ov_2
        - 2.4 * dist
        - 2.2 * zheat
        - 6.0 * unguarded_risk
        - 1.0 * grass
    )

    # Market & Bank: dead-center on reserved 3x3 bullseye inside M∩B (highest coverage breaks ties)
    mb_score = 35.0 * (res_ctr * in_dual) + 12.0 * (res_mask * in_dual) + 8.0 * prev + 2.0 * in_dual - 4.0 * farm_ov_3 - 1.5 * zheat - 5.0 * unguarded_risk
    # WareHouse: dead-center on reserved 3x3 bullseye inside WH aura (strongly prefer outside M∩B)
    wh_score = 35.0 * (res_ctr * (bp1 > 0.5).float() * (1.0 - in_dual)) + 15.0 * (res_ctr * (bp1 > 0.5).float()) + 8.0 * prev - 8.0 * dual_ov_3 - 1.5 * zheat - 5.0 * unguarded_risk

    # Farm: exact planned 2x2 barn first, else max food yield outside M∩B & reserved cores
    f_score = 22.0 * f_exact + 6.0 * prev - 10.0 * res_ov_2 - 8.0 * in_dual - 1.0 * zheat - 5.0 * unguarded_risk

    # Industrial / Military 3x3 (Mill/Workshop/Barracks): safe non-grass outside M∩B, farms, & reserved cores
    grass_3 = env._conv2d_same(grass, env.fp_ker[3]) / 9.0
    fn_score = -1.2 * dist - 14.0 * res_ov_3 - 10.0 * dual_ov_3 - 8.0 * farm_ov_3 - 4.0 * grass_3 - 2.5 * zheat - 5.5 * unguarded_risk - 1.2 * choke

    # Extractors (Hunter/Sawmill/Quarry/Oil): max yield inside troop-cleared control zone, off reserved cores & M∩B
    ext_score = 8.0 * prev + 1.5 * ctrl - 12.0 * res_ov_2 - 5.0 * farm_ov_2 - 4.0 * in_dual - 1.0 * zheat - 7.0 * unguarded_risk - 0.3 * dist

    # Tesla: prioritize powering unpowered M∩B dual city, M/B/W cores, & troop-controlled veins; avoid unguarded zombie risks!
    unpow = (1.0 - env.energy.float()) * (1.0 - env.static_blocked.float())
    early_t = ((env.has_cc > 0.5) & (env.step_idx < 40) & (env.n_wall_tiles < 4)).float().view(B, 1, 1)
    outer_w = 1.0 - 0.85 * early_t
    bp_need = unpow * (3.0 * in_dual + 6.5 * res_mask + outer_w * (1.2 * farm_mask + 2.5 * w_dil))
    bp_gain = (env._conv2d_same(bp_need, env.k_tesla_pow) / 220.0).clamp(0.0, 2.0)
    t_early_pen = early_t * (5.0 * unguarded_risk + 2.5 * zheat)
    t_score = 6.0 * bp_gain + (3.5 - 1.0 * early_t) * prev + 1.5 * ctrl - 12.0 * res_ov_2 - 4.0 * farm_ov_2 - 3.5 * h_exact - 1.2 * zheat - 5.5 * unguarded_risk - t_early_pen

    # Wall: snap onto planned Dinic wall line where anchored cliff-to-cliff span is tightest
    w_score = 10.0 * (bp4 > 0.5).float() + 6.0 * w_dil + 5.0 * prev + 1.0 * choke - 2.0 * in_dual + 0.3 * dist
    # Tower: cover built walls & planned wall lines
    tw_score = 6.0 * prev + 1.5 * w_dil - 12.0 * res_ov_2 - 4.0 * in_dual - 1.5 * (zheat - 0.25).clamp(min=0.0)

    ct = env.cur_type.view(B, 1, 1)
    score = ext_score
    score = torch.where(ct == B_HOUSE, h_score, score)
    score = torch.where((ct == B_MARKET) | (ct == B_BANK), mb_score, score)
    score = torch.where(ct == B_WAREHOUSE, wh_score, score)
    score = torch.where(ct == B_FARM, f_score, score)
    score = torch.where((ct == B_MILL) | (ct == B_WORKSHOP) | (ct == B_BARRACKS), fn_score, score)
    score = torch.where(ct == B_TESLA, t_score, score)
    score = torch.where(ct == B_WALL, w_score, score)
    score = torch.where(ct == B_TOWER, tw_score, score)

    score = torch.where(legal, score, torch.full_like(score, -1e9))
    return score.view(B, -1).argmax(dim=1)
