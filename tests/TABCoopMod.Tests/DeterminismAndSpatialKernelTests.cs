using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Patches;
using Xunit;

namespace TABCoopMod.Tests
{
    public sealed class DeterminismAndSpatialKernelTests
    {
        [Fact]
        public void CausalGuidBuckets_NeverSetLow32SignBit_AndDisambiguateOrdinals()
        {
            // Regression guard for v0.2.19: (int)Entity.ID (GetHashCode()) must NEVER be negative,
            // otherwise DXComponentRandomImage.UpdateImage indexes negative array slots and crashes.
            for (int i = 0; i < 4000; i++)
            {
                ulong spawnerBucket = LockstepClock.FoldSpawnerBucket33((ulong)(i * 7919 + 1));
                ulong eventBucket = LockstepClock.FoldLevelEventGuidBucket(i, i * 17);
                ulong sysBucket = LockstepClock.FoldSystemTickGuidBucket(i * 31);
                ulong cmdBucket0 = LockstepClock.FoldCommandGuidBucket(i, (byte)((i % 3) + 1), 3, 12, new PointF(i * 0.5f, -i * 0.25f), (ulong)(1000 + i), cmdOrdinalInTick: 0);
                ulong cmdBucket1 = LockstepClock.FoldCommandGuidBucket(i, (byte)((i % 3) + 1), 3, 12, new PointF(i * 0.5f, -i * 0.25f), (ulong)(1000 + i), cmdOrdinalInTick: 1);

                Assert.NotEqual(cmdBucket0, cmdBucket1);

                foreach (ulong b in new[] { spawnerBucket, eventBucket, sysBucket, cmdBucket0, cmdBucket1 })
                {
                    Assert.True(b != 0UL && b <= 0x1FFFFFFFFUL);
                    // Bucket bit 3 corresponds to GUID bit 31 (since bucket is shifted left by 28)
                    Assert.Equal(0UL, b & 0x8UL);
                }

                ulong localUiId = LockstepClock.NextLocalUiGuid();
                Assert.True((localUiId & 0x8000000000000000UL) != 0UL);
                Assert.True(((int)(localUiId & 0xFFFFFFFFUL)) >= 0, $"NextLocalUiGuid produced negative low-32 int: 0x{localUiId:X16}");
            }

            // Verify causal GUID allocation, decoding, and monotonic watermark advance
            ulong testBucket = LockstepClock.FoldCommandGuidBucket(500, 1, 3, 99, new PointF(64f, 64f), 2048UL, 0);
            ulong id1 = LockstepClock.AllocateCausalGuidInBucket(testBucket);
            ulong id2 = LockstepClock.AllocateCausalGuidInBucket(testBucket);

            Assert.True(LockstepClock.IsCausalScopedGuid(id1));
            Assert.True(((int)(id1 & 0xFFFFFFFFUL)) >= 0);
            Assert.True(((int)(id2 & 0xFFFFFFFFUL)) >= 0);
            Assert.True(LockstepClock.TryDecodeCausalGuid(id1, out ulong decBucket1, out int seq1));
            Assert.True(LockstepClock.TryDecodeCausalGuid(id2, out ulong decBucket2, out int seq2));
            Assert.Equal(testBucket, decBucket1);
            Assert.Equal(testBucket, decBucket2);
            Assert.Equal(seq1 + 1, seq2);

            // Fast-forward watermark from a Host-spawned entity ID
            ulong aheadId = LockstepClock.SpawnerScopedGuidPrefix | (testBucket << 28) | (uint)(seq2 + 50);
            LockstepClock.AdvanceCausalBucketWatermark(aheadId);
            Assert.Equal(seq2 + 50, LockstepClock.GetCausalBucketWatermark(testBucket));

            ulong idAfterAdvance = LockstepClock.AllocateCausalGuidInBucket(testBucket);
            Assert.True(LockstepClock.TryDecodeCausalGuid(idAfterAdvance, out _, out int seqAfter));
            Assert.Equal(seq2 + 51, seqAfter);
        }

        [Fact]
        public void StatelessRngScopeStack_IsolatesEntityStreamFromNestedAndVisualDraws()
        {
            LockstepClock.EnableDeterministicSandbox(20261207);
            try
            {
                const ulong EntityA = 0x0000000000042101UL;
                const ulong EntityB = 0x0000000000099999UL;

                // Baseline pass: EntityA draws 6 random values undisturbed
                var baseline = new uint[6];
                LockstepClock.PushRngScope(EntityA, LockstepClock.RngDomainTag.BehaviourRun);
                try
                {
                    for (int i = 0; i < baseline.Length; i++)
                    {
                        Assert.True(LockstepClock.TryNextScopedRandomUInt(out baseline[i]));
                    }
                }
                finally
                {
                    LockstepClock.PopRngScope();
                }

                // Perturbed pass: interleave nested EntityB scope + Audio/Visual VFX contexts mid-way
                var perturbed = new uint[6];
                LockstepClock.PushRngScope(EntityA, LockstepClock.RngDomainTag.BehaviourRun);
                try
                {
                    for (int i = 0; i < 3; i++)
                        Assert.True(LockstepClock.TryNextScopedRandomUInt(out perturbed[i]));

                    // Nested damage/entity scope must not mutate parent frame's DrawCounter
                    LockstepClock.PushRngScope(EntityB, LockstepClock.RngDomainTag.CommandDamage);
                    try
                    {
                        for (int j = 0; j < 19; j++)
                            Assert.True(LockstepClock.TryNextScopedRandomUInt(out _));
                    }
                    finally
                    {
                        LockstepClock.PopRngScope();
                    }

                    // Audio and VisualVfx contexts must suspend scoped simulation draws
                    LockstepClock.EnterAudioContext();
                    try
                    {
                        Assert.False(LockstepClock.TryNextScopedRandomUInt(out _));
                    }
                    finally
                    {
                        LockstepClock.ExitAudioContext();
                    }

                    LockstepClock.EnterVisualVfxContext();
                    try
                    {
                        Assert.False(LockstepClock.TryNextScopedRandomUInt(out _));
                    }
                    finally
                    {
                        LockstepClock.ExitVisualVfxContext();
                    }

                    for (int i = 3; i < 6; i++)
                        Assert.True(LockstepClock.TryNextScopedRandomUInt(out perturbed[i]));
                }
                finally
                {
                    LockstepClock.PopRngScope();
                }

                Assert.Equal(baseline, perturbed);
            }
            finally
            {
                LockstepClock.DisableDeterministicSandbox();
            }
        }

        [Fact]
        public void DeterministicAStarSolver_IsHistoryIndependent_AndForbidsDiagonalCornerCutting()
        {
            Type solverType = typeof(DeterministicPathfindingPatch).GetNestedType("DeterministicAStarSolver", BindingFlags.NonPublic);
            Assert.NotNull(solverType);
            MethodInfo solveMethod = solverType.GetMethod("SolveSimplified", BindingFlags.Public | BindingFlags.Instance);
            Assert.NotNull(solveMethod);

            const uint WallMask = 1u;
            var grid = new uint[24, 24];
            // Place a diagonal pinch at (10,10) & (11,9) so going from (10,9) -> (11,10) diagonally would cut corners
            grid[10, 10] = WallMask;
            for (int y = 0; y < 18; y++)
            {
                if (y != 14)
                    grid[12, y] = WallMask; // Vertical wall with a single gate at (12, 14)
            }

            object freshSolver = Activator.CreateInstance(solverType, nonPublic: true);
            object warmedSolver = Activator.CreateInstance(solverType, nonPublic: true);

            // Pollute warmedSolver with 40 prior queries across another grid and the same grid
            var noiseGrid = new uint[24, 24];
            for (int q = 0; q < 40; q++)
            {
                var g = (q % 2 == 0) ? noiseGrid : grid;
                solveMethod.Invoke(warmedSolver, new object[] { g, new Point(q % 10, (q * 3) % 20), new Point(22, 22 - (q % 15)), WallMask, true, 4096 });
            }

            var pathFresh = (List<Point>)solveMethod.Invoke(freshSolver, new object[] { grid, new Point(2, 2), new Point(20, 4), WallMask, false, 8192 });
            var pathWarmed = (List<Point>)solveMethod.Invoke(warmedSolver, new object[] { grid, new Point(2, 2), new Point(20, 4), WallMask, false, 8192 });

            Assert.NotNull(pathFresh);
            Assert.NotEmpty(pathFresh);
            Assert.Equal(pathFresh, pathWarmed); // 100% history-independent output

            // SolveSimplified compresses collinear straight/diagonal runs into corner waypoints;
            // walk each segment step-by-step to verify zero blocked cells and zero diagonal corner-cutting.
            Point prev = new Point(2, 2);
            foreach (Point waypoint in pathFresh)
            {
                int dx = waypoint.X - prev.X;
                int dy = waypoint.Y - prev.Y;
                Assert.True(dx == 0 || dy == 0 || Math.Abs(dx) == Math.Abs(dy),
                    $"Expected octile collinear segment from {prev} to {waypoint}, got dx={dx}, dy={dy}.");

                int sx = Math.Sign(dx);
                int sy = Math.Sign(dy);
                int steps = Math.Max(Math.Abs(dx), Math.Abs(dy));
                Point cur = prev;
                for (int s = 0; s < steps; s++)
                {
                    Point next = new Point(cur.X + sx, cur.Y + sy);
                    Assert.Equal(0u, grid[next.X, next.Y] & WallMask);
                    if (sx != 0 && sy != 0)
                    {
                        Assert.Equal(0u, grid[cur.X + sx, cur.Y] & WallMask);
                        Assert.Equal(0u, grid[cur.X, cur.Y + sy] & WallMask);
                    }
                    cur = next;
                }
                prev = waypoint;
            }
            Assert.Equal(new Point(20, 4), prev);

            // Sealed destination returns null when nearPath=false, but closest reachable cell when nearPath=true
            grid[21, 20] = WallMask;
            grid[23, 20] = WallMask;
            grid[22, 19] = WallMask;
            grid[22, 21] = WallMask;
            var exactBlocked = (List<Point>)solveMethod.Invoke(freshSolver, new object[] { grid, new Point(2, 2), new Point(22, 20), WallMask, false, 8192 });
            var nearFallback = (List<Point>)solveMethod.Invoke(freshSolver, new object[] { grid, new Point(2, 2), new Point(22, 20), WallMask, true, 8192 });
            Assert.Null(exactBlocked);
            Assert.NotNull(nearFallback);
            Assert.NotEmpty(nearFallback);
        }

        [Fact]
        public void CoopBalanceManager_ArchonAndMultiFactionProfiles_HonorThreeTierPresets()
        {
            var archonVanilla = TABCoopMod.Sync.CoopBalanceManager.GetProfileForPlayerCount(2, TABCoopMod.Sync.CoopBalancePreset.Vanilla);
            Assert.False(archonVanilla.IsActive);
            Assert.Equal(256, archonVanilla.TargetNCells);
            Assert.Equal(1.0f, archonVanilla.LateSwarmScale);

            var archon2P = TABCoopMod.Sync.CoopBalanceManager.GetProfileForPlayerCount(2, TABCoopMod.Sync.CoopBalancePreset.Balanced);
            var archon2PPlus = TABCoopMod.Sync.CoopBalanceManager.GetProfileForPlayerCount(2, TABCoopMod.Sync.CoopBalancePreset.BalancedPlus);
            Assert.True(archon2P.IsActive);
            Assert.Equal(280, archon2P.TargetNCells);
            Assert.Equal(archon2P.LateSwarmScale, archon2PPlus.LateSwarmScale);

            var archon3P = TABCoopMod.Sync.CoopBalanceManager.GetProfileForPlayerCount(3, TABCoopMod.Sync.CoopBalancePreset.Balanced);
            Assert.Equal(304, archon3P.TargetNCells);
            Assert.True(archon3P.LateSwarmScale > archon2P.LateSwarmScale);

            var mf2P = TABCoopMod.Sync.CoopBalanceManager.GetMultiFactionProfileForPlayerCount(2, TABCoopMod.Sync.CoopBalancePreset.Balanced);
            var mf3P = TABCoopMod.Sync.CoopBalanceManager.GetMultiFactionProfileForPlayerCount(3, TABCoopMod.Sync.CoopBalancePreset.Balanced);
            var mf3PVanilla = TABCoopMod.Sync.CoopBalanceManager.GetMultiFactionProfileForPlayerCount(3, TABCoopMod.Sync.CoopBalancePreset.Vanilla);
            Assert.Equal(360, mf2P.TargetNCells);
            Assert.Equal(416, mf3P.TargetNCells);
            Assert.Equal(1.0f / 3.0f, mf3PVanilla.EarlySwarmScale, precision: 5);

            // Archon: Roaming Infected Weak/Medium (ShowCountdown=false, maxReps=10 or 5) and Swarm Easy (maxReps=4)
            // must all receive EarlySwarmScale (1.10x / 1.20x), reserving LateSwarmScale (1.20x / 1.40x) for Swarm Hard & FinalSwarm.
            Assert.Equal(1.10f, TABCoopMod.Sync.CoopBalanceManager.ResolveLevelEventScaleMultiplier(false, archon2P, isFinalSwarm: false, showCountdown: false, maxReps: 10), precision: 4);
            Assert.Equal(1.10f, TABCoopMod.Sync.CoopBalanceManager.ResolveLevelEventScaleMultiplier(false, archon2P, isFinalSwarm: false, showCountdown: false, maxReps: 5), precision: 4);
            Assert.Equal(1.10f, TABCoopMod.Sync.CoopBalanceManager.ResolveLevelEventScaleMultiplier(false, archon2P, isFinalSwarm: false, showCountdown: true, maxReps: 4), precision: 4);
            Assert.Equal(1.20f, TABCoopMod.Sync.CoopBalanceManager.ResolveLevelEventScaleMultiplier(false, archon2P, isFinalSwarm: false, showCountdown: true, maxReps: 5), precision: 4);
            Assert.Equal(1.20f, TABCoopMod.Sync.CoopBalanceManager.ResolveLevelEventScaleMultiplier(false, archon2P, isFinalSwarm: true, showCountdown: true, maxReps: 1), precision: 4);

            Assert.Equal(1.20f, TABCoopMod.Sync.CoopBalanceManager.ResolveLevelEventScaleMultiplier(false, archon3P, isFinalSwarm: false, showCountdown: false, maxReps: 10), precision: 4);
            Assert.Equal(1.20f, TABCoopMod.Sync.CoopBalanceManager.ResolveLevelEventScaleMultiplier(false, archon3P, isFinalSwarm: false, showCountdown: false, maxReps: 5), precision: 4);
            Assert.Equal(1.20f, TABCoopMod.Sync.CoopBalanceManager.ResolveLevelEventScaleMultiplier(false, archon3P, isFinalSwarm: false, showCountdown: true, maxReps: 4), precision: 4);
            Assert.Equal(1.40f, TABCoopMod.Sync.CoopBalanceManager.ResolveLevelEventScaleMultiplier(false, archon3P, isFinalSwarm: false, showCountdown: true, maxReps: 5), precision: 4);
            Assert.Equal(1.40f, TABCoopMod.Sync.CoopBalanceManager.ResolveLevelEventScaleMultiplier(false, archon3P, isFinalSwarm: true, showCountdown: true, maxReps: 1), precision: 4);

            // Multi-Faction contracts preserved.
            Assert.Equal(1.36f, TABCoopMod.Sync.CoopBalanceManager.ResolveLevelEventScaleMultiplier(true, mf2P, isFinalSwarm: false, showCountdown: false, maxReps: 10), precision: 4);
            Assert.Equal(1.74f, TABCoopMod.Sync.CoopBalanceManager.ResolveLevelEventScaleMultiplier(true, mf3P, isFinalSwarm: false, showCountdown: false, maxReps: 10), precision: 4);
            Assert.Equal(0.58f, TABCoopMod.Sync.CoopBalanceManager.ResolveLevelEventScaleMultiplier(true, mf3P, isFinalSwarm: false, showCountdown: true, maxReps: 4), precision: 4);
            Assert.Equal(0.82f, TABCoopMod.Sync.CoopBalanceManager.ResolveLevelEventScaleMultiplier(true, mf3P, isFinalSwarm: false, showCountdown: true, maxReps: 5), precision: 4);
            Assert.Equal(1.0f, TABCoopMod.Sync.CoopBalanceManager.ResolveLevelEventScaleMultiplier(true, mf3PVanilla, isFinalSwarm: false, showCountdown: false, maxReps: 10), precision: 4);

            // Periodic pinning applies strictly to announced countdown swarms (ShowCountdown=true), keeping
            // Roaming Infected Weak/Medium dispersed along the full border width like vanilla.
            Assert.False(TABCoopMod.Patches.MultiWaveSwarmContext.ShouldPinPeriodicWaveSpawn(isFinalSwarm: false, showCountdown: false, attackCC: true));
            Assert.True(TABCoopMod.Patches.MultiWaveSwarmContext.ShouldPinPeriodicWaveSpawn(isFinalSwarm: false, showCountdown: true, attackCC: true));
            Assert.False(TABCoopMod.Patches.MultiWaveSwarmContext.ShouldPinPeriodicWaveSpawn(isFinalSwarm: true, showCountdown: true, attackCC: true));
            Assert.False(TABCoopMod.Patches.MultiWaveSwarmContext.ShouldPinPeriodicWaveSpawn(isFinalSwarm: false, showCountdown: true, attackCC: false));
        }

        [Fact]
        public void EnergyGridMultiBasePatch_ArchonMode_UsesRefCountedRebuildAndSkipsModLoader()
        {
            // Archon co-op sessions (IsMultiFactionActive=false) still invoke RebuildEnergyGridNow()
            // during Client AsyncStructAlign / PlaceSyncedStructure and must bypass the broken vanilla
            // non-ref-counted BFS that collapses all TeslaTowers within 30 ticks.
            Assert.True(TABCoopMod.Patches.EnergyGridMultiBasePatch.ShouldUseRefCountedRebuild(
                isModLoaderRuntime: false,
                isMultiFactionActive: false,
                isSessionActive: true,
                isDeterministicActive: false,
                isModCreatedLevel: false,
                isOwnershipInitialized: false));

            // Deterministic solo replay also replaces the broken vanilla rebuild.
            Assert.True(TABCoopMod.Patches.EnergyGridMultiBasePatch.ShouldUseRefCountedRebuild(
                isModLoaderRuntime: false,
                isMultiFactionActive: false,
                isSessionActive: false,
                isDeterministicActive: true,
                isModCreatedLevel: false,
                isOwnershipInitialized: false));

            // Multi-Faction keeps ref-counted rebuild active.
            Assert.True(TABCoopMod.Patches.EnergyGridMultiBasePatch.ShouldUseRefCountedRebuild(
                isModLoaderRuntime: false,
                isMultiFactionActive: true,
                isSessionActive: true,
                isDeterministicActive: true,
                isModCreatedLevel: true,
                isOwnershipInitialized: true));

            // Outside co-op/replay in vanilla single-player, keep original vanilla untouched.
            Assert.False(TABCoopMod.Patches.EnergyGridMultiBasePatch.ShouldUseRefCountedRebuild(
                isModLoaderRuntime: false,
                isMultiFactionActive: false,
                isSessionActive: false,
                isDeterministicActive: false,
                isModCreatedLevel: false,
                isOwnershipInitialized: false));

            // TABModLoader runtime rewrote UpdateEntitiesEnergy; never replace it with vanilla BFS patch.
            Assert.False(TABCoopMod.Patches.EnergyGridMultiBasePatch.ShouldUseRefCountedRebuild(
                isModLoaderRuntime: true,
                isMultiFactionActive: true,
                isSessionActive: true,
                isDeterministicActive: true,
                isModCreatedLevel: true,
                isOwnershipInitialized: true));
        }

        [Fact]
        public void EnergyGridMultiBasePatch_StampCircleAndCommitGuards_MatchProcessCells()
        {
            // DXHelper_Circle.ProcessCells(src, r + 1, ...) uses strict dx^2 + dy^2 < (r + 1)^2,
            // whereas Point.InRange uses inclusive <=. Boundary ring dx^2 + dy^2 == (r + 1)^2 must be excluded.
            var origin = new System.Drawing.Point(50, 50);
            Assert.True(TABCoopMod.Patches.EnergyGridMultiBasePatch.IsCellWithinEnergyStampCircle(
                new System.Drawing.Point(50, 50), origin, transferRadius: 8));
            Assert.True(TABCoopMod.Patches.EnergyGridMultiBasePatch.IsCellWithinEnergyStampCircle(
                new System.Drawing.Point(58, 54), origin, transferRadius: 8)); // 64 + 16 = 80 < 81
            Assert.False(TABCoopMod.Patches.EnergyGridMultiBasePatch.IsCellWithinEnergyStampCircle(
                new System.Drawing.Point(59, 50), origin, transferRadius: 8)); // 81 == 81 (excluded)
            Assert.False(TABCoopMod.Patches.EnergyGridMultiBasePatch.IsCellWithinEnergyStampCircle(
                new System.Drawing.Point(50, 50), origin, transferRadius: -1));

            // Step 4a must reset disconnected non-CC buildings and active transferers below self+neighbor threshold (>=2).
            Assert.False(TABCoopMod.Patches.EnergyGridMultiBasePatch.ShouldResetDisconnectedBuildingBeforeRefresh(
                isCommandCenter: true, isActiveTransferer: true, cellValue: 0u));
            Assert.True(TABCoopMod.Patches.EnergyGridMultiBasePatch.ShouldResetDisconnectedBuildingBeforeRefresh(
                isCommandCenter: false, isActiveTransferer: false, cellValue: 0u));
            Assert.False(TABCoopMod.Patches.EnergyGridMultiBasePatch.ShouldResetDisconnectedBuildingBeforeRefresh(
                isCommandCenter: false, isActiveTransferer: false, cellValue: 1u));
            Assert.True(TABCoopMod.Patches.EnergyGridMultiBasePatch.ShouldResetDisconnectedBuildingBeforeRefresh(
                isCommandCenter: false, isActiveTransferer: true, cellValue: 1u));
            Assert.False(TABCoopMod.Patches.EnergyGridMultiBasePatch.ShouldResetDisconnectedBuildingBeforeRefresh(
                isCommandCenter: false, isActiveTransferer: true, cellValue: 2u));
        }

        private sealed class FakeTeslaTower
        {
            public int Id;
            public bool HasEnergyConnection = true;
            public bool Enabled = true;
            public bool IsActive = true;
            public int GridStampCount;
        }

        [Fact]
        public void EnergyGrid_CheckDisconnectedThreePass_EliminatesOverlappingIslandFlicker()
        {
            Assert.True(TABCoopMod.Patches.Patch_CEnergyTransferer_CheckDisconnectedMultiBase.ShouldUseSafeDisconnectedCheck(
                usesRewrittenEnergySystem: false,
                isMultiFactionActive: false,
                isSessionActive: true,
                isDeterministicActive: true,
                isModCreatedLevel: false,
                isOwnershipInitialized: false));
            Assert.False(TABCoopMod.Patches.Patch_CEnergyTransferer_CheckDisconnectedMultiBase.ShouldUseSafeDisconnectedCheck(
                usesRewrittenEnergySystem: true,
                isMultiFactionActive: true,
                isSessionActive: true,
                isDeterministicActive: true,
                isModCreatedLevel: true,
                isOwnershipInitialized: true));

            // Simulate 3 mutually overlapping disconnected TeslaTowers (T3, T4, T5) whose outer edge
            // still overlaps a connected base tower, reproducing the vanilla 30Hz NotifyNeighbors resurrection bug:
            // when a tower has HasEnergyConnection=false, vanilla RefreshEnergy only requires grid >= 1,
            // so any still-stamped sibling in the same disconnected cluster resurrects it during NotifyNeighbors.
            var towers = new List<FakeTeslaTower>
            {
                new FakeTeslaTower { Id = 3, GridStampCount = 3 },
                new FakeTeslaTower { Id = 4, GridStampCount = 3 },
                new FakeTeslaTower { Id = 5, GridStampCount = 3 }
            };

            void UpdateGrid(FakeTeslaTower t)
            {
                if (t.Enabled == t.IsActive)
                    return;
                t.IsActive = t.Enabled;
                int delta = t.IsActive ? 1 : -1;
                for (int i = 0; i < towers.Count; i++)
                    towers[i].GridStampCount += delta;

                // Vanilla NotifyNeighbors invokes RefreshEnergy(forcePathCheck: true) on all overlapping siblings.
                for (int i = 0; i < towers.Count; i++)
                {
                    var sib = towers[i];
                    if (ReferenceEquals(sib, t)) continue;
                    int required = sib.HasEnergyConnection ? 2 : 1;
                    // As long as ANY sibling is still stamped, grid >= 1 and a path exists across the
                    // still-stamped outer circle into the connected base -> vanilla resurrects sib!
                    if (sib.GridStampCount >= required)
                        sib.HasEnergyConnection = true;
                }
            }

            TABCoopMod.Patches.Patch_CEnergyTransferer_CheckDisconnectedMultiBase.DeactivateDisconnectedTransferers(
                towers,
                t => t.HasEnergyConnection = false,
                t => t.Enabled = t.HasEnergyConnection,
                UpdateGrid);

            for (int i = 0; i < towers.Count; i++)
            {
                Assert.False(towers[i].HasEnergyConnection, $"Tower {towers[i].Id} resurrected HasEnergyConnection");
                Assert.False(towers[i].Enabled, $"Tower {towers[i].Id} stayed Enabled");
                Assert.False(towers[i].IsActive, $"Tower {towers[i].Id} stayed stamped active");
                Assert.Equal(0, towers[i].GridStampCount);
            }
        }

        [Fact]
        public void DeterministicPathfinding_ParallelSubWorker_IsArrivalOrderInvariant()
        {
            // Build a 64x64 grid with a U-shaped obstacle wall so A* vs FlowField can pick distinct routes
            // when target query count crosses qc >= 3.
            uint[,] grid = new uint[64, 64];
            for (int y = 16; y <= 48; y++)
                grid[32, y] = 1u;
            for (int x = 24; x <= 32; x++)
            {
                grid[x, 16] = 1u;
                grid[x, 48] = 1u;
            }

            var target = new System.Drawing.Point(48, 32);
            var origins = new[]
            {
                new System.Drawing.Point(8, 20),
                new System.Drawing.Point(10, 26),
                new System.Drawing.Point(12, 32),
                new System.Drawing.Point(10, 38),
                new System.Drawing.Point(8, 44),
                new System.Drawing.Point(14, 30)
            };

            string SerializePath(List<System.Drawing.Point> p)
            {
                if (p == null) return "null";
                var sb = new System.Text.StringBuilder(p.Count * 8);
                for (int i = 0; i < p.Count; i++)
                    sb.Append(p[i].X).Append(',').Append(p[i].Y).Append(';');
                return sb.ToString();
            }

            var forwardResults = new string[origins.Length];
            var reverseResults = new string[origins.Length];

            DeterministicPathfindingPatch.InvalidateAllCachedData();
            LockstepClock.IsParallelLogicSubWorker = true;
            try
            {
                for (int i = 0; i < origins.Length; i++)
                {
                    var path = DeterministicPathfindingPatch.TestResolveGridPathWithClusterFallback(
                        grid, cellSize: 1, origins[i], target, mask: 1u, nearPath: true, maxNodes: null, gridVer: 901);
                    Assert.NotNull(path);
                    Assert.NotEmpty(path);
                    forwardResults[i] = SerializePath(path);
                }
            }
            finally
            {
                LockstepClock.IsParallelLogicSubWorker = false;
            }

            // Re-run on a fresh cache in reverse worker arrival order: every origin must produce the
            // exact same path (no qc=1,2 A* vs qc>=3 FlowField divergence).
            DeterministicPathfindingPatch.InvalidateAllCachedData();
            LockstepClock.IsParallelLogicSubWorker = true;
            try
            {
                for (int i = origins.Length - 1; i >= 0; i--)
                {
                    var path = DeterministicPathfindingPatch.TestResolveGridPathWithClusterFallback(
                        grid, cellSize: 1, origins[i], target, mask: 1u, nearPath: true, maxNodes: null, gridVer: 902);
                    Assert.NotNull(path);
                    Assert.NotEmpty(path);
                    reverseResults[i] = SerializePath(path);
                }
            }
            finally
            {
                LockstepClock.IsParallelLogicSubWorker = false;
                DeterministicPathfindingPatch.InvalidateAllCachedData();
            }

            for (int i = 0; i < origins.Length; i++)
            {
                Assert.Equal(forwardResults[i], reverseResults[i]);
            }
        }

        [Fact]
        public void EntityRefListReadinessGuard_ProtectsPendingRefEntitiesWithoutMutatingBackingList()
        {
            var e1 = new DXVision.DXEntity { ID = 1001UL };
            var e2 = new DXVision.DXEntity { ID = 1002UL };

            var refList = new DXVision.DXEntityRefList<DXVision.DXEntity>();
            var fRefEntites = typeof(DXVision.DXEntityRefList<DXVision.DXEntity>)
                .GetField("_RefEntites", BindingFlags.NonPublic | BindingFlags.Instance);
            var fEntities = typeof(DXVision.DXEntityRefList<DXVision.DXEntity>)
                .GetField("_Entities", BindingFlags.NonPublic | BindingFlags.Instance);
            var fRefId = typeof(DXVision.DXEntityRef<DXVision.DXEntity>)
                .GetField("_IDEntity", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(fRefEntites);
            Assert.NotNull(fEntities);
            Assert.NotNull(fRefId);

            DXVision.DXEntityRef<DXVision.DXEntity> MakeSerializedRef(ulong id)
            {
                object boxed = default(DXVision.DXEntityRef<DXVision.DXEntity>);
                fRefId.SetValue(boxed, id);
                return (DXVision.DXEntityRef<DXVision.DXEntity>)boxed;
            }

            // Empty _RefEntites must fail safely (vanilla RandomElement() returns null -> .Area NRE)
            fRefEntites.SetValue(refList, new List<DXVision.DXEntityRef<DXVision.DXEntity>>());
            Assert.False(TABCoopMod.Core.GameBridge.IsEntityRefListResolvedAndNonEmpty(refList, _ => null));

            var rawRefs = new List<DXVision.DXEntityRef<DXVision.DXEntity>>
            {
                MakeSerializedRef(e1.ID),
                MakeSerializedRef(e2.ID)
            };
            fRefEntites.SetValue(refList, rawRefs);

            // Simulate mid-DXScene.Init where carriage e1 is registered in DXGame._EntitiesByID,
            // while trailing carriage e2 has not reached SceneChanged() yet.
            var registered = new Dictionary<ulong, DXVision.DXEntity> { { e1.ID, e1 } };
            Assert.False(TABCoopMod.Core.GameBridge.IsEntityRefListResolvedAndNonEmpty(
                refList,
                id => registered.TryGetValue(id, out var ent) ? ent : null));

            // Critical invariant: checking readiness MUST NOT invoke .Entities (which clears _RefEntites).
            Assert.NotNull(fRefEntites.GetValue(refList));

            // Once e2 finishes SceneChanged() and enters _EntitiesByID, readiness passes.
            registered[e2.ID] = e2;
            Assert.True(TABCoopMod.Core.GameBridge.IsEntityRefListResolvedAndNonEmpty(
                refList,
                id => registered.TryGetValue(id, out var ent) ? ent : null));

            // Simulate already-converted _Entities lists (empty, valid, null element, disposed element).
            fRefEntites.SetValue(refList, null);
            var liveEntities = new List<DXVision.DXEntity> { e1, e2 };
            fEntities.SetValue(refList, liveEntities);
            Assert.True(TABCoopMod.Core.GameBridge.IsEntityRefListResolvedAndNonEmpty(refList, _ => null));

            liveEntities[1] = null;
            Assert.False(TABCoopMod.Core.GameBridge.IsEntityRefListResolvedAndNonEmpty(refList, _ => null));

            liveEntities[1] = e2;
            e2.Dispose();
            Assert.False(TABCoopMod.Core.GameBridge.IsEntityRefListResolvedAndNonEmpty(refList, _ => null));

            liveEntities.Clear();
            Assert.False(TABCoopMod.Core.GameBridge.IsEntityRefListResolvedAndNonEmpty(refList, _ => null));
            Assert.False(TABCoopMod.Core.GameBridge.IsEntityRefListResolvedAndNonEmpty(null, _ => null));
        }

        [Fact]
        public void SwarmOptM2AndM6_WorkerGatingAndIncrementalMerge_ScaleCleanly()
        {
            // Early/mid game with 900 physics bodies (walls/buildings/sensors) but <512 awake movers stays single-threaded.
            Assert.Equal(1, SwarmAlgorithmicOptManager.ComputeEffectivePhys1WorkerCount(
                sliceTotal: 900,
                activeUpdateCount: 320,
                hasActiveUpdateCount: true,
                dormantCount: 140,
                parkedKinematicCount: 0,
                configuredWorkers: 4));

            // Mid-size battle (512..1199 awake movers) caps at 2 workers so RenderFrame keeps ThreadPool headroom.
            Assert.Equal(2, SwarmAlgorithmicOptManager.ComputeEffectivePhys1WorkerCount(
                sliceTotal: 3200,
                activeUpdateCount: 2800,
                hasActiveUpdateCount: true,
                dormantCount: 1600,
                parkedKinematicCount: 400,
                configuredWorkers: 4));

            // Large/late-game swarm (>=1200 awake movers) engages full configured worker count.
            Assert.Equal(4, SwarmAlgorithmicOptManager.ComputeEffectivePhys1WorkerCount(
                sliceTotal: 15000,
                activeUpdateCount: 14500,
                hasActiveUpdateCount: true,
                dormantCount: 2000,
                parkedKinematicCount: 4000,
                configuredWorkers: 4));

            // Incremental sorted merge preserves ascending ID order on both append fast path and interleaved merge.
            var existing = new List<DXVision.DXEntity>
            {
                new DXVision.DXEntity { ID = 10UL },
                new DXVision.DXEntity { ID = 30UL },
                new DXVision.DXEntity { ID = 50UL }
            };
            var scratch = new List<DXVision.DXEntity>();

            var interleavedBatch = new List<DXVision.DXEntity>
            {
                new DXVision.DXEntity { ID = 40UL },
                new DXVision.DXEntity { ID = 5UL },
                new DXVision.DXEntity { ID = 25UL }
            };
            SwarmAlgorithmicOptManager.MergeSortedEntitiesById(ref existing, interleavedBatch, ref scratch);
            Assert.Equal(new[] { 5UL, 10UL, 25UL, 30UL, 40UL, 50UL }, existing.ConvertAll(e => e.ID));

            var appendBatch = new List<DXVision.DXEntity>
            {
                new DXVision.DXEntity { ID = 80UL },
                new DXVision.DXEntity { ID = 60UL }
            };
            SwarmAlgorithmicOptManager.MergeSortedEntitiesById(ref existing, appendBatch, ref scratch);
            Assert.Equal(new[] { 5UL, 10UL, 25UL, 30UL, 40UL, 50UL, 60UL, 80UL }, existing.ConvertAll(e => e.ID));
        }

        [Fact]
        public void ClientCushionAndFrameBudget_EliminateSingleTickBrakeStalls()
        {
            Assert.Equal(
                DeterministicSandboxPatches.ClientCushionMode_HoldGate,
                DeterministicSandboxPatches.EvaluateClientCushionPacing(-1, 2, out int cap0, out _, out bool blocked0));
            Assert.Equal(0, cap0);
            Assert.True(blocked0);

            // 1 tick shy of pre-sync cushion with readyAhead >= 1 uses smooth SoftPace instead of 0-tick freeze.
            Assert.Equal(
                DeterministicSandboxPatches.ClientCushionMode_SoftPace,
                DeterministicSandboxPatches.EvaluateClientCushionPacing(1, 2, out int cap1, out double pace1, out bool blocked1));
            Assert.Equal(1, cap1);
            Assert.True(pace1 > 1.0 && pace1 < 1.5);
            Assert.False(blocked1);

            Assert.Equal(
                DeterministicSandboxPatches.ClientCushionMode_HoldCushion,
                DeterministicSandboxPatches.EvaluateClientCushionPacing(0, 2, out int cap2, out _, out bool blocked2));
            Assert.Equal(0, cap2);
            Assert.False(blocked2);

            Assert.Equal(
                DeterministicSandboxPatches.ClientCushionMode_Normal,
                DeterministicSandboxPatches.EvaluateClientCushionPacing(2, 2, out int cap3, out double pace3, out bool blocked3));
            Assert.Equal(1, cap3);
            Assert.Equal(1.0, pace3);
            Assert.False(blocked3);

            // Post-render catchup budget avoids chaining synchronous heavy 1x ticks while supporting >1x speed.
            Assert.Equal(52.0, DeterministicSandboxPatches.ComputeCatchupFrameBudgetMs(1.0, 30.0, isClientCatchingUp: false));
            Assert.Equal(62.0, DeterministicSandboxPatches.ComputeCatchupFrameBudgetMs(1.0, 12.0, isClientCatchingUp: false));
            Assert.Equal(76.0, DeterministicSandboxPatches.ComputeCatchupFrameBudgetMs(1.0, 30.0, isClientCatchingUp: true));
            Assert.Equal(112.0, DeterministicSandboxPatches.ComputeCatchupFrameBudgetMs(4.0, 15.0, isClientCatchingUp: false));
            Assert.Equal(120.0, DeterministicSandboxPatches.ComputeCatchupFrameBudgetMs(6.0, 15.0, isClientCatchingUp: false));
        }

        [Fact]
        public void DeterministicOrderUnitsByLevelThenId_BreaksLevelTiesDeterministically()
        {
            var e1 = new DXVision.DXEntity { ID = 300UL };
            var e2 = new DXVision.DXEntity { ID = 100UL };
            var e3 = new DXVision.DXEntity { ID = 200UL };
            var e4 = new DXVision.DXEntity { ID = 50UL };

            var levels = new Dictionary<ulong, int>
            {
                { 300UL, 1 },
                { 100UL, 1 },
                { 200UL, 0 },
                { 50UL, 1 }
            };

            LockstepClock.EnableDeterministicSandbox(12345);
            try
            {
                var orderedA = TABCoopMod.Patches.Patch_ZXLevelState_Determinism_EnhancerCacheReset
                    .DeterministicOrderUnitsByLevelThenId(new[] { e1, e2, e3, e4 }, e => levels[e.ID]);
                var orderedB = TABCoopMod.Patches.Patch_ZXLevelState_Determinism_EnhancerCacheReset
                    .DeterministicOrderUnitsByLevelThenId(new[] { e4, e3, e1, e2 }, e => levels[e.ID]);

                ulong[] expected = { 200UL, 50UL, 100UL, 300UL };
                Assert.Equal(expected, System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select(orderedA, e => e.ID)));
                Assert.Equal(expected, System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select(orderedB, e => e.ID)));
            }
            finally
            {
                LockstepClock.DisableDeterministicSandbox();
            }

            Assert.False(TABCoopMod.Core.GameBridge.TryCancelQueueSlotObject(null, 0));
            Assert.False(TABCoopMod.Core.GameBridge.TryCancelQueueSlotObject(new object(), -1));
        }

        [Fact]
        public void StageB_FireCountdown_And_EntitySpatialSorts_AreDeterministic()
        {
            LockstepClock.EnableDeterministicSandbox(24680);
            try
            {
                // 1. Fire 34-tick deterministic fade countdown (replaces SceneObject.Opacity <= 0f check)
                int ticks = 0;
                bool dispose = false;
                for (int i = 0; i < LockstepClock.DeterministicFireFadeTotalTicks - 1; i++)
                {
                    float op = LockstepClock.StepDeterministicFireFadeCountdown(ref ticks, 1.0f, out dispose);
                    Assert.False(dispose);
                    Assert.True(op > 0f);
                }
                float finalOp = LockstepClock.StepDeterministicFireFadeCountdown(ref ticks, 1.0f, out dispose);
                Assert.True(dispose);
                Assert.Equal(0f, finalOp);

                // Partial opacity reload resumes deterministically from exact remaining tick count
                int partialTicks = 0;
                LockstepClock.StepDeterministicFireFadeCountdown(ref partialTicks, 0.29f, out bool disposePartial);
                Assert.False(disposePartial);
                Assert.Equal(9, partialTicks);

                // 2. Entity ascending & descending sorters (AOE / Fire / ZXExplosion / ShockingTower / Zombie.OnAttacked)
                var eA = new DXVision.DXEntity { ID = 300UL };
                var eB = new DXVision.DXEntity { ID = 100UL };
                var eC = new DXVision.DXEntity { ID = 200UL };

                var ascList = new List<DXVision.DXEntity> { eA, eB, eC };
                TABCoopMod.Core.GameBridge.SortEntityListAscendingById(ascList);
                Assert.Equal(new[] { 100UL, 200UL, 300UL }, ascList.ConvertAll(e => e.ID));

                var descList = new List<DXVision.DXEntity> { eB, eA, eC };
                TABCoopMod.Core.GameBridge.SortEntityListDescendingById(descList);
                Assert.Equal(new[] { 300UL, 200UL, 100UL }, descList.ConvertAll(e => e.ID));

                // 3. FindDefensiveStructure tie-breaking by lowest Entity.ID on identical distance
                var w1 = new DXVision.DXEntity { ID = 550UL, Position = new System.Drawing.PointF(10f, 10f), Size = new System.Drawing.SizeF(1f, 1f) };
                var w2 = new DXVision.DXEntity { ID = 220UL, Position = new System.Drawing.PointF(10f, 10f), Size = new System.Drawing.SizeF(1f, 1f) };
                DXVision.DXEntity bestA = CEntityWatcherDeterministicSortPatch.SelectBestDefensiveCandidate(
                    new[] { w1, w2 },
                    new System.Drawing.PointF(8f, 10f),
                    new System.Drawing.PointF(12f, 10f),
                    typeof(DXVision.DXEntity));
                DXVision.DXEntity bestB = CEntityWatcherDeterministicSortPatch.SelectBestDefensiveCandidate(
                    new[] { w2, w1 },
                    new System.Drawing.PointF(8f, 10f),
                    new System.Drawing.PointF(12f, 10f),
                    typeof(DXVision.DXEntity));
                Assert.Same(w2, bestA);
                Assert.Same(w2, bestB);

                // 4. Non-generic CLR-safe IList sort on real internal List<ZXEntity> & SortInfectionNestsEnumerable
                TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();
                var realZxList = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(TABCoopMod.Core.GameBridge.TypeZXEntity));
                Type tRanger = TABCoopMod.Core.GameBridge.GameAssembly.GetType("ZX.Entities.Ranger");
                var z1 = (DXVision.DXEntity)Activator.CreateInstance(tRanger, nonPublic: true);
                z1.ID = 300UL;
                var z2 = (DXVision.DXEntity)Activator.CreateInstance(tRanger, nonPublic: true);
                z2.ID = 100UL;
                realZxList.Add(z1);
                realZxList.Add(z2);
                TABCoopMod.Core.GameBridge.SortZxEntityIListAscending(realZxList);
                Assert.Same(z2, realZxList[0]);
                Assert.Same(z1, realZxList[1]);

                Type tNest = TABCoopMod.Core.GameBridge.GameAssembly.GetType(TABCoopMod.Core.ObfuscatedSymbols.Type_CInfectionNest);
                var n1 = (DXVision.DXComponent)Activator.CreateInstance(tNest, nonPublic: true);
                var n2 = (DXVision.DXComponent)Activator.CreateInstance(tNest, nonPublic: true);
                eA.AddComponent(n1);
                eB.AddComponent(n2);
                var rawNests = new DXVision.DXComponent[] { n1, n2 };
                var sortedObj = TABCoopMod.Patches.WorldSpawnScheduler.SortInfectionNestsEnumerable(rawNests);
                Assert.True(typeof(IEnumerable<>).MakeGenericType(tNest).IsInstanceOfType(sortedObj));
                var outList = new List<DXVision.DXComponent>();
                foreach (object o in (System.Collections.IEnumerable)sortedObj) outList.Add((DXVision.DXComponent)o);
                Assert.Equal(new[] { 100UL, 300UL }, outList.ConvertAll(c => c.Entity.ID));
            }
            finally
            {
                LockstepClock.DisableDeterministicSandbox();
            }
        }

        [Fact]
        public void StageC_SavePayloadRoundTrip_Mt19937Restore_And_TieBreakers_AreDeterministic()
        {
            LockstepClock.EnableDeterministicSandbox(20261208, 123456L);
            try
            {
                // 1. MT19937 exact mid-stream state capture & restoration (#64)
                var rngA = new DXVision.DXRandom(77777);
                for (int i = 0; i < 193; i++) rngA.Next(); // arbitrary unaligned draw index mid-table

                Assert.True(DXRandomCtorPatch.CaptureState(rngA, out uint[] mtSaved, out int mtiSaved));
                var rngB = new DXVision.DXRandom(99999);
                Assert.True(DXRandomCtorPatch.RestoreState(rngB, mtSaved, mtiSaved));

                // Draw across boundary (624 wraparound) and verify exact equality
                for (int i = 0; i < 800; i++)
                    Assert.Equal(rngA.Next(), rngB.Next());

                // 2. DeterministicSavePayload binary serialize/deserialize round-trip (#66 + #64 + #70)
                var payload = new DeterministicSavePayload
                {
                    IAIteration = 53640L,
                    IAIterationInt = 53640,
                    GameTimeBits = BitConverter.DoubleToInt64Bits(53640 * LockstepClock.MsPerLogicTick),
                    LastGameTimeIAUpdateBits = BitConverter.DoubleToInt64Bits(53640 * LockstepClock.MsPerLogicTick),
                    PhysicsIteration = 21456u,
                    PhysicsNUpdates = 21456u,
                    PhysicsLastGameTimeUpdateBits = BitConverter.DoubleToInt64Bits(53640 * LockstepClock.MsPerLogicTick - 12.5),
                    PhysicsTimeBodyPositionBits = BitConverter.DoubleToInt64Bits(1787916.6666666667),
                    PhysicsTimeLastBodyPositionBits = BitConverter.DoubleToInt64Bits(1787833.3333333333),
                    PhysicsFactorInterpolationBits = BitConverter.DoubleToInt64Bits(0.012),
                    HasLogicOrigin = true,
                    LogicOriginIteration = 1000L,
                    LogicOriginTimeMsBits = BitConverter.DoubleToInt64Bits(33333.333333333336),
                    SyncedRandomSeed = 20261208,
                    SyncedEntityIdCounter = 987654L,
                    SyncedProjectileIdCounter = 456789L,
                    LastReanchoredSimTick = 53639,
                    SeedCounter = 4242L,
                    NonSimSeedCounter = 111L,
                    SyncedGlobal = new DeterministicSavePayload.RandomStateBlob { Mt = mtSaved, Mti = mtiSaved }
                };
                payload.BehaviourRandoms.Add(new DeterministicSavePayload.NamedRandomState
                {
                    TypeFullName = "ZX.Behaviours.BZombie",
                    State = new DeterministicSavePayload.RandomStateBlob { Mt = mtSaved, Mti = 321 }
                });
                payload.LevelEventRandoms.Add(new DeterministicSavePayload.EventRandomState
                {
                    Index = 2,
                    EventId = 88,
                    State = new DeterministicSavePayload.RandomStateBlob { Mt = mtSaved, Mti = 444 }
                });
                payload.DynamicPhysicsEntities.Add(new DeterministicSavePayload.DynamicPhysicsEntityState
                {
                    EntityId = 792774479010554305UL,
                    EntityAngle = 180.5f,
                    PosX = 148.8828f,
                    PosY = 122.0518f,
                    PhysPosX = 148.8828f,
                    PhysPosY = 122.0518f,
                    LastPosX = 148.4971f,
                    LastPosY = 122.0039f,
                    PosCompX = 148.8828f,
                    PosCompY = 122.0518f,
                    LastPosCompX = 148.4971f,
                    LastPosCompY = 122.0039f,
                    PhysVelX = 4.684f,
                    PhysVelY = 0.581f,
                    VelX = 4.684f,
                    VelY = 0.581f,
                    PhysForceX = 0.125f,
                    PhysForceY = -0.25f,
                    PhysMass = 1.0f,
                    IdleTime = 0.083f,
                    CollisionMask = 7u,
                    HasMovable = true,
                    MovCurrentSpeed = 5.2f,
                    MovAppliedMass = 1.0f,
                    MovBellFactor = 0.3f,
                    MovPopNext = true,
                    MovTimeTargetChanged = 955795,
                    MovTargetAngle = 92.25f,
                    MovMode = 2,
                    MovDirectPathFlag = true,
                    MovWasInPathMode = true,
                    MovStuckT5 = 954000,
                    MovStuckP5X = 145.5f,
                    MovStuckP5Y = 120.25f,
                    HasMovTargetPos = true,
                    MovTargetPosX = 152.5f,
                    MovTargetPosY = 122.25f,
                    MovPath = new List<System.Drawing.Point> { new System.Drawing.Point(150, 122), new System.Drawing.Point(152, 122) },
                    MovPendingPath = new List<System.Drawing.Point> { new System.Drawing.Point(151, 122) },
                    HasSprite = true,
                    SprAction = 14,
                    SprSpriteAction = 14,
                    SprDuration = 2000,
                    SprFlags = 1,
                    SprTimeAnimStart = 955795,
                    SprAnimProgress = 0.66f,
                    HasFastBehaviour = true,
                    BehWaitDuration = 1200,
                    BehTargetPos = new System.Drawing.PointF(152.5f, 122.25f),
                    BehLastSpecAnimTime = 900100,
                    BehActionPrepared = true,
                    BehHasActionTarget = true,
                    BehActionTargetPos = new System.Drawing.PointF(160.125f, 125.375f),
                    HasCmdTarget = true,
                    CmdTargetPos = new System.Drawing.PointF(160.125f, 125.375f),
                    CmdTargetOrigin = new System.Drawing.PointF(148.8828f, 122.0518f),
                    CmdTargetSize = new System.Drawing.SizeF(1.5f, 2.5f),
                    HasProjectile = true,
                    ProjOrigin = new System.Drawing.PointF(140f, 110f),
                    ProjDestiny = new System.Drawing.PointF(150f, 115f),
                    ProjDX = 0.3233f,
                    ProjDY = -0.2355f,
                    ProjFactorTime = 0.42f,
                    RallyPath = new List<System.Drawing.PointF> { new System.Drawing.PointF(159.5f, 124.5f), new System.Drawing.PointF(152.069824f, 122.221436f) },
                    BehInternal = new DXVision.DXBehaviourData.SerializableData
                    {
                        BehaviourModelCheckSum = 42u,
                        CurrentNode = 7u,
                        OpenNodes = new List<uint> { 1u, 7u },
                        RunningNodes = new List<uint> { 7u },
                        FixedNodes = new List<uint>(),
                        MemCompositorCurrentChild = new Dictionary<uint, int> { [1u] = 2 },
                        StartingTimeNodes = new Dictionary<uint, int> { [7u] = 955000 },
                        NodeStates = new Dictionary<uint, object> { [7u] = 99 }
                    }
                });

                payload.FlowCacheSeeds.Add(new DeterministicSavePayload.FlowCacheSeedState
                {
                    CellSize = 1, TargetX = 152, TargetY = 122, Mask = 0xFFFFEFFF, NearPath = true, QueryCount = 3, HasFlow = true
                });
                payload.PendingFlowQueryKeys.Add(new DeterministicSavePayload.PendingFlowQueryKey
                {
                    CellSize = 1, X1 = 158, Y1 = 124, X2 = 140, Y2 = 127, Mask = 0xFFFFEFFF, NearPath = true
                });
                byte[] wire = payload.SerializeToBytes();
                Assert.True(DeterministicSavePayload.TryDeserialize(wire, out var decoded));
                Assert.Equal(53640, decoded.IAIterationInt);
                Assert.Equal(21456u, decoded.PhysicsIteration);
                Assert.Equal(21456u, decoded.PhysicsNUpdates);
                Assert.Equal(payload.PhysicsLastGameTimeUpdateBits, decoded.PhysicsLastGameTimeUpdateBits);
                Assert.Equal(payload.GameTimeBits, decoded.GameTimeBits);
                Assert.Equal(mtiSaved, decoded.SyncedGlobal.Mti);
                Assert.Equal(mtSaved, decoded.SyncedGlobal.Mt);
                Assert.Single(decoded.BehaviourRandoms);
                Assert.Equal("ZX.Behaviours.BZombie", decoded.BehaviourRandoms[0].TypeFullName);
                Assert.Single(decoded.LevelEventRandoms);
                Assert.Equal(88, decoded.LevelEventRandoms[0].EventId);
                Assert.Single(decoded.DynamicPhysicsEntities);
                var decEnt = decoded.DynamicPhysicsEntities[0];
                Assert.Equal(792774479010554305UL, decEnt.EntityId);
                Assert.Equal(180.5f, decEnt.EntityAngle);
                Assert.Equal(4.684f, decEnt.PhysVelX);
                Assert.Equal(0.581f, decEnt.PhysVelY);
                Assert.Equal(5.2f, decEnt.MovCurrentSpeed);
                Assert.Equal(0.3f, decEnt.MovBellFactor);
                Assert.Equal(955795, decEnt.MovTimeTargetChanged);
                Assert.Equal(954000, decEnt.MovStuckT5);
                Assert.True(decEnt.MovDirectPathFlag);
                Assert.True(decEnt.HasMovTargetPos);
                Assert.Equal(152.5f, decEnt.MovTargetPosX);
                Assert.Equal(2, decEnt.MovPath.Count);
                Assert.Single(decEnt.MovPendingPath);
                Assert.Equal(151, decEnt.MovPendingPath[0].X);
                Assert.True(decEnt.HasSprite);
                Assert.Equal(2000, decEnt.SprDuration);
                Assert.Equal(955795, decEnt.SprTimeAnimStart);
                Assert.True(decEnt.MovPopNext);
                Assert.True(decEnt.HasFastBehaviour);
                Assert.Equal(1200, decEnt.BehWaitDuration);
                Assert.True(decEnt.BehActionPrepared);
                Assert.True(decEnt.BehHasActionTarget);
                Assert.Equal(160.125f, decEnt.BehActionTargetPos.X);
                Assert.True(decEnt.HasCmdTarget);
                Assert.Equal(160.125f, decEnt.CmdTargetPos.X);
                Assert.Equal(1.5f, decEnt.CmdTargetSize.Width);
                Assert.True(decEnt.HasProjectile);
                Assert.Equal(0.3233f, decEnt.ProjDX);
                Assert.Equal(0.42f, decEnt.ProjFactorTime);
                Assert.Equal(2, decEnt.RallyPath.Count);
                Assert.Equal(152.069824f, decEnt.RallyPath[1].X);
                Assert.Single(decoded.FlowCacheSeeds);
                Assert.Equal(152, decoded.FlowCacheSeeds[0].TargetX);
                Assert.True(decoded.FlowCacheSeeds[0].HasFlow);
                Assert.Single(decoded.PendingFlowQueryKeys);
                Assert.Equal(140, decoded.PendingFlowQueryKeys[0].X2);
                Assert.Equal(7u, decEnt.BehInternal.CurrentNode);
                Assert.Equal(2, decEnt.BehInternal.MemCompositorCurrentChild[1u]);
                Assert.Equal(99, decEnt.BehInternal.NodeStates[7u]);

                // 3. Stage C (#51) PickTargetCommandCenter tie-breaker: equal distSq prefers lower PlayerId then Entity.ID
                var ccP2 = new DXVision.DXEntity { ID = 100UL, CellX = 110, CellY = 100 };
                var ccP1 = new DXVision.DXEntity { ID = 500UL, CellX = 90, CellY = 100 };
                byte OwnerOf(ulong id) => id == 100UL ? (byte)2 : (id == 500UL ? (byte)1 : (byte)3);

                int idxOrder1 = TABCoopMod.Sync.FactionOwnershipTracker.SelectNearestCommandCenterIndex(100, 100, new[] { ccP2, ccP1 }, OwnerOf);
                int idxOrder2 = TABCoopMod.Sync.FactionOwnershipTracker.SelectNearestCommandCenterIndex(100, 100, new[] { ccP1, ccP2 }, OwnerOf);
                Assert.Equal(1, idxOrder1); // ccP1 (Player 1) chosen despite higher Entity.ID
                Assert.Equal(0, idxOrder2);

                // Same PlayerId equidistant falls back deterministically to lowest Entity.ID
                byte SameOwner(ulong id) => 1;
                int tieId1 = TABCoopMod.Sync.FactionOwnershipTracker.SelectNearestCommandCenterIndex(100, 100, new[] { ccP2, ccP1 }, SameOwner);
                int tieId2 = TABCoopMod.Sync.FactionOwnershipTracker.SelectNearestCommandCenterIndex(100, 100, new[] { ccP1, ccP2 }, SameOwner);
                Assert.Equal(0, tieId1);
                Assert.Equal(1, tieId2);

                // 4. Stage C (#53) PickableItem proximity sort: closer unit first; equidistant breaks by ascending ID
                var pickable = new DXVision.DXEntity { ID = 999UL, Position = new System.Drawing.PointF(50f, 50f) };
                var unitFar = new DXVision.DXEntity { ID = 10UL, Position = new System.Drawing.PointF(50.4f, 50.0f) };
                var unitEqHigh = new DXVision.DXEntity { ID = 80UL, Position = new System.Drawing.PointF(50.2f, 50.0f) };
                var unitEqLow = new DXVision.DXEntity { ID = 40UL, Position = new System.Drawing.PointF(50.2f, 50.0f) };

                var candidates = new List<DXVision.DXEntity> { unitFar, unitEqHigh, unitEqLow };
                TABCoopMod.Core.GameBridge.SortPickableCandidatesByDistSqAndId(candidates, pickable);
                Assert.Equal(new[] { 40UL, 80UL, 10UL }, candidates.ConvertAll(u => u.ID));

                // 5. Stage C (#70) exact multiplication clock helper matches origin + tick * MsPerLogicTick
                LockstepClock.AnchorLogicTimeOrigin(1000L, 33333.0);
                double tMul = LockstepClock.ComputeLogicTimeMsForIteration(61000L);
                Assert.Equal(33333.0 + 60000L * LockstepClock.MsPerLogicTick, tMul, precision: 6);
            }
            finally
            {
                LockstepClock.DisableDeterministicSandbox();
            }
        }

        [Fact]
        public void PrewarmFlowCache_StaysDeterministicAbove32TargetsAndAcrossWorkers()
        {
            DeterministicPathfindingPatch.InvalidateAllCachedData();
            uint[,] grid = new uint[32, 32];
            for (int y = 0; y < 32; y++)
            {
                for (int x = 0; x < 32; x++)
                    grid[x, y] = 0u;
            }
            grid[10, 10] = 3u;
            grid[10, 11] = 3u;
            grid[10, 12] = 2000u;

            // 48 unique targets exceeds old MaxFlowCacheEntries=32; verify all remain retained and
            // flow paths remain bit-identical across 1-worker vs 4-worker parallel builds.
            var targets = new System.Drawing.Point[48];
            int idx = 0;
            for (int y = 14; y < 22 && idx < targets.Length; y++)
                for (int x = 14; x < 20 && idx < targets.Length; x++)
                    targets[idx++] = new System.Drawing.Point(x, y);

            var start = new System.Drawing.Point(6, 8);
            const uint mask = 0xFFFFEFFFu;

            DeterministicPathfindingPatch.InvalidateAllCachedData();
            var pW1 = DeterministicPathfindingPatch.TestPrewarmAndLookupFlowSnapshot(
                grid, 100, start, targets, 5, mask, 1,
                out int cntW1, out bool retainedW1);

            DeterministicPathfindingPatch.InvalidateAllCachedData();
            var pW4 = DeterministicPathfindingPatch.TestPrewarmAndLookupFlowSnapshot(
                grid, 100, start, targets, 5, mask, 4,
                out int cntW4, out bool retainedW4);

            Assert.True(retainedW1);
            Assert.True(retainedW4);
            Assert.Equal(48, cntW1);
            Assert.Equal(48, cntW4);
            Assert.NotNull(pW1);
            Assert.Equal(pW1, pW4);
        }

        [Fact]
        public void FactionUnitSnapParams_ResetsPathAndAvoidsHalfNudgeAmplification()
        {
            TABCoopMod.Sync.CoopSessionManager.ComputeFactionUnitSnapParams(
                dist: 0.45f, moveSinceTickSq: 0.01f,
                out float dampStationary, out bool resetStationary, out bool zeroVelStationary);
            Assert.Equal(1.0f, dampStationary);
            Assert.True(resetStationary);
            Assert.False(zeroVelStationary);

            TABCoopMod.Sync.CoopSessionManager.ComputeFactionUnitSnapParams(
                dist: 0.65f, moveSinceTickSq: 0.50f,
                out float dampMoving, out bool resetMoving, out bool zeroVelMoving);
            Assert.Equal(0.85f, dampMoving);
            Assert.True(resetMoving);
            Assert.False(zeroVelMoving);

            TABCoopMod.Sync.CoopSessionManager.ComputeFactionUnitSnapParams(
                dist: 1.05f, moveSinceTickSq: 0.50f,
                out float dampHard, out bool resetHard, out bool zeroVelHard);
            Assert.Equal(1.0f, dampHard);
            Assert.True(resetHard);
            Assert.True(zeroVelHard);
        }

        [Fact]
        public void AsyncTeleport_ShiftsStuckAnchorsWithoutWipingDisplacement()
        {
            var anchor = new PointF(12.5f, 24.25f);
            bool shifted = TABCoopMod.Core.GameBridge.TryShiftAnchorPoint(anchor, -0.75f, 0.5f, out PointF moved);
            Assert.True(shifted);
            Assert.Equal(11.75f, moved.X, precision: 5);
            Assert.Equal(24.75f, moved.Y, precision: 5);

            // Displacement relative to pre-snap entity pos equals post-snap displacement (no false stuck-abort)
            var posBefore = new PointF(14.0f, 25.0f);
            var posAfter = new PointF(posBefore.X - 0.75f, posBefore.Y + 0.5f);
            Assert.Equal(posBefore.X - anchor.X, posAfter.X - moved.X, precision: 5);
            Assert.Equal(posBefore.Y - anchor.Y, posAfter.Y - moved.Y, precision: 5);

            // Sentinel / NaN / zero-snap anchors remain untouched
            Assert.False(TABCoopMod.Core.GameBridge.TryShiftAnchorPoint(PointF.Empty, 1.0f, 1.0f, out _));
            Assert.False(TABCoopMod.Core.GameBridge.TryShiftAnchorPoint(new PointF(float.NaN, 5f), 1.0f, 1.0f, out _));
            Assert.False(TABCoopMod.Core.GameBridge.TryShiftAnchorPoint(anchor, 0f, 0f, out _));
        }

        [Fact]
        public void PosRealignCooldown_BlocksRapidResnapAndHandlesTickSkew()
        {
            int cooldown = TABCoopMod.Sync.CoopSessionManager.PlayerUnitPosRealignCooldownTicks;
            Assert.True(cooldown >= 30);

            Assert.True(TABCoopMod.Sync.CoopSessionManager.IsElapsedWithinCooldown(1000, 1000, cooldown));
            Assert.True(TABCoopMod.Sync.CoopSessionManager.IsElapsedWithinCooldown(1000, 1000 + cooldown - 1, cooldown));
            Assert.False(TABCoopMod.Sync.CoopSessionManager.IsElapsedWithinCooldown(1000, 1000 + cooldown, cooldown));
            Assert.False(TABCoopMod.Sync.CoopSessionManager.IsElapsedWithinCooldown(1000, 995, cooldown));
        }

        [Fact]
        public void ClusteredPathfinding_RetriesExactOriginWhenClusterYieldsShortOrNullPath()
        {
            var p1 = new Point(11, 11);
            var clustered = new Point(10, 10);
            var p2 = new Point(80, 80);

            Assert.False(DeterministicPathfindingPatch.ShouldRetryUnclusteredOrigin(p1, p1, p2, null));
            Assert.True(DeterministicPathfindingPatch.ShouldRetryUnclusteredOrigin(p1, clustered, p2, null));
            Assert.True(DeterministicPathfindingPatch.ShouldRetryUnclusteredOrigin(p1, clustered, p2, new List<Point>()));
            Assert.True(DeterministicPathfindingPatch.ShouldRetryUnclusteredOrigin(p1, clustered, p2, new List<Point> { clustered }));
            Assert.True(DeterministicPathfindingPatch.ShouldRetryUnclusteredOrigin(p1, clustered, p2, new List<Point> { clustered, p1 }));
            Assert.False(DeterministicPathfindingPatch.ShouldRetryUnclusteredOrigin(p1, clustered, p2, new List<Point> { clustered, new Point(11, 11), p2 }));
            Assert.False(DeterministicPathfindingPatch.ShouldRetryUnclusteredOrigin(p1, clustered, p2, new List<Point> { clustered, p2 }));

            // Enclosed 4x4 room [8..11, 8..11] facing distant target (80,80) with nearPath=true:
            // retrying from exact unclustered p1=(11,11) must resolve [p1] (stopping cleanly on entity cell)
            // rather than leaving Path starting at clusteredP1 != p1.
            DeterministicPathfindingPatch.InvalidateAllCachedData();
            uint[,] grid = new uint[96, 96];
            for (int i = 7; i <= 12; i++)
            {
                grid[i, 7] = 1u;
                grid[i, 12] = 1u;
                grid[7, i] = 1u;
                grid[12, i] = 1u;
            }

            List<Point> resolved = DeterministicPathfindingPatch.TestResolveGridPathWithClusterFallback(
                grid, cellSize: 1, p1: p1, p2: p2, mask: 1u, nearPath: true, maxNodes: null, gridVer: 99123);

            Assert.NotNull(resolved);
            Assert.NotEmpty(resolved);
            Assert.Equal(p1, resolved[0]);
            Assert.Equal(p1, resolved[resolved.Count - 1]);
        }

        [Fact]
        public void DiagonalCornerPinch_BlocksShortcutOnlyWhenBothCardinalNeighborsBlocked()
        {
            Assert.True(EntityFree1uPathFastPatch.IsDiagonalCornerPinchBlocked(1, 1, cardXAvailable: false, cardYAvailable: false));
            Assert.True(EntityFree1uPathFastPatch.IsDiagonalCornerPinchBlocked(-1, 1, cardXAvailable: false, cardYAvailable: false));
            Assert.False(EntityFree1uPathFastPatch.IsDiagonalCornerPinchBlocked(1, 1, cardXAvailable: true, cardYAvailable: false));
            Assert.False(EntityFree1uPathFastPatch.IsDiagonalCornerPinchBlocked(1, 1, cardXAvailable: false, cardYAvailable: true));
            Assert.False(EntityFree1uPathFastPatch.IsDiagonalCornerPinchBlocked(1, 0, cardXAvailable: false, cardYAvailable: false));
            Assert.False(EntityFree1uPathFastPatch.IsDiagonalCornerPinchBlocked(2, 2, cardXAvailable: false, cardYAvailable: false));
        }

        [Fact]
        public void DeterministicSavePayload_RoundTripsDeferredRoamerMobilizations_V8()
        {
            var payload = new DeterministicSavePayload
            {
                IAIterationInt = 61200,
                PhysicsIteration = 24480u,
                PhysicsNUpdates = 24480u
            };
            payload.DeferredRoamerMobilizations.Add(new DeterministicSavePayload.DeferredRoamerState
            {
                DueTick = 61350,
                HardDeadlineTick = 62100,
                EntityId = 9001001UL
            });
            payload.DeferredRoamerMobilizations.Add(new DeterministicSavePayload.DeferredRoamerState
            {
                DueTick = 61800,
                HardDeadlineTick = 62100,
                EntityId = 9001002UL
            });

            byte[] wire = payload.SerializeToBytes();
            Assert.True(DeterministicSavePayload.TryDeserialize(wire, out var decoded));
            Assert.Equal(2, decoded.DeferredRoamerMobilizations.Count);
            Assert.Equal(61350, decoded.DeferredRoamerMobilizations[0].DueTick);
            Assert.Equal(62100, decoded.DeferredRoamerMobilizations[0].HardDeadlineTick);
            Assert.Equal(9001001UL, decoded.DeferredRoamerMobilizations[0].EntityId);
            Assert.Equal(61800, decoded.DeferredRoamerMobilizations[1].DueTick);
            Assert.Equal(62100, decoded.DeferredRoamerMobilizations[1].HardDeadlineTick);
            Assert.Equal(9001002UL, decoded.DeferredRoamerMobilizations[1].EntityId);

            var emptyPayload = new DeterministicSavePayload();
            byte[] emptyWire = emptyPayload.SerializeToBytes();
            Assert.True(DeterministicSavePayload.TryDeserialize(emptyWire, out var decodedEmpty));
            Assert.Empty(decodedEmpty.DeferredRoamerMobilizations);
        }

        [Fact]
        public void SwarmAlgorithmicOptManager_ImportExportDeferredMobilizations_SortsAndInvalidatesCleanly()
        {
            SwarmAlgorithmicOptManager.Invalidate();
            try
            {
                var input = new List<DeterministicSavePayload.DeferredRoamerState>
                {
                    new DeterministicSavePayload.DeferredRoamerState { DueTick = 500, HardDeadlineTick = 900, EntityId = 30UL },
                    new DeterministicSavePayload.DeferredRoamerState { DueTick = 100, HardDeadlineTick = 900, EntityId = 20UL },
                    new DeterministicSavePayload.DeferredRoamerState { DueTick = 100, HardDeadlineTick = 900, EntityId = 10UL },
                    new DeterministicSavePayload.DeferredRoamerState { DueTick = 100, HardDeadlineTick = 800, EntityId = 40UL },
                    new DeterministicSavePayload.DeferredRoamerState { DueTick = 200, HardDeadlineTick = 900, EntityId = 0UL }
                };

                SwarmAlgorithmicOptManager.ImportDeferredMobilizationsFromSave(input);
                Assert.Equal(4L, SwarmAlgorithmicOptManager.DiagRoamerStaggerPending);

                var exported = new List<DeterministicSavePayload.DeferredRoamerState>();
                SwarmAlgorithmicOptManager.ExportDeferredMobilizationsForSave(exported);
                Assert.Equal(4, exported.Count);
                Assert.Equal(10UL, exported[0].EntityId);
                Assert.Equal(20UL, exported[1].EntityId);
                Assert.Equal(40UL, exported[2].EntityId);
                Assert.Equal(800, exported[2].HardDeadlineTick);
                Assert.Equal(30UL, exported[3].EntityId);

                SwarmAlgorithmicOptManager.Invalidate();
                Assert.Equal(0L, SwarmAlgorithmicOptManager.DiagRoamerStaggerPending);

                exported.Clear();
                SwarmAlgorithmicOptManager.ExportDeferredMobilizationsForSave(exported);
                Assert.Empty(exported);
            }
            finally
            {
                SwarmAlgorithmicOptManager.Invalidate();
            }
        }

        private sealed class FakeInteractiveClosureOwner : DXVision.DXEntity
        {
            public FakeInteractiveClosureOwner(ulong id)
            {
                ID = id;
            }
        }

        [Fact]
        public void DXHelperTaskExecuteOnlyAfterTime_ThrottlesDeterministicallyBySimTimeAndEntity()
        {
            DXHelperTaskExecuteOnlyAfterTimePatch.ResetCache();
            try
            {
                var entA = new FakeInteractiveClosureOwner(1001UL);
                var entB = new FakeInteractiveClosureOwner(1002UL);
                int countA = 0;
                int countB = 0;

                // Two distinct entities sharing identical closure MethodInfo must not block each other.
                Action makeClosure(FakeInteractiveClosureOwner owner, Action onRun) => () =>
                {
                    if (owner.ID != 0UL) onRun();
                };

                Action actA = makeClosure(entA, () => countA++);
                Action actB = makeClosure(entB, () => countB++);

                Assert.Equal(actA.Method, actB.Method);
                Assert.Equal(1001UL, DXHelperTaskExecuteOnlyAfterTimePatch.ResolveDeterministicTargetEntityId(actA.Target));
                Assert.Equal(1002UL, DXHelperTaskExecuteOnlyAfterTimePatch.ResolveDeterministicTargetEntityId(actB.Target));

                Assert.True(DXHelperTaskExecuteOnlyAfterTimePatch.ShouldExecuteAndRecordDeterministic(actA, 500, 1000));
                Assert.True(DXHelperTaskExecuteOnlyAfterTimePatch.ShouldExecuteAndRecordDeterministic(actB, 500, 1033));

                // Same entity within <= 500ms sim time is throttled; past 500ms executes again.
                Assert.False(DXHelperTaskExecuteOnlyAfterTimePatch.ShouldExecuteAndRecordDeterministic(actA, 500, 1500));
                Assert.True(DXHelperTaskExecuteOnlyAfterTimePatch.ShouldExecuteAndRecordDeterministic(actA, 500, 1501));

                // Sim time going backwards (e.g. new level / snapshot reload) or ResetCache() clears block.
                Assert.True(DXHelperTaskExecuteOnlyAfterTimePatch.ShouldExecuteAndRecordDeterministic(actA, 500, 100));
                Assert.False(DXHelperTaskExecuteOnlyAfterTimePatch.ShouldExecuteAndRecordDeterministic(actA, 500, 300));
                DXHelperTaskExecuteOnlyAfterTimePatch.ResetCache();
                Assert.True(DXHelperTaskExecuteOnlyAfterTimePatch.ShouldExecuteAndRecordDeterministic(actA, 500, 300));

                Assert.Equal(0, countA + countB);
            }
            finally
            {
                DXHelperTaskExecuteOnlyAfterTimePatch.ResetCache();
            }
        }

        [Fact]
        public void DormantMaskOps_MidMatchRebuildRestoresOrigMask_AndQueueCoalescesLatestIntent()
        {
            const BindingFlags StaticNonPub = BindingFlags.NonPublic | BindingFlags.Static;
            MethodInfo mStage = typeof(ZombieSimulationLodManager).GetMethod("StageDormantBodyMaskOp", StaticNonPub);
            MethodInfo mClear = typeof(ZombieSimulationLodManager).GetMethod("ClearDormantBucketsOnReset", StaticNonPub);
            FieldInfo fQueue = typeof(ZombieSimulationLodManager).GetField("_pendingDormantMaskQueue", StaticNonPub);
            FieldInfo fDesired = typeof(ZombieSimulationLodManager).GetField("_stagedDormantMaskDesired", StaticNonPub);
            FieldInfo fStripped = typeof(ZombieSimulationLodManager).GetField("_dormantParkedBodies", StaticNonPub);
            Type tState = typeof(ZombieSimulationLodManager).GetNestedType("DormantParkedState", BindingFlags.NonPublic);

            Assert.NotNull(mStage);
            Assert.NotNull(mClear);
            Assert.NotNull(fQueue);
            Assert.NotNull(fDesired);
            Assert.NotNull(fStripped);
            Assert.NotNull(tState);

            mClear.Invoke(null, new object[] { false });
            try
            {
                var ent = new FakeInteractiveClosureOwner(90001UL);
                var queue = (IList<DXVision.DXEntity>)fQueue.GetValue(null);
                var desired = (IDictionary<DXVision.DXEntity, bool>)fDesired.GetValue(null);
                var stripped = (System.Collections.IDictionary)fStripped.GetValue(null);

                // Park -> Wake -> Park in the same frame before physics drain must coalesce to 1 entry with desired=true.
                mStage.Invoke(null, new object[] { ent, true });
                mStage.Invoke(null, new object[] { ent, false });
                mStage.Invoke(null, new object[] { ent, true });

                Assert.Single(queue);
                Assert.True(desired.TryGetValue(ent, out bool want) && want);

                // Mid-match rebuild on the same live level (restoreLiveMasks: true) must keep OrigMask/State and queue a restore op.
                object stBox = Activator.CreateInstance(tState);
                tState.GetField("OrigMask").SetValue(stBox, 0x1Fu);
                tState.GetField("RawIdx").SetValue(stBox, -1);
                stripped[ent] = stBox;
                mClear.Invoke(null, new object[] { true });

                Assert.True(stripped.Contains(ent));
                Assert.True(desired.TryGetValue(ent, out bool wantRestore) && !wantRestore);
                Assert.Single(queue);
                Assert.True(ZombieSimulationLodManager.HasPendingDormantMaskOps);

                // Full reset (restoreLiveMasks: false) clears all tracking cleanly.
                mClear.Invoke(null, new object[] { false });
                Assert.Empty(stripped);
                Assert.Empty(desired);
                Assert.Empty(queue);
                Assert.False(ZombieSimulationLodManager.HasPendingDormantMaskOps);
            }
            finally
            {
                mClear.Invoke(null, new object[] { false });
            }
        }

        [Fact]
        public void RawIdxCollisionProof_DormancyBucketsAndKinematicArrayResistDuplicateEntityIndex()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            const BindingFlags StaticNonPub = BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags InstAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            FieldInfo fIndex = typeof(DXVision.DXEntity).GetField("_Index", InstAll);
            Assert.NotNull(fIndex);

            MethodInfo mParkBucket = typeof(ZombieSimulationLodManager).GetMethod("ParkIntoDormantBucket", StaticNonPub);
            MethodInfo mStampDorm = typeof(ZombieSimulationLodManager).GetMethod("StampDormancyRawIdx", StaticNonPub);
            MethodInfo mClearBuckets = typeof(ZombieSimulationLodManager).GetMethod("ClearDormantBucketsOnReset", StaticNonPub);
            FieldInfo fDormIds = typeof(ZombieSimulationLodManager).GetField("_entityDormantIdByRawIdx", StaticNonPub);
            FieldInfo fDormTicks = typeof(ZombieSimulationLodManager).GetField("_entityDormantSimTick", StaticNonPub);

            SwarmAlgorithmicOptManager.EnsureInitialized();
            MethodInfo mRegKin = typeof(SwarmAlgorithmicOptManager).GetMethod("RegisterParkedRawIdxOnPhysicsThread", StaticNonPub);
            MethodInfo mUnregKin = typeof(SwarmAlgorithmicOptManager).GetMethod("UnregisterParkedRawIdxOnPhysicsThread", StaticNonPub);
            Type tParkedBody = typeof(SwarmAlgorithmicOptManager).GetNestedType("ParkedKinematicBody", BindingFlags.NonPublic);
            FieldInfo fKinByEnt = typeof(SwarmAlgorithmicOptManager).GetField("_kinematicByEntity", StaticNonPub);
            FieldInfo fKinCount = typeof(SwarmAlgorithmicOptManager).GetField("_kinematicCount", StaticNonPub);
            FieldInfo fParkedIds = typeof(SwarmAlgorithmicOptManager).GetField("_parkedEntityIdByRawIdx", StaticNonPub);

            Assert.NotNull(mParkBucket);
            Assert.NotNull(mStampDorm);
            Assert.NotNull(mClearBuckets);
            Assert.NotNull(mRegKin);
            Assert.NotNull(mUnregKin);
            Assert.NotNull(tParkedBody);
            Assert.NotNull(fKinByEnt);
            Assert.NotNull(fKinCount);
            Assert.NotNull(fParkedIds);

            mClearBuckets.Invoke(null, new object[] { false });
            SwarmAlgorithmicOptManager.Invalidate();
            try
            {
                var entA = new FakeInteractiveClosureOwner(1001UL);
                var entB = new FakeInteractiveClosureOwner(2002UL);
                var entC = new FakeInteractiveClosureOwner(3003UL);
                fIndex.SetValue(entA, 42);
                fIndex.SetValue(entB, 42);
                fIndex.SetValue(entC, 42);

                // 1. Dormancy bucket & Phys1 ID verification under colliding _Index=42.
                mParkBucket.Invoke(null, new object[] { entA, -1, 42, 12 });
                Assert.True(ZombieSimulationLodManager.IsEntityInDormantBucket(entA));
                Assert.False(ZombieSimulationLodManager.IsEntityInDormantBucket(entB));
                Assert.Equal(1, ZombieSimulationLodManager.DormantBucketedCount);

                var dormIds = (ulong[])fDormIds.GetValue(null);
                var dormTicks = (int[])fDormTicks.GetValue(null);
                Assert.Equal(1001UL, dormIds[42]);
                Assert.Equal(int.MaxValue, dormTicks[42]);

                // Even after DXGame.RemoveEntityFromList sets entA._Index = -1, removal cleans up by LastRawIdx.
                fIndex.SetValue(entA, -1);
                ZombieSimulationLodManager.RemoveFromDormantBucket(entA);
                Assert.False(ZombieSimulationLodManager.IsEntityInDormantBucket(entA));
                Assert.Equal(0, ZombieSimulationLodManager.DormantBucketedCount);
                Assert.Equal(0UL, dormIds[42]);
                Assert.Equal(0, dormTicks[42]);

                // 2. M6 kinematic parked rawIdx mirror handles multi-occupant _Index=42 collisions cleanly.
                fIndex.SetValue(entA, 42);
                var kinDict = (System.Collections.IDictionary)fKinByEnt.GetValue(null);

                int rawA = (int)mRegKin.Invoke(null, new object[] { entA });
                kinDict[entA] = Activator.CreateInstance(tParkedBody);
                fKinCount.SetValue(null, kinDict.Count);
                Assert.True(SwarmAlgorithmicOptManager.IsKinematicBodyParked(entA));
                Assert.False(SwarmAlgorithmicOptManager.IsKinematicBodyParked(entB));

                // Second colliding occupant triggers MultiOccupantSentinel without breaking lookup for A, B, or non-parked C.
                int rawB = (int)mRegKin.Invoke(null, new object[] { entB });
                kinDict[entB] = Activator.CreateInstance(tParkedBody);
                fKinCount.SetValue(null, kinDict.Count);
                Assert.True(SwarmAlgorithmicOptManager.IsKinematicBodyParked(entA));
                Assert.True(SwarmAlgorithmicOptManager.IsKinematicBodyParked(entB));
                Assert.False(SwarmAlgorithmicOptManager.IsKinematicBodyParked(entC));

                // Unpark A after A._Index became -1: sentinel must remain for B until B unparks too.
                fIndex.SetValue(entA, -1);
                kinDict.Remove(entA);
                fKinCount.SetValue(null, kinDict.Count);
                mUnregKin.Invoke(null, new object[] { entA, rawA });
                Assert.False(SwarmAlgorithmicOptManager.IsKinematicBodyParked(entA));
                Assert.True(SwarmAlgorithmicOptManager.IsKinematicBodyParked(entB));
                Assert.False(SwarmAlgorithmicOptManager.IsKinematicBodyParked(entC));

                kinDict.Remove(entB);
                fKinCount.SetValue(null, kinDict.Count);
                mUnregKin.Invoke(null, new object[] { entB, rawB });
                var parkedIds = (IntPtr[])fParkedIds.GetValue(null);
                Assert.Equal(IntPtr.Zero, parkedIds[42]);
            }
            finally
            {
                mClearBuckets.Invoke(null, new object[] { false });
                SwarmAlgorithmicOptManager.Invalidate();
            }
        }

        private abstract class MutationProbeComponent : DXComponent
        {
            private readonly Action<MutationProbeComponent> _onSceneRemoved;

            protected MutationProbeComponent(Action<MutationProbeComponent> onSceneRemoved)
            {
                _onSceneRemoved = onSceneRemoved;
            }

            protected override void OnSceneRemoved()
            {
                _onSceneRemoved?.Invoke(this);
            }
        }

        private sealed class ProbeComp<TTag> : MutationProbeComponent
        {
            public ProbeComp(Action<MutationProbeComponent> onSceneRemoved) : base(onSceneRemoved) { }
        }

        private sealed class DummyDXGame : DXGame
        {
            protected override void OnLoad() { }
        }

        private struct Tag01 { }
        private struct Tag02 { }
        private struct Tag03 { }
        private struct Tag04 { }
        private struct Tag05 { }
        private struct Tag06 { }
        private struct Tag07 { }
        private struct Tag08 { }
        private struct Tag09 { }
        private struct Tag10 { }
        private struct Tag11 { }
        private struct Tag12 { }
        private struct Tag13 { }
        private struct Tag14 { }
        private struct Tag15 { }
        private struct Tag16 { }
        private struct Tag17 { }
        private struct Tag18 { }
        private struct TagExtra { }

        [Fact]
        public void DXEntitySceneChangedMutationSafePatch_TranspilesAndDispatchesAcrossMutationAndSort()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            MethodBase target = DXEntitySceneChangedMutationSafePatch.TargetMethod();
            Assert.NotNull(target);

            // 1. Verify the Transpiler replaces both raw _Components loops cleanly and Harmony compiles valid IL.
            var orig = PatchProcessor.GetOriginalInstructions(target);
            var transpiled = new List<CodeInstruction>(DXEntitySceneChangedMutationSafePatch.Transpiler(orig));
            int dispatchCalls = 0;
            MethodInfo mCompSceneChanged = AccessTools.DeclaredMethod(typeof(DXComponent), "SceneChanged", new[] { typeof(DXScene) });
            for (int i = 0; i < transpiled.Count; i++)
            {
                if (transpiled[i].opcode == OpCodes.Call &&
                    transpiled[i].operand is MethodInfo mi &&
                    mi.Name == nameof(DXEntitySceneChangedMutationSafePatch.DispatchComponentsSceneChanged))
                {
                    dispatchCalls++;
                }
                Assert.False(Equals(transpiled[i].operand, mCompSceneChanged),
                    "DXEntity.SceneChanged should no longer directly invoke DXComponent.SceneChanged in raw index loops.");
            }
            Assert.Equal(2, dispatchCalls);

            string harmonyId = "TABCoopMod.Tests.DXEntitySceneChanged." + Guid.NewGuid().ToString("N");
            var harmony = new Harmony(harmonyId);
            try
            {
                harmony.CreateClassProcessor(typeof(DXEntitySceneChangedMutationSafePatch)).Patch();
                RuntimeHelpers.PrepareMethod(target.MethodHandle);
            }
            finally
            {
                harmony.UnpatchAll(harmonyId);
            }

            // 2. RemoveComponent mid-loop must neither skip the shifted neighbor nor throw NRE when _Components becomes null,
            //    and a component removed before its turn must be skipped cleanly.
            DXGame prevGame = DXGame.Current;
            DXGame.Current = (DXGame)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(DummyDXGame));
            try
            {
                var entRemove = new FakeInteractiveClosureOwner(9001UL);
                var firedRemove = new List<string>();
                MutationProbeComponent compB = null;
                MutationProbeComponent compD = null;
                var compA = new ProbeComp<Tag01>(self =>
                {
                    firedRemove.Add("A");
                    entRemove.RemoveComponent(self);      // Shifts B..D left
                    entRemove.RemoveComponent(compD);     // Detached before reaching D
                });
                compB = new ProbeComp<Tag02>(self =>
                {
                    firedRemove.Add("B");
                    entRemove.RemoveComponent(self);      // Leaves only C
                });
                var compC = new ProbeComp<Tag03>(self =>
                {
                    firedRemove.Add("C");
                    entRemove.RemoveComponent(self);      // Empties and nulls DXEntity._Components mid-loop
                });
                compD = new ProbeComp<Tag04>(_ => firedRemove.Add("D"));

                entRemove.AddComponent(compA);
                entRemove.AddComponent(compB);
                entRemove.AddComponent(compC);
                entRemove.AddComponent(compD);

                DXEntitySceneChangedMutationSafePatch.DispatchComponentsSceneChanged(entRemove, null);
                Assert.Equal(new[] { "A", "B", "C" }, firedRemove);

                // 3. AddComponent (>16 Order=0 components -> List.Sort unstable Quicksort) + reentrant dispatch on nested entity.
                var entSort = new FakeInteractiveClosureOwner(9002UL);
                var entInner = new FakeInteractiveClosureOwner(9003UL);
                var firedSort = new List<int>();
                var firedInner = new List<string>();
                int extraCalls = 0;

                entInner.AddComponent(new ProbeComp<Tag01>(_ => firedInner.Add("Inner1")));
                entInner.AddComponent(new ProbeComp<Tag02>(_ => firedInner.Add("Inner2")));

                entSort.AddComponent(new ProbeComp<Tag01>(_ =>
                {
                    firedSort.Add(1);
                    // Crosses the .NET 4.6 IntrospectiveSort threshold (16 -> 17+) mid-dispatch,
                    // triggering unstable Quicksort across equal Order=0 components.
                    entSort.AddComponent(new ProbeComp<Tag17>(_ => extraCalls++));
                    entSort.AddComponent(new ProbeComp<Tag18>(_ => extraCalls++));
                    entSort.AddComponent(new ProbeComp<TagExtra>(_ => extraCalls++));
                    DXEntitySceneChangedMutationSafePatch.DispatchComponentsSceneChanged(entInner, null);
                }));
                entSort.AddComponent(new ProbeComp<Tag02>(_ => firedSort.Add(2)));
                entSort.AddComponent(new ProbeComp<Tag03>(_ => firedSort.Add(3)));
                entSort.AddComponent(new ProbeComp<Tag04>(_ => firedSort.Add(4)));
                entSort.AddComponent(new ProbeComp<Tag05>(_ => firedSort.Add(5)));
                entSort.AddComponent(new ProbeComp<Tag06>(_ => firedSort.Add(6)));
                entSort.AddComponent(new ProbeComp<Tag07>(_ => firedSort.Add(7)));
                entSort.AddComponent(new ProbeComp<Tag08>(_ => firedSort.Add(8)));
                entSort.AddComponent(new ProbeComp<Tag09>(_ => firedSort.Add(9)));
                entSort.AddComponent(new ProbeComp<Tag10>(_ => firedSort.Add(10)));
                entSort.AddComponent(new ProbeComp<Tag11>(_ => firedSort.Add(11)));
                entSort.AddComponent(new ProbeComp<Tag12>(_ => firedSort.Add(12)));
                entSort.AddComponent(new ProbeComp<Tag13>(_ => firedSort.Add(13)));
                entSort.AddComponent(new ProbeComp<Tag14>(_ => firedSort.Add(14)));
                entSort.AddComponent(new ProbeComp<Tag15>(_ => firedSort.Add(15)));
                entSort.AddComponent(new ProbeComp<Tag16>(_ => firedSort.Add(16)));

                DXEntitySceneChangedMutationSafePatch.DispatchComponentsSceneChanged(entSort, null);
                Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 }, firedSort);
                Assert.Equal(new[] { "Inner1", "Inner2" }, firedInner);
                Assert.Equal(0, extraCalls);
            }
            finally
            {
                DXGame.Current = prevGame;
            }
        }

        [Fact]
        public void Patch_CResourceGenerator_UpdateSceneObject_Guard_BlocksNullSelectableCrash()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            MethodBase target = Patch_CResourceGenerator_UpdateSceneObject_Guard.TargetMethod();
            Assert.NotNull(target);
            Assert.Empty(target.GetParameters());
            Assert.Equal(GameBridge.TypeCResourceGenerator, target.DeclaringType);
            Assert.True(Patch_CResourceGenerator_UpdateSceneObject_Guard.EnsureBound(GameBridge.TypeCResourceGenerator));

            var owner = new FakeInteractiveClosureOwner(9004UL);
            var resGen = (DXComponent)Activator.CreateInstance(GameBridge.TypeCResourceGenerator, nonPublic: true);
            owner.AddComponent(resGen);

            // Direct Prefix check when CSelectable / OEntityMeter / GenerationIntervalMs are uninitialized
            bool allowOriginal = Patch_CResourceGenerator_UpdateSceneObject_Guard.Prefix(resGen);
            Assert.False(allowOriginal);

            // Live Harmony patch check: invoking the UpdateSceneObject handler directly must not throw NRE
            string harmonyId = "TABCoopMod.Tests.ResGenGuard." + Guid.NewGuid().ToString("N");
            var harmony = new Harmony(harmonyId);
            try
            {
                harmony.CreateClassProcessor(typeof(Patch_CResourceGenerator_UpdateSceneObject_Guard)).Patch();
                RuntimeHelpers.PrepareMethod(target.MethodHandle);

                Exception ex = Record.Exception(() => target.Invoke(resGen, null));
                Assert.Null(ex);
            }
            finally
            {
                harmony.UnpatchAll(harmonyId);
            }
        }

        [Fact]
        public void M6StagedDesiredRawIdx_ResistsDuplicateEntityIndexBit63AndClearedPoolIndex()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            const BindingFlags StaticNonPub = BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags InstAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            FieldInfo fIndex = typeof(DXVision.DXEntity).GetField("_Index", InstAll);
            Assert.NotNull(fIndex);

            SwarmAlgorithmicOptManager.EnsureInitialized();
            MethodInfo mTryFastDesired = typeof(SwarmAlgorithmicOptManager).GetMethod("TryReadFastDesiredPark", StaticNonPub);
            MethodInfo mRegDesired = typeof(SwarmAlgorithmicOptManager).GetMethod("RegisterStagedDesiredRawIdxLocked", StaticNonPub);
            MethodInfo mUnregDesired = typeof(SwarmAlgorithmicOptManager).GetMethod("UnregisterStagedDesiredRawIdxLocked", StaticNonPub);
            FieldInfo fStagedIds = typeof(SwarmAlgorithmicOptManager).GetField("_stagedDesiredIdByRawIdx", StaticNonPub);
            FieldInfo fStagedOccupants = typeof(SwarmAlgorithmicOptManager).GetField("_stagedDesiredRawIdxOccupants", StaticNonPub);
            FieldInfo fMultiSentinel = typeof(SwarmAlgorithmicOptManager).GetField("MultiOccupantSentinel", StaticNonPub);

            Assert.NotNull(mTryFastDesired);
            Assert.NotNull(mRegDesired);
            Assert.NotNull(mUnregDesired);
            Assert.NotNull(fStagedIds);
            Assert.NotNull(fStagedOccupants);
            Assert.NotNull(fMultiSentinel);

            IntPtr sentinel = (IntPtr)fMultiSentinel.GetValue(null);
            SwarmAlgorithmicOptManager.Invalidate();
            try
            {
                var entA = new FakeInteractiveClosureOwner(1001UL);
                var entB = new FakeInteractiveClosureOwner(2002UL);
                var entC = new FakeInteractiveClosureOwner(3003UL);
                var entBit63 = new FakeInteractiveClosureOwner(0x8000000000000001UL);
                fIndex.SetValue(entA, 42);
                fIndex.SetValue(entB, 42);
                fIndex.SetValue(entC, 42);
                fIndex.SetValue(entBit63, 42);

                int rawA = (int)mRegDesired.Invoke(null, new object[] { entA, 42 });
                Assert.Equal(42, rawA);

                object[] argsA = { entA, 42, false };
                Assert.True((bool)mTryFastDesired.Invoke(null, argsA));
                Assert.True((bool)argsA[2]);

                // Non-parked entity B colliding on _Index=42 reads desired=false without clobbering A.
                object[] argsB = { entB, 42, false };
                Assert.True((bool)mTryFastDesired.Invoke(null, argsB));
                Assert.False((bool)argsB[2]);

                // Bit-63 local UI/VFX entity must be ignored by M6 staging and fast checks.
                Assert.Equal(-1, (int)mRegDesired.Invoke(null, new object[] { entBit63, 42 }));
                object[] argsBit63 = { entBit63, 42, false };
                Assert.False((bool)mTryFastDesired.Invoke(null, argsBit63));
                Assert.False(SwarmAlgorithmicOptManager.NeedsKinematicEligibilityUpdate(entBit63, 42, 0, 0, false, true));

                // Second staged occupant on _Index=42 triggers MultiOccupantSentinel so fast path falls back to lock/dict.
                int rawB = (int)mRegDesired.Invoke(null, new object[] { entB, 42 });
                Assert.Equal(42, rawB);
                var ids = (IntPtr[])fStagedIds.GetValue(null);
                Assert.Equal(sentinel, ids[42]);
                Assert.False((bool)mTryFastDesired.Invoke(null, new object[] { entA, 42, false }));
                Assert.False((bool)mTryFastDesired.Invoke(null, new object[] { entB, 42, false }));
                Assert.False((bool)mTryFastDesired.Invoke(null, new object[] { entC, 42, false }));

                // Simulate OnPoolFree clearing entA._Index = -1: unregistering via cached rawIdx preserves sentinel for entB.
                fIndex.SetValue(entA, -1);
                mUnregDesired.Invoke(null, new object[] { entA, rawA });
                Assert.Equal(sentinel, ids[42]);

                mUnregDesired.Invoke(null, new object[] { entB, rawB });
                Assert.Equal(IntPtr.Zero, ids[42]);
                var occ = (System.Collections.IDictionary)fStagedOccupants.GetValue(null);
                Assert.Empty(occ);
            }
            finally
            {
                SwarmAlgorithmicOptManager.Invalidate();
            }
        }

        [Fact]
        public void ZombieMidpointCanceller_CollidedOverflowCompactsDeterministicallyInsteadOfDroppingAll()
        {
            const BindingFlags StaticNonPub = BindingFlags.NonPublic | BindingFlags.Static;
            FieldInfo fWorkerCollided = typeof(ZombieMidpointCanceller).GetField("_workerHostCollided", StaticNonPub);
            FieldInfo fMergedCollided = typeof(ZombieMidpointCanceller).GetField("_mergedHostCollided", StaticNonPub);
            FieldInfo fMaxCollided = typeof(ZombieMidpointCanceller).GetField("MaxExactCollidedBodiesPerStep", StaticNonPub);

            Assert.NotNull(fWorkerCollided);
            Assert.NotNull(fMergedCollided);
            Assert.NotNull(fMaxCollided);

            int maxCap = (int)fMaxCollided.GetValue(null);
            Assert.Equal(384, maxCap);

            Type entryType = typeof(ZombieMidpointCanceller).GetNestedType("HostCollidedPosEntry", BindingFlags.NonPublic);
            FieldInfo fEid = entryType.GetField("EntityId");
            FieldInfo fQx = entryType.GetField("QuantizedX");
            FieldInfo fQy = entryType.GetField("QuantizedY");
            FieldInfo fPrio = entryType.GetField("Priority");
            Assert.NotNull(entryType);
            Assert.NotNull(fPrio);

            ZombieMidpointCanceller.Reset();
            try
            {
                var workerArr = (System.Collections.IList[])fWorkerCollided.GetValue(null);
                // Populate 600 collided entries across 2 workers (> MaxExactCollidedBodiesPerStep=384),
                // including 32 high-priority Harpy/Boss entries (Priority=2) that must ALL survive compaction.
                var expectedHighPrioIds = new HashSet<ulong>();
                for (int i = 0; i < 600; i++)
                {
                    ulong id = (ulong)(3000 - i);
                    byte prio = (i < 32) ? (byte)2 : ((i < 64) ? (byte)1 : (byte)0);
                    if (prio == 2) expectedHighPrioIds.Add(id);

                    object e = Activator.CreateInstance(entryType);
                    fEid.SetValue(e, id);
                    fQx.SetValue(e, (uint)(10000 + i));
                    fQy.SetValue(e, (uint)(20000 + i));
                    fPrio.SetValue(e, prio);
                    workerArr[i & 1].Add(e);
                }

                ZombieMidpointCanceller.FinishHostPhysicsStep(simTick: 777, scaleInt: 1024, workerCount: 2);

                int totalEmittedBodies = 0;
                int pktCount = 0;
                var emittedIds = new HashSet<ulong>();
                while (ZombieMidpointCanceller.TryDequeueHostOutgoingPacket(out byte[] pkt))
                {
                    pktCount++;
                    using (var ms = new System.IO.MemoryStream(pkt))
                    using (var br = new System.IO.BinaryReader(ms))
                    {
                        int tick = br.ReadInt32();
                        ushort flagsAndScale = br.ReadUInt16();
                        ushort count = br.ReadUInt16();
                        Assert.Equal(777, tick);
                        Assert.True((flagsAndScale & 0x8000) != 0);
                        ulong prevId = 0UL;
                        for (int k = 0; k < count; k++)
                        {
                            ulong id = prevId + TABCoopMod.Commands.NetCommand.ReadVarUInt64(br);
                            br.ReadUInt32();
                            br.ReadByte();
                            prevId = id;
                            emittedIds.Add(id);
                        }
                        totalEmittedBodies += count;
                    }
                }

                Assert.InRange(pktCount, 2, 4);
                Assert.Equal(maxCap, totalEmittedBodies);
                foreach (ulong highId in expectedHighPrioIds)
                    Assert.Contains(highId, emittedIds);
                Assert.Empty((System.Collections.IList)fMergedCollided.GetValue(null));
            }
            finally
            {
                ZombieMidpointCanceller.Reset();
            }
        }

        [Fact]
        public void SwarmOptM3AndM6_ColdStartClassificationAndHarpyExclusion_WorkDeterministically()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            // Verify M3 standard-zombie classification initializes metadata on cold call instead of poisoning cache with false.
            Type tWeak = GameBridge.GameAssembly.GetType("ZX.Entities.ZombieWeakA");
            Type tHarpy = GameBridge.TypeZombieHarpy ?? GameBridge.GameAssembly.GetType(ObfuscatedSymbols.Type_ZombieHarpy);
            Assert.NotNull(tWeak);
            Assert.NotNull(tHarpy);

            Assert.True(SwarmAlgorithmicOptManager.IsStandardZombieUpdateType(tWeak));
            Assert.True(SwarmAlgorithmicOptManager.IsJumpCapableZombieType(tHarpy));
            Assert.False(SwarmAlgorithmicOptManager.IsJumpCapableZombieType(tWeak));
        }

        [Fact]
        public void ComputeMayorAndBonusStateHashCore_OrderIndependentAndSensitiveToMayorAndBonusDrift()
        {
            var mayorsA = new[] { new KeyValuePair<string, int>("Mayor_A", 4), new KeyValuePair<string, int>("Mayor_B", 11) };
            var mayorsB = new[] { new KeyValuePair<string, int>("Mayor_A", 4), new KeyValuePair<string, int>("Mayor_B", 12) };
            var mayorsC = new[] { new KeyValuePair<string, int>("Mayor_A", 4), new KeyValuePair<string, int>("Mayor_C", 11) };

            var bonusOrder1 = new Dictionary<ulong, int>
            {
                [1001UL] = 2,
                [2005UL] = 1,
                [9999UL] = 0
            };
            var bonusOrder2 = new Dictionary<ulong, int>
            {
                [2005UL] = 1,
                [1001UL] = 2
            };
            var bonusSpent = new Dictionary<ulong, int>
            {
                [1001UL] = 1,
                [2005UL] = 1
            };

            ulong h1 = TABCoopMod.Core.GameBridge.ComputeMayorAndBonusStateHashCore(mayorsA, bonusOrder1);
            ulong h2 = TABCoopMod.Core.GameBridge.ComputeMayorAndBonusStateHashCore(mayorsA, bonusOrder2);
            Assert.Equal(h1, h2);
            Assert.NotEqual(0UL, h1);

            Assert.NotEqual(h1, TABCoopMod.Core.GameBridge.ComputeMayorAndBonusStateHashCore(mayorsB, bonusOrder1));
            Assert.NotEqual(h1, TABCoopMod.Core.GameBridge.ComputeMayorAndBonusStateHashCore(mayorsC, bonusOrder1));
            Assert.NotEqual(h1, TABCoopMod.Core.GameBridge.ComputeMayorAndBonusStateHashCore(mayorsA, bonusSpent));
            Assert.NotEqual(h1, TABCoopMod.Core.GameBridge.ComputeMayorAndBonusStateHashCore(mayorsA, null));
        }

        [Fact]
        public void MultiWaveSwarm_InfectedOrExiledBase_KeepsDispatchPlanUnchanged_AndRedirectsZombiesToHealthyBases()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            const BindingFlags StaticAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            var fExiled = typeof(TABCoopMod.Sync.FactionOwnershipTracker).GetField("_exiledPlayers", StaticAll);
            var fCcCells = typeof(TABCoopMod.Sync.FactionOwnershipTracker).GetField("_lastKnownCcCells", StaticAll);
            var fSlots = typeof(TABCoopMod.Sync.FactionOwnershipTracker).GetField("_slotBindings", StaticAll);
            Assert.NotNull(fExiled);
            Assert.NotNull(fCcCells);
            Assert.NotNull(fSlots);

            TABCoopMod.Sync.FactionOwnershipTracker.Reset();
            try
            {
                // 1. 3P baseline: P1(100,100), P2(310,120), P3(180,320)
                TABCoopMod.Sync.FactionOwnershipTracker.SetGeneratedMapMetadata(
                    TABCoopMod.Sync.MultiFactionSpawnMode.Separated,
                    TABCoopMod.Sync.MutationTendency.Balanced,
                    mapSeed: 20261215,
                    archonPlayerCount: 3);
                TABCoopMod.Sync.FactionOwnershipTracker.SetOwner(101UL, 1);
                TABCoopMod.Sync.FactionOwnershipTracker.SetOwner(102UL, 2);
                TABCoopMod.Sync.FactionOwnershipTracker.SetOwner(103UL, 3);

                var ccCells = (System.Collections.Generic.Dictionary<byte, Point>)fCcCells.GetValue(null);
                ccCells[1] = new Point(100, 100);
                ccCells[2] = new Point(310, 120);
                ccCells[3] = new Point(180, 320);

                var edgeGensByDir = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["N"] = new object(),
                    ["E"] = new object(),
                    ["S"] = new object(),
                    ["W"] = new object()
                };

                var baselineSlots = MultiWaveSwarmContext.CollectSwarmPlayerSlots(out byte baseMask);
                Assert.Equal(new byte[] { 1, 2, 3 }, baselineSlots);
                Assert.Equal((byte)((1 << 1) | (1 << 2) | (1 << 3)), baseMask);

                var baselineWaves = new List<(string Edges, string Pids, int Merge)>();
                for (int w = 0; w < 10; w++)
                {
                    var p = MultiWaveSwarmContext.BuildDispatchPlan(5001, w, false, baselineSlots, edgeGensByDir, 416, out _);
                    baselineWaves.Add((string.Join(",", p.EdgeDirs), string.Join(",", p.TargetPids), p.MergeFactor));
                }

                // 2. Simulate P2 base infected / exiled and verify v6 serialization roundtrip preserves slots & CC anchors
                var exiled = (HashSet<byte>)fExiled.GetValue(null);
                exiled.Add(2);
                TABCoopMod.Sync.FactionOwnershipTracker.RemoveEntity(102UL);

                byte[] wire = TABCoopMod.Sync.FactionOwnershipTracker.SerializeToBytes();
                TABCoopMod.Sync.FactionOwnershipTracker.Reset();
                Assert.True(TABCoopMod.Sync.FactionOwnershipTracker.DeserializeFromBytes(wire));

                var afterSlots = MultiWaveSwarmContext.CollectSwarmPlayerSlots(out byte afterMask);
                Assert.Equal(baselineSlots, afterSlots);
                Assert.Equal(baseMask, afterMask);

                Assert.True(TABCoopMod.Sync.FactionOwnershipTracker.TryGetSwarmAnchorCellForPlayer(2, out Point p2Cell));
                Assert.Equal(new Point(310, 120), p2Cell);

                for (int w = 0; w < 10; w++)
                {
                    var pAfter = MultiWaveSwarmContext.BuildDispatchPlan(5001, w, false, afterSlots, edgeGensByDir, 416, out _);
                    Assert.Equal(baselineWaves[w].Edges, string.Join(",", pAfter.EdgeDirs));
                    Assert.Equal(baselineWaves[w].Pids, string.Join(",", pAfter.TargetPids));
                    Assert.Equal(baselineWaves[w].Merge, pAfter.MergeFactor);
                }

                // 3. Sparse swapped seats [2, 3] with P2 fallen must NOT invent P1
                TABCoopMod.Sync.FactionOwnershipTracker.Reset();
                var slotBindingsType = fSlots.FieldType;
                var slotBindingEntryType = slotBindingsType.GetGenericArguments()[1];
                object mkBinding(byte slot)
                {
                    object b = Activator.CreateInstance(slotBindingEntryType);
                    slotBindingEntryType.GetField("Slot").SetValue(b, slot);
                    slotBindingEntryType.GetField("SteamId64").SetValue(b, 76561198000000000UL + slot);
                    slotBindingEntryType.GetField("PlayerName").SetValue(b, "P" + slot);
                    return b;
                }
                var dictSlots = (System.Collections.IDictionary)fSlots.GetValue(null);
                dictSlots[(byte)2] = mkBinding(2);
                dictSlots[(byte)3] = mkBinding(3);
                ((HashSet<byte>)fExiled.GetValue(null)).Add(2);
                var sparseSlots = MultiWaveSwarmContext.CollectSwarmPlayerSlots(out byte sparseMask);
                Assert.Equal(new byte[] { 2, 3 }, sparseSlots);
                Assert.Equal((byte)((1 << 2) | (1 << 3)), sparseMask);

                // 4. Zombie target redirection when P2 CC is infected (excluded from healthy CCs)
                var cc1 = new DXEntity { ID = 101UL, CellX = 100, CellY = 100 };
                var cc3 = new DXEntity { ID = 103UL, CellX = 180, CellY = 320 };
                byte LookupOwner(ulong id) => id == 101UL ? (byte)1 : (id == 103UL ? (byte)3 : (byte)0);

                // 2P case: only CC1 survives -> every zombie originally targeting P2 (pid=2) redirects to CC1
                var zFarEven = new DXEntity { ID = 5000UL, CellX = 310, CellY = 120 };
                var zFarOdd = new DXEntity { ID = 5001UL, CellX = 310, CellY = 120 };
                Assert.Same(cc1, TABCoopMod.Sync.FactionOwnershipTracker.SelectTargetCommandCenterFromHealthyList(
                    zFarOdd, new[] { cc1 }, assignedPid: 2, splitDistantById: true, LookupOwner));

                // 3P case: CC1 & CC3 survive -> distant zombies targeting fallen P2 split across CC1 & CC3
                var tEven = TABCoopMod.Sync.FactionOwnershipTracker.SelectTargetCommandCenterFromHealthyList(
                    zFarEven, new[] { cc1, cc3 }, assignedPid: 2, splitDistantById: true, LookupOwner);
                var tOdd = TABCoopMod.Sync.FactionOwnershipTracker.SelectTargetCommandCenterFromHealthyList(
                    zFarOdd, new[] { cc1, cc3 }, assignedPid: 2, splitDistantById: true, LookupOwner);
                Assert.Same(cc1, tEven);
                Assert.Same(cc3, tOdd);

                // Nearby zombie targeting fallen P2 picks nearest surviving CC (CC1)
                var zNearCc1 = new DXEntity { ID = 5001UL, CellX = 110, CellY = 110 };
                Assert.Same(cc1, TABCoopMod.Sync.FactionOwnershipTracker.SelectTargetCommandCenterFromHealthyList(
                    zNearCc1, new[] { cc1, cc3 }, assignedPid: 2, splitDistantById: true, LookupOwner));
            }
            finally
            {
                TABCoopMod.Sync.FactionOwnershipTracker.Reset();
            }
        }

        [Fact]
        public void FallenBaseInfectionZombies_TrackOriginSerializeV7AndIdentifyFallenSlots()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            const BindingFlags StaticAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            var fExiled = typeof(TABCoopMod.Sync.FactionOwnershipTracker).GetField("_exiledPlayers", StaticAll);
            var fHasExiled = typeof(TABCoopMod.Sync.FactionOwnershipTracker).GetField("_hasExiledPlayers", StaticAll);
            var fFallenBld = typeof(TABCoopMod.Sync.FactionOwnershipTracker).GetField("_fallenOriginBuildings", StaticAll);
            var fHasFallenCc = typeof(TABCoopMod.Sync.FactionOwnershipTracker).GetField("_hasFallenCcAreas", StaticAll);
            var pInit = typeof(TABCoopMod.Sync.FactionOwnershipTracker).GetProperty("IsInitialized", StaticAll);
            var pTransport = typeof(TABCoopMod.Sync.CoopSessionManager).GetProperty("Transport", StaticAll);
            Assert.NotNull(fExiled);
            Assert.NotNull(fHasExiled);
            Assert.NotNull(fFallenBld);
            Assert.NotNull(fHasFallenCc);
            Assert.NotNull(pInit);
            Assert.NotNull(pTransport);

            TABCoopMod.Sync.CoopSessionManager.StopSession();
            TABCoopMod.Sync.FactionOwnershipTracker.Reset();
            try
            {
                pTransport.SetValue(null, new StubActiveTransport());
                TABCoopMod.Sync.CoopSessionManager.ApplySyncedMultiFactionSettings(
                    TABCoopMod.Sync.CoopGameMode.MultiFaction,
                    TABCoopMod.Sync.MultiFactionDefeatRule.AllBasesLost);
                Assert.True(TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive);
                pInit.SetValue(null, true);

                TABCoopMod.Sync.FactionOwnershipTracker.SetOwner(101UL, 1);
                TABCoopMod.Sync.FactionOwnershipTracker.SetOwner(102UL, 2);
                TABCoopMod.Sync.FactionOwnershipTracker.SetOwner(201UL, 1);
                // Simulate P2 structure handed over to P1 after P2 exile
                TABCoopMod.Sync.FactionOwnershipTracker.SetOwner(202UL, 1);
                ((Dictionary<ulong, byte>)fFallenBld.GetValue(null))[202UL] = 2;

                // Track infection-spawned zombies for P1 and P2 (IDs with UI high bit are rejected)
                TABCoopMod.Sync.FactionOwnershipTracker.RegisterInfectionSpawnedZombie(3001UL, 1);
                TABCoopMod.Sync.FactionOwnershipTracker.RegisterInfectionSpawnedZombie(3002UL, 2);
                TABCoopMod.Sync.FactionOwnershipTracker.RegisterInfectionSpawnedZombie(0x8000000000000999UL, 2);
                Assert.Equal(2, TABCoopMod.Sync.FactionOwnershipTracker.TrackedInfectionZombieCount);

                Assert.Equal((byte)1, TABCoopMod.Sync.FactionOwnershipTracker.GetInfectionOriginOwnerForSpawner(new DXEntity { ID = 201UL }));
                Assert.Equal((byte)2, TABCoopMod.Sync.FactionOwnershipTracker.GetInfectionOriginOwnerForSpawner(new DXEntity { ID = 202UL }));
                Assert.Equal((byte)0, TABCoopMod.Sync.FactionOwnershipTracker.GetInfectionOriginOwnerForSpawner(new DXEntity { ID = 999UL }));

                // Before any base falls, IsInfectionOriginBaseFallen returns false for all players
                var cc1 = new DXEntity { ID = 101UL, CellX = 100, CellY = 100 };
                var cc2 = new DXEntity { ID = 102UL, CellX = 300, CellY = 120 };
                Assert.False(TABCoopMod.Sync.FactionOwnershipTracker.IsInfectionOriginBaseFallen(1, new[] { cc1, cc2 }, useCachedFinalSwarm: false));
                Assert.False(TABCoopMod.Sync.FactionOwnershipTracker.IsInfectionOriginBaseFallen(2, new[] { cc1, cc2 }, useCachedFinalSwarm: false));

                // When P2 CC falls (infected -> absent from healthyCcs, while cc1 survives), P2 is fallen and P1 stays healthy
                fHasFallenCc.SetValue(null, true);
                Assert.True(TABCoopMod.Sync.FactionOwnershipTracker.HasFallenBasesOrExiledPlayers);
                Assert.False(TABCoopMod.Sync.FactionOwnershipTracker.IsInfectionOriginBaseFallen(1, new[] { cc1 }, useCachedFinalSwarm: false));
                Assert.True(TABCoopMod.Sync.FactionOwnershipTracker.IsInfectionOriginBaseFallen(2, new[] { cc1 }, useCachedFinalSwarm: false));

                // If ALL CCs fall (defeat), do not demote
                Assert.False(TABCoopMod.Sync.FactionOwnershipTracker.IsInfectionOriginBaseFallen(2, Array.Empty<DXEntity>(), useCachedFinalSwarm: false));

                // Mark P2 exiled and test v7 serialize -> reset -> deserialize roundtrip
                ((HashSet<byte>)fExiled.GetValue(null)).Add(2);
                fHasExiled.SetValue(null, true);
                ulong hashBefore = TABCoopMod.Sync.FactionOwnershipTracker.ComputeOwnershipHash();

                byte[] wire = TABCoopMod.Sync.FactionOwnershipTracker.SerializeToBytes();
                Assert.Equal((byte)7, wire[0]);

                TABCoopMod.Sync.FactionOwnershipTracker.Reset();
                Assert.Equal(0, TABCoopMod.Sync.FactionOwnershipTracker.TrackedInfectionZombieCount);
                Assert.False(TABCoopMod.Sync.FactionOwnershipTracker.HasFallenBasesOrExiledPlayers);

                Assert.True(TABCoopMod.Sync.FactionOwnershipTracker.DeserializeFromBytes(wire));
                Assert.True(TABCoopMod.Sync.FactionOwnershipTracker.HasFallenBasesOrExiledPlayers);
                Assert.Equal(2, TABCoopMod.Sync.FactionOwnershipTracker.TrackedInfectionZombieCount);
                Assert.True(TABCoopMod.Sync.FactionOwnershipTracker.TryGetInfectedOriginOwner(3001UL, out byte o1));
                Assert.Equal((byte)1, o1);
                Assert.True(TABCoopMod.Sync.FactionOwnershipTracker.TryGetInfectedOriginOwner(3002UL, out byte o2));
                Assert.Equal((byte)2, o2);
                Assert.Equal((byte)2, TABCoopMod.Sync.FactionOwnershipTracker.GetInfectionOriginOwnerForSpawner(new DXEntity { ID = 202UL }));
                Assert.Equal(hashBefore, TABCoopMod.Sync.FactionOwnershipTracker.ComputeOwnershipHash());

                // Reloaded exiled game identifies P2 as fallen even without live CC ruins
                Assert.True(TABCoopMod.Sync.FactionOwnershipTracker.IsInfectionOriginBaseFallen(2, new[] { cc1 }, useCachedFinalSwarm: false));
                Assert.False(TABCoopMod.Sync.FactionOwnershipTracker.IsInfectionOriginBaseFallen(1, new[] { cc1 }, useCachedFinalSwarm: false));

                // Disposing tracked zombie and exiled building clears both maps cleanly
                TABCoopMod.Sync.FactionOwnershipTracker.RemoveEntity(3002UL);
                TABCoopMod.Sync.FactionOwnershipTracker.RemoveEntity(202UL);
                Assert.False(TABCoopMod.Sync.FactionOwnershipTracker.TryGetInfectedOriginOwner(3002UL, out _));
                Assert.True(TABCoopMod.Sync.FactionOwnershipTracker.TryGetInfectedOriginOwner(3001UL, out byte remO1));
                Assert.Equal((byte)1, remO1);
                Assert.Equal((byte)0, TABCoopMod.Sync.FactionOwnershipTracker.GetInfectionOriginOwnerForSpawner(new DXEntity { ID = 202UL }));
                Assert.NotEqual(hashBefore, TABCoopMod.Sync.FactionOwnershipTracker.ComputeOwnershipHash());

                TABCoopMod.Sync.FactionOwnershipTracker.RemoveEntity(3001UL);
                Assert.Equal(0, TABCoopMod.Sync.FactionOwnershipTracker.TrackedInfectionZombieCount);
            }
            finally
            {
                TABCoopMod.Sync.CoopSessionManager.StopSession();
                TABCoopMod.Sync.FactionOwnershipTracker.Reset();
            }
        }

        [Fact]
        public void OffMapDynamicParkPos_AndPhys1WorkerCount_AreStatelessNonOverlappingAndDeterministic()
        {
            var seen = new HashSet<long>();
            int collisions = 0;
            for (ulong id = 100001UL; id < 101001UL; id++)
            {
                PointF pos = SwarmAlgorithmicOptManager.ComputeDeterministicOffMapParkPos(id);
                Assert.True(pos.X <= -1024f && pos.X >= -3070f);
                Assert.True(pos.Y <= -1024f && pos.Y >= -3070f);
                // Strictly inside FixedMath.MaxSafeCoordQ16 (+-4096) so DetPhys never clamps off-map parked coords
                Assert.Equal(pos.X, TABCoopMod.Determinism.DeterministicPhysics.FixedMath.Q16ToFloat(
                    TABCoopMod.Determinism.DeterministicPhysics.FixedMath.FloatToQ16(pos.X)));
                Assert.Equal(pos.Y, TABCoopMod.Determinism.DeterministicPhysics.FixedMath.Q16ToFloat(
                    TABCoopMod.Determinism.DeterministicPhysics.FixedMath.FloatToQ16(pos.Y)));
                // Strictly stateless & deterministic
                Assert.Equal(pos, SwarmAlgorithmicOptManager.ComputeDeterministicOffMapParkPos(id));
                long key = ((long)(int)pos.X << 32) ^ (uint)(int)pos.Y;
                if (!seen.Add(key))
                    collisions++;
            }
            // Across 1,000 IDs on a 1,048,576-cell grid, expected collisions < 1; allow generous <= 5
            Assert.True(collisions <= 5, $"Too many off-map hash collisions: {collisions}");

            // Synced dynamic count (excluding M6-parked & off-map dormant) must pick full 4 workers on swarm scale
            // without double-subtracting dormant counts.
            Assert.Equal(4, SwarmAlgorithmicOptManager.ComputeEffectivePhys1WorkerCount(
                sliceTotal: 29000,
                activeUpdateCount: 19046,
                hasActiveUpdateCount: true,
                dormantCount: 10481,
                parkedKinematicCount: 0,
                configuredWorkers: 4));

            // Quiet early game (<512 awake) still returns 1 worker to avoid Parallel.For overhead.
            Assert.Equal(1, SwarmAlgorithmicOptManager.ComputeEffectivePhys1WorkerCount(
                sliceTotal: 15000,
                activeUpdateCount: 1200,
                hasActiveUpdateCount: true,
                dormantCount: 900,
                parkedKinematicCount: 0,
                configuredWorkers: 4));

            // M6 crowd-density cell counter must ignore local 0x8000... ambient entities (Ravens/VFX)
            // so camera-culled ambient objects can never cause peer divergence in AdvanceKinematicCrowdPostPhysicsStep.
            var cellEntities = new List<DXVision.DXEntity>
            {
                new FakeInteractiveClosureOwner(1001UL),
                new FakeInteractiveClosureOwner(0x8000000000000001UL),
                new FakeInteractiveClosureOwner(1002UL),
                new FakeInteractiveClosureOwner(0x8000000000000099UL),
                null
            };
            Assert.Equal(2, SwarmAlgorithmicOptManager.CountSyncedEntitiesInCell(cellEntities));
            Assert.Equal(0, SwarmAlgorithmicOptManager.CountSyncedEntitiesInCell(null));
        }

        [Fact]
        public void PostMountainSnapConnectivity_ExcludesSealedPocketCarvedCavityAndDetachedIsland()
        {
            const int gN = 32;
            var terrainLand = new bool[gN, gN];
            var origMountain = new bool[gN, gN];
            var tree = new bool[gN, gN];
            var inPlayable = new bool[gN, gN];

            for (int x = 0; x < gN; x++)
            {
                for (int y = 0; y < gN; y++)
                {
                    terrainLand[x, y] = true;
                    inPlayable[x, y] = x >= 2 && y >= 2 && x < gN - 2 && y < gN - 2;
                }
            }

            // Scenario A: Pocket at (20..21, 10..11) sealed on 3 sides by even-aligned mountains;
            // pre-snap it connects through (19, 11) -> (18, 11), but even corner (18, 10)=Mountain
            // expands to (19, 10)/(18, 11)/(19, 11) and seals the corridor in ZXMapDrawer.
            for (int x = 18; x <= 23; x++)
            {
                for (int y = 8; y <= 13; y++)
                {
                    bool inPocket = (x == 20 || x == 21) && (y == 10 || y == 11);
                    bool inPreSnapGap = (x == 18 || x == 19) && y == 11;
                    if (!inPocket && !inPreSnapGap)
                        origMountain[x, y] = true;
                }
            }
            origMountain[18, 10] = true;
            origMountain[19, 10] = false;

            // Scenario B: Non-mountain even corner (20, 20) clears odd mountain neighbors (21, 20), (20, 21), (21, 21)
            // into a 2x2 enclosed cavity surrounded by an outer mountain ring.
            for (int x = 18; x <= 23; x++)
                for (int y = 18; y <= 23; y++)
                    origMountain[x, y] = true;
            origMountain[20, 20] = false;

            // Scenario C: Island separated from mainland by a complete ring of trees.
            for (int x = 5; x <= 7; x++)
                for (int y = 25; y <= 27; y++)
                    tree[x, y] = !(x == 6 && y == 26);

            var bases = new List<System.Drawing.Point> { new System.Drawing.Point(12, 12) };

            bool[,] preSnapReach = TABCoopMod.Sync.MultiBaseMapGenerator.ComputeReachableMaskFromBases(
                terrainLand, origMountain, tree, inPlayable, gN, bases);
            Assert.True(preSnapReach[20, 11]); // Connected before ZXMapDrawer 2x2 snap

            var snappedMountain = new bool[gN, gN];
            TABCoopMod.Sync.MultiBaseMapGenerator.ApplyMountain2x2EvenGridSnap(origMountain, snappedMountain, gN);

            Assert.True(snappedMountain[19, 11]);  // Expanded mountain seals pre-snap gap
            Assert.False(snappedMountain[21, 20]); // Cleared by non-mountain even corner (20, 20)
            Assert.False(snappedMountain[20, 21]);
            Assert.False(snappedMountain[21, 21]);

            bool[,] postSnapReach = TABCoopMod.Sync.MultiBaseMapGenerator.ComputeReachableMaskFromBases(
                terrainLand, snappedMountain, tree, inPlayable, gN, bases);

            Assert.True(postSnapReach[14, 12]);   // Mainland connected
            Assert.False(postSnapReach[20, 10]);  // Sealed by 2x2 mountain snap
            Assert.False(postSnapReach[20, 11]);
            Assert.False(postSnapReach[20, 20]);  // Carved 2x2 cavity inside mountains
            Assert.False(postSnapReach[21, 21]);
            Assert.False(postSnapReach[6, 26]);   // Tree-enclosed island
        }

        [Fact]
        public void SwarmOptM6_CanStepBetweenCells_BlocksCornerCuttingBlockedTargetsAndOversizedSteps()
        {
            const int gW = 6, gH = 6;
            var blocked = new bool[gW, gH];
            blocked[2, 3] = true;
            blocked[3, 2] = true;

            bool IsOpen(int x, int y) => !blocked[x, y];

            Assert.True(SwarmAlgorithmicOptManager.CanStepBetweenCells(2, 2, 2, 1, gW, gH, IsOpen));  // Cardinal open
            Assert.True(SwarmAlgorithmicOptManager.CanStepBetweenCells(1, 1, 2, 2, gW, gH, IsOpen));  // Diagonal open
            Assert.False(SwarmAlgorithmicOptManager.CanStepBetweenCells(2, 2, 3, 3, gW, gH, IsOpen)); // Diagonal corner-cut
            Assert.False(SwarmAlgorithmicOptManager.CanStepBetweenCells(2, 2, 2, 3, gW, gH, IsOpen)); // Blocked target
            Assert.False(SwarmAlgorithmicOptManager.CanStepBetweenCells(1, 1, 3, 1, gW, gH, IsOpen)); // >1 cell jump
            Assert.False(SwarmAlgorithmicOptManager.CanStepBetweenCells(0, 0, -1, 0, gW, gH, IsOpen));// Out of bounds
        }

        [Fact]
        public void SwarmOptM6_GetFlankCandidates_ReturnsDistinctNonRetreatingCellsExcludingPrimary()
        {
            var outX = new int[4];
            var outY = new int[4];

            var cases = new[]
            {
                (curX: 10, curY: 10, nextX: 11, nextY: 10, dx: 2f, dy: 0f, preferPos: true),
                (curX: 10, curY: 10, nextX: 9,  nextY: 10, dx: -2f, dy: 0f, preferPos: false),
                (curX: 10, curY: 10, nextX: 10, nextY: 11, dx: 0f, dy: 2f, preferPos: true),
                (curX: 10, curY: 10, nextX: 10, nextY: 9,  dx: 0f, dy: -2f, preferPos: false),
                (curX: 10, curY: 10, nextX: 11, nextY: 11, dx: 2f, dy: 2f, preferPos: true),
                (curX: 10, curY: 10, nextX: 9,  nextY: 11, dx: -2f, dy: 2f, preferPos: false),
                (curX: 10, curY: 10, nextX: 11, nextY: 9,  dx: 2f, dy: -2f, preferPos: true),
                (curX: 10, curY: 10, nextX: 9,  nextY: 9,  dx: -2f, dy: -2f, preferPos: false)
            };

            foreach (var c in cases)
            {
                int n = SwarmAlgorithmicOptManager.GetFlankCandidates(
                    c.curX, c.curY, c.nextX, c.nextY, c.dx, c.dy, c.preferPos, outX, outY);
                Assert.Equal(4, n);

                int px = Math.Sign(c.nextX - c.curX);
                int py = Math.Sign(c.nextY - c.curY);
                var seen = new HashSet<long>();
                for (int i = 0; i < n; i++)
                {
                    int fx = outX[i];
                    int fy = outY[i];
                    Assert.False(fx == c.nextX && fy == c.nextY);
                    Assert.False(fx == c.curX && fy == c.curY);
                    Assert.InRange(Math.Abs(fx - c.curX), 0, 1);
                    Assert.InRange(Math.Abs(fy - c.curY), 0, 1);
                    Assert.True((fx - c.curX) * px + (fy - c.curY) * py >= 0);
                    Assert.True(seen.Add(((long)fx << 32) | (uint)fy));
                }
            }
        }

        [Fact]
        public void SwarmOptM6_TryResolveKinematicCrossCellStep_ExhaustiveFlankMasksNeverDeadlockOrCrossSaturated()
        {
            // Regression test for M6 diagonal-first flank deadlock (v0.3.11..v0.3.15):
            // When primary (11,10) is saturated (crowd >= 5), all 15 non-empty open combinations
            // across {(11,11), (10,11), (11,9), (10,9)} must exit (10,10) cleanly without stalling,
            // oscillating, or stepping into a saturated cell.
            const int gW = 24, gH = 24, nCells = 24;
            const double scale = 1024.0;
            const double invScale = 1.0 / scale;
            const float maxCoord = nCells - (float)invScale;
            var crowd = new byte[gW * gH];
            var flankX = new int[4];
            var flankY = new int[4];
            bool AlwaysOpen(int x, int y) => true;

            var startPositions = new[]
            {
                new PointF(10.88f, 10.50f),
                new PointF(10.90f, 10.80f),
                new PointF(10.95f, 10.20f)
            };
            var stepDists = new[] { 0.20f, 0.50f };
            var laneShifts = new[] { 0.10f, -0.32f };
            var flankCoords = new[] { (11, 11), (10, 11), (11, 9), (10, 9) };

            for (int mask = 1; mask < 16; mask++)
            {
                Array.Clear(crowd, 0, crowd.Length);
                crowd[10 * gW + 11] = 5; // Saturated primary cell (11,10)
                for (int bit = 0; bit < 4; bit++)
                {
                    if ((mask & (1 << bit)) == 0)
                        crowd[flankCoords[bit].Item2 * gW + flankCoords[bit].Item1] = 5;
                }

                foreach (PointF startPos in startPositions)
                foreach (float stepDist in stepDists)
                foreach (float laneShift in laneShifts)
                foreach (bool preferPos in new[] { true, false })
                {
                    PointF curPos = startPos;
                    Point curCell = new Point((int)curPos.X, (int)curPos.Y);
                    bool exited = false;

                    for (int step = 0; step < 14; step++)
                    {
                        float candX = curPos.X + stepDist;
                        float candY = curPos.Y;
                        int nextX = (int)candX;
                        int nextY = (int)candY;

                        bool ok = SwarmAlgorithmicOptManager.TryResolveKinematicCrossCellStep(
                            curPos, curCell, candX, candY, nextX, nextY,
                            dx: 10f, dy: 0f, stepDist, laneShift, preferPos,
                            crowd, gW, gH, nCells, scale, invScale, maxCoord, 1u,
                            flankX, flankY,
                            out float qx, out float qy, out int finalCx, out int finalCy,
                            out bool flanked, out bool allTerrainBlocked, AlwaysOpen);

                        Assert.True(ok, $"Deadlocked on mask={mask}, start={startPos}, stepDist={stepDist}, lane={laneShift}, preferPos={preferPos}, step={step}, curPos={curPos}");
                        Assert.False(allTerrainBlocked);

                        if (finalCx != curCell.X || finalCy != curCell.Y)
                        {
                            Assert.True(crowd[finalCy * gW + finalCx] < 5,
                                $"Entered saturated cell ({finalCx},{finalCy}) on mask={mask}");
                            Assert.True(flanked || (finalCx == 11 && finalCy != 10));
                            exited = true;
                            break;
                        }

                        Assert.True(qx != curPos.X || qy != curPos.Y,
                            $"Zero-progress step on mask={mask}, step={step}, curPos={curPos}");
                        curPos = new PointF(qx, qy);
                    }

                    Assert.True(exited,
                        $"Failed to exit (10,10) within 14 ticks on mask={mask}, start={startPos}, stepDist={stepDist}, lane={laneShift}, preferPos={preferPos}, endPos={curPos}");
                }
            }
        }

        [Fact]
        public void SwarmOptM6_TryResolveKinematicCrossCellStep_SlidesToCornerWhenOnlyDiagonalFlankOpen()
        {
            const int gW = 24, gH = 24, nCells = 24;
            const double scale = 1024.0;
            const double invScale = 1.0 / scale;
            const float maxCoord = nCells - (float)invScale;
            var crowd = new byte[gW * gH];
            var flankX = new int[4];
            var flankY = new int[4];
            bool AlwaysOpen(int x, int y) => true;

            // Primary (11,10), both lateral cardinals (10,11)/(10,9), and south-east diagonal (11,9) saturated;
            // ONLY north-east diagonal (11,11) is open.
            crowd[10 * gW + 11] = 5;
            crowd[11 * gW + 10] = 5;
            crowd[9 * gW + 10] = 5;
            crowd[9 * gW + 11] = 5;

            foreach (float laneShift in new[] { -0.32f, 0.32f })
            {
                // Case 1: Normal walker starting mid-cell slides to NE corner and enters (11,11).
                PointF curPos = new PointF(10.88f, 10.50f);
                Point curCell = new Point(10, 10);
                int finalCx = 10, finalCy = 10;
                for (int step = 0; step < 8; step++)
                {
                    bool ok = SwarmAlgorithmicOptManager.TryResolveKinematicCrossCellStep(
                        curPos, curCell, curPos.X + 0.20f, curPos.Y, (int)(curPos.X + 0.20f), (int)curPos.Y,
                        dx: 10f, dy: 0f, stepDist: 0.20f, laneShift, preferPosPerp: true,
                        crowd, gW, gH, nCells, scale, invScale, maxCoord, 1u,
                        flankX, flankY,
                        out float qx, out float qy, out finalCx, out finalCy,
                        out bool flanked, out bool allTerrainBlocked, AlwaysOpen);
                    Assert.True(ok);
                    Assert.True(flanked);
                    Assert.False(allTerrainBlocked);
                    curPos = new PointF(qx, qy);
                    if (finalCx != 10 || finalCy != 10)
                        break;
                }
                Assert.Equal(11, finalCx);
                Assert.Equal(11, finalCy);

                // Case 2: Minimum stepDist (0.02f) at the shared corner still crosses cleanly into (11,11).
                PointF cornerPos = new PointF(10.998047f, 10.998047f);
                bool cornerOk = SwarmAlgorithmicOptManager.TryResolveKinematicCrossCellStep(
                    cornerPos, curCell, cornerPos.X + 0.02f, cornerPos.Y, 11, 10,
                    dx: 10f, dy: 0f, stepDist: 0.02f, laneShift, preferPosPerp: true,
                    crowd, gW, gH, nCells, scale, invScale, maxCoord, 1u,
                    flankX, flankY,
                    out _, out _, out int cCx, out int cCy,
                    out bool cFlanked, out bool cAllBlocked, AlwaysOpen);
                Assert.True(cornerOk);
                Assert.True(cFlanked);
                Assert.False(cAllBlocked);
                Assert.Equal(11, cCx);
                Assert.Equal(11, cCy);
            }
        }

        [Fact]
        public void SwarmOptM6_TryResolveKinematicCrossCellStep_DistinguishesTerrainUPocketFromCrowdSaturation()
        {
            const int gW = 24, gH = 24, nCells = 24;
            const double scale = 1024.0;
            const double invScale = 1.0 / scale;
            const float maxCoord = nCells - (float)invScale;
            var crowd = new byte[gW * gH];
            var flankX = new int[4];
            var flankY = new int[4];

            // Subcase A: Concave 1-cell U-pocket — (11,10), (10,11), (10,9) all blocked by terrain.
            // Diagonals (11,11) and (11,9) also fail non-corner-cutting CanStepBetweenCells.
            bool UPocketOpen(int x, int y) =>
                !((x == 11 && y == 10) || (x == 10 && y == 11) || (x == 10 && y == 9));

            bool pocketOk = SwarmAlgorithmicOptManager.TryResolveKinematicCrossCellStep(
                new PointF(10.88f, 10.50f), new Point(10, 10), 11.08f, 10.50f, 11, 10,
                dx: 10f, dy: 0f, stepDist: 0.20f, laneShift: 0.10f, preferPosPerp: true,
                crowd, gW, gH, nCells, scale, invScale, maxCoord, 1u,
                flankX, flankY,
                out _, out _, out _, out _, out _, out bool pocketTerrainBlocked, UPocketOpen);

            Assert.False(pocketOk);
            Assert.True(pocketTerrainBlocked);

            // Subcase B: Open terrain, but primary + all 4 flanks are crowd-saturated (crowd >= 5).
            // Must queue in place WITHOUT signaling terrain-blocked unpark.
            crowd[10 * gW + 11] = 5;
            crowd[11 * gW + 11] = 5;
            crowd[11 * gW + 10] = 5;
            crowd[9 * gW + 11] = 5;
            crowd[9 * gW + 10] = 5;

            bool crowdOk = SwarmAlgorithmicOptManager.TryResolveKinematicCrossCellStep(
                new PointF(10.88f, 10.50f), new Point(10, 10), 11.08f, 10.50f, 11, 10,
                dx: 10f, dy: 0f, stepDist: 0.20f, laneShift: 0.10f, preferPosPerp: true,
                crowd, gW, gH, nCells, scale, invScale, maxCoord, 1u,
                flankX, flankY,
                out _, out _, out _, out _, out _, out bool crowdTerrainBlocked, (x, y) => true);

            Assert.False(crowdOk);
            Assert.False(crowdTerrainBlocked);
        }

        [Fact]
        public void ZombieLod_WakeDormantEntitiesMatching_WakesOnlyMatchingEntitiesInAscendingIdOrder()
        {
            // Regression test for Stage 5A dormant bucket wakeup leak when AllInfectedToCommandCenter
            // fires while The Silent Beholder (ShowFullMap=true) was already built.
            MethodInfo mPark = typeof(ZombieSimulationLodManager).GetMethod(
                "ParkIntoDormantBucket", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(mPark);

            FieldInfo fId = AccessTools.Field(typeof(DXEntity), "_ID") ?? AccessTools.Field(typeof(DXEntity), "ID");
            MethodInfo mSetId = AccessTools.Property(typeof(DXEntity), "ID")?.GetSetMethod(true);

            DXEntity MakeStub(ulong id)
            {
                var e = (DXEntity)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(DXEntity));
                if (fId != null) fId.SetValue(e, id);
                else mSetId?.Invoke(e, new object[] { id });
                return e;
            }

            ZombieSimulationLodManager.Invalidate();
            try
            {
                var e500 = MakeStub(500UL);
                var e100 = MakeStub(100UL);
                var e300 = MakeStub(300UL);
                var e200 = MakeStub(200UL);
                var e400 = MakeStub(400UL);

                // Park in unsorted order across multiple dormant tiles.
                mPark.Invoke(null, new object[] { e500, 0, -1, 10 });
                mPark.Invoke(null, new object[] { e100, 1, -1, 25 });
                mPark.Invoke(null, new object[] { e300, 2, -1, 10 });
                mPark.Invoke(null, new object[] { e200, 3, -1, 25 });
                mPark.Invoke(null, new object[] { e400, 4, -1, 42 });

                Assert.Equal(5, ZombieSimulationLodManager.DormantBucketedCount);
                Assert.True(ZombieSimulationLodManager.IsEntityInDormantBucket(e500));
                Assert.True(ZombieSimulationLodManager.IsEntityInDormantBucket(e200));

                // Wake only entities matching AttackCommandCenter=true (100, 300, 500); staggered
                // outer-ring entities (200, 400) remain parked in their dormant buckets.
                var wokenFirst = new List<DXEntity>();
                int count1 = ZombieSimulationLodManager.WakeDormantEntitiesMatching(
                    e => e.ID == 500UL || e.ID == 100UL || e.ID == 300UL, wokenFirst);

                Assert.Equal(3, count1);
                Assert.Equal(new ulong[] { 100UL, 300UL, 500UL },
                    new[] { wokenFirst[0].ID, wokenFirst[1].ID, wokenFirst[2].ID });
                Assert.False(ZombieSimulationLodManager.IsEntityInDormantBucket(e100));
                Assert.False(ZombieSimulationLodManager.IsEntityInDormantBucket(e300));
                Assert.False(ZombieSimulationLodManager.IsEntityInDormantBucket(e500));
                Assert.True(ZombieSimulationLodManager.IsEntityInDormantBucket(e200));
                Assert.True(ZombieSimulationLodManager.IsEntityInDormantBucket(e400));
                Assert.Equal(2, ZombieSimulationLodManager.DormantBucketedCount);

                // Second sweep wakes the remaining dormant entities in deterministic ascending ID order.
                var wokenSecond = new List<DXEntity>();
                int count2 = ZombieSimulationLodManager.WakeDormantEntitiesMatching(_ => true, wokenSecond);

                Assert.Equal(2, count2);
                Assert.Equal(new ulong[] { 200UL, 400UL },
                    new[] { wokenSecond[0].ID, wokenSecond[1].ID });
                Assert.Equal(0, ZombieSimulationLodManager.DormantBucketedCount);
            }
            finally
            {
                ZombieSimulationLodManager.Invalidate();
            }
        }

        [Fact]
        public void DeterministicAStarSolver_OctileHeuristicFindsOptimalDetourWithoutCornerCut()
        {
            Type solverType = typeof(DeterministicPathfindingPatch).GetNestedType("DeterministicAStarSolver", BindingFlags.NonPublic);
            Assert.NotNull(solverType);
            MethodInfo solveMethod = solverType.GetMethod("SolveSimplified", BindingFlags.Public | BindingFlags.Instance);
            Assert.NotNull(solveMethod);

            const uint WallMask = 1u;
            var grid = new uint[48, 48];
            for (int y = 6; y <= 34; y++)
                grid[20, y] = WallMask;

            var solver = Activator.CreateInstance(solverType);
            var path = (List<System.Drawing.Point>)solveMethod.Invoke(
                solver, new object[] { grid, new System.Drawing.Point(5, 20), new System.Drawing.Point(35, 20), WallMask, true, null });

            Assert.NotNull(path);
            Assert.NotEmpty(path);
            Assert.Equal(new System.Drawing.Point(35, 20), path[path.Count - 1]);

            int prevX = 5, prevY = 20;
            int totalCost = 0;
            foreach (var wp in path)
            {
                int sx = Math.Sign(wp.X - prevX);
                int sy = Math.Sign(wp.Y - prevY);
                while (prevX != wp.X || prevY != wp.Y)
                {
                    if (sx != 0 && sy != 0)
                    {
                        Assert.Equal(0u, grid[prevX + sx, prevY] & WallMask);
                        Assert.Equal(0u, grid[prevX, prevY + sy] & WallMask);
                    }
                    prevX += sx;
                    prevY += sy;
                    Assert.Equal(0u, grid[prevX, prevY] & WallMask);
                    totalCost += (sx != 0 && sy != 0) ? 141 : 100;
                }
            }
            // Optimal non-corner-cutting detour passes over (20,5) without cutting (20,6):
            // (5,20)->(19,6) 14 diag (1974) + (19,6)->(19,5)->(20,5)->(21,5)->(21,6) 4 ortho (400) + (21,6)->(35,20) 14 diag (1974) = 4348.
            Assert.Equal(4348, totalCost);
        }

        [Fact]
        public void SwarmOptM6_TryResolveKinematicCrossCellStepQ16_IsBitExactAndEmitsExactPowerOfTwoCoords()
        {
            // Regression test for cross-CPU FMA/FTZ M6 kinematic divergence (2026-12-31):
            // TryResolveKinematicCrossCellStepQ16 uses pure 64-bit integer Q16.16 arithmetic
            // (FixedMath.ISqrt64) so Host (AVX/FMA ON) and Client (AVX/FMA OFF + MXCSR FTZ)
            // never flip crowd-density cell boundaries across 400k+ far-field march steps.
            const int gW = 32, gH = 32, nCells = 32, posScale = 1024;
            var crowd = new byte[gW * gH];
            crowd[16 * gW + 17] = 5; // Saturated primary cell forces flank resolution
            var flankX = new int[4];
            var flankY = new int[4];
            bool AlwaysOpen(int x, int y) => true;

            long curXQ16 = 16L * 65536L + 58000L; // 16.8850...
            long curYQ16 = 16L * 65536L + 32768L; // 16.5000
            long stepDistQ16 = 14200L;            // ZombieWeakA 6Hz step (~0.21667 cells)
            long laneShiftQ16 = -20972L;          // -0.32 lane

            bool ok1 = SwarmAlgorithmicOptManager.TryResolveKinematicCrossCellStepQ16(
                new PointF(curXQ16 / 65536f, curYQ16 / 65536f),
                curXQ16, curYQ16,
                new Point(16, 16),
                curXQ16 + stepDistQ16, curYQ16,
                17, 16,
                10L * 65536L, 0L,
                stepDistQ16, laneShiftQ16,
                preferPosPerp: true,
                crowd, gW, gH, nCells, posScale, 1u,
                flankX, flankY,
                out float qx1, out float qy1, out int cx1, out int cy1,
                out bool flanked1, out bool blocked1, AlwaysOpen);

            bool ok2 = SwarmAlgorithmicOptManager.TryResolveKinematicCrossCellStepQ16(
                new PointF(curXQ16 / 65536f, curYQ16 / 65536f),
                curXQ16, curYQ16,
                new Point(16, 16),
                curXQ16 + stepDistQ16, curYQ16,
                17, 16,
                10L * 65536L, 0L,
                stepDistQ16, laneShiftQ16,
                preferPosPerp: true,
                crowd, gW, gH, nCells, posScale, 1u,
                flankX, flankY,
                out float qx2, out float qy2, out int cx2, out int cy2,
                out bool flanked2, out bool blocked2, AlwaysOpen);

            Assert.True(ok1);
            Assert.True(flanked1);
            Assert.False(blocked1);
            Assert.Equal(ok1, ok2);
            Assert.Equal(BitConverter.DoubleToInt64Bits(qx1), BitConverter.DoubleToInt64Bits(qx2));
            Assert.Equal(BitConverter.DoubleToInt64Bits(qy1), BitConverter.DoubleToInt64Bits(qy2));
            Assert.Equal(cx1, cx2);
            Assert.Equal(cy1, cy2);

            // Output floats must lie on the exact 1/1024 grid (zero mantissa rounding error)
            Assert.Equal(Math.Round(qx1 * posScale), qx1 * posScale);
            Assert.Equal(Math.Round(qy1 * posScale), qy1 * posScale);
        }

        [Fact]
        public void HybridCpuTopology_ClassifiesHomogeneousTwoTierAndThreeTierCpusSafely()
        {
            // 1) Homogeneous 6C/12T desktop (e.g. AMD Ryzen 5 9600X): zero CPU-set restrictions, NCores untouched.
            var ryzen9600x = new HybridCpuTopology.CpuSetRecord[12];
            for (int i = 0; i < 12; i++)
            {
                ryzen9600x[i] = new HybridCpuTopology.CpuSetRecord
                {
                    Id = (uint)(0x100 + i),
                    LogicalProcessorIndex = (byte)i,
                    CoreIndex = (byte)(i / 2),
                    LastLevelCacheIndex = 0,
                    EfficiencyClass = 0
                };
            }
            var p9600 = HybridCpuTopology.AnalyzeCpuSets(ryzen9600x);
            Assert.True(p9600.Supported);
            Assert.False(p9600.IsHybrid);
            Assert.False(p9600.HasSocLpeCores);
            Assert.Equal(6, p9600.TotalPhysicalCount);
            Assert.Equal(12, p9600.RecommendedRenderNCores);

            // 2) Homogeneous dual-CCD 16C/32T desktop (e.g. Ryzen 9 9950X): never excludes CCDs, caps NCores to 12.
            var ryzen9950x = new HybridCpuTopology.CpuSetRecord[32];
            for (int i = 0; i < 32; i++)
            {
                ryzen9950x[i] = new HybridCpuTopology.CpuSetRecord
                {
                    Id = (uint)(0x200 + i),
                    LogicalProcessorIndex = (byte)i,
                    CoreIndex = (byte)(i / 2),
                    LastLevelCacheIndex = (byte)(i >= 16 ? 1 : 0),
                    EfficiencyClass = 0
                };
            }
            var p9950 = HybridCpuTopology.AnalyzeCpuSets(ryzen9950x);
            Assert.False(p9950.IsHybrid);
            Assert.False(p9950.HasSocLpeCores);
            Assert.Equal(32, p9950.ComputeTileCpuSetIds.Length);
            Assert.Equal(12, p9950.RecommendedRenderNCores);

            // 3) 2-tier Intel 13th/14th Gen desktop (6P/12T + 8E/8T = 20T, shared L3): NEVER excludes E-cores.
            var i5_13600k = new HybridCpuTopology.CpuSetRecord[20];
            for (int i = 0; i < 12; i++)
            {
                i5_13600k[i] = new HybridCpuTopology.CpuSetRecord
                {
                    Id = (uint)(0x300 + i),
                    LogicalProcessorIndex = (byte)i,
                    CoreIndex = (byte)(i / 2),
                    LastLevelCacheIndex = 0,
                    EfficiencyClass = 1
                };
            }
            for (int i = 0; i < 8; i++)
            {
                i5_13600k[12 + i] = new HybridCpuTopology.CpuSetRecord
                {
                    Id = (uint)(0x300 + 12 + i),
                    LogicalProcessorIndex = (byte)(12 + i),
                    CoreIndex = (byte)(6 + i),
                    LastLevelCacheIndex = 0,
                    EfficiencyClass = 0
                };
            }
            var p13600 = HybridCpuTopology.AnalyzeCpuSets(i5_13600k);
            Assert.True(p13600.IsHybrid);
            Assert.False(p13600.HasSocLpeCores);
            Assert.Equal(6, p13600.PCorePhysicalCount);
            Assert.Equal(8, p13600.ComputeECorePhysicalCount);
            Assert.Equal(20, p13600.ComputeTileCpuSetIds.Length);
            Assert.Equal(8, p13600.RecommendedRenderNCores);

            // 4) 2-tier AMD Strix Point (4 Zen5 / 8T LLC=0 + 8 Zen5c / 16T LLC=1): NEVER excludes Zen5c.
            var strix = new HybridCpuTopology.CpuSetRecord[24];
            for (int i = 0; i < 8; i++)
            {
                strix[i] = new HybridCpuTopology.CpuSetRecord
                {
                    Id = (uint)(0x400 + i),
                    LogicalProcessorIndex = (byte)i,
                    CoreIndex = (byte)(i / 2),
                    LastLevelCacheIndex = 0,
                    EfficiencyClass = 1
                };
            }
            for (int i = 0; i < 16; i++)
            {
                strix[8 + i] = new HybridCpuTopology.CpuSetRecord
                {
                    Id = (uint)(0x400 + 8 + i),
                    LogicalProcessorIndex = (byte)(8 + i),
                    CoreIndex = (byte)(4 + i / 2),
                    LastLevelCacheIndex = 1,
                    EfficiencyClass = 0
                };
            }
            var pStrix = HybridCpuTopology.AnalyzeCpuSets(strix);
            Assert.True(pStrix.IsHybrid);
            Assert.False(pStrix.HasSocLpeCores);
            Assert.Equal(24, pStrix.ComputeTileCpuSetIds.Length);
            Assert.Equal(6, pStrix.RecommendedRenderNCores);

            // 5) 3-tier Intel Meteor Lake Core Ultra 7 155H (6P/12T Eff=2 LLC=0 + 8E/8T Eff=1 LLC=0 + 2LPE/2T Eff=0 LLC=1):
            // Excludes ONLY the 2 L3-less SoC LP-E cores and caps render NCores from 22 -> 8.
            var u7_155h = new HybridCpuTopology.CpuSetRecord[22];
            for (int i = 0; i < 12; i++)
            {
                u7_155h[i] = new HybridCpuTopology.CpuSetRecord
                {
                    Id = (uint)(0x500 + i),
                    LogicalProcessorIndex = (byte)i,
                    CoreIndex = (byte)(i / 2),
                    LastLevelCacheIndex = 0,
                    EfficiencyClass = 2
                };
            }
            for (int i = 0; i < 8; i++)
            {
                u7_155h[12 + i] = new HybridCpuTopology.CpuSetRecord
                {
                    Id = (uint)(0x500 + 12 + i),
                    LogicalProcessorIndex = (byte)(12 + i),
                    CoreIndex = (byte)(6 + i),
                    LastLevelCacheIndex = 0,
                    EfficiencyClass = 1
                };
            }
            for (int i = 0; i < 2; i++)
            {
                u7_155h[20 + i] = new HybridCpuTopology.CpuSetRecord
                {
                    Id = (uint)(0x500 + 20 + i),
                    LogicalProcessorIndex = (byte)(20 + i),
                    CoreIndex = (byte)(14 + i),
                    LastLevelCacheIndex = 1,
                    EfficiencyClass = 0
                };
            }
            var p155h = HybridCpuTopology.AnalyzeCpuSets(u7_155h);
            Assert.True(p155h.IsHybrid);
            Assert.True(p155h.HasSocLpeCores);
            Assert.Equal(3, p155h.DistinctEfficiencyClasses);
            Assert.Equal(6, p155h.PCorePhysicalCount);
            Assert.Equal(12, p155h.PCoreCpuSetIds.Length);
            Assert.Equal(8, p155h.ComputeECorePhysicalCount);
            Assert.Equal(2, p155h.SocLpeLogicalCount);
            Assert.Equal(20, p155h.ComputeTileCpuSetIds.Length);
            Assert.Equal(8, p155h.RecommendedRenderNCores);
            Assert.DoesNotContain(0x500u + 20u, p155h.ComputeTileCpuSetIds);
            Assert.DoesNotContain(0x500u + 21u, p155h.ComputeTileCpuSetIds);

            // 6) Real Windows 11 Meteor Lake 155H 2-EfficiencyClass split-LLC reporting:
            //    6P/12T (Eff=1, LLC=0) + 8E/8T (Eff=0, LLC=0) + 2LPE/2T (Eff=0, LLC=1), WITH all P-cores dynamically Parked at launch!
            var u7_155h_win11 = new HybridCpuTopology.CpuSetRecord[22];
            for (int i = 0; i < 12; i++)
            {
                u7_155h_win11[i] = new HybridCpuTopology.CpuSetRecord
                {
                    Id = (uint)(0x600 + i),
                    LogicalProcessorIndex = (byte)i,
                    CoreIndex = (byte)(i / 2),
                    LastLevelCacheIndex = 0,
                    EfficiencyClass = 1,
                    Parked = true // Transient Windows 11 Core Parking at idle launch MUST NOT drop P-cores!
                };
            }
            for (int i = 0; i < 8; i++)
            {
                u7_155h_win11[12 + i] = new HybridCpuTopology.CpuSetRecord
                {
                    Id = (uint)(0x600 + 12 + i),
                    LogicalProcessorIndex = (byte)(12 + i),
                    CoreIndex = (byte)(6 + i),
                    LastLevelCacheIndex = 0,
                    EfficiencyClass = 0
                };
            }
            for (int i = 0; i < 2; i++)
            {
                u7_155h_win11[20 + i] = new HybridCpuTopology.CpuSetRecord
                {
                    Id = (uint)(0x600 + 20 + i),
                    LogicalProcessorIndex = (byte)(20 + i),
                    CoreIndex = (byte)(14 + i),
                    LastLevelCacheIndex = 1,
                    EfficiencyClass = 0
                };
            }
            var p155hWin11 = HybridCpuTopology.AnalyzeCpuSets(u7_155h_win11);
            Assert.True(p155hWin11.IsHybrid);
            Assert.True(p155hWin11.HasSocLpeCores);
            Assert.Equal(2, p155hWin11.DistinctEfficiencyClasses);
            Assert.Equal(12, p155hWin11.ParkedDiagnosticCount);
            Assert.Equal(6, p155hWin11.PCorePhysicalCount);
            Assert.Equal(12, p155hWin11.PCoreCpuSetIds.Length);
            Assert.Equal(8, p155hWin11.ComputeECorePhysicalCount);
            Assert.Equal(2, p155hWin11.SocLpeLogicalCount);
            Assert.Equal(20, p155hWin11.ComputeTileCpuSetIds.Length);
            Assert.Equal(8, p155hWin11.RecommendedRenderNCores);
            Assert.DoesNotContain(0x600u + 20u, p155hWin11.ComputeTileCpuSetIds);
            Assert.DoesNotContain(0x600u + 21u, p155hWin11.ComputeTileCpuSetIds);

            // 7) Intel Lunar Lake (4P/4T Eff=1 LLC=0 + 4LPE/4T Eff=0 LLC=1): no on-LLC E-cores and <8 Compute LPs -> NEVER excludes.
            var lunarLake = new HybridCpuTopology.CpuSetRecord[8];
            for (int i = 0; i < 4; i++)
            {
                lunarLake[i] = new HybridCpuTopology.CpuSetRecord { Id = (uint)(0x700 + i), CoreIndex = (byte)i, LastLevelCacheIndex = 0, EfficiencyClass = 1 };
                lunarLake[4 + i] = new HybridCpuTopology.CpuSetRecord { Id = (uint)(0x704 + i), CoreIndex = (byte)(4 + i), LastLevelCacheIndex = 1, EfficiencyClass = 0 };
            }
            var pLunar = HybridCpuTopology.AnalyzeCpuSets(lunarLake);
            Assert.True(pLunar.IsHybrid);
            Assert.False(pLunar.HasSocLpeCores);
            Assert.Equal(8, pLunar.ComputeTileCpuSetIds.Length);

            // 8) Homogeneous 8C/16T (7800X3D) & multi-group >64-core server: monotonic NCores == 12, distinct groups.
            var ryzen7800 = new HybridCpuTopology.CpuSetRecord[16];
            for (int i = 0; i < 16; i++)
                ryzen7800[i] = new HybridCpuTopology.CpuSetRecord { Id = (uint)(0x800 + i), CoreIndex = (byte)(i / 2), LastLevelCacheIndex = 0, EfficiencyClass = 0 };
            var p7800 = HybridCpuTopology.AnalyzeCpuSets(ryzen7800);
            Assert.False(p7800.IsHybrid);
            Assert.Equal(12, p7800.RecommendedRenderNCores);

            var server128 = new HybridCpuTopology.CpuSetRecord[128];
            for (int i = 0; i < 128; i++)
                server128[i] = new HybridCpuTopology.CpuSetRecord { Id = (uint)(0x900 + i), Group = (ushort)(i / 64), CoreIndex = (byte)((i % 64) / 2), LastLevelCacheIndex = (byte)(i / 16), EfficiencyClass = 0 };
            var pSrv = HybridCpuTopology.AnalyzeCpuSets(server128);
            Assert.False(pSrv.IsHybrid);
            Assert.Equal(64, pSrv.TotalPhysicalCount);
            Assert.Equal(12, pSrv.RecommendedRenderNCores);

            // 9) TABCOOP_DISABLE_HYBRID_OPT=1 must short-circuit BEFORE first Current probe and no-op cleanly.
            string prevDisableEnv = Environment.GetEnvironmentVariable("TABCOOP_DISABLE_HYBRID_OPT");
            try
            {
                Environment.SetEnvironmentVariable("TABCOOP_DISABLE_HYBRID_OPT", "1");
                HybridCpuTopology.ResetCachedStateForTests();
                Assert.True(HybridCpuTopology.IsDisabledByEnv);
                HybridCpuTopology.ApplyLowPriorityBackgroundHint();
                HybridCpuTopology.ApplySimWorkerThreadHint(0);
                Assert.False(HybridCpuTopology.Current.Supported);
                Assert.False(HybridCpuTopology.ConfigureProcessAndResolveRenderCores(12, out int targetN, out bool appliedProc));
                Assert.Equal(12, targetN);
                Assert.False(appliedProc);
            }
            finally
            {
                Environment.SetEnvironmentVariable("TABCOOP_DISABLE_HYBRID_OPT", prevDisableEnv);
                HybridCpuTopology.ResetCachedStateForTests();
            }

            // 10) Null/Wine/Proton fallback must never throw.
            var pFallback = HybridCpuTopology.AnalyzeCpuSets(null);
            Assert.False(pFallback.Supported);
            Assert.False(pFallback.IsHybrid);
            Assert.False(pFallback.HasSocLpeCores);
            Assert.True(pFallback.RecommendedRenderNCores >= 1);
        }

        [Fact]
        public void RenderBoundLowFpsCatchupBudget_ExpandsOnlyWhenCpuHasHeadroom()
        {
            // Normal 60 FPS desktop (pureRender=16ms): stays strictly at 1 tick/frame to maximize FPS.
            Assert.Equal(1, DeterministicSandboxPatches.ComputeOneXRenderDecoupleMaxTicks(16.0, 16.7));
            Assert.Equal(62.0, DeterministicSandboxPatches.ComputeCatchupFrameBudgetMs(1.0, 16.0, isClientCatchingUp: false, pureRenderElapsedMs: 16.0));

            // CPU-saturated peer (estSingle >= 29.5ms): NEVER expands budget or maxTicks even when render is slow.
            Assert.Equal(1, DeterministicSandboxPatches.ComputeOneXRenderDecoupleMaxTicks(31.0, 75.0));
            Assert.Equal(52.0, DeterministicSandboxPatches.ComputeCatchupFrameBudgetMs(1.0, 31.0, isClientCatchingUp: false, pureRenderElapsedMs: 75.0));

            // Render-bound while CPU simulation has headroom: expands maxTicks up to 3 and clamps budget <=120ms.
            Assert.Equal(3, DeterministicSandboxPatches.ComputeOneXRenderDecoupleMaxTicks(20.5, 68.6));
            Assert.Equal(112.6, DeterministicSandboxPatches.ComputeCatchupFrameBudgetMs(1.0, 20.5, isClientCatchingUp: false, pureRenderElapsedMs: 68.6), 4);
            Assert.Equal(114.0, DeterministicSandboxPatches.ComputeCatchupFrameBudgetMs(1.0, 27.0, isClientCatchingUp: false, pureRenderElapsedMs: 84.0), 4);
            Assert.Equal(120.0, DeterministicSandboxPatches.ComputeCatchupFrameBudgetMs(1.0, 18.0, isClientCatchingUp: false, pureRenderElapsedMs: 95.0));
            // Fast render (<40ms) with slow Tick#1 CPU wait MUST NOT trigger render-bound expansion.
            Assert.Equal(1, DeterministicSandboxPatches.ComputeOneXRenderDecoupleMaxTicks(24.0, 22.0));
            Assert.Equal(62.0, DeterministicSandboxPatches.ComputeCatchupFrameBudgetMs(1.0, 24.0, isClientCatchingUp: false, pureRenderElapsedMs: 22.0));
        }

        [Fact]
        public void DynamicFramePacer_PrioritizesFpsWhenTpsFull_AndUniformlyPacesWhenLagging()
        {
            var pacer = new DynamicFramePacer();

            // 1) TPS full at 60 FPS (render=16.7ms): always stays FpsFirst with 1 tick/frame, zero sleep.
            for (int i = 0; i < 30; i++)
            {
                var p = pacer.PlanFrame(1.0, 16.7, 16.7, 14.0, 30.0, 0.9, 5.0, allowTpsPriority: true, hasEnoughSamples: true);
                Assert.Equal(FramePacerMode.FpsFirst, p.Mode);
                Assert.Equal(FramePacerCadence.Free, p.Cadence);
                Assert.Equal(1, p.MaxTicksThisFrame);
                Assert.False(p.ShouldPaceSleep);
            }

            // 2) Mild lag (render=34ms, tps=29.4): keeps FPS maximized without thrashing into catchup.
            for (int i = 0; i < 20; i++)
            {
                var p = pacer.PlanFrame(1.0, 34.0, 34.0, 14.0, 29.4, 1.1, 5.0, allowTpsPriority: true, hasEnoughSamples: true);
                Assert.Equal(FramePacerMode.FpsFirst, p.Mode);
                Assert.Equal(1, p.MaxTicksThisFrame);
            }

            // 3) Single spike never flips mode (debounce = 8 frames).
            var spike = pacer.PlanFrame(1.0, 48.0, 48.0, 15.0, 26.0, 2.0, 5.0, allowTpsPriority: true, hasEnoughSamples: true);
            Assert.Equal(FramePacerMode.FpsFirst, spike.Mode);
            pacer.Reset();

            // 4) Sustained moderate GPU-bound lag (render=38ms, tick=15ms, neededExtra≈0.25):
            //    enters TpsPriority with Bresenham {1,2} (never jumps to 3!).
            FramePacerPlan last = default;
            int twoCount = 0;
            int bresFrames = 0;
            for (int i = 0; i < 28; i++)
            {
                last = pacer.PlanFrame(1.0, 38.0, 38.0, 15.0, 26.3, 1.6, 5.0, allowTpsPriority: true, hasEnoughSamples: true);
                if (last.Mode == FramePacerMode.TpsPriority)
                {
                    bresFrames++;
                    Assert.Equal(FramePacerCadence.Bresenham, last.Cadence);
                    Assert.InRange(last.MaxTicksThisFrame, 1, 2);
                    Assert.False(last.ShouldPaceSleep);
                    if (last.MaxTicksThisFrame == 2) twoCount++;
                }
            }
            Assert.Equal(FramePacerMode.TpsPriority, last.Mode);
            Assert.InRange(twoCount, 3, 9); // ~25% of ~20 frames spread evenly

            // 5) Render worsens near 2-tick multiple (render=48ms, tick=15ms, neededExtra≈0.80):
            //    locks cleanly to steady 2 ticks @ 66.67ms (15.0 FPS uniform).
            var lock2 = pacer.PlanFrame(1.0, 48.0, 48.0, 15.0, 24.0, 2.0, 5.0, allowTpsPriority: true, hasEnoughSamples: true);
            Assert.Equal(FramePacerMode.TpsPriority, lock2.Mode);
            Assert.Equal(FramePacerCadence.Locked2, lock2.Cadence);
            Assert.Equal(2, lock2.MaxTicksThisFrame);
            Assert.Equal(DynamicFramePacer.TargetTickMs * 2.0, lock2.TargetFrameMs, 3);
            Assert.True(lock2.ShouldPaceSleep);
            double wait2 = DynamicFramePacer.ComputeUniformPaceWaitMs(in lock2, totalTicksRan: 2, pureRenderElapsedMs: 48.0, totalFrameElapsedMs: 63.0, isClientCatchingUp: false);
            Assert.Equal(lock2.TargetFrameMs - 63.0, wait2, 3);
            Assert.Equal(0.0, DynamicFramePacer.ComputeUniformPaceWaitMs(in lock2, totalTicksRan: 1, pureRenderElapsedMs: 48.0, totalFrameElapsedMs: 48.0, isClientCatchingUp: false));

            // 6) Render worsens near 3-tick multiple (render=66ms, tick=16ms, neededExtra≈1.89):
            //    locks cleanly to steady 3 ticks @ 100.0ms (10.0 FPS uniform).
            var lock3 = pacer.PlanFrame(1.0, 66.0, 66.0, 16.0, 22.0, 2.5, 5.0, allowTpsPriority: true, hasEnoughSamples: true);
            Assert.Equal(FramePacerCadence.Locked3, lock3.Cadence);
            Assert.Equal(3, lock3.MaxTicksThisFrame);
            Assert.Equal(DynamicFramePacer.TargetTickMs * 3.0, lock3.TargetFrameMs, 3);

            // 7) Very slow render where 3 ticks exceed 120ms (render=95ms, tick=18ms): clamps to 2 ticks <=120ms.
            var clamped = pacer.PlanFrame(1.0, 95.0, 95.0, 18.0, 18.0, 2.5, 5.0, allowTpsPriority: true, hasEnoughSamples: true);
            Assert.Equal(2, clamped.MaxTicksThisFrame);
            double clampedBudget = DynamicFramePacer.ComputeFrameBudgetMs(1.0, 18.0, isClientCatchingUp: false, pureRenderElapsedMs: 95.0, in clamped);
            Assert.Equal(120.0, clampedBudget, 3);

            // 8) Zooming back in (2 fast frames <28ms) immediately restores FpsFirst with zero sleep.
            pacer.PlanFrame(1.0, 30.0, 20.0, 15.0, 29.0, 0.8, 5.0, allowTpsPriority: true, hasEnoughSamples: true);
            var backFast = pacer.PlanFrame(1.0, 26.0, 18.0, 15.0, 30.0, 0.8, 5.0, allowTpsPriority: true, hasEnoughSamples: true);
            Assert.Equal(FramePacerMode.FpsFirst, backFast.Mode);
            Assert.Equal(1, backFast.MaxTicksThisFrame);
            Assert.False(backFast.ShouldPaceSleep);

            // 9) CPU saturation (>=29.5ms) forces immediate exit to FpsFirst (no death spiral).
            for (int i = 0; i < 12; i++)
                pacer.PlanFrame(1.0, 50.0, 50.0, 15.0, 22.0, 2.0, 5.0, allowTpsPriority: true, hasEnoughSamples: true);
            Assert.Equal(FramePacerMode.TpsPriority, pacer.Mode);
            var cpuSat = pacer.PlanFrame(1.0, 50.0, 50.0, 30.0, 20.0, 2.0, 5.0, allowTpsPriority: true, hasEnoughSamples: true);
            Assert.Equal(FramePacerMode.FpsFirst, cpuSat.Mode);
            Assert.Equal(1, cpuSat.MaxTicksThisFrame);
            Assert.False(cpuSat.ShouldPaceSleep);

            // 10) Host backpressure / disallow TPS priority resets cleanly to FpsFirst.
            for (int i = 0; i < 12; i++)
                pacer.PlanFrame(1.0, 50.0, 50.0, 15.0, 22.0, 2.0, 5.0, allowTpsPriority: true, hasEnoughSamples: true);
            Assert.Equal(FramePacerMode.TpsPriority, pacer.Mode);
            var backpressured = pacer.PlanFrame(1.0, 50.0, 50.0, 15.0, 22.0, 2.0, 5.0, allowTpsPriority: false, hasEnoughSamples: true);
            Assert.Equal(FramePacerMode.FpsFirst, backpressured.Mode);
            Assert.Equal(1, backpressured.MaxTicksThisFrame);

            // 11) Locked2 exits upward to Bresenham when neededExtra climbs above 1.12 (no TPS trap at 27 TPS).
            for (int i = 0; i < 12; i++)
                pacer.PlanFrame(1.0, 55.0, 55.0, 7.4, 22.0, 2.0, 5.0, allowTpsPriority: true, hasEnoughSamples: true);
            Assert.Equal(FramePacerCadence.Locked2, pacer.Cadence);
            var climbed = pacer.PlanFrame(1.0, 66.0, 66.0, 7.4, 27.0, 2.0, 5.0, allowTpsPriority: true, hasEnoughSamples: true);
            Assert.Equal(FramePacerCadence.Bresenham, climbed.Cadence);
            Assert.False(climbed.ShouldPaceSleep);
            Assert.InRange(climbed.MaxTicksThisFrame, 2, 3);

            // 12) Fast render (<36.5ms) with a Tick#1 CPU/load TPS dip NEVER enters TpsPriority or flaps.
            pacer.Reset();
            for (int i = 0; i < 20; i++)
            {
                var fastDip = pacer.PlanFrame(1.0, 14.5, 14.5, 25.0, 23.7, 1.0, 5.0, allowTpsPriority: true, hasEnoughSamples: true);
                Assert.Equal(FramePacerMode.FpsFirst, fastDip.Mode);
                Assert.Equal(FramePacerCadence.Free, fastDip.Cadence);
                Assert.False(fastDip.ModeChanged);
                Assert.False(fastDip.ShouldPaceSleep);
            }
        }

        [Fact]
        public void SimWorkerPool_RunChunksWithWorker_EdgeCases_SharedPoolDisposeSafety_And_LodInvalidate()
        {
            const int ChunkCount = 32;
            const int Workers = 6;
            using (var pool = new SimWorkerPool("TestChunks-"))
            {
                int[] hitCount = new int[ChunkCount];
                int[] outVal = new int[ChunkCount];

                pool.RunChunksWithWorker(ChunkCount, Workers, (c, wid) =>
                {
                    Assert.InRange(wid, 0, Workers - 1);
                    System.Threading.Interlocked.Increment(ref hitCount[c]);
                    outVal[c] = c * 17 + 3;
                });

                for (int c = 0; c < ChunkCount; c++)
                {
                    Assert.Equal(1, hitCount[c]);
                    Assert.Equal(c * 17 + 3, outVal[c]);
                }

                // Edge case 1: chunkCount < requestedWorkers
                int[] smallHits = new int[3];
                pool.RunChunksWithWorker(3, 8, (c, wid) =>
                {
                    Assert.InRange(wid, 0, 2);
                    System.Threading.Interlocked.Increment(ref smallHits[c]);
                });
                Assert.Equal(new[] { 1, 1, 1 }, smallHits);

                // Edge case 2: reentrant nested call must fall back sequentially on workerIdx == 0 without deadlocking
                int nestedCount = 0;
                pool.RunChunksWithWorker(4, 4, (outerC, outerW) =>
                {
                    if (outerC == 0)
                    {
                        pool.RunChunksWithWorker(5, 4, (innerC, innerW) =>
                        {
                            Assert.Equal(0, innerW);
                            System.Threading.Interlocked.Increment(ref nestedCount);
                        });
                    }
                });
                Assert.Equal(5, nestedCount);

                // Edge case 3: exception propagation leaves pool healthy for subsequent calls
                Assert.Throws<InvalidOperationException>(() =>
                    pool.RunChunksWithWorker(8, 4, (c, wid) =>
                    {
                        if (c == 3) throw new InvalidOperationException("synthetic chunk fault");
                    }));
                int recovered = 0;
                pool.RunChunksWithWorker(6, 4, (c, wid) => System.Threading.Interlocked.Increment(ref recovered));
                Assert.Equal(6, recovered);
            }

            // Edge case 4: Disposing DeterministicPhysicsWorkerPool (shared facade) MUST leave SimWorkerPool.Shared intact
            var physPool = new TABCoopMod.Determinism.DeterministicPhysics.DeterministicPhysicsWorkerPool();
            physPool.EnsureWorkers(4);
            int sharedHits = 0;
            physPool.Run(_ => System.Threading.Interlocked.Increment(ref sharedHits));
            Assert.Equal(4, sharedHits);
            physPool.Dispose();

            int afterDisposeHits = 0;
            SimWorkerPool.Shared.Run(4, _ => System.Threading.Interlocked.Increment(ref afterDisposeHits));
            Assert.Equal(4, afterDisposeHits);

            // Edge case 5: ZombieSimulationLodManager.Invalidate() clears dirty _parWorkerSwarmSeen arrays
            var fSeen = typeof(ZombieSimulationLodManager).GetField("_parWorkerSwarmSeen", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var seenArr = (byte[][])fSeen.GetValue(null);
            seenArr[0] = new byte[16];
            seenArr[0][7] = 1;
            ZombieSimulationLodManager.Invalidate();
            Assert.Equal((byte)0, seenArr[0][7]);
        }

        [Fact]
        public void TargetOccupancyKernel_ChunkBitmask_And_MultiCellStamp_AreExact()
        {
            const uint ZombieMask = 0x200000u;
            const uint ScavengerMask = 0x400000u;
            const uint BothHostile = ZombieMask | ScavengerMask;
            const uint EmpireMask = 0x100000u;

            var kernel = new TargetOccupancyKernel();
            kernel.BeginCleanRebuild(nCells: 256);
            Assert.Equal(32, kernel.CoarseDim);

            // Empty map -> hostile box is empty for tracked subsets, conservatively false for untracked masks.
            Assert.True(kernel.IsHostileBoxEmpty(100, 100, 14, BothHostile));
            Assert.True(kernel.IsHostileBoxEmpty(100, 100, 14, ZombieMask));
            Assert.False(kernel.IsHostileBoxEmpty(100, 100, 14, EmpireMask));
            Assert.False(kernel.IsHostileBoxEmpty(100, 100, 14, 0u));

            // Stamp a single zombie at (110, 100) -> within rPad=14 of (100, 100)
            kernel.StampHostileCell(110, 100, ZombieMask);
            Assert.False(kernel.IsHostileBoxEmpty(100, 100, 14, BothHostile));
            Assert.False(kernel.IsHostileBoxEmpty(100, 100, 14, ZombieMask));
            // Scavenger-only mask still sees empty in that chunk even though row bit is set for Zombie!
            Assert.True(kernel.IsHostileBoxEmpty(100, 100, 14, ScavengerMask));
            // Watcher far away at (20, 20) still sees completely empty
            Assert.True(kernel.IsHostileBoxEmpty(20, 20, 14, BothHostile));

            // Multi-cell DoomBuilding straddling chunk boundary (cells 7..9 x 7..9 -> chunks 0 and 1)
            kernel.StampHostileRect(7, 7, 9, 9, ZombieMask);
            Assert.False(kernel.IsHostileBoxEmpty(0, 0, 2, ZombieMask));
            Assert.False(kernel.IsHostileBoxEmpty(14, 14, 4, ZombieMask));

            // Clean rebuild clears previously occupied chunks when enemies are gone
            kernel.BeginCleanRebuild(nCells: 256);
            Assert.True(kernel.IsHostileBoxEmpty(100, 100, 14, BothHostile));
            Assert.True(kernel.IsHostileBoxEmpty(0, 0, 2, ZombieMask));

            // Oversized custom map (dim > 64 -> 600x600 -> dim=75) works cleanly without row-bit overflow
            kernel.BeginCleanRebuild(nCells: 600);
            Assert.Equal(75, kernel.CoarseDim);
            Assert.True(kernel.IsHostileBoxEmpty(580, 580, 14, BothHostile));
            kernel.StampHostileCellUnlocked(585, 585, ScavengerMask);
            Assert.False(kernel.IsHostileBoxEmpty(580, 580, 14, BothHostile));
            Assert.True(kernel.IsHostileBoxEmpty(580, 580, 14, ZombieMask));

            kernel.ResetAll();
            Assert.Equal(0, kernel.NCells);
        }

        [Fact]
        public void LocalVisualPerfPrefs_And_CoopQuickMenuLayout_AreCleanAndNonOverlapping()
        {
            var def = TABCoopMod.Core.LocalPreferencesStore.ParseLocalPerfPrefs(null);
            Assert.False(def.HideColonists);
            Assert.False(def.ReducedVfx);
            Assert.False(def.SmartLifeMeters);
            Assert.False(def.HideUnitRings);
            Assert.False(def.ToggleLifeMeters);

            var parsed = TABCoopMod.Core.LocalPreferencesStore.ParseLocalPerfPrefs(new[]
            {
                "# comment",
                "perf_hide_colonists=1",
                "perf_reduced_vfx=true",
                "perf_smart_life_meters=0",
                "perf_hide_unit_rings=1",
                "toggle_life_meters=1",
                "unknown_key=999"
            });
            Assert.True(parsed.HideColonists);
            Assert.True(parsed.ReducedVfx);
            Assert.False(parsed.SmartLifeMeters);
            Assert.True(parsed.HideUnitRings);
            Assert.True(parsed.ToggleLifeMeters);

            // Toggle Life Meters state machine (vanilla hold vs single-press toggle + modal preservation)
            bool prev = false, latch = false;
            // Hold mode: mirrors raw key directly
            Assert.False(CLifeSetShowAllMetersTestPatch.EvaluateShowAllMetersInput(false, false, false, ref prev, ref latch));
            Assert.True(CLifeSetShowAllMetersTestPatch.EvaluateShowAllMetersInput(true, false, false, ref prev, ref latch));
            Assert.False(CLifeSetShowAllMetersTestPatch.EvaluateShowAllMetersInput(false, false, false, ref prev, ref latch));
            // Toggle mode: rising edge flips ON, stays ON after key release, preserves across modal, second tap flips OFF
            Assert.False(CLifeSetShowAllMetersTestPatch.EvaluateShowAllMetersInput(false, true, false, ref prev, ref latch));
            Assert.True(CLifeSetShowAllMetersTestPatch.EvaluateShowAllMetersInput(true, true, false, ref prev, ref latch));
            Assert.True(CLifeSetShowAllMetersTestPatch.EvaluateShowAllMetersInput(true, true, false, ref prev, ref latch)); // holding stays ON
            Assert.True(CLifeSetShowAllMetersTestPatch.EvaluateShowAllMetersInput(false, true, false, ref prev, ref latch)); // releasing stays ON
            Assert.True(CLifeSetShowAllMetersTestPatch.EvaluateShowAllMetersInput(false, true, true, ref prev, ref latch));  // modal preserves latch
            Assert.True(CLifeSetShowAllMetersTestPatch.EvaluateShowAllMetersInput(false, true, false, ref prev, ref latch)); // still ON after modal
            Assert.False(CLifeSetShowAllMetersTestPatch.EvaluateShowAllMetersInput(true, true, false, ref prev, ref latch)); // second tap turns OFF
            Assert.False(CLifeSetShowAllMetersTestPatch.EvaluateShowAllMetersInput(false, true, false, ref prev, ref latch)); // release stays OFF
            // Turning toggle mode back OFF immediately clears latch
            Assert.True(CLifeSetShowAllMetersTestPatch.EvaluateShowAllMetersInput(true, true, false, ref prev, ref latch));
            Assert.False(CLifeSetShowAllMetersTestPatch.EvaluateShowAllMetersInput(false, false, false, ref prev, ref latch));
            Assert.False(latch);

            // P0 Audit regression guard: VisualVfxIsolationPatch.Finalizer(false) MUST NOT pop outer VFX context!
            LockstepClock.EnterVisualVfxContext();
            try
            {
                Assert.True(LockstepClock.InVisualVfxContext);
                VisualVfxIsolationPatch.Finalizer(false);
                Assert.True(LockstepClock.InVisualVfxContext);
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }

            // NativeUiToolkit font cache returns identical instance for same quantized size/style (zero GDI+ leak)
            var f1 = TABCoopMod.UI.NativeUiToolkit.GetCachedUiFont(8.5f, System.Drawing.FontStyle.Bold);
            var f2 = TABCoopMod.UI.NativeUiToolkit.GetCachedUiFont(8.5f, System.Drawing.FontStyle.Bold);
            Assert.Same(f1, f2);

            // Top-left HUD geometry check: ManualSync [10..126], QuickMenu [131..251], Adjutant [256+] in Co-op
            TABCoopMod.UI.CoopQuickMenuPanel.ComputeToggleButtonRect(layoutMode: 2, u: 1f, out float cx, out float cy, out float cw, out float ch);
            Assert.True(cx >= 126f + 4f, "QuickMenu must clear ManualSyncButton right edge (126px)");
            Assert.True(cx + cw <= 256f - 4f, "QuickMenu must clear TacticalAdjutantPanel left edge (256px)");
            Assert.Equal(36f, cy);
            Assert.Equal(26f, ch);

            // Solo modes: QuickMenu [10..126], Adjutant [131+]
            TABCoopMod.UI.CoopQuickMenuPanel.ComputeToggleButtonRect(layoutMode: 3, u: 1f, out float sx, out float sy, out float sw, out _);
            Assert.Equal(10f, sx);
            Assert.Equal(36f, sy);
            Assert.True(sx + sw <= 131f - 4f);

            TABCoopMod.UI.CoopQuickMenuPanel.ComputeToggleButtonRect(layoutMode: 0, u: 1f, out float spx, out float spy, out float spw, out _);
            Assert.Equal(10f, spx);
            Assert.Equal(10f, spy);
            Assert.True(spx + spw <= 131f - 4f);

            TABCoopMod.UI.CoopQuickMenuPanel.Reset();
            Assert.False(TABCoopMod.UI.CoopQuickMenuPanel.IsOpen);
            TABCoopMod.UI.CoopQuickMenuPanel.Toggle();
            Assert.True(TABCoopMod.UI.CoopQuickMenuPanel.IsOpen);
            TABCoopMod.UI.CoopQuickMenuPanel.Close();
            Assert.False(TABCoopMod.UI.CoopQuickMenuPanel.IsOpen);
        }

        [Fact]
        public void NeedsKinematicEligibilityUpdate_CollisionSentinelMatchesNonCollidingPeer()
        {
            var e1 = (DXVision.DXEntity)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(DXVision.DXEntity));
            var e2 = (DXVision.DXEntity)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(DXVision.DXEntity));
            e1.ID = 7000000000001UL;
            e2.ID = 7000000000002UL;

            var tOpt = typeof(SwarmAlgorithmicOptManager);
            var fEngaged = tOpt.GetField("_farKinematicEngaged", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var fMask = tOpt.GetField("_farZone10Mask", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var fArr = tOpt.GetField("_stagedDesiredIdByRawIdx", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var fReg = tOpt.GetMethod("RegisterStagedDesiredRawIdxLocked", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var fStaged = tOpt.GetField("_stagedKinematicDesired", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var fKinInfo = tOpt.GetField("_fastGetKinematicInfo", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var tState = tOpt.GetNestedType("StagedDesiredState", System.Reflection.BindingFlags.NonPublic);
            var prevEngaged = fEngaged.GetValue(null);
            var prevMask = fMask.GetValue(null);
            var prevKinInfo = fKinInfo.GetValue(null);

            SwarmAlgorithmicOptManager.FlushAllKinematicBodiesToPhysics();
            try
            {
                fEngaged.SetValue(null, true);
                var stubMethod = typeof(DeterminismAndSpatialKernelTests).GetMethod(nameof(StubKinInfoReader), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                fKinInfo.SetValue(null, Delegate.CreateDelegate(fKinInfo.FieldType, stubMethod));
                var mask = new byte[64];
                mask[5] = 1; // Inside hysteresis band (not farZone0, not nearPlayerExit) -> keep current state
                fMask.SetValue(null, mask);

                var dict = (System.Collections.IDictionary)fStaged.GetValue(null);
                object stTrue = Activator.CreateInstance(tState);
                tState.GetField("Desired").SetValue(stTrue, true);
                tState.GetField("RawIdx").SetValue(stTrue, 42);
                dict[e1] = stTrue;
                fReg.Invoke(null, new object[] { e1, 42 });

                // Peer A (no _Index collision): TryReadFastDesiredPark succeeds -> returns false (inside hysteresis, no update needed)
                bool needPeerA = SwarmAlgorithmicOptManager.NeedsKinematicEligibilityUpdate(
                    e1, rawIndex: 42, tileIdx: 5, tileFlags: 0, urgentOrDisabled: false, movableMarchFar: true);

                // Peer B (different _Entities.Count causes e2 to collide at rawIndex=42 -> MultiOccupantSentinel)
                dict[e2] = stTrue;
                fReg.Invoke(null, new object[] { e2, 42 });
                var arr = (IntPtr[])fArr.GetValue(null);
                Assert.Equal(new IntPtr(-1), arr[42]);

                // Peer B MUST return the exact same bool as Peer A (never diverge Phase-A vs Zone-0 routing!)
                bool needPeerB = SwarmAlgorithmicOptManager.NeedsKinematicEligibilityUpdate(
                    e1, rawIndex: 42, tileIdx: 5, tileFlags: 0, urgentOrDisabled: false, movableMarchFar: true);

                Assert.False(needPeerA);
                Assert.Equal(needPeerA, needPeerB);

                // Staged entity becoming urgent MUST return true on colliding peer too
                Assert.True(SwarmAlgorithmicOptManager.NeedsKinematicEligibilityUpdate(
                    e1, rawIndex: 42, tileIdx: 5, tileFlags: 0x01, urgentOrDisabled: true, movableMarchFar: false));

                // Unstaged entity at the colliding rawIndex MUST return false when shouldPark=false (urgent/near)
                var e3 = (DXVision.DXEntity)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(DXVision.DXEntity));
                e3.ID = 7000000000003UL;
                bool needUnstagedUrgent = SwarmAlgorithmicOptManager.NeedsKinematicEligibilityUpdate(
                    e3, rawIndex: 42, tileIdx: 5, tileFlags: 0x01, urgentOrDisabled: true, movableMarchFar: false);
                Assert.False(needUnstagedUrgent);
            }
            finally
            {
                fKinInfo.SetValue(null, prevKinInfo);
                fMask.SetValue(null, prevMask);
                fEngaged.SetValue(null, prevEngaged);
                SwarmAlgorithmicOptManager.Invalidate();
            }
        }

        private static bool StubKinInfoReader(DXVision.DXEntity e, out PointF dest, out float speed, out uint mask, out bool hasWp)
        {
            dest = PointF.Empty;
            speed = 1f;
            mask = 0u;
            hasWp = false;
            return true;
        }

        [Fact]
        public void ActiveUpdateEntityManager_OnEventOnUpdateSubscribed_DoesNotTriggerFullRebuild()
        {
            var tMgr = typeof(ActiveUpdateEntityManager);
            var fUsing = tMgr.GetField("_usingActiveList", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var fRebuild = tMgr.GetField("_needsRebuildNextTick", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var fPendingCnt = tMgr.GetField("_pendingAddCount", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

            bool prevDet = LockstepClock.IsDeterministicModeActive;
            bool prevLoad = LockstepClock.LoadingLevel;
            try
            {
                ActiveUpdateEntityManager.Invalidate();
                LockstepClock.EnableDeterministicSandbox(12345, 10000L);
                fUsing.SetValue(null, true);
                fRebuild.SetValue(null, false);

                var ent = (DXVision.DXEntity)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(DXVision.DXEntity));
                ent.ID = 7000000000099UL;

                ActiveUpdateEntityManager.OnEntityEventOnUpdateSubscribed(ent);

                Assert.False((bool)fRebuild.GetValue(null));
                Assert.True((int)fPendingCnt.GetValue(null) >= 1);
            }
            finally
            {
                ActiveUpdateEntityManager.Invalidate();
                LockstepClock.LoadingLevel = prevLoad;
                if (!prevDet) LockstepClock.DisableDeterministicSandbox();
            }
        }

        [Fact]
        public void PreviewFreeBuildingEnergy_IgnoresHoverBoundaryAndUsesClean4NeighborBfs()
        {
            // Clean 4-neighbor BFS: connected orthogonal bridge passes, diagonal-only island fails
            var grid = new ushort[16, 16];
            grid[2, 2] = 1; // CC
            grid[3, 2] = 1;
            grid[4, 2] = 2; // Connected Tesla Tower (self + CC)
            grid[5, 3] = 1; // Diagonal-only cell (not 4-connected to (4,2))

            var ccs = new List<Point> { new Point(2, 2) };
            Assert.True(TABCoopMod.Sync.CoopTechManager.HasCleanEnergyPathOnGrid(grid, 16, new Point(4, 2), ccs));
            Assert.False(TABCoopMod.Sync.CoopTechManager.HasCleanEnergyPathOnGrid(grid, 16, new Point(5, 3), ccs));

            // Active transferer at (4,2) with cleanVal=2 stays connected; cleanVal=1 disconnects (no self-power)
            bool bfsCalled = false;
            bool conn2 = TABCoopMod.Patches.Patch_Building_RefreshEnergy_PreviewFree.EvaluatePreviewFreeBuildingEnergy(
                inScene: true, isCommandCenter: false, oldConnected: true, transferRadius: 8, isBeingBuilt: false,
                cleanCellEnergy: 2u, forceCheck: true, isFrameMod180: false, mapChanges: 5u, buildingLastChanges: 4u,
                hasCleanPathToCc: () => { bfsCalled = true; return true; },
                out uint updChanges, out bool didUpdate);
            Assert.True(conn2);
            Assert.True(bfsCalled);
            Assert.True(didUpdate);
            Assert.Equal(5u, updChanges);

            bool conn1 = TABCoopMod.Patches.Patch_Building_RefreshEnergy_PreviewFree.EvaluatePreviewFreeBuildingEnergy(
                inScene: true, isCommandCenter: false, oldConnected: true, transferRadius: 8, isBeingBuilt: false,
                cleanCellEnergy: 1u, forceCheck: true, isFrameMod180: false, mapChanges: 5u, buildingLastChanges: 4u,
                hasCleanPathToCc: () => true,
                out _, out _);
            Assert.False(conn1);

            // Regular building (transferRadius=0) at cleanVal=1 stays connected even if another peer hovers a preview
            bool bldgConn = TABCoopMod.Patches.Patch_Building_RefreshEnergy_PreviewFree.EvaluatePreviewFreeBuildingEnergy(
                inScene: true, isCommandCenter: false, oldConnected: true, transferRadius: 0, isBeingBuilt: false,
                cleanCellEnergy: 1u, forceCheck: false, isFrameMod180: false, mapChanges: 5u, buildingLastChanges: 5u,
                hasCleanPathToCc: () => false,
                out _, out bool didUpdBldg);
            Assert.True(bldgConn);
            Assert.False(didUpdBldg);
        }

        [Fact]
        public void CleanEnergyGrid_BootstrapGuardAfterReset_PreventsPostInitBlackoutOnFirstTeslaTower()
        {
            // Regression test for commit 6985bff P0 bug: StartSurvivalAsync / StartCampaignMissionAsync called
            // FactionOwnershipTracker.Reset() -> CoopTechManager.Reset() -> ClearDeterministicEnergyGrid() AFTER
            // EnterGameView, leaving _realEnergyGrid == null until the first EnergyWoodTower completed.
            Assert.True(TABCoopMod.Sync.CoopTechManager.ShouldBootstrapCleanEnergyGridBeforeDelta(null, 64, energyInitDone: true));
            Assert.False(TABCoopMod.Sync.CoopTechManager.ShouldBootstrapCleanEnergyGridBeforeDelta(null, 64, energyInitDone: false));
            Assert.True(TABCoopMod.Sync.CoopTechManager.ShouldBootstrapCleanEnergyGridBeforeDelta(new ushort[32, 32], 64, energyInitDone: true));
            Assert.False(TABCoopMod.Sync.CoopTechManager.ShouldBootstrapCleanEnergyGridBeforeDelta(new ushort[64, 64], 64, energyInitDone: true));

            TABCoopMod.Sync.CoopTechManager.ClearDeterministicEnergyGrid();
            try
            {
                // 1. After post-load Reset (tes == 0), mirror is null -> TryGetCleanEnergyCount returns false (vanilla fallback).
                Assert.False(TABCoopMod.Sync.CoopTechManager.TryGetCleanEnergyCount(10, 10, out _));

                // 2. Simulate live MapLayers.EnergyGrid after CC (16,16) + first EnergyWoodTower (24,16) completes:
                //    Sawmill at (10,16) and Quarry at (16,10) are inside CC's circle (val=1), outside the new tower's circle;
                //    CC at (16,16) and overlap bridge (17..23,16) have val >= 1; Tower at (24,16) has val=2.
                var liveGrid = new uint[64, 64];
                for (int x = 6; x <= 26; x++)
                    for (int y = 6; y <= 26; y++)
                        liveGrid[x, y] = 1u;
                liveGrid[24, 16] = 2u; // CC + self

                // Bootstrapping from liveGrid preserves CC + Sawmill + Quarry + TeslaTower (never all-zero blackout).
                TABCoopMod.Sync.CoopTechManager.SnapshotCleanEnergyGridFrom(liveGrid);

                Assert.True(TABCoopMod.Sync.CoopTechManager.TryGetCleanEnergyCount(10, 16, out uint sawmillVal));
                Assert.Equal(1u, sawmillVal);
                Assert.True(TABCoopMod.Sync.CoopTechManager.TryGetCleanEnergyCount(16, 10, out uint quarryVal));
                Assert.Equal(1u, quarryVal);
                Assert.True(TABCoopMod.Sync.CoopTechManager.TryGetCleanEnergyCount(24, 16, out uint towerVal));
                Assert.Equal(2u, towerVal);

                // When mapChanges increments 1 -> 2 after first Tesla Tower finishes, Sawmill & Quarry MUST stay powered!
                var ccCells = new List<Point> { new Point(16, 16) };
                var fMirror = typeof(TABCoopMod.Sync.CoopTechManager).GetField("_realEnergyGrid", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                var mirror = (ushort[,])fMirror.GetValue(null);
                Assert.NotNull(mirror);

                bool sawmillConn = TABCoopMod.Patches.Patch_Building_RefreshEnergy_PreviewFree.EvaluatePreviewFreeBuildingEnergy(
                    inScene: true, isCommandCenter: false, oldConnected: true, transferRadius: 0, isBeingBuilt: false,
                    cleanCellEnergy: sawmillVal, forceCheck: false, isFrameMod180: true, mapChanges: 2u, buildingLastChanges: 1u,
                    hasCleanPathToCc: () => TABCoopMod.Sync.CoopTechManager.HasCleanEnergyPathOnGrid(mirror, 64, new Point(10, 16), ccCells),
                    out uint updSawmill, out bool didUpdSawmill);
                Assert.True(sawmillConn);
                Assert.True(didUpdSawmill);
                Assert.Equal(2u, updSawmill);

                bool quarryConn = TABCoopMod.Patches.Patch_Building_RefreshEnergy_PreviewFree.EvaluatePreviewFreeBuildingEnergy(
                    inScene: true, isCommandCenter: false, oldConnected: true, transferRadius: 0, isBeingBuilt: false,
                    cleanCellEnergy: quarryVal, forceCheck: false, isFrameMod180: true, mapChanges: 2u, buildingLastChanges: 1u,
                    hasCleanPathToCc: () => TABCoopMod.Sync.CoopTechManager.HasCleanEnergyPathOnGrid(mirror, 64, new Point(16, 10), ccCells),
                    out uint updQuarry, out bool didUpdQuarry);
                Assert.True(quarryConn);
                Assert.True(didUpdQuarry);
                Assert.Equal(2u, updQuarry);
            }
            finally
            {
                TABCoopMod.Sync.CoopTechManager.ClearDeterministicEnergyGrid();
            }
        }

        [Fact]
        public void CommandReplayVfxRewind_AlignsViewingAndNonViewingCallbackScopes()
        {
            bool prevDet = LockstepClock.IsDeterministicModeActive;
            try
            {
                LockstepClock.EnableDeterministicSandbox(20270101, 10000L);

                // Peer A (viewing cell): 4 VFX arg draws then rewind on entering VisualEffects.#=zyruJg$0=
                LockstepClock.PushRngScope(90001UL, LockstepClock.RngDomainTag.CommandReplay);
                try
                {
                    for (int i = 0; i < 4; i++)
                        LockstepClock.TryNextScopedRandomUInt(out _);
                    LockstepClock.RewindCommandReplayVfxArgDrawsIfAtStart();
                    Assert.True(LockstepClock.TryCaptureCurrentRngScopeForCallback(out ulong cbScopePeerA));

                    // Peer B (not viewing cell): 0 VFX arg draws
                    LockstepClock.PushRngScope(90001UL, LockstepClock.RngDomainTag.CommandReplay);
                    try
                    {
                        Assert.True(LockstepClock.TryCaptureCurrentRngScopeForCallback(out ulong cbScopePeerB));
                        Assert.Equal(cbScopePeerA, cbScopePeerB);
                    }
                    finally { LockstepClock.PopRngScope(); }
                }
                finally { LockstepClock.PopRngScope(); }

                // Non-CommandReplay domain MUST NOT be rewound
                LockstepClock.PushRngScope(90001UL, LockstepClock.RngDomainTag.BehaviourRun);
                try
                {
                    LockstepClock.TryNextScopedRandomUInt(out _);
                    LockstepClock.RewindCommandReplayVfxArgDrawsIfAtStart();
                    Assert.True(LockstepClock.TryCaptureCurrentRngScopeForCallback(out ulong cbAfterDraw));

                    LockstepClock.PushRngScope(90001UL, LockstepClock.RngDomainTag.BehaviourRun);
                    try
                    {
                        Assert.True(LockstepClock.TryCaptureCurrentRngScopeForCallback(out ulong cbFresh));
                        Assert.NotEqual(cbFresh, cbAfterDraw);
                    }
                    finally { LockstepClock.PopRngScope(); }
                }
                finally { LockstepClock.PopRngScope(); }
            }
            finally
            {
                if (!prevDet) LockstepClock.DisableDeterministicSandbox();
            }
        }

        [Fact]
        public void SewerGateTeleport_ExitPointIsDeterministicAndWithinBounds()
        {
            bool prevDet = LockstepClock.IsDeterministicModeActive;
            try
            {
                LockstepClock.EnableDeterministicSandbox(20270101, 10000L);
                PointF dest = new PointF(120.5f, 88.5f);
                PointF p1 = DeterministicSewerGateTeleportPatch.ComputeDeterministicExitPoint(dest, 555001UL);
                PointF p2 = DeterministicSewerGateTeleportPatch.ComputeDeterministicExitPoint(dest, 555001UL);
                Assert.Equal(p1, p2);
                Assert.InRange(p1.X, dest.X - 0.301f, dest.X + 0.301f);
                Assert.InRange(p1.Y, dest.Y - 0.301f, dest.Y + 0.301f);
            }
            finally
            {
                if (!prevDet) LockstepClock.DisableDeterministicSandbox();
            }
        }

        [Fact]
        public void CheckFastObjectVisibilityTranspiler_ReplacesOobCellClampAndSkipsInDeterministicMode()
        {
            var mOrig = HarmonyLib.AccessTools.DeclaredMethod(typeof(DXVision.DXEntity), "CheckFastObjectVisibility", Type.EmptyTypes);
            Assert.NotNull(mOrig);
            var origIns = HarmonyLib.PatchProcessor.GetOriginalInstructions(mOrig);
            var outIns = new List<HarmonyLib.CodeInstruction>(
                EntityCheckFastObjectVisibilityNoMutateTranspiler.Transpiler(origIns));

            var mSetCell = HarmonyLib.AccessTools.PropertySetter(typeof(DXVision.DXEntity), nameof(DXVision.DXEntity.Cell));
            var mSafe = HarmonyLib.AccessTools.Method(
                typeof(EntityCheckFastObjectVisibilityNoMutateTranspiler),
                nameof(EntityCheckFastObjectVisibilityNoMutateTranspiler.SafeSetOobCellInVisibilityCheck),
                new[] { typeof(DXVision.DXEntity), typeof(Point) });

            int remainingSetCell = 0;
            int safeCalls = 0;
            for (int i = 0; i < outIns.Count; i++)
            {
                if (Equals(outIns[i].operand, mSetCell)) remainingSetCell++;
                if (Equals(outIns[i].operand, mSafe)) safeCalls++;
            }
            Assert.Equal(0, remainingSetCell);
            Assert.Equal(1, safeCalls);

            bool prevDet = LockstepClock.IsDeterministicModeActive;
            try
            {
                LockstepClock.EnableDeterministicSandbox(20270101, 10000L);
                var ent = (DXVision.DXEntity)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(DXVision.DXEntity));
                var fCell = HarmonyLib.AccessTools.Field(typeof(DXVision.DXEntity), "_Cell");
                fCell.SetValue(ent, new Point(-5, -5));
                EntityCheckFastObjectVisibilityNoMutateTranspiler.SafeSetOobCellInVisibilityCheck(ent, new Point(0, 0));
                Assert.Equal(new Point(-5, -5), (Point)fCell.GetValue(ent));
            }
            finally
            {
                if (!prevDet) LockstepClock.DisableDeterministicSandbox();
            }
        }

        [Fact]
        public void LiveSavePaths_DoNotFlushM6OrDormantState_AndRestoreHelpersAreNonDestructive()
        {
            const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            const System.Reflection.BindingFlags FI = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;

            var mFlushKin = typeof(SwarmAlgorithmicOptManager).GetMethod("FlushAllKinematicBodiesToPhysics", F);
            var mFlushDorm = typeof(ZombieSimulationLodManager).GetMethod("FlushAllDormantBucketsAndRestoreMasks", F);
            Assert.NotNull(mFlushKin);
            Assert.NotNull(mFlushDorm);

            var saveMethods = new[]
            {
                HarmonyLib.AccessTools.DeclaredMethod(typeof(LockstepClock), "CaptureCurrentSavePayload"),
                HarmonyLib.AccessTools.DeclaredMethod(typeof(TABCoopMod.Core.GameBridge), "WriteSaveFile"),
                HarmonyLib.AccessTools.DeclaredMethod(typeof(TABCoopMod.Core.GameBridge), "SaveCurrentLevelAndExit"),
            };
            foreach (var sm in saveMethods)
            {
                Assert.NotNull(sm);
                var ins = HarmonyLib.PatchProcessor.GetOriginalInstructions(sm);
                Assert.DoesNotContain(ins, ci => Equals(ci.operand, mFlushKin));
                Assert.DoesNotContain(ins, ci => Equals(ci.operand, mFlushDorm));
            }

            // Verify SwarmAlgorithmicOptManager.TryGetParkedRestoreState is non-destructive
            var tOpt = typeof(SwarmAlgorithmicOptManager);
            var fEngaged = tOpt.GetField("_farKinematicEngaged", F);
            var fKinDict = tOpt.GetField("_kinematicByEntity", F);
            var fKinCount = tOpt.GetField("_kinematicCount", F);
            var tParked = tOpt.GetNestedType("ParkedKinematicBody", System.Reflection.BindingFlags.NonPublic);
            var dictKin = (System.Collections.IDictionary)fKinDict.GetValue(null);

            var prevEngaged = fEngaged.GetValue(null);
            var prevKinCount = fKinCount.GetValue(null);

            // Verify ZombieSimulationLodManager.TryGetDormantRestoreState is non-destructive
            var tLod = typeof(ZombieSimulationLodManager);
            var fDormDict = tLod.GetField("_dormantParkedBodies", F);
            var fDormOffMap = tLod.GetField("_dormantOffMapCount", F);
            var tDormState = tLod.GetNestedType("DormantParkedState", System.Reflection.BindingFlags.NonPublic);
            var dictDorm = (System.Collections.IDictionary)fDormDict.GetValue(null);
            var prevDormOffMap = fDormOffMap.GetValue(null);

            var eKin = (DXVision.DXEntity)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(DXVision.DXEntity));
            var eUnparked = (DXVision.DXEntity)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(DXVision.DXEntity));
            var eDorm = (DXVision.DXEntity)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(DXVision.DXEntity));

            try
            {
                var pActive = Activator.CreateInstance(tParked);
                tParked.GetField("Entity", FI).SetValue(pActive, eKin);
                tParked.GetField("OrigCollisionMask", FI).SetValue(pActive, 0x12345678u);
                tParked.GetField("Unparked", FI).SetValue(pActive, false);

                var pUnparked = Activator.CreateInstance(tParked);
                tParked.GetField("Entity", FI).SetValue(pUnparked, eUnparked);
                tParked.GetField("OrigCollisionMask", FI).SetValue(pUnparked, 0x11111111u);
                tParked.GetField("Unparked", FI).SetValue(pUnparked, true);

                dictKin[eKin] = pActive;
                dictKin[eUnparked] = pUnparked;
                fKinCount.SetValue(null, dictKin.Count);
                fEngaged.SetValue(null, true);

                Assert.True(SwarmAlgorithmicOptManager.TryGetParkedRestoreState(eKin, out uint m6Mask, out bool m6Restore));
                Assert.Equal(0x12345678u, m6Mask);
                Assert.True(m6Restore);
                Assert.False(SwarmAlgorithmicOptManager.TryGetParkedRestoreState(eUnparked, out _, out _));
                Assert.True((bool)fEngaged.GetValue(null));
                Assert.True(dictKin.Contains(eKin));

                object dState = Activator.CreateInstance(tDormState);
                tDormState.GetField("OrigMask", FI).SetValue(dState, 0x87654321u);
                tDormState.GetField("ParkedOffMap", FI).SetValue(dState, true);
                dictDorm[eDorm] = dState;
                fDormOffMap.SetValue(null, 1);

                Assert.True(ZombieSimulationLodManager.TryGetDormantRestoreState(eDorm, out uint dormMask, out bool dormOffMap));
                Assert.Equal(0x87654321u, dormMask);
                Assert.True(dormOffMap);
                Assert.True(dictDorm.Contains(eDorm));
                Assert.Equal(1, (int)fDormOffMap.GetValue(null));
            }
            finally
            {
                dictKin.Remove(eKin);
                dictKin.Remove(eUnparked);
                fKinCount.SetValue(null, prevKinCount);
                fEngaged.SetValue(null, prevEngaged);
                dictDorm.Remove(eDorm);
                fDormOffMap.SetValue(null, prevDormOffMap);
            }
        }

        private sealed class StubActiveTransport : TABCoopMod.Networking.INetworkTransport
        {
            private static readonly List<TABCoopMod.Networking.PeerInfo> EmptyPeers = new List<TABCoopMod.Networking.PeerInfo>(0);
            public bool IsActive { get; private set; } = true;
            public bool IsHost => true;
            public byte LocalPlayerId => 1;
            public IReadOnlyList<TABCoopMod.Networking.PeerInfo> ConnectedPeers => EmptyPeers;
            public event Action<byte, TABCoopMod.Networking.PacketType, System.IO.BinaryReader> OnPacketReceived { add { } remove { } }
            public event Action<TABCoopMod.Networking.PeerInfo> OnPeerConnected { add { } remove { } }
            public event Action<byte> OnPeerDisconnected { add { } remove { } }
            public event Action<string, string, string> OnVersionMismatch { add { } remove { } }
            public void StartHost(int maxPlayers = 3) { }
            public void ConnectToHost(string targetAddressOrSteamId) { }
            public void SendToPeer(byte targetPlayerId, TABCoopMod.Networking.SendChannel channel, TABCoopMod.Networking.PacketType type, Action<System.IO.BinaryWriter> writePayload) { }
            public void Broadcast(TABCoopMod.Networking.SendChannel channel, TABCoopMod.Networking.PacketType type, Action<System.IO.BinaryWriter> writePayload) { }
            public void PollEvents() { }
            public void SyncPeers(IEnumerable<TABCoopMod.Networking.PeerInfo> peers) { }
            public void DisconnectPeer(byte playerId) { }
            public void OnReturningToLobby() { }
            public void Dispose() { IsActive = false; }
        }
    }
}
