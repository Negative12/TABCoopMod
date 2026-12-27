using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using TABCoopMod.Core;
using TABCoopMod.Localization;
using TABCoopMod.Patches;
using ZX;

namespace TABCoopMod.Sync
{
    public enum CoopGameMode : byte
    {
        Archon = 0,
        MultiFaction = 1
    }

    public enum MultiFactionDefeatRule : byte
    {
        AllBasesLost = 0,
        AnyBaseLost = 1
    }

    public enum MultiFactionSpawnMode : byte
    {
        Separated = 0,
        Clustered = 1
    }

    public enum MutationTendency : byte
    {
        Balanced = 0,
        HeavyArmor = 1,
        Caustic = 2,
        SwarmHunter = 3
    }

    /// <summary>
    /// Phase 4 M1 deterministic virtual faction ownership layer.
    /// Keeps all players on ZXTeamType.Player (zero friendly fire, shared fog of war)
    /// while isolating per-player entity ownership (EntityId -> PlayerId 1..N) across
    /// initial spawn, construction, unit training, building upgrades, neutral takeover,
    /// CommandCenter destruction (AllBasesLost exile handover vs AnyBaseLost), and snapshot sync.
    /// </summary>
    public static class FactionOwnershipTracker
    {
        public const string ScriptVarKey = "TABCoop_MultiFactionState";
        public const string OriginMetaVarKey = "TABCoop_OriginMeta";

        public struct SlotPlayerBinding
        {
            public byte Slot;
            public ulong SteamId64;
            public string PlayerName;
        }

        private sealed class OwnerBox
        {
            public byte Owner;
        }

        private static readonly object _sync = new object();
        private static readonly Dictionary<ulong, byte> _entityOwners = new Dictionary<ulong, byte>();
        private static readonly Dictionary<ulong, byte> _pendingCcOwners = new Dictionary<ulong, byte>();
        private static readonly HashSet<byte> _exiledPlayers = new HashSet<byte>();
        private static volatile bool _hasExiledPlayers;
        private static readonly HashSet<ulong> _handledDestroyedCcIds = new HashSet<ulong>();
        private static readonly Dictionary<byte, Point> _lastKnownCcCells = new Dictionary<byte, Point>(3);
        private static readonly Dictionary<ulong, Rectangle> _fallenCcAreas = new Dictionary<ulong, Rectangle>();
        private static volatile Rectangle[] _fallenCcAreaSnapshot = Array.Empty<Rectangle>();
        private static volatile bool _hasFallenCcAreas;
        public static bool HasFallenCommandCenters => _hasFallenCcAreas;
        public static bool HasFallenBasesOrExiledPlayers => _hasFallenCcAreas || _hasExiledPlayers;
        [ThreadStatic] internal static bool IsApplyingSyncedCcState;
        private static readonly Dictionary<ulong, byte> _subSwarmEventTargets = new Dictionary<ulong, byte>();
        private static readonly Dictionary<ulong, byte> _zombieSwarmTargets = new Dictionary<ulong, byte>();
        private static readonly Dictionary<ulong, int> _pendingCcInfectionSyncTicks = new Dictionary<ulong, int>();
        private const int PendingCcInfectionSyncTimeoutTicks = 300;
        private static readonly Dictionary<ulong, byte> _infectedOriginOwners = new Dictionary<ulong, byte>();
        private static volatile bool _hasInfectedOriginOwners;
        private static readonly Dictionary<ulong, byte> _fallenOriginBuildings = new Dictionary<ulong, byte>();
        private static readonly Dictionary<byte, SlotPlayerBinding> _slotBindings = new Dictionary<byte, SlotPlayerBinding>();
        private static System.Runtime.CompilerServices.ConditionalWeakTable<DXEntity, OwnerBox> _pendingInstanceOwners =
            new System.Runtime.CompilerServices.ConditionalWeakTable<DXEntity, OwnerBox>();

        public static byte ActivePlayerCount { get; private set; }
        public static bool IsInitialized { get; private set; }
        public static bool IsModCreatedLevel { get; private set; }
        private static bool _pendingModCreatedGeneration;
        private static CoopGameMode _pendingModCreatedMode = CoopGameMode.Archon;
        private static CoopBalancePreset _pendingModCreatedPreset = CoopBalancePreset.Vanilla;
        public static byte LocalPlayerId => CommandInterceptor.LocalPlayerId;
        public static MultiFactionSpawnMode ActiveSpawnMode { get; private set; } = MultiFactionSpawnMode.Separated;
        public static MutationTendency ActiveMutationTendency { get; private set; } = MutationTendency.Balanced;
        public static CoopBalancePreset ActiveBalancePreset { get; private set; } = CoopBalancePreset.Vanilla;
        public static byte ArchonCreatedPlayerCount { get; private set; } = 2;
        public static ushort ActiveZombiePopPercent { get; private set; } = 100;
        public static int ActiveMapSeed { get; private set; }
        public static int LastGenCorridorsCarved { get; private set; }
        public static bool LastGenCloseDoomQuotaRolled { get; private set; }
        public static bool LastGenCloseDoomExempted { get; private set; }
        public static double LastGenExemptedDoomEdgeDist { get; private set; } = -1.0;
        public static int LastGenRerollCount { get; private set; }

        public static Color GetPlayerColor(byte playerId)
        {
            switch (playerId)
            {
                case 1: return Color.DodgerBlue;
                case 2: return Color.SpringGreen;
                case 3: return Color.Orange;
                default: return Color.White;
            }
        }

        public static int TrackedEntityCount
        {
            get { lock (_sync) return _entityOwners.Count; }
        }

        public static void CopyTrackedOwners(List<KeyValuePair<ulong, byte>> dest)
        {
            if (dest == null) return;
            dest.Clear();
            lock (_sync)
            {
                if (_entityOwners.Count == 0) return;
                if (dest.Capacity < _entityOwners.Count)
                    dest.Capacity = _entityOwners.Count;
                foreach (var kv in _entityOwners)
                    dest.Add(kv);
            }
        }

        public static bool HasPendingCcOwners
        {
            get { lock (_sync) return _pendingCcOwners.Count > 0; }
        }

        public static bool HasPendingModCreatedGeneration
        {
            get { lock (_sync) return _pendingModCreatedGeneration || _pendingCcOwners.Count > 0; }
        }

        public static void MarkPendingModCreatedGeneration(CoopGameMode mode, CoopBalancePreset preset)
        {
            lock (_sync)
            {
                _pendingModCreatedGeneration = true;
                _pendingModCreatedMode = mode;
                _pendingModCreatedPreset = preset;
                IsModCreatedLevel = true;
                ActiveBalancePreset = preset;
            }
        }

        public static bool ConsumePendingModCreatedGeneration(out CoopGameMode mode, out CoopBalancePreset preset)
        {
            lock (_sync)
            {
                if (!_pendingModCreatedGeneration)
                {
                    mode = CoopGameMode.Archon;
                    preset = CoopBalancePreset.Vanilla;
                    return false;
                }
                _pendingModCreatedGeneration = false;
                mode = _pendingModCreatedMode;
                preset = _pendingModCreatedPreset;
                IsModCreatedLevel = true;
                ActiveBalancePreset = preset;
                return true;
            }
        }

        public static void RegisterPendingCcOwners(IReadOnlyList<DXEntity> orderedCcs, byte[] preferredSlots = null)
        {
            if (orderedCcs == null) return;
            lock (_sync)
            {
                _pendingCcOwners.Clear();
                for (int i = 0; i < orderedCcs.Count; i++)
                {
                    var cc = orderedCcs[i];
                    if (cc != null && cc.ID != 0UL)
                    {
                        byte slot = (preferredSlots != null && i < preferredSlots.Length && preferredSlots[i] >= 1 && preferredSlots[i] <= 3)
                            ? preferredSlots[i]
                            : (byte)(i + 1);
                        _pendingCcOwners[cc.ID] = slot;
                    }
                }
            }
        }

        public static bool IsSlotParticipating(byte pid)
        {
            if (pid < 1 || pid > 3) return false;
            lock (_sync)
            {
                foreach (var owner in _entityOwners.Values)
                    if (owner == pid) return true;
            }
            return pid <= ActivePlayerCount;
        }

        public static byte[] GetParticipatingSlotsSorted()
        {
            var set = new SortedSet<byte>();
            lock (_sync)
            {
                foreach (var owner in _entityOwners.Values)
                    if (owner >= 1 && owner <= 3) set.Add(owner);
            }
            if (set.Count == 0)
            {
                int cnt = Math.Max(1, Math.Min(3, (int)ActivePlayerCount));
                for (byte p = 1; p <= cnt; p++) set.Add(p);
            }
            var arr = new byte[set.Count];
            set.CopyTo(arr);
            return arr;
        }

        public static byte PickReconnectFactionSlot(ulong steamId64, ICollection<byte> occupiedSlots, string playerName = null)
        {
            if (TryResolveSavedSlotForPeer(steamId64, playerName, occupiedSlots, out byte savedSlot) && !IsExiled(savedSlot))
                return savedSlot;

            var ccs = GameBridge.GetAllCommandCenters(aliveOnly: true);
            for (int i = 0; i < ccs.Count; i++)
            {
                byte owner = GetOwner(ccs[i].ID);
                if (owner >= 1 && owner <= 3 && !IsExiled(owner) && (occupiedSlots == null || !occupiedSlots.Contains(owner)))
                    return owner;
            }
            for (byte pid = 1; pid <= Math.Max((byte)1, ActivePlayerCount); pid++)
            {
                if (!IsExiled(pid) && (occupiedSlots == null || !occupiedSlots.Contains(pid)))
                    return pid;
            }
            foreach (byte pid in GetParticipatingSlotsSorted())
            {
                if (!IsExiled(pid) && (occupiedSlots == null || !occupiedSlots.Contains(pid)))
                    return pid;
            }
            return 0;
        }

        public static bool HasSavedSlotBindings
        {
            get { lock (_sync) return _slotBindings.Count > 0; }
        }

        public static void CaptureCurrentLobbySlotBindings(bool clearExisting = false)
        {
            if (!CoopSessionManager.IsSessionActive)
                return;
            var peers = CoopSessionManager.GetEffectivePeers();
            if (peers == null || peers.Count == 0)
                return;

            lock (_sync)
            {
                if (clearExisting)
                    _slotBindings.Clear();
                for (int i = 0; i < peers.Count; i++)
                {
                    var p = peers[i];
                    if (p == null) continue;
                    byte slot = p.EffectiveFactionSlot;
                    if (slot < 1 || slot > 3) continue;
                    _slotBindings[slot] = new SlotPlayerBinding
                    {
                        Slot = slot,
                        SteamId64 = p.SteamId64,
                        PlayerName = p.PlayerName ?? string.Empty
                    };
                }
            }
        }

        public static bool TryResolveSavedSlotForPeer(ulong steamId64, string playerName, ICollection<byte> takenSlots, out byte resolvedSlot)
        {
            resolvedSlot = 0;
            lock (_sync)
            {
                if (_slotBindings.Count == 0)
                    return false;

                if (steamId64 != 0UL)
                {
                    foreach (var kv in _slotBindings.OrderBy(k => k.Key))
                    {
                        if (kv.Value.SteamId64 == steamId64
                            && kv.Key >= 1 && kv.Key <= 3
                            && (takenSlots == null || !takenSlots.Contains(kv.Key)))
                        {
                            resolvedSlot = kv.Key;
                            return true;
                        }
                    }
                }

                string cleanName = NormalizeBindingPlayerName(playerName);
                if (!string.IsNullOrEmpty(cleanName))
                {
                    byte matchedSlot = 0;
                    int matchCount = 0;
                    foreach (var kv in _slotBindings.OrderBy(k => k.Key))
                    {
                        if (kv.Key < 1 || kv.Key > 3) continue;
                        if (takenSlots != null && takenSlots.Contains(kv.Key)) continue;
                        string candName = NormalizeBindingPlayerName(kv.Value.PlayerName);
                        if (!string.IsNullOrEmpty(candName) && string.Equals(candName, cleanName, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedSlot = kv.Key;
                            matchCount++;
                        }
                    }
                    if (matchCount == 1)
                    {
                        resolvedSlot = matchedSlot;
                        return true;
                    }
                }
            }
            return false;
        }

        private static string NormalizeBindingPlayerName(string rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName))
                return string.Empty;
            string trimmed = rawName.Trim();
            int hashIdx = trimmed.IndexOf('#');
            if (hashIdx > 0)
                trimmed = trimmed.Substring(0, hashIdx).Trim();
            return trimmed;
        }

        public static int EnsureUnownedPlayerEntitiesAssigned()
        {
            if (!IsInitialized) return 0;
            int repairedCcs = RepairAliveCommandCenterOwners("EnsureUnownedPlayerEntitiesAssigned");
            var ccs = GameBridge.GetAllCommandCenters(aliveOnly: true);
            if (ccs.Count == 0) return repairedCcs;

            var ccOwners = new List<(DXEntity Cc, byte PlayerId)>(ccs.Count);
            lock (_sync)
            {
                for (int i = 0; i < ccs.Count; i++)
                {
                    if (_entityOwners.TryGetValue(ccs[i].ID, out byte pid) && pid >= 1 && pid <= 3)
                        ccOwners.Add((ccs[i], pid));
                }
            }
            if (ccOwners.Count == 0) return repairedCcs;

            var game = DXGame.Current;
            var entities = GameBridge.GetEntitiesList(game);
            int countBefore = _entityOwners.Count;
            lock (_sync)
            {
                if (entities != null)
                {
                    for (int i = 0; i < entities.Count; i++)
                    {
                        var ent = entities[i];
                        if (ent == null || ent.Disposed || ent.ID == 0UL || !GameBridge.IsPlayerEntity(ent)) continue;
                        if (_entityOwners.ContainsKey(ent.ID)) continue;
                        AssignEntityToNearestCcLocked(ent, ccOwners);
                    }
                }
            }
            int newlyAssigned = _entityOwners.Count - countBefore;
            if (newlyAssigned > 0)
            {
                RefreshAllTrackedEntityColors();
                ModLogger.Info($"[FactionOwnership] Assigned {newlyAssigned} unowned player entity/entities to nearest tracked CC without altering existing owners.");
            }
            InstallControlFilterIfNeeded();
            return repairedCcs + newlyAssigned;
        }

        private static byte TryGetExplicitTagOwner(DXEntity ent)
        {
            if (ent == null) return 0;
            string nid = GameBridge.GetEntityNameId(ent);
            if (string.IsNullOrEmpty(nid)) return 0;
            if (string.Equals(nid, "TABCOOP_OWNER_P1", StringComparison.OrdinalIgnoreCase)) return 1;
            if (string.Equals(nid, "TABCOOP_OWNER_P2", StringComparison.OrdinalIgnoreCase)) return 2;
            if (string.Equals(nid, "TABCOOP_OWNER_P3", StringComparison.OrdinalIgnoreCase)) return 3;
            return 0;
        }

        private static int CountNearbyOwnedStructuresLocked(Point ccCell, byte slot, IList<DXEntity> entities)
        {
            if (entities == null || slot < 1 || slot > 3) return 0;
            int count = 0;
            for (int i = 0; i < entities.Count; i++)
            {
                var ent = entities[i];
                if (ent == null || ent.Disposed || ent.ID == 0UL) continue;
                if (!_entityOwners.TryGetValue(ent.ID, out byte owner) || owner != slot) continue;
                if (GameBridge.IsCommandCenter(ent) || !GameBridge.IsPlayerEntity(ent)) continue;
                long dx = ent.CellX - ccCell.X;
                long dy = ent.CellY - ccCell.Y;
                if (dx * dx + dy * dy <= 1600L)
                    count++;
            }
            return count;
        }

        /// <summary>
        /// Deterministically repairs live player CommandCenters whose ownership entry was lost or
        /// misassigned to a teammate (e.g. legacy saves or pre-fix fallback leaks). Runs only from
        /// deterministic synchronized boundaries so Host and all Clients compute identical state.
        /// Never steals a CC for an exiled player and never overrides explicit TABCOOP_OWNER_P* tags.
        /// </summary>
        public static int RepairAliveCommandCenterOwners(string reason, int tick = -1)
        {
            if (!IsInitialized) return 0;
            var allCcs = GameBridge.GetAllCommandCenters(aliveOnly: false);
            var allEntities = GameBridge.GetEntitiesList(DXGame.Current);
            return RepairAliveCommandCenterOwnersCore(allCcs, allEntities, reason, tick);
        }

        internal static int RepairAliveCommandCenterOwnersCore(
            IList<DXEntity> allCcs,
            IList<DXEntity> allEntities,
            string reason,
            int tick = -1)
        {
            if (!IsInitialized || allCcs == null || allCcs.Count == 0) return 0;

            var aliveCcs = new List<DXEntity>(allCcs.Count);
            lock (_sync)
            {
                for (int i = 0; i < allCcs.Count; i++)
                {
                    var cc = allCcs[i];
                    if (cc == null || cc.Disposed || cc.ID == 0UL || (cc.ID & 0x8000000000000000UL) != 0) continue;
                    if (_handledDestroyedCcIds.Contains(cc.ID)) continue;
                    if (!GameBridge.IsPlayerEntity(cc) || !GameBridge.IsEntityAlive(cc)) continue;
                    aliveCcs.Add(cc);
                }
            }
            if (aliveCcs.Count == 0) return 0;
            aliveCcs.Sort((a, b) => a.ID.CompareTo(b.ID));

            var participating = GetSwarmParticipatingSlotsSorted();
            var activeSlots = new List<byte>(3);
            var repaired = new List<(DXEntity Cc, byte PrevOwner, byte NewOwner, string MatchReason)>();

            lock (_sync)
            {
                var slotSet = new SortedSet<byte>();
                for (int i = 0; i < participating.Count; i++)
                {
                    byte s = participating[i];
                    if (s >= 1 && s <= 3) slotSet.Add(s);
                }
                int activeCnt = Math.Min(3, (int)ActivePlayerCount);
                for (byte s = 1; s <= activeCnt; s++)
                    slotSet.Add(s);

                foreach (byte s in slotSet)
                {
                    if (!_exiledPlayers.Contains(s))
                        activeSlots.Add(s);
                }
                if (activeSlots.Count == 0) return 0;

                var ccsByOwner = new Dictionary<byte, List<DXEntity>>(3);
                for (byte s = 1; s <= 3; s++)
                    ccsByOwner[s] = new List<DXEntity>(2);

                var unownedCcs = new List<DXEntity>(aliveCcs.Count);
                for (int i = 0; i < aliveCcs.Count; i++)
                {
                    var cc = aliveCcs[i];
                    if (_entityOwners.TryGetValue(cc.ID, out byte pid)
                        && pid >= 1 && pid <= 3
                        && !_exiledPlayers.Contains(pid))
                    {
                        ccsByOwner[pid].Add(cc);
                    }
                    else
                    {
                        unownedCcs.Add(cc);
                    }
                }

                // Backfill missing _lastKnownCcCells for clean uniquely-owned alive CCs.
                for (byte s = 1; s <= 3; s++)
                {
                    if (ccsByOwner[s].Count == 1 && !_lastKnownCcCells.ContainsKey(s))
                        _lastKnownCcCells[s] = ccsByOwner[s][0].Cell;
                }

                var missingSlots = new List<byte>(3);
                for (int i = 0; i < activeSlots.Count; i++)
                {
                    byte s = activeSlots[i];
                    if (ccsByOwner[s].Count == 0)
                        missingSlots.Add(s);
                }

                // Case A: Repair alive CommandCenters that lost their owner entry (or belonged to an exiled slot).
                for (int i = 0; i < unownedCcs.Count; i++)
                {
                    var cc = unownedCcs[i];
                    _entityOwners.TryGetValue(cc.ID, out byte prevOwner);
                    byte resolved = 0;
                    string matchReason = null;

                    byte explicitSlot = TryGetExplicitTagOwner(cc);
                    if (explicitSlot != 0 && activeSlots.Contains(explicitSlot))
                    {
                        resolved = explicitSlot;
                        matchReason = "explicit-tag";
                    }

                    if (resolved == 0)
                    {
                        byte bound = _pendingInstanceOwners.TryGetValue(cc, out var box) ? box.Owner : (byte)0;
                        if (bound >= 1 && bound <= 3 && activeSlots.Contains(bound)
                            && (missingSlots.Count == 0 || missingSlots.Contains(bound)))
                        {
                            resolved = bound;
                            matchReason = "bound-instance";
                        }
                    }

                    if (resolved == 0)
                    {
                        for (int m = 0; m < missingSlots.Count; m++)
                        {
                            byte s = missingSlots[m];
                            if (_lastKnownCcCells.TryGetValue(s, out Point knownCell) && knownCell == cc.Cell)
                            {
                                resolved = s;
                                matchReason = "known-cc-cell(missing)";
                                break;
                            }
                        }
                    }

                    if (resolved == 0 && missingSlots.Count == 0)
                    {
                        for (int a = 0; a < activeSlots.Count; a++)
                        {
                            byte s = activeSlots[a];
                            if (_lastKnownCcCells.TryGetValue(s, out Point knownCell) && knownCell == cc.Cell)
                            {
                                resolved = s;
                                matchReason = "known-cc-cell";
                                break;
                            }
                        }
                    }

                    if (resolved == 0 && missingSlots.Count == 1)
                    {
                        resolved = missingSlots[0];
                        matchReason = "unique-missing-slot";
                    }
                    else if (resolved == 0 && missingSlots.Count > 1)
                    {
                        byte bestSlot = 0;
                        long bestDistSq = long.MaxValue;
                        int bestNear = -1;
                        for (int m = 0; m < missingSlots.Count; m++)
                        {
                            byte s = missingSlots[m];
                            int near = CountNearbyOwnedStructuresLocked(cc.Cell, s, allEntities);
                            long distSq = long.MaxValue;
                            if (_lastKnownCcCells.TryGetValue(s, out Point knownCell))
                            {
                                long dx = cc.CellX - knownCell.X;
                                long dy = cc.CellY - knownCell.Y;
                                distSq = dx * dx + dy * dy;
                            }
                            bool better = bestSlot == 0
                                || (distSq < bestDistSq)
                                || (distSq == bestDistSq && near > bestNear)
                                || (distSq == bestDistSq && near == bestNear && s < bestSlot);
                            if (better)
                            {
                                bestSlot = s;
                                bestDistSq = distSq;
                                bestNear = near;
                            }
                        }
                        if (bestSlot != 0)
                        {
                            resolved = bestSlot;
                            matchReason = bestDistSq < long.MaxValue ? "nearest-known-cc-cell" : "nearby-structures";
                        }
                    }
                    else if (resolved == 0 && activeSlots.Count > 0)
                    {
                        byte bestSlot = activeSlots[0];
                        int bestNear = -1;
                        for (int a = 0; a < activeSlots.Count; a++)
                        {
                            byte s = activeSlots[a];
                            int near = CountNearbyOwnedStructuresLocked(cc.Cell, s, allEntities);
                            if (near > bestNear || (near == bestNear && s < bestSlot))
                            {
                                bestNear = near;
                                bestSlot = s;
                            }
                        }
                        resolved = bestSlot;
                        matchReason = bestNear > 0 ? "nearby-structures(extra)" : "active-slot-fallback";
                    }

                    if (resolved >= 1 && resolved <= 3)
                    {
                        _entityOwners[cc.ID] = resolved;
                        _lastKnownCcCells[resolved] = cc.Cell;
                        ccsByOwner[resolved].Add(cc);
                        missingSlots.Remove(resolved);
                        repaired.Add((cc, prevOwner, resolved, matchReason ?? "repaired"));
                    }
                }

                // Case B: Recover a non-exiled slot with 0 alive CCs when another slot holds >=2 alive CCs
                // (repairs corrupted saves where a teammate accidentally absorbed the player's CC).
                for (int mi = 0; mi < missingSlots.Count; mi++)
                {
                    byte mPid = missingSlots[mi];
                    bool hasKnownMCell = _lastKnownCcCells.TryGetValue(mPid, out Point mCell);

                    DXEntity bestCc = null;
                    byte bestDupPid = 0;
                    int bestConfidence = 0; // 2 = exact known CC cell, 1 = strictly more nearby owned structures
                    int bestMargin = 0;
                    string bestMatchReason = null;

                    for (byte dupPid = 1; dupPid <= 3; dupPid++)
                    {
                        var dupList = ccsByOwner[dupPid];
                        if (dupList.Count < 2) continue;

                        bool hasKnownDupCell = _lastKnownCcCells.TryGetValue(dupPid, out Point dupCell);
                        for (int ci = 0; ci < dupList.Count; ci++)
                        {
                            var cc = dupList[ci];
                            if (TryGetExplicitTagOwner(cc) != 0) continue;

                            int confidence = 0;
                            int margin = 0;
                            string matchReason = null;

                            if (hasKnownMCell && mCell == cc.Cell && (!hasKnownDupCell || dupCell != cc.Cell))
                            {
                                confidence = 2;
                                margin = int.MaxValue;
                                matchReason = "dup-cc-known-cell";
                            }
                            else
                            {
                                int mNear = CountNearbyOwnedStructuresLocked(cc.Cell, mPid, allEntities);
                                int dNear = CountNearbyOwnedStructuresLocked(cc.Cell, dupPid, allEntities);
                                if (mNear > dNear && mNear > 0)
                                {
                                    // Ensure dupPid still retains at least one other CC that fits dupPid better or matches dupCell.
                                    bool dupRetainsOwnCc = false;
                                    for (int oi = 0; oi < dupList.Count; oi++)
                                    {
                                        if (oi == ci) continue;
                                        var other = dupList[oi];
                                        if (hasKnownDupCell && other.Cell == dupCell)
                                        {
                                            dupRetainsOwnCc = true;
                                            break;
                                        }
                                        int otherD = CountNearbyOwnedStructuresLocked(other.Cell, dupPid, allEntities);
                                        int otherM = CountNearbyOwnedStructuresLocked(other.Cell, mPid, allEntities);
                                        if (otherD >= otherM)
                                        {
                                            dupRetainsOwnCc = true;
                                            break;
                                        }
                                    }
                                    if (dupRetainsOwnCc)
                                    {
                                        confidence = 1;
                                        margin = mNear - dNear;
                                        matchReason = $"dup-cc-nearby-structures({mNear}>{dNear})";
                                    }
                                }
                            }

                            if (confidence > bestConfidence
                                || (confidence == bestConfidence && confidence > 0 && margin > bestMargin)
                                || (confidence == bestConfidence && confidence > 0 && margin == bestMargin && (bestCc == null || cc.ID < bestCc.ID)))
                            {
                                bestConfidence = confidence;
                                bestMargin = margin;
                                bestCc = cc;
                                bestDupPid = dupPid;
                                bestMatchReason = matchReason;
                            }
                        }
                    }

                    if (bestCc != null && bestDupPid != 0)
                    {
                        _entityOwners[bestCc.ID] = mPid;
                        _lastKnownCcCells[mPid] = bestCc.Cell;
                        ccsByOwner[bestDupPid].Remove(bestCc);
                        ccsByOwner[mPid].Add(bestCc);
                        repaired.Add((bestCc, bestDupPid, mPid, bestMatchReason ?? "dup-cc-repaired"));
                    }
                }
            }

            if (repaired.Count == 0) return 0;

            byte localId = CommandInterceptor.LocalPlayerId;
            for (int i = 0; i < repaired.Count; i++)
            {
                var r = repaired[i];
                GameBridge.RefreshEntityFactionColor(r.Cc, GetPlayerColor(r.NewOwner));
                GameBridge.EnsureCanonicalCommandableCacheForType(r.Cc.GetType());
                if (r.NewOwner == localId)
                    GameBridge.SetLevelSysCurrentCommandCenter(r.Cc);
                ModLogger.Warn($"[FactionOwnership] Repaired alive CommandCenter ID={r.Cc.ID} at ({r.Cc.CellX},{r.Cc.CellY}): P{r.PrevOwner} -> P{r.NewOwner} (reason={reason}, match={r.MatchReason}, tick={tick}).");
            }
            GameBridge.InvalidateCommandCenterCache();
            GameBridge.RefreshMinimapEntitiesLayer();
            if (FactionContextManager.IsInitialized && !TABCoopMod.Determinism.LockstepClock.LoadingLevel)
                FactionContextManager.RecalculateAllFactions();
            return repaired.Count;
        }

        private static int _totalHealedUnowned;
        public static int TotalHealedUnownedEntities => _totalHealedUnowned;
        public static double LastAuditMaxMs;
        private static int _lastSlowAuditLogTick = int.MinValue / 2;

        public const int AuditShardCount = 4;
        public const int AuditFullScanThreshold = 4096;
        public const int AuditIntervalTicks = 30;

        // Lock-free copy-on-write per-Type verdict cache: the audit walks thousands of live entities
        // (zombies, scenery, projectiles included), so the hot path must avoid Monitor locks, reflection,
        // and team lookups.
        private static readonly object _healableTypeCacheWriteLock = new object();
        private static volatile Dictionary<Type, bool> _healableTypeCache = new Dictionary<Type, bool>();

        private static bool IsHealableOwnerlessType(DXEntity ent)
        {
            Type t = ent.GetType();
            if (t == typeof(DXEntity))
                return false;

            var cache = _healableTypeCache;
            if (cache.TryGetValue(t, out bool cached))
                return cached;

            bool result = !GameBridge.IsColonistType(t)
                && !GameBridge.IsZombieType(t)
                && (GameBridge.IsStructureType(t)
                    || (GameBridge.TypeBuilding != null && GameBridge.TypeBuilding.IsAssignableFrom(t))
                    || GameBridge.IsUnitEntity(ent));

            lock (_healableTypeCacheWriteLock)
            {
                var current = _healableTypeCache;
                if (current.TryGetValue(t, out bool existing))
                    return existing;
                var next = new Dictionary<Type, bool>(current.Count + 1);
                foreach (var kv in current)
                    next[kv.Key] = kv.Value;
                next[t] = result;
                _healableTypeCache = next;
            }
            return result;
        }

        /// <summary>
        /// Computes a stateless, deterministic contiguous slice [start, end) for the periodic
        /// ownership audit so large late-game entity tables are spread across AuditShardCount
        /// audit cycles identically on every peer (zero cursor drift across snapshot reloads).
        /// Small tables (&lt;= AuditFullScanThreshold) scan in full in a single pass.
        /// </summary>
        internal static void ComputeAuditSlice(int tick, int entityCount, out int start, out int end)
        {
            if (entityCount <= 0)
            {
                start = 0;
                end = 0;
                return;
            }
            if (entityCount <= AuditFullScanThreshold)
            {
                start = 0;
                end = entityCount;
                return;
            }
            int bucket = tick / AuditIntervalTicks;
            int shardIdx = ((bucket % AuditShardCount) + AuditShardCount) % AuditShardCount;
            start = (int)(((long)entityCount * shardIdx) / AuditShardCount);
            end = (int)(((long)entityCount * (shardIdx + 1)) / AuditShardCount);
        }

        /// <summary>
        /// Deterministic self-heal for a live, registered player structure/unit that has no entry in
        /// _entityOwners (a lost entry makes CanPlayerControl reject repair/demolish/train/select for
        /// everyone and CNeutralJoinable never re-claims player entities). Prefers the exact builder recorded
        /// in the per-instance owner table, then falls back to the nearest alive tracked CommandCenter
        /// (ties broken by lowest player id). Returns the assigned owner, or 0 if nothing could be assigned.
        /// </summary>
        public static byte TryHealUnownedEntity(DXEntity ent, List<(DXEntity Cc, byte PlayerId)> ccOwners = null)
        {
            if (ent == null || ent.Disposed || ent.ID == 0UL || (ent.ID & 0x8000000000000000UL) != 0)
                return 0;
            if (ent.CellX < 0 || ent.CellY < 0) return 0;
            if (!IsHealableOwnerlessType(ent) || !GameBridge.IsPlayerEntity(ent)) return 0;
            // CommandCenter ownership is authoritative from init / pending slots / exile handover only;
            // a destroyed CC is deliberately removed from the table and must never be resurrected here.
            if (GameBridge.IsCommandCenter(ent) || (!GameBridge.IsEntityAlive(ent) && !GameBridge.IsBuildingBeingBuilt(ent))) return 0;

            byte owner;
            lock (_sync)
            {
                if (_entityOwners.TryGetValue(ent.ID, out byte existing) && existing >= 1 && existing <= 3)
                    return 0;
                owner = _pendingInstanceOwners.TryGetValue(ent, out var box) ? box.Owner : (byte)0;
            }

            if (owner < 1 || owner > 3)
            {
                owner = 0;
                if (ccOwners == null)
                {
                    ccOwners = new List<(DXEntity Cc, byte PlayerId)>(4);
                    var ccs = GameBridge.GetAllCommandCenters(aliveOnly: true);
                    lock (_sync)
                    {
                        for (int i = 0; i < ccs.Count; i++)
                        {
                            if (_entityOwners.TryGetValue(ccs[i].ID, out byte pid) && pid >= 1 && pid <= 3)
                                ccOwners.Add((ccs[i], pid));
                        }
                    }
                }
                long bestDistSq = long.MaxValue;
                for (int i = 0; i < ccOwners.Count; i++)
                {
                    var entry = ccOwners[i];
                    long dx = ent.CellX - entry.Cc.CellX;
                    long dy = ent.CellY - entry.Cc.CellY;
                    long distSq = dx * dx + dy * dy;
                    if (distSq < bestDistSq || (distSq == bestDistSq && entry.PlayerId < owner))
                    {
                        bestDistSq = distSq;
                        owner = entry.PlayerId;
                    }
                }
            }

            if (owner < 1 || owner > 3) return 0;
            lock (_sync)
            {
                if (_entityOwners.ContainsKey(ent.ID)) return 0;
                _entityOwners[ent.ID] = owner;
            }
            _totalHealedUnowned++;
            GameBridge.RefreshEntityFactionColor(ent, GetPlayerColor(owner));
            GameBridge.EnsureCanonicalCommandableCacheForType(ent.GetType());
            return owner;
        }

        /// <summary>
        /// Periodic lockstep audit (called from the simulation tick on every peer at the same tick):
        /// heals every player structure/unit that lost its owner entry, so the state stays identical and
        /// StateHasher's ownership digest remains aligned.
        /// </summary>
        public static int AuditAndHealUnownedEntities(int tick)
        {
            if (!IsInitialized || !CoopSessionManager.IsMultiFactionActive || TABCoopMod.Determinism.LockstepClock.LoadingLevel)
                return 0;
            int repairedCcs = RepairAliveCommandCenterOwners("AuditAndHealUnownedEntities", tick);
            var game = DXGame.Current;
            var entities = GameBridge.GetEntitiesList(game);
            if (entities == null || entities.Count == 0) return repairedCcs;

            var ccs = GameBridge.GetAllCommandCenters(aliveOnly: true);
            if (ccs.Count == 0) return repairedCcs;
            var ccOwners = new List<(DXEntity Cc, byte PlayerId)>(ccs.Count);
            lock (_sync)
            {
                for (int i = 0; i < ccs.Count; i++)
                {
                    if (_entityOwners.TryGetValue(ccs[i].ID, out byte pid) && pid >= 1 && pid <= 3)
                        ccOwners.Add((ccs[i], pid));
                }
            }
            if (ccOwners.Count == 0) return repairedCcs;

            ComputeAuditSlice(tick, entities.Count, out int start, out int end);
            long auditStart = System.Diagnostics.Stopwatch.GetTimestamp();
            int healed = 0;
            for (int i = start; i < end; i++)
            {
                var ent = entities[i];
                if (ent == null || ent.Disposed || ent.ID == 0UL || (ent.ID & 0x8000000000000000UL) != 0) continue;
                if (!IsHealableOwnerlessType(ent)) continue;
                byte assigned = TryHealUnownedEntity(ent, ccOwners);
                if (assigned == 0) continue;
                healed++;
                if (healed <= 8)
                    ModLogger.Warn($"[FactionOwnership] Audit healed ownerless {ent.GetType().Name} (ID={ent.ID}) at ({ent.CellX},{ent.CellY}) -> P{assigned} @tick {tick}.");
            }

            double auditMs = (System.Diagnostics.Stopwatch.GetTimestamp() - auditStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (auditMs > LastAuditMaxMs) LastAuditMaxMs = auditMs;
            if (auditMs >= 3.0 && tick - _lastSlowAuditLogTick >= 900)
            {
                _lastSlowAuditLogTick = tick;
                ModLogger.Warn($"[FactionOwnership] Ownership audit took {auditMs:F2}ms over slice [{start}..{end})/{entities.Count} entities @tick {tick} (peak {LastAuditMaxMs:F2}ms).");
            }
            if (healed > 0)
            {
                ModLogger.Warn($"[FactionOwnership] Audit @tick {tick}: restored owner for {healed} ownerless player entity/entities (lifetime total {_totalHealedUnowned}).");
                if (FactionContextManager.IsInitialized)
                    FactionContextManager.RecalculateAllFactions();
                GameBridge.InvalidateCommandCenterCache();
            }
            return repairedCcs + healed;
        }

        public static void Reset(bool preservePendingGeneration = false)
        {
            lock (_sync)
            {
                _entityOwners.Clear();
                _exiledPlayers.Clear();
                _hasExiledPlayers = false;
                _handledDestroyedCcIds.Clear();
                _lastKnownCcCells.Clear();
                _fallenCcAreas.Clear();
                RebuildFallenCcAreaSnapshotLocked();
                _subSwarmEventTargets.Clear();
                _zombieSwarmTargets.Clear();
                _pendingCcInfectionSyncTicks.Clear();
                _infectedOriginOwners.Clear();
                _hasInfectedOriginOwners = false;
                _fallenOriginBuildings.Clear();
                _slotBindings.Clear();
                _totalHealedUnowned = 0;
                _lastCcDiagLogTimestamp = 0;
                lock (_loggedOwnerlessRejections) _loggedOwnerlessRejections.Clear();
                _pendingInstanceOwners = new System.Runtime.CompilerServices.ConditionalWeakTable<DXEntity, OwnerBox>();
                ActivePlayerCount = 0;
                IsInitialized = false;
                bool keepPending = preservePendingGeneration && (_pendingCcOwners.Count > 0 || _pendingModCreatedGeneration);
                if (!keepPending)
                {
                    _pendingCcOwners.Clear();
                    _pendingModCreatedGeneration = false;
                    _pendingModCreatedMode = CoopGameMode.Archon;
                    _pendingModCreatedPreset = CoopBalancePreset.Vanilla;
                    IsModCreatedLevel = false;
                    ActiveSpawnMode = MultiFactionSpawnMode.Separated;
                    ActiveMutationTendency = MutationTendency.Balanced;
                    ActiveBalancePreset = CoopBalancePreset.Vanilla;
                    ArchonCreatedPlayerCount = 2;
                    ActiveZombiePopPercent = 100;
                    ActiveMapSeed = 0;
                }
                else
                {
                    IsModCreatedLevel = true;
                }
            }
            GameBridge.LocalEntityControlFilter = null;
            GameBridge.InvalidateCommandCenterCache();
            FactionContextManager.Reset();
            WonderCrowdfundManager.Reset();
            MultiWaveSwarmContext.Reset();
            CoopTechManager.Reset();
            GameBridge.ResetFinalSwarmTriggerCache();
            GameBridge.SetZeroFeeMayorActive(false);
        }

        public static void SetGeneratedMapMetadata(
            MultiFactionSpawnMode spawnMode,
            MutationTendency tendency,
            int mapSeed,
            int corridorsCarved = 0,
            bool closeDoomQuotaRolled = false,
            bool closeDoomExempted = false,
            double exemptedDoomEdgeDist = -1.0,
            int rerollCount = 0,
            CoopBalancePreset balancePreset = CoopBalancePreset.Balanced,
            ushort zombiePopPercent = 100,
            byte archonPlayerCount = 2)
        {
            lock (_sync)
            {
                ActiveSpawnMode = spawnMode;
                ActiveMutationTendency = tendency;
                ActiveBalancePreset = balancePreset;
                ArchonCreatedPlayerCount = (byte)Math.Max(2, Math.Min(3, (int)archonPlayerCount));
                ActiveZombiePopPercent = zombiePopPercent > 0 ? zombiePopPercent : (ushort)100;
                ActiveMapSeed = mapSeed;
                LastGenCorridorsCarved = corridorsCarved;
                LastGenCloseDoomQuotaRolled = closeDoomQuotaRolled;
                LastGenCloseDoomExempted = closeDoomExempted;
                LastGenExemptedDoomEdgeDist = exemptedDoomEdgeDist;
                LastGenRerollCount = rerollCount;
            }
        }

        public static void SetSubSwarmEventTarget(ulong eventRequestId, byte targetPlayerId)
        {
            if (eventRequestId == 0UL || targetPlayerId == 0) return;
            lock (_sync)
            {
                _subSwarmEventTargets[eventRequestId] = targetPlayerId;
            }
        }

        public static byte GetSubSwarmEventTarget(ulong eventRequestId)
        {
            if (eventRequestId == 0UL) return 0;
            lock (_sync)
            {
                return _subSwarmEventTargets.TryGetValue(eventRequestId, out byte pid) ? pid : (byte)0;
            }
        }

        public static void ClearSubSwarmEventTarget(ulong eventRequestId)
        {
            if (eventRequestId == 0UL) return;
            lock (_sync)
            {
                _subSwarmEventTargets.Remove(eventRequestId);
            }
        }

        public static void SetZombieSwarmTarget(ulong zombieEntityId, byte targetPlayerId)
        {
            if (zombieEntityId == 0UL || targetPlayerId == 0) return;
            lock (_sync)
            {
                _zombieSwarmTargets[zombieEntityId] = targetPlayerId;
            }
        }

        internal static byte GetZombieSwarmTarget(ulong zombieEntityId)
        {
            if (zombieEntityId == 0UL) return 0;
            lock (_sync)
            {
                return _zombieSwarmTargets.TryGetValue(zombieEntityId, out byte pid) ? pid : (byte)0;
            }
        }

        internal static void ReassignZombieSwarmTargetIfPresent(ulong zombieEntityId, byte nextOwner)
        {
            if (zombieEntityId == 0UL || nextOwner < 1 || nextOwner > 3) return;
            lock (_sync)
            {
                if (_zombieSwarmTargets.ContainsKey(zombieEntityId))
                    _zombieSwarmTargets[zombieEntityId] = nextOwner;
            }
        }

        internal static bool TryMarkPendingCcInfectionSync(ulong ccId, int simTick)
        {
            if (ccId == 0UL) return false;
            lock (_sync)
            {
                if (_pendingCcInfectionSyncTicks.TryGetValue(ccId, out int prevTick))
                {
                    int age = simTick - prevTick;
                    if (age >= 0 && age < PendingCcInfectionSyncTimeoutTicks)
                        return false;
                }
                _pendingCcInfectionSyncTicks[ccId] = simTick;
                return true;
            }
        }

        internal static bool IsPendingCcInfectionSync(ulong ccId, int simTick)
        {
            if (ccId == 0UL) return false;
            lock (_sync)
            {
                if (!_pendingCcInfectionSyncTicks.TryGetValue(ccId, out int queuedTick))
                    return false;
                int age = simTick - queuedTick;
                if (simTick >= 0 && queuedTick >= 0 && (age < 0 || age >= PendingCcInfectionSyncTimeoutTicks))
                {
                    _pendingCcInfectionSyncTicks.Remove(ccId);
                    return false;
                }
                return true;
            }
        }

        internal static void ClearPendingCcInfectionSync(ulong ccId)
        {
            if (ccId == 0UL) return;
            lock (_sync)
            {
                _pendingCcInfectionSyncTicks.Remove(ccId);
            }
        }

        public static int TrackedInfectionZombieCount
        {
            get { lock (_sync) return _infectedOriginOwners.Count; }
        }

        public static void RegisterInfectionSpawnedZombie(ulong zombieEntityId, byte originPlayerId)
        {
            if (zombieEntityId == 0UL || (zombieEntityId & 0x8000000000000000UL) != 0UL)
                return;
            if (originPlayerId < 1 || originPlayerId > 3)
                return;

            lock (_sync)
            {
                _infectedOriginOwners[zombieEntityId] = originPlayerId;
                _hasInfectedOriginOwners = true;
            }
        }

        public static bool TryGetInfectedOriginOwner(ulong zombieEntityId, out byte originPlayerId)
        {
            originPlayerId = 0;
            if (zombieEntityId == 0UL || !_hasInfectedOriginOwners)
                return false;

            lock (_sync)
            {
                return _infectedOriginOwners.TryGetValue(zombieEntityId, out originPlayerId)
                    && originPlayerId >= 1
                    && originPlayerId <= 3;
            }
        }

        public static byte GetInfectionOriginOwnerForSpawner(DXEntity spawner)
        {
            if (spawner == null)
                return 0;

            ulong spawnerId = spawner.ID;
            if (spawnerId != 0UL)
            {
                lock (_sync)
                {
                    if (_fallenOriginBuildings.TryGetValue(spawnerId, out byte fallenBuilderPid)
                        && fallenBuilderPid >= 1
                        && fallenBuilderPid <= 3)
                    {
                        return fallenBuilderPid;
                    }

                    if (_entityOwners.TryGetValue(spawnerId, out byte ownerPid)
                        && ownerPid >= 1
                        && ownerPid <= 3)
                    {
                        return ownerPid;
                    }
                }
            }

            byte bound = GetBoundInstanceOwner(spawner);
            return bound >= 1 && bound <= 3 ? bound : (byte)0;
        }

        private static byte GetFallenPlayerSlotsMask(IReadOnlyList<DXEntity> healthyCcs)
        {
            if (!CoopSessionManager.IsMultiFactionActive
                || !IsInitialized
                || TABCoopMod.Determinism.LockstepClock.LoadingLevel)
            {
                return 0;
            }
            if (healthyCcs == null || healthyCcs.Count == 0)
                return 0;

            byte healthyMask = 0;
            byte exiledMask = 0;
            lock (_sync)
            {
                for (int i = 0; i < healthyCcs.Count; i++)
                {
                    DXEntity cc = healthyCcs[i];
                    if (cc == null || cc.Disposed) continue;
                    if (_entityOwners.TryGetValue(cc.ID, out byte ccOwner) && ccOwner >= 1 && ccOwner <= 3)
                        healthyMask |= (byte)(1 << ccOwner);
                }

                foreach (byte exiledPid in _exiledPlayers)
                {
                    if (exiledPid >= 1 && exiledPid <= 3)
                        exiledMask |= (byte)(1 << exiledPid);
                }
            }

            byte fallenMask = 0;
            for (byte pid = 1; pid <= 3; pid++)
            {
                byte bit = (byte)(1 << pid);
                if ((exiledMask & bit) != 0 || (healthyMask & bit) == 0)
                    fallenMask |= bit;
            }
            return fallenMask;
        }

        public static bool IsInfectionOriginBaseFallen(
            byte originPlayerId,
            IReadOnlyList<DXEntity> healthyCcs = null,
            bool useCachedFinalSwarm = true)
        {
            if (!CoopSessionManager.IsMultiFactionActive
                || !IsInitialized
                || TABCoopMod.Determinism.LockstepClock.LoadingLevel
                || !HasFallenBasesOrExiledPlayers)
            {
                return false;
            }
            if (originPlayerId < 1 || originPlayerId > 3)
                return false;

            bool finalSwarmTriggered = useCachedFinalSwarm
                ? GameBridge.HasTriggeredAllInfectedFinalSwarmCached()
                : GameBridge.HasTriggeredAllInfectedFinalSwarm();
            if (finalSwarmTriggered)
                return false;

            var ccs = healthyCcs ?? GameBridge.GetAliveCommandCentersCached();
            byte fallenMask = GetFallenPlayerSlotsMask(ccs);
            return (fallenMask & (1 << originPlayerId)) != 0;
        }

        public static bool ShouldDemoteInfectionOriginAtSpawn(byte originPlayerId)
        {
            return IsInfectionOriginBaseFallen(originPlayerId, healthyCcs: null, useCachedFinalSwarm: false);
        }

        public static bool TryDemoteFallenInfectionZombie(object bData, DXEntity zombie)
        {
            if (zombie == null
                || zombie.Disposed
                || !_hasInfectedOriginOwners
                || !HasFallenBasesOrExiledPlayers
                || !CoopSessionManager.IsMultiFactionActive)
            {
                return false;
            }

            if (!TryGetInfectedOriginOwner(zombie.ID, out byte originPid))
                return false;
            if (!IsInfectionOriginBaseFallen(originPid, healthyCcs: null, useCachedFinalSwarm: true))
                return false;

            object watcher = GameBridge.GetWatcherObject(zombie);
            DXEntity watchTarget = watcher != null ? GameBridge.GetWatcherTargetEntity(watcher) : null;
            bool watchIsFallen = watchTarget != null && IsCommandCenterFallenEntity(watchTarget);
            if (watchIsFallen)
                GameBridge.ClearWatcherTargetEntity(watcher);

            bool fightingLivingTarget = watchTarget != null && !watchIsFallen && GameBridge.IsEntityAlive(watchTarget);
            object movable = GameBridge.GetMovableObject(zombie);
            GameBridge.DemoteZombieToLocalRoaming(zombie, bData, movable, fightingLivingTarget);
            return true;
        }

        public static void InstallControlFilterIfNeeded()
        {
            if (CoopSessionManager.IsMultiFactionActive)
                GameBridge.LocalEntityControlFilter = entity => CanPlayerControl(CommandInterceptor.LocalPlayerId, entity);
            else
                GameBridge.LocalEntityControlFilter = null;
        }

        public static byte GetOwner(ulong entityId)
        {
            if (entityId == 0UL) return 0;
            lock (_sync)
            {
                return _entityOwners.TryGetValue(entityId, out byte pid) ? pid : (byte)0;
            }
        }

        public static byte GetOwner(DXEntity entity)
        {
            return entity == null ? (byte)0 : GetOwner(entity.ID);
        }

        public static void FillOwnersForEntities(List<DXEntity> entities, byte[] outOwners, int count)
        {
            if (entities == null || outOwners == null || count <= 0) return;
            int n = Math.Min(count, Math.Min(entities.Count, outOwners.Length));
            lock (_sync)
            {
                for (int i = 0; i < n; i++)
                {
                    var e = entities[i];
                    outOwners[i] = (e != null && _entityOwners.TryGetValue(e.ID, out byte pid)) ? pid : (byte)0;
                }
            }
        }

        public static void BindEntityInstanceOwner(DXEntity entity, byte playerId)
        {
            if (entity == null || playerId < 1 || playerId > 3)
                return;
            lock (_sync)
            {
                if (_pendingInstanceOwners.TryGetValue(entity, out var box))
                    box.Owner = playerId;
                else
                    _pendingInstanceOwners.Add(entity, new OwnerBox { Owner = playerId });
            }
            if (entity.ID != 0UL && (entity.ID & 0x8000000000000000UL) == 0)
                SetOwner(entity.ID, playerId);
        }

        public static byte GetBoundInstanceOwner(DXEntity entity)
        {
            if (entity == null) return 0;
            lock (_sync)
            {
                return _pendingInstanceOwners.TryGetValue(entity, out var box) ? box.Owner : (byte)0;
            }
        }

        /// <summary>
        /// Strictly read-only owner lookup for local UI/audio/minimap filters.
        /// Never writes to _entityOwners so local-only toggles cannot diverge ownership hashes across peers.
        /// </summary>
        public static byte PeekOwnerReadOnly(DXEntity entity)
        {
            if (entity == null) return 0;
            byte owner = GetOwner(entity.ID);
            if (owner != 0) return owner;
            owner = GetBoundInstanceOwner(entity);
            if (owner != 0) return owner;
            owner = Patches.FactionSpawnContext.ActiveSpawningOwner;
            return (owner >= 1 && owner <= 3) ? owner : (byte)0;
        }

        /// <summary>
        /// Preserves the entity's authoritative owner in the weak per-instance table before ID removal
        /// so deferred post-Dispose callbacks (such as InvokeOnStartFrame -> RemoveFromScene ->
        /// Building.OnSceneRemoved decrementing researched technologies) still resolve the exact owner
        /// even after Disposed == true and _entityOwners[entity.ID] has been cleaned up.
        /// </summary>
        public static void RememberInstanceOwnerBeforeDispose(DXEntity entity)
        {
            if (entity == null) return;
            byte owner = GetOwner(entity.ID);
            if (owner == 0) return;
            lock (_sync)
            {
                if (_pendingInstanceOwners.TryGetValue(entity, out var box))
                    box.Owner = owner;
                else
                    _pendingInstanceOwners.Add(entity, new OwnerBox { Owner = owner });
            }
        }

        /// <summary>
        /// Resolves faction ownership for callbacks that legitimately fire while entity.Disposed == true
        /// (notably Building.OnSceneRemoved queued on PostMethods_OnStartFrame by DXEntity.Dispose).
        /// </summary>
        public static byte ResolveOwnerAllowingDisposed(DXEntity entity)
        {
            if (entity == null) return 0;
            byte owner = GetOwner(entity.ID);
            if (owner != 0) return owner;

            owner = GetBoundInstanceOwner(entity);
            if (owner != 0) return owner;

            if (!entity.Disposed)
                return ResolveOrAssignOwner(entity);

            if (IsInitialized && GameBridge.IsPlayerEntity(entity))
            {
                var ccs = GameBridge.GetAllCommandCenters(aliveOnly: true);
                byte bestPid = 0;
                long bestDistSq = long.MaxValue;
                for (int i = 0; i < ccs.Count; i++)
                {
                    var cc = ccs[i];
                    byte ccPid = GetOwner(cc.ID);
                    if (ccPid == 0) continue;
                    long dx = entity.CellX - cc.CellX;
                    long dy = entity.CellY - cc.CellY;
                    long distSq = dx * dx + dy * dy;
                    if (distSq < bestDistSq || (distSq == bestDistSq && ccPid < bestPid))
                    {
                        bestDistSq = distSq;
                        bestPid = ccPid;
                    }
                }
                return bestPid;
            }
            return 0;
        }

        /// <summary>
        /// Resolves the authoritative faction owner for an entity, falling back to bound instance
        /// ownership, active spawn/command context, or nearest alive CommandCenter and persisting
        /// that ownership for player entities so an unattributed entity never mutates another player's ledger.
        /// </summary>
        public static byte ResolveOrAssignOwner(DXEntity entity)
        {
            if (entity == null || entity.Disposed) return 0;
            byte owner = GetOwner(entity.ID);
            if (owner != 0) return owner;

            // CommandCenter ownership must NEVER be inferred from an unrelated ActiveCommandPlayerId,
            // ActiveSpawningOwner, or proximity to a teammate's CommandCenter.
            if (GameBridge.IsCommandCenter(entity))
            {
                return ResolveUnownedCommandCenterOwner(entity);
            }

            owner = GetBoundInstanceOwner(entity);
            if (owner == 0 && Patches.FactionSpawnContext.ActiveSpawningOwner != 0)
                owner = Patches.FactionSpawnContext.ActiveSpawningOwner;
            else if (owner == 0 && Commands.CommandExecutor.ActiveCommandPlayerId != 0)
                owner = Commands.CommandExecutor.ActiveCommandPlayerId;

            bool usedGeographyFallback = false;
            if (owner == 0 && IsInitialized && GameBridge.IsPlayerEntity(entity))
            {
                // Unplaced local UI placement previews / template clones (e.g. (-999,-999) or (0,0) not
                // registered in DXGame.Current) belong to the local hovering player and must never fall back
                // to nearest-CC geography or pollute synced _entityOwners.
                var game = DXGame.Current;
                if ((entity.ID & 0x8000000000000000UL) != 0
                    || entity.CellX < 0 || entity.CellY < 0
                    || (game != null && !ReferenceEquals(game.GetEntityByID(entity.ID), entity)))
                {
                    return Patches.CommandInterceptor.LocalPlayerId;
                }

                var ccs = GameBridge.GetAllCommandCenters(aliveOnly: true);
                byte bestPid = 0;
                long bestDistSq = long.MaxValue;
                for (int i = 0; i < ccs.Count; i++)
                {
                    var cc = ccs[i];
                    byte ccPid = GetOwner(cc.ID);
                    if (ccPid == 0) continue;
                    long dx = entity.CellX - cc.CellX;
                    long dy = entity.CellY - cc.CellY;
                    long distSq = dx * dx + dy * dy;
                    if (distSq < bestDistSq || (distSq == bestDistSq && ccPid < bestPid))
                    {
                        bestDistSq = distSq;
                        bestPid = ccPid;
                    }
                }
                owner = bestPid;
                usedGeographyFallback = owner != 0;
            }

            if (owner != 0 && (entity.ID & 0x8000000000000000UL) == 0 && GameBridge.IsPlayerEntity(entity))
            {
                SetOwner(entity.ID, owner);
                if (usedGeographyFallback && (DXGame.Current?.IAIterationInt ?? 0) > 5)
                {
                    ModLogger.Info($"[FactionOwnership] Fallback-assigned unattributed entity {entity.GetType().Name} (ID={entity.ID}) at ({entity.CellX},{entity.CellY}) to nearest CC P{owner}.");
                }
            }

            return owner;
        }

        private static byte ResolveUnownedCommandCenterOwner(DXEntity cc)
        {
            if (cc == null || cc.Disposed) return 0;

            bool isPreview = (cc.ID & 0x8000000000000000UL) != 0 || cc.CellX < 0 || cc.CellY < 0;
            if (isPreview)
            {
                byte boundPreview = GetBoundInstanceOwner(cc);
                return boundPreview != 0 ? boundPreview : Patches.CommandInterceptor.LocalPlayerId;
            }

            var game = DXGame.Current;
            if (game != null && !ReferenceEquals(game.GetEntityByID(cc.ID), cc))
                return GetBoundInstanceOwner(cc);

            bool alreadyDestroyed;
            lock (_sync) alreadyDestroyed = _handledDestroyedCcIds.Contains(cc.ID);
            if (alreadyDestroyed || !GameBridge.IsEntityAlive(cc))
                return GetBoundInstanceOwner(cc);

            if (IsInitialized && GameBridge.IsPlayerEntity(cc))
            {
                if (game != null)
                {
                    RepairAliveCommandCenterOwners("ResolveOrAssignOwner", game.IAIterationInt);
                }
                else
                {
                    // Offline/unit-test path without a live DXGame.Current: still deterministically
                    // repair using the single CC and persisted _lastKnownCcCells / bound owner.
                    RepairAliveCommandCenterOwnersCore(new[] { cc }, null, "ResolveOrAssignOwner");
                }
                byte healed = GetOwner(cc.ID);
                if (healed != 0) return healed;
            }

            return GetBoundInstanceOwner(cc);
        }

        public static void SetOwner(ulong entityId, byte playerId)
        {
            if (entityId == 0UL || (entityId & 0x8000000000000000UL) != 0)
                return;
            byte prevOwner;
            lock (_sync)
            {
                _entityOwners.TryGetValue(entityId, out prevOwner);
                if (playerId == 0)
                    _entityOwners.Remove(entityId);
                else
                    _entityOwners[entityId] = playerId;
            }
            if (CoopSessionManager.IsMultiFactionActive)
            {
                var ent = DXGame.Current?.GetEntityByID(entityId);
                if (ent != null)
                {
                    if (prevOwner != playerId && IsInitialized && !TABCoopMod.Determinism.LockstepClock.LoadingLevel && GameBridge.IsCommandCenter(ent))
                    {
                        ModLogger.Warn($"[FactionOwnership] CommandCenter ID={entityId} at ({ent.CellX},{ent.CellY}) owner changed P{prevOwner} -> P{playerId} (alive={GameBridge.IsEntityAlive(ent)}, infected={GameBridge.IsBuildingInfected(ent)}, disposed={ent.Disposed}, tick={DXGame.Current?.IAIterationInt ?? -1}, cmdP={Commands.CommandExecutor.ActiveCommandPlayerId}, spawnP={Patches.FactionSpawnContext.ActiveSpawningOwner}).");
                    }
                    if (playerId >= 1 && playerId <= 3)
                        GameBridge.RefreshEntityFactionColor(ent, GetPlayerColor(playerId));
                }
            }
        }

        public static void RemoveEntity(ulong entityId)
        {
            if (entityId == 0UL) return;
            byte prevOwner;
            bool alreadyHandledDestroyed;
            lock (_sync)
            {
                _entityOwners.TryGetValue(entityId, out prevOwner);
                alreadyHandledDestroyed = _handledDestroyedCcIds.Contains(entityId);
                _entityOwners.Remove(entityId);
                _zombieSwarmTargets.Remove(entityId);
                if (_infectedOriginOwners.Remove(entityId))
                    _hasInfectedOriginOwners = _infectedOriginOwners.Count > 0;
                _fallenOriginBuildings.Remove(entityId);
            }
            if (prevOwner != 0 && !alreadyHandledDestroyed && CoopSessionManager.IsMultiFactionActive && IsInitialized && !TABCoopMod.Determinism.LockstepClock.LoadingLevel)
            {
                var ent = DXGame.Current?.GetEntityByID(entityId);
                if (ent != null && GameBridge.IsCommandCenter(ent))
                {
                    ModLogger.Warn($"[FactionOwnership] CommandCenter ID={entityId} at ({ent.CellX},{ent.CellY}) removed from _entityOwners (prevOwner=P{prevOwner}, alive={GameBridge.IsEntityAlive(ent)}, infected={GameBridge.IsBuildingInfected(ent)}, disposed={ent.Disposed}, inScene={ent.InScene}, tick={DXGame.Current?.IAIterationInt ?? -1}, thread={System.Threading.Thread.CurrentThread.ManagedThreadId}).");
                }
            }
        }

        public static bool IsExiled(byte playerId)
        {
            if (playerId == 0) return false;
            lock (_sync)
            {
                return _exiledPlayers.Contains(playerId);
            }
        }

        public static bool CanPlayerControl(byte playerId, DXEntity entity)
        {
            if (!CoopSessionManager.IsMultiFactionActive)
                return true;
            if (entity == null || entity.Disposed || playerId == 0)
                return false;
            if (IsExiled(playerId))
                return false;
            if (!GameBridge.IsPlayerEntity(entity))
                return false;

            byte owner = GetOwner(entity.ID);
            if (owner == 0)
                NoteOwnerlessControlRejection(entity, playerId);
            return owner == playerId;
        }

        private static readonly HashSet<ulong> _loggedOwnerlessRejections = new HashSet<ulong>();

        private static void NoteOwnerlessControlRejection(DXEntity entity, byte playerId)
        {
            if ((entity.ID & 0x8000000000000000UL) != 0) return;
            bool first;
            lock (_loggedOwnerlessRejections)
            {
                if (_loggedOwnerlessRejections.Count >= 128) return;
                first = _loggedOwnerlessRejections.Add(entity.ID);
            }
            if (first)
                ModLogger.Warn($"[FactionOwnership] Control rejected for P{playerId}: {entity.GetType().Name} (ID={entity.ID}) at ({entity.CellX},{entity.CellY}) has NO owner entry (audit will restore within ~1s).");
        }

        public static bool CanLocalPlayerSelect(DXEntity entity)
        {
            if (!CoopSessionManager.IsMultiFactionActive)
                return true;
            if (entity == null || entity.Disposed)
                return false;
            if (!GameBridge.IsPlayerEntity(entity))
                return true; // Allow inspecting zombies/neutral ruins, just like vanilla.

            byte localId = CommandInterceptor.LocalPlayerId;
            if (localId == 0 || IsExiled(localId))
                return false;

            byte owner = GetOwner(entity.ID);
            if (owner == localId)
                return true;
            return CoopSharedInnStore.CanPlayerAccessMercenaryShop(localId, entity);
        }

        public static int CountAliveCommandCenters()
        {
            return GameBridge.GetAllCommandCenters(aliveOnly: true).Count;
        }

        public static DXEntity GetPrimaryCommandCenterForPlayer(byte playerId)
        {
            var ccs = GameBridge.GetAllCommandCenters(aliveOnly: true);
            for (int i = 0; i < ccs.Count; i++)
            {
                if (GetOwner(ccs[i].ID) == playerId)
                    return ccs[i];
            }
            if (CoopSessionManager.IsMultiFactionActive)
            {
                var allCcs = GameBridge.GetAllCommandCenters(aliveOnly: false);
                for (int i = 0; i < allCcs.Count; i++)
                {
                    var cc = allCcs[i];
                    if (cc != null && !cc.Disposed && GameBridge.IsEntityAlive(cc) && GetOwner(cc.ID) == playerId)
                        return cc;
                }
                return null;
            }
            return ccs.Count > 0 ? ccs[0] : null;
        }

        public static bool HasHealthyCommandCenterForPlayer(byte playerId)
        {
            if (playerId == 0) return false;
            var ccs = GameBridge.GetAllCommandCenters(aliveOnly: true);
            for (int i = 0; i < ccs.Count; i++)
            {
                if (GetOwner(ccs[i].ID) == playerId)
                    return true;
            }
            return false;
        }

        public static bool HasInfectedCommandCenterForPlayer(byte playerId)
        {
            if (playerId == 0) return false;
            var allCcs = GameBridge.GetAllCommandCenters(aliveOnly: false);
            for (int i = 0; i < allCcs.Count; i++)
            {
                var cc = allCcs[i];
                if (cc != null && !cc.Disposed && GameBridge.IsEntityAlive(cc)
                    && GameBridge.IsBuildingInfected(cc) && GetOwner(cc.ID) == playerId)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Returns all participating faction slots (1..3) in sorted order, including players whose
        /// CommandCenter is currently infected or destroyed so periodic swarm stream count &amp; edges
        /// remain invariant across base infection, repair, or destruction.
        /// </summary>
        public static List<byte> GetSwarmParticipatingSlotsSorted()
        {
            var set = new SortedSet<byte>();
            lock (_sync)
            {
                foreach (byte pid in _slotBindings.Keys)
                    if (pid >= 1 && pid <= 3) set.Add(pid);
                foreach (byte pid in _exiledPlayers)
                    if (pid >= 1 && pid <= 3) set.Add(pid);
                foreach (byte pid in _lastKnownCcCells.Keys)
                    if (pid >= 1 && pid <= 3) set.Add(pid);
                foreach (byte owner in _entityOwners.Values)
                    if (owner >= 1 && owner <= 3) set.Add(owner);
            }
            if (set.Count == 0)
            {
                int cnt = Math.Max(1, Math.Min(3, (int)ActivePlayerCount));
                for (byte p = 1; p <= cnt; p++) set.Add(p);
            }
            return new List<byte>(set);
        }

        public static bool TryGetSwarmAnchorCellForPlayer(byte playerId, out Point cell)
        {
            cell = Point.Empty;
            if (playerId < 1 || playerId > 3) return false;

            // Check both healthy and infected live CommandCenters for this player first.
            DXEntity cc = GetPrimaryCommandCenterForPlayer(playerId);
            if (cc != null && !cc.Disposed)
            {
                cell = cc.Cell;
                lock (_sync) _lastKnownCcCells[playerId] = cell;
                return true;
            }

            lock (_sync)
            {
                if (_lastKnownCcCells.TryGetValue(playerId, out Point remembered))
                {
                    cell = remembered;
                    return true;
                }
            }
            return false;
        }

        public static List<DXEntity> GetAliveCommandCentersForPlayer(byte playerId)
        {
            var result = new List<DXEntity>();
            var ccs = GameBridge.GetAllCommandCenters(aliveOnly: true);
            for (int i = 0; i < ccs.Count; i++)
            {
                if (GetOwner(ccs[i].ID) == playerId)
                    result.Add(ccs[i]);
            }
            return result;
        }

        /// <summary>
        /// Deterministically assigns initial ownership for all CommandCenters and nearby player
        /// units/structures on a fresh Multi-Faction match.
        /// </summary>
        public static void AssignInitialOwnershipFromLevel(int playerCount, byte[] targetSlots = null)
        {
            byte[] occupiedSlots = targetSlots ?? CoopSessionManager.GetOccupiedFactionSlotsSorted();
            int count = Math.Max(1, Math.Min(3, Math.Max(playerCount, occupiedSlots?.Length ?? 0)));
            var ccs = GameBridge.GetAllCommandCenters(aliveOnly: true);
            var ccOwners = new List<(DXEntity Cc, byte PlayerId)>(ccs.Count);

            var assignOrder = new List<byte>(3);
            if (occupiedSlots != null)
            {
                for (int i = 0; i < occupiedSlots.Length; i++)
                {
                    byte s = occupiedSlots[i];
                    if (s >= 1 && s <= 3 && !assignOrder.Contains(s))
                        assignOrder.Add(s);
                }
            }
            for (byte s = 1; s <= 3; s++)
            {
                if (!assignOrder.Contains(s))
                    assignOrder.Add(s);
            }

            lock (_sync)
            {
                _entityOwners.Clear();
                _exiledPlayers.Clear();
                _handledDestroyedCcIds.Clear();
                _lastKnownCcCells.Clear();

                var usedPids = new HashSet<byte>();
                var assignedCcs = new byte[ccs.Count];
                for (int i = 0; i < ccs.Count; i++)
                {
                    if (_pendingCcOwners.TryGetValue(ccs[i].ID, out byte preferred)
                        && preferred >= 1 && preferred <= 3 && !usedPids.Contains(preferred))
                    {
                        assignedCcs[i] = preferred;
                        usedPids.Add(preferred);
                    }
                }
                _pendingCcOwners.Clear();

                int orderIdx = 0;
                for (int i = 0; i < ccs.Count; i++)
                {
                    byte pid = assignedCcs[i];
                    if (pid == 0)
                    {
                        while (orderIdx < assignOrder.Count && usedPids.Contains(assignOrder[orderIdx]))
                            orderIdx++;
                        pid = orderIdx < assignOrder.Count ? assignOrder[orderIdx++] : (assignOrder.Count > 0 ? assignOrder[0] : (byte)1);
                        usedPids.Add(pid);
                    }
                    _entityOwners[ccs[i].ID] = pid;
                    _lastKnownCcCells[pid] = ccs[i].Cell;
                    ccOwners.Add((ccs[i], pid));
                }

                ActivePlayerCount = (byte)Math.Max(count, Math.Min(3, usedPids.Count));

                var game = DXGame.Current;
                var entities = GameBridge.GetEntitiesList(game);
                if (entities != null)
                {
                    for (int i = 0; i < entities.Count; i++)
                    {
                        AssignEntityToNearestCcLocked(entities[i], ccOwners);
                    }
                }
                else if (game?.Entities != null)
                {
                    foreach (var ent in game.Entities)
                    {
                        AssignEntityToNearestCcLocked(ent, ccOwners);
                    }
                }

                // Apply explicit TABCOOP_OWNER_P1/P2/P3 overrides if tagged by a hand-crafted map author
                IEnumerable<DXEntity> scanList = entities != null ? (IEnumerable<DXEntity>)entities : game?.Entities;
                if (scanList != null)
                {
                    foreach (var ent in scanList)
                    {
                        if (ent == null || ent.Disposed) continue;
                        string nid = GameBridge.GetEntityNameId(ent);
                        if (string.IsNullOrEmpty(nid)) continue;
                        byte explicitSlot = 0;
                        if (string.Equals(nid, "TABCOOP_OWNER_P1", StringComparison.OrdinalIgnoreCase)) explicitSlot = 1;
                        else if (string.Equals(nid, "TABCOOP_OWNER_P2", StringComparison.OrdinalIgnoreCase)) explicitSlot = 2;
                        else if (string.Equals(nid, "TABCOOP_OWNER_P3", StringComparison.OrdinalIgnoreCase)) explicitSlot = 3;
                        if (explicitSlot != 0 && usedPids.Contains(explicitSlot))
                            _entityOwners[ent.ID] = explicitSlot;
                    }
                }

                IsInitialized = true;
            }

            InstallControlFilterIfNeeded();
            CaptureCurrentLobbySlotBindings(clearExisting: true);
            FactionContextManager.InitializeFromCurrentLevelState(ActivePlayerCount);
            WonderCrowdfundManager.Initialize(ActivePlayerCount);
            CustomMapAnalyzer.ApplyStartupGridMobilityIfEligible();
            GameBridge.SetZeroFeeMayorActive(CoopSessionManager.IsMultiFactionActive && !FactionContextManager.ZeroTransferFeeActive);
            RefreshAllTrackedEntityColors();
            ModLogger.Info($"[FactionOwnership] Initialized ownership for {count} players across {ccOwners.Count} CCs (tracked={TrackedEntityCount}).");
        }

        public static void RefreshAllTrackedEntityColors()
        {
            var game = DXGame.Current;
            if (game == null || !CoopSessionManager.IsMultiFactionActive) return;
            List<KeyValuePair<ulong, byte>> snapshot;
            lock (_sync) snapshot = _entityOwners.ToList();
            var healedTypes = new HashSet<Type>();
            for (int i = 0; i < snapshot.Count; i++)
            {
                var ent = game.GetEntityByID(snapshot[i].Key);
                if (ent != null && !ent.Disposed)
                {
                    GameBridge.RefreshEntityFactionColor(ent, GetPlayerColor(snapshot[i].Value));
                    if (healedTypes.Add(ent.GetType()))
                        GameBridge.EnsureCanonicalCommandableCacheForType(ent.GetType());
                }
            }
            if (snapshot.Count > 0)
                GameBridge.RefreshMinimapEntitiesLayer();
        }

        private static void AssignEntityToNearestCcLocked(DXEntity entity, List<(DXEntity Cc, byte PlayerId)> ccOwners)
        {
            if (entity == null || entity.Disposed) return;
            if ((entity.ID & 0x8000000000000000UL) != 0) return;
            if (_entityOwners.ContainsKey(entity.ID)) return;
            if (entity.GetType() == typeof(DXEntity) || GameBridge.IsColonistType(entity.GetType())) return;
            if (!GameBridge.IsPlayerEntity(entity)) return;
            // Never assign an unowned CommandCenter to a teammate's CommandCenter by proximity.
            if (GameBridge.IsCommandCenter(entity)) return;

            byte bestPid = 1;
            long bestDistSq = long.MaxValue;
            for (int i = 0; i < ccOwners.Count; i++)
            {
                var entry = ccOwners[i];
                long dx = entity.CellX - entry.Cc.CellX;
                long dy = entity.CellY - entry.Cc.CellY;
                long distSq = dx * dx + dy * dy;
                if (distSq < bestDistSq || (distSq == bestDistSq && entry.PlayerId < bestPid))
                {
                    bestDistSq = distSq;
                    bestPid = entry.PlayerId;
                }
            }

            _entityOwners[entity.ID] = bestPid;
        }

        /// <summary>
        /// Deterministic handler invoked on CLife death of a CommandCenter.
        /// Handles AllBasesLost exile + ownership handover vs AnyBaseLost team defeat.
        /// </summary>
        public static void HandleCommandCenterDestroyed(DXEntity destroyedCc)
        {
            if (destroyedCc == null || !CoopSessionManager.IsMultiFactionActive)
                return;

            lock (_sync)
            {
                if (destroyedCc.ID != 0UL && !_handledDestroyedCcIds.Add(destroyedCc.ID))
                    return;
            }

            byte deadOwner = GetOwner(destroyedCc.ID);
            if (deadOwner >= 1 && deadOwner <= 3)
            {
                lock (_sync)
                    _lastKnownCcCells[deadOwner] = destroyedCc.Cell;
            }
            RememberInstanceOwnerBeforeDispose(destroyedCc);
            RemoveEntity(destroyedCc.ID);

            var allCcs = GameBridge.GetAllCommandCenters(aliveOnly: true);
            var remaining = new List<DXEntity>(allCcs.Count);
            for (int i = 0; i < allCcs.Count; i++)
            {
                if (allCcs[i].ID != destroyedCc.ID)
                    remaining.Add(allCcs[i]);
            }

            if (remaining.Count == 0)
            {
                GameBridge.RefreshLevelStateCommandCenter(null);
                RedirectZombiesAwayFromFallenCommandCenter(destroyedCc);
                ModLogger.Info($"[FactionOwnership] Last CommandCenter destroyed (owner P{deadOwner}); team defeat imminent.");
                return;
            }

            // Keep ZXLevelState pointing to a valid surviving CC so Zombie stuck checks,
            // PickableItem drops, and fallback AI targets remain valid.
            GameBridge.RefreshLevelStateCommandCenter(remaining[0]);
            RedirectZombiesAwayFromFallenCommandCenter(destroyedCc);

            if (CoopSessionManager.DefeatRule == MultiFactionDefeatRule.AnyBaseLost)
            {
                ModLogger.Info($"[FactionOwnership] CommandCenter destroyed (owner P{deadOwner}) under AnyBaseLost rule; full team defeat triggered.");
                return;
            }

            if (deadOwner == 0)
                return;

            bool deadOwnerStillHasCc = false;
            for (int i = 0; i < remaining.Count; i++)
            {
                if (GetOwner(remaining[i].ID) == deadOwner)
                {
                    deadOwnerStillHasCc = true;
                    break;
                }
            }

            if (deadOwnerStillHasCc)
            {
                if (deadOwner == CommandInterceptor.LocalPlayerId)
                    GameBridge.SetLevelSysCurrentCommandCenter(GetPrimaryCommandCenterForPlayer(deadOwner));
                return;
            }

            // Pick surviving ally deterministically (lowest PlayerId with an alive CC).
            byte targetAllyId = 0;
            DXEntity targetAllyCc = null;
            for (int i = 0; i < remaining.Count; i++)
            {
                byte pid = GetOwner(remaining[i].ID);
                if (pid != 0 && pid != deadOwner && (targetAllyId == 0 || pid < targetAllyId))
                {
                    targetAllyId = pid;
                    targetAllyCc = remaining[i];
                }
            }
            if (targetAllyId == 0)
            {
                targetAllyId = 1;
                targetAllyCc = remaining[0];
            }

            var game = DXGame.Current;
            int transferred = 0;
            lock (_sync)
            {
                _exiledPlayers.Add(deadOwner);
                _hasExiledPlayers = _exiledPlayers.Count > 0;
                var keys = _entityOwners.Keys.ToList();
                for (int i = 0; i < keys.Count; i++)
                {
                    ulong eid = keys[i];
                    if (_entityOwners[eid] == deadOwner)
                    {
                        if (!_fallenOriginBuildings.ContainsKey(eid))
                        {
                            DXEntity ent = game?.GetEntityByID(eid);
                            if (ent != null && !ent.Disposed && GameBridge.IsStructureType(ent.GetType()))
                                _fallenOriginBuildings[eid] = deadOwner;
                        }
                        _entityOwners[eid] = targetAllyId;
                        transferred++;
                    }
                }
            }

            FactionContextManager.HandleExileHandover(deadOwner, targetAllyId);
            RefreshAllTrackedEntityColors();

            ModLogger.InfoImmediate($"[FactionOwnership] P{deadOwner} lost last CommandCenter -> EXILED; transferred {transferred} entities to P{targetAllyId}.");

            if (deadOwner == CommandInterceptor.LocalPlayerId)
            {
                GameBridge.UnselectAllEntities();
                GameBridge.SetLevelSysCurrentCommandCenter(targetAllyCc);
                GameBridge.NotifyLocalPlayerBannerAndSound(
                    Loc.F("cc.exiled_self", transferred, targetAllyId),
                    Color.OrangeRed,
                    5000);
            }
            else if (targetAllyId == CommandInterceptor.LocalPlayerId)
            {
                GameBridge.NotifyLocalPlayerBannerAndSound(
                    Loc.F("cc.exiled_receiver", deadOwner, transferred),
                    Color.Gold,
                    5000);
            }
            else
            {
                GameBridge.NotifyLocalPlayerBannerAndSound(
                    Loc.F("cc.exiled_other", deadOwner, targetAllyId),
                    Color.Orange,
                    4500);
            }
        }

        /// <summary>
        /// Applies a Host-authoritative CommandCenter lifecycle transition in lockstep:
        /// actionKind 1 = repairable infection, 2 = destruction + exile handover, 3 = repair completed.
        /// </summary>
        public static void ApplySyncedCommandCenterState(ulong ccId, byte actionKind, int syncedLife = 0)
        {
            if (ccId == 0UL || actionKind == 0)
                return;

            ClearPendingCcInfectionSync(ccId);

            bool prevApplying = IsApplyingSyncedCcState;
            IsApplyingSyncedCcState = true;
            try
            {
                DXEntity cc = DXGame.Current?.GetEntityByID(ccId);
                if (cc == null || cc.Disposed || !GameBridge.IsCommandCenter(cc))
                    return;

                switch (actionKind)
                {
                    case 1:
                        if (!GameBridge.IsBuildingInfected(cc)
                            || (GameBridge.TypeCInfected != null && GameBridge.FindComponent(cc, GameBridge.TypeCInfected) == null))
                        {
                            if (GameBridge.TrySetSyncedBuildingInfectionState(cc, true, syncedLife))
                            {
                                GameBridge.RebuildEnergyGridNow();
                                GameBridge.RefreshCommandPanel();
                            }
                        }
                        if (syncedLife > 0 && GameBridge.IsBuildingInfected(cc))
                            GameBridge.TrySetEntityLifeExact(cc, syncedLife);
                        break;

                    case 2:
                        GameBridge.TryCorrectLife(cc, 0, forceKill: true);
                        GameBridge.InvalidateCommandCenterCache();
                        HandleCommandCenterDestroyed(cc);
                        break;

                    case 3:
                        if (GameBridge.IsBuildingInfected(cc)
                            || (GameBridge.TypeCInfected != null && GameBridge.FindComponent(cc, GameBridge.TypeCInfected) != null))
                        {
                            GameBridge.TrySetSyncedBuildingInfectionState(cc, false);
                            GameBridge.TryCorrectLife(cc, 9999999, forceKill: false);
                            GameBridge.CompleteOrClearActiveCommandCenterRepair(cc);
                            GameBridge.HandleCommandCenterRepaired(cc);
                        }
                        else
                        {
                            GameBridge.CompleteOrClearActiveCommandCenterRepair(cc);
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[FactionOwnership] ApplySyncedCommandCenterState(ID={ccId}, kind={actionKind}, life={syncedLife}) failed: {ex.Message}");
            }
            finally
            {
                IsApplyingSyncedCcState = prevApplying;
            }
        }

        /// <summary>
        /// Deterministically chooses which alive CommandCenter a zombie / swarm should target.
        /// Distant swarm zombies (>35 cells from nearest CC) split evenly via ID % aliveCount.
        /// </summary>
        public static DXEntity PickTargetCommandCenterForZombie(DXEntity zombie, bool splitDistantById)
        {
            var ccs = GameBridge.GetAllCommandCenters(aliveOnly: true);
            byte assignedPid = 0;
            if (zombie != null)
            {
                lock (_sync)
                {
                    _zombieSwarmTargets.TryGetValue(zombie.ID, out assignedPid);
                }
            }
            return SelectTargetCommandCenterFromHealthyList(zombie, ccs, assignedPid, splitDistantById, GetOwner);
        }

        internal static DXEntity SelectTargetCommandCenterFromHealthyList(
            DXEntity zombie,
            IList<DXEntity> ccs,
            byte assignedPid,
            bool splitDistantById,
            Func<ulong, byte> ownerLookup)
        {
            if (ccs == null || ccs.Count == 0) return null;
            if (ccs.Count == 1) return ccs[0];
            if (zombie == null) return ccs[0];

            if (assignedPid != 0 && ownerLookup != null)
            {
                for (int i = 0; i < ccs.Count; i++)
                {
                    if (ownerLookup(ccs[i].ID) == assignedPid)
                        return ccs[i];
                }
            }

            int nearestIdx = SelectNearestCommandCenterIndex(zombie.CellX, zombie.CellY, ccs, ownerLookup);

            if (splitDistantById)
            {
                long dx0 = zombie.CellX - ccs[nearestIdx].CellX;
                long dy0 = zombie.CellY - ccs[nearestIdx].CellY;
                if (dx0 * dx0 + dy0 * dy0 > 35L * 35L)
                {
                    int slot = (int)(zombie.ID % (ulong)ccs.Count);
                    return ccs[slot];
                }
            }

            return ccs[nearestIdx];
        }

        /// <summary>
        /// Stage C (#51): Picks the nearest live CommandCenter, tie-breaking exact equidistant ties
        /// by lowest owning PlayerId (1..3, unowned=255) and then ascending CC Entity.ID.
        /// </summary>
        internal static int SelectNearestCommandCenterIndex(
            int zombieCellX,
            int zombieCellY,
            IList<DXEntity> ccs,
            Func<ulong, byte> ownerLookup)
        {
            if (ccs == null || ccs.Count == 0) return 0;
            int nearestIdx = 0;
            long bestDistSq = long.MaxValue;
            byte bestPid = byte.MaxValue;
            ulong bestId = ulong.MaxValue;

            for (int i = 0; i < ccs.Count; i++)
            {
                var cc = ccs[i];
                if (cc == null) continue;
                long dx = zombieCellX - cc.CellX;
                long dy = zombieCellY - cc.CellY;
                long distSq = dx * dx + dy * dy;
                byte pid = ownerLookup != null ? ownerLookup(cc.ID) : (byte)0;
                if (pid == 0) pid = byte.MaxValue;

                if (distSq < bestDistSq
                    || (distSq == bestDistSq && (pid < bestPid || (pid == bestPid && cc.ID < bestId))))
                {
                    bestDistSq = distSq;
                    bestPid = pid;
                    bestId = cc.ID;
                    nearestIdx = i;
                }
            }
            return nearestIdx;
        }

        private static Rectangle GetFallenCommandCenterFootprint(DXEntity cc)
        {
            if (cc == null) return Rectangle.Empty;
            Rectangle area = cc.CellArea;
            if (area.Width > 0 && area.Height > 0)
                return area;
            return new Rectangle(cc.CellX - 2, cc.CellY - 2, 5, 5);
        }

        private static bool IsPointNearArea(PointF point, Rectangle area, float marginCells)
        {
            if (area.Width <= 0 || area.Height <= 0) return false;
            return point.X >= area.Left - marginCells
                && point.X <= area.Right + marginCells
                && point.Y >= area.Top - marginCells
                && point.Y <= area.Bottom + marginCells;
        }

        private static bool IsPointOnAnyHealthyCommandCenter(PointF point, IReadOnlyList<DXEntity> healthyCcs, float marginCells)
        {
            if (healthyCcs == null) return false;
            for (int i = 0; i < healthyCcs.Count; i++)
            {
                DXEntity cc = healthyCcs[i];
                if (cc == null || cc.Disposed) continue;
                if (IsPointNearArea(point, GetFallenCommandCenterFootprint(cc), marginCells))
                    return true;
            }
            return false;
        }

        private static void RebuildFallenCcAreaSnapshotLocked()
        {
            int count = _fallenCcAreas.Count;
            if (count == 0)
            {
                _fallenCcAreaSnapshot = Array.Empty<Rectangle>();
                _hasFallenCcAreas = false;
                return;
            }

            var arr = new Rectangle[count];
            int idx = 0;
            foreach (var kv in _fallenCcAreas)
                arr[idx++] = kv.Value;
            _fallenCcAreaSnapshot = arr;
            _hasFallenCcAreas = true;
        }

        private static bool IsPointInFallenAreaTable(PointF point, float marginCells)
        {
            Rectangle[] snapshot = _fallenCcAreaSnapshot;
            for (int i = 0; i < snapshot.Length; i++)
            {
                if (IsPointNearArea(point, snapshot[i], marginCells))
                    return true;
            }
            return false;
        }

        private static bool IsCommandCenterFallenEntity(DXEntity ent)
        {
            if (ent == null || !GameBridge.IsCommandCenter(ent)) return false;
            return ent.Disposed || !GameBridge.IsEntityAlive(ent) || GameBridge.IsBuildingInfected(ent);
        }

        public static void RegisterFallenCommandCenter(DXEntity fallenCc)
        {
            if (fallenCc == null || fallenCc.ID == 0UL || !GameBridge.IsCommandCenter(fallenCc))
                return;
            Rectangle area = GetFallenCommandCenterFootprint(fallenCc);
            lock (_sync)
            {
                _fallenCcAreas[fallenCc.ID] = area;
                RebuildFallenCcAreaSnapshotLocked();
            }
        }

        public static void UnregisterFallenCommandCenter(ulong ccId)
        {
            if (ccId == 0UL) return;
            lock (_sync)
            {
                if (_fallenCcAreas.Remove(ccId))
                    RebuildFallenCcAreaSnapshotLocked();
            }
        }

        public static bool IsPointOnFallenCommandCenter(PointF point)
        {
            if (!_hasFallenCcAreas || !CoopSessionManager.IsMultiFactionActive)
                return false;

            var healthyCcs = GameBridge.GetAliveCommandCentersCached();
            if (healthyCcs.Count == 0)
                return false;

            if (IsPointOnAnyHealthyCommandCenter(point, healthyCcs, 2.5f))
                return false;

            return IsPointInFallenAreaTable(point, 3.0f);
        }

        public static void RedirectZombiesAwayFromFallenCommandCenter(DXEntity fallenCc)
        {
            if (!CoopSessionManager.IsMultiFactionActive)
                return;

            if (fallenCc != null)
                RegisterFallenCommandCenter(fallenCc);

            var healthyCcs = GameBridge.GetAllCommandCenters(aliveOnly: true);
            if (fallenCc != null)
            {
                for (int i = healthyCcs.Count - 1; i >= 0; i--)
                {
                    if (healthyCcs[i] == null || healthyCcs[i].ID == fallenCc.ID)
                        healthyCcs.RemoveAt(i);
                }
            }

            Rectangle fallenArea = fallenCc != null ? GetFallenCommandCenterFootprint(fallenCc) : Rectangle.Empty;
            bool checkAreaTable = _hasFallenCcAreas;
            if (fallenCc == null && !HasFallenBasesOrExiledPlayers)
                return;

            var zombies = GameBridge.GetZombieEntitiesSet();
            if (zombies == null || zombies.Count == 0)
                return;

            bool finalSwarmTriggered = GameBridge.HasTriggeredAllInfectedFinalSwarm();
            byte fallenOriginMask = (!finalSwarmTriggered && healthyCcs.Count > 0 && _hasInfectedOriginOwners)
                ? GetFallenPlayerSlotsMask(healthyCcs)
                : (byte)0;

            int clearedWatch = 0;
            int redirected = 0;
            int demotedInfection = 0;

            foreach (DXEntity z in zombies)
            {
                if (z == null || z.Disposed || !GameBridge.IsEntityAlive(z))
                    continue;

                object watcher = GameBridge.GetWatcherObject(z);
                object bData = GameBridge.GetBDataObject(z);
                object movable = GameBridge.GetMovableObject(z);
                bool hadFallenRef = false;

                DXEntity watchTarget = watcher != null ? GameBridge.GetWatcherTargetEntity(watcher) : null;
                bool watchIsFallen = watchTarget != null
                    && ((fallenCc != null && ReferenceEquals(watchTarget, fallenCc)) || IsCommandCenterFallenEntity(watchTarget));
                if (watchIsFallen)
                {
                    GameBridge.ClearWatcherTargetEntity(watcher);
                    hadFallenRef = true;
                    clearedWatch++;
                }

                if (bData == null)
                    continue;

                DXEntity bTargetRef = GameBridge.GetBDataTargetEntity(bData);
                if (bTargetRef != null
                    && ((fallenCc != null && ReferenceEquals(bTargetRef, fallenCc)) || IsCommandCenterFallenEntity(bTargetRef)))
                {
                    GameBridge.SetBDataTargetEntity(bData, null);
                    hadFallenRef = true;
                }

                PointF? lastEnemy = GameBridge.GetBDataLastEnemyPosition(bData);
                if (lastEnemy.HasValue
                    && !IsPointOnAnyHealthyCommandCenter(lastEnemy.Value, healthyCcs, 2.5f)
                    && ((fallenCc != null && IsPointNearArea(lastEnemy.Value, fallenArea, 3.0f))
                        || (checkAreaTable && IsPointInFallenAreaTable(lastEnemy.Value, 3.0f))))
                {
                    GameBridge.SetBDataLastEnemyPosition(bData, null);
                    hadFallenRef = true;
                }

                bool hasAtkCc = GameBridge.GetUnitAttackCommandCenter(z);
                if (fallenOriginMask != 0
                    && TryGetInfectedOriginOwner(z.ID, out byte infOrigin)
                    && (fallenOriginMask & (1 << infOrigin)) != 0)
                {
                    if (hasAtkCc || hadFallenRef)
                    {
                        bool fightingLivingTarget = watchTarget != null && !watchIsFallen && GameBridge.IsEntityAlive(watchTarget);
                        GameBridge.DemoteZombieToLocalRoaming(z, bData, movable, fightingLivingTarget);
                        demotedInfection++;
                    }
                    continue;
                }

                if (healthyCcs.Count == 0 || !hasAtkCc)
                    continue;

                PointF? bTargetPos = GameBridge.GetBDataTargetPosition(bData);
                PointF? mTargetPos = movable != null ? GameBridge.GetMovableTargetPosition(movable) : null;

                bool targetsFallenB = bTargetPos.HasValue
                    && !IsPointOnAnyHealthyCommandCenter(bTargetPos.Value, healthyCcs, 2.5f)
                    && ((fallenCc != null && IsPointNearArea(bTargetPos.Value, fallenArea, 3.0f))
                        || (checkAreaTable && IsPointInFallenAreaTable(bTargetPos.Value, 3.0f)));
                bool targetsFallenM = mTargetPos.HasValue
                    && !IsPointOnAnyHealthyCommandCenter(mTargetPos.Value, healthyCcs, 2.5f)
                    && ((fallenCc != null && IsPointNearArea(mTargetPos.Value, fallenArea, 3.0f))
                        || (checkAreaTable && IsPointInFallenAreaTable(mTargetPos.Value, 3.0f)));
                bool strandedAtFallen = !bTargetPos.HasValue
                    && (hadFallenRef
                        || (fallenCc != null && IsPointNearArea(z.Position, fallenArea, 10.0f))
                        || (fallenCc == null && checkAreaTable && IsPointInFallenAreaTable(z.Position, 10.0f)));

                if (!targetsFallenB && !targetsFallenM && !strandedAtFallen)
                    continue;

                DXEntity nextCc = PickTargetCommandCenterForZombie(z, splitDistantById: true);
                if (nextCc == null || (fallenCc != null && nextCc.ID == fallenCc.ID))
                    continue;

                ReassignZombieSwarmTargetIfPresent(z.ID, GetOwner(nextCc.ID));

                PointF newDest = (PointF)nextCc.Cell;
                bool fightingLiving = watchTarget != null && !watchIsFallen;
                if (fightingLiving)
                {
                    GameBridge.SetBDataLastEnemyPosition(bData, null);
                    GameBridge.SetBDataTargetPosition(bData, newDest);
                }
                else
                {
                    GameBridge.RedirectZombieToDestination(z, bData, movable, newDest);
                }
                redirected++;
            }

            if (clearedWatch > 0 || redirected > 0 || demotedInfection > 0)
            {
                ModLogger.Info($"[FactionOwnership] RedirectZombiesAwayFromFallenCommandCenter(cc={fallenCc?.ID ?? 0}): clearedWatch={clearedWatch} redirected={redirected} demotedInfection={demotedInfection} healthyCcs={healthyCcs.Count}");
            }
        }

        public static void RefreshFallenCommandCentersAfterLoad()
        {
            if (!CoopSessionManager.IsMultiFactionActive)
                return;

            lock (_sync)
            {
                _fallenCcAreas.Clear();
                RebuildFallenCcAreaSnapshotLocked();
            }

            var allCcs = GameBridge.GetAllCommandCenters(aliveOnly: false);
            for (int i = 0; i < allCcs.Count; i++)
            {
                DXEntity cc = allCcs[i];
                if (cc == null || cc.Disposed) continue;
                if (!GameBridge.IsEntityAlive(cc) || GameBridge.IsBuildingInfected(cc))
                {
                    GameBridge.InvokeEntityRefreshBodyMask(cc);
                    RegisterFallenCommandCenter(cc);
                }
            }

            GameBridge.RefreshLevelStateCommandCenter(null);
            if (HasFallenBasesOrExiledPlayers && GameBridge.GetAliveCommandCentersCached().Count > 0)
                RedirectZombiesAwayFromFallenCommandCenter(null);
        }

        private static long _lastCcDiagLogTimestamp;

        internal static void LogCommandCenterOwnerDiagnostic(string context, byte requestedPlayerId)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long minDelta = System.Diagnostics.Stopwatch.Frequency * 2L;
            if (_lastCcDiagLogTimestamp != 0 && (now - _lastCcDiagLogTimestamp) < minDelta)
                return;
            _lastCcDiagLogTimestamp = now;

            try
            {
                var allCcs = GameBridge.GetAllCommandCenters(aliveOnly: false);
                var lvlSysCc = GameBridge.GetLevelSysCurrentCommandCenter();
                var sb = new System.Text.StringBuilder(256);
                sb.Append("[FactionOwnership] Missing primary CC diagnostic (ctx=").Append(context)
                  .Append(", reqP=").Append(requestedPlayerId)
                  .Append(", localP=").Append(CommandInterceptor.LocalPlayerId)
                  .Append(", init=").Append(IsInitialized)
                  .Append(", activePlayers=").Append(ActivePlayerCount)
                  .Append(", exiled=").Append(IsExiled(requestedPlayerId))
                  .Append(", levelSysCc=").Append(lvlSysCc != null ? lvlSysCc.ID.ToString() : "null")
                  .Append(", ccCount=").Append(allCcs.Count)
                  .Append(", tick=").Append(DXGame.Current?.IAIterationInt ?? -1)
                  .Append(")");

                lock (_sync)
                {
                    if (_lastKnownCcCells.Count > 0)
                    {
                        sb.Append(" knownCells={");
                        bool first = true;
                        foreach (var kv in _lastKnownCcCells.OrderBy(k => k.Key))
                        {
                            if (!first) sb.Append(',');
                            first = false;
                            sb.Append('P').Append(kv.Key).Append(":(").Append(kv.Value.X).Append(',').Append(kv.Value.Y).Append(')');
                        }
                        sb.Append('}');
                    }
                }

                for (int i = 0; i < allCcs.Count; i++)
                {
                    var cc = allCcs[i];
                    if (cc == null) continue;
                    sb.Append(" | CC#").Append(i)
                      .Append("(id=").Append(cc.ID)
                      .Append(",cell=(").Append(cc.CellX).Append(',').Append(cc.CellY).Append(')')
                      .Append(",owner=P").Append(GetOwner(cc.ID))
                      .Append(",bound=P").Append(GetBoundInstanceOwner(cc))
                      .Append(",player=").Append(GameBridge.IsPlayerEntity(cc))
                      .Append(",alive=").Append(GameBridge.IsEntityAlive(cc))
                      .Append(",inf=").Append(GameBridge.IsBuildingInfected(cc))
                      .Append(",disp=").Append(cc.Disposed)
                      .Append(",inScene=").Append(cc.InScene)
                      .Append(",selEn=").Append(GameBridge.IsEntitySelectableEnabled(cc))
                      .Append(')');
                }
                ModLogger.Warn(sb.ToString());
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[FactionOwnership] LogCommandCenterOwnerDiagnostic failed ({context}): {ex.Message}");
            }
        }

        public static void CenterLocalCameraOnOwnBase(bool selectCc)
        {
            if (!CoopSessionManager.IsMultiFactionActive) return;

            byte localId = CommandInterceptor.LocalPlayerId;
            DXEntity myCc = GetPrimaryCommandCenterForPlayer(localId);
            if (myCc == null)
            {
                if (!IsExiled(localId))
                    LogCommandCenterOwnerDiagnostic("CenterLocalCameraOnOwnBase", localId);
                return;
            }

            GameBridge.SetLevelSysCurrentCommandCenter(myCc);
            float curW = DXScene.Current != null ? DXScene.Current.CameraArea.Width : 0f;
            float targetW = curW >= 28f ? curW : 42f;
            GameBridge.SetCameraWorld(myCc.Position, targetW);
            if (selectCc)
                GameBridge.SelectOnlyEntity(myCc);

            ModLogger.Info($"[FactionOwnership] Centered camera for P{localId} on own CommandCenter ID={myCc.ID} at ({myCc.CellX},{myCc.CellY}) width={targetW:F1} (prev={curW:F1}).");
        }

        /// <summary>
        /// Live-level fallback for Host when loading a 1-CC save or 1-CC custom map in Multi-Faction mode:
        /// ensures at least <paramref name="playerCount"/> alive CommandCenters exist before snapshot export.
        /// </summary>
        public static int EnsureExtraCommandCentersInLiveLevel(int playerCount, byte[] targetSlots = null)
        {
            byte[] desiredSlots = targetSlots;
            if (desiredSlots == null || desiredSlots.Length == 0)
            {
                int n = Math.Max(1, Math.Min(3, playerCount));
                desiredSlots = new byte[n];
                for (int i = 0; i < n; i++) desiredSlots[i] = (byte)(i + 1);
            }
            if (desiredSlots.Length < 2 && playerCount < 2) return 0;
            int requiredCount = Math.Max(playerCount, desiredSlots.Length);
            var existingCcs = GameBridge.GetAllCommandCenters(aliveOnly: true);
            if (existingCcs.Count >= requiredCount) return 0;

            var ccTemplate = GameBridge.GetEntityTemplateByType(GameBridge.TypeCommandCenter);
            var rangerTemplate = GameBridge.GetEntityTemplateByType(GameBridge.TypeRanger);
            var soldierTemplate = GameBridge.GetEntityTemplateByType(GameBridge.TypeSoldierRegular);
            if (ccTemplate == null) return 0;

            var terrain = GameBridge.GetTerrainResourceCells();
            int nCells = DXLevel.Current?.NCells ?? DXWorldGrid.NCells;
            if (terrain == null || nCells <= 0) return 0;

            RectangleF playable = DXLevel.Current?.PlayableArea ?? RectangleF.Empty;
            var placedCcs = new List<DXEntity>(existingCcs);
            int createdCcs = 0;

            for (int p = existingCcs.Count + 1; p <= requiredCount; p++)
            {
                byte slotForSpot = p - 1 < desiredSlots.Length ? desiredSlots[p - 1] : (byte)p;
                Point? spot = FindLiveFallbackBaseCell(placedCcs, terrain, nCells, playable, slotForSpot);
                if (!spot.HasValue)
                {
                    ModLogger.Warn($"[FactionOwnership] Could not find fallback spot for P{slotForSpot} CommandCenter in live level.");
                    continue;
                }

                Point ccCell = spot.Value;
                ClearNearbyZombiesLive(ccCell, 22);

                DXEntity newCc = ccTemplate.CreateInstance();
                newCc.Cell = ccCell;
                GameBridge.SetEntityTeamAndRelation(newCc, ZXTeamType.Player, ZXRelationshipType.Friend);
                newCc.AddToScene();
                placedCcs.Add(newCc);
                createdCcs++;

                var offsets = new[]
                {
                    new Point(-3, 2), new Point(-2, 3), new Point(3, 2), new Point(2, 3), new Point(0, -3)
                };
                for (int u = 0; u < 4 && rangerTemplate != null; u++)
                {
                    Point? uCell = FindFreeLiveUnitCell(ccCell.X + offsets[u].X, ccCell.Y + offsets[u].Y, terrain, nCells);
                    if (!uCell.HasValue) continue;
                    DXEntity r = rangerTemplate.CreateInstance();
                    r.Cell = uCell.Value;
                    GameBridge.SetEntityTeamAndRelation(r, ZXTeamType.Player, ZXRelationshipType.Friend);
                    r.AddToScene();
                }
                if (soldierTemplate != null)
                {
                    Point? sCell = FindFreeLiveUnitCell(ccCell.X + offsets[4].X, ccCell.Y + offsets[4].Y, terrain, nCells);
                    if (sCell.HasValue)
                    {
                        DXEntity s = soldierTemplate.CreateInstance();
                        s.Cell = sCell.Value;
                        GameBridge.SetEntityTeamAndRelation(s, ZXTeamType.Player, ZXRelationshipType.Friend);
                        s.AddToScene();
                    }
                }

                ModLogger.Info($"[FactionOwnership] Placed live fallback CommandCenter for P{p} at ({ccCell.X},{ccCell.Y}).");
            }

            if (createdCcs > 0)
            {
                RegisterPendingCcOwners(placedCcs, desiredSlots);
                GameBridge.InvalidateCommandCenterCache();
                GameBridge.RebuildEnergyGridNow();
            }
            return createdCcs;
        }

        private static Point? FindLiveFallbackBaseCell(
            List<DXEntity> existingCcs,
            ZXTerrainResourceType[,] terrain,
            int nCells,
            RectangleF playable,
            int playerIndex)
        {
            Point anchor = existingCcs.Count > 0 ? existingCcs[0].Cell : new Point(nCells / 2, nCells / 2);
            double baseAngle = (playerIndex - 1) * (2.0 * Math.PI / 3.0) + 0.5;
            int[] primaryRadii = { 46, 54, 38, 62, 32, 70 };
            int[] extendedRadii = { 46, 54, 38, 62, 32, 70, 78, 86, 94, 104, 114, 26, 20 };

            // First try preferred ring distances with >=32-cell CC separation; fall back to wider rings
            // and relaxed separation (>=18 cells) only when dense late-game colonies occupy 32..70.
            for (int pass = 0; pass < 2; pass++)
            {
                int[] radii = pass == 0 ? primaryRadii : extendedRadii;
                long minSepSq = pass == 0 ? 32L * 32L : 18L * 18L;
                int angleDiv = pass == 0 ? 24 : 36;

                for (int rIdx = 0; rIdx < radii.Length; rIdx++)
                {
                    int rad = radii[rIdx];
                    for (int aStep = 0; aStep < angleDiv; aStep++)
                    {
                        double ang = baseAngle + aStep * (2.0 * Math.PI / angleDiv);
                        int cx = anchor.X + (int)Math.Round(Math.Cos(ang) * rad);
                        int cy = anchor.Y + (int)Math.Round(Math.Sin(ang) * rad);
                        if (cx < 20 || cy < 20 || cx >= nCells - 20 || cy >= nCells - 20) continue;

                        if (!playable.IsEmpty)
                        {
                            PointF scenePt = DXWorldGrid.ScenePointFromWorldCell(cx, cy);
                            RectangleF safeRect = playable;
                            safeRect.Inflate(-16f, -16f);
                            if (!safeRect.Contains(scenePt)) continue;
                        }

                        bool tooClose = false;
                        for (int i = 0; i < existingCcs.Count; i++)
                        {
                            long dx = cx - existingCcs[i].CellX;
                            long dy = cy - existingCcs[i].CellY;
                            if (dx * dx + dy * dy < minSepSq) { tooClose = true; break; }
                        }
                        if (tooClose) continue;

                        if (IsLiveAreaClearForCC(cx, cy, terrain, nCells, requireMountainMargin: pass == 0))
                            return new Point(cx, cy);
                    }
                }
            }
            return null;
        }

        private static bool IsNonBlockingCosmeticEntity(DXEntity e)
        {
            if (e == null || e.Disposed) return true;
            // Local 0x8000... cosmetic entities (GrassHerb, ambient street Colonists, Ravens, VFX)
            // and non-ZXEntity decorative decals with PhysicalType == None never block buildings or units.
            if ((e.ID & 0x8000000000000000UL) != 0UL) return true;
            Type tZx = GameBridge.TypeZXEntity;
            if (tZx != null && !tZx.IsInstanceOfType(e) && e.PhysicalType == DXBodyType.None)
                return true;
            return false;
        }

        private static bool IsLiveAreaClearForCC(int cx, int cy, ZXTerrainResourceType[,] terrain, int nCells, bool requireMountainMargin = true)
        {
            // CC footprint is 5x5; require walkable Earth/Grass in 7x7 and mountain overhang buffer [-6..+5].
            int mMin = requireMountainMargin ? -6 : -3;
            int mMax = requireMountainMargin ? 5 : 3;
            for (int x = cx + mMin; x <= cx + mMax; x++)
            {
                for (int y = cy + mMin; y <= cy + mMax; y++)
                {
                    if (x < 2 || y < 2 || x >= nCells - 2 || y >= nCells - 2) return false;
                    var t = terrain[x, y];
                    if (Math.Abs(x - cx) <= 3 && Math.Abs(y - cy) <= 3)
                    {
                        if (t != ZXTerrainResourceType.Earth && t != ZXTerrainResourceType.Grass)
                            return false;
                    }
                    else if (t == ZXTerrainResourceType.Mountain)
                    {
                        return false;
                    }
                }
            }
            var entities = DXWorldGrid.EntitiesAtCellArea(new Rectangle(cx - 3, cy - 3, 7, 7), uint.MaxValue);
            if (entities != null)
            {
                for (int i = 0; i < entities.Count; i++)
                {
                    var e = entities[i];
                    if (!IsNonBlockingCosmeticEntity(e) && !GameBridge.IsZombieType(e.GetType()))
                        return false;
                }
            }
            return true;
        }

        private static Point? FindFreeLiveUnitCell(int tx, int ty, ZXTerrainResourceType[,] terrain, int nCells)
        {
            for (int r = 0; r <= 6; r++)
            {
                for (int dx = -r; dx <= r; dx++)
                {
                    for (int dy = -r; dy <= r; dy++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                        int cx = tx + dx;
                        int cy = ty + dy;
                        if (cx < 2 || cy < 2 || cx >= nCells - 2 || cy >= nCells - 2) continue;
                        var t = terrain[cx, cy];
                        if (t != ZXTerrainResourceType.Earth && t != ZXTerrainResourceType.Grass) continue;
                        var ents = DXWorldGrid.EntitiesAtCellArea(new Rectangle(cx, cy, 1, 1), uint.MaxValue);
                        bool blocked = false;
                        if (ents != null)
                        {
                            for (int i = 0; i < ents.Count; i++)
                            {
                                if (!IsNonBlockingCosmeticEntity(ents[i]))
                                {
                                    blocked = true;
                                    break;
                                }
                            }
                        }
                        if (!blocked)
                            return new Point(cx, cy);
                    }
                }
            }
            return null;
        }

        private static void ClearNearbyZombiesLive(Point center, int radius)
        {
            var area = new Rectangle(center.X - radius, center.Y - radius, radius * 2 + 1, radius * 2 + 1);
            var list = DXWorldGrid.EntitiesAtCellArea(area, uint.MaxValue);
            if (list == null) return;
            long rSq = (long)radius * radius;
            for (int i = 0; i < list.Count; i++)
            {
                var e = list[i];
                if (e != null && !e.Disposed && GameBridge.IsZombieType(e.GetType()))
                {
                    long dx = e.CellX - center.X;
                    long dy = e.CellY - center.Y;
                    if (dx * dx + dy * dy <= rSq)
                    {
                        e.RemoveFromScene();
                        e.Dispose();
                    }
                }
            }
        }

        // ====================================================================
        // Snapshot Serialization & Determinism Hash
        // ====================================================================

        public static byte[] SerializeToBytes()
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                lock (_sync)
                {
                    w.Write((byte)7); // format version 7 appends _infectedOriginOwners & _fallenOriginBuildings
                    w.Write((byte)CoopSessionManager.GameMode);
                    w.Write((byte)CoopSessionManager.DefeatRule);
                    w.Write(ActivePlayerCount);
                    w.Write(IsInitialized);

                    var exiled = _exiledPlayers.OrderBy(p => p).ToArray();
                    w.Write((byte)exiled.Length);
                    for (int i = 0; i < exiled.Length; i++)
                        w.Write(exiled[i]);

                    var entries = _entityOwners.OrderBy(kv => kv.Key).ToArray();
                    w.Write(entries.Length);
                    for (int i = 0; i < entries.Length; i++)
                    {
                        w.Write(entries[i].Key);
                        w.Write(entries[i].Value);
                    }

                    FactionContextManager.WriteState(w);
                    WonderCrowdfundManager.WriteState(w);

                    w.Write((byte)ActiveSpawnMode);
                    w.Write((byte)ActiveMutationTendency);
                    w.Write(ActiveMapSeed);

                    var evTargets = _subSwarmEventTargets.OrderBy(kv => kv.Key).ToArray();
                    w.Write(evTargets.Length);
                    for (int i = 0; i < evTargets.Length; i++)
                    {
                        w.Write(evTargets[i].Key);
                        w.Write(evTargets[i].Value);
                    }

                    var zTargets = _zombieSwarmTargets.OrderBy(kv => kv.Key).ToArray();
                    w.Write(zTargets.Length);
                    for (int i = 0; i < zTargets.Length; i++)
                    {
                        w.Write(zTargets[i].Key);
                        w.Write(zTargets[i].Value);
                    }

                    var seatList = _slotBindings.Values.Where(b => b.Slot >= 1 && b.Slot <= 3).OrderBy(b => b.Slot).ToArray();
                    w.Write((byte)seatList.Length);
                    for (int i = 0; i < seatList.Length; i++)
                    {
                        w.Write(seatList[i].Slot);
                        w.Write(seatList[i].SteamId64);
                        w.Write(seatList[i].PlayerName ?? string.Empty);
                    }

                    w.Write((byte)ActiveBalancePreset);
                    w.Write(ActiveZombiePopPercent);

                    var ccCells = _lastKnownCcCells.Where(kv => kv.Key >= 1 && kv.Key <= 3).OrderBy(kv => kv.Key).ToArray();
                    w.Write((byte)ccCells.Length);
                    for (int i = 0; i < ccCells.Length; i++)
                    {
                        w.Write(ccCells[i].Key);
                        w.Write(ccCells[i].Value.X);
                        w.Write(ccCells[i].Value.Y);
                    }

                    var infOrigins = _infectedOriginOwners.OrderBy(kv => kv.Key).ToArray();
                    w.Write(infOrigins.Length);
                    for (int i = 0; i < infOrigins.Length; i++)
                    {
                        w.Write(infOrigins[i].Key);
                        w.Write(infOrigins[i].Value);
                    }

                    var fallenBuildings = _fallenOriginBuildings.OrderBy(kv => kv.Key).ToArray();
                    w.Write(fallenBuildings.Length);
                    for (int i = 0; i < fallenBuildings.Length; i++)
                    {
                        w.Write(fallenBuildings[i].Key);
                        w.Write(fallenBuildings[i].Value);
                    }
                }
                return ms.ToArray();
            }
        }

        public static bool DeserializeFromBytes(byte[] data)
        {
            if (data == null || data.Length < 6) return false;
            try
            {
                using (var ms = new MemoryStream(data))
                using (var r = new BinaryReader(ms))
                {
                    byte ver = r.ReadByte();
                    if (ver < 1 || ver > 7) return false;

                    var mode = (CoopGameMode)r.ReadByte();
                    var defeatRule = (MultiFactionDefeatRule)r.ReadByte();
                    byte playerCount = r.ReadByte();
                    bool initialized = r.ReadBoolean();

                    byte exiledCount = r.ReadByte();
                    var exiled = new List<byte>(exiledCount);
                    for (int i = 0; i < exiledCount; i++)
                        exiled.Add(r.ReadByte());

                    int ownerCount = r.ReadInt32();
                    var map = new Dictionary<ulong, byte>(ownerCount);
                    for (int i = 0; i < ownerCount; i++)
                    {
                        ulong eid = r.ReadUInt64();
                        byte pid = r.ReadByte();
                        if (eid != 0UL && pid != 0)
                            map[eid] = pid;
                    }

                    CoopSessionManager.ApplySyncedMultiFactionSettings(mode, defeatRule);
                    lock (_sync)
                    {
                        _exiledPlayers.Clear();
                        _hasExiledPlayers = false;
                        _handledDestroyedCcIds.Clear();
                        _lastKnownCcCells.Clear();
                        for (int i = 0; i < exiled.Count; i++)
                            _exiledPlayers.Add(exiled[i]);
                        _hasExiledPlayers = _exiledPlayers.Count > 0;
                        _entityOwners.Clear();
                        foreach (var kv in map)
                            _entityOwners[kv.Key] = kv.Value;
                        ActivePlayerCount = playerCount;
                        IsInitialized = initialized;
                        _subSwarmEventTargets.Clear();
                        _zombieSwarmTargets.Clear();
                        _infectedOriginOwners.Clear();
                        _hasInfectedOriginOwners = false;
                        _fallenOriginBuildings.Clear();
                        _slotBindings.Clear();
                    }

                    if (ver >= 2 && r.BaseStream.Position < r.BaseStream.Length)
                    {
                        try
                        {
                            FactionContextManager.ReadState(r);
                            WonderCrowdfundManager.ReadState(r);
                        }
                        catch (Exception innerEx)
                        {
                            // Older pre-v0.2.16 Multi-Faction saves had fewer fields in FactionContextManager;
                            // preserve the restored EntityOwnerMap above and rebuild clean symmetric ledgers!
                            ModLogger.Warn($"[FactionOwnership] Legacy FactionContext stream in v{ver} save ({innerEx.Message}); rebuilding ledgers from live level.");
                            FactionContextManager.Reset();
                            if (mode == CoopGameMode.MultiFaction && initialized)
                            {
                                FactionContextManager.InitializeFromCurrentLevelState(playerCount);
                                WonderCrowdfundManager.Initialize(playerCount);
                            }
                            r.BaseStream.Position = r.BaseStream.Length;
                        }
                    }
                    else if (mode == CoopGameMode.MultiFaction && initialized)
                    {
                        FactionContextManager.InitializeFromCurrentLevelState(playerCount);
                        WonderCrowdfundManager.Initialize(playerCount);
                    }

                    if (ver >= 3 && r.BaseStream.Position + 6 <= r.BaseStream.Length)
                    {
                        var spawnMode = (MultiFactionSpawnMode)r.ReadByte();
                        var tendency = (MutationTendency)r.ReadByte();
                        int mapSeed = r.ReadInt32();
                        var evMap = new Dictionary<ulong, byte>();
                        if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
                        {
                            int evCount = r.ReadInt32();
                            for (int i = 0; i < evCount && r.BaseStream.Position + 9 <= r.BaseStream.Length; i++)
                            {
                                ulong id = r.ReadUInt64();
                                byte pid = r.ReadByte();
                                if (id != 0UL && pid != 0) evMap[id] = pid;
                            }
                        }
                        var zMap = new Dictionary<ulong, byte>();
                        if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
                        {
                            int zCount = r.ReadInt32();
                            for (int i = 0; i < zCount && r.BaseStream.Position + 9 <= r.BaseStream.Length; i++)
                            {
                                ulong id = r.ReadUInt64();
                                byte pid = r.ReadByte();
                                if (id != 0UL && pid != 0) zMap[id] = pid;
                            }
                        }
                        lock (_sync)
                        {
                            ActiveSpawnMode = spawnMode;
                            ActiveMutationTendency = tendency;
                            ActiveMapSeed = mapSeed;
                            foreach (var kv in evMap) _subSwarmEventTargets[kv.Key] = kv.Value;
                            foreach (var kv in zMap) _zombieSwarmTargets[kv.Key] = kv.Value;
                        }
                        CoopSessionManager.ApplySyncedSpawnMode(spawnMode);
                    }

                    if (ver >= 4 && r.BaseStream.Position + 1 <= r.BaseStream.Length)
                    {
                        byte seatCount = r.ReadByte();
                        var loadedSeats = new List<SlotPlayerBinding>(seatCount);
                        for (int i = 0; i < seatCount && r.BaseStream.Position + 9 <= r.BaseStream.Length; i++)
                        {
                            byte slot = r.ReadByte();
                            ulong sid = r.ReadUInt64();
                            string pname = r.ReadString();
                            if (slot >= 1 && slot <= 3)
                            {
                                loadedSeats.Add(new SlotPlayerBinding
                                {
                                    Slot = slot,
                                    SteamId64 = sid,
                                    PlayerName = pname ?? string.Empty
                                });
                            }
                        }
                        lock (_sync)
                        {
                            for (int i = 0; i < loadedSeats.Count; i++)
                                _slotBindings[loadedSeats[i].Slot] = loadedSeats[i];
                        }
                    }

                    CoopBalancePreset loadedPreset = CoopBalancePreset.Balanced;
                    ushort loadedPopPct = (ushort)Math.Max(10, Math.Round(GameBridge.GetCurrentSurvivalZombiePopFactor() * 100f));
                    if (ver >= 5 && r.BaseStream.Position + 3 <= r.BaseStream.Length)
                    {
                        byte rawPreset = r.ReadByte();
                        if (rawPreset <= (byte)CoopBalancePreset.BalancedPlus)
                            loadedPreset = (CoopBalancePreset)rawPreset;
                        ushort rawPop = r.ReadUInt16();
                        if (rawPop > 0)
                            loadedPopPct = rawPop;
                    }
                    lock (_sync)
                    {
                        IsModCreatedLevel = true;
                        ActiveBalancePreset = loadedPreset;
                        ActiveZombiePopPercent = loadedPopPct;
                    }
                    var loadedCcs = GameBridge.GetAllCommandCenters(aliveOnly: false);
                    var loadedCellMap = new Dictionary<byte, Point>(3);
                    for (int i = 0; i < loadedCcs.Count; i++)
                    {
                        var cc = loadedCcs[i];
                        if (cc == null || cc.Disposed) continue;
                        byte owner = GetOwner(cc.ID);
                        if (owner >= 1 && owner <= 3 && !loadedCellMap.ContainsKey(owner))
                            loadedCellMap[owner] = cc.Cell;
                    }
                    if (ver >= 6 && r.BaseStream.Position + 1 <= r.BaseStream.Length)
                    {
                        byte cellCount = r.ReadByte();
                        for (int i = 0; i < cellCount && r.BaseStream.Position + 9 <= r.BaseStream.Length; i++)
                        {
                            byte pid = r.ReadByte();
                            int cx = r.ReadInt32();
                            int cy = r.ReadInt32();
                            if (pid >= 1 && pid <= 3 && !loadedCellMap.ContainsKey(pid))
                                loadedCellMap[pid] = new Point(cx, cy);
                        }
                    }
                    lock (_sync)
                    {
                        foreach (var kv in loadedCellMap)
                            _lastKnownCcCells[kv.Key] = kv.Value;
                    }
                    if (ver >= 7 && r.BaseStream.Position + 4 <= r.BaseStream.Length)
                    {
                        int infCount = r.ReadInt32();
                        var infMap = new Dictionary<ulong, byte>(Math.Max(0, infCount));
                        for (int i = 0; i < infCount && r.BaseStream.Position + 9 <= r.BaseStream.Length; i++)
                        {
                            ulong id = r.ReadUInt64();
                            byte pid = r.ReadByte();
                            if (id != 0UL && pid >= 1 && pid <= 3) infMap[id] = pid;
                        }
                        var fallenBldMap = new Dictionary<ulong, byte>();
                        if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
                        {
                            int fbCount = r.ReadInt32();
                            for (int i = 0; i < fbCount && r.BaseStream.Position + 9 <= r.BaseStream.Length; i++)
                            {
                                ulong id = r.ReadUInt64();
                                byte pid = r.ReadByte();
                                if (id != 0UL && pid >= 1 && pid <= 3) fallenBldMap[id] = pid;
                            }
                        }
                        lock (_sync)
                        {
                            foreach (var kv in infMap) _infectedOriginOwners[kv.Key] = kv.Value;
                            _hasInfectedOriginOwners = _infectedOriginOwners.Count > 0;
                            foreach (var kv in fallenBldMap) _fallenOriginBuildings[kv.Key] = kv.Value;
                        }
                    }
                    CoopSessionManager.ApplySyncedBalancePreset(loadedPreset);

                    GameBridge.SetZeroFeeMayorActive(CoopSessionManager.IsMultiFactionActive && !FactionContextManager.ZeroTransferFeeActive);
                    RefreshAllTrackedEntityColors();
                }

                InstallControlFilterIfNeeded();
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[FactionOwnership] DeserializeFromBytes failed: {ex.Message}");
                return false;
            }
        }

        public static void SaveOriginMetaToLevelScriptVariables()
        {
            if (!IsModCreatedLevel) return;
            var vars = GameBridge.GetLevelScriptVariables();
            if (vars == null) return;
            using (var ms = new MemoryStream(16))
            using (var w = new BinaryWriter(ms))
            {
                lock (_sync)
                {
                    byte modeByte = (byte)(CoopSessionManager.IsMultiFactionActive || IsInitialized
                        ? CoopGameMode.MultiFaction
                        : CoopGameMode.Archon);
                    w.Write((byte)2);
                    w.Write(modeByte);
                    w.Write((byte)ActiveBalancePreset);
                    w.Write((byte)ActiveMutationTendency);
                    w.Write(ArchonCreatedPlayerCount);
                    w.Write(ActiveZombiePopPercent);
                    w.Write(ActiveMapSeed);
                }
                vars[OriginMetaVarKey] = Convert.ToBase64String(ms.ToArray());
            }
            CoopTechManager.SaveToLevelScriptVariables();
        }

        public static bool TryLoadOriginMetaFromScriptVariables(out CoopGameMode mode, out CoopBalancePreset preset)
        {
            mode = CoopGameMode.Archon;
            preset = CoopBalancePreset.Vanilla;
            var vars = GameBridge.GetLevelScriptVariables();
            if (vars == null || !vars.Contains(OriginMetaVarKey))
                return false;
            if (!(vars[OriginMetaVarKey] is string b64) || string.IsNullOrEmpty(b64))
                return false;

            try
            {
                byte[] raw = Convert.FromBase64String(b64);
                if (raw == null || raw.Length < 3 || (raw[0] != 1 && raw[0] != 2))
                    return false;
                mode = raw[1] == (byte)CoopGameMode.MultiFaction ? CoopGameMode.MultiFaction : CoopGameMode.Archon;
                preset = raw[2] <= (byte)CoopBalancePreset.BalancedPlus
                    ? (CoopBalancePreset)raw[2]
                    : CoopBalancePreset.Balanced;
                var tendency = MutationTendency.Balanced;
                byte archonPlayers = 2;
                ushort popPct = (ushort)Math.Max(10, Math.Round(GameBridge.GetCurrentSurvivalZombiePopFactor() * 100f));
                int mapSeed = 0;
                if (raw[0] >= 2 && raw.Length >= 11)
                {
                    using (var ms = new MemoryStream(raw))
                    using (var r = new BinaryReader(ms))
                    {
                        r.ReadByte(); // ver
                        r.ReadByte(); // mode
                        r.ReadByte(); // preset
                        byte rawTendency = r.ReadByte();
                        if (rawTendency <= (byte)MutationTendency.SwarmHunter)
                            tendency = (MutationTendency)rawTendency;
                        byte rawPlayers = r.ReadByte();
                        if (rawPlayers >= 2 && rawPlayers <= 3)
                            archonPlayers = rawPlayers;
                        ushort rawPop = r.ReadUInt16();
                        if (rawPop > 0)
                            popPct = rawPop;
                        mapSeed = r.ReadInt32();
                    }
                }
                lock (_sync)
                {
                    IsModCreatedLevel = true;
                    ActiveBalancePreset = preset;
                    ActiveMutationTendency = tendency;
                    ArchonCreatedPlayerCount = archonPlayers;
                    ActiveZombiePopPercent = popPct;
                    ActiveMapSeed = mapSeed;
                }
                CoopTechManager.TryLoadFromLevelScriptVariables();
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool TryLoadLevelMetadataFromScriptVariables()
        {
            if (TryLoadFromLevelScriptVariables())
                return true;

            if (TryLoadOriginMetaFromScriptVariables(out var originMode, out var originPreset))
            {
                if (originMode == CoopGameMode.MultiFaction)
                {
                    ModLogger.Error($"[FactionOwnership] '{ScriptVarKey}' failed to load or was missing even though '{OriginMetaVarKey}' declares MultiFaction! Ownership will stay uninitialized and minimap colors may fall back to vanilla green.");
                }
                if (CoopSessionManager.IsSessionActive)
                {
                    CoopSessionManager.ApplySyncedMultiFactionSettings(CoopGameMode.Archon, MultiFactionDefeatRule.AllBasesLost);
                    CoopSessionManager.ApplySyncedBalancePreset(originPreset);
                }
                return true;
            }

            lock (_sync)
            {
                IsModCreatedLevel = false;
                ActiveBalancePreset = CoopBalancePreset.Vanilla;
            }
            if (CoopSessionManager.IsSessionActive)
            {
                CoopSessionManager.ApplySyncedMultiFactionSettings(CoopGameMode.Archon, MultiFactionDefeatRule.AllBasesLost);
                CoopSessionManager.ApplySyncedBalancePreset(CoopBalancePreset.Vanilla);
            }
            return false;
        }

        public static void SaveToLevelScriptVariables()
        {
            if (IsModCreatedLevel)
                SaveOriginMetaToLevelScriptVariables();
            if (!CoopSessionManager.IsMultiFactionActive && (!IsInitialized || ActivePlayerCount < 2)) return;
            var vars = GameBridge.GetLevelScriptVariables();
            if (vars == null) return;
            if (CoopSessionManager.IsSessionActive)
                CaptureCurrentLobbySlotBindings(clearExisting: false);
            byte[] bytes = SerializeToBytes();
            vars[ScriptVarKey] = Convert.ToBase64String(bytes);
            CoopSharedInnStore.SaveToScriptVariables();
        }

        public static bool TryLoadFromLevelScriptVariables()
        {
            var vars = GameBridge.GetLevelScriptVariables();
            if (vars == null || !vars.Contains(ScriptVarKey))
                return false;
            if (!(vars[ScriptVarKey] is string b64) || string.IsNullOrEmpty(b64))
                return false;

            try
            {
                byte[] bytes = Convert.FromBase64String(b64);
                bool ok = DeserializeFromBytes(bytes);
                if (ok)
                {
                    CoopTechManager.TryLoadFromLevelScriptVariables();
                    CoopSharedInnStore.LoadFromScriptVariables();
                    ModLogger.Info($"[FactionOwnership] Restored {TrackedEntityCount} owner entries from ScriptVariables (mode={CoopSessionManager.GameMode}, defeat={CoopSessionManager.DefeatRule}).");
                }
                return ok;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[FactionOwnership] TryLoadFromLevelScriptVariables failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Order-independent 64-bit digest of EntityOwnerMap, exiled players, and defeat rule
        /// so any ownership desync is immediately flagged by StateHasher.
        /// </summary>
        public static ulong ComputeOwnershipHash()
        {
            if (!CoopSessionManager.IsMultiFactionActive) return 0UL;

            ulong mix = 0x9E3779B97F4A7C15UL ^ (ulong)CoopSessionManager.DefeatRule;
            lock (_sync)
            {
                mix ^= ((ulong)ActiveSpawnMode << 8) ^ ((ulong)ActiveMutationTendency << 16) ^ ((ulong)ActiveBalancePreset << 24);
                foreach (byte pid in _exiledPlayers)
                    mix ^= (ulong)pid * 0xBF58476D1CE4E5B9UL;

                ulong sum = 0;
                foreach (var kv in _entityOwners)
                {
                    ulong entry = (kv.Key * 0x9E3779B97F4A7C15UL) ^ ((ulong)kv.Value * 0x94D049BB133111EBUL);
                    sum += entry;
                }
                foreach (var kv in _subSwarmEventTargets)
                {
                    sum += (kv.Key * 0xBF58476D1CE4E5B9UL) ^ ((ulong)kv.Value * 0x9E3779B97F4A7C15UL);
                }
                foreach (var kv in _infectedOriginOwners)
                {
                    sum += (kv.Key * 0x517CC1B727220A95UL) ^ ((ulong)kv.Value * 0x9E3779B97F4A7C15UL);
                }
                foreach (var kv in _fallenOriginBuildings)
                {
                    sum += (kv.Key * 0x2545F4914F6CDD1DUL) ^ ((ulong)kv.Value * 0x94D049BB133111EBUL);
                }
                mix ^= sum;
                mix ^= (ulong)_entityOwners.Count * 0xD6E8FEB86659FD93UL;
                mix ^= (ulong)_infectedOriginOwners.Count * 0x94D049BB133111EBUL;
                mix ^= (ulong)_fallenOriginBuildings.Count * 0xBF58476D1CE4E5B9UL;
            }
            return mix;
        }
    }
}
