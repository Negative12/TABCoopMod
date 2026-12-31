using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Networking;
using TABCoopMod.Patches;
using TABCoopMod.Sync;
using TABCoopMod.Testing;
using Xunit;

namespace TABCoopMod.Tests
{
    public sealed class SessionStateResetAuditTests
    {
        [Fact]
        public void CoopSessionManager_StopSession_ClearsDirtySessionStateAndSubsystems()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            const BindingFlags StaticAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            // Inject dirty entries into session-scoped collections & flags across CoopSessionManager,
            // FactionOwnershipTracker, and WorldSpawnScheduler, then verify StopSession() wipes all of them.
            var roster = (IList)typeof(CoopSessionManager).GetField("_lobbyRoster", StaticAll).GetValue(null);
            roster.Add(new PeerInfo { PlayerId = 2, PlayerName = "GhostPeer", FactionSlot = 2, IsReady = true });

            CoopSessionManager.AllyStates[2] = new CoopSessionManager.AllyVisualState { PlayerId = 2 };

            var versionKeys = (ICollection<string>)typeof(CoopSessionManager).GetField("_versionMismatchAlertedKeys", StaticAll).GetValue(null);
            versionKeys.Add("stale-mismatch-key");

            var ackPeers = (ICollection<byte>)typeof(CoopSessionManager).GetField("_clientSnapshotAckPeers", StaticAll).GetValue(null);
            ackPeers.Add(2);

            var rttMap = (IDictionary)typeof(CoopSessionManager).GetField("_peerSmoothedRttMs", StaticAll).GetValue(null);
            rttMap[(byte)2] = 88.5;

            var envMap = (IDictionary)typeof(CoopSessionManager).GetField("_peerEnvProfiles", StaticAll).GetValue(null);
            envMap[(byte)2] = new RuntimeEnvFingerprint { PlatformKind = SyncPlatformKind.WineOrProton, CoreMathHash = 0x1234UL };

            var incomingChunks = (IDictionary)typeof(CoopSessionManager).GetField("_incomingChunks", StaticAll).GetValue(null);
            incomingChunks[0] = new byte[] { 1, 2, 3 };
            typeof(CoopSessionManager).GetField("_hostSnapshotTokenSeq", StaticAll).SetValue(null, 7);
            typeof(CoopSessionManager).GetField("_activeSnapshotToken", StaticAll).SetValue(null, 7);
            typeof(CoopSessionManager).GetField("_incomingSnapshotToken", StaticAll).SetValue(null, 9);
            typeof(CoopSessionManager).GetField("_lastAssembledSnapshotToken", StaticAll).SetValue(null, 5);
            typeof(CoopSessionManager).GetField("_clientSnapshotStallStreak", StaticAll).SetValue(null, 3);
            var orderedChunkMap = (IDictionary)typeof(CoopSessionManager).GetField("_hostSnapshotChunkOrderedSentTicks", StaticAll).GetValue(null);
            orderedChunkMap[123UL] = 9999.0;
            typeof(CoopSessionManager).GetField("_clientWritingSnapshotToken", StaticAll).SetValue(null, 6);
            typeof(CoopSessionManager).GetField("_clientLoadingSnapshotToken", StaticAll).SetValue(null, 6);
            typeof(CoopSessionManager).GetField("_hostSnapshotBarrierAbsoluteStartTicks", StaticAll).SetValue(null, 42000.0);
            var peerInitialTxDone = (ICollection<byte>)typeof(CoopSessionManager).GetField("_hostPeerInitialTxDone", StaticAll).GetValue(null);
            peerInitialTxDone.Add(2);
            var peerRetransmitting = (ICollection<byte>)typeof(CoopSessionManager).GetField("_hostPeerRetransmitting", StaticAll).GetValue(null);
            peerRetransmitting.Add(2);
            var peerSnapStatus = (IDictionary)typeof(CoopSessionManager).GetField("_hostPeerSnapshotStatus", StaticAll).GetValue(null);
            var statusType = typeof(CoopSessionManager).GetNestedType("HostPeerSnapshotStatus", StaticAll);
            peerSnapStatus[(byte)2] = Activator.CreateInstance(statusType, nonPublic: true);

            var stagedOccupants = (IDictionary)typeof(SwarmAlgorithmicOptManager).GetField("_stagedDesiredRawIdxOccupants", StaticAll).GetValue(null);
            stagedOccupants[42] = 2;

            FactionOwnershipTracker.SetOwner(999123UL, 2);
            FactionOwnershipTracker.RegisterInfectionSpawnedZombie(999124UL, 2);
            var fallenBldMap = (IDictionary)typeof(FactionOwnershipTracker).GetField("_fallenOriginBuildings", StaticAll).GetValue(null);
            fallenBldMap[999125UL] = (byte)2;
            var ccCellsMap = (IDictionary)typeof(FactionOwnershipTracker).GetField("_lastKnownCcCells", StaticAll).GetValue(null);
            ccCellsMap[(byte)2] = new System.Drawing.Point(140, 160);
            var bursts = (ICollection<ulong>)typeof(WorldSpawnScheduler).GetField("_scheduledBuildingBursts", StaticAll).GetValue(null);
            bursts.Add(777888UL);

            CustomMapAnalyzer.SetActiveProfile(new CustomMapProfile { Title = "DirtyCustom", Is50DaysChallenge = true });
            CoopSharedInnStore.ArmNextPlacedInnAsShared(2);
            CustomLevelRuntimeManager.TryExecuteAuthorSdkLogSyscall("TABCOOP:PerPlayerVar(TestVar)");
            var cachedPayloadField = typeof(CustomLevelAssetSync).GetField("_lastBroadcastBundleKey", StaticAll);
            cachedPayloadField?.SetValue(null, "dirty-bundle-key");

            OneSixTwoZeroZeroManager.SetTestOverrideActive(true);
            OneSixTwoZeroZeroManager.MarkFinalSwarmTriggered();
            OneSixTwoZeroZeroManager.SetPlayerHeroChoice(1, "HA");
            OneSixTwoZeroZeroManager.RecordMultiHeroDeath(2, "HB", 1200, 99999);

            CoopSessionManager.SetHostLaunchIntent(HostLaunchKind.NewSurvival);

            // Execute unified session stop/reset
            CoopSessionManager.StopSession();
            SwarmAlgorithmicOptManager.Invalidate();

            Assert.False(CoopSessionManager.IsSessionActive);
            Assert.False(CoopSessionManager.IsInSyncedLevel);
            Assert.Equal(LobbyRoomPhase.Idle, CoopSessionManager.RoomPhase);
            Assert.Equal(HostLaunchKind.None, CoopSessionManager.HostLaunchIntent);
            Assert.Equal(CoopBalancePreset.Balanced, CoopSessionManager.BalancePreset);
            Assert.Equal(CoopGameMode.Archon, CoopSessionManager.GameMode);
            Assert.Empty(roster);
            Assert.Empty(CoopSessionManager.AllyStates);
            Assert.Empty(versionKeys);
            Assert.Empty(ackPeers);
            Assert.Empty(rttMap);
            Assert.Empty(envMap);
            Assert.Empty(incomingChunks);
            Assert.Equal(0, (int)typeof(CoopSessionManager).GetField("_hostSnapshotTokenSeq", StaticAll).GetValue(null));
            Assert.Equal(0, (int)typeof(CoopSessionManager).GetField("_activeSnapshotToken", StaticAll).GetValue(null));
            Assert.Equal(0, (int)typeof(CoopSessionManager).GetField("_incomingSnapshotToken", StaticAll).GetValue(null));
            Assert.Equal(0, (int)typeof(CoopSessionManager).GetField("_lastAssembledSnapshotToken", StaticAll).GetValue(null));
            Assert.Equal(0, (int)typeof(CoopSessionManager).GetField("_clientSnapshotStallStreak", StaticAll).GetValue(null));
            Assert.Empty(orderedChunkMap);
            Assert.Equal(0, (int)typeof(CoopSessionManager).GetField("_clientWritingSnapshotToken", StaticAll).GetValue(null));
            Assert.Equal(0, (int)typeof(CoopSessionManager).GetField("_clientLoadingSnapshotToken", StaticAll).GetValue(null));
            Assert.Equal(-1.0, (double)typeof(CoopSessionManager).GetField("_hostSnapshotBarrierAbsoluteStartTicks", StaticAll).GetValue(null));
            Assert.Empty(peerInitialTxDone);
            Assert.Empty(peerRetransmitting);
            Assert.Empty(peerSnapStatus);
            Assert.Empty(stagedOccupants);
            Assert.Equal((byte)0, FactionOwnershipTracker.GetOwner(999123UL));
            Assert.Equal(0, FactionOwnershipTracker.TrackedInfectionZombieCount);
            Assert.False(FactionOwnershipTracker.TryGetInfectedOriginOwner(999124UL, out _));
            Assert.Empty(fallenBldMap);
            Assert.Empty(ccCellsMap);
            Assert.Empty(bursts);
            Assert.Null(CustomMapAnalyzer.ActiveProfile);
            Assert.False(CoopSharedInnStore.ConsumeArmedSharedInnFlag(2));
            Assert.Empty(CustomLevelRuntimeManager.GetRegisteredPerPlayerVarSnapshot());
            Assert.Null(cachedPayloadField?.GetValue(null));
            Assert.False(OneSixTwoZeroZeroManager.HasFinalSwarmTriggered);
            Assert.False(OneSixTwoZeroZeroManager.HasAnyMultiHeroStateData());
        }

        [Fact]
        public void ModLoaderSubModAuditor_DistinguishesClientSafeFolderFromDataTableSubMod()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "TABCoopMod_AuditorTests_" + Guid.NewGuid().ToString("N"));
            string safeDir = Path.Combine(tempRoot, "PureUiHelperMod");
            string dataDir = Path.Combine(tempRoot, "CustomUnitsBalanceMod");
            Directory.CreateDirectory(safeDir);
            Directory.CreateDirectory(dataDir);

            try
            {
                File.WriteAllText(Path.Combine(safeDir, "ModInfo.json"), "{ \"name\": \"UI Helper\" }");
                SubModAuditRecord safeRec = ModLoaderSubModAuditor.AuditMod(
                    id: "test.ui.helper",
                    displayName: "UI Helper",
                    version: "1.0.0",
                    isCampaign: false,
                    modPath: safeDir,
                    primaryModAssembly: null);

                Assert.Equal(SubModSyncSafety.ClientSafe, safeRec.Safety);

                // Drop a pure simulation data table file (.dat, no C# DLL) -> Tier A CertifiedSynced with full digest
                File.WriteAllBytes(Path.Combine(dataDir, "ZXRules.dat"), new byte[] { 0x50, 0x4B, 0x03, 0x04 });
                SubModAuditRecord dataRec = ModLoaderSubModAuditor.AuditMod(
                    id: "test.balance.rules",
                    displayName: "Balance Rules",
                    version: "1.0.0",
                    isCampaign: false,
                    modPath: dataDir,
                    primaryModAssembly: null);

                Assert.Equal(SubModSyncSafety.CertifiedSynced, dataRec.Safety);
                Assert.Equal(SubModSyncRiskTier.TierA_PureData, dataRec.RiskTier);
                Assert.False(string.IsNullOrEmpty(dataRec.ContentDigestHex));

                // Drop a C# DLL alongside data -> Tier C SyncAffecting with full digest requiring confirmation
                string dllDir = Path.Combine(tempRoot, "PlasmaOverhaulMod");
                Directory.CreateDirectory(dllDir);
                File.WriteAllBytes(Path.Combine(dllDir, "ZXCampaign.dat"), new byte[] { 1, 2, 3 });
                File.WriteAllBytes(Path.Combine(dllDir, "Plasma.dll"), new byte[] { 0x4D, 0x5A, 0x90, 0x00 });
                SubModAuditRecord dllRec = ModLoaderSubModAuditor.AuditMod(
                    id: "test.plasma.overhaul",
                    displayName: "Dawn of Plasma",
                    version: "2.1.0",
                    isCampaign: true,
                    modPath: dllDir,
                    primaryModAssembly: null);

                Assert.Equal(SubModSyncSafety.SyncAffecting, dllRec.Safety);
                Assert.Equal(SubModSyncRiskTier.TierC_HighRiskDll, dllRec.RiskTier);
                Assert.Equal(16, dllRec.ContentDigestHex.Length);
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ReplayTimeline_JsonRoundTrip_AndComponentDivergencePinpointing()
        {
            var run1 = new List<ReplayTickRecord>();
            var run2 = new List<ReplayTickRecord>();

            for (int t = 100; t < 120; t++)
            {
                var rec = new ReplayTickRecord
                {
                    Run = 1,
                    Tick = t,
                    Hash = 0xCAFEBABE00000000UL | (uint)t,
                    Gold = 450 + t,
                    Wood = 30,
                    Stone = 20,
                    Iron = 10,
                    Oil = 5,
                    EntityCount = 2053,
                    PosChecksum = -9876543210123L + t,
                    LifeChecksum = 123456789L,
                    ProjectileChecksum = 0L,
                    ProductionChecksum = 42L,
                    ReservationChecksum = -77L
                };

                string json = rec.ToJson();
                ReplayTickRecord parsed = ReplayTickRecord.FromJson(json);
                Assert.Equal(rec.Tick, parsed.Tick);
                Assert.Equal(rec.Hash, parsed.Hash);
                Assert.Equal(rec.Gold, parsed.Gold);
                Assert.Equal(rec.PosChecksum, parsed.PosChecksum);
                Assert.Equal(rec.ReservationChecksum, parsed.ReservationChecksum);

                run1.Add(parsed);
                if (t >= 102) // Slight start-tick offset (18 overlapping ticks >= 10 minimum)
                {
                    var copy = parsed;
                    copy.Run = 2;
                    run2.Add(copy);
                }
            }

            ReplayComparisonResult pass = ReplayTimeline.Compare(run1, run2);
            Assert.True(pass.Pass, pass.Detail);

            // Introduce a Position + Gold divergence at tick 112
            int idx = run2.FindIndex(r => r.Tick == 112);
            ReplayTickRecord mutated = run2[idx];
            mutated.Hash ^= 0x1UL;
            mutated.Gold += 10;
            mutated.PosChecksum += 99;
            run2[idx] = mutated;

            ReplayComparisonResult fail = ReplayTimeline.Compare(run1, run2);
            Assert.False(fail.Pass);
            Assert.Equal(112, fail.Run1TickAtDivergence);
            Assert.Contains("res(", fail.Detail);
            Assert.Contains("pos", fail.Detail);
        }

        [Fact]
        public void HostBackpressure_AppliesGentleEarlyRateMatchBeforeHardHold()
        {
            double baseStep = LockstepClock.MsPerLogicTick;

            // Slow client (45ms MSPT vs 33.3ms step) at lag=2 starts smooth rate matching without waiting for lag=3 burst.
            CoopSessionManager.ComputeHostBackpressureAdjustment(
                gameSpeed: 1.0,
                netLagTicks: 2,
                slowPeerMspt: 45.0,
                peerFrameMs: 45.0,
                slowTickRegime: true,
                out double earlyPace,
                out int earlyMaxTicks);
            Assert.True(earlyPace > 1.25 && earlyPace <= 1.85);
            Assert.Equal(3, earlyMaxTicks);

            // Fast client at lag=2 sees zero slowdown.
            CoopSessionManager.ComputeHostBackpressureAdjustment(
                gameSpeed: 1.0,
                netLagTicks: 2,
                slowPeerMspt: baseStep * 0.5,
                peerFrameMs: 20.0,
                slowTickRegime: false,
                out double fastPace,
                out int fastMaxTicks);
            Assert.Equal(1.0, fastPace);
            Assert.Equal(3, fastMaxTicks);

            // Hitting holdNetLag hard-stops simulation until Client drains.
            CoopSessionManager.ComputeHostBackpressureAdjustment(
                gameSpeed: 1.0,
                netLagTicks: 14,
                slowPeerMspt: 45.0,
                peerFrameMs: 45.0,
                slowTickRegime: true,
                out _,
                out int holdMaxTicks);
            Assert.Equal(0, holdMaxTicks);
        }

        [Fact]
        public void ModLoaderSubModAuditor_FastCacheHitsRepeatQueries_AndDetectsNewDatFile()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "TABCoopMod_AuditorCacheTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                File.WriteAllText(Path.Combine(tempRoot, "ModInfo.json"), "{ \"name\": \"Fast Cache Probe\" }");

                SubModAuditRecord first = ModLoaderSubModAuditor.AuditMod(
                    id: "test.fastcache",
                    displayName: "Fast Cache Probe",
                    version: "1.0.0",
                    isCampaign: false,
                    modPath: tempRoot,
                    primaryModAssembly: null);
                Assert.Equal(SubModSyncSafety.ClientSafe, first.Safety);

                SubModAuditRecord second = ModLoaderSubModAuditor.AuditMod(
                    id: "test.fastcache",
                    displayName: "Fast Cache Probe",
                    version: "1.0.0",
                    isCampaign: false,
                    modPath: tempRoot,
                    primaryModAssembly: null);
                Assert.Same(first, second);

                // Modifying the directory (adding ZXRules.dat) must invalidate fast cache cleanly -> Tier A CertifiedSynced.
                File.WriteAllBytes(Path.Combine(tempRoot, "ZXRules.dat"), new byte[] { 0x50, 0x4B, 0x03, 0x04 });
                Directory.SetLastWriteTimeUtc(tempRoot, DateTime.UtcNow.AddSeconds(2));

                SubModAuditRecord third = ModLoaderSubModAuditor.AuditMod(
                    id: "test.fastcache",
                    displayName: "Fast Cache Probe",
                    version: "1.0.0",
                    isCampaign: false,
                    modPath: tempRoot,
                    primaryModAssembly: null);
                Assert.Equal(SubModSyncSafety.CertifiedSynced, third.Safety);
                Assert.Equal(SubModSyncRiskTier.TierA_PureData, third.RiskTier);

                // Adding a C# DLL must also invalidate cache and escalate to SyncAffecting (confirm required).
                File.WriteAllBytes(Path.Combine(tempRoot, "Hook.dll"), new byte[] { 0x4D, 0x5A, 0x02 });
                Directory.SetLastWriteTimeUtc(tempRoot, DateTime.UtcNow.AddSeconds(4));

                SubModAuditRecord fourth = ModLoaderSubModAuditor.AuditMod(
                    id: "test.fastcache",
                    displayName: "Fast Cache Probe",
                    version: "1.0.0",
                    isCampaign: false,
                    modPath: tempRoot,
                    primaryModAssembly: null);
                Assert.Equal(SubModSyncSafety.SyncAffecting, fourth.Safety);
                Assert.Equal(SubModSyncRiskTier.TierC_HighRiskDll, fourth.RiskTier);
                Assert.NotEqual(third.ContentDigestHex, fourth.ContentDigestHex);
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }

        [Fact]
        public void CampaignHubSyncManager_ConfigRoundTripAndReset_WorkAndClearDirtyState()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            var cfg = new GameBridge.CampaignConfigState
            {
                CampaignId = "CampaignHuman",
                UserName = "TestCommander",
                DefaultDifficultyType = 2,
                IDHero = "HB",
                IsHeroChosen = true,
                EmpirePoints = 350,
                ResearchPoints = 180,
                HeroPerksAvailable = 3,
                IDLastMissionPlayed = "M01"
            };
            cfg.IDResearchUnlocked.Add("Soldier");
            cfg.IDResearchsRecentUnlocked.Add("Farm");
            cfg.HeroPerksTaken.Add("PerkHealth1");
            cfg.HeroPerksTakenNow.Add("PerkAttack1");
            cfg.NewsWatched.Add(4);

            byte[] raw;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                CampaignHubSyncManager.WriteCampaignConfig(bw, cfg);
                bw.Flush();
                raw = ms.ToArray();
            }

            GameBridge.CampaignConfigState parsed;
            using (var ms = new MemoryStream(raw))
            using (var br = new BinaryReader(ms))
            {
                parsed = CampaignHubSyncManager.ReadCampaignConfig(br);
            }

            Assert.Equal("CampaignHuman", parsed.CampaignId);
            Assert.Equal("TestCommander", parsed.UserName);
            Assert.Equal(2, parsed.DefaultDifficultyType);
            Assert.Equal("HB", parsed.IDHero);
            Assert.True(parsed.IsHeroChosen);
            Assert.Equal(350, parsed.EmpirePoints);
            Assert.Equal(180, parsed.ResearchPoints);
            Assert.Equal(3, parsed.HeroPerksAvailable);
            Assert.Equal("M01", parsed.IDLastMissionPlayed);
            Assert.Equal(cfg.IDResearchUnlocked, parsed.IDResearchUnlocked);
            Assert.Equal(cfg.IDResearchsRecentUnlocked, parsed.IDResearchsRecentUnlocked);
            Assert.Equal(cfg.HeroPerksTaken, parsed.HeroPerksTaken);
            Assert.Equal(cfg.HeroPerksTakenNow, parsed.HeroPerksTakenNow);
            Assert.Equal(cfg.NewsWatched, parsed.NewsWatched);

            // Dirty flags in CampaignHubSyncManager must reset cleanly on StopSession().
            const BindingFlags StaticAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            typeof(CampaignHubSyncManager).GetProperty("HostInCutscene", StaticAll).SetValue(null, true);
            typeof(CampaignHubSyncManager).GetProperty("ClientAwaitingHostReturnFromMission", StaticAll).SetValue(null, true);
            typeof(CampaignHubSyncManager).GetProperty("HostSwarmStartWaveDispatchPending", StaticAll).SetValue(null, true);
            typeof(CampaignHubSyncManager).GetField("_hostConfigDirty", StaticAll).SetValue(null, true);
            typeof(CoopSessionManager).GetProperty("RoomPhase", StaticAll).SetValue(null, LobbyRoomPhase.InCampaignHub);

            CoopSessionManager.StopSession();

            Assert.False(CampaignHubSyncManager.HostInCutscene);
            Assert.False(CampaignHubSyncManager.ClientAwaitingHostReturnFromMission);
            Assert.False(CampaignHubSyncManager.HostSwarmStartWaveDispatchPending);
            Assert.False((bool)typeof(CampaignHubSyncManager).GetField("_hostConfigDirty", StaticAll).GetValue(null));
            Assert.Equal(LobbyRoomPhase.Idle, CoopSessionManager.RoomPhase);
        }

        [Fact]
        public void TempSnapshotStorage_NeverCollidesWithExistingSaves_AndDeletesImmediately()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            // Populate a dedicated temporary folder mimicking TAB's Saves dir with pre-existing saves
            // matching the historical hardcoded snapshot names.
            string mockDir = Path.Combine(Path.GetTempPath(), "TABCoopMod_CollisionAudit_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(mockDir);
            try
            {
                string existingLvlSav = Path.Combine(mockDir, "coop_host_snapshot.zxsav");
                string existingHubSav = Path.Combine(mockDir, "coop_host_campaign_hub.zxsav");
                string existingTestSav = Path.Combine(mockDir, "coop_test_campaign_hub.zxsav");
                File.WriteAllText(existingLvlSav, "USER_SAVE_LVL");
                File.WriteAllText(existingHubSav, "USER_SAVE_HUB");
                File.WriteAllText(existingTestSav, "USER_SAVE_TEST");

                string allocLvl = GameBridge.CreateUniqueTempSnapshotSavPath("lvl");
                string allocHub = GameBridge.CreateUniqueTempSnapshotSavPath("hub");
                Assert.NotEqual(allocLvl, allocHub);
                Assert.True(GameBridge.IsTempSnapshotStem(allocLvl));
                Assert.True(GameBridge.IsTempSnapshotStem(allocHub));
                Assert.DoesNotContain("coop_host_snapshot", allocLvl, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("coop_host_campaign_hub", allocHub, StringComparison.OrdinalIgnoreCase);

                string sav = GameBridge.GetSnapshotSavPathInSaves("malicious/../outside_name");
                Assert.True(GameBridge.IsTempSnapshotStem(sav));
                Assert.StartsWith(GameBridge.TempSnapshotStemPrefix, Path.GetFileNameWithoutExtension(sav));

                // Verify immediate delete + multi-reader .use lease safety
                string chk = Path.ChangeExtension(allocLvl, ".zxcheck");
                string fakeOtherUse = allocLvl + ".p999999.use"; // non-existent PID
                GameBridge.AcquireTempSnapshotUseMarker(allocLvl);
                File.WriteAllBytes(allocLvl, new byte[] { 1, 2, 3 });
                File.WriteAllText(chk, "12345");
                File.WriteAllText(fakeOtherUse, string.Empty);

                GameBridge.ReleaseAndDeleteTempSnapshot(allocLvl);
                Assert.False(File.Exists(allocLvl));
                Assert.False(File.Exists(chk));
                Assert.False(File.Exists(fakeOtherUse));

                // Verify sweep cleans stale dead-PID temp files without touching real user saves
                string orphanSav = Path.Combine(mockDir, GameBridge.TempSnapshotStemPrefix + "lvl_p999999_1_deadbeef.zxsav");
                string orphanChk = Path.ChangeExtension(orphanSav, ".zxcheck");
                File.WriteAllBytes(orphanSav, new byte[] { 9, 8 });
                File.WriteAllText(orphanChk, "98");
                GameBridge.SweepOrphanedTempSnapshotsInDirectory(mockDir);

                Assert.False(File.Exists(orphanSav));
                Assert.False(File.Exists(orphanChk));
                Assert.Equal("USER_SAVE_LVL", File.ReadAllText(existingLvlSav));
                Assert.Equal("USER_SAVE_HUB", File.ReadAllText(existingHubSav));
                Assert.Equal("USER_SAVE_TEST", File.ReadAllText(existingTestSav));
            }
            finally
            {
                try { if (Directory.Exists(mockDir)) Directory.Delete(mockDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void CampaignHubSkip_ResetClearsOverlayAndPendingSyncQueue_AndFormatsRewards()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            const BindingFlags StaticAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            var pendingSkipped = (Queue<string>)typeof(CampaignHubSyncManager)
                .GetField("_pendingClientSkippedMissions", StaticAll)
                .GetValue(null);
            Assert.NotNull(pendingSkipped);
            pendingSkipped.Enqueue("RS1");

            CoopSessionManager.StopSession();

            Assert.Empty(pendingSkipped);
            Assert.Empty(UI.CampaignHubMissionSkipOverlay.GetOverlaySnapshot());

            Assert.Equal("帝国点数 +100、科技点数 +50、英雄技能点 +1",
                GameBridge.FormatCampaignSkipRewardsSummary(100, 50, 1, chinese: true));
            Assert.Equal("Empire +100, Research +50",
                GameBridge.FormatCampaignSkipRewardsSummary(100, 50, 0, chinese: false));
            Assert.Equal("解锁后续关卡路径",
                GameBridge.FormatCampaignSkipRewardsSummary(0, 0, 0, chinese: true));
        }

        [Fact]
        public void HostLobbyRecovery_ClearsHostSelectingMenuLockWhenReturningToIdleMainMenu()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();
            CoopSessionManager.StopSession();

            const BindingFlags StaticAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            var transport = new FakeHostTransport();
            typeof(CoopSessionManager).GetProperty("Transport", StaticAll).SetValue(null, transport);

            try
            {
                var roster = (IList)typeof(CoopSessionManager).GetField("_lobbyRoster", StaticAll).GetValue(null);
                roster.Clear();
                roster.Add(new PeerInfo { PlayerId = 1, FactionSlot = 1, PlayerName = "Host", IsReady = true });
                roster.Add(new PeerInfo { PlayerId = 2, FactionSlot = 2, PlayerName = "Client", IsReady = true });

                typeof(CoopSessionManager).GetProperty("RoomPhase", StaticAll).SetValue(null, LobbyRoomPhase.InLobby);
                Assert.True(CoopSessionManager.CanHostStartGame);
                Assert.False(CoopSessionManager.AreLobbySettingsLocked);

                // Simulate entering New Survival menu from the lobby
                CoopSessionManager.SetHostLaunchIntent(HostLaunchKind.NewSurvival);
                CoopSessionManager.SetHostRoomPhase(LobbyRoomPhase.HostSelectingMenu, "房主正在配置新生存地图...");
                Assert.True(CoopSessionManager.AreLobbySettingsLocked);
                Assert.False(CoopSessionManager.CanHostStartGame);

                // Mode changes must remain blocked while genuinely still selecting in external menus
                CoopSessionManager.SetGameMode(CoopGameMode.MultiFaction);
                Assert.Equal(CoopGameMode.Archon, CoopSessionManager.GameMode);

                // Guard conditions: must NOT clear HostSelectingMenu while still in modal/loading/campaign/non-main-menu
                Assert.False(CoopSessionManager.TryRecoverHostSelectingMenuToLobby(
                    isInLevelOrLoading: true, isInCampaignHubOrCutscene: false, isAnyNonLobbyModalOpen: false, isOnMainMenu: true));
                Assert.False(CoopSessionManager.TryRecoverHostSelectingMenuToLobby(
                    isInLevelOrLoading: false, isInCampaignHubOrCutscene: true, isAnyNonLobbyModalOpen: false, isOnMainMenu: true));
                Assert.False(CoopSessionManager.TryRecoverHostSelectingMenuToLobby(
                    isInLevelOrLoading: false, isInCampaignHubOrCutscene: false, isAnyNonLobbyModalOpen: true, isOnMainMenu: true));
                Assert.False(CoopSessionManager.TryRecoverHostSelectingMenuToLobby(
                    isInLevelOrLoading: false, isInCampaignHubOrCutscene: false, isAnyNonLobbyModalOpen: false, isOnMainMenu: false));
                Assert.Equal(LobbyRoomPhase.HostSelectingMenu, CoopSessionManager.RoomPhase);

                // Once back on Main Menu with no active modal/loading/campaign, recovery restores InLobby & unlocks UI
                Assert.True(CoopSessionManager.TryRecoverHostSelectingMenuToLobby(
                    isInLevelOrLoading: false, isInCampaignHubOrCutscene: false, isAnyNonLobbyModalOpen: false, isOnMainMenu: true));
                Assert.Equal(LobbyRoomPhase.InLobby, CoopSessionManager.RoomPhase);
                Assert.Equal(HostLaunchKind.None, CoopSessionManager.HostLaunchIntent);
                Assert.Equal(string.Empty, CoopSessionManager.HostActionHint);
                Assert.False(CoopSessionManager.AreLobbySettingsLocked);
                Assert.True(CoopSessionManager.CanHostStartGame);

                CoopSessionManager.SetGameMode(CoopGameMode.MultiFaction);
                Assert.Equal(CoopGameMode.MultiFaction, CoopSessionManager.GameMode);
            }
            finally
            {
                CoopSessionManager.StopSession();
            }
        }

        [Fact]
        public void MayorSyncPatch_SimTickSchedulerAndLocalUiDedup_ResetOnStopSession()
        {
            const BindingFlags StaticAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            CoopSessionManager.StopSession();

            try
            {
                MayorSyncPatch.ScheduleSimTickMayorPopup(1000);
                Assert.True((bool)typeof(MayorSyncPatch).GetField("_pendingMayorPopupDue", StaticAll).GetValue(null));
                Assert.Equal(1000 + MayorSyncPatch.MayorPopupSimDelayTicks,
                    (int)typeof(MayorSyncPatch).GetField("_pendingMayorPopupTargetTick", StaticAll).GetValue(null));

                MayorSyncPatch.CancelPendingMayorPopup(resetRecoveryCounter: true);
                Assert.False((bool)typeof(MayorSyncPatch).GetField("_pendingMayorPopupDue", StaticAll).GetValue(null));
                Assert.Equal(-1, (int)typeof(MayorSyncPatch).GetField("_pendingMayorPopupTargetTick", StaticAll).GetValue(null));

                MayorSyncPatch.ScheduleMayorPopupRetryWhenModalFree(1200);
                Assert.True((bool)typeof(MayorSyncPatch).GetField("_pendingMayorPopupDue", StaticAll).GetValue(null));
                Assert.True((bool)typeof(MayorSyncPatch).GetField("_waitingForModalFreeRetry", StaticAll).GetValue(null));

                MayorSyncPatch.NoteLocalUiSelectedMayor("Mayor_Test1", 1205);
                Assert.False(MayorSyncPatch.ConsumeLocalUiSelectedMayor("Mayor_Other"));
                Assert.True(MayorSyncPatch.ConsumeLocalUiSelectedMayor("Mayor_Test1"));
                Assert.False(MayorSyncPatch.ConsumeLocalUiSelectedMayor("Mayor_Test1"));

                // Dirty state left active must be completely cleared when StopSession() executes.
                MayorSyncPatch.NoteLocalUiSelectedMayor("Mayor_Dirty", 1250);
                typeof(MayorSyncPatch).GetField("_recoveredChoosingForCount", StaticAll).SetValue(null, 2);

                CoopSessionManager.StopSession();

                Assert.False((bool)typeof(MayorSyncPatch).GetField("_pendingMayorPopupDue", StaticAll).GetValue(null));
                Assert.False((bool)typeof(MayorSyncPatch).GetField("_waitingForModalFreeRetry", StaticAll).GetValue(null));
                Assert.Equal(-1, (int)typeof(MayorSyncPatch).GetField("_recoveredChoosingForCount", StaticAll).GetValue(null));
                Assert.Null(typeof(MayorSyncPatch).GetField("_lastLocalUiSelectedMayorId", StaticAll).GetValue(null));
                Assert.False(MayorSyncPatch.ConsumeLocalUiSelectedMayor("Mayor_Dirty"));
            }
            finally
            {
                CoopSessionManager.StopSession();
            }
        }

        [Fact]
        public void ModLoaderSubModAuditor_TierACampaignAndDataPacks_AutoCertifyWithSensitiveDigest()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "TABCoopMod_TierATests_" + Guid.NewGuid().ToString("N"));
            string campaignDir = Path.Combine(tempRoot, "MaoYuCampaignPack");
            string dxprjDir = Path.Combine(tempRoot, "CustomPrjPack");
            string dllCampaignDir = Path.Combine(tempRoot, "PlasmaDllCampaign");
            Directory.CreateDirectory(campaignDir);
            Directory.CreateDirectory(dxprjDir);
            Directory.CreateDirectory(dllCampaignDir);

            try
            {
                // Pure campaign pack (isCampaign=true, ZXCampaign.dat + .zxlvl, zero DLLs) -> Tier A CertifiedSynced.
                File.WriteAllText(Path.Combine(campaignDir, "ModInfo.xml"), "<ModInfo Id=\"MaoYu\" Version=\"1.0\" />");
                File.WriteAllBytes(Path.Combine(campaignDir, "ZXCampaign.dat"), new byte[] { 10, 20, 30, 40 });
                File.WriteAllBytes(Path.Combine(campaignDir, "Mission1.zxlvl"), new byte[] { 1, 2, 3 });

                var camp1 = ModLoaderSubModAuditor.AuditMod("MaoYu", "猫鱼战役", "1.0", isCampaign: true, modPath: campaignDir, primaryModAssembly: null);
                Assert.Equal(SubModSyncSafety.CertifiedSynced, camp1.Safety);
                Assert.Equal(SubModSyncRiskTier.TierA_PureData, camp1.RiskTier);
                Assert.Equal(16, camp1.ContentDigestHex.Length);

                // Mutating mission .zxlvl bytes must invalidate cache and produce a different digest.
                File.WriteAllBytes(Path.Combine(campaignDir, "Mission1.zxlvl"), new byte[] { 1, 2, 99 });
                File.SetLastWriteTimeUtc(Path.Combine(campaignDir, "Mission1.zxlvl"), DateTime.UtcNow.AddSeconds(3));
                var camp2 = ModLoaderSubModAuditor.AuditMod("MaoYu", "猫鱼战役", "1.0", isCampaign: true, modPath: campaignDir, primaryModAssembly: null);
                Assert.Equal(SubModSyncSafety.CertifiedSynced, camp2.Safety);
                Assert.NotEqual(camp1.ContentDigestHex, camp2.ContentDigestHex);

                // Pure .dxprj mod (no DLLs) -> Tier A CertifiedSynced.
                File.WriteAllBytes(Path.Combine(dxprjDir, "World.dxprj"), new byte[] { 5, 6, 7, 8 });
                var prjRec = ModLoaderSubModAuditor.AuditMod("PrjPack", "PrjPack", "1.2", isCampaign: false, modPath: dxprjDir, primaryModAssembly: null);
                Assert.Equal(SubModSyncSafety.CertifiedSynced, prjRec.Safety);
                Assert.Equal(SubModSyncRiskTier.TierA_PureData, prjRec.RiskTier);
                Assert.Equal(16, prjRec.ContentDigestHex.Length);

                // Campaign overhaul WITH C# DLL -> Tier C SyncAffecting (requires warning confirmation + digest match).
                File.WriteAllBytes(Path.Combine(dllCampaignDir, "ZXRules.dat"), new byte[] { 1, 2 });
                File.WriteAllBytes(Path.Combine(dllCampaignDir, "DawnOfPlasma.dll"), new byte[] { 0x4D, 0x5A, 0x90 });
                var plasmaRec = ModLoaderSubModAuditor.AuditMod("DawnOfPlasma", "等离子纪元", "2.0", isCampaign: true, modPath: dllCampaignDir, primaryModAssembly: null);
                Assert.Equal(SubModSyncSafety.SyncAffecting, plasmaRec.Safety);
                Assert.Equal(SubModSyncRiskTier.TierC_HighRiskDll, plasmaRec.RiskTier);
                Assert.Equal(16, plasmaRec.ContentDigestHex.Length);
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ModLoaderCompat_VanillaRulesDigestAndHandshakeDisplay_HandleAllFormats()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "TABCoopMod_VanillaRulesTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                // Empty dir has no modified files -> null (preserves pure vanilla wire tag).
                Assert.Null(ModLoaderCompat.ComputeCustomVanillaRulesDigestHex(tempDir));

                // Official Steam install (if present and unmodified) must also return null.
                const string steamDir = @"D:\Program Files (x86)\Steam\steamapps\common\They Are Billions";
                if (Directory.Exists(steamDir) && File.Exists(Path.Combine(steamDir, "ZXRules.dat")))
                {
                    Assert.Null(ModLoaderCompat.ComputeCustomVanillaRulesDigestHex(steamDir));
                }

                // Overwritten ZXRules.dat produces deterministic 8-hex digest and changes on mutation.
                File.WriteAllBytes(Path.Combine(tempDir, "ZXRules.dat"), new byte[] { 1, 2, 3, 4, 5 });
                string dig1 = ModLoaderCompat.ComputeCustomVanillaRulesDigestHex(tempDir);
                Assert.NotNull(dig1);
                Assert.Equal(8, dig1.Length);

                File.WriteAllBytes(Path.Combine(tempDir, "ZXCampaign.dat"), new byte[] { 9, 8, 7 });
                string dig2 = ModLoaderCompat.ComputeCustomVanillaRulesDigestHex(tempDir);
                Assert.NotNull(dig2);
                Assert.NotEqual(dig1, dig2);

                // Verify display formatting for Vanilla+Rules, ModLoader+Sync, ModLoader+Mods, Both, and Legacy +Mods(N).
                string dVanillaRules = ModLoaderCompat.FormatVersionTagDisplay("0.5.7+Rules#ABCD1234");
                Assert.Contains("0.5.7", dVanillaRules);
                Assert.Contains("ABCD1234", dVanillaRules);

                string dSync = ModLoaderCompat.FormatVersionTagDisplay("0.5.7+TABModLoader-1.1.9+Sync[MaoYu@1.0#1122334455667788]");
                Assert.Contains("MaoYu@1.0#1122334455667788", dSync);

                string dMods = ModLoaderCompat.FormatVersionTagDisplay("0.5.7+TABModLoader-1.1.9+Mods[Plasma@2.0#AABBCCDDEEFF0011]");
                Assert.Contains("Plasma@2.0#AABBCCDDEEFF0011", dMods);

                string dBoth = ModLoaderCompat.FormatVersionTagDisplay("0.5.7+TABModLoader-1.1.9+Sync[MaoYu@1.0#1111]+Mods[Plasma@2.0#2222]");
                Assert.Contains("MaoYu@1.0#1111", dBoth);
                Assert.Contains("Plasma@2.0#2222", dBoth);

                string dLegacy = ModLoaderCompat.FormatVersionTagDisplay("0.5.7+TABModLoader-1.1.9+Mods(2)");
                Assert.Contains("2", dLegacy);

                Assert.True(ModLoaderCompat.IsEnvironmentOnlyMismatch("0.5.7", "0.5.7+Rules#ABCD1234"));
                Assert.True(ModLoaderCompat.IsEnvironmentOnlyMismatch(
                    "0.5.7+TABModLoader-1.1.9+Mods[Plasma@2.0#AAAA]",
                    "0.5.7+TABModLoader-1.1.9+Mods[Plasma@2.0#BBBB]"));
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void CoopSessionManager_SyncAffectingModConfirmation_GatesStartAndResetsOnStopSession()
        {
            const BindingFlags StaticAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            CoopSessionManager.StopSession();
            try
            {
                var propConflict = typeof(CoopSessionManager).GetProperty(nameof(CoopSessionManager.HasLocalExternalModsConflict), StaticAll);
                var fieldLocalSig = typeof(CoopSessionManager).GetField("_localSyncModsSignature", StaticAll);
                var fieldConfirmedSig = typeof(CoopSessionManager).GetField("_confirmedSyncModsSignature", StaticAll);

                // Simulate a loaded Tier B/C DLL mod before confirmation.
                propConflict.SetValue(null, true, null);
                fieldLocalSig.SetValue(null, "DawnOfPlasma@2.0#AABBCCDDEEFF0011");
                fieldConfirmedSig.SetValue(null, string.Empty);

                Assert.True(CoopSessionManager.HasUnconfirmedSyncAffectingMods);
                Assert.False(CoopSessionManager.HasConfirmedSyncAffectingMods);
                Assert.False(CoopSessionManager.CanHostStartGame);

                // Confirming unlocks the current mod signature for this session.
                CoopSessionManager.ConfirmLocalExternalSyncModsForSession();
                Assert.False(CoopSessionManager.HasUnconfirmedSyncAffectingMods);
                Assert.True(CoopSessionManager.HasConfirmedSyncAffectingMods);

                // If the mod set changes (different digest), confirmation is automatically invalidated.
                fieldLocalSig.SetValue(null, "DawnOfPlasma@2.0#9999888877776666");
                Assert.True(CoopSessionManager.HasUnconfirmedSyncAffectingMods);
                Assert.False(CoopSessionManager.HasConfirmedSyncAffectingMods);

                // Confirm again, then StopSession() must clear confirmation state completely.
                CoopSessionManager.ConfirmLocalExternalSyncModsForSession();
                Assert.True(CoopSessionManager.HasConfirmedSyncAffectingMods);

                CoopSessionManager.StopSession();
                Assert.Equal(string.Empty, (string)fieldConfirmedSig.GetValue(null));
                Assert.False(CoopSessionManager.HasConfirmedSyncAffectingMods);
            }
            finally
            {
                CoopSessionManager.StopSession();
            }
        }

        private sealed class FakeHostTransport : INetworkTransport
        {
            private readonly List<PeerInfo> _peers = new List<PeerInfo>();

            public bool IsActive { get; private set; } = true;
            public bool IsHost => true;
            public byte LocalPlayerId => 1;
            public IReadOnlyList<PeerInfo> ConnectedPeers => _peers;

            public event Action<byte, PacketType, BinaryReader> OnPacketReceived { add { } remove { } }
            public event Action<PeerInfo> OnPeerConnected { add { } remove { } }
            public event Action<byte> OnPeerDisconnected { add { } remove { } }
            public event Action<string, string, string> OnVersionMismatch { add { } remove { } }

            public void StartHost(int maxPlayers = 3) { }
            public void ConnectToHost(string targetAddressOrSteamId) { }
            public void SendToPeer(byte targetPlayerId, SendChannel channel, PacketType type, Action<BinaryWriter> writePayload) { }
            public void Broadcast(SendChannel channel, PacketType type, Action<BinaryWriter> writePayload) { }
            public void PollEvents() { }
            public void SyncPeers(IEnumerable<PeerInfo> peers)
            {
                _peers.Clear();
                if (peers != null) _peers.AddRange(peers);
            }
            public void DisconnectPeer(byte playerId) { }
            public void OnReturningToLobby() { }
            public void Dispose() { IsActive = false; }
        }
    }
}
