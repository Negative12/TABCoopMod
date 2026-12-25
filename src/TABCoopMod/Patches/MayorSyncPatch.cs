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
        public const int MayorPopupSimDelayTicks = 180;

        private static Type _mayorType;
        private static PropertyInfo _idProp;
        private static DXObject _activeMayorModal;
        private static readonly List<string> _activeOfferedMayorIds = new List<string>(2);
        private static int _lastDispatchedMayorLevel;
        private static int _lastDispatchedMayorTick = -1;
        private static double _lastDispatchedMayorWallMs = -10000.0;
        private static int _remoteMayorCommittedForCount = -1;
        private static int _remoteMayorCommittedTick = -1;

        private static readonly object _popupScheduleLock = new object();
        private static volatile bool _pendingMayorPopupDue;
        private static int _pendingMayorPopupTargetTick = -1;
        private static bool _waitingForModalFreeRetry;
        private static int _recoveredChoosingForCount = -1;
        [ThreadStatic]
        private static bool _inLevelSysStartUpdate;
        private static string _lastLocalUiSelectedMayorId;
        private static int _lastLocalUiSelectedTick = -1;
        private static double _lastLocalUiSelectedWallMs = -10000.0;

        internal static bool InLevelSysStartUpdate
        {
            get => _inLevelSysStartUpdate;
            set => _inLevelSysStartUpdate = value;
        }

        internal static bool HasPendingMayorPopup
        {
            get
            {
                lock (_popupScheduleLock)
                    return _pendingMayorPopupDue;
            }
        }

        internal static bool ShouldUseSimTickMayorScheduler()
        {
            return TABCoopMod.Sync.CoopSessionManager.IsSessionActive
                && TABCoopMod.Sync.CoopSessionManager.IsInSyncedLevel
                && !TABCoopMod.Testing.DeterministicReplayVerifier.IsRunning
                && LockstepClock.IsDeterministicModeActive;
        }

        internal static bool IsActiveMayorWindowOpen()
        {
            var modal = _activeMayorModal;
            return modal != null && modal.Scene != null && DXModalScreen.IsInModal;
        }

        internal static bool TryInterceptWallClockMayorDelay(int delayMs, Action action)
        {
            if (delayMs != 6000 || action == null)
                return false;
            if (!ShouldUseSimTickMayorScheduler())
                return false;

            bool isLogicCtx = LockstepClock.InDeterministicContext || LockstepClock.IsLogicWorkerActive();
            Type decl = action.Method?.DeclaringType;
            Type levelSysType = GameBridge.TypeZXSystemGameLevel;
            bool fromLevelSys = _inLevelSysStartUpdate
                || (levelSysType != null && decl != null && (decl == levelSysType || decl.DeclaringType == levelSysType));
            if (!fromLevelSys || !isLogicCtx || !GameBridge.IsChoosingMayor())
            {
                ModLogger.Info($"[MayorSync-Diag] ExecuteWithDelay(6000) not intercepted: inStartUpdate={_inLevelSysStartUpdate}, inLogicCtx={isLogicCtx}, choosing={GameBridge.IsChoosingMayor()}, decl={decl?.FullName ?? "null"}");
                return false;
            }

            int curTick = DXGame.Current?.IAIterationInt ?? 0;
            ScheduleSimTickMayorPopup(curTick, MayorPopupSimDelayTicks);
            ModLogger.Info($"[MayorSync] Converted 6000ms wall-clock mayor popup timer to deterministic sim-tick trigger (curTick={curTick}, targetTick={curTick + MayorPopupSimDelayTicks}).");
            return true;
        }

        internal static void ScheduleSimTickMayorPopup(int curTick, int delayTicks = MayorPopupSimDelayTicks)
        {
            lock (_popupScheduleLock)
            {
                _pendingMayorPopupDue = true;
                _pendingMayorPopupTargetTick = Math.Max(0, curTick) + Math.Max(0, delayTicks);
                _waitingForModalFreeRetry = false;
            }
        }

        internal static void ScheduleMayorPopupRetryWhenModalFree(int curTick)
        {
            int target;
            lock (_popupScheduleLock)
            {
                _pendingMayorPopupDue = true;
                target = _pendingMayorPopupTargetTick = Math.Max(0, curTick);
                _waitingForModalFreeRetry = true;
            }
            ModLogger.Info($"[MayorSync] Deferred ShowMayorSelection while another modal is open (will open immediately on modal close, tick>={target}).");
        }

        internal static void CancelPendingMayorPopup(bool resetRecoveryCounter = false)
        {
            lock (_popupScheduleLock)
            {
                _pendingMayorPopupDue = false;
                _pendingMayorPopupTargetTick = -1;
                _waitingForModalFreeRetry = false;
                if (resetRecoveryCounter)
                    _recoveredChoosingForCount = -1;
            }
        }

        internal static void NoteLocalUiSelectedMayor(string mayorId, int curTick)
        {
            _lastLocalUiSelectedMayorId = mayorId;
            _lastLocalUiSelectedTick = curTick;
            _lastLocalUiSelectedWallMs = DXHelper_Environment.Ticks;
        }

        internal static bool ConsumeLocalUiSelectedMayor(string mayorId)
        {
            if (string.IsNullOrEmpty(mayorId) || string.IsNullOrEmpty(_lastLocalUiSelectedMayorId))
                return false;
            if (!string.Equals(_lastLocalUiSelectedMayorId, mayorId, StringComparison.Ordinal))
                return false;

            double nowMs = DXHelper_Environment.Ticks;
            bool fresh = nowMs >= _lastLocalUiSelectedWallMs && (nowMs - _lastLocalUiSelectedWallMs) <= 30000.0;
            _lastLocalUiSelectedMayorId = null;
            _lastLocalUiSelectedTick = -1;
            _lastLocalUiSelectedWallMs = -10000.0;
            return fresh;
        }

        internal static void TickPendingMayorPopup()
        {
            if (!ShouldUseSimTickMayorScheduler())
                return;
            if (TABCoopMod.Sync.CoopSessionManager.IsSnapshotReloadOrBarrierInProgress
                || LockstepClock.LoadingLevel
                || GameBridge.IsGameLoading()
                || GameBridge.IsLevelEnded()
                || !GameBridge.IsCurrentLevelSystemEnabled())
            {
                return;
            }

            var game = DXGame.Current;
            if (game == null || game.Disposing || GameBridge.CurrentLevelState == null)
                return;

            if (!GameBridge.IsChoosingMayor() || IsRemoteMayorCommittedForCurrentCount())
            {
                bool hadPending;
                lock (_popupScheduleLock)
                    hadPending = _pendingMayorPopupDue;
                if (hadPending)
                {
                    ModLogger.Info("[MayorSync] Cancelled scheduled sim-tick mayor popup (already chosen or committed).");
                    CancelPendingMayorPopup();
                }
                return;
            }

            if (IsActiveMayorWindowOpen())
            {
                lock (_popupScheduleLock)
                {
                    _pendingMayorPopupDue = false;
                    _waitingForModalFreeRetry = false;
                }
                return;
            }

            int curTick = game.IAIterationInt;
            bool recoveredNow = false;
            int recoveredCount = 0;
            int recoveredTarget = -1;
            bool shouldFire = false;
            bool wasModalRetry = false;
            int scheduledTick = -1;

            lock (_popupScheduleLock)
            {
                if (!_pendingMayorPopupDue && !TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive)
                {
                    int count = GameBridge.GetLevelCollectionCount("MayorStates");
                    if (count < 4 && _recoveredChoosingForCount != count)
                    {
                        _recoveredChoosingForCount = count;
                        _pendingMayorPopupDue = true;
                        _pendingMayorPopupTargetTick = curTick + 15;
                        _waitingForModalFreeRetry = false;
                        recoveredNow = true;
                        recoveredCount = count;
                        recoveredTarget = _pendingMayorPopupTargetTick;
                    }
                }

                if (_pendingMayorPopupDue
                    && !LockstepClock.PausedBySession
                    && !DXModalScreen.IsInModal
                    && curTick >= _pendingMayorPopupTargetTick)
                {
                    wasModalRetry = _waitingForModalFreeRetry;
                    scheduledTick = _pendingMayorPopupTargetTick;
                    _pendingMayorPopupDue = false;
                    _pendingMayorPopupTargetTick = -1;
                    _waitingForModalFreeRetry = false;
                    shouldFire = true;
                }
            }

            if (recoveredNow)
                ModLogger.Info($"[MayorSync] Recovered pending mayor popup after snapshot/level load (mayorCount={recoveredCount}, targetTick={recoveredTarget}).");

            if (!shouldFire)
                return;

            ModLogger.Info($"[MayorSync] Firing sim-tick ShowMayorSelection at tick {curTick} (target={scheduledTick}, modalRetry={wasModalRetry}).");
            GameBridge.InvokeShowMayorSelectionRaw();
        }

        internal static void SetActiveMayorWindow(DXObject modal)
        {
            _activeMayorModal = modal;
            _activeOfferedMayorIds.Clear();
            ExtractOfferedMayorIdsFromModal(modal, _activeOfferedMayorIds);
            ModLogger.Info($"[MayorSync] Tracked open mayor selection modal (inModal={DXModalScreen.IsInModal}, offered={string.Join(",", _activeOfferedMayorIds)}).");
        }

        internal static List<string> GetActiveOfferedMayorIds()
        {
            if (!IsActiveMayorWindowOpen() || _activeOfferedMayorIds.Count == 0)
                return null;
            return new List<string>(_activeOfferedMayorIds);
        }

        private sealed class RefEqualityComparer : IEqualityComparer<object>
        {
            public static readonly RefEqualityComparer Instance = new RefEqualityComparer();
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }

        private static bool IsEngineGraphRoot(object obj)
        {
            if (obj == null) return true;
            if (obj is DXGame || obj is DXScene || obj is DXSystem || obj is DXProject || obj is DXTableManager)
                return true;
            Type t = obj.GetType();
            if (GameBridge.LevelStateType != null && GameBridge.LevelStateType.IsAssignableFrom(t))
                return true;
            return false;
        }

        private static bool IsEngineGraphRootType(Type t)
        {
            if (t == null) return true;
            if (typeof(DXGame).IsAssignableFrom(t)
                || typeof(DXScene).IsAssignableFrom(t)
                || typeof(DXSystem).IsAssignableFrom(t)
                || typeof(DXProject).IsAssignableFrom(t)
                || typeof(DXTableManager).IsAssignableFrom(t))
                return true;
            if (GameBridge.LevelStateType != null && GameBridge.LevelStateType.IsAssignableFrom(t))
                return true;
            return false;
        }

        private static void ExtractOfferedMayorIdsFromModal(DXObject root, List<string> outIds)
        {
            if (root == null || GameBridge.TypeZXMayor == null) return;
            var mayorType = GameBridge.TypeZXMayor;
            var idProp = mayorType.GetProperty("ID", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (idProp == null) return;

            var visited = new HashSet<object>(RefEqualityComparer.Instance);
            var closureObjs = new HashSet<object>(RefEqualityComparer.Instance);
            var stack = new Stack<object>();
            stack.Push(root);
            int budget = 1024;
            const BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

            while (stack.Count > 0 && budget-- > 0 && outIds.Count < 2)
            {
                object cur = stack.Pop();
                if (cur == null || !visited.Add(cur)) continue;

                if (mayorType.IsInstanceOfType(cur))
                {
                    string mid = null;
                    try { mid = idProp.GetValue(cur) as string; } catch { }
                    if (!string.IsNullOrEmpty(mid) && !outIds.Contains(mid))
                        outIds.Add(mid);
                    continue;
                }

                if (cur is Delegate del)
                {
                    foreach (var d in del.GetInvocationList())
                    {
                        if (d.Target != null && !IsEngineGraphRoot(d.Target) && !visited.Contains(d.Target))
                        {
                            closureObjs.Add(d.Target);
                            stack.Push(d.Target);
                        }
                    }
                    continue;
                }

                if (IsEngineGraphRoot(cur)) continue;

                Type ct = cur.GetType();
                if (ct.IsPrimitive || ct == typeof(string) || ct.IsEnum) continue;
                bool isClosure = closureObjs.Contains(cur)
                    || ct.Name.IndexOf("DisplayClass", StringComparison.Ordinal) >= 0;

                // Walk base types explicitly so private backing fields like DXButton.Activated are visible!
                for (Type t = ct; t != null && t != typeof(object); t = t.BaseType)
                {
                    foreach (var fi in t.GetFields(bf))
                    {
                        Type ft = fi.FieldType;
                        if (ft.IsPrimitive || ft == typeof(string) || ft.IsEnum) continue;
                        if (IsEngineGraphRootType(ft)) continue;
                        string fn = fi.Name;
                        if (fn.IndexOf("Parent", StringComparison.OrdinalIgnoreCase) >= 0
                            || fn.IndexOf("Scene", StringComparison.OrdinalIgnoreCase) >= 0
                            || fn.IndexOf("Owner", StringComparison.OrdinalIgnoreCase) >= 0
                            || fn.IndexOf("Modal", StringComparison.OrdinalIgnoreCase) >= 0
                            || fn.IndexOf("Root", StringComparison.OrdinalIgnoreCase) >= 0)
                            continue;

                        bool isNestedClosureType = ft.IsNested && ft.IsClass && !typeof(DXObject).IsAssignableFrom(ft);
                        bool interesting = mayorType.IsAssignableFrom(ft)
                            || typeof(Delegate).IsAssignableFrom(ft)
                            || typeof(System.Collections.IList).IsAssignableFrom(ft)
                            || (!isClosure && typeof(DXObject).IsAssignableFrom(ft))
                            || (isClosure && isNestedClosureType)
                            || ft.Name.IndexOf("DisplayClass", StringComparison.Ordinal) >= 0;
                        if (!interesting) continue;
                        object fv = null;
                        try { fv = fi.GetValue(cur); } catch { }
                        if (fv == null || IsEngineGraphRoot(fv)) continue;
                        if (fv is System.Collections.IList list)
                        {
                            for (int i = 0; i < list.Count && i < 64; i++)
                            {
                                object item = null;
                                try { item = list[i]; } catch { }
                                if (item == null || IsEngineGraphRoot(item) || visited.Contains(item)) continue;
                                Type it = item.GetType();
                                if (isClosure && !typeof(DXObject).IsAssignableFrom(it) && (it.IsNested || it.Name.IndexOf("DisplayClass", StringComparison.Ordinal) >= 0))
                                    closureObjs.Add(item);
                                stack.Push(item);
                            }
                        }
                        else if (!visited.Contains(fv))
                        {
                            Type vt = fv.GetType();
                            if (isClosure && !typeof(DXObject).IsAssignableFrom(vt) && (vt.IsNested || vt.Name.IndexOf("DisplayClass", StringComparison.Ordinal) >= 0))
                                closureObjs.Add(fv);
                            stack.Push(fv);
                        }
                    }
                }
            }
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
            _activeOfferedMayorIds.Clear();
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
            _activeOfferedMayorIds.Clear();
            _lastDispatchedMayorLevel = 0;
            _lastDispatchedMayorTick = -1;
            _lastDispatchedMayorWallMs = -10000.0;
            _remoteMayorCommittedForCount = -1;
            _remoteMayorCommittedTick = -1;
            _pendingMayorPopupDue = false;
            _pendingMayorPopupTargetTick = -1;
            _waitingForModalFreeRetry = false;
            _recoveredChoosingForCount = -1;
            _lastLocalUiSelectedMayorId = null;
            _lastLocalUiSelectedTick = -1;
            _lastLocalUiSelectedWallMs = -10000.0;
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
            _activeOfferedMayorIds.Clear();
            NoteLocalUiSelectedMayor(id, curTick);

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
                MayorSyncPatch.CancelPendingMayorPopup();
                __state.Active = false;
                ModLogger.Info("[MayorSync] Suppressed stale ShowMayorSelection popup (already chosen or committed).");
                return false;
            }
            if (MayorSyncPatch.ShouldUseSimTickMayorScheduler() && GameBridge.CurrentLevelState != null)
            {
                if (MayorSyncPatch.IsActiveMayorWindowOpen())
                {
                    __state.Active = false;
                    return false;
                }
                if (DXModalScreen.IsInModal)
                {
                    MayorSyncPatch.ScheduleMayorPopupRetryWhenModalFree(DXGame.Current?.IAIterationInt ?? 0);
                    __state.Active = false;
                    return false;
                }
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

    /// <summary>
    /// Intercepts the 6000ms DXHelper_Task.ExecuteWithDelay call emitted by ZXSystemGameLevel
    /// when ChoosingMayor turns true and converts it into a synchronized simulation-tick trigger.
    /// (Hooks DXHelper_Task.ExecuteWithDelay directly rather than ZXLevelState.set_ChoosingMayor,
    /// because the 7-byte property setter is small enough to be JIT-inlined by x64 RyuJIT.)
    /// </summary>
    [HarmonyPatch]
    public static class MayorDelayExecuteWithDelayPatch
    {
        public static MethodBase TargetMethod() =>
            AccessTools.Method(typeof(DXHelper_Task), nameof(DXHelper_Task.ExecuteWithDelay), new[] { typeof(int), typeof(Action) });

        [HarmonyPrefix]
        public static bool Prefix(int __0, Action __1)
        {
            if (MayorSyncPatch.TryInterceptWallClockMayorDelay(__0, __1))
                return false;
            return true;
        }
    }

    /// <summary>
    /// Tracks ZXSystemGameLevel.OnStartUpdate boundaries so ExecuteWithDelay(6000) is tied
    /// directly to ChoosingMayor flipping false -> true inside the deterministic tick.
    /// </summary>
    [HarmonyPatch]
    public static class MayorOnStartUpdateSimTickPatch
    {
        public static MethodBase TargetMethod()
        {
            var t = GameBridge.TypeZXSystemGameLevel ?? AccessTools.TypeByName(ObfuscatedSymbols.Type_ZXSystemGameLevel);
            return t != null ? AccessTools.Method(t, "OnStartUpdate", Type.EmptyTypes) : null;
        }

        [HarmonyPrefix]
        public static void Prefix(out bool __state)
        {
            __state = false;
            if (!MayorSyncPatch.ShouldUseSimTickMayorScheduler())
                return;
            if (!(LockstepClock.InDeterministicContext || LockstepClock.IsLogicWorkerActive()))
                return;
            MayorSyncPatch.InLevelSysStartUpdate = true;
            __state = !GameBridge.IsChoosingMayor();
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            bool wasInStartUpdate = MayorSyncPatch.InLevelSysStartUpdate;
            MayorSyncPatch.InLevelSysStartUpdate = false;
            if (!wasInStartUpdate || !__state)
                return;
            if (GameBridge.IsChoosingMayor() && !MayorSyncPatch.HasPendingMayorPopup)
            {
                int curTick = DXGame.Current?.IAIterationInt ?? 0;
                MayorSyncPatch.ScheduleSimTickMayorPopup(curTick, MayorSyncPatch.MayorPopupSimDelayTicks);
                ModLogger.Info($"[MayorSync] Converted 6000ms wall-clock mayor popup timer to deterministic sim-tick trigger (curTick={curTick}, targetTick={curTick + MayorSyncPatch.MayorPopupSimDelayTicks}, via=OnStartUpdate).");
            }
        }
    }
}
