"""CLI tool to generate a stratified procedural corpus (or convert exported real `.tabmap.bin` maps)
into a compressed `.npz` Region-Chokepoint graph dataset, and optionally run a local training pass.
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path
import sys
import time
import numpy as np

# Allow running directly via `python scripts/prepare_offline_corpus.py`
ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from tab_ai_prep.map_schema import (
    STRATIFIED_THEME_WEIGHTS,
    generate_procedural_vanilla_map,
    write_tabmap_bin,
)
from tab_ai_prep.topology_preprocess import preprocess_raw_maps_dir
from tab_ai_prep.train_pipeline import TrainConfig, run_training_pipeline


def generate_stratified_synthetic_maps(out_raw_dir: Path, count: int, base_seed: int = 20261215) -> int:
    """Generates `count` vanilla-calibrated `.tabmap.bin` files using the 3:7 extreme-theme schedule."""
    out_raw_dir.mkdir(parents=True, exist_ok=True)
    rng = np.random.default_rng(base_seed)
    theme_ids = [t for t, _ in STRATIFIED_THEME_WEIGHTS]
    probs = [w for _, w in STRATIFIED_THEME_WEIGHTS]

    for i in range(count):
        theme_id = int(rng.choice(theme_ids, p=probs))
        player_count = 2 if (i % 3 != 2) else 3
        multi_faction = (i % 6 != 5)
        spawn_mode = 0 if (i % 2 == 0) else 1
        balance_preset = 1 if (i % 4 != 3) else 2
        factor_pop = float(rng.choice([1.0, 1.3, 1.5], p=[0.25, 0.30, 0.45]))
        factor_dur = float(rng.choice([1.2, 1.0, 0.8], p=[0.20, 0.40, 0.40]))
        seed = base_seed + i * 7919

        snap = generate_procedural_vanilla_map(
            seed=seed,
            theme_id=theme_id,
            player_count=player_count,
            multi_faction=multi_faction,
            spawn_mode=spawn_mode,
            balance_preset=balance_preset,
            factor_pop=factor_pop,
            factor_duration=factor_dur,
            grid_n=256,
        )
        fname = f"proc_{i:05d}_t{theme_id}_p{player_count}_s{seed}.tabmap.bin"
        write_tabmap_bin(out_raw_dir / fname, snap)
    return count


def main() -> None:
    parser = argparse.ArgumentParser(description="TAB Vanilla Co-op AI Training Prep CLI")
    parser.add_argument("--raw-dir", type=str, default=str(ROOT / "data" / "raw_maps"))
    parser.add_argument("--npz-out", type=str, default=str(ROOT / "data" / "vanilla_coop_graphs.npz"))
    parser.add_argument("--gen-procedural", type=int, default=0, help="Generate N procedural .tabmap.bin maps if > 0")
    parser.add_argument("--smoke-train", action="store_true", help="Run local BC + Masked PPO smoke pipeline")
    parser.add_argument("--run-dir", type=str, default=str(ROOT / "runs" / "smoke_vanilla"))
    args = parser.parse_args()

    raw_dir = Path(args.raw_dir)
    t0 = time.perf_counter()
    if args.gen_procedural > 0:
        n_gen = generate_stratified_synthetic_maps(raw_dir, args.gen_procedural)
        print(f"[Prep] Generated {n_gen} stratified .tabmap.bin maps in {raw_dir} ({time.perf_counter()-t0:.2f}s)")

    t1 = time.perf_counter()
    n_packed = preprocess_raw_maps_dir(raw_dir, args.npz_out)
    npz_kb = Path(args.npz_out).stat().st_size / 1024.0
    print(f"[Prep] Packed {n_packed} Region-Chokepoint graphs -> {args.npz_out} ({npz_kb:.1f} KB, {time.perf_counter()-t1:.2f}s)")

    if args.smoke_train:
        cfg = TrainConfig(
            npz_corpus_path=args.npz_out,
            out_dir=args.run_dir,
            env_batch_size=128,
            synth_rollout_steps=40,
            bc_epochs=3,
            ppo_updates=6,
            ppo_horizon=24,
        )
        summary = run_training_pipeline(cfg)
        print("[Train Summary]\n" + json.dumps(summary, indent=2, ensure_ascii=False))


if __name__ == "__main__":
    main()
