using System;
using System.Reflection;
using HarmonyLib;
using TABCoopMod.Core;
using TABCoopMod.Sync;

namespace TABCoopMod.Patches
{
    /// <summary>
    /// Syncs the campaign tech tree (ResearchPoints / EmpirePoints / research unlocks) and hero perks
    /// across peers in Archon campaign.
    ///
    /// The world map (ZXSystemCampaign) runs OUTSIDE the lockstep sandbox, so vanilla never
    /// deterministically shares ZXCampaignState between Host and Client — yet in Archon both players
    /// share one campaign and therefore one tech tree.
    ///
    /// Authority model (2026-12-06): the tech tree lives in a separate per-campaign file that the
    /// CLIENT does NOT have (its own file is stale/empty). If the client were allowed to mutate its own
    /// ZXCampaignState and broadcast the full state back, it would overwrite the host's full tree with
    /// that stale state (observed as "tech tree wiped but points remain"). Therefore ONLY the Host may
    /// mutate the tech tree / hero perks; the Client's mutation calls are blocked. After every Host
    /// mutation we broadcast the authoritative full state, and the Client applies it by writing fields
    /// directly (via GameBridge.ApplyCampaignTechState) — which does NOT re-enter these mutators, so
    /// there is no echo loop.
    /// </summary>
    internal static class CampaignTechSyncPatch
    {
        private static bool IsClientInActiveSession()
        {
            return CoopSessionManager.IsSessionActive
                && CoopSessionManager.Transport != null
                && !CoopSessionManager.Transport.IsHost;
        }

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

            [HarmonyPrefix]
            public static bool Prefix(string __0)
            {
                // Tech tree is host-authoritative; block client-side mutation.
                bool block = IsClientInActiveSession();
                if (!block)
                    ModLogger.Info($"[TechSync] UNLOCK id={__0}");
                return !block;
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
            private static int _undoDepth = 0;

            public static MethodBase TargetMethod()
            {
                return AccessTools.Method(
                    typeof(ZX.ZXCampaignState),
                    ObfuscatedSymbols.Method_CampaignState_UndoResearch,
                    new[] { typeof(string) });
            }

            [HarmonyPrefix]
            public static bool Prefix(string __0)
            {
                bool block = IsClientInActiveSession();
                if (!block)
                {
                    _undoDepth++;
                    ModLogger.Info(_undoDepth == 1
                        ? $"[TechSync] UNDO-TOP id={__0}"
                        : $"[TechSync] UNDO-REC depth={_undoDepth} id={__0}");
                }
                return !block;
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                if (IsClientInActiveSession()) return;
                _undoDepth--;
                if (_undoDepth < 0) _undoDepth = 0;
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

            [HarmonyPrefix]
            public static bool Prefix()
            {
                return !IsClientInActiveSession();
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

            [HarmonyPrefix]
            public static bool Prefix()
            {
                return !IsClientInActiveSession();
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                CoopSessionManager.BroadcastCampaignTechState();
            }
        }

        /// <summary>
        /// Diagnostic-only patch: logs the unlocked-research count BEFORE and AFTER the vanilla
        /// tech-mod application method (which runs the
        /// `IDResearchUnlocked.RemoveAll(id => !ZXResearch.dict.ContainsKey(id))` sanitize). This tells
        /// us definitively whether this method is the one wiping the tree on a level transition, or
        /// whether the wipe happens elsewhere during level play.
        /// </summary>
        [HarmonyPatch]
        public static class Patch_LevelSys_ApplyTechMods_Diagnostic
        {
            public static MethodBase TargetMethod()
            {
                if (GameBridge.TypeZXSystemGameLevel == null) return null;
                return AccessTools.Method(
                    GameBridge.TypeZXSystemGameLevel,
                    ObfuscatedSymbols.Method_LevelSys_ApplyTechMods,
                    Type.EmptyTypes);
            }

            [HarmonyPrefix]
            public static void Prefix()
            {
                LogUnlockedCount("before");
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                LogUnlockedCount("after");
            }

            private static void LogUnlockedCount(string when)
            {
                try
                {
                    int unlocked = -1;
                    object cs = GameBridge.GetCampaignStateObject();
                    if (cs != null)
                    {
                        var list = cs.GetType().GetProperty("IDResearchUnlocked", BindingFlags.Public | BindingFlags.Instance)?.GetValue(cs) as System.Collections.IList;
                        unlocked = list?.Count ?? -1;
                    }
                    ModLogger.Info($"[TechSync] APPLY-TECH-MODS {when}: unlocked={unlocked}");
                }
                catch (Exception ex)
                {
                    ModLogger.Info($"[TechSync] APPLY-TECH-MODS diag failed: {ex.Message}");
                }
            }
        }
    }
}
