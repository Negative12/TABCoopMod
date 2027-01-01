using System;
using System.IO;
using System.Reflection;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Sync;
using Xunit;

namespace TABCoopMod.Tests
{
    public sealed class OneSixTwoZeroZeroCompatibilityTests : IDisposable
    {
        public void Dispose()
        {
            OneSixTwoZeroZeroManager.ResetSessionState();
        }

        [Fact]
        public void SubModAuditor_Recognizes16200CertifiedAndAdvancedMapSettings()
        {
            string root = Path.Combine(Path.GetTempPath(), "TABCoop_16200Audit_" + Guid.NewGuid().ToString("N"));
            string rulesDir = Path.Combine(root, "16200ZXRules");
            string mapCfgDir = Path.Combine(root, "AdvancedMapSettings");
            string unknownDir = Path.Combine(root, "RandomMod");
            Directory.CreateDirectory(rulesDir);
            Directory.CreateDirectory(mapCfgDir);
            Directory.CreateDirectory(unknownDir);

            try
            {
                File.WriteAllText(Path.Combine(rulesDir, "ModInfo.xml"), "<ModInfo Id=\"16200ZXRules\" Version=\"1.0.0\" />");
                File.WriteAllBytes(Path.Combine(rulesDir, "ZXRules.dat"), new byte[] { 1, 2, 3, 4 });
                File.WriteAllBytes(Path.Combine(rulesDir, "16200Core.dll"), new byte[] { 10, 20, 30 });

                var rec1 = ModLoaderSubModAuditor.AuditMod("16200ZXRules", "16200数据包", "1.0.0", false, rulesDir, null);
                Assert.Equal(SubModSyncSafety.CertifiedSynced, rec1.Safety);
                Assert.False(string.IsNullOrEmpty(rec1.ContentDigestHex));
                Assert.Equal(16, rec1.ContentDigestHex.Length);

                // Changing rules bytes updates digest deterministically (advance mtime past 15.6ms NTFS tick granularity).
                string rulesFile = Path.Combine(rulesDir, "ZXRules.dat");
                File.WriteAllBytes(rulesFile, new byte[] { 1, 2, 3, 5 });
                File.SetLastWriteTimeUtc(rulesFile, File.GetLastWriteTimeUtc(rulesFile).AddSeconds(2));
                var rec2 = ModLoaderSubModAuditor.AuditMod("16200ZXRules", "16200数据包", "1.0.0", false, rulesDir, null);
                Assert.Equal(SubModSyncSafety.CertifiedSynced, rec2.Safety);
                Assert.NotEqual(rec1.ContentDigestHex, rec2.ContentDigestHex);

                File.WriteAllBytes(Path.Combine(mapCfgDir, "AdvancedMapSettings.dll"), new byte[] { 7, 8, 9 });
                var mapRec = ModLoaderSubModAuditor.AuditMod("AdvancedMapSettings", "高级地图设置", "1.0.2", false, mapCfgDir, null);
                Assert.Equal(SubModSyncSafety.ClientSafe, mapRec.Safety);

                // Pure-data sub-mod (Tier A, no C# DLL) -> auto-allowed via CertifiedSynced with content digest.
                File.WriteAllBytes(Path.Combine(unknownDir, "ZXRules.dat"), new byte[] { 1, 2, 3 });
                var tierARec = ModLoaderSubModAuditor.AuditMod("UnknownRules", "未知改包", "1.0.0", false, unknownDir, null);
                Assert.Equal(SubModSyncSafety.CertifiedSynced, tierARec.Safety);
                Assert.Equal(SubModSyncRiskTier.TierA_PureData, tierARec.RiskTier);
                Assert.False(string.IsNullOrEmpty(tierARec.ContentDigestHex));

                // Sub-mod with C# DLL (Tier B/C) -> SyncAffecting requiring digest match + confirmation dialog.
                string dllModDir = Path.Combine(root, "CustomDllMod");
                Directory.CreateDirectory(dllModDir);
                File.WriteAllBytes(Path.Combine(dllModDir, "ZXRules.dat"), new byte[] { 1, 2, 3 });
                File.WriteAllBytes(Path.Combine(dllModDir, "CustomLogic.dll"), new byte[] { 0x4D, 0x5A, 0x90 });
                var dllRec = ModLoaderSubModAuditor.AuditMod("CustomDllMod", "自定义脚本模组", "1.0.0", false, dllModDir, null);
                Assert.Equal(SubModSyncSafety.SyncAffecting, dllRec.Safety);
                Assert.Equal(SubModSyncRiskTier.TierC_HighRiskDll, dllRec.RiskTier);
                Assert.False(string.IsNullOrEmpty(dllRec.ContentDigestHex));
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public void OneSixTwoZeroZero_Locks362MapSizeDisablesBalancedPlusAndChecksBossCap()
        {
            Assert.True(CoopSessionManager.MaxBossFastSyncEntries >= 255);

            OneSixTwoZeroZeroManager.SetTestOverrideActive(true);
            Assert.Equal(CoopBalancePreset.Balanced, CoopBalanceManager.NormalizePresetForCurrentEnvironment(CoopBalancePreset.BalancedPlus));
            Assert.Equal(CoopBalancePreset.Balanced, CoopBalanceManager.NormalizePresetForCurrentEnvironment(CoopBalancePreset.Balanced));
            Assert.Equal(CoopBalancePreset.Vanilla, CoopBalanceManager.NormalizePresetForCurrentEnvironment(CoopBalancePreset.Vanilla));

            var archon = CoopBalanceManager.GetProfileForPlayerCount(3, CoopBalancePreset.BalancedPlus);
            Assert.True(archon.IsActive);
            Assert.Equal(362, archon.TargetNCells);
            Assert.Equal(1.0f, archon.EarlySwarmScale);
            Assert.Equal(1.0f, archon.LateSwarmScale);
            Assert.Equal(0, archon.ExtraRangers);

            var mf2 = CoopBalanceManager.GetMultiFactionProfileForPlayerCount(2, CoopBalancePreset.BalancedPlus);
            Assert.True(mf2.IsActive);
            Assert.Equal(CoopBalancePreset.Balanced, mf2.Preset);
            Assert.Equal(362, mf2.TargetNCells);
            Assert.Equal(1.0f, mf2.AreaScale);
            Assert.Equal(1.0f, mf2.EarlySwarmScale);
            Assert.Equal(1.0f, mf2.LateSwarmScale);

            var mf3 = CoopBalanceManager.GetMultiFactionProfileForPlayerCount(3, CoopBalancePreset.Vanilla);
            Assert.True(mf3.IsActive);
            Assert.Equal(362, mf3.TargetNCells);
            Assert.Equal(1.0f, mf3.EarlySwarmScale);
            Assert.Equal(1.0f, mf3.LateSwarmScale);
        }

        [Fact]
        public void NoSplitScaling_CoefficientsMatchSpecAndConvergeDeterministically()
        {
            Assert.True(OneSixTwoZeroZeroManager.TryGetNoSplitSpecByTypeName("ZombieHarpy", out var harpy));
            Assert.Equal(1.55, harpy.BetaHp, 3);
            Assert.Equal(1.35, harpy.GammaAoe, 3);
            Assert.Equal(8, harpy.BonusHeroExp);

            Assert.True(OneSixTwoZeroZeroManager.TryGetNoSplitSpecByTypeName("ZombieVenom", out var venom));
            Assert.Equal(1.65, venom.BetaHp, 3);
            Assert.Equal(1.40, venom.GammaAoe, 3);
            Assert.Equal(8, venom.BonusHeroExp);

            Assert.True(OneSixTwoZeroZeroManager.TryGetNoSplitSpecByTypeName("ZombieMutant", out var mutant));
            Assert.Equal(1.20, mutant.BetaHp, 3);
            Assert.Equal(1.15, mutant.GammaAoe, 3);
            Assert.Equal(50, mutant.BonusHeroExp);

            Assert.True(OneSixTwoZeroZeroManager.TryGetNoSplitSpecByTypeName("ZombieGiant", out var giant));
            Assert.Equal(1.25, giant.BetaHp, 3);
            Assert.Equal(1.18, giant.GammaAoe, 3);
            Assert.Equal(100, giant.BonusHeroExp);

            long singleSum = 0;
            long aoeSum = 0;
            const int trials = 2000;
            for (int i = 0; i < trials; i++)
            {
                int life = 400 + i;
                int tick = 1000 + (i / 3);
                int s1 = OneSixTwoZeroZeroManager.ComputeScaledNoSplitDamage(100, false, harpy, 50001UL + (ulong)i, life, tick);
                int s2 = OneSixTwoZeroZeroManager.ComputeScaledNoSplitDamage(100, false, harpy, 50001UL + (ulong)i, life, tick);
                Assert.InRange(s1, 64, 65);
                Assert.InRange(s2, 64, 65);
                singleSum += s1;

                int a1 = OneSixTwoZeroZeroManager.ComputeScaledNoSplitDamage(40, true, harpy, 70001UL + (ulong)i, life, tick);
                Assert.InRange(a1, 34, 35);
                aoeSum += a1;
            }

            double avgSingle = (double)singleSum / trials;
            double expectedSingle = 100.0 / 1.55;
            Assert.InRange(avgSingle, expectedSingle - 1.5, expectedSingle + 1.5);

            double avgAoe = (double)aoeSum / trials;
            double expectedAoe = 40.0 * (1.35 / 1.55);
            Assert.InRange(avgAoe, expectedAoe - 1.5, expectedAoe + 1.5);

            OneSixTwoZeroZeroManager.MarkFinalSwarmTriggered();
            Assert.False(OneSixTwoZeroZeroManager.IsNoSplitScalingCurrentlyActive());
        }

        [Fact]
        public void NetCommand_CustomTechShopPurchase_SerializesAndRoundTrips()
        {
            var src = new NetCommand
            {
                Type = NetCommandType.CustomTechShopPurchase,
                PlayerId = 2,
                TargetSimTick = 4321,
                CommandId = 999,
                ExecutorEntityIds = new[] { 123456UL },
                BuildingTypeName = "TECHSHOP:2,4,1"
            };

            byte[] bytes;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                src.WriteTo(w);
                bytes = ms.ToArray();
            }

            NetCommand dst;
            using (var ms = new MemoryStream(bytes))
            using (var r = new BinaryReader(ms))
            {
                dst = NetCommand.ReadFrom(r);
            }

            Assert.NotNull(dst);
            Assert.Equal(NetCommandType.CustomTechShopPurchase, dst.Type);
            Assert.Equal((byte)2, dst.PlayerId);
            Assert.Equal(4321, dst.TargetSimTick);
            Assert.Equal(999, dst.CommandId);
            Assert.Equal(new[] { 123456UL }, dst.ExecutorEntityIds);
            Assert.Equal("TECHSHOP:2,4,1", dst.BuildingTypeName);
        }

        [Fact]
        public void MultiFaction_GatheringMultipliersAndFrenzyThresholdsMatchSpec()
        {
            Assert.Equal(1.35f, OneSixTwoZeroZeroManager.GetResourceGatheringMultiplier(isOil: false, playerCount: 2), 3);
            Assert.Equal(1.50f, OneSixTwoZeroZeroManager.GetResourceGatheringMultiplier(isOil: true, playerCount: 2), 3);
            Assert.Equal(1.65f, OneSixTwoZeroZeroManager.GetResourceGatheringMultiplier(isOil: false, playerCount: 3), 3);
            Assert.Equal(1.85f, OneSixTwoZeroZeroManager.GetResourceGatheringMultiplier(isOil: true, playerCount: 3), 3);

            Assert.Equal(1200, OneSixTwoZeroZeroManager.GetFrenzyColonistThreshold(2));
            Assert.Equal(1000, OneSixTwoZeroZeroManager.GetFrenzyColonistThreshold(3));
        }

        [Fact]
        public void MultiFaction_PerPlayerHeroState_IsolatesLevelsRespawnAndRoundTrips()
        {
            var thresholds = new[] { 1000, 3000, 6000 };
            OneSixTwoZeroZeroManager.ResetRuntimeState();
            OneSixTwoZeroZeroManager.SetPlayerHeroChoice(1, "HA");
            OneSixTwoZeroZeroManager.SetPlayerHeroChoice(2, "hb"); // lowercase normalization check
            Assert.Equal("HA", OneSixTwoZeroZeroManager.GetPlayerHeroType(1));
            Assert.Equal("HB", OneSixTwoZeroZeroManager.GetPlayerHeroType(2));

            OneSixTwoZeroZeroManager.SetPlayerHeroEntity(1, 10001UL, "HA");
            OneSixTwoZeroZeroManager.SetPlayerHeroEntity(2, 10002UL, "HB");

            OneSixTwoZeroZeroManager.UpdateMultiHeroExperienceAndLevel(1, 500, thresholds, out int exp1, out int lvl1, out bool up1);
            Assert.Equal(500, exp1);
            Assert.Equal(0, lvl1);
            Assert.False(up1);

            OneSixTwoZeroZeroManager.UpdateMultiHeroExperienceAndLevel(2, 200, thresholds, out _, out int lvl2Initial, out bool up2Initial);
            Assert.Equal(0, lvl2Initial);
            Assert.False(up2Initial);

            // P2 crosses threshold while P1 does not.
            OneSixTwoZeroZeroManager.UpdateMultiHeroExperienceAndLevel(2, 1250, thresholds, out int exp2, out int lvl2, out bool up2);
            Assert.Equal(1250, exp2);
            Assert.Equal(1, lvl2);
            Assert.True(up2);
            Assert.Equal(0, OneSixTwoZeroZeroManager.GetMultiHeroSlotCopy(1).Level);
            Assert.Equal(1, OneSixTwoZeroZeroManager.GetMaxObservedMultiHeroLevel());

            // P1 dies -> only P1 sees respawn countdown; P2 sees none.
            OneSixTwoZeroZeroManager.RecordMultiHeroDeath(1, "HA", 1800, 350000);
            Assert.True(OneSixTwoZeroZeroManager.TryGetLocalHeroRespawnCountdown(1, 200000, out string rType1, out int rSec1));
            Assert.Equal("HA", rType1);
            Assert.Equal(150, rSec1);
            Assert.False(OneSixTwoZeroZeroManager.TryGetLocalHeroRespawnCountdown(2, 200000, out _, out _));

            // Serialize & Deserialize round-trip check.
            string serialized = OneSixTwoZeroZeroManager.SerializeMultiHeroStates();
            Assert.False(string.IsNullOrEmpty(serialized));
            OneSixTwoZeroZeroManager.ResetMultiHeroStateArrays();
            Assert.False(OneSixTwoZeroZeroManager.HasAnyMultiHeroStateData());

            OneSixTwoZeroZeroManager.DeserializeMultiHeroStates(serialized);
            var p1Copy = OneSixTwoZeroZeroManager.GetMultiHeroSlotCopy(1);
            var p2Copy = OneSixTwoZeroZeroManager.GetMultiHeroSlotCopy(2);
            Assert.True(p1Copy.RespawnPending);
            Assert.Equal(1800, p1Copy.Experience);
            Assert.Equal(350000, p1Copy.RespawnDueGameTime);
            Assert.Equal("HB", p2Copy.HeroType);
            Assert.Equal(10002UL, p2Copy.HeroEntityId);
            Assert.Equal(1, p2Copy.Level);

            // Respawned Hero starts at 0 EXP -> inherits preserved 1800 EXP and clears pending flag.
            OneSixTwoZeroZeroManager.SetPlayerHeroEntity(1, 10003UL, "HA");
            OneSixTwoZeroZeroManager.UpdateMultiHeroExperienceAndLevel(1, 0, thresholds, out int restoredExp, out int restoredLvl, out bool upAfterRespawn);
            Assert.Equal(1800, restoredExp);
            Assert.Equal(1, restoredLvl);
            Assert.True(upAfterRespawn);
            Assert.False(OneSixTwoZeroZeroManager.GetMultiHeroSlotCopy(1).RespawnPending);
        }

        [Fact]
        public void StartupChoices_DistinguishesHeroPerPlayerFromDifficultyHostOnly()
        {
            Assert.True(OneSixTwoZeroZeroManager.IsHeroSelectionScriptEntries(new[]
            {
                new OneSixTwoZeroZeroManager.HeroScriptEntry(string.Empty, "CustomStartUnits_HA = 1; CustomStartUnits_Enable = 1;", "Carlos (HA)"),
                new OneSixTwoZeroZeroManager.HeroScriptEntry(string.Empty, "CustomStartUnits_HB = 1; CustomStartUnits_Enable = 1;", "Karapei (HB)")
            }));

            Assert.False(OneSixTwoZeroZeroManager.IsHeroSelectionScriptEntries(new[]
            {
                new OneSixTwoZeroZeroManager.HeroScriptEntry(string.Empty, "CustomStartUnits_Soldier = 4; ApplyRules();", "Nightmare"),
                new OneSixTwoZeroZeroManager.HeroScriptEntry(string.Empty, "CustomStartUnits_HA = 1;", "Hell")
            }));

            Assert.True(OneSixTwoZeroZeroManager.IsDifficultySelectionChoice(
                "Choose 16200 Sub-Difficulty",
                new[] { "简单", "普通", "困难", "噩梦", "地狱" }));

            Assert.False(OneSixTwoZeroZeroManager.IsDifficultySelectionChoice(
                "Choose Hero",
                new[] { "Carlos (HA)", "Karapei (HB)" }));
        }

        [Fact]
        public void MapGenerator_362IsometricBorderProtection_PreservesOuter45UnitMountainRing()
        {
            var playable362 = new System.Drawing.RectangleF(75f, 75f, 212f, 212f);
            Assert.True(MultiBaseMapGenerator.IsWithinSafePlayable(181, 181, playable362, 362, 45f));
            // Exterior cardinal corner/edge well inside 45-scene-unit ring must be protected (false).
            Assert.False(MultiBaseMapGenerator.IsWithinSafePlayable(181, 10, playable362, 362, 45f));
            Assert.False(MultiBaseMapGenerator.IsWithinSafePlayable(10, 181, playable362, 362, 45f));
            Assert.False(MultiBaseMapGenerator.IsWithinSafePlayable(350, 181, playable362, 362, 45f));
        }

        [Fact]
        public void ModLoaderHotPath_16200EnvironmentAndCoreAssemblyProbes_AreCachedAndShortCircuited()
        {
            const BindingFlags StaticAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            PropertyInfo propIsModLoader = typeof(ModLoaderCompat).GetProperty("IsModLoaderRuntime", StaticAll);
            Assert.NotNull(propIsModLoader);
            bool origModLoader = (bool)propIsModLoader.GetValue(null, null);

            OneSixTwoZeroZeroManager.ResetSessionState();
            CoopSessionManager.StopSession();

            try
            {
                // Simulate TABModLoader runtime without 16200Core / 16200ZXRules installed.
                propIsModLoader.SetValue(null, true, null);
                OneSixTwoZeroZeroManager.ResetSessionState();
                OneSixTwoZeroZeroManager.DiagCoreAssemblyScanCount = 0;
                OneSixTwoZeroZeroManager.DiagRulesModProbeCount = 0;

                // Repeated TryGet16200CoreAssembly calls must scan AppDomain only ONCE per AssemblyLoadEpoch.
                for (int i = 0; i < 50; i++)
                    Assert.Null(OneSixTwoZeroZeroManager.TryGet16200CoreAssembly());
                Assert.Equal(1, OneSixTwoZeroZeroManager.DiagCoreAssemblyScanCount);

                // Repeated Is16200RulesModActive calls within TTL must hit cache without re-probing.
                for (int i = 0; i < 50; i++)
                    Assert.False(OneSixTwoZeroZeroManager.Is16200RulesModActive);
                Assert.Equal(1, OneSixTwoZeroZeroManager.DiagRulesModProbeCount);
                Assert.Equal(1, OneSixTwoZeroZeroManager.DiagCoreAssemblyScanCount);

                // After clearing caches, hot-path guards outside co-op / multi-faction must short-circuit
                // BEFORE probing IsEnvironmentActive at all (0 additional probes).
                OneSixTwoZeroZeroManager.ResetSessionState();
                OneSixTwoZeroZeroManager.DiagCoreAssemblyScanCount = 0;
                OneSixTwoZeroZeroManager.DiagRulesModProbeCount = 0;

                object dummyEntity = new object();
                for (int i = 0; i < 50; i++)
                {
                    Assert.False(OneSixTwoZeroZeroManager.ShouldScaleAndSuppressSplitForEntity(dummyEntity, out _));
                    Assert.Equal(15, OneSixTwoZeroZeroManager.ScalePositiveBuildingSupplyIfApplicable(dummyEntity, 15, isOil: false));
                }
                Assert.Equal(0, OneSixTwoZeroZeroManager.DiagRulesModProbeCount);
                Assert.Equal(0, OneSixTwoZeroZeroManager.DiagCoreAssemblyScanCount);
            }
            finally
            {
                propIsModLoader.SetValue(null, origModLoader, null);
                OneSixTwoZeroZeroManager.ResetSessionState();
            }
        }

        [Fact]
        public void ModLoaderSubModAuditor_FastCacheHit_AvoidsRecursiveDirectoryScansAndInvalidatesOnChange()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "TABCoop_FastScanTest_" + Guid.NewGuid().ToString("N"));
            string subDir = Path.Combine(tempRoot, "Assets", "Nested");
            Directory.CreateDirectory(subDir);

            try
            {
                File.WriteAllText(Path.Combine(tempRoot, "ModInfo.json"), "{ \"name\": \"ScanPerfMod\" }");
                File.WriteAllBytes(Path.Combine(subDir, "extra.dat"), new byte[] { 1, 2, 3 });

                long before = System.Threading.Interlocked.Read(ref ModLoaderSubModAuditor.DiagFullDirScanCount);
                var rec1 = ModLoaderSubModAuditor.AuditMod("test.scanperf", "ScanPerfMod", "1.0.0", false, tempRoot, null);
                long afterFirst = System.Threading.Interlocked.Read(ref ModLoaderSubModAuditor.DiagFullDirScanCount);
                Assert.Equal(before + 1, afterFirst);
                Assert.Equal(SubModSyncSafety.CertifiedSynced, rec1.Safety);

                // Repeated queries within FastCacheTtlMs must hit FastPreCache with ZERO recursive scans.
                for (int i = 0; i < 20; i++)
                {
                    var repeat = ModLoaderSubModAuditor.AuditMod("test.scanperf", "ScanPerfMod", "1.0.0", false, tempRoot, null);
                    Assert.Same(rec1, repeat);
                }
                long afterRepeats = System.Threading.Interlocked.Read(ref ModLoaderSubModAuditor.DiagFullDirScanCount);
                Assert.Equal(afterFirst, afterRepeats);

                // Changing top-level ZXRules.dat must immediately invalidate FastPreCache and re-digest.
                File.WriteAllBytes(Path.Combine(tempRoot, "ZXRules.dat"), new byte[] { 9, 8, 7, 6 });
                Directory.SetLastWriteTimeUtc(tempRoot, DateTime.UtcNow.AddSeconds(2));
                var rec2 = ModLoaderSubModAuditor.AuditMod("test.scanperf", "ScanPerfMod", "1.0.0", false, tempRoot, null);
                long afterInvalidate = System.Threading.Interlocked.Read(ref ModLoaderSubModAuditor.DiagFullDirScanCount);
                Assert.Equal(afterFirst + 1, afterInvalidate);
                Assert.NotEqual(rec1.ContentDigestHex, rec2.ContentDigestHex);
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }
}
