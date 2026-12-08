using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Determinism;

namespace TABCoopMod.Patches
{
    /// <summary>
    /// Captures a player's mayor pick as a MayorVoteOrSelect command (identified by the mayor's
    /// string ID, not the male/female random slot) so every peer applies the exact same mayor.
    ///
    /// Guards are strict: the engine applies initial mayors while restoring a save, so capture must
    /// stay completely inert during loading / before the level is live. (Hooking this method without
    /// guards previously crashed the process during level load.)
    /// </summary>
    [HarmonyPatch]
    public static class MayorSyncPatch
    {
        private static Type _mayorType;
        private static PropertyInfo _idProp;
        private static DXObject _activeMayorModal;
        private static int _lastDispatchedMayorLevel;
        private static int _lastDispatchedMayorTick = -1;
        private static double _lastDispatchedMayorWallMs = -10000.0;
        private static int _remoteMayorCommittedForCount = -1;
        private static int _remoteMayorCommittedTick = -1;

        internal static void SetActiveMayorWindow(DXObject modal)
        {
            _activeMayorModal = modal;
            ModLogger.Info($"[MayorSync] Tracked open mayor selection modal (inModal={DXModalScreen.IsInModal}).");
        }

        internal static void NotifyRemoteMayorCommitted(int currentMayorCount)
        {
            _remoteMayorCommittedForCount = currentMayorCount;
            _remoteMayorCommittedTick = DXGame.Current?.IAIterationInt ?? -1;
        }

        internal static void ClearRemoteMayorCommitted()
        {
            _remoteMayorCommittedForCount = -1;
            _remoteMayorCommittedTick = -1;
        }

        public static void CloseActiveMayorWindow()
        {
            var modal = _activeMayorModal;
            _activeMayorModal = null;
            if (modal == null || modal.Scene == null) return;

            if (!GameBridge.CloseZXWindow(modal))
            {
                try { DXModalScreen.RemoveModal(modal); }
                catch { }
            }
            ModLogger.Info("[MayorSync] Closed peer's open mayor selection modal after selection.");
        }

        internal static void ResetTracking()
        {
            _activeMayorModal = null;
            _lastDispatchedMayorLevel = 0;
            _lastDispatchedMayorTick = -1;
            _lastDispatchedMayorWallMs = -10000.0;
            _remoteMayorCommittedForCount = -1;
            _remoteMayorCommittedTick = -1;
        }

        internal static bool TryBeginLocalMayorDispatch(int mayorLevel, int curTick, double cooldownWallMs = 1500.0)
        {
            int currentCount = GameBridge.GetLevelCollectionCount("MayorStates");
            if (mayorLevel > 0 && currentCount >= mayorLevel)
                return false;

            double nowMs = DXHelper_Environment.Ticks;
            if (mayorLevel > 0
                && _lastDispatchedMayorLevel == mayorLevel
                && curTick >= _lastDispatchedMayorTick
                && (curTick - _lastDispatchedMayorTick) < 30
                && nowMs >= _lastDispatchedMayorWallMs
                && (nowMs - _lastDispatchedMayorWallMs) < cooldownWallMs)
            {
                return false;
            }

            _lastDispatchedMayorLevel = mayorLevel;
            _lastDispatchedMayorTick = curTick;
            _lastDispatchedMayorWallMs = nowMs;
            return true;
        }

        internal static bool IsRemoteMayorCommittedForCurrentCount()
        {
            if (_remoteMayorCommittedForCount < 0) return false;
            int cur = GameBridge.GetLevelCollectionCount("MayorStates");
            if (cur > _remoteMayorCommittedForCount)
            {
                ClearRemoteMayorCommitted();
                return false;
            }
            int curTick = DXGame.Current?.IAIterationInt ?? -1;
            if (_remoteMayorCommittedTick >= 0 && curTick >= 0 && (curTick < _remoteMayorCommittedTick || curTick - _remoteMayorCommittedTick > 60))
            {
                ClearRemoteMayorCommitted();
                return false;
            }
            return true;
        }

        public static MethodBase TargetMethod()
        {
            _mayorType = GameBridge.GameAssembly?.GetType("ZX.ZXMayor");
            if (_mayorType == null) return null;
            return AccessTools.Method(_mayorType, ObfuscatedSymbols.Method_ZXMayor_Apply, new[] { GameBridge.LevelStateType });
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance)
        {
            if (TABCoopMod.Sync.CoopSessionManager.IsGameplayInputLocked)
                return false;

            if (!CommandInterceptor.IsInterceptionEnabled
                || CommandExecutor.IsReplayingCommand
                || LockstepClock.LoadingLevel
                || LockstepClock.IsSimulationThreadActive
                || DXGame.Current == null
                || DXGame.Current.IAIterationInt <= 0)
                return true;

            if (__instance == null) return true;

            if (_idProp == null)
                _idProp = _mayorType?.GetProperty("ID", BindingFlags.Public | BindingFlags.Instance);
            string id = null;
            try { id = _idProp?.GetValue(__instance) as string; } catch { }
            if (string.IsNullOrEmpty(id)) return true;

            int mayorLevel = GameBridge.GetMayorLevel(__instance);
            int currentCount = GameBridge.GetLevelCollectionCount("MayorStates");
            int curTick = DXGame.Current.IAIterationInt;

            if (!TryBeginLocalMayorDispatch(mayorLevel, curTick))
            {
                ModLogger.Info($"[MayorSync] Suppressed duplicate local mayor click '{id}' (level={mayorLevel}, currentCount={currentCount}).");
                CloseActiveMayorWindow();
                return false;
            }

            _activeMayorModal = null;

            CommandInterceptor.Dispatch(new NetCommand
            {
                Type = NetCommandType.MayorVoteOrSelect,
                PlayerId = CommandInterceptor.LocalPlayerId,
                TargetSimTick = curTick,
                MayorId = id
            });
            return false;
        }
    }

    /// <summary>
    /// Tracks the local mayor selection ZXWindow opened by ZXGame.ShowMayorSelection so that
    /// when a peer's MayorVoteOrSelect executes first, any still-open mayor popup is closed.
    /// Also suppresses stale delayed popups once IsChoosingMayor has been cleared by the peer's pick.
    /// </summary>
    [HarmonyPatch]
    public static class MayorModalTrackerPatch
    {
        public struct MayorModalRandomState
        {
            public bool Active;
            public uint[] Mt;
            public int Mti;
        }

        public static MethodBase TargetMethod() =>
            AccessTools.Method(GameBridge.TypeZXGame, ObfuscatedSymbols.Method_ZXGame_ShowMayorSelection, Type.EmptyTypes);

        [HarmonyPrefix]
        public static bool Prefix(out MayorModalRandomState __state)
        {
            __state = new MayorModalRandomState { Active = !DXModalScreen.IsInModal };
            if (CommandInterceptor.IsInterceptionEnabled
                && GameBridge.CurrentLevelState != null
                && (!GameBridge.IsChoosingMayor() || MayorSyncPatch.IsRemoteMayorCommittedForCurrentCount()))
            {
                __state.Active = false;
                ModLogger.Info("[MayorSync] Suppressed stale ShowMayorSelection popup (already chosen or committed).");
                return false;
            }
            if (__state.Active)
            {
                GameBridge.SetZeroFeeMayorActive(
                    TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive
                    && (!TABCoopMod.Sync.FactionContextManager.IsInitialized || !TABCoopMod.Sync.FactionContextManager.ZeroTransferFeeActive));
                if (LockstepClock.IsDeterministicModeActive)
                {
                    DXRandomCtorPatch.CaptureState(DXLevel.Current?.Random, out __state.Mt, out __state.Mti);
                    int mayorLevel = Math.Min(4, Math.Max(1, GameBridge.GetLevelCollectionCount("MayorStates") + 1));
                    LockstepClock.ReseedLevelRandomForMayorSelection(mayorLevel);
                }
            }
            return true;
        }

        [HarmonyFinalizer]
        public static void Finalizer(MayorModalRandomState __state, Exception __exception)
        {
            if (__state.Active && LockstepClock.IsDeterministicModeActive)
            {
                var rng = DXLevel.Current?.Random;
                if (__state.Mt == null || !DXRandomCtorPatch.RestoreState(rng, __state.Mt, __state.Mti))
                    LockstepClock.ReanchorLevelRandomToCurrentTick();
            }
            if (__exception == null && __state.Active && DXModalScreen.IsInModal && GameBridge.IsChoosingMayor())
            {
                var modal = DXModalScreen.CurrentModalObject;
                if (GameBridge.IsZXWindow(modal))
                {
                    MayorSyncPatch.SetActiveMayorWindow(modal);
                }
            }
        }
    }

    /// <summary>
    /// Vanilla ZXGame.ShowMayorSelection only checks Level and Gender on ZXMayor.#=zoTuFkHI=.Values
    /// without checking ZXMayor.Active. Patch its Where predicates so inactive custom mayors
    /// (e.g., CoopMayor_ZeroTransferFee in single-player or Archon mode) are excluded from draws
    /// while remaining in the registry for save/load and selected-mayor display.
    /// </summary>
    [HarmonyPatch]
    public static class MayorSelectionActiveFilterPatch
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo showMethod = GameBridge.TypeZXGame != null
                ? AccessTools.Method(GameBridge.TypeZXGame, ObfuscatedSymbols.Method_ZXGame_ShowMayorSelection, Type.EmptyTypes)
                : null;
            if (showMethod == null || GameBridge.TypeZXMayor == null)
                yield break;

            var seen = new HashSet<MethodBase>();
            foreach (var ins in PatchProcessor.GetOriginalInstructions(showMethod))
            {
                if (ins.opcode == OpCodes.Ldftn && ins.operand is MethodInfo mi)
                {
                    var ps = mi.GetParameters();
                    if (mi.ReturnType == typeof(bool)
                        && ps.Length == 1
                        && ps[0].ParameterType == GameBridge.TypeZXMayor
                        && seen.Add(mi))
                    {
                        yield return mi;
                    }
                }
            }
        }

        [HarmonyPostfix]
        public static void Postfix(object __0, ref bool __result)
        {
            if (__result && __0 != null && !GameBridge.IsMayorActive(__0))
                __result = false;
        }
    }
}
