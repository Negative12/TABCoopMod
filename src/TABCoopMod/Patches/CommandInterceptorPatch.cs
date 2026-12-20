using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.UI;
using ZX;

namespace TABCoopMod.Patches
{
    internal enum PendingOrderUniqueKind
    {
        None = 0,
        PerExecutor = 1,
        PerCommand = 2,
        PerExecutorSlot = 3
    }

    /// <summary>
    /// Thread-safe ledger reserving local build and order resource costs between local UI capture
    /// and deterministic Lockstep execution so rapid/batch commands cannot overspend stock.
    /// </summary>
    internal sealed class LocalPendingResourceLedger
    {
        public const double PendingTimeoutMs = 3000.0;
        public const int PendingTimeoutTicks = 120;

        private struct PendingEntry
        {
            public bool IsBuild;
            public long GhostId;
            public byte PlayerId;
            public int Tick;
            public double TimestampMs;
            public Rectangle Area;
            public string TypeName;
            public ulong ExecutorId;
            public int CommandId;
            public byte SlotIndex;
            public PendingOrderUniqueKind UniqueKind;
            public GameBridge.PendingResourceCost Cost;
        }

        private readonly object _sync = new object();
        private readonly List<PendingEntry> _entries = new List<PendingEntry>();
        private long _nextGhostId;

        public int Count
        {
            get
            {
                lock (_sync) return _entries.Count;
            }
        }

        public bool TryReserveBuild(
            byte playerId,
            Rectangle footprint,
            string typeName,
            bool isBonus,
            GameBridge.PendingResourceCost cost,
            int currentTick,
            double nowMs,
            bool isPaused,
            Func<GameBridge.PendingResourceCost, GameBridge.PendingResourceCost, bool> canAfford,
            out long ghostId,
            out List<long> expiredGhostIds,
            out GameBridge.PendingResourceCost pendingBefore,
            bool requireTickProgress = true)
        {
            ghostId = 0;
            pendingBefore = default;

            lock (_sync)
            {
                PruneExpiredLocked(currentTick, nowMs, isPaused, requireTickProgress, out expiredGhostIds);

                for (int i = 0; i < _entries.Count; i++)
                {
                    var entry = _entries[i];
                    if (entry.IsBuild)
                    {
                        if (!footprint.IsEmpty)
                        {
                            if (!entry.Area.IsEmpty && entry.Area.IntersectsWith(footprint))
                                return false;
                        }
                        else if (entry.Area.IsEmpty && string.Equals(entry.TypeName, typeName, StringComparison.Ordinal))
                        {
                            return false;
                        }
                    }

                    if (entry.PlayerId == playerId)
                        pendingBefore = pendingBefore + entry.Cost;
                }

                if (!isBonus && canAfford != null && !canAfford(cost, pendingBefore))
                    return false;

                ghostId = ++_nextGhostId;
                _entries.Add(new PendingEntry
                {
                    IsBuild = true,
                    GhostId = ghostId,
                    PlayerId = playerId,
                    Tick = currentTick,
                    TimestampMs = nowMs,
                    Area = footprint,
                    TypeName = typeName,
                    Cost = isBonus ? default : cost
                });
                return true;
            }
        }

        public bool TryReserveOrder(
            byte playerId,
            ulong executorId,
            int commandId,
            byte slotIndex,
            PendingOrderUniqueKind uniqueKind,
            GameBridge.PendingResourceCost cost,
            int currentTick,
            double nowMs,
            bool isPaused,
            Func<GameBridge.PendingResourceCost, GameBridge.PendingResourceCost, bool> canAfford,
            out List<long> expiredGhostIds,
            out GameBridge.PendingResourceCost pendingBefore,
            out string rejectReason,
            bool requireTickProgress = true)
        {
            pendingBefore = default;
            rejectReason = null;

            lock (_sync)
            {
                PruneExpiredLocked(currentTick, nowMs, isPaused, requireTickProgress, out expiredGhostIds);

                for (int i = 0; i < _entries.Count; i++)
                {
                    var entry = _entries[i];
                    if (entry.PlayerId != playerId)
                        continue;

                    if (!entry.IsBuild)
                    {
                        bool duplicate = false;
                        switch (uniqueKind)
                        {
                            case PendingOrderUniqueKind.PerExecutor:
                                duplicate = entry.ExecutorId == executorId && entry.CommandId == commandId;
                                break;
                            case PendingOrderUniqueKind.PerCommand:
                                duplicate = entry.CommandId == commandId;
                                break;
                            case PendingOrderUniqueKind.PerExecutorSlot:
                                duplicate = entry.ExecutorId == executorId
                                    && entry.CommandId == commandId
                                    && entry.SlotIndex == slotIndex;
                                break;
                        }

                        if (duplicate)
                        {
                            rejectReason = $"duplicate pending order ({uniqueKind})";
                            return false;
                        }
                    }

                    pendingBefore = pendingBefore + entry.Cost;
                }

                if (canAfford != null && !canAfford(cost, pendingBefore))
                {
                    rejectReason = "insufficient resources after pending pre-deduction";
                    return false;
                }

                _entries.Add(new PendingEntry
                {
                    IsBuild = false,
                    PlayerId = playerId,
                    Tick = currentTick,
                    TimestampMs = nowMs,
                    ExecutorId = executorId,
                    CommandId = commandId,
                    SlotIndex = slotIndex,
                    UniqueKind = uniqueKind,
                    Cost = cost
                });
                return true;
            }
        }

        public void ConfirmBuild(string typeName, Rectangle footprint, out long removedGhostId)
        {
            removedGhostId = 0;
            lock (_sync)
            {
                int matchIdx = -1;
                for (int i = 0; i < _entries.Count; i++)
                {
                    var entry = _entries[i];
                    if (!entry.IsBuild)
                        continue;
                    if (!footprint.IsEmpty && !entry.Area.IsEmpty && entry.Area == footprint)
                    {
                        matchIdx = i;
                        break;
                    }
                }
                if (matchIdx < 0 && !string.IsNullOrEmpty(typeName))
                {
                    for (int i = 0; i < _entries.Count; i++)
                    {
                        var entry = _entries[i];
                        if (entry.IsBuild && string.Equals(entry.TypeName, typeName, StringComparison.Ordinal))
                        {
                            matchIdx = i;
                            break;
                        }
                    }
                }
                if (matchIdx >= 0)
                {
                    removedGhostId = _entries[matchIdx].GhostId;
                    _entries.RemoveAt(matchIdx);
                }
            }
        }

        public bool ConfirmOrder(byte playerId, ulong executorId, int commandId, byte slotIndex)
        {
            lock (_sync)
            {
                for (int i = 0; i < _entries.Count; i++)
                {
                    var entry = _entries[i];
                    if (entry.IsBuild || entry.PlayerId != playerId || entry.CommandId != commandId)
                        continue;

                    bool executorMatches = entry.ExecutorId == executorId
                        || entry.UniqueKind == PendingOrderUniqueKind.PerCommand;
                    if (!executorMatches)
                        continue;

                    if ((entry.UniqueKind == PendingOrderUniqueKind.PerExecutorSlot || entry.SlotIndex > 0 || slotIndex > 0)
                        && entry.SlotIndex != slotIndex)
                        continue;

                    _entries.RemoveAt(i);
                    return true;
                }
                return false;
            }
        }

        public void PruneExpired(int currentTick, double nowMs, bool isPaused, out List<long> expiredGhostIds, bool requireTickProgress = true)
        {
            lock (_sync)
            {
                PruneExpiredLocked(currentTick, nowMs, isPaused, requireTickProgress, out expiredGhostIds);
            }
        }

        public void Clear()
        {
            lock (_sync)
            {
                _entries.Clear();
            }
        }

        private void PruneExpiredLocked(int currentTick, double nowMs, bool isPaused, bool requireTickProgress, out List<long> expiredGhostIds)
        {
            expiredGhostIds = null;
            if (_entries.Count == 0)
                return;

            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                var entry = _entries[i];

                // Defensive rollback guard (e.g. if level tick went backwards without resetting ledger).
                if (currentTick < entry.Tick)
                {
                    if (entry.GhostId > 0)
                        (expiredGhostIds ?? (expiredGhostIds = new List<long>())).Add(entry.GhostId);
                    _entries.RemoveAt(i);
                    continue;
                }

                if (nowMs < entry.TimestampMs)
                {
                    entry.TimestampMs = nowMs;
                    _entries[i] = entry;
                    continue;
                }

                if (isPaused)
                    continue;

                bool wallExpired = (nowMs - entry.TimestampMs) > PendingTimeoutMs;
                bool tickExpired = (currentTick - entry.Tick) > PendingTimeoutTicks;

                // When simulation ticks are stalled (e.g. waiting on a lagging teammate via TurnInputTickGate
                // or Host backpressure), queued NetCommands are still awaiting delivery/execution and have NOT
                // deducted resources yet. Only expire if BOTH wall-clock AND sim-ticks moved past timeout.
                bool expired = requireTickProgress ? (wallExpired && tickExpired) : (wallExpired || tickExpired);
                if (expired)
                {
                    if (entry.GhostId > 0)
                        (expiredGhostIds ?? (expiredGhostIds = new List<long>())).Add(entry.GhostId);
                    _entries.RemoveAt(i);
                }
            }
        }
    }

    /// <summary>
    /// Intercepts local player gameplay commands when Lockstep / Recording mode is active,
    /// converts them into NetCommand packets, and routes them through the active CommandRouter.
    /// Carefully ignores AI/internal command invocations (e.g., zombie attacks, production queue auto-advance).
    /// </summary>
    public static class CommandInterceptor
    {
        public static bool IsInterceptionEnabled { get; set; }
        public static byte LocalPlayerId { get; set; } = 1;

        /// <summary>
        /// Callback invoked whenever a local player command is intercepted.
        /// In single-player replay verification, this records the command and executes it at the current tick;
        /// in multiplayer Lockstep, this queues the command into the current TurnInputBatch.
        /// </summary>
        public static Action<NetCommand> OnLocalCommandCaptured;

        /// <summary>
        /// Routes a command through the session (or executes it directly when no session is active).
        /// Use this for commands generated outside the Harmony capture points (pause/speed keys).
        /// </summary>
        public static void Dispatch(NetCommand cmd)
        {
            if (cmd == null) return;
            var callback = OnLocalCommandCaptured;
            if (callback != null) callback(cmd);
            else CommandExecutor.Execute(cmd);
        }

        public static void ConfirmLocalPendingBuild(string typeName, Rectangle footprint)
        {
            Patch_ZXCommand_Execute.ConfirmPendingBuild(typeName, footprint);
        }

        public static void ConfirmLocalPendingOrder(ulong executorId, int commandId, byte playerId, byte slotIndex = 0)
        {
            Patch_ZXCommand_Execute.ConfirmPendingOrder(executorId, commandId, playerId, slotIndex);
        }

        public static void DispatchCustomEventChoice(int choiceEpochId, byte optionIndex, bool isCancel, byte choiceKindTag)
        {
            var cmd = new NetCommand
            {
                Type = NetCommandType.CustomEventChoice,
                PlayerId = LocalPlayerId,
                TargetSimTick = DXGame.Current?.IAIterationInt ?? 0,
                CommandId = choiceEpochId,
                MayorOptionIndex = optionIndex,
                IsMayorFinalDecision = isCancel,
                QueueSlotIndex = choiceKindTag
            };
            Dispatch(cmd);
        }

        public static void DispatchCustomTechShopPurchase(ulong ccEntityId, int commandId, int[] choicePath)
        {
            if (ccEntityId == 0UL || choicePath == null || choicePath.Length == 0)
                return;
            var cmd = new NetCommand
            {
                Type = NetCommandType.CustomTechShopPurchase,
                PlayerId = LocalPlayerId,
                TargetSimTick = DXGame.Current?.IAIterationInt ?? 0,
                CommandId = commandId,
                ExecutorEntityIds = new[] { ccEntityId },
                BuildingTypeName = "TECHSHOP:" + string.Join(",", choicePath)
            };
            Dispatch(cmd);
        }

        public static void ClearPendingLocalBuilds()
        {
            Patch_ZXCommand_Execute.ClearPendingBuilds();
        }

        /// <summary>
        /// Internal flag set while CCommandable.#=zrz2EI1A= (production queue auto-advance) is running,
        /// so auto-popped queued orders are NOT mistaken for new player clicks!
        /// </summary>
        [ThreadStatic]
        internal static bool InQueueAutoAdvance;

        /// <summary>
        /// Internal flag set while ExecuteGroupMoveCommand is running, so the per-unit Travel.#=zfmgzkuw=
        /// loop in ZXSystemGameLevel right-click/left-click is swallowed after GroupMoveOrPatrol is already captured.
        /// </summary>
        [ThreadStatic]
        internal static bool SuppressIndividualMoveExecution;
    }

    // NOTE: ZXCommand, ZXEntity, ZXCommandTarget, CCommandable and CSelectable are cross-assembly
    // internal types. Desktop CLR 4.6 throws TypeAccessException when a patch signature or body
    // references them directly, so all 5 patches use TargetMethod() + object / DXEntity / DXComponent.

    // 1. Track CCommandable.#=zrz2EI1A= (Queue auto-advance) so we don't intercept internal queue transitions
    [HarmonyPatch]
    public static class Patch_CCommandable_AdvanceQueue
    {
        public static MethodBase TargetMethod() =>
            AccessTools.Method(GameBridge.TypeCCommandable, ObfuscatedSymbols.Method_CCommandable_AdvanceQueue);

        [HarmonyPrefix]
        public static void Prefix() => CommandInterceptor.InQueueAutoAdvance = true;

        [HarmonyPostfix]
        public static void Postfix() => CommandInterceptor.InQueueAutoAdvance = false;
    }

    // 2. Intercept Group Move / Distributed Target Assignment (#=zQp2M56bpPd9jmiNkVA==)
    [HarmonyPatch]
    public static class Patch_LevelSys_GroupMoveSelected
    {
        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(
                GameBridge.TypeZXSystemGameLevel,
                ObfuscatedSymbols.Method_LevelSys_GroupMoveSelected,
                new[] { GameBridge.TypeZXCommand, typeof(PointF) });
        }

        [HarmonyPrefix]
        public static bool Prefix(object __0, PointF __1)
        {
            if (TABCoopMod.Sync.CoopSessionManager.IsGameplayInputLocked)
                return false;

            if (!CommandExecutor.IsReplayingCommand
                && !LockstepClock.IsSimulationThreadActive
                && !AI.TacticalAdjutantManager.IsAdjutantDispatching
                && (DXGame.Current == null || DXGame.Current.IsDrawingThread))
            {
                ulong[] localSel = GameBridge.GetSelectedPlayerEntityIds();
                if (localSel != null && localSel.Length > 0)
                    AI.TacticalAdjutantManager.NotifyLocalPlayerManualOrder(__0, localSel, __1, 0UL);
            }

            if (!CommandInterceptor.IsInterceptionEnabled || CommandExecutor.IsReplayingCommand || LockstepClock.IsSimulationThreadActive)
                return true;

            ulong[] unitIds = GameBridge.GetSelectedPlayerEntityIds();

            // Nothing movable selected: let vanilla handle the click (e.g. right-clicking with a
            // building selected). Swallowing it here would silently eat legitimate input.
            if (unitIds == null || unitIds.Length == 0)
                return true;

            var netCmd = new NetCommand
            {
                Type = NetCommandType.GroupMoveOrPatrol,
                PlayerId = CommandInterceptor.LocalPlayerId,
                TargetSimTick = DXGame.Current?.IAIterationInt ?? 0,
                IsShiftQueued = DXInputState.Current?.IsKeyPressed(DXKeys.Shift, false) ?? false,
                CommandId = GameBridge.GetCommandId(__0),
                ExecutorEntityIds = unitIds,
                TargetPosition = __1
            };

            // Show local ground click indicator and immediate unit confirmation voice at 0ms.
            GameBridge.ShowGroundIndicatorForCommand(__0, __1, 1f);
            DXEntity leadUnit = DXGame.Current?.GetEntityByID(unitIds[0]);
            if (leadUnit != null)
                GameBridge.PlayUnitCommandVoice(leadUnit, GameBridge.IsAttackCommand(__0));

            CommandInterceptor.SuppressIndividualMoveExecution = true;
            CommandInterceptor.OnLocalCommandCaptured?.Invoke(netCmd);
            return false;
        }
    }

    // 3. Intercept Generic ZXCommand.#=zfmgzkuw=(ZXEntity executor, ZXCommandTarget target)
    [HarmonyPatch]
    public static class Patch_ZXCommand_Execute
    {
        private static readonly LocalPendingResourceLedger _pendingLedger = new LocalPendingResourceLedger();
        private static readonly object _pendingRepairsSync = new object();
        private static readonly Func<GameBridge.PendingResourceCost, GameBridge.PendingResourceCost, bool> _canAffordPending =
            (candidate, pending) => GameBridge.CanAffordWithPending(candidate, pending);

        private static void RemovePendingBuildGhosts(List<long> ghostIds)
        {
            if (ghostIds == null)
                return;
            for (int i = 0; i < ghostIds.Count; i++)
            {
                if (ghostIds[i] > 0)
                    AllyOverlayRenderer.RemovePendingBuildGhost(ghostIds[i]);
            }
        }

        internal static int PendingLedgerCountForTest => _pendingLedger.Count;

        internal static void ConfirmPendingBuild(string typeName, Rectangle footprint)
        {
            _pendingLedger.ConfirmBuild(typeName, footprint, out long removedGhostId);
            if (removedGhostId > 0)
                AllyOverlayRenderer.RemovePendingBuildGhost(removedGhostId);
        }

        internal static void ConfirmPendingOrder(ulong executorId, int commandId, byte playerId, byte slotIndex)
        {
            _pendingLedger.ConfirmOrder(playerId, executorId, commandId, slotIndex);
        }

        internal static void PruneExpiredPendingBuilds()
        {
            double nowMs = DXHelper_Environment.Ticks;
            int curTick = DXGame.Current?.IAIterationInt ?? 0;
            bool isPaused = LockstepClock.PausedBySession || (DXGame.Current != null && DXGame.Current.Paused);
            bool requireTickProgress = TABCoopMod.Sync.CoopSessionManager.IsSessionActive
                && TABCoopMod.Sync.CoopSessionManager.IsInSyncedLevel;
            _pendingLedger.PruneExpired(curTick, nowMs, isPaused, out List<long> expiredGhosts, requireTickProgress);
            RemovePendingBuildGhosts(expiredGhosts);
        }

        internal static void ClearPendingBuilds()
        {
            _pendingLedger.Clear();
            lock (_pendingRepairsSync)
            {
                _recentLocalRepairsByEntity.Clear();
            }
            AllyOverlayRenderer.ClearPendingBuildGhosts();
        }

        private static PendingOrderUniqueKind ClassifyPendingOrderUniqueKind(object command, bool isMercenary)
        {
            if (isMercenary)
                return PendingOrderUniqueKind.PerExecutorSlot;
            if (GameBridge.IsRepairCommand(command))
                return PendingOrderUniqueKind.PerExecutor;
            if (GameBridge.TypeTrain != null && GameBridge.TypeTrain.IsInstanceOfType(command))
                return PendingOrderUniqueKind.None;
            if (GameBridge.TypeUpgrade != null && GameBridge.TypeUpgrade.IsInstanceOfType(command))
                return PendingOrderUniqueKind.PerExecutor;
            if (GameBridge.TypeTechnology != null && GameBridge.TypeTechnology.IsInstanceOfType(command))
                return PendingOrderUniqueKind.PerCommand;
            return PendingOrderUniqueKind.PerExecutor;
        }

        private static readonly Dictionary<ulong, (int Tick, double TimestampMs)> _recentLocalRepairsByEntity =
            new Dictionary<ulong, (int Tick, double TimestampMs)>();

        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(
                GameBridge.TypeZXCommand,
                ObfuscatedSymbols.Method_ZXCommand_Execute,
                new[] { GameBridge.TypeZXEntity, GameBridge.TypeZXCommandTarget });
        }

        [HarmonyPrefix]
        public static bool Prefix(object __instance, object __0, object __1)
        {
            if (TABCoopMod.Sync.CoopSessionManager.IsGameplayInputLocked)
                return false;

            if (!CommandExecutor.IsReplayingCommand
                && !CommandInterceptor.InQueueAutoAdvance
                && !CommandInterceptor.SuppressIndividualMoveExecution
                && !LockstepClock.IsSimulationThreadActive
                && !AI.TacticalAdjutantManager.IsAdjutantDispatching
                && (DXGame.Current == null || DXGame.Current.IsDrawingThread))
            {
                var localExec = __0 as DXEntity;
                if (localExec != null && GameBridge.IsPlayerEntity(localExec) && !GameBridge.IsWeaponSubCommand(__instance))
                {
                    GameBridge.UnpackCommandTarget(__1, out ulong tEntId, out PointF tPos, out _, out _);
                    AI.TacticalAdjutantManager.NotifyLocalPlayerManualOrder(__instance, new[] { localExec.ID }, tPos, tEntId);
                }
            }

            if (!CommandInterceptor.IsInterceptionEnabled || CommandExecutor.IsReplayingCommand || CommandInterceptor.InQueueAutoAdvance)
                return true;

            // Only intercept commands issued on Player team entities! (Never intercept Zombie AI attacks or neutral entities)
            var executor = __0 as DXEntity;
            if (executor == null || !GameBridge.IsPlayerEntity(executor))
                return true;

            // Ignore unit basic auto-attack commands and internal weapon sub-commands triggered during UpdateGameLogic or UpdatePhysics
            if (LockstepClock.IsSimulationThreadActive || GameBridge.IsWeaponSubCommand(__instance))
                return true;

            // Keep Campaign Swarm Outpost category toggles (Army/Structures/Back) strictly local UI state
            // so switching categories does not hijack teammates' HUD panels.
            if (GameBridge.IsLocalUiNavigationCommand(__instance))
                return true;

            bool isSharedMercShop = !TABCoopMod.Sync.FactionOwnershipTracker.CanPlayerControl(CommandInterceptor.LocalPlayerId, executor)
                && GameBridge.TryGetContractMercenaryInfo(__instance, executor, out _, out _, out _, out _)
                && TABCoopMod.Sync.CoopSharedInnStore.CanPlayerAccessMercenaryShop(CommandInterceptor.LocalPlayerId, executor);
            if (!isSharedMercShop && !TABCoopMod.Sync.FactionOwnershipTracker.CanPlayerControl(CommandInterceptor.LocalPlayerId, executor))
                return false;

            // Swallow all per-unit CurrentCommand follow-up executions right after GroupMoveSelected
            // (#=zQp2M56bpPd9jmiNkVA==), regardless of whether the unit's prior command was Travel,
            // Stop, Hold, or Attack (otherwise Attack-Move from idle re-emits Stop in the same tick).
            if (CommandInterceptor.SuppressIndividualMoveExecution)
                return false;

            bool isShift = DXInputState.Current?.IsKeyPressed(DXKeys.Shift, false) ?? false;
            int cmdId = GameBridge.GetCommandId(__instance);
            GameBridge.UnpackCommandTarget(__1, out ulong targetEntityId, out PointF targetPos, out SizeF targetSize, out PointF targetOrigin);
            int curTick = DXGame.Current?.IAIterationInt ?? 0;

            // Build and the free mayor-reward buildings (EntityBonusCreation) are both entity-creation
            // commands; they must be replayed as PlaceBuilding so the peer builds the same structure.
            if (GameBridge.IsBuildOrBonusCommand(__instance, out bool isBonus))
            {
                Type buildingType = GameBridge.GetBuildingTypeFromCommand(__instance);
                if (buildingType != null)
                {
                    if (TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive
                        && !isBonus
                        && TABCoopMod.Sync.WonderCrowdfundManager.TryClassifyEntityType(buildingType, out var fBuildKind)
                        && !TABCoopMod.Sync.WonderCrowdfundManager.CanPlaceBuildVoucher(fBuildKind))
                    {
                        TABCoopMod.UI.MultiFactionPanel.OpenToWonderTab(fBuildKind);
                        return false;
                    }

                    if (!isBonus && !GameBridge.CanExecuteCommandOnEntity(__instance, executor))
                        return false;

                    if (!GameBridge.CanPlaceBuildingAtTarget(buildingType, targetPos, targetSize, targetOrigin, CommandInterceptor.LocalPlayerId))
                        return false;

                    Rectangle footprint = GameBridge.ResolveBuildCellArea(null, targetPos, targetSize, targetOrigin);
                    double nowMs = DXHelper_Environment.Ticks;
                    bool isPausedNow = LockstepClock.PausedBySession || (DXGame.Current != null && DXGame.Current.Paused);
                    GameBridge.PendingResourceCost candidateCost = default;
                    if (!isBonus)
                        GameBridge.TryGetCommandResourceCost(__instance, executor, out candidateCost);

                    bool requireTickProgress = TABCoopMod.Sync.CoopSessionManager.IsSessionActive
                        && TABCoopMod.Sync.CoopSessionManager.IsInSyncedLevel;
                    bool reserved = _pendingLedger.TryReserveBuild(
                        CommandInterceptor.LocalPlayerId,
                        footprint,
                        buildingType.FullName,
                        isBonus,
                        candidateCost,
                        curTick,
                        nowMs,
                        isPausedNow,
                        _canAffordPending,
                        out long newGhostId,
                        out List<long> expiredGhosts,
                        out var pendingSum,
                        requireTickProgress);

                    RemovePendingBuildGhosts(expiredGhosts);
                    if (!reserved)
                    {
                        if (!isBonus && !GameBridge.CanAffordWithPending(candidateCost, pendingSum))
                            ModLogger.Info($"[CommandInterceptor] Rejected local build {buildingType.Name}: insufficient resources after pending pre-deduction (pendingGold={pendingSum.Gold}, newGold={candidateCost.Gold}).");
                        return false;
                    }

                    if (!footprint.IsEmpty && newGhostId > 0)
                        AllyOverlayRenderer.SetPendingBuildGhost(newGhostId, footprint, CommandInterceptor.LocalPlayerId);

                    int bonusBuildSlot = 0;
                    if (isBonus)
                        GameBridge.TryGetEntityBonusInfo(__instance, out bonusBuildSlot, out _, out _, out _);

                    var netBuild = new NetCommand
                    {
                        Type = NetCommandType.PlaceBuilding,
                        PlayerId = CommandInterceptor.LocalPlayerId,
                        TargetSimTick = curTick,
                        IsShiftQueued = isShift,
                        CommandId = cmdId,
                        BuildingTypeName = buildingType.FullName,
                        IsBonusBuilding = isBonus,
                        QueueSlotIndex = (byte)Math.Max(0, Math.Min(255, bonusBuildSlot)),
                        ExecutorEntityIds = new[] { executor.ID },
                        TargetEntityId = targetEntityId,
                        TargetPosition = targetPos,
                        TargetSize = targetSize,
                        TargetOrigin = targetOrigin,
                        BuildingCellArea = footprint
                    };
                    GameBridge.PlayLocalBuildOrOrderFeedback(buildingType, preferCreationSound: true, fallbackExecutor: executor);
                    CommandInterceptor.OnLocalCommandCaptured?.Invoke(netBuild);
                    return false;
                }
            }

            if (TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive
                && TABCoopMod.Sync.WonderCrowdfundManager.TryClassifyTechCommand(__instance, out var fTechKind))
            {
                TABCoopMod.UI.MultiFactionPanel.OpenToWonderTab(fTechKind);
                return false;
            }

            string extraTypeOrSlotTag = string.Empty;
            byte extraSlotIndex = 0;
            bool isBonusUnit = false;
            bool isMercenary = false;
            bool handledEmpireArmy = false;
            Type resolvedOrderEntityType = null;
            if (GameBridge.TryGetContractEmpireInfo(
                __instance,
                out bool isEmpireArmy,
                out int empireSlot,
                out Type empireEntityType,
                out bool empireIsStructure,
                out _,
                out int empirePointsCost))
            {
                if (empireSlot <= 0 || empireEntityType == null || !GameBridge.IsCampaignSwarmDeploymentMode())
                    return false;

                if (!GameBridge.CanExecuteCommandOnEntity(__instance, executor))
                    return false;

                double nowEmpireMs = DXHelper_Environment.Ticks;
                bool isPausedEmpire = LockstepClock.PausedBySession || (DXGame.Current != null && DXGame.Current.Paused);
                bool requireTickEmpire = TABCoopMod.Sync.CoopSessionManager.IsSessionActive
                    && TABCoopMod.Sync.CoopSessionManager.IsInSyncedLevel;
                var empireCost = new GameBridge.PendingResourceCost { EmpirePoints = empirePointsCost };
                byte clampedEmpireSlot = (byte)Math.Max(0, Math.Min(255, empireSlot));

                if (empireIsStructure)
                {
                    if (!GameBridge.CanPlaceBuildingAtTarget(empireEntityType, targetPos, targetSize, targetOrigin, CommandInterceptor.LocalPlayerId))
                        return false;

                    Rectangle empFootprint = GameBridge.ResolveBuildCellArea(null, targetPos, targetSize, targetOrigin);
                    bool reservedEmpDef = _pendingLedger.TryReserveBuild(
                        CommandInterceptor.LocalPlayerId,
                        empFootprint,
                        empireEntityType.FullName,
                        isBonus: false,
                        empireCost,
                        curTick,
                        nowEmpireMs,
                        isPausedEmpire,
                        _canAffordPending,
                        out long newEmpGhostId,
                        out List<long> expiredEmpGhosts,
                        out var pendingEmpSum,
                        requireTickEmpire);

                    RemovePendingBuildGhosts(expiredEmpGhosts);
                    if (!reservedEmpDef)
                    {
                        if (!GameBridge.CanAffordWithPending(empireCost, pendingEmpSum))
                            ModLogger.Info($"[CommandInterceptor] Rejected local ContractEmpireDefense {empireEntityType.Name}: insufficient EmpirePoints (pending={pendingEmpSum.EmpirePoints}, new={empireCost.EmpirePoints}).");
                        return false;
                    }

                    if (!empFootprint.IsEmpty && newEmpGhostId > 0)
                        AllyOverlayRenderer.SetPendingBuildGhost(newEmpGhostId, empFootprint, CommandInterceptor.LocalPlayerId);

                    var netEmpireDef = new NetCommand
                    {
                        Type = NetCommandType.ExecuteCommand,
                        PlayerId = CommandInterceptor.LocalPlayerId,
                        TargetSimTick = curTick,
                        IsShiftQueued = isShift,
                        CommandId = cmdId,
                        BuildingTypeName = $"ZX.Commands.ContractEmpireDefense|{empireEntityType.FullName}",
                        QueueSlotIndex = clampedEmpireSlot,
                        ExecutorEntityIds = new[] { executor.ID },
                        TargetEntityId = targetEntityId,
                        TargetPosition = targetPos,
                        TargetSize = targetSize,
                        TargetOrigin = targetOrigin,
                        BuildingCellArea = empFootprint
                    };
                    GameBridge.PlayLocalBuildOrOrderFeedback(empireEntityType, preferCreationSound: true, fallbackExecutor: executor);
                    CommandInterceptor.OnLocalCommandCaptured?.Invoke(netEmpireDef);
                    return false;
                }

                if (!GameBridge.CanPlaceEntityAtCenterTarget(empireEntityType, targetPos, targetOrigin))
                    return false;

                bool reservedEmpArmy = _pendingLedger.TryReserveOrder(
                    CommandInterceptor.LocalPlayerId,
                    executor.ID,
                    cmdId,
                    clampedEmpireSlot,
                    PendingOrderUniqueKind.None,
                    empireCost,
                    curTick,
                    nowEmpireMs,
                    isPausedEmpire,
                    _canAffordPending,
                    out List<long> expiredEmpOrderGhosts,
                    out var pendingEmpOrderBefore,
                    out string empRejectReason,
                    requireTickEmpire);

                RemovePendingBuildGhosts(expiredEmpOrderGhosts);
                if (!reservedEmpArmy)
                {
                    ModLogger.Info($"[CommandInterceptor] Rejected local ContractEmpireArmy {empireEntityType.Name}: {empRejectReason} (pending={pendingEmpOrderBefore.EmpirePoints}, new={empireCost.EmpirePoints}).");
                    return false;
                }

                extraTypeOrSlotTag = $"ZX.Commands.ContractEmpireArmy|{empireEntityType.FullName}";
                extraSlotIndex = clampedEmpireSlot;
                handledEmpireArmy = true;
                resolvedOrderEntityType = empireEntityType;
            }
            else if (GameBridge.TryGetEntityBonusInfo(__instance, out int bonusUnitSlot, out Type bonusEntityType, out bool bonusIsStructure, out _)
                && !bonusIsStructure)
            {
                // Empty bonus slot (already claimed/exhausted) — ignore safely.
                if (bonusEntityType == null)
                    return false;
                extraTypeOrSlotTag = bonusEntityType.FullName;
                extraSlotIndex = (byte)Math.Max(0, Math.Min(255, bonusUnitSlot));
                isBonusUnit = true;
                resolvedOrderEntityType = bonusEntityType;
            }
            else if (GameBridge.TryGetExtractSlotInfo(__instance, out int extractSlot))
            {
                extraTypeOrSlotTag = "ZX.Commands.ExtractFromUnitHolderSlot";
                extraSlotIndex = (byte)Math.Max(0, Math.Min(255, extractSlot));
            }
            else if (GameBridge.TryGetContractMercenaryInfo(__instance, executor, out int mercSlot, out Type mercEntityType, out _, out int innMercCount))
            {
                // Empty, uninitialized (NSlot<=0), or stale mercenary slot — ignore safely with diagnostics.
                if (mercSlot <= 0 || mercEntityType == null)
                {
                    ModLogger.Info($"[CommandInterceptor] Ignored ContractMercenary slot={mercSlot} on {executor.ID}: innMercCount={innMercCount}, entityType={mercEntityType?.Name ?? "null"}.");
                    return false;
                }
                extraTypeOrSlotTag = $"ZX.Commands.ContractMercenary|{mercEntityType.FullName}";
                extraSlotIndex = (byte)Math.Max(0, Math.Min(255, mercSlot));
                isMercenary = true;
                resolvedOrderEntityType = mercEntityType;
            }
            else if (GameBridge.IsCustomCommand(__instance))
            {
                if (TABCoopMod.Sync.OneSixTwoZeroZeroManager.IsActive && GameBridge.Is16200TechShopCommand(__instance))
                {
                    TABCoopMod.Sync.OneSixTwoZeroZeroManager.BeginLocalTechShopBrowsing(__instance, executor);
                    return false;
                }
                extraTypeOrSlotTag = "ZX.Commands.ZXCustomCommand";
                TABCoopMod.Sync.CustomLevelRuntimeManager.SetInvokerPidInScriptVariables(CommandInterceptor.LocalPlayerId);
            }
            else if (GameBridge.IsHeroBurstSkillCommand(__instance))
            {
                extraTypeOrSlotTag = "16200Core.HeroBurstSkillCommand";
            }

            if (GameBridge.IsRepairCommand(__instance) && TABCoopMod.Sync.CoopSessionManager.IsSessionActive && TABCoopMod.Sync.CoopSessionManager.IsInSyncedLevel)
            {
                double nowRepairMs = DXHelper_Environment.Ticks;
                bool pausedRepair = LockstepClock.PausedBySession || (DXGame.Current != null && DXGame.Current.Paused);
                int debounceTicks = Math.Max(3, TABCoopMod.Sync.CoopSessionManager.InputDelayTicks + 2);
                lock (_pendingRepairsSync)
                {
                    if (_recentLocalRepairsByEntity.Count > 256)
                        _recentLocalRepairsByEntity.Clear();
                    if (_recentLocalRepairsByEntity.TryGetValue(executor.ID, out var prevRep))
                    {
                        bool recentByTick = !pausedRepair && curTick >= prevRep.Tick && (curTick - prevRep.Tick) <= debounceTicks;
                        bool recentByWall = nowRepairMs >= prevRep.TimestampMs && (nowRepairMs - prevRep.TimestampMs) <= (pausedRepair ? 250.0 : debounceTicks * 36.0);
                        if (recentByTick || recentByWall)
                            return false;
                    }
                    _recentLocalRepairsByEntity[executor.ID] = (curTick, nowRepairMs);
                }
            }

            if (!isBonusUnit
                && !handledEmpireArmy
                && !GameBridge.IsGroupRoutedCommand(__instance)
                && GameBridge.IsResourceSpendingCommand(__instance, executor))
            {
                if (TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive
                    && TABCoopMod.Sync.FactionContextManager.IsInitialized)
                {
                    TABCoopMod.Sync.FactionContextManager.SyncRestingOwnerIfIdle();
                }

                DXEntity prevMercInn = GameBridge.ActiveContractMercenaryInn;
                if (isMercenary)
                    GameBridge.ActiveContractMercenaryInn = executor;
                try
                {
                    if (!GameBridge.CanExecuteCommandOnEntity(__instance, executor))
                        return false;

                    GameBridge.TryGetCommandResourceCost(__instance, executor, out var candidateOrderCost);
                    PendingOrderUniqueKind uniqueKind = ClassifyPendingOrderUniqueKind(__instance, isMercenary);
                    double nowOrderMs = DXHelper_Environment.Ticks;
                    bool isPausedOrder = LockstepClock.PausedBySession || (DXGame.Current != null && DXGame.Current.Paused);

                    bool requireTickProgressOrder = TABCoopMod.Sync.CoopSessionManager.IsSessionActive
                        && TABCoopMod.Sync.CoopSessionManager.IsInSyncedLevel;
                    bool reservedOrder = _pendingLedger.TryReserveOrder(
                        CommandInterceptor.LocalPlayerId,
                        executor.ID,
                        cmdId,
                        extraSlotIndex,
                        uniqueKind,
                        candidateOrderCost,
                        curTick,
                        nowOrderMs,
                        isPausedOrder,
                        _canAffordPending,
                        out List<long> expiredOrderGhosts,
                        out var pendingOrderBefore,
                        out string rejectReason,
                        requireTickProgressOrder);

                    RemovePendingBuildGhosts(expiredOrderGhosts);
                    if (!reservedOrder)
                    {
                        ModLogger.Info($"[CommandInterceptor] Rejected local {__instance.GetType().Name} on {executor.ID}: {rejectReason} (pendingGold={pendingOrderBefore.Gold}, newGold={candidateOrderCost.Gold}).");
                        return false;
                    }
                }
                finally
                {
                    GameBridge.ActiveContractMercenaryInn = prevMercInn;
                }
            }

            var netCmd = new NetCommand
            {
                Type = NetCommandType.ExecuteCommand,
                PlayerId = CommandInterceptor.LocalPlayerId,
                TargetSimTick = curTick,
                IsShiftQueued = isShift,
                CommandId = cmdId,
                BuildingTypeName = extraTypeOrSlotTag,
                QueueSlotIndex = extraSlotIndex,
                ExecutorEntityIds = new[] { executor.ID },
                TargetEntityId = targetEntityId,
                TargetPosition = targetPos,
                TargetSize = targetSize,
                TargetOrigin = targetOrigin
            };

            if (targetPos != PointF.Empty && !handledEmpireArmy)
                GameBridge.ShowGroundIndicatorForCommand(__instance, targetPos, targetEntityId != 0UL ? 0.6f : 1f);

            Type orderEntityType = resolvedOrderEntityType ?? GameBridge.GetBuildingTypeFromCommand(__instance);
            if (orderEntityType != null)
                GameBridge.PlayLocalBuildOrOrderFeedback(orderEntityType, preferCreationSound: isBonusUnit || isMercenary || handledEmpireArmy, fallbackExecutor: executor);
            else
                GameBridge.PlayUnitCommandVoice(executor, GameBridge.IsAttackCommand(__instance));

            Patch_LevelSys_OnSceneRightClick.NoteCapturedExecutor(executor.ID);
            CommandInterceptor.OnLocalCommandCaptured?.Invoke(netCmd);
            return false;
        }
    }

    // Isolate CBehaviour local ResetMemNodes/ResetState calls during mouse clicks so UI click
    // handlers do not mutate unit AI ahead of the synchronized lockstep turn.
    [HarmonyPatch]
    public static class Patch_CBehaviour_IsolateLocalReset
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            Type tCBehav = GameBridge.GameAssembly?.GetType("ZX.Components.CBehaviour");
            if (tCBehav == null) yield break;

            var mResetMem = AccessTools.Method(tCBehav, ObfuscatedSymbols.Method_CBehaviour_SetPerformResetMem, new[] { typeof(bool) });
            if (mResetMem != null) yield return mResetMem;

            var mResetState = AccessTools.Method(tCBehav, ObfuscatedSymbols.Method_CBehaviour_SetPerformFullReset, new[] { typeof(bool) });
            if (mResetState != null) yield return mResetState;
        }

        [HarmonyPrefix]
        public static bool Prefix(bool __0)
        {
            if (__0
                && CommandInterceptor.IsInterceptionEnabled
                && !CommandExecutor.IsReplayingCommand
                && !LockstepClock.IsSimulationThreadActive)
            {
                return false;
            }
            return true;
        }
    }

    // Intercept right-clicks on world entities in OnSceneRightClick to fix vanilla's zXEntity3
    // single-unit capture bug on enemy focus-fire and prevent premature local CCommandable mutation.
    [HarmonyPatch]
    public static class Patch_LevelSys_OnSceneRightClick
    {
        public static MethodBase TargetMethod() =>
            AccessTools.Method(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_OnSceneRightClick);

        [HarmonyPrefix]
        public static bool Prefix(out List<GameBridge.CommandableSnapshot> __state)
        {
            __state = null;
            Testing.ControlServer.NotifySceneRightClick();
            if (TABCoopMod.Sync.CoopSessionManager.IsGameplayInputLocked)
                return false;

            // Alt + Right-Click quick defense sector placement for the currently selected Semi-Auto Tactical Adjutant squad
            if (!CommandExecutor.IsReplayingCommand
                && !LockstepClock.IsSimulationThreadActive
                && AI.TacticalAdjutantManager.IsAvailableInCurrentLevel())
            {
                if (AI.TacticalAdjutantManager.PickingSectorSquadId != 0)
                {
                    AI.TacticalAdjutantManager.PickingSectorSquadId = 0;
                    return false;
                }

                var input = DXInputState.Current;
                if (input != null && input.IsKeyPressed(DXKeys.Menu))
                {
                    var selSq = AI.TacticalAdjutantManager.GetSquadById(AI.TacticalAdjutantManager.SelectedSquadId);
                    if (selSq != null
                        && selSq.Mode == AI.AdjutantSquadMode.SemiAuto
                        && GameBridge.TryGetMouseWorldPosition(out PointF mwPos, out _)
                        && mwPos != PointF.Empty)
                    {
                        float r = selSq.HasCustomSector ? selSq.SectorRadius : AI.TacticalAdjutantManager.DefaultSectorRadius;
                        AI.TacticalAdjutantManager.AssignSquadSector(selSq.Id, mwPos, r);
                        return false;
                    }
                }
            }

            if (!CommandInterceptor.IsInterceptionEnabled || CommandExecutor.IsReplayingCommand || LockstepClock.IsSimulationThreadActive)
                return true;

            if (GameBridge.GetPendingCommandOnLevelSys() != null)
                return true;

            DXEntity mouseEntity = GameBridge.GetMouseEntityOnLevelSys();
            if (mouseEntity == null || mouseEntity.Disposed)
                return true;

            ulong[] unitIds = GameBridge.GetSelectedPlayerEntityIds();
            if (unitIds == null || unitIds.Length == 0)
                return true;

            DXEntity leadUnit = DXGame.Current?.GetEntityByID(unitIds[0]);
            if (leadUnit != null && GameBridge.IsEnemyOrAttackableCapsule(mouseEntity, leadUnit))
            {
                object attackCmd = GameBridge.GetAttackCommandObject();
                if (attackCmd != null)
                {
                    GameBridge.ShowGroundIndicatorForCommand(attackCmd, mouseEntity.Position, 0.6f);
                    GameBridge.PlayUnitCommandVoice(leadUnit, isAttack: true);
                    var netCmd = new NetCommand
                    {
                        Type = NetCommandType.ExecuteCommand,
                        PlayerId = CommandInterceptor.LocalPlayerId,
                        TargetSimTick = DXGame.Current?.IAIterationInt ?? 0,
                        IsShiftQueued = DXInputState.Current?.IsKeyPressed(DXKeys.Shift, false) ?? false,
                        CommandId = GameBridge.GetCommandId(attackCmd),
                        ExecutorEntityIds = unitIds,
                        TargetEntityId = mouseEntity.ID,
                        TargetPosition = mouseEntity.Position
                    };
                    CommandInterceptor.OnLocalCommandCaptured?.Invoke(netCmd);
                    return false;
                }
            }

            // Friendly CUnitsHolder / CInteractiveObject / PickableItem: let vanilla resolve the exact
            // per-unit command through Patch_ZXCommand_Execute, then restore local CCommandable state.
            BeginPickableRightClickTrack(mouseEntity);
            __state = GameBridge.SnapshotSelectedCommandables();
            return true;
        }

        [ThreadStatic] private static DXEntity _pendingPickableRightClick;
        [ThreadStatic] private static HashSet<ulong> _capturedRightClickExecutors;

        internal static void NoteCapturedExecutor(ulong executorId)
        {
            if (_pendingPickableRightClick == null || executorId == 0UL)
                return;
            if (_capturedRightClickExecutors == null)
                _capturedRightClickExecutors = new HashSet<ulong>();
            _capturedRightClickExecutors.Add(executorId);
        }

        private static void BeginPickableRightClickTrack(DXEntity mouseEntity)
        {
            _pendingPickableRightClick = GameBridge.IsPickableItemEntity(mouseEntity) ? mouseEntity : null;
            _capturedRightClickExecutors?.Clear();
        }

        private static void DispatchInRangePickableRightClickIfNeeded(List<GameBridge.CommandableSnapshot> snaps)
        {
            DXEntity pickable = _pendingPickableRightClick;
            if (pickable == null || pickable.Disposed || snaps == null || snaps.Count == 0)
                return;
            if (!CommandInterceptor.IsInterceptionEnabled || CommandExecutor.IsReplayingCommand || LockstepClock.IsSimulationThreadActive)
                return;

            // Vanilla's PickableItem right-click handler skips Travel.#=zfmgzkuw= for units already within
            // 0.8f (leaving only a 0.6f..0.8f gap vs PickableItem.OnUpdate's 0.6f contact radius and setting
            // CCommandable.Target.Entity directly without invoking Execute). Emit a synced Travel order for
            // those skipped units so Finalizer can safely restore local state without losing the pickup.
            List<ulong> inRangeIds = null;
            for (int i = 0; i < snaps.Count; i++)
            {
                var s = snaps[i];
                if (s.EntityId == 0UL || (_capturedRightClickExecutors != null && _capturedRightClickExecutors.Contains(s.EntityId)))
                    continue;
                if (GameBridge.GetCommandableTargetEntityId(s.Commandable) != pickable.ID)
                    continue;
                DXEntity unitEnt = DXGame.Current?.GetEntityByID(s.EntityId);
                if (unitEnt == null || unitEnt.Disposed || !TABCoopMod.Sync.FactionOwnershipTracker.CanPlayerControl(CommandInterceptor.LocalPlayerId, unitEnt))
                    continue;
                if (inRangeIds == null)
                    inRangeIds = new List<ulong>();
                inRangeIds.Add(s.EntityId);
            }

            if (inRangeIds == null || inRangeIds.Count == 0)
                return;

            int travelCmdId = GameBridge.GetTravelCommandId();
            if (travelCmdId == 0)
                return;

            int curTick = DXGame.Current?.IAIterationInt ?? 0;
            PointF pickPos = pickable.Position;
            var netCmd = new NetCommand
            {
                Type = NetCommandType.ExecuteCommand,
                PlayerId = CommandInterceptor.LocalPlayerId,
                TargetSimTick = curTick,
                IsShiftQueued = DXInputState.Current?.IsKeyPressed(DXKeys.Shift, false) ?? false,
                CommandId = travelCmdId,
                ExecutorEntityIds = inRangeIds.ToArray(),
                TargetEntityId = pickable.ID,
                TargetPosition = pickPos
            };
            DXEntity voiceUnit = DXGame.Current?.GetEntityByID(inRangeIds[0]);
            if (voiceUnit != null)
                GameBridge.PlayUnitCommandVoice(voiceUnit, isAttack: false);
            ModLogger.Info($"[CommandInterceptor] PickableRightClick fallback emitted Travel for {inRangeIds.Count} in-range unit(s) -> Pickable {pickable.ID} at ({pickPos.X:F2},{pickPos.Y:F2})");
            CommandInterceptor.OnLocalCommandCaptured?.Invoke(netCmd);
        }

        [HarmonyFinalizer]
        public static void Finalizer(List<GameBridge.CommandableSnapshot> __state, Exception __exception)
        {
            try
            {
                if (__exception == null && __state != null)
                    DispatchInRangePickableRightClickIfNeeded(__state);
            }
            finally
            {
                _pendingPickableRightClick = null;
                _capturedRightClickExecutors?.Clear();
                if (__state != null)
                    GameBridge.RestoreSelectedCommandables(__state);
            }
        }
    }

    // Reset SuppressIndividualMoveExecution at the end of right-click / left-click command dispatch.
    // NOTE: OMiniMap.OnMouseRightDown is deliberately NOT patched here — its Eazfuscator-generated
    // exception blocks make MonoMod's IL rewriter throw "异常块的错误代码生成" at PatchAll time,
    // which aborts the entire mod initialization. Minimap right-click is instead handled by
    // GameBridge-level reset on the next frame (see SessionLifecyclePatches).
    [HarmonyPatch]
    public static class Patch_LevelSys_ResetMoveSuppression
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            var onRightClick = AccessTools.Method(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_OnSceneRightClick);
            if (onRightClick != null) yield return onRightClick;

            var onExecPending = AccessTools.Method(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_ExecutePendingCmd);
            if (onExecPending != null) yield return onExecPending;
        }

        [HarmonyFinalizer]
        public static void Finalizer()
        {
            CommandInterceptor.SuppressIndividualMoveExecution = false;
        }
    }

    // Reset per-frame command guards at the very start of every render frame.
    // Some input paths cannot be patched (OMiniMap.OnMouseRightDown throws in MonoMod), so the
    // suppression flag set by GroupMove can otherwise leak into later frames and eat real orders.
    [HarmonyPatch(typeof(DXGame), "StartFrame")]
    public static class Patch_ResetCommandGuardsOnStartFrame
    {
        [HarmonyPrefix]
        public static void Prefix()
        {
            CommandInterceptor.SuppressIndividualMoveExecution = false;
            CommandInterceptor.InQueueAutoAdvance = false;
            Patch_ZXCommand_Execute.PruneExpiredPendingBuilds();
            if (CommandExecutor.ConsumePendingCommandPanelRefresh()
                && GameBridge.GetPendingCommandOnLevelSys() == null)
            {
                GameBridge.RefreshCommandPanel();
            }
        }
    }

    // 4. Intercept Cancel Current Order (CCommandable.#=zWGiN6nrTv8Dp)
    [HarmonyPatch]
    public static class Patch_CCommandable_CancelCurrent
    {
        public static MethodBase TargetMethod() =>
            AccessTools.Method(GameBridge.TypeCCommandable, ObfuscatedSymbols.Method_CCommandable_CancelCurrent);

        [HarmonyPrefix]
        public static bool Prefix(DXComponent __instance)
        {
            if (TABCoopMod.Sync.CoopSessionManager.IsGameplayInputLocked)
                return false;
            if (!CommandInterceptor.IsInterceptionEnabled || CommandExecutor.IsReplayingCommand || LockstepClock.IsSimulationThreadActive)
                return true;

            var ent = __instance?.Entity;
            if (ent == null || !GameBridge.IsPlayerEntity(ent))
                return true;
            if (!TABCoopMod.Sync.FactionOwnershipTracker.CanPlayerControl(CommandInterceptor.LocalPlayerId, ent))
                return false;

            var netCmd = new NetCommand
            {
                Type = NetCommandType.CancelCurrentOrder,
                PlayerId = CommandInterceptor.LocalPlayerId,
                TargetSimTick = DXGame.Current?.IAIterationInt ?? 0,
                ExecutorEntityIds = new[] { ent.ID }
            };
            GameBridge.PlayLocalBuildOrOrderFeedback(null, preferCreationSound: false, fallbackExecutor: ent);
            CommandInterceptor.OnLocalCommandCaptured?.Invoke(netCmd);
            return false;
        }
    }

    // 5. Intercept Cancel Production Queue Slot (CCommandable.#=z8g7GC7xLrr8j)
    [HarmonyPatch]
    public static class Patch_CCommandable_CancelQueueSlot
    {
        public static MethodBase TargetMethod() =>
            AccessTools.Method(GameBridge.TypeCCommandable, ObfuscatedSymbols.Method_CCommandable_CancelQueueAt, new[] { typeof(int) });

        [HarmonyPrefix]
        public static bool Prefix(DXComponent __instance, int __0)
        {
            if (TABCoopMod.Sync.CoopSessionManager.IsGameplayInputLocked)
                return false;
            if (!CommandInterceptor.IsInterceptionEnabled || CommandExecutor.IsReplayingCommand || LockstepClock.IsSimulationThreadActive)
                return true;

            var ent = __instance?.Entity;
            if (ent == null || !GameBridge.IsPlayerEntity(ent))
                return true;
            if (!TABCoopMod.Sync.FactionOwnershipTracker.CanPlayerControl(CommandInterceptor.LocalPlayerId, ent))
                return false;
            if (__0 < 0 || __0 > 255)
                return false;

            var netCmd = new NetCommand
            {
                Type = NetCommandType.CancelQueuedOrder,
                PlayerId = CommandInterceptor.LocalPlayerId,
                TargetSimTick = DXGame.Current?.IAIterationInt ?? 0,
                ExecutorEntityIds = new[] { ent.ID },
                QueueSlotIndex = (byte)__0
            };
            GameBridge.PlayLocalBuildOrOrderFeedback(null, preferCreationSound: false, fallbackExecutor: ent);
            CommandInterceptor.OnLocalCommandCaptured?.Invoke(netCmd);
            return false;
        }
    }

    // 6. Suppress duplicate unit command voice playback during lockstep replay since the local
    // player already receives an immediate 0ms voice confirmation when issuing the order.
    [HarmonyPatch]
    public static class Patch_Audio_SuppressReplayUnitVoice
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            Type audioType = GameBridge.TypeZXSystemAudio ?? AccessTools.TypeByName(ObfuscatedSymbols.Type_ZXSystemAudio);
            if (audioType == null) yield break;

            foreach (var m in AccessTools.GetDeclaredMethods(audioType))
            {
                if (m == null || m.IsAbstract) continue;
                if (string.Equals(m.Name, ObfuscatedSymbols.Method_Audio_PickWeightedVoice, StringComparison.Ordinal)
                    || string.Equals(m.Name, ObfuscatedSymbols.Method_Audio_PlayUnique, StringComparison.Ordinal))
                {
                    yield return m;
                }
            }
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        public static bool Prefix(MethodBase __originalMethod, object[] __args, ref int __result)
        {
            string mName = __originalMethod?.Name;

            if (FactionSpawnContext.ActiveDyingLifeEntity != null)
            {
                int curSimTick = DXGame.Current?.IAIterationInt ?? -2;
                if (FactionSpawnContext.ActiveDyingLifeSimTick != curSimTick)
                {
                    FactionSpawnContext.ActiveDyingLifeEntity = null;
                }
                else if (string.Equals(mName, ObfuscatedSymbols.Method_Audio_PlayUnique, StringComparison.Ordinal)
                    && __args != null && __args.Length >= 2
                    && __args[0] is ZXSoundCategory dCat && dCat == ZXSoundCategory.UnitVoices
                    && __args[1] is ZXUniqueSoundType uType && uType == ZXUniqueSoundType.EntityVoice)
                {
                    DXEntity dyingEnt = FactionSpawnContext.ActiveDyingLifeEntity;
                    FactionSpawnContext.ActiveDyingLifeEntity = null;
                    if (LocalPreferencesStore.ShouldMuteAllyEntity(dyingEnt, keepCommandCenter: false))
                    {
                        LocalPreferencesStore.RecordSuppressedDeathVoice();
                        __result = 0;
                        return false;
                    }
                }
            }

            if (!CommandExecutor.IsReplayingCommand)
                return true;

            if (string.Equals(mName, ObfuscatedSymbols.Method_Audio_PickWeightedVoice, StringComparison.Ordinal))
            {
                __result = 0;
                return false;
            }

            if (string.Equals(mName, ObfuscatedSymbols.Method_Audio_PlayUnique, StringComparison.Ordinal)
                && __args != null && __args.Length >= 1 && __args[0] is ZXSoundCategory cat
                && cat == ZXSoundCategory.UnitVoices)
            {
                __result = 0;
                return false;
            }

            return true;
        }
    }

    // 7. Suppress duplicate local Effects SFX when replaying our own 0ms-predicted build/order command.
    [HarmonyPatch]
    public static class Patch_Audio_SuppressReplayLocalBuildSfx
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            Type audioType = GameBridge.TypeZXSystemAudio ?? AccessTools.TypeByName(ObfuscatedSymbols.Type_ZXSystemAudio);
            if (audioType == null) yield break;

            var mList = AccessTools.Method(audioType, ObfuscatedSymbols.Method_Audio_Play2DSound, new[] { typeof(ZXSoundCategory), typeof(List<string>) });
            if (mList != null) yield return mList;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        public static bool Prefix(object[] __args)
        {
            if (FactionSpawnContext.SuppressAllyCreationVoice
                && __args != null && __args.Length >= 1
                && __args[0] is ZXSoundCategory uCat && uCat == ZXSoundCategory.UnitVoices)
            {
                return false;
            }

            if (!CommandExecutor.IsReplayingLocalBuild)
                return true;

            if (__args != null && __args.Length >= 1 && __args[0] is ZXSoundCategory cat
                && (cat == ZXSoundCategory.Effects || cat == ZXSoundCategory.UnitVoices))
            {
                return false;
            }
            return true;
        }
    }
}
