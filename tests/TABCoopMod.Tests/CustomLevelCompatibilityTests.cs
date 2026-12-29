using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Networking;
using TABCoopMod.Patches;
using TABCoopMod.Sync;
using Xunit;

namespace TABCoopMod.Tests
{
    public sealed class CustomLevelCompatibilityTests
    {
        [Fact]
        public void NetCommand_CustomEventChoice_SerializesAndDeserializesCleanly()
        {
            var src = new NetCommand
            {
                Type = NetCommandType.CustomEventChoice,
                PlayerId = 2,
                TargetSimTick = 1200,
                CommandId = 77,
                MayorOptionIndex = 3,
                IsMayorFinalDecision = true,
                QueueSlotIndex = 1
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
            Assert.Equal(NetCommandType.CustomEventChoice, dst.Type);
            Assert.Equal((byte)2, dst.PlayerId);
            Assert.Equal(1200, dst.TargetSimTick);
            Assert.Equal(77, dst.CommandId);
            Assert.Equal((byte)3, dst.MayorOptionIndex);
            Assert.True(dst.IsMayorFinalDecision);
            Assert.Equal(1, dst.QueueSlotIndex);
        }

        [Fact]
        public void CustomMapAnalyzer_ParsesTabCoopConfigAndClassifiesAstBranches()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            string comments =
                "// Author metadata\n" +
                "allowMultiFaction=true; spawnMode=Clustered;\n" +
                "startGridMobility=2\n" +
                "waveScale2P=1.45; waveScale3P=1.85; goalColonistsScale=1.6\n" +
                "customVar=ignored";

            Dictionary<string, string> cfg = CustomMapAnalyzer.ParseTabCoopConfigComments(comments);
            Assert.Equal("true", cfg["allowMultiFaction"]);
            Assert.Equal("Clustered", cfg["spawnMode"]);
            Assert.Equal("2", cfg["startGridMobility"]);
            Assert.Equal("1.45", cfg["waveScale2P"]);
            Assert.Equal("1.85", cfg["waveScale3P"]);
            Assert.Equal("1.6", cfg["goalColonistsScale"]);

            // Construct real ZXAction_ChooseOption -> child branches:
            // Branch A: ZXAction_GiveResources -> PerPlayer
            // Branch B: ZXAction_GenericCode with ApplyRules(...) -> SharedVote
            object choosePerPlayer = Activator.CreateInstance(GameBridge.TypeZXActionChooseOption);
            object resChild = Activator.CreateInstance(GameBridge.TypeZXActionGiveResources);
            var actionsProp = GameBridge.TypeZXAction.GetProperty("Actions", BindingFlags.Public | BindingFlags.Instance);
            var list1 = (System.Collections.IList)actionsProp.GetValue(choosePerPlayer, null);
            list1.Add(resChild);

            Assert.Equal(
                CustomChoiceMode.PerPlayer,
                CustomMapAnalyzer.ClassifyActionChoiceMode(choosePerPlayer));

            object chooseShared = Activator.CreateInstance(GameBridge.TypeZXActionChooseOption);
            object codeChild = Activator.CreateInstance(GameBridge.TypeZXActionGenericCode);
            GameBridge.TypeZXAction.GetProperty("Source_ZXCode", BindingFlags.Public | BindingFlags.Instance)
                ?.SetValue(codeChild, "ApplyRules(\"DoubleScore=1\")", null);
            var list2 = (System.Collections.IList)actionsProp.GetValue(chooseShared, null);
            list2.Add(resChild);
            list2.Add(codeChild);

            Assert.Equal(
                CustomChoiceMode.SharedVote,
                CustomMapAnalyzer.ClassifyActionChoiceMode(chooseShared));

            // Global @Var assignment is SharedVote unless declared in PerPlayerVar
            object chooseVar = Activator.CreateInstance(GameBridge.TypeZXActionChooseOption);
            object varCodeChild = Activator.CreateInstance(GameBridge.TypeZXActionGenericCode);
            GameBridge.TypeZXAction.GetProperty("Source_ZXCode", BindingFlags.Public | BindingFlags.Instance)
                ?.SetValue(varCodeChild, "DifficultyTier += 1;", null);
            var list3 = (System.Collections.IList)actionsProp.GetValue(chooseVar, null);
            list3.Add(varCodeChild);

            Assert.Equal(
                CustomChoiceMode.SharedVote,
                CustomMapAnalyzer.ClassifyActionChoiceMode(chooseVar));
            Assert.Equal(
                CustomChoiceMode.PerPlayer,
                CustomMapAnalyzer.ClassifyActionChoiceMode(chooseVar, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "DifficultyTier" }));
        }

        [Fact]
        public void CustomMapAnalyzer_WaveScaling_Matches50DaysAndGenericBounds()
        {
            var profile50Days = new CustomMapProfile
            {
                LevelNumericId = CustomMapAnalyzer.FiftyDaysLevelNumericId,
                ForceRandomGeneration = true,
                AllowMultiFactionRandomGen = true,
                Is50DaysChallenge = true,
                EndTimeHours = 50 * 24,
                Tau = 0.50f,
                BetaGift = 0.55f
            };

            CustomMapAnalyzer.ComputeCustomWaveScale(profile50Days, 2, CoopBalancePreset.Balanced, false, true, false, 1104, out float m2ArchonFinal);
            CustomMapAnalyzer.ComputeCustomWaveScale(profile50Days, 2, CoopBalancePreset.Balanced, true, true, false, 1104, out float m2MfFinal);
            CustomMapAnalyzer.ComputeCustomWaveScale(profile50Days, 3, CoopBalancePreset.Balanced, true, true, false, 1104, out float m3MfFinal);
            CustomMapAnalyzer.ComputeCustomWaveScale(profile50Days, 2, CoopBalancePreset.BalancedPlus, true, true, false, 1104, out float m2MfFinalPlus);
            CustomMapAnalyzer.ComputeCustomWaveScale(profile50Days, 2, CoopBalancePreset.Balanced, true, false, true, 168, out float m2MfWave1);

            Assert.Equal(1.15f, m2ArchonFinal, 3);
            Assert.Equal(1.55f, m2MfFinal, 3);
            Assert.Equal(2.05f, m3MfFinal, 3);
            Assert.Equal(1.90f, m2MfFinalPlus, 3);
            Assert.Equal(0.75f, m2MfWave1, 3);

            var genericShortMap = new CustomMapProfile
            {
                Is50DaysChallenge = false,
                EndTimeHours = 1200,
                Tau = 0.50f,
                BetaGift = 0.60f
            };
            CustomMapAnalyzer.ComputeCustomWaveScale(genericShortMap, 2, CoopBalancePreset.Balanced, true, true, false, 1100, out float genFinal);
            Assert.InRange(genFinal, 0.90f, 1.85f);
        }

        [Fact]
        public void AuthorSdkSyscallsAndSharedInnStore_WorkAndRoundTripDeterministically()
        {
            CustomLevelRuntimeManager.Reset();
            CoopSharedInnStore.Reset();

            Assert.True(CustomLevelRuntimeManager.TryExecuteAuthorSdkLogSyscall("TABCOOP:PerPlayerVar(CustomBuff)"));
            Assert.True(CustomLevelRuntimeManager.TryExecuteAuthorSdkLogSyscall("TABCOOP:NextChoiceMode(PerPlayer)"));
            Assert.False(CustomLevelRuntimeManager.TryExecuteAuthorSdkLogSyscall("Normal log line"));

            var vars = CustomLevelRuntimeManager.GetRegisteredPerPlayerVarSnapshot();
            Assert.Contains("CustomBuff", vars);

            CoopSharedInnStore.ArmNextPlacedInnAsShared(2);
            Assert.False(CoopSharedInnStore.ConsumeArmedSharedInnFlag(1));
            Assert.True(CoopSharedInnStore.ConsumeArmedSharedInnFlag(2));
            Assert.False(CoopSharedInnStore.ConsumeArmedSharedInnFlag(2));

            CoopSharedInnStore.ArmNextPlacedInnAsShared(3);
            string serialized = CoopSharedInnStore.SerializeState();
            ulong h1 = CoopSharedInnStore.ComputeHash();

            CoopSharedInnStore.Reset();
            Assert.Equal(0UL, CoopSharedInnStore.ComputeHash());

            CoopSharedInnStore.DeserializeState(serialized);
            ulong h2 = CoopSharedInnStore.ComputeHash();
            Assert.Equal(h1, h2);
            Assert.True(CoopSharedInnStore.ConsumeArmedSharedInnFlag(3));

            CustomLevelRuntimeManager.Reset();
            CoopSharedInnStore.Reset();
        }

        [Fact]
        public void CustomLevelAssetSync_WorkshopPromptDecision_ClassifiesHeavyAudioAndSmallPacks()
        {
            Assert.False(CustomLevelAssetSync.ShouldPromptWorkshopSubscribe(0UL, 40L * 1024 * 1024, 80, hasAudioAssets: true));
            Assert.False(CustomLevelAssetSync.ShouldPromptWorkshopSubscribe(1680760154UL, 0L, 0, hasAudioAssets: false));

            // Heavy story campaigns (28 Years Later EN/ZH profile)
            Assert.True(CustomLevelAssetSync.ShouldPromptWorkshopSubscribe(1680760154UL, 34L * 1024 * 1024, 67, hasAudioAssets: true));
            Assert.True(CustomLevelAssetSync.ShouldPromptWorkshopSubscribe(1710713634UL, 37L * 1024 * 1024, 85, hasAudioAssets: true));

            // Tiny Strings.csv-only Workshop map stays silent & fast via 1-chunk transfer
            Assert.False(CustomLevelAssetSync.ShouldPromptWorkshopSubscribe(1559552741UL, 40L * 1024, 1, hasAudioAssets: false));

            // Threshold triggers: custom audio, >= 512 KB, or >= 4 external files
            Assert.True(CustomLevelAssetSync.ShouldPromptWorkshopSubscribe(123456UL, 64L * 1024, 1, hasAudioAssets: true));
            Assert.True(CustomLevelAssetSync.ShouldPromptWorkshopSubscribe(123456UL, 600L * 1024, 2, hasAudioAssets: false));
            Assert.True(CustomLevelAssetSync.ShouldPromptWorkshopSubscribe(123456UL, 120L * 1024, 4, hasAudioAssets: false));
        }

        [Fact]
        public void CustomLevelAssetSync_ChunkedTransfer_RoundTripsMultiMegabyteBundleWithin32KBFrames()
        {
            CustomLevelAssetSync.Reset();
            try
            {
                // Build a 4.6 MB bundle (far above Steam P2P's 1 MB reliable packet limit)
                // including a 2.2 MB PNG (matching Phase8.png) to verify both 4 MB single-file cap & chunk reassembly.
                byte[] stringsBytes = System.Text.Encoding.UTF8.GetBytes("ID,EN,ZH\nTITLE,28 Years Later,28年后\n");
                byte[] bigPng = new byte[2300 * 1024];
                byte[] extraPng = new byte[2200 * 1024];
                for (int i = 0; i < bigPng.Length; i += 97) bigPng[i] = (byte)(i & 0xFF);
                for (int i = 0; i < extraPng.Length; i += 89) extraPng[i] = (byte)((i * 3) & 0xFF);

                var entries = new List<CustomLevelAssetSync.AssetBundleEntry>
                {
                    new CustomLevelAssetSync.AssetBundleEntry { Rel = "Strings.csv", Bytes = stringsBytes },
                    new CustomLevelAssetSync.AssetBundleEntry { Rel = "Phase8.png", Bytes = bigPng },
                    new CustomLevelAssetSync.AssetBundleEntry { Rel = "Caliban.png", Bytes = extraPng }
                };

                byte[] payload = CustomLevelAssetSync.SerializeBundleEntries(1680760154UL, "28YL_P12", entries);
                Assert.NotNull(payload);
                Assert.True(payload.Length > 4 * 1024 * 1024);

                List<byte[]> chunks = CustomLevelAssetSync.SplitPayloadIntoChunks(payload, CustomLevelAssetSync.AssetChunkSizeBytes);
                Assert.True(chunks.Count > 100);
                foreach (byte[] c in chunks)
                    Assert.InRange(c.Length, 1, CustomLevelAssetSync.AssetChunkSizeBytes);

                // Feed chunks in reversed order into HandleAssetChunkPacket to verify order-independent reassembly
                MethodInfo handleChunk = typeof(CustomLevelAssetSync).GetMethod(
                    "HandleAssetChunkPacket",
                    BindingFlags.NonPublic | BindingFlags.Static);
                Assert.NotNull(handleChunk);

                for (int idx = chunks.Count - 1; idx >= 0; idx--)
                {
                    using (var ms = new MemoryStream())
                    using (var w = new BinaryWriter(ms))
                    {
                        w.Write(7); // bundleId
                        w.Write(payload.Length);
                        w.Write(chunks.Count);
                        w.Write(idx);
                        w.Write(chunks[idx].Length);
                        w.Write(chunks[idx]);
                        w.Flush();
                        ms.Position = 0;
                        using (var r = new BinaryReader(ms))
                        {
                            handleChunk.Invoke(null, new object[] { (byte)1, r });
                        }
                    }
                }

                FieldInfo cacheDirField = typeof(CustomLevelAssetSync).GetField("_clientActiveCacheDir", BindingFlags.NonPublic | BindingFlags.Static);
                string cacheDir = cacheDirField?.GetValue(null) as string;
                Assert.False(string.IsNullOrEmpty(cacheDir));
                Assert.True(Directory.Exists(cacheDir));
                Assert.Equal(stringsBytes, File.ReadAllBytes(Path.Combine(cacheDir, "Strings.csv")));
                Assert.Equal(bigPng.Length, new FileInfo(Path.Combine(cacheDir, "Phase8.png")).Length);
                Assert.Equal(extraPng.Length, new FileInfo(Path.Combine(cacheDir, "Caliban.png")).Length);
            }
            finally
            {
                CustomLevelAssetSync.Reset();
            }
        }

        [Fact]
        public void CustomLevelAssetSync_InspectContentDirectory_ExcludesTabLevelAndDetectsAudio()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "TABCoopMod_AssetInspect_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                File.WriteAllBytes(Path.Combine(tempDir, "CustomLevel.TABLevel"), new byte[1024 * 1024]);
                File.WriteAllBytes(Path.Combine(tempDir, "Portrait.png"), new byte[120 * 1024]);
                File.WriteAllBytes(Path.Combine(tempDir, "Strings.csv"), new byte[4 * 1024]);
                File.WriteAllBytes(Path.Combine(tempDir, "R12.mp3"), new byte[512 * 1024]);

                CustomLevelAssetSync.InspectContentDirectoryExternalAssets(tempDir, out int fileCount, out long totalBytes, out bool hasAudio);
                Assert.Equal(3, fileCount);
                Assert.Equal((120 + 4 + 512) * 1024L, totalBytes);
                Assert.True(hasAudio);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void StateHasher_ComputeScriptVariablesHash_IsOrderIndependentAndSkipsTabCoopInternalKeys()
        {
            var hostVars = new Dictionary<string, object>
            {
                ["Question"] = 12,
                ["Q1"] = 2,
                ["Ava"] = 1,
                ["Hard"] = 1,
                ["TABCoopInvokerPid"] = 1,
                ["TABCoop_DetState"] = "host-blob-A",
                ["__TABCoop_ChoiceEpoch"] = 3
            };
            var clientVars = new Dictionary<string, object>
            {
                ["__TABCoop_ChoiceEpoch"] = 99,
                ["TABCoopInvokerPid"] = 2,
                ["Hard"] = 1,
                ["Ava"] = 1,
                ["Q1"] = 2,
                ["Question"] = 12,
                ["TABCoop_DetState"] = "client-blob-B"
            };

            ulong h1 = TABCoopMod.Determinism.StateHasher.ComputeScriptVariablesHash(hostVars);
            ulong h2 = TABCoopMod.Determinism.StateHasher.ComputeScriptVariablesHash(clientVars);
            Assert.NotEqual(0UL, h1);
            Assert.Equal(h1, h2);

            clientVars["Q1"] = 1;
            ulong h3 = TABCoopMod.Determinism.StateHasher.ComputeScriptVariablesHash(clientVars);
            Assert.NotEqual(h1, h3);
        }

        [Fact]
        public void CustomLevelRuntimeManager_ReloadResetAndBindings_WorkCleanly()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();
            Assert.NotNull(GameBridge.TypeCNeutralJoinable);
            Assert.NotNull(GameBridge.TypeCScriptOnEnter);
            Assert.NotNull(GameBridge.TypeZXActionPlaySound);

            CustomLevelRuntimeManager.Reset();
            try
            {
                Assert.True(CustomLevelRuntimeManager.TryExecuteAuthorSdkLogSyscall("TABCOOP:PerPlayerVar(HeroTier)"));

                var pendingField = typeof(CustomLevelRuntimeManager).GetField("_pendingEpochs", BindingFlags.NonPublic | BindingFlags.Static);
                var pendingDict = (System.Collections.IDictionary)pendingField.GetValue(null);
                Type epochType = typeof(CustomLevelRuntimeManager).GetNestedType("PendingChoiceEpoch", BindingFlags.NonPublic);
                pendingDict[1] = Activator.CreateInstance(epochType);

                Assert.True(CustomLevelRuntimeManager.HasActiveBlockingPopup);

                CustomLevelRuntimeManager.ResetTransientRuntimeStateForReload();
                Assert.False(CustomLevelRuntimeManager.HasActiveBlockingPopup);
                Assert.Contains("HeroTier", CustomLevelRuntimeManager.GetRegisteredPerPlayerVarSnapshot());

                // Chained modals opened while modal #1 paused the session must inherit the pre-chain
                // unpaused state instead of leaving the game stuck paused after modal #2 closes.
                var capturePause = typeof(CustomLevelRuntimeManager).GetMethod(
                    "CapturePauseStateForPopupChain", BindingFlags.NonPublic | BindingFlags.Static);
                var restorePause = typeof(CustomLevelRuntimeManager).GetMethod(
                    "RestorePauseAfterEpoch", BindingFlags.NonPublic | BindingFlags.Static);
                TABCoopMod.Determinism.LockstepClock.SetSessionPause(false);

                bool wasPaused1 = (bool)capturePause.Invoke(null, null);
                Assert.False(wasPaused1);
                TABCoopMod.Determinism.LockstepClock.SetSessionPause(true); // Modal #1 engages pause

                bool wasPaused2 = (bool)capturePause.Invoke(null, null); // Modal #2 chains while paused by Modal #1
                Assert.False(wasPaused2);

                object ep2 = Activator.CreateInstance(epochType);
                epochType.GetField("WasPausedBefore")?.SetValue(ep2, wasPaused2);
                restorePause.Invoke(null, new[] { ep2 });
                Assert.False(TABCoopMod.Determinism.LockstepClock.PausedBySession);
            }
            finally
            {
                TABCoopMod.Determinism.LockstepClock.SetSessionPause(false);
                CustomLevelRuntimeManager.Reset();
            }
        }

        [Fact]
        public void GrantBonusTemplateCount_WritesIntoLevelStateDictionaryAndNotBrokenIListCast()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            PropertyInfo propBonus = GameBridge.LevelStateType.GetProperty("BonusEntityTemplates", BindingFlags.Public | BindingFlags.Instance);
            Assert.NotNull(propBonus);
            Assert.Equal(typeof(Dictionary<ulong, int>), propBonus.PropertyType);

            var bonusDict = new Dictionary<ulong, int>();
            Assert.False(GameBridge.GrantBonusTemplateCountCore(null, 12345UL, 1));
            Assert.False(GameBridge.GrantBonusTemplateCountCore(bonusDict, 0UL, 1));
            Assert.False(GameBridge.GrantBonusTemplateCountCore(bonusDict, 12345UL, 0));

            Assert.True(GameBridge.GrantBonusTemplateCountCore(bonusDict, 9001UL, 2));
            Assert.Equal(2, bonusDict[9001UL]);

            Assert.True(GameBridge.GrantBonusTemplateCountCore(bonusDict, 9001UL, 3));
            Assert.Equal(5, bonusDict[9001UL]);

            Assert.True(GameBridge.GrantBonusTemplateCountCore(bonusDict, 9002UL, 1));
            Assert.Equal(1, bonusDict[9002UL]);
            Assert.Equal(2, bonusDict.Count);
        }

        [Fact]
        public void SuppressPrematureUiPackApplyPatch_OnlySuppressesPendingModalPack_NeverSilentRewards()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            const BindingFlags StaticAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            PropertyInfo propTransport = typeof(CoopSessionManager).GetProperty("Transport", StaticAll);
            PropertyInfo propInSynced = typeof(CoopSessionManager).GetProperty("IsInSyncedLevel", StaticAll);
            object origTransport = propTransport.GetValue(null, null);
            bool origInSynced = (bool)propInSynced.GetValue(null, null);

            CustomLevelRuntimeManager.Reset();
            var stubTransport = new StubCustomLevelTransport();
            try
            {
                propTransport.SetValue(null, stubTransport, null);
                propInSynced.SetValue(null, true, null);
                CustomLevelRuntimeManager.EnterScriptScope();

                object modalPack = new object();
                object silentPack = new object();
                bool okApplied = false;

                Action<int> wAccept = null;
                Action wCancel = null;
                Action wOk = null;
                bool intercepted = CustomLevelRuntimeManager.TryInterceptMessageBoxCall(
                    modalKind: 2,
                    windowMessage: null,
                    origOnOption: null,
                    origOnCancel: null,
                    origOnOk: () => okApplied = true,
                    optionLabels: null,
                    wrappedOnOption: ref wAccept,
                    wrappedOnCancel: ref wCancel,
                    wrappedOnOk: ref wOk,
                    epochId: out int epochId,
                    pendingModalPack: modalPack);

                Assert.True(intercepted);
                Assert.True(epochId > 0);
                Assert.True(CustomLevelRuntimeManager.HasActiveBlockingPopup);
                Assert.True(CustomLevelRuntimeManager.IsPendingModalPack(modalPack));
                Assert.False(CustomLevelRuntimeManager.IsPendingModalPack(silentPack));

                // The pack owned by the open modal MUST be suppressed on local UI click...
                Assert.False(SuppressPrematureUiPackApplyPatch.Prefix(modalPack));
                // ...while unrelated silent (ShowWindow=false) packs MUST pass through even while modal is open!
                Assert.True(SuppressPrematureUiPackApplyPatch.Prefix(silentPack));
                Assert.True(SuppressPrematureUiPackApplyPatch.Prefix(null));

                // Once the synced choice commits, modalPack is released and callback executes.
                CustomLevelRuntimeManager.ApplySyncedChoiceCommand(new NetCommand
                {
                    Type = NetCommandType.CustomEventChoice,
                    PlayerId = 1,
                    CommandId = epochId,
                    MayorOptionIndex = 255
                });

                Assert.True(okApplied);
                Assert.False(CustomLevelRuntimeManager.HasActiveBlockingPopup);
                Assert.False(CustomLevelRuntimeManager.IsPendingModalPack(modalPack));
                Assert.True(SuppressPrematureUiPackApplyPatch.Prefix(modalPack));
            }
            finally
            {
                CustomLevelRuntimeManager.ExitScriptScope();
                TABCoopMod.Determinism.LockstepClock.SetSessionPause(false);
                CustomLevelRuntimeManager.Reset();
                propInSynced.SetValue(null, origInSynced, null);
                propTransport.SetValue(null, origTransport, null);
            }
        }

        [Fact]
        public void ApplySyncedChoiceCommand_BuffersEarlyArrivedChoiceAndDrainsWhenEpochOpens()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            const BindingFlags StaticAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            PropertyInfo propTransport = typeof(CoopSessionManager).GetProperty("Transport", StaticAll);
            PropertyInfo propInSynced = typeof(CoopSessionManager).GetProperty("IsInSyncedLevel", StaticAll);
            object origTransport = propTransport.GetValue(null, null);
            bool origInSynced = (bool)propInSynced.GetValue(null, null);

            CustomLevelRuntimeManager.Reset();
            var stubTransport = new StubCustomLevelTransport();
            try
            {
                propTransport.SetValue(null, stubTransport, null);
                propInSynced.SetValue(null, true, null);
                CustomLevelRuntimeManager.EnterScriptScope();

                // Simulate Peer A's CustomEventChoice arriving for epoch 1 BEFORE Peer B opens epoch 1 locally.
                CustomLevelRuntimeManager.ApplySyncedChoiceCommand(new NetCommand
                {
                    Type = NetCommandType.CustomEventChoice,
                    PlayerId = 1,
                    CommandId = 1,
                    MayorOptionIndex = 255
                });

                int okCount = 0;
                Action<int> wAccept = null;
                Action wCancel = null;
                Action wOk = null;
                bool intercepted = CustomLevelRuntimeManager.TryInterceptMessageBoxCall(
                    modalKind: 2,
                    windowMessage: null,
                    origOnOption: null,
                    origOnCancel: null,
                    origOnOk: () => okCount++,
                    optionLabels: null,
                    wrappedOnOption: ref wAccept,
                    wrappedOnCancel: ref wCancel,
                    wrappedOnOk: ref wOk,
                    epochId: out int epochId);

                Assert.True(intercepted);
                Assert.Equal(1, epochId);
                Assert.Equal(0, okCount);

                // Registering the tracked modal window drains the buffered early choice immediately in headless tests.
                CustomLevelRuntimeManager.RegisterTrackedWindow(epochId, new object());
                Assert.Equal(1, okCount);
                Assert.False(CustomLevelRuntimeManager.HasActiveBlockingPopup);

                // Duplicate choice for already-resolved epoch 1 must be ignored (never re-buffered or re-executed).
                CustomLevelRuntimeManager.ApplySyncedChoiceCommand(new NetCommand
                {
                    Type = NetCommandType.CustomEventChoice,
                    PlayerId = 2,
                    CommandId = 1,
                    MayorOptionIndex = 255
                });
                Assert.Equal(1, okCount);
                var earlyMap = (System.Collections.IDictionary)typeof(CustomLevelRuntimeManager)
                    .GetField("_earlyArrivedChoices", StaticAll).GetValue(null);
                Assert.Empty(earlyMap);

                // Verify MsgBoxShowMessageSyncPatch skips modal and runs continuation during PerPlayer inner resolution.
                FieldInfo fSuppressInner = typeof(CustomLevelRuntimeManager).GetField("_suppressInnerModalForResolvedPerPlayer", StaticAll);
                fSuppressInner.SetValue(null, true);
                try
                {
                    bool continued = false;
                    Action cont = () => continued = true;
                    bool runVanilla = MsgBoxShowMessageSyncPatch.Prefix(null, ref cont, out int state);
                    Assert.False(runVanilla);
                    Assert.True(continued);
                    Assert.Equal(0, state);
                }
                finally
                {
                    fSuppressInner.SetValue(null, false);
                }
            }
            finally
            {
                CustomLevelRuntimeManager.ExitScriptScope();
                TABCoopMod.Determinism.LockstepClock.SetSessionPause(false);
                CustomLevelRuntimeManager.Reset();
                propInSynced.SetValue(null, origInSynced, null);
                propTransport.SetValue(null, origTransport, null);
            }
        }

        [Fact]
        public void ProcessLevelEvents_DeferredUntilStartupScriptAndBlockingPopupsComplete()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            // 1. While ScriptOnGameStart is queued for PostMethods_OnStartFrame, Hour-0 events MUST wait.
            bool running = false;
            Assert.True(CustomLevelRuntimeManager.ShouldDeferProcessLevelEventsCore(
                startupScheduledPending: true,
                ref running,
                hasActiveBlockingPopup: false,
                scriptExecutionDepth: 0,
                hasCurrentZxScript: false));

            // 2. While ScriptOnGameStart is actively suspended on opening choice/reward modals, keep deferring.
            running = true;
            Assert.True(CustomLevelRuntimeManager.ShouldDeferProcessLevelEventsCore(
                startupScheduledPending: false,
                ref running,
                hasActiveBlockingPopup: true,
                scriptExecutionDepth: 0,
                hasCurrentZxScript: true));
            Assert.True(running);

            // 3. Once ScriptOnGameStart completes (no modal, no script depth, no ZXScript.Current),
            //    even if a broken action skipped onFinish, self-heal clears startupRunning and allows events.
            Assert.False(CustomLevelRuntimeManager.ShouldDeferProcessLevelEventsCore(
                startupScheduledPending: false,
                ref running,
                hasActiveBlockingPopup: false,
                scriptExecutionDepth: 0,
                hasCurrentZxScript: false));
            Assert.False(running);

            // 4. Mid-game blocking script popup also defers overlapping ProcessLevelEvents triggers.
            Assert.True(CustomLevelRuntimeManager.ShouldDeferProcessLevelEventsCore(
                startupScheduledPending: false,
                ref running,
                hasActiveBlockingPopup: true,
                scriptExecutionDepth: 0,
                hasCurrentZxScript: false));

            // 5. Standard Survival / custom maps without startup script or active popup run immediately.
            Assert.False(CustomLevelRuntimeManager.ShouldDeferProcessLevelEventsCore(
                startupScheduledPending: false,
                ref running,
                hasActiveBlockingPopup: false,
                scriptExecutionDepth: 0,
                hasCurrentZxScript: false));

            // 6. Verify Reset and ResetTransientRuntimeStateForReload clear startup deferral flags.
            const BindingFlags StaticAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            FieldInfo fPending = typeof(CustomLevelRuntimeManager).GetField("_startupScriptScheduledPending", StaticAll);
            FieldInfo fRunning = typeof(CustomLevelRuntimeManager).GetField("_startupScriptRunning", StaticAll);
            Assert.NotNull(fPending);
            Assert.NotNull(fRunning);

            fPending.SetValue(null, true);
            fRunning.SetValue(null, true);
            CustomLevelRuntimeManager.ResetTransientRuntimeStateForReload();
            Assert.False((bool)fPending.GetValue(null));
            Assert.False((bool)fRunning.GetValue(null));

            fPending.SetValue(null, true);
            fRunning.SetValue(null, true);
            CustomLevelRuntimeManager.Reset();
            Assert.False((bool)fPending.GetValue(null));
            Assert.False((bool)fRunning.GetValue(null));
        }

        private sealed class StubCustomLevelTransport : INetworkTransport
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
            public void SyncPeers(IEnumerable<PeerInfo> peers) { }
            public void DisconnectPeer(byte playerId) { }
            public void OnReturningToLobby() { }
            public void Dispose() { IsActive = false; }
        }
    }
}
