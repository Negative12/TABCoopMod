using System;
using System.Reflection;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Patches;
using TABCoopMod.Sync;
using ZX;

namespace TABCoopMod.Patches
{
    /// <summary>
    /// Intercepts pause (configured Pause key + top-right HUD button) and game-speed (+/-) at the input layer
    /// instead of hooking DXGame.set_Paused. Hooking the setter broke level loading (the engine
    /// calls it during load). OnKeyDown/OnKeyUp and DXButton.Activate are only reached from UI/user input.
    /// </summary>
    public static class PauseAndSpeedInputPatch
    {
        private static FieldInfo _pauseButtonField;
        private static double _escConsumedByQuickMenuTicks = -10000.0;

        private static bool CanIntercept()
        {
            if (!CommandInterceptor.IsInterceptionEnabled) return false;
            if (LockstepClock.LoadingLevel) return false;
            if (DXGame.Current == null) return false;
            if (DXModalScreen.IsInModal) return false;
            if (CustomLevelRuntimeManager.HasActiveBlockingPopup) return false;
            return true;
        }

        private static bool IsPauseButton(DXButton button)
        {
            if (button == null) return false;
            object levelSys = GameBridge.LevelSystemInstance;
            if (levelSys == null) return false;
            if (_pauseButtonField == null && GameBridge.TypeZXSystemGameLevel != null)
            {
                _pauseButtonField = AccessTools.Field(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_PauseButton);
            }
            object pauseBtn = _pauseButtonField?.GetValue(levelSys);
            return pauseBtn != null && object.ReferenceEquals(button, pauseBtn);
        }

        private static bool IsCurrentlyPaused()
        {
            return LockstepClock.PausedBySession || (DXGame.Current != null && DXGame.Current.Paused);
        }

        [HarmonyPatch]
        public static class Patch_LevelSys_PauseKey
        {
            public static MethodBase TargetMethod()
            {
                return AccessTools.Method(GameBridge.TypeZXSystemGameLevel, "OnKeyDown", new[] { typeof(DXKeys) });
            }

            [HarmonyPriority(Priority.High)]
            [HarmonyPrefix]
            public static bool Prefix(DXKeys __0, ref bool __result)
            {
                if (__0 == DXKeys.Escape
                    && UI.CoopQuickMenuPanel.IsOpen
                    && !DXModalScreen.IsInModal)
                {
                    UI.CoopQuickMenuPanel.Close();
                    _escConsumedByQuickMenuTicks = DXHelper_Environment.Ticks;
                    __result = true;
                    return false;
                }

                if (__0 == DXKeys.F9
                    && CoopSessionManager.IsSessionActive
                    && CoopSessionManager.IsInSyncedLevel
                    && !LockstepClock.LoadingLevel
                    && !DXModalScreen.IsInModal
                    && !CustomLevelRuntimeManager.HasActiveBlockingPopup)
                {
                    CoopSessionManager.RequestManualResync();
                    __result = true;
                    return false;
                }

                if (__0 == DXKeys.F7
                    && CoopSessionManager.IsMultiFactionActive
                    && CoopSessionManager.IsInSyncedLevel
                    && !LockstepClock.LoadingLevel
                    && !DXModalScreen.IsInModal)
                {
                    UI.MultiFactionPanel.Toggle();
                    __result = true;
                    return false;
                }

                DXKeys adjKey = LocalPreferencesStore.AdjutantPanelToggleKey;
                if (adjKey != DXKeys.None
                    && __0 == adjKey
                    && !LockstepClock.LoadingLevel
                    && !DXModalScreen.IsInModal
                    && !CustomLevelRuntimeManager.HasActiveBlockingPopup
                    && AI.TacticalAdjutantManager.IsAvailableInCurrentLevel())
                {
                    UI.TacticalAdjutantPanel.ToggleDrawer();
                    __result = true;
                    return false;
                }

                if (TowerGarrisonManager.TryHandleKeyDown(__0))
                {
                    __result = true;
                    return false;
                }

                // Always query the active vanilla layout (Standard/WASD/Custom) instead of
                // hardcoding Space, so custom Pause bindings work and rebound Space is not hijacked.
                if (!GameBridge.IsKeyBoundToCommand(__0, ZXKeyboardCommand.Pause, DXKeys.Space)) return true;
                if (GameBridge.IsCampaignSwarmDeploymentMode())
                {
                    __result = true;
                    return false;
                }
                if (CoopSessionManager.IsGameplayInputLocked)
                {
                    __result = true;
                    return false;
                }
                if (!CanIntercept()) return true;

                PauseSyncController.RequestPause(!IsCurrentlyPaused());
                __result = true;
                return false;
            }
        }

        [HarmonyPatch]
        public static class Patch_DXButton_PauseActivate
        {
            public static MethodBase TargetMethod()
            {
                return AccessTools.Method(typeof(DXButton), "Activate", Type.EmptyTypes);
            }

            [HarmonyPrefix]
            public static bool Prefix(DXButton __instance)
            {
                if (!IsPauseButton(__instance)) return true;
                if (GameBridge.IsCampaignSwarmDeploymentMode())
                    return false;
                if (CoopSessionManager.IsGameplayInputLocked)
                    return false;
                if (!CanIntercept()) return true;

                // Preserve DXButton's native activation debounce while skipping the local Paused toggle.
                var scene = DXScene.Current;
                if (scene != null)
                {
                    if (__instance.LastTimeActivated + __instance.MinTimeBetweenActivations > scene.VirtualTimeInt)
                        return false;
                    __instance.LastTimeActivated = scene.VirtualTimeInt;
                }

                PauseSyncController.RequestPause(!IsCurrentlyPaused());
                return false;
            }
        }

        [HarmonyPatch]
        public static class Patch_LevelSys_OpenGameMenu
        {
            public static MethodBase TargetMethod()
            {
                return AccessTools.Method(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_OpenGameMenu, Type.EmptyTypes);
            }

            [HarmonyPrefix]
            public static bool Prefix()
            {
                if (!CoopSessionManager.IsSessionActive || !CoopSessionManager.IsInSyncedLevel) return true;
                if (LockstepClock.LoadingLevel || GameBridge.IsLevelEnded()) return true;
                if (CoopSessionManager.ConsumeDirectGameMenuBypass()) return true;
                if (DXModalScreen.IsInModal)
                {
                    CoopSessionManager.CancelPendingGameMenuOpen();
                    return true;
                }

                // Already synchronized-paused: let the native menu open.
                if (LockstepClock.PausedBySession)
                {
                    CoopSessionManager.CancelPendingGameMenuOpen();
                    return true;
                }

                // Do not let ESC / the top-right menu button pause this client locally first.
                // Apply a synchronized pause, then open the menu on a later frame.
                CoopSessionManager.RequestOpenGameMenuAfterPause();
                return false;
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                if (CoopSessionManager.IsSessionActive
                    && CoopSessionManager.IsInSyncedLevel
                    && DXModalScreen.IsInModal)
                {
                    CoopSessionManager.NotifyCoopGameMenuOpened();
                }
            }
        }

        [HarmonyPatch]
        public static class Patch_LevelSys_SpeedKeys
        {
            public static System.Reflection.MethodBase TargetMethod()
            {
                return AccessTools.Method(GameBridge.TypeZXSystemGameLevel, "OnKeyUp", new[] { typeof(DXKeys) });
            }

            [HarmonyPrefix]
            public static bool Prefix(DXKeys __0, ref bool __result)
            {
                if (__0 == DXKeys.Escape && _escConsumedByQuickMenuTicks > 0.0)
                {
                    double dt = DXHelper_Environment.Ticks - _escConsumedByQuickMenuTicks;
                    _escConsumedByQuickMenuTicks = -10000.0;
                    if (dt >= 0.0 && dt <= 600.0)
                    {
                        __result = true;
                        return false;
                    }
                }

                // H2: Vanilla F10 triggers synchronous 4K/8K/16K colony panorama rendering that locally
                // forces ZXGame.Current.Paused=true and freezes the main thread for 10-60s, oscillating
                // pause state and starving co-op turn acks. Allow F10 only when already synced-paused.
                if (__0 == DXKeys.F10
                    && !DXModalScreen.IsInModal
                    && CoopSessionManager.IsSessionActive
                    && CoopSessionManager.IsInSyncedLevel
                    && !LockstepClock.LoadingLevel
                    && !LockstepClock.PausedBySession)
                {
                    string msg = Localization.Loc.IsChinese
                        ? "请先同步暂停对局，再按 F10 拍摄全景截图"
                        : "Pause the co-op match first before using F10 panorama capture";
                    CommandExecutor.ShowBannerOutsideDet(msg, System.Drawing.Color.Gold, 3000);
                    ModLogger.Info("[PauseAndSpeedInputPatch] Blocked unpaused local F10 panorama capture during active co-op match.");
                    __result = true;
                    return false;
                }

                // Vanilla OnKeyUp hardcodes +/- (no ZXKeyboardCommand entry exists for game speed).
                double delta;
                switch (__0)
                {
                    case DXKeys.Subtract:
                    case DXKeys.OemMinus: delta = -0.2; break;
                    case DXKeys.Add:
                    case DXKeys.Oemplus: delta = 0.2; break;
                    default: return true;
                }

                if (CoopSessionManager.IsGameplayInputLocked)
                {
                    __result = true;
                    return false;
                }
                if (!CanIntercept()) return true;

                float speed = (float)Math.Max(0.2, Math.Min(20.0, DXGame.Current.GameSpeed + delta));
                CommandInterceptor.Dispatch(new NetCommand
                {
                    Type = NetCommandType.SetGameSpeed,
                    PlayerId = CommandInterceptor.LocalPlayerId,
                    GameSpeed = speed
                });
                __result = true;
                return false;
            }
        }

        /// <summary>
        /// M7: Blocks vanilla dev special key F11 (live Excel ZXDefaultParams reload + local Paused=true)
        /// during deterministic co-op / replay sessions so loose .xlsx files can never desync peers.
        /// </summary>
        [HarmonyPatch]
        public static class Patch_ZXGame_ProcessSpecialKeys_BlockF11
        {
            public static System.Reflection.MethodBase TargetMethod()
            {
                return GameBridge.TypeZXGame != null
                    ? AccessTools.Method(GameBridge.TypeZXGame, "ProcessSpecialKeys_KeyUp", new[] { typeof(DXKeys) })
                    : null;
            }

            [HarmonyPrefix]
            public static bool Prefix(DXKeys __0, ref bool __result)
            {
                if (__0 == DXKeys.F11 && LockstepClock.IsDeterministicModeActive)
                {
                    __result = true;
                    return false;
                }
                return true;
            }
        }
    }
}
