using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using DXVision;
using DXVision.GUI;
using TABCoopMod.AI;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Localization;
using TABCoopMod.Patches;
using TABCoopMod.Testing;
using ZX;

namespace TABCoopMod.Sync
{
    /// <summary>
    /// Native synced one-click tower garrison (default F, Ctrl+F 1-per-empty-tower, Shift+F queue)
    /// and one-click ungarrison (default V or Alt+F) for singleplayer, Archon, and Multi-Faction modes.
    ///
    /// Multi-Faction rules:
    /// - Garrison strictly commands only the local player's units, matching own towers first (Tier 1)
    ///   and borrowing nearby teammate towers with free slots only when own towers have no capacity (Tier 2).
    /// - Ungarrison withdraws strictly the local player's own garrisoned units from selected towers,
    ///   the mouse-hovered tower (including unselectable teammate towers), or all towers within radius.
    /// - All world-state mutations route through NetCommand / CommandInterceptor.Dispatch.
    /// </summary>
    public static class TowerGarrisonManager
    {
        public struct GarrisonResult
        {
            public bool Handled;
            public string Mode;
            public int AssignedOwnTowers;
            public int AssignedAllyTowers;
            public int CommandsDispatched;
            public List<ulong> AssignedUnitIds;
            public int TotalAssigned => AssignedOwnTowers + AssignedAllyTowers;
        }

        public struct UngarrisonResult
        {
            public bool Handled;
            public string Scope;
            public int ExtractedFromOwnTowers;
            public int ExtractedFromAllyTowers;
            public int CommandsDispatched;
            public int TotalExtracted => ExtractedFromOwnTowers + ExtractedFromAllyTowers;
        }

        private struct TowerCandidate
        {
            public DXEntity Tower;
            public int RemainingSlots;
            public bool IsOwn;
        }

        private struct CandidatePair
        {
            public int UnitIndex;
            public int TowerIndex;
            public float DistSq;
            public ulong TowerId;
            public ulong UnitId;
        }

        private struct AssignedEntry
        {
            public DXEntity Unit;
            public DXEntity Tower;
            public bool IsOwnTower;
        }

        private static readonly Point[] CardinalExitOffsets =
        {
            new Point(0, 1),
            new Point(1, 0),
            new Point(0, -1),
            new Point(-1, 0)
        };

        private static readonly ZXKeyboardCommand[] AlwaysYieldCommands =
        {
            ZXKeyboardCommand.CameraUp,
            ZXKeyboardCommand.CameraDown,
            ZXKeyboardCommand.CameraLeft,
            ZXKeyboardCommand.CameraRight,
            ZXKeyboardCommand.CameraZoomIn,
            ZXKeyboardCommand.CameraZoomOut,
            ZXKeyboardCommand.Pause,
            ZXKeyboardCommand.GameMenu,
            ZXKeyboardCommand.CommandCenter,
            ZXKeyboardCommand.RepairAll,
            ZXKeyboardCommand.ShowMajors,
            ZXKeyboardCommand.ShowLifeMeters,
            ZXKeyboardCommand.FlatMode,
            ZXKeyboardCommand.SelectArmy,
            ZXKeyboardCommand.ShowGUI,
            ZXKeyboardCommand.DisplayEnergyMap,
            ZXKeyboardCommand.SelectionGroup1,
            ZXKeyboardCommand.SelectionGroup2,
            ZXKeyboardCommand.SelectionGroup3,
            ZXKeyboardCommand.SelectionGroup4,
            ZXKeyboardCommand.SelectionGroup5,
            ZXKeyboardCommand.SelectionGroup6,
            ZXKeyboardCommand.SelectionGroup7,
            ZXKeyboardCommand.SelectionGroup8
        };

        private static readonly ZXKeyboardCommand[] UnitConflictCommands =
        {
            ZXKeyboardCommand.CommandAttack,
            ZXKeyboardCommand.CommandStop,
            ZXKeyboardCommand.CommandHold,
            ZXKeyboardCommand.CommandPatrol,
            ZXKeyboardCommand.CommandTravel,
            ZXKeyboardCommand.CommandChase,
            ZXKeyboardCommand.CommandThrowGrenade,
            ZXKeyboardCommand.CommandUseItem_MediKit,
            ZXKeyboardCommand.CommandPlaceCarriedObject
        };

        private static readonly ZXKeyboardCommand[] StructureConflictCommands =
        {
            ZXKeyboardCommand.CommandDestroy,
            ZXKeyboardCommand.CommandUndoBuilding,
            ZXKeyboardCommand.CommandRepair,
            ZXKeyboardCommand.CommandUpgrade,
            ZXKeyboardCommand.CommandPauseProduction,
            ZXKeyboardCommand.CommandSetRallyPoint
        };

        /// <summary>
        /// Entry point from ZXSystemGameLevel.OnKeyDown. Returns true if the keypress was consumed.
        /// </summary>
        public static bool TryHandleKeyDown(DXKeys key)
        {
            if (key == DXKeys.None)
                return false;
            if (LockstepClock.LoadingLevel || DXGame.Current == null || GameBridge.LevelSystemInstance == null)
                return false;
            if (DXModalScreen.IsInModal || GameBridge.IsLevelEnded() || CoopSessionManager.IsGameplayInputLocked)
                return false;
            if (GameBridge.GetPendingCommandOnLevelSys() != null)
                return false;

            DXKeys garrisonKey = LocalPreferencesStore.TowerGarrisonKey;
            DXKeys ungarrisonKey = LocalPreferencesStore.TowerUngarrisonKey;
            var input = DXInputState.Current;
            bool isCtrl = input != null && (input.IsKeyPressed(DXKeys.Control, false)
                || input.IsKeyPressed(DXKeys.LControlKey, false)
                || input.IsKeyPressed(DXKeys.RControlKey, false));
            bool isShift = input != null && (input.IsKeyPressed(DXKeys.Shift, false)
                || input.IsKeyPressed(DXKeys.LShiftKey, false)
                || input.IsKeyPressed(DXKeys.RShiftKey, false));
            bool isAlt = input != null && (input.IsKeyPressed(DXKeys.Menu, false)
                || input.IsKeyPressed(DXKeys.LMenu, false)
                || input.IsKeyPressed(DXKeys.RMenu, false));

            bool triggerUngarrison = (ungarrisonKey != DXKeys.None && key == ungarrisonKey && !isCtrl)
                || (garrisonKey != DXKeys.None && key == garrisonKey && isAlt);
            bool triggerGarrison = !triggerUngarrison && garrisonKey != DXKeys.None && key == garrisonKey;

            if (!triggerGarrison && !triggerUngarrison)
                return false;

            byte localPlayerId = CommandInterceptor.LocalPlayerId;
            CollectLocalSelection(localPlayerId, out List<DXEntity> selectedUnits, out List<DXEntity> selectedTowers);
            bool hasUnits = selectedUnits.Count > 0;
            bool hasTowers = selectedTowers.Count > 0;

            if (!isAlt && IsKeyConflictingWithVanilla(key, hasUnits, hasTowers, isUngarrison: triggerUngarrison))
                return false;

            if (triggerGarrison)
            {
                // When neither enterable units nor CUnitsHolder towers are selected (e.g. CommandCenter or empty selection),
                // let vanilla handle F (CategoryDeffense) normally.
                if (!hasUnits && !hasTowers)
                    return false;

                GarrisonResult res = ExecuteAutoGarrisonInternal(
                    localPlayerId,
                    selectedUnits,
                    selectedTowers,
                    onePerEmptyTower: isCtrl,
                    shiftQueue: isShift,
                    radius: LocalPreferencesStore.TowerGarrisonRadius,
                    ignoreRadiusForPair: true);
                return res.Handled;
            }
            else
            {
                UngarrisonResult res = ExecuteAutoUngarrisonInternal(
                    localPlayerId,
                    selectedTowers,
                    explicitTowerIds: null,
                    explicitCenter: null,
                    radius: LocalPreferencesStore.TowerGarrisonRadius);
                return res.Handled;
            }
        }

        /// <summary>
        /// Programmatic / MCP test entry point for one-click tower garrison.
        /// </summary>
        public static GarrisonResult ExecuteAutoGarrison(
            bool onePerEmptyTower = false,
            bool shiftQueue = false,
            float? radiusOverride = null,
            ulong[] explicitUnitIds = null,
            ulong[] explicitTowerIds = null,
            bool ignoreRadiusForPair = true)
        {
            if (DXGame.Current == null)
                return new GarrisonResult { Handled = false, Mode = "no_game" };

            byte localPlayerId = CommandInterceptor.LocalPlayerId;
            List<DXEntity> units;
            List<DXEntity> towers;

            if ((explicitUnitIds != null && explicitUnitIds.Length > 0)
                || (explicitTowerIds != null && explicitTowerIds.Length > 0))
            {
                units = new List<DXEntity>();
                towers = new List<DXEntity>();
                if (explicitUnitIds != null)
                {
                    for (int i = 0; i < explicitUnitIds.Length; i++)
                    {
                        var ent = DXGame.Current.GetEntityByID(explicitUnitIds[i]);
                        if (ent != null && !ent.Disposed && GameBridge.CanUnitEnterBuilding(ent) && CanLocalControl(localPlayerId, ent))
                            units.Add(ent);
                    }
                }
                if (explicitTowerIds != null)
                {
                    for (int i = 0; i < explicitTowerIds.Length; i++)
                    {
                        var ent = DXGame.Current.GetEntityByID(explicitTowerIds[i]);
                        if (ent != null && !ent.Disposed && GameBridge.TryGetUnitsHolderInfo(ent, out _, out _, out _))
                            towers.Add(ent);
                    }
                }
                units.Sort(CompareEntitiesById);
                towers.Sort(CompareEntitiesById);
            }
            else
            {
                CollectLocalSelection(localPlayerId, out units, out towers);
            }

            float radius = radiusOverride ?? LocalPreferencesStore.TowerGarrisonRadius;
            return ExecuteAutoGarrisonInternal(
                localPlayerId,
                units,
                towers,
                onePerEmptyTower,
                shiftQueue,
                radius,
                ignoreRadiusForPair: ignoreRadiusForPair);
        }

        /// <summary>
        /// Programmatic / MCP test entry point for one-click tower ungarrison.
        /// </summary>
        public static UngarrisonResult ExecuteAutoUngarrison(
            float? radiusOverride = null,
            ulong[] explicitTowerIds = null,
            PointF? explicitCenter = null)
        {
            if (DXGame.Current == null)
                return new UngarrisonResult { Handled = false, Scope = "no_game" };

            byte localPlayerId = CommandInterceptor.LocalPlayerId;
            CollectLocalSelection(localPlayerId, out _, out List<DXEntity> selectedTowers);
            float radius = radiusOverride ?? LocalPreferencesStore.TowerGarrisonRadius;
            return ExecuteAutoUngarrisonInternal(localPlayerId, selectedTowers, explicitTowerIds, explicitCenter, radius);
        }

        private static GarrisonResult ExecuteAutoGarrisonInternal(
            byte localPlayerId,
            List<DXEntity> selectedUnits,
            List<DXEntity> selectedTowers,
            bool onePerEmptyTower,
            bool shiftQueue,
            float radius,
            bool ignoreRadiusForPair)
        {
            var result = new GarrisonResult { Handled = false, Mode = "none" };
            var game = DXGame.Current;
            if (game == null || GameBridge.TypeCUnitsHolder == null)
                return result;

            bool hasUnits = selectedUnits != null && selectedUnits.Count > 0;
            bool hasTowers = selectedTowers != null && selectedTowers.Count > 0;
            if (!hasUnits && !hasTowers)
                return result;

            Type travelType = GameBridge.GameAssembly?.GetType("ZX.Commands.Travel");
            object travelCmd = travelType != null ? GameBridge.GetCommandGeneric(travelType) : null;
            if (travelCmd == null)
                return result;

            // Consume the hotkey whenever eligible units or towers were selected so F doesn't leak into build tabs.
            result.Handled = true;
            float maxDistSq = radius > 0f ? radius * radius : float.MaxValue;

            HashSet<ulong> replacingUnitIds = null;
            if (!shiftQueue && hasUnits)
            {
                replacingUnitIds = new HashSet<ulong>();
                for (int i = 0; i < selectedUnits.Count; i++)
                    replacingUnitIds.Add(selectedUnits[i].ID);
            }

            Dictionary<ulong, int> enRouteByTower = CountEnRouteUnitsPerTower(game, replacingUnitIds);
            var assignments = new List<AssignedEntry>();

            if (hasUnits && hasTowers)
            {
                result.Mode = "selected_pair";
                List<TowerCandidate> candidates = BuildTowerCandidates(selectedTowers, localPlayerId, onePerEmptyTower, enRouteByTower);
                float pairMaxDistSq = ignoreRadiusForPair ? float.MaxValue : maxDistSq;
                MatchUnitsToTowers(selectedUnits, candidates, pairMaxDistSq, assignments);
            }
            else if (hasUnits)
            {
                result.Mode = "units_to_towers";
                var ownRaw = new List<DXEntity>();
                var allyRaw = new List<DXEntity>();
                bool multiFaction = CoopSessionManager.IsMultiFactionActive;

                foreach (var comp in game.ComponentsOfType(GameBridge.TypeCUnitsHolder))
                {
                    var tower = comp?.Entity;
                    if (tower == null || tower.Disposed) continue;
                    if (!GameBridge.TryGetUnitsHolderInfo(tower, out _, out _, out _)) continue;
                    if (radius > 0f && !IsWithinRangeOfAny(tower.Position, selectedUnits, maxDistSq))
                        continue;

                    bool isOwn = !multiFaction || CanLocalControl(localPlayerId, tower);
                    if (isOwn) ownRaw.Add(tower);
                    else allyRaw.Add(tower);
                }

                ownRaw.Sort(CompareEntitiesById);
                allyRaw.Sort(CompareEntitiesById);

                // Tier 1: Match own towers first
                List<TowerCandidate> ownCandidates = BuildTowerCandidates(ownRaw, localPlayerId, onePerEmptyTower, enRouteByTower);
                HashSet<ulong> matchedUnitIds = MatchUnitsToTowers(selectedUnits, ownCandidates, maxDistSq, assignments);

                // Tier 2: If unassigned units remain and Multi-Faction ally towers are nearby, borrow ally slots
                if (multiFaction && allyRaw.Count > 0 && matchedUnitIds.Count < selectedUnits.Count)
                {
                    var remainingUnits = new List<DXEntity>(selectedUnits.Count - matchedUnitIds.Count);
                    for (int i = 0; i < selectedUnits.Count; i++)
                    {
                        if (!matchedUnitIds.Contains(selectedUnits[i].ID))
                            remainingUnits.Add(selectedUnits[i]);
                    }
                    List<TowerCandidate> allyCandidates = BuildTowerCandidates(allyRaw, localPlayerId, onePerEmptyTower, enRouteByTower);
                    MatchUnitsToTowers(remainingUnits, allyCandidates, maxDistSq, assignments);
                }
            }
            else
            {
                // Towers selected, 0 units selected: pull nearby selectable own units into selected towers.
                result.Mode = "towers_pull_units";
                List<TowerCandidate> towerCandidates = BuildTowerCandidates(selectedTowers, localPlayerId, onePerEmptyTower, enRouteByTower);
                if (towerCandidates.Count > 0 && GameBridge.TypeUnit != null)
                {
                    var candidateUnits = new List<DXEntity>();
                    foreach (var ent in game.EntitiesOfType(GameBridge.TypeUnit))
                    {
                        if (ent == null || ent.Disposed) continue;
                        if (!CanLocalControl(localPlayerId, ent)) continue;
                        if (!GameBridge.CanUnitEnterBuilding(ent) || !GameBridge.IsEntitySelectableEnabled(ent)) continue;
                        if (GameBridge.TryGetCurrentTravelTargetEntityId(ent, out ulong curTargetId))
                        {
                            DXEntity curTargetEnt = game.GetEntityByID(curTargetId);
                            if (curTargetEnt != null && GameBridge.TryGetUnitsHolderInfo(curTargetEnt, out _, out _, out _))
                                continue;
                        }
                        if (radius > 0f && !IsUnitWithinRangeOfAnyCandidate(ent.Position, towerCandidates, maxDistSq))
                            continue;
                        candidateUnits.Add(ent);
                    }
                    candidateUnits.Sort(CompareEntitiesById);
                    MatchUnitsToTowers(candidateUnits, towerCandidates, maxDistSq, assignments);
                }
            }

            if (assignments.Count == 0)
                return result;

            int travelCmdId = GameBridge.GetCommandId(travelCmd);
            int curTick = game.IAIterationInt;

            // Group units heading to the exact same (towerId, quantizedTargetPos) to keep NetCommand count compact.
            var grouped = new Dictionary<string, (ulong TowerId, PointF TargetPos, List<ulong> UnitIds)>(StringComparer.Ordinal);
            var groupOrder = new List<string>();
            DXEntity firstUnit = null;
            DXEntity firstTower = null;

            for (int i = 0; i < assignments.Count; i++)
            {
                AssignedEntry entry = assignments[i];
                if (firstUnit == null) firstUnit = entry.Unit;
                if (firstTower == null) firstTower = entry.Tower;
                if (entry.IsOwnTower) result.AssignedOwnTowers++;
                else result.AssignedAllyTowers++;
                if (result.AssignedUnitIds == null) result.AssignedUnitIds = new List<ulong>(assignments.Count);
                result.AssignedUnitIds.Add(entry.Unit.ID);

                PointF targetPos = DXWorldGrid.GetNearestAvailablePositionNearToDestiny(1, entry.Unit.Cell, entry.Tower.Position, 10)
                    ?? entry.Tower.Position;
                int qx = (int)Math.Round(targetPos.X * 16f);
                int qy = (int)Math.Round(targetPos.Y * 16f);
                string key = string.Concat(
                    entry.Tower.ID.ToString(CultureInfo.InvariantCulture),
                    "|",
                    qx.ToString(CultureInfo.InvariantCulture),
                    ",",
                    qy.ToString(CultureInfo.InvariantCulture));

                if (!grouped.TryGetValue(key, out var bucket))
                {
                    bucket = (entry.Tower.ID, targetPos, new List<ulong>(4));
                    grouped[key] = bucket;
                    groupOrder.Add(key);
                }
                bucket.UnitIds.Add(entry.Unit.ID);
            }

            for (int i = 0; i < groupOrder.Count; i++)
            {
                var bucket = grouped[groupOrder[i]];
                bucket.UnitIds.Sort();
                var netCmd = new NetCommand
                {
                    Type = NetCommandType.ExecuteCommand,
                    PlayerId = localPlayerId,
                    TargetSimTick = curTick,
                    IsShiftQueued = shiftQueue,
                    CommandId = travelCmdId,
                    ExecutorEntityIds = bucket.UnitIds.ToArray(),
                    TargetEntityId = bucket.TowerId,
                    TargetPosition = bucket.TargetPos
                };
                CommandInterceptor.Dispatch(netCmd);
                result.CommandsDispatched++;
            }

            if (result.AssignedUnitIds != null && result.AssignedUnitIds.Count > 0)
                TacticalAdjutantManager.NotifyLocalPlayerTowerGarrisonOrder(result.AssignedUnitIds);

            if (firstTower != null)
                GameBridge.ShowGroundIndicatorForCommand(travelCmd, firstTower.Position, 0.6f);
            if (firstUnit != null)
                GameBridge.PlayUnitCommandVoice(firstUnit, isAttack: false);

            if (CoopSessionManager.IsMultiFactionActive && result.AssignedAllyTowers > 0)
            {
                DXKeys ungarrisonKey = LocalPreferencesStore.TowerUngarrisonKey;
                string withdrawKeyHint = ungarrisonKey != DXKeys.None ? $"{ungarrisonKey} / Alt+{LocalPreferencesStore.TowerGarrisonKey}" : $"Alt+{LocalPreferencesStore.TowerGarrisonKey}";
                string msg = result.AssignedOwnTowers > 0
                    ? Loc.F("garrison.in_both", result.AssignedOwnTowers, result.AssignedAllyTowers, withdrawKeyHint)
                    : Loc.F("garrison.in_ally", result.AssignedAllyTowers, withdrawKeyHint);
                GameBridge.ShowTopBanner(msg, Color.LightSkyBlue, 2400);
            }

            ModLogger.Info($"[TowerGarrison] Garrison mode={result.Mode}, own={result.AssignedOwnTowers}, ally={result.AssignedAllyTowers}, cmds={result.CommandsDispatched}, ctrl={onePerEmptyTower}, shift={shiftQueue}");
            return result;
        }

        private static UngarrisonResult ExecuteAutoUngarrisonInternal(
            byte localPlayerId,
            List<DXEntity> selectedTowers,
            ulong[] explicitTowerIds,
            PointF? explicitCenter,
            float radius)
        {
            var result = new UngarrisonResult { Handled = false, Scope = "none" };
            var game = DXGame.Current;
            if (game == null || GameBridge.TypeCUnitsHolder == null)
                return result;

            var targetTowers = new List<DXEntity>();

            if (explicitTowerIds != null && explicitTowerIds.Length > 0)
            {
                result.Scope = "explicit_towers";
                for (int i = 0; i < explicitTowerIds.Length; i++)
                {
                    var t = game.GetEntityByID(explicitTowerIds[i]);
                    if (t != null && !t.Disposed && HasOwnUnitInside(t, localPlayerId))
                        targetTowers.Add(t);
                }
                targetTowers.Sort(CompareEntitiesById);
            }
            else
            {
                // 1. Selected towers containing own units
                if (selectedTowers != null && selectedTowers.Count > 0)
                {
                    for (int i = 0; i < selectedTowers.Count; i++)
                    {
                        if (HasOwnUnitInside(selectedTowers[i], localPlayerId))
                            targetTowers.Add(selectedTowers[i]);
                    }
                    if (targetTowers.Count > 0)
                        result.Scope = "selected_towers";
                }

                // 2. Mouse-hovered tower (works on unselectable teammate towers in Multi-Faction mode!)
                if (targetTowers.Count == 0)
                {
                    DXEntity hovered = GameBridge.FindHoveredUnitsHolderEntity();
                    if (hovered != null && HasOwnUnitInside(hovered, localPlayerId))
                    {
                        targetTowers.Add(hovered);
                        result.Scope = "hovered_tower";
                    }
                }

                // 3. Nearby towers within radius around mouse/camera view (both own and teammate towers)
                if (targetTowers.Count == 0)
                {
                    result.Scope = "nearby_area";
                    PointF anchor = ResolveUngarrisonAnchor(explicitCenter);
                    float maxDistSq = radius > 0f ? radius * radius : float.MaxValue;
                    var scored = new List<(DXEntity Tower, float DistSq)>();

                    foreach (var comp in game.ComponentsOfType(GameBridge.TypeCUnitsHolder))
                    {
                        var tower = comp?.Entity;
                        if (tower == null || tower.Disposed || !HasOwnUnitInside(tower, localPlayerId))
                            continue;

                        float dx = tower.Position.X - anchor.X;
                        float dy = tower.Position.Y - anchor.Y;
                        float distSq = dx * dx + dy * dy;
                        if (radius > 0f && distSq > maxDistSq)
                            continue;

                        scored.Add((tower, distSq));
                    }

                    scored.Sort((a, b) =>
                    {
                        int cmp = a.DistSq.CompareTo(b.DistSq);
                        return cmp != 0 ? cmp : a.Tower.ID.CompareTo(b.Tower.ID);
                    });

                    for (int i = 0; i < scored.Count; i++)
                        targetTowers.Add(scored[i].Tower);
                }
            }

            if (targetTowers.Count == 0)
                return result;

            int curTick = game.IAIterationInt;
            bool multiFaction = CoopSessionManager.IsMultiFactionActive;
            DXEntity firstExtractedUnit = null;

            for (int t = 0; t < targetTowers.Count; t++)
            {
                DXEntity tower = targetTowers[t];
                if (!GameBridge.TryGetUnitsHolderInfo(tower, out _, out int totalSlots, out _))
                    continue;

                bool isOwnTower = !multiFaction || CanLocalControl(localPlayerId, tower);
                for (int slot = 0; slot < totalSlots; slot++)
                {
                    DXEntity unitInside = GameBridge.GetUnitsHolderSlotEntity(tower, slot);
                    if (unitInside == null || unitInside.Disposed)
                        continue;
                    if (!CanLocalControl(localPlayerId, unitInside))
                        continue;

                    object extractCmd = GameBridge.GetExtractFromSlotCommand(slot);
                    if (extractCmd == null)
                        continue;

                    Point dir = CardinalExitOffsets[slot & 3];
                    Point desiredCell = new Point(tower.Cell.X + dir.X * 2, tower.Cell.Y + dir.Y * 2);
                    Point? exitCell = DXWorldGrid.GetNearestAvailableCellAroundAreaNearToDestiny(1, tower.CellArea, desiredCell, 10);
                    PointF exitPos = exitCell.HasValue ? DXWorldGrid.PointFromCell_Center(exitCell.Value) : tower.Position;

                    var netCmd = new NetCommand
                    {
                        Type = NetCommandType.ExecuteCommand,
                        PlayerId = localPlayerId,
                        TargetSimTick = curTick,
                        IsShiftQueued = false,
                        CommandId = GameBridge.GetCommandId(extractCmd),
                        BuildingTypeName = "ZX.Commands.ExtractFromUnitHolderSlot|" + unitInside.ID.ToString(CultureInfo.InvariantCulture),
                        QueueSlotIndex = (byte)slot,
                        ExecutorEntityIds = new[] { tower.ID },
                        TargetEntityId = 0UL,
                        TargetPosition = exitPos
                    };
                    CommandInterceptor.Dispatch(netCmd);
                    result.CommandsDispatched++;
                    if (isOwnTower) result.ExtractedFromOwnTowers++;
                    else result.ExtractedFromAllyTowers++;
                    if (firstExtractedUnit == null) firstExtractedUnit = unitInside;
                }
            }

            result.Handled = result.CommandsDispatched > 0;
            if (firstExtractedUnit != null)
                GameBridge.PlayUnitCommandVoice(firstExtractedUnit, isAttack: false);

            if (multiFaction && result.ExtractedFromAllyTowers > 0)
            {
                string msg = result.ExtractedFromOwnTowers > 0
                    ? Loc.F("garrison.out_both", result.TotalExtracted, result.ExtractedFromAllyTowers)
                    : Loc.F("garrison.out_ally", result.ExtractedFromAllyTowers);
                GameBridge.ShowTopBanner(msg, Color.LightGreen, 2200);
            }

            ModLogger.Info($"[TowerGarrison] Ungarrison scope={result.Scope}, own={result.ExtractedFromOwnTowers}, ally={result.ExtractedFromAllyTowers}, cmds={result.CommandsDispatched}");
            return result;
        }

        private static HashSet<ulong> MatchUnitsToTowers(
            List<DXEntity> units,
            List<TowerCandidate> towers,
            float maxDistSq,
            List<AssignedEntry> output)
        {
            var assignedUnits = new HashSet<ulong>();
            if (units == null || towers == null || units.Count == 0 || towers.Count == 0)
                return assignedUnits;

            var pairs = new List<CandidatePair>(units.Count * Math.Min(towers.Count, 16));
            for (int u = 0; u < units.Count; u++)
            {
                DXEntity unit = units[u];
                PointF up = unit.Position;
                for (int t = 0; t < towers.Count; t++)
                {
                    if (towers[t].RemainingSlots <= 0) continue;
                    DXEntity tower = towers[t].Tower;
                    float dx = up.X - tower.Position.X;
                    float dy = up.Y - tower.Position.Y;
                    float d2 = dx * dx + dy * dy;
                    if (d2 > maxDistSq) continue;

                    pairs.Add(new CandidatePair
                    {
                        UnitIndex = u,
                        TowerIndex = t,
                        DistSq = d2,
                        TowerId = tower.ID,
                        UnitId = unit.ID
                    });
                }
            }

            if (pairs.Count == 0)
                return assignedUnits;

            pairs.Sort((a, b) =>
            {
                int cmp = a.DistSq.CompareTo(b.DistSq);
                if (cmp != 0) return cmp;
                cmp = a.TowerId.CompareTo(b.TowerId);
                if (cmp != 0) return cmp;
                return a.UnitId.CompareTo(b.UnitId);
            });

            for (int i = 0; i < pairs.Count; i++)
            {
                CandidatePair p = pairs[i];
                DXEntity unit = units[p.UnitIndex];
                if (assignedUnits.Contains(unit.ID))
                    continue;

                TowerCandidate tc = towers[p.TowerIndex];
                if (tc.RemainingSlots <= 0)
                    continue;

                tc.RemainingSlots--;
                towers[p.TowerIndex] = tc;
                assignedUnits.Add(unit.ID);
                output.Add(new AssignedEntry
                {
                    Unit = unit,
                    Tower = tc.Tower,
                    IsOwnTower = tc.IsOwn
                });

                if (assignedUnits.Count >= units.Count)
                    break;
            }

            return assignedUnits;
        }

        private static List<TowerCandidate> BuildTowerCandidates(
            List<DXEntity> towers,
            byte localPlayerId,
            bool onePerEmptyTower,
            Dictionary<ulong, int> enRouteByTower)
        {
            var list = new List<TowerCandidate>(towers.Count);
            bool multiFaction = CoopSessionManager.IsMultiFactionActive;
            for (int i = 0; i < towers.Count; i++)
            {
                DXEntity t = towers[i];
                if (!GameBridge.TryGetUnitsHolderInfo(t, out _, out int totalSlots, out int usedSlots))
                    continue;

                int enRoute = 0;
                if (enRouteByTower != null)
                    enRouteByTower.TryGetValue(t.ID, out enRoute);

                int effectiveUsed = usedSlots + enRoute;
                int avail = onePerEmptyTower
                    ? (effectiveUsed == 0 ? 1 : 0)
                    : Math.Max(0, totalSlots - effectiveUsed);
                if (avail <= 0)
                    continue;

                list.Add(new TowerCandidate
                {
                    Tower = t,
                    RemainingSlots = avail,
                    IsOwn = !multiFaction || CanLocalControl(localPlayerId, t)
                });
            }
            return list;
        }

        private static Dictionary<ulong, int> CountEnRouteUnitsPerTower(DXGame game, HashSet<ulong> excludedUnitIds)
        {
            var counts = new Dictionary<ulong, int>();
            if (game == null || GameBridge.TypeUnit == null)
                return counts;

            foreach (var ent in game.EntitiesOfType(GameBridge.TypeUnit))
            {
                if (ent == null || ent.Disposed) continue;
                if (excludedUnitIds != null && excludedUnitIds.Contains(ent.ID)) continue;
                if (!GameBridge.CanUnitEnterBuilding(ent)) continue;
                if (GameBridge.TryGetCurrentTravelTargetEntityId(ent, out ulong targetId) && targetId != 0UL)
                {
                    counts.TryGetValue(targetId, out int c);
                    counts[targetId] = c + 1;
                }
            }
            return counts;
        }

        private static void CollectLocalSelection(byte localPlayerId, out List<DXEntity> units, out List<DXEntity> towers)
        {
            units = new List<DXEntity>();
            towers = new List<DXEntity>();
            foreach (object item in GameBridge.EnumerateSelectedComponents())
            {
                var ent = (item as DXComponent)?.Entity;
                if (ent == null || ent.Disposed) continue;
                if (!CanLocalControl(localPlayerId, ent)) continue;

                if (GameBridge.CanUnitEnterBuilding(ent))
                    units.Add(ent);
                else if (GameBridge.TryGetUnitsHolderInfo(ent, out _, out _, out _))
                    towers.Add(ent);
            }
            units.Sort(CompareEntitiesById);
            towers.Sort(CompareEntitiesById);
        }

        private static bool HasOwnUnitInside(DXEntity tower, byte localPlayerId)
        {
            if (!GameBridge.TryGetUnitsHolderInfo(tower, out _, out int totalSlots, out int usedSlots) || usedSlots <= 0)
                return false;

            for (int i = 0; i < totalSlots; i++)
            {
                DXEntity u = GameBridge.GetUnitsHolderSlotEntity(tower, i);
                if (u != null && !u.Disposed && CanLocalControl(localPlayerId, u))
                    return true;
            }
            return false;
        }

        private static PointF ResolveUngarrisonAnchor(PointF? explicitCenter)
        {
            if (explicitCenter.HasValue)
                return explicitCenter.Value;

            var cam = CameraProbe.Capture();
            PointF camWorldCenter = cam.Valid
                ? DXWorldGrid.WorldPointFromScenePoint(new PointF(cam.X + cam.W * 0.5f, cam.Y + cam.H * 0.5f))
                : PointF.Empty;

            if (GameBridge.TryGetMouseWorldPosition(out PointF mousePos, out _) && mousePos != PointF.Empty)
            {
                if (!cam.Valid)
                    return mousePos;

                PointF mouseScene = DXWorldGrid.ScenePointFromWorldPoint(mousePos);
                RectangleF expandedCam = new RectangleF(cam.X - 4f, cam.Y - 4f, cam.W + 8f, cam.H + 8f);
                if (expandedCam.Contains(mouseScene))
                    return mousePos;
            }

            return camWorldCenter;
        }

        private static bool IsWithinRangeOfAny(PointF pos, List<DXEntity> entities, float maxDistSq)
        {
            for (int i = 0; i < entities.Count; i++)
            {
                PointF ep = entities[i].Position;
                float dx = pos.X - ep.X;
                float dy = pos.Y - ep.Y;
                if (dx * dx + dy * dy <= maxDistSq)
                    return true;
            }
            return false;
        }

        private static bool IsUnitWithinRangeOfAnyCandidate(PointF pos, List<TowerCandidate> candidates, float maxDistSq)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                PointF tp = candidates[i].Tower.Position;
                float dx = pos.X - tp.X;
                float dy = pos.Y - tp.Y;
                if (dx * dx + dy * dy <= maxDistSq)
                    return true;
            }
            return false;
        }

        private static bool CanLocalControl(byte localPlayerId, DXEntity entity)
        {
            if (entity == null || entity.Disposed)
                return false;
            if (!CoopSessionManager.IsMultiFactionActive)
                return GameBridge.IsPlayerEntity(entity);
            return FactionOwnershipTracker.CanPlayerControl(localPlayerId, entity);
        }

        private static bool IsKeyConflictingWithVanilla(DXKeys key, bool hasUnitsSelected, bool hasTowersSelected, bool isUngarrison)
        {
            for (int i = 0; i < AlwaysYieldCommands.Length; i++)
            {
                if (GameBridge.IsKeyBoundToCommand(key, AlwaysYieldCommands[i]))
                    return true;
            }

            if (hasUnitsSelected)
            {
                for (int i = 0; i < UnitConflictCommands.Length; i++)
                {
                    if (GameBridge.IsKeyBoundToCommand(key, UnitConflictCommands[i]))
                        return true;
                }
            }

            if (hasTowersSelected && !hasUnitsSelected)
            {
                for (int i = 0; i < StructureConflictCommands.Length; i++)
                {
                    if (GameBridge.IsKeyBoundToCommand(key, StructureConflictCommands[i]))
                        return true;
                }
            }

            // When ungarrison is triggered on a non-Alt key with no units/towers selected (e.g. CommandCenter selected),
            // do not hijack build-category keys if the user bound ungarrison to B/F/C/E/I/M/R/T.
            if (isUngarrison && !hasUnitsSelected && !hasTowersSelected)
            {
                if (GameBridge.IsKeyBoundToCommand(key, ZXKeyboardCommand.CategoryBonus)
                    || GameBridge.IsKeyBoundToCommand(key, ZXKeyboardCommand.CategoryDeffense)
                    || GameBridge.IsKeyBoundToCommand(key, ZXKeyboardCommand.CategoryColonists)
                    || GameBridge.IsKeyBoundToCommand(key, ZXKeyboardCommand.CategoryEnergy)
                    || GameBridge.IsKeyBoundToCommand(key, ZXKeyboardCommand.CategoryIndustry)
                    || GameBridge.IsKeyBoundToCommand(key, ZXKeyboardCommand.CategoryMillitary)
                    || GameBridge.IsKeyBoundToCommand(key, ZXKeyboardCommand.CategoryResources)
                    || GameBridge.IsKeyBoundToCommand(key, ZXKeyboardCommand.CategoryWonders))
                {
                    return true;
                }
            }

            return false;
        }

        private static int CompareEntitiesById(DXEntity a, DXEntity b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a == null) return -1;
            if (b == null) return 1;
            return a.ID.CompareTo(b.ID);
        }
    }
}
