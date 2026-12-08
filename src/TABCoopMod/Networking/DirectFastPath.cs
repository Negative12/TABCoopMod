using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using TABCoopMod.Core;

namespace TABCoopMod.Networking
{
    public enum DirectCandidateKind : byte
    {
        LanIPv4 = 1,
        VirtualLan = 2,
        PublicIPv6 = 3,
        PublicIPv4 = 4,
        UpnpIPv4 = 5,
        StunIPv4 = 6,
        PublicRelayUdp = 7
    }

    public sealed class DirectEndpointCandidate
    {
        public DirectCandidateKind Kind;
        public IPAddress Address;
        public int Port;

        public override string ToString() => $"{Kind}:{Address}:{Port}";
    }

    /// <summary>
    /// Dual-stack (IPv4/IPv6) UDP Fast-Path upgrade layer orchestrated over Steam P2P signaling.
    /// Supports LAN, Virtual LAN (Tailscale/ZeroTier/Radmin/Pugongying), Public IPv6, UPnP IGD,
    /// and STUN Cone-NAT simultaneous open hole-punching with independent ReliableCommand (ch 2),
    /// ReliableBulk (ch 0), and UnreliableSequenced (ch 1) channels + lossless Steam fallback.
    /// </summary>
    public sealed class DirectFastPathManager : IDisposable
    {
        private static readonly byte[] Magic = { 0x54, 0x42, 0x44, 0x50 }; // 'TBDP'
        private static readonly byte[] StunMagicCookie = { 0x21, 0x12, 0xA4, 0x42 };

        private const byte KindBulk = 0x00;
        private const byte KindUnreliable = 0x01;
        private const byte KindCommand = 0x02;
        private const byte KindAckOnly = 0x10;
        private const byte KindBwProbeBurst = 0xFC;
        private const byte KindBwProbeReport = 0xFD;
        private const byte KindProbePing = 0xFE;
        private const byte KindProbePong = 0xFF;

        private const byte FlagMsgStart = 0x01;
        private const byte FlagMsgEnd = 0x02;

        private const int ChunkPayloadBytes = 1080;
        private const int CommandWindowChunks = 48;
        private const int BulkWindowChunks = 48;
        private const int BulkBurstChunksPerPump = 16;
        private const int BwProbePacketCount = 24;
        private const int BwProbePacketBytes = 1100;
        private const double BwProbeInitialDelayMs = 800.0;
        private const double BwProbeRetryUnmeasuredMs = 8000.0;
        private const double BwProbeRefreshIntervalMs = 90000.0;
        private const double BwProbeMinGapPerPeerMs = 400.0;
        private const double KeepaliveHeartbeatMs = 1000.0;
        private const double DiscoveryProbeIntervalMs = 120.0;
        private static double DirectTimeoutMs => 5500.0 * Testing.TestHarnessConfig.TimeoutScale;
        private static double DirectCmdStallFallbackMs => 1500.0 * Testing.TestHarnessConfig.TimeoutScale;
        private static double DirectBulkStallFallbackMs => 6000.0 * Testing.TestHarnessConfig.TimeoutScale;
        private const int SIO_UDP_CONNRESET = -1744830452;

        private static readonly string[] StunHosts =
        {
            "stun.qq.com:3478",
            "stun.miwifi.com:3478",
            "stun.cloudflare.com:3478"
        };

        private sealed class OutChunk
        {
            public uint Seq;
            public uint MsgId;
            public byte Flags;
            public byte PktType;
            public byte[] Data;
            public long LastSentTs;
            public int Retransmits;
            public bool FastRetransmitted;
        }

        private sealed class UnackedMessage
        {
            public uint MsgId;
            public uint EndSeq;
            public SendChannel Channel;
            public PacketType PktType;
            public byte[] Payload;
        }

        private sealed class ChannelTxState
        {
            public uint NextSeq = 1;
            public uint NextMsgId = 1;
            public uint AckBase;
            public long LastAckAdvanceTs;
            public int HeadSackAheadCount;
            public readonly Dictionary<uint, OutChunk> InFlight = new Dictionary<uint, OutChunk>();
            public readonly Queue<OutChunk> PendingChunks = new Queue<OutChunk>();
            public readonly Queue<UnackedMessage> UnackedMessages = new Queue<UnackedMessage>();
        }

        private sealed class RxChunk
        {
            public byte Flags;
            public uint MsgId;
            public byte PktType;
            public byte[] Data;
        }

        private sealed class ChannelRxState
        {
            public uint ExpectedSeq = 1;
            public ulong SackMask;
            public bool AckDirty;
            public readonly SortedDictionary<uint, RxChunk> Buffered = new SortedDictionary<uint, RxChunk>();
            public readonly MemoryStream AssemblingMsg = new MemoryStream(4096);
            public byte AssemblingPktType;
            public uint AssemblingMsgId;
            public bool IsAssembling;
            public uint LastDeliveredMsgId;
            public readonly HashSet<uint> DeliveredFallbackIds = new HashSet<uint>();
        }

        private sealed class CandidateProbeState
        {
            public DirectEndpointCandidate Candidate;
            public IPEndPoint SocketTarget;
            public long LastPingSentTs;
            public long LastPongRecvTs;
            public double SmoothedRttMs = -1.0;
            public int PongCount;
            public int ProbeSeq;
            public uint MeasuredBulkKbps;
            public long LastBwProbeSentTs;
            public long LastBwProbeRecvTs;
            public ushort LastBwProbeId;
        }

        private sealed class PeerDirectState
        {
            public byte PlayerId;
            public readonly object Sync = new object();
            public readonly List<CandidateProbeState> Candidates = new List<CandidateProbeState>();
            public CandidateProbeState ActiveCandidate;
            public CandidateProbeState BulkCandidate;
            public IPEndPoint LastBulkRecvEp;
            public long LastAnyPacketRecvTs;
            public long LastDataProgressTs;
            public long ActivatedTs;
            public long FallbackCooldownUntilTs;
            public int ConsecutiveDataStalls;
            public bool CircuitBroken;
            public bool VerifiedBidirectional;
            public bool TxEnabled;
            public bool CutoverSignaled;
            public bool CutoverAckedByPeer;
            public uint NextUnrelSeq = 1;
            public uint LastRecvUnrelSeq;
            public ushort NextBwProbeId = 1;
            public long LastPeerBwProbeSentTs;

            // Receiver-side micro-burst dispersion state
            public ushort RxBurstId;
            public DirectCandidateKind RxBurstKind;
            public IPEndPoint RxBurstRemoteEp;
            public int RxBurstTotalPkts;
            public int RxBurstRecvCount;
            public int RxBurstBytesAfterFirst;
            public long RxBurstFirstRecvTs;
            public long RxBurstLastRecvTs;
            public long RxBurstSenderStartTs;
            public bool RxBurstReported;

            // Passive live bulk throughput sampling
            public uint BulkSampleStartAckBase;
            public long BulkSampleStartTs;

            public readonly ChannelTxState BulkTx = new ChannelTxState();
            public readonly ChannelTxState CmdTx = new ChannelTxState();
            public readonly ChannelRxState BulkRx = new ChannelRxState();
            public readonly ChannelRxState CmdRx = new ChannelRxState();
        }

        public struct DirectIncomingPacket
        {
            public byte SenderId;
            public PacketType Type;
            public byte[] Payload;
        }

        public struct FallbackMessage
        {
            public uint MsgId;
            public SendChannel Channel;
            public PacketType Type;
            public byte[] Payload;
        }

        private readonly bool _isHost;
        private readonly object _stateLock = new object();
        private readonly Dictionary<byte, PeerDirectState> _peers = new Dictionary<byte, PeerDirectState>();
        private readonly List<DirectEndpointCandidate> _localCandidates = new List<DirectEndpointCandidate>();
        private readonly ConcurrentQueue<DirectIncomingPacket> _incomingQueue = new ConcurrentQueue<DirectIncomingPacket>();
        private readonly Dictionary<long, byte[]> _stunTransactions = new Dictionary<long, byte[]>();

        private byte _localPlayerId = 1;
        private ulong _sessionToken;
        private Socket _udpSocket;
        private bool _isDualMode;
        private int _localUdpPort;
        private readonly int _preferredLocalUdpPort;
        private volatile bool _disposed;
        private volatile bool _discoveryCompleted;
        private Thread _recvThread;
        private Thread _pumpThread;
        private readonly AutoResetEvent _pumpWake = new AutoResetEvent(false);

        private string _upnpControlUrl;
        private string _upnpServiceType;
        private int _upnpMappedPort;

        public Action<IReadOnlyList<DirectEndpointCandidate>, ulong> LocalCandidatesUpdated;
        public Action<byte, bool> PeerDirectCutoverNeeded;
        public Action<byte, List<FallbackMessage>> PeerFallbackTriggered;
        public Func<byte, bool> ShouldHoldCutoverForHigherPriorityPath;
        public Func<byte, bool> ShouldAvoidVirtualLanForPrimary;

        private int _stunRefreshInFlight;
        private IPEndPoint[] _cachedStunEndpoints;
        private readonly int _testLossPermille;
        private long _testSendSeq;

        public ulong SessionToken => _sessionToken;
        public int LocalUdpPort => _localUdpPort;

        public DirectFastPathManager(bool isHost, int preferredLocalUdpPort = 0)
        {
            _isHost = isHost;
            if (preferredLocalUdpPort > 0 && preferredLocalUdpPort <= 65535)
            {
                _preferredLocalUdpPort = preferredLocalUdpPort;
            }
            else
            {
                string envUdpPort = Environment.GetEnvironmentVariable("TABCOOP_LAN_UDP_PORT");
                if (int.TryParse(envUdpPort, out int parsedUdpPort) && parsedUdpPort > 0 && parsedUdpPort <= 65535)
                    _preferredLocalUdpPort = parsedUdpPort;
            }
            string lossEnv = Environment.GetEnvironmentVariable("TABCOOP_TEST_DIRECT_LOSS");
            if (!string.IsNullOrEmpty(lossEnv)
                && double.TryParse(lossEnv, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double lossFrac)
                && lossFrac > 0.0)
            {
                _testLossPermille = Math.Max(1, Math.Min(500, (int)Math.Round(lossFrac * 1000.0)));
            }
            if (isHost)
            {
                var rng = new byte[8];
                using (var crng = System.Security.Cryptography.RandomNumberGenerator.Create())
                    crng.GetBytes(rng);
                _sessionToken = BitConverter.ToUInt64(rng, 0);
                if (_sessionToken == 0) _sessionToken = 0x544142434F4F5031UL;
            }

            StartSocketAndWorkers();
        }

        public void SetLocalPlayerId(byte localPlayerId)
        {
            _localPlayerId = localPlayerId;
        }

        public List<DirectEndpointCandidate> GetLocalCandidatesSnapshot()
        {
            lock (_stateLock)
                return new List<DirectEndpointCandidate>(_localCandidates);
        }

        public bool IsPeerDirectActive(byte playerId)
        {
            lock (_stateLock)
            {
                return _peers.TryGetValue(playerId, out var p) && p.TxEnabled && p.ActiveCandidate != null;
            }
        }

        public bool TryGetPeerSummary(byte playerId, out string summary, out double rttMs, out bool isDirect)
        {
            lock (_stateLock)
            {
                if (_peers.TryGetValue(playerId, out var p) && p.TxEnabled && p.ActiveCandidate != null)
                {
                    var c = p.ActiveCandidate.Candidate;
                    summary = $"Direct {c.Kind}";
                    rttMs = p.ActiveCandidate.SmoothedRttMs > 0 ? p.ActiveCandidate.SmoothedRttMs : 0.0;
                    isDirect = true;
                    return true;
                }
            }
            summary = null;
            rttMs = -1.0;
            isDirect = false;
            return false;
        }

        public bool TryGetPeerHealthInfo(byte playerId, out DirectCandidateKind activeKind, out double rttMs, out int cmdInFlight, out int consecutiveStalls)
        {
            activeKind = DirectCandidateKind.LanIPv4;
            rttMs = -1.0;
            cmdInFlight = 0;
            consecutiveStalls = 0;
            PeerDirectState peer;
            lock (_stateLock)
            {
                if (!_peers.TryGetValue(playerId, out peer))
                    return false;
            }
            lock (peer.Sync)
            {
                if (!peer.TxEnabled || peer.ActiveCandidate == null)
                    return false;
                activeKind = peer.ActiveCandidate.Candidate.Kind;
                rttMs = peer.ActiveCandidate.SmoothedRttMs;
                cmdInFlight = peer.CmdTx.InFlight.Count + peer.CmdTx.PendingChunks.Count;
                consecutiveStalls = peer.ConsecutiveDataStalls;
                return true;
            }
        }

        /// <summary>
        /// Sends a best-effort redundant ReliableCommand packet over DirectFastPath only if an active,
        /// uncongested candidate is ready and (when requireNonVirtualLan is true) does not share a VirtualLan NIC.
        /// </summary>
        public bool TrySendSecondaryCommandIfHealthy(
            byte targetPlayerId,
            PacketType type,
            byte[] payload,
            bool requireNonVirtualLan,
            int maxCmdInFlight = 10)
        {
            if (_disposed || _udpSocket == null || _sessionToken == 0) return false;
            PeerDirectState peer;
            lock (_stateLock)
            {
                if (!_peers.TryGetValue(targetPlayerId, out peer))
                    return false;
            }
            lock (peer.Sync)
            {
                if (!peer.TxEnabled || peer.ActiveCandidate == null || peer.CircuitBroken)
                    return false;
                if (requireNonVirtualLan && peer.ActiveCandidate.Candidate.Kind == DirectCandidateKind.VirtualLan)
                    return false;
                if (peer.CmdTx.InFlight.Count + peer.CmdTx.PendingChunks.Count > maxCmdInFlight)
                    return false;
            }
            return TrySendPacket(targetPlayerId, SendChannel.ReliableCommand, type, payload);
        }

        public bool TryGetActiveSummary(out string summary, out double rttMs, out bool isDirect)
        {
            lock (_stateLock)
            {
                foreach (var kv in _peers)
                {
                    var p = kv.Value;
                    if (p.TxEnabled && p.ActiveCandidate != null)
                    {
                        var c = p.ActiveCandidate.Candidate;
                        summary = $"Direct {c.Kind}";
                        rttMs = p.ActiveCandidate.SmoothedRttMs > 0 ? p.ActiveCandidate.SmoothedRttMs : 0.0;
                        isDirect = true;
                        return true;
                    }
                }
            }
            summary = null;
            rttMs = 0.0;
            isDirect = false;
            return false;
        }

        public bool TryGetPeerBulkRouteInfo(byte playerId, out string bulkSummary, out uint bulkKbps, out bool isDirectActive)
        {
            bulkSummary = null;
            bulkKbps = 0;
            isDirectActive = false;
            lock (_stateLock)
            {
                if (!_peers.TryGetValue(playerId, out var peer)) return false;
                lock (peer.Sync)
                {
                    if (!peer.TxEnabled) return false;
                    var cand = peer.BulkCandidate ?? peer.ActiveCandidate;
                    if (cand == null) return false;
                    isDirectActive = true;
                    bulkSummary = $"Direct {cand.Candidate.Kind}";
                    bulkKbps = cand.MeasuredBulkKbps;
                    return true;
                }
            }
        }

        public bool TryGetPeerBulkPendingBytes(byte playerId, out long pendingBytes)
        {
            pendingBytes = 0;
            lock (_stateLock)
            {
                if (!_peers.TryGetValue(playerId, out var peer)) return false;
                lock (peer.Sync)
                {
                    if (!peer.TxEnabled) return false;
                    pendingBytes = (long)(peer.BulkTx.InFlight.Count + peer.BulkTx.PendingChunks.Count) * ChunkPayloadBytes;
                    return true;
                }
            }
        }

        public string GetDebugStatsLine()
        {
            lock (_stateLock)
            {
                if (_peers.Count == 0) return $"DirectUDP(port={_localUdpPort}, peers=0)";
                var sb = new StringBuilder();
                sb.Append($"DirectUDP(port={_localUdpPort}, cands={_localCandidates.Count}");
                foreach (var kv in _peers)
                {
                    var p = kv.Value;
                    string active = p.ActiveCandidate != null ? $"{p.ActiveCandidate.Candidate.Kind}:{p.ActiveCandidate.SmoothedRttMs:F1}ms" : "none";
                    var bc = p.BulkCandidate ?? p.ActiveCandidate;
                    string bulkInfo = bc != null ? $"{bc.Candidate.Kind}:{bc.MeasuredBulkKbps}KB/s" : "none";
                    sb.Append($", P{kv.Key}[tx={p.TxEnabled}, verified={p.VerifiedBidirectional}, cmd={active}, bulk={bulkInfo}, cmdFly={p.CmdTx.InFlight.Count}, bulkFly={p.BulkTx.InFlight.Count}]");
                }
                sb.Append(')');
                return sb.ToString();
            }
        }

        public bool WasMessageDeliveredViaDirect(byte senderId, SendChannel channel, uint msgId)
        {
            if (msgId == 0) return false;
            lock (_stateLock)
            {
                if (!_peers.TryGetValue(senderId, out var peer)) return false;
                var rx = channel == SendChannel.ReliableCommand ? peer.CmdRx : peer.BulkRx;
                lock (peer.Sync)
                {
                    if (msgId <= rx.LastDeliveredMsgId) return true;
                    return !rx.DeliveredFallbackIds.Add(msgId);
                }
            }
        }

        public void SetRemotePeerCandidates(byte peerPlayerId, ulong sessionToken, IList<DirectEndpointCandidate> candidates)
        {
            if (_disposed || peerPlayerId == 0 || candidates == null) return;

            if (!_isHost && sessionToken != 0 && _sessionToken == 0)
                _sessionToken = sessionToken;
            else if (_isHost && sessionToken != 0 && sessionToken != _sessionToken)
                return;

            lock (_stateLock)
            {
                if (!_peers.TryGetValue(peerPlayerId, out var peer))
                {
                    peer = new PeerDirectState { PlayerId = peerPlayerId };
                    _peers[peerPlayerId] = peer;
                }

                lock (peer.Sync)
                {
                    foreach (var cand in candidates)
                    {
                        if (cand?.Address == null || cand.Port <= 0 || cand.Port > 65535) continue;
                        if (cand.Address.AddressFamily == AddressFamily.InterNetworkV6 && !_isDualMode) continue;

                        bool exists = false;
                        for (int i = 0; i < peer.Candidates.Count; i++)
                        {
                            var ex = peer.Candidates[i].Candidate;
                            if (ex.Port == cand.Port && ex.Address.Equals(cand.Address))
                            {
                                if (GetPriorityScore(cand.Kind) < GetPriorityScore(ex.Kind))
                                    ex.Kind = cand.Kind;
                                exists = true;
                                break;
                            }
                        }

                        if (!exists)
                        {
                            peer.Candidates.Add(new CandidateProbeState
                            {
                                Candidate = cand,
                                SocketTarget = ToSocketEndPoint(cand.Address, cand.Port)
                            });
                        }
                    }
                    ModLogger.Info($"[DirectFastPath] Registered {peer.Candidates.Count} candidate(s) for P{peerPlayerId}: {string.Join(", ", candidates)}");
                }
            }

            _pumpWake.Set();
        }

        public void EnableDirectTxAfterBarrier(byte peerPlayerId, bool peerSide)
        {
            lock (_stateLock)
            {
                if (_peers.TryGetValue(peerPlayerId, out var peer))
                {
                    lock (peer.Sync)
                    {
                        if (peerSide)
                            peer.CutoverAckedByPeer = true;
                        if (peer.ActiveCandidate != null && peer.VerifiedBidirectional)
                        {
                            if (!peer.TxEnabled)
                            {
                                long nowTs = Stopwatch.GetTimestamp();
                                peer.TxEnabled = true;
                                peer.ActivatedTs = nowTs;
                                peer.LastAnyPacketRecvTs = nowTs;
                                peer.LastDataProgressTs = nowTs;
                                peer.CmdTx.LastAckAdvanceTs = nowTs;
                                peer.BulkTx.LastAckAdvanceTs = nowTs;
                                ModLogger.Info($"[DirectFastPath] Direct Fast-Path ACTIVATED for P{peerPlayerId} via {peer.ActiveCandidate.Candidate} (RTT={peer.ActiveCandidate.SmoothedRttMs:F1}ms)!");
                            }
                        }
                    }
                }
            }
            _pumpWake.Set();
        }

        public void GetTxNextSeqs(byte peerPlayerId, out uint cmdNextSeq, out uint bulkNextSeq)
        {
            cmdNextSeq = 1;
            bulkNextSeq = 1;
            PeerDirectState peer;
            lock (_stateLock)
            {
                if (!_peers.TryGetValue(peerPlayerId, out peer)) return;
            }
            lock (peer.Sync)
            {
                cmdNextSeq = peer.CmdTx.NextSeq;
                bulkNextSeq = peer.BulkTx.NextSeq;
            }
        }

        public void SyncRxExpectedSeq(byte peerPlayerId, uint cmdExpectedSeq, uint bulkExpectedSeq)
        {
            PeerDirectState peer;
            lock (_stateLock)
            {
                if (!_peers.TryGetValue(peerPlayerId, out peer)) return;
            }
            lock (peer.Sync)
            {
                AdvanceRxExpectedSeq(peer.CmdRx, cmdExpectedSeq);
                AdvanceRxExpectedSeq(peer.BulkRx, bulkExpectedSeq);
            }
            _pumpWake.Set();
        }

        private static void AdvanceRxExpectedSeq(ChannelRxState rx, uint targetExpectedSeq)
        {
            if (targetExpectedSeq <= rx.ExpectedSeq) return;
            rx.ExpectedSeq = targetExpectedSeq;
            rx.SackMask = 0;
            rx.AssemblingMsg.SetLength(0);
            rx.IsAssembling = false;
            if (rx.Buffered.Count > 0)
            {
                var stale = new List<uint>();
                foreach (var seq in rx.Buffered.Keys)
                {
                    if (seq < targetExpectedSeq) stale.Add(seq);
                    else break;
                }
                for (int i = 0; i < stale.Count; i++)
                    rx.Buffered.Remove(stale[i]);
            }
            rx.AckDirty = true;
        }

        public bool TrySendPacket(byte targetPlayerId, SendChannel channel, PacketType type, byte[] payload)
        {
            if (_disposed || _udpSocket == null || _sessionToken == 0) return false;
            if (payload == null) payload = Array.Empty<byte>();

            // Unreliable packets > 1150B are left to Steam to avoid UDP fragmentation loss.
            if (channel == SendChannel.UnreliableSequenced && payload.Length > 1150)
                return false;

            PeerDirectState peer;
            lock (_stateLock)
            {
                if (!_peers.TryGetValue(targetPlayerId, out peer)) return false;
            }

            IPEndPoint destEp = null;
            uint unrelSeq = 0;

            lock (peer.Sync)
            {
                if (!peer.TxEnabled || peer.ActiveCandidate == null) return false;

                if (channel == SendChannel.UnreliableSequenced)
                {
                    destEp = peer.ActiveCandidate.SocketTarget;
                    unrelSeq = peer.NextUnrelSeq++;
                }
                else
                {
                    long nowSendTs = Stopwatch.GetTimestamp();
                    if (peer.CmdTx.InFlight.Count == 0 && peer.CmdTx.PendingChunks.Count == 0
                        && peer.BulkTx.InFlight.Count == 0 && peer.BulkTx.PendingChunks.Count == 0)
                    {
                        peer.LastDataProgressTs = nowSendTs;
                    }
                    var tx = channel == SendChannel.ReliableCommand ? peer.CmdTx : peer.BulkTx;
                    if (tx.InFlight.Count == 0 && tx.PendingChunks.Count == 0)
                    {
                        tx.LastAckAdvanceTs = nowSendTs;
                    }
                    uint msgId = tx.NextMsgId++;
                    int len = payload.Length;
                    int numChunks = Math.Max(1, (len + ChunkPayloadBytes - 1) / ChunkPayloadBytes);
                    uint endSeq = tx.NextSeq + (uint)numChunks - 1;

                    for (int i = 0; i < numChunks; i++)
                    {
                        int offset = i * ChunkPayloadBytes;
                        int sliceLen = Math.Min(ChunkPayloadBytes, len - offset);
                        var slice = new byte[sliceLen];
                        if (sliceLen > 0)
                            Buffer.BlockCopy(payload, offset, slice, 0, sliceLen);

                        byte flags = 0;
                        if (i == 0) flags |= FlagMsgStart;
                        if (i == numChunks - 1) flags |= FlagMsgEnd;

                        tx.PendingChunks.Enqueue(new OutChunk
                        {
                            Seq = tx.NextSeq++,
                            MsgId = msgId,
                            Flags = flags,
                            PktType = (byte)type,
                            Data = slice
                        });
                    }

                    tx.UnackedMessages.Enqueue(new UnackedMessage
                    {
                        MsgId = msgId,
                        EndSeq = endSeq,
                        Channel = channel,
                        PktType = type,
                        Payload = payload
                    });
                }
            }

            if (channel == SendChannel.UnreliableSequenced && destEp != null)
            {
                SendUnreliableDatagram(destEp, targetPlayerId, unrelSeq, (byte)type, payload);
                return true;
            }

            _pumpWake.Set();
            return true;
        }

        public bool TryDequeueIncoming(out DirectIncomingPacket packet)
        {
            return _incomingQueue.TryDequeue(out packet);
        }

        public void RemovePeer(byte playerId)
        {
            lock (_stateLock)
            {
                _peers.Remove(playerId);
            }
        }

        /// <summary>
        /// Suspends Direct UDP transmission for a peer once a higher-priority LAN/Virtual-LAN TCP
        /// channel has taken over, draining any residual unacked messages cleanly for fallback if needed.
        /// </summary>
        public List<FallbackMessage> SuspendTxForHigherPriorityPath(byte playerId)
        {
            PeerDirectState peer;
            lock (_stateLock)
            {
                if (!_peers.TryGetValue(playerId, out peer))
                    return null;
            }
            lock (peer.Sync)
            {
                peer.TxEnabled = false;
                peer.CutoverSignaled = false;
                peer.CutoverAckedByPeer = false;
                if (peer.CmdTx.UnackedMessages.Count > 0 || peer.BulkTx.UnackedMessages.Count > 0)
                    return DrainUnackedMessagesForFallback(peer);
                return null;
            }
        }

        private bool TryBindUdpSocket(int port)
        {
            try
            {
                _udpSocket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
                _udpSocket.DualMode = true;
                _udpSocket.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
                _isDualMode = true;
                return true;
            }
            catch
            {
                try { _udpSocket?.Close(); } catch { }
                _udpSocket = null;
            }

            try
            {
                _udpSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                _udpSocket.Bind(new IPEndPoint(IPAddress.Any, port));
                _isDualMode = false;
                return true;
            }
            catch
            {
                try { _udpSocket?.Close(); } catch { }
                _udpSocket = null;
                return false;
            }
        }

        private void StartSocketAndWorkers()
        {
            try
            {
                bool boundPreferred = _preferredLocalUdpPort > 0 && TryBindUdpSocket(_preferredLocalUdpPort);
                if (!boundPreferred)
                {
                    if (_preferredLocalUdpPort > 0)
                        ModLogger.Warn($"[DirectFastPath] Preferred UDP port {_preferredLocalUdpPort} unavailable; falling back to ephemeral port.");
                    if (!TryBindUdpSocket(0))
                        throw new SocketException((int)SocketError.AddressNotAvailable);
                }

                try { _udpSocket.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0 }, null); } catch { }
                try
                {
                    _udpSocket.ReceiveBufferSize = 1 << 20;
                    _udpSocket.SendBufferSize = 1 << 20;
                }
                catch { }

                _localUdpPort = ((IPEndPoint)_udpSocket.LocalEndPoint).Port;

                lock (_stateLock)
                {
                    CollectLocalNetworkCandidates();
                }

                _recvThread = new Thread(RecvLoop) { IsBackground = true, Name = "TABCoop_DirectRecv" };
                _recvThread.Start();

                _pumpThread = new Thread(PumpLoop) { IsBackground = true, Name = "TABCoop_DirectPump" };
                _pumpThread.Start();

                ThreadPool.QueueUserWorkItem(_ => RunExternalNatDiscoveryAsync());

                ModLogger.Info($"[DirectFastPath] Initialized DualMode={_isDualMode} UDP port={_localUdpPort}, localCandidates={_localCandidates.Count}");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[DirectFastPath] Failed to start UDP fast-path socket (Steam fallback stays active): {ex.Message}");
            }
        }

        internal static bool IsProxyTunAdapter(string nameDesc)
        {
            if (string.IsNullOrEmpty(nameDesc)) return false;
            return nameDesc.Contains("clash")
                || nameDesc.Contains("mihomo")
                || nameDesc.Contains("sing-box")
                || nameDesc.Contains("singbox")
                || nameDesc.Contains("v2ray")
                || nameDesc.Contains("nekoray")
                || nameDesc.Contains("nekobox")
                || nameDesc.Contains("xray")
                || nameDesc.Contains("hiddify")
                || nameDesc.Contains("metacubex")
                || nameDesc.Contains("flclash")
                || nameDesc.Contains("clash verge");
        }

        internal static bool IsVirtualLanAdapter(string nameDesc)
        {
            if (string.IsNullOrEmpty(nameDesc)) return false;
            if (nameDesc.Contains("wan miniport") || nameDesc.Contains("pppoe")
                || nameDesc.Contains("isatap") || nameDesc.Contains("teredo") || nameDesc.Contains("6to4"))
            {
                return false;
            }
            return nameDesc.Contains("tailscale")
                || nameDesc.Contains("zerotier")
                || nameDesc.Contains("radmin")
                || nameDesc.Contains("famatech")
                || nameDesc.Contains("hamachi")
                || nameDesc.Contains("logmein")
                || nameDesc.Contains("wireguard")
                || nameDesc.Contains("wintun")
                || nameDesc.Contains("oray")
                || nameDesc.Contains("pugongying")
                || nameDesc.Contains("pgl")
                || nameDesc.Contains("pgy")
                || nameDesc.Contains("easytier")
                || nameDesc.Contains("netbird")
                || nameDesc.Contains("nebula")
                || nameDesc.Contains("n2n")
                || nameDesc.Contains("tap-windows")
                || nameDesc.Contains("tap0901")
                || nameDesc.Contains("wintap")
                || nameDesc.Contains("openvpn")
                || nameDesc.Contains("softether")
                || nameDesc.Contains("vpn")
                || nameDesc.Contains("gamevlan")
                || nameDesc.Contains("netease")
                || nameDesc.Contains("uubooster")
                || nameDesc.Contains("nepunet")
                || nameDesc.Contains("xunyou")
                || nameDesc.Contains("qiyou")
                || nameDesc.Contains("leigod")
                || System.Text.RegularExpressions.Regex.IsMatch(nameDesc, @"(^|[^a-z0-9])uu([^a-z0-9]|$)");
        }

        private static long _lastAdapterDiagTs;

        /// <summary>
        /// Logs every network adapter with its addresses and how they were classified. Rate-limited so repeated
        /// session starts do not spam; lets us tell "adapter not recognised" from "network unreachable" from logs.
        /// </summary>
        internal static void LogNetworkAdapterDiagnostics(string tag)
        {
            long nowTs = Stopwatch.GetTimestamp();
            if (_lastAdapterDiagTs != 0 && (nowTs - _lastAdapterDiagTs) * 1000.0 / Stopwatch.Frequency < 20000.0)
                return;
            _lastAdapterDiagTs = nowTs;
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    string nameDesc = ((ni.Name ?? string.Empty) + " " + (ni.Description ?? string.Empty)).ToLowerInvariant();
                    bool proxy = IsProxyTunAdapter(nameDesc);
                    bool vlan = IsVirtualLanAdapter(nameDesc);
                    var addrs = new List<string>();
                    var props = ni.GetIPProperties();
                    if (props != null)
                    {
                        foreach (var ua in props.UnicastAddresses)
                        {
                            if (ua?.Address == null || IPAddress.IsLoopback(ua.Address)) continue;
                            if (ua.Address.AddressFamily == AddressFamily.InterNetworkV6 && (ua.Address.IsIPv6LinkLocal || ua.Address.IsIPv6Multicast)) continue;
                            addrs.Add(ua.Address.ToString());
                        }
                    }
                    ModLogger.Info($"[NetDiag:{tag}] NIC \"{ni.Name}\" desc=\"{ni.Description}\" type={ni.NetworkInterfaceType} status={ni.OperationalStatus} proxyTunExcluded={proxy} virtualLanByName={vlan} addrs=[{string.Join(", ", addrs)}]");
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[NetDiag:{tag}] NIC diagnostics failed: {ex.Message}");
            }
        }

        internal static List<DirectEndpointCandidate> EnumerateLocalNetworkCandidates(
            int port,
            bool includeDualStackIpv6,
            bool lanAndVirtualLanOnly)
        {
            var result = new List<DirectEndpointCandidate>();
            if (port <= 0 || port > 65535) return result;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (string.Equals(Environment.GetEnvironmentVariable("TABCOOP_ENABLE_LOOPBACK_MP_PROBE"), "1", StringComparison.Ordinal))
            {
                string degradeEnv = Environment.GetEnvironmentVariable("TABCOOP_TEST_VLAN_DEGRADE") ?? string.Empty;
                bool simulateVlanTcp = degradeEnv.IndexOf("kind=VirtualLan", StringComparison.OrdinalIgnoreCase) >= 0;
                DirectCandidateKind loopKind = simulateVlanTcp
                    ? (lanAndVirtualLanOnly ? DirectCandidateKind.VirtualLan : DirectCandidateKind.StunIPv4)
                    : DirectCandidateKind.LanIPv4;
                result.Add(new DirectEndpointCandidate
                {
                    Kind = loopKind,
                    Address = IPAddress.Loopback,
                    Port = port
                });
                seen.Add($"127.0.0.1:{port}");
            }

            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    string nameDesc = ((ni.Name ?? string.Empty) + " " + (ni.Description ?? string.Empty)).ToLowerInvariant();
                    if (IsProxyTunAdapter(nameDesc))
                        continue;

                    bool isVirtualLanNic = IsVirtualLanAdapter(nameDesc);
                    var ipProps = ni.GetIPProperties();
                    if (ipProps == null) continue;

                    foreach (var ua in ipProps.UnicastAddresses)
                    {
                        IPAddress addr = ua?.Address;
                        if (addr == null || IPAddress.IsLoopback(addr)) continue;

                        if (addr.AddressFamily == AddressFamily.InterNetwork)
                        {
                            byte[] b = addr.GetAddressBytes();
                            if (b[0] == 169 && b[1] == 254) continue; // APIPA
                            if (!isVirtualLanNic && b[0] == 198 && (b[1] == 18 || b[1] == 19)) continue; // Proxy benchmark TUN range

                            bool isCgnatVpn = b[0] == 100 && b[1] >= 64 && b[1] <= 127;
                            bool isKnownSquattedVpn = (b[0] == 26 || b[0] == 25) && isVirtualLanNic;
                            bool isRfc1918 = b[0] == 10
                                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                                || (b[0] == 192 && b[1] == 168);

                            DirectCandidateKind kind = (isVirtualLanNic || isCgnatVpn || isKnownSquattedVpn)
                                ? DirectCandidateKind.VirtualLan
                                : (isRfc1918 ? DirectCandidateKind.LanIPv4 : DirectCandidateKind.PublicIPv4);

                            if (lanAndVirtualLanOnly && kind != DirectCandidateKind.LanIPv4 && kind != DirectCandidateKind.VirtualLan)
                                continue;

                            if (seen.Add(addr.ToString()))
                                result.Add(new DirectEndpointCandidate { Kind = kind, Address = addr, Port = port });
                        }
                        else if (addr.AddressFamily == AddressFamily.InterNetworkV6 && includeDualStackIpv6)
                        {
                            if (addr.IsIPv6LinkLocal || addr.IsIPv6Multicast || addr.IsIPv6SiteLocal) continue;
                            byte[] b = addr.GetAddressBytes();
                            // Skip Teredo (2001:0000::/32)
                            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00) continue;

                            bool isGlobalV6 = (b[0] & 0xE0) == 0x20; // 2000::/3
                            bool isUla = (b[0] & 0xFE) == 0xFC;      // fc00::/7
                            if (!isGlobalV6 && !isUla) continue;

                            DirectCandidateKind kind;
                            if (isVirtualLanNic)
                                kind = DirectCandidateKind.VirtualLan;
                            else if (isUla)
                                kind = DirectCandidateKind.LanIPv4;
                            else
                                kind = DirectCandidateKind.PublicIPv6;

                            if (lanAndVirtualLanOnly && kind != DirectCandidateKind.LanIPv4 && kind != DirectCandidateKind.VirtualLan)
                                continue;

                            if (seen.Add(addr.ToString()))
                                result.Add(new DirectEndpointCandidate { Kind = kind, Address = addr, Port = port });
                        }
                    }
                }

                // Prefer VirtualLan before generic LanIPv4 when sorting? Keep LanIPv4 (0) then VirtualLan (1),
                // both strictly ahead of Public WAN candidates.
                result.Sort((a, b) => GetPriorityScore(a.Kind).CompareTo(GetPriorityScore(b.Kind)));
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[DirectFastPath] NIC enumeration warning: {ex.Message}");
            }
            return result;
        }

        private void CollectLocalNetworkCandidates()
        {
            _localCandidates.Clear();
            _localCandidates.AddRange(EnumerateLocalNetworkCandidates(_localUdpPort, _isDualMode, lanAndVirtualLanOnly: false));
        }

        private void RunExternalNatDiscoveryAsync()
        {
            if (_disposed || _udpSocket == null) return;

            bool addedAny = false;
            try
            {
                // 1. Fire STUN requests in parallel from our exact bound UDP socket
                SendStunProbesToServers();

                // 2. Best-effort UPnP IGD discovery & port mapping (400ms timeout)
                if (TryUpnpMapUdpPort(_localUdpPort, out IPAddress extIp) && extIp != null)
                {
                    addedAny |= AddExternalCandidate(DirectCandidateKind.UpnpIPv4, extIp, _localUdpPort);
                }

                // Allow STUN responses up to 420ms to land cleanly before advertising update
                Thread.Sleep(420);
            }
            catch { }
            finally
            {
                _discoveryCompleted = true;
            }

            if (addedAny)
                NotifyLocalCandidatesUpdated();
        }

        private long _lastStunProbeTs;
        private IPAddress _lastStunIp;
        private int _lastStunPort;
        private long _lastStunPortChangeTs;
        private int _stunPortChurnCount;
        private volatile bool _symmetricNatDetected;
        private ulong _lastCandidateBroadcastHash;
        private long _lastCandidateBroadcastTs;
        private int _candidateBroadcastCount;

        private void SendStunProbesToServers(bool respectCooldown = false)
        {
            long nowTs = Stopwatch.GetTimestamp();
            if (respectCooldown && _lastStunProbeTs > 0)
            {
                double elapsedMs = (nowTs - _lastStunProbeTs) * 1000.0 / Stopwatch.Frequency;
                double minIntervalMs = _symmetricNatDetected ? 30000.0 : 8000.0;
                if (elapsedMs < minIntervalMs)
                    return;
            }
            _lastStunProbeTs = nowTs;

            var stunEndpoints = _cachedStunEndpoints;
            if (stunEndpoints == null || stunEndpoints.Length == 0)
            {
                var list = new List<IPEndPoint>();
                foreach (string hostPort in StunHosts)
                {
                    if (_disposed) return;
                    try
                    {
                        var parts = hostPort.Split(':');
                        int port = int.Parse(parts[1]);
                        IPAddress[] ips = Dns.GetHostAddresses(parts[0]);
                        foreach (var ip in ips)
                        {
                            if (ip.AddressFamily == AddressFamily.InterNetwork)
                            {
                                list.Add(new IPEndPoint(ip, port));
                                break;
                            }
                        }
                    }
                    catch { }
                }
                stunEndpoints = list.ToArray();
                _cachedStunEndpoints = stunEndpoints;
            }

            for (int i = 0; i < stunEndpoints.Length; i++)
            {
                SendStunBindingRequest(stunEndpoints[i]);
            }
        }

        /// <summary>
        /// Refreshes external STUN NAT bindings (useful when idle in CGNAT lobby or on new peer handshake).
        /// Rate-limited and guarded against Symmetric NAT multi-STUN port churn.
        /// </summary>
        public void RefreshExternalCandidatesAsync()
        {
            if (_disposed || _udpSocket == null) return;
            if (Interlocked.CompareExchange(ref _stunRefreshInFlight, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    SendStunProbesToServers(respectCooldown: true);
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _stunRefreshInFlight, 0);
                }
            });
        }

        /// <summary>
        /// Adds one or more explicit public/FRP UDP relay endpoints (e.g. "frp-hip.com:11071")
        /// to local candidates so peers behind NAT/FRP can establish DirectUDP without STUN hole-punching.
        /// </summary>
        public void SetExplicitPublicEndpointsAsync(string endpointSpec)
        {
            if (_disposed || _udpSocket == null || string.IsNullOrWhiteSpace(endpointSpec))
                return;

            string[] tokens = endpointSpec.Split(new[] { ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0) return;

            var pendingHostnames = new List<KeyValuePair<string, int>>();
            bool addedImmediate = false;

            for (int i = 0; i < tokens.Length; i++)
            {
                if (!TryParseHostPortToken(tokens[i], out string host, out int port))
                    continue;

                if (IPAddress.TryParse(host, out IPAddress ip))
                {
                    if (ip.AddressFamily == AddressFamily.InterNetworkV6 && !_isDualMode)
                        continue;
                    addedImmediate |= AddExternalCandidate(DirectCandidateKind.PublicRelayUdp, ip, port);
                }
                else
                {
                    pendingHostnames.Add(new KeyValuePair<string, int>(host, port));
                }
            }

            if (addedImmediate)
                NotifyLocalCandidatesUpdated();

            if (pendingHostnames.Count == 0)
                return;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (_disposed) return;
                bool addedAsync = false;
                for (int i = 0; i < pendingHostnames.Count; i++)
                {
                    if (_disposed) return;
                    string host = pendingHostnames[i].Key;
                    int port = pendingHostnames[i].Value;
                    try
                    {
                        IPAddress[] ips = Dns.GetHostAddresses(host);
                        int addedForHost = 0;
                        for (int j = 0; j < ips.Length && addedForHost < 4; j++)
                        {
                            IPAddress ip = ips[j];
                            if (ip.AddressFamily == AddressFamily.InterNetworkV6 && !_isDualMode)
                                continue;
                            if (AddExternalCandidate(DirectCandidateKind.PublicRelayUdp, ip, port))
                            {
                                addedAsync = true;
                                addedForHost++;
                            }
                            else if (!IPAddress.IsLoopback(ip))
                            {
                                addedForHost++;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        ModLogger.Warn($"[DirectFastPath] Failed to resolve explicit UDP endpoint {host}:{port}: {ex.Message}");
                    }
                }
                if (addedAsync && !_disposed)
                    NotifyLocalCandidatesUpdated();
            });
        }

        private static bool TryParseHostPortToken(string raw, out string host, out int port)
        {
            host = null;
            port = 0;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (s.StartsWith("[", StringComparison.Ordinal))
            {
                int close = s.IndexOf(']');
                if (close <= 1 || close + 2 >= s.Length || s[close + 1] != ':') return false;
                host = s.Substring(1, close - 1).Trim();
                return int.TryParse(s.Substring(close + 2).Trim(), out port) && port > 0 && port <= 65535;
            }
            int colon = s.LastIndexOf(':');
            if (colon <= 0 || colon + 1 >= s.Length) return false;
            host = s.Substring(0, colon).Trim();
            return !string.IsNullOrEmpty(host)
                && int.TryParse(s.Substring(colon + 1).Trim(), out port)
                && port > 0 && port <= 65535;
        }

        public bool HasUnverifiedPeers()
        {
            lock (_stateLock)
            {
                foreach (var p in _peers.Values)
                {
                    if (!p.TxEnabled || !p.VerifiedBidirectional)
                        return true;
                }
                return false;
            }
        }

        private bool AddExternalCandidate(DirectCandidateKind kind, IPAddress ip, int port)
        {
            if (ip == null || IPAddress.IsLoopback(ip) || port <= 0 || port > 65535) return false;

            bool changed = false;
            bool logSymNat = false;
            int prevPort = 0;
            lock (_stateLock)
            {
                if (kind == DirectCandidateKind.StunIPv4)
                {
                    long nowTs = Stopwatch.GetTimestamp();
                    if (_lastStunIp != null && _lastStunIp.Equals(ip) && _lastStunPort != port)
                    {
                        double secSince = _lastStunPortChangeTs > 0
                            ? (nowTs - _lastStunPortChangeTs) / (double)Stopwatch.Frequency
                            : 0.0;
                        if (secSince <= 30.0)
                        {
                            _stunPortChurnCount++;
                            if (_stunPortChurnCount >= 2 && !_symmetricNatDetected)
                            {
                                _symmetricNatDetected = true;
                                logSymNat = true;
                                prevPort = _lastStunPort;
                            }
                        }
                        else
                        {
                            _stunPortChurnCount = 1;
                        }
                        _lastStunPortChangeTs = nowTs;
                    }
                    else if (_lastStunIp == null)
                    {
                        _lastStunIp = ip;
                        _lastStunPort = port;
                        _lastStunPortChangeTs = nowTs;
                    }

                    // If Symmetric NAT assigns a distinct external port per destination, replacing the prior
                    // StunIPv4 entry on every reply causes candidate storms across Steam. Keep stable entries.
                    if (_symmetricNatDetected)
                    {
                        bool alreadyHave = false;
                        for (int i = 0; i < _localCandidates.Count; i++)
                        {
                            if (_localCandidates[i].Kind == DirectCandidateKind.StunIPv4 && _localCandidates[i].Address.Equals(ip))
                            {
                                alreadyHave = true;
                                break;
                            }
                        }
                        if (alreadyHave)
                        {
                            if (logSymNat)
                                ModLogger.Info($"[DirectFastPath] Symmetric NAT port variance detected (IP={ip}, ports={prevPort}/{port}); suppressing STUN candidate churn.");
                            return false;
                        }
                    }

                    _lastStunIp = ip;
                    _lastStunPort = port;

                    // Replace stale StunIPv4 entry for same external IP if CGNAT reassigned external port.
                    for (int i = _localCandidates.Count - 1; i >= 0; i--)
                    {
                        var ex = _localCandidates[i];
                        if (ex.Kind == DirectCandidateKind.StunIPv4 && ex.Address.Equals(ip))
                        {
                            if (ex.Port == port) return false;
                            _localCandidates.RemoveAt(i);
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < _localCandidates.Count; i++)
                    {
                        if (_localCandidates[i].Address.Equals(ip) && _localCandidates[i].Port == port)
                            return false;
                    }
                }
                _localCandidates.Add(new DirectEndpointCandidate { Kind = kind, Address = ip, Port = port });
                _localCandidates.Sort((a, b) => GetPriorityScore(a.Kind).CompareTo(GetPriorityScore(b.Kind)));
                changed = true;
            }
            return changed;
        }

        private void NotifyLocalCandidatesUpdated()
        {
            var snap = GetLocalCandidatesSnapshot();
            ulong hash = 14695981039346656037UL;
            for (int i = 0; i < snap.Count; i++)
            {
                var c = snap[i];
                hash ^= (ulong)c.Kind; hash *= 1099511628211UL;
                byte[] addr = c.Address.GetAddressBytes();
                for (int j = 0; j < addr.Length; j++) { hash ^= addr[j]; hash *= 1099511628211UL; }
                hash ^= (ulong)(uint)c.Port; hash *= 1099511628211UL;
            }

            long nowTs = Stopwatch.GetTimestamp();
            double sinceLastMs = _lastCandidateBroadcastTs > 0
                ? (nowTs - _lastCandidateBroadcastTs) * 1000.0 / Stopwatch.Frequency
                : 10000.0;
            if (hash == _lastCandidateBroadcastHash && sinceLastMs < 15000.0)
                return;
            if (_candidateBroadcastCount >= 2 && sinceLastMs < 1500.0)
                return;

            _lastCandidateBroadcastHash = hash;
            _lastCandidateBroadcastTs = nowTs;
            _candidateBroadcastCount++;
            ModLogger.Info($"[DirectFastPath] Updated external candidates ({snap.Count}): {string.Join(", ", snap)}");
            LocalCandidatesUpdated?.Invoke(snap, _sessionToken);
        }

        private void SendStunBindingRequest(IPEndPoint stunEp)
        {
            try
            {
                byte[] req = new byte[20];
                req[0] = 0x00; req[1] = 0x01; // Binding Request
                req[2] = 0x00; req[3] = 0x00;
                Buffer.BlockCopy(StunMagicCookie, 0, req, 4, 4);
                var txId = new byte[12];
                long key = Stopwatch.GetTimestamp() ^ stunEp.GetHashCode();
                byte[] keyBytes = BitConverter.GetBytes(key);
                Buffer.BlockCopy(keyBytes, 0, txId, 0, 8);
                Buffer.BlockCopy(BitConverter.GetBytes(stunEp.Address.GetHashCode()), 0, txId, 8, 4);
                Buffer.BlockCopy(txId, 0, req, 8, 12);

                lock (_stateLock)
                    _stunTransactions[key] = txId;

                var dest = ToSocketEndPoint(stunEp.Address, stunEp.Port);
                _udpSocket?.SendTo(req, dest);
            }
            catch { }
        }

        private void TryHandleStunResponse(byte[] buf, int len)
        {
            if (len < 20) return;
            // Binding Success Response (0x0101)
            if (buf[0] != 0x01 || buf[1] != 0x01) return;
            for (int i = 0; i < 4; i++)
                if (buf[4 + i] != StunMagicCookie[i]) return;

            int msgLen = (buf[2] << 8) | buf[3];
            if (20 + msgLen > len) return;

            int pos = 20;
            while (pos + 4 <= 20 + msgLen)
            {
                ushort attrType = (ushort)((buf[pos] << 8) | buf[pos + 1]);
                ushort attrLen = (ushort)((buf[pos + 2] << 8) | buf[pos + 3]);
                pos += 4;
                if (pos + attrLen > 20 + msgLen) break;

                if ((attrType == 0x0020 || attrType == 0x0001) && attrLen >= 8 && buf[pos + 1] == 0x01)
                {
                    int port;
                    byte[] ipBytes = new byte[4];
                    if (attrType == 0x0020) // XOR-MAPPED-ADDRESS
                    {
                        port = ((buf[pos + 2] << 8) | buf[pos + 3]) ^ 0x2112;
                        for (int j = 0; j < 4; j++)
                            ipBytes[j] = (byte)(buf[pos + 4 + j] ^ StunMagicCookie[j]);
                    }
                    else // MAPPED-ADDRESS
                    {
                        port = (buf[pos + 2] << 8) | buf[pos + 3];
                        Buffer.BlockCopy(buf, pos + 4, ipBytes, 0, 4);
                    }

                    var pubIp = new IPAddress(ipBytes);
                    if (AddExternalCandidate(DirectCandidateKind.StunIPv4, pubIp, port) && _discoveryCompleted)
                        NotifyLocalCandidatesUpdated();
                    return;
                }

                pos += (attrLen + 3) & ~3;
            }
        }

        private bool TryUpnpMapUdpPort(int port, out IPAddress externalIp)
        {
            externalIp = null;
            Socket ssdp = null;
            try
            {
                IPAddress lanIp = GetPrimaryLanIPv4();
                if (lanIp == null) return false;

                ssdp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                ssdp.Bind(new IPEndPoint(lanIp, 0));
                ssdp.ReceiveTimeout = 350;

                string search =
                    "M-SEARCH * HTTP/1.1\r\n" +
                    "HOST: 239.255.255.250:1900\r\n" +
                    "MAN: \"ssdp:discover\"\r\n" +
                    "MX: 1\r\n" +
                    "ST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n\r\n";
                byte[] reqBytes = Encoding.ASCII.GetBytes(search);
                ssdp.SendTo(reqBytes, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900));

                byte[] respBuf = new byte[4096];
                EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                int n = ssdp.ReceiveFrom(respBuf, ref remote);
                string resp = Encoding.ASCII.GetString(respBuf, 0, n);

                string location = null;
                foreach (string line in resp.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase))
                    {
                        location = line.Substring(9).Trim();
                        break;
                    }
                }
                if (string.IsNullOrEmpty(location)) return false;

                var locUri = new Uri(location);
                string descXml = HttpGetString(locUri, 500);
                if (string.IsNullOrEmpty(descXml)) return false;

                string serviceType = "urn:schemas-upnp-org:service:WANIPConnection:1";
                int stIdx = descXml.IndexOf("urn:schemas-upnp-org:service:WANIPConnection:", StringComparison.OrdinalIgnoreCase);
                if (stIdx < 0)
                {
                    stIdx = descXml.IndexOf("urn:schemas-upnp-org:service:WANPPPConnection:", StringComparison.OrdinalIgnoreCase);
                    if (stIdx >= 0) serviceType = "urn:schemas-upnp-org:service:WANPPPConnection:1";
                }
                if (stIdx < 0) return false;

                int endSt = descXml.IndexOf('<', stIdx);
                if (endSt > stIdx) serviceType = descXml.Substring(stIdx, endSt - stIdx).Trim();

                int ctrlStart = descXml.IndexOf("<controlURL>", stIdx, StringComparison.OrdinalIgnoreCase);
                if (ctrlStart < 0) return false;
                ctrlStart += "<controlURL>".Length;
                int ctrlEnd = descXml.IndexOf("</controlURL>", ctrlStart, StringComparison.OrdinalIgnoreCase);
                if (ctrlEnd <= ctrlStart) return false;

                string controlPath = descXml.Substring(ctrlStart, ctrlEnd - ctrlStart).Trim();
                var controlUri = new Uri(locUri, controlPath);

                string addBody =
                    "<?xml version=\"1.0\"?>" +
                    "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                    "<s:Body><u:AddPortMapping xmlns:u=\"" + serviceType + "\">" +
                    "<NewRemoteHost></NewRemoteHost>" +
                    "<NewExternalPort>" + port + "</NewExternalPort>" +
                    "<NewProtocol>UDP</NewProtocol>" +
                    "<NewInternalPort>" + port + "</NewInternalPort>" +
                    "<NewInternalClient>" + lanIp + "</NewInternalClient>" +
                    "<NewEnabled>1</NewEnabled>" +
                    "<NewPortMappingDescription>TABCoopMod</NewPortMappingDescription>" +
                    "<NewLeaseDuration>7200</NewLeaseDuration>" +
                    "</u:AddPortMapping></s:Body></s:Envelope>";

                if (!HttpSoapPost(controlUri, serviceType + "#AddPortMapping", addBody, 500, out _))
                    return false;

                string getIpBody =
                    "<?xml version=\"1.0\"?>" +
                    "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                    "<s:Body><u:GetExternalIPAddress xmlns:u=\"" + serviceType + "\"></u:GetExternalIPAddress></s:Body></s:Envelope>";

                if (!HttpSoapPost(controlUri, serviceType + "#GetExternalIPAddress", getIpBody, 500, out string ipResp))
                    return false;

                int ipStart = ipResp.IndexOf("<NewExternalIPAddress>", StringComparison.OrdinalIgnoreCase);
                if (ipStart < 0) return false;
                ipStart += "<NewExternalIPAddress>".Length;
                int ipEnd = ipResp.IndexOf("</NewExternalIPAddress>", ipStart, StringComparison.OrdinalIgnoreCase);
                if (ipEnd <= ipStart) return false;

                string ipStr = ipResp.Substring(ipStart, ipEnd - ipStart).Trim();
                if (!IPAddress.TryParse(ipStr, out externalIp)) return false;

                _upnpControlUrl = controlUri.ToString();
                _upnpServiceType = serviceType;
                _upnpMappedPort = port;
                ModLogger.Info($"[DirectFastPath] UPnP mapped UDP port {port} -> {externalIp}");
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                try { ssdp?.Close(); } catch { }
            }
        }

        private IPAddress GetPrimaryLanIPv4()
        {
            lock (_stateLock)
            {
                for (int i = 0; i < _localCandidates.Count; i++)
                {
                    if (_localCandidates[i].Kind == DirectCandidateKind.LanIPv4)
                        return _localCandidates[i].Address;
                }
            }
            return null;
        }

        private static string HttpGetString(Uri uri, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(uri);
            req.Method = "GET";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.Proxy = null;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return sr.ReadToEnd();
        }

        private static bool HttpSoapPost(Uri uri, string soapAction, string body, int timeoutMs, out string responseText)
        {
            responseText = null;
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(uri);
                req.Method = "POST";
                req.ContentType = "text/xml; charset=\"utf-8\"";
                req.Headers["SOAPACTION"] = "\"" + soapAction + "\"";
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.Proxy = null;
                byte[] bytes = Encoding.UTF8.GetBytes(body);
                req.ContentLength = bytes.Length;
                using (var s = req.GetRequestStream())
                    s.Write(bytes, 0, bytes.Length);
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    responseText = sr.ReadToEnd();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void RecvLoop()
        {
            byte[] buf = new byte[4096];
            EndPoint remoteEp = _isDualMode
                ? (EndPoint)new IPEndPoint(IPAddress.IPv6Any, 0)
                : new IPEndPoint(IPAddress.Any, 0);

            while (!_disposed && _udpSocket != null)
            {
                try
                {
                    int n = _udpSocket.ReceiveFrom(buf, ref remoteEp);
                    if (n < 15) continue;

                    // STUN responses have top two bits 00 and STUN magic cookie at [4..7]
                    if ((buf[0] & 0xC0) == 0 && n >= 20 && buf[4] == StunMagicCookie[0] && buf[5] == StunMagicCookie[1])
                    {
                        TryHandleStunResponse(buf, n);
                        continue;
                    }

                    if (buf[0] != Magic[0] || buf[1] != Magic[1] || buf[2] != Magic[2] || buf[3] != Magic[3])
                        continue;

                    ulong token = BitConverter.ToUInt64(buf, 4);
                    if (_sessionToken == 0 || token != _sessionToken) continue;

                    byte kind = buf[12];
                    byte senderId = buf[13];
                    byte targetId = buf[14];
                    if (targetId != 0 && _localPlayerId != 0 && targetId != _localPlayerId) continue;

                    var ipEp = remoteEp as IPEndPoint;
                    if (ipEp == null) continue;

                    HandleIncomingDatagram(ipEp, senderId, kind, buf, n);
                }
                catch (SocketException)
                {
                    if (_disposed) break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (!_disposed)
                        ModLogger.Warn($"[DirectFastPath] RecvLoop error: {ex.Message}");
                }
            }
        }

        private void HandleIncomingDatagram(IPEndPoint remoteEp, byte senderId, byte kind, byte[] buf, int len)
        {
            long nowTs = Stopwatch.GetTimestamp();
            PeerDirectState peer;
            lock (_stateLock)
            {
                if (!_peers.TryGetValue(senderId, out peer))
                {
                    peer = new PeerDirectState { PlayerId = senderId };
                    _peers[senderId] = peer;
                }
            }

            if (kind == KindProbePing)
            {
                if (len < 28) return;
                // Reflect ProbePong immediately with identical payload tag
                byte[] pong = new byte[28];
                Buffer.BlockCopy(buf, 0, pong, 0, 28);
                pong[12] = KindProbePong;
                pong[13] = _localPlayerId;
                pong[14] = senderId;
                SendRaw(remoteEp, pong, 28);

                // Also ensure senderEp is tracked so simultaneous-open hole-punch learns peer-reflexive NAT ports!
                RegisterDynamicOrHeartbeatCandidate(peer, remoteEp, (DirectCandidateKind)buf[15], nowTs, isPong: false, echoTs: 0);
                return;
            }

            if (kind == KindProbePong)
            {
                if (len < 28) return;
                var ckind = (DirectCandidateKind)buf[15];
                long echoTs = BitConverter.ToInt64(buf, 16);
                RegisterDynamicOrHeartbeatCandidate(peer, remoteEp, ckind, nowTs, isPong: true, echoTs: echoTs);
                return;
            }

            if (kind == KindBwProbeBurst)
            {
                if (len < 30) return;
                var ckind = (DirectCandidateKind)buf[15];
                ushort burstId = BitConverter.ToUInt16(buf, 16);
                byte pktIdx = buf[18];
                byte totalPkts = buf[19];
                ushort pktBytes = BitConverter.ToUInt16(buf, 20);
                long senderStartTs = BitConverter.ToInt64(buf, 22);

                IPEndPoint replyEp = null;
                uint readyKbps = 0;
                byte readyRecvCount = 0;
                long readySenderTs = 0;

                lock (peer.Sync)
                {
                    peer.LastAnyPacketRecvTs = nowTs;
                    if (peer.RxBurstId != burstId)
                    {
                        peer.RxBurstId = burstId;
                        peer.RxBurstKind = ckind;
                        peer.RxBurstRemoteEp = remoteEp;
                        peer.RxBurstTotalPkts = Math.Max(1, (int)totalPkts);
                        peer.RxBurstRecvCount = 1;
                        peer.RxBurstBytesAfterFirst = 0;
                        peer.RxBurstFirstRecvTs = nowTs;
                        peer.RxBurstLastRecvTs = nowTs;
                        peer.RxBurstSenderStartTs = senderStartTs;
                        peer.RxBurstReported = false;
                    }
                    else if (!peer.RxBurstReported)
                    {
                        peer.RxBurstRecvCount++;
                        peer.RxBurstBytesAfterFirst += Math.Max((int)pktBytes, len);
                        peer.RxBurstLastRecvTs = nowTs;
                        peer.RxBurstRemoteEp = remoteEp;
                    }

                    if (!peer.RxBurstReported && (peer.RxBurstRecvCount >= peer.RxBurstTotalPkts || pktIdx + 1 >= totalPkts))
                    {
                        peer.RxBurstReported = true;
                        readyKbps = ComputeDispersionKbps(peer);
                        readyRecvCount = (byte)Math.Min(255, peer.RxBurstRecvCount);
                        readySenderTs = peer.RxBurstSenderStartTs;
                        replyEp = peer.RxBurstRemoteEp;
                    }
                }

                if (replyEp != null)
                {
                    SendBwProbeReport(replyEp, senderId, ckind, burstId, readyRecvCount, readyKbps, readySenderTs);
                }
                else
                {
                    _pumpWake.Set();
                }
                return;
            }

            if (kind == KindBwProbeReport)
            {
                if (len < 31) return;
                var ckind = (DirectCandidateKind)buf[15];
                ushort burstId = BitConverter.ToUInt16(buf, 16);
                byte recvCount = buf[18];
                uint dispersionKbps = BitConverter.ToUInt32(buf, 19);
                long senderStartTs = BitConverter.ToInt64(buf, 23);
                HandleBwProbeReport(peer, remoteEp, ckind, burstId, recvCount, dispersionKbps, senderStartTs, nowTs);
                return;
            }

            bool needWake = false;
            lock (peer.Sync)
            {
                peer.LastAnyPacketRecvTs = nowTs;

                if (kind == KindUnreliable)
                {
                    if (len < 22) return;
                    uint seq = BitConverter.ToUInt32(buf, 15);
                    byte pktType = buf[19];
                    ushort plen = BitConverter.ToUInt16(buf, 20);
                    if (22 + plen > len) return;
                    if (seq <= peer.LastRecvUnrelSeq && (peer.LastRecvUnrelSeq - seq) < 100000U) return;
                    peer.LastRecvUnrelSeq = seq;

                    var payload = new byte[plen];
                    if (plen > 0) Buffer.BlockCopy(buf, 22, payload, 0, plen);
                    _incomingQueue.Enqueue(new DirectIncomingPacket
                    {
                        SenderId = senderId,
                        Type = (PacketType)pktType,
                        Payload = payload
                    });
                    return;
                }

                if (kind == KindAckOnly)
                {
                    if (len < 39) return;
                    uint bulkAck = BitConverter.ToUInt32(buf, 15);
                    ulong bulkSack = BitConverter.ToUInt64(buf, 19);
                    uint cmdAck = BitConverter.ToUInt32(buf, 27);
                    ulong cmdSack = BitConverter.ToUInt64(buf, 31);
                    uint prevBulkAck = peer.BulkTx.AckBase;
                    bool progBulk = ApplyAckToTx(peer.BulkTx, bulkAck, bulkSack, nowTs);
                    bool progCmd = ApplyAckToTx(peer.CmdTx, cmdAck, cmdSack, nowTs);
                    if (progBulk)
                        ObserveLiveBulkAckProgress(peer, prevBulkAck, nowTs);
                    if (progBulk || progCmd)
                    {
                        peer.LastDataProgressTs = nowTs;
                        if (peer.ConsecutiveDataStalls > 0 && peer.ActivatedTs > 0
                            && (nowTs - peer.ActivatedTs) * 1000.0 / Stopwatch.Frequency >= 20000.0)
                        {
                            peer.ConsecutiveDataStalls = 0;
                        }
                    }
                    needWake = true;
                }
                else if (kind == KindCommand || kind == KindBulk)
                {
                    // Reliable chunk header is 39 bytes + plen payload; allow 0..2 byte payloads (e.g. ClientReadyState=1B).
                    if (len < 39) return;
                    uint streamSeq = BitConverter.ToUInt32(buf, 15);
                    byte flags = buf[19];
                    uint msgId = BitConverter.ToUInt32(buf, 20);
                    byte pktType = buf[24];
                    uint peerAckBase = BitConverter.ToUInt32(buf, 25);
                    ulong peerSackMask = BitConverter.ToUInt64(buf, 29);
                    ushort plen = BitConverter.ToUInt16(buf, 37);
                    if (39 + plen > len) return;

                    if (kind == KindBulk)
                        peer.LastBulkRecvEp = remoteEp;

                    // Process piggybacked ACK for our outbound stream on the matching channel
                    uint prevBulkAck = peer.BulkTx.AckBase;
                    bool prog = kind == KindCommand
                        ? ApplyAckToTx(peer.CmdTx, peerAckBase, peerSackMask, nowTs)
                        : ApplyAckToTx(peer.BulkTx, peerAckBase, peerSackMask, nowTs);
                    if (prog)
                    {
                        if (kind == KindBulk)
                            ObserveLiveBulkAckProgress(peer, prevBulkAck, nowTs);
                        peer.LastDataProgressTs = nowTs;
                        if (peer.ConsecutiveDataStalls > 0 && peer.ActivatedTs > 0
                            && (nowTs - peer.ActivatedTs) * 1000.0 / Stopwatch.Frequency >= 20000.0)
                        {
                            peer.ConsecutiveDataStalls = 0;
                        }
                    }

                    var rx = kind == KindCommand ? peer.CmdRx : peer.BulkRx;
                    var chunkBytes = new byte[plen];
                    if (plen > 0) Buffer.BlockCopy(buf, 39, chunkBytes, 0, plen);

                    ProcessRxChunk(senderId, rx, streamSeq, flags, msgId, pktType, chunkBytes, nowTs);
                    needWake = true;
                }
            }

            if (needWake) _pumpWake.Set();
        }

        private void RegisterDynamicOrHeartbeatCandidate(
            PeerDirectState peer, IPEndPoint remoteEp, DirectCandidateKind candKind, long nowTs, bool isPong, long echoTs)
        {
            IPAddress normAddr = remoteEp.Address;
            if (normAddr.IsIPv4MappedToIPv6) normAddr = normAddr.MapToIPv4();

            bool triggerCutover = false;
            lock (peer.Sync)
            {
                peer.LastAnyPacketRecvTs = nowTs;
                CandidateProbeState match = null;
                for (int i = 0; i < peer.Candidates.Count; i++)
                {
                    var cs = peer.Candidates[i];
                    if (cs.Candidate.Port == remoteEp.Port && cs.Candidate.Address.Equals(normAddr))
                    {
                        match = cs;
                        break;
                    }
                }

                if (match == null)
                {
                    var inferredKind = normAddr.AddressFamily == AddressFamily.InterNetworkV6
                        ? DirectCandidateKind.PublicIPv6
                        : candKind;
                    match = new CandidateProbeState
                    {
                        Candidate = new DirectEndpointCandidate { Kind = inferredKind, Address = normAddr, Port = remoteEp.Port },
                        SocketTarget = ToSocketEndPoint(normAddr, remoteEp.Port)
                    };
                    peer.Candidates.Add(match);
                }

                if (isPong)
                {
                    double rttMs = (nowTs - echoTs) * 1000.0 / Stopwatch.Frequency;
                    if (rttMs >= 0.0 && rttMs < 5000.0)
                    {
                        match.SmoothedRttMs = match.SmoothedRttMs < 0.0 ? rttMs : (match.SmoothedRttMs * 0.7 + rttMs * 0.3);
                    }
                    match.LastPongRecvTs = nowTs;
                    match.PongCount++;
                    peer.VerifiedBidirectional = true;

                    bool avoidVirtualLan = ShouldAvoidVirtualLanForPrimary != null
                        && ShouldAvoidVirtualLanForPrimary(peer.PlayerId);

                    // Pick highest-priority / lowest-RTT active candidate for commands, and highest-throughput candidate for bulk
                    CandidateProbeState best = SelectBestCandidate(peer, nowTs, avoidVirtualLan);
                    if (best != null)
                        peer.ActiveCandidate = best;
                    CandidateProbeState bestBulk = SelectBestBulkCandidate(peer, nowTs, avoidVirtualLan);
                    if (bestBulk != null)
                        peer.BulkCandidate = bestBulk;

                    bool holdForHigherPath = ShouldHoldCutoverForHigherPriorityPath != null
                        && ShouldHoldCutoverForHigherPriorityPath(peer.PlayerId);
                    if (!peer.TxEnabled && !peer.CutoverSignaled && !peer.CircuitBroken
                        && !holdForHigherPath
                        && nowTs >= peer.FallbackCooldownUntilTs
                        && peer.ActiveCandidate != null && match.PongCount >= 1)
                    {
                        peer.CutoverSignaled = true;
                        triggerCutover = true;
                    }
                }
            }

            if (triggerCutover)
            {
                ModLogger.Info($"[DirectFastPath] Candidate verified for P{peer.PlayerId}: {peer.ActiveCandidate?.Candidate} (RTT={peer.ActiveCandidate?.SmoothedRttMs:F1}ms). Signaling barrier cutover...");
                PeerDirectCutoverNeeded?.Invoke(peer.PlayerId, _isHost);
            }
        }

        private static bool IsLanOrVirtualKind(DirectCandidateKind kind)
        {
            return kind == DirectCandidateKind.LanIPv4 || kind == DirectCandidateKind.VirtualLan;
        }

        private static CandidateProbeState SelectBestCandidate(PeerDirectState peer, long nowTs, bool avoidVirtualLan = false)
        {
            CandidateProbeState bestLanOrVpn = null;
            double bestLanOrVpnScore = double.MaxValue;
            CandidateProbeState bestNonVlan = null;
            double bestNonVlanScore = double.MaxValue;
            CandidateProbeState bestAny = null;
            double bestAnyScore = double.MaxValue;

            for (int i = 0; i < peer.Candidates.Count; i++)
            {
                var c = peer.Candidates[i];
                if (c.PongCount <= 0) continue;
                double ageMs = (nowTs - c.LastPongRecvTs) * 1000.0 / Stopwatch.Frequency;
                if (ageMs > DirectTimeoutMs) continue;

                double rtt = c.SmoothedRttMs >= 0 ? c.SmoothedRttMs : 50.0;
                double score = rtt + GetPriorityScore(c.Candidate.Kind) * 6.0;
                if (score < bestAnyScore)
                {
                    bestAnyScore = score;
                    bestAny = c;
                }

                if (c.Candidate.Kind != DirectCandidateKind.VirtualLan && score < bestNonVlanScore)
                {
                    bestNonVlanScore = score;
                    bestNonVlan = c;
                }

                // Prefer a verified physical LAN candidate (or healthy VirtualLan when not avoided) over raw public WAN
                // UDP (PublicIPv6 / UPnP / STUN) as long as its RTT is healthy (<= 250ms).
                bool allowOverlayPref = c.Candidate.Kind == DirectCandidateKind.LanIPv4
                    || (!avoidVirtualLan && c.Candidate.Kind == DirectCandidateKind.VirtualLan);
                if (allowOverlayPref && rtt <= 250.0)
                {
                    double lanScore = rtt + (c.Candidate.Kind == DirectCandidateKind.LanIPv4 ? 0.0 : 4.0);
                    if (lanScore < bestLanOrVpnScore)
                    {
                        bestLanOrVpnScore = lanScore;
                        bestLanOrVpn = c;
                    }
                }
            }

            if (avoidVirtualLan && bestNonVlan != null)
                return bestLanOrVpn ?? bestNonVlan;
            return bestLanOrVpn ?? bestAny;
        }

        private static CandidateProbeState SelectBestBulkCandidate(PeerDirectState peer, long nowTs, bool avoidVirtualLan = false)
        {
            CandidateProbeState bestMeasured = null;
            uint bestKbps = 0;
            CandidateProbeState bestUnmeasured = null;
            double bestUnmeasuredScore = double.MaxValue;

            for (int i = 0; i < peer.Candidates.Count; i++)
            {
                var c = peer.Candidates[i];
                if (c.PongCount <= 0) continue;
                double ageMs = (nowTs - c.LastPongRecvTs) * 1000.0 / Stopwatch.Frequency;
                if (ageMs > DirectTimeoutMs) continue;
                if (avoidVirtualLan && c.Candidate.Kind == DirectCandidateKind.VirtualLan) continue;

                if (c.MeasuredBulkKbps > bestKbps)
                {
                    bestKbps = c.MeasuredBulkKbps;
                    bestMeasured = c;
                }

                double rtt = c.SmoothedRttMs >= 0 ? c.SmoothedRttMs : 50.0;
                double score = rtt + GetPriorityScore(c.Candidate.Kind) * 6.0;
                if (score < bestUnmeasuredScore)
                {
                    bestUnmeasuredScore = score;
                    bestUnmeasured = c;
                }
            }

            var cmdCand = peer.ActiveCandidate;
            if (cmdCand != null
                && (cmdCand.Candidate.Kind == DirectCandidateKind.LanIPv4
                    || (!avoidVirtualLan && cmdCand.Candidate.Kind == DirectCandidateKind.VirtualLan)))
            {
                // Keep Bulk unified on LAN / VirtualLan unless VirtualLan was explicitly measured to be
                // bandwidth-throttled (< 2 MB/s) AND another verified path measured >= 1.5x faster.
                if (bestMeasured != null && bestMeasured != cmdCand
                    && cmdCand.MeasuredBulkKbps > 0 && cmdCand.MeasuredBulkKbps < 2048
                    && bestKbps >= (uint)(cmdCand.MeasuredBulkKbps * 1.5))
                {
                    return bestMeasured;
                }
                return cmdCand;
            }

            if (bestMeasured != null)
            {
                // Require >= 25% throughput gain to split Bulk away from ActiveCandidate so equal NICs stay unified.
                if (cmdCand != null && cmdCand != bestMeasured && cmdCand.MeasuredBulkKbps > 0
                    && bestKbps < (uint)(cmdCand.MeasuredBulkKbps * 1.25))
                {
                    return cmdCand;
                }
                return bestMeasured;
            }

            return bestUnmeasured ?? cmdCand;
        }

        private static uint ComputeDispersionKbps(PeerDirectState peer)
        {
            if (peer.RxBurstRecvCount < 3 || peer.RxBurstBytesAfterFirst <= 0)
                return 32;
            double spanSec = Math.Max(0.0005, (peer.RxBurstLastRecvTs - peer.RxBurstFirstRecvTs) / (double)Stopwatch.Frequency);
            double rawKbps = (peer.RxBurstBytesAfterFirst / 1024.0) / spanSec;
            double deliveryRatio = (double)peer.RxBurstRecvCount / Math.Max(1, peer.RxBurstTotalPkts);
            if (deliveryRatio < 0.85)
            {
                // Heavy packet-drop policer penalty
                rawKbps *= deliveryRatio * deliveryRatio * deliveryRatio * 0.35;
            }
            return (uint)Math.Max(16.0, Math.Min(500000.0, rawKbps));
        }

        private void HandleBwProbeReport(
            PeerDirectState peer, IPEndPoint remoteEp, DirectCandidateKind candKind,
            ushort burstId, byte recvCount, uint dispersionKbps, long senderStartTs, long nowTs)
        {
            IPAddress normAddr = remoteEp.Address;
            if (normAddr.IsIPv4MappedToIPv6) normAddr = normAddr.MapToIPv4();

            lock (peer.Sync)
            {
                peer.LastAnyPacketRecvTs = nowTs;
                CandidateProbeState match = null;
                for (int i = 0; i < peer.Candidates.Count; i++)
                {
                    var cs = peer.Candidates[i];
                    if (cs.Candidate.Port == remoteEp.Port && cs.Candidate.Address.Equals(normAddr))
                    {
                        match = cs;
                        break;
                    }
                }
                if (match == null) return;

                double totalMs = senderStartTs > 0 ? (nowTs - senderStartTs) * 1000.0 / Stopwatch.Frequency : 0.0;
                double baseRttMs = match.SmoothedRttMs > 0.0 ? match.SmoothedRttMs : 20.0;
                uint finalKbps = dispersionKbps;
                if (totalMs > 0.5 && recvCount >= 3)
                {
                    double xferMs = Math.Max(0.6, totalMs - baseRttMs * 0.85);
                    double totalBytes = recvCount * (double)BwProbePacketBytes;
                    uint rttBoundedKbps = (uint)Math.Max(16.0, Math.Min(500000.0, (totalBytes / 1024.0) / (xferMs / 1000.0)));
                    if (rttBoundedKbps < finalKbps)
                        finalKbps = rttBoundedKbps;
                }

                match.MeasuredBulkKbps = match.MeasuredBulkKbps == 0
                    ? finalKbps
                    : (uint)(match.MeasuredBulkKbps * 0.4 + finalKbps * 0.6);
                match.LastBwProbeRecvTs = nowTs;

                bool avoidVlan = ShouldAvoidVirtualLanForPrimary != null && ShouldAvoidVirtualLanForPrimary(peer.PlayerId);
                var prevBulk = peer.BulkCandidate;
                peer.BulkCandidate = SelectBestBulkCandidate(peer, nowTs, avoidVlan);
                ModLogger.Info($"[DirectFastPath] Idle BW probe P{peer.PlayerId} {match.Candidate}: {match.MeasuredBulkKbps:N0} KB/s (recv={recvCount}/{BwProbePacketCount}, RTT={match.SmoothedRttMs:F1}ms) -> BulkPath={peer.BulkCandidate?.Candidate}");
                if (prevBulk != peer.BulkCandidate && peer.BulkCandidate != null)
                {
                    ModLogger.Info($"[DirectFastPath] Selected dedicated Bulk UDP path for P{peer.PlayerId}: {peer.BulkCandidate.Candidate} ({peer.BulkCandidate.MeasuredBulkKbps:N0} KB/s, CmdPath={peer.ActiveCandidate?.Candidate})");
                }
            }
        }

        public void RefreshCandidateSelection(byte playerId)
        {
            PeerDirectState peer;
            lock (_stateLock)
            {
                if (!_peers.TryGetValue(playerId, out peer))
                    return;
            }
            long nowTs = Stopwatch.GetTimestamp();
            bool avoidVlan = ShouldAvoidVirtualLanForPrimary != null && ShouldAvoidVirtualLanForPrimary(playerId);
            lock (peer.Sync)
            {
                var best = SelectBestCandidate(peer, nowTs, avoidVlan);
                if (best != null)
                    peer.ActiveCandidate = best;
                var bestBulk = SelectBestBulkCandidate(peer, nowTs, avoidVlan);
                if (bestBulk != null)
                    peer.BulkCandidate = bestBulk;
            }
            _pumpWake.Set();
        }

        private void ObserveLiveBulkAckProgress(PeerDirectState peer, uint prevAckBase, long nowTs)
        {
            if (peer.BulkTx.AckBase <= prevAckBase) return;
            if (peer.BulkSampleStartTs == 0 || peer.BulkTx.AckBase < peer.BulkSampleStartAckBase)
            {
                peer.BulkSampleStartAckBase = prevAckBase;
                peer.BulkSampleStartTs = nowTs;
                return;
            }

            uint ackedChunks = peer.BulkTx.AckBase - peer.BulkSampleStartAckBase;
            double dtMs = (nowTs - peer.BulkSampleStartTs) * 1000.0 / Stopwatch.Frequency;
            if (ackedChunks >= 48 && dtMs >= 200.0)
            {
                double bytes = ackedChunks * (double)ChunkPayloadBytes;
                uint liveKbps = (uint)Math.Max(16.0, Math.Min(500000.0, (bytes / 1024.0) / (dtMs / 1000.0)));
                var bc = peer.BulkCandidate ?? peer.ActiveCandidate;
                if (bc != null)
                {
                    bc.MeasuredBulkKbps = bc.MeasuredBulkKbps == 0
                        ? liveKbps
                        : (uint)(bc.MeasuredBulkKbps * 0.5 + liveKbps * 0.5);
                    bool avoidVlan = ShouldAvoidVirtualLanForPrimary != null && ShouldAvoidVirtualLanForPrimary(peer.PlayerId);
                    peer.BulkCandidate = SelectBestBulkCandidate(peer, nowTs, avoidVlan);
                }
                peer.BulkSampleStartAckBase = peer.BulkTx.AckBase;
                peer.BulkSampleStartTs = nowTs;
            }
            else if (peer.BulkTx.InFlight.Count == 0 && peer.BulkTx.PendingChunks.Count == 0)
            {
                peer.BulkSampleStartTs = 0;
            }
        }

        private void ProcessRxChunk(
            byte senderId, ChannelRxState rx, uint streamSeq, byte flags, uint msgId, byte pktType, byte[] data, long nowTs)
        {
            if (streamSeq < rx.ExpectedSeq)
            {
                rx.AckDirty = true;
                return;
            }

            if (streamSeq == rx.ExpectedSeq)
            {
                DeliverContiguousChunk(senderId, rx, flags, msgId, pktType, data);
                rx.ExpectedSeq++;
                rx.SackMask >>= 1;

                while (rx.Buffered.TryGetValue(rx.ExpectedSeq, out var queued))
                {
                    rx.Buffered.Remove(rx.ExpectedSeq);
                    DeliverContiguousChunk(senderId, rx, queued.Flags, queued.MsgId, queued.PktType, queued.Data);
                    rx.ExpectedSeq++;
                    rx.SackMask >>= 1;
                }
            }
            else
            {
                uint diff = streamSeq - rx.ExpectedSeq;
                if (diff <= 64 && !rx.Buffered.ContainsKey(streamSeq))
                {
                    rx.Buffered[streamSeq] = new RxChunk
                    {
                        Flags = flags,
                        MsgId = msgId,
                        PktType = pktType,
                        Data = data
                    };
                    rx.SackMask |= (1UL << (int)(diff - 1));
                }
            }

            rx.AckDirty = true;
        }

        private void DeliverContiguousChunk(
            byte senderId, ChannelRxState rx, byte flags, uint msgId, byte pktType, byte[] data)
        {
            if ((flags & FlagMsgStart) != 0)
            {
                rx.AssemblingMsg.SetLength(0);
                rx.AssemblingPktType = pktType;
                rx.AssemblingMsgId = msgId;
                rx.IsAssembling = true;
            }

            if (rx.IsAssembling && data != null && data.Length > 0)
                rx.AssemblingMsg.Write(data, 0, data.Length);

            if ((flags & FlagMsgEnd) != 0 && rx.IsAssembling)
            {
                byte[] fullPayload = rx.AssemblingMsg.ToArray();
                rx.AssemblingMsg.SetLength(0);
                rx.IsAssembling = false;
                if (msgId > rx.LastDeliveredMsgId)
                    rx.LastDeliveredMsgId = msgId;

                if (!rx.DeliveredFallbackIds.Contains(msgId))
                {
                    _incomingQueue.Enqueue(new DirectIncomingPacket
                    {
                        SenderId = senderId,
                        Type = (PacketType)rx.AssemblingPktType,
                        Payload = fullPayload
                    });
                }
            }
        }

        private static int CountBits64(ulong v)
        {
            int count = 0;
            while (v != 0)
            {
                v &= v - 1;
                count++;
            }
            return count;
        }

        private static bool ApplyAckToTx(ChannelTxState tx, uint ackBase, ulong sackMask, long nowTs)
        {
            bool ackAdvanced = false;
            if (ackBase > tx.AckBase)
            {
                tx.AckBase = ackBase;
                tx.LastAckAdvanceTs = nowTs;
                tx.HeadSackAheadCount = sackMask != 0 ? CountBits64(sackMask) : 0;
                ackAdvanced = true;
            }
            else if (ackBase == tx.AckBase && sackMask != 0)
            {
                int sackBits = CountBits64(sackMask);
                if (sackBits > tx.HeadSackAheadCount)
                    tx.HeadSackAheadCount = sackBits;
            }

            if (tx.InFlight.Count > 0)
            {
                // Receiver sets ackBase = ExpectedSeq - 1, and bit k of sackMask represents
                // streamSeq = ExpectedSeq + 1 + k = ackBase + 2 + k. Never mark ExpectedSeq (ackBase + 1)
                // as SACKed, because ackBase explicitly reports ExpectedSeq is still missing!
                ulong pktExpectedSeq = (ulong)ackBase + 1UL;
                var acked = new List<uint>();
                foreach (var seq in tx.InFlight.Keys)
                {
                    if (seq <= tx.AckBase)
                    {
                        acked.Add(seq);
                    }
                    else if (sackMask != 0 && seq > pktExpectedSeq)
                    {
                        ulong sackOffset = (ulong)seq - (pktExpectedSeq + 1UL);
                        if (sackOffset < 64UL && (sackMask & (1UL << (int)sackOffset)) != 0)
                            acked.Add(seq);
                    }
                }
                for (int i = 0; i < acked.Count; i++)
                    tx.InFlight.Remove(acked[i]);
            }

            while (tx.UnackedMessages.Count > 0 && tx.UnackedMessages.Peek().EndSeq <= tx.AckBase)
                tx.UnackedMessages.Dequeue();

            if (tx.InFlight.Count == 0 && tx.PendingChunks.Count == 0)
            {
                tx.LastAckAdvanceTs = nowTs;
                tx.HeadSackAheadCount = 0;
            }

            return ackAdvanced;
        }

        private void PumpLoop()
        {
            double swToMs = 1000.0 / Stopwatch.Frequency;
            var snapshotPeers = new List<PeerDirectState>(4);
            bool hasMoreBulkReadyToSend = false;

            while (!_disposed)
            {
                _pumpWake.WaitOne(hasMoreBulkReadyToSend ? 2 : 10);
                if (_disposed) break;
                hasMoreBulkReadyToSend = false;

                long nowTs = Stopwatch.GetTimestamp();
                snapshotPeers.Clear();
                lock (_stateLock)
                {
                    foreach (var p in _peers.Values) snapshotPeers.Add(p);
                }

                for (int i = 0; i < snapshotPeers.Count; i++)
                {
                    var peer = snapshotPeers[i];
                    List<FallbackMessage> fallbackMsgs = null;
                    byte fallbackPeerId = 0;

                    lock (peer.Sync)
                    {
                        // 1. Send discovery/keepalive probes
                        if (_sessionToken != 0 && !peer.CircuitBroken && peer.Candidates.Count > 0)
                        {
                            double interval = peer.TxEnabled ? KeepaliveHeartbeatMs : DiscoveryProbeIntervalMs;
                            for (int c = 0; c < peer.Candidates.Count; c++)
                            {
                                var cs = peer.Candidates[c];
                                // Once direct is up, keep probing late-arriving STUN/IPv6 candidates up to 8 attempts so
                                // disjoint public paths can still verify after VirtualLan connects first.
                                if (peer.TxEnabled && cs != peer.ActiveCandidate && cs.PongCount == 0 && cs.ProbeSeq >= 8)
                                    continue;

                                double candInterval = (peer.TxEnabled && cs.PongCount == 0) ? 500.0 : interval;
                                double sincePing = cs.LastPingSentTs > 0 ? (nowTs - cs.LastPingSentTs) * swToMs : candInterval + 1.0;
                                if (sincePing >= candInterval)
                                {
                                    cs.LastPingSentTs = nowTs;
                                    SendProbePing(cs, peer.PlayerId, nowTs);
                                }
                            }
                        }

                        // 2. Check liveness & per-channel reliable stall timeout -> seamless lossless fallback
                        if (peer.TxEnabled && peer.LastAnyPacketRecvTs > 0)
                        {
                            if (peer.CmdTx.InFlight.Count == 0 && peer.CmdTx.PendingChunks.Count == 0)
                                peer.CmdTx.LastAckAdvanceTs = nowTs;
                            if (peer.BulkTx.InFlight.Count == 0 && peer.BulkTx.PendingChunks.Count == 0)
                                peer.BulkTx.LastAckAdvanceTs = nowTs;
                            if (peer.CmdTx.InFlight.Count == 0 && peer.BulkTx.InFlight.Count == 0)
                                peer.LastDataProgressTs = nowTs;

                            double silentMs = (nowTs - peer.LastAnyPacketRecvTs) * swToMs;
                            double cmdStallMs = (peer.CmdTx.InFlight.Count > 0 && peer.CmdTx.LastAckAdvanceTs > 0)
                                ? (nowTs - peer.CmdTx.LastAckAdvanceTs) * swToMs
                                : 0.0;
                            double bulkStallMs = (peer.BulkTx.InFlight.Count > 0 && peer.BulkTx.LastAckAdvanceTs > 0)
                                ? (nowTs - peer.BulkTx.LastAckAdvanceTs) * swToMs
                                : 0.0;
                            double activeRttMs = (peer.ActiveCandidate != null && peer.ActiveCandidate.SmoothedRttMs > 0.0)
                                ? peer.ActiveCandidate.SmoothedRttMs
                                : 40.0;
                            double cmdRtoEstimateMs = Math.Max(45.0, Math.Min(450.0, activeRttMs * 1.6 + 15.0));
                            double cmdFallbackLimitMs = Math.Max(DirectCmdStallFallbackMs, cmdRtoEstimateMs * 4.0 * Testing.TestHarnessConfig.TimeoutScale);

                            if (silentMs >= DirectTimeoutMs || cmdStallMs >= cmdFallbackLimitMs || bulkStallMs >= DirectBulkStallFallbackMs)
                            {
                                bool isolatedSecondaryBulkStall =
                                    silentMs < DirectTimeoutMs
                                    && cmdStallMs < cmdFallbackLimitMs
                                    && bulkStallMs >= DirectBulkStallFallbackMs
                                    && peer.ActiveCandidate != null
                                    && peer.BulkCandidate != null
                                    && peer.BulkCandidate != peer.ActiveCandidate;

                                if (isolatedSecondaryBulkStall)
                                {
                                    var failedBulkCand = peer.BulkCandidate;
                                    failedBulkCand.MeasuredBulkKbps = 16;
                                    peer.BulkCandidate = peer.ActiveCandidate;
                                    ModLogger.Warn($"[DirectFastPath] Secondary bulk UDP path ({failedBulkCand.Candidate}) stalled ({bulkStallMs:F0}ms unacked) for P{peer.PlayerId}; demoting Bulk back to {peer.ActiveCandidate.Candidate} without interrupting active command channel.");
                                    fallbackMsgs = DrainBulkOnlyForFallback(peer);
                                    fallbackPeerId = peer.PlayerId;
                                }
                                else
                                {
                                    string reason = silentMs >= DirectTimeoutMs
                                        ? $"path timeout ({silentMs:F0}ms silent)"
                                        : (cmdStallMs >= cmdFallbackLimitMs
                                            ? $"cmd channel stalled ({cmdStallMs:F0}ms unacked, cmdFly={peer.CmdTx.InFlight.Count}, bulkFly={peer.BulkTx.InFlight.Count})"
                                            : $"bulk channel stalled ({bulkStallMs:F0}ms unacked, cmdFly={peer.CmdTx.InFlight.Count}, bulkFly={peer.BulkTx.InFlight.Count})");
                                    if (bulkStallMs >= DirectBulkStallFallbackMs && peer.BulkCandidate != null)
                                        peer.BulkCandidate.MeasuredBulkKbps = 16;
                                    peer.ConsecutiveDataStalls++;
                                    if (peer.ConsecutiveDataStalls >= 3)
                                    {
                                        peer.CircuitBroken = true;
                                        ModLogger.Warn($"[DirectFastPath] Direct {reason} for P{peer.PlayerId} (#{peer.ConsecutiveDataStalls}); tripping circuit-breaker for this session (staying on Steam P2P).");
                                    }
                                    else
                                    {
                                        double cooldownSec = peer.ConsecutiveDataStalls == 1 ? 10.0 : 30.0;
                                        peer.FallbackCooldownUntilTs = nowTs + (long)(cooldownSec * Stopwatch.Frequency);
                                        ModLogger.Warn($"[DirectFastPath] Direct {reason} for P{peer.PlayerId} (#{peer.ConsecutiveDataStalls}); falling back cleanly to Steam P2P (cooldown {cooldownSec:F0}s).");
                                    }
                                    peer.TxEnabled = false;
                                    peer.CutoverSignaled = false;
                                    peer.CutoverAckedByPeer = false;
                                    peer.VerifiedBidirectional = false;
                                    peer.ActiveCandidate = null;
                                    peer.BulkCandidate = null;

                                    fallbackMsgs = DrainUnackedMessagesForFallback(peer);
                                    fallbackPeerId = peer.PlayerId;
                                }
                            }
                        }

                        // 2b. Finalize any partial incoming BW micro-burst if tail packets were dropped
                        if (!peer.RxBurstReported && peer.RxBurstRecvCount > 0 && peer.RxBurstRemoteEp != null
                            && (nowTs - peer.RxBurstLastRecvTs) * swToMs >= 160.0)
                        {
                            peer.RxBurstReported = true;
                            uint kbps = ComputeDispersionKbps(peer);
                            byte cnt = (byte)Math.Min(255, peer.RxBurstRecvCount);
                            SendBwProbeReport(peer.RxBurstRemoteEp, peer.PlayerId, peer.RxBurstKind, peer.RxBurstId, cnt, kbps, peer.RxBurstSenderStartTs);
                        }

                        // 2c. Host-initiated idle micro-burst bandwidth probe across all verified candidates (Lobby only; never mid-match or mid-barrier)
                        if (_isHost && _sessionToken != 0 && !peer.CircuitBroken && peer.VerifiedBidirectional
                            && !Sync.CoopSessionManager.IsInSyncedLevel
                            && !Sync.CoopSessionManager.IsSnapshotReloadOrBarrierInProgress
                            && peer.CmdTx.InFlight.Count == 0 && peer.CmdTx.PendingChunks.Count == 0
                            && peer.BulkTx.InFlight.Count == 0 && peer.BulkTx.PendingChunks.Count == 0)
                        {
                            double sinceAnyProbeMs = peer.LastPeerBwProbeSentTs > 0
                                ? (nowTs - peer.LastPeerBwProbeSentTs) * swToMs
                                : BwProbeMinGapPerPeerMs + 1.0;
                            double sinceActiveMs = peer.ActivatedTs > 0
                                ? (nowTs - peer.ActivatedTs) * swToMs
                                : BwProbeInitialDelayMs + 1.0;

                            if (sinceAnyProbeMs >= BwProbeMinGapPerPeerMs && sinceActiveMs >= BwProbeInitialDelayMs)
                            {
                                for (int c = 0; c < peer.Candidates.Count; c++)
                                {
                                    var cs = peer.Candidates[c];
                                    if (cs.PongCount <= 0) continue;
                                    if ((nowTs - cs.LastPongRecvTs) * swToMs > DirectTimeoutMs) continue;

                                    double sinceCandProbeMs = cs.LastBwProbeSentTs > 0
                                        ? (nowTs - cs.LastBwProbeSentTs) * swToMs
                                        : double.MaxValue;
                                    bool needsInitial = cs.MeasuredBulkKbps == 0 && sinceCandProbeMs >= BwProbeRetryUnmeasuredMs;
                                    bool needsRefresh = cs.MeasuredBulkKbps > 0 && sinceCandProbeMs >= BwProbeRefreshIntervalMs;
                                    if (needsInitial || needsRefresh)
                                    {
                                        ushort burstId = peer.NextBwProbeId++;
                                        if (burstId == 0) burstId = peer.NextBwProbeId++;
                                        cs.LastBwProbeSentTs = nowTs;
                                        cs.LastBwProbeId = burstId;
                                        peer.LastPeerBwProbeSentTs = nowTs;
                                        SendBwProbeBurst(cs, peer.PlayerId, burstId, nowTs);
                                        break;
                                    }
                                }
                            }
                        }

                        // 3. Transmit/retransmit ReliableCommand on lowest-RTT ActiveCandidate, ReliableBulk on highest-BW BulkCandidate, then ACKs
                        if (peer.TxEnabled && peer.ActiveCandidate != null)
                        {
                            var cmdDest = peer.ActiveCandidate.SocketTarget;
                            double cmdRtt = peer.ActiveCandidate.SmoothedRttMs > 0 ? peer.ActiveCandidate.SmoothedRttMs : 40.0;
                            double cmdRtoMs = Math.Max(45.0, Math.Min(450.0, cmdRtt * 1.6 + 15.0));

                            var bulkCand = peer.BulkCandidate ?? peer.ActiveCandidate;
                            var bulkDest = bulkCand.SocketTarget;
                            double bulkRtt = bulkCand.SmoothedRttMs > 0 ? bulkCand.SmoothedRttMs : cmdRtt;
                            double bulkRtoMs = Math.Max(45.0, Math.Min(450.0, bulkRtt * 1.6 + 15.0));

                            PumpReliableChannel(peer, peer.CmdTx, KindCommand, cmdDest, CommandWindowChunks, nowTs, swToMs, cmdRtoMs, out _);
                            PumpReliableChannel(peer, peer.BulkTx, KindBulk, bulkDest, BulkWindowChunks, nowTs, swToMs, bulkRtoMs, out bool moreBulk);
                            if (moreBulk)
                                hasMoreBulkReadyToSend = true;

                            if (peer.CmdRx.AckDirty || peer.BulkRx.AckDirty)
                            {
                                bool alsoBulkEp = peer.BulkRx.AckDirty && peer.LastBulkRecvEp != null && !peer.LastBulkRecvEp.Equals(cmdDest);
                                SendAckOnlyDatagram(cmdDest, peer);
                                if (alsoBulkEp)
                                    SendAckOnlyDatagram(peer.LastBulkRecvEp, peer);
                                peer.CmdRx.AckDirty = false;
                                peer.BulkRx.AckDirty = false;
                            }
                        }
                    }

                    if (fallbackMsgs != null && fallbackMsgs.Count > 0)
                        PeerFallbackTriggered?.Invoke(fallbackPeerId, fallbackMsgs);
                }
            }
        }

        private List<FallbackMessage> DrainBulkOnlyForFallback(PeerDirectState peer)
        {
            var list = new List<FallbackMessage>();
            while (peer.BulkTx.UnackedMessages.Count > 0)
            {
                var m = peer.BulkTx.UnackedMessages.Dequeue();
                list.Add(new FallbackMessage { MsgId = m.MsgId, Channel = m.Channel, Type = m.PktType, Payload = m.Payload });
            }
            peer.BulkTx.InFlight.Clear();
            peer.BulkTx.PendingChunks.Clear();
            peer.BulkTx.AckBase = peer.BulkTx.NextSeq > 0 ? peer.BulkTx.NextSeq - 1 : 0;
            peer.BulkTx.HeadSackAheadCount = 0;
            return list;
        }

        private List<FallbackMessage> DrainUnackedMessagesForFallback(PeerDirectState peer)
        {
            var list = new List<FallbackMessage>();
            while (peer.CmdTx.UnackedMessages.Count > 0)
            {
                var m = peer.CmdTx.UnackedMessages.Dequeue();
                list.Add(new FallbackMessage { MsgId = m.MsgId, Channel = m.Channel, Type = m.PktType, Payload = m.Payload });
            }
            while (peer.BulkTx.UnackedMessages.Count > 0)
            {
                var m = peer.BulkTx.UnackedMessages.Dequeue();
                list.Add(new FallbackMessage { MsgId = m.MsgId, Channel = m.Channel, Type = m.PktType, Payload = m.Payload });
            }
            peer.CmdTx.InFlight.Clear();
            peer.CmdTx.PendingChunks.Clear();
            peer.CmdTx.AckBase = peer.CmdTx.NextSeq > 0 ? peer.CmdTx.NextSeq - 1 : 0;
            peer.CmdTx.HeadSackAheadCount = 0;
            peer.BulkTx.InFlight.Clear();
            peer.BulkTx.PendingChunks.Clear();
            peer.BulkTx.AckBase = peer.BulkTx.NextSeq > 0 ? peer.BulkTx.NextSeq - 1 : 0;
            peer.BulkTx.HeadSackAheadCount = 0;
            return list;
        }

        private void PumpReliableChannel(
            PeerDirectState peer, ChannelTxState tx, byte kind, IPEndPoint dest, int maxWindow,
            long nowTs, double swToMs, double rtoMs, out bool hasMoreWithinWindow)
        {
            hasMoreWithinWindow = false;

            // Retransmit timed-out (or SACK fast-retransmit) chunks first
            if (tx.InFlight.Count > 0)
            {
                uint expectedMissingSeq = tx.AckBase + 1U;
                foreach (var ch in tx.InFlight.Values)
                {
                    double ageMs = (nowTs - ch.LastSentTs) * swToMs;
                    double chunkRto = Math.Min(800.0, rtoMs * Math.Pow(1.4, Math.Min(4, ch.Retransmits)));
                    bool fastRtx = !ch.FastRetransmitted
                        && ch.Seq == expectedMissingSeq
                        && tx.HeadSackAheadCount >= 4
                        && ageMs >= Math.Max(12.0, rtoMs * 0.35);
                    if (ageMs >= chunkRto || fastRtx)
                    {
                        ch.LastSentTs = nowTs;
                        if (fastRtx && ageMs < chunkRto)
                            ch.FastRetransmitted = true;
                        else
                            ch.Retransmits++;
                        SendReliableChunkDatagram(dest, peer, kind, ch);
                    }
                }
            }

            // Send fresh chunks up to both receiver contiguous SACK window (AckBase + maxWindow) and per-cycle burst cap
            int burstCap = kind == KindBulk ? BulkBurstChunksPerPump : maxWindow;
            int sentFresh = 0;
            ulong maxSeqAllowed = (ulong)tx.AckBase + (ulong)maxWindow;
            while (sentFresh < burstCap && tx.PendingChunks.Count > 0 && tx.InFlight.Count < maxWindow)
            {
                var next = tx.PendingChunks.Peek();
                if (next.Seq > maxSeqAllowed)
                    break;
                var ch = tx.PendingChunks.Dequeue();
                ch.LastSentTs = nowTs;
                tx.InFlight[ch.Seq] = ch;
                SendReliableChunkDatagram(dest, peer, kind, ch);
                sentFresh++;
            }

            if (tx.PendingChunks.Count > 0 && tx.InFlight.Count < maxWindow && tx.PendingChunks.Peek().Seq <= maxSeqAllowed)
            {
                hasMoreWithinWindow = true;
            }
        }

        private void SendProbePing(CandidateProbeState cs, byte targetPlayerId, long nowTs)
        {
            byte[] pkt = new byte[28];
            WriteCommonHeader(pkt, KindProbePing, targetPlayerId);
            pkt[15] = (byte)cs.Candidate.Kind;
            Buffer.BlockCopy(BitConverter.GetBytes(nowTs), 0, pkt, 16, 8);
            Buffer.BlockCopy(BitConverter.GetBytes(++cs.ProbeSeq), 0, pkt, 24, 4);
            SendRaw(cs.SocketTarget, pkt, 28);
        }

        private void SendBwProbeBurst(CandidateProbeState cs, byte targetPlayerId, ushort burstId, long startTs)
        {
            byte[] pkt = new byte[BwProbePacketBytes];
            WriteCommonHeader(pkt, KindBwProbeBurst, targetPlayerId);
            pkt[15] = (byte)cs.Candidate.Kind;
            Buffer.BlockCopy(BitConverter.GetBytes(burstId), 0, pkt, 16, 2);
            pkt[19] = (byte)BwProbePacketCount;
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)BwProbePacketBytes), 0, pkt, 20, 2);
            Buffer.BlockCopy(BitConverter.GetBytes(startTs), 0, pkt, 22, 8);

            for (int i = 0; i < BwProbePacketCount; i++)
            {
                pkt[18] = (byte)i;
                SendRaw(cs.SocketTarget, pkt, BwProbePacketBytes);
            }
        }

        private void SendBwProbeReport(
            IPEndPoint dest, byte targetPlayerId, DirectCandidateKind candKind,
            ushort burstId, byte recvCount, uint measuredKbps, long senderStartTs)
        {
            byte[] pkt = new byte[31];
            WriteCommonHeader(pkt, KindBwProbeReport, targetPlayerId);
            pkt[15] = (byte)candKind;
            Buffer.BlockCopy(BitConverter.GetBytes(burstId), 0, pkt, 16, 2);
            pkt[18] = recvCount;
            Buffer.BlockCopy(BitConverter.GetBytes(measuredKbps), 0, pkt, 19, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(senderStartTs), 0, pkt, 23, 8);
            SendRaw(dest, pkt, 31);
        }

        private void SendUnreliableDatagram(IPEndPoint dest, byte targetPlayerId, uint seq, byte pktType, byte[] payload)
        {
            int plen = payload?.Length ?? 0;
            byte[] pkt = new byte[22 + plen];
            WriteCommonHeader(pkt, KindUnreliable, targetPlayerId);
            Buffer.BlockCopy(BitConverter.GetBytes(seq), 0, pkt, 15, 4);
            pkt[19] = pktType;
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)plen), 0, pkt, 20, 2);
            if (plen > 0) Buffer.BlockCopy(payload, 0, pkt, 22, plen);
            SendRaw(dest, pkt, pkt.Length);
        }

        private void SendAckOnlyDatagram(IPEndPoint dest, PeerDirectState peer)
        {
            byte[] pkt = new byte[39];
            WriteCommonHeader(pkt, KindAckOnly, peer.PlayerId);
            Buffer.BlockCopy(BitConverter.GetBytes(peer.BulkRx.ExpectedSeq - 1), 0, pkt, 15, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(peer.BulkRx.SackMask), 0, pkt, 19, 8);
            Buffer.BlockCopy(BitConverter.GetBytes(peer.CmdRx.ExpectedSeq - 1), 0, pkt, 27, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(peer.CmdRx.SackMask), 0, pkt, 31, 8);
            SendRaw(dest, pkt, 39);
        }

        private void SendReliableChunkDatagram(IPEndPoint dest, PeerDirectState peer, byte kind, OutChunk ch)
        {
            var rx = kind == KindCommand ? peer.CmdRx : peer.BulkRx;
            rx.AckDirty = false;
            int plen = ch.Data?.Length ?? 0;
            byte[] pkt = new byte[39 + plen];
            WriteCommonHeader(pkt, kind, peer.PlayerId);
            Buffer.BlockCopy(BitConverter.GetBytes(ch.Seq), 0, pkt, 15, 4);
            pkt[19] = ch.Flags;
            Buffer.BlockCopy(BitConverter.GetBytes(ch.MsgId), 0, pkt, 20, 4);
            pkt[24] = ch.PktType;
            Buffer.BlockCopy(BitConverter.GetBytes(rx.ExpectedSeq - 1), 0, pkt, 25, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(rx.SackMask), 0, pkt, 29, 8);
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)plen), 0, pkt, 37, 2);
            if (plen > 0) Buffer.BlockCopy(ch.Data, 0, pkt, 39, plen);
            SendRaw(dest, pkt, pkt.Length);
        }

        private void WriteCommonHeader(byte[] pkt, byte kind, byte targetPlayerId)
        {
            pkt[0] = Magic[0]; pkt[1] = Magic[1]; pkt[2] = Magic[2]; pkt[3] = Magic[3];
            Buffer.BlockCopy(BitConverter.GetBytes(_sessionToken), 0, pkt, 4, 8);
            pkt[12] = kind;
            pkt[13] = _localPlayerId;
            pkt[14] = targetPlayerId;
        }

        private void SendRaw(IPEndPoint dest, byte[] data, int length)
        {
            if (_testLossPermille > 0 && length >= 39 && (data[12] == KindBulk || data[12] == KindCommand))
            {
                ulong x = (ulong)Interlocked.Increment(ref _testSendSeq) * 0x9E3779B97F4A7C15UL;
                x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
                x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
                x ^= x >> 31;
                if ((int)(x % 1000UL) < _testLossPermille)
                    return;
            }
            try
            {
                _udpSocket?.SendTo(data, 0, length, SocketFlags.None, dest);
            }
            catch { }
        }

        private IPEndPoint ToSocketEndPoint(IPAddress ip, int port)
        {
            if (_isDualMode && ip.AddressFamily == AddressFamily.InterNetwork)
                return new IPEndPoint(ip.MapToIPv6(), port);
            return new IPEndPoint(ip, port);
        }

        private static int GetPriorityScore(DirectCandidateKind kind)
        {
            switch (kind)
            {
                case DirectCandidateKind.LanIPv4: return 0;
                case DirectCandidateKind.VirtualLan: return 1;
                case DirectCandidateKind.PublicIPv6: return 2;
                case DirectCandidateKind.PublicIPv4: return 3;
                case DirectCandidateKind.UpnpIPv4: return 4;
                case DirectCandidateKind.StunIPv4: return 5;
                case DirectCandidateKind.PublicRelayUdp: return 6;
                default: return 10;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _pumpWake.Set(); } catch { }

            if (!string.IsNullOrEmpty(_upnpControlUrl) && _upnpMappedPort > 0)
            {
                int port = _upnpMappedPort;
                string url = _upnpControlUrl;
                string svc = _upnpServiceType;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        string delBody =
                            "<?xml version=\"1.0\"?>" +
                            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                            "<s:Body><u:DeletePortMapping xmlns:u=\"" + svc + "\">" +
                            "<NewRemoteHost></NewRemoteHost><NewExternalPort>" + port + "</NewExternalPort><NewProtocol>UDP</NewProtocol>" +
                            "</u:DeletePortMapping></s:Body></s:Envelope>";
                        HttpSoapPost(new Uri(url), svc + "#DeletePortMapping", delBody, 300, out string _);
                    }
                    catch { }
                });
            }

            try { _udpSocket?.Close(); } catch { }
            _udpSocket = null;
            try { _pumpWake.Dispose(); } catch { }
        }
    }
}
