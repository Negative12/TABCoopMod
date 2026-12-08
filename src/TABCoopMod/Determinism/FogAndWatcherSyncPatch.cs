using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;

namespace TABCoopMod.Determinism
{
    /// <summary>
    /// Isolates gameplay simulation from local Fog-of-War state and render-frame timing skew:
    /// 1. CMapWatcher.OnSceneAdded runs immediate fog reveal in simulation context instead of
    ///    deferring via DXGame.InvokeOnFinishFrame (which depends on render FPS).
    /// 2. ZXBehaviour's entity watch interval gate (#=z5O$3wVJdMoVTAfFU1A==) replaces local
    ///    FogEnabled / VisibleCells / ExploredCells checks with deterministic ShowFullMap +
    ///    ZombieWatcherCoarseGrid checks so peers never desync aggro cadence even if one peer
    ///    runs an external reveal-fog trainer or differs on fog backbuffer timing.
    /// 3. Zombie.OnUpdate's InfectedDisabledUntilWatched check ignores local FogEnabled=false
    ///    overrides in deterministic mode.
    /// </summary>
    [HarmonyPatch]
    public static class CMapWatcherOnSceneAddedPatch
    {
        private static bool _metaInit;
        private static Func<object> _getMapLayersCurrent;
        private static Func<object, Point> _getLastCellUpdatedFog;
        private static Action<object, Point> _setLastCellUpdatedFog;
        private static Func<object, object> _getCompParams;
        private static Func<object, int> _getWatchRange;
        private static Func<object, bool> _getWatchThroughOpaque;
        private static Func<DXEntity, int> _getRangeBonus;
        private static Func<int> _getExtraBonusWatchRadius;
        private static Action<object, Point, int, bool> _callRevealCellRadius;

        public static MethodBase TargetMethod()
        {
            Type tCw = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CMapWatcher);
            return tCw != null ? AccessTools.DeclaredMethod(tCw, "OnSceneAdded", Type.EmptyTypes) : null;
        }

        private static void EnsureMeta()
        {
            if (_metaInit) return;
            _metaInit = true;
            try
            {
                var asm = GameBridge.GameAssembly;
                if (asm == null) return;
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                Type tCw = asm.GetType(ObfuscatedSymbols.Type_CMapWatcher);
                Type tMapLayers = asm.GetType(ObfuscatedSymbols.Type_ZXSystemMapLayers);
                Type tZxEnt = GameBridge.TypeZXEntity;
                Type tLevelExt = asm.GetType(ObfuscatedSymbols.Type_ZXLevelExtension);
                if (tCw == null || tMapLayers == null || tZxEnt == null || tLevelExt == null) return;

                var fCur = AccessTools.Field(tMapLayers, ObfuscatedSymbols.Field_MapLayers_Current);
                var pLastCell = AccessTools.Property(tCw, "LastCellUpdatedFog");
                var pParams = AccessTools.Property(tCw, "Params");
                var pRangeBonus = AccessTools.Property(tZxEnt, "RangeBonus");
                var mExtCur = AccessTools.Method(tLevelExt, ObfuscatedSymbols.Method_GetCurrentSingleton, Type.EmptyTypes);
                var pExtraRad = AccessTools.Property(tLevelExt, "ExtraBonusWatchRadius");
                var mReveal = AccessTools.Method(tMapLayers, ObfuscatedSymbols.Method_MapLayers_RevealCellRadius,
                    new[] { typeof(Point), typeof(int), typeof(bool) });

                if (fCur == null || pLastCell == null || pParams == null || pRangeBonus == null ||
                    mExtCur == null || pExtraRad == null || mReveal == null)
                    return;

                Type tParams = pParams.PropertyType;
                var pWatchRange = tParams.GetProperty("WatchRange", F);
                var pThruOpaque = tParams.GetProperty("WatchThroughOpaque", F);
                if (pWatchRange == null || pThruOpaque == null) return;

                _getMapLayersCurrent = CompileStaticFieldGet<object>(fCur, "TABCoop_Fog_GetMapLayers");
                _getLastCellUpdatedFog = CompilePropGet<Point>(pLastCell.GetGetMethod(true), tCw, "TABCoop_Fog_GetLastCell");
                _setLastCellUpdatedFog = CompilePropSet<Point>(pLastCell.GetSetMethod(true), tCw, "TABCoop_Fog_SetLastCell");
                _getCompParams = CompilePropGet<object>(pParams.GetGetMethod(true), tCw, "TABCoop_Fog_GetParams");
                _getWatchRange = CompilePropGet<int>(pWatchRange.GetGetMethod(true), tParams, "TABCoop_Fog_GetWatchRange");
                _getWatchThroughOpaque = CompilePropGet<bool>(pThruOpaque.GetGetMethod(true), tParams, "TABCoop_Fog_GetWatchOpaque");
                _getRangeBonus = CompilePropGetFromEntity<int>(pRangeBonus.GetGetMethod(true), tZxEnt, "TABCoop_Fog_GetRangeBonus");

                {
                    var dm = new DynamicMethod("TABCoop_Fog_GetExtraWatchRad", typeof(int), Type.EmptyTypes,
                        typeof(CMapWatcherOnSceneAddedPatch).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Call, mExtCur);
                    var lblNull = il.DefineLabel();
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brfalse_S, lblNull);
                    il.Emit(OpCodes.Callvirt, pExtraRad.GetGetMethod(true));
                    il.Emit(OpCodes.Ret);
                    il.MarkLabel(lblNull);
                    il.Emit(OpCodes.Pop);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ret);
                    _getExtraBonusWatchRadius = (Func<int>)dm.CreateDelegate(typeof(Func<int>));
                }

                {
                    var dm = new DynamicMethod("TABCoop_Fog_RevealCellRadius", typeof(void),
                        new[] { typeof(object), typeof(Point), typeof(int), typeof(bool) },
                        typeof(CMapWatcherOnSceneAddedPatch).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, tMapLayers);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Ldarg_3);
                    il.Emit(OpCodes.Callvirt, mReveal);
                    il.Emit(OpCodes.Ret);
                    _callRevealCellRadius = (Action<object, Point, int, bool>)dm.CreateDelegate(typeof(Action<object, Point, int, bool>));
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] CMapWatcherOnSceneAddedPatch meta init failed: {ex.Message}");
            }
        }

        private static Func<T> CompileStaticFieldGet<T>(FieldInfo field, string name)
        {
            var dm = new DynamicMethod(name, typeof(T), Type.EmptyTypes, typeof(CMapWatcherOnSceneAddedPatch).Module, true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<T>)dm.CreateDelegate(typeof(Func<T>));
        }

        private static Func<object, T> CompilePropGet<T>(MethodInfo getter, Type ownerType, string name)
        {
            var dm = new DynamicMethod(name, typeof(T), new[] { typeof(object) }, typeof(CMapWatcherOnSceneAddedPatch).Module, true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, ownerType);
            il.Emit(OpCodes.Callvirt, getter);
            il.Emit(OpCodes.Ret);
            return (Func<object, T>)dm.CreateDelegate(typeof(Func<object, T>));
        }

        private static Func<DXEntity, T> CompilePropGetFromEntity<T>(MethodInfo getter, Type ownerType, string name)
        {
            var dm = new DynamicMethod(name, typeof(T), new[] { typeof(DXEntity) }, typeof(CMapWatcherOnSceneAddedPatch).Module, true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, ownerType);
            il.Emit(OpCodes.Callvirt, getter);
            il.Emit(OpCodes.Ret);
            return (Func<DXEntity, T>)dm.CreateDelegate(typeof(Func<DXEntity, T>));
        }

        private static Action<object, T> CompilePropSet<T>(MethodInfo setter, Type ownerType, string name)
        {
            var dm = new DynamicMethod(name, typeof(void), new[] { typeof(object), typeof(T) }, typeof(CMapWatcherOnSceneAddedPatch).Module, true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, ownerType);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, setter);
            il.Emit(OpCodes.Ret);
            return (Action<object, T>)dm.CreateDelegate(typeof(Action<object, T>));
        }

        [HarmonyPrefix]
        public static void Prefix(object __instance)
        {
            if (!LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel || LockstepClock.InVisualVfxContext || __instance == null)
                return;

            var comp = __instance as DXComponent;
            var ent = comp?.Entity;
            if (ent == null || ent.Disposed) return;

            EnsureMeta();
            if (_callRevealCellRadius == null || _getLastCellUpdatedFog == null || _setLastCellUpdatedFog == null)
                return;

            if (!GameBridge.IsEntityEnabled(ent) || !GameBridge.IsPlayerEntity(ent))
                return;

            Point cell = ent.Cell;
            if (_getLastCellUpdatedFog(__instance) == cell)
                return;

            object mapLayers = _getMapLayersCurrent();
            if (mapLayers == null) return;

            object prms = _getCompParams(__instance);
            if (prms == null) return;

            int range = _getWatchRange(prms) + _getRangeBonus(ent) + _getExtraBonusWatchRadius();
            bool thruOpaque = _getWatchThroughOpaque(prms);
            _callRevealCellRadius(mapLayers, cell, range, thruOpaque);
            _setLastCellUpdatedFog(__instance, cell);
        }
    }

    internal static class DeterministicFogWatchHelpers
    {
        private static bool _init;
        private static MethodInfo _mIsExploredPoint;
        private static MethodInfo _mIsWatchedPoint;
        private static MethodInfo _mIsNearExplored;
        private static Func<object, DXEntity> _getBDataOwner;
        private static Func<object, Point, bool> _origIsExplored;
        private static Func<object, Point, bool> _origIsWatched;
        private static Func<object, Point, int, bool> _origIsNearExplored;
        private static Func<object, bool> _getFogEnabled;
        private static Func<object, int[]> _getExploredCells;

        internal static void EnsureInit()
        {
            if (_init) return;
            _init = true;
            try
            {
                var asm = GameBridge.GameAssembly;
                if (asm == null) return;

                Type tMapLayers = asm.GetType(ObfuscatedSymbols.Type_ZXSystemMapLayers);
                Type tBData = asm.GetType("ZX.Behaviours.BData");
                if (tMapLayers == null || tBData == null) return;

                _mIsExploredPoint = AccessTools.Method(tMapLayers, ObfuscatedSymbols.Method_MapLayers_IsExploredPoint, new[] { typeof(Point) });
                _mIsWatchedPoint = AccessTools.Method(tMapLayers, ObfuscatedSymbols.Method_MapLayers_IsWatchedPoint, new[] { typeof(Point) });
                _mIsNearExplored = AccessTools.Method(tMapLayers, ObfuscatedSymbols.Method_MapLayers_IsNearExplored, new[] { typeof(Point), typeof(int) });

                var mBDataOwner = AccessTools.Method(tBData, ObfuscatedSymbols.Method_BData_GetOwner, Type.EmptyTypes);
                if (mBDataOwner != null)
                {
                    var dm = new DynamicMethod("TABCoop_FogWatch_BDataOwner", typeof(DXEntity), new[] { typeof(object) },
                        typeof(DeterministicFogWatchHelpers).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, tBData);
                    il.Emit(OpCodes.Callvirt, mBDataOwner);
                    il.Emit(OpCodes.Ret);
                    _getBDataOwner = (Func<object, DXEntity>)dm.CreateDelegate(typeof(Func<object, DXEntity>));
                }

                if (_mIsExploredPoint != null)
                    _origIsExplored = CompileTwoArgBool<Point>(_mIsExploredPoint, tMapLayers, "TABCoop_Orig_IsExplored");
                if (_mIsWatchedPoint != null)
                    _origIsWatched = CompileTwoArgBool<Point>(_mIsWatchedPoint, tMapLayers, "TABCoop_Orig_IsWatched");

                if (_mIsNearExplored != null)
                {
                    var dm = new DynamicMethod("TABCoop_Orig_IsNearExplored", typeof(bool),
                        new[] { typeof(object), typeof(Point), typeof(int) },
                        typeof(DeterministicFogWatchHelpers).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, tMapLayers);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Callvirt, _mIsNearExplored);
                    il.Emit(OpCodes.Ret);
                    _origIsNearExplored = (Func<object, Point, int, bool>)dm.CreateDelegate(typeof(Func<object, Point, int, bool>));
                }

                var fFogEnabled = AccessTools.Field(tMapLayers, ObfuscatedSymbols.Field_MapLayers_FogEnabled);
                if (fFogEnabled != null)
                {
                    var dm = new DynamicMethod("TABCoop_FogWatch_GetFog", typeof(bool), new[] { typeof(object) },
                        typeof(DeterministicFogWatchHelpers).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, tMapLayers);
                    il.Emit(OpCodes.Ldfld, fFogEnabled);
                    il.Emit(OpCodes.Ret);
                    _getFogEnabled = (Func<object, bool>)dm.CreateDelegate(typeof(Func<object, bool>));
                }

                var fExplored = AccessTools.Field(tMapLayers, ObfuscatedSymbols.Field_MapLayers_ExploredCells);
                if (fExplored != null)
                {
                    var dm = new DynamicMethod("TABCoop_FogWatch_GetExplored", typeof(int[]), new[] { typeof(object) },
                        typeof(DeterministicFogWatchHelpers).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, tMapLayers);
                    il.Emit(OpCodes.Ldfld, fExplored);
                    il.Emit(OpCodes.Ret);
                    _getExploredCells = (Func<object, int[]>)dm.CreateDelegate(typeof(Func<object, int[]>));
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] DeterministicFogWatchHelpers init failed: {ex.Message}");
            }
        }

        private static Func<object, T, bool> CompileTwoArgBool<T>(MethodInfo m, Type thisType, string name)
        {
            var dm = new DynamicMethod(name, typeof(bool), new[] { typeof(object), typeof(T) },
                typeof(DeterministicFogWatchHelpers).Module, skipVisibility: true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, thisType);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, m);
            il.Emit(OpCodes.Ret);
            return (Func<object, T, bool>)dm.CreateDelegate(typeof(Func<object, T, bool>));
        }

        internal static MethodInfo MethodIsExploredPoint { get { EnsureInit(); return _mIsExploredPoint; } }
        internal static MethodInfo MethodIsWatchedPoint { get { EnsureInit(); return _mIsWatchedPoint; } }
        internal static MethodInfo MethodIsNearExplored { get { EnsureInit(); return _mIsNearExplored; } }

        public static bool DeterministicIsExploredForWatch(object mapLayers, Point cell, object bData)
        {
            if (!LockstepClock.IsDeterministicModeActive)
                return _origIsExplored == null || mapLayers == null || _origIsExplored(mapLayers, cell);

            DXEntity owner = _getBDataOwner != null && bData != null ? _getBDataOwner(bData) : null;
            if (owner == null || !GameBridge.IsZombieType(owner.GetType()))
                return true;

            if (!ZombieWatcherCoarseGrid.IsReadyForCurrentTick())
                return true;

            // Keep far-field zombies at the 5x cadence identically on all peers regardless of ShowFullMap
            // (The Silent Beholder / -RevealMap), and step up to 1x whenever any player unit/building is
            // within coarse watch proximity (~16-24 cells).
            return !ZombieWatcherCoarseGrid.IsAreaEmptyAroundZombie(cell.X, cell.Y, 15.0f);
        }

        public static bool DeterministicIsWatchedForWatch(object mapLayers, Point cell, object bData)
        {
            if (!LockstepClock.IsDeterministicModeActive)
                return _origIsWatched == null || mapLayers == null || _origIsWatched(mapLayers, cell);

            return DeterministicIsExploredForWatch(mapLayers, cell, bData);
        }

        public static bool DeterministicIsNearExploredForZombie(object mapLayers, Point cell, int radius)
        {
            if (!LockstepClock.IsDeterministicModeActive)
                return _origIsNearExplored == null || mapLayers == null || _origIsNearExplored(mapLayers, cell, radius);

            if (GameBridge.GetLevelStateShowFullMap())
                return true;

            if (mapLayers != null && _getFogEnabled != null && _getFogEnabled(mapLayers))
                return _origIsNearExplored != null ? _origIsNearExplored(mapLayers, cell, radius) : true;

            // If a local trainer/cheat turned off FogEnabled, fall back to deterministic proximity.
            if (ZombieWatcherCoarseGrid.IsReadyForCurrentTick())
                return !ZombieWatcherCoarseGrid.IsAreaEmptyAroundZombie(cell.X, cell.Y, 15.0f);

            int[] explored = mapLayers != null && _getExploredCells != null ? _getExploredCells(mapLayers) : null;
            if (explored == null) return true;
            int nCells = DXWorldGrid.NCells;
            int x = cell.X, y = cell.Y;
            for (int dy = -radius; dy <= radius; dy++)
            {
                for (int dx = -radius; dx <= radius; dx++)
                {
                    int idx = (y + dy) * nCells + x + dx;
                    if (idx >= 0 && idx < explored.Length && explored[idx] != -16777216)
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Visual fog-visibility helper for CInvisibleWhenNotWatched: unlike vanilla's Point overload
        /// (#=z4SfTR0oOSoLp(Point)), which ignores FogEnabled and ShowFullMap, this immediately treats
        /// cells as watched when FogEnabled == false or ShowFullMap == true.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsCellWatchedForVisibility(object mapLayers, Point cell)
        {
            if (mapLayers == null)
                return true;
            if (_getFogEnabled != null && !_getFogEnabled(mapLayers))
                return true;
            if (GameBridge.GetLevelStateShowFullMap())
                return true;
            return _origIsWatched == null || _origIsWatched(mapLayers, cell);
        }
    }

    /// <summary>
    /// Fixes two vanilla visual-invisibility bugs in ZX.Components.CInvisibleWhenNotWatched with zero
    /// per-tick Harmony wrapper overhead (pure IL Transpiler on #=zzHXxhbjNa0Zf):
    /// 1. Vanilla's watched fade-in branch wrote `if (dXObject.Opacity == 0f) dXObject.Visible = false;`
    ///    and never set `dXObject.Visible = true`, leaving any zombie whose Visible flag became false
    ///    permanently invisible inside watched player territory.
    /// 2. Vanilla called `#=z4SfTR0oOSoLp(Point)` which ignores `FogEnabled == false` / `ShowFullMap`.
    /// </summary>
    [HarmonyPatch]
    public static class CInvisibleWhenNotWatchedTickTranspiler
    {
        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.TypeCInvisibleWhenNotWatched ?? GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CInvisibleWhenNotWatched);
            return t != null ? AccessTools.Method(t, ObfuscatedSymbols.Method_CInvisibleWhenNotWatched_OnUpdate, Type.EmptyTypes) : null;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            DeterministicFogWatchHelpers.EnsureInit();
            MethodInfo mWatchPt = DeterministicFogWatchHelpers.MethodIsWatchedPoint;
            MethodInfo mRepWatch = AccessTools.Method(typeof(DeterministicFogWatchHelpers), nameof(DeterministicFogWatchHelpers.IsCellWatchedForVisibility));
            MethodInfo mSetOpacity = typeof(DXObject).GetProperty(nameof(DXObject.Opacity), BindingFlags.Public | BindingFlags.Instance)?.GetSetMethod(true);
            MethodInfo mGetOpacity = typeof(DXObject).GetProperty(nameof(DXObject.Opacity), BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(true);
            MethodInfo mSetVisible = typeof(DXObject).GetProperty(nameof(DXObject.Visible), BindingFlags.Public | BindingFlags.Instance)?.GetSetMethod(true);

            var list = new List<CodeInstruction>(instructions);
            int replacedWatch = 0;
            int fixedVisible = 0;

            for (int i = 0; i < list.Count; i++)
            {
                var ins = list[i];
                if (mWatchPt != null && mRepWatch != null
                    && (ins.opcode == OpCodes.Callvirt || ins.opcode == OpCodes.Call)
                    && Equals(ins.operand, mWatchPt))
                {
                    ins.opcode = OpCodes.Call;
                    ins.operand = mRepWatch;
                    replacedWatch++;
                }
            }

            if (mSetOpacity != null && mGetOpacity != null && mSetVisible != null)
            {
                for (int i = 0; i + 7 < list.Count; i++)
                {
                    // Match watched fade-in tail right after dXObject.Opacity = Math.Min(1f, opacity + 0.09f):
                    //   [i]   callvirt DXObject.set_Opacity
                    //   [i+1] ldloc.0
                    //   [i+2] callvirt DXObject.get_Opacity
                    //   [i+3] ldc.r4 0.0
                    //   [i+4] bne.un.s -> ret
                    //   [i+5] ldloc.0
                    //   [i+6] ldc.i4.0
                    //   [i+7] callvirt DXObject.set_Visible
                    if ((list[i].opcode == OpCodes.Callvirt || list[i].opcode == OpCodes.Call) && Equals(list[i].operand, mSetOpacity)
                        && list[i + 1].opcode == OpCodes.Ldloc_0
                        && (list[i + 2].opcode == OpCodes.Callvirt || list[i + 2].opcode == OpCodes.Call) && Equals(list[i + 2].operand, mGetOpacity)
                        && list[i + 3].opcode == OpCodes.Ldc_R4
                        && (list[i + 4].opcode == OpCodes.Bne_Un_S || list[i + 4].opcode == OpCodes.Bne_Un)
                        && list[i + 5].opcode == OpCodes.Ldloc_0
                        && list[i + 6].opcode == OpCodes.Ldc_I4_0
                        && (list[i + 7].opcode == OpCodes.Callvirt || list[i + 7].opcode == OpCodes.Call) && Equals(list[i + 7].operand, mSetVisible))
                    {
                        list[i + 1].MoveLabelsTo(list[i + 5]);
                        list[i + 1].MoveBlocksTo(list[i + 5]);
                        list[i + 6].opcode = OpCodes.Ldc_I4_1; // Visible = true
                        list.RemoveRange(i + 1, 4);
                        fixedVisible++;
                        break;
                    }
                }
            }

            if (replacedWatch != 1 || fixedVisible != 1)
                ModLogger.Warn($"[LockstepClock] CInvisibleWhenNotWatchedTickTranspiler expected (watch=1, visible=1), got ({replacedWatch}, {fixedVisible}).");
            else
                ModLogger.Info("[LockstepClock] Transpiled CInvisibleWhenNotWatched.OnUpdate (watched Visible=true + ShowFullMap awareness).");

            return list;
        }
    }

    /// <summary>
    /// Ensures one-shot spawn/scene-add opacity initialization in CInvisibleWhenNotWatched also respects
    /// ShowFullMap / !FogEnabled and never leaves pooled zombies at Opacity=0 / Visible=false when
    /// HideEnemiesIfNotWatched is disabled on custom maps.
    /// </summary>
    [HarmonyPatch]
    public static class CInvisibleWhenNotWatchedInitPatches
    {
        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.TypeCInvisibleWhenNotWatched ?? GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CInvisibleWhenNotWatched);
            return t != null ? AccessTools.Method(t, ObfuscatedSymbols.Method_CInvisibleWhenNotWatched_UpdateOpacity, Type.EmptyTypes) : null;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            DeterministicFogWatchHelpers.EnsureInit();
            MethodInfo mWatchPt = DeterministicFogWatchHelpers.MethodIsWatchedPoint;
            MethodInfo mRepWatch = AccessTools.Method(typeof(DeterministicFogWatchHelpers), nameof(DeterministicFogWatchHelpers.IsCellWatchedForVisibility));
            if (mWatchPt == null || mRepWatch == null) return instructions;

            var list = new List<CodeInstruction>(instructions);
            for (int i = 0; i < list.Count; i++)
            {
                if ((list[i].opcode == OpCodes.Callvirt || list[i].opcode == OpCodes.Call) && Equals(list[i].operand, mWatchPt))
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = mRepWatch;
                }
            }
            return list;
        }

        [HarmonyPostfix]
        public static void Postfix(DXComponent __instance)
        {
            var so = __instance?.Entity?.SceneObject;
            if (so != null && !so.Visible)
                so.Visible = true;
        }
    }

    [HarmonyPatch]
    public static class CInvisibleWhenNotWatchedSceneAddedPatch
    {
        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.TypeCInvisibleWhenNotWatched ?? GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CInvisibleWhenNotWatched);
            return t != null ? AccessTools.DeclaredMethod(t, "OnSceneAdded", Type.EmptyTypes) : null;
        }

        [HarmonyPostfix]
        public static void Postfix(DXComponent __instance)
        {
            var so = __instance?.Entity?.SceneObject;
            if (so == null) return;
            so.Visible = true;
            if (!GameBridge.IsHideEnemiesIfNotWatched() && so.Opacity < 0.01f)
                so.Opacity = 1f;
        }
    }

    [HarmonyPatch]
    public static class DeterministicZombieWatchCadencePatch
    {
        public static MethodBase TargetMethod()
        {
            Type tBeh = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXBehaviour);
            if (tBeh == null) return null;
            MethodInfo factory = AccessTools.Method(tBeh, ObfuscatedSymbols.Method_ZXBehaviour_WatchIntervalGate,
                new[] { typeof(int), typeof(bool) });
            if (factory == null) return null;

            foreach (var ins in PatchProcessor.GetOriginalInstructions(factory))
            {
                if (ins.opcode == OpCodes.Ldftn && ins.operand is MethodInfo mi)
                    return mi;
            }
            return null;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            DeterministicFogWatchHelpers.EnsureInit();
            MethodInfo mExp = DeterministicFogWatchHelpers.MethodIsExploredPoint;
            MethodInfo mWatch = DeterministicFogWatchHelpers.MethodIsWatchedPoint;
            MethodInfo repExp = AccessTools.Method(typeof(DeterministicFogWatchHelpers), nameof(DeterministicFogWatchHelpers.DeterministicIsExploredForWatch));
            MethodInfo repWatch = AccessTools.Method(typeof(DeterministicFogWatchHelpers), nameof(DeterministicFogWatchHelpers.DeterministicIsWatchedForWatch));

            if (mExp == null || mWatch == null || repExp == null || repWatch == null)
                return instructions;

            OpCode loadBData = (__originalMethod == null || !__originalMethod.IsStatic) ? OpCodes.Ldarg_1 : OpCodes.Ldarg_0;
            var list = new List<CodeInstruction>(instructions);
            int replaced = 0;

            for (int i = 0; i < list.Count; i++)
            {
                var ins = list[i];
                if ((ins.opcode == OpCodes.Callvirt || ins.opcode == OpCodes.Call) && ins.operand is MethodInfo target)
                {
                    MethodInfo replacement = null;
                    if (target == mExp) replacement = repExp;
                    else if (target == mWatch) replacement = repWatch;

                    if (replacement != null)
                    {
                        var ld = new CodeInstruction(loadBData);
                        ins.MoveLabelsTo(ld);
                        ins.MoveBlocksTo(ld);
                        list.Insert(i, ld);
                        i++;
                        ins.opcode = OpCodes.Call;
                        ins.operand = replacement;
                        replaced++;
                    }
                }
            }

            if (replaced != 2)
                ModLogger.Warn($"[LockstepClock] DeterministicZombieWatchCadencePatch expected 2 replacements, got {replaced}.");
            else
                ModLogger.Info("[LockstepClock] Transpiled ZXBehaviour watch cadence gate for fog/trainer independence.");

            return list;
        }
    }

    [HarmonyPatch]
    public static class ZombieOnUpdateFogPatch
    {
        private static bool _endgameMetaInit;
        private static Func<DXGame, int> _countZombies;
        private static Func<DXEntity, bool> _isZombieAlive;
        private static Action<DXEntity> _killStuckZombie;
        private static Func<Point?> _getActiveCurrentCcCell;

        public static MethodBase TargetMethod()
        {
            Type tZombie = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_Zombie);
            return tZombie != null ? AccessTools.DeclaredMethod(tZombie, "OnUpdate", Type.EmptyTypes) : null;
        }

        private static void EnsureEndgameMeta()
        {
            if (_endgameMetaInit) return;
            _endgameMetaInit = true;
            try
            {
                var asm = GameBridge.GameAssembly;
                if (asm == null) return;
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

                Type tZombie = asm.GetType(ObfuscatedSymbols.Type_Zombie);
                Type tZxEnt = GameBridge.TypeZXEntity;
                Type tLife = GameBridge.TypeCLife ?? asm.GetType(ObfuscatedSymbols.Type_CLife);
                Type tDmgType = asm.GetType(ObfuscatedSymbols.Type_ZXDamageType);
                Type tLs = GameBridge.LevelStateType ?? asm.GetType("ZX.ZXLevelState");
                if (tZombie == null || tZxEnt == null || tLife == null || tDmgType == null || tLs == null)
                    return;

                MethodInfo mCountGen = typeof(DXGame).GetMethod("CountEntitiesOfType", Type.EmptyTypes)?.MakeGenericMethod(tZombie);
                MethodInfo mGetLife = AccessTools.Method(tZxEnt, ObfuscatedSymbols.Method_ZXEntity_GetLife, Type.EmptyTypes);
                MethodInfo mIsAlive = tLife.GetProperty("IsAlive", F)?.GetGetMethod(true);
                MethodInfo mApplyDmg = AccessTools.Method(tLife, ObfuscatedSymbols.Method_CLife_ApplyDamage,
                    new[] { typeof(int), typeof(bool), tDmgType });
                MethodInfo mLsCurrent = AccessTools.Method(tLs, ObfuscatedSymbols.Method_GetCurrentSingleton, Type.EmptyTypes);
                MethodInfo mGetCurCc = tLs.GetProperty("CurrentCommandCenter", F)?.GetGetMethod(true);
                MethodInfo mGetCurCcCell = tLs.GetProperty("CurrentCommandCenterCell", F)?.GetGetMethod(true);

                if (mCountGen == null || mGetLife == null || mIsAlive == null || mApplyDmg == null ||
                    mLsCurrent == null || mGetCurCc == null || mGetCurCcCell == null)
                    return;

                {
                    var dm = new DynamicMethod("TABCoop_Zombie_CountAll", typeof(int), new[] { typeof(DXGame) },
                        typeof(ZombieOnUpdateFogPatch).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Callvirt, mCountGen);
                    il.Emit(OpCodes.Ret);
                    _countZombies = (Func<DXGame, int>)dm.CreateDelegate(typeof(Func<DXGame, int>));
                }
                {
                    var dm = new DynamicMethod("TABCoop_Zombie_IsAlive", typeof(bool), new[] { typeof(DXEntity) },
                        typeof(ZombieOnUpdateFogPatch).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    var lblPopFalse = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Isinst, tZxEnt);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brfalse_S, lblPopFalse);
                    il.Emit(OpCodes.Callvirt, mGetLife);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brfalse_S, lblPopFalse);
                    il.Emit(OpCodes.Callvirt, mIsAlive);
                    il.Emit(OpCodes.Ret);
                    il.MarkLabel(lblPopFalse);
                    il.Emit(OpCodes.Pop);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ret);
                    _isZombieAlive = (Func<DXEntity, bool>)dm.CreateDelegate(typeof(Func<DXEntity, bool>));
                }
                {
                    var dm = new DynamicMethod("TABCoop_Zombie_KillStuck", typeof(void), new[] { typeof(DXEntity) },
                        typeof(ZombieOnUpdateFogPatch).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    var lblPopRet = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Isinst, tZxEnt);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brfalse_S, lblPopRet);
                    il.Emit(OpCodes.Callvirt, mGetLife);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brfalse_S, lblPopRet);
                    il.Emit(OpCodes.Ldc_I4, 10000);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ldc_I4_1); // ZXDamageType.Shot == 1
                    il.Emit(OpCodes.Callvirt, mApplyDmg);
                    il.Emit(OpCodes.Pop);
                    il.Emit(OpCodes.Ret);
                    il.MarkLabel(lblPopRet);
                    il.Emit(OpCodes.Pop);
                    il.Emit(OpCodes.Ret);
                    _killStuckZombie = (Action<DXEntity>)dm.CreateDelegate(typeof(Action<DXEntity>));
                }
                {
                    var dm = new DynamicMethod("TABCoop_Zombie_GetActiveCcCell", typeof(Point?), Type.EmptyTypes,
                        typeof(ZombieOnUpdateFogPatch).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    var locLs = il.DeclareLocal(tLs);
                    var locNull = il.DeclareLocal(typeof(Point?));
                    var lblNone = il.DefineLabel();
                    il.Emit(OpCodes.Call, mLsCurrent);
                    il.Emit(OpCodes.Stloc, locLs);
                    il.Emit(OpCodes.Ldloc, locLs);
                    il.Emit(OpCodes.Brfalse_S, lblNone);
                    il.Emit(OpCodes.Ldloc, locLs);
                    il.Emit(OpCodes.Callvirt, mGetCurCc);
                    il.Emit(OpCodes.Brfalse_S, lblNone);
                    il.Emit(OpCodes.Ldloc, locLs);
                    il.Emit(OpCodes.Callvirt, mGetCurCcCell);
                    il.Emit(OpCodes.Ret);
                    il.MarkLabel(lblNone);
                    il.Emit(OpCodes.Ldloca_S, locNull);
                    il.Emit(OpCodes.Initobj, typeof(Point?));
                    il.Emit(OpCodes.Ldloc, locNull);
                    il.Emit(OpCodes.Ret);
                    _getActiveCurrentCcCell = (Func<Point?>)dm.CreateDelegate(typeof(Func<Point?>));
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] ZombieOnUpdateFogPatch endgame meta init failed: {ex.Message}");
            }
        }

        public static List<Point> FindEndgamePathToAnyAliveCC(int size, Point start, Point defaultCcCell, uint mask, bool nearPath, int? maxNodes)
        {
            var path = DXWorldGrid.FindPath(size, start, defaultCcCell, mask, nearPath, maxNodes);
            if (path != null || !LockstepClock.IsDeterministicModeActive || !Sync.CoopSessionManager.IsMultiFactionActive)
                return path;

            var aliveCcs = GameBridge.GetAliveCommandCentersCached();
            if (aliveCcs != null)
            {
                for (int i = 0; i < aliveCcs.Count; i++)
                {
                    var cc = aliveCcs[i];
                    if (cc == null || cc.Disposed) continue;
                    Point ccCell = cc.Cell;
                    if (ccCell == defaultCcCell) continue;
                    path = DXWorldGrid.FindPath(size, start, ccCell, mask, nearPath, maxNodes);
                    if (path != null) return path;
                }
            }
            return null;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            DeterministicFogWatchHelpers.EnsureInit();
            MethodInfo mNear = DeterministicFogWatchHelpers.MethodIsNearExplored;
            MethodInfo repNear = AccessTools.Method(typeof(DeterministicFogWatchHelpers), nameof(DeterministicFogWatchHelpers.DeterministicIsNearExploredForZombie));
            MethodInfo mFindPath = AccessTools.Method(typeof(DXWorldGrid), nameof(DXWorldGrid.FindPath),
                new[] { typeof(int), typeof(Point), typeof(Point), typeof(uint), typeof(bool), typeof(int?) });
            MethodInfo repFindPath = AccessTools.Method(typeof(ZombieOnUpdateFogPatch), nameof(FindEndgamePathToAnyAliveCC));
            if (mNear == null || repNear == null) return instructions;

            var list = new List<CodeInstruction>(instructions);
            int replaced = 0;
            int replacedPath = 0;
            for (int i = 0; i < list.Count; i++)
            {
                var ins = list[i];
                if ((ins.opcode == OpCodes.Callvirt || ins.opcode == OpCodes.Call) && Equals(ins.operand, mNear))
                {
                    ins.opcode = OpCodes.Call;
                    ins.operand = repNear;
                    replaced++;
                }
                else if (mFindPath != null && repFindPath != null &&
                         (ins.opcode == OpCodes.Callvirt || ins.opcode == OpCodes.Call) && Equals(ins.operand, mFindPath))
                {
                    ins.opcode = OpCodes.Call;
                    ins.operand = repFindPath;
                    replacedPath++;
                }
            }
            if (replaced > 0)
                ModLogger.Info($"[LockstepClock] Transpiled Zombie.OnUpdate fog activation & endgame CC path check (fog={replaced}, path={replacedPath}).");
            return list;
        }

        [HarmonyPostfix]
        public static void Postfix(DXEntity __instance)
        {
            if (!LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel || __instance == null || __instance.Disposed)
                return;

            var game = DXGame.Current;
            // Matches DXEntity.IsIAFrameModule(7200) -> (IAIterationInt + HashCode) % 3600 == 0.
            // Short-circuits 99.97% of calls in 3 integer instructions with zero allocations.
            if (game == null || ((game.IAIterationInt + __instance.HashCode) % 3600) != 0)
                return;

            if (!GameBridge.IsEntityEnabled(__instance))
                return;

            EnsureEndgameMeta();
            if (_countZombies == null || _isZombieAlive == null || _killStuckZombie == null || _getActiveCurrentCcCell == null)
                return;

            bool skippedByViewport = DXWorldGrid.ExistCell(__instance.CellX, __instance.CellY)
                && DXWorldGrid.VisibleCells != null
                && DXWorldGrid.VisibleCells[__instance.CellX, __instance.CellY];
            Point? curCcCell = _getActiveCurrentCcCell();
            bool skippedByMissingDefaultCc = Sync.CoopSessionManager.IsMultiFactionActive && !curCcCell.HasValue;

            if (!skippedByViewport && !skippedByMissingDefaultCc)
                return;

            if (!_isZombieAlive(__instance) || _countZombies(game) >= 100)
                return;

            Point startCell = __instance.Cell;
            if (Sync.CoopSessionManager.IsMultiFactionActive)
            {
                var aliveCcs = GameBridge.GetAliveCommandCentersCached();
                if (aliveCcs == null || aliveCcs.Count == 0)
                    return;
                for (int i = 0; i < aliveCcs.Count; i++)
                {
                    var cc = aliveCcs[i];
                    if (cc == null || cc.Disposed) continue;
                    if (DXWorldGrid.FindPath(1, startCell, cc.Cell, 1u) != null)
                        return;
                }
                _killStuckZombie(__instance);
            }
            else if (curCcCell.HasValue)
            {
                if (DXWorldGrid.FindPath(1, startCell, curCcCell.Value, 1u) == null)
                    _killStuckZombie(__instance);
            }
        }
    }

    /// <summary>
    /// Replaces CEntityWatcher's closure-allocating List&lt;DXEntity&gt;.Sort(Comparison&lt;DXEntity&gt;) calls
    /// (Nearest+CanAvoidOverkill, Strongest, Weakest) with a zero-allocation [ThreadStatic] IComparer
    /// that breaks integer Power/Life/DistanceFast ties deterministically by Entity.ID.
    /// </summary>
    [HarmonyPatch]
    public static class CEntityWatcherDeterministicSortPatch
    {
        private sealed class WatcherTargetComparer : IComparer<DXEntity>
        {
            public int Mode; // 0 = Nearest(CellDist), 1 = Strongest(Power desc, CellDist asc), 2 = Weakest(Life asc, CellDist asc), 3 = FallbackFunc
            public Point OriginCell;
            public bool Deterministic;
            public Func<DXEntity, DXEntity, int> FallbackFunc;

            public int Compare(DXEntity a, DXEntity b)
            {
                if (ReferenceEquals(a, b)) return 0;
                if (a == null) return -1;
                if (b == null) return 1;

                int cmp;
                switch (Mode)
                {
                    case 0:
                        cmp = a.Cell.DistanceFast(OriginCell) - b.Cell.DistanceFast(OriginCell);
                        break;
                    case 1:
                        cmp = (_getPower(b) - _getPower(a)) * 10000
                            + a.Cell.DistanceFast(OriginCell) - b.Cell.DistanceFast(OriginCell);
                        break;
                    case 2:
                        cmp = (_getLife(a) - _getLife(b)) * 10000
                            + a.Cell.DistanceFast(OriginCell) - b.Cell.DistanceFast(OriginCell);
                        break;
                    default:
                        cmp = FallbackFunc != null ? FallbackFunc(a, b) : 0;
                        break;
                }

                if (cmp != 0 || !Deterministic)
                    return cmp;

                return a.ID.CompareTo(b.ID);
            }
        }

        [ThreadStatic]
        private static WatcherTargetComparer _tlsComparer;

        private static bool _metaInit;
        private static Func<DXEntity, int> _getTargetPriority;
        private static Func<DXEntity, int> _getPower;
        private static Func<DXEntity, int> _getLife;

        public static MethodBase TargetMethod()
        {
            Type tWatcher = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CEntityWatcher);
            return tWatcher != null
                ? AccessTools.Method(tWatcher, ObfuscatedSymbols.Method_CEntityWatcher_UpdateWatch, new[] { typeof(bool) })
                : null;
        }

        private static void EnsureMeta()
        {
            if (_metaInit) return;
            _metaInit = true;
            try
            {
                var asm = GameBridge.GameAssembly;
                Type tZxEnt = GameBridge.TypeZXEntity;
                if (asm == null || tZxEnt == null) return;

                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                MethodInfo mPriority = tZxEnt.GetProperty("TargetPriority", F)?.GetGetMethod(true);
                MethodInfo mGetParams = AccessTools.Method(tZxEnt, ObfuscatedSymbols.Method_ZXEntity_GetDefaultParams, Type.EmptyTypes);
                MethodInfo mGetPower = mGetParams?.ReturnType?.GetProperty("Power", F)?.GetGetMethod(true);
                MethodInfo mGetLifeComp = AccessTools.Method(tZxEnt, ObfuscatedSymbols.Method_ZXEntity_GetLife, Type.EmptyTypes);
                MethodInfo mGetLifeVal = mGetLifeComp?.ReturnType?.GetProperty("Life", F)?.GetGetMethod(true);

                if (mPriority == null || mGetParams == null || mGetPower == null || mGetLifeComp == null || mGetLifeVal == null)
                    return;

                {
                    var dm = new DynamicMethod("TABCoop_Watcher_GetPrio", typeof(int), new[] { typeof(DXEntity) },
                        typeof(CEntityWatcherDeterministicSortPatch).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    var lblZero = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Isinst, tZxEnt);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brfalse_S, lblZero);
                    il.Emit(OpCodes.Callvirt, mPriority);
                    il.Emit(OpCodes.Ret);
                    il.MarkLabel(lblZero);
                    il.Emit(OpCodes.Pop);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ret);
                    _getTargetPriority = (Func<DXEntity, int>)dm.CreateDelegate(typeof(Func<DXEntity, int>));
                }
                {
                    var dm = new DynamicMethod("TABCoop_Watcher_GetPower", typeof(int), new[] { typeof(DXEntity) },
                        typeof(CEntityWatcherDeterministicSortPatch).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    var lblZero = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Isinst, tZxEnt);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brfalse_S, lblZero);
                    il.Emit(OpCodes.Callvirt, mGetParams);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brfalse_S, lblZero);
                    il.Emit(OpCodes.Callvirt, mGetPower);
                    il.Emit(OpCodes.Ret);
                    il.MarkLabel(lblZero);
                    il.Emit(OpCodes.Pop);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ret);
                    _getPower = (Func<DXEntity, int>)dm.CreateDelegate(typeof(Func<DXEntity, int>));
                }
                {
                    var dm = new DynamicMethod("TABCoop_Watcher_GetLife", typeof(int), new[] { typeof(DXEntity) },
                        typeof(CEntityWatcherDeterministicSortPatch).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    var lblZero = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Isinst, tZxEnt);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brfalse_S, lblZero);
                    il.Emit(OpCodes.Callvirt, mGetLifeComp);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brfalse_S, lblZero);
                    il.Emit(OpCodes.Callvirt, mGetLifeVal);
                    il.Emit(OpCodes.Ret);
                    il.MarkLabel(lblZero);
                    il.Emit(OpCodes.Pop);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ret);
                    _getLife = (Func<DXEntity, int>)dm.CreateDelegate(typeof(Func<DXEntity, int>));
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] CEntityWatcherDeterministicSortPatch meta init failed: {ex.Message}");
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static WatcherTargetComparer GetComparer()
        {
            var c = _tlsComparer;
            if (c == null)
            {
                c = new WatcherTargetComparer();
                _tlsComparer = c;
            }
            return c;
        }

        public static void SortNearestOverkill(List<DXEntity> entities, DXComponent watcher)
        {
            if (entities == null || entities.Count <= 1) return;
            DXEntity owner = watcher?.Entity;
            if (owner == null) return;

            if (LockstepClock.IsDeterministicModeActive
                && SwarmAlgorithmicOptManager.TrySelectNearestOverkillLinear(entities, owner))
            {
                return;
            }

            var comp = GetComparer();
            comp.Mode = 0;
            comp.OriginCell = owner.Cell;
            comp.Deterministic = LockstepClock.IsDeterministicModeActive;
            comp.FallbackFunc = null;
            entities.Sort(comp);
        }

        public static void SortPriorityTargets(List<DXEntity> entities, Func<DXEntity, DXEntity, int> fallbackFunc, DXComponent watcher, bool onlyActionRange)
        {
            if (entities == null || entities.Count <= 1) return;
            EnsureMeta();

            bool det = LockstepClock.IsDeterministicModeActive;
            DXEntity owner = watcher?.Entity;
            var comp = GetComparer();
            comp.Deterministic = det;

            if (det && owner != null && _getTargetPriority != null && _getPower != null && _getLife != null)
            {
                int prio = _getTargetPriority(owner);
                if (prio == 1 || prio == 2)
                {
                    if (SwarmAlgorithmicOptManager.TrySelectPriorityTargetsLinear(entities, owner, prio, onlyActionRange))
                        return;

                    comp.Mode = prio;
                    comp.OriginCell = owner.Cell;
                    comp.FallbackFunc = null;
                    entities.Sort(comp);
                    return;
                }
            }

            if (fallbackFunc == null) return;
            comp.Mode = 3;
            comp.FallbackFunc = fallbackFunc;
            entities.Sort(comp);
            comp.FallbackFunc = null;
        }

        public static DXEntity SelectLowestIdDefensiveInList(List<DXEntity> list, Type tDeff)
        {
            if (list == null || list.Count == 0 || tDeff == null)
                return null;

            DXEntity best = null;
            for (int i = 0; i < list.Count; i++)
            {
                DXEntity cand = list[i];
                if (cand == null || cand.Disposed || !tDeff.IsInstanceOfType(cand))
                    continue;
                if (best == null || GameBridge.CompareEntitiesDeterministically(cand, best) < 0)
                    best = cand;
            }
            return best;
        }

        public static DXEntity SelectBestDefensiveCandidate(
            IReadOnlyList<DXEntity> candidates,
            PointF ownerPos,
            PointF targetPos,
            Type tDeff)
        {
            if (candidates == null || candidates.Count == 0 || tDeff == null)
                return null;

            DXEntity best = null;
            float bestDistSq = float.MaxValue;
            for (int i = 0; i < candidates.Count; i++)
            {
                DXEntity cand = candidates[i];
                if (cand == null || cand.Disposed || !tDeff.IsInstanceOfType(cand))
                    continue;
                float d2 = cand.Position.Distance2To(ownerPos);
                if (best != null && d2 > bestDistSq)
                    continue;
                if (best != null && d2 == bestDistSq && GameBridge.CompareEntitiesDeterministically(cand, best) >= 0)
                    continue;
                if (!DXHelper_Rectangle.IntersectWithSegment(cand.CellArea, ownerPos, targetPos))
                    continue;
                best = cand;
                bestDistSq = d2;
            }
            return best;
        }

        /// <summary>
        /// Stage B (#54): Deterministic replacement for CEntityWatcher.GetWallInRoute (#=zqyVWs5Nb64VULfbWHg==).
        /// Avoids unpatchable Eazfuscator catch-when blocks by rewriting direct callers and breaks any
        /// distance or cell-list ties deterministically by Entity.ID ascending.
        /// </summary>
        public static DXEntity FindDefensiveStructureDeterministic(DXComponent watcher, PointF targetPos, int searchRadius)
        {
            DXEntity owner = watcher?.Entity;
            Type tDeff = GameBridge.TypeDeffensiveStructure;
            if (owner == null || owner.Disposed || tDeff == null)
                return null;

            try
            {
                Point cell = owner.Cell;
                Rectangle selfRect = owner.Width > 1f
                    ? owner.CellArea.Enlarge(1, 1)
                    : new Rectangle(cell.X, cell.Y, 1, 1);
                DXEntity immediate = SelectLowestIdDefensiveInList(DXWorldGrid.EntitiesAtCellArea(selfRect, 8192u), tDeff);
                if (immediate != null)
                    return immediate;

                Point point = Point.Truncate(targetPos);
                bool[,] wallGrid = GameBridge.GetCWallPlacementGrid();
                if (wallGrid != null && cell.IsInDiagonalWith(point)
                    && DXWorldGrid.ExistCell(cell.X, point.Y)
                    && DXWorldGrid.ExistCell(point.X, cell.Y)
                    && wallGrid[cell.X, point.Y] && wallGrid[point.X, cell.Y])
                {
                    int qx = (owner.HashCode % 2 != 0) ? point.X : cell.X;
                    int qy = (owner.HashCode % 2 != 0) ? cell.Y : point.Y;
                    DXEntity corner = SelectLowestIdDefensiveInList(
                        DXWorldGrid.EntitiesAtCellArea(new Rectangle(qx, qy, 1, 1), 8192u), tDeff);
                    if (corner != null)
                        return corner;
                }

                Rectangle cellArea = searchRadius != 0
                    ? new Rectangle(cell.X - searchRadius, cell.Y - searchRadius, 2 * searchRadius + 1, 2 * searchRadius + 1)
                    : DXHelper_Rectangle.RectContaining(cell, point);
                List<DXEntity> areaCandidates = DXWorldGrid.EntitiesAtCellArea(cellArea, 8192u);
                return SelectBestDefensiveCandidate(areaCandidates, owner.Position, targetPos, tDeff);
            }
            catch
            {
                return null;
            }
        }

        internal static List<CodeInstruction> TranspileGetWallInRouteCalls(
            IEnumerable<CodeInstruction> instructions,
            string callerLabel,
            int expectedReplacements)
        {
            MethodInfo mWallOrig = GameBridge.ResolveCEntityWatcherGetWallInRouteMethod();
            MethodInfo mWallDet = AccessTools.Method(typeof(CEntityWatcherDeterministicSortPatch), nameof(FindDefensiveStructureDeterministic));
            Type tDeff = GameBridge.TypeDeffensiveStructure;
            var list = new List<CodeInstruction>(instructions);
            if (mWallOrig == null || mWallDet == null || tDeff == null)
                return list;

            int wallReplaced = 0;
            for (int i = 0; i < list.Count; i++)
            {
                CodeInstruction ins = list[i];
                if ((ins.opcode != OpCodes.Call && ins.opcode != OpCodes.Callvirt) || !Equals(ins.operand, mWallOrig))
                    continue;

                var callDet = new CodeInstruction(OpCodes.Call, mWallDet);
                ins.MoveLabelsTo(callDet);
                ins.MoveBlocksTo(callDet);
                list[i] = callDet;
                list.Insert(i + 1, new CodeInstruction(OpCodes.Castclass, tDeff));
                i++;
                wallReplaced++;
            }

            if (wallReplaced != expectedReplacements)
                ModLogger.Warn($"[LockstepClock] {callerLabel} expected {expectedReplacements} GetWallInRoute replacement(s), got {wallReplaced}.");
            else
                ModLogger.Info($"[LockstepClock] Transpiled {callerLabel} GetWallInRoute calls for deterministic ID tie-breaking (replaced={wallReplaced}).");

            return list;
        }

        private static bool IsLdloc(OpCode op)
        {
            return op == OpCodes.Ldloc || op == OpCodes.Ldloc_S ||
                   op == OpCodes.Ldloc_0 || op == OpCodes.Ldloc_1 ||
                   op == OpCodes.Ldloc_2 || op == OpCodes.Ldloc_3;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo mSortComparison = typeof(List<DXEntity>).GetMethod("Sort", new[] { typeof(Comparison<DXEntity>) });
            MethodInfo mSortNearest = AccessTools.Method(typeof(CEntityWatcherDeterministicSortPatch), nameof(SortNearestOverkill));
            MethodInfo mSortPriority = AccessTools.Method(typeof(CEntityWatcherDeterministicSortPatch), nameof(SortPriorityTargets));
            if (mSortComparison == null || mSortNearest == null || mSortPriority == null)
                return instructions;

            var list = new List<CodeInstruction>(instructions);
            int replaced = 0;
            for (int i = 3; i < list.Count; i++)
            {
                if ((list[i].opcode != OpCodes.Callvirt && list[i].opcode != OpCodes.Call) || !Equals(list[i].operand, mSortComparison))
                    continue;
                if (list[i - 1].opcode != OpCodes.Newobj || list[i - 2].opcode != OpCodes.Ldftn || !IsLdloc(list[i - 3].opcode))
                    continue;

                var ldftnTarget = list[i - 2].operand as MethodInfo;
                if (ldftnTarget == null)
                    continue;

                if (ldftnTarget.DeclaringType == typeof(Func<DXEntity, DXEntity, int>))
                {
                    // Stack at [i-3]: List<DXEntity>, followed by [i-3] pushing Func<DXEntity, DXEntity, int>.
                    // Replace [i-2..i] (ldftn Invoke, newobj Comparison, callvirt Sort) with (ldarg.0, ldarg.1, call SortPriorityTargets).
                    var ldThis = new CodeInstruction(OpCodes.Ldarg_0);
                    list[i - 2].MoveLabelsTo(ldThis);
                    list[i - 2].MoveBlocksTo(ldThis);
                    var ldOnlyAct = new CodeInstruction(OpCodes.Ldarg_1);
                    var callSort = new CodeInstruction(OpCodes.Call, mSortPriority);
                    list[i - 2] = ldThis;
                    list[i - 1] = ldOnlyAct;
                    list[i] = callSort;
                    replaced++;
                }
                else
                {
                    // Stack before [i-3]: List<DXEntity>. [i-3] pushes displayClass.
                    // Replace [i-3..i] (ldloc displayClass, ldftn lambda, newobj Comparison, callvirt Sort) with (ldarg.0, call SortNearestOverkill).
                    var ldThis = new CodeInstruction(OpCodes.Ldarg_0);
                    list[i - 3].MoveLabelsTo(ldThis);
                    list[i - 3].MoveBlocksTo(ldThis);
                    var callSort = new CodeInstruction(OpCodes.Call, mSortNearest);
                    list[i - 3] = ldThis;
                    list[i - 2] = callSort;
                    list.RemoveRange(i - 1, 2);
                    i -= 2;
                    replaced++;
                }
            }

            if (replaced != 2)
                ModLogger.Warn($"[LockstepClock] CEntityWatcherDeterministicSortPatch expected 2 Sort replacements, got {replaced}.");
            else
                ModLogger.Info("[LockstepClock] Transpiled CEntityWatcher target Sort calls for deterministic ID tie-breaking (replaced=2).");

            return TranspileGetWallInRouteCalls(list, "CEntityWatcher.UpdateWatch", expectedReplacements: 2);
        }
    }

    /// <summary>
    /// Stage B (#54): Rewrites CEntityWatcher.AlertOnAttack (#=zXrMC4kibLpjfUD8$VHAoA1I=) call to
    /// GetWallInRoute so retaliation wall-in-route checks also break ties by Entity.ID ascending.
    /// </summary>
    [HarmonyPatch]
    public static class CEntityWatcherAlertOnAttackDeterministicPatch
    {
        public static MethodBase TargetMethod() => GameBridge.ResolveCEntityWatcherAlertOnAttackMethod();

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            CEntityWatcherDeterministicSortPatch.TranspileGetWallInRouteCalls(
                instructions, "CEntityWatcher.AlertOnAttack", expectedReplacements: 1);
    }
}
