using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.CompilerServices;
using DXVision;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Sync;

namespace TABCoopMod.Determinism
{
    /// <summary>
    /// Zero-stall, zombies-only delayed 1-bit midpoint tie-break canceller (Option B).
    ///
    /// Background: When Host and Client run on different CPU microarchitectures (e.g. Intel vs AMD),
    /// 1-ULP native physics / CRT math tail differences landing near a (k + 0.5) / 256 quantization
    /// midpoint are amplified to +-1/256 (+-0.00390625) cell/velocity jumps that compound over time
    /// on roaming zombies.
    ///
    /// Mechanism:
    /// - Never touches player units (zero impact on local micro / _unitOwnership / reverse-align).
    /// - Never stalls the simulation clock (preserves 0.5 RTT symmetric turn scheduling).
    /// - Host collects zombies whose raw pre-quantization X/Y (3% band) or Vx/Vy (1% band) fell near
    ///   a rounding midpoint and broadcasts compact <=1050B UDP packets (SendChannel.UnreliableSequenced)
    ///   containing (EntityId delta, 4-bit axisMask, 4-bit hostRoundedLsb).
    /// - Client keeps an 8-step ring buffer of near-midpoint zombie LSB + rounding direction. When a
    ///   Host packet arrives (either early -> applied at exact same simTick with 0 delay, or 1..6
    ///   physics steps late -> matched in ring buffer), Client checks only the listed zombies and
    ///   cancels confirmed rounding flips with exact +-1/256 position/velocity nudges plus
    ///   velocity-integral position compensation (deltaV * elapsedSteps / 12f).
    /// </summary>
    internal static class ZombieMidpointCanceller
    {
        public const int ModeOff = 0;
        public const int ModeHostCollect = 1;
        public const int ModeClientCapture = 2;

        // Host emission half-bands in grid-step units around frac == 0.5:
        // Pos: +-0.04 (8% band -> +-3.9e-5 cells at scale=1024, covers +-1.3..5 ULPs across 416x416 maps).
        // Vel: +-0.025 (5% band when velocity quantization is explicitly enabled).
        private const double HostPosHalfBand = 0.04;
        private const double HostVelHalfBand = 0.025;

        // Client capture half-band (wider than Host so genuine flips are always captured,
        // while already-drifted zombies far from a midpoint are ignored cleanly).
        private const double ClientCaptureHalfBand = 0.12;

        // Keep every datagram safely under DirectFastPath's 1150B unreliable UDP MTU threshold.
        private const int MaxPacketPayloadBytes = 1050;
        private const int MaxPacketsPerPhysicsStep = 8;
        private const int MaxExactCollidedBodiesPerStep = 384;
        private const int MaxWorkerCollidedCapture = 512;
        private const int MaxWorkerPriorityExtraCapture = 128;
        private const ushort CollidedExactBatchFlag = 0x8000;
        private const int MaxRingSlots = 16;
        private const int MaxDelayedPhysicsSteps = 10; // ~833ms at 12Hz
        private const float PhysicsStepDtSec = 1.0f / 12.0f;
        private const double LogSummaryIntervalMs = 30000.0;

        private const int MaxWorkers = 8;

        private struct HostHitEntry
        {
            public ulong EntityId;
            public byte MaskAndLsb; // low 4 bits = axisMask (X,Y,Vx,Vy), high 4 bits = hostLsb (X,Y,Vx,Vy)
        }

        private struct HostCollidedPosEntry
        {
            public ulong EntityId;
            public uint QuantizedX;
            public uint QuantizedY;
            public byte Priority; // 2 = Harpy / Boss, 1 = Venom / Player Unit, 0 = Standard melee zombie
        }

        private struct ClientSampleEntry
        {
            public ulong EntityId;
            public ushort PackedAxes; // 4 bits per axis: bit0=isNear, bit1=lsb, bit2=roundedUp
        }

        private sealed class ClientRingSlot
        {
            public int SimTick = -1;
            public int PhysOrdinal = -1;
            public int ScaleInt;
            public readonly Dictionary<ulong, ushort> Samples = new Dictionary<ulong, ushort>(512);
        }

        private sealed class IncomingMidpointBatch
        {
            public int Generation;
            public int SimTick;
            public int ScaleInt;
            public bool IsCollidedExact;
            public HostHitEntry[] Entries;
            public HostCollidedPosEntry[] CollidedEntries;
        }

        private static readonly List<HostHitEntry>[] _workerHostHits = CreateHostWorkerLists();
        private static readonly List<HostCollidedPosEntry>[] _workerHostCollided = CreateHostCollidedLists();
        private static readonly List<ClientSampleEntry>[] _workerClientSamples = CreateClientWorkerLists();
        private static readonly List<HostHitEntry> _mergedHostHits = new List<HostHitEntry>(1024);
        private static readonly List<HostCollidedPosEntry> _mergedHostCollided = new List<HostCollidedPosEntry>(256);

        private static readonly ConcurrentQueue<(int Generation, byte[] Payload)> _hostOutgoingQueue =
            new ConcurrentQueue<(int, byte[])>();
        private static readonly ConcurrentQueue<IncomingMidpointBatch> _clientIncomingQueue =
            new ConcurrentQueue<IncomingMidpointBatch>();

        private static readonly ClientRingSlot[] _clientRing = CreateClientRing();
        private static readonly List<IncomingMidpointBatch> _clientEarlyBatches = new List<IncomingMidpointBatch>(8);
        private static readonly ConcurrentDictionary<Type, bool> _zombieTypeCache = new ConcurrentDictionary<Type, bool>();
        private static readonly ConcurrentDictionary<Type, byte> _collidedPriorityCache = new ConcurrentDictionary<Type, byte>();

        private static volatile int _generation;
        private static int _localPhysOrdinal;

        // Periodic diagnostics (logged only when active & non-zero or verbose)
        private static double _lastStatsLogMs = -100000.0;
        private static int _statHostPacketsSent;
        private static int _statHostHitsSent;
        private static long _statHostBytesSent;
        private static int _statClientFlipsCancelled;
        private static int _statClientPosFlips;
        private static int _statClientVelFlips;
        private static int _statClientEarlyApplied;
        private static int _statClientDelayedApplied;
        private static int _statClientStaleDropped;
        private static int _statClientCollidedPreAligned;

        private static List<HostHitEntry>[] CreateHostWorkerLists()
        {
            var arr = new List<HostHitEntry>[MaxWorkers];
            for (int i = 0; i < MaxWorkers; i++)
                arr[i] = new List<HostHitEntry>(256);
            return arr;
        }

        private static List<HostCollidedPosEntry>[] CreateHostCollidedLists()
        {
            var arr = new List<HostCollidedPosEntry>[MaxWorkers];
            for (int i = 0; i < MaxWorkers; i++)
                arr[i] = new List<HostCollidedPosEntry>(64);
            return arr;
        }

        private static List<ClientSampleEntry>[] CreateClientWorkerLists()
        {
            var arr = new List<ClientSampleEntry>[MaxWorkers];
            for (int i = 0; i < MaxWorkers; i++)
                arr[i] = new List<ClientSampleEntry>(1024);
            return arr;
        }

        private static ClientRingSlot[] CreateClientRing()
        {
            var arr = new ClientRingSlot[MaxRingSlots];
            for (int i = 0; i < MaxRingSlots; i++)
                arr[i] = new ClientRingSlot();
            return arr;
        }

        public static void Reset()
        {
            _generation++;
            _localPhysOrdinal = 0;
            for (int i = 0; i < MaxWorkers; i++)
            {
                _workerHostHits[i].Clear();
                _workerHostCollided[i].Clear();
                _workerClientSamples[i].Clear();
            }
            _mergedHostHits.Clear();
            _mergedHostCollided.Clear();
            while (_hostOutgoingQueue.TryDequeue(out _)) { }
            while (_clientIncomingQueue.TryDequeue(out _)) { }
            for (int i = 0; i < MaxRingSlots; i++)
            {
                _clientRing[i].SimTick = -1;
                _clientRing[i].PhysOrdinal = -1;
                _clientRing[i].ScaleInt = 0;
                _clientRing[i].Samples.Clear();
            }
            _clientEarlyBatches.Clear();
            _statHostPacketsSent = 0;
            _statHostHitsSent = 0;
            _statHostBytesSent = 0;
            _statClientFlipsCancelled = 0;
            _statClientPosFlips = 0;
            _statClientVelFlips = 0;
            _statClientEarlyApplied = 0;
            _statClientDelayedApplied = 0;
            _statClientStaleDropped = 0;
            _statClientCollidedPreAligned = 0;
            _lastStatsLogMs = -100000.0;
        }

        /// <summary>
        /// Decides whether the current physics step should collect (Host) or capture/apply (Client)
        /// zombie midpoint tie-breaks, and clears the active worker scratch lists.
        /// </summary>
        public static int BeginPhysicsStep(int posScaleInt, int velScaleInt, int workerCount)
        {
            if ((posScaleInt <= 0 && velScaleInt <= 0) || LockstepClock.LoadingLevel || !CoopSessionManager.IsInSyncedLevel)
                return ModeOff;
            if (CoopSessionManager.IsStrictMode || !CoopSessionManager.EnableAsyncPosAlign)
                return ModeOff;

            var transport = CoopSessionManager.Transport;
            if (transport == null || !transport.IsActive)
                return ModeOff;

            int wc = workerCount < 1 ? 1 : (workerCount > MaxWorkers ? MaxWorkers : workerCount);
            if (transport.IsHost)
            {
                if (transport.ConnectedPeers == null || transport.ConnectedPeers.Count <= 1)
                    return ModeOff;
                for (int w = 0; w < wc; w++)
                {
                    _workerHostHits[w].Clear();
                    _workerHostCollided[w].Clear();
                }
                return ModeHostCollect;
            }
            else
            {
                for (int w = 0; w < wc; w++)
                    _workerClientSamples[w].Clear();
                return ModeClientCapture;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsEligibleUnitFast(DXEntity ent)
        {
            // Cover both Zombies and Player Combat/Worker Units (Sniper/Soldier/Ranger/Titan/etc.),
            // excluding Projectiles (0x4000... prefix with bit 61 == 0) and purely visual Colonists/Ravens.
            if ((ent.ID & 0xE000000000000000UL) == 0x4000000000000000UL)
                return false;
            Type t = ent.GetType();
            if (_zombieTypeCache.TryGetValue(t, out bool cached))
                return cached;
            bool eligible = GameBridge.IsZombieType(t)
                || (GameBridge.TypeUnit != null && GameBridge.TypeUnit.IsAssignableFrom(t) && !GameBridge.IsColonistType(t));
            _zombieTypeCache[t] = eligible;
            return eligible;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte GetCollidedPriorityFast(DXEntity ent)
        {
            Type t = ent.GetType();
            if (_collidedPriorityCache.TryGetValue(t, out byte cached))
                return cached;
            byte prio = 0;
            if ((GameBridge.TypeZombieHarpy != null && GameBridge.TypeZombieHarpy.IsAssignableFrom(t))
                || GameBridge.IsBossZombieType(t))
            {
                prio = 2;
            }
            else if ((GameBridge.TypeZombieVenom != null && GameBridge.TypeZombieVenom.IsAssignableFrom(t))
                || !GameBridge.IsZombieType(t))
            {
                prio = 1;
            }
            _collidedPriorityCache[t] = prio;
            return prio;
        }

        /// <summary>
        /// Thread-safe per-worker hook called right alongside quantization for each active dynamic body.
        /// Covers both Zombies and Player Units (0.00097-cell IEEE midpoint tie-breaking has zero visual impact).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ObserveBody(
            int workerIdx,
            int mode,
            DXEntity ent,
            PointF rawPhysPos,
            PointF rawPhysVel,
            PointF quantizedPos,
            bool hasActiveArbiter,
            bool posValid,
            bool velValid,
            double posScale,
            double velScale)
        {
            if (mode == ModeOff || (uint)workerIdx >= MaxWorkers || !IsEligibleUnitFast(ent))
                return;

            if (mode == ModeHostCollect)
            {
                if (hasActiveArbiter && posValid && posScale > 0.0 && posScale <= 2048.0)
                {
                    var colList = _workerHostCollided[workerIdx];
                    byte prio = GetCollidedPriorityFast(ent);
                    int workerCap = prio > 0 ? (MaxWorkerCollidedCapture + MaxWorkerPriorityExtraCapture) : MaxWorkerCollidedCapture;
                    if (colList.Count < workerCap
                        && quantizedPos.X >= 0f && quantizedPos.Y >= 0f
                        && quantizedPos.X < 512f && quantizedPos.Y < 512f)
                    {
                        uint qx = (uint)Math.Round((double)quantizedPos.X * posScale);
                        uint qy = (uint)Math.Round((double)quantizedPos.Y * posScale);
                        if (qx <= 0xFFFFFu && qy <= 0xFFFFFu)
                        {
                            colList.Add(new HostCollidedPosEntry
                            {
                                EntityId = ent.ID,
                                QuantizedX = qx,
                                QuantizedY = qy,
                                Priority = prio
                            });
                        }
                    }
                }

                byte axisMask = 0;
                byte lsbMask = 0;
                if (posValid && posScale > 0.0)
                {
                    if (CheckHostNearMidpoint(rawPhysPos.X, posScale, HostPosHalfBand, out int lsb))
                    {
                        axisMask |= 1;
                        if (lsb != 0) lsbMask |= 1;
                    }
                    if (CheckHostNearMidpoint(rawPhysPos.Y, posScale, HostPosHalfBand, out lsb))
                    {
                        axisMask |= 2;
                        if (lsb != 0) lsbMask |= 2;
                    }
                }
                if (velValid && velScale > 0.0)
                {
                    if (CheckHostNearMidpoint(rawPhysVel.X, velScale, HostVelHalfBand, out int lsb))
                    {
                        axisMask |= 4;
                        if (lsb != 0) lsbMask |= 4;
                    }
                    if (CheckHostNearMidpoint(rawPhysVel.Y, velScale, HostVelHalfBand, out lsb))
                    {
                        axisMask |= 8;
                        if (lsb != 0) lsbMask |= 8;
                    }
                }
                if (axisMask != 0)
                {
                    _workerHostHits[workerIdx].Add(new HostHitEntry
                    {
                        EntityId = ent.ID,
                        MaskAndLsb = (byte)(axisMask | (lsbMask << 4))
                    });
                }
            }
            else if (mode == ModeClientCapture)
            {
                ushort packed = 0;
                if (posValid && posScale > 0.0)
                {
                    packed |= EncodeClientAxis(rawPhysPos.X, posScale, 0);
                    packed |= EncodeClientAxis(rawPhysPos.Y, posScale, 4);
                }
                if (velValid && velScale > 0.0)
                {
                    packed |= EncodeClientAxis(rawPhysVel.X, velScale, 8);
                    packed |= EncodeClientAxis(rawPhysVel.Y, velScale, 12);
                }
                if (packed != 0)
                {
                    _workerClientSamples[workerIdx].Add(new ClientSampleEntry
                    {
                        EntityId = ent.ID,
                        PackedAxes = packed
                    });
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool CheckHostNearMidpoint(float rawVal, double scale, double halfBand, out int roundedLsb)
        {
            double scaled = (double)rawVal * scale;
            double frac = scaled - Math.Floor(scaled);
            if (Math.Abs(frac - 0.5) >= halfBand)
            {
                roundedLsb = 0;
                return false;
            }
            long r = (long)Math.Round(scaled, MidpointRounding.ToEven);
            roundedLsb = (int)(r & 1L);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ushort EncodeClientAxis(float rawVal, double scale, int shift)
        {
            double scaled = (double)rawVal * scale;
            double fl = Math.Floor(scaled);
            double frac = scaled - fl;
            if (Math.Abs(frac - 0.5) >= ClientCaptureHalfBand)
                return 0;

            long k = (long)fl;
            long r = (long)Math.Round(scaled, MidpointRounding.ToEven);
            int lsb = (int)(r & 1L);
            int up = r > k ? 1 : 0;
            // bit0=1 (isNear), bit1=lsb, bit2=roundedUp
            return (ushort)((1 | (lsb << 1) | (up << 2)) << shift);
        }

        private static void CompactCollidedEntriesToMaxCap(
            List<HostCollidedPosEntry> entries,
            int maxCap)
        {
            if (entries == null || maxCap <= 0 || entries.Count <= maxCap)
                return;

            // Preserve high-sensitivity specials (Priority 2: Harpy/Boss, Priority 1: Venom/Player)
            // ahead of standard melee zombies so threshold-jumping Harpies are never crowded out during swarms.
            bool hasPriorities = false;
            int total = entries.Count;
            for (int i = 0; i < total; i++)
            {
                if (entries[i].Priority != 0)
                {
                    hasPriorities = true;
                    break;
                }
            }

            if (!hasPriorities)
            {
                for (int i = 0; i < maxCap; i++)
                {
                    int srcIdx = (int)(((long)i * total) / maxCap);
                    entries[i] = entries[srcIdx];
                }
                entries.RemoveRange(maxCap, total - maxCap);
                return;
            }

            var p2 = new List<HostCollidedPosEntry>(64);
            var p1 = new List<HostCollidedPosEntry>(64);
            var p0 = new List<HostCollidedPosEntry>(total);
            for (int i = 0; i < total; i++)
            {
                var e = entries[i];
                if (e.Priority >= 2) p2.Add(e);
                else if (e.Priority == 1) p1.Add(e);
                else p0.Add(e);
            }

            entries.Clear();
            void AppendUpToCap(List<HostCollidedPosEntry> src)
            {
                int rem = maxCap - entries.Count;
                if (rem <= 0 || src.Count == 0) return;
                if (src.Count <= rem)
                {
                    entries.AddRange(src);
                    return;
                }
                for (int i = 0; i < rem; i++)
                {
                    int srcIdx = (int)(((long)i * src.Count) / rem);
                    entries.Add(src[srcIdx]);
                }
            }

            AppendUpToCap(p2);
            AppendUpToCap(p1);
            AppendUpToCap(p0);
            if (entries.Count > 1)
                entries.Sort((a, b) => a.EntityId.CompareTo(b.EntityId));
        }

        /// <summary>
        /// Host: merges worker midpoint hits, packs 1..3 <=1050B unreliable UDP datagrams,
        /// and enqueues them for MainThread broadcast in CoopSessionManager.DrainAsyncQueues().
        /// </summary>
        public static void FinishHostPhysicsStep(int simTick, int scaleInt, int workerCount)
        {
            int wc = workerCount < 1 ? 1 : (workerCount > MaxWorkers ? MaxWorkers : workerCount);
            _mergedHostHits.Clear();
            _mergedHostCollided.Clear();
            for (int w = 0; w < wc; w++)
            {
                var list = _workerHostHits[w];
                if (list.Count > 0)
                {
                    _mergedHostHits.AddRange(list);
                    list.Clear();
                }
                var col = _workerHostCollided[w];
                if (col.Count > 0)
                {
                    _mergedHostCollided.AddRange(col);
                    col.Clear();
                }
            }
            if (_mergedHostCollided.Count > 1)
                _mergedHostCollided.Sort((a, b) => a.EntityId.CompareTo(b.EntityId));
            if (_mergedHostCollided.Count > MaxExactCollidedBodiesPerStep)
                CompactCollidedEntriesToMaxCap(_mergedHostCollided, MaxExactCollidedBodiesPerStep);

            if (_mergedHostHits.Count == 0 && _mergedHostCollided.Count == 0)
                return;

            if (_mergedHostHits.Count > 1)
                _mergedHostHits.Sort((a, b) => a.EntityId.CompareTo(b.EntityId));

            int gen = _generation;
            int idx = 0;
            int total = _mergedHostHits.Count;
            int pktsBuilt = 0;

            while (idx < total && pktsBuilt < MaxPacketsPerPhysicsStep)
            {
                using (var ms = new MemoryStream(Math.Min(MaxPacketPayloadBytes, 16 + (total - idx) * 4)))
                using (var bw = new BinaryWriter(ms))
                {
                    bw.Write(simTick);
                    bw.Write((ushort)(scaleInt & 0x7FFF));
                    long countPos = ms.Position;
                    bw.Write((ushort)0); // placeholder for entryCount

                    ulong prevId = 0UL;
                    int written = 0;
                    while (idx < total && written < 65535)
                    {
                        var h = _mergedHostHits[idx];
                        // Worst-case entry size: 10B varint + 1B mask = 11B
                        if (written > 0 && ms.Position + 11 > MaxPacketPayloadBytes)
                            break;

                        ulong delta = h.EntityId >= prevId ? (h.EntityId - prevId) : 0UL;
                        NetCommand.WriteVarUInt64(bw, delta);
                        bw.Write(h.MaskAndLsb);
                        prevId = h.EntityId;
                        written++;
                        idx++;
                    }

                    if (written == 0) break;

                    bw.Flush();
                    byte[] payload = ms.ToArray();
                    // Patch entryCount at offset 6..7 (little-endian ushort)
                    payload[countPos] = (byte)(written & 0xFF);
                    payload[countPos + 1] = (byte)((written >> 8) & 0xFF);

                    // Bound queue depth so a paused/stalled main thread never accumulates old datagrams.
                    if (_hostOutgoingQueue.Count >= 48)
                        _hostOutgoingQueue.TryDequeue(out _);
                    _hostOutgoingQueue.Enqueue((gen, payload));

                    pktsBuilt++;
                    _statHostPacketsSent++;
                    _statHostHitsSent += written;
                    _statHostBytesSent += payload.Length;
                }
            }

            // Emit bounded batch collided body exact quantized positions (<= 192 bodies, 5B packed XY)
            // so pipelined Clients overwrite CP_HASH_PAIR pointer-order divergence BEFORE UpdateGameLogic runs.
            if (_mergedHostCollided.Count > 0 && scaleInt > 0 && scaleInt <= 2048)
            {
                int cIdx = 0;
                int cTotal = _mergedHostCollided.Count;
                int cPkts = 0;
                while (cIdx < cTotal && cPkts < 4)
                {
                    using (var ms = new MemoryStream(Math.Min(MaxPacketPayloadBytes, 16 + (cTotal - cIdx) * 8)))
                    using (var bw = new BinaryWriter(ms))
                    {
                        bw.Write(simTick);
                        bw.Write((ushort)((scaleInt & 0x7FFF) | CollidedExactBatchFlag));
                        long countPos = ms.Position;
                        bw.Write((ushort)0);

                        ulong prevId = 0UL;
                        int written = 0;
                        while (cIdx < cTotal && written < 65535)
                        {
                            var c = _mergedHostCollided[cIdx];
                            if (written > 0 && ms.Position + 15 > MaxPacketPayloadBytes)
                                break;
                            ulong delta = c.EntityId >= prevId ? (c.EntityId - prevId) : 0UL;
                            NetCommand.WriteVarUInt64(bw, delta);
                            ulong packed40 = ((ulong)(c.QuantizedX & 0xFFFFFu)) | (((ulong)(c.QuantizedY & 0xFFFFFu)) << 20);
                            bw.Write((uint)(packed40 & 0xFFFFFFFFUL));
                            bw.Write((byte)((packed40 >> 32) & 0xFFUL));
                            prevId = c.EntityId;
                            written++;
                            cIdx++;
                        }
                        if (written == 0) break;

                        bw.Flush();
                        byte[] payload = ms.ToArray();
                        payload[countPos] = (byte)(written & 0xFF);
                        payload[countPos + 1] = (byte)((written >> 8) & 0xFF);
                        if (_hostOutgoingQueue.Count >= 48)
                            _hostOutgoingQueue.TryDequeue(out _);
                        _hostOutgoingQueue.Enqueue((gen, payload));
                        cPkts++;
                        _statHostPacketsSent++;
                        _statHostBytesSent += payload.Length;
                    }
                }
                _mergedHostCollided.Clear();
            }

            MaybeLogHostStats();
        }

        /// <summary>
        /// MainThread (Host): drains encoded datagrams to broadcast on SendChannel.UnreliableSequenced.
        /// </summary>
        public static bool TryDequeueHostOutgoingPacket(out byte[] payload)
        {
            int curGen = _generation;
            while (_hostOutgoingQueue.TryDequeue(out var item))
            {
                if (item.Generation == curGen && item.Payload != null && item.Payload.Length >= 8)
                {
                    payload = item.Payload;
                    return true;
                }
            }
            payload = null;
            return false;
        }

        /// <summary>
        /// MainThread (Client): decodes an incoming PacketType.ZombieMidpointSync packet and enqueues
        /// it for zero-stall consumption at the end of Client's physics step.
        /// </summary>
        public static void OnClientPacketReceived(BinaryReader r)
        {
            if (r == null || r.BaseStream.Position + 8 > r.BaseStream.Length)
                return;

            int simTick = r.ReadInt32();
            ushort rawScaleField = r.ReadUInt16();
            bool isCollidedExact = (rawScaleField & CollidedExactBatchFlag) != 0;
            int scaleInt = rawScaleField & 0x7FFF;
            int count = r.ReadUInt16();
            if (count <= 0 || count > 2048 || scaleInt <= 0)
                return;

            if (isCollidedExact)
            {
                var colEntries = new HostCollidedPosEntry[count];
                ulong cPrevId = 0UL;
                int cActual = 0;
                for (int i = 0; i < count; i++)
                {
                    if (r.BaseStream.Position >= r.BaseStream.Length) break;
                    ulong id = cPrevId + NetCommand.ReadVarUInt64(r);
                    if (r.BaseStream.Position + 5 > r.BaseStream.Length) break;
                    uint lo32 = r.ReadUInt32();
                    byte hi8 = r.ReadByte();
                    ulong packed40 = lo32 | ((ulong)hi8 << 32);
                    cPrevId = id;
                    colEntries[cActual++] = new HostCollidedPosEntry
                    {
                        EntityId = id,
                        QuantizedX = (uint)(packed40 & 0xFFFFFUL),
                        QuantizedY = (uint)((packed40 >> 20) & 0xFFFFFUL)
                    };
                }
                if (cActual == 0) return;
                if (cActual < count)
                    Array.Resize(ref colEntries, cActual);
                if (_clientIncomingQueue.Count >= 64)
                    _clientIncomingQueue.TryDequeue(out _);
                _clientIncomingQueue.Enqueue(new IncomingMidpointBatch
                {
                    Generation = _generation,
                    SimTick = simTick,
                    ScaleInt = scaleInt,
                    IsCollidedExact = true,
                    CollidedEntries = colEntries
                });
                return;
            }

            var entries = new HostHitEntry[count];
            ulong prevId = 0UL;
            int actual = 0;
            for (int i = 0; i < count; i++)
            {
                if (r.BaseStream.Position >= r.BaseStream.Length) break;
                ulong id = prevId + NetCommand.ReadVarUInt64(r);
                if (r.BaseStream.Position >= r.BaseStream.Length) break;
                byte maskAndLsb = r.ReadByte();
                prevId = id;
                entries[actual++] = new HostHitEntry { EntityId = id, MaskAndLsb = maskAndLsb };
            }
            if (actual == 0) return;
            if (actual < count)
                Array.Resize(ref entries, actual);

            if (_clientIncomingQueue.Count >= 48)
                _clientIncomingQueue.TryDequeue(out _);
            _clientIncomingQueue.Enqueue(new IncomingMidpointBatch
            {
                Generation = _generation,
                SimTick = simTick,
                ScaleInt = scaleInt,
                Entries = entries
            });
        }

        /// <summary>
        /// Client (physics thread): commits this step's near-midpoint zombie LSBs into the ring buffer,
        /// drains any matching Host batches (both early-arrived exact-tick batches and 1..6 step delayed
        /// batches), and cancels confirmed +-1/256 midpoint flips without ever blocking the simulation.
        /// </summary>
        public static void FinishClientPhysicsStepAndApply(int simTick, int scaleInt, int workerCount, int nCells)
        {
            int wc = workerCount < 1 ? 1 : (workerCount > MaxWorkers ? MaxWorkers : workerCount);
            int curOrdinal = ++_localPhysOrdinal;
            var slot = _clientRing[curOrdinal % MaxRingSlots];
            slot.SimTick = simTick;
            slot.PhysOrdinal = curOrdinal;
            slot.ScaleInt = scaleInt;
            slot.Samples.Clear();

            for (int w = 0; w < wc; w++)
            {
                var list = _workerClientSamples[w];
                for (int i = 0; i < list.Count; i++)
                {
                    var s = list[i];
                    slot.Samples[s.EntityId] = s.PackedAxes;
                }
                list.Clear();
            }

            int curGen = _generation;
            var game = DXGame.Current;
            int effectiveScale = scaleInt > 0 ? scaleInt : LockstepClock.EffectivePhysicsVelQuantScale;
            if (game == null || effectiveScale <= 0) return;

            // 1. Re-evaluate previously early-arrived batches that are now due.
            for (int i = _clientEarlyBatches.Count - 1; i >= 0; i--)
            {
                var eb = _clientEarlyBatches[i];
                if (eb.Generation != curGen || eb.ScaleInt != scaleInt)
                {
                    _clientEarlyBatches.RemoveAt(i);
                    continue;
                }
                if (eb.SimTick <= simTick)
                {
                    _clientEarlyBatches.RemoveAt(i);
                    ApplyClientBatch(game, eb, curOrdinal, scaleInt, nCells, wasEarly: true);
                }
                else if (eb.SimTick - simTick > 40)
                {
                    _clientEarlyBatches.RemoveAt(i);
                }
            }

            // 2. Drain newly received packets.
            while (_clientIncomingQueue.TryDequeue(out var batch))
            {
                if (batch.Generation != curGen || batch.ScaleInt != scaleInt)
                    continue;
                if (!batch.IsCollidedExact && batch.Entries == null)
                    continue;
                if (batch.IsCollidedExact && batch.CollidedEntries == null)
                    continue;

                if (batch.SimTick > simTick)
                {
                    if (batch.SimTick - simTick <= 40 && _clientEarlyBatches.Count < 24)
                        _clientEarlyBatches.Add(batch);
                    continue;
                }

                ApplyClientBatch(game, batch, curOrdinal, scaleInt, nCells, wasEarly: false);
            }

            MaybeLogClientStats();
        }

        private static void ApplyClientBatch(
            DXGame game,
            IncomingMidpointBatch batch,
            int curOrdinal,
            int scaleInt,
            int nCells,
            bool wasEarly)
        {
            ClientRingSlot matchedSlot = null;
            for (int i = 0; i < MaxRingSlots; i++)
            {
                var rs = _clientRing[i];
                if (rs.SimTick == batch.SimTick && rs.ScaleInt == scaleInt && rs.PhysOrdinal >= 0)
                {
                    matchedSlot = rs;
                    break;
                }
            }

            if (matchedSlot == null)
            {
                _statClientStaleDropped++;
                return;
            }

            int elapsedSteps = curOrdinal - matchedSlot.PhysOrdinal;
            if (elapsedSteps < 0 || elapsedSteps > MaxDelayedPhysicsSteps)
            {
                _statClientStaleDropped++;
                return;
            }

            if (batch.IsCollidedExact)
            {
                // Pre-logic collided body exact sync only applies at elapsedSteps == 0 (before UpdateGameLogic
                // consumes ent.Position at this exact tick) so a delayed packet never rewinds moving units.
                if (elapsedSteps != 0 || scaleInt <= 0)
                    return;

                float invScale = 1.0f / scaleInt;
                float maxC = nCells > 1 ? nCells - invScale : float.MaxValue;
                var colArr = batch.CollidedEntries;
                int colApplied = 0;
                for (int i = 0; i < colArr.Length; i++)
                {
                    var ce = colArr[i];
                    DXEntity ent = game.GetEntityByID(ce.EntityId);
                    if (ent == null || ent.Disposed || ent.PhysicalType != DXBodyType.Dynamic || !IsEligibleUnitFast(ent))
                        continue;
                    if (CoopSessionManager.IsLocallyControlledPlayerUnitForPreSync(ent))
                        continue;
                    DXPhysicBody body = ent.Body;
                    if (body == null || body.Handle == IntPtr.Zero)
                        continue;

                    float hx = (float)((double)ce.QuantizedX * invScale);
                    float hy = (float)((double)ce.QuantizedY * invScale);
                    if (nCells > 1)
                    {
                        if (hx < 0.5f) hx = 0.5f;
                        else if (hx > maxC) hx = maxC;
                        if (hy < 0.5f) hy = 0.5f;
                        else if (hy > maxC) hy = maxC;
                    }
                    PointF curP = ent.Position;
                    float dx = hx - curP.X;
                    float dy = hy - curP.Y;
                    if (dx == 0f && dy == 0f)
                        continue;
                    float distSq = dx * dx + dy * dy;
                    if (distSq > 0.16f) // > 0.40 cells is prior macro drift, handled smoothly by AsyncPosAlign
                        continue;

                    var targetP = new PointF(hx, hy);
                    body.PhysicPosition = targetP;
                    body.PositionComputed = targetP;
                    ent.Position = targetP;
                    colApplied++;
                }
                if (colApplied > 0)
                    _statClientCollidedPreAligned += colApplied;
                return;
            }

            int velScaleInt = LockstepClock.EffectivePhysicsVelQuantScale;
            float invPosScale = scaleInt > 0 ? (1.0f / scaleInt) : 0f;
            float invVelScale = velScaleInt > 0 ? (1.0f / velScaleInt) : 0f;
            float elapsedSec = elapsedSteps * PhysicsStepDtSec;
            float maxCoord = (nCells > 1 && invPosScale > 0f) ? nCells - invPosScale : (nCells > 1 ? nCells - 0.0009765625f : float.MaxValue);
            int flipsInBatch = 0;

            var samples = matchedSlot.Samples;
            var entries = batch.Entries;
            for (int i = 0; i < entries.Length; i++)
            {
                var h = entries[i];
                if (!samples.TryGetValue(h.EntityId, out ushort cPacked))
                    continue;

                byte axisMask = (byte)(h.MaskAndLsb & 0x0F);
                byte hostLsbMask = (byte)((h.MaskAndLsb >> 4) & 0x0F);

                float dPosX = 0f, dPosY = 0f, dVelX = 0f, dVelY = 0f;
                bool anyPosFlip = false, anyVelFlip = false;

                if (invPosScale > 0f && (axisMask & 1) != 0 && TryComputeAxisFlip(cPacked, 0, (hostLsbMask & 1) != 0 ? 1 : 0, out int sdx))
                {
                    dPosX += sdx * invPosScale;
                    anyPosFlip = true;
                }
                if (invPosScale > 0f && (axisMask & 2) != 0 && TryComputeAxisFlip(cPacked, 4, (hostLsbMask & 2) != 0 ? 1 : 0, out int sdy))
                {
                    dPosY += sdy * invPosScale;
                    anyPosFlip = true;
                }
                if (invVelScale > 0f && (axisMask & 4) != 0 && TryComputeAxisFlip(cPacked, 8, (hostLsbMask & 4) != 0 ? 1 : 0, out int sdvx))
                {
                    float dvx = sdvx * invVelScale;
                    dVelX += dvx;
                    if (elapsedSteps > 0) dPosX += dvx * elapsedSec;
                    anyVelFlip = true;
                }
                if (invVelScale > 0f && (axisMask & 8) != 0 && TryComputeAxisFlip(cPacked, 12, (hostLsbMask & 8) != 0 ? 1 : 0, out int sdvy))
                {
                    float dvy = sdvy * invVelScale;
                    dVelY += dvy;
                    if (elapsedSteps > 0) dPosY += dvy * elapsedSec;
                    anyVelFlip = true;
                }

                if (!anyPosFlip && !anyVelFlip)
                    continue;

                // Hard sanity clamp: midpoint cancellation can never exceed ~0.01 cells.
                if (Math.Abs(dPosX) > 0.02f || Math.Abs(dPosY) > 0.02f || Math.Abs(dVelX) > 0.02f || Math.Abs(dVelY) > 0.02f)
                    continue;

                DXEntity ent = game.GetEntityByID(h.EntityId);
                if (ent == null || ent.Disposed || ent.PhysicalType != DXBodyType.Dynamic || !IsEligibleUnitFast(ent))
                    continue;
                DXPhysicBody body = ent.Body;
                if (body == null || body.Handle == IntPtr.Zero)
                    continue;

                bool writePos = dPosX != 0f || dPosY != 0f;
                bool writeVel = dVelX != 0f || dVelY != 0f;
                PointF newPos = ent.Position;
                PointF newVel = body.Velocity;

                if (writePos)
                {
                    float nx = newPos.X + dPosX;
                    float ny = newPos.Y + dPosY;
                    if ((elapsedSteps == 0 || !anyVelFlip) && scaleInt > 0)
                    {
                        nx = LockstepClock.QuantizeCoord(nx);
                        ny = LockstepClock.QuantizeCoord(ny);
                    }
                    if (float.IsNaN(nx) || float.IsInfinity(nx) || float.IsNaN(ny) || float.IsInfinity(ny))
                        writePos = false;
                    else
                    {
                        if (nCells > 1)
                        {
                            if (nx < 0.5f) nx = 0.5f;
                            else if (nx > maxCoord) nx = maxCoord;
                            if (ny < 0.5f) ny = 0.5f;
                            else if (ny > maxCoord) ny = maxCoord;
                        }
                        newPos = new PointF(nx, ny);
                    }
                }

                if (writeVel)
                {
                    float nvx = LockstepClock.QuantizeVelocityScalar(newVel.X + dVelX);
                    float nvy = LockstepClock.QuantizeVelocityScalar(newVel.Y + dVelY);
                    if (float.IsNaN(nvx) || float.IsInfinity(nvx) || float.IsNaN(nvy) || float.IsInfinity(nvy))
                        writeVel = false;
                    else
                        newVel = new PointF(nvx, nvy);
                }

                if (!writePos && !writeVel)
                    continue;

                if (writePos)
                {
                    body.PhysicPosition = newPos;
                    body.PositionComputed = newPos;
                    ent.Position = newPos;
                }
                if (writeVel)
                {
                    body.PhysicVelocity = newVel;
                    body.Velocity = newVel;
                }

                flipsInBatch++;
                if (anyPosFlip) _statClientPosFlips++;
                if (anyVelFlip) _statClientVelFlips++;
            }

            if (flipsInBatch > 0)
            {
                _statClientFlipsCancelled += flipsInBatch;
                if (wasEarly || elapsedSteps == 0) _statClientEarlyApplied += flipsInBatch;
                else _statClientDelayedApplied += flipsInBatch;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryComputeAxisFlip(ushort cPacked, int shift, int hostLsb, out int stepDelta)
        {
            int nib = (cPacked >> shift) & 0x0F;
            if ((nib & 1) == 0)
            {
                stepDelta = 0;
                return false;
            }
            int clientLsb = (nib >> 1) & 1;
            if (clientLsb == hostLsb)
            {
                stepDelta = 0;
                return false;
            }
            bool clientRoundedUp = ((nib >> 2) & 1) != 0;
            stepDelta = clientRoundedUp ? -1 : +1;
            return true;
        }

        private static void MaybeLogHostStats()
        {
            double now = DXHelper_Environment.Ticks;
            if (_lastStatsLogMs >= 0 && now >= _lastStatsLogMs && (now - _lastStatsLogMs) < LogSummaryIntervalMs)
                return;
            _lastStatsLogMs = now;
            if (ModLogger.IsVerbose && _statHostPacketsSent > 0)
            {
                double kbPerSec = (_statHostBytesSent / 1024.0) / (LogSummaryIntervalMs / 1000.0);
                ModLogger.Info($"[ZombieMidpoint] Host 30s summary: pkts={_statHostPacketsSent}, hits={_statHostHitsSent}, avg={kbPerSec:F1}KB/s");
            }
            _statHostPacketsSent = 0;
            _statHostHitsSent = 0;
            _statHostBytesSent = 0;
        }

        private static void MaybeLogClientStats()
        {
            double now = DXHelper_Environment.Ticks;
            if (_lastStatsLogMs >= 0 && now >= _lastStatsLogMs && (now - _lastStatsLogMs) < LogSummaryIntervalMs)
                return;
            _lastStatsLogMs = now;
            if (_statClientFlipsCancelled > 0 || _statClientCollidedPreAligned > 0 || (ModLogger.IsVerbose && _statClientStaleDropped > 0))
            {
                ModLogger.Info(
                    $"[ZombieMidpoint] Client 30s summary: cancelled={_statClientFlipsCancelled} " +
                    $"(pos={_statClientPosFlips}, vel={_statClientVelFlips}, exact={_statClientEarlyApplied}, delayed={_statClientDelayedApplied}, colPre={_statClientCollidedPreAligned}, stale={_statClientStaleDropped})");
            }
            _statClientFlipsCancelled = 0;
            _statClientPosFlips = 0;
            _statClientVelFlips = 0;
            _statClientEarlyApplied = 0;
            _statClientDelayedApplied = 0;
            _statClientStaleDropped = 0;
            _statClientCollidedPreAligned = 0;
        }
    }
}
