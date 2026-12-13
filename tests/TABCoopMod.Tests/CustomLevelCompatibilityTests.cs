using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using TABCoopMod.Commands;
using TABCoopMod.Core;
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
    }
}
