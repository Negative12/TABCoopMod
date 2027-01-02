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
    // =========================================================================
    // Stage 4D-2: Two-Phase Parallel CEntityWatcher Perception Split
    // Phase 0 (after OnStartUpdate): parallel read-only DXWorldGrid queries across
    // fixed ParallelWorkers chunks for active Zombies not pruned by coarse grid.
    // Phase 1 (sequential entity loop): O(1) validation against mid-tick Human/Wall
    // grid mutations + exact CEntityWatcher outcome adoption.
    // =========================================================================
    internal static class PrecomputedPerceptionManager
    {
        private delegate bool GetWatcherConfigDel(
            DXEntity e,
            out float watchRange,
            out bool canJump,
            out bool canAvoidOverkill,
            out int priority,
            out object atkCmd,
            out int rangeBonus,
            out int watchInterval,
            out bool hasExtraAttackCmd);
        private delegate bool GetAtkCmdParamsDel(object atkCmd, out float actionRange, out float minDist, out bool usableThruWalls);
        private delegate bool TryGetMovableTargetDel(DXEntity e, out PointF targetPt);

        private struct PrecomputedEntry
        {
            public int SimTick;
            public object Watcher;
            public PointF SnapPos;
            public Point SnapCell;
            public DXEntity SnapPrevTarget;
            public object SnapAttackCmd;
            public int SnapRangeBonus;
            public float WatchRange;
            public bool CanJump;
            public bool EarlyNullReturnFalse;
            public bool EarlyNullReturnTrue;
            public DXEntity TargetFalse;
            public DXEntity TargetTrue;
        }

        private struct DirtyCellBox
        {
            public int MinX;
            public int MinY;
            public int MaxX;
            public int MaxY;
        }

        private const int MaxExactDirtyBoxes = 16;

        private static readonly object _metaLock = new object();
        private static volatile bool _metaInit;
        private static Type _tZXEntity;
        private static Type _tZombie;
        private static Type _tWall;

        private static Func<DXEntity, Point> _getRawCell;
        private static Func<DXEntity, object> _getWatcher;
        private static Func<object, uint> _getWatcherMask;
        private static Func<object, DXEntity> _getWatcherTarget;
        private static Action<object, DXEntity> _setWatcherTarget;
        private static Func<object, bool> _getWatcherWasAttacked;
        private static Action<object, bool> _setWatcherWasAttacked;
        private static Func<object, DXEntity> _getCompEntity;
        private static Func<DXEntity, bool> _isLifeAlive;
        private static GetWatcherConfigDel _getWatcherConfig;
        private static GetAtkCmdParamsDel _getAtkCmdParams;
        private static Func<object, PointF, int, DXEntity> _callGetBlockerWall;
        private static Func<DXEntity, bool> _hasZombieWallCheckCond;
        private static TryGetMovableTargetDel _tryGetMovableTargetPointF;
        private static Func<DXEntity, double, bool> _isBehaviourWaiting;

        private static PrecomputedEntry[] _entries = new PrecomputedEntry[4096];
        private static int _snapCount;
        private static int _builtSimTick = -1;
        private static DXLevel _builtLevel;

        private static volatile bool _watchWindowActive;
        private static int _midTickDirtyCount;
        private static bool _allMidTickDirty;
        private static readonly DirtyCellBox[] _midTickDirtyBoxes = new DirtyCellBox[MaxExactDirtyBoxes];
        private static int _curTickNonSkippedWatchCalls;
        private static int _prevTickNonSkippedWatchCalls;
        private static bool _demandPrecomputeActive;
        private const int DemandActivateThreshold = 512;
        private const int DemandDeactivateThreshold = 256;

        internal static bool InWatchWindow
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _watchWindowActive;
        }

        private static void EnsureMeta()
        {
            if (_metaInit) return;
            lock (_metaLock)
            {
                if (_metaInit) return;
                try
                {
                    var asm = Core.GameBridge.GameAssembly;
                    if (asm == null)
                    {
                        _metaInit = true;
                        return;
                    }

                    _tZXEntity = Core.GameBridge.TypeZXEntity ?? asm.GetType("ZX.Entities.ZXEntity");
                    _tZombie = asm.GetType(Core.ObfuscatedSymbols.Type_Zombie);
                    _tWall = asm.GetType("ZX.Entities.Wall");
                    Type tWatcher = asm.GetType(Core.ObfuscatedSymbols.Type_CEntityWatcher);
                    Type tCmd = asm.GetType("ZX.Commands.ZXCommand");
                    Type tMov = asm.GetType("ZX.Components.CMovable");

                    const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    var fRawCell = typeof(DXEntity).GetField("_Cell", F);
                    var mCompEnt = typeof(DXComponent).GetProperty("Entity", F)?.GetGetMethod(true);
                    var mGetWatcher = _tZXEntity != null ? AccessTools.Method(_tZXEntity, Core.ObfuscatedSymbols.Method_ZXEntity_GetWatcher, Type.EmptyTypes) : null;
                    var fMask = tWatcher?.GetField(Core.ObfuscatedSymbols.Field_CEntityWatcher_TargetMask, F);
                    var fTargetEnt = tWatcher?.GetField(Core.ObfuscatedSymbols.Field_CEntityWatcher_TargetEntity, F);
                    var pWasAtk = tWatcher?.GetProperty("WasAttacked", F);
                    var mGetWasAtk = pWasAtk?.GetGetMethod(true);
                    var mSetWasAtk = pWasAtk?.GetSetMethod(true);

                    var mGetLife = _tZXEntity != null ? AccessTools.Method(_tZXEntity, Core.ObfuscatedSymbols.Method_ZXEntity_GetLife, Type.EmptyTypes) : null;
                    var tLife = mGetLife?.ReturnType;
                    var mIsAlive = tLife?.GetProperty("IsAlive", F)?.GetGetMethod(true);

                    var mGetParams = _tZXEntity != null ? AccessTools.Method(_tZXEntity, Core.ObfuscatedSymbols.Method_ZXEntity_GetParams, Type.EmptyTypes) : null;
                    var tParams = mGetParams?.ReturnType;
                    var mWatchRange = tParams?.GetProperty("WatchRange", F)?.GetGetMethod(true);
                    var mCanJump = tParams?.GetProperty("CanJump", F)?.GetGetMethod(true);
                    var mCanAvoid = tParams?.GetProperty("CanAvoidOverkill", F)?.GetGetMethod(true);
                    var mWatchInterval = tParams?.GetProperty("EntityWatchInterval", F)?.GetGetMethod(true);
                    var mExtraAtkCmd = tParams?.GetProperty("ExtraAttackCommand", F)?.GetGetMethod(true);
                    var mPriority = _tZXEntity?.GetProperty("TargetPriority", F)?.GetGetMethod(true);
                    var mAtkCmd = _tZXEntity?.GetProperty("CurrentAttackCommand", F)?.GetGetMethod(true);
                    var mRangeBonus = _tZXEntity?.GetProperty("RangeBonus", F)?.GetGetMethod(true);

                    var mCmdParams = tCmd != null ? AccessTools.Method(tCmd, Core.ObfuscatedSymbols.Method_ZXEntity_GetDefaultParams, Type.EmptyTypes) : null;
                    var tCmdP = mCmdParams?.ReturnType;
                    var mActRange = tCmdP?.GetProperty("ActionRange", F)?.GetGetMethod(true);
                    var mMinDist = tCmdP?.GetProperty("MinTargetDistance", F)?.GetGetMethod(true);
                    var mThruWalls = tCmdP?.GetProperty("UsabeThroughWalls", F)?.GetGetMethod(true);

                    var mAtkCC = _tZombie?.GetProperty("AttackCommandCenter", F)?.GetGetMethod(true);
                    var mGetBehComp = _tZXEntity != null ? AccessTools.Method(_tZXEntity, Core.ObfuscatedSymbols.Method_ZXEntity_GetBehaviour, Type.EmptyTypes) : null;
                    var mBehNeedReset = mGetBehComp?.ReturnType != null ? AccessTools.Method(mGetBehComp.ReturnType, Core.ObfuscatedSymbols.Method_CBehaviour_GetPerformFullReset, Type.EmptyTypes) : null;
                    var mGetBeh = mGetBehComp?.ReturnType?.GetProperty("Behaviour", F)?.GetGetMethod(true);
                    var mGetData = mGetBeh?.ReturnType?.GetProperty("Data", F)?.GetGetMethod(true);
                    var mGetCellAct = mGetData?.ReturnType?.GetProperty("CellActivity", F)?.GetGetMethod(true);

                    var mGetMov = _tZXEntity != null ? AccessTools.Method(_tZXEntity, Core.ObfuscatedSymbols.Method_ZXEntity_GetMovable, Type.EmptyTypes) : null;
                    var mGetTargetPos = tMov?.GetProperty("TargetPosition", F)?.GetGetMethod(true);
                    var mNextCell = tMov != null ? AccessTools.Method(tMov, Core.ObfuscatedSymbols.Method_CMovable_GetNextCell, Type.EmptyTypes) : null;

                    if (_tZXEntity == null || _tZombie == null || _tWall == null || tWatcher == null || tCmd == null || tMov == null ||
                        fRawCell == null || mCompEnt == null || mGetWatcher == null || fMask == null || fTargetEnt == null ||
                        mGetWasAtk == null || mSetWasAtk == null || mGetLife == null || mIsAlive == null ||
                        mGetParams == null || mWatchRange == null || mCanJump == null || mCanAvoid == null || mPriority == null ||
                        mAtkCmd == null || mRangeBonus == null || mCmdParams == null || mActRange == null || mMinDist == null ||
                        mThruWalls == null || mAtkCC == null || mGetBehComp == null || mGetBeh == null || mGetData == null ||
                        mGetCellAct == null || mGetMov == null || mGetTargetPos == null || mNextCell == null)
                    {
                        ModLogger.Warn("[Perception] Missing reflected member(s); Stage 4D precomputation disabled.");
                        _metaInit = true;
                        return;
                    }

                    // 1. DXEntity._Cell
                    {
                        var dm = new DynamicMethod("TABCoop_Perc_GetCell", typeof(Point), new[] { typeof(DXEntity) }, typeof(PrecomputedPerceptionManager).Module, true);
                        var il = dm.GetILGenerator();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, fRawCell);
                        il.Emit(OpCodes.Ret);
                        _getRawCell = (Func<DXEntity, Point>)dm.CreateDelegate(typeof(Func<DXEntity, Point>));
                    }
                    // 2. GetWatcher(DXEntity) -> object
                    {
                        var dm = new DynamicMethod("TABCoop_Perc_GetWatcher", typeof(object), new[] { typeof(DXEntity) }, typeof(PrecomputedPerceptionManager).Module, true);
                        var il = dm.GetILGenerator();
                        var lblNull = il.DefineLabel();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Isinst, _tZXEntity);
                        il.Emit(OpCodes.Dup);
                        il.Emit(OpCodes.Brfalse, lblNull);
                        il.Emit(OpCodes.Callvirt, mGetWatcher);
                        il.Emit(OpCodes.Ret);
                        il.MarkLabel(lblNull);
                        il.Emit(OpCodes.Pop);
                        il.Emit(OpCodes.Ldnull);
                        il.Emit(OpCodes.Ret);
                        _getWatcher = (Func<DXEntity, object>)dm.CreateDelegate(typeof(Func<DXEntity, object>));
                    }
                    // 3. GetWatcherMask(object) -> uint
                    {
                        var dm = new DynamicMethod("TABCoop_Perc_GetMask", typeof(uint), new[] { typeof(object) }, typeof(PrecomputedPerceptionManager).Module, true);
                        var il = dm.GetILGenerator();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Castclass, tWatcher);
                        il.Emit(OpCodes.Ldfld, fMask);
                        il.Emit(OpCodes.Ret);
                        _getWatcherMask = (Func<object, uint>)dm.CreateDelegate(typeof(Func<object, uint>));
                    }
                    // 4. GetWatcherTarget(object) -> DXEntity
                    {
                        var dm = new DynamicMethod("TABCoop_Perc_GetTarget", typeof(DXEntity), new[] { typeof(object) }, typeof(PrecomputedPerceptionManager).Module, true);
                        var il = dm.GetILGenerator();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Castclass, tWatcher);
                        il.Emit(OpCodes.Ldfld, fTargetEnt);
                        il.Emit(OpCodes.Ret);
                        _getWatcherTarget = (Func<object, DXEntity>)dm.CreateDelegate(typeof(Func<object, DXEntity>));
                    }
                    // 5. SetWatcherTarget(object, DXEntity)
                    {
                        var dm = new DynamicMethod("TABCoop_Perc_SetTarget", typeof(void), new[] { typeof(object), typeof(DXEntity) }, typeof(PrecomputedPerceptionManager).Module, true);
                        var il = dm.GetILGenerator();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Castclass, tWatcher);
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Isinst, _tZXEntity);
                        il.Emit(OpCodes.Stfld, fTargetEnt);
                        il.Emit(OpCodes.Ret);
                        _setWatcherTarget = (Action<object, DXEntity>)dm.CreateDelegate(typeof(Action<object, DXEntity>));
                    }
                    // 6. GetWatcherWasAttacked / SetWatcherWasAttacked
                    {
                        var dm = new DynamicMethod("TABCoop_Perc_GetWasAtk", typeof(bool), new[] { typeof(object) }, typeof(PrecomputedPerceptionManager).Module, true);
                        var il = dm.GetILGenerator();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Castclass, tWatcher);
                        il.Emit(OpCodes.Callvirt, mGetWasAtk);
                        il.Emit(OpCodes.Ret);
                        _getWatcherWasAttacked = (Func<object, bool>)dm.CreateDelegate(typeof(Func<object, bool>));

                        var dm2 = new DynamicMethod("TABCoop_Perc_SetWasAtk", typeof(void), new[] { typeof(object), typeof(bool) }, typeof(PrecomputedPerceptionManager).Module, true);
                        var il2 = dm2.GetILGenerator();
                        il2.Emit(OpCodes.Ldarg_0);
                        il2.Emit(OpCodes.Castclass, tWatcher);
                        il2.Emit(OpCodes.Ldarg_1);
                        il2.Emit(OpCodes.Callvirt, mSetWasAtk);
                        il2.Emit(OpCodes.Ret);
                        _setWatcherWasAttacked = (Action<object, bool>)dm2.CreateDelegate(typeof(Action<object, bool>));
                    }
                    // 7. GetCompEntity(object) -> DXEntity
                    {
                        var dm = new DynamicMethod("TABCoop_Perc_CompEnt", typeof(DXEntity), new[] { typeof(object) }, typeof(PrecomputedPerceptionManager).Module, true);
                        var il = dm.GetILGenerator();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Castclass, typeof(DXComponent));
                        il.Emit(OpCodes.Callvirt, mCompEnt);
                        il.Emit(OpCodes.Ret);
                        _getCompEntity = (Func<object, DXEntity>)dm.CreateDelegate(typeof(Func<object, DXEntity>));
                    }
                    // 8. IsLifeAlive(DXEntity) -> bool
                    {
                        var dm = new DynamicMethod("TABCoop_Perc_IsAlive", typeof(bool), new[] { typeof(DXEntity) }, typeof(PrecomputedPerceptionManager).Module, true);
                        var il = dm.GetILGenerator();
                        var lblPopFalse = il.DefineLabel();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Isinst, _tZXEntity);
                        il.Emit(OpCodes.Dup);
                        il.Emit(OpCodes.Brfalse, lblPopFalse);
                        il.Emit(OpCodes.Callvirt, mGetLife);
                        il.Emit(OpCodes.Dup);
                        il.Emit(OpCodes.Brfalse, lblPopFalse);
                        il.Emit(OpCodes.Callvirt, mIsAlive);
                        il.Emit(OpCodes.Ret);
                        il.MarkLabel(lblPopFalse);
                        il.Emit(OpCodes.Pop);
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ret);
                        _isLifeAlive = (Func<DXEntity, bool>)dm.CreateDelegate(typeof(Func<DXEntity, bool>));
                    }
                    // 9. GetWatcherConfig
                    {
                        var dm = new DynamicMethod("TABCoop_Perc_Cfg", typeof(bool),
                            new[]
                            {
                                typeof(DXEntity),
                                typeof(float).MakeByRefType(),
                                typeof(bool).MakeByRefType(),
                                typeof(bool).MakeByRefType(),
                                typeof(int).MakeByRefType(),
                                typeof(object).MakeByRefType(),
                                typeof(int).MakeByRefType(),
                                typeof(int).MakeByRefType(),
                                typeof(bool).MakeByRefType()
                            },
                            typeof(PrecomputedPerceptionManager).Module, true);
                        var il = dm.GetILGenerator();
                        var locZx = il.DeclareLocal(_tZXEntity);
                        var locP = il.DeclareLocal(tParams);
                        var lblFail = il.DefineLabel();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Isinst, _tZXEntity);
                        il.Emit(OpCodes.Stloc, locZx);
                        il.Emit(OpCodes.Ldloc, locZx);
                        il.Emit(OpCodes.Brfalse, lblFail);
                        il.Emit(OpCodes.Ldloc, locZx);
                        il.Emit(OpCodes.Callvirt, mGetParams);
                        il.Emit(OpCodes.Stloc, locP);
                        il.Emit(OpCodes.Ldloc, locP);
                        il.Emit(OpCodes.Brfalse, lblFail);

                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldloc, locP);
                        il.Emit(OpCodes.Callvirt, mWatchRange);
                        il.Emit(OpCodes.Conv_R4);
                        il.Emit(OpCodes.Stind_R4);

                        il.Emit(OpCodes.Ldarg_2);
                        il.Emit(OpCodes.Ldloc, locP);
                        il.Emit(OpCodes.Callvirt, mCanJump);
                        il.Emit(OpCodes.Stind_I1);

                        il.Emit(OpCodes.Ldarg_3);
                        il.Emit(OpCodes.Ldloc, locP);
                        il.Emit(OpCodes.Callvirt, mCanAvoid);
                        il.Emit(OpCodes.Stind_I1);

                        il.Emit(OpCodes.Ldarg_S, (byte)4);
                        il.Emit(OpCodes.Ldloc, locZx);
                        il.Emit(OpCodes.Callvirt, mPriority);
                        il.Emit(OpCodes.Stind_I4);

                        il.Emit(OpCodes.Ldarg_S, (byte)5);
                        il.Emit(OpCodes.Ldloc, locZx);
                        il.Emit(OpCodes.Callvirt, mAtkCmd);
                        il.Emit(OpCodes.Stind_Ref);

                        il.Emit(OpCodes.Ldarg_S, (byte)6);
                        il.Emit(OpCodes.Ldloc, locZx);
                        il.Emit(OpCodes.Callvirt, mRangeBonus);
                        il.Emit(OpCodes.Stind_I4);

                        il.Emit(OpCodes.Ldarg_S, (byte)7);
                        if (mWatchInterval != null)
                        {
                            il.Emit(OpCodes.Ldloc, locP);
                            il.Emit(OpCodes.Callvirt, mWatchInterval);
                        }
                        else
                        {
                            il.Emit(OpCodes.Ldc_I4_1);
                        }
                        il.Emit(OpCodes.Stind_I4);

                        il.Emit(OpCodes.Ldarg_S, (byte)8);
                        if (mExtraAtkCmd != null)
                        {
                            il.Emit(OpCodes.Ldloc, locP);
                            il.Emit(OpCodes.Callvirt, mExtraAtkCmd);
                            il.Emit(OpCodes.Ldnull);
                            il.Emit(OpCodes.Cgt_Un);
                        }
                        else
                        {
                            il.Emit(OpCodes.Ldc_I4_1);
                        }
                        il.Emit(OpCodes.Stind_I1);

                        il.Emit(OpCodes.Ldc_I4_1);
                        il.Emit(OpCodes.Ret);
                        il.MarkLabel(lblFail);
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ret);
                        _getWatcherConfig = (GetWatcherConfigDel)dm.CreateDelegate(typeof(GetWatcherConfigDel));
                    }
                    // 9b. IsBehaviourWaiting(DXEntity, double gameTime) -> bool (uses skipVisibility=true for internal CurrentFixedNode)
                    var mGetCurFixed = typeof(DXBehaviourData).GetProperty("CurrentFixedNode", F)?.GetGetMethod(true);
                    var mNodeName = typeof(DXNode).GetProperty("Name", F)?.GetGetMethod(true);
                    var mWaitDur = typeof(DXBehaviourData).GetProperty("WaitDuration", F)?.GetGetMethod(true);
                    var mWaitStart = typeof(DXBehaviourData).GetProperty("WaitStart", F)?.GetGetMethod(true);
                    var mOptHasVal = typeof(double?).GetProperty("HasValue")?.GetGetMethod();
                    var mOptGetVal = typeof(double?).GetProperty("Value")?.GetGetMethod();
                    var mStrEq = typeof(string).GetMethod("Equals", new[] { typeof(string), typeof(string), typeof(StringComparison) });
                    if (typeof(DXBehaviourData).IsAssignableFrom(mGetData.ReturnType)
                        && mGetCurFixed != null && mNodeName != null && mWaitDur != null
                        && mWaitStart != null && mOptHasVal != null && mOptGetVal != null && mStrEq != null)
                    {
                        var dm = new DynamicMethod("TABCoop_Perc_IsWaiting", typeof(bool),
                            new[] { typeof(DXEntity), typeof(double) }, typeof(PrecomputedPerceptionManager).Module, skipVisibility: true);
                        var il = dm.GetILGenerator();
                        var locComp = il.DeclareLocal(mGetBehComp.ReturnType);
                        var locData = il.DeclareLocal(typeof(DXBehaviourData));
                        var locNode = il.DeclareLocal(typeof(DXNode));
                        var locDur = il.DeclareLocal(typeof(int));
                        var locWs = il.DeclareLocal(typeof(double?));
                        var lblPopFalse = il.DefineLabel();
                        var lblFalse = il.DefineLabel();

                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Isinst, _tZXEntity);
                        il.Emit(OpCodes.Dup);
                        il.Emit(OpCodes.Brfalse, lblPopFalse);
                        il.Emit(OpCodes.Callvirt, mGetBehComp);
                        il.Emit(OpCodes.Stloc, locComp);
                        il.Emit(OpCodes.Ldloc, locComp);
                        il.Emit(OpCodes.Brfalse, lblFalse);
                        if (mBehNeedReset != null)
                        {
                            il.Emit(OpCodes.Ldloc, locComp);
                            il.Emit(OpCodes.Callvirt, mBehNeedReset);
                            il.Emit(OpCodes.Brtrue, lblFalse);
                        }
                        il.Emit(OpCodes.Ldloc, locComp);
                        il.Emit(OpCodes.Callvirt, mGetBeh);
                        il.Emit(OpCodes.Dup);
                        il.Emit(OpCodes.Brfalse, lblPopFalse);
                        il.Emit(OpCodes.Callvirt, mGetData);
                        il.Emit(OpCodes.Isinst, typeof(DXBehaviourData));
                        il.Emit(OpCodes.Stloc, locData);
                        il.Emit(OpCodes.Ldloc, locData);
                        il.Emit(OpCodes.Brfalse, lblFalse);

                        il.Emit(OpCodes.Ldloc, locData);
                        il.Emit(OpCodes.Callvirt, mWaitDur);
                        il.Emit(OpCodes.Stloc, locDur);
                        il.Emit(OpCodes.Ldloc, locDur);
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ble_S, lblFalse);

                        il.Emit(OpCodes.Ldloc, locData);
                        il.Emit(OpCodes.Callvirt, mGetCurFixed);
                        il.Emit(OpCodes.Stloc, locNode);
                        il.Emit(OpCodes.Ldloc, locNode);
                        il.Emit(OpCodes.Brfalse_S, lblFalse);

                        il.Emit(OpCodes.Ldloc, locData);
                        il.Emit(OpCodes.Callvirt, mWaitStart);
                        il.Emit(OpCodes.Stloc, locWs);
                        il.Emit(OpCodes.Ldloca, locWs);
                        il.Emit(OpCodes.Call, mOptHasVal);
                        il.Emit(OpCodes.Brfalse_S, lblFalse);

                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldloca, locWs);
                        il.Emit(OpCodes.Call, mOptGetVal);
                        il.Emit(OpCodes.Ldloc, locDur);
                        il.Emit(OpCodes.Conv_R8);
                        il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Bge_Un_S, lblFalse);

                        il.Emit(OpCodes.Ldloc, locNode);
                        il.Emit(OpCodes.Callvirt, mNodeName);
                        il.Emit(OpCodes.Ldstr, "Wait");
                        il.Emit(OpCodes.Ldc_I4, (int)StringComparison.Ordinal);
                        il.Emit(OpCodes.Call, mStrEq);
                        il.Emit(OpCodes.Ret);

                        il.MarkLabel(lblPopFalse);
                        il.Emit(OpCodes.Pop);
                        il.MarkLabel(lblFalse);
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ret);
                        _isBehaviourWaiting = (Func<DXEntity, double, bool>)dm.CreateDelegate(typeof(Func<DXEntity, double, bool>));
                    }
                    // 10. GetAtkCmdParams
                    {
                        var dm = new DynamicMethod("TABCoop_Perc_AtkCmd", typeof(bool),
                            new[] { typeof(object), typeof(float).MakeByRefType(), typeof(float).MakeByRefType(), typeof(bool).MakeByRefType() },
                            typeof(PrecomputedPerceptionManager).Module, true);
                        var il = dm.GetILGenerator();
                        var locP = il.DeclareLocal(tCmdP);
                        var lblNullPop = il.DefineLabel();
                        var lblNull = il.DefineLabel();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Isinst, tCmd);
                        il.Emit(OpCodes.Dup);
                        il.Emit(OpCodes.Brfalse, lblNullPop);
                        il.Emit(OpCodes.Callvirt, mCmdParams);
                        il.Emit(OpCodes.Stloc, locP);
                        il.Emit(OpCodes.Ldloc, locP);
                        il.Emit(OpCodes.Brfalse, lblNull);

                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldloc, locP);
                        il.Emit(OpCodes.Callvirt, mActRange);
                        il.Emit(OpCodes.Stind_R4);

                        il.Emit(OpCodes.Ldarg_2);
                        il.Emit(OpCodes.Ldloc, locP);
                        il.Emit(OpCodes.Callvirt, mMinDist);
                        il.Emit(OpCodes.Stind_R4);

                        il.Emit(OpCodes.Ldarg_3);
                        il.Emit(OpCodes.Ldloc, locP);
                        il.Emit(OpCodes.Callvirt, mThruWalls);
                        il.Emit(OpCodes.Stind_I1);

                        il.Emit(OpCodes.Ldc_I4_1);
                        il.Emit(OpCodes.Ret);
                        il.MarkLabel(lblNullPop);
                        il.Emit(OpCodes.Pop);
                        il.MarkLabel(lblNull);
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ret);
                        _getAtkCmdParams = (GetAtkCmdParamsDel)dm.CreateDelegate(typeof(GetAtkCmdParamsDel));
                    }
                    // 11. CallGetBlockerWall — route through deterministic ID tie-broken replacement instead of
                    // unpatched CEntityWatcher.GetWallInRoute so precomputed perception matches live UpdateWatch bit-for-bit.
                    _callGetBlockerWall = (w, pt, radius) =>
                        CEntityWatcherDeterministicSortPatch.FindDefensiveStructureDeterministic(w as DXComponent, pt, radius);
                    // 12. HasZombieWallCheckCond
                    {
                        var dm = new DynamicMethod("TABCoop_Perc_ZWallCond", typeof(bool), new[] { typeof(DXEntity) }, typeof(PrecomputedPerceptionManager).Module, true);
                        var il = dm.GetILGenerator();
                        var locZ = il.DeclareLocal(_tZombie);
                        var locCa = il.DeclareLocal(typeof(Point?));
                        var mHasVal = typeof(Point?).GetProperty("HasValue").GetGetMethod();
                        var lblTrue = il.DefineLabel();
                        var lblPopFalse = il.DefineLabel();
                        var lblFalse = il.DefineLabel();

                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Isinst, _tZombie);
                        il.Emit(OpCodes.Stloc, locZ);
                        il.Emit(OpCodes.Ldloc, locZ);
                        il.Emit(OpCodes.Brfalse, lblFalse);
                        il.Emit(OpCodes.Ldloc, locZ);
                        il.Emit(OpCodes.Callvirt, mAtkCC);
                        il.Emit(OpCodes.Brtrue, lblTrue);
                        il.Emit(OpCodes.Ldloc, locZ);
                        il.Emit(OpCodes.Callvirt, mGetBehComp);
                        il.Emit(OpCodes.Dup);
                        il.Emit(OpCodes.Brfalse, lblPopFalse);
                        il.Emit(OpCodes.Callvirt, mGetBeh);
                        il.Emit(OpCodes.Dup);
                        il.Emit(OpCodes.Brfalse, lblPopFalse);
                        il.Emit(OpCodes.Callvirt, mGetData);
                        il.Emit(OpCodes.Dup);
                        il.Emit(OpCodes.Brfalse, lblPopFalse);
                        il.Emit(OpCodes.Callvirt, mGetCellAct);
                        il.Emit(OpCodes.Stloc, locCa);
                        il.Emit(OpCodes.Ldloca, locCa);
                        il.Emit(OpCodes.Call, mHasVal);
                        il.Emit(OpCodes.Ret);
                        il.MarkLabel(lblTrue);
                        il.Emit(OpCodes.Ldc_I4_1);
                        il.Emit(OpCodes.Ret);
                        il.MarkLabel(lblPopFalse);
                        il.Emit(OpCodes.Pop);
                        il.MarkLabel(lblFalse);
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ret);
                        _hasZombieWallCheckCond = (Func<DXEntity, bool>)dm.CreateDelegate(typeof(Func<DXEntity, bool>));
                    }
                    // 13. TryGetMovableTargetPointF
                    {
                        var dm = new DynamicMethod("TABCoop_Perc_MovTarget", typeof(bool),
                            new[] { typeof(DXEntity), typeof(PointF).MakeByRefType() }, typeof(PrecomputedPerceptionManager).Module, true);
                        var il = dm.GetILGenerator();
                        var locMov = il.DeclareLocal(tMov);
                        var locTp = il.DeclareLocal(typeof(PointF?));
                        var locNc = il.DeclareLocal(typeof(Point?));
                        var mPfHasVal = typeof(PointF?).GetProperty("HasValue").GetGetMethod();
                        var mPfVal = typeof(PointF?).GetProperty("Value").GetGetMethod();
                        var mPtHasVal = typeof(Point?).GetProperty("HasValue").GetGetMethod();
                        var mPtVal = typeof(Point?).GetProperty("Value").GetGetMethod();
                        var mCellCenter = typeof(DXWorldGrid).GetMethod("PointFromCell_Center", new[] { typeof(Point) });
                        var lblPopFalse = il.DefineLabel();
                        var lblFalse = il.DefineLabel();
                        var lblUseCell = il.DefineLabel();

                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Isinst, _tZXEntity);
                        il.Emit(OpCodes.Dup);
                        il.Emit(OpCodes.Brfalse, lblPopFalse);
                        il.Emit(OpCodes.Callvirt, mGetMov);
                        il.Emit(OpCodes.Stloc, locMov);
                        il.Emit(OpCodes.Ldloc, locMov);
                        il.Emit(OpCodes.Brfalse, lblFalse);
                        il.Emit(OpCodes.Ldloc, locMov);
                        il.Emit(OpCodes.Callvirt, mGetTargetPos);
                        il.Emit(OpCodes.Stloc, locTp);
                        il.Emit(OpCodes.Ldloca, locTp);
                        il.Emit(OpCodes.Call, mPfHasVal);
                        il.Emit(OpCodes.Brfalse, lblFalse);
                        il.Emit(OpCodes.Ldloc, locMov);
                        il.Emit(OpCodes.Callvirt, mNextCell);
                        il.Emit(OpCodes.Stloc, locNc);
                        il.Emit(OpCodes.Ldloca, locNc);
                        il.Emit(OpCodes.Call, mPtHasVal);
                        il.Emit(OpCodes.Brtrue, lblUseCell);

                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldloca, locTp);
                        il.Emit(OpCodes.Call, mPfVal);
                        il.Emit(OpCodes.Stobj, typeof(PointF));
                        il.Emit(OpCodes.Ldc_I4_1);
                        il.Emit(OpCodes.Ret);

                        il.MarkLabel(lblUseCell);
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldloca, locNc);
                        il.Emit(OpCodes.Call, mPtVal);
                        il.Emit(OpCodes.Call, mCellCenter);
                        il.Emit(OpCodes.Stobj, typeof(PointF));
                        il.Emit(OpCodes.Ldc_I4_1);
                        il.Emit(OpCodes.Ret);

                        il.MarkLabel(lblPopFalse);
                        il.Emit(OpCodes.Pop);
                        il.MarkLabel(lblFalse);
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ret);
                        _tryGetMovableTargetPointF = (TryGetMovableTargetDel)dm.CreateDelegate(typeof(TryGetMovableTargetDel));
                    }
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[Perception] EnsureMeta failed (Stage 4D fallback to vanilla): {ex.Message}");
                    _getWatcher = null;
                }
                finally
                {
                    _metaInit = true;
                }
            }
        }

        internal static void Invalidate()
        {
            _watchWindowActive = false;
            _builtSimTick = -1;
            _builtLevel = null;
            _snapCount = 0;
            _midTickDirtyCount = 0;
            _allMidTickDirty = false;
            _curTickNonSkippedWatchCalls = 0;
            _prevTickNonSkippedWatchCalls = 0;
            _demandPrecomputeActive = false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void RecordNonSkippedWatchCall(object watcher)
        {
            // Exclude camera-culled local cosmetic entities (0x8000... Colonists/Ravens) so the demand gate
            // never diverges across peers with different camera viewports.
            DXEntity ent = (watcher as DXComponent)?.Entity;
            if (ent == null || (ent.ID & 0x8000000000000000UL) != 0UL)
                return;
            Interlocked.Increment(ref _curTickNonSkippedWatchCalls);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void EndWatchWindow()
        {
            _watchWindowActive = false;
            SwarmAlgorithmicOptManager.EndPlayerWatchWindow();
        }

        private static readonly object _midTickDirtyLock = new object();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void NotifyEntityGridOrMaskMutated(DXEntity e)
        {
            if (!_watchWindowActive || e == null || _tZombie == null || _tZXEntity == null)
                return;
            if (_tZombie.IsInstanceOfType(e) || !_tZXEntity.IsInstanceOfType(e))
                return;
            // Pure non-physical VFX (e.g. CInflamable.Fire) have BodyCategoryMask == 0u and cannot
            // be watched by zombies or block LOS; skipping them avoids noise from burning zombies in Zone-0.
            if (e._BodyCategoryMask == 0u)
                return;
            if (_allMidTickDirty) return;

            int minX, minY, maxX, maxY;
            if (e.IsOneCellSize)
            {
                Point cell = _getRawCell != null ? _getRawCell(e) : e.Cell;
                minX = maxX = cell.X;
                minY = maxY = cell.Y;
            }
            else
            {
                Rectangle area = e.CellArea;
                minX = area.Left;
                minY = area.Top;
                maxX = area.Right - 1;
                maxY = area.Bottom - 1;
            }
            AddDirtyBox(minX, minY, maxX, maxY);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void NotifyPointMutated(DXEntity e, PointF newPos)
        {
            if (!_watchWindowActive || e == null || _tZombie == null || _tZXEntity == null)
                return;
            if (_tZombie.IsInstanceOfType(e) || !_tZXEntity.IsInstanceOfType(e))
                return;
            if (e._BodyCategoryMask == 0u)
                return;
            if (_allMidTickDirty) return;

            Point newCell = DXWorldGrid.CellFromPoint(newPos);
            if (e.IsOneCellSize)
            {
                AddDirtyBox(newCell.X, newCell.Y, newCell.X, newCell.Y);
            }
            else
            {
                int w = Math.Max(1, (int)Math.Ceiling(e.Width));
                int h = Math.Max(1, (int)Math.Ceiling(e.Height));
                AddDirtyBox(newCell.X - w, newCell.Y - h, newCell.X + w, newCell.Y + h);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void AddDirtyBox(int minX, int minY, int maxX, int maxY)
        {
            lock (_midTickDirtyLock)
            {
                if (_allMidTickDirty) return;
                int idx = _midTickDirtyCount;
                if (idx >= MaxExactDirtyBoxes)
                {
                    Volatile.Write(ref _allMidTickDirty, true);
                    return;
                }
                _midTickDirtyBoxes[idx] = new DirtyCellBox { MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY };
                Volatile.Write(ref _midTickDirtyCount, idx + 1);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsMidTickDirtyNear(int cellX, int cellY, float watchRange)
        {
            if (Volatile.Read(ref _allMidTickDirty)) return true;
            int count = Volatile.Read(ref _midTickDirtyCount);
            if (count == 0) return false;
            int rPad = (int)Math.Ceiling(watchRange) + 4;
            for (int i = 0; i < count; i++)
            {
                DirtyCellBox b = _midTickDirtyBoxes[i];
                if (cellX >= b.MinX - rPad && cellX <= b.MaxX + rPad && cellY >= b.MinY - rPad && cellY <= b.MaxY + rPad)
                    return true;
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static DXEntity ResolveWatcherOutcome(
            object watcher, DXEntity entity, DXEntity cand, bool canJump, out bool earlyNullReturn)
        {
            if (cand != null)
            {
                DXObject so = cand.SceneObject;
                if (so == null || so.Scene == null || !_isLifeAlive(cand))
                {
                    earlyNullReturn = true;
                    return null;
                }
                earlyNullReturn = false;
                if (!canJump && !entity.Position.InRange(cand.Position, 0.5f))
                {
                    // Initialize and clear [ThreadStatic] _CurrentEntitiesAtCellList before FirstEntityAtCellArea
                    // (vanilla DXWorldGrid.FirstEntityAtCellArea omits InitThreadStaticEntitiesAtCellList).
                    DXWorldGrid.EntitiesAtCell(-1, -1);
                    DXEntity blocker = _callGetBlockerWall(watcher, cand.Position, (int)entity.Width + 3);
                    if (blocker != null)
                        return blocker;
                }
                return cand;
            }
            earlyNullReturn = false;
            return null;
        }

        internal static void PrecomputeForTick(DXGame game)
        {
            _prevTickNonSkippedWatchCalls = _curTickNonSkippedWatchCalls;
            _curTickNonSkippedWatchCalls = 0;
            if (_demandPrecomputeActive)
            {
                if (_prevTickNonSkippedWatchCalls < DemandDeactivateThreshold)
                    _demandPrecomputeActive = false;
            }
            else if (_prevTickNonSkippedWatchCalls >= DemandActivateThreshold)
            {
                _demandPrecomputeActive = true;
            }

            _midTickDirtyCount = 0;
            _allMidTickDirty = false;
            _watchWindowActive = false;

            if (!_demandPrecomputeActive || Testing.TestHarnessConfig.DisablePerceptionPrecompute || game == null || LockstepClock.LoadingLevel)
            {
                _builtSimTick = -1;
                return;
            }

            EnsureMeta();

            int workers = Testing.TestHarnessConfig.ParallelWorkers;
            if (workers <= 1 || _getWatcher == null || !ActiveUpdateEntityManager.TryGetActiveSnapshot(out List<DXEntity> active, out int count))
            {
                _builtSimTick = -1;
                return;
            }

            var level = DXLevel.Current;
            if (level == null || !ZombieWatcherCoarseGrid.IsReadyForCurrentTick() || count <= 0)
            {
                _builtSimTick = -1;
                return;
            }

            if (_entries.Length < count)
            {
                int newCap = Math.Max(count, _entries.Length * 2);
                _entries = new PrecomputedEntry[newCap];
            }

            int simTick = game.IAIterationInt;
            double gameTime = game.GameTime;
            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive;
            long t0 = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            long builtCount = 0;

            if (workers > 8) workers = 8;
            int chunkCount = count < 512 ? 1 : Math.Min(workers * 4, 32);

            if (chunkCount <= 1)
            {
                builtCount = PrecomputeRange(active, 0, count, simTick, gameTime);
            }
            else
            {
                SimWorkerPool.Shared.RunChunks(chunkCount, workers, chunk =>
                {
                    int start = (int)(((long)count * chunk) / chunkCount);
                    int end = (int)(((long)count * (chunk + 1)) / chunkCount);
                    if (start < end)
                    {
                        long c = PrecomputeRange(active, start, end, simTick, gameTime);
                        if (samplePerf && c != 0)
                            Interlocked.Add(ref builtCount, c);
                    }
                });
            }

            _snapCount = count;
            _builtSimTick = simTick;
            _builtLevel = level;
            _watchWindowActive = true;

            if (samplePerf)
            {
                DeterministicSandboxPatches.DiagTickPrecompTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                DeterministicSandboxPatches.DiagTickPrecompBuilt += builtCount;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsWatchIntervalGateDue(int simTick, int hashCode, Point rawCell, int watchInterval)
        {
            if (watchInterval <= 1)
                return true;
            int num = ZombieWatcherCoarseGrid.IsAreaEmptyAroundZombie(rawCell.X, rawCell.Y, 15.0f) ? 5 : 1;
            int iter1 = num * watchInterval;
            int half1 = iter1 >> 1;
            if (half1 <= 1 || ((simTick + hashCode) % half1) == 0)
                return true;
            int half2 = (iter1 << 1) >> 1;
            return half2 <= 1 || ((simTick + hashCode) % half2) == 0;
        }

        private static long PrecomputeRange(List<DXEntity> active, int start, int end, int simTick, double gameTime)
        {
            long built = 0;
            PrecomputedEntry[] entries = _entries;
            Type tZombie = _tZombie;

            for (int i = start; i < end; i++)
            {
                DXEntity e = active[i];
                if (e == null || e.Disposed || (e.Flags & DXEntity.DXEntityFlags.FreeingToPool) != 0 || !tZombie.IsInstanceOfType(e))
                    continue;

                // Gate 1: CBehaviour.OnUpdate returns immediately when !IsIAFrameModule(4) => ((simTick + HashCode) % 2) != 0.
                int hashCode = e.HashCode;
                if (((simTick + hashCode) & 1) != 0)
                    continue;

                Point rawCell = _getRawCell(e);
                // Gate 2: Skip zombies whose CBehaviour is skipped this tick by Stage 5A Dormancy or Stage 5B LOD.
                if (ZombieSimulationLodManager.WillZombieSkipBehaviourInPrecompute(e, rawCell, simTick))
                    continue;

                object watcher = _getWatcher(e);
                if (watcher == null || _getWatcherMask(watcher) != 0x8000u)
                    continue;

                if (_getWatcherWasAttacked(watcher))
                    continue;

                if (!_getWatcherConfig(
                    e,
                    out float watchRangeBase,
                    out bool canJump,
                    out bool canAvoidOverkill,
                    out int priority,
                    out object atkCmd,
                    out int rangeBonus,
                    out int watchInterval,
                    out bool hasExtraAtkCmd))
                {
                    continue;
                }
                if (canAvoidOverkill || priority != 0)
                    continue;

                DXEntity prevTarget = _getWatcherTarget(watcher);
                float watchRange = watchRangeBase + rangeBonus;
                if (prevTarget == null && ZombieWatcherCoarseGrid.IsAreaEmptyAroundZombie(rawCell.X, rawCell.Y, watchRange))
                    continue;

                // Gate 3: Zombies without an existing target (and without ExtraAttackCommand such as Harpy jump)
                // can only reach UpdateWatch via ZXBehaviour's WatchIntervalGate (mult=1 or mult=2).
                if (prevTarget == null && !hasExtraAtkCmd && !IsWatchIntervalGateDue(simTick, hashCode, rawCell, watchInterval))
                    continue;

                // Gate 4: Zombies currently parked inside an active DXBehaviour<BData>.Wait() node (e.g., mid-swing
                // melee attack animation or roam pause) return IARes.Running immediately without calling UpdateWatch.
                if (_isBehaviourWaiting != null && _isBehaviourWaiting(e, gameTime))
                    continue;

                if (!_isLifeAlive(e))
                    continue;

                float actionRange = watchRange;
                float minDist = 0f;
                uint opaqueMask = 2u;
                if (atkCmd != null && _getAtkCmdParams(atkCmd, out float actRangeBase, out float cmdMinDist, out bool thruWalls))
                {
                    float r = actRangeBase + rangeBonus;
                    if (r < actionRange) actionRange = r;
                    minDist = cmdMinDist > 0f ? cmdMinDist : 0f;
                    if (!thruWalls) opaqueMask = 6146u;
                }

                PointF pos = e.Position;
                DXEntity candFalse = DXWorldGrid.GetNearestVisibleEntityAtPoint(pos, watchRange, 0x8000u, opaqueMask, minDist);
                DXEntity resFalse = ResolveWatcherOutcome(watcher, e, candFalse, canJump, out bool earlyNullFalse);

                DXEntity resTrue;
                bool earlyNullTrue;
                if (actionRange < watchRange && candFalse != null)
                {
                    DXEntity candTrue = DXWorldGrid.GetNearestVisibleEntityAtPoint(pos, actionRange, 0x8000u, opaqueMask, minDist);
                    resTrue = ResolveWatcherOutcome(watcher, e, candTrue, canJump, out earlyNullTrue);
                }
                else
                {
                    resTrue = resFalse;
                    earlyNullTrue = earlyNullFalse;
                }

                entries[i] = new PrecomputedEntry
                {
                    SimTick = simTick,
                    Watcher = watcher,
                    SnapPos = pos,
                    SnapCell = rawCell,
                    SnapPrevTarget = prevTarget,
                    SnapAttackCmd = atkCmd,
                    SnapRangeBonus = rangeBonus,
                    WatchRange = watchRange,
                    CanJump = canJump,
                    EarlyNullReturnFalse = earlyNullFalse,
                    EarlyNullReturnTrue = earlyNullTrue,
                    TargetFalse = resFalse,
                    TargetTrue = resTrue
                };
                built++;
            }
            return built;
        }

        internal static bool TryApplyPrecomputed(object watcher, bool onlyActionRange)
        {
            if (!_watchWindowActive || _getCompEntity == null || _tZombie == null)
                return false;

            var game = DXGame.Current;
            var level = DXLevel.Current;
            if (game == null || level == null || !ReferenceEquals(_builtLevel, level) || _builtSimTick != game.IAIterationInt)
                return false;

            DXEntity entity = _getCompEntity(watcher);
            if (entity == null || entity.Disposed || (entity.Flags & DXEntity.DXEntityFlags.FreeingToPool) != 0 || !_tZombie.IsInstanceOfType(entity))
                return false;

            if (!ActiveUpdateEntityManager.TryGetSlot(entity, out int slot) || (uint)slot >= (uint)_snapCount)
                return false;

            ref PrecomputedEntry entry = ref _entries[slot];
            if (entry.SimTick != game.IAIterationInt || !ReferenceEquals(entry.Watcher, watcher))
                return false;

            if (_getWatcherMask(watcher) != 0x8000u || _getWatcherWasAttacked(watcher))
                return false;

            Point rawCell = _getRawCell(entity);
            PointF curPos = entity.Position;
            if (curPos.X != entry.SnapPos.X || curPos.Y != entry.SnapPos.Y || rawCell.X != entry.SnapCell.X || rawCell.Y != entry.SnapCell.Y)
                return false;

            if (!_getWatcherConfig(entity, out _, out bool curCanJump, out bool curCanAvoid, out int curPrio, out object curAtkCmd, out int curRangeBonus, out _, out _))
                return false;
            if (curCanAvoid || curPrio != 0 || curCanJump != entry.CanJump || curRangeBonus != entry.SnapRangeBonus || !ReferenceEquals(curAtkCmd, entry.SnapAttackCmd))
                return false;

            DXEntity curPrev = _getWatcherTarget(watcher);
            if (!ReferenceEquals(curPrev, entry.SnapPrevTarget))
                return false;

            if (IsMidTickDirtyNear(rawCell.X, rawCell.Y, entry.WatchRange))
                return false;

            bool earlyNull = onlyActionRange ? entry.EarlyNullReturnTrue : entry.EarlyNullReturnFalse;
            if (earlyNull)
            {
                _setWatcherTarget(watcher, null);
                return true;
            }

            DXEntity target = onlyActionRange ? entry.TargetTrue : entry.TargetFalse;
            if (target != null)
            {
                DXObject so = target.SceneObject;
                if (target.Disposed || so == null || so.Scene == null || !_isLifeAlive(target))
                    return false;

                _setWatcherTarget(watcher, target);
                _setWatcherWasAttacked(watcher, false);
                return true;
            }

            _setWatcherTarget(watcher, null);
            _setWatcherWasAttacked(watcher, false);
            if (!entry.CanJump)
            {
                if (curPrev != null && _tWall.IsInstanceOfType(curPrev) && _isLifeAlive(curPrev))
                {
                    _setWatcherTarget(watcher, curPrev);
                    return true;
                }
                if (_hasZombieWallCheckCond(entity) && _tryGetMovableTargetPointF(entity, out PointF targetPt))
                {
                    DXWorldGrid.EntitiesAtCell(-1, -1);
                    DXEntity blocker = _callGetBlockerWall(watcher, targetPt, 1);
                    if (blocker != null)
                        _setWatcherTarget(watcher, blocker);
                }
            }
            return true;
        }
    }

    [HarmonyPatch]
    public static class PrecomputedWatcherPatch
    {
        public static MethodBase TargetMethod()
        {
            var t = Core.GameBridge.GameAssembly?.GetType(Core.ObfuscatedSymbols.Type_CEntityWatcher);
            return t != null ? AccessTools.Method(t, Core.ObfuscatedSymbols.Method_CEntityWatcher_UpdateWatch, new[] { typeof(bool) }) : null;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        public static bool Prefix(object __instance, bool __0, out long __state)
        {
            // During level loading / InitLevel / ShowScene, DXObject.AddObjectToChildrenList orders scene
            // children with an unstable BinarySearch(_Z) only. Purely decorative Grass_* objects share
            // parent=GRID and shift equal-_Z pivot indices, so Scene.Init -> SetSceneRecursive ->
            // CEntityWatcher.OnSceneAdded() -> UpdateWatch(false) queries a half-populated DXWorldGrid
            // and overwrites _NearestEntityEnemy with load-order garbage that shadows the saved
            // _IDNearestEntityEnemy. Skip UpdateWatch until InitLevel/ShowScene finishes.
            if (LockstepClock.IsDeterministicModeActive && (LockstepClock.LoadingLevel || LockstepClock.InInitLevel))
            {
                __state = 0L;
                return false;
            }

            bool detActive = LockstepClock.IsDeterministicModeActive;
            if (detActive)
                PrecomputedPerceptionManager.RecordNonSkippedWatchCall(__instance);

            bool samplePerf = detActive && DeterministicSandboxPatches.DiagPerfSamplingActive;
            __state = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;

            if (!detActive)
                return true;

            if (TargetOccupancyGrid.TryBypassEmptyWatch(__instance, __0))
            {
                if (samplePerf)
                    Interlocked.Increment(ref DeterministicSandboxPatches.DiagTickWatcherBypassed);
                return false;
            }

            if (PrecomputedPerceptionManager.TryApplyPrecomputed(__instance, __0)
                || SwarmAlgorithmicOptManager.TryApplyPlayerPrecomputed(__instance, __0))
            {
                if (samplePerf)
                    Interlocked.Increment(ref DeterministicSandboxPatches.DiagTickWatcherPrecompHits);
                return false;
            }
            // Ensure [ThreadStatic] _CurrentEntitiesAtCellList is non-null and cleared before vanilla UpdateWatch -> FirstEntityAtCellArea.
            DXWorldGrid.EntitiesAtCell(-1, -1);
            return true;
        }

        [HarmonyPostfix]
        public static void Postfix(long __state)
        {
            if (__state != 0L && DeterministicSandboxPatches.DiagPerfSamplingActive)
            {
                Interlocked.Add(ref DeterministicSandboxPatches.DiagTickWatcherTicks, System.Diagnostics.Stopwatch.GetTimestamp() - __state);
                Interlocked.Increment(ref DeterministicSandboxPatches.DiagTickWatcherCalls);
            }
        }
    }

    [HarmonyPatch(typeof(DXEntity), nameof(DXEntity.OnPoolFree))]
    public static class PerceptionOnPoolFreePatch
    {
        [HarmonyPrefix]
        public static void Prefix(DXEntity __instance)
        {
            if (PrecomputedPerceptionManager.InWatchWindow)
                PrecomputedPerceptionManager.NotifyEntityGridOrMaskMutated(__instance);
            SwarmAlgorithmicOptManager.NotifyPlayerPrecompDirtyEntity(__instance, isDeath: true);
        }
    }

    [HarmonyPatch]
    public static class PerceptionLevelEntityDiedPatch
    {
        public static MethodBase TargetMethod()
        {
            var t = Core.GameBridge.GameAssembly?.GetType("ZX.ZXLevelState");
            return t != null ? AccessTools.Method(t, Core.ObfuscatedSymbols.Method_LevelState_RecordEntityDead, new[] { typeof(DXEntity) }) : null;
        }

        [HarmonyPrefix]
        public static void Prefix(DXEntity __0, out ulong __state)
        {
            __state = LockstepClock.AmbientDamagedEntityId;
            if (__0 != null && (__0.ID & 0x8000000000000000UL) == 0UL)
                LockstepClock.AmbientDamagedEntityId = __0.ID;
            if (PrecomputedPerceptionManager.InWatchWindow)
                PrecomputedPerceptionManager.NotifyEntityGridOrMaskMutated(__0);
            SwarmAlgorithmicOptManager.NotifyPlayerPrecompDirtyEntity(__0, isDeath: true);
            ZombieSimulationLodManager.MarkEntityPreSlotDirty(__0);
            HumanUnitDeathDiag.OnHumanEntityDied(__0);
            Sync.CoopSessionManager.OnSyncedEntityDied(__0);
        }

        [HarmonyFinalizer]
        public static void Finalizer(ulong __state)
        {
            LockstepClock.AmbientDamagedEntityId = __state;
        }
    }

    [HarmonyPatch(typeof(DXWorldGrid), "SetNewCellFor", new[] { typeof(DXEntity) })]
    public static class PerceptionSetNewCellPatch
    {
        [HarmonyPrefix]
        public static void Prefix(DXEntity __0)
        {
            if (PrecomputedPerceptionManager.InWatchWindow)
                PrecomputedPerceptionManager.NotifyEntityGridOrMaskMutated(__0);
            SwarmAlgorithmicOptManager.NotifyPlayerPrecompDirtyEntity(__0, isDeath: false);
            if (LockstepClock.IsDeterministicModeActive && !LockstepClock.LoadingLevel)
                TargetOccupancyGrid.OnEntityAddedToGrid(__0);
        }
    }

    [HarmonyPatch]
    public static class PerceptionEntitySceneChangedPatch
    {
        public static MethodBase TargetMethod() =>
            AccessTools.DeclaredMethod(typeof(DXEntity), "SceneChanged", new[] { typeof(DXScene) });

        [HarmonyPrefix]
        public static void Prefix(DXEntity __instance)
        {
            if (PrecomputedPerceptionManager.InWatchWindow)
                PrecomputedPerceptionManager.NotifyEntityGridOrMaskMutated(__instance);
            SwarmAlgorithmicOptManager.NotifyPlayerPrecompDirtyEntity(__instance, isDeath: false);
            if (LockstepClock.IsDeterministicModeActive && !LockstepClock.LoadingLevel)
                TargetOccupancyGrid.OnEntityAddedToGrid(__instance);
        }
    }

    [HarmonyPatch(typeof(DXEntity), nameof(DXEntity.Position), MethodType.Setter)]
    public static class PerceptionEntitySetPositionPatch
    {
        [HarmonyPrefix]
        public static void Prefix(DXEntity __instance, PointF __0)
        {
            if (LockstepClock.IsDeterministicModeActive && __instance != null && __instance.Position != __0)
            {
                if (LockstepClock.LogicTickActive && (__instance._BodyCategoryMask & ZombieWatcherCoarseGrid.WatchInterestMask) != 0u)
                    ZombieWatcherCoarseGrid.OnEntityPositionChanging(__instance, __0);
                if ((__instance._BodyCategoryMask & TargetOccupancyKernel.TrackedHostileMask) != 0u)
                    TargetOccupancyGrid.OnEntityPositionChanging(__instance, __0);
                if (PrecomputedPerceptionManager.InWatchWindow)
                {
                    PrecomputedPerceptionManager.NotifyEntityGridOrMaskMutated(__instance);
                    PrecomputedPerceptionManager.NotifyPointMutated(__instance, __0);
                }
                SwarmAlgorithmicOptManager.NotifyPlayerPrecompDirtyEntity(__instance, isDeath: false);
                SwarmAlgorithmicOptManager.NotifyPlayerPrecompDirtyPoint(__instance, __0);
            }
        }
    }

    /// <summary>
    /// Lightweight read-only forensic tracer for player Human unit damage and death.
    /// Zero allocation and immediate type-check return on all non-Human entities (zombies, walls, etc.);
    /// never alters RNG, GUIDs, physics, or game state.
    /// </summary>
    internal static class HumanUnitDeathDiag
    {
        private const int RingCap = 32;

        private struct HitRecord
        {
            public int Tick;
            public ulong TargetId;
            public PointF TargetPos;
            public Point TargetCell;
            public ulong AttackerId;
            public string AttackerType;
            public PointF AttackerPos;
            public PointF AttackerBodyPos;
            public bool AttackerVis;
            public float AttackerOpac;
            public bool AttackerSkip;
            public bool AttackerInScene;
            public bool AttackerDormant;
            public bool AttackerKinParked;
            public bool AttackerOffMap;
            public int Damage;
            public float Dist;
        }

        private static readonly object _sync = new object();
        private static readonly HitRecord[] _ring = new HitRecord[RingCap];
        private static int _ringHead;
        private static int _ringCount;
        private static int _deathLogCount;
        private static int _alertLogCount;
        private static int _totalHitCount;
        private static PropertyInfo _lastDmgTypeProp;
        private static Type _lastDmgTypeDecl;
        private static FieldInfo _mapLayersCurrentField;
        private static bool _mapLayersLookupDone;

        internal static int DeathLogCount => Volatile.Read(ref _deathLogCount);
        internal static int AlertLogCount => Volatile.Read(ref _alertLogCount);
        internal static int TotalHitCount => Volatile.Read(ref _totalHitCount);

        internal static void Reset()
        {
            lock (_sync)
            {
                Array.Clear(_ring, 0, _ring.Length);
                _ringHead = 0;
                _ringCount = 0;
            }
            Volatile.Write(ref _deathLogCount, 0);
            Volatile.Write(ref _alertLogCount, 0);
            Volatile.Write(ref _totalHitCount, 0);
        }

        internal static object GetCurrentMapLayersSafe()
        {
            if (!_mapLayersLookupDone)
            {
                _mapLayersLookupDone = true;
                var t = Core.GameBridge.GameAssembly?.GetType(Core.ObfuscatedSymbols.Type_ZXSystemMapLayers);
                if (t != null)
                    _mapLayersCurrentField = t.GetField(Core.ObfuscatedSymbols.Field_MapLayers_Current, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            }
            try { return _mapLayersCurrentField?.GetValue(null); } catch { return null; }
        }

        private static string GetLastDamageTypeName(DXEntity ent)
        {
            object life = Core.GameBridge.GetLifeObject(ent);
            if (life == null) return "noLife";
            Type t = life.GetType();
            if (_lastDmgTypeDecl != t)
            {
                _lastDmgTypeDecl = t;
                _lastDmgTypeProp = t.GetProperty("LastDamageType", BindingFlags.Public | BindingFlags.Instance);
            }
            try { return _lastDmgTypeProp?.GetValue(life)?.ToString() ?? "null"; }
            catch { return "err"; }
        }

        internal static void RecordHumanDamage(object attackerObj, object targetObj, int damage)
        {
            var tHuman = Core.GameBridge.TypeHuman;
            if (tHuman == null || !(targetObj is DXEntity target) || !tHuman.IsInstanceOfType(target))
                return;
            if ((target.ID & 0x8000000000000000UL) != 0UL)
                return;

            var attacker = attackerObj as DXEntity;
            PointF tPos = target.Position;
            PointF aPos = attacker != null ? attacker.Position : PointF.Empty;
            PointF aBodyPos = attacker?.Body != null && attacker.Body.Handle != IntPtr.Zero ? attacker.Body.PhysicPosition : PointF.Empty;
            float dist = attacker != null
                ? (float)Math.Sqrt((aPos.X - tPos.X) * (aPos.X - tPos.X) + (aPos.Y - tPos.Y) * (aPos.Y - tPos.Y))
                : -1f;
            var aSo = attacker?.SceneObject;

            var rec = new HitRecord
            {
                Tick = DXGame.Current?.IAIterationInt ?? -1,
                TargetId = target.ID,
                TargetPos = tPos,
                TargetCell = target.Cell,
                AttackerId = attacker?.ID ?? 0UL,
                AttackerType = attacker != null ? attacker.GetType().Name : "null",
                AttackerPos = aPos,
                AttackerBodyPos = aBodyPos,
                AttackerVis = aSo != null && aSo.Visible,
                AttackerOpac = aSo != null ? aSo.Opacity : -1f,
                AttackerSkip = aSo != null && aSo.SkipRenderingInNextFrame,
                AttackerInScene = attacker != null && attacker.InScene && aSo?.Scene != null,
                AttackerDormant = attacker != null && ZombieSimulationLodManager.IsEntityInDormantBucket(attacker),
                AttackerKinParked = attacker != null && SwarmAlgorithmicOptManager.IsKinematicBodyParked(attacker),
                AttackerOffMap = attacker != null && ZombieSimulationLodManager.IsDormantBodyParkedOffMap(attacker),
                Damage = damage,
                Dist = dist
            };

            lock (_sync)
            {
                _ring[_ringHead] = rec;
                _ringHead = (_ringHead + 1) % RingCap;
                if (_ringCount < RingCap) _ringCount++;
            }
            Interlocked.Increment(ref _totalHitCount);
        }

        internal static void OnHumanEntityDied(DXEntity deadEnt)
        {
            var tHuman = Core.GameBridge.TypeHuman;
            if (tHuman == null || deadEnt == null || !tHuman.IsInstanceOfType(deadEnt))
                return;
            if ((deadEnt.ID & 0x8000000000000000UL) != 0UL)
                return;

            int logIdx = Interlocked.Increment(ref _deathLogCount);
            if (logIdx > 64)
                return;

            try
            {
                var game = DXGame.Current;
                int tick = game?.IAIterationInt ?? -1;
                PointF pos = deadEnt.Position;
                PointF lastPos = deadEnt.LastPosition;
                Point cell = deadEnt.Cell;
                bool existCell = DXWorldGrid.ExistCell(cell);
                PointF bodyPos = deadEnt.Body != null && deadEnt.Body.Handle != IntPtr.Zero ? deadEnt.Body.PhysicPosition : PointF.Empty;
                var so = deadEnt.SceneObject;
                string lastDmg = GetLastDamageTypeName(deadEnt);
                byte owner = Sync.FactionOwnershipTracker.GetOwner(deadEnt.ID);
                object mapLayers = GetCurrentMapLayersSafe();
                bool selfWatched = mapLayers == null || DeterministicFogWatchHelpers.IsCellWatchedForVisibility(mapLayers, cell);

                var hitsSb = new System.Text.StringBuilder();
                bool anyAbnormalHit = false;
                lock (_sync)
                {
                    int shown = 0;
                    for (int step = 0; step < _ringCount && shown < 6; step++)
                    {
                        int idx = (_ringHead - 1 - step + RingCap) % RingCap;
                        HitRecord h = _ring[idx];
                        if (h.TargetId != deadEnt.ID) continue;
                        if (!h.AttackerVis || h.AttackerOpac < 0.2f || h.AttackerSkip || !h.AttackerInScene
                            || h.AttackerDormant || h.AttackerKinParked || h.AttackerOffMap || h.Dist > 2.0f)
                        {
                            anyAbnormalHit = true;
                        }
                        if (shown > 0) hitsSb.Append("; ");
                        hitsSb.AppendFormat(System.Globalization.CultureInfo.InvariantCulture,
                            "t={0} {1}(0x{2:X}) dmg={3} d={4:F2} pos=({5:F2},{6:F2}) bpos=({7:F2},{8:F2}) vis={9} op={10:F2} sk={11} sc={12} dm={13} kp={14} om={15}",
                            h.Tick, h.AttackerType, h.AttackerId, h.Damage, h.Dist,
                            h.AttackerPos.X, h.AttackerPos.Y, h.AttackerBodyPos.X, h.AttackerBodyPos.Y,
                            h.AttackerVis ? 1 : 0, h.AttackerOpac, h.AttackerSkip ? 1 : 0, h.AttackerInScene ? 1 : 0,
                            h.AttackerDormant ? 1 : 0, h.AttackerKinParked ? 1 : 0, h.AttackerOffMap ? 1 : 0);
                        shown++;
                    }
                }

                var nearSb = new System.Text.StringBuilder();
                int nearCount = 0;
                int invisNear12 = 0;
                var tZombie = Core.GameBridge.TypeZombie;
                if (game != null && tZombie != null && game.EntitiesOfType(tZombie) is HashSet<DXEntity> zombies)
                {
                    foreach (DXEntity z in zombies)
                    {
                        if (z == null || z.Disposed) continue;
                        PointF zp = z.Position;
                        float dx = zp.X - pos.X;
                        float dy = zp.Y - pos.Y;
                        float d2 = dx * dx + dy * dy;

                        PointF zb = z.Body != null && z.Body.Handle != IntPtr.Zero ? z.Body.PhysicPosition : zp;
                        float bdx = zb.X - pos.X;
                        float bdy = zb.Y - pos.Y;
                        float bd2 = bdx * bdx + bdy * bdy;

                        if (d2 <= 144f)
                        {
                            var zso = z.SceneObject;
                            bool zWatched = mapLayers == null || DeterministicFogWatchHelpers.IsCellWatchedForVisibility(mapLayers, z.Cell);
                            bool zInvis = zso == null || !zso.Visible || zso.Opacity < 0.2f || zso.SkipRenderingInNextFrame || !z.InScene || zso.Scene == null;
                            if (zWatched && zInvis) invisNear12++;
                        }

                        if (d2 <= 42.25f || bd2 <= 42.25f)
                        {
                            nearCount++;
                            if (nearCount <= 12)
                            {
                                var zso = z.SceneObject;
                                bool zDorm = ZombieSimulationLodManager.IsEntityInDormantBucket(z);
                                bool zKin = SwarmAlgorithmicOptManager.IsKinematicBodyParked(z);
                                bool zOff = ZombieSimulationLodManager.IsDormantBodyParkedOffMap(z);
                                bool zWatched = mapLayers == null || DeterministicFogWatchHelpers.IsCellWatchedForVisibility(mapLayers, z.Cell);
                                PointF soCtr = zso != null ? zso.Center : PointF.Empty;
                                if (nearCount > 1) nearSb.Append("; ");
                                nearSb.AppendFormat(System.Globalization.CultureInfo.InvariantCulture,
                                    "{0}(0x{1:X}) d={2:F2} pos=({3:F2},{4:F2}) c=({5},{6}) bp=({7:F2},{8:F2}) soC=({9:F1},{10:F1}) w={11} vis={12} op={13:F2} sk={14} sc={15} en={16} dm={17} kp={18} om={19}",
                                    z.GetType().Name, z.ID, (float)Math.Sqrt(d2), zp.X, zp.Y, z.Cell.X, z.Cell.Y,
                                    zb.X, zb.Y, soCtr.X, soCtr.Y,
                                    zWatched ? 1 : 0, zso != null && zso.Visible ? 1 : 0, zso != null ? zso.Opacity : -1f,
                                    zso != null && zso.SkipRenderingInNextFrame ? 1 : 0,
                                    z.InScene && zso?.Scene != null ? 1 : 0, Core.GameBridge.IsEntityEnabled(z) ? 1 : 0,
                                    zDorm ? 1 : 0, zKin ? 1 : 0, zOff ? 1 : 0);
                            }
                        }
                    }
                }

                bool alert = !existCell
                    || string.Equals(lastDmg, "None", StringComparison.Ordinal)
                    || string.Equals(lastDmg, "Water", StringComparison.Ordinal)
                    || anyAbnormalHit
                    || invisNear12 > 0
                    || nearCount == 0;
                if (alert)
                    Interlocked.Increment(ref _alertLogCount);

                string tag = alert ? "[UnitDeathDiag:ALERT]" : "[UnitDeathDiag]";
                ModLogger.Warn(string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "{0} t={1} {2}(0x{3:X}) owner=P{4} pos=({5:F2},{6:F2}) lpos=({7:F2},{8:F2}) cell=({9},{10}) exist={11} bp=({12:F2},{13:F2}) selfW={14} lastDmg={15} vis={16} op={17:F2} sk={18} sc={19} m6={20} invis12={21} nearCnt={22} | hits=[{23}] | near=[{24}]",
                    tag, tick, deadEnt.GetType().Name, deadEnt.ID, owner,
                    pos.X, pos.Y, lastPos.X, lastPos.Y, cell.X, cell.Y, existCell ? 1 : 0,
                    bodyPos.X, bodyPos.Y, selfWatched ? 1 : 0, lastDmg,
                    so != null && so.Visible ? 1 : 0, so != null ? so.Opacity : -1f,
                    so != null && so.SkipRenderingInNextFrame ? 1 : 0,
                    deadEnt.InScene && so?.Scene != null ? 1 : 0,
                    SwarmAlgorithmicOptManager.IsFarKinematicEngaged ? 1 : 0,
                    invisNear12, nearCount, hitsSb, nearSb));
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[UnitDeathDiag] Failed to inspect dead entity 0x{deadEnt.ID:X}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Read-only Harmony observer on ZXCommand.ApplyDamageToTarget to keep a tiny ring buffer
    /// of recent hits against player Human units for [UnitDeathDiag].
    /// </summary>
    [HarmonyPatch]
    public static class HumanDamageDiagPatch
    {
        public static MethodBase TargetMethod()
        {
            var tCmd = Core.GameBridge.GameAssembly?.GetType("ZX.Commands.ZXCommand");
            var tEnt = Core.GameBridge.GameAssembly?.GetType("ZX.Entities.ZXEntity");
            if (tCmd == null || tEnt == null) return null;
            return AccessTools.Method(tCmd, Core.ObfuscatedSymbols.Method_ZXCommand_ApplyDamageToTarget,
                new[] { tEnt, tEnt, typeof(int) });
        }

        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        public static void Postfix(object __0, object __1, int __2)
        {
            if (__2 <= 0) return;
            HumanUnitDeathDiag.RecordHumanDamage(__0, __1, __2);
        }
    }
}
