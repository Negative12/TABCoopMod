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
        // Phase 4 M4 Multi-Base Map Generator & Multi-Wave Swarm Helpers
        // ====================================================================

        public static DXGridLayerEnum<ZXMapLayerZombies> GetMapDrawerZombieLayer(object mapDrawer)
        {
            if (mapDrawer == null || _propMapDrawerLayerZombies == null) return null;
            return _propMapDrawerLayerZombies.GetValue(mapDrawer) as DXGridLayerEnum<ZXMapLayerZombies>;
        }

        public static bool TryGetMapDrawerLayers(
            object mapDrawer,
            out DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            out DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            out int nCells)
        {
            layerTerrain = null;
            layerObjects = null;
            nCells = 0;
            if (mapDrawer == null) return false;
            layerTerrain = _propMapDrawerLayerTerrain?.GetValue(mapDrawer) as DXGridLayerEnum<ZXMapLayerTerrainType>;
            layerObjects = _propMapDrawerLayerObjects?.GetValue(mapDrawer) as DXGridLayerEnum<ZXMapLayerObjectType>;
            object rawN = _propMapDrawerNCells?.GetValue(mapDrawer);
            if (rawN != null) nCells = Convert.ToInt32(rawN);
            return layerTerrain != null && layerObjects != null && nCells > 0;
        }

        public static DXRange<int> GetMapThemeNumDoomVillages(object themeObj)
        {
            if (themeObj == null || _propMapThemeNumDoomVillages == null) return default(DXRange<int>);
            return (DXRange<int>)_propMapThemeNumDoomVillages.GetValue(themeObj);
        }

        public static void SetMapThemeNumDoomVillages(object themeObj, DXRange<int> range)
        {
            if (themeObj == null || _propMapThemeNumDoomVillages == null) return;
            _propMapThemeNumDoomVillages.SetValue(themeObj, range);
        }

        public static bool IsInfectionNestEntity(DXEntity entity)
        {
            return entity != null && _typeCInfectionNest != null && HasComponent(entity, _typeCInfectionNest);
        }

        public static void SetInfectionNestFactor(DXEntity entity, float factor)
        {
            if (entity == null || _typeCInfectionNest == null || _propInfectionNestConfig == null || _propInfectionNestFactor == null)
                return;
            var comp = FindComponent(entity, _typeCInfectionNest);
            object cfg = comp != null ? _propInfectionNestConfig.GetValue(comp) : null;
            if (cfg != null)
                _propInfectionNestFactor.SetValue(cfg, factor);
        }

        public static DXEntityTemplate GetDoomNestTemplate(int tier)
        {
            MethodInfo m = tier >= 2 ? _methodCatalogDoomNestLarge : (tier == 1 ? _methodCatalogDoomNestMedium : _methodCatalogDoomNestSmall);
            return m?.Invoke(null, null) as DXEntityTemplate;
        }

        public static void SetZombieRoamingDistance(DXEntity zombie, int cellsAway)
        {
            if (zombie == null || _propZombieCellsAwayRoaming == null) return;
            if (_typeZombie != null && _typeZombie.IsInstanceOfType(zombie))
                _propZombieCellsAwayRoaming.SetValue(zombie, cellsAway);
        }

        public static void AttachAutoMiniMapInfo(DXEntity entity)
        {
            if (entity == null || _typeCMiniMapInfo == null) return;
            try
            {
                if (!HasComponent(entity, _typeCMiniMapInfo))
                {
                    if (Activator.CreateInstance(_typeCMiniMapInfo) is DXComponent comp)
                        entity.AddComponent(comp);
                }
            }
            catch { }
        }

        public static float ColonyHours
        {
            get
            {
                try
                {
                    var ls = CurrentLevelState;
                    var prop = ls != null ? GetLevelProperty("ColonyMinutes") : null;
                    if (prop != null)
                        return Convert.ToSingle(prop.GetValue(ls)) / 60f;
                }
                catch { }
                return 0f;
            }
        }

        public static int GridNCells => DXLevel.Current?.NCells ?? 0;

        public static IList GetCurrentLevelEvents()
        {
            object ls = CurrentLevelState;
            var fromState = ls != null ? GetLevelProperty("LevelEvents")?.GetValue(ls) as IList : null;
            if (fromState != null && fromState.Count > 0)
                return fromState;
            object ext = DXLevel.Current?.Extension;
            if (ext != null && _propLevelExtLevelEvents != null)
            {
                var fromExt = _propLevelExtLevelEvents.GetValue(ext) as IList;
                if (fromExt != null && fromExt.Count > 0)
                    return fromExt;
            }
            return fromState;
        }

        public static int GetLevelEventNTimesTriggered(object levelEvent)
        {
            if (levelEvent == null || _propLevelEventNTimesTriggered == null) return 0;
            return (int)_propLevelEventNTimesTriggered.GetValue(levelEvent);
        }

        public static bool IsLevelEventPeriodicSwarm(object levelEvent, out bool isFinalSwarm, out bool showCountdown, out bool attackCC, out int maxReps)
        {
            isFinalSwarm = false;
            showCountdown = false;
            attackCC = false;
            maxReps = 0;
            if (levelEvent == null) return false;
            isFinalSwarm = _propLevelEventFinalSwarm != null && (bool)_propLevelEventFinalSwarm.GetValue(levelEvent);
            showCountdown = _propLevelEventShowCountdown != null && (bool)_propLevelEventShowCountdown.GetValue(levelEvent);
            attackCC = _propLevelEventAttackCC != null && (bool)_propLevelEventAttackCC.GetValue(levelEvent);
            maxReps = _propLevelEventMaxRepetitions != null ? (int)_propLevelEventMaxRepetitions.GetValue(levelEvent) : 0;
            return attackCC && !isFinalSwarm;
        }

        public static void GetLevelEventRepetitionScale(object levelEvent, out float factorPerRep, out float maxFactor)
        {
            factorPerRep = _propLevelEventFactorUnitsPerRep != null ? (float)_propLevelEventFactorUnitsPerRep.GetValue(levelEvent) : 0f;
            maxFactor = _propLevelEventMaxFactorUnitsPerRep != null ? (float)_propLevelEventMaxFactorUnitsPerRep.GetValue(levelEvent) : 0f;
        }

        public static string GetLevelEventMessage(object levelEvent)
        {
            return _propLevelEventMessage?.GetValue(levelEvent) as string;
        }

        public static void SetLevelEventMessage(object levelEvent, string msg)
        {
            if (levelEvent != null && _propLevelEventMessage != null)
                _propLevelEventMessage.SetValue(levelEvent, msg);
        }

        public static string GetUnitGeneratorName(object unitGen)
        {
            if (unitGen == null || _propUnitGenConfig == null || _propUnitGenConfigName == null) return string.Empty;
            object cfg = _propUnitGenConfig.GetValue(unitGen);
            return cfg != null ? (_propUnitGenConfigName.GetValue(cfg) as string ?? string.Empty) : string.Empty;
        }

        public static bool HasUnitGeneratorComponent(DXEntity entity)
        {
            return entity != null && !entity.Disposed && _typeCUnitGenerator != null && FindComponent(entity, _typeCUnitGenerator) != null;
        }

        public static IList GetAllEdgeUnitGenerators()
        {
            var game = DXGame.Current;
            if (game?.Entities == null || _typeCUnitGenerator == null) return null;
            var list = new List<object>();
            foreach (var ent in game.Entities)
            {
                if (ent == null || ent.Disposed) continue;
                var comp = FindComponent(ent, _typeCUnitGenerator);
                if (comp != null) list.Add(comp);
            }
            return list;
        }

        public static IList CreateTypedUnitGeneratorList(IEnumerable<object> items)
        {
            if (_typeCUnitGenerator == null) return null;
            var listType = typeof(List<>).MakeGenericType(_typeCUnitGenerator);
            var typedList = (IList)Activator.CreateInstance(listType);
            if (items != null)
            {
                foreach (var item in items)
                {
                    if (item != null && _typeCUnitGenerator.IsInstanceOfType(item))
                        typedList.Add(item);
                }
            }
            return typedList;
        }

        public static void SetLevelEventCurrentGenerators(object levelEvent, IList typedList)
        {
            if (levelEvent == null) return;
            // Always clear serialized CurrentIDGenerators as well: otherwise ZXLevelEvent.CurrentUnitGenerators
            // getter rebuilds from stale CurrentIDGenerators strings after snapshot load and skips #=zUMCW0sQ=().
            if (_propLevelEventCurrentIDGenerators != null)
                _propLevelEventCurrentIDGenerators.SetValue(levelEvent, null);
            if (_propLevelEventCurrentUnitGenerators != null)
                _propLevelEventCurrentUnitGenerators.SetValue(levelEvent, typedList);
        }

        public static ulong GetGenerationRequestEventId(object req)
        {
            return req != null && _propGenReqIDEvent != null ? (ulong)_propGenReqIDEvent.GetValue(req) : 0UL;
        }

        public static int GetGenerationRequestCount(object req)
        {
            return req != null && _propGenReqCount != null ? (int)_propGenReqCount.GetValue(req) : 0;
        }

        public static void SetGenerationRequestCount(object req, int count)
        {
            if (req != null && _propGenReqCount != null)
                _propGenReqCount.SetValue(req, Math.Max(0, count));
        }

        public static object CloneGenerationRequestForTemplate(object prototypeReq, DXEntityTemplate template, int count)
        {
            if (prototypeReq == null || template == null || count <= 0 || _typeGenerationRequest == null || _methodGenReqSetTemplate == null)
                return null;
            object inst = Activator.CreateInstance(_typeGenerationRequest);
            if (_propGenReqIDEvent != null)
                _propGenReqIDEvent.SetValue(inst, _propGenReqIDEvent.GetValue(prototypeReq));
            if (_propGenReqAttackCC != null)
                _propGenReqAttackCC.SetValue(inst, _propGenReqAttackCC.GetValue(prototypeReq));
            if (_propGenReqMaxDispersion != null)
                _propGenReqMaxDispersion.SetValue(inst, _propGenReqMaxDispersion.GetValue(prototypeReq));
            if (_propGenReqGenSeed != null)
                _propGenReqGenSeed.SetValue(inst, _propGenReqGenSeed.GetValue(prototypeReq));
            if (_propGenReqGenSpeed != null)
                _propGenReqGenSpeed.SetValue(inst, _propGenReqGenSpeed.GetValue(prototypeReq));
            _methodGenReqSetTemplate.Invoke(inst, new object[] { template });
            if (_propGenReqCount != null)
                _propGenReqCount.SetValue(inst, count);
            return inst;
        }

        public static float GetCurrentSurvivalZombiePopFactor()
        {
            try
            {
                object survivalParams = GetGameStateProperty("SurvivalModeParams");
                if (survivalParams != null && _propRandomParamsFactorZombiePop != null)
                {
                    float v = (float)_propRandomParamsFactorZombiePop.GetValue(survivalParams);
                    if (v > 0f) return v;
                }
            }
            catch { }
            return 1.0f;
        }

        public static int GetGenerationRequestSpeed(object req)
        {
            return req != null && _propGenReqGenSpeed != null ? (int)_propGenReqGenSpeed.GetValue(req) : 6;
        }

        public static void SetGenerationRequestSpeed(object req, int speed)
        {
            if (req != null && _propGenReqGenSpeed != null)
                _propGenReqGenSpeed.SetValue(req, Math.Max(1, Math.Min(12, speed)));
        }

        public static int GetGenerationRequestMaxDispersion(object req)
        {
            return req != null && _propGenReqMaxDispersion != null ? (int)_propGenReqMaxDispersion.GetValue(req) : 0;
        }

        public static void SetGenerationRequestMaxDispersion(object req, int dispersion)
        {
            if (req != null && _propGenReqMaxDispersion != null)
                _propGenReqMaxDispersion.SetValue(req, Math.Max(0, dispersion));
        }

        public static int GetGenerationRequestSeed(object req)
        {
            return req != null && _propGenReqGenSeed != null ? (int)_propGenReqGenSeed.GetValue(req) : 0;
        }

        public static void SetGenerationRequestSeed(object req, int seed)
        {
            if (req != null && _propGenReqGenSeed != null)
                _propGenReqGenSeed.SetValue(req, seed);
        }

        public static DXEntityTemplate GetGenerationRequestTemplate(object req)
        {
            return req != null && _methodGenReqGetTemplate != null ? _methodGenReqGetTemplate.Invoke(req, null) as DXEntityTemplate : null;
        }

        private const string CcInvulnScriptVarKey = "TABCOOP_CC_INVULN";

        public static bool ReadCommandCenterInvulnerableFlagFromScriptVars()
        {
            try
            {
                var vars = GetLevelScriptVariables();
                if (vars == null || !vars.Contains(CcInvulnScriptVarKey)) return false;
                return string.Equals(vars[CcInvulnScriptVarKey]?.ToString(), "1", StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        public static int SetCommandCenterInvulnerableFlag(bool enabled, bool persistInSave = true)
        {
            if (persistInSave)
            {
                var vars = GetLevelScriptVariables();
                if (vars != null)
                {
                    if (enabled) vars[CcInvulnScriptVarKey] = "1";
                    else vars.Remove(CcInvulnScriptVarKey);
                }
            }

            Testing.CommandCenterInvulnerability.RefreshFromCurrentLevel();
            Testing.CommandCenterInvulnerability.SetRuntimeOverride(enabled);

            int count = 0;
            var ccs = GetAllCommandCenters(aliveOnly: true);
            for (int i = 0; i < ccs.Count; i++)
            {
                var cc = ccs[i];
                if (cc == null || cc.Disposed) continue;
                count++;
                if (enabled) TryCorrectLife(cc, 9999999, forceKill: false);
            }
            return count;
        }

        public static bool IsLevelEventAllInfectedToCC(object levelEvent)
        {
            if (levelEvent == null || _propLevelEventAllInfectedToCC == null) return false;
            try { return (bool)_propLevelEventAllInfectedToCC.GetValue(levelEvent); }
            catch { return false; }
        }

        private static WeakReference<DXLevel> _finalSwarmCachedLevel;
        private static int _finalSwarmCachedTick = -1;
        private static bool _finalSwarmCachedResult;

        public static void ResetFinalSwarmTriggerCache()
        {
            _finalSwarmCachedLevel = null;
            _finalSwarmCachedTick = -1;
            _finalSwarmCachedResult = false;
        }

        public static bool HasTriggeredAllInfectedFinalSwarmCached()
        {
            var game = DXGame.Current;
            var level = DXLevel.Current;
            if (game == null || level == null)
                return false;

            if (_finalSwarmCachedLevel != null
                && _finalSwarmCachedLevel.TryGetTarget(out var cachedLevel)
                && ReferenceEquals(cachedLevel, level))
            {
                if (_finalSwarmCachedResult)
                    return true;
                if (_finalSwarmCachedTick == game.IAIterationInt)
                    return false;
            }

            bool triggered = HasTriggeredAllInfectedFinalSwarm();
            _finalSwarmCachedLevel = new WeakReference<DXLevel>(level);
            _finalSwarmCachedTick = game.IAIterationInt;
            _finalSwarmCachedResult = triggered;
            return triggered;
        }

        public static bool HasTriggeredAllInfectedFinalSwarm()
        {
            var events = GetCurrentLevelEvents();
            if (events == null) return false;
            try
            {
                foreach (object ev in events)
                {
                    if (ev == null) continue;
                    IsLevelEventPeriodicSwarm(ev, out bool isFinalSwarm, out _, out _, out _);
                    if (isFinalSwarm && IsLevelEventAllInfectedToCC(ev) && GetLevelEventNTimesTriggered(ev) > 0)
                        return true;
                }
            }
            catch { }
            return false;
        }

        public static void PrewarmFinalSwarmMapZombiesParallel()
        {
            if (!Determinism.LockstepClock.IsDeterministicModeActive)
                return;
            var game = DXGame.Current;
            if (game?.Entities == null || _typeZombie == null) return;

            bool isMultiFaction = Sync.CoopSessionManager.IsMultiFactionActive
                || (Sync.FactionOwnershipTracker.IsInitialized && Sync.FactionOwnershipTracker.ActivePlayerCount >= 2);
            DXEntity sharedCc = isMultiFaction ? null : GetCommandCenterEntity();
            bool hasSharedCc = sharedCc != null && !sharedCc.Disposed;
            Point sharedCcCell = hasSharedCc ? sharedCc.Cell : Point.Empty;

            var batch = new List<Determinism.DeterministicPathfindingPatch.PathPrewarmItem>(4096);
            foreach (var ent in game.Entities)
            {
                if (ent == null || ent.Disposed) continue;
                if ((ent.ID & 0x8000000000000000UL) != 0UL) continue;
                if (!_typeZombie.IsInstanceOfType(ent)) continue;
                if (!GetUnitAttackCommandCenter(ent)) continue;

                Point endCell;
                if (isMultiFaction)
                {
                    var cc = Sync.FactionOwnershipTracker.PickTargetCommandCenterForZombie(ent, splitDistantById: true);
                    if (cc == null || cc.Disposed) continue;
                    endCell = cc.Cell;
                }
                else
                {
                    if (!hasSharedCc) continue;
                    endCell = sharedCcCell;
                }

                int cs = (int)Math.Ceiling(2f * ent.Radius);
                if (cs < 1) cs = 1;
                else if (cs > 3) cs = 3;

                batch.Add(new Determinism.DeterministicPathfindingPatch.PathPrewarmItem
                {
                    CellSize = cs,
                    Start = ent.Cell,
                    End = endCell,
                    Mask = GetEntityPathfindingMask(ent),
                    MaxNodes = null
                });
            }

            if (batch.Count >= 4)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                Determinism.DeterministicPathfindingPatch.PrewarmUniquePathsParallel(batch);
                ModLogger.Info($"[Pathfinding] Prewarmed FinalSwarm map zombies in parallel: zombies={batch.Count}, elapsedMs={sw.ElapsedMilliseconds}.");
            }
        }

        public static int TriggerFinalSwarmEvents(out int queuedRequests, out int queuedUnits)
        {
            queuedRequests = 0;
            queuedUnits = 0;
            var events = GetCurrentLevelEvents();
            var tEvent = GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXLevelEvent);
            var mTrigger = tEvent != null ? AccessTools.Method(tEvent, ObfuscatedSymbols.Method_LevelEvent_Trigger, Type.EmptyTypes) : null;
            if (events == null || mTrigger == null) return 0;

            int triggered = 0;
            foreach (object ev in events)
            {
                if (ev == null) continue;
                IsLevelEventPeriodicSwarm(ev, out bool isFinalSwarm, out _, out _, out _);
                if (!isFinalSwarm) continue;
                mTrigger.Invoke(ev, null);
                triggered++;
            }

            var allEdgeGens = GetAllEdgeUnitGenerators();
            if (allEdgeGens != null && allEdgeGens.Count > 0)
            {
                var propReqs = AccessTools.Property(allEdgeGens[0].GetType(), "Requests");
                foreach (object g in allEdgeGens)
                {
                    if (propReqs?.GetValue(g) is IList reqs)
                    {
                        queuedRequests += reqs.Count;
                        foreach (object r in reqs)
                            queuedUnits += GetGenerationRequestCount(r);
                    }
                }
            }
            return triggered;
        }

        // ====================================================================
        // Multi-Faction Economy Isolation, Reservations, Pickables & HUD Helpers
        // ====================================================================

        private static Type _typeCBuilderCached;

        private static void AccumulateTrainCommandReservations(
            object trainCmd,
            ref int foodRes, ref int workRes, ref int engRes,
            ref int woodProdRes, ref int stoneProdRes, ref int ironProdRes, ref int oilProdRes)
        {
            if (trainCmd == null || _pTrainEntity == null) return;
            var unitEnt = _pTrainEntity.GetValue(trainCmd) as DXEntity;
            object dp = unitEnt != null ? GetEntityDefaultParamsBoxed(unitEnt) : null;
            if (dp == null) return;

            ReadDefaultParamsStats(
                dp,
                out _, out _, out _,
                out _, out _, out _, out _,
                out int foodNeed, out int workNeed, out int engNeed,
                out int woodGen, out int stoneGen, out int ironGen, out int oilGen,
                out _, out _, out _,
                out _, out _);

            if (foodNeed > 0) foodRes += foodNeed;
            if (workNeed > 0) workRes += workNeed;
            if (engNeed > 0) engRes += engNeed;
            if (woodGen < 0) woodProdRes += -woodGen;
            if (stoneGen < 0) stoneProdRes += -stoneGen;
            if (ironGen < 0) ironProdRes += -ironGen;
            if (oilGen < 0) oilProdRes += -oilGen;
        }

        public static bool HasActiveOrQueuedOrders(DXEntity structure)
        {
            if (structure == null || structure.Disposed) return false;
            object cmdable = GetCommandableObject(structure);
            if (cmdable == null) return false;
            if (GetCurrentCommandObject(cmdable) != null) return true;
            IList orders = GetOrdersQueued(cmdable);
            return orders != null && orders.Count > 0;
        }

        public static void AccumulateStructureActiveReservations(
            DXEntity structure,
            ref int foodRes, ref int workRes, ref int engRes,
            ref int woodProdRes, ref int stoneProdRes, ref int ironProdRes, ref int oilProdRes)
        {
            if (structure == null || structure.Disposed) return;
            object cmdable = GetCommandableObject(structure);
            if (cmdable == null) return;

            try
            {
                object curCmd = GetCurrentCommandObject(cmdable);
                IList orders = GetOrdersQueued(cmdable);
                if (curCmd == null && (orders == null || orders.Count == 0))
                    return;

                if (curCmd != null)
                {
                    if (TypeTrain != null && TypeTrain.IsInstanceOfType(curCmd))
                    {
                        if (_typeCBuilderCached == null)
                            _typeCBuilderCached = GameAssembly?.GetType("ZX.Components.CBuilder");
                        if (_typeCBuilderCached == null || HasComponent(structure, _typeCBuilderCached))
                        {
                            AccumulateTrainCommandReservations(
                                curCmd,
                                ref foodRes, ref workRes, ref engRes,
                                ref woodProdRes, ref stoneProdRes, ref ironProdRes, ref oilProdRes);
                        }
                    }
                    else if (TypeUpgrade != null && TypeUpgrade.IsInstanceOfType(curCmd))
                    {
                        if (_typeCBuildable == null || HasComponent(structure, _typeCBuildable))
                        {
                            if (TryGetCommandResourcesCost(curCmd, structure, out _, out _, out _, out _, out _, out int uFood, out int uWork, out int uEng))
                            {
                                if (uFood > 0) foodRes += uFood;
                                if (uWork > 0) workRes += uWork;
                                if (uEng > 0) engRes += uEng;
                            }
                        }
                    }
                }

                if (orders != null && orders.Count > 0 && TypeTrain != null)
                {
                    for (int i = 0; i < orders.Count; i++)
                    {
                        object ord = orders[i];
                        if (ord == null) continue;
                        int cid = GetOrderCommandId(ord);
                        object qCmd = cid != 0 ? GetCommandById(cid) : null;
                        if (qCmd != null && TypeTrain.IsInstanceOfType(qCmd))
                        {
                            AccumulateTrainCommandReservations(
                                qCmd,
                                ref foodRes, ref workRes, ref engRes,
                                ref woodProdRes, ref stoneProdRes, ref ironProdRes, ref oilProdRes);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] AccumulateStructureActiveReservations({structure.ID}) failed: {ex.Message}");
            }
        }

        public static bool GetBuildingDisabledByNoEnergy(DXEntity bldg)
        {
            if (bldg == null) return false;
            EnsureFastEconomyPerfDelegates();
            var fast = _fastGetBldgDisabledNoEnergy;
            if (fast != null) return fast(bldg);
            if (_pBldgDisabledNoEnergy == null) return false;
            try { return (bool)_pBldgDisabledNoEnergy.GetValue(bldg); }
            catch { return false; }
        }

        public static void SetBuildingDisabledByNoEnergy(DXEntity bldg, bool value)
        {
            if (bldg == null) return;
            EnsureFastEconomyPerfDelegates();
            var fast = _fastSetBldgDisabledNoEnergy;
            if (fast != null)
            {
                fast(bldg, value);
                return;
            }
            if (_pBldgDisabledNoEnergy == null) return;
            try { _pBldgDisabledNoEnergy.SetValue(bldg, value); }
            catch { }
        }

        public static bool CanBuildingDisableWithoutEnergy(object dp)
        {
            if (dp == null) return true;
            EnsureFastEconomyPerfDelegates();
            var fast = _fastCanDisableWithoutEnergy;
            if (fast != null) return fast(dp);
            if (_pDefDisableWithoutEnergy == null) return true;
            try { return (bool)_pDefDisableWithoutEnergy.GetValue(dp); }
            catch { return true; }
        }

        public static bool IsPickableAlreadyPicked(DXEntity pickable)
        {
            if (pickable == null || _fPickableAlreadyPicked == null || TypePickableItem == null || !TypePickableItem.IsInstanceOfType(pickable))
                return true;
            try { return (bool)_fPickableAlreadyPicked.GetValue(pickable); }
            catch { return true; }
        }

        public static bool InvokePickableItemPick(DXEntity pickable, DXEntity picker)
        {
            if (pickable == null || picker == null || pickable.Disposed || picker.Disposed)
                return false;
            if (_mPickablePick == null || TypePickableItem == null || TypeHuman == null)
                return false;
            if (!TypePickableItem.IsInstanceOfType(pickable) || !TypeHuman.IsInstanceOfType(picker))
                return false;
            if (IsPickableAlreadyPicked(pickable))
                return false;
            try
            {
                _mPickablePick.Invoke(pickable, new object[] { picker });
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] InvokePickableItemPick(pickable={pickable.ID}, picker={picker.ID}) failed: {ex.Message}");
                return false;
            }
        }

        public static double GetResourceGeneratorCounter(object comp)
        {
            if (comp == null || _pResGenCounter == null) return 0.0;
            try { return (double)_pResGenCounter.GetValue(comp); }
            catch { return 0.0; }
        }

        public static void SetResourceGeneratorCounter(object comp, double value)
        {
            if (comp == null || _pResGenCounter == null) return;
            try { _pResGenCounter.SetValue(comp, value); }
            catch { }
        }

        public static bool IsLoadingSaveLevel()
        {
            EnsureFastEconomyPerfDelegates();
            var fast = _fastIsLoadingSaveLevel;
            if (fast != null) return fast();
            if (_fLevelSysIsLoadingSave == null) return false;
            try { return (bool)_fLevelSysIsLoadingSave.GetValue(null); }
            catch { return false; }
        }

        public static bool SwapLevelStateCachedCC(DXEntity preferredCc, out DXEntity prevCc, out Point? prevCell)
        {
            prevCc = null;
            prevCell = null;
            object ls = CurrentLevelState;
            if (ls == null || preferredCc == null || preferredCc.Disposed || _fieldLevelStateCachedCC == null)
                return false;
            try
            {
                prevCc = _fieldLevelStateCachedCC.GetValue(ls) as DXEntity;
                if (_propLevelStateCurrentCCCell != null)
                    prevCell = (Point?)_propLevelStateCurrentCCCell.GetValue(ls);
                _fieldLevelStateCachedCC.SetValue(ls, preferredCc);
                _propLevelStateCurrentCCCell?.SetValue(ls, (Point?)preferredCc.Cell);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void RestoreLevelStateCachedCC(DXEntity prevCc, Point? prevCell)
        {
            object ls = CurrentLevelState;
            if (ls == null || _fieldLevelStateCachedCC == null) return;
            try
            {
                _fieldLevelStateCachedCC.SetValue(ls, prevCc);
                _propLevelStateCurrentCCCell?.SetValue(ls, prevCell);
            }
            catch { }
        }

        public static IList GetArmyUnitPortraitSlots(object levelSys)
        {
            if (levelSys == null || _fLevelSysArmyUnitSlots == null) return null;
            try { return _fLevelSysArmyUnitSlots.GetValue(levelSys) as IList; }
            catch { return null; }
        }

        public static DXProjectImage GetEntityPortraitImage(DXEntity ent)
        {
            if (ent == null) return null;
            var fast = _fastGetPortraitImage;
            if (fast != null)
            {
                try { return fast(ent); } catch { return null; }
            }
            if (_mEntityGetPortraitImage == null) return null;
            try { return _mEntityGetPortraitImage.Invoke(ent, null) as DXProjectImage; }
            catch { return null; }
        }

        public static void GrantMayorRewardsToOtherFactions(string mayorId, byte appliedOwner)
        {
            if (string.IsNullOrEmpty(mayorId) || !Sync.CoopSessionManager.IsMultiFactionActive || !Sync.FactionContextManager.IsInitialized)
                return;

            EnsureMayorMeta();
            var dict = _mayorRegistryField?.GetValue(null) as IDictionary;
            if (dict == null || !dict.Contains(mayorId)) return;
            object mayor = dict[mayorId];
            if (mayor == null) return;

            try
            {
                int extraGold = _pMayorExtraGold != null ? (int)_pMayorExtraGold.GetValue(mayor) : 0;
                int extraWood = _pMayorExtraWood != null ? (int)_pMayorExtraWood.GetValue(mayor) : 0;
                int extraStone = _pMayorExtraStone != null ? (int)_pMayorExtraStone.GetValue(mayor) : 0;
                int extraIron = _pMayorExtraIron != null ? (int)_pMayorExtraIron.GetValue(mayor) : 0;
                int extraOil = _pMayorExtraOil != null ? (int)_pMayorExtraOil.GetValue(mayor) : 0;
                var bonusTechs = _pMayorBonusTechs?.GetValue(mayor) as IEnumerable;
                var bonusEntities = _pMayorBonusEntities?.GetValue(mayor) as IDictionary;

                // Picker receives 100% via ZXMayor.Apply; active teammates receive ceil(x / 2) = (x + 1) / 2
                // of Extra* resources and BonusEntities (units/structures), while BonusTechnologies unlock in full.
                int allyGold = extraGold > 0 ? (extraGold + 1) / 2 : 0;
                int allyWood = extraWood > 0 ? (extraWood + 1) / 2 : 0;
                int allyStone = extraStone > 0 ? (extraStone + 1) / 2 : 0;
                int allyIron = extraIron > 0 ? (extraIron + 1) / 2 : 0;
                int allyOil = extraOil > 0 ? (extraOil + 1) / 2 : 0;

                for (byte pid = 1; pid <= 3; pid++)
                {
                    if (pid == appliedOwner) continue;
                    if (Sync.FactionOwnershipTracker.IsInitialized)
                    {
                        if (!Sync.FactionOwnershipTracker.IsSlotParticipating(pid) || Sync.FactionOwnershipTracker.IsExiled(pid))
                            continue;
                    }
                    if (Sync.FactionContextManager.GetLedger(pid) == null)
                        continue;

                    Sync.FactionContextManager.PushContext(pid);
                    try
                    {
                        if (bonusTechs != null)
                        {
                            foreach (object techCmd in bonusTechs)
                            {
                                if (techCmd == null) continue;
                                AddOnlyOneCommandExecuted(techCmd);
                            }
                        }

                        if (bonusEntities != null)
                        {
                            var targetBonusDict = GetLevelBonusTemplatesDict();
                            if (targetBonusDict != null)
                            {
                                foreach (DictionaryEntry kv in bonusEntities)
                                {
                                    if (kv.Key is DXEntityTemplate tpl && tpl.ID != 0UL)
                                    {
                                        int addCount = Convert.ToInt32(kv.Value);
                                        int allyCount = addCount > 0 ? (addCount + 1) / 2 : 0;
                                        if (allyCount > 0)
                                        {
                                            targetBonusDict.TryGetValue(tpl.ID, out int cur);
                                            targetBonusDict[tpl.ID] = cur + allyCount;
                                        }
                                    }
                                }
                            }
                        }

                        if (allyGold > 0) AddLevelResourceWithMarket(0, allyGold);
                        if (allyWood > 0) AddLevelResourceWithMarket(1, allyWood);
                        if (allyStone > 0) AddLevelResourceWithMarket(2, allyStone);
                        if (allyIron > 0) AddLevelResourceWithMarket(3, allyIron);
                        if (allyOil > 0) AddLevelResourceWithMarket(4, allyOil);
                    }
                    finally
                    {
                        Sync.FactionContextManager.PopContext();
                    }
                }

                Sync.FactionContextManager.RecalculateAllFactions();
                ModLogger.Info($"[MultiFaction] Mayor '{mayorId}' picked by P{appliedOwner} (100%); granted 50%-ceil resources/entities + techs to teammates.");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] GrantMayorRewardsToOtherFactions('{mayorId}') failed: {ex.Message}");
            }
        }

        public static DXEntity GetCanonicalTemplateEntity(Type entityType)
        {
            if (entityType == null) return null;
            try
            {
                return DXGame.Current?.GetEntityFromType(entityType);
            }
            catch
            {
                return null;
            }
        }

        public static bool CanEntityBeDestroyedByDefaultParams(DXEntity entity)
        {
            if (entity == null || _pDefCanBeDestroyed == null) return false;
            object dp = GetEntityDefaultParamsBoxed(entity);
            if (dp == null) return false;
            try { return (bool)_pDefCanBeDestroyed.GetValue(dp); }
            catch { return false; }
        }

        public static bool CanEntityBeRepairedByDefaultParams(DXEntity entity)
        {
            if (entity == null || _pDefCanBeRepaired == null) return false;
            object dp = GetEntityDefaultParamsBoxed(entity);
            if (dp == null) return false;
            try { return (bool)_pDefCanBeRepaired.GetValue(dp); }
            catch { return false; }
        }

        public static void EnsureCommandCenterRepairableParams(DXEntity ccInstance = null)
        {
            if (TypeCommandCenter == null || _pDefCanBeRepaired == null) return;
            try
            {
                DXEntity canonical = GetCanonicalTemplateEntity(TypeCommandCenter);
                bool changed = false;

                void PatchDp(DXEntity ent)
                {
                    if (ent == null) return;
                    object dp = GetEntityDefaultParamsBoxed(ent);
                    if (dp == null) return;
                    if (!(bool)_pDefCanBeRepaired.GetValue(dp))
                    {
                        _pDefCanBeRepaired.SetValue(dp, true);
                        changed = true;
                    }
                    if (_pDefBuildingTimeFactor != null)
                    {
                        float btf = Convert.ToSingle(_pDefBuildingTimeFactor.GetValue(dp));
                        if (Math.Abs(btf - 0.25f) > 0.001f)
                        {
                            // BuildingTime = Round(1.4 * 0.25 * 20) = 7 steps * 60 ticks (2s) = 14s full repair
                            _pDefBuildingTimeFactor.SetValue(dp, 0.25f);
                            changed = true;
                        }
                    }
                }

                PatchDp(canonical);
                if (ccInstance != null && !ReferenceEquals(ccInstance, canonical))
                    PatchDp(ccInstance);

                if (_fCCommandableStaticCache != null && _mCCommandableBuildCmds != null && canonical != null)
                {
                    bool needsRebuild = changed;
                    if (!needsRebuild && _fCCommandableStaticCache.GetValue(null) is IDictionary cache && cache.Contains(TypeCommandCenter))
                    {
                        if (cache[TypeCommandCenter] is IList existing && TypeRepair != null)
                        {
                            bool hasRepair = false;
                            for (int i = 0; i < existing.Count; i++)
                            {
                                if (existing[i] != null && TypeRepair.IsInstanceOfType(existing[i]))
                                {
                                    hasRepair = true;
                                    break;
                                }
                            }
                            if (!hasRepair) needsRebuild = true;
                        }
                    }
                    else
                    {
                        needsRebuild = true;
                    }

                    if (needsRebuild)
                        _mCCommandableBuildCmds.Invoke(null, new object[] { canonical });
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] EnsureCommandCenterRepairableParams failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Ensures CCommandable's static per-Type command cache (#=zLGijJIRgCor_hMppCw==) for
        /// <paramref name="entityType"/> was built from the canonical player template (GetEntityFromType)
        /// rather than a pre-placed map Fortress/ruin template whose CanBeDestroyed is false.
        /// </summary>
        public static void EnsureCanonicalCommandableCacheForType(Type entityType)
        {
            if (entityType == null || _fCCommandableStaticCache == null || _mCCommandableBuildCmds == null || TypeDestroy == null)
                return;
            try
            {
                if (entityType == TypeCommandCenter && Sync.CoopSessionManager.IsMultiFactionActive)
                {
                    EnsureCommandCenterRepairableParams();
                    return;
                }

                DXEntity canonical = GetCanonicalTemplateEntity(entityType);
                if (canonical == null || !TypeZXEntity.IsInstanceOfType(canonical))
                    return;
                bool wantDestroy = CanEntityBeDestroyedByDefaultParams(canonical);
                bool wantRepair = CanEntityBeRepairedByDefaultParams(canonical) && TypeRepair != null;
                if (!wantDestroy && !wantRepair)
                    return;

                if (_fCCommandableStaticCache.GetValue(null) is IDictionary cache && cache.Contains(entityType))
                {
                    if (cache[entityType] is IList existing)
                    {
                        bool hasDestroy = !wantDestroy;
                        bool hasRepair = !wantRepair;
                        for (int i = 0; i < existing.Count; i++)
                        {
                            object item = existing[i];
                            if (item == null) continue;
                            if (wantDestroy && TypeDestroy.IsInstanceOfType(item))
                                hasDestroy = true;
                            if (wantRepair && TypeRepair.IsInstanceOfType(item))
                                hasRepair = true;
                        }
                        if (hasDestroy && hasRepair)
                            return;
                    }
                }

                _mCCommandableBuildCmds.Invoke(null, new object[] { canonical });
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] EnsureCanonicalCommandableCacheForType({entityType.Name}) failed: {ex.Message}");
            }
        }

        public static void SetBuildingInfected(DXEntity building, bool infected)
        {
            if (building == null || _propBuildingInfected == null) return;
            try { _propBuildingInfected.SetValue(building, infected); }
            catch { }
        }

        [ThreadStatic]
        internal static int PendingSyncedCcInfectedLife;

        public static int ComputeRepairableCommandCenterInfectedLife(DXEntity cc)
        {
            if (cc == null || cc.Disposed) return 0;
            try
            {
                object dp = GetEntityDefaultParamsBoxed(cc);
                if (dp == null || _pDefLife == null) return 0;
                int maxLife = Convert.ToInt32(_pDefLife.GetValue(dp));
                if (maxLife <= 1) return Math.Max(1, maxLife);
                int capLife = Math.Max(1, (int)(maxLife * 0.6f));
                int curLife = GetLifeValue(cc);
                return (curLife > 0 && curLife < capLife) ? curLife : capLife;
            }
            catch { return 0; }
        }

        public static bool TrySetEntityLifeExact(DXEntity entity, int targetLife)
        {
            if (entity == null || entity.Disposed || targetLife <= 0) return false;
            try
            {
                object dp = GetEntityDefaultParamsBoxed(entity);
                object lifeObj = GetLifeObject(entity);
                if (lifeObj == null) return false;
                var lifeProp = lifeObj.GetType().GetProperty("Life", BindingFlags.Public | BindingFlags.Instance);
                if (lifeProp == null || !lifeProp.CanWrite) return false;
                int clamped = targetLife;
                if (dp != null && _pDefLife != null)
                {
                    int maxLife = Convert.ToInt32(_pDefLife.GetValue(dp));
                    if (maxLife > 0 && clamped > maxLife) clamped = maxLife;
                }
                lifeProp.SetValue(lifeObj, clamped);
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Deterministically applies non-defeat CommandCenter infection under MultiFaction AllBasesLost
        /// when at least one other uninfected CommandCenter survives: preserves all units &amp; buildings of
        /// the owning player, halts 8-hour base economic settlement on this CommandCenter, detaches its
        /// world-grid/physics target so zombies stop swarming it, and exposes ZX.Commands.Repair to restore it.
        /// </summary>
        public static void ApplyRepairableCommandCenterInfection(DXEntity cc, int syncedLife = 0)
        {
            if (cc == null || cc.Disposed) return;

            try
            {
                EnsureCommandCenterRepairableParams(cc);
                SetBuildingInfected(cc, true);

                // Ensure CLife is synchronized to Host's exact post-infection life (or capped at <= 60% MaxLife, >= 1)
                // so Repair progress starts at identical BuildingFactor and finishes on the exact same tick across peers.
                object dp = GetEntityDefaultParamsBoxed(cc);
                object lifeObj = GetLifeObject(cc);
                if (dp != null && lifeObj != null && _pDefLife != null)
                {
                    int maxLife = Convert.ToInt32(_pDefLife.GetValue(dp));
                    var lifeProp = lifeObj.GetType().GetProperty("Life", BindingFlags.Public | BindingFlags.Instance);
                    if (maxLife > 1 && lifeProp != null && lifeProp.CanWrite)
                    {
                        int curLife = Convert.ToInt32(lifeProp.GetValue(lifeObj));
                        int capLife = Math.Max(1, (int)(maxLife * 0.6f));
                        if (syncedLife > 0)
                        {
                            int targetLife = Math.Max(1, Math.Min(maxLife, syncedLife));
                            if (curLife != targetLife)
                                lifeProp.SetValue(lifeObj, targetLife);
                        }
                        else if (curLife > capLife || curLife <= 0)
                        {
                            lifeProp.SetValue(lifeObj, capLife);
                        }
                    }
                }

                // Detach physics body & world grid just like standard CInfected buildings so zombies
                // move on and CInfected.OnEntityDetached() cleanly reverses both upon Repair completion.
                cc.DeleteBodySafe();
                cc.PhysicsDisabled = true;
                cc.UpdateWorldGrid(add: false);
                InvokeEntityRefreshBodyMask(cc);

                object cmdComp = GetCommandableObject(cc);
                if (cmdComp != null)
                {
                    AbortActiveRepairOnBuildingInfection(cc);
                    CancelCurrentOrderObject(cmdComp);
                    _mCCommandableClearQueue?.Invoke(cmdComp, null);
                }

                InvalidateCommandCenterCache();

                var healthyCcs = GetAllCommandCenters(aliveOnly: true);
                if (healthyCcs.Count > 0)
                    RefreshLevelStateCommandCenter(healthyCcs[0]);

                if (!Determinism.LockstepClock.LoadingLevel && !IsLoadingSaveLevel())
                {
                    Sync.FactionOwnershipTracker.RedirectZombiesAwayFromFallenCommandCenter(cc);

                    if (Sync.CoopSessionManager.IsMultiFactionActive && Sync.FactionContextManager.IsInitialized)
                        Sync.FactionContextManager.RecalculateAllFactions();

                    RefreshCommandPanel();

                    byte owner = Sync.FactionOwnershipTracker.GetOwner(cc.ID);
                    if (owner == Patches.CommandInterceptor.LocalPlayerId)
                    {
                        Commands.CommandExecutor.ShowBannerOutsideDet(
                            Loc.T("cc.infected_self"),
                            Color.OrangeRed,
                            5000);
                    }
                    else if (owner != 0)
                    {
                        Commands.CommandExecutor.ShowBannerOutsideDet(
                            Loc.F("cc.infected_ally", owner),
                            Color.Orange,
                            4500);
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Error($"[GameBridge] ApplyRepairableCommandCenterInfection(ID={cc.ID}) failed", ex);
            }
        }

        public static void HandleCommandCenterRepaired(DXEntity cc)
        {
            if (cc == null || cc.Disposed) return;

            try
            {
                SetBuildingInfected(cc, false);
                InvokeEntityRefreshBodyMask(cc);
                InvokeStructureUpdateEnabled(cc);
                Sync.FactionOwnershipTracker.UnregisterFallenCommandCenter(cc.ID);
                InvalidateCommandCenterCache();
                RebuildEnergyGridNow();

                if (!Determinism.LockstepClock.LoadingLevel && !IsLoadingSaveLevel())
                {
                    if (!Sync.FactionOwnershipTracker.IsApplyingSyncedCcState)
                        Sync.CoopSessionManager.DispatchHostCommandCenterStateSync(cc.ID, 3);

                    if (Sync.CoopSessionManager.IsMultiFactionActive && Sync.FactionContextManager.IsInitialized)
                        Sync.FactionContextManager.RecalculateAllFactions();

                    RefreshCommandPanel();

                    byte owner = Sync.FactionOwnershipTracker.GetOwner(cc.ID);
                    if (owner == Patches.CommandInterceptor.LocalPlayerId)
                    {
                        Commands.CommandExecutor.ShowBannerOutsideDet(
                            Loc.T("cc.repaired_self"),
                            Color.LightGreen,
                            4000);
                    }
                    else if (owner != 0)
                    {
                        Commands.CommandExecutor.ShowBannerOutsideDet(
                            Loc.F("cc.repaired_ally", owner),
                            Color.LightSkyBlue,
                            3500);
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Error($"[GameBridge] HandleCommandCenterRepaired(ID={cc.ID}) failed", ex);
            }
        }

        public static bool TryInfectBuildingForTest(DXEntity building)
        {
            if (building == null || building.Disposed || TypeCInfected == null || TypeBuilding == null || !TypeBuilding.IsInstanceOfType(building))
                return false;
            if (IsBuildingInfected(building))
                return true;
            try
            {
                var comp = Activator.CreateInstance(TypeCInfected) as DXComponent;
                if (comp == null) return false;
                Determinism.LockstepClock.RunInDeterministicContext(() =>
                {
                    building.AddComponent(comp);
                    FlushStartFramePostMethods();
                });
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] TryInfectBuildingForTest(ID={building.ID}) failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Aligns a surviving Building's CInfected / Infected state on Client to match Host without
        /// shifting _syncedEntityIdCounter or spawning duplicate infected colonists.
        /// </summary>
        public static bool TrySetSyncedBuildingInfectionState(DXEntity building, bool targetInfected, int syncedInfectedLife = 0)
        {
            if (building == null || building.Disposed || TypeBuilding == null || !TypeBuilding.IsInstanceOfType(building))
                return false;
            bool curInfected = IsBuildingInfected(building);
            bool hasInfComp = TypeCInfected != null && FindComponent(building, TypeCInfected) != null;
            if (curInfected == targetInfected && (targetInfected ? hasInfComp : !hasInfComp))
                return false;

            Determinism.LockstepClock.EnterVisualVfxContext();
            int prevSyncedLife = PendingSyncedCcInfectedLife;
            PendingSyncedCcInfectedLife = syncedInfectedLife;
            try
            {
                if (!targetInfected)
                {
                    if (TypeCInfected != null && building.Components != null)
                    {
                        for (int ci = building.Components.Count - 1; ci >= 0; ci--)
                        {
                            var comp = building.Components[ci];
                            if (comp != null && TypeCInfected.IsInstanceOfType(comp))
                                building.RemoveComponent(comp);
                        }
                    }
                    FlushStartFramePostMethods();

                    SetBuildingInfected(building, false);
                    building.PhysicsDisabled = false;
                    building.UpdateWorldGrid(add: true);
                    if (building.Body == null)
                    {
                        DXEntity targetEnt = building;
                        DXPhysicWorld.Invoke(() =>
                        {
                            if (targetEnt != null && !targetEnt.Disposed && targetEnt.Body == null)
                                targetEnt.CreateBody();
                        });
                    }

                    if (IsCommandCenter(building))
                    {
                        Sync.FactionOwnershipTracker.UnregisterFallenCommandCenter(building.ID);
                        InvalidateCommandCenterCache();
                    }

                    InvokeBuildingRefreshEnergy(building, true);
                    InvokeEntityRefreshBodyMask(building);
                    InvokeStructureUpdateEnabled(building);
                    return true;
                }
                else
                {
                    if (TypeCInfected == null) return false;
                    if (IsCommandCenter(building))
                    {
                        if (!Sync.CoopSessionManager.IsMultiFactionActive
                            || Sync.CoopSessionManager.DefeatRule != Sync.MultiFactionDefeatRule.AllBasesLost
                            || GetAllCommandCenters(aliveOnly: true).Count <= 1)
                        {
                            return false;
                        }
                    }

                    AbortActiveRepairOnBuildingInfection(building);

                    if (!hasInfComp)
                    {
                        var comp = Activator.CreateInstance(TypeCInfected) as DXComponent;
                        if (comp == null) return false;
                        // Host already spawned any raised zombies on its synced ID stream; suppress local duplicate spawns.
                        _propCInfectedZombiesRaised?.SetValue(comp, true);
                        building.AddComponent(comp);
                        FlushStartFramePostMethods();
                    }
                    else
                    {
                        SetBuildingInfected(building, true);
                        if (IsCommandCenter(building))
                            ApplyRepairableCommandCenterInfection(building, syncedInfectedLife);
                        else
                            InvokeEntityRefreshBodyMask(building);
                    }

                    if (IsCommandCenter(building))
                        InvalidateCommandCenterCache();

                    InvokeStructureUpdateEnabled(building);
                    return true;
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] TrySetSyncedBuildingInfectionState(ID={building.ID}, target={targetInfected}) failed: {ex.Message}");
                return false;
            }
            finally
            {
                PendingSyncedCcInfectedLife = prevSyncedLife;
                Determinism.LockstepClock.ExitVisualVfxContext();
            }
        }

        public static bool CompleteOrClearActiveCommandCenterRepair(DXEntity cc)
        {
            return AbortActiveRepairOnBuildingInfection(cc);
        }

        public static bool IsRepairCommand(object cmd)
        {
            return cmd != null && TypeRepair != null && TypeRepair.IsInstanceOfType(cmd);
        }

        /// <summary>
        /// Deterministically cleans up an in-progress non-infected Repair when a building becomes infected.
        /// Vanilla CInfected calls CCommandable.CancelCurrentOrder(), which skips Repair because
        /// Repair.Cancelable == false, risking an orphaned IsBeingRepaired=true state if CBuilder or
        /// CCommandable later desyncs or resets.
        /// </summary>
        public static bool AbortActiveRepairOnBuildingInfection(DXEntity building)
        {
            if (building == null || building.Disposed || TypeStructure == null || !TypeStructure.IsInstanceOfType(building))
                return false;

            try
            {
                if (_typeCBuilderCached == null)
                    _typeCBuilderCached = GameAssembly?.GetType("ZX.Components.CBuilder");

                bool isBeingRepaired = _propStructureIsBeingRepaired != null && (bool)_propStructureIsBeingRepaired.GetValue(building);
                object cmdComp = GetCommandableObject(building);
                object curCmd = cmdComp != null ? GetCurrentCommandObject(cmdComp) : null;
                bool isRepairCmd = IsRepairCommand(curCmd);
                bool hasCBuilder = _typeCBuilderCached != null && FindComponent(building, _typeCBuilderCached) != null;

                if (!isBeingRepaired && !isRepairCmd)
                    return false;

                if (hasCBuilder && building.Components != null)
                {
                    for (int ci = building.Components.Count - 1; ci >= 0; ci--)
                    {
                        var comp = building.Components[ci];
                        if (comp != null && _typeCBuilderCached.IsInstanceOfType(comp))
                            building.RemoveComponent(comp);
                    }
                }

                if (isBeingRepaired && _propStructureIsBeingRepaired != null)
                    _propStructureIsBeingRepaired.SetValue(building, false);

                if (isRepairCmd && cmdComp != null && _mAdvanceCmdQueue != null)
                {
                    bool prevAuto = Patches.CommandInterceptor.InQueueAutoAdvance;
                    Patches.CommandInterceptor.InQueueAutoAdvance = true;
                    try { _mAdvanceCmdQueue.Invoke(cmdComp, null); }
                    finally { Patches.CommandInterceptor.InQueueAutoAdvance = prevAuto; }
                }

                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] AbortActiveRepairOnBuildingInfection(ID={building.ID}) failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Deterministically heals orphaned Structure.IsBeingRepaired == true states where either
        /// CCommandable.CurrentCommand is no longer Repair or CBuilder is detached (in which case
        /// ZXCommand.HasFinished returns false forever and Repair.Cancelable == false prevents manual cancel,
        /// permanently locking the structure even across snapshot reloads).
        /// </summary>
        public static bool NormalizeOrphanedStructureRepairState(DXEntity structure)
        {
            if (structure == null || structure.Disposed || TypeStructure == null || _propStructureIsBeingRepaired == null)
                return false;
            if (!TypeStructure.IsInstanceOfType(structure))
                return false;

            try
            {
                bool isBeingRepaired = (bool)_propStructureIsBeingRepaired.GetValue(structure);
                if (!isBeingRepaired)
                    return false;

                if (_typeCBuilderCached == null)
                    _typeCBuilderCached = GameAssembly?.GetType("ZX.Components.CBuilder");

                object cmdComp = GetCommandableObject(structure);
                object curCmd = cmdComp != null ? GetCurrentCommandObject(cmdComp) : null;
                bool isRepairCmd = IsRepairCommand(curCmd);
                bool hasCBuilder = _typeCBuilderCached != null && FindComponent(structure, _typeCBuilderCached) != null;

                if (isRepairCmd && hasCBuilder)
                    return false;

                if (hasCBuilder && structure.Components != null)
                {
                    for (int ci = structure.Components.Count - 1; ci >= 0; ci--)
                    {
                        var comp = structure.Components[ci];
                        if (comp != null && _typeCBuilderCached.IsInstanceOfType(comp))
                            structure.RemoveComponent(comp);
                    }
                }

                _propStructureIsBeingRepaired.SetValue(structure, false);

                if (isRepairCmd && cmdComp != null && _mAdvanceCmdQueue != null)
                {
                    bool prevAuto = Patches.CommandInterceptor.InQueueAutoAdvance;
                    Patches.CommandInterceptor.InQueueAutoAdvance = true;
                    try { _mAdvanceCmdQueue.Invoke(cmdComp, null); }
                    finally { Patches.CommandInterceptor.InQueueAutoAdvance = prevAuto; }
                }

                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] NormalizeOrphanedStructureRepairState(ID={structure.ID}) failed: {ex.Message}");
                return false;
            }
        }

        public static int NormalizeAllStructuresRepairState(DXGame game)
        {
            if (game == null || TypeStructure == null || _propStructureIsBeingRepaired == null)
                return 0;

            int healed = 0;
            try
            {
                IEnumerable<DXEntity> structs = game.EntitiesOfType(TypeStructure);
                if (structs == null) return 0;

                foreach (var s in structs)
                {
                    if (s != null && !s.Disposed && NormalizeOrphanedStructureRepairState(s))
                        healed++;
                }

                if (healed > 0)
                {
                    RefreshCommandPanel();
                    ModLogger.Info($"[RepairSelfHeal] Cleared orphaned IsBeingRepaired lock on {healed} structure(s).");
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] NormalizeAllStructuresRepairState failed: {ex.Message}");
            }
            return healed;
        }

        public static Dictionary<string, object> InspectEntityCommandsDiagnostic(DXEntity entity)
        {
            var res = new Dictionary<string, object>();
            if (entity == null)
            {
                res["ok"] = false;
                return res;
            }

            res["ok"] = true;
            res["id"] = entity.ID;
            res["type"] = entity.GetType().FullName;
            res["templateName"] = entity.Template?.Name ?? string.Empty;
            res["disposed"] = entity.Disposed;
            res["inScene"] = entity.InScene;
            res["enabled"] = IsEntityEnabled(entity);
            res["isPlayer"] = IsPlayerEntity(entity);
            res["owner"] = (int)Sync.FactionOwnershipTracker.GetOwner(entity.ID);
            res["canLocalSelect"] = Sync.FactionOwnershipTracker.CanLocalPlayerSelect(entity);
            res["isBeingBuilt"] = IsBuildingBeingBuilt(entity);
            res["isInfected"] = IsBuildingInfected(entity);
            res["canBeDestroyedParam"] = CanEntityBeDestroyedByDefaultParams(entity);
            res["canBeRepairedParam"] = CanEntityBeRepairedByDefaultParams(entity);

            object cBuildable = _typeCBuildable != null ? FindComponent(entity, _typeCBuildable) : null;
            res["hasCBuildable"] = cBuildable != null;
            res["buildFactor"] = cBuildable != null ? GetBuildableFactor(cBuildable) : -1f;

            var cmdList = new List<Dictionary<string, object>>();
            bool hasDestroy = false, destroyVis = false, destroyExec = false;
            bool hasRepair = false, repairVis = false, repairExec = false;
            int repairCmdId = 0;
            string repairErr = string.Empty;

            IList avail = GetAvailableCommandsForEntity(entity);
            var mVis = TypeZXCommand != null && TypeZXEntity != null
                ? AccessTools.Method(TypeZXCommand, ObfuscatedSymbols.Method_ZXCommand_IsVisible, new[] { TypeZXEntity })
                : null;
            if (avail != null)
            {
                for (int i = 0; i < avail.Count; i++)
                {
                    object cmd = avail[i];
                    if (cmd == null) continue;
                    string cType = cmd.GetType().FullName;
                    bool vis = mVis == null || Convert.ToBoolean(mVis.Invoke(cmd, new object[] { entity }));
                    bool exec = CanExecuteCommandOnEntity(cmd, entity);
                    int cid = GetCommandId(cmd);
                    if (TypeDestroy != null && TypeDestroy.IsInstanceOfType(cmd))
                    {
                        hasDestroy = true;
                        destroyVis = vis;
                        destroyExec = exec;
                    }
                    if (TypeRepair != null && TypeRepair.IsInstanceOfType(cmd))
                    {
                        hasRepair = true;
                        repairVis = vis;
                        repairExec = exec;
                        repairCmdId = cid;
                        repairErr = exec ? string.Empty : ((_fCmdErrorMsg?.GetValue(cmd) as string) ?? string.Empty);
                    }
                    cmdList.Add(new Dictionary<string, object>
                    {
                        ["id"] = cid,
                        ["type"] = cType,
                        ["entityType"] = GetBuildingTypeFromCommand(cmd)?.FullName ?? string.Empty,
                        ["visible"] = vis,
                        ["canExecute"] = exec
                    });
                }
            }

            res["hasDestroyInAvailable"] = hasDestroy;
            res["destroyIsVisible"] = destroyVis;
            res["destroyCanExecute"] = destroyExec;
            res["hasRepairInAvailable"] = hasRepair;
            res["repairIsVisible"] = repairVis;
            res["repairCanExecute"] = repairExec;
            res["repairCommandId"] = repairCmdId;
            res["repairError"] = repairErr;
            res["availableCount"] = cmdList.Count;
            res["commands"] = cmdList;
            res["x"] = Math.Round(entity.Position.X, 2);
            res["y"] = Math.Round(entity.Position.Y, 2);
            res["bodyCategoryMask"] = (long)entity._BodyCategoryMask;
            res["hasPeopleMask"] = (entity._BodyCategoryMask & 0x8000u) != 0u;
            res["attackCommandCenter"] = GetUnitAttackCommandCenter(entity);

            object bData = GetBDataObject(entity);
            if (bData != null)
            {
                PointF? bTarget = GetBDataTargetPosition(bData);
                if (bTarget.HasValue)
                {
                    res["bDataTargetX"] = Math.Round(bTarget.Value.X, 2);
                    res["bDataTargetY"] = Math.Round(bTarget.Value.Y, 2);
                }
                PointF? lastEnemy = GetBDataLastEnemyPosition(bData);
                if (lastEnemy.HasValue)
                {
                    res["lastEnemyX"] = Math.Round(lastEnemy.Value.X, 2);
                    res["lastEnemyY"] = Math.Round(lastEnemy.Value.Y, 2);
                }
                res["bDataTargetEntityId"] = GetBDataTargetEntity(bData)?.ID ?? 0UL;
            }

            object movable = GetMovableObject(entity);
            if (movable != null)
            {
                PointF? mTarget = GetMovableTargetPosition(movable);
                if (mTarget.HasValue)
                {
                    res["movableTargetX"] = Math.Round(mTarget.Value.X, 2);
                    res["movableTargetY"] = Math.Round(mTarget.Value.Y, 2);
                }
            }

            object watcher = GetWatcherObject(entity);
            if (watcher != null)
                res["watcherTargetId"] = GetWatcherTargetEntity(watcher)?.ID ?? 0UL;

            return res;
        }

        internal static volatile bool ForceShowAllMetersForTest;

        public static bool TrySetShowAllHealthBarsForTest(bool show)
        {
            ForceShowAllMetersForTest = show;
            if (!show)
                Determinism.CLifeSetShowAllMetersTestPatch.ResetToggleState(clearLatch: true);
            if (MethodCLifeSetShowAllMeters == null) return false;
            try
            {
                MethodCLifeSetShowAllMeters.Invoke(null, new object[] { show });
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static Dictionary<string, object> InspectEntityMeterDiagnostic(DXEntity entity)
        {
            var res = new Dictionary<string, object>();
            if (entity == null || entity.Disposed)
            {
                res["ok"] = false;
                return res;
            }

            res["ok"] = true;
            res["id"] = entity.ID;
            res["detActive"] = Determinism.LockstepClock.IsDeterministicModeActive;
            res["simTick"] = DXGame.Current?.IAIterationInt ?? 0;
            res["physUpdates"] = (long)DXPhysicWorld.NUpdates;
            res["renderIter"] = DXScene.Current?.Render_Iteration ?? 0;
            res["frameAlpha"] = Determinism.RenderVisualInterpolationPatch.CurrentFrameAlpha;
            res["entPosX"] = entity.Position.X;
            res["entPosY"] = entity.Position.Y;

            var body = entity.Body;
            res["hasBody"] = body != null;
            if (body != null)
            {
                res["bodyLastX"] = body.LastPositionComputed.X;
                res["bodyLastY"] = body.LastPositionComputed.Y;
                res["bodyCurX"] = body.PositionComputed.X;
                res["bodyCurY"] = body.PositionComputed.Y;
            }

            object life = TypeCLife != null ? FindComponent(entity, TypeCLife) : null;
            DXObject meter = (life != null && FieldCLifeEntityMeter != null)
                ? FieldCLifeEntityMeter.GetValue(life) as DXObject
                : null;
            res["hasLife"] = life != null;
            res["hasMeter"] = meter != null;
            res["showAllMeters"] = MethodCLifeIsShowAllMeters != null && (bool)MethodCLifeIsShowAllMeters.Invoke(null, null);

            float entHeight = 0f;
            if (_methodEntityGetDefaultParams != null && _pDefHeight != null)
            {
                try
                {
                    object defP = _methodEntityGetDefaultParams.Invoke(entity, null);
                    if (defP != null)
                        entHeight = Convert.ToSingle(_pDefHeight.GetValue(defP));
                }
                catch { }
            }
            res["entityHeight"] = entHeight;

            if (meter != null)
            {
                res["meterInScene"] = meter.Scene != null;
                res["meterVisible"] = meter.Visible;
                res["meterCenterX"] = meter.Center.X;
                res["meterCenterY"] = meter.Center.Y;
                PointF cachedWorld = Determinism.RenderVisualInterpolationPatch.GetMeterWorldPosition(entity, meter);
                res["meterWorldX"] = cachedWorld.X;
                res["meterWorldY"] = cachedWorld.Y;
            }

            var gridObj = DXIsometricGridObject.Current;
            if (gridObj != null)
            {
                PointF discObj = DXWorldGrid.ScenePointFromWorldPoint(entity.Position);
                discObj.Y -= entHeight;
                PointF discPx = gridObj.ObjectPointToPixelPoint(discObj, usePreComputedMatrix: true);
                res["discretePixelX"] = discPx.X;
                res["discretePixelY"] = discPx.Y;

                float alpha = Determinism.RenderVisualInterpolationPatch.CurrentFrameAlpha;
                if (alpha >= 0f && Determinism.RenderVisualInterpolationPatch.TryGetInterpPair(entity, out PointF lp, out PointF cp))
                {
                    PointF ip = lp == cp ? cp : new PointF(lp.X + (cp.X - lp.X) * alpha, lp.Y + (cp.Y - lp.Y) * alpha);
                    PointF interpObj = DXWorldGrid.ScenePointFromWorldPoint(ip);
                    interpObj.Y -= entHeight;
                    PointF interpPx = gridObj.ObjectPointToPixelPoint(interpObj, usePreComputedMatrix: true);
                    res["interpPixelX"] = interpPx.X;
                    res["interpPixelY"] = interpPx.Y;
                }
            }

            return res;
        }

        // ====================================================================
        // Workshop Placeholder CustomLevel.TABLevel Generation & Verification
        // ====================================================================

        /// <summary>
        /// Generates a genuine, minimal CustomLevel.TABLevel using the engine's native ZXModFileCustomLevel
        /// and ZipSerializer.WriteCrypted so that subscribing to TABCoopMod on Steam Workshop never triggers
        /// the vanilla ZipSerializer.Current.Password leak when opening the Custom Levels menu, even on
        /// vanilla clients that have not installed TABCoopMod into the game root yet.
        /// </summary>
        public static Dictionary<string, object> GenerateWorkshopPlaceholderLevel(string outputPath)
        {
            if (TypeZXModFileCustomLevel == null || _methodZXFileWrite == null)
                throw new InvalidOperationException("ZXModFileCustomLevel bindings are not initialized.");
            if (string.IsNullOrWhiteSpace(outputPath))
                throw new ArgumentException("outputPath must not be empty.", nameof(outputPath));

            string fullPath = System.IO.Path.GetFullPath(outputPath);
            if (!string.Equals(System.IO.Path.GetFileName(fullPath), "CustomLevel.TABLevel", StringComparison.Ordinal))
            {
                string dir = System.IO.Path.GetDirectoryName(fullPath) ?? ".";
                fullPath = System.IO.Path.Combine(dir, "CustomLevel.TABLevel");
            }

            string parentDir = System.IO.Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parentDir))
                System.IO.Directory.CreateDirectory(parentDir);

            object modLevel = Activator.CreateInstance(TypeZXModFileCustomLevel, nonPublic: true);

            AccessTools.Property(TypeZXModFile, "ID")?.SetValue(
                modLevel,
                new Guid("38401117-2700-4c6f-9f70-746162636f6f"),
                null);
            AccessTools.Property(TypeZXModFile, "ProjectAuthorName")?.SetValue(modLevel, "TABCoopMod", null);
            AccessTools.Property(TypeZXModFile, "ProjectName")?.SetValue(
                modLevel,
                "~ [MOD说明] TABCoopMod 多人合作联机 Mod / Co-op Install Guide",
                null);

            string description =
                "【说明：本条目是 TABCoopMod 联机模组的创意工坊兼容占位文件，并非独立地图】\r\n" +
                "原版游戏打开“自定义地图”列表时会无条件读取所有已订阅工坊目录下的 CustomLevel.TABLevel；" +
                "若工坊 Mod 目录缺少该文件，会触发原版 ZipSerializer 密码未重置缺陷并导致后续进入对局闪退。" +
                "附带本兼容文件可彻底避免此问题（即使尚未安装 Mod 本体）。\r\n\r\n" +
                "【如何安装并开启 2~3 人合作联机】\r\n" +
                "1. 完全关闭游戏，打开工坊目录（steamapps\\workshop\\content\\644930\\3840111727）。\r\n" +
                "2. 将目录内全部文件复制覆盖至《They Are Billions》游戏根目录（与 TheyAreBillions.exe 同级）。\r\n" +
                "3. 启动游戏，点击主菜单新增的【多人合作模式 / CO-OP MULTIPLAYER】即可联机！\r\n\r\n" +
                "[Steam Workshop Compatibility Placeholder for TABCoopMod]\r\n" +
                "Copy all files from Workshop folder 3840111727 into your They Are Billions root directory " +
                "(next to TheyAreBillions.exe), restart the game, and click CO-OP MULTIPLAYER on the Main Menu.";
            AccessTools.Property(TypeZXModFile, "ProjectDescription")?.SetValue(modLevel, description, null);

            DXLevel level = AccessTools.Property(TypeZXModFileCustomLevel, "Level")?.GetValue(modLevel, null) as DXLevel;
            if (level?.Extension != null)
            {
                Type extType = level.Extension.GetType();
                AccessTools.Property(extType, "ForceRandomGeneration")?.SetValue(level.Extension, true, null);
                AccessTools.Property(extType, "GoalColonists")?.SetValue(level.Extension, (int?)1500, null);
                AccessTools.Property(extType, "GoalSurviveLastSwarm")?.SetValue(level.Extension, (bool?)true, null);
            }

            using (Bitmap preview = CreateWorkshopPlaceholderPreviewBitmap())
            {
                AccessTools.Property(TypeZXModFile, "PreviewImage")?.SetValue(modLevel, preview, null);
                _methodZXFileWrite.Invoke(modLevel, new object[] { fullPath });
            }

            var fi = new System.IO.FileInfo(fullPath);
            return new Dictionary<string, object>
            {
                ["path"] = fullPath,
                ["sizeBytes"] = fi.Exists ? fi.Length : 0L,
                ["passwordAfterWrite"] = DXVision.Serialization.ZipSerializer.Current?.Password
            };
        }

        private static Bitmap CreateWorkshopPlaceholderPreviewBitmap()
        {
            var bmp = new Bitmap(320, 180, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                g.Clear(Color.FromArgb(20, 25, 33));

                using (var gridPen = new Pen(Color.FromArgb(34, 42, 54), 1f))
                {
                    for (int x = 16; x < 320; x += 24) g.DrawLine(gridPen, x, 0, x, 180);
                    for (int y = 16; y < 180; y += 24) g.DrawLine(gridPen, 0, y, 320, y);
                }

                using (var borderPen = new Pen(Color.FromArgb(208, 168, 64), 3f))
                {
                    g.DrawRectangle(borderPen, 3, 3, 313, 173);
                }
                using (var innerPen = new Pen(Color.FromArgb(88, 74, 38), 1f))
                {
                    g.DrawRectangle(innerPen, 9, 9, 301, 161);
                }

                string fontName = "Microsoft YaHei";
                try
                {
                    using (var test = new Font(fontName, 10f))
                    {
                        if (!string.Equals(test.Name, fontName, StringComparison.OrdinalIgnoreCase))
                            fontName = FontFamily.GenericSansSerif.Name;
                    }
                }
                catch { fontName = FontFamily.GenericSansSerif.Name; }

                var sfCenter = new StringFormat
                {
                    Alignment = StringAlignment.Center,
                    LineAlignment = StringAlignment.Center
                };

                using (var titleFont = new Font(fontName, 22f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var subFont = new Font(fontName, 13f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var noteFont = new Font(fontName, 11f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var goldBrush = new SolidBrush(Color.FromArgb(236, 198, 92)))
                using (var whiteBrush = new SolidBrush(Color.FromArgb(232, 238, 245)))
                using (var mutedBrush = new SolidBrush(Color.FromArgb(164, 178, 196)))
                {
                    g.DrawString("TABCoopMod", titleFont, goldBrush, new RectangleF(12, 26, 296, 36), sfCenter);
                    g.DrawString("2~3P 多人合作联机 Mod", subFont, whiteBrush, new RectangleF(12, 68, 296, 26), sfCenter);
                    g.DrawString("CO-OP MULTIPLAYER", subFont, goldBrush, new RectangleF(12, 94, 296, 24), sfCenter);
                    g.DrawString("创意工坊兼容占位文件 · 请复制至游戏根目录安装", noteFont, mutedBrush, new RectangleF(12, 130, 296, 28), sfCenter);
                }
            }
            return bmp;
        }

        /// <summary>
        /// End-to-end verification of both CustomLevel.TABLevel deserialization and the
        /// ZipSerializerReadCryptedGuardPatch protection against missing/corrupt Workshop files.
        /// </summary>
        public static Dictionary<string, object> VerifyCustomLevelAndPasswordGuard(string validLevelPath)
        {
            if (_methodZXFileInfoRead == null || _methodZXFileRead == null)
                throw new InvalidOperationException("ZXFileInfo / ZXFile bindings are not initialized.");

            var result = new Dictionary<string, object>();

            // 1. Read Info and Data from the generated CustomLevel.TABLevel
            object fileInfo = _methodZXFileInfoRead.Invoke(null, new object[] { validLevelPath });
            string title = AccessTools.Property(TypeZXFileInfo, "Title")?.GetValue(fileInfo, null) as string;
            string author = AccessTools.Property(TypeZXFileInfo, "Author")?.GetValue(fileInfo, null) as string;
            string desc = AccessTools.Property(TypeZXFileInfo, "Description")?.GetValue(fileInfo, null) as string;
            Bitmap preview = AccessTools.Property(TypeZXFileInfo, "PreviewImage")?.GetValue(fileInfo, null) as Bitmap;
            string pwdAfterInfo = DXVision.Serialization.ZipSerializer.Current?.Password;

            object modFile = _methodZXFileRead.Invoke(null, new object[] { validLevelPath });
            DXLevel level = AccessTools.Property(TypeZXModFileCustomLevel, "Level")?.GetValue(modFile, null) as DXLevel;
            bool forceRandom = false;
            if (level?.Extension != null)
            {
                object fr = AccessTools.Property(level.Extension.GetType(), "ForceRandomGeneration")?.GetValue(level.Extension, null);
                if (fr is bool b) forceRandom = b;
            }
            string pwdAfterData = DXVision.Serialization.ZipSerializer.Current?.Password;

            result["validInfoLoaded"] = fileInfo != null;
            result["title"] = title ?? string.Empty;
            result["author"] = author ?? string.Empty;
            result["descLength"] = desc?.Length ?? 0;
            result["previewWidth"] = preview?.Width ?? 0;
            result["previewHeight"] = preview?.Height ?? 0;
            result["levelNCells"] = level?.NCells ?? 0;
            result["forceRandomGeneration"] = forceRandom;
            result["passwordAfterValidRead"] = pwdAfterData ?? pwdAfterInfo;

            // 2. Simulate missing Workshop CustomLevel.TABLevel (e.g. non-map plugin folder)
            string missingPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "TABCoop_MissingWorkshop_" + Guid.NewGuid().ToString("N"), "CustomLevel.TABLevel");
            var swMissing = System.Diagnostics.Stopwatch.StartNew();
            bool missingThrew = false;
            try
            {
                _methodZXFileInfoRead.Invoke(null, new object[] { missingPath });
            }
            catch
            {
                missingThrew = true;
            }
            swMissing.Stop();
            result["missingThrewCleanly"] = missingThrew;
            result["missingElapsedMs"] = swMissing.Elapsed.TotalMilliseconds;
            result["passwordAfterMissing"] = DXVision.Serialization.ZipSerializer.Current?.Password;

            // 3. Simulate corrupt non-zip CustomLevel.TABLevel
            string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "TABCoop_CorruptWorkshop_" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(tempDir);
            string corruptPath = System.IO.Path.Combine(tempDir, "CustomLevel.TABLevel");
            try
            {
                System.IO.File.WriteAllText(corruptPath, "NOT_A_VALID_ZIP_ARCHIVE");
                bool corruptThrew = false;
                try
                {
                    _methodZXFileInfoRead.Invoke(null, new object[] { corruptPath });
                }
                catch
                {
                    corruptThrew = true;
                }
                result["corruptThrewCleanly"] = corruptThrew;
                result["passwordAfterCorrupt"] = DXVision.Serialization.ZipSerializer.Current?.Password;
            }
            finally
            {
                try { System.IO.Directory.Delete(tempDir, recursive: true); } catch { }
            }

            // 4. Verify unencrypted ZipSerializer.Read still works immediately afterwards
            string unencDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "TABCoop_UnencProbe_" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(unencDir);
            string unencPath = System.IO.Path.Combine(unencDir, "probe.dat");
            try
            {
                DXVision.Serialization.ZipSerializer.Write(unencPath, "probe", "ok_unencrypted");
                string readBack = DXVision.Serialization.ZipSerializer.Read(unencPath, "probe") as string;
                result["unencryptedReadBack"] = readBack ?? string.Empty;
            }
            finally
            {
                try { System.IO.Directory.Delete(unencDir, recursive: true); } catch { }
            }

            return result;
        }

        // ====================================================================
        // Co-op Extended Tech Tree (Doc 25) Bridge Helpers & Fast Delegates
        // ====================================================================

        private static void TryCompileCoopTechFastDelegates()
        {
            const BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            // 1. Fast zero-reflection ratio: DefaultValues.(Walk/Run)Speed / Params.(Walk/Run)Speed
            try
            {
                if (TypeCMovable != null && _pDefDefaultValues != null && _pDefWalkSpeed != null && _pDefRunSpeed != null)
                {
                    Type entDefType = _methodEntityGetDefaultParams?.ReturnType;
                    MethodInfo gMode = TypeCMovable.GetProperty("MovementMode", bf)?.GetGetMethod(true);
                    MethodInfo gParams = TypeCMovable.GetProperty("Params", bf)?.GetGetMethod(true);
                    MethodInfo gDefVals = _pDefDefaultValues.GetGetMethod(true);
                    MethodInfo gWalk = _pDefWalkSpeed.GetGetMethod(true);
                    MethodInfo gRun = _pDefRunSpeed.GetGetMethod(true);

                    if (entDefType != null && gMode != null && gParams != null && gDefVals != null && gWalk != null && gRun != null)
                    {
                        var dm = new DynamicMethod(
                            "TABCoop_MovableDefaultSpeedRatio",
                            typeof(float),
                            new[] { typeof(object) },
                            typeof(GameBridge).Module,
                            skipVisibility: true);
                        var il = dm.GetILGenerator();
                        var locMov = il.DeclareLocal(TypeCMovable);
                        var locMode = il.DeclareLocal(typeof(int));
                        var locCur = il.DeclareLocal(entDefType);
                        var locDef = il.DeclareLocal(entDefType);
                        var locCurSpd = il.DeclareLocal(typeof(float));
                        var locDefSpd = il.DeclareLocal(typeof(float));

                        var lblRetZero = il.DefineLabel();
                        var lblRetOne = il.DefineLabel();
                        var lblUseRun = il.DefineLabel();
                        var lblCompute = il.DefineLabel();

                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Isinst, TypeCMovable);
                        il.Emit(OpCodes.Stloc, locMov);
                        il.Emit(OpCodes.Ldloc, locMov);
                        il.Emit(OpCodes.Brfalse, lblRetOne);

                        il.Emit(OpCodes.Ldloc, locMov);
                        il.Emit(OpCodes.Callvirt, gMode);
                        il.Emit(OpCodes.Stloc, locMode);
                        // TMovementMode.Jump == 3 -> do not boost jump speed
                        il.Emit(OpCodes.Ldloc, locMode);
                        il.Emit(OpCodes.Ldc_I4_3);
                        il.Emit(OpCodes.Beq, lblRetZero);

                        il.Emit(OpCodes.Ldloc, locMov);
                        il.Emit(OpCodes.Callvirt, gParams);
                        il.Emit(OpCodes.Stloc, locCur);
                        il.Emit(OpCodes.Ldloc, locCur);
                        il.Emit(OpCodes.Brfalse, lblRetOne);

                        il.Emit(OpCodes.Ldloc, locCur);
                        il.Emit(OpCodes.Callvirt, gDefVals);
                        il.Emit(OpCodes.Isinst, entDefType);
                        il.Emit(OpCodes.Stloc, locDef);
                        il.Emit(OpCodes.Ldloc, locDef);
                        il.Emit(OpCodes.Brfalse, lblRetOne);

                        // Walk (0) or WalkFast (1) -> WalkSpeed; else RunSpeed
                        il.Emit(OpCodes.Ldloc, locMode);
                        il.Emit(OpCodes.Ldc_I4_1);
                        il.Emit(OpCodes.Bgt, lblUseRun);

                        il.Emit(OpCodes.Ldloc, locCur);
                        il.Emit(OpCodes.Callvirt, gWalk);
                        il.Emit(OpCodes.Stloc, locCurSpd);
                        il.Emit(OpCodes.Ldloc, locDef);
                        il.Emit(OpCodes.Callvirt, gWalk);
                        il.Emit(OpCodes.Stloc, locDefSpd);
                        il.Emit(OpCodes.Br, lblCompute);

                        il.MarkLabel(lblUseRun);
                        il.Emit(OpCodes.Ldloc, locCur);
                        il.Emit(OpCodes.Callvirt, gRun);
                        il.Emit(OpCodes.Stloc, locCurSpd);
                        il.Emit(OpCodes.Ldloc, locDef);
                        il.Emit(OpCodes.Callvirt, gRun);
                        il.Emit(OpCodes.Stloc, locDefSpd);

                        il.MarkLabel(lblCompute);
                        il.Emit(OpCodes.Ldloc, locCurSpd);
                        il.Emit(OpCodes.Ldc_R4, 0.0001f);
                        il.Emit(OpCodes.Ble_Un, lblRetOne);
                        il.Emit(OpCodes.Ldloc, locDefSpd);
                        il.Emit(OpCodes.Ldc_R4, 0f);
                        il.Emit(OpCodes.Ble_Un, lblRetOne);

                        il.Emit(OpCodes.Ldloc, locDefSpd);
                        il.Emit(OpCodes.Ldloc, locCurSpd);
                        il.Emit(OpCodes.Div);
                        il.Emit(OpCodes.Ret);

                        il.MarkLabel(lblRetZero);
                        il.Emit(OpCodes.Ldc_R4, 0f);
                        il.Emit(OpCodes.Ret);

                        il.MarkLabel(lblRetOne);
                        il.Emit(OpCodes.Ldc_R4, 1f);
                        il.Emit(OpCodes.Ret);

                        _fastMovableDefaultSpeedRatio = (Func<object, float>)dm.CreateDelegate(typeof(Func<object, float>));
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] Failed to compile _fastMovableDefaultSpeedRatio: {ex.Message}");
                _fastMovableDefaultSpeedRatio = null;
            }

            // 2. Fast zero-reflection zombie WaitDuration increment: bData.WaitDuration += extraMs
            try
            {
                if (TypeZXEntity != null && _mGetEntityBehaviour != null)
                {
                    Type cBehType = _mGetEntityBehaviour.ReturnType;
                    MethodInfo gBeh = cBehType?.GetProperty("Behaviour", bf)?.GetGetMethod(true);
                    MethodInfo gData = gBeh?.ReturnType?.GetProperty("Data", bf)?.GetGetMethod(true);
                    PropertyInfo pWait = typeof(DXBehaviourData).GetProperty("WaitDuration", bf);
                    MethodInfo gWait = pWait?.GetGetMethod(true);
                    MethodInfo sWait = pWait?.GetSetMethod(true);

                    if (gBeh != null && gData != null && gWait != null && sWait != null)
                    {
                        var dm = new DynamicMethod(
                            "TABCoop_ZombieAddWaitMs",
                            typeof(bool),
                            new[] { typeof(DXEntity), typeof(int) },
                            typeof(GameBridge).Module,
                            skipVisibility: true);
                        var il = dm.GetILGenerator();
                        var locEnt = il.DeclareLocal(TypeZXEntity);
                        var locComp = il.DeclareLocal(cBehType);
                        var locBeh = il.DeclareLocal(gBeh.ReturnType);
                        var locData = il.DeclareLocal(typeof(DXBehaviourData));
                        var lblFalse = il.DefineLabel();

                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Isinst, TypeZXEntity);
                        il.Emit(OpCodes.Stloc, locEnt);
                        il.Emit(OpCodes.Ldloc, locEnt);
                        il.Emit(OpCodes.Brfalse, lblFalse);

                        il.Emit(OpCodes.Ldloc, locEnt);
                        il.Emit(OpCodes.Callvirt, _mGetEntityBehaviour);
                        il.Emit(OpCodes.Stloc, locComp);
                        il.Emit(OpCodes.Ldloc, locComp);
                        il.Emit(OpCodes.Brfalse, lblFalse);

                        il.Emit(OpCodes.Ldloc, locComp);
                        il.Emit(OpCodes.Callvirt, gBeh);
                        il.Emit(OpCodes.Stloc, locBeh);
                        il.Emit(OpCodes.Ldloc, locBeh);
                        il.Emit(OpCodes.Brfalse, lblFalse);

                        il.Emit(OpCodes.Ldloc, locBeh);
                        il.Emit(OpCodes.Callvirt, gData);
                        il.Emit(OpCodes.Isinst, typeof(DXBehaviourData));
                        il.Emit(OpCodes.Stloc, locData);
                        il.Emit(OpCodes.Ldloc, locData);
                        il.Emit(OpCodes.Brfalse, lblFalse);

                        il.Emit(OpCodes.Ldloc, locData);
                        il.Emit(OpCodes.Ldloc, locData);
                        il.Emit(OpCodes.Callvirt, gWait);
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Callvirt, sWait);

                        il.Emit(OpCodes.Ldc_I4_1);
                        il.Emit(OpCodes.Ret);

                        il.MarkLabel(lblFalse);
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ret);

                        _fastZombieAddWaitMs = (Func<DXEntity, int, bool>)dm.CreateDelegate(typeof(Func<DXEntity, int, bool>));
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] Failed to compile _fastZombieAddWaitMs: {ex.Message}");
                _fastZombieAddWaitMs = null;
            }
        }

        public static bool IsGameLanguageKnown =>
            DXGame.Current != null && _fZXGameLanguage?.GetValue(null) != null;

        public static bool IsGameLanguageChinese()
        {
            try
            {
                object val = _fZXGameLanguage?.GetValue(null);
                if (val == null) return false;
                string s = val.ToString();
                return s == "CHS" || s == "CHT";
            }
            catch
            {
                return false;
            }
        }

        public static IList GetAllGameCommandsList()
        {
            object game = DXGame.Current;
            if (game == null || _fieldZXGameAllCommands == null) return null;
            return _fieldZXGameAllCommands.GetValue(game) as IList;
        }

        public static object CreateCoopTechCommandInstance(int fixedCommandId)
        {
            if (TypeTechnology == null || _pCmdId == null) return null;
            try
            {
                object inst = Activator.CreateInstance(TypeTechnology, nonPublic: true);
                if (inst != null)
                    _pCmdId.SetValue(inst, fixedCommandId, null);
                return inst;
            }
            catch (Exception ex)
            {
                ModLogger.Error($"[GameBridge] CreateCoopTechCommandInstance(0x{fixedCommandId:X}) failed", ex);
                return null;
            }
        }

        public static bool PopulateCoopTechDefaultParams(
            object cmd,
            int goldCost,
            float buildingTimeFactor,
            int order,
            int panelPosition,
            Type availableFor,
            Type buildingRequisite,
            string description)
        {
            if (cmd == null || TypeZXCommandDefaultParams == null || _mCmdSetDefaultParams == null)
                return false;

            try
            {
                object CreateParamsObj()
                {
                    object p = Activator.CreateInstance(TypeZXCommandDefaultParams, nonPublic: true);
                    _pCmdDefOrder?.SetValue(p, order, null);
                    _pCmdDefPanelPos?.SetValue(p, panelPosition, null);
                    _pCmdDefDesc?.SetValue(p, description ?? string.Empty, null);
                    _pCmdDefAvailableFor?.SetValue(p, availableFor != null ? new List<Type> { availableFor } : new List<Type>(), null);
                    _pCmdDefShowAsCmd?.SetValue(p, true, null);
                    _pCmdDefOnlyOne?.SetValue(p, true, null);
                    _pCmdDefBuildTimeFactor?.SetValue(p, buildingTimeFactor, null);
                    _pCmdDefGoldCost?.SetValue(p, goldCost, null);
                    _pCmdDefWoodCost?.SetValue(p, 0, null);
                    _pCmdDefStoneCost?.SetValue(p, 0, null);
                    _pCmdDefIronCost?.SetValue(p, 0, null);
                    _pCmdDefOilCost?.SetValue(p, 0, null);
                    _pCmdDefBuildingRequisite?.SetValue(p, buildingRequisite, null);
                    return p;
                }

                object dp = CreateParamsObj();
                object defClone = CreateParamsObj();
                _pCmdDefDefaultValues?.SetValue(dp, defClone, null);

                _mCmdSetDefaultParams.Invoke(cmd, new[] { dp });
                _mCmdRefreshCostCache?.Invoke(cmd, null);
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Error("[GameBridge] PopulateCoopTechDefaultParams failed", ex);
                return false;
            }
        }

        public static int GetCommandPanelPosition(object cmd)
        {
            if (cmd == null) return 0;
            try
            {
                var p = cmd.GetType().GetProperty("PanelPosition", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null)
                {
                    object v = p.GetValue(cmd, null);
                    if (v is int iv) return iv;
                }
            }
            catch { }
            try
            {
                object dp = _mCmdGetDefaultParams?.Invoke(cmd, null);
                if (dp != null && _pCmdDefPanelPos != null)
                {
                    object v = _pCmdDefPanelPos.GetValue(dp, null);
                    if (v is int iv) return iv;
                }
            }
            catch { }
            return 0;
        }

        public static void SetCommandPanelPosition(object cmd, int panelPosition)
        {
            if (cmd == null || _mCmdGetDefaultParams == null || _pCmdDefPanelPos == null) return;
            try
            {
                object dp = _mCmdGetDefaultParams.Invoke(cmd, null);
                if (dp != null)
                {
                    _pCmdDefPanelPos.SetValue(dp, panelPosition, null);
                    object defVals = _pCmdDefDefaultValues?.GetValue(dp, null);
                    if (defVals != null)
                        _pCmdDefPanelPos.SetValue(defVals, panelPosition, null);
                }
            }
            catch { }
        }

        public static void SetCommandDescription(object cmd, string description)
        {
            if (cmd == null || _mCmdGetDefaultParams == null || _pCmdDefDesc == null) return;
            try
            {
                object dp = _mCmdGetDefaultParams.Invoke(cmd, null);
                if (dp != null)
                    _pCmdDefDesc.SetValue(dp, description ?? string.Empty, null);
            }
            catch { }
        }

        public static DXProjectImage GetEntityPortraitImageByType(Type entityType)
        {
            if (entityType == null) return null;
            try
            {
                var game = DXGame.Current;
                var ent = game?.GetEntityFromType(entityType);
                if (ent == null || _mEntityGetPortraitImage == null) return null;
                return _mEntityGetPortraitImage.Invoke(ent, null) as DXProjectImage;
            }
            catch
            {
                return null;
            }
        }

        public static void RemoveOnlyOnceCommandFromBuilding(DXEntity building, int commandId)
        {
            if (building == null || _pBldgOnlyOnceCmdsExecuted == null || TypeBuilding == null || !TypeBuilding.IsInstanceOfType(building))
                return;
            try
            {
                if (_pBldgOnlyOnceCmdsExecuted.GetValue(building, null) is IList<int> list)
                {
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        if (list[i] == commandId)
                            list.RemoveAt(i);
                    }
                }
            }
            catch { }
        }

        public static float GetMovableDefaultSpeedRatio(object movableComp)
        {
            if (movableComp == null) return 1f;
            var fast = _fastMovableDefaultSpeedRatio;
            if (fast != null) return fast(movableComp);
            return 1f;
        }

        public static int TryGetCommandAttackCycleMs(object zxCmd)
        {
            if (zxCmd == null) return 0;
            if (_cmdAttackCycleMsCache.TryGetValue(zxCmd, out int cached))
                return cached;

            int cycle = 0;
            try
            {
                object dp = _mCmdGetDefaultParams?.Invoke(zxCmd, null);
                if (dp != null)
                {
                    int pre = _pCmdDefTimePreAction != null ? (int)_pCmdDefTimePreAction.GetValue(dp, null) : 0;
                    int act = _pCmdDefTimeAction != null ? (int)_pCmdDefTimeAction.GetValue(dp, null) : 0;
                    int post = _pCmdDefTimePostAction != null ? (int)_pCmdDefTimePostAction.GetValue(dp, null) : 0;
                    int load = _pCmdDefTimeLoad != null ? (int)_pCmdDefTimeLoad.GetValue(dp, null) : 0;
                    cycle = Math.Max(0, pre + act + post + load);
                }
            }
            catch { cycle = 0; }

            _cmdAttackCycleMsCache[zxCmd] = cycle;
            return cycle;
        }

        public static void ClearCommandAttackCycleCache()
        {
            _cmdAttackCycleMsCache.Clear();
        }

        public static bool TryAddZombieWaitDurationMs(DXEntity zombie, int extraMs)
        {
            if (zombie == null || extraMs <= 0) return false;
            var fast = _fastZombieAddWaitMs;
            if (fast != null)
                return fast(zombie, extraMs);
            return false;
        }

        public static bool IsShockingTowerEntity(object ent) =>
            ent != null && TypeShockingTower != null && TypeShockingTower.IsInstanceOfType(ent);

        public static bool IsMechanicalOilUnit(DXEntity ent, out int rawOilUpkeep)
        {
            rawOilUpkeep = 0;
            if (ent == null || ent.Disposed) return false;
            if (_typeUnit == null || !_typeUnit.IsInstanceOfType(ent)) return false;
            object dp = GetEntityDefaultParamsBoxed(ent);
            if (dp == null || _pDefOilGen == null) return false;
            int og = (int)_pDefOilGen.GetValue(dp, null);
            if (og < 0)
            {
                rawOilUpkeep = -og;
                return true;
            }
            return false;
        }

        public static int GetTrainCommandOilUpkeep(object trainCmd)
        {
            if (trainCmd == null || TypeTrain == null || !TypeTrain.IsInstanceOfType(trainCmd)) return 0;
            try
            {
                object tmplEnt = _pTrainEntity?.GetValue(trainCmd, null);
                if (tmplEnt is DXEntity ent && IsMechanicalOilUnit(ent, out int raw))
                    return raw;
            }
            catch { }
            return 0;
        }

        public static int GetLevelStateOilProduction()
        {
            object ls = CurrentLevelState;
            if (ls == null || _pLsOilProd == null) return 0;
            try { return (int)_pLsOilProd.GetValue(ls, null); }
            catch { return 0; }
        }

        public static void SetLevelStateOilProduction(int val)
        {
            object ls = CurrentLevelState;
            if (ls == null || _pLsOilProd == null) return;
            try { _pLsOilProd.SetValue(ls, val, null); }
            catch { }
        }

        public static int GetLevelStateOilProductionReserved()
        {
            object ls = CurrentLevelState;
            if (ls == null || _pLsOilProdRes == null) return 0;
            try { return (int)_pLsOilProdRes.GetValue(ls, null); }
            catch { return 0; }
        }

        public static void SetLevelStateOilProductionReserved(int val)
        {
            object ls = CurrentLevelState;
            if (ls == null || _pLsOilProdRes == null) return;
            try { _pLsOilProdRes.SetValue(ls, val, null); }
            catch { }
        }

        public static void AdjustLevelStateOilDirect(int delta)
        {
            if (delta == 0) return;
            object ls = CurrentLevelState;
            if (ls == null || _fLsOil == null || _fLsStorage == null) return;
            try
            {
                int cur = (int)_fLsOil.GetValue(ls);
                int cap = Math.Max(50, (int)_fLsStorage.GetValue(ls));
                int next = Math.Max(0, Math.Min(cap, cur + delta));
                _fLsOil.SetValue(ls, next);
            }
            catch { }
        }

        public static string GetHelpExtraDescription(object zxHelp)
        {
            if (zxHelp == null || _pHelpExtraDesc == null) return null;
            try { return _pHelpExtraDesc.GetValue(zxHelp, null) as string; }
            catch { return null; }
        }

        public static void SetHelpExtraDescription(object zxHelp, string text)
        {
            if (zxHelp == null || _pHelpExtraDesc == null) return;
            try { _pHelpExtraDesc.SetValue(zxHelp, text, null); }
            catch { }
        }

        public static void EnqueueLevelNotification(Point? cell, string message, Color color, DXProjectImage icon = null)
        {
            if (string.IsNullOrEmpty(message) || _mLevelSysEnqueueNotif == null) return;
            object sys = LevelSystemInstance;
            if (sys == null) return;
            try
            {
                _mLevelSysEnqueueNotif.Invoke(sys, new object[] { cell, message, color, icon });
            }
            catch { }
        }

        public static void DumpCoopTechBaselineParamsToLog()
        {
            try
            {
                var game = DXGame.Current;
                if (game == null) return;

                string[] probeEntities =
                {
                    "ZX.Entities.ZombieVenom",
                    "ZX.Entities.ZombieStrongA",
                    "ZX.Entities.ZombieHarpy",
                    "ZX.Entities.ZombieGiant",
                    "ZX.Entities.ZombieMutant",
                    "ZX.Entities.Ranger",
                    "ZX.Entities.SoldierRegular",
                    "ZX.Entities.Sniper",
                    "ZX.Entities.Lucifer",
                    "ZX.Entities.Thanatos",
                    "ZX.Entities.Titan",
                    "ZX.Entities.WallWood",
                    "ZX.Entities.WallStone",
                    "ZX.Entities.Ballista",
                    "ZX.Entities.ShockingTower",
                    "ZX.Entities.Executor",
                    "ZX.Entities.TheTransmutator"
                };

                var sb = new System.Text.StringBuilder(1024);
                sb.Append("[CoopTechBaseline] Vanilla Entity Params:");
                for (int i = 0; i < probeEntities.Length; i++)
                {
                    Type t = GameAssembly?.GetType(probeEntities[i]);
                    if (t == null) continue;
                    var ent = game.GetEntityFromType(t) as DXEntity;
                    object dp = ent != null ? GetEntityDefaultParamsBoxed(ent) : null;
                    if (dp == null) continue;

                    int life = _pDefLife != null ? (int)_pDefLife.GetValue(dp, null) : 0;
                    int defLife = _pDefDeffensesLife != null ? (int)_pDefDeffensesLife.GetValue(dp, null) : 0;
                    float armor = _pDefArmor != null ? (float)_pDefArmor.GetValue(dp, null) : 0f;
                    float vdf = _pDefVenomDamageFactor != null ? (float)_pDefVenomDamageFactor.GetValue(dp, null) : 1f;
                    int oilGen = _pDefOilGen != null ? (int)_pDefOilGen.GetValue(dp, null) : 0;
                    float runSpd = _pDefRunSpeed != null ? (float)_pDefRunSpeed.GetValue(dp, null) : 0f;
                    sb.Append($" | {t.Name}(HP={life},Def={defLife},Arm={armor:F2},VDF={vdf:F2},Oil={oilGen},Spd={runSpd:F2})");
                }
                ModLogger.Info(sb.ToString());
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CoopTechBaseline] Dump failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Read-only layout probe for fixed-seed scenario planning: captures command center locations,
        /// edge generators, periodic/final wave event metadata (without invoking lazy Random selectors),
        /// mineral/oil/doom village coordinates, and 8-direction corridor walkability from CC1.
        /// </summary>
        public static Dictionary<string, object> CollectLayoutProbeData()
        {
            var res = new Dictionary<string, object>();
            var game = DXGame.Current;
            var level = DXLevel.Current;
            int gN = level?.NCells ?? 0;
            res["gridNCells"] = gN;
            res["colonyHours"] = Math.Round(ColonyHours, 2);
            res["playableArea"] = level != null
                ? new Dictionary<string, object>
                {
                    ["left"] = Math.Round(level.PlayableArea.Left, 2),
                    ["top"] = Math.Round(level.PlayableArea.Top, 2),
                    ["width"] = Math.Round(level.PlayableArea.Width, 2),
                    ["height"] = Math.Round(level.PlayableArea.Height, 2)
                }
                : null;

            var ccs = new List<Dictionary<string, object>>();
            var doomVillages = new List<Dictionary<string, object>>();
            var oilSources = new List<Dictionary<string, object>>();
            DXEntity primaryCc = null;

            if (game?.Entities != null)
            {
                var sorted = new List<DXEntity>();
                foreach (var e in game.Entities)
                {
                    if (e == null || e.Disposed) continue;
                    if ((e.ID & 0x8000000000000000UL) != 0UL) continue;
                    sorted.Add(e);
                }
                sorted.Sort((a, b) => a.ID.CompareTo(b.ID));

                foreach (var e in sorted)
                {
                    if (IsCommandCenter(e))
                    {
                        if (primaryCc == null) primaryCc = e;
                        ccs.Add(new Dictionary<string, object>
                        {
                            ["id"] = e.ID.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ["owner"] = Sync.FactionOwnershipTracker.GetOwner(e.ID),
                            ["x"] = e.CellX,
                            ["y"] = e.CellY,
                            ["hp"] = GetLifeValue(e)
                        });
                    }
                    else if (IsInfectionNestEntity(e))
                    {
                        doomVillages.Add(new Dictionary<string, object>
                        {
                            ["type"] = e.GetType().Name,
                            ["x"] = e.CellX,
                            ["y"] = e.CellY
                        });
                    }
                    else if (string.Equals(e.GetType().Name, "OilSource", StringComparison.Ordinal))
                    {
                        oilSources.Add(new Dictionary<string, object>
                        {
                            ["x"] = e.CellX,
                            ["y"] = e.CellY
                        });
                    }
                }
            }
            res["commandCenters"] = ccs;
            res["doomVillages"] = doomVillages;
            res["oilSources"] = oilSources;

            var edgeGens = new List<Dictionary<string, object>>();
            var allEdgeGens = GetAllEdgeUnitGenerators();
            if (allEdgeGens != null)
            {
                foreach (object g in allEdgeGens)
                {
                    if (g == null) continue;
                    DXEntity genEnt = (g as DXComponent)?.Entity;
                    if (genEnt == null || genEnt.Disposed) continue;
                    RectangleF area = genEnt.Area;
                    PointF center = area.GetCenter();
                    Point worldCenter = DXWorldGrid.CellFromPoint(DXWorldGrid.WorldPointFromScenePoint(center));
                    edgeGens.Add(new Dictionary<string, object>
                    {
                        ["name"] = GetUnitGeneratorName(g),
                        ["sceneX"] = Math.Round(center.X, 1),
                        ["sceneY"] = Math.Round(center.Y, 1),
                        ["worldCellX"] = worldCenter.X,
                        ["worldCellY"] = worldCenter.Y,
                        ["w"] = Math.Round(area.Width, 1),
                        ["h"] = Math.Round(area.Height, 1)
                    });
                }
            }
            res["edgeGenerators"] = edgeGens;

            var eventsList = new List<Dictionary<string, object>>();
            var levelEvents = GetCurrentLevelEvents();
            if (levelEvents != null)
            {
                PropertyInfo pRepeatTimeH = null;
                PropertyInfo pName = null;
                PropertyInfo pRandOffH = null;
                PropertyInfo[] pEntTypes = null;
                int idx = 0;
                foreach (object ev in levelEvents)
                {
                    if (ev == null) continue;
                    Type evT = ev.GetType();
                    if (pRepeatTimeH == null)
                    {
                        pRepeatTimeH = AccessTools.Property(evT, "RepeatTimeH");
                        pName = AccessTools.Property(evT, "Name");
                        pRandOffH = AccessTools.Property(evT, "GameTimeRandomOffsetH");
                        pEntTypes = new PropertyInfo[10];
                        for (int ei = 0; ei < 10; ei++)
                            pEntTypes[ei] = AccessTools.Property(evT, "EntityType" + (ei + 1));
                    }

                    GetLevelEventTiming(ev, out int startTimeH, out int gameTimeH, out bool isFinal);
                    IsLevelEventPeriodicSwarm(ev, out _, out bool showCountdown, out bool attackCC, out int maxReps);
                    int repeatTimeH = pRepeatTimeH != null ? Convert.ToInt32(pRepeatTimeH.GetValue(ev)) : 0;
                    int randOffH = pRandOffH != null ? Convert.ToInt32(pRandOffH.GetValue(ev)) : 0;
                    float factorPerRep = _propLevelEventFactorUnitsPerRep != null ? Convert.ToSingle(_propLevelEventFactorUnitsPerRep.GetValue(ev)) : 0f;
                    float maxFactorPerRep = _propLevelEventMaxFactorUnitsPerRep != null ? Convert.ToSingle(_propLevelEventMaxFactorUnitsPerRep.GetValue(ev)) : 0f;
                    string evName = pName?.GetValue(ev) as string ?? string.Empty;
                    var entTypeList = new List<string>();
                    if (pEntTypes != null)
                    {
                        for (int ei = 0; ei < pEntTypes.Length; ei++)
                        {
                            string etStr = pEntTypes[ei]?.GetValue(ev) as string;
                            if (!string.IsNullOrWhiteSpace(etStr))
                                entTypeList.Add(etStr);
                        }
                    }
                    int nTriggered = GetLevelEventNTimesTriggered(ev);
                    string gensRaw = _propLevelEventGenerators?.GetValue(ev) as string;
                    var curIds = _propLevelEventCurrentIDGenerators?.GetValue(ev) as IList;
                    var curIdList = new List<string>();
                    if (curIds != null)
                    {
                        foreach (object item in curIds)
                        {
                            if (item != null) curIdList.Add(item.ToString());
                        }
                    }

                    eventsList.Add(new Dictionary<string, object>
                    {
                        ["index"] = idx++,
                        ["name"] = evName,
                        ["startTimeH"] = startTimeH,
                        ["gameTimeH"] = gameTimeH,
                        ["gameTimeRandomOffsetH"] = randOffH,
                        ["repeatTimeH"] = repeatTimeH,
                        ["maxRepetitions"] = maxReps,
                        ["factorUnitsPerRep"] = factorPerRep,
                        ["maxFactorUnitsPerRep"] = maxFactorPerRep,
                        ["entityTypes"] = entTypeList,
                        ["nTriggered"] = nTriggered,
                        ["isFinalSwarm"] = isFinal,
                        ["attackCC"] = attackCC,
                        ["showCountdown"] = showCountdown,
                        ["generators"] = gensRaw ?? string.Empty,
                        ["currentIdGenerators"] = curIdList,
                        ["message"] = GetLevelEventMessage(ev) ?? string.Empty
                    });
                }
            }
            res["levelEvents"] = eventsList;

            // Terrain mineral clusters & 8-direction walkability rays from CC1
            if (level != null && TryGetGeneratedLevelContext(level, out _, out _, out var layerTerrain, out var layerObj, out int mapN, out _)
                && layerTerrain != null && layerObj != null && mapN > 0)
            {
                var stonePts = new List<int[]>();
                var ironPts = new List<int[]>();
                var goldPts = new List<int[]>();
                int ccX = primaryCc != null ? primaryCc.CellX : mapN / 2;
                int ccY = primaryCc != null ? primaryCc.CellY : mapN / 2;

                // Sample mineral deposits (clustered with >=5 cell spacing so JSON stays compact)
                void AddClustered(List<int[]> bucket, int px, int py)
                {
                    for (int i = 0; i < bucket.Count; i++)
                    {
                        int dx = bucket[i][0] - px;
                        int dy = bucket[i][1] - py;
                        if (dx * dx + dy * dy <= 25) return;
                    }
                    if (bucket.Count < 48)
                        bucket.Add(new[] { px, py });
                }

                for (int x = 2; x < mapN - 2; x++)
                {
                    for (int y = 2; y < mapN - 2; y++)
                    {
                        var ob = layerObj[x, y];
                        if (ob == ZXMapLayerObjectType.MineralStone) AddClustered(stonePts, x, y);
                        else if (ob == ZXMapLayerObjectType.MineralIron) AddClustered(ironPts, x, y);
                        else if (ob == ZXMapLayerObjectType.MineralGold) AddClustered(goldPts, x, y);
                    }
                }
                res["stoneClusters"] = stonePts;
                res["ironClusters"] = ironPts;
                res["goldClusters"] = goldPts;

                string[] dirNames = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };
                int[] dirDx = { 0, 1, 1, 1, 0, -1, -1, -1 };
                int[] dirDy = { -1, -1, 0, 1, 1, 1, 0, -1 };
                int[] probeDists = { 16, 28, 42, 58, 76, 94 };

                var rays = new Dictionary<string, object>();
                for (int d = 0; d < 8; d++)
                {
                    var samples = new List<Dictionary<string, object>>();
                    for (int p = 0; p < probeDists.Length; p++)
                    {
                        int dist = probeDists[p];
                        float scale = (dirDx[d] != 0 && dirDy[d] != 0) ? 0.7071f : 1f;
                        int sx = ccX + (int)Math.Round(dirDx[d] * dist * scale);
                        int sy = ccY + (int)Math.Round(dirDy[d] * dist * scale);
                        if (sx < 4 || sy < 4 || sx >= mapN - 4 || sy >= mapN - 4) continue;
                        bool inPlay = level.IsCellInPlayableArea(new Point(sx, sy));
                        int walkCnt = 0;
                        int grassCnt = 0;
                        int treeCnt = 0;
                        int mntCnt = 0;
                        int waterCnt = 0;
                        for (int ox = -4; ox <= 4; ox++)
                        {
                            for (int oy = -4; oy <= 4; oy++)
                            {
                                var tr = layerTerrain[sx + ox, sy + oy];
                                var ob = layerObj[sx + ox, sy + oy];
                                if (tr == ZXMapLayerTerrainType.Water) waterCnt++;
                                else if (ob == ZXMapLayerObjectType.Mountain) mntCnt++;
                                else if (ob == ZXMapLayerObjectType.Tree) treeCnt++;
                                else if (tr == ZXMapLayerTerrainType.Earth || tr == ZXMapLayerTerrainType.Grass)
                                {
                                    if (ob == ZXMapLayerObjectType.None) walkCnt++;
                                    if (tr == ZXMapLayerTerrainType.Grass) grassCnt++;
                                }
                            }
                        }
                        samples.Add(new Dictionary<string, object>
                        {
                            ["dist"] = dist,
                            ["x"] = sx,
                            ["y"] = sy,
                            ["inPlayable"] = inPlay,
                            ["walk81"] = walkCnt,
                            ["grass81"] = grassCnt,
                            ["trees81"] = treeCnt,
                            ["mountains81"] = mntCnt,
                            ["water81"] = waterCnt
                        });
                    }
                    rays[dirNames[d]] = samples;
                }
                res["corridors"] = rays;
            }

            return res;
        }
    }
}
