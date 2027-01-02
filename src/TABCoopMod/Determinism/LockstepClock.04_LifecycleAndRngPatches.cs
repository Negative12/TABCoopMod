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
    /// Runs after ZXSystemGameLevel.#=zwK_pUIeRBpbp (the main-thread finish action of the async
    /// loader). This is the first point where all saved entities and GameTime are restored, so it is
    /// the only safe place to calibrate the synced ID counter and align the simulation clocks.
    /// </summary>
    [HarmonyPatch]
    public static class LevelLoadCompletePatch
    {
        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_OnLevelLoadComplete, Type.EmptyTypes);
        }

        [HarmonyPrefix]
        public static void Prefix(out bool __state)
        {
            __state = false;
            if (LockstepClock.IsDeterministicModeActive)
            {
                LockstepClock.EnterInitLevel();
                __state = true;
            }
        }

        [HarmonyPostfix]
        public static void Postfix(ref bool __state)
        {
            if (__state)
            {
                LockstepClock.ExitInitLevel();
                __state = false;
            }
            DeterministicSandboxPatches.ResetPerfWindowCounters(
                Testing.TestHarnessConfig.Enabled || Testing.TestHarnessConfig.ForcePerfDiag);
            Testing.CommandCenterInvulnerability.OnNewLevelLoaded();
            if (!Sync.CoopSessionManager.IsSessionActive
                && Testing.TestHarnessConfig.SoloDeterministicMode
                && !LockstepClock.IsDeterministicModeActive)
            {
                Sync.FactionOwnershipTracker.TryLoadLevelMetadataFromScriptVariables();
                LockstepClock.CalibrateEntityIdCounterFromLoadedLevel(20261109);
            }
            if (!Sync.CoopSessionManager.IsSessionActive
                && (LockstepClock.IsDeterministicModeActive || DeterministicPhysics.DeterministicPhysicsWorld.IsActive))
                DeterministicPhysics.DeterministicPhysicsWorld.EnsureBackendMatchesPolicy();
            if (!Sync.CoopSessionManager.IsSessionActive)
                Sync.CoopTechManager.RefreshSceneStateAfterLoad();
            LockstepClock.InvalidateAllStage4Caches();
            LockstepClock.OnLevelLoadComplete();
            CLifeSetShowAllMetersTestPatch.ResetToggleState(clearLatch: false);
            if (LocalPreferencesStore.HideCosmeticColonists)
                Patches.LocalPerfColonistVisualPatch.ApplyColonistVisibilityNow(true);
            Testing.TickBisectionTracer.Reset();
            Testing.DeterministicReplayVerifier.OnLevelLoadComplete();
            Sync.CoopSessionManager.OnLevelLoadComplete();
        }

        [HarmonyFinalizer]
        public static Exception Finalizer(Exception __exception, bool __state)
        {
            if (__state)
                LockstepClock.ExitInitLevel();
            if (__exception != null)
                ModLogger.Error("[LevelLoadCompletePatch] ShowScene failed before completion", __exception);
            return __exception;
        }
    }

    /// <summary>
    /// ZXSystemGameLevel.OnStartUpdate runs inside DXGame._TaskLogic right before the deterministic
    /// entity update loop. Rebind that worker thread's [ThreadStatic] behaviour RNG once per tick
    /// instead of patching DXEntity.Update (which would destroy AggressiveInlining across 50k+ entities).
    /// </summary>
    [HarmonyPatch]
    public static class EntityUpdateBehaviourRandomPatch
    {
        private static long _lastErrLogTs;

        public static MethodBase TargetMethod()
        {
            var t = Core.GameBridge.TypeZXSystemGameLevel ?? AccessTools.TypeByName(Core.ObfuscatedSymbols.Type_ZXSystemGameLevel);
            return t != null ? AccessTools.Method(t, "OnStartUpdate", Type.EmptyTypes) : null;
        }

        [HarmonyPrefix]
        public static void Prefix()
        {
            if (!LockstepClock.IsDeterministicModeActive)
                return;

            try
            {
                LockstepClock.CaptureLogicThread();
                LockstepClock.EnsureHeteroMxcsrOnCurrentThread();
                int extraTickMs = Testing.TestHarnessConfig.SimExtraTickMs;
                if (extraTickMs > 0
                    && (Sync.CoopSessionManager.IsInSyncedLevel || Testing.DeterministicReplayVerifier.IsRunning)
                    && !LockstepClock.LoadingLevel)
                    Thread.Sleep(Math.Min(extraTickMs, 200));
                LockstepClock.EnsureBehaviourRandomOnCurrentThread();
                var game = DXGame.Current;
                if (game != null)
                    LockstepClock.ReanchorSimulationRngForTick(game.IAIterationInt);
            }
            catch (Exception ex)
            {
                ModLogger.WarnThrottled(ref _lastErrLogTs, 5000.0,
                    $"[EntityUpdateBehaviourRandomPatch] Prefix error (contained to protect DXGame.LockSystems): {ex}");
            }
        }

        [HarmonyPostfix]
        public static void Postfix()
        {
            if (!LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel)
                return;

            var game = DXGame.Current;
            if (game == null)
                return;

            // Runs inside DXGame.LockSystems.EnterReadLock() with no try/finally in DXGame.UpdateGameLogic;
            // contain any unexpected mod exception so LockSystems.ExitReadLock() always executes.
            try
            {
                ZombieWatcherCoarseGrid.RebuildForTick(game);
                TargetOccupancyGrid.RebuildForTick(game);
                Physics1uGrid.EnsureSynced(game);
                ActiveUpdateEntityManager.PrepareForTick(game);
                DeterministicSewerGateTeleportPatch.TickPendingTeleports(game);
                SwarmAlgorithmicOptManager.PumpDeferredMobilizations(game);
                ZombieSimulationLodManager.RebuildForTick(game);
                DeterministicPhysics.DeterministicPhysicsWorld.PrepareForParallelQueries();
                PrecomputedPerceptionManager.PrecomputeForTick(game);
                SwarmAlgorithmicOptManager.PrecomputePlayerWatchersForTick(game);
            }
            catch (Exception ex)
            {
                ModLogger.WarnThrottled(ref _lastErrLogTs, 5000.0,
                    $"[EntityUpdateBehaviourRandomPatch] Postfix error (contained to protect DXGame.LockSystems): {ex}");
            }
        }
    }

    /// <summary>
    /// Guards DXSystem.Dispose() and DXSystem.Load(bool) against leaked DXGame.LockSystems._NReaders
    /// counts. Vanilla DXGame calls LockSystems.EnterReadLock()/ExitReadLock() without try/finally
    /// around OnStartUpdate/OnFinishUpdate/OnStartFrame/OnSetCamera/OnFinishFrame; any uncaught
    /// exception permanently leaks _NReaders &gt;= 1 and turns the next loading screen's
    /// CurrentGameSystem.Dispose() -> EnterWriteLock() into an infinite 100% CPU main-thread spinlock.
    /// </summary>
    [HarmonyPatch]
    public static class DXSystemLockSystemsLeakGuardPatch
    {
        private static readonly FieldInfo FieldRwLock = AccessTools.Field(typeof(DXSimpleReadWriteLock), "_Lock");
        private static readonly FieldInfo FieldRwReaders = AccessTools.Field(typeof(DXSimpleReadWriteLock), "_NReaders");
        private static readonly FieldInfo FieldRwWriting = AccessTools.Field(typeof(DXSimpleReadWriteLock), "_Writing");
        private static readonly PropertyInfo PropUpdatingGameLogic = AccessTools.Property(typeof(DXGame), "UpdatingGameLogic");
        private static readonly FieldInfo FieldUpdatingGameLogic = AccessTools.Field(typeof(DXGame), "UpdatingGameLogic");

        private static bool IsEngineUpdatingGameLogic(DXGame game)
        {
            try
            {
                if (PropUpdatingGameLogic != null)
                {
                    MethodInfo getter = PropUpdatingGameLogic.GetGetMethod(true);
                    if (getter != null)
                    {
                        object val = getter.IsStatic ? getter.Invoke(null, null) : (game != null ? getter.Invoke(game, null) : null);
                        if (val is bool b) return b;
                    }
                }
                if (FieldUpdatingGameLogic != null)
                {
                    object val = FieldUpdatingGameLogic.IsStatic
                        ? FieldUpdatingGameLogic.GetValue(null)
                        : (game != null ? FieldUpdatingGameLogic.GetValue(game) : null);
                    if (val is bool b) return b;
                }
            }
            catch { }
            return false;
        }

        public static IEnumerable<MethodBase> TargetMethods()
        {
            const BindingFlags InstanceDeclared = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            MethodInfo mDispose = typeof(DXSystem).GetMethod(nameof(DXSystem.Dispose), InstanceDeclared, null, Type.EmptyTypes, null);
            if (mDispose != null) yield return mDispose;

            MethodInfo mLoad = typeof(DXSystem).GetMethod(nameof(DXSystem.Load), InstanceDeclared, null, new[] { typeof(bool) }, null);
            if (mLoad != null) yield return mLoad;
        }

        [HarmonyPrefix]
        public static void Prefix()
        {
            RecoverLeakedReadersBeforeWriteLock(DXGame.LockSystems, DXGame.Current);
        }

        private static int ReadRwReaders(DXSimpleReadWriteLock rwLock)
        {
            object v = FieldRwReaders.GetValue(rwLock);
            if (v is short s) return s;
            if (v is int i) return i;
            return v != null ? Convert.ToInt32(v) : 0;
        }

        private static bool ReadRwWriting(DXSimpleReadWriteLock rwLock)
        {
            object v = FieldRwWriting.GetValue(rwLock);
            if (v is bool b) return b;
            return v != null && Convert.ToInt32(v) != 0;
        }

        private static void WriteRwReadersZero(DXSimpleReadWriteLock rwLock)
        {
            object zero = FieldRwReaders.FieldType == typeof(short) ? (object)(short)0 : (object)0;
            FieldRwReaders.SetValue(rwLock, zero);
        }

        internal static bool RecoverLeakedReadersBeforeWriteLock(
            DXSimpleReadWriteLock rwLock,
            DXGame game,
            int maxWaitMs = 2500,
            int idleConfirmMs = 350)
        {
            if (rwLock == null || FieldRwLock == null || FieldRwReaders == null || FieldRwWriting == null)
                return false;

            int readers = ReadRwReaders(rwLock);
            if (readers <= 0)
                return false;

            bool isMainThread = LockstepClock.MainThreadId == 0
                || Thread.CurrentThread.ManagedThreadId == LockstepClock.MainThreadId;
            if (!isMainThread)
                return false;

            long startTs = System.Diagnostics.Stopwatch.GetTimestamp();
            long idleSinceTs = 0L;
            double swToMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            while (true)
            {
                readers = ReadRwReaders(rwLock);
                if (readers <= 0)
                    return false;

                bool writing = ReadRwWriting(rwLock);
                bool logicBusy = LockstepClock.LogicTickActive || IsEngineUpdatingGameLogic(game);

                long nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
                double totalWaitedMs = (nowTs - startTs) * swToMs;

                if (!writing && !logicBusy)
                {
                    if (idleSinceTs == 0L)
                        idleSinceTs = nowTs;
                    double idleMs = (nowTs - idleSinceTs) * swToMs;
                    if (idleMs >= idleConfirmMs || totalWaitedMs >= maxWaitMs)
                    {
                        var innerLock = FieldRwLock.GetValue(rwLock) as DXSimpleLock;
                        if (innerLock == null)
                            return false;

                        innerLock.Enter();
                        try
                        {
                            int lockedReaders = ReadRwReaders(rwLock);
                            bool lockedWriting = ReadRwWriting(rwLock);
                            bool stillBusy = LockstepClock.LogicTickActive || IsEngineUpdatingGameLogic(game);
                            if (lockedReaders > 0 && !lockedWriting && !stillBusy)
                            {
                                WriteRwReadersZero(rwLock);
                                ModLogger.WarnImmediate(
                                    $"[DXSystemLockSystemsLeakGuard] Recovered leaked DXGame.LockSystems._NReaders={lockedReaders} " +
                                    $"before DXSystem write lock after {totalWaitedMs:F0}ms idle wait (prevented permanent spinlock).");
                                return true;
                            }
                            if (lockedReaders <= 0)
                                return false;
                        }
                        finally
                        {
                            innerLock.Exit();
                        }
                    }
                }
                else
                {
                    idleSinceTs = 0L;
                    if (totalWaitedMs >= maxWaitMs)
                        return false;
                }

                Thread.Sleep(5);
            }
        }
    }

    /// <summary>
    /// Logs any engine message-box alert raised while deterministic mode is active. The save loader
    /// reports deserialization failures this way (no exception escapes), so a silent Client-side
    /// load failure shows up here.
    /// </summary>
    [HarmonyPatch]
    public static class MessageBoxAlertDiagPatch
    {
        public static MethodBase TargetMethod() =>
            AccessTools.Method(GameBridge.TypeZXMessageBoxHelper, ObfuscatedSymbols.Method_MsgBox_ShowAlert,
                new[] { typeof(string), typeof(string), typeof(Action) });

        [HarmonyPrefix]
        public static void Prefix(string __0, string __1)
        {
            if (LockstepClock.IsDeterministicModeActive)
                ModLogger.WarnImmediate($"[MsgBox] {__0}: {__1}");
        }
    }

    /// <summary>
    /// DXGame.IsFrameSceneModule(n) is true when the RENDER frame counter is a multiple of n. Two
    /// processes render at different rates (focused vs background window), so any logic or UI action
    /// gated on it drifts apart. In deterministic mode, gate on the logic tick counter instead.
    /// </summary>
    [HarmonyPatch(typeof(DXGame), "IsFrameSceneModule")]
    public static class FrameSceneModuleDeterminismPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(int iteration, ref bool __result)
        {
            if (!LockstepClock.IsDeterministicModeActive) return true;
            var game = DXGame.Current;
            __result = iteration > 0 && game != null && (game.IAIterationInt % iteration) == 0;
            return false;
        }
    }

    /// <summary>
    /// Preserves deserialized in-flight projectile kinematics across ZX.Entities.Proyectile.OnSceneAdded.
    /// On load, OnSceneAdded advances Arrow Origin by +0.3f, overwrites Position = Origin, and
    /// recomputes DTime/DX/DY. A Host-to-Client snapshot load runs OnSceneAdded a second time unless
    /// preserved, mutating in-flight projectiles before tick 0. Newly spawned projectiles enter
    /// OnSceneAdded with DTime == 0f; save-restored in-flight projectiles already have DTime > 0f.
    /// </summary>
    [HarmonyPatch]
    public static class ProyectileLoadPreservePatch
    {
        public sealed class ProyectileSavedState
        {
            public PointF Origin;
            public PointF Position;
            public PointF LastPosition;
            public float H;
            public float LastH;
            public float OriginH;
            public float Distance;
            public float DistanceH;
            public float DX;
            public float DY;
            public float DH;
            public float DTime;
            public float FactorTime;
            public float HFactor;
        }

        private static bool _metaInit;
        private static PropertyInfo _pOrigin, _pPosition, _pLastPosition;
        private static PropertyInfo _pH, _pLastH, _pOriginH, _pDistance, _pDistanceH;
        private static PropertyInfo _pDX, _pDY, _pDH, _pDTime, _pFactorTime, _pHFactor;

        private static void EnsureMeta(Type t)
        {
            if (_metaInit || t == null) return;
            _metaInit = true;
            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            _pOrigin = t.GetProperty("Origin", F);
            _pPosition = t.GetProperty("Position", F);
            _pLastPosition = t.GetProperty("LastPosition", F);
            _pH = t.GetProperty("H", F);
            _pLastH = t.GetProperty("LastH", F);
            _pOriginH = t.GetProperty("OriginH", F);
            _pDistance = t.GetProperty("Distance", F);
            _pDistanceH = t.GetProperty("DistanceH", F);
            _pDX = t.GetProperty("DX", F);
            _pDY = t.GetProperty("DY", F);
            _pDH = t.GetProperty("DH", F);
            _pDTime = t.GetProperty("DTime", F);
            _pFactorTime = t.GetProperty("FactorTime", F);
            _pHFactor = t.GetProperty("HFactor", F);
        }

        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.GameAssembly?.GetType("ZX.Entities.Proyectile");
            EnsureMeta(t);
            return t != null ? AccessTools.Method(t, "OnSceneAdded", Type.EmptyTypes) : null;
        }

        [HarmonyPrefix]
        public static void Prefix(object __instance, ref ProyectileSavedState __state)
        {
            __state = null;
            if (!LockstepClock.IsDeterministicModeActive || __instance == null) return;
            EnsureMeta(__instance.GetType());
            if (_pDTime == null) return;

            float dTime = (float)_pDTime.GetValue(__instance);
            if (dTime <= 0f) return;

            __state = new ProyectileSavedState
            {
                Origin = _pOrigin != null ? (PointF)_pOrigin.GetValue(__instance) : PointF.Empty,
                Position = _pPosition != null ? (PointF)_pPosition.GetValue(__instance) : PointF.Empty,
                LastPosition = _pLastPosition != null ? (PointF)_pLastPosition.GetValue(__instance) : PointF.Empty,
                H = _pH != null ? (float)_pH.GetValue(__instance) : 0f,
                LastH = _pLastH != null ? (float)_pLastH.GetValue(__instance) : 0f,
                OriginH = _pOriginH != null ? (float)_pOriginH.GetValue(__instance) : 0f,
                Distance = _pDistance != null ? (float)_pDistance.GetValue(__instance) : 0f,
                DistanceH = _pDistanceH != null ? (float)_pDistanceH.GetValue(__instance) : 0f,
                DX = _pDX != null ? (float)_pDX.GetValue(__instance) : 0f,
                DY = _pDY != null ? (float)_pDY.GetValue(__instance) : 0f,
                DH = _pDH != null ? (float)_pDH.GetValue(__instance) : 0f,
                DTime = dTime,
                FactorTime = _pFactorTime != null ? (float)_pFactorTime.GetValue(__instance) : 0f,
                HFactor = _pHFactor != null ? (float)_pHFactor.GetValue(__instance) : 0f,
            };
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance, ProyectileSavedState __state)
        {
            if (__state == null || __instance == null) return;

            _pOrigin?.SetValue(__instance, __state.Origin);
            _pLastPosition?.SetValue(__instance, __state.LastPosition);
            _pPosition?.SetValue(__instance, __state.Position);
            _pH?.SetValue(__instance, __state.H);
            _pLastH?.SetValue(__instance, __state.LastH);
            _pOriginH?.SetValue(__instance, __state.OriginH);
            _pDistance?.SetValue(__instance, __state.Distance);
            _pDistanceH?.SetValue(__instance, __state.DistanceH);
            _pDX?.SetValue(__instance, __state.DX);
            _pDY?.SetValue(__instance, __state.DY);
            _pDH?.SetValue(__instance, __state.DH);
            _pDTime?.SetValue(__instance, __state.DTime);
            _pFactorTime?.SetValue(__instance, __state.FactorTime);
            _pHFactor?.SetValue(__instance, __state.HFactor);
        }
    }

    /// <summary>
    /// Deterministically refreshes CSprite animation progress (#=zbBN4HvXVWuDv) right before
    /// CMovable logic/physics force computation. Vanilla only updates #=zbBN4HvXVWuDv inside
    /// UpdateSceneObjectParallel for entities visible in the local camera viewport, yet CMovable
    /// reads it for zombie gait acceleration and harpy jump timing on all entities.
    ///
    /// Uses a compiled DynamicMethod with skipVisibility so all 20k+ movables run with zero
    /// reflection/boxing overhead and immediately early-return when neither jumping nor gait-moving.
    /// </summary>
    [HarmonyPatch]
    public static class CMovableSpriteProgressSyncPatch
    {
        private static volatile bool _metaInit;
        private static readonly object _metaLock = new object();
        private static MethodInfo _mGetSprite;
        private static FieldInfo _fCurAnim;
        private static PropertyInfo _pTimeAnimStart;
        private static FieldInfo _fAnimProgress;
        private static MethodInfo _mAnimProgress;
        private static Action<object, int> _fastSync;

        internal static void ResetCache()
        {
            EnsureMeta();
        }

        private static void EnsureMeta()
        {
            if (_metaInit) return;
            lock (_metaLock)
            {
                if (_metaInit) return;
                var asm = GameBridge.GameAssembly;
                if (asm == null) return;

                Type tEntity = GameBridge.TypeZXEntity;
                Type tSprite = asm.GetType("ZX.Components.CSprite");
                Type tSpriteAnim = asm.GetType("ZX.Components.SpriteAnimation");
                Type tMovable = asm.GetType("ZX.Components.CMovable");

                if (tEntity != null)
                    _mGetSprite = AccessTools.Method(tEntity, ObfuscatedSymbols.Method_ZXEntity_GetSprite, Type.EmptyTypes);
                if (tSprite != null)
                {
                    const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    _fCurAnim = tSprite.GetField(ObfuscatedSymbols.Field_CSprite_CurrentAnim, F);
                    _pTimeAnimStart = tSprite.GetProperty("TimeAnimationStart", F);
                    _fAnimProgress = tSprite.GetField(ObfuscatedSymbols.Field_CSprite_AnimProgress, F);
                }
                if (tSpriteAnim != null)
                    _mAnimProgress = AccessTools.Method(tSpriteAnim, ObfuscatedSymbols.Method_SpriteAnim_GetProgress, new[] { typeof(int) });

                _fastSync = TryCompileFastSync(tMovable, tEntity, tSprite, tSpriteAnim);
                _metaInit = true;
            }
        }

        private static Action<object, int> TryCompileFastSync(Type tMovable, Type tEntity, Type tSprite, Type tSpriteAnim)
        {
            try
            {
                if (tMovable == null || tEntity == null || tSprite == null || tSpriteAnim == null) return null;
                if (_mGetSprite == null || _fCurAnim == null || _pTimeAnimStart == null || _fAnimProgress == null || _mAnimProgress == null) return null;

                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var fTargetPos = tMovable.GetField(ObfuscatedSymbols.Field_CMovable_TargetPosition, F);
                var fGaitFactor = tMovable.GetField(ObfuscatedSymbols.Field_CMovable_BellFactor, F);
                var mGetJumpDestiny = tMovable.GetProperty("JumpDestiny", F)?.GetGetMethod(true);
                var mGetEntity = typeof(DXComponent).GetProperty("Entity", F)?.GetGetMethod(true);
                var mGetTimeAnimStart = _pTimeAnimStart.GetGetMethod(true);
                var mPointFNullableHasValue = typeof(PointF?).GetProperty("HasValue")?.GetGetMethod();

                if (fTargetPos == null || fGaitFactor == null || mGetJumpDestiny == null || mGetEntity == null ||
                    mGetTimeAnimStart == null || mPointFNullableHasValue == null)
                    return null;

                var dm = new DynamicMethod("TABCoop_FastMovableSpriteSync", typeof(void), new[] { typeof(object), typeof(int) },
                    typeof(CMovableSpriteProgressSyncPatch).Module, skipVisibility: true);
                var il = dm.GetILGenerator();

                var locMov = il.DeclareLocal(tMovable);
                var locTargetOpt = il.DeclareLocal(typeof(PointF?));
                var locJumpOpt = il.DeclareLocal(typeof(PointF?));
                var locEnt = il.DeclareLocal(tEntity);
                var locSprite = il.DeclareLocal(tSprite);

                var lblCheckJump = il.DefineLabel();
                var lblProceed = il.DefineLabel();
                var lblRet = il.DefineLabel();

                // mov = (CMovable)arg0;
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, tMovable);
                il.Emit(OpCodes.Stloc, locMov);

                // if (mov.#=z0l82Y9z76YJp58yPhQ== > 0f && mov.#=zx1L3mWRqDcT7.HasValue) goto proceed;
                il.Emit(OpCodes.Ldloc, locMov);
                il.Emit(OpCodes.Ldfld, fGaitFactor);
                il.Emit(OpCodes.Ldc_R4, 0f);
                il.Emit(OpCodes.Ble_Un_S, lblCheckJump);

                il.Emit(OpCodes.Ldloc, locMov);
                il.Emit(OpCodes.Ldflda, fTargetPos);
                il.Emit(OpCodes.Call, mPointFNullableHasValue);
                il.Emit(OpCodes.Brtrue_S, lblProceed);

                // if (!mov.JumpDestiny.HasValue) return;
                il.MarkLabel(lblCheckJump);
                il.Emit(OpCodes.Ldloc, locMov);
                il.Emit(OpCodes.Callvirt, mGetJumpDestiny);
                il.Emit(OpCodes.Stloc, locJumpOpt);
                il.Emit(OpCodes.Ldloca, locJumpOpt);
                il.Emit(OpCodes.Call, mPointFNullableHasValue);
                il.Emit(OpCodes.Brfalse_S, lblRet);

                // ent = mov.Entity as ZXEntity; if (ent == null) return;
                il.MarkLabel(lblProceed);
                il.Emit(OpCodes.Ldloc, locMov);
                il.Emit(OpCodes.Callvirt, mGetEntity);
                il.Emit(OpCodes.Isinst, tEntity);
                il.Emit(OpCodes.Stloc, locEnt);
                il.Emit(OpCodes.Ldloc, locEnt);
                il.Emit(OpCodes.Brfalse_S, lblRet);

                // sprite = ent.#=zbkLIvkCtqwewx0xa2A==(); if (sprite == null) return;
                il.Emit(OpCodes.Ldloc, locEnt);
                il.Emit(OpCodes.Callvirt, _mGetSprite);
                il.Emit(OpCodes.Stloc, locSprite);
                il.Emit(OpCodes.Ldloc, locSprite);
                il.Emit(OpCodes.Brfalse_S, lblRet);

                // sprite.#=zbBN4HvXVWuDv = sprite.#=za7pUzvqbWjrs.#=z_y5dBgkM5Q4t(gameTimeInt - sprite.TimeAnimationStart);
                il.Emit(OpCodes.Ldloc, locSprite);
                il.Emit(OpCodes.Ldloc, locSprite);
                il.Emit(OpCodes.Ldflda, _fCurAnim);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldloc, locSprite);
                il.Emit(OpCodes.Callvirt, mGetTimeAnimStart);
                il.Emit(OpCodes.Sub);
                il.Emit(OpCodes.Call, _mAnimProgress);
                il.Emit(OpCodes.Stfld, _fAnimProgress);

                il.MarkLabel(lblRet);
                il.Emit(OpCodes.Ret);

                var del = (Action<object, int>)dm.CreateDelegate(typeof(Action<object, int>));
                ModLogger.Info("[Perf] Compiled DynamicMethod TABCoop_FastMovableSpriteSync.");
                return del;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[Perf] TryCompileFastMovableSpriteSync failed (falling back to reflection): {ex.Message}");
                return null;
            }
        }

        public static IEnumerable<MethodBase> TargetMethods()
        {
            EnsureMeta();
            Type tMovable = GameBridge.GameAssembly?.GetType("ZX.Components.CMovable");
            if (tMovable == null) yield break;

            // Only #=zMgpsCOScDEumTw2atg== (jumper height check inside #=z5GPRaBw=) and
            // #=zi4HgedM=(PointF) (active gait speed modulation inside #=zkgQp3Dx6LolarfpKKQ==)
            // actually read CSprite.#=zbBN4HvXVWuDv. Targeting them avoids ~21k Harmony
            // trampolines/tick on stationary units.
            var mJumpCheck = AccessTools.Method(tMovable, ObfuscatedSymbols.Method_CMovable_CheckJumping, Type.EmptyTypes);
            if (mJumpCheck != null) yield return mJumpCheck;

            var mSteerTo = AccessTools.Method(tMovable, ObfuscatedSymbols.Method_CMovable_MoveTo, new[] { typeof(PointF) });
            if (mSteerTo != null) yield return mSteerTo;
        }

        [HarmonyPrefix]
        public static void Prefix(DXComponent __instance)
        {
            if (!LockstepClock.IsDeterministicModeActive || __instance == null) return;
            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive;
            long t0 = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            var game = DXGame.Current;
            if (game == null) return;

            int simTimeInt = DXGame.LastGameTimeIAUpdate > 0.0
                ? (int)DXGame.LastGameTimeIAUpdate
                : game.GameTimeInt;

            // Always recompute sprite progress without any cross-thread/process-dependent cache:
            // Loop 1 (StartUpdatePhysics) invokes this concurrently across workers, and CSprite.#=zHT0zbX8=
            // may switch Walk->Run animation duration within the same simTimeInt tick between IA and Physics.
            EnsureMeta();
            if (_fastSync != null)
            {
                _fastSync(__instance, simTimeInt);
            }
            else
            {
                var entity = __instance.Entity;
                if (entity == null || _mGetSprite == null || _fCurAnim == null || _pTimeAnimStart == null || _fAnimProgress == null || _mAnimProgress == null)
                    return;
                if (!_mGetSprite.DeclaringType.IsInstanceOfType(entity))
                    return;

                object csprite = _mGetSprite.Invoke(entity, null);
                if (csprite == null) return;

                object animBox = _fCurAnim.GetValue(csprite);
                if (animBox == null) return;

                int animStart = (int)_pTimeAnimStart.GetValue(csprite);
                int elapsed = simTimeInt - animStart;
                float progress = (float)_mAnimProgress.Invoke(animBox, new object[] { elapsed });
                _fAnimProgress.SetValue(csprite, progress);
            }

            if (samplePerf)
            {
                System.Threading.Interlocked.Add(ref DeterministicSandboxPatches.DiagTickMovableSyncTicks, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
                System.Threading.Interlocked.Increment(ref DeterministicSandboxPatches.DiagTickMovableSyncCalls);
            }
        }
    }

    /// <summary>
    /// Redirects calls made directly on the static field DXScene.GlobalRandom (e.g. DXLinq.RandomElement,
    /// DXLinq.Shuffle, and main-thread DXHelper_Random) to a deterministic stream during simulation and
    /// loading, while routing render/UI draws to the isolated render stream.
    /// </summary>
    [HarmonyPatch(typeof(DXRandom), "genrand_uint32")]
    public static class SceneGlobalRandomInstancePatch
    {
        private static readonly DXRandom _sceneGlobalSentinel = DXScene.GlobalRandom;

        [HarmonyPrefix]
        public static bool Prefix(DXRandom __instance, ref uint __result)
        {
            if (!LockstepClock.IsDeterministicModeActive) return true;
            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive;
            if (samplePerf)
                System.Threading.Interlocked.Increment(ref DeterministicSandboxPatches.DiagRngGenCalls);

            if (LockstepClock.InAudioContext || LockstepClock.InVisualVfxContext)
            {
                var renderRng = LockstepClock.GetRenderGlobalRandom();
                if (object.ReferenceEquals(__instance, renderRng))
                    return true;
                __result = renderRng.NextUInt();
                return false;
            }

            if (!object.ReferenceEquals(__instance, LockstepClock.RenderGlobalRandomRaw)
                && LockstepClock.TryNextScopedRandomUInt(out uint scopedRand))
            {
                if (samplePerf)
                    System.Threading.Interlocked.Increment(ref DeterministicSandboxPatches.DiagRngScopedCalls);
                __result = scopedRand;
                return false;
            }
            if (!object.ReferenceEquals(__instance, _sceneGlobalSentinel)) return true;

            __result = LockstepClock.ShouldUseSyncedSceneRandom()
                ? LockstepClock.GetSyncedSceneRandom().NextUInt()
                : LockstepClock.GetRenderGlobalRandom().NextUInt();
            return false;
        }
    }

    /// <summary>
    /// Ensures DXHelper_Random.Random follows the same deterministic vs render bifurcation as
    /// DXScene.GlobalRandom even on worker threads where [ThreadStatic] _Random is initially null.
    /// </summary>
    [HarmonyPatch(typeof(DXHelper_Random), "Random", MethodType.Getter)]
    public static class HelperRandomGetterPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(ref DXRandom __result)
        {
            if (!LockstepClock.IsDeterministicModeActive) return true;

            __result = LockstepClock.ShouldUseSyncedSceneRandom()
                ? LockstepClock.GetSyncedSceneRandom()
                : LockstepClock.GetRenderGlobalRandom();
            return false;
        }
    }

    /// <summary>
    /// Isolates synchronous ZXSystemAudio calls from the deterministic PRNG streams. Audio
    /// playback checks local camera frustum and singleton caches (sound-list shuffle dictionary),
    /// so letting it draw from DXRandom.Global or DXScene.GlobalRandom desyncs Host vs Client.
    /// </summary>
    [HarmonyPatch]
    public static class AudioRngIsolationPatch
    {
        private static readonly string[] TargetNames =
        {
            Core.ObfuscatedSymbols.Method_Audio_PickFromList,
            Core.ObfuscatedSymbols.Method_Audio_PickWeightedVoice,
            Core.ObfuscatedSymbols.Method_Audio_StartAmbient,
            Core.ObfuscatedSymbols.Method_Audio_PlayUnique,
            Core.ObfuscatedSymbols.Method_Audio_PlayEntitySound,
            Core.ObfuscatedSymbols.Method_Audio_PlayPosSound,
            Core.ObfuscatedSymbols.Method_Audio_PlayPosSound3D,
            Core.ObfuscatedSymbols.Method_Audio_Play2DSound,
            Core.ObfuscatedSymbols.Method_Audio_PlayNamed2DSound,
            Core.ObfuscatedSymbols.Method_Audio_PlayNotification,
        };

        public static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            var audioType = AccessTools.TypeByName(Core.ObfuscatedSymbols.Type_ZXSystemAudio);
            if (audioType == null) yield break;

            var nameSet = new System.Collections.Generic.HashSet<string>(TargetNames, StringComparer.Ordinal);
            foreach (var m in AccessTools.GetDeclaredMethods(audioType))
            {
                if (m != null && !m.IsAbstract && nameSet.Contains(m.Name))
                    yield return m;
            }
        }

        private static readonly object _zone0AudioLock = new object();

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void Prefix(out bool __state)
        {
            LockstepClock.EnterAudioContext();
            if (Zone0FourColorParallelExecutor.IsInZone0Worker)
            {
                System.Threading.Monitor.Enter(_zone0AudioLock);
                __state = true;
            }
            else
            {
                __state = false;
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state)
                System.Threading.Monitor.Exit(_zone0AudioLock);
            LockstepClock.ExitAudioContext();
        }
    }

    /// <summary>
    /// Replaces BHFarmer's farm-cell picker (#=zK2CGzIZdW6uI$Q9jPNxMDPs=) in deterministic mode so
    /// it selects grass cells around the owner Farm from deterministic terrain + building occupancy
    /// (TerrainResourceCells == Grass and !AnyEntityAtCell(..., 2048u)) rather than querying
    /// CFarmer's visual Wheat_A DXEntities (which spawn via InvokeOnStartFrame and fade out over
    /// 1000ms of render-frame animation time before removal from DXWorldGrid).
    /// </summary>
    [HarmonyPatch]
    public static class DeterministicFarmerTargetPatch
    {
        private static bool _metaInit;
        private static MethodInfo _mBDataOwner;
        private static PropertyInfo _pBDataTargetPos;
        private static PropertyInfo _pRefBuildingOwner;
        private static PropertyInfo _pRefEntity;
        private static MethodInfo _mGetParams;
        private static PropertyInfo _pCollectRadius;
        private static MethodInfo _mTerrainGetCurrent;
        private static PropertyInfo _pTerrainCells;

        private static void EnsureMeta()
        {
            if (_metaInit) return;
            _metaInit = true;
            var asm = GameBridge.GameAssembly;
            if (asm == null) return;

            var tBData = asm.GetType("ZX.Behaviours.BData");
            if (tBData != null)
            {
                _mBDataOwner = AccessTools.Method(tBData, Core.ObfuscatedSymbols.Method_BData_GetOwner, Type.EmptyTypes);
                _pBDataTargetPos = AccessTools.Property(tBData, "TargetPosition");
            }

            var tColonist = asm.GetType("ZX.Entities.Colonist");
            if (tColonist != null)
            {
                _pRefBuildingOwner = AccessTools.Property(tColonist, "RefBuildingOwner");
                if (_pRefBuildingOwner != null)
                    _pRefEntity = AccessTools.Property(_pRefBuildingOwner.PropertyType, "Entity");
            }

            var tZxEntity = asm.GetType("ZX.Entities.ZXEntity");
            if (tZxEntity != null)
                _mGetParams = AccessTools.Method(tZxEntity, Core.ObfuscatedSymbols.Method_ZXEntity_GetParams, Type.EmptyTypes);

            var tParams = _mGetParams?.ReturnType;
            if (tParams != null)
                _pCollectRadius = AccessTools.Property(tParams, "ResourceCollectionRadius");

            var tTerrain = asm.GetType(Core.ObfuscatedSymbols.Type_TerrainSystem);
            if (tTerrain != null)
            {
                _mTerrainGetCurrent = AccessTools.Method(tTerrain, Core.ObfuscatedSymbols.Method_TerrainSystem_GetCurrent, Type.EmptyTypes);
                _pTerrainCells = AccessTools.Property(tTerrain, Core.ObfuscatedSymbols.Prop_TerrainSystem_Cells);
            }
        }

        public static System.Collections.Generic.IEnumerable<MethodBase> TargetMethods()
        {
            var tBeh = AccessTools.TypeByName(Core.ObfuscatedSymbols.Type_ZXBehaviour);
            var fNode = tBeh != null
                ? tBeh.GetField(Core.ObfuscatedSymbols.Field_ZXBehaviour_PickFarmCell, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                : null;
            object node = fNode?.GetValue(null);
            if (node == null) yield break;

            var del = AccessTools.Property(node.GetType(), "OnExecute")?.GetValue(node) as Delegate;
            if (del?.Method != null) yield return del.Method;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __0, ref IARes __result)
        {
            if (!LockstepClock.IsDeterministicModeActive || __0 == null) return true;
            EnsureMeta();
            if (_mBDataOwner == null || _pBDataTargetPos == null || _pRefBuildingOwner == null ||
                _pRefEntity == null || _mGetParams == null || _pCollectRadius == null ||
                _mTerrainGetCurrent == null || _pTerrainCells == null)
            {
                return true;
            }

            var colonist = _mBDataOwner.Invoke(__0, null);
            if (colonist == null) return true;

            var ownerRef = _pRefBuildingOwner.GetValue(colonist);
            var building = ownerRef != null ? _pRefEntity.GetValue(ownerRef) as DXEntity : null;
            if (building == null)
            {
                _pBDataTargetPos.SetValue(__0, null);
                __result = IARes.Fail;
                return false;
            }

            object terrainSys = _mTerrainGetCurrent.Invoke(null, null);
            var cells = terrainSys != null ? _pTerrainCells.GetValue(terrainSys) as Array : null;
            object defParams = _mGetParams.Invoke(building, null);
            if (cells == null || defParams == null) return true;

            int radius = (int)_pCollectRadius.GetValue(defParams);
            System.Drawing.Rectangle buildingArea = building.CellArea;
            System.Drawing.Rectangle searchArea = buildingArea.Enlarge(radius);
            int xMin = Math.Max(0, searchArea.X);
            int xMax = Math.Min(DXWorldGrid.NCells - 1, searchArea.Right - 1);
            int yMin = Math.Max(0, searchArea.Y);
            int yMax = Math.Min(DXWorldGrid.NCells - 1, searchArea.Bottom - 1);

            var candidates = new System.Collections.Generic.List<System.Drawing.Point>();
            for (int x = xMin; x <= xMax; x++)
            {
                for (int y = yMin; y <= yMax; y++)
                {
                    if (buildingArea.Contains(x, y)) continue;
                    // ZXTerrainResourceType.Grass == 30
                    if (Convert.ToByte(cells.GetValue(x, y)) != 30) continue;
                    // 2048u == Structure mask (same exclusion check used by CFarmer)
                    if (DXWorldGrid.AnyEntityAtCell(x, y, 2048u)) continue;
                    candidates.Add(new System.Drawing.Point(x, y));
                }
            }

            if (candidates.Count == 0)
            {
                _pBDataTargetPos.SetValue(__0, null);
                __result = IARes.Fail;
                return false;
            }

            System.Drawing.Point chosen = candidates.RandomElement();
            _pBDataTargetPos.SetValue(__0, DXWorldGrid.PointFromCell_Center(chosen));
            __result = IARes.Success;
            return false;
        }
    }

    /// <summary>
    /// Isolates camera-gated visual VFX helpers (#=zg10wm6mM9hhx: footsteps/dust puffs, blood
    /// splatters, hit sparks, explosions, screen shake, bullet tracers), CShotEffect muzzle-flash
    /// visuals (and its one-time static DXProjectLevel asset load), and auxiliary DXProjectLevel.OnLoadData
    /// deserializations from the synced PRNG and entity-ID streams.
    /// </summary>
    [HarmonyPatch]
    public static class VisualVfxIsolationPatch
    {
        public static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            var vfxType = AccessTools.TypeByName(ObfuscatedSymbols.Type_VisualEffects);
            if (vfxType != null)
            {
                foreach (var m in AccessTools.GetDeclaredMethods(vfxType))
                {
                    if (m != null && !m.IsAbstract && !m.ContainsGenericParameters)
                        yield return m;
                }
            }

            // CShotEffect lazily deserializes a static DXProjectLevel once per process in #=zcv694jLlBMdF()
            // on first OnSceneAdded(), and allocates visual DXProjectObject_Sprite clips.
            var shotType = AccessTools.TypeByName("ZX.Components.CShotEffect");
            if (shotType != null)
            {
                foreach (var m in AccessTools.GetDeclaredMethods(shotType))
                {
                    if (m != null && !m.IsAbstract && !m.ContainsGenericParameters && !m.IsConstructor)
                        yield return m;
                }
            }

            var projLevelLoad = AccessTools.DeclaredMethod(typeof(DXProjectLevel), "OnLoadData");
            if (projLevelLoad != null)
                yield return projLevelLoad;

            // ZXMapEvent is allocated in #=z5Ns_eH8ENLF7HFU5mg== depending on local CameraArea.Contains(cell),
            // and calls DXGuid.New() inside its field initializer / OnPoolNew(). Isolate it from the
            // synced entity ID counter so camera divergence never shifts _syncedEntityIdCounter.
            var mapEventType = AccessTools.TypeByName("ZX.Systems.ZXMapEvent");
            if (mapEventType != null)
            {
                foreach (var c in AccessTools.GetDeclaredConstructors(mapEventType))
                    if (c != null) yield return c;
                var mPoolNew = AccessTools.Method(mapEventType, "OnPoolNew");
                if (mPoolNew != null) yield return mPoolNew;
            }

            var msgQueueType = AccessTools.TypeByName("ZX.GUI.OMessageQueue");
            if (msgQueueType != null)
            {
                foreach (var c in AccessTools.GetDeclaredConstructors(msgQueueType))
                    if (c != null) yield return c;
            }

            // Ambient cosmetic colonists (Worker_A / Worker_B) spawned by enabled Buildings do not
            // participate in combat or resource generation; isolate their IDs to the 0x8000... UI track.
            var buildingType = GameBridge.TypeBuilding;
            if (buildingType != null)
            {
                var mSpawnColonists = AccessTools.Method(buildingType, Core.ObfuscatedSymbols.Method_Building_SpawnColonists, Type.EmptyTypes);
                if (mSpawnColonists != null) yield return mSpawnColonists;
            }

            // CBird belongs to cosmetic 0x8000... Raven entities; isolate its flight/height random draws
            // into the local visual RNG stream even when loading or when Stage 5 LOD is disabled.
            var birdType = GameBridge.GameAssembly?.GetType("ZX.Components.CBird");
            if (birdType != null)
            {
                var mStartFlight = AccessTools.Method(birdType, Core.ObfuscatedSymbols.Method_CBird_StartFlight, Type.EmptyTypes);
                if (mStartFlight != null) yield return mStartFlight;
                var mRandomHeight = AccessTools.Method(birdType, Core.ObfuscatedSymbols.Method_CBird_GetRandomHeight, Type.EmptyTypes);
                if (mRandomHeight != null) yield return mRandomHeight;
            }

            // Doc 29 #21: Loop-phase jitter on atlas/sprite clips is purely cosmetic; route
            // DXRandom.Global draws inside OnSceneAdded / GetClip to the local render stream.
            var mAtlasClipSceneAdded = AccessTools.DeclaredMethod(typeof(DXComponentAtlasClip), "OnSceneAdded", Type.EmptyTypes);
            if (mAtlasClipSceneAdded != null) yield return mAtlasClipSceneAdded;

            var mProjSpriteGetClip = AccessTools.DeclaredMethod(typeof(DXProjectObject_Sprite), "GetClip", Type.EmptyTypes);
            if (mProjSpriteGetClip != null) yield return mProjSpriteGetClip;

            // M6: DXComponentClip.OnCreateSceneObject draws DXRandom.Global.Next(0, RandomStartingTime)
            // for purely visual clip phase jitter; isolate to the render RNG stream.
            var mCompClipCreateSceneObj = AccessTools.DeclaredMethod(typeof(DXComponentClip), "OnCreateSceneObject", new[] { typeof(DXObjectState) });
            if (mCompClipCreateSceneObj != null) yield return mCompClipCreateSceneObj;

            // M3: CResourceGenerator queues ZXComponentMessage floating resource text under
            // IsPixelAreaVisible via InvokeOnStartFrame; isolate both instance and static entrypoints.
            var msgCompType = GameBridge.GameAssembly?.GetType("ZX.Components.ZXComponentMessage")
                ?? AccessTools.TypeByName("ZX.Components.ZXComponentMessage");
            if (msgCompType != null)
            {
                foreach (var m in AccessTools.GetDeclaredMethods(msgCompType))
                {
                    if (m == null || m.IsAbstract || m.ContainsGenericParameters || m.IsSpecialName || m.ReturnType != typeof(void))
                        continue;
                    var ps = m.GetParameters();
                    if (!m.IsStatic && ((ps.Length == 1 && ps[0].ParameterType == typeof(string))
                        || (ps.Length == 2 && ps[0].ParameterType == typeof(string) && ps[1].ParameterType == typeof(float))))
                    {
                        yield return m;
                    }
                    else if (m.IsStatic && ps.Length == 3
                        && ps[0].ParameterType == typeof(DXEntity)
                        && ps[1].ParameterType == typeof(string)
                        && ps[2].ParameterType == typeof(float))
                    {
                        yield return m;
                    }
                }
            }

            // M6: Campaign Tactical CSwitchableLight.#=zcvt19_w=(bool) draws DXRandom.Global.Next(BlinkingInterval)
            // from both OnSceneAdded and EventOnUpdateSceneObject for non-synchronized light blink animations.
            // Filter !IsSpecialName so auto-property setters (set_PowerON/set_Syncronized/set_ShowTrap) are excluded.
            var swLightType = GameBridge.GameAssembly?.GetType("ZX.Components.CSwitchableLight")
                ?? AccessTools.TypeByName("ZX.Components.CSwitchableLight");
            if (swLightType != null)
            {
                foreach (var m in AccessTools.GetDeclaredMethods(swLightType))
                {
                    if (m == null || m.IsAbstract || m.ContainsGenericParameters || m.IsStatic || m.IsSpecialName || m.ReturnType != typeof(void))
                        continue;
                    var ps = m.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType == typeof(bool))
                        yield return m;
                }
            }
        }

        [HarmonyPrefix]
        public static void Prefix(out bool __state)
        {
            LockstepClock.EnterVisualVfxContext();
            __state = true;
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state)
                LockstepClock.ExitVisualVfxContext();
        }
    }

    /// <summary>
    /// M1: ZXCommand.#=zEJihvZ1Lcs9a evaluates 4 DXRandom.Global VFX argument draws inside the active
    /// CommandReplay RngScope (gated by local DXWorldGrid.VisibleCells) right before calling
    /// VisualEffects.#=zyruJg$0=. Rewind CommandReplay.DrawCounter back to 0 at Priority.High (before
    /// VisualVfxIsolationPatch enters InVisualVfxContext and before LocalPerfVisualEffectsPatch skips)
    /// so subsequent projectile/callback scopes see identical DrawCounter=0 across all peers.
    /// </summary>
    [HarmonyPatch]
    public static class CommandReplayVfxArgDrawRewindPatch
    {
        public static MethodBase TargetMethod()
        {
            var vfxType = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_VisualEffects)
                ?? AccessTools.TypeByName(ObfuscatedSymbols.Type_VisualEffects);
            if (vfxType == null) return null;
            foreach (var m in AccessTools.GetDeclaredMethods(vfxType))
            {
                if (m == null || !m.IsStatic || m.IsAbstract || m.ContainsGenericParameters || m.ReturnType != typeof(DXEntity))
                    continue;
                var ps = m.GetParameters();
                if (ps.Length == 6
                    && ps[0].ParameterType == typeof(DXEntityTemplate)
                    && ps[1].ParameterType == typeof(PointF)
                    && ps[2].ParameterType == typeof(SizeF)
                    && ps[3].ParameterType == typeof(float)
                    && ps[4].ParameterType == typeof(bool)
                    && ps[5].ParameterType == typeof(int))
                {
                    return m;
                }
            }
            return null;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.High)]
        public static void Prefix()
        {
            if (LockstepClock.IsDeterministicModeActive)
                LockstepClock.RewindCommandReplayVfxArgDrawsIfAtStart();
        }
    }

    /// <summary>
    /// Suppresses spawning purely cosmetic off-screen street colonists (Worker_A/Worker_B, 0x8000... IDs)
    /// when a Building lies well outside the local camera viewport during live gameplay.
    /// </summary>
    [HarmonyPatch]
    public static class CosmeticColonistSpawnThrottlePatch
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            var buildingType = GameBridge.TypeBuilding;
            if (buildingType != null)
            {
                var mSpawnColonists = AccessTools.Method(buildingType, Core.ObfuscatedSymbols.Method_Building_SpawnColonists, Type.EmptyTypes);
                if (mSpawnColonists != null) yield return mSpawnColonists;
            }
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        public static bool Prefix(DXEntity __instance)
        {
            if (LocalPreferencesStore.HideCosmeticColonists && !LockstepClock.LoadingLevel)
                return false;

            if (!LockstepClock.IsDeterministicModeActive
                || Testing.DeterministicReplayVerifier.IsRunning
                || LockstepClock.LoadingLevel
                || __instance == null)
                return true;

            var scene = DXScene.Current;
            if (scene == null) return true;
            RectangleF cam = scene.CameraArea;
            if (cam.IsEmpty) return true;

            RectangleF padded = RectangleF.Inflate(cam, 24f, 24f);
            Point cell = __instance.Cell;
            PointF scenePt = DXWorldGrid.ScenePointFromWorldCell(cell.X, cell.Y);
            return padded.Contains(scenePt);
        }
    }

    /// <summary>
    /// Propagates deterministic simulation context into deferred callbacks queued via
    /// DXPostMethodManager.Invoke (OnStartFrame, OnFinishFrame, OnSafeLogicAndDrawing,
    /// DXPhysicWorld.PostMethods) when scheduled from a simulation context, so that
    /// callbacks executed later during DXGame.OnRender (e.g. ZXEntity zombie spawns)
    /// stay on the synced RNG stream and synced DXGuid track.
    /// </summary>
    [HarmonyPatch(typeof(DXPostMethodManager), nameof(DXPostMethodManager.Invoke))]
    public static class PostMethodInvokeContextPatch
    {
        [ThreadStatic]
        private static bool _bypassWrapOnce;

        internal static void EnqueueWrappedOnSimThread(DXPostMethodManager manager, Action wrapped)
        {
            if (manager == null || wrapped == null) return;
            int main = LockstepClock.MainThreadId;
            bool onMain = main != 0 && Thread.CurrentThread.ManagedThreadId == main;
            var game = DXGame.Current;
            if (((DeterministicSandboxPatches.IsAsyncTickInFlight && !onMain) || DeterministicSandboxPatches.DeferPreTickPostMethods)
                && game != null)
            {
                if (object.ReferenceEquals(manager, game.PostMethods_OnStartFrame))
                {
                    DeterministicSandboxPatches.EnqueueDeferredAsyncPostMethod(
                        DeterministicSandboxPatches.DeferredPostQueueKind.StartFrame, wrapped);
                    return;
                }
                if (object.ReferenceEquals(manager, game.PostMethods_OnFinishFrame))
                {
                    DeterministicSandboxPatches.EnqueueDeferredAsyncPostMethod(
                        DeterministicSandboxPatches.DeferredPostQueueKind.FinishFrame, wrapped);
                    return;
                }
                if (object.ReferenceEquals(manager, game.PostMethods_OnSafeLogicAndDrawing))
                {
                    DeterministicSandboxPatches.EnqueueDeferredAsyncPostMethod(
                        DeterministicSandboxPatches.DeferredPostQueueKind.SafeLogicAndDrawing, wrapped);
                    return;
                }
            }

            _bypassWrapOnce = true;
            try
            {
                manager.Invoke(() => LockstepClock.RunInDeterministicContext(wrapped));
            }
            finally
            {
                _bypassWrapOnce = false;
            }
        }

        [HarmonyPrefix]
        public static bool Prefix(DXPostMethodManager __instance, ref Action method)
        {
            if (_bypassWrapOnce)
                return true;
            if (method == null || !LockstepClock.IsDeterministicModeActive)
                return true;
            if (LockstepClock.LoadingLevel || LockstepClock.InAudioContext || LockstepClock.InVisualVfxContext)
                return true;

            int main = LockstepClock.MainThreadId;
            bool onMain = main != 0 && Thread.CurrentThread.ManagedThreadId == main;
            bool isSimThread = LockstepClock.InDeterministicContext
                || LockstepClock.IsLogicWorkerActive()
                || LockstepClock.IsPhysicsThreadActive();
            if (!isSimThread)
                return true;

            Action orig = method;
            if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                System.Threading.Interlocked.Increment(ref DeterministicSandboxPatches.DiagPostWrapCalls);

            // Propagate the caller's entity RngScope (e.g. ZXEntity infection spawns, Locomotive smoke)
            // and Multi-Faction spawn/command ownership context (e.g. Build trap/wall overwrite, Train, Upgrade)
            // into deferred OnStartFrame/OnFinishFrame callbacks so they never pollute shared _syncedSceneRandom
            // or lose creator ownership.
            Action wrapped = orig;
            bool hasScope = LockstepClock.TryCaptureCurrentRngScopeForCallback(out ulong capturedScopeId);
            ulong capturedSpawnerBucket = LockstepClock.CurrentSpawnerGuidBucket;
            bool trackSpawnOwner = Sync.CoopSessionManager.IsMultiFactionActive || Sync.CoopSessionManager.IsArchonStickyOwnerSyncActive;
            byte capturedSpawnOwner = trackSpawnOwner ? Patches.FactionSpawnContext.ActiveSpawningOwner : (byte)0;
            byte capturedCmdPlayer = trackSpawnOwner ? Commands.CommandExecutor.ActiveCommandPlayerId : (byte)0;
            byte capturedInfectionOrigin = Sync.CoopSessionManager.IsMultiFactionActive ? Patches.FactionSpawnContext.ActiveInfectionOriginOwner : (byte)0;
            if (hasScope || capturedSpawnerBucket != 0UL || capturedSpawnOwner != 0 || capturedCmdPlayer != 0 || capturedInfectionOrigin != 0)
            {
                wrapped = () =>
                {
                    byte prevSpawnOwner = Patches.FactionSpawnContext.ActiveSpawningOwner;
                    byte prevCmdPlayer = Commands.CommandExecutor.ActiveCommandPlayerId;
                    byte prevInfectionOrigin = Patches.FactionSpawnContext.ActiveInfectionOriginOwner;
                    if (capturedSpawnOwner != 0 && prevSpawnOwner == 0)
                        Patches.FactionSpawnContext.ActiveSpawningOwner = capturedSpawnOwner;
                    if (capturedCmdPlayer != 0 && prevCmdPlayer == 0)
                        Commands.CommandExecutor.ActiveCommandPlayerId = capturedCmdPlayer;
                    if (capturedInfectionOrigin != 0 && prevInfectionOrigin == 0)
                        Patches.FactionSpawnContext.ActiveInfectionOriginOwner = capturedInfectionOrigin;
                    if (hasScope)
                        LockstepClock.PushRngScope(capturedScopeId, LockstepClock.RngDomainTag.PostCallback);
                    if (capturedSpawnerBucket != 0UL)
                        LockstepClock.PushSpawnerGuidBucket(capturedSpawnerBucket);
                    try { orig(); }
                    finally
                    {
                        if (capturedSpawnerBucket != 0UL)
                            LockstepClock.PopSpawnerGuidScope();
                        if (hasScope)
                            LockstepClock.PopRngScope();
                        if (capturedInfectionOrigin != 0 && prevInfectionOrigin == 0)
                            Patches.FactionSpawnContext.ActiveInfectionOriginOwner = prevInfectionOrigin;
                        if (capturedSpawnOwner != 0 && prevSpawnOwner == 0)
                            Patches.FactionSpawnContext.ActiveSpawningOwner = prevSpawnOwner;
                        if (capturedCmdPlayer != 0 && prevCmdPlayer == 0)
                            Commands.CommandExecutor.ActiveCommandPlayerId = prevCmdPlayer;
                    }
                };
            }

            // Inside Zone-0 4-Color parallel workers, defer DXPostMethodManager.Invoke (including
            // OnStartFrame, OnFinishFrame, OnSafeLogicAndDrawing, and DXPhysicWorld.PostMethods) into
            // the active Super-Tile's OrderKey op buffer so callbacks never enqueue in thread-arrival order.
            if (Zone0FourColorParallelExecutor.IsInZone0Worker)
            {
                Zone0FourColorParallelExecutor.RecordDeferredPostMethod(__instance, wrapped);
                return false;
            }

            // When _TaskLogic runs concurrently with RenderFrame(), defer OnStartFrame/OnFinishFrame/
            // OnSafeLogicAndDrawing callbacks enqueued from the worker thread into their per-queue lists
            // until WaitForGameLogic finishes so render timing can never change which tick executes a
            // simulation callback AND pre-tick FlushDueTurnCommands callbacks preserve strict FIFO order.
            var game = DXGame.Current;
            if (((DeterministicSandboxPatches.IsAsyncTickInFlight && !onMain) || DeterministicSandboxPatches.DeferPreTickPostMethods)
                && game != null)
            {
                if (object.ReferenceEquals(__instance, game.PostMethods_OnStartFrame))
                {
                    DeterministicSandboxPatches.EnqueueDeferredAsyncPostMethod(
                        DeterministicSandboxPatches.DeferredPostQueueKind.StartFrame, wrapped);
                    return false;
                }
                if (object.ReferenceEquals(__instance, game.PostMethods_OnFinishFrame))
                {
                    DeterministicSandboxPatches.EnqueueDeferredAsyncPostMethod(
                        DeterministicSandboxPatches.DeferredPostQueueKind.FinishFrame, wrapped);
                    return false;
                }
                if (object.ReferenceEquals(__instance, game.PostMethods_OnSafeLogicAndDrawing))
                {
                    DeterministicSandboxPatches.EnqueueDeferredAsyncPostMethod(
                        DeterministicSandboxPatches.DeferredPostQueueKind.SafeLogicAndDrawing, wrapped);
                    return false;
                }
            }

            method = () => LockstepClock.RunInDeterministicContext(wrapped);
            return true;
        }
    }

    internal static class DXComponentDeferredAttachTracker
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DXComponent, object> _skipped =
            new System.Runtime.CompilerServices.ConditionalWeakTable<DXComponent, object>();
        private static readonly object _marker = new object();
        private static readonly object _sync = new object();

        internal static void MarkSkipped(DXComponent comp)
        {
            if (comp == null) return;
            lock (_sync)
            {
                _skipped.Remove(comp);
                _skipped.Add(comp, _marker);
            }
        }

        internal static void ClearSkipped(DXComponent comp)
        {
            if (comp == null) return;
            lock (_sync) { _skipped.Remove(comp); }
        }

        internal static bool ConsumeSkipped(DXComponent comp)
        {
            if (comp == null) return false;
            lock (_sync) { return _skipped.Remove(comp); }
        }
    }

    /// <summary>
    /// Guards DXComponent.&lt;set_Entity&gt;b__40_1 (queued via InvokeOnStartFrame when a component is
    /// added to an in-scene entity) against NullReferenceException or stale _ComponentsPerType
    /// registration when the component was already detached or its entity left the scene/disposed
    /// before PostMethods_OnStartFrame drained.
    /// </summary>
    [HarmonyPatch]
    public static class DXComponentSetEntityAttachGuardPatch
    {
        private static MethodBase TargetMethod() => GameBridge.MethodDXComponentSetEntityAttachLambda;

        [HarmonyPrefix]
        public static bool Prefix(DXComponent __instance)
        {
            if (__instance == null) return false;
            DXEntity ent = __instance.Entity;
            if (ent == null)
                return false;

            DXObject sceneObj = ent.SceneObject;
            var comps = ent.Components;
            if (ent.Disposed || sceneObj == null || sceneObj.Scene == null || comps == null || !comps.Contains(__instance))
            {
                DXComponentDeferredAttachTracker.MarkSkipped(__instance);
                return false;
            }

            DXComponentDeferredAttachTracker.ClearSkipped(__instance);
            return true;
        }
    }

    /// <summary>
    /// Guards DXComponent.&lt;set_Entity&gt;b__40_0 (queued via InvokeOnStartFrame when a component is
    /// removed from an in-scene entity) against unpaired OnSceneRemoved() calls or NullReferenceException
    /// when Entity / Entity.SceneObject became null before PostMethods_OnStartFrame drained.
    /// </summary>
    [HarmonyPatch]
    public static class DXComponentSetEntityDetachGuardPatch
    {
        private static MethodBase TargetMethod() => GameBridge.MethodDXComponentSetEntityDetachLambda;

        [HarmonyPrefix]
        public static bool Prefix(DXComponent __instance)
        {
            if (__instance == null) return false;
            DXEntity ent = __instance.Entity;
            bool stillAttached = ent != null && ent.Components != null && ent.Components.Contains(__instance);
            if (DXComponentDeferredAttachTracker.ConsumeSkipped(__instance))
            {
                if (!stillAttached)
                    GameBridge.ClearComponentEntityFieldOnly(__instance);
                return false;
            }

            if (ent == null || ent.SceneObject == null)
            {
                if (!stillAttached)
                    GameBridge.ClearComponentDetachedSafely(__instance);
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Prevents DXGame.OnRender / FinishFrame from draining PostMethods_OnFinishFrame (or
    /// StartFrame/SafeLogic) on the main thread while an async _TaskLogic tick is in flight,
    /// e.g. callbacks queued synchronously by FlushDueTurnCommands just prior to launching _TaskLogic.
    /// WaitForGameLogic_Postfix drains all three queues deterministically once the worker completes.
    /// </summary>
    [HarmonyPatch(typeof(DXPostMethodManager), nameof(DXPostMethodManager.ExecuteAll))]
    public static class PostMethodExecuteAsyncGuardPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXPostMethodManager __instance)
        {
            if (!DeterministicSandboxPatches.IsAsyncTickInFlight)
                return true;

            var game = DXGame.Current;
            if (game != null && (object.ReferenceEquals(__instance, game.PostMethods_OnStartFrame)
                || object.ReferenceEquals(__instance, game.PostMethods_OnFinishFrame)
                || object.ReferenceEquals(__instance, game.PostMethods_OnSafeLogicAndDrawing)))
            {
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Marks LoadingLevel = true right when ZXGame.LoadGameAndEnter begins loading a .zxsav file,
    /// allowing menu Co-op sessions to defer LoadingLevel until an actual save load occurs (so
    /// New Survival map generation creates normal tracked entity IDs rather than 0x8000... UI IDs).
    /// </summary>
    [HarmonyPatch]
    public static class LoadGameLoadingFlagPatch
    {
        private static MethodBase TargetMethod() =>
            AccessTools.Method(GameBridge.TypeZXGame, ObfuscatedSymbols.Method_ZXGame_LoadGameAndEnter, new[] { typeof(string) });

        [HarmonyPrefix]
        public static void Prefix()
        {
            if (LockstepClock.IsDeterministicModeActive)
                LockstepClock.LoadingLevel = true;
        }
    }

    /// <summary>
    /// Isolates CSprite.#=zykGuoNdyOv10tsMpy8FzNkE=() (physics-push animation/movement mode sync)
    /// from render-time UpdateSceneObjectParallel, which only runs for entities inside the local
    /// camera viewport when their sprite atlas frame advances. Instead, we run it deterministically
    /// once per physics step for all entities with CanBePulled == true.
    /// </summary>
    [HarmonyPatch]
    public static class CSpritePullIsolationPatch
    {
        private static Type _cspriteType;
        private static int _cspriteTypeId;
        private static MethodInfo _pullMethod;
        private static MethodInfo _isPulledGetter;
        private static PropertyInfo _paramsProp;
        private static PropertyInfo _canBePulledProp;
        private static Action<object> _fastPull;
        private static Func<object, bool> _fastIsPulled;
        private static bool _fastCompiled;
        private static readonly HashSet<DXEntity> _activePullEntities = new HashSet<DXEntity>();
        private static DXLevel _lastColdScanLevel;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<RuntimeTypeHandle, bool> _canPullByTypeHandle =
            new System.Collections.Concurrent.ConcurrentDictionary<RuntimeTypeHandle, bool>();
        private static readonly object _canPullMetaLock = new object();

        private static MethodBase TargetMethod()
        {
            _cspriteType = AccessTools.TypeByName("ZX.Components.CSprite");
            if (_cspriteType == null) return null;
            _cspriteTypeId = DXComponent.GetIDFromType(_cspriteType);
            _paramsProp = AccessTools.Property(_cspriteType, "Params");
            _pullMethod = AccessTools.Method(_cspriteType, ObfuscatedSymbols.Method_CSprite_CheckPulled);
            _isPulledGetter = AccessTools.Property(_cspriteType, "IsPulled")?.GetGetMethod(true);
            return _pullMethod;
        }

        private static void EnsureFastDelegates()
        {
            if (_fastCompiled) return;
            _fastCompiled = true;
            try
            {
                if (_cspriteType == null || _pullMethod == null || _isPulledGetter == null) return;

                var dmPull = new DynamicMethod("TABCoop_FastSpritePull", typeof(void), new[] { typeof(object) },
                    typeof(CSpritePullIsolationPatch).Module, skipVisibility: true);
                var ilP = dmPull.GetILGenerator();
                ilP.Emit(OpCodes.Ldarg_0);
                ilP.Emit(OpCodes.Castclass, _cspriteType);
                ilP.Emit(OpCodes.Callvirt, _pullMethod);
                ilP.Emit(OpCodes.Ret);
                _fastPull = (Action<object>)dmPull.CreateDelegate(typeof(Action<object>));

                var dmIs = new DynamicMethod("TABCoop_FastSpriteIsPulled", typeof(bool), new[] { typeof(object) },
                    typeof(CSpritePullIsolationPatch).Module, skipVisibility: true);
                var ilI = dmIs.GetILGenerator();
                ilI.Emit(OpCodes.Ldarg_0);
                ilI.Emit(OpCodes.Castclass, _cspriteType);
                ilI.Emit(OpCodes.Callvirt, _isPulledGetter);
                ilI.Emit(OpCodes.Ret);
                _fastIsPulled = (Func<object, bool>)dmIs.CreateDelegate(typeof(Func<object, bool>));

                ModLogger.Info("[Perf] Compiled DynamicMethods TABCoop_FastSpritePull / IsPulled.");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[Perf] FastSpritePull compile failed (falling back to reflection): {ex.Message}");
                _fastPull = null;
                _fastIsPulled = null;
            }
        }

        internal static bool TryBeginMergedPullCollection(out bool coldScan, out HashSet<DXEntity> activeSet)
        {
            coldScan = false;
            activeSet = null;
            if (_pullMethod == null || _cspriteType == null)
                return false;

            EnsureFastDelegates();
            var curLevel = DXLevel.Current;
            coldScan = !object.ReferenceEquals(_lastColdScanLevel, curLevel);
            if (coldScan)
                _activePullEntities.Clear();
            else if (_activePullEntities.Count > 0)
                _activePullEntities.RemoveWhere(ent => ent == null || ent.Disposed);

            activeSet = _activePullEntities;
            return true;
        }

        internal static bool TryPreparePullCandidate(DXEntity e, out object csprite)
        {
            csprite = null;
            if (e == null) return false;
            RuntimeTypeHandle handle = e.GetType().TypeHandle;
            if (_canPullByTypeHandle.TryGetValue(handle, out bool knownCanPull))
            {
                if (!knownCanPull) return false;
                csprite = e.GetComponent(_cspriteTypeId);
                return csprite != null;
            }

            csprite = e.GetComponent(_cspriteTypeId);
            if (csprite == null)
            {
                _canPullByTypeHandle.TryAdd(handle, false);
                return false;
            }

            lock (_canPullMetaLock)
            {
                if (_canPullByTypeHandle.TryGetValue(handle, out knownCanPull))
                    return knownCanPull;
                var p = _paramsProp?.GetValue(csprite);
                if (p == null) return false;
                if (_canBePulledProp == null)
                    _canBePulledProp = AccessTools.Property(p.GetType(), "CanBePulled");
                knownCanPull = (bool)(_canBePulledProp?.GetValue(p) ?? false);
                _canPullByTypeHandle.TryAdd(handle, knownCanPull);
                return knownCanPull;
            }
        }

        [HarmonyPrefix]
        public static bool Prefix()
        {
            return !LockstepClock.IsDeterministicModeActive || LockstepClock.AllowCSpritePullUpdate;
        }

        public static void RunDeterministicPullUpdates(DXGame game)
        {
            if (_pullMethod == null || _cspriteType == null)
                return;

            EnsureFastDelegates();
            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive;
            long t0 = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            int calls = 0;

            var curLevel = DXLevel.Current;
            LockstepClock.AllowCSpritePullUpdate = true;
            try
            {
                if (LockstepClock.TryConsumeMergedPullCandidates(out var mergedQueues, out int workerCount))
                {
                    _lastColdScanLevel = curLevel;
                    for (int w = 0; w < workerCount; w++)
                    {
                        var q = mergedQueues[w];
                        for (int i = 0; i < q.Count; i++)
                        {
                            var cand = q[i];
                            if (cand.Ent == null || cand.Ent.Disposed || cand.CSprite == null) continue;

                            if (_fastPull != null)
                                _fastPull(cand.CSprite);
                            else
                                _pullMethod.Invoke(cand.CSprite, null);

                            bool nowPulled = _fastIsPulled != null
                                ? _fastIsPulled(cand.CSprite)
                                : (_isPulledGetter != null && (bool)_isPulledGetter.Invoke(cand.CSprite, null));
                            if (nowPulled)
                                _activePullEntities.Add(cand.Ent);
                            else
                                _activePullEntities.Remove(cand.Ent);

                            calls++;
                        }
                        q.Clear();
                    }
                    return;
                }

                var bodies = DXPhysicWorld.Bodies;
                if (bodies == null) return;

                bool coldScan = !object.ReferenceEquals(_lastColdScanLevel, curLevel);
                if (coldScan)
                {
                    _lastColdScanLevel = curLevel;
                    _activePullEntities.Clear();
                }
                else if (_activePullEntities.Count > 0)
                {
                    _activePullEntities.RemoveWhere(ent => ent == null || ent.Disposed);
                }

                int bodyCount = bodies.Count;
                for (int i = 0; i < bodyCount; i++)
                {
                    var body = bodies[i];
                    var e = body?.GameEntity;
                    if (e == null || e.Disposed || e.PhysicalType == DXBodyType.Static)
                        continue;

                    if (!coldScan)
                    {
                        var v = body.Velocity;
                        if (v.X * v.X + v.Y * v.Y <= 0.04f && !_activePullEntities.Contains(e))
                            continue;
                    }

                    if (!TryPreparePullCandidate(e, out object csprite))
                        continue;

                    if (_fastPull != null)
                        _fastPull(csprite);
                    else
                        _pullMethod.Invoke(csprite, null);

                    bool nowPulled = _fastIsPulled != null
                        ? _fastIsPulled(csprite)
                        : (_isPulledGetter != null && (bool)_isPulledGetter.Invoke(csprite, null));
                    if (nowPulled)
                        _activePullEntities.Add(e);
                    else
                        _activePullEntities.Remove(e);

                    calls++;
                }
            }
            finally
            {
                LockstepClock.AllowCSpritePullUpdate = false;
                if (samplePerf)
                {
                    DeterministicSandboxPatches.DiagTickPullSyncTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                    DeterministicSandboxPatches.DiagTickPullSyncCalls += calls;
                }
            }
        }
    }

    /// <summary>
    /// Prevents DXGame._TaskGameTime background thread from mutating DXGame._GameTime and
    /// DXGame.GameTimeInt asynchronously while deterministic mode is active. Since .NET JIT
    /// inlines DXGame.get_GameTimeInt() across assemblies, freezing the backing field itself
    /// ensures CMovable, CSprite, and ZXEntity read identical tick timestamps across peers.
    /// </summary>
    [HarmonyPatch(typeof(DXGame), nameof(DXGame.GameTime), MethodType.Setter)]
    public static class GameTimeIsolationPatch
    {
        [HarmonyPrefix]
        public static bool Prefix()
        {
            if (!LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel)
                return true;
            return LockstepClock.AllowRawGameTimeSet;
        }
    }

    /// <summary>
    /// Allows explicit engine clock resets via DXGame.SetGameTime(double) — e.g. when starting a
    /// New Survival or Custom Map after returning from a previous match — so GameTime/IAIterationInt
    /// do not inherit the previous match's colony days while GameTimeIsolationPatch is active.
    /// </summary>
    [HarmonyPatch(typeof(DXGame), nameof(DXGame.SetGameTime), new[] { typeof(double) })]
    public static class GameSetGameTimePatch
    {
        [HarmonyPrefix]
        public static void Prefix(out bool __state)
        {
            __state = LockstepClock.AllowRawGameTimeSet;
            LockstepClock.AllowRawGameTimeSet = true;
        }

        [HarmonyPostfix]
        public static void Postfix(double gameTime, bool __state)
        {
            LockstepClock.AllowRawGameTimeSet = __state;
            if (LockstepClock.IsDeterministicModeActive)
            {
                DXGame.LastGameTimeIAUpdate = gameTime;
                DXPhysicWorld.LastGameTimeUpdatePhysics = gameTime;
            }
        }
    }

    /// <summary>
    /// Recreates the native Chipmunk2D cpSpace inside DXPhysicWorld.Clear() when deterministic mode
    /// is active. DXPhysicWorld.Init() normally runs only once per process, so cpSpace->shapeIDCounter,
    /// cpBBTree leaf/node pools, and cached arbiters carry across reloads/Auto-resync and alter
    /// cpBBTree query traversal and Gauss-Seidel arbiter ordering between Host and Client.
    /// Also disposes the previous native cpSpace and clears DXEntityPool alongside DXPool so pooled
    /// Units (Zombies/Soldiers) never leak un-reset CMovable/CSprite transient fields across reloads.
    /// </summary>
    [HarmonyPatch(typeof(DXPhysicWorld), nameof(DXPhysicWorld.Clear))]
    public static class DXPhysicWorldClearPatch
    {
        [HarmonyPostfix]
        public static void Postfix()
        {
            if (!DXPhysicWorld.Initialized)
                return;
            if (!LockstepClock.IsDeterministicModeActive)
            {
                if (DeterministicPhysics.DeterministicPhysicsWorld.IsSyntheticSpaceHandle(DXPhysicWorld.Handle))
                    DeterministicPhysics.DeterministicPhysicsWorld.RestoreNativeSpaceAfterClear();
                return;
            }

            lock (DXPhysicWorld.Sync)
            {
                bool wasSynthetic = DeterministicPhysics.DeterministicPhysicsWorld.IsSyntheticSpaceHandle(DXPhysicWorld.Handle);
                long prevIdCnt = (!wasSynthetic && DXPhysicWorld.Handle != IntPtr.Zero)
                    ? System.Runtime.InteropServices.Marshal.ReadInt64(DXPhysicWorld.Handle, 0x58)
                    : -1;
                if (wasSynthetic)
                    DeterministicPhysics.DeterministicPhysicsWorld.ResetOnClear();
                DXPhysicWorld.Init(10);
                DXPhysicWorld.Iteration = 0u;
                DXPhysicWorld.NUpdates = 0u;
                DXPhysicWorld.TimeLastBodyPosition = 0.0;
                DXPhysicWorld.TimeBodyPosition = 0.0;
                DXPhysicWorld.FactorTimeForInterpolation = 0.0;
                try
                {
                    if (DXProject.Current != null)
                        DXEntityPool.Clear();
                }
                catch { }
                DXPool.Clear();
                LockstepClock.SyncedDynamicBodyCount = 0;
                LockstepClock.SyncedModifiedBodyCount = 0;
                AdaptivePhysicsStepPatch.Reset();
                ModLogger.Info($"[LockstepClock] DXPhysicWorld.Clear -> reset cpSpace, DXEntityPool, and DXPool (prevPhysIdCnt={prevIdCnt}, newSpace=0x{DXPhysicWorld.Handle.ToInt64():X}).");
            }
        }
    }

    /// <summary>
    /// Ensures ZXGame.#=zFi4bPug=() (ResetWorldState, invoked immediately before ReadSaveFile &amp; InitLevel
    /// on both fresh loads and in-level reloads) releases all mod entity caches BEFORE GC.Collect(waitForFinalizers:true)
    /// and zeroes DXGame's clock + pools/PostMethods right AFTER finalizers complete so SharpSerializer
    /// property setters (e.g. CMovable.set_TargetPosition) always observe GameTimeInt == 0 identically to MainMenu load.
    /// </summary>
    [HarmonyPatch]
    public static class ZXGameResetWorldStatePatch
    {
        public static MethodBase TargetMethod()
        {
            return Core.GameBridge.TypeZXGame != null
                ? AccessTools.Method(Core.GameBridge.TypeZXGame, Core.ObfuscatedSymbols.Method_ZXGame_ResetWorldState, Type.EmptyTypes)
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix()
        {
            if (!LockstepClock.IsDeterministicModeActive)
                return;
            LockstepClock.InvalidateAllStage4Caches();
        }

        [HarmonyPostfix]
        public static void Postfix()
        {
            if (!LockstepClock.IsDeterministicModeActive)
                return;
            try
            {
                lock (DXPhysicWorld.Sync)
                {
                    AccessTools.Field(typeof(DXPhysicWorld), "PostMethods")?.GetValue(null)
                        ?.GetType().GetMethod("Clear", Type.EmptyTypes)
                        ?.Invoke(AccessTools.Field(typeof(DXPhysicWorld), "PostMethods")?.GetValue(null), null);
                }
            }
            catch { }
            try
            {
                if (DXProject.Current != null)
                    DXEntityPool.Clear();
                DXPool.Clear();
            }
            catch { }
            LockstepClock.ZeroGameClockForWorldReset(DXGame.Current);
        }
    }

    /// <summary>
    /// Stage 4D-1: Opt-in deterministic Chipmunk2D solver iteration reduction (TABCOOP_ADAPTIVE_PHYS_ITER=1)
    /// driven strictly by SyncedDynamicBodyCount from the prior completed physics step.
    /// </summary>
    [HarmonyPatch(typeof(DXPhysicWorld), nameof(DXPhysicWorld.Step))]
    public static class AdaptivePhysicsStepPatch
    {
        private const int ExtremeBodyThresholdEnter = 11500;
        private const int ExtremeBodyThresholdExit = 9600;
        private const int HighBodyThresholdEnter = 8000;
        private const int HighBodyThresholdExit = 6600;
        private const int MedBodyThresholdEnter = 5000;
        private const int MedBodyThresholdExit = 4000;
        private const int HostRequestCooldownTicks = 30;

        private static IntPtr _lastSpaceHandle = IntPtr.Zero;
        private static volatile int _syncedTargetIterations = 10;
        private static int _lastHostRequestedIterations = 10;
        private static int _lastHostRequestSimTick = -1000;
        private static int _warmupPhysSteps = 2;
        internal static int CurrentIterations { get; private set; } = 10;

        internal static void Reset()
        {
            _lastSpaceHandle = IntPtr.Zero;
            CurrentIterations = 10;
            _syncedTargetIterations = 10;
            _lastHostRequestedIterations = 10;
            _lastHostRequestSimTick = -1000;
            _warmupPhysSteps = 2;
        }

        internal static void ApplySyncedIterationsFromCommand(byte targetIter, int simTick)
        {
            if (targetIter != 4 && targetIter != 6 && targetIter != 7 && targetIter != 10)
                return;
            _syncedTargetIterations = targetIter;
            _lastHostRequestedIterations = targetIter;
            ModLogger.Info($"[AdaptivePhys] Lockstep synced target iterations -> {targetIter} at Tick={simTick}.");
        }

        [HarmonyPrefix]
        public static void Prefix()
        {
            IntPtr h = DXPhysicWorld.Handle;
            if (h == IntPtr.Zero || DeterministicPhysics.DeterministicPhysicsWorld.IsSyntheticSpaceHandle(h)) return;

            if (_lastSpaceHandle != h)
            {
                _lastSpaceHandle = h;
                CurrentIterations = 10;
                _warmupPhysSteps = 2;
            }

            bool inCoop = Sync.CoopSessionManager.IsInSyncedLevel;
            bool allowAdaptive = inCoop
                ? Sync.CoopSessionManager.SyncedAdaptivePhysicsIterations
                : Testing.TestHarnessConfig.AdaptivePhysicsIterations;
            if (!LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel || !allowAdaptive)
            {
                if (CurrentIterations != 10 && LockstepClock.NativePhysicsDirectAccessor.TrySetSpaceIterations(h, 10))
                    CurrentIterations = 10;
                return;
            }

            if (ZombieSimulationLodManager.EffectiveDormancyEnabled
                && LockstepClock.SyncedDynamicBodyCount >= MedBodyThresholdEnter
                && (_warmupPhysSteps > 0 || ZombieSimulationLodManager.LastTickTotalZombieCount <= 0))
            {
                if (_warmupPhysSteps > 0) _warmupPhysSteps--;
                return;
            }
            _warmupPhysSteps = 0;

            int awakeDyn = Math.Max(0, LockstepClock.SyncedDynamicBodyCount - ZombieSimulationLodManager.LastTickDormantZombieCount);
            int dyn = Math.Max(awakeDyn, LockstepClock.SyncedModifiedBodyCount);
            int basis = inCoop ? _syncedTargetIterations : CurrentIterations;
            bool isHostInCoop = inCoop && Sync.CoopSessionManager.Transport != null && Sync.CoopSessionManager.Transport.IsHost;
            bool hostHeavyPhysLoad = isHostInCoop && DeterministicSandboxPatches.DiagAvgPhysicsMs >= 26.0 && dyn >= 7500;
            bool hostHoldHeavyPhys = isHostInCoop && DeterministicSandboxPatches.DiagAvgPhysicsMs >= 18.0 && dyn >= 6800;
            int desired = basis;
            if (basis == 10)
            {
                if (dyn >= ExtremeBodyThresholdEnter || hostHeavyPhysLoad) desired = 4;
                else if (dyn >= HighBodyThresholdEnter) desired = 6;
                else if (dyn >= MedBodyThresholdEnter) desired = 7;
            }
            else if (basis == 7)
            {
                if (dyn >= ExtremeBodyThresholdEnter || hostHeavyPhysLoad) desired = 4;
                else if (dyn >= HighBodyThresholdEnter) desired = 6;
                else if (dyn < MedBodyThresholdExit) desired = 10;
            }
            else if (basis == 6)
            {
                if (dyn >= ExtremeBodyThresholdEnter || hostHeavyPhysLoad) desired = 4;
                else if (dyn < MedBodyThresholdExit) desired = 10;
                else if (dyn < HighBodyThresholdExit) desired = 7;
            }
            else
            {
                if (hostHoldHeavyPhys) desired = 4;
                else if (dyn < MedBodyThresholdExit) desired = 10;
                else if (dyn < HighBodyThresholdExit) desired = 7;
                else if (dyn < ExtremeBodyThresholdExit) desired = 6;
            }

            int applyTarget;
            if (inCoop)
            {
                // Host-authoritative lockstep switch: never switch locally on different ticks if peers differ by 1 body!
                if (Sync.CoopSessionManager.Transport != null
                    && Sync.CoopSessionManager.Transport.IsHost
                    && desired != _syncedTargetIterations
                    && (desired != _lastHostRequestedIterations || LockstepClock.CurrentSimTick - _lastHostRequestSimTick >= HostRequestCooldownTicks))
                {
                    _lastHostRequestedIterations = desired;
                    _lastHostRequestSimTick = LockstepClock.CurrentSimTick;
                    Sync.CoopSessionManager.DispatchHostPhysicsIterationsSync((byte)desired);
                }
                applyTarget = _syncedTargetIterations;
            }
            else
            {
                applyTarget = desired;
            }

            if (applyTarget != CurrentIterations && LockstepClock.NativePhysicsDirectAccessor.TrySetSpaceIterations(h, applyTarget))
            {
                ModLogger.Info($"[AdaptivePhys] cpSpace iterations {CurrentIterations} -> {applyTarget} (effDyn={dyn}, awakeDyn={awakeDyn}, modDyn={LockstepClock.SyncedModifiedBodyCount}, totalDyn={LockstepClock.SyncedDynamicBodyCount}, tick={LockstepClock.CurrentSimTick}).");
                CurrentIterations = applyTarget;
            }
        }
    }

    /// <summary>
    /// Ensures pooled DXEntity instances (such as Proyectile) acquire a fresh deterministic
    /// DXGuid.New() on pool reuse just like newly constructed instances, eliminating
    /// render-frame pool hit/miss divergence across reloads and differing client framerates.
    /// </summary>
    [HarmonyPatch(typeof(DXEntity), nameof(DXEntity.OnPoolNew))]
    public static class DXEntityOnPoolNewPatch
    {
        private static bool _animAccessorInit;
        private static Func<DXObject, DXAnimation> _getRawAnimation;

        private static Func<DXObject, DXAnimation> GetRawAnimationAccessor()
        {
            if (_animAccessorInit) return _getRawAnimation;
            _animAccessorInit = true;
            try
            {
                var fAnim = typeof(DXObject).GetField("_Animation", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                if (fAnim != null && fAnim.FieldType == typeof(DXAnimation))
                {
                    var dm = new DynamicMethod(
                        "TABCoop_GetRawDXObjectAnimation",
                        typeof(DXAnimation),
                        new[] { typeof(DXObject) },
                        typeof(DXEntityOnPoolNewPatch).Module,
                        skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fAnim);
                    il.Emit(OpCodes.Ret);
                    _getRawAnimation = (Func<DXObject, DXAnimation>)dm.CreateDelegate(typeof(Func<DXObject, DXAnimation>));
                }
            }
            catch { }
            return _getRawAnimation;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, byte> _entityGuidKindCache =
            new System.Collections.Concurrent.ConcurrentDictionary<Type, byte>();

        // 0 = normal synced entity, 1 = projectile/explosion/fire synced transient (0x4000...), 2 = transient visual/ambient (0x8000... in synced level)
        internal static byte ClassifyEntityGuidKind(DXEntity ent)
        {
            if (ent == null) return 0;
            Type t = ent.GetType();
            if (_entityGuidKindCache.TryGetValue(t, out byte cached))
                return cached;

            string name = t.Name ?? string.Empty;
            byte kind = 0;
            if (t == typeof(DXEntity)
                || string.Equals(name, "Raven", StringComparison.Ordinal)
                || string.Equals(name, "Rat", StringComparison.Ordinal)
                || Core.GameBridge.IsColonistType(t))
            {
                kind = 2;
            }
            else if (string.Equals(name, "ZXExplosion", StringComparison.Ordinal)
                || string.Equals(name, "Fire", StringComparison.Ordinal)
                || name.IndexOf("Proyectile", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Projectile", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                kind = 1;
            }
            _entityGuidKindCache[t] = kind;
            return kind;
        }

        [HarmonyPrefix]
        public static void Prefix(DXEntity __instance, out byte __state)
        {
            __state = 0;
            if (__instance != null)
            {
                // Reset SceneObject visual state left behind by corpse fade-out animations (Opacity=0,
                // Saturation=0.5, Contrast=0.5, or Visible=false) before the pooled entity re-enters Scene.
                var so = __instance.SceneObject;
                if (so != null)
                {
                    var getAnim = GetRawAnimationAccessor();
                    var anim = getAnim != null ? getAnim(so) : null;
                    anim?.Clear();
                    so.Visible = true;
                    so.Opacity = 1f;
                    so.Brightness = 1f;
                    so.Contrast = 1f;
                    so.Saturation = 1f;
                }

                if (LockstepClock.IsDeterministicModeActive)
                {
                    __instance.ID = 0L;
                    byte kind = ClassifyEntityGuidKind(__instance);
                    if (kind != 1)
                    {
                        // Doc 29 #35: Clear any leftover death-animation height or lift before pool reuse
                        // (preserve kind == 1 Proyectile which initializes H = 0.5f in OnDisposedFromPool).
                        __instance.H = 0f;
                        __instance.LastH = 0f;
                        SpriteDeathLiftIsolationPatch.ClearDeathLift(__instance);
                    }
                    StaticEntityDisposeGridSyncPatch.ClearPreClearedFlag(__instance);
                    if (kind == 1)
                    {
                        LockstepClock.EnterSyncedGuidGrant();
                        LockstepClock.EnterProjectileGuidContext();
                        __state = 1;
                    }
                    else if (kind == 2 && (Sync.CoopSessionManager.IsInSyncedLevel || Testing.DeterministicReplayVerifier.IsRunning))
                    {
                        LockstepClock.EnterVisualVfxContext();
                        __state = 2;
                    }
                    else
                    {
                        LockstepClock.EnterSyncedGuidGrant();
                        __state = 3;
                    }
                }
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(byte __state)
        {
            if (__state == 1)
            {
                LockstepClock.ExitProjectileGuidContext();
                LockstepClock.ExitSyncedGuidGrant();
            }
            else if (__state == 2)
            {
                LockstepClock.ExitVisualVfxContext();
            }
            else if (__state == 3)
            {
                LockstepClock.ExitSyncedGuidGrant();
            }
        }
    }

    /// <summary>
    /// Isolates DXEntity base constructor DXGuid.New() calls for all Projectile/Proyectile/ZXExplosion
    /// subclasses (0x4000...) and transient bare DXEntity / Raven / Rat / Fire / Colonist objects (0x8000...),
    /// while granting causal 0x6000... synced GUIDs only to true gameplay entities.
    /// </summary>
    [HarmonyPatch]
    public static class ProjectileCtorGuidIsolationPatch
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var c in AccessTools.GetDeclaredConstructors(typeof(DXEntity)))
                if (c != null && !c.IsStatic) yield return c;
        }

        [HarmonyPrefix]
        public static void Prefix(DXEntity __instance, out byte __state)
        {
            __state = 0;
            if (!LockstepClock.IsDeterministicModeActive || __instance == null)
                return;
            byte kind = DXEntityOnPoolNewPatch.ClassifyEntityGuidKind(__instance);
            if (kind == 1)
            {
                LockstepClock.EnterSyncedGuidGrant();
                LockstepClock.EnterProjectileGuidContext();
                __state = 1;
            }
            else if (kind == 2 && (Sync.CoopSessionManager.IsInSyncedLevel || Testing.DeterministicReplayVerifier.IsRunning))
            {
                LockstepClock.EnterVisualVfxContext();
                __state = 2;
            }
            else
            {
                LockstepClock.EnterSyncedGuidGrant();
                __state = 3;
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(byte __state)
        {
            if (__state == 1)
            {
                LockstepClock.ExitProjectileGuidContext();
                LockstepClock.ExitSyncedGuidGrant();
            }
            else if (__state == 2)
            {
                LockstepClock.ExitVisualVfxContext();
            }
            else if (__state == 3)
            {
                LockstepClock.ExitSyncedGuidGrant();
            }
        }
    }

    /// <summary>
    /// Ensures DXEntity.Clone() (invoked on DXEntityPool misses via DXEntityTemplate.CreateInstance)
    /// consumes exactly 1 deterministic DXGuid.New() instead of 2 (SharpSerializer.Clone -> .ctor + Clone).
    /// Makes pool hits (OnPoolNew -> 1 GUID) and pool misses (CreateInstance -> 1 GUID) 100% GUID-symmetric.
    /// </summary>
    [HarmonyPatch(typeof(DXEntity), nameof(DXEntity.Clone))]
    public static class DXEntityCloneGuidSymmetryPatch
    {
        [HarmonyPrefix]
        public static void Prefix(out bool __state)
        {
            __state = false;
            if (!LockstepClock.IsDeterministicModeActive)
                return;
            LockstepClock.EnterVisualVfxContext();
            __state = true;
        }

        [HarmonyPostfix]
        public static void Postfix(object __result, ref bool __state)
        {
            if (__state)
            {
                LockstepClock.ExitVisualVfxContext();
                __state = false;
            }
            if (!LockstepClock.IsDeterministicModeActive || !(__result is DXEntity cloned))
                return;

            byte kind = DXEntityOnPoolNewPatch.ClassifyEntityGuidKind(cloned);
            if (kind == 1)
            {
                LockstepClock.EnterSyncedGuidGrant();
                LockstepClock.EnterProjectileGuidContext();
                try { cloned.ID = DXGuid.New(); }
                finally
                {
                    LockstepClock.ExitProjectileGuidContext();
                    LockstepClock.ExitSyncedGuidGrant();
                }
            }
            else if (kind == 2 && (Sync.CoopSessionManager.IsInSyncedLevel || Testing.DeterministicReplayVerifier.IsRunning))
            {
                LockstepClock.EnterVisualVfxContext();
                try { cloned.ID = DXGuid.New(); }
                finally { LockstepClock.ExitVisualVfxContext(); }
            }
            else
            {
                LockstepClock.EnterSyncedGuidGrant();
                try { cloned.ID = DXGuid.New(); }
                finally { LockstepClock.ExitSyncedGuidGrant(); }
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state)
                LockstepClock.ExitVisualVfxContext();
        }
    }

    /// <summary>
    /// Scopes behaviour RNG draws inside ZXBehaviour.Run() to a stateless per-entity SplitMix64
    /// sequence keyed by (SyncedRandomSeed, SimTick, Entity.ID, drawIndex). Because every entity
    /// receives an independent RNG stream, an extra draw by one unit or zombie can never shift
    /// the behaviour random numbers of any other entity within the same simulation tick.
    /// </summary>
    [HarmonyPatch]
    public static class ZXBehaviourRunRngScopePatch
    {
        private static bool _metaInit;
        private static Type _tBehaviour;
        private static Type _tBData;
        private static MethodInfo _mGetData;
        private static MethodInfo _mGetOwner;
        private static Func<object, DXEntity> _fastGetOwnerEntity;

        private static MethodBase TargetMethod()
        {
            var tBehav = AccessTools.TypeByName(Core.ObfuscatedSymbols.Type_ZXBehaviour);
            if (tBehav == null) return null;
            EnsureMeta();
            return AccessTools.Method(tBehav, "Run", Type.EmptyTypes);
        }

        private static void EnsureMeta()
        {
            if (_metaInit) return;
            _metaInit = true;
            try
            {
                var asm = Core.GameBridge.GameAssembly;
                if (asm == null) return;

                _tBehaviour = AccessTools.TypeByName(Core.ObfuscatedSymbols.Type_ZXBehaviour);
                _tBData = asm.GetType("ZX.Behaviours.BData");
                if (_tBehaviour == null || _tBData == null) return;

                _mGetData = _tBehaviour.GetProperty("Data", BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy)?.GetGetMethod(true);
                FieldInfo fOwner = _tBData.GetField(Core.ObfuscatedSymbols.Field_BData_OwnerEntity, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _mGetOwner = AccessTools.Method(_tBData, Core.ObfuscatedSymbols.Method_BData_GetOwner, Type.EmptyTypes);

                if (_mGetData != null && fOwner != null)
                {
                    var dm = new DynamicMethod("TABCoop_GetBehavOwnerEntity", typeof(DXEntity), new[] { typeof(object) },
                        typeof(ZXBehaviourRunRngScopePatch).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    var locData = il.DeclareLocal(_tBData);
                    var lblNull = il.DefineLabel();

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Brfalse_S, lblNull);

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, _tBehaviour);
                    il.Emit(OpCodes.Callvirt, _mGetData);
                    il.Emit(OpCodes.Stloc, locData);
                    il.Emit(OpCodes.Ldloc, locData);
                    il.Emit(OpCodes.Brfalse_S, lblNull);

                    il.Emit(OpCodes.Ldloc, locData);
                    il.Emit(OpCodes.Ldfld, fOwner);
                    il.Emit(OpCodes.Ret);

                    il.MarkLabel(lblNull);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Ret);

                    _fastGetOwnerEntity = (Func<object, DXEntity>)dm.CreateDelegate(typeof(Func<object, DXEntity>));
                    ModLogger.Info("[Perf] Compiled DynamicMethod TABCoop_GetBehavOwnerEntity.");
                }
            }
            catch (Exception ex)
            {
                _fastGetOwnerEntity = null;
                ModLogger.Warn($"[LockstepClock] ZXBehaviourRunRngScopePatch meta init failed (using reflection): {ex.Message}");
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static DXEntity ResolveOwnerEntity(object behaviour)
        {
            if (behaviour == null) return null;
            if (!_metaInit) EnsureMeta();
            if (_fastGetOwnerEntity != null)
                return _fastGetOwnerEntity(behaviour);

            object data = _mGetData?.Invoke(behaviour, null);
            return data != null ? _mGetOwner?.Invoke(data, null) as DXEntity : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, out byte __state)
        {
            __state = 0;
            if (!LockstepClock.IsDeterministicModeActive)
                return true;

            LockstepClock.InBehaviourRunDepth++;
            __state |= 2;

            DXEntity owner = ResolveOwnerEntity(__instance);
            if (owner == null)
                return true;

            if (ZombieSimulationLodManager.ShouldSkipZombieBehaviourThisTick(owner))
                return false;

            ulong id = owner.ID;
            if (id == 0UL || (id & 0x8000000000000000UL) != 0UL)
                return true;

            var domain = ZombieSimulationLodManager.IsZombieEntityFast(owner)
                ? LockstepClock.RngDomainTag.ZombieBehaviourRun
                : LockstepClock.RngDomainTag.BehaviourRun;
            LockstepClock.PushRngScope(id, domain);
            __state |= 1;
            return true;
        }

        [HarmonyFinalizer]
        public static void Finalizer(byte __state)
        {
            if ((__state & 1) != 0)
                LockstepClock.PopRngScope();
            if ((__state & 2) != 0 && LockstepClock.InBehaviourRunDepth > 0)
                LockstepClock.InBehaviourRunDepth--;
        }
    }

    /// <summary>
    /// Scopes remaining deterministic entity and component RNG draws (unit generators,
    /// infection nests, rotating engines, birds, buildings, projectiles, dwellings, trains)
    /// to stateless SplitMix64 streams keyed by owner Entity.ID.
    /// </summary>
    [HarmonyPatch]
    public static class ScopedEntityAndComponentRngPatch
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            var asm = Core.GameBridge.GameAssembly;
            if (asm == null) yield break;

            var seen = new HashSet<MethodBase>();
            void TryAdd(string typeName, string methodName, Type[] paramTypes, List<MethodBase> targetList)
            {
                var t = asm.GetType(typeName);
                if (t == null) return;
                var m = AccessTools.Method(t, methodName, paramTypes);
                if (m != null && seen.Add(m))
                    targetList.Add(m);
            }

            var list = new List<MethodBase>(16);
            TryAdd("ZX.Components.CUnitGenerator", Core.ObfuscatedSymbols.Method_CUnitGenerator_Update, Type.EmptyTypes, list);
            TryAdd("ZX.Components.CInfectionNest", Core.ObfuscatedSymbols.Method_CInfectionNest_OnUpdate, Type.EmptyTypes, list);
            TryAdd("ZX.Components.CInfectionNest", Core.ObfuscatedSymbols.Method_CInfectionNest_GenerateUnits, new[] { typeof(float) }, list);
            TryAdd("ZX.Components.CRotatingEngine", Core.ObfuscatedSymbols.Method_CRotatingEngine_OnUpdate, Type.EmptyTypes, list);
            TryAdd("ZX.Entities.TheInn", "OnUpdate", Type.EmptyTypes, list);
            TryAdd("ZX.Entities.Proyectile", Core.ObfuscatedSymbols.Method_Proyectile_Impact, Type.EmptyTypes, list);
            TryAdd("ZX.Entities.InfectedHole", Core.ObfuscatedSymbols.Method_InfectedHole_GenerateInfected, Type.EmptyTypes, list);
            TryAdd("ZX.Entities.Locomotive", Core.ObfuscatedSymbols.Method_Locomotive_AddParticleSmoke, Type.EmptyTypes, list);
            TryAdd("ZX.Entities.Dwelling", Core.ObfuscatedSymbols.Method_Dwelling_GetColonistStartPos, Type.EmptyTypes, list);
            TryAdd("ZX.Entities.DoomBuildingLarge", "get_EntitiesToCreateOnDestroy", Type.EmptyTypes, list);
            TryAdd("ZX.Entities.DoomBuildingMedium", "get_EntitiesToCreateOnDestroy", Type.EmptyTypes, list);
            TryAdd("ZX.Entities.DoomBuildingSmall", "get_EntitiesToCreateOnDestroy", Type.EmptyTypes, list);
            TryAdd("ZX.Entities.ZXEntity", Core.ObfuscatedSymbols.Method_ZXEntity_SpawnInfectedUnits, Type.EmptyTypes, list);

            var tZxEnt = Core.GameBridge.TypeZXEntity ?? asm.GetType("ZX.Entities.ZXEntity");
            if (tZxEnt != null)
            {
                Type[] allTypes;
                try { allTypes = asm.GetTypes(); }
                catch (ReflectionTypeLoadException rtle) { allTypes = rtle.Types; }
                if (allTypes != null)
                {
                    for (int i = 0; i < allTypes.Length; i++)
                    {
                        var st = allTypes[i];
                        if (st == null || !tZxEnt.IsAssignableFrom(st)) continue;
                        var mOnDestroy = AccessTools.DeclaredMethod(st, "get_EntitiesToCreateOnDestroy", Type.EmptyTypes);
                        if (mOnDestroy != null && !mOnDestroy.IsAbstract && seen.Add(mOnDestroy))
                            list.Add(mOnDestroy);
                    }
                }
            }

            foreach (var m in list)
                yield return m;
        }

        [HarmonyPrefix]
        public static void Prefix(object __instance, out bool __state)
        {
            __state = false;
            if (!LockstepClock.IsDeterministicModeActive || __instance == null)
                return;

            ulong id = 0UL;
            if (__instance is DXEntity ent)
                id = ent.ID;
            else if (__instance is DXComponent comp)
                id = comp.Entity != null ? comp.Entity.ID : 0UL;

            if (id == 0UL || (id & 0x8000000000000000UL) != 0UL)
                return;

            LockstepClock.PushRngScope(id, LockstepClock.RngDomainTag.EntityUpdate);
            __state = true;
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state)
                LockstepClock.PopRngScope();
        }
    }

    /// <summary>
    /// Isolates DXGuid.New() allocations inside map/wave spawners, Villages of Doom, InfectedHoles,
    /// DoomBuildings, and infected dwelling spawns into deterministic per-spawner 0x6000... ID streams
    /// keyed by owner Entity.ID during synced gameplay / deterministic replay. Prevents a 1-zombie
    /// spawn variance in one nest from shifting entity IDs across all wave generators or buildings.
    /// </summary>
    [HarmonyPatch]
    public static class ScopedSpawnerGuidIsolationPatch
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            var asm = Core.GameBridge.GameAssembly;
            if (asm == null) yield break;

            var seen = new HashSet<MethodBase>();
            void TryAdd(string typeName, string methodName, Type[] paramTypes, List<MethodBase> targetList)
            {
                var t = asm.GetType(typeName);
                if (t == null) return;
                var m = AccessTools.Method(t, methodName, paramTypes);
                if (m != null && seen.Add(m))
                    targetList.Add(m);
            }

            var list = new List<MethodBase>(16);
            TryAdd("ZX.Components.CUnitGenerator", Core.ObfuscatedSymbols.Method_CUnitGenerator_Update, Type.EmptyTypes, list);
            TryAdd("ZX.Components.CInfectionNest", Core.ObfuscatedSymbols.Method_CInfectionNest_OnUpdate, Type.EmptyTypes, list);
            TryAdd("ZX.Components.CInfectionNest", Core.ObfuscatedSymbols.Method_CInfectionNest_GenerateUnits, new[] { typeof(float) }, list);
            TryAdd("ZX.Entities.TheInn", "OnUpdate", Type.EmptyTypes, list);
            TryAdd("ZX.Entities.InfectedHole", Core.ObfuscatedSymbols.Method_InfectedHole_GenerateInfected, Type.EmptyTypes, list);
            TryAdd("ZX.Entities.Locomotive", Core.ObfuscatedSymbols.Method_Locomotive_AddParticleSmoke, Type.EmptyTypes, list);
            TryAdd("ZX.Entities.Dwelling", Core.ObfuscatedSymbols.Method_Dwelling_GetColonistStartPos, Type.EmptyTypes, list);
            TryAdd(Core.ObfuscatedSymbols.Type_CUnitsHolder, Core.ObfuscatedSymbols.Method_CUnitsHolder_LayoutUnits, Type.EmptyTypes, list);
            TryAdd("ZX.Entities.DoomBuildingLarge", "get_EntitiesToCreateOnDestroy", Type.EmptyTypes, list);
            TryAdd("ZX.Entities.DoomBuildingMedium", "get_EntitiesToCreateOnDestroy", Type.EmptyTypes, list);
            TryAdd("ZX.Entities.DoomBuildingSmall", "get_EntitiesToCreateOnDestroy", Type.EmptyTypes, list);
            TryAdd("ZX.Entities.ZXEntity", Core.ObfuscatedSymbols.Method_ZXEntity_SpawnInfectedUnits, Type.EmptyTypes, list);

            var tZxEnt = Core.GameBridge.TypeZXEntity ?? asm.GetType("ZX.Entities.ZXEntity");
            if (tZxEnt != null)
            {
                Type[] allTypes;
                try { allTypes = asm.GetTypes(); }
                catch (ReflectionTypeLoadException rtle) { allTypes = rtle.Types; }
                if (allTypes != null)
                {
                    for (int i = 0; i < allTypes.Length; i++)
                    {
                        var st = allTypes[i];
                        if (st == null || !tZxEnt.IsAssignableFrom(st)) continue;
                        var mOnDestroy = AccessTools.DeclaredMethod(st, "get_EntitiesToCreateOnDestroy", Type.EmptyTypes);
                        if (mOnDestroy != null && !mOnDestroy.IsAbstract && seen.Add(mOnDestroy))
                            list.Add(mOnDestroy);
                    }
                }
            }

            foreach (var m in list)
                yield return m;
        }

        [HarmonyPrefix]
        public static void Prefix(object __instance, out bool __state)
        {
            __state = false;
            if (!LockstepClock.IsDeterministicModeActive || __instance == null || LockstepClock.LoadingLevel)
                return;
            if (!Sync.CoopSessionManager.IsInSyncedLevel && !Testing.DeterministicReplayVerifier.IsRunning)
                return;

            ulong id = 0UL;
            if (__instance is DXEntity ent)
                id = ent.ID;
            else if (__instance is DXComponent comp)
                id = comp.Entity != null ? comp.Entity.ID : 0UL;

            if (id == 0UL || (id & 0x8000000000000000UL) != 0UL)
                return;

            LockstepClock.PushSpawnerGuidScopeByEntity(id);
            __state = true;
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state)
                LockstepClock.PopSpawnerGuidScope();
        }
    }

    /// <summary>
    /// Isolates progressive command completion spawns (ZX.Commands.Train unit creation and
    /// ZX.Commands.Upgrade building replacement, invoked from public wrapper ZXCommand.#=zThX9FxI=)
    /// into the executor building's deterministic 0x6000... ID bucket and RNG stream. Targets the
    /// clean 5-line public wrapper #=zThX9FxI=(ZXEntity) so protected virtual #=znpSJWcQ= never needs
    /// direct patching.
    /// </summary>
    [HarmonyPatch]
    public static class ScopedCommandCompletionIsolationPatch
    {
        public static MethodBase TargetMethod()
        {
            var tCmd = Core.GameBridge.GameAssembly?.GetType("ZX.Commands.ZXCommand");
            return tCmd != null
                ? AccessTools.Method(tCmd, Core.ObfuscatedSymbols.Method_ZXCommand_OnFinishProgress)
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(object __0, out byte __state)
        {
            __state = 0;
            var executor = __0 as DXEntity;
            if (!LockstepClock.IsDeterministicModeActive || executor == null || LockstepClock.LoadingLevel)
                return;

            ulong id = executor.ID;
            if (id == 0UL || (id & 0x8000000000000000UL) != 0UL)
                return;

            LockstepClock.PushRngScope(id, LockstepClock.RngDomainTag.CommandReplay);
            __state |= 1;

            if (Sync.CoopSessionManager.IsInSyncedLevel || Testing.DeterministicReplayVerifier.IsRunning)
            {
                LockstepClock.PushSpawnerGuidScopeByEntity(id);
                __state |= 2;
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(byte __state)
        {
            if ((__state & 2) != 0)
                LockstepClock.PopSpawnerGuidScope();
            if ((__state & 1) != 0)
                LockstepClock.PopRngScope();
        }
    }

    /// <summary>
    /// Scopes command effect execution (ZXCommand.#=zPZOGjUTtkdy$ -> #=zEJihvZ1Lcs9a) RNG
    /// draws to the executor entity's deterministic SplitMix64 stream. Targets the public
    /// non-virtual wrapper #=zPZOGjUTtkdy$ because protected virtual #=zEJihvZ1Lcs9a contains
    /// Eazfuscator exception blocks that MonoMod DMD cannot re-emit.
    /// </summary>
    [HarmonyPatch]
    public static class ScopedCommandEffectRngPatch
    {
        public static MethodBase TargetMethod()
        {
            var tCmd = Core.GameBridge.GameAssembly?.GetType("ZX.Commands.ZXCommand");
            return tCmd != null
                ? AccessTools.Method(tCmd, Core.ObfuscatedSymbols.Method_ZXCommand_PerformEffect)
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(object __0, out bool __state)
        {
            __state = false;
            var executor = __0 as DXEntity;
            if (!LockstepClock.IsDeterministicModeActive || executor == null)
                return;

            ulong id = executor.ID;
            if (id == 0UL || (id & 0x8000000000000000UL) != 0UL)
                return;

            LockstepClock.PushRngScope(id, LockstepClock.RngDomainTag.CommandReplay);
            __state = true;
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state)
                LockstepClock.PopRngScope();
        }
    }

    /// <summary>
    /// Isolates downstream damage-effect RNG (notably BurnFactor fire ignition at ZXCommand.cs:832)
    /// into a dedicated child RngScope keyed by (executor.ID, target.ID). This bypasses
    /// ZXCommand.#=zEJihvZ1Lcs9a's unpatchable Eazfuscator exception blocks and makes BurnFactor
    /// completely immune to VisibleCells-gated VFX argument draws evaluated earlier in #=zEJihvZ1Lcs9a.
    /// </summary>
    [HarmonyPatch]
    public static class ScopedCommandDamageRngPatch
    {
        public static MethodBase TargetMethod()
        {
            var tCmd = Core.GameBridge.GameAssembly?.GetType("ZX.Commands.ZXCommand");
            return tCmd != null
                ? AccessTools.Method(tCmd, Core.ObfuscatedSymbols.Method_ZXCommand_ApplyDamageToTarget)
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(object __0, object __1, out (bool PushedRng, ulong PrevDamagedId) __state)
        {
            __state = (false, LockstepClock.AmbientDamagedEntityId);
            if (!LockstepClock.IsDeterministicModeActive)
                return;

            ulong execId = (__0 as DXEntity)?.ID ?? 0UL;
            ulong tgtId = (__1 as DXEntity)?.ID ?? 0UL;
            if ((execId & 0x8000000000000000UL) != 0UL) execId = 0UL;
            if ((tgtId & 0x8000000000000000UL) != 0UL) tgtId = 0UL;

            if (tgtId != 0UL)
            {
                LockstepClock.AmbientDamagedEntityId = tgtId;
                Patches.WorldSpawnScheduler.NotifyClientBossDamagedIfUnalerted(__1 as DXEntity, __0 as DXEntity);
            }

            ulong scopeId = (execId * 0x9E3779B97F4A7C15UL) ^ tgtId;
            if (scopeId == 0UL)
                scopeId = execId != 0UL ? execId : tgtId;
            if (scopeId == 0UL)
                return;

            LockstepClock.PushRngScope(scopeId, LockstepClock.RngDomainTag.CommandDamage);
            __state.PushedRng = true;
        }

        [HarmonyFinalizer]
        public static void Finalizer((bool PushedRng, ulong PrevDamagedId) __state)
        {
            LockstepClock.AmbientDamagedEntityId = __state.PrevDamagedId;
            if (__state.PushedRng)
                LockstepClock.PopRngScope();
        }
    }

    /// <summary>
    /// Scopes ZXLevelEvent updates and wave triggers to a deterministic SplitMix64 stream
    /// keyed by ZXLevelEvent.ID so map events never perturb the shared global PRNG.
    /// </summary>
    [HarmonyPatch]
    public static class ScopedLevelEventRngPatch
    {
        private static bool _metaInit;
        private static Func<object, int> _fastGetEventId;
        private static PropertyInfo _propEventId;

        private static void EnsureMeta(Type tEvent)
        {
            if (_metaInit) return;
            _metaInit = true;
            try
            {
                _propEventId = AccessTools.Property(tEvent, "ID");
                var getter = _propEventId?.GetGetMethod(true);
                if (getter != null)
                {
                    var dm = new DynamicMethod("TABCoop_GetLevelEventId", typeof(int), new[] { typeof(object) },
                        typeof(ScopedLevelEventRngPatch).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    var lblZero = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Brfalse_S, lblZero);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, tEvent);
                    il.Emit(OpCodes.Callvirt, getter);
                    il.Emit(OpCodes.Ret);
                    il.MarkLabel(lblZero);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ret);
                    _fastGetEventId = (Func<object, int>)dm.CreateDelegate(typeof(Func<object, int>));
                }
            }
            catch (Exception ex)
            {
                _fastGetEventId = null;
                ModLogger.Warn($"[LockstepClock] ScopedLevelEventRngPatch meta init failed (using reflection): {ex.Message}");
            }
        }

        public static IEnumerable<MethodBase> TargetMethods()
        {
            var t = Core.GameBridge.GameAssembly?.GetType("ZX.GameSystems.ZXLevelEvent");
            if (t == null) yield break;
            EnsureMeta(t);

            string[] names =
            {
                Core.ObfuscatedSymbols.Method_LevelEvent_PickGenerators,
                Core.ObfuscatedSymbols.Method_LevelEvent_BuildEntityCounts,
                Core.ObfuscatedSymbols.Method_ZXLevelEvent_Create,
                Core.ObfuscatedSymbols.Method_LevelEvent_Trigger,
                Core.ObfuscatedSymbols.Method_ZXLevelEvent_ScaleTime
            };
            foreach (var name in names)
            {
                var m = AccessTools.Method(t, name);
                if (m != null) yield return m;
            }
        }

        [HarmonyPrefix]
        public static void Prefix(object __instance, out byte __state)
        {
            __state = 0;
            if (!LockstepClock.IsDeterministicModeActive || __instance == null)
                return;

            int evtId = 0;
            if (_fastGetEventId != null)
                evtId = _fastGetEventId(__instance);
            else if (_propEventId != null)
                evtId = (int)_propEventId.GetValue(__instance);

            int evtIndex = -1;
            var events = Core.GameBridge.GetCurrentLevelStateEvents();
            if (events != null)
            {
                for (int i = 0; i < events.Count; i++)
                {
                    if (object.ReferenceEquals(events[i], __instance))
                    {
                        evtIndex = i;
                        break;
                    }
                }
            }
            int foldedEvtKey = evtIndex >= 0 ? ((evtId * 397) ^ (evtIndex + 1)) : evtId;

            ulong scopeId = 0x4C45565400000000UL | unchecked((uint)foldedEvtKey);
            LockstepClock.PushRngScope(scopeId, LockstepClock.RngDomainTag.SystemUpdate);
            __state |= 1;

            if (!LockstepClock.LoadingLevel
                && (Sync.CoopSessionManager.IsInSyncedLevel || Testing.DeterministicReplayVerifier.IsRunning))
            {
                LockstepClock.PushSpawnerGuidBucket(LockstepClock.FoldLevelEventGuidBucket(foldedEvtKey, LockstepClock.CurrentSimTick));
                LockstepClock.EnterSyncedGuidGrant();
                __state |= 2;
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(byte __state)
        {
            if ((__state & 2) != 0)
            {
                LockstepClock.ExitSyncedGuidGrant();
                LockstepClock.PopSpawnerGuidScope();
            }
            if ((__state & 1) != 0)
                LockstepClock.PopRngScope();
        }
    }

    /// <summary>
    /// Prevents the vanilla 6s New Game intro cinematic (5x camera zoom-out, RootObject blur, and
    /// +300/-300*Unit HUD slide animation) from triggering during active Co-op or deterministic replay
    /// sessions, including during the brief pre-ShowScene window when InitLevel enables CurrentGameSystem.
    /// </summary>
    [HarmonyPatch]
    public static class DisableIntroCinematicInCoopPatch
    {
        public static MethodBase TargetMethod() =>
            AccessTools.Method(Core.GameBridge.TypeZXSystemGameLevel, "OnSetCamera");

        [HarmonyPrefix]
        public static void Prefix(object __instance)
        {
            if (!Sync.CoopSessionManager.IsSessionActive && !LockstepClock.IsDeterministicModeActive)
                return;
            Core.GameBridge.EnforceDisabledCameraIntroForLevel(__instance);
        }
    }

    /// <summary>
    /// Suppresses Structure.HasNearEnemies during authorized lockstep command replay in Co-op
    /// sessions so a 0.1-cell dynamic zombie drift on one peer never causes single-sided
    /// rejection of an already-committed Upgrade or PlaceBuilding command.
    /// </summary>
    [HarmonyPatch]
    public static class StructureNearEnemiesReplayPatch
    {
        public static MethodBase TargetMethod() =>
            GameBridge.TypeStructure != null
                ? AccessTools.PropertyGetter(GameBridge.TypeStructure, "HasNearEnemies")
                : null;

        [HarmonyPrefix]
        public static bool Prefix(ref bool __result)
        {
            if (Commands.CommandExecutor.IsReplayingCommand && Sync.CoopSessionManager.IsSessionActive)
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Ensures SysColonists.UpdateWorkingBuildings (which runs every 60 ticks from System_OnStartUpdate
    /// and clears/refills _WorkingBuildings from DXGame.EntitiesOfType&lt;Building&gt;()) keeps the list
    /// deterministically sorted by Entity.ID ascending.
    /// </summary>
    [HarmonyPatch]
    public static class SysColonistsRebuildOrderPatch
    {
        public static MethodBase TargetMethod()
        {
            Type tSys = GameBridge.GameAssembly?.GetType(Core.ObfuscatedSymbols.Type_SysColonists);
            return tSys != null
                ? AccessTools.Method(tSys, Core.ObfuscatedSymbols.Method_SysColonists_RebuildList, Type.EmptyTypes)
                : null;
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance)
        {
            if (!LockstepClock.IsDeterministicModeActive || __instance == null)
                return;
            GameBridge.SortColonistsWorkingBuildings(__instance);
        }
    }

    internal static class DeterministicSpatialSortTranspilerHelper
    {
        public static IEnumerable<CodeInstruction> InsertSortAfterGetEntitiesInCircle(
            IEnumerable<CodeInstruction> instructions,
            bool descending,
            string label,
            int expectedMatches = 1)
        {
            MethodInfo mSort = AccessTools.Method(
                typeof(GameBridge),
                descending ? nameof(GameBridge.SortEntityListDescendingById) : nameof(GameBridge.SortEntityListAscendingById),
                null,
                new[] { typeof(DXEntity) });
            return InsertPostCallHookAfterGetEntitiesInCircle(instructions, mSort, passThisArg: false, $"{label}, desc={descending}", expectedMatches);
        }

        public static IEnumerable<CodeInstruction> InsertSortPickableAfterGetEntitiesInCircle(
            IEnumerable<CodeInstruction> instructions,
            string label,
            int expectedMatches = 1)
        {
            MethodInfo mSort = AccessTools.Method(
                typeof(GameBridge),
                nameof(GameBridge.SortPickableCandidatesByDistSqAndId),
                new[] { typeof(List<DXEntity>), typeof(DXEntity) });
            return InsertPostCallHookAfterGetEntitiesInCircle(instructions, mSort, passThisArg: true, label, expectedMatches);
        }

        private static IEnumerable<CodeInstruction> InsertPostCallHookAfterGetEntitiesInCircle(
            IEnumerable<CodeInstruction> instructions,
            MethodInfo sortHook,
            bool passThisArg,
            string label,
            int expectedMatches)
        {
            if (sortHook == null)
                return instructions;

            var src = new List<CodeInstruction>(instructions);
            var dst = new List<CodeInstruction>(src.Count + 6);
            int replaced = 0;

            for (int i = 0; i < src.Count; i++)
            {
                CodeInstruction ins = src[i];
                dst.Add(ins);

                if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt)
                    && ins.operand is MethodInfo mi
                    && mi.DeclaringType == typeof(DXWorldGrid)
                    && string.Equals(mi.Name, nameof(DXWorldGrid.GetEntitiesInCircle), StringComparison.Ordinal)
                    && mi.ReturnType == typeof(List<DXEntity>))
                {
                    dst.Add(new CodeInstruction(OpCodes.Dup));
                    if (passThisArg)
                        dst.Add(new CodeInstruction(OpCodes.Ldarg_0));
                    dst.Add(new CodeInstruction(OpCodes.Call, sortHook));
                    replaced++;
                }
            }

            if (replaced < expectedMatches)
                ModLogger.Warn($"[LockstepClock] {label} expected >= {expectedMatches} GetEntitiesInCircle sort hook(s), applied {replaced}.");
            else
                ModLogger.Info($"[LockstepClock] Transpiled {label} for deterministic spatial order (hooks={replaced}).");

            return dst;
        }
    }

    /// <summary>
    /// Stage B (#55): Prevents ZXBehaviour whole-map Chase from reading local 1..8 selection
    /// groups (ZXLevelState.GetSelectionGroups()) to pick a peer-divergent search origin cell.
    /// HUD and hotkey control groups remain 100% local outside ZXBehaviour.Run().
    /// </summary>
    [HarmonyPatch]
    public static class LevelStateSelectionGroupsDeterministicPatch
    {
        private static Array _emptyGroupsArray;

        private static Array GetEmptyGroupsArray(Type returnType)
        {
            Array arr = _emptyGroupsArray;
            if (arr == null || (returnType != null && !returnType.IsInstanceOfType(arr)))
            {
                Type elemType = returnType != null && returnType.IsArray ? returnType.GetElementType() : typeof(List<DXEntity>);
                arr = Array.CreateInstance(elemType, 0);
                _emptyGroupsArray = arr;
            }
            return arr;
        }

        public static MethodBase TargetMethod() =>
            AccessTools.Method(typeof(ZX.ZXLevelState), Core.ObfuscatedSymbols.Method_ZXLevelState_GetSelectionGroups, Type.EmptyTypes);

        [HarmonyPrefix]
        public static bool Prefix(ref object __result, MethodBase __originalMethod)
        {
            if (!LockstepClock.IsDeterministicModeActive || !LockstepClock.IsInBehaviourRun)
                return true;

            Type retType = (__originalMethod as MethodInfo)?.ReturnType;
            __result = GetEmptyGroupsArray(retType);
            return false;
        }
    }

    /// <summary>
    /// Stage B (#19/#34): Resets deterministic fade countdown state whenever Fire returns to pool.
    /// </summary>
    [HarmonyPatch]
    public static class FireOnDisposedFromPoolDeterministicPatch
    {
        public static MethodBase TargetMethod()
        {
            Type tFire = GameBridge.GameAssembly?.GetType("ZX.Entities.Fire");
            return tFire != null ? AccessTools.DeclaredMethod(tFire, "OnDisposedFromPool", Type.EmptyTypes) : null;
        }

        [HarmonyPostfix]
        public static void Postfix(DXEntity __instance)
        {
            FireOnUpdateDeterministicPatch.ClearFadeState(__instance);
        }
    }

    /// <summary>
    /// Stage B (#19/#34 + #57):
    /// 1) Replaces Fire's Finished fade-out SceneObject.Opacity &lt;= 0f check with a deterministic
    ///    34-tick logic counter so Fire pool freeing and TrapPetrol.Dispose() occur on the exact same tick.
    /// 2) Sorts Fire.OnUpdate's DXWorldGrid.GetEntitiesInCircle target list descending by Entity.ID so
    ///    its reverse for-loop applies FireDamage and CInflamable spread in ascending ID order.
    /// </summary>
    [HarmonyPatch]
    public static class FireOnUpdateDeterministicPatch
    {
        private sealed class FadeState
        {
            public int RemainingTicks;
        }

        private static readonly object _fadeSync = new object();
        private static ConditionalWeakTable<DXEntity, FadeState> _fadeStates = new ConditionalWeakTable<DXEntity, FadeState>();
        private static bool _metaInit;
        private static Func<DXEntity, bool> _getFinished;
        private static Func<DXEntity, bool> _getDisposeAttached;
        private static Func<DXEntity, DXEntityRef> _getEntityRefAttached;

        public static void ResetFadeStates()
        {
            lock (_fadeSync)
            {
                _fadeStates = new ConditionalWeakTable<DXEntity, FadeState>();
            }
        }

        public static void ClearFadeState(DXEntity fire)
        {
            if (fire == null) return;
            lock (_fadeSync)
            {
                _fadeStates.Remove(fire);
            }
        }

        internal static void ExportFadeStatesForSave(DXGame game, List<DeterministicSavePayload.FireFadeStateEntry> dest)
        {
            if (game == null || dest == null) return;
            Type tFire = GameBridge.GameAssembly?.GetType("ZX.Entities.Fire");
            if (tFire == null) return;
            var entities = GameBridge.GetEntitiesList(game);
            IEnumerable<DXEntity> src = (IEnumerable<DXEntity>)entities ?? game.Entities;
            if (src == null) return;
            lock (_fadeSync)
            {
                foreach (var e in src)
                {
                    if (e == null || e.Disposed || !tFire.IsInstanceOfType(e)) continue;
                    if (_fadeStates.TryGetValue(e, out var st) && st != null && st.RemainingTicks > 0)
                    {
                        dest.Add(new DeterministicSavePayload.FireFadeStateEntry
                        {
                            EntityId = e.ID,
                            RemainingTicks = st.RemainingTicks
                        });
                    }
                }
            }
            if (dest.Count > 1)
                dest.Sort((a, b) => a.EntityId.CompareTo(b.EntityId));
        }

        internal static int ImportFadeStatesFromSave(DXGame game, List<DeterministicSavePayload.FireFadeStateEntry> src)
        {
            if (game == null || src == null || src.Count == 0) return 0;
            int restored = 0;
            lock (_fadeSync)
            {
                for (int i = 0; i < src.Count; i++)
                {
                    var item = src[i];
                    if (item == null || item.EntityId == 0UL || item.RemainingTicks <= 0) continue;
                    var e = game.GetEntityByID(item.EntityId);
                    if (e == null || e.Disposed) continue;
                    if (!_fadeStates.TryGetValue(e, out var st) || st == null)
                    {
                        st = new FadeState();
                        _fadeStates.Add(e, st);
                    }
                    st.RemainingTicks = item.RemainingTicks;
                    restored++;
                }
            }
            return restored;
        }

        private static void EnsureMeta(Type tFire)
        {
            if (_metaInit || tFire == null) return;
            _metaInit = true;
            try
            {
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                MethodInfo mFinished = tFire.GetProperty("Finished", F)?.GetGetMethod(true);
                MethodInfo mDisposeAtt = tFire.GetProperty("DisposeEntityOnFinish", F)?.GetGetMethod(true);
                MethodInfo mAttached = tFire.GetProperty("EntityRefAttached", F)?.GetGetMethod(true);

                if (mFinished != null)
                {
                    var dm = new DynamicMethod("TABCoop_Fire_GetFinished", typeof(bool), new[] { typeof(DXEntity) },
                        typeof(FireOnUpdateDeterministicPatch).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, tFire);
                    il.Emit(OpCodes.Callvirt, mFinished);
                    il.Emit(OpCodes.Ret);
                    _getFinished = (Func<DXEntity, bool>)dm.CreateDelegate(typeof(Func<DXEntity, bool>));
                }
                if (mDisposeAtt != null)
                {
                    var dm = new DynamicMethod("TABCoop_Fire_GetDisposeAttached", typeof(bool), new[] { typeof(DXEntity) },
                        typeof(FireOnUpdateDeterministicPatch).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, tFire);
                    il.Emit(OpCodes.Callvirt, mDisposeAtt);
                    il.Emit(OpCodes.Ret);
                    _getDisposeAttached = (Func<DXEntity, bool>)dm.CreateDelegate(typeof(Func<DXEntity, bool>));
                }
                if (mAttached != null)
                {
                    var dm = new DynamicMethod("TABCoop_Fire_GetAttachedRef", typeof(DXEntityRef), new[] { typeof(DXEntity) },
                        typeof(FireOnUpdateDeterministicPatch).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, tFire);
                    il.Emit(OpCodes.Callvirt, mAttached);
                    il.Emit(OpCodes.Ret);
                    _getEntityRefAttached = (Func<DXEntity, DXEntityRef>)dm.CreateDelegate(typeof(Func<DXEntity, DXEntityRef>));
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] FireOnUpdateDeterministicPatch meta init failed: {ex.Message}");
            }
        }

        public static MethodBase TargetMethod()
        {
            Type tFire = GameBridge.GameAssembly?.GetType("ZX.Entities.Fire");
            if (tFire == null) return null;
            EnsureMeta(tFire);
            return AccessTools.DeclaredMethod(tFire, "OnUpdate", Type.EmptyTypes);
        }

        [HarmonyPrefix]
        public static bool Prefix(DXEntity __instance)
        {
            if (!LockstepClock.IsDeterministicModeActive || __instance == null)
                return true;
            if (!_metaInit) EnsureMeta(__instance.GetType());
            if (_getFinished == null || _getDisposeAttached == null || _getEntityRefAttached == null)
                return true;

            if (!_getFinished(__instance))
                return true;

            DXObject so = __instance.SceneObject;
            DXEntity attached = _getEntityRefAttached(__instance).Entity;
            bool disposeAttached = _getDisposeAttached(__instance);
            DXObject attSo = disposeAttached ? attached?.SceneObject : null;

            int countdown;
            FadeState state;
            lock (_fadeSync)
            {
                if (!_fadeStates.TryGetValue(__instance, out state))
                {
                    state = new FadeState();
                    _fadeStates.Add(__instance, state);
                }
                countdown = state.RemainingTicks;
            }

            float nextVisualOpacity = LockstepClock.StepDeterministicFireFadeCountdown(
                ref countdown,
                so != null ? so.Opacity : 1f,
                out bool shouldFreeAndDispose);

            lock (_fadeSync)
            {
                state.RemainingTicks = countdown;
            }

            if (so != null)
            {
                so.Opacity = nextVisualOpacity;
                if (so.Saturation > 0f)
                    so.Saturation = Math.Max(0f, so.Saturation - 0.1f);
                if (so.Brightness > 0f)
                    so.Brightness = Math.Max(0f, so.Brightness - 0.09f);
            }
            if (attSo != null)
            {
                attSo.Opacity = nextVisualOpacity;
                if (attSo.Saturation > 0f)
                    attSo.Saturation = Math.Max(0f, attSo.Saturation - 0.1f);
                if (attSo.Brightness > 0f)
                    attSo.Brightness = Math.Max(0f, attSo.Brightness - 0.1f);
            }

            if (shouldFreeAndDispose)
            {
                ClearFadeState(__instance);
                DXEntityPool.Free(__instance);
                if (disposeAttached && attached != null && !attached.Disposed)
                    attached.Dispose();
            }
            return false;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            DeterministicSpatialSortTranspilerHelper.InsertSortAfterGetEntitiesInCircle(
                instructions, descending: true, label: "Fire.OnUpdate");
    }

    /// <summary>
    /// Stage B (#57): Sorts ZXCommand target lists returned by GetTargetsInAttackArea
    /// ascending by Entity.ID so AOE damage (Titan, Thanatos, Soldier, Venom, Spitter)
    /// applies damage, ignition, and death alerts deterministically.
    /// </summary>
    [HarmonyPatch]
    public static class ZXCommandGetTargetsDeterministicPatch
    {
        public static MethodBase TargetMethod() => GameBridge.ResolveZXCommandGetTargetsMethod();

        [HarmonyPostfix]
        public static void Postfix(object __result)
        {
            GameBridge.SortZxEntityIListAscending(__result);
        }
    }

    /// <summary>
    /// Stage B (#57): Sorts ZXExplosion's DXWorldGrid.GetEntitiesInCircle query ascending by Entity.ID.
    /// </summary>
    [HarmonyPatch]
    public static class ZXExplosionDeterministicSortPatch
    {
        public static MethodBase TargetMethod()
        {
            Type tExp = GameBridge.GameAssembly?.GetType("ZX.ZXExplosion");
            return tExp != null ? AccessTools.DeclaredMethod(tExp, "OnUpdate", Type.EmptyTypes) : null;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            DeterministicSpatialSortTranspilerHelper.InsertSortAfterGetEntitiesInCircle(
                instructions, descending: false, label: "ZXExplosion.OnUpdate");
    }

    /// <summary>
    /// Stage B (#57): Sorts ShockingTower.OnUpdate's DXWorldGrid.GetEntitiesInCircle query ascending by Entity.ID.
    /// </summary>
    [HarmonyPatch]
    public static class ShockingTowerDeterministicSortPatch
    {
        public static MethodBase TargetMethod()
        {
            Type tTower = GameBridge.GameAssembly?.GetType("ZX.Entities.ShockingTower");
            return tTower != null ? AccessTools.DeclaredMethod(tTower, "OnUpdate", Type.EmptyTypes) : null;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            DeterministicSpatialSortTranspilerHelper.InsertSortAfterGetEntitiesInCircle(
                instructions, descending: false, label: "ShockingTower.OnUpdate");
    }

    /// <summary>
    /// Stage B (#56): Sorts Zombie.OnAttacked's neighbor-alert DXWorldGrid.GetEntitiesInCircle query
    /// ascending by Entity.ID so simultaneous attack alerts propagate in identical order.
    /// </summary>
    [HarmonyPatch]
    public static class ZombieOnAttackedDeterministicSortPatch
    {
        public static MethodBase TargetMethod() => GameBridge.ResolveZombieOnAttackedMethod();

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            DeterministicSpatialSortTranspilerHelper.InsertSortAfterGetEntitiesInCircle(
                instructions, descending: false, label: "Zombie.OnAttacked");
    }

    /// <summary>
    /// Stage B (#54): Keeps DXWorldGrid._EntitiesAtCell lists sorted by Entity.ID whenever
    /// an entity registers via SetNewCellFor(DXEntity).
    /// </summary>
    [HarmonyPatch(typeof(DXWorldGrid), nameof(DXWorldGrid.SetNewCellFor), new[] { typeof(DXEntity) })]
    public static class DXWorldGridSetNewCellForDeterministicPatch
    {
        [HarmonyPostfix]
        public static void Postfix(DXEntity entity)
        {
            if (LockstepClock.IsDeterministicModeActive && !LockstepClock.LoadingLevel)
                GameBridge.SortWorldGridCellsForEntity(entity);
        }
    }

    /// <summary>
    /// Stage C (#53): Orders PickableItem.OnUpdate()'s DXWorldGrid.GetEntitiesInCircle(Position, 0.6f, 32u)
    /// candidates by (distSq asc, Entity.ID asc) so equidistant pickups pick a unique deterministic initiator.
    /// </summary>
    [HarmonyPatch]
    public static class PickableItemOnUpdateDeterministicSortPatch
    {
        public static MethodBase TargetMethod()
        {
            Type tPick = GameBridge.TypePickableItem ?? GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_PickableItem);
            return tPick != null ? AccessTools.DeclaredMethod(tPick, "OnUpdate", Type.EmptyTypes) : null;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            DeterministicSpatialSortTranspilerHelper.InsertSortPickableAfterGetEntitiesInCircle(
                instructions, label: "PickableItem.OnUpdate");
    }

    /// <summary>
    /// Replaces DXEntity.SceneChanged(DXScene)'s raw index loop over _Components with a
    /// reentrancy-safe snapshot dispatcher. When a component's OnSceneAdded/OnSceneRemoved
    /// mutates or reorders _Components mid-loop (e.g. CInfected calling RemoveComponent or
    /// CGeologyStyleThemed calling AddComponent which runs List.Sort), raw index iteration
    /// skips subsequent components such as CResourceGenerator.OnSceneAdded() — leaving
    /// CResourceGenerator's cached CSelectable null and crashing in UpdateSceneObject() — or
    /// throws NullReferenceException if RemoveComponent empties and nulls _Components.
    /// </summary>
    [HarmonyPatch]
    public static class DXEntitySceneChangedMutationSafePatch
    {
        private static readonly MethodInfo MethodHasComponents =
            AccessTools.PropertyGetter(typeof(DXEntity), "HasComponents");

        private static readonly FieldInfo FieldComponents =
            AccessTools.Field(typeof(DXEntity), "_Components");

        private static readonly MethodInfo MethodCompSceneChanged =
            AccessTools.DeclaredMethod(typeof(DXComponent), "SceneChanged", new[] { typeof(DXScene) });

        private static readonly MethodInfo MethodDispatch =
            AccessTools.DeclaredMethod(
                typeof(DXEntitySceneChangedMutationSafePatch),
                nameof(DispatchComponentsSceneChanged),
                new[] { typeof(DXEntity), typeof(DXScene) });

        private static Func<DXEntity, List<DXComponent>> _getComponents;
        private static Action<DXComponent, DXScene> _invokeCompSceneChanged;

        [ThreadStatic]
        private static Stack<List<DXComponent>> _snapshotPool;

        public static MethodBase TargetMethod() =>
            AccessTools.DeclaredMethod(typeof(DXEntity), "SceneChanged", new[] { typeof(DXScene) });

        private static Func<DXEntity, List<DXComponent>> GetComponentsAccessor()
        {
            if (_getComponents != null || FieldComponents == null)
                return _getComponents;

            var dm = new DynamicMethod(
                "TABCoop_DXEntity_GetComponents",
                typeof(List<DXComponent>),
                new[] { typeof(DXEntity) },
                typeof(DXEntitySceneChangedMutationSafePatch).Module,
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, FieldComponents);
            il.Emit(OpCodes.Ret);
            _getComponents = (Func<DXEntity, List<DXComponent>>)dm.CreateDelegate(typeof(Func<DXEntity, List<DXComponent>>));
            return _getComponents;
        }

        private static Action<DXComponent, DXScene> GetComponentSceneChangedInvoker()
        {
            if (_invokeCompSceneChanged != null || MethodCompSceneChanged == null)
                return _invokeCompSceneChanged;

            var dm = new DynamicMethod(
                "TABCoop_DXComponent_SceneChanged",
                typeof(void),
                new[] { typeof(DXComponent), typeof(DXScene) },
                typeof(DXEntitySceneChangedMutationSafePatch).Module,
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, MethodCompSceneChanged);
            il.Emit(OpCodes.Ret);
            _invokeCompSceneChanged = (Action<DXComponent, DXScene>)dm.CreateDelegate(typeof(Action<DXComponent, DXScene>));
            return _invokeCompSceneChanged;
        }

        public static void DispatchComponentsSceneChanged(DXEntity entity, DXScene scene)
        {
            if (entity == null)
                return;

            // Doc 29 #35 cleanup: Release any active death-bounce render lift as soon as an
            // entity leaves the scene (covers Dispose(), DXEntityPool.Free() under/over cap,
            // and direct RemoveFromScene() without waiting for pool reuse or GC).
            if (scene == null)
                SpriteDeathLiftIsolationPatch.ClearDeathLift(entity);

            var getComps = GetComponentsAccessor();
            var invokeSceneChanged = GetComponentSceneChangedInvoker();
            if (getComps == null || invokeSceneChanged == null)
                return;

            List<DXComponent> live = getComps(entity);
            if (live == null || live.Count == 0)
                return;

            var pool = _snapshotPool ?? (_snapshotPool = new Stack<List<DXComponent>>());
            List<DXComponent> snapshot = pool.Count > 0 ? pool.Pop() : new List<DXComponent>(live.Count);
            try
            {
                for (int i = 0; i < live.Count; i++)
                {
                    DXComponent c = live[i];
                    if (c != null)
                        snapshot.Add(c);
                }

                for (int i = 0; i < snapshot.Count; i++)
                {
                    DXComponent comp = snapshot[i];
                    List<DXComponent> currentLive = getComps(entity);
                    if (currentLive == null || !ReferenceEquals(comp.Entity, entity) || !currentLive.Contains(comp))
                        continue;

                    invokeSceneChanged(comp, scene);
                }
            }
            finally
            {
                snapshot.Clear();
                if (pool.Count < 16)
                    pool.Push(snapshot);
            }
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            if (MethodHasComponents == null || FieldComponents == null || MethodCompSceneChanged == null || MethodDispatch == null)
            {
                ModLogger.Warn("[DXEntitySceneChanged] Missing reflection targets; skipping transpiler.");
                return original;
            }

            var patched = new List<CodeInstruction>(original.Count);
            int replacedLoops = 0;

            for (int i = 0; i < original.Count; i++)
            {
                if (i + 7 < original.Count &&
                    original[i].opcode == OpCodes.Ldarg_0 &&
                    original[i + 1].opcode == OpCodes.Call && Equals(original[i + 1].operand, MethodHasComponents) &&
                    (original[i + 2].opcode == OpCodes.Brfalse || original[i + 2].opcode == OpCodes.Brfalse_S) &&
                    original[i + 2].operand is Label afterLoopLabel)
                {
                    int loopEnd = -1;
                    bool sawSceneChangedCall = false;
                    int limit = Math.Min(original.Count - 1, i + 32);
                    for (int k = i + 3; k < limit; k++)
                    {
                        if ((original[k].opcode == OpCodes.Callvirt || original[k].opcode == OpCodes.Call) &&
                            Equals(original[k].operand, MethodCompSceneChanged))
                        {
                            sawSceneChangedCall = true;
                        }

                        if (sawSceneChangedCall &&
                            (original[k].opcode == OpCodes.Blt || original[k].opcode == OpCodes.Blt_S) &&
                            original[k + 1].labels != null &&
                            original[k + 1].labels.Contains(afterLoopLabel))
                        {
                            loopEnd = k;
                            break;
                        }
                    }

                    if (loopEnd > i + 3 && !HasExternalBranchIntoRange(original, i + 1, loopEnd))
                    {
                        patched.Add(original[i]);
                        patched.Add(new CodeInstruction(OpCodes.Ldarg_1));
                        patched.Add(new CodeInstruction(OpCodes.Call, MethodDispatch));
                        replacedLoops++;
                        i = loopEnd;
                        continue;
                    }
                }

                patched.Add(original[i]);
            }

            if (replacedLoops != 2)
            {
                ModLogger.Warn($"[DXEntitySceneChanged] Unexpected component-loop match count={replacedLoops} (expected 2); leaving original IL untouched.");
                return original;
            }

            return patched;
        }

        private static bool HasExternalBranchIntoRange(List<CodeInstruction> code, int startInclusive, int endInclusive)
        {
            var internalLabels = new HashSet<Label>();
            for (int m = startInclusive; m <= endInclusive; m++)
            {
                var labels = code[m].labels;
                if (labels == null) continue;
                for (int l = 0; l < labels.Count; l++)
                    internalLabels.Add(labels[l]);
            }

            if (internalLabels.Count == 0)
                return false;

            for (int m = 0; m < code.Count; m++)
            {
                if (m >= startInclusive && m <= endInclusive)
                    continue;

                object op = code[m].operand;
                if (op is Label target && internalLabels.Contains(target))
                    return true;

                if (op is Label[] targets)
                {
                    for (int t = 0; t < targets.Length; t++)
                    {
                        if (internalLabels.Contains(targets[t]))
                            return true;
                    }
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Prevents ZX.Commands.Build's 200ms render-frame DXClip drop animation from rebuilding a Gate's
    /// 3 static Chipmunk2D bodies on every render frame (OnAdvance / OnFinished), which otherwise
    /// increments native cpSpace-&gt;shapeIDCounter by +3 per render frame according to local FPS and
    /// permanently diverges cpShape-&gt;hashid / cpArbiter collision solve order across peers.
    /// </summary>
    [HarmonyPatch]
    public static class GatePhysicsRebuildIsolationPatch
    {
        private sealed class GatePhysicsState
        {
            public Rectangle LastArea;
            public bool LastRotated;
        }

        private static readonly object _stateLock = new object();
        private static readonly ConditionalWeakTable<DXEntity, GatePhysicsState> _gateStates =
            new ConditionalWeakTable<DXEntity, GatePhysicsState>();

        private static bool _accessorsInit;
        private static Func<DXEntity, DXPhysicBody> _getPillarA;
        private static Func<DXEntity, DXPhysicBody> _getPillarB;
        private static Func<DXEntity, bool> _getIsRotated;
        private static FieldInfo _fPillarA;
        private static FieldInfo _fPillarB;
        private static MethodInfo _mGetIsRotated;

        public static MethodBase TargetMethod()
        {
            GameBridge.ResolveGatePhysicsRebuildTargets(
                out MethodInfo rebuildMethod,
                out _fPillarA,
                out _fPillarB,
                out _mGetIsRotated);
            return rebuildMethod;
        }

        private static void EnsureAccessors(Type gateType)
        {
            if (_accessorsInit) return;
            _accessorsInit = true;
            if (_fPillarA == null || _fPillarB == null || _mGetIsRotated == null)
            {
                GameBridge.ResolveGatePhysicsRebuildTargets(
                    out _,
                    out _fPillarA,
                    out _fPillarB,
                    out _mGetIsRotated);
            }
            if (gateType == null || _fPillarA == null || _fPillarB == null || _mGetIsRotated == null)
                return;

            try
            {
                var dmA = new DynamicMethod("TABCoop_Gate_GetPillarA", typeof(DXPhysicBody), new[] { typeof(DXEntity) },
                    typeof(GatePhysicsRebuildIsolationPatch).Module, skipVisibility: true);
                var ilA = dmA.GetILGenerator();
                ilA.Emit(OpCodes.Ldarg_0);
                ilA.Emit(OpCodes.Castclass, gateType);
                ilA.Emit(OpCodes.Ldfld, _fPillarA);
                ilA.Emit(OpCodes.Ret);
                _getPillarA = (Func<DXEntity, DXPhysicBody>)dmA.CreateDelegate(typeof(Func<DXEntity, DXPhysicBody>));

                var dmB = new DynamicMethod("TABCoop_Gate_GetPillarB", typeof(DXPhysicBody), new[] { typeof(DXEntity) },
                    typeof(GatePhysicsRebuildIsolationPatch).Module, skipVisibility: true);
                var ilB = dmB.GetILGenerator();
                ilB.Emit(OpCodes.Ldarg_0);
                ilB.Emit(OpCodes.Castclass, gateType);
                ilB.Emit(OpCodes.Ldfld, _fPillarB);
                ilB.Emit(OpCodes.Ret);
                _getPillarB = (Func<DXEntity, DXPhysicBody>)dmB.CreateDelegate(typeof(Func<DXEntity, DXPhysicBody>));

                var dmR = new DynamicMethod("TABCoop_Gate_GetIsRotated", typeof(bool), new[] { typeof(DXEntity) },
                    typeof(GatePhysicsRebuildIsolationPatch).Module, skipVisibility: true);
                var ilR = dmR.GetILGenerator();
                ilR.Emit(OpCodes.Ldarg_0);
                ilR.Emit(OpCodes.Castclass, gateType);
                ilR.Emit(OpCodes.Callvirt, _mGetIsRotated);
                ilR.Emit(OpCodes.Ret);
                _getIsRotated = (Func<DXEntity, bool>)dmR.CreateDelegate(typeof(Func<DXEntity, bool>));
            }
            catch
            {
                _getPillarA = null;
                _getPillarB = null;
                _getIsRotated = null;
            }
        }

        [HarmonyPrefix]
        public static bool Prefix(DXEntity __instance)
        {
            if (!LockstepClock.IsDeterministicModeActive || __instance == null)
                return true;

            if (__instance.Disposed || __instance.SceneObject == null || __instance.SceneObject.Scene == null)
                return false;

            EnsureAccessors(_fPillarA?.DeclaringType ?? __instance.GetType());

            DXPhysicBody pillarA = _getPillarA != null ? _getPillarA(__instance) : (_fPillarA?.GetValue(__instance) as DXPhysicBody);
            DXPhysicBody pillarB = _getPillarB != null ? _getPillarB(__instance) : (_fPillarB?.GetValue(__instance) as DXPhysicBody);
            bool pillarsAlive = pillarA != null && pillarA.Handle != IntPtr.Zero
                && pillarB != null && pillarB.Handle != IntPtr.Zero;

            Rectangle area = __instance.CellArea;
            bool rotated = _getIsRotated != null
                ? _getIsRotated(__instance)
                : (_mGetIsRotated != null && (bool)_mGetIsRotated.Invoke(__instance, null));

            lock (_stateLock)
            {
                if (_gateStates.TryGetValue(__instance, out GatePhysicsState state))
                {
                    if (pillarsAlive && state.LastArea == area && state.LastRotated == rotated)
                        return false;

                    state.LastArea = area;
                    state.LastRotated = rotated;
                }
                else
                {
                    _gateStates.Add(__instance, new GatePhysicsState
                    {
                        LastArea = area,
                        LastRotated = rotated
                    });
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Prevents vanilla Build's 200ms drop-in DXClip callbacks (OnAdvance / OnFinished) from invoking
    /// Gate.#=zjW0eE04hU68t() after a Gate has been removed from the scene or disposed (e.g. cancelled
    /// or overwritten during Wall/Gate/Tower placement). Without this guard, Gate.#=zjW0eE04hU68t()
    /// only checks SceneObject != null and calls #=z79Okis774X8C.AddToScene(), leaking a ghost door
    /// DXObject tagged with the dead Gate that intercepts clicks and cannot be selected or demolished.
    /// </summary>
    [HarmonyPatch]
    public static class GateVisualUpdateIsolationPatch
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.ResolveGateVisualUpdateMethod();
        }

        [HarmonyPrefix]
        public static bool Prefix(DXEntity __instance)
        {
            if (__instance == null || __instance.Disposed || !__instance.InScene)
                return false;
            return true;
        }
    }

    /// <summary>
    /// Prevents deferred Build DXClip OnFinished / CWall.OnSceneAdded FinishFrame callbacks from running
    /// CWall.#=zeQ_RfOvz5lzF() on a Wall/Gate/Tower that has already been removed from the scene or
    /// disposed, which otherwise re-creates orphaned wall-connector DXObjects tagged with the dead entity.
    /// </summary>
    [HarmonyPatch]
    public static class CWallRefreshVisualGuardPatch
    {
        public static MethodBase TargetMethod()
        {
            return GameBridge.ResolveCWallRefreshVisualMethod();
        }

        [HarmonyPrefix]
        public static bool Prefix(DXComponent __instance)
        {
            if (__instance == null)
                return false;
            DXEntity ent = __instance.Entity;
            if (ent == null || ent.Disposed || !ent.InScene)
                return false;
            return true;
        }
    }

    /// <summary>
    /// Transpiles ZXBehaviour's call site to CUnitsHolder.EnterUnit (since EnterUnit itself has an
    /// Eazfuscator catch-when block that MonoMod cannot rewrite directly). When entering a tower in
    /// deterministic mode, immediately sets PhysicsDisabled = true, disposes the dynamic body, and
    /// runs LayoutUnits + LastPosition sync on the same logic tick rather than waiting for deferred
    /// DXPhysicWorld.Invoke / InvokeOnStartFrame callbacks.
    /// </summary>
    [HarmonyPatch]
    public static class CUnitsHolderEnterUnitDeterministicPatch
    {
        private static MethodInfo _mEnterUnit;
        private static MethodInfo _mLayoutUnits;
        private static bool _methodsResolved;

        internal static MethodInfo ResolveEnterUnitMethod()
        {
            Type tHolder = GameBridge.TypeCUnitsHolder ?? GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CUnitsHolder);
            if (tHolder == null)
                return null;

            MethodInfo matched = null;
            const BindingFlags Flags = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (MethodInfo m in tHolder.GetMethods(Flags))
            {
                if (m.ReturnType != typeof(bool))
                    continue;
                if (m.Name.StartsWith("<", StringComparison.Ordinal))
                    continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length != 1 || ps[0].ParameterType != typeof(DXEntity))
                    continue;
                if (matched != null)
                    return null;
                matched = m;
            }
            return matched;
        }

        private static void EnsureMethodsResolved()
        {
            if (_methodsResolved)
                return;
            _methodsResolved = true;
            _mEnterUnit = ResolveEnterUnitMethod();
            Type tHolder = GameBridge.TypeCUnitsHolder ?? _mEnterUnit?.DeclaringType;
            if (tHolder != null)
                _mLayoutUnits = AccessTools.Method(tHolder, ObfuscatedSymbols.Method_CUnitsHolder_LayoutUnits, Type.EmptyTypes);
        }

        public static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo enterMethod = ResolveEnterUnitMethod();
            if (enterMethod == null)
                yield break;

            Type tBehav = GameBridge.GameAssembly?.GetType("ZX.Behaviours.ZXBehaviour");
            if (tBehav == null)
                yield break;

            var candidateTypes = new List<Type> { tBehav };
            candidateTypes.AddRange(tBehav.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic));

            const BindingFlags Flags = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (Type ct in candidateTypes)
            {
                foreach (MethodInfo m in ct.GetMethods(Flags))
                {
                    if (m == null || m.IsAbstract || m.ContainsGenericParameters)
                        continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length != 1 || m.ReturnType.Name != "IARes")
                        continue;

                    List<CodeInstruction> ins;
                    try { ins = PatchProcessor.GetOriginalInstructions(m); }
                    catch { continue; }
                    if (ins == null)
                        continue;

                    for (int i = 0; i < ins.Count; i++)
                    {
                        var ci = ins[i];
                        if ((ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call)
                            && ci.operand is MethodInfo called
                            && called == enterMethod)
                        {
                            yield return m;
                            break;
                        }
                    }
                }
            }
        }

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo enterMethod = ResolveEnterUnitMethod();
            MethodInfo wrapper = AccessTools.Method(typeof(CUnitsHolderEnterUnitDeterministicPatch), nameof(EnterUnitWithDeterministicCleanup));
            if (enterMethod == null || wrapper == null)
            {
                foreach (var ci in instructions)
                    yield return ci;
                yield break;
            }

            foreach (var ci in instructions)
            {
                if ((ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call)
                    && ci.operand is MethodInfo called
                    && called == enterMethod)
                {
                    var repl = new CodeInstruction(OpCodes.Call, wrapper);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                }
                else
                {
                    yield return ci;
                }
            }
        }

        public static bool EnterUnitWithDeterministicCleanup(DXComponent holder, DXEntity unit)
        {
            EnsureMethodsResolved();
            if (holder == null || _mEnterUnit == null)
                return false;

            bool entered = (bool)_mEnterUnit.Invoke(holder, new object[] { unit });
            if (!entered || !LockstepClock.IsDeterministicModeActive || unit == null || unit.Disposed)
                return entered;

            DXEntity tower = holder.Entity;
            if (tower == null || tower.Disposed || !GameBridge.HasInsideBuildingComponent(unit))
                return entered;

            unit.PhysicsDisabled = true;
            DXPhysicBody body = unit.Body;
            if (body != null && body.Handle != IntPtr.Zero)
            {
                lock (DXPhysicWorld.Sync)
                {
                    body = unit.Body;
                    if (body != null && body.Handle != IntPtr.Zero)
                        body.Dispose();
                }
            }

            if (_mLayoutUnits != null)
            {
                try { _mLayoutUnits.Invoke(holder, null); }
                catch (Exception ex) { ModLogger.Warn($"[LockstepClock] CUnitsHolder immediate layout failed: {ex.Message}"); }
            }

            unit.LastPosition = unit.Position;
            return true;
        }
    }

    /// <summary>
    /// Doc 29 #21: Routes the cosmetic venom-splat scale draw inside Proyectile.Impact
    /// (DXRandom.Global.NextFloat(2f, 3.8f)) to the local render stream so visual VFX
    /// never touches any simulation PRNG stream.
    /// </summary>
    [HarmonyPatch]
    public static class ProyectileVenomVfxRngIsolationPatch
    {
        public static MethodBase TargetMethod()
        {
            Type tProj = GameBridge.GameAssembly?.GetType("ZX.Entities.Proyectile");
            return tProj != null
                ? AccessTools.Method(tProj, ObfuscatedSymbols.Method_Proyectile_Impact, Type.EmptyTypes)
                : null;
        }

        public static DXRandom GetVenomVfxRandom()
        {
            return LockstepClock.IsDeterministicModeActive
                ? LockstepClock.GetRenderGlobalRandom()
                : DXRandom.Global;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo mGetGlobal = AccessTools.PropertyGetter(typeof(DXRandom), nameof(DXRandom.Global));
            MethodInfo mReplacement = AccessTools.Method(typeof(ProyectileVenomVfxRngIsolationPatch), nameof(GetVenomVfxRandom));
            var list = new List<CodeInstruction>(instructions);
            if (mGetGlobal == null || mReplacement == null)
                return list;

            int replaced = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if ((list[i].opcode == OpCodes.Call || list[i].opcode == OpCodes.Callvirt)
                    && list[i].operand is MethodInfo mi
                    && mi == mGetGlobal)
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = mReplacement;
                    replaced++;
                }
            }

            if (replaced != 1)
                ModLogger.Warn($"[LockstepClock] ProyectileVenomVfxRngIsolationPatch expected 1 DXRandom.Global site, got {replaced}.");
            return list;
        }
    }

    /// <summary>
    /// Doc 29 #10: Isolates ZXEntity.DetectCellWithActivity() noise-threshold draws into a
    /// dedicated per-entity RngDomainTag.NoiseActivityDetect stream so noise checks neither touch
    /// shared global RNG nor collide with CInfectionNest.GenerateUnits (EntityUpdate, drawIdx=1).
    /// </summary>
    [HarmonyPatch]
    public static class ScopedNoiseActivityRngPatch
    {
        public static MethodBase TargetMethod()
        {
            Type tZx = GameBridge.TypeZXEntity ?? GameBridge.GameAssembly?.GetType("ZX.Entities.ZXEntity");
            return tZx != null
                ? AccessTools.Method(tZx, ObfuscatedSymbols.Method_ZXEntity_DetectCellWithActivity, Type.EmptyTypes)
                : null;
        }

        [HarmonyPrefix]
        public static void Prefix(DXEntity __instance, out bool __state)
        {
            __state = false;
            if (!LockstepClock.IsDeterministicModeActive || __instance == null)
                return;

            ulong id = __instance.ID;
            if (id == 0UL || (id & 0x8000000000000000UL) != 0UL)
                return;

            LockstepClock.PushRngScope(id, LockstepClock.RngDomainTag.NoiseActivityDetect);
            __state = true;
        }

        [HarmonyFinalizer]
        public static void Finalizer(bool __state)
        {
            if (__state)
                LockstepClock.PopRngScope();
        }
    }

    /// <summary>
    /// Doc 29 #35: Prevents CSprite's render-thread death bounce animation from mutating logical
    /// DXEntity.H. Stores a lock-free render-only DeathDrawingLift per entity with an epoch-scoped
    /// atomic active counter and finalizer fallback so off-screen/pooled/GC'd corpses never leak
    /// the counter or introduce lock contention on parallel EventOnUpdateSceneObjectParallel.
    /// </summary>
    [HarmonyPatch]
    public static class SpriteDeathLiftIsolationPatch
    {
        private sealed class EpochState
        {
            public readonly ConditionalWeakTable<DXEntity, LiftBox> Table =
                new ConditionalWeakTable<DXEntity, LiftBox>();
            public int ActiveCount;
        }

        private sealed class LiftBox
        {
            public readonly EpochState Owner;
            public float Value;
            public int Active; // 0 or 1, updated strictly via Interlocked.Exchange
            public volatile bool UpdatedThisPass;

            public LiftBox(EpochState owner)
            {
                Owner = owner;
            }

            ~LiftBox()
            {
                if (Interlocked.Exchange(ref Active, 0) == 1)
                    Interlocked.Decrement(ref Owner.ActiveCount);
            }
        }

        private static volatile EpochState _state = new EpochState();

        internal static int ActiveDeathLiftCountForTest => Volatile.Read(ref _state.ActiveCount);

        internal static void Reset()
        {
            _state = new EpochState();
        }

        internal static void ClearDeathLift(DXEntity entity)
        {
            if (entity == null)
                return;

            EpochState st = _state;
            if (Volatile.Read(ref st.ActiveCount) <= 0)
                return;

            if (st.Table.TryGetValue(entity, out LiftBox box) && Interlocked.Exchange(ref box.Active, 0) == 1)
            {
                box.Value = 0f;
                box.UpdatedThisPass = false;
                Interlocked.Decrement(ref box.Owner.ActiveCount);
            }
        }

        public static void SetDeathDrawingLift(DXEntity entity, float lift)
        {
            if (entity == null)
                return;

            if (!LockstepClock.IsDeterministicModeActive)
            {
                entity.H = lift;
                return;
            }

            EpochState st = _state;
            LiftBox box = st.Table.GetValue(entity, _ => new LiftBox(st));
            box.Value = lift;
            box.UpdatedThisPass = true;
            if (Interlocked.Exchange(ref box.Active, 1) == 0)
                Interlocked.Increment(ref box.Owner.ActiveCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float GetDeathDrawingLift(DXEntity entity)
        {
            if (entity == null || !LockstepClock.IsDeterministicModeActive)
                return 0f;

            EpochState st = _state;
            if (Volatile.Read(ref st.ActiveCount) <= 0)
                return 0f;

            return st.Table.TryGetValue(entity, out LiftBox box) && Volatile.Read(ref box.Active) != 0
                ? box.Value
                : 0f;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float GetRenderHInterpolated(DXEntity entity)
        {
            if (entity == null)
                return 0f;
            return entity.HInterpolated + GetDeathDrawingLift(entity);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float GetRenderH(DXEntity entity)
        {
            if (entity == null)
                return 0f;
            return entity.H + GetDeathDrawingLift(entity);
        }

        internal static MethodInfo ResolveSpriteUpdateMethod()
        {
            Type tSprite = GameBridge.GameAssembly?.GetType("ZX.Components.CSprite");
            MethodInfo mSetH = AccessTools.PropertySetter(typeof(DXEntity), nameof(DXEntity.H));
            if (tSprite == null || mSetH == null)
                return null;

            MethodInfo matched = null;
            const BindingFlags Flags = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (MethodInfo m in tSprite.GetMethods(Flags))
            {
                if (m == null || m.IsAbstract || m.ContainsGenericParameters || m.GetParameters().Length != 0)
                    continue;
                List<CodeInstruction> ins;
                try { ins = PatchProcessor.GetOriginalInstructions(m); }
                catch { continue; }
                if (ins == null)
                    continue;

                bool callsSetH = false;
                for (int i = 0; i < ins.Count; i++)
                {
                    if ((ins[i].opcode == OpCodes.Callvirt || ins[i].opcode == OpCodes.Call)
                        && ins[i].operand is MethodInfo mi
                        && mi == mSetH)
                    {
                        callsSetH = true;
                        break;
                    }
                }
                if (callsSetH)
                {
                    if (matched != null)
                        return null;
                    matched = m;
                }
            }
            return matched;
        }

        public static MethodBase TargetMethod() => ResolveSpriteUpdateMethod();

        [HarmonyPrefix]
        public static void Prefix(DXComponent __instance, out object __state)
        {
            __state = null;
            if (!LockstepClock.IsDeterministicModeActive || __instance == null)
                return;

            EpochState st = _state;
            if (Volatile.Read(ref st.ActiveCount) <= 0)
                return;

            DXEntity ent = __instance.Entity;
            if (ent == null)
                return;

            if (st.Table.TryGetValue(ent, out LiftBox box) && Volatile.Read(ref box.Active) != 0)
            {
                box.UpdatedThisPass = false;
                __state = box;
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(object __state)
        {
            if (!(__state is LiftBox box))
                return;

            if (!box.UpdatedThisPass && Interlocked.Exchange(ref box.Active, 0) == 1)
            {
                box.Value = 0f;
                Interlocked.Decrement(ref box.Owner.ActiveCount);
            }
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo mSetH = AccessTools.PropertySetter(typeof(DXEntity), nameof(DXEntity.H));
            MethodInfo mGetHInterp = AccessTools.PropertyGetter(typeof(DXEntity), nameof(DXEntity.HInterpolated));
            MethodInfo mSetLift = AccessTools.Method(typeof(SpriteDeathLiftIsolationPatch), nameof(SetDeathDrawingLift));
            MethodInfo mGetRenderHInterp = AccessTools.Method(typeof(SpriteDeathLiftIsolationPatch), nameof(GetRenderHInterpolated));
            var list = new List<CodeInstruction>(instructions);
            if (mSetH == null || mGetHInterp == null || mSetLift == null || mGetRenderHInterp == null)
                return list;

            int setCount = 0;
            int getCount = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if ((list[i].opcode == OpCodes.Callvirt || list[i].opcode == OpCodes.Call)
                    && list[i].operand is MethodInfo mi)
                {
                    if (mi == mSetH)
                    {
                        list[i].opcode = OpCodes.Call;
                        list[i].operand = mSetLift;
                        setCount++;
                    }
                    else if (mi == mGetHInterp)
                    {
                        list[i].opcode = OpCodes.Call;
                        list[i].operand = mGetRenderHInterp;
                        getCount++;
                    }
                }
            }

            if (setCount != 1 || getCount < 1)
                ModLogger.Warn($"[LockstepClock] SpriteDeathLiftIsolationPatch matched unexpected sites (setH={setCount}, getHInterp={getCount}).");
            return list;
        }
    }

    /// <summary>
    /// Doc 29 #35 companion patch: Makes CShadow's render transform read the combined
    /// logical H + render-only DeathDrawingLift so shadow bounce matches sprite bounce visually.
    /// </summary>
    [HarmonyPatch]
    public static class CShadowDeathLiftIsolationPatch
    {
        internal static MethodInfo ResolveShadowUpdateMethod()
        {
            Type tShadow = GameBridge.GameAssembly?.GetType("ZX.Components.CShadow");
            MethodInfo mGetHInterp = AccessTools.PropertyGetter(typeof(DXEntity), nameof(DXEntity.HInterpolated));
            if (tShadow == null || mGetHInterp == null)
                return null;

            MethodInfo matched = null;
            const BindingFlags Flags = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (MethodInfo m in tShadow.GetMethods(Flags))
            {
                if (m == null || m.IsAbstract || m.ContainsGenericParameters || m.GetParameters().Length != 0)
                    continue;
                List<CodeInstruction> ins;
                try { ins = PatchProcessor.GetOriginalInstructions(m); }
                catch { continue; }
                if (ins == null)
                    continue;

                bool callsGetHInterp = false;
                for (int i = 0; i < ins.Count; i++)
                {
                    if ((ins[i].opcode == OpCodes.Callvirt || ins[i].opcode == OpCodes.Call)
                        && ins[i].operand is MethodInfo mi
                        && mi == mGetHInterp)
                    {
                        callsGetHInterp = true;
                        break;
                    }
                }
                if (callsGetHInterp)
                {
                    if (matched != null)
                        return null;
                    matched = m;
                }
            }
            return matched;
        }

        public static MethodBase TargetMethod() => ResolveShadowUpdateMethod();

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo mGetH = AccessTools.PropertyGetter(typeof(DXEntity), nameof(DXEntity.H));
            MethodInfo mGetHInterp = AccessTools.PropertyGetter(typeof(DXEntity), nameof(DXEntity.HInterpolated));
            MethodInfo mRenderH = AccessTools.Method(typeof(SpriteDeathLiftIsolationPatch), nameof(SpriteDeathLiftIsolationPatch.GetRenderH));
            MethodInfo mRenderHInterp = AccessTools.Method(typeof(SpriteDeathLiftIsolationPatch), nameof(SpriteDeathLiftIsolationPatch.GetRenderHInterpolated));
            var list = new List<CodeInstruction>(instructions);
            if (mGetH == null || mGetHInterp == null || mRenderH == null || mRenderHInterp == null)
                return list;

            int hCount = 0;
            int hiCount = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if ((list[i].opcode == OpCodes.Callvirt || list[i].opcode == OpCodes.Call)
                    && list[i].operand is MethodInfo mi)
                {
                    if (mi == mGetH)
                    {
                        list[i].opcode = OpCodes.Call;
                        list[i].operand = mRenderH;
                        hCount++;
                    }
                    else if (mi == mGetHInterp)
                    {
                        list[i].opcode = OpCodes.Call;
                        list[i].operand = mRenderHInterp;
                        hiCount++;
                    }
                }
            }

            if (hCount != 1 || hiCount != 1)
                ModLogger.Warn($"[LockstepClock] CShadowDeathLiftIsolationPatch matched unexpected sites (getH={hCount}, getHInterp={hiCount}).");
            return list;
        }
    }

    /// <summary>
    /// Doc 29 #38: Prevents DXComponentVisual.UpdateArea() in Free2D perspective mode from
    /// writing render DXObject.Area back into logical DXEntity.Area during deterministic mode.
    /// </summary>
    [HarmonyPatch(typeof(DXComponentVisual), "UpdateArea", new[] { typeof(DXObject) })]
    public static class DXComponentVisualUpdateAreaGuardPatch
    {
        public static void SetEntityAreaGuarded(DXEntity entity, RectangleF area)
        {
            if (entity == null || LockstepClock.IsDeterministicModeActive)
                return;
            entity.Area = area;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo mSetArea = AccessTools.PropertySetter(typeof(DXEntity), nameof(DXEntity.Area));
            MethodInfo mReplacement = AccessTools.Method(typeof(DXComponentVisualUpdateAreaGuardPatch), nameof(SetEntityAreaGuarded));
            var list = new List<CodeInstruction>(instructions);
            if (mSetArea == null || mReplacement == null)
                return list;

            int replaced = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if ((list[i].opcode == OpCodes.Callvirt || list[i].opcode == OpCodes.Call)
                    && list[i].operand is MethodInfo mi
                    && mi == mSetArea)
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = mReplacement;
                    replaced++;
                }
            }

            if (replaced != 1)
                ModLogger.Warn($"[LockstepClock] DXComponentVisualUpdateAreaGuardPatch expected 1 DXEntity.set_Area site, got {replaced}.");
            return list;
        }
    }

    /// <summary>
    /// Doc 29 #39 (part 1): Suppresses CommandCenter.OnUpdateSceneObject() render-thread mutation
    /// of ZXLevelState.ShowFullMap when deterministic mode is active; logic-tick ownership moves to
    /// CommandCenterTelescopeLogicSyncPatch.
    /// </summary>
    [HarmonyPatch]
    public static class CommandCenterTelescopeRenderGuardPatch
    {
        private static MethodInfo _mSetShowFullMap;

        public static MethodBase TargetMethod()
        {
            Type tCc = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CommandCenter);
            return tCc != null ? AccessTools.DeclaredMethod(tCc, "OnUpdateSceneObject", Type.EmptyTypes) : null;
        }

        public static void SetShowFullMapFromRenderGuarded(object levelState, bool value)
        {
            if (LockstepClock.IsDeterministicModeActive || levelState == null)
                return;
            Type lsType = levelState.GetType();
            if (_mSetShowFullMap == null || _mSetShowFullMap.DeclaringType != lsType)
                _mSetShowFullMap = lsType.GetProperty("ShowFullMap", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetSetMethod(true);
            _mSetShowFullMap?.Invoke(levelState, new object[] { value });
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            Type tLs = GameBridge.GameAssembly?.GetType("ZX.ZXLevelState");
            MethodInfo mSetShow = tLs?.GetProperty("ShowFullMap", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetSetMethod(true);
            MethodInfo mReplacement = AccessTools.Method(typeof(CommandCenterTelescopeRenderGuardPatch), nameof(SetShowFullMapFromRenderGuarded));
            var list = new List<CodeInstruction>(instructions);
            if (mSetShow == null || mReplacement == null)
                return list;

            int replaced = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if ((list[i].opcode == OpCodes.Callvirt || list[i].opcode == OpCodes.Call)
                    && list[i].operand is MethodInfo mi
                    && mi == mSetShow)
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = mReplacement;
                    replaced++;
                }
            }

            if (replaced != 1)
                ModLogger.Warn($"[LockstepClock] CommandCenterTelescopeRenderGuardPatch expected 1 set_ShowFullMap site, got {replaced}.");
            return list;
        }
    }

    /// <summary>
    /// Doc 29 #39 (part 2): Commits ZXLevelState.ShowFullMap = true deterministically inside
    /// CommandCenter.OnUpdate() whenever TelescopeEnabled &amp;&amp; !IsBeingBuilt, replacing the
    /// render-dependent OnUpdateSceneObject() write.
    /// </summary>
    [HarmonyPatch]
    public static class CommandCenterTelescopeLogicSyncPatch
    {
        public static MethodBase TargetMethod()
        {
            Type tCc = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CommandCenter);
            return tCc != null ? AccessTools.DeclaredMethod(tCc, "OnUpdate", Type.EmptyTypes) : null;
        }

        [HarmonyPostfix]
        public static void Postfix(DXEntity __instance)
        {
            if (!LockstepClock.IsDeterministicModeActive || DXGame.IsInDesigner || __instance == null || __instance.Disposed || !__instance.InScene)
                return;
            if (GameBridge.GetLevelStateShowFullMap())
                return;

            if (GameBridge.GetCommandCenterTelescopeEnabled(__instance)
                && !GameBridge.IsBuildingBeingBuilt(__instance))
            {
                GameBridge.SetLevelStateShowFullMap(true);
            }
        }
    }

    /// <summary>
    /// Doc 29 #30: Completes deterministic tower-extraction state updates (PhysicsDisabled=false
    /// and CSelectable.Enabled=true; LayoutUnits already runs synchronously inside CUnitsHolder.ExtractUnit)
    /// immediately on the logic tick instead of waiting for render-frame InvokeOnStartFrame callbacks.
    /// Paired with EntityPhysicsDisabledInsideBuildingGuardPatch and SelectableEnabledInsideBuildingGuardPatch
    /// so stale deferred callbacks cannot corrupt a unit that re-enters a tower before the frame finishes.
    /// </summary>
    [HarmonyPatch]
    public static class CUnitsHolderExtractDeterministicPatch
    {
        private static MethodInfo _mGetUnitAtSlot;
        private static Type _tCSelectable;
        private static int _selectableTypeId = -1;
        private static PropertyInfo _pSelectableEnabled;
        private static bool _methodsResolved;

        internal static MethodInfo ResolveExtractSlotMethod()
        {
            Type tHolder = GameBridge.TypeCUnitsHolder ?? GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CUnitsHolder);
            if (tHolder == null)
                return null;

            MethodInfo matched = null;
            const BindingFlags Flags = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (MethodInfo m in tHolder.GetMethods(Flags))
            {
                if (m.ReturnType != typeof(void) || m.Name.StartsWith("<", StringComparison.Ordinal))
                    continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length != 2 || ps[0].ParameterType != typeof(int) || ps[1].ParameterType != typeof(bool))
                    continue;
                if (matched != null)
                    return null;
                matched = m;
            }
            return matched;
        }

        internal static MethodInfo ResolveGetUnitAtSlotMethod()
        {
            Type tHolder = GameBridge.TypeCUnitsHolder ?? GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CUnitsHolder);
            if (tHolder == null)
                return null;

            MethodInfo matched = null;
            const BindingFlags Flags = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (MethodInfo m in tHolder.GetMethods(Flags))
            {
                if (m.ReturnType != typeof(DXEntity) || m.Name.StartsWith("<", StringComparison.Ordinal))
                    continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length != 1 || ps[0].ParameterType != typeof(int))
                    continue;
                if (matched != null)
                    return null;
                matched = m;
            }
            return matched;
        }

        private static void EnsureResolved()
        {
            if (_methodsResolved)
                return;
            _methodsResolved = true;
            _mGetUnitAtSlot = ResolveGetUnitAtSlotMethod();
            _tCSelectable = GameBridge.GameAssembly?.GetType("ZX.Components.CSelectable");
            if (_tCSelectable != null)
            {
                _selectableTypeId = DXComponent.GetIDFromType(_tCSelectable);
                _pSelectableEnabled = _tCSelectable.GetProperty("Enabled", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
        }

        public static MethodBase TargetMethod() => ResolveExtractSlotMethod();

        [HarmonyPrefix]
        public static void Prefix(DXComponent __instance, int __0, out DXEntity __state)
        {
            __state = null;
            if (!LockstepClock.IsDeterministicModeActive || __instance == null)
                return;

            EnsureResolved();
            if (_mGetUnitAtSlot == null)
                return;

            try { __state = _mGetUnitAtSlot.Invoke(__instance, new object[] { __0 }) as DXEntity; }
            catch { __state = null; }
        }

        [HarmonyPostfix]
        public static void Postfix(DXComponent __instance, DXEntity __state)
        {
            if (!LockstepClock.IsDeterministicModeActive || __instance == null || __state == null || __state.Disposed)
                return;
            if (GameBridge.HasInsideBuildingComponent(__state))
                return;

            __state.PhysicsDisabled = false;
            if (_selectableTypeId >= 0 && _pSelectableEnabled != null)
            {
                DXComponent sel = __state.GetComponent(_selectableTypeId);
                if (sel != null)
                {
                    try { _pSelectableEnabled.SetValue(sel, true, null); }
                    catch { }
                }
            }
        }
    }

    /// <summary>
    /// Doc 29 #30 invariant guard: Prevents stale InvokeOnStartFrame tower-extraction callbacks
    /// from clearing PhysicsDisabled on a unit that is currently garrisoned (has CInsideBuilding).
    /// </summary>
    [HarmonyPatch(typeof(DXEntity), nameof(DXEntity.PhysicsDisabled), MethodType.Setter)]
    public static class EntityPhysicsDisabledInsideBuildingGuardPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(DXEntity __instance, bool __0)
        {
            if (!__0
                && LockstepClock.IsDeterministicModeActive
                && __instance != null
                && !__instance.Disposed
                && GameBridge.HasInsideBuildingComponent(__instance))
            {
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Doc 29 #30 invariant guard: Prevents stale InvokeOnStartFrame tower-extraction callbacks
    /// from re-enabling CSelectable on a unit that is currently garrisoned (has CInsideBuilding).
    /// </summary>
    [HarmonyPatch]
    public static class SelectableEnabledInsideBuildingGuardPatch
    {
        private static Type _tCSelectable;

        public static MethodBase TargetMethod()
        {
            _tCSelectable = GameBridge.GameAssembly?.GetType("ZX.Components.CSelectable");
            return _tCSelectable != null
                ? AccessTools.PropertySetter(_tCSelectable, "Enabled")
                : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(DXComponent __instance, bool __0)
        {
            if (__0
                && LockstepClock.IsDeterministicModeActive
                && __instance != null
                && (_tCSelectable == null || _tCSelectable.IsInstanceOfType(__instance))
                && __instance.Entity != null
                && !__instance.Entity.Disposed
                && GameBridge.HasInsideBuildingComponent(__instance.Entity))
            {
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Doc 29 #45: Releases DXWorldGrid pathfinding block bits deterministically at the exact
    /// Dispose() point for live static blockers (e.g., Wood/Stone Walls, Gates, and Structures)
    /// alongside DeleteBodySafe(), eliminating the 1-tick gap between synchronous/catchup command
    /// flushes and deferred async PreTick RemoveFromScene() callbacks. Deduplicated across all
    /// UpdateWorldGrid(bool) overrides (including ZX.Entities.Gate's double call during SceneChanged(null))
    /// via lock-free ConditionalWeakTable tracking (zero counter leakage on GC).
    /// </summary>
    [HarmonyPatch(typeof(DXEntity), nameof(DXEntity.Dispose), new Type[0])]
    public static class StaticEntityDisposeGridSyncPatch
    {
        private static volatile ConditionalWeakTable<DXEntity, object> _preCleared =
            new ConditionalWeakTable<DXEntity, object>();
        private static readonly object _marker = new object();

        internal static void Reset()
        {
            _preCleared = new ConditionalWeakTable<DXEntity, object>();
        }

        internal static bool IsPreCleared(DXEntity entity)
        {
            if (entity == null)
                return false;
            return _preCleared.TryGetValue(entity, out _);
        }

        internal static void ClearPreClearedFlag(DXEntity entity)
        {
            if (entity == null)
                return;
            _preCleared.Remove(entity);
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        public static void Prefix(DXEntity __instance, out bool __state)
        {
            // Doc 29 #35 cleanup: Release any active death-bounce render lift on entity disposal.
            if (__instance != null)
                SpriteDeathLiftIsolationPatch.ClearDeathLift(__instance);

            __state = LockstepClock.IsDeterministicModeActive
                && !LockstepClock.LoadingLevel
                && !LockstepClock.IsParallelLogicSubWorker
                && !Patches.Patch_DXEntity_Dispose_CleanupOwner.IsFinalizerLikeThread()
                && __instance != null
                && !__instance.Disposed
                && __instance.InScene
                && __instance.PhysicalType == DXBodyType.Static
                && __instance.PathfindingBlockMask != 0u
                && !GameBridge.IsBuildingInfected(__instance);
        }

        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        public static void Postfix(DXEntity __instance, bool __state)
        {
            if (!__state || __instance == null || !__instance.Disposed)
                return;
            if (!DXWorldGrid.Created || !DXWorldGrid.Initialized || DXWorldGrid.NCells <= 0)
                return;

            __instance.UpdateWorldGrid(add: false);
            _preCleared.GetValue(__instance, _ => _marker);
        }
    }

    /// <summary>
    /// Doc 29 #45 companion patch: Suppresses all redundant UpdateWorldGrid(false) calls inside
    /// delayed SceneChanged(null) (including ZX.Entities.Gate, which overrides UpdateWorldGrid
    /// without calling base and invokes it twice during SceneChanged(null)) after
    /// StaticEntityDisposeGridSyncPatch already cleared the entity's cells on Dispose().
    /// Uses positional __0 to support obfuscated override parameter names in vanilla builds.
    /// </summary>
    [HarmonyPatch]
    public static class StaticEntityUpdateWorldGridDedupPatch
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            var seen = new HashSet<MethodBase>();
            MethodInfo baseMethod = AccessTools.DeclaredMethod(typeof(DXEntity), nameof(DXEntity.UpdateWorldGrid), new[] { typeof(bool) });
            if (baseMethod != null && seen.Add(baseMethod))
                yield return baseMethod;

            var asm = GameBridge.GameAssembly;
            if (asm == null)
                yield break;

            Type[] allTypes;
            try { allTypes = asm.GetTypes(); }
            catch (ReflectionTypeLoadException rtle) { allTypes = rtle.Types; }
            if (allTypes == null)
                yield break;

            const BindingFlags Flags = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            for (int i = 0; i < allTypes.Length; i++)
            {
                Type t = allTypes[i];
                if (t == null || !typeof(DXEntity).IsAssignableFrom(t))
                    continue;
                MethodInfo ov = t.GetMethod(nameof(DXEntity.UpdateWorldGrid), Flags, null, new[] { typeof(bool) }, null);
                if (ov != null && !ov.IsAbstract && seen.Add(ov))
                    yield return ov;
            }
        }

        [HarmonyPrefix]
        public static bool Prefix(DXEntity __instance, bool __0)
        {
            if (__instance == null)
                return true;

            if (__0)
            {
                StaticEntityDisposeGridSyncPatch.ClearPreClearedFlag(__instance);
                return true;
            }

            // Keep the marker while disposed so subclasses that call UpdateWorldGrid(false)
            // multiple times during a single RemoveFromScene/SceneChanged(null) (such as Gate)
            // suppress every redundant clear without wiping a same-tick replacement structure.
            return !StaticEntityDisposeGridSyncPatch.IsPreCleared(__instance);
        }
    }

    /// <summary>
    /// M5: Prevents render-frame DXEntity.CheckFastObjectVisibility() from clamping an out-of-bounds
    /// Entity.Cell (which mutates authoritative Entity.Position at render-FPS cadence) during
    /// deterministic simulation. Uses a zero-overhead Transpiler replacing only the catch-block setter.
    /// </summary>
    [HarmonyPatch(typeof(DXEntity), "CheckFastObjectVisibility")]
    public static class EntityCheckFastObjectVisibilityNoMutateTranspiler
    {
        public static void SafeSetOobCellInVisibilityCheck(DXEntity entity, Point clampedCell)
        {
            if (entity == null || LockstepClock.IsDeterministicModeActive)
                return;
            entity.Cell = clampedCell;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var mSetCell = AccessTools.PropertySetter(typeof(DXEntity), nameof(DXEntity.Cell));
            var mSafe = AccessTools.Method(typeof(EntityCheckFastObjectVisibilityNoMutateTranspiler), nameof(SafeSetOobCellInVisibilityCheck), new[] { typeof(DXEntity), typeof(Point) });
            if (mSetCell == null || mSafe == null)
                return instructions;

            var list = new List<CodeInstruction>(instructions);
            int replaced = 0;
            for (int i = 0; i < list.Count; i++)
            {
                var ci = list[i];
                if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) && Equals(ci.operand, mSetCell))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = mSafe;
                    replaced++;
                }
            }
            if (replaced > 0)
                ModLogger.Info($"[Determinism] Patched DXEntity.CheckFastObjectVisibility OOB Cell clamp (replaced={replaced}).");
            return list;
        }
    }

    /// <summary>
    /// H3: Replaces ZX.Entities.SewerGate.#=zaqdze7w=(Unit) wall-clock 300ms DXAnimation.OnFinished
    /// teleport &amp; physics-thread GetRandom(0.3f, 0.3f) with a deterministic 9-tick (300ms @ 30Hz)
    /// simulation countdown and unit-ID-scoped RNG so Campaign Tactical / Custom Map sewer teleports
    /// stay bit-exact across differing FPS / VSync / GameSpeed peers.
    /// </summary>
    [HarmonyPatch]
    public static class DeterministicSewerGateTeleportPatch
    {
        internal const int TeleportDelayTicks = 9; // 9 ticks * 33.333ms = 300ms

        private struct PendingSewerTeleport
        {
            public DXEntity Unit;
            public DXEntity Destiny;
            public int DueTick;
        }

        private static readonly List<PendingSewerTeleport> _pending = new List<PendingSewerTeleport>(8);
        private static volatile int _pendingCount;
        private static bool _metaInit;
        private static PropertyInfo _pIdSewer;
        private static MethodInfo _mGetBehaviour;
        private static MethodInfo _mBehavSetReset;
        private static MethodInfo _mGetMovable;
        private static MethodInfo _mMovStop;

        public static void Reset()
        {
            if (_pending.Count > 0)
            {
                for (int i = 0; i < _pending.Count; i++)
                {
                    var u = _pending[i].Unit;
                    if (u == null || u.Disposed) continue;
                    try
                    {
                        if (u.Body != null)
                        {
                            u.Body.CollisionMask = u.BodyCollisionMask;
                            u.Body.CategoryMask = u.BodyCollisionMask;
                        }
                        var so = u.SceneObject;
                        if (so != null) so.Opacity = 1f;
                    }
                    catch { }
                }
            }
            _pending.Clear();
            _pendingCount = 0;
        }

        private static void EnsureMeta()
        {
            if (_metaInit) return;
            _metaInit = true;
            try
            {
                var asm = GameBridge.GameAssembly;
                if (asm == null) return;
                Type tGate = asm.GetType("ZX.Entities.SewerGate");
                if (tGate != null)
                    _pIdSewer = AccessTools.Property(tGate, "IDSewer");

                Type tZxEnt = GameBridge.TypeZXEntity ?? asm.GetType("ZX.Entities.ZXEntity");
                if (tZxEnt != null)
                {
                    _mGetBehaviour = AccessTools.Method(tZxEnt, ObfuscatedSymbols.Method_ZXEntity_GetBehaviour, Type.EmptyTypes);
                    _mGetMovable = AccessTools.Method(tZxEnt, ObfuscatedSymbols.Method_ZXEntity_GetMovable, Type.EmptyTypes);
                }

                Type tBehav = _mGetBehaviour?.ReturnType ?? asm.GetType("ZX.Components.CBehaviour");
                if (tBehav != null)
                    _mBehavSetReset = AccessTools.Method(tBehav, ObfuscatedSymbols.Method_CBehaviour_SetPerformFullReset, new[] { typeof(bool) });

                Type tMov = GameBridge.TypeCMovable ?? _mGetMovable?.ReturnType ?? asm.GetType("ZX.Components.CMovable");
                if (tMov != null)
                {
                    _mMovStop = AccessTools.Method(tMov, ObfuscatedSymbols.Method_CMovable_Stop, Type.EmptyTypes);
                }
            }
            catch { }
        }

        public static MethodBase TargetMethod()
        {
            var asm = GameBridge.GameAssembly;
            if (asm == null) return null;
            Type tGate = asm.GetType("ZX.Entities.SewerGate");
            Type tUnit = asm.GetType("ZX.Entities.Unit");
            if (tGate == null || tUnit == null) return null;

            foreach (var m in AccessTools.GetDeclaredMethods(tGate))
            {
                if (m == null || m.IsStatic || m.IsAbstract || m.ContainsGenericParameters || m.ReturnType != typeof(void))
                    continue;
                var ps = m.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType == tUnit)
                    return m;
            }
            return null;
        }

        private static DXEntity ResolveDeterministicDestiny(DXEntity sourceGate)
        {
            var game = DXGame.Current;
            if (game == null || sourceGate == null) return null;
            EnsureMeta();
            string srcId = _pIdSewer != null ? (_pIdSewer.GetValue(sourceGate) as string) : null;
            DXEntity best = null;
            ulong bestId = ulong.MaxValue;
            if (game.EntitiesOfType(sourceGate.GetType()) is IEnumerable<DXEntity> gates)
            {
                foreach (var g in gates)
                {
                    if (g == null || g.Disposed || ReferenceEquals(g, sourceGate)) continue;
                    string gId = _pIdSewer != null ? (_pIdSewer.GetValue(g) as string) : null;
                    if (!string.Equals(gId, srcId, StringComparison.Ordinal)) continue;
                    if (best == null || g.ID < bestId)
                    {
                        best = g;
                        bestId = g.ID;
                    }
                }
            }
            return best;
        }

        internal static PointF ComputeDeterministicExitPoint(PointF destinyPos, ulong unitId)
        {
            LockstepClock.PushRngScope(unitId, LockstepClock.RngDomainTag.SewerTeleport);
            try
            {
                float r1 = LockstepClock.TryNextScopedRandomUInt(out uint u1)
                    ? (u1 * (1.0f / 4294967296.0f))
                    : DXRandom.Global.NextFloat();
                float r2 = LockstepClock.TryNextScopedRandomUInt(out uint u2)
                    ? (u2 * (1.0f / 4294967296.0f))
                    : DXRandom.Global.NextFloat();
                float ox = (r1 * 2f - 1f) * 0.3f;
                float oy = (r2 * 2f - 1f) * 0.3f;
                return new PointF(destinyPos.X + ox, destinyPos.Y + oy);
            }
            finally
            {
                LockstepClock.PopRngScope();
            }
        }

        [HarmonyPrefix]
        public static bool Prefix(DXEntity __instance, DXEntity __0)
        {
            if (!LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel)
                return true;

            var unit = __0;
            if (unit == null || unit.Disposed || unit.SceneObject?.Scene == null || !GameBridge.IsEntityAlive(unit))
                return false;

            for (int i = 0; i < _pending.Count; i++)
            {
                if (ReferenceEquals(_pending[i].Unit, unit))
                    return false;
            }

            var destiny = ResolveDeterministicDestiny(__instance);
            if (destiny == null)
                return false;

            DXPhysicWorld.Invoke(() =>
            {
                if (unit.Body != null)
                {
                    unit.Body.CollisionMask = 0u;
                    unit.Body.CategoryMask = 0u;
                }
            });

            // Pure visual fade-out (never attaches gameplay callback to Animation.OnFinished)
            LockstepClock.EnterVisualVfxContext();
            try
            {
                DXGame.Current?.InvokeOnStartFrame(() =>
                {
                    var so = unit.SceneObject;
                    if (so == null || unit.Disposed) return;
                    so.Animation = new DXAnimation();
                    so.Animation.FollowGameSpeed = true;
                    so.Animation.NewClip().NewTransition(300).RangeOpacity = new DXRange<float?>(0f);
                });
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }

            int nowTick = DXGame.Current?.IAIterationInt ?? 0;
            _pending.Add(new PendingSewerTeleport
            {
                Unit = unit,
                Destiny = destiny,
                DueTick = nowTick + TeleportDelayTicks
            });
            _pendingCount = _pending.Count;
            return false;
        }

        internal static void TickPendingTeleports(DXGame game)
        {
            if (_pendingCount == 0 || game == null || LockstepClock.LoadingLevel)
                return;

            int nowTick = game.IAIterationInt;
            List<PendingSewerTeleport> ready = null;
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                var item = _pending[i];
                if (item.Unit == null || item.Unit.Disposed || item.Destiny == null || item.Destiny.Disposed)
                {
                    _pending.RemoveAt(i);
                    continue;
                }
                if (nowTick >= item.DueTick)
                {
                    (ready ?? (ready = new List<PendingSewerTeleport>(4))).Add(item);
                    _pending.RemoveAt(i);
                }
            }
            _pendingCount = _pending.Count;
            if (ready == null || ready.Count == 0)
                return;

            if (ready.Count > 1)
                ready.Sort((a, b) => a.Unit.ID.CompareTo(b.Unit.ID));

            EnsureMeta();
            for (int i = 0; i < ready.Count; i++)
            {
                var item = ready[i];
                var unit = item.Unit;
                var destiny = item.Destiny;
                if (unit.Disposed || destiny.Disposed || !GameBridge.IsEntityAlive(unit)) continue;

                PointF exitPos = ComputeDeterministicExitPoint(destiny.Position, unit.ID);
                DXPhysicWorld.Invoke(() =>
                {
                    try
                    {
                        if (unit.Disposed || unit.Body == null || !GameBridge.IsEntityAlive(unit)) return;
                        unit.Body.TeleportTo(exitPos);
                        unit.Body.CollisionMask = unit.BodyCollisionMask;
                        unit.Body.CategoryMask = unit.BodyCollisionMask;

                        // Reset CBehaviour & CMovable AFTER TeleportTo so stuck-detection anchors snapshot
                        // exitPos (not the old source SewerGate) and AI never runs in the source room.
                        if (_mGetBehaviour != null && _mBehavSetReset != null)
                        {
                            object beh = _mGetBehaviour.Invoke(unit, null);
                            if (beh != null) _mBehavSetReset.Invoke(beh, new object[] { true });
                        }
                        if (_mGetMovable != null)
                        {
                            object mov = _mGetMovable.Invoke(unit, null);
                            if (mov != null)
                            {
                                if (_mMovStop != null) _mMovStop.Invoke(mov, null);
                                else GameBridge.SetMovableTargetPosition(mov, null);
                            }
                        }

                        LockstepClock.EnterVisualVfxContext();
                        try
                        {
                            game.InvokeOnStartFrame(() =>
                            {
                                var so = unit.SceneObject;
                                if (so == null || unit.Disposed) return;
                                so.Animation = new DXAnimation();
                                so.Animation.FollowGameSpeed = true;
                                so.Animation.NewClip().NewTransition(300).RangeOpacity = new DXRange<float?>(1f);
                            });
                        }
                        finally
                        {
                            LockstepClock.ExitVisualVfxContext();
                        }
                    }
                    catch { }
                });
            }
        }
    }
}
