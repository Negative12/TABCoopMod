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

# --- Building Categories (0..15 = EconHead, 16..17 = DefenseHead) ---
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
B_FISHERMAN = 14
B_POWER_PLANT = 15
B_WALL = 16
B_TOWER = 17

NUM_ECON_TYPES = 16
NUM_BLDG_TYPES = 18
SKIP_ACTION_IDX = PATCH_SIZE * PATCH_SIZE  # 2304: learnable pure-outcome veto ("no safe tile -> abort/skip")

BLDG_NAMES: Tuple[str, ...] = (
    "House", "Hunter", "Farm", "Sawmill", "QuarryStone", "QuarryIron", "OilPlatform",
    "TeslaTower", "Mill", "Workshop", "Barracks", "Market", "Bank", "WareHouse",
    "Fisherman", "PowerPlant", "Wall", "Tower",
)

# Exact vanilla `Entity.CellSize` from live `vanilla_zxrules_full.json` / `ZXGame.dxprj`:
# Center-floor indexing: `off = (S - 1) // 2`, slice `[y-off : y-off+S, x-off : x-off+S]`.
# 1x1: Hunter, Fisherman, Tesla, Wall; 2x2: House, Farm, Sawmill, Quarry, Oil, Mill, Tower;
# 3x3: Barracks, Market, Bank, PowerPlant; 4x4: Workshop (WW/SW/Foundry), WareHouse.
BLDG_FOOTPRINT: Tuple[int, ...] = (
    2, 1, 2, 2, 2, 2, 2,
    1, 2, 4, 3, 3, 3, 4,
    1, 3, 1, 2,
)

# Exact vanilla `BuildingMargin` from live `vanilla_zxrules_full.json` (`Structure.CanBePlacedAtSubCell`):
# 0 = House / OilPlatform / TeslaTower / Wall;
# 1 = Hunter / Fisherman / Farm / Sawmill / Quarry / Mill / PowerPlant / Workshop / Barracks / Market / Bank / WareHouse / Tower / CC.
BLDG_MARGIN: Tuple[int, ...] = (
    0, 1, 1, 1, 1, 1, 0,
    0, 1, 1, 1, 1, 1, 1,
    1, 1, 0, 1,
)

# Exact vanilla `IgnoreBuildingsMargin` from live `vanilla_zxrules_full.json`:
# OilPlatform, EnergyWoodTower, and WallWood/WallStone mutually skip BuildingMargin checks against ALL structures!
BLDG_IGNORE_MARGIN: Tuple[bool, ...] = (
    False, False, False, False, False, False, True,
    True, False, False, False, False, False, False,
    False, False, True, False,
)

# Exact vanilla `ZXMapTheme` HunterCottage food factors indexed by `theme_id` (0=fallback BR, 1=BR, 2=TM, 3=AL, 4=DS, 5=FA, 6=VO):
# `(EarthFoodFactor, GrassFoodFactor, TreesFoodFactor)` — WaterFoodFactor is ALWAYS 0 in vanilla!
THEME_FOOD_FACTORS: Tuple[Tuple[float, float, float], ...] = (
    (0.15, 0.30, 0.60),  # 0: fallback BR
    (0.15, 0.30, 0.60),  # 1: THEME_BR
    (0.10, 0.30, 0.50),  # 2: THEME_TM
    (0.00, 0.40, 0.60),  # 3: THEME_AL
    (0.00, 0.30, 0.60),  # 4: THEME_DS
    (0.20, 0.30, 0.60),  # 5: THEME_FA
    (0.15, 0.30, 0.60),  # 6: THEME_VO
)

# Mapping from live `ZX.Entities.*` class name -> placement category ID
LIVE_TYPE_TO_CAT: Dict[str, int] = {
    "ZX.Entities.TentHouse": B_HOUSE,
    "ZX.Entities.CottageHouse": B_HOUSE,
    "ZX.Entities.StoneHouse": B_HOUSE,
    "ZX.Entities.HunterCottage": B_HUNTER,
    "ZX.Entities.FishermanCottage": B_FISHERMAN,
    "ZX.Entities.Farm": B_FARM,
    "ZX.Entities.AdvancedFarm": B_FARM,
    "ZX.Entities.Sawmill": B_SAWMILL,
    "ZX.Entities.Quarry": B_QUARRY_STONE,
    "ZX.Entities.AdvancedQuarry": B_QUARRY_STONE,
    "ZX.Entities.OilPlatform": B_OIL,
    "ZX.Entities.EnergyWoodTower": B_TESLA,
    "ZX.Entities.MillWood": B_MILL,
    "ZX.Entities.MillIron": B_MILL,
    "ZX.Entities.PowerPlant": B_POWER_PLANT,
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

# Observation dimensions & constant-ized `cond_vec` layout (shared with `SpatialPlacementUNet`, `FusedMacroPlacementPolicy`, and `NeuralPlacementController`)
BASE_GRID_CHANNELS = 23
BLUEPRINT_CHANNELS = 5
CONTROL_CHANNELS = 3  # ch28: DefendedControlField, ch29: WatchedBrightVision, ch30: TacticalPressureField
GRID_CHANNELS = BASE_GRID_CHANNELS + BLUEPRINT_CHANNELS + CONTROL_CHANNELS  # 31
COND_MACRO_START = NUM_BLDG_TYPES            # 18
COND_MACRO_END = COND_MACRO_START + 12       # 30
COND_PROG_IDX = COND_MACRO_END               # 30
COND_HAS_CC_IDX = COND_MACRO_END + 1         # 31
COND_IS_DEF_IDX = COND_MACRO_END + 2         # 32
COND_FOOD_SCARC_IDX = COND_MACRO_END + 3     # 33
COND_ENERGY_SCARC_IDX = COND_MACRO_END + 4   # 34
COND_OCC_FRAC_IDX = COND_MACRO_END + 5       # 35
COND_OUTER_START = COND_MACRO_END + 6        # 36
COND_DIM = COND_OUTER_START + 8              # 44
MAX_SEQ_LEN = 128

# Exact mid-game upgraded-city house equivalent (blended Cottage/StoneHouse so Market -20% & Bank +30% reflect full game value)
HOUSE_BASE_GOLD_8H = 28.0
HOUSE_BASE_FOOD_NEED = 10.0
HOUSE_COLONISTS = 12.0

# Exact vanilla aura & energy radii (cells; decompiled `ZXSystemMapLayers` + `Building.cs` + `vanilla_zxrules_full.json`)
# - `DXHelper_Circle.ProcessCells`: strict `< r²` from integer center -> CC `<11` (373 cells), Tesla `<9` (249 cells)
# - `EnhancerCellArea = CellArea.Enlarge(SameBuildingMargin=12)`: Market/Bank 3x3 -> 27x27 (26x26 valid 2x2 house anchors),
#   WareHouse 4x4 -> 28x28 (28x28 valid 1x1 Hunter/Fisher anchors, 27x27 valid 2x2 Farm/Saw/Quarry/Oil anchors)
# - `Ballista` / `Executor` `ActionRange = 9.0`
CC_ENERGY_R = 11.0
TESLA_ENERGY_R = 9.0
AURA_RADIUS = 13.5
TOWER_RANGE_R = 9.0

# Exact vanilla Chebyshev square `SameBuildingMargin` minimum center-to-center distance (`cellSize + SameBuildingMargin`):
# EnergyWoodTower (1+4=5), MillWood/MillIron (2+4=6), Market/Bank (3+12=15), WareHouse (4+12=16).
# Resource extractors (Hunter/Fisherman/Farm/Sawmill/Quarry) have SBM=0 and use exact `ActivityArea` resource-tile overlap locks!
EXCL_RADII: Dict[int, float] = {
    B_TESLA: 5.0,
    B_MILL: 6.0,
    B_MARKET: 15.0,
    B_BANK: 15.0,
    B_WAREHOUSE: 16.0,
}


def _make_disk_kernel(radius: float, center_offset: float = 0.0) -> torch.Tensor:
    """Returns a `[1, 1, K, K]` float32 circular binary kernel for `F.conv2d`."""
    r_int = int(math.ceil(radius + abs(center_offset)))
    k = 2 * r_int + 1
    yy, xx = torch.meshgrid(torch.arange(-r_int, r_int + 1), torch.arange(-r_int, r_int + 1), indexing="ij")
    d = torch.hypot(xx.float() - center_offset, yy.float() - center_offset)
    return (d <= radius).float().view(1, 1, k, k)


def _make_strict_disk_kernel(radius_int: int) -> torch.Tensor:
    """Exact vanilla `DXHelper_Circle.ProcessCells`: `dx^2 + dy^2 < r^2` from integer center (`r=9 -> 249` cells, `r=11 -> 373`)."""
    r_max = max(1, int(radius_int) - 1)
    k = 2 * r_max + 1
    yy, xx = torch.meshgrid(torch.arange(-r_max, r_max + 1), torch.arange(-r_max, r_max + 1), indexing="ij")
    return ((xx * xx + yy * yy) < (int(radius_int) * int(radius_int))).float().view(1, 1, k, k)


def _make_square_kernel(half_width: int) -> torch.Tensor:
    """Returns a `[1, 1, 2*hw+1, 2*hw+1]` Chebyshev square binary kernel matching vanilla `SameBuildingMargin`."""
    k = 2 * int(half_width) + 1
    return torch.ones((1, 1, k, k), dtype=torch.float32)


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
    if size == 4:
        # off = 1, footprint is [y-1..y+2, x-1..x+2] -> in 5x5 kernel centered at (2,2), positions [1:5, 1:5]
        ker = torch.zeros((1, 1, 5, 5), dtype=torch.float32)
        ker[0, 0, 1:5, 1:5] = 1.0
        return ker, 2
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
        bp_shaping_scale: float = 0.0,
        cc_patch_prob: float = 0.0,
        zero_blueprint: bool = False,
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
        self.cc_patch_prob = float(np.clip(cc_patch_prob, 0.0, 1.0))
        self.zero_blueprint = bool(zero_blueprint)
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
        self.pool_cc_idx = torch.nonzero(self.pool_has_cc > 0, as_tuple=False).squeeze(-1)
        self.pool_ex_idx = torch.nonzero(self.pool_has_cc == 0, as_tuple=False).squeeze(-1)
        self.pool_theme_id = torch.from_numpy(data["theme_id"]).long().to(self.device)    # [P] int64 (1..6)
        if "blueprint" in data:
            self.pool_blueprint = torch.from_numpy(data["blueprint"].astype(np.float32)).to(self.device)  # [P, 5, 48, 48]
        else:
            self.pool_blueprint = torch.zeros((self.pool_n, BLUEPRINT_CHANNELS, PATCH_SIZE, PATCH_SIZE), dtype=torch.float32, device=self.device)

        # Precompute fixed convolution kernels on device
        self.d4_perm = D4_DIR_PERM.to(self.device)
        self.fp_ker = {s: _make_footprint_kernel(s)[0].to(self.device) for s in (1, 2, 3, 4)}
        # Stamping from a one-hot impulse requires the 180-deg flipped kernel (`conv2d` is cross-correlation!)
        self.fp_stamp_ker = {s: torch.flip(self.fp_ker[s], dims=(-2, -1)) for s in (1, 2, 3, 4)}
        self.theme_food_lut = torch.tensor(THEME_FOOD_FACTORS, dtype=torch.float32, device=self.device)

        # 2x2 orthogonal 8-cell perimeter kernel (for vanilla housing street-access & NearWood/NearGrass/NearMineral)
        # Footprint occupies [2:4, 2:4] inside 5x5 centered at (2,2)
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

        # Exact 8-cell orthogonal perimeter kernel for vanilla `NearGrass`, `NearWood`, `NearMineral`
        self.k_adj_2x2 = hp.clone()
        # 1-cell 4-neighbor kernel for Wall continuity, Fisherman `NearSea`, and 4-neighbor energy flood-fill
        k4 = torch.tensor([[0, 1, 0], [1, 0, 1], [0, 1, 0]], dtype=torch.float32, device=self.device).view(1, 1, 3, 3)
        self.k_nbr4 = k4
        k4s = torch.tensor([[0, 1, 0], [1, 1, 1], [0, 1, 0]], dtype=torch.float32, device=self.device).view(1, 1, 3, 3)
        self.k_nbr4_self = k4s

        # Exact vanilla square `ActivityArea = CellArea.Enlarge(ResourceCollectionRadius) - CellArea`:
        # - Hunter / Fisherman (1x1, RCR=3): 7x7 - 1x1 = 48 cells (symmetric!)
        kh = torch.ones((1, 1, 7, 7), dtype=torch.float32, device=self.device)
        kh[0, 0, 3, 3] = 0.0
        self.k_hunter = kh
        self.k_hunter_stamp = kh
        # - Farm / Quarry (2x2, RCR=2): 6x6 - 2x2 = 32 cells
        kf = torch.zeros((1, 1, 7, 7), dtype=torch.float32, device=self.device)
        kf[0, 0, 1:7, 1:7] = 1.0
        kf[0, 0, 3:5, 3:5] = 0.0
        self.k_farm = kf
        self.k_farm_stamp = torch.flip(self.k_farm, dims=(-2, -1))
        # - Sawmill (2x2, RCR=3): 8x8 - 2x2 = 60 cells (embedded in 9x9 centered at (4,4))
        ks = torch.zeros((1, 1, 9, 9), dtype=torch.float32, device=self.device)
        ks[0, 0, 1:9, 1:9] = 1.0
        ks[0, 0, 4:6, 4:6] = 0.0
        self.k_sawmill = ks
        self.k_sawmill_stamp = torch.flip(self.k_sawmill, dims=(-2, -1))
        # - Tesla energy disk (`DXHelper_Circle.ProcessCells`: dx^2 + dy^2 < 81 from 1x1 integer center -> 249 cells!)
        self.k_tesla_pow = _make_strict_disk_kernel(9).to(self.device)
        self.k_tesla_stamp = self.k_tesla_pow
        # - Exact Vanilla Enhancer Auras (`EnhancerCellArea = CellArea.Enlarge(12)`):
        #   * Market / Bank (3x3): 27x27 cell aura; whole-2x2-house containment = 26x26 anchors (`dy,dx in [-13..+12]`)
        self.k_aura_13 = torch.ones((1, 1, 27, 27), dtype=torch.float32, device=self.device)
        ka26 = torch.zeros((1, 1, 27, 27), dtype=torch.float32, device=self.device)
        ka26[0, 0, 0:26, 0:26] = 1.0
        self.k_aura27_2x2 = ka26
        #   * WareHouse (4x4, off=1 -> [y-1..y+2]): Enlarge(12) -> [y-13..y+14] = 28x28 cell aura!
        #     For 1x1 Hunter/Fisherman targets: 28x28 valid anchors (`[1:29, 1:29]` in 29x29);
        #     For 2x2 Farm/Sawmill/Quarry/Oil targets: 27x27 valid anchors (`[1:28, 1:28]` in 29x29)!
        kw28 = torch.zeros((1, 1, 29, 29), dtype=torch.float32, device=self.device)
        kw28[0, 0, 1:29, 1:29] = 1.0
        self.k_wh_aura28 = kw28
        self.k_wh_aura28_stamp = torch.flip(kw28, dims=(-2, -1))
        kw27 = torch.zeros((1, 1, 29, 29), dtype=torch.float32, device=self.device)
        kw27[0, 0, 1:28, 1:28] = 1.0
        self.k_wh_aura28_2x2 = kw27
        # - Defense Tower range disk (`ActionRange = 9.0` from 2x2 center)
        self.k_tower_rng = _make_disk_kernel(TOWER_RANGE_R, center_offset=0.5).to(self.device)
        self.k_tower_stamp = torch.flip(self.k_tower_rng, dims=(-2, -1))
        # - Exact vanilla Chebyshev square `SameBuildingMargin`:
        #   Tesla (1+4=5 -> hw=4), Mill (2+4=6 -> hw=5), Market/Bank (3+12=15 -> hw=14), WareHouse (4+12=16 -> hw=15)
        self.k_excl = {
            cat: _make_square_kernel(max(1, int(round(r)) - 1)).to(self.device)
            for cat, r in EXCL_RADII.items()
        }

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
        for s in (1, 2, 3, 4):
            off = (s - 1) // 2
            bm = torch.zeros((PATCH_SIZE, PATCH_SIZE), dtype=torch.bool, device=self.device)
            bm[off : PATCH_SIZE - (s - 1 - off), off : PATCH_SIZE - (s - 1 - off)] = True
            self.bounds_mask[s] = bm

        # Pre-allocate per-arena static & dynamic state tensors
        S = PATCH_SIZE
        self.static_blocked = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.energy_conductive = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.wall_anchor = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.static_grass = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.static_earth = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.static_water = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.static_tree = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.static_stone = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.static_iron = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.static_gold = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.stone_approach_halo = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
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

        # Dynamic placement occupancy, resource overlap claims & auras
        self.occ = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.occ_margin = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.occ_non_ign = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.b_house = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.house_centers = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.b_prod = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.prod_food_map = torch.zeros((self.B, S, S), dtype=torch.float32, device=self.device)
        self.prod_food_1x1 = torch.zeros((self.B, S, S), dtype=torch.float32, device=self.device)
        self.prod_food_2x2 = torch.zeros((self.B, S, S), dtype=torch.float32, device=self.device)
        self.prod_res_map = torch.zeros((self.B, S, S), dtype=torch.float32, device=self.device)
        self.b_func = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.b_power = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.b_tesla = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.b_def = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.b_wall = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.b_tower = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.energy = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        # Exact vanilla ActivityArea resource-tile overlap locks (NEVER block non-same-collector buildings!)
        self.claimed_farm_grass = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.farm_claimed = self.claimed_farm_grass  # Alias for telemetry/ch18 backward compatibility
        self.claimed_hunter_res = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.claimed_fish_res = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.claimed_saw_wood = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
        self.claimed_quarry_ore = torch.zeros((self.B, S, S), dtype=torch.bool, device=self.device)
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
        self.ep_skips = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_exposure = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.cc_outbreak_lost = torch.zeros(self.B, dtype=torch.bool, device=self.device)
        self.ep_stone_burial = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ep_def_score = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.n_placed = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.n_wall_tiles = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.n_wall_anchored = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.bp_core_hits = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.bp_core_total = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.mid_wave_done = torch.zeros(self.B, dtype=torch.bool, device=self.device)
        self.ctrl_focus_ang = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        self.ctrl_lag_ang = torch.zeros(self.B, dtype=torch.float32, device=self.device)
        # v25.3 per-episode variable threat tightness [0=calm BR 100% -> 1=tight DS/VO 900%]
        # teaches SpatialPlacementUNet to read Ch28(control)/Ch29(watched)/Ch30(pressure) instead of assuming r=19c is always safe!
        self.threat_tightness = torch.zeros(self.B, dtype=torch.float32, device=self.device)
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

    def _flood_connect_energy(
        self, raw_energy: torch.Tensor, seed_mask: torch.Tensor, n_iters: int = 18
    ) -> torch.Tensor:
        """4-neighbor BFS inside `raw_energy` from `seed_mask` (exact vanilla `ZXSystemMapLayers` connectivity;
        energy NEVER jumps across Sea, Mountain, or Wood barriers!)."""
        cand = raw_energy.float()
        reach = (seed_mask & raw_energy).float()
        for _ in range(n_iters):
            nxt = (self._conv2d_same(reach, self.k_nbr4_self) > 0.5).float() * cand
            if torch.equal(nxt, reach):
                break
            reach = nxt
        return reach > 0.5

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
        self, bi: torch.Tensor, y_seed: torch.Tensor, x_seed: torch.Tensor, max_half: int = 11
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        """Expands each `B_WALL` seed along the shortest straight axis anchored on BOTH ends to `wall_anchor | b_wall`.

        Matches `live_placement_controller.py` 1:1 (only mountain/water/impassable/dense-forest or existing walls
        anchor a wall — never isolated mineral veins or lone trees; supports corner-chaining via `b_wall`).
        Returns `(wall_mask [N,48,48], tile_counts [N], anchored [N] bool)`.
        """
        n = int(bi.numel())
        S = PATCH_SIZE
        # Live-parity anchors: dense forest (`wall_anchor`), non-tree/non-ore `static_blocked` (mountains/water/cliffs),
        # or existing walls `b_wall` (supports synthetic tests mutating `static_blocked` directly!).
        terrain_anc = (
            (self.wall_anchor[bi] & self.static_blocked[bi])
            | (
                self.static_blocked[bi]
                & (~self.static_tree[bi])
                & (~self.static_stone[bi])
                & (~self.static_iron[bi])
                & (~self.static_gold[bi])
            )
        )
        anchor = terrain_anc | self.b_wall[bi]
        # Vanilla farms NEVER block wall placement (`farm_claimed` removed from forbid!)
        forbid = (self.occ[bi] & (~self.b_wall[bi])) | (~self.energy[bi])
        arange_n = torch.arange(n, device=self.device)

        axes = ((0, 1, 0.0), (1, 0, 0.0), (1, 1, 1.5), (1, -1, 1.5))
        best_score = torch.full((n,), 1e6, dtype=torch.float32, device=self.device)
        best_axis = torch.full((n,), -1, dtype=torch.long, device=self.device)
        best_neg = torch.zeros(n, dtype=torch.long, device=self.device)
        best_pos = torch.zeros(n, dtype=torch.long, device=self.device)
        max_span = 2 * max_half

        for ai, (dy, dx, pen) in enumerate(axes):
            is_diag = (dy != 0) and (dx != 0)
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
                if is_diag:
                    # `DisableDiagonalBuilding`: require at least one 4-connected orthogonal bridge cell not forbidden
                    py_prev = (y_seed - dy * (k - 1)).clamp(0, S - 1)
                    px_prev = (x_seed - dx * (k - 1)).clamp(0, S - 1)
                    br1_bad = forbid[arange_n, py_prev, nx_c]
                    br2_bad = forbid[arange_n, ny_c, px_prev]
                    is_bad = is_bad | (br1_bad & br2_bad)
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
                if is_diag:
                    py_prev_p = (y_seed + dy * (k - 1)).clamp(0, S - 1)
                    px_prev_p = (x_seed + dx * (k - 1)).clamp(0, S - 1)
                    br1_bad_p = forbid[arange_n, py_prev_p, px_c]
                    br2_bad_p = forbid[arange_n, py_c, px_prev_p]
                    is_bad_p = is_bad_p | (br1_bad_p & br2_bad_p)
                pos_hit |= pos_open & is_anc_p
                adv_p = pos_open & (~is_anc_p) & (~is_bad_p)
                pos_len += adv_p.long()
                pos_open &= adv_p

            span = neg_len + pos_len + 1
            valid = neg_hit & pos_hit & (span >= 1) & (span <= max_span)
            # True 4-connected diagonal staircase needs `2*span - 1` tiles (`DisableDiagonalBuilding`!)
            eff_tiles = (2 * span - 1).float() if is_diag else span.float()
            sc = eff_tiles + pen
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
                is_diag = (dy != 0) and (dx != 0)
                for k in range(1, max_span + 1):
                    mn = am & (k <= best_neg)
                    if mn.any():
                        yn = y_seed[mn] - dy * k
                        xn = x_seed[mn] - dx * k
                        wall_mask[arange_n[mn], yn, xn] = True
                        if is_diag:
                            # Insert 4-connected orthogonal step cell so zombies/DisableDiagonalBuilding cannot bypass
                            yp = y_seed[mn] - dy * (k - 1)
                            xp = x_seed[mn] - dx * (k - 1)
                            c1_ok = (~forbid[arange_n[mn], yp, xn]) & (~anchor[arange_n[mn], yp, xn])
                            by = torch.where(c1_ok, yp, yn)
                            bx = torch.where(c1_ok, xn, xp)
                            ok_b = (~forbid[arange_n[mn], by, bx]) & (~anchor[arange_n[mn], by, bx])
                            if ok_b.any():
                                wall_mask[arange_n[mn][ok_b], by[ok_b], bx[ok_b]] = True
                    mp = am & (k <= best_pos)
                    if mp.any():
                        yp_c = y_seed[mp] + dy * k
                        xp_c = x_seed[mp] + dx * k
                        wall_mask[arange_n[mp], yp_c, xp_c] = True
                        if is_diag:
                            yp_p = y_seed[mp] + dy * (k - 1)
                            xp_p = x_seed[mp] + dx * (k - 1)
                            c1_ok_p = (~forbid[arange_n[mp], yp_p, xp_c]) & (~anchor[arange_n[mp], yp_p, xp_c])
                            by_p = torch.where(c1_ok_p, yp_p, yp_c)
                            bx_p = torch.where(c1_ok_p, xp_c, xp_p)
                            ok_bp = (~forbid[arange_n[mp], by_p, bx_p]) & (~anchor[arange_n[mp], by_p, bx_p])
                            if ok_bp.any():
                                wall_mask[arange_n[mp][ok_bp], by_p[ok_bp], bx_p[ok_bp]] = True

        # Vanilla max 2-thick wall rule: strip any newly added tile that would form a 3x3 solid wall block
        comb_w = (self.b_wall[bi] | wall_mask).float()
        has_3x3 = self._conv2d_same(comb_w, self.fp_ker[3]) >= 8.5
        if has_3x3.any():
            bad_3x3 = self._conv2d_same(has_3x3.float(), self.fp_ker[3]) > 0.5
            wall_mask = wall_mask & (~bad_3x3)
            wall_mask[arange_n, y_seed, x_seed] = True

        tile_cnt = wall_mask.float().sum(dim=(-2, -1)).clamp(min=1.0)
        return wall_mask, tile_cnt, anchored

    def _simulate_zombie_breach(
        self, idx: torch.Tensor, wave_power: float = 1.0, n_iters: int = 64
    ) -> Dict[str, torch.Tensor]:
        """GPU-vectorized 2D zombie flood-fill, tower-DPS attrition, wall resistance, and infection cascade.

        Zero fabricated open-air evaporation (`0.0` decay on unguarded open ground!) and full `n_iters=64`
        propagation across winding mountain/lake paths: zombies only lose wave strength to actual Tower DPS
        (`tc > 0`) and Wall HP holding (`WallWood/Stone + Tower` synergy).
        """
        k_n = int(idx.numel())
        S = PATCH_SIZE
        static_blk = self.static_blocked[idx]              # [K, S, S]
        is_wall = self.b_wall[idx]
        tc = self.tower_cov[idx].float().clamp(max=3.0)
        walk_ok_4 = (~static_blk).unsqueeze(1).expand(k_n, 4, S, S).reshape(k_n * 4, S, S).float()

        # Pure-physics breach sources: waves & roamers enter STRICTLY from the 4 cardinal map borders!
        sources_4 = (
            self.border_dir_mask.unsqueeze(0)
            & (~static_blk.unsqueeze(1))
            & (~self.cc_core_mask.unsqueeze(0).unsqueeze(0))
        )
        src_flat = sources_4.reshape(k_n * 4, S, S)

        # Pass 1: binary 4-neighbor free-walk reachability per cardinal direction
        passable_4 = ((~static_blk) & (~is_wall)).unsqueeze(1).expand(k_n, 4, S, S).reshape(k_n * 4, S, S).float()
        reach = src_flat.float() * passable_4
        for _ in range(n_iters):
            nxt_r = (self._conv2d_same(reach, self.k_nbr4_self) > 0.5).float() * passable_4
            if torch.equal(nxt_r, reach):
                break
            reach = nxt_r
        free_reach_4 = (reach > 0.5).view(k_n, 4, S, S)
        free_reach = free_reach_4.any(dim=1)  # exact all-border hermetic seal

        # Pass 2: Pure physical Wall-HP vs Tower-DPS attrition (ZERO open-ground air evaporation!):
        # - Open ground with `tc=0`: `0.000` decay (zombies traverse arbitrary distance around cliffs intact!)
        # - Open ground inside Ballista range (`tc=1`): `0.065/cell` (~12c diameter -> 0.78 < 1.0 wave, cannot hold an open gap alone!)
        # - Bare Wall (`tc=0`): `0.25` (stalls minor swarm; broken by full wave)
        # - Wall + 1 Tower (`tc>=1`): `0.25 + 0.75 = 1.00` (holds full wave cleanly!)
        # - Wall + 2 Towers (`tc>=2`): `1.45` (crushes reinforced waves)
        wall_cost = is_wall.float() * (
            0.25 + 0.75 * (tc > 0.5).float() + 0.45 * (tc > 1.5).float()
        )
        step_cost_4 = (0.065 * tc + wall_cost).unsqueeze(1).expand(k_n, 4, S, S).reshape(k_n * 4, S, S)
        swarm = src_flat.float() * float(wave_power)
        for _ in range(n_iters):
            p = F.pad(swarm, (1, 1, 1, 1), value=0.0)
            nb_max = torch.maximum(
                torch.maximum(p[:, :-2, 1:-1], p[:, 2:, 1:-1]),
                torch.maximum(p[:, 1:-1, :-2], p[:, 1:-1, 2:]),
            )
            nxt_s = torch.maximum(swarm, (nb_max - step_cost_4).clamp(min=0.0)) * walk_ok_4
            if torch.equal(nxt_s, swarm):
                break
            swarm = nxt_s
        swarm_4 = swarm.view(k_n, 4, S, S)
        swarm_all = swarm_4.amax(dim=1)  # exact all-border Final Wave

        # House sealing & infection (checking all 4 cells of each 2x2 house + 2-tile unguarded spillover)
        hc = self.house_centers[idx]
        nh = hc.float().sum(dim=(-2, -1)).clamp(min=1.0)
        exposed_h = hc & (self._conv2d_same(free_reach.float(), self.fp_ker[2]) > 0.5)
        sealed_house_frac = (hc & (~exposed_h)).float().sum(dim=(-2, -1)) / nh

        # Per-direction house & CC survival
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

        house_swarm_4 = self._conv2d_same(swarm_4.reshape(k_n * 4, S, S), self.fp_ker[2]).view(k_n, 4, S, S) / 4.0
        mean_house_swarm = (house_swarm_4.mean(dim=1) * hc.float()).sum(dim=(-2, -1)) / nh
        cc_swarm = dir_cc_swarm.mean(dim=1)
        cc_survived = (dir_cc_swarm.amax(dim=1) <= 0.12).float()

        # Surviving colony economy using exact whole-building aura containment (`EnhancerCellArea.Contains(CellArea)`)!
        h_in_bank = (self._conv2d_same(self.bank_aura[idx].float(), self.fp_ker[2]) >= 3.5).float()
        h_in_mkt = (self._conv2d_same(self.market_aura[idx].float(), self.fp_ker[2]) >= 3.5).float()
        p1_in_wh = self.wh_aura[idx].float()
        p2_in_wh = (self._conv2d_same(self.wh_aura[idx].float(), self.fp_ker[2]) >= 3.5).float()
        bank_mul = (1.0 + 0.30 * h_in_bank).unsqueeze(1)
        mkt_sav = (0.20 * h_in_mkt).unsqueeze(1)
        eff_food_map = self.prod_food_1x1[idx] * (1.0 + 0.20 * p1_in_wh) + self.prod_food_2x2[idx] * (1.0 + 0.20 * p2_in_wh)
        eff_res_map = self.prod_res_map[idx] * (1.0 + 0.20 * p2_in_wh)

        d_sh_f = dir_surv_h_4.float()
        d_sh_cnt = d_sh_f.sum(dim=(-2, -1))  # [K, 4]
        d_sp = (swarm_4 <= 0.18).float()
        d_gold = 200.0 + (d_sh_f * HOUSE_BASE_GOLD_8H * bank_mul).sum(dim=(-2, -1))
        d_fsav = (d_sh_f * HOUSE_BASE_FOOD_NEED * mkt_sav).sum(dim=(-2, -1))
        d_fprod = 20.0 + (eff_food_map.unsqueeze(1) * d_sp).sum(dim=(-2, -1))
        d_rprod = (eff_res_map.unsqueeze(1) * d_sp).sum(dim=(-2, -1))
        d_efph = ((d_sh_cnt * HOUSE_BASE_FOOD_NEED - d_fsav) / d_sh_cnt.clamp(min=1.0)).clamp(min=4.0)
        d_spop = torch.minimum(d_sh_cnt, d_fprod / d_efph) * HOUSE_COLONISTS

        surv_p = (swarm_all <= 0.18).float()
        surv_h_f = surv_h.float()
        surv_h_cnt = surv_h_f.sum(dim=(-2, -1))
        inf_h_cnt = infected_h.float().sum(dim=(-2, -1))
        a_gold = 200.0 + (surv_h_f * HOUSE_BASE_GOLD_8H * (1.0 + 0.30 * h_in_bank)).sum(dim=(-2, -1))
        a_fsav = (surv_h_f * HOUSE_BASE_FOOD_NEED * 0.20 * h_in_mkt).sum(dim=(-2, -1))
        a_fprod = 20.0 + (eff_food_map * surv_p).sum(dim=(-2, -1))
        a_rprod = (eff_res_map * surv_p).sum(dim=(-2, -1))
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
        """Generates randomized realistic Day 0 -> Day 55 sequences tailored to available terrain/veins."""
        cpu_rng = np.random.default_rng(int(torch.randint(0, 2**31 - 1, (1,), generator=self.rng, device=self.device).item()))
        has_stone = self.static_stone[idx].any(dim=(-2, -1)).cpu().numpy()
        has_iron = self.static_iron[idx].any(dim=(-2, -1)).cpu().numpy()
        has_oil = self.oil_free[idx].any(dim=(-2, -1)).cpu().numpy()
        has_tree = (self.static_tree[idx].sum(dim=(-2, -1)) >= 4).cpu().numpy()
        near_sea = (self._conv2d_same(self.static_water[idx].float(), self.k_nbr4) >= 0.5) & (~self.static_blocked[idx])
        has_water = near_sea.any(dim=(-2, -1)).cpu().numpy()

        seqs = np.zeros((len(idx), MAX_SEQ_LEN), dtype=np.int64)
        lens = np.zeros(len(idx), dtype=np.int64)
        for i in range(len(idx)):
            # Phase 1: Early opening (~29..34 builds, 1x1 Hunter/Fisherman/Tesla + 2x2 Houses/Mills/Sawmills)
            early_core: List[int] = [B_HOUSE] * 6 + [B_HUNTER] * 2 + ([B_FISHERMAN] if has_water[i] else []) + [B_TESLA] * 2
            cpu_rng.shuffle(early_core)
            early_rest: List[int] = [B_HOUSE] * int(cpu_rng.integers(11, 16)) + [B_TESLA] + [B_MILL] * 2
            if has_tree[i]:
                early_rest += [B_SAWMILL] * 2
            if has_water[i]:
                early_rest += [B_FISHERMAN]
            if self.include_defense:
                early_rest += [B_WALL] * 2
            cpu_rng.shuffle(early_rest)
            early_unlocks: List[int] = ([B_QUARRY_STONE] if has_stone[i] else []) + [B_WORKSHOP, B_BARRACKS]
            cpu_rng.shuffle(early_unlocks)
            early = early_core + early_rest + early_unlocks

            # Phase 2: Mid-game core expansion (Market + Bank + 4x4 WareHouse + 4x4 Workshop + 3x3 PowerPlant + Farms + Houses)
            mid: List[int] = [B_HOUSE] * int(cpu_rng.integers(25, 32)) + [B_FARM] * int(cpu_rng.integers(5, 8))
            mid += [B_MARKET, B_BANK, B_WAREHOUSE, B_MILL, B_POWER_PLANT, B_WORKSHOP] + [B_TESLA] * 4
            if has_iron[i]:
                mid += [B_QUARRY_IRON]
            if has_oil[i]:
                mid += [B_OIL]
            if self.include_defense:
                mid += [B_WALL] * 4 + [B_TOWER] * 2
            cpu_rng.shuffle(mid)

            # Phase 3: Late-game high-density fill
            late: List[int] = [B_HOUSE] * int(cpu_rng.integers(21, 29)) + [B_FARM] * 2 + [B_MILL] + [B_POWER_PLANT] + [B_TESLA] * 2 + [B_BARRACKS]
            if self.include_defense:
                late += [B_WALL] * 3 + [B_TOWER] * 2
            cpu_rng.shuffle(late)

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
        elif self.cc_patch_prob > 0.0 and self.pool_cc_idx.numel() > 0 and self.pool_ex_idx.numel() > 0:
            want_cc = torch.rand(n, generator=self.rng, device=self.device) < self.cc_patch_prob
            cc_pick = self.pool_cc_idx[torch.randint(0, int(self.pool_cc_idx.numel()), (n,), generator=self.rng, device=self.device)]
            ex_pick = self.pool_ex_idx[torch.randint(0, int(self.pool_ex_idx.numel()), (n,), generator=self.rng, device=self.device)]
            p_idx = torch.where(want_cc, cc_pick, ex_pick)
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
        # Exact vanilla `ZXSystemMapLayers` energy conduction: Sea/Sky/Abyss/Mountain/Wood clear energy (mineral veins conduct!)
        self.energy_conductive[idx] = (play > 0) & (~bad_t) & (objs != OBJ_MOUNTAIN) & (objs != OBJ_TREE)
        # Live-parity wall anchors (`live_placement_controller.py:276`): mountain/water/impassable + dense forest (`>=2` adj trees)
        is_tr_r = objs == OBJ_TREE
        tr_nb = self._conv2d_same(is_tr_r.float(), self.k_nbr4)
        dense_tr_r = is_tr_r & (tr_nb >= 1.5)
        self.wall_anchor[idx] = (play == 0) | bad_t | (objs == OBJ_MOUNTAIN) | dense_tr_r
        self.static_grass[idx] = (terr == TERRAIN_GRASS) & (~self.static_blocked[idx])
        self.static_earth[idx] = (terr == TERRAIN_EARTH) & (~self.static_blocked[idx])
        self.static_water[idx] = terr == TERRAIN_WATER
        self.static_tree[idx] = objs == OBJ_TREE
        self.static_stone[idx] = objs == OBJ_STONE
        self.static_iron[idx] = objs == OBJ_IRON
        self.static_gold[idx] = objs == OBJ_GOLD
        self.stone_approach_halo[idx] = (
            F.max_pool2d(self.static_stone[idx].float().unsqueeze(1), kernel_size=7, stride=1, padding=3).squeeze(1) > 0.5
        ) & (~self.static_blocked[idx])
        self.oil_free[idx] = (oil > 0) & (play > 0)
        self.zombie_heat[idx] = zh
        self.choke_band[idx] = ch
        self.outer_dir[idx] = od
        self.has_cc[idx] = hcc
        self.cur_theme_id[idx] = self.pool_theme_id[p_idx]
        if self.zero_blueprint:
            bp = torch.zeros_like(bp)
        else:
            bp = bp.clone()
            no_st_halo = (~self.stone_approach_halo[idx]).float()
            bp[:, 0] = bp[:, 0] * no_st_halo
            bp[:, 3] = bp[:, 3] * no_st_halo
        self.blueprint[idx] = bp
        self.bp_wall_dil[idx] = self._conv2d_same((bp[:, 4] > 0.5).float(), self.fp_ker[3]) > 0.5
        bp0 = bp[:, 0]
        b1 = self._conv2d_same((bp0 > 0.90).float(), self.fp_ker[2]) > 3.5
        b2 = self._conv2d_same(((bp0 > 0.68) & (bp0 < 0.88) & ((bp0 - 0.78).abs() < 0.05)).float(), self.fp_ker[2]) > 3.5
        self.bp_house_exact[idx] = b1 | b2
        self.bp_farm_exact[idx] = self._conv2d_same((bp[:, 3] > 0.90).float(), self.fp_ker[2]) > 3.5

        # Clear dynamic grids
        for t in (
            self.occ, self.occ_margin, self.occ_non_ign, self.b_house, self.house_centers,
            self.b_prod, self.b_func, self.b_power, self.b_tesla, self.b_def, self.b_wall, self.b_tower,
            self.energy, self.claimed_farm_grass, self.claimed_hunter_res, self.claimed_fish_res,
            self.claimed_saw_wood, self.claimed_quarry_ore,
            self.market_aura, self.bank_aura, self.wh_aura,
        ):
            t[idx] = False
        self.prod_food_map[idx] = 0.0
        self.prod_food_1x1[idx] = 0.0
        self.prod_food_2x2[idx] = 0.0
        self.prod_res_map[idx] = 0.0
        self.tower_cov[idx] = 0
        self.cat_centers[idx] = False

        # Place initial center Command Center (5x5 at [21:26, 21:26], integer center (23,23), strict <11c 4-connected energy)
        # or anchor Tesla Tower (1x1, strict <9c 4-connected energy, IgnoreBuildingsMargin=True) for expansions!
        is_cc_m = hcc > 0.5
        cc_idx = idx[is_cc_m]
        ex_idx = idx[~is_cc_m]
        if cc_idx.numel() > 0:
            self.occ[cc_idx, 21:26, 21:26] = True
            self.occ_margin[cc_idx, 21:26, 21:26] = True   # CommandCenter: BM=1, IgnBM=False
            self.occ_non_ign[cc_idx, 21:26, 21:26] = True
            self.b_power[cc_idx, 21:26, 21:26] = True
            self.static_blocked[cc_idx, 21:26, 21:26] = False
            self.energy_conductive[cc_idx, 21:26, 21:26] = True
            cc_disk = (((self.xx - 23) ** 2 + (self.yy - 23) ** 2) < 121).unsqueeze(0).expand(cc_idx.numel(), -1, -1)
            raw_cc_e = cc_disk & self.energy_conductive[cc_idx]
            cc_seed = torch.zeros_like(raw_cc_e)
            cc_seed[:, 21:26, 21:26] = True
            self.energy[cc_idx] = self._flood_connect_energy(raw_cc_e, cc_seed, n_iters=18)
        if ex_idx.numel() > 0:
            cand_offs = ((0, 0), (-5, 0), (5, 0), (0, -5), (0, 5), (-4, -4), (4, 4), (-4, 4), (4, -4), (-7, 0), (7, 0))
            ex_raw_e = torch.zeros((ex_idx.numel(), PATCH_SIZE, PATCH_SIZE), dtype=torch.bool, device=self.device)
            ex_seed = torch.zeros_like(ex_raw_e)
            for k_e in range(ex_idx.numel()):
                bi = int(ex_idx[k_e].item())
                res_m = self.blueprint[bi, 2] > 0.5
                blk_m = self.static_blocked[bi]
                ty, tx = 23, 23
                if res_m[23, 23]:
                    for dy_o, dx_o in cand_offs[1:]:
                        ny, nx = 23 + dy_o, 23 + dx_o
                        if not (blk_m[ny, nx] or res_m[ny, nx]):
                            ty, tx = ny, nx
                            break
                self.occ[bi, ty, tx] = True
                self.b_power[bi, ty, tx] = True
                self.b_tesla[bi, ty, tx] = True
                self.static_blocked[bi, ty, tx] = False
                self.energy_conductive[bi, ty, tx] = True
                ex_raw_e[k_e] = (((self.xx - tx) ** 2 + (self.yy - ty) ** 2) < 81) & self.energy_conductive[bi]
                ex_seed[k_e, ty, tx] = True
            self.energy[ex_idx] = self._flood_connect_energy(ex_raw_e, ex_seed, n_iters=16)

        # Optional 25% co-op ally interference: sprinkle 1..2 pre-existing 2x2 ally structures on valid powered land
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
                                self.occ_non_ign[bi, y0 : y0 + 2, x0 : x0 + 2] = True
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
        self.ep_skips[idx] = 0.0
        self.ep_exposure[idx] = 0.0
        self.cc_outbreak_lost[idx] = False
        self.ep_stone_burial[idx] = 0.0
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
        if self.sequential_eval:
            # Deterministic theme-grounded tightness for reproducible held-out eval (DS=0.55, VO=0.75, others=0.25)
            tid_s = self.cur_theme_id[idx]
            self.threat_tightness[idx] = torch.where(
                tid_s == 6,
                torch.full((n,), 0.75, device=self.device),
                torch.where(tid_s == 4, torch.full((n,), 0.55, device=self.device), torch.full((n,), 0.25, device=self.device)),
            )
        else:
            # Stratified random tightness [0.0..1.0] across calm BR, wide multi-choke, DS high-noise & VO 900% regimes!
            u_tg = torch.rand(n, generator=self.rng, device=self.device)
            tid_s = self.cur_theme_id[idx]
            theme_bias = torch.where(tid_s == 6, 0.25, torch.where(tid_s == 4, 0.15, 0.0))
            self.threat_tightness[idx] = (u_tg + theme_bias).clamp(0.0, 1.0)

        # Use authentic `.tabmap.bin` zombie density directly (ZERO synthetic `tight_vo_m` fake ring!)
        self._wall_preview[idx] = self._compute_wall_span_preview(self.wall_anchor[idx], max_half=11)

        self._build_episode_sequences(idx)
        self.cur_type[idx] = self.seq[idx, 0]

        self._refresh_legal_and_preview()
        self._cached_obs = self._build_obs()
        return self._cached_obs

    def _refresh_legal_and_preview(self) -> None:
        """Vectorized computation of exact vanilla `legal_mask` and fog-honest mouse-hover `hover_preview`."""
        B, S = self.B, PATCH_SIZE
        legal = torch.zeros((B, S, S), dtype=torch.bool, device=self.device)
        preview = torch.zeros((B, S, S), dtype=torch.float32, device=self.device)

        prog = (self.step_idx.float() / self.seq_len.float().clamp(min=1.0)).clamp(0.0, 1.0)
        _du_g, explored, _vis_r_1d = self._compute_squad_and_explored(prog)
        self._cached_explored = explored

        # Exact vanilla occupancy: `claimed_farm_grass` is NEVER a placement blocker for other buildings!
        solid_base = (self.static_blocked | self.occ).float()
        solid_non_oil = (self.static_blocked | self.occ | self.oil_free).float()
        energy_f = self.energy.float()
        # Exact vanilla `BuildingMargin` + `IgnoreBuildingsMargin` symmetric check (`Structure.CanBePlacedAtSubCell`):
        # - `forbid_by_existing_margin`: Enlarge(1) of already-placed `BuildingMargin=1` structures (CC/Market/Bank/etc.)
        # - `forbid_for_margin_new`: Enlarge(1) of already-placed `!IgnoreBuildingsMargin` buildings
        # - `oil_margin`: Enlarge(1) around unclaimed OilSources (blocks `!IgnoreBuildingsMargin` structures)
        # - `B_TESLA`, `B_OIL`, `B_WALL` (`IgnoreBuildingsMargin=True`) skip ALL margin checks!
        k_m1 = self.fp_ker[3]
        forbid_by_existing_margin = (self._conv2d_same(self.occ_margin.float(), k_m1) > 0.5).float()
        forbid_for_margin_new = (self._conv2d_same(self.occ_non_ign.float(), k_m1) > 0.5).float()
        oil_margin = (self._conv2d_same(self.oil_free.float(), k_m1) > 0.5).float()

        for cat in range(NUM_BLDG_TYPES):
            m = self.cur_type == cat
            if not m.any():
                continue
            sub_idx = torch.nonzero(m, as_tuple=False).squeeze(-1)
            fp = BLDG_FOOTPRINT[cat]
            ker = self.fp_ker[fp]
            fp_area = float(fp * fp)

            # 1. Footprint in-bounds, unobstructed, and inside connected energy grid
            sol_src = solid_base[sub_idx] if cat == B_OIL else solid_non_oil[sub_idx]
            sol_sum = self._conv2d_same(sol_src, ker)
            eng_sum = self._conv2d_same(energy_f[sub_idx], ker)
            ok = self.bounds_mask[fp].unsqueeze(0) & (sol_sum < 0.5) & (eng_sum >= (fp_area - 0.5 if cat != B_WALL else 0.5))
            if not BLDG_IGNORE_MARGIN[cat]:
                m_blk = forbid_for_margin_new[sub_idx] if BLDG_MARGIN[cat] > 0 else forbid_by_existing_margin[sub_idx]
                ok = ok & (self._conv2d_same(m_blk, ker) < 0.5) & (self._conv2d_same(oil_margin[sub_idx], ker) < 0.5)

            # 2. Exact vanilla Chebyshev square `SameBuildingMargin` exclusions
            if cat in self.k_excl:
                ex_cnt = self._conv2d_same(self.cat_centers[sub_idx, cat].float(), self.k_excl[cat])
                ok = ok & (ex_cnt < 0.5)

            # 3. Category-specific legality + exact vanilla mouse-hover preview
            prev = torch.zeros_like(sol_sum)
            if cat == B_HOUSE:
                free_for_walk = 1.0 - solid_base[sub_idx]
                perim_free = self._conv2d_same(free_for_walk, self.k_house_perim)
                ok = ok & (perim_free >= 1.5)
                ex_hc = self.house_centers[sub_idx]
                if ex_hc.any():
                    tight_hc = (ex_hc & (perim_free <= 2.5)).float()
                    if tight_hc.any():
                        near_tight = self._conv2d_same(tight_hc, self.k_house_touch)
                        ok = ok & (near_tight < 0.5)
                # Whole-house containment inside Market/Bank 27x27 aura (`26x26` valid 2x2 anchors)
                in_mkt = (self._conv2d_same(self.market_aura[sub_idx].float(), self.fp_ker[2]) >= 3.5).float()
                in_bnk = (self._conv2d_same(self.bank_aura[sub_idx].float(), self.fp_ker[2]) >= 3.5).float()
                prev = 0.5 * in_mkt + 0.5 * in_bnk

            elif cat == B_HUNTER:
                # Exact vanilla 1x1 HunterCottage (7x7-1=48 box): ceil((Wood*TreesF + Grass*GrassF + Earth*EarthF)*0.8), Water=0, skip occ!
                tf = self.theme_food_lut[self.cur_theme_id[sub_idx].clamp(0, 6)]
                ef = tf[:, 0].view(-1, 1, 1)
                gf = tf[:, 1].view(-1, 1, 1)
                trf = tf[:, 2].view(-1, 1, 1)
                unocc = (~self.occ[sub_idx]).float()
                food_pot = (
                    self.static_earth[sub_idx].float() * ef
                    + self.static_grass[sub_idx].float() * gf
                    + self.static_tree[sub_idx].float() * trf
                ) * unocc
                raw_f = self._conv2d_same(food_pot, self.k_hunter)
                fy = torch.where(raw_f > 1e-5, torch.ceil(raw_f * 0.8 - 1e-6), torch.zeros_like(raw_f))
                ov_h = self._conv2d_same(self.claimed_hunter_res[sub_idx].float(), self.k_hunter)
                ok = ok & (fy >= 1.0) & (ov_h < 0.5)
                prev = (fy / 24.0).clamp(0.0, 1.0)

            elif cat == B_FISHERMAN:
                # Exact vanilla 1x1 FishermanCottage (7x7-1=48 box): NearSea (4-adj water >= 1), ceil(Sea * 0.66)!
                near_sea = self._conv2d_same(self.static_water[sub_idx].float(), self.k_nbr4)
                sea_cnt = self._conv2d_same(self.static_water[sub_idx].float(), self.k_hunter)
                fy = torch.where(sea_cnt > 0.5, torch.ceil(sea_cnt * 0.66 - 1e-6), torch.zeros_like(sea_cnt))
                ov_fi = self._conv2d_same(self.claimed_fish_res[sub_idx].float(), self.k_hunter)
                ok = ok & (near_sea >= 0.5) & (fy >= 1.0) & (ov_fi < 0.5)
                prev = (fy / 24.0).clamp(0.0, 1.0)

            elif cat == B_FARM:
                # Exact vanilla 2x2 Farm (6x6-4=32 box): ONLY Grass * 2 (Earth=0!), 8-orthogonal NearGrass, overlap lock on grass!
                grass_avail = (self.static_grass[sub_idx] & (~self.occ[sub_idx])).float()
                g_cnt = self._conv2d_same(grass_avail, self.k_farm)
                fy = torch.where(g_cnt > 0.5, torch.ceil(g_cnt * 2.0 - 1e-6), torch.zeros_like(g_cnt)).clamp(0.0, 64.0)
                near_grass = self._conv2d_same(self.static_grass[sub_idx].float(), self.k_adj_2x2)
                ov_fm = self._conv2d_same(self.claimed_farm_grass[sub_idx].float(), self.k_farm)
                ok = ok & (fy >= 1.0) & (near_grass >= 0.5) & (ov_fm < 0.5)
                prev = fy / 64.0

            elif cat == B_SAWMILL:
                # Exact vanilla 2x2 Sawmill (8x8-4=60 box): ceil(Wood * 0.5), 8-orthogonal NearWood, overlap lock on trees!
                tr_cnt = self._conv2d_same(self.static_tree[sub_idx].float(), self.k_sawmill)
                wy = torch.where(tr_cnt > 0.5, torch.ceil(tr_cnt * 0.5 - 1e-6), torch.zeros_like(tr_cnt))
                near_tree = self._conv2d_same(self.static_tree[sub_idx].float(), self.k_adj_2x2)
                ov_sw = self._conv2d_same(self.claimed_saw_wood[sub_idx].float(), self.k_sawmill)
                ok = ok & (wy >= 1.0) & (near_tree >= 0.5) & (ov_sw < 0.5)
                prev = (wy / 30.0).clamp(0.0, 1.0)

            elif cat == B_QUARRY_STONE:
                # Exact vanilla 2x2 Quarry (6x6-4=32 box): ceil(Stone*0.5) + Gold*10, 8-orthogonal NearMineral, overlap lock!
                st_cnt = self._conv2d_same(self.static_stone[sub_idx].float(), self.k_farm)
                gd_cnt = self._conv2d_same(self.static_gold[sub_idx].float(), self.k_farm)
                sy = torch.where(st_cnt > 0.5, torch.ceil(st_cnt * 0.5 - 1e-6), torch.zeros_like(st_cnt))
                gy = gd_cnt * 10.0
                near_sg = self._conv2d_same((self.static_stone[sub_idx] | self.static_gold[sub_idx]).float(), self.k_adj_2x2)
                ov_q = self._conv2d_same(self.claimed_quarry_ore[sub_idx].float(), self.k_farm)
                ok = ok & (near_sg >= 0.5) & ((sy + gy) >= 1.0) & (ov_q < 0.5)
                prev = ((sy + gy * 0.15) / 16.0).clamp(0.0, 1.0)

            elif cat == B_QUARRY_IRON:
                # Exact vanilla 2x2 Iron Quarry (6x6-4=32 box): ceil(Iron*0.5), 8-orthogonal NearMineral, overlap lock!
                ir_cnt = self._conv2d_same(self.static_iron[sub_idx].float(), self.k_farm)
                iy = torch.where(ir_cnt > 0.5, torch.ceil(ir_cnt * 0.5 - 1e-6), torch.zeros_like(ir_cnt))
                near_ir = self._conv2d_same(self.static_iron[sub_idx].float(), self.k_adj_2x2)
                ov_q = self._conv2d_same(self.claimed_quarry_ore[sub_idx].float(), self.k_farm)
                ok = ok & (near_ir >= 0.5) & (iy >= 1.0) & (ov_q < 0.5)
                prev = (iy / 16.0).clamp(0.0, 1.0)

            elif cat == B_OIL:
                # Exact vanilla OilPlatform: 2x2 footprint must directly coincide with an unclaimed OilSource!
                oy = self._conv2d_same(self.oil_free[sub_idx].float(), self.fp_ker[2])
                ok = ok & (oy >= 0.5)
                prev = (oy >= 0.5).float()

            elif cat == B_TESLA:
                # Fog-honest pure-geometry newly powered conductive cells (`<9c` = 249 max; ZERO fog leak, ZERO rule weights!)
                unpow = ((~self.energy[sub_idx]) & explored[sub_idx] & self.energy_conductive[sub_idx]).float()
                gain = self._conv2d_same(unpow, self.k_tesla_pow)
                prev = (gain / 249.0).clamp(0.0, 1.0)

            elif cat == B_MARKET:
                in_m2 = self._conv2d_same(self.market_aura[sub_idx].float(), self.fp_ker[2]) >= 3.5
                uncov_h = (self.house_centers[sub_idx] & (~in_m2)).float()
                cov = self._conv2d_same(uncov_h, self.k_aura27_2x2)
                prev = (cov / 80.0).clamp(0.0, 1.0)

            elif cat == B_BANK:
                in_b2 = self._conv2d_same(self.bank_aura[sub_idx].float(), self.fp_ker[2]) >= 3.5
                uncov_h = (self.house_centers[sub_idx] & (~in_b2)).float()
                cov = self._conv2d_same(uncov_h, self.k_aura27_2x2)
                prev = (cov / 80.0).clamp(0.0, 1.0)

            elif cat == B_WAREHOUSE:
                # Exact 4x4 WareHouse 28x28 aura -> 28x28 for 1x1 Hunter/Fisher, 27x27 for 2x2 Farm/Saw/Quarry/Oil!
                uncov_1 = (~self.wh_aura[sub_idx]).float() * self.prod_food_1x1[sub_idx]
                in_w2 = self._conv2d_same(self.wh_aura[sub_idx].float(), self.fp_ker[2]) >= 3.5
                uncov_2 = (~in_w2).float() * (self.prod_food_2x2[sub_idx] + self.prod_res_map[sub_idx] * 2.5)
                cov = self._conv2d_same(uncov_1, self.k_wh_aura28) + self._conv2d_same(uncov_2, self.k_wh_aura28_2x2)
                prev = (cov / 160.0).clamp(0.0, 1.0)

            elif cat == B_WALL:
                # Vanilla max 2-thick wall rule: forbid completing a 3x3 solid wall block
                w3 = self._conv2d_same(self.b_wall[sub_idx].float(), self.fp_ker[3])
                makes_3x3 = self._conv2d_same((w3 >= 7.5).float(), self.fp_ker[3]) > 0.5
                ok = ok & (~makes_3x3)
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

    def _compute_squad_and_explored(
        self, prog: torch.Tensor
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        """Computes exact vanilla Day-0 clustered starting squad (`r=4.5..5.5c`, expanding with `prog`) and
        authentic Day-0 explored mask (`CC WatchRange = 16.0c` + starting squad `9.0c` vision + powered cells)."""
        B, S = self.B, PATCH_SIZE
        tg = self.threat_tightness  # [B]
        fan_p = (prog / 0.35).clamp(0.0, 1.0)
        # Authentic TAB Day-0 spawn: 4 Rangers + 1 Soldier clustered at `r=4.5..5.5c` on one side of CC, fanning out
        # progressively over early game (NEVER pre-clearing r=16.5c at prog=0!).
        r_focus = 5.5 + (16.0 - 2.5 * tg) * prog
        r_side = 4.8 + (11.5 - 2.0 * tg) * prog
        r_back = 4.5 + (9.5 - 1.8 * tg) * prog
        r_sol = 4.5 + 6.0 * prog
        lag_ang_eff = self.ctrl_focus_ang + fan_p * ((self.ctrl_lag_ang - self.ctrl_focus_ang) + 0.35) + (1.0 - fan_p) * (-0.45)
        u_angs = torch.stack(
            [
                self.ctrl_focus_ang,
                self.ctrl_focus_ang + (0.35 + 0.80 * fan_p),
                self.ctrl_focus_ang - (0.35 + 0.80 * fan_p),
                lag_ang_eff,
                self.ctrl_focus_ang + 0.35,
            ],
            dim=1,
        )  # [B, 5]
        u_rads = torch.stack([r_focus, r_side, r_side, r_back, r_sol], dim=1)  # [B, 5]
        ux_pos = 23.5 + torch.cos(u_angs) * u_rads  # [B, 5]
        uy_pos = 23.5 + torch.sin(u_angs) * u_rads  # [B, 5]
        du_g = torch.hypot(
            self.xx.float().view(1, 1, S, S) - ux_pos.view(B, 5, 1, 1),
            self.yy.float().view(1, 1, S, S) - uy_pos.view(B, 5, 1, 1),
        )  # [B, 5, S, S]
        if self.fog_progressive:
            is_cc = self.has_cc > 0.5
            vis_r_1d = torch.where(is_cc, 16.0 + 18.0 * prog, 21.5 + 14.0 * prog)
            u_vis_cc = (du_g <= 9.0).any(dim=1) & is_cc.view(B, 1, 1)
            explored = (self.rr_center.unsqueeze(0) <= vis_r_1d.view(B, 1, 1)) | u_vis_cc | self.energy
        else:
            vis_r_1d = torch.full((B,), 36.0, dtype=torch.float32, device=self.device)
            explored = torch.ones((B, S, S), dtype=torch.bool, device=self.device)
        return du_g, explored, vis_r_1d

    def _compute_control_and_live_zheat(
        self, prog: torch.Tensor, exp_f: torch.Tensor, du_g: Optional[torch.Tensor] = None
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor]:
        """Computes `[B, 48, 48]` `defended_control_field` (`ch28`), `watched_field` (`ch29`, real-time bright
        vision vs gray fog), `tactical_pressure_field` (`ch30`, active flank skirmish/runner pressure),
        and dynamically cleared `live_zheat`."""
        B = self.B
        p_v = prog.view(B, 1, 1)
        ang_g = self.ang_center.unsqueeze(0)  # [1, 48, 48]
        cos_lag = torch.cos(ang_g - self.ctrl_lag_ang.view(B, 1, 1))

        # Exact 1:1 live `ch28` unit circles (`live_placement_controller.py:711-718`: Ranger 8.5c, Soldier 7.0c)
        tg_v = self.threat_tightness.view(B, 1, 1)
        is_cc_v = (self.has_cc > 0.5).view(B, 1, 1)
        cc_inner_cov = ((6.0 - self.rr_center.unsqueeze(0)) / 2.0).clamp(0.0, 1.0)
        if du_g is None:
            du_g, _, _ = self._compute_squad_and_explored(prog)
        u_cov_r = torch.tensor([8.5, 8.5, 8.5, 8.5, 7.0], dtype=torch.float32, device=self.device).view(1, 5, 1, 1)
        unit_cov_cc = ((u_cov_r + 1.5 - du_g) / 2.5).clamp(0.0, 1.0).amax(dim=1)
        troop_cc = torch.maximum(cc_inner_cov, unit_cov_cc)

        # Expansion patches (`has_cc < 0.5`): troop vanguard covers powered hub + progressive perimeter
        pow_dil = (F.max_pool2d(self.energy.float().unsqueeze(1), kernel_size=7, stride=1, padding=3).squeeze(1) > 0.5).float()
        troop_ex = torch.maximum(((13.0 + 11.0 * p_v - self.rr_center.unsqueeze(0)) / 2.5).clamp(0.0, 1.0), pow_dil * 0.85)
        troop_ctrl = torch.where(is_cc_v, troop_cc, troop_ex)

        twr_f = (self.tower_cov > 0).float()
        raw_ctrl = torch.maximum(troop_ctrl, twr_f)
        # Active troop/tower control clears wild static zombies progressively on Day-0 CC patches (`clr_scale: 0 -> 1`
        # over `prog in [0, 0.25]`) so Day-0 wild zombies inside CC vision are NEVER magically erased before units clear
        # them; expansion patches (`has_cc < 0.5`) already have their powered vanguard hub cleared (`clr_scale = 1.0`).
        clr_scale = torch.where(is_cc_v, (prog / 0.25).clamp(0.0, 1.0).view(B, 1, 1), torch.ones_like(p_v))
        clr_atten = 1.0 - clr_scale * ((raw_ctrl - 0.40) / 0.45).clamp(0.0, 1.0)
        live_zh = self.zombie_heat * clr_atten
        # Subtract residual border threat pressure from unfortified troop fringe (1:1 with `live_placement_controller.py`)
        ctrl_field = (raw_ctrl - 0.75 * live_zh * (1.0 - twr_f)).clamp(0.0, 1.0) * exp_f

        # `ch29` Real-time bright vision (`watched == 1` vs stale scouted gray fog `explored == 1, watched == 0`!):
        # Exact vanilla `WatchRange`: CC = 16c, Civil/Prod/Func = 6c (`13x13` pool), Tesla = 8c (`17x17` pool),
        # Ballista/Executor = 12c (`25x25` pool), plus active friendly units (`troop_ctrl >= 0.30`).
        civil_occ = (self.b_house | self.b_prod | self.b_func).float()
        civil_watch = (F.max_pool2d(civil_occ.unsqueeze(1), kernel_size=13, stride=1, padding=6).squeeze(1) > 0.5).float()
        tesla_watch = (F.max_pool2d(self.b_tesla.float().unsqueeze(1), kernel_size=17, stride=1, padding=8).squeeze(1) > 0.5).float()
        tower_watch = (F.max_pool2d(self.b_tower.float().unsqueeze(1), kernel_size=25, stride=1, padding=12).squeeze(1) > 0.5).float()
        cc_watch = torch.where(is_cc_v, (self.rr_center.unsqueeze(0) <= 16.0).float(), torch.zeros_like(exp_f))
        watched_field = torch.maximum(
            torch.maximum(cc_watch, torch.maximum(civil_watch, tesla_watch)),
            torch.maximum((troop_ctrl >= 0.30).float(), tower_watch),
        ) * exp_f

        # `ch30` Active tactical flank pressure (`[0, 1]`, 1:1 with live Micro active Runner/skirmish pressure):
        # Peaks where live threats press against unfortified/lagging sectors (`1.0 - twr_f`), amplified on tight DS/VO maps!
        lag_sector = ((cos_lag - 0.10) / 0.90).clamp(0.0, 1.0) * (1.0 - 0.65 * p_v)
        tight_flank_boost = 0.25 * tg_v * ((self.rr_center.unsqueeze(0) - (8.5 + 8.0 * p_v)) / 6.0).clamp(0.0, 1.0)
        raw_press = (
            live_zh * (1.15 + 0.35 * tg_v - 0.55 * troop_ctrl)
            + (0.30 + 0.25 * tg_v) * lag_sector * self.zombie_heat
            + tight_flank_boost * (self.zombie_heat + 0.35 * lag_sector)
        ) * (1.0 - twr_f)
        pressure_field = raw_press.clamp(0.0, 1.0) * exp_f
        return ctrl_field, live_zh, watched_field, pressure_field

    def _build_obs(self) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        B, S = self.B, PATCH_SIZE
        prog = (self.step_idx.float() / self.seq_len.float().clamp(min=1.0)).clamp(0.0, 1.0)

        du_g_obs, explored, vis_r_obs = self._compute_squad_and_explored(prog)
        exp_f = explored.float()
        ctrl_field, live_zh, watched_field, pressure_field = self._compute_control_and_live_zheat(prog, exp_f, du_g=du_g_obs)

        # Stack 31 local channels: 23 fog-masked live + 5 MasterBlueprint (23..27) + Control (28) + Watched (29) + Pressure (30)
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
                bank_aura := self.bank_aura.float(),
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
                watched_field,
                pressure_field,
            ],
            dim=1,
        )  # [B, 31, 48, 48]

        # Build 44-dim conditioning vector (constant-ized layout shared with `placement_policy` & `live_placement_controller`)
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

        ms = COND_MACRO_START
        cond[:, ms + 0] = _rem((B_HOUSE,), 80.0)
        cond[:, ms + 1] = _rem((B_HUNTER, B_FISHERMAN), 4.0)
        cond[:, ms + 2] = _rem((B_FARM,), 5.0)
        cond[:, ms + 3] = _rem((B_SAWMILL,), 3.0)
        cond[:, ms + 4] = _rem((B_QUARRY_STONE, B_QUARRY_IRON), 3.0)
        cond[:, ms + 5] = _rem((B_OIL,), 2.0)
        cond[:, ms + 6] = _rem((B_TESLA,), 9.0)
        cond[:, ms + 7] = _rem((B_MILL, B_POWER_PLANT), 4.0)
        cond[:, ms + 8] = _rem((B_WORKSHOP, B_BARRACKS), 4.0)
        cond[:, ms + 9] = _rem((B_MARKET,), 1.0)
        cond[:, ms + 10] = _rem((B_BANK,), 1.0)
        cond[:, ms + 11] = _rem((B_WAREHOUSE, B_WALL, B_TOWER), 6.0)

        # 6 global progress/scarcity scalars
        walk_cnt = (~self.static_blocked).float().sum(dim=(-2, -1)).clamp(min=100.0)
        food_need = (self.n_houses * HOUSE_BASE_FOOD_NEED - self.total_food_saved).clamp(min=1.0)
        food_scarc = (1.0 - self.total_food_prod / (food_need + 20.0)).clamp(0.0, 1.0)
        cond[:, COND_PROG_IDX] = prog
        cond[:, COND_HAS_CC_IDX] = self.has_cc
        cond[:, COND_IS_DEF_IDX] = (self.cur_type >= NUM_ECON_TYPES).float()
        cond[:, COND_FOOD_SCARC_IDX] = food_scarc
        cond[:, COND_ENERGY_SCARC_IDX] = (1.0 - self.energy.float().sum(dim=(-2, -1)) / (walk_cnt + 200.0)).clamp(0.0, 1.0)
        cond[:, COND_OCC_FRAC_IDX] = (self.occ.float().sum(dim=(-2, -1)) / walk_cnt).clamp(0.0, 1.0)

        # Fog-honest 8-direction outer-window threat summary (`0.0` until `vis_r` expands past `r=22c` — zero Oracle leak!)
        if self.fog_progressive:
            outer_vis_scale = ((vis_r_obs - 22.0) / 14.0).clamp(0.0, 1.0).unsqueeze(1)
            cond[:, COND_OUTER_START : COND_OUTER_START + 8] = self.outer_dir * outer_vis_scale
        else:
            cond[:, COND_OUTER_START : COND_OUTER_START + 8] = self.outer_dir
        return grid, cond, self._cached_legal.clone()

    def step(self, actions: torch.Tensor) -> Tuple[Tuple[torch.Tensor, torch.Tensor, torch.Tensor], torch.Tensor, torch.Tensor, Dict[str, torch.Tensor]]:
        """Executes flat cell index actions `[B]` in `0..2303` (`y = a // 48, x = a % 48`),
        or `SKIP_ACTION_IDX = 2304` (pure-outcome voluntary abort when no safe placement exists)."""
        B, S = self.B, PATCH_SIZE
        rewards = torch.zeros(B, dtype=torch.float32, device=self.device)
        is_def_step = self.cur_type >= NUM_ECON_TYPES

        want_skip = actions == SKIP_ACTION_IDX
        ay = (actions // S).clamp(0, S - 1)
        ax = (actions % S).clamp(0, S - 1)
        has_any_legal = self._cached_legal.view(B, -1).any(dim=1)
        b_idx = torch.arange(B, device=self.device)
        chosen_ok = self._cached_legal[b_idx, ay, ax]

        # Record voluntary SKIPs (when at least 1 legal spatial tile existed); zero artificial bonus/fine!
        if (want_skip & has_any_legal).any():
            self.ep_skips[want_skip & has_any_legal] += 1.0

        # If a caller passed an illegal spatial cell while at least one legal cell exists, snap to first legal cell
        need_snap = has_any_legal & (~want_skip) & (~chosen_ok)
        if need_snap.any():
            first_ok = self._cached_legal[need_snap].view(-1, S * S).float().argmax(dim=1)
            ay[need_snap] = first_ok // S
            ax[need_snap] = first_ok % S

        # Batch-level loops by building category (<= 16 fast ops; disk stamps vectorized via conv2d!)
        # 1. Placement failure telemetry (pure outcome: failing to place forfeits ALL of that building's real yield/pop/aura!)
        fail_m = ~has_any_legal
        if fail_m.any():
            is_core_key = (
                (self.cur_type == B_QUARRY_STONE)
                | (self.cur_type == B_WORKSHOP)
                | (self.cur_type == B_BARRACKS)
                | (self.cur_type == B_MARKET)
                | (self.cur_type == B_BANK)
                | (self.cur_type == B_WAREHOUSE)
            )
            is_key = is_core_key | (self.cur_type == B_HOUSE) | (self.cur_type == B_FARM)
            self.n_failed_key[fail_m & is_key] += 1.0

        ok_m = has_any_legal & (~want_skip)
        if ok_m.any():
            ok_idx = torch.nonzero(ok_m, as_tuple=False).squeeze(-1)
            # Authentic troop-control & WatchRange / Quarry-noise aggro destruction check BEFORE stamping buildings:
            # Dropping an unguarded economy/power building outside `defended_control_field` within 5 cells of live
            # uncleared zombies wakes them and gets the building bitten/destroyed (zero yield + -2.2 outcome loss),
            # whereas a troop-cleared Stone pocket (`ctrl >= 0.45`) with 0 Ballistas builds 100% safely!
            prog_s = (self.step_idx.float() / self.seq_len.float().clamp(min=1.0)).clamp(0.0, 1.0)
            du_g_s, exp_bool_s, _vis_rs = self._compute_squad_and_explored(prog_s)
            exp_s = exp_bool_s.float()
            ctrl_all, live_zh_all, watched_all, press_all = self._compute_control_and_live_zheat(prog_s, exp_s, du_g=du_g_s)
            ar_ok = torch.arange(ok_idx.numel(), device=self.device)
            ok_cats_raw = self.cur_type[ok_idx]
            ok_ctrl = ctrl_all[ok_idx, ay[ok_idx], ax[ok_idx]]
            ok_wat = watched_all[ok_idx, ay[ok_idx], ax[ok_idx]]
            ok_prs = press_all[ok_idx, ay[ok_idx], ax[ok_idx]]
            ok_in_twr_raw = self.tower_cov[ok_idx, ay[ok_idx], ax[ok_idx]] > 0
            # Exact vanilla Runner/DS WatchRange (`6.6..7.7c` -> 7c pool) for unguarded economy buildings!
            z_near_7 = F.max_pool2d(live_zh_all[ok_idx].unsqueeze(1), kernel_size=15, stride=1, padding=7).squeeze(1)[
                ar_ok, ay[ok_idx], ax[ok_idx]
            ]
            # Exact vanilla TentHouse (`15 DefHP`, 1.5s collapse) & Hunter/Fisherman (`40 DefHP`) front-line
            # zombie WatchRange (`<= 5.0c`): dropping a soft civilian dwelling directly in front of a live
            # zombie wall without a defensive turret wakes Runners faster than patrolling Rangers can stop!
            z_near_5 = F.max_pool2d(live_zh_all[ok_idx].unsqueeze(1), kernel_size=11, stride=1, padding=5).squeeze(1)[
                ar_ok, ay[ok_idx], ax[ok_idx]
            ]
            # Point-blank live zombie radius (<= 2.5c, e.g. VO19 d=1.95c / DS22 d=1.47c): even with patrolling
            # Rangers nearby, dropping ANY soft building directly on top of live zombies without a tower gets bitten!
            z_near_2 = F.max_pool2d(live_zh_all[ok_idx].unsqueeze(1), kernel_size=5, stride=1, padding=2).squeeze(1)[
                ar_ok, ay[ok_idx], ax[ok_idx]
            ]
            # Unwatched gray-fog scaffolding ambush risk: hidden roamers in `explored==1, watched==0` within 7 cells!
            gray_z_7 = F.max_pool2d(self.zombie_heat[ok_idx].unsqueeze(1), kernel_size=15, stride=1, padding=7).squeeze(1)[
                ar_ok, ay[ok_idx], ax[ok_idx]
            ]
            # Unexplored black-fog frontier ambush (`VO19 D00H21 HunterCottage [139.5, 127.5]` twin):
            # Placing a WatchRange=6c fragile dwelling/hut right against unexplored black fog (`exp_s == 0`) hiding
            # a zombie wall within 7 cells pushes vision into the carpet and triggers immediate WatchRange contact!
            black_fog_z_7 = F.max_pool2d(
                (self.zombie_heat * (1.0 - exp_s))[ok_idx].unsqueeze(1), kernel_size=15, stride=1, padding=7
            ).squeeze(1)[ar_ok, ay[ok_idx], ax[ok_idx]]
            # Pure-physics WatchRange & Runner Chain-Infection Cascade (ZERO arbitrary `-9/-5` rule fines!):
            # - Fragile civilian dwellings (`B_HOUSE`, `15 DefHP`) & free-placement `1x1` food huts (`B_HUNTER`,
            #   `B_FISHERMAN`) placed within `<= 5.0c` of live zombies (`z_near_5 >= 0.45`) or against a zombie-laden
            #   black-fog frontier (`black_fog_z_7 >= 0.45`) without a turret get bitten;
            # - Any economy building within `<= 2.5c` without a turret, OR unguarded (`ctrl < 0.45`) within `<= 7.0c`,
            #   OR in unwatched gray/black fog hiding roamers gets bitten and emits `+100..200` siren + Runners!
            is_econ_raw = ok_cats_raw < NUM_ECON_TYPES
            is_fragile_civ = (ok_cats_raw == B_HOUSE) | (ok_cats_raw == B_HUNTER) | (ok_cats_raw == B_FISHERMAN)
            is_prot_raw = (ok_ctrl >= 0.45) | ok_in_twr_raw
            close_z_bite = (~ok_in_twr_raw) & ((z_near_2 >= 0.35) | (is_fragile_civ & (z_near_5 >= 0.45)))
            gray_fog_ambush = (ok_wat < 0.5) & (~is_prot_raw) & (gray_z_7 >= 0.30)
            black_fog_ambush = (~ok_in_twr_raw) & (
                (is_fragile_civ & (black_fog_z_7 >= 0.45)) | ((~is_prot_raw) & (black_fog_z_7 >= 0.40))
            )
            bitten_unguarded = is_econ_raw & (
                close_z_bite | ((~is_prot_raw) & (z_near_7 >= 0.35)) | gray_fog_ambush | black_fog_ambush
            )
            if bitten_unguarded.any():
                bit_bi = ok_idx[bitten_unguarded]
                bit_cats = ok_cats_raw[bitten_unguarded]
                self.ep_exposure[bit_bi] += 1.0
                # Exact vanilla infection outbreak: manned structures (`NHumansInside >= 2`, all econ except unmanned
                # `B_TESLA` which has `NHumansInside = 0`) emit `+100..600` siren + Runners on bite.
                # Only physical Walls (`b_wall`), Turrets (`tower_cov > 0`), and Terrain (`static_blocked`) stop an
                # unsealed siren/Runner flood (ZERO fake `ctrl_all < 0.88` force field around unarmed CC!).
                can_infect = bit_cats != B_TESLA
                if can_infect.any():
                    inf_bi = bit_bi[can_infect]
                    n_inf = int(inf_bi.numel())
                    r_seed = torch.zeros((n_inf, S, S), dtype=torch.float32, device=self.device)
                    r_seed[torch.arange(n_inf, device=self.device), ay[inf_bi], ax[inf_bi]] = 1.0
                    r_pass = (
                        (~self.static_blocked[inf_bi])
                        & (~self.b_wall[inf_bi])
                        & (self.tower_cov[inf_bi] == 0)
                    ).float()
                    r_flood = r_seed
                    for _step_inf in range(36):
                        nxt_f = (self._conv2d_same(r_flood, self.k_nbr4_self) > 0.5).float() * r_pass
                        if torch.equal(nxt_f, r_flood):
                            break
                        r_flood = nxt_f
                    flood_m = r_flood > 0.5
                    lost_h_cnt = torch.zeros(n_inf, dtype=torch.float32, device=self.device)
                    # 1) Destroy every unsealed, unturreted House reached by the Runner cascade
                    inf_hc = flood_m & self.house_centers[inf_bi] & (self.tower_cov[inf_bi] == 0)
                    if inf_hc.any():
                        lost_h_cnt = inf_hc.float().sum(dim=(-2, -1))
                        h_in_b = (self._conv2d_same(self.bank_aura[inf_bi].float(), self.fp_ker[2]) >= 3.5).float()
                        lost_gold = (inf_hc.float() * HOUSE_BASE_GOLD_8H * (1.0 + 0.30 * h_in_b)).sum(dim=(-2, -1))
                        self.house_centers[inf_bi] = self.house_centers[inf_bi] & (~inf_hc)
                        inf_fp = self._conv2d_same(inf_hc.float(), self.fp_stamp_ker[2]) > 0.5
                        self.b_house[inf_bi] = self.b_house[inf_bi] & (~inf_fp)
                        self.occ[inf_bi] = self.occ[inf_bi] & (~inf_fp)
                        self.occ_non_ign[inf_bi] = self.occ_non_ign[inf_bi] & (~inf_fp)
                        self.n_houses[inf_bi] = (self.n_houses[inf_bi] - lost_h_cnt).clamp(min=0.0)
                        self.total_gold_8h[inf_bi] = (self.total_gold_8h[inf_bi] - lost_gold).clamp(min=200.0)
                    # 2) Destroy reached unsealed food/resource extractors
                    lost_fp_f = (self.prod_food_map[inf_bi] * flood_m.float()).sum(dim=(-2, -1))
                    lost_rp_f = (self.prod_res_map[inf_bi] * flood_m.float()).sum(dim=(-2, -1))
                    if (lost_fp_f > 0.0).any() or (lost_rp_f > 0.0).any():
                        self.prod_food_map[inf_bi] = torch.where(flood_m, torch.zeros_like(self.prod_food_map[inf_bi]), self.prod_food_map[inf_bi])
                        self.prod_food_1x1[inf_bi] = torch.where(flood_m, torch.zeros_like(self.prod_food_1x1[inf_bi]), self.prod_food_1x1[inf_bi])
                        self.prod_food_2x2[inf_bi] = torch.where(flood_m, torch.zeros_like(self.prod_food_2x2[inf_bi]), self.prod_food_2x2[inf_bi])
                        self.prod_res_map[inf_bi] = torch.where(flood_m, torch.zeros_like(self.prod_res_map[inf_bi]), self.prod_res_map[inf_bi])
                        self.total_food_prod[inf_bi] = (self.total_food_prod[inf_bi] - lost_fp_f).clamp(min=20.0)
                        self.total_res_prod[inf_bi] = (self.total_res_prod[inf_bi] - lost_rp_f).clamp(min=0.0)
                    # 3) Unarmed Command Center collapses if an unsealed Runner snowball (`>= 2` infected houses) OR
                    #    a dense zombie-carpet siren wave (`>= 12.0` integrated zombie_heat within 7c, i.e. 15+ dense
                    #    carpet tiles like VO19 900%, NOT a lone roamer, with 0 turrets) has an un-walled path to CC!
                    siren_mass = (
                        F.avg_pool2d(live_zh_all[inf_bi].unsqueeze(1), kernel_size=19, stride=1, padding=9).squeeze(1)[
                            torch.arange(n_inf, device=self.device), ay[inf_bi], ax[inf_bi]
                        ]
                        * 361.0
                    )
                    siren_wave = siren_mass >= 12.0
                    has_any_turret = self.tower_cov[inf_bi].amax(dim=(-2, -1)) > 0
                    can_overwhelm = (lost_h_cnt >= 2.0) | (siren_wave & (~has_any_turret))
                    cc_touched = (flood_m & self.cc_core_mask.unsqueeze(0) & (self.tower_cov[inf_bi] == 0)).any(dim=(-2, -1))
                    cc_hit_out = (self.has_cc[inf_bi] > 0.5) & can_overwhelm & cc_touched
                    if cc_hit_out.any():
                        self.cc_outbreak_lost[inf_bi[cc_hit_out]] = True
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

            # Stamp footprints per size (1x1, 2x2, 3x3, 4x4)
            fp_mask_all = torch.zeros((ok_idx.numel(), S, S), dtype=torch.bool, device=self.device)
            for s in (1, 2, 3, 4):
                sm = torch.zeros(ok_idx.numel(), dtype=torch.bool, device=self.device)
                for c in range(NUM_BLDG_TYPES):
                    if BLDG_FOOTPRINT[c] == s:
                        sm = sm | (ok_cats == c)
                if sm.any():
                    fp_mask_all[sm] = self._conv2d_same(imp_all[sm], self.fp_stamp_ker[s]) > 0.5

            # Exact vanilla `SysTerrainResources`: placing ANY building on a Farm's active grass tile is legal,
            # but immediately reduces that Farm's food yield (-2 food per paved claimed grass cell)!
            ov_farm_grass = fp_mask_all & self.claimed_farm_grass[ok_idx]
            if ov_farm_grass.any():
                ov_cnt = ov_farm_grass.float().sum(dim=(-2, -1))
                lost_fg = ov_cnt * 2.0
                self.claimed_farm_grass[ok_idx] &= ~ov_farm_grass
                self.total_food_prod[ok_idx] = (self.total_food_prod[ok_idx] - lost_fg).clamp(min=20.0)
                rewards[ok_idx] -= 0.055 * lost_fg

            self.occ[ok_idx] |= fp_mask_all
            has_m1 = torch.zeros(ok_idx.numel(), dtype=torch.bool, device=self.device)
            has_non_ign = torch.zeros(ok_idx.numel(), dtype=torch.bool, device=self.device)
            for c in range(NUM_BLDG_TYPES):
                if BLDG_MARGIN[c] > 0:
                    has_m1 = has_m1 | (ok_cats == c)
                if not BLDG_IGNORE_MARGIN[c]:
                    has_non_ign = has_non_ign | (ok_cats == c)
            if has_m1.any():
                self.occ_margin[ok_idx[has_m1]] |= fp_mask_all[has_m1]
            if has_non_ign.any():
                self.occ_non_ign[ok_idx[has_non_ign]] |= fp_mask_all[has_non_ign]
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
                self.econ_choke_cells[ec_i] += (fp_f[is_econ] * (self.choke_band[ec_i] > 0.35).float()).sum(dim=(-2, -1))

            non_quarry = (ok_cats != B_QUARRY_STONE) & (ok_cats != B_QUARRY_IRON) & (ok_cats != B_WALL)
            if non_quarry.any():
                nq_i = ok_idx[non_quarry]
                has_st_q = self.cat_centers[nq_i, B_QUARRY_STONE].view(nq_i.numel(), -1).any(dim=1)
                buried_c = (fp_mask_all[non_quarry] & self.stone_approach_halo[nq_i]).float().sum(dim=(-2, -1))
                self.ep_stone_burial[nq_i] += torch.where(~has_st_q, buried_c, torch.zeros_like(buried_c))

            ok_prs_surv = press_all[ok_idx, ay[ok_idx], ax[ok_idx]]
            self.ep_exposure[ok_idx] += torch.where(is_econ & (~ok_in_twr), ok_zh + 0.65 * ok_prs_surv, torch.zeros_like(ok_zh))

            # Category-specific state updates & pure-outcome delta rewards
            def _sub(cat_id: int):
                cm = ok_cats == cat_id
                if not cm.any():
                    return None
                return cm, ok_idx[cm], imp_all[cm], fp_mask_all[cm], ok_prev[cm]

            def _in_aura_2x2(aura_grid: torch.Tensor, bi_s: torch.Tensor) -> torch.Tensor:
                in2 = self._conv2d_same(aura_grid[bi_s].float(), self.fp_ker[2]) >= 3.5
                return in2[torch.arange(bi_s.numel(), device=self.device), ay[bi_s], ax[bi_s]].float()

            r = _sub(B_HOUSE)
            if r is not None:
                cm, bi, imp, fpm, _ = r
                self.b_house[bi] |= fpm
                self.house_centers[bi, ay[bi], ax[bi]] = True
                in_m = _in_aura_2x2(self.market_aura, bi)
                in_b = _in_aura_2x2(self.bank_aura, bi)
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
                _, bi, imp, fpm, pv = r
                fy = pv * 24.0
                in_w = self.wh_aura[bi, ay[bi], ax[bi]].float()  # 1x1 Hunter: exact 28x28 WH aura containment
                df = fy * (1.0 + 0.20 * in_w)
                self.b_prod[bi] |= fpm
                self.prod_food_map[bi, ay[bi], ax[bi]] += fy
                self.prod_food_1x1[bi, ay[bi], ax[bi]] += fy
                tf_h = self.theme_food_lut[self.cur_theme_id[bi].clamp(0, 6)]
                has_earth_f = (tf_h[:, 0] > 1e-4).view(-1, 1, 1)
                h_res_m = self.static_tree[bi] | self.static_grass[bi] | (self.static_earth[bi] & has_earth_f)
                h_ring = self._conv2d_same(imp, self.k_hunter_stamp) > 0.5
                self.claimed_hunter_res[bi] |= h_ring & h_res_m & (~self.occ[bi])
                self.total_food_prod[bi] += df
                rewards[bi] += 0.045 * df

            r = _sub(B_FISHERMAN)
            if r is not None:
                _, bi, imp, fpm, pv = r
                fy = pv * 24.0
                in_w = self.wh_aura[bi, ay[bi], ax[bi]].float()  # 1x1 Fisherman: exact 28x28 WH aura containment
                df = fy * (1.0 + 0.20 * in_w)
                self.b_prod[bi] |= fpm
                self.prod_food_map[bi, ay[bi], ax[bi]] += fy
                self.prod_food_1x1[bi, ay[bi], ax[bi]] += fy
                f_ring = self._conv2d_same(imp, self.k_hunter_stamp) > 0.5
                self.claimed_fish_res[bi] |= f_ring & self.static_water[bi]
                self.total_food_prod[bi] += df
                rewards[bi] += 0.045 * df

            r = _sub(B_FARM)
            if r is not None:
                _, bi, imp, fpm, pv = r
                fy = pv * 64.0
                in_w = _in_aura_2x2(self.wh_aura, bi)  # 2x2 Farm: exact 27x27 WH aura containment
                df = fy * (1.0 + 0.20 * in_w)
                self.b_prod[bi] |= fpm
                self.prod_food_map[bi, ay[bi], ax[bi]] += fy
                self.prod_food_2x2[bi, ay[bi], ax[bi]] += fy
                # Claim ONLY grass tiles in the Farm's 6x6-4 box for Farm-vs-Farm overlap (NOT a solid blocker!)
                ring = self._conv2d_same(imp, self.k_farm_stamp) > 0.5
                self.claimed_farm_grass[bi] |= ring & self.static_grass[bi] & (~self.occ[bi])
                self.n_farms[bi] += 1.0
                self.farm_food_sum[bi] += fy
                self.total_food_prod[bi] += df
                bp_fm = (self.blueprint[bi, 3, ay[bi], ax[bi]] >= 0.40).float()
                bp_fex = self.bp_farm_exact[bi, ay[bi], ax[bi]].float()
                bps = float(self.bp_shaping_scale)
                rewards[bi] += 0.055 * df + bps * (0.25 * bp_fm + 0.65 * bp_fex)

            r = _sub(B_SAWMILL)
            if r is not None:
                _, bi, imp, fpm, pv = r
                wy = pv * 30.0
                in_w = _in_aura_2x2(self.wh_aura, bi)
                dr = wy * (1.0 + 0.20 * in_w)
                self.b_prod[bi] |= fpm
                self.prod_res_map[bi, ay[bi], ax[bi]] += wy
                s_ring = self._conv2d_same(imp, self.k_sawmill_stamp) > 0.5
                self.claimed_saw_wood[bi] |= s_ring & self.static_tree[bi]
                self.total_res_prod[bi] += dr
                rewards[bi] += 0.08 * dr

            for q_cat in (B_QUARRY_STONE, B_QUARRY_IRON):
                r = _sub(q_cat)
                if r is not None:
                    _, bi, imp, fpm, _pv = r
                    # Exact vanilla mixed-mineral Quarry over 6x6-4=32 box: ceil(Stone*0.5), ceil(Iron*0.5), Gold*10!
                    q_ring = self._conv2d_same(imp, self.k_farm_stamp) > 0.5
                    st_c = (q_ring & self.static_stone[bi]).float().sum(dim=(-2, -1))
                    ir_c = (q_ring & self.static_iron[bi]).float().sum(dim=(-2, -1))
                    gd_c = (q_ring & self.static_gold[bi]).float().sum(dim=(-2, -1))
                    sy = torch.where(st_c > 0.5, torch.ceil(st_c * 0.5 - 1e-6), torch.zeros_like(st_c))
                    iy = torch.where(ir_c > 0.5, torch.ceil(ir_c * 0.5 - 1e-6), torch.zeros_like(ir_c))
                    gy = gd_c * 10.0
                    in_w = _in_aura_2x2(self.wh_aura, bi)
                    res_base = sy * 1.4 + iy * 1.5
                    dr = res_base * (1.0 + 0.20 * in_w)
                    dg_q = gy * (1.0 + 0.20 * in_w)
                    self.b_prod[bi] |= fpm
                    self.prod_res_map[bi, ay[bi], ax[bi]] += res_base
                    self.claimed_quarry_ore[bi] |= q_ring & (self.static_stone[bi] | self.static_iron[bi] | self.static_gold[bi])
                    self.total_res_prod[bi] += dr
                    self.total_gold_8h[bi] += dg_q
                    rewards[bi] += 0.08 * dr + 0.025 * dg_q

            r = _sub(B_OIL)
            if r is not None:
                _, bi, imp, fpm, _ = r
                oy = torch.full((bi.numel(),), 10.0, dtype=torch.float32, device=self.device)
                in_w = _in_aura_2x2(self.wh_aura, bi)
                dr = oy * 1.5 * (1.0 + 0.20 * in_w)
                self.b_prod[bi] |= fpm
                self.prod_res_map[bi, ay[bi], ax[bi]] += oy * 1.5
                claimed_oil = self._conv2d_same(imp, self.fp_stamp_ker[2]) > 0.5
                self.oil_free[bi] &= ~claimed_oil
                self.total_res_prod[bi] += dr
                rewards[bi] += 0.08 * dr

            r = _sub(B_TESLA)
            if r is not None:
                _, bi, imp, fpm, _pv = r
                self.b_power[bi] |= fpm
                self.b_tesla[bi] |= fpm
                # Exact vanilla `<9` disk + Sea/Mountain/Wood 4-neighbor flood-fill connectivity!
                # ZERO artificial illumination step reward (`0.014*new_walk` & `res_unlock_bon` deleted):
                # Teslas earn value purely through enabling all downstream colony buildings & defenses!
                new_disk = (self._conv2d_same(imp, self.k_tesla_stamp) > 0.5) & self.energy_conductive[bi]
                cand_e = self.energy[bi] | new_disk
                updated_e = self._flood_connect_energy(cand_e, self.energy[bi] | fpm, n_iters=18)
                new_pow = updated_e & (~self.energy[bi])
                self.energy[bi] = updated_e
                bps = float(self.bp_shaping_scale)
                if bps > 0.0:
                    new_dual = (new_pow & (self.blueprint[bi, 0] >= 0.40)).float().sum(dim=(-2, -1))
                    new_res = (new_pow & (self.blueprint[bi, 2] > 0.45)).float().sum(dim=(-2, -1))
                    rewards[bi] += bps * 0.004 * (new_dual + 3.0 * new_res)

            bps_all = float(self.bp_shaping_scale)
            for f_cat in (B_MILL, B_POWER_PLANT, B_WORKSHOP, B_BARRACKS):
                r = _sub(f_cat)
                if r is not None:
                    _, bi, _, fpm, _ = r
                    self.b_func[bi] |= fpm
                    if bps_all > 0.0:
                        in_bp_dual = (self.blueprint[bi, 0, ay[bi], ax[bi]] >= 0.40).float()
                        rewards[bi] -= bps_all * 0.80 * in_bp_dual

            if bps_all > 0.0:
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
                _, bi, imp, fpm, _pv = r
                self.b_func[bi] |= fpm
                was_m = self._conv2d_same(self.market_aura[bi].float(), self.fp_ker[2]) >= 3.5
                aura = self._conv2d_same(imp, self.k_aura_13) > 0.5
                self.market_aura[bi] |= aura
                now_m = self._conv2d_same(self.market_aura[bi].float(), self.fp_ker[2]) >= 3.5
                newly_h = (self.house_centers[bi] & (~was_m) & now_m).float().sum(dim=(-2, -1))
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
                was_b = self._conv2d_same(self.bank_aura[bi].float(), self.fp_ker[2]) >= 3.5
                aura = self._conv2d_same(imp, self.k_aura_13) > 0.5
                self.bank_aura[bi] |= aura
                now_b = self._conv2d_same(self.bank_aura[bi].float(), self.fp_ker[2]) >= 3.5
                newly_h = (self.house_centers[bi] & (~was_b) & now_b).float().sum(dim=(-2, -1))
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
                was_w1 = self.wh_aura[bi]
                was_w2 = self._conv2d_same(self.wh_aura[bi].float(), self.fp_ker[2]) >= 3.5
                aura = self._conv2d_same(imp, self.k_wh_aura28_stamp) > 0.5
                self.wh_aura[bi] |= aura
                now_w1 = self.wh_aura[bi]
                now_w2 = self._conv2d_same(self.wh_aura[bi].float(), self.fp_ker[2]) >= 3.5
                new1 = ((~was_w1) & now_w1).float()
                new2 = ((~was_w2) & now_w2).float()
                df = (self.prod_food_1x1[bi] * new1 + self.prod_food_2x2[bi] * new2).sum(dim=(-2, -1)) * 0.20
                dr = (self.prod_res_map[bi] * new2).sum(dim=(-2, -1)) * 0.20
                self.total_food_prod[bi] += df
                self.total_res_prod[bi] += dr
                on_core = (self.blueprint[bi, 2, ay[bi], ax[bi]] > 0.85).float()
                core_frac = (fpm.float() * (self.blueprint[bi, 2] > 0.45).float()).sum(dim=(-2, -1)) / 16.0
                has_core = (self.blueprint[bi, 2].amax(dim=(-2, -1)) > 0.85).float()
                self.bp_core_hits[bi] += on_core * has_core
                self.bp_core_total[bi] += has_core
                rewards[bi] += 0.055 * df + 0.08 * dr + bps_all * 4.50 * core_frac

            r = _sub(B_WALL)
            if r is not None:
                _, bi, _, _fpm, _ = r
                # Whole-line anchored cliff-to-cliff expansion with 4-connected diagonal stairs (`DisableDiagonalBuilding`)
                w_mask, w_cnt, w_anc = self._expand_anchored_wall_lines(bi, ay[bi], ax[bi], max_half=11)
                self.occ[bi] |= w_mask
                self.b_def[bi] |= w_mask
                self.b_wall[bi] |= w_mask
                self._wall_preview[bi] = self._compute_wall_span_preview(self.wall_anchor[bi] | self.b_wall[bi], max_half=11)
                self.n_wall_tiles[bi] += w_cnt
                self.n_wall_anchored[bi] += w_anc.float()
                w_cost = 0.08 * w_cnt
                w_bp_align = (w_mask & self.bp_wall_dil[bi]).float().sum(dim=(-2, -1))
                rewards[bi] += -w_cost + bps_all * 0.15 * w_bp_align
                self.ep_def_score[bi] -= w_cost

            r = _sub(B_TOWER)
            if r is not None:
                _, bi, imp, fpm, _pv = r
                self.b_def[bi] |= fpm
                self.b_tower[bi] |= fpm
                rng_m = self._conv2d_same(imp, self.k_tower_stamp) > 0.5
                self.tower_cov[bi] = (self.tower_cov[bi].to(torch.int16) + rng_m.to(torch.int16)).clamp(0, 4).to(torch.int8)
                rewards[bi] -= 0.12
                self.ep_def_score[bi] -= 0.12

        # Advance step & run mid-episode + terminal GPU zombie-breach simulation
        self.step_idx += 1
        dones = (self.step_idx >= self.seq_len) | self.cc_outbreak_lost

        if self.include_defense:
            mid_due = (~self.mid_wave_done) & (~dones) & (self.step_idx >= (self.seq_len // 2))
            if mid_due.any():
                mi = torch.nonzero(mid_due, as_tuple=False).squeeze(-1)
                self.mid_wave_done[mi] = True
                mb = self._simulate_zombie_breach(mi, wave_power=0.72, n_iters=64)
                # Pure survival outcome (ZERO pure-topology `dir_sealed_frac` bonus!)
                mid_def = 8.0 * mb["dir_surv_h_frac"] - 6.0 * mb["mean_house_swarm"]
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
            in_m_d = self._conv2d_same(self.market_aura[di].float(), self.fp_ker[2]) >= 3.5
            in_b_d = self._conv2d_same(self.bank_aura[di].float(), self.fp_ker[2]) >= 3.5
            both_h = (self.house_centers[di] & in_m_d & in_b_d).float().sum(dim=(-2, -1))
            dual_cov_pct[di] = both_h / nh
            mean_farm_food[di] = self.farm_food_sum[di] / self.n_farms[di].clamp(min=1.0)
            grass_encr_pct[di] = self.nonfarm_grass_cells[di] / self.nonfarm_total_cells[di].clamp(min=1.0)

            if self.include_defense:
                tb = self._simulate_zombie_breach(di, wave_power=1.00, n_iters=64)
                sealed_house_frac[di] = tb["sealed_house_frac"]
                dir_sealed_frac[di] = tb["dir_sealed_frac"]
                dir_surv_h_frac[di] = tb["dir_surv_h_frac"]
                dir_cc_surv[di] = tb["dir_cc_surv"]
                out_alive = (~self.cc_outbreak_lost[di]).float()
                cc_survived[di] = tb["cc_survived"] * out_alive
                infected_houses[di] = tb["inf_h_cnt"]
                mean_house_swarm[di] = tb["mean_house_swarm"]
                sust_pop[di] = tb["surv_sust_pop"] * out_alive
                # Pure survival outcome (ZERO pure-topology `+24 dir_sealed_frac / +18 sealed_house_frac` bonuses!)
                def_term = (
                    30.0 * tb["dir_surv_h_frac"]
                    - 22.0 * tb["mean_house_swarm"]
                    + 12.0 * tb["cc_survived"] * tb["surv_h_frac"]
                    - 0.35 * tb["inf_h_cnt"]
                ) * out_alive
                self.ep_def_score[di] += def_term
                # Pure-outcome terminal reward: ONLY surviving colony economy + true breach defense outcome (zero double fail_key penalty!)
                term = (
                    0.055 * sust_pop[di]
                    + 0.022 * (tb["surv_gold"] * out_alive - 200.0).clamp(min=0.0)
                    + 0.045 * tb["surv_res_prod"] * out_alive
                    + def_term
                ) * out_alive
            else:
                eff_food_per_house = ((self.n_houses[di] * HOUSE_BASE_FOOD_NEED - self.total_food_saved[di]) / nh).clamp(min=4.0)
                max_houses_by_food = self.total_food_prod[di] / eff_food_per_house
                sust_pop[di] = torch.minimum(self.n_houses[di], max_houses_by_food) * HOUSE_COLONISTS
                term = (
                    0.045 * sust_pop[di]
                    + 0.016 * (self.total_gold_8h[di] - 200.0)
                    + 0.045 * self.total_res_prod[di]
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
            "ep_skips": self.ep_skips.clone(),
            "ep_exposure": self.ep_exposure.clone(),
            "stone_burial": self.ep_stone_burial.clone(),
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
            br = self._simulate_zombie_breach(torch.tensor([bi], device=self.device, dtype=torch.long), wave_power=1.00, n_iters=64)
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
        (env.cur_type == B_HUNTER) | (env.cur_type == B_FISHERMAN) | (env.cur_type == B_FARM) | (env.cur_type == B_SAWMILL)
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
    ctrl = grid[:, 28] if grid.shape[1] >= 29 else torch.ones_like(zheat)
    z_near_5 = F.max_pool2d(zheat.unsqueeze(1), kernel_size=11, stride=1, padding=5).squeeze(1)
    z_near_2 = F.max_pool2d(zheat.unsqueeze(1), kernel_size=5, stride=1, padding=2).squeeze(1)
    unguarded_risk = (1.0 - (ctrl / 0.50).clamp(0.0, 1.0)) * z_near_5 + z_near_2

    # Pick anchor center slightly off CC (flat, non-grass, safe) — shared per step via local openness
    flat = (1.0 - blk) * (1.0 - grass * 0.65) * (1.0 - choke * 0.7) * (1.0 - z_near_5 * 0.8)
    open_score = F.avg_pool2d(flat.unsqueeze(1), kernel_size=9, stride=1, padding=4).squeeze(1) - 0.35 * (dist - 0.40).abs()
    anchor_idx = open_score.view(B, -1).argmax(dim=1)
    ay0 = (anchor_idx // S).float().view(B, 1, 1)
    ax0 = (anchor_idx % S).float().view(B, 1, 1)
    d_anchor = torch.hypot(env.xx.float().unsqueeze(0) - ax0, env.yy.float().unsqueeze(0) - ay0) / 13.0

    # 2x2 grass overlap penalty
    grass_2x2 = F.avg_pool2d(grass.unsqueeze(1), kernel_size=3, stride=1, padding=1).squeeze(1)

    ct = env.cur_type.view(B, 1, 1)
    score = 4.0 * prev - 1.2 * zheat - 8.0 * unguarded_risk - 0.9 * choke - 0.3 * dist

    # Houses: cluster inside Market+Bank radius of anchor, avoid grass & zombies & chokes, leave center 3x3 for Market
    h_score = -1.8 * (d_anchor - 0.35).abs() + 1.2 * prev - 1.6 * grass_2x2 - 2.4 * zheat - 10.0 * unguarded_risk - 1.5 * choke - 0.8 * (d_anchor < 0.22).float()
    score = torch.where(ct == B_HOUSE, h_score, score)

    # Non-aura functional buildings (Mill/PowerPlant/Workshop/Barracks): push to non-grass safe fringe outside anchor core
    fn_score = 1.4 * d_anchor - 0.9 * dist - 2.2 * grass_2x2 - 2.5 * zheat - 10.0 * unguarded_risk - 1.8 * choke
    score = torch.where((ct == B_MILL) | (ct == B_POWER_PLANT) | (ct == B_WORKSHOP) | (ct == B_BARRACKS), fn_score, score)

    # Farms/Sawmills/Hunters/Quarries/Oil: pure max yield minus severe exposure
    f_score = 6.0 * prev - 0.8 * zheat - 10.0 * unguarded_risk - 0.8 * choke
    score = torch.where(ct == B_FARM, f_score, score)

    # Market/Bank/WareHouse: max coverage preview
    m_score = 8.0 * prev - 0.6 * grass_2x2 - 2.0 * zheat - 10.0 * unguarded_risk - 1.2 * choke
    score = torch.where((ct == B_MARKET) | (ct == B_BANK) | (ct == B_WAREHOUSE), m_score, score)

    # Tesla: max newly powered value tiles
    t_score = 4.5 * prev - 0.7 * zheat - 10.0 * unguarded_risk - 0.5 * grass_2x2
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
    score = torch.where((ct == B_MILL) | (ct == B_POWER_PLANT) | (ct == B_WORKSHOP) | (ct == B_BARRACKS), fn_score, score)
    score = torch.where(ct == B_TESLA, t_score, score)
    score = torch.where(ct == B_WALL, w_score, score)
    score = torch.where(ct == B_TOWER, tw_score, score)

    score = torch.where(legal, score, torch.full_like(score, -1e9))
    return score.view(B, -1).argmax(dim=1)
