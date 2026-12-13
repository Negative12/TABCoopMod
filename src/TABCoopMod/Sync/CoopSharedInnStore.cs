using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Text;
using DXVision;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Patches;

namespace TABCoopMod.Sync
{
    /// <summary>
    /// Multi-Faction 3-player independent mirrored mercenary store for shared TheInn wonders
    /// (e.g. 50 Days Challenge Gift High). Each alive player gets their own independent copy
    /// of newly arrived mercenary templates so buying a mercenary only consumes the buyer's
    /// slot and resources, and remote buyers spawn hired mercenaries directly beside their own CC.
    /// </summary>
    public static class CoopSharedInnStore
    {
        private const string ScriptVarKey = "TABCoop_SharedInnStore";
        private static readonly object _sync = new object();

        // Key: TheInn entity ID -> [0..3] (index 1..3 = per-player List<DXEntityTemplate>)
        private static readonly Dictionary<ulong, List<DXEntityTemplate>[]> _stores =
            new Dictionary<ulong, List<DXEntityTemplate>[]>();

        // Snapshot of the Inn's backing list before TheInn.OnUpdate so we can detect newly added mercenaries
        [ThreadStatic]
        private static int _inInnUpdateDepth;

        private static bool _nextPlacedInnShouldBeShared;
        private static byte _nextSharedInnBuilderSlot;

        public static bool IsInsideInnUpdate => _inInnUpdateDepth > 0;

        public static void Reset()
        {
            lock (_sync)
            {
                _stores.Clear();
                _nextPlacedInnShouldBeShared = false;
                _nextSharedInnBuilderSlot = 0;
            }
            _inInnUpdateDepth = 0;
        }

        public static void ArmNextPlacedInnAsShared(byte builderSlot)
        {
            lock (_sync)
            {
                _nextPlacedInnShouldBeShared = true;
                _nextSharedInnBuilderSlot = builderSlot;
            }
            ModLogger.Info($"[SharedInnStore] Armed next placed TheInn (builder P{builderSlot}) as 3-player shared mercenary store.");
        }

        public static bool ConsumeArmedSharedInnFlag(byte builderSlot)
        {
            lock (_sync)
            {
                if (!_nextPlacedInnShouldBeShared)
                    return false;
                if (_nextSharedInnBuilderSlot != 0 && builderSlot != 0 && _nextSharedInnBuilderSlot != builderSlot)
                    return false;
                _nextPlacedInnShouldBeShared = false;
                _nextSharedInnBuilderSlot = 0;
                return true;
            }
        }

        public static void RegisterSharedInn(DXEntity innEntity)
        {
            if (innEntity == null || innEntity.ID == 0UL) return;
            lock (_sync)
            {
                if (_stores.ContainsKey(innEntity.ID)) return;
                var arr = new List<DXEntityTemplate>[4];
                var baseList = GameBridge.GetTheInnMercenaryTemplates(innEntity);
                for (byte pid = 1; pid <= 3; pid++)
                {
                    arr[pid] = new List<DXEntityTemplate>();
                    if (baseList != null)
                    {
                        for (int i = 0; i < baseList.Count; i++)
                        {
                            if (baseList[i] is DXEntityTemplate tpl)
                                arr[pid].Add(tpl);
                        }
                    }
                }
                _stores[innEntity.ID] = arr;
            }
            SaveToScriptVariables();
            ModLogger.Info($"[SharedInnStore] Registered shared TheInn ID={innEntity.ID} with 3-player independent stores.");
        }

        public static bool IsSharedInn(ulong entityId)
        {
            if (entityId == 0UL) return false;
            lock (_sync)
            {
                return _stores.ContainsKey(entityId);
            }
        }

        public static bool CanPlayerAccessMercenaryShop(byte playerId, DXEntity entity)
        {
            if (!CoopSessionManager.IsMultiFactionActive) return false;
            if (playerId < 1 || playerId > 3 || entity == null || entity.Disposed) return false;
            if (FactionOwnershipTracker.IsExiled(playerId)) return false;
            return GameBridge.IsTheInnEntity(entity) && IsSharedInn(entity.ID);
        }

        public static List<DXEntityTemplate> TryGetActivePlayerStore(DXEntity innEntity)
        {
            if (innEntity == null || innEntity.ID == 0UL) return null;
            if (!CoopSessionManager.IsMultiFactionActive) return null;
            if (_inInnUpdateDepth > 0 || LockstepClock.LoadingLevel) return null;

            byte pid = 0;
            if (CommandExecutor.IsReplayingCommand)
                pid = CommandExecutor.ActiveCommandPlayerId;
            if (pid < 1 || pid > 3)
                pid = CommandInterceptor.LocalPlayerId;
            if (pid < 1 || pid > 3)
                pid = 1;

            lock (_sync)
            {
                if (_stores.TryGetValue(innEntity.ID, out var arr) && arr != null && arr[pid] != null)
                    return arr[pid];
            }
            return null;
        }

        public static void BeginInnUpdate(DXEntity innEntity, out int prevBaseCount)
        {
            prevBaseCount = 0;
            _inInnUpdateDepth++;
            if (innEntity == null || !IsSharedInn(innEntity.ID)) return;
            var baseList = GameBridge.GetTheInnMercenaryTemplates(innEntity);
            prevBaseCount = baseList != null ? baseList.Count : 0;
        }

        public static void EndInnUpdate(DXEntity innEntity, int prevBaseCount)
        {
            try
            {
                if (innEntity == null || !IsSharedInn(innEntity.ID))
                    return;

                var baseList = GameBridge.GetTheInnMercenaryTemplates(innEntity);
                if (baseList == null || baseList.Count <= prevBaseCount)
                    return;

                lock (_sync)
                {
                    if (!_stores.TryGetValue(innEntity.ID, out var arr) || arr == null)
                        return;
                    for (int idx = prevBaseCount; idx < baseList.Count; idx++)
                    {
                        if (!(baseList[idx] is DXEntityTemplate tpl)) continue;
                        for (byte pid = 1; pid <= 3; pid++)
                        {
                            if (arr[pid] == null) arr[pid] = new List<DXEntityTemplate>();
                            arr[pid].Add(tpl);
                        }
                    }
                    // Trim backing list to avoid unbounded growth across decades
                    while (baseList.Count > 12)
                        baseList.RemoveAt(0);
                }
                SaveToScriptVariables();
            }
            finally
            {
                _inInnUpdateDepth = Math.Max(0, _inInnUpdateDepth - 1);
            }
        }

        public static void RelocateRemoteHiredMercenary(DXEntity hiredUnit, DXEntity innEntity, byte buyerSlot)
        {
            if (hiredUnit == null || hiredUnit.Disposed || innEntity == null || buyerSlot == 0)
                return;
            byte innOwner = FactionOwnershipTracker.GetOwner(innEntity.ID);
            if (innOwner == buyerSlot)
                return;

            DXEntity buyerCc = FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(buyerSlot);
            if (buyerCc == null || buyerCc.Disposed)
                return;

            Point destCell = buyerCc.Cell;
            Point? free = DXWorldGrid.GetNearestAvailableCell(destCell);
            if (free.HasValue)
                destCell = free.Value;

            hiredUnit.Cell = destCell;
            // Clear any copied Inn CRallyPoint travel order so the mercenary stays at the buyer's base
            object cmdComp = GameBridge.GetCommandableObject(hiredUnit);
            if (cmdComp != null)
                GameBridge.CancelCurrentOrderObject(cmdComp);
        }

        public static void SaveToScriptVariables()
        {
            var vars = GameBridge.GetCurrentLevelScriptVariables();
            if (vars == null) return;

            string encoded = SerializeState();
            if (string.IsNullOrEmpty(encoded))
                vars.Remove(ScriptVarKey);
            else
                vars[ScriptVarKey] = encoded;
        }

        public static void LoadFromScriptVariables()
        {
            var vars = GameBridge.GetCurrentLevelScriptVariables();
            if (vars == null || !vars.TryGetValue(ScriptVarKey, out object raw) || !(raw is string s) || string.IsNullOrEmpty(s))
            {
                lock (_sync)
                {
                    _stores.Clear();
                    _nextPlacedInnShouldBeShared = false;
                    _nextSharedInnBuilderSlot = 0;
                }
                return;
            }
            DeserializeState(s);
        }

        public static string SerializeState()
        {
            lock (_sync)
            {
                if (_stores.Count == 0 && !_nextPlacedInnShouldBeShared)
                    return string.Empty;

                var sb = new StringBuilder();
                sb.Append(_nextPlacedInnShouldBeShared ? "1" : "0");
                sb.Append(':');
                sb.Append(_nextSharedInnBuilderSlot.ToString(CultureInfo.InvariantCulture));

                var sortedIds = new List<ulong>(_stores.Keys);
                sortedIds.Sort();
                for (int i = 0; i < sortedIds.Count; i++)
                {
                    ulong innId = sortedIds[i];
                    var arr = _stores[innId];
                    if (arr == null) continue;
                    sb.Append('|');
                    sb.Append(innId.ToString(CultureInfo.InvariantCulture));
                    for (byte pid = 1; pid <= 3; pid++)
                    {
                        sb.Append(';');
                        var list = arr[pid];
                        if (list != null && list.Count > 0)
                        {
                            for (int k = 0; k < list.Count; k++)
                            {
                                if (k > 0) sb.Append(',');
                                sb.Append((list[k]?.ID ?? 0UL).ToString(CultureInfo.InvariantCulture));
                            }
                        }
                    }
                }
                return sb.ToString();
            }
        }

        public static void DeserializeState(string encoded)
        {
            lock (_sync)
            {
                _stores.Clear();
                _nextPlacedInnShouldBeShared = false;
                _nextSharedInnBuilderSlot = 0;
                if (string.IsNullOrWhiteSpace(encoded)) return;

                string[] chunks = encoded.Split('|');
                string[] hdr = chunks[0].Split(':');
                if (hdr.Length >= 2)
                {
                    _nextPlacedInnShouldBeShared = hdr[0] == "1";
                    if (byte.TryParse(hdr[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte bSlot))
                        _nextSharedInnBuilderSlot = bSlot;
                }

                for (int i = 1; i < chunks.Length; i++)
                {
                    if (string.IsNullOrWhiteSpace(chunks[i])) continue;
                    string[] parts = chunks[i].Split(';');
                    if (parts.Length < 4) continue;
                    if (!ulong.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong innId) || innId == 0UL)
                        continue;

                    var arr = new List<DXEntityTemplate>[4];
                    for (byte pid = 1; pid <= 3; pid++)
                    {
                        arr[pid] = new List<DXEntityTemplate>();
                        string listStr = parts[pid];
                        if (string.IsNullOrEmpty(listStr)) continue;
                        string[] idTokens = listStr.Split(',');
                        for (int k = 0; k < idTokens.Length; k++)
                        {
                            if (ulong.TryParse(idTokens[k], NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong tplId) && tplId != 0UL)
                            {
                                DXEntityTemplate tpl = DXProject.Current?.EntityTemplateFromID(tplId);
                                if (tpl != null)
                                    arr[pid].Add(tpl);
                            }
                        }
                    }
                    _stores[innId] = arr;
                }
            }
        }

        public static ulong ComputeHash()
        {
            unchecked
            {
                const ulong fnvOffset = 14695981039346656037UL;
                const ulong fnvPrime = 1099511628211UL;
                ulong h = fnvOffset;
                lock (_sync)
                {
                    if (_stores.Count == 0 && !_nextPlacedInnShouldBeShared)
                        return 0UL;
                    h ^= _nextPlacedInnShouldBeShared ? 1UL : 0UL;
                    h *= fnvPrime;
                    h ^= _nextSharedInnBuilderSlot;
                    h *= fnvPrime;

                    var sortedIds = new List<ulong>(_stores.Keys);
                    sortedIds.Sort();
                    for (int i = 0; i < sortedIds.Count; i++)
                    {
                        ulong id = sortedIds[i];
                        h ^= id;
                        h *= fnvPrime;
                        var arr = _stores[id];
                        for (byte pid = 1; pid <= 3; pid++)
                        {
                            var list = arr[pid];
                            int cnt = list != null ? list.Count : 0;
                            h ^= (ulong)cnt;
                            h *= fnvPrime;
                            for (int k = 0; k < cnt; k++)
                            {
                                h ^= list[k]?.ID ?? 0UL;
                                h *= fnvPrime;
                            }
                        }
                    }
                }
                return h;
            }
        }
    }
}
