using System;
using System.Reflection;
using HarmonyLib;
using TABCoopMod.Core;
using TABCoopMod.Sync;

namespace TABCoopMod.Patches
{
    internal static class LevelEndSyncHelper
    {
        private static bool IsSyncedOrReloadingSession()
        {
            return CoopSessionManager.IsSessionActive
                && CoopSessionManager.Transport != null
                && (CoopSessionManager.IsInSyncedLevel || CoopSessionManager.IsSnapshotReloadOrBarrierInProgress);
        }

        public static bool HandleTriggerGameEndPrefix(bool won)
        {
            if (!IsSyncedOrReloadingSession())
                return true;

            if (!won
                && CoopSessionManager.IsMultiFactionActive
                && CoopSessionManager.DefeatRule == MultiFactionDefeatRule.AllBasesLost
                && FactionOwnershipTracker.CountAliveCommandCenters() > 0)
            {
                ModLogger.Info("[LevelEndSyncPatch] Suppressed TriggerGameEnd(won=false) under AllBasesLost rule while surviving CommandCenter(s) remain.");
                return false;
            }

            if (CoopSessionManager.IsSnapshotReloadOrBarrierInProgress && !CoopSessionManager.IsReceivingRemoteLevelEnd)
            {
                ModLogger.Info($"[LevelEndSyncPatch] Suppressed transient TriggerGameEnd(won={won}) while snapshot reload/barrier is in progress.");
                return false;
            }

            if (CoopSessionManager.Transport.IsHost)
            {
                CoopSessionManager.NotifyHostLevelEnded(won);
                return true;
            }

            if (CoopSessionManager.IsReceivingRemoteLevelEnd)
                return true;

            ModLogger.Info($"[LevelEndSyncPatch] Suppressed premature Client TriggerGameEnd(won={won}) while awaiting Host end state.");
            return false;
        }

        public static bool HandleShowGameEndPrefix(bool won, bool isIntroDelay, string source)
        {
            if (!isIntroDelay)
                return true;

            if (!IsSyncedOrReloadingSession())
                return true;

            if (!won
                && CoopSessionManager.IsMultiFactionActive
                && CoopSessionManager.DefeatRule == MultiFactionDefeatRule.AllBasesLost
                && FactionOwnershipTracker.CountAliveCommandCenters() > 0)
            {
                ModLogger.Info($"[LevelEndSyncPatch] Suppressed {source}(won=false) under AllBasesLost rule while surviving CommandCenter(s) remain.");
                return false;
            }

            if (CoopSessionManager.IsSnapshotReloadOrBarrierInProgress && !CoopSessionManager.IsReceivingRemoteLevelEnd)
            {
                ModLogger.Info($"[LevelEndSyncPatch] Suppressed transient {source}(won={won}) while snapshot reload/barrier is in progress.");
                return false;
            }

            if (CoopSessionManager.Transport.IsHost)
            {
                CoopSessionManager.NotifyHostLevelEnded(won);
                return true;
            }

            if (CoopSessionManager.IsReceivingRemoteLevelEnd)
                return true;

            ModLogger.Info($"[LevelEndSyncPatch] Suppressed premature Client {source}(won={won}) while awaiting Host end state.");
            return false;
        }
    }

    [HarmonyPatch]
    public static class TriggerGameEndSyncPatch
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXSystemGameLevel != null
                ? AccessTools.Method(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_TriggerGameEnd, new[] { typeof(bool) })
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(bool __0)
        {
            return LevelEndSyncHelper.HandleTriggerGameEndPrefix(__0);
        }
    }

    [HarmonyPatch]
    public static class ShowCampaignEndSyncPatch
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.TypeZXSystemGameLevel != null
                ? AccessTools.Method(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_ShowCampaignEnd, new[] { typeof(bool), typeof(bool) })
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(bool __0, bool __1)
        {
            return LevelEndSyncHelper.HandleShowGameEndPrefix(__0, __1, "ShowCampaignEnd");
        }

        [HarmonyFinalizer]
        public static Exception Finalizer(Exception __exception, bool __0)
        {
            if (__exception == null)
                return null;

            if (!CoopSessionManager.IsSessionActive || !CoopSessionManager.IsInSyncedLevel)
                return __exception;

            try
            {
                ModLogger.Error("[LevelEndSyncPatch] ShowCampaignEnd failed; falling back to generic end panel.", __exception);
                GameBridge.ShowFallbackGameEnd(__0);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LevelEndSyncPatch] fallback end panel failed: {ex.Message}");
            }

            // Campaign end is a UI transition; do not let a campaign-state null reference
            // terminate the whole co-op session. The fallback above has already marked the
            // level as ended and shown a generic end panel when possible.
            return null;
        }
    }
}
