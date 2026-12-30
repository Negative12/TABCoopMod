using System;
using System.Collections;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;
using TABCoopMod.Testing;

namespace TABCoopMod.Determinism
{
    /// <summary>
    /// Brackets ZX.GameSystems.ZXMapDrawer.#=zl2XxwLg=(DXLevel) so level/map RNG streams are
    /// seeded identically, DXHelper_Task.For runs sequentially during terrain/tree/grass generation,
    /// and local GrassQuality settings (VeryLow..High) are completely isolated from map RNG,
    /// synced entity IDs, and DXWorldGrid._EntitiesAtCell spatial lookups.
    /// </summary>
    [HarmonyPatch]
    public static class DeterministicMapDrawerPatch
    {
        public struct MapDrawerScopeState
        {
            public bool PrevInMapDrawer;
            public object PrevMapDrawer;
            public int PrevNCells;
        }

        private static bool _metaInit;
        private static PropertyInfo _pMapDrawerNCells;
        private static PropertyInfo _pMapDrawerRandom;
        private static MethodInfo _mMapDrawerGetTheme;
        private static MethodInfo _mGetThemesDict;
        private static PropertyInfo _pThemeTemplateGrassHerb;
        private static FieldInfo _fConfigGrassQuality;
        private static bool _grassTemplatesDecoupled;
        private static bool _loggedGrassOverride;

        [ThreadStatic] private static object _currentMapDrawer;
        [ThreadStatic] private static int _currentMapNCells;

        private static void EnsureMeta()
        {
            if (_metaInit) return;
            _metaInit = true;
            try
            {
                var asm = GameBridge.GameAssembly;
                if (asm == null) return;

                var tDrawer = asm.GetType(ObfuscatedSymbols.Type_ZXMapDrawer);
                if (tDrawer != null)
                {
                    _pMapDrawerNCells = AccessTools.Property(tDrawer, "NCells");
                    _pMapDrawerRandom = AccessTools.Property(tDrawer, "Random");
                    _mMapDrawerGetTheme = AccessTools.Method(tDrawer, ObfuscatedSymbols.Method_ZXMapDrawer_GetTheme, Type.EmptyTypes);
                }

                var tTheme = asm.GetType(ObfuscatedSymbols.Type_ZXMapTheme);
                if (tTheme != null)
                {
                    _mGetThemesDict = AccessTools.Method(tTheme, ObfuscatedSymbols.Method_ZXMapTheme_GetThemes, Type.EmptyTypes);
                    _pThemeTemplateGrassHerb = AccessTools.Property(tTheme, "TemplateGrassHerb");
                }

                var tCfg = asm.GetType(ObfuscatedSymbols.Type_ZXGameConfiguration);
                if (tCfg != null)
                {
                    _fConfigGrassQuality = AccessTools.Field(tCfg, ObfuscatedSymbols.Field_ZXGameConfig_GrassQuality);
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[MapDrawerPatch] EnsureMeta failed: {ex.Message}");
            }
        }

        private static void ApplyOptionalGrassQualityOverrideInMemory()
        {
            TestHarnessConfig.Initialize();
            string spec = TestHarnessConfig.OverrideGrassQuality;
            if (string.IsNullOrWhiteSpace(spec) || _fConfigGrassQuality == null) return;

            var cfg = DXGame.Current?.Configuration;
            if (cfg == null || !_fConfigGrassQuality.DeclaringType.IsInstanceOfType(cfg)) return;

            if (Enum.TryParse<DXQuality4Type>(spec.Trim(), ignoreCase: true, out var parsed))
            {
                _fConfigGrassQuality.SetValue(cfg, parsed);
                if (!_loggedGrassOverride)
                {
                    _loggedGrassOverride = true;
                    ModLogger.Info($"[MapDrawerPatch] Applied in-memory TABCOOP_GRASS_QUALITY override -> {parsed} (Configuration.txt untouched).");
                }
            }
        }

        private static void EnsureGrassTemplatesExcludedFromWorldGrid(object mapDrawerInstance)
        {
            try
            {
                if (_pThemeTemplateGrassHerb == null) return;

                // CInvisibleUnderBuilding maintains its own static DXSpatialGrid (#=zuJKJSaSHaaEj) for fading
                // grass beneath buildings/farms; nothing in gameplay queries GrassHerb in DXWorldGrid._EntitiesAtCell.
                // Setting CacheWorldPosition = false keeps 0..110k decorative grass blades out of _EntitiesAtCell
                // across all GrassQuality tiers, eliminating spatial-query cache pollution and cell-list divergence.
                if (!_grassTemplatesDecoupled && _mGetThemesDict != null)
                {
                    if (_mGetThemesDict.Invoke(null, null) is IDictionary themesDict)
                    {
                        int updated = 0;
                        foreach (object themeObj in themesDict.Values)
                        {
                            if (themeObj == null) continue;
                            if (_pThemeTemplateGrassHerb.GetValue(themeObj, null) is DXEntityTemplate grassTpl && grassTpl.CacheWorldPosition)
                            {
                                grassTpl.CacheWorldPosition = false;
                                updated++;
                            }
                        }
                        _grassTemplatesDecoupled = true;
                        if (updated > 0)
                            ModLogger.Info($"[MapDrawerPatch] Decoupled {updated} theme TemplateGrassHerb templates from DXWorldGrid._EntitiesAtCell (CacheWorldPosition=false).");
                    }
                }

                if (mapDrawerInstance != null && _mMapDrawerGetTheme != null)
                {
                    object curTheme = _mMapDrawerGetTheme.Invoke(mapDrawerInstance, null);
                    if (curTheme != null && _pThemeTemplateGrassHerb.GetValue(curTheme, null) is DXEntityTemplate curGrassTpl && curGrassTpl.CacheWorldPosition)
                        curGrassTpl.CacheWorldPosition = false;
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[MapDrawerPatch] EnsureGrassTemplatesExcludedFromWorldGrid failed: {ex.Message}");
            }
        }

        internal static bool TryBeginIsolatedGrassLoop(int startInclusive, int endExclusive, out DXRandom savedMapRandom)
        {
            savedMapRandom = null;
            // In ZXMapDrawer.#=z0Pkwp_k=(DXLevel), ONLY the GrassQuality loop invokes DXHelper_Task.For(2, NCells - 3, ...).
            if (startInclusive != 2 || _currentMapDrawer == null || _currentMapNCells <= 5 || endExclusive != _currentMapNCells - 3)
                return false;
            if (_pMapDrawerRandom == null)
                return false;

            try
            {
                savedMapRandom = _pMapDrawerRandom.GetValue(_currentMapDrawer, null) as DXRandom;
                int grassSeed = unchecked(LockstepClock.EffectiveLoadSeed ^ 0x47524153);
                _pMapDrawerRandom.SetValue(_currentMapDrawer, new DXRandom(grassSeed), null);
                LockstepClock.EnterVisualVfxContext();
                return true;
            }
            catch
            {
                savedMapRandom = null;
                return false;
            }
        }

        internal static void EndIsolatedGrassLoop(DXRandom savedMapRandom)
        {
            LockstepClock.ExitVisualVfxContext();
            try
            {
                if (_currentMapDrawer != null && _pMapDrawerRandom != null && savedMapRandom != null)
                    _pMapDrawerRandom.SetValue(_currentMapDrawer, savedMapRandom, null);
            }
            catch
            {
            }
        }

        public static MethodBase TargetMethod()
        {
            var type = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXMapDrawer);
            return type != null ? AccessTools.Method(type, ObfuscatedSymbols.Method_ZXMapDrawer_Apply, new[] { typeof(DXLevel) }) : null;
        }

        [HarmonyPrefix]
        public static void Prefix(object __instance, DXLevel __0, out MapDrawerScopeState __state)
        {
            EnsureMeta();
            __state = new MapDrawerScopeState
            {
                PrevInMapDrawer = LockstepClock.InMapDrawer,
                PrevMapDrawer = _currentMapDrawer,
                PrevNCells = _currentMapNCells
            };
            LockstepClock.InMapDrawer = true;
            _currentMapDrawer = __instance;
            int nCells = __0?.NCells ?? 0;
            if (nCells <= 0 && __instance != null && _pMapDrawerNCells != null)
            {
                try { nCells = (int)_pMapDrawerNCells.GetValue(__instance, null); } catch { }
            }
            _currentMapNCells = nCells;

            ApplyOptionalGrassQualityOverrideInMemory();
            if (LockstepClock.IsDeterministicModeActive)
            {
                EnsureGrassTemplatesExcludedFromWorldGrid(__instance);
                if (__0 != null)
                    __0.Random = new DXRandom(LockstepClock.EffectiveLoadSeed);
                LockstepClock.ResetSyncedRandomStreamsForInitLevel();
            }
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance, DXLevel __0)
        {
            if (__instance == null || __0 == null)
                return;
            if (!Sync.CoopBalanceManager.ShouldPruneDisconnectedInitialZombies(__0))
                return;
            try
            {
                Sync.MultiBaseMapGenerator.PruneDisconnectedInitialZombiesAfterDraw(__instance, __0);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[MapDrawerPatch] Post-draw zombie connectivity cleanup failed: {ex.Message}");
            }
        }

        [HarmonyFinalizer]
        public static void Finalizer(MapDrawerScopeState __state)
        {
            LockstepClock.InMapDrawer = __state.PrevInMapDrawer;
            _currentMapDrawer = __state.PrevMapDrawer;
            _currentMapNCells = __state.PrevNCells;
        }
    }

    [HarmonyPatch]
    public static class DeterministicTaskPatch
    {
        // Serialize both physics loops on the physics thread:
        // - Loop 1 (StartUpdatePhysics) mutates Body.PhysicMass/Velocity/Force/Position via Chipmunk2D
        //   cpBodyActivate, which updates shared cpSpace active/sleeping lists and arbiter islands.
        //   Running Loop 1 across multiple threads causes wakeup-order races and wandering zombie drift.
        // - Loop 2 (OnNewPositionComputed) reads back positions and updates DXWorldGrid.
        private static bool Active => LockstepClock.IsDeterministicModeActive
            && ((LockstepClock.InPhysicsReadback && LockstepClock.IsPhysicsThreadActive())
                || LockstepClock.InMapDrawer);

        /// <summary>
        /// True when the calling thread already holds DXGame.SyncDrawing (notably inside
        /// ZXSystemGameLevel minimap terrain baking -> DXScene.RenderObjectToBitmap -> RenderScene).
        /// Spawning TPL workers and blocking in Task.WaitAll while holding DXGame.SyncDrawing
        /// deadlocks the main thread permanently if any worker touches DXGame.SyncDrawing;
        /// running the loop sequentially on the calling thread eliminates that deadlock class
        /// across both Vanilla and TABModLoader runtimes without affecting normal frame rendering.
        /// </summary>
        internal static bool ShouldSerializeForSyncDrawing(object syncDrawingLock)
        {
            return syncDrawingLock != null && System.Threading.Monitor.IsEntered(syncDrawingLock);
        }

        private static bool HoldingSyncDrawing => ShouldSerializeForSyncDrawing(DXGame.SyncDrawing);

        [HarmonyPatch]
        public static class ForIndex
        {
            public static MethodBase TargetMethod() =>
                AccessTools.Method(typeof(DXHelper_Task), "For",
                    new[] { typeof(int), typeof(int), typeof(Action<int>), typeof(int), typeof(int) });

            [HarmonyPrefix]
            public static bool Prefix(int __0, int __1, Action<int> __2)
            {
                if (!HoldingSyncDrawing && !Active) return true;
                for (int i = __0; i < __1; i++) __2(i);
                return false;
            }
        }

        [HarmonyPatch]
        public static class ForRange
        {
            public static MethodBase TargetMethod() =>
                AccessTools.Method(typeof(DXHelper_Task), "For",
                    new[] { typeof(int), typeof(int), typeof(Action<int, int>), typeof(int), typeof(int) });

            [HarmonyPrefix]
            public static bool Prefix(int __0, int __1, Action<int, int> __2)
            {
                if (HoldingSyncDrawing)
                {
                    __2(__0, __1);
                    return false;
                }

                if (!LockstepClock.IsDeterministicModeActive) return true;

                bool inPhysThread = LockstepClock.InPhysicsStep && LockstepClock.IsPhysicsThreadActive();
                if (!inPhysThread && !LockstepClock.InMapDrawer)
                    return true;

                if (!LockstepClock.InPhysicsStep)
                {
                    DXRandom savedMapRng = null;
                    bool isolatedGrass = LockstepClock.InMapDrawer
                        && DeterministicMapDrawerPatch.TryBeginIsolatedGrassLoop(__0, __1, out savedMapRng);
                    try
                    {
                        __2(__0, __1);
                    }
                    finally
                    {
                        if (isolatedGrass)
                            DeterministicMapDrawerPatch.EndIsolatedGrassLoop(savedMapRng);
                    }
                    return false;
                }

                bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive;
                long t0 = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
                if (LockstepClock.InPhysicsReadback && LockstepClock.TryRunMergedPhysicsReadbackAndQuantize(__0, __1))
                {
                    if (samplePerf)
                        DeterministicSandboxPatches.DiagPhysFor2Ticks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                    return false;
                }

                // Physics Loop 1 (StartUpdatePhysics):
                // - Apply pending M6 kinematic and Stage 5A dormant body transitions EXACTLY ONCE per physics step
                //   before dispatching Loop 1 so M2 parallel vs filtered sequential fallback can never double-drain
                //   rate-limited transition queues and cause peer divergence.
                // - When Module M2 (OptPhysBridgePar) is enabled, runs Two-Phase Fork-Join steering across ParallelWorkers
                //   using direct cpBody pointers for awake bodies and sequential Phase 1B commit for sleeping islands.
                // - Otherwise runs sequentially on the physics thread while bypassing resting dormant zombies.
                if (!LockstepClock.InPhysicsReadback)
                {
                    SwarmAlgorithmicOptManager.ApplyPendingKinematicTransitions();
                    if (ZombieSimulationLodManager.HasPendingDormantMaskOps)
                        ZombieSimulationLodManager.ApplyPendingDormantBodyMaskOps();
                }

                if (LockstepClock.InPhysicsReadback
                    || (!SwarmAlgorithmicOptManager.TryRunParallelStartUpdatePhysics(__0, __1)
                        && !ZombieSimulationLodManager.TryRunFilteredStartUpdatePhysics(__0, __1)))
                {
                    __2(__0, __1);
                }

                if (samplePerf)
                {
                    long dt = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                    if (LockstepClock.InPhysicsReadback)
                        DeterministicSandboxPatches.DiagPhysFor2Ticks += dt;
                    else
                        DeterministicSandboxPatches.DiagPhysFor1Ticks += dt;
                }
                return false;
            }
        }

        [HarmonyPatch]
        public static class ForRangeWithThread
        {
            public static MethodBase TargetMethod() =>
                AccessTools.Method(typeof(DXHelper_Task), "For",
                    new[] { typeof(int), typeof(int), typeof(Action<int, int, int>), typeof(int), typeof(int) });

            [HarmonyPrefix]
            public static bool Prefix(int __0, int __1, Action<int, int, int> __2)
            {
                if (!HoldingSyncDrawing && !Active) return true;
                __2(__0, __1, 0);
                return false;
            }
        }
    }
}
