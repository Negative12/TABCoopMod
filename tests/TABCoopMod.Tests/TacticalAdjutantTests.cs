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
        public void SelectSafeKiteDirection_RedirectsOutwardBlackFogKite_ToSafeInwardOrTangentialRay()
        {
            // Base at (50, 50), unit on East perimeter at (62, 50), zombie slightly West-South at (59.5, 49.0).
            // Raw dir=0 (+X East, outward away from base) heads into black fog (ray[0] = 0.30f).
            var anchorHome = new PointF(50f, 50f);
            var unitPos = new PointF(62f, 50f);
            float[] rays = { 0.30f, 0.30f, 0.90f, 1.00f, 1.00f, 0.95f, 0.85f, 0.30f };
            var enemies = new List<TacticalAdjutantManager.EnemyObsItem>
            {
                new TacticalAdjutantManager.EnemyObsItem { Id = 1UL, X = 59.5f, Y = 49.0f, EType = 1, Awake = true }
            };

            int safeDir = TacticalAdjutantManager.SelectSafeKiteDirection(
                unitPos,
                anchorHome,
                desiredDir: 0,
                stepDist: 3.5f,
                raysBuf: rays,
                raysOffset: 0,
                enemies: enemies);

            Assert.NotEqual(0, safeDir);
            Assert.True(rays[safeDir] >= 0.55f);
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
