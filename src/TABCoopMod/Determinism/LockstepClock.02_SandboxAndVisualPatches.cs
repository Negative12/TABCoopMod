using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;

namespace TABCoopMod.Determinism
{
    /// <summary>
    /// Patches DXGuid.New(), DXRandom.Global, and DXGame.UpdateGameLogic / LoadPhysics
    /// to enforce deterministic execution when LockstepClock.IsDeterministicModeActive is true.
    /// </summary>
    [HarmonyPatch]
    public static class DeterministicSandboxPatches
    {
        // 1. Patch DXGuid.New() for dual-track ID generation
        [HarmonyPatch(typeof(DXGuid), nameof(DXGuid.New))]
        [HarmonyPrefix]
        public static bool DXGuid_New_Prefix(ref ulong __result)
        {
            if (!LockstepClock.IsDeterministicModeActive)
                return true;
            if (DiagPerfSamplingActive)
                System.Threading.Interlocked.Increment(ref DiagGuidCalls);

            bool inSyncedGameplay = Sync.CoopSessionManager.IsInSyncedLevel || Testing.DeterministicReplayVerifier.IsRunning;

            // During (async) save loading, pure-visual VFX particle creation, or non-entity auxiliary
            // DXGuid.New() calls outside an explicit entity/wave allocation window during synced gameplay,
            // generated IDs belong to local/transient objects and must never consume any synced ID stream.
            if (LockstepClock.InVisualVfxContext
                || LockstepClock.LoadingLevel
                || (inSyncedGameplay && !LockstepClock.IsInSyncedGuidGrant))
            {
                __result = LockstepClock.NextLocalUiGuid();
                return false;
            }

            if (LockstepClock.InDeterministicContext
                || LockstepClock.IsLogicWorkerActive()
                || LockstepClock.IsPhysicsThreadActive())
            {
                if (LockstepClock.IsInProjectileGuidContext)
                    __result = LockstepClock.NextSyncedProjectileGuid();
                else if (LockstepClock.TryNextSpawnerScopedGuid(out ulong spawnerGuid))
                    __result = spawnerGuid;
                else
                    __result = LockstepClock.NextSyncedGuid();
                return false;
            }

            // Only isolate render-thread transient IDs into the 0x8000... UI range once a synced
            // level or deterministic replay is actually running. Offline/pre-sync map generation
            // (e.g., Host starting a New Survival Game after clicking Co-op Host in the menu) runs
            // on a background worker thread and must allocate clean low-bit deterministic IDs so
            // vanilla DXGuid.New()'s upper bits and NextLocalUiGuid() never hide gameplay entities
            // from StateHasher and CalibrateEntityIdCounterFromLoadedLevel.
            if (inSyncedGameplay)
            {
                __result = LockstepClock.NextLocalUiGuid();
                return false;
            }

            if (Sync.CoopSessionManager.IsSessionActive
                && Sync.CoopSessionManager.Transport != null
                && Sync.CoopSessionManager.Transport.IsHost
                && !Sync.CoopSessionManager.IsHostSnapshotReloadPending
                && (LockstepClock.InMapDrawer
                    || (LockstepClock.MainThreadId != 0 && Thread.CurrentThread.ManagedThreadId != LockstepClock.MainThreadId)))
            {
                __result = LockstepClock.IsInProjectileGuidContext
                    ? LockstepClock.NextSyncedProjectileGuid()
                    : LockstepClock.NextSyncedGuid();
                return false;
            }

            return true;
        }

        // 2. Patch DXRandom.Global getter to return deterministic PRNG in deterministic context
        [HarmonyPatch(typeof(DXRandom), nameof(DXRandom.Global), MethodType.Getter)]
        [HarmonyPrefix]
        public static bool DXRandom_Global_Prefix(ref DXRandom __result)
        {
            if (!LockstepClock.IsDeterministicModeActive)
                return true;

            // DXRandom.Global is [ThreadStatic] and seeded from new Random()/real ticks, so it must
            // never be handed out while the sandbox is active. Only the logic worker and the level-
            // loading worker may draw from the shared synced stream: the main/render thread runs
            // menu animations and loader fades whose frame counts differ between processes, and
            // feeding those into the synced stream shifted every later draw (the A/B attractor).
            int main = LockstepClock.MainThreadId;
            bool onMain = main != 0 && Thread.CurrentThread.ManagedThreadId == main;

            if (LockstepClock.InAudioContext || LockstepClock.InVisualVfxContext)
                __result = LockstepClock.GetRenderGlobalRandom();
            else if (LockstepClock.IsPhysicsThreadActive())
            {
                if (DiagPerfSamplingActive && !LockstepClock.HasActiveRngScope)
                    System.Threading.Interlocked.Increment(ref DiagRngGlobalCalls);
                __result = LockstepClock.GetAuxGlobalRandom();
            }
            else if (LockstepClock.InDeterministicContext || LockstepClock.IsLogicWorkerActive()
                || (LockstepClock.LoadingLevel && !onMain))
            {
                if (DiagPerfSamplingActive && !LockstepClock.HasActiveRngScope)
                    System.Threading.Interlocked.Increment(ref DiagRngGlobalCalls);
                __result = LockstepClock.GetSyncedGlobalRandom();
            }
            else
                __result = LockstepClock.GetRenderGlobalRandom();
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int NonNegativeRemainder(int rem) => rem < 0 ? -rem : rem;

        // 2b. Guard DXComponentRandomImage.UpdateImage() against negative modulo indices when an entity
        // loaded from an older save has Bit 31 set in ID (HashCode < 0) or sits at offscreen preview coords (-999,-999).
        [HarmonyPatch(typeof(DXComponentRandomImage), "UpdateImage")]
        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> DXComponentRandomImage_UpdateImage_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var fixMethod = AccessTools.Method(typeof(DeterministicSandboxPatches), nameof(NonNegativeRemainder));
            foreach (var code in instructions)
            {
                yield return code;
                if (code.opcode == OpCodes.Rem && fixMethod != null)
                {
                    yield return new CodeInstruction(OpCodes.Call, fixMethod);
                }
            }
        }

        private static readonly MethodInfo _mUpdateGameLogic = AccessTools.Method(typeof(DXGame), "UpdateGameLogic");
        private static readonly MethodInfo _mUpdatePhysics = AccessTools.Method(typeof(DXGame), "UpdatePhysics");
        private static readonly MethodInfo _mWaitForGameLogic = AccessTools.Method(typeof(DXGame), "WaitForGameLogic");
        private static readonly FieldInfo _fTaskLogic = AccessTools.Field(typeof(DXGame), "_TaskLogic");
        private static readonly MethodInfo _mSetIdThreadDrawing =
            typeof(DXGame).GetProperty(nameof(DXGame.IDThreadDrawing), BindingFlags.Public | BindingFlags.Static)?.GetSetMethod(nonPublic: true);
        private static readonly FieldInfo _fIdThreadDrawingBacking =
            typeof(DXGame).GetField("<IDThreadDrawing>k__BackingField", BindingFlags.NonPublic | BindingFlags.Static);
        private static Action<int> _fastSetIdThreadDrawing;
        private static bool _idThreadDrawingSetterTried;
        private static int _nonDrawingContextDepth;
        private static int _savedIdThreadDrawing;
        private static Action<DXGame> _fastRunLogicLambda;
        private static bool _fastRunLogicLambdaTried;
        [ThreadStatic] private static bool _inSingleTickStep;

        private static void SetIdThreadDrawing(int threadId)
        {
            if (!_idThreadDrawingSetterTried)
            {
                _idThreadDrawingSetterTried = true;
                try
                {
                    if (_fIdThreadDrawingBacking != null)
                    {
                        var dm = new DynamicMethod("TABCoop_SetIdThreadDrawing", typeof(void), new[] { typeof(int) },
                            typeof(DeterministicSandboxPatches).Module, skipVisibility: true);
                        var il = dm.GetILGenerator();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Stsfld, _fIdThreadDrawingBacking);
                        il.Emit(OpCodes.Ret);
                        _fastSetIdThreadDrawing = (Action<int>)dm.CreateDelegate(typeof(Action<int>));
                    }
                    else if (_mSetIdThreadDrawing != null)
                    {
                        _fastSetIdThreadDrawing = (Action<int>)Delegate.CreateDelegate(typeof(Action<int>), _mSetIdThreadDrawing);
                    }
                }
                catch
                {
                    _fastSetIdThreadDrawing = null;
                }
            }

            if (_fastSetIdThreadDrawing != null)
            {
                _fastSetIdThreadDrawing(threadId);
                return;
            }
            if (_fIdThreadDrawingBacking != null)
                _fIdThreadDrawingBacking.SetValue(null, threadId);
            else
                _mSetIdThreadDrawing?.Invoke(null, new object[] { threadId });
        }

        /// <summary>
        /// Forces DXGame.Current.IsDrawingThread (and JIT-inlined reads of DXGame.IDThreadDrawing)
        /// to return false while MainThread executes synchronous logic/physics ticks, so
        /// DXEntity.InvokeAddToScene() / InvokeRemoveFromScene() defer scene mutations to tick-end
        /// identically to DedicatedSimWorker / ThreadPool worker ticks.
        /// </summary>
        internal static void EnterNonDrawingLogicContext()
        {
            if (_nonDrawingContextDepth == 0)
            {
                _savedIdThreadDrawing = DXGame.IDThreadDrawing;
                if (_savedIdThreadDrawing != 0)
                    SetIdThreadDrawing(0);
            }
            _nonDrawingContextDepth++;
        }

        internal static void ExitNonDrawingLogicContext()
        {
            if (_nonDrawingContextDepth <= 0)
            {
                _nonDrawingContextDepth = 0;
                return;
            }
            _nonDrawingContextDepth--;
            if (_nonDrawingContextDepth == 0 && DXGame.IDThreadDrawing != _savedIdThreadDrawing)
                SetIdThreadDrawing(_savedIdThreadDrawing);
        }

        internal static void ResetNonDrawingLogicContext()
        {
            if (_nonDrawingContextDepth > 0 && DXGame.IDThreadDrawing != _savedIdThreadDrawing)
                SetIdThreadDrawing(_savedIdThreadDrawing);
            _nonDrawingContextDepth = 0;
        }

        private static bool _asyncTickInFlight;
        internal static bool IsAsyncTickInFlight => _asyncTickInFlight;
        private static volatile bool _asyncPhysicsChained;
        private static volatile bool _asyncPhysicsStepped;
        private static bool _inFinalizeAsyncTick;
        private static long _asyncLaunchTs;
        private static long _asyncWaitStartTs;
        private static double _diagAsyncWaitMs;
        private static double _diagWorkerLogicMs;
        internal enum DeferredPostQueueKind : byte
        {
            FinishFrame = 0,
            SafeLogicAndDrawing = 1,
            StartFrame = 2
        }

        private static readonly object _deferredAsyncLock = new object();
        private static readonly List<Action> _deferredAsyncFinishFrame = new List<Action>();
        private static readonly List<Action> _deferredAsyncSafeLogic = new List<Action>();
        private static readonly List<Action> _deferredAsyncStartFrame = new List<Action>();

        // Persistent high-priority dedicated worker thread executing sequential deterministic logic
        // + UpdatePhysics control plane so Core 1 never competes with shared ThreadPool tasks.
        private static Thread _dedicatedSimThread;
        private static readonly ManualResetEventSlim _simWorkReady = new ManualResetEventSlim(false);
        private static readonly ManualResetEventSlim _simWorkDone = new ManualResetEventSlim(true);
        private static readonly object _simWorkerLifecycleLock = new object();
        private static volatile bool _simWorkerStopRequested;
        private static volatile bool _dedicatedAsyncActive;
        private static DXGame _dedicatedPendingGame;
        private static TaskCompletionSource<object> _dedicatedTcs;

        private static Action<DXGame> EnsureFastLogicLambdaCompiled()
        {
            if (_fastRunLogicLambdaTried) return _fastRunLogicLambda;
            _fastRunLogicLambdaTried = true;
            try
            {
                const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
                MethodInfo target = null;
                foreach (var m in typeof(DXGame).GetMethods(F))
                {
                    if (m.Name.StartsWith("<UpdateGameLogic>b__", StringComparison.Ordinal)
                        && m.GetParameters().Length == 0
                        && m.ReturnType == typeof(void))
                    {
                        target = m;
                        break;
                    }
                }
                if (target != null)
                {
                    var dm = new DynamicMethod("TABCoop_FastRunLogicBody", typeof(void),
                        new[] { typeof(DXGame) }, typeof(DeterministicSandboxPatches).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Call, target);
                    il.Emit(OpCodes.Ret);
                    _fastRunLogicLambda = (Action<DXGame>)dm.CreateDelegate(typeof(Action<DXGame>));
                    ModLogger.Info($"[Perf] Compiled DynamicMethod TABCoop_FastRunLogicBody -> {target.Name}.");
                }
            }
            catch (Exception ex)
            {
                _fastRunLogicLambda = null;
                ModLogger.Warn($"[LockstepClock] Failed to bind DXGame logic body (using ThreadPool Task fallback): {ex.Message}");
            }
            return _fastRunLogicLambda;
        }

        internal static void EnsureDedicatedSimWorkerStarted()
        {
            EnsureFastLogicLambdaCompiled();
            if (_fastRunLogicLambda == null) return;
            lock (_simWorkerLifecycleLock)
            {
                if (_dedicatedSimThread != null && _dedicatedSimThread.IsAlive)
                    return;
                _simWorkerStopRequested = false;
                _simWorkReady.Reset();
                _simWorkDone.Set();
                _dedicatedSimThread = new Thread(DedicatedSimWorkerLoop)
                {
                    Name = "TABCoop.DedicatedSimWorker",
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal
                };
                _dedicatedSimThread.Start();
            }
        }

        internal static void StopDedicatedSimWorker()
        {
            if (_dedicatedAsyncActive)
            {
                try { _simWorkDone.Wait(2000); } catch { }
            }
            Thread t;
            lock (_simWorkerLifecycleLock)
            {
                t = _dedicatedSimThread;
                if (t == null) return;
                _simWorkerStopRequested = true;
                _simWorkReady.Set();
            }
            try { t.Join(500); } catch { }
            lock (_simWorkerLifecycleLock)
            {
                if (!t.IsAlive)
                    _dedicatedSimThread = null;
                _simWorkerStopRequested = false;
            }
        }

        private static void DedicatedSimWorkerLoop()
        {
            HybridCpuTopology.ApplySimWorkerThreadHint(0);
            double swMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            while (!_simWorkerStopRequested)
            {
                _simWorkReady.Wait();
                if (_simWorkerStopRequested) break;
                _simWorkReady.Reset();

                DXGame game = _dedicatedPendingGame;
                var tcs = _dedicatedTcs;
                _dedicatedPendingGame = null;
                _dedicatedTcs = null;

                try
                {
                    if (game != null && !game.Disposing && _fastRunLogicLambda != null)
                    {
                        LockstepClock.CaptureLogicThread();
                        long launchTs = _asyncLaunchTs;
                        long workerStartTs = System.Diagnostics.Stopwatch.GetTimestamp();
                        try
                        {
                            _fastRunLogicLambda(game);
                        }
                        finally
                        {
                            PrecomputedPerceptionManager.EndWatchWindow();
                        }
                        LockstepClock.FinalizeStepDeterministicGameTime(game);
                        Testing.TickBisectionTracer.TracePhase(game.IAIterationInt, "PostLogic");
                        double workerMs = (System.Diagnostics.Stopwatch.GetTimestamp() - launchTs) * swMs;
                        _diagWorkerLogicMs = _diagWorkerLogicMs <= 0.0 ? workerMs : _diagWorkerLogicMs * 0.9 + workerMs * 0.1;
                        DiagAvgTickLogicMs = _diagWorkerLogicMs;

                        if (DXGame.IsIADeterministic && _mUpdatePhysics != null
                            && !game.Disposing
                            && !LockstepClock.LoadingLevel && !LockstepClock.PausedBySession
                            && DXScene.Current != null && DXScene.Current.RootObject is DXIsometricGridObject)
                        {
                            double tPhysStart = System.Diagnostics.Stopwatch.GetTimestamp() * swMs;
                            _asyncPhysicsChained = true;
                            LockstepClock.AllowPhysicsThisFrame = true;
                            _mUpdatePhysics.Invoke(game, null);
                            LockstepClock.AllowPhysicsThisFrame = false;
                            double pMs = System.Diagnostics.Stopwatch.GetTimestamp() * swMs - tPhysStart;
                            if (pMs > 0.2)
                            {
                                DiagAvgPhysicsMs = DiagAvgPhysicsMs <= 0.0 ? pMs : DiagAvgPhysicsMs * 0.9 + pMs * 0.1;
                                DiagPhysStepWindowCount++;
                            }
                        }
                        UI.AllyOverlayRenderer.PublishUnitFactionRingCandidates(game);
                        Volatile.Write(ref _lastAsyncWorkerWorkTicks, System.Diagnostics.Stopwatch.GetTimestamp() - workerStartTs);
                    }
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[LockstepClock] DedicatedSimWorker error: {ex}");
                }
                finally
                {
                    LockstepClock.AllowPhysicsThisFrame = false;
                    LockstepClock.LogicTickActive = false;
                    LockstepClock.LogicThreadId = 0;
                    _simWorkDone.Set();
                    try { tcs?.TrySetResult(null); } catch { }
                }
            }
        }

        private static bool WaitForDedicatedSimWorkerWithWatchdog(DXGame game, string waitSite)
        {
            const int WatchdogSliceMs = 5000;
            if (_simWorkDone.IsSet)
                return true;

            long waitStartTs = System.Diagnostics.Stopwatch.GetTimestamp();
            while (!_simWorkDone.Wait(WatchdogSliceMs))
            {
                if (game == null || game.Disposing || _simWorkerStopRequested)
                    return false;

                double waitedSec = (System.Diagnostics.Stopwatch.GetTimestamp() - waitStartTs)
                    / (double)System.Diagnostics.Stopwatch.Frequency;
                Thread worker = _dedicatedSimThread;
                bool workerAlive = worker != null && worker.IsAlive;
                string workerState = worker != null ? worker.ThreadState.ToString() : "null";
                int iaTick = -1;
                try { iaTick = game.IAIterationInt; } catch { }

                ModLogger.WarnImmediate(
                    $"[LockstepClock] MainThread stalled {waitedSec:F1}s waiting for DedicatedSimWorker at {waitSite} " +
                    $"(tick={iaTick}, workerAlive={workerAlive}, workerState={workerState}, " +
                    $"asyncInFlight={_asyncTickInFlight}, physChained={_asyncPhysicsChained}, " +
                    $"inPhysStep={LockstepClock.InPhysicsStep}, loading={LockstepClock.LoadingLevel}, paused={LockstepClock.PausedBySession}).");

                if (!workerAlive)
                {
                    ModLogger.Error($"[LockstepClock] DedicatedSimWorker exited unexpectedly while waiting at {waitSite}; releasing main-thread wait.");
                    _simWorkDone.Set();
                    return false;
                }
            }

            return true;
        }

        internal static void ResetAsyncTickState()
        {
            if (_dedicatedAsyncActive)
            {
                try { _simWorkDone.Wait(2000); } catch { }
            }
            _asyncTickInFlight = false;
            _dedicatedAsyncActive = false;
            DeferPreTickPostMethods = false;
            ResetNonDrawingLogicContext();
            _dedicatedPendingGame = null;
            _dedicatedTcs = null;
            _asyncPhysicsChained = false;
            _asyncPhysicsStepped = false;
            _inFinalizeAsyncTick = false;
            _pendingPostRenderCatchupTicks = 0;
            _asyncFrameEntryMs = 0.0;
            _asyncLaunchTs = 0;
            _asyncWaitStartTs = 0;
            _diagLastEntryMs = 0.0;
            DiagLastFrameDtMs = 0.0;
            DiagAvgFrameMs = 0.0;
            DiagAvgPureRenderMs = 0.0;
            _diagLastPureRenderMs = 0.0;
            _framePacer.Reset();
            _activeFramePacerPlan = default;
            _lastLoggedPacerCadence = FramePacerCadence.Free;
            _lastLoggedPacerMode = FramePacerMode.FpsFirst;
            _paceSleepGranularityMs = 2.0;
            DiagAvgTickLogicMs = 0.0;
            DiagAvgPhysicsMs = 0.0;
            _diagAsyncWaitMs = 0.0;
            _diagWorkerLogicMs = 0.0;
            Volatile.Write(ref _lastAsyncWorkerWorkTicks, 0L);
            ResetPerfRingBuffer();
            ClearDeferredAsyncPostMethods();
            LockstepClock._physPullWorkerCount = 0;
            LockstepClock._physPullLevel = null;
            CMovableSpriteProgressSyncPatch.ResetCache();
            RenderVisualInterpolationPatch.Reset();
            LockstepClock.InvalidateAllStage4Caches();
        }

        private static void ClearDeferredAsyncPostMethods()
        {
            lock (_deferredAsyncLock)
            {
                _deferredAsyncFinishFrame.Clear();
                _deferredAsyncSafeLogic.Clear();
                _deferredAsyncStartFrame.Clear();
            }
        }

        internal static void DrainDeferredAsyncPostMethodsToEngine(DXGame game)
        {
            if (game == null)
            {
                ClearDeferredAsyncPostMethods();
                return;
            }
            List<Action> defFinish = null;
            List<Action> defSafe = null;
            List<Action> defStart = null;
            lock (_deferredAsyncLock)
            {
                if (_deferredAsyncFinishFrame.Count > 0)
                {
                    defFinish = new List<Action>(_deferredAsyncFinishFrame);
                    _deferredAsyncFinishFrame.Clear();
                }
                if (_deferredAsyncSafeLogic.Count > 0)
                {
                    defSafe = new List<Action>(_deferredAsyncSafeLogic);
                    _deferredAsyncSafeLogic.Clear();
                }
                if (_deferredAsyncStartFrame.Count > 0)
                {
                    defStart = new List<Action>(_deferredAsyncStartFrame);
                    _deferredAsyncStartFrame.Clear();
                }
            }
            if (defFinish != null && game.PostMethods_OnFinishFrame != null)
            {
                for (int i = 0; i < defFinish.Count; i++)
                {
                    Action act = defFinish[i];
                    game.PostMethods_OnFinishFrame.Invoke(() => LockstepClock.RunInDeterministicContext(act));
                }
            }
            if (defSafe != null && game.PostMethods_OnSafeLogicAndDrawing != null)
            {
                for (int i = 0; i < defSafe.Count; i++)
                {
                    Action act = defSafe[i];
                    game.PostMethods_OnSafeLogicAndDrawing.Invoke(() => LockstepClock.RunInDeterministicContext(act));
                }
            }
            if (defStart != null && game.PostMethods_OnStartFrame != null)
            {
                for (int i = 0; i < defStart.Count; i++)
                {
                    Action act = defStart[i];
                    game.PostMethods_OnStartFrame.Invoke(() => LockstepClock.RunInDeterministicContext(act));
                }
            }
        }

        internal static void DrainDeferredStartFrameToEngine(DXGame game)
        {
            if (game == null || game.PostMethods_OnStartFrame == null) return;
            List<Action> defStart = null;
            lock (_deferredAsyncLock)
            {
                if (_deferredAsyncStartFrame.Count > 0)
                {
                    defStart = new List<Action>(_deferredAsyncStartFrame);
                    _deferredAsyncStartFrame.Clear();
                }
            }
            if (defStart != null)
            {
                for (int i = 0; i < defStart.Count; i++)
                {
                    Action act = defStart[i];
                    game.PostMethods_OnStartFrame.Invoke(() => LockstepClock.RunInDeterministicContext(act));
                }
            }
        }

        internal static bool HasDeferredStartFrameMethods()
        {
            lock (_deferredAsyncLock)
            {
                return _deferredAsyncStartFrame.Count > 0;
            }
        }

        internal static volatile bool DeferPreTickPostMethods;

        internal static void EnqueueDeferredAsyncPostMethod(DeferredPostQueueKind kind, Action action)
        {
            if (action == null) return;
            lock (_deferredAsyncLock)
            {
                switch (kind)
                {
                    case DeferredPostQueueKind.FinishFrame:
                        _deferredAsyncFinishFrame.Add(action);
                        break;
                    case DeferredPostQueueKind.SafeLogicAndDrawing:
                        _deferredAsyncSafeLogic.Add(action);
                        break;
                    default:
                        _deferredAsyncStartFrame.Add(action);
                        break;
                }
            }
        }

        internal static void FlushPendingAsyncTick(DXGame game)
        {
            if (!_asyncTickInFlight || game == null) return;
            _mWaitForGameLogic?.Invoke(game, null);
        }

        private static int _pendingPostRenderCatchupTicks;
        private static double _asyncFrameEntryMs;
        private static readonly DynamicFramePacer _framePacer = new DynamicFramePacer();
        private static FramePacerPlan _activeFramePacerPlan;
        private static FramePacerMode _lastLoggedPacerMode = FramePacerMode.FpsFirst;
        private static FramePacerCadence _lastLoggedPacerCadence = FramePacerCadence.Free;
        private static double _diagLastPureRenderMs;
        private static double _paceSleepGranularityMs = 2.0;
        internal static double DiagLastFrameDtMs { get; private set; }
        internal static double DiagAvgFrameMs { get; private set; }
        internal static double DiagAvgPureRenderMs { get; private set; }
        internal static double DiagAvgTickLogicMs { get; private set; }
        internal static double DiagAvgPhysicsMs { get; private set; }
        internal static double DiagAsyncWaitMs => _diagAsyncWaitMs;
        internal static int DiagLastWantedTicks { get; private set; }
        internal static int DiagLastRanTicks { get; private set; }
        private static double _diagLastEntryMs;

        // Detailed deterministic hotspot telemetry (gated by DiagPerfSamplingActive so normal play pays zero overhead;
        // automatically enables for a 60-tick burst with 30s cooldown whenever slow ticks > 45ms are detected).
        internal static volatile bool DiagPerfSamplingActive;
        private static double _diagSlowSampleCooldownUntilMs = -100000.0;
        internal static long DiagTickMovableSyncTicks;
        internal static long DiagTickMovableSyncCalls;
        internal static long DiagTickPullSyncTicks;
        internal static long DiagTickPullSyncCalls;
        internal static long DiagTickPathfindTicks;
        internal static long DiagTickPathfindCalls;
        internal static long DiagTickPathfindCacheHits;
        internal static long DiagTickHashTicks;
        internal static long DiagTickPostDrainTicks;
        internal static long DiagPhysFor1Ticks;
        internal static long DiagPhysFor2Ticks;
        internal static long DiagPhysQuantTicks;
        internal static long DiagPhysQuantModified;
        internal static long DiagPhysQuantDynTotal;
        internal static long DiagRngGlobalCalls;
        internal static long DiagRngScopedCalls;
        internal static long DiagRngGenCalls;
        internal static long DiagRngCtorCalls;
        internal static long DiagGuidCalls;
        internal static long DiagPostWrapCalls;
        internal static long DiagTickWatcherBypassed;
        internal static long DiagTickWatcherTicks;
        internal static long DiagTickWatcherCalls;
        internal static long DiagTickWatcherPrecompHits;
        internal static long DiagTickPrecompTicks;
        internal static long DiagTickPrecompBuilt;
        internal static long DiagTickPath1uBypassed;
        internal static long DiagTickPath1uRejected;
        internal static int DiagActiveUpdateEntitiesCount;
        internal static int DiagTotalEntitiesCount;
        internal static int DiagTickWindowCount;
        internal static int DiagPhysStepWindowCount;
        private static readonly double _swTickToMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        private static long _lastAsyncWorkerWorkTicks;
        internal static long LastClientNetGateBlockTs;
        private static long _lastSimPauseOrLoadWallTs;
        private const int PerfSampleCap = 512;
        private static readonly long[] _perfSampleTs = new long[PerfSampleCap];
        private static readonly double[] _perfSampleWorkMs = new double[PerfSampleCap];
        private static int _perfSampleHead;
        private static int _perfSampleCount;

        public static double SecondsSinceLastSimPauseOrLoad =>
            _lastSimPauseOrLoadWallTs <= 0L
                ? 999.0
                : (System.Diagnostics.Stopwatch.GetTimestamp() - _lastSimPauseOrLoadWallTs) * _swTickToMs / 1000.0;

        internal static void ResetPerfRingBuffer()
        {
            _perfSampleHead = 0;
            _perfSampleCount = 0;
            LastClientNetGateBlockTs = 0L;
            _lastSimPauseOrLoadWallTs = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        internal static void RecordCompletedTickPerf(double tickWorkMs)
        {
            long nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
            _perfSampleTs[_perfSampleHead] = nowTs;
            _perfSampleWorkMs[_perfSampleHead] = tickWorkMs > 0.0 ? tickWorkMs : 0.0;
            _perfSampleHead = (_perfSampleHead + 1) % PerfSampleCap;
            if (_perfSampleCount < PerfSampleCap) _perfSampleCount++;
        }

        public static void GetPerfMetrics(out double mspt, out double tps)
        {
            mspt = 0.0;
            tps = 0.0;
            int total = _perfSampleCount;
            if (total <= 0) return;

            long nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
            long windowTicks = (long)(System.Diagnostics.Stopwatch.Frequency * 2.5); // 2.5s steady-state window
            long cutoffTs = nowTs - windowTicks;
            if (_lastSimPauseOrLoadWallTs > cutoffTs)
                cutoffTs = _lastSimPauseOrLoadWallTs;

            int inWindow = 0;
            double sumWorkMs = 0.0;
            long oldestTs = 0L;
            long newestTs = 0L;

            for (int i = 0; i < total; i++)
            {
                int idx = (_perfSampleHead - 1 - i + PerfSampleCap) % PerfSampleCap;
                long ts = _perfSampleTs[idx];
                if (ts < cutoffTs) break;
                if (inWindow == 0) newestTs = ts;
                oldestTs = ts;
                sumWorkMs += _perfSampleWorkMs[idx];
                inWindow++;
            }

            if (inWindow == 0) return;
            mspt = sumWorkMs / inWindow;

            double ageNewestMs = (nowTs - newestTs) * _swTickToMs;
            bool isPaused = LockstepClock.PausedBySession || (DXGame.Current != null && DXGame.Current.Paused);
            if (isPaused && ageNewestMs > 60.0)
            {
                tps = 0.0;
                return;
            }
            if (ageNewestMs > 180.0)
            {
                double spanFromOldestSec = (nowTs - oldestTs) * _swTickToMs / 1000.0;
                tps = inWindow / Math.Max(0.20, spanFromOldestSec);
                return;
            }

            if (inWindow >= 2)
            {
                double spanSec = (newestTs - oldestTs) * _swTickToMs / 1000.0;
                tps = spanSec > 0.001 ? (inWindow - 1) / spanSec : 0.0;
            }
            else
            {
                tps = 1.0;
            }
        }

        // 3. Fixed-step clock: drive GameTime in exact 33.333..ms increments and only advance a
        //    tick when the active ITickGate allows it. Vanilla's UpdateGameLogic runs a Task and
        //    loops `while (GameTime >= LastGameTimeIAUpdate + c)`. When render FPS drops below 30Hz
        //    (e.g. two windows side-by-side) or GameSpeed > 1x, outer UpdateGameLogic_Prefix steps
        //    up to 8 sequential single-tick passes per frame, running physics + turn flush + hashing
        //    + PostMethods between every tick to preserve bit-identical interleaving.
        internal const int ClientCushionMode_Normal = 0;
        internal const int ClientCushionMode_SoftPace = 1;
        internal const int ClientCushionMode_HoldCushion = 2;
        internal const int ClientCushionMode_HoldGate = 3;

        internal static int EvaluateClientCushionPacing(
            int readyAhead,
            int preSyncCushion,
            out int maxTicksCap,
            out double paceMultiplier,
            out bool markGateBlocked)
        {
            if (readyAhead < 0)
            {
                maxTicksCap = 0;
                paceMultiplier = 1.0;
                markGateBlocked = true;
                return ClientCushionMode_HoldGate;
            }

            int effectiveAhead = readyAhead - preSyncCushion;
            if (effectiveAhead == -1 && preSyncCushion >= 1)
            {
                // 1 tick shy of ideal pre-sync cushion while readyAhead >= 0: gently slow consumption
                // instead of zero-tick stalling & wiping the monotonic pacing accumulator.
                maxTicksCap = 1;
                paceMultiplier = 1.30;
                markGateBlocked = false;
                return ClientCushionMode_SoftPace;
            }

            if (effectiveAhead < 0)
            {
                maxTicksCap = 0;
                paceMultiplier = 1.0;
                markGateBlocked = false;
                return ClientCushionMode_HoldCushion;
            }

            maxTicksCap = 1;
            paceMultiplier = 1.0;
            markGateBlocked = false;
            return ClientCushionMode_Normal;
        }

        [HarmonyPatch(typeof(DXGame), "UpdateGameLogic")]
        [HarmonyPrefix]
        public static bool UpdateGameLogic_Prefix(DXGame __instance)
        {
            if (!_inSingleTickStep)
                RenderVisualInterpolationPatch.ExitVisualSceneUpdate(__instance);

            if (!LockstepClock.IsDeterministicModeActive) return true;

            if (_inSingleTickStep)
            {
                int tickIdx = __instance.IAIterationInt;
                if (Sync.CoopSessionManager.IsInSyncedLevel)
                {
                    Sync.CoopSessionManager.OnSimulationTickStarting(tickIdx);
                    Sync.CoopSessionManager.FlushDueTurnCommands(tickIdx);
                }

                if (LockstepClock.PausedBySession)
                {
                    LockstepClock.SetDeterministicGameTime(__instance, DXGame.LastGameTimeIAUpdate);
                    LockstepClock.AllowPhysicsThisFrame = false;
                    return false;
                }

                LockstepClock.LogicTickActive = true;
                LockstepClock.InDeterministicContext = true;
                LockstepClock.AllowPhysicsThisFrame = true;
                LockstepClock.AdvanceStepDeterministicGameTime(__instance);
                return true;
            }

            // Defensive flush if UpdateGameLogic is ever reached while a prior async tick is in flight.
            if (_asyncTickInFlight)
                _mWaitForGameLogic?.Invoke(__instance, null);
            if (_pendingPostRenderCatchupTicks > 0)
            {
                LockstepClock.RefundHostRealTimeTicks(__instance.GameSpeed, _pendingPostRenderCatchupTicks);
                _pendingPostRenderCatchupTicks = 0;
                _asyncFrameEntryMs = 0.0;
            }

            // Never touch GameTime or run logic during MainMenu or async level loading:
            // MainMenu ticks would advance LastGameTimeIAUpdate to wall-clock ~15s and later
            // clobber the save's restored GameTime while ReadSaveFile/InitLevel runs on T9/T11.
            if (LockstepClock.LoadingLevel || DXScene.Current == null || !(DXScene.Current.RootObject is DXIsometricGridObject))
            {
                _lastSimPauseOrLoadWallTs = System.Diagnostics.Stopwatch.GetTimestamp();
                LockstepClock.ResetHostTickPacing();
                LockstepClock.AllowPhysicsThisFrame = false;
                return false;
            }

            // Background windows still need Visible=true so OnPreRender keeps drawing both windows
            // side-by-side, but NEVER force Focused=true (input isolation) and NEVER flip Visible=true
            // during a headless pump when minimized or exclusive-fullscreen unfocused (avoids D3D9 DeviceLost).
            if (!__instance.Visible && !_inHeadlessBackgroundPump) __instance.Visible = true;

            if (DXGame.LastGameTimeIAUpdate == 0.0)
                DXGame.LastGameTimeIAUpdate = __instance.GameTime;

            bool inCoop = Sync.CoopSessionManager.IsInSyncedLevel;
            if (inCoop)
            {
                if (__instance.CursorLocked && !Core.GameBridge.IsGameLoading())
                    Core.GameBridge.ClearWaitCursor();

                // Poll transport and flush outgoing Client inputs right before deciding this frame's ticks
                // so packets arriving during RenderFrame are handled without waiting another full render frame.
                Sync.CoopSessionManager.PumpNetworkBeforeLogic();
            }

            double swFreqMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            double nowEntryMs = System.Diagnostics.Stopwatch.GetTimestamp() * swFreqMs;
            if (_diagLastEntryMs > 0.0)
            {
                double dt = nowEntryMs - _diagLastEntryMs;
                DiagLastFrameDtMs = dt;
                // Clamp transition/load stalls so a multi-second level load never poisons the frame EMA.
                double clampedDt = dt > 250.0 ? 250.0 : (dt < 0.0 ? 0.0 : dt);
                DiagAvgFrameMs = DiagAvgFrameMs <= 0.0 ? clampedDt : DiagAvgFrameMs * 0.85 + clampedDt * 0.15;
            }
            _diagLastEntryMs = nowEntryMs;

            if (LockstepClock.PausedBySession)
            {
                _lastSimPauseOrLoadWallTs = System.Diagnostics.Stopwatch.GetTimestamp();
                if (inCoop)
                {
                    int pausedTick = __instance.IAIterationInt;
                    LockstepClock.RunInDeterministicContext(() => Sync.CoopSessionManager.FlushPausedTurnCommands(pausedTick));
                }
                LockstepClock.ResetHostTickPacing();
                LockstepClock.SetDeterministicGameTime(__instance, DXGame.LastGameTimeIAUpdate);
                LockstepClock.AllowPhysicsThisFrame = false;
                return false;
            }

            if ((Testing.DeterministicReplayVerifier.IsRunning || (inCoop && !LockstepClock.PausedBySession))
                && __instance.Paused
                && !DXVision.GUI.DXModalScreen.IsInModal
                && !Core.GameBridge.IsLevelEnded())
            {
                // EnterGameView / InitLevel queues an InvokeOnStartFrame action (#=zibk62lbryAD3F9KV_JKWZOg=)
                // that sets DXGame.Paused=true on the frame after OnLevelLoadComplete/EnterSyncedLevel clears it.
                // In replay and active unpaused Coop sessions (where pause is governed by PausedBySession), clear it.
                __instance.Paused = false;
            }

            if (__instance.Paused || !Core.GameBridge.IsCurrentLevelSystemEnabled() || Core.GameBridge.IsLevelEnded())
            {
                _lastSimPauseOrLoadWallTs = System.Diagnostics.Stopwatch.GetTimestamp();
                LockstepClock.ResetHostTickPacing();
                LockstepClock.SetDeterministicGameTime(__instance, DXGame.LastGameTimeIAUpdate);
                LockstepClock.AllowPhysicsThisFrame = false;
                return false;
            }

            int maxTicksThisFrame = 1;
            bool isHost = inCoop && Sync.CoopSessionManager.Transport != null && Sync.CoopSessionManager.Transport.IsHost;
            if (inCoop)
            {
                if (isHost)
                {
                    Sync.CoopSessionManager.GetHostPaceAdjustment(out double hostPaceMult, out int hostMaxTicks);
                    if (hostMaxTicks <= 0)
                    {
                        LockstepClock.ResetHostTickPacing();
                        maxTicksThisFrame = 0;
                    }
                    else
                    {
                        // Dynamic TPS/FPS pacing: maximize FPS whenever TPS is full; only when TPS lags
                        // (and CPU has headroom) switch to uniform 1x catchup (steady 15/10 FPS or Bresenham).
                        double estSingleMs = Math.Max(4.0, DiagAvgTickLogicMs + DiagAvgPhysicsMs * 0.4);
                        bool allowTpsPriority = __instance.GameSpeed <= 1.05
                            && hostPaceMult <= 1.05
                            && hostMaxTicks >= 2;
                        double dueBacklog = LockstepClock.PeekDueHostRealTimeTicks(__instance.GameSpeed, hostPaceMult);
                        GetPerfMetrics(out _, out double recentHostTps);
                        var plan = _framePacer.PlanFrame(
                            __instance.GameSpeed,
                            DiagAvgPureRenderMs,
                            _diagLastPureRenderMs,
                            estSingleMs,
                            recentHostTps,
                            dueBacklog,
                            SecondsSinceLastSimPauseOrLoad,
                            allowTpsPriority,
                            hasEnoughSamples: _perfSampleCount >= 20);
                        _activeFramePacerPlan = plan;
                        LogFramePacerTransitionIfNeeded(plan, recentHostTps, estSingleMs);
                        int effectiveHostMax = __instance.GameSpeed > 1.05
                            ? hostMaxTicks
                            : Math.Min(hostMaxTicks, plan.MaxTicksThisFrame);
                        maxTicksThisFrame = LockstepClock.ConsumeHostRealTimeTicks(__instance.GameSpeed, effectiveHostMax, hostPaceMult);
                    }
                }
                else
                {
                    int curTick = __instance.IAIterationInt;
                    int readyAhead = (LockstepClock.TickGate is TurnInputTickGate netGate)
                        ? (netGate.ReadyThrough - curTick)
                        : 1;
                    int preSyncCushion = Sync.CoopSessionManager.GetClientPreLogicPhysicsCushionTicks(curTick);
                    int effectiveAhead = readyAhead - preSyncCushion;
                    int cushionMode = EvaluateClientCushionPacing(
                        readyAhead,
                        preSyncCushion,
                        out int cushionCap,
                        out double cushionPace,
                        out bool markGateBlocked);
                    if (cushionMode == ClientCushionMode_HoldGate)
                    {
                        if (markGateBlocked)
                            LastClientNetGateBlockTs = System.Diagnostics.Stopwatch.GetTimestamp();
                        maxTicksThisFrame = 0;
                    }
                    else if (cushionMode == ClientCushionMode_SoftPace)
                    {
                        maxTicksThisFrame = LockstepClock.ConsumeHostRealTimeTicks(
                            __instance.GameSpeed,
                            maxTicks: cushionCap,
                            paceMultiplier: cushionPace);
                    }
                    else if (cushionMode == ClientCushionMode_HoldCushion)
                    {
                        // Hold briefly for collided-body pre-sync without resetting _nextHostRealTickMs.
                        maxTicksThisFrame = 0;
                    }
                    else
                    {
                        double clientSpeed = __instance.GameSpeed;
                        int clientSpeedCeil = clientSpeed > 1.05 ? Math.Max(2, (int)Math.Ceiling(clientSpeed)) : 1;
                        double clientEstMs = Math.Max(4.0, DiagAvgTickLogicMs + DiagAvgPhysicsMs * 0.4);
                        bool allowClientTpsPriority = clientSpeed <= 1.05 && effectiveAhead >= 1 && (effectiveAhead - 1) <= 2;
                        double clientDueBacklog = LockstepClock.PeekDueHostRealTimeTicks(clientSpeed);
                        GetPerfMetrics(out _, out double recentClientTps);
                        var clientPlan = _framePacer.PlanFrame(
                            clientSpeed,
                            DiagAvgPureRenderMs,
                            _diagLastPureRenderMs,
                            clientEstMs,
                            recentClientTps,
                            clientDueBacklog,
                            SecondsSinceLastSimPauseOrLoad,
                            allowClientTpsPriority,
                            hasEnoughSamples: _perfSampleCount >= 20);
                        _activeFramePacerPlan = clientPlan;
                        LogFramePacerTransitionIfNeeded(clientPlan, recentClientTps, clientEstMs);
                        int clientOneXCap = clientPlan.MaxTicksThisFrame;
                        if (effectiveAhead <= 1)
                        {
                            if (clientSpeedCeil > 1)
                            {
                                int clientCap = Math.Min(16, Math.Min(effectiveAhead + 1, clientSpeedCeil + 2));
                                maxTicksThisFrame = LockstepClock.ConsumeHostRealTimeTicks(clientSpeed, clientCap);
                            }
                            else
                            {
                                int smoothCap = Math.Min(clientOneXCap, effectiveAhead + 1);
                                maxTicksThisFrame = LockstepClock.ConsumeHostRealTimeTicks(clientSpeed, smoothCap);
                            }
                        }
                        else
                        {
                            int behind = effectiveAhead - 1;
                            if (clientSpeedCeil > 1)
                            {
                                int fastCap = Math.Min(16, Math.Min(effectiveAhead + 1, Math.Max(clientSpeedCeil + 2, behind >= 12 ? 12 : (behind >= 6 ? 8 : 4))));
                                maxTicksThisFrame = LockstepClock.ConsumeHostRealTimeTicks(clientSpeed, fastCap, paceMultiplier: 0.72);
                                maxTicksThisFrame = Math.Max(maxTicksThisFrame, Math.Min(fastCap, behind));
                                LockstepClock.ResetHostTickPacing();
                            }
                            else if (behind <= 2)
                            {
                                // Allow up to clientOneXCap (2..3) ticks on low-FPS Client BEFORE lag reaches Host backpressure (>=4).
                                int mildCap = Math.Min(clientOneXCap, effectiveAhead + 1);
                                maxTicksThisFrame = LockstepClock.ConsumeHostRealTimeTicks(clientSpeed, mildCap, paceMultiplier: 0.78);
                                if (maxTicksThisFrame < 1) maxTicksThisFrame = 1;
                            }
                            else
                            {
                                // Client fell behind by >=3 ticks: overlap Tick #1 with render and allow bounded catchup in FinishFrame.
                                int catchup = behind >= 10 ? 4 : (behind >= 6 ? 3 : clientOneXCap);
                                catchup = Math.Min(catchup, effectiveAhead + 1);
                                maxTicksThisFrame = LockstepClock.ConsumeHostRealTimeTicks(clientSpeed, catchup, paceMultiplier: 0.72);
                                maxTicksThisFrame = Math.Max(maxTicksThisFrame, Math.Min(catchup, behind));
                            }
                        }
                    }
                }
            }
            else if (Testing.TestHarnessConfig.SoloDeterministicMode && !Testing.DeterministicReplayVerifier.IsRunning)
            {
                if (Testing.TestHarnessConfig.HeadlessNoRender && Testing.ControlServer.SyncStepMode)
                {
                    int reqStep = Testing.ControlServer.PendingStepTicks;
                    maxTicksThisFrame = reqStep > 0 ? Math.Min(reqStep, 32) : 0;
                }
                else
                {
                    double soloSpeed = __instance.GameSpeed;
                    double soloEstMs = Math.Max(4.0, DiagAvgTickLogicMs + DiagAvgPhysicsMs * 0.4);
                    int soloMax;
                    if (soloSpeed > 1.05)
                    {
                        _activeFramePacerPlan = default;
                        soloMax = Math.Max(2, (int)Math.Ceiling(soloSpeed));
                    }
                    else if (Testing.TestHarnessConfig.HeadlessNoRender)
                    {
                        _activeFramePacerPlan = default;
                        soloMax = ComputeOneXRenderDecoupleMaxTicks(soloEstMs, DiagAvgPureRenderMs);
                    }
                    else
                    {
                        double soloDueBacklog = LockstepClock.PeekDueHostRealTimeTicks(soloSpeed);
                        GetPerfMetrics(out _, out double recentSoloTps);
                        var soloPlan = _framePacer.PlanFrame(
                            soloSpeed,
                            DiagAvgPureRenderMs,
                            _diagLastPureRenderMs,
                            soloEstMs,
                            recentSoloTps,
                            soloDueBacklog,
                            SecondsSinceLastSimPauseOrLoad,
                            allowTpsPriority: true,
                            hasEnoughSamples: _perfSampleCount >= 20);
                        _activeFramePacerPlan = soloPlan;
                        LogFramePacerTransitionIfNeeded(soloPlan, recentSoloTps, soloEstMs);
                        soloMax = soloPlan.MaxTicksThisFrame;
                    }
                    if (Testing.TestHarnessConfig.HeadlessNoRender && soloMax > 8)
                    {
                        // Cap each zero-render outer iteration to 8 ticks (~0.267s game time) so ControlServer
                        // RPCs and PostMethods drain with micro-level latency before immediately looping again.
                        soloMax = 8;
                    }
                    maxTicksThisFrame = LockstepClock.ConsumeHostRealTimeTicks(soloSpeed, soloMax);
                }
            }
            else
            {
                LockstepClock.ResetHostTickPacing();
            }

            if (maxTicksThisFrame <= 0)
            {
                LockstepClock.SetDeterministicGameTime(__instance, DXGame.LastGameTimeIAUpdate);
                LockstepClock.AllowPhysicsThisFrame = false;
                return false;
            }

            DiagLastWantedTicks = maxTicksThisFrame;

            // Always pipeline Tick #1 asynchronously on DedicatedSimWorker while DrawScene/Present runs on MainThread;
            // any remaining due ticks (maxTicksThisFrame - 1) execute via bounded post-render catchup in FinishFrame.
            bool canOverlapAsync = (inCoop || Testing.TestHarnessConfig.SoloDeterministicMode)
                && !Testing.TestHarnessConfig.DisableAsyncTick
                && !Testing.TestHarnessConfig.HeadlessNoRender
                && !Testing.DeterministicReplayVerifier.IsRunning;

            if (canOverlapAsync)
            {
                int asyncNextTick = __instance.IAIterationInt;
                Sync.CoopSessionManager.OnSimulationTickStarting(asyncNextTick);
                if (LockstepClock.TickGate == null || LockstepClock.TickGate.IsTickReady(asyncNextTick))
                {
                    // Defer pre-tick command PostMethods (e.g. Wall.Dispose -> RemoveFromScene())
                    // until async WaitForGameLogic finishes at tick-end instead of letting RenderFrame()
                    // drain DXGame.PostMethods_OnStartFrame concurrently with DedicatedSimWorker.
                    DeferPreTickPostMethods = true;
                    try
                    {
                        Sync.CoopSessionManager.FlushDueTurnCommands(asyncNextTick);
                    }
                    finally
                    {
                        DeferPreTickPostMethods = false;
                    }
                    if (!LockstepClock.PausedBySession && !(__instance.IAIterationInt != asyncNextTick))
                    {
                        _pendingPostRenderCatchupTicks = maxTicksThisFrame > 1 ? (maxTicksThisFrame - 1) : 0;
                        _asyncFrameEntryMs = nowEntryMs;

                        EnsureDedicatedSimWorkerStarted();
                        if (_fastRunLogicLambda != null && _dedicatedSimThread != null && _dedicatedSimThread.IsAlive)
                        {
                            if (!WaitForDedicatedSimWorkerWithWatchdog(__instance, "UpdateGameLogic_Prefix"))
                            {
                                if (__instance == null || __instance.Disposing || _simWorkerStopRequested)
                                {
                                    _pendingPostRenderCatchupTicks = 0;
                                    return false;
                                }
                            }
                            else if (_dedicatedSimThread != null && _dedicatedSimThread.IsAlive)
                            {
                                _asyncTickInFlight = true;
                                _dedicatedAsyncActive = true;
                                _asyncPhysicsChained = false;
                                _asyncPhysicsStepped = false;
                                _asyncLaunchTs = System.Diagnostics.Stopwatch.GetTimestamp();
                                LockstepClock.LogicTickActive = true;
                                LockstepClock.InDeterministicContext = false;
                                LockstepClock.AllowPhysicsThisFrame = false;
                                LockstepClock.AdvanceStepDeterministicGameTime(__instance);
                                DiagLastRanTicks = 1;

                                var tcs = new TaskCompletionSource<object>();
                                _fTaskLogic?.SetValue(__instance, tcs.Task);
                                _dedicatedPendingGame = __instance;
                                _dedicatedTcs = tcs;
                                _simWorkDone.Reset();
                                _simWorkReady.Set();
                                return false;
                            }
                        }

                        _asyncTickInFlight = true;
                        _dedicatedAsyncActive = false;
                        _asyncPhysicsChained = false;
                        _asyncPhysicsStepped = false;
                        _asyncLaunchTs = System.Diagnostics.Stopwatch.GetTimestamp();
                        LockstepClock.LogicTickActive = true;
                        LockstepClock.InDeterministicContext = false;
                        LockstepClock.AllowPhysicsThisFrame = false;
                        LockstepClock.AdvanceStepDeterministicGameTime(__instance);
                        DiagLastRanTicks = 1;
                        return true;
                    }
                    DrainDeferredAsyncPostMethodsToEngine(__instance);
                }

                _pendingPostRenderCatchupTicks = 0;
                LockstepClock.RefundHostRealTimeTicks(__instance.GameSpeed, maxTicksThisFrame);
                LockstepClock.SetDeterministicGameTime(__instance, DXGame.LastGameTimeIAUpdate);
                LockstepClock.AllowPhysicsThisFrame = false;
                DiagLastRanTicks = 0;
                return false;
            }

            EnsureFastLogicLambdaCompiled();
            int ticksRan = 0;
            // After running at least 1 tick, allow a wider budget when catching up multiple ticks
            // (especially late-game Client catchup where 1 tick alone takes >10ms).
            bool syncStepFullSpeed = Testing.TestHarnessConfig.HeadlessNoRender && Testing.ControlServer.SyncStepMode;
            double frameSimBudgetMs = syncStepFullSpeed
                ? 2000.0
                : (__instance.GameSpeed > 1.05 && maxTicksThisFrame > 1
                    ? Math.Min(180.0, 28.0 * Math.Min(6.0, __instance.GameSpeed))
                    : ((!isHost && maxTicksThisFrame > 1)
                        ? 28.0
                        : (maxTicksThisFrame > 1 ? 18.0 : 10.0)));
            for (int step = 0; step < maxTicksThisFrame; step++)
            {
                if (LockstepClock.PausedBySession) break;
                if (ticksRan >= 1)
                {
                    double simElapsedMs = System.Diagnostics.Stopwatch.GetTimestamp() * swFreqMs - nowEntryMs;
                    if (simElapsedMs >= frameSimBudgetMs) break;
                }

                int nextTick = __instance.IAIterationInt;
                if (inCoop)
                    Sync.CoopSessionManager.OnSimulationTickStarting(nextTick);
                if (LockstepClock.TickGate != null && !LockstepClock.TickGate.IsTickReady(nextTick))
                {
                    if (inCoop && !isHost)
                        LastClientNetGateBlockTs = System.Diagnostics.Stopwatch.GetTimestamp();
                    break;
                }

                if (_mUpdateGameLogic == null && _fastRunLogicLambda == null) break;

                long tSyncTickStart = System.Diagnostics.Stopwatch.GetTimestamp();
                if (!ExecuteSingleSyncMainThreadTick(__instance, inCoop, nextTick, tSyncTickStart, ticksRan + 1, ref ticksRan))
                    break;
            }

            DiagLastRanTicks = ticksRan;
            if (syncStepFullSpeed && ticksRan > 0)
            {
                int remStep = Testing.ControlServer.PendingStepTicks - ticksRan;
                Testing.ControlServer.PendingStepTicks = remStep > 0 ? remStep : 0;
            }
            if (ticksRan > 0)
                RenderVisualInterpolationPatch.OnLogicTickCompleted(ticksRan);
            if (isHost && !LockstepClock.PausedBySession && ticksRan < maxTicksThisFrame)
                LockstepClock.RefundHostRealTimeTicks(__instance.GameSpeed, maxTicksThisFrame - ticksRan);

            if (ticksRan == 0)
                LockstepClock.SetDeterministicGameTime(__instance, DXGame.LastGameTimeIAUpdate);

            // Physics was already stepped deterministically after each individual tick above.
            LockstepClock.AllowPhysicsThisFrame = false;
            return false;
        }

        private static bool ExecuteSingleSyncMainThreadTick(
            DXGame game,
            bool inCoop,
            int nextTick,
            long tSyncTickStart,
            int totalTicksForPerfLog,
            ref int ticksRan)
        {
            double swFreqMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            double tLogicStart = tSyncTickStart * swFreqMs;
            bool steppedPhysics = false;

            if (_fastRunLogicLambda != null)
            {
                if (inCoop)
                    Sync.CoopSessionManager.FlushDueTurnCommands(nextTick);
                if (LockstepClock.PausedBySession)
                {
                    LockstepClock.SetDeterministicGameTime(game, DXGame.LastGameTimeIAUpdate);
                    LockstepClock.AllowPhysicsThisFrame = false;
                    return false;
                }

                EnterNonDrawingLogicContext();
                try
                {
                    LockstepClock.LogicTickActive = true;
                    LockstepClock.InDeterministicContext = true;
                    LockstepClock.AllowPhysicsThisFrame = true;
                    LockstepClock.AdvanceStepDeterministicGameTime(game);
                    try
                    {
                        _fastRunLogicLambda(game);
                    }
                    finally
                    {
                        PrecomputedPerceptionManager.EndWatchWindow();
                        LockstepClock.LogicTickActive = false;
                        LockstepClock.LogicThreadId = 0;
                        LockstepClock.InDeterministicContext = false;
                    }

                    double tLogicEnd = System.Diagnostics.Stopwatch.GetTimestamp() * swFreqMs;
                    LockstepClock.FinalizeStepDeterministicGameTime(game);
                    Testing.TickBisectionTracer.TracePhase(game.IAIterationInt, "PostLogic");
                    double lMs = tLogicEnd - tLogicStart;
                    DiagAvgTickLogicMs = DiagAvgTickLogicMs <= 0.0 ? lMs : DiagAvgTickLogicMs * 0.9 + lMs * 0.1;

                    if (LockstepClock.PausedBySession && game.IAIterationInt == nextTick)
                        return false;

                    ticksRan++;

                    if (DXGame.IsIADeterministic && _mUpdatePhysics != null)
                    {
                        double tPhysStart = System.Diagnostics.Stopwatch.GetTimestamp() * swFreqMs;
                        LockstepClock.AllowPhysicsThisFrame = true;
                        _mUpdatePhysics.Invoke(game, null);
                        LockstepClock.AllowPhysicsThisFrame = false;
                        steppedPhysics = true;
                        double pMs = System.Diagnostics.Stopwatch.GetTimestamp() * swFreqMs - tPhysStart;
                        if (pMs > 0.2)
                        {
                            DiagAvgPhysicsMs = DiagAvgPhysicsMs <= 0.0 ? pMs : DiagAvgPhysicsMs * 0.9 + pMs * 0.1;
                            DiagPhysStepWindowCount++;
                        }
                    }
                }
                finally
                {
                    LockstepClock.AllowPhysicsThisFrame = false;
                    ExitNonDrawingLogicContext();
                }
            }
            else
            {
                EnterNonDrawingLogicContext();
                try
                {
                    _inSingleTickStep = true;
                    try
                    {
                        _mUpdateGameLogic.Invoke(game, null);
                    }
                    finally
                    {
                        PrecomputedPerceptionManager.EndWatchWindow();
                        _inSingleTickStep = false;
                    }

                    double tLogicEnd = System.Diagnostics.Stopwatch.GetTimestamp() * swFreqMs;
                    LockstepClock.FinalizeStepDeterministicGameTime(game);
                    Testing.TickBisectionTracer.TracePhase(game.IAIterationInt, "PostLogic");
                    double lMs = tLogicEnd - tLogicStart;
                    DiagAvgTickLogicMs = DiagAvgTickLogicMs <= 0.0 ? lMs : DiagAvgTickLogicMs * 0.9 + lMs * 0.1;

                    if (LockstepClock.PausedBySession && game.IAIterationInt == nextTick)
                        return false;

                    ticksRan++;

                    if (DXGame.IsIADeterministic && _mUpdatePhysics != null)
                    {
                        double tPhysStart = System.Diagnostics.Stopwatch.GetTimestamp() * swFreqMs;
                        LockstepClock.AllowPhysicsThisFrame = true;
                        _mUpdatePhysics.Invoke(game, null);
                        LockstepClock.AllowPhysicsThisFrame = false;
                        steppedPhysics = true;
                        double pMs = System.Diagnostics.Stopwatch.GetTimestamp() * swFreqMs - tPhysStart;
                        if (pMs > 0.2)
                        {
                            DiagAvgPhysicsMs = DiagAvgPhysicsMs <= 0.0 ? pMs : DiagAvgPhysicsMs * 0.9 + pMs * 0.1;
                            DiagPhysStepWindowCount++;
                        }
                    }
                }
                finally
                {
                    LockstepClock.AllowPhysicsThisFrame = false;
                    ExitNonDrawingLogicContext();
                }
            }

            _ = steppedPhysics;

            // Drain all tick-end PostMethods deterministically AFTER ExitNonDrawingLogicContext()
            // and BEFORE state hashing so every deferred AddToScene/RemoveFromScene settles with
            // IsDrawingThread == true identically to WaitForGameLogic_Postfix.
            if (inCoop || Testing.DeterministicReplayVerifier.ShouldDrainPostMethodsAtTickEnd || Testing.TestHarnessConfig.SoloDeterministicMode)
            {
                bool samplePerf = DiagPerfSamplingActive;
                long tDrainStart = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
                bool prevRendering = game.RenderingFrame;
                bool prevDet = LockstepClock.InDeterministicContext;
                game.RenderingFrame = false;
                LockstepClock.InDeterministicContext = false;
                try
                {
                    game.PostMethods_OnFinishFrame?.ExecuteAll();
                    game.PostMethods_OnSafeLogicAndDrawing?.ExecuteAll();
                    game.PostMethods_OnStartFrame?.ExecuteAll();
                }
                finally
                {
                    LockstepClock.InDeterministicContext = prevDet;
                    game.RenderingFrame = prevRendering;
                }
                if (samplePerf)
                    DiagTickPostDrainTicks += System.Diagnostics.Stopwatch.GetTimestamp() - tDrainStart;

                if (inCoop)
                {
                    long tHashStart = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
                    Sync.CoopSessionManager.OnSimulationTickCompleted(game.IAIterationInt);
                    if (samplePerf)
                        DiagTickHashTicks += System.Diagnostics.Stopwatch.GetTimestamp() - tHashStart;
                }
            }

            if (Testing.RingBench.IsActive)
                Testing.RingBench.OnSimulationTick(game.IAIterationInt);
            UI.AllyOverlayRenderer.PublishUnitFactionRingCandidates(game);

            RecordCompletedTickPerf((System.Diagnostics.Stopwatch.GetTimestamp() - tSyncTickStart) * swFreqMs);

            DiagTickWindowCount++;
            if (DiagTickWindowCount >= 60)
                LogPerfWindow(game, totalTicksForPerfLog);

            return true;
        }

        private static void LogPerfWindow(DXGame game, int ranThisFrame)
        {
            int tc = DiagTickWindowCount;
            bool wasSampling = DiagPerfSamplingActive;
            double nowMs = DXHelper_Environment.Ticks;
            if (wasSampling)
            {
                double movMs = DiagTickMovableSyncTicks * _swTickToMs / tc;
                double pullMs = DiagTickPullSyncTicks * _swTickToMs / Math.Max(1, DiagPhysStepWindowCount);
                double pathMs = DiagTickPathfindTicks * _swTickToMs / tc;
                double hashMs = DiagTickHashTicks * _swTickToMs / tc;
                double drainMs = DiagTickPostDrainTicks * _swTickToMs / tc;
                double pFor1Ms = DiagPhysFor1Ticks * _swTickToMs / Math.Max(1, DiagPhysStepWindowCount);
                double pFor2Ms = DiagPhysFor2Ticks * _swTickToMs / Math.Max(1, DiagPhysStepWindowCount);
                double pQuantMs = DiagPhysQuantTicks * _swTickToMs / Math.Max(1, DiagPhysStepWindowCount);
                long pQuantMod = DiagPhysQuantModified / Math.Max(1, DiagPhysStepWindowCount);
                long pQuantDyn = DiagPhysQuantDynTotal / Math.Max(1, DiagPhysStepWindowCount);
                double watchMs = DiagTickWatcherTicks * _swTickToMs / tc;
                double preMs = DiagTickPrecompTicks * _swTickToMs / tc;
                long zDormAvg = ZombieSimulationLodManager.DiagWindowDormantTicks / tc;
                long zTotAvg = ZombieSimulationLodManager.DiagWindowZombieTotalTicks / tc;
                long behSkipAvg = ZombieSimulationLodManager.DiagWindowBehLodSkipped / tc;
                long parLogicAvg = ZombieSimulationLodManager.DiagWindowParallelLogicHits / tc;
                long p1SkipAvg = ZombieSimulationLodManager.DiagWindowPhys1Bypassed / Math.Max(1, DiagPhysStepWindowCount);
                string parLogicSuffix = parLogicAvg > 0 ? $" parLogic={parLogicAvg}/t" : string.Empty;
                string optSuffix = SwarmAlgorithmicOptManager.FormatPerfSummary(tc, DiagPhysStepWindowCount);
                long vfxSkip = (Patches.LocalVisualPerfDiag.SuppressedVfxCalls + Patches.LocalVisualPerfDiag.SuppressedShotEffects) / tc;
                long hpHide = Patches.LocalVisualPerfDiag.SmartLifeMetersHidden / tc;
                string vfxSuffix = (vfxSkip > 0 || hpHide > 0) ? $" vfxSkip={vfxSkip}/t hpHide={hpHide}/t" : string.Empty;
                ModLogger.Info($"[Perf] tick={game.IAIterationInt} frame={DiagAvgFrameMs:F1}ms logic={DiagAvgTickLogicMs:F1}ms(wait={_diagAsyncWaitMs:F1}ms) phys={DiagAvgPhysicsMs:F1}ms(x{DiagPhysStepWindowCount}/60t) " +
                    $"| movSync={movMs:F2}ms({DiagTickMovableSyncCalls / tc}/t) pullSync={pullMs:F2}ms({DiagTickPullSyncCalls / Math.Max(1, DiagPhysStepWindowCount)}/p) " +
                    $"physFor1={pFor1Ms:F2}ms(skip={p1SkipAvg}/p) physFor2={pFor2Ms:F2}ms quant={pQuantMs:F2}ms({pQuantMod}/{pQuantDyn}) pIter={AdaptivePhysicsStepPatch.CurrentIterations} path={pathMs:F2}ms({DiagTickPathfindCalls / tc}/t,hit={DiagTickPathfindCacheHits / tc}/t) p1uFast={DiagTickPath1uBypassed / tc}+{DiagTickPath1uRejected / tc}/t " +
                    $"watch={watchMs:F2}ms({DiagTickWatcherCalls / tc}/t,pre={DiagTickWatcherPrecompHits / tc}/t,skip={DiagTickWatcherBypassed / tc}/t) precomp={preMs:F2}ms({DiagTickPrecompBuilt / tc}/t) zDorm={zDormAvg}/{zTotAvg} behSkip={behSkipAvg}/t{parLogicSuffix} actEnt={DiagActiveUpdateEntitiesCount}/{DiagTotalEntitiesCount} coopTick={hashMs:F2}ms drain={drainMs:F2}ms " +
                    $"| calls/t: rngG={DiagRngGlobalCalls / tc} scoped={DiagRngScopedCalls / tc} gen={DiagRngGenCalls / tc} ctor={DiagRngCtorCalls / tc} guid={DiagGuidCalls / tc} post={DiagPostWrapCalls / tc} want={DiagLastWantedTicks} ran={ranThisFrame} {optSuffix}{vfxSuffix}");
                if (!Testing.TestHarnessConfig.Enabled && !Testing.TestHarnessConfig.ForcePerfDiag)
                {
                    DiagPerfSamplingActive = false;
                    _diagSlowSampleCooldownUntilMs = nowMs + 30000.0;
                }
            }
            else if (Testing.TestHarnessConfig.Enabled || Testing.TestHarnessConfig.ForcePerfDiag)
            {
                DiagPerfSamplingActive = true;
            }
            else if (DiagAvgTickLogicMs > 20.0 && (nowMs >= _diagSlowSampleCooldownUntilMs || nowMs < _diagSlowSampleCooldownUntilMs - 60000.0))
            {
                DiagPerfSamplingActive = true;
            }
            DiagTickMovableSyncTicks = 0; DiagTickMovableSyncCalls = 0;
            DiagTickPullSyncTicks = 0; DiagTickPullSyncCalls = 0;
            DiagTickPathfindTicks = 0; DiagTickPathfindCalls = 0; DiagTickPathfindCacheHits = 0;
            DiagTickHashTicks = 0; DiagTickPostDrainTicks = 0;
            DiagPhysFor1Ticks = 0; DiagPhysFor2Ticks = 0;
            DiagPhysQuantTicks = 0; DiagPhysQuantModified = 0;
            DiagPhysQuantDynTotal = 0;
            DiagRngGlobalCalls = 0; DiagRngScopedCalls = 0; DiagRngGenCalls = 0; DiagRngCtorCalls = 0; DiagGuidCalls = 0; DiagPostWrapCalls = 0;
            DiagTickWatcherBypassed = 0; DiagTickPath1uBypassed = 0; DiagTickPath1uRejected = 0;
            Patches.LocalVisualPerfDiag.ResetCounters();
            DiagTickWatcherTicks = 0; DiagTickWatcherCalls = 0; DiagTickWatcherPrecompHits = 0; DiagTickPrecompTicks = 0; DiagTickPrecompBuilt = 0;
            ZombieSimulationLodManager.ResetPerfCounters();
            SwarmAlgorithmicOptManager.ResetPerfCounters();
            DiagTickWindowCount = 0; DiagPhysStepWindowCount = 0;
        }

        internal static void ResetPerfWindowCounters(bool enableSampling)
        {
            DiagTickMovableSyncTicks = 0; DiagTickMovableSyncCalls = 0;
            DiagTickPullSyncTicks = 0; DiagTickPullSyncCalls = 0;
            DiagTickPathfindTicks = 0; DiagTickPathfindCalls = 0; DiagTickPathfindCacheHits = 0;
            DiagTickHashTicks = 0; DiagTickPostDrainTicks = 0;
            DiagPhysFor1Ticks = 0; DiagPhysFor2Ticks = 0;
            DiagPhysQuantTicks = 0; DiagPhysQuantModified = 0;
            DiagPhysQuantDynTotal = 0;
            DiagRngGlobalCalls = 0; DiagRngScopedCalls = 0; DiagRngGenCalls = 0; DiagRngCtorCalls = 0; DiagGuidCalls = 0; DiagPostWrapCalls = 0;
            DiagTickWatcherBypassed = 0; DiagTickPath1uBypassed = 0; DiagTickPath1uRejected = 0;
            Patches.LocalVisualPerfDiag.ResetCounters();
            DiagTickWatcherTicks = 0; DiagTickWatcherCalls = 0; DiagTickWatcherPrecompHits = 0; DiagTickPrecompTicks = 0; DiagTickPrecompBuilt = 0;
            ZombieSimulationLodManager.ResetPerfCounters();
            SwarmAlgorithmicOptManager.ResetPerfCounters();
            DiagActiveUpdateEntitiesCount = 0; DiagTotalEntitiesCount = 0;
            DiagTickWindowCount = 0; DiagPhysStepWindowCount = 0;
            DiagPerfSamplingActive = enableSampling;
        }

        [HarmonyPatch(typeof(DXGame), "UpdateGameLogic")]
        [HarmonyPostfix]
        public static void UpdateGameLogic_Postfix(DXGame __instance)
        {
            if (!LockstepClock.IsDeterministicModeActive) return;

            if (_dedicatedAsyncActive) return;

            // Async overlapped tick continues running in _TaskLogic (and chained UpdatePhysics)
            // across RenderFrame/Present and is finalized by StartFrame -> FlushPendingAsyncTick
            // before ComputeSceneAvance / OnSetCamera of the next frame.
            if (_asyncTickInFlight && !_inSingleTickStep)
            {
                var origTask = _fTaskLogic?.GetValue(__instance) as System.Threading.Tasks.Task;
                if (origTask != null && _fTaskLogic != null)
                {
                    long launchTs = _asyncLaunchTs;
                    var cont = origTask.ContinueWith(_ =>
                    {
                        double swMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                        LockstepClock.FinalizeStepDeterministicGameTime(__instance);
                        Testing.TickBisectionTracer.TracePhase(__instance.IAIterationInt, "PostLogic");
                        double workerMs = (System.Diagnostics.Stopwatch.GetTimestamp() - launchTs) * swMs;
                        _diagWorkerLogicMs = _diagWorkerLogicMs <= 0.0 ? workerMs : _diagWorkerLogicMs * 0.9 + workerMs * 0.1;
                        DiagAvgTickLogicMs = _diagWorkerLogicMs;

                        try
                        {
                            if (DXGame.IsIADeterministic && _mUpdatePhysics != null
                                && __instance != null && !__instance.Disposing
                                && !LockstepClock.LoadingLevel && !LockstepClock.PausedBySession
                                && DXScene.Current != null && DXScene.Current.RootObject is DXIsometricGridObject)
                            {
                                double tPhysStart = System.Diagnostics.Stopwatch.GetTimestamp() * swMs;
                                _asyncPhysicsChained = true;
                                LockstepClock.AllowPhysicsThisFrame = true;
                                _mUpdatePhysics.Invoke(__instance, null);
                                LockstepClock.AllowPhysicsThisFrame = false;
                                double pMs = System.Diagnostics.Stopwatch.GetTimestamp() * swMs - tPhysStart;
                                if (pMs > 0.2)
                                {
                                    DiagAvgPhysicsMs = DiagAvgPhysicsMs <= 0.0 ? pMs : DiagAvgPhysicsMs * 0.9 + pMs * 0.1;
                                    DiagPhysStepWindowCount++;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            ModLogger.Warn($"[LockstepClock] Async UpdatePhysics continuation error: {ex}");
                        }
                        finally
                        {
                            LockstepClock.AllowPhysicsThisFrame = false;
                            LockstepClock.LogicTickActive = false;
                            LockstepClock.LogicThreadId = 0;
                            Volatile.Write(ref _lastAsyncWorkerWorkTicks, System.Diagnostics.Stopwatch.GetTimestamp() - launchTs);
                        }
                    }, System.Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously);
                    _fTaskLogic.SetValue(__instance, cont);
                }
                return;
            }

            _mWaitForGameLogic?.Invoke(__instance, null);
            LockstepClock.LogicTickActive = false;
            LockstepClock.LogicThreadId = 0;
            LockstepClock.InDeterministicContext = false;
        }

        [HarmonyPatch(typeof(DXGame), "WaitForGameLogic")]
        [HarmonyPrefix]
        public static void WaitForGameLogic_Prefix(DXGame __instance)
        {
            if (_asyncTickInFlight && !_inFinalizeAsyncTick)
                _asyncWaitStartTs = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_dedicatedAsyncActive && !_inFinalizeAsyncTick)
            {
                if (!WaitForDedicatedSimWorkerWithWatchdog(__instance, "WaitForGameLogic_Prefix"))
                {
                    try { _dedicatedTcs?.TrySetResult(null); } catch { }
                    _dedicatedPendingGame = null;
                    _dedicatedTcs = null;
                }
                _fTaskLogic?.SetValue(__instance, null);
            }
        }

        [HarmonyPatch(typeof(DXGame), "WaitForGameLogic")]
        [HarmonyPostfix]
        public static void WaitForGameLogic_Postfix(DXGame __instance)
        {
            if (!_asyncTickInFlight || _inFinalizeAsyncTick) return;
            _inFinalizeAsyncTick = true;
            try
            {
                bool didChainedPhysics = _asyncPhysicsChained;
                bool didAsyncPhysStep = _asyncPhysicsStepped;
                bool wasDedicatedWorker = _dedicatedAsyncActive;
                _asyncTickInFlight = false;
                _dedicatedAsyncActive = false;
                _asyncPhysicsChained = false;
                _asyncPhysicsStepped = false;
                double swFreqMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                double waitMs = _asyncWaitStartTs > 0
                    ? (System.Diagnostics.Stopwatch.GetTimestamp() - _asyncWaitStartTs) * swFreqMs
                    : 0.0;
                _asyncWaitStartTs = 0;
                _diagAsyncWaitMs = _diagAsyncWaitMs <= 0.0 ? waitMs : _diagAsyncWaitMs * 0.9 + waitMs * 0.1;

                LockstepClock.LogicTickActive = false;
                LockstepClock.LogicThreadId = 0;
                LockstepClock.InDeterministicContext = false;

                if (__instance == null || __instance.Disposing || !LockstepClock.IsDeterministicModeActive
                    || LockstepClock.LoadingLevel || DXScene.Current == null || !(DXScene.Current.RootObject is DXIsometricGridObject))
                {
                    ClearDeferredAsyncPostMethods();
                    return;
                }

                long mainFinalizeStartTs = System.Diagnostics.Stopwatch.GetTimestamp();

                // Transfer worker-queued callbacks into their respective DXPostMethodManager queues BEFORE
                // any fallback unchained UpdatePhysics() and BEFORE ExecuteAll() drains them:
                // 1) Pre-tick FlushDueTurnCommands callbacks already sit at the head of each queue, so
                //    command-time component attaches (e.g. Upgrade/Repair/Train b__40_1) ALWAYS execute
                //    ahead of worker-time detaches (b__40_0), preventing FIFO inversion crashes.
                // 2) Preserves exact OnFinishFrame -> OnSafeLogicAndDrawing -> OnStartFrame ordering so
                //    async overlapped ticks settle identically to multi-tick sync catchup ticks.
                DrainDeferredAsyncPostMethodsToEngine(__instance);
                if (!didChainedPhysics)
                    LockstepClock.FinalizeStepDeterministicGameTime(__instance);

                if (!didChainedPhysics && DXGame.IsIADeterministic && _mUpdatePhysics != null)
                {
                    double tPhysStart = System.Diagnostics.Stopwatch.GetTimestamp() * swFreqMs;
                    EnterNonDrawingLogicContext();
                    try
                    {
                        LockstepClock.AllowPhysicsThisFrame = true;
                        _mUpdatePhysics.Invoke(__instance, null);
                    }
                    finally
                    {
                        LockstepClock.AllowPhysicsThisFrame = false;
                        ExitNonDrawingLogicContext();
                    }
                    double pMs = System.Diagnostics.Stopwatch.GetTimestamp() * swFreqMs - tPhysStart;
                    if (pMs > 0.2)
                    {
                        DiagAvgPhysicsMs = DiagAvgPhysicsMs <= 0.0 ? pMs : DiagAvgPhysicsMs * 0.9 + pMs * 0.1;
                        DiagPhysStepWindowCount++;
                    }
                }

                if (didAsyncPhysStep)
                {
                    RenderVisualInterpolationPatch.OnPhysicsStepCompleted();
                    CSpritePullIsolationPatch.RunDeterministicPullUpdates(__instance);
                }

                {
                    long tDrainStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    bool prevRendering = __instance.RenderingFrame;
                    bool prevDet = LockstepClock.InDeterministicContext;
                    __instance.RenderingFrame = false;
                    LockstepClock.InDeterministicContext = false;
                    try
                    {
                        // Flush nested/queued post-methods deterministically BEFORE StateChecksum so
                        // async ticks settle at the exact same tick boundary as sync catchup ticks.
                        __instance.PostMethods_OnFinishFrame?.ExecuteAll();
                        __instance.PostMethods_OnSafeLogicAndDrawing?.ExecuteAll();
                        __instance.PostMethods_OnStartFrame?.ExecuteAll();
                    }
                    finally
                    {
                        LockstepClock.InDeterministicContext = prevDet;
                        __instance.RenderingFrame = prevRendering;
                    }
                    DiagTickPostDrainTicks += System.Diagnostics.Stopwatch.GetTimestamp() - tDrainStart;
                }

                if (Sync.CoopSessionManager.IsInSyncedLevel)
                {
                    long tHashStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    Sync.CoopSessionManager.OnSimulationTickCompleted(__instance.IAIterationInt);
                    DiagTickHashTicks += System.Diagnostics.Stopwatch.GetTimestamp() - tHashStart;
                }
                if (Testing.RingBench.IsActive)
                    Testing.RingBench.OnSimulationTick(__instance.IAIterationInt);
                if (!wasDedicatedWorker)
                    UI.AllyOverlayRenderer.PublishUnitFactionRingCandidates(__instance);
                long workerTicks = Volatile.Read(ref _lastAsyncWorkerWorkTicks);
                Volatile.Write(ref _lastAsyncWorkerWorkTicks, 0L);
                long mainFinalizeTicks = System.Diagnostics.Stopwatch.GetTimestamp() - mainFinalizeStartTs;
                RecordCompletedTickPerf((workerTicks + mainFinalizeTicks) * swFreqMs);

                RenderVisualInterpolationPatch.OnLogicTickCompleted(1);

                DiagTickWindowCount++;
                if (DiagTickWindowCount >= 60)
                    LogPerfWindow(__instance, 1);
            }
            finally
            {
                _inFinalizeAsyncTick = false;
            }
        }

        // 4. Suppress the engine's background GameTime/physics threads while deterministic:
        //    they advance GameTime by real frame time and would destroy fixed-step reproducibility.
        //    UpdatePhysics() is still called synchronously from SetCamera when IsIADeterministic.
        [HarmonyPatch(typeof(DXGame), "LoadPhysics")]
        [HarmonyPrefix]
        public static bool LoadPhysics_Prefix() => !LockstepClock.IsDeterministicModeActive;

        [HarmonyPatch(typeof(DXGame), "LoadPhysicsOld")]
        [HarmonyPrefix]
        public static bool LoadPhysicsOld_Prefix() => !LockstepClock.IsDeterministicModeActive;

        // Mark the physics section so DXRandom.Global draws from physics callbacks use a stream that
        // render-phase draws cannot perturb, and so DeterministicTaskPatch only serializes the two
        // position-affecting For-loops (not scene culling / texture baking / level tables).
        [HarmonyPatch(typeof(DXGame), "UpdatePhysics")]
        [HarmonyPrefix]
        public static bool UpdatePhysics_Enter(out uint __state)
        {
            __state = 0;
            if (!LockstepClock.IsDeterministicModeActive) return true;
            // While an async simulation tick is in flight on DedicatedSimWorker (or fallback Task),
            // MainThread (e.g. DXGame.SetCamera()) must never race on AllowPhysicsThisFrame.
            if (_asyncTickInFlight
                && LockstepClock.MainThreadId != 0
                && Thread.CurrentThread.ManagedThreadId == LockstepClock.MainThreadId)
            {
                return false;
            }
            if (!LockstepClock.AllowPhysicsThisFrame || LockstepClock.LoadingLevel || LockstepClock.PausedBySession)
                return false;

            PrecomputedPerceptionManager.EndWatchWindow();
            LockstepClock.EnsureHeteroMxcsrOnCurrentThread();
            __state = DXPhysicWorld.NUpdates;
            LockstepClock.AllowPhysicsThisFrame = false;
            LockstepClock.PhysicsThreadId = Thread.CurrentThread.ManagedThreadId;
            LockstepClock.InPhysicsContext = true;
            LockstepClock.InPhysicsStep = true;
            LockstepClock.InPhysicsReadback = false;
            LockstepClock.MergedPhysicsReadbackHandled = false;
            LockstepClock._physPullWorkerCount = 0;
            LockstepClock._physPullLevel = null;
            return true;
        }

        [HarmonyPatch(typeof(DXGame), "OnFinishPhysics")]
        [HarmonyPostfix]
        public static void OnFinishPhysics_Postfix()
        {
            if (LockstepClock.InPhysicsStep)
                LockstepClock.InPhysicsReadback = true;
            if (Testing.TestHarnessConfig.TraceTickEnabled && LockstepClock.InPhysicsStep)
                Testing.TickBisectionTracer.TracePhase(DXGame.Current != null ? DXGame.Current.IAIterationInt : 0, "PostStep");
        }

        [HarmonyPatch(typeof(DXGame), "UpdatePhysics")]
        [HarmonyPostfix]
        public static void UpdatePhysics_Exit(uint __state)
        {
            bool didStep = LockstepClock.InPhysicsStep;
            bool mergedHandled = LockstepClock.MergedPhysicsReadbackHandled;
            LockstepClock.InPhysicsContext = false;
            LockstepClock.PhysicsThreadId = 0;
            LockstepClock.InPhysicsStep = false;
            LockstepClock.InPhysicsReadback = false;
            LockstepClock.MergedPhysicsReadbackHandled = false;

            if (LockstepClock.IsDeterministicModeActive)
            {
                DXPhysicWorld.TimeLastBodyPosition = DXPhysicWorld.TimeBodyPosition;
                if (didStep && DXPhysicWorld.NUpdates != __state && !LockstepClock.LoadingLevel)
                {
                    if (!mergedHandled)
                        LockstepClock.QuantizePhysicsBodiesPostStep();
                    Testing.TickBisectionTracer.TracePhase(DXGame.Current != null ? DXGame.Current.IAIterationInt : 0, "PostPhys");
                    RenderVisualInterpolationPatch.PublishSnapshot();
                    if (_asyncTickInFlight)
                    {
                        _asyncPhysicsStepped = true;
                    }
                    else
                    {
                        RenderVisualInterpolationPatch.OnPhysicsStepCompleted();
                        CSpritePullIsolationPatch.RunDeterministicPullUpdates(DXGame.Current);
                    }
                }
            }
        }

        // Prevent DXEntity.UpdateSceneObjectParallel from mutating authoritative Entity.Position and
        // triggering DXWorldGrid.SetNewCellFor; when inside RenderVisualInterpolationPatch's scene pass,
        // return the thread's already-projected visual position so DXEntity.Position = InterpolatedPosition
        // becomes a zero-work no-op.
        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.InterpolatedPosition), MethodType.Getter)]
        [HarmonyPrefix]
        public static bool InterpolatedPosition_Prefix(DXPhysicBody __instance, ref PointF __result)
        {
            if (!LockstepClock.IsDeterministicModeActive) return true;
            if (RenderVisualInterpolationPatch.TryGetProjectedEntityPos(__instance?.GameEntity, out PointF visualPos))
            {
                __result = visualPos;
                return false;
            }
            __result = __instance.PositionComputed;
            return false;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        private static long _lastSimFrameThrottleTs;
        private static long _lastSimJankSpikeTs;
        private static long _lastRealStartFrameWallTs;
        private static long _lastBackgroundPumpWallTs;
        private static System.Windows.Forms.Timer _backgroundSessionPumpTimer;
        private static bool _inHeadlessBackgroundPump;
        private static bool _backgroundPumpActiveLogged;

        private static void EnsureBackgroundSessionPumpInstalled()
        {
            if (_backgroundSessionPumpTimer != null) return;
            try
            {
                _backgroundSessionPumpTimer = new System.Windows.Forms.Timer { Interval = 16 };
                _backgroundSessionPumpTimer.Tick += OnBackgroundSessionPumpTimerTick;
                _backgroundSessionPumpTimer.Start();
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[BackgroundPump] Could not start WinForms session timer: {ex.Message}");
            }
        }

        private static void OnBackgroundSessionPumpTimerTick(object sender, EventArgs e)
        {
            var game = DXGame.Current;
            if (game == null || game.Disposing)
            {
                if (game != null && game.Disposing && _backgroundSessionPumpTimer != null)
                {
                    _backgroundSessionPumpTimer.Stop();
                }
                return;
            }

            if (_inHeadlessBackgroundPump || game.RenderingFrame)
                return;
            if (LockstepClock.MainThreadId == 0 || Thread.CurrentThread.ManagedThreadId != LockstepClock.MainThreadId)
                return;
            if (!Sync.CoopSessionManager.IsSessionActive
                && !Testing.DeterministicReplayVerifier.IsRunning
                && !Testing.TestHarnessConfig.ControlEnabled)
            {
                _backgroundPumpActiveLogged = false;
                return;
            }

            IntPtr hwnd = DXPlatform.Current != null ? DXPlatform.Current.WindowHandle : IntPtr.Zero;
            bool isMinimized = (hwnd != IntPtr.Zero && IsIconic(hwnd)) || !game.Visible;
            bool isUnfocusedExclFullscreen = DXScreenParameters_FullScreen.Current != null && !game.Focused;

            long nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
            double sinceRealFrameMs = _lastRealStartFrameWallTs > 0L
                ? (nowTs - _lastRealStartFrameWallTs) * _swTickToMs
                : 0.0;
            long lastStepTs = Math.Max(_lastRealStartFrameWallTs, _lastBackgroundPumpWallTs);
            double sinceLastStepMs = lastStepTs > 0L ? (nowTs - lastStepTs) * _swTickToMs : 999.0;

            int minFrameMs = Testing.TestHarnessConfig.SimMinFrameMs;
            int jankSpikeMs = Testing.TestHarnessConfig.SimJankSpikeMs;
            double targetIntervalMs = minFrameMs > 0 ? Math.Max(20.0, minFrameMs) : 20.0;

            bool renderSuspended = isMinimized || isUnfocusedExclFullscreen;
            bool extremeDriverBgCap = !renderSuspended
                && !game.Focused
                && minFrameMs <= 0
                && jankSpikeMs <= 0
                && sinceRealFrameMs >= 95.0;

            if (!renderSuspended && !extremeDriverBgCap)
            {
                if (_backgroundPumpActiveLogged)
                {
                    _backgroundPumpActiveLogged = false;
                    ModLogger.Info("[BackgroundPump] Foreground/normal render loop resumed.");
                }
                return;
            }

            if (sinceRealFrameMs < 20.0 || sinceLastStepMs < targetIntervalMs)
                return;

            if (!_backgroundPumpActiveLogged)
            {
                _backgroundPumpActiveLogged = true;
                ModLogger.Info($"[BackgroundPump] Render loop suspended or throttled (minimized={isMinimized}, exclFsUnfocused={isUnfocusedExclFullscreen}, gapMs={sinceRealFrameMs:F0}); pumping headless co-op ticks.");
            }

            _lastBackgroundPumpWallTs = nowTs;
            RunHeadlessBackgroundPumpStep(game);
        }

        private static void RunHeadlessBackgroundPumpStep(DXGame game)
        {
            _inHeadlessBackgroundPump = true;
            try
            {
                FlushPendingAsyncTick(game);

                Testing.TestHarnessConfig.Initialize();
                Testing.DeterministicReplayVerifier.OnRenderFrame();
                Testing.ControlServer.Tick();
                Sync.PauseSyncController.Tick();
                Sync.CoopSessionManager.OnFrameTick();

                if (LockstepClock.IsDeterministicModeActive
                    && !LockstepClock.LoadingLevel
                    && !Core.GameBridge.IsGameLoading()
                    && DXScene.Current != null
                    && DXScene.Current.RootObject is DXIsometricGridObject)
                {
                    game.PostMethods_OnStartFrame?.ExecuteAll();
                    // Foreground OnStartFrame invokes ZXLevelState.#=zgW9mPqUC4s5b() before UpdateGameLogic;
                    // invoke it here too so resource stats/caps stay synced during throttled background pumping.
                    Core.GameBridge.RecalcLevelStateResources();
                    _mUpdateGameLogic?.Invoke(game, null);
                    FinishFrame_FlushAsyncTick(game);
                    game.PostMethods_OnFinishFrame?.ExecuteAll();
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[BackgroundPump] Headless step error: {ex.Message}");
            }
            finally
            {
                _inHeadlessBackgroundPump = false;
            }
        }

        // Remember which thread runs the frame loop; DXRandomCtorPatch uses it to keep the
        // level-loading worker's seed sequence synced while the UI thread stays off that counter.
        // Accumulate wall-clock dtMs FIRST, then flush any completed async tick so OnPhysicsStepCompleted
        // preserves exact overshoot without jumping frame 1 of the next physics interval.
        [HarmonyPatch(typeof(DXGame), "StartFrame")]
        [HarmonyPrefix]
        public static void StartFrame_CaptureMainThread()
        {
            if (LockstepClock.MainThreadId == 0) LockstepClock.CaptureMainThread();
            if (!_inHeadlessBackgroundPump)
            {
                _lastRealStartFrameWallTs = System.Diagnostics.Stopwatch.GetTimestamp();
                EnsureBackgroundSessionPumpInstalled();
                if (Testing.RingBench.IsActive)
                    Testing.RingBench.RecordFrameWallTick();
            }

            int minFrameMs = Testing.TestHarnessConfig.SimMinFrameMs;
            int jankSpikeMs = Testing.TestHarnessConfig.SimJankSpikeMs;
            if ((minFrameMs > 0 || jankSpikeMs > 0)
                && (Sync.CoopSessionManager.IsInSyncedLevel || Testing.DeterministicReplayVerifier.IsRunning)
                && !LockstepClock.LoadingLevel)
            {
                double swToMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                long nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
                if (jankSpikeMs > 0)
                {
                    if (_lastSimJankSpikeTs == 0)
                    {
                        _lastSimJankSpikeTs = nowTs;
                    }
                    else if ((nowTs - _lastSimJankSpikeTs) * swToMs >= Testing.TestHarnessConfig.SimJankIntervalMs)
                    {
                        Thread.Sleep(Math.Min(jankSpikeMs, 500));
                        nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
                        _lastSimJankSpikeTs = nowTs;
                    }
                }
                if (minFrameMs > 0)
                {
                    if (_lastSimFrameThrottleTs > 0)
                    {
                        double elapsedMs = (nowTs - _lastSimFrameThrottleTs) * swToMs;
                        int waitMs = (int)(minFrameMs - elapsedMs);
                        if (waitMs > 0 && waitMs <= 250)
                            Thread.Sleep(waitMs);
                    }
                    _lastSimFrameThrottleTs = System.Diagnostics.Stopwatch.GetTimestamp();
                }
            }

            RenderVisualInterpolationPatch.UpdateFrameAlpha();
            FlushPendingAsyncTick(DXGame.Current);
        }

        // RenderFrame() runs in parallel with DedicatedSimWorker, but FinishFrame() immediately runs
        // DXSystem.OnFinishFrame() and ProcessInputEvents(false) (mouse clicks/moves/hotkeys, command UI
        // CanExecute/IsVisible, Structure diagonal/EntitiesOfType checks, OCellAreaCursor). Flush any in-flight
        // async tick BEFORE FinishFrame touches simulation collections, FactionContextManager, or templates.
        private static void LogFramePacerTransitionIfNeeded(in FramePacerPlan plan, double recentTps, double estTickMs)
        {
            if (plan.Mode == _lastLoggedPacerMode && plan.Cadence == _lastLoggedPacerCadence)
                return;
            _lastLoggedPacerMode = plan.Mode;
            _lastLoggedPacerCadence = plan.Cadence;
            ModLogger.Info($"[FramePacer] mode={plan.Mode} cadence={plan.Cadence} maxTicks={plan.MaxTicksThisFrame} targetMs={plan.TargetFrameMs:F1} tps={recentTps:F1} renderAvg={DiagAvgPureRenderMs:F1}ms tickEst={estTickMs:F1}ms needExtra={plan.NeededExtraPerFrame:F2}");
        }

        internal static int ComputeOneXRenderDecoupleMaxTicks(double estSingleTickMs, double pureRenderAvgMs)
        {
            if (estSingleTickMs >= DynamicFramePacer.CpuExitLimitMs || pureRenderAvgMs < DynamicFramePacer.RenderEnterMs)
                return 1;
            int maxFeasible = DynamicFramePacer.ComputeMaxFeasibleTotalTicks(pureRenderAvgMs, estSingleTickMs);
            if (maxFeasible >= 3 && pureRenderAvgMs >= 46.0)
                return 3;
            return Math.Min(2, maxFeasible);
        }

        internal static double ComputeCatchupFrameBudgetMs(
            double gameSpeed,
            double estSingleTickMs,
            bool isClientCatchingUp)
        {
            return ComputeCatchupFrameBudgetMs(gameSpeed, estSingleTickMs, isClientCatchingUp, pureRenderElapsedMs: 0.0);
        }

        internal static double ComputeCatchupFrameBudgetMs(
            double gameSpeed,
            double estSingleTickMs,
            bool isClientCatchingUp,
            double pureRenderElapsedMs)
        {
            // Legacy stateless overload preserved for diagnostics/tests: matches TpsPriority framing
            // capped to 120ms when CPU still has headroom (<29.5ms/t) and render is >=40ms.
            if (gameSpeed > 1.05)
                return Math.Min(120.0, 28.0 * Math.Min(5.0, gameSpeed));

            double baseBudget = isClientCatchingUp
                ? 76.0
                : (estSingleTickMs >= 26.0 ? 52.0 : 62.0);

            if (estSingleTickMs >= DynamicFramePacer.CpuExitLimitMs || pureRenderElapsedMs < 40.0)
                return baseBudget;

            double simAllowanceMs = estSingleTickMs < 22.0 ? 44.0 : 30.0;
            return Math.Min(DynamicFramePacer.MaxFrameCeilingMs, Math.Max(baseBudget, pureRenderElapsedMs + simAllowanceMs));
        }

        private static int RunBoundedPostRenderCatchupTicks(
            DXGame game,
            int requestedExtraTicks,
            double frameEntryMs,
            double pureRenderElapsedMs,
            in FramePacerPlan pacerPlan,
            out bool wasClientCatchingUp)
        {
            wasClientCatchingUp = false;
            if (requestedExtraTicks <= 0 || game == null || game.Disposing) return 0;
            if (!LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel || LockstepClock.PausedBySession || game.Paused)
            {
                LockstepClock.RefundHostRealTimeTicks(game.GameSpeed, requestedExtraTicks);
                return 0;
            }
            if (DXScene.Current == null || !(DXScene.Current.RootObject is DXIsometricGridObject))
            {
                LockstepClock.RefundHostRealTimeTicks(game.GameSpeed, requestedExtraTicks);
                return 0;
            }

            EnsureFastLogicLambdaCompiled();
            if (_fastRunLogicLambda == null && _mUpdateGameLogic == null)
            {
                LockstepClock.RefundHostRealTimeTicks(game.GameSpeed, requestedExtraTicks);
                return 0;
            }

            bool inCoop = Sync.CoopSessionManager.IsInSyncedLevel;
            bool isHost = inCoop && Sync.CoopSessionManager.Transport != null && Sync.CoopSessionManager.Transport.IsHost;
            double swFreqMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            double estSingleTickMs = Math.Max(4.0, DiagAvgTickLogicMs + DiagAvgPhysicsMs * 0.4);

            // Preserve camera/UI smoothness while allowing multi-tick catchup across Client lag,
            // TpsPriority render-bound frames, and fast-forward speeds. When CPU MSPT is already near
            // or past 29.5ms at 1x, avoid chaining extra synchronous MainThread ticks that halve FPS.
            bool clientCatchingUp = !isHost && inCoop && LockstepClock.TickGate is TurnInputTickGate cGate
                && (cGate.ReadyThrough - game.IAIterationInt - Sync.CoopSessionManager.InputDelayTicks) >= 4;
            wasClientCatchingUp = clientCatchingUp;
            double maxFrameTotalMs = DynamicFramePacer.ComputeFrameBudgetMs(
                game.GameSpeed,
                estSingleTickMs,
                clientCatchingUp,
                pureRenderElapsedMs,
                in pacerPlan);
            // In TpsPriority expansion mode, do not discount estSingleTickMs so a late 12Hz physics tick
            // cannot silently overshoot the uniform target or the 120ms responsiveness ceiling.
            double tickCostEstimate = (game.GameSpeed <= 1.05 && pacerPlan.Mode == FramePacerMode.TpsPriority && pureRenderElapsedMs >= 33.0)
                ? estSingleTickMs
                : (estSingleTickMs * 0.85);

            int extraRan = 0;
            for (int step = 0; step < requestedExtraTicks; step++)
            {
                if (LockstepClock.PausedBySession || game.Paused || Core.GameBridge.IsLevelEnded())
                    break;

                double elapsedMs = frameEntryMs > 0.0
                    ? (System.Diagnostics.Stopwatch.GetTimestamp() * swFreqMs - frameEntryMs)
                    : 0.0;
                if (elapsedMs + tickCostEstimate > maxFrameTotalMs)
                    break;

                int nextTick = game.IAIterationInt;
                if (inCoop)
                    Sync.CoopSessionManager.OnSimulationTickStarting(nextTick);

                if (LockstepClock.TickGate != null && !LockstepClock.TickGate.IsTickReady(nextTick))
                {
                    if (!isHost)
                        LastClientNetGateBlockTs = System.Diagnostics.Stopwatch.GetTimestamp();
                    break;
                }

                long tSyncTickStart = System.Diagnostics.Stopwatch.GetTimestamp();
                if (!ExecuteSingleSyncMainThreadTick(game, inCoop, nextTick, tSyncTickStart, 1 + extraRan + 1, ref extraRan))
                    break;
            }

            if (extraRan > 0)
            {
                DiagLastRanTicks = 1 + extraRan;
                RenderVisualInterpolationPatch.OnLogicTickCompleted(extraRan);
            }

            int unrun = requestedExtraTicks - extraRan;
            if (unrun > 0 && !LockstepClock.PausedBySession)
                LockstepClock.RefundHostRealTimeTicks(game.GameSpeed, unrun);
            return extraRan;
        }

        private static void WaitForUniformFramePace(double waitMs)
        {
            if (waitMs <= 0.5) return;
            double swFreqMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            double startMs = System.Diagnostics.Stopwatch.GetTimestamp() * swFreqMs;
            double targetEndMs = startMs + Math.Min(DynamicFramePacer.MaxPaceWaitMs, waitMs);

            // Coarse Sleep(1) only when remaining time safely clears observed Windows timer granularity,
            // avoiding 15.6ms overshoot on default-timer systems while keeping CPU usage near 0%.
            while (true)
            {
                double nowMs = System.Diagnostics.Stopwatch.GetTimestamp() * swFreqMs;
                double rem = targetEndMs - nowMs;
                if (rem <= 0.0) return;

                if (rem > _paceSleepGranularityMs + 1.0)
                {
                    Thread.Sleep(1);
                    double afterMs = System.Diagnostics.Stopwatch.GetTimestamp() * swFreqMs;
                    double sleptMs = afterMs - nowMs;
                    if (sleptMs > 3.0)
                        _paceSleepGranularityMs = Math.Min(16.0, Math.Max(_paceSleepGranularityMs, sleptMs));
                    continue;
                }

                // Short bounded tail (<= 3ms) for tight frame-time uniformity; skip spinning if timer is coarse.
                if (rem <= 2.5)
                {
                    while ((System.Diagnostics.Stopwatch.GetTimestamp() * swFreqMs) < targetEndMs)
                        Thread.SpinWait(16);
                }
                return;
            }
        }

        [HarmonyPatch(typeof(DXGame), "FinishFrame")]
        [HarmonyPrefix]
        public static void FinishFrame_FlushAsyncTick(DXGame __instance)
        {
            if (LockstepClock.MainThreadId != 0
                && Thread.CurrentThread.ManagedThreadId == LockstepClock.MainThreadId)
            {
                // Measure pure MainThread render duration BEFORE FlushPendingAsyncTick blocks on
                // DedicatedSimWorker, so CPU simulation waits or prior catchup ticks never masquerade
                // as slow GPU/render frames or cause positive-feedback stickiness in DiagAvgPureRenderMs.
                double entryMs = _asyncFrameEntryMs;
                double swFreqMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                double pureRenderElapsedMs = 0.0;
                if (_asyncTickInFlight && entryMs > 0.0)
                {
                    pureRenderElapsedMs = Math.Max(0.0, System.Diagnostics.Stopwatch.GetTimestamp() * swFreqMs - entryMs);
                    _diagLastPureRenderMs = pureRenderElapsedMs;
                    double clampedRender = pureRenderElapsedMs > 250.0 ? 250.0 : pureRenderElapsedMs;
                    DiagAvgPureRenderMs = DiagAvgPureRenderMs <= 0.0
                        ? clampedRender
                        : DiagAvgPureRenderMs * 0.85 + clampedRender * 0.15;
                }

                if (_asyncTickInFlight && !_inFinalizeAsyncTick)
                    FlushPendingAsyncTick(__instance);

                int extra = _pendingPostRenderCatchupTicks;
                FramePacerPlan activePlan = _activeFramePacerPlan;
                if (extra > 0 && !_asyncTickInFlight && !_inFinalizeAsyncTick)
                {
                    _pendingPostRenderCatchupTicks = 0;
                    _asyncFrameEntryMs = 0.0;
                    int extraRan = RunBoundedPostRenderCatchupTicks(__instance, extra, entryMs, pureRenderElapsedMs, in activePlan, out bool clientCatchingUp);

                    if (!Testing.TestHarnessConfig.HeadlessNoRender && entryMs > 0.0 && activePlan.ShouldPaceSleep)
                    {
                        double totalElapsedMs = System.Diagnostics.Stopwatch.GetTimestamp() * swFreqMs - entryMs;
                        double waitMs = DynamicFramePacer.ComputeUniformPaceWaitMs(
                            in activePlan,
                            totalTicksRan: 1 + extraRan,
                            pureRenderElapsedMs,
                            totalElapsedMs,
                            clientCatchingUp);
                        if (waitMs > 0.5)
                            WaitForUniformFramePace(waitMs);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Isolates visual scene interpolation, resync snap smoothing, and visual GameTime
    /// from deterministic simulation state across the entire DXGame.SetCamera scene-update pass
    /// (covering CSprite, CSelectable, CShadow, custom components, and isometric Z-sorting).
    /// </summary>
    public static class RenderVisualInterpolationPatch
    {
        public struct RestoreState
        {
            public DXEntity Entity;
            public PointF OrigPos;
        }

        private struct VisualSnapEntry
        {
            public float OffsetX;
            public float OffsetY;
            public long StartTimestamp;
        }

        private struct VisualInterpItem
        {
            public DXEntity Entity;
            public PointF LastPos;
            public PointF CurPos;
        }

        private const int InitialInterpBufferCap = 4096;
        private static VisualInterpItem[][] _interpBuffers =
        {
            new VisualInterpItem[InitialInterpBufferCap],
            new VisualInterpItem[InitialInterpBufferCap]
        };
        private static readonly int[] _interpCounts = new int[2];
        private static int _activeReadInterpIdx;
        [ThreadStatic] private static HashSet<ulong> _projectedSnapEntityIds;

        private const double VisualSnapExpireMs = 600.0;
        private const double VisualSnapTauMs = 180.0;
        private const float MaxVisualSnapOffsetCells = 8.0f;

        private static readonly double _swToMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        private static long _lastStartFrameWallTs;
        private static double _accumPhysicsElapsedMs;
        private static double _accumLogicElapsedMs;
        private static double _visualGameTimeRemainderMs;
        private static volatile bool _hasPhysicsStep;
        private static volatile float _frameInterpAlpha = -1f;

        private static readonly ConcurrentDictionary<ulong, VisualSnapEntry> _visualSnapOffsets =
            new ConcurrentDictionary<ulong, VisualSnapEntry>();
        private static readonly List<ulong> _staleVisualSnapIds = new List<ulong>();
        private static volatile bool _hasVisualSnapOffsets;

        private static long _currentFrameTimestamp;

        private static bool _posAccessorsCompiled;
        private static Func<DXEntity, PointF> _fastGetRawPos;
        private static Action<DXEntity, PointF> _fastSetRawPos;

        private sealed class MeterVisualPosCache
        {
            public int Epoch;
            public int FrameId;
            public PointF WorldPos;
        }

        private static readonly object _meterAccessorsLock = new object();
        private static volatile bool _meterAccessorsCompiled;
        private static Func<object, DXObject> _fastGetLifeMeter;
        private static Action<DXObject, object> _fastSetTagInternal;
        private static Func<bool> _fastIsShowAllMeters;
        private static Func<DXEntity> _fastGetMouseEntity;
        private static int _meterCacheEpoch = 1;

        internal static float CurrentFrameAlpha => _frameInterpAlpha;

        internal static bool TryGetInterpPair(DXEntity ent, out PointF lastPos, out PointF curPos)
        {
            if (ent != null)
            {
                int readIdx = Volatile.Read(ref _activeReadInterpIdx);
                int count = Volatile.Read(ref _interpCounts[readIdx]);
                VisualInterpItem[] snapBuf = Volatile.Read(ref _interpBuffers[readIdx]);
                if (snapBuf != null && count > 0)
                {
                    int safeCount = Math.Min(count, snapBuf.Length);
                    for (int i = 0; i < safeCount; i++)
                    {
                        if (object.ReferenceEquals(snapBuf[i].Entity, ent))
                        {
                            lastPos = snapBuf[i].LastPos;
                            curPos = snapBuf[i].CurPos;
                            return true;
                        }
                    }
                }
            }
            lastPos = default;
            curPos = default;
            return false;
        }

        private static volatile bool _inSetCamera;
        private static volatile bool _inVisualSceneUpdate;
        private static bool _ringsUpdatedThisCameraPass;
        private static long _setCameraStartTs;
        private static double _savedAuthGameTime;
        private static bool _hasSavedVisualGameTime;
        private static readonly List<RestoreState> _projectedRestoreList = new List<RestoreState>(2048);

        internal static bool InSetCamera => _inSetCamera;

        internal static void BeginSetCamera()
        {
            _inSetCamera = true;
            _ringsUpdatedThisCameraPass = false;
            if (Testing.RingBench.IsActive)
                _setCameraStartTs = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        internal static void EndSetCamera(DXGame game)
        {
            _inSetCamera = false;
            ExitVisualSceneUpdate(game);
            if (!_ringsUpdatedThisCameraPass && UI.AllyOverlayRenderer.RingMode == UI.UnitRingUpdateMode.Option1)
            {
                _ringsUpdatedThisCameraPass = true;
                UI.AllyOverlayRenderer.OnSetCameraVisualWindow();
            }
            if (Testing.RingBench.IsActive && _setCameraStartTs > 0L)
            {
                Testing.RingBench.RecordSetCameraDuration((System.Diagnostics.Stopwatch.GetTimestamp() - _setCameraStartTs) * _swToMs);
                _setCameraStartTs = 0L;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryGetProjectedEntityPos(DXEntity ent, out PointF pos)
        {
            if (_inVisualSceneUpdate && ent != null && _fastGetRawPos != null)
            {
                pos = _fastGetRawPos(ent);
                return true;
            }
            pos = default;
            return false;
        }

        public static void RecordVisualSnapOffset(ulong entityId, float offsetX, float offsetY, float maxClampCells = MaxVisualSnapOffsetCells)
        {
            if (entityId == 0) return;
            if (maxClampCells < MaxVisualSnapOffsetCells)
                maxClampCells = MaxVisualSnapOffsetCells;
            long nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_visualSnapOffsets.TryGetValue(entityId, out var prev))
            {
                double prevAgeMs = (nowTs - prev.StartTimestamp) * _swToMs;
                if (prevAgeMs > 0.0 && prevAgeMs < VisualSnapExpireMs)
                {
                    float prevDecay = (float)Math.Exp(-prevAgeMs / VisualSnapTauMs);
                    offsetX += prev.OffsetX * prevDecay;
                    offsetY += prev.OffsetY * prevDecay;
                }
            }

            float magSq = offsetX * offsetX + offsetY * offsetY;
            if (magSq < 0.0025f) return;
            if (magSq > maxClampCells * maxClampCells)
            {
                float scale = maxClampCells / (float)Math.Sqrt(magSq);
                offsetX *= scale;
                offsetY *= scale;
            }

            _visualSnapOffsets[entityId] = new VisualSnapEntry
            {
                OffsetX = offsetX,
                OffsetY = offsetY,
                StartTimestamp = nowTs
            };
            _hasVisualSnapOffsets = true;
        }

        private static void EnsureRawPosAccessors()
        {
            if (_posAccessorsCompiled) return;
            _posAccessorsCompiled = true;
            try
            {
                var fPos = typeof(DXEntity).GetField("_Position", BindingFlags.NonPublic | BindingFlags.Instance);
                if (fPos == null || fPos.FieldType != typeof(PointF))
                {
                    ModLogger.Warn("[RenderInterp] DXEntity._Position field not found; staying discrete.");
                    return;
                }

                var dmGet = new DynamicMethod("TABCoop_GetRawEntityPos", typeof(PointF), new[] { typeof(DXEntity) },
                    typeof(RenderVisualInterpolationPatch).Module, skipVisibility: true);
                var ilG = dmGet.GetILGenerator();
                ilG.Emit(OpCodes.Ldarg_0);
                ilG.Emit(OpCodes.Ldfld, fPos);
                ilG.Emit(OpCodes.Ret);
                _fastGetRawPos = (Func<DXEntity, PointF>)dmGet.CreateDelegate(typeof(Func<DXEntity, PointF>));

                var dmSet = new DynamicMethod("TABCoop_SetRawEntityPos", typeof(void), new[] { typeof(DXEntity), typeof(PointF) },
                    typeof(RenderVisualInterpolationPatch).Module, skipVisibility: true);
                var ilS = dmSet.GetILGenerator();
                ilS.Emit(OpCodes.Ldarg_0);
                ilS.Emit(OpCodes.Ldarg_1);
                ilS.Emit(OpCodes.Stfld, fPos);
                ilS.Emit(OpCodes.Ret);
                _fastSetRawPos = (Action<DXEntity, PointF>)dmSet.CreateDelegate(typeof(Action<DXEntity, PointF>));

                ModLogger.Info("[Perf] Compiled DynamicMethods TABCoop_GetRawEntityPos / SetRawEntityPos.");
            }
            catch (Exception ex)
            {
                _fastGetRawPos = null;
                _fastSetRawPos = null;
                ModLogger.Warn($"[RenderInterp] Failed to compile raw position accessors: {ex.Message}");
            }
        }

        internal static void Reset()
        {
            _hasPhysicsStep = false;
            _accumPhysicsElapsedMs = 0.0;
            _accumLogicElapsedMs = 0.0;
            _visualGameTimeRemainderMs = 0.0;
            _lastStartFrameWallTs = 0;
            _frameInterpAlpha = -1f;
            _hasVisualSnapOffsets = false;
            _visualSnapOffsets.Clear();
            _currentFrameTimestamp = 0;
            _inSetCamera = false;
            _inVisualSceneUpdate = false;
            _hasSavedVisualGameTime = false;
            Interlocked.Increment(ref _meterCacheEpoch);
            Volatile.Write(ref _interpCounts[0], 0);
            Volatile.Write(ref _interpCounts[1], 0);
            Volatile.Write(ref _activeReadInterpIdx, 0);
        }

        internal static void PublishSnapshot()
        {
            if (!LockstepClock.IsDeterministicModeActive
                || Testing.DeterministicReplayVerifier.IsRunning
                || LockstepClock.LoadingLevel
                || DXGame.IsInDesigner)
                return;

            bool physLockTaken = false;
            try
            {
                Monitor.TryEnter(DXPhysicWorld.Sync, ref physLockTaken);
                if (!physLockTaken) return;

                var bodies = DXPhysicWorld.Bodies;
                int writeIdx = 1 - Volatile.Read(ref _activeReadInterpIdx);
                if (bodies == null || bodies.Count == 0)
                {
                    Volatile.Write(ref _interpCounts[writeIdx], 0);
                    Volatile.Write(ref _activeReadInterpIdx, writeIdx);
                    return;
                }

                VisualInterpItem[] buf = _interpBuffers[writeIdx];
                int count = bodies.Count;
                int outCount = 0;

                for (int i = 0; i < count; i++)
                {
                    if (i >= bodies.Count) break;
                    var body = bodies[i];
                    if (body == null || body.Handle == IntPtr.Zero) continue;
                    var ent = body.GameEntity;
                    if (ent == null || ent.Disposed || ent.PhysicalType != DXBodyType.Dynamic) continue;
                    if (ent.SceneObject == null) continue;

                    PointF lastPos = body.LastPositionComputed;
                    PointF curPos = body.PositionComputed;
                    if (lastPos == curPos) continue;

                    if (outCount >= buf.Length)
                    {
                        int nextCap = Math.Max(buf.Length * 2, count);
                        var grown = new VisualInterpItem[nextCap];
                        Array.Copy(buf, grown, outCount);
                        buf = grown;
                        Volatile.Write(ref _interpBuffers[writeIdx], buf);
                    }

                    buf[outCount++] = new VisualInterpItem
                    {
                        Entity = ent,
                        LastPos = lastPos,
                        CurPos = curPos
                    };
                }

                Volatile.Write(ref _interpCounts[writeIdx], outCount);
                Volatile.Write(ref _activeReadInterpIdx, writeIdx);
            }
            finally
            {
                if (physLockTaken)
                    Monitor.Exit(DXPhysicWorld.Sync);
            }
        }

        internal static void OnLogicTickCompleted(int ticksRan)
        {
            if (ticksRan <= 0) return;
            if (ticksRan > 1)
            {
                _accumLogicElapsedMs = 0.0;
            }
            else
            {
                _accumLogicElapsedMs -= LockstepClock.MsPerLogicTick;
                if (_accumLogicElapsedMs < 0.0) _accumLogicElapsedMs = 0.0;
                if (_accumLogicElapsedMs > LockstepClock.MsPerLogicTick * 0.95)
                    _accumLogicElapsedMs = LockstepClock.MsPerLogicTick * 0.95;
            }
            _visualGameTimeRemainderMs = _accumLogicElapsedMs;
        }

        internal static void OnPhysicsStepCompleted()
        {
            if (_hasPhysicsStep)
            {
                _accumPhysicsElapsedMs -= LockstepClock.MsPerPhysicsTick;
                if (_accumPhysicsElapsedMs < 0.0) _accumPhysicsElapsedMs = 0.0;
                if (_accumPhysicsElapsedMs > LockstepClock.MsPerPhysicsTick * 0.95)
                    _accumPhysicsElapsedMs = LockstepClock.MsPerPhysicsTick * 0.95;
            }
            else
            {
                _accumPhysicsElapsedMs = 0.0;
                _hasPhysicsStep = true;
            }

            float a = (float)(_accumPhysicsElapsedMs / LockstepClock.MsPerPhysicsTick);
            _frameInterpAlpha = a < 0f ? 0f : (a > 1f ? 1f : a);
        }

        internal static void UpdateFrameAlpha()
        {
            long nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
            double dtMs = _lastStartFrameWallTs > 0 ? (nowTs - _lastStartFrameWallTs) * _swToMs : 0.0;
            _lastStartFrameWallTs = nowTs;
            _currentFrameTimestamp = nowTs;

            var game = DXGame.Current;

            if (_hasVisualSnapOffsets)
            {
                _staleVisualSnapIds.Clear();
                foreach (var kv in _visualSnapOffsets)
                {
                    if ((nowTs - kv.Value.StartTimestamp) * _swToMs > VisualSnapExpireMs)
                        _staleVisualSnapIds.Add(kv.Key);
                }
                for (int i = 0; i < _staleVisualSnapIds.Count; i++)
                    _visualSnapOffsets.TryRemove(_staleVisualSnapIds[i], out _);
                _hasVisualSnapOffsets = !_visualSnapOffsets.IsEmpty;
            }

            if (!LockstepClock.IsDeterministicModeActive
                || Testing.DeterministicReplayVerifier.IsRunning
                || LockstepClock.LoadingLevel
                || !_hasPhysicsStep
                || DXGame.IsInDesigner
                || game == null
                || game.Disposing
                || DXScene.Current == null
                || !(DXScene.Current.RootObject is DXIsometricGridObject)
                || Core.GameBridge.IsGameLoading())
            {
                _frameInterpAlpha = -1f;
                _visualGameTimeRemainderMs = 0.0;
                return;
            }

            EnsureRawPosAccessors();
            if (_fastGetRawPos == null || _fastSetRawPos == null)
            {
                _frameInterpAlpha = -1f;
                _visualGameTimeRemainderMs = 0.0;
                return;
            }

            if (!LockstepClock.PausedBySession && game != null && !game.Paused && game.GameSpeed > 0.001)
            {
                double clampedDt = dtMs < 0.0 ? 0.0 : (dtMs > 100.0 ? 100.0 : dtMs);
                double scaledDt = clampedDt * game.GameSpeed;

                _accumPhysicsElapsedMs += scaledDt;
                double maxPhysAccum = LockstepClock.MsPerPhysicsTick * 1.35;
                if (_accumPhysicsElapsedMs > maxPhysAccum)
                    _accumPhysicsElapsedMs = maxPhysAccum;

                _accumLogicElapsedMs += scaledDt;
                double maxLogicAccum = LockstepClock.MsPerLogicTick * 1.35;
                if (_accumLogicElapsedMs > maxLogicAccum)
                    _accumLogicElapsedMs = maxLogicAccum;
                _visualGameTimeRemainderMs = Math.Min(LockstepClock.MsPerLogicTick * 0.98, _accumLogicElapsedMs);
            }
            else
            {
                _visualGameTimeRemainderMs = 0.0;
            }

            float a = (float)(_accumPhysicsElapsedMs / LockstepClock.MsPerPhysicsTick);
            _frameInterpAlpha = a < 0f ? 0f : (a > 1f ? 1f : a);
        }

        internal static void EnterVisualSceneUpdate(DXGame game)
        {
            if (!LockstepClock.IsDeterministicModeActive
                || Testing.DeterministicReplayVerifier.IsRunning
                || LockstepClock.LoadingLevel
                || DXGame.IsInDesigner
                || game == null
                || game.Disposing
                || DXScene.Current == null
                || !(DXScene.Current.RootObject is DXIsometricGridObject)
                || Core.GameBridge.IsGameLoading())
                return;

            EnsureRawPosAccessors();
            if (_fastGetRawPos == null || _fastSetRawPos == null) return;

            if (_inVisualSceneUpdate)
                ExitVisualSceneUpdate(game);

            _inVisualSceneUpdate = true;
            _hasSavedVisualGameTime = false;
            if (!LockstepClock.PausedBySession && !game.Paused && game.GameSpeed > 0.001 && _visualGameTimeRemainderMs >= 1.0)
            {
                _savedAuthGameTime = game.GameTime;
                _hasSavedVisualGameTime = true;
                LockstepClock.SetDeterministicGameTime(game, _savedAuthGameTime + _visualGameTimeRemainderMs);
            }

            float alpha = _frameInterpAlpha;
            if (alpha < 0f) return;

            int readIdx = Volatile.Read(ref _activeReadInterpIdx);
            int count = Volatile.Read(ref _interpCounts[readIdx]);
            VisualInterpItem[] snapBuf = Volatile.Read(ref _interpBuffers[readIdx]);
            bool hasSnaps = _hasVisualSnapOffsets;
            if (count <= 0 && !hasSnaps) return;

            _projectedRestoreList.Clear();
            long nowTs = _currentFrameTimestamp;
            HashSet<ulong> seenSnapIds = null;
            if (hasSnaps)
            {
                seenSnapIds = _projectedSnapEntityIds ?? (_projectedSnapEntityIds = new HashSet<ulong>());
                seenSnapIds.Clear();
            }

            if (snapBuf != null && count > 0)
            {
                int safeCount = Math.Min(count, snapBuf.Length);
                for (int i = 0; i < safeCount; i++)
                {
                    VisualInterpItem item = snapBuf[i];
                    var ent = item.Entity;
                    if (ent == null || ent.Disposed || ent.PhysicalType != DXBodyType.Dynamic || ent.SceneObject == null)
                        continue;

                    PointF lastPos = item.LastPos;
                    PointF curPos = item.CurPos;

                    float snapOffX = 0f, snapOffY = 0f;
                    if (hasSnaps && _visualSnapOffsets.TryGetValue(ent.ID, out var snap))
                    {
                        seenSnapIds.Add(ent.ID);
                        double ageMs = (nowTs - snap.StartTimestamp) * _swToMs;
                        if (ageMs < 0.0) ageMs = 0.0;
                        if (ageMs < VisualSnapExpireMs)
                        {
                            float decay = (float)Math.Exp(-ageMs / VisualSnapTauMs);
                            snapOffX = snap.OffsetX * decay;
                            snapOffY = snap.OffsetY * decay;
                        }
                    }

                    if (lastPos == curPos && snapOffX == 0f && snapOffY == 0f)
                        continue;

                    PointF origPos = _fastGetRawPos(ent);
                    float ddx = origPos.X - curPos.X;
                    float ddy = origPos.Y - curPos.Y;
                    if (ddx * ddx + ddy * ddy > 0.01f) continue;

                    PointF basePos = lastPos == curPos
                        ? curPos
                        : new PointF(
                            lastPos.X + (curPos.X - lastPos.X) * alpha,
                            lastPos.Y + (curPos.Y - lastPos.Y) * alpha);
                    PointF interpPos = new PointF(basePos.X + snapOffX, basePos.Y + snapOffY);
                    if (interpPos == origPos) continue;

                    _projectedRestoreList.Add(new RestoreState { Entity = ent, OrigPos = origPos });
                    _fastSetRawPos(ent, interpPos);
                }
            }

            if (hasSnaps)
            {
                foreach (var kv in _visualSnapOffsets)
                {
                    if (seenSnapIds.Contains(kv.Key)) continue;
                    double ageMs = (nowTs - kv.Value.StartTimestamp) * _swToMs;
                    if (ageMs < 0.0) ageMs = 0.0;
                    if (ageMs >= VisualSnapExpireMs) continue;

                    DXEntity ent = game.GetEntityByID(kv.Key);
                    if (ent == null || ent.Disposed || ent.PhysicalType != DXBodyType.Dynamic || ent.SceneObject == null)
                        continue;

                    float decay = (float)Math.Exp(-ageMs / VisualSnapTauMs);
                    float snapOffX = kv.Value.OffsetX * decay;
                    float snapOffY = kv.Value.OffsetY * decay;
                    if (snapOffX == 0f && snapOffY == 0f) continue;

                    PointF origPos = _fastGetRawPos(ent);
                    PointF interpPos = new PointF(origPos.X + snapOffX, origPos.Y + snapOffY);
                    if (interpPos == origPos) continue;

                    _projectedRestoreList.Add(new RestoreState { Entity = ent, OrigPos = origPos });
                    _fastSetRawPos(ent, interpPos);
                }
            }
        }

        internal static void ExitVisualSceneUpdate(DXGame game)
        {
            if (!_inVisualSceneUpdate) return;
            if (!_ringsUpdatedThisCameraPass && UI.AllyOverlayRenderer.RingMode == UI.UnitRingUpdateMode.Option1)
            {
                _ringsUpdatedThisCameraPass = true;
                UI.AllyOverlayRenderer.OnSetCameraVisualWindow();
            }
            _inVisualSceneUpdate = false;

            if (_fastSetRawPos != null && _projectedRestoreList.Count > 0)
            {
                for (int i = 0; i < _projectedRestoreList.Count; i++)
                {
                    var item = _projectedRestoreList[i];
                    if (item.Entity != null)
                        _fastSetRawPos(item.Entity, item.OrigPos);
                }
                _projectedRestoreList.Clear();
            }

            if (_hasSavedVisualGameTime && game != null)
            {
                LockstepClock.SetDeterministicGameTime(game, _savedAuthGameTime);
                _hasSavedVisualGameTime = false;
            }
        }

        private static void EnsureMeterPosAccessors()
        {
            if (_meterAccessorsCompiled) return;
            lock (_meterAccessorsLock)
            {
                if (_meterAccessorsCompiled) return;
                try
                {
                    Type tLife = GameBridge.TypeCLife;
                    FieldInfo fLifeMeter = GameBridge.FieldCLifeEntityMeter;
                    if (tLife != null && fLifeMeter != null)
                    {
                        var dmMeter = new DynamicMethod("TABCoop_FastGetLifeMeter", typeof(DXObject), new[] { typeof(object) },
                            typeof(RenderVisualInterpolationPatch).Module, skipVisibility: true);
                        var ilGm = dmMeter.GetILGenerator();
                        ilGm.Emit(OpCodes.Ldarg_0);
                        ilGm.Emit(OpCodes.Castclass, tLife);
                        ilGm.Emit(OpCodes.Ldfld, fLifeMeter);
                        ilGm.Emit(OpCodes.Ret);
                        _fastGetLifeMeter = (Func<object, DXObject>)dmMeter.CreateDelegate(typeof(Func<object, DXObject>));
                    }

                    MethodInfo mSetTagInternal = typeof(DXObject).GetProperty("TagInternal",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetSetMethod(true);
                    if (mSetTagInternal != null)
                    {
                        var dmTag = new DynamicMethod("TABCoop_FastSetObjTagInternal", typeof(void), new[] { typeof(DXObject), typeof(object) },
                            typeof(RenderVisualInterpolationPatch).Module, skipVisibility: true);
                        var ilSt = dmTag.GetILGenerator();
                        ilSt.Emit(OpCodes.Ldarg_0);
                        ilSt.Emit(OpCodes.Ldarg_1);
                        ilSt.Emit(OpCodes.Call, mSetTagInternal);
                        ilSt.Emit(OpCodes.Ret);
                        _fastSetTagInternal = (Action<DXObject, object>)dmTag.CreateDelegate(typeof(Action<DXObject, object>));
                    }

                    MethodInfo mShowAll = GameBridge.MethodCLifeIsShowAllMeters;
                    if (mShowAll != null)
                    {
                        var dmSa = new DynamicMethod("TABCoop_FastIsShowAllMeters", typeof(bool), Type.EmptyTypes,
                            typeof(RenderVisualInterpolationPatch).Module, skipVisibility: true);
                        var ilSa = dmSa.GetILGenerator();
                        ilSa.Emit(OpCodes.Call, mShowAll);
                        ilSa.Emit(OpCodes.Ret);
                        _fastIsShowAllMeters = (Func<bool>)dmSa.CreateDelegate(typeof(Func<bool>));
                    }

                    MethodInfo mLevelCurrent = GameBridge.MethodLevelSysGetCurrent;
                    FieldInfo fMouseEnt = GameBridge.FieldLevelSysMouseEntity;
                    if (mLevelCurrent != null && fMouseEnt != null)
                    {
                        var dmMouse = new DynamicMethod("TABCoop_FastGetMouseEntity", typeof(DXEntity), Type.EmptyTypes,
                            typeof(RenderVisualInterpolationPatch).Module, skipVisibility: true);
                        var ilM = dmMouse.GetILGenerator();
                        var lblNull = ilM.DefineLabel();
                        ilM.Emit(OpCodes.Call, mLevelCurrent);
                        ilM.Emit(OpCodes.Dup);
                        ilM.Emit(OpCodes.Brfalse_S, lblNull);
                        ilM.Emit(OpCodes.Ldfld, fMouseEnt);
                        ilM.Emit(OpCodes.Ret);
                        ilM.MarkLabel(lblNull);
                        ilM.Emit(OpCodes.Pop);
                        ilM.Emit(OpCodes.Ldnull);
                        ilM.Emit(OpCodes.Ret);
                        _fastGetMouseEntity = (Func<DXEntity>)dmMouse.CreateDelegate(typeof(Func<DXEntity>));
                    }
                }
                catch (Exception ex)
                {
                    _fastGetLifeMeter = null;
                    _fastSetTagInternal = null;
                    _fastIsShowAllMeters = null;
                    _fastGetMouseEntity = null;
                    ModLogger.Warn($"[RenderInterp] Failed to compile meter visual pos accessors: {ex.Message}");
                }
                finally
                {
                    _meterAccessorsCompiled = true;
                }
            }
        }

        /// <summary>
        /// Captures the full-FPS visual world position on active dynamic entity health bars during
        /// SetCamera (while EnterVisualSceneUpdate holds interpolated coordinates in DXEntity._Position).
        /// Called in parallel by CLife.UpdateSceneObjectParallel across distinct entities.
        /// </summary>
        internal static void CaptureLifeMeterVisualPos(object clifeInstance)
        {
            if (!_inVisualSceneUpdate || !LockstepClock.IsDeterministicModeActive || clifeInstance == null)
                return;

            var comp = clifeInstance as DXComponent;
            DXEntity ent = comp?.Entity;
            if (ent == null || ent.PhysicalType != DXBodyType.Dynamic)
                return;

            EnsureMeterPosAccessors();
            if (_fastGetLifeMeter == null || _fastSetTagInternal == null)
                return;

            DXObject meter = _fastGetLifeMeter(clifeInstance);
            if (meter == null)
                return;

            var scene = DXScene.Current;
            if (scene == null)
                return;

            bool isVisibleMeter = meter.Scene != null
                || (_fastIsShowAllMeters != null && _fastIsShowAllMeters() && scene.CameraArea.Width <= 100f)
                || (_fastGetMouseEntity != null && ReferenceEquals(_fastGetMouseEntity(), ent));
            if (!isVisibleMeter)
                return;

            int renderIter = scene.Render_Iteration;
            int epoch = Volatile.Read(ref _meterCacheEpoch);
            PointF worldPos = _fastGetRawPos != null ? _fastGetRawPos(ent) : ent.Position;
            if (meter.TagInternal is MeterVisualPosCache existing)
            {
                existing.WorldPos = worldPos;
                existing.Epoch = epoch;
                Volatile.Write(ref existing.FrameId, renderIter);
                return;
            }

            var created = new MeterVisualPosCache
            {
                Epoch = epoch,
                WorldPos = worldPos,
                FrameId = renderIter
            };
            _fastSetTagInternal(meter, created);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static PointF GetMeterWorldPosition(DXEntity ent, DXObject meter)
        {
            if (LockstepClock.IsDeterministicModeActive
                && meter != null
                && meter.TagInternal is MeterVisualPosCache cache)
            {
                var scene = DXScene.Current;
                if (scene != null
                    && Volatile.Read(ref cache.FrameId) == scene.Render_Iteration
                    && cache.Epoch == Volatile.Read(ref _meterCacheEpoch))
                {
                    return cache.WorldPos;
                }
            }
            return ent != null ? ent.Position : PointF.Empty;
        }
    }

    [HarmonyPatch(typeof(DXGame), "SetCamera")]
    public static class SetCameraVisualPassPatch
    {
        [HarmonyPrefix]
        public static void Prefix() => RenderVisualInterpolationPatch.BeginSetCamera();

        [HarmonyFinalizer]
        public static void Finalizer(DXGame __instance) => RenderVisualInterpolationPatch.EndSetCamera(__instance);
    }

    [HarmonyPatch(typeof(DXWorldGrid), nameof(DXWorldGrid.UpdateVisibleCells), new[] { typeof(RectangleF), typeof(int) })]
    public static class UpdateVisibleCellsVisualPassPatch
    {
        [HarmonyPostfix]
        public static void Postfix()
        {
            if (RenderVisualInterpolationPatch.InSetCamera)
                RenderVisualInterpolationPatch.EnterVisualSceneUpdate(DXGame.Current);
        }
    }

    [HarmonyPatch]
    public static class CLifeSetShowAllMetersTestPatch
    {
        private static bool _prevRawPressed;
        private static bool _latchedOn;

        public static bool IsLatchedOn => _latchedOn;

        public static void ResetToggleState(bool clearLatch = true)
        {
            _prevRawPressed = false;
            if (clearLatch)
                _latchedOn = false;
        }

        public static void OnToggleModeChanged(bool toggleModeEnabled)
        {
            _prevRawPressed = false;
            if (!toggleModeEnabled)
                _latchedOn = false;
        }

        /// <summary>
        /// Pure state machine converting vanilla per-frame hold-state calls
        /// (CLife.SetShowAllMeters(IsPressed(ShowLifeMeters) &amp;&amp; InputEnabled))
        /// into single-press toggle ON/OFF when <paramref name="toggleModeEnabled"/> is true.
        /// Works automatically with default Alt or any user-remapped ShowLifeMeters keybinding.
        /// </summary>
        internal static bool EvaluateShowAllMetersInput(
            bool rawPressed,
            bool toggleModeEnabled,
            bool inputBlocked,
            ref bool prevRawPressed,
            ref bool latchedOn)
        {
            if (!toggleModeEnabled)
            {
                prevRawPressed = false;
                latchedOn = false;
                return rawPressed;
            }

            if (inputBlocked)
            {
                prevRawPressed = false;
                return latchedOn;
            }

            if (rawPressed && !prevRawPressed)
                latchedOn = !latchedOn;
            prevRawPressed = rawPressed;
            return latchedOn;
        }

        public static MethodBase TargetMethod() =>
            GameBridge.MethodCLifeSetShowAllMeters
            ?? (GameBridge.TypeCLife != null
                ? AccessTools.Method(GameBridge.TypeCLife, ObfuscatedSymbols.Method_CLife_SetShowAllMeters, new[] { typeof(bool) })
                : null);

        [HarmonyPrefix]
        public static void Prefix(ref bool __0)
        {
            if (GameBridge.ForceShowAllMetersForTest)
            {
                __0 = true;
                return;
            }

            bool toggleMode = LocalPreferencesStore.ToggleLifeMetersMode;
            if (!toggleMode)
            {
                if (_prevRawPressed || _latchedOn)
                {
                    _prevRawPressed = false;
                    _latchedOn = false;
                }
                return;
            }

            var game = DXGame.Current;
            bool inputBlocked = LockstepClock.LoadingLevel
                || DXVision.GUI.DXModalScreen.IsInModal
                || (game != null && (!game.InputEnabled || !game.Focused));

            // Suppress spurious Alt+Tab latch flips when Tab is held alongside Alt.
            if (!inputBlocked && __0 && !_prevRawPressed
                && DXInputState.Current != null && DXInputState.Current.IsKeyPressed(DXKeys.Tab))
            {
                _prevRawPressed = true;
                __0 = _latchedOn;
                return;
            }

            __0 = EvaluateShowAllMetersInput(__0, true, inputBlocked, ref _prevRawPressed, ref _latchedOn);
        }
    }

    /// <summary>
    /// Captures full-FPS interpolated entity coordinates for active CLife health bars during SetCamera,
    /// before ExitVisualSceneUpdate restores discrete 12Hz physics positions.
    /// </summary>
    [HarmonyPatch]
    public static class CLifeMeterVisualPosPatch
    {
        public static MethodBase TargetMethod() =>
            GameBridge.MethodCLifeUpdateSceneObjParallel
            ?? (GameBridge.TypeCLife != null
                ? AccessTools.Method(GameBridge.TypeCLife, ObfuscatedSymbols.Method_CLife_UpdateSceneObjectParallel, Type.EmptyTypes)
                : null);

        [HarmonyPostfix]
        public static void Postfix(object __instance)
        {
            RenderVisualInterpolationPatch.CaptureLifeMeterVisualPos(__instance);
        }
    }

    /// <summary>
    /// Routes OEntityMeter.OnRender() position lookups through the full-FPS cached coordinate when
    /// available so health bars track moving units smoothly at render FPS instead of 12Hz physics ticks.
    /// </summary>
    [HarmonyPatch]
    public static class OEntityMeterOnRenderVisualPosPatch
    {
        public static MethodBase TargetMethod() =>
            GameBridge.MethodOEntityMeterOnRender
            ?? (GameBridge.TypeOEntityMeter != null
                ? AccessTools.Method(GameBridge.TypeOEntityMeter, "OnRender", Type.EmptyTypes)
                : null);

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo mGetPos = typeof(DXEntity).GetProperty("Position", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(true);
            MethodInfo mGetSpriteAnchor = typeof(DXEntity).GetProperty("SpriteAnchor", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetGetMethod(true);
            FieldInfo fMeterEntity = GameBridge.FieldOEntityMeterEntity;
            MethodInfo mHelper = AccessTools.Method(
                typeof(RenderVisualInterpolationPatch),
                nameof(RenderVisualInterpolationPatch.GetMeterWorldPosition),
                new[] { typeof(DXEntity), typeof(DXObject) });

            var codes = new List<CodeInstruction>(instructions);
            if ((mGetPos == null && mGetSpriteAnchor == null) || fMeterEntity == null || mHelper == null)
            {
                ModLogger.WarnImmediate("[RenderInterp] OEntityMeter.OnRender transpiler skipped (missing metadata).");
                return codes;
            }

            int replaced = 0;
            for (int i = 1; i < codes.Count; i++)
            {
                if ((codes[i].opcode == OpCodes.Callvirt || codes[i].opcode == OpCodes.Call)
                    && ((mGetPos != null && Equals(codes[i].operand, mGetPos))
                        || (mGetSpriteAnchor != null && Equals(codes[i].operand, mGetSpriteAnchor)))
                    && codes[i - 1].opcode == OpCodes.Ldfld
                    && Equals(codes[i - 1].operand, fMeterEntity))
                {
                    var loadThis = new CodeInstruction(OpCodes.Ldarg_0);
                    if (codes[i].labels != null && codes[i].labels.Count > 0)
                    {
                        loadThis.labels.AddRange(codes[i].labels);
                        codes[i].labels.Clear();
                    }
                    var callHelper = new CodeInstruction(OpCodes.Call, mHelper);
                    if (codes[i].blocks != null && codes[i].blocks.Count > 0)
                    {
                        callHelper.blocks.AddRange(codes[i].blocks);
                    }
                    codes[i] = callHelper;
                    codes.Insert(i, loadThis);
                    replaced++;
                    break;
                }
            }

            if (replaced != 1)
            {
                ModLogger.WarnImmediate($"[RenderInterp] OEntityMeter.OnRender transpiler expected 1 replacement, got {replaced}.");
                return instructions;
            }

            ModLogger.Verbose("[RenderInterp] OEntityMeter.OnRender visual position transpiler applied.");
            return codes;
        }
    }

    [HarmonyPatch(typeof(DXScene), "RenderScene")]
    public static class RingBenchSceneRenderTimingPatch
    {
        private static FieldInfo _fTimeScene;
        private static FieldInfo _fTimeRenderer;
        private static bool _fieldsResolved;

        [HarmonyPostfix]
        public static void Postfix(DXScene __instance)
        {
            if (!Testing.RingBench.IsActive || __instance == null) return;
            if (!object.ReferenceEquals(__instance, DXScene.Current)) return;

            if (!_fieldsResolved)
            {
                _fieldsResolved = true;
                _fTimeScene = typeof(DXScene).GetField("_TimeProcessingScene", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                _fTimeRenderer = typeof(DXScene).GetField("_TimeProcessingRenderer", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            }

            double sceneMs = _fTimeScene != null ? (double)_fTimeScene.GetValue(__instance) : 0.0;
            double drawMs = _fTimeRenderer != null ? (double)_fTimeRenderer.GetValue(__instance) : 0.0;
            Testing.RingBench.RecordSceneRenderSample(sceneMs, drawMs);
        }
    }

    /// <summary>
    /// Smooths camera panning frame deltas during ZXSystemGameLevel.OnSetCamera and lifts the
    /// engine's 0.7f per-frame displacement clamp (which saturates at >=16.7ms / wide zoom and
    /// causes camera pan velocity to drop/stutter on slower frames).
    /// </summary>
    [HarmonyPatch]
    public static class SmoothCameraPanPatch
    {
        public struct CamState
        {
            public bool Active;
            public double OrigElapsed;
            public RectangleF PrevCam;
            public double UsedDtMs;
        }

        private static readonly double _swToMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        private static long _lastCamTs;
        private static double _smoothedDtMs = 16.67;
        private static MethodInfo _mApplyCamBounds;

        public static MethodBase TargetMethod()
        {
            Type tLevelSys = GameBridge.TypeZXSystemGameLevel ?? AccessTools.TypeByName(ObfuscatedSymbols.Type_ZXSystemGameLevel);
            return tLevelSys != null ? AccessTools.Method(tLevelSys, "OnSetCamera", Type.EmptyTypes) : null;
        }

        private static FieldInfo _fIntroAnim;
        private static PropertyInfo _pNewCamCenter;
        private static IntPtr _ownHwnd;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        private static bool IsGameWindowForeground(DXGame game)
        {
            if (game == null || !game.Focused) return false;
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return false;
                if (_ownHwnd == IntPtr.Zero)
                    _ownHwnd = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
                return _ownHwnd == IntPtr.Zero || fg == _ownHwnd;
            }
            catch { return game.Focused; }
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, out CamState __state)
        {
            __state = default;
            if (!LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel)
                return true;
            var scene = DXScene.Current;
            if (scene == null)
                return true;

            try
            {
                // In FullBorderless mode, an unfocused window's ResetInput() (or a virtual-display
                // idle cursor at (0,0)) matches ViewArea.TopLeft (0,0) and causes vanilla OnSetCamera
                // to continuously edge-scroll toward the top-left corner of the map.
                var game = DXGame.Current;
                bool suppressIdleDrift = !IsGameWindowForeground(game)
                    || (Testing.TestHarnessConfig.ControlPort > 0 && DXMouseState.Current.Position.IsEmpty);
                if (suppressIdleDrift && __instance != null)
                {
                    if (_fIntroAnim == null)
                        _fIntroAnim = AccessTools.Field(__instance.GetType(), ObfuscatedSymbols.Field_LevelSys_CameraIntroAnim);
                    if (_pNewCamCenter == null)
                        _pNewCamCenter = AccessTools.Property(__instance.GetType(), "NewCameraCenter");
                    bool introActive = _fIntroAnim != null && _fIntroAnim.GetValue(null) is bool b && b;
                    bool hasNewCenter = _pNewCamCenter != null && _pNewCamCenter.GetValue(__instance, null) != null;
                    if (!introActive && !hasNewCenter)
                        return false;
                }

                long nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
                double rawDtMs = _lastCamTs > 0 ? (nowTs - _lastCamTs) * _swToMs : 16.67;
                _lastCamTs = nowTs;
                if (rawDtMs < 2.0 || rawDtMs > 200.0) rawDtMs = 16.67;
                _smoothedDtMs = _smoothedDtMs * 0.65 + rawDtMs * 0.35;
                double useDtMs = _smoothedDtMs < 4.0 ? 4.0 : (_smoothedDtMs > 55.0 ? 55.0 : _smoothedDtMs);

                __state.Active = true;
                __state.OrigElapsed = scene.ElapsedTime;
                __state.PrevCam = scene.CameraArea;
                __state.UsedDtMs = useDtMs;
                scene.ElapsedTime = useDtMs;
                return true;
            }
            catch (Exception ex)
            {
                __state = default;
                ModLogger.Warn($"[SmoothCameraPanPatch] Prefix error (contained): {ex.Message}");
                return true;
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(object __instance, CamState __state)
        {
            if (!__state.Active)
                return;
            var scene = DXScene.Current;
            if (scene == null)
                return;

            try
            {
                scene.ElapsedTime = __state.OrigElapsed;

                RectangleF curCam = scene.CameraArea;
                RectangleF prevCam = __state.PrevCam;
                if (Math.Abs(curCam.Width - prevCam.Width) < 0.001f
                    && Math.Abs(curCam.Height - prevCam.Height) < 0.001f)
                {
                    float desiredStep = Math.Min(2.4f, 0.0007f * (float)__state.UsedDtMs * prevCam.Width);
                    if (desiredStep > 0.705f)
                    {
                        float dx = curCam.X - prevCam.X;
                        float dy = curCam.Y - prevCam.Y;
                        bool pannedX = Math.Abs(Math.Abs(dx) - 0.7f) < 0.02f;
                        bool pannedY = Math.Abs(Math.Abs(dy) - 0.7f) < 0.02f;
                        if (pannedX || pannedY)
                        {
                            float scale = desiredStep / 0.7f;
                            var adjusted = new RectangleF(
                                prevCam.X + (pannedX ? dx * scale : dx),
                                prevCam.Y + (pannedY ? dy * scale : dy),
                                curCam.Width,
                                curCam.Height);
                            if (_mApplyCamBounds == null && __instance != null)
                                _mApplyCamBounds = AccessTools.Method(__instance.GetType(), ObfuscatedSymbols.Method_LevelSys_SetCameraArea, new[] { typeof(RectangleF) });
                            _mApplyCamBounds?.Invoke(__instance, new object[] { adjusted });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[SmoothCameraPanPatch] Finalizer error (contained): {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Replaces wall-clock DXHelper_Environment.Ticks throttling inside
    /// DXHelper_Task.ExecuteOnlyAfterTime with deterministic GameTimeInt tracking while
    /// running on the deterministic simulation thread (notably CInteractiveObject and
    /// FortressDoor 500ms interaction cooldowns).
    /// </summary>
    [HarmonyPatch]
    public static class DXHelperTaskExecuteOnlyAfterTimePatch
    {
        private readonly struct ActionThrottleKey : IEquatable<ActionThrottleKey>
        {
            public readonly MethodInfo Method;
            public readonly ulong EntityId;

            public ActionThrottleKey(MethodInfo method, ulong entityId)
            {
                Method = method;
                EntityId = entityId;
            }

            public bool Equals(ActionThrottleKey other) =>
                ReferenceEquals(Method, other.Method) && EntityId == other.EntityId;

            public override bool Equals(object obj) =>
                obj is ActionThrottleKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = Method != null ? RuntimeHelpers.GetHashCode(Method) : 0;
                    return (h * 397) ^ EntityId.GetHashCode();
                }
            }
        }

        private static readonly object _detSync = new object();
        private static readonly Dictionary<ActionThrottleKey, int> _detLastExecSimMs =
            new Dictionary<ActionThrottleKey, int>();
        private static readonly Dictionary<Type, FieldInfo[]> _closureEntityFields =
            new Dictionary<Type, FieldInfo[]>();

        public static MethodBase TargetMethod() =>
            AccessTools.Method(
                typeof(DXHelper_Task),
                nameof(DXHelper_Task.ExecuteOnlyAfterTime),
                new[] { typeof(Action), typeof(int) });

        internal static void ResetCache()
        {
            lock (_detSync)
            {
                _detLastExecSimMs.Clear();
            }
        }

        internal static ulong ResolveDeterministicTargetEntityId(object target)
        {
            if (target == null)
                return 0UL;
            if (target is DXEntity directEnt)
                return directEnt.ID;
            if (target is DXComponent directComp)
                return directComp.Entity?.ID ?? 0UL;

            Type t = target.GetType();
            if (!t.IsNested)
                return 0UL;

            FieldInfo[] fields;
            lock (_closureEntityFields)
            {
                if (!_closureEntityFields.TryGetValue(t, out fields))
                {
                    var found = new List<FieldInfo>();
                    foreach (var fi in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (typeof(DXEntity).IsAssignableFrom(fi.FieldType)
                            || typeof(DXComponent).IsAssignableFrom(fi.FieldType))
                        {
                            found.Add(fi);
                        }
                    }
                    fields = found.ToArray();
                    _closureEntityFields[t] = fields;
                }
            }

            for (int i = 0; i < fields.Length; i++)
            {
                object val = fields[i].GetValue(target);
                if (val is DXEntity e)
                    return e.ID;
                if (val is DXComponent c)
                {
                    ulong cid = c.Entity?.ID ?? 0UL;
                    if (cid != 0UL)
                        return cid;
                }
            }
            return 0UL;
        }

        internal static bool ShouldExecuteAndRecordDeterministic(Action action, int minIntervalMs, int simTimeMs)
        {
            if (action == null)
                return false;

            var key = new ActionThrottleKey(action.Method, ResolveDeterministicTargetEntityId(action.Target));
            lock (_detSync)
            {
                if (!_detLastExecSimMs.TryGetValue(key, out int prevMs)
                    || simTimeMs < prevMs
                    || (simTimeMs - prevMs) > minIntervalMs)
                {
                    _detLastExecSimMs[key] = simTimeMs;
                    return true;
                }
                return false;
            }
        }

        [HarmonyPrefix]
        public static bool Prefix(Action __0, int __1)
        {
            if (!LockstepClock.IsDeterministicModeActive || !LockstepClock.IsSimulationThreadActive)
                return true;

            var game = DXGame.Current;
            if (game == null || __0 == null)
                return true;

            if (ShouldExecuteAndRecordDeterministic(__0, __1, game.GameTimeInt))
                __0();

            return false;
        }
    }
}
