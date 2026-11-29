using System;
using System.Collections;
using System.Collections.Generic;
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
    /// Diagnostic-only audio trace. This does not change playback. It records the sound
    /// selection/playback event, tick, thread context, replay flags, and RNG fingerprints so
    /// audio can be checked for accidental consumption of the synced simulation RNG stream.
    /// </summary>
    [HarmonyPatch]
    public static class AudioDiagnosticsPatch
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            Type audioType = GameBridge.TypeZXSystemAudio
                ?? GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXSystemAudio);
            if (audioType == null) yield break;

            var wanted = new HashSet<string>(StringComparer.Ordinal)
            {
                ObfuscatedSymbols.Method_Audio_PickFromList,
                ObfuscatedSymbols.Method_Audio_PickWeightedVoice,
                ObfuscatedSymbols.Method_Audio_StartAmbient,
                ObfuscatedSymbols.Method_Audio_PlayUnique,
                ObfuscatedSymbols.Method_Audio_PlayEntitySound,
                ObfuscatedSymbols.Method_Audio_PlayPosSound,
                ObfuscatedSymbols.Method_Audio_PlayPosSound3D,
                ObfuscatedSymbols.Method_Audio_Play2DSound,
                ObfuscatedSymbols.Method_Audio_PlayNamed2DSound,
                ObfuscatedSymbols.Method_Audio_PlayNotification
            };

            foreach (var m in AccessTools.GetDeclaredMethods(audioType))
            {
                if (m == null || m.IsAbstract || !wanted.Contains(m.Name)) continue;
                yield return m;
            }
        }

        [HarmonyPostfix]
        public static void Postfix(MethodBase __originalMethod, object[] __args)
        {
            try
            {
                AudioDiagnostics.Record(__originalMethod, __args);
            }
            catch
            {
                // Never let diagnostics affect audio or simulation.
            }
        }
    }

    internal static class AudioDiagnostics
    {
        private static readonly object _gate = new object();
        private static long _seq;
        private static ulong _lastSyncedFp;
        private static ulong _lastRenderFp;
        private static int _lastDiagTick = int.MinValue;
        private static int _diagLinesThisTick;

        private const int MaxSuspiciousLinesPerTick = 4;
        private static readonly bool FullAudioDiag = string.Equals(
            Environment.GetEnvironmentVariable("TABCOOP_AUDIO_DIAG_FULL"),
            "1",
            StringComparison.OrdinalIgnoreCase);

        internal static void Record(MethodBase method, object[] args)
        {
            if (method == null) return;
            if (!CoopSessionManager.IsSessionActive && !LockstepClock.IsDeterministicModeActive) return;

            try
            {
                string friendly = FriendlyName(method.Name);
                int tick = DXGame.Current?.IAIterationInt ?? -1;
                int threadId = System.Threading.Thread.CurrentThread.ManagedThreadId;
                bool inAudio = LockstepClock.InAudioContext;
                bool inDet = LockstepClock.InDeterministicContext;
                bool logic = LockstepClock.LogicTickActive;
                bool physics = LockstepClock.InPhysicsStep;
                bool replay = CommandExecutor.IsReplayingCommand;
                bool localBuild = CommandExecutor.IsReplayingLocalBuild;
                ulong syncedFp = LockstepClock.SyncedRngFingerprint;
                ulong auxFp = LockstepClock.AuxRngFingerprint;
                ulong renderFp = LockstepClock.RenderRngFingerprint;

                string sequence;
                bool syncChanged;
                bool renderChanged;
                bool shouldLog;
                lock (_gate)
                {
                    ulong prevSync = _lastSyncedFp;
                    ulong prevRender = _lastRenderFp;
                    _seq++;
                    sequence = _seq.ToString();
                    syncChanged = syncedFp != prevSync;
                    renderChanged = renderFp != prevRender;
                    _lastSyncedFp = syncedFp;
                    _lastRenderFp = renderFp;

                    // Normal combat audio is extremely noisy and its sync fingerprint is
                    // usually unchanged. Keep only audio that runs in deterministic context
                    // or whose observed sync fingerprint changed, and cap it per tick.
                    shouldLog = FullAudioDiag || inDet || syncChanged;
                    if (shouldLog)
                    {
                        if (tick != _lastDiagTick)
                        {
                            _lastDiagTick = tick;
                            _diagLinesThisTick = 0;
                        }
                        if (_diagLinesThisTick >= MaxSuspiciousLinesPerTick)
                            shouldLog = false;
                        else
                            _diagLinesThisTick++;
                    }
                }

                if (!shouldLog) return;

                string argText = FormatArgs(args, 6);
                ModLogger.Info(
                    $"[AudioDiag] seq={sequence} role={(CoopSessionManager.Transport != null && CoopSessionManager.Transport.IsHost ? "Host" : "Client")} " +
                    $"localP={CommandInterceptor.LocalPlayerId} tick={tick} tid={threadId} method={friendly} " +
                    $"audioCtx={inAudio} detCtx={inDet} logic={logic} phys={physics} replay={replay} localBuild={localBuild} " +
                    $"syncFp=0x{syncedFp:X16} auxFp=0x{auxFp:X16} renderFp=0x{renderFp:X16} " +
                    $"syncChanged={(syncChanged ? 1 : 0)} renderChanged={(renderChanged ? 1 : 0)} " +
                    $"args=[{argText}]");
            }
            catch
            {
                // Keep this diagnostic best-effort.
            }
        }

        private static string FriendlyName(string name)
        {
            if (name == ObfuscatedSymbols.Method_Audio_PickFromList) return "PickFromList";
            if (name == ObfuscatedSymbols.Method_Audio_PickWeightedVoice) return "PickWeightedVoice";
            if (name == ObfuscatedSymbols.Method_Audio_StartAmbient) return "StartAmbient";
            if (name == ObfuscatedSymbols.Method_Audio_PlayUnique) return "PlayUnique";
            if (name == ObfuscatedSymbols.Method_Audio_PlayEntitySound) return "PlayEntitySound";
            if (name == ObfuscatedSymbols.Method_Audio_PlayPosSound) return "PlayPosSound";
            if (name == ObfuscatedSymbols.Method_Audio_PlayPosSound3D) return "PlayPosSound3D";
            if (name == ObfuscatedSymbols.Method_Audio_Play2DSound) return "Play2DSound";
            if (name == ObfuscatedSymbols.Method_Audio_PlayNamed2DSound) return "PlayNamed2DSound";
            if (name == ObfuscatedSymbols.Method_Audio_PlayNotification) return "PlayNotification";
            return name;
        }

        private static string FormatArgs(object[] args, int maxArgs)
        {
            if (args == null || args.Length == 0) return string.Empty;
            var parts = new List<string>(Math.Min(args.Length, maxArgs));
            int count = Math.Min(args.Length, maxArgs);
            for (int i = 0; i < count; i++)
                parts.Add(FormatArg(args[i]));
            if (args.Length > maxArgs) parts.Add($"...(+{args.Length - maxArgs})");
            return string.Join(",", parts);
        }

        private static string FormatArg(object arg)
        {
            if (arg == null) return "null";
            try
            {
                if (arg is string s)
                    return s.Length <= 80 ? s : s.Substring(0, 80) + "...";

                if (arg is DXEntity ent)
                    return $"Ent({ent.ID},{ent.GetType().Name})";

                if (arg is IEnumerable<string> names)
                {
                    var list = new List<string>();
                    int n = 0;
                    foreach (var name in names)
                    {
                        if (n++ >= 8) { list.Add("..."); break; }
                        list.Add(name ?? "null");
                    }
                    return "[" + string.Join("|", list) + "]";
                }

                if (arg is IEnumerable enumerable && !(arg is string))
                {
                    var list = new List<string>();
                    int n = 0;
                    foreach (var item in enumerable)
                    {
                        if (n++ >= 6) { list.Add("..."); break; }
                        list.Add(FormatArg(item));
                    }
                    return "[" + string.Join("|", list) + "]";
                }

                string text = Convert.ToString(arg, System.Globalization.CultureInfo.InvariantCulture);
                return text != null && text.Length > 80 ? text.Substring(0, 80) + "..." : (text ?? "null");
            }
            catch
            {
                return arg.GetType().Name;
            }
        }
    }
}
