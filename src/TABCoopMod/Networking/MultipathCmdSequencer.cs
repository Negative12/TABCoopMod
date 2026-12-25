using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using TABCoopMod.Core;

namespace TABCoopMod.Networking
{
    /// <summary>
    /// Provides zero-head-of-line-stall multipath redundant delivery for small ReliableCommand packets
    /// with strict per-peer FIFO in-order reassembly, O(1) duplicate suppression, and a compact
    /// tail replay window for lossless recovery when a TCP/Virtual-LAN stream faults mid-write.
    /// </summary>
    internal sealed class MultipathCmdSequencer
    {
        private const int ReplayRingCapacity = 64;
        private const int MaxOutOfOrderWindow = 256;
        private const double OutOfOrderGapTimeoutMs = 3500.0;
        private const double TelemetryIntervalMs = 30000.0;

        public struct ReplayEnvelope
        {
            public uint Seq;
            public byte[] EnvelopePayload;
        }

        private sealed class BufferedRxCmd
        {
            public PacketType InnerType;
            public byte[] InnerPayload;
            public long BufferedTs;
            public byte PathTag;
        }

        private sealed class PeerTxState
        {
            public byte Generation = 1;
            public uint NextSeq = 1;
            public readonly Queue<ReplayEnvelope> RecentSent = new Queue<ReplayEnvelope>(ReplayRingCapacity);
        }

        private sealed class PeerRxState
        {
            public byte Generation;
            public uint ExpectedSeq = 1;
            public long GapStartedTs;
            public readonly SortedDictionary<uint, BufferedRxCmd> OutOfOrder = new SortedDictionary<uint, BufferedRxCmd>();
        }

        private readonly string _ownerTag;
        private readonly object _txLock = new object();
        private readonly Dictionary<byte, PeerTxState> _txPeers = new Dictionary<byte, PeerTxState>();
        private readonly Dictionary<byte, PeerRxState> _rxPeers = new Dictionary<byte, PeerRxState>();

        private long _primaryFirstCount;
        private long _secondaryFirstCount;
        private long _duplicateDropCount;
        private long _reorderedDeliverCount;
        private long _failoverReplaySentCount;
        private long _gapAdvanceCount;
        private long _lastTelemetryTs;

        public MultipathCmdSequencer(string ownerTag)
        {
            _ownerTag = ownerTag ?? "Transport";
            _lastTelemetryTs = Stopwatch.GetTimestamp();
        }

        /// <summary>
        /// Only gameplay/session ReliableCommand packets use MultipathCmdEnvelope.
        /// Low-level transport handshake, candidate exchange, cutover barriers, and probes stay raw.
        /// </summary>
        public static bool IsEligible(SendChannel channel, PacketType type)
        {
            if (channel != SendChannel.ReliableCommand)
                return false;

            switch (type)
            {
                case PacketType.HandshakeRequest:
                case PacketType.HandshakeAccept:
                case PacketType.LobbyProbe:
                case PacketType.LobbyProbeAck:
                case PacketType.JoinRejected:
                case PacketType.PeerDisconnectNotice:
                case PacketType.DirectEndpointExchange:
                case PacketType.DirectCutoverSync:
                case PacketType.DirectFallbackBatch:
                case PacketType.BandwidthProbeChunk:
                case PacketType.BandwidthProbeAck:
                case PacketType.LanTcpEndpointExchange:
                case PacketType.LanTcpCutoverSync:
                case PacketType.MultipathCmdEnvelope:
                case PacketType.PathProbePing:
                case PacketType.PathProbePong:
                    return false;
                default:
                    return true;
            }
        }

        public byte[] WrapOutbound(byte targetPeerId, PacketType innerType, byte[] innerPayload, out uint assignedSeq)
        {
            int plen = innerPayload?.Length ?? 0;
            byte[] envelope = new byte[6 + plen];

            lock (_txLock)
            {
                if (!_txPeers.TryGetValue(targetPeerId, out var tx))
                {
                    tx = new PeerTxState();
                    _txPeers[targetPeerId] = tx;
                }

                byte gen = tx.Generation;
                uint seq = tx.NextSeq++;
                if (tx.NextSeq == 0) tx.NextSeq = 1;
                assignedSeq = seq;

                envelope[0] = gen;
                envelope[1] = (byte)(seq & 0xFF);
                envelope[2] = (byte)((seq >> 8) & 0xFF);
                envelope[3] = (byte)((seq >> 16) & 0xFF);
                envelope[4] = (byte)((seq >> 24) & 0xFF);
                envelope[5] = (byte)innerType;
                if (plen > 0)
                    Buffer.BlockCopy(innerPayload, 0, envelope, 6, plen);

                while (tx.RecentSent.Count >= ReplayRingCapacity)
                    tx.RecentSent.Dequeue();
                tx.RecentSent.Enqueue(new ReplayEnvelope
                {
                    Seq = seq,
                    EnvelopePayload = envelope
                });
            }

            return envelope;
        }

        public List<byte[]> GetRecentEnvelopesForFailover(byte targetPeerId, int maxCount = 0)
        {
            lock (_txLock)
            {
                if (!_txPeers.TryGetValue(targetPeerId, out var tx) || tx.RecentSent.Count == 0)
                    return null;

                int skip = maxCount > 0 && tx.RecentSent.Count > maxCount
                    ? tx.RecentSent.Count - maxCount
                    : 0;
                var copy = new List<byte[]>(tx.RecentSent.Count - skip);
                int idx = 0;
                foreach (var item in tx.RecentSent)
                {
                    if (idx++ < skip) continue;
                    if (item.EnvelopePayload != null)
                        copy.Add(item.EnvelopePayload);
                }
                _failoverReplaySentCount += copy.Count;
                return copy;
            }
        }

        public void ResetPeer(byte peerId, bool bumpTxGeneration)
        {
            lock (_txLock)
            {
                if (bumpTxGeneration)
                {
                    if (!_txPeers.TryGetValue(peerId, out var tx))
                    {
                        tx = new PeerTxState();
                        _txPeers[peerId] = tx;
                    }
                    tx.Generation++;
                    if (tx.Generation == 0) tx.Generation = 1;
                    tx.NextSeq = 1;
                    tx.RecentSent.Clear();
                }
                else
                {
                    _txPeers.Remove(peerId);
                }
            }
            _rxPeers.Remove(peerId);
        }

        public void ClearAll()
        {
            lock (_txLock)
            {
                _txPeers.Clear();
            }
            _rxPeers.Clear();
        }

        /// <summary>
        /// Processes an incoming MultipathCmdEnvelope on the main poll thread.
        /// pathTag: 0 = Primary (e.g. LanTcp / TCP), 1 = Secondary DirectUDP, 2 = Secondary SteamP2P.
        /// Guarantees strict in-order, exactly-once delivery of inner ReliableCommand packets.
        /// </summary>
        public void ReceiveEnvelope(
            byte senderId,
            byte pathTag,
            BinaryReader reader,
            Action<byte, PacketType, BinaryReader> deliverCallback)
        {
            long rem = reader.BaseStream.Length - reader.BaseStream.Position;
            if (rem < 6 || senderId == 0) return;

            byte gen = reader.ReadByte();
            uint seq = reader.ReadUInt32();
            var innerType = (PacketType)reader.ReadByte();
            int innerLen = (int)(reader.BaseStream.Length - reader.BaseStream.Position);
            byte[] innerPayload = innerLen > 0 ? reader.ReadBytes(innerLen) : Array.Empty<byte>();

            long nowTs = Stopwatch.GetTimestamp();
            if (!_rxPeers.TryGetValue(senderId, out var rx))
            {
                rx = new PeerRxState
                {
                    Generation = gen,
                    ExpectedSeq = 1
                };
                _rxPeers[senderId] = rx;
            }
            else if (rx.Generation != gen)
            {
                // Sender restarted / re-handshaked with a fresh generation; resync cleanly.
                rx.Generation = gen;
                rx.ExpectedSeq = 1;
                rx.GapStartedTs = 0;
                rx.OutOfOrder.Clear();
            }

            if (seq < rx.ExpectedSeq)
            {
                _duplicateDropCount++;
                MaybeLogTelemetry(nowTs);
                return;
            }

            if (seq == rx.ExpectedSeq)
            {
                if (pathTag == 0) _primaryFirstCount++;
                else _secondaryFirstCount++;

                DeliverInner(senderId, innerType, innerPayload, deliverCallback);
                rx.ExpectedSeq++;

                while (rx.OutOfOrder.TryGetValue(rx.ExpectedSeq, out var nextCmd))
                {
                    rx.OutOfOrder.Remove(rx.ExpectedSeq);
                    _reorderedDeliverCount++;
                    DeliverInner(senderId, nextCmd.InnerType, nextCmd.InnerPayload, deliverCallback);
                    rx.ExpectedSeq++;
                }

                rx.GapStartedTs = rx.OutOfOrder.Count > 0 ? nowTs : 0;
                MaybeLogTelemetry(nowTs);
                return;
            }

            // Out-of-order arrival (a fast backup path beat a stalled primary path on packet N+1 while packet N
            // is still in flight, or vice versa). Hold briefly to preserve strict ReliableCommand FIFO ordering.
            uint ahead = seq - rx.ExpectedSeq;
            if (ahead > MaxOutOfOrderWindow)
            {
                // Pathological jump (e.g. peer missed reset): flush buffered in order and resync to seq.
                FlushBufferedUpTo(senderId, rx, seq, deliverCallback);
                DeliverInner(senderId, innerType, innerPayload, deliverCallback);
                rx.ExpectedSeq = seq + 1;
                rx.GapStartedTs = rx.OutOfOrder.Count > 0 ? nowTs : 0;
                _gapAdvanceCount++;
                MaybeLogTelemetry(nowTs);
                return;
            }

            if (rx.OutOfOrder.ContainsKey(seq))
            {
                _duplicateDropCount++;
                MaybeLogTelemetry(nowTs);
                return;
            }

            if (rx.OutOfOrder.Count == 0)
                rx.GapStartedTs = nowTs;

            rx.OutOfOrder[seq] = new BufferedRxCmd
            {
                InnerType = innerType,
                InnerPayload = innerPayload,
                BufferedTs = nowTs,
                PathTag = pathTag
            };
            MaybeLogTelemetry(nowTs);
        }

        public void PollGapTimeouts(Action<byte, PacketType, BinaryReader> deliverCallback)
        {
            if (_rxPeers.Count == 0) return;
            long nowTs = Stopwatch.GetTimestamp();
            double swToMs = 1000.0 / Stopwatch.Frequency;
            double limitMs = OutOfOrderGapTimeoutMs * Testing.TestHarnessConfig.TimeoutScale;

            foreach (var kv in _rxPeers)
            {
                byte senderId = kv.Key;
                var rx = kv.Value;
                if (rx.OutOfOrder.Count == 0 || rx.GapStartedTs <= 0)
                    continue;

                double waitedMs = (nowTs - rx.GapStartedTs) * swToMs;
                if (waitedMs < limitMs)
                    continue;

                // Safety valve: never block forever if a packet was lost across every transport simultaneously.
                // Session-layer TurnInputGapRequest still recovers any skipped lockstep turn.
                uint lowestBuffered = 0;
                foreach (var k in rx.OutOfOrder.Keys)
                {
                    lowestBuffered = k;
                    break;
                }
                if (lowestBuffered > rx.ExpectedSeq)
                {
                    ModLogger.Warn($"[MultipathCmd:{_ownerTag}] Gap timeout ({waitedMs:F0}ms) waiting for seq={rx.ExpectedSeq} from P{senderId}; advancing to seq={lowestBuffered}.");
                    rx.ExpectedSeq = lowestBuffered;
                    _gapAdvanceCount++;
                }

                while (rx.OutOfOrder.TryGetValue(rx.ExpectedSeq, out var nextCmd))
                {
                    rx.OutOfOrder.Remove(rx.ExpectedSeq);
                    _reorderedDeliverCount++;
                    DeliverInner(senderId, nextCmd.InnerType, nextCmd.InnerPayload, deliverCallback);
                    rx.ExpectedSeq++;
                }
                rx.GapStartedTs = rx.OutOfOrder.Count > 0 ? nowTs : 0;
            }

            MaybeLogTelemetry(nowTs);
        }

        private static void FlushBufferedUpTo(
            byte senderId,
            PeerRxState rx,
            uint targetSeq,
            Action<byte, PacketType, BinaryReader> deliverCallback)
        {
            var keys = new List<uint>();
            foreach (var k in rx.OutOfOrder.Keys)
            {
                if (k < targetSeq) keys.Add(k);
                else break;
            }
            for (int i = 0; i < keys.Count; i++)
            {
                uint k = keys[i];
                var item = rx.OutOfOrder[k];
                rx.OutOfOrder.Remove(k);
                DeliverInner(senderId, item.InnerType, item.InnerPayload, deliverCallback);
            }
        }

        private static void DeliverInner(
            byte senderId,
            PacketType innerType,
            byte[] innerPayload,
            Action<byte, PacketType, BinaryReader> deliverCallback)
        {
            using (var ms = new MemoryStream(innerPayload ?? Array.Empty<byte>(), false))
            using (var innerReader = new BinaryReader(ms))
            {
                deliverCallback?.Invoke(senderId, innerType, innerReader);
            }
        }

        private void MaybeLogTelemetry(long nowTs)
        {
            double elapsedMs = (nowTs - _lastTelemetryTs) * 1000.0 / Stopwatch.Frequency;
            if (elapsedMs < TelemetryIntervalMs) return;
            _lastTelemetryTs = nowTs;

            if (_secondaryFirstCount > 0 || _reorderedDeliverCount > 0 || _failoverReplaySentCount > 0 || _gapAdvanceCount > 0)
            {
                ModLogger.Info(
                    $"[MultipathCmd:{_ownerTag}] 30s stats: primaryFirst={_primaryFirstCount}, secondaryRescued={_secondaryFirstCount}, " +
                    $"dupsDropped={_duplicateDropCount}, reordered={_reorderedDeliverCount}, failoverReplays={_failoverReplaySentCount}, gapAdv={_gapAdvanceCount}");
                _primaryFirstCount = 0;
                _secondaryFirstCount = 0;
                _duplicateDropCount = 0;
                _reorderedDeliverCount = 0;
                _failoverReplaySentCount = 0;
                _gapAdvanceCount = 0;
            }
        }
    }
}
