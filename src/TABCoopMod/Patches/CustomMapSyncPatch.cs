using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Sync;

namespace TABCoopMod.Patches
{
    /// <summary>
    /// Universal lockstep compatibility layer for native custom maps (Archon co-op mode):
    ///   1. Resolves ZXCustomCommand (CommandCenter slot 15) by ID for NetCommand replay.
    ///   2. Resets ZXDefaultParams (ApplyRules) cleanly when leaving a custom map.
    ///   3. Makes blocking script popups (ShowWindow / GrantTechnology / GiveResources / GiveEntitiesAsBonus)
    ///      non-blocking & non-pausing in synced co-op so script callbacks run on the exact same lockstep tick.
    ///   4. Synchronizes ZXAction_ChooseOption over NetCommandType.CustomScriptChoice (Host decides, both execute).
    /// </summary>
    internal static class CustomMapSyncManager
    {
        private sealed class PendingChoice
        {
            public int Seq;
            public List<object> Actions;
            public Action OnDone;
            public object OpenWindow;
        }

        private static readonly object _sync = new object();
        private static int _nextChoiceSeq;
        private static readonly Dictionary<int, PendingChoice> _pendingChoices = new Dictionary<int, PendingChoice>();
        private static int _cachedCustomCmdId;
        private static object _cachedCustomCmd;

        [ThreadStatic]
        private static int _suppressWindowPauseDepth;

        internal static bool IsSuppressingWindowPause => _suppressWindowPauseDepth > 0;

        // Cached reflection bindings (resolved lazily)
        private static bool _bindingsResolved;
        private static Type _typeZXWindow;
        private static MethodInfo _methodWindowShow;
        private static MethodInfo _methodWindowClose;
        private static Type _typeWindowAnim;

        private static Type _typeUiHelper;
        private static MethodInfo _methodUiShowWindow;
        private static MethodInfo _methodUiGrantTech;
        private static MethodInfo _methodUiChooseOption;

        private static Type _typeZXAction;
        private static MethodInfo _methodActionRun; // #=zfmgzkuw=(Action)
        private static MethodInfo _methodDefaultParamsResetAll;

        private static PropertyInfo _propLevelExtCustomCmd;
        private static Type _typeZXCustomCommand;
        private static ConstructorInfo _ctorZXCustomCommand;
        private static PropertyInfo _propCustomCmdInfoId;

        internal static void ResetForLevelBoundary(bool resetDefaultParams)
        {
            List<object> windowsToClose = null;
            lock (_sync)
            {
                _nextChoiceSeq = 0;
                foreach (var kv in _pendingChoices)
                {
                    if (kv.Value?.OpenWindow != null)
                        (windowsToClose ?? (windowsToClose = new List<object>())).Add(kv.Value.OpenWindow);
                }
                _pendingChoices.Clear();
                _cachedCustomCmdId = 0;
                _cachedCustomCmd = null;
            }

            if (windowsToClose != null)
                CloseWindowsOnMainThread(windowsToClose);

            if (resetDefaultParams)
                ResetDefaultParams();
        }

        internal static void ResetDefaultParams()
        {
            try
            {
                EnsureBindings();
                _methodDefaultParamsResetAll?.Invoke(null, null);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CustomMapSync] Failed to reset ZXDefaultParams: {ex.Message}");
            }
        }

        internal static object TryResolveCustomCommand(int commandId)
        {
            if (commandId == 0) return null;
            lock (_sync)
            {
                if (_cachedCustomCmd != null && _cachedCustomCmdId == commandId)
                    return _cachedCustomCmd;
            }

            try
            {
                EnsureBindings();
                var level = DXLevel.Current;
                object ext = level?.Extension;
                if (ext == null || _propLevelExtCustomCmd == null || _typeZXCustomCommand == null || _ctorZXCustomCommand == null)
                    return null;

                object info = _propLevelExtCustomCmd.GetValue(ext, null);
                if (info == null) return null;

                string idStr = _propCustomCmdInfoId?.GetValue(info, null) as string;
                if (string.IsNullOrEmpty(idStr)) return null;

                int computedId = DXHelper_HashCode.From(idStr);
                if (computedId != commandId) return null;

                object cmd = _ctorZXCustomCommand.Invoke(new[] { info });
                if (cmd != null)
                {
                    lock (_sync)
                    {
                        _cachedCustomCmdId = commandId;
                        _cachedCustomCmd = cmd;
                    }
                }
                return cmd;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CustomMapSync] TryResolveCustomCommand failed for id={commandId}: {ex.Message}");
                return null;
            }
        }

        internal static void ShowNonBlockingWindow(object windowMessage)
        {
            if (windowMessage == null) return;
            EnsureBindings();
            if (_methodUiShowWindow == null) return;

            PostToMainThread(() =>
            {
                RunWithSuppressedWindowPause(() =>
                {
                    _methodUiShowWindow.Invoke(null, new[] { windowMessage, null });
                });
            });
        }

        internal static void ShowNonBlockingGrantTechWindow(object windowMessage, object techList)
        {
            if (windowMessage == null || techList == null) return;
            EnsureBindings();
            if (_methodUiGrantTech == null) return;

            PostToMainThread(() =>
            {
                RunWithSuppressedWindowPause(() =>
                {
                    _methodUiGrantTech.Invoke(null, new[] { windowMessage, techList, null });
                });
            });
        }

        internal static void BeginSyncedChooseOption(object windowMessage, IEnumerable<object> executableActions, string[] optionTexts, Action onDone)
        {
            var list = executableActions != null ? executableActions.ToList() : new List<object>();
            if (list.Count == 0)
            {
                onDone?.Invoke();
                return;
            }

            int seq;
            var pending = new PendingChoice
            {
                Actions = list,
                OnDone = onDone
            };

            lock (_sync)
            {
                seq = ++_nextChoiceSeq;
                pending.Seq = seq;
                _pendingChoices[seq] = pending;
            }

            EnsureBindings();
            bool isHost = CoopSessionManager.Transport == null || CoopSessionManager.Transport.IsHost;

            PostToMainThread(() =>
            {
                if (_methodUiChooseOption == null) return;
                lock (_sync)
                {
                    if (!_pendingChoices.ContainsKey(seq))
                        return;
                }

                RunWithSuppressedWindowPause(() =>
                {
                    Action<int> onPick = idx =>
                    {
                        if (!isHost) return;
                        OnHostPickedOption(seq, idx);
                    };

                    string[] displayOptions = optionTexts;
                    if (!isHost && optionTexts != null)
                    {
                        displayOptions = new string[optionTexts.Length];
                        for (int i = 0; i < optionTexts.Length; i++)
                            displayOptions[i] = "[等待房主选择] " + (optionTexts[i] ?? string.Empty);
                    }

                    object win = _methodUiChooseOption.Invoke(null, new object[]
                    {
                        false,
                        windowMessage,
                        onPick,
                        null,
                        displayOptions
                    });

                    lock (_sync)
                    {
                        if (_pendingChoices.TryGetValue(seq, out var cur))
                        {
                            cur.OpenWindow = win;
                        }
                        else if (win != null && _methodWindowClose != null)
                        {
                            _methodWindowClose.Invoke(win, new object[] { null });
                        }
                    }
                });
            });
        }

        private static void OnHostPickedOption(int choiceSeq, int optionIndex)
        {
            if (!CoopSessionManager.IsInSyncedLevel)
                return;

            var netCmd = new NetCommand
            {
                Type = NetCommandType.CustomScriptChoice,
                PlayerId = CommandInterceptor.LocalPlayerId,
                CommandId = choiceSeq,
                MayorOptionIndex = (byte)Math.Max(0, Math.Min(255, optionIndex))
            };
            CommandInterceptor.OnLocalCommandCaptured?.Invoke(netCmd);
        }

        internal static void ExecuteSyncedScriptChoice(int choiceSeq, int optionIndex)
        {
            PendingChoice pending = null;
            lock (_sync)
            {
                if (_pendingChoices.TryGetValue(choiceSeq, out pending))
                    _pendingChoices.Remove(choiceSeq);
            }

            if (pending == null)
                return;

            if (pending.OpenWindow != null)
                CloseWindowsOnMainThread(new List<object> { pending.OpenWindow });

            if (pending.Actions == null || pending.Actions.Count == 0)
            {
                pending.OnDone?.Invoke();
                return;
            }

            int clamped = Math.Max(0, Math.Min(pending.Actions.Count - 1, optionIndex));
            object chosenAction = pending.Actions[clamped];
            EnsureBindings();

            if (chosenAction != null && _methodActionRun != null)
            {
                _methodActionRun.Invoke(chosenAction, new object[] { pending.OnDone });
            }
            else
            {
                pending.OnDone?.Invoke();
            }
        }

        private static void CloseWindowsOnMainThread(List<object> windows)
        {
            if (windows == null || windows.Count == 0) return;
            EnsureBindings();
            if (_methodWindowClose == null) return;

            PostToMainThread(() =>
            {
                RunWithSuppressedWindowPause(() =>
                {
                    for (int i = 0; i < windows.Count; i++)
                    {
                        try
                        {
                            if (windows[i] != null)
                                _methodWindowClose.Invoke(windows[i], new object[] { null });
                        }
                        catch { }
                    }
                });
            });
        }

        private static void PostToMainThread(Action action)
        {
            if (action == null) return;
            var game = DXGame.Current;
            if (game != null && LockstepClock.IsSimulationThreadActive)
            {
                game.InvokeOnStartFrame(action);
                return;
            }
            action();
        }

        private static void RunWithSuppressedWindowPause(Action action)
        {
            _suppressWindowPauseDepth++;
            try
            {
                action();
            }
            finally
            {
                _suppressWindowPauseDepth--;
            }
        }

        internal static MethodInfo ResolveWindowShowMethod()
        {
            EnsureBindings();
            return _methodWindowShow;
        }

        internal static MethodInfo ResolveWindowCloseMethod()
        {
            EnsureBindings();
            return _methodWindowClose;
        }

        private static void EnsureBindings()
        {
            if (_bindingsResolved) return;
            _bindingsResolved = true;

            var asm = typeof(ZX.ZXDefaultParams).Assembly;
            _typeZXWindow = asm.GetType("ZX.GUI.ZXWindow");
            _typeWindowAnim = asm.GetType("ZX.GUI.ZXWindowAnimationType");
            if (_typeZXWindow != null)
            {
                _methodWindowShow = AccessTools.Method(_typeZXWindow, "#=zyruJg$0=")
                    ?? (_typeWindowAnim != null
                        ? AccessTools.Method(_typeZXWindow, "Show", new[] { typeof(Action), _typeWindowAnim })
                        : null);
                if (_methodWindowShow == null && _typeWindowAnim != null)
                {
                    foreach (var m in _typeZXWindow.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        var ps = m.GetParameters();
                        if (m.ReturnType == typeof(void) && ps.Length == 2 && ps[0].ParameterType == typeof(Action) && ps[1].ParameterType == _typeWindowAnim)
                        {
                            _methodWindowShow = m;
                            break;
                        }
                    }
                }

                _methodWindowClose = AccessTools.Method(_typeZXWindow, "#=zePbLN$s=", new[] { typeof(Action) })
                    ?? AccessTools.Method(_typeZXWindow, "Close", new[] { typeof(Action) });
            }

            _typeUiHelper = asm.GetType("#=zzi2cl4h1HYA5cX8aaw==");
            var typeMsg = asm.GetType("ZX.Editor.ZXWindowMessage");
            if (_typeUiHelper != null && typeMsg != null)
            {
                _methodUiShowWindow = AccessTools.Method(_typeUiHelper, "#=zhWLC3K8=", new[] { typeMsg, typeof(Action) });
                _methodUiGrantTech = AccessTools.Method(_typeUiHelper, "#=zR5C0hjM_jdnS2ki7w4E_kriDNZtn");
                _methodUiChooseOption = AccessTools.Method(_typeUiHelper, "#=zClgjGPK5QiQu");
            }

            _typeZXAction = asm.GetType("ZX.Editor.ZXAction");
            if (_typeZXAction != null)
            {
                _methodActionRun = AccessTools.Method(_typeZXAction, "#=zfmgzkuw=", new[] { typeof(Action) })
                    ?? AccessTools.Method(_typeZXAction, "Execute", new[] { typeof(Action) });
            }

            _methodDefaultParamsResetAll = AccessTools.Method(typeof(ZX.ZXDefaultParams), "#=zoFpqCLTFbwiZDJRGAA==")
                ?? AccessTools.Method(typeof(ZX.ZXDefaultParams), "ResetAll");

            var typeLevelExt = asm.GetType("ZX.GameSystems.ZXLevelExtension");
            if (typeLevelExt != null)
                _propLevelExtCustomCmd = AccessTools.Property(typeLevelExt, "CustomCommandCenterCommand");

            _typeZXCustomCommand = asm.GetType("ZX.Commands.ZXCustomCommand");
            var typeCustomCmdInfo = asm.GetType("ZX.Commands.ZXCustomCommandInfo");
            if (_typeZXCustomCommand != null && typeCustomCmdInfo != null)
            {
                _ctorZXCustomCommand = _typeZXCustomCommand.GetConstructor(new[] { typeCustomCmdInfo });
                _propCustomCmdInfoId = AccessTools.Property(typeCustomCmdInfo, "ID");
            }
        }
    }

    /// <summary>
    /// Prevents script info/choice ZXWindow from mutating DXGame.Paused locally during synced co-op.
    /// </summary>
    [HarmonyPatch]
    internal static class Patch_ZXWindow_SuppressPause
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            var mShow = CustomMapSyncManager.ResolveWindowShowMethod();
            if (mShow != null) yield return mShow;
            var mClose = CustomMapSyncManager.ResolveWindowCloseMethod();
            if (mClose != null) yield return mClose;
        }

        static void Prefix(out bool __state, out bool __restored)
        {
            __state = false;
            __restored = false;
            if (CustomMapSyncManager.IsSuppressingWindowPause && DXGame.Current != null)
            {
                __state = DXGame.Current.Paused;
                __restored = true;
            }
        }

        static void Postfix(bool __state, bool __restored)
        {
            if (__restored && DXGame.Current != null && DXGame.Current.Paused != __state)
                DXGame.Current.Paused = __state;
        }
    }

    [HarmonyPatch]
    internal static class Patch_ZXAction_ShowWindow_Sync
    {
        private static PropertyInfo _propWindowMessage;

        static MethodBase TargetMethod()
        {
            var t = typeof(ZX.ZXDefaultParams).Assembly.GetType("ZX.Editor.ZXAction_ShowWindow");
            if (t == null) return null;
            _propWindowMessage = AccessTools.Property(t, "WindowMessage");
            return AccessTools.Method(t, "#=zfMM7feQ=", new[] { typeof(Action) })
                ?? AccessTools.Method(t, "ExecuteAction", new[] { typeof(Action) });
        }

        static bool Prefix(object __instance, Action __0)
        {
            if (!CoopSessionManager.IsInSyncedLevel)
                return true;

            object msg = _propWindowMessage?.GetValue(__instance, null);
            CustomMapSyncManager.ShowNonBlockingWindow(msg);
            __0?.Invoke();
            return false;
        }
    }

    [HarmonyPatch]
    internal static class Patch_ZXAction_GrantTechnology_Sync
    {
        private static PropertyInfo _propShowWindow;
        private static PropertyInfo _propWindowMessage;
        private static PropertyInfo _propTechnologies;
        private static MethodInfo _methodOnlyOneExecution;
        private static MethodInfo _methodCmdGetDefaultParams;
        private static MethodInfo _methodSetTechDone;
        private static MethodInfo _methodStateCurrent;
        private static MethodInfo _methodExecGlobal;
        private static MethodInfo _methodExecGlobalCurrent;

        static MethodBase TargetMethod()
        {
            var asm = typeof(ZX.ZXDefaultParams).Assembly;
            var t = asm.GetType("ZX.Editor.ZXAction_GrantTechnology");
            if (t == null) return null;
            _propShowWindow = AccessTools.Property(t, "ShowWindow");
            _propWindowMessage = AccessTools.Property(t, "WindowMessage");
            _propTechnologies = AccessTools.Property(t, "Technologies");
            _methodCmdGetDefaultParams = AccessTools.Method(typeof(ZX.Commands.ZXCommand), "#=zcODCID3ur9P9");
            if (_methodCmdGetDefaultParams != null)
                _methodOnlyOneExecution = AccessTools.Property(_methodCmdGetDefaultParams.ReturnType, "OnlyOneExecution")?.GetGetMethod();

            var tState = asm.GetType("ZX.ZXLevelState");
            if (tState != null)
            {
                _methodStateCurrent = AccessTools.Method(tState, "#=zuartwoo=", Type.EmptyTypes);
                _methodSetTechDone = AccessTools.Method(tState, "#=zNHCibbkaY4C1bNgYnQ==", new[] { typeof(ZX.Commands.ZXCommand), typeof(bool) });
            }

            var tExec = asm.GetType("#=z5Ns_eH8ENLF7HFU5mg==");
            if (tExec != null)
            {
                _methodExecGlobalCurrent = AccessTools.Method(tExec, "#=zuartwoo=", Type.EmptyTypes);
                _methodExecGlobal = AccessTools.Method(tExec, "#=zalinkamoakzVjdmD2zQ3iqw=");
            }

            return AccessTools.Method(t, "#=zfMM7feQ=", new[] { typeof(Action) })
                ?? AccessTools.Method(t, "ExecuteAction", new[] { typeof(Action) });
        }

        static bool Prefix(object __instance, Action __0)
        {
            if (!CoopSessionManager.IsInSyncedLevel)
                return true;

            var techs = (_propTechnologies?.GetValue(__instance, null) as IEnumerable<ZX.Commands.ZXCommand>)?.ToList();
            if (techs == null || techs.Count == 0)
            {
                __0?.Invoke();
                return false;
            }

            bool showWin = _propShowWindow != null && (bool)_propShowWindow.GetValue(__instance, null);
            if (showWin)
            {
                object msg = _propWindowMessage?.GetValue(__instance, null);
                CustomMapSyncManager.ShowNonBlockingGrantTechWindow(msg, techs);
            }

            object levelState = _methodStateCurrent?.Invoke(null, null);
            object execInst = _methodExecGlobalCurrent?.Invoke(null, null);
            for (int i = 0; i < techs.Count; i++)
            {
                var tech = techs[i];
                if (tech == null) continue;
                bool onlyOnce = false;
                if (_methodCmdGetDefaultParams != null && _methodOnlyOneExecution != null)
                {
                    object dp = _methodCmdGetDefaultParams.Invoke(tech, null);
                    if (dp != null) onlyOnce = (bool)_methodOnlyOneExecution.Invoke(dp, null);
                }
                if (onlyOnce && levelState != null && _methodSetTechDone != null)
                    _methodSetTechDone.Invoke(levelState, new object[] { tech, true });

                if (execInst != null && _methodExecGlobal != null)
                    _methodExecGlobal.Invoke(execInst, new object[] { null, tech });
            }

            __0?.Invoke();
            return false;
        }
    }

    [HarmonyPatch]
    internal static class Patch_ZXAction_GiveEntitiesAsBonus_Sync
    {
        private static PropertyInfo _propShowWindow;
        private static PropertyInfo _propWindowMessage;
        private static PropertyInfo _propEntityBonusPack;
        private static MethodInfo _methodApplyPack;

        static MethodBase TargetMethod()
        {
            var asm = typeof(ZX.ZXDefaultParams).Assembly;
            var t = asm.GetType("ZX.Editor.ZXAction_GiveEnitiesAsBonus");
            if (t == null) return null;
            _propShowWindow = AccessTools.Property(t, "ShowWindow");
            _propWindowMessage = AccessTools.Property(t, "WindowMessage");
            _propEntityBonusPack = AccessTools.Property(t, "EntityBonusPack");
            if (_propEntityBonusPack != null)
                _methodApplyPack = AccessTools.Method(_propEntityBonusPack.PropertyType, "#=zm6khxjKKe8jNioM4Lw==", Type.EmptyTypes);

            return AccessTools.Method(t, "#=zfMM7feQ=", new[] { typeof(Action) })
                ?? AccessTools.Method(t, "ExecuteAction", new[] { typeof(Action) });
        }

        static bool Prefix(object __instance, Action __0)
        {
            if (!CoopSessionManager.IsInSyncedLevel)
                return true;

            bool showWin = _propShowWindow != null && (bool)_propShowWindow.GetValue(__instance, null);
            if (!showWin)
                return true;

            object pack = _propEntityBonusPack?.GetValue(__instance, null);
            if (pack != null && _methodApplyPack != null)
                _methodApplyPack.Invoke(pack, null);

            object msg = _propWindowMessage?.GetValue(__instance, null);
            CustomMapSyncManager.ShowNonBlockingWindow(msg);
            __0?.Invoke();
            return false;
        }
    }

    [HarmonyPatch]
    internal static class Patch_ZXAction_GiveResources_Sync
    {
        private static PropertyInfo _propShowWindow;
        private static PropertyInfo _propWindowMessage;
        private static PropertyInfo _propResourcesPack;
        private static PropertyInfo _propAddExceeding;
        private static MethodInfo _methodApplyPack;

        static MethodBase TargetMethod()
        {
            var asm = typeof(ZX.ZXDefaultParams).Assembly;
            var t = asm.GetType("ZX.Editor.ZXAction_GiveResources");
            if (t == null) return null;
            _propShowWindow = AccessTools.Property(t, "ShowWindow");
            _propWindowMessage = AccessTools.Property(t, "WindowMessage");
            _propResourcesPack = AccessTools.Property(t, "ResourcesPack");
            _propAddExceeding = AccessTools.Property(t, "AddExcedingAsPickableResources");
            if (_propResourcesPack != null)
                _methodApplyPack = AccessTools.Method(_propResourcesPack.PropertyType, "#=zm6khxjKKe8jNioM4Lw==", new[] { typeof(bool) });

            return AccessTools.Method(t, "#=zfMM7feQ=", new[] { typeof(Action) })
                ?? AccessTools.Method(t, "ExecuteAction", new[] { typeof(Action) });
        }

        static bool Prefix(object __instance, Action __0)
        {
            if (!CoopSessionManager.IsInSyncedLevel)
                return true;

            bool showWin = _propShowWindow != null && (bool)_propShowWindow.GetValue(__instance, null);
            if (!showWin)
                return true;

            object pack = _propResourcesPack?.GetValue(__instance, null);
            bool addExceeding = _propAddExceeding != null && (bool)_propAddExceeding.GetValue(__instance, null);
            if (pack != null && _methodApplyPack != null)
                _methodApplyPack.Invoke(pack, new object[] { addExceeding });

            object msg = _propWindowMessage?.GetValue(__instance, null);
            CustomMapSyncManager.ShowNonBlockingWindow(msg);
            __0?.Invoke();
            return false;
        }
    }

    [HarmonyPatch]
    internal static class Patch_ZXAction_ChooseOption_Sync
    {
        private static PropertyInfo _propWindowMessage;
        private static PropertyInfo _propExecutableActions;
        private static MethodInfo _methodGetExtraData;
        private static PropertyInfo _propOptionText;
        private static MethodInfo _methodFallbackDesc;

        static MethodBase TargetMethod()
        {
            var asm = typeof(ZX.ZXDefaultParams).Assembly;
            var t = asm.GetType("ZX.Editor.ZXAction_ChooseOption");
            if (t == null) return null;
            _propWindowMessage = AccessTools.Property(t, "WindowMessage");
            var tAction = asm.GetType("ZX.Editor.ZXAction");
            if (tAction != null)
            {
                _propExecutableActions = AccessTools.Property(tAction, "ExecutableActions");
                _methodFallbackDesc = AccessTools.Method(tAction, "#=zpMICrbDDifrq");
                var tData = t.GetNestedType("ActionData", BindingFlags.NonPublic | BindingFlags.Public);
                if (tData != null)
                {
                    var openGetExtra = AccessTools.Method(tAction, "#=zu8wr$Mg=", Type.EmptyTypes);
                    if (openGetExtra != null && openGetExtra.IsGenericMethodDefinition)
                        _methodGetExtraData = openGetExtra.MakeGenericMethod(tData);
                    _propOptionText = AccessTools.Property(tData, "Option");
                }
            }

            return AccessTools.Method(t, "#=zfMM7feQ=", new[] { typeof(Action) })
                ?? AccessTools.Method(t, "ExecuteAction", new[] { typeof(Action) });
        }

        static bool Prefix(object __instance, Action __0)
        {
            if (!CoopSessionManager.IsInSyncedLevel)
                return true;

            var actions = (_propExecutableActions?.GetValue(__instance, null) as System.Collections.IEnumerable)
                ?.Cast<object>()
                .ToList() ?? new List<object>();

            var optionTexts = new string[actions.Count];
            for (int i = 0; i < actions.Count; i++)
            {
                string opt = null;
                if (_methodGetExtraData != null && _propOptionText != null)
                {
                    object data = _methodGetExtraData.Invoke(actions[i], null);
                    opt = data != null ? _propOptionText.GetValue(data, null) as string : null;
                }
                if (string.IsNullOrWhiteSpace(opt) && _methodFallbackDesc != null)
                    opt = _methodFallbackDesc.Invoke(actions[i], null) as string;
                optionTexts[i] = opt ?? string.Empty;
            }

            object msg = _propWindowMessage?.GetValue(__instance, null);
            CustomMapSyncManager.BeginSyncedChooseOption(msg, actions, optionTexts, __0);
            return false;
        }
    }
}
