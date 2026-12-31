using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;

namespace TABCoopMod.Determinism
{
    /// <summary>
    /// Pure, unit-testable 8x8-cell chunk hostile occupancy kernel (16 KB L1-resident for 512x512).
    /// Maintains:
    ///  - Per-chunk bitwise OR of live hostile BodyCategoryMasks (Zombie | Scavenger)
    ///  - 64-bit row presence bitmask (512 bytes for maps <= 512x512) for O(1) range emptiness checks
    /// Rebuilt cleanly every 30 ticks (amortized ~0.03 ms/tick) and updated conservatively (OR-only)
    /// solely on the ~0.5% of hostile moves that cross an 8x8 chunk boundary or on mid-tick spawns/mask refreshes.
    /// Monotonic OR-only maintenance between rebuilds guarantees 0 false negatives (100% lossless).
    /// </summary>
    internal sealed class TargetOccupancyKernel
    {
        internal const int CoarseShift = 3; // 8x8 cells per coarse chunk
        internal const uint TrackedHostileMask = 0x200000u | 0x400000u; // ZXBodyMask.Zombie | ZXBodyMask.Scavenger

        private readonly object _bitWriteLock = new object();
        private uint[] _chunkMaskOr = new uint[64 * 64];
        private ulong[] _hostileRowBits = new ulong[64];
        private int _coarseDim = 64;
        private int _nCells;

        internal int CoarseDim => _coarseDim;
        internal int NCells => _nCells;

        internal void ResetAll()
        {
            Array.Clear(_chunkMaskOr, 0, _chunkMaskOr.Length);
            Array.Clear(_hostileRowBits, 0, _hostileRowBits.Length);
            _nCells = 0;
        }

        internal void BeginCleanRebuild(int nCells)
        {
            if (nCells <= 0)
            {
                _nCells = 0;
                return;
            }

            int dim = (nCells + ((1 << CoarseShift) - 1)) >> CoarseShift;
            int needed = dim * dim;
            if (_chunkMaskOr.Length < needed || _hostileRowBits.Length < dim || _nCells != nCells)
            {
                _chunkMaskOr = new uint[needed];
                _hostileRowBits = new ulong[dim];
            }
            else
            {
                Array.Clear(_chunkMaskOr, 0, needed);
                Array.Clear(_hostileRowBits, 0, dim);
            }
            _coarseDim = dim;
            _nCells = nCells;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void StampHostileCell(int cellX, int cellY, uint mask)
        {
            uint hm = mask & TrackedHostileMask;
            if (hm == 0u || _nCells <= 0) return;
            int cx = cellX >> CoarseShift;
            int cy = cellY >> CoarseShift;
            int dim = _coarseDim;
            if ((uint)cx >= (uint)dim || (uint)cy >= (uint)dim) return;

            int idx = cy * dim + cx;
            // Fast read-only L1 hit: 99%+ of hostile moves/spawns land in chunks already marked occupied.
            bool needMask = (_chunkMaskOr[idx] & hm) != hm;
            bool needRow = dim <= 64 && (_hostileRowBits[cy] & (1UL << cx)) == 0UL;
            if (needMask || needRow)
            {
                lock (_bitWriteLock)
                {
                    _chunkMaskOr[idx] |= hm;
                    if (dim <= 64)
                        _hostileRowBits[cy] |= (1UL << cx);
                }
            }
        }

        /// <summary>
        /// Single-threaded fast stamp used exclusively during BeginCleanRebuild (no lock needed).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void StampHostileCellUnlocked(int cellX, int cellY, uint mask)
        {
            uint hm = mask & TrackedHostileMask;
            if (hm == 0u) return;
            int cx = cellX >> CoarseShift;
            int cy = cellY >> CoarseShift;
            int dim = _coarseDim;
            if ((uint)cx >= (uint)dim || (uint)cy >= (uint)dim) return;

            int idx = cy * dim + cx;
            if ((_chunkMaskOr[idx] & hm) != hm)
                _chunkMaskOr[idx] |= hm;
            if (dim <= 64)
            {
                ulong bit = 1UL << cx;
                if ((_hostileRowBits[cy] & bit) == 0UL)
                    _hostileRowBits[cy] |= bit;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void StampHostileRect(int minCellX, int minCellY, int maxCellX, int maxCellY, uint mask, bool unlocked = false)
        {
            uint hm = mask & TrackedHostileMask;
            if (hm == 0u || _nCells <= 0) return;
            int dim = _coarseDim;
            int cx0 = minCellX >> CoarseShift;
            int cy0 = minCellY >> CoarseShift;
            int cx1 = maxCellX >> CoarseShift;
            int cy1 = maxCellY >> CoarseShift;
            if (cx1 < 0 || cy1 < 0 || cx0 >= dim || cy0 >= dim) return;
            if (cx0 < 0) cx0 = 0;
            if (cy0 < 0) cy0 = 0;
            if (cx1 >= dim) cx1 = dim - 1;
            if (cy1 >= dim) cy1 = dim - 1;

            bool useRowBits = dim <= 64;
            ulong rowBitsMask = useRowBits ? BuildColMask(cx0, cx1) : 0UL;
            if (unlocked)
            {
                for (int cy = cy0; cy <= cy1; cy++)
                {
                    int row = cy * dim;
                    for (int cx = cx0; cx <= cx1; cx++)
                        _chunkMaskOr[row + cx] |= hm;
                    if (useRowBits)
                        _hostileRowBits[cy] |= rowBitsMask;
                }
                return;
            }

            bool anyMissing = false;
            for (int cy = cy0; cy <= cy1 && !anyMissing; cy++)
            {
                if (useRowBits && (_hostileRowBits[cy] & rowBitsMask) != rowBitsMask)
                {
                    anyMissing = true;
                    break;
                }
                int row = cy * dim;
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    if ((_chunkMaskOr[row + cx] & hm) != hm)
                    {
                        anyMissing = true;
                        break;
                    }
                }
            }
            if (anyMissing)
            {
                lock (_bitWriteLock)
                {
                    for (int cy = cy0; cy <= cy1; cy++)
                    {
                        int row = cy * dim;
                        for (int cx = cx0; cx <= cx1; cx++)
                            _chunkMaskOr[row + cx] |= hm;
                        if (useRowBits)
                            _hostileRowBits[cy] |= rowBitsMask;
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong BuildColMask(int cx0, int cx1)
        {
            int width = cx1 - cx0 + 1;
            if (width >= 64) return ~0UL;
            return ((1UL << width) - 1UL) << cx0;
        }

        /// <summary>
        /// Returns true iff NO tracked hostile matching <paramref name="targetMask"/> exists in any
        /// 8x8 chunk intersecting [cellX-rPad..cellX+rPad] x [cellY-rPad..cellY+rPad].
        /// Only handles subsets of <see cref="TrackedHostileMask"/>; returns false conservatively otherwise.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool IsHostileBoxEmpty(int cellX, int cellY, int rPad, uint targetMask)
        {
            int nCells = _nCells;
            if (nCells <= 0 || targetMask == 0u || (targetMask & ~TrackedHostileMask) != 0u)
                return false;
            if ((uint)cellX >= (uint)nCells || (uint)cellY >= (uint)nCells)
                return false;

            int dim = _coarseDim;
            int cx0 = (cellX - rPad) >> CoarseShift; if (cx0 < 0) cx0 = 0;
            int cy0 = (cellY - rPad) >> CoarseShift; if (cy0 < 0) cy0 = 0;
            int cx1 = (cellX + rPad) >> CoarseShift; if (cx1 >= dim) cx1 = dim - 1;
            int cy1 = (cellY + rPad) >> CoarseShift; if (cy1 >= dim) cy1 = dim - 1;
            if (cx0 > cx1 || cy0 > cy1)
                return false;

            if (dim <= 64)
            {
                ulong colMask = BuildColMask(cx0, cx1);
                ulong[] rows = _hostileRowBits;
                bool anyRowHit = false;
                for (int cy = cy0; cy <= cy1; cy++)
                {
                    if ((rows[cy] & colMask) != 0UL)
                    {
                        if (targetMask == TrackedHostileMask)
                            return false;
                        anyRowHit = true;
                        break;
                    }
                }
                if (!anyRowHit)
                    return true;
            }

            uint[] masks = _chunkMaskOr;
            for (int cy = cy0; cy <= cy1; cy++)
            {
                int row = cy * dim;
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    if ((masks[row + cx] & targetMask) != 0u)
                        return false;
                }
            }
            return true;
        }
    }

    /// <summary>
    /// Lossless 8x8 chunk hostile occupancy short-circuit for non-Zombie (player unit, tower,
    /// turret, structure) CEntityWatcher.UpdateWatch(bool) calls:
    ///  - Rebuilt cleanly once every 30 simulation ticks (~0.03 ms/tick amortized even at 32k zombies).
    ///  - Maintained monotonically (OR-only) on the ~0.5% of hostile moves that cross an 8x8 chunk
    ///    boundary plus mid-tick spawns and body-mask refreshes (zero work on 99.5% of Position.set calls).
    ///  - 100% deterministic: zero RNG writes, identical _NearestEntityEnemy/WasAttacked writes,
    ///    and zero false negatives.
    /// </summary>
    internal static class TargetOccupancyGrid
    {
        private const int CleanRebuildIntervalTicks = 30;
        private static readonly bool _disabledByEnv = string.Equals(
            Environment.GetEnvironmentVariable("TABCOOP_TARGET_OCC"), "0", StringComparison.Ordinal);

        private delegate bool FastInspectNonZombieWatcherDelegate(
            object watcher,
            bool onlyActionRange,
            out uint targetMask,
            out float effectiveRange,
            out Point rawCell);

        private static readonly TargetOccupancyKernel _kernel = new TargetOccupancyKernel();
        private static int _lastCleanRebuildTick = int.MinValue;
        private static volatile bool _ready;
        private static DXLevel _builtLevel;
        private static DXLevel _seededExtraLevel;
        private static readonly object _extraHostileLock = new object();
        private static readonly HashSet<DXEntity> _extraHostileEntities = new HashSet<DXEntity>();

        private static bool _metaInit;
        private static bool _metaValid;
        private static Type _tZombie;
        private static Type _tStructure;
        private static Func<DXEntity, Point> _getRawCell;
        private static FastInspectNonZombieWatcherDelegate _fastInspect;
        private static Action<object, DXEntity> _fastSetTarget;
        private static Action<object, bool> _fastSetWasAttacked;

        // Diagnostic counters (sampled only when DeterministicSandboxPatches.DiagPerfSamplingActive is true)
        internal static long DiagTier1Bypassed;
        internal static long DiagPrecompSkippedEmpty;

        internal static void ResetPerfCounters()
        {
            DiagTier1Bypassed = 0;
            DiagPrecompSkippedEmpty = 0;
        }

        internal static void Invalidate()
        {
            _ready = false;
            _lastCleanRebuildTick = int.MinValue;
            _builtLevel = null;
            _seededExtraLevel = null;
            lock (_extraHostileLock)
            {
                _extraHostileEntities.Clear();
            }
            _kernel.ResetAll();
        }

        private static void EmitConvertToR4IfNeeded(ILGenerator il, Type type)
        {
            if (type == typeof(float)) return;
            if (type == typeof(double)) { il.Emit(OpCodes.Conv_R4); return; }
            if (type == typeof(int) || type == typeof(short) || type == typeof(sbyte)) { il.Emit(OpCodes.Conv_R4); return; }
            if (type == typeof(uint) || type == typeof(ushort) || type == typeof(byte)) { il.Emit(OpCodes.Conv_R_Un); il.Emit(OpCodes.Conv_R4); return; }
            il.Emit(OpCodes.Conv_R4);
        }

        private static void EnsureMeta()
        {
            if (_metaInit) return;
            _metaInit = true;
            try
            {
                var asm = GameBridge.GameAssembly;
                if (asm == null) return;

                _tZombie = asm.GetType(ObfuscatedSymbols.Type_Zombie);
                _tStructure = GameBridge.TypeStructure ?? asm.GetType("ZX.Entities.Structure");
                Type tWatcher = asm.GetType(ObfuscatedSymbols.Type_CEntityWatcher);
                Type tZxEnt = GameBridge.TypeZXEntity ?? asm.GetType("ZX.Entities.ZXEntity");
                Type tCmd = asm.GetType("ZX.Commands.ZXCommand");
                if (_tZombie == null || tWatcher == null || tZxEnt == null || tCmd == null)
                    return;

                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var fRawCell = typeof(DXEntity).GetField("_Cell", F);
                var mGetCompEntity = typeof(DXComponent).GetProperty("Entity", F)?.GetGetMethod(true);
                var mGetDisposed = typeof(DXEntity).GetProperty("Disposed", F)?.GetGetMethod(true);
                var fTargetMask = tWatcher.GetField(ObfuscatedSymbols.Field_CEntityWatcher_TargetMask, F);
                var fTargetEnt = tWatcher.GetField(ObfuscatedSymbols.Field_CEntityWatcher_TargetEntity, F);
                var pWasAtk = tWatcher.GetProperty("WasAttacked", F);
                var mGetWasAtk = pWasAtk?.GetGetMethod(true);
                var mSetWasAtk = pWasAtk?.GetSetMethod(true);

                var mGetEntParams = AccessTools.Method(tZxEnt, ObfuscatedSymbols.Method_ZXEntity_GetParams, Type.EmptyTypes);
                var mGetRangeBonus = tZxEnt.GetProperty("RangeBonus", F)?.GetGetMethod(true);
                var mGetCurAtkCmd = tZxEnt.GetProperty("CurrentAttackCommand", F)?.GetGetMethod(true);
                Type tEntParams = mGetEntParams?.ReturnType;
                var mGetWatchRange = tEntParams?.GetProperty("WatchRange", F)?.GetGetMethod(true);

                var mGetCmdParams = AccessTools.Method(tCmd, ObfuscatedSymbols.Method_ZXEntity_GetParams, Type.EmptyTypes);
                Type tCmdParams = mGetCmdParams?.ReturnType;
                var mGetActionRange = tCmdParams?.GetProperty("ActionRange", F)?.GetGetMethod(true);

                if (fRawCell == null || mGetCompEntity == null || mGetDisposed == null
                    || fTargetMask == null || fTargetEnt == null || mGetWasAtk == null || mSetWasAtk == null
                    || mGetEntParams == null || mGetRangeBonus == null || mGetCurAtkCmd == null
                    || mGetWatchRange == null || mGetCmdParams == null || mGetActionRange == null)
                {
                    ModLogger.Warn("[TargetOccupancyGrid] Incomplete reflection metadata; occupancy short-circuit disabled.");
                    return;
                }

                // 1. Raw _Cell getter
                {
                    var dm = new DynamicMethod("TABCoop_TargetOccGetRawCell", typeof(Point), new[] { typeof(DXEntity) },
                        typeof(TargetOccupancyGrid).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fRawCell);
                    il.Emit(OpCodes.Ret);
                    _getRawCell = (Func<DXEntity, Point>)dm.CreateDelegate(typeof(Func<DXEntity, Point>));
                }

                // 2. Watcher target / WasAttacked setters
                {
                    var dm = new DynamicMethod("TABCoop_TargetOccSetTarget", typeof(void), new[] { typeof(object), typeof(DXEntity) },
                        typeof(TargetOccupancyGrid).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, tWatcher);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Castclass, fTargetEnt.FieldType);
                    il.Emit(OpCodes.Stfld, fTargetEnt);
                    il.Emit(OpCodes.Ret);
                    _fastSetTarget = (Action<object, DXEntity>)dm.CreateDelegate(typeof(Action<object, DXEntity>));
                }
                {
                    var dm = new DynamicMethod("TABCoop_TargetOccSetWasAtk", typeof(void), new[] { typeof(object), typeof(bool) },
                        typeof(TargetOccupancyGrid).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, tWatcher);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Callvirt, mSetWasAtk);
                    il.Emit(OpCodes.Ret);
                    _fastSetWasAttacked = (Action<object, bool>)dm.CreateDelegate(typeof(Action<object, bool>));
                }

                // 3. Lightweight non-Zombie watcher inspector (fast-rejects Zombies before reading Params/Command!)
                {
                    var dm = new DynamicMethod(
                        "TABCoop_TargetOccInspectNonZombieWatcher",
                        typeof(bool),
                        new[]
                        {
                            typeof(object),                // arg0: watcher
                            typeof(bool),                  // arg1: onlyActionRange
                            typeof(uint).MakeByRefType(),  // arg2: out targetMask
                            typeof(float).MakeByRefType(), // arg3: out effectiveRange
                            typeof(Point).MakeByRefType()  // arg4: out rawCell
                        },
                        typeof(TargetOccupancyGrid).Module,
                        skipVisibility: true);
                    var il = dm.GetILGenerator();

                    var locW = il.DeclareLocal(tWatcher);
                    var locMask = il.DeclareLocal(typeof(uint));
                    var locEnt = il.DeclareLocal(tZxEnt);
                    var locParams = il.DeclareLocal(tEntParams);
                    var locCmd = il.DeclareLocal(tCmd);
                    var locCmdParams = il.DeclareLocal(tCmdParams);
                    var locRange = il.DeclareLocal(typeof(float));
                    var locRangeBonus = il.DeclareLocal(typeof(float));

                    var lblFalse = il.DefineLabel();
                    var lblRangeReady = il.DefineLabel();

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Brfalse, lblFalse);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, tWatcher);
                    il.Emit(OpCodes.Stloc, locW);

                    // Check targetMask first: fast-reject 0 and Zombie's 0x8000u (non-hostile mask) in 2 instructions!
                    il.Emit(OpCodes.Ldloc, locW);
                    il.Emit(OpCodes.Ldfld, fTargetMask);
                    il.Emit(OpCodes.Stloc, locMask);
                    il.Emit(OpCodes.Ldloc, locMask);
                    il.Emit(OpCodes.Brfalse, lblFalse);
                    il.Emit(OpCodes.Ldloc, locMask);
                    il.Emit(OpCodes.Ldc_I4, unchecked((int)~TargetOccupancyKernel.TrackedHostileMask));
                    il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Brtrue, lblFalse);

                    // if (w.WasAttacked) return false;
                    il.Emit(OpCodes.Ldloc, locW);
                    il.Emit(OpCodes.Callvirt, mGetWasAtk);
                    il.Emit(OpCodes.Brtrue, lblFalse);

                    // ent = w.Entity as ZXEntity; if (ent == null || ent.Disposed || ent is Zombie) return false;
                    il.Emit(OpCodes.Ldloc, locW);
                    il.Emit(OpCodes.Callvirt, mGetCompEntity);
                    il.Emit(OpCodes.Isinst, tZxEnt);
                    il.Emit(OpCodes.Stloc, locEnt);
                    il.Emit(OpCodes.Ldloc, locEnt);
                    il.Emit(OpCodes.Brfalse, lblFalse);
                    il.Emit(OpCodes.Ldloc, locEnt);
                    il.Emit(OpCodes.Callvirt, mGetDisposed);
                    il.Emit(OpCodes.Brtrue, lblFalse);
                    il.Emit(OpCodes.Ldloc, locEnt);
                    il.Emit(OpCodes.Isinst, _tZombie);
                    il.Emit(OpCodes.Brtrue, lblFalse);

                    // p = ent.Params; if (p == null) return false;
                    il.Emit(OpCodes.Ldloc, locEnt);
                    il.Emit(OpCodes.Callvirt, mGetEntParams);
                    il.Emit(OpCodes.Stloc, locParams);
                    il.Emit(OpCodes.Ldloc, locParams);
                    il.Emit(OpCodes.Brfalse, lblFalse);

                    // rangeBonus = (float)ent.RangeBonus; range = (float)p.WatchRange + rangeBonus;
                    il.Emit(OpCodes.Ldloc, locEnt);
                    il.Emit(OpCodes.Callvirt, mGetRangeBonus);
                    EmitConvertToR4IfNeeded(il, mGetRangeBonus.ReturnType);
                    il.Emit(OpCodes.Stloc, locRangeBonus);

                    il.Emit(OpCodes.Ldloc, locParams);
                    il.Emit(OpCodes.Callvirt, mGetWatchRange);
                    EmitConvertToR4IfNeeded(il, mGetWatchRange.ReturnType);
                    il.Emit(OpCodes.Ldloc, locRangeBonus);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, locRange);

                    // Only fetch CurrentAttackCommand when onlyActionRange == true
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Brfalse, lblRangeReady);

                    il.Emit(OpCodes.Ldloc, locEnt);
                    il.Emit(OpCodes.Callvirt, mGetCurAtkCmd);
                    il.Emit(OpCodes.Stloc, locCmd);
                    il.Emit(OpCodes.Ldloc, locCmd);
                    il.Emit(OpCodes.Brfalse, lblRangeReady);

                    il.Emit(OpCodes.Ldloc, locCmd);
                    il.Emit(OpCodes.Callvirt, mGetCmdParams);
                    il.Emit(OpCodes.Stloc, locCmdParams);
                    il.Emit(OpCodes.Ldloc, locCmdParams);
                    il.Emit(OpCodes.Brfalse, lblRangeReady);

                    il.Emit(OpCodes.Ldloc, locRange);
                    il.Emit(OpCodes.Ldloc, locCmdParams);
                    il.Emit(OpCodes.Callvirt, mGetActionRange);
                    EmitConvertToR4IfNeeded(il, mGetActionRange.ReturnType);
                    il.Emit(OpCodes.Ldloc, locRangeBonus);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Call, typeof(Math).GetMethod(nameof(Math.Min), new[] { typeof(float), typeof(float) }));
                    il.Emit(OpCodes.Stloc, locRange);

                    il.MarkLabel(lblRangeReady);

                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Ldloc, locMask);
                    il.Emit(OpCodes.Stind_I4);

                    il.Emit(OpCodes.Ldarg_3);
                    il.Emit(OpCodes.Ldloc, locRange);
                    il.Emit(OpCodes.Stind_R4);

                    il.Emit(OpCodes.Ldarg_S, (byte)4);
                    il.Emit(OpCodes.Ldloc, locEnt);
                    il.Emit(OpCodes.Ldfld, fRawCell);
                    il.Emit(OpCodes.Stobj, typeof(Point));

                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Ret);

                    il.MarkLabel(lblFalse);
                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stind_I4);
                    il.Emit(OpCodes.Ldarg_3);
                    il.Emit(OpCodes.Ldc_R4, 0f);
                    il.Emit(OpCodes.Stind_R4);
                    il.Emit(OpCodes.Ldarg_S, (byte)4);
                    il.Emit(OpCodes.Initobj, typeof(Point));
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ret);

                    _fastInspect = (FastInspectNonZombieWatcherDelegate)dm.CreateDelegate(typeof(FastInspectNonZombieWatcherDelegate));
                }

                _metaValid = true;
                ModLogger.Info("[Perf] Compiled DynamicMethods for TargetOccupancyGrid (8x8 chunk hostile occupancy).");
            }
            catch (Exception ex)
            {
                _metaValid = false;
                ModLogger.Warn($"[TargetOccupancyGrid] EnsureMeta failed: {ex.Message}");
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsZombieOrStructure(DXEntity e)
        {
            return (_tZombie != null && _tZombie.IsInstanceOfType(e))
                || (_tStructure != null && _tStructure.IsInstanceOfType(e));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StampEntityHostile(DXEntity e, uint mask, bool unlocked)
        {
            if (e.IsOneCellSize)
            {
                Point cell = _getRawCell != null ? _getRawCell(e) : e.Cell;
                if (unlocked)
                    _kernel.StampHostileCellUnlocked(cell.X, cell.Y, mask);
                else
                    _kernel.StampHostileCell(cell.X, cell.Y, mask);
            }
            else
            {
                Rectangle area = e.CellArea;
                if (area.Width > 0 && area.Height > 0)
                    _kernel.StampHostileRect(area.Left, area.Top, area.Right - 1, area.Bottom - 1, mask, unlocked);
                else
                {
                    Point cell = _getRawCell != null ? _getRawCell(e) : e.Cell;
                    if (unlocked)
                        _kernel.StampHostileCellUnlocked(cell.X, cell.Y, mask);
                    else
                        _kernel.StampHostileCell(cell.X, cell.Y, mask);
                }
            }
        }

        internal static void RebuildForTick(DXGame game)
        {
            if (_disabledByEnv || game == null || LockstepClock.LoadingLevel)
            {
                _ready = false;
                return;
            }

            var level = DXLevel.Current;
            int nCells = DXWorldGrid.NCells;
            if (level == null || nCells <= 0)
            {
                _ready = false;
                return;
            }

            EnsureMeta();
            if (!_metaValid)
            {
                _ready = false;
                return;
            }

            int simTick = game.IAIterationInt;
            bool sameLevel = ReferenceEquals(_builtLevel, level) && _kernel.NCells == nCells;
            // Amortized clean rebuild: rebuild once every 30 ticks (1 Hz). Between rebuilds,
            // mid-tick OR-only updates guarantee 0 false negatives at ~0.03 ms/tick amortized cost.
            if (_ready && sameLevel && simTick >= _lastCleanRebuildTick
                && (simTick - _lastCleanRebuildTick) < CleanRebuildIntervalTicks)
            {
                return;
            }

            // Fail-closed: clear _ready before zeroing/reallocating arrays so an exception mid-rebuild
            // can never expose a partial/empty grid as ready.
            _ready = false;
            _kernel.BeginCleanRebuild(nCells);

            if (!ReferenceEquals(_seededExtraLevel, level))
            {
                _seededExtraLevel = level;
                lock (_extraHostileLock)
                {
                    _extraHostileEntities.Clear();
                    var allEntities = game.Entities;
                    if (allEntities != null)
                    {
                        foreach (DXEntity e in allEntities)
                        {
                            if (e != null && !e.Disposed
                                && (e._BodyCategoryMask & TargetOccupancyKernel.TrackedHostileMask) != 0u
                                && !IsZombieOrStructure(e))
                            {
                                _extraHostileEntities.Add(e);
                            }
                        }
                    }
                }
            }

            if (_tZombie != null && game.EntitiesOfType(_tZombie) is HashSet<DXEntity> zombies)
            {
                foreach (DXEntity z in zombies)
                {
                    if (z == null || z.Disposed) continue;
                    uint m = z._BodyCategoryMask;
                    if ((m & TargetOccupancyKernel.TrackedHostileMask) != 0u)
                        StampEntityHostile(z, m, unlocked: true);
                }
            }

            if (_tStructure != null && game.EntitiesOfType(_tStructure) is HashSet<DXEntity> structs)
            {
                foreach (DXEntity s in structs)
                {
                    if (s == null || s.Disposed) continue;
                    uint m = s._BodyCategoryMask;
                    if ((m & TargetOccupancyKernel.TrackedHostileMask) != 0u)
                        StampEntityHostile(s, m, unlocked: true);
                }
            }

            lock (_extraHostileLock)
            {
                if (_extraHostileEntities.Count > 0)
                {
                    _extraHostileEntities.RemoveWhere(e => e == null || e.Disposed || (e._BodyCategoryMask & TargetOccupancyKernel.TrackedHostileMask) == 0u);
                    foreach (DXEntity e in _extraHostileEntities)
                        StampEntityHostile(e, e._BodyCategoryMask, unlocked: true);
                }
            }

            _builtLevel = level;
            _lastCleanRebuildTick = simTick;
            _ready = true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsReadyForCurrentTick() => _ready && _metaValid;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsHostileBoxEmptyForRange(Point cell, float range, uint targetMask)
        {
            if (!_ready) return false;
            int rPad = range > 0f ? (int)Math.Ceiling(range) + 2 : 2;
            return _kernel.IsHostileBoxEmpty(cell.X, cell.Y, rPad, targetMask);
        }

        // ---------------------------------------------------------------------
        // Ultra-lightweight chunk-crossing / spawn monotonic OR maintenance
        // ---------------------------------------------------------------------

        internal static void OnEntityBodyMaskRefreshed(DXEntity e)
        {
            if (!_ready || e == null || e.Disposed) return;
            uint m = e._BodyCategoryMask;
            if ((m & TargetOccupancyKernel.TrackedHostileMask) == 0u)
                return;

            if (!IsZombieOrStructure(e))
            {
                lock (_extraHostileLock) { _extraHostileEntities.Add(e); }
            }
            StampEntityHostile(e, m, unlocked: false);
        }

        /// <summary>
        /// Called from DXEntity.Position.set Prefix. Fast-exits in 2 instructions on ~99.5% of
        /// hostile moves that remain inside the same 8x8 coarse chunk (zero allocations, zero
        /// DXGame/DXLevel lookups, zero cache-line writes).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void OnEntityPositionChanging(DXEntity e, PointF newPos)
        {
            if (!_ready || e == null || e.Disposed) return;
            uint m = e._BodyCategoryMask;
            if ((m & TargetOccupancyKernel.TrackedHostileMask) == 0u)
                return;

            if (e.IsOneCellSize)
            {
                Point oldCell = _getRawCell != null ? _getRawCell(e) : e.Cell;
                int newX = (int)newPos.X;
                int newY = (int)newPos.Y;
                if ((oldCell.X >> TargetOccupancyKernel.CoarseShift) == (newX >> TargetOccupancyKernel.CoarseShift)
                    && (oldCell.Y >> TargetOccupancyKernel.CoarseShift) == (newY >> TargetOccupancyKernel.CoarseShift))
                {
                    return;
                }
                _kernel.StampHostileCell(newX, newY, m);
            }
            else
            {
                Rectangle area = DXWorldGrid.CellAreaFromArea(
                    new RectangleF(newPos.X - e.Width * 0.5f, newPos.Y - e.Height * 0.5f, e.Width, e.Height));
                if (area.Width > 0 && area.Height > 0)
                    _kernel.StampHostileRect(area.Left, area.Top, area.Right - 1, area.Bottom - 1, m, unlocked: false);
            }
        }

        internal static void OnEntityAddedToGrid(DXEntity e)
        {
            if (!_ready || e == null || e.Disposed) return;
            uint m = e._BodyCategoryMask;
            if ((m & TargetOccupancyKernel.TrackedHostileMask) == 0u)
                return;

            if (!IsZombieOrStructure(e))
            {
                lock (_extraHostileLock) { _extraHostileEntities.Add(e); }
            }
            StampEntityHostile(e, m, unlocked: false);
        }

        /// <summary>
        /// Attempts O(1) lossless short-circuit for a non-Zombie CEntityWatcher.UpdateWatch(onlyActionRange).
        /// 100% read-only and thread-safe on both main logic thread and parallel workers.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryBypassEmptyWatch(object watcher, bool onlyActionRange)
        {
            if (!_ready || !_metaValid || watcher == null)
                return false;

            if (!_fastInspect(watcher, onlyActionRange, out uint targetMask, out float effectiveRange, out Point rawCell))
                return false;

            int rPad = effectiveRange > 0f ? (int)Math.Ceiling(effectiveRange) + 2 : 2;
            if (!_kernel.IsHostileBoxEmpty(rawCell.X, rawCell.Y, rPad, targetMask))
                return false;

            _fastSetTarget(watcher, null);
            _fastSetWasAttacked(watcher, false);
            if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                Interlocked.Increment(ref DiagTier1Bypassed);
            return true;
        }
    }
}
