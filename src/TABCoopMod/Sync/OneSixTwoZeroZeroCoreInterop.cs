using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;
using TABCoopMod.Determinism;

namespace TABCoopMod.Sync
{
    /// <summary>
    /// Late-bound runtime Harmony interop for <c>16200Core.dll</c> (loaded dynamically by
    /// <c>AX.ModLoader</c> after <see cref="Bootstrap.ModEntry"/> initializes).
    /// Handles:
    ///   - Deterministic GUID / RNG isolation for <c>UnitSpawnUtility.TrySpawnUnitNearCommandCenter</c>
    ///   - Persistence &amp; StateHasher serialization of <c>HeroBurstSkillController.ActiveStatesByHeroId</c>
    ///   - Hook registration &amp; dispatch targets for Phase B Multi-Faction terrain/heroes.
    /// </summary>
    public static class OneSixTwoZeroZeroCoreInterop
    {
        public const string BurstStateScriptVarKey = "TABCoop_16200_HeroBurstStates";

        private static readonly object _patchLock = new object();
        private static bool _asmLoadSubscribed;
        private static Assembly _patchedCoreAssembly;
        private static Harmony _coreHarmony;

        // HeroBurstSkillController reflection cache
        private static Type _tBurstCtrl;
        private static FieldInfo _fBurstStatesByHeroId;
        private static Type _tBurstState;
        private static FieldInfo _fBurstDamageFactor;
        private static FieldInfo _fBurstAttackSpeedFactor;
        private static FieldInfo _fBurstAoeRangeBonus;
        private static FieldInfo _fBurstLastRefreshTime;
        private static FieldInfo _fBurstExpireGameTime;
        private static FieldInfo _fBurstCooldownExpireGameTime;
        private static MethodInfo _mGetOrCreateBurstCmd;

        // MapMountainGrassPostProcessController reflection cache
        private static Type _tMapMountainCtrl;
        private static MethodInfo _mMapTryReadConfiguredRadius;
        private static MethodInfo _mMapRemoveVolcanoes;
        private static MethodInfo _mMapFillZombies;

        // StartUnitsVariableController & UnitSpawnUtility reflection cache
        private static Type _tStartUnitsCtrl;
        private static Type _tUnitSpawnUtility;
        private static Type _tUnitSpawnRequest;
        private static FieldInfo _fStartSpawnedIds;
        private static MethodInfo _mStartRemoveTracked;
        private static MethodInfo _mStartReadRequests;
        private static MethodInfo _mStartSpawnUnits;
        private static PropertyInfo _pReqUnitType;
        private static PropertyInfo _pReqCount;
        private static MethodInfo _mUnitBuildSpawnLayer;
        private static MethodInfo _mUnitTryResolveTemplate;
        private static MethodInfo _mUnitTrySpawnNearCC;

        // HeroRespawnController reflection cache
        private static Type _tRespawnCtrl;
        private static MethodInfo _mRespawnIsSupportedHeroType;
        private static MethodInfo _mRespawnTryReadDelayHours;
        private static MethodInfo _mRespawnEnsureVisualScale;
        private static MethodInfo _mRespawnEnsureSelectorScale;
        private static MethodInfo _mRespawnEnsureMiniMapMarker;
        private static MethodInfo _mRespawnGetVisualScaleFactor;
        private static MethodInfo _mRespawnNotifyRespawn;
        private static MethodInfo _mRespawnPlayVoice;
        private static MethodInfo _mRespawnReadHeroScale;
        private static MethodInfo _mRespawnReadSelectorScale;
        private static MethodInfo _mRespawnReadSelectorOffsetPixels;
        private static MethodInfo _mRespawnReadSelectorOffsetXPixels;
        private static MethodInfo _mRespawnReadShotSizeFactor;
        private static MethodInfo _mRespawnReadShotOffsetFactor;
        private static FieldInfo _fRespawnSelectorOffsetXPixels;
        private static FieldInfo _fRespawnSelectorOffsetPixels;
        private static FieldInfo _fRespawnShotEffectSizeFactor;
        private static FieldInfo _fRespawnShotEffectOffsetFactor;

        // HeroLevelController reflection cache
        private static Type _tLevelCtrl;
        private static FieldInfo _fLevelResolvedThresholds;
        private static MethodInfo _mLevelReadMax;
        private static MethodInfo _mLevelReadFallback;
        private static MethodInfo _mLevelBuildThresholds;
        private static MethodInfo _mLevelShowLevelUpNotif;
        private static MethodInfo _mLevelPlayLevelUpSound;

        public static void InitializeHook()
        {
            lock (_patchLock)
            {
                if (!_asmLoadSubscribed)
                {
                    _asmLoadSubscribed = true;
                    try
                    {
                        AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoaded;
                    }
                    catch { }
                }
            }
            EnsurePatched();
        }

        private static void OnAssemblyLoaded(object sender, AssemblyLoadEventArgs args)
        {
            try
            {
                var asm = args?.LoadedAssembly;
                if (asm == null) return;
                string name = asm.GetName().Name;
                if (string.Equals(name, OneSixTwoZeroZeroManager.CoreAssemblySimpleName, StringComparison.OrdinalIgnoreCase))
                {
                    EnsurePatched();
                }
            }
            catch { }
        }

        public static void EnsurePatched()
        {
            Assembly coreAsm = OneSixTwoZeroZeroManager.TryGet16200CoreAssembly();
            if (coreAsm == null)
                return;

            lock (_patchLock)
            {
                if (ReferenceEquals(_patchedCoreAssembly, coreAsm))
                    return;

                try
                {
                    _patchedCoreAssembly = coreAsm;
                    _coreHarmony = _coreHarmony ?? new Harmony("com.tabcoopmod.16200interop");
                    ResolveBurstReflection(coreAsm);
                    PatchUnitSpawnUtility(coreAsm);
                    PatchHeroBurstController(coreAsm);
                    PatchMapMountainPostProcess(coreAsm);
                    PatchStartUnitsController(coreAsm);
                    PatchHeroRespawnController(coreAsm);
                    PatchHeroLevelController(coreAsm);
                    ModLogger.Info($"[16200Interop] Applied runtime Harmony interop patches to {coreAsm.FullName}.");
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[16200Interop] Failed to patch 16200Core runtime hooks: {ex.Message}");
                }
            }
        }

        private static Type FindCoreType(Assembly coreAsm, string simpleName)
        {
            return coreAsm.GetType(simpleName, throwOnError: false)
                ?? coreAsm.GetType("ZXMod." + simpleName, throwOnError: false)
                ?? coreAsm.GetType("_16200Core." + simpleName, throwOnError: false);
        }

        private static void ResolveBurstReflection(Assembly coreAsm)
        {
            const BindingFlags BF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            _tBurstCtrl = FindCoreType(coreAsm, "HeroBurstSkillController");
            if (_tBurstCtrl == null)
                return;

            _fBurstStatesByHeroId = _tBurstCtrl.GetField("ActiveStatesByHeroId", BF);
            _mGetOrCreateBurstCmd = _tBurstCtrl.GetMethod("GetOrCreateBurstSkillCommand", BF);
            _tBurstState = _tBurstCtrl.GetNestedType("HeroBurstState", BindingFlags.Public | BindingFlags.NonPublic);
            if (_tBurstState != null)
            {
                _fBurstDamageFactor = _tBurstState.GetField("DamageFactor", BF);
                _fBurstAttackSpeedFactor = _tBurstState.GetField("AttackSpeedFactor", BF);
                _fBurstAoeRangeBonus = _tBurstState.GetField("AoeRangeBonus", BF);
                _fBurstLastRefreshTime = _tBurstState.GetField("LastCommandOverrideRefreshGameTime", BF);
                _fBurstExpireGameTime = _tBurstState.GetField("ExpireGameTime", BF);
                _fBurstCooldownExpireGameTime = _tBurstState.GetField("CooldownExpireGameTime", BF);
            }
        }

        private static void PatchUnitSpawnUtility(Assembly coreAsm)
        {
            Type tSpawn = FindCoreType(coreAsm, "UnitSpawnUtility");
            if (tSpawn == null) return;
            MethodInfo mTrySpawn = AccessTools.Method(tSpawn, "TrySpawnUnitNearCommandCenter");
            if (mTrySpawn == null) return;

            var prefix = new HarmonyMethod(typeof(OneSixTwoZeroZeroCoreInterop), nameof(UnitSpawnPrefix));
            var finalizer = new HarmonyMethod(typeof(OneSixTwoZeroZeroCoreInterop), nameof(UnitSpawnFinalizer));
            _coreHarmony.Patch(mTrySpawn, prefix: prefix, finalizer: finalizer);
        }

        private static void PatchHeroBurstController(Assembly coreAsm)
        {
            if (_tBurstCtrl == null) return;
            MethodInfo mActivate = AccessTools.Method(_tBurstCtrl, "TryActivateBurst");
            if (mActivate != null)
            {
                _coreHarmony.Patch(mActivate, postfix: new HarmonyMethod(typeof(OneSixTwoZeroZeroCoreInterop), nameof(BurstActivatedPostfix)));
            }

            MethodInfo mOnShowScene = AccessTools.Method(_tBurstCtrl, "OnShowScene");
            if (mOnShowScene != null)
            {
                _coreHarmony.Patch(mOnShowScene, postfix: new HarmonyMethod(typeof(OneSixTwoZeroZeroCoreInterop), nameof(BurstOnShowScenePostfix)));
            }
        }

        private static void PatchMapMountainPostProcess(Assembly coreAsm)
        {
            const BindingFlags BF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            _tMapMountainCtrl = FindCoreType(coreAsm, "MapMountainGrassPostProcessController");
            if (_tMapMountainCtrl == null)
                return;

            _mMapTryReadConfiguredRadius = _tMapMountainCtrl.GetMethod("TryReadConfiguredRadius", BF);
            _mMapRemoveVolcanoes = _tMapMountainCtrl.GetMethod("RemoveVolcanoEntitiesInCircle", BF);
            _mMapFillZombies = _tMapMountainCtrl.GetMethod("FillZombiesInClearedCells", BF);

            MethodInfo mOnLoad = AccessTools.Method(_tMapMountainCtrl, "OnLoadLevel", new[] { typeof(DXLevel) });
            if (mOnLoad != null)
            {
                _coreHarmony.Patch(
                    mOnLoad,
                    prefix: new HarmonyMethod(typeof(OneSixTwoZeroZeroCoreInterop), nameof(MapMountainOnLoadPrefix)));
            }
        }

        public static bool MapMountainOnLoadPrefix(DXLevel __0)
        {
            if (__0 == null || !OneSixTwoZeroZeroManager.IsMultiFactionActive)
                return true;

            try
            {
                if (GameBridge.GetGameStateProperty("LoadingSaveGame") is bool loadingSave && loadingSave)
                    return false;

                if (!GameBridge.TryGetGeneratedLevelContext(
                        __0,
                        out object mapDrawer,
                        out List<DXEntity> extraEntities,
                        out var layerTerrain,
                        out var layerObjects,
                        out int nCells,
                        out _))
                {
                    return false;
                }
                if (layerTerrain == null || layerObjects == null || nCells <= 16)
                    return false;

                int configuredRadius = 0;
                if (_mMapTryReadConfiguredRadius != null)
                {
                    object[] args = { GameBridge.CurrentLevelState, __0.Extension, 0 };
                    bool ok = _mMapTryReadConfiguredRadius.Invoke(null, args) is bool b && b;
                    if (!ok) return false;
                    configuredRadius = Convert.ToInt32(args[2]);
                }
                else
                {
                    return false;
                }
                if (configuredRadius <= 0)
                    return false;

                var ccs = CollectAllStarterCommandCenters(__0, extraEntities);
                if (ccs.Count == 0)
                    return false;

                var playable = __0.PlayableArea;
                var spawnMode = FactionOwnershipTracker.IsInitialized
                    ? FactionOwnershipTracker.ActiveSpawnMode
                    : CoopSessionManager.SpawnMode;
                int baseRadius = spawnMode == MultiFactionSpawnMode.Clustered
                    ? Math.Min(13, configuredRadius)
                    : Math.Min(10, configuredRadius);
                const float outerBorderProtectMargin = 45f;
                const int perBaseMaxClearedCap = 140;

                var allCleared = new HashSet<System.Drawing.Point>();
                int centerCoord = nCells / 2;

                for (int i = 0; i < ccs.Count; i++)
                {
                    System.Drawing.Point ccCell = ccs[i].Cell;
                    System.Drawing.Point clearCenter = ccCell;
                    if (spawnMode == MultiFactionSpawnMode.Separated)
                    {
                        double dxCenter = centerCoord - ccCell.X;
                        double dyCenter = centerCoord - ccCell.Y;
                        double len = Math.Sqrt(dxCenter * dxCenter + dyCenter * dyCenter);
                        if (len > 1e-3)
                        {
                            clearCenter = new System.Drawing.Point(
                                ccCell.X + (int)Math.Round((dxCenter / len) * 3.5),
                                ccCell.Y + (int)Math.Round((dyCenter / len) * 3.5));
                        }
                    }

                    int clearedThisBase = ClearMountainsProtectedAscending(
                        layerTerrain,
                        layerObjects,
                        playable,
                        nCells,
                        clearCenter,
                        baseRadius,
                        outerBorderProtectMargin,
                        perBaseMaxClearedCap,
                        allCleared);

                    if (_mMapRemoveVolcanoes != null)
                    {
                        try
                        {
                            int rSq = baseRadius * baseRadius;
                            _mMapRemoveVolcanoes.Invoke(null, new object[] { extraEntities, clearCenter, rSq });
                            _mMapRemoveVolcanoes.Invoke(null, new object[] { __0.Entities, clearCenter, rSq });
                        }
                        catch { }
                    }

                    ModLogger.Info($"[16200Terrain] BaseCC=({ccCell.X},{ccCell.Y}) shiftCenter=({clearCenter.X},{clearCenter.Y}) R={baseRadius} (mode={spawnMode}, clearedMtn={clearedThisBase}).");
                }

                if (_mMapFillZombies != null && allCleared.Count > 0 && mapDrawer != null)
                {
                    // Remove any cleared cell closer than 28 cells to ANY player CC before invoking fill.
                    var filteredFill = new HashSet<System.Drawing.Point>();
                    foreach (var pt in allCleared)
                    {
                        double minD = double.MaxValue;
                        for (int i = 0; i < ccs.Count; i++)
                        {
                            double ddx = pt.X - ccs[i].Cell.X;
                            double ddy = pt.Y - ccs[i].Cell.Y;
                            double d = Math.Sqrt(ddx * ddx + ddy * ddy);
                            if (d < minD) minD = d;
                        }
                        if (minD >= 28.0)
                            filteredFill.Add(pt);
                    }
                    if (filteredFill.Count > 0)
                    {
                        try { _mMapFillZombies.Invoke(null, new object[] { mapDrawer, filteredFill, ccs[0].Cell }); }
                        catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[16200Interop] Protected MultiBase mountain clearing failed: {ex.Message}");
            }

            return false;
        }

        private static List<DXEntity> CollectAllStarterCommandCenters(DXLevel level, IList extraEntities)
        {
            var list = new List<DXEntity>(4);
            var seen = new HashSet<ulong>();

            void Scan(IEnumerable src)
            {
                if (src == null) return;
                foreach (object item in src)
                {
                    if (item is DXEntity e && !e.Disposed && GameBridge.IsCommandCenter(e) && seen.Add(e.ID))
                        list.Add(e);
                }
            }

            Scan(level?.Entities);
            Scan(extraEntities);
            list.Sort((a, b) => a.ID.CompareTo(b.ID));
            return list;
        }

        private static int ClearMountainsProtectedAscending(
            DXGridLayerEnum<ZX.ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZX.ZXMapLayerObjectType> layerObjects,
            System.Drawing.RectangleF playable,
            int nCells,
            System.Drawing.Point center,
            int radius,
            float outerBorderProtectMargin,
            int maxClearedCap,
            HashSet<System.Drawing.Point> clearedAccum)
        {
            var candidates = new List<(int DistSq, int X, int Y)>(radius * radius * 3);
            int rSq = radius * radius;
            int minX = Math.Max(4, center.X - radius);
            int maxX = Math.Min(nCells - 5, center.X + radius);
            int minY = Math.Max(4, center.Y - radius);
            int maxY = Math.Min(nCells - 5, center.Y + radius);

            for (int x = minX; x <= maxX; x++)
            {
                int dx = x - center.X;
                for (int y = minY; y <= maxY; y++)
                {
                    int dy = y - center.Y;
                    int d2 = dx * dx + dy * dy;
                    if (d2 > rSq) continue;
                    if (!MultiBaseMapGenerator.IsWithinSafePlayable(x, y, playable, nCells, outerBorderProtectMargin))
                        continue;
                    if (layerObjects[x, y] == ZX.ZXMapLayerObjectType.Mountain)
                        candidates.Add((d2, x, y));
                }
            }

            candidates.Sort((a, b) =>
            {
                int cmp = a.DistSq.CompareTo(b.DistSq);
                if (cmp != 0) return cmp;
                cmp = a.X.CompareTo(b.X);
                return cmp != 0 ? cmp : a.Y.CompareTo(b.Y);
            });

            int cleared = 0;
            for (int i = 0; i < candidates.Count && cleared < maxClearedCap; i++)
            {
                int x = candidates[i].X;
                int y = candidates[i].Y;
                if (layerObjects[x, y] != ZX.ZXMapLayerObjectType.Mountain)
                    continue;
                layerObjects[x, y] = ZX.ZXMapLayerObjectType.None;
                layerTerrain[x, y] = ZX.ZXMapLayerTerrainType.Grass;
                clearedAccum.Add(new System.Drawing.Point(x, y));
                cleared++;
            }
            return cleared;
        }

        public static void UnitSpawnPrefix(object __2, out bool __state)
        {
            __state = false;
            if (!LockstepClock.IsDeterministicModeActive)
                return;

            ulong ccId = (__2 as DXEntity)?.ID ?? 1UL;
            LockstepClock.PushSpawnerGuidScopeByEntity(ccId);
            LockstepClock.PushRngScope(ccId, LockstepClock.RngDomainTag.EntityUpdate);
            __state = true;
        }

        public static void UnitSpawnFinalizer(bool __state)
        {
            if (__state)
            {
                LockstepClock.PopRngScope();
                LockstepClock.PopSpawnerGuidScope();
            }
        }

        public static void BurstActivatedPostfix(bool __result)
        {
            if (__result && OneSixTwoZeroZeroManager.IsActive)
                SaveBurstStatesToScriptVariables();
        }

        public static void BurstOnShowScenePostfix()
        {
            if (OneSixTwoZeroZeroManager.IsActive || LockstepClock.IsDeterministicModeActive)
                RestoreBurstStatesFromScriptVariables();
        }

        public static object TryGetOrCreateBurstSkillCommand()
        {
            EnsurePatched();
            if (_mGetOrCreateBurstCmd == null)
                return null;
            try { return _mGetOrCreateBurstCmd.Invoke(null, null); }
            catch { return null; }
        }

        public static void SaveBurstStatesToScriptVariables()
        {
            try
            {
                var vars = GameBridge.GetLevelScriptVariables();
                if (vars == null || _fBurstStatesByHeroId == null)
                    return;

                var dict = _fBurstStatesByHeroId.GetValue(null) as IDictionary;
                if (dict == null || dict.Count == 0)
                {
                    if (vars.Contains(BurstStateScriptVarKey))
                        vars.Remove(BurstStateScriptVarKey);
                    return;
                }

                var rows = new List<(ulong Id, string Line)>(dict.Count);
                foreach (DictionaryEntry de in dict)
                {
                    if (de.Value == null) continue;
                    ulong id = Convert.ToUInt64(de.Key);
                    int exp = Convert.ToInt32(_fBurstExpireGameTime?.GetValue(de.Value) ?? 0);
                    int cd = Convert.ToInt32(_fBurstCooldownExpireGameTime?.GetValue(de.Value) ?? 0);
                    float dmg = Convert.ToSingle(_fBurstDamageFactor?.GetValue(de.Value) ?? 1.5f);
                    float spd = Convert.ToSingle(_fBurstAttackSpeedFactor?.GetValue(de.Value) ?? 1.5f);
                    float aoe = Convert.ToSingle(_fBurstAoeRangeBonus?.GetValue(de.Value) ?? 0f);
                    string line = string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}:{1}:{2}:{3:R}:{4:R}:{5:R}",
                        id, exp, cd, dmg, spd, aoe);
                    rows.Add((id, line));
                }

                if (rows.Count == 0)
                {
                    if (vars.Contains(BurstStateScriptVarKey))
                        vars.Remove(BurstStateScriptVarKey);
                    return;
                }

                rows.Sort((a, b) => a.Id.CompareTo(b.Id));
                var sb = new StringBuilder(rows.Count * 40);
                for (int i = 0; i < rows.Count; i++)
                {
                    if (i > 0) sb.Append(';');
                    sb.Append(rows[i].Line);
                }
                vars[BurstStateScriptVarKey] = sb.ToString();
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[16200Interop] SaveBurstStatesToScriptVariables failed: {ex.Message}");
            }
        }

        public static void RestoreBurstStatesFromScriptVariables()
        {
            try
            {
                EnsurePatched();
                var vars = GameBridge.GetLevelScriptVariables();
                if (vars == null || _fBurstStatesByHeroId == null || _tBurstState == null)
                    return;

                var dict = _fBurstStatesByHeroId.GetValue(null) as IDictionary;
                if (dict == null)
                    return;

                if (!vars.Contains(BurstStateScriptVarKey) || !(vars[BurstStateScriptVarKey] is string raw) || string.IsNullOrEmpty(raw))
                {
                    dict.Clear();
                    return;
                }

                dict.Clear();
                string[] parts = raw.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++)
                {
                    string[] cols = parts[i].Split(':');
                    if (cols.Length < 6) continue;
                    if (!ulong.TryParse(cols[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong heroId)) continue;
                    if (!int.TryParse(cols[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int exp)) continue;
                    if (!int.TryParse(cols[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cd)) continue;
                    if (!float.TryParse(cols[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float dmg)) dmg = 1.5f;
                    if (!float.TryParse(cols[4], NumberStyles.Float, CultureInfo.InvariantCulture, out float spd)) spd = 1.5f;
                    if (!float.TryParse(cols[5], NumberStyles.Float, CultureInfo.InvariantCulture, out float aoe)) aoe = 0f;

                    object state = Activator.CreateInstance(_tBurstState, nonPublic: true);
                    _fBurstDamageFactor?.SetValue(state, dmg);
                    _fBurstAttackSpeedFactor?.SetValue(state, spd);
                    _fBurstAoeRangeBonus?.SetValue(state, aoe);
                    _fBurstLastRefreshTime?.SetValue(state, int.MinValue);
                    _fBurstExpireGameTime?.SetValue(state, exp);
                    _fBurstCooldownExpireGameTime?.SetValue(state, cd);
                    dict[heroId] = state;
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[16200Interop] RestoreBurstStatesFromScriptVariables failed: {ex.Message}");
            }
        }

        private static void PatchStartUnitsController(Assembly coreAsm)
        {
            const BindingFlags BF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            _tStartUnitsCtrl = FindCoreType(coreAsm, "StartUnitsVariableController");
            _tUnitSpawnUtility = FindCoreType(coreAsm, "UnitSpawnUtility");
            _tUnitSpawnRequest = FindCoreType(coreAsm, "UnitSpawnRequest");

            if (_tUnitSpawnUtility != null)
            {
                _mUnitBuildSpawnLayer = _tUnitSpawnUtility.GetMethod("BuildSpawnLayer", BF);
                _mUnitTryResolveTemplate = _tUnitSpawnUtility.GetMethod("TryResolveUnitTemplate", BF);
                _mUnitTrySpawnNearCC = _tUnitSpawnUtility.GetMethod("TrySpawnUnitNearCommandCenter", BF);
            }

            if (_tUnitSpawnRequest != null)
            {
                _pReqUnitType = _tUnitSpawnRequest.GetProperty("UnitType", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _pReqCount = _tUnitSpawnRequest.GetProperty("Count", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }

            if (_tStartUnitsCtrl == null)
                return;

            _fStartSpawnedIds = _tStartUnitsCtrl.GetField("SpawnedUnitIds", BF);
            _mStartRemoveTracked = _tStartUnitsCtrl.GetMethod("RemoveTrackedPlayerArmyUnits", BF);
            _mStartReadRequests = _tStartUnitsCtrl.GetMethod("ReadUnitSpawnRequests", BF);
            _mStartSpawnUnits = _tStartUnitsCtrl.GetMethod("SpawnUnits", BF);

            MethodInfo mShouldApply = _tStartUnitsCtrl.GetMethod("ShouldApplyCustomStartUnitsOnLevelStart", BF);
            if (mShouldApply != null)
            {
                _coreHarmony.Patch(
                    mShouldApply,
                    prefix: new HarmonyMethod(typeof(OneSixTwoZeroZeroCoreInterop), nameof(StartUnitsShouldApplyPrefix)));
            }

            MethodInfo mApply = _tStartUnitsCtrl.GetMethod("ApplyCustomStartUnits", BF);
            if (mApply != null)
            {
                _coreHarmony.Patch(
                    mApply,
                    prefix: new HarmonyMethod(typeof(OneSixTwoZeroZeroCoreInterop), nameof(StartUnitsApplyPrefix)),
                    postfix: new HarmonyMethod(typeof(OneSixTwoZeroZeroCoreInterop), nameof(StartUnitsApplyPostfix)));
            }
        }

        private static void PatchHeroRespawnController(Assembly coreAsm)
        {
            const BindingFlags BF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            _tRespawnCtrl = FindCoreType(coreAsm, "HeroRespawnController");
            if (_tRespawnCtrl == null)
                return;

            _mRespawnIsSupportedHeroType = _tRespawnCtrl.GetMethod("IsSupportedHeroType", BF);
            _mRespawnTryReadDelayHours = _tRespawnCtrl.GetMethod("TryReadRespawnDelayHours", BF);
            _mRespawnEnsureVisualScale = _tRespawnCtrl.GetMethod("EnsureHeroVisualScale", BF);
            _mRespawnEnsureSelectorScale = _tRespawnCtrl.GetMethod("EnsureHeroSelectorScale", BF);
            _mRespawnEnsureMiniMapMarker = _tRespawnCtrl.GetMethod("EnsureHeroMiniMapMarker", BF);
            _mRespawnGetVisualScaleFactor = _tRespawnCtrl.GetMethod("GetHeroVisualScaleFactor", BF);
            _mRespawnNotifyRespawn = _tRespawnCtrl.GetMethod("NotifyHeroRespawn", BF);
            _mRespawnPlayVoice = _tRespawnCtrl.GetMethod("PlayHeroRespawnVoice", BF);
            _mRespawnReadHeroScale = _tRespawnCtrl.GetMethod("ReadHeroScaleFactor", BF);
            _mRespawnReadSelectorScale = _tRespawnCtrl.GetMethod("ReadHeroSelectorScaleFactor", BF);
            _mRespawnReadSelectorOffsetPixels = _tRespawnCtrl.GetMethod("ReadHeroSelectorOffsetPixels", BF);
            _mRespawnReadSelectorOffsetXPixels = _tRespawnCtrl.GetMethod("ReadHeroSelectorOffsetXPixels", BF);
            _mRespawnReadShotSizeFactor = _tRespawnCtrl.GetMethod("ReadHeroShotEffectSizeFactor", BF);
            _mRespawnReadShotOffsetFactor = _tRespawnCtrl.GetMethod("ReadHeroShotEffectOffsetFactor", BF);
            _fRespawnSelectorOffsetXPixels = _tRespawnCtrl.GetField("_heroSelectorOffsetXPixels", BF);
            _fRespawnSelectorOffsetPixels = _tRespawnCtrl.GetField("_heroSelectorOffsetPixels", BF);
            _fRespawnShotEffectSizeFactor = _tRespawnCtrl.GetField("_heroShotEffectSizeFactor", BF);
            _fRespawnShotEffectOffsetFactor = _tRespawnCtrl.GetField("_heroShotEffectOffsetFactor", BF);

            MethodInfo mShow = _tRespawnCtrl.GetMethod("OnShowScene", BF);
            if (mShow != null)
                _coreHarmony.Patch(mShow, postfix: new HarmonyMethod(typeof(OneSixTwoZeroZeroCoreInterop), nameof(HeroRespawnOnShowScenePostfix)));

            MethodInfo mDeath = _tRespawnCtrl.GetMethod("OnHeroDeath", BF);
            if (mDeath != null)
                _coreHarmony.Patch(mDeath, prefix: new HarmonyMethod(typeof(OneSixTwoZeroZeroCoreInterop), nameof(HeroRespawnOnHeroDeathPrefix)));

            MethodInfo mUpdate = _tRespawnCtrl.GetMethod("OnGameUpdate", BF);
            if (mUpdate != null)
                _coreHarmony.Patch(mUpdate, prefix: new HarmonyMethod(typeof(OneSixTwoZeroZeroCoreInterop), nameof(HeroRespawnOnGameUpdatePrefix)));

            MethodInfo mPending = _tRespawnCtrl.GetMethod("TryGetPendingRespawnDisplayInfo", BF);
            if (mPending != null)
                _coreHarmony.Patch(mPending, prefix: new HarmonyMethod(typeof(OneSixTwoZeroZeroCoreInterop), nameof(HeroRespawnTryGetPendingInfoPrefix)));
        }

        private static void PatchHeroLevelController(Assembly coreAsm)
        {
            const BindingFlags BF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            _tLevelCtrl = FindCoreType(coreAsm, "HeroLevelController");
            if (_tLevelCtrl == null)
                return;

            _fLevelResolvedThresholds = _tLevelCtrl.GetField("ResolvedThresholds", BF);
            _mLevelReadMax = _tLevelCtrl.GetMethod("ReadMaxLevel", BF);
            _mLevelReadFallback = _tLevelCtrl.GetMethod("ReadFallbackExperience", BF);
            _mLevelBuildThresholds = _tLevelCtrl.GetMethod("BuildExperienceThresholds", BF);
            _mLevelShowLevelUpNotif = _tLevelCtrl.GetMethod("ShowHeroLevelUpNotification", BF);
            _mLevelPlayLevelUpSound = _tLevelCtrl.GetMethod("PlayHeroLevelUpSound", BF);

            MethodInfo mShow = _tLevelCtrl.GetMethod("OnShowScene", BF);
            if (mShow != null)
                _coreHarmony.Patch(mShow, postfix: new HarmonyMethod(typeof(OneSixTwoZeroZeroCoreInterop), nameof(HeroLevelOnShowScenePostfix)));

            MethodInfo mDeath = _tLevelCtrl.GetMethod("OnHeroDeath", BF);
            if (mDeath != null)
                _coreHarmony.Patch(mDeath, prefix: new HarmonyMethod(typeof(OneSixTwoZeroZeroCoreInterop), nameof(HeroLevelOnHeroDeathPrefix)));

            MethodInfo mUpdate = _tLevelCtrl.GetMethod("OnGameUpdate", BF);
            if (mUpdate != null)
                _coreHarmony.Patch(mUpdate, prefix: new HarmonyMethod(typeof(OneSixTwoZeroZeroCoreInterop), nameof(HeroLevelOnGameUpdatePrefix)));
        }

        public static bool StartUnitsShouldApplyPrefix(ref bool __result)
        {
            if (!OneSixTwoZeroZeroManager.IsActive)
                return true;

            var vars = GameBridge.GetCurrentLevelScriptVariables();
            if (vars != null
                && vars.TryGetValue(OneSixTwoZeroZeroManager.StartUnitsAppliedScriptVarKey, out object appliedObj)
                && appliedObj is bool applied && applied)
            {
                __result = false;
                return false;
            }

            if (GameBridge.GetLevelGameTimeInt() > 30000)
            {
                __result = false;
                return false;
            }

            DXLevel lvl = DXLevel.Current;
            if (lvl != null && CollectLivingPlayerHeroesSorted(lvl).Count > 0)
            {
                __result = false;
                return false;
            }

            __result = true;
            return false;
        }

        public static void StartUnitsApplyPostfix()
        {
            if (!OneSixTwoZeroZeroManager.IsActive)
                return;
            var vars = GameBridge.GetCurrentLevelScriptVariables();
            if (vars != null)
                vars[OneSixTwoZeroZeroManager.StartUnitsAppliedScriptVarKey] = true;
        }

        public static bool StartUnitsApplyPrefix(DXLevel __0, object __1, object __2)
        {
            if (!OneSixTwoZeroZeroManager.IsMultiFactionActive)
                return true;
            if (__0 == null || __1 == null || __2 == null)
                return false;
            if (_mStartReadRequests == null || _mStartSpawnUnits == null || _mUnitBuildSpawnLayer == null || _tUnitSpawnRequest == null)
                return true;

            try
            {
                _mStartRemoveTracked?.Invoke(null, new object[] { __0 });
                var rawReqs = _mStartReadRequests.Invoke(null, new object[] { __1, __2 }) as IList;
                var nonHeroReqs = new List<object>();
                string defaultHero = null;

                if (rawReqs != null)
                {
                    for (int i = 0; i < rawReqs.Count; i++)
                    {
                        object req = rawReqs[i];
                        if (req == null) continue;
                        string ut = _pReqUnitType?.GetValue(req, null) as string;
                        string normHero = OneSixTwoZeroZeroManager.NormalizeSupportedHeroType(ut);
                        if (normHero != null)
                        {
                            int cnt = Convert.ToInt32(_pReqCount?.GetValue(req, null) ?? 0);
                            if (defaultHero == null && cnt > 0)
                                defaultHero = normHero;
                        }
                        else
                        {
                            nonHeroReqs.Add(req);
                        }
                    }
                }
                if (defaultHero == null)
                    defaultHero = "HA";

                var aliveSlots = Patches.MultiWaveSwarmContext.CollectAlivePlayerSlots(out _);
                var spawnedSet = _fStartSpawnedIds?.GetValue(null) as HashSet<ulong>;
                var prevIds = spawnedSet != null ? new HashSet<ulong>(spawnedSet) : new HashSet<ulong>();
                Type listReqType = typeof(List<>).MakeGenericType(_tUnitSpawnRequest);
                int totalSpawned = 0;

                for (int s = 0; s < aliveSlots.Count; s++)
                {
                    byte pid = aliveSlots[s];
                    DXEntity cc = FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(pid);
                    if (cc == null || cc.Disposed) continue;

                    string heroType = OneSixTwoZeroZeroManager.GetPlayerHeroType(pid) ?? defaultHero;
                    OneSixTwoZeroZeroManager.SetPlayerHeroChoice(pid, heroType);

                    var perPlayerReqs = (IList)Activator.CreateInstance(listReqType);
                    for (int r = 0; r < nonHeroReqs.Count; r++)
                        perPlayerReqs.Add(nonHeroReqs[r]);

                    object heroReq = Activator.CreateInstance(_tUnitSpawnRequest);
                    _pReqUnitType?.SetValue(heroReq, heroType, null);
                    _pReqCount?.SetValue(heroReq, 1, null);
                    perPlayerReqs.Add(heroReq);

                    CustomLevelRuntimeManager.ExecuteForTargetFaction(pid, () =>
                    {
                        ulong scopeId = 0x3136324800000000UL | pid;
                        LockstepClock.PushRngScope(scopeId, LockstepClock.RngDomainTag.EntityUpdate);
                        LockstepClock.PushSpawnerGuidBucket(scopeId);
                        LockstepClock.EnterSyncedGuidGrant();
                        try
                        {
                            object spawnLayer = _mUnitBuildSpawnLayer.Invoke(null, new object[] { __0, __2, cc });
                            if (spawnLayer != null)
                            {
                                object spawnedCnt = _mStartSpawnUnits.Invoke(null, new object[] { __0, spawnLayer, cc, perPlayerReqs });
                                if (spawnedCnt != null) totalSpawned += Convert.ToInt32(spawnedCnt);
                            }
                        }
                        finally
                        {
                            LockstepClock.ExitSyncedGuidGrant();
                            LockstepClock.PopSpawnerGuidScope();
                            LockstepClock.PopRngScope();
                        }
                    });

                    if (spawnedSet != null)
                    {
                        foreach (ulong nid in spawnedSet)
                        {
                            if (!prevIds.Add(nid)) continue;
                            FactionOwnershipTracker.SetOwner(nid, pid);
                            DXEntity ent = DXGame.Current?.GetEntityByID(nid);
                            if (ent != null && GameBridge.IsHeroEntity(ent))
                                OneSixTwoZeroZeroManager.SetPlayerHeroEntity(pid, nid, ent.GetType().Name);
                        }
                    }
                }

                OneSixTwoZeroZeroManager.SaveMultiHeroStatesToScriptVariables();
                var varsDone = GameBridge.GetCurrentLevelScriptVariables();
                if (varsDone != null)
                    varsDone[OneSixTwoZeroZeroManager.StartUnitsAppliedScriptVarKey] = true;
                GameBridge.MarkLevelSelectionChanged();
                ModLogger.Info($"[16200Interop] MultiFaction custom start units + per-player heroes applied. Spawned={totalSpawned}, AliveSlots={aliveSlots.Count}.");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[16200Interop] StartUnitsApplyPrefix failed: {ex.Message}");
            }
            return false;
        }

        public static void HeroRespawnOnShowScenePostfix()
        {
            if (OneSixTwoZeroZeroManager.IsMultiFactionActive)
                OneSixTwoZeroZeroManager.RestoreMultiHeroStatesFromScriptVariables();
        }

        public static bool HeroRespawnOnHeroDeathPrefix(DXEntity __0)
        {
            if (!OneSixTwoZeroZeroManager.IsMultiFactionActive)
                return true;

            try
            {
                if (__0 == null || !GameBridge.IsPlayerEntity(__0))
                    return false;
                string heroType = __0.GetType().Name;
                if (_mRespawnIsSupportedHeroType == null
                    || !(_mRespawnIsSupportedHeroType.Invoke(null, new object[] { heroType }) is bool sup && sup))
                {
                    return false;
                }

                object ls = GameBridge.CurrentLevelState;
                object ext = GameBridge.GetCurrentLevelExtension();
                if (ls == null || _mRespawnTryReadDelayHours == null)
                    return false;

                object[] delayArgs = { ls, ext, 0 };
                if (!(_mRespawnTryReadDelayHours.Invoke(null, delayArgs) is bool ok && ok))
                    return false;

                int respawnHours = Math.Max(0, Convert.ToInt32(delayArgs[2]));
                int dueTimeMs = GameBridge.GetLevelGameTimeInt() + respawnHours * 2500;
                int finalExp = GameBridge.GetHumanExperience(__0);
                byte pid = OneSixTwoZeroZeroManager.ResolveHeroOwnerSlot(__0);

                OneSixTwoZeroZeroManager.RecordMultiHeroDeath(pid, heroType, finalExp, dueTimeMs);
                OneSixTwoZeroZeroManager.SaveMultiHeroStatesToScriptVariables();

                var vars = GameBridge.GetCurrentLevelScriptVariables();
                if (vars != null)
                    vars["HeroDead"] = false;

                ModLogger.Info($"[16200Interop] MultiFaction hero death: P{pid} Type={heroType}, Exp={finalExp}, RespawnInHours={respawnHours}, DueGameTime={dueTimeMs}.");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[16200Interop] HeroRespawnOnHeroDeathPrefix failed: {ex.Message}");
            }
            return false;
        }

        public static bool HeroRespawnTryGetPendingInfoPrefix(ref string __0, ref int __1, ref bool __result)
        {
            if (!OneSixTwoZeroZeroManager.IsMultiFactionActive)
                return true;

            byte localPid = Patches.CommandInterceptor.LocalPlayerId;
            if (localPid < 1 || localPid > 3) localPid = 1;
            __result = OneSixTwoZeroZeroManager.TryGetLocalHeroRespawnCountdown(
                localPid,
                GameBridge.GetLevelGameTimeInt(),
                out __0,
                out __1);
            return false;
        }

        public static bool HeroRespawnOnGameUpdatePrefix(object __0)
        {
            if (!OneSixTwoZeroZeroManager.IsMultiFactionActive)
                return true;

            DXLevel level = DXLevel.Current;
            object ls = GameBridge.CurrentLevelState;
            object ext = GameBridge.GetCurrentLevelExtension();
            if (level == null || ls == null || ext == null)
                return false;

            try
            {
                float heroScale = _mRespawnReadHeroScale != null
                    ? Convert.ToSingle(_mRespawnReadHeroScale.Invoke(null, new object[] { ls, ext }))
                    : 1f;
                float selectorScale = _mRespawnReadSelectorScale != null
                    ? Convert.ToSingle(_mRespawnReadSelectorScale.Invoke(null, new object[] { ls, ext }))
                    : 1f;

                if (_fRespawnSelectorOffsetXPixels != null && _mRespawnReadSelectorOffsetXPixels != null)
                    _fRespawnSelectorOffsetXPixels.SetValue(null, _mRespawnReadSelectorOffsetXPixels.Invoke(null, new object[] { ls, ext }));
                if (_fRespawnSelectorOffsetPixels != null && _mRespawnReadSelectorOffsetPixels != null)
                    _fRespawnSelectorOffsetPixels.SetValue(null, _mRespawnReadSelectorOffsetPixels.Invoke(null, new object[] { ls, ext }));
                if (_fRespawnShotEffectSizeFactor != null && _mRespawnReadShotSizeFactor != null)
                    _fRespawnShotEffectSizeFactor.SetValue(null, _mRespawnReadShotSizeFactor.Invoke(null, new object[] { ls, ext }));
                if (_fRespawnShotEffectOffsetFactor != null && _mRespawnReadShotOffsetFactor != null)
                    _fRespawnShotEffectOffsetFactor.SetValue(null, _mRespawnReadShotOffsetFactor.Invoke(null, new object[] { ls, ext }));

                if (!OneSixTwoZeroZeroManager.HasAnyMultiHeroStateData())
                    OneSixTwoZeroZeroManager.RestoreMultiHeroStatesFromScriptVariables();

                var livingHeroes = CollectLivingPlayerHeroesSorted(level);
                bool anyChanged = false;
                for (int i = 0; i < livingHeroes.Count; i++)
                {
                    DXEntity hero = livingHeroes[i];
                    _mRespawnEnsureVisualScale?.Invoke(null, new object[] { hero, heroScale });
                    float curVisScale = _mRespawnGetVisualScaleFactor != null
                        ? Convert.ToSingle(_mRespawnGetVisualScaleFactor.Invoke(null, new object[] { hero }))
                        : 1f;
                    _mRespawnEnsureSelectorScale?.Invoke(null, new object[] { hero, curVisScale, selectorScale });
                    _mRespawnEnsureMiniMapMarker?.Invoke(null, new object[] { hero });

                    byte pid = OneSixTwoZeroZeroManager.ResolveHeroOwnerSlot(hero);
                    var before = OneSixTwoZeroZeroManager.GetMultiHeroSlotCopy(pid);
                    if (before != null && (before.HeroEntityId != hero.ID || before.RespawnPending))
                    {
                        OneSixTwoZeroZeroManager.SetPlayerHeroEntity(pid, hero.ID, hero.GetType().Name);
                        anyChanged = true;
                    }
                }

                int nowMs = GameBridge.GetLevelGameTimeInt();
                for (byte pid = 1; pid <= 3; pid++)
                {
                    var slot = OneSixTwoZeroZeroManager.GetMultiHeroSlotCopy(pid);
                    if (slot == null || !slot.RespawnPending || slot.HeroEntityId != 0UL)
                        continue;
                    if (FactionOwnershipTracker.IsExiled(pid))
                        continue;
                    if (nowMs < slot.RespawnDueGameTime)
                        continue;

                    DXEntity cc = FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(pid);
                    if (cc == null || cc.Disposed)
                        continue;
                    if (_mUnitTryResolveTemplate == null || _mUnitBuildSpawnLayer == null || _mUnitTrySpawnNearCC == null)
                        continue;

                    string respawnType = slot.RespawnHeroType ?? slot.HeroType ?? "HA";
                    object[] resolveArgs = { respawnType, null };
                    if (!(_mUnitTryResolveTemplate.Invoke(null, resolveArgs) is bool resolved && resolved) || resolveArgs[1] == null)
                        continue;

                    DXEntity respawned = null;
                    CustomLevelRuntimeManager.ExecuteForTargetFaction(pid, () =>
                    {
                        ulong scopeId = 0x3136325200000000UL | pid;
                        LockstepClock.PushRngScope(scopeId, LockstepClock.RngDomainTag.EntityUpdate);
                        LockstepClock.PushSpawnerGuidBucket(scopeId);
                        LockstepClock.EnterSyncedGuidGrant();
                        try
                        {
                            object spawnLayer = _mUnitBuildSpawnLayer.Invoke(null, new object[] { level, ext, cc });
                            if (spawnLayer != null)
                            {
                                object[] spawnArgs = { level, spawnLayer, cc, resolveArgs[1], null };
                                if (_mUnitTrySpawnNearCC.Invoke(null, spawnArgs) is bool spawnedOk && spawnedOk)
                                    respawned = spawnArgs[4] as DXEntity;
                            }
                        }
                        finally
                        {
                            LockstepClock.ExitSyncedGuidGrant();
                            LockstepClock.PopSpawnerGuidScope();
                            LockstepClock.PopRngScope();
                        }
                    });

                    if (respawned != null)
                    {
                        FactionOwnershipTracker.SetOwner(respawned.ID, pid);
                        if (slot.Experience > 0)
                            GameBridge.SetHumanExperienceDirect(respawned, slot.Experience);
                        OneSixTwoZeroZeroManager.SetPlayerHeroEntity(pid, respawned.ID, respawned.GetType().Name);

                        _mRespawnEnsureVisualScale?.Invoke(null, new object[] { respawned, heroScale });
                        float rVisScale = _mRespawnGetVisualScaleFactor != null
                            ? Convert.ToSingle(_mRespawnGetVisualScaleFactor.Invoke(null, new object[] { respawned }))
                            : 1f;
                        _mRespawnEnsureSelectorScale?.Invoke(null, new object[] { respawned, rVisScale, selectorScale });
                        _mRespawnEnsureMiniMapMarker?.Invoke(null, new object[] { respawned });
                        _mRespawnNotifyRespawn?.Invoke(null, new object[] { __0, respawned });
                        _mRespawnPlayVoice?.Invoke(null, new object[] { respawned });
                        GameBridge.MarkLevelSelectionChanged();
                        anyChanged = true;
                        ModLogger.Info($"[16200Interop] MultiFaction hero respawned: P{pid} Type={respawned.GetType().Name}, EntityId={respawned.ID}, PreservedExp={slot.Experience}.");
                    }
                }

                var vars = GameBridge.GetCurrentLevelScriptVariables();
                if (vars != null)
                    vars["HeroDead"] = false;
                if (anyChanged)
                    OneSixTwoZeroZeroManager.SaveMultiHeroStatesToScriptVariables();
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[16200Interop] HeroRespawnOnGameUpdatePrefix failed: {ex.Message}");
            }
            return false;
        }

        public static void HeroLevelOnShowScenePostfix()
        {
            if (OneSixTwoZeroZeroManager.IsMultiFactionActive)
                OneSixTwoZeroZeroManager.RestoreMultiHeroStatesFromScriptVariables();
        }

        public static bool HeroLevelOnHeroDeathPrefix(DXEntity __0)
        {
            if (!OneSixTwoZeroZeroManager.IsMultiFactionActive)
                return true;

            try
            {
                if (__0 != null && GameBridge.IsPlayerEntity(__0))
                {
                    byte pid = OneSixTwoZeroZeroManager.ResolveHeroOwnerSlot(__0);
                    int exp = GameBridge.GetHumanExperience(__0);
                    if (_mLevelReadMax != null && _mLevelReadFallback != null && _mLevelBuildThresholds != null && _fLevelResolvedThresholds != null)
                    {
                        object ls = GameBridge.CurrentLevelState;
                        object ext = GameBridge.GetCurrentLevelExtension();
                        if (ls != null && ext != null)
                        {
                            int maxLvl = Convert.ToInt32(_mLevelReadMax.Invoke(null, new object[] { ls, ext }));
                            int fallback = Convert.ToInt32(_mLevelReadFallback.Invoke(null, new object[] { ls, ext }));
                            if (_fLevelResolvedThresholds.GetValue(null) is List<int> thresholds)
                            {
                                _mLevelBuildThresholds.Invoke(null, new object[] { ls, ext, maxLvl, fallback, thresholds });
                                OneSixTwoZeroZeroManager.UpdateMultiHeroExperienceAndLevel(pid, exp, thresholds, out _, out _, out _);
                            }
                        }
                    }
                    OneSixTwoZeroZeroManager.SaveMultiHeroStatesToScriptVariables();
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[16200Interop] HeroLevelOnHeroDeathPrefix failed: {ex.Message}");
            }
            return false;
        }

        public static bool HeroLevelOnGameUpdatePrefix()
        {
            if (!OneSixTwoZeroZeroManager.IsMultiFactionActive)
                return true;

            DXLevel level = DXLevel.Current;
            object ls = GameBridge.CurrentLevelState;
            object ext = GameBridge.GetCurrentLevelExtension();
            if (level == null || ls == null || ext == null)
                return false;

            try
            {
                if (_mLevelReadMax == null || _mLevelReadFallback == null || _mLevelBuildThresholds == null || _fLevelResolvedThresholds == null)
                    return true;

                int maxLvl = Convert.ToInt32(_mLevelReadMax.Invoke(null, new object[] { ls, ext }));
                int fallback = Convert.ToInt32(_mLevelReadFallback.Invoke(null, new object[] { ls, ext }));
                var thresholds = _fLevelResolvedThresholds.GetValue(null) as List<int>;
                if (thresholds == null)
                    return true;

                _mLevelBuildThresholds.Invoke(null, new object[] { ls, ext, maxLvl, fallback, thresholds });
                if (!OneSixTwoZeroZeroManager.HasAnyMultiHeroStateData())
                    OneSixTwoZeroZeroManager.RestoreMultiHeroStatesFromScriptVariables();

                var livingHeroes = CollectLivingPlayerHeroesSorted(level);
                bool anyChanged = false;
                for (int i = 0; i < livingHeroes.Count; i++)
                {
                    DXEntity hero = livingHeroes[i];
                    byte pid = OneSixTwoZeroZeroManager.ResolveHeroOwnerSlot(hero);
                    int exp = GameBridge.GetHumanExperience(hero);
                    var before = OneSixTwoZeroZeroManager.GetMultiHeroSlotCopy(pid);
                    OneSixTwoZeroZeroManager.UpdateMultiHeroExperienceAndLevel(
                        pid,
                        exp,
                        thresholds,
                        out int syncedExp,
                        out int newLvl,
                        out bool leveledUp);

                    if (syncedExp != exp)
                        GameBridge.SetHumanExperienceDirect(hero, syncedExp);
                    if (leveledUp)
                    {
                        _mLevelShowLevelUpNotif?.Invoke(null, new object[] { hero, newLvl });
                        _mLevelPlayLevelUpSound?.Invoke(null, null);
                    }
                    if (before == null || before.Experience != syncedExp || before.Level != newLvl)
                        anyChanged = true;
                }

                var vars = GameBridge.GetCurrentLevelScriptVariables();
                if (vars != null)
                {
                    vars["HeroLevel_Max"] = maxLvl;
                    int prevMaxObserved = 0;
                    if (vars.TryGetValue("HeroLevel_Current", out object prevObj) && prevObj != null)
                    {
                        try { prevMaxObserved = Convert.ToInt32(prevObj, CultureInfo.InvariantCulture); }
                        catch { prevMaxObserved = 0; }
                    }
                    vars["HeroLevel_Current"] = Math.Max(prevMaxObserved, OneSixTwoZeroZeroManager.GetMaxObservedMultiHeroLevel());
                }
                if (anyChanged)
                    OneSixTwoZeroZeroManager.SaveMultiHeroStatesToScriptVariables();
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[16200Interop] HeroLevelOnGameUpdatePrefix failed: {ex.Message}");
            }
            return false;
        }

        private static List<DXEntity> CollectLivingPlayerHeroesSorted(DXLevel level)
        {
            var result = new List<DXEntity>(4);
            var ents = level?.Entities;
            if (ents == null) return result;
            for (int i = 0; i < ents.Count; i++)
            {
                DXEntity e = ents[i];
                if (e == null || e.Disposed) continue;
                if (!GameBridge.IsHeroEntity(e) || !GameBridge.IsPlayerEntity(e) || !GameBridge.IsEntityAlive(e))
                    continue;
                result.Add(e);
            }
            result.Sort((a, b) => a.ID.CompareTo(b.ID));
            return result;
        }
    }
}
