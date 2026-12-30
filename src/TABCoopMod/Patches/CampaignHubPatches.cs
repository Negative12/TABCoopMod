using System;
using System.Reflection;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Localization;
using TABCoopMod.Sync;

namespace TABCoopMod.Patches
{
    /// <summary>
    /// Harmony hooks keeping Co-op session state synchronized across the Campaign World Map hub,
    /// intro/outro cinematics, Mission launches, and return-to-map transitions.
    /// Host drives all configuration/section/modal choices; Clients mirror them read-only.
    /// </summary>
    public static class CampaignHubPatches
    {
        private static bool IsActiveSession => CoopSessionManager.IsSessionActive && CoopSessionManager.Transport != null;
        private static bool IsActiveClient => IsActiveSession && !CoopSessionManager.Transport.IsHost;
        private static bool IsActiveHost => IsActiveSession && CoopSessionManager.Transport.IsHost;

        [HarmonyPatch]
        public static class Patch_CampaignSys_OnLoadComplete
        {
            public static MethodBase TargetMethod()
            {
                return GameBridge.TypeZXSystemCampaign != null
                    ? AccessTools.Method(GameBridge.TypeZXSystemCampaign, ObfuscatedSymbols.Method_CampaignSys_OnLoadComplete, Type.EmptyTypes)
                    : null;
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                try
                {
                    LockstepClock.LoadingLevel = false;
                    LockstepClock.SetSessionPause(false);

                    if (!IsActiveSession) return;
                    if (CoopSessionManager.Transport.IsHost)
                        CampaignHubSyncManager.OnHostCampaignHubLoaded();
                    else
                        CampaignHubSyncManager.OnClientCampaignHubLoaded();
                }
                catch (Exception ex)
                {
                    ModLogger.Error("[CampaignHubPatches] OnLoadComplete_Postfix failed", ex);
                }
            }
        }

        [HarmonyPatch]
        public static class Patch_CampaignSys_SetSection
        {
            public static MethodBase TargetMethod() => GameBridge.MethodCampaignSetSection;

            [HarmonyPrefix]
            public static bool Prefix()
            {
                if (IsActiveClient && !CampaignHubSyncManager.IsMirroringHostAction)
                    return false;
                return true;
            }

            [HarmonyPostfix]
            public static void Postfix(int __0)
            {
                if (IsActiveHost)
                    CampaignHubSyncManager.OnHostSectionChanged(__0);
            }
        }

        [HarmonyPatch]
        public static class Patch_CampaignSys_OpenGameMenu
        {
            public static MethodBase TargetMethod() => GameBridge.MethodCampaignOpenGameMenu;

            [HarmonyPrefix]
            public static bool Prefix()
            {
                if (IsActiveClient)
                {
                    CampaignHubSyncManager.ToggleClientEscDialog();
                    return false;
                }
                return true;
            }
        }

        [HarmonyPatch]
        public static class Patch_CampaignSys_OnMissionClicked
        {
            public static MethodBase TargetMethod() => GameBridge.MethodCampaignOnMissionClicked;

            [HarmonyPrefix]
            public static bool Prefix()
            {
                if (IsActiveClient && !CampaignHubSyncManager.IsMirroringHostAction)
                    return false;
                return true;
            }
        }

        [HarmonyPatch]
        public static class Patch_CampaignSys_OpenMissionWindow
        {
            public static MethodBase TargetMethod() => GameBridge.MethodCampaignOpenMissionWindow;

            [HarmonyPostfix]
            public static void Postfix(object __0)
            {
                try
                {
                    if (!IsActiveHost || !CampaignHubSyncManager.IsInCampaignHub || CoopSessionManager.IsInSyncedLevel)
                        return;

                    string missionId = __0?.GetType().GetProperty("ID", BindingFlags.Public | BindingFlags.Instance)?.GetValue(__0) as string ?? string.Empty;
                    if (!string.IsNullOrEmpty(missionId))
                        CampaignHubSyncManager.NotifyHostModalOpened(CampaignModalKind.MissionBriefing, missionId);
                }
                catch { }
            }
        }

        [HarmonyPatch]
        public static class Patch_CampaignSys_ShowDifficultyDlg
        {
            public static MethodBase TargetMethod() => GameBridge.MethodCampaignShowDifficultyDlg;

            [HarmonyPrefix]
            public static bool Prefix()
            {
                if (IsActiveClient && !CampaignHubSyncManager.IsMirroringHostAction)
                    return false;
                return true;
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                if (IsActiveHost && DXModalScreen.IsInModal)
                    CampaignHubSyncManager.NotifyHostModalOpened(CampaignModalKind.Difficulty);
            }
        }

        [HarmonyPatch]
        public static class Patch_CampaignSys_ShowHeroChooseDlg
        {
            public static MethodBase TargetMethod() => GameBridge.MethodCampaignShowHeroChooseDlg;

            [HarmonyPrefix]
            public static bool Prefix()
            {
                if (IsActiveClient && !CampaignHubSyncManager.IsMirroringHostAction)
                    return false;
                return true;
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                if (IsActiveHost)
                {
                    if (DXModalScreen.IsInModal)
                        CampaignHubSyncManager.NotifyHostModalOpened(CampaignModalKind.HeroChoose);
                    else
                        CampaignHubSyncManager.MarkHostConfigDirty();
                }
            }
        }

        [HarmonyPatch]
        public static class Patch_CampaignSys_ShowNewsDlg
        {
            public static MethodBase TargetMethod() => GameBridge.MethodCampaignShowNewsDlg;

            [HarmonyPrefix]
            public static bool Prefix()
            {
                if (IsActiveClient && !CampaignHubSyncManager.IsMirroringHostAction)
                    return false;
                return true;
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                if (IsActiveHost && DXModalScreen.IsInModal)
                    CampaignHubSyncManager.NotifyHostModalOpened(CampaignModalKind.News);
            }
        }

        [HarmonyPatch]
        public static class Patch_CampaignSys_ShowCampaignScoreDlg
        {
            public static MethodBase TargetMethod() => GameBridge.MethodCampaignShowCampaignScoreDlg;

            [HarmonyPrefix]
            public static bool Prefix()
            {
                if (IsActiveClient && !CampaignHubSyncManager.IsMirroringHostAction)
                    return false;
                return true;
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                if (IsActiveHost && DXModalScreen.IsInModal)
                    CampaignHubSyncManager.NotifyHostModalOpened(CampaignModalKind.CampaignScore);
            }
        }

        [HarmonyPatch]
        public static class Patch_CampaignState_BuyResearch
        {
            public static MethodBase TargetMethod() => GameBridge.MethodCampaignStateBuyResearch;

            [HarmonyPrefix]
            public static bool Prefix()
            {
                if (IsActiveClient && !CampaignHubSyncManager.IsMirroringHostAction)
                    return false;
                return true;
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                if (IsActiveHost && CampaignHubSyncManager.IsInCampaignHub)
                    CampaignHubSyncManager.MarkHostConfigDirty();
            }
        }

        [HarmonyPatch]
        public static class Patch_CampaignState_RefundResearch
        {
            public static MethodBase TargetMethod() => GameBridge.MethodCampaignStateRefundResearch;

            [HarmonyPrefix]
            public static bool Prefix()
            {
                if (IsActiveClient && !CampaignHubSyncManager.IsMirroringHostAction)
                    return false;
                return true;
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                if (IsActiveHost && CampaignHubSyncManager.IsInCampaignHub)
                    CampaignHubSyncManager.MarkHostConfigDirty();
            }
        }

        [HarmonyPatch]
        public static class Patch_CampaignState_BuyHeroPerk
        {
            public static MethodBase TargetMethod() => GameBridge.MethodCampaignStateBuyHeroPerk;

            [HarmonyPrefix]
            public static bool Prefix()
            {
                if (IsActiveClient && !CampaignHubSyncManager.IsMirroringHostAction)
                    return false;
                return true;
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                if (IsActiveHost && CampaignHubSyncManager.IsInCampaignHub)
                    CampaignHubSyncManager.MarkHostConfigDirty();
            }
        }

        [HarmonyPatch]
        public static class Patch_CampaignState_RefundHeroPerk
        {
            public static MethodBase TargetMethod() => GameBridge.MethodCampaignStateRefundHeroPerk;

            [HarmonyPrefix]
            public static bool Prefix()
            {
                if (IsActiveClient && !CampaignHubSyncManager.IsMirroringHostAction)
                    return false;
                return true;
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                if (IsActiveHost && CampaignHubSyncManager.IsInCampaignHub)
                    CampaignHubSyncManager.MarkHostConfigDirty();
            }
        }

        [HarmonyPatch]
        public static class Patch_DXModalScreen_AddModal_CampaignClientGuard
        {
            public static MethodBase TargetMethod()
            {
                return AccessTools.Method(typeof(DXModalScreen), "AddModal", new[] { typeof(DXObject), typeof(DXObject) });
            }

            [HarmonyPrefix]
            public static bool Prefix()
            {
                // Suppress local tutorials and non-Host popups on Client inside Campaign Hub.
                if (IsActiveClient && CampaignHubSyncManager.IsInCampaignHub && !CampaignHubSyncManager.IsMirroringHostModal)
                    return false;
                return true;
            }

            [HarmonyPostfix]
            public static void Postfix(DXObject __0)
            {
                if (IsActiveClient && CampaignHubSyncManager.IsMirroringHostModal && __0 != null)
                    GameBridge.MakeModalReadOnlyForClient(__0);
            }
        }

        [HarmonyPatch]
        public static class Patch_LevelSys_InitLevel_CampaignLaunchNotice
        {
            public static MethodBase TargetMethod()
            {
                return GameBridge.TypeZXSystemGameLevel != null
                    ? AccessTools.Method(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_InitLevel)
                    : null;
            }

            [HarmonyPrefix]
            public static void Prefix()
            {
                try
                {
                    if (!IsActiveHost) return;
                    // Never emit a fresh Campaign mission launch notice or overwrite RoomPhase
                    // during Host symmetric snapshot reloads / mid-game desync reloads.
                    if (CoopSessionManager.IsHostSnapshotReloadPending
                        || CoopSessionManager.IsSnapshotReloadOrBarrierInProgress)
                    {
                        return;
                    }
                    object cs = GameBridge.CurrentCampaignStateObject;
                    if (cs == null) return;

                    string curId = cs.GetType().GetProperty("IDCurrentMission", BindingFlags.Public | BindingFlags.Instance)?.GetValue(cs) as string ?? string.Empty;
                    string curName = string.Empty;
                    try
                    {
                        var tMission = GameBridge.GameAssembly?.GetType("ZX.ZXMission");
                        object mission = tMission != null
                            ? AccessTools.Method(tMission, ObfuscatedSymbols.Method_GetCurrentSingleton, Type.EmptyTypes)?.Invoke(null, null)
                            : null;
                        curName = mission?.GetType().GetProperty("Name", BindingFlags.Public | BindingFlags.Instance)?.GetValue(mission) as string ?? string.Empty;
                    }
                    catch { }
                    CampaignHubSyncManager.OnHostLaunchingCampaignMission(curId, curName);
                }
                catch { }
            }
        }

        [HarmonyPatch]
        public static class Patch_ZXGame_SaveGameFlow_ClientProtect
        {
            public static MethodBase TargetMethod()
            {
                return GameBridge.TypeZXGame != null
                    ? AccessTools.Method(
                        GameBridge.TypeZXGame,
                        ObfuscatedSymbols.Method_ZXGame_SaveGameFlow,
                        new[] { typeof(string), typeof(Action), typeof(bool), typeof(bool) })
                    : null;
            }

            [HarmonyPrefix]
            public static bool Prefix(Action __1)
            {
                if (!IsActiveClient)
                    return true;

                // Protect Client/local saves during active Co-op sessions (especially shared-disk loopback tests)
                // while still running any continuation callbacks (e.g. Campaign progression flows).
                __1?.Invoke();
                return false;
            }
        }

        [HarmonyPatch]
        public static class Patch_ZXGame_ExitLevelToCampaign
        {
            public static MethodBase TargetMethod() => GameBridge.MethodZXGameExitToCampaign;

            [HarmonyPrefix]
            public static bool Prefix(Action __1)
            {
                if (!IsActiveClient)
                    return true;

                if (!GameBridge.IsLevelEnded() && !CampaignHubSyncManager.ClientAwaitingHostReturnFromMission)
                {
                    GameBridge.ShowTopBanner(Loc.T("camp.host_only_abort"), System.Drawing.Color.OrangeRed, 2000);
                    return false;
                }

                // Client clicked OK on Mission End before Host landed on Campaign World Map:
                // hold cleanly and wait for Host's authoritative CampaignHubSnapshot.
                CampaignHubSyncManager.OnClientEarlyMissionEndExitRequested();
                __1?.Invoke();
                return false;
            }
        }

        [HarmonyPatch]
        public static class Patch_ZXGame_PlayVideo_CutsceneNotice
        {
            public static MethodBase TargetMethod() => GameBridge.MethodZXGamePlayVideo;

            [HarmonyPrefix]
            public static void Prefix()
            {
                if (IsActiveHost)
                    CampaignHubSyncManager.OnHostCutsceneStarted(Loc.Wire("camp.cutscene_video"));
            }
        }

        [HarmonyPatch]
        public static class Patch_ZXGame_PlayTextClip_CutsceneNotice
        {
            public static MethodBase TargetMethod() => GameBridge.MethodZXGamePlayTextClip;

            [HarmonyPrefix]
            public static void Prefix()
            {
                if (IsActiveHost)
                    CampaignHubSyncManager.OnHostCutsceneStarted(Loc.Wire("camp.cutscene_brief"));
            }
        }

        [HarmonyPatch]
        public static class Patch_ZXGame_ShowCampaignCompleted_CutsceneNotice
        {
            public static MethodBase TargetMethod() => GameBridge.MethodZXGameShowCampaignCompleted;

            [HarmonyPrefix]
            public static void Prefix()
            {
                if (IsActiveHost)
                    CampaignHubSyncManager.OnHostCutsceneStarted(Loc.Wire("camp.cutscene_end"));
            }
        }

        [HarmonyPatch]
        public static class Patch_ZXLevelState_SetInCampaignSwarmDeploy
        {
            public static MethodBase TargetMethod() => GameBridge.MethodSetInCampaignSwarmDeploy;

            [HarmonyPrefix]
            public static bool Prefix(bool __0)
            {
                if (!__0
                    && CommandInterceptor.IsInterceptionEnabled
                    && !CommandExecutor.IsReplayingCommand
                    && GameBridge.IsCampaignSwarmDeploymentMode())
                {
                    if (!CampaignHubSyncManager.HostSwarmStartWaveDispatchPending)
                    {
                        CampaignHubSyncManager.HostSwarmStartWaveDispatchPending = true;
                        CommandInterceptor.OnLocalCommandCaptured?.Invoke(new NetCommand
                        {
                            Type = NetCommandType.StartSwarmWave,
                            PlayerId = CommandInterceptor.LocalPlayerId
                        });
                    }
                    // Vanilla's Start Wave callback sets DXGame.Paused=false & PauseBtn.Enabled=true
                    // immediately after clearing InCampaignSwarmMissionDeploymentMode; re-lock locally
                    // until the synchronized StartSwarmWave turn replays identically on all peers.
                    GameBridge.MaintainSwarmDeploymentLockBeforeWaveStart();
                    DXGame.Current?.InvokeOnStartFrame(GameBridge.MaintainSwarmDeploymentLockBeforeWaveStart);
                    return false;
                }
                return true;
            }
        }

        [HarmonyPatch]
        public static class Patch_CampaignSys_OnStartFrame
        {
            public static MethodBase TargetMethod() =>
                GameBridge.TypeZXSystemCampaign != null
                    ? AccessTools.DeclaredMethod(GameBridge.TypeZXSystemCampaign, "OnStartFrame", Type.EmptyTypes)
                    : null;

            [HarmonyPostfix]
            public static void Postfix()
            {
                try
                {
                    // Runs inside DXGame.LockSystems.EnterReadLock() without try/finally;
                    // never let any exception escape and leak _NReaders (which would spinlock MainThread on Dispose).
                    TABCoopMod.UI.CampaignHubMissionSkipOverlay.Tick();
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[CampaignHubPatches] CampaignHubMissionSkipOverlay.Tick failed: {ex.Message}");
                }
            }
        }

        [HarmonyPatch]
        public static class Patch_CampaignSys_OnDispose
        {
            public static MethodBase TargetMethod() =>
                GameBridge.TypeZXSystemCampaign != null
                    ? AccessTools.DeclaredMethod(GameBridge.TypeZXSystemCampaign, "OnDispose", Type.EmptyTypes)
                    : null;

            [HarmonyPrefix]
            public static void Prefix()
            {
                TABCoopMod.UI.CampaignHubMissionSkipOverlay.Reset();
            }
        }
    }
}
