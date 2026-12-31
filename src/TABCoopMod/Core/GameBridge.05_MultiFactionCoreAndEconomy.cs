using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABCoopMod.Localization;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;
using ZX.GUI;

namespace TABCoopMod.Core
{
    public static partial class GameBridge
    {
        // ====================================================================
        // Phase 4 M1 Multi-Faction Helpers
        // ====================================================================

        public static bool IsCommandCenter(DXEntity entity)
        {
            return entity != null && TypeCommandCenter != null && TypeCommandCenter.IsInstanceOfType(entity);
        }

        public static bool IsBuildingInfected(DXEntity entity)
        {
            if (entity == null) return false;
            EnsureFastEconomyPerfDelegates();
            var fast = _fastGetBldgInfected;
            if (fast != null) return fast(entity);
            if (_propBuildingInfected == null || TypeBuilding == null || !TypeBuilding.IsInstanceOfType(entity))
                return false;
            try { return (bool)_propBuildingInfected.GetValue(entity); } catch { return false; }
        }

        public static bool IsEntityAlive(DXEntity entity)
        {
            if (entity == null || entity.Disposed) return false;
            var fast = _fastIsEntityAlive;
            if (fast != null) return fast(entity);
            object life = GetLifeObject(entity);
            if (life == null) return true;
            try
            {
                Type t = life.GetType();
                if (!_isAlivePropCache.TryGetValue(t, out PropertyInfo aliveProp))
                {
                    aliveProp = t.GetProperty("IsAlive", BindingFlags.Public | BindingFlags.Instance);
                    _isAlivePropCache[t] = aliveProp;
                }
                return aliveProp == null || (bool)aliveProp.GetValue(life);
            }
            catch { return true; }
        }

        private sealed class AliveCcCacheEntry
        {
            public int Tick;
            public int Gen;
            public DXGame Game;
            public DXEntity[] Items;
        }

        private static int _ccCacheGeneration = 1;
        private static volatile AliveCcCacheEntry _aliveCcCache;

        public static void InvalidateCommandCenterCache()
        {
            System.Threading.Interlocked.Increment(ref _ccCacheGeneration);
        }

        private static bool AreEntitiesUndisposed(DXEntity[] items)
        {
            for (int i = 0; i < items.Length; i++)
            {
                var e = items[i];
                if (e == null || e.Disposed) return false;
            }
            return true;
        }

        public static IReadOnlyList<DXEntity> GetAliveCommandCentersCached()
        {
            var game = DXGame.Current;
            if (game == null) return Array.Empty<DXEntity>();

            int tick = game.IAIterationInt;
            int gen = System.Threading.Volatile.Read(ref _ccCacheGeneration);
            var snap = _aliveCcCache;
            if (!TABCoopMod.Determinism.LockstepClock.LoadingLevel &&
                tick > 0 &&
                snap != null &&
                ReferenceEquals(snap.Game, game) &&
                snap.Gen == gen &&
                snap.Tick == tick &&
                AreEntitiesUndisposed(snap.Items))
            {
                return snap.Items;
            }

            var list = new List<DXEntity>(4);
            CollectCommandCenters(game, aliveOnly: true, list);
            DXEntity[] arr = list.Count > 0 ? list.ToArray() : Array.Empty<DXEntity>();
            _aliveCcCache = new AliveCcCacheEntry
            {
                Tick = tick,
                Gen = gen,
                Game = game,
                Items = arr
            };
            return arr;
        }

        private static void CollectCommandCenters(DXGame game, bool aliveOnly, List<DXEntity> result)
        {
            result.Clear();
            if (game == null) return;

            if (TypeCommandCenter != null)
            {
                foreach (var e in game.EntitiesOfType(TypeCommandCenter))
                {
                    if (e == null || e.Disposed) continue;
                    if (!IsPlayerEntity(e)) continue;
                    if (aliveOnly && (!IsEntityAlive(e) || IsBuildingInfected(e))) continue;
                    result.Add(e);
                }
            }
            else
            {
                var entities = GetEntitiesList(game);
                if (entities != null)
                {
                    for (int i = 0; i < entities.Count; i++)
                    {
                        var e = entities[i];
                        if (e == null || e.Disposed || !IsCommandCenter(e)) continue;
                        if (!IsPlayerEntity(e)) continue;
                        if (aliveOnly && (!IsEntityAlive(e) || IsBuildingInfected(e))) continue;
                        result.Add(e);
                    }
                }
                else if (game.Entities != null)
                {
                    foreach (var e in game.Entities)
                    {
                        if (e == null || e.Disposed || !IsCommandCenter(e)) continue;
                        if (!IsPlayerEntity(e)) continue;
                        if (aliveOnly && (!IsEntityAlive(e) || IsBuildingInfected(e))) continue;
                        result.Add(e);
                    }
                }
            }

            if (result.Count > 1)
            {
                result.Sort((a, b) =>
                {
                    int cx = a.CellX.CompareTo(b.CellX);
                    if (cx != 0) return cx;
                    int cy = a.CellY.CompareTo(b.CellY);
                    if (cy != 0) return cy;
                    return a.ID.CompareTo(b.ID);
                });
            }
        }

        public static List<DXEntity> GetAllCommandCenters(bool aliveOnly = true)
        {
            if (aliveOnly)
                return new List<DXEntity>(GetAliveCommandCentersCached());

            var result = new List<DXEntity>(4);
            var game = DXGame.Current;
            if (game == null) return result;
            CollectCommandCenters(game, aliveOnly: false, result);
            return result;
        }

        /// <summary>
        /// Returns CommandCenters that anchor the TeslaTower energy perimeter.
        /// Under Multi-Faction AllBasesLost, an infected CommandCenter suspends 8-hour base gold/tax
        /// settlement without blacking out the owning player's remaining TeslaTower / building network.
        /// </summary>
        public static IReadOnlyList<DXEntity> GetEnergyAnchorCommandCenters()
        {
            if (!Sync.CoopSessionManager.IsMultiFactionActive
                || Sync.CoopSessionManager.DefeatRule != Sync.MultiFactionDefeatRule.AllBasesLost)
            {
                return GetAliveCommandCentersCached();
            }

            var all = GetAllCommandCenters(aliveOnly: false);
            for (int i = all.Count - 1; i >= 0; i--)
            {
                var cc = all[i];
                if (cc == null || cc.Disposed || !IsEntityAlive(cc))
                    all.RemoveAt(i);
            }
            return all;
        }

        public static DXEntity GetLevelSysCurrentCommandCenter()
        {
            var lvlSys = LevelSystemInstance;
            if (lvlSys == null || _fieldLevelSysCurrentCC == null) return null;
            try { return _fieldLevelSysCurrentCC.GetValue(lvlSys) as DXEntity; } catch { return null; }
        }

        public static void SetLevelSysCurrentCommandCenter(DXEntity cc)
        {
            var lvlSys = LevelSystemInstance;
            if (lvlSys == null || _fieldLevelSysCurrentCC == null) return;
            try { _fieldLevelSysCurrentCC.SetValue(lvlSys, cc); } catch { }
        }

        public static void RefreshLevelStateCommandCenter(DXEntity preferredCc = null)
        {
            var ls = CurrentLevelState;
            if (ls == null) return;
            try
            {
                if (preferredCc == null || preferredCc.Disposed || !IsEntityAlive(preferredCc) || IsBuildingInfected(preferredCc))
                {
                    var healthy = GetAliveCommandCentersCached();
                    if (healthy.Count > 0)
                        preferredCc = healthy[0];
                }

                if (preferredCc != null && !preferredCc.Disposed)
                {
                    _fieldLevelStateCachedCC?.SetValue(ls, preferredCc);
                    _propLevelStateCurrentCCCell?.SetValue(ls, (Point?)preferredCc.Cell);
                    _propLevelStateInfectedDestiny?.SetValue(ls, preferredCc.Cell);
                }
                else
                {
                    _fieldLevelStateCachedCC?.SetValue(ls, null);
                    _methodLevelStateRefreshCCCell?.Invoke(ls, null);
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] RefreshLevelStateCommandCenter failed: {ex.Message}");
            }
        }

        public static bool SetLevelStateCurrentCommandCenterCell(Point? cell, out Point? previous)
        {
            previous = null;
            var ls = CurrentLevelState;
            if (ls == null || _propLevelStateCurrentCCCell == null) return false;
            try
            {
                previous = (Point?)_propLevelStateCurrentCCCell.GetValue(ls);
                _propLevelStateCurrentCCCell.SetValue(ls, cell);
                return true;
            }
            catch { return false; }
        }

        public static void SelectOnlyEntity(DXEntity entity)
        {
            if (entity == null || entity.Disposed) return;
            SelectEntities(new[] { entity });
        }

        public static void SelectEntities(IEnumerable<DXEntity> entities)
        {
            if (entities == null || _mUnselectAll == null || _mGetEntitySel == null) return;
            try
            {
                _mUnselectAll.Invoke(null, null);
                PropertyInfo propSelected = null;
                foreach (var entity in entities)
                {
                    if (entity == null || entity.Disposed) continue;
                    object sel = _mGetEntitySel.Invoke(entity, null);
                    if (sel == null) continue;
                    if (propSelected == null)
                        propSelected = sel.GetType().GetProperty("Selected", BindingFlags.Public | BindingFlags.Instance);
                    propSelected?.SetValue(sel, true);
                }
                object levelSys = LevelSystemInstance;
                _methodLevelSysMarkSelectionChanged?.Invoke(levelSys, null);
                _methodLevelSysRefreshCmdPanel?.Invoke(levelSys, null);
            }
            catch { }
        }

        public static void UnselectAllEntities()
        {
            try
            {
                _mUnselectAll?.Invoke(null, null);
                object levelSys = LevelSystemInstance;
                _methodLevelSysMarkSelectionChanged?.Invoke(levelSys, null);
                _methodLevelSysRefreshCmdPanel?.Invoke(levelSys, null);
            }
            catch { }
        }

        public static void MarkLevelSelectionChanged()
        {
            try
            {
                object levelSys = LevelSystemInstance;
                _methodLevelSysMarkSelectionChanged?.Invoke(levelSys, null);
            }
            catch { }
        }

        public static bool IsEntitySelected(DXEntity entity)
        {
            if (entity == null || _fieldSelectedList == null) return false;
            foreach (object item in EnumerateSelectedComponents())
            {
                if ((item as DXComponent)?.Entity == entity)
                    return true;
            }
            return false;
        }

        private static PropertyInfo _propLevelStateEntities;

        public static IDictionary GetLevelScriptVariables()
        {
            var ls = CurrentLevelState;
            if (ls == null || _propLevelStateScriptVars == null) return null;
            try { return _propLevelStateScriptVars.GetValue(ls) as IDictionary; } catch { return null; }
        }

        public static IList GetLevelStateEntitiesList()
        {
            var ls = CurrentLevelState;
            if (ls == null) return null;
            try
            {
                if (_propLevelStateEntities == null)
                    _propLevelStateEntities = ls.GetType().GetProperty("LevelEntities", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return _propLevelStateEntities?.GetValue(ls) as IList;
            }
            catch { return null; }
        }

        public static bool TryGetEnergyGridState(
            object mapLayers,
            out uint[,] energyGrid,
            out List<Point> frontier,
            out IList sources,
            out int lastIdx)
        {
            energyGrid = null;
            frontier = null;
            sources = null;
            lastIdx = 0;
            if (mapLayers == null || _fieldMapLayersEnergyGrid == null || _fieldMapLayersEnergyFrontier == null || _fieldMapLayersEnergySources == null)
                return false;
            try
            {
                energyGrid = _fieldMapLayersEnergyGrid.GetValue(mapLayers) as uint[,];
                frontier = _fieldMapLayersEnergyFrontier.GetValue(mapLayers) as List<Point>;
                sources = _fieldMapLayersEnergySources.GetValue(mapLayers) as IList;
                lastIdx = _fieldMapLayersEnergyLastIdx != null ? Convert.ToInt32(_fieldMapLayersEnergyLastIdx.GetValue(mapLayers)) : 0;
                return energyGrid != null && frontier != null && sources != null;
            }
            catch { return false; }
        }

        public static void SetEnergyLastIdx(object mapLayers, int idx)
        {
            if (mapLayers == null || _fieldMapLayersEnergyLastIdx == null) return;
            try { _fieldMapLayersEnergyLastIdx.SetValue(mapLayers, idx); } catch { }
        }

        private static long _lastEnergyRebuildWarnTs;

        public static void RebuildEnergyGridNow()
        {
            var ml = GetMapLayersInstance();
            if (ml == null || _methodMapLayersRebuildEnergyGrid == null) return;
            try
            {
                _methodMapLayersRebuildEnergyGrid.Invoke(ml, null);
            }
            catch (Exception ex)
            {
                var root = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                ModLogger.WarnThrottled(
                    ref _lastEnergyRebuildWarnTs,
                    5000.0,
                    $"[GameBridge] RebuildEnergyGridNow failed: {root.GetType().Name}: {root.Message}");
            }
        }

        public static uint[,] GetMapLayersEnergyGrid(object mapLayers)
        {
            if (mapLayers == null || _fieldMapLayersEnergyGrid == null) return null;
            try { return _fieldMapLayersEnergyGrid.GetValue(mapLayers) as uint[,]; } catch { return null; }
        }

        public static bool GetMapLayersEnergyInitDone(object mapLayers)
        {
            if (mapLayers == null || _fieldMapLayersEnergyInitDone == null) return false;
            try { return (bool)_fieldMapLayersEnergyInitDone.GetValue(mapLayers); } catch { return false; }
        }

        public static void SetMapLayersEnergyInitDone(object mapLayers, bool value)
        {
            if (mapLayers == null || _fieldMapLayersEnergyInitDone == null) return;
            try { _fieldMapLayersEnergyInitDone.SetValue(mapLayers, value); } catch { }
        }

        public static DXSimpleLock GetMapLayersEnergyLock(object mapLayers)
        {
            if (mapLayers == null || _fieldMapLayersEnergyLock == null) return null;
            try { return _fieldMapLayersEnergyLock.GetValue(mapLayers) as DXSimpleLock; } catch { return null; }
        }

        public static void NotifyMapLayersEnergyChanged(object mapLayers, bool isPreview)
        {
            if (mapLayers == null) return;
            try
            {
                if (!isPreview && _propMapLayersNEnergyChanges != null)
                {
                    uint cur = Convert.ToUInt32(_propMapLayersNEnergyChanges.GetValue(mapLayers));
                    _propMapLayersNEnergyChanges.SetValue(mapLayers, cur + 1u);
                }
                _propMapLayersLayerEnergyUpdated?.SetValue(mapLayers, true);
            }
            catch { }
        }

        public static bool InvokeMapLayersHasPathToAnyCC(object mapLayers, Point cell)
        {
            if (mapLayers == null) return true;
            EnsureFastEconomyPerfDelegates();
            var fast = _fastMapLayersHasPathToAnyCC;
            if (fast != null) return fast(mapLayers, cell);
            if (_methodMapLayersHasPathToAnyCC == null) return true;
            try { return (bool)_methodMapLayersHasPathToAnyCC.Invoke(mapLayers, new object[] { cell }); }
            catch { return true; }
        }

        public static bool InvokeMapLayersHasPathBetween(object mapLayers, Point a, Point b)
        {
            if (mapLayers == null) return false;
            EnsureFastEconomyPerfDelegates();
            var fast = _fastMapLayersHasPathBetween;
            if (fast != null) return fast(mapLayers, a, b);
            if (_methodMapLayersHasPathBetween == null) return false;
            try { return (bool)_methodMapLayersHasPathBetween.Invoke(mapLayers, new object[] { a, b }); }
            catch { return false; }
        }

        public static bool InvokeLevelSysIsCellPlayableForEnergy(int x, int y)
        {
            var ls = LevelSystemInstance;
            if (ls == null || _methodLevelSysIsCellPlayableForEnergy == null) return true;
            try { return (bool)_methodLevelSysIsCellPlayableForEnergy.Invoke(ls, new object[] { x, y }); }
            catch { return true; }
        }

        public static void InvokeCEnergyTransfererUpdateGrid(object component)
        {
            if (component == null || _methodEnergyTransfererUpdateGrid == null) return;
            try { _methodEnergyTransfererUpdateGrid.Invoke(component, null); } catch { }
        }

        public static void ResetCEnergyTransfererState(object component, Point currentCell)
        {
            if (component == null) return;
            try
            {
                _fieldEnergyTransfererIsActive?.SetValue(component, false);
                _fieldEnergyTransfererLastCell?.SetValue(component, currentCell);
            }
            catch { }
        }

        public static bool IsCEnergyTransfererActive(object component)
        {
            if (component == null || _fieldEnergyTransfererIsActive == null) return false;
            try { return (bool)_fieldEnergyTransfererIsActive.GetValue(component); }
            catch { return false; }
        }

        public static bool HasEnergyTransferer(DXEntity entity)
        {
            return entity != null && TypeCEnergyTransferer != null && FindComponent(entity, TypeCEnergyTransferer) != null;
        }

        public static void ClearCursorEnergyPreviewFlagOnly()
        {
            if (_fieldLevelSysBuildAreaCursor == null || _fieldCursorLastEnergyCell == null)
                return;
            try
            {
                object levelSys = LevelSystemInstance;
                if (levelSys == null) return;
                object cursor = _fieldLevelSysBuildAreaCursor.GetValue(levelSys);
                if (cursor != null && _fieldCursorLastEnergyCell.GetValue(cursor) != null)
                    _fieldCursorLastEnergyCell.SetValue(cursor, null);
            }
            catch { }
        }

        public static bool GetBuildingHasEnergyConnection(object building)
        {
            if (building == null || _fieldBuildingHasEnergyConn == null) return false;
            try { return (bool)_fieldBuildingHasEnergyConn.GetValue(building); }
            catch { return false; }
        }

        public static uint GetMapLayersNEnergyMapChanges(object mapLayers)
        {
            if (mapLayers == null || _propMapLayersNEnergyChanges == null) return 0u;
            try { return Convert.ToUInt32(_propMapLayersNEnergyChanges.GetValue(mapLayers)); }
            catch { return 0u; }
        }

        public static void SetBuildingHasEnergyConnection(object building, bool value)
        {
            if (building == null || _fieldBuildingHasEnergyConn == null) return;
            try { _fieldBuildingHasEnergyConn.SetValue(building, value); } catch { }
        }

        public static void InvokeBuildingRefreshEnergy(object building, bool force)
        {
            if (building == null || _methodBuildingRefreshEnergy == null) return;
            try { _methodBuildingRefreshEnergy.Invoke(building, new object[] { force }); } catch { }
        }

        public static void InvokeStructureUpdateEnabled(object structure)
        {
            if (structure == null) return;
            var fast = _fastInvokeStructUpdateEnabled;
            if (fast != null)
            {
                try { fast(structure); } catch { }
                return;
            }
            if (_methodStructureUpdateEnabled == null) return;
            try { _methodStructureUpdateEnabled.Invoke(structure, null); } catch { }
        }

        public static int GetEntityEnergyTransferRadius(DXEntity entity)
        {
            if (entity == null) return 0;
            var fast = _fastGetEnergyTransferRadius;
            if (fast != null)
                return fast(entity);

            if (_methodEntityGetDefaultParams == null || _propDefaultParamsEnergyRadius == null) return 0;
            try
            {
                object p = _methodEntityGetDefaultParams.Invoke(entity, null);
                return p != null ? Convert.ToInt32(_propDefaultParamsEnergyRadius.GetValue(p)) : 0;
            }
            catch { return 0; }
        }

        public static uint GetEntityPathfindingMask(DXEntity entity)
        {
            if (entity == null) return uint.MaxValue;
            var fast = _fastGetPathfindingMask;
            if (fast != null) return fast(entity);
            return uint.MaxValue;
        }

        public static int GetMovableCellSize(object movableComp)
        {
            if (movableComp == null) return 1;
            var fast = _fastGetMovableCellSize;
            if (fast != null) return fast(movableComp);
            return 1;
        }

        public static PointF GetCommandTargetPosition(object cmdTarget)
        {
            if (cmdTarget == null) return PointF.Empty;
            var fast = _fastGetCmdTargetPos;
            if (fast != null) return fast(cmdTarget);
            EnsureCommandTargetMeta();
            return (_pSerPosition?.GetValue(cmdTarget) is PointF p) ? p : PointF.Empty;
        }

        public static ZXTerrainResourceType[,] GetTerrainResourceCells()
        {
            try
            {
                if (_methodTerrainSystemGetCurrent == null)
                {
                    var tTerr = GameAssembly?.GetType(ObfuscatedSymbols.Type_TerrainSystem);
                    if (tTerr != null)
                    {
                        _methodTerrainSystemGetCurrent = AccessTools.Method(tTerr, ObfuscatedSymbols.Method_TerrainSystem_GetCurrent, Type.EmptyTypes);
                        _propTerrainSystemCells = tTerr.GetProperty(ObfuscatedSymbols.Prop_TerrainSystem_Cells, BindingFlags.Public | BindingFlags.Instance);
                    }
                }
                object inst = _methodTerrainSystemGetCurrent?.Invoke(null, null);
                if (inst == null || _propTerrainSystemCells == null) return null;
                return _propTerrainSystemCells.GetValue(inst) as ZXTerrainResourceType[,];
            }
            catch { return null; }
        }

        public static DXEntity GetBDataOwner(object bData)
        {
            if (bData == null) return null;
            var fast = _fastBDataGetOwner;
            if (fast != null) return fast(bData);
            if (_methodBDataGetOwner == null) return null;
            try { return _methodBDataGetOwner.Invoke(bData, null) as DXEntity; } catch { return null; }
        }

        public static DXEntity GetBDataTargetEntity(object bData)
        {
            if (bData == null || _fieldBDataTargetRef == null) return null;
            try
            {
                object boxedRef = _fieldBDataTargetRef.GetValue(bData);
                if (boxedRef == null) return null;
                if (_propEntityRefEntity == null)
                    _propEntityRefEntity = boxedRef.GetType().GetProperty("Entity", BindingFlags.Public | BindingFlags.Instance);
                return _propEntityRefEntity?.GetValue(boxedRef) as DXEntity;
            }
            catch { return null; }
        }

        public static void SetBDataTargetEntity(object bData, DXEntity target)
        {
            if (bData == null || _fieldBDataTargetRef == null) return;
            try
            {
                object boxedRef = Activator.CreateInstance(_fieldBDataTargetRef.FieldType);
                if (_propEntityRefId == null)
                    _propEntityRefId = _fieldBDataTargetRef.FieldType.GetProperty("IDEntity", BindingFlags.Public | BindingFlags.Instance);
                _propEntityRefId?.SetValue(boxedRef, target != null ? target.ID : 0UL);
                _fieldBDataTargetRef.SetValue(bData, boxedRef);
            }
            catch { }
        }

        private static bool TryReadNullablePointF(object instance, TryGetPointFDelegate fast, PropertyInfo prop, out PointF pos)
        {
            if (instance == null)
            {
                pos = default;
                return false;
            }
            if (fast != null)
                return fast(instance, out pos);
            if (prop != null)
            {
                try
                {
                    PointF? val = (PointF?)prop.GetValue(instance);
                    if (val.HasValue)
                    {
                        pos = val.Value;
                        return true;
                    }
                }
                catch { }
            }
            pos = default;
            return false;
        }

        public static bool TryGetBDataTargetPosition(object bData, out PointF pos)
            => TryReadNullablePointF(bData, _fastTryGetBDataTargetPos, _propBDataTargetPos, out pos);

        public static PointF? GetBDataTargetPosition(object bData)
        {
            return TryGetBDataTargetPosition(bData, out PointF pos) ? (PointF?)pos : null;
        }

        public static void SetBDataTargetPosition(object bData, PointF? pos)
        {
            if (bData == null || _propBDataTargetPos == null) return;
            try { _propBDataTargetPos.SetValue(bData, pos); } catch { }
        }

        public static void InvokeEntityRefreshBodyMask(DXEntity entity)
        {
            if (entity == null || entity.Disposed || _mEntityRefreshBodyMask == null) return;
            if (!_mEntityRefreshBodyMask.DeclaringType.IsInstanceOfType(entity)) return;
            try { _mEntityRefreshBodyMask.Invoke(entity, null); } catch { }
        }

        public static object GetBDataObject(DXEntity entity)
        {
            if (entity == null || entity.Disposed || _mGetEntityBehaviour == null) return null;
            if (!_mGetEntityBehaviour.DeclaringType.IsInstanceOfType(entity)) return null;
            try
            {
                object cbehav = _mGetEntityBehaviour.Invoke(entity, null);
                if (cbehav == null) return null;
                if (_propCBehavBehaviour == null)
                    _propCBehavBehaviour = cbehav.GetType().GetProperty("Behaviour", BindingFlags.Public | BindingFlags.Instance);
                object behav = _propCBehavBehaviour?.GetValue(cbehav);
                if (behav == null) return null;
                if (_propBehavData == null)
                    _propBehavData = behav.GetType().GetProperty("Data", BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy);
                return _propBehavData?.GetValue(behav);
            }
            catch { return null; }
        }

        public static object GetMovableObject(DXEntity entity)
        {
            if (entity == null || entity.Disposed) return null;
            var fast = _fastGetEntityMovable;
            if (fast != null) return fast(entity);
            if (_mGetEntityMovable == null) return null;
            if (!_mGetEntityMovable.DeclaringType.IsInstanceOfType(entity)) return null;
            try { return _mGetEntityMovable.Invoke(entity, null); } catch { return null; }
        }

        public static object GetWatcherObject(DXEntity entity)
        {
            if (entity == null || entity.Disposed || _mGetEntityWatcher == null) return null;
            if (!_mGetEntityWatcher.DeclaringType.IsInstanceOfType(entity)) return null;
            try { return _mGetEntityWatcher.Invoke(entity, null); } catch { return null; }
        }

        public static DXEntity GetWatcherTargetEntity(object watcher)
        {
            if (watcher == null || _fieldWatcherTargetEntity == null) return null;
            try { return _fieldWatcherTargetEntity.GetValue(watcher) as DXEntity; } catch { return null; }
        }

        public static void ClearWatcherTargetEntity(object watcher)
        {
            if (watcher == null || _fieldWatcherTargetEntity == null) return;
            try { _fieldWatcherTargetEntity.SetValue(watcher, null); } catch { }
        }

        public static bool TryGetBDataLastEnemyPosition(object bData, out PointF pos)
            => TryReadNullablePointF(bData, _fastTryGetBDataLastEnemyPos, _propBDataLastEnemy, out pos);

        public static PointF? GetBDataLastEnemyPosition(object bData)
        {
            return TryGetBDataLastEnemyPosition(bData, out PointF pos) ? (PointF?)pos : null;
        }

        public static void SetBDataLastEnemyPosition(object bData, PointF? pos)
        {
            if (bData == null || _propBDataLastEnemy == null) return;
            try { _propBDataLastEnemy.SetValue(bData, pos); } catch { }
        }

        public static PointF? GetMovableTargetPosition(object movable)
        {
            if (movable == null || _fieldMovableTargetPos == null) return null;
            try { return (PointF?)_fieldMovableTargetPos.GetValue(movable); } catch { return null; }
        }

        public static void SetMovableTargetPosition(object movable, PointF? pos)
        {
            if (movable == null || _propMovableTargetPosProp == null) return;
            try { _propMovableTargetPosProp.SetValue(movable, pos, null); } catch { }
        }

        public static HashSet<DXEntity> GetZombieEntitiesSet()
        {
            if (_typeZombie == null) return null;
            try { return DXGame.Current?.EntitiesOfType(_typeZombie) as HashSet<DXEntity>; } catch { return null; }
        }

        public static void RedirectZombieToDestination(DXEntity zombie, object bData, object movable, PointF dest)
        {
            if (zombie == null || zombie.Disposed) return;
            if (bData != null)
            {
                SetBDataLastEnemyPosition(bData, null);
                SetBDataTargetPosition(bData, dest);
            }
            if (movable != null)
            {
                SetMovableTargetPosition(movable, dest);
                ResetMovablePathAfterAsyncTeleport(zombie, zeroVelocity: false);
            }
        }

        public static void DemoteZombieToLocalRoaming(DXEntity zombie, object bData, object movable, bool fightingLivingTarget)
        {
            if (zombie == null || zombie.Disposed) return;
            SetUnitAttackCommandCenter(zombie, false);
            if (bData != null)
            {
                if (!fightingLivingTarget)
                {
                    SetBDataTargetEntity(bData, null);
                    SetBDataLastEnemyPosition(bData, null);
                    SetBDataTargetPosition(bData, null);
                }
                else
                {
                    DXEntity bTarget = GetBDataTargetEntity(bData);
                    if (bTarget != null && IsCommandCenter(bTarget))
                        SetBDataTargetEntity(bData, null);

                    PointF? bTargetPos = GetBDataTargetPosition(bData);
                    if (bTargetPos.HasValue && Sync.FactionOwnershipTracker.IsPointOnFallenCommandCenter(bTargetPos.Value))
                        SetBDataTargetPosition(bData, null);
                }
            }
            if (!fightingLivingTarget && movable != null)
            {
                SetMovableTargetPosition(movable, null);
                ResetMovablePathAfterAsyncTeleport(zombie, zeroVelocity: true);
            }
        }

        public static void SetEntityTeamAndRelation(DXEntity ent, ZXTeamType team, ZXRelationshipType relation)
        {
            if (ent == null) return;
            try
            {
                if (_propEntityRelation != null)
                    _propEntityRelation.SetValue(ent, Enum.ToObject(_propEntityRelation.PropertyType, (int)relation));
                if (_propEntityTeam != null)
                    _propEntityTeam.SetValue(ent, Enum.ToObject(_propEntityTeam.PropertyType, (int)team));
            }
            catch { }
        }

        public static void NotifyLocalPlayerBannerAndSound(string text, Color color, int durationMs = 3500)
        {
            ShowTopBanner(text, color, durationMs);
        }

        // ====================================================================
        // Phase 4 M2 & M3 Multi-Faction Economy / Tech / Mayor / Visuals
        // ====================================================================

        public struct RawLevelEconomyState
        {
            public int Wood, Stone, Iron, Oil, Gold, ResourceStorage;
            public int FoodSupply, WorkersSupply, EnergySupply, FoodNeeded, WorkersNeeded, EnergyNeeded;
            public int Colonists, GoldByCc, TotalStock;
            public int ExtraFood, ExtraWorkers, ExtraEnergy;
            public int FoodReserved, WorkersReserved, EnergyReserved;
            public int WoodProd, StoneProd, IronProd, OilProd, GoldProd;
            public int WoodProdRes, StoneProdRes, IronProdRes, OilProdRes;
            public int NegGoldTurns, NegFoodTurns, NMarkets, MaxGoldExport, MaxColonists;
            public int ArmyGold, ArmyFoodPen, StructGold;
            public float GoldPerColonist;
            public bool ShowFullMap;
        }

        private delegate void FastReadEconomyDelegate(object ls, out RawLevelEconomyState s);
        private delegate void FastWriteEconomyDelegate(object ls, in RawLevelEconomyState s);
        private delegate void FastReadBuildingTotalsDelegate(
            object bldg,
            out int foodSup, out int workSup, out int engSup,
            out int woodSup, out int stoneSup, out int ironSup,
            out int oilSup, out int goldSup, out int foodNeed);
        private delegate void FastReadDefaultParamsDelegate(
            object dp,
            out bool canEnhance, out float resGenTime, out bool convertGold,
            out int colonists, out int resStorage, out int goldGen, out float goldPerCol,
            out int foodNeed, out int workNeed, out int engNeed,
            out int woodGen, out int stoneGen, out int ironGen, out int oilGen,
            out int resCollectRadius, out int goldCost, out int level,
            out int maxInstances, out float returnFactor);

        private static FastReadEconomyDelegate _fastReadEconomy;
        private static FastWriteEconomyDelegate _fastWriteEconomy;
        private static FastReadBuildingTotalsDelegate _fastReadBldgTotals;
        private static FastReadDefaultParamsDelegate _fastReadDefaultParams;
        private static Func<object, object> _fastGetEntityDefaultParams;
        private static Func<object, bool> _fastGetBldgDisabledManual;
        private static Func<object, bool> _fastGetBldgCanSupply;
        private static Func<object, bool> _fastGetBldgInfected;
        private static Func<object, bool> _fastGetBldgDisabledNoEnergy;
        private static Action<object, bool> _fastSetBldgDisabledNoEnergy;
        private static Func<object, bool> _fastCanDisableWithoutEnergy;
        private static Func<object, bool> _fastGetCcTelescopeEnabled;
        private static Func<bool> _fastIsLoadingSaveLevel;
        private static Func<object, Point, bool> _fastMapLayersHasPathToAnyCC;
        private static Func<object, Point, Point, bool> _fastMapLayersHasPathBetween;
        private static Func<object, Rectangle> _fastGetBldgEnhancerCellArea;
        private static Action<object, int> _fastSetBldgEnhancerCacheIter;
        private static Func<object, IList> _fastGetLsEnhancerBuildings;
        private static Func<int, IList> _fastCreateBuildingList;
        private static object _emptyBuildingArray;
        private static bool _fastEconPerfCompiled;

        private static void EnsureFastEconomyPerfDelegates()
        {
            if (_fastEconPerfCompiled) return;
            _fastEconPerfCompiled = true;
            try
            {
                var lsType = LevelStateType ?? GameAssembly?.GetType("ZX.ZXLevelState");
                if (lsType != null)
                {
                    var fieldPairs = new (FieldInfo src, string dstName)[]
                    {
                        (_fLsWood, nameof(RawLevelEconomyState.Wood)),
                        (_fLsStone, nameof(RawLevelEconomyState.Stone)),
                        (_fLsIron, nameof(RawLevelEconomyState.Iron)),
                        (_fLsOil, nameof(RawLevelEconomyState.Oil)),
                        (_fLsGold, nameof(RawLevelEconomyState.Gold)),
                        (_fLsStorage, nameof(RawLevelEconomyState.ResourceStorage)),
                        (_fLsFoodSup, nameof(RawLevelEconomyState.FoodSupply)),
                        (_fLsWorkSup, nameof(RawLevelEconomyState.WorkersSupply)),
                        (_fLsEngSup, nameof(RawLevelEconomyState.EnergySupply)),
                        (_fLsFoodNeed, nameof(RawLevelEconomyState.FoodNeeded)),
                        (_fLsWorkNeed, nameof(RawLevelEconomyState.WorkersNeeded)),
                        (_fLsEngNeed, nameof(RawLevelEconomyState.EnergyNeeded)),
                        (_fLsColonists, nameof(RawLevelEconomyState.Colonists)),
                        (_fLsGoldByCc, nameof(RawLevelEconomyState.GoldByCc)),
                        (_fLsTotalStock, nameof(RawLevelEconomyState.TotalStock)),
                    };
                    var propPairs = new (PropertyInfo src, string dstName)[]
                    {
                        (_propLevelStateExtraFood, nameof(RawLevelEconomyState.ExtraFood)),
                        (_propLevelStateExtraWorkers, nameof(RawLevelEconomyState.ExtraWorkers)),
                        (_pLsExtraEnergy, nameof(RawLevelEconomyState.ExtraEnergy)),
                        (_pLsFoodRes, nameof(RawLevelEconomyState.FoodReserved)),
                        (_pLsWorkRes, nameof(RawLevelEconomyState.WorkersReserved)),
                        (_pLsEngRes, nameof(RawLevelEconomyState.EnergyReserved)),
                        (_pLsWoodProd, nameof(RawLevelEconomyState.WoodProd)),
                        (_pLsStoneProd, nameof(RawLevelEconomyState.StoneProd)),
                        (_pLsIronProd, nameof(RawLevelEconomyState.IronProd)),
                        (_pLsOilProd, nameof(RawLevelEconomyState.OilProd)),
                        (_pLsGoldProd, nameof(RawLevelEconomyState.GoldProd)),
                        (_pLsWoodProdRes, nameof(RawLevelEconomyState.WoodProdRes)),
                        (_pLsStoneProdRes, nameof(RawLevelEconomyState.StoneProdRes)),
                        (_pLsIronProdRes, nameof(RawLevelEconomyState.IronProdRes)),
                        (_pLsOilProdRes, nameof(RawLevelEconomyState.OilProdRes)),
                        (_pLsNegGoldTurns, nameof(RawLevelEconomyState.NegGoldTurns)),
                        (_pLsNegFoodTurns, nameof(RawLevelEconomyState.NegFoodTurns)),
                        (_pLsNMarkets, nameof(RawLevelEconomyState.NMarkets)),
                        (_pLsMaxGoldExport, nameof(RawLevelEconomyState.MaxGoldExport)),
                        (_pLsMaxColonists, nameof(RawLevelEconomyState.MaxColonists)),
                        (_pLsArmyGold, nameof(RawLevelEconomyState.ArmyGold)),
                        (_pLsArmyFoodPen, nameof(RawLevelEconomyState.ArmyFoodPen)),
                        (_pLsStructGold, nameof(RawLevelEconomyState.StructGold)),
                        (_pLsGoldPerCol, nameof(RawLevelEconomyState.GoldPerColonist)),
                        (_pLsShowFullMap, nameof(RawLevelEconomyState.ShowFullMap)),
                    };

                    bool allTypesMatch = true;
                    foreach (var p in fieldPairs)
                    {
                        if (p.src == null || typeof(RawLevelEconomyState).GetField(p.dstName)?.FieldType != p.src.FieldType)
                        { allTypesMatch = false; break; }
                    }
                    if (allTypesMatch)
                    {
                        foreach (var p in propPairs)
                        {
                            var dstF = typeof(RawLevelEconomyState).GetField(p.dstName);
                            if (p.src == null) continue;
                            if (dstF == null || dstF.FieldType != p.src.PropertyType || p.src.GetGetMethod(true) == null || p.src.GetSetMethod(true) == null)
                            { allTypesMatch = false; break; }
                        }
                    }

                    if (allTypesMatch)
                    {
                        var dmR = new DynamicMethod(
                            "TABCoop_FastReadRawEconomy",
                            typeof(void),
                            new[] { typeof(object), typeof(RawLevelEconomyState).MakeByRefType() },
                            typeof(GameBridge).Module,
                            skipVisibility: true);
                        var ilR = dmR.GetILGenerator();
                        var locR = ilR.DeclareLocal(lsType);
                        ilR.Emit(OpCodes.Ldarg_1);
                        ilR.Emit(OpCodes.Initobj, typeof(RawLevelEconomyState));
                        ilR.Emit(OpCodes.Ldarg_0);
                        ilR.Emit(OpCodes.Castclass, lsType);
                        ilR.Emit(OpCodes.Stloc, locR);
                        foreach (var p in fieldPairs)
                        {
                            var dstF = typeof(RawLevelEconomyState).GetField(p.dstName);
                            ilR.Emit(OpCodes.Ldarg_1);
                            ilR.Emit(OpCodes.Ldloc, locR);
                            ilR.Emit(OpCodes.Ldfld, p.src);
                            ilR.Emit(OpCodes.Stfld, dstF);
                        }
                        foreach (var p in propPairs)
                        {
                            if (p.src == null) continue;
                            var dstF = typeof(RawLevelEconomyState).GetField(p.dstName);
                            ilR.Emit(OpCodes.Ldarg_1);
                            ilR.Emit(OpCodes.Ldloc, locR);
                            ilR.Emit(OpCodes.Callvirt, p.src.GetGetMethod(true));
                            ilR.Emit(OpCodes.Stfld, dstF);
                        }
                        ilR.Emit(OpCodes.Ret);
                        _fastReadEconomy = (FastReadEconomyDelegate)dmR.CreateDelegate(typeof(FastReadEconomyDelegate));

                        var dmW = new DynamicMethod(
                            "TABCoop_FastWriteRawEconomy",
                            typeof(void),
                            new[] { typeof(object), typeof(RawLevelEconomyState).MakeByRefType() },
                            typeof(GameBridge).Module,
                            skipVisibility: true);
                        var ilW = dmW.GetILGenerator();
                        var locW = ilW.DeclareLocal(lsType);
                        ilW.Emit(OpCodes.Ldarg_0);
                        ilW.Emit(OpCodes.Castclass, lsType);
                        ilW.Emit(OpCodes.Stloc, locW);
                        foreach (var p in fieldPairs)
                        {
                            var srcF = typeof(RawLevelEconomyState).GetField(p.dstName);
                            ilW.Emit(OpCodes.Ldloc, locW);
                            ilW.Emit(OpCodes.Ldarg_1);
                            ilW.Emit(OpCodes.Ldfld, srcF);
                            ilW.Emit(OpCodes.Stfld, p.src);
                        }
                        foreach (var p in propPairs)
                        {
                            if (p.src == null) continue;
                            var srcF = typeof(RawLevelEconomyState).GetField(p.dstName);
                            ilW.Emit(OpCodes.Ldloc, locW);
                            ilW.Emit(OpCodes.Ldarg_1);
                            ilW.Emit(OpCodes.Ldfld, srcF);
                            ilW.Emit(OpCodes.Callvirt, p.src.GetSetMethod(true));
                        }
                        ilW.Emit(OpCodes.Ret);
                        _fastWriteEconomy = (FastWriteEconomyDelegate)dmW.CreateDelegate(typeof(FastWriteEconomyDelegate));
                    }
                }

                if (TypeZXEntity != null && _methodEntityGetDefaultParams != null)
                {
                    var dmDpObj = new DynamicMethod(
                        "TABCoop_GetEntityDefaultParamsObj",
                        typeof(object),
                        new[] { typeof(object) },
                        typeof(GameBridge).Module,
                        skipVisibility: true);
                    var ilDpObj = dmDpObj.GetILGenerator();
                    var lblNull = ilDpObj.DefineLabel();
                    ilDpObj.Emit(OpCodes.Ldarg_0);
                    ilDpObj.Emit(OpCodes.Isinst, TypeZXEntity);
                    ilDpObj.Emit(OpCodes.Dup);
                    ilDpObj.Emit(OpCodes.Brfalse_S, lblNull);
                    ilDpObj.Emit(OpCodes.Callvirt, _methodEntityGetDefaultParams);
                    ilDpObj.Emit(OpCodes.Ret);
                    ilDpObj.MarkLabel(lblNull);
                    ilDpObj.Emit(OpCodes.Ret);
                    _fastGetEntityDefaultParams = (Func<object, object>)dmDpObj.CreateDelegate(typeof(Func<object, object>));
                }

                if (TypeBuilding != null)
                {
                    _fastGetBldgDisabledManual = CompileBoolPropGetter(TypeBuilding, _pBldgDisabledManual, "TABCoop_FastBldgDisabledManual");
                    _fastGetBldgCanSupply = CompileBoolPropGetter(TypeBuilding, _pBldgCanSupply, "TABCoop_FastBldgCanSupply");
                    _fastGetBldgInfected = CompileBoolPropGetter(TypeBuilding, _propBuildingInfected, "TABCoop_FastBldgInfected");
                    _fastGetBldgDisabledNoEnergy = CompileBoolPropGetter(TypeBuilding, _pBldgDisabledNoEnergy, "TABCoop_FastBldgDisabledNoEnergy");
                    if (TypeCommandCenter != null && _pCcTelescopeEnabled != null)
                        _fastGetCcTelescopeEnabled = CompileBoolPropGetter(TypeCommandCenter, _pCcTelescopeEnabled, "TABCoop_FastCcTelescopeEnabled");
                    if (_fLevelSysIsLoadingSave != null && _fLevelSysIsLoadingSave.IsStatic && _fLevelSysIsLoadingSave.FieldType == typeof(bool))
                    {
                        var dmLoad = new DynamicMethod("TABCoop_FastIsLoadingSaveLevel", typeof(bool), Type.EmptyTypes, typeof(GameBridge).Module, skipVisibility: true);
                        var ilLoad = dmLoad.GetILGenerator();
                        ilLoad.Emit(OpCodes.Ldsfld, _fLevelSysIsLoadingSave);
                        ilLoad.Emit(OpCodes.Ret);
                        _fastIsLoadingSaveLevel = (Func<bool>)dmLoad.CreateDelegate(typeof(Func<bool>));
                    }
                    if (_typeZXSystemMapLayers != null && _methodMapLayersHasPathToAnyCC != null)
                    {
                        var dmAny = new DynamicMethod("TABCoop_FastMapLayersHasPathToAnyCC", typeof(bool),
                            new[] { typeof(object), typeof(Point) }, typeof(GameBridge).Module, skipVisibility: true);
                        var ilAny = dmAny.GetILGenerator();
                        var lblTrue = ilAny.DefineLabel();
                        ilAny.Emit(OpCodes.Ldarg_0);
                        ilAny.Emit(OpCodes.Isinst, _typeZXSystemMapLayers);
                        ilAny.Emit(OpCodes.Dup);
                        ilAny.Emit(OpCodes.Brfalse_S, lblTrue);
                        ilAny.Emit(OpCodes.Ldarg_1);
                        ilAny.Emit(OpCodes.Callvirt, _methodMapLayersHasPathToAnyCC);
                        ilAny.Emit(OpCodes.Ret);
                        ilAny.MarkLabel(lblTrue);
                        ilAny.Emit(OpCodes.Pop);
                        ilAny.Emit(OpCodes.Ldc_I4_1);
                        ilAny.Emit(OpCodes.Ret);
                        _fastMapLayersHasPathToAnyCC = (Func<object, Point, bool>)dmAny.CreateDelegate(typeof(Func<object, Point, bool>));
                    }
                    if (_typeZXSystemMapLayers != null && _methodMapLayersHasPathBetween != null)
                    {
                        var dmBtw = new DynamicMethod("TABCoop_FastMapLayersHasPathBetween", typeof(bool),
                            new[] { typeof(object), typeof(Point), typeof(Point) }, typeof(GameBridge).Module, skipVisibility: true);
                        var ilBtw = dmBtw.GetILGenerator();
                        var lblFalse = ilBtw.DefineLabel();
                        ilBtw.Emit(OpCodes.Ldarg_0);
                        ilBtw.Emit(OpCodes.Isinst, _typeZXSystemMapLayers);
                        ilBtw.Emit(OpCodes.Dup);
                        ilBtw.Emit(OpCodes.Brfalse_S, lblFalse);
                        ilBtw.Emit(OpCodes.Ldarg_1);
                        ilBtw.Emit(OpCodes.Ldarg_2);
                        ilBtw.Emit(OpCodes.Callvirt, _methodMapLayersHasPathBetween);
                        ilBtw.Emit(OpCodes.Ret);
                        ilBtw.MarkLabel(lblFalse);
                        ilBtw.Emit(OpCodes.Pop);
                        ilBtw.Emit(OpCodes.Ldc_I4_0);
                        ilBtw.Emit(OpCodes.Ret);
                        _fastMapLayersHasPathBetween = (Func<object, Point, Point, bool>)dmBtw.CreateDelegate(typeof(Func<object, Point, Point, bool>));
                    }
                    var setNoEnergy = _pBldgDisabledNoEnergy?.GetSetMethod(true);
                    if (setNoEnergy != null && _pBldgDisabledNoEnergy.PropertyType == typeof(bool))
                    {
                        var dmSetNoEng = new DynamicMethod("TABCoop_FastSetBldgDisabledNoEnergy", typeof(void),
                            new[] { typeof(object), typeof(bool) }, typeof(GameBridge).Module, skipVisibility: true);
                        var ilSet = dmSetNoEng.GetILGenerator();
                        var lblSkip = ilSet.DefineLabel();
                        ilSet.Emit(OpCodes.Ldarg_0);
                        ilSet.Emit(OpCodes.Isinst, TypeBuilding);
                        ilSet.Emit(OpCodes.Dup);
                        ilSet.Emit(OpCodes.Brfalse_S, lblSkip);
                        ilSet.Emit(OpCodes.Ldarg_1);
                        ilSet.Emit(OpCodes.Callvirt, setNoEnergy);
                        ilSet.Emit(OpCodes.Ret);
                        ilSet.MarkLabel(lblSkip);
                        ilSet.Emit(OpCodes.Pop);
                        ilSet.Emit(OpCodes.Ret);
                        _fastSetBldgDisabledNoEnergy = (Action<object, bool>)dmSetNoEng.CreateDelegate(typeof(Action<object, bool>));
                    }

                    var bldgProps = new[]
                    {
                        _pBldgTotalFoodSup, _pBldgTotalWorkSup, _pBldgTotalEngSup,
                        _pBldgTotalWoodSup, _pBldgTotalStoneSup, _pBldgTotalIronSup,
                        _pBldgTotalOilSup, _pBldgTotalGoldSup, _pBldgTotalFoodNeed
                    };
                    bool okB = true;
                    foreach (var bp in bldgProps)
                        if (bp == null || bp.PropertyType != typeof(int) || bp.GetGetMethod(true) == null) { okB = false; break; }
                    if (okB)
                    {
                        var pTypes = new Type[10];
                        pTypes[0] = typeof(object);
                        for (int i = 1; i < 10; i++) pTypes[i] = typeof(int).MakeByRefType();
                        var dmB = new DynamicMethod("TABCoop_FastReadBuildingTotals", typeof(void), pTypes, typeof(GameBridge).Module, skipVisibility: true);
                        var ilB = dmB.GetILGenerator();
                        var locB = ilB.DeclareLocal(TypeBuilding);
                        ilB.Emit(OpCodes.Ldarg_0);
                        ilB.Emit(OpCodes.Castclass, TypeBuilding);
                        ilB.Emit(OpCodes.Stloc, locB);
                        for (int i = 0; i < bldgProps.Length; i++)
                        {
                            ilB.Emit(OpCodes.Ldarg, i + 1);
                            ilB.Emit(OpCodes.Ldloc, locB);
                            ilB.Emit(OpCodes.Callvirt, bldgProps[i].GetGetMethod(true));
                            ilB.Emit(OpCodes.Stind_I4);
                        }
                        ilB.Emit(OpCodes.Ret);
                        _fastReadBldgTotals = (FastReadBuildingTotalsDelegate)dmB.CreateDelegate(typeof(FastReadBuildingTotalsDelegate));
                    }

                    if (_pBldgEnhancerCellArea?.GetGetMethod(true) != null && _pBldgEnhancerCellArea.PropertyType == typeof(Rectangle))
                    {
                        var dmEca = new DynamicMethod("TABCoop_FastBldgEnhancerCellArea", typeof(Rectangle),
                            new[] { typeof(object) }, typeof(GameBridge).Module, skipVisibility: true);
                        var ilEca = dmEca.GetILGenerator();
                        ilEca.Emit(OpCodes.Ldarg_0);
                        ilEca.Emit(OpCodes.Castclass, TypeBuilding);
                        ilEca.Emit(OpCodes.Callvirt, _pBldgEnhancerCellArea.GetGetMethod(true));
                        ilEca.Emit(OpCodes.Ret);
                        _fastGetBldgEnhancerCellArea = (Func<object, Rectangle>)dmEca.CreateDelegate(typeof(Func<object, Rectangle>));
                    }

                    if (_fBldgEnhancerCacheIter != null && _fBldgEnhancerCacheIter.FieldType == typeof(int))
                    {
                        var dmSetCache = new DynamicMethod("TABCoop_FastSetBldgEnhancerCacheIter", typeof(void),
                            new[] { typeof(object), typeof(int) }, typeof(GameBridge).Module, skipVisibility: true);
                        var ilSc = dmSetCache.GetILGenerator();
                        var lblSkip = ilSc.DefineLabel();
                        ilSc.Emit(OpCodes.Ldarg_0);
                        ilSc.Emit(OpCodes.Isinst, TypeBuilding);
                        ilSc.Emit(OpCodes.Dup);
                        ilSc.Emit(OpCodes.Brfalse_S, lblSkip);
                        ilSc.Emit(OpCodes.Ldarg_1);
                        ilSc.Emit(OpCodes.Stfld, _fBldgEnhancerCacheIter);
                        ilSc.Emit(OpCodes.Ret);
                        ilSc.MarkLabel(lblSkip);
                        ilSc.Emit(OpCodes.Pop);
                        ilSc.Emit(OpCodes.Ret);
                        _fastSetBldgEnhancerCacheIter = (Action<object, int>)dmSetCache.CreateDelegate(typeof(Action<object, int>));
                    }

                    if (LevelStateType != null && _mLsGetEnhancerBuildings != null)
                    {
                        var dmGetLsEnh = new DynamicMethod("TABCoop_FastGetLsEnhancerBuildings", typeof(IList),
                            new[] { typeof(object) }, typeof(GameBridge).Module, skipVisibility: true);
                        var ilLsEnh = dmGetLsEnh.GetILGenerator();
                        var lblNull = ilLsEnh.DefineLabel();
                        ilLsEnh.Emit(OpCodes.Ldarg_0);
                        ilLsEnh.Emit(OpCodes.Isinst, LevelStateType);
                        ilLsEnh.Emit(OpCodes.Dup);
                        ilLsEnh.Emit(OpCodes.Brfalse_S, lblNull);
                        ilLsEnh.Emit(OpCodes.Callvirt, _mLsGetEnhancerBuildings);
                        ilLsEnh.Emit(OpCodes.Ret);
                        ilLsEnh.MarkLabel(lblNull);
                        ilLsEnh.Emit(OpCodes.Ret);
                        _fastGetLsEnhancerBuildings = (Func<object, IList>)dmGetLsEnh.CreateDelegate(typeof(Func<object, IList>));
                    }

                    var listType = typeof(List<>).MakeGenericType(TypeBuilding);
                    var listCtor = listType.GetConstructor(new[] { typeof(int) });
                    if (listCtor != null)
                    {
                        var dmNewList = new DynamicMethod("TABCoop_FastNewBuildingList", typeof(IList),
                            new[] { typeof(int) }, typeof(GameBridge).Module, skipVisibility: true);
                        var ilNl = dmNewList.GetILGenerator();
                        ilNl.Emit(OpCodes.Ldarg_0);
                        ilNl.Emit(OpCodes.Newobj, listCtor);
                        ilNl.Emit(OpCodes.Ret);
                        _fastCreateBuildingList = (Func<int, IList>)dmNewList.CreateDelegate(typeof(Func<int, IList>));
                    }

                    _emptyBuildingArray = Array.CreateInstance(TypeBuilding, 0);
                }

                var dpType = _methodEntityGetDefaultParams?.ReturnType;
                if (dpType != null)
                {
                    _fastCanDisableWithoutEnergy = CompileBoolPropGetter(dpType, _pDefDisableWithoutEnergy, "TABCoop_FastDefCanDisableNoEnergy", defaultOnNull: true);
                    var dpProps = new (PropertyInfo p, Type expected)[]
                    {
                        (_pDefCanEnhance, typeof(bool)),
                        (_pDefResGenTime, typeof(float)),
                        (_pDefConvertResToGold, typeof(bool)),
                        (_pDefColonists, typeof(int)),
                        (_pDefResStorage, typeof(int)),
                        (_pDefGoldGen, typeof(int)),
                        (_pDefGoldPerCol, typeof(float)),
                        (_pDefFoodNeed, typeof(int)),
                        (_pDefWorkNeed, typeof(int)),
                        (_pDefEngNeed, typeof(int)),
                        (_pDefWoodGen, typeof(int)),
                        (_pDefStoneGen, typeof(int)),
                        (_pDefIronGen, typeof(int)),
                        (_pDefOilGen, typeof(int)),
                        (_pDefResCollectRadius, typeof(int)),
                        (_pDefGoldCost, typeof(int)),
                        (_pDefLevel, typeof(int)),
                        (_pDefMaxInstances, typeof(int)),
                        (_pDefReturnFactor, typeof(float)),
                    };
                    bool okDp = true;
                    foreach (var pair in dpProps)
                        if (pair.p == null || pair.p.PropertyType != pair.expected || pair.p.GetGetMethod(true) == null) { okDp = false; break; }
                    if (okDp)
                    {
                        var pTypes = new Type[20];
                        pTypes[0] = typeof(object);
                        for (int i = 0; i < dpProps.Length; i++) pTypes[i + 1] = dpProps[i].expected.MakeByRefType();
                        var dmDp = new DynamicMethod("TABCoop_FastReadDefaultParams", typeof(void), pTypes, typeof(GameBridge).Module, skipVisibility: true);
                        var ilDp = dmDp.GetILGenerator();
                        var locDp = ilDp.DeclareLocal(dpType);
                        ilDp.Emit(OpCodes.Ldarg_0);
                        ilDp.Emit(OpCodes.Castclass, dpType);
                        ilDp.Emit(OpCodes.Stloc, locDp);
                        for (int i = 0; i < dpProps.Length; i++)
                        {
                            ilDp.Emit(OpCodes.Ldarg, i + 1);
                            ilDp.Emit(OpCodes.Ldloc, locDp);
                            ilDp.Emit(OpCodes.Callvirt, dpProps[i].p.GetGetMethod(true));
                            Type t = dpProps[i].expected;
                            if (t == typeof(bool)) ilDp.Emit(OpCodes.Stind_I1);
                            else if (t == typeof(float)) ilDp.Emit(OpCodes.Stind_R4);
                            else ilDp.Emit(OpCodes.Stind_I4);
                        }
                        ilDp.Emit(OpCodes.Ret);
                        _fastReadDefaultParams = (FastReadDefaultParamsDelegate)dmDp.CreateDelegate(typeof(FastReadDefaultParamsDelegate));
                    }
                }

                if (_fastReadEconomy != null && _fastWriteEconomy != null && _fastReadBldgTotals != null && _fastReadDefaultParams != null)
                    ModLogger.Info("[Perf] Compiled DynamicMethods for FastEconomy/Building/DefaultParams.");
            }
            catch (Exception ex)
            {
                _fastReadEconomy = null;
                _fastWriteEconomy = null;
                _fastReadBldgTotals = null;
                _fastReadDefaultParams = null;
                ModLogger.Warn($"[Perf] EnsureFastEconomyPerfDelegates failed (falling back to reflection): {ex.Message}");
            }
        }

        private static Func<object, bool> CompileBoolPropGetter(Type targetType, PropertyInfo prop, string dmName, bool defaultOnNull = false)
        {
            var getter = prop?.GetGetMethod(true);
            if (targetType == null || getter == null || prop.PropertyType != typeof(bool)) return null;
            var dm = new DynamicMethod(dmName, typeof(bool), new[] { typeof(object) }, typeof(GameBridge).Module, skipVisibility: true);
            var il = dm.GetILGenerator();
            var lblFallback = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, targetType);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Brfalse_S, lblFallback);
            il.Emit(OpCodes.Callvirt, getter);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(lblFallback);
            il.Emit(OpCodes.Pop);
            il.Emit(defaultOnNull ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            return (Func<object, bool>)dm.CreateDelegate(typeof(Func<object, bool>));
        }

        public static bool ReadRawLevelEconomyState(out RawLevelEconomyState s)
        {
            s = default;
            object ls = CurrentLevelState;
            if (ls == null) return false;
            EnsureFastEconomyPerfDelegates();
            var fast = _fastReadEconomy;
            if (fast != null)
            {
                fast(ls, out s);
                return true;
            }
            try
            {
                s.Wood = (int)_fLsWood.GetValue(ls);
                s.Stone = (int)_fLsStone.GetValue(ls);
                s.Iron = (int)_fLsIron.GetValue(ls);
                s.Oil = (int)_fLsOil.GetValue(ls);
                s.Gold = (int)_fLsGold.GetValue(ls);
                s.ResourceStorage = (int)_fLsStorage.GetValue(ls);
                s.FoodSupply = (int)_fLsFoodSup.GetValue(ls);
                s.WorkersSupply = (int)_fLsWorkSup.GetValue(ls);
                s.EnergySupply = (int)_fLsEngSup.GetValue(ls);
                s.FoodNeeded = (int)_fLsFoodNeed.GetValue(ls);
                s.WorkersNeeded = (int)_fLsWorkNeed.GetValue(ls);
                s.EnergyNeeded = (int)_fLsEngNeed.GetValue(ls);
                s.Colonists = (int)_fLsColonists.GetValue(ls);
                s.GoldByCc = (int)_fLsGoldByCc.GetValue(ls);
                s.TotalStock = (int)_fLsTotalStock.GetValue(ls);

                s.ExtraFood = _propLevelStateExtraFood != null ? (int)_propLevelStateExtraFood.GetValue(ls) : 0;
                s.ExtraWorkers = _propLevelStateExtraWorkers != null ? (int)_propLevelStateExtraWorkers.GetValue(ls) : 0;
                s.ExtraEnergy = _pLsExtraEnergy != null ? (int)_pLsExtraEnergy.GetValue(ls) : 0;
                s.FoodReserved = (int)_pLsFoodRes.GetValue(ls);
                s.WorkersReserved = (int)_pLsWorkRes.GetValue(ls);
                s.EnergyReserved = (int)_pLsEngRes.GetValue(ls);
                s.WoodProd = (int)_pLsWoodProd.GetValue(ls);
                s.StoneProd = (int)_pLsStoneProd.GetValue(ls);
                s.IronProd = (int)_pLsIronProd.GetValue(ls);
                s.OilProd = (int)_pLsOilProd.GetValue(ls);
                s.GoldProd = (int)_pLsGoldProd.GetValue(ls);
                s.WoodProdRes = (int)_pLsWoodProdRes.GetValue(ls);
                s.StoneProdRes = (int)_pLsStoneProdRes.GetValue(ls);
                s.IronProdRes = (int)_pLsIronProdRes.GetValue(ls);
                s.OilProdRes = (int)_pLsOilProdRes.GetValue(ls);
                s.NegGoldTurns = (int)_pLsNegGoldTurns.GetValue(ls);
                s.NegFoodTurns = (int)_pLsNegFoodTurns.GetValue(ls);
                s.NMarkets = (int)_pLsNMarkets.GetValue(ls);
                s.MaxGoldExport = (int)_pLsMaxGoldExport.GetValue(ls);
                s.MaxColonists = (int)_pLsMaxColonists.GetValue(ls);
                s.ArmyGold = (int)_pLsArmyGold.GetValue(ls);
                s.ArmyFoodPen = (int)_pLsArmyFoodPen.GetValue(ls);
                s.StructGold = (int)_pLsStructGold.GetValue(ls);
                s.GoldPerColonist = (float)_pLsGoldPerCol.GetValue(ls);
                s.ShowFullMap = _pLsShowFullMap != null && (bool)_pLsShowFullMap.GetValue(ls);
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] ReadRawLevelEconomyState failed: {ex.Message}");
                return false;
            }
        }

        public static void WriteRawLevelEconomyState(in RawLevelEconomyState s)
        {
            object ls = CurrentLevelState;
            if (ls == null) return;
            EnsureFastEconomyPerfDelegates();
            var fast = _fastWriteEconomy;
            if (fast != null)
            {
                fast(ls, in s);
                return;
            }
            try
            {
                _fLsWood.SetValue(ls, s.Wood);
                _fLsStone.SetValue(ls, s.Stone);
                _fLsIron.SetValue(ls, s.Iron);
                _fLsOil.SetValue(ls, s.Oil);
                _fLsGold.SetValue(ls, s.Gold);
                _fLsStorage.SetValue(ls, s.ResourceStorage);
                _fLsFoodSup.SetValue(ls, s.FoodSupply);
                _fLsWorkSup.SetValue(ls, s.WorkersSupply);
                _fLsEngSup.SetValue(ls, s.EnergySupply);
                _fLsFoodNeed.SetValue(ls, s.FoodNeeded);
                _fLsWorkNeed.SetValue(ls, s.WorkersNeeded);
                _fLsEngNeed.SetValue(ls, s.EnergyNeeded);
                _fLsColonists.SetValue(ls, s.Colonists);
                _fLsGoldByCc.SetValue(ls, s.GoldByCc);
                _fLsTotalStock.SetValue(ls, s.TotalStock);

                _propLevelStateExtraFood?.SetValue(ls, s.ExtraFood);
                _propLevelStateExtraWorkers?.SetValue(ls, s.ExtraWorkers);
                _pLsExtraEnergy?.SetValue(ls, s.ExtraEnergy);
                _pLsFoodRes.SetValue(ls, s.FoodReserved);
                _pLsWorkRes.SetValue(ls, s.WorkersReserved);
                _pLsEngRes.SetValue(ls, s.EnergyReserved);
                _pLsWoodProd.SetValue(ls, s.WoodProd);
                _pLsStoneProd.SetValue(ls, s.StoneProd);
                _pLsIronProd.SetValue(ls, s.IronProd);
                _pLsOilProd.SetValue(ls, s.OilProd);
                _pLsGoldProd.SetValue(ls, s.GoldProd);
                _pLsWoodProdRes.SetValue(ls, s.WoodProdRes);
                _pLsStoneProdRes.SetValue(ls, s.StoneProdRes);
                _pLsIronProdRes.SetValue(ls, s.IronProdRes);
                _pLsOilProdRes.SetValue(ls, s.OilProdRes);
                _pLsNegGoldTurns.SetValue(ls, s.NegGoldTurns);
                _pLsNegFoodTurns.SetValue(ls, s.NegFoodTurns);
                _pLsNMarkets.SetValue(ls, s.NMarkets);
                _pLsMaxGoldExport.SetValue(ls, s.MaxGoldExport);
                _pLsMaxColonists.SetValue(ls, s.MaxColonists);
                _pLsArmyGold.SetValue(ls, s.ArmyGold);
                _pLsArmyFoodPen.SetValue(ls, s.ArmyFoodPen);
                _pLsStructGold.SetValue(ls, s.StructGold);
                _pLsGoldPerCol.SetValue(ls, s.GoldPerColonist);
                if (_pLsShowFullMap != null) _pLsShowFullMap.SetValue(ls, s.ShowFullMap);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] WriteRawLevelEconomyState failed: {ex.Message}");
            }
        }

        public static Dictionary<ulong, int> GetLevelBonusTemplatesDict()
        {
            object ls = CurrentLevelState;
            return ls != null ? _pLsBonusTemplates?.GetValue(ls) as Dictionary<ulong, int> : null;
        }

        public static void SetLevelBonusTemplatesDict(Dictionary<ulong, int> dict)
        {
            object ls = CurrentLevelState;
            if (ls != null && dict != null)
                _pLsBonusTemplates?.SetValue(ls, dict);
        }

        public static Dictionary<int, int> GetLevelOnlyOneCommandsDict()
        {
            object ls = CurrentLevelState;
            return ls != null ? _pLsOnlyOneCmds?.GetValue(ls) as Dictionary<int, int> : null;
        }

        public static void SetLevelOnlyOneCommandsDict(Dictionary<int, int> dict)
        {
            object ls = CurrentLevelState;
            if (ls != null && dict != null)
                _pLsOnlyOneCmds?.SetValue(ls, dict);
        }

        public static void SetLevelStateExtraStats(int extraFood, int extraWorkers, int extraEnergy)
        {
            object ls = CurrentLevelState;
            if (ls == null) return;
            _propLevelStateExtraFood?.SetValue(ls, extraFood);
            _propLevelStateExtraWorkers?.SetValue(ls, extraWorkers);
            _pLsExtraEnergy?.SetValue(ls, extraEnergy);
        }

        public static void GetLevelStateExtraStats(out int extraFood, out int extraWorkers, out int extraEnergy)
        {
            object ls = CurrentLevelState;
            if (ls == null) { extraFood = extraWorkers = extraEnergy = 0; return; }
            extraFood = _propLevelStateExtraFood != null ? (int)_propLevelStateExtraFood.GetValue(ls) : 0;
            extraWorkers = _propLevelStateExtraWorkers != null ? (int)_propLevelStateExtraWorkers.GetValue(ls) : 0;
            extraEnergy = _pLsExtraEnergy != null ? (int)_pLsExtraEnergy.GetValue(ls) : 0;
        }

        public static object GetLevelStateCachedCurrentCC()
        {
            object ls = CurrentLevelState;
            return ls != null ? _pLsCurrentCc?.GetValue(ls) : null;
        }

        public static void SetLevelStateShowFullMap(bool show)
        {
            var fast = _fastSetShowFullMap;
            if (fast != null)
            {
                fast(show);
                return;
            }
            object ls = CurrentLevelState;
            if (ls != null && _pLsShowFullMap != null)
                _pLsShowFullMap.SetValue(ls, show);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public static bool GetLevelStateShowFullMap()
        {
            var fast = _fastGetShowFullMap;
            if (fast != null) return fast();
            object ls = CurrentLevelState;
            return ls != null && _pLsShowFullMap != null && (bool)_pLsShowFullMap.GetValue(ls);
        }

        public static bool TryGetLevelStateEnergyFree(out int freeEnergy)
        {
            var fast = _fastGetEnergyFree;
            if (fast != null && CurrentLevelState != null)
            {
                freeEnergy = fast();
                return true;
            }
            freeEnergy = 0;
            return false;
        }

        public static void CallLevelStateRecalculate()
        {
            object ls = CurrentLevelState;
            if (ls != null)
            {
                if (Determinism.LockstepClock.IsDeterministicModeActive
                    && !Determinism.LockstepClock.LoadingLevel
                    && !Sync.CoopSessionManager.IsMultiFactionActive)
                {
                    InvalidateAllBuildingsEnhancerCache();
                }
                _mLsRecalculate?.Invoke(ls, null);
                if (!Sync.CoopSessionManager.IsMultiFactionActive)
                    Sync.CoopTechManager.ApplyArchonHalfOilAdjustmentAfterVanillaRecalc();
            }
        }

        private static MethodInfo _methodTrainReserve;
        private static MethodInfo _methodTrainUnreserve;
        private static FieldInfo _fieldBuildingEnhancerCacheIter;
        private static bool _enhancerCacheFieldChecked;

        private sealed class CachedBuildingEnhancers
        {
            public Rectangle CellArea;
            public object ListObj;
        }

        private static readonly object _enhancerStateLock = new object();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, bool> _canEnhanceByType =
            new System.Collections.Concurrent.ConcurrentDictionary<Type, bool>();
        private static readonly Dictionary<ulong, CachedBuildingEnhancers> _simEnhancerPerBuildingCache =
            new Dictionary<ulong, CachedBuildingEnhancers>(256);
        private static readonly List<DXEntity> _simEnhancerWorkList = new List<DXEntity>(16);
        private static DXEntity[] _enhancerSnapshot = Array.Empty<DXEntity>();
        private static volatile bool _enhancersDirty = true;

        [ThreadStatic]
        private static IList _tlsEnhancerScratchList;
        [ThreadStatic]
        private static List<Type> _tlsSeenEnhancerTypes;

        private static bool IsEnhancerBuildingType(Type t)
        {
            if (t == null) return false;
            if (_canEnhanceByType.TryGetValue(t, out bool cached))
                return cached;
            bool val = false;
            try
            {
                DXEntity template = GetCanonicalTemplateEntity(t);
                object dp = template != null ? GetEntityDefaultParamsBoxed(template) : null;
                if (dp != null && _pDefCanEnhance != null)
                    val = (bool)_pDefCanEnhance.GetValue(dp);
            }
            catch { val = false; }
            _canEnhanceByType[t] = val;
            return val;
        }

        public static void MarkEnhancersDirty(DXEntity maybeBuilding = null)
        {
            if (maybeBuilding == null || IsEnhancerBuildingType(maybeBuilding.GetType()))
                _enhancersDirty = true;
        }

        public static void ResetDeterministicEnhancerCache()
        {
            lock (_enhancerStateLock)
            {
                _simEnhancerPerBuildingCache.Clear();
                _simEnhancerWorkList.Clear();
                _enhancerSnapshot = Array.Empty<DXEntity>();
                _enhancersDirty = true;
            }
        }

        private static IList CreateTypedBuildingList(int capacity)
        {
            EnsureFastEconomyPerfDelegates();
            if (_fastCreateBuildingList != null)
                return _fastCreateBuildingList(capacity);
            return TypeBuilding != null
                ? (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(TypeBuilding), capacity)
                : null;
        }

        private static Rectangle GetBuildingEnhancerCellArea(DXEntity bldg)
        {
            EnsureFastEconomyPerfDelegates();
            if (_fastGetBldgEnhancerCellArea != null)
                return _fastGetBldgEnhancerCellArea(bldg);
            return _pBldgEnhancerCellArea != null ? (Rectangle)_pBldgEnhancerCellArea.GetValue(bldg) : bldg.CellArea;
        }

        private static void EnsureDeterministicEnhancersFresh()
        {
            if (!_enhancersDirty) return;

            var game = DXGame.Current;
            if (game == null || TypeBuilding == null) return;

            lock (_enhancerStateLock)
            {
                if (!_enhancersDirty) return;

                _simEnhancerWorkList.Clear();
                foreach (var ent in game.EntitiesOfType(TypeBuilding))
                {
                    if (ent == null || ent.Disposed || !IsPlayerEntity(ent)) continue;
                    if (!IsEnhancerBuildingType(ent.GetType())) continue;
                    if (!IsEntityEnabled(ent) || IsBuildingInfected(ent)) continue;
                    _simEnhancerWorkList.Add(ent);
                }
                if (_simEnhancerWorkList.Count > 1)
                    _simEnhancerWorkList.Sort(CompareEntitiesDeterministically);

                _enhancerSnapshot = _simEnhancerWorkList.Count == 0
                    ? Array.Empty<DXEntity>()
                    : _simEnhancerWorkList.ToArray();
                _simEnhancerPerBuildingCache.Clear();
                _enhancersDirty = false;

                if (!Sync.CoopSessionManager.IsMultiFactionActive)
                    CallLevelStateSetEnhancerBuildings(_simEnhancerWorkList);
            }
        }

        /// <summary>
        /// Deterministic replacement for Building.UnderEnhancerBuilding during lockstep simulation
        /// and multiplayer sessions. Eliminates render-frame (Render_Iteration >> 4) cache lag,
        /// sorts enhancers deterministically by Entity.ID, keeps Archon enhancers fresh even while
        /// minimized/fast-forwarding, and scopes Multi-Faction 8h generator lookups to the building owner.
        /// </summary>
        public static bool TryGetUnderEnhancerBuildingsDeterministic(DXEntity building, out object result)
        {
            result = null;
            if (building == null || CurrentLevelState == null || TypeBuilding == null)
                return false;
            if (!Determinism.LockstepClock.IsDeterministicModeActive || Determinism.LockstepClock.LoadingLevel)
                return false;
            if (Sync.CoopSessionManager.IsMultiFactionActive
                && Sync.FactionContextManager.IsInitialized
                && Sync.FactionContextManager.InRecalculateAll)
            {
                return false;
            }

            EnsureFastEconomyPerfDelegates();
            if (_emptyBuildingArray == null)
                _emptyBuildingArray = Array.CreateInstance(TypeBuilding, 0);

            bool onSimThread = Determinism.LockstepClock.IsSimulationThreadActive
                || Determinism.LockstepClock.LogicThreadId == 0;

            if (onSimThread)
                EnsureDeterministicEnhancersFresh();

            DXEntity[] snap = _enhancerSnapshot;
            if (snap == null || snap.Length == 0)
            {
                result = _emptyBuildingArray;
                return true;
            }

            bool multiFaction = Sync.CoopSessionManager.IsMultiFactionActive && Sync.FactionContextManager.IsInitialized;
            byte targetOwner = 0;
            if (multiFaction && onSimThread)
                targetOwner = Sync.FactionOwnershipTracker.ResolveOrAssignOwner(building);

            Rectangle cellArea = building.CellArea;

            if (!multiFaction && onSimThread && building.InScene && building.ID != 0UL)
            {
                if (_simEnhancerPerBuildingCache.TryGetValue(building.ID, out var cached)
                    && cached.CellArea == cellArea)
                {
                    result = cached.ListObj;
                    return true;
                }

                IList matched = CreateTypedBuildingList(4);
                var seenTypes = _tlsSeenEnhancerTypes ?? (_tlsSeenEnhancerTypes = new List<Type>(4));
                seenTypes.Clear();
                for (int i = 0; i < snap.Length; i++)
                {
                    var enh = snap[i];
                    if (enh == null || enh.Disposed) continue;
                    if (!GetBuildingEnhancerCellArea(enh).Contains(cellArea)) continue;
                    Type et = enh.GetType();
                    if (!seenTypes.Contains(et))
                    {
                        seenTypes.Add(et);
                        matched.Add(enh);
                    }
                }
                object cachedObj = matched.Count == 0 ? _emptyBuildingArray : (object)matched;
                _simEnhancerPerBuildingCache[building.ID] = new CachedBuildingEnhancers
                {
                    CellArea = cellArea,
                    ListObj = cachedObj
                };
                result = cachedObj;
                return true;
            }

            IList scratch = _tlsEnhancerScratchList;
            if (scratch == null)
            {
                scratch = CreateTypedBuildingList(4);
                _tlsEnhancerScratchList = scratch;
            }
            else
            {
                scratch.Clear();
            }

            var tlsTypes = _tlsSeenEnhancerTypes ?? (_tlsSeenEnhancerTypes = new List<Type>(4));
            tlsTypes.Clear();

            for (int i = 0; i < snap.Length; i++)
            {
                var enh = snap[i];
                if (enh == null || enh.Disposed) continue;
                if (targetOwner != 0)
                {
                    byte enhOwner = Sync.FactionOwnershipTracker.ResolveOrAssignOwner(enh);
                    if (enhOwner != targetOwner) continue;
                }
                if (!GetBuildingEnhancerCellArea(enh).Contains(cellArea)) continue;
                Type et = enh.GetType();
                if (!tlsTypes.Contains(et))
                {
                    tlsTypes.Add(et);
                    scratch.Add(enh);
                }
            }
            result = scratch.Count == 0 ? _emptyBuildingArray : (object)scratch;
            return true;
        }

        /// <summary>
        /// Invalidates Building's cached Render_Iteration>>4 enhancer-building stamp (#=zlFi$Ybidu8UdzEFiptU0xNuJEJ7o)
        /// so Building.UnderEnhancerBuilding recomputes deterministically on simulation ticks rather than lagging by local render FPS.
        /// </summary>
        public static void InvalidateBuildingEnhancerCache(DXEntity building)
        {
            if (building == null || TypeBuilding == null) return;
            EnsureFastEconomyPerfDelegates();
            if (_fastSetBldgEnhancerCacheIter != null)
            {
                _fastSetBldgEnhancerCacheIter(building, -1);
                return;
            }
            if (!_enhancerCacheFieldChecked)
            {
                _enhancerCacheFieldChecked = true;
                _fieldBuildingEnhancerCacheIter = TypeBuilding.GetField(ObfuscatedSymbols.Field_Building_EnhancerCacheIter,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            if (_fieldBuildingEnhancerCacheIter != null && TypeBuilding.IsInstanceOfType(building))
                _fieldBuildingEnhancerCacheIter.SetValue(building, -1);
        }

        public static void InvalidateAllBuildingsEnhancerCache()
        {
            MarkEnhancersDirty();
            var game = DXGame.Current;
            if (game == null || TypeBuilding == null) return;
            EnsureFastEconomyPerfDelegates();
            var fastSet = _fastSetBldgEnhancerCacheIter;
            if (fastSet != null)
            {
                foreach (var ent in game.EntitiesOfType(TypeBuilding))
                {
                    if (ent != null && !ent.Disposed)
                        fastSet(ent, -1);
                }
                return;
            }
            if (!_enhancerCacheFieldChecked)
            {
                _enhancerCacheFieldChecked = true;
                _fieldBuildingEnhancerCacheIter = TypeBuilding.GetField(ObfuscatedSymbols.Field_Building_EnhancerCacheIter,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            if (_fieldBuildingEnhancerCacheIter == null) return;
            foreach (var ent in game.EntitiesOfType(TypeBuilding))
            {
                if (ent != null && !ent.Disposed)
                    _fieldBuildingEnhancerCacheIter.SetValue(ent, -1);
            }
        }

        public static bool ApplyLevelReservationDeltas(
            int dFoodRes, int dWorkRes, int dEngRes,
            int dWoodProdRes, int dStoneProdRes, int dIronProdRes, int dOilProdRes)
        {
            if (dFoodRes == 0 && dWorkRes == 0 && dEngRes == 0
                && dWoodProdRes == 0 && dStoneProdRes == 0 && dIronProdRes == 0 && dOilProdRes == 0)
            {
                return false;
            }
            if (!ReadRawLevelEconomyState(out var s)) return false;
            s.FoodReserved = Math.Max(0, s.FoodReserved + dFoodRes);
            s.WorkersReserved = Math.Max(0, s.WorkersReserved + dWorkRes);
            s.EnergyReserved = Math.Max(0, s.EnergyReserved + dEngRes);
            s.WoodProdRes = Math.Max(0, s.WoodProdRes + dWoodProdRes);
            s.StoneProdRes = Math.Max(0, s.StoneProdRes + dStoneProdRes);
            s.IronProdRes = Math.Max(0, s.IronProdRes + dIronProdRes);
            s.OilProdRes = Math.Max(0, s.OilProdRes + dOilProdRes);
            WriteRawLevelEconomyState(in s);
            return true;
        }

        public static void CallLevelStateSetEnhancerBuildings(IList buildings)
        {
            object ls = CurrentLevelState;
            if (ls == null || _mLsSetEnhancerBuildings == null || TypeBuilding == null) return;
            try
            {
                var typedList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(TypeBuilding));
                if (buildings != null)
                {
                    for (int i = 0; i < buildings.Count; i++)
                    {
                        if (TypeBuilding.IsInstanceOfType(buildings[i]))
                            typedList.Add(buildings[i]);
                    }
                }
                _mLsSetEnhancerBuildings.Invoke(ls, new object[] { typedList });
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] SetEnhancerBuildings failed: {ex.Message}");
            }
        }

        public static float GetLevelSellFactor(int resourceIndex)
        {
            object ls = CurrentLevelState;
            if (ls == null) return 0f;
            try
            {
                switch (resourceIndex)
                {
                    case 0: return _mLsSellWood != null ? (float)_mLsSellWood.Invoke(ls, null) : 0f;
                    case 1: return _mLsSellStone != null ? (float)_mLsSellStone.Invoke(ls, null) : 0f;
                    case 2: return _mLsSellIron != null ? (float)_mLsSellIron.Invoke(ls, null) : 0f;
                    case 3: return _mLsSellOil != null ? (float)_mLsSellOil.Invoke(ls, null) : 0f;
                    default: return 0f;
                }
            }
            catch { return 0f; }
        }

        public static void AddLevelGoldDirect(int delta)
        {
            object ls = CurrentLevelState;
            if (ls != null) _mLsAddGoldDirect?.Invoke(ls, new object[] { delta });
        }

        public static void AddLevelResourceWithMarket(int resType, int delta)
        {
            object ls = CurrentLevelState;
            if (ls == null || delta == 0) return;
            switch (resType)
            {
                case 0: _mLsAddGoldDirect?.Invoke(ls, new object[] { delta }); break;
                case 1: _mLsAddWoodMarket?.Invoke(ls, new object[] { delta }); break;
                case 2: _mLsAddStoneMarket?.Invoke(ls, new object[] { delta }); break;
                case 3: _mLsAddIronMarket?.Invoke(ls, new object[] { delta }); break;
                case 4: _mLsAddOilMarket?.Invoke(ls, new object[] { delta }); break;
            }
        }

        public static void UnlockOnlyOneCommandById(int commandId, bool incrementIfPresent = false)
        {
            object ls = CurrentLevelState;
            if (ls == null || commandId == 0) return;
            var dict = GetLevelOnlyOneCommandsDict();
            if (dict == null) return;
            if (incrementIfPresent)
            {
                dict.TryGetValue(commandId, out int cur);
                dict[commandId] = Math.Max(0, cur) + 1;
            }
            else if (!dict.ContainsKey(commandId))
            {
                dict[commandId] = 1;
            }
        }

        public static void AddOnlyOneCommandExecuted(object techCmd)
        {
            object ls = CurrentLevelState;
            if (ls == null || techCmd == null) return;
            if (_mLsAddOnlyOne != null)
            {
                try
                {
                    _mLsAddOnlyOne.Invoke(ls, new object[] { techCmd, true });
                    return;
                }
                catch { }
            }
            int cmdId = GetCommandId(techCmd);
            if (cmdId != 0)
                UnlockOnlyOneCommandById(cmdId, incrementIfPresent: true);
        }

        public static bool IsOnlyOneCommandUnlocked(object cmd)
        {
            object ls = CurrentLevelState;
            if (ls == null || cmd == null || _mLsHasOnlyOne == null) return false;
            try { return (bool)_mLsHasOnlyOne.Invoke(ls, new[] { cmd }); }
            catch { return false; }
        }

        public static object GetCommandByType(Type cmdType)
        {
            if (cmdType == null) return null;
            return GetCommandGeneric(cmdType);
        }

        public static void RefreshCommandPanelNow()
        {
            try
            {
                object sys = LevelSystemInstance;
                if (sys != null) _methodLevelSysRefreshCmdPanel?.Invoke(sys, null);
            }
            catch { }
        }

        public static void PlayLocalSoundEffect(string soundId)
        {
            // Keep silent/safe fallback when audio singleton isn't needed.
        }

        public static bool TryGetCommandResourcesCost(object cmd, object executorEntity, out int gold, out int wood, out int stone, out int iron, out int oil, out int food, out int workers, out int energy)
        {
            gold = wood = stone = iron = oil = food = workers = energy = 0;
            if (cmd == null || _mCmdGetCost == null) return false;
            try
            {
                object res = _mCmdGetCost.Invoke(cmd, new[] { executorEntity });
                if (res == null) return false;
                ReadResourcesCostBoxed(res, out gold, out wood, out stone, out iron, out oil, out food, out workers, out energy);
                return true;
            }
            catch { return false; }
        }

        public static bool TryGetEntityResourcesCost(Type entityType, out int gold, out int wood, out int stone, out int iron, out int oil, out int food, out int workers, out int energy)
        {
            gold = wood = stone = iron = oil = food = workers = energy = 0;
            if (entityType == null || _mResCostForType == null) return false;
            try
            {
                object res;
                lock (VoucherCostSwapLock)
                {
                    res = _mResCostForType.Invoke(null, new object[] { entityType });
                }
                if (res == null) return false;
                ReadResourcesCostBoxed(res, out gold, out wood, out stone, out iron, out oil, out food, out workers, out energy);
                return true;
            }
            catch { return false; }
        }

        public static bool TryGetEntityInstanceResourcesCost(DXEntity entity, out int gold, out int wood, out int stone, out int iron, out int oil, out int food, out int workers, out int energy)
        {
            gold = wood = stone = iron = oil = food = workers = energy = 0;
            if (entity == null || _mResCostForEntity == null) return false;
            try
            {
                object res = _mResCostForEntity.Invoke(null, new object[] { entity });
                if (res == null) return false;
                ReadResourcesCostBoxed(res, out gold, out wood, out stone, out iron, out oil, out food, out workers, out energy);
                return true;
            }
            catch { return false; }
        }

        public static bool ProbeWonderBuildAtCell(Type buildingType, object executorCc, int cellX, int cellY, out Dictionary<string, object> result)
        {
            result = new Dictionary<string, object>();
            if (buildingType == null)
            {
                result["error"] = "buildingType null";
                return false;
            }

            object buildCmd = GetBuildCommandForType(buildingType);
            DXEntity tmpl = DXGame.Current?.GetEntityFromType(buildingType) as DXEntity;
            if (buildCmd == null || tmpl == null)
            {
                result["error"] = "missing buildCmd or template";
                return false;
            }

            // 1. Evaluate Build command visibility, executability, tooltip Help, and GetCost.
            bool vis = _methodIsVisibleCmd == null || (bool)_methodIsVisibleCmd.Invoke(buildCmd, new[] { executorCc });
            bool canExec = _methodCanExecuteCmd == null || (bool)_methodCanExecuteCmd.Invoke(buildCmd, new[] { executorCc });
            string helpErr = null;
            if (_mCmdGetHelp != null)
            {
                object helpObj = _mCmdGetHelp.Invoke(buildCmd, new[] { executorCc });
                if (helpObj != null)
                    helpErr = _pHelpError?.GetValue(helpObj) as string;
            }

            TryGetCommandResourcesCost(buildCmd, executorCc, out int cg, out int cw, out int cs, out int ci, out int co, out int cf, out int ck, out int ce);
            TryGetEntityInstanceResourcesCost(tmpl, out int eg, out int ew, out int es, out int ei, out int eo, out int ef, out int ek, out int ee);

            // 2. Simulate OCellAreaCursor.#=zwffgY1s() preview placement check (with #=z0o_eM4o= = buildCmd).
            bool canPlaceAtCenter = true;
            bool canPlaceCells = CanPlaceBuildingAtTarget(buildingType, new PointF(cellX, cellY), new SizeF(tmpl.CellSize.Width, tmpl.CellSize.Height), new PointF(cellX, cellY));
            string bannerError = null;
            object lvlSys = LevelSystemInstance;
            if (lvlSys != null && _methodEntityCanPlaceAtCenter != null && _fieldLevelSysPendingCmd != null)
            {
                object origCmd = _fieldLevelSysPendingCmd.GetValue(lvlSys);
                object origBanner = _fEntityPlaceErrorMsg?.GetValue(null);
                PointF origPos = tmpl.Position;
                SizeF origSize = tmpl.Size;
                Point origCell = tmpl.Cell;
                try
                {
                    _fieldLevelSysPendingCmd.SetValue(lvlSys, buildCmd);
                    _fEntityPlaceErrorMsg?.SetValue(null, null);
                    Rectangle rect = ResolveBuildCellArea(tmpl, new PointF(cellX, cellY), new SizeF(tmpl.CellSize.Width, tmpl.CellSize.Height), new PointF(cellX, cellY));
                    if (rect.Width > 0 && rect.Height > 0)
                        tmpl.CellArea = rect;
                    canPlaceAtCenter = (bool)_methodEntityCanPlaceAtCenter.Invoke(tmpl, new object[] { cellX, cellY });
                    bannerError = _fEntityPlaceErrorMsg?.GetValue(null) as string;
                }
                finally
                {
                    tmpl.Size = origSize;
                    tmpl.Position = origPos;
                    tmpl.Cell = origCell;
                    _methodEntityUpdateCellPosition?.Invoke(tmpl, null);
                    _fieldLevelSysPendingCmd.SetValue(lvlSys, origCmd);
                    _fEntityPlaceErrorMsg?.SetValue(null, origBanner);
                }
            }

            result["visible"] = vis;
            result["canExecute"] = canExec;
            result["helpError"] = helpErr;
            result["cmdCost"] = new Dictionary<string, object> { ["gold"] = cg, ["wood"] = cw, ["stone"] = cs, ["iron"] = ci, ["oil"] = co, ["food"] = cf, ["workers"] = ck, ["energy"] = ce };
            result["entityInstanceCost"] = new Dictionary<string, object> { ["gold"] = eg, ["wood"] = ew, ["stone"] = es, ["iron"] = ei, ["oil"] = eo, ["food"] = ef, ["workers"] = ek, ["energy"] = ee };
            result["canPlaceAtCenter"] = canPlaceAtCenter;
            result["canPlaceCells"] = canPlaceCells;
            result["bannerError"] = bannerError;
            return true;
        }

        public static void ReadResourcesCostBoxed(object res, out int gold, out int wood, out int stone, out int iron, out int oil, out int food, out int workers, out int energy)
        {
            gold = _pResGold != null ? (int)_pResGold.GetValue(res) : 0;
            wood = _pResWood != null ? (int)_pResWood.GetValue(res) : 0;
            stone = _pResStone != null ? (int)_pResStone.GetValue(res) : 0;
            iron = _pResIron != null ? (int)_pResIron.GetValue(res) : 0;
            oil = _pResOil != null ? (int)_pResOil.GetValue(res) : 0;
            food = _pResFood != null ? (int)_pResFood.GetValue(res) : 0;
            workers = _pResWorkers != null ? (int)_pResWorkers.GetValue(res) : 0;
            energy = _pResEnergy != null ? (int)_pResEnergy.GetValue(res) : 0;
        }

        public static object WriteResourcesCostBoxed(object templateCost, int gold, int wood, int stone, int iron, int oil, int food, int workers, int energy)
        {
            object box = templateCost ?? Activator.CreateInstance(TypeZXResourcesCost);
            _pResGold?.SetValue(box, gold);
            _pResWood?.SetValue(box, wood);
            _pResStone?.SetValue(box, stone);
            _pResIron?.SetValue(box, iron);
            _pResOil?.SetValue(box, oil);
            _pResFood?.SetValue(box, food);
            _pResWorkers?.SetValue(box, workers);
            _pResEnergy?.SetValue(box, energy);
            return box;
        }

        public static object GetEntityDefaultParamsBoxed(DXEntity entity)
        {
            if (entity == null) return null;
            EnsureFastEconomyPerfDelegates();
            var fast = _fastGetEntityDefaultParams;
            if (fast != null) return fast(entity);
            if (_methodEntityGetDefaultParams == null) return null;
            try { return _methodEntityGetDefaultParams.Invoke(entity, null); } catch { return null; }
        }

        private static PropertyInfo _propZxCurrentAttackRange;

        public static object GetEntityDefaultParamsObject(DXEntity entity) => GetEntityDefaultParamsBoxed(entity);

        public static float GetEntityAttackRangeApprox(DXEntity entity)
        {
            if (entity == null || entity.Disposed) return 1.5f;
            try
            {
                if (_propZxCurrentAttackRange == null && TypeZXEntity != null)
                    _propZxCurrentAttackRange = AccessTools.Property(TypeZXEntity, "CurrentAttackRange");
                if (_propZxCurrentAttackRange != null && TypeZXEntity != null && TypeZXEntity.IsInstanceOfType(entity))
                {
                    float r = Convert.ToSingle(_propZxCurrentAttackRange.GetValue(entity, null));
                    if (!float.IsNaN(r) && !float.IsInfinity(r) && r > 0.1f)
                        return r;
                }
            }
            catch { }
            return TypeZombieGiant != null && TypeZombieGiant.IsInstanceOfType(entity) ? 1.8f : 1.4f;
        }

        public static bool IsCommandCenterTelescopeEnabled(DXEntity cc)
        {
            if (cc == null || _pCcTelescopeEnabled == null) return false;
            try { return (bool)_pCcTelescopeEnabled.GetValue(cc); } catch { return false; }
        }

        public static bool GetBuildingDisabledManually(DXEntity bldg)
        {
            if (bldg == null) return false;
            EnsureFastEconomyPerfDelegates();
            var fast = _fastGetBldgDisabledManual;
            if (fast != null) return fast(bldg);
            if (_pBldgDisabledManual == null) return false;
            try { return (bool)_pBldgDisabledManual.GetValue(bldg); } catch { return false; }
        }

        public static bool GetBuildingCanSupplyResources(DXEntity bldg)
        {
            if (bldg == null) return false;
            EnsureFastEconomyPerfDelegates();
            var fast = _fastGetBldgCanSupply;
            if (fast != null) return fast(bldg);
            if (_pBldgCanSupply == null) return false;
            try { return (bool)_pBldgCanSupply.GetValue(bldg); } catch { return false; }
        }

        public static void ReadBuildingTotals(DXEntity bldg, out int foodSup, out int workSup, out int engSup, out int woodSup, out int stoneSup, out int ironSup, out int oilSup, out int goldSup, out int foodNeed)
        {
            EnsureFastEconomyPerfDelegates();
            var fast = _fastReadBldgTotals;
            if (fast != null && bldg != null)
            {
                fast(bldg, out foodSup, out workSup, out engSup, out woodSup, out stoneSup, out ironSup, out oilSup, out goldSup, out foodNeed);
                return;
            }
            foodSup = (int)_pBldgTotalFoodSup.GetValue(bldg);
            workSup = (int)_pBldgTotalWorkSup.GetValue(bldg);
            engSup = (int)_pBldgTotalEngSup.GetValue(bldg);
            woodSup = (int)_pBldgTotalWoodSup.GetValue(bldg);
            stoneSup = (int)_pBldgTotalStoneSup.GetValue(bldg);
            ironSup = (int)_pBldgTotalIronSup.GetValue(bldg);
            oilSup = (int)_pBldgTotalOilSup.GetValue(bldg);
            goldSup = (int)_pBldgTotalGoldSup.GetValue(bldg);
            foodNeed = (int)_pBldgTotalFoodNeed.GetValue(bldg);
        }

        public static void ScaleBuildingCachedEnergySupply(DXEntity bldg, int numerator, int denominator)
        {
            if (bldg == null || _fBldgResCost == null || _pResEnergy == null) return;
            try
            {
                object cost = _fBldgResCost.GetValue(bldg);
                if (cost == null) return;
                int baseEng = (int)_pResEnergy.GetValue(cost);
                int scaled = (baseEng * numerator) / denominator;
                _pResEnergy.SetValue(cost, scaled);
                _fBldgResCost.SetValue(bldg, cost);
            }
            catch { }
        }

        public static void ReadDefaultParamsStats(
            object dp,
            out bool canEnhance, out float resGenTime, out bool convertGold,
            out int colonists, out int resStorage, out int goldGen, out float goldPerCol,
            out int foodNeed, out int workNeed, out int engNeed,
            out int woodGen, out int stoneGen, out int ironGen, out int oilGen,
            out int resCollectRadius, out int goldCost, out int level,
            out int maxInstances, out float returnFactor)
        {
            EnsureFastEconomyPerfDelegates();
            var fast = _fastReadDefaultParams;
            if (fast != null && dp != null)
            {
                fast(dp,
                    out canEnhance, out resGenTime, out convertGold,
                    out colonists, out resStorage, out goldGen, out goldPerCol,
                    out foodNeed, out workNeed, out engNeed,
                    out woodGen, out stoneGen, out ironGen, out oilGen,
                    out resCollectRadius, out goldCost, out level,
                    out maxInstances, out returnFactor);
                return;
            }
            canEnhance = (bool)_pDefCanEnhance.GetValue(dp);
            resGenTime = (float)_pDefResGenTime.GetValue(dp);
            convertGold = (bool)_pDefConvertResToGold.GetValue(dp);
            colonists = (int)_pDefColonists.GetValue(dp);
            resStorage = (int)_pDefResStorage.GetValue(dp);
            goldGen = (int)_pDefGoldGen.GetValue(dp);
            goldPerCol = (float)_pDefGoldPerCol.GetValue(dp);
            foodNeed = (int)_pDefFoodNeed.GetValue(dp);
            workNeed = (int)_pDefWorkNeed.GetValue(dp);
            engNeed = (int)_pDefEngNeed.GetValue(dp);
            woodGen = (int)_pDefWoodGen.GetValue(dp);
            stoneGen = (int)_pDefStoneGen.GetValue(dp);
            ironGen = (int)_pDefIronGen.GetValue(dp);
            oilGen = (int)_pDefOilGen.GetValue(dp);
            resCollectRadius = (int)_pDefResCollectRadius.GetValue(dp);
            goldCost = (int)_pDefGoldCost.GetValue(dp);
            level = (int)_pDefLevel.GetValue(dp);
            maxInstances = (int)_pDefMaxInstances.GetValue(dp);
            returnFactor = (float)_pDefReturnFactor.GetValue(dp);
        }

        public static string GetZeroFeeMayorName() => Loc.T("mayor.zerofee_name");

        public static string GetZeroFeeMayorQuote() => Loc.T("mayor.zerofee_quote");

        public static string GetZeroFeeMayorFeatures() => Loc.T("mayor.zerofee_feat");

        public static bool IsMayorActive(object mayorObj)
        {
            EnsureMayorMeta();
            if (mayorObj == null || _pMayorActiveProp == null) return true;
            try { return (bool)_pMayorActiveProp.GetValue(mayorObj); }
            catch { return true; }
        }

        public static void ApplyZeroFeeMayorToRegistry()
        {
            EnsureMayorMeta();
            if (TypeZXMayor == null || _mayorRegistryField == null) return;
            var dict = _mayorRegistryField.GetValue(null) as IDictionary;
            if (dict == null || dict.Contains(Sync.FactionContextManager.CoopMayorZeroFeeId)) return;

            try
            {
                object mayor = Activator.CreateInstance(TypeZXMayor);
                _pMayorIdProp?.SetValue(mayor, Sync.FactionContextManager.CoopMayorZeroFeeId);
                _pMayorNameProp?.SetValue(mayor, GetZeroFeeMayorName());
                _pMayorQuoteProp?.SetValue(mayor, GetZeroFeeMayorQuote());
                _pMayorLevelProp?.SetValue(mayor, 1);
                // Keep inactive until Multi-Faction mode explicitly enables it before mayor selection.
                _pMayorActiveProp?.SetValue(mayor, false);
                _pMayorCustomProp?.SetValue(mayor, false);
                if (_pMayorGenderProp != null)
                    _pMayorGenderProp.SetValue(mayor, Enum.ToObject(_pMayorGenderProp.PropertyType, 0));
                _pMayorExtraGold?.SetValue(mayor, 0);
                _pMayorExtraWood?.SetValue(mayor, 0);
                _pMayorExtraStone?.SetValue(mayor, 0);
                _pMayorExtraIron?.SetValue(mayor, 0);
                _pMayorExtraOil?.SetValue(mayor, 0);
                _pMayorBonusTechs?.SetValue(mayor, Activator.CreateInstance(_pMayorBonusTechs.PropertyType));
                _pMayorBonusEntities?.SetValue(mayor, Activator.CreateInstance(_pMayorBonusEntities.PropertyType));
                dict.Add(Sync.FactionContextManager.CoopMayorZeroFeeId, mayor);
                ModLogger.Info($"[GameBridge] Registered custom 0-fee Mayor '{Sync.FactionContextManager.CoopMayorZeroFeeId}' into ZXMayor registry.");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] Failed to register custom 0-fee Mayor: {ex.Message}");
            }
        }

        public static int GetEntityWorkSupplyFallback(object dp)
        {
            if (dp == null || _pDefWorkSupply == null) return 0;
            return (int)_pDefWorkSupply.GetValue(dp);
        }

        public static void ReadEntityBuildLimits(object dp, out int maxInstances, out int minColonists, out Type buildingRequisite)
        {
            if (dp == null)
            {
                maxInstances = 0;
                minColonists = 0;
                buildingRequisite = null;
                return;
            }
            maxInstances = _pDefMaxInstances != null ? (int)_pDefMaxInstances.GetValue(dp) : 0;
            minColonists = _pDefMinColonists != null ? (int)_pDefMinColonists.GetValue(dp) : 0;
            buildingRequisite = _pDefBuildingRequisite?.GetValue(dp) as Type;
        }

        public static string GetEntityTemplateDisplayName(Type entType)
        {
            if (entType == null) return string.Empty;
            try
            {
                var tmpl = DXGame.Current?.GetEntityFromType(entType) as DXEntity;
                object dp = tmpl != null ? GetEntityDefaultParamsBoxed(tmpl) : null;
                string name = dp != null ? _pDefEntityName?.GetValue(dp) as string : null;
                if (!string.IsNullOrEmpty(name)) return name;
            }
            catch { }
            return entType.Name;
        }

        public static Type GetCommandBuildingRequisite(object cmd)
        {
            if (cmd == null || _mCmdGetDefaultParams == null || _pCmdDefBuildingRequisite == null)
                return null;
            object dp = _mCmdGetDefaultParams.Invoke(cmd, null);
            return dp != null ? _pCmdDefBuildingRequisite.GetValue(dp) as Type : null;
        }

        public static void SetCommandErrorMessage(object cmd, string msg)
        {
            if (cmd == null || _fCmdErrorMsg == null) return;
            _fCmdErrorMsg.SetValue(cmd, msg);
        }

        public static bool HasBuildingOnlyOnceCommandsExecuted(object building)
        {
            if (building == null || _pBldgOnlyOnceCmdsExecuted == null) return false;
            var list = _pBldgOnlyOnceCmdsExecuted.GetValue(building) as System.Collections.ICollection;
            return list != null && list.Count > 0;
        }

        public static void ClearBuildingOnlyOnceCommandsExecuted(object building)
        {
            if (building == null || _pBldgOnlyOnceCmdsExecuted == null) return;
            try
            {
                if (_pBldgOnlyOnceCmdsExecuted.GetValue(building) is System.Collections.IList list)
                    list.Clear();
                else
                    _pBldgOnlyOnceCmdsExecuted.SetValue(building, null);
            }
            catch { }
        }

        internal static MethodInfo FindMinimapColorGetter(Type entityType)
        {
            if (entityType == null) return null;
            const BindingFlags BF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            PropertyInfo prop = entityType.GetProperty("MinimapColor", BF)
                ?? entityType.GetProperty("MiniMapColor", BF)
                ?? entityType.GetProperty("MinimapColor", BF | BindingFlags.IgnoreCase);
            return prop != null && prop.PropertyType == typeof(Color?)
                ? prop.GetGetMethod(nonPublic: true)
                : null;
        }

        private static MethodInfo FindMapLayersRepaintEntitiesMethod(Type mapLayersType)
        {
            if (mapLayersType == null) return null;
            const BindingFlags BF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            string paintName = ObfuscatedSymbols.Method_MapLayers_PaintEntityMinimap;
            MethodInfo setLayerEntities = mapLayersType.GetProperty("LayerEntitiesUpdated", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetSetMethod(nonPublic: true);
            MethodInfo fallback = null;

            foreach (MethodInfo method in mapLayersType.GetMethods(BF))
            {
                if (method.ReturnType != typeof(void) || method.GetParameters().Length != 0 || method.IsAbstract)
                    continue;

                bool callsPaint = false;
                bool callsArrayClear = false;
                bool setsLayerUpdated = false;
                try
                {
                    foreach (HarmonyLib.CodeInstruction inst in HarmonyLib.PatchProcessor.GetOriginalInstructions(method))
                    {
                        if (inst.operand is MethodBase called)
                        {
                            if (called.DeclaringType == mapLayersType && string.Equals(called.Name, paintName, StringComparison.Ordinal))
                                callsPaint = true;
                            else if (called.DeclaringType == typeof(Array) && string.Equals(called.Name, nameof(Array.Clear), StringComparison.Ordinal))
                                callsArrayClear = true;
                            else if (setLayerEntities != null && Equals(called, setLayerEntities))
                                setsLayerUpdated = true;
                            else if (string.Equals(called.Name, "set_LayerEntitiesUpdated", StringComparison.Ordinal))
                                setsLayerUpdated = true;
                        }
                    }
                }
                catch
                {
                    continue;
                }

                if (callsPaint && setsLayerUpdated)
                {
                    if (callsArrayClear)
                        return method;
                    if (fallback == null)
                        fallback = method;
                }
            }

            return fallback;
        }

        /// <summary>
        /// Immediately rebuilds ZXSystemMapLayers' double-buffered entities minimap array from
        /// each entity's current cached minimap color and sets LayerEntitiesUpdated = true so
        /// OMiniMap uploads the faction colors on the next frame (even while paused at tick 0
        /// or during ticks 1..60 before OnFinishUpdate allows buffer swaps).
        /// </summary>
        public static bool RefreshMinimapEntitiesLayer()
        {
            if (_methodMapLayersRepaintEntities == null) return false;
            var game = DXGame.Current;
            var level = DXLevel.Current;
            if (game == null || level == null || level.Extension == null || CurrentLevelState == null)
                return false;
            object mapLayers = GetMapLayersInstance();
            if (mapLayers == null) return false;

            try
            {
                if (DXGame.SyncLogic != null)
                {
                    lock (DXGame.SyncLogic)
                        _methodMapLayersRepaintEntities.Invoke(mapLayers, null);
                }
                else
                {
                    _methodMapLayersRepaintEntities.Invoke(mapLayers, null);
                }
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] RefreshMinimapEntitiesLayer failed: {ex.Message}");
                return false;
            }
        }

        public static void RefreshEntityFactionColor(DXEntity entity, Color c)
        {
            if (entity == null || _fEntityCachedColor == null || _fEntityBaseColor == null) return;
            try
            {
                _fEntityBaseColor.SetValue(entity, c);
                _fEntityCachedColor.SetValue(entity, (Color?)c);
            }
            catch { }
        }

        private static bool _triedCompileWorldGridFastGetter;
        private static Func<List<DXEntity>[,]> _fastGetWorldGridEntitiesAtCell;

        internal static List<DXEntity>[,] GetWorldGridEntitiesAtCellFast()
        {
            if (!_triedCompileWorldGridFastGetter)
            {
                _triedCompileWorldGridFastGetter = true;
                try
                {
                    FieldInfo fi = _fieldWorldGridEntitiesAtCell ?? AccessTools.Field(typeof(DXWorldGrid), "_EntitiesAtCell");
                    if (fi != null && fi.IsStatic && fi.FieldType == typeof(List<DXEntity>[,]))
                    {
                        var dm = new System.Reflection.Emit.DynamicMethod(
                            "TABCoop_FastGetWorldGridCells",
                            typeof(List<DXEntity>[,]),
                            Type.EmptyTypes,
                            typeof(GameBridge).Module,
                            skipVisibility: true);
                        var il = dm.GetILGenerator();
                        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, fi);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        _fastGetWorldGridEntitiesAtCell = (Func<List<DXEntity>[,]>)dm.CreateDelegate(typeof(Func<List<DXEntity>[,]>));
                    }
                }
                catch { }
            }
            if (_fastGetWorldGridEntitiesAtCell != null)
                return _fastGetWorldGridEntitiesAtCell();
            return _fieldWorldGridEntitiesAtCell?.GetValue(null) as List<DXEntity>[,];
        }

        private static byte InspectCellForAllyMinimapOwner(List<DXEntity>[,] grid, int n0, int n1, int x, int y, byte localPlayerId, out bool hasLocalOwner)
        {
            hasLocalOwner = false;
            if ((uint)x >= (uint)n0 || (uint)y >= (uint)n1) return 0;
            List<DXEntity> list = grid[x, y];
            if (list == null || list.Count == 0) return 0;
            byte allyOwner = 0;
            for (int i = 0, count = list.Count; i < count; i++)
            {
                DXEntity ent;
                try { ent = list[i]; } catch { break; }
                if (ent != null && !ent.Disposed && IsPlayerEntity(ent))
                {
                    byte owner = Sync.FactionOwnershipTracker.PeekOwnerReadOnly(ent);
                    if (owner == localPlayerId)
                    {
                        hasLocalOwner = true;
                        return 0;
                    }
                    if (allyOwner == 0 && owner >= 1 && owner <= 3)
                        allyOwner = owner;
                }
            }
            return allyOwner;
        }

        public static bool TryResolveAllySteadyMinimapColor(int cellX, int cellY, Rectangle? area, byte localPlayerId, out Color steadyColor)
        {
            steadyColor = default;
            var grid = GetWorldGridEntitiesAtCellFast();
            if (grid == null) return false;
            int n0 = grid.GetLength(0);
            int n1 = grid.GetLength(1);
            byte allyOwner = InspectCellForAllyMinimapOwner(grid, n0, n1, cellX, cellY, localPlayerId, out bool hasLocalOwner);
            if (hasLocalOwner) return false;
            if (allyOwner == 0 && area.HasValue)
            {
                Rectangle r = area.Value;
                int maxX = Math.Min(n0, r.Right);
                int maxY = Math.Min(n1, r.Bottom);
                for (int x = Math.Max(0, r.Left); x < maxX; x++)
                {
                    for (int y = Math.Max(0, r.Top); y < maxY; y++)
                    {
                        if (x == cellX && y == cellY) continue;
                        byte o2 = InspectCellForAllyMinimapOwner(grid, n0, n1, x, y, localPlayerId, out hasLocalOwner);
                        if (hasLocalOwner) return false;
                        if (allyOwner == 0 && o2 != 0) allyOwner = o2;
                    }
                }
            }
            if (allyOwner >= 1 && allyOwner <= 3)
            {
                steadyColor = Sync.FactionOwnershipTracker.GetPlayerColor(allyOwner);
                return true;
            }
            return false;
        }

        public static Type FindEntityTypeByName(string fullName)
        {
            if (string.IsNullOrEmpty(fullName) || GameAssembly == null) return null;
            return GameAssembly.GetType(fullName);
        }

        public static Type FindCommandTypeByName(string fullName)
        {
            if (string.IsNullOrEmpty(fullName) || GameAssembly == null) return null;
            return GameAssembly.GetType(fullName);
        }

        public static object GetCommandInstanceByType(Type cmdType)
        {
            return cmdType != null ? GetCommandGeneric(cmdType) : null;
        }

        public static bool GetCommandCenterTelescopeEnabled(object cc)
        {
            if (cc == null) return false;
            EnsureFastEconomyPerfDelegates();
            var fast = _fastGetCcTelescopeEnabled;
            if (fast != null) return fast(cc);
            if (_pCcTelescopeEnabled == null) return false;
            try { return (bool)_pCcTelescopeEnabled.GetValue(cc); }
            catch { return false; }
        }

        public static bool IsBuildingBeingBuilt(object bldg)
        {
            if (bldg == null || _propStructureIsBeingBuilt == null) return false;
            try { return (bool)_propStructureIsBeingBuilt.GetValue(bldg); }
            catch { return false; }
        }

        public static void CallBuildingRecalculateNear(object bldg)
        {
            if (bldg == null || _methodBuildingRecalcResources == null) return;
            try { _methodBuildingRecalcResources.Invoke(bldg, null); } catch { }
        }

        public static int GetEntityDefaultEnergySupply(DXEntity entity, int fallback = 0)
        {
            if (entity == null || _pDefEngSupply == null) return fallback;
            try
            {
                object dp = GetEntityDefaultParamsBoxed(entity);
                if (dp == null) return fallback;
                int val = (int)_pDefEngSupply.GetValue(dp);
                return val > 0 ? val : fallback;
            }
            catch
            {
                return fallback;
            }
        }

        public static void ApplyBuildingEnergyOverride(object bldg, int newTotalEnergy)
        {
            if (bldg == null || _fBldgResCost == null || _pResEnergy == null) return;
            try
            {
                object boxed = _fBldgResCost.GetValue(bldg);
                if (boxed == null) return;
                _pResEnergy.SetValue(boxed, newTotalEnergy);
                _fBldgResCost.SetValue(bldg, boxed);
            }
            catch { }
        }

        public static void AddLevelResource(Sync.ResourceTransferKind res, int delta)
        {
            if (delta == 0) return;
            if (!ReadRawLevelEconomyState(out var e)) return;
            switch (res)
            {
                case Sync.ResourceTransferKind.Gold:
                    e.Gold = Math.Max(-10000, Math.Min(Math.Max(50, e.ResourceStorage) * 40, e.Gold + delta));
                    break;
                case Sync.ResourceTransferKind.Wood:
                    e.Wood = Math.Max(0, Math.Min(Math.Max(50, e.ResourceStorage), e.Wood + delta));
                    break;
                case Sync.ResourceTransferKind.Stone:
                    e.Stone = Math.Max(0, Math.Min(Math.Max(50, e.ResourceStorage), e.Stone + delta));
                    break;
                case Sync.ResourceTransferKind.Iron:
                    e.Iron = Math.Max(0, Math.Min(Math.Max(50, e.ResourceStorage), e.Iron + delta));
                    break;
                case Sync.ResourceTransferKind.Oil:
                    e.Oil = Math.Max(0, Math.Min(Math.Max(50, e.ResourceStorage), e.Oil + delta));
                    break;
            }
            WriteRawLevelEconomyState(in e);
        }

        public static float GetBuildableFactor(object cBuildable)
        {
            if (cBuildable == null || _propCBuildableFactor == null) return 0f;
            try { return Convert.ToSingle(_propCBuildableFactor.GetValue(cBuildable)); }
            catch { return 0f; }
        }

        public static string GetMayorId(object mayorObj)
        {
            EnsureMayorMeta();
            if (mayorObj == null || _mayorIdProp == null) return null;
            try { return _mayorIdProp.GetValue(mayorObj) as string; }
            catch { return null; }
        }

        public static string GetMayorName(object mayorObj)
        {
            EnsureMayorMeta();
            if (mayorObj == null || _mayorNameProp == null) return null;
            try { return _mayorNameProp.GetValue(mayorObj) as string; }
            catch { return null; }
        }

        public static Type TypeCBuildable => _typeCBuildable;

        private static Type _tHuman, _tDefMachine, _tDwelling, _tCInsideBuilding;
        private static PropertyInfo _pStructEnabled, _pDwellColAvail, _pDwellByUpg, _pDwellTmpl, _pTmplEntity;
        private static MethodInfo _mLsSetNeedsRecalc;
        private static PropertyInfo _pDefWoodCost, _pDefStoneCost, _pDefIronCost, _pDefOilCost;
        private static bool _dpResourceCostsResolved;

        public static bool PushZeroCostOnDefaultParams(object dp, out int origGold, out int origWood, out int origStone, out int origIron, out int origOil)
        {
            origGold = origWood = origStone = origIron = origOil = 0;
            if (dp == null || _pDefGoldCost == null) return false;
            if (!_dpResourceCostsResolved)
            {
                _dpResourceCostsResolved = true;
                Type t = dp.GetType();
                _pDefWoodCost = t.GetProperty("WoodCost", BindingFlags.Public | BindingFlags.Instance);
                _pDefStoneCost = t.GetProperty("StoneCost", BindingFlags.Public | BindingFlags.Instance);
                _pDefIronCost = t.GetProperty("IronCost", BindingFlags.Public | BindingFlags.Instance);
                _pDefOilCost = t.GetProperty("OilCost", BindingFlags.Public | BindingFlags.Instance);
            }
            try
            {
                origGold = (int)_pDefGoldCost.GetValue(dp);
                origWood = _pDefWoodCost != null ? (int)_pDefWoodCost.GetValue(dp) : 0;
                origStone = _pDefStoneCost != null ? (int)_pDefStoneCost.GetValue(dp) : 0;
                origIron = _pDefIronCost != null ? (int)_pDefIronCost.GetValue(dp) : 0;
                origOil = _pDefOilCost != null ? (int)_pDefOilCost.GetValue(dp) : 0;
                _pDefGoldCost.SetValue(dp, 0);
                _pDefWoodCost?.SetValue(dp, 0);
                _pDefStoneCost?.SetValue(dp, 0);
                _pDefIronCost?.SetValue(dp, 0);
                _pDefOilCost?.SetValue(dp, 0);
                return true;
            }
            catch { return false; }
        }

        public static void PopZeroCostOnDefaultParams(object dp, int origGold, int origWood, int origStone, int origIron, int origOil)
        {
            if (dp == null || _pDefGoldCost == null) return;
            try
            {
                _pDefGoldCost.SetValue(dp, origGold);
                _pDefWoodCost?.SetValue(dp, origWood);
                _pDefStoneCost?.SetValue(dp, origStone);
                _pDefIronCost?.SetValue(dp, origIron);
                _pDefOilCost?.SetValue(dp, origOil);
            }
            catch { }
        }

        public static bool IsEntityEnabled(DXEntity ent)
        {
            if (ent == null) return false;
            var fast = _fastIsEntityEnabled;
            if (fast != null)
                return fast(ent);

            if (_pStructEnabled == null && TypeZXEntity != null)
                _pStructEnabled = TypeZXEntity.GetProperty("Enabled", BindingFlags.Public | BindingFlags.Instance);
            if (_pStructEnabled == null) return false;
            try { return (bool)_pStructEnabled.GetValue(ent); } catch { return false; }
        }

        public static Type TypeHuman => _tHuman ?? (_tHuman = GameAssembly?.GetType("ZX.Entities.Human"));
        public static Type TypeDefensiveMachine => _tDefMachine ?? (_tDefMachine = GameAssembly?.GetType("ZX.Entities.DeffensiveMachine"));
        public static Type TypeUnit => _typeUnit;

        public static bool IsHumanEntity(DXEntity ent)
        {
            if (ent == null) return false;
            var t = TypeHuman;
            return t != null && t.IsInstanceOfType(ent);
        }

        public static bool IsDefensiveMachineEntity(DXEntity ent)
        {
            if (ent == null) return false;
            var t = TypeDefensiveMachine;
            return t != null && t.IsInstanceOfType(ent);
        }

        public static bool IsUnitEntity(DXEntity ent)
        {
            return ent != null && _typeUnit != null && _typeUnit.IsInstanceOfType(ent);
        }

        public static bool HasInsideBuildingComponent(DXEntity ent)
        {
            if (ent == null) return false;
            if (_tCInsideBuilding == null) _tCInsideBuilding = GameAssembly?.GetType("ZX.Components.CInsideBuilding");
            return _tCInsideBuilding != null && HasComponent(ent, _tCInsideBuilding);
        }

        public static bool CanUnitEnterBuilding(DXEntity ent)
        {
            if (ent == null || ent.Disposed || !IsUnitEntity(ent) || !IsPlayerEntity(ent))
                return false;
            if (HasInsideBuildingComponent(ent))
                return false;
            if (_typeCBuildable != null && HasComponent(ent, _typeCBuildable))
                return false;
            if (_methodEntityGetDefaultParams == null || _propDefCanEnterInBuildings == null)
                return false;
            try
            {
                object dp = _methodEntityGetDefaultParams.Invoke(ent, null);
                return dp != null && Convert.ToBoolean(_propDefCanEnterInBuildings.GetValue(dp));
            }
            catch
            {
                return false;
            }
        }

        public static bool IsEntitySelectableEnabled(DXEntity ent)
        {
            if (ent == null || ent.Disposed || _mGetEntitySel == null)
                return false;
            if (TypeZXEntity != null && !TypeZXEntity.IsInstanceOfType(ent))
                return false;
            try
            {
                object sel = _mGetEntitySel.Invoke(ent, null);
                if (sel == null) return false;
                return _propSelectableEnabled == null || Convert.ToBoolean(_propSelectableEnabled.GetValue(sel));
            }
            catch
            {
                return false;
            }
        }

        public static bool TryGetUnitsHolderInfo(DXEntity ent, out DXComponent holderComp, out int totalSlots, out int usedSlots)
        {
            holderComp = null;
            totalSlots = 0;
            usedSlots = 0;
            if (ent == null || ent.Disposed || TypeCUnitsHolder == null || !IsPlayerEntity(ent))
                return false;
            if (_typeCBuildable != null && HasComponent(ent, _typeCBuildable))
                return false;
            if (!IsEntityEnabled(ent))
                return false;

            holderComp = FindComponent(ent, TypeCUnitsHolder);
            if (holderComp == null)
                return false;

            try
            {
                totalSlots = _propUnitsHolderTotalSlots != null ? Convert.ToInt32(_propUnitsHolderTotalSlots.GetValue(holderComp)) : 0;
                usedSlots = _propUnitsHolderSlotsUsed != null ? Convert.ToInt32(_propUnitsHolderSlotsUsed.GetValue(holderComp)) : 0;
                return totalSlots > 0;
            }
            catch
            {
                return false;
            }
        }

        public static DXEntity GetUnitsHolderSlotEntity(DXEntity holderEntity, int slotIndex)
        {
            if (holderEntity == null || holderEntity.Disposed || slotIndex < 0 || TypeCUnitsHolder == null || _propUnitsHolderSlots == null)
                return null;
            DXComponent holderComp = FindComponent(holderEntity, TypeCUnitsHolder);
            if (holderComp == null)
                return null;
            try
            {
                var slots = _propUnitsHolderSlots.GetValue(holderComp) as DXEntityRef[];
                if (slots == null || slotIndex >= slots.Length)
                    return null;
                return slots[slotIndex].Entity;
            }
            catch
            {
                return null;
            }
        }

        public static bool TryFindUnitSlotInHolder(DXEntity holderEntity, ulong unitId, out int slotIndex, out DXEntity unitEntity)
        {
            slotIndex = -1;
            unitEntity = null;
            if (holderEntity == null || holderEntity.Disposed || unitId == 0UL || TypeCUnitsHolder == null || _propUnitsHolderSlots == null)
                return false;
            DXComponent holderComp = FindComponent(holderEntity, TypeCUnitsHolder);
            if (holderComp == null)
                return false;
            try
            {
                int total = _propUnitsHolderTotalSlots != null ? Convert.ToInt32(_propUnitsHolderTotalSlots.GetValue(holderComp)) : 4;
                var slots = _propUnitsHolderSlots.GetValue(holderComp) as DXEntityRef[];
                if (slots == null) return false;
                int limit = Math.Min(total, slots.Length);
                for (int i = 0; i < limit; i++)
                {
                    DXEntity u = slots[i].Entity;
                    if (u != null && !u.Disposed && u.ID == unitId)
                    {
                        slotIndex = i;
                        unitEntity = u;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        public static object GetExtractFromSlotCommand(int slotIndex)
        {
            if (slotIndex < 0) return null;
            object game = ZXGameInstance;
            var allCmds = game != null ? _fieldZXGameAllCommands?.GetValue(game) as IList : null;
            if (allCmds != null)
            {
                foreach (object c in allCmds)
                {
                    if (TryGetExtractSlotInfo(c, out int s) && s == slotIndex)
                        return c;
                }
            }
            return null;
        }

        public static bool TryGetCurrentTravelTargetEntityId(DXEntity unit, out ulong targetEntityId)
        {
            targetEntityId = 0UL;
            if (unit == null || unit.Disposed) return false;
            EnsureInteractionMeta();
            if (_fCmdableCurTarget == null) return false;
            try
            {
                object cmdable = GetCommandableObject(unit);
                if (cmdable == null) return false;
                object curCmd = GetCurrentCommandObject(cmdable);
                if (curCmd == null || !string.Equals(curCmd.GetType().FullName, "ZX.Commands.Travel", StringComparison.Ordinal))
                    return false;
                object targetObj = _fCmdableCurTarget.GetValue(cmdable);
                if (targetObj == null) return false;
                UnpackCommandTarget(targetObj, out targetEntityId, out _, out _, out _);
                return targetEntityId != 0UL;
            }
            catch
            {
                return false;
            }
        }

        public static bool TryGetMouseWorldPosition(out PointF worldPos, out Point worldCell)
        {
            worldPos = PointF.Empty;
            worldCell = Point.Empty;
            object levelSys = LevelSystemInstance;
            if (levelSys == null || _fieldLevelSysMouseWorldPos == null || _fieldLevelSysMouseCell == null)
                return false;
            try
            {
                worldPos = (PointF)_fieldLevelSysMouseWorldPos.GetValue(levelSys);
                worldCell = (Point)_fieldLevelSysMouseCell.GetValue(levelSys);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static DXEntity FindHoveredUnitsHolderEntity()
        {
            DXEntity direct = GetMouseEntityOnLevelSys();
            if (direct != null && !direct.Disposed && TryGetUnitsHolderInfo(direct, out _, out _, out _))
                return direct;

            var game = DXGame.Current;
            if (game == null || TypeCUnitsHolder == null || !TryGetMouseWorldPosition(out PointF mouseWorldPos, out Point mouseCell))
                return null;

            DXEntity best = null;
            float bestDistSq = float.MaxValue;
            foreach (var comp in game.ComponentsOfType(TypeCUnitsHolder))
            {
                var ent = comp?.Entity;
                if (ent == null || ent.Disposed || !TryGetUnitsHolderInfo(ent, out _, out _, out _))
                    continue;

                bool containsCell = ent.CellArea.Contains(mouseCell);
                float dx = ent.Position.X - mouseWorldPos.X;
                float dy = ent.Position.Y - mouseWorldPos.Y;
                float distSq = dx * dx + dy * dy;
                if (!containsCell && distSq > 1.8f)
                    continue;

                if (containsCell)
                    distSq -= 10f; // Prefer exact CellArea hit

                if (distSq < bestDistSq || (Math.Abs(distSq - bestDistSq) < 1e-4f && best != null && ent.ID < best.ID))
                {
                    bestDistSq = distSq;
                    best = ent;
                }
            }
            return best;
        }

        public static DXEntity TryGetDwellingPreUpgradeTemplateEntity(DXEntity ent)
        {
            if (ent == null) return null;
            if (_tDwelling == null) _tDwelling = GameAssembly?.GetType("ZX.Entities.Dwelling");
            if (_tDwelling == null || !_tDwelling.IsInstanceOfType(ent)) return null;
            if (_pDwellColAvail == null)
            {
                _pDwellColAvail = _tDwelling.GetProperty("ColonistsAvailable", BindingFlags.Public | BindingFlags.Instance);
                _pDwellByUpg = _tDwelling.GetProperty("CreatedByUpgrading", BindingFlags.Public | BindingFlags.Instance);
                _pDwellTmpl = _tDwelling.GetProperty("TemplateThatCanUpgradeToThis", BindingFlags.Public | BindingFlags.Instance);
            }
            if (_pDwellColAvail == null || _pDwellByUpg == null || _pDwellTmpl == null) return null;
            try
            {
                bool colAvail = (bool)_pDwellColAvail.GetValue(ent);
                bool byUpg = (bool)_pDwellByUpg.GetValue(ent);
                if (colAvail || !byUpg) return null;
                object tmpl = _pDwellTmpl.GetValue(ent);
                if (tmpl == null) return null;
                if (_pTmplEntity == null)
                    _pTmplEntity = tmpl.GetType().GetProperty("Entity", BindingFlags.Public | BindingFlags.Instance);
                var tmplEnt = _pTmplEntity?.GetValue(tmpl) as DXEntity;
                return tmplEnt != null ? DXGame.Current?.GetEntityFromType(tmplEnt.GetType()) as DXEntity : null;
            }
            catch { return null; }
        }

        private static MethodInfo _mLsGetNeedsRecalc;
        private static FieldInfo _fLsNeedsRecalc;

        /// <summary>
        /// Reads ZXLevelState's static NeedsRecalculate backing field directly without invoking
        /// the Harmony-patched getter (#=zv7139RDgRLf_PO97vA==) so callers never cause side effects.
        /// </summary>
        public static bool GetLevelStateNeedsRecalculateRaw()
        {
            if (_fLsNeedsRecalc == null && LevelStateType != null)
            {
                _fLsNeedsRecalc = LevelStateType.GetField(
                    ObfuscatedSymbols.Field_LevelState_NeedsRecalculate,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            }
            if (_fLsNeedsRecalc != null)
            {
                try { return (bool)_fLsNeedsRecalc.GetValue(null); }
                catch { return false; }
            }
            return GetLevelStateNeedsRecalculate();
        }

        public static bool GetLevelStateNeedsRecalculate()
        {
            if (_mLsGetNeedsRecalc == null && LevelStateType != null)
                _mLsGetNeedsRecalc = AccessTools.Method(LevelStateType, ObfuscatedSymbols.Method_LevelState_GetEnableRecalc, Type.EmptyTypes);
            try { return _mLsGetNeedsRecalc != null && (bool)_mLsGetNeedsRecalc.Invoke(null, null); }
            catch { return false; }
        }

        public static void SetLevelStateNeedsRecalculate(bool dirty)
        {
            if (_mLsSetNeedsRecalc == null && LevelStateType != null)
                _mLsSetNeedsRecalc = AccessTools.Method(LevelStateType, ObfuscatedSymbols.Method_LevelState_SetEnableRecalc, new[] { typeof(bool) });
            try { _mLsSetNeedsRecalc?.Invoke(null, new object[] { dirty }); } catch { }
        }

        public static void SetZeroFeeMayorActive(bool active)
        {
            EnsureMayorMeta();
            ApplyZeroFeeMayorToRegistry();
            var dict = _mayorRegistryField?.GetValue(null) as IDictionary;
            if (dict == null || !dict.Contains(Sync.FactionContextManager.CoopMayorZeroFeeId)) return;
            try
            {
                object mayor = dict[Sync.FactionContextManager.CoopMayorZeroFeeId];
                _pMayorActiveProp?.SetValue(mayor, active);
                _pMayorNameProp?.SetValue(mayor, GetZeroFeeMayorName());
                _pMayorQuoteProp?.SetValue(mayor, GetZeroFeeMayorQuote());
            }
            catch { }
        }

        private sealed class EntityRefListReflectionCache
        {
            public FieldInfo RefEntitiesField;
            public FieldInfo EntitiesField;
            public FieldInfo RefEntityField;
            public FieldInfo RefIdField;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, EntityRefListReflectionCache> _entityRefListCaches =
            new System.Collections.Concurrent.ConcurrentDictionary<Type, EntityRefListReflectionCache>();

        private static EntityRefListReflectionCache GetOrCreateEntityRefListCache(Type listType)
        {
            return _entityRefListCaches.GetOrAdd(listType, static t =>
            {
                const BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var cache = new EntityRefListReflectionCache
                {
                    // Note: DXVision spells the serialized backing field "_RefEntites".
                    RefEntitiesField = t.GetField("_RefEntites", bf),
                    EntitiesField = t.GetField("_Entities", bf)
                };
                if (cache.RefEntitiesField != null && cache.RefEntitiesField.FieldType.IsGenericType)
                {
                    Type elemType = cache.RefEntitiesField.FieldType.GetGenericArguments()[0];
                    cache.RefEntityField = elemType.GetField("_Entity", bf);
                    cache.RefIdField = elemType.GetField("_IDEntity", bf);
                }
                return cache;
            });
        }

        /// <summary>
        /// Safely inspects a DXEntityRefList&lt;T&gt; without triggering its destructive .Entities
        /// getter (which converts _RefEntites -> _Entities and permanently sets _RefEntites = null).
        /// Returns false if null, empty, containing any disposed/null element, or if any serialized
        /// ID in _RefEntites has not yet been registered in DXGame._EntitiesByID.
        /// </summary>
        public static bool IsEntityRefListResolvedAndNonEmpty(object refListObj, Func<ulong, DXEntity> lookupById)
        {
            if (refListObj == null)
                return false;

            var cache = GetOrCreateEntityRefListCache(refListObj.GetType());
            if (cache.RefEntitiesField == null && cache.EntitiesField == null)
                return false;

            try
            {
                if (cache.RefEntitiesField?.GetValue(refListObj) is IList refList)
                {
                    if (refList.Count == 0)
                        return false;

                    for (int i = 0; i < refList.Count; i++)
                    {
                        object boxedRef = refList[i];
                        if (boxedRef == null)
                            return false;

                        if (cache.RefEntityField?.GetValue(boxedRef) is DXEntity cachedEnt)
                        {
                            if (cachedEnt.Disposed)
                                return false;
                            continue;
                        }

                        if (cache.RefIdField == null || lookupById == null)
                            return false;

                        ulong id = Convert.ToUInt64(cache.RefIdField.GetValue(boxedRef));
                        if (id == 0UL)
                            return false;

                        DXEntity resolved = lookupById(id);
                        if (resolved == null || resolved.Disposed)
                            return false;
                    }

                    return true;
                }

                if (cache.EntitiesField?.GetValue(refListObj) is IList entList)
                {
                    if (entList.Count == 0)
                        return false;

                    for (int i = 0; i < entList.Count; i++)
                    {
                        if (!(entList[i] is DXEntity ent) || ent.Disposed)
                            return false;
                    }

                    return true;
                }
            }
            catch
            {
                return false;
            }

            return false;
        }

        public static bool IsColonistsFromTrainSafeToCheck(out bool colonistsFromTrain)
        {
            colonistsFromTrain = false;
            if (_methodLevelExtGetCurrent == null || _propLevelExtColonistsFromTrain == null)
                return false;

            try
            {
                object ext = _methodLevelExtGetCurrent.Invoke(null, null);
                if (ext == null)
                    return false;

                colonistsFromTrain = (bool)_propLevelExtColonistsFromTrain.GetValue(ext);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool AreAllLocomotiveCarriagesReadyForDwellingSpawn(out int unreadyLocomotives)
        {
            unreadyLocomotives = 0;
            var game = DXGame.Current;
            if (game == null || TypeLocomotive == null || _propLocomotiveCarriages == null)
                return true;

            try
            {
                foreach (var loco in game.EntitiesOfType(TypeLocomotive))
                {
                    if (loco == null || loco.Disposed)
                        continue;

                    object carriages = _propLocomotiveCarriages.GetValue(loco);
                    if (!IsEntityRefListResolvedAndNonEmpty(carriages, id => game.GetEntityByID(id)))
                        unreadyLocomotives++;
                }
            }
            catch
            {
                unreadyLocomotives++;
            }

            return unreadyLocomotives == 0;
        }

        public static bool SetLevelExtensionColonistsFromTrainForTest(bool value)
        {
            try
            {
                if (!TryGetLoadedCampaigns(out Assembly gameAsm, out IList campaigns, out Type typeCampaign, out Type typeCampaignState, out Type typeMission))
                    return false;

                Type typeGameState = _typeZXGameState ?? gameAsm.GetType("ZX.ZXGameState");
                if (typeGameState == null)
                    return false;

                MethodInfo getCurrentGameState = _mGameStateCurrent;
                if (getCurrentGameState == null)
                {
                    foreach (MethodInfo m in typeGameState.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    {
                        if (m.GetParameters().Length == 0 && m.ReturnType == typeGameState)
                        {
                            getCurrentGameState = m;
                            break;
                        }
                    }
                }

                object gameState = getCurrentGameState?.Invoke(null, null);
                if (gameState == null)
                    return false;

                PropertyInfo propCampaignState = AccessTools.Property(typeGameState, "CampaignState");
                if (propCampaignState == null)
                    return false;

                if (!value)
                {
                    propCampaignState.SetValue(gameState, null);
                    return true;
                }

                if (!TryFindCampaignMission(
                    campaigns,
                    typeCampaign,
                    typeMission,
                    string.Empty,
                    requireColonyWhenEmpty: true,
                    out string chosenCampaignId,
                    out object chosenMission,
                    out string chosenMissionId,
                    out _,
                    out _))
                {
                    return false;
                }

                if (!TryAttachTestCampaignState(
                    gameAsm,
                    gameState,
                    typeCampaignState,
                    chosenCampaignId,
                    chosenMissionId,
                    chosenMission,
                    unlockAllResearch: false,
                    "CoopTestCampaign"))
                {
                    return false;
                }

                return IsColonistsFromTrainSafeToCheck(out bool enabled) && enabled;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] SetLevelExtensionColonistsFromTrainForTest failed: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        public static object GetLocomotiveCarriagesForTest(DXEntity loco)
        {
            if (loco == null || loco.Disposed || TypeLocomotive == null || _propLocomotiveCarriages == null)
                return null;
            if (!TypeLocomotive.IsInstanceOfType(loco))
                return null;
            try { return _propLocomotiveCarriages.GetValue(loco); }
            catch { return null; }
        }
    }
}
