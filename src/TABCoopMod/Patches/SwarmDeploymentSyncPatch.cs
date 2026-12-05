using System.Reflection;
using HarmonyLib;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Sync;

namespace TABCoopMod.Patches
{
    /// <summary>
    /// Syncs the end of the campaign swarm-mission "deployment mode" (帝国点数布防阶段) across
    /// peers in Archon campaign.
    ///
    /// A swarm mission starts with ZXLevelState.InCampaignSwarmMissionDeploymentMode == true and the
    /// engine paused (StartNewLevelPaused == true), letting every player place defenses with Empire
    /// Points. The "Start" button is the ONLY thing that clears the flag (and unpauses) — it is a
    /// local UI action, so without this patch one peer would leave deployment while the other stays
    /// paused. We intercept the flag setter and broadcast the true→false transition; the receiving
    /// peer clears the flag (which in turn lets LockstepClock resume its normal pause handling).
    ///
    /// The flag is re-derived deterministically on every peer during mission setup, so only the
    /// "Start" transition (true→false) needs to be shared.
    /// </summary>
    internal static class SwarmDeploymentSyncPatch
    {
        /// <summary>
        /// Set while a peer is programmatically applying a remote deployment-end (so the setter
        /// postfix does not re-broadcast and ping-pong).
        /// </summary>
        internal static bool SuppressBroadcast;

        [HarmonyPatch]
        public static class Patch_ZXLevelState_set_SwarmDeploymentMode
        {
            public static MethodBase TargetMethod()
            {
                return AccessTools.PropertySetter(
                    typeof(ZX.ZXLevelState),
                    "InCampaignSwarmMissionDeploymentMode");
            }

            [HarmonyPrefix]
            public static void Prefix(ref bool __state)
            {
                __state = GameBridge.IsInCampaignSwarmMissionDeploymentMode();
            }

            [HarmonyPostfix]
            public static void Postfix(bool __state)
            {
                if (SuppressBroadcast) return;

                bool wasDeployment = __state;
                bool nowDeployment = GameBridge.IsInCampaignSwarmMissionDeploymentMode();

                // Only the "Start" click (true -> false) is a non-deterministic transition worth syncing.
                if (wasDeployment && !nowDeployment)
                {
                    // The deployment phase ran as a session pause (see EnterSyncedLevel); end it locally
                    // and tell the other peer(s) to do the same.
                    LockstepClock.SetSessionPause(false);
                    CoopSessionManager.BroadcastSwarmDeploymentEnded();
                }
            }
        }
    }
}