using System;
using System.Reflection;
using HarmonyLib;
using TABCoopMod.Core;
using TABCoopMod.Sync;

namespace TABCoopMod.Patches
{
    /// <summary>
    /// Syncs the campaign tech tree (ResearchPoints / EmpirePoints / research unlocks) across
    /// peers in Archon campaign.
    ///
    /// The world map (ZXSystemCampaign) runs OUTSIDE the lockstep sandbox, so vanilla never
    /// deterministically shares ZXCampaignState between Host and Client — yet in Archon both players
    /// share one campaign and therefore one tech tree. We intercept the two ZXCampaignState mutators
    /// (unlock research / undo research) and broadcast a full tech-state snapshot after every change;
    /// the receiving peer applies it by writing the fields directly (via GameBridge.ApplyCampaignTechState),
    /// which does NOT re-enter these mutators, so there is no echo loop.
    /// </summary>
    internal static class CampaignTechSyncPatch
    {
        [HarmonyPatch]
        public static class Patch_CampaignState_UnlockResearch_Sync
        {
            public static MethodBase TargetMethod()
            {
                return AccessTools.Method(
                    typeof(ZX.ZXCampaignState),
                    ObfuscatedSymbols.Method_CampaignState_UnlockResearch,
                    new[] { typeof(string) });
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                CoopSessionManager.BroadcastCampaignTechState();
            }
        }

        [HarmonyPatch]
        public static class Patch_CampaignState_UndoResearch_Sync
        {
            public static MethodBase TargetMethod()
            {
                return AccessTools.Method(
                    typeof(ZX.ZXCampaignState),
                    ObfuscatedSymbols.Method_CampaignState_UndoResearch,
                    new[] { typeof(string) });
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                CoopSessionManager.BroadcastCampaignTechState();
            }
        }

        [HarmonyPatch]
        public static class Patch_CampaignState_SelectHeroPerk_Sync
        {
            public static MethodBase TargetMethod()
            {
                return AccessTools.Method(
                    typeof(ZX.ZXCampaignState),
                    ObfuscatedSymbols.Method_CampaignState_SelectHeroPerk,
                    new[] { typeof(ZX.ZXHeroPerk) });
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                CoopSessionManager.BroadcastCampaignTechState();
            }
        }

        [HarmonyPatch]
        public static class Patch_CampaignState_UndoHeroPerk_Sync
        {
            public static MethodBase TargetMethod()
            {
                return AccessTools.Method(
                    typeof(ZX.ZXCampaignState),
                    ObfuscatedSymbols.Method_CampaignState_UndoHeroPerk,
                    new[] { typeof(ZX.ZXHeroPerk) });
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                CoopSessionManager.BroadcastCampaignTechState();
            }
        }
    }
}
