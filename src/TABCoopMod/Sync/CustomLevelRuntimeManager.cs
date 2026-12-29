using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Text.RegularExpressions;
using DXVision;
using DXVision.GUI;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Localization;
using TABCoopMod.Patches;

namespace TABCoopMod.Sync
{
    /// <summary>
    /// L1 Universal Custom-Level Lockstep Runtime &amp; TABCoop Map Author SDK v1 engine.
    /// Synchronizes all 5 ZXMessageBox script modals, PerPlayer vs SharedVote multi-faction
    /// choices, ScriptOnGameStart/Won/Lost lifecycles, Author SDK UserVariables probes,
    /// PerPlayerVar virtualization, and Log("TABCOOP:...") syscalls.
    /// </summary>
    public static class CustomLevelRuntimeManager
    {
        private const string ScriptVarChoiceEpoch = "__TABCoop_ChoiceEpoch";
        private const string ScriptVarStartDone = "__TABCoop_StartScriptDone";
        private const string ScriptVarPerPlayerVars = "__TABCoop_PerPlayerVars";
        private const string PerPlayerVarPrefix = "__TABCoop_PV_";

        private sealed class PendingChoiceEpoch
        {
            public int EpochId;
            public bool IsPerPlayer;
            public bool HostOnly;
            public bool WasPausedBefore;
            public object ActiveModalWindow;
            public object PendingModalPack;
            public Action<int> OnSharedAccept;
            public Action OnSharedCancel;
            public Action OnSharedOk;
            public Action OnPerPlayerComplete;
            public readonly Dictionary<byte, List<object>> PerPlayerBranches = new Dictionary<byte, List<object>>();
            public readonly Dictionary<byte, (byte OptionIndex, bool IsCancel)> PerPlayerSubmissions = new Dictionary<byte, (byte, bool)>();
            public readonly List<byte> RequiredSlots = new List<byte>();
            public bool LocalSubmitted;
            public string TitlePreview = string.Empty;
            public string[] OptionsPreview = Array.Empty<string>();
        }

        private const int MaxBufferedEarlyEpochs = 16;
        private const int MaxBufferedChoicesPerEpoch = 6;
        private static readonly object _sync = new object();
        private static readonly Dictionary<int, PendingChoiceEpoch> _pendingEpochs = new Dictionary<int, PendingChoiceEpoch>();
        private static readonly Dictionary<object, int> _windowToEpoch = new Dictionary<object, int>();
        private static readonly Dictionary<int, List<NetCommand>> _earlyArrivedChoices = new Dictionary<int, List<NetCommand>>();
        private static readonly HashSet<int> _resolvedEpochIds = new HashSet<int>();
        private static int _activeCurrentEpochId;
        private static int _choiceEpochCounter;
        private static bool _pausedByPopupChain;
        private static bool _wasPausedBeforePopupChain;

        // NextChoiceMode override pushed by Log("TABCOOP:NextChoiceMode(...)")
        [ThreadStatic]
        private static CustomChoiceMode? _nextChoiceModeOverride;

        [ThreadStatic]
        private static int _scriptExecutionDepth;

        [ThreadStatic]
        private static int _explicitPerPlayerContextDepth;

        [ThreadStatic]
        private static bool _suppressInnerModalForResolvedPerPlayer;

        [ThreadStatic]
        private static bool _isClosingWindowFromReplay;

        [ThreadStatic]
        private static bool _isApplyingSharedMultiFactionReward;

        [ThreadStatic]
        private static byte _sharedMultiFactionPickerSlot;

        [ThreadStatic]
        private static int _targetFactionDepth;

        [ThreadStatic]
        private static bool _suppressCodeVarGiveMirror;

        // End-script tracking (ScriptOnGameWon / ScriptOnGameLost)
        public static bool HasCompletedEndScript { get; private set; }
        private static bool _runningEndScript;
        private static object _scheduledStartForLevelState;
        private static volatile bool _startupScriptScheduledPending;
        private static volatile bool _startupScriptRunning;

        // Cached PerPlayerVar set (also persisted into ScriptVariables)
        private static readonly HashSet<string> _perPlayerVarNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Stack<(byte PlayerId, Dictionary<string, (bool HadKey, object Val)> Saved)> _perPlayerVarStack =
            new Stack<(byte, Dictionary<string, (bool, object)>)>();

        private static readonly Regex _rxVarToken = new Regex(@"\{@?([A-Za-z0-9_]+)\}", RegexOptions.Compiled);

        public static int ScriptExecutionDepth => _scriptExecutionDepth;
        public static bool IsInExplicitPerPlayerContext => _explicitPerPlayerContextDepth > 0;
        public static bool IsClosingWindowFromReplay => _isClosingWindowFromReplay;

        public static void EnterExplicitPerPlayerContext() => _explicitPerPlayerContextDepth++;
        public static void ExitExplicitPerPlayerContext()
        {
            if (_explicitPerPlayerContextDepth > 0)
                _explicitPerPlayerContextDepth--;
        }
        public static bool IsSuppressingInnerPerPlayerModal => _suppressInnerModalForResolvedPerPlayer;
        public static bool IsApplyingSharedMultiFactionReward => _isApplyingSharedMultiFactionReward;
        public static byte SharedMultiFactionPickerSlot => _sharedMultiFactionPickerSlot;
        public static bool IsExecutingTargetFaction => _targetFactionDepth > 0;
        public static bool IsRunningSyncedCustomScript => _scriptExecutionDepth > 0;

        public static bool HasActiveBlockingPopup
        {
            get
            {
                lock (_sync)
                {
                    return _pendingEpochs.Count > 0;
                }
            }
        }

        /// <summary>
        /// Returns true only when <paramref name="pack"/> is the exact ZXResourcesPack or
        /// ZXEntityBonusPack bound to an active synced modal epoch waiting for OK confirmation.
        /// Silent (ShowWindow=false) reward packs from concurrent events return false so they are
        /// never swallowed while an unrelated modal is open.
        /// </summary>
        public static bool IsPendingModalPack(object pack)
        {
            if (pack == null)
                return false;
            lock (_sync)
            {
                foreach (var kv in _pendingEpochs)
                {
                    if (ReferenceEquals(kv.Value?.PendingModalPack, pack))
                        return true;
                }
            }
            return false;
        }

        public static void Reset()
        {
            List<object> windowsToClose = new List<object>();
            lock (_sync)
            {
                foreach (var kv in _pendingEpochs)
                {
                    if (kv.Value?.ActiveModalWindow != null)
                        windowsToClose.Add(kv.Value.ActiveModalWindow);
                }
                _pendingEpochs.Clear();
                _windowToEpoch.Clear();
                _earlyArrivedChoices.Clear();
                _resolvedEpochIds.Clear();
                _activeCurrentEpochId = 0;
                _choiceEpochCounter = 0;
                _pausedByPopupChain = false;
                _wasPausedBeforePopupChain = false;
            }
            _nextChoiceModeOverride = null;
            _scriptExecutionDepth = 0;
            _suppressInnerModalForResolvedPerPlayer = false;
            _isClosingWindowFromReplay = false;
            _isApplyingSharedMultiFactionReward = false;
            _sharedMultiFactionPickerSlot = 0;
            _targetFactionDepth = 0;
            _suppressCodeVarGiveMirror = false;
            HasCompletedEndScript = false;
            _runningEndScript = false;
            _scheduledStartForLevelState = null;
            _startupScriptScheduledPending = false;
            _startupScriptRunning = false;
            _perPlayerVarNames.Clear();
            _perPlayerVarStack.Clear();

            for (int i = 0; i < windowsToClose.Count; i++)
                CloseWindowSafely(windowsToClose[i]);
        }

        /// <summary>
        /// Clears transient popup/script delegates before a mid-game snapshot reload so stale
        /// modal callbacks from the pre-reload level cannot fire after ZXLevelState is replaced.
        /// Preserves registered PerPlayerVar names (re-synced from the loaded save's ScriptVariables).
        /// </summary>
        public static void ResetTransientRuntimeStateForReload()
        {
            List<object> windowsToClose = new List<object>();
            lock (_sync)
            {
                foreach (var kv in _pendingEpochs)
                {
                    if (kv.Value?.ActiveModalWindow != null)
                        windowsToClose.Add(kv.Value.ActiveModalWindow);
                }
                _pendingEpochs.Clear();
                _windowToEpoch.Clear();
                _earlyArrivedChoices.Clear();
                _resolvedEpochIds.Clear();
                _activeCurrentEpochId = 0;
                _pausedByPopupChain = false;
                _wasPausedBeforePopupChain = false;
            }
            _nextChoiceModeOverride = null;
            _scriptExecutionDepth = 0;
            _suppressInnerModalForResolvedPerPlayer = false;
            _isClosingWindowFromReplay = false;
            _isApplyingSharedMultiFactionReward = false;
            _sharedMultiFactionPickerSlot = 0;
            _targetFactionDepth = 0;
            _suppressCodeVarGiveMirror = false;
            HasCompletedEndScript = false;
            _runningEndScript = false;
            _scheduledStartForLevelState = null;
            _startupScriptScheduledPending = false;
            _startupScriptRunning = false;
            _perPlayerVarStack.Clear();

            for (int i = 0; i < windowsToClose.Count; i++)
                CloseWindowSafely(windowsToClose[i]);
        }

        /// <summary>
        /// Clears pending lockstep choice epochs right as a level ends so ScriptOnGameWon/Lost
        /// dialogs run cleanly without stale popup pause locks.
        /// </summary>
        public static void ClearPendingPopupsForLevelEnd()
        {
            List<object> windowsToClose = new List<object>();
            lock (_sync)
            {
                foreach (var kv in _pendingEpochs)
                {
                    if (kv.Value?.ActiveModalWindow != null)
                        windowsToClose.Add(kv.Value.ActiveModalWindow);
                }
                _pendingEpochs.Clear();
                _windowToEpoch.Clear();
                _earlyArrivedChoices.Clear();
                _resolvedEpochIds.Clear();
                _activeCurrentEpochId = 0;
                _pausedByPopupChain = false;
                _wasPausedBeforePopupChain = false;
            }
            _startupScriptScheduledPending = false;
            _startupScriptRunning = false;

            for (int i = 0; i < windowsToClose.Count; i++)
                CloseWindowSafely(windowsToClose[i]);
        }

        private static bool CapturePauseStateForPopupChain()
        {
            lock (_sync)
            {
                if (!_pausedByPopupChain)
                {
                    _wasPausedBeforePopupChain = LockstepClock.PausedBySession;
                    _pausedByPopupChain = true;
                }
                return _wasPausedBeforePopupChain;
            }
        }

        public static void EnterScriptScope()
        {
            _scriptExecutionDepth++;
        }

        public static void ExitScriptScope()
        {
            _scriptExecutionDepth = Math.Max(0, _scriptExecutionDepth - 1);
            if (_scriptExecutionDepth == 0)
                _nextChoiceModeOverride = null;
        }

        public static void SetNextChoiceModeOverride(CustomChoiceMode mode)
        {
            _nextChoiceModeOverride = mode;
        }

        public static CustomChoiceMode? ConsumeNextChoiceModeOverride()
        {
            CustomChoiceMode? val = _nextChoiceModeOverride;
            _nextChoiceModeOverride = null;
            return val;
        }

        // ====================================================================
        // 1. Author SDK v1: Probe Variables, PerPlayerVar, TABCOOP: Syscalls
        // ====================================================================

        public static void RefreshAuthorSdkProbeVariables(byte? invokerPidOverride = null)
        {
            var vars = GameBridge.GetCurrentLevelScriptVariables();
            object ext = GameBridge.GetCurrentLevelExtension();
            if (vars == null || ext == null) return;

            IList userVars = GameBridge.GetExtensionUserVariables(ext);
            if (userVars == null || userVars.Count == 0) return;

            bool isSession = CoopSessionManager.IsSessionActive;
            int playerCount = isSession ? Math.Max(1, CoopSessionManager.GetEffectivePeers().Count) : 1;
            bool isMulti = isSession && CoopSessionManager.IsMultiFactionActive;
            byte invoker = invokerPidOverride ?? (isSession ? CommandInterceptor.LocalPlayerId : (byte)1);
            if (invoker < 1 || invoker > 3) invoker = 1;

            for (int i = 0; i < userVars.Count; i++)
            {
                GameBridge.ReadUserVariable(userVars[i], out string uvName, out _, out _);
                if (string.IsNullOrEmpty(uvName)) continue;

                if (string.Equals(uvName, "TABCoopActive", StringComparison.OrdinalIgnoreCase))
                    vars[uvName] = isSession;
                else if (string.Equals(uvName, "TABCoopPlayerCount", StringComparison.OrdinalIgnoreCase))
                    vars[uvName] = playerCount;
                else if (string.Equals(uvName, "TABCoopMultiFaction", StringComparison.OrdinalIgnoreCase))
                    vars[uvName] = isMulti;
                else if (string.Equals(uvName, "TABCoopInvokerPid", StringComparison.OrdinalIgnoreCase))
                    vars[uvName] = (int)invoker;
            }
        }

        public static void SetInvokerPidInScriptVariables(byte invokerSlot)
        {
            if (invokerSlot < 1 || invokerSlot > 3) invokerSlot = 1;
            var vars = GameBridge.GetCurrentLevelScriptVariables();
            object ext = GameBridge.GetCurrentLevelExtension();
            if (vars == null || ext == null) return;
            IList userVars = GameBridge.GetExtensionUserVariables(ext);
            if (userVars == null) return;

            for (int i = 0; i < userVars.Count; i++)
            {
                GameBridge.ReadUserVariable(userVars[i], out string uvName, out _, out _);
                if (string.Equals(uvName, "TABCoopInvokerPid", StringComparison.OrdinalIgnoreCase))
                {
                    vars[uvName] = (int)invokerSlot;
                    break;
                }
            }
        }

        public static void RegisterPerPlayerVar(string varName)
        {
            if (string.IsNullOrWhiteSpace(varName)) return;
            varName = varName.Trim();
            _perPlayerVarNames.Add(varName);

            var vars = GameBridge.GetCurrentLevelScriptVariables();
            if (vars != null)
            {
                vars[ScriptVarPerPlayerVars] = string.Join(",", _perPlayerVarNames);
                object initVal = GameBridge.GetOrInitScriptVariableValue(varName) ?? 0;
                for (byte pid = 1; pid <= 3; pid++)
                {
                    string pvKey = PerPlayerVarPrefix + pid + "_" + varName;
                    if (!vars.ContainsKey(pvKey))
                        vars[pvKey] = initVal;
                }
            }
            ModLogger.Info($"[AuthorSDK] Registered PerPlayerVar '{varName}'.");
        }

        public static void SyncPerPlayerVarsFromScriptVariables()
        {
            _perPlayerVarNames.Clear();
            var vars = GameBridge.GetCurrentLevelScriptVariables();
            if (vars == null) return;
            if (vars.TryGetValue(ScriptVarPerPlayerVars, out object raw) && raw is string s && !string.IsNullOrWhiteSpace(s))
            {
                string[] parts = s.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++)
                {
                    string v = parts[i].Trim();
                    if (!string.IsNullOrEmpty(v))
                        _perPlayerVarNames.Add(v);
                }
            }
        }

        public static HashSet<string> GetRegisteredPerPlayerVarSnapshot()
        {
            return new HashSet<string>(_perPlayerVarNames, StringComparer.OrdinalIgnoreCase);
        }

        public static void PushPerPlayerVarsForContext(byte playerId)
        {
            if (_perPlayerVarNames.Count == 0 || playerId < 1 || playerId > 3)
            {
                _perPlayerVarStack.Push((playerId, null));
                return;
            }
            var vars = GameBridge.GetCurrentLevelScriptVariables();
            if (vars == null)
            {
                _perPlayerVarStack.Push((playerId, null));
                return;
            }

            var saved = new Dictionary<string, (bool, object)>(StringComparer.OrdinalIgnoreCase);
            foreach (string varName in _perPlayerVarNames)
            {
                bool had = vars.TryGetValue(varName, out object prevVal);
                saved[varName] = (had, prevVal);
                string pvKey = PerPlayerVarPrefix + playerId + "_" + varName;
                if (vars.TryGetValue(pvKey, out object pvVal))
                    vars[varName] = pvVal;
            }
            _perPlayerVarStack.Push((playerId, saved));
        }

        public static void PopPerPlayerVarsForContext()
        {
            if (_perPlayerVarStack.Count == 0) return;
            var (pid, saved) = _perPlayerVarStack.Pop();
            if (saved == null || pid < 1 || pid > 3) return;
            var vars = GameBridge.GetCurrentLevelScriptVariables();
            if (vars == null) return;

            foreach (var kv in saved)
            {
                string varName = kv.Key;
                string pvKey = PerPlayerVarPrefix + pid + "_" + varName;
                if (vars.TryGetValue(varName, out object updated))
                    vars[pvKey] = updated;
                if (kv.Value.HadKey)
                    vars[varName] = kv.Value.Val;
                else
                    vars.Remove(varName);
            }
        }

        /// <summary>
        /// Executes Log("TABCOOP:...") Author SDK v1 syscalls deterministically.
        /// Returns true if the message was a TABCOOP: command and handled.
        /// </summary>
        public static bool TryExecuteAuthorSdkLogSyscall(string rawMessage)
        {
            if (string.IsNullOrWhiteSpace(rawMessage)) return false;
            string trimmed = rawMessage.Trim();
            if (!trimmed.StartsWith("TABCOOP:", StringComparison.OrdinalIgnoreCase))
                return false;

            string body = trimmed.Substring("TABCOOP:".Length).Trim();
            // Resolve {@Var} tokens via ZXCompiler if any remain
            if (body.IndexOf("{@", StringComparison.Ordinal) >= 0)
            {
                body = _rxVarToken.Replace(body, m =>
                {
                    object val = GameBridge.GetOrInitScriptVariableValue(m.Groups[1].Value);
                    return val != null ? Convert.ToString(val, CultureInfo.InvariantCulture) : "0";
                });
            }

            int parenOpen = body.IndexOf('(');
            int parenClose = body.LastIndexOf(')');
            string cmdName = (parenOpen > 0 && parenClose > parenOpen)
                ? body.Substring(0, parenOpen).Trim()
                : body;
            string argStr = (parenOpen > 0 && parenClose > parenOpen)
                ? body.Substring(parenOpen + 1, parenClose - parenOpen - 1).Trim()
                : string.Empty;

            if (string.Equals(cmdName, "NextChoiceMode", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(argStr, "PerPlayer", StringComparison.OrdinalIgnoreCase))
                    SetNextChoiceModeOverride(CustomChoiceMode.PerPlayer);
                else if (string.Equals(argStr, "SharedVote", StringComparison.OrdinalIgnoreCase))
                    SetNextChoiceModeOverride(CustomChoiceMode.SharedVote);
                return true;
            }

            if (string.Equals(cmdName, "PerPlayerVar", StringComparison.OrdinalIgnoreCase))
            {
                RegisterPerPlayerVar(argStr);
                return true;
            }

            if (string.Equals(cmdName, "Banner", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(argStr))
                    GameBridge.ShowTopBanner(argStr, Color.Gold, 3000);
                return true;
            }

            if (string.Equals(cmdName, "GrantCoopTech", StringComparison.OrdinalIgnoreCase))
            {
                ApplyAuthorGrantCoopTech(argStr);
                return true;
            }

            string[] args = SplitArgs(argStr);
            if (string.Equals(cmdName, "GiveGold", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cmdName, "GiveWood", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cmdName, "GiveStone", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cmdName, "GiveIron", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cmdName, "GiveOil", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Length >= 2 && int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int amount))
                {
                    foreach (byte pid in ResolveTargetSlots(args[0]))
                    {
                        ExecuteForTargetFaction(pid, () =>
                        {
                            if (string.Equals(cmdName, "GiveGold", StringComparison.OrdinalIgnoreCase))
                                GameBridge.GiveResourcesViaCodeVars(amount, 0, 0, 0, 0);
                            else if (string.Equals(cmdName, "GiveWood", StringComparison.OrdinalIgnoreCase))
                                GameBridge.GiveResourcesViaCodeVars(0, amount, 0, 0, 0);
                            else if (string.Equals(cmdName, "GiveStone", StringComparison.OrdinalIgnoreCase))
                                GameBridge.GiveResourcesViaCodeVars(0, 0, amount, 0, 0);
                            else if (string.Equals(cmdName, "GiveIron", StringComparison.OrdinalIgnoreCase))
                                GameBridge.GiveResourcesViaCodeVars(0, 0, 0, amount, 0);
                            else if (string.Equals(cmdName, "GiveOil", StringComparison.OrdinalIgnoreCase))
                                GameBridge.GiveResourcesViaCodeVars(0, 0, 0, 0, amount);
                        });
                    }
                    if (CoopSessionManager.IsMultiFactionActive && FactionContextManager.IsInitialized)
                        FactionContextManager.RecalculateAllFactions();
                }
                return true;
            }

            if (string.Equals(cmdName, "GiveBonus", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Length >= 3 && int.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) && count > 0)
                {
                    string symbol = args[1];
                    foreach (byte pid in ResolveTargetSlots(args[0]))
                    {
                        ExecuteForTargetFaction(pid, () => GameBridge.GiveEntitiesViaCodeVars(symbol, count));
                    }
                }
                return true;
            }

            ModLogger.Warn($"[AuthorSDK] Unknown TABCOOP syscall '{cmdName}' in '{rawMessage}'.");
            return true;
        }

        private static void ApplyAuthorGrantCoopTech(string arg)
        {
            if (string.IsNullOrWhiteSpace(arg)) return;
            CoopTechManager.EnsureCommandsRegistered();

            void GrantKind(CoopTechKind kind)
            {
                if (CoopSessionManager.IsMultiFactionActive)
                {
                    for (byte pid = 1; pid <= 3; pid++)
                        CoopTechManager.MarkTechUnlocked(pid, kind);
                }
                else
                {
                    CoopTechManager.MarkTechUnlocked(1, kind);
                }
            }

            string a = arg.Trim();
            if (string.Equals(a, "ALL", StringComparison.OrdinalIgnoreCase))
            {
                GrantKind(CoopTechKind.GridMobility);
                GrantKind(CoopTechKind.ShockSuppression);
                GrantKind(CoopTechKind.MechOilEfficiency);
                GrantKind(CoopTechKind.AcidResistantCoating);
            }
            else if (string.Equals(a, "GridMobility", StringComparison.OrdinalIgnoreCase))
                GrantKind(CoopTechKind.GridMobility);
            else if (string.Equals(a, "ShockOverload", StringComparison.OrdinalIgnoreCase)
                || string.Equals(a, "ShockSuppression", StringComparison.OrdinalIgnoreCase))
                GrantKind(CoopTechKind.ShockSuppression);
            else if (string.Equals(a, "OilConservation", StringComparison.OrdinalIgnoreCase)
                || string.Equals(a, "MechOilEfficiency", StringComparison.OrdinalIgnoreCase))
                GrantKind(CoopTechKind.MechOilEfficiency);
            else if (string.Equals(a, "AcidPlating", StringComparison.OrdinalIgnoreCase)
                || string.Equals(a, "AcidResistantCoating", StringComparison.OrdinalIgnoreCase))
                GrantKind(CoopTechKind.AcidResistantCoating);
            else if (string.Equals(a, "VeteranAura", StringComparison.OrdinalIgnoreCase))
                CoopTechManager.MarkAcademyCompletedPermanently(notifyBanner: true);
        }

        private static List<byte> ResolveTargetSlots(string targetSpec)
        {
            var slots = new List<byte>(3);
            if (!CoopSessionManager.IsMultiFactionActive)
            {
                slots.Add(1);
                return slots;
            }

            string s = (targetSpec ?? string.Empty).Trim().ToUpperInvariant();
            if (s == "ALL")
            {
                return MultiWaveSwarmContext.CollectAlivePlayerSlots(out _);
            }
            if (s == "INVOKER")
            {
                byte pid = CommandExecutor.ActiveCommandPlayerId;
                if (pid < 1 || pid > 3) pid = CommandInterceptor.LocalPlayerId;
                if (pid < 1 || pid > 3) pid = 1;
                slots.Add(pid);
                return slots;
            }
            if (s == "P1" || s == "1") slots.Add(1);
            else if (s == "P2" || s == "2") slots.Add(2);
            else if (s == "P3" || s == "3") slots.Add(3);
            else slots.Add(1);
            return slots;
        }

        private static string[] SplitArgs(string argStr)
        {
            if (string.IsNullOrWhiteSpace(argStr)) return Array.Empty<string>();
            string[] parts = argStr.Split(',');
            for (int i = 0; i < parts.Length; i++)
                parts[i] = parts[i].Trim();
            return parts;
        }

        // ====================================================================
        // 2. ScriptOnGameStart & ScriptOnGameWon/Lost Lifecycle
        // ====================================================================

        public static void RequestStartupScriptOnStartFrame()
        {
            RequestStartupScriptOrDeferLevelEvents();
        }

        internal static bool ShouldDeferProcessLevelEventsCore(
            bool startupScheduledPending,
            ref bool startupRunning,
            bool hasActiveBlockingPopup,
            int scriptExecutionDepth,
            bool hasCurrentZxScript)
        {
            if (startupScheduledPending)
                return true;

            if (startupRunning)
            {
                if (hasActiveBlockingPopup || scriptExecutionDepth > 0 || hasCurrentZxScript)
                    return true;
                // Self-heal if a custom startup script terminated or threw without invoking onFinish.
                startupRunning = false;
            }

            return hasActiveBlockingPopup;
        }

        /// <summary>
        /// Ensures ScriptOnGameStart executes and finishes (including all opening choice/reward modals)
        /// BEFORE ProcessLevelEvents() can trigger Hour-0 ZXLevelEvents — matching vanilla singleplayer
        /// semantics where ScriptOnGameStart always runs prior to the first ProcessLevelEvents() tick.
        /// Returns true when ProcessLevelEvents() must be deferred for this tick.
        /// </summary>
        public static bool RequestStartupScriptOrDeferLevelEvents()
        {
            if (!CoopSessionManager.IsSessionActive || !CoopSessionManager.IsInSyncedLevel)
                return false;
            if (LockstepClock.LoadingLevel || GameBridge.IsGameLoading() || GameBridge.IsLevelEnded())
                return false;

            object ls = GameBridge.CurrentLevelState;
            if (ls != null && !ReferenceEquals(_scheduledStartForLevelState, ls))
            {
                var vars = GameBridge.GetCurrentLevelScriptVariables();
                if (vars != null && vars.TryGetValue(ScriptVarStartDone, out object doneObj) && doneObj is bool done && done)
                {
                    _scheduledStartForLevelState = ls;
                }
                else
                {
                    object ext = GameBridge.GetCurrentLevelExtension();
                    object startScript = ext != null ? GameBridge.GetExtensionScript(ext, "Start") : null;
                    if (startScript == null || GameBridge.IsScriptEmpty(startScript))
                    {
                        _scheduledStartForLevelState = ls;
                        if (vars != null)
                            vars[ScriptVarStartDone] = true;
                        RefreshAuthorSdkProbeVariables();
                        SyncPerPlayerVarsFromScriptVariables();
                    }
                    else
                    {
                        _scheduledStartForLevelState = ls;
                        _startupScriptScheduledPending = true;
                        if (DXGame.Current != null)
                        {
                            // Always defer via PostMethods_OnStartFrame so main-thread catchup ticks and
                            // DedicatedSimWorker ticks execute ScriptOnGameStart at the exact same tick boundary,
                            // while returning true here holds Hour-0 ZXLevelEvents until ScriptOnGameStart completes.
                            DXGame.Current.InvokeOnStartFrame(TryRunStartupScriptOnce);
                            return true;
                        }
                        TryRunStartupScriptOnce();
                    }
                }
            }

            bool running = _startupScriptRunning;
            bool defer = ShouldDeferProcessLevelEventsCore(
                _startupScriptScheduledPending,
                ref running,
                HasActiveBlockingPopup,
                _scriptExecutionDepth,
                GameBridge.GetCurrentExecutingZxScript() != null);
            if (!running && _startupScriptRunning)
                _startupScriptRunning = false;
            return defer;
        }

        public static void TryRunStartupScriptOnce()
        {
            _startupScriptScheduledPending = false;
            if (!CoopSessionManager.IsSessionActive || !CoopSessionManager.IsInSyncedLevel)
                return;
            if (LockstepClock.LoadingLevel || GameBridge.IsGameLoading() || GameBridge.IsLevelEnded())
                return;

            var vars = GameBridge.GetCurrentLevelScriptVariables();
            object ext = GameBridge.GetCurrentLevelExtension();
            if (vars == null || ext == null) return;

            if (vars.TryGetValue(ScriptVarStartDone, out object doneObj) && doneObj is bool done && done)
                return;

            vars[ScriptVarStartDone] = true;
            RefreshAuthorSdkProbeVariables();
            SyncPerPlayerVarsFromScriptVariables();

            object startScript = GameBridge.GetExtensionScript(ext, "Start");
            if (startScript != null && !GameBridge.IsScriptEmpty(startScript))
            {
                _startupScriptRunning = true;
                ModLogger.Info("[CustomLevel] Executing ScriptOnGameStart deterministically on synced level start.");
                try
                {
                    if (!GameBridge.ExecuteZxScript(startScript, () => { _startupScriptRunning = false; }))
                        _startupScriptRunning = false;
                }
                catch
                {
                    _startupScriptRunning = false;
                    throw;
                }

                if (_startupScriptRunning
                    && !HasActiveBlockingPopup
                    && _scriptExecutionDepth == 0
                    && GameBridge.GetCurrentExecutingZxScript() == null)
                {
                    _startupScriptRunning = false;
                }
            }
        }

        public static bool TryBeginSyncedEndScript(bool won, Action onScriptCompleted)
        {
            if (_runningEndScript || HasCompletedEndScript)
                return false;

            object ext = GameBridge.GetCurrentLevelExtension();
            object endScript = GameBridge.GetExtensionScript(ext, won ? "Won" : "Lost");
            if (endScript == null || GameBridge.IsScriptEmpty(endScript))
            {
                HasCompletedEndScript = true;
                return false;
            }

            _runningEndScript = true;
            ModLogger.Info($"[CustomLevel] Executing ScriptOnGame{(won ? "Won" : "Lost")} before SurvivalEnd screen.");
            GameBridge.ExecuteZxScript(endScript, () =>
            {
                _runningEndScript = false;
                HasCompletedEndScript = true;
                onScriptCompleted?.Invoke();
            });
            return true;
        }

        // ====================================================================
        // 3. PerPlayer vs SharedVote Choice & Modal Synchronization
        // ====================================================================

        private static int AllocateNextChoiceEpochId()
        {
            var vars = GameBridge.GetCurrentLevelScriptVariables();
            int persisted = 0;
            if (vars != null && vars.TryGetValue(ScriptVarChoiceEpoch, out object v) && v != null)
            {
                try { persisted = Convert.ToInt32(v); } catch { }
            }
            int next = Math.Max(_choiceEpochCounter, persisted) + 1;
            _choiceEpochCounter = next;
            if (vars != null)
                vars[ScriptVarChoiceEpoch] = next;
            return next;
        }

        private static bool ShouldInterceptScriptModal()
        {
            if (!CoopSessionManager.IsSessionActive)
                return false;
            if (_runningEndScript || GameBridge.IsLevelEnded() || CoopSessionManager.IsLevelEndedSynced)
                return false; // End-game story dialogs run locally after _levelEndedSynced stops turn loop
            if (!CoopSessionManager.IsInSyncedLevel && !IsRunningSyncedCustomScript)
                return false;
            return _scriptExecutionDepth > 0 || GameBridge.GetCurrentExecutingZxScript() != null;
        }

        /// <summary>
        /// Intercepts ZXAction_Random.OnExecute in Multi-Faction PerPlayer mode so each alive faction
        /// draws its own independent branch deterministically via Mix64 and resolves in parallel.
        /// Returns false when handled directly, true to run vanilla SharedVote flow.
        /// </summary>
        public static bool TryHandleRandomActionMultiFaction(object randomAction, Action onFinish)
        {
            if (!CoopSessionManager.IsSessionActive || !CoopSessionManager.IsMultiFactionActive)
                return true;
            if (randomAction == null)
                return true;

            CustomChoiceMode? overrideMode = ConsumeNextChoiceModeOverride();
            var aliveSlots = MultiWaveSwarmContext.CollectAlivePlayerSlots(out _);
            if (aliveSlots.Count < 2)
                return true;

            var execChildren = new List<object>();
            foreach (object child in GameBridge.GetActionChildren(randomAction, executableOnly: true))
                execChildren.Add(child);
            if (execChildren.Count == 0)
                return true;

            CustomChoiceMode mode = overrideMode ?? CustomMapAnalyzer.ClassifyActionChoiceMode(randomAction, _perPlayerVarNames);
            if (mode == CustomChoiceMode.SharedVote)
            {
                // Keep SharedVote flow, but wrap reward execution for Multi-Faction sharing
                return true;
            }

            int epochId = AllocateNextChoiceEpochId();
            int tick = DXGame.Current?.IAIterationInt ?? 0;
            int seed = CoopSessionManager.CurrentSessionSeed;

            var weights = new List<int>(execChildren.Count);
            int weightTotal = 0;
            for (int i = 0; i < execChildren.Count; i++)
            {
                int w = Math.Max(1, GameBridge.GetRandomActionChildWeight(execChildren[i]));
                weights.Add(w);
                weightTotal += w;
            }

            var drawnPerPid = new Dictionary<byte, object>(aliveSlots.Count);
            bool anyNeedsChoiceModal = false;
            for (int i = 0; i < aliveSlots.Count; i++)
            {
                byte pid = aliveSlots[i];
                ulong r = MultiBaseMapGenerator.Mix64((ulong)(uint)seed ^ ((ulong)(uint)tick << 16) ^ ((ulong)(uint)epochId << 32) ^ pid);
                int roll = (int)(r % (ulong)Math.Max(1, weightTotal));
                object picked = execChildren[0];
                for (int k = 0; k < execChildren.Count; k++)
                {
                    roll -= weights[k];
                    if (roll < 0)
                    {
                        picked = execChildren[k];
                        break;
                    }
                }
                drawnPerPid[pid] = picked;
                if (GameBridge.TypeZXActionChooseOption != null && GameBridge.TypeZXActionChooseOption.IsInstanceOfType(picked))
                    anyNeedsChoiceModal = true;
            }

            if (!anyNeedsChoiceModal)
            {
                // Pure non-modal PerPlayer random rewards: execute immediately per pid
                for (int i = 0; i < aliveSlots.Count; i++)
                {
                    byte pid = aliveSlots[i];
                    ExecuteResolvedPerPlayerAction(pid, drawnPerPid[pid], epochId);
                }
                if (FactionContextManager.IsInitialized)
                    FactionContextManager.RecalculateAllFactions();
                onFinish?.Invoke();
                return false;
            }

            // Build parallel PerPlayer ChooseOption epoch
            var epoch = new PendingChoiceEpoch
            {
                EpochId = epochId,
                IsPerPlayer = true,
                WasPausedBefore = CapturePauseStateForPopupChain(),
                OnPerPlayerComplete = onFinish
            };
            for (int i = 0; i < aliveSlots.Count; i++)
            {
                byte pid = aliveSlots[i];
                object act = drawnPerPid[pid];
                var opts = new List<object>();
                if (GameBridge.TypeZXActionChooseOption != null && GameBridge.TypeZXActionChooseOption.IsInstanceOfType(act))
                {
                    foreach (object c in GameBridge.GetActionChildren(act, executableOnly: true))
                        opts.Add(c);
                }
                else
                {
                    opts.Add(act);
                }
                if (opts.Count > 0)
                {
                    epoch.PerPlayerBranches[pid] = opts;
                    epoch.RequiredSlots.Add(pid);
                }
            }

            if (epoch.RequiredSlots.Count == 0)
            {
                onFinish?.Invoke();
                return false;
            }

            StartPerPlayerEpochModal(epoch, drawnPerPid);
            return false;
        }

        /// <summary>
        /// Intercepts standalone ZXAction_ChooseOption.OnExecute in Multi-Faction PerPlayer mode.
        /// </summary>
        public static bool TryHandleChooseOptionMultiFaction(object chooseAction, Action onFinish)
        {
            if (!CoopSessionManager.IsSessionActive || !CoopSessionManager.IsMultiFactionActive)
                return true;
            if (chooseAction == null)
                return true;

            CustomChoiceMode? overrideMode = ConsumeNextChoiceModeOverride();
            var aliveSlots = MultiWaveSwarmContext.CollectAlivePlayerSlots(out _);
            if (aliveSlots.Count < 2)
                return true;

            CustomChoiceMode mode = overrideMode ?? CustomMapAnalyzer.ClassifyActionChoiceMode(chooseAction, _perPlayerVarNames);
            if (mode == CustomChoiceMode.SharedVote)
                return true;

            var opts = new List<object>();
            foreach (object c in GameBridge.GetActionChildren(chooseAction, executableOnly: true))
                opts.Add(c);
            if (opts.Count == 0)
                return true;

            int epochId = AllocateNextChoiceEpochId();
            var epoch = new PendingChoiceEpoch
            {
                EpochId = epochId,
                IsPerPlayer = true,
                WasPausedBefore = CapturePauseStateForPopupChain(),
                OnPerPlayerComplete = onFinish
            };
            var actionMap = new Dictionary<byte, object>(aliveSlots.Count);
            for (int i = 0; i < aliveSlots.Count; i++)
            {
                byte pid = aliveSlots[i];
                epoch.PerPlayerBranches[pid] = opts;
                epoch.RequiredSlots.Add(pid);
                actionMap[pid] = chooseAction;
            }

            StartPerPlayerEpochModal(epoch, actionMap);
            return false;
        }

        private static void StartPerPlayerEpochModal(PendingChoiceEpoch epoch, Dictionary<byte, object> sourceActionByPid)
        {
            byte localSlot = CommandInterceptor.LocalPlayerId;
            if (localSlot < 1 || localSlot > 3) localSlot = 1;

            object localSourceAction = sourceActionByPid.TryGetValue(localSlot, out var sa) ? sa : null;
            List<object> localOptions = epoch.PerPlayerBranches.TryGetValue(localSlot, out var lo) ? lo : null;

            // Engage room pause cleanly while players pick
            if (!LockstepClock.PausedBySession)
                LockstepClock.SetSessionPause(true);

            lock (_sync)
            {
                _pendingEpochs[epoch.EpochId] = epoch;
                _activeCurrentEpochId = epoch.EpochId;
            }

            if (localOptions != null && localOptions.Count > 0)
            {
                string[] labels = new string[localOptions.Count];
                for (int i = 0; i < localOptions.Count; i++)
                    labels[i] = GameBridge.GetCustomActionOptionLabel(localOptions[i], localSourceAction);

                GameBridge.ReadActionWindowMessage(localSourceAction, out object winMsg, out _);
                if (winMsg == null && GameBridge.TypeZXWindowMessage != null)
                    winMsg = Activator.CreateInstance(GameBridge.TypeZXWindowMessage);

                epoch.OptionsPreview = labels;
                epoch.TitlePreview = winMsg != null ? (GameBridge.TypeZXWindowMessage?.GetProperty("Title")?.GetValue(winMsg, null) as string ?? string.Empty) : string.Empty;

                object modal = GameBridge.InvokeMsgBoxAskForOption(
                    false,
                    winMsg,
                    idx => NotifyLocalChoiceSubmitted(epoch.EpochId, (byte)Math.Max(0, Math.Min(254, idx)), false, 1),
                    () => NotifyLocalChoiceSubmitted(epoch.EpochId, 0, true, 1),
                    labels);
                RegisterTrackedWindow(epoch.EpochId, modal);
            }
            else
            {
                // Exiled local player: auto-submit dummy choice so required barrier can progress
                GameBridge.ShowTopBanner(Loc.T("custom.ally_choosing"), Color.Gold, 2500);
                ScheduleEarlyChoiceDrainIfBuffered(epoch.EpochId);
            }

            AutoResolveDisconnectedSlots(epoch);
        }

        /// <summary>
        /// Intercepts ZXMessageBox.AskForOption / ShowMessage / GiveResources / GiveBonusEntities / GiveBonusTechnologies
        /// when executing inside a synced custom script (SharedVote / Archon path).
        /// </summary>
        public static bool TryInterceptMessageBoxCall(
            byte modalKind,
            object windowMessage,
            Action<int> origOnOption,
            Action origOnCancel,
            Action origOnOk,
            string[] optionLabels,
            ref Action<int> wrappedOnOption,
            ref Action wrappedOnCancel,
            ref Action wrappedOnOk,
            out int epochId,
            object pendingModalPack = null)
        {
            epochId = 0;
            wrappedOnOption = origOnOption;
            wrappedOnCancel = origOnCancel;
            wrappedOnOk = origOnOk;

            if (!ShouldInterceptScriptModal())
                return false;

            // If we're already inside an authorized PerPlayer modal construction, do NOT wrap a second time!
            lock (_sync)
            {
                if (_activeCurrentEpochId != 0 && _pendingEpochs.TryGetValue(_activeCurrentEpochId, out var active) && active.IsPerPlayer && active.ActiveModalWindow == null)
                {
                    epochId = active.EpochId;
                    return false;
                }
            }

            epochId = AllocateNextChoiceEpochId();
            string titlePreview = windowMessage != null ? (GameBridge.TypeZXWindowMessage?.GetProperty("Title")?.GetValue(windowMessage, null) as string ?? string.Empty) : string.Empty;
            string[] previewOpts = optionLabels ?? Array.Empty<string>();
            bool hostOnlyDifficulty = modalKind == 0
                && OneSixTwoZeroZeroManager.IsActive
                && CoopSessionManager.IsMultiFactionActive
                && OneSixTwoZeroZeroManager.IsDifficultySelectionChoice(titlePreview, previewOpts);

            var epoch = new PendingChoiceEpoch
            {
                EpochId = epochId,
                IsPerPlayer = false,
                HostOnly = hostOnlyDifficulty,
                WasPausedBefore = CapturePauseStateForPopupChain(),
                PendingModalPack = pendingModalPack,
                OnSharedAccept = origOnOption,
                OnSharedCancel = origOnCancel,
                OnSharedOk = origOnOk,
                OptionsPreview = previewOpts,
                TitlePreview = titlePreview
            };

            if (hostOnlyDifficulty && !(CoopSessionManager.Transport?.IsHost ?? false))
                GameBridge.ShowTopBanner(Loc.T("custom.16200_host_diff"), Color.Gold, 3000);

            if (!LockstepClock.PausedBySession)
                LockstepClock.SetSessionPause(true);

            lock (_sync)
            {
                _pendingEpochs[epochId] = epoch;
                _activeCurrentEpochId = epochId;
            }

            int capturedId = epochId;
            if (modalKind == 0) // AskForOption
            {
                wrappedOnOption = idx => NotifyLocalChoiceSubmitted(capturedId, (byte)Math.Max(0, Math.Min(254, idx)), false, 0);
                wrappedOnCancel = () => NotifyLocalChoiceSubmitted(capturedId, 0, true, 0);
            }
            else
            {
                wrappedOnOk = () => NotifyLocalChoiceSubmitted(capturedId, 255, false, 0);
            }

            return true;
        }

        public static void RegisterTrackedWindow(int epochId, object zxWindow)
        {
            if (epochId == 0 || zxWindow == null) return;
            lock (_sync)
            {
                if (_pendingEpochs.TryGetValue(epochId, out var epoch))
                    epoch.ActiveModalWindow = zxWindow;
                _windowToEpoch[zxWindow] = epochId;
            }
            ScheduleEarlyChoiceDrainIfBuffered(epochId);
        }

        private static void ScheduleEarlyChoiceDrainIfBuffered(int epochId)
        {
            if (epochId <= 0) return;
            bool hasBuffered;
            lock (_sync)
            {
                hasBuffered = _pendingEpochs.ContainsKey(epochId)
                    && _earlyArrivedChoices.TryGetValue(epochId, out var list)
                    && list.Count > 0;
            }
            if (!hasBuffered)
                return;

            if (DXGame.Current != null)
                DXGame.Current.InvokeOnStartFrame(() => DrainEarlyArrivedChoicesForEpoch(epochId));
            else
                DrainEarlyArrivedChoicesForEpoch(epochId);
        }

        private static void DrainEarlyArrivedChoicesForEpoch(int epochId)
        {
            List<NetCommand> queued = null;
            lock (_sync)
            {
                if (!_pendingEpochs.ContainsKey(epochId))
                    return;
                if (_earlyArrivedChoices.TryGetValue(epochId, out var list) && list.Count > 0)
                {
                    queued = new List<NetCommand>(list);
                    _earlyArrivedChoices.Remove(epochId);
                }
            }
            if (queued == null || queued.Count == 0)
                return;

            ModLogger.Info($"[CustomLevel] Draining {queued.Count} buffered early CustomEventChoice command(s) for epoch={epochId}.");
            for (int i = 0; i < queued.Count; i++)
            {
                if (DXGame.Current != null)
                    CommandExecutor.Execute(queued[i]);
                else
                    ApplySyncedChoiceCommand(queued[i]);
            }
        }

        public static bool IsTrackedSyncedWindow(object zxWindow)
        {
            if (zxWindow == null) return false;
            lock (_sync)
            {
                return _windowToEpoch.ContainsKey(zxWindow);
            }
        }

        public static void NotifyLocalChoiceSubmitted(int epochId, byte optionIndex, bool isCancel, byte choiceKindTag)
        {
            lock (_sync)
            {
                if (!_pendingEpochs.TryGetValue(epochId, out var epoch))
                    return;
                if (epoch.HostOnly && !(CoopSessionManager.Transport?.IsHost ?? false))
                {
                    GameBridge.ShowTopBanner(Loc.T("custom.16200_host_diff_decide"), Color.Gold, 2500);
                    return;
                }
                if (epoch.LocalSubmitted)
                    return;
                epoch.LocalSubmitted = true;

                if (epoch.IsPerPlayer)
                {
                    int submittedCount = epoch.PerPlayerSubmissions.Count + 1;
                    int totalCount = Math.Max(1, epoch.RequiredSlots.Count);
                    if (submittedCount < totalCount)
                        GameBridge.ShowTopBanner(Loc.F("custom.wait_ally_choice", submittedCount, totalCount), Color.Gold, 2500);
                }
            }

            ModLogger.Info($"[CustomLevel] Local choice submitted: epoch={epochId}, option={optionIndex}, cancel={isCancel}, kind={choiceKindTag}.");
            CommandInterceptor.DispatchCustomEventChoice(epochId, optionIndex, isCancel, choiceKindTag);
        }

        public static void ApplySyncedChoiceCommand(NetCommand netCmd)
        {
            if (netCmd == null) return;
            int epochId = netCmd.CommandId;
            byte pickerSlot = netCmd.PlayerId;
            byte optionIdx = netCmd.MayorOptionIndex;
            bool isCancel = netCmd.IsMayorFinalDecision;

            PendingChoiceEpoch epoch;
            bool bufferedEarly = false;
            lock (_sync)
            {
                if (!_pendingEpochs.TryGetValue(epochId, out epoch))
                {
                    if (_resolvedEpochIds.Contains(epochId))
                        return;

                    if (_earlyArrivedChoices.Count >= MaxBufferedEarlyEpochs && !_earlyArrivedChoices.ContainsKey(epochId))
                    {
                        int oldestEpoch = int.MaxValue;
                        foreach (var k in _earlyArrivedChoices.Keys)
                        {
                            if (k < oldestEpoch) oldestEpoch = k;
                        }
                        if (oldestEpoch != int.MaxValue)
                            _earlyArrivedChoices.Remove(oldestEpoch);
                    }

                    if (!_earlyArrivedChoices.TryGetValue(epochId, out var earlyList))
                    {
                        earlyList = new List<NetCommand>(3);
                        _earlyArrivedChoices[epochId] = earlyList;
                    }

                    bool dup = false;
                    for (int i = 0; i < earlyList.Count; i++)
                    {
                        var existing = earlyList[i];
                        if (existing.PlayerId == pickerSlot
                            && existing.MayorOptionIndex == optionIdx
                            && existing.IsMayorFinalDecision == isCancel
                            && existing.QueueSlotIndex == netCmd.QueueSlotIndex)
                        {
                            dup = true;
                            break;
                        }
                    }

                    if (!dup && earlyList.Count < MaxBufferedChoicesPerEpoch)
                    {
                        earlyList.Add(new NetCommand
                        {
                            Type = netCmd.Type,
                            PlayerId = pickerSlot,
                            TargetSimTick = netCmd.TargetSimTick,
                            CommandId = epochId,
                            MayorOptionIndex = optionIdx,
                            IsMayorFinalDecision = isCancel,
                            QueueSlotIndex = netCmd.QueueSlotIndex
                        });
                        bufferedEarly = true;
                    }
                }
            }
            if (epoch == null)
            {
                if (bufferedEarly)
                    ModLogger.Info($"[CustomLevel] Buffered early CustomEventChoice epoch={epochId}, player=P{pickerSlot}, option={optionIdx}, cancel={isCancel} (epoch not yet opened locally).");
                return;
            }

            if (epoch.HostOnly && pickerSlot != 1)
                return;

            if (epoch.IsPerPlayer)
            {
                bool allReady = false;
                lock (_sync)
                {
                    if (!epoch.PerPlayerBranches.ContainsKey(pickerSlot) || epoch.PerPlayerSubmissions.ContainsKey(pickerSlot))
                        return;
                    epoch.PerPlayerSubmissions[pickerSlot] = (optionIdx, isCancel);
                    allReady = true;
                    for (int i = 0; i < epoch.RequiredSlots.Count; i++)
                    {
                        if (!epoch.PerPlayerSubmissions.ContainsKey(epoch.RequiredSlots[i]))
                        {
                            allReady = false;
                            break;
                        }
                    }
                }

                if (!allReady)
                    return;

                // All required slots submitted -> remove epoch and execute all branches in ascending slot order
                RemoveEpochAndCloseModal(epoch);
                try
                {
                    EnterScriptScope();
                    var sortedSlots = new List<byte>(epoch.RequiredSlots);
                    sortedSlots.Sort();
                    for (int i = 0; i < sortedSlots.Count; i++)
                    {
                        byte pid = sortedSlots[i];
                        if (!epoch.PerPlayerSubmissions.TryGetValue(pid, out var sub)) continue;
                        if (sub.IsCancel) continue;
                        if (!epoch.PerPlayerBranches.TryGetValue(pid, out var branchList) || branchList.Count == 0) continue;
                        int idx = Math.Max(0, Math.Min(branchList.Count - 1, sub.OptionIndex));
                        ExecuteResolvedPerPlayerAction(pid, branchList[idx], epoch.EpochId);
                    }
                    if (FactionContextManager.IsInitialized)
                        FactionContextManager.RecalculateAllFactions();

                    epoch.OnPerPlayerComplete?.Invoke();
                    CommandExecutor.RequestCommandPanelRefresh();
                }
                finally
                {
                    ExitScriptScope();
                    RestorePauseAfterEpoch(epoch);
                }
                return;
            }

            // SharedVote / Modal OK mode: first valid replay commits and closes everyone's modal
            RemoveEpochAndCloseModal(epoch);
            try
            {
                EnterScriptScope();
                bool prevMfReward = _isApplyingSharedMultiFactionReward;
                byte prevPicker = _sharedMultiFactionPickerSlot;
                _isApplyingSharedMultiFactionReward = CoopSessionManager.IsMultiFactionActive;
                _sharedMultiFactionPickerSlot = pickerSlot >= 1 && pickerSlot <= 3 ? pickerSlot : (byte)1;
                try
                {
                    if (epoch.OnSharedOk != null)
                    {
                        epoch.OnSharedOk.Invoke();
                    }
                    else if (isCancel)
                    {
                        epoch.OnSharedCancel?.Invoke();
                    }
                    else if (epoch.OnSharedAccept != null)
                    {
                        epoch.OnSharedAccept.Invoke(optionIdx);
                    }

                    if (CoopSessionManager.IsMultiFactionActive && FactionContextManager.IsInitialized)
                        FactionContextManager.RecalculateAllFactions();
                    CommandExecutor.RequestCommandPanelRefresh();
                }
                finally
                {
                    _isApplyingSharedMultiFactionReward = prevMfReward;
                    _sharedMultiFactionPickerSlot = prevPicker;
                }
            }
            finally
            {
                ExitScriptScope();
                RestorePauseAfterEpoch(epoch);
            }
        }

        private static void ExecuteResolvedPerPlayerAction(byte pid, object actionObj, int epochId)
        {
            if (actionObj == null) return;
            bool prevSuppress = _suppressInnerModalForResolvedPerPlayer;
            _suppressInnerModalForResolvedPerPlayer = true;
            EnterExplicitPerPlayerContext();

            ulong scopeId = 0x4350455200000000UL | ((ulong)(uint)epochId << 8) | pid;
            LockstepClock.PushRngScope(scopeId, LockstepClock.RngDomainTag.CommandReplay);
            LockstepClock.PushSpawnerGuidBucket(LockstepClock.FoldLevelEventGuidBucket(epochId, LockstepClock.CurrentSimTick) ^ pid);
            LockstepClock.EnterSyncedGuidGrant();
            try
            {
                bool isolate16200HeroVars = OneSixTwoZeroZeroManager.IsActive && CoopSessionManager.IsMultiFactionActive;
                var vars = isolate16200HeroVars ? GameBridge.GetCurrentLevelScriptVariables() : null;
                bool prevHadHa = false, prevHadHb = false;
                object prevHaVal = null, prevHbVal = null;
                if (vars != null)
                {
                    prevHadHa = vars.TryGetValue("CustomStartUnits_HA", out prevHaVal);
                    prevHadHb = vars.TryGetValue("CustomStartUnits_HB", out prevHbVal);
                    vars.Remove("CustomStartUnits_HA");
                    vars.Remove("CustomStartUnits_HB");
                }

                ExecuteForTargetFaction(pid, () => GameBridge.ExecuteZxAction(actionObj, null));

                if (vars != null)
                {
                    bool pickedHa = vars.TryGetValue("CustomStartUnits_HA", out object curHa) && TryConvertVarToInt(curHa) > 0;
                    bool pickedHb = vars.TryGetValue("CustomStartUnits_HB", out object curHb) && TryConvertVarToInt(curHb) > 0;
                    if (!pickedHa && !pickedHb)
                    {
                        string optLbl = GameBridge.GetCustomActionOptionLabel(actionObj, null) ?? string.Empty;
                        if (optLbl.IndexOf("\u5361\u6d1b\u65af", StringComparison.OrdinalIgnoreCase) >= 0
                            || optLbl.IndexOf("HA", StringComparison.OrdinalIgnoreCase) >= 0
                            || optLbl.IndexOf("Carlos", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            pickedHa = true;
                        }
                        else if (optLbl.IndexOf("\u5361\u62c9\u57f9", StringComparison.OrdinalIgnoreCase) >= 0
                            || optLbl.IndexOf("HB", StringComparison.OrdinalIgnoreCase) >= 0
                            || optLbl.IndexOf("Karapei", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            pickedHb = true;
                        }
                    }

                    if (pickedHa) OneSixTwoZeroZeroManager.SetPlayerHeroChoice(pid, "HA");
                    else if (pickedHb) OneSixTwoZeroZeroManager.SetPlayerHeroChoice(pid, "HB");
                    if (isolate16200HeroVars && (pickedHa || pickedHb))
                        ModLogger.Info($"[16200HeroPick] P{pid} picked {(pickedHa ? "HA" : "HB")} (epoch={epochId}).");

                    bool anyHa = pickedHa || (prevHadHa && TryConvertVarToInt(prevHaVal) > 0);
                    bool anyHb = pickedHb || (prevHadHb && TryConvertVarToInt(prevHbVal) > 0);
                    if (anyHa) vars["CustomStartUnits_HA"] = 1;
                    else if (prevHadHa) vars["CustomStartUnits_HA"] = prevHaVal;
                    else vars.Remove("CustomStartUnits_HA");

                    if (anyHb) vars["CustomStartUnits_HB"] = 1;
                    else if (prevHadHb) vars["CustomStartUnits_HB"] = prevHbVal;
                    else vars.Remove("CustomStartUnits_HB");
                }
            }
            finally
            {
                LockstepClock.ExitSyncedGuidGrant();
                LockstepClock.PopSpawnerGuidScope();
                LockstepClock.PopRngScope();
                ExitExplicitPerPlayerContext();
                _suppressInnerModalForResolvedPerPlayer = prevSuppress;
            }
        }

        private static int TryConvertVarToInt(object v)
        {
            if (v == null) return 0;
            try
            {
                if (v is bool b) return b ? 1 : 0;
                return Convert.ToInt32(v, CultureInfo.InvariantCulture);
            }
            catch { return 0; }
        }

        public static void ExecuteForTargetFaction(byte pid, Action work)
        {
            if (work == null) return;
            if (!CoopSessionManager.IsMultiFactionActive || !FactionContextManager.IsInitialized || pid < 1 || pid > 3)
            {
                work();
                return;
            }

            DXEntity prevSysCc = null;
            bool swappedSysCc = false;
            DXEntity prevLsCc = null;
            Point? prevLsCell = null;
            bool swappedLsCc = false;

            DXEntity ownerCc = FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(pid);
            if (ownerCc != null)
            {
                prevSysCc = GameBridge.GetLevelSysCurrentCommandCenter();
                GameBridge.SetLevelSysCurrentCommandCenter(ownerCc);
                swappedSysCc = true;
                swappedLsCc = GameBridge.SwapLevelStateCachedCC(ownerCc, out prevLsCc, out prevLsCell);
            }

            FactionContextManager.PushContext(pid);
            _targetFactionDepth++;
            try
            {
                work();
            }
            finally
            {
                if (_targetFactionDepth > 0)
                    _targetFactionDepth--;
                FactionContextManager.PopContext();
                if (swappedLsCc)
                    GameBridge.RestoreLevelStateCachedCC(prevLsCc, prevLsCell);
                if (swappedSysCc)
                    GameBridge.SetLevelSysCurrentCommandCenter(prevSysCc);
            }
        }

        public static bool ShouldMirrorSharedMultiFactionGive()
        {
            return CoopSessionManager.IsSessionActive
                && CoopSessionManager.IsMultiFactionActive
                && FactionContextManager.IsInitialized
                && !_suppressCodeVarGiveMirror
                && !IsSuppressingInnerPerPlayerModal
                && !IsInExplicitPerPlayerContext
                && !IsExecutingTargetFaction
                && !OneSixTwoZeroZeroManager.IsInTechShopReplay;
        }

        public static bool TryMirrorCodeVarGiveToAliveFactions(
            int gold, int wood, int stone, int iron, int oil,
            string entitySymbol = null, int entityCount = 0)
        {
            if (!ShouldMirrorSharedMultiFactionGive())
                return false;

            var aliveSlots = MultiWaveSwarmContext.CollectAlivePlayerSlots(out _);
            if (aliveSlots == null || aliveSlots.Count == 0)
                return false;

            _suppressCodeVarGiveMirror = true;
            try
            {
                for (int i = 0; i < aliveSlots.Count; i++)
                {
                    byte pid = aliveSlots[i];
                    ExecuteForTargetFaction(pid, () =>
                    {
                        if (!string.IsNullOrEmpty(entitySymbol) && entityCount > 0)
                            GameBridge.GiveEntitiesViaCodeVars(entitySymbol, entityCount);
                        else
                            GameBridge.GiveResourcesViaCodeVars(gold, wood, stone, iron, oil);
                    });
                }
                FactionContextManager.RecalculateAllFactions();
                return true;
            }
            finally
            {
                _suppressCodeVarGiveMirror = false;
            }
        }

        /// <summary>
        /// Routes GiveResourcesPack in Multi-Faction SharedVote or PerPlayer mode safely.
        /// </summary>
        public static void ApplySharedMultiFactionResourcesPack(object resourcesPack, bool addExceeding)
        {
            if (resourcesPack == null) return;
            if (!CoopSessionManager.IsMultiFactionActive)
            {
                GameBridge.AddResourcesPackToColony(resourcesPack, addExceeding);
                return;
            }

            var aliveSlots = MultiWaveSwarmContext.CollectAlivePlayerSlots(out _);
            for (int i = 0; i < aliveSlots.Count; i++)
            {
                ExecuteForTargetFaction(aliveSlots[i], () => GameBridge.AddResourcesPackToColony(resourcesPack, addExceeding));
            }
        }

        /// <summary>
        /// Routes EntityBonusPack in Multi-Faction SharedVote mode:
        /// - Functional Wonders (Academy/Spire/Telescope): 1 to pickerSlot (if globally built -> fallback gold/stone/iron to team)
        /// - TheInn: 1 to pickerSlot + arms CoopSharedInnStore (if picker already owns -> fallback)
        /// - Output Wonders &amp; regular bonus entities: 1 each to every alive slot (checking maxInstances per slot)
        /// </summary>
        public static void ApplySharedMultiFactionBonusPack(object entityBonusPack, byte pickerSlot)
        {
            if (entityBonusPack == null) return;
            if (!CoopSessionManager.IsMultiFactionActive)
            {
                GameBridge.AddEntityBonusPackToColony(entityBonusPack);
                return;
            }

            var aliveSlots = MultiWaveSwarmContext.CollectAlivePlayerSlots(out _);
            if (pickerSlot < 1 || pickerSlot > 3 || !aliveSlots.Contains(pickerSlot))
                pickerSlot = aliveSlots.Count > 0 ? aliveSlots[0] : (byte)1;

            bool anyGranted = false;
            foreach (var entry in GameBridge.EnumerateEntityBonusPack(entityBonusPack))
            {
                DXEntityTemplate tpl = entry.Template;
                int qty = entry.Quantity;
                Type entType = tpl?.Entity?.GetType();
                if (tpl == null || qty <= 0 || entType == null) continue;

                if (WonderCrowdfundManager.TryClassifyEntityType(entType, out var fKind))
                {
                    if (WonderCrowdfundManager.IsWonderBlockedGlobally(fKind))
                    {
                        for (int i = 0; i < aliveSlots.Count; i++)
                            GrantWonderFallbackCompensation(aliveSlots[i], entType.Name);
                    }
                    else
                    {
                        bool granted = false;
                        ExecuteForTargetFaction(pickerSlot, () => granted = GameBridge.GrantBonusTemplateCount(tpl, qty));
                        if (granted)
                        {
                            anyGranted = true;
                            ModLogger.Info($"[CustomLevel-MF] Granted shared Functional Wonder '{entType.Name}' x{qty} to P{pickerSlot} (crowdfund gate waived on placement).");
                        }
                    }
                    continue;
                }

                if (GameBridge.TypeTheInn != null && GameBridge.TypeTheInn.IsAssignableFrom(entType))
                {
                    bool pickerAlreadyOwnsInn = MultiFactionTechAndLimitHelpers.CountOwnedEntitiesOfType(entType, pickerSlot) > 0;
                    if (pickerAlreadyOwnsInn)
                    {
                        GrantWonderFallbackCompensation(pickerSlot, entType.Name);
                    }
                    else
                    {
                        bool granted = false;
                        ExecuteForTargetFaction(pickerSlot, () => granted = GameBridge.GrantBonusTemplateCount(tpl, qty));
                        if (granted)
                        {
                            anyGranted = true;
                            CoopSharedInnStore.ArmNextPlacedInnAsShared(pickerSlot);
                            ModLogger.Info($"[CustomLevel-MF] Granted shared TheInn x{qty} to P{pickerSlot} with 3-player mirrored store armed.");
                        }
                    }
                    continue;
                }

                // Output wonders (CrystalPalace/Transmutator/Victorious) and regular bonus units/buildings:
                // grant to each alive player, checking MaxInstances on Wonders/limited structures.
                object dp = GameBridge.GetEntityDefaultParamsBoxed(tpl.Entity);
                int maxInst = 0;
                if (dp != null)
                    GameBridge.ReadEntityBuildLimits(dp, out maxInst, out _, out _);

                for (int i = 0; i < aliveSlots.Count; i++)
                {
                    byte pid = aliveSlots[i];
                    if (maxInst > 0 && MultiFactionTechAndLimitHelpers.CountOwnedEntitiesOfType(entType, pid) >= maxInst)
                    {
                        GrantWonderFallbackCompensation(pid, entType.Name);
                    }
                    else
                    {
                        bool granted = false;
                        ExecuteForTargetFaction(pid, () => granted = GameBridge.GrantBonusTemplateCount(tpl, qty));
                        if (granted)
                            anyGranted = true;
                    }
                }
            }

            if (anyGranted)
            {
                GameBridge.RefreshCommandPanel();
                CommandExecutor.RequestCommandPanelRefresh();
            }
        }

        public static void ApplyMultiFactionGrantTechnology(object grantTechAction)
        {
            var cmds = GameBridge.GetGrantTechnologyCommands(grantTechAction);
            if (cmds == null || cmds.Count == 0) return;

            if (!CoopSessionManager.IsMultiFactionActive)
            {
                for (int i = 0; i < cmds.Count; i++)
                    GameBridge.GrantTechnologyCommand(cmds[i]);
                return;
            }

            var aliveSlots = MultiWaveSwarmContext.CollectAlivePlayerSlots(out _);
            for (int i = 0; i < aliveSlots.Count; i++)
            {
                ExecuteForTargetFaction(aliveSlots[i], () =>
                {
                    for (int k = 0; k < cmds.Count; k++)
                        GameBridge.GrantTechnologyCommand(cmds[k]);
                });
            }
        }

        private static void GrantWonderFallbackCompensation(byte pid, string wonderName)
        {
            ExecuteForTargetFaction(pid, () => GameBridge.GiveResourcesViaCodeVars(4000, 0, 100, 80, 0));
            ModLogger.Info($"[CustomLevel-MF] '{wonderName}' already built for P{pid} -> granted fallback compensation (+4000G, +100S, +80I).");
        }

        private static void AutoResolveDisconnectedSlots(PendingChoiceEpoch epoch)
        {
            if (CoopSessionManager.Transport == null || !CoopSessionManager.Transport.IsHost)
                return;
            var occupied = new HashSet<byte>(CoopSessionManager.GetOccupiedFactionSlotsSorted());
            for (int i = 0; i < epoch.RequiredSlots.Count; i++)
            {
                byte pid = epoch.RequiredSlots[i];
                if (!occupied.Contains(pid))
                {
                    ModLogger.Info($"[CustomLevel] Auto-resolving PerPlayer choice for disconnected slot P{pid} (epoch={epoch.EpochId}).");
                    var autoCmd = new NetCommand
                    {
                        Type = NetCommandType.CustomEventChoice,
                        PlayerId = pid,
                        TargetSimTick = DXGame.Current?.IAIterationInt ?? 0,
                        CommandId = epoch.EpochId,
                        MayorOptionIndex = 0,
                        IsMayorFinalDecision = false,
                        QueueSlotIndex = 1
                    };
                    CommandInterceptor.Dispatch(autoCmd);
                }
            }
        }

        public static void TickDisconnectFailSafe()
        {
            if (CoopSessionManager.Transport == null || !CoopSessionManager.Transport.IsHost)
                return;

            List<PendingChoiceEpoch> activePerPlayer = null;
            lock (_sync)
            {
                foreach (var kv in _pendingEpochs)
                {
                    if (kv.Value.IsPerPlayer)
                        (activePerPlayer ?? (activePerPlayer = new List<PendingChoiceEpoch>())).Add(kv.Value);
                }
            }
            if (activePerPlayer == null) return;

            var occupied = new HashSet<byte>(CoopSessionManager.GetOccupiedFactionSlotsSorted());
            for (int i = 0; i < activePerPlayer.Count; i++)
            {
                var epoch = activePerPlayer[i];
                for (int s = 0; s < epoch.RequiredSlots.Count; s++)
                {
                    byte pid = epoch.RequiredSlots[s];
                    bool missingOrSubmitted;
                    lock (_sync)
                        missingOrSubmitted = epoch.PerPlayerSubmissions.ContainsKey(pid);
                    if (!missingOrSubmitted && !occupied.Contains(pid))
                    {
                        var autoCmd = new NetCommand
                        {
                            Type = NetCommandType.CustomEventChoice,
                            PlayerId = pid,
                            TargetSimTick = DXGame.Current?.IAIterationInt ?? 0,
                            CommandId = epoch.EpochId,
                            MayorOptionIndex = 0,
                            IsMayorFinalDecision = false,
                            QueueSlotIndex = 1
                        };
                        CommandInterceptor.Dispatch(autoCmd);
                    }
                }
            }
        }

        private static void RemoveEpochAndCloseModal(PendingChoiceEpoch epoch)
        {
            object win = null;
            lock (_sync)
            {
                _pendingEpochs.Remove(epoch.EpochId);
                _earlyArrivedChoices.Remove(epoch.EpochId);
                _resolvedEpochIds.Add(epoch.EpochId);
                win = epoch.ActiveModalWindow;
                epoch.ActiveModalWindow = null;
                epoch.PendingModalPack = null;
                if (win != null)
                    _windowToEpoch.Remove(win);
                if (_activeCurrentEpochId == epoch.EpochId)
                    _activeCurrentEpochId = 0;
            }
            if (win != null)
                CloseWindowSafely(win);
        }

        private static void RestorePauseAfterEpoch(PendingChoiceEpoch epoch)
        {
            if (HasActiveBlockingPopup)
                return;

            bool shouldUnpause;
            lock (_sync)
            {
                shouldUnpause = _pausedByPopupChain ? !_wasPausedBeforePopupChain : !epoch.WasPausedBefore;
                _pausedByPopupChain = false;
                _wasPausedBeforePopupChain = false;
            }

            if (shouldUnpause)
            {
                LockstepClock.SetSessionPause(false);
                if (DXGame.Current != null && DXGame.Current.Paused)
                    DXGame.Current.Paused = false;
            }
        }

        private static void CloseWindowSafely(object zxWindow)
        {
            if (zxWindow == null) return;
            void DoClose()
            {
                bool prev = _isClosingWindowFromReplay;
                _isClosingWindowFromReplay = true;
                try
                {
                    GameBridge.RemoveModalWindowImmediate(zxWindow);
                }
                finally
                {
                    _isClosingWindowFromReplay = prev;
                }
            }

            if (LockstepClock.IsLogicWorkerActive() && DXGame.Current != null)
                DXGame.Current.InvokeOnStartFrame(DoClose);
            else
                DoClose();
        }

        // ====================================================================
        // 4. ControlServer Inspection & Submission Helpers
        // ====================================================================

        public static Dictionary<string, object> GetActivePopupSnapshot()
        {
            lock (_sync)
            {
                foreach (var kv in _pendingEpochs)
                {
                    var e = kv.Value;
                    return new Dictionary<string, object>
                    {
                        ["hasPopup"] = true,
                        ["epochId"] = e.EpochId,
                        ["isPerPlayer"] = e.IsPerPlayer,
                        ["localSubmitted"] = e.LocalSubmitted,
                        ["title"] = e.TitlePreview ?? string.Empty,
                        ["options"] = e.OptionsPreview ?? Array.Empty<string>(),
                        ["requiredSlots"] = e.RequiredSlots,
                        ["submittedCount"] = e.PerPlayerSubmissions.Count
                    };
                }
            }
            return new Dictionary<string, object>
            {
                ["hasPopup"] = false,
                ["epochId"] = 0
            };
        }

        public static bool TrySubmitActivePopupChoice(byte optionIndex, bool isCancel)
        {
            int epochId = 0;
            byte kindTag = 0;
            object win = null;
            lock (_sync)
            {
                foreach (var kv in _pendingEpochs)
                {
                    epochId = kv.Value.EpochId;
                    kindTag = kv.Value.IsPerPlayer ? (byte)1 : (byte)0;
                    win = kv.Value.ActiveModalWindow;
                    break;
                }
            }
            if (epochId == 0) return false;

            if (win != null)
                CloseWindowSafely(win);
            NotifyLocalChoiceSubmitted(epochId, optionIndex, isCancel, kindTag);
            return true;
        }
    }
}
