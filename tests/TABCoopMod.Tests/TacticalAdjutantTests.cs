using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using TABCoopMod.AI;
using TABCoopMod.Core;
using TABCoopMod.Sync;
using TABCoopMod.UI;
using Xunit;

namespace TABCoopMod.Tests
{
    public sealed class TacticalAdjutantTests
    {
        private static string FindGoldenFixturePath()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            for (int depth = 0; depth < 7 && !string.IsNullOrEmpty(dir); depth++)
            {
                string cand = Path.Combine(dir, "tests", "TABCoopMod.Tests", "Fixtures", "micro_v4_golden.bin");
                if (File.Exists(cand)) return cand;
                string candLocal = Path.Combine(dir, "Fixtures", "micro_v4_golden.bin");
                if (File.Exists(candLocal)) return candLocal;
                dir = Path.GetDirectoryName(dir);
            }
            throw new FileNotFoundException("Could not locate Fixtures/micro_v4_golden.bin");
        }

        [Fact]
        public void TacticalMicroPolicyNet_V4EquivariantWeights_MatchOnnxRuntimeGoldenLogits()
        {
            TacticalMicroPolicyNet net = TacticalMicroPolicyNet.Default;
            Assert.NotNull(net);
            Assert.Equal(2u, net.BinaryFormatVersion);
            Assert.Equal(329820, net.ParameterCount);

            byte[] raw = File.ReadAllBytes(FindGoldenFixturePath());
            using (var ms = new MemoryStream(raw))
            using (var br = new BinaryReader(ms))
            {
                byte[] magic = br.ReadBytes(4);
                Assert.Equal((byte)'T', magic[0]);
                Assert.Equal((byte)'B', magic[1]);
                Assert.Equal((byte)'M', magic[2]);
                Assert.Equal((byte)'G', magic[3]);

                int n = (int)br.ReadUInt32();
                Assert.Equal(16, n);

                float[] sf = ReadFloats(br, n * TacticalMicroPolicyNet.SelfFeatDim);
                float[] et = ReadFloats(br, n * TacticalMicroPolicyNet.KEnemy * TacticalMicroPolicyNet.EnemyFeatDim);
                bool[] em = ReadBools(br, n * TacticalMicroPolicyNet.KEnemy);
                float[] at = ReadFloats(br, n * TacticalMicroPolicyNet.KAlly * TacticalMicroPolicyNet.AllyFeatDim);
                bool[] am = ReadBools(br, n * TacticalMicroPolicyNet.KAlly);
                float[] bt = ReadFloats(br, n * TacticalMicroPolicyNet.KBldg * TacticalMicroPolicyNet.BldgFeatDim);
                bool[] bm = ReadBools(br, n * TacticalMicroPolicyNet.KBldg);
                float[] expected = ReadFloats(br, n * TacticalMicroPolicyNet.NumMicroActions);

                float[] actual = new float[n * TacticalMicroPolicyNet.NumMicroActions];
                var ws = new TacticalMicroPolicyNet.Workspace();
                net.EvaluateBatch(n, sf, et, em, at, am, bt, bm, actual, ws);

                float maxDiff = 0f;
                for (int i = 0; i < expected.Length; i++)
                {
                    float diff = Math.Abs(expected[i] - actual[i]);
                    if (diff > maxDiff) maxDiff = diff;
                }

                Assert.True(maxDiff < 1e-4f, $"Expected max float32 diff < 1e-4 vs ONNX Runtime across 16 cases (incl. empty masks), got {maxDiff:E6}");
            }
        }

        [Fact]
        public void NaturalChokeDetector_StrictlyRespectsFogOfWar_AndSnapsExploredBottlenecks()
        {
            const int N = 128;
            var origin = new PointF(64f, 64f);

            // Narrow East bottleneck at x = 78..82 (y = 61..67 open width ~6, cliffs outside y < 61 and y > 67)
            bool IsBlocked(int x, int y)
            {
                if (x >= 77 && x <= 83 && (y <= 60 || y >= 68))
                    return true;
                return false;
            }

            // 1. When x >= 74 is still unexplored black fog, detector MUST NOT peek through fog!
            var hiddenChokes = NaturalChokeDetector.ExtractFogHonestNaturalChokes(
                N,
                origin,
                isExploredCell: (x, y) => x < 74,
                isBlockedCell: IsBlocked);
            Assert.Empty(hiddenChokes);

            // 2. Once explored past the bottleneck (x <= 92), detector extracts and snaps the East choke mouth!
            var exploredChokes = NaturalChokeDetector.ExtractFogHonestNaturalChokes(
                N,
                origin,
                isExploredCell: (x, y) => x <= 92,
                isBlockedCell: IsBlocked);
            Assert.NotEmpty(exploredChokes);
            Assert.Contains(exploredChokes, c => c.X >= 76f && c.X <= 84f && Math.Abs(c.Y - 64f) <= 2.5f && c.Width <= 9.0f);

            var outerR = new float[] { 8f, 8f, 8f, 8f, 8f, 8f, 8f };
            var snapped = NaturalChokeDetector.SnapSectorAnchorsToNaturalChokes(exploredChokes, outerR, 7, maxAnchorRadius: 28f);
            Assert.Contains(snapped, s => s.HasValue && Math.Abs(s.Value.Y - 64f) <= 2.5f);
        }

        [Fact]
        public void Compute8RayPassability_Encodes3TierFogAnd1SlotSolidBuildingFold()
        {
            const int N = 128;
            var uPos = new PointF(64f, 64f);
            float[] rays = new float[8];

            // dir=0 (+X): open watched street -> 1.00
            // dir=2 (+Y): solid buildings at both 2.5c and 5.5c in watched vision -> folded to 1 slot = 2/3 (0.6667)
            // dir=4 (-X): explored gray fog (not watched) -> 0.45
            // dir=6 (-Y): unexplored black fog -> 0.30
            var solidObs = new List<TacticalAdjutantManager.SolidBldgObstacle>
            {
                new TacticalAdjutantManager.SolidBldgObstacle { X = 64f, Y = 66.5f, RadiusSq = 1.82f },
                new TacticalAdjutantManager.SolidBldgObstacle { X = 64f, Y = 69.5f, RadiusSq = 1.82f }
            };

            TacticalAdjutantManager.Compute8RayPassability(
                uPos,
                N,
                isTerrainPassable: (x, y) => true,
                isExplored: (x, y) => y >= 60, // -Y (y < 60) is unexplored black fog
                isWatched: (x, y) => x >= 60 && y >= 60, // -X (x < 60) is explored gray fog
                solidObstacles: solidObs,
                outBuf: rays,
                outOffset: 0);

            Assert.InRange(rays[0], 0.99f, 1.01f);           // Bright open street
            Assert.InRange(rays[2], 0.66f, 0.675f);          // Near+mid solid buildings folded to exactly 1 slot (2/3)
            Assert.InRange(rays[4], 0.44f, 0.46f);           // Gray fog (0.45) strictly below inner street (0.67)
            Assert.InRange(rays[6], 0.29f, 0.31f);           // Black fog (0.30) strictly below gray fog (0.45)
            Assert.True(rays[2] > rays[4] && rays[4] > rays[6]);
        }

        [Fact]
        public void TrySelectSafeKiteVector_BlocksOutwardLeapfrogEvenWhenLit_AndFallsBackWhenCornered()
        {
            // Base at (50, 50), perimeter unit at (62, 50) (d_cc = 12c, inward = -X = dir 4).
            var anchorHome = new PointF(50f, 50f);
            var unitPos = new PointF(62f, 50f);

            // 1. Outward ray dir=0 (+X) is brightly lit (1.0f, e.g. by adjacent Ranger WatchRange),
            //    yet perimeter unit MUST NOT leapfrog radially outward; must redirect genuinely inward (outDx < 0)!
            float[] litAllRays = { 1.00f, 1.00f, 1.00f, 1.00f, 1.00f, 1.00f, 1.00f, 1.00f };
            var outerZombie = new List<TacticalAdjutantManager.EnemyObsItem>
            {
                new TacticalAdjutantManager.EnemyObsItem { Id = 1UL, X = 65.0f, Y = 50.0f, EType = 1, Awake = true }
            };
            bool ok1 = TacticalAdjutantManager.TrySelectSafeKiteVector(
                unitPos, anchorHome, desiredDir: 0, hpRatio: 0.50f,
                raysBuf: litAllRays, raysOffset: 0, enemies: outerZombie,
                isStepWalkable: (rx, ry) => true, out float dx1, out float dy1);
            Assert.True(ok1);
            Assert.True(dx1 < -0.25f, $"Expected genuinely inward deflection toward CC (-X), got ({dx1:F2}, {dy1:F2})");

            // 2. Outward gray-fog ray (0.633f < 0.75f) redirects inward to clear watched ray!
            float[] grayFogRays = { 0.633f, 0.633f, 0.90f, 1.00f, 1.00f, 0.95f, 0.85f, 0.633f };
            bool ok2 = TacticalAdjutantManager.TrySelectSafeKiteVector(
                unitPos, anchorHome, desiredDir: 0, hpRatio: 0.60f,
                raysBuf: grayFogRays, raysOffset: 0, enemies: outerZombie,
                isStepWalkable: (rx, ry) => true, out float dx2, out float dy2);
            Assert.True(ok2);
            Assert.True(dx2 < -0.25f);

            // 3. Cornered on perimeter with enemy directly between unit & CC and all inward steps blocked ->
            //    returns false so caller drops to MoveAtkPos (stand & shoot) instead of running blind outward!
            var blockingZombie = new List<TacticalAdjutantManager.EnemyObsItem>
            {
                new TacticalAdjutantManager.EnemyObsItem { Id = 2UL, X = 59.5f, Y = 50.0f, EType = 1, Awake = true }
            };
            float[] blockedInwardRays = { 1.00f, 1.00f, 0.10f, 0.10f, 0.10f, 0.10f, 0.10f, 1.00f };
            bool ok3 = TacticalAdjutantManager.TrySelectSafeKiteVector(
                unitPos, anchorHome, desiredDir: 0, hpRatio: 0.55f,
                raysBuf: blockedInwardRays, raysOffset: 0, enemies: blockingZombie,
                isStepWalkable: (rx, ry) => rx > 0f, out _, out _);
            Assert.False(ok3);
        }

        [Fact]
        public void SelectSectorAnchorIndex_OverridesOuterCalmBuilding_WhenInnerBuildingIsThreatenedOrBitten()
        {
            var calmSector = new List<TacticalAdjutantManager.SectorBuildingCandidate>
            {
                new TacticalAdjutantManager.SectorBuildingCandidate
                {
                    DistOrigin = 8f,
                    MinMobileEd = 18f,
                    Bldg = new TacticalAdjutantManager.BldgObsItem { Id = 1, TypeName = "Tent", X = 58f, Y = 50f, HpRatio = 1f, UnderAtk = 0f }
                },
                new TacticalAdjutantManager.SectorBuildingCandidate
                {
                    DistOrigin = 19f,
                    MinMobileEd = 14f,
                    Bldg = new TacticalAdjutantManager.BldgObsItem { Id = 2, TypeName = "TeslaTower", X = 69f, Y = 50f, HpRatio = 1f, UnderAtk = 0f }
                }
            };
            int calmIdx = TacticalAdjutantManager.SelectSectorAnchorIndex(calmSector, out _, out float calmUa, out float calmEd);
            Assert.Equal(1, calmIdx); // Calm sector picks outermost TeslaTower
            Assert.Equal(0f, calmUa);
            Assert.Equal(14f, calmEd);

            // Inner Tent gets bitten while outer TeslaTower stays calm -> MUST override anchor onto inner Tent (index 0)!
            var bittenSector = new List<TacticalAdjutantManager.SectorBuildingCandidate>
            {
                new TacticalAdjutantManager.SectorBuildingCandidate
                {
                    DistOrigin = 8f,
                    MinMobileEd = 2.0f,
                    Bldg = new TacticalAdjutantManager.BldgObsItem { Id = 1, TypeName = "Tent", X = 58f, Y = 50f, HpRatio = 0.7f, UnderAtk = 1.0f }
                },
                new TacticalAdjutantManager.SectorBuildingCandidate
                {
                    DistOrigin = 19f,
                    MinMobileEd = 15f,
                    Bldg = new TacticalAdjutantManager.BldgObsItem { Id = 2, TypeName = "TeslaTower", X = 69f, Y = 50f, HpRatio = 1f, UnderAtk = 0f }
                }
            };
            int bittenIdx = TacticalAdjutantManager.SelectSectorAnchorIndex(bittenSector, out _, out float bitUa, out float bitEd);
            Assert.Equal(0, bittenIdx);
            Assert.Equal(1.0f, bitUa);
            Assert.Equal(2.0f, bitEd);
        }

        [Fact]
        public void HasClearShot_BittenBuildingAntiHolster_AndNudgeOffSolidBuilding_WorkAsExpected()
        {
            // 1. Line-of-fire tree/rock obstruction check
            Assert.True(TacticalAdjutantManager.HasClearShot(50f, 50f, 56f, 50f, (x, y) => true));
            Assert.False(TacticalAdjutantManager.HasClearShot(50f, 50f, 56f, 50f, (x, y) => !(x == 53 && y == 50)));

            // 2. Bitten-building anti-holster blocks holstering when hp >= 0.35 and zombie <= 4.2c from building,
            //    but allows critically wounded (< 0.35 HP) units to keep holstered escape!
            var enemies = new List<TacticalAdjutantManager.EnemyObsItem>
            {
                new TacticalAdjutantManager.EnemyObsItem { Id = 10UL, X = 55f, Y = 50f, EType = 0, MinBldgDist = 2.5f }
            };
            var bldgs = new List<TacticalAdjutantManager.BldgObsItem>
            {
                new TacticalAdjutantManager.BldgObsItem { Id = 20UL, TypeName = "Tent", X = 57.5f, Y = 50f, HpRatio = 0.8f, UnderAtk = 1.0f }
            };
            bool blockMidHp = TacticalAdjutantManager.ShouldBlockHolsterForBittenBuilding(
                new PointF(51f, 50f), hpRatio: 0.55f, unitRange: 6.0f, silenceRetreating: false, awayHaz: false,
                ccPos: new PointF(45f, 50f), ccInScope: true, ccUnderAtk: 0f, scopeBldgs: bldgs, enemies: enemies,
                out PointF biterPos, out float biterDist);
            Assert.True(blockMidHp);
            Assert.Equal(55f, biterPos.X);
            Assert.InRange(biterDist, 3.9f, 4.1f);

            bool blockCritHp = TacticalAdjutantManager.ShouldBlockHolsterForBittenBuilding(
                new PointF(51f, 50f), hpRatio: 0.25f, unitRange: 6.0f, silenceRetreating: false, awayHaz: false,
                ccPos: new PointF(45f, 50f), ccInScope: true, ccUnderAtk: 0f, scopeBldgs: bldgs, enemies: enemies,
                out _, out _);
            Assert.False(blockCritHp);

            // 3. Solid building center waypoint nudge (< 1.30c -> 1.55c)
            var obs = new List<TacticalAdjutantManager.SolidBldgObstacle>
            {
                new TacticalAdjutantManager.SolidBldgObstacle { X = 60f, Y = 60f, RadiusSq = 1.82f }
            };
            PointF nudged = TacticalAdjutantManager.NudgeOffSolidBuilding(new PointF(60.5f, 60f), new PointF(55f, 60f), 128, obs);
            Assert.True(Math.Abs(nudged.X - 60f) >= 1.50f);
        }

        [Fact]
        public void TacticalAdjutantManager_IndexedHumanHierarchyAndSquadLifecycle_WorkCleanly()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            // Verify indexed TypeHumanArmyUnit & TypeHuman cover all controllable player combat units (including mechs/mutants/heroes)
            // while TypeHumanArmyUnit also excludes thousands of late-game Colonists and Zombie!
            Assert.NotNull(GameBridge.TypeHumanArmyUnit);
            Assert.NotNull(GameBridge.TypeHuman);
            foreach (string uName in new[] { "Ranger", "SoldierRegular", "Sniper", "Lucifer", "Thanatos", "Titan", "Mutant", "Hero" })
            {
                Type ut = GameBridge.GameAssembly.GetType("ZX.Entities." + uName);
                Assert.NotNull(ut);
                Assert.True(GameBridge.TypeHumanArmyUnit.IsAssignableFrom(ut), $"Expected TypeHumanArmyUnit.IsAssignableFrom({uName})");
                Assert.True(GameBridge.TypeHuman.IsAssignableFrom(ut), $"Expected TypeHuman.IsAssignableFrom({uName})");
                Assert.Equal(uName, TacticalAdjutantManager.GetCachedTypeName(ut));
            }
            Assert.False(GameBridge.TypeHumanArmyUnit.IsAssignableFrom(GameBridge.TypeColonist));
            Assert.False(GameBridge.TypeHumanArmyUnit.IsAssignableFrom(GameBridge.TypeZombie));
            Assert.False(GameBridge.TypeHuman.IsAssignableFrom(GameBridge.TypeZombie));

            Assert.Equal(0, TacticalAdjutantManager.GetCachedZombieEType(GameBridge.TypeZombieWeakA));
            Assert.Equal(1, TacticalAdjutantManager.GetCachedZombieEType(GameBridge.TypeZombieMediumA));
            Assert.Equal(2, TacticalAdjutantManager.GetCachedZombieEType(GameBridge.TypeZombieStrongA));
            Assert.Equal(3, TacticalAdjutantManager.GetCachedZombieEType(GameBridge.TypeZombieVenom));
            Assert.Equal(4, TacticalAdjutantManager.GetCachedZombieEType(GameBridge.TypeZombieHarpy));
            Assert.Equal(5, TacticalAdjutantManager.GetCachedZombieEType(GameBridge.TypeZombieMutant));
            Assert.Equal(6, TacticalAdjutantManager.GetCachedZombieEType(GameBridge.TypeZombieGiant));

            TacticalAdjutantManager.Reset();

            const BindingFlags StaticNonPublic = BindingFlags.NonPublic | BindingFlags.Static;
            var squadsList = (List<AdjutantSquad>)typeof(TacticalAdjutantManager)
                .GetField("_squads", StaticNonPublic).GetValue(null);
            var unitMap = (Dictionary<ulong, int>)typeof(TacticalAdjutantManager)
                .GetField("_unitToSquadId", StaticNonPublic).GetValue(null);

            var sq1 = new AdjutantSquad { Id = 1, Mode = AdjutantSquadMode.SemiAuto, AutoAcceptNewUnits = true, SoftCap = 6 };
            sq1.UnitIds.Add(1001UL);
            unitMap[1001UL] = 1;
            squadsList.Add(sq1);

            var sq2 = new AdjutantSquad { Id = 2, Mode = AdjutantSquadMode.SemiAuto, AutoAcceptNewUnits = false, SoftCap = 6 };
            sq2.UnitIds.Add(1002UL);
            unitMap[1002UL] = 2;
            squadsList.Add(sq2);

            // Sector radius bounds strictly clamp within [12, 36]
            TacticalAdjutantManager.AssignSquadSector(1, new PointF(120f, 130f), 5f);
            Assert.True(sq1.HasCustomSector);
            Assert.Equal(TacticalAdjutantManager.MinSectorRadius, sq1.SectorRadius);

            TacticalAdjutantManager.AdjustSquadSectorRadius(1, 99f);
            Assert.Equal(TacticalAdjutantManager.MaxSectorRadius, sq1.SectorRadius);

            // Mode cycling: SemiAuto -> LocalAssist (auto-disables recruit beacon) -> Paused -> SemiAuto
            TacticalAdjutantManager.CycleSquadMode(1);
            Assert.Equal(AdjutantSquadMode.LocalAssist, sq1.Mode);
            Assert.False(sq1.AutoAcceptNewUnits);

            TacticalAdjutantManager.CycleSquadMode(1);
            Assert.Equal(AdjutantSquadMode.Paused, sq1.Mode);

            TacticalAdjutantManager.CycleSquadMode(1);
            Assert.Equal(AdjutantSquadMode.SemiAuto, sq1.Mode);

            // Tower garrison notification suspends squad unit en route without detaching (even when permanent RMB release is enabled)
            bool prevPermPref = LocalPreferencesStore.AdjutantPermanentReleaseOnRightClick;
            try
            {
                LocalPreferencesStore.SetAdjutantPermanentReleaseOnRightClick(true, persist: false);
                TacticalAdjutantManager.NotifyLocalPlayerTowerGarrisonOrder(new[] { 1001UL });
                Assert.True(TacticalAdjutantManager.TryGetUnitSquad(1001UL, out var stillSq, out bool suspended));
                Assert.Same(sq1, stillSq);
                Assert.True(suspended);
            }
            finally
            {
                LocalPreferencesStore.SetAdjutantPermanentReleaseOnRightClick(prevPermPref, persist: false);
            }

            // StopSession wipes all squads, mappings, and panel state
            CoopSessionManager.StopSession();
            Assert.Empty(TacticalAdjutantManager.Squads);
            Assert.False(TacticalAdjutantManager.TryGetUnitSquad(1001UL, out _, out _));
            Assert.False(TacticalAdjutantPanel.IsDrawerOpen);
        }

        private static float[] ReadFloats(BinaryReader br, int count)
        {
            byte[] bytes = br.ReadBytes(count * sizeof(float));
            float[] arr = new float[count];
            Buffer.BlockCopy(bytes, 0, arr, 0, bytes.Length);
            return arr;
        }

        private static bool[] ReadBools(BinaryReader br, int count)
        {
            byte[] bytes = br.ReadBytes(count);
            bool[] arr = new bool[count];
            for (int i = 0; i < count; i++) arr[i] = bytes[i] != 0;
            return arr;
        }
    }
}
