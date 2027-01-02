using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Compression;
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
    /// Controls deterministic simulation stepping, GUID bifurcation (Synced Entity IDs vs Local UI IDs),
    /// and deterministic Mersenne Twister (DXRandom) seeding.
    /// </summary>
    public static class LockstepClock
    {
        public const double MsPerLogicTick = 33.333333333333336; // 30 Hz IA Update
        public const double MsPerPhysicsTick = 83.33333333333333; // 12 Hz Physics Update

        /// <summary>
        /// True when a multiplayer or deterministic replay session is active.
        /// </summary>
        public static bool IsDeterministicModeActive { get; private set; }

        /// <summary>
        /// True while the main thread is executing inside a synchronized logic tick or replaying a synced command.
        /// Used by DXGuid.New() patch to separate gameplay entity IDs from local UI object IDs.
        /// </summary>
        [ThreadStatic]
        public static bool InDeterministicContext;

        /// <summary>
        /// Cross-thread flag set while a logic tick is executing. The engine runs entity updates
        /// inside a Task on a worker thread, so [ThreadStatic] InDeterministicContext cannot reach
        /// DXGuid.New()/DXRandom there; this global flag does. Safe because the main thread blocks
        /// in WaitForGameLogic until the tick finishes.
        /// </summary>
        public static volatile bool LogicTickActive;

        /// <summary>
        /// True while a save/level is being loaded. During load, DXRandom.Global draws must use the
        /// seeded shared instance. NOTE: DXGuid is deliberately NOT routed through this flag — doing
        /// so gave load-time temp/UI objects synced low IDs, polluting the entity set with a
        /// process-varying count. Load-time GUIDs stay local (high bit) and excluded from hashing.
        /// </summary>
        public static volatile bool LoadingLevel;

        /// <summary>
        /// Controls whether the fixed-step clock is allowed to advance. Default: always ready
        /// (single-process deterministic replay). Network lockstep swaps in a gated implementation.
        /// </summary>
        public static ITickGate TickGate { get; set; } = new AlwaysReadyTickGate();

        public static int CurrentSimTick => DXGame.Current?.IAIterationInt ?? 0;

        private static long _syncedEntityIdCounter = 100000L;
        private static long _syncedProjectileIdCounter = 100000L;
        private static long _localUiIdCounter = 1L;
        [ThreadStatic] private static int _projectileGuidDepth;
        private static int _syncedRandomSeed = 1337;
        public static int EffectiveLoadSeed => HasPendingPostLoadCalibration ? PendingLoadSeed : _syncedRandomSeed;
        private static DXRandom _syncedGlobalRandom;
        private static DXRandom _auxGlobalRandom;
        private static DXRandom _renderGlobalRandom;

        /// <summary>Managed thread ID executing DXGame._TaskLogic (captured in OnStartUpdate).</summary>
        public static volatile int LogicThreadId;

        /// <summary>True on parallel Phase-A logic worker threads inside ExperimentalParallelLogic.</summary>
        [ThreadStatic]
        internal static bool IsParallelLogicSubWorker;

        internal static void CaptureLogicThread()
        {
            LogicThreadId = Thread.CurrentThread.ManagedThreadId;
        }

        internal static bool IsLogicWorkerActive()
        {
            if (!LogicTickActive) return false;
            if (IsParallelLogicSubWorker) return true;
            int lt = LogicThreadId;
            int cur = Thread.CurrentThread.ManagedThreadId;
            if (lt != 0) return cur == lt;
            int main = MainThreadId;
            return main == 0 || cur != main;
        }

        /// <summary>True while DXGame.UpdatePhysics() is on the stack (physics callbacks run outside LogicTickActive).</summary>
        public static volatile bool InPhysicsContext;

        /// <summary>Managed thread ID executing UpdatePhysics() (used to keep async physics off MainThread render RNG/GUIDs).</summary>
        public static volatile int PhysicsThreadId;

        /// <summary>True when DeterministicTaskPatch replaced Loop 2 + Quantize with the merged Two-Phase pass in the current step.</summary>
        internal static volatile bool MergedPhysicsReadbackHandled;

        /// <summary>Deterministic dynamic body count from the last completed physics step (drives AdaptiveSolverIterations).</summary>
        public static int SyncedDynamicBodyCount;

        /// <summary>Deterministic count of dynamic bodies modified/quantized in the last physics step.</summary>
        public static int SyncedModifiedBodyCount;

        /// <summary>True on parallel physics sub-worker threads (e.g. M2 StartUpdatePhysics).</summary>
        [ThreadStatic]
        internal static bool IsParallelPhysicsSubWorker;

        internal static bool IsPhysicsThreadActive()
        {
            if (!InPhysicsContext) return false;
            if (IsParallelPhysicsSubWorker) return true;
            int pt = PhysicsThreadId;
            return pt != 0 && Thread.CurrentThread.ManagedThreadId == pt;
        }

        private static int _initLevelDepth;
        internal static bool InInitLevel => Volatile.Read(ref _initLevelDepth) > 0;
        internal static void EnterInitLevel() => Interlocked.Increment(ref _initLevelDepth);
        internal static void ExitInitLevel()
        {
            while (true)
            {
                int cur = Volatile.Read(ref _initLevelDepth);
                if (cur <= 0) return;
                if (Interlocked.CompareExchange(ref _initLevelDepth, cur - 1, cur) == cur)
                    return;
            }
        }

        /// <summary>
        /// True whenever the calling thread is currently executing deterministic simulation work
        /// (sync/replay MainThread context, async _TaskLogic worker thread, or physics step thread).
        /// Command interceptors and CBehaviour UI isolation use this so worker-thread AI/weapon ticks
        /// are never misidentified as local player UI clicks.
        /// </summary>
        public static bool IsSimulationThreadActive
        {
            get
            {
                if (InDeterministicContext) return true;
                return IsLogicWorkerActive() || IsPhysicsThreadActive();
            }
        }

        /// <summary>
        /// Only true on frames where UpdateGameLogic_Prefix allowed a logic tick to advance.
        /// Prevents UpdatePhysics() from stepping ahead during MainMenu, LoadingLevel, or PausedBySession.
        /// </summary>
        public static bool AllowPhysicsThisFrame { get; set; }

        /// <summary>
        /// Same span as InPhysicsContext, but also gates DeterministicTaskPatch.
        /// </summary>
        public static volatile bool InPhysicsStep;

        /// <summary>
        /// True only after DXPhysicWorld.Step() completes (inside OnFinishPhysics..UpdatePhysics_Exit)
        /// during Loop 2 (OnNewPositionComputed), which mutates shared DXWorldGrid cells and must
        /// run sequentially. Loop 1 (StartUpdatePhysics) only writes per-entity Body forces/fields and
        /// keeps native DXHelper_Task.For multi-threading.
        /// </summary>
        public static volatile bool InPhysicsReadback;

        /// <summary>
        /// True while ZXMapDrawer.#=z0Pkwp_k=(DXLevel) runs terrain/tree/grass generation during
        /// InitLevel. Serializing DXHelper_Task.For inside this window prevents worker threads from
        /// consuming DXRandom streams in nondeterministic order.
        /// </summary>
        public static volatile bool InMapDrawer;

        /// <summary>
        /// True while executing our deterministic end-of-physics CSprite pull-animation pass so
        /// CSprite.#=zykGuoNdyOv10tsMpy8FzNkE=() runs for every pullable entity rather than only
        /// those inside the local camera viewport during render-time UpdateSceneObjectParallel.
        /// </summary>
        public static volatile bool AllowCSpritePullUpdate;

        /// <summary>
        /// Managed thread id of the render/frame thread (captured from DXGame.StartFrame). Used to
        /// tell the level-loading worker thread apart from UI/render threads that also construct
        /// DXRandom while a save is deserializing.
        /// </summary>
        public static int MainThreadId { get; private set; }

        [ThreadStatic]
        private static bool _allowRawGameTimeSet;

        /// <summary>
        /// True only while LockstepClock explicitly updates DXGame.GameTime for a simulation step.
        /// Prevents DXGame._TaskGameTime background thread from mutating GameTime/GameTimeInt
        /// mid-tick or mid-physics.
        /// </summary>
        internal static bool AllowRawGameTimeSet
        {
            get => _allowRawGameTimeSet;
            set => _allowRawGameTimeSet = value;
        }

        internal static void SetDeterministicGameTime(DXGame game, double value)
        {
            if (game == null) return;
            _allowRawGameTimeSet = true;
            try { game.GameTime = value; }
            finally { _allowRawGameTimeSet = false; }
        }

        private static long _logicOriginIteration;
        private static double _logicOriginTimeMs;
        private static bool _hasLogicOrigin;

        internal static void ResetLogicTimeOrigin()
        {
            _logicOriginIteration = 0L;
            _logicOriginTimeMs = 0.0;
            _hasLogicOrigin = false;
        }

        internal static void AnchorLogicTimeOrigin(long iteration, double timeMs)
        {
            _logicOriginIteration = iteration;
            _logicOriginTimeMs = timeMs;
            _hasLogicOrigin = true;
        }

        internal static double ComputeLogicTimeMsForIteration(long iteration)
        {
            if (!_hasLogicOrigin)
                return DXGame.LastGameTimeIAUpdate;
            return _logicOriginTimeMs + (iteration - _logicOriginIteration) * MsPerLogicTick;
        }

        /// <summary>
        /// Stage C (#70): Advances GameTime for the upcoming tick using multiplication against the
        /// anchored origin rather than cumulative float additions alone, while guaranteeing DXGame's
        /// internal (GameTime >= LastGameTimeIAUpdate + MsPerLogicTick) check fires exactly once.
        /// </summary>
        internal static void AdvanceStepDeterministicGameTime(DXGame game)
        {
            if (game == null) return;
            if (!Testing.TestHarnessConfig.DisableExactMulTime)
            {
                if (!_hasLogicOrigin)
                    AnchorLogicTimeOrigin(game.IAIteration, DXGame.LastGameTimeIAUpdate);

                double targetNextMs = ComputeLogicTimeMsForIteration(game.IAIteration + 1L);
                double minRequiredMs = DXGame.LastGameTimeIAUpdate + MsPerLogicTick;
                double stepMs = targetNextMs >= minRequiredMs ? targetNextMs : minRequiredMs;
                // Keep strictly below +2 ticks so the engine loop never fires twice on 1 ULP drift.
                double maxAllowedMs = DXGame.LastGameTimeIAUpdate + MsPerLogicTick * 1.99;
                if (stepMs > maxAllowedMs)
                    stepMs = minRequiredMs;
                SetDeterministicGameTime(game, stepMs);
                return;
            }
            SetDeterministicGameTime(game, DXGame.LastGameTimeIAUpdate + MsPerLogicTick);
        }

        /// <summary>
        /// Stage C (#70): Snaps GameTime and LastGameTimeIAUpdate cleanly to originTime + (iter - originIter) * MsPerLogicTick
        /// immediately after a completed tick before UpdatePhysics / StateChecksum.
        /// </summary>
        internal static void FinalizeStepDeterministicGameTime(DXGame game)
        {
            if (game == null || !_hasLogicOrigin || Testing.TestHarnessConfig.DisableExactMulTime)
                return;
            double exactMs = ComputeLogicTimeMsForIteration(game.IAIteration);
            if (Math.Abs(exactMs - DXGame.LastGameTimeIAUpdate) < 0.5)
            {
                DXGame.LastGameTimeIAUpdate = exactMs;
                SetDeterministicGameTime(game, exactMs);
            }
        }

        /// <summary>
        /// Resets DXGame's clock fields to 0.0 without calling WaitForGameLogic() (safe on both
        /// MainThread and the async save-loader thread inside ZXGame.ResetWorldState). Ensures
        /// SharpSerializer property setters (such as CMovable.set_TargetPosition setting private
        /// stuck-check timestamps to DXGame.Current.GameTimeInt) always observe GameTimeInt == 0
        /// during in-level reloads, matching a clean MainMenu load bit-for-bit before RestoreTime runs.
        /// </summary>
        internal static void ZeroGameClockForWorldReset(DXGame game)
        {
            if (game == null) return;
            SetDeterministicGameTime(game, 0.0);
            game.IAIteration = 0L;
            game.IAIterationInt = 0;
            DXGame.LastGameTimeIAUpdate = 0.0;
            DXPhysicWorld.LastGameTimeUpdatePhysics = 0.0;
        }

        /// <summary>
        /// True while the game is paused by an explicit synchronized pause command. The engine's
        /// save loader sets DXGame.Paused=true for its own bookkeeping and never clears it, so the
        /// fixed-step clock must key off THIS flag rather than DXGame.Paused.
        /// </summary>
        public static bool PausedBySession { get; private set; }

        public static void SetSessionPause(bool paused)
        {
            PausedBySession = paused;
            if (paused) ResetHostTickPacing();
        }

        // Real-time monotonic pacing for live Host co-op play (offline replay remains unthrottled).
        private static double _nextHostRealTickMs;
        private static double _lastHostPaceMultiplier = 1.0;

        public static void ResetHostTickPacing()
        {
            _nextHostRealTickMs = 0.0;
            _lastHostPaceMultiplier = 1.0;
        }

        /// <summary>
        /// Advances the Host monotonic real-time accumulator and returns how many fixed 30Hz ticks
        /// should execute this frame (clamped to [0, maxTicks]). Multi-tick catchup prevents low
        /// render FPS (e.g. dual-window GPU sharing or unfocused background window) from slowing
        /// simulation below 1.0x real time and also supports >1x game speeds cleanly.
        /// </summary>
        internal static int ConsumeHostRealTimeTicks(double gameSpeed, int maxTicks = 3, double paceMultiplier = 1.0)
        {
            if (gameSpeed <= 0.001)
            {
                _nextHostRealTickMs = 0.0;
                return 0;
            }

            double clampedPace = paceMultiplier > 0.1 ? paceMultiplier : 1.0;
            _lastHostPaceMultiplier = clampedPace;
            double stepMs = (MsPerLogicTick * clampedPace) / gameSpeed;
            double nowMs = System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            // Clamp stale backlog so a temporary GC/physics/render spike cannot trap Host in a death spiral,
            // while allowing low-FPS render-decouple mode (maxTicks == 3) to claim up to 2.5 due ticks cleanly.
            if (_nextHostRealTickMs <= 0.0 || nowMs - _nextHostRealTickMs > Math.Max(140.0, stepMs * 3.5))
            {
                double resetBacklogTicks = maxTicks > 3 ? Math.Min(maxTicks, 6) : (maxTicks >= 3 ? 2.5 : 1.5);
                _nextHostRealTickMs = _nextHostRealTickMs <= 0.0 ? nowMs : nowMs - stepMs * resetBacklogTicks;
            }

            int count = 0;
            // 1.5ms tolerance prevents ~30-31Hz frame pacing jitter from skipping alternate frames.
            while (count < maxTicks && nowMs + 1.5 >= _nextHostRealTickMs)
            {
                count++;
                _nextHostRealTickMs += stepMs;
            }
            return count;
        }

        /// <summary>
        /// Read-only estimate of how many fixed 30Hz ticks are currently owed relative to
        /// the monotonic real-time pacing accumulator (without mutating state).
        /// </summary>
        internal static double PeekDueHostRealTimeTicks(double gameSpeed, double paceMultiplier = 1.0)
        {
            if (gameSpeed <= 0.001 || _nextHostRealTickMs <= 0.0)
                return 0.0;
            double clampedPace = paceMultiplier > 0.1 ? paceMultiplier : 1.0;
            double stepMs = (MsPerLogicTick * clampedPace) / gameSpeed;
            double nowMs = System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            double due = ((nowMs + 1.5) - _nextHostRealTickMs) / stepMs;
            return due < 0.0 ? 0.0 : (due > 8.0 ? 8.0 : due);
        }

        internal static void RefundHostRealTimeTicks(double gameSpeed, int unrunTicks)
        {
            if (unrunTicks <= 0 || gameSpeed <= 0.001 || _nextHostRealTickMs <= 0.0)
                return;
            double clampedPace = _lastHostPaceMultiplier > 0.1 ? _lastHostPaceMultiplier : 1.0;
            double stepMs = (MsPerLogicTick * clampedPace) / gameSpeed;
            _nextHostRealTickMs -= stepMs * unrunTicks;
        }

        /// <summary>Executes an action under InDeterministicContext on the calling thread.</summary>
        public static void RunInDeterministicContext(Action action)
        {
            bool prev = InDeterministicContext;
            InDeterministicContext = true;
            try
            {
                EnsureBehaviourRandomOnCurrentThread();
                action?.Invoke();
            }
            finally { InDeterministicContext = prev; }
        }

        [ThreadStatic] private static int _audioRngDepth;
        [ThreadStatic] private static int _visualVfxDepth;

        /// <summary>
        /// True while executing inside ZXSystemAudio synchronous playback/selection on this thread.
        /// Audio depends on local camera frustum and singleton caches, so its PRNG draws must
        /// never consume the shared synced or scene streams.
        /// </summary>
        public static bool InAudioContext => _audioRngDepth > 0;

        /// <summary>
        /// True while executing inside the pure-visual VFX spawner (#=zg10wm6mM9hhx) on this thread.
        /// Several VFX helpers check CheckFastObjectVisibility() / IsPixelAreaVisible / VisibleCells
        /// (which depend on local camera viewport), yet draw DXRandom.Global and allocate bare DXEntities.
        /// </summary>
        public static bool InVisualVfxContext => _visualVfxDepth > 0;

        public static void EnterAudioContext() => _audioRngDepth++;

        public static void ExitAudioContext()
        {
            if (_audioRngDepth > 0) _audioRngDepth--;
        }

        public static void EnterVisualVfxContext() => _visualVfxDepth++;

        public static void ExitVisualVfxContext()
        {
            if (_visualVfxDepth > 0) _visualVfxDepth--;
        }

        public static bool ShouldUseSyncedSceneRandom()
        {
            if (InAudioContext || InVisualVfxContext) return false;
            bool onMain = Thread.CurrentThread.ManagedThreadId == MainThreadId;
            return InDeterministicContext
                || IsPhysicsThreadActive()
                || IsLogicWorkerActive()
                || (LoadingLevel && !onMain);
        }

        /// <summary>
        /// Seed stashed by the session/verifier before LoadSaveFileAndEnter. The counter must not be
        /// calibrated until the async loader finishes (see OnLevelLoadComplete), because at load start
        /// DXGame.Current.Entities still holds the OLD level and the save's GameTime is not restored.
        /// </summary>
        public static int PendingLoadSeed { get; private set; } = 1337;
        public static bool HasPendingPostLoadCalibration { get; private set; }

        /// <summary>Host's synced entity-id counter at snapshot time; applied to the Client after load.</summary>
        public static long PendingSnapshotEntityIdCounter { get; private set; }

        public static long CurrentSyncedEntityIdCounter => _syncedEntityIdCounter;

        /// <summary>
        /// Vanilla DXGuid.New() draws two non-negative 31-bit ints via System.Random.Next(), so Bit 31
        /// (0x80000000) is always 0 and DXEntity.HashCode = (int)ID is never negative. Preserve that
        /// invariant across all deterministic counters so engine modulo sites (e.g. DXComponentRandomImage)
        /// never see a negative Entity.HashCode.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static long SkipNegativeLow32Id(long value)
        {
            if (value <= 0L) return 1L;
            if ((value & 0x80000000L) != 0L)
                value = ((value & ~0xFFFFFFFFL) + 0x100000000L) | 1L;
            return value;
        }

        /// <summary>Adopt the Host's entity-id counter captured in the snapshot header.</summary>
        public static void SetSyncedEntityIdCounter(long value)
        {
            if (value > 0) _syncedEntityIdCounter = SkipNegativeLow32Id(value);
        }

        /// <summary>Record the current (render/frame) thread for load-vs-UI thread classification.</summary>
        public static void CaptureMainThread() => MainThreadId = Thread.CurrentThread.ManagedThreadId;

        public static void EnableDeterministicSandbox(int initialSeed, long startingEntityIdCounter = 100000L)
        {
            _syncedRandomSeed = initialSeed;
            _syncedEntityIdCounter = SkipNegativeLow32Id(startingEntityIdCounter);
            _syncedGlobalRandom = new DXRandom(initialSeed);
            _auxGlobalRandom = new DXRandom(unchecked(initialSeed ^ 0x5EEDBEEF));
            _renderGlobalRandom = new DXRandom(unchecked(initialSeed ^ 0x1234ABCD));
            _syncedSceneRandom = new DXRandom(unchecked(initialSeed ^ 0x517CC1B7));
            _lastReanchoredSimTick = -1;

            // The parameterless-ctor seed counter must restart together with the shared RNG, otherwise
            // a run that allocated a different number of DXRandom instances before syncing starts
            // would get a permanently shifted seed sequence.
            DXRandomCtorPatch.ResetCounter();

            // Keep vanilla CMovable on the FindPathConcurrent branch instead of its buggy
            // IsMultiplayer branch (hardcodes cellSize=1 and recurses infinitely on null paths);
            // DeterministicPathfindingPatch executes FindPathConcurrent synchronously and preserves cellSize.
            SetEngineMultiplayerMode(false);

            // Set IsIADeterministic AFTER SetEngineMultiplayerMode(false), because SetPlayerMode
            // overwrites DXGame.IsIADeterministic = (mode == Multiplayer)!
            DXGame.IsIADeterministic = true;
            AllowPhysicsThisFrame = false;
            ResetLogicTimeOrigin();
            InvalidateAllStage4Caches();
            IsDeterministicModeActive = true;

            // Unload background async physics/time threads if they were already running
            DXGame.Current?.UnloadPhysics();
            DeterministicSandboxPatches.EnsureDedicatedSimWorkerStarted();

            ModLogger.Info($"[LockstepClock] Deterministic sandbox ENABLED (Seed={initialSeed}, StartEntityId={startingEntityIdCounter}, IsIADeterministic={DXGame.IsIADeterministic}).");
        }

        public static void DisableDeterministicSandbox()
        {
            DeterministicSandboxPatches.StopDedicatedSimWorker();
            IsDeterministicModeActive = false;
            InDeterministicContext = false;
            LogicTickActive = false;
            LogicThreadId = 0;
            InPhysicsContext = false;
            PhysicsThreadId = 0;
            InPhysicsStep = false;
            InPhysicsReadback = false;
            AllowPhysicsThisFrame = false;
            _lastReanchoredSimTick = -1;
            ResetLogicTimeOrigin();
            InvalidateAllStage4Caches();
            DeterministicSandboxPatches.ResetAsyncTickState();
            Patches.MiniMapTextureReloadQueue.Clear();
            LoadingLevel = false;
            Interlocked.Exchange(ref _initLevelDepth, 0);
            HasPendingPostLoadCalibration = false;
            PendingSnapshotEntityIdCounter = 0;
            PausedBySession = false;
            Testing.CommandCenterInvulnerability.ResetLevelFlag();
            TickGate = new AlwaysReadyTickGate();
            InBehaviourRunDepth = 0;
            _guidAuditLogCount = 0;
            DXGame.IsIADeterministic = false;
            SetEngineMultiplayerMode(false);
            ModLogger.Info("[LockstepClock] Deterministic sandbox DISABLED.");
        }

        internal static void InvalidateAllStage4Caches()
        {
            ZombieWatcherCoarseGrid.Invalidate();
            TargetOccupancyGrid.Invalidate();
            Physics1uGrid.Invalidate();
            ActiveUpdateEntityManager.Invalidate();
            ZombieSimulationLodManager.Invalidate();
            PrecomputedPerceptionManager.Invalidate();
            HumanUnitDeathDiag.Reset();
            DeterministicPathfindingPatch.InvalidateAllCachedData();
            AdaptivePhysicsStepPatch.Reset();
            ZombieMidpointCanceller.Reset();
            SwarmAlgorithmicOptManager.Invalidate();
            FireOnUpdateDeterministicPatch.ResetFadeStates();
            SpriteDeathLiftIsolationPatch.Reset();
            StaticEntityDisposeGridSyncPatch.Reset();
            DeterministicSewerGateTeleportPatch.Reset();
            DXHelperTaskExecuteOnlyAfterTimePatch.ResetCache();
            Core.GameBridge.ResetDeterministicEnhancerCache();
            ResetPhys2DiagCounters();
            SyncedDynamicBodyCount = 0;
        }

        private static MethodInfo _setPlayerModeMethod;
        private static int _lastLoggedPlayerMode = -1;

        /// <summary>
        /// Switches ZXGame's ZXPlayerModeType. Multiplayer makes CMovable compute paths synchronously
        /// on the logic thread (DXWorldGrid.FindPath) instead of the nondeterministic background queue.
        /// </summary>
        public static void SetEngineMultiplayerMode(bool multiplayer)
        {
            try
            {
                if (_setPlayerModeMethod == null)
                {
                    _setPlayerModeMethod = AccessTools.Method(GameBridge.TypeZXGame,
                        ObfuscatedSymbols.Method_ZXGame_SetPlayerMode);
                }
                if (_setPlayerModeMethod == null) return;

                int modeInt = multiplayer ? 1 : 0;
                var paramType = _setPlayerModeMethod.GetParameters()[0].ParameterType;
                object mode = Enum.ToObject(paramType, modeInt);
                _setPlayerModeMethod.Invoke(null, new[] { mode });
                if (_lastLoggedPlayerMode != modeInt || ModLogger.IsVerbose)
                {
                    _lastLoggedPlayerMode = modeInt;
                    ModLogger.Info($"[LockstepClock] ZXPlayerModeType set to {(multiplayer ? "Multiplayer" : "Singleplayer")}.");
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] SetEngineMultiplayerMode failed: {ex.Message}");
            }
        }

        [ThreadStatic] internal static int InBehaviourRunDepth;
        internal static bool IsInBehaviourRun => InBehaviourRunDepth > 0;

        private static int _guidAuditLogCount;

        public const int DeterministicFireFadeTotalTicks = 34;

        /// <summary>
        /// Pure deterministic step for Fire finish-fade countdown (replacing frame-dependent
        /// SceneObject.Opacity &lt;= 0f polling for TrapPetrol / Fire pool free).
        /// </summary>
        public static float StepDeterministicFireFadeCountdown(ref int remainingTicks, float initialOpacity, out bool shouldFreeAndDispose)
        {
            if (remainingTicks <= 0)
            {
                float op = (initialOpacity > 0f && initialOpacity < 0.999f) ? initialOpacity : 1f;
                remainingTicks = Math.Max(1, Math.Min(DeterministicFireFadeTotalTicks, (int)Math.Ceiling(op / 0.03f)));
            }
            remainingTicks--;
            if (remainingTicks <= 0)
            {
                remainingTicks = 0;
                shouldFreeAndDispose = true;
                return 0f;
            }
            shouldFreeAndDispose = false;
            return remainingTicks * (1f / DeterministicFireFadeTotalTicks);
        }

        private static void AuditUnexpectedNextSyncedGuid(ulong id)
        {
            if (!Sync.CoopSessionManager.IsInSyncedLevel) return;
            if (!Testing.TestHarnessConfig.Enabled && !Testing.TestHarnessConfig.ForcePerfDiag) return;
            if (Commands.CommandExecutor.IsReplayingCommand) return;
            if (Interlocked.Increment(ref _guidAuditLogCount) <= 64)
            {
                ModLogger.Warn(
                    $"[GuidAudit] Non-command NextSyncedGuid id=0x{id:X} tick={CurrentSimTick} thr={Thread.CurrentThread.ManagedThreadId} " +
                    $"bucket=0x{CurrentSpawnerGuidBucket:X} proj={IsInProjectileGuidContext} cmdOrd={CurrentTickCommandOrdinal} " +
                    $"stack={Environment.StackTrace}");
            }
        }

        public static ulong NextSyncedGuid()
        {
            while (true)
            {
                long next = Interlocked.Increment(ref _syncedEntityIdCounter);
                if ((next & 0x80000000L) == 0L)
                {
                    ulong id = (ulong)next;
                    AuditUnexpectedNextSyncedGuid(id);
                    return id;
                }
                long jumped = SkipNegativeLow32Id(next);
                if (Interlocked.CompareExchange(ref _syncedEntityIdCounter, jumped, next) == next)
                {
                    ulong id = (ulong)jumped;
                    AuditUnexpectedNextSyncedGuid(id);
                    return id;
                }
            }
        }

        public static void EnterProjectileGuidContext() => _projectileGuidDepth++;
        public static void ExitProjectileGuidContext() { if (_projectileGuidDepth > 0) _projectileGuidDepth--; }
        public static bool IsInProjectileGuidContext => _projectileGuidDepth > 0;

        public static ulong NextSyncedProjectileGuid()
        {
            while (true)
            {
                long next = Interlocked.Increment(ref _syncedProjectileIdCounter);
                if ((next & 0x80000000L) == 0L)
                    return 0x4000000000000000UL | ((ulong)next & 0x1FFFFFFFFFFFFFFFUL);
                long jumped = SkipNegativeLow32Id(next);
                if (Interlocked.CompareExchange(ref _syncedProjectileIdCounter, jumped, next) == next)
                    return 0x4000000000000000UL | ((ulong)jumped & 0x1FFFFFFFFFFFFFFFUL);
            }
        }

        // Per-spawner deterministic entity ID sub-space:
        //   Bits 63..61 = 011 (0x6000000000000000UL):
        //     - Bit 63 == 0 => included in StateHasher, PosDriftSync, ControlServer, and save files.
        //     - Bits 63..62 == 01 => excluded from _syncedEntityIdCounter / hostMaxId calibration.
        //     - Bit 61 == 1 => disjoint from NextSyncedProjectileGuid (0x4000..., Bit 61 == 0).
        //   Bits 60..28 = 33-bit SplitMix64 bucket derived from owner spawner Entity.ID (with bucket Bit 3
        //                 cleared so GUID Bit 31 is always 0 and DXEntity.HashCode = (int)ID >= 0).
        //   Bits 27..0  = 28-bit monotonic per-spawner counter (up to 268M GUIDs per spawner).
        // Isolating each CUnitGenerator / CInfectionNest / InfectedHole / DoomBuilding / infected
        // building into its own ID stream ensures a 1-entity spawn difference in one nest can never
        // shift wave zombie IDs or player building IDs across the rest of the map.
        public const ulong SpawnerScopedGuidPrefix = 0x6000000000000000UL;
        public const ulong SpawnerScopedGuidMask   = 0xE000000000000000UL;
        private const int MaxSpawnerGuidScopeDepth = 8;
        private static readonly object _causalBucketSync = new object();
        private static readonly Dictionary<ulong, int> _causalBucketCounters = new Dictionary<ulong, int>(4096);
        private static readonly Dictionary<ulong, int> _entityBirthSimTicks = new Dictionary<ulong, int>(16384);
        [ThreadStatic] private static ulong[] _spawnerGuidScopeStack;
        [ThreadStatic] private static int _spawnerGuidScopeDepth;
        [ThreadStatic] private static int _syncedGuidGrantDepth;
        [ThreadStatic] public static ulong AmbientUpdatingEntityId;
        [ThreadStatic] public static ulong AmbientDamagedEntityId;
        [ThreadStatic] public static int CurrentTickCommandOrdinal;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void EnterSyncedGuidGrant() => _syncedGuidGrantDepth++;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ExitSyncedGuidGrant()
        {
            if (_syncedGuidGrantDepth > 0)
                _syncedGuidGrantDepth--;
        }

        public static bool IsInSyncedGuidGrant => _syncedGuidGrantDepth > 0;

        public static bool IsCausalScopedGuid(ulong id) => (id & SpawnerScopedGuidMask) == SpawnerScopedGuidPrefix;

        public static bool TryDecodeCausalGuid(ulong id, out ulong bucket33, out int seq28)
        {
            if ((id & SpawnerScopedGuidMask) == SpawnerScopedGuidPrefix)
            {
                bucket33 = ((id >> 28) & 0x1FFFFFFFFUL) & ~0x8UL;
                if (bucket33 == 0UL) bucket33 = 1UL;
                seq28 = (int)(id & 0x0FFFFFFFUL);
                return true;
            }
            bucket33 = 0UL;
            seq28 = 0;
            return false;
        }

        public static int GetCausalBucketWatermark(ulong bucket33)
        {
            ulong clean = (bucket33 & 0x1FFFFFFFFUL) & ~0x8UL;
            if (clean == 0UL) clean = 1UL;
            lock (_causalBucketSync)
            {
                return _causalBucketCounters.TryGetValue(clean, out int cur) ? cur : 0;
            }
        }

        public static void AdvanceCausalBucketWatermark(ulong id)
        {
            if (!TryDecodeCausalGuid(id, out ulong bucket33, out int seq28) || seq28 <= 0)
                return;
            lock (_causalBucketSync)
            {
                if (!_causalBucketCounters.TryGetValue(bucket33, out int cur) || seq28 > cur)
                    _causalBucketCounters[bucket33] = seq28;
            }
        }

        public static void RecordEntityBirthTick(ulong id, int simTick)
        {
            if (id == 0UL || (id & 0x8000000000000000UL) != 0UL || (id & SpawnerScopedGuidMask) == 0x4000000000000000UL)
                return;
            lock (_causalBucketSync)
            {
                _entityBirthSimTicks[id] = simTick;
            }
        }

        public static void RemoveEntityBirthTick(ulong id)
        {
            if (id == 0UL || (id & 0x8000000000000000UL) != 0UL)
                return;
            lock (_causalBucketSync)
            {
                _entityBirthSimTicks.Remove(id);
            }
        }

        public static bool TryGetEntityBirthTick(ulong id, out int birthTick)
        {
            lock (_causalBucketSync)
            {
                return _entityBirthSimTicks.TryGetValue(id, out birthTick);
            }
        }

        internal static ulong FoldSpawnerBucket33(ulong spawnerEntityId)
        {
            ulong z = spawnerEntityId + 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            ulong b = (z & 0x1FFFFFFFFUL) & ~0x8UL; // Keep GUID Bit 31 (bucket Bit 3 << 28) == 0
            return b != 0UL ? b : 1UL;
        }

        internal static ulong FoldLevelEventGuidBucket(int eventId, int simTick)
        {
            ulong z = 0x4C56455654424B54UL ^ ((ulong)(uint)eventId * 0x9E3779B97F4A7C15UL) ^ (uint)simTick;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            ulong b = (z & 0x1FFFFFFFFUL) & ~0x8UL;
            return b != 0UL ? b : 1UL;
        }

        internal static ulong FoldSystemTickGuidBucket(int simTick)
        {
            ulong z = 0x5359535449434B31UL ^ ((ulong)(uint)simTick * 0x9E3779B97F4A7C15UL);
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            ulong b = (z & 0x1FFFFFFFFUL) & ~0x8UL;
            return b != 0UL ? b : 1UL;
        }

        /// <summary>
        /// Folds a synchronized player/system command's deterministic parameters into a 33-bit
        /// SpawnerScopedGuid bucket (with Bit 3 cleared so GUID Bit 31 == 0). Isolating command
        /// entity allocations (PlaceBuilding, Mayor bonuses, Inn mercenaries, overflow pickables)
        /// into a per-command bucket prevents a rejected command on one peer (e.g. a 1-gold race
        /// or local terrain obstruction) from shifting _syncedEntityIdCounter for all future spawns.
        /// </summary>
        internal static ulong FoldCommandGuidBucket(int targetTick, byte playerId, byte cmdType, int cmdId, System.Drawing.PointF pos, ulong firstExecId, int cmdOrdinalInTick = 0)
        {
            int qx = float.IsNaN(pos.X) || float.IsInfinity(pos.X) ? 0 : (int)Math.Round(pos.X * 16.0f);
            int qy = float.IsNaN(pos.Y) || float.IsInfinity(pos.Y) ? 0 : (int)Math.Round(pos.Y * 16.0f);
            ulong z = 0x434D444755494431UL;
            z ^= (((ulong)(uint)targetTick << 16) | (ushort)cmdOrdinalInTick) * 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z ^= ((ulong)playerId << 40) | ((ulong)cmdType << 32) | (uint)cmdId;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= (((ulong)(uint)qx << 32) | (uint)qy) ^ (firstExecId * 0xD6E8FEB86659FD93UL);
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z ^= z >> 31;
            ulong b = (z & 0x1FFFFFFFFUL) & ~0x8UL;
            return b != 0UL ? b : 1UL;
        }

        internal static ulong CurrentSpawnerGuidBucket
        {
            get
            {
                if (InVisualVfxContext || InAudioContext || LoadingLevel)
                    return 0UL;

                int depth = _spawnerGuidScopeDepth;
                var stack = _spawnerGuidScopeStack;
                if (depth > 0 && stack != null)
                {
                    int idx = depth <= MaxSpawnerGuidScopeDepth ? depth - 1 : MaxSpawnerGuidScopeDepth - 1;
                    if (stack[idx] != 0UL)
                        return stack[idx];
                }

                ulong ambientEnt = AmbientUpdatingEntityId;
                if (ambientEnt != 0UL && (ambientEnt & 0x8000000000000000UL) == 0UL)
                    return FoldSpawnerBucket33(ambientEnt);

                ulong damagedEnt = AmbientDamagedEntityId;
                if (damagedEnt != 0UL && (damagedEnt & 0x8000000000000000UL) == 0UL)
                    return FoldSpawnerBucket33(damagedEnt);

                if (Sync.CoopSessionManager.IsInSyncedLevel || Testing.DeterministicReplayVerifier.IsRunning)
                    return FoldSystemTickGuidBucket(CurrentSimTick);

                return 0UL;
            }
        }

        internal static void PushSpawnerGuidScopeByEntity(ulong spawnerEntityId)
        {
            PushSpawnerGuidBucket(FoldSpawnerBucket33(spawnerEntityId));
        }

        internal static void PushSpawnerGuidBucket(ulong bucket33)
        {
            ulong clean = (bucket33 & 0x1FFFFFFFFUL) & ~0x8UL;
            if (clean == 0UL) clean = 1UL;
            var stack = _spawnerGuidScopeStack;
            if (stack == null)
            {
                stack = new ulong[MaxSpawnerGuidScopeDepth];
                _spawnerGuidScopeStack = stack;
            }
            int idx = _spawnerGuidScopeDepth;
            _spawnerGuidScopeDepth = idx + 1;
            if (idx < MaxSpawnerGuidScopeDepth)
                stack[idx] = clean;
        }

        internal static void PopSpawnerGuidScope()
        {
            int depth = _spawnerGuidScopeDepth;
            if (depth <= 0) return;
            depth--;
            _spawnerGuidScopeDepth = depth;
            if (depth < MaxSpawnerGuidScopeDepth && _spawnerGuidScopeStack != null)
                _spawnerGuidScopeStack[depth] = 0UL;
        }

        internal static ulong AllocateCausalGuidInBucket(ulong bucket33)
        {
            ulong clean = (bucket33 & 0x1FFFFFFFFUL) & ~0x8UL;
            if (clean == 0UL) clean = 1UL;
            var game = DXGame.Current;
            lock (_causalBucketSync)
            {
                _causalBucketCounters.TryGetValue(clean, out int cur);
                for (int attempt = 0; attempt < 64; attempt++)
                {
                    cur++;
                    if ((uint)cur > 0x0FFFFFFFu)
                    {
                        _causalBucketCounters[clean] = cur;
                        return NextSyncedGuid();
                    }
                    ulong candidate = SpawnerScopedGuidPrefix | (clean << 28) | (uint)cur;
                    if (game == null || game.GetEntityByID(candidate) == null)
                    {
                        _causalBucketCounters[clean] = cur;
                        return candidate;
                    }
                }
                _causalBucketCounters[clean] = cur;
            }
            return NextSyncedGuid();
        }

        internal static bool TryNextSpawnerScopedGuid(out ulong guid)
        {
            ulong bucket = CurrentSpawnerGuidBucket;
            if (bucket != 0UL)
            {
                guid = AllocateCausalGuidInBucket(bucket);
                return true;
            }
            guid = 0UL;
            return false;
        }

        public static ulong NextLocalUiGuid()
        {
            long next = Interlocked.Increment(ref _localUiIdCounter);
            return 0x8000000000000000UL | ((ulong)next & 0x7FFFFFFFUL);
        }

        public static DXRandom GetSyncedGlobalRandom()
        {
            if (_syncedGlobalRandom == null)
            {
                _syncedGlobalRandom = new DXRandom(_syncedRandomSeed);
            }
            return _syncedGlobalRandom;
        }

        /// <summary>
        /// Fixed-seed RNG for Global draws made OUTSIDE the logic tick (physics callbacks, scene
        /// updates). DXRandom.Global is [ThreadStatic] and seeded from new Random(), so without this
        /// those draws are nondeterministic between processes. Kept separate from the logic stream so
        /// render-frame counts can never shift the simulation's random sequence.
        /// </summary>
        public static DXRandom GetAuxGlobalRandom()
        {
            if (_auxGlobalRandom == null)
            {
                _auxGlobalRandom = new DXRandom(unchecked(_syncedRandomSeed ^ 0x5EEDBEEF));
            }
            return _auxGlobalRandom;
        }

        /// <summary>
        /// Separate fixed-seed stream for pure rendering-phase draws. Keeping it apart from the
        /// physics stream means frame/viewport-dependent visual randomness can never shift the
        /// random sequence consumed by deterministic simulation callbacks.
        /// </summary>
        public static DXRandom GetRenderGlobalRandom()
        {
            if (_renderGlobalRandom == null)
            {
                _renderGlobalRandom = new DXRandom(unchecked(_syncedRandomSeed ^ 0x1234ABCD));
            }
            return _renderGlobalRandom;
        }

        private static DXRandom _syncedSceneRandom = new DXRandom(0x517CC1B7);

        /// <summary>
        /// Dedicated synced RNG backing DXScene.GlobalRandom (and DXLinq.RandomElement / DXHelper_Random)
        /// during deterministic simulation and level loading, keeping it isolated from render-thread draws.
        /// </summary>
        public static DXRandom GetSyncedSceneRandom()
        {
            if (_syncedSceneRandom == null)
            {
                _syncedSceneRandom = new DXRandom(unchecked(_syncedRandomSeed ^ 0x517CC1B7));
            }
            return _syncedSceneRandom;
        }

        public static int SyncedRandomSeed => _syncedRandomSeed;

        internal enum RngDomainTag : byte
        {
            None                = 0,
            EntityUpdate        = 1,
            BehaviourRun        = 2,
            SystemUpdate        = 3,
            PhysicsCallback     = 4,
            CommandReplay       = 5,
            LevelLoad           = 6,
            PostCallback        = 7,
            CommandDamage       = 8,
            ZombieBehaviourRun  = 9,
            NoiseActivityDetect = 10,
            SewerTeleport       = 11
        }

        internal struct RngScopeFrame
        {
            public ulong ScopeId;
            public uint DrawCounter;
            public RngDomainTag Domain;
        }

        private const int MaxRngScopeDepth = 8;
        private static int _behaviourResetGeneration;
        [ThreadStatic] private static int _behaviourResetGenerationOnThread;
        private static readonly Dictionary<Type, DXRandom> _sharedBehaviourRandoms = new Dictionary<Type, DXRandom>();
        private static DXRandom[] _sharedBehaviourRandomArray = Array.Empty<DXRandom>();
        private static readonly object _behaviourSync = new object();
        private static int _lastReanchoredSimTick = -1;
        [ThreadStatic] private static RngScopeFrame[] _rngScopeStack;
        [ThreadStatic] private static int _rngScopeDepth;

        internal static DXRandom RenderGlobalRandomRaw => _renderGlobalRandom;

        internal static bool HasActiveRngScope
        {
            get
            {
                if (InAudioContext || InVisualVfxContext || LoadingLevel) return false;
                int depth = _rngScopeDepth;
                var stack = _rngScopeStack;
                if (depth <= 0 || stack == null) return false;
                int idx = depth <= MaxRngScopeDepth ? depth - 1 : MaxRngScopeDepth - 1;
                return stack[idx].ScopeId != 0UL;
            }
        }

        internal static void PushRngScope(ulong scopeId, RngDomainTag domain)
        {
            var stack = _rngScopeStack;
            if (stack == null)
            {
                stack = new RngScopeFrame[MaxRngScopeDepth];
                _rngScopeStack = stack;
            }
            int idx = _rngScopeDepth;
            _rngScopeDepth = idx + 1;
            if (idx < MaxRngScopeDepth)
            {
                stack[idx] = new RngScopeFrame
                {
                    ScopeId = scopeId,
                    DrawCounter = 0u,
                    Domain = domain
                };
            }
        }

        internal static void PopRngScope()
        {
            int depth = _rngScopeDepth;
            if (depth <= 0) return;
            depth--;
            _rngScopeDepth = depth;
            if (depth < MaxRngScopeDepth && _rngScopeStack != null)
                _rngScopeStack[depth] = default;
        }

        /// <summary>
        /// M1: ZXCommand.#=zEJihvZ1Lcs9a evaluates 4 VisibleCells-gated VFX argument draws inside
        /// the CommandReplay scope immediately before calling VisualEffects.#=zyruJg$0=. Resetting
        /// DrawCounter from 1..4 back to 0 on entering #=zyruJg$0= keeps CommandReplay.DrawCounter
        /// identical (0) between viewing and non-viewing peers for subsequent projectile/callback scopes.
        /// </summary>
        internal static void RewindCommandReplayVfxArgDrawsIfAtStart()
        {
            int depth = _rngScopeDepth;
            if (depth <= 0 || InAudioContext || InVisualVfxContext || LoadingLevel)
                return;
            var stack = _rngScopeStack;
            if (stack == null)
                return;
            int idx = depth <= MaxRngScopeDepth ? depth - 1 : MaxRngScopeDepth - 1;
            if (stack[idx].Domain == RngDomainTag.CommandReplay
                && stack[idx].DrawCounter > 0u
                && stack[idx].DrawCounter <= 4u)
            {
                stack[idx].DrawCounter = 0u;
            }
        }

        public static void EnterEntityBehaviourRngScope(ulong entityId)
        {
            PushRngScope(entityId, RngDomainTag.BehaviourRun);
        }

        public static void ExitEntityBehaviourRngScope()
        {
            PopRngScope();
        }

        /// <summary>
        /// Captures the active entity RngScope (salted by the caller's draw counter so multiple
        /// deferred callbacks queued by the same entity in one tick get distinct deterministic streams).
        /// </summary>
        internal static bool TryCaptureCurrentRngScopeForCallback(out ulong callbackScopeId)
        {
            callbackScopeId = 0UL;
            int depth = _rngScopeDepth;
            if (depth <= 0 || InAudioContext || InVisualVfxContext || LoadingLevel)
                return false;
            var stack = _rngScopeStack;
            if (stack == null)
                return false;
            int idx = depth <= MaxRngScopeDepth ? depth - 1 : MaxRngScopeDepth - 1;
            ulong baseId = stack[idx].ScopeId;
            if (baseId == 0UL)
                return false;
            uint seq = ++stack[idx].DrawCounter;
            callbackScopeId = baseId ^ ((ulong)seq << 40);
            if (callbackScopeId == 0UL)
                callbackScopeId = baseId;
            return true;
        }

        internal static bool TryNextScopedRandomUInt(out uint value)
        {
            int depth = _rngScopeDepth;
            if (depth <= 0 || InAudioContext || InVisualVfxContext || LoadingLevel)
            {
                value = 0u;
                return false;
            }
            var stack = _rngScopeStack;
            if (stack == null)
            {
                value = 0u;
                return false;
            }
            int idx = depth <= MaxRngScopeDepth ? depth - 1 : MaxRngScopeDepth - 1;
            ulong scopeId = stack[idx].ScopeId;
            if (scopeId == 0UL)
            {
                value = 0u;
                return false;
            }

            uint drawIdx = ++stack[idx].DrawCounter;
            RngDomainTag domain = stack[idx].Domain;
            ulong domainTag = (ulong)(domain == RngDomainTag.ZombieBehaviourRun ? RngDomainTag.BehaviourRun : domain) << 56;
            uint tick = (uint)(DXGame.Current?.IAIterationInt ?? 0);
            // Bucket zombie idle/roam behaviour RNG into per-entity phase-staggered 16-tick (~533ms) epochs
            // so a 1..3-tick arrival or AsyncPosAlign transit offset on heterogeneous CPUs still draws the
            // same idle/roam decision and offset instead of amplifying into a permanent map-wide roam epidemic.
            uint effTick = domain == RngDomainTag.ZombieBehaviourRun
                ? ((tick + ((uint)((scopeId * 0x9E3779B97F4A7C15UL) >> 48) & 15u)) >> 4)
                : tick;
            ulong z = (scopeId ^ domainTag)
                + ((ulong)unchecked((uint)_syncedRandomSeed) << 32)
                + (ulong)effTick * 0x9E3779B97F4A7C15UL
                + (ulong)drawIdx * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z = z ^ (z >> 31);
            value = (uint)(z >> 32);
            return true;
        }

        public static bool TryNextEntityBehaviourRandomUInt(out uint value)
        {
            return TryNextScopedRandomUInt(out value);
        }

        private static uint MixTickSeed(int baseSeed, int tick, uint streamSalt)
        {
            uint h = unchecked((uint)baseSeed) ^ unchecked((uint)tick * 0x9E3779B9u) ^ streamSalt;
            h ^= h >> 16;
            h *= 0x85EBCA6Bu;
            h ^= h >> 13;
            h *= 0xC2B2AE35u;
            h ^= h >> 16;
            return h != 0u ? h : 1u;
        }

        /// <summary>
        /// Deterministically re-anchors the shared simulation PRNG instances and construction counter
        /// at the start of each simulation tick in O(1), isolating local 1-tick combat/projectile
        /// variance from propagating into map-wide global RNG draws. Behaviour RNG draws inside
        /// ZXBehaviour.Run() are further isolated per entity ID via ZXBehaviourRunRngScopePatch.
        /// </summary>
        public static void ReanchorSimulationRngForTick(int tick)
        {
            if (!IsDeterministicModeActive || LoadingLevel || tick < 0 || _lastReanchoredSimTick == tick)
                return;
            _lastReanchoredSimTick = tick;

            DXRandomCtorPatch.ResetSimCounterForTick(tick);

            int baseSeed = _syncedRandomSeed;
            DXRandomCtorPatch.ReseedInstance(GetSyncedGlobalRandom(), MixTickSeed(baseSeed, tick, 0x9E3779B9u));
            DXRandomCtorPatch.ReseedInstance(GetAuxGlobalRandom(), MixTickSeed(baseSeed, tick, 0x5EEDBEEFu));
            DXRandomCtorPatch.ReseedInstance(GetSyncedSceneRandom(), MixTickSeed(baseSeed, tick, 0x517CC1B7u));

            var level = DXLevel.Current;
            if (level?.Random != null)
                DXRandomCtorPatch.ReseedInstance(level.Random, MixTickSeed(baseSeed, tick, 0x243F6A88u));
        }

        /// <summary>
        /// Deterministically seeds DXLevel.Current.Random for ZXGame.ShowMayorSelection from
        /// (SyncedRandomSeed, mayorLevel) so every peer rolls identical male/female mayor choices
        /// regardless of wall-clock ExecuteWithDelay(6000) or modal-retry tick skew.
        /// </summary>
        public static void ReseedLevelRandomForMayorSelection(int mayorLevel)
        {
            var level = DXLevel.Current;
            if (!IsDeterministicModeActive || level?.Random == null) return;
            uint seed = MixTickSeed(_syncedRandomSeed, mayorLevel, 0x4D415952u);
            DXRandomCtorPatch.ReseedInstance(level.Random, seed);
            ModLogger.Info($"[MayorSync] Seeded DXLevel.Random deterministically for Mayor level={mayorLevel} (baseSeed={_syncedRandomSeed}, drawSeed=0x{seed:X8}).");
        }

        /// <summary>Re-anchors DXLevel.Current.Random back to the current simulation tick stream.</summary>
        public static void ReanchorLevelRandomToCurrentTick()
        {
            var level = DXLevel.Current;
            if (!IsDeterministicModeActive || level?.Random == null) return;
            int tick = DXGame.Current?.IAIterationInt ?? 0;
            DXRandomCtorPatch.ReseedInstance(level.Random, MixTickSeed(_syncedRandomSeed, tick, 0x243F6A88u));
        }

        /// <summary>
        /// DXBehaviour&lt;TData&gt;._GlobalRandom is [ThreadStatic], and DXGame.UpdateGameLogic runs each
        /// tick's _TaskLogic on an arbitrary ThreadPool worker thread. Giving each worker its own new
        /// DXRandom(seed) would restart or interleave per-thread sequences whenever ThreadPool picks a
        /// different worker across ticks/processes. Bind every worker thread to the SAME per-type shared
        /// DXRandom instance (safe because IsIADeterministic runs _TaskLogic sequentially under WaitForGameLogic).
        /// </summary>
        public static void EnsureBehaviourRandomOnCurrentThread()
        {
            int gen = Volatile.Read(ref _behaviourResetGeneration);
            if (_behaviourResetGenerationOnThread == gen) return;
            _behaviourResetGenerationOnThread = gen;

            try
            {
                lock (_behaviourSync)
                {
                    if (_sharedBehaviourRandoms.Count == 0) return;
                    foreach (var kv in _sharedBehaviourRandoms)
                    {
                        try
                        {
                            AccessTools.Field(kv.Key, "_Seed")?.SetValue(null, _syncedRandomSeed);
                            AccessTools.Field(kv.Key, "_GlobalRandom")?.SetValue(null, kv.Value);
                        }
                        catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] EnsureBehaviourRandomOnCurrentThread failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Resets the shared deterministic DXRandom instance for every closed DXBehaviour&lt;TData&gt;
        /// generic type and bumps the generation counter so the active _TaskLogic thread rebinds to it.
        /// </summary>
        public static void ResetBehaviourRandom(int seed)
        {
            try
            {
                var asm = Core.GameBridge.GameAssembly;
                if (asm == null) return;

                Type open = typeof(DXBehaviour<>);
                Type baseData = typeof(DXBehaviourData);
                int resetCount = 0;

                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException rtle) { types = rtle.Types; }

                lock (_behaviourSync)
                {
                    _sharedBehaviourRandoms.Clear();
                    int idx = 0;
                    foreach (var t in types)
                    {
                        if (t == null || t.IsAbstract || t.IsGenericTypeDefinition || !baseData.IsAssignableFrom(t))
                            continue;
                        try
                        {
                            Type closed = open.MakeGenericType(t);
                            var shared = new DXRandom(unchecked(seed ^ (idx * 0x45D9F3B)));
                            _sharedBehaviourRandoms[closed] = shared;
                            AccessTools.Field(closed, "_Seed")?.SetValue(null, seed);
                            AccessTools.Field(closed, "_GlobalRandom")?.SetValue(null, shared);
                            idx++;
                            resetCount++;
                        }
                        catch { /* closed generic not constructible for this T — skip */ }
                    }
                    var arr = new DXRandom[_sharedBehaviourRandoms.Count];
                    _sharedBehaviourRandoms.Values.CopyTo(arr, 0);
                    Volatile.Write(ref _sharedBehaviourRandomArray, arr);
                }

                ModLogger.Info($"[LockstepClock] Reset DXBehaviour<*>.GlobalRandom (types={resetCount}, seed={seed}).");
                Interlocked.Increment(ref _behaviourResetGeneration);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] ResetBehaviourRandom failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Scans all currently loaded entities in the level and sets _syncedEntityIdCounter
        /// strictly above the maximum existing non-UI entity ID so newly spawned entities never collide.
        /// </summary>
        public static void CalibrateEntityIdCounterFromLoadedLevel(int seed)
        {
            long maxId = 100000L;
            long maxProjId = 100000L;
            int loadedTick = DXGame.Current?.IAIterationInt ?? 0;
            lock (_causalBucketSync)
            {
                _causalBucketCounters.Clear();
                _entityBirthSimTicks.Clear();
                if (DXGame.Current?.Entities != null)
                {
                    foreach (var ent in DXGame.Current.Entities)
                    {
                        if (ent == null) continue;
                        ulong hiBits = ent.ID & 0xC000000000000000UL;
                        if ((ent.ID & 0x8000000000000000UL) == 0UL && (ent.ID & SpawnerScopedGuidMask) != 0x4000000000000000UL)
                            _entityBirthSimTicks[ent.ID] = loadedTick;

                        if (hiBits == 0)
                        {
                            if ((long)ent.ID > maxId)
                                maxId = (long)ent.ID;
                        }
                        else if ((ent.ID & SpawnerScopedGuidMask) == 0x4000000000000000UL)
                        {
                            long rawProj = (long)(ent.ID & 0x1FFFFFFFFFFFFFFFUL);
                            if (rawProj > maxProjId)
                                maxProjId = rawProj;
                        }
                        else if ((ent.ID & SpawnerScopedGuidMask) == SpawnerScopedGuidPrefix)
                        {
                            ulong bucket33 = ((ent.ID >> 28) & 0x1FFFFFFFFUL) & ~0x8UL;
                            if (bucket33 == 0UL) bucket33 = 1UL;
                            int seq28 = (int)(ent.ID & 0x0FFFFFFFUL);
                            if (seq28 < 0x0FFFFFFF - 1024)
                            {
                                int nextStart = seq28 + 64;
                                if (!_causalBucketCounters.TryGetValue(bucket33, out int prev) || nextStart > prev)
                                    _causalBucketCounters[bucket33] = nextStart;
                            }
                        }
                    }
                }
            }
            // Stay clear of long.MaxValue: saved IDs are already close to 2^63-1 on late saves.
            long start = maxId > long.MaxValue - 8192L ? long.MaxValue - 8192L : maxId + 1000L;
            _syncedProjectileIdCounter = SkipNegativeLow32Id(
                maxProjId > (long)(0x1FFFFFFFFFFFFFFFUL - 8192UL)
                    ? (long)(0x1FFFFFFFFFFFFFFFUL - 8192UL)
                    : maxProjId + 1000L);
            EnableDeterministicSandbox(seed, start);
        }

        /// <summary>
        /// Resets shared RNG streams right at the start of ZXSystemGameLevel.InitLevel so
        /// MapDrawer terrain generation always sees the exact same deterministic sequence regardless
        /// of draws made during ReadSaveFile.
        /// </summary>
        public static void ResetSyncedRandomStreamsForInitLevel()
        {
            _syncedGlobalRandom = new DXRandom(_syncedRandomSeed);
            _auxGlobalRandom = new DXRandom(unchecked(_syncedRandomSeed ^ 0x5EEDBEEF));
            _syncedSceneRandom = new DXRandom(unchecked(_syncedRandomSeed ^ 0x517CC1B7));
            _lastReanchoredSimTick = -1;
            DXRandomCtorPatch.ResetCounter();
            DeterministicPathfindingPatch.InvalidatePathCache();
            CMovableSpriteProgressSyncPatch.ResetCache();
            InvalidateAllStage4Caches();
        }

        /// <summary>
        /// Called before LoadSaveFileAndEnter. The actual calibration is deferred to the level-load
        /// completion postfix, when the async loader has restored every entity and GameTime.
        /// </summary>
        public static void RequestPostLoadCalibration(int seed, long snapshotEntityIdCounter = 0, bool markLoading = true)
        {
            PendingLoadSeed = seed;
            PendingSnapshotEntityIdCounter = snapshotEntityIdCounter;
            HasPendingPostLoadCalibration = true;
            // Always synchronize LoadingLevel with markLoading so an aborted earlier save load cannot
            // leak LoadingLevel=true into a subsequent New Survival MapGenerator run.
            LoadingLevel = markLoading;
            AllowPhysicsThisFrame = false;
            DXGame.LastGameTimeIAUpdate = 0.0;
            DXPhysicWorld.LastGameTimeUpdatePhysics = 0.0;
        }

        internal static void ClearLoadingFlag()
        {
            LoadingLevel = false;
        }

        /// <summary>
        /// Applies the full deterministic baseline to a loaded level (synced entity ID counter,
        /// sorted entity/physics lists, seeded RNGs, cleared path cache, aligned logic/physics
        /// clocks, normalized CMovable speeds & body velocity/force, and frozen camera intro).
        /// Called symmetrically on both Host and Client.
        /// </summary>
        public static void ApplyDeterministicLevelBaseline(int seed, long snapshotCounter = 0)
        {
            // Decode Stage-C script payload once and reuse it across pre-calibration clock restore
            // and full post-sort deterministic state restore.
            bool hasSavedPayload = TryReadSavedPayload(out var savedPayload);
            if (hasSavedPayload)
                ApplySavePayload(savedPayload, DXGame.Current, restoreSeed: false, restoreCountersFromMax: false, restoreClocksAndPhysics: true, restoreMtStates: false, restoreEntitiesAndPhysics: false);
            CalibrateEntityIdCounterFromLoadedLevel(seed);

            // A Client adopts the Host's snapshot-time counter so entities spawned on either side
            // after the snapshot share one ID space. Only move forward, never rewind below loaded IDs.
            if (snapshotCounter > _syncedEntityIdCounter)
                _syncedEntityIdCounter = SkipNegativeLow32Id(snapshotCounter);
            RenderVisualInterpolationPatch.Reset();
            InvalidateAllStage4Caches();
            LoadingLevel = false;

            NormalizeGarrisonedUnits();
            GameBridge.NormalizeBehaviourAndWatcherTargets(DXGame.Current);
            GameBridge.NormalizeAllStructuresRepairState(DXGame.Current);
            GameBridge.SortEntitiesById(rebuildDynamicBodies: true);
            ResetColonistSystem();
            NormalizeMovablesAndPhysicsState();
            GameBridge.SeedLevelRandom(seed);
            ResetBehaviourRandom(seed);
            _lastReanchoredSimTick = -1;
            DXWorldGrid.ResetPathsCached();
            GameBridge.AlignSimulationClocks();
            if (DXGame.Current != null)
                AnchorLogicTimeOrigin(DXGame.Current.IAIteration, DXGame.Current.GameTime);

            bool inLiveSession = Sync.CoopSessionManager.IsSessionActive;
            if (Sync.OneSixTwoZeroZeroManager.IsActive)
            {
                Sync.OneSixTwoZeroZeroCoreInterop.RestoreBurstStatesFromScriptVariables();
                Sync.OneSixTwoZeroZeroManager.RestoreMultiHeroStatesFromScriptVariables();
            }
            if (hasSavedPayload)
            {
                ApplySavePayload(
                    savedPayload,
                    DXGame.Current,
                    restoreSeed: !inLiveSession,
                    restoreCountersFromMax: !inLiveSession,
                    restoreClocksAndPhysics: true,
                    restoreMtStates: true,
                    restoreEntitiesAndPhysics: true);
            }
            SwarmAlgorithmicOptManager.ReconcilePostFinalSwarmOnLoad(DXGame.Current);

            // The 6s opening camera pan is wall-clock driven; on two processes it lands on
            // different frames, changing which cells are "watched" (and thus visibility-driven
            // RNG/sprite work). Freeze it to the save's camera for a reproducible world.
            GameBridge.DisableCameraIntroAnimation();
        }

        /// <summary>
        /// Resets SysColonists' round-robin building cursor and rebuilds its building list in sorted
        /// entity order so wandering colonists pick identical destinations across Host and Client.
        /// </summary>
        private static void ResetColonistSystem()
        {
            try
            {
                var tSys = Core.GameBridge.GameAssembly?.GetType(Core.ObfuscatedSymbols.Type_SysColonists);
                if (tSys == null) return;
                object inst = AccessTools.Method(tSys, Core.ObfuscatedSymbols.Method_SysColonists_GetCurrent)?.Invoke(null, null);
                if (inst == null) return;

                var fCursor = AccessTools.Field(tSys, Core.ObfuscatedSymbols.Field_SysColonists_Cursor);
                int prevCursor = fCursor != null ? (int)fCursor.GetValue(inst) : -1;
                fCursor?.SetValue(inst, 0);
                AccessTools.Method(tSys, Core.ObfuscatedSymbols.Method_SysColonists_RebuildList)?.Invoke(inst, null);

                int count = 0;
                var list = AccessTools.Field(tSys, Core.ObfuscatedSymbols.Field_SysColonists_List)?.GetValue(inst) as System.Collections.IList;
                if (list != null) count = list.Count;
                ModLogger.Info($"[LockstepClock] Reset SysColonists (prevCursor={prevCursor}, buildings={count}).");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] ResetColonistSystem failed: {ex.Message}");
            }
        }

        private static bool _movableMetaInit;
        private static Type _typeCMovable;
        private static FieldInfo _fMovableCachedSpeed;
        private static MethodInfo _mMovableComputeSpeed;

        /// <summary>
        /// Repairs garrisoned units inside CUnitsHolder towers/buildings after level load or mid-game
        /// snapshot reload. During async InitLevel, CUnitsHolder.OnSceneAdded() queues an InvokeOnStartFrame
        /// callback that MainThread can drain before all garrisoned units have been added to DXGame._Entities,
        /// leaving some garrisoned Snipers/Rangers with live Chipmunk bodies (ejected on physics step) or
        /// misaligned 1..4-slot offsets (exact 0.3536 cell shift). Running this once after all entities are
        /// present guarantees identical positions and disabled physics without touching loading-frame queues.
        /// </summary>
        private static void NormalizeGarrisonedUnits()
        {
            try
            {
                var game = DXGame.Current;
                var asm = GameBridge.GameAssembly;
                if (game == null || asm == null) return;

                Type tHolder = asm.GetType(ObfuscatedSymbols.Type_CUnitsHolder);
                if (tHolder == null) return;

                PropertyInfo pUnitsInside = tHolder.GetProperty("UnitsInside", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo mLayoutUnits = AccessTools.Method(tHolder, ObfuscatedSymbols.Method_CUnitsHolder_LayoutUnits, Type.EmptyTypes);
                MethodInfo mGetSel = GameBridge.TypeZXEntity != null
                    ? AccessTools.Method(GameBridge.TypeZXEntity, ObfuscatedSymbols.Method_ZXEntity_GetSelectable, Type.EmptyTypes)
                    : null;
                MethodInfo mUnselect = GameBridge.TypeZXEntity != null
                    ? AccessTools.Method(GameBridge.TypeZXEntity, ObfuscatedSymbols.Method_ZXEntity_Unselect, Type.EmptyTypes)
                    : null;
                PropertyInfo pSelEnabled = mGetSel?.ReturnType?.GetProperty("Enabled", BindingFlags.Public | BindingFlags.Instance);
                if (pUnitsInside == null || mLayoutUnits == null) return;

                var holders = new List<DXComponent>(16);
                foreach (var comp in game.ComponentsOfType(tHolder))
                {
                    if (comp == null || comp.Entity == null || comp.Entity.Disposed) continue;
                    holders.Add(comp);
                }
                if (holders.Count == 0) return;

                holders.Sort((a, b) => a.Entity.ID.CompareTo(b.Entity.ID));
                int normalizedUnits = 0;
                int bodiesRemoved = 0;
                for (int i = 0; i < holders.Count; i++)
                {
                    var holder = holders[i];
                    var units = pUnitsInside.GetValue(holder) as List<DXEntity>;
                    if (units == null || units.Count == 0) continue;

                    for (int u = 0; u < units.Count; u++)
                    {
                        var unit = units[u];
                        if (unit == null || unit.Disposed) continue;
                        bool hadBody = unit.Body != null && unit.Body.Handle != IntPtr.Zero;
                        unit.PhysicsDisabled = true;
                        unit.DeleteBodySafe();
                        if (hadBody) bodiesRemoved++;
                        if (mGetSel != null && pSelEnabled != null && GameBridge.TypeZXEntity.IsInstanceOfType(unit))
                        {
                            object sel = mGetSel.Invoke(unit, null);
                            if (sel != null) pSelEnabled.SetValue(sel, false);
                        }
                        if (mUnselect != null && GameBridge.TypeZXEntity.IsInstanceOfType(unit))
                            mUnselect.Invoke(unit, null);
                        normalizedUnits++;
                    }

                    mLayoutUnits.Invoke(holder, null);
                    for (int u = 0; u < units.Count; u++)
                    {
                        var unit = units[u];
                        if (unit != null && !unit.Disposed)
                            unit.LastPosition = unit.Position;
                    }
                }

                if (normalizedUnits > 0)
                    ModLogger.Info($"[LockstepClock] Normalized {normalizedUnits} garrisoned unit(s) across {holders.Count} CUnitsHolder(s) (bodiesRemoved={bodiesRemoved}).");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] NormalizeGarrisonedUnits failed: {ex.Message}");
            }
        }

        private static FieldInfo _fMovableMass;
        private static FieldInfo _fMovableStopMassA;
        private static FieldInfo _fMovableStopMassB;
        private static FieldInfo _fMovableAppliedMass;
        private static FieldInfo _fMovableFastRunStep;
        private static FieldInfo _fMovableBellFactor;
        private static FieldInfo _fMovablePopNext;
        private static FieldInfo _fMovableMode;
        private static FieldInfo _fMovableDirectPath;
        private static FieldInfo _fMovableTargetPos;
        private static FieldInfo _fMovableLastDestiny;
        private static FieldInfo _fMovablePathList;
        private static FieldInfo _fMovablePendingPathResult;
        private static FieldInfo _fMovableStuckT5;
        private static FieldInfo _fMovableStuckT2;
        private static FieldInfo _fMovableStuckT1;
        private static FieldInfo _fMovableStuckP5;
        private static FieldInfo _fMovableStuckP2;
        private static FieldInfo _fMovableStuckP1;
        private static PropertyInfo _pMovableTimeTargetChanged;
        private static PropertyInfo _pMovableTargetAngle;
        private static PropertyInfo _pMovableWasPathMode;
        private static PropertyInfo _pMovableMinDist;
        private static PropertyInfo _pMovableNTries;
        private static PropertyInfo _pMovableParams;
        private static PropertyInfo _pParamsMass;
        private static PropertyInfo _pParamsRunSpeed;

        private static bool _spriteMetaInit;
        private static MethodInfo _mGetSprite;
        private static FieldInfo _fSpriteCurAnim;
        private static FieldInfo _fSpriteAnimProg;
        private static PropertyInfo _pSpriteTimeAnimStart;
        private static PropertyInfo _pSpriteIsPulled;
        private static Type _typeSpriteAnim;
        private static Type _typeZxAnimEnum;
        private static PropertyInfo _pAnimAction;
        private static PropertyInfo _pAnimSpriteAction;
        private static PropertyInfo _pAnimDuration;
        private static PropertyInfo _pAnimLoop;
        private static PropertyInfo _pAnimReverse;
        private static PropertyInfo _pAnimBackToBeg;

        private static PropertyInfo _pEntityUseFastSer;
        private static MethodInfo _mGetBehaviour;
        private static PropertyInfo _pCBehBehaviour;
        private static PropertyInfo _pBehData;
        private static PropertyInfo _pBDataTargetPos;
        private static PropertyInfo _pBDataStandPos;
        private static PropertyInfo _pBDataLastEnemyPos;
        private static PropertyInfo _pBDataCellActivity;
        private static PropertyInfo _pBDataNPathPoint;
        private static PropertyInfo _pBDataLastSpecAnim;
        private static PropertyInfo _pBDataTargetAngle;
        private static PropertyInfo _pBDataIDAction;
        private static PropertyInfo _pBDataActionPrepared;
        private static FieldInfo _fBDataActionTarget;
        private static FieldInfo _fCmdableTarget;
        private static PropertyInfo _pCmdTargetSerPos;
        private static PropertyInfo _pCmdTargetSerOrigin;
        private static PropertyInfo _pCmdTargetSerSize;
        private static Type _typeProyectile;
        private static PropertyInfo _pProjOrigin;
        private static PropertyInfo _pProjDestiny;
        private static PropertyInfo _pProjLastPostionAngled;
        private static PropertyInfo _pProjDX;
        private static PropertyInfo _pProjDY;
        private static PropertyInfo _pProjDH;
        private static PropertyInfo _pProjDTime;
        private static PropertyInfo _pProjFactorTime;
        private static PropertyInfo _pProjHDestiny;
        private static PropertyInfo _pProjHFactor;
        private static PropertyInfo _pProjFactorBurn;
        private static PropertyInfo _pProjLastH;
        private static PropertyInfo _pProjOriginH;
        private static PropertyInfo _pProjDistanceH;
        private static Type _typeCRallyPoint;
        private static PropertyInfo _pRallyPath;

        private static void EnsureMovableReflectionMeta()
        {
            if (_movableMetaInit) return;
            _movableMetaInit = true;
            _typeCMovable = GameBridge.GameAssembly?.GetType("ZX.Components.CMovable");
            if (_typeCMovable != null)
            {
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                _fMovableCachedSpeed = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_CurrentSpeed, F);
                _mMovableComputeSpeed = AccessTools.Method(_typeCMovable, ObfuscatedSymbols.Method_CMovable_ComputeSpeed, Type.EmptyTypes);
                _fMovableMass = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_BaseMass, F);
                _fMovableStopMassA = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_StopMassA, F);
                _fMovableStopMassB = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_StopMassB, F);
                _fMovableAppliedMass = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_AppliedMass, F);
                _fMovableFastRunStep = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_FastCornerGuard, F);
                _fMovableBellFactor = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_BellFactor, F);
                _fMovablePopNext = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_PopWaypointNextTick, F);
                _fMovableMode = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_MovementMode, F);
                _fMovableDirectPath = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_DirectPathFlag, F);
                _fMovableTargetPos = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_TargetPosition, F);
                _fMovableLastDestiny = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_LastEvaluatedTarget, F);
                _fMovablePathList = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_PathList, F);
                _fMovablePendingPathResult = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_PendingPathResult, F);
                _fMovableStuckT5 = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_StuckTimestamp5s, F);
                _fMovableStuckT2 = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_StuckTimestamp2s, F);
                _fMovableStuckT1 = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_StuckTimestamp1s, F);
                _fMovableStuckP5 = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_StuckPos5s, F);
                _fMovableStuckP2 = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_StuckPos2s, F);
                _fMovableStuckP1 = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_StuckPos1s, F);
                _pMovableTimeTargetChanged = _typeCMovable.GetProperty("TimeTargetPositionChanged", F);
                _pMovableTargetAngle = _typeCMovable.GetProperty("TargetAngle", F);
                _pMovableWasPathMode = _typeCMovable.GetProperty("WasInPathModeLastUpdate", F);
                _pMovableMinDist = _typeCMovable.GetProperty("MinDistanceWithTarget", F);
                _pMovableNTries = _typeCMovable.GetProperty("NTriesToImproveMinDistanceWithTarget", F);
                _pMovableParams = AccessTools.Property(_typeCMovable, "Params");
                if (_pMovableParams != null)
                {
                    _pParamsMass = AccessTools.Property(_pMovableParams.PropertyType, "Mass");
                    _pParamsRunSpeed = AccessTools.Property(_pMovableParams.PropertyType, "RunSpeed");
                }
            }

            if (!_spriteMetaInit)
            {
                _spriteMetaInit = true;
                var asm = GameBridge.GameAssembly;
                if (asm != null)
                {
                    const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    Type tEnt = GameBridge.TypeZXEntity;
                    Type tSpr = asm.GetType("ZX.Components.CSprite");
                    _typeSpriteAnim = asm.GetType("ZX.Components.SpriteAnimation");
                    _mGetSprite = tEnt != null ? AccessTools.Method(tEnt, ObfuscatedSymbols.Method_ZXEntity_GetSprite, Type.EmptyTypes) : null;
                    _pEntityUseFastSer = tEnt?.GetProperty("UseFastSerializing", F);
                    _mGetBehaviour = tEnt != null ? AccessTools.Method(tEnt, ObfuscatedSymbols.Method_ZXEntity_GetBehaviour, Type.EmptyTypes) : null;
                    Type tCBeh = asm.GetType(ObfuscatedSymbols.Type_CBehaviour);
                    _pCBehBehaviour = tCBeh?.GetProperty("Behaviour", F);
                    Type tZxBeh = asm.GetType(ObfuscatedSymbols.Type_ZXBehaviour);
                    _pBehData = tZxBeh?.GetProperty("Data", F);
                    Type tBData = asm.GetType("ZX.Behaviours.BData");
                    if (tBData != null)
                    {
                        _pBDataTargetPos = tBData.GetProperty("TargetPosition", F);
                        _pBDataStandPos = tBData.GetProperty("StandPosition", F);
                        _pBDataLastEnemyPos = tBData.GetProperty("LastEnemyPosition", F);
                        _pBDataCellActivity = tBData.GetProperty("CellActivity", F);
                        _pBDataNPathPoint = tBData.GetProperty("NPathPoint", F);
                        _pBDataLastSpecAnim = tBData.GetProperty("LastSpecialAnimationTime", F);
                        _pBDataTargetAngle = tBData.GetProperty("TargetAngle", F);
                        _pBDataIDAction = tBData.GetProperty("IDAction", F);
                        _pBDataActionPrepared = tBData.GetProperty("ActionPrepared", F);
                        _fBDataActionTarget = tBData.GetField(ObfuscatedSymbols.Field_BData_ActionTarget, F);
                    }
                    Type tCmdable = asm.GetType("ZX.Components.CCommandable");
                    if (tCmdable != null)
                        _fCmdableTarget = tCmdable.GetField(ObfuscatedSymbols.Field_CCommandable_Target, F);
                    Type tCmdTarget = asm.GetType("ZX.Commands.ZXCommandTarget");
                    if (tCmdTarget != null)
                    {
                        _pCmdTargetSerPos = tCmdTarget.GetProperty("SerPosition", F);
                        _pCmdTargetSerOrigin = tCmdTarget.GetProperty("SerOrigin", F);
                        _pCmdTargetSerSize = tCmdTarget.GetProperty("SerSize", F);
                    }
                    _typeProyectile = asm.GetType("ZX.Entities.Proyectile");
                    if (_typeProyectile != null)
                    {
                        _pProjOrigin = _typeProyectile.GetProperty("Origin", F);
                        _pProjDestiny = _typeProyectile.GetProperty("Destiny", F);
                        _pProjLastPostionAngled = _typeProyectile.GetProperty("LastPostionAngled", F);
                        _pProjDX = _typeProyectile.GetProperty("DX", F);
                        _pProjDY = _typeProyectile.GetProperty("DY", F);
                        _pProjDH = _typeProyectile.GetProperty("DH", F);
                        _pProjDTime = _typeProyectile.GetProperty("DTime", F);
                        _pProjFactorTime = _typeProyectile.GetProperty("FactorTime", F);
                        _pProjHDestiny = _typeProyectile.GetProperty("HDestiny", F);
                        _pProjHFactor = _typeProyectile.GetProperty("HFactor", F);
                        _pProjFactorBurn = _typeProyectile.GetProperty("FactorBurn", F);
                        _pProjLastH = _typeProyectile.GetProperty("LastH", F);
                        _pProjOriginH = _typeProyectile.GetProperty("OriginH", F);
                        _pProjDistanceH = _typeProyectile.GetProperty("DistanceH", F);
                    }
                    _typeCRallyPoint = asm.GetType("ZX.Components.CRallyPoint");
                    _pRallyPath = _typeCRallyPoint?.GetProperty("Path", F);
                    if (tSpr != null)
                    {
                        _fSpriteCurAnim = tSpr.GetField(ObfuscatedSymbols.Field_CSprite_CurrentAnim, F);
                        _fSpriteAnimProg = tSpr.GetField(ObfuscatedSymbols.Field_CSprite_AnimProgress, F);
                        _pSpriteTimeAnimStart = tSpr.GetProperty("TimeAnimationStart", F);
                        _pSpriteIsPulled = tSpr.GetProperty("IsPulled", F);
                    }
                    if (_typeSpriteAnim != null)
                    {
                        _pAnimAction = _typeSpriteAnim.GetProperty("Action", F);
                        _pAnimSpriteAction = _typeSpriteAnim.GetProperty("SpriteAction", F);
                        _pAnimDuration = _typeSpriteAnim.GetProperty("Duration", F);
                        _pAnimLoop = _typeSpriteAnim.GetProperty("Loop", F);
                        _pAnimReverse = _typeSpriteAnim.GetProperty("Reverse", F);
                        _pAnimBackToBeg = _typeSpriteAnim.GetProperty("BackToBeginning", F);
                        _typeZxAnimEnum = _pAnimAction?.PropertyType;
                    }
                }
            }
        }

        internal static void NormalizeMovablesAndPhysicsState()
        {
            try
            {
                var game = DXGame.Current;
                if (game?.Entities == null) return;

                EnsureMovableReflectionMeta();

                bool multiFactionCtx = Sync.CoopSessionManager.IsMultiFactionActive && Sync.FactionContextManager.IsInitialized;

                foreach (var e in game.Entities)
                {
                    if (e == null || e.Disposed) continue;

                    if (_typeCMovable != null && _fMovableCachedSpeed != null && _mMovableComputeSpeed != null && e.HasComponents)
                    {
                        var comps = e.Components;
                        if (comps != null)
                        {
                            for (int c = 0; c < comps.Count; c++)
                            {
                                var comp = comps[c];
                                if (comp != null && _typeCMovable.IsInstanceOfType(comp))
                                {
                                    bool pushed = false;
                                    if (multiFactionCtx)
                                    {
                                        byte owner = Sync.FactionOwnershipTracker.GetOwner(e);
                                        if (owner < 1 || owner > 3) owner = 1;
                                        Sync.FactionContextManager.PushContext(owner);
                                        pushed = true;
                                    }
                                    try
                                    {
                                        float spd = (float)_mMovableComputeSpeed.Invoke(comp, null);
                                        _fMovableCachedSpeed.SetValue(comp, spd);
                                        if (multiFactionCtx && _pMovableParams != null)
                                        {
                                            object prms = _pMovableParams.GetValue(comp, null);
                                            if (prms != null)
                                            {
                                                if (_pParamsMass != null && _fMovableMass != null)
                                                {
                                                    float mass = (float)_pParamsMass.GetValue(prms, null);
                                                    _fMovableMass.SetValue(comp, mass);
                                                    _fMovableStopMassA?.SetValue(comp, mass * 500f);
                                                    _fMovableStopMassB?.SetValue(comp, mass * 500f);
                                                    _fMovableAppliedMass?.SetValue(comp, mass);
                                                }
                                                if (_pParamsRunSpeed != null && _fMovableFastRunStep != null)
                                                {
                                                    float runSpd = (float)_pParamsRunSpeed.GetValue(prms, null);
                                                    _fMovableFastRunStep.SetValue(comp, (double)runSpd / 12.0 > 0.30000001192092896);
                                                }
                                            }
                                        }
                                    }
                                    finally
                                    {
                                        if (pushed) Sync.FactionContextManager.PopContext();
                                    }
                                    break;
                                }
                            }
                        }
                    }

                    PointF normPos = e.Position;
                    int baseScaleInt = EffectivePhysicsPosQuantScale;
                    if (baseScaleInt <= 0)
                        baseScaleInt = Testing.TestHarnessConfig.PhysicsQuantScale;
                    if (baseScaleInt > 0 && e.PhysicalType == DXBodyType.Dynamic && (e.ID & 0x8000000000000000UL) == 0UL
                        && IsFinite(normPos.X) && IsFinite(normPos.Y))
                    {
                        double sc = baseScaleInt;
                        double invSc = 1.0 / sc;
                        int nCells = DXWorldGrid.NCells;
                        float maxC = nCells > 1 ? nCells - (float)invSc : float.MaxValue;
                        float qx = QuantizeScalar(normPos.X, sc, invSc);
                        float qy = QuantizeScalar(normPos.Y, sc, invSc);
                        if (nCells > 1)
                        {
                            if (normPos.X >= 0f && qx < 0f) qx = 0f;
                            else if (normPos.X < nCells && qx >= nCells) qx = maxC;
                            if (normPos.Y >= 0f && qy < 0f) qy = 0f;
                            else if (normPos.Y < nCells && qy >= nCells) qy = maxC;
                        }
                        normPos = new PointF(qx, qy);
                        if (e.Position != normPos)
                            e.Position = normPos;
                    }

                    e.LastPosition = normPos;

                    var body = e.Body;
                    if (body != null && body.Handle != IntPtr.Zero && e.PhysicalType != DXBodyType.Static)
                    {
                        body.PhysicVelocity = PointF.Empty;
                        body.PhysicForce = PointF.Empty;
                        body.Velocity = PointF.Empty;
                        body.PhysicPosition = normPos;
                        body.PositionComputed = normPos;
                        body.LastPositionComputed = normPos;
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] NormalizeMovablesAndPhysicsState failed: {ex.Message}");
            }
        }

        internal static void QuantizeAllDynamicBodiesBaseline(int scaleInt)
        {
            if (scaleInt <= 0) return;
            try
            {
                var game = DXGame.Current;
                if (game?.Entities == null) return;
                double sc = scaleInt;
                double invSc = 1.0 / sc;
                int nCells = DXWorldGrid.NCells;
                float maxC = nCells > 1 ? nCells - (float)invSc : float.MaxValue;
                foreach (var e in game.Entities)
                {
                    if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic || (e.ID & 0x8000000000000000UL) != 0UL)
                        continue;
                    PointF p = e.Position;
                    if (!IsFinite(p.X) || !IsFinite(p.Y)) continue;
                    float qx = QuantizeScalar(p.X, sc, invSc);
                    float qy = QuantizeScalar(p.Y, sc, invSc);
                    if (nCells > 1)
                    {
                        if (p.X >= 0f && qx < 0f) qx = 0f;
                        else if (p.X < nCells && qx >= nCells) qx = maxC;
                        if (p.Y >= 0f && qy < 0f) qy = 0f;
                        else if (p.Y < nCells && qy >= nCells) qy = maxC;
                    }
                    var qp = new PointF(qx, qy);
                    if (e.Position != qp) e.Position = qp;
                    e.LastPosition = qp;
                    var body = e.Body;
                    if (body != null && body.Handle != IntPtr.Zero)
                    {
                        body.PhysicPosition = qp;
                        body.PositionComputed = qp;
                        body.LastPositionComputed = qp;
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] QuantizeAllDynamicBodiesBaseline failed: {ex.Message}");
            }
        }

        internal static DeterministicSavePayload CaptureCurrentSavePayload(DXGame game = null)
        {
            // Keep M6 and Stage 5A dormant parked state untouched during live saves (Host-only
            // vanilla autosaves/manual saves must never silently clear _farKinematicEngaged or wake
            // dormant buckets). CaptureDynamicPhysicsEntities substitutes logical on-map coordinates
            // and original collision masks directly, and DXEntity.Body is [ExcludeFromSerialization].
            game = game ?? DXGame.Current;
            var payload = new DeterministicSavePayload();
            if (game != null)
            {
                payload.IAIteration = game.IAIteration;
                payload.IAIterationInt = game.IAIterationInt;
                payload.GameTimeBits = BitConverter.DoubleToInt64Bits(game.GameTime);
            }
            payload.LastGameTimeIAUpdateBits = BitConverter.DoubleToInt64Bits(DXGame.LastGameTimeIAUpdate);
            payload.PhysicsIteration = DXPhysicWorld.Iteration;
            payload.PhysicsNUpdates = DXPhysicWorld.NUpdates;
            payload.PhysicsLastGameTimeUpdateBits = BitConverter.DoubleToInt64Bits(DXPhysicWorld.LastGameTimeUpdatePhysics);
            payload.PhysicsTimeBodyPositionBits = BitConverter.DoubleToInt64Bits(DXPhysicWorld.TimeBodyPosition);
            payload.PhysicsTimeLastBodyPositionBits = BitConverter.DoubleToInt64Bits(DXPhysicWorld.TimeLastBodyPosition);
            payload.PhysicsFactorInterpolationBits = BitConverter.DoubleToInt64Bits(DXPhysicWorld.FactorTimeForInterpolation);
            payload.HasLogicOrigin = _hasLogicOrigin;
            payload.LogicOriginIteration = _logicOriginIteration;
            payload.LogicOriginTimeMsBits = BitConverter.DoubleToInt64Bits(_logicOriginTimeMs);

            payload.SyncedRandomSeed = _syncedRandomSeed;
            payload.SyncedEntityIdCounter = _syncedEntityIdCounter;
            payload.SyncedProjectileIdCounter = _syncedProjectileIdCounter;
            payload.LastReanchoredSimTick = _lastReanchoredSimTick;
            DXRandomCtorPatch.GetSeedCounters(out long simC, out long nonSimC);
            payload.SeedCounter = simC;
            payload.NonSimSeedCounter = nonSimC;

            if (DeterministicSavePayload.RandomStateBlob.TryCapture(_syncedGlobalRandom, out var bSg))
                payload.SyncedGlobal = bSg;
            if (DeterministicSavePayload.RandomStateBlob.TryCapture(_auxGlobalRandom, out var bAux))
                payload.AuxGlobal = bAux;
            if (DeterministicSavePayload.RandomStateBlob.TryCapture(_syncedSceneRandom, out var bScene))
                payload.SyncedScene = bScene;
            if (DeterministicSavePayload.RandomStateBlob.TryCapture(DXLevel.Current?.Random, out var bLvl))
                payload.LevelRandom = bLvl;
            if (DeterministicSavePayload.RandomStateBlob.TryCapture(GameBridge.GetGameStateRandom(), out var bGs))
                payload.GameStateRandom = bGs;

            lock (_behaviourSync)
            {
                if (_sharedBehaviourRandoms.Count > 0)
                {
                    var items = new List<DeterministicSavePayload.NamedRandomState>(_sharedBehaviourRandoms.Count);
                    foreach (var kv in _sharedBehaviourRandoms)
                    {
                        if (kv.Key == null || kv.Value == null) continue;
                        if (DeterministicSavePayload.RandomStateBlob.TryCapture(kv.Value, out var bBeh))
                        {
                            items.Add(new DeterministicSavePayload.NamedRandomState
                            {
                                TypeFullName = kv.Key.FullName ?? kv.Key.Name,
                                State = bBeh
                            });
                        }
                    }
                    items.Sort((a, b) => string.CompareOrdinal(a.TypeFullName, b.TypeFullName));
                    payload.BehaviourRandoms = items;
                }
            }

            GameBridge.EnumerateLevelEventRandoms((idx, evId, rng) =>
            {
                if (DeterministicSavePayload.RandomStateBlob.TryCapture(rng, out var bEv))
                {
                    payload.LevelEventRandoms.Add(new DeterministicSavePayload.EventRandomState
                    {
                        Index = idx,
                        EventId = evId,
                        State = bEv
                    });
                }
            });

            // Materialize any deferred DXEntity.CreateBody() calls queued during paused load/spawn
            // so CaptureDynamicPhysicsEntities never drops dynamic entities due to e.Body == null.
            GameBridge.FlushPhysicsPostMethods();

            CaptureDynamicPhysicsEntities(game, payload.DynamicPhysicsEntities);
            DeterministicPathfindingPatch.ExportFlowStateForSave(out payload.FlowCacheSeeds, out payload.PendingFlowQueryKeys);
            SwarmAlgorithmicOptManager.ExportDeferredMobilizationsForSave(payload.DeferredRoamerMobilizations);
            if (GameBridge.TryCaptureChaseCoarseGrid(out int chaseDim, out int chaseCol, out uint[] chaseMasks))
            {
                payload.HasChaseGrid = true;
                payload.ChaseGridDim = chaseDim;
                payload.ChaseGridCol = chaseCol;
                payload.ChaseGridMasks = chaseMasks;
            }
            FireOnUpdateDeterministicPatch.ExportFadeStatesForSave(game, payload.FireFadeStates);

            return payload;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe int FloatBits(float v) => *(int*)&v;

        private static object FindMovableComponent(DXEntity e)
        {
            if (e == null || !e.HasComponents || _typeCMovable == null) return null;
            var comps = e.Components;
            if (comps == null) return null;
            for (int i = 0; i < comps.Count; i++)
            {
                var c = comps[i];
                if (c != null && _typeCMovable.IsInstanceOfType(c))
                    return c;
            }
            return null;
        }

        private static void CaptureDynamicPhysicsEntities(DXGame game, List<DeterministicSavePayload.DynamicPhysicsEntityState> dest)
        {
            if (game == null || dest == null) return;
            EnsureMovableReflectionMeta();

            IList<DXEntity> entities = GameBridge.GetEntitiesList(game);
            IEnumerable<DXEntity> source = (IEnumerable<DXEntity>)entities ?? game.Entities;
            if (source == null) return;

            foreach (var e in source)
            {
                if (e == null || e.Disposed || !e.InScene) continue;
                if ((e.ID & 0x8000000000000000UL) != 0UL) continue;
                if (e.PhysicalType == DXBodyType.Static) continue;

                bool isProj = _typeProyectile != null && _typeProyectile.IsInstanceOfType(e);
                object mov = FindMovableComponent(e);
                if (e.PhysicalType == DXBodyType.None)
                {
                    if (!isProj && mov == null) continue;
                }
                else if (e.PhysicsDisabled)
                {
                    continue;
                }

                var b = e.Body;
                bool hasBody = b != null && b.Handle != IntPtr.Zero && ReferenceEquals(b.GameEntity, e);
                if (e.PhysicalType != DXBodyType.None && !hasBody) continue;
                if (GameBridge.IsZombieType(e.GetType()) && GameBridge.GetLifeValue(e) <= 0) continue;

                PointF pos = e.Position;
                PointF lastPos = e.LastPosition;
                PointF pPos = hasBody ? b.PhysicPosition : pos;
                PointF pComp = hasBody ? b.PositionComputed : pos;
                PointF lpComp = hasBody ? b.LastPositionComputed : pos;
                PointF pVel = hasBody ? b.PhysicVelocity : PointF.Empty;
                PointF vel = hasBody ? b.Velocity : PointF.Empty;
                PointF pForce = hasBody ? b.PhysicForce : PointF.Empty;
                float pMass = hasBody ? b.PhysicMass : 0f;
                float pAngle = hasBody ? b.PhysicAngle : 0f;
                bool hasShape = hasBody && b.Shape != DXPhysicalShape.None && DeterministicPhysics.DeterministicPhysicsWorld.HasCollisionShape(b);
                uint colMask = hasShape ? b.CollisionMask : uint.MaxValue;
                float idleTime = hasBody && !DeterministicPhysics.DeterministicPhysicsWorld.IsSyntheticBodyHandle(b.Handle)
                    ? NativePhysicsDirectAccessor.ReadIdleTimeIfAwake(b.Handle) : 0f;

                if (hasBody)
                {
                    if (SwarmAlgorithmicOptManager.TryGetParkedRestoreState(e, out uint m6OrigMask, out bool m6RestoreMask))
                    {
                        pPos = pos;
                        pComp = pos;
                        lpComp = lastPos;
                        pVel = PointF.Empty;
                        vel = PointF.Empty;
                        pForce = PointF.Empty;
                        idleTime = 0f;
                        if (hasShape && m6RestoreMask)
                            colMask = m6OrigMask;
                    }
                    else if (ZombieSimulationLodManager.TryGetDormantRestoreState(e, out uint dormOrigMask, out bool dormOffMap))
                    {
                        if (dormOffMap)
                        {
                            pPos = pos;
                            pComp = pos;
                            lpComp = lastPos;
                            pVel = PointF.Empty;
                            vel = PointF.Empty;
                            pForce = PointF.Empty;
                            idleTime = 0f;
                        }
                        if (hasShape)
                            colMask = dormOrigMask;
                    }
                }

                var rec = new DeterministicSavePayload.DynamicPhysicsEntityState
                {
                    EntityId = e.ID,
                    EntityAngle = e.Angle,
                    PhysAngle = pAngle,
                    PosX = pos.X,
                    PosY = pos.Y,
                    PhysPosX = pPos.X,
                    PhysPosY = pPos.Y,
                    LastPosX = lastPos.X,
                    LastPosY = lastPos.Y,
                    PosCompX = pComp.X,
                    PosCompY = pComp.Y,
                    LastPosCompX = lpComp.X,
                    LastPosCompY = lpComp.Y,
                    PhysVelX = pVel.X,
                    PhysVelY = pVel.Y,
                    VelX = vel.X,
                    VelY = vel.Y,
                    PhysForceX = pForce.X,
                    PhysForceY = pForce.Y,
                    PhysMass = pMass,
                    IdleTime = idleTime,
                    CollisionMask = colMask
                };

                if (mov != null)
                {
                    rec.HasMovable = true;
                    rec.MovCurrentSpeed = _fMovableCachedSpeed != null ? Convert.ToSingle(_fMovableCachedSpeed.GetValue(mov)) : 0f;
                    rec.MovAppliedMass = _fMovableAppliedMass != null ? Convert.ToSingle(_fMovableAppliedMass.GetValue(mov)) : pMass;
                    rec.MovBellFactor = _fMovableBellFactor != null ? Convert.ToSingle(_fMovableBellFactor.GetValue(mov)) : 0f;
                    rec.MovPopNext = _fMovablePopNext != null && Convert.ToBoolean(_fMovablePopNext.GetValue(mov));
                    rec.MovTimeTargetChanged = _pMovableTimeTargetChanged != null ? Convert.ToInt32(_pMovableTimeTargetChanged.GetValue(mov, null)) : 0;
                    rec.MovTargetAngle = _pMovableTargetAngle != null ? Convert.ToSingle(_pMovableTargetAngle.GetValue(mov, null)) : 0f;
                    rec.MovMode = _fMovableMode != null ? Convert.ToByte(_fMovableMode.GetValue(mov)) : (byte)0;
                    rec.MovDirectPathFlag = _fMovableDirectPath != null && Convert.ToBoolean(_fMovableDirectPath.GetValue(mov));
                    rec.MovWasInPathMode = _pMovableWasPathMode != null && Convert.ToBoolean(_pMovableWasPathMode.GetValue(mov, null));
                    if (_fMovableStuckT5 != null) rec.MovStuckT5 = (int)_fMovableStuckT5.GetValue(mov);
                    if (_fMovableStuckT2 != null) rec.MovStuckT2 = (int)_fMovableStuckT2.GetValue(mov);
                    if (_fMovableStuckT1 != null) rec.MovStuckT1 = (int)_fMovableStuckT1.GetValue(mov);
                    if (_fMovableStuckP5 != null) { var pt = (PointF)_fMovableStuckP5.GetValue(mov); rec.MovStuckP5X = pt.X; rec.MovStuckP5Y = pt.Y; }
                    if (_fMovableStuckP2 != null) { var pt = (PointF)_fMovableStuckP2.GetValue(mov); rec.MovStuckP2X = pt.X; rec.MovStuckP2Y = pt.Y; }
                    if (_fMovableStuckP1 != null) { var pt = (PointF)_fMovableStuckP1.GetValue(mov); rec.MovStuckP1X = pt.X; rec.MovStuckP1Y = pt.Y; }
                    if (_fMovableTargetPos?.GetValue(mov) is PointF tp)
                    {
                        rec.HasMovTargetPos = true;
                        rec.MovTargetPosX = tp.X;
                        rec.MovTargetPosY = tp.Y;
                    }
                    if (_fMovableLastDestiny != null)
                    {
                        var ld = (PointF)_fMovableLastDestiny.GetValue(mov);
                        rec.MovLastDestX = ld.X;
                        rec.MovLastDestY = ld.Y;
                    }
                    if (_pMovableMinDist != null) rec.MovMinDist = Convert.ToSingle(_pMovableMinDist.GetValue(mov, null));
                    if (_pMovableNTries != null) rec.MovNTries = Convert.ToInt32(_pMovableNTries.GetValue(mov, null));
                    if (_fMovablePathList?.GetValue(mov) is List<Point> plist && plist.Count > 0)
                        rec.MovPath = new List<Point>(plist);
                    if (_fMovablePendingPathResult?.GetValue(mov) is List<Point> pendList && pendList.Count > 0)
                        rec.MovPendingPath = new List<Point>(pendList);
                }

                if (_mGetSprite != null && _fSpriteCurAnim != null && _mGetSprite.DeclaringType.IsInstanceOfType(e))
                {
                    object spr = _mGetSprite.Invoke(e, null);
                    if (spr != null)
                    {
                        object animBox = _fSpriteCurAnim.GetValue(spr);
                        if (animBox != null)
                        {
                            rec.HasSprite = true;
                            rec.SprAction = Convert.ToByte(_pAnimAction.GetValue(animBox, null));
                            rec.SprSpriteAction = Convert.ToByte(_pAnimSpriteAction.GetValue(animBox, null));
                            rec.SprDuration = Convert.ToInt32(_pAnimDuration.GetValue(animBox, null));
                            bool loop = _pAnimLoop != null && Convert.ToBoolean(_pAnimLoop.GetValue(animBox, null));
                            bool rev = _pAnimReverse != null && Convert.ToBoolean(_pAnimReverse.GetValue(animBox, null));
                            bool back = _pAnimBackToBeg != null && Convert.ToBoolean(_pAnimBackToBeg.GetValue(animBox, null));
                            bool pulled = _pSpriteIsPulled != null && Convert.ToBoolean(_pSpriteIsPulled.GetValue(spr, null));
                            rec.SprFlags = (byte)((loop ? 1 : 0) | (rev ? 2 : 0) | (back ? 4 : 0) | (pulled ? 8 : 0));
                            rec.SprTimeAnimStart = _pSpriteTimeAnimStart != null ? Convert.ToInt32(_pSpriteTimeAnimStart.GetValue(spr, null)) : 0;
                            rec.SprAnimProgress = _fSpriteAnimProg != null ? Convert.ToSingle(_fSpriteAnimProg.GetValue(spr)) : 0f;
                        }
                    }
                }

                bool isFastSer = _pEntityUseFastSer != null
                    && _pEntityUseFastSer.DeclaringType.IsInstanceOfType(e)
                    && Convert.ToBoolean(_pEntityUseFastSer.GetValue(e, null));
                if (_mGetBehaviour != null && _mGetBehaviour.DeclaringType.IsInstanceOfType(e))
                {
                    object cbeh = _mGetBehaviour.Invoke(e, null);
                    object beh = cbeh != null ? _pCBehBehaviour?.GetValue(cbeh, null) : null;
                    object bdataObj = beh != null ? _pBehData?.GetValue(beh, null) : null;
                    if (bdataObj is DXBehaviourData behData)
                    {
                        rec.HasFastBehaviour = true;
                        rec.BehWaitStart = behData.WaitStart;
                        rec.BehWaitDuration = behData.WaitDuration;
                        if (isFastSer)
                            rec.BehInternal = behData.InternalData;
                        rec.BehTargetPos = _pBDataTargetPos?.GetValue(bdataObj, null) as PointF?;
                        rec.BehStandPos = _pBDataStandPos?.GetValue(bdataObj, null) as PointF?;
                        rec.BehLastEnemyPos = _pBDataLastEnemyPos?.GetValue(bdataObj, null) as PointF?;
                        rec.BehCellActivity = _pBDataCellActivity?.GetValue(bdataObj, null) as Point?;
                        rec.BehNPathPoint = _pBDataNPathPoint?.GetValue(bdataObj, null) as int?;
                        rec.BehTargetAngle = _pBDataTargetAngle?.GetValue(bdataObj, null) as float?;
                        if (_pBDataLastSpecAnim != null)
                            rec.BehLastSpecAnimTime = Convert.ToInt32(_pBDataLastSpecAnim.GetValue(bdataObj, null));
                        if (_pBDataIDAction != null)
                            rec.BehIdAction = Convert.ToInt32(_pBDataIDAction.GetValue(bdataObj, null));
                        rec.BehActionPrepared = _pBDataActionPrepared != null && Convert.ToBoolean(_pBDataActionPrepared.GetValue(bdataObj, null));
                        if (_fBDataActionTarget != null && _pCmdTargetSerPos != null)
                        {
                            object bTgt = _fBDataActionTarget.GetValue(bdataObj);
                            if (bTgt != null)
                            {
                                var bPos = (PointF)_pCmdTargetSerPos.GetValue(bTgt, null);
                                var bOrg = _pCmdTargetSerOrigin != null ? (PointF)_pCmdTargetSerOrigin.GetValue(bTgt, null) : PointF.Empty;
                                var bSiz = _pCmdTargetSerSize != null ? (SizeF)_pCmdTargetSerSize.GetValue(bTgt, null) : SizeF.Empty;
                                if (!bPos.IsEmpty || !bOrg.IsEmpty || !bSiz.IsEmpty)
                                {
                                    rec.BehHasActionTarget = true;
                                    rec.BehActionTargetPos = bPos;
                                    rec.BehActionTargetOrigin = bOrg;
                                    rec.BehActionTargetSize = bSiz;
                                }
                            }
                        }
                    }
                }

                if (_fCmdableTarget != null && _pCmdTargetSerPos != null)
                {
                    object cmdable = GameBridge.GetCommandableObject(e);
                    if (cmdable != null)
                    {
                        object cTgt = _fCmdableTarget.GetValue(cmdable);
                        if (cTgt != null)
                        {
                            var cPos = (PointF)_pCmdTargetSerPos.GetValue(cTgt, null);
                            var cOrg = _pCmdTargetSerOrigin != null ? (PointF)_pCmdTargetSerOrigin.GetValue(cTgt, null) : PointF.Empty;
                            var cSiz = _pCmdTargetSerSize != null ? (SizeF)_pCmdTargetSerSize.GetValue(cTgt, null) : SizeF.Empty;
                            if (!cPos.IsEmpty || !cOrg.IsEmpty || !cSiz.IsEmpty)
                            {
                                rec.HasCmdTarget = true;
                                rec.CmdTargetPos = cPos;
                                rec.CmdTargetOrigin = cOrg;
                                rec.CmdTargetSize = cSiz;
                            }
                        }
                    }
                }

                if (isProj)
                {
                    rec.HasProjectile = true;
                    rec.ProjOrigin = _pProjOrigin != null ? (PointF)_pProjOrigin.GetValue(e, null) : PointF.Empty;
                    rec.ProjDestiny = _pProjDestiny != null ? (PointF)_pProjDestiny.GetValue(e, null) : PointF.Empty;
                    rec.ProjLastAngled = _pProjLastPostionAngled != null ? (PointF)_pProjLastPostionAngled.GetValue(e, null) : PointF.Empty;
                    rec.ProjDX = _pProjDX != null ? Convert.ToSingle(_pProjDX.GetValue(e, null)) : 0f;
                    rec.ProjDY = _pProjDY != null ? Convert.ToSingle(_pProjDY.GetValue(e, null)) : 0f;
                    rec.ProjDH = _pProjDH != null ? Convert.ToSingle(_pProjDH.GetValue(e, null)) : 0f;
                    rec.ProjDTime = _pProjDTime != null ? Convert.ToSingle(_pProjDTime.GetValue(e, null)) : 0f;
                    rec.ProjFactorTime = _pProjFactorTime != null ? Convert.ToSingle(_pProjFactorTime.GetValue(e, null)) : 0f;
                    rec.ProjHDestiny = _pProjHDestiny != null ? Convert.ToSingle(_pProjHDestiny.GetValue(e, null)) : 0f;
                    rec.ProjHFactor = _pProjHFactor != null ? Convert.ToSingle(_pProjHFactor.GetValue(e, null)) : 0f;
                    rec.ProjFactorBurn = _pProjFactorBurn != null ? Convert.ToSingle(_pProjFactorBurn.GetValue(e, null)) : 0f;
                    rec.ProjH = e.H;
                    rec.ProjLastH = _pProjLastH != null ? Convert.ToSingle(_pProjLastH.GetValue(e, null)) : 0f;
                    rec.ProjOriginH = _pProjOriginH != null ? Convert.ToSingle(_pProjOriginH.GetValue(e, null)) : 0f;
                    rec.ProjDistanceH = _pProjDistanceH != null ? Convert.ToSingle(_pProjDistanceH.GetValue(e, null)) : 0f;
                }

                if (_typeCRallyPoint != null && _pRallyPath != null && e.HasComponents)
                {
                    object crally = GameBridge.FindComponent(e, _typeCRallyPoint);
                    if (crally != null && _pRallyPath.GetValue(crally, null) is List<PointF> rpath && rpath.Count > 0)
                        rec.RallyPath = new List<PointF>(rpath);
                }

                dest.Add(rec);
            }

            if (dest.Count > 1)
                dest.Sort((a, b) => a.EntityId.CompareTo(b.EntityId));
        }

        internal static void ApplySavePayload(
            DeterministicSavePayload payload,
            DXGame game,
            bool restoreSeed,
            bool restoreCountersFromMax,
            bool restoreClocksAndPhysics,
            bool restoreMtStates,
            bool restoreEntitiesAndPhysics = false)
        {
            if (payload == null) return;
            game = game ?? DXGame.Current;

            if (restoreClocksAndPhysics && game != null)
            {
                int prevIter = game.IAIterationInt;
                double savedGt = BitConverter.Int64BitsToDouble(payload.GameTimeBits);
                double savedLastIa = BitConverter.Int64BitsToDouble(payload.LastGameTimeIAUpdateBits);
                SetDeterministicGameTime(game, savedGt);
                game.IAIteration = payload.IAIteration;
                game.IAIterationInt = payload.IAIterationInt;
                DXGame.LastGameTimeIAUpdate = savedLastIa;

                DXPhysicWorld.Iteration = payload.PhysicsIteration;
                DXPhysicWorld.NUpdates = payload.PhysicsNUpdates;
                DXPhysicWorld.LastGameTimeUpdatePhysics = BitConverter.Int64BitsToDouble(payload.PhysicsLastGameTimeUpdateBits);
                DXPhysicWorld.TimeBodyPosition = BitConverter.Int64BitsToDouble(payload.PhysicsTimeBodyPositionBits);
                DXPhysicWorld.TimeLastBodyPosition = BitConverter.Int64BitsToDouble(payload.PhysicsTimeLastBodyPositionBits);
                DXPhysicWorld.FactorTimeForInterpolation = BitConverter.Int64BitsToDouble(payload.PhysicsFactorInterpolationBits);

                if (payload.HasLogicOrigin)
                    AnchorLogicTimeOrigin(payload.LogicOriginIteration, BitConverter.Int64BitsToDouble(payload.LogicOriginTimeMsBits));
                else
                    AnchorLogicTimeOrigin(payload.IAIteration, savedGt);

                if (prevIter != game.IAIterationInt || ModLogger.IsVerbose)
                    ModLogger.Info($"[LockstepClock] StageC restored clocks (#66): tick {prevIter}->{game.IAIterationInt} (physIter={DXPhysicWorld.Iteration}, physUpd={DXPhysicWorld.NUpdates}, gt={savedGt:F3}ms, lastIA={savedLastIa:F3}ms).");
            }

            if (restoreSeed)
                _syncedRandomSeed = payload.SyncedRandomSeed;

            if (restoreCountersFromMax)
            {
                long minId = SkipNegativeLow32Id(payload.SyncedEntityIdCounter);
                if (minId > _syncedEntityIdCounter)
                    _syncedEntityIdCounter = minId;
                long minProj = SkipNegativeLow32Id(payload.SyncedProjectileIdCounter);
                if (minProj > _syncedProjectileIdCounter)
                    _syncedProjectileIdCounter = minProj;
            }

            if (restoreMtStates)
            {
                if (payload.SyncedGlobal != null)
                    DXRandomCtorPatch.RestoreState(GetSyncedGlobalRandom(), payload.SyncedGlobal.Mt, payload.SyncedGlobal.Mti);
                if (payload.AuxGlobal != null)
                    DXRandomCtorPatch.RestoreState(GetAuxGlobalRandom(), payload.AuxGlobal.Mt, payload.AuxGlobal.Mti);
                if (payload.SyncedScene != null)
                    DXRandomCtorPatch.RestoreState(GetSyncedSceneRandom(), payload.SyncedScene.Mt, payload.SyncedScene.Mti);
                if (payload.LevelRandom != null && DXLevel.Current?.Random != null)
                    DXRandomCtorPatch.RestoreState(DXLevel.Current.Random, payload.LevelRandom.Mt, payload.LevelRandom.Mti);
                var gsRng = GameBridge.GetGameStateRandom();
                if (payload.GameStateRandom != null && gsRng != null)
                    DXRandomCtorPatch.RestoreState(gsRng, payload.GameStateRandom.Mt, payload.GameStateRandom.Mti);

                int restoredBeh = 0;
                if (payload.BehaviourRandoms != null && payload.BehaviourRandoms.Count > 0)
                {
                    var map = new Dictionary<string, DeterministicSavePayload.RandomStateBlob>(payload.BehaviourRandoms.Count, StringComparer.Ordinal);
                    for (int i = 0; i < payload.BehaviourRandoms.Count; i++)
                    {
                        var item = payload.BehaviourRandoms[i];
                        if (!string.IsNullOrEmpty(item?.TypeFullName) && item.State != null)
                            map[item.TypeFullName] = item.State;
                    }
                    lock (_behaviourSync)
                    {
                        foreach (var kv in _sharedBehaviourRandoms)
                        {
                            string full = kv.Key?.FullName ?? kv.Key?.Name;
                            if (!string.IsNullOrEmpty(full) && map.TryGetValue(full, out var blob))
                            {
                                if (DXRandomCtorPatch.RestoreState(kv.Value, blob.Mt, blob.Mti))
                                    restoredBeh++;
                            }
                        }
                    }
                    Interlocked.Increment(ref _behaviourResetGeneration);
                }

                int restoredEv = 0;
                if (payload.LevelEventRandoms != null && payload.LevelEventRandoms.Count > 0)
                {
                    var byIdx = new Dictionary<int, DeterministicSavePayload.EventRandomState>(payload.LevelEventRandoms.Count);
                    var byId = new Dictionary<int, DeterministicSavePayload.RandomStateBlob>(payload.LevelEventRandoms.Count);
                    for (int i = 0; i < payload.LevelEventRandoms.Count; i++)
                    {
                        var ev = payload.LevelEventRandoms[i];
                        if (ev?.State == null) continue;
                        byIdx[ev.Index] = ev;
                        if (ev.EventId != 0 && !byId.ContainsKey(ev.EventId))
                            byId[ev.EventId] = ev.State;
                    }
                    GameBridge.EnumerateLevelEventRandoms((idx, evId, rng) =>
                    {
                        DeterministicSavePayload.RandomStateBlob blob = null;
                        if (byIdx.TryGetValue(idx, out var match) && (evId == 0 || match.EventId == 0 || match.EventId == evId))
                            blob = match.State;
                        else if (evId != 0 && byId.TryGetValue(evId, out var byIdBlob))
                            blob = byIdBlob;
                        else if (match != null)
                            blob = match.State;
                        if (blob != null && DXRandomCtorPatch.RestoreState(rng, blob.Mt, blob.Mti))
                            restoredEv++;
                    });
                }

                _lastReanchoredSimTick = payload.LastReanchoredSimTick;
                DXRandomCtorPatch.RestoreSeedCounters(payload.SeedCounter, payload.NonSimSeedCounter);
                ModLogger.Info($"[LockstepClock] StageC restored MT19937 RNG (#64): beh={restoredBeh}, levelEvents={restoredEv}, reanchor={_lastReanchoredSimTick}, seedCnt={payload.SeedCounter}.");
            }

            if (restoreEntitiesAndPhysics && payload.DynamicPhysicsEntities != null && payload.DynamicPhysicsEntities.Count > 0 && game != null)
            {
                EnsureMovableReflectionMeta();
                int restoredDyn = 0;
                int restoredMov = 0;
                var list = payload.DynamicPhysicsEntities;
                for (int i = 0; i < list.Count; i++)
                {
                    var rec = list[i];
                    var e = game.GetEntityByID(rec.EntityId);
                    if (e == null || e.Disposed) continue;

                    var savedPos = new PointF(rec.PosX, rec.PosY);
                    if (FloatBits(e.Position.X) != FloatBits(savedPos.X) || FloatBits(e.Position.Y) != FloatBits(savedPos.Y))
                        e.Position = savedPos;

                    if (IsFinite(rec.EntityAngle) && FloatBits(e.Angle) != FloatBits(rec.EntityAngle))
                        e.Angle = rec.EntityAngle;

                    var savedLast = new PointF(rec.LastPosX, rec.LastPosY);
                    if (FloatBits(e.LastPosition.X) != FloatBits(savedLast.X) || FloatBits(e.LastPosition.Y) != FloatBits(savedLast.Y))
                        e.LastPosition = savedLast;

                    var body = e.Body;
                    if (body != null && body.Handle != IntPtr.Zero && e.PhysicalType != DXBodyType.Static)
                    {
                        var savedPhysPos = new PointF(rec.PhysPosX, rec.PhysPosY);
                        var curPhysPos = body.PhysicPosition;
                        if (FloatBits(curPhysPos.X) != FloatBits(savedPhysPos.X) || FloatBits(curPhysPos.Y) != FloatBits(savedPhysPos.Y))
                            body.PhysicPosition = savedPhysPos;

                        body.PhysicVelocity = new PointF(rec.PhysVelX, rec.PhysVelY);
                        body.Velocity = new PointF(rec.VelX, rec.VelY);
                        body.PhysicForce = new PointF(rec.PhysForceX, rec.PhysForceY);
                        if (rec.HasPhysAngle && IsFinite(rec.PhysAngle) && FloatBits(body.PhysicAngle) != FloatBits(rec.PhysAngle))
                            body.PhysicAngle = rec.PhysAngle;
                        if (rec.PhysMass > 0f && IsFinite(rec.PhysMass) && FloatBits(body.PhysicMass) != FloatBits(rec.PhysMass))
                            body.PhysicMass = rec.PhysMass;
                        if (rec.CollisionMask != uint.MaxValue
                            && body.Shape != DXPhysicalShape.None
                            && DeterministicPhysics.DeterministicPhysicsWorld.HasCollisionShape(body)
                            && body.CollisionMask != rec.CollisionMask)
                        {
                            body.CollisionMask = rec.CollisionMask;
                        }
                        body.PositionComputed = new PointF(rec.PosCompX, rec.PosCompY);
                        body.LastPositionComputed = new PointF(rec.LastPosCompX, rec.LastPosCompY);
                        if (!DeterministicPhysics.DeterministicPhysicsWorld.IsSyntheticBodyHandle(body.Handle))
                            NativePhysicsDirectAccessor.WriteIdleTimeIfAwake(body.Handle, rec.IdleTime);
                        restoredDyn++;
                    }

                    if (rec.HasMovable)
                    {
                        object mov = FindMovableComponent(e);
                        if (mov != null)
                        {
                            if (_fMovableMode != null)
                                _fMovableMode.SetValue(mov, Enum.ToObject(_fMovableMode.FieldType, rec.MovMode));
                            if (_fMovableCachedSpeed != null && rec.MovCurrentSpeed > 0f && IsFinite(rec.MovCurrentSpeed))
                                _fMovableCachedSpeed.SetValue(mov, rec.MovCurrentSpeed);
                            if (_fMovableAppliedMass != null && rec.MovAppliedMass > 0f && IsFinite(rec.MovAppliedMass))
                                _fMovableAppliedMass.SetValue(mov, rec.MovAppliedMass);
                            _fMovableBellFactor?.SetValue(mov, rec.MovBellFactor);
                            _fMovablePopNext?.SetValue(mov, rec.MovPopNext);
                            _pMovableTimeTargetChanged?.SetValue(mov, rec.MovTimeTargetChanged, null);
                            _pMovableTargetAngle?.SetValue(mov, rec.MovTargetAngle, null);
                            _fMovableDirectPath?.SetValue(mov, rec.MovDirectPathFlag);
                            _pMovableWasPathMode?.SetValue(mov, rec.MovWasInPathMode, null);
                            if (rec.HasMovStuck)
                            {
                                _fMovableStuckT5?.SetValue(mov, rec.MovStuckT5);
                                _fMovableStuckT2?.SetValue(mov, rec.MovStuckT2);
                                _fMovableStuckT1?.SetValue(mov, rec.MovStuckT1);
                                _fMovableStuckP5?.SetValue(mov, new PointF(rec.MovStuckP5X, rec.MovStuckP5Y));
                                _fMovableStuckP2?.SetValue(mov, new PointF(rec.MovStuckP2X, rec.MovStuckP2Y));
                                _fMovableStuckP1?.SetValue(mov, new PointF(rec.MovStuckP1X, rec.MovStuckP1Y));
                            }
                            if (_fMovableTargetPos != null)
                            {
                                _fMovableTargetPos.SetValue(mov, rec.HasMovTargetPos
                                    ? (PointF?)new PointF(rec.MovTargetPosX, rec.MovTargetPosY)
                                    : (PointF?)null);
                            }
                            _fMovableLastDestiny?.SetValue(mov, new PointF(rec.MovLastDestX, rec.MovLastDestY));
                            if (rec.HasFastBehaviour || rec.HasMovTargetPos)
                            {
                                _pMovableMinDist?.SetValue(mov, rec.MovMinDist, null);
                                _pMovableNTries?.SetValue(mov, rec.MovNTries, null);
                            }
                            if (rec.MovPath != null && _fMovablePathList?.GetValue(mov) is List<Point> plist)
                            {
                                plist.Clear();
                                plist.AddRange(rec.MovPath);
                            }
                            if (rec.MovPendingPath != null && rec.MovPendingPath.Count > 0 && _fMovablePendingPathResult != null)
                            {
                                _fMovablePendingPathResult.SetValue(mov, new List<Point>(rec.MovPendingPath));
                            }
                            restoredMov++;
                        }
                    }

                    if (rec.HasSprite && _mGetSprite != null && _typeSpriteAnim != null && _typeZxAnimEnum != null
                        && _mGetSprite.DeclaringType.IsInstanceOfType(e))
                    {
                        object spr = _mGetSprite.Invoke(e, null);
                        if (spr != null)
                        {
                            object animBox = Activator.CreateInstance(_typeSpriteAnim);
                            _pAnimAction?.SetValue(animBox, Enum.ToObject(_typeZxAnimEnum, (int)rec.SprAction), null);
                            _pAnimSpriteAction?.SetValue(animBox, Enum.ToObject(_typeZxAnimEnum, (int)rec.SprSpriteAction), null);
                            _pAnimDuration?.SetValue(animBox, rec.SprDuration, null);
                            _pAnimLoop?.SetValue(animBox, (rec.SprFlags & 1) != 0, null);
                            _pAnimReverse?.SetValue(animBox, (rec.SprFlags & 2) != 0, null);
                            _pAnimBackToBeg?.SetValue(animBox, (rec.SprFlags & 4) != 0, null);
                            _fSpriteCurAnim?.SetValue(spr, animBox);
                            _pSpriteIsPulled?.SetValue(spr, (rec.SprFlags & 8) != 0, null);
                            _pSpriteTimeAnimStart?.SetValue(spr, rec.SprTimeAnimStart, null);
                            _fSpriteAnimProg?.SetValue(spr, rec.SprAnimProgress);
                        }
                    }

                    if (rec.HasFastBehaviour && _mGetBehaviour != null && _mGetBehaviour.DeclaringType.IsInstanceOfType(e))
                    {
                        object cbeh = _mGetBehaviour.Invoke(e, null);
                        object beh = cbeh != null ? _pCBehBehaviour?.GetValue(cbeh, null) : null;
                        object bdataObj = beh != null ? _pBehData?.GetValue(beh, null) : null;
                        if (bdataObj is DXBehaviourData behData)
                        {
                            _pBDataTargetPos?.SetValue(bdataObj, rec.BehTargetPos, null);
                            _pBDataStandPos?.SetValue(bdataObj, rec.BehStandPos, null);
                            _pBDataLastEnemyPos?.SetValue(bdataObj, rec.BehLastEnemyPos, null);
                            _pBDataCellActivity?.SetValue(bdataObj, rec.BehCellActivity, null);
                            _pBDataNPathPoint?.SetValue(bdataObj, rec.BehNPathPoint, null);
                            _pBDataTargetAngle?.SetValue(bdataObj, rec.BehTargetAngle, null);
                            _pBDataLastSpecAnim?.SetValue(bdataObj, rec.BehLastSpecAnimTime, null);
                            if (rec.BehIdAction != 0)
                                _pBDataIDAction?.SetValue(bdataObj, rec.BehIdAction, null);
                            _pBDataActionPrepared?.SetValue(bdataObj, rec.BehActionPrepared, null);
                            if (rec.BehHasActionTarget && _fBDataActionTarget != null && _pCmdTargetSerPos != null)
                            {
                                object bTgt = _fBDataActionTarget.GetValue(bdataObj);
                                if (bTgt != null)
                                {
                                    _pCmdTargetSerPos.SetValue(bTgt, rec.BehActionTargetPos, null);
                                    _pCmdTargetSerOrigin?.SetValue(bTgt, rec.BehActionTargetOrigin, null);
                                    _pCmdTargetSerSize?.SetValue(bTgt, rec.BehActionTargetSize, null);
                                    _fBDataActionTarget.SetValue(bdataObj, bTgt);
                                }
                            }
                            behData.WaitStart = rec.BehWaitStart;
                            behData.WaitDuration = rec.BehWaitDuration;
                            if (rec.BehInternal != null)
                            {
                                var curSd = behData.InternalData;
                                if (curSd != null)
                                    rec.BehInternal.BehaviourModelCheckSum = curSd.BehaviourModelCheckSum;
                                behData.InternalData = rec.BehInternal;
                            }
                        }
                    }

                    if (rec.HasCmdTarget && _fCmdableTarget != null && _pCmdTargetSerPos != null)
                    {
                        object cmdable = GameBridge.GetCommandableObject(e);
                        if (cmdable != null)
                        {
                            object cTgt = _fCmdableTarget.GetValue(cmdable);
                            if (cTgt != null)
                            {
                                _pCmdTargetSerPos.SetValue(cTgt, rec.CmdTargetPos, null);
                                _pCmdTargetSerOrigin?.SetValue(cTgt, rec.CmdTargetOrigin, null);
                                _pCmdTargetSerSize?.SetValue(cTgt, rec.CmdTargetSize, null);
                                _fCmdableTarget.SetValue(cmdable, cTgt);
                            }
                        }
                    }

                    if (rec.HasProjectile && _typeProyectile != null && _typeProyectile.IsInstanceOfType(e))
                    {
                        _pProjOrigin?.SetValue(e, rec.ProjOrigin, null);
                        _pProjDestiny?.SetValue(e, rec.ProjDestiny, null);
                        _pProjLastPostionAngled?.SetValue(e, rec.ProjLastAngled, null);
                        _pProjDX?.SetValue(e, rec.ProjDX, null);
                        _pProjDY?.SetValue(e, rec.ProjDY, null);
                        _pProjDH?.SetValue(e, rec.ProjDH, null);
                        _pProjDTime?.SetValue(e, rec.ProjDTime, null);
                        _pProjFactorTime?.SetValue(e, rec.ProjFactorTime, null);
                        _pProjHDestiny?.SetValue(e, rec.ProjHDestiny, null);
                        _pProjHFactor?.SetValue(e, rec.ProjHFactor, null);
                        _pProjFactorBurn?.SetValue(e, rec.ProjFactorBurn, null);
                        e.H = rec.ProjH;
                        _pProjLastH?.SetValue(e, rec.ProjLastH, null);
                        _pProjOriginH?.SetValue(e, rec.ProjOriginH, null);
                        _pProjDistanceH?.SetValue(e, rec.ProjDistanceH, null);
                    }

                    if (rec.RallyPath != null && rec.RallyPath.Count > 0 && _typeCRallyPoint != null && _pRallyPath != null && e.HasComponents)
                    {
                        object crally = GameBridge.FindComponent(e, _typeCRallyPoint);
                        if (crally != null && _pRallyPath.GetValue(crally, null) is List<PointF> rpath)
                        {
                            rpath.Clear();
                            rpath.AddRange(rec.RallyPath);
                        }
                    }
                }
                ModLogger.Info($"[LockstepClock] StageC restored dynamic physics snapshot (#64/#66): bodies={restoredDyn}, movables={restoredMov}.");
            }

            if (restoreEntitiesAndPhysics
                && ((payload.FlowCacheSeeds != null && payload.FlowCacheSeeds.Count > 0)
                    || (payload.PendingFlowQueryKeys != null && payload.PendingFlowQueryKeys.Count > 0)))
            {
                DeterministicPathfindingPatch.ImportFlowStateFromSave(payload.FlowCacheSeeds, payload.PendingFlowQueryKeys);
                ModLogger.Info($"[LockstepClock] StageC restored pathfinding flow state: seeds={payload.FlowCacheSeeds?.Count ?? 0}, pending={payload.PendingFlowQueryKeys?.Count ?? 0}.");
            }

            if (restoreEntitiesAndPhysics && payload.DeferredRoamerMobilizations != null && payload.DeferredRoamerMobilizations.Count > 0)
            {
                SwarmAlgorithmicOptManager.ImportDeferredMobilizationsFromSave(payload.DeferredRoamerMobilizations);
                ModLogger.Info($"[LockstepClock] StageC restored M5-B deferred roamer mobilizations: count={payload.DeferredRoamerMobilizations.Count}.");
            }

            if (restoreEntitiesAndPhysics && payload.HasChaseGrid && payload.ChaseGridMasks != null)
            {
                if (GameBridge.TryRestoreChaseCoarseGrid(payload.ChaseGridDim, payload.ChaseGridCol, payload.ChaseGridMasks))
                    ModLogger.Info($"[LockstepClock] StageC restored ZXSystemGameLevel Chase coarse grid: dim={payload.ChaseGridDim}, col={payload.ChaseGridCol}.");
            }

            if (restoreEntitiesAndPhysics && payload.FireFadeStates != null && payload.FireFadeStates.Count > 0 && game != null)
            {
                int restoredFires = FireOnUpdateDeterministicPatch.ImportFadeStatesFromSave(game, payload.FireFadeStates);
                if (restoredFires > 0)
                    ModLogger.Info($"[LockstepClock] StageC restored Fire fade countdowns: count={restoredFires}.");
            }
        }

        public static void SaveDeterministicStateToLevelScriptVariables()
        {
            try
            {
                if (!IsDeterministicModeActive) return;
                if (Sync.OneSixTwoZeroZeroManager.IsActive)
                {
                    Sync.OneSixTwoZeroZeroCoreInterop.SaveBurstStatesToScriptVariables();
                    Sync.OneSixTwoZeroZeroManager.SaveMultiHeroStatesToScriptVariables();
                }
                var vars = GameBridge.GetLevelScriptVariables();
                if (vars == null) return;
                var payload = CaptureCurrentSavePayload(DXGame.Current);
                byte[] bytes = payload.SerializeToBytes();
                vars[DeterministicSavePayload.ScriptVarKey] = Convert.ToBase64String(bytes);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] SaveDeterministicStateToLevelScriptVariables failed: {ex.Message}");
            }
        }

        private static bool TryReadSavedPayload(out DeterministicSavePayload payload)
        {
            payload = null;
            try
            {
                var vars = GameBridge.GetLevelScriptVariables();
                if (vars == null || !vars.Contains(DeterministicSavePayload.ScriptVarKey))
                    return false;
                if (!(vars[DeterministicSavePayload.ScriptVarKey] is string b64) || string.IsNullOrEmpty(b64))
                    return false;
                byte[] bytes = Convert.FromBase64String(b64);
                return DeterministicSavePayload.TryDeserialize(bytes, out payload);
            }
            catch
            {
                return false;
            }
        }

        public static bool HasSavedDeterministicStateInLevel() => TryReadSavedPayload(out _);

        internal static void TryRestoreClocksOnlyFromScriptVariables()
        {
            if (TryReadSavedPayload(out var payload))
                ApplySavePayload(payload, DXGame.Current, restoreSeed: false, restoreCountersFromMax: false, restoreClocksAndPhysics: true, restoreMtStates: false, restoreEntitiesAndPhysics: false);
        }

        public static bool TryRestoreDeterministicStateFromLevelScriptVariables(
            bool restoreSeed,
            bool restoreCountersFromMax,
            bool restoreClocksAndPhysics,
            bool restoreMtStates,
            bool restoreEntitiesAndPhysics = true)
        {
            if (Sync.OneSixTwoZeroZeroManager.IsActive)
            {
                Sync.OneSixTwoZeroZeroCoreInterop.RestoreBurstStatesFromScriptVariables();
                Sync.OneSixTwoZeroZeroManager.RestoreMultiHeroStatesFromScriptVariables();
            }
            if (!TryReadSavedPayload(out var payload))
                return false;
            ApplySavePayload(payload, DXGame.Current, restoreSeed, restoreCountersFromMax, restoreClocksAndPhysics, restoreMtStates, restoreEntitiesAndPhysics);
            return true;
        }

        /// <summary>
        /// Runs on the main thread from ZXSystemGameLevel.#=zwK_pUIeRBpbp Postfix — the first moment
        /// the loaded level is fully restored. Calibrates synced entity IDs, sorts update order,
        /// seeds level RNG and zero-phases the logic/physics clocks.
        /// </summary>
        public static void OnLevelLoadComplete()
        {
            if (!IsDeterministicModeActive)
            {
                LoadingLevel = false;
                return;
            }

            try
            {
                // Prewarm DXMath._AtanCache on the main thread before any parallel logic/Zone-0 workers
                // invoke AngleToLookAt concurrently (DXMath.AtanCache publishes the array before filling it).
                _ = DXMath.Atan2(0f, 1f);

                int seed = HasPendingPostLoadCalibration ? PendingLoadSeed : _syncedRandomSeed;
                long snapshotCounter = PendingSnapshotEntityIdCounter;
                HasPendingPostLoadCalibration = false;
                PendingSnapshotEntityIdCounter = 0;

                if (Sync.CoopSessionManager.IsSessionActive)
                {
                    bool isHost = Sync.CoopSessionManager.Transport != null && Sync.CoopSessionManager.Transport.IsHost;
                    if (isHost)
                    {
                        if (!Sync.CoopSessionManager.IsHostSnapshotReloadPending)
                        {
                            // Initial Host load before exporting coop_host_snapshot.zxsav: calibrate ID counter
                            // and suppress the 6s intro zoom/blur/HUD slide so the exported snapshot retains
                            // the normal starting camera and never leaks intro state into the snapshot reload.
                            // Also restore Stage C clock/RNG metadata BEFORE snapshot export if loading an existing
                            // co-op save so the +11.1% SetGameTime jump never corrupts tick numbers.
                            bool hasSavedPayload = TryReadSavedPayload(out var savedPayload);
                            if (hasSavedPayload)
                                ApplySavePayload(savedPayload, DXGame.Current, restoreSeed: false, restoreCountersFromMax: false, restoreClocksAndPhysics: true, restoreMtStates: false, restoreEntitiesAndPhysics: false);
                            CalibrateEntityIdCounterFromLoadedLevel(seed);
                            GameBridge.NormalizeBehaviourAndWatcherTargets(DXGame.Current);
                            GameBridge.AlignSimulationClocks();
                            if (DXGame.Current != null)
                                AnchorLogicTimeOrigin(DXGame.Current.IAIteration, DXGame.Current.GameTime);
                            if (Sync.OneSixTwoZeroZeroManager.IsActive)
                            {
                                Sync.OneSixTwoZeroZeroCoreInterop.RestoreBurstStatesFromScriptVariables();
                                Sync.OneSixTwoZeroZeroManager.RestoreMultiHeroStatesFromScriptVariables();
                            }
                            // Flush deferred DXEntity.CreateBody() calls queued during async InitLevel BEFORE
                            // ApplySavePayload and subsequent snapshot export so e.Body is non-null (fixes bodies=0).
                            GameBridge.FlushPhysicsPostMethods();
                            if (hasSavedPayload)
                            {
                                ApplySavePayload(
                                    savedPayload,
                                    DXGame.Current,
                                    restoreSeed: false,
                                    restoreCountersFromMax: true,
                                    restoreClocksAndPhysics: true,
                                    restoreMtStates: true,
                                    restoreEntitiesAndPhysics: true);
                            }
                            SwarmAlgorithmicOptManager.ReconcilePostFinalSwarmOnLoad(DXGame.Current);
                            GameBridge.DisableCameraIntroAnimation();
                            LoadingLevel = false;
                            PausedBySession = true;
                            var initHostGame = DXGame.Current;
                            if (initHostGame != null)
                            {
                                if (initHostGame.Paused) initHostGame.Paused = false;
                                bool keepLocked = Sync.CoopSessionManager.IsSessionActive;
                                if (keepLocked)
                                {
                                    initHostGame.InputEnabled = false;
                                }
                                else if (!initHostGame.InputEnabled)
                                {
                                    initHostGame.InputEnabled = true;
                                    ModLogger.Info("[LockstepClock] Restored InputEnabled=true after initial Host level load.");
                                }
                            }
                            GameBridge.ClearWaitCursor();
                            GameBridge.ClearLoadingFadeOverlay();
                            ModLogger.Info($"[LockstepClock] Host initial level load complete: counter={_syncedEntityIdCounter}, holding paused for snapshot export. | {GameBridge.GetHudDiagSummary()}");
                            return;
                        }

                        ApplyDeterministicLevelBaseline(seed, snapshotCounter);
                        PausedBySession = true;
                        var hostGame = DXGame.Current;
                        if (hostGame != null)
                        {
                            if (hostGame.Paused) hostGame.Paused = false;
                            bool keepLocked = Sync.CoopSessionManager.IsSessionActive;
                            if (keepLocked)
                            {
                                hostGame.InputEnabled = false;
                            }
                            else if (!hostGame.InputEnabled)
                            {
                                hostGame.InputEnabled = true;
                                ModLogger.Info("[LockstepClock] Restored InputEnabled=true after Host snapshot reload (intro-zoom bypass).");
                            }
                        }
                        GameBridge.ClearWaitCursor();
                        GameBridge.ClearLoadingFadeOverlay();
                        ModLogger.Info($"[LockstepClock] Host snapshot reload complete: baseline applied (seed={seed}, counter={_syncedEntityIdCounter}). | {GameBridge.GetHudDiagSummary()}");
                        return;
                    }

                    // Client: apply baseline and keep paused until Host sends SessionStart.
                    ApplyDeterministicLevelBaseline(seed, snapshotCounter);
                    PausedBySession = true;
                    var clientGame = DXGame.Current;
                    if (clientGame != null)
                    {
                        if (clientGame.Paused)
                        {
                            clientGame.Paused = false;
                            ModLogger.Info("[LockstepClock] Cleared load-time pause on Client (session remains paused until SessionStart).");
                        }
                        bool keepLocked = Sync.CoopSessionManager.IsSessionActive;
                        if (keepLocked)
                        {
                            clientGame.InputEnabled = false;
                        }
                        else if (!clientGame.InputEnabled)
                        {
                            clientGame.InputEnabled = true;
                            ModLogger.Info("[LockstepClock] Restored InputEnabled=true on Client after snapshot load.");
                        }
                    }
                    GameBridge.ClearWaitCursor();
                    GameBridge.ClearLoadingFadeOverlay();
                    ModLogger.Info($"[LockstepClock] Client level load complete: ID counter -> {_syncedEntityIdCounter}, seed={seed}, waiting for SessionStart.");
                    return;
                }

                ApplyDeterministicLevelBaseline(seed, snapshotCounter);

                // The engine's save loader leaves DXGame.Paused = true (only the "Continue" button
                // clears it). Our fixed-step clock honors Paused by freezing, so a programmatic load
                // would never tick. Restore the running state here.
                PausedBySession = false;
                var game = DXGame.Current;
                if (game != null)
                {
                    if (game.Paused)
                    {
                        game.Paused = false;
                        ModLogger.Info("[LockstepClock] Cleared load-time pause at level completion.");
                    }
                    if (!game.InputEnabled) game.InputEnabled = true;
                }
                GameBridge.ClearWaitCursor();
                GameBridge.ClearLoadingFadeOverlay();

                ModLogger.Info($"[LockstepClock] Level load complete: ID counter -> {_syncedEntityIdCounter}, seed={seed}, clocks aligned.");
            }
            catch (Exception ex)
            {
                LoadingLevel = false;
                ModLogger.Error("[LockstepClock] OnLevelLoadComplete failed", ex);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float QuantizeScalar(float value, double scale, double invScale)
        {
            double rounded = Math.Round((double)value * scale, MidpointRounding.ToEven) * invScale;
            float q = (float)rounded;
            return q == 0f ? 0f : q;
        }

        private static readonly bool _disableVelMantissaMask =
            string.Equals(Environment.GetEnvironmentVariable("TABCOOP_DISABLE_VEL_MANTISSA_MASK"), "1", StringComparison.Ordinal);

        /// <summary>
        /// Rounds IEEE-754 float velocity to nearest-even clearing the bottom 7 mantissa bits (~16-bit
        /// mantissa precision) and flushing sub-micro noise (&lt; 2^-14 cells/s) to +0.0f. Eliminates multi-step
        /// Intel/AMD native Chipmunk velocity ULP drift without triggering m == 6 mod 12 grid resonance.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static unsafe float MaskVelocityMantissa(float val)
        {
            if (_disableVelMantissaMask) return val;
            uint bits = *(uint*)&val;
            uint exp = (bits >> 23) & 0xFFu;
            if (exp == 0u || exp == 0xFFu) return val == 0f ? 0f : val;
            if (exp < 113u) return 0f;
            uint lsb7 = (bits >> 7) & 1u;
            uint rounded = bits + 0x3Fu + lsb7;
            if (((rounded ^ bits) & 0x80000000u) != 0u || ((rounded >> 23) & 0xFFu) == 0xFFu)
                return val;
            rounded &= ~0x7Fu;
            return *(float*)&rounded;
        }

        internal static int EffectivePhysicsPosQuantScale =>
            DeterministicPhysics.DeterministicPhysicsWorld.IsActive
                ? 0
                : (Sync.CoopSessionManager.IsInSyncedLevel
                    ? Sync.CoopSessionManager.SyncedPhysicsPosQuantScale
                    : Testing.TestHarnessConfig.PhysicsQuantScale);

        internal static int EffectivePhysicsVelQuantScale =>
            DeterministicPhysics.DeterministicPhysicsWorld.IsActive
                ? 0
                : (Sync.CoopSessionManager.IsInSyncedLevel
                    ? Sync.CoopSessionManager.SyncedPhysicsVelQuantScale
                    : Testing.TestHarnessConfig.PhysicsVelQuantScale);

        internal static float QuantizeCoord(float value)
        {
            int scaleInt = EffectivePhysicsPosQuantScale;
            if (scaleInt <= 0 || !IsFinite(value)) return value;
            double scale = scaleInt;
            return QuantizeScalar(value, scale, 1.0 / scale);
        }

        internal static float QuantizeVelocityScalar(float value)
        {
            int scaleInt = EffectivePhysicsVelQuantScale;
            if (scaleInt <= 0 || !IsFinite(value)) return value;
            double scale = scaleInt;
            return QuantizeScalar(value, scale, 1.0 / scale);
        }

        [System.Runtime.InteropServices.DllImport("msvcrt.dll", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
        private static extern int _controlfp_s(out uint currentState, uint newState, uint mask);

        [ThreadStatic]
        private static bool _heteroMxcsrAppliedOnThread;

        internal static void EnsureHeteroMxcsrOnCurrentThread()
        {
            if (!Testing.TestHarnessConfig.HeteroMxcsrFtz || _heteroMxcsrAppliedOnThread)
                return;
            _heteroMxcsrAppliedOnThread = true;
            try
            {
                // _DN_FLUSH = 0x01000000u, _MCW_DN = 0x03000000u -> enables SSE FTZ + DAZ on x64
                int rc = _controlfp_s(out uint curCw, 0x01000000u, 0x03000000u);
                Core.ModLogger.Info($"[TestHarness] Applied MXCSR FTZ/DAZ (_controlfp_s rc={rc}, cw=0x{curCw:X8}) on thread {Thread.CurrentThread.ManagedThreadId} ({Thread.CurrentThread.Name ?? "unnamed"}).");
            }
            catch (Exception ex)
            {
                Core.ModLogger.Warn($"[TestHarness] Failed to apply MXCSR FTZ/DAZ: {ex.Message}");
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static unsafe float PerturbFloatUlpDeterministic(float val, ulong entityId, int simTick, uint axisSalt, int maxUlp)
        {
            if (maxUlp <= 0 || val == 0f || float.IsNaN(val) || float.IsInfinity(val))
                return val;
            ulong h = entityId ^ ((ulong)(uint)simTick * 0x9E3779B97F4A7C15UL) ^ ((ulong)axisSalt * 0xBF58476D1CE4E5B9UL);
            h = (h ^ (h >> 30)) * 0xBF58476D1CE4E5B9UL;
            h = (h ^ (h >> 27)) * 0x94D049BB133111EBUL;
            h ^= h >> 31;
            int mag = 1 + (int)((uint)h % (uint)maxUlp);
            int delta = ((h & 0x100000000UL) != 0UL) ? mag : -mag;
            int bits = *(int*)&val;
            int exp = (bits >> 23) & 0xFF;
            if (exp == 0 || exp == 0xFF) return val;
            int newBits = bits + delta;
            int newExp = (newBits >> 23) & 0xFF;
            if (newExp == 0 || newExp == 0xFF || ((newBits ^ bits) < 0)) return val;
            return *(float*)&newBits;
        }

        /// <summary>
        /// Quantizes active dynamic bodies' positions (default 1/1024 cell) and optionally velocities
        /// (default disabled to avoid m == 6 mod 12 midpoint resonance and low-speed angle distortion)
        /// at the end of each physics step so Chipmunk floating-point mantissa tail differences cannot
        /// accumulate across steps or trigger cpBBTree / broadphase boundary splits between peers.
        /// </summary>
        internal static void QuantizePhysicsBodiesPostStep()
        {
            int posScaleInt = EffectivePhysicsPosQuantScale;
            int velScaleInt = EffectivePhysicsVelQuantScale;
            if (posScaleInt <= 0 && velScaleInt <= 0) return;

            var bodies = DXPhysicWorld.Bodies;
            if (bodies == null || bodies.Count == 0) return;

            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive;
            long t0 = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            double posScale = posScaleInt > 0 ? posScaleInt : 0.0;
            double invPosScale = posScaleInt > 0 ? (1.0 / posScale) : 0.0;
            double velScale = velScaleInt > 0 ? velScaleInt : 0.0;
            double invVelScale = velScaleInt > 0 ? (1.0 / velScale) : 0.0;
            int nCells = DXWorldGrid.NCells;
            float maxCoord = (nCells > 1 && posScaleInt > 0) ? nCells - (float)invPosScale : float.MaxValue;
            int modified = 0;

            int dynTotal = 0;
            int heteroUlp = DeterministicPhysics.DeterministicPhysicsWorld.IsActive ? 0 : Testing.TestHarnessConfig.HeteroPhysUlp;
            int heteroTick = DXGame.Current?.IAIterationInt ?? 0;
            int midpointMode = ZombieMidpointCanceller.BeginPhysicsStep(posScaleInt, velScaleInt, 1);

            lock (DXGame.SyncLogic)
            {
                int count = bodies.Count;
                for (int i = 0; i < count; i++)
                {
                    DXPhysicBody body = bodies[i];
                    if (body == null || body.Handle == IntPtr.Zero) continue;

                    DXEntity ent = body.GameEntity;
                    if (ent == null || ent.Disposed) continue;
                    if (ent.PhysicalType != DXBodyType.Dynamic) continue;
                    if ((ent.ID & 0x8000000000000000UL) != 0UL) continue;
                    dynTotal++;

                    // Fast path: after DXPhysicBody.OnNewPositionComputed(), any stationary body whose
                    // managed Velocity is zero and PositionComputed == LastPositionComputed == ent.Position
                    // and already lies on the quantization grid needs zero native P/Invoke calls.
                    PointF managedVel = body.Velocity;
                    if (managedVel.X == 0f && managedVel.Y == 0f)
                    {
                        PointF managedPos = body.PositionComputed;
                        if (managedPos == body.LastPositionComputed && managedPos == ent.Position && managedPos == ent.LastPosition
                            && IsFinite(managedPos.X) && IsFinite(managedPos.Y)
                            && (posScaleInt <= 0
                                || (QuantizeScalar(managedPos.X, posScale, invPosScale) == managedPos.X
                                    && QuantizeScalar(managedPos.Y, posScale, invPosScale) == managedPos.Y)))
                        {
                            continue;
                        }
                    }

                    PointF rawPhysPos = body.PhysicPosition;
                    bool posValid = IsFinite(rawPhysPos.X) && IsFinite(rawPhysPos.Y);
                    PointF rawPhysVel = body.PhysicVelocity;
                    bool velValid = IsFinite(rawPhysVel.X) && IsFinite(rawPhysVel.Y);
                    PointF origPhysVel = rawPhysVel;
                    if (heteroUlp > 0)
                    {
                        if (posValid)
                        {
                            rawPhysPos = new PointF(
                                PerturbFloatUlpDeterministic(rawPhysPos.X, ent.ID, heteroTick, 0x11u, heteroUlp),
                                PerturbFloatUlpDeterministic(rawPhysPos.Y, ent.ID, heteroTick, 0x22u, heteroUlp));
                        }
                        if (velValid)
                        {
                            rawPhysVel = new PointF(
                                PerturbFloatUlpDeterministic(rawPhysVel.X, ent.ID, heteroTick, 0x33u, heteroUlp),
                                PerturbFloatUlpDeterministic(rawPhysVel.Y, ent.ID, heteroTick, 0x44u, heteroUlp));
                        }
                    }

                    PointF preSnapPos = rawPhysPos;
                    if (posScaleInt > 0 && posValid)
                    {
                        float pqx = QuantizeScalar(rawPhysPos.X, posScale, invPosScale);
                        float pqy = QuantizeScalar(rawPhysPos.Y, posScale, invPosScale);
                        if (nCells > 1)
                        {
                            if (rawPhysPos.X >= 0f && pqx < 0f) pqx = 0f;
                            else if (rawPhysPos.X < nCells && pqx >= nCells) pqx = maxCoord;
                            if (rawPhysPos.Y >= 0f && pqy < 0f) pqy = 0f;
                            else if (rawPhysPos.Y < nCells && pqy >= nCells) pqy = maxCoord;
                        }
                        preSnapPos = new PointF(pqx, pqy);
                    }

                    if (midpointMode != ZombieMidpointCanceller.ModeOff)
                    {
                        bool hasArb = NativePhysicsDirectAccessor.IsEnabled && NativePhysicsDirectAccessor.HasActiveArbiter(body.Handle);
                        ZombieMidpointCanceller.ObserveBody(0, midpointMode, ent, rawPhysPos, rawPhysVel, preSnapPos, hasArb, posValid, velValid, posScale, velScale);
                    }

                    bool anyChanged = false;

                    if (posScaleInt > 0 && posValid)
                    {
                        float qx = QuantizeScalar(rawPhysPos.X, posScale, invPosScale);
                        float qy = QuantizeScalar(rawPhysPos.Y, posScale, invPosScale);
                        if (nCells > 1)
                        {
                            if (rawPhysPos.X >= 0f && qx < 0f) qx = 0f;
                            else if (rawPhysPos.X < nCells && qx >= nCells) qx = maxCoord;
                            if (rawPhysPos.Y >= 0f && qy < 0f) qy = 0f;
                            else if (rawPhysPos.Y < nCells && qy >= nCells) qy = maxCoord;
                        }
                        var qPos = new PointF(qx, qy);

                        if (rawPhysPos.X != qx || rawPhysPos.Y != qy)
                        {
                            body.PhysicPosition = qPos;
                            anyChanged = true;
                        }

                        // Keep LastPositionComputed / ent.LastPosition untouched when the body moved this step
                        // so RenderVisualInterpolationPatch continues interpolating cleanly; only sync Last*
                        // when snapping an already-stationary body onto the grid.
                        bool wasStationary = body.LastPositionComputed == body.PositionComputed && body.PositionComputed == rawPhysPos;
                        if (body.PositionComputed.X != qx || body.PositionComputed.Y != qy)
                        {
                            body.PositionComputed = qPos;
                            anyChanged = true;
                        }
                        if (wasStationary && (body.LastPositionComputed.X != qx || body.LastPositionComputed.Y != qy))
                        {
                            body.LastPositionComputed = qPos;
                        }

                        PointF entPos = ent.Position;
                        if (entPos.X != qx || entPos.Y != qy)
                        {
                            ent.Position = qPos;
                            anyChanged = true;
                        }
                        if (wasStationary && (ent.LastPosition.X != qx || ent.LastPosition.Y != qy))
                        {
                            ent.LastPosition = qPos;
                        }
                    }

                    if (velScaleInt > 0 && velValid)
                    {
                        float qvx = QuantizeScalar(rawPhysVel.X, velScale, invVelScale);
                        float qvy = QuantizeScalar(rawPhysVel.Y, velScale, invVelScale);
                        var qVel = new PointF(qvx, qvy);

                        if (rawPhysVel.X != qvx || rawPhysVel.Y != qvy || origPhysVel.X != qvx || origPhysVel.Y != qvy)
                        {
                            body.PhysicVelocity = qVel;
                            anyChanged = true;
                        }
                        if (body.Velocity.X != qvx || body.Velocity.Y != qvy)
                        {
                            body.Velocity = qVel;
                            anyChanged = true;
                        }
                    }
                    else if (velValid)
                    {
                        float mvx = MaskVelocityMantissa(rawPhysVel.X);
                        float mvy = MaskVelocityMantissa(rawPhysVel.Y);
                        var mVel = new PointF(mvx, mvy);
                        if (mvx != origPhysVel.X || mvy != origPhysVel.Y)
                        {
                            body.PhysicVelocity = mVel;
                            anyChanged = true;
                        }
                        if (body.Velocity.X != mvx || body.Velocity.Y != mvy)
                        {
                            body.Velocity = mVel;
                            anyChanged = true;
                        }
                    }

                    if (anyChanged) modified++;
                }
            }

            if (midpointMode != ZombieMidpointCanceller.ModeOff)
            {
                int simTick = DXGame.Current?.IAIterationInt ?? 0;
                if (midpointMode == ZombieMidpointCanceller.ModeHostCollect)
                    ZombieMidpointCanceller.FinishHostPhysicsStep(simTick, posScaleInt, 1);
                else if (midpointMode == ZombieMidpointCanceller.ModeClientCapture)
                    ZombieMidpointCanceller.FinishClientPhysicsStepAndApply(simTick, posScaleInt, 1, nCells);
            }

            LockstepClock.SyncedDynamicBodyCount = dynTotal;
            if (samplePerf)
            {
                DeterministicSandboxPatches.DiagPhysQuantTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                DeterministicSandboxPatches.DiagPhysQuantModified += modified;
                DeterministicSandboxPatches.DiagPhysQuantDynTotal += dynTotal;
            }
        }

        private struct NativePhysWrite
        {
            public DXPhysicBody Body;
            public bool WritePos;
            public PointF Pos;
            public bool WriteVel;
            public PointF Vel;
            public bool PreserveIdleTime;
        }

        private struct CrossedBodyWrite
        {
            public DXPhysicBody Body;
            public DXEntity Ent;
            public bool HighBitVfx;
            public bool DidMoveStep;
            public bool WriteNativePos;
            public bool WriteNativeVel;
            public bool PreserveIdleTime;
            public bool WritePosComp;
            public bool WriteLastComp;
            public bool WriteEntLastPos;
            public bool WriteManagedVel;
            public PointF TargetPos;
            public PointF TargetVel;
            public PointF EntPos;
            public PointF NewLastComp;
            public PointF NewEntLastPos;
            public bool AnyChanged;
        }

        internal struct PullCandidate
        {
            public DXEntity Ent;
            public object CSprite;
        }

        private const int MaxPhysicsWorkers = 8;
        private const int MaxPhysicsChunks = 32;
        private static bool _mergedPhysAccessorsTried;
        private static bool _mergedPhysAccessorsReady;
        internal static bool IsMergedPhysicsReadbackReady => _mergedPhysAccessorsReady;
        private static Func<DXEntity, PointF> _physGetRawPos;
        private static Action<DXEntity, PointF> _physSetRawPos;
        private static Func<DXEntity, PointF> _physGetRawLastPos;
        private static Action<DXEntity, PointF> _physSetRawLastPos;
        private static Func<DXEntity, Point> _physGetRawCell;
        private static Func<DXEntity, int> _physGetRawIndex;
        private static List<NativePhysWrite>[] _physNativeQueues;
        private static List<CrossedBodyWrite>[] _physCrossedQueues;
        private static List<PullCandidate>[] _physPullCandidateQueues;
        internal static int _physPullWorkerCount;
        internal static DXLevel _physPullLevel;
        private static int[] _physModCounts;
        private static int[] _physDynCounts;

        // T1-4 fine-grained physFor2 breakdown telemetry (EMA ms/step, sampled only when DiagPerfSamplingActive)
        internal static double DiagPhys2Phase1Ms;
        internal static double DiagPhys2Phase2AMs;
        internal static double DiagPhys2Phase2BMs;
        internal static double DiagPhys2M6AdvMs;
        internal static double DiagPhys2CrossedAvg;

        internal static void ResetPhys2DiagCounters()
        {
            DiagPhys2Phase1Ms = 0.0;
            DiagPhys2Phase2AMs = 0.0;
            DiagPhys2Phase2BMs = 0.0;
            DiagPhys2M6AdvMs = 0.0;
            DiagPhys2CrossedAvg = 0.0;
        }

        internal static unsafe class NativePhysicsDirectAccessor
        {
            private const string NativeDll = "DXPhysicsNative.dll";

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern IntPtr Space_Create(float gravityX, float gravityY, int iterations);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern void Space_Dispose(IntPtr space);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern void Space_Step(IntPtr space, float timeStep);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern IntPtr Body_CreateCircle(IntPtr space, float mass, float x, float y, float radius);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern void Body_Dispose(IntPtr body);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern float Body_GetMass(IntPtr body);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern PointF Body_GetPosition(IntPtr body);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern void Body_SetPosition(IntPtr body, float x, float y);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern PointF Body_GetVelocity(IntPtr body);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern void Body_SetVelocity(IntPtr body, float x, float y);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern PointF Body_GetForce(IntPtr body);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern void Body_SetForce(IntPtr body, float x, float y);

            // Verified x64 Chipmunk offsets in DXPhysicsNative.dll (0xB8-byte cpBody, 0x1B8-byte cpSpace)
            private const int SpaceIterationsOffset = 0x00;
            private const int BodyStructSize = 0xB8;
            private const int BodyMassOffset = 0x10;
            private const int BodyCogOffset = 0x20;
            private const int BodyPosOffset = 0x28;
            private const int BodyVelOffset = 0x30;
            private const int BodyForceOffset = 0x38;
            private const int BodyAngleOffset = 0x40;
            private const int BodyRotOffset = 0x4C;      // 4 floats: a, b, c, d (identity = 1, 0, 0, 1)
            private const int BodyTxOffset = 0x5C;       // 2 floats: tx, ty (== p when cog == (0,0))
            private const int BodyArbiterListOffset = 0x90;
            private const int BodyConstraintListOffset = 0x98;
            private const int BodySleepingRootOffset = 0xA0;
            private const int BodyIdleTimeOffset = 0xB0;
            private const int ArbiterBodyAOffset = 0x28;
            private const int ArbiterBodyBOffset = 0x30;
            private const int ArbiterNextAOffset = 0x38;
            private const int ArbiterNextBOffset = 0x48;

            private static readonly bool _disabledByEnv =
                string.Equals(Environment.GetEnvironmentVariable("TABCOOP_DISABLE_DIRECT_PHYS"), "1", StringComparison.Ordinal);

            private static readonly object _verifyLock = new object();
            private static volatile bool _verifiedAttempted;
            private static volatile bool _enabled;

            internal static bool IsEnabled => _enabled && !DeterministicPhysics.DeterministicPhysicsWorld.IsActive;

            internal static bool TryVerifyAndEnable()
            {
                if (_enabled) return true;
                if (_verifiedAttempted || _disabledByEnv) return false;
                lock (_verifyLock)
                {
                    if (_verifiedAttempted) return _enabled;
                    _verifiedAttempted = true;
                    _enabled = RunSandboxVerification();
                    return _enabled;
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static PointF ReadPos(IntPtr handle) => *(PointF*)((byte*)handle + BodyPosOffset);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static PointF ReadVel(IntPtr handle) => *(PointF*)((byte*)handle + BodyVelOffset);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static float ReadMass(IntPtr handle) => *(float*)((byte*)handle + BodyMassOffset);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static PointF ReadForce(IntPtr handle) => *(PointF*)((byte*)handle + BodyForceOffset);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static float ReadIdleTimeIfAwake(IntPtr handle)
            {
                if (!IsEnabled || handle == IntPtr.Zero || DeterministicPhysics.DeterministicPhysicsWorld.IsSyntheticBodyHandle(handle)) return 0f;
                byte* b = (byte*)handle;
                if (*(IntPtr*)(b + BodySleepingRootOffset) != IntPtr.Zero) return 0f;
                float t = *(float*)(b + BodyIdleTimeOffset);
                return (t > 0f && !float.IsNaN(t) && !float.IsInfinity(t)) ? t : 0f;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static void WriteIdleTimeIfAwake(IntPtr handle, float idleTime)
            {
                if (!IsEnabled || handle == IntPtr.Zero || DeterministicPhysics.DeterministicPhysicsWorld.IsSyntheticBodyHandle(handle) || idleTime <= 0f || float.IsNaN(idleTime) || float.IsInfinity(idleTime))
                    return;
                byte* b = (byte*)handle;
                if (*(IntPtr*)(b + BodySleepingRootOffset) != IntPtr.Zero) return;
                if (*(float*)(b + BodyIdleTimeOffset) < float.PositiveInfinity)
                    *(float*)(b + BodyIdleTimeOffset) = idleTime;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static bool HasActiveArbiter(IntPtr handle) =>
                IsEnabled && handle != IntPtr.Zero && !DeterministicPhysics.DeterministicPhysicsWorld.IsSyntheticBodyHandle(handle) && *(IntPtr*)((byte*)handle + BodyArbiterListOffset) != IntPtr.Zero;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static bool CanDirectWriteAwakeForce(IntPtr handle)
            {
                if (!IsEnabled || handle == IntPtr.Zero || DeterministicPhysics.DeterministicPhysicsWorld.IsSyntheticBodyHandle(handle)) return false;
                byte* b = (byte*)handle;
                if (*(IntPtr*)(b + BodySleepingRootOffset) != IntPtr.Zero) return false;
                if (*(float*)(b + BodyMassOffset) >= float.PositiveInfinity) return false;
                if (*(float*)(b + BodyIdleTimeOffset) >= float.PositiveInfinity) return false;

                IntPtr arb = *(IntPtr*)(b + BodyArbiterListOffset);
                int hops = 0;
                while (arb != IntPtr.Zero)
                {
                    if (++hops > 1024) return false;
                    byte* aPtr = (byte*)arb;
                    IntPtr bodyA = *(IntPtr*)(aPtr + ArbiterBodyAOffset);
                    IntPtr other = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterBodyBOffset) : bodyA;
                    if (other == IntPtr.Zero) return false;
                    if (*(IntPtr*)((byte*)other + BodySleepingRootOffset) != IntPtr.Zero) return false;
                    arb = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterNextAOffset) : *(IntPtr*)(aPtr + ArbiterNextBOffset);
                }
                return true;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static void WriteAwakeForceDirect(IntPtr handle, PointF newForce)
            {
                byte* b = (byte*)handle;
                IntPtr arb = *(IntPtr*)(b + BodyArbiterListOffset);
                while (arb != IntPtr.Zero)
                {
                    byte* aPtr = (byte*)arb;
                    IntPtr bodyA = *(IntPtr*)(aPtr + ArbiterBodyAOffset);
                    IntPtr other = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterBodyBOffset) : bodyA;
                    byte* oPtr = (byte*)other;
                    if (*(float*)(oPtr + BodyIdleTimeOffset) < float.PositiveInfinity)
                        *(float*)(oPtr + BodyIdleTimeOffset) = 0f;
                    arb = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterNextAOffset) : *(IntPtr*)(aPtr + ArbiterNextBOffset);
                }
                *(PointF*)(b + BodyForceOffset) = newForce;
                *(float*)(b + BodyIdleTimeOffset) = 0f;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static bool IsBodyAtRestZeroVelAndForce(IntPtr handle)
            {
                if (!IsEnabled || handle == IntPtr.Zero || DeterministicPhysics.DeterministicPhysicsWorld.IsSyntheticBodyHandle(handle)) return false;
                byte* b = (byte*)handle;
                float vx = *(float*)(b + BodyVelOffset);
                float vy = *(float*)(b + BodyVelOffset + 4);
                if (vx * vx + vy * vy >= 0.0001f) return false;
                float fx = *(float*)(b + BodyForceOffset);
                float fy = *(float*)(b + BodyForceOffset + 4);
                return fx == 0f && fy == 0f;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static bool TryDirectWritePhase1LockFree(
                IntPtr handle,
                bool writePos,
                PointF pos,
                bool writeVel,
                PointF vel,
                bool preserveIdleTime,
                bool allowAwakeArbiters,
                out bool usedArbiterWalk)
            {
                usedArbiterWalk = false;
                byte* b = (byte*)handle;
                if (*(IntPtr*)(b + BodySleepingRootOffset) != IntPtr.Zero) return false;
                IntPtr arb = *(IntPtr*)(b + BodyArbiterListOffset);
                if (arb != IntPtr.Zero && !allowAwakeArbiters) return false;
                if (*(IntPtr*)(b + BodyConstraintListOffset) != IntPtr.Zero) return false;
                if (*(float*)(b + BodyMassOffset) >= float.PositiveInfinity) return false;
                if (*(float*)(b + BodyIdleTimeOffset) >= float.PositiveInfinity) return false;
                if (writePos)
                {
                    if (*(long*)(b + BodyCogOffset) != 0L) return false;
                    if (*(float*)(b + BodyAngleOffset) != 0f) return false;
                    if (*(float*)(b + BodyRotOffset) != 1f
                        || *(float*)(b + BodyRotOffset + 4) != 0f
                        || *(float*)(b + BodyRotOffset + 8) != 0f
                        || *(float*)(b + BodyRotOffset + 12) != 1f)
                        return false;
                }
                if (arb != IntPtr.Zero)
                {
                    int hops = 0;
                    IntPtr cur = arb;
                    while (cur != IntPtr.Zero)
                    {
                        if (++hops > 1024) return false;
                        byte* aPtr = (byte*)cur;
                        IntPtr bodyA = *(IntPtr*)(aPtr + ArbiterBodyAOffset);
                        IntPtr other = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterBodyBOffset) : bodyA;
                        if (other == IntPtr.Zero) return false;
                        if (*(IntPtr*)((byte*)other + BodySleepingRootOffset) != IntPtr.Zero) return false;
                        cur = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterNextAOffset) : *(IntPtr*)(aPtr + ArbiterNextBOffset);
                    }
                    if (!preserveIdleTime)
                    {
                        cur = arb;
                        while (cur != IntPtr.Zero)
                        {
                            byte* aPtr = (byte*)cur;
                            IntPtr bodyA = *(IntPtr*)(aPtr + ArbiterBodyAOffset);
                            IntPtr other = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterBodyBOffset) : bodyA;
                            byte* oPtr = (byte*)other;
                            if (*(float*)(oPtr + BodyIdleTimeOffset) < float.PositiveInfinity)
                                *(float*)(oPtr + BodyIdleTimeOffset) = 0f;
                            cur = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterNextAOffset) : *(IntPtr*)(aPtr + ArbiterNextBOffset);
                        }
                    }
                    usedArbiterWalk = true;
                }
                if (writePos)
                {
                    *(PointF*)(b + BodyPosOffset) = pos;
                    *(PointF*)(b + BodyTxOffset) = pos;
                }
                if (writeVel)
                {
                    *(PointF*)(b + BodyVelOffset) = vel;
                }
                if (!preserveIdleTime)
                    *(float*)(b + BodyIdleTimeOffset) = 0f;
                return true;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static bool TryDirectWriteSequential(
                IntPtr handle,
                bool writePos,
                PointF pos,
                bool writeVel,
                PointF vel,
                bool preserveIdleTime = false)
            {
                if (handle == IntPtr.Zero) return false;
                byte* b = (byte*)handle;
                if (*(IntPtr*)(b + BodySleepingRootOffset) != IntPtr.Zero) return false;
                if (*(IntPtr*)(b + BodyConstraintListOffset) != IntPtr.Zero) return false;
                if (*(float*)(b + BodyMassOffset) >= float.PositiveInfinity) return false;
                if (*(float*)(b + BodyIdleTimeOffset) >= float.PositiveInfinity) return false;
                if (writePos)
                {
                    if (*(long*)(b + BodyCogOffset) != 0L) return false;
                    if (*(float*)(b + BodyAngleOffset) != 0f) return false;
                    if (*(float*)(b + BodyRotOffset) != 1f
                        || *(float*)(b + BodyRotOffset + 4) != 0f
                        || *(float*)(b + BodyRotOffset + 8) != 0f
                        || *(float*)(b + BodyRotOffset + 12) != 1f)
                        return false;
                }

                // Walk arbiterList only to verify all dynamic neighbors are awake; if any neighbor
                // were sleeping we fall back cleanly to native Body_SetPosition / Body_SetVelocity.
                IntPtr arb = *(IntPtr*)(b + BodyArbiterListOffset);
                if (arb != IntPtr.Zero)
                {
                    int hops = 0;
                    while (arb != IntPtr.Zero)
                    {
                        if (++hops > 1024) return false;
                        byte* aPtr = (byte*)arb;
                        IntPtr bodyA = *(IntPtr*)(aPtr + ArbiterBodyAOffset);
                        IntPtr other = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterBodyBOffset) : bodyA;
                        if (other == IntPtr.Zero) return false;
                        byte* oPtr = (byte*)other;
                        if (*(IntPtr*)(oPtr + BodySleepingRootOffset) != IntPtr.Zero) return false;
                        arb = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterNextAOffset) : *(IntPtr*)(aPtr + ArbiterNextBOffset);
                    }
                    if (!preserveIdleTime)
                    {
                        // Second pass: clear dynamic neighbor idleTime (exact match to cpBodyActivate).
                        arb = *(IntPtr*)(b + BodyArbiterListOffset);
                        while (arb != IntPtr.Zero)
                        {
                            byte* aPtr = (byte*)arb;
                            IntPtr bodyA = *(IntPtr*)(aPtr + ArbiterBodyAOffset);
                            IntPtr other = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterBodyBOffset) : bodyA;
                            byte* oPtr = (byte*)other;
                            if (*(float*)(oPtr + BodyIdleTimeOffset) < float.PositiveInfinity)
                                *(float*)(oPtr + BodyIdleTimeOffset) = 0f;
                            arb = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterNextAOffset) : *(IntPtr*)(aPtr + ArbiterNextBOffset);
                        }
                    }
                }

                if (writePos)
                {
                    *(PointF*)(b + BodyPosOffset) = pos;
                    *(PointF*)(b + BodyTxOffset) = pos;
                }
                if (writeVel)
                {
                    *(PointF*)(b + BodyVelOffset) = vel;
                }
                if (!preserveIdleTime)
                    *(float*)(b + BodyIdleTimeOffset) = 0f;
                return true;
            }

            internal static bool TrySetSpaceIterations(IntPtr spaceHandle, int iterations)
            {
                if (!_enabled || spaceHandle == IntPtr.Zero || iterations <= 0) return false;
                *(int*)((byte*)spaceHandle + SpaceIterationsOffset) = iterations;
                return true;
            }

            private static bool RunSandboxVerification()
            {
                IntPtr sp = IntPtr.Zero;
                IntPtr b1 = IntPtr.Zero;
                IntPtr b2 = IntPtr.Zero;
                try
                {
                    sp = Space_Create(1.25f, -2.5f, 10);
                    if (sp == IntPtr.Zero)
                    {
                        ModLogger.Warn("[Perf] NativePhysicsDirectAccessor disabled: Space_Create returned null.");
                        return false;
                    }
                    byte* spPtr = (byte*)sp;
                    if (*(int*)(spPtr + SpaceIterationsOffset) != 10
                        || *(float*)(spPtr + 4) != 1.25f
                        || *(float*)(spPtr + 8) != -2.5f)
                    {
                        ModLogger.Warn("[Perf] NativePhysicsDirectAccessor disabled: cpSpace layout mismatch.");
                        return false;
                    }

                    b1 = Body_CreateCircle(sp, 2.5f, 12.25f, 34.75f, 0.5f);
                    b2 = Body_CreateCircle(sp, 2.5f, 12.75f, 34.75f, 0.5f);
                    if (b1 == IntPtr.Zero || b2 == IntPtr.Zero)
                    {
                        ModLogger.Warn("[Perf] NativePhysicsDirectAccessor disabled: Body_CreateCircle returned null.");
                        return false;
                    }

                    Body_SetVelocity(b1, -1.5f, 2.25f);
                    Body_SetForce(b1, 7.0f, -8.5f);
                    byte* p1 = (byte*)b1;

                    PointF gp = Body_GetPosition(b1);
                    PointF gv = Body_GetVelocity(b1);
                    PointF gf = Body_GetForce(b1);
                    float gm = Body_GetMass(b1);
                    if (gm != 2.5f || *(float*)(p1 + BodyMassOffset) != gm
                        || *(long*)(p1 + BodyCogOffset) != 0L
                        || gp.X != 12.25f || gp.Y != 34.75f
                        || *(float*)(p1 + BodyPosOffset) != gp.X || *(float*)(p1 + BodyPosOffset + 4) != gp.Y
                        || gv.X != -1.5f || gv.Y != 2.25f
                        || *(float*)(p1 + BodyVelOffset) != gv.X || *(float*)(p1 + BodyVelOffset + 4) != gv.Y
                        || gf.X != 7.0f || gf.Y != -8.5f
                        || *(float*)(p1 + BodyForceOffset) != gf.X || *(float*)(p1 + BodyForceOffset + 4) != gf.Y
                        || *(float*)(p1 + BodyAngleOffset) != 0f
                        || *(IntPtr*)(p1 + BodyArbiterListOffset) != IntPtr.Zero
                        || *(IntPtr*)(p1 + BodyConstraintListOffset) != IntPtr.Zero
                        || *(IntPtr*)(p1 + BodySleepingRootOffset) != IntPtr.Zero
                        || *(float*)(p1 + BodyIdleTimeOffset) != 0f)
                    {
                        ModLogger.Warn("[Perf] NativePhysicsDirectAccessor disabled: cpBody field offset verification failed.");
                        return false;
                    }

                    // 1. Snapshot diff of Body_SetVelocity across all 0xB8 cpBody bytes
                    *(float*)(p1 + BodyIdleTimeOffset) = 1.25f;
                    byte[] before = new byte[BodyStructSize];
                    byte[] after = new byte[BodyStructSize];
                    Marshal.Copy(b1, before, 0, BodyStructSize);
                    Body_SetVelocity(b1, 4.75f, -3.125f);
                    Marshal.Copy(b1, after, 0, BodyStructSize);
                    for (int i = 0; i < BodyStructSize; i++)
                    {
                        if (before[i] == after[i]) continue;
                        bool allowed = (i >= BodyVelOffset && i < BodyVelOffset + 8)
                            || (i >= BodyIdleTimeOffset && i < BodyIdleTimeOffset + 4);
                        if (!allowed)
                        {
                            ModLogger.Warn($"[Perf] NativePhysicsDirectAccessor disabled: unexpected SetVelocity write at +0x{i:X2}.");
                            return false;
                        }
                    }
                    if (*(float*)(p1 + BodyIdleTimeOffset) != 0f)
                    {
                        ModLogger.Warn("[Perf] NativePhysicsDirectAccessor disabled: SetVelocity did not clear idleTime.");
                        return false;
                    }

                    // 2. Snapshot diff of Body_SetPosition across all 0xB8 cpBody bytes
                    *(float*)(p1 + BodyIdleTimeOffset) = 2.5f;
                    Marshal.Copy(b1, before, 0, BodyStructSize);
                    Body_SetPosition(b1, 99.5f, 123.75f);
                    Marshal.Copy(b1, after, 0, BodyStructSize);
                    for (int i = 0; i < BodyStructSize; i++)
                    {
                        if (before[i] == after[i]) continue;
                        bool allowed = (i >= BodyPosOffset && i < BodyPosOffset + 8)
                            || (i >= BodyTxOffset && i < BodyTxOffset + 8)
                            || (i >= BodyIdleTimeOffset && i < BodyIdleTimeOffset + 4);
                        if (!allowed)
                        {
                            ModLogger.Warn($"[Perf] NativePhysicsDirectAccessor disabled: unexpected SetPosition write at +0x{i:X2}.");
                            return false;
                        }
                    }
                    if (*(float*)(p1 + BodyPosOffset) != 99.5f || *(float*)(p1 + BodyPosOffset + 4) != 123.75f
                        || *(float*)(p1 + BodyTxOffset) != 99.5f || *(float*)(p1 + BodyTxOffset + 4) != 123.75f
                        || *(float*)(p1 + BodyRotOffset) != 1f || *(float*)(p1 + BodyRotOffset + 4) != 0f
                        || *(float*)(p1 + BodyRotOffset + 8) != 0f || *(float*)(p1 + BodyRotOffset + 12) != 1f
                        || *(float*)(p1 + BodyIdleTimeOffset) != 0f)
                    {
                        ModLogger.Warn("[Perf] NativePhysicsDirectAccessor disabled: SetPosition transform check failed.");
                        return false;
                    }

                    // Verify direct write produces bit-identical memory vs Body_SetPosition & Body_SetForce
                    if (!TryDirectWritePhase1LockFree(b1, true, new PointF(-45.25f, 77.125f), true, new PointF(-0.5f, 1.25f), false, false, out _))
                    {
                        ModLogger.Warn("[Perf] NativePhysicsDirectAccessor disabled: TryDirectWritePhase1LockFree rejected test body.");
                        return false;
                    }
                    *(float*)(p1 + BodyIdleTimeOffset) = 1.75f;
                    Marshal.Copy(b1, before, 0, BodyStructSize);
                    Body_SetForce(b1, 13.5f, -21.25f);
                    Marshal.Copy(b1, after, 0, BodyStructSize);
                    for (int i = 0; i < BodyStructSize; i++)
                    {
                        if (before[i] == after[i]) continue;
                        bool allowed = (i >= BodyForceOffset && i < BodyForceOffset + 8)
                            || (i >= BodyIdleTimeOffset && i < BodyIdleTimeOffset + 4);
                        if (!allowed)
                        {
                            ModLogger.Warn($"[Perf] NativePhysicsDirectAccessor disabled: unexpected SetForce write at +0x{i:X2}.");
                            return false;
                        }
                    }
                    Body_SetForce(b1, 7.0f, -8.5f);
                    Marshal.Copy(b1, before, 0, BodyStructSize);
                    Body_SetPosition(b1, -45.25f, 77.125f);
                    Body_SetVelocity(b1, -0.5f, 1.25f);
                    Marshal.Copy(b1, after, 0, BodyStructSize);
                    for (int i = 0; i < BodyStructSize; i++)
                    {
                        if (before[i] != after[i])
                        {
                            ModLogger.Warn($"[Perf] NativePhysicsDirectAccessor disabled: direct vs P/Invoke mismatch at +0x{i:X2}.");
                            return false;
                        }
                    }

                    // 3. Verify arbiterList neighbor activation loop after Space_Step collision
                    Body_SetPosition(b1, 12.25f, 34.75f);
                    Space_Step(sp, 1f / 12f);
                    if (*(IntPtr*)(p1 + BodyArbiterListOffset) == IntPtr.Zero)
                    {
                        ModLogger.Warn("[Perf] NativePhysicsDirectAccessor disabled: overlapping Space_Step produced no arbiter.");
                        return false;
                    }
                    byte* p2 = (byte*)b2;
                    *(float*)(p1 + BodyIdleTimeOffset) = 2.0f;
                    *(float*)(p2 + BodyIdleTimeOffset) = 3.5f;
                    if (!TryDirectWriteSequential(b1, true, new PointF(12.375f, 34.875f), true, new PointF(0.25f, -0.25f))
                        || *(float*)(p1 + BodyIdleTimeOffset) != 0f
                        || *(float*)(p2 + BodyIdleTimeOffset) != 0f)
                    {
                        ModLogger.Warn("[Perf] NativePhysicsDirectAccessor disabled: sequential arbiter neighbor activation verification failed.");
                        return false;
                    }

                    ModLogger.Info("[Perf] NativePhysicsDirectAccessor self-check VERIFIED (0xB8 cpBody + 0x1B8 cpSpace bit-exact).");
                    return true;
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[Perf] NativePhysicsDirectAccessor verification exception (falling back to P/Invoke): {ex.Message}");
                    return false;
                }
                finally
                {
                    if (b1 != IntPtr.Zero) try { Body_Dispose(b1); } catch { }
                    if (b2 != IntPtr.Zero) try { Body_Dispose(b2); } catch { }
                    if (sp != IntPtr.Zero) try { Space_Dispose(sp); } catch { }
                }
            }
        }

        private static bool EnsureMergedPhysicsAccessors()
        {
            if (_mergedPhysAccessorsTried) return _mergedPhysAccessorsReady;
            _mergedPhysAccessorsTried = true;
            try
            {
                NativePhysicsDirectAccessor.TryVerifyAndEnable();
                var fPos = typeof(DXEntity).GetField("_Position", BindingFlags.NonPublic | BindingFlags.Instance);
                var fLastPos = typeof(DXEntity).GetField("_LastPosition", BindingFlags.NonPublic | BindingFlags.Instance);
                var fCell = typeof(DXEntity).GetField("_Cell", BindingFlags.NonPublic | BindingFlags.Instance);
                if (fPos == null || fPos.FieldType != typeof(PointF)
                    || fLastPos == null || fLastPos.FieldType != typeof(PointF)
                    || fCell == null || fCell.FieldType != typeof(Point))
                {
                    ModLogger.Warn("[Perf] Merged physics accessors missing DXEntity private fields; using sequential fallback.");
                    return false;
                }

                var mod = typeof(LockstepClock).Module;

                var dmGp = new DynamicMethod("TABCoop_PhysGetRawPos", typeof(PointF), new[] { typeof(DXEntity) }, mod, true);
                var ilGp = dmGp.GetILGenerator();
                ilGp.Emit(OpCodes.Ldarg_0); ilGp.Emit(OpCodes.Ldfld, fPos); ilGp.Emit(OpCodes.Ret);
                _physGetRawPos = (Func<DXEntity, PointF>)dmGp.CreateDelegate(typeof(Func<DXEntity, PointF>));

                var dmSp = new DynamicMethod("TABCoop_PhysSetRawPos", typeof(void), new[] { typeof(DXEntity), typeof(PointF) }, mod, true);
                var ilSp = dmSp.GetILGenerator();
                ilSp.Emit(OpCodes.Ldarg_0); ilSp.Emit(OpCodes.Ldarg_1); ilSp.Emit(OpCodes.Stfld, fPos); ilSp.Emit(OpCodes.Ret);
                _physSetRawPos = (Action<DXEntity, PointF>)dmSp.CreateDelegate(typeof(Action<DXEntity, PointF>));

                var dmGlp = new DynamicMethod("TABCoop_PhysGetRawLastPos", typeof(PointF), new[] { typeof(DXEntity) }, mod, true);
                var ilGlp = dmGlp.GetILGenerator();
                ilGlp.Emit(OpCodes.Ldarg_0); ilGlp.Emit(OpCodes.Ldfld, fLastPos); ilGlp.Emit(OpCodes.Ret);
                _physGetRawLastPos = (Func<DXEntity, PointF>)dmGlp.CreateDelegate(typeof(Func<DXEntity, PointF>));

                var dmSlp = new DynamicMethod("TABCoop_PhysSetRawLastPos", typeof(void), new[] { typeof(DXEntity), typeof(PointF) }, mod, true);
                var ilSlp = dmSlp.GetILGenerator();
                ilSlp.Emit(OpCodes.Ldarg_0); ilSlp.Emit(OpCodes.Ldarg_1); ilSlp.Emit(OpCodes.Stfld, fLastPos); ilSlp.Emit(OpCodes.Ret);
                _physSetRawLastPos = (Action<DXEntity, PointF>)dmSlp.CreateDelegate(typeof(Action<DXEntity, PointF>));

                var dmGc = new DynamicMethod("TABCoop_PhysGetRawCell", typeof(Point), new[] { typeof(DXEntity) }, mod, true);
                var ilGc = dmGc.GetILGenerator();
                ilGc.Emit(OpCodes.Ldarg_0); ilGc.Emit(OpCodes.Ldfld, fCell); ilGc.Emit(OpCodes.Ret);
                _physGetRawCell = (Func<DXEntity, Point>)dmGc.CreateDelegate(typeof(Func<DXEntity, Point>));

                var fIdx = typeof(DXEntity).GetField("_Index", BindingFlags.NonPublic | BindingFlags.Instance);
                if (fIdx != null && fIdx.FieldType == typeof(int))
                {
                    var dmGi = new DynamicMethod("TABCoop_PhysGetRawIdx", typeof(int), new[] { typeof(DXEntity) }, mod, true);
                    var ilGi = dmGi.GetILGenerator();
                    ilGi.Emit(OpCodes.Ldarg_0); ilGi.Emit(OpCodes.Ldfld, fIdx); ilGi.Emit(OpCodes.Ret);
                    _physGetRawIndex = (Func<DXEntity, int>)dmGi.CreateDelegate(typeof(Func<DXEntity, int>));
                }

                _physNativeQueues = new List<NativePhysWrite>[MaxPhysicsChunks];
                _physCrossedQueues = new List<CrossedBodyWrite>[MaxPhysicsChunks];
                _physPullCandidateQueues = new List<PullCandidate>[MaxPhysicsChunks];
                for (int c = 0; c < MaxPhysicsChunks; c++)
                {
                    _physNativeQueues[c] = new List<NativePhysWrite>(128);
                    _physCrossedQueues[c] = new List<CrossedBodyWrite>(32);
                    _physPullCandidateQueues[c] = new List<PullCandidate>(32);
                }
                _physModCounts = new int[MaxPhysicsChunks];
                _physDynCounts = new int[MaxPhysicsChunks];

                _mergedPhysAccessorsReady = true;
                ModLogger.Info("[Perf] Compiled DynamicMethods for Two-Phase Merged Physics Readback+Quantize.");
            }
            catch (Exception ex)
            {
                _mergedPhysAccessorsReady = false;
                ModLogger.Warn($"[Perf] EnsureMergedPhysicsAccessors failed (using sequential fallback): {ex.Message}");
            }
            return _mergedPhysAccessorsReady;
        }

        private static bool ApplyQuantizeSingleBody(DXPhysicBody body, int scaleInt, double scale, double invScale, int nCells, float maxCoord)
        {
            if (scaleInt <= 0) return false;
            DXEntity ent = body.GameEntity;
            if (ent == null || ent.Disposed || ent.PhysicalType != DXBodyType.Dynamic || (ent.ID & 0x8000000000000000UL) != 0UL)
                return false;
            if (SwarmAlgorithmicOptManager.IsKinematicBodyParked(ent) || ZombieSimulationLodManager.IsDormantBodyParkedOffMap(ent))
                return false;

            PointF rawPhysPos = body.PhysicPosition;
            bool posValid = IsFinite(rawPhysPos.X) && IsFinite(rawPhysPos.Y);
            PointF rawPhysVel = body.PhysicVelocity;
            bool velValid = IsFinite(rawPhysVel.X) && IsFinite(rawPhysVel.Y);
            bool anyChanged = false;

            if (posValid)
            {
                float qx = QuantizeScalar(rawPhysPos.X, scale, invScale);
                float qy = QuantizeScalar(rawPhysPos.Y, scale, invScale);
                if (nCells > 1)
                {
                    if (rawPhysPos.X >= 0f && qx < 0f) qx = 0f;
                    else if (rawPhysPos.X < nCells && qx >= nCells) qx = maxCoord;
                    if (rawPhysPos.Y >= 0f && qy < 0f) qy = 0f;
                    else if (rawPhysPos.Y < nCells && qy >= nCells) qy = maxCoord;
                }
                var qPos = new PointF(qx, qy);

                if (rawPhysPos.X != qx || rawPhysPos.Y != qy)
                {
                    body.PhysicPosition = qPos;
                    anyChanged = true;
                }

                bool wasStationary = body.LastPositionComputed == body.PositionComputed && body.PositionComputed == rawPhysPos;
                if (body.PositionComputed.X != qx || body.PositionComputed.Y != qy)
                {
                    body.PositionComputed = qPos;
                    anyChanged = true;
                }
                if (wasStationary && (body.LastPositionComputed.X != qx || body.LastPositionComputed.Y != qy))
                {
                    body.LastPositionComputed = qPos;
                }

                PointF entPos = ent.Position;
                if (entPos.X != qx || entPos.Y != qy)
                {
                    ent.Position = qPos;
                    anyChanged = true;
                }
                if (wasStationary && (ent.LastPosition.X != qx || ent.LastPosition.Y != qy))
                {
                    ent.LastPosition = qPos;
                }
            }

            if (velValid)
            {
                float qvx = QuantizeScalar(rawPhysVel.X, scale, invScale);
                float qvy = QuantizeScalar(rawPhysVel.Y, scale, invScale);
                var qVel = new PointF(qvx, qvy);

                if (rawPhysVel.X != qvx || rawPhysVel.Y != qvy)
                {
                    body.PhysicVelocity = qVel;
                    anyChanged = true;
                }
                if (body.Velocity.X != qvx || body.Velocity.Y != qvy)
                {
                    body.Velocity = qVel;
                    anyChanged = true;
                }
            }
            return anyChanged;
        }

        private static void ProcessPhysicsReadbackWorker(
            int chunkIdx,
            int midpointWorkerIdx,
            IList<DXPhysicBody> bodies,
            int sliceStart,
            int sliceEnd,
            int posScaleInt,
            double posScale,
            double invPosScale,
            int velScaleInt,
            double velScale,
            double invVelScale,
            int nCells,
            float maxCoord,
            bool collectPull,
            bool pullColdScan,
            HashSet<DXEntity> activePullSet,
            int midpointMode,
            int heteroUlp,
            int heteroTick)
        {
            var nativeQ = _physNativeQueues[chunkIdx];
            var crossedQ = _physCrossedQueues[chunkIdx];
            var pullQ = _physPullCandidateQueues[chunkIdx];
            nativeQ.Clear();
            crossedQ.Clear();
            pullQ.Clear();
            int modCount = 0;
            int dynCount = 0;

            var getPos = _physGetRawPos;
            var setPos = _physSetRawPos;
            var getLastPos = _physGetRawLastPos;
            var setLastPos = _physSetRawLastPos;
            var getCell = _physGetRawCell;
            var getIdx = _physGetRawIndex;
            bool detPhys = DeterministicPhysics.DeterministicPhysicsWorld.IsActive;
            bool directPhys = !detPhys && NativePhysicsDirectAccessor.IsEnabled;
            bool allowAwakeArb = !detPhys && SwarmAlgorithmicOptManager.OptPhysBridgeParActive;
            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive;
            long arbDirectCount = 0;

            for (int i = sliceStart; i < sliceEnd; i++)
            {
                DXPhysicBody body = bodies[i];
                if (body == null) continue;
                IntPtr h = body.Handle;
                if (h == IntPtr.Zero) continue;

                DXEntity ent = body.GameEntity;
                if (ent == null || ent.Disposed) continue;
                if (ent.PhysicalType != DXBodyType.Dynamic) continue;

                if (SwarmAlgorithmicOptManager.IsKinematicBodyParked(ent) || ZombieSimulationLodManager.IsDormantBodyParkedOffMap(ent))
                    continue;

                if ((ent.ID & 0x8000000000000000UL) != 0UL)
                {
                    crossedQ.Add(new CrossedBodyWrite { Body = body, Ent = ent, HighBitVfx = true });
                    continue;
                }

                dynCount++;

                PointF entPos = getPos(ent);
                PointF entLastPos = getLastPos(ent);
                PointF rawPhysPos;
                PointF rawPhysVel = PointF.Empty;
                bool hasDetVel = false;
                if (detPhys && DeterministicPhysics.DeterministicPhysicsWorld.TryGetPosVelFast(h, out rawPhysPos, out rawPhysVel))
                {
                    hasDetVel = true;
                }
                else
                {
                    rawPhysPos = directPhys ? NativePhysicsDirectAccessor.ReadPos(h) : body.PhysicPosition;
                }
                bool didMoveStep = !(entPos == rawPhysPos) || !(entLastPos == rawPhysPos);

                PointF managedVel = body.Velocity;
                PointF oldPosComp = body.PositionComputed;
                PointF oldLastComp = body.LastPositionComputed;

                if (!didMoveStep && managedVel.X == 0f && managedVel.Y == 0f && oldPosComp == oldLastComp && oldPosComp == entPos)
                {
                    if (posScaleInt <= 0
                        || (IsFinite(oldPosComp.X) && IsFinite(oldPosComp.Y)
                            && QuantizeScalar(oldPosComp.X, posScale, invPosScale) == oldPosComp.X
                            && QuantizeScalar(oldPosComp.Y, posScale, invPosScale) == oldPosComp.Y))
                    {
                        if (collectPull && (pullColdScan || (activePullSet != null && activePullSet.Contains(ent))))
                        {
                            if (CSpritePullIsolationPatch.TryPreparePullCandidate(ent, out object cs))
                                pullQ.Add(new PullCandidate { Ent = ent, CSprite = cs });
                        }
                        continue;
                    }
                }

                bool posValid = IsFinite(rawPhysPos.X) && IsFinite(rawPhysPos.Y);
                PointF origPhysPos = rawPhysPos;
                if (heteroUlp > 0 && didMoveStep && posValid)
                {
                    rawPhysPos = new PointF(
                        PerturbFloatUlpDeterministic(rawPhysPos.X, ent.ID, heteroTick, 0x11u, heteroUlp),
                        PerturbFloatUlpDeterministic(rawPhysPos.Y, ent.ID, heteroTick, 0x22u, heteroUlp));
                }
                PointF qPos = rawPhysPos;
                if (posScaleInt > 0 && posValid)
                {
                    float qx = QuantizeScalar(rawPhysPos.X, posScale, invPosScale);
                    float qy = QuantizeScalar(rawPhysPos.Y, posScale, invPosScale);
                    if (nCells > 1)
                    {
                        if (rawPhysPos.X >= 0f && qx < 0f) qx = 0f;
                        else if (rawPhysPos.X < nCells && qx >= nCells) qx = maxCoord;
                        if (rawPhysPos.Y >= 0f && qy < 0f) qy = 0f;
                        else if (rawPhysPos.Y < nCells && qy >= nCells) qy = maxCoord;
                    }
                    qPos = new PointF(qx, qy);
                }

                if (!hasDetVel)
                    rawPhysVel = directPhys ? NativePhysicsDirectAccessor.ReadVel(h) : body.PhysicVelocity;
                bool velValid = IsFinite(rawPhysVel.X) && IsFinite(rawPhysVel.Y);
                PointF origPhysVel = rawPhysVel;
                if (heteroUlp > 0 && didMoveStep && velValid)
                {
                    rawPhysVel = new PointF(
                        PerturbFloatUlpDeterministic(rawPhysVel.X, ent.ID, heteroTick, 0x33u, heteroUlp),
                        PerturbFloatUlpDeterministic(rawPhysVel.Y, ent.ID, heteroTick, 0x44u, heteroUlp));
                }
                PointF qVel = rawPhysVel;
                if (velScaleInt > 0 && velValid)
                {
                    qVel = new PointF(
                        QuantizeScalar(rawPhysVel.X, velScale, invVelScale),
                        QuantizeScalar(rawPhysVel.Y, velScale, invVelScale));
                }
                else if (velValid && !detPhys)
                {
                    qVel = new PointF(
                        MaskVelocityMantissa(rawPhysVel.X),
                        MaskVelocityMantissa(rawPhysVel.Y));
                }

                if (midpointMode != ZombieMidpointCanceller.ModeOff)
                {
                    bool hasArb = directPhys && didMoveStep && NativePhysicsDirectAccessor.HasActiveArbiter(h);
                    ZombieMidpointCanceller.ObserveBody(midpointWorkerIdx, midpointMode, ent, rawPhysPos, rawPhysVel, qPos, hasArb, posValid, velValid, posScale, velScale);
                }

                PointF targetPos = (posScaleInt > 0 && posValid) ? qPos : rawPhysPos;
                PointF targetVel = velValid ? qVel : rawPhysVel;

                if (collectPull)
                {
                    PointF pullVel = (didMoveStep || velValid) ? targetVel : managedVel;
                    if (pullColdScan || pullVel.X * pullVel.X + pullVel.Y * pullVel.Y > 0.04f || (activePullSet != null && activePullSet.Contains(ent)))
                    {
                        if (CSpritePullIsolationPatch.TryPreparePullCandidate(ent, out object cs))
                            pullQ.Add(new PullCandidate { Ent = ent, CSprite = cs });
                    }
                }

                bool writeNativePos = posValid && (targetPos.X != origPhysPos.X || targetPos.Y != origPhysPos.Y);
                bool writeNativeVel = velValid && (targetVel.X != origPhysVel.X || targetVel.Y != origPhysVel.Y);
                bool smallVelMaskOnly = velScaleInt <= 0
                    && Math.Abs(targetVel.X - origPhysVel.X) <= 0.002f
                    && Math.Abs(targetVel.Y - origPhysVel.Y) <= 0.002f;
                bool preserveIdle = (writeNativePos || (writeNativeVel && smallVelMaskOnly))
                    && (velScaleInt <= 0 ? smallVelMaskOnly : !writeNativeVel)
                    && (!velValid || (origPhysVel.X * origPhysVel.X + origPhysVel.Y * origPhysVel.Y < 0.0004f))
                    && (!writeNativePos || (Math.Abs(targetPos.X - origPhysPos.X) <= 0.002f && Math.Abs(targetPos.Y - origPhysPos.Y) <= 0.002f));
                bool anyChanged = writeNativePos || writeNativeVel;

                bool wasStationary;
                PointF newLastComp;
                PointF newEntLastPos;
                bool writePosComp = false;
                bool writeLastComp = false;
                bool writeEntLastPos = false;
                bool writeManagedVel = false;

                if (didMoveStep)
                {
                    wasStationary = posScaleInt > 0 && posValid && oldPosComp == rawPhysPos;
                    newLastComp = wasStationary ? targetPos : oldPosComp;
                    newEntLastPos = wasStationary ? targetPos : entPos;

                    if (posScaleInt > 0 && posValid && (rawPhysPos.X != qPos.X || rawPhysPos.Y != qPos.Y))
                        anyChanged = true;
                    if (posScaleInt > 0 && posValid && (entPos.X != qPos.X || entPos.Y != qPos.Y))
                        anyChanged = true;
                    if (velScaleInt > 0 && velValid && (rawPhysVel.X != qVel.X || rawPhysVel.Y != qVel.Y))
                        anyChanged = true;

                    writeManagedVel = true;
                    writeLastComp = true;
                    writePosComp = true;
                    writeEntLastPos = true;
                }
                else
                {
                    wasStationary = posScaleInt > 0 && posValid && oldLastComp == oldPosComp && oldPosComp == rawPhysPos;
                    newLastComp = qPos;
                    newEntLastPos = qPos;
                    if (posScaleInt > 0 && posValid)
                    {
                        if (oldPosComp.X != qPos.X || oldPosComp.Y != qPos.Y)
                        {
                            writePosComp = true;
                            anyChanged = true;
                        }
                        if (wasStationary && (oldLastComp.X != qPos.X || oldLastComp.Y != qPos.Y))
                            writeLastComp = true;
                        if (entPos.X != qPos.X || entPos.Y != qPos.Y)
                            anyChanged = true;
                        if (wasStationary && (entLastPos.X != qPos.X || entLastPos.Y != qPos.Y))
                            writeEntLastPos = true;
                    }
                    if (velScaleInt > 0 && velValid && (managedVel.X != qVel.X || managedVel.Y != qVel.Y))
                    {
                        writeManagedVel = true;
                        anyChanged = true;
                    }
                }

                // Non-one-cell dynamic entities or any entity crossing a grid cell between entPos -> rawPhysPos / targetPos
                // are deferred to Phase 2 so DXWorldGrid.SetNewCellFor executes strictly in ascending body index order.
                bool touchesGrid = targetPos != entPos || (didMoveStep && rawPhysPos != entPos);
                if (touchesGrid)
                {
                    bool deferToCrossed = !ent.IsOneCellSize;
                    if (!deferToCrossed)
                    {
                        Point curCell = getCell(ent);
                        deferToCrossed = (int)targetPos.X != curCell.X || (int)targetPos.Y != curCell.Y
                            || (didMoveStep && ((int)rawPhysPos.X != curCell.X || (int)rawPhysPos.Y != curCell.Y));
                    }
                    if (deferToCrossed)
                    {
                        crossedQ.Add(new CrossedBodyWrite
                        {
                            Body = body,
                            Ent = ent,
                            HighBitVfx = false,
                            DidMoveStep = didMoveStep,
                            WriteNativePos = writeNativePos,
                            WriteNativeVel = writeNativeVel,
                            PreserveIdleTime = preserveIdle,
                            WritePosComp = writePosComp,
                            WriteLastComp = writeLastComp,
                            WriteEntLastPos = writeEntLastPos,
                            WriteManagedVel = writeManagedVel,
                            TargetPos = targetPos,
                            TargetVel = targetVel,
                            EntPos = entPos,
                            NewLastComp = newLastComp,
                            NewEntLastPos = newEntLastPos,
                            AnyChanged = anyChanged
                        });
                        continue;
                    }
                }

                if (writeManagedVel) body.Velocity = targetVel;
                if (writeLastComp) body.LastPositionComputed = newLastComp;
                if (writePosComp) body.PositionComputed = targetPos;
                if (writeEntLastPos) setLastPos(ent, newEntLastPos);
                if (targetPos.X != entPos.X || targetPos.Y != entPos.Y)
                    setPos(ent, targetPos);

                if (writeNativePos || writeNativeVel)
                {
                    bool usedArbWalk = false;
                    if (!directPhys || !didMoveStep
                        || !NativePhysicsDirectAccessor.TryDirectWritePhase1LockFree(h, writeNativePos, qPos, writeNativeVel, qVel, preserveIdle, allowAwakeArb, out usedArbWalk))
                    {
                        nativeQ.Add(new NativePhysWrite
                        {
                            Body = body,
                            WritePos = writeNativePos,
                            Pos = qPos,
                            WriteVel = writeNativeVel,
                            Vel = qVel,
                            PreserveIdleTime = preserveIdle
                        });
                    }
                    else if (usedArbWalk)
                    {
                        arbDirectCount++;
                    }
                }
                if (anyChanged) modCount++;
            }

            if (samplePerf && arbDirectCount > 0)
                Interlocked.Add(ref SwarmAlgorithmicOptManager.DiagPhys2ArbDirect, arbDirectCount);
            _physModCounts[chunkIdx] = modCount;
            _physDynCounts[chunkIdx] = dynCount;
        }

        internal static bool TryConsumeMergedPullCandidates(out List<PullCandidate>[] queues, out int workerCount)
        {
            workerCount = _physPullWorkerCount;
            _physPullWorkerCount = 0;
            if (workerCount > 0 && object.ReferenceEquals(_physPullLevel, DXLevel.Current) && _physPullCandidateQueues != null)
            {
                _physPullLevel = null;
                queues = _physPullCandidateQueues;
                return true;
            }
            _physPullLevel = null;
            queues = null;
            workerCount = 0;
            return false;
        }

        internal static bool TryRunMergedPhysicsReadbackAndQuantize(int start, int end)
        {
            if (DXProject.IsInDesigner) return false;
            var bodies = DXPhysicWorld.Bodies;
            if (bodies == null || start < 0 || end < start || end > bodies.Count)
                return false;
            if (!EnsureMergedPhysicsAccessors())
                return false;

            _physPullWorkerCount = 0;
            _physPullLevel = null;

            int total = end - start;
            if (total == 0)
            {
                LockstepClock.SyncedDynamicBodyCount = 0;
                LockstepClock.SyncedModifiedBodyCount = 0;
                MergedPhysicsReadbackHandled = true;
                return true;
            }

            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive;
            int posScaleInt = EffectivePhysicsPosQuantScale;
            int velScaleInt = EffectivePhysicsVelQuantScale;
            double posScale = posScaleInt > 0 ? posScaleInt : 0.0;
            double invPosScale = posScaleInt > 0 ? (1.0 / posScale) : 0.0;
            double velScale = velScaleInt > 0 ? velScaleInt : 0.0;
            double invVelScale = velScaleInt > 0 ? (1.0 / velScale) : 0.0;
            int nCells = DXWorldGrid.NCells;
            float maxCoord = (nCells > 1 && posScaleInt > 0) ? nCells - (float)invPosScale : float.MaxValue;

            bool collectPull = CSpritePullIsolationPatch.TryBeginMergedPullCollection(out bool pullColdScan, out HashSet<DXEntity> activePullSet);

            int workerCount = total >= 512 ? Testing.TestHarnessConfig.ParallelWorkers : 1;
            if (workerCount > MaxPhysicsWorkers) workerCount = MaxPhysicsWorkers;
            if (workerCount < 1) workerCount = 1;

            bool detPhysActive = DeterministicPhysics.DeterministicPhysicsWorld.IsActive;
            int heteroUlp = detPhysActive ? 0 : Testing.TestHarnessConfig.HeteroPhysUlp;
            int heteroTick = DXGame.Current?.IAIterationInt ?? 0;
            int midpointMode = detPhysActive ? ZombieMidpointCanceller.ModeOff : ZombieMidpointCanceller.BeginPhysicsStep(posScaleInt, velScaleInt, workerCount);

            long tPhys1Start = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            int chunkCount;
            if (workerCount == 1)
            {
                chunkCount = 1;
                ProcessPhysicsReadbackWorker(0, 0, bodies, start, end, posScaleInt, posScale, invPosScale, velScaleInt, velScale, invVelScale, nCells, maxCoord, collectPull, pullColdScan, activePullSet, midpointMode, heteroUlp, heteroTick);
            }
            else
            {
                chunkCount = Math.Min(MaxPhysicsChunks, Math.Max(workerCount * 4, total / 512));
                if (chunkCount > total) chunkCount = total;
                SimWorkerPool.Shared.RunChunksWithWorker(chunkCount, workerCount, (c, wid) =>
                {
                    int cStart = start + (int)(((long)total * c) / chunkCount);
                    int cEnd = start + (int)(((long)total * (c + 1)) / chunkCount);
                    ProcessPhysicsReadbackWorker(c, wid, bodies, cStart, cEnd, posScaleInt, posScale, invPosScale, velScaleInt, velScale, invVelScale, nCells, maxCoord, collectPull, pullColdScan, activePullSet, midpointMode, heteroUlp, heteroTick);
                });
            }
            long tPhys2AStart = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;

            if (collectPull)
            {
                _physPullWorkerCount = chunkCount;
                _physPullLevel = DXLevel.Current;
            }

            int totalModified = 0;
            int totalDyn = 0;
            var setLastPos = _physSetRawLastPos;

            // Phase 2A: Drain ALL remaining native non-crossed Chipmunk writes in ascending chunk & body index order first,
            // matching workerCount==1 ordering before any CrossedBodyWrite (which invokes ent.Position / grid updates).
            bool directPhysSeq = NativePhysicsDirectAccessor.IsEnabled;
            for (int c = 0; c < chunkCount; c++)
            {
                totalModified += _physModCounts[c];
                totalDyn += _physDynCounts[c];

                var nq = _physNativeQueues[c];
                for (int i = 0; i < nq.Count; i++)
                {
                    var item = nq[i];
                    IntPtr h = item.Body.Handle;
                    if (h == IntPtr.Zero) continue;
                    if (directPhysSeq && NativePhysicsDirectAccessor.TryDirectWriteSequential(h, item.WritePos, item.Pos, item.WriteVel, item.Vel, item.PreserveIdleTime))
                        continue;
                    if (item.WritePos) item.Body.PhysicPosition = item.Pos;
                    if (item.WriteVel) item.Body.PhysicVelocity = item.Vel;
                }
                nq.Clear();
            }

            // Phase 2B: Drain ALL crossed writes (Chipmunk + managed ent.Position / DXWorldGrid.SetNewCellFor)
            // sequentially in ascending chunk + body index order.
            long tPhys2BStart = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            int crossedTotal = 0;
            for (int ch = 0; ch < chunkCount; ch++)
            {
                var cq = _physCrossedQueues[ch];
                crossedTotal += cq.Count;
                for (int i = 0; i < cq.Count; i++)
                {
                    var c = cq[i];
                    var b = c.Body;
                    if (b == null || b.Handle == IntPtr.Zero || c.Ent == null || c.Ent.Disposed) continue;
                    if (c.HighBitVfx || (!detPhysActive && posScaleInt <= 0 && velScaleInt <= 0))
                    {
                        b.OnNewPositionComputed();
                        continue;
                    }
                    if ((c.WriteNativePos || c.WriteNativeVel)
                        && (!directPhysSeq || !NativePhysicsDirectAccessor.TryDirectWriteSequential(b.Handle, c.WriteNativePos, c.TargetPos, c.WriteNativeVel, c.TargetVel, c.PreserveIdleTime)))
                    {
                        if (c.WriteNativePos) b.PhysicPosition = c.TargetPos;
                        if (c.WriteNativeVel) b.PhysicVelocity = c.TargetVel;
                    }
                    if (c.WriteManagedVel) b.Velocity = c.TargetVel;
                    if (c.WriteLastComp) b.LastPositionComputed = c.NewLastComp;
                    if (c.WritePosComp) b.PositionComputed = c.TargetPos;
                    if (c.WriteEntLastPos) setLastPos(c.Ent, c.NewEntLastPos);
                    if (c.TargetPos.X != c.EntPos.X || c.TargetPos.Y != c.EntPos.Y)
                        c.Ent.Position = c.TargetPos;
                    if (c.AnyChanged) totalModified++;
                }
                cq.Clear();
            }

            long tM6AdvStart = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            SwarmAlgorithmicOptManager.AdvanceKinematicCrowdPostPhysicsStep();
            if (samplePerf)
            {
                long tM6AdvEnd = System.Diagnostics.Stopwatch.GetTimestamp();
                double toMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                double p1 = (tPhys2AStart - tPhys1Start) * toMs;
                double p2a = (tPhys2BStart - tPhys2AStart) * toMs;
                double p2b = (tM6AdvStart - tPhys2BStart) * toMs;
                double m6 = (tM6AdvEnd - tM6AdvStart) * toMs;
                DiagPhys2Phase1Ms = DiagPhys2Phase1Ms <= 0.0 ? p1 : DiagPhys2Phase1Ms * 0.85 + p1 * 0.15;
                DiagPhys2Phase2AMs = DiagPhys2Phase2AMs <= 0.0 ? p2a : DiagPhys2Phase2AMs * 0.85 + p2a * 0.15;
                DiagPhys2Phase2BMs = DiagPhys2Phase2BMs <= 0.0 ? p2b : DiagPhys2Phase2BMs * 0.85 + p2b * 0.15;
                DiagPhys2M6AdvMs = DiagPhys2M6AdvMs <= 0.0 ? m6 : DiagPhys2M6AdvMs * 0.85 + m6 * 0.15;
                DiagPhys2CrossedAvg = DiagPhys2CrossedAvg <= 0.0 ? crossedTotal : DiagPhys2CrossedAvg * 0.85 + crossedTotal * 0.15;
            }

            if (midpointMode != ZombieMidpointCanceller.ModeOff)
            {
                int simTick = DXGame.Current?.IAIterationInt ?? 0;
                if (midpointMode == ZombieMidpointCanceller.ModeHostCollect)
                    ZombieMidpointCanceller.FinishHostPhysicsStep(simTick, posScaleInt, workerCount);
                else if (midpointMode == ZombieMidpointCanceller.ModeClientCapture)
                    ZombieMidpointCanceller.FinishClientPhysicsStepAndApply(simTick, posScaleInt, workerCount, nCells);
            }

            MergedPhysicsReadbackHandled = true;
            LockstepClock.SyncedDynamicBodyCount = totalDyn;
            LockstepClock.SyncedModifiedBodyCount = totalModified;
            if (samplePerf)
            {
                DeterministicSandboxPatches.DiagPhysQuantModified += totalModified;
                DeterministicSandboxPatches.DiagPhysQuantDynTotal += totalDyn;
            }
            return true;
        }
    }

    /// <summary>
    /// Stage C (#64, #66, #70): Versioned lossless persistence payload for deterministic simulation
    /// ticks, physics counters, logic time origin, and full MT19937 RNG states saved inside
    /// ZXLevelState.ScriptVariables["TABCoop_DetState"].
    /// </summary>
    public sealed class DeterministicSavePayload
    {
        public const int Magic = 0x54444554; // "TDET"
        public const int CurrentVersion = 9;
        public const string ScriptVarKey = "TABCoop_DetState";

        public sealed class FireFadeStateEntry
        {
            public ulong EntityId;
            public int RemainingTicks;
        }

        public sealed class DeferredRoamerState
        {
            public int DueTick;
            public int HardDeadlineTick;
            public ulong EntityId;
        }

        public sealed class FlowCacheSeedState
        {
            public int CellSize;
            public int TargetX;
            public int TargetY;
            public uint Mask;
            public bool NearPath;
            public int QueryCount;
            public bool HasFlow;
        }

        public sealed class PendingFlowQueryKey
        {
            public int CellSize;
            public int X1;
            public int Y1;
            public int X2;
            public int Y2;
            public uint Mask;
            public bool NearPath;
        }

        public sealed class DynamicPhysicsEntityState
        {
            public ulong EntityId;
            public float EntityAngle;
            public bool HasPhysAngle;
            public float PhysAngle;
            public float PosX;
            public float PosY;
            public float PhysPosX;
            public float PhysPosY;
            public float LastPosX;
            public float LastPosY;
            public float PosCompX;
            public float PosCompY;
            public float LastPosCompX;
            public float LastPosCompY;
            public float PhysVelX;
            public float PhysVelY;
            public float VelX;
            public float VelY;
            public float PhysForceX;
            public float PhysForceY;
            public float PhysMass;
            public float IdleTime;
            public uint CollisionMask;
            public bool HasMovable;
            public float MovCurrentSpeed;
            public float MovAppliedMass;
            public float MovBellFactor;
            public bool MovPopNext;
            public int MovTimeTargetChanged;
            public float MovTargetAngle;
            public byte MovMode;
            public bool MovDirectPathFlag;
            public bool MovWasInPathMode;
            public bool HasMovStuck;
            public int MovStuckT5;
            public int MovStuckT2;
            public int MovStuckT1;
            public float MovStuckP5X;
            public float MovStuckP5Y;
            public float MovStuckP2X;
            public float MovStuckP2Y;
            public float MovStuckP1X;
            public float MovStuckP1Y;
            public bool HasMovTargetPos;
            public float MovTargetPosX;
            public float MovTargetPosY;
            public float MovLastDestX;
            public float MovLastDestY;
            public float MovMinDist;
            public int MovNTries;
            public List<Point> MovPath;
            public List<Point> MovPendingPath;
            public bool HasSprite;
            public byte SprAction;
            public byte SprSpriteAction;
            public int SprDuration;
            public byte SprFlags;
            public int SprTimeAnimStart;
            public float SprAnimProgress;
            public bool HasFastBehaviour;
            public double? BehWaitStart;
            public int BehWaitDuration;
            public PointF? BehTargetPos;
            public PointF? BehStandPos;
            public PointF? BehLastEnemyPos;
            public Point? BehCellActivity;
            public int? BehNPathPoint;
            public float? BehTargetAngle;
            public int BehLastSpecAnimTime;
            public int BehIdAction;
            public bool BehActionPrepared;
            public bool BehHasActionTarget;
            public PointF BehActionTargetPos;
            public PointF BehActionTargetOrigin;
            public SizeF BehActionTargetSize;
            public DXBehaviourData.SerializableData BehInternal;
            public bool HasCmdTarget;
            public PointF CmdTargetPos;
            public PointF CmdTargetOrigin;
            public SizeF CmdTargetSize;
            public bool HasProjectile;
            public PointF ProjOrigin;
            public PointF ProjDestiny;
            public PointF ProjLastAngled;
            public float ProjDX;
            public float ProjDY;
            public float ProjDH;
            public float ProjDTime;
            public float ProjFactorTime;
            public float ProjHDestiny;
            public float ProjHFactor;
            public float ProjFactorBurn;
            public float ProjH;
            public float ProjLastH;
            public float ProjOriginH;
            public float ProjDistanceH;
            public List<PointF> RallyPath;
        }

        public sealed class RandomStateBlob
        {
            public uint[] Mt;
            public int Mti;

            public static bool TryCapture(DXRandom rng, out RandomStateBlob blob)
            {
                if (DXRandomCtorPatch.CaptureState(rng, out uint[] mt, out int mti))
                {
                    blob = new RandomStateBlob { Mt = mt, Mti = mti };
                    return true;
                }
                blob = null;
                return false;
            }

            public void Write(BinaryWriter w)
            {
                w.Write(Mti);
                for (int i = 0; i < 624; i++)
                    w.Write(Mt != null && i < Mt.Length ? Mt[i] : 0u);
            }

            public static RandomStateBlob Read(BinaryReader r)
            {
                int mti = r.ReadInt32();
                var mt = new uint[624];
                for (int i = 0; i < 624; i++)
                    mt[i] = r.ReadUInt32();
                return new RandomStateBlob { Mti = mti, Mt = mt };
            }
        }

        public sealed class NamedRandomState
        {
            public string TypeFullName;
            public RandomStateBlob State;
        }

        public sealed class EventRandomState
        {
            public int Index;
            public int EventId;
            public RandomStateBlob State;
        }

        public long IAIteration;
        public int IAIterationInt;
        public long GameTimeBits;
        public long LastGameTimeIAUpdateBits;
        public uint PhysicsIteration;
        public uint PhysicsNUpdates;
        public long PhysicsLastGameTimeUpdateBits;
        public long PhysicsTimeBodyPositionBits;
        public long PhysicsTimeLastBodyPositionBits;
        public long PhysicsFactorInterpolationBits;
        public bool HasLogicOrigin;
        public long LogicOriginIteration;
        public long LogicOriginTimeMsBits;

        public int SyncedRandomSeed;
        public long SyncedEntityIdCounter;
        public long SyncedProjectileIdCounter;
        public int LastReanchoredSimTick;
        public long SeedCounter;
        public long NonSimSeedCounter;

        public RandomStateBlob SyncedGlobal;
        public RandomStateBlob AuxGlobal;
        public RandomStateBlob SyncedScene;
        public RandomStateBlob LevelRandom;
        public RandomStateBlob GameStateRandom;
        public List<NamedRandomState> BehaviourRandoms = new List<NamedRandomState>();
        public List<EventRandomState> LevelEventRandoms = new List<EventRandomState>();
        public List<DynamicPhysicsEntityState> DynamicPhysicsEntities = new List<DynamicPhysicsEntityState>();
        public List<FlowCacheSeedState> FlowCacheSeeds = new List<FlowCacheSeedState>();
        public List<PendingFlowQueryKey> PendingFlowQueryKeys = new List<PendingFlowQueryKey>();
        public List<DeferredRoamerState> DeferredRoamerMobilizations = new List<DeferredRoamerState>();
        public bool HasChaseGrid;
        public int ChaseGridDim;
        public int ChaseGridCol;
        public uint[] ChaseGridMasks;
        public List<FireFadeStateEntry> FireFadeStates = new List<FireFadeStateEntry>();

        public byte[] SerializeToBytes()
        {
            using (var ms = new MemoryStream(32768))
            using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8))
            {
                w.Write(Magic);
                w.Write(CurrentVersion);

                using (var bodyMs = new MemoryStream(32768))
                {
                    using (var df = new DeflateStream(bodyMs, CompressionLevel.Fastest, leaveOpen: true))
                    using (var bw = new BinaryWriter(df, System.Text.Encoding.UTF8))
                    {
                        WritePayloadBody(bw);
                        bw.Flush();
                    }
                    byte[] compressed = bodyMs.ToArray();
                    w.Write(compressed.Length);
                    w.Write(compressed);
                }

                w.Flush();
                return ms.ToArray();
            }
        }

        private void WritePayloadBody(BinaryWriter w)
        {
            w.Write(IAIteration);
            w.Write(IAIterationInt);
            w.Write(GameTimeBits);
            w.Write(LastGameTimeIAUpdateBits);
            w.Write(PhysicsIteration);
            w.Write(PhysicsNUpdates);
            w.Write(PhysicsLastGameTimeUpdateBits);
            w.Write(PhysicsTimeBodyPositionBits);
            w.Write(PhysicsTimeLastBodyPositionBits);
            w.Write(PhysicsFactorInterpolationBits);
            w.Write(HasLogicOrigin);
            w.Write(LogicOriginIteration);
            w.Write(LogicOriginTimeMsBits);

            w.Write(SyncedRandomSeed);
            w.Write(SyncedEntityIdCounter);
            w.Write(SyncedProjectileIdCounter);
            w.Write(LastReanchoredSimTick);
            w.Write(SeedCounter);
            w.Write(NonSimSeedCounter);

            byte mask = (byte)(
                (SyncedGlobal != null ? 1 : 0)
                | (AuxGlobal != null ? 2 : 0)
                | (SyncedScene != null ? 4 : 0)
                | (LevelRandom != null ? 8 : 0)
                | (GameStateRandom != null ? 16 : 0));
            w.Write(mask);
            SyncedGlobal?.Write(w);
            AuxGlobal?.Write(w);
            SyncedScene?.Write(w);
            LevelRandom?.Write(w);
            GameStateRandom?.Write(w);

            int behCount = BehaviourRandoms?.Count ?? 0;
            w.Write(behCount);
            for (int i = 0; i < behCount; i++)
            {
                var item = BehaviourRandoms[i];
                w.Write(item.TypeFullName ?? string.Empty);
                item.State.Write(w);
            }

            int evCount = LevelEventRandoms?.Count ?? 0;
            w.Write(evCount);
            for (int i = 0; i < evCount; i++)
            {
                var item = LevelEventRandoms[i];
                w.Write(item.Index);
                w.Write(item.EventId);
                item.State.Write(w);
            }

            int dynCount = DynamicPhysicsEntities?.Count ?? 0;
            w.Write(dynCount);
            for (int i = 0; i < dynCount; i++)
            {
                var d = DynamicPhysicsEntities[i];
                w.Write(d.EntityId);
                uint flags = 0u;
                if (d.PhysPosX != d.PosX || d.PhysPosY != d.PosY) flags |= 1u;
                if (d.LastPosX != d.PosX || d.LastPosY != d.PosY) flags |= 2u;
                if (d.PosCompX != d.PosX || d.PosCompY != d.PosY || d.LastPosCompX != d.PosX || d.LastPosCompY != d.PosY) flags |= 4u;
                if (d.PhysVelX != 0f || d.PhysVelY != 0f || d.VelX != 0f || d.VelY != 0f) flags |= 8u;
                if (d.PhysForceX != 0f || d.PhysForceY != 0f) flags |= 16u;
                if (d.IdleTime > 0f) flags |= 32u;
                if (d.HasMovable) flags |= 64u;
                if (d.MovPopNext) flags |= 128u;
                if (d.HasSprite) flags |= 256u;
                if (d.MovStuckT5 != 0 || d.MovStuckT2 != 0 || d.MovStuckT1 != 0) flags |= 512u;
                if (d.HasMovTargetPos) flags |= 1024u;
                if (d.MovPath != null && d.MovPath.Count > 0) flags |= 2048u;
                if (d.HasFastBehaviour) flags |= 4096u;
                if (d.HasCmdTarget) flags |= 8192u;
                if (d.HasProjectile) flags |= 16384u;
                if (d.MovPendingPath != null && d.MovPendingPath.Count > 0) flags |= 32768u;
                if (d.RallyPath != null && d.RallyPath.Count > 0) flags |= 65536u;
                if (d.PhysAngle != 0f) flags |= 131072u;
                w.Write(flags);
                w.Write(d.EntityAngle);
                w.Write(d.PosX);
                w.Write(d.PosY);
                w.Write(d.PhysMass);
                w.Write(d.CollisionMask);
                if ((flags & 1) != 0) { w.Write(d.PhysPosX); w.Write(d.PhysPosY); }
                if ((flags & 2) != 0) { w.Write(d.LastPosX); w.Write(d.LastPosY); }
                if ((flags & 4) != 0) { w.Write(d.PosCompX); w.Write(d.PosCompY); w.Write(d.LastPosCompX); w.Write(d.LastPosCompY); }
                if ((flags & 8) != 0) { w.Write(d.PhysVelX); w.Write(d.PhysVelY); w.Write(d.VelX); w.Write(d.VelY); }
                if ((flags & 16) != 0) { w.Write(d.PhysForceX); w.Write(d.PhysForceY); }
                if ((flags & 32) != 0) { w.Write(d.IdleTime); }
                if ((flags & 64) != 0)
                {
                    w.Write(d.MovCurrentSpeed);
                    w.Write(d.MovAppliedMass);
                    w.Write(d.MovBellFactor);
                    w.Write(d.MovTimeTargetChanged);
                    w.Write(d.MovTargetAngle);
                    w.Write(d.MovMode);
                    byte movBoolFlags = (byte)((d.MovDirectPathFlag ? 1 : 0) | (d.MovWasInPathMode ? 2 : 0));
                    w.Write(movBoolFlags);
                    w.Write(d.MovLastDestX);
                    w.Write(d.MovLastDestY);
                    w.Write(d.MovMinDist);
                    w.Write(d.MovNTries);
                    if ((flags & 1024) != 0) { w.Write(d.MovTargetPosX); w.Write(d.MovTargetPosY); }
                    if ((flags & 2048) != 0)
                    {
                        w.Write(d.MovPath.Count);
                        for (int k = 0; k < d.MovPath.Count; k++)
                        {
                            w.Write(d.MovPath[k].X);
                            w.Write(d.MovPath[k].Y);
                        }
                    }
                    if ((flags & 512) != 0)
                    {
                        w.Write(d.MovStuckT5); w.Write(d.MovStuckT2); w.Write(d.MovStuckT1);
                        w.Write(d.MovStuckP5X); w.Write(d.MovStuckP5Y);
                        w.Write(d.MovStuckP2X); w.Write(d.MovStuckP2Y);
                        w.Write(d.MovStuckP1X); w.Write(d.MovStuckP1Y);
                    }
                }
                if ((flags & 256) != 0)
                {
                    w.Write(d.SprAction);
                    w.Write(d.SprSpriteAction);
                    w.Write(d.SprDuration);
                    w.Write(d.SprFlags);
                    w.Write(d.SprTimeAnimStart);
                    w.Write(d.SprAnimProgress);
                }
                if ((flags & 4096) != 0)
                {
                    WriteFastBehaviourData(w, d);
                }
                if ((flags & 8192) != 0)
                {
                    w.Write(d.CmdTargetPos.X); w.Write(d.CmdTargetPos.Y);
                    w.Write(d.CmdTargetOrigin.X); w.Write(d.CmdTargetOrigin.Y);
                    w.Write(d.CmdTargetSize.Width); w.Write(d.CmdTargetSize.Height);
                }
                if ((flags & 16384) != 0)
                {
                    w.Write(d.ProjOrigin.X); w.Write(d.ProjOrigin.Y);
                    w.Write(d.ProjDestiny.X); w.Write(d.ProjDestiny.Y);
                    w.Write(d.ProjLastAngled.X); w.Write(d.ProjLastAngled.Y);
                    w.Write(d.ProjDX); w.Write(d.ProjDY); w.Write(d.ProjDH);
                    w.Write(d.ProjDTime); w.Write(d.ProjFactorTime);
                    w.Write(d.ProjHDestiny); w.Write(d.ProjHFactor); w.Write(d.ProjFactorBurn);
                    w.Write(d.ProjH); w.Write(d.ProjLastH); w.Write(d.ProjOriginH); w.Write(d.ProjDistanceH);
                }
                if ((flags & 32768) != 0)
                {
                    w.Write(d.MovPendingPath.Count);
                    for (int k = 0; k < d.MovPendingPath.Count; k++)
                    {
                        w.Write(d.MovPendingPath[k].X);
                        w.Write(d.MovPendingPath[k].Y);
                    }
                }
                if ((flags & 65536) != 0)
                {
                    w.Write(d.RallyPath.Count);
                    for (int k = 0; k < d.RallyPath.Count; k++)
                    {
                        w.Write(d.RallyPath[k].X);
                        w.Write(d.RallyPath[k].Y);
                    }
                }
                if ((flags & 131072) != 0)
                {
                    w.Write(d.PhysAngle);
                }
            }

            int fsCnt = FlowCacheSeeds?.Count ?? 0;
            w.Write(fsCnt);
            for (int i = 0; i < fsCnt; i++)
            {
                var fs = FlowCacheSeeds[i];
                w.Write(fs.CellSize);
                w.Write(fs.TargetX);
                w.Write(fs.TargetY);
                w.Write(fs.Mask);
                w.Write(fs.NearPath);
                w.Write(fs.QueryCount);
                w.Write(fs.HasFlow);
            }
            int pkCnt = PendingFlowQueryKeys?.Count ?? 0;
            w.Write(pkCnt);
            for (int i = 0; i < pkCnt; i++)
            {
                var pk = PendingFlowQueryKeys[i];
                w.Write(pk.CellSize);
                w.Write(pk.X1);
                w.Write(pk.Y1);
                w.Write(pk.X2);
                w.Write(pk.Y2);
                w.Write(pk.Mask);
                w.Write(pk.NearPath);
            }

            int dmCnt = DeferredRoamerMobilizations?.Count ?? 0;
            w.Write(dmCnt);
            for (int i = 0; i < dmCnt; i++)
            {
                var dm = DeferredRoamerMobilizations[i];
                w.Write(dm.DueTick);
                w.Write(dm.HardDeadlineTick);
                w.Write(dm.EntityId);
            }

            w.Write(HasChaseGrid && ChaseGridMasks != null && ChaseGridDim > 0 && ChaseGridMasks.Length == ChaseGridDim * ChaseGridDim);
            if (HasChaseGrid && ChaseGridMasks != null && ChaseGridDim > 0 && ChaseGridMasks.Length == ChaseGridDim * ChaseGridDim)
            {
                w.Write(ChaseGridDim);
                w.Write(ChaseGridCol);
                for (int i = 0; i < ChaseGridMasks.Length; i++)
                    w.Write(ChaseGridMasks[i]);
            }

            int ffCnt = FireFadeStates?.Count ?? 0;
            w.Write(ffCnt);
            for (int i = 0; i < ffCnt; i++)
            {
                var ff = FireFadeStates[i];
                w.Write(ff.EntityId);
                w.Write(ff.RemainingTicks);
            }
        }

        private static void WriteFastBehaviourData(BinaryWriter w, DynamicPhysicsEntityState d)
        {
            byte bmask = (byte)(
                (d.BehWaitStart.HasValue ? 1 : 0)
                | (d.BehTargetPos.HasValue ? 2 : 0)
                | (d.BehStandPos.HasValue ? 4 : 0)
                | (d.BehLastEnemyPos.HasValue ? 8 : 0)
                | (d.BehCellActivity.HasValue ? 16 : 0)
                | (d.BehNPathPoint.HasValue ? 32 : 0)
                | (d.BehTargetAngle.HasValue ? 64 : 0)
                | (d.BehInternal != null ? 128 : 0));
            w.Write(bmask);
            w.Write(d.BehWaitDuration);
            w.Write(d.BehLastSpecAnimTime);
            w.Write(d.BehIdAction);
            byte bx = (byte)((d.BehActionPrepared ? 1 : 0) | (d.BehHasActionTarget ? 2 : 0));
            w.Write(bx);
            if (d.BehHasActionTarget)
            {
                w.Write(d.BehActionTargetPos.X); w.Write(d.BehActionTargetPos.Y);
                w.Write(d.BehActionTargetOrigin.X); w.Write(d.BehActionTargetOrigin.Y);
                w.Write(d.BehActionTargetSize.Width); w.Write(d.BehActionTargetSize.Height);
            }
            if ((bmask & 1) != 0) w.Write(d.BehWaitStart.Value);
            if ((bmask & 2) != 0) { w.Write(d.BehTargetPos.Value.X); w.Write(d.BehTargetPos.Value.Y); }
            if ((bmask & 4) != 0) { w.Write(d.BehStandPos.Value.X); w.Write(d.BehStandPos.Value.Y); }
            if ((bmask & 8) != 0) { w.Write(d.BehLastEnemyPos.Value.X); w.Write(d.BehLastEnemyPos.Value.Y); }
            if ((bmask & 16) != 0) { w.Write(d.BehCellActivity.Value.X); w.Write(d.BehCellActivity.Value.Y); }
            if ((bmask & 32) != 0) w.Write(d.BehNPathPoint.Value);
            if ((bmask & 64) != 0) w.Write(d.BehTargetAngle.Value);
            if ((bmask & 128) != 0)
            {
                var s = d.BehInternal;
                w.Write(s.BehaviourModelCheckSum);
                w.Write(s.CurrentFixedNode);
                w.Write(s.CurrentNode);
                WriteUIntList(w, s.OpenNodes);
                WriteUIntList(w, s.RunningNodes);
                WriteUIntList(w, s.FixedNodes);
                WriteUIntIntDict(w, s.MemCompositorCurrentChild);
                WriteUIntIntDict(w, s.StartingTimeNodes);
                int nsCount = s.NodeStates != null ? s.NodeStates.Count : 0;
                w.Write(nsCount);
                if (nsCount > 0)
                {
                    foreach (var kv in s.NodeStates)
                    {
                        w.Write(kv.Key);
                        WriteNodeStateObj(w, kv.Value);
                    }
                }
            }
        }

        private static void WriteUIntList(BinaryWriter w, List<uint> list)
        {
            int c = list != null ? list.Count : 0;
            w.Write(c);
            for (int i = 0; i < c; i++) w.Write(list[i]);
        }

        private static void WriteUIntIntDict(BinaryWriter w, Dictionary<uint, int> dict)
        {
            int c = dict != null ? dict.Count : 0;
            w.Write(c);
            if (c > 0)
            {
                foreach (var kv in dict)
                {
                    w.Write(kv.Key);
                    w.Write(kv.Value);
                }
            }
        }

        private static void WriteNodeStateObj(BinaryWriter w, object val)
        {
            if (val == null) { w.Write((byte)0); return; }
            if (val is bool b) { w.Write((byte)1); w.Write(b); return; }
            if (val is int iv) { w.Write((byte)2); w.Write(iv); return; }
            if (val is uint uv) { w.Write((byte)3); w.Write(uv); return; }
            if (val is float fv) { w.Write((byte)4); w.Write(fv); return; }
            if (val is double dv) { w.Write((byte)5); w.Write(dv); return; }
            if (val is string sv) { w.Write((byte)6); w.Write(sv); return; }
            if (val is Point pt) { w.Write((byte)7); w.Write(pt.X); w.Write(pt.Y); return; }
            if (val is PointF pf) { w.Write((byte)8); w.Write(pf.X); w.Write(pf.Y); return; }
            w.Write((byte)0);
        }

        private static List<uint> ReadUIntList(BinaryReader r)
        {
            int c = r.ReadInt32();
            if (c < 0 || c > 65536) return new List<uint>();
            var list = new List<uint>(c);
            for (int i = 0; i < c; i++) list.Add(r.ReadUInt32());
            return list;
        }

        private static Dictionary<uint, int> ReadUIntIntDict(BinaryReader r)
        {
            int c = r.ReadInt32();
            if (c < 0 || c > 65536) return new Dictionary<uint, int>();
            var d = new Dictionary<uint, int>(c);
            for (int i = 0; i < c; i++)
            {
                uint k = r.ReadUInt32();
                int v = r.ReadInt32();
                d[k] = v;
            }
            return d;
        }

        private static object ReadNodeStateObj(BinaryReader r)
        {
            byte kind = r.ReadByte();
            switch (kind)
            {
                case 1: return r.ReadBoolean();
                case 2: return r.ReadInt32();
                case 3: return r.ReadUInt32();
                case 4: return r.ReadSingle();
                case 5: return r.ReadDouble();
                case 6: return r.ReadString();
                case 7: return new Point(r.ReadInt32(), r.ReadInt32());
                case 8: return new PointF(r.ReadSingle(), r.ReadSingle());
                default: return null;
            }
        }

        private static void ReadFastBehaviourData(BinaryReader r, DynamicPhysicsEntityState d, int ver)
        {
            byte bmask = r.ReadByte();
            d.BehWaitDuration = r.ReadInt32();
            d.BehLastSpecAnimTime = r.ReadInt32();
            d.BehIdAction = r.ReadInt32();
            if (ver >= 5)
            {
                byte bx = r.ReadByte();
                d.BehActionPrepared = (bx & 1) != 0;
                d.BehHasActionTarget = (bx & 2) != 0;
                if (d.BehHasActionTarget)
                {
                    d.BehActionTargetPos = new PointF(r.ReadSingle(), r.ReadSingle());
                    d.BehActionTargetOrigin = new PointF(r.ReadSingle(), r.ReadSingle());
                    d.BehActionTargetSize = new SizeF(r.ReadSingle(), r.ReadSingle());
                }
            }
            if ((bmask & 1) != 0) d.BehWaitStart = r.ReadDouble();
            if ((bmask & 2) != 0) d.BehTargetPos = new PointF(r.ReadSingle(), r.ReadSingle());
            if ((bmask & 4) != 0) d.BehStandPos = new PointF(r.ReadSingle(), r.ReadSingle());
            if ((bmask & 8) != 0) d.BehLastEnemyPos = new PointF(r.ReadSingle(), r.ReadSingle());
            if ((bmask & 16) != 0) d.BehCellActivity = new Point(r.ReadInt32(), r.ReadInt32());
            if ((bmask & 32) != 0) d.BehNPathPoint = r.ReadInt32();
            if ((bmask & 64) != 0) d.BehTargetAngle = r.ReadSingle();
            if ((bmask & 128) != 0)
            {
                var s = new DXBehaviourData.SerializableData
                {
                    BehaviourModelCheckSum = r.ReadUInt32(),
                    CurrentFixedNode = r.ReadUInt32(),
                    CurrentNode = r.ReadUInt32(),
                    OpenNodes = ReadUIntList(r),
                    RunningNodes = ReadUIntList(r),
                    FixedNodes = ReadUIntList(r),
                    MemCompositorCurrentChild = ReadUIntIntDict(r),
                    StartingTimeNodes = ReadUIntIntDict(r)
                };
                int nsCount = r.ReadInt32();
                s.NodeStates = new Dictionary<uint, object>(Math.Max(0, nsCount));
                for (int i = 0; i < nsCount; i++)
                {
                    uint k = r.ReadUInt32();
                    s.NodeStates[k] = ReadNodeStateObj(r);
                }
                d.BehInternal = s;
            }
        }

        private static DeterministicSavePayload ReadPayloadBody(BinaryReader r, int ver)
        {
            var p = new DeterministicSavePayload
            {
                IAIteration = r.ReadInt64(),
                IAIterationInt = r.ReadInt32(),
                GameTimeBits = r.ReadInt64(),
                LastGameTimeIAUpdateBits = r.ReadInt64(),
                PhysicsIteration = r.ReadUInt32(),
                PhysicsNUpdates = r.ReadUInt32(),
                PhysicsLastGameTimeUpdateBits = r.ReadInt64(),
                PhysicsTimeBodyPositionBits = r.ReadInt64(),
                PhysicsTimeLastBodyPositionBits = r.ReadInt64(),
                PhysicsFactorInterpolationBits = r.ReadInt64(),
                HasLogicOrigin = r.ReadBoolean(),
                LogicOriginIteration = r.ReadInt64(),
                LogicOriginTimeMsBits = r.ReadInt64(),
                SyncedRandomSeed = r.ReadInt32(),
                SyncedEntityIdCounter = r.ReadInt64(),
                SyncedProjectileIdCounter = r.ReadInt64(),
                LastReanchoredSimTick = r.ReadInt32(),
                SeedCounter = r.ReadInt64(),
                NonSimSeedCounter = r.ReadInt64()
            };

            byte mask = r.ReadByte();
            if ((mask & 1) != 0) p.SyncedGlobal = RandomStateBlob.Read(r);
            if ((mask & 2) != 0) p.AuxGlobal = RandomStateBlob.Read(r);
            if ((mask & 4) != 0) p.SyncedScene = RandomStateBlob.Read(r);
            if ((mask & 8) != 0) p.LevelRandom = RandomStateBlob.Read(r);
            if ((mask & 16) != 0) p.GameStateRandom = RandomStateBlob.Read(r);

            int behCount = r.ReadInt32();
            if (behCount < 0 || behCount > 2048) return null;
            p.BehaviourRandoms = new List<NamedRandomState>(behCount);
            for (int i = 0; i < behCount; i++)
            {
                string name = r.ReadString();
                var blob = RandomStateBlob.Read(r);
                p.BehaviourRandoms.Add(new NamedRandomState { TypeFullName = name, State = blob });
            }

            int evCount = r.ReadInt32();
            if (evCount < 0 || evCount > 4096) return null;
            p.LevelEventRandoms = new List<EventRandomState>(evCount);
            for (int i = 0; i < evCount; i++)
            {
                int idx = r.ReadInt32();
                int evId = r.ReadInt32();
                var blob = RandomStateBlob.Read(r);
                p.LevelEventRandoms.Add(new EventRandomState { Index = idx, EventId = evId, State = blob });
            }

            if (ver >= 2)
            {
                int dynCount = r.ReadInt32();
                if (dynCount < 0 || dynCount > 250000) return null;
                p.DynamicPhysicsEntities = new List<DynamicPhysicsEntityState>(dynCount);
                for (int i = 0; i < dynCount; i++)
                {
                    ulong entityId = r.ReadUInt64();
                    uint flags = ver >= 6 ? r.ReadUInt32() : (ver >= 3 ? r.ReadUInt16() : r.ReadByte());
                    float entAngle = ver >= 3 ? r.ReadSingle() : 0f;
                    float posX = r.ReadSingle();
                    float posY = r.ReadSingle();
                    float physMass = r.ReadSingle();
                    uint colMask = r.ReadUInt32();
                    var d = new DynamicPhysicsEntityState
                    {
                        EntityId = entityId,
                        EntityAngle = entAngle,
                        PosX = posX,
                        PosY = posY,
                        PhysPosX = posX,
                        PhysPosY = posY,
                        LastPosX = posX,
                        LastPosY = posY,
                        PosCompX = posX,
                        PosCompY = posY,
                        LastPosCompX = posX,
                        LastPosCompY = posY,
                        PhysMass = physMass,
                        CollisionMask = colMask,
                        HasMovable = (flags & 64) != 0,
                        HasMovTargetPos = (flags & 1024) != 0,
                        MovPopNext = (flags & 128) != 0,
                        HasMovStuck = (flags & 512) != 0,
                        HasSprite = (flags & 256) != 0,
                        HasFastBehaviour = (flags & 4096) != 0
                    };
                    if ((flags & 1) != 0) { d.PhysPosX = r.ReadSingle(); d.PhysPosY = r.ReadSingle(); }
                    if ((flags & 2) != 0) { d.LastPosX = r.ReadSingle(); d.LastPosY = r.ReadSingle(); }
                    if ((flags & 4) != 0) { d.PosCompX = r.ReadSingle(); d.PosCompY = r.ReadSingle(); d.LastPosCompX = r.ReadSingle(); d.LastPosCompY = r.ReadSingle(); }
                    if ((flags & 8) != 0) { d.PhysVelX = r.ReadSingle(); d.PhysVelY = r.ReadSingle(); d.VelX = r.ReadSingle(); d.VelY = r.ReadSingle(); }
                    if ((flags & 16) != 0) { d.PhysForceX = r.ReadSingle(); d.PhysForceY = r.ReadSingle(); }
                    if ((flags & 32) != 0) { d.IdleTime = r.ReadSingle(); }
                    if ((flags & 64) != 0)
                    {
                        d.MovCurrentSpeed = r.ReadSingle();
                        d.MovAppliedMass = r.ReadSingle();
                        d.MovBellFactor = r.ReadSingle();
                        if (ver >= 3)
                        {
                            d.MovTimeTargetChanged = r.ReadInt32();
                            d.MovTargetAngle = r.ReadSingle();
                            d.MovMode = r.ReadByte();
                            byte movBoolFlags = r.ReadByte();
                            d.MovDirectPathFlag = (movBoolFlags & 1) != 0;
                            d.MovWasInPathMode = (movBoolFlags & 2) != 0;
                            if (ver >= 4)
                            {
                                d.MovLastDestX = r.ReadSingle();
                                d.MovLastDestY = r.ReadSingle();
                                d.MovMinDist = r.ReadSingle();
                                d.MovNTries = r.ReadInt32();
                                if ((flags & 1024) != 0) { d.MovTargetPosX = r.ReadSingle(); d.MovTargetPosY = r.ReadSingle(); }
                                if ((flags & 2048) != 0)
                                {
                                    int pCnt = r.ReadInt32();
                                    if (pCnt > 0 && pCnt < 65536)
                                    {
                                        d.MovPath = new List<Point>(pCnt);
                                        for (int k = 0; k < pCnt; k++)
                                            d.MovPath.Add(new Point(r.ReadInt32(), r.ReadInt32()));
                                    }
                                }
                            }
                            if ((flags & 512) != 0)
                            {
                                d.MovStuckT5 = r.ReadInt32(); d.MovStuckT2 = r.ReadInt32(); d.MovStuckT1 = r.ReadInt32();
                                d.MovStuckP5X = r.ReadSingle(); d.MovStuckP5Y = r.ReadSingle();
                                d.MovStuckP2X = r.ReadSingle(); d.MovStuckP2Y = r.ReadSingle();
                                d.MovStuckP1X = r.ReadSingle(); d.MovStuckP1Y = r.ReadSingle();
                            }
                        }
                    }
                    if ((flags & 256) != 0)
                    {
                        d.SprAction = r.ReadByte();
                        d.SprSpriteAction = r.ReadByte();
                        d.SprDuration = r.ReadInt32();
                        d.SprFlags = r.ReadByte();
                        d.SprTimeAnimStart = r.ReadInt32();
                        d.SprAnimProgress = r.ReadSingle();
                    }
                    if ((flags & 4096) != 0)
                    {
                        ReadFastBehaviourData(r, d, ver);
                    }
                    if ((flags & 8192) != 0)
                    {
                        d.HasCmdTarget = true;
                        d.CmdTargetPos = new PointF(r.ReadSingle(), r.ReadSingle());
                        d.CmdTargetOrigin = new PointF(r.ReadSingle(), r.ReadSingle());
                        d.CmdTargetSize = new SizeF(r.ReadSingle(), r.ReadSingle());
                    }
                    if ((flags & 16384) != 0)
                    {
                        d.HasProjectile = true;
                        d.ProjOrigin = new PointF(r.ReadSingle(), r.ReadSingle());
                        d.ProjDestiny = new PointF(r.ReadSingle(), r.ReadSingle());
                        d.ProjLastAngled = new PointF(r.ReadSingle(), r.ReadSingle());
                        d.ProjDX = r.ReadSingle(); d.ProjDY = r.ReadSingle(); d.ProjDH = r.ReadSingle();
                        d.ProjDTime = r.ReadSingle(); d.ProjFactorTime = r.ReadSingle();
                        d.ProjHDestiny = r.ReadSingle(); d.ProjHFactor = r.ReadSingle(); d.ProjFactorBurn = r.ReadSingle();
                        d.ProjH = r.ReadSingle(); d.ProjLastH = r.ReadSingle(); d.ProjOriginH = r.ReadSingle(); d.ProjDistanceH = r.ReadSingle();
                    }
                    if ((flags & 32768) != 0)
                    {
                        int ppCnt = r.ReadInt32();
                        if (ppCnt > 0 && ppCnt < 65536)
                        {
                            d.MovPendingPath = new List<Point>(ppCnt);
                            for (int k = 0; k < ppCnt; k++)
                                d.MovPendingPath.Add(new Point(r.ReadInt32(), r.ReadInt32()));
                        }
                    }
                    if ((flags & 65536) != 0)
                    {
                        int rpCnt = r.ReadInt32();
                        if (rpCnt > 0 && rpCnt < 4096)
                        {
                            d.RallyPath = new List<PointF>(rpCnt);
                            for (int k = 0; k < rpCnt; k++)
                                d.RallyPath.Add(new PointF(r.ReadSingle(), r.ReadSingle()));
                        }
                    }
                    if ((flags & 131072) != 0)
                    {
                        d.HasPhysAngle = true;
                        d.PhysAngle = r.ReadSingle();
                    }
                    p.DynamicPhysicsEntities.Add(d);
                }
            }

            if (ver >= 7)
            {
                int fsCnt = r.ReadInt32();
                if (fsCnt > 0 && fsCnt < 4096)
                {
                    p.FlowCacheSeeds = new List<FlowCacheSeedState>(fsCnt);
                    for (int i = 0; i < fsCnt; i++)
                    {
                        p.FlowCacheSeeds.Add(new FlowCacheSeedState
                        {
                            CellSize = r.ReadInt32(),
                            TargetX = r.ReadInt32(),
                            TargetY = r.ReadInt32(),
                            Mask = r.ReadUInt32(),
                            NearPath = r.ReadBoolean(),
                            QueryCount = r.ReadInt32(),
                            HasFlow = r.ReadBoolean()
                        });
                    }
                }
                int pkCnt = r.ReadInt32();
                if (pkCnt > 0 && pkCnt < 8192)
                {
                    p.PendingFlowQueryKeys = new List<PendingFlowQueryKey>(pkCnt);
                    for (int i = 0; i < pkCnt; i++)
                    {
                        p.PendingFlowQueryKeys.Add(new PendingFlowQueryKey
                        {
                            CellSize = r.ReadInt32(),
                            X1 = r.ReadInt32(),
                            Y1 = r.ReadInt32(),
                            X2 = r.ReadInt32(),
                            Y2 = r.ReadInt32(),
                            Mask = r.ReadUInt32(),
                            NearPath = r.ReadBoolean()
                        });
                    }
                }
            }

            if (ver >= 8)
            {
                int dmCnt = r.ReadInt32();
                if (dmCnt < 0 || dmCnt > 250000) return null;
                if (dmCnt > 0)
                {
                    p.DeferredRoamerMobilizations = new List<DeferredRoamerState>(dmCnt);
                    for (int i = 0; i < dmCnt; i++)
                    {
                        p.DeferredRoamerMobilizations.Add(new DeferredRoamerState
                        {
                            DueTick = r.ReadInt32(),
                            HardDeadlineTick = r.ReadInt32(),
                            EntityId = r.ReadUInt64()
                        });
                    }
                }
            }

            if (ver >= 9)
            {
                bool hasChase = r.ReadBoolean();
                if (hasChase)
                {
                    int cDim = r.ReadInt32();
                    int cCol = r.ReadInt32();
                    if (cDim <= 0 || cDim > 128) return null;
                    int total = cDim * cDim;
                    var masks = new uint[total];
                    for (int i = 0; i < total; i++)
                        masks[i] = r.ReadUInt32();
                    p.HasChaseGrid = true;
                    p.ChaseGridDim = cDim;
                    p.ChaseGridCol = cCol;
                    p.ChaseGridMasks = masks;
                }

                int ffCnt = r.ReadInt32();
                if (ffCnt < 0 || ffCnt > 65536) return null;
                if (ffCnt > 0)
                {
                    p.FireFadeStates = new List<FireFadeStateEntry>(ffCnt);
                    for (int i = 0; i < ffCnt; i++)
                    {
                        p.FireFadeStates.Add(new FireFadeStateEntry
                        {
                            EntityId = r.ReadUInt64(),
                            RemainingTicks = r.ReadInt32()
                        });
                    }
                }
            }

            return p;
        }

        public static bool TryDeserialize(byte[] data, out DeterministicSavePayload payload)
        {
            payload = null;
            if (data == null || data.Length < 12) return false;
            try
            {
                using (var ms = new MemoryStream(data))
                using (var r = new BinaryReader(ms, System.Text.Encoding.UTF8))
                {
                    int magic = r.ReadInt32();
                    int ver = r.ReadInt32();
                    if (magic != Magic) return false;

                    if (ver == 1)
                    {
                        payload = ReadPayloadBody(r, 1);
                        return payload != null;
                    }
                    if (ver >= 2 && ver <= CurrentVersion)
                    {
                        int compLen = r.ReadInt32();
                        if (compLen <= 0 || compLen > 32 * 1024 * 1024) return false;
                        byte[] comp = r.ReadBytes(compLen);
                        if (comp.Length != compLen) return false;
                        using (var cms = new MemoryStream(comp))
                        using (var df = new DeflateStream(cms, CompressionMode.Decompress))
                        using (var br = new BinaryReader(df, System.Text.Encoding.UTF8))
                        {
                            payload = ReadPayloadBody(br, ver);
                            return payload != null;
                        }
                    }
                    return false;
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
