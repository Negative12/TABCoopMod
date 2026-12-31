using System;
using System.Collections.Generic;
using TABCoopMod.Determinism;
using Xunit;

namespace TABCoopMod.Tests
{
    public sealed class Zone0FourColorTests
    {
        [Fact]
        public void ComputeSuperTileId_SameColorDistinctTiles_AreAlwaysAtLeast24CellsApart()
        {
            const int S = Zone0FourColorParallelExecutor.SuperTileSize;
            const int PerRow = Zone0FourColorParallelExecutor.TilesPerRow;

            // Verify every pair of adjacent/same-color cells separated by < 24 cells cannot lie in
            // two distinct tiles of the same color.
            for (int ty = 0; ty < PerRow; ty++)
            {
                for (int tx = 0; tx < PerRow; tx++)
                {
                    int x0 = Math.Min(511, tx * S);
                    int y0 = Math.Min(511, ty * S);
                    int tid0 = Zone0FourColorParallelExecutor.ComputeSuperTileId(x0, y0, out int c0);
                    Assert.Equal(ty * PerRow + tx, tid0);
                    Assert.InRange(c0, 0, 3);

                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0) continue;
                            int ntx = tx + dx, nty = ty + dy;
                            if (ntx < 0 || ntx >= PerRow || nty < 0 || nty >= PerRow) continue;
                            int nx = Math.Min(511, ntx * S);
                            int ny = Math.Min(511, nty * S);
                            int tidN = Zone0FourColorParallelExecutor.ComputeSuperTileId(nx, ny, out int cN);
                            Assert.NotEqual(tid0, tidN);
                            // Every 8-neighboring Super-Tile MUST have a strictly different color!
                            Assert.NotEqual(c0, cN);
                        }
                    }
                }
            }
        }

        [Fact]
        public void ExecuteFourColorWaves_IsBitExactAcrossWorkers_1_2_4_6_8_UnderSkewedThreeBaseLoad()
        {
            const int UnitCount = 3600;
            var cellX = new int[UnitCount];
            var cellY = new int[UnitCount];

            ulong rng = 0xCAFE123456789ABCUL;
            for (int i = 0; i < UnitCount; i++)
            {
                rng += 0x9E3779B97F4A7C15UL;
                ulong z = (rng ^ (rng >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                z ^= z >> 31;

                // Cluster around 3 bases so LPT work-stealing is heavily exercised
                int b = i % 3;
                int bx = b == 0 ? 120 : (b == 1 ? 256 : 390);
                int by = b == 0 ? 130 : (b == 1 ? 250 : 380);
                cellX[i] = Math.Max(0, Math.Min(511, bx + (int)(z % 75UL) - 37));
                cellY[i] = Math.Max(0, Math.Min(511, by + (int)((z >> 10) % 75UL) - 37));
            }

            ulong RunWithWorkers(int workers)
            {
                Zone0FourColorParallelExecutor.Reset();
                Zone0FourColorParallelExecutor.BeginTickBatch();
                for (int i = 0; i < UnitCount; i++)
                    Zone0FourColorParallelExecutor.EnqueueSlot(i, cellX[i], cellY[i]);

                var perUnitState = new ulong[UnitCount];
                ulong commitOrderHash = 14695981039346656037UL;
                int swarmMergedCount = 0;

                Zone0FourColorParallelExecutor.ExecuteFourColorWaves(
                    workers,
                    UnitCount,
                    perfActive: true,
                    simTick: 100,
                    slotIdx =>
                    {
                        Assert.True(Zone0FourColorParallelExecutor.IsInZone0Worker);
                        Assert.True(LockstepClock.IsParallelLogicSubWorker);
                        int tid = Zone0FourColorParallelExecutor.ActiveTileId;
                        Assert.InRange(tid, 0, Zone0FourColorParallelExecutor.TotalTiles - 1);

                        // Deterministic per-slot computation + OrderKey-buffered swarm tile emission
                        ulong h = 14695981039346656037UL;
                        h = (h ^ (ulong)slotIdx) * 1099511628211UL;
                        h = (h ^ (ulong)tid) * 1099511628211UL;
                        perUnitState[slotIdx] = h;

                        if ((slotIdx & 3) == 0)
                            Zone0FourColorParallelExecutor.RecordSwarmPresenceTile((slotIdx << 4) ^ tid);
                    },
                    mergedTileVal =>
                    {
                        // Commit callback runs strictly on main thread in canonical (Color, TileId, SlotIdx) order!
                        Assert.False(Zone0FourColorParallelExecutor.IsInZone0Worker);
                        commitOrderHash ^= (ulong)(uint)mergedTileVal;
                        commitOrderHash *= 1099511628211UL;
                        swarmMergedCount++;
                    });

                Assert.Equal(UnitCount / 4, swarmMergedCount);
                Assert.Equal(UnitCount, Zone0FourColorParallelExecutor.DiagZone0Count);
                Assert.False(Zone0FourColorParallelExecutor.IsInZone0Worker);
                Assert.False(LockstepClock.IsParallelLogicSubWorker);

                ulong finalHash = commitOrderHash;
                for (int i = 0; i < UnitCount; i++)
                {
                    finalHash ^= perUnitState[i];
                    finalHash *= 1099511628211UL;
                }
                Zone0FourColorParallelExecutor.Reset();
                return finalHash;
            }

            ulong h1 = RunWithWorkers(1);
            Assert.Equal(h1, RunWithWorkers(2));
            Assert.Equal(h1, RunWithWorkers(4));
            Assert.Equal(h1, RunWithWorkers(6));
            Assert.Equal(h1, RunWithWorkers(8));
        }

        [Fact]
        public void ExecuteFourColorWaves_SkewedColorTileCounts_BitExactAcrossWorkers_1_2_4_6_8()
        {
            // Exercises consecutive color waves with varying tile counts (Color0=2, Color1=10, Color2=1, Color3=8)
            // so SimWorkerPool alternates activeWorkers across colors within a single tick.
            var coords = new List<(int x, int y)>();
            // Color 0: (tx=0,ty=0), (tx=2,ty=0) -> 2 tiles
            for (int k = 0; k < 40; k++) { coords.Add((2 + (k % 20), 2)); coords.Add((50 + (k % 20), 2)); }
            // Color 1: 10 tiles across odd tx, even ty
            for (int t = 0; t < 10; t++)
            {
                int tx = 1 + (t % 5) * 2;
                int ty = (t / 5) * 2;
                for (int k = 0; k < 25; k++)
                    coords.Add((tx * 24 + (k % 20), ty * 24 + 3));
            }
            // Color 2: 1 tile (tx=0,ty=1)
            for (int k = 0; k < 30; k++) coords.Add((4 + (k % 18), 26));
            // Color 3: 8 tiles across odd tx, odd ty
            for (int t = 0; t < 8; t++)
            {
                int tx = 1 + (t % 4) * 2;
                int ty = 1 + (t / 4) * 2;
                for (int k = 0; k < 20; k++)
                    coords.Add((tx * 24 + (k % 18), ty * 24 + 5));
            }

            ulong Run(int workers)
            {
                Zone0FourColorParallelExecutor.Reset();
                Zone0FourColorParallelExecutor.BeginTickBatch();
                for (int i = 0; i < coords.Count; i++)
                    Zone0FourColorParallelExecutor.EnqueueSlot(i, coords[i].x, coords[i].y);

                var mergedSeq = new List<int>(coords.Count);
                Zone0FourColorParallelExecutor.ExecuteFourColorWaves(
                    workers,
                    coords.Count,
                    perfActive: false,
                    simTick: 250,
                    slotIdx => Zone0FourColorParallelExecutor.RecordSwarmPresenceTile(slotIdx),
                    val => mergedSeq.Add(val));

                Assert.Equal(coords.Count, mergedSeq.Count);
                ulong h = 14695981039346656037UL;
                for (int i = 0; i < mergedSeq.Count; i++)
                {
                    h ^= (ulong)(uint)mergedSeq[i];
                    h *= 1099511628211UL;
                }
                Zone0FourColorParallelExecutor.Reset();
                return h;
            }

            ulong h1 = Run(1);
            Assert.Equal(h1, Run(2));
            Assert.Equal(h1, Run(4));
            Assert.Equal(h1, Run(6));
            Assert.Equal(h1, Run(8));
        }

        [Fact]
        public void Zone0DeferredCommandPatches_And_ShockSlowAtkGuard_And_SessionStartDigest()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();
            Assert.NotNull(Zone0DeferredCommandExecutePatch.TargetMethod());
            Assert.NotNull(Zone0DeferredCommandPerformEffectPatch.TargetMethod());
            Assert.NotNull(Zone0DeferredAddExpectedDamagePatch.TargetMethod());

            // P0-2 guard: ShockSlowAtkConsume.Postfix MUST declare bool __runOriginal so deferred Zone-0 calls never double-fire
            var postfix = typeof(Patches.Patch_ZXCommand_PerformEffect_ShockSlowAtkConsume).GetMethod("Postfix");
            Assert.NotNull(postfix);
            var parms = postfix.GetParameters();
            Assert.Contains(parms, p => p.Name == "__runOriginal" && p.ParameterType == typeof(bool));

            // P0-5 & P2-1 guard: SessionStart config digest changes when ExpZone0FourColor (bit 4) or M4Precomp (bit 5) toggles
            ulong dBase = Sync.CoopSessionManager.ComputeSessionStartConfigDigest(
                100, 42, 1000L, 0xFF, 1024, 0, Sync.CoopBalancePreset.Vanilla, Sync.CoopGameMode.Archon,
                default(Sync.MultiFactionSpawnMode), default(Sync.MultiFactionDefeatRule), false,
                swarmOptFlags: 0x0F, waveCapDiv10: 1800, farKinMinDiv10: 800, occupiedSlotMask: 0x03);
            ulong dZone0 = Sync.CoopSessionManager.ComputeSessionStartConfigDigest(
                100, 42, 1000L, 0xFF, 1024, 0, Sync.CoopBalancePreset.Vanilla, Sync.CoopGameMode.Archon,
                default(Sync.MultiFactionSpawnMode), default(Sync.MultiFactionDefeatRule), false,
                swarmOptFlags: 0x1F, waveCapDiv10: 1800, farKinMinDiv10: 800, occupiedSlotMask: 0x03);
            ulong dM4Pre = Sync.CoopSessionManager.ComputeSessionStartConfigDigest(
                100, 42, 1000L, 0xFF, 1024, 0, Sync.CoopBalancePreset.Vanilla, Sync.CoopGameMode.Archon,
                default(Sync.MultiFactionSpawnMode), default(Sync.MultiFactionDefeatRule), false,
                swarmOptFlags: 0x2F, waveCapDiv10: 1800, farKinMinDiv10: 800, occupiedSlotMask: 0x03);
            Assert.NotEqual(dBase, dZone0);
            Assert.NotEqual(dBase, dM4Pre);
            Assert.NotEqual(dZone0, dM4Pre);
        }

        [Fact]
        public void ExecuteFourColorWaves_DeferredFallbackSlots_RunSeriallyInCanonicalOrderAcrossWorkers()
        {
            const int N = 400;
            var xs = new int[N];
            var ys = new int[N];
            for (int i = 0; i < N; i++)
            {
                xs[i] = (i * 17) % 192;
                ys[i] = (i * 29) % 192;
            }

            List<int> Run(int workers)
            {
                Zone0FourColorParallelExecutor.Reset();
                Zone0FourColorParallelExecutor.BeginTickBatch();
                for (int i = 0; i < N; i++)
                    Zone0FourColorParallelExecutor.EnqueueSlot(i, xs[i], ys[i]);

                var fallbackOrder = new List<int>();
                Zone0FourColorParallelExecutor.ExecuteFourColorWaves(
                    workers,
                    N,
                    perfActive: false,
                    simTick: 500,
                    slotIdx =>
                    {
                        Assert.True(Zone0FourColorParallelExecutor.IsInZone0Worker);
                        if ((slotIdx % 5) == 0)
                            Zone0FourColorParallelExecutor.RecordDeferredFallbackSlot(slotIdx);
                    },
                    null,
                    fbSlot =>
                    {
                        // Deferred fallback MUST execute strictly on serial commit thread, never inside worker!
                        Assert.False(Zone0FourColorParallelExecutor.IsInZone0Worker);
                        Assert.False(LockstepClock.IsParallelLogicSubWorker);
                        fallbackOrder.Add(fbSlot);
                    });
                Zone0FourColorParallelExecutor.Reset();
                return fallbackOrder;
            }

            var seq = Run(1);
            Assert.Equal(N / 5, seq.Count);
            Assert.Equal(seq, Run(2));
            Assert.Equal(seq, Run(4));
            Assert.Equal(seq, Run(8));
        }

        [Fact]
        public void LockstepClock_IsPhysicsThreadActive_RejectsUnrelatedBackgroundThreads()
        {
            bool prevCtx = LockstepClock.InPhysicsContext;
            int prevPt = LockstepClock.PhysicsThreadId;
            try
            {
                LockstepClock.CaptureMainThread();
                LockstepClock.PhysicsThreadId = 999998; // Distinct from both MainThreadId and background thread
                LockstepClock.InPhysicsContext = true;

                bool bgSawActive = true;
                var t = new System.Threading.Thread(() => { bgSawActive = LockstepClock.IsPhysicsThreadActive(); });
                t.Start();
                t.Join();
                Assert.False(bgSawActive);

                // Matching PhysicsThreadId returns true.
                LockstepClock.PhysicsThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;
                Assert.True(LockstepClock.IsPhysicsThreadActive());
            }
            finally
            {
                LockstepClock.InPhysicsContext = prevCtx;
                LockstepClock.PhysicsThreadId = prevPt;
            }
        }

        [Fact]
        public void DeterministicSavePayload_V9_RoundTripsChaseGridFireFadeAndPhysAngle()
        {
            var src = new DeterministicSavePayload
            {
                IAIteration = 1234,
                IAIterationInt = 1234,
                HasChaseGrid = true,
                ChaseGridDim = 4,
                ChaseGridCol = 3,
                ChaseGridMasks = new uint[]
                {
                    0u, 1024u, 0u, 2097152u,
                    2098176u, 0u, 1024u, 0u,
                    0u, 0u, 2097152u, 0u,
                    1024u, 2098176u, 0u, 0u
                }
            };
            src.DynamicPhysicsEntities.Add(new DeterministicSavePayload.DynamicPhysicsEntityState
            {
                EntityId = 777UL,
                PosX = 12.5f,
                PosY = 34.25f,
                PhysPosX = 12.5f,
                PhysPosY = 34.25f,
                LastPosX = 12.5f,
                LastPosY = 34.25f,
                PosCompX = 12.5f,
                PosCompY = 34.25f,
                LastPosCompX = 12.5f,
                LastPosCompY = 34.25f,
                PhysMass = 1000f,
                CollisionMask = 15u,
                PhysAngle = 45.25f
            });
            src.FireFadeStates.Add(new DeterministicSavePayload.FireFadeStateEntry
            {
                EntityId = 9001UL,
                RemainingTicks = 17
            });

            byte[] bytes = src.SerializeToBytes();
            Assert.True(DeterministicSavePayload.TryDeserialize(bytes, out var dst));
            Assert.NotNull(dst);
            Assert.True(dst.HasChaseGrid);
            Assert.Equal(4, dst.ChaseGridDim);
            Assert.Equal(3, dst.ChaseGridCol);
            Assert.Equal(src.ChaseGridMasks, dst.ChaseGridMasks);
            Assert.Single(dst.DynamicPhysicsEntities);
            Assert.True(dst.DynamicPhysicsEntities[0].HasPhysAngle);
            Assert.Equal(45.25f, dst.DynamicPhysicsEntities[0].PhysAngle);
            Assert.Single(dst.FireFadeStates);
            Assert.Equal(9001UL, dst.FireFadeStates[0].EntityId);
            Assert.Equal(17, dst.FireFadeStates[0].RemainingTicks);
        }
    }
}
