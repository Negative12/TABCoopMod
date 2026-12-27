using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using TABCoopMod.Core;

namespace TABCoopMod.Networking
{
    /// <summary>
    /// Upgrades Steam P2P peer links onto a dedicated LAN / Virtual-LAN TCP stream whenever
    /// two players share a physical LAN or Virtual LAN (ZeroTier, Tailscale, Radmin VPN, Hamachi,
    /// WireGuard, Pugongying, EasyTier, NetBird, OpenVPN/TAP, ULA IPv6, etc.).
    ///
    /// Once upgraded, 100% of gameplay packets (TurnInputBroadcast, ClientInputReport,
    /// SymmetricTurnInput, PosDriftSyncChunk, StateChecksumReport, AllyCursorAndCamera,
    /// RttPing/Pong) use the exact same TcpPeerSendWorker + 8-byte 'TB' TCP framing as LAN Room
    /// (LocalTcpLoopbackTransport with IsLanMode=true), while retaining lossless fallback to
    /// Steam P2P if the Virtual LAN adapter drops mid-session.
    /// </summary>
    public sealed class LanTcpUpgradeManager : IDisposable
    {
        private static readonly byte[] MagicProbe     = { 0x54, 0x42, 0x4C, 0x50 }; // 'TBLP' (26B)
        private static readonly byte[] MagicProbeAck  = { 0x54, 0x42, 0x4C, 0x51 }; // 'TBLQ' (16B)
        private static readonly byte[] MagicCommit    = { 0x54, 0x42, 0x4C, 0x43 }; // 'TBLC' (8B)
        private static readonly byte[] MagicCommitAck = { 0x54, 0x42, 0x4C, 0x41 }; // 'TBLA' (8B)

        private const int ProbeConnectTimeoutMs = 900;
        private const int ProbeHandshakeTimeoutMs = 700;
        private const int SiblingRaceGraceMs = 60;
        private const double ReverseHostConnectDelayMs = 1000.0;
        private const double DirectHoldWindowMs = 650.0;
        private const double DropReconnectCooldownMs = 4000.0;
        private const double VirtualLanCircuitBreakProbeWindowMs = 90000.0;
        private const double StableSessionStrikeDecayMs = 45000.0;
        private static double VirtualLanStallDemoteMs => 1500.0 * Testing.TestHarnessConfig.TimeoutScale;
        private static double PhysicalLanStallDemoteMs => 2800.0 * Testing.TestHarnessConfig.TimeoutScale;
        private static double VirtualLanBulkStallDemoteMs => 4500.0 * Testing.TestHarnessConfig.TimeoutScale;
        private static double PhysicalLanBulkStallDemoteMs => 6000.0 * Testing.TestHarnessConfig.TimeoutScale;

        internal static double ComputeStallDemoteLimitMs(DirectCandidateKind kind, long pendingBulkBytes, double timeoutScale)
        {
            double scale = timeoutScale > 0.1 ? timeoutScale : 1.0;
            bool bulkActive = pendingBulkBytes > 0;
            if (kind == DirectCandidateKind.VirtualLan)
                return (bulkActive ? 4500.0 : 1500.0) * scale;
            return (bulkActive ? 6000.0 : 2800.0) * scale;
        }

        public struct IncomingTcpPacket
        {
            public byte PeerId;
            public byte SenderId;
            public PacketType Type;
            public byte[] Payload;
            public long RecvTs;
        }

        private struct DroppedPeerEntry
        {
            public byte PeerId;
            public long DroppedBulkBytes;
        }

        private sealed class ActiveLanTcpSession : IDisposable
        {
            public readonly byte PeerId;
            public readonly byte LocalPlayerId;
            public readonly DirectCandidateKind Kind;
            public readonly string RemoteAddressLabel;
            public readonly double HandshakeRttMs;
            public readonly bool ClientInitiated;
            public readonly TcpClient Client;
            public readonly NetworkStream Stream;
            public readonly LocalTcpLoopbackTransport.TcpPeerSendWorker SendWorker;
            public readonly long ConnectedTs;

            public volatile bool TxEnabled;
            public volatile bool RecvFaulted;
            public volatile bool Disposed;

            private readonly Thread _recvThread;
            private readonly ConcurrentQueue<IncomingTcpPacket> _incomingQueue;

            public ActiveLanTcpSession(
                byte peerId,
                byte localPlayerId,
                DirectCandidateKind kind,
                string remoteAddressLabel,
                double handshakeRttMs,
                bool clientInitiated,
                TcpClient client,
                NetworkStream stream,
                ConcurrentQueue<IncomingTcpPacket> incomingQueue)
            {
                PeerId = peerId;
                LocalPlayerId = localPlayerId;
                Kind = kind;
                RemoteAddressLabel = remoteAddressLabel ?? string.Empty;
                HandshakeRttMs = handshakeRttMs;
                ClientInitiated = clientInitiated;
                Client = client;
                Stream = stream;
                _incomingQueue = incomingQueue;
                ConnectedTs = Stopwatch.GetTimestamp();

                ConfigureActiveSocket(client);
                SendWorker = new LocalTcpLoopbackTransport.TcpPeerSendWorker(peerId, client, stream, isLanMode: true);

                _recvThread = new Thread(RecvLoop)
                {
                    IsBackground = true,
                    Name = $"TABCoop.LanTcpRecv.P{peerId}"
                };
                _recvThread.Start();
            }

            private static void ConfigureActiveSocket(TcpClient client)
            {
                try
                {
                    client.NoDelay = true;
                    client.ReceiveBufferSize = 262144;
                    client.ReceiveTimeout = 0;
                    client.SendTimeout = 10000;

                    if (client.Client != null)
                    {
                        client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                        // SIO_KEEPALIVE_VALS: [onoff=1 (4B), keepalivetime=4000ms (4B), keepaliveinterval=1000ms (4B)]
                        byte[] keepAlive = new byte[12];
                        Buffer.BlockCopy(BitConverter.GetBytes(1u), 0, keepAlive, 0, 4);
                        Buffer.BlockCopy(BitConverter.GetBytes(4000u), 0, keepAlive, 4, 4);
                        Buffer.BlockCopy(BitConverter.GetBytes(1000u), 0, keepAlive, 8, 4);
                        client.Client.IOControl(IOControlCode.KeepAliveValues, keepAlive, null);
                    }
                }
                catch { }
            }

            private void RecvLoop()
            {
                byte[] header = new byte[8];
                try
                {
                    while (!Disposed && !RecvFaulted)
                    {
                        if (!ReadExact(Stream, header, 8))
                        {
                            if (!Disposed) RecvFaulted = true;
                            break;
                        }

                        if (header[0] != 0x54 || header[1] != 0x42)
                        {
                            ModLogger.Warn($"[LanTcpUpgrade] Invalid frame magic on P{PeerId} stream; closing.");
                            if (!Disposed) RecvFaulted = true;
                            break;
                        }

                        var pktType = (PacketType)header[2];
                        byte senderId = header[3] != 0 ? header[3] : PeerId;
                        int payloadLen = BitConverter.ToInt32(header, 4);
                        if (payloadLen < 0 || payloadLen > 16 * 1024 * 1024)
                        {
                            ModLogger.Warn($"[LanTcpUpgrade] Invalid payloadLen={payloadLen} on P{PeerId} stream; closing.");
                            if (!Disposed) RecvFaulted = true;
                            break;
                        }

                        byte[] payload = payloadLen > 0 ? new byte[payloadLen] : Array.Empty<byte>();
                        if (payloadLen > 0 && !ReadExact(Stream, payload, payloadLen))
                        {
                            if (!Disposed) RecvFaulted = true;
                            break;
                        }

                        long recvTs = Stopwatch.GetTimestamp();
                        if (pktType == PacketType.PathProbePing && payload.Length >= 9 && LocalPlayerId > 0)
                        {
                            // Echo PathProbePong immediately from the background RX thread so main-thread
                            // game-logic MSPT spikes never inflate LanTcp RTT relative to DirectFastPath UDP.
                            byte[] pongFrame = LocalTcpLoopbackTransport.BuildFrameFromPayload(LocalPlayerId, PacketType.PathProbePong, payload);
                            SendWorker.Enqueue(SendChannel.ReliableCommand, pongFrame);
                            continue;
                        }

                        _incomingQueue.Enqueue(new IncomingTcpPacket
                        {
                            PeerId = PeerId,
                            SenderId = senderId,
                            Type = pktType,
                            Payload = payload,
                            RecvTs = recvTs
                        });
                    }
                }
                catch
                {
                    if (!Disposed)
                        RecvFaulted = true;
                }
            }

            public void Dispose()
            {
                if (Disposed) return;
                Disposed = true;
                TxEnabled = false;
                try { SendWorker?.Dispose(); } catch { }
                try { Stream?.Close(); } catch { }
                try { Client?.Close(); } catch { }
            }
        }

        private sealed class PeerProbeState
        {
            public byte PeerId;
            public readonly List<DirectEndpointCandidate> RemoteCandidates = new List<DirectEndpointCandidate>();
            public long FirstCandidatesRecvTs;
            public long LastProbeStartTs;
            public long RetryCooldownUntilTs;
            public int ProbeInFlight;
            public int ConsecutiveDegradations;
            public bool VirtualLanCircuitBroken;
            public long VirtualLanCircuitBrokenTs;
            public ActiveLanTcpSession Session;
        }

        private readonly bool _isHost;
        private readonly object _stateLock = new object();
        private readonly Dictionary<byte, PeerProbeState> _peers = new Dictionary<byte, PeerProbeState>();
        private readonly List<DirectEndpointCandidate> _localCandidates = new List<DirectEndpointCandidate>();
        private readonly ConcurrentQueue<IncomingTcpPacket> _incomingQueue = new ConcurrentQueue<IncomingTcpPacket>();
        private readonly ConcurrentQueue<DroppedPeerEntry> _droppedPeersQueue = new ConcurrentQueue<DroppedPeerEntry>();

        private TcpListener _listener;
        private bool _isDualMode;
        private int _listenPort;
        private byte _localPlayerId = 1;
        private ulong _localSteamId64;
        private ulong _sessionToken;
        private ulong _lastLocalCandidatesHash;
        private volatile bool _disposed;
        private Thread _acceptThread;

        /// <summary>
        /// Validates (claimedPlayerId, remoteSteamId64) and returns resolved PlayerId (&gt;=1), or 0 if unauthorized.
        /// </summary>
        public Func<byte, ulong, byte> ValidateRemotePeerFunc;

        /// <summary>
        /// Fired when an authenticated LAN/Virtual-LAN TCP session is ready for lossless cutover barrier.
        /// </summary>
        public Action<byte> PeerCutoverNeeded;

        /// <summary>
        /// Fired when local LAN/Virtual-LAN NIC list changes (e.g. player launched ZeroTier/Radmin while in Lobby).
        /// </summary>
        public Action<IReadOnlyList<DirectEndpointCandidate>, ulong> LocalCandidatesUpdated;

        public ulong SessionToken => _sessionToken;
        public int ListenPort => _listenPort;

        public bool HasAnyActivePeer
        {
            get
            {
                lock (_stateLock)
                {
                    foreach (var p in _peers.Values)
                    {
                        if (p.Session != null && !p.Session.Disposed && p.Session.TxEnabled)
                            return true;
                    }
                }
                return false;
            }
        }

        public LanTcpUpgradeManager(bool isHost)
        {
            _isHost = isHost;
            if (isHost)
            {
                byte[] rng = new byte[8];
                using (var crng = System.Security.Cryptography.RandomNumberGenerator.Create())
                    crng.GetBytes(rng);
                _sessionToken = BitConverter.ToUInt64(rng, 0);
                if (_sessionToken == 0) _sessionToken = 0x5441424C414E5443UL;
            }

            StartListenerAndEnumerate();
        }

        public void SetLocalIdentity(byte localPlayerId, ulong localSteamId64)
        {
            _localPlayerId = localPlayerId;
            _localSteamId64 = localSteamId64;
        }

        public List<DirectEndpointCandidate> GetLocalCandidatesSnapshot()
        {
            lock (_stateLock)
                return new List<DirectEndpointCandidate>(_localCandidates);
        }

        public void RefreshLocalCandidatesIfChanged()
        {
            if (_disposed || _listenPort <= 0) return;
            var fresh = DirectFastPathManager.EnumerateLocalNetworkCandidates(_listenPort, _isDualMode, lanAndVirtualLanOnly: true);
            ulong hash = ComputeCandidatesHash(fresh);
            bool changed = false;

            lock (_stateLock)
            {
                if (hash != _lastLocalCandidatesHash)
                {
                    _lastLocalCandidatesHash = hash;
                    _localCandidates.Clear();
                    _localCandidates.AddRange(fresh);
                    changed = true;
                }
            }

            if (changed && fresh.Count > 0)
            {
                ModLogger.Info($"[LanTcpUpgrade] Refreshed local LAN/Virtual-LAN TCP candidates ({fresh.Count}): {string.Join(", ", fresh)}");
                LocalCandidatesUpdated?.Invoke(fresh, _sessionToken);
            }
        }

        /// <summary>True when we hold cached LAN/Virtual-LAN candidates (and the session token) for the peer, i.e. we can re-find it without Steam.</summary>
        public bool HasRemoteCandidates(byte peerId)
        {
            lock (_stateLock)
            {
                return _sessionToken != 0
                    && _peers.TryGetValue(peerId, out var p)
                    && p.RemoteCandidates.Count > 0;
            }
        }

        public bool IsPeerActive(byte peerId)
        {
            lock (_stateLock)
            {
                return _peers.TryGetValue(peerId, out var p)
                    && p.Session != null
                    && !p.Session.Disposed
                    && !p.Session.RecvFaulted
                    && !p.Session.SendWorker.IsFaulted
                    && p.Session.TxEnabled;
            }
        }

        public bool HasCommittedSession(byte peerId)
        {
            lock (_stateLock)
            {
                return _peers.TryGetValue(peerId, out var p)
                    && p.Session != null
                    && !p.Session.Disposed
                    && !p.Session.RecvFaulted
                    && !p.Session.SendWorker.IsFaulted;
            }
        }

        public bool ShouldHoldDirectCutover(byte peerId)
        {
            long nowTs = Stopwatch.GetTimestamp();
            double swToMs = 1000.0 / Stopwatch.Frequency;
            lock (_stateLock)
            {
                if (!_peers.TryGetValue(peerId, out var p)) return false;
                // Only hold DirectFastPath when a true physical LAN (LanIPv4) session is active.
                // Never suppress DirectFastPath when LanTcp is VirtualLan so independent UDP stays hot for multipath & instant failover.
                if (p.Session != null && !p.Session.Disposed && !p.Session.RecvFaulted && !p.Session.SendWorker.IsFaulted)
                    return p.Session.Kind == DirectCandidateKind.LanIPv4;

                bool hasPhysicalLanCand = false;
                for (int i = 0; i < p.RemoteCandidates.Count; i++)
                {
                    if (p.RemoteCandidates[i].Kind == DirectCandidateKind.LanIPv4)
                    {
                        hasPhysicalLanCand = true;
                        break;
                    }
                }
                if (hasPhysicalLanCand && p.FirstCandidatesRecvTs > 0)
                {
                    double sinceRecvMs = (nowTs - p.FirstCandidatesRecvTs) * swToMs;
                    if (sinceRecvMs <= DirectHoldWindowMs)
                        return true;
                }
            }
            return false;
        }

        public bool TryGetPeerActiveKind(byte peerId, out DirectCandidateKind kind)
        {
            kind = DirectCandidateKind.LanIPv4;
            lock (_stateLock)
            {
                if (_peers.TryGetValue(peerId, out var p)
                    && p.Session != null
                    && !p.Session.Disposed
                    && !p.Session.RecvFaulted
                    && !p.Session.SendWorker.IsFaulted
                    && p.Session.TxEnabled)
                {
                    kind = p.Session.Kind;
                    return true;
                }
            }
            return false;
        }

        public bool TryGetPeerHealthInfo(
            byte peerId,
            out DirectCandidateKind kind,
            out double handshakeRttMs,
            out double stallMs,
            out long pendingBulkBytes)
        {
            kind = DirectCandidateKind.LanIPv4;
            handshakeRttMs = -1.0;
            stallMs = 0.0;
            pendingBulkBytes = 0;
            long nowTs = Stopwatch.GetTimestamp();
            lock (_stateLock)
            {
                if (_peers.TryGetValue(peerId, out var p)
                    && p.Session != null
                    && !p.Session.Disposed
                    && !p.Session.RecvFaulted
                    && !p.Session.SendWorker.IsFaulted
                    && p.Session.TxEnabled)
                {
                    kind = p.Session.Kind;
                    handshakeRttMs = p.Session.HandshakeRttMs;
                    stallMs = p.Session.SendWorker.GetCurrentStallMs(nowTs);
                    pendingBulkBytes = p.Session.SendWorker.PendingBulkBytes;
                    return true;
                }
            }
            return false;
        }

        public bool IsPeerVirtualLanDegradedOrBroken(byte peerId)
        {
            lock (_stateLock)
            {
                return _peers.TryGetValue(peerId, out var p)
                    && (p.VirtualLanCircuitBroken || p.ConsecutiveDegradations > 0);
            }
        }

        public bool TryGetPeerDiagnosticCounters(byte peerId, out int strikes, out bool circuitBroken, out double cooldownRemainMs)
        {
            strikes = 0;
            circuitBroken = false;
            cooldownRemainMs = 0.0;
            long nowTs = Stopwatch.GetTimestamp();
            double swToMs = 1000.0 / Stopwatch.Frequency;
            lock (_stateLock)
            {
                if (!_peers.TryGetValue(peerId, out var p)) return false;
                strikes = p.ConsecutiveDegradations;
                circuitBroken = p.VirtualLanCircuitBroken;
                if (p.RetryCooldownUntilTs > nowTs)
                    cooldownRemainMs = (p.RetryCooldownUntilTs - nowTs) * swToMs;
                return true;
            }
        }

        public bool DemotePeerSession(byte peerId, string reason)
        {
            ActiveLanTcpSession toDispose = null;
            long nowTs = Stopwatch.GetTimestamp();
            lock (_stateLock)
            {
                if (!_peers.TryGetValue(peerId, out var p) || p.Session == null)
                    return false;
                toDispose = p.Session;
                long pendingBulk = toDispose.SendWorker.PendingBulkBytes;
                p.Session = null;
                ApplyDegradationPenaltyLocked(p, toDispose.Kind, nowTs, reason ?? "health-degraded");
                _droppedPeersQueue.Enqueue(new DroppedPeerEntry { PeerId = peerId, DroppedBulkBytes = pendingBulk });
            }
            try { toDispose?.Dispose(); } catch { }
            return true;
        }

        private static void ApplyDegradationPenaltyLocked(PeerProbeState p, DirectCandidateKind kind, long nowTs, string reason)
        {
            p.ConsecutiveDegradations++;
            double cooldownSec;
            if (kind == DirectCandidateKind.VirtualLan)
            {
                if (p.ConsecutiveDegradations >= 3)
                {
                    p.VirtualLanCircuitBroken = true;
                    p.VirtualLanCircuitBrokenTs = nowTs;
                    cooldownSec = VirtualLanCircuitBreakProbeWindowMs / 1000.0;
                    ModLogger.Warn($"[LanTcpUpgrade] VirtualLan TCP degraded/dropped for P{p.PeerId} (#{p.ConsecutiveDegradations}: {reason}); tripping VirtualLan circuit-breaker ({cooldownSec:F0}s cool-off).");
                }
                else
                {
                    cooldownSec = p.ConsecutiveDegradations == 1 ? 6.0 : 18.0;
                    ModLogger.Warn($"[LanTcpUpgrade] VirtualLan TCP degraded/dropped for P{p.PeerId} (#{p.ConsecutiveDegradations}: {reason}); backoff cooldown {cooldownSec:F0}s.");
                }
            }
            else
            {
                cooldownSec = p.ConsecutiveDegradations == 1 ? 4.0 : (p.ConsecutiveDegradations == 2 ? 8.0 : 16.0);
                ModLogger.Warn($"[LanTcpUpgrade] Physical LAN TCP dropped for P{p.PeerId} (#{p.ConsecutiveDegradations}: {reason}); backoff cooldown {cooldownSec:F0}s.");
            }
            p.RetryCooldownUntilTs = nowTs + (long)(cooldownSec * Testing.TestHarnessConfig.TimeoutScale * Stopwatch.Frequency);
        }

        private static List<DirectEndpointCandidate> FilterEligibleProbeCandidatesLocked(PeerProbeState p, long nowTs)
        {
            bool suppressVirtualLan = p.VirtualLanCircuitBroken
                && (nowTs - p.VirtualLanCircuitBrokenTs) * 1000.0 / Stopwatch.Frequency < VirtualLanCircuitBreakProbeWindowMs * Testing.TestHarnessConfig.TimeoutScale;
            if (!suppressVirtualLan)
                return new List<DirectEndpointCandidate>(p.RemoteCandidates);

            var filtered = new List<DirectEndpointCandidate>(p.RemoteCandidates.Count);
            for (int i = 0; i < p.RemoteCandidates.Count; i++)
            {
                if (p.RemoteCandidates[i].Kind != DirectCandidateKind.VirtualLan)
                    filtered.Add(p.RemoteCandidates[i]);
            }
            return filtered;
        }

        public bool HasUnconnectedCandidatePeers()
        {
            lock (_stateLock)
            {
                foreach (var p in _peers.Values)
                {
                    if (p.Session == null || p.Session.Disposed || !p.Session.TxEnabled)
                        return true;
                }
            }
            return false;
        }

        public bool TryGetPeerSummary(byte peerId, out string summary, out DirectCandidateKind kind, out double handshakeRttMs, out bool isActive)
        {
            lock (_stateLock)
            {
                if (_peers.TryGetValue(peerId, out var p)
                    && p.Session != null
                    && !p.Session.Disposed
                    && !p.Session.RecvFaulted
                    && !p.Session.SendWorker.IsFaulted
                    && p.Session.TxEnabled)
                {
                    kind = p.Session.Kind;
                    summary = $"LAN TCP ({kind})";
                    handshakeRttMs = p.Session.HandshakeRttMs;
                    isActive = true;
                    return true;
                }
            }
            summary = null;
            kind = DirectCandidateKind.LanIPv4;
            handshakeRttMs = -1.0;
            isActive = false;
            return false;
        }

        public bool TryGetActiveSummary(out string summary, out bool isActive)
        {
            lock (_stateLock)
            {
                foreach (var p in _peers.Values)
                {
                    if (p.Session != null && !p.Session.Disposed && !p.Session.RecvFaulted && !p.Session.SendWorker.IsFaulted && p.Session.TxEnabled)
                    {
                        summary = $"LAN TCP ({p.Session.Kind})";
                        isActive = true;
                        return true;
                    }
                }
            }
            summary = null;
            isActive = false;
            return false;
        }

        public bool TryGetPeerBulkPendingBytes(byte peerId, out long pendingBytes)
        {
            pendingBytes = 0;
            lock (_stateLock)
            {
                if (!_peers.TryGetValue(peerId, out var p) || p.Session == null || p.Session.Disposed || !p.Session.TxEnabled)
                    return false;
                pendingBytes = p.Session.SendWorker.PendingBulkBytes;
                return true;
            }
        }

        public string GetDebugStatsLine()
        {
            lock (_stateLock)
            {
                if (_peers.Count == 0)
                    return $"LanTCP(port={_listenPort}, cands={_localCandidates.Count}, peers=0)";

                var sb = new StringBuilder();
                sb.Append($"LanTCP(port={_listenPort}, cands={_localCandidates.Count}");
                foreach (var kv in _peers)
                {
                    var s = kv.Value.Session;
                    if (s != null && !s.Disposed)
                    {
                        sb.Append($", P{kv.Key}[tx={s.TxEnabled}, {s.Kind}@{s.RemoteAddressLabel}, qBulkKB={s.SendWorker.PendingBulkBytes / 1024}]");
                    }
                    else
                    {
                        sb.Append($", P{kv.Key}[tx=False, remCands={kv.Value.RemoteCandidates.Count}]");
                    }
                }
                sb.Append(')');
                return sb.ToString();
            }
        }

        public void EnableTxAfterBarrier(byte peerId)
        {
            lock (_stateLock)
            {
                if (_peers.TryGetValue(peerId, out var p) && p.Session != null && !p.Session.Disposed)
                {
                    if (!p.Session.TxEnabled)
                    {
                        p.Session.TxEnabled = true;
                        ModLogger.Info($"[LanTcpUpgrade] LAN/Virtual-LAN TCP Fast-Path ACTIVATED for P{peerId} via {p.Session.Kind} ({p.Session.RemoteAddressLabel}, hsRtt={p.Session.HandshakeRttMs:F1}ms)!");
                    }
                }
            }
        }

        public bool TrySendPacket(byte targetPlayerId, SendChannel channel, PacketType type, byte[] payload)
        {
            if (_disposed) return false;
            ActiveLanTcpSession session;
            lock (_stateLock)
            {
                if (!_peers.TryGetValue(targetPlayerId, out var p) || p.Session == null)
                    return false;
                session = p.Session;
            }
            if (session.Disposed || !session.TxEnabled || session.RecvFaulted || session.SendWorker.IsFaulted)
                return false;

            byte[] frame = LocalTcpLoopbackTransport.BuildFrameFromPayload(_localPlayerId, type, payload);
            session.SendWorker.Enqueue(channel, frame);
            return true;
        }

        /// <summary>
        /// Enqueues a control frame (such as LanTcpCutoverSync phase=1 or LanTcp BW probe) directly
        /// onto a committed session even before TxEnabled flips to true.
        /// </summary>
        public bool TrySendCommittedControlPacket(byte targetPlayerId, SendChannel channel, PacketType type, byte[] payload)
        {
            if (_disposed) return false;
            ActiveLanTcpSession session;
            lock (_stateLock)
            {
                if (!_peers.TryGetValue(targetPlayerId, out var p) || p.Session == null)
                    return false;
                session = p.Session;
            }
            if (session.Disposed || session.RecvFaulted || session.SendWorker.IsFaulted)
                return false;

            byte[] frame = LocalTcpLoopbackTransport.BuildFrameFromPayload(_localPlayerId, type, payload);
            session.SendWorker.Enqueue(channel, frame);
            return true;
        }

        public bool TryDequeueIncoming(out IncomingTcpPacket packet)
        {
            return _incomingQueue.TryDequeue(out packet);
        }

        public bool TryDequeueDroppedPeer(out byte peerId)
        {
            return TryDequeueDroppedPeer(out peerId, out _);
        }

        public bool TryDequeueDroppedPeer(out byte peerId, out long droppedBulkBytes)
        {
            if (_droppedPeersQueue.TryDequeue(out var entry))
            {
                peerId = entry.PeerId;
                droppedBulkBytes = entry.DroppedBulkBytes;
                return true;
            }
            peerId = 0;
            droppedBulkBytes = 0;
            return false;
        }

        public void PollHealthAndRetries()
        {
            if (_disposed) return;
            long nowTs = Stopwatch.GetTimestamp();
            double swToMs = 1000.0 / Stopwatch.Frequency;
            List<(byte PeerId, List<DirectEndpointCandidate> Candidates)> probesToLaunch = null;

            lock (_stateLock)
            {
                foreach (var kv in _peers)
                {
                    var p = kv.Value;
                    var s = p.Session;
                    if (s != null)
                    {
                        long pendingBulk = s.SendWorker.PendingBulkBytes;
                        double stallMs = s.TxEnabled ? s.SendWorker.GetCurrentStallMs(nowTs) : 0.0;
                        double stallLimit = ComputeStallDemoteLimitMs(s.Kind, pendingBulk, Testing.TestHarnessConfig.TimeoutScale);
                        bool stalled = stallMs >= stallLimit;
                        if (s.Disposed || s.RecvFaulted || s.SendWorker.IsFaulted || stalled)
                        {
                            string dropReason = stalled
                                ? $"tx-hol-stall({stallMs:F0}ms,bulkKB={pendingBulk / 1024})"
                                : (s.RecvFaulted ? "recv-closed" : "send-faulted");
                            p.Session = null;
                            ApplyDegradationPenaltyLocked(p, s.Kind, nowTs, dropReason);
                            try { s.Dispose(); } catch { }
                            _droppedPeersQueue.Enqueue(new DroppedPeerEntry { PeerId = kv.Key, DroppedBulkBytes = pendingBulk });
                        }
                        else if (p.ConsecutiveDegradations > 0 && s.TxEnabled
                            && (nowTs - s.ConnectedTs) * swToMs >= StableSessionStrikeDecayMs)
                        {
                            p.ConsecutiveDegradations = 0;
                            p.VirtualLanCircuitBroken = false;
                        }
                        continue;
                    }

                    if (p.RemoteCandidates.Count == 0 || _sessionToken == 0 || p.ProbeInFlight != 0)
                        continue;
                    if (nowTs < p.RetryCooldownUntilTs)
                        continue;

                    // Client probes Host immediately; Host waits 1s so Client->Host wins cleanly unless Host inbound TCP is firewalled.
                    if (_isHost && p.FirstCandidatesRecvTs > 0 && (nowTs - p.FirstCandidatesRecvTs) * swToMs < ReverseHostConnectDelayMs)
                        continue;

                    double sinceLastProbeMs = p.LastProbeStartTs > 0 ? (nowTs - p.LastProbeStartTs) * swToMs : double.MaxValue;
                    if (sinceLastProbeMs < 3000.0)
                        continue;

                    var eligible = FilterEligibleProbeCandidatesLocked(p, nowTs);
                    if (eligible.Count == 0)
                        continue;

                    p.LastProbeStartTs = nowTs;
                    p.ProbeInFlight = 1;
                    if (probesToLaunch == null)
                        probesToLaunch = new List<(byte, List<DirectEndpointCandidate>)>(2);
                    probesToLaunch.Add((p.PeerId, eligible));
                }
            }

            if (probesToLaunch != null)
            {
                for (int i = 0; i < probesToLaunch.Count; i++)
                {
                    var item = probesToLaunch[i];
                    ThreadPool.QueueUserWorkItem(_ => RunOutboundProbeAndCommit(item.PeerId, item.Candidates));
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

            long nowTs = Stopwatch.GetTimestamp();
            List<DirectEndpointCandidate> immediateProbeList = null;

            lock (_stateLock)
            {
                if (!_peers.TryGetValue(peerPlayerId, out var peer))
                {
                    peer = new PeerProbeState { PeerId = peerPlayerId };
                    _peers[peerPlayerId] = peer;
                }

                if (peer.FirstCandidatesRecvTs == 0 && candidates.Count > 0)
                    peer.FirstCandidatesRecvTs = nowTs;

                bool addedOrUpgraded = false;
                for (int i = 0; i < candidates.Count; i++)
                {
                    var cand = candidates[i];
                    if (cand?.Address == null || cand.Port <= 0 || cand.Port > 65535) continue;
                    if (cand.Kind != DirectCandidateKind.LanIPv4 && cand.Kind != DirectCandidateKind.VirtualLan)
                        continue;

                    bool exists = false;
                    for (int j = 0; j < peer.RemoteCandidates.Count; j++)
                    {
                        var ex = peer.RemoteCandidates[j];
                        if (ex.Port == cand.Port && ex.Address.Equals(cand.Address))
                        {
                            if (cand.Kind == DirectCandidateKind.VirtualLan && ex.Kind != DirectCandidateKind.LanIPv4)
                            {
                                ex.Kind = cand.Kind;
                                addedOrUpgraded = true;
                            }
                            exists = true;
                            break;
                        }
                    }
                    if (!exists)
                    {
                        peer.RemoteCandidates.Add(cand);
                        addedOrUpgraded = true;
                    }
                }

                if (addedOrUpgraded && peer.RemoteCandidates.Count > 0)
                {
                    ModLogger.Info($"[LanTcpUpgrade] Registered {peer.RemoteCandidates.Count} LAN/Virtual-LAN TCP candidate(s) for P{peerPlayerId}: {string.Join(", ", peer.RemoteCandidates)}");
                }

                // Client immediately probes Host's LAN/Virtual-LAN TCP listener on first candidate arrival.
                if (!_isHost
                    && _sessionToken != 0
                    && peer.Session == null
                    && peer.ProbeInFlight == 0
                    && nowTs >= peer.RetryCooldownUntilTs
                    && peer.RemoteCandidates.Count > 0)
                {
                    var eligible = FilterEligibleProbeCandidatesLocked(peer, nowTs);
                    if (eligible.Count > 0)
                    {
                        peer.LastProbeStartTs = nowTs;
                        peer.ProbeInFlight = 1;
                        immediateProbeList = eligible;
                    }
                }
            }

            if (immediateProbeList != null)
            {
                ThreadPool.QueueUserWorkItem(_ => RunOutboundProbeAndCommit(peerPlayerId, immediateProbeList));
            }
        }

        public void RemovePeer(byte peerId)
        {
            ActiveLanTcpSession old = null;
            lock (_stateLock)
            {
                if (_peers.TryGetValue(peerId, out var p))
                {
                    old = p.Session;
                    _peers.Remove(peerId);
                }
                _lastProbeFailLogTs.Remove(peerId);
            }
            try { old?.Dispose(); } catch { }
        }

        public void ResetCircuitBreakersForLobby(byte onlyPeerId = 0)
        {
            lock (_stateLock)
            {
                foreach (var kv in _peers)
                {
                    if (onlyPeerId != 0 && kv.Key != onlyPeerId) continue;
                    var p = kv.Value;
                    p.VirtualLanCircuitBroken = false;
                    p.VirtualLanCircuitBrokenTs = 0;
                    p.ConsecutiveDegradations = 0;
                    p.RetryCooldownUntilTs = 0;
                    _lastProbeFailLogTs.Remove(kv.Key);
                }
            }
        }

        private void StartListenerAndEnumerate()
        {
            try
            {
                int preferredPort = _isHost ? LocalTcpLoopbackTransport.DefaultPort : 0;
                if (!TryBindListener(preferredPort, out _listener, out _isDualMode) && preferredPort != 0)
                {
                    TryBindListener(0, out _listener, out _isDualMode);
                }

                if (_listener == null)
                {
                    ModLogger.Warn("[LanTcpUpgrade] Could not bind TCP listener (DirectFastPath / Steam P2P stays active).");
                    return;
                }

                _listenPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
                DirectFastPathManager.LogNetworkAdapterDiagnostics(_isHost ? "LanTcp-Host" : "LanTcp-Client");
                var cands = DirectFastPathManager.EnumerateLocalNetworkCandidates(_listenPort, _isDualMode, lanAndVirtualLanOnly: true);
                lock (_stateLock)
                {
                    _localCandidates.Clear();
                    _localCandidates.AddRange(cands);
                    _lastLocalCandidatesHash = ComputeCandidatesHash(cands);
                }

                _acceptThread = new Thread(AcceptLoop)
                {
                    IsBackground = true,
                    Name = "TABCoop.LanTcpAccept"
                };
                _acceptThread.Start();

                ModLogger.Info($"[LanTcpUpgrade] Listening DualMode={_isDualMode} TCP port={_listenPort}, localLanCandidates={cands.Count}");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LanTcpUpgrade] Listener startup skipped: {ex.Message}");
            }
        }

        private static bool TryBindListener(int port, out TcpListener listener, out bool dualMode)
        {
            listener = null;
            dualMode = false;
            try
            {
                var dual = new TcpListener(IPAddress.IPv6Any, port);
                dual.Server.DualMode = true;
                dual.Start();
                listener = dual;
                dualMode = true;
                return true;
            }
            catch
            {
                try { listener?.Stop(); } catch { }
                listener = null;
            }

            try
            {
                var v4 = new TcpListener(IPAddress.Any, port);
                v4.Start();
                listener = v4;
                dualMode = false;
                return true;
            }
            catch
            {
                try { listener?.Stop(); } catch { }
                listener = null;
                return false;
            }
        }

        private void AcceptLoop()
        {
            while (!_disposed && _listener != null)
            {
                TcpClient client = null;
                try
                {
                    client = _listener.AcceptTcpClient();
                    if (_disposed)
                    {
                        try { client.Close(); } catch { }
                        break;
                    }
                    var captured = client;
                    ThreadPool.QueueUserWorkItem(_ => HandleInboundHandshake(captured));
                }
                catch
                {
                    try { client?.Close(); } catch { }
                    if (_disposed) break;
                }
            }
        }

        private void HandleInboundHandshake(TcpClient client)
        {
            NetworkStream stream = null;
            bool promoted = false;
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = ProbeHandshakeTimeoutMs;
                client.SendTimeout = ProbeHandshakeTimeoutMs;
                stream = client.GetStream();

                byte[] probeBuf = new byte[26];
                if (!ReadExact(stream, probeBuf, 26)) return;
                if (probeBuf[0] != MagicProbe[0] || probeBuf[1] != MagicProbe[1]
                    || probeBuf[2] != MagicProbe[2] || probeBuf[3] != MagicProbe[3])
                {
                    return;
                }

                ulong token = BitConverter.ToUInt64(probeBuf, 4);
                byte claimedPeerId = probeBuf[12];
                ulong remoteSteamId64 = BitConverter.ToUInt64(probeBuf, 14);
                var candKind = (DirectCandidateKind)probeBuf[22];
                bool initiatorIsHost = probeBuf[23] != 0;

                byte resolvedPeerId = 0;
                if (!_disposed && _sessionToken != 0 && token == _sessionToken)
                {
                    var validator = ValidateRemotePeerFunc;
                    resolvedPeerId = validator != null ? validator(claimedPeerId, remoteSteamId64) : claimedPeerId;
                }

                byte[] probeAck = new byte[16];
                Buffer.BlockCopy(MagicProbeAck, 0, probeAck, 0, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(_sessionToken), 0, probeAck, 4, 8);
                probeAck[12] = _localPlayerId;
                probeAck[13] = (byte)(resolvedPeerId != 0 ? 1 : 0);
                stream.Write(probeAck, 0, probeAck.Length);
                stream.Flush();

                if (resolvedPeerId == 0)
                    return;

                // Wait for winner commit ('TBLC') if the initiator selected this candidate socket
                client.ReceiveTimeout = ProbeHandshakeTimeoutMs + SiblingRaceGraceMs + 400;
                byte[] commitBuf = new byte[8];
                if (!ReadExact(stream, commitBuf, 8)) return;
                if (commitBuf[0] != MagicCommit[0] || commitBuf[1] != MagicCommit[1]
                    || commitBuf[2] != MagicCommit[2] || commitBuf[3] != MagicCommit[3])
                {
                    return;
                }

                var chosenKind = (DirectCandidateKind)commitBuf[4];
                if (chosenKind != DirectCandidateKind.LanIPv4 && chosenKind != DirectCandidateKind.VirtualLan)
                    chosenKind = candKind;

                bool clientInitiated = !initiatorIsHost;
                string remoteLabel = FormatRemoteEndpoint(client);
                bool accepted = !IsInboundVirtualLanBlockedByCircuitBreaker(resolvedPeerId, chosenKind)
                    && TryInstallCommittedSession(
                        resolvedPeerId,
                        chosenKind,
                        remoteLabel,
                        handshakeRttMs: 0.0,
                        clientInitiated: clientInitiated,
                        client: client,
                        stream: stream);

                byte[] commitAck = new byte[8];
                Buffer.BlockCopy(MagicCommitAck, 0, commitAck, 0, 4);
                commitAck[4] = (byte)(accepted ? 1 : 0);
                stream.Write(commitAck, 0, commitAck.Length);
                stream.Flush();

                if (accepted)
                {
                    promoted = true;
                    PeerCutoverNeeded?.Invoke(resolvedPeerId);
                }
            }
            catch
            {
            }
            finally
            {
                if (!promoted)
                {
                    try { stream?.Close(); } catch { }
                    try { client?.Close(); } catch { }
                }
            }
        }

        private sealed class ProbeOutcome
        {
            public DirectEndpointCandidate Candidate;
            public TcpClient Client;
            public NetworkStream Stream;
            public double RttMs;
            public double Score;
        }

        private void RunOutboundProbeAndCommit(byte targetPeerId, List<DirectEndpointCandidate> candidates)
        {
            var sync = new object();
            var openOutcomes = new List<ProbeOutcome>();
            var failReasons = new List<string>();
            ProbeOutcome promotedOutcome = null;
            bool selectionClosed = false;
            try
            {
                if (_disposed || _sessionToken == 0 || candidates == null || candidates.Count == 0)
                    return;
                if (HasCommittedSession(targetPeerId))
                    return;

                int maxCands = Math.Min(12, candidates.Count);
                int remaining = maxCands;
                long firstSuccessTs = 0;
                var wake = new ManualResetEvent(false);

                for (int i = 0; i < maxCands; i++)
                {
                    var cand = candidates[i];
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        TcpClient tcp = null;
                        NetworkStream ns = null;
                        bool kept = false;
                        string why = "aborted";
                        try
                        {
                            if (_disposed || cand?.Address == null) return;
                            tcp = new TcpClient(cand.Address.AddressFamily) { NoDelay = true };
                            var iar = tcp.BeginConnect(cand.Address, cand.Port, null, null);
                            if (!iar.AsyncWaitHandle.WaitOne(ProbeConnectTimeoutMs))
                            {
                                why = "connect-timeout(port blocked or address unreachable)";
                                try { iar.AsyncWaitHandle.Close(); } catch { }
                                return;
                            }
                            tcp.EndConnect(iar);
                            try { iar.AsyncWaitHandle.Close(); } catch { }

                            tcp.ReceiveTimeout = ProbeHandshakeTimeoutMs;
                            tcp.SendTimeout = ProbeHandshakeTimeoutMs;
                            ns = tcp.GetStream();

                            long t0 = Stopwatch.GetTimestamp();
                            byte[] probe = new byte[26];
                            Buffer.BlockCopy(MagicProbe, 0, probe, 0, 4);
                            Buffer.BlockCopy(BitConverter.GetBytes(_sessionToken), 0, probe, 4, 8);
                            probe[12] = _localPlayerId;
                            probe[13] = targetPeerId;
                            Buffer.BlockCopy(BitConverter.GetBytes(_localSteamId64), 0, probe, 14, 8);
                            probe[22] = (byte)cand.Kind;
                            probe[23] = (byte)(_isHost ? 1 : 0);
                            ns.Write(probe, 0, probe.Length);
                            ns.Flush();

                            byte[] ack = new byte[16];
                            if (!ReadExact(ns, ack, 16)) { why = "no-probe-ack(peer silent or closed)"; return; }
                            if (ack[0] != MagicProbeAck[0] || ack[1] != MagicProbeAck[1]
                                || ack[2] != MagicProbeAck[2] || ack[3] != MagicProbeAck[3])
                            {
                                why = "bad-ack-magic";
                                return;
                            }
                            ulong ackToken = BitConverter.ToUInt64(ack, 4);
                            if (ackToken != _sessionToken || ack[13] != 1)
                            {
                                why = ackToken != _sessionToken ? "session-token-mismatch" : "identity-rejected-by-peer";
                                return;
                            }

                            double rttMs = Math.Max(0.1, (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
                            double score = rttMs + (cand.Kind == DirectCandidateKind.LanIPv4 ? 0.0 : 4.0);

                            lock (sync)
                            {
                                if (!selectionClosed)
                                {
                                    openOutcomes.Add(new ProbeOutcome
                                    {
                                        Candidate = cand,
                                        Client = tcp,
                                        Stream = ns,
                                        RttMs = rttMs,
                                        Score = score
                                    });
                                    kept = true;
                                    if (firstSuccessTs == 0)
                                        firstSuccessTs = Stopwatch.GetTimestamp();
                                    try { wake.Set(); } catch { }
                                }
                            }
                        }
                        catch (Exception probeEx)
                        {
                            why = $"{probeEx.GetType().Name}: {probeEx.Message}";
                        }
                        finally
                        {
                            if (!kept)
                            {
                                lock (sync)
                                    failReasons.Add($"{cand?.Kind}:{cand?.Address}:{cand?.Port}={why}");
                                try { ns?.Close(); } catch { }
                                try { tcp?.Close(); } catch { }
                            }
                            bool disposeWake = false;
                            lock (sync)
                            {
                                remaining--;
                                if (remaining <= 0)
                                {
                                    if (selectionClosed)
                                        disposeWake = true;
                                    else
                                        try { wake.Set(); } catch { }
                                }
                            }
                            if (disposeWake)
                                try { wake.Close(); } catch { }
                        }
                    });
                }

                long startWait = Stopwatch.GetTimestamp();
                double swToMs = 1000.0 / Stopwatch.Frequency;
                while (!_disposed)
                {
                    bool done;
                    long firstTs;
                    lock (sync)
                    {
                        done = remaining <= 0;
                        firstTs = firstSuccessTs;
                    }
                    if (done) break;

                    if (firstTs > 0)
                    {
                        double sinceFirst = (Stopwatch.GetTimestamp() - firstTs) * swToMs;
                        if (sinceFirst >= SiblingRaceGraceMs)
                            break;
                        wake.Reset();
                        wake.WaitOne(Math.Max(5, (int)(SiblingRaceGraceMs - sinceFirst)));
                    }
                    else
                    {
                        double totalElapsed = (Stopwatch.GetTimestamp() - startWait) * swToMs;
                        int budget = (ProbeConnectTimeoutMs + ProbeHandshakeTimeoutMs) - (int)totalElapsed;
                        if (budget <= 0) break;
                        wake.Reset();
                        wake.WaitOne(Math.Min(100, budget));
                    }
                }

                List<ProbeOutcome> candidatesByBest = null;
                bool disposeWakeNow = false;
                lock (sync)
                {
                    selectionClosed = true;
                    if (remaining <= 0)
                        disposeWakeNow = true;
                    if (openOutcomes.Count > 0)
                        candidatesByBest = new List<ProbeOutcome>(openOutcomes);
                }
                if (disposeWakeNow)
                    try { wake.Close(); } catch { }
                if (candidatesByBest == null || candidatesByBest.Count == 0)
                {
                    LogProbeFailure(targetPeerId, candidates, failReasons, sync);
                    return;
                }

                candidatesByBest.Sort((a, b) => a.Score.CompareTo(b.Score));

                for (int i = 0; i < candidatesByBest.Count && !_disposed; i++)
                {
                    var candOut = candidatesByBest[i];
                    try
                    {
                        byte[] commit = new byte[8];
                        Buffer.BlockCopy(MagicCommit, 0, commit, 0, 4);
                        commit[4] = (byte)candOut.Candidate.Kind;
                        candOut.Stream.Write(commit, 0, commit.Length);
                        candOut.Stream.Flush();

                        byte[] commitAck = new byte[8];
                        if (!ReadExact(candOut.Stream, commitAck, 8)) continue;
                        if (commitAck[0] != MagicCommitAck[0] || commitAck[1] != MagicCommitAck[1]
                            || commitAck[2] != MagicCommitAck[2] || commitAck[3] != MagicCommitAck[3]
                            || commitAck[4] != 1)
                        {
                            continue;
                        }

                        string remoteLabel = $"{candOut.Candidate.Address}:{candOut.Candidate.Port}";
                        bool installed = TryInstallCommittedSession(
                            targetPeerId,
                            candOut.Candidate.Kind,
                            remoteLabel,
                            candOut.RttMs,
                            clientInitiated: !_isHost,
                            client: candOut.Client,
                            stream: candOut.Stream);
                        if (installed)
                        {
                            promotedOutcome = candOut;
                            PeerCutoverNeeded?.Invoke(targetPeerId);
                            break;
                        }
                    }
                    catch
                    {
                    }
                }
            }
            finally
            {
                lock (_stateLock)
                {
                    if (_peers.TryGetValue(targetPeerId, out var p))
                        p.ProbeInFlight = 0;
                }

                lock (sync)
                {
                    selectionClosed = true;
                    for (int i = 0; i < openOutcomes.Count; i++)
                    {
                        var o = openOutcomes[i];
                        if (ReferenceEquals(o, promotedOutcome)) continue;
                        try { o.Stream?.Close(); } catch { }
                        try { o.Client?.Close(); } catch { }
                    }
                }
            }
        }

        private readonly Dictionary<byte, long> _lastProbeFailLogTs = new Dictionary<byte, long>();

        private void LogProbeFailure(byte peerId, List<DirectEndpointCandidate> candidates, List<string> failReasons, object sync)
        {
            try
            {
                long nowTs = Stopwatch.GetTimestamp();
                if (_lastProbeFailLogTs.TryGetValue(peerId, out long last)
                    && (nowTs - last) * 1000.0 / Stopwatch.Frequency < 30000.0)
                    return;
                _lastProbeFailLogTs[peerId] = nowTs;
                string reasons;
                lock (sync)
                    reasons = failReasons.Count > 0 ? string.Join(" | ", failReasons) : "probes still pending";
                ModLogger.Info($"[LanTcpUpgrade] Probe to P{peerId} failed on all {Math.Min(12, candidates?.Count ?? 0)} candidate(s): {reasons}");
            }
            catch { }
        }

        private bool IsInboundVirtualLanBlockedByCircuitBreaker(byte peerId, DirectCandidateKind kind)
        {
            if (kind != DirectCandidateKind.VirtualLan) return false;
            long nowTs = Stopwatch.GetTimestamp();
            lock (_stateLock)
            {
                if (!_peers.TryGetValue(peerId, out var p) || !p.VirtualLanCircuitBroken)
                    return false;
                double ageMs = (nowTs - p.VirtualLanCircuitBrokenTs) * 1000.0 / Stopwatch.Frequency;
                return ageMs < VirtualLanCircuitBreakProbeWindowMs * Testing.TestHarnessConfig.TimeoutScale;
            }
        }

        private bool TryInstallCommittedSession(
            byte peerId,
            DirectCandidateKind kind,
            string remoteLabel,
            double handshakeRttMs,
            bool clientInitiated,
            TcpClient client,
            NetworkStream stream)
        {
            if (_disposed || peerId == 0) return false;
            ActiveLanTcpSession replaced = null;

            lock (_stateLock)
            {
                if (_disposed) return false;
                if (!_peers.TryGetValue(peerId, out var peer))
                {
                    peer = new PeerProbeState { PeerId = peerId };
                    _peers[peerId] = peer;
                }

                var existing = peer.Session;
                if (existing != null && !existing.Disposed && !existing.RecvFaulted && !existing.SendWorker.IsFaulted)
                {
                    // Deterministic tie-breaker: Client-initiated TCP session always wins over a simultaneous Host reverse connect.
                    if (!clientInitiated && existing.ClientInitiated)
                        return false;
                    if (existing.TxEnabled)
                        return false;
                    replaced = existing;
                }

                peer.Session = new ActiveLanTcpSession(
                    peerId,
                    _localPlayerId,
                    kind,
                    remoteLabel,
                    handshakeRttMs,
                    clientInitiated,
                    client,
                    stream,
                    _incomingQueue);
                ModLogger.Info($"[LanTcpUpgrade] Established LAN/Virtual-LAN TCP stream with P{peerId} via {kind} ({remoteLabel}, rtt={handshakeRttMs:F1}ms, clientInit={clientInitiated}). Signaling cutover barrier...");
            }

            try { replaced?.Dispose(); } catch { }
            return true;
        }

        private static string FormatRemoteEndpoint(TcpClient client)
        {
            try
            {
                if (client?.Client?.RemoteEndPoint is IPEndPoint ep)
                {
                    IPAddress ip = ep.Address;
                    if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
                    return $"{ip}:{ep.Port}";
                }
            }
            catch { }
            return "remote";
        }

        private static bool ReadExact(NetworkStream stream, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int n = stream.Read(buffer, offset, count - offset);
                if (n <= 0) return false;
                offset += n;
            }
            return true;
        }

        private static ulong ComputeCandidatesHash(IList<DirectEndpointCandidate> list)
        {
            ulong hash = 14695981039346656037UL;
            if (list == null) return hash;
            for (int i = 0; i < list.Count; i++)
            {
                var c = list[i];
                if (c?.Address == null) continue;
                hash ^= (ulong)c.Kind; hash *= 1099511628211UL;
                byte[] addr = c.Address.GetAddressBytes();
                for (int j = 0; j < addr.Length; j++) { hash ^= addr[j]; hash *= 1099511628211UL; }
                hash ^= (ulong)(uint)c.Port; hash *= 1099511628211UL;
            }
            return hash;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try { _listener?.Stop(); } catch { }
            _listener = null;

            var sessions = new List<ActiveLanTcpSession>();
            lock (_stateLock)
            {
                foreach (var p in _peers.Values)
                {
                    if (p.Session != null)
                        sessions.Add(p.Session);
                }
                _peers.Clear();
                _localCandidates.Clear();
            }

            for (int i = 0; i < sessions.Count; i++)
            {
                try { sessions[i].Dispose(); } catch { }
            }
        }
    }
}
