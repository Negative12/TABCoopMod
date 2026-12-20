using System;
using System.IO;
using System.Reflection;
using TABCoopMod.Sync;
using Xunit;

namespace TABCoopMod.Tests
{
    public sealed class WonderCrowdfundTests
    {
        private static void WriteBundle(BinaryWriter w, int gold, int wood = 0, int stone = 0, int iron = 0, int oil = 0)
        {
            w.Write(gold);
            w.Write(wood);
            w.Write(stone);
            w.Write(iron);
            w.Write(oil);
        }

        private static void LoadWonderState(
            int playerCount,
            Func<FunctionalWonderType, (WonderPhase Phase, bool ResearchUnlocked, byte Builder, ulong EntId, int ResTargetG, int ResContribG, int BuildTargetG, int BuildContribG, int P1BuildContribG)> config)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(true);
                w.Write((byte)playerCount);
                for (int i = 0; i < 3; i++)
                {
                    var cfg = config((FunctionalWonderType)i);
                    w.Write((byte)cfg.Phase);
                    w.Write(cfg.ResearchUnlocked);
                    w.Write(0);
                    w.Write(WonderCrowdfundManager.DefaultResearchDurationTicks);
                    w.Write(cfg.Builder);
                    w.Write(cfg.EntId);
                    WriteBundle(w, cfg.ResTargetG);
                    WriteBundle(w, cfg.ResContribG);
                    WriteBundle(w, cfg.BuildTargetG);
                    WriteBundle(w, cfg.BuildContribG);
                    for (int p = 1; p <= 3; p++)
                    {
                        WriteBundle(w, p == 1 ? cfg.ResContribG : 0);
                        WriteBundle(w, p == 1 ? cfg.P1BuildContribG : 0);
                    }
                }
                ms.Position = 0;
                using (var r = new BinaryReader(ms))
                {
                    WonderCrowdfundManager.ReadState(r);
                }
            }
        }

        [Fact]
        public void SpireEnergyScaling_IsIdempotent_AndMatchesDesignValues()
        {
            try
            {
                LoadWonderState(1, _ => (WonderPhase.ResearchFunding, false, (byte)0, 0UL, 8000, 0, 8000, 0, 0));
                Assert.Equal(800, WonderCrowdfundManager.GetScaledSpireEnergy(800));
                Assert.Equal(0, WonderCrowdfundManager.ComputeSpireEnergyScaleDelta(800, 800));

                LoadWonderState(2, _ => (WonderPhase.ResearchFunding, false, (byte)0, 0UL, 12000, 0, 12000, 0, 0));
                Assert.Equal(1200, WonderCrowdfundManager.GetScaledSpireEnergy(800));
                Assert.Equal(400, WonderCrowdfundManager.ComputeSpireEnergyScaleDelta(800, 800));
                Assert.Equal(0, WonderCrowdfundManager.ComputeSpireEnergyScaleDelta(1200, 800));
                Assert.Equal(500, WonderCrowdfundManager.ComputeSpireEnergyScaleDelta(1000, 1000));
                Assert.Equal(0, WonderCrowdfundManager.ComputeSpireEnergyScaleDelta(1500, 1000));

                LoadWonderState(3, _ => (WonderPhase.ResearchFunding, false, (byte)0, 0UL, 16000, 0, 16000, 0, 0));
                Assert.Equal(1600, WonderCrowdfundManager.GetScaledSpireEnergy(800));
                Assert.Equal(800, WonderCrowdfundManager.ComputeSpireEnergyScaleDelta(800, 800));
                Assert.Equal(0, WonderCrowdfundManager.ComputeSpireEnergyScaleDelta(1600, 800));
            }
            finally
            {
                WonderCrowdfundManager.Reset();
            }
        }

        [Fact]
        public void HandleWonderDestroyed_WhileBuilding_ResetsWithoutRefundAndAllowsRebuild()
        {
            FactionContextManager.Reset();
            WonderCrowdfundManager.Reset();
            try
            {
                LoadWonderState(2, kind => kind == FunctionalWonderType.Spire
                    ? (WonderPhase.Building, true, (byte)1, 12345UL, 12000, 12000, 12000, 12000, 6000)
                    : (WonderPhase.ResearchFunding, false, (byte)0, 0UL, 10500, 0, 10500, 0, 0));

                Assert.True(WonderCrowdfundManager.IsWonderBlockedGlobally(FunctionalWonderType.Spire));

                // Guard checks: zero ID, preview bit-63 ID, and mismatched ID must not reset.
                Assert.False(WonderCrowdfundManager.HandleWonderDestroyed(FunctionalWonderType.Spire, 0UL, recalculateFactions: false));
                Assert.False(WonderCrowdfundManager.HandleWonderDestroyed(FunctionalWonderType.Spire, 0x8000000000000000UL | 12345UL, recalculateFactions: false));
                Assert.False(WonderCrowdfundManager.HandleWonderDestroyed(FunctionalWonderType.Spire, 99999UL, recalculateFactions: false));
                Assert.Equal(WonderPhase.Building, WonderCrowdfundManager.GetState(FunctionalWonderType.Spire).Phase);

                // Matching destruction (e.g. CInfected calling Entity.Dispose() while IsBeingBuilt) resets to BuildFunding with 0% refund.
                Assert.True(WonderCrowdfundManager.HandleWonderDestroyed(FunctionalWonderType.Spire, 12345UL, recalculateFactions: false));
                var st = WonderCrowdfundManager.GetState(FunctionalWonderType.Spire);
                Assert.Equal(WonderPhase.BuildFunding, st.Phase);
                Assert.True(st.ResearchUnlocked);
                Assert.Equal((byte)0, st.BuilderPlayerId);
                Assert.Equal(0UL, st.BuildingEntityId);
                Assert.Equal(0, st.BuildContributed.Gold);
                Assert.Equal(0, st.PlayerBuildContrib[1].Gold);
                Assert.False(WonderCrowdfundManager.IsWonderBlockedGlobally(FunctionalWonderType.Spire));

                // Subsequent Dispose/RecordEntityDead call is strictly idempotent.
                Assert.False(WonderCrowdfundManager.HandleWonderDestroyed(FunctionalWonderType.Spire, 12345UL, recalculateFactions: false));
            }
            finally
            {
                WonderCrowdfundManager.Reset();
                FactionContextManager.Reset();
            }
        }

        [Fact]
        public void HandleWonderDestroyed_ResetsUnresearchedStateToResearchFunding()
        {
            WonderCrowdfundManager.Reset();
            try
            {
                LoadWonderState(2, kind => kind == FunctionalWonderType.Academy
                    ? (WonderPhase.Building, false, (byte)2, 22222UL, 10500, 0, 10500, 10500, 5000)
                    : (WonderPhase.ResearchFunding, false, (byte)0, 0UL, 10500, 0, 10500, 0, 0));

                Assert.True(WonderCrowdfundManager.HandleWonderDestroyed(FunctionalWonderType.Academy, 22222UL, recalculateFactions: false));
                var st = WonderCrowdfundManager.GetState(FunctionalWonderType.Academy);
                Assert.Equal(WonderPhase.ResearchFunding, st.Phase);
                Assert.Equal(0UL, st.BuildingEntityId);
                Assert.Equal(0, st.BuildContributed.Gold);
            }
            finally
            {
                WonderCrowdfundManager.Reset();
            }
        }

        [Fact]
        public void HandleWonderDestroyed_RefundsZeroStockToLiveLedger()
        {
            // Verify zero refund even when a live player ledger exists (vanilla zombie destruction grants 0% refund).
            var fcmType = typeof(FactionContextManager);
            var factionsField = fcmType.GetField("_factions", BindingFlags.NonPublic | BindingFlags.Static);
            var initProp = fcmType.GetProperty("IsInitialized", BindingFlags.Public | BindingFlags.Static);
            Assert.NotNull(factionsField);
            Assert.NotNull(initProp);

            FactionContextManager.Reset();
            WonderCrowdfundManager.Reset();
            try
            {
                var ledger = new FactionContextManager.FactionLedger();
                ledger.Economy.ResourceStorage = 1000;
                ledger.Economy.Gold = 500;
                var arr = (FactionContextManager.FactionLedger[])factionsField.GetValue(null);
                arr[1] = ledger;
                initProp.GetSetMethod(true).Invoke(null, new object[] { true });

                LoadWonderState(2, kind => kind == FunctionalWonderType.Spire
                    ? (WonderPhase.Building, true, (byte)1, 33333UL, 12000, 12000, 12000, 12000, 12000)
                    : (WonderPhase.ResearchFunding, false, (byte)0, 0UL, 10500, 0, 10500, 0, 0));

                Assert.True(WonderCrowdfundManager.HandleWonderDestroyed(FunctionalWonderType.Spire, 33333UL, recalculateFactions: false));
                Assert.Equal(500, ledger.Economy.Gold);
                Assert.Equal(WonderPhase.BuildFunding, WonderCrowdfundManager.GetState(FunctionalWonderType.Spire).Phase);
            }
            finally
            {
                WonderCrowdfundManager.Reset();
                FactionContextManager.Reset();
            }
        }

        [Fact]
        public void HandleCommandCenterDestroyed_ResetsBuildingTelescopeOnly_NeverCompleted()
        {
            WonderCrowdfundManager.Reset();
            try
            {
                LoadWonderState(2, kind => kind == FunctionalWonderType.Telescope
                    ? (WonderPhase.Building, true, (byte)1, 777UL, 10500, 10500, 10500, 10500, 10500)
                    : (WonderPhase.ResearchFunding, false, (byte)0, 0UL, 10500, 0, 10500, 0, 0));

                Assert.False(WonderCrowdfundManager.HandleCommandCenterDestroyed(888UL));
                Assert.True(WonderCrowdfundManager.HandleCommandCenterDestroyed(777UL));
                var st = WonderCrowdfundManager.GetState(FunctionalWonderType.Telescope);
                Assert.Equal(WonderPhase.BuildFunding, st.Phase);
                Assert.Equal(0UL, st.BuildingEntityId);
                Assert.Equal(0, st.BuildContributed.Gold);

                LoadWonderState(2, kind => kind == FunctionalWonderType.Telescope
                    ? (WonderPhase.Completed, true, (byte)1, 777UL, 10500, 10500, 10500, 10500, 10500)
                    : (WonderPhase.ResearchFunding, false, (byte)0, 0UL, 10500, 0, 10500, 0, 0));

                Assert.False(WonderCrowdfundManager.HandleCommandCenterDestroyed(777UL));
                Assert.Equal(WonderPhase.Completed, WonderCrowdfundManager.GetState(FunctionalWonderType.Telescope).Phase);
            }
            finally
            {
                WonderCrowdfundManager.Reset();
            }
        }
    }
}
