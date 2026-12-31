using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABCoopMod.Core;
using TABCoopMod.Determinism;

namespace TABCoopMod.Patches
{
    /// <summary>
    /// Local pure-visual performance patches (100% client-side, zero lockstep/RNG/GUID/gameplay impact).
    /// Controlled via LocalPreferencesStore (persisted in TABCoopMod_Prefs.txt and toggled live from
    /// CoopQuickMenuPanel). Peers with asymmetric settings remain bit-exact in lockstep replay.
    /// </summary>
    internal static class LocalVisualPerfDiag
    {
        internal static long SuppressedVfxCalls;
        internal static long SuppressedShotEffects;
        internal static long SmartLifeMetersHidden;
        internal static long SmartLifeMetersDamagedShown;

        internal static void ResetCounters()
        {
            Interlocked.Exchange(ref SuppressedVfxCalls, 0L);
            Interlocked.Exchange(ref SuppressedShotEffects, 0L);
            Interlocked.Exchange(ref SmartLifeMetersHidden, 0L);
            Interlocked.Exchange(ref SmartLifeMetersDamagedShown, 0L);
        }
    }

    // =========================================================================
    // 1. HideCosmeticColonists: pure-visual SceneObject hide for existing colonists
    //    (new spawns are suppressed in CosmeticColonistSpawnThrottlePatch, and
    //     0x8000... local colonists also skip logic in ZombieSimulationLodManager).
    // =========================================================================
    [HarmonyPatch]
    public static class LocalPerfColonistVisualPatch
    {
        // NOTE: Colonist.OnUpdate() contains a try/catch block that MonoMod on net46 cannot rewrite;
        // OnSceneAdded() is try/catch-free and covers every newly spawned colonist in both Solo & Co-op,
        // while ApplyColonistVisibilityNow() handles live toggles and LevelLoadCompletePatch handles loaded saves.
        public static MethodBase TargetMethod()
        {
            Type tCol = GameBridge.TypeColonist ?? GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_Colonist);
            return tCol != null ? AccessTools.DeclaredMethod(tCol, "OnSceneAdded", Type.EmptyTypes) : null;
        }

        [HarmonyPostfix]
        public static void Postfix(DXEntity __instance)
        {
            if (__instance == null)
                return;
            DXObject so = __instance.SceneObject;
            if (so == null)
                return;
            bool wantVisible = !LocalPreferencesStore.HideCosmeticColonists;
            if (so.Visible != wantVisible)
                so.Visible = wantVisible;
        }

        /// <summary>
        /// Immediately hides or restores all live Colonist SceneObjects when the user clicks
        /// the HUD toggle (even while paused). Strictly touches SceneObject.Visible only.
        /// </summary>
        public static void ApplyColonistVisibilityNow(bool hide)
        {
            try
            {
                DXGame game = DXGame.Current;
                Type tCol = GameBridge.TypeColonist ?? GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_Colonist);
                if (game == null || tCol == null) return;
                if (game.EntitiesOfType(tCol) is HashSet<DXEntity> colonists)
                {
                    foreach (DXEntity c in colonists)
                    {
                        if (c == null || c.Disposed) continue;
                        DXObject so = c.SceneObject;
                        if (so != null)
                            so.Visible = !hide;
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LocalPerfColonistVisualPatch] ApplyColonistVisibilityNow failed: {ex.Message}");
            }
        }
    }

    // =========================================================================
    // 2. ReducedCombatVfx: skips pure-visual hit blood, death blood splatter &
    //    10s ground blood decals, explosion sprites, multi-puff smoke bursts,
    //    CShotEffect muzzle flashes, and locomotive smoke particles.
    //    NEVER touches projectiles, damage calculation, or gameplay explosions.
    // =========================================================================
    [HarmonyPatch]
    public static class LocalPerfVisualEffectsPatch
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            Type vfxType = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_VisualEffects)
                ?? AccessTools.TypeByName(ObfuscatedSymbols.Type_VisualEffects);
            if (vfxType == null) yield break;

            Type tDamage = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXDamageType)
                ?? AccessTools.TypeByName(ObfuscatedSymbols.Type_ZXDamageType);
            Type tExplType = GameBridge.GameAssembly?.GetType("ZX.ZXExplosionType")
                ?? AccessTools.TypeByName("ZX.ZXExplosionType");

            foreach (MethodInfo m in AccessTools.GetDeclaredMethods(vfxType))
            {
                if (m == null || !m.IsStatic || m.IsAbstract || m.ContainsGenericParameters || m.ReturnType != typeof(void))
                    continue;
                ParameterInfo[] ps = m.GetParameters();

                // Hit spark/blood & Death blood splatter + 10s ground decal: void (DXEntity, ZXDamageType)
                if (ps.Length == 2 && ps[0].ParameterType == typeof(DXEntity) && tDamage != null && ps[1].ParameterType == tDamage)
                {
                    yield return m;
                    continue;
                }
                // Explosion sprite: void (ZXExplosionType, PointF, SizeF, float)
                if (ps.Length == 4 && tExplType != null && ps[0].ParameterType == tExplType
                    && ps[1].ParameterType == typeof(PointF) && ps[2].ParameterType == typeof(SizeF) && ps[3].ParameterType == typeof(float))
                {
                    yield return m;
                    continue;
                }
                // Explosion sprite on entity: void (ZXExplosionType, DXEntity, SizeF) or (ZXExplosionType, DXEntity, bool)
                if (ps.Length == 3 && tExplType != null && ps[0].ParameterType == tExplType
                    && ps[1].ParameterType == typeof(DXEntity)
                    && (ps[2].ParameterType == typeof(SizeF) || ps[2].ParameterType == typeof(bool)))
                {
                    yield return m;
                    continue;
                }
                // Multi-puff smoke burst: void (PointF, float, int, float, int)
                if (ps.Length == 5 && ps[0].ParameterType == typeof(PointF) && ps[1].ParameterType == typeof(float)
                    && ps[2].ParameterType == typeof(int) && ps[3].ParameterType == typeof(float) && ps[4].ParameterType == typeof(int))
                {
                    yield return m;
                    continue;
                }
            }
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        public static bool Prefix()
        {
            if (!LocalPreferencesStore.ReducedCombatVfx)
                return true;
            if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                Interlocked.Increment(ref LocalVisualPerfDiag.SuppressedVfxCalls);
            return false;
        }
    }

    [HarmonyPatch]
    public static class LocalPerfShotEffectPatch
    {
        public static MethodBase TargetMethod()
        {
            Type shotType = GameBridge.GameAssembly?.GetType("ZX.Components.CShotEffect")
                ?? AccessTools.TypeByName("ZX.Components.CShotEffect");
            if (shotType == null) return null;

            // Match the unique public void () muzzle-flash trigger across both Vanilla (#=zPlOWI0Q=)
            // and TABModLoader by verifying its IL calls DXGame.InvokeOnStartFrame.
            foreach (MethodInfo m in shotType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (m.ReturnType != typeof(void) || m.GetParameters().Length != 0)
                    continue;
                try
                {
                    foreach (CodeInstruction ci in PatchProcessor.GetOriginalInstructions(m))
                    {
                        if (ci.operand is MethodInfo callee && callee.Name == nameof(DXGame.InvokeOnStartFrame))
                            return m;
                    }
                }
                catch { }
            }
            return null;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        public static bool Prefix()
        {
            if (!LocalPreferencesStore.ReducedCombatVfx)
                return true;
            if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                Interlocked.Increment(ref LocalVisualPerfDiag.SuppressedShotEffects);
            return false;
        }
    }

    [HarmonyPatch]
    public static class LocalPerfLocomotiveSmokePatch
    {
        public static MethodBase TargetMethod()
        {
            Type tLoco = GameBridge.GameAssembly?.GetType("ZX.Entities.Locomotive")
                ?? AccessTools.TypeByName("ZX.Entities.Locomotive");
            return tLoco != null
                ? AccessTools.Method(tLoco, ObfuscatedSymbols.Method_Locomotive_AddParticleSmoke)
                : null;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        public static bool Prefix()
        {
            if (!LocalPreferencesStore.ReducedCombatVfx)
                return true;
            if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                Interlocked.Increment(ref LocalVisualPerfDiag.SuppressedVfxCalls);
            return false;
        }
    }

    // =========================================================================
    // 3. SmartLifeMeters: hides full-HP unit/building health bars even when
    //    DisplayAllLifeMeters (Alt) is enabled, while keeping damaged, selected,
    //    and mouse-hovered bars visible. Runs inside EventOnUpdateSceneObjectParallel
    //    (multi-threaded TPL render workers) with zero allocations on steady state.
    // =========================================================================
    [HarmonyPatch]
    public static class LocalPerfSmartLifeMetersPatch
    {
        private delegate bool InspectLifeMeterDelegate(
            object clife,
            out DXEntity entity,
            out DXObject meter,
            out bool isAlive,
            out bool isDamaged,
            out float lifeRatio,
            out bool isSelected,
            out bool selEnabled);

        private static bool _metaInit;
        private static bool _metaReady;
        private static InspectLifeMeterDelegate _fastInspect;
        private static Func<DXEntity> _fastGetMouseEntity;
        private static Func<bool> _fastIsShowAllMeters;
        private static Func<Point, bool> _fastIsWatchedAndExplored;
        private static Action<DXObject, float> _fastSetMeterFactor;
        private static Func<bool> _fastIsUiSuppressed;

        public static MethodBase TargetMethod()
        {
            EnsureMeta();
            return GameBridge.MethodCLifeUpdateSceneObjParallel
                ?? (GameBridge.TypeCLife != null
                    ? AccessTools.Method(GameBridge.TypeCLife, ObfuscatedSymbols.Method_CLife_UpdateSceneObjectParallel, Type.EmptyTypes)
                    : null);
        }

        private static void EnsureMeta()
        {
            if (_metaInit) return;
            _metaInit = true;
            try
            {
                var asm = GameBridge.GameAssembly;
                if (asm == null) return;

                Type tLife = GameBridge.TypeCLife ?? asm.GetType(ObfuscatedSymbols.Type_CLife);
                Type tZxEnt = GameBridge.TypeZXEntity ?? asm.GetType("ZX.Entities.ZXEntity");
                Type tLevelSys = GameBridge.TypeZXSystemGameLevel ?? asm.GetType(ObfuscatedSymbols.Type_ZXSystemGameLevel);
                Type tMapLayers = asm.GetType(ObfuscatedSymbols.Type_ZXSystemMapLayers);
                Type tMeter = GameBridge.TypeOEntityMeter ?? asm.GetType(ObfuscatedSymbols.Type_OEntityMeter);
                if (tLife == null || tZxEnt == null || tLevelSys == null || tMapLayers == null || tMeter == null)
                    return;

                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                const BindingFlags FS = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

                var mGetCompEntity = typeof(DXComponent).GetProperty("Entity", F)?.GetGetMethod(true);
                var fMeter = tLife.GetField(ObfuscatedSymbols.Field_CLife_EntityMeter, F);
                var fLife = tLife.GetField(ObfuscatedSymbols.Field_CLife_CurrentLife, F);
                var mGetIsAlive = tLife.GetProperty("IsAlive", F)?.GetGetMethod(true);
                var mGetEntParams = AccessTools.Method(tZxEnt, ObfuscatedSymbols.Method_ZXEntity_GetParams, Type.EmptyTypes);
                Type tParams = mGetEntParams?.ReturnType;
                var mGetMaxLife = tParams?.GetProperty("Life", F)?.GetGetMethod(true);
                var mGetSelectable = AccessTools.Method(tZxEnt, ObfuscatedSymbols.Method_ZXEntity_GetSelectable, Type.EmptyTypes);
                Type tSel = mGetSelectable?.ReturnType;
                var mGetSelected = tSel?.GetProperty("Selected", F)?.GetGetMethod(true);
                var mGetSelEnabled = tSel?.GetProperty("Enabled", F)?.GetGetMethod(true);

                var mGetLevelCur = AccessTools.Method(tLevelSys, ObfuscatedSymbols.Method_GetCurrentSingleton, Type.EmptyTypes);
                var fMouseEnt = tLevelSys.GetField(ObfuscatedSymbols.Field_LevelSys_MouseEntity, F);
                var mIsShowAll = AccessTools.Method(tLife, ObfuscatedSymbols.Method_CLife_IsShowAllMeters, Type.EmptyTypes);

                var fMapCur = tMapLayers.GetField(ObfuscatedSymbols.Field_MapLayers_Current, FS);
                var mIsWatched = AccessTools.Method(tMapLayers, ObfuscatedSymbols.Method_MapLayers_IsWatchedPoint, new[] { typeof(Point) });
                var mIsExplored = AccessTools.Method(tMapLayers, ObfuscatedSymbols.Method_MapLayers_IsExploredPoint, new[] { typeof(Point) });
                var mSetFactor = tMeter.GetProperty("FactorValue", F)?.GetSetMethod(true);
                var fDrawingMiniMap = tLevelSys.GetField(ObfuscatedSymbols.Field_LevelSys_IsLoadingSave, FS);
                var mIsGuiVisible = tLevelSys.GetProperty("ISGUIVisible", F)?.GetGetMethod(true);
                Type tZxGame = GameBridge.TypeZXGame ?? asm.GetType(ObfuscatedSymbols.Type_ZXGame);
                var fLoadingSave = tZxGame?.GetField(ObfuscatedSymbols.Field_ZXGame_LoadingSaveGame, F);
                var fChangingScene = tZxGame?.GetField(ObfuscatedSymbols.Field_ZXGame_StartupFadeActive, F);
                var mGetDxGameCur = typeof(DXGame).GetProperty(nameof(DXGame.Current), FS)?.GetGetMethod(true);

                if (mGetCompEntity == null || fMeter == null || fLife == null || mGetIsAlive == null
                    || mGetEntParams == null || mGetMaxLife == null || mGetSelectable == null
                    || mGetSelected == null || mGetSelEnabled == null || mGetLevelCur == null
                    || fMouseEnt == null || mIsShowAll == null || fMapCur == null
                    || mIsWatched == null || mIsExplored == null || mSetFactor == null)
                {
                    ModLogger.Warn("[LocalPerfSmartLifeMetersPatch] Incomplete reflection metadata; smart life meters disabled.");
                    return;
                }

                // 1. Combined CLife inspector
                {
                    var dm = new DynamicMethod(
                        "TABCoop_InspectSmartLifeMeter",
                        typeof(bool),
                        new[]
                        {
                            typeof(object),
                            typeof(DXEntity).MakeByRefType(),
                            typeof(DXObject).MakeByRefType(),
                            typeof(bool).MakeByRefType(),
                            typeof(bool).MakeByRefType(),
                            typeof(float).MakeByRefType(),
                            typeof(bool).MakeByRefType(),
                            typeof(bool).MakeByRefType()
                        },
                        typeof(LocalPerfSmartLifeMetersPatch).Module,
                        skipVisibility: true);
                    var il = dm.GetILGenerator();

                    var locLifeComp = il.DeclareLocal(tLife);
                    var locEnt = il.DeclareLocal(tZxEnt);
                    var locMeter = il.DeclareLocal(typeof(DXObject));
                    var locParams = il.DeclareLocal(tParams);
                    var locCurLife = il.DeclareLocal(typeof(int));
                    var locMaxLife = il.DeclareLocal(typeof(int));
                    var locSel = il.DeclareLocal(tSel);
                    var lblFalse = il.DefineLabel();
                    var lblNoSel = il.DefineLabel();
                    var lblRatioDone = il.DefineLabel();

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Brfalse, lblFalse);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, tLife);
                    il.Emit(OpCodes.Stloc, locLifeComp);

                    il.Emit(OpCodes.Ldloc, locLifeComp);
                    il.Emit(OpCodes.Callvirt, mGetCompEntity);
                    il.Emit(OpCodes.Isinst, tZxEnt);
                    il.Emit(OpCodes.Stloc, locEnt);
                    il.Emit(OpCodes.Ldloc, locEnt);
                    il.Emit(OpCodes.Brfalse, lblFalse);

                    il.Emit(OpCodes.Ldloc, locLifeComp);
                    il.Emit(OpCodes.Ldfld, fMeter);
                    il.Emit(OpCodes.Stloc, locMeter);
                    il.Emit(OpCodes.Ldloc, locMeter);
                    il.Emit(OpCodes.Brfalse, lblFalse);

                    il.Emit(OpCodes.Ldloc, locEnt);
                    il.Emit(OpCodes.Callvirt, mGetEntParams);
                    il.Emit(OpCodes.Stloc, locParams);
                    il.Emit(OpCodes.Ldloc, locParams);
                    il.Emit(OpCodes.Brfalse, lblFalse);

                    // out entity, out meter, out isAlive
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldloc, locEnt);
                    il.Emit(OpCodes.Stind_Ref);

                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Ldloc, locMeter);
                    il.Emit(OpCodes.Stind_Ref);

                    il.Emit(OpCodes.Ldarg_3);
                    il.Emit(OpCodes.Ldloc, locLifeComp);
                    il.Emit(OpCodes.Callvirt, mGetIsAlive);
                    il.Emit(OpCodes.Stind_I1);

                    // curLife, maxLife -> out isDamaged (curLife < maxLife), out lifeRatio
                    il.Emit(OpCodes.Ldloc, locLifeComp);
                    il.Emit(OpCodes.Ldfld, fLife);
                    il.Emit(OpCodes.Stloc, locCurLife);

                    il.Emit(OpCodes.Ldloc, locParams);
                    il.Emit(OpCodes.Callvirt, mGetMaxLife);
                    il.Emit(OpCodes.Stloc, locMaxLife);

                    il.Emit(OpCodes.Ldarg_S, (byte)4);
                    il.Emit(OpCodes.Ldloc, locCurLife);
                    il.Emit(OpCodes.Ldloc, locMaxLife);
                    il.Emit(OpCodes.Clt);
                    il.Emit(OpCodes.Stind_I1);

                    var lblPositiveMax = il.DefineLabel();
                    il.Emit(OpCodes.Ldloc, locMaxLife);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Cgt);
                    il.Emit(OpCodes.Brtrue, lblPositiveMax);
                    il.Emit(OpCodes.Ldarg_S, (byte)5);
                    il.Emit(OpCodes.Ldc_R4, 1f);
                    il.Emit(OpCodes.Stind_R4);
                    il.Emit(OpCodes.Br, lblRatioDone);
                    il.MarkLabel(lblPositiveMax);
                    il.Emit(OpCodes.Ldarg_S, (byte)5);
                    il.Emit(OpCodes.Ldloc, locCurLife);
                    il.Emit(OpCodes.Conv_R4);
                    il.Emit(OpCodes.Ldloc, locMaxLife);
                    il.Emit(OpCodes.Conv_R4);
                    il.Emit(OpCodes.Div);
                    il.Emit(OpCodes.Stind_R4);
                    il.MarkLabel(lblRatioDone);

                    // sel = ent.GetSelectable();
                    il.Emit(OpCodes.Ldloc, locEnt);
                    il.Emit(OpCodes.Callvirt, mGetSelectable);
                    il.Emit(OpCodes.Stloc, locSel);
                    il.Emit(OpCodes.Ldloc, locSel);
                    il.Emit(OpCodes.Brfalse, lblNoSel);

                    il.Emit(OpCodes.Ldarg_S, (byte)6);
                    il.Emit(OpCodes.Ldloc, locSel);
                    il.Emit(OpCodes.Callvirt, mGetSelected);
                    il.Emit(OpCodes.Stind_I1);

                    il.Emit(OpCodes.Ldarg_S, (byte)7);
                    il.Emit(OpCodes.Ldloc, locSel);
                    il.Emit(OpCodes.Callvirt, mGetSelEnabled);
                    il.Emit(OpCodes.Stind_I1);

                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Ret);

                    il.MarkLabel(lblNoSel);
                    il.Emit(OpCodes.Ldarg_S, (byte)6);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stind_I1);
                    il.Emit(OpCodes.Ldarg_S, (byte)7);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stind_I1);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Ret);

                    il.MarkLabel(lblFalse);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Stind_Ref);
                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Stind_Ref);
                    il.Emit(OpCodes.Ldarg_3);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stind_I1);
                    il.Emit(OpCodes.Ldarg_S, (byte)4);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stind_I1);
                    il.Emit(OpCodes.Ldarg_S, (byte)5);
                    il.Emit(OpCodes.Ldc_R4, 0f);
                    il.Emit(OpCodes.Stind_R4);
                    il.Emit(OpCodes.Ldarg_S, (byte)6);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stind_I1);
                    il.Emit(OpCodes.Ldarg_S, (byte)7);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stind_I1);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ret);

                    _fastInspect = (InspectLifeMeterDelegate)dm.CreateDelegate(typeof(InspectLifeMeterDelegate));
                }

                // 2. Fast MouseEntity reader
                {
                    var dm = new DynamicMethod("TABCoop_GetMouseEntityFast", typeof(DXEntity), Type.EmptyTypes,
                        typeof(LocalPerfSmartLifeMetersPatch).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    var locSys = il.DeclareLocal(tLevelSys);
                    var lblNull = il.DefineLabel();
                    il.Emit(OpCodes.Call, mGetLevelCur);
                    il.Emit(OpCodes.Stloc, locSys);
                    il.Emit(OpCodes.Ldloc, locSys);
                    il.Emit(OpCodes.Brfalse, lblNull);
                    il.Emit(OpCodes.Ldloc, locSys);
                    il.Emit(OpCodes.Ldfld, fMouseEnt);
                    il.Emit(OpCodes.Ret);
                    il.MarkLabel(lblNull);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Ret);
                    _fastGetMouseEntity = (Func<DXEntity>)dm.CreateDelegate(typeof(Func<DXEntity>));
                }

                // 3. Fast IsShowAllMeters reader
                {
                    var dm = new DynamicMethod("TABCoop_IsShowAllMetersFast", typeof(bool), Type.EmptyTypes,
                        typeof(LocalPerfSmartLifeMetersPatch).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Call, mIsShowAll);
                    il.Emit(OpCodes.Ret);
                    _fastIsShowAllMeters = (Func<bool>)dm.CreateDelegate(typeof(Func<bool>));
                }

                // 4. Fast MapLayers IsWatched && IsExplored check
                {
                    var dm = new DynamicMethod("TABCoop_IsWatchedAndExploredFast", typeof(bool), new[] { typeof(Point) },
                        typeof(LocalPerfSmartLifeMetersPatch).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    var locLayers = il.DeclareLocal(tMapLayers);
                    var lblFalse = il.DefineLabel();
                    il.Emit(OpCodes.Ldsfld, fMapCur);
                    il.Emit(OpCodes.Stloc, locLayers);
                    il.Emit(OpCodes.Ldloc, locLayers);
                    il.Emit(OpCodes.Brfalse, lblFalse);
                    il.Emit(OpCodes.Ldloc, locLayers);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Callvirt, mIsWatched);
                    il.Emit(OpCodes.Brfalse, lblFalse);
                    il.Emit(OpCodes.Ldloc, locLayers);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Callvirt, mIsExplored);
                    il.Emit(OpCodes.Ret);
                    il.MarkLabel(lblFalse);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ret);
                    _fastIsWatchedAndExplored = (Func<Point, bool>)dm.CreateDelegate(typeof(Func<Point, bool>));
                }

                // 5. Fast OEntityMeter.FactorValue setter
                {
                    var dm = new DynamicMethod("TABCoop_SetEntityMeterFactorFast", typeof(void), new[] { typeof(DXObject), typeof(float) },
                        typeof(LocalPerfSmartLifeMetersPatch).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, tMeter);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Callvirt, mSetFactor);
                    il.Emit(OpCodes.Ret);
                    _fastSetMeterFactor = (Action<DXObject, float>)dm.CreateDelegate(typeof(Action<DXObject, float>));
                }

                // 6. Zero-alloc UI suppression check (DrawingMiniMap || LoadingSaveGame || ChangingScene || !ISGUIVisible)
                {
                    var dm = new DynamicMethod("TABCoop_IsSmartMeterUiSuppressedFast", typeof(bool), Type.EmptyTypes,
                        typeof(LocalPerfSmartLifeMetersPatch).Module, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    var lblRetTrue = il.DefineLabel();
                    var lblCheckGui = il.DefineLabel();
                    var lblDone = il.DefineLabel();

                    if (fDrawingMiniMap != null && fDrawingMiniMap.IsStatic && fDrawingMiniMap.FieldType == typeof(bool))
                    {
                        il.Emit(OpCodes.Ldsfld, fDrawingMiniMap);
                        il.Emit(OpCodes.Brtrue, lblRetTrue);
                    }
                    if (tZxGame != null && mGetDxGameCur != null
                        && ((fLoadingSave != null && !fLoadingSave.IsStatic && fLoadingSave.FieldType == typeof(bool))
                            || (fChangingScene != null && !fChangingScene.IsStatic && fChangingScene.FieldType == typeof(bool))))
                    {
                        var locZxGame = il.DeclareLocal(tZxGame);
                        il.Emit(OpCodes.Call, mGetDxGameCur);
                        il.Emit(OpCodes.Isinst, tZxGame);
                        il.Emit(OpCodes.Stloc, locZxGame);
                        il.Emit(OpCodes.Ldloc, locZxGame);
                        il.Emit(OpCodes.Brfalse, lblCheckGui);
                        if (fLoadingSave != null && !fLoadingSave.IsStatic && fLoadingSave.FieldType == typeof(bool))
                        {
                            il.Emit(OpCodes.Ldloc, locZxGame);
                            il.Emit(OpCodes.Ldfld, fLoadingSave);
                            il.Emit(OpCodes.Brtrue, lblRetTrue);
                        }
                        if (fChangingScene != null && !fChangingScene.IsStatic && fChangingScene.FieldType == typeof(bool))
                        {
                            il.Emit(OpCodes.Ldloc, locZxGame);
                            il.Emit(OpCodes.Ldfld, fChangingScene);
                            il.Emit(OpCodes.Brtrue, lblRetTrue);
                        }
                    }
                    il.MarkLabel(lblCheckGui);
                    if (mIsGuiVisible != null)
                    {
                        var locSys = il.DeclareLocal(tLevelSys);
                        il.Emit(OpCodes.Call, mGetLevelCur);
                        il.Emit(OpCodes.Stloc, locSys);
                        il.Emit(OpCodes.Ldloc, locSys);
                        il.Emit(OpCodes.Brfalse, lblDone);
                        il.Emit(OpCodes.Ldloc, locSys);
                        il.Emit(OpCodes.Callvirt, mIsGuiVisible);
                        il.Emit(OpCodes.Brfalse, lblRetTrue);
                    }
                    il.MarkLabel(lblDone);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ret);

                    il.MarkLabel(lblRetTrue);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Ret);
                    _fastIsUiSuppressed = (Func<bool>)dm.CreateDelegate(typeof(Func<bool>));
                }

                _metaReady = true;
                ModLogger.Info("[Perf] Compiled DynamicMethods for LocalPerfSmartLifeMetersPatch.");
            }
            catch (Exception ex)
            {
                _metaReady = false;
                ModLogger.Warn($"[LocalPerfSmartLifeMetersPatch] EnsureMeta failed: {ex.Message}");
            }
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.High)]
        public static bool Prefix(object __instance)
        {
            if (!LocalPreferencesStore.SmartLifeMeters || GameBridge.ForceShowAllMetersForTest || !_metaReady)
                return true;

            if (!_fastInspect(
                    __instance,
                    out DXEntity entity,
                    out DXObject meter,
                    out bool isAlive,
                    out bool isDamaged,
                    out float lifeRatio,
                    out bool isSelected,
                    out bool selEnabled))
                return true;

            DXEntity hovered = _fastGetMouseEntity();
            bool isHovered = ReferenceEquals(hovered, entity);
            bool wantsMeter = isAlive && (isDamaged || isSelected || isHovered);

            if (!wantsMeter)
            {
                // Full-HP, unselected, unhovered (or dead): hide meter even if Alt (DisplayAllLifeMeters) is active.
                if (meter.Scene != null)
                {
                    DXObject m = meter;
                    DXGame.Current?.InvokeOnFinishFrame(() =>
                    {
                        try { m.RemoveFromScene(); } catch { }
                    });
                }
                if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                    Interlocked.Increment(ref LocalVisualPerfDiag.SmartLifeMetersHidden);
                return false;
            }

            // Entity wants a meter (damaged, selected, or hovered).
            // If hovered or Alt (DisplayAllLifeMeters) is already ON, vanilla handles visibility/fog/modal exact.
            if (isHovered || _fastIsShowAllMeters())
                return true;

            // Alt is OFF, yet entity is damaged or selected -> show meter automatically when visible & watched.
            DXObject so = entity.SceneObject;
            var game = DXGame.Current;
            bool shouldShow = selEnabled
                && so != null && so.IsPixelAreaVisible && so.Opacity > 0.2f
                && game != null && game.InputEnabled
                && !DXModalScreen.IsInModal
                && !LockstepClock.LoadingLevel
                && (_fastIsUiSuppressed == null || !_fastIsUiSuppressed())
                && _fastIsWatchedAndExplored(entity.Cell);

            if (shouldShow)
            {
                _fastSetMeterFactor(meter, lifeRatio);
                if (meter.Scene == null)
                {
                    DXObject m = meter;
                    DXEntity ent = entity;
                    game.InvokeOnFinishFrame(() =>
                    {
                        try
                        {
                            if (m != null && m.Parent == null && ent != null && !ent.Disposed && ent.InScene)
                                DXIsometricGridObject.Current?.AddObject(m);
                        }
                        catch { }
                    });
                }
                if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                    Interlocked.Increment(ref LocalVisualPerfDiag.SmartLifeMetersDamagedShown);
            }
            else if (meter.Scene != null)
            {
                DXObject m = meter;
                game?.InvokeOnFinishFrame(() =>
                {
                    try { m.RemoveFromScene(); } catch { }
                });
            }
            return false;
        }
    }
}
