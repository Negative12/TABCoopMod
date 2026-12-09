# Swarm Performance Profiling & Single-Thread/M6 Optimization Record (2026-12-09)

Branch: `perf/optimization`  
Head commits covered: `1672d1a` .. `bad1fe5`

---

## 1. Benchmark & Determinism Verification Setup

- **Performance Benchmark (`scripts/run_swarm_opt_ab_bench.ps1`)**:
  - Save: `E:\Documents\My Games\They Are Billions\Saves\Survival_Backup.zxsav` (Day 30 18:00, `simTick = 86102`, initial live zombies `13,818`).
  - Workload: `-SimTicks 360 -TriggerFinalSwarm -Configs @("all")` (12s logic time, live zombies grow to `~20,350+`, M6 parked `fKin` grows to `~11,100`).
  - Detailed breakdown flag: `TABCOOP_PERF_DETAIL=1` enables inner per-entity/per-phase `Stopwatch` sampling (`p2=(...)`, `lg=(...)`, `zU=(...)`, `z1=(...)`, `z2m=(...)`, `zsu=(...)`, `notZTop=(...)`). Default is OFF (`0` per-entity timer overhead).
- **Determinism Audit (`scripts/run_hetero_replay_audit.ps1`)**:
  - Save: `Survival_Backup.zxsav`, `900 ticks` (30s logic time), `TABCOOP_FAR_KIN_MIN_BODIES=0`.
  - Probes: `Baseline_W4_AVX` (4 workers) vs `H3_Worker1` (1 worker).
  - Pass criteria: `Identical=True`, `Errors=0`, `PASS: 900 ticks identical`, `common=14202, moved(>0.01)=0`.
- **Dual-Instance Soak Note (`scripts/run_hetero_soak.ps1`)**:
  - Running Host + Client on the same machine (`-HoldTicks 2400 -TriggerFinalSwarm`, up to `25,576` zombies) inflates per-tick times ~2.5x due to CPU contention plus `ClientMinFrameMs=55` and `ClientJankSpike=140:3000`, and intentionally injects `ClientPhysUlp=2` + `ChaosTransport` (`latency=90;jitter=35;loss=0.02`). Do not compare single-instance `AB-Bench` ms directly against dual-instance soak ms.

---

## 2. Threading Model & Meaning of `wait`

- In `LockstepClock.cs`, **Logic (`UpdateGameLogic`) and Physics (`UpdatePhysics`) run sequentially on the background simulation task** (`UpdateGameLogic` -> `ContinueWith(..., ExecuteSynchronously)` -> `UpdatePhysics` every ~2.5 ticks), while **Render/Present runs in parallel on the main thread**.
- `logic=...ms` measures `UpdateGameLogic` itself (excludes `phys` and `wait`).
- `wait=...ms` (`_diagAsyncWaitMs` in `WaitForGameLogic_Prefix/Postfix`) measures how long the **main render thread** blocks waiting for the background simulation (`Logic + Chained Physics`) to finish before starting the next frame. When `wait` approaches `0`, simulation is fully hidden behind rendering.

---

## 3. Completed Optimizations (All Verified by 900-Tick Determinism Audit)

| Commit | Change | Key Impact (`AB-Bench` FinalSwarm) |
|---|---|---|
| `34cf1f0` | **M6 (`AdvanceKinematicCrowdPostPhysicsStep`)**: replaced `O(N log N)` full `_kinematicOrdered.Sort` on every park with incremental `_kinematicNewAdds` sort + `O(N)` two-pointer merge; stored `ParkedKinematicBody` directly to eliminate `11k` `Dictionary` lookups in Phase A; sparse Phase B queues (`_kinWorkerCrossQueues` / `_kinWorkerRemoveQueues`) skipping `KinStepDone` (~76%). | `m6` (`t=86402`): `5.18 ms -> 2.71 ms` (`-47.7%`); `physFor2` avg: `8.03 ms -> 6.10 ms`. |
| `3552ebf` | **Zone 2M `CMovable` post-gate bypass**: for `Zone 2M` wake-up ticks inside M6 far-kinematic zone (`>40` cells, `IsEntityInFarKinematicZone`), keep pre-gate waypoint pop/angle interpolation and skip post-gate `CMovable.OnUpdate` (`CheckMovableFrameGate`). | `z2m.mov` (`t=86462`): `6.95 ms -> 1.65 ms` (`-76.3%`); `logic` avg: `35.10 -> 30.24 ms`. |
| `7bdd8b3` | **LOD shell entity-type cache**: `_entityTypeCacheByRawIdx[rawIdx]` packs `kind` + `isStdZombieUpdate` (cleared on `RemoveEntityFromList` & `Invalidate`), eliminating ~40k `entity.GetType()` + `Dictionary<RuntimeTypeHandle, ...>` lookups/tick. | `flat` (`t=86402`): `1.13 -> 0.86 ms`; `cpuMSPT` avg: `37.96 -> 37.24 ms`. |
| `d7ca26c` | **Zone 2M `ZXBehaviour` bypass + `IsKinematicBodyParked` array**: skip `ZXBehaviour` (`_activeSequentialSkipStep`) for `Zone 2M` inside `>40` cells (auto-resumes `<=40` cells); replace `_kinematicByEntity.ContainsKey` in `physFor2.par`/`physFor1` with `_parkedEntityIdByRawIdx[rawIdx] == ent.ID`. | `z2m.beh` (`t=86402`): `2.31 -> 0.68 ms` (`-70.6%`); `Zone 2M` total: `5.16 -> 3.43 ms`. |
| `7d471b3` | **Gate per-entity timers behind `TABCOOP_PERF_DETAIL=1`**: remove ~40k/tick `Stopwatch.GetTimestamp()` overhead from normal runs. | Net `cpuMSPT`: `32.83 ms`, `logic`: `25.64 ms`, `TPS`: `23.1`. |
| `2d040f7` | **M3 `skipLodStep` minimap cadence (`%3 -> %15`)**: `ilspycmd` confirmed `ZXEntity.OnUpdate()` only draws minimap pixels; relaxing `skipLodStep` zombies from `%3` to `%15` (0.5s, aligned with `CLife`) keeps `CLife` & `Zombie.OnUpdate` exact while routing ~80% of `zSU` into `flat`. | `optFlatPerT` (`t=86462`): `11,366 -> 14,967/t` (`+3,601/t`); `TPS`: `23.05 -> 23.71`. |
| `24eab61` | **Zone 1 (`13..35` cells) wake-up cadence `6 -> 12` ticks** (0.18s -> 0.36s): `Zone 0` (`<=12-15` cells, Special `<=20-23` cells) and `M3`/physics remain every tick. *Note for real-play testing: verify whether 0.36s feel is imperceptible when kiting at 15-30 cells; can dial back to 8 or 10 ticks if needed.* | `TPS`: `23.7 -> 24.2`, `cpuMSPT`: `33.43 -> 29.95 ms`, `logic`: `25.96 -> 23.00 ms`, `phys`: `17.38 ms`. |
| `3fe617c` | **AB-Bench `achievedFps` metric**: computes `1000 / frameMs` from `[Perf] frame=...ms` and reports `FPS=` alongside `TPS=`. | Observability (`FPS=13.8..14.0`). |
| `2b5c1bf` | **Phase-A parallel LOD pre-classification (`RunDeterministicEntityLoop`)**: `Parallel.For` across `ParallelWorkers` computes `LodPreSlot` (`PreAct_Skip/ParkedDormant/InvokeRaw/Flat/Dormant/InvokeSkipStep/InvokeSkipMovBeh/InvokeFull`) for all initial `_activeEntities` slots; Phase B dispatches sequentially. | `logic`: `24.22 -> 22.68 ms`; `cpuMSPT`: `31.67 -> 29.96 ms`. |
| `bad1fe5` | **Lock-free Phase-A M6 eligibility check**: `_stagedDesiredIdByRawIdx[rawIdx]` + `NeedsKinematicEligibilityUpdate` filters out unchanged zombies in Phase A, eliminating ~19k/tick `lock (_kinematicStagingLock)` + `_stagedKinematicDesired` dictionary lookups in Phase B. | `TPS`: `24.3`, `FPS`: `14.0`, `cpuMSPT`: `29.83 ms`, `phys`: `17.65 ms` (`f2=5.46 ms`). |

---

## 4. Key Findings & Ruled-Out Hypotheses (Do Not Re-Analyze)

1. **`phys` bottlenecks**:
   - `cpSpaceStep` (`~9.57 ms/step`, `53-55%` of `phys`): native C Chipmunk solver. High risk / low ROI to push further.
   - `physFor2.x` (Phase 2B sequential cross-cell `ent.Position`) is only `~0.7-0.85 ms` — **not** a major bottleneck.
   - `physFor2` was dominated by M6 `Sort` (`O(N log N)`) + Phase A dict lookup + Phase B full scan (fixed in `34cf1f0`).
   - Remaining `physFor2`: `par` (`~2.5-2.8 ms`), `m6` (`~2.5-2.7 ms`), `nat` (`~0.8 ms`), `x` (`~0.7-0.8 ms`).
2. **`zSU` (`3.70 ms` before `2d040f7`)**:
   - On `Survival_Backup`, `%2 == 0` (`CInvisibleWhenNotWatched`) was **not** blocking `flat`; **100% of `zSU` was `%3 == 0`**.
   - `ilspycmd` on `ZX.Entities.ZXEntity.OnUpdate()` confirmed `%3` (`IsIAFrameModule(6)`) is **100% minimap pixel drawing** (fixed for `skipLodStep` in `2d040f7`). Remaining `%15` (`CLife` + `Zombie.OnUpdate`) is only `~0.82 ms`.
3. **`notZ` (`4.44 ms` for `467` entities at `t=86462`)**:
   - **Not** player units/towers (`Sniper` + `SoldierRegular` + `CottageHouse` + `DoomBuilding` total `~1.5-1.7 ms`).
   - **61% (`2.70-4.04 ms`)** came from just **2 bare `DXEntity` wave spawners** (`id=100414` = `2.491 ms`, `id=100418` = `1.550 ms`, `CUnitGenerator.#=zzHXxhbjNa0Zf`) instantiating FinalSwarm zombies + initial paths. Normal non-spawning ticks cost `~0.001 ms`.
4. **Logic parallelization feasibility**:
   - Naive per-zombie or per-chunk parallel `DXEntity.Update()` is **not viable** even with per-entity RNG streams (`PushRngScope` already exists), because native `Update()` mutates shared `DXWorldGrid` cell lists, `AddDamage` / death / `DXGame._Entities`, and global caches.
   - For extreme 50k-100k swarms, only **Two-Phase parallelism** (Phase A parallel read-only classification/steering/target-scan -> Phase B sequential commit) is viable.

5. **Replacing `DXPhysicsNative.dll` (Chipmunk) is not viable**:
   - Chipmunk is statically linked inside `DXPhysicsNative.dll` (240 KB custom wrapper exporting `Space_Step`, `Space_ReadBodyMotions`, etc.), with `cpVersionString` stripped; `NativePhysicsDirectAccessor` relies on its 64-bit single-precision `cpBody` (`0xB8`) and `cpSpace` (`0x1B8`) layout. Replacing it requires reverse-engineering/rewriting the entire wrapper and risks breaking lockstep determinism (and `cpHastySpace` introduces scheduling nondeterminism) for minimal gain.
6. **`FPS < TPS` under heavy load**:
   - When render `frameMs` exceeds `30 ms` (`~71-79 ms`, `12.6-14.0 FPS` on integrated GPU / heavy draw), `LockstepClock` requests `want=2` logic ticks per render frame (Tick #1 async, Tick #2 catchup in `FinishFrame`) to keep 1x game speed, resulting in `TPS ≈ 1.7-2.0 × FPS`.

---

## 5. Multi-Scale FinalSwarm Benchmark Comparison (`bad1fe5`, `360 ticks`, `all`)

| Metric | `Survival_Backup` (20.4k Z) | `bench_900_fa` (26.6k Z, 1P `FA` `pop=2.5`) | `bench_900_coop3p` (39.2k Z, 3P `coop3p_plus` `FA`) |
|---|---:|---:|---:|
| **Live Zombies / Active Ent** | `20,354 / 21,482` | `26,571 / 28,275` (`+7,672` staggered) | `39,176 / 41,860` (`+21,635` staggered) |
| **TPS / FPS** | `24.3 / 14.0` | `24.9 / 13.7` | `18.2 / 12.6` (`frame=79.2ms`) |
| **cpuMSPT** | `29.83 ms` | `30.53 ms` | `45.12 ms` (`t=360`: `48.76 ms`) |
| **logic** | `22.78 ms` | `21.30 ms` | `29.50 ms` (`t=360`: `32.6 ms`, `wait=10.8 ms`) |
| **phys (per step)** | `17.65 ms` | `22.86 ms` | `38.70 ms` (`t=360`: `40.4 ms`, `pIter=4`) |
| └ `cpSpaceStep` | `9.96 ms` | `12.82 ms` | `24.66 ms` (`t=360`: `26.13 ms`, 64% of phys) |
| └ `physFor2` | `5.46 ms` | `7.17 ms` | `10.36 ms` |
| └ `physFor1` | `1.81 ms` | `2.38 ms` | `3.04 ms` (`skip=22,121/p`) |
| **Native `quantDyn`** | `~9,381` | `~15,306` | `29,590` (includes `12,646` `zDorm` dormant zombies) |
| **errors** | `0` | `0` | `0` |

### Next-Step Scaling Observations (40k+ Zombies)
- `logic` scales well (`21.3 -> 29.5 ms` across `26.6k -> 39.2k` zombies) thanks to Phase-A parallel pre-classification, lock-free M6 checks, and M3 `flat` (`17,068/t`).
- At `~40k` zombies, **`cpSpaceStep` (`24.66 ms/step`) overtakes `logic` as the #1 bottleneck** because `29,590` dynamic bodies remain in Chipmunk's spatial hash — notably including `12,646` `zDorm` dormant zombies (`vel=0`) whose collision masks are still active in `cpSpace`. Removing dormant bodies' collision masks (or parking dormant bodies similarly to M6) and parallelizing `M3 FlatZombieStep` in Phase A are the clearest next levers if 40k+ maps need further speedup.

---

## 7. Dormant Zombie `CollisionMask` Stripping (Implemented)

- **Mechanism** (`ZombieSimulationLodManager`, toggleable via `TABCOOP_DORMANT_NO_COLLISION=0`):
  - When a zombie is parked into `_dormantBuckets` (`ParkIntoDormantBucket`), it stages a strip op (`StageDormantBodyMaskOp(entity, strip: true)`).
  - When woken (`WakeTileBucketInternal`, `WakeDormantEntity`, `FlushAllDormantBucketsToActive`) or removed (`RemoveFromDormantBucket`), it stages a restore op (`strip: false`).
  - On the **Physics thread** before `cpSpaceStep` (in `TryRunParallelStartUpdatePhysics`, `TryRunFilteredStartUpdatePhysics`, and `DeterministicTaskPatch.ForRange.Prefix` fallback), `ApplyPendingDormantBodyMaskOps()` drains the queue: sets `body.CollisionMask = 0u` while keeping `CategoryMask` intact (so `Space_BBQuery` / `Space_RayCast` remain identical), skipping bodies already M6-parked (`SwarmAlgorithmicOptManager.IsKinematicBodyParked`), and restoring `OrigCollisionMask` on wake.
- **Benchmark (`all` config, `360 ticks`, `-TriggerFinalSwarm`)**:
  - `bench_900_coop3p.zxsav` (39k zombies): `phys` `38.70 ms -> 35.60 ms` (`-3.10 ms`; `cpSpaceStep` `24.66 -> 22.21 ms`, `physFor2` `10.36 -> 9.17 ms`), `TPS 18.2 -> 18.5`, `kills=+8`, `errs=0`. (Note: in `all` config, M6 `fKin=9599` already stripped the outer-ring bodies, so the gain comes from the remaining mid-ring dormant bodies; when M6 is disabled, all dormant bodies benefit.)
  - `Survival_Backup.zxsav`: `TPS=24.2`, `FPS=13.5`, `cpuMSPT=29.44 ms`, `logic=22.26 ms`, `phys=17.96 ms` (`step=9.86 ms`, `f1=1.87 ms`, `f2=5.77 ms`), `kills=+59`, `errs=0`.
- **Determinism Audit (`scripts/run_hetero_replay_audit.ps1`, `Survival_Backup.zxsav`, `900 ticks`, `TABCOOP_FAR_KIN_MIN_BODIES=0`, `H3_Worker1`)**:
  - `Identical=True`, `Errors=0`, `HashResult=[compare] PASS: 900 ticks identical`, `PosResult=[pos] common=14202, moved(>0.01)=0`.
