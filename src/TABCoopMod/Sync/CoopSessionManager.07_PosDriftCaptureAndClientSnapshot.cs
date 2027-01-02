using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using DXVision;
using HarmonyLib;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Localization;
using TABCoopMod.Networking;
using TABCoopMod.Patches;
using TABCoopMod.Testing;
using TABCoopMod.UI;
using ZX.GUI;

namespace TABCoopMod.Sync
{
    public static partial class CoopSessionManager
    {
        private static void TrySendPosDriftSync(
            byte targetPlayerId,
            int tick,
            bool applyLifeCorrection,
            bool applyPosCorrection,
            ushort bucketMask,
            bool includeStatic = true,
            bool applyEcon = false,
            bool applyProd = false,
            bool includeStructMeta = false,
            bool includeTargetMeta = false,
            bool includeSpawnMeta = false,
            bool idCounterDrifted = false)
        {
            if (Transport == null || !Transport.IsHost) return;
            if (!_tickPosCache.TryGetValue(tick, out var samples) || samples == null || samples.Count == 0)
                return;

            ushort effectiveMask = bucketMask == 0 ? (ushort)0xFFFF : bucketMask;
            int gen = _asyncGeneration;
            lock (_posSyncBuildInFlightPeers)
            {
                if (!_posSyncBuildInFlightPeers.Add(targetPlayerId))
                    return;
            }

            bool wantStatic = includeStatic || includeStructMeta;
            ulong hostGlobalMaxId = 0UL;
            List<ulong> infectedStructIds = null;
            List<StateHasher.EntityPosSample> filtered = new List<StateHasher.EntityPosSample>(
                effectiveMask == 0xFFFF ? samples.Count : (samples.Count / 4 + 16));
            for (int i = 0; i < samples.Count; i++)
            {
                var s = samples[i];
                if ((s.Id & 0xC000000000000000UL) == 0UL && s.Id > hostGlobalMaxId)
                    hostGlobalMaxId = s.Id;
                if (s.IsStructure && s.IsInfected)
                {
                    if (infectedStructIds == null) infectedStructIds = new List<ulong>(8);
                    infectedStructIds.Add(s.Id);
                }
                if (!wantStatic && !s.IsDynamic) continue;
                if (effectiveMask == 0xFFFF || (effectiveMask & (1 << (int)(s.Id & 0xFUL))) != 0)
                    filtered.Add(s);
            }
            if (infectedStructIds != null && infectedStructIds.Count > 1)
                infectedStructIds.Sort();

            EconSnapshot econSnap = default;
            bool hasEcon = applyEcon && _tickEconCache.TryGetValue(tick, out econSnap);
            bool hasProd = applyProd;
            StateHasher.ProdQueueSample[] prodSnap = null;
            if (hasProd)
            {
                prodSnap = _tickProdCache.TryGetValue(tick, out var pqList) && pqList != null
                    ? pqList.ToArray()
                    : Array.Empty<StateHasher.ProdQueueSample>();
            }

            if (filtered.Count == 0 && !hasEcon && !hasProd)
            {
                lock (_posSyncBuildInFlightPeers)
                    _posSyncBuildInFlightPeers.Remove(targetPlayerId);
                return;
            }

            Dictionary<ulong, StructSampleMeta> structMetaMap = null;
            Dictionary<ulong, DynamicTargetSample> targetMetaMap = null;
            Dictionary<ulong, DynamicSpawnMeta> spawnMetaMap = null;
            bool needMainLoopForMeta = includeStructMeta || includeSpawnMeta;
            bool needFallbackTargetScan = false;
            if (includeTargetMeta && !needMainLoopForMeta)
            {
                for (int i = 0; i < filtered.Count; i++)
                {
                    if (filtered[i].IsDynamic && !filtered[i].HasTargetMeta)
                    {
                        needFallbackTargetScan = true;
                        break;
                    }
                }
            }
            if (needMainLoopForMeta || needFallbackTargetScan)
            {
                var game = DXGame.Current;
                if (game != null)
                {
                    for (int i = 0; i < filtered.Count; i++)
                    {
                        var s = filtered[i];
                        bool wantStruct = includeStructMeta && s.IsStructure;
                        bool wantSpawn = includeSpawnMeta && s.IsDynamic
                            && (!idCounterDrifted || (s.Id & LockstepClock.SpawnerScopedGuidMask) == LockstepClock.SpawnerScopedGuidPrefix);
                        bool wantFallbackTarget = includeTargetMeta && s.IsDynamic && !s.HasTargetMeta;
                        if (!wantStruct && !wantSpawn && !wantFallbackTarget)
                            continue;

                        DXEntity ent = game.GetEntityByID(s.Id);
                        if (ent == null || ent.Disposed) continue;

                        if (wantStruct)
                        {
                            if (GameBridge.TryCaptureStructureMeta(ent, out ulong tplId, out int cx, out int cy, out byte w, out byte h, out float bf))
                            {
                                if (structMetaMap == null) structMetaMap = new Dictionary<ulong, StructSampleMeta>(32);
                                structMetaMap[s.Id] = new StructSampleMeta
                                {
                                    Id = s.Id,
                                    TemplateId = tplId,
                                    CellX = cx,
                                    CellY = cy,
                                    Width = w,
                                    Height = h,
                                    Life = s.Life,
                                    BuildFactor = bf,
                                    OwnerPlayerId = IsMultiFactionActive ? FactionOwnershipTracker.ResolveOrAssignOwner(ent) : (byte)0
                                };
                            }
                        }

                        if (wantFallbackTarget)
                        {
                            GameBridge.GetEntityCombatAndMoveTargets(ent, out ulong tgtId, out float mx, out float my);
                            if (tgtId != 0 || !float.IsNaN(mx) || !GameBridge.IsZombieType(ent.GetType()))
                            {
                                if (targetMetaMap == null) targetMetaMap = new Dictionary<ulong, DynamicTargetSample>(64);
                                targetMetaMap[s.Id] = new DynamicTargetSample
                                {
                                    Id = s.Id,
                                    TargetEntityId = tgtId,
                                    MoveX = mx,
                                    MoveY = my
                                };
                            }
                        }

                        if (wantSpawn)
                        {
                            if (GameBridge.TryCaptureDynamicSpawnMeta(ent, out ulong dTplId, out byte teamRaw, out ulong dTgtId, out bool dAtkCc, out bool dIsVet, out int dExp))
                            {
                                if (spawnMetaMap == null) spawnMetaMap = new Dictionary<ulong, DynamicSpawnMeta>(64);
                                spawnMetaMap[s.Id] = new DynamicSpawnMeta
                                {
                                    Id = s.Id,
                                    TemplateId = dTplId,
                                    TeamRaw = teamRaw,
                                    TargetEntityId = dTgtId,
                                    OwnerPlayerId = IsMultiFactionActive && teamRaw == 0 ? FactionOwnershipTracker.ResolveOrAssignOwner(ent) : (byte)0,
                                    AttackCommandCenter = dAtkCc,
                                    IsVeteran = dIsVet,
                                    Experience = dExp
                                };
                            }
                        }
                    }
                }
            }

            bool hasStructMeta = includeStructMeta && structMetaMap != null && structMetaMap.Count > 0;
            bool hasSpawnMeta = includeSpawnMeta && spawnMetaMap != null && spawnMetaMap.Count > 0;
            bool useCompactV2 = _useCompactWireProtocol;
            int seq = ++_posSyncSeq;
            Task.Run(() =>
            {
                try
                {
                    if (gen != _asyncGeneration) return;

                    if (includeTargetMeta)
                    {
                        for (int i = 0; i < filtered.Count; i++)
                        {
                            var fs = filtered[i];
                            if (!fs.IsDynamic || !fs.HasTargetMeta) continue;
                            if (fs.TargetEntityId != 0UL || !float.IsNaN(fs.MoveX) || !fs.IsZombie)
                            {
                                if (targetMetaMap == null)
                                    targetMetaMap = new Dictionary<ulong, DynamicTargetSample>(64);
                                targetMetaMap[fs.Id] = new DynamicTargetSample
                                {
                                    Id = fs.Id,
                                    TargetEntityId = fs.TargetEntityId,
                                    MoveX = fs.MoveX,
                                    MoveY = fs.MoveY
                                };
                            }
                        }
                    }

                    bool hasTargetMeta = includeTargetMeta && targetMetaMap != null && targetMetaMap.Count > 0;
                    ushort sentMask = effectiveMask;
                    byte flags = (byte)(
                        (applyLifeCorrection ? 1 : 0)
                        | (applyPosCorrection ? 2 : 0)
                        | (wantStatic ? 4 : 0)
                        | (hasEcon ? 8 : 0)
                        | (hasProd ? 16 : 0)
                        | (hasStructMeta ? 32 : 0)
                        | (hasTargetMeta ? 64 : 0)
                        | (hasSpawnMeta ? 128 : 0));

                    byte[] compressed;
                    if (useCompactV2)
                    {
                        filtered.Sort((a, b) => a.Id.CompareTo(b.Id));
                        int baselineSeq = 0;
                        Dictionary<ulong, DriftBaselineEntry> baselineSamples = null;
                        lock (_driftBaselineLock)
                        {
                            if (_hostAckedBaselineByPeer.TryGetValue(targetPlayerId, out var acked) && acked.Seq > 0 && acked.Samples != null)
                            {
                                baselineSeq = acked.Seq;
                                baselineSamples = acked.Samples;
                            }
                        }
                        var nextBaseline = new Dictionary<ulong, DriftBaselineEntry>(filtered.Count);

                        int estCap = filtered.Count * 10 + 128
                            + (hasStructMeta ? structMetaMap.Count * 24 : 0)
                            + (hasTargetMeta ? targetMetaMap.Count * 16 : 0)
                            + (hasSpawnMeta ? spawnMetaMap.Count * 18 : 0);
                        using (var rawMs = new MemoryStream(estCap))
                        using (var bw = new BinaryWriter(rawMs))
                        {
                            bw.Write((ushort)0x0000); // v8 compact sentinel (sentMask is always non-zero)
                            bw.Write((byte)8);
                            bw.Write(sentMask);
                            bw.Write(flags);
                            bw.Write(seq);
                            bw.Write(baselineSeq);
                            NetCommand.WriteVarUInt64(bw, hostGlobalMaxId);
                            bw.Write((byte)(idCounterDrifted ? 1 : 0));
                            NetCommand.WriteVarUInt32(bw, (uint)filtered.Count);

                            ulong prevId = 0UL;
                            for (int i = 0; i < filtered.Count; i++)
                            {
                                var fs = filtered[i];
                                ulong id = fs.Id;
                                byte kind = EncodeSampleKind(in fs);
                                NetCommand.WriteVarUInt64(bw, id - prevId);
                                prevId = id;
                                nextBaseline[id] = new DriftBaselineEntry { X = fs.X, Y = fs.Y, Life = fs.Life, Kind = kind };

                                DynamicTargetSample tm = default;
                                StructSampleMeta sm = default;
                                DynamicSpawnMeta dsm = default;
                                bool hasT = hasTargetMeta && targetMetaMap.TryGetValue(id, out tm);
                                bool hasS = hasStructMeta && structMetaMap.TryGetValue(id, out sm);
                                bool hasD = hasSpawnMeta && spawnMetaMap.TryGetValue(id, out dsm);

                                if (baselineSamples != null && !hasT && !hasS && !hasD
                                    && baselineSamples.TryGetValue(id, out var prevS)
                                    && prevS.Kind == kind
                                    && prevS.Life == fs.Life
                                    && Math.Abs(prevS.X - fs.X) < 0.002f
                                    && Math.Abs(prevS.Y - fs.Y) < 0.002f)
                                {
                                    bw.Write((byte)0x01); // FlagUnchangedFromBaseline
                                    continue;
                                }

                                ulong packedXY = 0UL;
                                bool isPacked = TryPackPos5B(fs.X, fs.Y, out packedXY);
                                byte eFlags = (byte)((kind & 0x03) << 6); // bits 6..7 = 2-bit entity kind
                                if (fs.Life != 0) eFlags |= 0x02;
                                if (isPacked) eFlags |= 0x04;
                                if (hasT) eFlags |= 0x08;
                                if (hasS) eFlags |= 0x10;
                                if (hasD) eFlags |= 0x20;
                                bw.Write(eFlags);

                                if ((eFlags & 0x02) != 0) NetCommand.WriteZigZagVarInt32(bw, fs.Life);
                                if (isPacked)
                                    WritePacked5B(bw, packedXY);
                                else
                                {
                                    bw.Write(fs.X);
                                    bw.Write(fs.Y);
                                }

                                if (hasT)
                                {
                                    bool hasMove = !float.IsNaN(tm.MoveX) && !float.IsNaN(tm.MoveY);
                                    byte tf = (byte)((tm.TargetEntityId != 0UL ? 1 : 0) | (hasMove ? 2 : 0));
                                    bw.Write(tf);
                                    if ((tf & 1) != 0) bw.Write(tm.TargetEntityId);
                                    if ((tf & 2) != 0) { bw.Write(tm.MoveX); bw.Write(tm.MoveY); }
                                }
                                if (hasS)
                                {
                                    bw.Write(sm.TemplateId);
                                    NetCommand.WriteZigZagVarInt32(bw, sm.CellX);
                                    NetCommand.WriteZigZagVarInt32(bw, sm.CellY);
                                    bw.Write(sm.Width);
                                    bw.Write(sm.Height);
                                    bw.Write(sm.BuildFactor);
                                    bw.Write(sm.OwnerPlayerId);
                                }
                                if (hasD)
                                {
                                    bw.Write(dsm.TemplateId);
                                    bw.Write(dsm.TeamRaw);
                                    bw.Write(dsm.TargetEntityId);
                                    bw.Write(dsm.OwnerPlayerId);
                                    WriteDynamicSpawnFlagsAndExp(bw, dsm.AttackCommandCenter, dsm.IsVeteran, dsm.Experience);
                                }
                            }

                            if (hasEcon)
                            {
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.Gold);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.Wood);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.Stone);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.Iron);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.Oil);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.FoodReserved);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.WorkersReserved);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.EnergyReserved);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.WoodProdRes);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.StoneProdRes);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.IronProdRes);
                                NetCommand.WriteZigZagVarInt32(bw, econSnap.OilProdRes);
                                WriteTechEntries(bw, econSnap.Techs, compact: true);
                                byte fCount = econSnap.Factions != null ? (byte)econSnap.Factions.Length : (byte)0;
                                bw.Write(fCount);
                                for (int fi = 0; fi < fCount; fi++)
                                {
                                    var fe = econSnap.Factions[fi];
                                    bw.Write(fe.PlayerId);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.Gold);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.Wood);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.Stone);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.Iron);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.Oil);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.FoodReserved);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.WorkersReserved);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.EnergyReserved);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.WoodProdRes);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.StoneProdRes);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.IronProdRes);
                                    NetCommand.WriteZigZagVarInt32(bw, fe.OilProdRes);
                                    WriteTechEntries(bw, fe.Techs, compact: true);
                                }
                                WriteCoopTechAsyncState(bw, in econSnap);
                            }
                            if (hasProd)
                            {
                                int pCount = prodSnap != null ? prodSnap.Length : 0;
                                NetCommand.WriteVarUInt32(bw, (uint)pCount);
                                for (int i = 0; i < pCount; i++)
                                {
                                    var pq = prodSnap[i];
                                    bw.Write(pq.EntityId);
                                    int len = pq.CommandIds != null ? Math.Min(255, pq.CommandIds.Length) : 0;
                                    bw.Write((byte)len);
                                    for (int j = 0; j < len; j++)
                                        NetCommand.WriteZigZagVarInt32(bw, pq.CommandIds[j]);
                                }
                            }
                            int infCount = infectedStructIds != null ? infectedStructIds.Count : 0;
                            NetCommand.WriteVarUInt32(bw, (uint)infCount);
                            ulong prevInfId = 0UL;
                            for (int i = 0; i < infCount; i++)
                            {
                                ulong curInfId = infectedStructIds[i];
                                NetCommand.WriteVarUInt64(bw, curInfId - prevInfId);
                                prevInfId = curInfId;
                            }
                            bw.Flush();
                            byte[] rawBytes = rawMs.ToArray();
                            using (var outMs = new MemoryStream(Math.Max(64, rawBytes.Length / 3)))
                            {
                                using (var ds = new DeflateStream(outMs, CompressionLevel.Fastest, leaveOpen: true))
                                    ds.Write(rawBytes, 0, rawBytes.Length);
                                compressed = outMs.ToArray();
                            }
                        }

                        if (gen != _asyncGeneration) return;
                        lock (_driftBaselineLock)
                        {
                            _hostPendingBaselinesBySeq[seq] = new HostPendingBaseline
                            {
                                PeerId = targetPlayerId,
                                Tick = tick,
                                Seq = seq,
                                Samples = nextBaseline
                            };
                        }
                    }
                    else
                    {
                        int estCap = filtered.Count * 20 + 64
                            + (hasStructMeta ? structMetaMap.Count * 32 : 0)
                            + (hasTargetMeta ? targetMetaMap.Count * 24 : 0)
                            + (hasSpawnMeta ? spawnMetaMap.Count * 25 : 0);
                        using (var rawMs = new MemoryStream(estCap))
                        using (var bw = new BinaryWriter(rawMs))
                        {
                            bw.Write(sentMask);
                            bw.Write(flags);
                            bw.Write(filtered.Count);
                            for (int i = 0; i < filtered.Count; i++)
                            {
                                bw.Write(filtered[i].Id);
                                bw.Write(filtered[i].X);
                                bw.Write(filtered[i].Y);
                                bw.Write(filtered[i].Life);
                            }
                            if (hasEcon)
                            {
                                bw.Write(econSnap.Gold);
                                bw.Write(econSnap.Wood);
                                bw.Write(econSnap.Stone);
                                bw.Write(econSnap.Iron);
                                bw.Write(econSnap.Oil);
                                bw.Write(econSnap.FoodReserved);
                                bw.Write(econSnap.WorkersReserved);
                                bw.Write(econSnap.EnergyReserved);
                                bw.Write(econSnap.WoodProdRes);
                                bw.Write(econSnap.StoneProdRes);
                                bw.Write(econSnap.IronProdRes);
                                bw.Write(econSnap.OilProdRes);
                                WriteTechEntries(bw, econSnap.Techs, compact: false);
                                byte fCount = econSnap.Factions != null ? (byte)econSnap.Factions.Length : (byte)0;
                                bw.Write(fCount);
                                for (int fi = 0; fi < fCount; fi++)
                                {
                                    var fe = econSnap.Factions[fi];
                                    bw.Write(fe.PlayerId);
                                    bw.Write(fe.Gold);
                                    bw.Write(fe.Wood);
                                    bw.Write(fe.Stone);
                                    bw.Write(fe.Iron);
                                    bw.Write(fe.Oil);
                                    bw.Write(fe.FoodReserved);
                                    bw.Write(fe.WorkersReserved);
                                    bw.Write(fe.EnergyReserved);
                                    bw.Write(fe.WoodProdRes);
                                    bw.Write(fe.StoneProdRes);
                                    bw.Write(fe.IronProdRes);
                                    bw.Write(fe.OilProdRes);
                                    WriteTechEntries(bw, fe.Techs, compact: false);
                                }
                                WriteCoopTechAsyncState(bw, in econSnap);
                            }
                            if (hasProd)
                            {
                                int pCount = prodSnap != null ? prodSnap.Length : 0;
                                bw.Write(pCount);
                                for (int i = 0; i < pCount; i++)
                                {
                                    var pq = prodSnap[i];
                                    bw.Write(pq.EntityId);
                                    int len = pq.CommandIds != null ? Math.Min(255, pq.CommandIds.Length) : 0;
                                    bw.Write((byte)len);
                                    for (int j = 0; j < len; j++)
                                        bw.Write(pq.CommandIds[j]);
                                }
                            }
                            if (hasStructMeta)
                            {
                                bw.Write(structMetaMap.Count);
                                foreach (var sm in structMetaMap.Values)
                                {
                                    bw.Write(sm.Id);
                                    bw.Write(sm.TemplateId);
                                    bw.Write(sm.CellX);
                                    bw.Write(sm.CellY);
                                    bw.Write(sm.Width);
                                    bw.Write(sm.Height);
                                    bw.Write(sm.Life);
                                    bw.Write(sm.BuildFactor);
                                    bw.Write(sm.OwnerPlayerId);
                                }
                            }
                            if (hasTargetMeta)
                            {
                                bw.Write(targetMetaMap.Count);
                                foreach (var tm in targetMetaMap.Values)
                                {
                                    bw.Write(tm.Id);
                                    bw.Write(tm.TargetEntityId);
                                    bw.Write(tm.MoveX);
                                    bw.Write(tm.MoveY);
                                }
                            }
                            if (hasSpawnMeta)
                            {
                                bw.Write(spawnMetaMap.Count);
                                foreach (var dsm in spawnMetaMap.Values)
                                {
                                    bw.Write(dsm.Id);
                                    bw.Write(dsm.TemplateId);
                                    bw.Write(dsm.TeamRaw);
                                    bw.Write(dsm.TargetEntityId);
                                    bw.Write(dsm.OwnerPlayerId);
                                    WriteDynamicSpawnFlagsAndExp(bw, dsm.AttackCommandCenter, dsm.IsVeteran, dsm.Experience);
                                }
                            }
                            bw.Flush();
                            byte[] rawBytes = rawMs.ToArray();
                            using (var outMs = new MemoryStream(Math.Max(64, rawBytes.Length / 2)))
                            {
                                using (var ds = new DeflateStream(outMs, CompressionLevel.Fastest, leaveOpen: true))
                                    ds.Write(rawBytes, 0, rawBytes.Length);
                                compressed = outMs.ToArray();
                            }
                        }
                    }

                    if (gen != _asyncGeneration) return;

                    int totalLen = compressed.Length;
                    int totalChunks = Math.Max(1, (totalLen + ChunkSizeBytes - 1) / ChunkSizeBytes);
                    var chunks = new List<byte[]>(totalChunks);
                    for (int idx = 0; idx < totalChunks; idx++)
                    {
                        int offset = idx * ChunkSizeBytes;
                        int len = Math.Min(ChunkSizeBytes, totalLen - offset);
                        var chunk = new byte[len];
                        Buffer.BlockCopy(compressed, offset, chunk, 0, len);
                        chunks.Add(chunk);
                    }

                    _outgoingPosSyncQueue.Enqueue(new OutgoingPosSyncBatch
                    {
                        Generation = gen,
                        TargetPlayerId = targetPlayerId,
                        Seq = seq,
                        Tick = tick,
                        ApplyCorrection = applyLifeCorrection,
                        TotalCompressedLen = totalLen,
                        Chunks = chunks
                    });
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[AsyncPosAlign] Async compress failed: {ex.Message}");
                }
                finally
                {
                    lock (_posSyncBuildInFlightPeers)
                        _posSyncBuildInFlightPeers.Remove(targetPlayerId);
                }
            });
        }

        private static void OnPosDriftSyncChunkReceived(BinaryReader r)
        {
            int seq = r.ReadInt32();
            int tick = r.ReadInt32();
            bool applyCorrection = r.ReadBoolean();
            int totalChunks = r.ReadInt32();
            int chunkIdx = r.ReadInt32();
            int compressedTotalLen = r.ReadInt32();
            int len = r.ReadInt32();
            byte[] part = r.ReadBytes(len);

            if (!_posSyncIncoming.TryGetValue(seq, out var buf))
            {
                buf = new PosSyncReceiveBuffer
                {
                    SimTick = tick,
                    ApplyCorrection = applyCorrection,
                    TotalChunks = totalChunks,
                    CompressedTotalLen = compressedTotalLen
                };
                _posSyncIncoming[seq] = buf;
            }
            buf.Chunks[chunkIdx] = part;
            if (buf.Chunks.Count < buf.TotalChunks) return;

            _posSyncIncoming.Remove(seq);
            // Prune stale incomplete sequences if any
            if (_posSyncIncoming.Count > 4) _posSyncIncoming.Clear();

            byte[] compressed = new byte[buf.CompressedTotalLen];
            int offset = 0;
            for (int i = 0; i < buf.TotalChunks; i++)
            {
                if (!buf.Chunks.TryGetValue(i, out byte[] p)) return;
                Buffer.BlockCopy(p, 0, compressed, offset, p.Length);
                offset += p.Length;
            }

            bool hasClientPos = _tickPosCache.TryGetValue(buf.SimTick, out var clientSamples) && clientSamples != null;
            if (!hasClientPos)
                ModLogger.Warn($"[AsyncPosAlign] No cached client positions for Tick {buf.SimTick}; updating baseline only.");

            var clientSnapshot = hasClientPos ? clientSamples.ToArray() : Array.Empty<StateHasher.EntityPosSample>();
            EconSnapshot clientEcon = default;
            bool hasClientEcon = hasClientPos && _tickEconCache.TryGetValue(buf.SimTick, out clientEcon);
            StateHasher.ProdQueueSample[] clientProdSnap =
                hasClientPos && _tickProdCache.TryGetValue(buf.SimTick, out var clientProdList) && clientProdList != null
                    ? clientProdList.ToArray()
                    : Array.Empty<StateHasher.ProdQueueSample>();
            int gen = _asyncGeneration;
            int simTick = buf.SimTick;
            bool apply = buf.ApplyCorrection;

            Task.Run(() =>
            {
                try
                {
                    if (gen != _asyncGeneration) return;

                    int count;
                    ushort hostMask;
                    bool flagApplyLife;
                    bool flagApplyPos;
                    bool flagIncludeStatic;
                    bool flagHasEcon;
                    bool flagHasProd;
                    bool flagHasStructMeta;
                    bool flagHasTargetMeta;
                    bool flagHasSpawnMeta;
                    bool hasSampleKind = false;
                    bool hasInfectedSet = false;
                    bool hasTechPayload = false;
                    bool flagIdCounterDrifted = false;
                    ulong hostGlobalMaxId = 0UL;
                    int decodedChunkSeq = 0;
                    int baselineSeqUsed = 0;
                    int missingBaselineCount = 0;
                    List<StateHasher.EntityPosSample> hostSamples;
                    EconSnapshot hostEcon = default;
                    List<StateHasher.ProdQueueSample> hostProds = null;
                    List<StructSampleMeta> hostStructMetas = null;
                    HashSet<ulong> hostInfectedSet = null;
                    Dictionary<ulong, DynamicTargetSample> hostTargetMetas = null;
                    List<DynamicSpawnMeta> hostSpawnMetas = null;
                    using (var inMs = new MemoryStream(compressed))
                    using (var ds = new DeflateStream(inMs, CompressionMode.Decompress))
                    using (var br = new BinaryReader(ds))
                    {
                        ushort firstU16 = br.ReadUInt16();
                        if (firstU16 == 0)
                        {
                            byte ver = br.ReadByte();
                            if (ver < 2 || ver > 8) throw new InvalidDataException($"Unsupported PosDriftSync v{ver}");
                            hasSampleKind = ver >= 3;
                            hasInfectedSet = ver >= 5;
                            hasTechPayload = ver >= 6;
                            hostMask = br.ReadUInt16();
                            byte flags = br.ReadByte();
                            flagApplyLife = (flags & 1) != 0;
                            flagApplyPos = (flags & 2) != 0;
                            flagIncludeStatic = (flags & 4) != 0;
                            flagHasEcon = (flags & 8) != 0;
                            flagHasProd = (flags & 16) != 0;
                            flagHasStructMeta = (flags & 32) != 0;
                            flagHasTargetMeta = (flags & 64) != 0;
                            flagHasSpawnMeta = (flags & 128) != 0;
                            int chunkSeq = br.ReadInt32();
                            int baselineSeq = br.ReadInt32();
                            if (ver >= 4)
                            {
                                hostGlobalMaxId = NetCommand.ReadVarUInt64(br);
                                byte extFlags = br.ReadByte();
                                flagIdCounterDrifted = (extFlags & 1) != 0;
                            }
                            decodedChunkSeq = chunkSeq;
                            baselineSeqUsed = baselineSeq;
                            count = (int)NetCommand.ReadVarUInt32(br);

                            Dictionary<ulong, StateHasher.EntityPosSample> prevBase = null;
                            if (baselineSeq != 0)
                            {
                                lock (_driftBaselineLock)
                                {
                                    if (!_clientDriftBaselinesBySeq.TryGetValue(baselineSeq, out prevBase)
                                        && _clientPrevDriftSeq == baselineSeq && _clientPrevDriftSamples != null)
                                    {
                                        prevBase = _clientPrevDriftSamples;
                                    }
                                }
                            }

                            hostSamples = new List<StateHasher.EntityPosSample>(count);
                            var nextBase = new Dictionary<ulong, StateHasher.EntityPosSample>(count);
                            if (flagHasTargetMeta) hostTargetMetas = new Dictionary<ulong, DynamicTargetSample>(Math.Min(count, 256));
                            if (flagHasStructMeta) hostStructMetas = new List<StructSampleMeta>(32);
                            if (flagHasSpawnMeta) hostSpawnMetas = new List<DynamicSpawnMeta>(64);

                            ulong prevId = 0UL;
                            for (int i = 0; i < count; i++)
                            {
                                ulong id = prevId + NetCommand.ReadVarUInt64(br);
                                prevId = id;
                                byte eFlags = br.ReadByte();
                                StateHasher.EntityPosSample sample;
                                if ((eFlags & 0x01) != 0)
                                {
                                    if (prevBase != null && prevBase.TryGetValue(id, out var bs))
                                        sample = bs;
                                    else
                                    {
                                        // Never fabricate a zero (X=0, Y=0, Life=0) sample when baseline history is missing.
                                        missingBaselineCount++;
                                        continue;
                                    }
                                }
                                else
                                {
                                    int life = (eFlags & 0x02) != 0 ? NetCommand.ReadZigZagVarInt32(br) : 0;
                                    float sx, sy;
                                    if ((eFlags & 0x04) != 0)
                                        ReadPacked5B(br, out sx, out sy);
                                    else
                                    {
                                        sx = br.ReadSingle();
                                        sy = br.ReadSingle();
                                    }
                                    if (hasSampleKind)
                                    {
                                        byte kind = (byte)((eFlags >> 6) & 0x03);
                                        sample = new StateHasher.EntityPosSample
                                        {
                                            Id = id,
                                            X = sx,
                                            Y = sy,
                                            Life = life,
                                            IsDynamic = kind == SampleKindDynamicNonZombie || kind == SampleKindDynamicZombie,
                                            IsStructure = kind == SampleKindStructure,
                                            IsZombie = kind == SampleKindDynamicZombie
                                        };
                                    }
                                    else
                                    {
                                        sample = new StateHasher.EntityPosSample { Id = id, X = sx, Y = sy, Life = life };
                                    }

                                    if ((eFlags & 0x08) != 0)
                                    {
                                        byte tf = br.ReadByte();
                                        ulong tgtId = (tf & 1) != 0 ? br.ReadUInt64() : 0UL;
                                        float mx = float.NaN, my = float.NaN;
                                        if ((tf & 2) != 0) { mx = br.ReadSingle(); my = br.ReadSingle(); }
                                        if (hostTargetMetas == null) hostTargetMetas = new Dictionary<ulong, DynamicTargetSample>();
                                        hostTargetMetas[id] = new DynamicTargetSample { Id = id, TargetEntityId = tgtId, MoveX = mx, MoveY = my };
                                    }
                                    if ((eFlags & 0x10) != 0)
                                    {
                                        if (hostStructMetas == null) hostStructMetas = new List<StructSampleMeta>();
                                        hostStructMetas.Add(new StructSampleMeta
                                        {
                                            Id = id,
                                            TemplateId = br.ReadUInt64(),
                                            CellX = NetCommand.ReadZigZagVarInt32(br),
                                            CellY = NetCommand.ReadZigZagVarInt32(br),
                                            Width = br.ReadByte(),
                                            Height = br.ReadByte(),
                                            Life = life,
                                            BuildFactor = br.ReadSingle(),
                                            OwnerPlayerId = br.ReadByte()
                                        });
                                    }
                                    if ((eFlags & 0x20) != 0)
                                    {
                                        if (hostSpawnMetas == null) hostSpawnMetas = new List<DynamicSpawnMeta>();
                                        ulong dTplId = br.ReadUInt64();
                                        byte dTeamRaw = br.ReadByte();
                                        ulong dTgtId = br.ReadUInt64();
                                        byte dOwnerPid = br.ReadByte();
                                        ReadDynamicSpawnFlagsAndExp(br, ver, out bool dAtkCc, out bool dIsVet, out int dExp);
                                        hostSpawnMetas.Add(new DynamicSpawnMeta
                                        {
                                            Id = id,
                                            TemplateId = dTplId,
                                            TeamRaw = dTeamRaw,
                                            TargetEntityId = dTgtId,
                                            OwnerPlayerId = dOwnerPid,
                                            AttackCommandCenter = dAtkCc,
                                            IsVeteran = dIsVet,
                                            Experience = dExp
                                        });
                                    }
                                }
                                hostSamples.Add(sample);
                                nextBase[id] = sample;
                            }

                            lock (_driftBaselineLock)
                            {
                                if (missingBaselineCount == 0 && chunkSeq > 0)
                                {
                                    _clientPrevDriftSeq = chunkSeq;
                                    _clientPrevDriftSamples = nextBase;
                                    if (!_clientDriftBaselinesBySeq.ContainsKey(chunkSeq))
                                        _clientDriftBaselineOrder.Enqueue(chunkSeq);
                                    _clientDriftBaselinesBySeq[chunkSeq] = nextBase;
                                    while (_clientDriftBaselineOrder.Count > ClientDriftBaselineHistoryLimit)
                                    {
                                        int evictSeq = _clientDriftBaselineOrder.Dequeue();
                                        if (evictSeq != chunkSeq)
                                            _clientDriftBaselinesBySeq.Remove(evictSeq);
                                    }
                                }
                                else if (missingBaselineCount > 0)
                                {
                                    _clientPrevDriftSeq = 0;
                                    _clientPrevDriftSamples = null;
                                    _clientDriftBaselinesBySeq.Clear();
                                    _clientDriftBaselineOrder.Clear();
                                }
                            }

                            if (flagHasEcon)
                            {
                                hostEcon = new EconSnapshot
                                {
                                    Gold = NetCommand.ReadZigZagVarInt32(br),
                                    Wood = NetCommand.ReadZigZagVarInt32(br),
                                    Stone = NetCommand.ReadZigZagVarInt32(br),
                                    Iron = NetCommand.ReadZigZagVarInt32(br),
                                    Oil = NetCommand.ReadZigZagVarInt32(br),
                                    FoodReserved = NetCommand.ReadZigZagVarInt32(br),
                                    WorkersReserved = NetCommand.ReadZigZagVarInt32(br),
                                    EnergyReserved = NetCommand.ReadZigZagVarInt32(br),
                                    WoodProdRes = NetCommand.ReadZigZagVarInt32(br),
                                    StoneProdRes = NetCommand.ReadZigZagVarInt32(br),
                                    IronProdRes = NetCommand.ReadZigZagVarInt32(br),
                                    OilProdRes = NetCommand.ReadZigZagVarInt32(br),
                                    Techs = hasTechPayload ? ReadTechEntries(br, compact: true) : null
                                };
                                byte fCount = br.ReadByte();
                                if (fCount > 0)
                                {
                                    var fList = new FactionEconEntry[fCount];
                                    for (int fi = 0; fi < fCount; fi++)
                                    {
                                        fList[fi] = new FactionEconEntry
                                        {
                                            PlayerId = br.ReadByte(),
                                            Gold = NetCommand.ReadZigZagVarInt32(br),
                                            Wood = NetCommand.ReadZigZagVarInt32(br),
                                            Stone = NetCommand.ReadZigZagVarInt32(br),
                                            Iron = NetCommand.ReadZigZagVarInt32(br),
                                            Oil = NetCommand.ReadZigZagVarInt32(br),
                                            FoodReserved = NetCommand.ReadZigZagVarInt32(br),
                                            WorkersReserved = NetCommand.ReadZigZagVarInt32(br),
                                            EnergyReserved = NetCommand.ReadZigZagVarInt32(br),
                                            WoodProdRes = NetCommand.ReadZigZagVarInt32(br),
                                            StoneProdRes = NetCommand.ReadZigZagVarInt32(br),
                                            IronProdRes = NetCommand.ReadZigZagVarInt32(br),
                                            OilProdRes = NetCommand.ReadZigZagVarInt32(br),
                                            Techs = hasTechPayload ? ReadTechEntries(br, compact: true) : null
                                        };
                                    }
                                    hostEcon.Factions = fList;
                                }
                                if (hasTechPayload)
                                    ReadCoopTechAsyncState(br, ref hostEcon);
                            }
                            if (flagHasProd)
                            {
                                int pCount = (int)NetCommand.ReadVarUInt32(br);
                                hostProds = new List<StateHasher.ProdQueueSample>(pCount);
                                for (int i = 0; i < pCount; i++)
                                {
                                    ulong eid = br.ReadUInt64();
                                    int len = br.ReadByte();
                                    var cmdIds = len > 0 ? new int[len] : Array.Empty<int>();
                                    for (int j = 0; j < len; j++)
                                        cmdIds[j] = NetCommand.ReadZigZagVarInt32(br);
                                    hostProds.Add(new StateHasher.ProdQueueSample { EntityId = eid, CommandIds = cmdIds });
                                }
                            }
                            if (hasInfectedSet)
                            {
                                int infCount = (int)NetCommand.ReadVarUInt32(br);
                                if (infCount > 0)
                                {
                                    hostInfectedSet = new HashSet<ulong>();
                                    ulong prevInfId = 0UL;
                                    for (int i = 0; i < infCount; i++)
                                    {
                                        ulong curInfId = prevInfId + NetCommand.ReadVarUInt64(br);
                                        prevInfId = curInfId;
                                        hostInfectedSet.Add(curInfId);
                                    }
                                }
                            }
                        }
                        else
                        {
                            hostMask = firstU16;
                            byte flags = br.ReadByte();
                            flagApplyLife = (flags & 1) != 0;
                            flagApplyPos = (flags & 2) != 0;
                            flagIncludeStatic = (flags & 4) != 0;
                            flagHasEcon = (flags & 8) != 0;
                            flagHasProd = (flags & 16) != 0;
                            flagHasStructMeta = (flags & 32) != 0;
                            flagHasTargetMeta = (flags & 64) != 0;
                            flagHasSpawnMeta = (flags & 128) != 0;
                            count = br.ReadInt32();
                            hostSamples = new List<StateHasher.EntityPosSample>(count);
                            for (int i = 0; i < count; i++)
                            {
                                hostSamples.Add(new StateHasher.EntityPosSample
                                {
                                    Id = br.ReadUInt64(),
                                    X = br.ReadSingle(),
                                    Y = br.ReadSingle(),
                                    Life = br.ReadInt32()
                                });
                            }
                            if (flagHasEcon)
                            {
                                hostEcon = new EconSnapshot
                                {
                                    Gold = br.ReadInt32(),
                                    Wood = br.ReadInt32(),
                                    Stone = br.ReadInt32(),
                                    Iron = br.ReadInt32(),
                                    Oil = br.ReadInt32(),
                                    FoodReserved = br.ReadInt32(),
                                    WorkersReserved = br.ReadInt32(),
                                    EnergyReserved = br.ReadInt32(),
                                    WoodProdRes = br.ReadInt32(),
                                    StoneProdRes = br.ReadInt32(),
                                    IronProdRes = br.ReadInt32(),
                                    OilProdRes = br.ReadInt32(),
                                    Techs = ReadTechEntries(br, compact: false)
                                };
                                byte fCount = br.ReadByte();
                                if (fCount > 0)
                                {
                                    var fList = new FactionEconEntry[fCount];
                                    for (int fi = 0; fi < fCount; fi++)
                                    {
                                        fList[fi] = new FactionEconEntry
                                        {
                                            PlayerId = br.ReadByte(),
                                            Gold = br.ReadInt32(),
                                            Wood = br.ReadInt32(),
                                            Stone = br.ReadInt32(),
                                            Iron = br.ReadInt32(),
                                            Oil = br.ReadInt32(),
                                            FoodReserved = br.ReadInt32(),
                                            WorkersReserved = br.ReadInt32(),
                                            EnergyReserved = br.ReadInt32(),
                                            WoodProdRes = br.ReadInt32(),
                                            StoneProdRes = br.ReadInt32(),
                                            IronProdRes = br.ReadInt32(),
                                            OilProdRes = br.ReadInt32(),
                                            Techs = ReadTechEntries(br, compact: false)
                                        };
                                    }
                                    hostEcon.Factions = fList;
                                }
                                ReadCoopTechAsyncState(br, ref hostEcon);
                            }
                            if (flagHasProd)
                            {
                                int pCount = br.ReadInt32();
                                hostProds = new List<StateHasher.ProdQueueSample>(pCount);
                                for (int i = 0; i < pCount; i++)
                                {
                                    ulong eid = br.ReadUInt64();
                                    int len = br.ReadByte();
                                    var cmdIds = len > 0 ? new int[len] : Array.Empty<int>();
                                    for (int j = 0; j < len; j++)
                                        cmdIds[j] = br.ReadInt32();
                                    hostProds.Add(new StateHasher.ProdQueueSample { EntityId = eid, CommandIds = cmdIds });
                                }
                            }
                            if (flagHasStructMeta)
                            {
                                int sCount = br.ReadInt32();
                                hostStructMetas = new List<StructSampleMeta>(sCount);
                                for (int i = 0; i < sCount; i++)
                                {
                                    hostStructMetas.Add(new StructSampleMeta
                                    {
                                        Id = br.ReadUInt64(),
                                        TemplateId = br.ReadUInt64(),
                                        CellX = br.ReadInt32(),
                                        CellY = br.ReadInt32(),
                                        Width = br.ReadByte(),
                                        Height = br.ReadByte(),
                                        Life = br.ReadInt32(),
                                        BuildFactor = br.ReadSingle(),
                                        OwnerPlayerId = br.ReadByte()
                                    });
                                }
                            }
                            if (flagHasTargetMeta)
                            {
                                int tCount = br.ReadInt32();
                                hostTargetMetas = new Dictionary<ulong, DynamicTargetSample>(tCount);
                                for (int i = 0; i < tCount; i++)
                                {
                                    var tm = new DynamicTargetSample
                                    {
                                        Id = br.ReadUInt64(),
                                        TargetEntityId = br.ReadUInt64(),
                                        MoveX = br.ReadSingle(),
                                        MoveY = br.ReadSingle()
                                    };
                                    hostTargetMetas[tm.Id] = tm;
                                }
                            }
                            if (flagHasSpawnMeta)
                            {
                                int dCount = br.ReadInt32();
                                hostSpawnMetas = new List<DynamicSpawnMeta>(dCount);
                                for (int i = 0; i < dCount; i++)
                                {
                                    ulong dId = br.ReadUInt64();
                                    ulong dTplId = br.ReadUInt64();
                                    byte dTeamRaw = br.ReadByte();
                                    ulong dTgtId = br.ReadUInt64();
                                    byte dOwnerPid = br.ReadByte();
                                    ReadDynamicSpawnFlagsAndExp(br, 8, out bool dAtkCc, out bool dIsVet, out int dExp);
                                    hostSpawnMetas.Add(new DynamicSpawnMeta
                                    {
                                        Id = dId,
                                        TemplateId = dTplId,
                                        TeamRaw = dTeamRaw,
                                        TargetEntityId = dTgtId,
                                        OwnerPlayerId = dOwnerPid,
                                        AttackCommandCenter = dAtkCc,
                                        IsVeteran = dIsVet,
                                        Experience = dExp
                                    });
                                }
                            }
                        }
                    }

                    if (gen != _asyncGeneration) return;

                    if (missingBaselineCount > 0)
                    {
                        ModLogger.Warn($"[AsyncPosAlign] Missing baseline seq={baselineSeqUsed} at Tick {simTick} (missing={missingBaselineCount}/{count}); requesting full baseline.");
                        _incomingPosAlignQueue.Enqueue(new PendingPosAlignApply
                        {
                            Generation = gen,
                            Tick = simTick,
                            BaselineAckSeq = -1,
                            SkipApplyBaselineOnly = true
                        });
                        return;
                    }

                    if (!hasClientPos)
                    {
                        _incomingPosAlignQueue.Enqueue(new PendingPosAlignApply
                        {
                            Generation = gen,
                            Tick = simTick,
                            BaselineAckSeq = decodedChunkSeq,
                            SkipApplyBaselineOnly = true
                        });
                        return;
                    }

                    var clientMap = new Dictionary<ulong, StateHasher.EntityPosSample>(clientSnapshot.Length);
                    for (int i = 0; i < clientSnapshot.Length; i++)
                        clientMap[clientSnapshot[i].Id] = clientSnapshot[i];

                    HashSet<ulong> prevAliveZombies = null;
                    lock (_clientEpochZombieLock)
                    {
                        if (simTick > _clientLastEpochZombieTick)
                        {
                            if (_clientLastEpochAliveZombies.Count > 0)
                                prevAliveZombies = new HashSet<ulong>(_clientLastEpochAliveZombies);
                            _clientLastEpochAliveZombies.Clear();
                            for (int zi = 0; zi < clientSnapshot.Length; zi++)
                            {
                                if (clientSnapshot[zi].IsZombie && clientSnapshot[zi].Life > 0)
                                    _clientLastEpochAliveZombies.Add(clientSnapshot[zi].Id);
                            }
                            _clientLastEpochZombieTick = simTick;
                        }
                    }

                    bool effectiveApplyLife = apply && flagApplyLife;
                    int comparedCount = 0;
                    int drifted001 = 0, drifted01 = 0, drifted1 = 0, drifted5 = 0;
                    int nearPlayerCompared = 0, nearPlayerDrifted001 = 0, nearPlayerDrifted5 = 0, nearPlayerDrifted2 = 0;
                    int lifeDiffCount = 0, missingOnHost = 0, missingOnClient = 0, missingNonZombieOnClient = 0;
                    int idTypeCollisions = 0, suspectedIdShiftCount = 0;
                    float maxDelta = 0f, nearPlayerMaxDelta = 0f;
                    ulong maxDeltaId = 0;
                    ulong hostMaxId = hostGlobalMaxId;
                    double sumSq = 0.0;
                    double nearPlayerSumSq = 0.0;
                    // Coarse 8x8-cell player presence map (64x64 covers up to 512x512 world grids; radius 4 blocks = 32 cells)
                    var nearPlayerTileMask = new bool[64 * 64];
                    for (int ci = 0; ci < clientSnapshot.Length; ci++)
                    {
                        var pcs = clientSnapshot[ci];
                        if (pcs.IsZombie || pcs.Life <= 0 || (!pcs.IsStructure && !pcs.IsDynamic))
                            continue;
                        int bx = Math.Max(0, Math.Min(63, ((int)pcs.X) >> 3));
                        int by = Math.Max(0, Math.Min(63, ((int)pcs.Y) >> 3));
                        int minX = Math.Max(0, bx - 4), maxX = Math.Min(63, bx + 4);
                        int minY = Math.Max(0, by - 4), maxY = Math.Min(63, by + 4);
                        for (int ty = minY; ty <= maxY; ty++)
                        {
                            int row = ty << 6;
                            for (int tx = minX; tx <= maxX; tx++)
                                nearPlayerTileMask[row | tx] = true;
                        }
                    }
                    List<EntityDeltaFix> deltas = apply ? new List<EntityDeltaFix>(64) : null;
                    HashSet<ulong> driftedPosIds15 = (apply && flagHasTargetMeta) ? new HashSet<ulong>() : null;
                    HashSet<ulong> collidedIds = null;
                    List<EntityLifeFix> lifeFixes = effectiveApplyLife ? new List<EntityLifeFix>(64) : null;
                    List<StructInfectionFix> structInfectionFixes = null;
                    List<ulong> favorKillZombiesForHost = null;
                    HashSet<ulong> favorLocallyDeadZombieIds = null;
                    var hostIds = new HashSet<ulong>();
                    var hostSampleMap = (flagHasSpawnMeta || flagHasStructMeta)
                        ? new Dictionary<ulong, StateHasher.EntityPosSample>(hostSamples.Count)
                        : null;
                    HashSet<ulong> hostStructIdSet = null;
                    if (flagHasStructMeta && hostStructMetas != null && hostStructMetas.Count > 0)
                    {
                        hostStructIdSet = new HashSet<ulong>();
                        for (int i = 0; i < hostStructMetas.Count; i++)
                            hostStructIdSet.Add(hostStructMetas[i].Id);
                    }
                    Dictionary<ulong, byte> hostSpawnTeamMap = null;
                    if (flagHasSpawnMeta && hostSpawnMetas != null)
                    {
                        hostSpawnTeamMap = new Dictionary<ulong, byte>(hostSpawnMetas.Count);
                        for (int i = 0; i < hostSpawnMetas.Count; i++)
                            hostSpawnTeamMap[hostSpawnMetas[i].Id] = hostSpawnMetas[i].TeamRaw;
                    }

                    var hostMaxSeqByBucket = new Dictionary<ulong, int>(256);
                    for (int i = 0; i < hostSamples.Count; i++)
                    {
                        var hs = hostSamples[i];
                        hostIds.Add(hs.Id);
                        if (hostSampleMap != null) hostSampleMap[hs.Id] = hs;
                        if ((hs.Id & 0xC000000000000000UL) == 0UL && hs.Id > hostMaxId) hostMaxId = hs.Id;
                        if (LockstepClock.TryDecodeCausalGuid(hs.Id, out ulong hBucket, out int hSeq))
                        {
                            if (!hostMaxSeqByBucket.TryGetValue(hBucket, out int curMax) || hSeq > curMax)
                                hostMaxSeqByBucket[hBucket] = hSeq;
                        }
                        if (!clientMap.TryGetValue(hs.Id, out StateHasher.EntityPosSample cs))
                        {
                            // Dead zombie corpses (Life <= 0) remain PhysicalType == Dynamic for 6s while fading out;
                            // if Client already freed the corpse to DXEntityPool, do not count it as a missing entity.
                            if (hasSampleKind && hs.IsDynamic && hs.IsZombie && hs.Life <= 0)
                                continue;

                            bool isNonZombieHost = (hasSampleKind && !hs.IsZombie)
                                || (hostStructIdSet != null && hostStructIdSet.Contains(hs.Id))
                                || (hostSpawnTeamMap != null
                                    && hostSpawnTeamMap.TryGetValue(hs.Id, out byte ht)
                                    && ht == 0);
                            // Zombie alive on Client in previous epoch and now gone locally => killed by players on Client.
                            // Keep it dead locally and forward to Host rather than respawning it via DynamicSpawns.
                            if (effectiveApplyLife && !isNonZombieHost && hs.Life > 0
                                && prevAliveZombies != null && prevAliveZombies.Contains(hs.Id)
                                && (favorKillZombiesForHost == null || favorKillZombiesForHost.Count < MaxFavorKillsPerEpoch))
                            {
                                (favorKillZombiesForHost ?? (favorKillZombiesForHost = new List<ulong>(16))).Add(hs.Id);
                                (favorLocallyDeadZombieIds ?? (favorLocallyDeadZombieIds = new HashSet<ulong>())).Add(hs.Id);
                                continue;
                            }
                            missingOnClient++;
                            if (isNonZombieHost)
                                missingNonZombieOnClient++;
                            continue;
                        }

                        // Strong cross-type ID collision guard: Host static buildings / player units can never
                        // be matched against Client zombies (or vice versa) when DXGuid counters drift.
                        bool kindMismatch = false;
                        if (hasSampleKind)
                        {
                            kindMismatch = hs.IsDynamic != cs.IsDynamic
                                || hs.IsStructure != cs.IsStructure
                                || hs.IsZombie != cs.IsZombie;
                        }
                        else if (hostStructIdSet != null && hostStructIdSet.Contains(hs.Id) && !cs.IsStructure)
                        {
                            kindMismatch = true;
                        }

                        byte expTeamFilter = 0;
                        if (hasSampleKind)
                        {
                            if (hs.IsDynamic) expTeamFilter = hs.IsZombie ? (byte)2 : (byte)1;
                            else expTeamFilter = hs.IsStructure ? (byte)3 : (byte)4;
                        }
                        if (!kindMismatch && hostSpawnTeamMap != null && hostSpawnTeamMap.TryGetValue(hs.Id, out byte hTeamRaw))
                        {
                            bool hIsPlayer = hTeamRaw == 0;
                            if (hIsPlayer == cs.IsZombie)
                                kindMismatch = true;
                            else if (expTeamFilter == 0)
                                expTeamFilter = hIsPlayer ? (byte)1 : (byte)2;
                        }

                        if (kindMismatch)
                        {
                            idTypeCollisions++;
                            if (collidedIds == null) collidedIds = new HashSet<ulong>();
                            collidedIds.Add(hs.Id);
                            // Self-heal isolated zombie-vs-player ID collisions without touching player units/structures.
                            if (effectiveApplyLife && idTypeCollisions <= MaxIsolatedTypeCollisions && hasSampleKind)
                            {
                                if (cs.IsZombie && !hs.IsZombie && cs.Life > 0)
                                {
                                    lifeFixes.Add(new EntityLifeFix { Id = cs.Id, Delta = 0, Kill = true, ExpectedTeamFilter = 2 });
                                }
                                else if (hs.IsZombie && !cs.IsZombie && hs.Life > 0
                                    && (favorKillZombiesForHost == null || favorKillZombiesForHost.Count < MaxFavorKillsPerEpoch))
                                {
                                    (favorKillZombiesForHost ?? (favorKillZombiesForHost = new List<ulong>(16))).Add(hs.Id);
                                }
                            }
                            continue;
                        }

                        bool bothDynamic = cs.IsDynamic && (!hasSampleKind || hs.IsDynamic);
                        float dx = 0f, dy = 0f, dist = 0f;
                        bool idNotShifted = !flagIdCounterDrifted
                            || (hs.Id & LockstepClock.SpawnerScopedGuidMask) == LockstepClock.SpawnerScopedGuidPrefix;
                        float collisionCutoff = idNotShifted
                            ? (cs.IsZombie ? MaxWildernessZombieSnapCells : MaxUnshiftedPlayerUnitSnapCells)
                            : MaxIdCollisionDistCells;
                        if (bothDynamic)
                        {
                            dx = hs.X - cs.X;
                            dy = hs.Y - cs.Y;
                            dist = (float)Math.Sqrt(dx * dx + dy * dy);
                            // Same-kind dynamic entities separated beyond collisionCutoff indicate a
                            // DXGuid ID-shift across unrelated units/zombies: never teleport, overwrite HP, or retarget.
                            if (dist > collisionCutoff)
                            {
                                suspectedIdShiftCount++;
                                if (collidedIds == null) collidedIds = new HashSet<ulong>();
                                collidedIds.Add(hs.Id);
                                continue;
                            }
                        }

                        // Host-authoritative HP, except Zombie death/alive divergence favors Death on both peers.
                        if (hs.Life != cs.Life)
                        {
                            lifeDiffCount++;
                            if (effectiveApplyLife)
                            {
                                if (cs.IsZombie && cs.Life <= 0 && hs.Life > 0
                                    && (favorKillZombiesForHost == null || favorKillZombiesForHost.Count < MaxFavorKillsPerEpoch))
                                {
                                    (favorKillZombiesForHost ?? (favorKillZombiesForHost = new List<ulong>(16))).Add(hs.Id);
                                    (favorLocallyDeadZombieIds ?? (favorLocallyDeadZombieIds = new HashSet<ulong>())).Add(hs.Id);
                                }
                                else
                                {
                                    lifeFixes.Add(new EntityLifeFix { Id = hs.Id, Delta = hs.Life - cs.Life, Kill = hs.Life <= 0, ExpectedTeamFilter = expTeamFilter });
                                }
                            }
                        }

                        if (hasInfectedSet && cs.IsStructure)
                        {
                            bool hInf = hostInfectedSet != null && hostInfectedSet.Contains(hs.Id);
                            if (hInf != cs.IsInfected)
                            {
                                lifeDiffCount++;
                                if (effectiveApplyLife)
                                {
                                    if (structInfectionFixes == null)
                                        structInfectionFixes = new List<StructInfectionFix>(4);
                                    structInfectionFixes.Add(new StructInfectionFix { Id = hs.Id, TargetInfected = hInf });
                                }
                            }
                        }

                        if (!bothDynamic) continue;
                        comparedCount++;

                        bool isNearOrPlayer = !cs.IsZombie
                            || nearPlayerTileMask[(Math.Max(0, Math.Min(63, ((int)hs.Y) >> 3)) << 6) | Math.Max(0, Math.Min(63, ((int)hs.X) >> 3))]
                            || nearPlayerTileMask[(Math.Max(0, Math.Min(63, ((int)cs.Y) >> 3)) << 6) | Math.Max(0, Math.Min(63, ((int)cs.X) >> 3))];
                        if (isNearOrPlayer)
                            nearPlayerCompared++;

                        if (dist > 0.001f)
                        {
                            drifted001++;
                            sumSq += dist * dist;
                            if (isNearOrPlayer)
                            {
                                nearPlayerDrifted001++;
                                nearPlayerSumSq += dist * dist;
                            }
                        }
                        if (dist > 0.01f) drifted01++;
                        if (dist > 0.1f) drifted1++;
                        if (dist > 0.5f)
                        {
                            drifted5++;
                            if (isNearOrPlayer)
                            {
                                nearPlayerDrifted5++;
                                if (dist > 2.0f)
                                    nearPlayerDrifted2++;
                            }
                        }

                        if (dist > maxDelta)
                        {
                            maxDelta = dist;
                            maxDeltaId = hs.Id;
                        }
                        if (isNearOrPlayer && dist > nearPlayerMaxDelta)
                            nearPlayerMaxDelta = dist;

                        if (driftedPosIds15 != null && dist >= 0.15f)
                            driftedPosIds15.Add(hs.Id);
                        float maxAllowedSnap = cs.IsZombie
                            ? (idNotShifted ? MaxWildernessZombieSnapCells : MaxIdCollisionDistCells)
                            : (idNotShifted ? MaxUnshiftedPlayerUnitSnapCells : MaxAsyncNudgeCells);
                        if (apply && dist >= MinAsyncPosSnapCells && dist <= maxAllowedSnap)
                            deltas.Add(new EntityDeltaFix { Id = hs.Id, Dx = dx, Dy = dy });
                    }

                    int shiftTripMin = Math.Max(16, comparedCount / 80);
                    bool idCollisionTrip = idTypeCollisions > MaxIsolatedTypeCollisions || suspectedIdShiftCount >= shiftTripMin;
                    bool structCollisionTrip = idTypeCollisions > 0 || idCollisionTrip;

                    // Dynamic entities alive on the client (Life > 0) but absent on the Host at the same epoch tick,
                    // whose ID the Host has already allocated past (cs.Id <= hostMaxId), are host-killed stragglers.
                    // Dead zombie corpses (Life <= 0) remain Dynamic for 6s during fade-out and must be excluded so
                    // corpse pool-free timing differences never inflate missingOnHost or block straggler cleanup.
                    var missingOnHostZombieIds = effectiveApplyLife ? new List<ulong>(16) : null;
                    var extraCausalNonZombieIds = (effectiveApplyLife && !idCollisionTrip) ? new List<ulong>(4) : null;
                    for (int i = 0; i < clientSnapshot.Length; i++)
                    {
                        var cs = clientSnapshot[i];
                        if (!cs.IsDynamic || cs.Life <= 0) continue;
                        if ((hostMask & (1 << (int)(cs.Id & 0xFUL))) == 0) continue;
                        if (hostIds.Contains(cs.Id)) continue;
                        bool csCausal = LockstepClock.TryDecodeCausalGuid(cs.Id, out ulong cBucket, out int cSeq);
                        if (!cs.IsZombie && !csCausal && cs.Id > hostMaxId) continue;
                        missingOnHost++;
                        if (cs.IsZombie)
                        {
                            if (csCausal)
                            {
                                bool hostPassedSeq = hostMaxSeqByBucket.TryGetValue(cBucket, out int hMax) && hMax >= cSeq;
                                if (!hostPassedSeq
                                    && LockstepClock.TryGetEntityBirthTick(cs.Id, out int zBirth)
                                    && simTick - zBirth < 60)
                                {
                                    continue;
                                }
                            }
                            else if (idCollisionTrip)
                            {
                                continue;
                            }
                            missingOnHostZombieIds?.Add(cs.Id);
                        }
                        else if (csCausal && !cs.IsStructure && extraCausalNonZombieIds != null)
                        {
                            bool hostPassedSeq = hostMaxSeqByBucket.TryGetValue(cBucket, out int hMax) && hMax >= cSeq;
                            int requiredGrace = hostPassedSeq ? 60 : 120;
                            if (LockstepClock.TryGetEntityBirthTick(cs.Id, out int uBirth)
                                && simTick - uBirth >= requiredGrace)
                            {
                                extraCausalNonZombieIds.Add(cs.Id);
                            }
                        }
                    }
                    if (effectiveApplyLife && missingOnHostZombieIds != null && missingOnHostZombieIds.Count > 0)
                    {
                        // Never shut off straggler cleanup above 96 missing zombies: drain in deterministic
                        // capped batches every epoch (prioritizing collision-immune SpawnerScopedGuid zombies).
                        if (missingOnHostZombieIds.Count > 1)
                        {
                            missingOnHostZombieIds.Sort((a, b) =>
                            {
                                bool aScoped = (a & LockstepClock.SpawnerScopedGuidMask) == LockstepClock.SpawnerScopedGuidPrefix;
                                bool bScoped = (b & LockstepClock.SpawnerScopedGuidMask) == LockstepClock.SpawnerScopedGuidPrefix;
                                if (aScoped != bScoped) return aScoped ? -1 : 1;
                                return a.CompareTo(b);
                            });
                        }
                        int addedKills = 0;
                        for (int i = 0; i < missingOnHostZombieIds.Count && addedKills < MaxStragglerCleanupPerEpoch; i++)
                        {
                            ulong zid = missingOnHostZombieIds[i];
                            if (collidedIds != null && collidedIds.Contains(zid))
                                continue;
                            bool zScoped = (zid & LockstepClock.SpawnerScopedGuidMask) == LockstepClock.SpawnerScopedGuidPrefix;
                            if (!zScoped && (idCollisionTrip || (flagIdCounterDrifted && zid > hostMaxId)))
                                continue;
                            lifeFixes.Add(new EntityLifeFix { Id = zid, Delta = 0, Kill = true, ExpectedTeamFilter = 2 });
                            addedKills++;
                        }
                    }
                    if (effectiveApplyLife && !idCollisionTrip && extraCausalNonZombieIds != null && extraCausalNonZombieIds.Count > 0)
                    {
                        extraCausalNonZombieIds.Sort();
                        int maxUnitPrunes = Math.Min(32, extraCausalNonZombieIds.Count);
                        for (int i = 0; i < maxUnitPrunes; i++)
                        {
                            ulong uid = extraCausalNonZombieIds[i];
                            if (collidedIds != null && collidedIds.Contains(uid))
                                continue;
                            lifeFixes.Add(new EntityLifeFix { Id = uid, Delta = 0, Kill = true, ExpectedTeamFilter = 1 });
                        }
                    }

                    // Phase 2A: Resource & reservation deltas (Archon + per-faction Multi-Faction ledgers)
                    bool applyEconCorrection = false;
                    int deltaGold = 0, deltaWood = 0, deltaStone = 0, deltaIron = 0, deltaOil = 0;
                    int deltaFoodRes = 0, deltaWorkRes = 0, deltaEngRes = 0;
                    int deltaWoodProdRes = 0, deltaStoneProdRes = 0, deltaIronProdRes = 0, deltaOilProdRes = 0;
                    FactionEconEntry[] mfDeltas = null;
                    List<TechFixItem> techFixes = null;
                    bool applyCoopTechAlign = false;
                    if (apply && flagHasEcon && hasClientEcon)
                    {
                        deltaGold = hostEcon.Gold - clientEcon.Gold;
                        deltaWood = hostEcon.Wood - clientEcon.Wood;
                        deltaStone = hostEcon.Stone - clientEcon.Stone;
                        deltaIron = hostEcon.Iron - clientEcon.Iron;
                        deltaOil = hostEcon.Oil - clientEcon.Oil;
                        deltaFoodRes = hostEcon.FoodReserved - clientEcon.FoodReserved;
                        deltaWorkRes = hostEcon.WorkersReserved - clientEcon.WorkersReserved;
                        deltaEngRes = hostEcon.EnergyReserved - clientEcon.EnergyReserved;
                        deltaWoodProdRes = hostEcon.WoodProdRes - clientEcon.WoodProdRes;
                        deltaStoneProdRes = hostEcon.StoneProdRes - clientEcon.StoneProdRes;
                        deltaIronProdRes = hostEcon.IronProdRes - clientEcon.IronProdRes;
                        deltaOilProdRes = hostEcon.OilProdRes - clientEcon.OilProdRes;
                        applyEconCorrection = deltaGold != 0 || deltaWood != 0 || deltaStone != 0 || deltaIron != 0 || deltaOil != 0
                            || deltaFoodRes != 0 || deltaWorkRes != 0 || deltaEngRes != 0
                            || deltaWoodProdRes != 0 || deltaStoneProdRes != 0 || deltaIronProdRes != 0 || deltaOilProdRes != 0;

                        if (hostEcon.Factions != null && clientEcon.Factions != null)
                        {
                            var fdList = new List<FactionEconEntry>(hostEcon.Factions.Length);
                            for (int fi = 0; fi < hostEcon.Factions.Length; fi++)
                            {
                                var hf = hostEcon.Factions[fi];
                                FactionEconEntry cf = default;
                                bool matched = false;
                                for (int ci = 0; ci < clientEcon.Factions.Length; ci++)
                                {
                                    if (clientEcon.Factions[ci].PlayerId == hf.PlayerId)
                                    {
                                        cf = clientEcon.Factions[ci];
                                        matched = true;
                                        break;
                                    }
                                }
                                if (!matched) continue;
                                AppendTechDiffs(hf.PlayerId, hf.Techs, cf.Techs, ref techFixes);
                                var d = new FactionEconEntry
                                {
                                    PlayerId = hf.PlayerId,
                                    Gold = hf.Gold - cf.Gold,
                                    Wood = hf.Wood - cf.Wood,
                                    Stone = hf.Stone - cf.Stone,
                                    Iron = hf.Iron - cf.Iron,
                                    Oil = hf.Oil - cf.Oil,
                                    // Reservations (Food/Workers/Energy/*ProdRes) are strictly derived from active
                                    // Structure CurrentCommand + OrdersQueued inside FactionContextManager.RecalculateAllFactions()
                                    // and synced via AsyncProdAlign; never inject raw reservation deltas here.
                                    FoodReserved = 0,
                                    WorkersReserved = 0,
                                    EnergyReserved = 0,
                                    WoodProdRes = 0,
                                    StoneProdRes = 0,
                                    IronProdRes = 0,
                                    OilProdRes = 0
                                };
                                if (d.Gold != 0 || d.Wood != 0 || d.Stone != 0 || d.Iron != 0 || d.Oil != 0
                                    || d.FoodReserved != 0 || d.WorkersReserved != 0 || d.EnergyReserved != 0
                                    || d.WoodProdRes != 0 || d.StoneProdRes != 0 || d.IronProdRes != 0 || d.OilProdRes != 0)
                                {
                                    fdList.Add(d);
                                    applyEconCorrection = true;
                                }
                            }
                            if (fdList.Count > 0)
                                mfDeltas = fdList.ToArray();
                        }
                        else if (hostEcon.Factions == null && clientEcon.Factions == null)
                        {
                            AppendTechDiffs(0, hostEcon.Techs, clientEcon.Techs, ref techFixes);
                        }

                        if (hostEcon.HasCoopTechState
                            && (!clientEcon.HasCoopTechState
                                || hostEcon.CoopTechWonderFlags != clientEcon.CoopTechWonderFlags
                                || hostEcon.CoopTechMask1 != clientEcon.CoopTechMask1
                                || hostEcon.CoopTechMask2 != clientEcon.CoopTechMask2
                                || hostEcon.CoopTechMask3 != clientEcon.CoopTechMask3))
                        {
                            applyCoopTechAlign = true;
                        }
                    }

                    // Phase 2B: Production queue fixes
                    List<ProdQueueFixItem> prodQueueFixes = null;
                    if (apply && flagHasProd)
                    {
                        var clientProdMap = new Dictionary<ulong, int[]>(clientProdSnap.Length);
                        for (int i = 0; i < clientProdSnap.Length; i++)
                            clientProdMap[clientProdSnap[i].EntityId] = clientProdSnap[i].CommandIds ?? Array.Empty<int>();
                        var hostProdMap = new Dictionary<ulong, int[]>(hostProds != null ? hostProds.Count : 0);
                        if (hostProds != null)
                        {
                            for (int i = 0; i < hostProds.Count; i++)
                            {
                                var hp = hostProds[i];
                                int[] hCmds = hp.CommandIds ?? Array.Empty<int>();
                                hostProdMap[hp.EntityId] = hCmds;
                                int[] cCmds = clientProdMap.TryGetValue(hp.EntityId, out var found) ? found : Array.Empty<int>();
                                if (!IntArraysEqual(hCmds, cCmds))
                                {
                                    if (prodQueueFixes == null) prodQueueFixes = new List<ProdQueueFixItem>(8);
                                    prodQueueFixes.Add(new ProdQueueFixItem
                                    {
                                        EntityId = hp.EntityId,
                                        ExpectedClientCommandIds = cCmds,
                                        HostCommandIds = hCmds
                                    });
                                }
                            }
                        }
                        foreach (var kvp in clientProdMap)
                        {
                            if (!hostProdMap.ContainsKey(kvp.Key))
                            {
                                if (prodQueueFixes == null) prodQueueFixes = new List<ProdQueueFixItem>(8);
                                prodQueueFixes.Add(new ProdQueueFixItem
                                {
                                    EntityId = kvp.Key,
                                    ExpectedClientCommandIds = kvp.Value,
                                    HostCommandIds = Array.Empty<int>()
                                });
                            }
                        }
                    }

                    // Phase 2C: Small static structure alignment (missing/extra <= 8)
                    // Suppressed whenever ID collisions/shifts are detected, and guarded by spatial proximity so
                    // an identical building with a shifted DXGuid is never destroyed or duplicated.
                    List<StructSampleMeta> structBuilds = null;
                    List<ulong> structDestroys = null;
                    if (apply && !structCollisionTrip && flagHasStructMeta && flagIncludeStatic && hostStructMetas != null)
                    {
                        bool structShiftDetected = false;
                        var missingStructs = new List<StructSampleMeta>(8);
                        for (int i = 0; i < hostStructMetas.Count; i++)
                        {
                            var sm = hostStructMetas[i];
                            if (clientMap.ContainsKey(sm.Id)) continue;

                            float hx = sm.CellX + sm.Width * 0.5f;
                            float hy = sm.CellY + sm.Height * 0.5f;
                            if (hostSampleMap != null && hostSampleMap.TryGetValue(sm.Id, out var hsm))
                            {
                                hx = hsm.X;
                                hy = hsm.Y;
                            }
                            bool existsNearbyOnClient = false;
                            for (int ci = 0; ci < clientSnapshot.Length; ci++)
                            {
                                var cs = clientSnapshot[ci];
                                if (!cs.IsStructure) continue;
                                float sdx = cs.X - hx;
                                float sdy = cs.Y - hy;
                                if (sdx * sdx + sdy * sdy <= 0.25f) // within 0.5 cells => exact same building cell under shifted ID (adjacent 1x1 walls are >= 1.0 cell apart)
                                {
                                    existsNearbyOnClient = true;
                                    break;
                                }
                            }
                            if (existsNearbyOnClient)
                            {
                                structShiftDetected = true;
                                idTypeCollisions++;
                                continue;
                            }
                            missingStructs.Add(sm);
                        }
                        var extraStructs = new List<ulong>(8);
                        for (int i = 0; i < clientSnapshot.Length; i++)
                        {
                            var cs = clientSnapshot[i];
                            if (!cs.IsStructure) continue;
                            if ((hostMask & (1 << (int)(cs.Id & 0xFUL))) == 0) continue;
                            if (hostIds.Contains(cs.Id)) continue;

                            bool existsNearbyOnHost = false;
                            for (int hi = 0; hi < hostStructMetas.Count; hi++)
                            {
                                var sm = hostStructMetas[hi];
                                float hx = sm.CellX + sm.Width * 0.5f;
                                float hy = sm.CellY + sm.Height * 0.5f;
                                if (hostSampleMap != null && hostSampleMap.TryGetValue(sm.Id, out var hsm))
                                {
                                    hx = hsm.X;
                                    hy = hsm.Y;
                                }
                                float sdx = cs.X - hx;
                                float sdy = cs.Y - hy;
                                if (sdx * sdx + sdy * sdy <= 0.25f)
                                {
                                    existsNearbyOnHost = true;
                                    break;
                                }
                            }
                            if (existsNearbyOnHost)
                            {
                                structShiftDetected = true;
                                idTypeCollisions++;
                                continue;
                            }
                            extraStructs.Add(cs.Id);
                        }
                        if (structShiftDetected)
                        {
                            // Isolated shifted structure IDs suppress Phase 2C struct builds/destroys via the else-if branch,
                            // while only sustained/widespread collisions trip the global idCollisionTrip breaker.
                            if (idTypeCollisions > MaxIsolatedTypeCollisions)
                                idCollisionTrip = true;
                        }
                        else if (missingStructs.Count <= 8 && extraStructs.Count <= 8)
                        {
                            if (missingStructs.Count > 0)
                            {
                                missingStructs.Sort((a, b) => a.Id.CompareTo(b.Id));
                                structBuilds = missingStructs;
                            }
                            if (extraStructs.Count > 0)
                            {
                                extraStructs.Sort();
                                structDestroys = extraStructs;
                            }
                        }
                    }

                    // Phase 3B: Capped dynamic entity spawns (up to 256 per epoch, non-zombies prioritized; collision-immune 0x6000... causal IDs remain active even if legacy 0x0000... drifted)
                    List<DynamicSpawnSample> dynamicSpawns = null;
                    if (apply && flagHasSpawnMeta && hostSpawnMetas != null && hostSampleMap != null)
                    {
                        var pendingSpawns = new List<DynamicSpawnSample>(Math.Min(MaxDynamicSpawnsPerEpoch, hostSpawnMetas.Count));
                        for (int i = 0; i < hostSpawnMetas.Count; i++)
                        {
                            var dsm = hostSpawnMetas[i];
                            if (collidedIds != null && collidedIds.Contains(dsm.Id))
                                continue;
                            bool isCausalId = (dsm.Id & LockstepClock.SpawnerScopedGuidMask) == LockstepClock.SpawnerScopedGuidPrefix;
                            if (!isCausalId && (idCollisionTrip || flagIdCounterDrifted || idTypeCollisions > 0))
                                continue;
                            if (clientMap.ContainsKey(dsm.Id)) continue;
                            if (favorLocallyDeadZombieIds != null && favorLocallyDeadZombieIds.Contains(dsm.Id)) continue;
                            if (dsm.TeamRaw != 0 && IsZombieInLocalKillTombstoneReadOnly(dsm.Id))
                            {
                                if (effectiveApplyLife && (favorKillZombiesForHost == null || favorKillZombiesForHost.Count < MaxFavorKillsPerEpoch))
                                    (favorKillZombiesForHost ?? (favorKillZombiesForHost = new List<ulong>(16))).Add(dsm.Id);
                                continue;
                            }
                            if (!hostSampleMap.TryGetValue(dsm.Id, out var hs)) continue;
                            pendingSpawns.Add(new DynamicSpawnSample
                            {
                                Id = dsm.Id,
                                TemplateId = dsm.TemplateId,
                                X = hs.X,
                                Y = hs.Y,
                                Life = hs.Life,
                                TeamRaw = dsm.TeamRaw,
                                TargetEntityId = dsm.TargetEntityId,
                                OwnerPlayerId = dsm.OwnerPlayerId,
                                AttackCommandCenter = dsm.AttackCommandCenter,
                                IsVeteran = dsm.IsVeteran,
                                Experience = dsm.Experience
                            });
                        }
                        if (pendingSpawns.Count > 0)
                        {
                            pendingSpawns.Sort((a, b) =>
                            {
                                bool aPlayer = a.TeamRaw == 0;
                                bool bPlayer = b.TeamRaw == 0;
                                if (aPlayer != bPlayer) return aPlayer ? -1 : 1;
                                return a.Id.CompareTo(b.Id);
                            });
                            if (pendingSpawns.Count > MaxDynamicSpawnsPerEpoch)
                                pendingSpawns.RemoveRange(MaxDynamicSpawnsPerEpoch, pendingSpawns.Count - MaxDynamicSpawnsPerEpoch);
                            dynamicSpawns = pendingSpawns;
                        }
                    }

                    float rmsDelta = drifted001 > 0 ? (float)Math.Sqrt(sumSq / drifted001) : 0f;
                    float nearPlayerRms = nearPlayerDrifted001 > 0 ? (float)Math.Sqrt(nearPlayerSumSq / nearPlayerDrifted001) : 0f;
                    bool exceededThreshold = maxDelta >= MaxAsyncTeleportCells;
                    bool emergencyPosOverride = nearPlayerMaxDelta >= 3.5f || nearPlayerRms >= 1.2f || rmsDelta >= 1.2f;
                    bool effectiveApplyPos = apply && (flagApplyPos || emergencyPosOverride);
                    // Only suppress zombie favor-kills on confirmed ID-collision / cross-type shift;
                    // never suppress them merely because an unrelated wilderness zombie exceeded 8.0 cells.
                    if (idCollisionTrip || !effectiveApplyLife)
                        favorKillZombiesForHost = null;
                    if (idCollisionTrip)
                    {
                        ModLogger.Warn($"[AsyncPosAlign] Tick={simTick} ID-collision guard tripped (typeCol={idTypeCollisions}, shifted={suspectedIdShiftCount}): suppressed struct/spawn/kill patches.");
                    }

                    if (gen != _asyncGeneration) return;

                    _incomingPosAlignQueue.Enqueue(new PendingPosAlignApply
                    {
                        Generation = gen,
                        Tick = simTick,
                        ApplyCorrection = effectiveApplyLife,
                        ApplyPosCorrection = effectiveApplyPos,
                        ComparedCount = comparedCount,
                        Drifted001 = drifted001,
                        Drifted01 = drifted01,
                        Drifted1 = drifted1,
                        Drifted5 = drifted5,
                        MaxDelta = maxDelta,
                        RmsDelta = rmsDelta,
                        MaxDeltaEntityId = maxDeltaId,
                        HostMaxId = hostMaxId,
                        ExceededThreshold = exceededThreshold,
                        IdCounterDrifted = flagIdCounterDrifted,
                        HasTargetFixesPayload = apply && flagHasTargetMeta,
                        Deltas = effectiveApplyPos ? deltas : null,
                        LifeFixes = lifeFixes,
                        LifeDiffCount = lifeDiffCount,
                        MissingOnHost = missingOnHost,
                        MissingOnClient = missingOnClient,
                        MissingNonZombieOnClient = missingNonZombieOnClient,
                        NearPlayerCompared = nearPlayerCompared,
                        NearPlayerDrifted5 = nearPlayerDrifted5,
                        NearPlayerDrifted2 = nearPlayerDrifted2,
                        NearPlayerRms = nearPlayerRms,
                        ApplyEconCorrection = applyEconCorrection,
                        DeltaGold = deltaGold,
                        DeltaWood = deltaWood,
                        DeltaStone = deltaStone,
                        DeltaIron = deltaIron,
                        DeltaOil = deltaOil,
                        DeltaFoodRes = deltaFoodRes,
                        DeltaWorkRes = deltaWorkRes,
                        DeltaEngRes = deltaEngRes,
                        DeltaWoodProdRes = deltaWoodProdRes,
                        DeltaStoneProdRes = deltaStoneProdRes,
                        DeltaIronProdRes = deltaIronProdRes,
                        DeltaOilProdRes = deltaOilProdRes,
                        MultiFactionEconDeltas = mfDeltas,
                        TechFixes = techFixes,
                        ApplyCoopTechAlign = applyCoopTechAlign,
                        HostCoopTechWonderFlags = hostEcon.CoopTechWonderFlags,
                        HostCoopTechMask1 = hostEcon.CoopTechMask1,
                        HostCoopTechMask2 = hostEcon.CoopTechMask2,
                        HostCoopTechMask3 = hostEcon.CoopTechMask3,
                        ProdQueueFixes = prodQueueFixes,
                        StructBuilds = structBuilds,
                        StructDestroys = structDestroys,
                        StructInfectionFixes = structInfectionFixes,
                        TargetFixes = (apply && flagHasTargetMeta) ? hostTargetMetas : null,
                        DriftedPosIds15 = driftedPosIds15,
                        DynamicSpawns = dynamicSpawns,
                        FavorKillZombiesForHost = favorKillZombiesForHost,
                        IdTypeCollisions = idTypeCollisions,
                        SuspectedIdShiftCount = suspectedIdShiftCount,
                        CollidedIds = collidedIds,
                        BaselineAckSeq = decodedChunkSeq,
                        SkipApplyBaselineOnly = false
                    });
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[AsyncPosAlign] Async decompress/scan failed: {ex.Message}");
                }
            });
        }

        private static void DumpHostEntitiesOnDesync(int tick)
        {
            if (_firstChecksumPosDumped) return;
            _firstChecksumPosDumped = true;
            DumpPeerEntities(tick, "coop_desync_pos_host.txt");
        }

        private static void DumpPeerEntities(int tick, string fileName)
        {
            try
            {
                var game = DXGame.Current;
                if (game?.Entities == null) return;
                string savesDir = GameBridge.GetSavesDirectory();
                if (string.IsNullOrEmpty(savesDir)) return;
                string path = Path.Combine(savesDir, fileName);
                var sb = new System.Text.StringBuilder(1 << 18);
                sb.Append("# tick=").Append(tick).Append('\n');
                int count = 0;
                foreach (var e in game.Entities)
                {
                    if (e == null || e.Disposed) continue;
                    if ((e.ID & 0x8000000000000000UL) != 0) continue;
                    if (e.GetType() == typeof(DXEntity) || string.Equals(e.GetType().Name, "Raven", StringComparison.Ordinal) || GameBridge.IsColonistType(e.GetType())) continue;
                    var b = e.Body;
                    float bx = b != null ? b.PositionComputed.X : float.NaN;
                    float by = b != null ? b.PositionComputed.Y : float.NaN;
                    sb.Append(e.ID).Append('|')
                      .Append(e.Position.X.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)).Append('|')
                      .Append(e.Position.Y.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)).Append('|')
                      .Append(bx.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)).Append('|')
                      .Append(by.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)).Append('|')
                      .Append(e.GetType().Name).Append('\n');
                    count++;
                }
                File.WriteAllText(path, sb.ToString());
                ModLogger.Info($"[StateChecksum] Dumped {count} entity positions (tick {tick}) -> {path}");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[StateChecksum] DumpPeerEntities failed: {ex.Message}");
            }
        }

        internal static double ComputeAdaptiveSnapshotStallThresholdMs(double smoothedRxBps, int stallStreak)
        {
            double baseWaitMs = 5000.0;
            if (smoothedRxBps > 256.0)
            {
                double oneChunkMs = (ChunkSizeBytes * 1000.0) / smoothedRxBps;
                baseWaitMs = Math.Max(5000.0, Math.Min(15000.0, oneChunkMs * 2.5 + 1500.0));
            }
            double backoff = 1.0 + Math.Min(3, Math.Max(0, stallStreak)) * 0.5;
            double waitMs = Math.Min(22000.0, baseWaitMs * backoff);
            return waitMs * Testing.TestHarnessConfig.TimeoutScale;
        }

        internal static int ComputeAdaptiveSnapshotRequestBatchCap(double smoothedRxBps)
        {
            // Only throttle to 16 chunks on a genuinely slow live trickle (1..64 KB/s).
            // A collapsed stall rate (< 1 KB/s, e.g. 0.1 KB/s after a mid-snapshot TCP drop)
            // should request a full 64-chunk batch rather than trapping recovery in 16-chunk steps.
            if (smoothedRxBps >= 1024.0 && smoothedRxBps < 65536.0)
                return 16;
            if (smoothedRxBps >= 65536.0 && smoothedRxBps < 262144.0)
                return 32;
            return 64;
        }

        internal static double ComputeSnapshotRecoveryWaitMs(
            double smoothedRxBps,
            int stallStreak,
            bool recoveryActive,
            bool madeProgressSinceLastReq)
        {
            if (recoveryActive && madeProgressSinceLastReq)
            {
                double fastMs = smoothedRxBps >= 65536.0 ? 900.0 : 1500.0;
                return fastMs * Testing.TestHarnessConfig.TimeoutScale;
            }
            return ComputeAdaptiveSnapshotStallThresholdMs(smoothedRxBps, stallStreak);
        }

        internal static int ComputeSnapshotRecoveryBatchCap(
            double smoothedRxBps,
            bool recoveryActive,
            bool madeProgressSinceLastReq)
        {
            if (recoveryActive && madeProgressSinceLastReq && (smoothedRxBps < 1024.0 || smoothedRxBps >= 131072.0))
                return 128;
            return ComputeAdaptiveSnapshotRequestBatchCap(smoothedRxBps);
        }

        internal static bool ShouldSkipOrderedSnapshotRetransmit(double prevSentTicks, double nowTicks, long pendingBulkBytes, double timeoutScale)
        {
            if (prevSentTicks <= 0.0)
                return false;
            double scale = timeoutScale > 0.1 ? timeoutScale : 1.0;
            double elapsedMs = Math.Max(0.0, nowTicks - prevSentTicks);
            if (elapsedMs < 8000.0 * scale)
                return true;
            if (pendingBulkBytes > 4096 && elapsedMs < 45000.0 * scale)
                return true;
            return false;
        }

        private static void SendClientSnapshotStatus(
            int snapshotToken,
            SnapshotClientStatus status,
            int receivedChunks = 0,
            int expectedChunks = 0,
            string errorDetail = null)
        {
            if (Transport == null || Transport.IsHost || !IsSessionActive) return;
            _lastClientSnapshotStatusSentTicks = DXHelper_Environment.Ticks;
            string safeErr = errorDetail ?? string.Empty;
            if (safeErr.Length > 120) safeErr = safeErr.Substring(0, 120);
            try
            {
                Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.SnapshotStatusReport, w =>
                {
                    w.Write(snapshotToken);
                    w.Write((byte)status);
                    w.Write(receivedChunks);
                    w.Write(expectedChunks);
                    w.Write(safeErr);
                });
            }
            catch { }
        }

        private static void CancelPendingClientSnapshotWrite(bool clearLastAssembled = false)
        {
            Interlocked.Increment(ref _clientSnapshotWriteGen);
            _clientSnapshotWriteInFlight = false;
            _clientWritingSnapshotToken = 0;
            _clientLoadingSnapshotToken = 0;
            if (clearLastAssembled)
                _lastAssembledSnapshotToken = 0;
            while (_clientSnapshotWriteResults.TryDequeue(out var stale))
            {
                if (!string.IsNullOrEmpty(stale.SavPath))
                    CleanupClientTempSnapshotPath(stale.SavPath);
            }
        }

        private static void DrainCompletedClientSnapshotWrites()
        {
            while (_clientSnapshotWriteResults.TryDequeue(out var res))
            {
                if (res.Gen != Volatile.Read(ref _clientSnapshotWriteGen))
                {
                    if (!string.IsNullOrEmpty(res.SavPath))
                        CleanupClientTempSnapshotPath(res.SavPath);
                    continue;
                }

                _clientSnapshotWriteInFlight = false;
                _clientWritingSnapshotToken = 0;

                if (!res.Success)
                {
                    ModLogger.Error($"[CoopSessionManager] Background snapshot write failed (token={res.Token}): {res.Error}");
                    if (!string.IsNullOrEmpty(res.SavPath))
                        CleanupClientTempSnapshotPath(res.SavPath);
                    if (res.Token != 0 && _lastAssembledSnapshotToken == res.Token)
                        _lastAssembledSnapshotToken = 0;
                    SendClientSnapshotStatus(res.Token, SnapshotClientStatus.Failed, errorDetail: res.Error);
                    GameBridge.ShowTopBanner(Loc.T("sync.bad_snap_check"), Color.OrangeRed, 4000);
                    continue;
                }

                ModLogger.Info($"[CoopSessionManager] Saved received snapshot to {res.SavPath} (token={res.Token}). Deferring load to next frame...");
                _incomingRandomSeed = res.Seed;
                _incomingEntityIdCounter = res.IdCounter;
                _clientLoadingSnapshotToken = res.Token;
                _pendingClientSnapshotLoadPath = res.SavPath;
            }
        }

        private static void PumpClientSnapshotMissingCheck()
        {
            if (Transport == null || Transport.IsHost || !IsSessionActive) return;
            double now = DXHelper_Environment.Ticks;
            if (_clientWaitingSessionStartAfterAck && !IsInSyncedLevel)
            {
                if (_lastSnapshotAckSentTicks < 0.0 || now < _lastSnapshotAckSentTicks || (now - _lastSnapshotAckSentTicks) >= 2000.0)
                {
                    _lastSnapshotAckSentTicks = now;
                    int clientTick = DXGame.Current?.IAIterationInt ?? 0;
                    ModLogger.Info($"[CoopSessionManager] Re-sending SnapshotLoadedAck(tick={clientTick}) while waiting for SessionStart...");
                    Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.SnapshotLoadedAck, w => w.Write(clientTick));
                }
                return;
            }
            if (_clientSnapshotWriteInFlight || _awaitingSnapshotLoad || _pendingClientSnapshotLoadPath != null || LockstepClock.LoadingLevel) return;

            // Case 1: SnapshotChunks arrived (or Host announced HostLoadingLevel) without SnapshotBegin.
            if (_expectedChunks <= 0)
            {
                if (_incomingChunks.Count > 0)
                {
                    double unheadedElapsed = _firstUnheadedChunkRxTicks > 0.0 ? now - _firstUnheadedChunkRxTicks : 0.0;
                    double idleElapsed = _lastSnapshotRxTicks > 0.0 ? now - _lastSnapshotRxTicks : 0.0;
                    if (unheadedElapsed < 2000.0 && idleElapsed < 2000.0) return;
                    if (_lastSnapshotChunkRequestTicks > 0.0 && now - _lastSnapshotChunkRequestTicks < 2500.0) return;

                    _lastSnapshotChunkRequestTicks = now;
                    int maxIdx = -1;
                    foreach (var idx in _incomingChunks.Keys)
                    {
                        if (idx > maxIdx) maxIdx = idx;
                    }
                    var earlyMissing = new List<int>(64);
                    for (int i = 0; i < maxIdx && earlyMissing.Count < 64; i++)
                    {
                        if (!_incomingChunks.ContainsKey(i))
                            earlyMissing.Add(i);
                    }
                    ModLogger.Warn($"[CoopSessionManager] SnapshotBegin missing while {_incomingChunks.Count} chunk(s) buffered (maxIdx={maxIdx}); requesting SnapshotBegin + {earlyMissing.Count} gap chunk(s) from Host...");
                    Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.SnapshotChunkRequest, w =>
                    {
                        w.Write(true);
                        w.Write((ushort)earlyMissing.Count);
                        for (int i = 0; i < earlyMissing.Count; i++)
                            w.Write(earlyMissing[i]);
                    });
                    return;
                }

                if (RoomPhase == LobbyRoomPhase.HostLoadingLevel
                    && _clientHostLoadingPhaseSinceTicks > 0.0
                    && now - _clientHostLoadingPhaseSinceTicks >= 12000.0
                    && (_lastSnapshotChunkRequestTicks <= 0.0 || now - _lastSnapshotChunkRequestTicks >= 5000.0))
                {
                    _lastSnapshotChunkRequestTicks = now;
                    ModLogger.Warn("[CoopSessionManager] No SnapshotBegin received 12s+ into HostLoadingLevel; probing Host for SnapshotBegin...");
                    Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.SnapshotChunkRequest, w =>
                    {
                        w.Write(true);
                        w.Write((ushort)0);
                    });
                }
                return;
            }

            // Case 2: SnapshotBegin received; check for stalled missing SnapshotChunks.
            if (_incomingChunks.Count >= _expectedChunks) return;
            if (_incomingChunks.Count != _clientLastStallChunkCount)
            {
                if (_clientSnapshotRecoveryActive && _clientLastStallChunkCount >= 0 && _incomingChunks.Count > _clientLastStallChunkCount)
                    _clientSnapshotMadeRecoveryProgress = true;
                _clientLastStallChunkCount = _incomingChunks.Count;
                _clientSnapshotStallStreak = 0;
            }
            double stallWaitMs = ComputeSnapshotRecoveryWaitMs(
                _clientSmoothedRxBps,
                _clientSnapshotStallStreak,
                _clientSnapshotRecoveryActive,
                _clientSnapshotMadeRecoveryProgress);
            if (_lastSnapshotRxTicks <= 0.0 || now - _lastSnapshotRxTicks < stallWaitMs) return;
            if (_lastSnapshotChunkRequestTicks > 0.0 && now - _lastSnapshotChunkRequestTicks < stallWaitMs) return;

            int batchCap = ComputeSnapshotRecoveryBatchCap(
                _clientSmoothedRxBps,
                _clientSnapshotRecoveryActive,
                _clientSnapshotMadeRecoveryProgress);
            _lastSnapshotChunkRequestTicks = now;
            _clientSnapshotStallStreak++;
            _clientSnapshotRecoveryActive = true;
            _clientSnapshotMadeRecoveryProgress = false;
            var missing = new List<int>(batchCap);
            for (int i = 0; i < _expectedChunks && missing.Count < batchCap; i++)
            {
                if (!_incomingChunks.ContainsKey(i))
                    missing.Add(i);
            }
            if (missing.Count == 0) return;

            ModLogger.Warn($"[CoopSessionManager] Snapshot stalled ({_incomingChunks.Count}/{_expectedChunks}, wait={stallWaitMs:F0}ms, rx={_clientSmoothedRxBps / 1024.0:F1}KB/s, batchCap={batchCap}); requesting {missing.Count} missing chunk(s) from Host...");
            SendClientSnapshotStatus(_incomingSnapshotToken, SnapshotClientStatus.Receiving, _incomingChunks.Count, _expectedChunks, string.Empty);
            Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.SnapshotChunkRequest, w =>
            {
                w.Write(false);
                w.Write((ushort)missing.Count);
                for (int i = 0; i < missing.Count; i++)
                    w.Write(missing[i]);
            });
        }

        private static void TryAssembleSnapshot()
        {
            if (_expectedChunks <= 0 || _incomingChunks.Count < _expectedChunks) return;

            for (int i = 0; i < _expectedChunks; i++)
                if (!_incomingChunks.ContainsKey(i)) return;

            int total = 0;
            for (int i = 0; i < _expectedChunks; i++) total += _incomingChunks[i].Length;
            if (_expectedSaveBytes > 0 && total != _expectedSaveBytes)
            {
                int badToken = _incomingSnapshotToken;
                string mismatchMsg = $"size mismatch {total}!={_expectedSaveBytes}";
                ModLogger.Error($"[CoopSessionManager] Assembled snapshot {mismatchMsg} (token={badToken}).");
                _incomingSnapshotToken = 0;
                _incomingChunks.Clear();
                _expectedChunks = 0;
                _expectedSaveBytes = 0;
                _clientReceivedSnapshotBytes = 0;
                _clientRxLastSampleBytes = 0;
                _clientRxLastSampleTicks = -1.0;
                _clientSmoothedRxBps = 0.0;
                _lastSnapshotRxTicks = -1.0;
                _lastSnapshotChunkRequestTicks = -1.0;
                _firstUnheadedChunkRxTicks = -1.0;
                _clientHostLoadingPhaseSinceTicks = -1.0;
                _clientSnapshotStallStreak = 0;
                _clientLastStallChunkCount = -1;
                _clientSnapshotRecoveryActive = false;
                _clientSnapshotMadeRecoveryProgress = false;
                SendClientSnapshotStatus(badToken, SnapshotClientStatus.Failed, errorDetail: mismatchMsg);
                GameBridge.ShowTopBanner(Loc.T("sync.bad_snap_check"), Color.OrangeRed, 4000);
                return;
            }
            byte[] savBytes = new byte[total];
            int offset = 0;
            for (int i = 0; i < _expectedChunks; i++)
            {
                byte[] part = _incomingChunks[i];
                Buffer.BlockCopy(part, 0, savBytes, offset, part.Length);
                offset += part.Length;
            }
            int assembledToken = _incomingSnapshotToken;
            string checkContent = _incomingCheckContent ?? string.Empty;
            string snapshotStem = _incomingSnapshotStem ?? string.Empty;
            int randomSeed = _incomingRandomSeed;
            long idCounter = _incomingEntityIdCounter;
            _lastAssembledSaveBytes = _expectedSaveBytes > 0 ? _expectedSaveBytes : total;
            _lastAssembledChunks = _expectedChunks;
            _lastAssembledCheckContent = checkContent;
            _lastAssembledSnapshotStem = snapshotStem;
            _lastAssembledSeed = randomSeed;
            _lastAssembledIdCounter = idCounter;
            _lastAssembledAtTicks = DXHelper_Environment.Ticks;
            _incomingSnapshotToken = 0;
            _incomingChunks.Clear();
            _expectedChunks = 0;
            _expectedSaveBytes = 0;
            _clientReceivedSnapshotBytes = 0;
            _clientRxLastSampleBytes = 0;
            _clientRxLastSampleTicks = -1.0;
            _clientSmoothedRxBps = 0.0;
            _lastSnapshotRxTicks = -1.0;
            _lastSnapshotChunkRequestTicks = -1.0;
            _firstUnheadedChunkRxTicks = -1.0;
            _clientHostLoadingPhaseSinceTicks = -1.0;
            _clientSnapshotStallStreak = 0;
            _clientLastStallChunkCount = -1;
            _clientSnapshotRecoveryActive = false;
            _clientSnapshotMadeRecoveryProgress = false;

            ApplyReceivedSnapshotOnClient(savBytes, checkContent, randomSeed, idCounter, snapshotStem, assembledToken);
        }

        private static void ApplyReceivedSnapshotOnClient(byte[] savBytes, string chkContent, int randomSeed,
            long hostEntityIdCounter, string snapshotStem, int snapshotToken)
        {
            string savPath = null;
            try
            {
                savPath = GameBridge.GetSnapshotSavPathInSaves(snapshotStem);
                string chkPath = Path.ChangeExtension(savPath, ".zxcheck");
                CleanupClientTempSnapshotPath();
                GameBridge.AcquireTempSnapshotUseMarker(savPath);
                _activeClientTempSnapshotPath = savPath;

                int writeGen = Interlocked.Increment(ref _clientSnapshotWriteGen);
                _clientWritingSnapshotToken = snapshotToken;
                _clientSnapshotWriteInFlight = true;
                byte[] chkBytes = System.Text.Encoding.UTF8.GetBytes(chkContent ?? string.Empty);

                SendClientSnapshotStatus(snapshotToken, SnapshotClientStatus.TransferComplete);

                // Write multi-megabyte snapshots off the main thread so network polling and UI stay responsive.
                Task.Run(() =>
                {
                    bool ok = false;
                    string err = string.Empty;
                    try
                    {
                        WriteSnapshotFileSharedSafe(savPath, savBytes);
                        // ZXGame validates saves via Path.ChangeExtension(path, ".zxcheck") and the sidecar
                        // is bound to the save name, hence we reuse Host's unique temp stem above.
                        WriteSnapshotFileSharedSafe(chkPath, chkBytes);
                        ok = true;
                    }
                    catch (Exception ex)
                    {
                        err = ex.Message;
                        try { GameBridge.TryDeleteSnapshotPair(savPath); } catch { }
                    }
                    _clientSnapshotWriteResults.Enqueue(new ClientSnapshotWriteResult
                    {
                        Gen = writeGen,
                        Token = snapshotToken,
                        SavPath = savPath,
                        Seed = randomSeed,
                        IdCounter = hostEntityIdCounter,
                        Success = ok,
                        Error = err
                    });
                });
            }
            catch (Exception ex)
            {
                _clientSnapshotWriteInFlight = false;
                _clientWritingSnapshotToken = 0;
                CleanupClientTempSnapshotPath(savPath);
                ModLogger.Error("[CoopSessionManager] Failed to queue received snapshot write on Client", ex);
                SendClientSnapshotStatus(snapshotToken, SnapshotClientStatus.Failed, errorDetail: ex.Message);
            }
        }

        private static bool SnapshotFileMatches(string path, byte[] expected)
        {
            if (!File.Exists(path)) return false;
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length != expected.Length) return false;
                    byte[] buffer = new byte[81920];
                    int offset = 0;
                    while (offset < expected.Length)
                    {
                        int toRead = Math.Min(buffer.Length, expected.Length - offset);
                        int read = fs.Read(buffer, 0, toRead);
                        if (read <= 0) return false;
                        for (int i = 0; i < read; i++)
                        {
                            if (buffer[i] != expected[offset + i])
                                return false;
                        }
                        offset += read;
                    }
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static void WriteSnapshotFileSharedSafe(string path, byte[] data)
        {
            const int maxAttempts = 120;
            IOException lastIoEx = null;
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                if (File.Exists(path) && SnapshotFileMatches(path, data))
                    return;

                try
                {
                    using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 81920))
                    {
                        fs.Write(data, 0, data.Length);
                        fs.Flush();
                    }
                    return;
                }
                catch (IOException ex) when (attempt < maxAttempts - 1)
                {
                    lastIoEx = ex;
                    Thread.Sleep(25);
                }
                catch (IOException ex)
                {
                    lastIoEx = ex;
                }
            }
            throw new IOException($"Failed to write snapshot file '{path}' after {maxAttempts} attempts.", lastIoEx);
        }

        private static void WriteSnapshotTextSharedSafe(string path, string content)
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(content ?? string.Empty);
            WriteSnapshotFileSharedSafe(path, bytes);
        }

        /// <summary>Client-side snapshot load, executed from OnFrameTick before packet polling.</summary>
        private static void BeginClientSnapshotLoad(string savPath, int snapshotToken)
        {
            try
            {
                UI.CoopLobbyWindow.ClearStaleWindowOnLevelEnter();
                CaptureLocalControlGroupsForMidGameReload();
                if (_pendingResyncSelectionGroups == null)
                {
                    // Initial join or reconnect from main menu: clear all 9 control-group slots
                    // so Host control groups baked into coop_host_snapshot.zxsav are never inherited.
                    _pendingResyncSelectionGroups = new ulong[9][];
                }
                _deferredSessionStartPending = false;
                IsInSyncedLevel = false;
                LockstepClock.SetSessionPause(true);
                if (DXGame.Current != null)
                {
                    Determinism.DeterministicSandboxPatches.FlushPendingAsyncTick(DXGame.Current);
                    Determinism.DeterministicSandboxPatches.ResetAsyncTickState();
                    DXGame.Current.InputEnabled = false;
                }
                ResetSyncTrackingState();
                CustomLevelRuntimeManager.ResetTransientRuntimeStateForReload();

                if (!GameBridge.IsSaveLoadable(savPath))
                {
                    ModLogger.Error($"[CoopSessionManager] ZXGame rejected the received snapshot as unloadable: {savPath}");
                    CleanupClientTempSnapshotPath(savPath);
                    _clientLoadingSnapshotToken = 0;
                    _awaitingSnapshotLoad = false;
                    if (snapshotToken != 0 && _lastAssembledSnapshotToken == snapshotToken)
                        _lastAssembledSnapshotToken = 0;
                    SendClientSnapshotStatus(snapshotToken, SnapshotClientStatus.Failed, errorDetail: "IsSaveLoadable=false");
                    GameBridge.ShowTopBanner(Loc.T("sync.bad_snap_check"), Color.OrangeRed, 4000);
                    return;
                }

                // Enable the deterministic sandbox and defer ID calibration to the loader completion
                // postfix — the level is not restored when LoadSaveFileAndEnter returns.
                RequestSnapshotCalibration(_incomingRandomSeed, _incomingEntityIdCounter);
                GameBridge.PrepareForProgrammaticLoad();

                ModLogger.Info($"[CoopSessionManager] Client calling LoadSaveFileAndEnter('{savPath}', token={snapshotToken})...");
                SendClientSnapshotStatus(snapshotToken, SnapshotClientStatus.LoadingLevel);
                GameBridge.LoadSaveFileAndEnter(savPath);
                if (snapshotToken != 0)
                    _lastAssembledSnapshotToken = snapshotToken;
                _clientLoadingSnapshotToken = 0;
                ModLogger.Info("[CoopSessionManager] Client LoadSaveFileAndEnter returned; driving loader fades.");

                _kickingLoadFade = true;
                _loadFadeKickFrames = 0;
                _loadFadeKickStartTicks = -1.0;
            }
            catch (Exception ex)
            {
                ModLogger.Error("[CoopSessionManager] Client snapshot load threw", ex);
                CleanupClientTempSnapshotPath(savPath);
                _clientLoadingSnapshotToken = 0;
                _awaitingSnapshotLoad = false;
                if (snapshotToken != 0 && _lastAssembledSnapshotToken == snapshotToken)
                    _lastAssembledSnapshotToken = 0;
                SendClientSnapshotStatus(snapshotToken, SnapshotClientStatus.Failed, errorDetail: ex.Message);
            }
        }

        /// <summary>
        /// Advances the engine's black loading-fade animation while the Client waits to enter the
        /// level. LoadGameAndEnter gates the real load behind a DXAnimation chain that never runs if
        /// the background window's scene does not advance it.
        /// </summary>
        public static void NotifyExternalLoadStarted()
        {
            _kickingLoadFade = true;
            _loadFadeKickFrames = 0;
            _loadFadeKickStartTicks = -1.0;
        }

        private static void TickLoadingFade()
        {
            if (!_kickingLoadFade) return;

            if (!_awaitingSnapshotLoad && !_hostWaitingOwnReload && !LockstepClock.LoadingLevel
                && !GameBridge.IsGameLoading() && !GameBridge.IsLoadingFadeInScene())
            {
                _kickingLoadFade = false;
                return;
            }

            double now = DXHelper_Environment.Ticks;
            if (_loadFadeKickStartTicks < 0.0) _loadFadeKickStartTicks = now;
            else if (now - _loadFadeKickStartTicks >= LoadFadeTimeoutMs)
            {
                _kickingLoadFade = false;
                ModLogger.Error($"[CoopSessionManager] Snapshot load did not complete within {LoadFadeTimeoutMs / 1000.0:F0}s of driving the loader fades.");
                if (Transport != null && !Transport.IsHost && _awaitingSnapshotLoad && !IsInSyncedLevel)
                {
                    int failedTok = _lastAssembledSnapshotToken;
                    _awaitingSnapshotLoad = false;
                    SendClientSnapshotStatus(failedTok, SnapshotClientStatus.Failed, errorDetail: "Load fade timeout");
                }
                return;
            }

            GameBridge.KickLoadingFade(700.0);

            ++_loadFadeKickFrames;
            bool loadingNow = LockstepClock.LoadingLevel;
            bool zxLoadingNow = GameBridge.IsGameLoading();
            if (loadingNow && !zxLoadingNow && (_loadFadeKickFrames == 15 || (_loadFadeKickFrames % 300) == 0))
            {
                string sysName = GameBridge.CurrentGameSystem?.GetType().FullName ?? "(null)";
                ModLogger.WarnImmediate($"[LoadFade] STUCK frames={_loadFadeKickFrames} awaited={_awaitingSnapshotLoad} hostReload={_hostWaitingOwnReload} loading=True zxLoading=False sys={sysName} fadeInScene={GameBridge.IsLoadingFadeInScene()} startupFade={GameBridge.IsStartupFadeActive()} tick={DXGame.Current?.IAIterationInt ?? -1}");
            }
            else if (ModLogger.IsVerbose ? (_loadFadeKickFrames % 60) == 0 : (_loadFadeKickFrames >= 300 && (_loadFadeKickFrames % 300) == 0))
                ModLogger.Info($"[LoadFade] frames={_loadFadeKickFrames} awaited={_awaitingSnapshotLoad} loading={loadingNow} zxLoading={zxLoadingNow} tick={DXGame.Current?.IAIterationInt ?? -1}");
        }

        internal static void WriteDynamicSpawnFlagsAndExp(BinaryWriter bw, bool attackCommandCenter, bool isVeteran, int experience)
        {
            int clampedExp = experience > 0 ? experience : 0;
            byte flags = (byte)(
                (attackCommandCenter ? 1 : 0)
                | (isVeteran ? 2 : 0)
                | (clampedExp > 0 ? 4 : 0));
            bw.Write(flags);
            if (clampedExp > 0)
                NetCommand.WriteVarUInt32(bw, (uint)clampedExp);
        }

        internal static void ReadDynamicSpawnFlagsAndExp(BinaryReader br, byte ver, out bool attackCommandCenter, out bool isVeteran, out int experience)
        {
            attackCommandCenter = false;
            isVeteran = false;
            experience = 0;
            if (ver < 7)
                return;

            byte flags = br.ReadByte();
            if (ver == 7)
            {
                attackCommandCenter = flags != 0;
                return;
            }

            attackCommandCenter = (flags & 1) != 0;
            isVeteran = (flags & 2) != 0;
            if ((flags & 4) != 0)
            {
                uint rawExp = NetCommand.ReadVarUInt32(br);
                experience = rawExp > int.MaxValue ? int.MaxValue : (int)rawExp;
            }
        }
    }

    /// <summary>
    /// Hooks ZXGame.OnStartFrame and ZXSystemGameLevel.#=zmTU4kueQctVr (InitLevel)
    /// to drive CoopSessionManager every frame and auto-sync when Host enters a level.
    /// </summary>
    [HarmonyPatch]
    public static class SessionLifecyclePatches
    {
        [HarmonyPatch(typeof(DXGame), "StartFrame")]
        [HarmonyPostfix]
        public static void DXGame_StartFrame_Postfix()
        {
            CoopSessionManager.OnFrameTick();
        }

        [HarmonyPatch]
        public static class Patch_LevelSys_InitLevel
        {
            public static System.Reflection.MethodBase TargetMethod()
            {
                return AccessTools.Method(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_InitLevel);
            }

            [HarmonyPrefix]
            public static void Prefix(out bool __state)
            {
                __state = false;
                if (CoopSessionManager.IsSessionActive)
                {
                    bool isSnapshotLoad = (!CoopSessionManager.Transport.IsHost && CoopSessionManager.IsClientAwaitingSnapshotLoad)
                        || CoopSessionManager.IsHostSnapshotReloadPending
                        || Determinism.LockstepClock.PendingSnapshotEntityIdCounter != 0;
                    if (isSnapshotLoad)
                        Determinism.LockstepClock.LoadingLevel = true;
                    else
                        CoopSessionManager.ClearInSyncedLevelForNewLoad();
                }
                if (Determinism.LockstepClock.IsDeterministicModeActive)
                {
                    Determinism.LockstepClock.EnterInitLevel();
                    __state = true;
                    Determinism.LockstepClock.ResetSyncedRandomStreamsForInitLevel();
                }
            }

            [HarmonyFinalizer]
            public static void Finalizer(bool __state)
            {
                if (__state)
                    Determinism.LockstepClock.ExitInitLevel();
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                if (!CoopSessionManager.IsSessionActive) return;

                if (CoopSessionManager.Transport.IsHost)
                {
                    // Snapshot export is triggered from CoopSessionManager.OnLevelLoadComplete, not
                    // here: InitLevel fires while the save is still deserializing.
                    ModLogger.Info("[SessionLifecyclePatches] Host level initialized; snapshot will be sent after load completes.");
                }
                else
                {
                    // Do NOT calibrate here: InitLevel runs on the loader's background thread and
                    // the level is not fully restored yet (see LevelLoadCompletePatch).
                    ModLogger.Info("[SessionLifecyclePatches] Client InitLevel fired; waiting for loader completion.");
                }
            }
        }
    }
}
