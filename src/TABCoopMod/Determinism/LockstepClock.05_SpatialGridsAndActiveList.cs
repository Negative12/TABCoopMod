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
    /// Stage 4A (S1): Exact mathematical short-circuit for far-field zombie CEntityWatcher scans.
    /// Maintains an 8x8-cell dilated coarse presence bitmap (4 KB, L1-resident) of all live entities
    /// carrying HasPeople (0x8000u) or DeffensiveStructure (0x2000u) masks. When a non-attacked
    /// zombie with no existing cached target is strictly outside the dilated coarse footprint,
    /// its CEntityWatcher scan is mathematically guaranteed to yield null with zero RNG/state writes.
    /// </summary>
    internal static class ZombieWatcherCoarseGrid
    {
        private const int CoarseShift = 3; // 8x8 cells per coarse tile
        internal const uint WatchInterestMask = 0x8000u | 0x2000u; // HasPeople | DeffensiveStructure

        private static int[] _presenceStamp = new int[64 * 64];
        private static int[] _dilatedR2Stamp = new int[64 * 64];
        private static int _coarseDim = 64;
        private static int _nCells;
        private static int _currentStamp = 1;
        private static int _builtSimTick = -1;
        private static DXLevel _builtLevel;

        private static bool _typesInit;
        private static Type _tStructure;
        private static Type _tHuman;
        private static Func<DXEntity, Point> _getRawCell;
        private static readonly HashSet<DXEntity> _extraInterestEntities = new HashSet<DXEntity>();

        private static void EnsureTypesAndAccessors()
        {
            if (_typesInit) return;
            _typesInit = true;
            var asm = GameBridge.GameAssembly;
            _tStructure = GameBridge.TypeStructure ?? asm?.GetType("ZX.Entities.Structure");
            _tHuman = asm?.GetType("ZX.Entities.Human");
            try
            {
                var fCell = typeof(DXEntity).GetField("_Cell", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                if (fCell != null && fCell.FieldType == typeof(Point))
                {
                    var dm = new DynamicMethod("TABCoop_CoarseGridGetRawCell", typeof(Point), new[] { typeof(DXEntity) },
                        typeof(ZombieWatcherCoarseGrid).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fCell);
                    il.Emit(OpCodes.Ret);
                    _getRawCell = (Func<DXEntity, Point>)dm.CreateDelegate(typeof(Func<DXEntity, Point>));
                }
            }
            catch { _getRawCell = null; }
        }

        internal static void Invalidate()
        {
            _builtSimTick = -1;
            _builtLevel = null;
            _extraInterestEntities.Clear();
        }

        internal static bool IsStructureOrHuman(DXEntity e)
        {
            EnsureTypesAndAccessors();
            if (e == null) return false;
            return (_tStructure != null && _tStructure.IsInstanceOfType(e))
                || (_tHuman != null && _tHuman.IsInstanceOfType(e));
        }

        internal static void OnEntityBodyMaskRefreshed(DXEntity e)
        {
            if (!LockstepClock.IsDeterministicModeActive || e == null || e.Disposed) return;
            EnsureTypesAndAccessors();
            uint mask = e._BodyCategoryMask;
            if ((mask & WatchInterestMask) != 0u)
            {
                if (!IsStructureOrHuman(e))
                    _extraInterestEntities.Add(e);

                var game = DXGame.Current;
                var curLevel = DXLevel.Current;
                if (game != null && curLevel != null && ReferenceEquals(_builtLevel, curLevel) && _builtSimTick == game.IAIterationInt)
                {
                    StampEntity(e, _currentStamp);
                    ZombieSimulationLodManager.OnMidTickPlayerEntityStamped(e, PointF.Empty, false);
                }
            }
            else if (_extraInterestEntities.Count > 0)
            {
                _extraInterestEntities.Remove(e);
            }
        }

        internal static void OnEntityPositionChanging(DXEntity e, PointF newPos)
        {
            if (e == null || e.Disposed || (e._BodyCategoryMask & WatchInterestMask) == 0u || !IsReadyForCurrentTick())
                return;
            if (!IsStructureOrHuman(e))
                _extraInterestEntities.Add(e);

            if (e.IsOneCellSize)
            {
                Point cell = DXWorldGrid.CellFromPoint(newPos);
                StampCoarseRange(cell.X >> CoarseShift, cell.Y >> CoarseShift, cell.X >> CoarseShift, cell.Y >> CoarseShift, _currentStamp);
            }
            else
            {
                Rectangle area = DXWorldGrid.CellAreaFromArea(new RectangleF(newPos.X - e.Width * 0.5f, newPos.Y - e.Height * 0.5f, e.Width, e.Height));
                StampCoarseRange(area.Left >> CoarseShift, area.Top >> CoarseShift, (area.Right - 1) >> CoarseShift, (area.Bottom - 1) >> CoarseShift, _currentStamp);
            }
            ZombieSimulationLodManager.OnMidTickPlayerEntityStamped(e, newPos, true);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StampEntity(DXEntity e, int stamp)
        {
            int cx0, cy0, cx1, cy1;
            if (e.IsOneCellSize)
            {
                Point cell = _getRawCell != null ? _getRawCell(e) : e.Cell;
                cx0 = cx1 = cell.X >> CoarseShift;
                cy0 = cy1 = cell.Y >> CoarseShift;
            }
            else
            {
                Rectangle area = e.CellArea;
                cx0 = area.Left >> CoarseShift;
                cy0 = area.Top >> CoarseShift;
                cx1 = (area.Right - 1) >> CoarseShift;
                cy1 = (area.Bottom - 1) >> CoarseShift;
            }
            StampCoarseRange(cx0, cy0, cx1, cy1, stamp);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StampCoarseRange(int cx0, int cy0, int cx1, int cy1, int stamp)
        {
            int dim = _coarseDim;
            if (cx1 < 0 || cy1 < 0 || cx0 >= dim || cy0 >= dim) return;
            if (cx0 < 0) cx0 = 0;
            if (cy0 < 0) cy0 = 0;
            if (cx1 >= dim) cx1 = dim - 1;
            if (cy1 >= dim) cy1 = dim - 1;

            for (int cy = cy0; cy <= cy1; cy++)
            {
                int row = cy * dim;
                for (int cx = cx0; cx <= cx1; cx++)
                    _presenceStamp[row + cx] = stamp;
            }

            int dx0 = cx0 - 2; if (dx0 < 0) dx0 = 0;
            int dy0 = cy0 - 2; if (dy0 < 0) dy0 = 0;
            int dx1 = cx1 + 2; if (dx1 >= dim) dx1 = dim - 1;
            int dy1 = cy1 + 2; if (dy1 >= dim) dy1 = dim - 1;

            for (int cy = dy0; cy <= dy1; cy++)
            {
                int row = cy * dim;
                for (int cx = dx0; cx <= dx1; cx++)
                    _dilatedR2Stamp[row + cx] = stamp;
            }
        }

        internal static void RebuildForTick(DXGame game)
        {
            if (game == null || LockstepClock.LoadingLevel)
            {
                _builtSimTick = -1;
                return;
            }

            var level = DXLevel.Current;
            int nCells = DXWorldGrid.NCells;
            if (level == null || nCells <= 0)
            {
                _builtSimTick = -1;
                return;
            }

            EnsureTypesAndAccessors();
            if (_tStructure == null && _tHuman == null)
            {
                _builtSimTick = -1;
                return;
            }

            int dim = (nCells + ((1 << CoarseShift) - 1)) >> CoarseShift;
            int needed = dim * dim;
            if (_presenceStamp.Length < needed)
            {
                _presenceStamp = new int[needed];
                _dilatedR2Stamp = new int[needed];
                _currentStamp = 1;
            }
            _coarseDim = dim;
            _nCells = nCells;

            unchecked { _currentStamp++; }
            if (_currentStamp == 0)
            {
                Array.Clear(_presenceStamp, 0, _presenceStamp.Length);
                Array.Clear(_dilatedR2Stamp, 0, _dilatedR2Stamp.Length);
                _currentStamp = 1;
            }

            int stamp = _currentStamp;

            if (_tStructure != null && game.EntitiesOfType(_tStructure) is HashSet<DXEntity> structs)
            {
                foreach (DXEntity e in structs)
                {
                    if (e != null && !e.Disposed && (e._BodyCategoryMask & WatchInterestMask) != 0u)
                        StampEntity(e, stamp);
                }
            }

            if (_tHuman != null && game.EntitiesOfType(_tHuman) is HashSet<DXEntity> humans)
            {
                foreach (DXEntity e in humans)
                {
                    if (e != null && !e.Disposed && (e._BodyCategoryMask & WatchInterestMask) != 0u)
                        StampEntity(e, stamp);
                }
            }

            if (_extraInterestEntities.Count > 0)
            {
                _extraInterestEntities.RemoveWhere(e => e == null || e.Disposed || (e._BodyCategoryMask & WatchInterestMask) == 0u);
                foreach (DXEntity e in _extraInterestEntities)
                    StampEntity(e, stamp);
            }

            _builtLevel = level;
            _builtSimTick = game.IAIterationInt;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsReadyForCurrentTick()
        {
            var game = DXGame.Current;
            var level = DXLevel.Current;
            return game != null && level != null
                && ReferenceEquals(_builtLevel, level)
                && _builtSimTick == game.IAIterationInt;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsAreaEmptyAroundZombie(int cellX, int cellY, float watchRange)
        {
            int nCells = _nCells;
            if ((uint)cellX >= (uint)nCells || (uint)cellY >= (uint)nCells)
                return false;

            int dim = _coarseDim;
            int stamp = _currentStamp;
            int zx = cellX >> CoarseShift;
            int zy = cellY >> CoarseShift;

            // With +-2 coarse-tile dilation (8 cells/tile), any unstamped coarse tile has
            // Chebyshev distance >= 17 cells to every registered cell of any 0x8000/0x2000 entity.
            // Since GetNearestVisibleEntityAtPoint stops at num5 = Ceiling(watchRange) + 1 <= 16 when
            // watchRange <= 15.0f, a miss in _dilatedR2Stamp guarantees zero targets in range.
            if (watchRange <= 15.0f)
                return _dilatedR2Stamp[zy * dim + zx] != stamp;

            if (_dilatedR2Stamp[zy * dim + zx] == stamp)
                return false;

            int rPad = (int)Math.Ceiling(watchRange) + 2;
            int cx0 = (cellX - rPad) >> CoarseShift; if (cx0 < 0) cx0 = 0;
            int cy0 = (cellY - rPad) >> CoarseShift; if (cy0 < 0) cy0 = 0;
            int cx1 = (cellX + rPad) >> CoarseShift; if (cx1 >= dim) cx1 = dim - 1;
            int cy1 = (cellY + rPad) >> CoarseShift; if (cy1 >= dim) cy1 = dim - 1;

            for (int cy = cy0; cy <= cy1; cy++)
            {
                int row = cy * dim;
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    if (_presenceStamp[row + cx] == stamp)
                        return false;
                }
            }
            return true;
        }
    }

    [HarmonyPatch]
    public static class EntityRefreshBodyMaskPatch
    {
        public static MethodBase TargetMethod()
        {
            var t = GameBridge.TypeZXEntity ?? GameBridge.GameAssembly?.GetType("ZX.Entities.ZXEntity");
            return t != null ? AccessTools.Method(t, ObfuscatedSymbols.Method_ZXEntity_RefreshBodyMask, Type.EmptyTypes) : null;
        }

        [HarmonyPostfix]
        public static void Postfix(DXEntity __instance)
        {
            if (__instance != null && !__instance.Disposed
                && GameBridge.IsCommandCenter(__instance) && GameBridge.IsBuildingInfected(__instance))
            {
                // Keep infected CommandCenters selectable/repairable while removing HasPeople (0x8000u)
                // so ZombieWatcherCoarseGrid, PrecomputedPerceptionManager, and CEntityWatcher stop attracting zombies.
                const uint HasPeopleMask = 0x8000u;
                __instance._BodyCategoryMask &= ~HasPeopleMask;
                var body = __instance.Body;
                if (body != null && body.Handle != IntPtr.Zero)
                {
                    DXEntity targetEnt = __instance;
                    DXPhysicWorld.Invoke(() =>
                    {
                        if (targetEnt != null && !targetEnt.Disposed
                            && GameBridge.IsBuildingInfected(targetEnt)
                            && targetEnt.Body != null && targetEnt.Body.Handle != IntPtr.Zero)
                        {
                            targetEnt.Body.CategoryMask &= ~HasPeopleMask;
                        }
                    });
                }
            }
            if (LockstepClock.IsDeterministicModeActive)
            {
                ZombieWatcherCoarseGrid.OnEntityBodyMaskRefreshed(__instance);
                TargetOccupancyGrid.OnEntityBodyMaskRefreshed(__instance);
                ActiveUpdateEntityManager.OnEntityMaskOrTeamRefreshed(__instance);
                if (PrecomputedPerceptionManager.InWatchWindow)
                    PrecomputedPerceptionManager.NotifyEntityGridOrMaskMutated(__instance);
                SwarmAlgorithmicOptManager.NotifyPlayerPrecompDirtyEntity(__instance, isDeath: false);
            }
        }
    }

    [HarmonyPatch]
    public static class ZombieWatcherFastPathPatch
    {
        private delegate bool FastWatcherCheckDelegate(object watcher, out float watchRange, out int cellX, out int cellY);

        private static bool _metaInit;
        private static FastWatcherCheckDelegate _fastCheck;

        public static MethodBase TargetMethod()
        {
            var tWatcher = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CEntityWatcher);
            if (tWatcher == null) return null;
            EnsureMeta();
            return AccessTools.Method(tWatcher, ObfuscatedSymbols.Method_CEntityWatcher_UpdateWatch, new[] { typeof(bool) });
        }

        private static void EnsureMeta()
        {
            if (_metaInit) return;
            _metaInit = true;
            try
            {
                var asm = GameBridge.GameAssembly;
                if (asm == null) return;

                Type tWatcher = asm.GetType(ObfuscatedSymbols.Type_CEntityWatcher);
                Type tZombie = asm.GetType(ObfuscatedSymbols.Type_Zombie);
                Type tZxEnt = GameBridge.TypeZXEntity ?? asm.GetType("ZX.Entities.ZXEntity");
                if (tWatcher == null || tZombie == null || tZxEnt == null) return;

                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var fTargetMask = tWatcher.GetField(ObfuscatedSymbols.Field_CEntityWatcher_TargetMask, F);
                var fTargetEnt = tWatcher.GetField(ObfuscatedSymbols.Field_CEntityWatcher_TargetEntity, F);
                var mGetWasAttacked = tWatcher.GetProperty("WasAttacked", F)?.GetGetMethod(true);
                var mGetCompEntity = typeof(DXComponent).GetProperty("Entity", F)?.GetGetMethod(true);
                var mGetDisposed = typeof(DXEntity).GetProperty("Disposed", F)?.GetGetMethod(true);
                var fRawCell = typeof(DXEntity).GetField("_Cell", F);
                var mGetParams = AccessTools.Method(tZxEnt, ObfuscatedSymbols.Method_ZXEntity_GetParams, Type.EmptyTypes);
                var mGetRangeBonus = tZxEnt.GetProperty("RangeBonus", F)?.GetGetMethod(true);
                var tParams = mGetParams?.ReturnType;
                var mGetWatchRange = tParams != null ? tParams.GetProperty("WatchRange", F)?.GetGetMethod(true) : null;
                var mPointX = typeof(Point).GetProperty("X")?.GetGetMethod();
                var mPointY = typeof(Point).GetProperty("Y")?.GetGetMethod();

                if (fTargetMask == null || fTargetEnt == null || mGetWasAttacked == null || mGetCompEntity == null ||
                    mGetDisposed == null || fRawCell == null || mGetParams == null || mGetRangeBonus == null ||
                    mGetWatchRange == null || mPointX == null || mPointY == null)
                    return;

                var dm = new DynamicMethod("TABCoop_TryGetZombieWatcherFastCheck", typeof(bool),
                    new[] { typeof(object), typeof(float).MakeByRefType(), typeof(int).MakeByRefType(), typeof(int).MakeByRefType() },
                    typeof(ZombieWatcherFastPathPatch).Module, skipVisibility: true);
                var il = dm.GetILGenerator();

                var locW = il.DeclareLocal(tWatcher);
                var locZ = il.DeclareLocal(tZombie);
                var locParams = il.DeclareLocal(tParams);
                var locCell = il.DeclareLocal(typeof(Point));
                var lblRetFalse = il.DefineLabel();

                // if (watcher == null) goto lblRetFalse;
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Brfalse, lblRetFalse);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, tWatcher);
                il.Emit(OpCodes.Stloc, locW);

                // if (w._targetMask != 0x8000u) goto lblRetFalse;
                il.Emit(OpCodes.Ldloc, locW);
                il.Emit(OpCodes.Ldfld, fTargetMask);
                il.Emit(OpCodes.Ldc_I4, 0x8000);
                il.Emit(OpCodes.Bne_Un, lblRetFalse);

                // if (w._targetEntity != null) goto lblRetFalse;
                il.Emit(OpCodes.Ldloc, locW);
                il.Emit(OpCodes.Ldfld, fTargetEnt);
                il.Emit(OpCodes.Brtrue, lblRetFalse);

                // if (w.WasAttacked) goto lblRetFalse;
                il.Emit(OpCodes.Ldloc, locW);
                il.Emit(OpCodes.Callvirt, mGetWasAttacked);
                il.Emit(OpCodes.Brtrue, lblRetFalse);

                // z = w.Entity as Zombie; if (z == null || z.Disposed) goto lblRetFalse;
                il.Emit(OpCodes.Ldloc, locW);
                il.Emit(OpCodes.Callvirt, mGetCompEntity);
                il.Emit(OpCodes.Isinst, tZombie);
                il.Emit(OpCodes.Stloc, locZ);
                il.Emit(OpCodes.Ldloc, locZ);
                il.Emit(OpCodes.Brfalse, lblRetFalse);
                il.Emit(OpCodes.Ldloc, locZ);
                il.Emit(OpCodes.Callvirt, mGetDisposed);
                il.Emit(OpCodes.Brtrue, lblRetFalse);

                // p = z.Params; if (p == null) goto lblRetFalse;
                il.Emit(OpCodes.Ldloc, locZ);
                il.Emit(OpCodes.Callvirt, mGetParams);
                il.Emit(OpCodes.Stloc, locParams);
                il.Emit(OpCodes.Ldloc, locParams);
                il.Emit(OpCodes.Brfalse, lblRetFalse);

                // watchRange = (float)p.WatchRange + (float)z.RangeBonus;
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldloc, locParams);
                il.Emit(OpCodes.Callvirt, mGetWatchRange);
                il.Emit(OpCodes.Conv_R4);
                il.Emit(OpCodes.Ldloc, locZ);
                il.Emit(OpCodes.Callvirt, mGetRangeBonus);
                il.Emit(OpCodes.Conv_R4);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stind_R4);

                // cell = z._Cell; cellX = cell.X; cellY = cell.Y;
                il.Emit(OpCodes.Ldloc, locZ);
                il.Emit(OpCodes.Ldfld, fRawCell);
                il.Emit(OpCodes.Stloc, locCell);

                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldloca, locCell);
                il.Emit(OpCodes.Call, mPointX);
                il.Emit(OpCodes.Stind_I4);

                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Ldloca, locCell);
                il.Emit(OpCodes.Call, mPointY);
                il.Emit(OpCodes.Stind_I4);

                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ret);

                il.MarkLabel(lblRetFalse);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldc_R4, 0f);
                il.Emit(OpCodes.Stind_R4);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stind_I4);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stind_I4);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);

                _fastCheck = (FastWatcherCheckDelegate)dm.CreateDelegate(typeof(FastWatcherCheckDelegate));
                ModLogger.Info("[Perf] Compiled DynamicMethod TABCoop_TryGetZombieWatcherFastCheck.");
            }
            catch (Exception ex)
            {
                _fastCheck = null;
                ModLogger.Warn($"[Perf] TryGetZombieWatcherFastCheck compile failed: {ex.Message}");
            }
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance)
        {
            if (!LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel || LockstepClock.InInitLevel || _fastCheck == null)
                return true;
            if (!ZombieWatcherCoarseGrid.IsReadyForCurrentTick())
                return true;

            if (_fastCheck(__instance, out float watchRange, out int cellX, out int cellY)
                && ZombieWatcherCoarseGrid.IsAreaEmptyAroundZombie(cellX, cellY, watchRange))
            {
                if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                    Interlocked.Increment(ref DeterministicSandboxPatches.DiagTickWatcherBypassed);
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch]
    public static class LevelStateShowFullMapSyncPatch
    {
        public static MethodBase TargetMethod()
        {
            var t = Core.GameBridge.GameAssembly?.GetType("ZX.ZXLevelState");
            return t?.GetProperty("ShowFullMap", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetSetMethod(true);
        }

        [HarmonyPostfix]
        public static void Postfix([HarmonyArgument(0)] bool value)
        {
            Sync.FactionContextManager.OnNativeShowFullMapSet(value);
        }
    }

    // =========================================================================
    // Stage 4B-1: Conservative 2-tier bitmap + supercover DDA fast-pass for
    // DXEntity.IsFreePhysicPath(destiny, 1u) (Geography / static 1u colliders).
    // Any cell within 1.05 units of any Chipmunk body with (CategoryMask & 1u) != 0
    // is ref-counted so open-field string-pull segments skip native Space_RayCast
    // with 0 false negatives, while near-obstacle segments fall back to Chipmunk.
    // =========================================================================
    internal static class Physics1uGrid
    {
        private struct CellRect
        {
            public int X0, Y0, X1, Y1;
            public short CoreX0, CoreY0, CoreX1, CoreY1;
            public bool Dynamic1u;
            public bool HasCore;
        }

        private const int CoarseShift = 3; // 8x8 cells per coarse tile
        private static readonly object _sync = new object();
        private static readonly Dictionary<DXPhysicBody, CellRect> _tracked = new Dictionary<DXPhysicBody, CellRect>(4096);
        private static ushort[] _cellRefCount = Array.Empty<ushort>();
        private static ushort[] _coarseRefCount = Array.Empty<ushort>();
        private static ushort[] _solid1uRefCount = Array.Empty<ushort>();
        private static byte[] _erodedSolid1u = Array.Empty<byte>();
        private static int _nCells;
        private static int _coarseDim;
        private static int _dynamic1uCount;
        private static DXLevel _builtLevel;
        private static readonly bool _disabledByEnv = string.Equals(Environment.GetEnvironmentVariable("TABCOOP_DISABLE_PHYS1U"), "1", StringComparison.Ordinal);
        private static bool _needsRebuild = true;
        private static volatile bool _ready;

        internal static void Invalidate()
        {
            lock (_sync)
            {
                _tracked.Clear();
                if (_cellRefCount.Length > 0) Array.Clear(_cellRefCount, 0, _cellRefCount.Length);
                if (_coarseRefCount.Length > 0) Array.Clear(_coarseRefCount, 0, _coarseRefCount.Length);
                if (_solid1uRefCount.Length > 0) Array.Clear(_solid1uRefCount, 0, _solid1uRefCount.Length);
                if (_erodedSolid1u.Length > 0) Array.Clear(_erodedSolid1u, 0, _erodedSolid1u.Length);
                _dynamic1uCount = 0;
                _builtLevel = null;
                _needsRebuild = true;
                _ready = false;
            }
        }

        internal static bool IsReadyForFastQuery()
        {
            return !_disabledByEnv && _ready && !_needsRebuild && _dynamic1uCount == 0 && _nCells > 0;
        }

        private static bool TryComputePaddedBounds(DXPhysicBody body, int nCells, out CellRect rect, out bool hasEntity)
        {
            rect = default;
            hasEntity = false;
            if (body == null || body.Handle == IntPtr.Zero || nCells <= 0) return false;
            if (!DeterministicPhysics.DeterministicPhysicsWorld.HasCollisionShape(body)) return false;

            float left = float.MaxValue, top = float.MaxValue, right = float.MinValue, bottom = float.MinValue;
            // Read native body center (cpBody->p) and extents; DXPhysicsNative.Body_GetSize returns
            // negative Height (-h) for cpPolyShape rectangles (including all CAccesibleLayer terrain colliders).
            PointF center = body.PhysicPosition;
            SizeF ps = body.PhysicSize;
            float pw = Math.Abs(ps.Width);
            float ph = Math.Abs(ps.Height);
            if (pw > 0f && ph > 0f)
            {
                float hx = pw * 0.5f;
                float hy = ph * 0.5f;
                left = center.X - hx;
                right = center.X + hx;
                top = center.Y - hy;
                bottom = center.Y + hy;
            }

            var e = body.GameEntity;
            hasEntity = e != null;
            bool isDyn = e != null ? e.PhysicalType == DXBodyType.Dynamic : body.BodyType == DXBodyType.Dynamic;
            if (e != null)
            {
                Rectangle cellRect = e.CellArea;
                if (e.PhysicalType == DXBodyType.Static && e.Template != null)
                {
                    if (e.Template.CellAreaMode == DXTypeOfCellAreaMode.MaxArea) cellRect = e.MaxCellArea;
                    else if (e.Template.CellAreaMode == DXTypeOfCellAreaMode.MinArea) cellRect = e.MinCellArea;
                }
                if (cellRect.Width > 0 && cellRect.Height > 0)
                {
                    if (cellRect.Left < left) left = cellRect.Left;
                    if (cellRect.Top < top) top = cellRect.Top;
                    if (cellRect.Right > right) right = cellRect.Right;
                    if (cellRect.Bottom > bottom) bottom = cellRect.Bottom;
                }
                if (e.PhysicalShape == DXPhysicalShape.Circle || e.PhysicalShape == DXPhysicalShape.None)
                {
                    float r = cellRect.Width > 0 ? cellRect.Width * 0.5f : e.Size.Width * 0.5f;
                    PointF ep = e.Position;
                    if (ep.X - r < left) left = ep.X - r;
                    if (ep.Y - r < top) top = ep.Y - r;
                    if (ep.X + r > right) right = ep.X + r;
                    if (ep.Y + r > bottom) bottom = ep.Y + r;
                }
            }

            if (left > right || top > bottom || float.IsNaN(left) || float.IsInfinity(left))
                return false;

            // Pad by 1.05 units: guarantees any centerline in unmarked cells stays > 0.90 units away
            // (covering all entity radii <= 0.90f passed to IsFreePhysicPath).
            const float pad = 1.05f;
            int x0 = (int)Math.Floor(left - pad); if (x0 < 0) x0 = 0;
            int y0 = (int)Math.Floor(top - pad); if (y0 < 0) y0 = 0;
            int x1 = (int)Math.Floor(right + pad); if (x1 >= nCells) x1 = nCells - 1;
            int y1 = (int)Math.Floor(bottom + pad); if (y1 >= nCells) y1 = nCells - 1;
            if (x0 > x1 || y0 > y1) return false;

            // Compute exact interior solid core for static axis-aligned cpPolyShape rectangles (ps.Height < 0f or Static Rectangle)
            bool hasCore = false;
            short cx0 = 0, cy0 = 0, cx1 = -1, cy1 = -1;
            bool isAxisAlignedRect = !isDyn
                && pw >= 1f && ph >= 1f
                && (ps.Height < 0f || (hasEntity && e.PhysicalShape == DXPhysicalShape.Rectangle))
                && body.PhysicAngle == 0f;
            if (isAxisAlignedRect)
            {
                float rLeft = center.X - pw * 0.5f;
                float rRight = center.X + pw * 0.5f;
                float rTop = center.Y - ph * 0.5f;
                float rBottom = center.Y + ph * 0.5f;
                int icx0 = Math.Max(0, (int)Math.Ceiling(rLeft + 0.01f));
                int icy0 = Math.Max(0, (int)Math.Ceiling(rTop + 0.01f));
                int icx1 = Math.Min(nCells - 1, (int)Math.Floor(rRight - 0.01f) - 1);
                int icy1 = Math.Min(nCells - 1, (int)Math.Floor(rBottom - 0.01f) - 1);
                if (icx0 <= icx1 && icy0 <= icy1)
                {
                    hasCore = true;
                    cx0 = (short)icx0;
                    cy0 = (short)icy0;
                    cx1 = (short)icx1;
                    cy1 = (short)icy1;
                }
            }

            rect = new CellRect
            {
                X0 = x0, Y0 = y0, X1 = x1, Y1 = y1,
                CoreX0 = cx0, CoreY0 = cy0, CoreX1 = cx1, CoreY1 = cy1,
                Dynamic1u = isDyn,
                HasCore = hasCore
            };
            return true;
        }

        private static void RefreshErodedRegion(int minX, int minY, int maxX, int maxY)
        {
            int nCells = _nCells;
            if (nCells <= 2) return;
            if (minX < 1) minX = 1;
            if (minY < 1) minY = 1;
            if (maxX > nCells - 2) maxX = nCells - 2;
            if (maxY > nCells - 2) maxY = nCells - 2;
            ushort[] solid = _solid1uRefCount;
            byte[] eroded = _erodedSolid1u;
            for (int y = minY; y <= maxY; y++)
            {
                int r0 = (y - 1) * nCells;
                int r1 = y * nCells;
                int r2 = (y + 1) * nCells;
                for (int x = minX; x <= maxX; x++)
                {
                    bool all9 = solid[r1 + x] != 0
                        && solid[r1 + x - 1] != 0 && solid[r1 + x + 1] != 0
                        && solid[r0 + x - 1] != 0 && solid[r0 + x] != 0 && solid[r0 + x + 1] != 0
                        && solid[r2 + x - 1] != 0 && solid[r2 + x] != 0 && solid[r2 + x + 1] != 0;
                    eroded[r1 + x] = all9 ? (byte)1 : (byte)0;
                }
            }
        }

        private static void ApplyDelta(in CellRect r, int delta, bool refreshErodedNow = true)
        {
            int nCells = _nCells;
            int dim = _coarseDim;
            for (int y = r.Y0; y <= r.Y1; y++)
            {
                int row = y * nCells;
                int cyRow = (y >> CoarseShift) * dim;
                for (int x = r.X0; x <= r.X1; x++)
                {
                    int idx = row + x;
                    int next = _cellRefCount[idx] + delta;
                    _cellRefCount[idx] = (ushort)(next > 0 ? (next <= ushort.MaxValue ? next : ushort.MaxValue) : 0);

                    int cIdx = cyRow + (x >> CoarseShift);
                    int cNext = _coarseRefCount[cIdx] + delta;
                    _coarseRefCount[cIdx] = (ushort)(cNext > 0 ? (cNext <= ushort.MaxValue ? cNext : ushort.MaxValue) : 0);
                }
            }

            if (r.HasCore && _solid1uRefCount.Length >= nCells * nCells)
            {
                for (int y = r.CoreY0; y <= r.CoreY1; y++)
                {
                    int row = y * nCells;
                    for (int x = r.CoreX0; x <= r.CoreX1; x++)
                    {
                        int idx = row + x;
                        int next = _solid1uRefCount[idx] + delta;
                        _solid1uRefCount[idx] = (ushort)(next > 0 ? (next <= ushort.MaxValue ? next : ushort.MaxValue) : 0);
                    }
                }
                if (refreshErodedNow && _erodedSolid1u.Length >= nCells * nCells)
                    RefreshErodedRegion(r.CoreX0 - 1, r.CoreY0 - 1, r.CoreX1 + 1, r.CoreY1 + 1);
            }
        }

        internal static void EnsureSynced(DXGame game)
        {
            if (game == null || LockstepClock.LoadingLevel)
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
            if (_ready && !_needsRebuild && ReferenceEquals(_builtLevel, level) && _nCells == nCells)
                return;

            lock (_sync)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                _ready = false;
                _needsRebuild = true;
                _tracked.Clear();
                _dynamic1uCount = 0;
                _nCells = nCells;
                _coarseDim = (nCells + ((1 << CoarseShift) - 1)) >> CoarseShift;
                int cellLen = nCells * nCells;
                int coarseLen = _coarseDim * _coarseDim;
                if (_cellRefCount.Length < cellLen) _cellRefCount = new ushort[cellLen];
                else Array.Clear(_cellRefCount, 0, cellLen);
                if (_coarseRefCount.Length < coarseLen) _coarseRefCount = new ushort[coarseLen];
                else Array.Clear(_coarseRefCount, 0, coarseLen);
                if (_solid1uRefCount.Length < cellLen) _solid1uRefCount = new ushort[cellLen];
                else Array.Clear(_solid1uRefCount, 0, cellLen);
                if (_erodedSolid1u.Length < cellLen) _erodedSolid1u = new byte[cellLen];
                else Array.Clear(_erodedSolid1u, 0, cellLen);

                int noEntityCount = 0;
                int entityCount = 0;
                int skippedCount = 0;
                var bodies = DXPhysicWorld.Bodies;
                if (bodies != null)
                {
                    for (int i = 0; i < bodies.Count; i++)
                    {
                        DXPhysicBody b = bodies[i];
                        if (b == null || b.Handle == IntPtr.Zero) continue;
                        if (!DeterministicPhysics.DeterministicPhysicsWorld.HasCollisionShape(b)) continue;
                        if ((b.CategoryMask & 1u) == 0u) continue;
                        if (TryComputePaddedBounds(b, nCells, out CellRect r, out bool hasEntity))
                        {
                            _tracked[b] = r;
                            if (r.Dynamic1u) _dynamic1uCount++;
                            if (hasEntity) entityCount++;
                            else noEntityCount++;
                            ApplyDelta(in r, +1, refreshErodedNow: false);
                        }
                        else
                        {
                            skippedCount++;
                        }
                    }
                }

                RefreshErodedRegion(1, 1, nCells - 2, nCells - 2);

                int blockedCells = 0;
                int erodedCoreCells = 0;
                for (int i = 0; i < cellLen; i++)
                {
                    if (_cellRefCount[i] != 0) blockedCells++;
                    if (_erodedSolid1u[i] != 0) erodedCoreCells++;
                }
                int blockedCoarse = 0;
                for (int i = 0; i < coarseLen; i++)
                    if (_coarseRefCount[i] != 0) blockedCoarse++;

                _builtLevel = level;
                _needsRebuild = false;
                _ready = true;
                sw.Stop();
                ModLogger.Info($"[Perf] Physics1uGrid built: tracked={_tracked.Count} (terrain/noEntity={noEntityCount}, entity={entityCount}, dyn1u={_dynamic1uCount}, skipped={skippedCount}), blockedCells={blockedCells}/{cellLen}, erodedSolidCore={erodedCoreCells}, blockedCoarse={blockedCoarse}/{coarseLen}, nCells={nCells}, {sw.Elapsed.TotalMilliseconds:F2}ms");
            }
        }

        internal static void OnBodyCategoryMaskSet(DXPhysicBody body, uint newMask)
        {
            if (!_ready || _needsRebuild || body == null || LockstepClock.LoadingLevel) return;
            bool has1u = (newMask & 1u) != 0u;
            lock (_sync)
            {
                if (!_ready || _needsRebuild) return;
                bool wasTracked = _tracked.TryGetValue(body, out CellRect oldRect);
                if (!has1u && !wasTracked) return;

                CellRect newRect = default;
                bool hasNew = has1u
                    && body.Handle != IntPtr.Zero
                    && DeterministicPhysics.DeterministicPhysicsWorld.HasCollisionShape(body)
                    && TryComputePaddedBounds(body, _nCells, out newRect, out _);

                if (wasTracked && hasNew
                    && oldRect.X0 == newRect.X0 && oldRect.Y0 == newRect.Y0
                    && oldRect.X1 == newRect.X1 && oldRect.Y1 == newRect.Y1
                    && oldRect.HasCore == newRect.HasCore
                    && oldRect.CoreX0 == newRect.CoreX0 && oldRect.CoreY0 == newRect.CoreY0
                    && oldRect.CoreX1 == newRect.CoreX1 && oldRect.CoreY1 == newRect.CoreY1
                    && oldRect.Dynamic1u == newRect.Dynamic1u)
                {
                    return;
                }

                if (wasTracked)
                {
                    ApplyDelta(in oldRect, -1);
                    if (oldRect.Dynamic1u && _dynamic1uCount > 0) _dynamic1uCount--;
                    _tracked.Remove(body);
                }
                if (hasNew)
                {
                    _tracked[body] = newRect;
                    if (newRect.Dynamic1u) _dynamic1uCount++;
                    ApplyDelta(in newRect, +1);
                }
            }
        }

        internal static void OnBodyGeometryChanged(DXPhysicBody body)
        {
            if (!_ready || _needsRebuild || body == null || LockstepClock.LoadingLevel) return;
            // DXPhysicsNative.Body_GetCategoryMask dereferences [Handle+0x88] (cpShape) without a null
            // check, unlike Body_SetCategoryMask / Body_GetSize. Shape-less bodies (DXPhysicalShape.None
            // via DXPhysicBody.Create) leave [Handle+0x88] == IntPtr.Zero and would AV if queried.
            IntPtr handle = body.Handle;
            uint mask = (handle != IntPtr.Zero && DeterministicPhysics.DeterministicPhysicsWorld.HasCollisionShape(body))
                ? body.CategoryMask
                : 0u;
            if ((mask & 1u) == 0u && _tracked.Count == 0) return;
            OnBodyCategoryMaskSet(body, mask);
        }

        internal static void OnBodyDisposing(DXPhysicBody body)
        {
            if (body == null || _tracked.Count == 0) return;
            lock (_sync)
            {
                if (_tracked.TryGetValue(body, out CellRect oldRect))
                {
                    if (_ready && !_needsRebuild)
                        ApplyDelta(in oldRect, -1);
                    if (oldRect.Dynamic1u && _dynamic1uCount > 0) _dynamic1uCount--;
                    _tracked.Remove(body);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsSegmentClearOf1u(PointF a, PointF b, float radius)
        {
            return TryEvaluateSegment1uFast(a, b, radius, allowFastReject: false, out bool freeRes) && freeRes;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryEvaluateSegment1uFast(PointF a, PointF b, float radius, bool allowFastReject, out bool isFreeResult)
        {
            isFreeResult = false;
            if (!IsReadyForFastQuery() || radius > 0.90f)
                return false;

            float ax = a.X, ay = a.Y, bx = b.X, by = b.Y;
            int nCells = _nCells;
            if (float.IsNaN(ax) || float.IsNaN(ay) || float.IsNaN(bx) || float.IsNaN(by))
                return false;
            if (ax < 0f || ay < 0f || bx < 0f || by < 0f || ax >= nCells || ay >= nCells || bx >= nCells || by >= nCells)
                return false;

            int minX = (int)Math.Floor(ax < bx ? ax : bx);
            int minY = (int)Math.Floor(ay < by ? ay : by);
            int maxX = (int)Math.Floor(ax > bx ? ax : bx);
            int maxY = (int)Math.Floor(ay > by ? ay : by);
            if (minX < 0 || minY < 0 || maxX >= nCells || maxY >= nCells)
                return false;

            int x = (int)Math.Floor(ax);
            int y = (int)Math.Floor(ay);
            int ex = (int)Math.Floor(bx);
            int ey = (int)Math.Floor(by);

            // Tier 0 (Module M1): Sampled + DDA Fast-Reject on 1-cell eroded static solid 1u core.
            // When start cell is outside solid rock (_solid1uRefCount == 0) and any centerline cell enters
            // _erodedSolid1u != 0 (>= 1.0 cell inside solid rock while offset <= 0.5f), both parallel rays
            // in DXPhysicWorld.IsFreePath are guaranteed by Intermediate Value Theorem to intersect a 1u shape.
            ushort[] cells = _cellRefCount;
            byte[] eroded = _erodedSolid1u;
            // Start cell must have cells[start] == 0 (>1.05f outside ALL 1u shapes) so neither parallel ray
            // starts already inside a cpPolyShape (where Chipmunk cpSegmentQuery ignores internal starts!).
            bool canReject = allowFastReject
                && radius <= 0.50f
                && eroded.Length >= nCells * nCells
                && cells.Length >= nCells * nCells
                && cells[y * nCells + x] == 0
                && ((bx - ax) * (bx - ax) + (by - ay) * (by - ay) > 0.04f);

            if (canReject)
            {
                if (eroded[ey * nCells + ex] != 0)
                    return true; // isFreeResult == false
                int mx = (int)((ax + bx) * 0.5f);
                int my = (int)((ay + by) * 0.5f);
                if (eroded[my * nCells + mx] != 0)
                    return true;
                int q1x = (int)(ax * 0.75f + bx * 0.25f);
                int q1y = (int)(ay * 0.75f + by * 0.25f);
                if (eroded[q1y * nCells + q1x] != 0)
                    return true;
                int q3x = (int)(ax * 0.25f + bx * 0.75f);
                int q3y = (int)(ay * 0.25f + by * 0.75f);
                if (eroded[q3y * nCells + q3x] != 0)
                    return true;
            }

            // Tier 1: 8x8 coarse empty check when segment AABB touches at most 2x2 coarse tiles
            int cx0 = minX >> CoarseShift;
            int cy0 = minY >> CoarseShift;
            int cx1 = maxX >> CoarseShift;
            int cy1 = maxY >> CoarseShift;
            if ((cx1 - cx0) <= 1 && (cy1 - cy0) <= 1)
            {
                int dim = _coarseDim;
                ushort[] coarse = _coarseRefCount;
                bool anyCoarse = false;
                for (int cy = cy0; cy <= cy1 && !anyCoarse; cy++)
                {
                    int cRow = cy * dim;
                    for (int cx = cx0; cx <= cx1; cx++)
                    {
                        if (coarse[cRow + cx] != 0)
                        {
                            anyCoarse = true;
                            break;
                        }
                    }
                }
                if (!anyCoarse)
                {
                    isFreeResult = true;
                    return true;
                }
            }

            // Tier 2: Supercover Amanatides-Woo DDA across conservative _cellRefCount & eroded solid core
            bool touchedPad = cells[y * nCells + x] != 0 || cells[ey * nCells + ex] != 0;
            if (touchedPad && !canReject)
                return false;
            if (x == ex && y == ey)
            {
                if (!touchedPad)
                {
                    isFreeResult = true;
                    return true;
                }
                return false;
            }

            double dx = (double)bx - ax;
            double dy = (double)by - ay;
            int stepX = dx > 0.0 ? 1 : (dx < 0.0 ? -1 : 0);
            int stepY = dy > 0.0 ? 1 : (dy < 0.0 ? -1 : 0);
            double tDeltaX = stepX != 0 ? Math.Abs(1.0 / dx) : 1e30;
            double tDeltaY = stepY != 0 ? Math.Abs(1.0 / dy) : 1e30;
            double tMaxX = stepX > 0 ? ((x + 1.0 - ax) * tDeltaX) : (stepX < 0 ? ((ax - x) * tDeltaX) : 1e30);
            double tMaxY = stepY > 0 ? ((y + 1.0 - ay) * tDeltaY) : (stepY < 0 ? ((ay - y) * tDeltaY) : 1e30);

            int maxSteps = Math.Abs(ex - x) + Math.Abs(ey - y) + 4;
            while ((x != ex || y != ey) && maxSteps-- > 0)
            {
                if (x != ex && y != ey)
                {
                    double diff = tMaxX - tMaxY;
                    if (Math.Abs(diff) < 1e-5)
                    {
                        int nx = x + stepX;
                        int ny = y + stepY;
                        if ((uint)nx >= (uint)nCells || (uint)ny >= (uint)nCells) return false;
                        if (!touchedPad && (cells[y * nCells + nx] != 0 || cells[ny * nCells + x] != 0))
                        {
                            touchedPad = true;
                            if (!canReject) return false;
                        }
                        x = nx;
                        y = ny;
                        tMaxX += tDeltaX;
                        tMaxY += tDeltaY;
                    }
                    else if (diff < 0.0)
                    {
                        x += stepX;
                        tMaxX += tDeltaX;
                    }
                    else
                    {
                        y += stepY;
                        tMaxY += tDeltaY;
                    }
                }
                else if (x != ex)
                {
                    x += stepX;
                    tMaxX += tDeltaX;
                }
                else
                {
                    y += stepY;
                    tMaxY += tDeltaY;
                }

                if ((uint)x >= (uint)nCells || (uint)y >= (uint)nCells)
                    return false;

                int idx = y * nCells + x;
                if (canReject && eroded[idx] != 0)
                {
                    isFreeResult = false;
                    return true;
                }
                if (!touchedPad && cells[idx] != 0)
                {
                    touchedPad = true;
                    if (!canReject) return false;
                }
            }

            if (!touchedPad && x == ex && y == ey)
            {
                isFreeResult = true;
                return true;
            }
            return false;
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), "CategoryMask", MethodType.Setter)]
    public static class PhysicBodyCategoryMaskPatch
    {
        [HarmonyPostfix]
        public static void Postfix(DXPhysicBody __instance, uint value)
        {
            if (LockstepClock.IsDeterministicModeActive)
                Physics1uGrid.OnBodyCategoryMaskSet(__instance, value);
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), "PhysicSize", MethodType.Setter)]
    public static class PhysicBodySize1uPatch
    {
        [HarmonyPostfix]
        public static void Postfix(DXPhysicBody __instance)
        {
            if (LockstepClock.IsDeterministicModeActive)
                Physics1uGrid.OnBodyGeometryChanged(__instance);
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.TeleportTo), new[] { typeof(PointF) })]
    public static class PhysicBodyTeleport1uPatch
    {
        [HarmonyPostfix]
        public static void Postfix(DXPhysicBody __instance)
        {
            if (LockstepClock.IsDeterministicModeActive)
                Physics1uGrid.OnBodyGeometryChanged(__instance);
        }
    }

    [HarmonyPatch(typeof(DXPhysicBody), "Dispose")]
    public static class PhysicBodyDispose1uPatch
    {
        [HarmonyPrefix]
        public static void Prefix(DXPhysicBody __instance)
        {
            if (LockstepClock.IsDeterministicModeActive)
                Physics1uGrid.OnBodyDisposing(__instance);
        }
    }

    [HarmonyPatch(typeof(DXPhysicWorld), "Clear")]
    public static class PhysicWorldClear1uPatch
    {
        [HarmonyPostfix]
        public static void Postfix()
        {
            Physics1uGrid.Invalidate();
        }
    }

    /// <summary>
    /// Defers patching static DXPhysicBody.Create* factory methods until after DXPhysicWorld.Init()
    /// has allocated DXPhysicWorld.Bodies. Patching them at startup before ZXGame initializes physics
    /// triggers DXPhysicBody..cctor() (Empty = new DXPhysicBody()) while Bodies == null, permanently
    /// poisoning DXPhysicBody with a cached TypeInitializationException for the whole AppDomain.
    /// </summary>
    [HarmonyPatch(typeof(DXPhysicWorld), nameof(DXPhysicWorld.Init), new[] { typeof(int) })]
    public static class PhysicWorldInitCreate1uPatches
    {
        private static int _applied;

        [HarmonyPostfix]
        public static void Postfix()
        {
            if (Interlocked.Exchange(ref _applied, 1) != 0)
                return;
            var harmony = TABCoopMod.Bootstrap.ModEntry.HarmonyInstance;
            if (harmony == null || DXPhysicWorld.Bodies == null)
                return;

            try
            {
                var postfix = new HarmonyMethod(typeof(PhysicWorldInitCreate1uPatches), nameof(CreateBodyPostfix));
                var targets = new MethodInfo[]
                {
                    AccessTools.Method(typeof(DXPhysicBody), nameof(DXPhysicBody.Create),
                        new[] { typeof(float), typeof(PointF), typeof(float), typeof(DXBodyType), typeof(object) }),
                    AccessTools.Method(typeof(DXPhysicBody), nameof(DXPhysicBody.CreateCircle),
                        new[] { typeof(float), typeof(PointF), typeof(float), typeof(DXBodyType), typeof(object) }),
                    AccessTools.Method(typeof(DXPhysicBody), nameof(DXPhysicBody.CreateRectangle),
                        new[] { typeof(float), typeof(RectangleF), typeof(DXBodyType), typeof(object) })
                };
                int patched = 0;
                for (int i = 0; i < targets.Length; i++)
                {
                    if (targets[i] != null)
                    {
                        harmony.Patch(targets[i], postfix: postfix);
                        patched++;
                    }
                }
                ModLogger.Info($"[Perf] Applied deferred DXPhysicBody.Create* Physics1uGrid patches ({patched}/3).");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[Perf] Failed to apply deferred DXPhysicBody.Create* patches: {ex.Message}");
            }
        }

        public static void CreateBodyPostfix(DXPhysicBody __result)
        {
            if (LockstepClock.IsDeterministicModeActive)
                Physics1uGrid.OnBodyGeometryChanged(__result);
        }
    }

    [HarmonyPatch(typeof(DXEntity), "IsFreePhysicPath", new[] { typeof(PointF), typeof(uint) })]
    public static class EntityFree1uPathFastPatch
    {
        internal static bool IsDiagonalCornerPinchBlocked(int dx, int dy, bool cardXAvailable, bool cardYAvailable)
        {
            if ((dx != 1 && dx != -1) || (dy != 1 && dy != -1))
                return false;
            return !cardXAvailable && !cardYAvailable;
        }

        private static bool IsEntityDiagonalPinchBlocked(DXEntity entity, PointF destiny)
        {
            Point cell = entity.Cell;
            Point targetCell = DXWorldGrid.CellFromPoint(destiny);
            int dx = targetCell.X - cell.X;
            int dy = targetCell.Y - cell.Y;
            if ((dx != 1 && dx != -1) || (dy != 1 && dy != -1))
                return false;
            return !DXWorldGrid.IsCellAvailable(cell.X + dx, cell.Y)
                && !DXWorldGrid.IsCellAvailable(cell.X, cell.Y + dy);
        }

        [HarmonyPrefix]
        public static bool Prefix(DXEntity __instance, PointF destiny, uint mask, ref bool __result)
        {
            if (mask != 1u || !LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel || __instance == null)
                return true;

            float radius = __instance.Size.Width / 3f;
            if (Physics1uGrid.TryEvaluateSegment1uFast(__instance.Position, destiny, radius, SwarmAlgorithmicOptManager.OptPhys1uRejectActive, out bool freeRes))
            {
                if (freeRes && IsEntityDiagonalPinchBlocked(__instance, destiny))
                    freeRes = false;

                if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                {
                    if (freeRes)
                        Interlocked.Increment(ref DeterministicSandboxPatches.DiagTickPath1uBypassed);
                    else
                        Interlocked.Increment(ref DeterministicSandboxPatches.DiagTickPath1uRejected);
                }
                __result = freeRes;
                return false;
            }
            return true;
        }

        [HarmonyPostfix]
        public static void Postfix(DXEntity __instance, PointF destiny, ref bool __result)
        {
            if (!__result || !LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel || __instance == null)
                return;

            // Keep DXEntity.IsFreePhysicPath aligned with CMovable's diagonal pinch guard
            // (`!IsCellAvailable(cx+dx, cy) && !IsCellAvailable(cx, cy+dy)`) so A* routes around
            // tight diagonal terrain/wall pinches instead of clearing Path into a zero-force stall.
            if (IsEntityDiagonalPinchBlocked(__instance, destiny))
                __result = false;
        }
    }

    // =========================================================================
    // Stage 4B-2: Order-preserving ActiveUpdateEntities compact list
    // Skips ~80k inert static terrain/resource entities inside DXGame._Entities
    // while maintaining exact relative order and handling add/remove/pooling.
    // =========================================================================
    internal static class ActiveUpdateEntityManager
    {
        private static readonly object _typeLock = new object();
        private static readonly Dictionary<Type, byte> _typeKindCache = new Dictionary<Type, byte>(128);
        private static readonly List<DXEntity> _activeEntities = new List<DXEntity>(32768);
        private static readonly Dictionary<DXEntity, int> _slotByEntity = new Dictionary<DXEntity, int>(32768);
        private static readonly List<DXEntity> _emptyCompletedList = new List<DXEntity>(0);
        private static readonly object _pendingAddLock = new object();
        private static readonly List<DXEntity> _pendingAddEntities = new List<DXEntity>(64);
        private static readonly HashSet<DXEntity> _pendingAddSet = new HashSet<DXEntity>();
        private static readonly List<DXEntity> _pendingAddDrainScratch = new List<DXEntity>(64);
        private static volatile int _pendingAddCount;
        internal static ushort[] ParkedTilePlusOne = new ushort[65536];
        internal static byte[] DormantStreakBySlot = new byte[65536];
        internal static int[] SlotHashCode = new int[65536];
        internal static int[] SlotRawIndex = new int[65536];
        internal static byte[] SlotPackedType = new byte[65536];
        private static int _parkedTrackedSlots;
        private static bool _pendingDirectPassThisTick;
        private static int _tombstoneCount;
        private static DXEntity _disposedTombstone;

        private static bool _metaInit;
        private static Type _tZXEntity;
        private static MethodInfo _mBaseDxOnUpdate;
        private static MethodInfo _mBaseZxOnUpdate;
        private static Func<DXGame, List<DXEntity>> _getRawEntities;
        private static Func<DXEntity, int> _getRawIndex;
        private static Func<DXEntity, bool> _hasEventOnUpdate;
        private static Func<DXEntity, bool> _hasNonNullMinimapColor;

        private static readonly bool _disabledByEnv = string.Equals(Environment.GetEnvironmentVariable("TABCOOP_DISABLE_ACTIVE_UPDATE"), "1", StringComparison.Ordinal);
        private static DXLevel _builtLevel;
        private static volatile bool _needsRebuildNextTick = true;
        private static volatile bool _usingActiveList;

        private static void EnsureMeta()
        {
            if (_metaInit) return;
            _metaInit = true;
            try
            {
                _tZXEntity = Core.GameBridge.TypeZXEntity ?? Core.GameBridge.GameAssembly?.GetType("ZX.Entities.ZXEntity");
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
                _mBaseDxOnUpdate = typeof(DXEntity).GetMethod("OnUpdate", F);
                _mBaseZxOnUpdate = _tZXEntity?.GetMethod("OnUpdate", F);

                var tomb = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(DXEntity)) as DXEntity;
                if (tomb != null)
                {
                    tomb.Flags = DXEntity.DXEntityFlags.Disposed | DXEntity.DXEntityFlags.FreeingToPool;
                    _disposedTombstone = tomb;
                }

                var fEntities = typeof(DXGame).GetField("_Entities", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fEntities != null)
                {
                    var dm = new DynamicMethod("TABCoop_GetGameEntitiesList", typeof(List<DXEntity>), new[] { typeof(DXGame) },
                        typeof(ActiveUpdateEntityManager).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fEntities);
                    il.Emit(OpCodes.Ret);
                    _getRawEntities = (Func<DXGame, List<DXEntity>>)dm.CreateDelegate(typeof(Func<DXGame, List<DXEntity>>));
                }

                var fIndex = typeof(DXEntity).GetField("_Index", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fIndex != null)
                {
                    var dm = new DynamicMethod("TABCoop_GetEntityIndex", typeof(int), new[] { typeof(DXEntity) },
                        typeof(ActiveUpdateEntityManager).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fIndex);
                    il.Emit(OpCodes.Ret);
                    _getRawIndex = (Func<DXEntity, int>)dm.CreateDelegate(typeof(Func<DXEntity, int>));
                }

                FieldInfo fEvtUpd = null;
                foreach (var fi in typeof(DXEntity).GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (fi.FieldType == typeof(Action) && fi.Name.IndexOf("EventOnUpdate", StringComparison.Ordinal) >= 0)
                    {
                        fEvtUpd = fi;
                        break;
                    }
                }
                if (fEvtUpd != null)
                {
                    var dm = new DynamicMethod("TABCoop_HasEventOnUpdate", typeof(bool), new[] { typeof(DXEntity) },
                        typeof(ActiveUpdateEntityManager).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fEvtUpd);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Cgt_Un);
                    il.Emit(OpCodes.Ret);
                    _hasEventOnUpdate = (Func<DXEntity, bool>)dm.CreateDelegate(typeof(Func<DXEntity, bool>));
                }

                var mGetMm = Core.GameBridge.FindMinimapColorGetter(_tZXEntity);
                if (mGetMm != null && mGetMm.ReturnType == typeof(Color?))
                {
                    var mHasVal = typeof(Color?).GetProperty("HasValue")?.GetGetMethod();
                    if (mHasVal != null)
                    {
                        var dm = new DynamicMethod("TABCoop_HasMinimapColor", typeof(bool), new[] { typeof(DXEntity) },
                            typeof(ActiveUpdateEntityManager).Module, skipVisibility: true);
                        var il = dm.GetILGenerator();
                        var loc = il.DeclareLocal(typeof(Color?));
                        var lblFalse = il.DefineLabel();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Isinst, _tZXEntity);
                        il.Emit(OpCodes.Dup);
                        il.Emit(OpCodes.Brfalse, lblFalse);
                        il.Emit(OpCodes.Callvirt, mGetMm);
                        il.Emit(OpCodes.Stloc, loc);
                        il.Emit(OpCodes.Ldloca, loc);
                        il.Emit(OpCodes.Call, mHasVal);
                        il.Emit(OpCodes.Ret);
                        il.MarkLabel(lblFalse);
                        il.Emit(OpCodes.Pop);
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ret);
                        _hasNonNullMinimapColor = (Func<DXEntity, bool>)dm.CreateDelegate(typeof(Func<DXEntity, bool>));
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[ActiveUpdate] EnsureMeta failed (using full _Entities): {ex.Message}");
                _getRawEntities = null;
            }
        }

        private static byte ClassifyType(Type t)
        {
            lock (_typeLock)
            {
                if (_typeKindCache.TryGetValue(t, out byte cached))
                    return cached;

                byte kind = 0;
                var mOnUp = t.GetMethod("OnUpdate", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (mOnUp != null)
                {
                    Type decl = mOnUp.DeclaringType;
                    if (decl != typeof(DXEntity) && decl != _tZXEntity)
                        kind = 1; // Subclass overrides OnUpdate beyond ZXEntity
                    else if (_tZXEntity != null && _tZXEntity.IsAssignableFrom(t))
                        kind = 2; // ZXEntity.OnUpdate: only active when MinimapColor.HasValue or EventOnUpdate != null
                }
                _typeKindCache[t] = kind;
                return kind;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ShouldEntityBeUpdated(DXEntity e)
        {
            if (e == null) return false;
            byte kind = ClassifyType(e.GetType());
            if (kind == 1) return true;
            if (_hasEventOnUpdate != null && _hasEventOnUpdate(e)) return true;
            if (kind == 2 && (_hasNonNullMinimapColor == null || _hasNonNullMinimapColor(e))) return true;
            return false;
        }

        internal static void EnsureSlotAuxCapacity(int minSlots)
        {
            if (ParkedTilePlusOne.Length >= minSlots) return;
            int nextCap = Math.Max(minSlots + 8192, ParkedTilePlusOne.Length * 2);
            Array.Resize(ref ParkedTilePlusOne, nextCap);
            Array.Resize(ref DormantStreakBySlot, nextCap);
            Array.Resize(ref SlotHashCode, nextCap);
            Array.Resize(ref SlotRawIndex, nextCap);
            Array.Resize(ref SlotPackedType, nextCap);
        }

        internal static void ClearAllParkedSlots()
        {
            int clearLen = Math.Min(ParkedTilePlusOne.Length, Math.Max(_parkedTrackedSlots, _activeEntities.Count));
            if (clearLen > 0)
            {
                Array.Clear(ParkedTilePlusOne, 0, clearLen);
                Array.Clear(DormantStreakBySlot, 0, clearLen);
            }
            _parkedTrackedSlots = 0;
            ZombieSimulationLodManager.FlushAllDormantBucketsToActive();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ClearParkedSlot(DXEntity entity)
        {
            if (!_usingActiveList || entity == null)
                return;
            if (_slotByEntity.TryGetValue(entity, out int slot) && (uint)slot < (uint)ParkedTilePlusOne.Length)
            {
                ParkedTilePlusOne[slot] = 0;
                DormantStreakBySlot[slot] = 0;
            }
        }

        internal static void Invalidate()
        {
            _usingActiveList = false;
            _pendingDirectPassThisTick = false;
            _needsRebuildNextTick = true;
            _builtLevel = null;
            Array.Clear(ParkedTilePlusOne, 0, ParkedTilePlusOne.Length);
            Array.Clear(DormantStreakBySlot, 0, DormantStreakBySlot.Length);
            Array.Clear(SlotPackedType, 0, SlotPackedType.Length);
            _parkedTrackedSlots = 0;
            _activeEntities.Clear();
            _slotByEntity.Clear();
            lock (_pendingAddLock)
            {
                _pendingAddEntities.Clear();
                _pendingAddSet.Clear();
                _pendingAddCount = 0;
            }
            _pendingAddDrainScratch.Clear();
            _tombstoneCount = 0;
            ZombieSimulationLodManager.ClearDormantBucketsOnReset(restoreLiveMasks: false);
        }

        internal static void PrepareForTick(DXGame game)
        {
            EnsureMeta();
            _pendingDirectPassThisTick = false;
            if (_disabledByEnv)
            {
                _usingActiveList = false;
                return;
            }
            if (game == null || LockstepClock.LoadingLevel || _getRawEntities == null || _disposedTombstone == null || _hasEventOnUpdate == null)
            {
                _usingActiveList = false;
                return;
            }
            var level = DXLevel.Current;
            if (level == null)
            {
                _usingActiveList = false;
                return;
            }

            List<DXEntity> raw = _getRawEntities(game);
            if (raw == null)
            {
                _usingActiveList = false;
                return;
            }

            if (!_usingActiveList || _needsRebuildNextTick || !ReferenceEquals(_builtLevel, level))
            {
                // Preserve and restore stripped CollisionMasks if rebuilding mid-match on the same live level!
                bool sameLiveLevelRebuild = _usingActiveList && ReferenceEquals(_builtLevel, level);
                ZombieSimulationLodManager.ClearDormantBucketsOnReset(restoreLiveMasks: sameLiveLevelRebuild);
                ClearAllParkedSlots();
                _activeEntities.Clear();
                _slotByEntity.Clear();
                lock (_pendingAddLock)
                {
                    _pendingAddEntities.Clear();
                    _pendingAddSet.Clear();
                    _pendingAddCount = 0;
                }
                _pendingAddDrainScratch.Clear();
                _tombstoneCount = 0;
                int count = raw.Count;
                for (int i = 0; i < count; i++)
                {
                    DXEntity e = raw[i];
                    if (e != null && !_slotByEntity.ContainsKey(e) && ShouldEntityBeUpdated(e))
                    {
                        _slotByEntity[e] = _activeEntities.Count;
                        _activeEntities.Add(e);
                    }
                }
                EnsureSlotAuxCapacity(_activeEntities.Count + 4096);
                Array.Clear(SlotPackedType, 0, _activeEntities.Count);
                _parkedTrackedSlots = _activeEntities.Count;
                _builtLevel = level;
                _needsRebuildNextTick = false;
                _usingActiveList = true;
            }
            else if (_tombstoneCount >= 512)
            {
                int write = 0;
                int n = _activeEntities.Count;
                EnsureSlotAuxCapacity(n);
                DXEntity tomb = _disposedTombstone;
                for (int i = 0; i < n; i++)
                {
                    DXEntity e = _activeEntities[i];
                    if (ReferenceEquals(e, tomb)) continue;
                    _activeEntities[write] = e;
                    if (write != i)
                    {
                        ParkedTilePlusOne[write] = ParkedTilePlusOne[i];
                        DormantStreakBySlot[write] = DormantStreakBySlot[i];
                        SlotHashCode[write] = SlotHashCode[i];
                        SlotRawIndex[write] = SlotRawIndex[i];
                        SlotPackedType[write] = SlotPackedType[i];
                    }
                    _slotByEntity[e] = write;
                    write++;
                }
                if (write < n)
                {
                    Array.Clear(ParkedTilePlusOne, write, n - write);
                    Array.Clear(DormantStreakBySlot, write, n - write);
                    Array.Clear(SlotPackedType, write, n - write);
                    _activeEntities.RemoveRange(write, n - write);
                }
                _parkedTrackedSlots = write;
                _tombstoneCount = 0;
            }

            if (_pendingAddCount > 0)
            {
                _pendingAddDrainScratch.Clear();
                lock (_pendingAddLock)
                {
                    if (_pendingAddEntities.Count > 0)
                    {
                        _pendingAddDrainScratch.AddRange(_pendingAddEntities);
                        _pendingAddEntities.Clear();
                        _pendingAddSet.Clear();
                    }
                    _pendingAddCount = 0;
                }
                for (int i = 0; i < _pendingAddDrainScratch.Count; i++)
                {
                    DXEntity ent = _pendingAddDrainScratch[i];
                    if (ent == null || (ent.Flags & (DXEntity.DXEntityFlags.Disposed | DXEntity.DXEntityFlags.FreeingToPool)) != 0)
                        continue;
                    if (_getRawIndex != null && _getRawIndex(ent) < 0)
                        continue;
                    if (ZombieSimulationLodManager.IsEntityInDormantBucket(ent))
                        ZombieSimulationLodManager.WakeDormantEntity(ent);
                    else
                        OnEntityAdded(ent);
                }
                _pendingAddDrainScratch.Clear();
            }

            _pendingDirectPassThisTick = _usingActiveList;
            if (DeterministicSandboxPatches.DiagPerfSamplingActive)
            {
                DeterministicSandboxPatches.DiagActiveUpdateEntitiesCount = _slotByEntity.Count + ZombieSimulationLodManager.DormantBucketedCount;
                DeterministicSandboxPatches.DiagTotalEntitiesCount = raw.Count;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryGetActiveSnapshot(out List<DXEntity> entities, out int count)
        {
            if (_usingActiveList && !_needsRebuildNextTick && LockstepClock.IsDeterministicModeActive && !LockstepClock.LoadingLevel)
            {
                entities = _activeEntities;
                count = _activeEntities.Count;
                return true;
            }
            entities = null;
            count = 0;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryGetSlot(DXEntity entity, out int slot)
        {
            if (_usingActiveList && entity != null)
                return _slotByEntity.TryGetValue(entity, out slot);
            slot = -1;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static List<DXEntity> GetEntitiesForTick(DXGame game)
        {
            // Never switch backing list mid-tick if _needsRebuildNextTick becomes true inside the loop;
            // keep returning _activeEntities for the whole tick and rebuild cleanly in PrepareForTick.
            if (_usingActiveList && LockstepClock.IsDeterministicModeActive && !LockstepClock.LoadingLevel)
            {
                if (_pendingDirectPassThisTick && ZombieSimulationLodManager.IsReadyForCurrentTick())
                {
                    _pendingDirectPassThisTick = false;
                    ZombieSimulationLodManager.RunDeterministicEntityLoop(game, _activeEntities);
                    return _emptyCompletedList;
                }
                return _activeEntities;
            }
            if (_getRawEntities == null) EnsureMeta();
            return _getRawEntities != null ? _getRawEntities(game) : null;
        }

        internal static void ParkDormantSlot(DXEntity entity, int slot)
        {
            if (!_usingActiveList || entity == null || _disposedTombstone == null)
                return;
            if ((uint)slot < (uint)_activeEntities.Count && ReferenceEquals(_activeEntities[slot], entity))
            {
                _activeEntities[slot] = _disposedTombstone;
                if ((uint)slot < (uint)ParkedTilePlusOne.Length)
                {
                    ParkedTilePlusOne[slot] = 0;
                    DormantStreakBySlot[slot] = 0;
                    SlotPackedType[slot] = 0;
                }
                _slotByEntity.Remove(entity);
                _tombstoneCount++;
            }
        }

        internal static void WakeDormantEntity(DXEntity entity)
        {
            if (!_usingActiveList || entity == null || entity.Disposed || _slotByEntity.ContainsKey(entity))
                return;
            int slot = _activeEntities.Count;
            EnsureSlotAuxCapacity(slot + 1);
            ParkedTilePlusOne[slot] = 0;
            DormantStreakBySlot[slot] = 0;
            SlotPackedType[slot] = 0;
            _slotByEntity[entity] = slot;
            _activeEntities.Add(entity);
            if (slot + 1 > _parkedTrackedSlots)
                _parkedTrackedSlots = slot + 1;
        }

        internal static void OnEntityAdded(DXEntity entity)
        {
            if (!_usingActiveList || entity == null || !LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel)
                return;
            if (_getRawIndex != null && _getRawIndex(entity) < 0)
                return;
            if (ZombieSimulationLodManager.IsEntityInDormantBucket(entity))
                return;
            if (!_slotByEntity.ContainsKey(entity) && ShouldEntityBeUpdated(entity))
            {
                int slot = _activeEntities.Count;
                EnsureSlotAuxCapacity(slot + 1);
                ParkedTilePlusOne[slot] = 0;
                DormantStreakBySlot[slot] = 0;
                SlotPackedType[slot] = 0;
                _slotByEntity[entity] = slot;
                _activeEntities.Add(entity);
                if (slot + 1 > _parkedTrackedSlots)
                    _parkedTrackedSlots = slot + 1;
            }
        }

        internal static void OnEntityRemoved(DXEntity entity)
        {
            if (!_usingActiveList || entity == null || _disposedTombstone == null)
                return;
            if (_slotByEntity.TryGetValue(entity, out int slot))
            {
                if ((uint)slot < (uint)_activeEntities.Count)
                    _activeEntities[slot] = _disposedTombstone;
                if ((uint)slot < (uint)ParkedTilePlusOne.Length)
                {
                    ParkedTilePlusOne[slot] = 0;
                    DormantStreakBySlot[slot] = 0;
                    SlotPackedType[slot] = 0;
                }
                _slotByEntity.Remove(entity);
                _tombstoneCount++;
            }
            else
            {
                ZombieSimulationLodManager.RemoveFromDormantBucket(entity);
            }
        }

        internal static void OnEntityEventOnUpdateSubscribed(DXEntity entity)
        {
            if (!_usingActiveList || _needsRebuildNextTick || entity == null || !LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel)
                return;
            bool mainWhileAsync = DeterministicSandboxPatches.IsAsyncTickInFlight
                && LockstepClock.MainThreadId != 0
                && Thread.CurrentThread.ManagedThreadId == LockstepClock.MainThreadId;
            if (!mainWhileAsync && ZombieSimulationLodManager.IsEntityInDormantBucket(entity))
            {
                ZombieSimulationLodManager.WakeDormantEntity(entity);
                return;
            }
            // Never set _needsRebuildNextTick here (which would flush ALL Stage 5A dormant buckets via
            // ClearDormantBucketsOnReset): camera-gated VisualEffects.AddDeathBlood attaches CLinkedObject
            // asymmetrically across peers. Enqueue only this entity to be appended at PrepareForTick.
            if ((_getRawIndex == null || _getRawIndex(entity) >= 0) && (mainWhileAsync || !_slotByEntity.ContainsKey(entity)))
            {
                lock (_pendingAddLock)
                {
                    if (_pendingAddSet.Add(entity))
                    {
                        _pendingAddEntities.Add(entity);
                        _pendingAddCount = _pendingAddEntities.Count;
                    }
                }
            }
        }

        internal static void OnEntityMaskOrTeamRefreshed(DXEntity entity)
        {
            if (!_usingActiveList || _needsRebuildNextTick || entity == null || !LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel)
                return;
            bool mainWhileAsync = DeterministicSandboxPatches.IsAsyncTickInFlight
                && LockstepClock.MainThreadId != 0
                && Thread.CurrentThread.ManagedThreadId == LockstepClock.MainThreadId;
            if (!mainWhileAsync && ZombieSimulationLodManager.IsEntityInDormantBucket(entity))
            {
                ZombieSimulationLodManager.WakeDormantEntity(entity);
                return;
            }
            if ((_getRawIndex == null || _getRawIndex(entity) >= 0) && (mainWhileAsync || !_slotByEntity.ContainsKey(entity)) && ShouldEntityBeUpdated(entity))
            {
                lock (_pendingAddLock)
                {
                    if (_pendingAddSet.Add(entity))
                    {
                        _pendingAddEntities.Add(entity);
                        _pendingAddCount = _pendingAddEntities.Count;
                    }
                }
            }
        }
    }

    [HarmonyPatch]
    public static class GameUpdateLogicActiveEntitiesTranspiler
    {
        public static MethodBase TargetMethod()
        {
            const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            foreach (var m in typeof(DXGame).GetMethods(F))
            {
                if (m.Name.StartsWith("<UpdateGameLogic>b__", StringComparison.Ordinal)
                    && m.GetParameters().Length == 0
                    && m.ReturnType == typeof(void))
                    return m;
            }
            return null;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var list = new List<CodeInstruction>(instructions);
            var fDet = AccessTools.Field(typeof(DXGame), "IsIADeterministic");
            var fEntities = AccessTools.Field(typeof(DXGame), "_Entities");
            var mHelper = AccessTools.Method(typeof(ActiveUpdateEntityManager), nameof(ActiveUpdateEntityManager.GetEntitiesForTick), new[] { typeof(DXGame) });
            var mEntUpdate = AccessTools.Method(typeof(DXEntity), "Update", Type.EmptyTypes);
            var mEntUpdateIsolated = AccessTools.Method(typeof(DXGame), "UpdateEntityIsolated", new[] { typeof(DXEntity) });
            var mLodUpdate = AccessTools.Method(typeof(ZombieSimulationLodManager), nameof(ZombieSimulationLodManager.UpdateEntityInDeterministicLoop), new[] { typeof(DXEntity) });
            if (fDet == null || fEntities == null || mHelper == null)
                return list;

            bool inDetBranch = false;
            int replaced = 0;
            int replacedUpdate = 0;
            for (int i = 0; i < list.Count; i++)
            {
                var ins = list[i];
                if (!inDetBranch)
                {
                    if (ins.opcode == OpCodes.Ldsfld && Equals(ins.operand, fDet))
                        inDetBranch = true;
                }
                else
                {
                    if (ins.opcode == OpCodes.Br_S || ins.opcode == OpCodes.Br)
                    {
                        if (replaced >= 2) break;
                    }
                    if (ins.opcode == OpCodes.Ldfld && Equals(ins.operand, fEntities))
                    {
                        ins.opcode = OpCodes.Call;
                        ins.operand = mHelper;
                        replaced++;
                        if (replaced >= 2) break;
                    }
                    else if (replaced == 1 && replacedUpdate == 0 && mLodUpdate != null
                             && (ins.opcode == OpCodes.Callvirt || ins.opcode == OpCodes.Call)
                             && ((mEntUpdate != null && Equals(ins.operand, mEntUpdate))
                                 || (mEntUpdateIsolated != null && Equals(ins.operand, mEntUpdateIsolated))))
                    {
                        ins.opcode = OpCodes.Call;
                        ins.operand = mLodUpdate;
                        replacedUpdate++;
                    }
                }
            }
            ModLogger.Info($"[ActiveUpdate] Transpiled UpdateGameLogic lambda: replaced={replaced} DXGame._Entities loads, lodUpdate={replacedUpdate}.");
            return list;
        }
    }

    [HarmonyPatch(typeof(DXGame), "AddEntityToList", new[] { typeof(DXEntity) })]
    public static class GameAddEntityToListPatch
    {
        [HarmonyPrefix]
        public static void Prefix(DXGame __instance, DXEntity entity)
        {
            if (!LockstepClock.IsDeterministicModeActive || entity == null || __instance == null)
                return;

            // Guard against vanilla DXGame.AddEntityToList's broken catch block: when _EntitiesByID.Add
            // throws on a duplicate ID, vanilla assigns a new DXGuid.New() WITHOUT re-inserting into
            // _EntitiesByID, making GetEntityByID(entity.ID) return null forever.
            DXEntity existing = entity.ID != 0UL ? __instance.GetEntityByID(entity.ID) : null;
            if (entity.ID == 0UL || (existing != null && !ReferenceEquals(existing, entity)))
            {
                byte kind = DXEntityOnPoolNewPatch.ClassifyEntityGuidKind(entity);
                if (kind == 1)
                {
                    entity.ID = LockstepClock.NextSyncedProjectileGuid();
                }
                else if (kind == 2 && (Sync.CoopSessionManager.IsInSyncedLevel || Testing.DeterministicReplayVerifier.IsRunning))
                {
                    entity.ID = LockstepClock.NextLocalUiGuid();
                }
                else if (LockstepClock.TryNextSpawnerScopedGuid(out ulong causalId))
                {
                    entity.ID = causalId;
                }
                else
                {
                    entity.ID = LockstepClock.NextSyncedGuid();
                }
            }

            if (!LockstepClock.LoadingLevel)
                LockstepClock.RecordEntityBirthTick(entity.ID, __instance.IAIterationInt);
        }

        [HarmonyPostfix]
        public static void Postfix(DXEntity entity)
        {
            ActiveUpdateEntityManager.OnEntityAdded(entity);
            SwarmAlgorithmicOptManager.NotifyEnemyAddedMidTick(entity);
        }
    }

    [HarmonyPatch(typeof(DXGame), "RemoveEntityFromList", new[] { typeof(DXEntity) })]
    public static class GameRemoveEntityFromListPatch
    {
        [HarmonyPostfix]
        public static void Postfix(DXEntity entity)
        {
            if (entity != null)
                LockstepClock.RemoveEntityBirthTick(entity.ID);
            ActiveUpdateEntityManager.OnEntityRemoved(entity);
        }
    }

    [HarmonyPatch(typeof(DXGame), "ClearEntities", new Type[0])]
    public static class GameClearEntitiesPatch
    {
        [HarmonyPostfix]
        public static void Postfix()
        {
            ActiveUpdateEntityManager.Invalidate();
        }
    }

    [HarmonyPatch]
    public static class EntityAddEventOnUpdatePatch
    {
        public static MethodBase TargetMethod()
        {
            return typeof(DXEntity).GetEvent("EventOnUpdate", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetAddMethod(true);
        }

        [HarmonyPostfix]
        public static void Postfix(DXEntity __instance)
        {
            ActiveUpdateEntityManager.OnEntityEventOnUpdateSubscribed(__instance);
        }
    }
}
