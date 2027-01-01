"""Binary .tabmap.bin v1 schema, vanilla theme specifications, and offline procedural map generator.

Byte-exact counterpart to C# `GameBridge.ExportAiMapBinarySnapshot` in
`src/TABCoopMod/Core/GameBridge.04_MayorLobbyAndMapGen.cs`.
"""

from __future__ import annotations

from dataclasses import dataclass
import gzip
from pathlib import Path
import struct
from typing import Dict, List, Tuple
import numpy as np


MAGIC_TABM = b"TABM"
SCHEMA_VERSION = 1

# Exact ZX.ZXMapThemeType enum byte values
THEME_BR = 1  # Deep Forest (幽深森林)
THEME_TM = 2  # Dark Moorland (寂静荒原)
THEME_AL = 3  # Frozen Highlands (冰封冻原, +30% energy consumption)
THEME_DS = 4  # Desolate Wasteland (荒凉废土, high noise sensitivity & scarce wood/grass)
THEME_FA = 5  # Peaceful Lowlands (平静平原)
THEME_VO = 6  # Caustic Lands (腐蚀荒原, dense T3 Venom/Harpy & Mutants)

THEME_NAMES: Dict[int, str] = {
    THEME_BR: "BR",
    THEME_TM: "TM",
    THEME_AL: "AL",
    THEME_DS: "DS",
    THEME_FA: "FA",
    THEME_VO: "VO",
}
NAME_TO_THEME: Dict[str, int] = {v: k for k, v in THEME_NAMES.items()}


@dataclass(frozen=True)
class VanillaThemeSpec:
    theme_id: int
    code: str
    noise_sensitivity_mul: float
    energy_need_mul: float
    grass_density: float
    tree_density: float
    mountain_density: float
    roaming_infected_factor: float
    default_giants: int
    default_mutants: int
    unit_speed_mul: float = 1.00


# Exact live `ZXMapTheme.AllThemes` Mods (`vanilla_zxrules_full.json`):
# - AL: Building.EnergyNeeded * 1.3, Zombie.ActivityAwarenessFactor * 0.5, Unit.RunSpeed * 0.8
# - DS: Zombie.ActivityAwarenessFactor * 1.3, ZXEntity.WatchRange * 1.1
# - BR / TM / FA / VO: Mods = None (VO difficulty comes from ScoreFactor=1.75 & InfectionNestsFactor=1.5 + density!)
VANILLA_THEMES: Dict[int, VanillaThemeSpec] = {
    THEME_BR: VanillaThemeSpec(THEME_BR, "BR", 1.00, 1.00, 0.36, 0.24, 0.14, 0.30, 1, 0, 1.00),
    THEME_TM: VanillaThemeSpec(THEME_TM, "TM", 1.00, 1.00, 0.26, 0.18, 0.18, 0.35, 2, 1, 1.00),
    THEME_AL: VanillaThemeSpec(THEME_AL, "AL", 0.50, 1.30, 0.18, 0.17, 0.21, 0.36, 2, 1, 0.80),
    THEME_DS: VanillaThemeSpec(THEME_DS, "DS", 1.30, 1.00, 0.11, 0.10, 0.16, 0.42, 3, 3, 1.00),
    THEME_FA: VanillaThemeSpec(THEME_FA, "FA", 1.00, 1.00, 0.42, 0.20, 0.11, 0.34, 2, 1, 1.00),
    THEME_VO: VanillaThemeSpec(THEME_VO, "VO", 1.00, 1.00, 0.16, 0.14, 0.20, 0.48, 3, 4, 1.00),
}

# Stratified 3:7 theme sampling weights (30% temperate, 70% extreme stress themes)
STRATIFIED_THEME_WEIGHTS: Tuple[Tuple[int, float], ...] = (
    (THEME_DS, 0.30),
    (THEME_VO, 0.25),
    (THEME_AL, 0.15),
    (THEME_BR, 0.12),
    (THEME_FA, 0.10),
    (THEME_TM, 0.08),
)

# Exact ZX.ZXMapLayerTerrainType values (None=-1 mapped to 255 in uint8)
TERRAIN_EARTH = 0
TERRAIN_WATER = 1
TERRAIN_GRASS = 2
TERRAIN_SKY = 3
TERRAIN_ABYSS = 4
TERRAIN_FORTRESS = 5
TERRAIN_ACCESSIBLE = 6
TERRAIN_NONE = 255

# Exact ZX.ZXMapLayerObjectType values
OBJ_NONE = 0
OBJ_MOUNTAIN = 1
OBJ_TREE = 2
OBJ_GOLD = 3
OBJ_STONE = 4
OBJ_IRON = 5

# Zombie tiers in .tabmap.bin
ZOMBIE_WEAK = 0
ZOMBIE_MED = 1
ZOMBIE_STRONG = 2
ZOMBIE_CHUBBY = 3
ZOMBIE_VENOM = 4
ZOMBIE_HARPY = 5
NUM_ZOMBIE_TIERS = 6

# BTK weights aligned with v1.0.14.29 ZXRules.dat & docs/16_ZOMBIE_PROMOTION_BTK_AND_DENSITY_OPTIMIZATION.md
# [Weak(35HP), Med/Worker(45HP/5%Arm), Dressed(80HP/10%Arm), Chubby(500HP/15%Arm), Venom(120HP/10%Arm+4.0Spit), Harpy(120HP/10%Arm+5.0Spd)]
ZOMBIE_BTK_WEIGHTS = np.array([1.0, 1.6, 1.8, 6.0, 3.0, 3.0], dtype=np.float32)
BOSS_KIND_MUTANT = 1
BOSS_KIND_GIANT = 2
MUTANT_BTK_WEIGHT = 65.0   # 4,000 HP @ 10% Armor (~45 Sniper shots) + 6.0 speed, 60 DPS AOE cleave & Activity=200 roar
GIANT_BTK_WEIGHT = 150.0   # 10,000 HP @ 30% Armor (~143 Sniper shots) + 4.0 speed & 200 DPS wide-cleave (rad=3.5)


@dataclass
class TabMapSnapshot:
    grid_n: int
    survival_ncells: int
    theme_id: int
    player_count: int
    game_mode: int       # 0 = Archon, 1 = MultiFaction
    spawn_mode: int      # 0 = Separated, 1 = Clustered
    balance_preset: int  # 0 = Vanilla, 1 = Balanced, 2 = BalancedPlus
    seed: int
    factor_pop: float
    factor_duration: float
    survival_days_to_win: int
    terrain: np.ndarray       # [grid_n, grid_n] uint8 (row=y, col=x)
    objects: np.ndarray       # [grid_n, grid_n] uint8 (row=y, col=x)
    playable: np.ndarray      # [grid_n, grid_n] uint8 (0 or 1)
    command_centers: np.ndarray  # [N_cc, 3] int32 -> (x, y, slot)
    oil_sources: np.ndarray      # [N_oil, 2] int32 -> (x, y)
    doom_buildings: np.ndarray   # [N_doom, 4] int32 -> (x, y, tier, max_units)
    bosses: np.ndarray           # [N_boss, 3] int32 -> (x, y, kind: 1=Mutant, 2=Giant)
    zombies: np.ndarray          # [N_z, 3] int32 -> (x, y, tier 0..5)

    @property
    def walkable_mask(self) -> np.ndarray:
        walk_terrain = (
            (self.terrain == TERRAIN_EARTH)
            | (self.terrain == TERRAIN_GRASS)
            | (self.terrain == TERRAIN_FORTRESS)
            | (self.terrain == TERRAIN_ACCESSIBLE)
        )
        walk_obj = (self.objects != OBJ_MOUNTAIN) & (self.objects != OBJ_TREE)
        return (self.playable > 0) & walk_terrain & walk_obj


_HEADER_FMT = "<4sHHHBBBBBBiffH"
_HEADER_SIZE = struct.calcsize(_HEADER_FMT)


def write_tabmap_bin(path: str | Path, snap: TabMapSnapshot) -> None:
    out_path = Path(path)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    gn = int(snap.grid_n)
    assert snap.terrain.shape == (gn, gn)
    assert snap.objects.shape == (gn, gn)
    assert snap.playable.shape == (gn, gn)

    with gzip.open(out_path, "wb", compresslevel=4) as gz:
        gz.write(
            struct.pack(
                _HEADER_FMT,
                MAGIC_TABM,
                SCHEMA_VERSION,
                gn,
                int(snap.survival_ncells),
                int(snap.theme_id),
                int(snap.player_count),
                int(snap.game_mode),
                int(snap.spawn_mode),
                int(snap.balance_preset),
                0,
                int(snap.seed),
                float(snap.factor_pop),
                float(snap.factor_duration),
                int(snap.survival_days_to_win),
            )
        )
        gz.write(np.ascontiguousarray(snap.terrain, dtype=np.uint8).tobytes())
        gz.write(np.ascontiguousarray(snap.objects, dtype=np.uint8).tobytes())
        gz.write(np.ascontiguousarray(snap.playable, dtype=np.uint8).tobytes())

        ccs = np.asarray(snap.command_centers, dtype=np.int32).reshape(-1, 3)
        gz.write(struct.pack("<H", len(ccs)))
        for x, y, slot in ccs:
            gz.write(struct.pack("<HHB", int(x), int(y), int(slot)))

        oils = np.asarray(snap.oil_sources, dtype=np.int32).reshape(-1, 2)
        gz.write(struct.pack("<H", len(oils)))
        for x, y in oils:
            gz.write(struct.pack("<HH", int(x), int(y)))

        dooms = np.asarray(snap.doom_buildings, dtype=np.int32).reshape(-1, 4)
        gz.write(struct.pack("<H", len(dooms)))
        for x, y, tier, max_u in dooms:
            gz.write(struct.pack("<HHBH", int(x), int(y), int(tier), int(max_u)))

        bosses = np.asarray(snap.bosses, dtype=np.int32).reshape(-1, 3)
        gz.write(struct.pack("<H", len(bosses)))
        for x, y, kind in bosses:
            gz.write(struct.pack("<HHB", int(x), int(y), int(kind)))

        zombies = np.asarray(snap.zombies, dtype=np.int32).reshape(-1, 3)
        gz.write(struct.pack("<I", len(zombies)))
        if len(zombies) > 0:
            z_rec = np.empty(
                len(zombies),
                dtype=np.dtype([("x", "<u2"), ("y", "<u2"), ("tier", "u1")]),
            )
            z_rec["x"] = zombies[:, 0]
            z_rec["y"] = zombies[:, 1]
            z_rec["tier"] = zombies[:, 2]
            gz.write(z_rec.tobytes())


def read_tabmap_bin(path: str | Path) -> TabMapSnapshot:
    with gzip.open(path, "rb") as gz:
        raw = gz.read()

    offset = 0
    (
        magic,
        ver,
        gn,
        surv_n,
        theme_id,
        player_count,
        game_mode,
        spawn_mode,
        balance_preset,
        _res0,
        seed,
        factor_pop,
        factor_dur,
        days_to_win,
    ) = struct.unpack_from(_HEADER_FMT, raw, offset)
    if magic != MAGIC_TABM:
        raise ValueError(f"Invalid magic {magic!r} in {path}")
    if ver != SCHEMA_VERSION:
        raise ValueError(f"Unsupported .tabmap.bin version {ver}")
    offset += _HEADER_SIZE

    ncells = gn * gn
    terrain = np.frombuffer(raw, dtype=np.uint8, count=ncells, offset=offset).reshape(gn, gn).copy()
    offset += ncells
    objects = np.frombuffer(raw, dtype=np.uint8, count=ncells, offset=offset).reshape(gn, gn).copy()
    offset += ncells
    playable = np.frombuffer(raw, dtype=np.uint8, count=ncells, offset=offset).reshape(gn, gn).copy()
    offset += ncells

    (n_cc,) = struct.unpack_from("<H", raw, offset)
    offset += 2
    ccs = np.zeros((n_cc, 3), dtype=np.int32)
    for i in range(n_cc):
        ccs[i] = struct.unpack_from("<HHB", raw, offset)
        offset += 5

    (n_oil,) = struct.unpack_from("<H", raw, offset)
    offset += 2
    oils = np.zeros((n_oil, 2), dtype=np.int32)
    for i in range(n_oil):
        oils[i] = struct.unpack_from("<HH", raw, offset)
        offset += 4

    (n_doom,) = struct.unpack_from("<H", raw, offset)
    offset += 2
    dooms = np.zeros((n_doom, 4), dtype=np.int32)
    for i in range(n_doom):
        dooms[i] = struct.unpack_from("<HHBH", raw, offset)
        offset += 7

    (n_boss,) = struct.unpack_from("<H", raw, offset)
    offset += 2
    bosses = np.zeros((n_boss, 3), dtype=np.int32)
    for i in range(n_boss):
        bosses[i] = struct.unpack_from("<HHB", raw, offset)
        offset += 5

    (n_z,) = struct.unpack_from("<I", raw, offset)
    offset += 4
    if n_z > 0:
        z_dtype = np.dtype([("x", "<u2"), ("y", "<u2"), ("tier", "u1")])
        z_arr = np.frombuffer(raw, dtype=z_dtype, count=n_z, offset=offset)
        zombies = np.stack([z_arr["x"], z_arr["y"], z_arr["tier"]], axis=1).astype(np.int32)
    else:
        zombies = np.zeros((0, 3), dtype=np.int32)

    return TabMapSnapshot(
        grid_n=gn,
        survival_ncells=surv_n,
        theme_id=theme_id,
        player_count=player_count,
        game_mode=game_mode,
        spawn_mode=spawn_mode,
        balance_preset=balance_preset,
        seed=seed,
        factor_pop=factor_pop,
        factor_duration=factor_dur,
        survival_days_to_win=days_to_win,
        terrain=terrain,
        objects=objects,
        playable=playable,
        command_centers=ccs,
        oil_sources=oils,
        doom_buildings=dooms,
        bosses=bosses,
        zombies=zombies,
    )


def _smooth_noise(rng: np.random.Generator, n: int, scale: int) -> np.ndarray:
    """Fast multi-octave value noise on [n, n] using bilinear upsampling."""
    acc = np.zeros((n, n), dtype=np.float32)
    weight_sum = 0.0
    for octave, w in ((scale, 0.60), (max(4, scale // 2), 0.28), (max(2, scale // 4), 0.12)):
        gh = max(3, n // octave + 2)
        coarse = rng.random((gh, gh), dtype=np.float32)
        ys = np.linspace(0, gh - 1.001, n, dtype=np.float32)
        xs = np.linspace(0, gh - 1.001, n, dtype=np.float32)
        yi = ys.astype(np.int32)
        xi = xs.astype(np.int32)
        yf = (ys - yi)[:, None]
        xf = (xs - xi)[None, :]
        c00 = coarse[yi[:, None], xi[None, :]]
        c01 = coarse[yi[:, None], xi[None, :] + 1]
        c10 = coarse[yi[:, None] + 1, xi[None, :]]
        c11 = coarse[yi[:, None] + 1, xi[None, :] + 1]
        up = (1 - yf) * ((1 - xf) * c00 + xf * c01) + yf * ((1 - xf) * c10 + xf * c11)
        acc += w * up
        weight_sum += w
    return acc / weight_sum


def generate_procedural_vanilla_map(
    seed: int,
    theme_id: int = THEME_DS,
    player_count: int = 2,
    multi_faction: bool = True,
    spawn_mode: int = 0,
    balance_preset: int = 1,
    factor_pop: float = 1.5,
    factor_duration: float = 0.8,
    grid_n: int = 256,
) -> TabMapSnapshot:
    """Generates a vanilla-calibrated rotated-diamond co-op map for offline dev & testing."""
    rng = np.random.default_rng(seed)
    spec = VANILLA_THEMES.get(theme_id, VANILLA_THEMES[THEME_BR])

    if multi_faction:
        surv_n = 360 if player_count == 2 else (416 if player_count >= 3 else 256)
    else:
        surv_n = 280 if player_count == 2 else (304 if player_count >= 3 else 256)
    gn = int(grid_n)
    half = gn * 0.5

    yy, xx = np.mgrid[0:gn, 0:gn]
    # Isometric rotated-45-degree playable diamond matching TAB's PlayableArea
    diamond_radius = gn * 0.64
    playable = ((np.abs(xx - half) + np.abs(yy - half)) <= diamond_radius).astype(np.uint8)

    terrain = np.full((gn, gn), TERRAIN_EARTH, dtype=np.uint8)
    objects = np.full((gn, gn), OBJ_NONE, dtype=np.uint8)
    terrain[playable == 0] = TERRAIN_ABYSS

    n_grass = _smooth_noise(rng, gn, max(12, gn // 12))
    n_elev = _smooth_noise(rng, gn, max(14, gn // 10))
    n_tree = _smooth_noise(rng, gn, max(10, gn // 16))
    n_water = _smooth_noise(rng, gn, max(18, gn // 8))

    play_bool = playable > 0
    terrain[play_bool & (n_grass < spec.grass_density)] = TERRAIN_GRASS
    terrain[play_bool & (n_water > 0.86)] = TERRAIN_WATER

    # Ridge-like mountains creating natural chokepoints and valleys
    ridge = np.abs(n_elev - 0.52) < (spec.mountain_density * 0.28)
    objects[play_bool & (terrain != TERRAIN_WATER) & ridge] = OBJ_MOUNTAIN

    can_tree = play_bool & (terrain != TERRAIN_WATER) & (objects == OBJ_NONE)
    objects[can_tree & (n_tree < spec.tree_density)] = OBJ_TREE

    # Mineral clusters
    for obj_code, count_clusters in ((OBJ_STONE, 14), (OBJ_IRON, 11), (OBJ_GOLD, 7)):
        for _ in range(count_clusters * max(1, player_count)):
            cx = int(rng.integers(int(gn * 0.14), int(gn * 0.86)))
            cy = int(rng.integers(int(gn * 0.14), int(gn * 0.86)))
            if not playable[cy, cx]:
                continue
            for dx in range(-2, 3):
                for dy in range(-2, 3):
                    nx, ny = cx + dx, cy + dy
                    if 0 <= nx < gn and 0 <= ny < gn and playable[ny, nx] and abs(dx) + abs(dy) <= 3:
                        if terrain[ny, nx] != TERRAIN_WATER and objects[ny, nx] == OBJ_NONE:
                            objects[ny, nx] = obj_code

    # Place 1..3 Command Centers (Multi-Faction separated/clustered or Archon single CC)
    n_cc = player_count if multi_faction else 1
    ccs: List[Tuple[int, int, int]] = []
    base_rad = (gn * 0.21) if (spawn_mode == 0 and n_cc > 1) else (gn * 0.08 if n_cc > 1 else 0.0)
    base_ang0 = float(rng.uniform(0.0, 2.0 * np.pi))
    for i in range(n_cc):
        ang = base_ang0 + (2.0 * np.pi * i / max(1, n_cc))
        cx = int(np.clip(round(half + base_rad * np.cos(ang)), 20, gn - 21))
        cy = int(np.clip(round(half + base_rad * np.sin(ang)), 20, gn - 21))
        ccs.append((cx, cy, i + 1))
        # Clear 9x9 spawn pad + ensure initial nearby wood & stone
        y0, y1 = max(2, cy - 5), min(gn - 2, cy + 6)
        x0, x1 = max(2, cx - 5), min(gn - 2, cx + 6)
        terrain[y0:y1, x0:x1] = TERRAIN_EARTH
        objects[y0:y1, x0:x1] = OBJ_NONE
        terrain[max(2, cy - 3):min(gn - 2, cy + 4), max(2, cx + 4):min(gn - 2, cx + 8)] = TERRAIN_GRASS
        objects[max(2, cy + 5):min(gn - 2, cy + 8), max(2, cx - 3):min(gn - 2, cx + 2)] = OBJ_TREE
        objects[max(2, cy - 7):min(gn - 2, cy - 5), max(2, cx - 2):min(gn - 2, cx + 1)] = OBJ_STONE

    # Carve guaranteed walkable corridors between all CCs and 6 radial expansion rays
    for i, (cx, cy, _) in enumerate(ccs):
        tx, ty = ccs[(i + 1) % len(ccs)][0], ccs[(i + 1) % len(ccs)][1]
        steps = max(abs(tx - cx), abs(ty - cy), 1)
        for s in range(steps + 1):
            px = int(round(cx + (tx - cx) * (s / steps)))
            py = int(round(cy + (ty - cy) * (s / steps)))
            terrain[max(1, py - 1):min(gn - 1, py + 2), max(1, px - 1):min(gn - 1, px + 2)] = TERRAIN_EARTH
            mask_mtn = objects[max(1, py - 1):min(gn - 1, py + 2), max(1, px - 1):min(gn - 1, px + 2)] == OBJ_MOUNTAIN
            objects[max(1, py - 1):min(gn - 1, py + 2), max(1, px - 1):min(gn - 1, px + 2)][mask_mtn] = OBJ_NONE

    # Distance to nearest CC
    min_cc_dist = np.full((gn, gn), 1e6, dtype=np.float32)
    for cx, cy, _ in ccs:
        d = np.sqrt((xx - cx) ** 2 + (yy - cy) ** 2, dtype=np.float32)
        min_cc_dist = np.minimum(min_cc_dist, d)

    walkable = (playable > 0) & ((terrain == TERRAIN_EARTH) | (terrain == TERRAIN_GRASS)) & (objects == OBJ_NONE)

    # Oil sources
    oil_candidates = np.argwhere(walkable & (min_cc_dist >= 16.0))
    n_oils = min(len(oil_candidates), 4 * max(1, player_count))
    oils = []
    if n_oils > 0:
        pick = rng.choice(len(oil_candidates), size=n_oils, replace=False)
        for idx in pick:
            oy, ox = int(oil_candidates[idx, 0]), int(oil_candidates[idx, 1])
            oils.append((ox, oy))

    # Doom Villages (outside >= 32 cells safety radius)
    doom_candidates = np.argwhere(walkable & (min_cc_dist >= 32.0))
    n_dooms = min(len(doom_candidates), int(round((3 + (1 if factor_pop >= 1.3 else 0)) * (1.0 + 0.4 * (player_count - 1)))))
    dooms = []
    if n_dooms > 0:
        pick = rng.choice(len(doom_candidates), size=n_dooms, replace=False)
        for k, idx in enumerate(pick):
            dy_c, dx_c = int(doom_candidates[idx, 0]), int(doom_candidates[idx, 1])
            dtier = 3 if k == 0 else (2 if k % 2 == 1 else 1)
            dmax = 500 if dtier == 3 else (150 if dtier == 2 else 40)
            dooms.append((dx_c, dy_c, dtier, dmax))

    # Bosses (exact decompiled MapGenerator: Mutant >= 64 scaled cells, Giant >= 70 scaled cells;
    # pop scaling buckets: <0.85 -> 0.5x, <1.15 -> 1.0x, <1.45 -> 2.0x, >=1.45 -> 3.0x)
    scale_dist = gn / 256.0
    pop_boss_scale = 0.5 if factor_pop < 0.85 else (1.0 if factor_pop < 1.15 else (2.0 if factor_pop < 1.45 else 3.0))
    n_mut = int(round(spec.default_mutants * pop_boss_scale * (1.0 + 0.35 * (player_count - 1))))
    n_gia = int(round(spec.default_giants * pop_boss_scale * (1.0 + 0.35 * (player_count - 1))))
    bosses = []
    mut_cands = np.argwhere(walkable & (min_cc_dist >= 64.0 * scale_dist))
    if len(mut_cands) > 0 and n_mut > 0:
        pick_m = rng.choice(len(mut_cands), size=min(len(mut_cands), n_mut), replace=False)
        for idx in pick_m:
            by, bx = int(mut_cands[idx, 0]), int(mut_cands[idx, 1])
            bosses.append((bx, by, BOSS_KIND_MUTANT))
    gia_cands = np.argwhere(walkable & (min_cc_dist >= 70.0 * scale_dist))
    if len(gia_cands) > 0 and n_gia > 0:
        pick_g = rng.choice(len(gia_cands), size=min(len(gia_cands), n_gia), replace=False)
        for idx in pick_g:
            by, bx = int(gia_cands[idx, 0]), int(gia_cands[idx, 1])
            bosses.append((bx, by, BOSS_KIND_GIANT))

    # 3-Ring Roaming Zombies
    z_cells = np.argwhere(walkable & (min_cc_dist >= 18.0 * scale_dist))
    target_z = int(min(len(z_cells), round(len(z_cells) * spec.roaming_infected_factor * 0.22 * factor_pop)))
    zombies = []
    if target_z > 0:
        pick = rng.choice(len(z_cells), size=target_z, replace=False)
        for idx in pick:
            zy, zx = int(z_cells[idx, 0]), int(z_cells[idx, 1])
            d_norm = float(min_cc_dist[zy, zx]) / max(1.0, scale_dist)
            r = float(rng.random())
            if d_norm < 34.0:
                zt = ZOMBIE_WEAK if r < 0.82 else ZOMBIE_MED
            elif d_norm < 54.0:
                zt = ZOMBIE_WEAK if r < 0.30 else (ZOMBIE_MED if r < 0.65 else ZOMBIE_STRONG)
            else:
                if r < 0.22:
                    zt = ZOMBIE_STRONG
                elif r < 0.48:
                    zt = ZOMBIE_CHUBBY
                elif r < 0.74:
                    zt = ZOMBIE_VENOM
                else:
                    zt = ZOMBIE_HARPY
            zombies.append((zx, zy, zt))

    days_to_win = max(50, int(round(100.0 * factor_duration)))
    return TabMapSnapshot(
        grid_n=gn,
        survival_ncells=surv_n,
        theme_id=theme_id,
        player_count=player_count,
        game_mode=1 if multi_faction else 0,
        spawn_mode=spawn_mode,
        balance_preset=balance_preset,
        seed=seed,
        factor_pop=factor_pop,
        factor_duration=factor_duration,
        survival_days_to_win=days_to_win,
        terrain=terrain,
        objects=objects,
        playable=playable,
        command_centers=np.asarray(ccs, dtype=np.int32).reshape(-1, 3),
        oil_sources=np.asarray(oils, dtype=np.int32).reshape(-1, 2),
        doom_buildings=np.asarray(dooms, dtype=np.int32).reshape(-1, 4),
        bosses=np.asarray(bosses, dtype=np.int32).reshape(-1, 3),
        zombies=np.asarray(zombies, dtype=np.int32).reshape(-1, 3),
    )
