using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Localization;
using TABCoopMod.Patches;

namespace TABCoopMod.Commands
{
    public enum NetCommandType : byte
    {
        None = 0,
        ExecuteCommand = 1,      // Generic ZXCommand.#=zfmgzkuw= (Attack, Train, Tech, Destroy, Repair, Market, RallyPoint, etc.)
        GroupMoveOrPatrol = 2,   // Group distributed move/patrol/grenade (#=zgn6bDkSd9MGS3$WvAQ==)
        PlaceBuilding = 3,       // Building placement (Build.#=zBTwSMLo=)
        CancelCurrentOrder = 4,  // Cancel active command/construction (CCommandable.#=zWGiN6nrTv8Dp)
        CancelQueuedOrder = 5,   // Cancel production queue slot (CCommandable.#=z8g7GC7xLrr8j)
        SetPaused = 6,           // Pause / Resume toggle
        SetGameSpeed = 7,        // GameSpeed multiplier change
        MayorVoteOrSelect = 8,   // Mayor selection (0 = left male, 1 = right female)
        TransferResource = 9,    // Market-unlocked ally resource transfer (20% fee, 0% with CoopMayor_ZeroTransferFee)
        WonderContribute = 10,     // Functional Wonder 2-phase crowdfunding contribution
        WonderWithdraw = 11,       // Functional Wonder 2-phase crowdfunding withdrawal (while funding phase open)
        TestTriggerFinalSwarm = 12,// Test-harness synced FinalSwarm wave trigger for multiplayer benchmarks
        TestForcePlaceBuilding = 13,// Test-harness synced instant building placement bypassing tech/upkeep gates
        PickupItem = 14,              // Idempotent lockstep PickableItem consumption across peers
        SyncEntityIdCounter = 15,     // Lockstep forward-alignment of _syncedEntityIdCounter across all peers
        SyncPhysicsIterations = 16,   // Host-authoritative lockstep cpSpace->iterations tier sync (10/7/6)
        SyncCommandCenterState = 17,  // Host-authoritative CommandCenter infection/destruction/repair state sync
        ScheduledWorldSpawn = 18,     // Host-scheduled planned-tick deterministic world spawn (nests, holes, infected buildings)
        ScheduledBossIntent = 19,     // Host-scheduled planned-tick Boss wake/retarget/melee-engage alignment
        TestSpawnUnits = 20,          // Test-harness synced batch unit spawn on walkable cells
        StartSwarmWave = 21,          // Campaign Swarm deployment complete -> start wave & unpause deterministically
        CustomEventChoice = 22,       // Custom level modal choice/confirm (AskForOption, ShowWindow, GiveResources, etc.)
        CustomTechShopPurchase = 23   // 16200 Tech Shop deterministic purchase choice path replay
    }

    /// <summary>
    /// Serializable deterministic player command payload.
    /// Carries explicit ExecutorEntityIds so replay NEVER touches or depends on local CSelectable!
    /// </summary>
    public sealed class NetCommand
    {
        public NetCommandType Type { get; set; }
        public byte PlayerId { get; set; } = 1;
        public int TargetSimTick { get; set; }
        public bool IsShiftQueued { get; set; }

        // Command & Entity Identifiers
        public int CommandId { get; set; }
        public string BuildingTypeName { get; set; } = string.Empty;
        public ulong[] ExecutorEntityIds { get; set; } = Array.Empty<ulong>();

        // ZXCommandTarget Payload
        public ulong TargetEntityId { get; set; }
        public PointF TargetPosition { get; set; }
        public SizeF TargetSize { get; set; }
        public PointF TargetOrigin { get; set; }

        // Building / Queue / State Extras
        public Rectangle BuildingCellArea { get; set; }
        public bool IsBonusBuilding { get; set; }
        public bool InstantBuild { get; set; }
        public byte QueueSlotIndex { get; set; }
        public bool TargetPausedState { get; set; }
        public float GameSpeed { get; set; } = 1f;
        public string MayorId { get; set; } = string.Empty;
        public byte MayorOptionIndex { get; set; }
        public bool IsMayorFinalDecision { get; set; }
        public uint TraceId { get; set; }

        public static bool UseCompactWireFormat { get; set; } = true;

        public void WriteTo(BinaryWriter w)
        {
            if (!UseCompactWireFormat)
            {
                WriteLegacy(w);
                return;
            }

            w.Write((byte)(0x80 | ((byte)Type & 0x7F)));
            w.Write(PlayerId);
            WriteZigZagVarInt32(w, TargetSimTick);

            uint mask = 0;
            if (IsShiftQueued) mask |= 1u << 0;
            if (CommandId != 0) mask |= 1u << 1;
            if (!string.IsNullOrEmpty(BuildingTypeName)) mask |= 1u << 2;
            int idCount = ExecutorEntityIds != null ? ExecutorEntityIds.Length : 0;
            if (idCount > 0) mask |= 1u << 3;
            if (TargetEntityId != 0UL) mask |= 1u << 4;
            if (TargetPosition.X != 0f || TargetPosition.Y != 0f) mask |= 1u << 5;
            if (TargetSize.Width != 0f || TargetSize.Height != 0f) mask |= 1u << 6;
            if (TargetOrigin.X != 0f || TargetOrigin.Y != 0f) mask |= 1u << 7;
            if (BuildingCellArea.X != 0 || BuildingCellArea.Y != 0 || BuildingCellArea.Width != 0 || BuildingCellArea.Height != 0) mask |= 1u << 8;
            if (IsBonusBuilding) mask |= 1u << 9;
            if (InstantBuild) mask |= 1u << 10;
            if (QueueSlotIndex != 0) mask |= 1u << 11;
            if (TargetPausedState) mask |= 1u << 12;
            if (IsMayorFinalDecision) mask |= 1u << 13;
            if (MayorOptionIndex != 0) mask |= 1u << 14;
            if (GameSpeed != 1f) mask |= 1u << 15;
            if (!string.IsNullOrEmpty(MayorId)) mask |= 1u << 16;
            if (TraceId != 0u) mask |= 1u << 17;
            WriteVarUInt32(w, mask);

            if ((mask & (1u << 1)) != 0) WriteZigZagVarInt32(w, CommandId);
            if ((mask & (1u << 2)) != 0) w.Write(BuildingTypeName);
            if ((mask & (1u << 3)) != 0)
            {
                WriteVarUInt32(w, (uint)idCount);
                ulong prev = ExecutorEntityIds[0];
                w.Write(prev);
                for (int i = 1; i < idCount; i++)
                {
                    ulong cur = ExecutorEntityIds[i];
                    long delta = unchecked((long)(cur - prev));
                    WriteZigZagVarInt64(w, delta);
                    prev = cur;
                }
            }
            if ((mask & (1u << 4)) != 0) w.Write(TargetEntityId);
            if ((mask & (1u << 5)) != 0) { w.Write(TargetPosition.X); w.Write(TargetPosition.Y); }
            if ((mask & (1u << 6)) != 0) { w.Write(TargetSize.Width); w.Write(TargetSize.Height); }
            if ((mask & (1u << 7)) != 0) { w.Write(TargetOrigin.X); w.Write(TargetOrigin.Y); }
            if ((mask & (1u << 8)) != 0)
            {
                WriteZigZagVarInt32(w, BuildingCellArea.X);
                WriteZigZagVarInt32(w, BuildingCellArea.Y);
                WriteZigZagVarInt32(w, BuildingCellArea.Width);
                WriteZigZagVarInt32(w, BuildingCellArea.Height);
            }
            if ((mask & (1u << 11)) != 0) w.Write(QueueSlotIndex);
            if ((mask & (1u << 14)) != 0) w.Write(MayorOptionIndex);
            if ((mask & (1u << 15)) != 0) w.Write(GameSpeed);
            if ((mask & (1u << 16)) != 0) w.Write(MayorId);
            if ((mask & (1u << 17)) != 0) WriteVarUInt32(w, TraceId);
        }

        private void WriteLegacy(BinaryWriter w)
        {
            w.Write((byte)Type);
            w.Write(PlayerId);
            w.Write(TargetSimTick);
            w.Write(IsShiftQueued);
            w.Write(CommandId);
            w.Write(BuildingTypeName ?? string.Empty);

            ushort count = (ushort)(ExecutorEntityIds?.Length ?? 0);
            w.Write(count);
            for (int i = 0; i < count; i++)
            {
                w.Write(ExecutorEntityIds[i]);
            }

            w.Write(TargetEntityId);
            w.Write(TargetPosition.X);
            w.Write(TargetPosition.Y);
            w.Write(TargetSize.Width);
            w.Write(TargetSize.Height);
            w.Write(TargetOrigin.X);
            w.Write(TargetOrigin.Y);

            w.Write(BuildingCellArea.X);
            w.Write(BuildingCellArea.Y);
            w.Write(BuildingCellArea.Width);
            w.Write(BuildingCellArea.Height);
            w.Write(IsBonusBuilding);
            w.Write(InstantBuild);
            w.Write(QueueSlotIndex);
            w.Write(TargetPausedState);
            w.Write(MayorOptionIndex);
            w.Write(IsMayorFinalDecision);
            w.Write(GameSpeed);
            w.Write(MayorId ?? string.Empty);
            w.Write(TraceId);
        }

        public static NetCommand ReadFrom(BinaryReader r)
        {
            byte first = r.ReadByte();
            if ((first & 0x80) != 0)
                return ReadCompact(r, (NetCommandType)(first & 0x7F));

            var cmd = new NetCommand
            {
                Type = (NetCommandType)first,
                PlayerId = r.ReadByte(),
                TargetSimTick = r.ReadInt32(),
                IsShiftQueued = r.ReadBoolean(),
                CommandId = r.ReadInt32(),
                BuildingTypeName = r.ReadString()
            };

            ushort count = r.ReadUInt16();
            cmd.ExecutorEntityIds = new ulong[count];
            for (int i = 0; i < count; i++)
            {
                cmd.ExecutorEntityIds[i] = r.ReadUInt64();
            }

            cmd.TargetEntityId = r.ReadUInt64();
            cmd.TargetPosition = new PointF(r.ReadSingle(), r.ReadSingle());
            cmd.TargetSize = new SizeF(r.ReadSingle(), r.ReadSingle());
            cmd.TargetOrigin = new PointF(r.ReadSingle(), r.ReadSingle());

            cmd.BuildingCellArea = new Rectangle(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
            cmd.IsBonusBuilding = r.ReadBoolean();
            cmd.InstantBuild = r.ReadBoolean();
            cmd.QueueSlotIndex = r.ReadByte();
            cmd.TargetPausedState = r.ReadBoolean();
            cmd.MayorOptionIndex = r.ReadByte();
            cmd.IsMayorFinalDecision = r.ReadBoolean();
            cmd.GameSpeed = r.ReadSingle();
            cmd.MayorId = r.ReadString();
            if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
                cmd.TraceId = r.ReadUInt32();

            return cmd;
        }

        private static NetCommand ReadCompact(BinaryReader r, NetCommandType type)
        {
            byte pid = r.ReadByte();
            int targetTick = ReadZigZagVarInt32(r);
            uint mask = ReadVarUInt32(r);

            var cmd = new NetCommand
            {
                Type = type,
                PlayerId = pid,
                TargetSimTick = targetTick,
                IsShiftQueued = (mask & (1u << 0)) != 0,
                CommandId = (mask & (1u << 1)) != 0 ? ReadZigZagVarInt32(r) : 0,
                BuildingTypeName = (mask & (1u << 2)) != 0 ? r.ReadString() : string.Empty
            };

            if ((mask & (1u << 3)) != 0)
            {
                uint count = ReadVarUInt32(r);
                cmd.ExecutorEntityIds = new ulong[count];
                if (count > 0)
                {
                    ulong prev = r.ReadUInt64();
                    cmd.ExecutorEntityIds[0] = prev;
                    for (uint i = 1; i < count; i++)
                    {
                        long delta = ReadZigZagVarInt64(r);
                        prev = unchecked(prev + (ulong)delta);
                        cmd.ExecutorEntityIds[i] = prev;
                    }
                }
            }
            if ((mask & (1u << 4)) != 0) cmd.TargetEntityId = r.ReadUInt64();
            if ((mask & (1u << 5)) != 0) cmd.TargetPosition = new PointF(r.ReadSingle(), r.ReadSingle());
            if ((mask & (1u << 6)) != 0) cmd.TargetSize = new SizeF(r.ReadSingle(), r.ReadSingle());
            if ((mask & (1u << 7)) != 0) cmd.TargetOrigin = new PointF(r.ReadSingle(), r.ReadSingle());
            if ((mask & (1u << 8)) != 0)
            {
                cmd.BuildingCellArea = new Rectangle(
                    ReadZigZagVarInt32(r),
                    ReadZigZagVarInt32(r),
                    ReadZigZagVarInt32(r),
                    ReadZigZagVarInt32(r));
            }
            cmd.IsBonusBuilding = (mask & (1u << 9)) != 0;
            cmd.InstantBuild = (mask & (1u << 10)) != 0;
            if ((mask & (1u << 11)) != 0) cmd.QueueSlotIndex = r.ReadByte();
            cmd.TargetPausedState = (mask & (1u << 12)) != 0;
            cmd.IsMayorFinalDecision = (mask & (1u << 13)) != 0;
            if ((mask & (1u << 14)) != 0) cmd.MayorOptionIndex = r.ReadByte();
            if ((mask & (1u << 15)) != 0) cmd.GameSpeed = r.ReadSingle();
            if ((mask & (1u << 16)) != 0) cmd.MayorId = r.ReadString();
            if ((mask & (1u << 17)) != 0) cmd.TraceId = ReadVarUInt32(r);
            return cmd;
        }

        internal static void WriteVarUInt32(BinaryWriter w, uint v)
        {
            while (v >= 0x80u)
            {
                w.Write((byte)((v & 0x7Fu) | 0x80u));
                v >>= 7;
            }
            w.Write((byte)v);
        }

        internal static uint ReadVarUInt32(BinaryReader r)
        {
            uint v = 0;
            int shift = 0;
            while (shift < 35)
            {
                byte b = r.ReadByte();
                v |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
            }
            return v;
        }

        internal static void WriteZigZagVarInt32(BinaryWriter w, int v)
        {
            uint zz = unchecked((uint)((v << 1) ^ (v >> 31)));
            WriteVarUInt32(w, zz);
        }

        internal static int ReadZigZagVarInt32(BinaryReader r)
        {
            uint zz = ReadVarUInt32(r);
            return unchecked((int)((zz >> 1) ^ (uint)-(int)(zz & 1u)));
        }

        internal static void WriteVarUInt64(BinaryWriter w, ulong v)
        {
            while (v >= 0x80UL)
            {
                w.Write((byte)((v & 0x7FUL) | 0x80UL));
                v >>= 7;
            }
            w.Write((byte)v);
        }

        internal static ulong ReadVarUInt64(BinaryReader r)
        {
            ulong v = 0;
            int shift = 0;
            while (shift < 70)
            {
                byte b = r.ReadByte();
                v |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
            }
            return v;
        }

        internal static void WriteZigZagVarInt64(BinaryWriter w, long v)
        {
            ulong zz = unchecked((ulong)((v << 1) ^ (v >> 63)));
            WriteVarUInt64(w, zz);
        }

        internal static long ReadZigZagVarInt64(BinaryReader r)
        {
            ulong zz = ReadVarUInt64(r);
            return unchecked((long)((zz >> 1) ^ (ulong)-(long)(zz & 1UL)));
        }

        public override string ToString()
        {
            return $"[NetCmd P{PlayerId} T={TargetSimTick} {Type} CmdId={CommandId} Entities={ExecutorEntityIds?.Length ?? 0} Pos=({TargetPosition.X:F1},{TargetPosition.Y:F1})]";
        }
    }

    /// <summary>
    /// Executes NetCommands deterministically on the local game state without modifying local player's CSelectable.
    /// </summary>
    public static class CommandExecutor
    {
        /// <summary>
        /// Reentrancy guard: when true, CommandInterceptorPatch lets original game methods run without re-capturing.
        /// </summary>
        [ThreadStatic]
        public static bool IsReplayingCommand;

        /// <summary>
        /// True while replaying a command originally issued by the local player in a live co-op session,
        /// allowing 0ms-predicted build/order SFX to suppress duplicate replay Effects audio.
        /// </summary>
        [ThreadStatic]
        public static bool IsReplayingLocalBuild;

        [ThreadStatic]
        public static byte ActiveCommandPlayerId;

        private static volatile bool _pendingCommandPanelRefresh;

        public static void RequestCommandPanelRefresh()
        {
            _pendingCommandPanelRefresh = true;
        }

        internal static bool ConsumePendingCommandPanelRefresh()
        {
            if (!_pendingCommandPanelRefresh) return false;
            _pendingCommandPanelRefresh = false;
            return true;
        }

        private const double RejectLogCooldownMs = 3000.0;
        private static string _lastRejectKey;
        private static double _lastRejectLogMs = -10000.0;
        private static int _suppressedRejectCount;

        private static void LogRejected(string key, string message)
        {
            if (ModLogger.IsVerbose)
            {
                ModLogger.Info(message);
                return;
            }

            double now = DXHelper_Environment.Ticks;
            if (string.Equals(_lastRejectKey, key, StringComparison.Ordinal)
                && now >= _lastRejectLogMs
                && (now - _lastRejectLogMs) < RejectLogCooldownMs)
            {
                _suppressedRejectCount++;
                return;
            }

            string suffix = _suppressedRejectCount > 0 ? $" (+{_suppressedRejectCount} similar suppressed)" : string.Empty;
            _lastRejectKey = key;
            _lastRejectLogMs = now;
            _suppressedRejectCount = 0;
            ModLogger.Info(message + suffix);
        }

        private static void RecalculateActiveEconomyState()
        {
            if (TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive
                && TABCoopMod.Sync.FactionContextManager.IsInitialized)
            {
                TABCoopMod.Sync.FactionContextManager.RecalculateAllFactions();
            }
            else if (LockstepClock.IsDeterministicModeActive && !LockstepClock.LoadingLevel)
            {
                GameBridge.CallLevelStateRecalculate();
            }
        }

        public static void Execute(NetCommand netCmd)
        {
            if (netCmd == null || netCmd.Type == NetCommandType.None)
                return;

            bool prevReplaying = IsReplayingCommand;
            bool prevLocalBuild = IsReplayingLocalBuild;
            bool prevDet = LockstepClock.InDeterministicContext;
            byte prevPlayerId = ActiveCommandPlayerId;
            bool swappedLevelSysCc = false;
            DXEntity prevLevelSysCc = null;
            bool swappedLevelStateCc = false;
            DXEntity prevLevelStateCc = null;
            Point? prevLevelStateCcCell = null;
            bool pushedRngScope = false;
            bool pushedCmdGuidScope = false;
            object suspendedBuildCursor = GameBridge.SuspendLocalBuildCursorEnergyPreview();
            IsReplayingCommand = true;
            ActiveCommandPlayerId = netCmd.PlayerId;
            IsReplayingLocalBuild = TABCoopMod.Sync.CoopSessionManager.IsSessionActive
                && netCmd.PlayerId == TABCoopMod.Patches.CommandInterceptor.LocalPlayerId
                && (netCmd.Type == NetCommandType.PlaceBuilding
                    || netCmd.Type == NetCommandType.ExecuteCommand
                    || netCmd.Type == NetCommandType.CancelCurrentOrder
                    || netCmd.Type == NetCommandType.CancelQueuedOrder);
            LockstepClock.InDeterministicContext = true;
            if (LockstepClock.IsDeterministicModeActive)
            {
                ulong firstExecId = netCmd.ExecutorEntityIds != null && netCmd.ExecutorEntityIds.Length > 0
                    ? netCmd.ExecutorEntityIds[0]
                    : 0UL;
                ulong cmdScopeId = firstExecId != 0UL
                    ? firstExecId
                    : (0x434D440000000000UL | ((ulong)unchecked((uint)netCmd.CommandId) << 8) | netCmd.PlayerId);
                LockstepClock.PushRngScope(cmdScopeId, LockstepClock.RngDomainTag.CommandReplay);
                pushedRngScope = true;

                if (!LockstepClock.LoadingLevel
                    && (TABCoopMod.Sync.CoopSessionManager.IsInSyncedLevel || TABCoopMod.Testing.DeterministicReplayVerifier.IsRunning)
                    && netCmd.Type != NetCommandType.SyncEntityIdCounter
                    && netCmd.Type != NetCommandType.SyncPhysicsIterations
                    && netCmd.Type != NetCommandType.SyncCommandCenterState
                    && netCmd.Type != NetCommandType.SetPaused
                    && netCmd.Type != NetCommandType.SetGameSpeed)
                {
                    ulong cmdBucket = LockstepClock.FoldCommandGuidBucket(
                        netCmd.TargetSimTick,
                        netCmd.PlayerId,
                        (byte)netCmd.Type,
                        netCmd.CommandId,
                        netCmd.TargetPosition,
                        firstExecId,
                        LockstepClock.CurrentTickCommandOrdinal);
                    LockstepClock.PushSpawnerGuidBucket(cmdBucket);
                    pushedCmdGuidScope = true;
                }
            }

            if (TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive && netCmd.PlayerId > 0)
            {
                var ownerCc = TABCoopMod.Sync.FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(netCmd.PlayerId);
                if (ownerCc != null)
                {
                    prevLevelSysCc = GameBridge.GetLevelSysCurrentCommandCenter();
                    GameBridge.SetLevelSysCurrentCommandCenter(ownerCc);
                    swappedLevelSysCc = true;
                    swappedLevelStateCc = GameBridge.SwapLevelStateCachedCC(ownerCc, out prevLevelStateCc, out prevLevelStateCcCell);
                }
            }

            // Save and normalize all Shift key variants because DXHelper_Keyboard.IsKeyPressed(DXKeys.Shift)
            // falls through to ShiftKey / LShiftKey / RShiftKey when DXKeys.Shift itself is absent.
            var inputKeys = DXInputState.Current?.Keys;
            ShiftModifierSnapshot shiftSnap = ApplyReplayShiftState(inputKeys, netCmd.IsShiftQueued);

            bool swappedContext = false;
            if (netCmd.Type != NetCommandType.CustomEventChoice
                && TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive
                && TABCoopMod.Sync.FactionContextManager.IsInitialized
                && netCmd.PlayerId >= 1 && netCmd.PlayerId <= 3)
            {
                TABCoopMod.Sync.FactionContextManager.PushContext(netCmd.PlayerId);
                swappedContext = true;
            }

            try
            {
                switch (netCmd.Type)
                {
                    case NetCommandType.ExecuteCommand:
                        bool isCustomCmd = string.Equals(netCmd.BuildingTypeName, "ZX.Commands.ZXCustomCommand", StringComparison.Ordinal);
                        if (isCustomCmd)
                        {
                            TABCoopMod.Sync.CustomLevelRuntimeManager.SetInvokerPidInScriptVariables(netCmd.PlayerId);
                            TABCoopMod.Sync.CustomLevelRuntimeManager.EnterExplicitPerPlayerContext();
                        }
                        try
                        {
                            ExecuteSingleOrBatchCommand(netCmd);
                        }
                        finally
                        {
                            if (isCustomCmd)
                                TABCoopMod.Sync.CustomLevelRuntimeManager.ExitExplicitPerPlayerContext();
                        }
                        if (swappedContext) TABCoopMod.Sync.FactionContextManager.RecalculateAllFactions();
                        else RecalculateActiveEconomyState();
                        break;

                    case NetCommandType.GroupMoveOrPatrol:
                        ExecuteGroupMoveCommand(netCmd);
                        break;

                    case NetCommandType.PlaceBuilding:
                        ExecutePlaceBuilding(netCmd);
                        if (swappedContext) TABCoopMod.Sync.FactionContextManager.RecalculateAllFactions();
                        else RecalculateActiveEconomyState();
                        break;

                    case NetCommandType.CancelCurrentOrder:
                        ExecuteCancelCurrentOrder(netCmd);
                        if (swappedContext) TABCoopMod.Sync.FactionContextManager.RecalculateAllFactions();
                        else RecalculateActiveEconomyState();
                        break;

                    case NetCommandType.CancelQueuedOrder:
                        ExecuteCancelQueuedOrder(netCmd);
                        if (swappedContext) TABCoopMod.Sync.FactionContextManager.RecalculateAllFactions();
                        else RecalculateActiveEconomyState();
                        break;

                    case NetCommandType.SetPaused:
                        if (DXGame.Current != null)
                        {
                            TABCoopMod.Sync.PauseSyncController.HandleSetPausedExecuted(netCmd.TargetPausedState);
                            // Drive the fixed-step clock's freeze off this session flag, not the
                            // engine's DXGame.Paused (which the save loader leaves set).
                            TABCoopMod.Determinism.LockstepClock.SetSessionPause(netCmd.TargetPausedState);
                            DXGame.Current.Paused = netCmd.TargetPausedState;
                            if (!TABCoopMod.Sync.PauseSyncController.CountdownActive)
                            {
                                // durationMs=0 avoids stalled fade-in clips while Paused is true.
                                ShowBannerOutsideDet(
                                    netCmd.TargetPausedState ? $"Player {netCmd.PlayerId} Paused Game" : $"Player {netCmd.PlayerId} Resumed Game",
                                    Color.Gold, netCmd.TargetPausedState ? 0 : 1500);
                            }
                        }
                        break;

                    case NetCommandType.StartSwarmWave:
                        TABCoopMod.Sync.CampaignHubSyncManager.HostSwarmStartWaveDispatchPending = false;
                        if (!GameBridge.IsCampaignSwarmDeploymentMode())
                            break;
                        TABCoopMod.Sync.PauseSyncController.HandleSetPausedExecuted(false);
                        TABCoopMod.Determinism.LockstepClock.SetSessionPause(false);
                        GameBridge.SetCampaignSwarmDeploymentCompleted();
                        ShowBannerOutsideDet(Loc.F("cmd.swarm_started", netCmd.PlayerId), Color.Gold, 1800);
                        break;

                    case NetCommandType.SetGameSpeed:
                        if (DXGame.Current != null)
                        {
                            double maxSpeed = (!TABCoopMod.Sync.CoopSessionManager.IsInSyncedLevel && TABCoopMod.Testing.TestHarnessConfig.HeadlessNoRender)
                                ? 60.0
                                : 20.0;
                            DXGame.Current.GameSpeed = Math.Max(0.0, Math.Min(maxSpeed, (double)netCmd.GameSpeed));
                            ShowBannerOutsideDet(Loc.F("cmd.speed_set", netCmd.PlayerId, DXGame.Current.GameSpeed.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)), Color.Gold, 1200);
                        }
                        break;

                    case NetCommandType.MayorVoteOrSelect:
                        TABCoopMod.Patches.MayorSyncPatch.ClearRemoteMayorCommitted();
                        if (!string.IsNullOrEmpty(netCmd.MayorId) && GameBridge.ApplyMayor(netCmd.MayorId))
                        {
                            if (netCmd.MayorId == TABCoopMod.Sync.FactionContextManager.CoopMayorZeroFeeId && TABCoopMod.Sync.FactionContextManager.IsInitialized)
                            {
                                TABCoopMod.Sync.FactionContextManager.ZeroTransferFeeActive = true;
                                GameBridge.SetZeroFeeMayorActive(false);
                            }

                            if (TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive && TABCoopMod.Sync.FactionContextManager.IsInitialized)
                                GameBridge.GrantMayorRewardsToOtherFactions(netCmd.MayorId, netCmd.PlayerId);
                            else if (LockstepClock.IsDeterministicModeActive && !LockstepClock.LoadingLevel)
                                GameBridge.CallLevelStateRecalculate();

                            _pendingCommandPanelRefresh = true;

                            if (!TABCoopMod.Patches.MayorSyncPatch.ConsumeLocalUiSelectedMayor(netCmd.MayorId))
                            {
                                RunOutsideDeterministicContext(() =>
                                    GameBridge.EnqueueMayorSelectedNotification(netCmd.MayorId, netCmd.PlayerId));
                            }

                            ShowBannerOutsideDet(
                                BuildMayorSelectionBannerText(netCmd.MayorId, netCmd.PlayerId),
                                Color.Gold,
                                4000);
                        }
                        break;

                    case NetCommandType.TransferResource:
                        if (TABCoopMod.Sync.FactionContextManager.IsInitialized)
                        {
                            var resKind = (TABCoopMod.Sync.ResourceTransferKind)netCmd.QueueSlotIndex;
                            if (TABCoopMod.Sync.FactionContextManager.ExecuteTransferResource(
                                netCmd.PlayerId, netCmd.MayorOptionIndex, resKind, netCmd.CommandId, out int received))
                            {
                                int feePct = TABCoopMod.Sync.FactionContextManager.ZeroTransferFeeActive ? 0 : 20;
                                ShowBannerOutsideDet(
                                    $"P{netCmd.PlayerId} sent {netCmd.CommandId} {resKind} -> P{netCmd.MayorOptionIndex} (+{received}, fee {feePct}%)",
                                    Color.LightSkyBlue, 2200);
                            }
                        }
                        break;

                    case NetCommandType.WonderContribute:
                        if (TABCoopMod.Sync.WonderCrowdfundManager.IsInitialized)
                        {
                            var wKind = (TABCoopMod.Sync.FunctionalWonderType)netCmd.MayorOptionIndex;
                            var resKind = (TABCoopMod.Sync.ResourceTransferKind)netCmd.QueueSlotIndex;
                            var prevPhase = TABCoopMod.Sync.WonderCrowdfundManager.GetState(wKind)?.Phase;
                            int actual = TABCoopMod.Sync.WonderCrowdfundManager.TryContribute(netCmd.PlayerId, wKind, resKind, netCmd.CommandId);
                            var newPhase = TABCoopMod.Sync.WonderCrowdfundManager.GetState(wKind)?.Phase;
                            if (actual > 0 && prevPhase != newPhase)
                            {
                                string wName = TABCoopMod.Sync.WonderCrowdfundManager.GetDisplayName(wKind);
                                string msg;
                                if (newPhase == TABCoopMod.Sync.WonderPhase.Researching)
                                {
                                    int secs = Math.Max(1, TABCoopMod.Sync.WonderCrowdfundManager.GetResearchDurationTicks() / 30);
                                    msg = $"{wName}: Research funds complete! Researching ({secs}s)...";
                                }
                                else if (newPhase == TABCoopMod.Sync.WonderPhase.BuildFunding)
                                {
                                    msg = $"{wName}: Shared Research Complete! Build crowdfunding open.";
                                }
                                else
                                {
                                    msg = $"{wName}: Build Crowdfunding Complete! Ready to place (0 cost).";
                                }
                                ShowBannerOutsideDet(msg, Color.Gold, 3500);
                            }
                        }
                        break;

                    case NetCommandType.WonderWithdraw:
                        if (TABCoopMod.Sync.WonderCrowdfundManager.IsInitialized)
                        {
                            var wKind = (TABCoopMod.Sync.FunctionalWonderType)netCmd.MayorOptionIndex;
                            var resKind = (TABCoopMod.Sync.ResourceTransferKind)netCmd.QueueSlotIndex;
                            TABCoopMod.Sync.WonderCrowdfundManager.TryWithdraw(netCmd.PlayerId, wKind, resKind, netCmd.CommandId);
                        }
                        break;

                    case NetCommandType.TestTriggerFinalSwarm:
                        GameBridge.TriggerFinalSwarmEvents(out _, out _);
                        break;

                    case NetCommandType.TestForcePlaceBuilding:
                        ExecuteForcePlaceBuilding(netCmd);
                        if (swappedContext) TABCoopMod.Sync.FactionContextManager.RecalculateAllFactions();
                        else RecalculateActiveEconomyState();
                        break;

                    case NetCommandType.PickupItem:
                        ExecutePickupItem(netCmd);
                        if (swappedContext) TABCoopMod.Sync.FactionContextManager.RecalculateAllFactions();
                        else RecalculateActiveEconomyState();
                        break;

                    case NetCommandType.SyncEntityIdCounter:
                        if (netCmd.TargetEntityId > 0UL
                            && (netCmd.TargetEntityId & 0xC000000000000000UL) == 0UL
                            && netCmd.TargetEntityId < 0x3FFFFFFFFFFFFFFFUL - 1024UL
                            && (long)netCmd.TargetEntityId > LockstepClock.CurrentSyncedEntityIdCounter)
                        {
                            long prevIdCounter = LockstepClock.CurrentSyncedEntityIdCounter;
                            LockstepClock.SetSyncedEntityIdCounter((long)netCmd.TargetEntityId);
                            ModLogger.Info($"[LockstepClock] SyncedEntityIdCounter aligned at Tick={netCmd.TargetSimTick}: {prevIdCounter} -> {(long)netCmd.TargetEntityId}");
                        }
                        break;

                    case NetCommandType.SyncPhysicsIterations:
                        AdaptivePhysicsStepPatch.ApplySyncedIterationsFromCommand(netCmd.MayorOptionIndex, netCmd.TargetSimTick);
                        break;

                    case NetCommandType.SyncCommandCenterState:
                        TABCoopMod.Sync.FactionOwnershipTracker.ApplySyncedCommandCenterState(netCmd.TargetEntityId, netCmd.MayorOptionIndex, netCmd.CommandId);
                        break;

                    case NetCommandType.ScheduledWorldSpawn:
                        TABCoopMod.Patches.WorldSpawnScheduler.ExecuteScheduledWorldSpawn(netCmd);
                        break;

                    case NetCommandType.ScheduledBossIntent:
                        TABCoopMod.Patches.WorldSpawnScheduler.ExecuteScheduledBossIntent(netCmd);
                        break;

                    case NetCommandType.TestSpawnUnits:
                        GameBridge.SpawnUnitsDeterministic(
                            netCmd.BuildingTypeName,
                            netCmd.CommandId,
                            netCmd.TargetPosition.X,
                            netCmd.TargetPosition.Y,
                            (int)netCmd.TargetSize.Width,
                            (int)netCmd.TargetSize.Height,
                            netCmd.PlayerId);
                        break;

                    case NetCommandType.CustomEventChoice:
                        TABCoopMod.Sync.CustomLevelRuntimeManager.ApplySyncedChoiceCommand(netCmd);
                        break;

                    case NetCommandType.CustomTechShopPurchase:
                        TABCoopMod.Sync.OneSixTwoZeroZeroManager.ExecuteSyncedTechShopPurchase(netCmd);
                        if (swappedContext) TABCoopMod.Sync.FactionContextManager.RecalculateAllFactions();
                        else RecalculateActiveEconomyState();
                        break;
                }
            }
            catch (Exception ex)
            {
                ModLogger.Error($"[CommandExecutor] Failed to execute {netCmd}", ex);
            }
            finally
            {
                if (swappedContext)
                    TABCoopMod.Sync.FactionContextManager.PopContext();

                // Restore local Shift key variants
                RestoreReplayShiftState(inputKeys, in shiftSnap);

                if (swappedLevelStateCc)
                    GameBridge.RestoreLevelStateCachedCC(prevLevelStateCc, prevLevelStateCcCell);

                if (swappedLevelSysCc)
                    GameBridge.SetLevelSysCurrentCommandCenter(prevLevelSysCc);

                if (pushedCmdGuidScope)
                    LockstepClock.PopSpawnerGuidScope();

                if (pushedRngScope)
                    LockstepClock.PopRngScope();

                ActiveCommandPlayerId = prevPlayerId;
                LockstepClock.InDeterministicContext = prevDet;
                IsReplayingLocalBuild = prevLocalBuild;
                IsReplayingCommand = prevReplaying;
                GameBridge.RestoreLocalBuildCursorEnergyPreview(suspendedBuildCursor);
            }
        }

        internal struct ShiftModifierSnapshot
        {
            public bool HadShift;
            public bool HadShiftKey;
            public bool HadLShiftKey;
            public bool HadRShiftKey;
            public bool AddedSyntheticShift;
        }

        internal static ShiftModifierSnapshot ApplyReplayShiftState(IList<DXKeys> inputKeys, bool isShiftQueued)
        {
            var snap = new ShiftModifierSnapshot();
            if (inputKeys == null)
                return snap;

            for (int i = inputKeys.Count - 1; i >= 0; i--)
            {
                DXKeys k = inputKeys[i];
                if (k == DXKeys.Shift)
                {
                    snap.HadShift = true;
                    if (!isShiftQueued)
                        inputKeys.RemoveAt(i);
                }
                else if (k == DXKeys.ShiftKey)
                {
                    snap.HadShiftKey = true;
                    if (!isShiftQueued)
                        inputKeys.RemoveAt(i);
                }
                else if (k == DXKeys.LShiftKey)
                {
                    snap.HadLShiftKey = true;
                    if (!isShiftQueued)
                        inputKeys.RemoveAt(i);
                }
                else if (k == DXKeys.RShiftKey)
                {
                    snap.HadRShiftKey = true;
                    if (!isShiftQueued)
                        inputKeys.RemoveAt(i);
                }
            }

            if (isShiftQueued && !snap.HadShift)
            {
                inputKeys.Add(DXKeys.Shift);
                snap.AddedSyntheticShift = true;
            }
            return snap;
        }

        internal static void RestoreReplayShiftState(IList<DXKeys> inputKeys, in ShiftModifierSnapshot snap)
        {
            if (inputKeys == null)
                return;

            if (snap.AddedSyntheticShift && !snap.HadShift)
                inputKeys.Remove(DXKeys.Shift);
            if (snap.HadShift && !inputKeys.Contains(DXKeys.Shift))
                inputKeys.Add(DXKeys.Shift);
            if (snap.HadShiftKey && !inputKeys.Contains(DXKeys.ShiftKey))
                inputKeys.Add(DXKeys.ShiftKey);
            if (snap.HadLShiftKey && !inputKeys.Contains(DXKeys.LShiftKey))
                inputKeys.Add(DXKeys.LShiftKey);
            if (snap.HadRShiftKey && !inputKeys.Contains(DXKeys.RShiftKey))
                inputKeys.Add(DXKeys.RShiftKey);
        }

        private static void ExecuteSingleOrBatchCommand(NetCommand netCmd)
        {
            bool confirmLocalPending = netCmd.PlayerId == CommandInterceptor.LocalPlayerId;
            bool slotSensitive = !string.IsNullOrEmpty(netCmd.BuildingTypeName);
            object sharedCmd = slotSensitive ? null : GameBridge.GetCommandById(netCmd.CommandId);
            if (!slotSensitive && sharedCmd == null)
            {
                if (confirmLocalPending && netCmd.ExecutorEntityIds != null)
                {
                    for (int i = 0; i < netCmd.ExecutorEntityIds.Length; i++)
                        CommandInterceptor.ConfirmLocalPendingOrder(netCmd.ExecutorEntityIds[i], netCmd.CommandId, netCmd.PlayerId, netCmd.QueueSlotIndex);
                }
                ModLogger.Warn($"[CommandExecutor] Unknown CommandId: {netCmd.CommandId}");
                return;
            }

            object target = BuildCommandTarget(netCmd);

            bool isContractDefense = slotSensitive
                && netCmd.BuildingTypeName.StartsWith("ZX.Commands.ContractEmpireDefense|", StringComparison.Ordinal);
            bool isContractArmy = slotSensitive
                && netCmd.BuildingTypeName.StartsWith("ZX.Commands.ContractEmpireArmy|", StringComparison.Ordinal);
            string contractDefenseEntityTypeName = string.Empty;
            if (isContractDefense)
            {
                int sep = netCmd.BuildingTypeName.IndexOf('|');
                if (sep >= 0 && sep + 1 < netCmd.BuildingTypeName.Length)
                    contractDefenseEntityTypeName = netCmd.BuildingTypeName.Substring(sep + 1);
            }

            bool recalcedBeforeSpend = false;
            foreach (ulong entityId in netCmd.ExecutorEntityIds)
            {
                try
                {
                    object executor = DXGame.Current?.GetEntityByID(entityId);
                    bool isSlotExtract = slotSensitive
                        && (string.Equals(netCmd.BuildingTypeName, "ZX.Commands.ExtractFromUnitHolderSlot", StringComparison.Ordinal)
                            || netCmd.BuildingTypeName.StartsWith("ZX.Commands.ExtractFromUnitHolderSlot|", StringComparison.Ordinal));
                    bool isSharedMercShop = slotSensitive
                        && netCmd.BuildingTypeName != null
                        && (string.Equals(netCmd.BuildingTypeName, ObfuscatedSymbols.Type_ContractMercenary, StringComparison.Ordinal)
                            || netCmd.BuildingTypeName.StartsWith("ZX.Commands.ContractMercenary|", StringComparison.Ordinal))
                        && IsLiveExecutableEntity(executor)
                        && TABCoopMod.Sync.CoopSharedInnStore.CanPlayerAccessMercenaryShop(netCmd.PlayerId, executor as DXEntity);
                    if (isSlotExtract)
                    {
                        if (!CanPlayerExecuteSlotExtraction(executor, netCmd.PlayerId, netCmd.BuildingTypeName, netCmd.QueueSlotIndex))
                            continue;
                    }
                    else if (!isSharedMercShop && !IsLiveExecutableEntityForPlayer(executor, netCmd.PlayerId))
                    {
                        continue;
                    }

                    object cmd = slotSensitive
                        ? GameBridge.ResolveReplayCommand(netCmd.CommandId, netCmd.BuildingTypeName, netCmd.QueueSlotIndex, executor, out _)
                        : sharedCmd;
                    if (cmd == null)
                    {
                        LogRejected($"slot:{netCmd.BuildingTypeName}", $"[CommandExecutor] Rejected stale/unavailable slot command {netCmd.BuildingTypeName} (slot={netCmd.QueueSlotIndex}) on {entityId}.");
                        continue;
                    }

                    if (GameBridge.IsRepairCommand(cmd) && executor is DXEntity repairExecEnt)
                        GameBridge.NormalizeOrphanedStructureRepairState(repairExecEnt);

                    string preExecCmdTypeName = cmd.GetType().FullName;
                    bool isImmediateRemovalCmd = preExecCmdTypeName == ObfuscatedSymbols.Type_UndoBuilding
                        || preExecCmdTypeName == ObfuscatedSymbols.Type_Destroy;
                    if (GameBridge.IsResourceSpendingCommand(cmd, executor) || isImmediateRemovalCmd)
                    {
                        if (!recalcedBeforeSpend && !isImmediateRemovalCmd)
                        {
                            recalcedBeforeSpend = true;
                            RecalculateActiveEconomyState();
                        }
                        if (!GameBridge.CanExecuteCommandOnEntity(cmd, executor))
                        {
                            string cmdName = cmd.GetType().Name;
                            string innDiag = GameBridge.IsTheInnEntity(executor)
                                ? $" (slot={netCmd.QueueSlotIndex}, innMercCount={GameBridge.GetTheInnMercenaryCount(executor)})"
                                : string.Empty;
                            string rejDiag = GameBridge.DescribeCommandRejection(cmd, executor);
                            LogRejected($"exec:{cmdName}", $"[CommandExecutor] Rejected {cmdName} on {entityId}{innDiag}{rejDiag}: CanExecute=false.");
                            continue;
                        }
                    }

                    if (isContractDefense && !string.IsNullOrEmpty(contractDefenseEntityTypeName))
                    {
                        Type empStructType = GameBridge.GameAssembly?.GetType(contractDefenseEntityTypeName);
                        if (empStructType != null
                            && !GameBridge.CanPlaceBuildingAtTarget(empStructType, netCmd.TargetPosition, netCmd.TargetSize, netCmd.TargetOrigin, netCmd.PlayerId))
                        {
                            // Vanilla ContractEmpireResource deducts EmpirePointsUsed even if Build.#=zBTwSMLo= fails CanPlaceAtCell; reject before execution.
                            LogRejected($"empDefCell:{contractDefenseEntityTypeName}", $"[CommandExecutor] Rejected ContractEmpireDefense {contractDefenseEntityTypeName} at ({netCmd.TargetPosition.X:F1},{netCmd.TargetPosition.Y:F1}): target cells occupied or invalid.");
                            continue;
                        }
                    }

                    GameBridge.ExecuteCommandOnEntity(cmd, executor, target);
                    GameBridge.NotifyUnitCommandExecuted(executor, cmd);
                    string execCmdTypeName = cmd.GetType().FullName;
                    bool isImmediateStructureRemoval = execCmdTypeName == ObfuscatedSymbols.Type_UndoBuilding
                        || execCmdTypeName == ObfuscatedSymbols.Type_Destroy;
                    if (slotSensitive || isImmediateStructureRemoval)
                    {
                        GameBridge.FlushStartFramePostMethods();
                        if ((slotSensitive && GameBridge.IsTheInnEntity(executor))
                            || isContractDefense
                            || isContractArmy
                            || (isImmediateStructureRemoval && GameBridge.IsCampaignSwarmDeploymentMode()))
                            _pendingCommandPanelRefresh = true;
                    }
                }
                finally
                {
                    if (confirmLocalPending)
                    {
                        if (isContractDefense)
                            CommandInterceptor.ConfirmLocalPendingBuild(contractDefenseEntityTypeName, netCmd.BuildingCellArea);
                        else
                            CommandInterceptor.ConfirmLocalPendingOrder(entityId, netCmd.CommandId, netCmd.PlayerId, netCmd.QueueSlotIndex);
                    }
                }
            }
        }

        private static void ExecuteGroupMoveCommand(NetCommand netCmd)
        {
            object cmd = GameBridge.GetCommandById(netCmd.CommandId);
            if (cmd == null) return;

            Type movable = GameBridge.TypeCMovable;
            Type commandable = GameBridge.TypeCCommandable;

            var entities = new List<DXEntity>(netCmd.ExecutorEntityIds.Length);
            foreach (ulong id in netCmd.ExecutorEntityIds)
            {
                var ent = DXGame.Current?.GetEntityByID(id);
                if (!IsLiveExecutableEntityForPlayer(ent, netCmd.PlayerId)) continue;
                if (!GameBridge.HasComponent(ent, movable) || !GameBridge.HasComponent(ent, commandable)) continue;
                entities.Add(ent);
            }

            if (entities.Count == 0) return;

            // Make a copy because #=zgn6bDkSd9MGS3$WvAQ== mutates the passed list via Remove()!
            var entitiesForExecution = new List<DXEntity>(entities);

            // 1. Assign distributed target positions to each unit's CCommandable.Target
            GameBridge.AssignGroupMoveTargets(entities, cmd, netCmd.TargetPosition);

            // Two-Phase deterministic A* pre-warm for bulk unit group moves/attack-moves.
            if (entitiesForExecution.Count >= 4)
            {
                var batch = new List<DeterministicPathfindingPatch.PathPrewarmItem>(entitiesForExecution.Count);
                for (int i = 0; i < entitiesForExecution.Count; i++)
                {
                    var ent = entitiesForExecution[i];
                    object cmdComp = GameBridge.GetCommandableObject(ent);
                    object unitTarget = cmdComp != null ? GameBridge.GetCommandableTargetObject(cmdComp) : null;
                    if (unitTarget == null) continue;
                    PointF destPos = GameBridge.GetCommandTargetPosition(unitTarget);
                    if (float.IsNaN(destPos.X) || float.IsNaN(destPos.Y)) continue;
                    DXComponent mov = GameBridge.FindComponent(ent, movable);
                    int cellSize = mov != null ? GameBridge.GetMovableCellSize(mov) : 1;
                    uint mask = GameBridge.GetEntityPathfindingMask(ent);
                    batch.Add(new DeterministicPathfindingPatch.PathPrewarmItem
                    {
                        CellSize = cellSize,
                        Start = ent.Cell,
                        End = Point.Truncate(destPos),
                        Mask = mask
                    });
                }
                DeterministicPathfindingPatch.PrewarmUniquePathsParallel(batch);
            }

            // 2. Trigger command execution on each unit using its assigned CCommandable.Target
            foreach (var entity in entitiesForExecution)
            {
                object cmdComp = GameBridge.GetCommandableObject(entity);
                if (cmdComp == null) continue;

                object unitTarget = GameBridge.GetCommandableTargetObject(cmdComp);
                if (unitTarget == null) continue;

                GameBridge.ExecuteCommandOnEntity(cmd, entity, unitTarget);
                GameBridge.NotifyUnitCommandExecuted(entity, cmd);
            }
        }

        private static void ExecutePlaceBuilding(NetCommand netCmd)
        {
            bool confirmLocalPending = netCmd.PlayerId == CommandInterceptor.LocalPlayerId;
            Rectangle pendingFootprint = confirmLocalPending
                ? (!netCmd.BuildingCellArea.IsEmpty
                    ? netCmd.BuildingCellArea
                    : GameBridge.ResolveBuildCellArea(null, netCmd.TargetPosition, netCmd.TargetSize, netCmd.TargetOrigin))
                : Rectangle.Empty;

            try
            {
                if (string.IsNullOrEmpty(netCmd.BuildingTypeName)) return;

                Type buildingType = GameBridge.GameAssembly.GetType(netCmd.BuildingTypeName);
                if (buildingType == null)
                {
                    ModLogger.Warn($"[CommandExecutor] Unknown BuildingTypeName: {netCmd.BuildingTypeName}");
                    return;
                }

                ulong builderId = netCmd.ExecutorEntityIds.Length > 0 ? netCmd.ExecutorEntityIds[0] : 0UL;
                object builder = builderId != 0UL ? DXGame.Current?.GetEntityByID(builderId) : null;
                if (!IsLiveExecutableEntityForPlayer(builder, netCmd.PlayerId))
                {
                    builder = TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive
                        ? TABCoopMod.Sync.FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(netCmd.PlayerId)
                        : GameBridge.GetCommandCenterEntity();
                }

                if (!IsLiveExecutableEntityForPlayer(builder, netCmd.PlayerId)) return;

                // Mayor-reward buildings come from EntityBonusCreation, which internally calls
                // Build.PlaceBuilding(isBonus:true) AND consumes one entry from BonusEntityTemplates.
                if (netCmd.IsBonusBuilding)
                {
                    int prevBonusCount = GameBridge.GetBonusEntityCount(buildingType, out _);
                    if (prevBonusCount <= 0)
                    {
                        LogRejected($"bonus0:{netCmd.BuildingTypeName}", $"[CommandExecutor] Rejected bonus PlaceBuilding {netCmd.BuildingTypeName}: no remaining bonus charge.");
                        return;
                    }
                    if (!GameBridge.CanPlaceBuildingAtTarget(buildingType, netCmd.TargetPosition, netCmd.TargetSize, netCmd.TargetOrigin, netCmd.PlayerId))
                    {
                        LogRejected($"bonusCell:{netCmd.BuildingTypeName}", $"[CommandExecutor] Rejected bonus PlaceBuilding {netCmd.BuildingTypeName}: target cells occupied or invalid.");
                        return;
                    }
                    object bonusTarget = BuildCommandTarget(netCmd);
                    object placed = GameBridge.PlaceBuilding(builder, bonusTarget, buildingType, isBonus: true, instant: netCmd.InstantBuild, template: null);
                    GameBridge.FlushStartFramePostMethods();
                    ModLogger.Info($"[CommandExecutor] Bonus PlaceBuilding {netCmd.BuildingTypeName} at ({netCmd.TargetPosition.X:F1},{netCmd.TargetPosition.Y:F1}) -> {(placed != null ? "OK" : "NULL")}");
                    GameBridge.ConsumeBonusEntityByType(buildingType);
                    if (prevBonusCount == 1 && confirmLocalPending)
                        GameBridge.CancelPendingBonusCommandIfType(buildingType);
                    return;
                }

                RecalculateActiveEconomyState();

                object buildCmd = GameBridge.GetBuildCommandForType(buildingType);
                if (buildCmd != null && !GameBridge.CanExecuteCommandOnEntity(buildCmd, builder))
                {
                    string errReason = null;
                    try
                    {
                        var errField = GameBridge.TypeZXCommand?.GetField(ObfuscatedSymbols.Field_ZXCommand_ErrorMsg,
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        errReason = errField?.GetValue(buildCmd) as string;
                        if (string.IsNullOrEmpty(errReason))
                            errReason = buildCmd.GetType().GetProperty("Error")?.GetValue(buildCmd) as string;
                    }
                    catch { }
                    string econInfo = GameBridge.ReadRawLevelEconomyState(out var eco)
                        ? $" [G={eco.Gold},W={eco.Wood},S={eco.Stone},I={eco.Iron},O={eco.Oil},Col={eco.Colonists},Work={eco.WorkersSupply - eco.WorkersNeeded},Eng={eco.EnergySupply - eco.EnergyNeeded},Food={eco.FoodSupply - eco.FoodNeeded}]"
                        : string.Empty;
                    LogRejected($"buildExec:{netCmd.BuildingTypeName}", $"[CommandExecutor] Rejected PlaceBuilding {netCmd.BuildingTypeName}: CanExecute=false ({errReason ?? "insufficient resources or prerequisites"}){econInfo}.");
                    return;
                }

                if (!GameBridge.CanPlaceBuildingAtTarget(buildingType, netCmd.TargetPosition, netCmd.TargetSize, netCmd.TargetOrigin, netCmd.PlayerId))
                {
                    LogRejected($"buildCell:{netCmd.BuildingTypeName}", $"[CommandExecutor] Rejected PlaceBuilding {netCmd.BuildingTypeName} at ({netCmd.TargetPosition.X:F1},{netCmd.TargetPosition.Y:F1}): target cells occupied or invalid.");
                    return;
                }

                object target = BuildCommandTarget(netCmd);
                if (buildCmd != null)
                {
                    // Execute through Build.#=zfmgzkuw= so resource deduction and statistics are properly applied!
                    GameBridge.ExecuteCommandOnEntity(buildCmd, builder, target);
                }
                else
                {
                    GameBridge.PlaceBuilding(builder, target, buildingType, netCmd.IsBonusBuilding, netCmd.InstantBuild, null);
                }
                // Commit AddToScene() / replacement Destroy immediately so subsequent PlaceBuilding
                // commands in the same tick see occupied cells on DXWorldGrid.
                GameBridge.FlushStartFramePostMethods();
            }
            finally
            {
                if (confirmLocalPending)
                    CommandInterceptor.ConfirmLocalPendingBuild(netCmd.BuildingTypeName, pendingFootprint);
            }
        }

        private static void ExecuteForcePlaceBuilding(NetCommand netCmd)
        {
            if (string.IsNullOrEmpty(netCmd.BuildingTypeName)) return;

            Type buildingType = GameBridge.GameAssembly.GetType(netCmd.BuildingTypeName);
            if (buildingType == null)
            {
                ModLogger.Warn($"[CommandExecutor] Unknown BuildingTypeName in force_place_building: {netCmd.BuildingTypeName}");
                return;
            }

            ulong builderId = netCmd.ExecutorEntityIds.Length > 0 ? netCmd.ExecutorEntityIds[0] : 0UL;
            object builder = builderId != 0UL ? DXGame.Current?.GetEntityByID(builderId) : null;
            if (!IsLiveExecutableEntityForPlayer(builder, netCmd.PlayerId))
            {
                builder = TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive
                    ? TABCoopMod.Sync.FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(netCmd.PlayerId)
                    : GameBridge.GetCommandCenterEntity();
            }
            if (!IsLiveExecutableEntityForPlayer(builder, netCmd.PlayerId)) return;

            if (!GameBridge.CanPlaceBuildingAtTarget(buildingType, netCmd.TargetPosition, netCmd.TargetSize, netCmd.TargetOrigin, netCmd.PlayerId, checkWholeBuildingRules: false))
            {
                LogRejected($"forceBuildCell:{netCmd.BuildingTypeName}", $"[CommandExecutor] Rejected force_place_building {netCmd.BuildingTypeName} at ({netCmd.TargetPosition.X:F1},{netCmd.TargetPosition.Y:F1}): target cells occupied or invalid.");
                return;
            }

            object target = BuildCommandTarget(netCmd);
            byte prevSpawnOwner = FactionSpawnContext.ActiveSpawningOwner;
            if (TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive && netCmd.PlayerId > 0)
                FactionSpawnContext.ActiveSpawningOwner = netCmd.PlayerId;
            try
            {
                object placed = GameBridge.PlaceBuilding(builder, target, buildingType, isBonus: false, instant: true, template: null);
                GameBridge.FlushStartFramePostMethods();
                if (placed is DXEntity placedEnt && TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive && netCmd.PlayerId > 0)
                    TABCoopMod.Sync.FactionOwnershipTracker.SetOwner(placedEnt.ID, netCmd.PlayerId);
                if (netCmd.InstantBuild && placed != null && GameBridge.IsTheInnEntity(placed))
                    GameBridge.TriggerFastTheInnMercenaries(placed);
                ModLogger.Info($"[CommandExecutor] ForcePlaceBuilding {netCmd.BuildingTypeName} (P{netCmd.PlayerId}) at ({netCmd.TargetPosition.X:F1},{netCmd.TargetPosition.Y:F1}) -> {(placed != null ? "OK" : "NULL")}");
            }
            finally
            {
                FactionSpawnContext.ActiveSpawningOwner = prevSpawnOwner;
            }
        }

        private static void ExecutePickupItem(NetCommand netCmd)
        {
            var game = DXGame.Current;
            if (game == null || netCmd.TargetEntityId == 0UL) return;

            DXEntity pickable = game.GetEntityByID(netCmd.TargetEntityId);
            if (pickable == null || pickable.Disposed || GameBridge.IsPickableAlreadyPicked(pickable))
                return;

            ulong pickerId = netCmd.ExecutorEntityIds != null && netCmd.ExecutorEntityIds.Length > 0
                ? netCmd.ExecutorEntityIds[0]
                : 0UL;
            DXEntity picker = pickerId != 0UL ? game.GetEntityByID(pickerId) : null;
            if (picker == null || picker.Disposed || !GameBridge.IsEntityAlive(picker))
                return;

            if (GameBridge.InvokePickableItemPick(pickable, picker))
            {
                GameBridge.FlushStartFramePostMethods();
            }
        }

        private static void ExecuteCancelCurrentOrder(NetCommand netCmd)
        {
            foreach (ulong id in netCmd.ExecutorEntityIds)
            {
                var ent = DXGame.Current?.GetEntityByID(id);
                if (!IsLiveExecutableEntityForPlayer(ent, netCmd.PlayerId)) continue;
                object cmdComp = GameBridge.GetCommandableObject(ent);
                if (cmdComp != null) GameBridge.CancelCurrentOrderObject(cmdComp);
            }
        }

        private static void ExecuteCancelQueuedOrder(NetCommand netCmd)
        {
            foreach (ulong id in netCmd.ExecutorEntityIds)
            {
                var ent = DXGame.Current?.GetEntityByID(id);
                if (!IsLiveExecutableEntityForPlayer(ent, netCmd.PlayerId)) continue;
                object cmdComp = GameBridge.GetCommandableObject(ent);
                if (cmdComp != null)
                    GameBridge.TryCancelQueueSlotObject(cmdComp, netCmd.QueueSlotIndex);
            }
        }

        private static string BuildMayorSelectionBannerText(string mayorId, byte playerId)
        {
            bool hasInfo = GameBridge.GetMayorDisplaySummary(
                mayorId,
                out string mayorName,
                out string features,
                out _,
                out bool hasBonusEntities);
            if (!hasInfo || string.IsNullOrEmpty(mayorName))
                mayorName = GameBridge.GetMayorNameById(mayorId);

            bool isMultiFaction = TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive;
            string mfSuffix = (isMultiFaction && mayorId != TABCoopMod.Sync.FactionContextManager.CoopMayorZeroFeeId)
                ? Loc.T("cmd.mayor_mf_suffix")
                : string.Empty;

            string baseText = string.IsNullOrEmpty(mayorName)
                ? Loc.F("cmd.mayor_selected_anon", playerId, mfSuffix)
                : Loc.F("cmd.mayor_selected_name", playerId, mayorName, mfSuffix);

            string compactFeatures = string.IsNullOrWhiteSpace(features)
                ? string.Empty
                : features.Replace("\r", string.Empty).Replace("\n", " | ").Trim();
            while (compactFeatures.Contains("  "))
                compactFeatures = compactFeatures.Replace("  ", " ");
            if (compactFeatures.Length > 96)
                compactFeatures = compactFeatures.Substring(0, 93) + "...";

            string sharedHint = (!isMultiFaction && hasBonusEntities)
                ? Loc.T("cmd.mayor_shared_suffix")
                : string.Empty;

            if (!string.IsNullOrEmpty(compactFeatures))
                return $"{baseText} ({compactFeatures}){sharedHint}";
            return baseText + sharedHint;
        }

        internal static void RunOutsideDeterministicContext(Action action)
        {
            if (action == null) return;
            bool prevDet = LockstepClock.InDeterministicContext;
            LockstepClock.InDeterministicContext = false;
            LockstepClock.EnterVisualVfxContext();
            try
            {
                action();
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
                LockstepClock.InDeterministicContext = prevDet;
            }
        }

        internal static void ShowBannerOutsideDet(string message, Color color, int durationMs)
        {
            RunOutsideDeterministicContext(() => GameBridge.ShowTopBanner(message, color, durationMs));
        }

        private static bool IsLiveExecutableEntity(object entity)
        {
            var ent = entity as DXEntity; // DXEntity is public; safe to cast
            if (ent == null || ent.Disposed) return false;
            Type zxEntity = GameBridge.TypeZXEntity;
            return zxEntity == null || zxEntity.IsInstanceOfType(ent);
        }

        private static bool IsLiveExecutableEntityForPlayer(object entity, byte playerId)
        {
            if (!IsLiveExecutableEntity(entity)) return false;
            if (!TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive) return true;
            return TABCoopMod.Sync.FactionOwnershipTracker.CanPlayerControl(playerId, entity as DXEntity);
        }

        private static bool CanPlayerExecuteSlotExtraction(object executor, byte playerId, string tag, byte slotIndex)
        {
            if (!IsLiveExecutableEntity(executor)) return false;
            if (!TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive) return true;

            var towerEnt = executor as DXEntity;
            if (towerEnt == null) return false;

            int sep = tag != null ? tag.IndexOf('|') : -1;
            if (sep >= 0 && sep + 1 < tag.Length
                && ulong.TryParse(tag.Substring(sep + 1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out ulong expectedUnitId)
                && expectedUnitId != 0UL)
            {
                if (!GameBridge.TryFindUnitSlotInHolder(towerEnt, expectedUnitId, out _, out DXEntity targetUnit)
                    || targetUnit == null || targetUnit.Disposed)
                {
                    return false;
                }
                return TABCoopMod.Sync.FactionOwnershipTracker.CanPlayerControl(playerId, towerEnt)
                    || TABCoopMod.Sync.FactionOwnershipTracker.CanPlayerControl(playerId, targetUnit);
            }

            if (TABCoopMod.Sync.FactionOwnershipTracker.CanPlayerControl(playerId, towerEnt))
                return true;

            DXEntity slotUnit = GameBridge.GetUnitsHolderSlotEntity(towerEnt, slotIndex);
            return slotUnit != null && !slotUnit.Disposed
                && TABCoopMod.Sync.FactionOwnershipTracker.CanPlayerControl(playerId, slotUnit);
        }

        public static object BuildCommandTarget(NetCommand netCmd)
        {
            return GameBridge.CreateCommandTarget(
                netCmd.TargetPosition, netCmd.TargetSize, netCmd.TargetOrigin, netCmd.TargetEntityId);
        }
    }
}
