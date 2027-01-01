using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;
using TABCoopMod.Testing;

namespace TABCoopMod.Determinism
{
    /// <summary>
    /// Modular, independently toggleable late-game swarm algorithmic replacement suite:
    ///   - Tier 1 (100% Mathematically / Bit-Exact Lossless):
    ///       M1 (in Physics1uGrid): Eroded solid-core Fast-Reject bitmap for blocked IsFreePhysicPath(1u) rays.
    ///       M2: Two-Phase parallel physFor1 steering (0 P/Invoke) + awake-arbiter lock-free physFor2 direct write.
    ///       M3: Flat compiled CMovable header update bypassing virtual Update + 4 multicast delegates on non-%3 ticks.
    ///       M4: O(K) single-pass exact Top-2 target selection (replacing O(K log K) Sort) + parallel player perception.
    ///   - Tier 2 (Gameplay-Equivalent Native Space_Step Crowd Load Reduction, SessionStart-synced):
    ///       M5: CUnitGenerator active-zombie reservoir metering + radial distance-staggered FinalSwarm roamer wakeup.
    ///       M6: Far-field (>40 cells) cellular soft-density (<=3/cell) kinematic march with Chokepoint Metering.
    /// </summary>
    internal static class SwarmAlgorithmicOptManager
    {
        private const int MaxWorkers = 8;
        private const int MaxParallelChunks = 32;
        private const int MaxCellCrowdDensity = 5;

        // =====================================================================
        // Module Toggles
        // =====================================================================

        internal static bool OptPhys1uRejectActive
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => TestHarnessConfig.OptPhys1uReject;
        }

        internal static bool OptPhysBridgeParActive
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => TestHarnessConfig.OptPhysBridgePar;
        }

        internal static bool OptFlatMarchActive
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => TestHarnessConfig.OptFlatMarch;
        }

        internal static bool OptHumanWatchParActive
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => TestHarnessConfig.OptHumanWatchPar;
        }

        internal static bool OptHumanWatchPrecompActive
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Sync.CoopSessionManager.IsInSyncedLevel
                ? Sync.CoopSessionManager.SyncedOptHumanWatchPrecomp
                : TestHarnessConfig.OptHumanWatchPrecomp;
        }

        internal static bool OptWaveMeteringActive
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Sync.CoopSessionManager.IsInSyncedLevel
                ? Sync.CoopSessionManager.SyncedOptWaveMetering
                : TestHarnessConfig.OptWaveMetering;
        }

        internal static bool OptRoamerStaggerActive
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Sync.CoopSessionManager.IsInSyncedLevel
                ? Sync.CoopSessionManager.SyncedOptRoamerStagger
                : TestHarnessConfig.OptRoamerStagger;
        }

        internal static bool OptFarKinematicActive
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Sync.CoopSessionManager.IsInSyncedLevel
                ? Sync.CoopSessionManager.SyncedOptFarKinematic
                : TestHarnessConfig.OptFarKinematic;
        }

        internal static int EffectiveWaveActiveCap
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Sync.CoopSessionManager.IsInSyncedLevel
                ? Sync.CoopSessionManager.SyncedWaveActiveCap
                : TestHarnessConfig.WaveActiveCap;
        }

        internal static int EffectiveFarKinematicMinActive
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Sync.CoopSessionManager.IsInSyncedLevel
                ? Sync.CoopSessionManager.SyncedFarKinematicMinActive
                : TestHarnessConfig.FarKinematicMinActive;
        }

        internal static bool IsFarKinematicEngaged
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => OptFarKinematicActive && _farKinematicEngaged;
        }

        internal static bool HasParkedOrPendingKinematicBodies
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _kinematicCount > 0 || _pendingKinematicOpCount > 0;
        }

        private static readonly bool OffMapDynamicParkEnabled =
            !string.Equals(Environment.GetEnvironmentVariable("TABCOOP_DISABLE_OFFMAP_PARK"), "1", StringComparison.Ordinal);

        internal static bool CanUseOffMapDynamicPark
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => OffMapDynamicParkEnabled
                && (DeterministicPhysics.DeterministicPhysicsWorld.IsActive
                    || LockstepClock.NativePhysicsDirectAccessor.IsEnabled);
        }

        // =====================================================================
        // Window Telemetry Counters (sampled into [Perf] log)
        // =====================================================================

        internal static long DiagPhys1ParFast;
        internal static long DiagPhys1ParFallback;
        internal static long DiagPhys2ArbDirect;
        internal static long DiagFlatMarchHits;
        internal static long DiagLinearTopSelectHits;
        internal static long DiagHumanPrecompBuilt;
        internal static long DiagHumanPrecompHits;
        internal static long DiagWaveMeterDeferred;
        internal static long DiagRoamerStaggerPending;
        internal static long DiagFarKinematicActiveSum;
        internal static long DiagFarKinematicQueuedSteps;

        internal static void ResetPerfCounters()
        {
            DiagPhys1ParFast = 0;
            DiagPhys1ParFallback = 0;
            DiagPhys2ArbDirect = 0;
            DiagFlatMarchHits = 0;
            DiagLinearTopSelectHits = 0;
            DiagHumanPrecompBuilt = 0;
            DiagHumanPrecompHits = 0;
            DiagWaveMeterDeferred = 0;
            DiagFarKinematicActiveSum = 0;
            DiagFarKinematicQueuedSteps = 0;
            DeterministicPhysics.DeterministicPhysicsWorld.Engine.ResetQueryDiagnostics();
            LockstepClock.ResetPhys2DiagCounters();
            ZombieSimulationLodManager.ResetPerfCounters();
            TargetOccupancyGrid.ResetPerfCounters();
            Zone0FourColorParallelExecutor.ResetDiagCounters();
        }

        internal static string FormatPerfSummary(int tickCount, int physCount)
        {
            int tc = Math.Max(1, tickCount);
            int pc = Math.Max(1, physCount);
            long p1Fast = DiagPhys1ParFast / pc;
            long p1Fb = DiagPhys1ParFallback / pc;
            long p2Arb = DiagPhys2ArbDirect / pc;
            long flatHit = DiagFlatMarchHits / tc;
            long topSel = DiagLinearTopSelectHits / tc;
            long hPreBuilt = DiagHumanPrecompBuilt / tc;
            long hPreHit = DiagHumanPrecompHits / tc;
            long kinAvg = DiagFarKinematicActiveSum / tc;
            long kinQ = DiagFarKinematicQueuedSteps / pc;
            long occT1 = TargetOccupancyGrid.DiagTier1Bypassed / tc;
            long occPreSkip = TargetOccupancyGrid.DiagPrecompSkippedEmpty / tc;
            return $"| opt[p1Par={p1Fast}/{p1Fast + p1Fb} p2Arb={p2Arb} flat={flatHit}/t topSel={topSel}/t hPre={hPreHit}/{hPreBuilt}/t occ={occT1}(pSkip={occPreSkip})/t wHold={DiagWaveMeterDeferred}(pend={DiagRoamerStaggerPending}) fKin={kinAvg}(q={kinQ})]";
        }

        // =====================================================================
        // Reflected & DynamicMethod Metadata
        // =====================================================================

        private delegate bool TryEvalParallelSteerDel(
            DXEntity ent,
            int simTimeInt,
            out PointF targetDest,
            out float stepSpeed,
            out bool isNoOp,
            out object spriteToSync,
            out float syncedSpriteProg);

        private delegate bool TryFlatZombieStepDel(DXEntity ent);

        private delegate bool GetPlayerWatcherCfgDel(
            DXEntity ent,
            out object watcher,
            out uint targetMask,
            out int targetPrio,
            out float watchRange,
            out float actionRange,
            out float minDist,
            out uint opaqueMask,
            out bool canAvoidOverkill);

        private static readonly object _metaLock = new object();
        private static volatile bool _metaInit;
        private static volatile bool _metaValid;

        private static Type _tZXEntity;
        private static Type _tZombie;
        private static Type _tGiant;
        private static Type _tMutant;
        private static Type _tHarpy;
        private static Type _tHuman;
        private static Type _tStructure;
        private static Type _tCUnitGenerator;

        private static MethodInfo _mBaseOnStartPhys;
        private static MethodInfo _mCMovableStartPhys;
        private static MethodInfo _mZombieOnUpdate;

        private static Func<DXEntity, int> _fastGetRawIndex;
        private static Func<DXEntity, PointF> _fastGetRawPos;
        private static Action<DXEntity, PointF> _fastSetRawPos;
        private static Func<DXEntity, PointF> _fastGetRawLastPos;
        private static Action<DXEntity, PointF> _fastSetRawLastPos;
        private static Func<DXEntity, Point> _fastGetRawCell;
        private static Func<DXEntity, Delegate> _fastGetEvtStartPhys;
        private static Func<MulticastDelegate, object> _fastGetInvocationList;
        private static Action<DXEntity> _fastStartUpdatePhysics;
        private static TryEvalParallelSteerDel _fastEvalParallelSteer;
        private static Action<object, float> _fastSetSpriteProg;
        private static Action<DXEntity, bool> _fastSetMovPopFlag;
        private static TryFlatZombieStepDel _fastFlatZombieStep;

        // M4 delegates
        private static Func<DXEntity, int> _fastGetPower;
        private static Func<DXEntity, int> _fastGetLifeVal;
        private static Func<DXEntity, bool> _fastIsAlive;
        private static Func<DXEntity, bool> _fastIsAboutToDie;
        private static Func<DXEntity, bool> _fastIsLifeUnstableForOverkill;
        private static Func<DXEntity, DXEntity, bool> _fastCanAttackTarget;
        private static GetPlayerWatcherCfgDel _fastGetPlayerWatcherCfg;
        private static Func<object, DXEntity> _fastGetCompEntity;
        private static Func<object, uint> _fastGetWatcherMask;
        private static Func<object, DXEntity> _fastGetWatcherTarget;
        private static Action<object, DXEntity> _fastSetWatcherTarget;
        private static Func<object, bool> _fastGetWatcherWasAtk;
        private static Action<object, bool> _fastSetWatcherWasAtk;
        private static Func<DXEntity, double, bool> _fastIsBehaviourWaiting;

        // M5 delegates
        private static Type _tUnitGenEntity;
        private static Type _tCInfectionNest;
        private static PropertyInfo _pGenRequests;
        private static PropertyInfo _pReqAttackCC;
        private static PropertyInfo _pReqCount;
        private static PropertyInfo _pUnitAttackCC;
        private static PropertyInfo _pEvtAllInfectedToCC;
        private static PropertyInfo _pNestAttackCC;

        // M6 kinematic helpers
        private delegate bool TryGetKinematicStepInfoDel(
            DXEntity ent,
            out PointF nextDest,
            out float speed,
            out uint pathBlockMask,
            out bool hasWaypoints);
        private static TryGetKinematicStepInfoDel _fastGetKinematicInfo;
        private static Func<DXEntity, bool> _fastIsEntityJumping;

        private static readonly object _typeCacheLock = new object();
        private static volatile Dictionary<RuntimeTypeHandle, byte> _stdPhys1TypeCache =
            new Dictionary<RuntimeTypeHandle, byte>(64);
        private static volatile Dictionary<RuntimeTypeHandle, byte> _stdZombieUpdateTypeCache =
            new Dictionary<RuntimeTypeHandle, byte>(32);
        private static volatile Dictionary<RuntimeTypeHandle, byte> _jumpCapableTypeCache =
            new Dictionary<RuntimeTypeHandle, byte>(32);

        private static List<int>[] _phys1FallbackQueues;
        private static long[] _phys1FastCounts;
        private static long[] _phys1SkipCounts;

        internal static void EnsureInitialized() => EnsureMeta();

        private static void EnsureMeta()
        {
            if (_metaInit) return;
            lock (_metaLock)
            {
                if (_metaInit) return;
                try
                {
                    var asm = GameBridge.GameAssembly;
                    if (asm == null)
                    {
                        _metaInit = true;
                        return;
                    }

                    const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    _tZXEntity = GameBridge.TypeZXEntity ?? asm.GetType("ZX.Entities.ZXEntity");
                    Type tUnit = asm.GetType("ZX.Entities.Unit");
                    _tZombie = asm.GetType(ObfuscatedSymbols.Type_Zombie);
                    _tGiant = GameBridge.TypeZombieGiant ?? asm.GetType(ObfuscatedSymbols.Type_ZombieGiant);
                    _tMutant = asm.GetType(ObfuscatedSymbols.Type_ZombieMutant);
                    _tHarpy = GameBridge.TypeZombieHarpy ?? asm.GetType(ObfuscatedSymbols.Type_ZombieHarpy);
                    _tHuman = asm.GetType("ZX.Entities.Human");
                    _tStructure = GameBridge.TypeStructure ?? asm.GetType("ZX.Entities.Structure");
                    _tCUnitGenerator = asm.GetType(ObfuscatedSymbols.Type_CUnitGenerator);
                    _tUnitGenEntity = asm.GetType("ZX.Entities.UnitGenerator");
                    _tCInfectionNest = asm.GetType(ObfuscatedSymbols.Type_CInfectionNest);
                    Type tMov = GameBridge.TypeCMovable ?? asm.GetType("ZX.Components.CMovable");
                    Type tSprite = asm.GetType("ZX.Components.CSprite");
                    Type tSpriteAnim = asm.GetType("ZX.Components.SpriteAnimation");
                    Type tLife = GameBridge.TypeCLife ?? asm.GetType(ObfuscatedSymbols.Type_CLife);
                    Type tWatcher = asm.GetType(ObfuscatedSymbols.Type_CEntityWatcher);
                    Type tCmd = asm.GetType("ZX.Commands.ZXCommand");
                    Type tEvent = asm.GetType(ObfuscatedSymbols.Type_ZXLevelEvent);

                    _mBaseOnStartPhys = typeof(DXEntity).GetMethod("OnStartUpdatePhysics", F | BindingFlags.DeclaredOnly);
                    _mCMovableStartPhys = tMov != null ? AccessTools.Method(tMov, ObfuscatedSymbols.Method_CMovable_StartUpdatePhysics, Type.EmptyTypes) : null;
                    _mZombieOnUpdate = _tZombie?.GetMethod("OnUpdate", F | BindingFlags.DeclaredOnly);

                    var fRawIdx = typeof(DXEntity).GetField("_Index", F);
                    var fRawPos = typeof(DXEntity).GetField("_Position", F);
                    var fRawLastPos = typeof(DXEntity).GetField("_LastPosition", F);
                    var fRawCell = typeof(DXEntity).GetField("_Cell", F);
                    var fRawH = typeof(DXEntity).GetField("_H", F);
                    var pLastH = typeof(DXEntity).GetProperty("LastH", F);
                    var mStartPhys = typeof(DXEntity).GetMethod("StartUpdatePhysics", F);

                    FieldInfo fEvtStartPhys = null;
                    foreach (var fi in typeof(DXEntity).GetFields(F))
                    {
                        if (fi.FieldType == typeof(Action) && fi.Name.IndexOf("EventOnStartUpdatePhysics", StringComparison.Ordinal) >= 0)
                        {
                            fEvtStartPhys = fi;
                            break;
                        }
                    }
                    var fInvList = typeof(MulticastDelegate).GetField("_invocationList", F);

                    var mGetMov = _tZXEntity != null ? AccessTools.Method(_tZXEntity, ObfuscatedSymbols.Method_ZXEntity_GetMovable, Type.EmptyTypes) : null;
                    var mGetSprite = _tZXEntity != null ? AccessTools.Method(_tZXEntity, ObfuscatedSymbols.Method_ZXEntity_GetSprite, Type.EmptyTypes) : null;
                    var mGetLife = _tZXEntity != null ? AccessTools.Method(_tZXEntity, ObfuscatedSymbols.Method_ZXEntity_GetLife, Type.EmptyTypes) : null;
                    var mGetDefParams = _tZXEntity != null ? AccessTools.Method(_tZXEntity, ObfuscatedSymbols.Method_ZXEntity_GetDefaultParams, Type.EmptyTypes) : null;
                    var mGetParams = _tZXEntity != null ? AccessTools.Method(_tZXEntity, ObfuscatedSymbols.Method_ZXEntity_GetParams, Type.EmptyTypes) : null;
                    var mCanAtkTarget = _tZXEntity != null ? AccessTools.Method(_tZXEntity, ObfuscatedSymbols.Method_ZXEntity_CanAttackTarget, new[] { typeof(DXEntity) }) : null;
                    var mGetPathMask = _tZXEntity != null ? _tZXEntity.GetProperty("PathfindingMask", F)?.GetGetMethod(true) : null;

                    var fMovEnable = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_Enable, F);
                    var fMovTargetPos = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_TargetPosition, F);
                    var fMovPath = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_PathList, F);
                    var fMovAppliedMass = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_AppliedMass, F);
                    var fMovBaseMass = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_BaseMass, F);
                    var fMovCornerGuard = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_FastCornerGuard, F);
                    var fMovMode = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_MovementMode, F);
                    var fMovSpeed = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_CurrentSpeed, F);
                    var fMovBell = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_BellFactor, F);
                    var fMovPopFlag = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_PopWaypointNextTick, F);
                    var mMovCheckCorner = tMov != null ? AccessTools.Method(tMov, ObfuscatedSymbols.Method_CMovable_CheckDiagCorner, Type.EmptyTypes) : null;
                    var mMovGetCellPt = tMov != null ? AccessTools.Method(tMov, ObfuscatedSymbols.Method_CMovable_GetCellPoint, new[] { typeof(Point) }) : null;
                    var mMovComputeSpd = tMov != null ? AccessTools.Method(tMov, ObfuscatedSymbols.Method_CMovable_ComputeSpeed, Type.EmptyTypes) : null;
                    var mMovStepAngle = tMov != null ? AccessTools.Method(tMov, ObfuscatedSymbols.Method_CMovable_StepAngle, Type.EmptyTypes) : null;
                    var mMovJumpDest = tMov?.GetProperty("JumpDestiny", F)?.GetGetMethod(true);
                    var mMovIsJumping = tMov?.GetProperty("IsJumping", F)?.GetGetMethod(true);

                    var fSprCurAnim = tSprite?.GetField(ObfuscatedSymbols.Field_CSprite_CurrentAnim, F);
                    var fSprAnimProg = tSprite?.GetField(ObfuscatedSymbols.Field_CSprite_AnimProgress, F);
                    var mSprTimeStart = tSprite?.GetProperty("TimeAnimationStart", F)?.GetGetMethod(true);
                    var mAnimGetProg = tSpriteAnim != null ? AccessTools.Method(tSpriteAnim, ObfuscatedSymbols.Method_SpriteAnim_GetProgress, new[] { typeof(int) }) : null;

                    _pGenRequests = _tCUnitGenerator?.GetProperty("Requests", F);
                    Type tGenReq = _tCUnitGenerator?.GetNestedType("GenerationRequest", BindingFlags.Public | BindingFlags.NonPublic);
                    _pReqAttackCC = tGenReq?.GetProperty("AttackCommandCenter", F);
                    _pReqCount = tGenReq?.GetProperty("Count", F);
                    _pUnitAttackCC = tUnit?.GetProperty("AttackCommandCenter", F);
                    _pEvtAllInfectedToCC = tEvent?.GetProperty("AllInfectedToCommandCenter", F);
                    _pNestAttackCC = _tCInfectionNest?.GetProperty("AttackCommandCenter", F);

                    if (_tZXEntity == null || _tZombie == null || tMov == null || tSprite == null || tSpriteAnim == null ||
                        tLife == null || tWatcher == null || fRawIdx == null || fRawPos == null || fRawLastPos == null ||
                        fRawCell == null || fRawH == null || pLastH == null || mStartPhys == null || fEvtStartPhys == null ||
                        fInvList == null || mGetMov == null || mGetSprite == null || mGetLife == null ||
                        fMovEnable == null || fMovTargetPos == null || fMovPath == null || fMovAppliedMass == null ||
                        fMovBaseMass == null || fMovCornerGuard == null || fMovMode == null || fMovSpeed == null ||
                        fMovBell == null || fMovPopFlag == null || mMovCheckCorner == null || mMovGetCellPt == null ||
                        mMovComputeSpd == null || mMovStepAngle == null || mMovJumpDest == null || mMovIsJumping == null ||
                        fSprCurAnim == null || fSprAnimProg == null || mSprTimeStart == null || mAnimGetProg == null)
                    {
                        ModLogger.Warn("[SwarmOpt] Missing reflected member(s); advanced swarm modules disabled.");
                        _metaInit = true;
                        return;
                    }

                    var mod = typeof(SwarmAlgorithmicOptManager).Module;

                    // 1. Raw DXEntity field accessors
                    _fastGetRawIndex = CompileFieldGetter<DXEntity, int>("TABCoop_SOpt_Idx", fRawIdx, mod);
                    _fastGetRawPos = CompileFieldGetter<DXEntity, PointF>("TABCoop_SOpt_Pos", fRawPos, mod);
                    _fastSetRawPos = CompileFieldSetter<DXEntity, PointF>("TABCoop_SOpt_SetPos", fRawPos, mod);
                    _fastGetRawLastPos = CompileFieldGetter<DXEntity, PointF>("TABCoop_SOpt_LPos", fRawLastPos, mod);
                    _fastSetRawLastPos = CompileFieldSetter<DXEntity, PointF>("TABCoop_SOpt_SetLPos", fRawLastPos, mod);
                    _fastGetRawCell = CompileFieldGetter<DXEntity, Point>("TABCoop_SOpt_Cell", fRawCell, mod);
                    _fastGetEvtStartPhys = CompileFieldGetter<DXEntity, Delegate>("TABCoop_SOpt_EvtPhys", fEvtStartPhys, mod);
                    _fastGetInvocationList = CompileFieldGetter<MulticastDelegate, object>("TABCoop_SOpt_InvList", fInvList, mod);

                    {
                        var dm = new DynamicMethod("TABCoop_SOpt_StartPhys", typeof(void), new[] { typeof(DXEntity) }, mod, true);
                        var il = dm.GetILGenerator();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Call, mStartPhys);
                        il.Emit(OpCodes.Ret);
                        _fastStartUpdatePhysics = (Action<DXEntity>)dm.CreateDelegate(typeof(Action<DXEntity>));
                    }

                    // 2. Setter for CSprite._animProgress and CMovable._popWaypointNextTick
                    {
                        var dm = new DynamicMethod("TABCoop_SOpt_SetSprProg", typeof(void), new[] { typeof(object), typeof(float) }, mod, true);
                        var il = dm.GetILGenerator();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Castclass, tSprite);
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Stfld, fSprAnimProg);
                        il.Emit(OpCodes.Ret);
                        _fastSetSpriteProg = (Action<object, float>)dm.CreateDelegate(typeof(Action<object, float>));
                    }
                    {
                        var dm = new DynamicMethod("TABCoop_SOpt_SetPopFlag", typeof(void), new[] { typeof(DXEntity), typeof(bool) }, mod, true);
                        var il = dm.GetILGenerator();
                        var lblEnd = il.DefineLabel();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Isinst, _tZXEntity);
                        il.Emit(OpCodes.Dup);
                        il.Emit(OpCodes.Brfalse_S, lblEnd);
                        il.Emit(OpCodes.Callvirt, mGetMov);
                        il.Emit(OpCodes.Dup);
                        il.Emit(OpCodes.Brfalse_S, lblEnd);
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Stfld, fMovPopFlag);
                        il.Emit(OpCodes.Ret);
                        il.MarkLabel(lblEnd);
                        il.Emit(OpCodes.Pop);
                        il.Emit(OpCodes.Ret);
                        _fastSetMovPopFlag = (Action<DXEntity, bool>)dm.CreateDelegate(typeof(Action<DXEntity, bool>));
                    }

                    // 3. Module M2: Zero-mutation read-only evaluator for Parallel physFor1 steering
                    _fastEvalParallelSteer = CompileParallelSteerEvaluator(
                        mod, _tZXEntity, _tZombie, tMov, tSprite, fRawPos, mGetMov, mGetSprite,
                        fMovEnable, fMovTargetPos, fMovPath, fMovAppliedMass, fMovBaseMass,
                        fMovCornerGuard, fMovMode, fMovSpeed, fMovBell,
                        mMovCheckCorner, mMovGetCellPt, mMovJumpDest,
                        fSprCurAnim, mSprTimeStart, mAnimGetProg);

                    // 4. Module M3: Flat Zombie CMovable header step (pops waypoint + computes terrain speed + steps 18 deg angle)
                    _fastFlatZombieStep = CompileFlatZombieStep(
                        mod, _tZXEntity, tMov, fRawH, pLastH.GetGetMethod(true),
                        mGetMov, fMovEnable, fMovPopFlag, fMovPath, fMovSpeed,
                        mMovIsJumping, mMovComputeSpd, mMovStepAngle);

                    // 5. Module M4: Fast accessors for O(K) exact Top-2 target selection & Player parallel perception
                    CompileM4Delegates(mod, tLife, tWatcher, tCmd, mGetLife, mGetDefParams, mGetParams, mCanAtkTarget);

                    // 6. Module M6: Fast kinematic step reader & Harpy jump state reader
                    if (mGetPathMask != null)
                    {
                        _fastGetKinematicInfo = CompileKinematicInfoReader(
                            mod, _tZXEntity, tMov, mGetMov, mGetPathMask,
                            fMovEnable, fMovTargetPos, fMovPath, fMovSpeed, mMovIsJumping, mMovGetCellPt);
                    }
                    {
                        var dm = new DynamicMethod("TABCoop_SOpt_IsJumping", typeof(bool), new[] { typeof(DXEntity) }, mod, true);
                        var il = dm.GetILGenerator();
                        var lblFalse = il.DefineLabel();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Isinst, _tZXEntity);
                        il.Emit(OpCodes.Dup);
                        il.Emit(OpCodes.Brfalse_S, lblFalse);
                        il.Emit(OpCodes.Callvirt, mGetMov);
                        il.Emit(OpCodes.Dup);
                        il.Emit(OpCodes.Brfalse_S, lblFalse);
                        il.Emit(OpCodes.Call, mMovIsJumping);
                        il.Emit(OpCodes.Ret);
                        il.MarkLabel(lblFalse);
                        il.Emit(OpCodes.Pop);
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ret);
                        _fastIsEntityJumping = (Func<DXEntity, bool>)dm.CreateDelegate(typeof(Func<DXEntity, bool>));
                    }

                    _phys1FallbackQueues = new List<int>[MaxParallelChunks];
                    for (int c = 0; c < MaxParallelChunks; c++)
                        _phys1FallbackQueues[c] = new List<int>(128);
                    _phys1FastCounts = new long[MaxParallelChunks];
                    _phys1SkipCounts = new long[MaxParallelChunks];

                    _metaValid = _fastEvalParallelSteer != null && _fastFlatZombieStep != null;
                    ModLogger.Info($"[Perf] Compiled SwarmAlgorithmicOptManager zero-reflection delegates (valid={_metaValid}, m4={_fastGetPower != null}, m6={_fastGetKinematicInfo != null}).");
                }
                catch (Exception ex)
                {
                    _metaValid = false;
                    ModLogger.Warn($"[SwarmOpt] EnsureMeta failed (falling back cleanly): {ex.Message}");
                }
                finally
                {
                    _metaInit = true;
                }
            }
        }

        private static Func<TObj, TVal> CompileFieldGetter<TObj, TVal>(string name, FieldInfo fi, Module mod)
        {
            var dm = new DynamicMethod(name, typeof(TVal), new[] { typeof(TObj) }, mod, true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fi);
            il.Emit(OpCodes.Ret);
            return (Func<TObj, TVal>)dm.CreateDelegate(typeof(Func<TObj, TVal>));
        }

        private static Action<TObj, TVal> CompileFieldSetter<TObj, TVal>(string name, FieldInfo fi, Module mod)
        {
            var dm = new DynamicMethod(name, typeof(void), new[] { typeof(TObj), typeof(TVal) }, mod, true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, fi);
            il.Emit(OpCodes.Ret);
            return (Action<TObj, TVal>)dm.CreateDelegate(typeof(Action<TObj, TVal>));
        }

        private static TryEvalParallelSteerDel CompileParallelSteerEvaluator(
            Module mod, Type tZxEnt, Type tZombie, Type tMov, Type tSprite,
            FieldInfo fRawPos, MethodInfo mGetMov, MethodInfo mGetSprite,
            FieldInfo fMovEnable, FieldInfo fMovTargetPos, FieldInfo fMovPath,
            FieldInfo fMovAppliedMass, FieldInfo fMovBaseMass, FieldInfo fMovCornerGuard,
            FieldInfo fMovMode, FieldInfo fMovSpeed, FieldInfo fMovBell,
            MethodInfo mMovCheckCorner, MethodInfo mMovGetCellPt, MethodInfo mMovJumpDest,
            FieldInfo fSprCurAnim, MethodInfo mSprTimeStart, MethodInfo mAnimGetProg)
        {
            var dm = new DynamicMethod(
                "TABCoop_SOpt_EvalParSteer",
                typeof(bool),
                new[]
                {
                    typeof(DXEntity),
                    typeof(int),
                    typeof(PointF).MakeByRefType(),
                    typeof(float).MakeByRefType(),
                    typeof(bool).MakeByRefType(),
                    typeof(object).MakeByRefType(),
                    typeof(float).MakeByRefType()
                },
                mod,
                skipVisibility: true);

            var il = dm.GetILGenerator();
            var locZx = il.DeclareLocal(tZxEnt);
            var locMov = il.DeclareLocal(tMov);
            var locSpr = il.DeclareLocal(tSprite);
            var locDest = il.DeclareLocal(typeof(PointF));
            var locPos = il.DeclareLocal(typeof(PointF));
            var locJumpOpt = il.DeclareLocal(typeof(PointF?));
            var locPath = il.DeclareLocal(typeof(List<Point>));
            var locNum = il.DeclareLocal(typeof(float));
            var locBell = il.DeclareLocal(typeof(float));
            var locProg = il.DeclareLocal(typeof(float));
            var locNum2 = il.DeclareLocal(typeof(float));

            var mPfOptHasVal = typeof(PointF?).GetProperty("HasValue").GetGetMethod();
            var mPfOptVal = typeof(PointF?).GetProperty("Value").GetGetMethod();
            var mListCount = typeof(List<Point>).GetProperty("Count").GetGetMethod();
            var mListGetItem = typeof(List<Point>).GetMethod("get_Item", new[] { typeof(int) });
            var mPfEq = typeof(PointF).GetMethod("op_Equality", new[] { typeof(PointF), typeof(PointF) });
            var mMathMax = typeof(Math).GetMethod("Max", new[] { typeof(float), typeof(float) });

            var lblRetFalse = il.DefineLabel();
            var lblRetNoOp = il.DefineLabel();
            var lblRetIdleZombieNoOp = il.DefineLabel();
            var lblHasTarget = il.DefineLabel();
            var lblCornerPassed = il.DefineLabel();
            var lblNotJump = il.DefineLabel();
            var lblUseTargetPos = il.DefineLabel();
            var lblHaveDest = il.DefineLabel();
            var lblNoBell = il.DefineLabel();
            var lblProgFirstHalf = il.DefineLabel();
            var lblProgScaled = il.DefineLabel();
            var lblHaveNum2 = il.DefineLabel();

            // Zero out-params upfront
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Initobj, typeof(PointF));
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Stind_R4);
            il.Emit(OpCodes.Ldarg_S, (byte)4);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stind_I1);
            il.Emit(OpCodes.Ldarg_S, (byte)5);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stind_Ref);
            il.Emit(OpCodes.Ldarg_S, (byte)6);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Stind_R4);

            // zx = ent as ZXEntity; if (zx == null) return false;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, tZxEnt);
            il.Emit(OpCodes.Stloc, locZx);
            il.Emit(OpCodes.Ldloc, locZx);
            il.Emit(OpCodes.Brfalse, lblRetFalse);

            // mov = zx.GetMovable(); if (mov == null) return false;
            il.Emit(OpCodes.Ldloc, locZx);
            il.Emit(OpCodes.Callvirt, mGetMov);
            il.Emit(OpCodes.Stloc, locMov);
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Brfalse, lblRetFalse);

            // if (mov._appliedMass != mov._baseMass) return false; (defer mass change to sequential Phase 1B)
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldfld, fMovAppliedMass);
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldfld, fMovBaseMass);
            il.Emit(OpCodes.Bne_Un, lblRetFalse);

            // if (!mov._enable) -> vanilla only checks _appliedMass != _baseMass, so 100% No-Op!
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldfld, fMovEnable);
            il.Emit(OpCodes.Brfalse, lblRetNoOp);

            // if (!mov._targetPos.HasValue): for Zombie (no CCommandable), No-Op whenever PhysicVelocity.LengthSquared() < 0.01f
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldflda, fMovTargetPos);
            il.Emit(OpCodes.Call, mPfOptHasVal);
            il.Emit(OpCodes.Brtrue_S, lblHasTarget);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, tZombie);
            il.Emit(OpCodes.Brtrue, lblRetIdleZombieNoOp);
            il.Emit(OpCodes.Br, lblRetFalse);
            il.MarkLabel(lblHasTarget);

            // if (mov._fastCornerGuard && !mov.CheckDiagCorner()) goto lblRetNoOp;
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldfld, fMovCornerGuard);
            il.Emit(OpCodes.Brfalse_S, lblCornerPassed);
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Call, mMovCheckCorner);
            il.Emit(OpCodes.Brfalse, lblRetNoOp);
            il.MarkLabel(lblCornerPassed);

            // Resolve dest: Jump (3) -> JumpDestiny.Value; Path.Count > 0 -> GetCellPoint(Path[0]); else TargetPosition.Value
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldfld, fMovMode);
            il.Emit(OpCodes.Ldc_I4_3); // TMovementMode.Jump == 3
            il.Emit(OpCodes.Bne_Un_S, lblNotJump);

            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Call, mMovJumpDest);
            il.Emit(OpCodes.Stloc, locJumpOpt);
            il.Emit(OpCodes.Ldloca, locJumpOpt);
            il.Emit(OpCodes.Call, mPfOptHasVal);
            il.Emit(OpCodes.Brfalse, lblRetFalse);
            il.Emit(OpCodes.Ldloca, locJumpOpt);
            il.Emit(OpCodes.Call, mPfOptVal);
            il.Emit(OpCodes.Stloc, locDest);
            il.Emit(OpCodes.Br_S, lblHaveDest);

            il.MarkLabel(lblNotJump);
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldfld, fMovPath);
            il.Emit(OpCodes.Stloc, locPath);
            il.Emit(OpCodes.Ldloc, locPath);
            il.Emit(OpCodes.Brfalse_S, lblUseTargetPos);
            il.Emit(OpCodes.Ldloc, locPath);
            il.Emit(OpCodes.Callvirt, mListCount);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ble_S, lblUseTargetPos);

            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldloc, locPath);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Callvirt, mListGetItem);
            il.Emit(OpCodes.Call, mMovGetCellPt);
            il.Emit(OpCodes.Stloc, locDest);
            il.Emit(OpCodes.Br_S, lblHaveDest);

            il.MarkLabel(lblUseTargetPos);
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldflda, fMovTargetPos);
            il.Emit(OpCodes.Call, mPfOptVal);
            il.Emit(OpCodes.Stloc, locDest);

            il.MarkLabel(lblHaveDest);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fRawPos);
            il.Emit(OpCodes.Stloc, locPos);

            // if (dest == ent._Position) goto lblRetNoOp;
            il.Emit(OpCodes.Ldloc, locDest);
            il.Emit(OpCodes.Ldloc, locPos);
            il.Emit(OpCodes.Call, mPfEq);
            il.Emit(OpCodes.Brtrue, lblRetNoOp);

            // num = mov._currentSpeed; bell = mov._bellFactor;
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldfld, fMovSpeed);
            il.Emit(OpCodes.Stloc, locNum);

            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldfld, fMovBell);
            il.Emit(OpCodes.Stloc, locBell);

            il.Emit(OpCodes.Ldloc, locBell);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Ble_Un, lblNoBell);

            // spr = zx.GetSprite(); if (spr == null) return false;
            il.Emit(OpCodes.Ldloc, locZx);
            il.Emit(OpCodes.Callvirt, mGetSprite);
            il.Emit(OpCodes.Stloc, locSpr);
            il.Emit(OpCodes.Ldloc, locSpr);
            il.Emit(OpCodes.Brfalse, lblRetFalse);

            // prog = spr._curAnim.GetProgress(simTimeInt - spr.TimeAnimationStart);
            il.Emit(OpCodes.Ldloc, locSpr);
            il.Emit(OpCodes.Ldflda, fSprCurAnim);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locSpr);
            il.Emit(OpCodes.Callvirt, mSprTimeStart);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Call, mAnimGetProg);
            il.Emit(OpCodes.Stloc, locProg);

            // Record sprite + synced prog for deferred commit after CanDirectWriteAwakeForce check
            il.Emit(OpCodes.Ldarg_S, (byte)5);
            il.Emit(OpCodes.Ldloc, locSpr);
            il.Emit(OpCodes.Stind_Ref);
            il.Emit(OpCodes.Ldarg_S, (byte)6);
            il.Emit(OpCodes.Ldloc, locProg);
            il.Emit(OpCodes.Stind_R4);

            // Exact vanilla bell formula:
            // prog = (!(prog <= bell)) ? ((1f - prog) / (1f - bell)) : (prog / bell);
            il.Emit(OpCodes.Ldloc, locProg);
            il.Emit(OpCodes.Ldloc, locBell);
            il.Emit(OpCodes.Ble_S, lblProgFirstHalf);

            il.Emit(OpCodes.Ldc_R4, 1f);
            il.Emit(OpCodes.Ldloc, locProg);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Ldc_R4, 1f);
            il.Emit(OpCodes.Ldloc, locBell);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Div);
            il.Emit(OpCodes.Stloc, locProg);
            il.Emit(OpCodes.Br_S, lblProgScaled);

            il.MarkLabel(lblProgFirstHalf);
            il.Emit(OpCodes.Ldloc, locProg);
            il.Emit(OpCodes.Ldloc, locBell);
            il.Emit(OpCodes.Div);
            il.Emit(OpCodes.Stloc, locProg);

            il.MarkLabel(lblProgScaled);
            // Exact vanilla IL_0089..IL_0093 associativity: num2 *= num2 * 2.5f * num => prog * ((prog * 2.5f) * num)
            il.Emit(OpCodes.Ldloc, locProg);
            il.Emit(OpCodes.Ldloc, locProg);
            il.Emit(OpCodes.Ldc_R4, 2.5f);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Ldloc, locNum);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Stloc, locProg);

            il.Emit(OpCodes.Ldloc, locNum);
            il.Emit(OpCodes.Ldc_R4, 2f);
            il.Emit(OpCodes.Div);
            il.Emit(OpCodes.Ldloc, locProg);
            il.Emit(OpCodes.Call, mMathMax);
            il.Emit(OpCodes.Stloc, locNum2);
            il.Emit(OpCodes.Br_S, lblHaveNum2);

            il.MarkLabel(lblNoBell);
            il.Emit(OpCodes.Ldloc, locNum);
            il.Emit(OpCodes.Stloc, locNum2);

            il.MarkLabel(lblHaveNum2);
            il.Emit(OpCodes.Ldloc, locNum2);
            il.Emit(OpCodes.Ldc_R4, 1.3f);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Stloc, locNum2);

            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldloc, locDest);
            il.Emit(OpCodes.Stobj, typeof(PointF));
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldloc, locNum2);
            il.Emit(OpCodes.Stind_R4);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(lblRetIdleZombieNoOp);
            // Signal stepSpeed = -1f alongside isNoOp = true so caller verifies ReadVel(h).LengthSquared() < 0.01f
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldc_R4, -1f);
            il.Emit(OpCodes.Stind_R4);

            il.MarkLabel(lblRetNoOp);
            il.Emit(OpCodes.Ldarg_S, (byte)4);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stind_I1);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(lblRetFalse);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            return (TryEvalParallelSteerDel)dm.CreateDelegate(typeof(TryEvalParallelSteerDel));
        }

        private static TryFlatZombieStepDel CompileFlatZombieStep(
            Module mod, Type tZxEnt, Type tMov,
            FieldInfo fRawH, MethodInfo mGetLastH,
            MethodInfo mGetMov, FieldInfo fMovEnable, FieldInfo fMovPopFlag, FieldInfo fMovPath, FieldInfo fMovSpeed,
            MethodInfo mMovIsJumping, MethodInfo mMovComputeSpd, MethodInfo mMovStepAngle)
        {
            var dm = new DynamicMethod("TABCoop_SOpt_FlatZombieStep", typeof(bool), new[] { typeof(DXEntity) }, mod, true);
            var il = dm.GetILGenerator();

            var locZx = il.DeclareLocal(tZxEnt);
            var locMov = il.DeclareLocal(tMov);
            var locPath = il.DeclareLocal(typeof(List<Point>));

            var mListCount = typeof(List<Point>).GetProperty("Count").GetGetMethod();
            var mListRemoveAt = typeof(List<Point>).GetMethod("RemoveAt", new[] { typeof(int) });

            var lblFalse = il.DefineLabel();
            var lblAfterPop = il.DefineLabel();
            var lblTrueNoMov = il.DefineLabel();

            // Require _H == 0f && LastH == 0f
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fRawH);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Bne_Un, lblFalse);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, mGetLastH);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Bne_Un, lblFalse);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, tZxEnt);
            il.Emit(OpCodes.Stloc, locZx);
            il.Emit(OpCodes.Ldloc, locZx);
            il.Emit(OpCodes.Brfalse, lblFalse);

            il.Emit(OpCodes.Ldloc, locZx);
            il.Emit(OpCodes.Callvirt, mGetMov);
            il.Emit(OpCodes.Stloc, locMov);
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Brfalse, lblFalse);

            // Do not bypass jumping Harpy height curve
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Call, mMovIsJumping);
            il.Emit(OpCodes.Brtrue, lblFalse);

            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldfld, fMovEnable);
            il.Emit(OpCodes.Brfalse_S, lblTrueNoMov);

            // if (mov._popWaypointNextTick) { if (mov._path.Count > 0) mov._path.RemoveAt(0); mov._popWaypointNextTick = false; }
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldfld, fMovPopFlag);
            il.Emit(OpCodes.Brfalse_S, lblAfterPop);

            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldfld, fMovPath);
            il.Emit(OpCodes.Stloc, locPath);
            var lblClearPop = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, locPath);
            il.Emit(OpCodes.Brfalse_S, lblClearPop);
            il.Emit(OpCodes.Ldloc, locPath);
            il.Emit(OpCodes.Callvirt, mListCount);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ble_S, lblClearPop);
            il.Emit(OpCodes.Ldloc, locPath);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Callvirt, mListRemoveAt);

            il.MarkLabel(lblClearPop);
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stfld, fMovPopFlag);

            // mov._currentSpeed = mov.ComputeSpeed(); mov.StepAngle();
            il.MarkLabel(lblAfterPop);
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Call, mMovComputeSpd);
            il.Emit(OpCodes.Stfld, fMovSpeed);

            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Call, mMovStepAngle);

            il.MarkLabel(lblTrueNoMov);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(lblFalse);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            return (TryFlatZombieStepDel)dm.CreateDelegate(typeof(TryFlatZombieStepDel));
        }

        private static void CompileM4Delegates(
            Module mod, Type tLife, Type tWatcher, Type tCmd,
            MethodInfo mGetLife, MethodInfo mGetDefParams, MethodInfo mGetParams, MethodInfo mCanAtkTarget)
        {
            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            var mGetPower = mGetDefParams?.ReturnType?.GetProperty("Power", F)?.GetGetMethod(true);
            var mGetLifeVal = tLife?.GetProperty("Life", F)?.GetGetMethod(true);
            var mIsAlive = tLife?.GetProperty("IsAlive", F)?.GetGetMethod(true);
            var mIsAboutToDie = tLife?.GetProperty("IsAboutToDie", F)?.GetGetMethod(true);
            var mHasFullLife = tLife?.GetProperty("HasFullLife", F)?.GetGetMethod(true);
            var fLifePendingDelta = tLife?.GetField(ObfuscatedSymbols.Field_CLife_PendingDelta, F);

            var mGetWatcher = _tZXEntity != null ? AccessTools.Method(_tZXEntity, ObfuscatedSymbols.Method_ZXEntity_GetWatcher, Type.EmptyTypes) : null;
            var fTargetMask = tWatcher?.GetField(ObfuscatedSymbols.Field_CEntityWatcher_TargetMask, F);
            var fTargetEnt = tWatcher?.GetField(ObfuscatedSymbols.Field_CEntityWatcher_TargetEntity, F);
            var pWasAtk = tWatcher?.GetProperty("WasAttacked", F);
            var mCompEnt = typeof(DXComponent).GetProperty("Entity", F)?.GetGetMethod(true);

            var tParams = mGetParams?.ReturnType;
            var mWatchRange = tParams?.GetProperty("WatchRange", F)?.GetGetMethod(true);
            var mCanAvoid = tParams?.GetProperty("CanAvoidOverkill", F)?.GetGetMethod(true);
            var mPriority = _tZXEntity?.GetProperty("TargetPriority", F)?.GetGetMethod(true);
            var mAtkCmd = _tZXEntity?.GetProperty("CurrentAttackCommand", F)?.GetGetMethod(true);
            var mRangeBonus = _tZXEntity?.GetProperty("RangeBonus", F)?.GetGetMethod(true);

            var mCmdParams = tCmd != null ? AccessTools.Method(tCmd, ObfuscatedSymbols.Method_ZXEntity_GetDefaultParams, Type.EmptyTypes) : null;
            var tCmdP = mCmdParams?.ReturnType;
            var mActRange = tCmdP?.GetProperty("ActionRange", F)?.GetGetMethod(true);
            var mMinDist = tCmdP?.GetProperty("MinTargetDistance", F)?.GetGetMethod(true);
            var mThruWalls = tCmdP?.GetProperty("UsabeThroughWalls", F)?.GetGetMethod(true);

            var mGetBehComp = _tZXEntity != null ? AccessTools.Method(_tZXEntity, ObfuscatedSymbols.Method_ZXEntity_GetBehaviour, Type.EmptyTypes) : null;
            var mBehNeedReset = mGetBehComp?.ReturnType != null ? AccessTools.Method(mGetBehComp.ReturnType, ObfuscatedSymbols.Method_CBehaviour_GetPerformFullReset, Type.EmptyTypes) : null;
            var mGetBeh = mGetBehComp?.ReturnType?.GetProperty("Behaviour", F)?.GetGetMethod(true);
            var mGetData = mGetBeh?.ReturnType?.GetProperty("Data", F)?.GetGetMethod(true);
            var mWaitDur = typeof(DXBehaviourData).GetProperty("WaitDuration", F)?.GetGetMethod(true);
            var mWaitStart = typeof(DXBehaviourData).GetProperty("WaitStart", F)?.GetGetMethod(true);
            var mGetCurFixed = typeof(DXBehaviourData).GetProperty("CurrentFixedNode", F)?.GetGetMethod(true);
            var mNodeName = mGetCurFixed?.ReturnType?.GetProperty("Name", F)?.GetGetMethod(true);

            if (mGetDefParams != null && mGetPower != null)
            {
                var dm = new DynamicMethod("TABCoop_SOpt_Power", typeof(int), new[] { typeof(DXEntity) }, mod, true);
                var il = dm.GetILGenerator();
                var lblZ = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Isinst, _tZXEntity);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brfalse_S, lblZ);
                il.Emit(OpCodes.Callvirt, mGetDefParams);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brfalse_S, lblZ);
                il.Emit(OpCodes.Callvirt, mGetPower);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(lblZ);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);
                _fastGetPower = (Func<DXEntity, int>)dm.CreateDelegate(typeof(Func<DXEntity, int>));
            }

            if (mGetLife != null && mGetLifeVal != null)
            {
                var dm = new DynamicMethod("TABCoop_SOpt_LifeVal", typeof(int), new[] { typeof(DXEntity) }, mod, true);
                var il = dm.GetILGenerator();
                var lblZ = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Isinst, _tZXEntity);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brfalse_S, lblZ);
                il.Emit(OpCodes.Callvirt, mGetLife);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brfalse_S, lblZ);
                il.Emit(OpCodes.Callvirt, mGetLifeVal);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(lblZ);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);
                _fastGetLifeVal = (Func<DXEntity, int>)dm.CreateDelegate(typeof(Func<DXEntity, int>));
            }

            if (mGetLife != null && mIsAlive != null)
            {
                var dm = new DynamicMethod("TABCoop_SOpt_Alive", typeof(bool), new[] { typeof(DXEntity) }, mod, true);
                var il = dm.GetILGenerator();
                var lblZ = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Isinst, _tZXEntity);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brfalse_S, lblZ);
                il.Emit(OpCodes.Callvirt, mGetLife);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brfalse_S, lblZ);
                il.Emit(OpCodes.Callvirt, mIsAlive);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(lblZ);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);
                _fastIsAlive = (Func<DXEntity, bool>)dm.CreateDelegate(typeof(Func<DXEntity, bool>));
            }

            if (mGetLife != null && mIsAboutToDie != null)
            {
                var dm = new DynamicMethod("TABCoop_SOpt_AboutDie", typeof(bool), new[] { typeof(DXEntity) }, mod, true);
                var il = dm.GetILGenerator();
                var lblZ = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Isinst, _tZXEntity);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brfalse_S, lblZ);
                il.Emit(OpCodes.Callvirt, mGetLife);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brfalse_S, lblZ);
                il.Emit(OpCodes.Callvirt, mIsAboutToDie);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(lblZ);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);
                _fastIsAboutToDie = (Func<DXEntity, bool>)dm.CreateDelegate(typeof(Func<DXEntity, bool>));
            }

            if (mGetLife != null && mHasFullLife != null && fLifePendingDelta != null)
            {
                // Returns true if CLife.OnUpdate() could decay expectedIncomingDmg or regenerate Life this tick
                // (pendingDelta != 0 || !HasFullLife), which could flip IsAboutToDie from true -> false mid-tick.
                var dm = new DynamicMethod("TABCoop_SOpt_LifeUnstable", typeof(bool), new[] { typeof(DXEntity) }, mod, true);
                var il = dm.GetILGenerator();
                var locLife = il.DeclareLocal(tLife);
                var lblRetTrue = il.DefineLabel();
                var lblPopRetFalse = il.DefineLabel();
                var lblRetFalse = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Isinst, _tZXEntity);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brfalse_S, lblPopRetFalse);
                il.Emit(OpCodes.Callvirt, mGetLife);
                il.Emit(OpCodes.Stloc, locLife);
                il.Emit(OpCodes.Ldloc, locLife);
                il.Emit(OpCodes.Brfalse_S, lblRetFalse);
                il.Emit(OpCodes.Ldloc, locLife);
                il.Emit(OpCodes.Ldfld, fLifePendingDelta);
                il.Emit(OpCodes.Brtrue_S, lblRetTrue);
                il.Emit(OpCodes.Ldloc, locLife);
                il.Emit(OpCodes.Callvirt, mHasFullLife);
                il.Emit(OpCodes.Brfalse_S, lblRetTrue);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(lblPopRetFalse);
                il.Emit(OpCodes.Pop);
                il.MarkLabel(lblRetFalse);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(lblRetTrue);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ret);
                _fastIsLifeUnstableForOverkill = (Func<DXEntity, bool>)dm.CreateDelegate(typeof(Func<DXEntity, bool>));
            }

            if (mCanAtkTarget != null)
            {
                var dm = new DynamicMethod("TABCoop_SOpt_CanAtk", typeof(bool), new[] { typeof(DXEntity), typeof(DXEntity) }, mod, true);
                var il = dm.GetILGenerator();
                var lblF = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Isinst, _tZXEntity);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brfalse_S, lblF);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, mCanAtkTarget);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(lblF);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);
                _fastCanAttackTarget = (Func<DXEntity, DXEntity, bool>)dm.CreateDelegate(typeof(Func<DXEntity, DXEntity, bool>));
            }

            if (mCompEnt != null && fTargetMask != null && fTargetEnt != null && pWasAtk != null &&
                mGetWatcher != null && mWatchRange != null && mCanAvoid != null && mPriority != null &&
                mAtkCmd != null && mRangeBonus != null && mCmdParams != null && mActRange != null &&
                mMinDist != null && mThruWalls != null)
            {
                {
                    var dm = new DynamicMethod("TABCoop_SOpt_CompEnt", typeof(DXEntity), new[] { typeof(object) }, mod, true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, typeof(DXComponent));
                    il.Emit(OpCodes.Callvirt, mCompEnt);
                    il.Emit(OpCodes.Ret);
                    _fastGetCompEntity = (Func<object, DXEntity>)dm.CreateDelegate(typeof(Func<object, DXEntity>));
                }
                {
                    var dm = new DynamicMethod("TABCoop_SOpt_WMask", typeof(uint), new[] { typeof(object) }, mod, true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, tWatcher);
                    il.Emit(OpCodes.Ldfld, fTargetMask);
                    il.Emit(OpCodes.Ret);
                    _fastGetWatcherMask = (Func<object, uint>)dm.CreateDelegate(typeof(Func<object, uint>));
                }
                {
                    var dm = new DynamicMethod("TABCoop_SOpt_WTgt", typeof(DXEntity), new[] { typeof(object) }, mod, true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, tWatcher);
                    il.Emit(OpCodes.Ldfld, fTargetEnt);
                    il.Emit(OpCodes.Ret);
                    _fastGetWatcherTarget = (Func<object, DXEntity>)dm.CreateDelegate(typeof(Func<object, DXEntity>));
                }
                {
                    var dm = new DynamicMethod("TABCoop_SOpt_SetWTgt", typeof(void), new[] { typeof(object), typeof(DXEntity) }, mod, true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, tWatcher);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Isinst, _tZXEntity);
                    il.Emit(OpCodes.Stfld, fTargetEnt);
                    il.Emit(OpCodes.Ret);
                    _fastSetWatcherTarget = (Action<object, DXEntity>)dm.CreateDelegate(typeof(Action<object, DXEntity>));
                }
                {
                    var dm = new DynamicMethod("TABCoop_SOpt_GetWasAtk", typeof(bool), new[] { typeof(object) }, mod, true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, tWatcher);
                    il.Emit(OpCodes.Callvirt, pWasAtk.GetGetMethod(true));
                    il.Emit(OpCodes.Ret);
                    _fastGetWatcherWasAtk = (Func<object, bool>)dm.CreateDelegate(typeof(Func<object, bool>));

                    var dm2 = new DynamicMethod("TABCoop_SOpt_SetWasAtk", typeof(void), new[] { typeof(object), typeof(bool) }, mod, true);
                    var il2 = dm2.GetILGenerator();
                    il2.Emit(OpCodes.Ldarg_0);
                    il2.Emit(OpCodes.Castclass, tWatcher);
                    il2.Emit(OpCodes.Ldarg_1);
                    il2.Emit(OpCodes.Callvirt, pWasAtk.GetSetMethod(true));
                    il2.Emit(OpCodes.Ret);
                    _fastSetWatcherWasAtk = (Action<object, bool>)dm2.CreateDelegate(typeof(Action<object, bool>));
                }

                // GetPlayerWatcherCfgDel
                {
                    var dm = new DynamicMethod("TABCoop_SOpt_PlayerWCfg", typeof(bool),
                        new[]
                        {
                            typeof(DXEntity),
                            typeof(object).MakeByRefType(),
                            typeof(uint).MakeByRefType(),
                            typeof(int).MakeByRefType(),
                            typeof(float).MakeByRefType(),
                            typeof(float).MakeByRefType(),
                            typeof(float).MakeByRefType(),
                            typeof(uint).MakeByRefType(),
                            typeof(bool).MakeByRefType()
                        }, mod, true);
                    var il = dm.GetILGenerator();
                    var locZx = il.DeclareLocal(_tZXEntity);
                    var locW = il.DeclareLocal(tWatcher);
                    var locP = il.DeclareLocal(tParams);
                    var locCmd = il.DeclareLocal(tCmd);
                    var locCmdP = il.DeclareLocal(tCmdP);
                    var locBonus = il.DeclareLocal(typeof(int));
                    var locWr = il.DeclareLocal(typeof(float));
                    var locAr = il.DeclareLocal(typeof(float));

                    var lblFalse = il.DefineLabel();
                    var lblNoCmd = il.DefineLabel();
                    var lblThruOk = il.DefineLabel();

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Isinst, _tZXEntity);
                    il.Emit(OpCodes.Stloc, locZx);
                    il.Emit(OpCodes.Ldloc, locZx);
                    il.Emit(OpCodes.Brfalse, lblFalse);

                    il.Emit(OpCodes.Ldloc, locZx);
                    il.Emit(OpCodes.Callvirt, mGetWatcher);
                    il.Emit(OpCodes.Stloc, locW);
                    il.Emit(OpCodes.Ldloc, locW);
                    il.Emit(OpCodes.Brfalse, lblFalse);

                    il.Emit(OpCodes.Ldloc, locZx);
                    il.Emit(OpCodes.Callvirt, mGetParams);
                    il.Emit(OpCodes.Stloc, locP);
                    il.Emit(OpCodes.Ldloc, locP);
                    il.Emit(OpCodes.Brfalse, lblFalse);

                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldloc, locW);
                    il.Emit(OpCodes.Stind_Ref);

                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Ldloc, locW);
                    il.Emit(OpCodes.Ldfld, fTargetMask);
                    il.Emit(OpCodes.Stind_I4);

                    il.Emit(OpCodes.Ldarg_3);
                    il.Emit(OpCodes.Ldloc, locZx);
                    il.Emit(OpCodes.Callvirt, mPriority);
                    il.Emit(OpCodes.Stind_I4);

                    il.Emit(OpCodes.Ldloc, locZx);
                    il.Emit(OpCodes.Callvirt, mRangeBonus);
                    il.Emit(OpCodes.Stloc, locBonus);

                    il.Emit(OpCodes.Ldloc, locP);
                    il.Emit(OpCodes.Callvirt, mWatchRange);
                    il.Emit(OpCodes.Conv_R4);
                    il.Emit(OpCodes.Ldloc, locBonus);
                    il.Emit(OpCodes.Conv_R4);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, locWr);

                    il.Emit(OpCodes.Ldarg_S, (byte)4);
                    il.Emit(OpCodes.Ldloc, locWr);
                    il.Emit(OpCodes.Stind_R4);

                    // Defaults when CurrentAttackCommand == null: actionRange = watchRange (vanilla keeps num = WatchRange + RangeBonus),
                    // minDist = 0f, opaqueMask = 2u.
                    il.Emit(OpCodes.Ldarg_S, (byte)5);
                    il.Emit(OpCodes.Ldloc, locWr);
                    il.Emit(OpCodes.Stind_R4);
                    il.Emit(OpCodes.Ldarg_S, (byte)6);
                    il.Emit(OpCodes.Ldc_R4, 0f);
                    il.Emit(OpCodes.Stind_R4);
                    il.Emit(OpCodes.Ldarg_S, (byte)7);
                    il.Emit(OpCodes.Ldc_I4_2);
                    il.Emit(OpCodes.Stind_I4);

                    il.Emit(OpCodes.Ldloc, locZx);
                    il.Emit(OpCodes.Callvirt, mAtkCmd);
                    il.Emit(OpCodes.Stloc, locCmd);
                    il.Emit(OpCodes.Ldloc, locCmd);
                    il.Emit(OpCodes.Brfalse_S, lblNoCmd);

                    il.Emit(OpCodes.Ldloc, locCmd);
                    il.Emit(OpCodes.Callvirt, mCmdParams);
                    il.Emit(OpCodes.Stloc, locCmdP);
                    il.Emit(OpCodes.Ldloc, locCmdP);
                    il.Emit(OpCodes.Brfalse_S, lblNoCmd);

                    var mMathMin = typeof(Math).GetMethod("Min", new[] { typeof(float), typeof(float) });
                    il.Emit(OpCodes.Ldloc, locWr);
                    il.Emit(OpCodes.Ldloc, locCmdP);
                    il.Emit(OpCodes.Callvirt, mActRange);
                    il.Emit(OpCodes.Ldloc, locBonus);
                    il.Emit(OpCodes.Conv_R4);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Call, mMathMin);
                    il.Emit(OpCodes.Stloc, locAr);

                    il.Emit(OpCodes.Ldarg_S, (byte)5);
                    il.Emit(OpCodes.Ldloc, locAr);
                    il.Emit(OpCodes.Stind_R4);

                    il.Emit(OpCodes.Ldarg_S, (byte)6);
                    il.Emit(OpCodes.Ldloc, locCmdP);
                    il.Emit(OpCodes.Callvirt, mMinDist);
                    il.Emit(OpCodes.Stind_R4);

                    il.Emit(OpCodes.Ldloc, locCmdP);
                    il.Emit(OpCodes.Callvirt, mThruWalls);
                    il.Emit(OpCodes.Brtrue_S, lblThruOk);
                    il.Emit(OpCodes.Ldarg_S, (byte)7);
                    il.Emit(OpCodes.Ldc_I4, 6146);
                    il.Emit(OpCodes.Stind_I4);
                    il.MarkLabel(lblThruOk);

                    il.MarkLabel(lblNoCmd);
                    il.Emit(OpCodes.Ldarg_S, (byte)8);
                    il.Emit(OpCodes.Ldloc, locP);
                    il.Emit(OpCodes.Callvirt, mCanAvoid);
                    il.Emit(OpCodes.Stind_I1);

                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Ret);

                    il.MarkLabel(lblFalse);
                    il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldnull); il.Emit(OpCodes.Stind_Ref);
                    il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);
                    il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);
                    il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Stind_R4);
                    il.Emit(OpCodes.Ldarg_S, (byte)5); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Stind_R4);
                    il.Emit(OpCodes.Ldarg_S, (byte)6); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Stind_R4);
                    il.Emit(OpCodes.Ldarg_S, (byte)7); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);
                    il.Emit(OpCodes.Ldarg_S, (byte)8); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I1);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ret);

                    _fastGetPlayerWatcherCfg = (GetPlayerWatcherCfgDel)dm.CreateDelegate(typeof(GetPlayerWatcherCfgDel));
                }
            }

            if (mGetBehComp != null && mGetBeh != null && mGetData != null &&
                mWaitDur != null && mWaitStart != null && mGetCurFixed != null && mNodeName != null)
            {
                var mOptHasVal = typeof(double?).GetProperty("HasValue")?.GetGetMethod();
                var mOptGetVal = typeof(double?).GetProperty("Value")?.GetGetMethod();
                var mStrEq = typeof(string).GetMethod("Equals", new[] { typeof(string), typeof(string), typeof(StringComparison) });
                if (mOptHasVal != null && mOptGetVal != null && mStrEq != null)
                {
                    var dm = new DynamicMethod("TABCoop_SOpt_IsWait", typeof(bool),
                        new[] { typeof(DXEntity), typeof(double) }, mod, true);
                    var il = dm.GetILGenerator();
                    var locComp = il.DeclareLocal(mGetBehComp.ReturnType);
                    var locData = il.DeclareLocal(typeof(DXBehaviourData));
                    var locNode = il.DeclareLocal(mGetCurFixed.ReturnType);
                    var locWs = il.DeclareLocal(typeof(double?));
                    var locDur = il.DeclareLocal(typeof(int));
                    var lblPopF = il.DefineLabel();
                    var lblF = il.DefineLabel();

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Isinst, _tZXEntity);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brfalse, lblPopF);
                    il.Emit(OpCodes.Callvirt, mGetBehComp);
                    il.Emit(OpCodes.Stloc, locComp);
                    il.Emit(OpCodes.Ldloc, locComp);
                    il.Emit(OpCodes.Brfalse, lblF);
                    if (mBehNeedReset != null)
                    {
                        il.Emit(OpCodes.Ldloc, locComp);
                        il.Emit(OpCodes.Callvirt, mBehNeedReset);
                        il.Emit(OpCodes.Brtrue, lblF);
                    }
                    il.Emit(OpCodes.Ldloc, locComp);
                    il.Emit(OpCodes.Callvirt, mGetBeh);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brfalse, lblPopF);
                    il.Emit(OpCodes.Callvirt, mGetData);
                    il.Emit(OpCodes.Isinst, typeof(DXBehaviourData));
                    il.Emit(OpCodes.Stloc, locData);
                    il.Emit(OpCodes.Ldloc, locData);
                    il.Emit(OpCodes.Brfalse_S, lblF);

                    il.Emit(OpCodes.Ldloc, locData);
                    il.Emit(OpCodes.Callvirt, mWaitDur);
                    il.Emit(OpCodes.Stloc, locDur);
                    il.Emit(OpCodes.Ldloc, locDur);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ble_S, lblF);

                    il.Emit(OpCodes.Ldloc, locData);
                    il.Emit(OpCodes.Callvirt, mGetCurFixed);
                    il.Emit(OpCodes.Stloc, locNode);
                    il.Emit(OpCodes.Ldloc, locNode);
                    il.Emit(OpCodes.Brfalse_S, lblF);

                    il.Emit(OpCodes.Ldloc, locData);
                    il.Emit(OpCodes.Callvirt, mWaitStart);
                    il.Emit(OpCodes.Stloc, locWs);
                    il.Emit(OpCodes.Ldloca, locWs);
                    il.Emit(OpCodes.Call, mOptHasVal);
                    il.Emit(OpCodes.Brfalse_S, lblF);

                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldloca, locWs);
                    il.Emit(OpCodes.Call, mOptGetVal);
                    il.Emit(OpCodes.Ldloc, locDur);
                    il.Emit(OpCodes.Conv_R8);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Bge_Un_S, lblF);

                    il.Emit(OpCodes.Ldloc, locNode);
                    il.Emit(OpCodes.Callvirt, mNodeName);
                    il.Emit(OpCodes.Ldstr, "Wait");
                    il.Emit(OpCodes.Ldc_I4, (int)StringComparison.Ordinal);
                    il.Emit(OpCodes.Call, mStrEq);
                    il.Emit(OpCodes.Ret);

                    il.MarkLabel(lblPopF);
                    il.Emit(OpCodes.Pop);
                    il.MarkLabel(lblF);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ret);
                    _fastIsBehaviourWaiting = (Func<DXEntity, double, bool>)dm.CreateDelegate(typeof(Func<DXEntity, double, bool>));
                }
            }
        }

        private static TryGetKinematicStepInfoDel CompileKinematicInfoReader(
            Module mod, Type tZxEnt, Type tMov, MethodInfo mGetMov, MethodInfo mGetPathMask,
            FieldInfo fMovEnable, FieldInfo fMovTargetPos, FieldInfo fMovPath, FieldInfo fMovSpeed,
            MethodInfo mMovIsJumping, MethodInfo mMovGetCellPt)
        {
            var dm = new DynamicMethod("TABCoop_SOpt_KinInfo", typeof(bool),
                new[]
                {
                    typeof(DXEntity),
                    typeof(PointF).MakeByRefType(),
                    typeof(float).MakeByRefType(),
                    typeof(uint).MakeByRefType(),
                    typeof(bool).MakeByRefType()
                }, mod, true);
            var il = dm.GetILGenerator();
            var locZx = il.DeclareLocal(tZxEnt);
            var locMov = il.DeclareLocal(tMov);
            var locPath = il.DeclareLocal(typeof(List<Point>));

            var mPfOptHasVal = typeof(PointF?).GetProperty("HasValue").GetGetMethod();
            var mPfOptVal = typeof(PointF?).GetProperty("Value").GetGetMethod();
            var mListCount = typeof(List<Point>).GetProperty("Count").GetGetMethod();
            var mListGetItem = typeof(List<Point>).GetMethod("get_Item", new[] { typeof(int) });

            var lblF = il.DefineLabel();
            var lblNoPath = il.DefineLabel();
            var lblHaveDest = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Initobj, typeof(PointF));
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Stind_R4);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stind_I1);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, tZxEnt);
            il.Emit(OpCodes.Stloc, locZx);
            il.Emit(OpCodes.Ldloc, locZx);
            il.Emit(OpCodes.Brfalse, lblF);

            il.Emit(OpCodes.Ldloc, locZx);
            il.Emit(OpCodes.Callvirt, mGetMov);
            il.Emit(OpCodes.Stloc, locMov);
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Brfalse, lblF);

            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldfld, fMovEnable);
            il.Emit(OpCodes.Brfalse, lblF);

            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Call, mMovIsJumping);
            il.Emit(OpCodes.Brtrue, lblF);

            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldflda, fMovTargetPos);
            il.Emit(OpCodes.Call, mPfOptHasVal);
            il.Emit(OpCodes.Brfalse, lblF);

            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldfld, fMovPath);
            il.Emit(OpCodes.Stloc, locPath);
            il.Emit(OpCodes.Ldloc, locPath);
            il.Emit(OpCodes.Brfalse_S, lblNoPath);
            il.Emit(OpCodes.Ldloc, locPath);
            il.Emit(OpCodes.Callvirt, mListCount);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ble_S, lblNoPath);

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldloc, locPath);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Callvirt, mListGetItem);
            il.Emit(OpCodes.Call, mMovGetCellPt);
            il.Emit(OpCodes.Stobj, typeof(PointF));
            il.Emit(OpCodes.Ldarg_S, (byte)4);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stind_I1);
            il.Emit(OpCodes.Br_S, lblHaveDest);

            il.MarkLabel(lblNoPath);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldflda, fMovTargetPos);
            il.Emit(OpCodes.Call, mPfOptVal);
            il.Emit(OpCodes.Stobj, typeof(PointF));

            il.MarkLabel(lblHaveDest);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldloc, locMov);
            il.Emit(OpCodes.Ldfld, fMovSpeed);
            il.Emit(OpCodes.Stind_R4);

            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldloc, locZx);
            il.Emit(OpCodes.Callvirt, mGetPathMask);
            il.Emit(OpCodes.Stind_I4);

            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(lblF);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            return (TryGetKinematicStepInfoDel)dm.CreateDelegate(typeof(TryGetKinematicStepInfoDel));
        }

        // =====================================================================
        // Module M2-HalfA: Two-Phase Parallel physFor1 (StartUpdatePhysics)
        // =====================================================================

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsStandardPhys1Type(Type t)
        {
            RuntimeTypeHandle h = t.TypeHandle;
            if (_stdPhys1TypeCache.TryGetValue(h, out byte v))
                return v == 1;
            return ClassifyStandardPhys1TypeSlow(t, h) == 1;
        }

        private static byte ClassifyStandardPhys1TypeSlow(Type t, RuntimeTypeHandle h)
        {
            if (!_metaInit) EnsureMeta();
            if (_tZXEntity == null)
                return 2;

            lock (_typeCacheLock)
            {
                if (_stdPhys1TypeCache.TryGetValue(h, out byte v))
                    return v;

                byte res = 2;
                var m = t.GetMethod("OnStartUpdatePhysics", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null && m.DeclaringType == typeof(DXEntity) && _tZXEntity.IsAssignableFrom(t))
                    res = 1;

                var copy = new Dictionary<RuntimeTypeHandle, byte>(_stdPhys1TypeCache) { [h] = res };
                _stdPhys1TypeCache = copy;
                return res;
            }
        }

        internal static int ComputeEffectivePhys1WorkerCount(
            int sliceTotal,
            int activeUpdateCount,
            bool hasActiveUpdateCount,
            int dormantCount,
            int parkedKinematicCount,
            int configuredWorkers)
        {
            if (sliceTotal < 512 || configuredWorkers <= 1)
                return 1;

            // DXPhysicWorld.Bodies includes static buildings/walls, sensors, dormant zombies,
            // and parked kinematic bodies. Estimate actual awake moving bodies so early/mid-game
            // scenes with lots of walls don't pay Parallel.For + ThreadPool contention overhead.
            int estAwake = hasActiveUpdateCount
                ? Math.Min(sliceTotal, Math.Max(0, activeUpdateCount - dormantCount - parkedKinematicCount))
                : Math.Max(0, sliceTotal - dormantCount - parkedKinematicCount);
            if (estAwake < 512)
                return 1;
            if (estAwake < 1200)
                return Math.Min(configuredWorkers, 2);
            return Math.Min(MaxWorkers, configuredWorkers);
        }

        internal static bool TryRunParallelStartUpdatePhysics(int start, int end)
        {
            if (!OptPhysBridgeParActive) return false;
            EnsureMeta();
            bool detPhys = DeterministicPhysics.DeterministicPhysicsWorld.IsActive;
            if (!_metaValid || (!detPhys && !LockstepClock.NativePhysicsDirectAccessor.IsEnabled))
                return false;

            var bodies = DXPhysicWorld.Bodies;
            if (bodies == null || start < 0 || end < start || end > bodies.Count)
                return false;

            int total = end - start;
            int dormCnt = ZombieSimulationLodManager.LastTickDormantZombieCount;
            int totalZ = ZombieSimulationLodManager.LastTickTotalZombieCount;
            int syncedDyn = LockstepClock.SyncedDynamicBodyCount;
            int workerCount;
            if (syncedDyn > 0)
            {
                // SyncedDynamicBodyCount excludes local 0x8000... VFX, M6-parked bodies, and off-map dormant bodies.
                // Subtract only the remaining on-map dormant bodies so Host and Client compute an identical,
                // never double-subtracted awake moving count.
                int onMapDormant = Math.Max(0, dormCnt - ZombieSimulationLodManager.DormantOffMapParkedCount);
                workerCount = ComputeEffectivePhys1WorkerCount(
                    total,
                    syncedDyn,
                    hasActiveUpdateCount: true,
                    dormantCount: onMapDormant,
                    parkedKinematicCount: 0,
                    configuredWorkers: Math.Min(MaxWorkers, Math.Max(1, TestHarnessConfig.ParallelWorkers)));
            }
            else if (totalZ > 0)
            {
                workerCount = ComputeEffectivePhys1WorkerCount(
                    total,
                    totalZ,
                    hasActiveUpdateCount: true,
                    dormantCount: dormCnt,
                    parkedKinematicCount: _kinematicCount,
                    configuredWorkers: Math.Min(MaxWorkers, Math.Max(1, TestHarnessConfig.ParallelWorkers)));
            }
            else
            {
                workerCount = ComputeEffectivePhys1WorkerCount(
                    total,
                    0,
                    hasActiveUpdateCount: false,
                    dormantCount: dormCnt,
                    parkedKinematicCount: _kinematicCount,
                    configuredWorkers: Math.Min(MaxWorkers, Math.Max(1, TestHarnessConfig.ParallelWorkers)));
            }
            bool hasDorm = ZombieSimulationLodManager.TryGetDormancyTableForPhys1(out int[] dormArr, out ulong[] dormIdArr, out int dormStamp);
            // When workerCount <= 1 (1-core Client or low awake count), still run worker 0 inline whenever
            // DetPhys, dormancy, or M6 parking is active (or total >= 128) so W=1 and W=4 execute the
            // EXACT SAME steering math, direct handle writes, and M6/dormant skip logic without Parallel.For overhead.
            if (workerCount <= 1 && !detPhys && !hasDorm && _kinematicCount == 0 && total < 128)
                return false;

            var game = DXGame.Current;
            int simTimeInt = DXGame.LastGameTimeIAUpdate > 0.0
                ? (int)DXGame.LastGameTimeIAUpdate
                : (game?.GameTimeInt ?? 0);

            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive;

            int chunkCount;
            if (workerCount <= 1)
            {
                workerCount = 1;
                chunkCount = 1;
                RunParallelPhys1Worker(0, bodies, start, end, simTimeInt, hasDorm, dormArr, dormIdArr, dormStamp, detPhys);
            }
            else
            {
                chunkCount = Math.Min(MaxParallelChunks, Math.Max(workerCount * 4, total / 512));
                if (chunkCount > total) chunkCount = total;
                SimWorkerPool.Shared.RunChunks(chunkCount, workerCount, c =>
                {
                    int cStart = start + (int)(((long)total * c) / chunkCount);
                    int cEnd = start + (int)(((long)total * (c + 1)) / chunkCount);
                    RunParallelPhys1Worker(c, bodies, cStart, cEnd, simTimeInt, hasDorm, dormArr, dormIdArr, dormStamp, detPhys);
                });
            }

            // Phase 1B: Drain all sleeping-island / non-standard / braking bodies strictly in ascending chunk & index order.
            long totalFast = 0;
            long totalFallback = 0;
            long totalSkip = 0;
            for (int c = 0; c < chunkCount; c++)
            {
                totalFast += _phys1FastCounts[c];
                totalSkip += _phys1SkipCounts[c];
                var fb = _phys1FallbackQueues[c];
                int fbCount = fb.Count;
                totalFallback += fbCount;
                for (int k = 0; k < fbCount; k++)
                {
                    DXPhysicBody b = bodies[fb[k]];
                    DXEntity ent = b?.GameEntity;
                    if (ent != null)
                        _fastStartUpdatePhysics(ent);
                }
                fb.Clear();
            }

            if (samplePerf)
            {
                DiagPhys1ParFast += totalFast;
                DiagPhys1ParFallback += totalFallback;
                if (totalSkip > 0)
                    ZombieSimulationLodManager.DiagWindowPhys1Bypassed += totalSkip;
            }
            return true;
        }

        private static void RunParallelPhys1Worker(
            int chunkIdx,
            List<DXPhysicBody> bodies,
            int sliceStart,
            int sliceEnd,
            int simTimeInt,
            bool hasDorm,
            int[] dormArr,
            ulong[] dormIdArr,
            int dormStamp,
            bool detPhys)
        {
            var fb = _phys1FallbackQueues[chunkIdx];
            fb.Clear();
            long fastCount = 0;
            long skipCount = 0;
            int dormLen = (dormArr != null && dormIdArr != null) ? Math.Min(dormArr.Length, dormIdArr.Length) : 0;
            bool kinActive = _kinematicCount > 0;

            for (int i = sliceStart; i < sliceEnd; i++)
            {
                DXPhysicBody b = bodies[i];
                if (b == null) continue;
                DXEntity ent = b.GameEntity;
                if (ent == null) continue;

                IntPtr h = b.Handle;
                if (h == IntPtr.Zero || ent.PhysicalType != DXBodyType.Dynamic)
                {
                    if (ent.PhysicalType == DXBodyType.Sensor || _fastGetEvtStartPhys(ent) != null || !IsStandardPhys1Type(ent.GetType()))
                        fb.Add(i);
                    continue;
                }

                int rawIdx = _fastGetRawIndex(ent);
                if (kinActive && IsKinematicBodyParked(ent))
                {
                    skipCount++;
                    continue;
                }

                if (ZombieSimulationLodManager.IsDormantBodyParkedOffMap(ent))
                {
                    skipCount++;
                    continue;
                }

                ulong entId = ent.ID;
                bool bodyAtRest = detPhys
                    ? DeterministicPhysics.DeterministicPhysicsWorld.IsBodyAtRestZeroVelAndForce(h)
                    : LockstepClock.NativePhysicsDirectAccessor.IsBodyAtRestZeroVelAndForce(h);
                if (hasDorm && entId != 0UL && (uint)rawIdx < (uint)dormLen
                    && dormIdArr[rawIdx] == entId
                    && (dormArr[rawIdx] == dormStamp || dormArr[rawIdx] == int.MaxValue)
                    && bodyAtRest)
                {
                    skipCount++;
                    continue;
                }

                Delegate evt = _fastGetEvtStartPhys(ent);
                if (evt == null)
                {
                    if (!IsStandardPhys1Type(ent.GetType()))
                        fb.Add(i);
                    continue;
                }

                if (!IsStandardPhys1Type(ent.GetType())
                    || (evt is MulticastDelegate md && _fastGetInvocationList(md) != null)
                    || !ReferenceEquals(evt.Method, _mCMovableStartPhys))
                {
                    fb.Add(i);
                    continue;
                }

                if (!_fastEvalParallelSteer(
                        ent,
                        simTimeInt,
                        out PointF targetDest,
                        out float stepSpeed,
                        out bool isNoOp,
                        out object spriteToSync,
                        out float syncedProg))
                {
                    fb.Add(i);
                    continue;
                }

                if (isNoOp)
                {
                    if (stepSpeed < 0f)
                    {
                        if (detPhys)
                        {
                            if (DeterministicPhysics.DeterministicPhysicsWorld.TryReadVelQ16(h, out int checkVx, out int checkVy))
                            {
                                ulong vSq = (ulong)((long)checkVx * checkVx) + (ulong)((long)checkVy * checkVy);
                                if (vSq >= 42949673UL) // 0.01 * 2^32
                                {
                                    fb.Add(i);
                                    continue;
                                }
                            }
                        }
                        else
                        {
                            PointF checkVel = LockstepClock.NativePhysicsDirectAccessor.ReadVel(h);
                            if (checkVel.LengthSquared() >= 0.01f)
                            {
                                fb.Add(i);
                                continue;
                            }
                        }
                    }
                    fastCount++;
                    continue;
                }

                if (detPhys && TestHarnessConfig.HeteroLogicUlp == 0 && !TestHarnessConfig.ProbeUlpCross)
                {
                    if (!DeterministicPhysics.DeterministicPhysicsWorld.TryReadStateForPhys1Q16(
                            h, out int vxQ16, out int vyQ16, out int massQ8, out long curFxQ16, out long curFyQ16))
                    {
                        fb.Add(i);
                        continue;
                    }

                    if (spriteToSync != null)
                        _fastSetSpriteProg(spriteToSync, syncedProg);

                    // Pure-integer Q16 steering force: eliminates cross-CPU float Normalize()/FMA/FTZ
                    // rounding differences and FloatToForceQ16 boundary crossings across awake hordes.
                    PointF entPos = _fastGetRawPos(ent);
                    long dxQ16 = (long)DeterministicPhysics.FixedMath.FloatToQ16(targetDest.X) - DeterministicPhysics.FixedMath.FloatToQ16(entPos.X);
                    long dyQ16 = (long)DeterministicPhysics.FixedMath.FloatToQ16(targetDest.Y) - DeterministicPhysics.FixedMath.FloatToQ16(entPos.Y);
                    long speedQ16 = DeterministicPhysics.FixedMath.FloatToQ16(stepSpeed);
                    ulong distSqQ32 = (ulong)(dxQ16 * dxQ16) + (ulong)(dyQ16 * dyQ16);
                    ulong speedSqQ32 = (ulong)(speedQ16 * speedQ16);

                    long desiredVxQ16, desiredVyQ16;
                    bool popNext = distSqQ32 <= (speedSqQ32 / 144UL);
                    if (popNext)
                    {
                        _fastSetMovPopFlag(ent, true);
                        desiredVxQ16 = dxQ16;
                        desiredVyQ16 = dyQ16;
                    }
                    else
                    {
                        long distQ16 = DeterministicPhysics.FixedMath.ISqrt64(distSqQ32);
                        if (distQ16 > 0L)
                        {
                            desiredVxQ16 = (dxQ16 * speedQ16) / distQ16;
                            desiredVyQ16 = (dyQ16 * speedQ16) / distQ16;
                        }
                        else
                        {
                            desiredVxQ16 = 0L;
                            desiredVyQ16 = 0L;
                        }
                    }

                    long numX = (desiredVxQ16 - vxQ16) * (long)massQ8 * 12L;
                    long numY = (desiredVyQ16 - vyQ16) * (long)massQ8 * 12L;
                    long dfxQ16 = numX >= 0L ? ((numX + 128L) >> 8) : -(((-numX) + 128L) >> 8);
                    long dfyQ16 = numY >= 0L ? ((numY + 128L) >> 8) : -(((-numY) + 128L) >> 8);
                    DeterministicPhysics.DeterministicPhysicsWorld.WriteForceDirectQ16(h, curFxQ16 + dfxQ16, curFyQ16 + dfyQ16);
                    fastCount++;
                    continue;
                }

                PointF vel;
                float mass;
                PointF curForce;
                if (detPhys)
                {
                    if (!DeterministicPhysics.DeterministicPhysicsWorld.TryReadStateForPhys1(h, out vel, out mass, out curForce))
                    {
                        fb.Add(i);
                        continue;
                    }
                }
                else
                {
                    if (!LockstepClock.NativePhysicsDirectAccessor.CanDirectWriteAwakeForce(h))
                    {
                        fb.Add(i);
                        continue;
                    }
                    vel = LockstepClock.NativePhysicsDirectAccessor.ReadVel(h);
                    mass = LockstepClock.NativePhysicsDirectAccessor.ReadMass(h);
                    curForce = LockstepClock.NativePhysicsDirectAccessor.ReadForce(h);
                }

                if (spriteToSync != null)
                    _fastSetSpriteProg(spriteToSync, syncedProg);

                PointF entPosFallback = _fastGetRawPos(ent);
                PointF diff = targetDest.Minus(entPosFallback);

                bool popNextFallback = (double)diff.LengthSquared() <= (double)(stepSpeed * stepSpeed) / 144.0;
                PointF newForce;
                if (popNextFallback)
                {
                    _fastSetMovPopFlag(ent, true);
                    newForce = diff.Minus(vel).Multiply(mass / (1f / 12f)).Add(curForce);
                }
                else
                {
                    newForce = diff.Normalize().Multiply(stepSpeed).Minus(vel).Multiply(mass / (1f / 12f)).Add(curForce);
                }

                if (detPhys)
                    DeterministicPhysics.DeterministicPhysicsWorld.WriteForceDirect(h, newForce);
                else
                    LockstepClock.NativePhysicsDirectAccessor.WriteAwakeForceDirect(h, newForce);
                fastCount++;
            }

            _phys1FastCounts[chunkIdx] = fastCount;
            _phys1SkipCounts[chunkIdx] = skipCount;
        }

        // =====================================================================
        // Module M3: Flat Component-Bypassed Zombie Update on Non-%3 Ticks
        // =====================================================================

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsStandardZombieUpdateType(Type t)
        {
            RuntimeTypeHandle h = t.TypeHandle;
            if (_stdZombieUpdateTypeCache.TryGetValue(h, out byte v))
                return v == 1;
            return ClassifyStandardZombieUpdateTypeSlow(t, h) == 1;
        }

        private static byte ClassifyStandardZombieUpdateTypeSlow(Type t, RuntimeTypeHandle h)
        {
            if (!_metaInit) EnsureMeta();
            if (_mZombieOnUpdate == null || _tZombie == null)
                return 2;

            lock (_typeCacheLock)
            {
                if (_stdZombieUpdateTypeCache.TryGetValue(h, out byte v))
                    return v;

                byte res = 2;
                var m = t.GetMethod("OnUpdate", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null && m.DeclaringType == _tZombie)
                    res = 1;

                var copy = new Dictionary<RuntimeTypeHandle, byte>(_stdZombieUpdateTypeCache) { [h] = res };
                _stdZombieUpdateTypeCache = copy;
                return res;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsJumpCapableZombieType(Type t)
        {
            if (t == null) return false;
            RuntimeTypeHandle h = t.TypeHandle;
            if (_jumpCapableTypeCache.TryGetValue(h, out byte v))
                return v == 1;
            return ClassifyJumpCapableZombieTypeSlow(t, h) == 1;
        }

        private static byte ClassifyJumpCapableZombieTypeSlow(Type t, RuntimeTypeHandle h)
        {
            if (!_metaInit) EnsureMeta();
            Type tHarpy = _tHarpy ?? GameBridge.TypeZombieHarpy;
            if (tHarpy == null)
                return 2;

            lock (_typeCacheLock)
            {
                if (_jumpCapableTypeCache.TryGetValue(h, out byte v))
                    return v;

                byte res = tHarpy.IsAssignableFrom(t) ? (byte)1 : (byte)2;
                var copy = new Dictionary<RuntimeTypeHandle, byte>(_jumpCapableTypeCache) { [h] = res };
                _jumpCapableTypeCache = copy;
                return res;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsEntityJumpingFast(DXEntity ent)
        {
            return ent != null && _fastIsEntityJumping != null && _fastIsEntityJumping(ent);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsInFarWildernessNoPlayerZone(DXEntity ent)
        {
            if (!_farKinematicEngaged || ent == null || _farZoneTileDim <= 0 || _fastGetRawCell == null)
                return false;
            Point c = _fastGetRawCell(ent);
            int tx = c.X >> 2;
            int ty = c.Y >> 2;
            int dim = _farZoneTileDim;
            if ((uint)tx >= (uint)dim || (uint)ty >= (uint)dim)
                return false;
            int idx = ty * dim + tx;
            return (uint)idx < (uint)_farZone10Mask.Length && _farZone10Mask[idx] == 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool CanRunFlatZombieUpdate(
            DXEntity entity,
            int simTick,
            bool skipLodStep,
            bool showFullMap,
            bool hideEnemies,
            bool knownStdUpdate)
        {
            if (!knownStdUpdate || !OptFlatMarchActive || entity == null)
                return false;
            if (!_metaInit) EnsureMeta();
            if (_fastFlatZombieStep == null)
                return false;

            int signedSum = simTick + entity.HashCode;
            // Refresh minimap-only %3 cadence at %15 (0.5s, 2Hz) while keeping CLife (%15), Zombie.OnUpdate (%30),
            // CBehaviour (%2), and CMovable (%2) 100% vanilla on Zone 0 combat ticks.
            if ((signedSum % 15) == 0)
                return false;

            // Even ticks (%2 == 0) execute CBehaviour & CMovable gate unless skipLodStep.
            // On skipLodStep even ticks, ZombieSimulationLodManager runs exact CInvisibleWhenNotWatched
            // visual opacity fading inline after RunFlatZombieStepDirect, unlocking M3 on 14/15 ticks.
            if ((signedSum % 2) == 0 && !skipLodStep)
                return false;

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool RunFlatZombieStepDirectNoStats(DXEntity entity)
        {
            return _fastFlatZombieStep != null && _fastFlatZombieStep(entity);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool RunFlatZombieStepDirect(DXEntity entity)
        {
            if (_fastFlatZombieStep == null || !_fastFlatZombieStep(entity))
                return false;

            if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                DiagFlatMarchHits++;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryRunFlatZombieUpdate(
            DXEntity entity,
            int simTick,
            bool skipLodStep,
            bool showFullMap,
            bool hideEnemies,
            bool knownStdUpdate = true)
        {
            if (!CanRunFlatZombieUpdate(entity, simTick, skipLodStep, showFullMap, hideEnemies,
                    knownStdUpdate || (entity != null && IsStandardZombieUpdateType(entity.GetType()))))
                return false;

            return RunFlatZombieStepDirect(entity);
        }

        // =====================================================================
        // Module M4: O(K) Exact Top-2 Target Selection + Player Parallel Perception
        // =====================================================================

        internal static bool TrySelectNearestOverkillLinear(List<DXEntity> entities, DXEntity owner)
        {
            if (!OptHumanWatchParActive || entities == null || entities.Count < 6 || owner == null)
                return false;
            EnsureMeta();
            if (_fastIsAboutToDie == null || _fastGetRawCell == null)
                return false;

            Point origin = _fastGetRawCell(owner);
            int count = entities.Count;
            int bestIdx = -1;
            int bestDist = int.MaxValue;
            ulong bestId = ulong.MaxValue;

            for (int i = 0; i < count; i++)
            {
                DXEntity cand = entities[i];
                if (cand == null || _fastIsAboutToDie(cand))
                    continue;
                int d = _fastGetRawCell(cand).DistanceFast(origin);
                ulong cid = cand.ID;
                if (bestIdx < 0 || d < bestDist || (d == bestDist && cid < bestId))
                {
                    bestIdx = i;
                    bestDist = d;
                    bestId = cid;
                }
            }

            if (bestIdx > 0)
            {
                DXEntity tmp = entities[0];
                entities[0] = entities[bestIdx];
                entities[bestIdx] = tmp;
            }

            if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                DiagLinearTopSelectHits++;
            return true;
        }

        internal static bool TrySelectPriorityTargetsLinear(
            List<DXEntity> entities,
            DXEntity owner,
            int prioMode,
            bool onlyActionRange)
        {
            if (!OptHumanWatchParActive || entities == null || entities.Count < 6 || owner == null)
                return false;
            if (prioMode != 1 && prioMode != 2)
                return false;
            EnsureMeta();
            if (_fastGetPower == null || _fastGetLifeVal == null || _fastIsAboutToDie == null ||
                _fastCanAttackTarget == null || _fastGetPlayerWatcherCfg == null || _fastGetRawCell == null)
                return false;

            if (!_fastGetPlayerWatcherCfg(owner, out _, out _, out _, out _, out float actionRange, out _, out _, out bool canAvoidOverkill))
                return false;

            Point originCell = _fastGetRawCell(owner);
            PointF ownerPos = _fastGetRawPos(owner);
            int count = entities.Count;

            int bestAnyIdx = -1;
            int bestAnyPrimary = 0;
            int bestAnyDist = int.MaxValue;
            ulong bestAnyId = ulong.MaxValue;

            int bestLiveIdx = -1;
            int bestLivePrimary = 0;
            int bestLiveDist = int.MaxValue;
            ulong bestLiveId = ulong.MaxValue;

            for (int i = 0; i < count; i++)
            {
                DXEntity cand = entities[i];
                if (cand == null) continue;

                bool passes = onlyActionRange
                    ? _fastCanAttackTarget(owner, cand)
                    : _fastGetRawPos(cand).InRange(ownerPos, actionRange);
                if (!passes)
                    continue;

                // Primary metric minimized: Mode 1 (Strongest) => -Power; Mode 2 (Weakest) => +Life
                int primary = prioMode == 1 ? -_fastGetPower(cand) : _fastGetLifeVal(cand);
                int dist = _fastGetRawCell(cand).DistanceFast(originCell);
                ulong cid = cand.ID;

                if (IsBetterRank(bestAnyIdx < 0, primary, dist, cid, bestAnyPrimary, bestAnyDist, bestAnyId))
                {
                    bestAnyIdx = i;
                    bestAnyPrimary = primary;
                    bestAnyDist = dist;
                    bestAnyId = cid;
                }

                if (canAvoidOverkill && !_fastIsAboutToDie(cand))
                {
                    if (IsBetterRank(bestLiveIdx < 0, primary, dist, cid, bestLivePrimary, bestLiveDist, bestLiveId))
                    {
                        bestLiveIdx = i;
                        bestLivePrimary = primary;
                        bestLiveDist = dist;
                        bestLiveId = cid;
                    }
                }
            }

            if (onlyActionRange)
            {
                if (bestAnyIdx >= 0)
                {
                    DXEntity bestAnyEnt = entities[bestAnyIdx];
                    DXEntity bestLiveEnt = bestLiveIdx >= 0 ? entities[bestLiveIdx] : null;
                    if (bestAnyIdx != 0)
                    {
                        DXEntity tmp = entities[0];
                        entities[0] = bestAnyEnt;
                        entities[bestAnyIdx] = tmp;
                    }
                    if (bestLiveEnt != null && !ReferenceEquals(bestLiveEnt, bestAnyEnt) && entities.Count > 1)
                    {
                        int curLiveIdx = ReferenceEquals(entities[bestAnyIdx], bestLiveEnt) ? bestAnyIdx : bestLiveIdx;
                        if (curLiveIdx > 1)
                        {
                            DXEntity tmp2 = entities[1];
                            entities[1] = entities[curLiveIdx];
                            entities[curLiveIdx] = tmp2;
                        }
                    }
                }
            }
            else if (canAvoidOverkill)
            {
                if (bestLiveIdx > 0)
                {
                    DXEntity tmp = entities[0];
                    entities[0] = entities[bestLiveIdx];
                    entities[bestLiveIdx] = tmp;
                }
            }
            else
            {
                if (bestAnyIdx > 0)
                {
                    DXEntity tmp = entities[0];
                    entities[0] = entities[bestAnyIdx];
                    entities[bestAnyIdx] = tmp;
                }
            }

            if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                DiagLinearTopSelectHits++;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsBetterRank(
            bool first, int pA, int dA, ulong idA, int pB, int dB, ulong idB)
        {
            if (first) return true;
            int diff = (pA - pB) * 10000 + (dA - dB);
            if (diff != 0) return diff < 0;
            return idA < idB;
        }

        // Phase 0 Parallel Top-K (K=6) Precomputation for Armed Player Units & Defensive Structures
        // Supports both Nearest (prio==0) and Strongest (prio==1), including full CanAvoidOverkill support!
        private struct PlayerWatchPrecomp
        {
            public int SimTick;
            public object Watcher;
            public DXEntity SnapPrevTarget;
            public PointF SnapPos;
            public Point SnapCell;
            public uint SnapMask;
            public int SnapPrio;
            public float WatchRange;
            public float ActionRange;
            public float MinDist;
            public uint OpaqueMask;
            public bool CanAvoidOverkill;
            public bool TrueReusesFalse;
            public int RawCountFalse;
            public int RawCountTrue;
            public DXEntity PrimaryFalse; // Nearest: Euclidean primary; Strongest: single(raw==1) or bestAny(raw>1)
            public DXEntity PrimaryTrue;
            public byte TopKCountFalse;
            public byte TopKCountTrue;
            public bool ExhaustedFalse;
            public bool ExhaustedTrue;
            public bool ValidFalse;
            public bool ValidTrue;
        }

        private static readonly List<DXEntity> _playerCandidates = new List<DXEntity>(1024);
        private static PlayerWatchPrecomp[] _playerPrecomp = new PlayerWatchPrecomp[1024];
        private static PlayerWatcherTopKCore.CandidateSlot<DXEntity>[] _playerTopKFalse =
            new PlayerWatcherTopKCore.CandidateSlot<DXEntity>[1024 * PlayerWatcherTopKCore.TopKCapacity];
        private static PlayerWatcherTopKCore.CandidateSlot<DXEntity>[] _playerTopKTrue =
            new PlayerWatcherTopKCore.CandidateSlot<DXEntity>[1024 * PlayerWatcherTopKCore.TopKCapacity];
        private static readonly List<DXEntity>[] _playerWorkerCircleScratch = CreatePlayerWorkerScratch();
        private static readonly Dictionary<object, int> _playerPrecompSlotByWatcher = new Dictionary<object, int>(1024);

        private static List<DXEntity>[] CreatePlayerWorkerScratch()
        {
            var arr = new List<DXEntity>[MaxWorkers];
            for (int w = 0; w < MaxWorkers; w++)
                arr[w] = new List<DXEntity>(256);
            return arr;
        }
        private static int _playerPrecompTick = -1;
        private static DXLevel _playerPrecompLevel;
        private static volatile bool _playerWatchWindowActive;
        private static int _playerWatchCallsThisTick;
        private static int _playerWatchDemandHoldTicks;
        private static readonly object _midTickPlayerDirtyLock = new object();
        private static int _midTickEnemySpawnDirtyCount;
        private static Point[] _midTickEnemyDirtyCells = new Point[64];
        private static int _midTickEnemyDeathDirtyCount;
        private static Point[] _midTickEnemyDeathDirtyCells = new Point[64];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void RecordDirtyCellLocked(Point cell, bool isEnemyDeath)
        {
            lock (_midTickPlayerDirtyLock)
            {
                if (isEnemyDeath)
                {
                    int dIdx = _midTickEnemyDeathDirtyCount;
                    if (dIdx < _midTickEnemyDeathDirtyCells.Length)
                        _midTickEnemyDeathDirtyCells[dIdx] = cell;
                    Volatile.Write(ref _midTickEnemyDeathDirtyCount, dIdx + 1);
                }
                else
                {
                    int idx = _midTickEnemySpawnDirtyCount;
                    if (idx < _midTickEnemyDirtyCells.Length)
                        _midTickEnemyDirtyCells[idx] = cell;
                    Volatile.Write(ref _midTickEnemySpawnDirtyCount, idx + 1);
                }
            }
        }

        internal static void NotifyEnemyAddedMidTick(DXEntity ent) => NotifyPlayerPrecompDirtyEntity(ent, isDeath: false);

        internal static void NotifyPlayerPrecompDirtyEntity(DXEntity ent, bool isDeath = false)
        {
            if (!_playerWatchWindowActive || ent == null)
                return;
            // Pure non-physical VFX (BodyCategoryMask == 0u, e.g. Fire) cannot affect enemy selection or LOS.
            if (!isDeath && ent._BodyCategoryMask == 0u)
                return;
            Point cell = _fastGetRawCell != null ? _fastGetRawCell(ent) : ent.Cell;
            if (isDeath)
            {
                bool isEnemy = _tZombie != null && _tZombie.IsInstanceOfType(ent);
                if (isEnemy)
                    RecordDirtyCellLocked(cell, isEnemyDeath: true);
                else
                    RecordDirtyCellLocked(cell, isEnemyDeath: false); // Opaque structure destroyed -> LOS changed!
            }
            else
            {
                RecordDirtyCellLocked(cell, isEnemyDeath: false);
            }
        }

        internal static void NotifyPlayerPrecompDirtyPoint(DXEntity ent, PointF newPos)
        {
            if (!_playerWatchWindowActive || ent == null)
                return;
            if (ent._BodyCategoryMask == 0u)
                return;
            Point newCell = DXWorldGrid.CellFromPoint(newPos);
            RecordDirtyCellLocked(newCell, isEnemyDeath: false);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsEntityWithinCircleCells(DXEntity cand, Point cc, Point originCell, int radiusSq)
        {
            if (cand.IsOneCellSize)
            {
                int dx = cc.X - originCell.X;
                int dy = cc.Y - originCell.Y;
                return dx * dx + dy * dy <= radiusSq;
            }
            Rectangle area = cand.CellArea;
            if (area.Width <= 0 || area.Height <= 0)
            {
                int dx0 = cc.X - originCell.X;
                int dy0 = cc.Y - originCell.Y;
                return dx0 * dx0 + dy0 * dy0 <= radiusSq;
            }
            int clx = originCell.X < area.Left ? area.Left : (originCell.X >= area.Right ? area.Right - 1 : originCell.X);
            int cly = originCell.Y < area.Top ? area.Top : (originCell.Y >= area.Bottom ? area.Bottom - 1 : originCell.Y);
            int dxM = clx - originCell.X;
            int dyM = cly - originCell.Y;
            return dxM * dxM + dyM * dyM <= radiusSq;
        }

        internal static void EndPlayerWatchWindow()
        {
            _playerWatchWindowActive = false;
        }

        internal static void PrecomputePlayerWatchersForTick(DXGame game)
        {
            _playerWatchWindowActive = false;
            Volatile.Write(ref _midTickEnemySpawnDirtyCount, 0);
            Volatile.Write(ref _midTickEnemyDeathDirtyCount, 0);
            int prevPlayerCalls = _playerWatchCallsThisTick;
            _playerWatchCallsThisTick = 0;
            if (!OptHumanWatchParActive || !OptHumanWatchPrecompActive || TestHarnessConfig.DisablePerceptionPrecompute || game == null || LockstepClock.LoadingLevel)
            {
                _playerPrecompTick = -1;
                _playerWatchDemandHoldTicks = 0;
                return;
            }

            // Demand gate with 1s (30-tick) hysteresis: avoids ~0.2ms idle precomp scan on quiet maps
            // when few player units are firing, engaging automatically during heavy sniper/tower volleys.
            if (prevPlayerCalls >= 40)
                _playerWatchDemandHoldTicks = 30;
            else if (_playerWatchDemandHoldTicks > 0)
                _playerWatchDemandHoldTicks--;

            if (_playerWatchDemandHoldTicks <= 0)
            {
                _playerPrecompTick = -1;
                return;
            }

            int workers = Math.Min(MaxWorkers, TestHarnessConfig.ParallelWorkers);
            if (workers <= 1)
            {
                _playerPrecompTick = -1;
                return;
            }

            EnsureMeta();
            if (_fastGetPlayerWatcherCfg == null || _fastIsAlive == null || _fastIsAboutToDie == null)
            {
                _playerPrecompTick = -1;
                return;
            }

            var level = DXLevel.Current;
            if (level == null)
            {
                _playerPrecompTick = -1;
                return;
            }

            int simTick = game.IAIterationInt;
            double gameTime = game.GameTime;
            _playerCandidates.Clear();
            _playerPrecompSlotByWatcher.Clear();

            if (_tHuman != null && game.EntitiesOfType(_tHuman) is HashSet<DXEntity> humans)
            {
                foreach (DXEntity h in humans)
                {
                    if (h == null || h.Disposed || ((simTick + h.HashCode) & 1) != 0)
                        continue;
                    if (_fastIsBehaviourWaiting != null && _fastIsBehaviourWaiting(h, gameTime))
                        continue;
                    _playerCandidates.Add(h);
                }
            }
            if (_tStructure != null && game.EntitiesOfType(_tStructure) is HashSet<DXEntity> structs)
            {
                foreach (DXEntity s in structs)
                {
                    if (s == null || s.Disposed || ((simTick + s.HashCode) & 1) != 0)
                        continue;
                    if (_fastGetPlayerWatcherCfg(s, out object w, out uint mask, out _, out _, out _, out _, out _, out _)
                        && w != null && mask != 0u)
                    {
                        if (_fastIsBehaviourWaiting != null && _fastIsBehaviourWaiting(s, gameTime))
                            continue;
                        _playerCandidates.Add(s);
                    }
                }
            }

            int candCount = _playerCandidates.Count;
            if (candCount < 24)
            {
                _playerPrecompTick = -1;
                return;
            }

            if (_playerPrecomp.Length < candCount)
            {
                int newCap = Math.Max(candCount, _playerPrecomp.Length * 2);
                _playerPrecomp = new PlayerWatchPrecomp[newCap];
                _playerTopKFalse = new PlayerWatcherTopKCore.CandidateSlot<DXEntity>[newCap * PlayerWatcherTopKCore.TopKCapacity];
                _playerTopKTrue = new PlayerWatcherTopKCore.CandidateSlot<DXEntity>[newCap * PlayerWatcherTopKCore.TopKCapacity];
            }

            long built = 0;
            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive;
            long t0 = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;

            SimWorkerPool.Shared.Run(workers, w =>
            {
                int start = (int)(((long)candCount * w) / workers);
                int end = (int)(((long)candCount * (w + 1)) / workers);
                List<DXEntity> workerBuf = _playerWorkerCircleScratch[w];
                long localBuilt = 0;
                for (int i = start; i < end; i++)
                {
                    if (TryBuildSinglePlayerPrecomp(_playerCandidates[i], i, simTick, workerBuf))
                        localBuilt++;
                }
                if (localBuilt > 0)
                    Interlocked.Add(ref built, localBuilt);
            });

            for (int i = 0; i < candCount; i++)
            {
                if (_playerPrecomp[i].SimTick == simTick && _playerPrecomp[i].Watcher != null)
                    _playerPrecompSlotByWatcher[_playerPrecomp[i].Watcher] = i;
            }

            _playerPrecompTick = simTick;
            _playerPrecompLevel = level;
            _playerWatchWindowActive = built > 0;

            if (samplePerf)
            {
                DiagHumanPrecompBuilt += built;
                DeterministicSandboxPatches.DiagTickPrecompTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsPlayerTargetLiveSelectable(DXEntity target)
        {
            if (target == null || target.Disposed) return false;
            var so = target.SceneObject;
            return so != null && so.Scene != null && _fastIsAlive(target);
        }

        private static bool TryBuildSinglePlayerPrecomp(DXEntity e, int slot, int simTick, List<DXEntity> workerBuf)
        {
            if (e == null || e.Disposed || !_fastIsAlive(e))
                return false;
            if (!_fastGetPlayerWatcherCfg(
                    e,
                    out object watcher,
                    out uint mask,
                    out int prio,
                    out float watchRange,
                    out float actionRange,
                    out float minDist,
                    out uint opaqueMask,
                    out bool canAvoidOverkill))
                return false;

            if (watcher == null || mask == 0u || _fastGetWatcherWasAtk(watcher))
                return false;
            if (prio != 0 && prio != 1)
                return false;
            if (prio == 1 && (_fastGetPower == null || _fastCanAttackTarget == null))
                return false;

            DXEntity snapPrev = _fastGetWatcherTarget(watcher);
            PointF pos = _fastGetRawPos(e);
            Point cell = _fastGetRawCell(e);
            if (TargetOccupancyGrid.IsReadyForCurrentTick()
                && TargetOccupancyGrid.IsHostileBoxEmptyForRange(cell, watchRange, mask))
            {
                if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                    Interlocked.Increment(ref TargetOccupancyGrid.DiagPrecompSkippedEmpty);
                return false;
            }
            int baseOff = slot * PlayerWatcherTopKCore.TopKCapacity;

            if (prio == 0)
            {
                // Nearest priority (supports both !canAvoidOverkill and canAvoidOverkill via Top-K!)
                if (!TrySelectNearestPlayerTargetReadOnly(pos, watchRange, mask, opaqueMask, minDist, out DXEntity primFalse))
                    return false;

                bool trueReusesFalse = actionRange >= watchRange || actionRange < 0f;
                DXEntity primTrue;
                if (trueReusesFalse)
                {
                    primTrue = primFalse;
                }
                else if (actionRange == 0f || primFalse == null)
                {
                    primTrue = null;
                }
                else if (!TrySelectNearestPlayerTargetReadOnly(pos, actionRange, mask, opaqueMask, minDist, out primTrue))
                {
                    return false;
                }

                int topKF = 0, topKT = 0;
                bool exhF = true, exhT = true;
                bool validF = true, validT = true;

                if (canAvoidOverkill && primFalse != null)
                {
                    int rFalse = (int)watchRange;
                    int rTrue = (int)actionRange;
                    int rTrueSq = rTrue > 0 ? rTrue * rTrue : -1;
                    bool buildTrueFromSameCircle = !trueReusesFalse && primTrue != null && rTrue > 0 && rTrue <= rFalse;

                    workerBuf.Clear();
                    DXWorldGrid.GetVisibleEntitiesInCircle(cell, rFalse, mask, opaqueMask, workerBuf);

                    int totalNonOverkillF = 0;
                    int totalNonOverkillT = 0;
                    int n = workerBuf.Count;
                    for (int i = 0; i < n; i++)
                    {
                        DXEntity cand = workerBuf[i];
                        if (cand == null) continue;
                        Point cc = _fastGetRawCell(cand);
                        bool inTrueCircle = buildTrueFromSameCircle && IsEntityWithinCircleCells(cand, cc, cell, rTrueSq);
                        if (_fastIsAboutToDie(cand))
                        {
                            // If CLife.OnUpdate() could decay expectedIncomingDmg or regen this tick, IsAboutToDie may
                            // flip true -> false mid-tick; conservatively invalidate this variant to stay 100% vanilla-exact.
                            if (_fastIsLifeUnstableForOverkill == null
                                || _fastIsLifeUnstableForOverkill(cand)
                                || (unchecked((uint)(simTick + cand.HashCode)) % 15u) == 0u)
                            {
                                validF = false;
                                if (inTrueCircle || trueReusesFalse)
                                    validT = false;
                            }
                            continue;
                        }
                        int dist = cc.DistanceFast(cell);
                        ulong cid = cand.ID;
                        totalNonOverkillF++;
                        PlayerWatcherTopKCore.InsertSorted(_playerTopKFalse, baseOff, ref topKF, cand, 0, dist, cid);

                        if (inTrueCircle)
                        {
                            totalNonOverkillT++;
                            PlayerWatcherTopKCore.InsertSorted(_playerTopKTrue, baseOff, ref topKT, cand, 0, dist, cid);
                        }
                    }

                    exhF = totalNonOverkillF <= PlayerWatcherTopKCore.TopKCapacity;
                    if (trueReusesFalse)
                    {
                        topKT = topKF;
                        exhT = exhF;
                        validT = validF;
                    }
                    else if (buildTrueFromSameCircle)
                    {
                        exhT = totalNonOverkillT <= PlayerWatcherTopKCore.TopKCapacity;
                    }
                    else if (primTrue != null)
                    {
                        // Defensive rare case (rTrue > rFalse should not happen since actionRange <= watchRange)
                        return false;
                    }
                }

                if (!validF && !validT)
                    return false;

                _playerPrecomp[slot] = new PlayerWatchPrecomp
                {
                    SimTick = simTick,
                    Watcher = watcher,
                    SnapPrevTarget = snapPrev,
                    SnapPos = pos,
                    SnapCell = cell,
                    SnapMask = mask,
                    SnapPrio = 0,
                    WatchRange = watchRange,
                    ActionRange = actionRange,
                    MinDist = minDist,
                    OpaqueMask = opaqueMask,
                    CanAvoidOverkill = canAvoidOverkill,
                    TrueReusesFalse = trueReusesFalse,
                    RawCountFalse = primFalse != null ? 1 : 0,
                    RawCountTrue = primTrue != null ? 1 : 0,
                    PrimaryFalse = primFalse,
                    PrimaryTrue = primTrue,
                    TopKCountFalse = (byte)topKF,
                    TopKCountTrue = (byte)topKT,
                    ExhaustedFalse = exhF,
                    ExhaustedTrue = exhT,
                    ValidFalse = validF,
                    ValidTrue = validT
                };
                return true;
            }
            else
            {
                // Strongest priority (Power desc, CellDist asc, EntityId asc) — single circle scan populates BOTH
                // onlyActionRange=false (InRange(actionRange)) and onlyActionRange=true (CanAttackTarget)!
                int rFalse = (int)Math.Ceiling(watchRange);
                int rTrue = actionRange > 0f ? (int)Math.Ceiling(actionRange) : 0;
                int rTrueSq = rTrue * rTrue;
                if (rFalse <= 0)
                    return false;

                workerBuf.Clear();
                DXWorldGrid.GetVisibleEntitiesInCircle(cell, rFalse, mask, opaqueMask, workerBuf);
                int rawF = workerBuf.Count;

                int rawT = 0;
                DXEntity singleT = null;
                DXEntity bestAnyT = null;
                int bestAnyTP = 0, bestAnyTD = int.MaxValue;
                ulong bestAnyTId = ulong.MaxValue;

                int topKF = 0, topKT = 0;
                int passNonOverkillF = 0, passNonOverkillT = 0;
                bool validF = true, validT = true;
                DXEntity primaryF = rawF == 1 ? workerBuf[0] : null;

                for (int i = 0; i < rawF; i++)
                {
                    DXEntity cand = workerBuf[i];
                    if (cand == null) continue;

                    Point cc = _fastGetRawCell(cand);
                    int dist = cc.DistanceFast(cell);
                    int negPower = -_fastGetPower(cand);
                    ulong cid = cand.ID;
                    bool aboutToDie = canAvoidOverkill && _fastIsAboutToDie(cand);
                    bool unstableOverkill = aboutToDie
                        && (_fastIsLifeUnstableForOverkill == null
                            || _fastIsLifeUnstableForOverkill(cand)
                            || (unchecked((uint)(simTick + cand.HashCode)) % 15u) == 0u);

                    // Variant False (onlyActionRange == false, rawF > 1)
                    if (rawF > 1 && _fastGetRawPos(cand).InRange(pos, actionRange))
                    {
                        if (unstableOverkill)
                            validF = false;
                        else if (!aboutToDie)
                        {
                            passNonOverkillF++;
                            PlayerWatcherTopKCore.InsertSorted(_playerTopKFalse, baseOff, ref topKF, cand, negPower, dist, cid);
                        }
                    }

                    // Variant True (onlyActionRange == true, within ceil(actionRange), multi-cell exact)
                    if (rTrue > 0 && IsEntityWithinCircleCells(cand, cc, cell, rTrueSq))
                    {
                        rawT++;
                        if (rawT == 1) singleT = cand;
                        if (_fastCanAttackTarget(e, cand))
                        {
                            if (bestAnyT == null || PlayerWatcherTopKCore.IsBetter(negPower, dist, cid, bestAnyTP, bestAnyTD, bestAnyTId))
                            {
                                bestAnyT = cand;
                                bestAnyTP = negPower;
                                bestAnyTD = dist;
                                bestAnyTId = cid;
                            }
                            if (unstableOverkill)
                                validT = false;
                            else if (!aboutToDie)
                            {
                                passNonOverkillT++;
                                PlayerWatcherTopKCore.InsertSorted(_playerTopKTrue, baseOff, ref topKT, cand, negPower, dist, cid);
                            }
                        }
                    }
                }

                if (!validF && !validT)
                    return false;

                DXEntity primaryT = rawT == 1 ? singleT : bestAnyT;
                if (rawF > 1 && primaryF == null && topKF > 0)
                    primaryF = _playerTopKFalse[baseOff].Entity;

                _playerPrecomp[slot] = new PlayerWatchPrecomp
                {
                    SimTick = simTick,
                    Watcher = watcher,
                    SnapPrevTarget = snapPrev,
                    SnapPos = pos,
                    SnapCell = cell,
                    SnapMask = mask,
                    SnapPrio = 1,
                    WatchRange = watchRange,
                    ActionRange = actionRange,
                    MinDist = minDist,
                    OpaqueMask = opaqueMask,
                    CanAvoidOverkill = canAvoidOverkill,
                    TrueReusesFalse = false,
                    RawCountFalse = rawF,
                    RawCountTrue = rawT,
                    PrimaryFalse = primaryF,
                    PrimaryTrue = primaryT,
                    TopKCountFalse = (byte)topKF,
                    TopKCountTrue = (byte)topKT,
                    ExhaustedFalse = passNonOverkillF <= PlayerWatcherTopKCore.TopKCapacity,
                    ExhaustedTrue = passNonOverkillT <= PlayerWatcherTopKCore.TopKCapacity,
                    ValidFalse = validF,
                    ValidTrue = validT
                };
                return true;
            }
        }

        private static bool TrySelectNearestPlayerTargetReadOnly(
            PointF pos, float range, uint mask, uint opaqueMask, float minDist, out DXEntity nearest)
        {
            nearest = null;
            if (range <= 0f) return true;
            nearest = minDist > 0f
                ? DXWorldGrid.GetNearestVisibleEntityAtPoint(pos, range, mask, opaqueMask, minDist)
                : DXWorldGrid.GetNearestVisibleEntityAtPoint(pos, range, mask, opaqueMask);

            if (nearest != null)
            {
                var so = nearest.SceneObject;
                if (nearest.Disposed || so == null || so.Scene == null || !_fastIsAlive(nearest))
                    return false; // Fall back to live CEntityWatcher instead of caching render-dependent Scene state
            }
            return true;
        }

        internal static bool TryApplyPlayerPrecomputed(object watcher, bool onlyActionRange)
        {
            if (LockstepClock.IsParallelLogicSubWorker || !OptHumanWatchParActive || !OptHumanWatchPrecompActive || watcher == null)
                return false;

            if (!_metaInit)
                EnsureMeta();

            if (_fastGetCompEntity != null)
            {
                DXEntity wOwner = _fastGetCompEntity(watcher);
                if (wOwner != null
                    && (wOwner.ID & 0x8000000000000000UL) == 0UL
                    && (_tZombie == null || !_tZombie.IsInstanceOfType(wOwner)))
                {
                    _playerWatchCallsThisTick++;
                }
            }

            if (!_playerWatchWindowActive)
                return false;
            var game = DXGame.Current;
            var level = DXLevel.Current;
            if (game == null || level == null || _playerPrecompTick != game.IAIterationInt || !ReferenceEquals(_playerPrecompLevel, level))
                return false;

            if (!_playerPrecompSlotByWatcher.TryGetValue(watcher, out int slot))
                return false;

            ref PlayerWatchPrecomp entry = ref _playerPrecomp[slot];
            if (entry.SimTick != game.IAIterationInt || !ReferenceEquals(entry.Watcher, watcher))
                return false;

            bool useTrueVariant = onlyActionRange && !entry.TrueReusesFalse;
            if (useTrueVariant ? !entry.ValidTrue : !entry.ValidFalse)
                return false;

            DXEntity owner = _fastGetCompEntity(watcher);
            if (owner == null || owner.Disposed || _fastGetWatcherWasAtk(watcher))
                return false;

            if (!_fastGetPlayerWatcherCfg(owner, out _, out uint curMask, out int curPrio, out float curWr, out float curAr, out float curMin, out uint curOpaque, out bool curAvoid))
                return false;

            if (curPrio != entry.SnapPrio || curMask != entry.SnapMask || curWr != entry.WatchRange || curAr != entry.ActionRange ||
                curMin != entry.MinDist || curOpaque != entry.OpaqueMask || curAvoid != entry.CanAvoidOverkill)
                return false;

            if (!ReferenceEquals(_fastGetWatcherTarget(watcher), entry.SnapPrevTarget))
                return false;

            PointF curPos = _fastGetRawPos(owner);
            Point curCell = _fastGetRawCell(owner);
            if (curPos != entry.SnapPos || curCell != entry.SnapCell)
                return false;

            // Check mid-tick spawns, damage, enemy movements, opaque structure build/destroy, and mask refreshes within watchRange
            int rPad = (int)Math.Ceiling(entry.WatchRange) + 4;
            int dirtyCount = Volatile.Read(ref _midTickEnemySpawnDirtyCount);
            if (dirtyCount > 0)
            {
                if (dirtyCount > _midTickEnemyDirtyCells.Length)
                    return false;
                for (int i = 0; i < dirtyCount; i++)
                {
                    Point dc = _midTickEnemyDirtyCells[i];
                    if (Math.Abs(dc.X - curCell.X) <= rPad && Math.Abs(dc.Y - curCell.Y) <= rPad)
                        return false;
                }
            }

            bool anyEnemyDiedNear = false;
            int deathCount = Volatile.Read(ref _midTickEnemyDeathDirtyCount);
            if (deathCount > 0)
            {
                if (deathCount > _midTickEnemyDeathDirtyCells.Length)
                {
                    anyEnemyDiedNear = true;
                }
                else
                {
                    for (int i = 0; i < deathCount; i++)
                    {
                        Point dc = _midTickEnemyDeathDirtyCells[i];
                        if (Math.Abs(dc.X - curCell.X) <= rPad && Math.Abs(dc.Y - curCell.Y) <= rPad)
                        {
                            anyEnemyDiedNear = true;
                            break;
                        }
                    }
                }
            }

            int baseOff = slot * PlayerWatcherTopKCore.TopKCapacity;
            var topKBuf = useTrueVariant ? _playerTopKTrue : _playerTopKFalse;
            int topKCount = useTrueVariant ? entry.TopKCountTrue : entry.TopKCountFalse;
            bool exhausted = useTrueVariant ? entry.ExhaustedTrue : entry.ExhaustedFalse;
            DXEntity primary = useTrueVariant ? entry.PrimaryTrue : entry.PrimaryFalse;

            DXEntity chosen;
            PlayerWatcherTopKCore.ResolveStatus status;
            if (entry.SnapPrio == 0)
            {
                status = PlayerWatcherTopKCore.ResolveNearest(
                    primary,
                    entry.CanAvoidOverkill,
                    topKBuf,
                    baseOff,
                    topKCount,
                    exhausted,
                    IsPlayerTargetLiveSelectable,
                    _fastIsAboutToDie,
                    out chosen);
            }
            else
            {
                int rawCnt = useTrueVariant ? entry.RawCountTrue : entry.RawCountFalse;
                status = PlayerWatcherTopKCore.ResolveStrongest(
                    rawCnt,
                    primary,
                    onlyActionRange,
                    entry.CanAvoidOverkill,
                    topKBuf,
                    baseOff,
                    topKCount,
                    exhausted,
                    IsPlayerTargetLiveSelectable,
                    _fastIsAboutToDie,
                    out chosen,
                    anyEnemyDiedInRange: anyEnemyDiedNear);
            }

            if (status != PlayerWatcherTopKCore.ResolveStatus.Hit)
                return false;

            _fastSetWatcherTarget(watcher, chosen);
            _fastSetWatcherWasAtk(watcher, false);
            if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                DiagHumanPrecompHits++;
            return true;
        }

        // =====================================================================
        // Module M5: Wave Spawner Reservoir Metering + Radial Staggered Mobilization
        // =====================================================================

        private struct DeferredRoamerMobilization : IComparable<DeferredRoamerMobilization>
        {
            public int DueTick;
            public int HardDeadlineTick;
            public ulong EntityId;

            public int CompareTo(DeferredRoamerMobilization other)
            {
                int c = DueTick.CompareTo(other.DueTick);
                return c != 0 ? c : EntityId.CompareTo(other.EntityId);
            }
        }

        private static readonly List<DeferredRoamerMobilization> _deferredMobilizations = new List<DeferredRoamerMobilization>(4096);
        private static int _deferredMobHead;
        private static DXLevel _finalSwarmConfirmedLevel;
        private static bool _finalSwarmConfirmed;

        internal static bool ShouldDeferUnitGeneratorSpawn(object unitGen)
        {
            if (!OptWaveMeteringActive || !LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel || unitGen == null)
                return false;
            EnsureMeta();
            if (_pGenRequests == null || _pReqAttackCC == null)
                return false;

            int activeZombies = ZombieSimulationLodManager.LastTickTotalZombieCount - ZombieSimulationLodManager.LastTickDormantZombieCount;
            if (activeZombies < EffectiveWaveActiveCap)
                return false;

            if (!(_pGenRequests.GetValue(unitGen, null) is IList reqs) || reqs.Count == 0)
                return false;

            bool hasAttackWave = false;
            for (int i = 0; i < reqs.Count; i++)
            {
                object r = reqs[i];
                if (r != null && (bool)_pReqAttackCC.GetValue(r, null))
                {
                    hasAttackWave = true;
                    break;
                }
            }
            if (!hasAttackWave)
                return false;

            if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                DiagWaveMeterDeferred++;
            return true;
        }

        internal static bool ShouldDeferInfectionNestUpdate(object nestComp)
        {
            if (!OptWaveMeteringActive || !LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel || nestComp == null)
                return false;
            EnsureMeta();
            if (_pNestAttackCC == null)
                return false;

            int activeZombies = ZombieSimulationLodManager.LastTickTotalZombieCount - ZombieSimulationLodManager.LastTickDormantZombieCount;
            if (activeZombies < EffectiveWaveActiveCap)
                return false;

            // Only meter continuous FinalSwarm AttackCommandCenter trickle; damaged nests (OnMessage)
            // and normal pre-FinalSwarm nests remain 100% untouched, and NUnitsGenerated quota is preserved.
            if (!(bool)_pNestAttackCC.GetValue(nestComp, null))
                return false;

            if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                DiagWaveMeterDeferred++;
            return true;
        }

        internal static bool IsAllInfectedToCommandCenterEvent(object levelEvent)
        {
            if (!LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel || levelEvent == null)
                return false;
            EnsureMeta();
            return _pEvtAllInfectedToCC != null && (bool)_pEvtAllInfectedToCC.GetValue(levelEvent, null);
        }

        internal static void WakeDormantAttackCcZombiesAfterLevelEvent(bool isAllInfectedEvent)
        {
            if (!LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel)
                return;
            if (ZombieSimulationLodManager.DormantBucketedCount <= 0)
                return;
            EnsureMeta();
            if (_tZombie == null || _pUnitAttackCC == null)
                return;

            int woken = ZombieSimulationLodManager.WakeDormantEntitiesMatching(
                ent => _tZombie.IsInstanceOfType(ent)
                    && (ent.ID & 0x8000000000000000UL) == 0UL
                    && (bool)_pUnitAttackCC.GetValue(ent, null));
            if (woken > 0)
            {
                string src = isAllInfectedEvent ? "AllInfectedToCommandCenter" : "ZXLevelEvent";
                ModLogger.Info($"[SwarmOpt-M5] Woke {woken} Stage 5A dormant AttackCommandCenter zombie(s) after {src}.");
            }
        }

        internal static HashSet<ulong> CapturePreEventAttackCcZombies(object levelEvent)
        {
            if (!OptRoamerStaggerActive || !LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel || levelEvent == null)
                return null;
            EnsureMeta();
            if (_pEvtAllInfectedToCC == null || _pUnitAttackCC == null || _tZombie == null)
                return null;
            if (!(bool)_pEvtAllInfectedToCC.GetValue(levelEvent, null))
                return null;

            var game = DXGame.Current;
            if (!(game?.EntitiesOfType(_tZombie) is HashSet<DXEntity> zombies) || zombies.Count == 0)
                return null;

            // In graded adaptive mode (EffectiveFarKinematicMinActive > 0), only stagger large-map Final Swarms (>= 8,000 synced zombies).
            if (EffectiveFarKinematicMinActive > 0)
            {
                int syncedTotal = ZombieSimulationLodManager.LastTickTotalZombieCount;
                if (syncedTotal <= 0)
                {
                    foreach (DXEntity z in zombies)
                    {
                        if (z != null && !z.Disposed && (z.ID & 0x8000000000000000UL) == 0UL)
                            syncedTotal++;
                    }
                }
                if (syncedTotal < 8000)
                    return null;
            }

            var preSet = new HashSet<ulong>();
            foreach (DXEntity z in zombies)
            {
                if (z != null && !z.Disposed && (z.ID & 0x8000000000000000UL) == 0UL && (bool)_pUnitAttackCC.GetValue(z, null))
                    preSet.Add(z.ID);
            }
            return preSet;
        }

        internal static void ApplyRadialStaggerAfterAllInfectedEvent(object levelEvent, HashSet<ulong> preAttackCcIds)
        {
            if (preAttackCcIds == null || !OptRoamerStaggerActive || !LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel)
                return;
            var game = DXGame.Current;
            if (game == null || !(game.EntitiesOfType(_tZombie) is HashSet<DXEntity> zombies))
                return;

            var ccCells = new List<Point>(4);
            foreach (DXEntity cc in GameBridge.GetAllCommandCenters())
            {
                if (cc != null && !cc.Disposed && !GameBridge.IsBuildingInfected(cc))
                    ccCells.Add(cc.Cell);
            }
            if (ccCells.Count == 0)
            {
                var mainCc = GameBridge.GetCommandCenterEntity();
                if (mainCc != null) ccCells.Add(mainCc.Cell);
            }
            if (ccCells.Count == 0)
                return;

            int curTick = game.IAIterationInt;
            int hardDeadline = curTick + 3600; // 120s absolute guarantee while allowing reservoir metering to drain smoothly 1-for-1
            var newlyStaggered = new List<DeferredRoamerMobilization>(4096);

            foreach (DXEntity z in zombies)
            {
                if (z == null || z.Disposed || (z.ID & 0x8000000000000000UL) != 0UL || preAttackCcIds.Contains(z.ID))
                    continue;
                Type zt = z.GetType();
                if ((_tGiant != null && _tGiant.IsAssignableFrom(zt)) || (_tMutant != null && _tMutant.IsAssignableFrom(zt)))
                    continue;
                if (!(bool)_pUnitAttackCC.GetValue(z, null))
                    continue;

                Point c = _fastGetRawCell != null ? _fastGetRawCell(z) : z.Cell;
                int minCheb = int.MaxValue;
                for (int i = 0; i < ccCells.Count; i++)
                {
                    int dx = Math.Abs(c.X - ccCells[i].X);
                    int dy = Math.Abs(c.Y - ccCells[i].Y);
                    int cheb = dx > dy ? dx : dy;
                    if (cheb < minCheb) minCheb = cheb;
                }

                // Keep inner/mid ring (<= 52 cells) immediate; stagger outer ring radially
                if (minCheb <= 52)
                    continue;

                _pUnitAttackCC.SetValue(z, false, null);
                int delayTicks = Math.Min(900, (minCheb - 52) * 5 + (int)(z.ID & 31UL));
                newlyStaggered.Add(new DeferredRoamerMobilization
                {
                    DueTick = curTick + delayTicks,
                    HardDeadlineTick = hardDeadline,
                    EntityId = z.ID
                });
            }

            if (newlyStaggered.Count > 0)
            {
                if (_deferredMobHead > 0 && _deferredMobHead < _deferredMobilizations.Count)
                    _deferredMobilizations.RemoveRange(0, _deferredMobHead);
                else if (_deferredMobHead >= _deferredMobilizations.Count)
                    _deferredMobilizations.Clear();
                _deferredMobHead = 0;

                _deferredMobilizations.AddRange(newlyStaggered);
                _deferredMobilizations.Sort();
                DiagRoamerStaggerPending = _deferredMobilizations.Count;
                ModLogger.Info($"[SwarmOpt-M5] Staggered {newlyStaggered.Count} outer-ring FinalSwarm roamers (>52 cells) across 0..30s (cap={EffectiveWaveActiveCap}).");
            }
        }

        internal static void PumpDeferredMobilizations(DXGame game)
        {
            int total = _deferredMobilizations.Count;
            if (_deferredMobHead >= total)
            {
                if (total > 0)
                {
                    _deferredMobilizations.Clear();
                    _deferredMobHead = 0;
                }
                DiagRoamerStaggerPending = 0;
                return;
            }

            if (game == null || LockstepClock.LoadingLevel || _pUnitAttackCC == null)
                return;

            int curTick = game.IAIterationInt;
            int activeZombies = ZombieSimulationLodManager.LastTickTotalZombieCount - ZombieSimulationLodManager.LastTickDormantZombieCount;
            int cap = EffectiveWaveActiveCap;
            int budget = OptWaveMeteringActive
                ? (activeZombies < cap ? Math.Min(256, cap - activeZombies + 32) : 0)
                : int.MaxValue;

            while (_deferredMobHead < total)
            {
                var item = _deferredMobilizations[_deferredMobHead];
                if ((OptRoamerStaggerActive || OptWaveMeteringActive) && curTick < item.DueTick)
                    break;
                if (budget <= 0 && curTick < item.HardDeadlineTick)
                    break;

                _deferredMobHead++;
                DXEntity z = game.GetEntityByID(item.EntityId);
                if (z != null && !z.Disposed && _tZombie != null && _tZombie.IsInstanceOfType(z))
                {
                    _pUnitAttackCC.SetValue(z, true, null);
                    ActiveUpdateEntityManager.ClearParkedSlot(z);
                    ZombieSimulationLodManager.WakeDormantEntity(z);
                    if (budget > 0 && budget < int.MaxValue)
                        budget--;
                }
            }

            DiagRoamerStaggerPending = Math.Max(0, total - _deferredMobHead);
            if (_deferredMobHead >= total)
            {
                _deferredMobilizations.Clear();
                _deferredMobHead = 0;
                DiagRoamerStaggerPending = 0;
                if (curTick > 0 && IsPostFinalSwarmSafetySweepActive())
                    WakeStrayNonAttackingZombies(game, "FinalSwarmSafetySweep");
            }
        }

        private static bool IsPostFinalSwarmSafetySweepActive()
        {
            var level = DXLevel.Current;
            if (level == null)
                return false;
            if (ReferenceEquals(level, _finalSwarmConfirmedLevel))
                return _finalSwarmConfirmed;
            bool triggered = GameBridge.HasTriggeredAllInfectedFinalSwarm();
            _finalSwarmConfirmedLevel = level;
            _finalSwarmConfirmed = triggered;
            return triggered;
        }

        private static void WakeStrayNonAttackingZombies(DXGame game, string reason)
        {
            if (game == null || !LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel)
                return;
            EnsureMeta();
            if (_tZombie == null || _pUnitAttackCC == null)
                return;
            if (!(game.EntitiesOfType(_tZombie) is HashSet<DXEntity> zombies) || zombies.Count == 0)
                return;

            int wokenCount = 0;
            foreach (DXEntity z in zombies)
            {
                if (z == null || z.Disposed || (z.ID & 0x8000000000000000UL) != 0UL)
                    continue;
                if (_fastIsAlive != null && !_fastIsAlive(z))
                    continue;
                if ((bool)_pUnitAttackCC.GetValue(z, null))
                {
                    if (ZombieSimulationLodManager.IsEntityInDormantBucket(z))
                    {
                        ActiveUpdateEntityManager.ClearParkedSlot(z);
                        ZombieSimulationLodManager.WakeDormantEntity(z);
                        wokenCount++;
                    }
                    continue;
                }

                _pUnitAttackCC.SetValue(z, true, null);
                ActiveUpdateEntityManager.ClearParkedSlot(z);
                ZombieSimulationLodManager.WakeDormantEntity(z);
                wokenCount++;
            }

            if (wokenCount > 0)
            {
                ModLogger.Info($"[SwarmOpt-M5] {reason}: mobilized {wokenCount} stray zombie(s) with AttackCommandCenter=false after FinalSwarm.");
            }
        }

        internal static void ExportDeferredMobilizationsForSave(List<DeterministicSavePayload.DeferredRoamerState> dest)
        {
            if (dest == null) return;
            dest.Clear();
            int total = _deferredMobilizations.Count;
            if (_deferredMobHead >= total)
                return;
            dest.Capacity = Math.Max(dest.Capacity, total - _deferredMobHead);
            for (int i = _deferredMobHead; i < total; i++)
            {
                var item = _deferredMobilizations[i];
                if (item.EntityId == 0UL) continue;
                dest.Add(new DeterministicSavePayload.DeferredRoamerState
                {
                    DueTick = item.DueTick,
                    HardDeadlineTick = item.HardDeadlineTick,
                    EntityId = item.EntityId
                });
            }
        }

        internal static void ImportDeferredMobilizationsFromSave(IReadOnlyList<DeterministicSavePayload.DeferredRoamerState> items)
        {
            _deferredMobilizations.Clear();
            _deferredMobHead = 0;
            if (items != null && items.Count > 0)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    if (item == null || item.EntityId == 0UL) continue;
                    _deferredMobilizations.Add(new DeferredRoamerMobilization
                    {
                        DueTick = item.DueTick,
                        HardDeadlineTick = item.HardDeadlineTick,
                        EntityId = item.EntityId
                    });
                }
                _deferredMobilizations.Sort();
            }
            DiagRoamerStaggerPending = _deferredMobilizations.Count;
        }

        internal static void ReconcilePostFinalSwarmOnLoad(DXGame game)
        {
            if (game == null || !LockstepClock.IsDeterministicModeActive)
                return;
            if (_deferredMobHead < _deferredMobilizations.Count)
                return;
            if (IsPostFinalSwarmSafetySweepActive())
                WakeStrayNonAttackingZombies(game, "PostLoadFinalSwarmReconcile");
        }

        // =====================================================================
        // Module M6: Far-Field (>40 cells) Cellular Soft-Density Kinematic March
        // =====================================================================

        private sealed class ParkedKinematicBody
        {
            public DXEntity Entity;
            public DXPhysicBody Body;
            public uint OrigCollisionMask;
            public int RawIdx;
            public bool ParkedOffMap;
            public bool Unparked;
        }

        /// <summary>
        /// Stateless, order-independent deterministic off-map coordinate for parked dynamic bodies
        /// (M6 kinematic and Stage 5A dormant). Spreads bodies across a 1024x1024 grid (1,048,576 cells,
        /// 2.0-cell spacing) at [-3070..-1024], safely inside FixedMath.MaxSafeCoordQ16 (+-4096) and
        /// outside DeterministicPhysicsEngine's near off-map window (-64..576), eliminating both
        /// Chipmunk2D O(K^2) BBTree overlap and DetPhys O(N) _onMapUngriddedDynSlots scans.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static PointF ComputeDeterministicOffMapParkPos(ulong entityId)
        {
            uint h = unchecked((uint)(entityId ^ (entityId >> 32)));
            h ^= h >> 16;
            h *= 0x85EBCA6Bu;
            h ^= h >> 13;
            h *= 0xC2B2AE35u;
            h ^= h >> 16;
            float x = -1024f - (h & 1023u) * 2.0f;
            float y = -1024f - ((h >> 10) & 1023u) * 2.0f;
            return new PointF(x, y);
        }

        private sealed class ParkedKinematicBodyComparer : IComparer<ParkedKinematicBody>
        {
            public static readonly ParkedKinematicBodyComparer Instance = new ParkedKinematicBodyComparer();

            public int Compare(ParkedKinematicBody a, ParkedKinematicBody b)
            {
                ulong idA = a?.Entity != null ? a.Entity.ID : ulong.MaxValue;
                ulong idB = b?.Entity != null ? b.Entity.ID : ulong.MaxValue;
                return idA.CompareTo(idB);
            }
        }

        private struct KinStepItem
        {
            public DXEntity Ent;
            public DXPhysicBody Body;
            public PointF CurPos;
            public long CurXQ16;
            public long CurYQ16;
            public Point CurCell;
            public long DxQ16;
            public long DyQ16;
            public long StepDistQ16;
            public long CandXQ16;
            public long CandYQ16;
            public int NextCellX;
            public int NextCellY;
            public uint PathMask;
            public long LaneShiftQ16;
            public bool WantPopWaypoint;
        }

        private const int MaxParksPerPhysicsStep = 768;
        private static readonly IntPtr MultiOccupantSentinel = new IntPtr(-1);

        private struct PendingKinematicOp
        {
            public DXEntity Entity;
            public bool ShouldPark;
        }

        private struct StagedDesiredState
        {
            public bool Desired;
            public int RawIdx;
        }

        private static readonly object _kinematicStagingLock = new object();
        private static readonly Dictionary<DXEntity, StagedDesiredState> _stagedKinematicDesired =
            new Dictionary<DXEntity, StagedDesiredState>(4096);
        // Lock-free O(1) state mirror indexed by DXEntity._Index storing Entity.ID (IntPtr on x64)
        // when uniquely staged for parking, MultiOccupantSentinel (-1) on _Index collision, or IntPtr.Zero otherwise.
        private static IntPtr[] _stagedDesiredIdByRawIdx = new IntPtr[196608];
        private static readonly Dictionary<int, int> _stagedDesiredRawIdxOccupants = new Dictionary<int, int>(64);
        private static readonly List<PendingKinematicOp> _pendingKinematicOps =
            new List<PendingKinematicOp>(1024);
        private static readonly List<DXEntity> _deferredParkOps =
            new List<DXEntity>(1024);
        private static int _deferredParkHead;
        private static volatile int _pendingKinematicOpCount;

        private static readonly Dictionary<DXEntity, ParkedKinematicBody> _kinematicByEntity =
            new Dictionary<DXEntity, ParkedKinematicBody>(4096);
        // Lock-free x64 Entity.ID mirror for IsKinematicBodyParked with MultiOccupantSentinel fallback on DXEntity._Index collision.
        private static IntPtr[] _parkedEntityIdByRawIdx = new IntPtr[196608];
        private static readonly Dictionary<int, int> _parkedRawIdxOccupants = new Dictionary<int, int>(64);
        private static ParkedKinematicBody[] _kinematicOrderedArr = new ParkedKinematicBody[4096];
        private static ParkedKinematicBody[] _kinematicMergeScratch = new ParkedKinematicBody[4096];
        private static int _kinematicOrderedCount;
        private static readonly List<ParkedKinematicBody> _newlyParkedBatch = new List<ParkedKinematicBody>(512);
        private static readonly List<KinStepItem>[] _kinWorkerCrossQueues = CreateKinCrossQueues();
        private static readonly List<int>[] _kinWorkerRemoveQueues = CreateKinRemoveQueues();
        private static volatile int _kinematicCount;
        private static volatile bool _farKinematicEngaged;

        /// <summary>
        /// Test-harness-only M6 override (-1 = automatic watermark, 0 = forced off, 1 = forced on).
        /// Set exclusively by the replay ScriptedCommandDriver to emulate peers toggling M6 on different ticks.
        /// </summary>
        internal static volatile int TestForcedFarKinematicState = -1;
        private static byte[] _crowdCellCount = Array.Empty<byte>();
        private static readonly int[] _flankCandX = new int[4];
        private static readonly int[] _flankCandY = new int[4];
        private static byte[] _farZone10Mask = new byte[128 * 128]; // 1 when Chebyshev <= 6 tiles (24..27 cells) from player
        private static int _farZoneTileDim;

        private static List<KinStepItem>[] CreateKinCrossQueues()
        {
            var arr = new List<KinStepItem>[MaxParallelChunks];
            for (int i = 0; i < MaxParallelChunks; i++) arr[i] = new List<KinStepItem>(256);
            return arr;
        }

        private static List<int>[] CreateKinRemoveQueues()
        {
            var arr = new List<int>[MaxParallelChunks];
            for (int i = 0; i < MaxParallelChunks; i++) arr[i] = new List<int>(32);
            return arr;
        }

        internal static void RebuildFarZone10Mask(byte[] playerSrcMask, byte playerBit, int tileDim, byte[] horizScratch)
        {
            if (!OptFarKinematicActive)
            {
                _farKinematicEngaged = false;
                return;
            }

            int minActive = EffectiveFarKinematicMinActive;
            int forcedState = TestForcedFarKinematicState;
            if (forcedState >= 0)
            {
                bool wantEngaged = forcedState == 1;
                if (wantEngaged != _farKinematicEngaged)
                {
                    _farKinematicEngaged = wantEngaged;
                    ModLogger.Info($"[SwarmOpt-M6] Far-field kinematic march {(wantEngaged ? "ENGAGED" : "DISENGAGED")} at tick={DXGame.Current?.IAIterationInt ?? 0} (test-forced).");
                }
            }
            else if (minActive <= 0)
            {
                _farKinematicEngaged = true;
            }
            else
            {
                int totalZ = ZombieSimulationLodManager.LastTickTotalZombieCount;
                int activeZ = Math.Max(0, totalZ - ZombieSimulationLodManager.LastTickDormantZombieCount);
                int exitActive = (minActive * 4) / 5; // 20% hysteresis band (e.g. 10,000 enter -> 8,000 exit)
                if (!_farKinematicEngaged)
                {
                    if (activeZ >= minActive)
                    {
                        _farKinematicEngaged = true;
                        ModLogger.Info($"[SwarmOpt-M6] Far-field kinematic march ENGAGED at tick={DXGame.Current?.IAIterationInt ?? 0} (activeZombies={activeZ} >= {minActive}).");
                    }
                }
                else if (totalZ > 0 && activeZ < exitActive)
                {
                    _farKinematicEngaged = false;
                    ModLogger.Info($"[SwarmOpt-M6] Far-field kinematic march DISENGAGED at tick={DXGame.Current?.IAIterationInt ?? 0} (activeZombies={activeZ} < {exitActive}); flushing parked bodies on physics step.");
                }
            }

            if (!_farKinematicEngaged)
                return;

            _farZoneTileDim = tileDim;
            int needed = tileDim * tileDim;
            if (_farZone10Mask.Length < needed)
                _farZone10Mask = new byte[needed];
            else
                Array.Clear(_farZone10Mask, 0, needed);

            // Separable 1D dilation radius = 5 tiles (20..23 cells):
            // standard melee zombies exit <= 12..15 cells (Zone0Inner); ranged Venom exits <= 20..23 cells (Zone0Special).
            const int radius = 5;
            for (int y = 0; y < tileDim; y++)
            {
                int row = y * tileDim;
                int rem = -1;
                for (int x = 0; x < tileDim; x++)
                {
                    if ((playerSrcMask[row + x] & playerBit) != 0) rem = radius;
                    if (rem >= 0) { horizScratch[row + x] = 1; rem--; }
                    else horizScratch[row + x] = 0;
                }
                rem = -1;
                for (int x = tileDim - 1; x >= 0; x--)
                {
                    if ((playerSrcMask[row + x] & playerBit) != 0) rem = radius;
                    if (rem >= 0) { horizScratch[row + x] = 1; rem--; }
                }
            }
            for (int x = 0; x < tileDim; x++)
            {
                int rem = -1;
                for (int y = 0; y < tileDim; y++)
                {
                    int idx = y * tileDim + x;
                    if (horizScratch[idx] != 0) rem = radius;
                    if (rem >= 0) { _farZone10Mask[idx] = 1; rem--; }
                }
                rem = -1;
                for (int y = tileDim - 1; y >= 0; y--)
                {
                    int idx = y * tileDim + x;
                    if (horizScratch[idx] != 0) rem = radius;
                    if (rem >= 0) { _farZone10Mask[idx] = 1; rem--; }
                }
            }

            if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                DiagFarKinematicActiveSum += _kinematicCount;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsKinematicBodyParked(DXEntity ent)
        {
            if (_kinematicCount <= 0 || ent == null)
                return false;
            if (IntPtr.Size == 8 && _fastGetRawIndex != null)
            {
                int rawIdx = _fastGetRawIndex(ent);
                ulong id = ent.ID;
                IntPtr[] arr = Volatile.Read(ref _parkedEntityIdByRawIdx);
                if (id != 0UL && (uint)rawIdx < (uint)arr.Length)
                {
                    IntPtr val = Volatile.Read(ref arr[rawIdx]);
                    if (val == IntPtr.Zero)
                        return false;
                    if (val == new IntPtr(unchecked((long)id)))
                        return true;
                }
            }
            return _kinematicByEntity.ContainsKey(ent);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsFastEligibleForKinLogicSkip(DXEntity ent, int rawIdx, int tileIdx)
        {
            if (!_farKinematicEngaged || _kinematicCount <= 0 || ent == null)
                return false;
            if ((uint)tileIdx >= (uint)_farZone10Mask.Length || _farZone10Mask[tileIdx] != 0)
                return false;
            if (!IsKinematicBodyParked(ent))
                return false;
            if (TryReadFastDesiredPark(ent, rawIdx, out bool desired))
                return desired;
            // Collision fallback: never let local _Index collisions alter logic skip decisions across peers.
            lock (_kinematicStagingLock)
            {
                return _stagedKinematicDesired.TryGetValue(ent, out var st) && st.Desired;
            }
        }

        internal static string FormatKinematicDiagForTrace(DXEntity ent)
        {
            if (ent == null) return "null";
            int rawIdx = _fastGetRawIndex != null ? _fastGetRawIndex(ent) : -1;
            bool parked = IsKinematicBodyParked(ent);
            bool hasDict = _kinematicByEntity.ContainsKey(ent);
            bool fastOk = TryReadFastDesiredPark(ent, rawIdx, out bool fastDes);
            bool stagedOk;
            bool stagedDes = false;
            lock (_kinematicStagingLock)
            {
                stagedOk = _stagedKinematicDesired.TryGetValue(ent, out var st);
                if (stagedOk) stagedDes = st.Desired;
            }
            PointF dest = PointF.Empty;
            float spd = 0f;
            uint mask = 0u;
            bool hasWp = false;
            bool infoOk = _fastGetKinematicInfo != null && _fastGetKinematicInfo(ent, out dest, out spd, out mask, out hasWp);
            return string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "ri={0}|pk={1}/{2}|fd={3}:{4}|sd={5}:{6}|ki={7}|d=({8:F4},{9:F4})|sp={10:F4}|mk={11:X}|wp={12}",
                rawIdx, parked ? 1 : 0, hasDict ? 1 : 0,
                fastOk ? 1 : 0, fastDes ? 1 : 0,
                stagedOk ? 1 : 0, stagedDes ? 1 : 0,
                infoOk ? 1 : 0,
                infoOk ? dest.X : 0f, infoOk ? dest.Y : 0f,
                infoOk ? spd : 0f,
                infoOk ? mask : 0u,
                (infoOk && hasWp) ? 1 : 0);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool NeedsKinematicEligibilityUpdate(
            DXEntity entity,
            int rawIndex,
            int tileIdx,
            byte tileFlags,
            bool urgentOrDisabled,
            bool movableMarchFar,
            bool isSpecialRanged = false)
        {
            if (entity == null || (entity.ID & 0x8000000000000000UL) != 0UL) return false;
            if (!TryReadFastDesiredPark(entity, rawIndex, out bool curDesired))
            {
                // Collision fallback (MultiOccupantSentinel or OOB _Index): read exact staged state
                // under lock so local DXGame._Entities.Count differences (e.g. ReducedCombatVfx,
                // camera-gated VFX, GrassQuality) NEVER diverge needKin / Phase-A vs Zone-0 routing!
                lock (_kinematicStagingLock)
                {
                    curDesired = _stagedKinematicDesired.TryGetValue(entity, out var st) && st.Desired;
                }
            }

            if (!IsFarKinematicEngaged || _fastGetKinematicInfo == null)
                return curDesired;

            // Hysteresis: enter at >20 cells (_farZone10Mask == 0);
            // melee exits <=12..15 cells (Zone0Inner 0x01), ranged Venom exits <=20..23 cells (Zone0Special 0x02).
            byte nearPlayerBits = isSpecialRanged ? (byte)(0x01 | 0x02) : (byte)0x01;
            bool nearPlayerExit = tileIdx < 0 || (tileFlags & nearPlayerBits) != 0;
            bool shouldPark;
            if (urgentOrDisabled || !movableMarchFar || nearPlayerExit || entity.Disposed
                || IsJumpCapableZombieType(entity.GetType()) || IsEntityJumpingFast(entity))
            {
                shouldPark = false;
            }
            else if ((uint)tileIdx < (uint)_farZone10Mask.Length && _farZone10Mask[tileIdx] == 0)
            {
                var body = entity.Body;
                shouldPark = body != null && body.Handle != IntPtr.Zero && entity.PhysicalType == DXBodyType.Dynamic && entity.ID != 0UL;
            }
            else
            {
                return false; // Inside hysteresis band (12..23 cells for melee): keep current state
            }

            return curDesired != shouldPark;
        }

        private static int RegisterParkedRawIdxOnPhysicsThread(DXEntity entity)
        {
            if (IntPtr.Size != 8 || _fastGetRawIndex == null || entity == null || entity.ID == 0UL)
                return -1;
            int rawIdx = _fastGetRawIndex(entity);
            if (rawIdx < 0)
                return -1;

            IntPtr[] arr = _parkedEntityIdByRawIdx;
            if (rawIdx >= arr.Length)
            {
                int newCap = Math.Max(rawIdx + 16384, arr.Length * 2);
                var next = new IntPtr[newCap];
                Array.Copy(arr, next, arr.Length);
                Volatile.Write(ref _parkedEntityIdByRawIdx, next);
                arr = next;
            }

            IntPtr idPtr = new IntPtr(unchecked((long)entity.ID));
            IntPtr prev = arr[rawIdx];
            if (prev == IntPtr.Zero)
            {
                Volatile.Write(ref arr[rawIdx], idPtr);
            }
            else if (prev != idPtr)
            {
                if (prev != MultiOccupantSentinel)
                    _parkedRawIdxOccupants[rawIdx] = 2;
                else
                    _parkedRawIdxOccupants[rawIdx] = (_parkedRawIdxOccupants.TryGetValue(rawIdx, out int c) ? c : 1) + 1;
                Volatile.Write(ref arr[rawIdx], MultiOccupantSentinel);
            }
            return rawIdx;
        }

        private static void UnregisterParkedRawIdxOnPhysicsThread(DXEntity entity, int cachedRawIdx)
        {
            if (IntPtr.Size != 8 || entity == null)
                return;
            int rawIdx = cachedRawIdx >= 0 ? cachedRawIdx : (_fastGetRawIndex != null ? _fastGetRawIndex(entity) : -1);
            IntPtr[] arr = _parkedEntityIdByRawIdx;
            if ((uint)rawIdx >= (uint)arr.Length)
                return;

            IntPtr prev = arr[rawIdx];
            IntPtr idPtr = entity.ID != 0UL ? new IntPtr(unchecked((long)entity.ID)) : IntPtr.Zero;
            if (idPtr != IntPtr.Zero && prev == idPtr)
            {
                Volatile.Write(ref arr[rawIdx], IntPtr.Zero);
            }
            else if (prev == MultiOccupantSentinel)
            {
                if (_parkedRawIdxOccupants.TryGetValue(rawIdx, out int count) && count > 2)
                {
                    _parkedRawIdxOccupants[rawIdx] = count - 1;
                }
                else if (count == 2)
                {
                    _parkedRawIdxOccupants[rawIdx] = 1;
                }
                else
                {
                    _parkedRawIdxOccupants.Remove(rawIdx);
                    Volatile.Write(ref arr[rawIdx], IntPtr.Zero);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadFastDesiredPark(DXEntity entity, int rawIndex, out bool desired)
        {
            desired = false;
            if (IntPtr.Size != 8 || rawIndex < 0 || entity == null)
                return false;
            ulong id = entity.ID;
            if (id == 0UL || (id & 0x8000000000000000UL) != 0UL)
                return false;
            IntPtr[] arr = Volatile.Read(ref _stagedDesiredIdByRawIdx);
            if ((uint)rawIndex >= (uint)arr.Length)
                return false;
            IntPtr slotVal = Volatile.Read(ref arr[rawIndex]);
            if (slotVal == MultiOccupantSentinel)
                return false;
            desired = slotVal == new IntPtr(unchecked((long)id));
            return true;
        }

        private static int RegisterStagedDesiredRawIdxLocked(DXEntity entity, int rawIndex)
        {
            if (IntPtr.Size != 8 || entity == null)
                return -1;
            ulong id = entity.ID;
            if (id == 0UL || (id & 0x8000000000000000UL) != 0UL)
                return -1;
            if (rawIndex < 0 && _fastGetRawIndex != null)
                rawIndex = _fastGetRawIndex(entity);
            if (rawIndex < 0)
                return -1;

            IntPtr[] arr = _stagedDesiredIdByRawIdx;
            if (rawIndex >= arr.Length)
            {
                int newLen = Math.Max(rawIndex + 4096, arr.Length * 2);
                var next = new IntPtr[newLen];
                Array.Copy(arr, next, arr.Length);
                Volatile.Write(ref _stagedDesiredIdByRawIdx, next);
                arr = next;
            }

            IntPtr idPtr = new IntPtr(unchecked((long)id));
            IntPtr prev = arr[rawIndex];
            if (prev == IntPtr.Zero)
            {
                Volatile.Write(ref arr[rawIndex], idPtr);
            }
            else if (prev != idPtr)
            {
                if (prev != MultiOccupantSentinel)
                    _stagedDesiredRawIdxOccupants[rawIndex] = 2;
                else
                    _stagedDesiredRawIdxOccupants[rawIndex] = (_stagedDesiredRawIdxOccupants.TryGetValue(rawIndex, out int c) ? c : 1) + 1;
                Volatile.Write(ref arr[rawIndex], MultiOccupantSentinel);
            }
            return rawIndex;
        }

        private static void UnregisterStagedDesiredRawIdxLocked(DXEntity entity, int cachedRawIdx)
        {
            if (IntPtr.Size != 8 || entity == null)
                return;
            int rawIdx = cachedRawIdx >= 0 ? cachedRawIdx : (_fastGetRawIndex != null ? _fastGetRawIndex(entity) : -1);
            IntPtr[] arr = _stagedDesiredIdByRawIdx;
            if ((uint)rawIdx >= (uint)arr.Length)
                return;

            IntPtr prev = arr[rawIdx];
            IntPtr idPtr = entity.ID != 0UL ? new IntPtr(unchecked((long)entity.ID)) : IntPtr.Zero;
            if (idPtr != IntPtr.Zero && prev == idPtr)
            {
                Volatile.Write(ref arr[rawIdx], IntPtr.Zero);
            }
            else if (prev == MultiOccupantSentinel)
            {
                if (_stagedDesiredRawIdxOccupants.TryGetValue(rawIdx, out int count) && count > 2)
                {
                    _stagedDesiredRawIdxOccupants[rawIdx] = count - 1;
                }
                else if (count == 2)
                {
                    _stagedDesiredRawIdxOccupants[rawIdx] = 1;
                }
                else
                {
                    _stagedDesiredRawIdxOccupants.Remove(rawIdx);
                    Volatile.Write(ref arr[rawIdx], IntPtr.Zero);
                }
            }
        }

        private static readonly Comparer<DXEntity> _kinematicIdComparer =
            Comparer<DXEntity>.Create(CompareEntityIdsForKinematic);

        private static int CompareEntityIdsForKinematic(DXEntity a, DXEntity b)
        {
            ulong idA = a != null ? a.ID : ulong.MaxValue;
            ulong idB = b != null ? b.ID : ulong.MaxValue;
            return idA.CompareTo(idB);
        }

        internal static void MergeSortedEntitiesById(
            ref List<DXEntity> existingSorted,
            List<DXEntity> newlyParked,
            ref List<DXEntity> mergeScratch)
        {
            if (newlyParked == null || newlyParked.Count == 0)
                return;
            if (newlyParked.Count > 1)
                newlyParked.Sort(_kinematicIdComparer);

            if (existingSorted.Count == 0)
            {
                existingSorted.AddRange(newlyParked);
                return;
            }

            DXEntity lastExisting = existingSorted[existingSorted.Count - 1];
            DXEntity firstNew = newlyParked[0];
            if (lastExisting != null && firstNew != null && lastExisting.ID <= firstNew.ID)
            {
                existingSorted.AddRange(newlyParked);
                return;
            }

            int n = existingSorted.Count;
            int k = newlyParked.Count;
            if (mergeScratch == null)
                mergeScratch = new List<DXEntity>(n + k);
            else
            {
                mergeScratch.Clear();
                if (mergeScratch.Capacity < n + k)
                    mergeScratch.Capacity = n + k;
            }

            int i = 0, j = 0;
            while (i < n && j < k)
            {
                DXEntity a = existingSorted[i];
                DXEntity b = newlyParked[j];
                ulong idA = a != null ? a.ID : ulong.MaxValue;
                ulong idB = b != null ? b.ID : ulong.MaxValue;
                if (idA <= idB)
                {
                    mergeScratch.Add(a);
                    i++;
                }
                else
                {
                    mergeScratch.Add(b);
                    j++;
                }
            }
            while (i < n) mergeScratch.Add(existingSorted[i++]);
            while (j < k) mergeScratch.Add(newlyParked[j++]);

            var tmp = existingSorted;
            existingSorted = mergeScratch;
            mergeScratch = tmp;
            mergeScratch.Clear();
        }

        private static void MergeNewlyParkedIntoOrdered(List<ParkedKinematicBody> newlyParked)
        {
            int addTotal = newlyParked != null ? newlyParked.Count : 0;
            if (addTotal == 0)
                return;

            int validAdds = 0;
            for (int i = 0; i < addTotal; i++)
            {
                var p = newlyParked[i];
                if (p != null && !p.Unparked)
                    newlyParked[validAdds++] = p;
            }
            if (validAdds < addTotal)
                newlyParked.RemoveRange(validAdds, addTotal - validAdds);
            if (validAdds == 0)
                return;

            if (validAdds > 1)
                newlyParked.Sort(ParkedKinematicBodyComparer.Instance);

            int curCount = _kinematicOrderedCount;
            int totalNeeded = curCount + validAdds;
            if (_kinematicMergeScratch.Length < totalNeeded)
            {
                int newCap = Math.Max(totalNeeded, Math.Max(4096, _kinematicMergeScratch.Length * 2));
                _kinematicMergeScratch = new ParkedKinematicBody[newCap];
            }

            if (curCount == 0)
            {
                if (_kinematicOrderedArr.Length < validAdds)
                    _kinematicOrderedArr = new ParkedKinematicBody[Math.Max(validAdds, _kinematicMergeScratch.Length)];
                newlyParked.CopyTo(0, _kinematicOrderedArr, 0, validAdds);
                _kinematicOrderedCount = validAdds;
                return;
            }

            ParkedKinematicBody lastExisting = _kinematicOrderedArr[curCount - 1];
            ParkedKinematicBody firstNew = newlyParked[0];
            if (lastExisting?.Entity != null && firstNew?.Entity != null && lastExisting.Entity.ID <= firstNew.Entity.ID)
            {
                if (_kinematicOrderedArr.Length < totalNeeded)
                {
                    int newCap = Math.Max(totalNeeded, _kinematicOrderedArr.Length * 2);
                    Array.Resize(ref _kinematicOrderedArr, newCap);
                }
                newlyParked.CopyTo(0, _kinematicOrderedArr, curCount, validAdds);
                _kinematicOrderedCount = totalNeeded;
                return;
            }

            int idxA = 0;
            int idxB = 0;
            int outIdx = 0;
            var arrA = _kinematicOrderedArr;
            var dst = _kinematicMergeScratch;
            ulong idA = arrA[0]?.Entity != null ? arrA[0].Entity.ID : ulong.MaxValue;
            ulong idB = newlyParked[0]?.Entity != null ? newlyParked[0].Entity.ID : ulong.MaxValue;

            while (idxA < curCount && idxB < validAdds)
            {
                if (idA <= idB)
                {
                    dst[outIdx++] = arrA[idxA++];
                    if (idxA < curCount)
                        idA = arrA[idxA]?.Entity != null ? arrA[idxA].Entity.ID : ulong.MaxValue;
                }
                else
                {
                    dst[outIdx++] = newlyParked[idxB++];
                    if (idxB < validAdds)
                        idB = newlyParked[idxB]?.Entity != null ? newlyParked[idxB].Entity.ID : ulong.MaxValue;
                }
            }
            if (idxA < curCount)
            {
                int rem = curCount - idxA;
                Array.Copy(arrA, idxA, dst, outIdx, rem);
                outIdx += rem;
            }
            while (idxB < validAdds)
            {
                dst[outIdx++] = newlyParked[idxB++];
            }

            Array.Clear(arrA, 0, curCount);
            _kinematicOrderedArr = dst;
            _kinematicMergeScratch = arrA;
            _kinematicOrderedCount = outIdx;
        }

        internal static void UpdateZombieKinematicEligibility(
            DXEntity entity,
            int rawIndex,
            int tileIdx,
            byte tileFlags,
            bool urgentOrDisabled,
            bool movableMarchFar,
            bool isSpecialRanged = false)
        {
            if (entity == null || (entity.ID & 0x8000000000000000UL) != 0UL) return;
            if (!IsFarKinematicEngaged || _fastGetKinematicInfo == null)
            {
                if (_kinematicCount > 0 || _pendingKinematicOpCount > 0)
                    UnparkKinematicBody(entity);
                return;
            }

            // Hysteresis: enter at >20 cells (_farZone10Mask == 0);
            // melee exits <=12..15 cells (Zone0Inner 0x01), ranged Venom exits <=20..23 cells (Zone0Special 0x02).
            byte nearPlayerBits = isSpecialRanged ? (byte)(0x01 | 0x02) : (byte)0x01;
            bool nearPlayerExit = tileIdx < 0 || (tileFlags & nearPlayerBits) != 0;
            bool shouldPark;
            if (urgentOrDisabled || !movableMarchFar || nearPlayerExit || entity.Disposed
                || IsJumpCapableZombieType(entity.GetType()) || IsEntityJumpingFast(entity))
            {
                shouldPark = false;
            }
            else if ((uint)tileIdx < (uint)_farZone10Mask.Length && _farZone10Mask[tileIdx] == 0)
            {
                var body = entity.Body;
                shouldPark = body != null && body.Handle != IntPtr.Zero && entity.PhysicalType == DXBodyType.Dynamic && entity.ID != 0UL;
            }
            else
            {
                return; // Inside hysteresis band (12..23 cells for melee): keep current state
            }

            if (TryReadFastDesiredPark(entity, rawIndex, out bool fastDesired) && fastDesired == shouldPark)
                return;

            lock (_kinematicStagingLock)
            {
                if (_stagedKinematicDesired.TryGetValue(entity, out var curState))
                {
                    if (curState.Desired == shouldPark)
                        return;
                    if (shouldPark)
                    {
                        int cachedIdx = RegisterStagedDesiredRawIdxLocked(entity, rawIndex);
                        _stagedKinematicDesired[entity] = new StagedDesiredState { Desired = true, RawIdx = cachedIdx };
                    }
                    else
                    {
                        int cachedIdx = curState.RawIdx >= 0 ? curState.RawIdx : rawIndex;
                        UnregisterStagedDesiredRawIdxLocked(entity, cachedIdx);
                        _stagedKinematicDesired[entity] = new StagedDesiredState { Desired = false, RawIdx = cachedIdx };
                    }
                }
                else
                {
                    if (!shouldPark)
                        return;
                    int cachedIdx = RegisterStagedDesiredRawIdxLocked(entity, rawIndex);
                    _stagedKinematicDesired[entity] = new StagedDesiredState { Desired = true, RawIdx = cachedIdx };
                }
                _pendingKinematicOps.Add(new PendingKinematicOp { Entity = entity, ShouldPark = shouldPark });
                _pendingKinematicOpCount = _pendingKinematicOps.Count + (_deferredParkOps.Count - _deferredParkHead);
            }
        }

        internal static void UnparkKinematicBody(DXEntity entity)
        {
            if (entity == null || (entity.ID & 0x8000000000000000UL) != 0UL) return;
            if (_kinematicCount == 0 && _pendingKinematicOpCount == 0) return;
            int rawIdx = _fastGetRawIndex != null ? _fastGetRawIndex(entity) : -1;
            if (TryReadFastDesiredPark(entity, rawIdx, out bool fastDesired) && !fastDesired)
                return;

            lock (_kinematicStagingLock)
            {
                if (!_stagedKinematicDesired.TryGetValue(entity, out var curState) || !curState.Desired)
                    return;
                int cachedIdx = curState.RawIdx >= 0 ? curState.RawIdx : rawIdx;
                UnregisterStagedDesiredRawIdxLocked(entity, cachedIdx);
                _stagedKinematicDesired[entity] = new StagedDesiredState { Desired = false, RawIdx = cachedIdx };
                _pendingKinematicOps.Add(new PendingKinematicOp { Entity = entity, ShouldPark = false });
                _pendingKinematicOpCount = _pendingKinematicOps.Count + (_deferredParkOps.Count - _deferredParkHead);
            }
        }

        internal static void ApplyPendingKinematicTransitions()
        {
            if (!IsFarKinematicEngaged)
            {
                if (_kinematicCount > 0 || _pendingKinematicOpCount > 0)
                    FlushAllKinematicBodiesToPhysics();
                return;
            }

            if (_pendingKinematicOpCount == 0)
                return;

            _newlyParkedBatch.Clear();
            lock (_kinematicStagingLock)
            {
                int addedParks = 0;
                for (int i = 0; i < _pendingKinematicOps.Count; i++)
                {
                    var op = _pendingKinematicOps[i];
                    DXEntity ent = op.Entity;
                    if (ent == null) continue;
                    if (op.ShouldPark && !ent.Disposed)
                    {
                        if (_stagedKinematicDesired.TryGetValue(ent, out var st) && st.Desired)
                        {
                            _deferredParkOps.Add(ent);
                            addedParks++;
                        }
                    }
                    else
                    {
                        UnparkKinematicBodyOnPhysicsThread(ent);
                        if (_stagedKinematicDesired.TryGetValue(ent, out var st))
                        {
                            if (st.Desired)
                                UnregisterStagedDesiredRawIdxLocked(ent, st.RawIdx);
                            _stagedKinematicDesired.Remove(ent);
                        }
                    }
                }
                _pendingKinematicOps.Clear();

                if (addedParks > 0 && (_deferredParkOps.Count - _deferredParkHead) > 1)
                {
                    // Always sort deferred parks by Entity.ID so Host and Client park identical subsets in
                    // identical order even when activeList order differs by local 0x8000... VFX slots.
                    _deferredParkOps.Sort(_deferredParkHead, _deferredParkOps.Count - _deferredParkHead, _kinematicIdComparer);
                }

                int parksDone = 0;
                while (_deferredParkHead < _deferredParkOps.Count)
                {
                    DXEntity ent = _deferredParkOps[_deferredParkHead];
                    if (ent == null || ent.Disposed || !_stagedKinematicDesired.TryGetValue(ent, out var st) || !st.Desired)
                    {
                        _deferredParkHead++;
                        continue;
                    }
                    if (parksDone >= MaxParksPerPhysicsStep)
                        break;

                    _deferredParkHead++;
                    if (ParkKinematicBodyOnPhysicsThread(ent, out var parkedBody))
                    {
                        _newlyParkedBatch.Add(parkedBody);
                        parksDone++;
                    }
                }

                if (_deferredParkHead >= _deferredParkOps.Count)
                {
                    _deferredParkOps.Clear();
                    _deferredParkHead = 0;
                }
                else if (_deferredParkHead >= 1024)
                {
                    _deferredParkOps.RemoveRange(0, _deferredParkHead);
                    _deferredParkHead = 0;
                }

                _pendingKinematicOpCount = _deferredParkOps.Count - _deferredParkHead;
            }

            if (_newlyParkedBatch.Count > 0)
            {
                MergeNewlyParkedIntoOrdered(_newlyParkedBatch);
                _newlyParkedBatch.Clear();
            }
        }

        private static bool ParkKinematicBodyOnPhysicsThread(DXEntity entity, out ParkedKinematicBody created)
        {
            created = null;
            if (_kinematicByEntity.ContainsKey(entity))
                return false;
            if (IsJumpCapableZombieType(entity.GetType()) || IsEntityJumpingFast(entity))
                return false;
            var body = entity.Body;
            if (body == null || body.Handle == IntPtr.Zero || entity.PhysicalType != DXBodyType.Dynamic)
                return false;
            if (!DeterministicPhysics.DeterministicPhysicsWorld.HasCollisionShape(body))
                return false;

            uint col = body.CollisionMask;
            if (ZombieSimulationLodManager.TryConsumeStrippedOrigMask(entity, out uint strippedOrig) && col == 0u)
                col = strippedOrig;

            // Keep BodyType=Dynamic and CategoryMask intact; relocate cpBody to a stateless deterministic
            // off-map coordinate so Chipmunk2D dynamicShapes BBTree eliminates O(K^2) overlap pair checks
            // without ever mutating staticShapes or PhysicMass.
            body.CollisionMask = 0u;
            body.PhysicVelocity = PointF.Empty;
            body.PhysicForce = PointF.Empty;
            body.Velocity = PointF.Empty;

            bool parkedOffMap = false;
            if (CanUseOffMapDynamicPark)
            {
                body.PhysicPosition = ComputeDeterministicOffMapParkPos(entity.ID);
                parkedOffMap = true;
            }

            int rawIdx = RegisterParkedRawIdxOnPhysicsThread(entity);
            var parked = new ParkedKinematicBody
            {
                Entity = entity,
                Body = body,
                OrigCollisionMask = col != 0u ? col : entity.BodyCollisionMask,
                RawIdx = rawIdx,
                ParkedOffMap = parkedOffMap
            };
            _kinematicByEntity[entity] = parked;
            _kinematicCount = _kinematicByEntity.Count;
            created = parked;
            return true;
        }

        private static void UnparkKinematicBodyOnPhysicsThread(DXEntity entity)
        {
            if (entity == null || _kinematicCount == 0) return;
            if (!_kinematicByEntity.TryGetValue(entity, out var parked))
                return;

            parked.Unparked = true;
            parked.ParkedOffMap = false;
            _kinematicByEntity.Remove(entity);
            _kinematicCount = _kinematicByEntity.Count;
            UnregisterParkedRawIdxOnPhysicsThread(entity, parked.RawIdx);

            var b = parked.Body;
            if (b != null && b.Handle != IntPtr.Zero && !entity.Disposed)
            {
                PointF curPos = _fastGetRawPos != null ? _fastGetRawPos(entity) : entity.Position;
                PointF lastPos = _fastGetRawLastPos != null ? _fastGetRawLastPos(entity) : entity.LastPosition;
                b.PhysicPosition = curPos;
                b.PhysicVelocity = PointF.Empty;
                b.PhysicForce = PointF.Empty;
                b.PositionComputed = curPos;
                b.LastPositionComputed = lastPos;
                if (DeterministicPhysics.DeterministicPhysicsWorld.HasCollisionShape(b)
                    && !IsEntityJumpingFast(entity))
                {
                    b.CollisionMask = parked.OrigCollisionMask;
                }
            }
        }


        internal static bool TryGetParkedRestoreState(DXEntity entity, out uint origCollisionMask, out bool restoreCollisionMask)
        {
            origCollisionMask = 0u;
            restoreCollisionMask = false;
            if (_kinematicCount <= 0 || entity == null)
                return false;
            if (!_kinematicByEntity.TryGetValue(entity, out var parked) || parked == null || parked.Unparked)
                return false;
            origCollisionMask = parked.OrigCollisionMask;
            restoreCollisionMask = !IsEntityJumpingFast(entity);
            return true;
        }

        internal static void FlushAllKinematicBodiesToPhysics()
        {
            lock (_kinematicStagingLock)
            {
                _pendingKinematicOps.Clear();
                _deferredParkOps.Clear();
                _deferredParkHead = 0;
                _pendingKinematicOpCount = 0;
                _stagedKinematicDesired.Clear();
                Array.Clear(_stagedDesiredIdByRawIdx, 0, _stagedDesiredIdByRawIdx.Length);
                _stagedDesiredRawIdxOccupants.Clear();
            }
            _newlyParkedBatch.Clear();
            if (_kinematicCount == 0 && _kinematicOrderedCount == 0) return;
            bool wasEngaged = _farKinematicEngaged;
            int flushedCount = _kinematicCount;
            for (int i = 0; i < _kinematicOrderedCount; i++)
            {
                DXEntity e = _kinematicOrderedArr[i]?.Entity;
                if (e != null)
                    UnparkKinematicBodyOnPhysicsThread(e);
            }
            _kinematicByEntity.Clear();
            Array.Clear(_parkedEntityIdByRawIdx, 0, _parkedEntityIdByRawIdx.Length);
            _parkedRawIdxOccupants.Clear();
            Array.Clear(_kinematicOrderedArr, 0, _kinematicOrderedCount);
            _kinematicOrderedCount = 0;
            _kinematicCount = 0;
            _farKinematicEngaged = false;
            _farZoneTileDim = 0;
            if (_crowdCellCount.Length > 0)
                Array.Clear(_crowdCellCount, 0, _crowdCellCount.Length);
            if (wasEngaged || flushedCount > 0)
                ModLogger.Info($"[SwarmOpt-M6] Flushed {flushedCount} parked kinematic body(ies) (wasEngaged={wasEngaged}).");
        }

        /// <summary>
        /// Counts only synced (non-0x8000...) entities in a DXWorldGrid cell so camera-culled local
        /// ambient entities (Ravens, blood/smoke VFX) can never alter M6 crowd-density queueing across peers.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int CountSyncedEntitiesInCell(List<DXEntity> cellList)
        {
            if (cellList == null)
                return 0;
            int n = cellList.Count;
            int synced = 0;
            for (int i = 0; i < n; i++)
            {
                DXEntity e = cellList[i];
                if (e != null && !e.Disposed && (e.ID & 0x8000000000000000UL) == 0UL)
                    synced++;
            }
            return synced;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool CanStepBetweenCells(
            int curX,
            int curY,
            int dstX,
            int dstY,
            int g0,
            int g1,
            uint pathMask)
        {
            if ((uint)dstX >= (uint)g0 || (uint)dstY >= (uint)g1)
                return false;
            int dx = dstX - curX;
            int dy = dstY - curY;
            if (dx > 1 || dx < -1 || dy > 1 || dy < -1)
                return false;
            if (!DXWorldGrid.IsCellAvailable(new Point(dstX, dstY), pathMask))
                return false;
            if (dx != 0 && dy != 0)
            {
                // Match PathFinderFast non-corner-cutting rule so M6 never squeezes diagonally into sealed pockets.
                if (!DXWorldGrid.IsCellAvailable(new Point(curX, dstY), pathMask)
                    || !DXWorldGrid.IsCellAvailable(new Point(dstX, curY), pathMask))
                {
                    return false;
                }
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool CanStepBetweenCells(
            int curX,
            int curY,
            int dstX,
            int dstY,
            int g0,
            int g1,
            Func<int, int, bool> isCellAvailable)
        {
            if (isCellAvailable == null || (uint)dstX >= (uint)g0 || (uint)dstY >= (uint)g1)
                return false;
            int dx = dstX - curX;
            int dy = dstY - curY;
            if (dx > 1 || dx < -1 || dy > 1 || dy < -1)
                return false;
            if (!isCellAvailable(dstX, dstY))
                return false;
            if (dx != 0 && dy != 0)
            {
                if (!isCellAvailable(curX, dstY) || !isCellAvailable(dstX, curY))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Produces up to 4 distinct forward or perpendicular lateral flank cells around (curX, curY),
        /// excluding the already-rejected primary step (nextX, nextY) and never retreating backward.
        /// </summary>
        internal static int GetFlankCandidates(
            int curX,
            int curY,
            int nextX,
            int nextY,
            float dx,
            float dy,
            bool preferPosPerp,
            int[] outX,
            int[] outY)
        {
            if (outX == null || outY == null || outX.Length < 4 || outY.Length < 4)
                return 0;

            int px = nextX > curX ? 1 : (nextX < curX ? -1 : 0);
            int py = nextY > curY ? 1 : (nextY < curY ? -1 : 0);
            if (px == 0 && py == 0)
            {
                if (Math.Abs(dx) >= Math.Abs(dy))
                    px = dx >= 0f ? 1 : -1;
                else
                    py = dy >= 0f ? 1 : -1;
            }

            int pSign = preferPosPerp ? 1 : -1;
            if (py == 0)
            {
                // Pair preferred-side diagonal + cardinal before alternate-side so flank fallback never
                // oscillates across opposite lateral directions when one side's diagonal is blocked.
                outX[0] = curX + px; outY[0] = curY + pSign;
                outX[1] = curX;      outY[1] = curY + pSign;
                outX[2] = curX + px; outY[2] = curY - pSign;
                outX[3] = curX;      outY[3] = curY - pSign;
                return 4;
            }
            if (px == 0)
            {
                outX[0] = curX + pSign; outY[0] = curY + py;
                outX[1] = curX + pSign; outY[1] = curY;
                outX[2] = curX - pSign; outY[2] = curY + py;
                outX[3] = curX - pSign; outY[3] = curY;
                return 4;
            }

            if (preferPosPerp)
            {
                outX[0] = curX + px; outY[0] = curY;
                outX[1] = curX;      outY[1] = curY + py;
                outX[2] = curX + px; outY[2] = curY - py;
                outX[3] = curX - px; outY[3] = curY + py;
            }
            else
            {
                outX[0] = curX;      outY[0] = curY + py;
                outX[1] = curX + px; outY[1] = curY;
                outX[2] = curX - px; outY[2] = curY + py;
                outX[3] = curX + px; outY[3] = curY - py;
            }
            return 4;
        }

        internal static int GetFlankCandidatesQ16(
            int curX,
            int curY,
            int nextX,
            int nextY,
            long dxQ16,
            long dyQ16,
            bool preferPosPerp,
            int[] outX,
            int[] outY)
        {
            if (outX == null || outY == null || outX.Length < 4 || outY.Length < 4)
                return 0;

            int px = nextX > curX ? 1 : (nextX < curX ? -1 : 0);
            int py = nextY > curY ? 1 : (nextY < curY ? -1 : 0);
            if (px == 0 && py == 0)
            {
                long absDx = dxQ16 >= 0L ? dxQ16 : -dxQ16;
                long absDy = dyQ16 >= 0L ? dyQ16 : -dyQ16;
                if (absDx >= absDy)
                    px = dxQ16 >= 0L ? 1 : -1;
                else
                    py = dyQ16 >= 0L ? 1 : -1;
            }

            int pSign = preferPosPerp ? 1 : -1;
            if (py == 0)
            {
                outX[0] = curX + px; outY[0] = curY + pSign;
                outX[1] = curX;      outY[1] = curY + pSign;
                outX[2] = curX + px; outY[2] = curY - pSign;
                outX[3] = curX;      outY[3] = curY - pSign;
                return 4;
            }
            if (px == 0)
            {
                outX[0] = curX + pSign; outY[0] = curY + py;
                outX[1] = curX + pSign; outY[1] = curY;
                outX[2] = curX - pSign; outY[2] = curY + py;
                outX[3] = curX - pSign; outY[3] = curY;
                return 4;
            }

            if (preferPosPerp)
            {
                outX[0] = curX + px; outY[0] = curY;
                outX[1] = curX;      outY[1] = curY + py;
                outX[2] = curX + px; outY[2] = curY - py;
                outX[3] = curX - px; outY[3] = curY + py;
            }
            else
            {
                outX[0] = curX;      outY[0] = curY + py;
                outX[1] = curX + px; outY[1] = curY;
                outX[2] = curX - px; outY[2] = curY + py;
                outX[3] = curX + px; outY[3] = curY - py;
            }
            return 4;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool CanStepBetweenCellsCore(
            int curX,
            int curY,
            int dstX,
            int dstY,
            int g0,
            int g1,
            uint pathMask,
            Func<int, int, bool> isCellAvailableOverride)
        {
            return isCellAvailableOverride != null
                ? CanStepBetweenCells(curX, curY, dstX, dstY, g0, g1, isCellAvailableOverride)
                : CanStepBetweenCells(curX, curY, dstX, dstY, g0, g1, pathMask);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void QuantizeAndClampKinematicCoordQ16(
            long rawXQ16,
            long rawYQ16,
            int nCells,
            int posScaleInt,
            out long qxQ16,
            out long qyQ16,
            out float qx,
            out float qy,
            out int cellX,
            out int cellY)
        {
            const long One = DeterministicPhysics.FixedMath.One;
            int safeScale = posScaleInt > 0 ? posScaleInt : 1024;
            if (safeScale <= 65536 && (65536 % safeScale) == 0)
            {
                long stepQ16 = One / safeScale;
                long halfStepQ16 = stepQ16 >> 1;
                long maxQ16 = ((long)nCells << DeterministicPhysics.FixedMath.Shift) - stepQ16;

                qxQ16 = rawXQ16 <= 0L ? 0L : (((rawXQ16 + halfStepQ16) / stepQ16) * stepQ16);
                qyQ16 = rawYQ16 <= 0L ? 0L : (((rawYQ16 + halfStepQ16) / stepQ16) * stepQ16);
                if (qxQ16 > maxQ16) qxQ16 = maxQ16;
                if (qyQ16 > maxQ16) qyQ16 = maxQ16;

                cellX = (int)(qxQ16 >> DeterministicPhysics.FixedMath.Shift);
                cellY = (int)(qyQ16 >> DeterministicPhysics.FixedMath.Shift);
                qx = qxQ16 * DeterministicPhysics.FixedMath.InvOne;
                qy = qyQ16 * DeterministicPhysics.FixedMath.InvOne;
                return;
            }

            long maxSteps = (long)nCells * safeScale - 1L;
            long qStepsX = rawXQ16 <= 0L ? 0L : ((rawXQ16 * safeScale + (One >> 1)) >> DeterministicPhysics.FixedMath.Shift);
            long qStepsY = rawYQ16 <= 0L ? 0L : ((rawYQ16 * safeScale + (One >> 1)) >> DeterministicPhysics.FixedMath.Shift);
            if (qStepsX > maxSteps) qStepsX = maxSteps;
            if (qStepsY > maxSteps) qStepsY = maxSteps;

            qxQ16 = (qStepsX << DeterministicPhysics.FixedMath.Shift) / safeScale;
            qyQ16 = (qStepsY << DeterministicPhysics.FixedMath.Shift) / safeScale;
            cellX = (int)(qStepsX / safeScale);
            cellY = (int)(qStepsY / safeScale);
            qx = qxQ16 * DeterministicPhysics.FixedMath.InvOne;
            qy = qyQ16 * DeterministicPhysics.FixedMath.InvOne;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryStepTowardTargetQ16(
            long curXQ16,
            long curYQ16,
            long targetXQ16,
            long targetYQ16,
            long stepDistQ16,
            out long outXQ16,
            out long outYQ16)
        {
            long ddx = targetXQ16 - curXQ16;
            long ddy = targetYQ16 - curYQ16;
            ulong lenSq = (ulong)(ddx * ddx) + (ulong)(ddy * ddy);
            if (lenSq <= 49UL) // <= ~1e-4 cells
            {
                outXQ16 = curXQ16;
                outYQ16 = curYQ16;
                return false;
            }
            long lenQ16 = DeterministicPhysics.FixedMath.ISqrt64(lenSq);
            if (lenQ16 <= stepDistQ16)
            {
                outXQ16 = targetXQ16;
                outYQ16 = targetYQ16;
                return true;
            }
            outXQ16 = curXQ16 + (ddx * stepDistQ16) / lenQ16;
            outYQ16 = curYQ16 + (ddy * stepDistQ16) / lenQ16;
            return true;
        }

        /// <summary>
        /// Stateless deterministic cross-cell step &amp; flank resolver for M6 kinematic crowds.
        /// Uses pure 64-bit integer Q16.16 arithmetic (FixedMath.ISqrt64, zero libm Math.Sqrt/Round
        /// and zero float FMA/FTZ rounding) so cross-CPU peers never diverge on crowd-density
        /// cell boundaries.
        /// </summary>
        internal static bool TryResolveKinematicCrossCellStep(
            PointF curPos,
            Point curCell,
            float candX,
            float candY,
            int nextCellX,
            int nextCellY,
            float dx,
            float dy,
            float stepDist,
            float laneShift,
            bool preferPosPerp,
            byte[] crowd,
            int g0,
            int g1,
            int nCells,
            double scale,
            double invScale,
            float maxCoord,
            uint pathMask,
            int[] flankX,
            int[] flankY,
            out float outQx,
            out float outQy,
            out int outFinalCx,
            out int outFinalCy,
            out bool outFlanked,
            out bool outAllDirectionsTerrainBlocked,
            Func<int, int, bool> isCellAvailableOverride = null)
        {
            int posScaleInt = scale > 0.5 ? (int)Math.Round(scale) : 1024;
            return TryResolveKinematicCrossCellStepQ16(
                curPos,
                DeterministicPhysics.FixedMath.FloatToQ16(curPos.X),
                DeterministicPhysics.FixedMath.FloatToQ16(curPos.Y),
                curCell,
                DeterministicPhysics.FixedMath.FloatToQ16(candX),
                DeterministicPhysics.FixedMath.FloatToQ16(candY),
                nextCellX,
                nextCellY,
                DeterministicPhysics.FixedMath.FloatToQ16(dx),
                DeterministicPhysics.FixedMath.FloatToQ16(dy),
                DeterministicPhysics.FixedMath.FloatToQ16(stepDist),
                DeterministicPhysics.FixedMath.FloatToQ16(laneShift),
                preferPosPerp,
                crowd,
                g0,
                g1,
                nCells,
                posScaleInt,
                pathMask,
                flankX,
                flankY,
                out outQx,
                out outQy,
                out outFinalCx,
                out outFinalCy,
                out outFlanked,
                out outAllDirectionsTerrainBlocked,
                isCellAvailableOverride);
        }

        internal static bool TryResolveKinematicCrossCellStepQ16(
            PointF curPos,
            long curXQ16,
            long curYQ16,
            Point curCell,
            long candXQ16,
            long candYQ16,
            int nextCellX,
            int nextCellY,
            long dxQ16,
            long dyQ16,
            long stepDistQ16,
            long laneShiftQ16,
            bool preferPosPerp,
            byte[] crowd,
            int g0,
            int g1,
            int nCells,
            int posScaleInt,
            uint pathMask,
            int[] flankX,
            int[] flankY,
            out float outQx,
            out float outQy,
            out int outFinalCx,
            out int outFinalCy,
            out bool outFlanked,
            out bool outAllDirectionsTerrainBlocked,
            Func<int, int, bool> isCellAvailableOverride = null)
        {
            const long One = DeterministicPhysics.FixedMath.One;
            const long HalfCell = DeterministicPhysics.FixedMath.HalfCellQ16;
            outQx = curPos.X;
            outQy = curPos.Y;
            outFinalCx = curCell.X;
            outFinalCy = curCell.Y;
            outFlanked = false;
            outAllDirectionsTerrainBlocked = false;

            // 1. Primary step validation (including quantized landing cell check)
            bool primaryTerrainPassable = false;
            if (nextCellX == curCell.X && nextCellY == curCell.Y)
            {
                QuantizeAndClampKinematicCoordQ16(candXQ16, candYQ16, nCells, posScaleInt,
                    out _, out _, out _, out _, out nextCellX, out nextCellY);
            }
            if ((uint)nextCellX < (uint)g0 && (uint)nextCellY < (uint)g1)
            {
                bool sameCellPrimary = nextCellX == curCell.X && nextCellY == curCell.Y;
                primaryTerrainPassable = sameCellPrimary
                    || CanStepBetweenCellsCore(curCell.X, curCell.Y, nextCellX, nextCellY, g0, g1, pathMask, isCellAvailableOverride);
                if (primaryTerrainPassable && (sameCellPrimary || crowd[nextCellY * g0 + nextCellX] < MaxCellCrowdDensity))
                {
                    QuantizeAndClampKinematicCoordQ16(candXQ16, candYQ16, nCells, posScaleInt,
                        out _, out _, out float pqx, out float pqy, out int pfCx, out int pfCy);
                    bool landingOk = (pfCx == curCell.X && pfCy == curCell.Y)
                        || ((uint)pfCx < (uint)g0 && (uint)pfCy < (uint)g1
                            && CanStepBetweenCellsCore(curCell.X, curCell.Y, pfCx, pfCy, g0, g1, pathMask, isCellAvailableOverride)
                            && crowd[pfCy * g0 + pfCx] < MaxCellCrowdDensity);
                    if (landingOk)
                    {
                        outQx = pqx;
                        outQy = pqy;
                        outFinalCx = pfCx;
                        outFinalCy = pfCy;
                        outFlanked = false;
                        return true;
                    }
                }
            }

            // 2. Deterministic 4-way forward/perpendicular flank search.
            bool anyTerrainPassable = primaryTerrainPassable;
            bool hasOpenCardinal = false;
            int openCardX = 0, openCardY = 0;
            bool hasOpenDiagonal = false;
            int openDiagX = 0, openDiagY = 0;

            int flankCount = GetFlankCandidatesQ16(
                curCell.X, curCell.Y, nextCellX, nextCellY,
                dxQ16, dyQ16, preferPosPerp, flankX, flankY);

            long halfLaneShiftQ16 = laneShiftQ16 >> 1;

            for (int attempt = 0; attempt < flankCount; attempt++)
            {
                int fx = flankX[attempt];
                int fy = flankY[attempt];
                if ((uint)fx >= (uint)g0 || (uint)fy >= (uint)g1)
                    continue;
                if (!CanStepBetweenCellsCore(curCell.X, curCell.Y, fx, fy, g0, g1, pathMask, isCellAvailableOverride))
                    continue;

                anyTerrainPassable = true;
                if (crowd[fy * g0 + fx] >= MaxCellCrowdDensity)
                    continue;

                bool isDiag = fx != curCell.X && fy != curCell.Y;
                if (!isDiag)
                {
                    if (!hasOpenCardinal)
                    {
                        hasOpenCardinal = true;
                        openCardX = fx;
                        openCardY = fy;
                    }
                }
                else if (!hasOpenDiagonal)
                {
                    hasOpenDiagonal = true;
                    openDiagX = fx;
                    openDiagY = fy;
                }

                long fTargetXQ16 = ((long)fx << DeterministicPhysics.FixedMath.Shift) + HalfCell + halfLaneShiftQ16;
                long fTargetYQ16 = ((long)fy << DeterministicPhysics.FixedMath.Shift) + HalfCell - halfLaneShiftQ16;
                if (TryStepTowardTargetQ16(curXQ16, curYQ16, fTargetXQ16, fTargetYQ16, stepDistQ16, out long fCandXQ16, out long fCandYQ16))
                {
                    QuantizeAndClampKinematicCoordQ16(fCandXQ16, fCandYQ16, nCells, posScaleInt,
                        out _, out _, out float fqx, out float fqy, out int ffCx, out int ffCy);
                    if ((ffCx != curCell.X || ffCy != curCell.Y)
                        && (uint)ffCx < (uint)g0 && (uint)ffCy < (uint)g1
                        && CanStepBetweenCellsCore(curCell.X, curCell.Y, ffCx, ffCy, g0, g1, pathMask, isCellAvailableOverride)
                        && crowd[ffCy * g0 + ffCx] < MaxCellCrowdDensity)
                    {
                        outQx = fqx;
                        outQy = fqy;
                        outFinalCx = ffCx;
                        outFinalCy = ffCy;
                        outFlanked = true;
                        return true;
                    }
                }
            }

            // 3. Tier 2A: Monotonic same-cell advance toward the highest-priority open cardinal flank.
            if (hasOpenCardinal)
            {
                long cTargetXQ16 = ((long)openCardX << DeterministicPhysics.FixedMath.Shift) + HalfCell + halfLaneShiftQ16;
                long cTargetYQ16 = ((long)openCardY << DeterministicPhysics.FixedMath.Shift) + HalfCell - halfLaneShiftQ16;
                if (TryStepTowardTargetQ16(curXQ16, curYQ16, cTargetXQ16, cTargetYQ16, stepDistQ16, out long cCandXQ16, out long cCandYQ16))
                {
                    QuantizeAndClampKinematicCoordQ16(cCandXQ16, cCandYQ16, nCells, posScaleInt,
                        out _, out _, out float cqx, out float cqy, out int cfCx, out int cfCy);
                    bool validSameOrOpen = (cfCx == curCell.X && cfCy == curCell.Y && (cqx != curPos.X || cqy != curPos.Y))
                        || ((cfCx != curCell.X || cfCy != curCell.Y)
                            && (uint)cfCx < (uint)g0 && (uint)cfCy < (uint)g1
                            && CanStepBetweenCellsCore(curCell.X, curCell.Y, cfCx, cfCy, g0, g1, pathMask, isCellAvailableOverride)
                            && crowd[cfCy * g0 + cfCx] < MaxCellCrowdDensity);
                    if (validSameOrOpen)
                    {
                        outQx = cqx;
                        outQy = cqy;
                        outFinalCx = cfCx;
                        outFinalCy = cfCy;
                        outFlanked = true;
                        return true;
                    }
                }
            }

            // 4. Tier 2B: All cardinal flanks are saturated/blocked, but a forward diagonal flank is open.
            if (hasOpenDiagonal)
            {
                int safeScale = posScaleInt > 0 ? posScaleInt : 1024;
                long quantStepQ16 = Math.Max(1L, One / safeScale);
                long cornerMarginQ16 = Math.Max(quantStepQ16 * 2L, 131L); // max(2/scale, ~0.002)
                if (cornerMarginQ16 > 1311L) cornerMarginQ16 = 1311L;     // <= 0.02 cells

                long cornerXQ16 = ((long)curCell.X << DeterministicPhysics.FixedMath.Shift)
                    + (openDiagX > curCell.X ? (One - cornerMarginQ16) : cornerMarginQ16);
                long cornerYQ16 = ((long)curCell.Y << DeterministicPhysics.FixedMath.Shift)
                    + (openDiagY > curCell.Y ? (One - cornerMarginQ16) : cornerMarginQ16);
                long cdx = cornerXQ16 - curXQ16;
                long cdy = cornerYQ16 - curYQ16;
                ulong cLenSq = (ulong)(cdx * cdx) + (ulong)(cdy * cdy);
                long cornerThresh = cornerMarginQ16 * 2L;
                if (cLenSq > (ulong)(cornerThresh * cornerThresh))
                {
                    if (TryStepTowardTargetQ16(curXQ16, curYQ16, cornerXQ16, cornerYQ16, stepDistQ16, out long sCandXQ16, out long sCandYQ16))
                    {
                        QuantizeAndClampKinematicCoordQ16(sCandXQ16, sCandYQ16, nCells, posScaleInt,
                            out _, out _, out float sqx, out float sqy, out int sfCx, out int sfCy);
                        if (sfCx == curCell.X && sfCy == curCell.Y && (sqx != curPos.X || sqy != curPos.Y))
                        {
                            outQx = sqx;
                            outQy = sqy;
                            outFinalCx = sfCx;
                            outFinalCy = sfCy;
                            outFlanked = true;
                            return true;
                        }
                    }
                }

                // Already at or within 2*cornerMargin of the shared corner: cross directly toward diagonal center.
                long dTargetXQ16 = ((long)openDiagX << DeterministicPhysics.FixedMath.Shift) + HalfCell;
                long dTargetYQ16 = ((long)openDiagY << DeterministicPhysics.FixedMath.Shift) + HalfCell;
                if (TryStepTowardTargetQ16(curXQ16, curYQ16, dTargetXQ16, dTargetYQ16, stepDistQ16, out long dCandXQ16, out long dCandYQ16))
                {
                    QuantizeAndClampKinematicCoordQ16(dCandXQ16, dCandYQ16, nCells, posScaleInt,
                        out _, out _, out float dqx, out float dqy, out int dfCx, out int dfCy);
                    if (dfCx == openDiagX && dfCy == openDiagY)
                    {
                        outQx = dqx;
                        outQy = dqy;
                        outFinalCx = dfCx;
                        outFinalCy = dfCy;
                        outFlanked = true;
                        return true;
                    }
                }
            }

            outAllDirectionsTerrainBlocked = !anyTerrainPassable;
            return false;
        }

        internal static void AdvanceKinematicCrowdPostPhysicsStep()
        {
            if (_kinematicCount == 0 || !IsFarKinematicEngaged || _fastGetKinematicInfo == null)
                return;

            int count = _kinematicOrderedCount;
            if (count == 0) return;

            int nCells = DXWorldGrid.NCells;
            if (nCells <= 1) return;

            var grid = GameBridge.GetWorldGridEntitiesAtCellFast();
            if (grid == null) return;
            int g0 = grid.GetLength(0);
            int g1 = grid.GetLength(1);
            int totalCells = g0 * g1;
            if (_crowdCellCount.Length < totalCells)
                _crowdCellCount = new byte[totalCells];
            else
                Array.Clear(_crowdCellCount, 0, totalCells);

            // Count ONLY living parked M6 zombies in _crowdCellCount so static props (trees, ore, ruins,
            // buildings), projectiles, corpses, and local ambient entities never block marching hordes.
            var ordered = _kinematicOrderedArr;
            for (int i = 0; i < count; i++)
            {
                ParkedKinematicBody p = ordered[i];
                DXEntity e = p?.Entity;
                if (p == null || p.Unparked || e == null || e.Disposed) continue;
                Point c = _fastGetRawCell(e);
                if ((uint)c.X < (uint)g0 && (uint)c.Y < (uint)g1)
                {
                    int cIdx = c.Y * g0 + c.X;
                    if (_crowdCellCount[cIdx] < 255)
                        _crowdCellCount[cIdx]++;
                }
            }

            int posScaleInt = LockstepClock.EffectivePhysicsPosQuantScale;
            if (posScaleInt <= 0) posScaleInt = 1024;

            // Stateless deterministic 6Hz dual-cohort parity derived from synced LastGameTimeUpdatePhysics:
            // advances half of parked far-field zombies per 12Hz physics step at 2x step length (<=0.80 cell),
            // cutting both Phase A evaluation and Phase B serial grid/flank work in half with zero extra sync state.
            int stepParity = ((int)Math.Round(DXPhysicWorld.LastGameTimeUpdatePhysics / LockstepClock.MsPerPhysicsTick)) & 1;

            int workers = count >= 256 && !TestHarnessConfig.TestM6SerialAdvance
                ? Math.Min(MaxWorkers, Math.Max(1, TestHarnessConfig.ParallelWorkers))
                : 1;

            // Phase A: Evaluate steering & handle same-cell moves in parallel via dynamic work-stealing chunks.
            int kinChunks;
            if (workers <= 1)
            {
                kinChunks = 1;
                AdvanceKinematicPhaseA(0, 0, count, g0, g1, nCells, posScaleInt, stepParity);
            }
            else
            {
                kinChunks = Math.Min(MaxParallelChunks, Math.Max(workers * 4, count / 256));
                if (kinChunks > count) kinChunks = count;
                SimWorkerPool.Shared.RunChunks(kinChunks, workers, c =>
                {
                    int cStart = (int)(((long)count * c) / kinChunks);
                    int cEnd = (int)(((long)count * (c + 1)) / kinChunks);
                    AdvanceKinematicPhaseA(c, cStart, cEnd, g0, g1, nCells, posScaleInt, stepParity);
                });
            }

            // Phase B: Sequential commit ONLY for cross-cell moves (and rare unparks/removals) in ascending chunk & Entity.ID order.
            long queuedSteps = 0;
            bool anyRemovals = false;
            byte[] crowd = _crowdCellCount;
            int[] flankX = _flankCandX;
            int[] flankY = _flankCandY;

            for (int c = 0; c < kinChunks; c++)
            {
                if (_kinWorkerRemoveQueues[c].Count > 0)
                    anyRemovals = true;

                var cq = _kinWorkerCrossQueues[c];
                int cqCount = cq.Count;
                for (int i = 0; i < cqCount; i++)
                {
                    var item = cq[i];
                    DXEntity ent = item.Ent;
                    DXPhysicBody body = item.Body;
                    PointF curPos = item.CurPos;
                    Point curCell = item.CurCell;
                    bool preferPosPerp = (ent.HashCode & 1) == 0;

                    bool accepted = TryResolveKinematicCrossCellStepQ16(
                        curPos,
                        item.CurXQ16,
                        item.CurYQ16,
                        curCell,
                        item.CandXQ16,
                        item.CandYQ16,
                        item.NextCellX,
                        item.NextCellY,
                        item.DxQ16,
                        item.DyQ16,
                        item.StepDistQ16,
                        item.LaneShiftQ16,
                        preferPosPerp,
                        crowd,
                        g0,
                        g1,
                        nCells,
                        posScaleInt,
                        item.PathMask,
                        flankX,
                        flankY,
                        out float qx,
                        out float qy,
                        out int finalCx,
                        out int finalCy,
                        out bool flanked,
                        out bool allDirectionsTerrainBlocked);

                    if (!accepted)
                    {
                        if (allDirectionsTerrainBlocked)
                            UnparkKinematicBody(ent);

                        // Queue cleanly in place without discarding Path[0] so corners/chokepoints never desync waypoints.
                        queuedSteps++;
                        body.LastPositionComputed = curPos;
                        body.PositionComputed = curPos;
                        _fastSetRawLastPos(ent, curPos);
                        continue;
                    }

                    if (!flanked && item.WantPopWaypoint)
                        _fastSetMovPopFlag(ent, true);

                    PointF finalPos = new PointF(qx, qy);

                    body.LastPositionComputed = body.PositionComputed;
                    body.PositionComputed = finalPos;
                    _fastSetRawLastPos(ent, curPos);
                    if (finalCx != curCell.X || finalCy != curCell.Y)
                    {
                        if ((uint)curCell.X < (uint)g0 && (uint)curCell.Y < (uint)g1)
                        {
                            int curIdx = curCell.Y * g0 + curCell.X;
                            if (crowd[curIdx] > 0) crowd[curIdx]--;
                        }
                        int dstIdx = finalCy * g0 + finalCx;
                        if (crowd[dstIdx] < 255) crowd[dstIdx]++;
                        ent.Position = finalPos; // Updates DXWorldGrid._EntitiesAtCell
                    }
                    else
                    {
                        _fastSetRawPos(ent, finalPos);
                    }
                }
                cq.Clear();
            }

            if (anyRemovals)
            {
                int writeIdx = 0;
                int readIdx = 0;
                for (int c = 0; c < kinChunks; c++)
                {
                    var rq = _kinWorkerRemoveQueues[c];
                    int rqCount = rq.Count;
                    for (int k = 0; k < rqCount; k++)
                    {
                        int remIdx = rq[k];
                        int copyLen = remIdx - readIdx;
                        if (copyLen > 0)
                        {
                            if (writeIdx != readIdx)
                                Array.Copy(_kinematicOrderedArr, readIdx, _kinematicOrderedArr, writeIdx, copyLen);
                            writeIdx += copyLen;
                        }
                        var remParked = _kinematicOrderedArr[remIdx];
                        if (remParked != null && !remParked.Unparked && remParked.Entity != null)
                        {
                            // Unpark and clear dictionaries even if Entity.Disposed became true so disposed entities never leak.
                            UnparkKinematicBodyOnPhysicsThread(remParked.Entity);
                            lock (_kinematicStagingLock)
                            {
                                if (_stagedKinematicDesired.TryGetValue(remParked.Entity, out var st))
                                {
                                    if (st.Desired)
                                        UnregisterStagedDesiredRawIdxLocked(remParked.Entity, st.RawIdx >= 0 ? st.RawIdx : remParked.RawIdx);
                                    _stagedKinematicDesired.Remove(remParked.Entity);
                                }
                            }
                        }
                        readIdx = remIdx + 1;
                    }
                    rq.Clear();
                }
                int tailLen = count - readIdx;
                if (tailLen > 0)
                {
                    if (writeIdx != readIdx)
                        Array.Copy(_kinematicOrderedArr, readIdx, _kinematicOrderedArr, writeIdx, tailLen);
                    writeIdx += tailLen;
                }
                if (writeIdx < count)
                    Array.Clear(_kinematicOrderedArr, writeIdx, count - writeIdx);
                _kinematicOrderedCount = writeIdx;
            }

            if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                DiagFarKinematicQueuedSteps += queuedSteps;
        }

        private static void AdvanceKinematicPhaseA(
            int chunkIdx,
            int start,
            int end,
            int g0,
            int g1,
            int nCells,
            int posScaleInt,
            int stepParity)
        {
            var cq = _kinWorkerCrossQueues[chunkIdx];
            var rq = _kinWorkerRemoveQueues[chunkIdx];
            cq.Clear();
            rq.Clear();

            var ordered = _kinematicOrderedArr;
            for (int i = start; i < end; i++)
            {
                ParkedKinematicBody parked = ordered[i];
                DXEntity ent = parked?.Entity;
                if (parked == null || parked.Unparked || ent == null || ent.Disposed)
                {
                    rq.Add(i);
                    continue;
                }

                // Interleave far-field kinematic advancement across 2 deterministic 6Hz cohorts (orthogonal to lane bits 0..1).
                if (((ent.HashCode >> 2) & 1) != stepParity)
                    continue;

                if (!_fastGetKinematicInfo(ent, out PointF dest, out float speed, out uint pathMask, out bool hasWaypoints))
                {
                    rq.Add(i);
                    continue;
                }

                PointF curPos = _fastGetRawPos(ent);
                Point curCell = _fastGetRawCell(ent);

                // Pure-integer Q16.16 kinematic step: eliminates cross-CPU float Math.Sqrt / FMA / FTZ
                // rounding differences that otherwise cascade through MaxCellCrowdDensity cell boundaries.
                long curXQ16 = DeterministicPhysics.FixedMath.FloatToQ16(curPos.X);
                long curYQ16 = DeterministicPhysics.FixedMath.FloatToQ16(curPos.Y);
                long destXQ16 = DeterministicPhysics.FixedMath.FloatToQ16(dest.X);
                long destYQ16 = DeterministicPhysics.FixedMath.FloatToQ16(dest.Y);
                long dxQ16 = destXQ16 - curXQ16;
                long dyQ16 = destYQ16 - curYQ16;
                ulong distSqQ32 = (ulong)(dxQ16 * dxQ16) + (ulong)(dyQ16 * dyQ16);

                long speedQ16 = DeterministicPhysics.FixedMath.FloatToQ16(speed);
                long stepDistQ16 = (speedQ16 + 3L) / 6L;
                if (stepDistQ16 < 1311L) stepDistQ16 = 1311L;       // 0.02 cells
                else if (stepDistQ16 > 52429L) stepDistQ16 = 52429L; // 0.80 cells

                ulong popThreshQ32 = (ulong)((stepDistQ16 * stepDistQ16 * 5L) >> 2);
                bool wantPop = hasWaypoints && distSqQ32 <= popThreshQ32;

                if (distSqQ32 <= 4295UL) // <= 1e-6 cells^2
                {
                    if (wantPop)
                        _fastSetMovPopFlag(ent, true);
                    parked.Body.LastPositionComputed = curPos;
                    parked.Body.PositionComputed = curPos;
                    _fastSetRawLastPos(ent, curPos);
                    continue;
                }

                long distQ16 = DeterministicPhysics.FixedMath.ISqrt64(distSqQ32);

                // Speed-invariant deterministic lane bias (-0.32, -0.10, +0.10, +0.32) in Q16.16
                int lane = (ent.HashCode & 3);
                long laneShiftQ16 = lane == 0 ? -20972L : (lane == 1 ? -6554L : (lane == 2 ? 6554L : 20972L));
                long lateralStepQ16 = (stepDistQ16 * ((laneShiftQ16 * 3L) / 5L)) >> DeterministicPhysics.FixedMath.Shift;

                long candXQ16, candYQ16;
                if (distQ16 <= stepDistQ16)
                {
                    candXQ16 = destXQ16;
                    candYQ16 = destYQ16;
                }
                else
                {
                    long dirXQ16 = (dxQ16 << DeterministicPhysics.FixedMath.Shift) / distQ16;
                    long dirYQ16 = (dyQ16 << DeterministicPhysics.FixedMath.Shift) / distQ16;
                    candXQ16 = curXQ16 + ((dirXQ16 * stepDistQ16 - dirYQ16 * lateralStepQ16) >> DeterministicPhysics.FixedMath.Shift);
                    candYQ16 = curYQ16 + ((dirYQ16 * stepDistQ16 + dirXQ16 * lateralStepQ16) >> DeterministicPhysics.FixedMath.Shift);
                }

                int nextCellX = candXQ16 >= 0L ? (int)(candXQ16 >> DeterministicPhysics.FixedMath.Shift) : -1;
                int nextCellY = candYQ16 >= 0L ? (int)(candYQ16 >> DeterministicPhysics.FixedMath.Shift) : -1;

                if ((uint)nextCellX < (uint)g0 && (uint)nextCellY < (uint)g1
                    && nextCellX == curCell.X && nextCellY == curCell.Y)
                {
                    QuantizeAndClampKinematicCoordQ16(candXQ16, candYQ16, nCells, posScaleInt,
                        out _, out _, out float qx, out float qy, out int finalCx, out int finalCy);
                    if (finalCx == curCell.X && finalCy == curCell.Y)
                    {
                        if (wantPop)
                            _fastSetMovPopFlag(ent, true);
                        PointF finalPos = new PointF(qx, qy);
                        parked.Body.LastPositionComputed = parked.Body.PositionComputed;
                        parked.Body.PositionComputed = finalPos;
                        _fastSetRawLastPos(ent, curPos);
                        _fastSetRawPos(ent, finalPos);
                        continue;
                    }
                    nextCellX = finalCx;
                    nextCellY = finalCy;
                }

                cq.Add(new KinStepItem
                {
                    Ent = ent,
                    Body = parked.Body,
                    CurPos = curPos,
                    CurXQ16 = curXQ16,
                    CurYQ16 = curYQ16,
                    CurCell = curCell,
                    DxQ16 = dxQ16,
                    DyQ16 = dyQ16,
                    StepDistQ16 = stepDistQ16,
                    CandXQ16 = candXQ16,
                    CandYQ16 = candYQ16,
                    NextCellX = nextCellX,
                    NextCellY = nextCellY,
                    PathMask = pathMask,
                    LaneShiftQ16 = laneShiftQ16,
                    WantPopWaypoint = wantPop
                });
            }
        }

        internal static void Invalidate()
        {
            _playerWatchWindowActive = false;
            _playerPrecompTick = -1;
            _playerPrecompLevel = null;
            _playerWatchCallsThisTick = 0;
            _playerWatchDemandHoldTicks = 0;
            _playerCandidates.Clear();
            _playerPrecompSlotByWatcher.Clear();
            Array.Clear(_playerPrecomp, 0, _playerPrecomp.Length);
            Array.Clear(_playerTopKFalse, 0, _playerTopKFalse.Length);
            Array.Clear(_playerTopKTrue, 0, _playerTopKTrue.Length);
            for (int w = 0; w < _playerWorkerCircleScratch.Length; w++)
                _playerWorkerCircleScratch[w].Clear();
            Volatile.Write(ref _midTickEnemySpawnDirtyCount, 0);
            Volatile.Write(ref _midTickEnemyDeathDirtyCount, 0);

            _deferredMobilizations.Clear();
            _deferredMobHead = 0;
            DiagRoamerStaggerPending = 0;
            _finalSwarmConfirmedLevel = null;
            _finalSwarmConfirmed = false;

            lock (_kinematicStagingLock)
            {
                _pendingKinematicOps.Clear();
                _deferredParkOps.Clear();
                _deferredParkHead = 0;
                _pendingKinematicOpCount = 0;
                _stagedKinematicDesired.Clear();
                Array.Clear(_stagedDesiredIdByRawIdx, 0, _stagedDesiredIdByRawIdx.Length);
                _stagedDesiredRawIdxOccupants.Clear();
            }
            _newlyParkedBatch.Clear();
            _kinematicByEntity.Clear();
            Array.Clear(_parkedEntityIdByRawIdx, 0, _parkedEntityIdByRawIdx.Length);
            _parkedRawIdxOccupants.Clear();
            Array.Clear(_kinematicOrderedArr, 0, _kinematicOrderedCount);
            _kinematicOrderedCount = 0;
            for (int c = 0; c < MaxParallelChunks; c++)
            {
                _kinWorkerCrossQueues[c].Clear();
                _kinWorkerRemoveQueues[c].Clear();
            }
            _kinematicCount = 0;
            _farKinematicEngaged = false;
            _farZoneTileDim = 0;
            TestForcedFarKinematicState = -1;
        }

        internal static Dictionary<string, object> CollectDiagnostics()
        {
            EnsureMeta();
            var game = DXGame.Current;
            int pendingGenZombies = 0;
            int activeGenRequests = 0;
            if (game != null && _pGenRequests != null && _pReqCount != null)
            {
                var edgeGens = GameBridge.GetAllEdgeUnitGenerators();
                if (edgeGens != null)
                {
                    for (int gi = 0; gi < edgeGens.Count; gi++)
                    {
                        var comp = edgeGens[gi];
                        if (comp == null) continue;
                        if (_pGenRequests.GetValue(comp, null) is IList reqs)
                        {
                            for (int ri = 0; ri < reqs.Count; ri++)
                            {
                                object r = reqs[ri];
                                if (r == null) continue;
                                int cnt = Convert.ToInt32(_pReqCount.GetValue(r, null));
                                if (cnt > 0)
                                {
                                    pendingGenZombies += cnt;
                                    activeGenRequests++;
                                }
                            }
                        }
                    }
                }
            }

            int zombiesNearCc35 = 0;
            int zombiesNearCc60 = 0;
            long totalZombieHp = 0;
            int liveZombiesCounted = 0;
            if (game != null && _tZombie != null && game.EntitiesOfType(_tZombie) is HashSet<DXEntity> allZombies)
            {
                var ccCells = new List<Point>(4);
                foreach (DXEntity cc in GameBridge.GetAllCommandCenters())
                {
                    if (cc != null && !cc.Disposed) ccCells.Add(cc.Cell);
                }
                if (ccCells.Count == 0)
                {
                    var mcc = GameBridge.GetCommandCenterEntity();
                    if (mcc != null) ccCells.Add(mcc.Cell);
                }

                foreach (DXEntity z in allZombies)
                {
                    if (z == null || z.Disposed) continue;
                    liveZombiesCounted++;
                    if (_fastGetLifeVal != null)
                        totalZombieHp += Math.Max(0, _fastGetLifeVal(z));
                    if (ccCells.Count > 0)
                    {
                        Point c = _fastGetRawCell != null ? _fastGetRawCell(z) : z.Cell;
                        int minCheb = int.MaxValue;
                        for (int i = 0; i < ccCells.Count; i++)
                        {
                            int dx = Math.Abs(c.X - ccCells[i].X);
                            int dy = Math.Abs(c.Y - ccCells[i].Y);
                            int d = dx > dy ? dx : dy;
                            if (d < minCheb) minCheb = d;
                        }
                        if (minCheb <= 35) zombiesNearCc35++;
                        if (minCheb <= 60) zombiesNearCc60++;
                    }
                }
            }

            int lodTotal = ZombieSimulationLodManager.LastTickTotalZombieCount;
            int lodDormant = ZombieSimulationLodManager.LastTickDormantZombieCount;
            DeterministicSandboxPatches.GetPerfMetrics(out double mspt, out double tps);

            return new Dictionary<string, object>
            {
                ["preset"] = TestHarnessConfig.SwarmOptPreset,
                ["metaValid"] = _metaValid,
                ["m1Phys1uReject"] = OptPhys1uRejectActive,
                ["m2PhysBridgePar"] = OptPhysBridgeParActive,
                ["m3FlatMarch"] = OptFlatMarchActive,
                ["m4HumanWatchPar"] = OptHumanWatchParActive,
                ["m4HumanWatchPrecomp"] = OptHumanWatchPrecompActive,
                ["m5WaveMetering"] = OptWaveMeteringActive,
                ["m5RoamerStagger"] = OptRoamerStaggerActive,
                ["m6FarKinematic"] = OptFarKinematicActive,
                ["waveActiveCap"] = EffectiveWaveActiveCap,
                ["farKinematicMinActive"] = EffectiveFarKinematicMinActive,
                ["farKinematicEngaged"] = IsFarKinematicEngaged,
                ["parallelWorkers"] = TestHarnessConfig.ParallelWorkers,
                ["tick"] = game?.IAIterationInt ?? 0,
                ["mspt"] = Math.Round(mspt, 2),
                ["tps"] = Math.Round(tps, 2),
                ["liveZombies"] = liveZombiesCounted,
                ["totalZombieHp"] = totalZombieHp,
                ["lodTotalZombies"] = lodTotal,
                ["lodDormantZombies"] = lodDormant,
                ["lodActiveZombies"] = Math.Max(0, lodTotal - lodDormant),
                ["parkedKinematicZombies"] = _kinematicCount,
                ["staggeredRoamersPending"] = DiagRoamerStaggerPending,
                ["pendingGeneratorWaveZombies"] = pendingGenZombies,
                ["activeGeneratorRequests"] = activeGenRequests,
                ["zombiesNearCc35"] = zombiesNearCc35,
                ["zombiesNearCc60"] = zombiesNearCc60,
                ["infectedKilled"] = GameBridge.GetLevelInt("NZombiesDead"),
                ["colonistsDead"] = GameBridge.GetLevelInt("NColonistsDead") + GameBridge.GetLevelInt("NColonistsInfected"),
                ["unitsDead"] = GameBridge.GetLevelInt("NSoldiersDead"),
                ["structuresLost"] = GameBridge.GetLevelInt("StructuresLost"),
                ["diagPhys1ParFast"] = DiagPhys1ParFast,
                ["diagPhys1ParFallback"] = DiagPhys1ParFallback,
                ["diagPhys2ArbDirect"] = DiagPhys2ArbDirect,
                ["diagFlatMarchHits"] = DiagFlatMarchHits,
                ["diagLinearTopSelectHits"] = DiagLinearTopSelectHits,
                ["diagHumanPrecompBuilt"] = DiagHumanPrecompBuilt,
                ["diagHumanPrecompHits"] = DiagHumanPrecompHits,
                ["diagWaveMeterDeferred"] = DiagWaveMeterDeferred,
                ["diagFarKinematicQueuedSteps"] = DiagFarKinematicQueuedSteps,
                // T1-4 fine-grained threading & physics telemetry
                ["simPoolAllocatedWorkers"] = SimWorkerPool.Shared.AllocatedWorkers,
                ["detPhysActive"] = DeterministicPhysics.DeterministicPhysicsWorld.IsActive,
                ["detPhysWorkers"] = DeterministicPhysics.DeterministicPhysicsWorld.Engine.ConfiguredWorkers,
                ["detPhysLastStepMs"] = Math.Round(DeterministicPhysics.DeterministicPhysicsWorld.Engine.LastStepMs, 2),
                ["detPhysLastGridMs"] = Math.Round(DeterministicPhysics.DeterministicPhysicsWorld.Engine.LastGridMs, 2),
                ["detPhysLastSolveMs"] = Math.Round(DeterministicPhysics.DeterministicPhysicsWorld.Engine.LastSolveMs, 2),
                ["detPhysQueryMs"] = Math.Round(DeterministicPhysics.DeterministicPhysicsWorld.Engine.DiagQueryMs, 2),
                ["detPhysQueryCount"] = DeterministicPhysics.DeterministicPhysicsWorld.Engine.DiagQueryCount,
                ["detPhysTopoRebuilds"] = DeterministicPhysics.DeterministicPhysicsWorld.Engine.DiagTopoRebuildCount,
                ["detPhysFullScanFallbacks"] = DeterministicPhysics.DeterministicPhysicsWorld.Engine.DiagFallbackFullScanCount,
                ["detPhysOutsideDelta"] = DeterministicPhysics.DeterministicPhysicsWorld.Engine.LastOutsideDeltaCount,
                ["phys2Phase1Ms"] = Math.Round(LockstepClock.DiagPhys2Phase1Ms, 2),
                ["phys2Phase2AMs"] = Math.Round(LockstepClock.DiagPhys2Phase2AMs, 2),
                ["phys2Phase2BMs"] = Math.Round(LockstepClock.DiagPhys2Phase2BMs, 2),
                ["phys2M6AdvMs"] = Math.Round(LockstepClock.DiagPhys2M6AdvMs, 2),
                ["phys2CrossedAvg"] = Math.Round(LockstepClock.DiagPhys2CrossedAvg, 1),
                ["logicPhaseAMs"] = Math.Round(ZombieSimulationLodManager.DiagLogicPhaseAMs, 2),
                ["logicPhaseBHumanMs"] = Math.Round(ZombieSimulationLodManager.DiagLogicPhaseBHumanMs, 2),
                ["logicPhaseBZone0Ms"] = Math.Round(ZombieSimulationLodManager.DiagLogicPhaseBZone0Ms, 2),
                ["logicPhaseBHumanCnt"] = ZombieSimulationLodManager.DiagLogicPhaseBHumanCount,
                ["logicPhaseBZone0Cnt"] = ZombieSimulationLodManager.DiagLogicPhaseBZone0Count,
                ["logicPhaseADoneCnt"] = ZombieSimulationLodManager.DiagLogicPhaseADoneCount,
                // Tier-2A 4-Color Zone-0 parallel telemetry
                ["expZone0FourColor"] = TestHarnessConfig.ExpZone0FourColor,
                ["zone0FourColorMs"] = Math.Round(Zone0FourColorParallelExecutor.DiagZone0FourColorMs, 2),
                ["zone0CommitMs"] = Math.Round(Zone0FourColorParallelExecutor.DiagZone0CommitMs, 2),
                ["zone0Count"] = Zone0FourColorParallelExecutor.DiagZone0Count,
                ["zone0DeferredCmds"] = Zone0FourColorParallelExecutor.DiagZone0DeferredCmds,
                ["zone0DeferredPaths"] = Zone0FourColorParallelExecutor.DiagZone0DeferredPaths
            };
        }
    }

    /// <summary>
    /// Module M5-A: Holds CUnitGenerator wave spawns in-place on the generator when active awake zombie
    /// count reaches EffectiveWaveActiveCap, resuming 1-for-1 as front-line zombies die.
    /// Runs at Priority.First before ScopedEntityAndComponentRngPatch / ScopedSpawnerGuidIsolationPatch.
    /// </summary>
    [HarmonyPatch]
    public static class SwarmWaveGeneratorMeterPatch
    {
        public static MethodBase TargetMethod()
        {
            Type tGen = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CUnitGenerator);
            return tGen != null ? AccessTools.Method(tGen, ObfuscatedSymbols.Method_CUnitGenerator_OnUpdate, Type.EmptyTypes) : null;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool Prefix(object __instance)
        {
            return !SwarmAlgorithmicOptManager.ShouldDeferUnitGeneratorSpawn(__instance);
        }
    }

    /// <summary>
    /// Module M5-A (Doom Villages): Meters continuous FinalSwarm AttackCommandCenter trickle from
    /// CInfectionNest buildings once active awake zombie count reaches EffectiveWaveActiveCap,
    /// preserving NUnitsGenerated totals and keeping OnMessage damage responses 100% immediate.
    /// </summary>
    [HarmonyPatch]
    public static class SwarmInfectionNestMeterPatch
    {
        public static MethodBase TargetMethod()
        {
            Type tNest = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CInfectionNest);
            return tNest != null ? AccessTools.DeclaredMethod(tNest, ObfuscatedSymbols.Method_CInfectionNest_OnUpdate, Type.EmptyTypes) : null;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool Prefix(object __instance)
        {
            return !SwarmAlgorithmicOptManager.ShouldDeferInfectionNestUpdate(__instance);
        }
    }

    /// <summary>
    /// Module M5-B: Radially staggers outer-ring (>52 cells) map-roamer mobilization when a FinalSwarm
    /// ZXLevelEvent with AllInfectedToCommandCenter triggers, preventing 25k+ dormant outer roamers
    /// from jamming outer mountain passes on frame 0 while inner/mid roamers &amp; Bosses charge immediately.
    /// Also guarantees that any Stage 5A bucket-parked dormant zombies whose AttackCommandCenter became
    /// true during a ZXLevelEvent.Trigger() are woken deterministically in ascending Entity.ID order even
    /// when The Silent Beholder (ShowFullMap=true) was already built or radial staggering did not engage.
    /// </summary>
    [HarmonyPatch]
    public static class FinalSwarmRoamerStaggerPatch
    {
        public struct EventTriggerState
        {
            public bool IsAllInfectedToCC;
            public HashSet<ulong> PreAttackCcIds;
        }

        public static MethodBase TargetMethod()
        {
            Type tEvt = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXLevelEvent);
            return tEvt != null ? AccessTools.Method(tEvt, ObfuscatedSymbols.Method_ZXLevelEvent_Trigger, Type.EmptyTypes) : null;
        }

        [HarmonyPrefix]
        public static void Prefix(object __instance, out EventTriggerState __state)
        {
            bool isAllInf = SwarmAlgorithmicOptManager.IsAllInfectedToCommandCenterEvent(__instance);
            __state = new EventTriggerState
            {
                IsAllInfectedToCC = isAllInf,
                PreAttackCcIds = isAllInf
                    ? SwarmAlgorithmicOptManager.CapturePreEventAttackCcZombies(__instance)
                    : null
            };
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance, EventTriggerState __state)
        {
            if (__state.PreAttackCcIds != null)
                SwarmAlgorithmicOptManager.ApplyRadialStaggerAfterAllInfectedEvent(__instance, __state.PreAttackCcIds);

            if (__state.IsAllInfectedToCC || ZombieSimulationLodManager.DormantBucketedCount > 0)
                SwarmAlgorithmicOptManager.WakeDormantAttackCcZombiesAfterLevelEvent(__state.IsAllInfectedToCC);
        }
    }

    /// <summary>
    /// Module M6 Safety Hook: Immediately unparks any far-field kinematic zombie upon taking damage
    /// so knockback/death/aggro physics are 100% vanilla.
    /// </summary>
    [HarmonyPatch]
    public static class KinematicZombieDamageUnparkPatch
    {
        public static MethodBase TargetMethod()
        {
            Type tLife = GameBridge.TypeCLife ?? GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CLife);
            Type tDmg = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXDamageType);
            if (tLife == null || tDmg == null) return null;
            return AccessTools.Method(tLife, ObfuscatedSymbols.Method_CLife_ApplyDamage, new[] { typeof(int), typeof(bool), tDmg });
        }

        [HarmonyPrefix]
        public static void Prefix(DXComponent __instance)
        {
            if (__instance?.Entity != null)
            {
                SwarmAlgorithmicOptManager.UnparkKinematicBody(__instance.Entity);
                SwarmAlgorithmicOptManager.NotifyPlayerPrecompDirtyEntity(__instance.Entity, isDeath: false);
                ZombieSimulationLodManager.WakeDormantEntity(__instance.Entity);
                ZombieSimulationLodManager.MarkEntityPreSlotDirty(__instance.Entity);
            }
        }
    }

    /// <summary>
    /// Deterministic wilderness jump gate for ZombieHarpy during large swarms:
    /// when a Harpy is &gt;24 cells away from every player structure and unit (where no player walls exist)
    /// and is not already mid-jump, suppress 1-ULP grid-boundary rock-corner jumps so Harpies follow
    /// normal A* paths until approaching defenses (&lt;=24 cells), where 100% vanilla wall-jumping applies.
    /// </summary>
    [HarmonyPatch]
    public static class HarpyFarWildernessJumpGatePatch
    {
        public static MethodBase TargetMethod()
        {
            Type tMov = GameBridge.TypeCMovable ?? GameBridge.GameAssembly?.GetType("ZX.Components.CMovable");
            return tMov != null ? AccessTools.Method(tMov, ObfuscatedSymbols.Method_CMovable_CheckJumping, Type.EmptyTypes) : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(DXComponent __instance, ref bool __result)
        {
            if (!LockstepClock.IsDeterministicModeActive
                || LockstepClock.LoadingLevel
                || !SwarmAlgorithmicOptManager.IsFarKinematicEngaged)
            {
                return true;
            }

            DXEntity ent = __instance?.Entity;
            if (ent == null || !SwarmAlgorithmicOptManager.IsJumpCapableZombieType(ent.GetType()))
                return true;

            if (SwarmAlgorithmicOptManager.IsEntityJumpingFast(ent))
                return true;

            if (SwarmAlgorithmicOptManager.IsInFarWildernessNoPlayerZone(ent))
            {
                __result = true;
                return false;
            }
            return true;
        }
    }
}
