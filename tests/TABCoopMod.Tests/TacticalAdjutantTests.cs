using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using TABCoopMod.AI;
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
                string cand = Path.Combine(dir, "tests", "TABCoopMod.Tests", "Fixtures", "micro_v2_12_golden.bin");
                if (File.Exists(cand)) return cand;
                string candLocal = Path.Combine(dir, "Fixtures", "micro_v2_12_golden.bin");
                if (File.Exists(candLocal)) return candLocal;
                dir = Path.GetDirectoryName(dir);
            }
            throw new FileNotFoundException("Could not locate Fixtures/micro_v2_12_golden.bin");
        }

        [Fact]
        public void TacticalMicroPolicyNet_EmbeddedWeights_MatchOnnxRuntimeGoldenLogits()
        {
            TacticalMicroPolicyNet net = TacticalMicroPolicyNet.Default;
            Assert.NotNull(net);
            Assert.Equal(288013, net.ParameterCount);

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
                Assert.Equal(4, n);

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

                Assert.True(maxDiff < 1e-4f, $"Expected max float32 diff < 1e-4 vs ONNX Runtime, got {maxDiff:E6}");
            }
        }

        [Fact]
        public void TacticalAdjutantManager_SectorClampingModeCycleAndStopSessionReset_WorkCleanly()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();
            TacticalAdjutantManager.Reset();

            const BindingFlags StaticNonPublic = BindingFlags.NonPublic | BindingFlags.Static;
            var squadsList = (System.Collections.Generic.List<AdjutantSquad>)typeof(TacticalAdjutantManager)
                .GetField("_squads", StaticNonPublic).GetValue(null);
            var unitMap = (System.Collections.Generic.Dictionary<ulong, int>)typeof(TacticalAdjutantManager)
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
            bool prevPermPref = TABCoopMod.Core.LocalPreferencesStore.AdjutantPermanentReleaseOnRightClick;
            try
            {
                TABCoopMod.Core.LocalPreferencesStore.SetAdjutantPermanentReleaseOnRightClick(true, persist: false);
                TacticalAdjutantManager.NotifyLocalPlayerTowerGarrisonOrder(new[] { 1001UL });
                Assert.True(TacticalAdjutantManager.TryGetUnitSquad(1001UL, out var stillSq, out bool suspended));
                Assert.Same(sq1, stillSq);
                Assert.True(suspended);
            }
            finally
            {
                TABCoopMod.Core.LocalPreferencesStore.SetAdjutantPermanentReleaseOnRightClick(prevPermPref, persist: false);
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
