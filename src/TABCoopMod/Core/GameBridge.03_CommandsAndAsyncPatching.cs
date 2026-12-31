using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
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
        // Command execution internals (all object + reflection; ZXCommand,
        // ZXCommandTarget, Build, Train, CCommandable and CMovable are internal).
        // ====================================================================

        private static readonly Dictionary<Type, PropertyInfo> _cmdIdPropCache = new Dictionary<Type, PropertyInfo>();
        private static readonly Dictionary<Type, PropertyInfo> _cmdableTargetPropCache = new Dictionary<Type, PropertyInfo>();
        private static MethodInfo _mBuildGetForType;
        private static MethodInfo _mTrainGetForType;

        private static Type _typeZXCommand;
        private static Type _typeCMovable;
        private static Type _typeCCommandable;
        private static Type[] _groupRoutedCommandTypes;
        private static readonly Dictionary<Type, PropertyInfo> _cmdIndicatorColorCache = new Dictionary<Type, PropertyInfo>();

        public static Type TypeZXCommand
        {
            get
            {
                if (_typeZXCommand == null) _typeZXCommand = GameAssembly?.GetType("ZX.Commands.ZXCommand");
                return _typeZXCommand;
            }
        }

        public static Type TypeZXEntity => _mCmdExec?.GetParameters()[0].ParameterType;
        public static Type TypeZXCommandTarget => _mCmdExec?.GetParameters()[1].ParameterType;

        public static Type TypeCMovable
        {
            get
            {
                if (_typeCMovable == null) _typeCMovable = GameAssembly?.GetType("ZX.Components.CMovable");
                return _typeCMovable;
            }
        }

        public static Type TypeCCommandable
        {
            get
            {
                if (_typeCCommandable == null) _typeCCommandable = _mGetEntityCmd?.ReturnType ?? GameAssembly?.GetType("ZX.Components.CCommandable");
                return _typeCCommandable;
            }
        }

        public static int GetCommandId(object command)
        {
            if (command == null) return 0;
            Type t = command.GetType();
            if (!_cmdIdPropCache.TryGetValue(t, out PropertyInfo prop))
            {
                prop = t.GetProperty("ID", BindingFlags.Public | BindingFlags.Instance);
                _cmdIdPropCache[t] = prop;
            }
            if (prop == null) return 0;
            try { return Convert.ToInt32(prop.GetValue(command)); } catch { return 0; }
        }

        public static ulong[] GetSelectedPlayerEntityIds()
        {
            var ids = new List<ulong>();
            foreach (object item in EnumerateSelectedComponents())
            {
                var comp = item as DXComponent;
                var ent = comp?.Entity;
                if (ent == null || ent.Disposed) continue;
                var filter = LocalEntityControlFilter;
                if (HasComponent(ent, TypeCMovable) && HasComponent(ent, TypeCCommandable) && IsPlayerEntity(ent)
                    && (filter == null || filter(ent)))
                    ids.Add(ent.ID);
            }
            ids.Sort();
            return ids.ToArray();
        }

        public static bool IsGroupRoutedCommand(object command)
        {
            if (command == null) return false;
            if (_groupRoutedCommandTypes == null && GameAssembly != null)
            {
                _groupRoutedCommandTypes = new[]
                {
                    GameAssembly.GetType("ZX.Commands.Travel"),
                    GameAssembly.GetType("ZX.Commands.Patrol"),
                    GameAssembly.GetType("ZX.Commands.Chase"),
                    GameAssembly.GetType("ZX.Commands.Attack"),
                    GameAssembly.GetType("ZX.Commands.Stop"),
                    GameAssembly.GetType("ZX.Commands.Hold"),
                    GameAssembly.GetType("ZX.Commands.UseItem_Grenade")
                };
            }
            if (_groupRoutedCommandTypes == null) return false;
            for (int i = 0; i < _groupRoutedCommandTypes.Length; i++)
            {
                var t = _groupRoutedCommandTypes[i];
                if (t != null && t.IsInstanceOfType(command)) return true;
            }
            return false;
        }

        /// <summary>
        /// Inspects a ZX.Commands.EntityBonusCreation command and extracts its slot, entity type,
        /// whether the rewarded entity is a Structure (placed on map) vs Unit (spawned at CommandCenter),
        /// and its DXEntityTemplate.
        /// </summary>
        public static bool TryGetEntityBonusInfo(object command, out int slot, out Type entityType, out bool isStructure, out DXEntityTemplate template)
        {
            slot = 0;
            entityType = null;
            isStructure = false;
            template = null;
            if (command == null || _typeEntityBonusCreation == null || !_typeEntityBonusCreation.IsInstanceOfType(command))
                return false;

            try
            {
                if (_propBonusCmdNSlot != null)
                    slot = Convert.ToInt32(_propBonusCmdNSlot.GetValue(command));
                template = _propBonusCmdTemplate?.GetValue(command) as DXEntityTemplate;
                DXEntity entity = template?.Entity ?? (_propBonusCmdEntity?.GetValue(command) as DXEntity);
                if (entity != null)
                {
                    entityType = entity.GetType();
                    isStructure = TypeStructure != null && TypeStructure.IsInstanceOfType(entity);
                }
            }
            catch { }
            return true;
        }

        public static bool TryGetExtractSlotInfo(object command, out int slot)
        {
            slot = 0;
            if (command == null || _typeExtractFromSlot == null || !_typeExtractFromSlot.IsInstanceOfType(command))
                return false;
            try
            {
                if (_propExtractCmdNSlot != null)
                    slot = Convert.ToInt32(_propExtractCmdNSlot.GetValue(command));
            }
            catch { }
            return true;
        }

        [ThreadStatic]
        private static DXEntity _activeContractMercenaryInn;

        public static DXEntity ActiveContractMercenaryInn
        {
            get => _activeContractMercenaryInn;
            set => _activeContractMercenaryInn = value;
        }

        public static bool IsTheInnEntity(object entity)
        {
            return entity != null && TypeTheInn != null && TypeTheInn.IsInstanceOfType(entity);
        }

        public static DXEntity GetLocalSelectedTheInn()
        {
            if (TypeTheInn == null || _fieldSelectedList == null) return null;
            foreach (object item in EnumerateSelectedComponents())
            {
                DXEntity ent = (item as DXComponent)?.Entity;
                if (ent != null && !ent.Disposed && TypeTheInn.IsInstanceOfType(ent))
                    return ent;
            }
            return null;
        }

        public static IList GetTheInnMercenaryTemplates(object innEntity)
        {
            if (!IsTheInnEntity(innEntity) || _mTheInnGetMercenaries == null) return null;
            try { return _mTheInnGetMercenaries.Invoke(innEntity, null) as IList; }
            catch { return null; }
        }

        public static int GetTheInnMercenaryCount(object innEntity)
        {
            IList list = GetTheInnMercenaryTemplates(innEntity);
            return list != null ? list.Count : -1;
        }

        public static bool TriggerFastTheInnMercenaries(object innEntity)
        {
            if (!IsTheInnEntity(innEntity) || TypeTheInn == null) return false;
            try
            {
                var propTimeActive = TypeTheInn.GetProperty("TimeActive", BindingFlags.Public | BindingFlags.Instance);
                var propBuilt = TypeTheInn.GetProperty("GameTimeBuilt", BindingFlags.Public | BindingFlags.Instance);
                if (propTimeActive == null) return false;

                int intervalDays = 3;
                object dp = _methodEntityGetDefaultParams?.Invoke(innEntity, null);
                var propInterval = dp?.GetType().GetProperty("NDaysNewMercenariesInterval", BindingFlags.Public | BindingFlags.Instance);
                if (propInterval != null)
                {
                    int val = Convert.ToInt32(propInterval.GetValue(dp, null));
                    if (val > 0) intervalDays = val;
                }

                if (propBuilt != null)
                {
                    int curBuilt = Convert.ToInt32(propBuilt.GetValue(innEntity, null));
                    if (curBuilt == 0)
                        propBuilt.SetValue(innEntity, Math.Max(1, DXGame.Current?.GameTimeInt ?? 1), null);
                }

                // NDaysSinceLastMercenaries = (TimeActive / 1.4) / 60000.0 -> intervalDays * 85000 guarantees >= intervalDays.
                int targetTimeActive = intervalDays * 85000;
                propTimeActive.SetValue(innEntity, targetTimeActive, null);
                ModLogger.Info($"[GameBridge] TriggerFastTheInnMercenaries: intervalDays={intervalDays}, set TimeActive={targetTimeActive}");
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] TriggerFastTheInnMercenaries failed: {ex.Message}");
                return false;
            }
        }

        public static bool IsContractMercenaryCommand(object command)
        {
            return command != null && _typeContractMercenary != null && _typeContractMercenary.IsInstanceOfType(command);
        }

        public static bool TryGetContractMercenaryInfo(object command, object executor, out int slot, out Type entityType, out DXEntityTemplate template, out int innMercCount)
        {
            slot = 0;
            entityType = null;
            template = null;
            innMercCount = -1;
            if (command == null || _typeContractMercenary == null || !_typeContractMercenary.IsInstanceOfType(command))
                return false;

            DXEntity prevInn = _activeContractMercenaryInn;
            if (executor is DXEntity execEnt && IsTheInnEntity(execEnt))
                _activeContractMercenaryInn = execEnt;
            try
            {
                if (_propMercCmdNSlot != null)
                    slot = Convert.ToInt32(_propMercCmdNSlot.GetValue(command));

                DXEntity activeInn = _activeContractMercenaryInn;
                if (activeInn != null)
                    innMercCount = GetTheInnMercenaryCount(activeInn);

                // Vanilla ContractMercenary.get_EntityTemplate() indexes list[NSlot - 1] whenever
                // list.Count >= NSlot, so NSlot <= 0 triggers ArgumentOutOfRangeException on list[-1].
                if (slot <= 0 || (innMercCount >= 0 && slot > innMercCount))
                    return true;

                template = _propMercCmdTemplate?.GetValue(command) as DXEntityTemplate;
                DXEntity entity = template?.Entity ?? (_propMercCmdEntity?.GetValue(command) as DXEntity);
                if (entity != null)
                    entityType = entity.GetType();
            }
            catch { }
            finally
            {
                _activeContractMercenaryInn = prevInn;
            }
            return true;
        }

        public static bool TryResolveSafeContractMercenaryTemplate(object command, out DXEntityTemplate safeTemplate)
        {
            safeTemplate = null;
            if (command == null || _typeContractMercenary == null || !_typeContractMercenary.IsInstanceOfType(command))
                return false;

            try
            {
                int slot = _propMercCmdNSlot != null ? Convert.ToInt32(_propMercCmdNSlot.GetValue(command)) : 0;
                if (slot <= 0)
                    return true;

                DXEntity inn = _activeContractMercenaryInn;
                if (inn == null)
                {
                    var mGetInn = _typeContractMercenary.GetProperty("Inn", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod();
                    inn = mGetInn?.Invoke(command, null) as DXEntity;
                }
                if (inn == null || inn.Disposed)
                    return true;

                IList mercList = GetTheInnMercenaryTemplates(inn);
                if (mercList == null || slot > mercList.Count)
                    return true;

                safeTemplate = mercList[slot - 1] as DXEntityTemplate;
                return true;
            }
            catch
            {
                return true;
            }
        }

        public static bool IsBuildOrBonusCommand(object command, out bool isBonus)
        {
            isBonus = false;
            if (command == null) return false;
            if (TryGetEntityBonusInfo(command, out _, out Type entityType, out bool isStructure, out _))
            {
                if (isStructure && entityType != null)
                {
                    isBonus = true;
                    return true;
                }
                // Bonus Units (TargetType.None) spawn next to the CommandCenter; they are NOT placed via PlaceBuilding.
                return false;
            }
            return string.Equals(command.GetType().Name, "Build", StringComparison.Ordinal);
        }

        public static bool IsLocalUiNavigationCommand(object command)
        {
            if (command == null) return false;
            return (_typeCustomCommandCategory != null && _typeCustomCommandCategory.IsInstanceOfType(command))
                || (_typeCustomCategoryBack != null && _typeCustomCategoryBack.IsInstanceOfType(command));
        }

        public static void ClearCustomCommandCategory()
        {
            try { _fieldCustomCategoryCurrent?.SetValue(null, null); } catch { }
        }

        public static bool IsContractEmpireCommand(object command)
        {
            return command != null && _typeContractEmpireResource != null && _typeContractEmpireResource.IsInstanceOfType(command);
        }

        public static bool TryGetContractEmpireInfo(
            object command,
            out bool isArmy,
            out int slot,
            out Type entityType,
            out bool isStructure,
            out DXEntityTemplate template,
            out int empirePointsCost)
        {
            isArmy = false;
            slot = 0;
            entityType = null;
            isStructure = false;
            template = null;
            empirePointsCost = 0;
            if (!IsContractEmpireCommand(command))
                return false;

            isArmy = _typeContractEmpireArmy != null && _typeContractEmpireArmy.IsInstanceOfType(command);
            try
            {
                if (_propEmpireCmdNSlot != null)
                    slot = Convert.ToInt32(_propEmpireCmdNSlot.GetValue(command, null));

                // Never read ContractEmpireResource.EntityTemplate when NSlot <= 0 because vanilla indexes list[NSlot - 1].
                IList available = _propEmpireCmdAvailableTemplates?.GetValue(command, null) as IList;
                if (slot <= 0 || available == null || slot > available.Count)
                    return true;

                template = available[slot - 1] as DXEntityTemplate;
                DXEntity entity = template?.Entity;
                if (entity != null)
                {
                    entityType = entity.GetType();
                    isStructure = TypeStructure != null && TypeStructure.IsInstanceOfType(entity);
                    if (_methodEntityGetDefaultParams != null && _propDefEmpirePointsCost != null)
                    {
                        object dp = _methodEntityGetDefaultParams.Invoke(entity, null);
                        if (dp != null)
                            empirePointsCost = Math.Max(0, Convert.ToInt32(_propDefEmpirePointsCost.GetValue(dp, null)));
                    }
                }
            }
            catch { }
            return true;
        }

        public static DXEntity GetOutpostEntity()
        {
            var game = DXGame.Current;
            if (game?.Entities == null || TypeOutpost == null) return null;
            foreach (var e in game.Entities)
            {
                if (e != null && !e.Disposed && TypeOutpost.IsInstanceOfType(e))
                    return e;
            }
            return null;
        }

        public static bool CanPlaceEntityAtCenterTarget(Type entityType, PointF targetPos, PointF targetOrigin)
        {
            if (entityType == null) return false;
            try
            {
                DXGame zxGame = ZXGameInstance;
                if (zxGame == null || _methodGetTemplateFromEntityType == null || _methodEntityCanPlaceAtCenter == null)
                    return true;

                var template = _methodGetTemplateFromEntityType.Invoke(zxGame, new object[] { entityType }) as DXEntityTemplate;
                DXEntity templateEntity = template?.Entity;
                if (templateEntity == null) return true;

                PointF effectivePos = targetPos != PointF.Empty ? targetPos : targetOrigin;
                Point cell = DXWorldGrid.CellFromPoint(effectivePos);
                if (!DXWorldGrid.ExistCell(cell))
                    return false;

                return (bool)_methodEntityCanPlaceAtCenter.Invoke(templateEntity, new object[] { cell.X, cell.Y });
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] CanPlaceEntityAtCenterTarget({entityType.Name}) failed: {ex.Message}");
                return true;
            }
        }

        public static int GetBonusEntityCount(Type entityType, out DXEntityTemplate matchedTemplate)
        {
            matchedTemplate = null;
            if (entityType == null) return 0;
            object ls = CurrentLevelState;
            var bonusDict = ls != null ? GetLevelProperty("BonusEntityTemplates")?.GetValue(ls) as Dictionary<ulong, int> : null;
            if (bonusDict == null || bonusDict.Count == 0) return 0;

            DXEntityTemplate directTpl = GetEntityTemplateByType(entityType);
            if (directTpl != null && bonusDict.TryGetValue(directTpl.ID, out int directCount) && directCount > 0)
            {
                matchedTemplate = directTpl;
                return directCount;
            }

            var proj = DXProject.Current;
            if (proj == null) return 0;
            foreach (var kv in bonusDict)
            {
                if (kv.Value <= 0) continue;
                var tpl = proj.EntityTemplateFromID(kv.Key);
                if (tpl?.Entity != null && tpl.Entity.GetType() == entityType)
                {
                    matchedTemplate = tpl;
                    return kv.Value;
                }
            }
            return 0;
        }

        public static void ConsumeBonusEntityByType(Type entityType)
        {
            if (entityType == null || _methodLevelStateConsumeBonus == null) return;
            object ls = CurrentLevelState;
            if (ls == null) return;
            if (GetBonusEntityCount(entityType, out DXEntityTemplate tpl) > 0 && tpl != null)
            {
                try { _methodLevelStateConsumeBonus.Invoke(ls, new object[] { tpl }); }
                catch (Exception ex) { ModLogger.Warn($"[GameBridge] ConsumeBonusEntityByType({entityType.Name}) failed: {ex.Message}"); }
            }
        }

        public static void CancelPendingBonusCommandIfType(Type buildingType)
        {
            if (buildingType == null) return;
            object pending = GetPendingCommandOnLevelSys();
            if (pending == null) return;
            if (!TryGetEntityBonusInfo(pending, out _, out Type pendingEntityType, out _, out _))
                return;
            // After ConsumeBonusEntityByType removes the last charge, pendingEntityType may already be null or still point at a different shifted slot.
            if (pendingEntityType == null || pendingEntityType == buildingType)
            {
                object levelSys = LevelSystemInstance;
                if (levelSys != null && _methodLevelSysClearPendingMode != null)
                {
                    try { _methodLevelSysClearPendingMode.Invoke(levelSys, null); } catch { }
                }
            }
        }

        public static IList GetAvailableCommandsForEntity(object entity) => GetAvailableCommandsForExecutor(entity);

        private static IList GetAvailableCommandsForExecutor(object executor)
        {
            if (executor == null || _propCmdableAvailableCmds == null) return null;
            object cmdable = GetCommandableObject(executor);
            if (cmdable == null) return null;
            try { return _propCmdableAvailableCmds.GetValue(cmdable, null) as IList; }
            catch { return null; }
        }

        /// <summary>
        /// Resolves the command object for ExecuteSingleOrBatchCommand replay.
        /// Handles slot-indexed commands (EntityBonusCreation, ExtractFromUnitHolderSlot, ContractMercenary)
        /// whose base ZXCommand.ID collides across all slots.
        /// </summary>
        public static object ResolveReplayCommand(int commandId, string typeOrSlotTag, byte slotIndex, object executor, out bool isSlotSensitive)
        {
            isSlotSensitive = !string.IsNullOrEmpty(typeOrSlotTag);
            if (!isSlotSensitive)
                return GetCommandById(commandId);

            if (string.Equals(typeOrSlotTag, "ZX.Commands.ExtractFromUnitHolderSlot", StringComparison.Ordinal)
                || typeOrSlotTag.StartsWith("ZX.Commands.ExtractFromUnitHolderSlot|", StringComparison.Ordinal))
            {
                int effectiveSlot = slotIndex;
                int sep = typeOrSlotTag.IndexOf('|');
                if (sep >= 0 && sep + 1 < typeOrSlotTag.Length
                    && ulong.TryParse(typeOrSlotTag.Substring(sep + 1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out ulong expectedUnitId)
                    && expectedUnitId != 0UL)
                {
                    DXEntity curAtSlot = GetUnitsHolderSlotEntity(executor as DXEntity, effectiveSlot);
                    if (curAtSlot == null || curAtSlot.Disposed || curAtSlot.ID != expectedUnitId)
                    {
                        if (TryFindUnitSlotInHolder(executor as DXEntity, expectedUnitId, out int foundSlot, out _))
                            effectiveSlot = foundSlot;
                        else
                            return null;
                    }
                }

                IList avail = GetAvailableCommandsForExecutor(executor);
                if (avail != null)
                {
                    foreach (object c in avail)
                    {
                        if (TryGetExtractSlotInfo(c, out int s) && s == effectiveSlot)
                            return c;
                    }
                }
                object game = ZXGameInstance;
                var allCmds = game != null ? _fieldZXGameAllCommands?.GetValue(game) as IList : null;
                if (allCmds != null)
                {
                    foreach (object c in allCmds)
                    {
                        if (TryGetExtractSlotInfo(c, out int s) && s == effectiveSlot)
                            return c;
                    }
                }
                return null;
            }

            if (string.Equals(typeOrSlotTag, ObfuscatedSymbols.Type_ContractMercenary, StringComparison.Ordinal)
                || typeOrSlotTag.StartsWith("ZX.Commands.ContractMercenary|", StringComparison.Ordinal))
            {
                string expectedTypeName = null;
                int sep = typeOrSlotTag.IndexOf('|');
                if (sep >= 0 && sep + 1 < typeOrSlotTag.Length)
                    expectedTypeName = typeOrSlotTag.Substring(sep + 1);

                IList avail = GetAvailableCommandsForExecutor(executor);
                int innMercCount = GetTheInnMercenaryCount(executor);
                if (avail != null && slotIndex > 0)
                {
                    object fallbackTypeMatch = null;
                    foreach (object c in avail)
                    {
                        if (!TryGetContractMercenaryInfo(c, executor, out int slot, out Type mercType, out _, out int liveCount))
                            continue;
                        if (liveCount >= 0)
                            innMercCount = liveCount;
                        if (slot <= 0 || mercType == null)
                            continue;

                        bool typeMatches = string.IsNullOrEmpty(expectedTypeName)
                            || string.Equals(mercType.FullName, expectedTypeName, StringComparison.Ordinal);
                        if (!typeMatches)
                            continue;

                        if (slot == slotIndex)
                            return c;
                        if (fallbackTypeMatch == null && !string.IsNullOrEmpty(expectedTypeName))
                            fallbackTypeMatch = c;
                    }
                    if (fallbackTypeMatch != null)
                        return fallbackTypeMatch;
                }

                ulong execId = (executor as DXEntity)?.ID ?? 0UL;
                ModLogger.Warn($"[GameBridge] ResolveReplayCommand(ContractMercenary) unavailable: executor={execId}, slot={slotIndex}, expectedType={expectedTypeName ?? "<any>"}, innMercCount={innMercCount}.");
                return null;
            }

            if (string.Equals(typeOrSlotTag, "ZX.Commands.ContractEmpireArmy", StringComparison.Ordinal)
                || typeOrSlotTag.StartsWith("ZX.Commands.ContractEmpireArmy|", StringComparison.Ordinal)
                || string.Equals(typeOrSlotTag, "ZX.Commands.ContractEmpireDefense", StringComparison.Ordinal)
                || typeOrSlotTag.StartsWith("ZX.Commands.ContractEmpireDefense|", StringComparison.Ordinal))
            {
                bool expectedArmy = typeOrSlotTag.StartsWith("ZX.Commands.ContractEmpireArmy", StringComparison.Ordinal);
                string expectedTypeName = null;
                int sep = typeOrSlotTag.IndexOf('|');
                if (sep >= 0 && sep + 1 < typeOrSlotTag.Length)
                    expectedTypeName = typeOrSlotTag.Substring(sep + 1);

                IList avail = GetAvailableCommandsForExecutor(executor)
                    ?? GetAvailableCommandsForExecutor(GetOutpostEntity());
                if (avail != null)
                {
                    object fallbackTypeMatch = null;
                    foreach (object c in avail)
                    {
                        if (!TryGetContractEmpireInfo(c, out bool isArmy, out int slot, out Type entType, out _, out _, out _))
                            continue;
                        if (isArmy != expectedArmy || slot <= 0 || entType == null)
                            continue;
                        if (!string.IsNullOrEmpty(expectedTypeName)
                            && !string.Equals(entType.FullName, expectedTypeName, StringComparison.Ordinal))
                            continue;
                        if (slot == slotIndex)
                            return c;
                        if (fallbackTypeMatch == null)
                            fallbackTypeMatch = c;
                    }
                    if (fallbackTypeMatch != null)
                        return fallbackTypeMatch;
                }

                ModLogger.Warn($"[GameBridge] ResolveReplayCommand({typeOrSlotTag}, slot={slotIndex}) unavailable on {(executor as DXEntity)?.ID ?? 0UL}.");
                return null;
            }

            if (string.Equals(typeOrSlotTag, "ZX.Commands.ZXCustomCommand", StringComparison.Ordinal))
            {
                IList avail = GetAvailableCommandsForExecutor(executor);
                if (avail != null)
                {
                    foreach (object c in avail)
                    {
                        if (IsCustomCommand(c))
                            return c;
                    }
                }
                return null;
            }

            if (string.Equals(typeOrSlotTag, "16200Core.HeroBurstSkillCommand", StringComparison.Ordinal))
            {
                IList avail = GetAvailableCommandsForExecutor(executor);
                if (avail != null)
                {
                    foreach (object c in avail)
                    {
                        if (IsHeroBurstSkillCommand(c))
                            return c;
                    }
                }
                return Sync.OneSixTwoZeroZeroCoreInterop.TryGetOrCreateBurstSkillCommand();
            }

            // EntityBonusCreation for a Unit (or any non-structure bonus): CommandCenter.#=z0rkMLsM_Q666() populates slots 1..12.
            IList ccAvail = GetAvailableCommandsForExecutor(executor)
                ?? GetAvailableCommandsForExecutor(GetCommandCenterEntity());
            if (ccAvail == null) return null;

            object fallbackMatch = null;
            foreach (object c in ccAvail)
            {
                if (!TryGetEntityBonusInfo(c, out int slot, out Type entityType, out bool isStructure, out _))
                    continue;
                if (isStructure || entityType == null)
                    continue;
                if (!string.Equals(entityType.FullName, typeOrSlotTag, StringComparison.Ordinal))
                    continue;
                if (slot == slotIndex)
                    return c;
                if (fallbackMatch == null)
                    fallbackMatch = c;
            }
            return fallbackMatch;
        }

        public static string DescribeCommandRejection(object command, object executor)
        {
            if (command == null) return string.Empty;
            try
            {
                bool vis = _methodIsVisibleCmd == null || (bool)_methodIsVisibleCmd.Invoke(command, new[] { executor });
                bool can = _methodCanExecuteCmd == null || (bool)_methodCanExecuteCmd.Invoke(command, new[] { executor });
                string err = _fCmdErrorMsg?.GetValue(command) as string;
                object dp = _mCmdGetDefaultParams?.Invoke(command, null);
                Type bReq = dp != null ? _pCmdDefBuildingRequisite?.GetValue(dp, null) as Type : null;
                Type cReq = dp?.GetType().GetProperty("CommandRequisite", BindingFlags.Public | BindingFlags.Instance)?.GetValue(dp, null) as Type;
                return $" [vis={vis}, can={can}, err={err ?? "null"}, bReq={bReq?.Name ?? "none"}, cReq={cReq?.Name ?? "none"}]";
            }
            catch { return string.Empty; }
        }

        public static bool CanExecuteCommandOnEntity(object command, object executor)
        {
            if (command == null || executor == null) return true;
            if (IsContractEmpireCommand(command))
            {
                if (!IsCampaignSwarmDeploymentMode())
                    return false;
                if (!TryGetContractEmpireInfo(command, out _, out int slot, out Type empType, out _, out _, out _)
                    || slot <= 0 || empType == null)
                    return false;

                // Temporarily align CustomCommandCategory.#=zQFWYIvs= to this command's category so IsVisible
                // validates research unlocks deterministically without changing any peer's local HUD submenu.
                object prevCat = null;
                bool swappedCat = false;
                try
                {
                    if (_fieldCustomCategoryCurrent != null && _propEmpireCmdCustomCategory != null)
                    {
                        prevCat = _fieldCustomCategoryCurrent.GetValue(null);
                        object reqCat = _propEmpireCmdCustomCategory.GetValue(command, null);
                        _fieldCustomCategoryCurrent.SetValue(null, reqCat);
                        swappedCat = true;
                    }
                    if (_methodIsVisibleCmd != null && !(bool)_methodIsVisibleCmd.Invoke(command, new[] { executor }))
                        return false;
                    if (_methodCanExecuteCmd != null && !(bool)_methodCanExecuteCmd.Invoke(command, new[] { executor }))
                        return false;
                    return true;
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[GameBridge] CanExecuteCommandOnEntity(ContractEmpire) failed: {ex.Message}");
                    return true;
                }
                finally
                {
                    if (swappedCat)
                    {
                        try { _fieldCustomCategoryCurrent.SetValue(null, prevCat); } catch { }
                    }
                }
            }
            try
            {
                if (_methodIsVisibleCmd != null && !(bool)_methodIsVisibleCmd.Invoke(command, new[] { executor }))
                    return false;
                if (_methodCanExecuteCmd != null && !(bool)_methodCanExecuteCmd.Invoke(command, new[] { executor }))
                    return false;
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] CanExecuteCommandOnEntity failed: {ex.Message}");
                return true;
            }
        }

        public static bool IsResourceSpendingCommand(object command, object executor)
        {
            if (command == null) return false;
            if (_typeCreateEntityCommand != null && _typeCreateEntityCommand.IsInstanceOfType(command))
                return true;
            if (IsContractEmpireCommand(command))
                return true;
            if (executor != null && _methodGetResourcesCost != null)
            {
                try
                {
                    if (_methodGetResourcesCost.Invoke(command, new[] { executor }) != null)
                        return true;
                }
                catch { }
            }
            return false;
        }

        public static Rectangle ResolveBuildCellArea(DXEntity templateEntity, PointF targetPos, SizeF targetSize, PointF targetOrigin)
        {
            PointF effectivePos = targetPos != PointF.Empty ? targetPos : targetOrigin;
            int tw = (int)Math.Round(targetSize.Width);
            int th = (int)Math.Round(targetSize.Height);
            if (tw <= 0 || th <= 0)
            {
                if (templateEntity == null) return Rectangle.Empty;
                tw = Math.Max(1, templateEntity.CellArea.Width);
                th = Math.Max(1, templateEntity.CellArea.Height);
                int xFallback = (int)Math.Floor(effectivePos.X);
                int yFallback = (int)Math.Floor(effectivePos.Y);
                return new Rectangle(xFallback, yFallback, tw, th);
            }

            Rectangle targetRect = Rectangle.Truncate(new RectangleF(
                effectivePos.X - targetSize.Width * 0.5f,
                effectivePos.Y - targetSize.Height * 0.5f,
                targetSize.Width,
                targetSize.Height));

            if (templateEntity != null)
            {
                int tmplArea = templateEntity.CellArea.Width * templateEntity.CellArea.Height;
                int targetArea = targetRect.Width * targetRect.Height;
                if (tmplArea != targetArea)
                {
                    return new Rectangle(
                        targetRect.X,
                        targetRect.Y,
                        Math.Max(1, templateEntity.CellArea.Width),
                        Math.Max(1, templateEntity.CellArea.Height));
                }
            }
            return targetRect;
        }

        public static bool CanPlaceBuildingAtTarget(
            Type buildingType,
            PointF targetPos,
            SizeF targetSize,
            PointF targetOrigin,
            byte actingOwner = 0,
            bool checkWholeBuildingRules = true)
        {
            if (buildingType == null) return false;
            if (string.Equals(buildingType.Name, "TheGreatTelescope", StringComparison.Ordinal))
                return true;

            try
            {
                DXGame zxGame = ZXGameInstance;
                if (zxGame == null || _methodGetTemplateFromEntityType == null || _methodEntityCanPlaceAtCell == null)
                    return true;

                var template = _methodGetTemplateFromEntityType.Invoke(zxGame, new object[] { buildingType }) as DXEntityTemplate;
                DXEntity templateEntity = template?.Entity;
                if (templateEntity == null) return true;

                _methodEntityUpdateCellPosition?.Invoke(templateEntity, null);

                Rectangle rect = ResolveBuildCellArea(templateEntity, targetPos, targetSize, targetOrigin);
                if (rect.Width <= 0 || rect.Height <= 0)
                    return true;

                if (actingOwner > 0 && Sync.CoopSessionManager.IsMultiFactionActive && Sync.FactionOwnershipTracker.IsInitialized)
                {
                    foreach (var trapEnt in DXWorldGrid.EntitiesAtCellArea(rect, 2048u))
                    {
                        if (trapEnt == null || trapEnt.Disposed) continue;
                        byte trapOwner = Sync.FactionOwnershipTracker.ResolveOrAssignOwner(trapEnt);
                        if (trapOwner != 0 && trapOwner != actingOwner)
                            return false;
                    }
                }

                // Infected buildings detach from DXWorldGrid while awaiting repair; block 1x1 walls/traps
                // (IgnoreBuildingsMargin) from overlapping any infected Building's CellArea.
                if (TypeBuilding != null && DXGame.Current != null)
                {
                    foreach (var b in DXGame.Current.EntitiesOfType(TypeBuilding))
                    {
                        if (b != null && !b.Disposed && IsBuildingInfected(b) && b.CellArea.IntersectsWith(rect))
                            return false;
                    }
                }

                PointF origPos = templateEntity.Position;
                SizeF origSize = templateEntity.Size;
                Point origCell = templateEntity.Cell;
                object lvlSys = checkWholeBuildingRules ? LevelSystemInstance : null;
                object origPendingCmd = null;
                bool clearedPendingCmd = false;
                object origPlaceErr = checkWholeBuildingRules ? _fEntityPlaceErrorMsg?.GetValue(null) : null;
                try
                {
                    templateEntity.CellArea = rect;
                    if (checkWholeBuildingRules && _methodEntityCanPlaceAtCenter != null)
                    {
                        // Match vanilla OCellAreaCursor: run whole-building validation (CanBeBuiltAtCell) BEFORE
                        // per-subcell checks so housing street access (MaxBuildingsAdjacent / MinEmptyCellsAdjacent),
                        // NearWood / NearMineral / NearGrass / NearSea / OilSource targets, oil-margin, CC path
                        // connectivity, and HasNearEnemies are enforced with 100% vanilla parity!
                        // Temporarily clear pending UI Build command so an unrelated local cursor never triggers
                        // a false resource check during spatial probing or remote/bonus placement.
                        if (lvlSys != null && _fieldLevelSysPendingCmd != null)
                        {
                            origPendingCmd = _fieldLevelSysPendingCmd.GetValue(lvlSys);
                            if (origPendingCmd != null)
                            {
                                _fieldLevelSysPendingCmd.SetValue(lvlSys, null);
                                clearedPendingCmd = true;
                            }
                        }
                        int centerX = rect.X + rect.Width / 2;
                        int centerY = rect.Y + rect.Height / 2;
                        if (!(bool)_methodEntityCanPlaceAtCenter.Invoke(templateEntity, new object[] { centerX, centerY }))
                            return false;
                    }
                    for (int x = rect.Left; x < rect.Right; x++)
                    {
                        for (int y = rect.Top; y < rect.Bottom; y++)
                        {
                            if (!(bool)_methodEntityCanPlaceAtCell.Invoke(templateEntity, new object[] { x, y }))
                                return false;
                        }
                    }
                    return true;
                }
                finally
                {
                    if (clearedPendingCmd && lvlSys != null && _fieldLevelSysPendingCmd != null)
                        _fieldLevelSysPendingCmd.SetValue(lvlSys, origPendingCmd);
                    if (checkWholeBuildingRules && _fEntityPlaceErrorMsg != null)
                        _fEntityPlaceErrorMsg.SetValue(null, origPlaceErr);
                    templateEntity.Size = origSize;
                    templateEntity.Position = origPos;
                    templateEntity.Cell = origCell;
                    _methodEntityUpdateCellPosition?.Invoke(templateEntity, null);
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] CanPlaceBuildingAtTarget({buildingType.Name}) failed: {ex.Message}");
                return true;
            }
        }

        /// <summary>
        /// Temporarily removes the local OCellAreaCursor's preview energy-grid +1 so replaying
        /// remote PlaceBuilding commands sees the deterministic shared energy grid rather than
        /// whichever power building the local player happens to be hovering.
        /// </summary>
        private static long _lastCursorPreviewWarnTs;

        private static void LogCursorPreviewWarning(string phase, Exception rawEx)
        {
            Exception root = rawEx?.InnerException ?? rawEx;
            if (root == null) return;
            ModLogger.WarnThrottled(
                ref _lastCursorPreviewWarnTs,
                5000.0,
                $"[GameBridge] {phase} failed: {root.GetType().Name}: {root.Message}");
        }

        public static bool HasActiveLocalBuildCursorEnergyPreview()
        {
            if (_fieldLevelSysBuildAreaCursor == null || _fieldCursorLastEnergyCell == null)
                return false;
            try
            {
                object levelSys = LevelSystemInstance;
                if (levelSys == null) return false;
                object cursor = _fieldLevelSysBuildAreaCursor.GetValue(levelSys);
                if (cursor == null) return false;
                return _fieldCursorLastEnergyCell.GetValue(cursor) != null;
            }
            catch
            {
                return false;
            }
        }

        public static object SuspendLocalBuildCursorEnergyPreview()
        {
            if (_fieldLevelSysBuildAreaCursor == null || _fieldCursorLastEnergyCell == null || _methodCursorClearEnergyPreview == null)
                return null;
            int mainId = Determinism.LockstepClock.MainThreadId;
            if (mainId != 0 && System.Threading.Thread.CurrentThread.ManagedThreadId != mainId)
                return null;
            try
            {
                object levelSys = LevelSystemInstance;
                if (levelSys == null) return null;
                object cursor = _fieldLevelSysBuildAreaCursor.GetValue(levelSys);
                if (cursor == null) return null;
                if (_fieldCursorLastEnergyCell.GetValue(cursor) == null)
                    return null;
                _methodCursorClearEnergyPreview.Invoke(cursor, null);
                return cursor;
            }
            catch (Exception ex)
            {
                LogCursorPreviewWarning(nameof(SuspendLocalBuildCursorEnergyPreview), ex);
                return null;
            }
        }

        public static void RestoreLocalBuildCursorEnergyPreview(object cursor)
        {
            if (cursor == null || _methodCursorUpdateVisual == null) return;
            int mainId = Determinism.LockstepClock.MainThreadId;
            if (mainId != 0 && System.Threading.Thread.CurrentThread.ManagedThreadId != mainId)
                return;
            try
            {
                if (cursor is DXObject obj && obj.Scene != null)
                    _methodCursorUpdateVisual.Invoke(cursor, null);
            }
            catch (Exception ex)
            {
                LogCursorPreviewWarning(nameof(RestoreLocalBuildCursorEnergyPreview), ex);
            }
        }

        // ====================================================================
        // Phase 2 & 3 Async Delta Patching Helpers (ProdQueues / Structures /
        // Combat+Move Targets / Missing Dynamic Entity Respawn)
        // ====================================================================

        public static int[] ReadOrdersQueuedCommandIds(DXEntity entity)
        {
            if (entity == null || entity.Disposed) return null;
            IList orders = GetOrdersQueued(GetCommandableObject(entity));
            if (orders == null || orders.Count == 0) return null;
            var ids = new int[orders.Count];
            int n = 0;
            for (int i = 0; i < orders.Count; i++)
            {
                object item = orders[i];
                if (item == null) continue;
                ids[n++] = GetOrderCommandId(item);
            }
            if (n == 0) return null;
            if (n < ids.Length) Array.Resize(ref ids, n);
            return ids;
        }

        public static bool ApplyOrdersQueuedCommandIds(DXEntity entity, int[] commandIds)
        {
            if (entity == null || entity.Disposed || _typeZXOrder == null || _ctorZXOrder == null)
                return false;
            object cmdable = GetCommandableObject(entity);
            IList orders = GetOrdersQueued(cmdable);
            if (orders == null) return false;

            EnsureCommandTargetMeta();
            if (_typeZXCommandTargetRef == null) return false;

            if (_methodTrainReserve == null && TypeTrain != null)
                _methodTrainReserve = AccessTools.Method(TypeTrain, ObfuscatedSymbols.Method_Train_ReserveUpkeep, Type.EmptyTypes);
            if (_methodTrainUnreserve == null && TypeTrain != null)
                _methodTrainUnreserve = AccessTools.Method(TypeTrain, ObfuscatedSymbols.Method_Train_ReleaseUpkeep, Type.EmptyTypes);

            bool pushedContext = false;
            if (Sync.CoopSessionManager.IsMultiFactionActive && Sync.FactionContextManager.IsInitialized)
            {
                byte owner = Sync.FactionOwnershipTracker.ResolveOrAssignOwner(entity);
                if (owner != 0)
                {
                    Sync.FactionContextManager.PushContext(owner);
                    pushedContext = true;
                }
            }

            try
            {
                lock (orders.SyncRoot)
                {
                    if (_methodTrainUnreserve != null && TypeTrain != null)
                    {
                        for (int i = 0; i < orders.Count; i++)
                        {
                            object existingOrder = orders[i];
                            int existingCmdId = existingOrder != null ? GetOrderCommandId(existingOrder) : 0;
                            object existingCmd = existingCmdId != 0 ? GetCommandById(existingCmdId) : null;
                            if (existingCmd != null && TypeTrain.IsInstanceOfType(existingCmd))
                                _methodTrainUnreserve.Invoke(existingCmd, null);
                        }
                    }

                    orders.Clear();
                    if (commandIds != null && commandIds.Length > 0)
                    {
                        object defaultTarget = Activator.CreateInstance(_typeZXCommandTargetRef);
                        int limit = Math.Min(commandIds.Length, 4);
                        for (int i = 0; i < limit; i++)
                        {
                            object cmd = GetCommandById(commandIds[i]);
                            if (cmd == null) continue;
                            object zxOrder = _ctorZXOrder.Invoke(new[] { cmd, defaultTarget });
                            if (zxOrder != null)
                            {
                                orders.Add(zxOrder);
                                if (_methodTrainReserve != null && TypeTrain != null && TypeTrain.IsInstanceOfType(cmd))
                                    _methodTrainReserve.Invoke(cmd, null);
                            }
                        }
                    }
                }
                if (pushedContext)
                    Sync.FactionContextManager.RecalculateAllFactions();
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] ApplyOrdersQueuedCommandIds({entity.ID}) failed: {ex.Message}");
                return false;
            }
            finally
            {
                if (pushedContext)
                    Sync.FactionContextManager.PopContext();
            }
        }

        public static void RefreshCommandPanel()
        {
            try
            {
                object levelSys = LevelSystemInstance;
                if (levelSys != null)
                    _methodLevelSysRefreshCmdPanel?.Invoke(levelSys, null);
            }
            catch { }
        }

        public static bool TryCaptureStructureMeta(
            DXEntity entity,
            out ulong templateId,
            out int cellX,
            out int cellY,
            out byte width,
            out byte height,
            out float buildFactor)
        {
            templateId = 0UL;
            cellX = 0;
            cellY = 0;
            width = 1;
            height = 1;
            buildFactor = 1f;
            if (entity == null || entity.Disposed || !IsStructureType(entity.GetType()))
                return false;
            if (entity.Template == null) return false;

            templateId = entity.Template.ID;
            var ca = entity.CellArea;
            cellX = ca.X;
            cellY = ca.Y;
            width = (byte)Math.Max(1, Math.Min(255, ca.Width));
            height = (byte)Math.Max(1, Math.Min(255, ca.Height));
            if (_typeCBuildable != null && _propCBuildableFactor != null)
            {
                var comps = entity.Components;
                if (comps != null)
                {
                    for (int i = 0; i < comps.Count; i++)
                    {
                        if (comps[i] != null && _typeCBuildable.IsInstanceOfType(comps[i]))
                        {
                            buildFactor = Convert.ToSingle(_propCBuildableFactor.GetValue(comps[i]));
                            break;
                        }
                    }
                }
            }
            return true;
        }

        public static bool TrySetEntityLifeAbsolute(DXEntity entity, int life)
        {
            object lifeObj = GetLifeObject(entity);
            if (lifeObj == null) return false;
            Type t = lifeObj.GetType();
            try
            {
                if (!_lifePropCache.TryGetValue(t, out PropertyInfo lifeProp))
                {
                    lifeProp = t.GetProperty("Life", BindingFlags.Public | BindingFlags.Instance);
                    _lifePropCache[t] = lifeProp;
                }
                if (lifeProp == null || !lifeProp.CanWrite) return false;
                lifeProp.SetValue(lifeObj, Math.Max(0, life));
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool PlaceSyncedStructure(
            ulong hostEntityId,
            ulong templateId,
            int cellX,
            int cellY,
            int width,
            int height,
            int life,
            float buildFactor,
            byte ownerPlayerId = 0)
        {
            var game = DXGame.Current;
            var proj = DXProject.Current;
            if (game == null || proj == null || hostEntityId == 0UL || templateId == 0UL)
                return false;
            if (game.GetEntityByID(hostEntityId) != null)
                return false;

            DXEntityTemplate tpl = proj.EntityTemplateFromID(templateId);
            if (tpl == null) return false;

            Determinism.LockstepClock.EnterVisualVfxContext();
            try
            {
                DXEntity ent = tpl.CreateInstance() as DXEntity;
                if (ent == null || !IsStructureType(ent.GetType()))
                    return false;

                ent.ID = hostEntityId;
                Determinism.LockstepClock.AdvanceCausalBucketWatermark(hostEntityId);
                if (Sync.CoopSessionManager.IsMultiFactionActive && ownerPlayerId != 0)
                    Sync.FactionOwnershipTracker.SetOwner(hostEntityId, ownerPlayerId);
                if (_propEntityRelation != null)
                    _propEntityRelation.SetValue(ent, Enum.ToObject(_propEntityRelation.PropertyType, 0)); // Friend = 0
                if (_propEntityTeam != null)
                    _propEntityTeam.SetValue(ent, Enum.ToObject(_propEntityTeam.PropertyType, 0)); // Player = 0

                ent.CellArea = new Rectangle(cellX, cellY, Math.Max(1, width), Math.Max(1, height));
                _methodEntityUpdateCellPosition?.Invoke(ent, null);

                // Strip any template-inherited CBuildable first (matching Build.#=zBTwSMLo=) so
                // finished synced structures never keep a stale CBuildable (which disables AttackTower
                // and hides Destroy when BuildingFactor==0) and in-progress structures never double-attach.
                if (_typeCBuildable != null && ent.Components != null)
                {
                    for (int ci = ent.Components.Count - 1; ci >= 0; ci--)
                    {
                        var comp = ent.Components[ci];
                        if (comp != null && _typeCBuildable.IsInstanceOfType(comp))
                            ent.RemoveComponent(comp);
                    }
                }

                bool isBeingBuilt = buildFactor < 0.999f && _typeCBuildable != null && _propCBuildableMode != null && _propCBuildableFactor != null;
                if (isBeingBuilt)
                {
                    var cBuildable = Activator.CreateInstance(_typeCBuildable) as DXComponent;
                    if (cBuildable != null)
                    {
                        _propCBuildableMode.SetValue(cBuildable, Enum.Parse(_propCBuildableMode.PropertyType, "Building"));
                        // Clamp to >= 0.01f so async-aligned structures never sit in BuildingFactor==0f
                        // (where Destroy.#=zXAX1VeKTLe7O hides the demolish command behind UndoBuilding).
                        _propCBuildableFactor.SetValue(cBuildable, Math.Max(0.01f, Math.Min(0.99f, buildFactor)));
                        ent.AddComponent(cBuildable);
                    }
                    _propStructureIsBeingBuilt?.SetValue(ent, true);
                }
                else
                {
                    _propStructureIsBeingBuilt?.SetValue(ent, false);
                }

                _methodStructureUpdateEnabled?.Invoke(ent, null);
                EnsureCanonicalCommandableCacheForType(ent.GetType());
                ent.CreateSceneObject();

                object ls = CurrentLevelState;
                if (ls != null)
                    _methodLevelStateRecordEntityCreated?.Invoke(ls, new object[] { ent });

                ent.InvokeAddToScene();
                FlushStartFramePostMethods();

                if (Sync.CoopSessionManager.IsMultiFactionActive)
                {
                    if (ownerPlayerId >= 1 && ownerPlayerId <= 3)
                    {
                        Sync.FactionOwnershipTracker.SetOwner(hostEntityId, ownerPlayerId);
                        RefreshEntityFactionColor(ent, Sync.FactionOwnershipTracker.GetPlayerColor(ownerPlayerId));
                    }
                    else if (Sync.FactionOwnershipTracker.GetOwner(hostEntityId) == 0)
                    {
                        Sync.FactionOwnershipTracker.TryHealUnownedEntity(ent);
                    }
                }

                if (life > 0)
                    TrySetEntityLifeAbsolute(ent, life);

                if (TypeBuilding != null && TypeBuilding.IsInstanceOfType(ent))
                {
                    _methodBuildingRecalcResources?.Invoke(ent, null);
                    InvokeBuildingRefreshEnergy(ent, true);
                    InvokeStructureUpdateEnabled(ent);
                    if (!isBeingBuilt && HasEnergyTransferer(ent))
                        RebuildEnergyGridNow();
                }

                if (ent.SceneObject != null && ent.SceneObject.Animation != null)
                {
                    DXClip clip = ent.SceneObject.Animation.NewClip();
                    DXTransition tr = clip.NewTransition(200, -1f);
                    tr.RangeCenter = new DXRange<PointF?>(ent.SceneObject.Center.Add(0f, -1f), ent.SceneObject.Center);
                    tr.RangeOpacity = new DXRange<float?>(0f, ent.SceneObject.Opacity);
                    clip.OnFinished += delegate { try { clip.Clear(); } catch { } };
                }

                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] PlaceSyncedStructure(id={hostEntityId}, tpl={templateId}) failed: {ex.Message}");
                return false;
            }
            finally
            {
                Determinism.LockstepClock.ExitVisualVfxContext();
            }
        }

        public static bool DestroySyncedExtraStructure(DXEntity entity)
        {
            if (entity == null || entity.Disposed || !IsStructureType(entity.GetType()))
                return false;
            if (ReferenceEquals(entity, GetCommandCenterEntity()))
                return false;
            if (TypeCommandCenter != null && TypeCommandCenter.IsInstanceOfType(entity))
                return false;

            Determinism.LockstepClock.EnterVisualVfxContext();
            try
            {
                // Async structure alignment destroys duplicate client-only buildings that do not exist
                // on Host. Clear OnlyOnceCommandsExecuted before RemoveFromScene() so vanilla
                // Building.OnSceneRemoved() never revokes researched technologies from the faction ledger.
                ClearBuildingOnlyOnceCommandsExecuted(entity);
                entity.RemoveFromScene();
                entity.Dispose();
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] DestroySyncedExtraStructure(id={entity.ID}) failed: {ex.Message}");
                return false;
            }
            finally
            {
                Determinism.LockstepClock.ExitVisualVfxContext();
            }
        }

        private static object GetBDataFromEntity(DXEntity entity)
        {
            if (entity == null || _mGetEntityBehaviour == null || !_mGetEntityBehaviour.DeclaringType.IsInstanceOfType(entity))
                return null;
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

        private static bool TrySetEntityTargetRefOnBData(object bdata, ulong targetEntityId)
        {
            if (bdata == null) return false;
            if (_fieldBDataTargetRef == null)
                _fieldBDataTargetRef = bdata.GetType().GetField(ObfuscatedSymbols.Field_BData_TargetRef, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_fieldBDataTargetRef == null) return false;

            Type refType = _fieldBDataTargetRef.FieldType;
            object refBox = Activator.CreateInstance(refType);
            if (targetEntityId != 0UL)
            {
                DXEntity targetEnt = DXGame.Current?.GetEntityByID(targetEntityId);
                if (targetEnt == null || targetEnt.Disposed)
                    return false;
                if (TypeZXEntity != null && !TypeZXEntity.IsInstanceOfType(targetEnt))
                {
                    ModLogger.Warn($"[GameBridge] TrySetEntityTargetRefOnBData skipped non-ZXEntity target id={targetEntityId} ({targetEnt.GetType().Name}).");
                    return false;
                }
                PropertyInfo pEnt = refType.GetProperty("Entity", BindingFlags.Public | BindingFlags.Instance);
                if (pEnt == null) return false;
                pEnt.SetValue(refBox, targetEnt);
            }
            _fieldBDataTargetRef.SetValue(bdata, refBox);
            return true;
        }

        public static void GetEntityCombatAndMoveTargets(DXEntity entity, out ulong targetEntityId, out float moveX, out float moveY)
        {
            if (_fastGetCombatAndMoveTargets != null && entity != null && !entity.Disposed)
            {
                _fastGetCombatAndMoveTargets(entity, out targetEntityId, out moveX, out moveY);
                return;
            }

            targetEntityId = 0UL;
            moveX = float.NaN;
            moveY = float.NaN;
            if (entity == null || entity.Disposed) return;

            try
            {
                object bdata = GetBDataFromEntity(entity);
                if (bdata != null)
                {
                    if (_fieldBDataTargetRef == null)
                        _fieldBDataTargetRef = bdata.GetType().GetField(ObfuscatedSymbols.Field_BData_TargetRef, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    object boxedRef = _fieldBDataTargetRef?.GetValue(bdata);
                    if (boxedRef != null)
                    {
                        if (_propTargetRefId == null)
                            _propTargetRefId = boxedRef.GetType().GetProperty("IDEntity", BindingFlags.Public | BindingFlags.Instance);
                        if (_propTargetRefId != null)
                            targetEntityId = Convert.ToUInt64(_propTargetRefId.GetValue(boxedRef));
                    }
                }

                if (_mGetEntityMovable != null && _mGetEntityMovable.DeclaringType.IsInstanceOfType(entity))
                {
                    object movable = _mGetEntityMovable.Invoke(entity, null);
                    if (movable != null && _propMovableTargetPosProp != null)
                    {
                        object val = _propMovableTargetPosProp.GetValue(movable);
                        if (val is PointF pt)
                        {
                            moveX = pt.X;
                            moveY = pt.Y;
                        }
                    }
                }
            }
            catch { }
        }

        internal static bool ShouldAlignMacroDestinationCoords(
            bool hasLocalDest,
            float localX,
            float localY,
            float hostX,
            float hostY,
            float minDistCells)
        {
            if (!hasLocalDest)
                return false;
            if (float.IsNaN(hostX) || float.IsNaN(hostY) || float.IsInfinity(hostX) || float.IsInfinity(hostY))
                return false;
            if (float.IsNaN(localX) || float.IsNaN(localY) || float.IsInfinity(localX) || float.IsInfinity(localY))
                return false;
            float dx = hostX - localX;
            float dy = hostY - localY;
            return (dx * dx + dy * dy) >= (minDistCells * minDistCells);
        }

        public static bool ShouldAlignMacroZombieDestination(
            DXEntity entity,
            float hostMoveX,
            float hostMoveY,
            float minDistCells = 16.0f)
        {
            if (entity == null || entity.Disposed)
                return false;
            try
            {
                GetEntityCombatAndMoveTargets(entity, out ulong localTargetId, out float localMoveX, out float localMoveY);
                if (localTargetId != 0UL)
                    return false;

                bool hasLocal = false;
                float lx = float.NaN, ly = float.NaN;
                object bdata = GetBDataFromEntity(entity);
                if (bdata != null && TryGetBDataTargetPosition(bdata, out PointF bPos))
                {
                    hasLocal = true;
                    lx = bPos.X;
                    ly = bPos.Y;
                }
                else if (!float.IsNaN(localMoveX) && !float.IsNaN(localMoveY))
                {
                    hasLocal = true;
                    lx = localMoveX;
                    ly = localMoveY;
                }

                return ShouldAlignMacroDestinationCoords(hasLocal, lx, ly, hostMoveX, hostMoveY, minDistCells);
            }
            catch
            {
                return false;
            }
        }

        public static bool TryAlignEntityCombatAndMoveTarget(
            DXEntity entity,
            ulong hostTargetId,
            float hostMoveX,
            float hostMoveY,
            bool alignMoveTarget = true,
            bool onlyIfLocalIdle = false)
        {
            if (entity == null || entity.Disposed) return false;
            bool changed = false;
            try
            {
                GetEntityCombatAndMoveTargets(entity, out ulong localTargetId, out float localMoveX, out float localMoveY);
                if (onlyIfLocalIdle && localTargetId != 0UL)
                    return false;

                if (localTargetId != hostTargetId)
                {
                    object bdata = GetBDataFromEntity(entity);
                    if (bdata != null && TrySetEntityTargetRefOnBData(bdata, hostTargetId))
                        changed = true;
                }

                if (!alignMoveTarget)
                    return changed;

                // Player unit commands (Travel, Attack, Patrol, Chase, Interact, etc.) are synchronized
                // deterministically via NetCommand + CRallyPoint. Never overwrite CMovable.TargetPosition
                // (especially with null from a stale or paused PosDriftSync epoch) on a player unit that
                // holds an active order, otherwise BHSoldier immediately aborts the order back to Stop.
                bool isPlayer = IsPlayerEntity(entity);
                if (isPlayer && (HasActiveUnitMoveOrActionOrder(entity) || float.IsNaN(hostMoveX) || float.IsNaN(hostMoveY)))
                    return changed;

                bool hostHasMove = !float.IsNaN(hostMoveX) && !float.IsNaN(hostMoveY) && !float.IsInfinity(hostMoveX) && !float.IsInfinity(hostMoveY);
                bool localHasMove = !float.IsNaN(localMoveX) && !float.IsNaN(localMoveY);
                bool moveDiff = hostHasMove != localHasMove;
                if (hostHasMove && localHasMove)
                {
                    float dx = hostMoveX - localMoveX;
                    float dy = hostMoveY - localMoveY;
                    if (dx * dx + dy * dy >= 0.25f)
                        moveDiff = true;
                }

                PointF? nextTarget = hostHasMove ? (PointF?)new PointF(hostMoveX, hostMoveY) : null;

                // Keep BData.TargetPosition aligned with CMovable.TargetPosition for zombies:
                // otherwise ZXBehaviour.#=zLR5BKl7WyAcf immediately overwrites CMovable.TargetPosition
                // back to the stale BData.TargetPosition (e.g. previous CC) on the very next tick.
                if (!isPlayer)
                {
                    object bdataForMove = GetBDataFromEntity(entity);
                    if (bdataForMove != null)
                    {
                        bool bHasMove = TryGetBDataTargetPosition(bdataForMove, out PointF localBPos);
                        bool bDataMoveDiff = hostHasMove != bHasMove;
                        bool macroRedirect = false;
                        if (hostHasMove && bHasMove)
                        {
                            float bdx = hostMoveX - localBPos.X;
                            float bdy = hostMoveY - localBPos.Y;
                            float bDistSq = bdx * bdx + bdy * bdy;
                            if (bDistSq >= 0.25f)
                                bDataMoveDiff = true;
                            if (bDistSq >= 16.0f * 16.0f)
                                macroRedirect = true;
                        }
                        if (bDataMoveDiff)
                        {
                            SetBDataTargetPosition(bdataForMove, nextTarget);
                            if (!hostHasMove || (macroRedirect && hostTargetId == 0UL && GetUnitAttackCommandCenter(entity)))
                                SetBDataLastEnemyPosition(bdataForMove, null);
                            changed = true;
                        }
                    }
                }

                if (moveDiff && _mGetEntityMovable != null && _mGetEntityMovable.DeclaringType.IsInstanceOfType(entity))
                {
                    object movable = _mGetEntityMovable.Invoke(entity, null);
                    if (movable != null && _propMovableTargetPosProp != null)
                    {
                        _propMovableTargetPosProp.SetValue(movable, nextTarget);
                        (_propMovablePath?.GetValue(movable) as IList)?.Clear();
                        _fieldMovablePendingPath?.SetValue(movable, null);
                        if (!hostHasMove && IsZombieMidJump(entity))
                            ResetZombieJumpAndVelocityAfterTeleport(entity);
                        changed = true;
                    }
                }
            }
            catch { }
            return changed;
        }

        /// <summary>
        /// Checks whether placing a player dynamic unit at (<paramref name="x"/>, <paramref name="y"/>)
        /// avoids unwalkable terrain/buildings on <see cref="DXWorldGrid"/> and avoids overlapping any
        /// static obstacle or another dynamic unit's collision core in <see cref="DXPhysicWorld"/>.
        /// </summary>
        public static bool IsSafeAsyncPlayerSnapTarget(DXEntity entity, float x, float y, int nCells)
        {
            if (entity == null || entity.Disposed) return false;
            if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y))
                return false;

            float maxCoord = nCells > 1 ? nCells - 0.5f : 10000f;
            if (x < 0.5f || y < 0.5f || x > maxCoord || y > maxCoord)
                return false;

            int cx = (int)x;
            int cy = (int)y;
            uint pathMask = GetEntityPathfindingMask(entity);
            if (pathMask == uint.MaxValue)
                pathMask = 1u;

            if (!DXWorldGrid.ExistCell(cx, cy) || !DXWorldGrid.IsCellAvailable(cx, cy, pathMask))
                return false;

            // Reject snapping tightly onto cliff/wall/building boundaries within unit body clearance margin.
            const float edgeMargin = 0.14f;
            int minCx = (int)(x - edgeMargin);
            int maxCx = (int)(x + edgeMargin);
            int minCy = (int)(y - edgeMargin);
            int maxCy = (int)(y + edgeMargin);
            for (int py = minCy; py <= maxCy; py++)
            {
                for (int px = minCx; px <= maxCx; px++)
                {
                    if (!DXWorldGrid.ExistCell(px, py) || !DXWorldGrid.IsCellAvailable(px, py, pathMask))
                        return false;
                }
            }

            if (DXPhysicWorld.Handle != IntPtr.Zero)
            {
                float selfWidth = Math.Max(0.4f, entity.Size.Width);
                float checkRadius = Math.Max(0.18f, Math.Min(0.45f, selfWidth * 0.32f));
                lock (DXPhysicWorld.Sync)
                {
                    var hits = DXPhysicWorld.EntitiesAt(new PointF(x, y), checkRadius, 14337u, _asyncSnapOverlapScratch);
                    for (int i = 0; i < hits.Count; i++)
                    {
                        DXEntity blocker = hits[i];
                        if (blocker == null || blocker.Disposed || blocker.ID == entity.ID)
                            continue;
                        if (blocker.PhysicalType != DXBodyType.Dynamic || IsStructureType(blocker.GetType()))
                            return false;

                        float dx = blocker.Position.X - x;
                        float dy = blocker.Position.Y - y;
                        float coreDist = Math.Max(0.22f, (selfWidth + blocker.Size.Width) * 0.20f);
                        if (dx * dx + dy * dy < coreDist * coreDist)
                            return false;
                    }
                }
            }

            return true;
        }

        /// <summary>
        /// Resolves a collision-safe quantized snap destination for a player dynamic unit: tests the
        /// proposed <paramref name="nx"/>/<paramref name="ny"/> first, then the un-damped Host delta,
        /// then a 50% step. Returns false if all candidates would wedge into terrain/obstacles.
        /// </summary>
        public static bool TryFindSafeAsyncPlayerSnapTarget(
            DXEntity entity,
            ref float nx,
            ref float ny,
            int nCells,
            float curX,
            float curY,
            float rawHostDx,
            float rawHostDy)
        {
            if (IsSafeAsyncPlayerSnapTarget(entity, nx, ny, nCells))
                return true;

            float maxCoord = nCells > 1 ? nCells - 0.5f : 10000f;
            float fullX = Math.Max(0.5f, Math.Min(maxCoord, Determinism.LockstepClock.QuantizeCoord(curX + rawHostDx)));
            float fullY = Math.Max(0.5f, Math.Min(maxCoord, Determinism.LockstepClock.QuantizeCoord(curY + rawHostDy)));
            if ((fullX != nx || fullY != ny) && IsSafeAsyncPlayerSnapTarget(entity, fullX, fullY, nCells))
            {
                nx = fullX;
                ny = fullY;
                return true;
            }

            float midX = Math.Max(0.5f, Math.Min(maxCoord, Determinism.LockstepClock.QuantizeCoord(curX + rawHostDx * 0.5f)));
            float midY = Math.Max(0.5f, Math.Min(maxCoord, Determinism.LockstepClock.QuantizeCoord(curY + rawHostDy * 0.5f)));
            if ((midX != nx || midY != ny) && IsSafeAsyncPlayerSnapTarget(entity, midX, midY, nCells))
            {
                nx = midX;
                ny = midY;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Clears stale CMovable path/direct-line state after async position snapping so the next
        /// logic tick immediately re-evaluates obstacle clearance and re-pathfinds from the new spot
        /// instead of pushing straight into walls or corners with old waypoints.
        /// </summary>
        internal static bool TryShiftAnchorPoint(PointF anchor, float snapDx, float snapDy, out PointF shifted)
        {
            if ((snapDx == 0f && snapDy == 0f)
                || float.IsNaN(snapDx) || float.IsInfinity(snapDx)
                || float.IsNaN(snapDy) || float.IsInfinity(snapDy)
                || float.IsNaN(anchor.X) || float.IsInfinity(anchor.X)
                || float.IsNaN(anchor.Y) || float.IsInfinity(anchor.Y)
                || (anchor.X == 0f && anchor.Y == 0f))
            {
                shifted = anchor;
                return false;
            }

            shifted = new PointF(anchor.X + snapDx, anchor.Y + snapDy);
            return true;
        }

        private static void ShiftMovablePointField(object movable, FieldInfo field, float snapDx, float snapDy)
        {
            if (field == null) return;
            object raw = field.GetValue(movable);
            if (raw is PointF pt && TryShiftAnchorPoint(pt, snapDx, snapDy, out PointF shifted))
                field.SetValue(movable, shifted);
        }

        public static void ResetMovablePathAfterAsyncTeleport(DXEntity entity, bool zeroVelocity, float snapDx = 0f, float snapDy = 0f)
        {
            if (entity == null || entity.Disposed) return;
            try
            {
                bool hasActiveTarget = false;
                if (_mGetEntityMovable != null && _mGetEntityMovable.DeclaringType.IsInstanceOfType(entity))
                {
                    object movable = _mGetEntityMovable.Invoke(entity, null);
                    if (movable != null)
                    {
                        hasActiveTarget = _fieldMovableTargetPos != null && ((PointF?)_fieldMovableTargetPos.GetValue(movable)).HasValue;
                        (_propMovablePath?.GetValue(movable) as IList)?.Clear();
                        _fieldMovablePendingPathResult?.SetValue(movable, null);
                        _fieldMovablePendingPath?.SetValue(movable, null);
                        _fieldMovableDirectPathFlag?.SetValue(movable, false);
                        _fieldMovableLastEvaluatedTarget?.SetValue(movable, new PointF(float.NaN, float.NaN));
                        _propMovableMinDist?.SetValue(movable, float.MaxValue, null);
                        _propMovableNTries?.SetValue(movable, 10, null);

                        if (hasActiveTarget && (snapDx != 0f || snapDy != 0f))
                        {
                            // Shift CMovable's 1s/2s/5s stuck-abort position anchors by the snap vector
                            // instead of resetting the stuck timestamps: marching units preserve walking
                            // displacement (preventing false Travel -> Stop aborts), while truly stuck
                            // units still hit their natural 1s/2s/5s abort instead of looping on snaps.
                            ShiftMovablePointField(movable, _fieldMovableStuckPos5s, snapDx, snapDy);
                            ShiftMovablePointField(movable, _fieldMovableStuckPos2s, snapDx, snapDy);
                            ShiftMovablePointField(movable, _fieldMovableStuckPos1s, snapDx, snapDy);
                        }
                    }
                }

                // Never wipe physics velocity on an actively moving unit; doing so stalls its stride
                // right before CMovable evaluates displacement progress.
                if (zeroVelocity && !hasActiveTarget)
                {
                    var body = entity.Body;
                    if (body != null && body.Handle != IntPtr.Zero)
                    {
                        var zero = new PointF(0f, 0f);
                        body.PhysicVelocity = zero;
                        body.Velocity = zero;
                    }
                }
            }
            catch { }
        }

        public static bool IsZombieMidJump(DXEntity entity)
        {
            if (entity == null || entity.Disposed || _mGetEntityMovable == null || !_mGetEntityMovable.DeclaringType.IsInstanceOfType(entity))
                return false;
            try
            {
                object movable = _mGetEntityMovable.Invoke(entity, null);
                if (movable == null) return false;
                if (_propMovableIsJumping != null && (bool)_propMovableIsJumping.GetValue(movable))
                    return true;
                if (_propMovableJumpDestiny != null && _propMovableJumpDestiny.GetValue(movable) != null)
                    return true;
                if (_fieldMovableMovementMode != null && Convert.ToInt32(_fieldMovableMovementMode.GetValue(movable)) == 3)
                    return true;
            }
            catch { }
            return false;
        }

        public static bool IsZombieEngagedOrDamaged(DXEntity entity, int curGameTimeMs)
        {
            if (entity == null || entity.Disposed)
                return false;
            try
            {
                object lifeObj = GetLifeObject(entity);
                if (lifeObj != null && _propCLifeHasFullLife != null && !(bool)_propCLifeHasFullLife.GetValue(lifeObj))
                    return true;
                if (_propZxEntityLastTimeAttacked != null && TypeZXEntity != null && TypeZXEntity.IsInstanceOfType(entity))
                {
                    int lastAtk = Convert.ToInt32(_propZxEntityLastTimeAttacked.GetValue(entity));
                    if (lastAtk > 0 && curGameTimeMs >= lastAtk && (curGameTimeMs - lastAtk) <= 2500)
                        return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Safely resets physics velocity/force, optional pathing scratch state, and any interrupted Harpy jump
        /// state (JumpDestiny, TMovementMode.Jump, H, Z_Offset, and Body.CollisionMask == 0u) when a
        /// zombie is teleported by async position alignment or player-favorable outward snap.
        /// Set clearPath=false for small position nudges (&lt;2 cells) so Client retains its A* waypoints
        /// and avoids straight-line wall stalls or redundant pathfinding storms.
        /// </summary>
        public static void ResetZombieJumpAndVelocityAfterTeleport(DXEntity entity, bool clearPath = true)
        {
            if (entity == null || entity.Disposed)
                return;
            try
            {
                bool isParkedKin = Determinism.SwarmAlgorithmicOptManager.IsKinematicBodyParked(entity)
                    || Determinism.ZombieSimulationLodManager.IsDormantBodyParkedOffMap(entity);
                if (_mGetEntityMovable != null && _mGetEntityMovable.DeclaringType.IsInstanceOfType(entity))
                {
                    object movable = _mGetEntityMovable.Invoke(entity, null);
                    if (movable != null)
                    {
                        if (clearPath)
                        {
                            (_propMovablePath?.GetValue(movable) as IList)?.Clear();
                            _fieldMovablePendingPathResult?.SetValue(movable, null);
                            _fieldMovablePendingPath?.SetValue(movable, null);
                            _fieldMovableDirectPathFlag?.SetValue(movable, false);
                            _fieldMovableLastEvaluatedTarget?.SetValue(movable, new PointF(float.NaN, float.NaN));
                        }

                        bool wasJumping = (_propMovableIsJumping != null && (bool)_propMovableIsJumping.GetValue(movable))
                            || (_propMovableJumpDestiny != null && _propMovableJumpDestiny.GetValue(movable) != null)
                            || (_fieldMovableMovementMode != null && Convert.ToInt32(_fieldMovableMovementMode.GetValue(movable)) == 3);
                        if (wasJumping)
                        {
                            _propMovableJumpDestiny?.SetValue(movable, null);
                            if (_fieldMovableMovementMode != null)
                                _fieldMovableMovementMode.SetValue(movable, Enum.ToObject(_fieldMovableMovementMode.FieldType, 2)); // Run = 2
                            entity.H = 0f;
                            entity.Z_Offset = 0;
                            if (!isParkedKin)
                            {
                                var b = entity.Body;
                                if (b != null && b.Handle != IntPtr.Zero && _propZxEntityBodyCollisionMask != null
                                    && TypeZXEntity != null && TypeZXEntity.IsInstanceOfType(entity))
                                {
                                    uint restoreMask = Convert.ToUInt32(_propZxEntityBodyCollisionMask.GetValue(entity));
                                    if (restoreMask != 0u)
                                        b.CollisionMask = restoreMask;
                                }
                            }
                        }
                    }
                }

                if (!isParkedKin)
                {
                    var body = entity.Body;
                    if (body != null && body.Handle != IntPtr.Zero)
                    {
                        var zero = new PointF(0f, 0f);
                        body.PhysicVelocity = zero;
                        body.Velocity = zero;
                        body.PhysicForce = zero;
                    }
                }
            }
            catch { }
        }

        public static bool TryCaptureDynamicSpawnMeta(DXEntity entity, out ulong templateId, out byte teamRaw, out ulong targetId)
        {
            return TryCaptureDynamicSpawnMeta(entity, out templateId, out teamRaw, out targetId, out _, out _, out _);
        }

        public static bool TryCaptureDynamicSpawnMeta(DXEntity entity, out ulong templateId, out byte teamRaw, out ulong targetId, out bool attackCommandCenter)
        {
            return TryCaptureDynamicSpawnMeta(entity, out templateId, out teamRaw, out targetId, out attackCommandCenter, out _, out _);
        }

        public static bool TryCaptureDynamicSpawnMeta(
            DXEntity entity,
            out ulong templateId,
            out byte teamRaw,
            out ulong targetId,
            out bool attackCommandCenter,
            out bool isVeteran,
            out int experience)
        {
            templateId = 0UL;
            teamRaw = 0;
            targetId = 0UL;
            attackCommandCenter = false;
            isVeteran = false;
            experience = 0;
            if (entity == null || entity.Disposed || entity.Template == null)
                return false;

            templateId = entity.Template.ID;
            if (_propEntityTeam != null)
            {
                try { teamRaw = Convert.ToByte(_propEntityTeam.GetValue(entity)); } catch { }
            }
            GetEntityCombatAndMoveTargets(entity, out targetId, out _, out _);
            attackCommandCenter = GetUnitAttackCommandCenter(entity);
            if (teamRaw == 0 && TypeHuman != null && TypeHuman.IsInstanceOfType(entity))
            {
                isVeteran = GetHumanIsVeteran(entity);
                experience = GetHumanExperience(entity);
            }
            return templateId != 0UL;
        }

        public static bool SpawnSyncedDynamicEntity(
            ulong hostEntityId,
            ulong templateId,
            float x,
            float y,
            int life,
            byte teamRaw,
            ulong targetId,
            byte ownerPlayerId = 0,
            bool attackCommandCenter = false,
            bool isVeteran = false,
            int experience = 0)
        {
            var game = DXGame.Current;
            var proj = DXProject.Current;
            if (game == null || proj == null || hostEntityId == 0UL || templateId == 0UL)
                return false;
            if (game.GetEntityByID(hostEntityId) != null)
                return false;

            DXEntityTemplate tpl = proj.EntityTemplateFromID(templateId);
            if (tpl == null) return false;

            Determinism.LockstepClock.EnterVisualVfxContext();
            try
            {
                DXEntity ent = tpl.CreateInstance() as DXEntity;
                if (ent == null) return false;

                ent.ID = hostEntityId;
                Determinism.LockstepClock.AdvanceCausalBucketWatermark(hostEntityId);
                if (Sync.CoopSessionManager.IsMultiFactionActive && ownerPlayerId != 0)
                    Sync.FactionOwnershipTracker.SetOwner(hostEntityId, ownerPlayerId);
                if (_propEntityTeam != null)
                    _propEntityTeam.SetValue(ent, Enum.ToObject(_propEntityTeam.PropertyType, teamRaw));

                // Restore Human veteran component and accumulated experience BEFORE InvokeAddToScene so
                // CVeteranUnit.OnSceneAdded() applies veteran visual styling and AttackCommandVeteran naturally.
                if (teamRaw == 0 && TypeHuman != null && TypeHuman.IsInstanceOfType(ent))
                {
                    if (experience > 0)
                        SetHumanExperienceDirect(ent, experience);
                    if (isVeteran)
                        SetHumanIsVeteranDirect(ent, true);
                }

                var pos = new PointF(
                    Determinism.LockstepClock.QuantizeCoord(x),
                    Determinism.LockstepClock.QuantizeCoord(y));
                ent.LastPosition = pos;
                ent.Position = pos;

                ent.InvokeAddToScene();
                FlushStartFramePostMethods();

                if (attackCommandCenter)
                    SetUnitAttackCommandCenter(ent, true);

                if (Sync.CoopSessionManager.IsMultiFactionActive)
                {
                    if (ownerPlayerId >= 1 && ownerPlayerId <= 3)
                    {
                        Sync.FactionOwnershipTracker.SetOwner(hostEntityId, ownerPlayerId);
                        RefreshEntityFactionColor(ent, Sync.FactionOwnershipTracker.GetPlayerColor(ownerPlayerId));
                    }
                    else if (Sync.FactionOwnershipTracker.GetOwner(hostEntityId) == 0)
                    {
                        Sync.FactionOwnershipTracker.TryHealUnownedEntity(ent);
                    }
                }

                if (life > 0)
                    TrySetEntityLifeAbsolute(ent, life);

                if (targetId != 0UL)
                {
                    object bdata = GetBDataFromEntity(ent);
                    if (bdata != null)
                        TrySetEntityTargetRefOnBData(bdata, targetId);
                }

                if (teamRaw == 0)
                {
                    object ls = CurrentLevelState;
                    if (ls != null)
                        _methodLevelStateRecordEntityCreated?.Invoke(ls, new object[] { ent });
                }

                if (ent.SceneObject != null)
                {
                    ent.SceneObject.Visible = true;
                    bool isZombie = IsZombieType(ent.GetType());
                    bool hasFogGateComp = isZombie && HasComponentOfType(ent, TypeCInvisibleWhenNotWatched) && IsHideEnemiesIfNotWatched();
                    if (hasFogGateComp)
                    {
                        RefreshEntityFogVisibility(ent);
                    }
                    else
                    {
                        ent.SceneObject.Opacity = 0f;
                        if (ent.SceneObject.Animation != null)
                        {
                            DXClip clip = ent.SceneObject.Animation.NewClip();
                            DXTransition tr = clip.NewTransition(isZombie ? 200 : 350, -1f);
                            tr.RangeOpacity = new DXRange<float?>(0f, 1f);
                            clip.OnFinished += delegate { try { clip.Clear(); } catch { } };
                        }
                        else
                        {
                            ent.SceneObject.Opacity = 1f;
                        }
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] SpawnSyncedDynamicEntity(id={hostEntityId}, tpl={templateId}) failed: {ex.Message}");
                return false;
            }
            finally
            {
                Determinism.LockstepClock.ExitVisualVfxContext();
            }
        }

        private static bool HasComponentOfType(DXEntity entity, Type componentType)
        {
            if (entity == null || componentType == null || entity.Components == null)
                return false;
            for (int i = 0; i < entity.Components.Count; i++)
            {
                var c = entity.Components[i];
                if (c != null && componentType.IsInstanceOfType(c))
                    return true;
            }
            return false;
        }

        public static bool IsHideEnemiesIfNotWatched()
        {
            try
            {
                object ext = DXLevel.Current?.Extension ?? _methodLevelExtGetCurrent?.Invoke(null, null);
                if (ext != null && _propLevelExtHideEnemies != null)
                    return (bool)_propLevelExtHideEnemies.GetValue(ext);
            }
            catch { }
            return true;
        }

        /// <summary>
        /// Updates fog-gated visibility immediately on spawned/teleported zombies so enemies inside
        /// currently watched vision appear at full opacity instead of starting or sticking at 0f.
        /// </summary>
        public static void RefreshEntityFogVisibility(DXEntity entity)
        {
            if (entity == null || entity.Disposed || entity.SceneObject == null)
                return;

            try
            {
                entity.SceneObject.Visible = true;
                bool hideIfNotWatched = IsHideEnemiesIfNotWatched() && !GetLevelStateShowFullMap();
                if (hideIfNotWatched && TypeCInvisibleWhenNotWatched != null && _methodCInvisibleUpdateOpacity != null && entity.Components != null)
                {
                    for (int i = 0; i < entity.Components.Count; i++)
                    {
                        var comp = entity.Components[i];
                        if (comp != null && TypeCInvisibleWhenNotWatched.IsInstanceOfType(comp))
                        {
                            if (_fastInvokeCInvisibleUpdateOpacity != null)
                                _fastInvokeCInvisibleUpdateOpacity(comp);
                            else
                                _methodCInvisibleUpdateOpacity.Invoke(comp, null);
                            entity.SceneObject.Visible = true;
                            return;
                        }
                    }
                }

                if (!hideIfNotWatched && entity.SceneObject.Opacity < 0.01f)
                {
                    entity.SceneObject.Opacity = 1f;
                    entity.SceneObject.Visible = true;
                }
            }
            catch { }
        }

        private static readonly FieldInfo _fieldPostMethodsPendingQueue =
            AccessTools.Field(typeof(DXPostMethodManager), "_PendingMethods");

        private static bool HasPendingPostMethods(DXPostMethodManager q)
        {
            if (q == null) return false;
            try
            {
                var pending = _fieldPostMethodsPendingQueue?.GetValue(q) as System.Collections.Concurrent.ConcurrentQueue<Action>;
                if (pending != null)
                    return !pending.IsEmpty;
            }
            catch { }
            return false;
        }

        public static void FlushStartFramePostMethods()
        {
            var game = DXGame.Current;
            var q = game?.PostMethods_OnStartFrame;
            if (q == null) return;

            bool prevRendering = game.RenderingFrame;
            bool prevDet = Determinism.LockstepClock.InDeterministicContext;
            bool prevDeferPreTick = Determinism.DeterministicSandboxPatches.DeferPreTickPostMethods;
            game.RenderingFrame = false;
            Determinism.LockstepClock.InDeterministicContext = false;
            if (!Determinism.DeterministicSandboxPatches.IsAsyncTickInFlight)
                Determinism.DeterministicSandboxPatches.DeferPreTickPostMethods = false;
            try
            {
                // Drain until both deferred async start-frame actions and DXPostMethodManager's
                // queue are empty (bounded to prevent runaway recursion), so multi-wall/trap
                // overwrite chains (e.g. 3-wall Gate or 4-wall WatchTower queuing Destroy +
                // Build + InvokeAddToScene across >3 waves) settle completely inside the same
                // deterministic command replay and faction ownership scope.
                const int MaxDrainPasses = 16;
                for (int pass = 0; pass < MaxDrainPasses; pass++)
                {
                    bool canDrainDeferred = !Determinism.DeterministicSandboxPatches.IsAsyncTickInFlight;
                    if (canDrainDeferred)
                        Determinism.DeterministicSandboxPatches.DrainDeferredStartFrameToEngine(game);

                    q.ExecuteAll();

                    bool moreDeferred = canDrainDeferred && Determinism.DeterministicSandboxPatches.HasDeferredStartFrameMethods();
                    if (!moreDeferred && !HasPendingPostMethods(q))
                        break;
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] FlushStartFramePostMethods failed: {ex.Message}");
            }
            finally
            {
                Determinism.DeterministicSandboxPatches.DeferPreTickPostMethods = prevDeferPreTick;
                Determinism.LockstepClock.InDeterministicContext = prevDet;
                game.RenderingFrame = prevRendering;
            }
        }

        internal static void ClearComponentEntityFieldOnly(DXComponent comp)
        {
            if (comp == null || FieldDXComponentEntity == null) return;
            try { FieldDXComponentEntity.SetValue(comp, null); } catch { }
        }

        internal static void ClearComponentDetachedSafely(DXComponent comp)
        {
            if (comp == null) return;
            try
            {
                var game = DXGame.Current;
                if (game != null && MethodDXGameRemoveComponentFromList != null)
                    MethodDXGameRemoveComponentFromList.Invoke(game, new object[] { comp });
            }
            catch { }
            ClearComponentEntityFieldOnly(comp);
        }

        public static void ShowGroundIndicatorForCommand(object command, PointF worldPos, float scale = 1f)
        {
            if (command == null || _methodShowGroundIndicator == null) return;
            object levelSys = _mLevelSysCurrent?.Invoke(null, null);
            if (levelSys == null) return;

            Type t = command.GetType();
            if (!_cmdIndicatorColorCache.TryGetValue(t, out PropertyInfo prop))
            {
                prop = t.GetProperty("TargetIndicatorColor", BindingFlags.Public | BindingFlags.Instance);
                _cmdIndicatorColorCache[t] = prop;
            }
            if (prop == null) return;

            try
            {
                object colorVal = prop.GetValue(command);
                if (colorVal != null)
                    _methodShowGroundIndicator.Invoke(levelSys, new[] { worldPos, colorVal, scale });
            }
            catch { }
        }

        /// <summary>
        /// Scan the entity's public component list instead of HasComponent&lt;T&gt;() — instantiating a
        /// generic method with an internal type argument trips the CLR's type-access check.
        /// </summary>
        public static bool HasComponent(DXEntity entity, Type componentType)
        {
            return FindComponent(entity, componentType) != null;
        }

        public static DXComponent FindComponent(DXEntity entity, Type componentType)
        {
            if (entity == null || componentType == null) return null;
            var comps = entity.Components;
            if (comps == null) return null;
            for (int i = 0; i < comps.Count; i++)
            {
                if (IsComponentOfType(comps[i], componentType)) return comps[i];
            }
            return null;
        }

        private static bool IsComponentOfType(object component, Type componentType) => componentType.IsInstanceOfType(component);

        public static object GetCommandableTargetObject(object commandable)
        {
            if (commandable == null) return null;
            if (_fastGetCmdTarget != null && _fastGetCmdTargetDeclType != null && _fastGetCmdTargetDeclType.IsInstanceOfType(commandable))
            {
                try { return _fastGetCmdTarget(commandable); } catch { return null; }
            }
            Type t = commandable.GetType();
            if (!_cmdableTargetPropCache.TryGetValue(t, out PropertyInfo prop))
            {
                prop = t.GetProperty("Target", BindingFlags.Public | BindingFlags.Instance);
                _cmdableTargetPropCache[t] = prop;
            }
            if (prop == null) return null;
            try { return prop.GetValue(commandable); } catch { return null; }
        }

        public static object GetBuildCommandForType(Type entityType) => GetCreateEntityCommandForType(ref _mBuildGetForType, "ZX.Commands.Build", entityType);
        public static object GetTrainCommandForType(Type entityType) => GetCreateEntityCommandForType(ref _mTrainGetForType, "ZX.Commands.Train", entityType);

        private static object GetCreateEntityCommandForType(ref MethodInfo cache, string typeName, Type entityType)
        {
            if (cache == null)
            {
                Type cmdType = GameAssembly?.GetType(typeName);
                if (cmdType == null) return null;
                cache = AccessTools.Method(cmdType, ObfuscatedSymbols.Method_BuildOrTrain_GetForType, new[] { typeof(Type) });
            }
            return cache?.Invoke(null, new object[] { entityType });
        }

        private static Type _typeZXCommandTargetRef;
        private static PropertyInfo _pSerPosition, _pSerSize, _pSerOrigin, _pSerEntityRef;
        private static Type _typeEntityRefClosed;
        private static PropertyInfo _pEntityRefEntity;
        private static PropertyInfo _pEntityRefId;
        private static FieldInfo _fEntityRefId;

        private static void EnsureCommandTargetMeta()
        {
            if (_typeZXCommandTargetRef != null) return;
            _typeZXCommandTargetRef = TypeZXCommandTarget;
            if (_typeZXCommandTargetRef == null) return;

            const BindingFlags F = BindingFlags.Public | BindingFlags.Instance;
            _pSerPosition = _typeZXCommandTargetRef.GetProperty("SerPosition", F);
            _pSerSize = _typeZXCommandTargetRef.GetProperty("SerSize", F);
            _pSerOrigin = _typeZXCommandTargetRef.GetProperty("SerOrigin", F);
            _pSerEntityRef = _typeZXCommandTargetRef.GetProperty("SerEntityRef", F);

            Type zxEntity = TypeZXEntity;
            if (zxEntity != null)
            {
                _typeEntityRefClosed = typeof(DXEntityRef<>).MakeGenericType(zxEntity);
                _pEntityRefEntity = _typeEntityRefClosed.GetProperty("Entity", F);
                _pEntityRefId = _typeEntityRefClosed.GetProperty("IDEntity", F);
                if (_pEntityRefId == null)
                    _fEntityRefId = _typeEntityRefClosed.GetField("IDEntity", F);
            }
        }

        public static void UnpackCommandTarget(object target, out ulong targetEntityId, out PointF pos, out SizeF size, out PointF origin)
        {
            targetEntityId = 0UL;
            pos = PointF.Empty;
            size = SizeF.Empty;
            origin = PointF.Empty;
            if (target == null) return;

            EnsureCommandTargetMeta();
            if (_typeZXCommandTargetRef == null) return;

            try
            {
                if (_pSerPosition?.GetValue(target) is PointF p) pos = p;
                if (_pSerSize?.GetValue(target) is SizeF s) size = s;
                if (_pSerOrigin?.GetValue(target) is PointF o) origin = o;
                object refObj = _pSerEntityRef?.GetValue(target);
                if (refObj != null)
                {
                    if (_pEntityRefId != null)
                        targetEntityId = Convert.ToUInt64(_pEntityRefId.GetValue(refObj));
                    else if (_fEntityRefId != null)
                        targetEntityId = Convert.ToUInt64(_fEntityRefId.GetValue(refObj));
                    else if (_pEntityRefEntity?.GetValue(refObj) is DXEntity refEnt)
                        targetEntityId = refEnt.ID;
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] UnpackCommandTarget failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Builds a boxed ZXCommandTarget struct via reflection. Setting properties on the boxed
        /// value mutates the box in place, so the resulting object is a complete target.
        /// </summary>
        public static object CreateCommandTarget(PointF position, SizeF size, PointF origin, ulong targetEntityId)
        {
            EnsureCommandTargetMeta();
            if (_typeZXCommandTargetRef == null) return null;

            object box = Activator.CreateInstance(_typeZXCommandTargetRef);
            _pSerPosition?.SetValue(box, position);
            _pSerSize?.SetValue(box, size);
            _pSerOrigin?.SetValue(box, origin);

            if (targetEntityId != 0UL && _typeEntityRefClosed != null && _pEntityRefEntity != null && _pSerEntityRef != null)
            {
                var ent = DXGame.Current?.GetEntityByID(targetEntityId);
                if (ent != null && !ent.Disposed)
                {
                    if (TypeZXEntity == null || TypeZXEntity.IsInstanceOfType(ent))
                    {
                        object refBox = Activator.CreateInstance(_typeEntityRefClosed);
                        _pEntityRefEntity.SetValue(refBox, ent);
                        _pSerEntityRef.SetValue(box, refBox);
                    }
                    else
                    {
                        ModLogger.Warn($"[GameBridge] CreateCommandTarget ignored non-ZXEntity target id={targetEntityId} ({ent.GetType().Name}).");
                    }
                }
            }
            return box;
        }

        /// <summary>
        /// Deterministically spawns <paramref name="count"/> units of <paramref name="unitTypeName"/>
        /// around (<paramref name="centerX"/>, <paramref name="centerY"/>) on verified walkable cells.
        /// Must be called inside LockstepClock deterministic context on all peers identically.
        /// </summary>
        public static int SpawnUnitsDeterministic(
            string unitTypeName,
            int count,
            float centerX,
            float centerY,
            int minRadius,
            int maxRadius,
            byte ownerPlayerId)
        {
            if (string.IsNullOrEmpty(unitTypeName) || count <= 0) return 0;
            DXGame game = DXGame.Current;
            if (game == null || CurrentLevelState == null) return 0;

            Type unitType = GameAssembly?.GetType(unitTypeName);
            if (unitType == null)
            {
                ModLogger.Warn($"[GameBridge] SpawnUnitsDeterministic: unknown type '{unitTypeName}'.");
                return 0;
            }

            DXEntityTemplate tpl = GetEntityTemplateByType(unitType);
            if (tpl == null)
            {
                ModLogger.Warn($"[GameBridge] SpawnUnitsDeterministic: missing template for '{unitTypeName}'.");
                return 0;
            }

            uint pathMask = tpl.Entity != null ? GetEntityPathfindingMask(tpl.Entity) : 1u;
            if (pathMask == uint.MaxValue || pathMask == 0u)
                pathMask = 1u;

            int minR = Math.Max(0, minRadius);
            int maxR = Math.Max(minR + 1, Math.Min(96, maxRadius));
            int cx = (int)Math.Floor(centerX);
            int cy = (int)Math.Floor(centerY);

            var cells = new List<Point>(count);
            var usedCells = new HashSet<long>();
            var physScratch = new List<DXEntity>(8);
            bool hasPhys = DXPhysicWorld.Handle != IntPtr.Zero;

            for (int r = minR; r <= maxR && cells.Count < count; r++)
            {
                for (int dx = -r; dx <= r && cells.Count < count; dx++)
                {
                    for (int dy = -r; dy <= r && cells.Count < count; dy++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                        int ix = cx + dx;
                        int iy = cy + dy;
                        if (!DXWorldGrid.ExistCell(ix, iy) || !DXWorldGrid.IsCellAvailable(ix, iy, pathMask))
                            continue;
                        var cellPt = new Point(ix, iy);
                        if (DXLevel.Current != null && !DXLevel.Current.IsCellInPlayableArea(cellPt))
                            continue;

                        long key = ((long)ix << 32) | (uint)iy;
                        if (usedCells.Contains(key)) continue;

                        if (hasPhys)
                        {
                            PointF centerPt = DXWorldGrid.PointFromCell_Center(cellPt);
                            bool blocked = false;
                            lock (DXPhysicWorld.Sync)
                            {
                                var hits = DXPhysicWorld.EntitiesAt(centerPt, 0.38f, 14337u, physScratch);
                                if (hits != null && hits.Count > 0)
                                    blocked = true;
                            }
                            if (blocked) continue;
                        }

                        usedCells.Add(key);
                        cells.Add(cellPt);
                    }
                }
            }

            if (cells.Count == 0)
            {
                ModLogger.Warn($"[GameBridge] SpawnUnitsDeterministic: no walkable cells found near ({cx},{cy}) for '{unitTypeName}'.");
                return 0;
            }

            // Fallback pass if requested count exceeds unique open cells in radius range.
            int uniqueCount = cells.Count;
            while (cells.Count < count)
                cells.Add(cells[cells.Count % uniqueCount]);

            object ls = CurrentLevelState;
            bool isZombie = unitTypeName.IndexOf("Zombie", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isMulti = !isZombie && Sync.CoopSessionManager.IsMultiFactionActive && ownerPlayerId >= 1 && ownerPlayerId <= 3;
            byte prevSpawnOwner = Patches.FactionSpawnContext.ActiveSpawningOwner;
            if (isMulti)
                Patches.FactionSpawnContext.ActiveSpawningOwner = ownerPlayerId;

            int spawned = 0;
            try
            {
                for (int i = 0; i < cells.Count; i++)
                {
                    DXEntity unit = tpl.CreateInstance() as DXEntity;
                    if (unit == null) break;

                    if (isZombie)
                        SetEntityTeamAndRelation(unit, ZXTeamType.Zombie, ZXRelationshipType.Enemy);
                    else
                        SetEntityTeamAndRelation(unit, ZXTeamType.Player, ZXRelationshipType.Friend);
                    PointF center = DXWorldGrid.PointFromCell_Center(cells[i]);
                    float jitterX = i >= uniqueCount ? (((i / uniqueCount) % 3) - 1) * 0.18f : 0f;
                    float jitterY = i >= uniqueCount ? ((((i / uniqueCount) / 3) % 3) - 1) * 0.18f : 0f;
                    float qx = Determinism.LockstepClock.QuantizeCoord(center.X + jitterX);
                    float qy = Determinism.LockstepClock.QuantizeCoord(center.Y + jitterY);
                    var pos = new PointF(qx, qy);
                    unit.LastPosition = pos;
                    unit.Position = pos;
                    unit.InvokeAddToScene();
                    if (ls != null)
                        _methodLevelStateRecordEntityCreated?.Invoke(ls, new object[] { unit });

                    if (isMulti)
                    {
                        Sync.FactionOwnershipTracker.SetOwner(unit.ID, ownerPlayerId);
                        RefreshEntityFactionColor(unit, Sync.FactionOwnershipTracker.GetPlayerColor(ownerPlayerId));
                    }

                    spawned++;
                }

                FlushStartFramePostMethods();
                if (isMulti && Sync.FactionContextManager.IsInitialized)
                    Sync.FactionContextManager.RecalculateAllFactions();
                else
                    RecalcLevelStateResources();
            }
            finally
            {
                Patches.FactionSpawnContext.ActiveSpawningOwner = prevSpawnOwner;
            }

            ModLogger.Info($"[GameBridge] SpawnUnitsDeterministic: spawned {spawned}/{count} {unitTypeName} near ({cx},{cy}) for P{ownerPlayerId} (uniqueCells={uniqueCount}).");
            return spawned;
        }
    }
}
