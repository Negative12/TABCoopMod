using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using DXVision;
using Steamworks;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Localization;

namespace TABCoopMod.Networking
{
    public enum SendChannel : byte
    {
        ReliableOrdered = 0,     // Bulk reliable (snapshots, PosDriftSync, checksums)
        UnreliableSequenced = 1, // Unreliable low-latency (ally cursor/camera, RTT probe)
        ReliableCommand = 2      // High-priority reliable commands (inputs, turns, lobby, session control)
    }

    public enum PacketType : byte
    {
        HandshakeRequest = 0x01,
        HandshakeAccept = 0x02,
        LobbyProbe = 0x06,
        LobbyProbeAck = 0x07,
        LobbyRosterSync = 0x08,
        ClientReadyState = 0x09,
        LobbyHostNotice = 0x0A,
        LobbySeatSwapRequest = 0x0E,
        PeerDisconnectNotice = 0x0F,
        DirectEndpointExchange = 0x0B,
        DirectCutoverSync = 0x0C,
        DirectFallbackBatch = 0x0D,
        SnapshotBegin = 0x10,
        SnapshotChunk = 0x11,
        SnapshotLoadedAck = 0x12,
        SessionStart = 0x13,
        JoinRejected = 0x14,
        SnapshotChunkRequest = 0x15,
        BandwidthProbeChunk = 0x16,
        BandwidthProbeAck = 0x17,
        LanTcpEndpointExchange = 0x18,
        LanTcpCutoverSync = 0x19,
        CampaignHubSnapshot = 0x1A,
        CampaignHubAction = 0x1B,
        CampaignHubCamera = 0x1C,
        CustomLevelAssetBundle = 0x1D,
        CustomLevelAssetChunk = 0x1E,
        CustomLevelAssetPreflight = 0x1F,
        ClientInputReport = 0x20,
        TurnInputBroadcast = 0x21,
        HostPauseKeepalive = 0x22,
        LevelEnded = 0x23,
        SymmetricTurnInput = 0x24,
        PauseSyncControl = 0x25,
        TurnInputGapRequest = 0x26,
        StateChecksumReport = 0x30,
        DesyncDetectedAlert = 0x31,
        PosDriftSyncChunk = 0x32,
        PosDriftStatsReport = 0x33,
        StateChecksumDetailRequest = 0x34,
        StateChecksumDetailResponse = 0x35,
        ManualResyncRequest = 0x36,
        ZombieMidpointSync = 0x37,
        FactionUnitPosSync = 0x38,
        ClientZombieKill = 0x39,
        L2ManualResyncAdvisory = 0x3A,
        HostBossFastSync = 0x3B,
        MultipathCmdEnvelope = 0x3C,
        WorldSpawnTriggerNotify = 0x3D,
        SnapshotStatusReport = 0x3E,
        AllyCursorAndCamera = 0x40,
        TacticalPing = 0x41,
        RttPing = 0x42,
        RttPong = 0x43,
        PathProbePing = 0x44,
        PathProbePong = 0x45,
        PeerRuntimeEnvReport = 0x46
    }

    public struct PeerConnectionDiag
    {
        public byte PlayerId;
        public bool IsDirectUdp;
        public string PathSummary;
        public double DirectRttMs;
        public string BulkPathSummary;
        public uint BulkKbps;
    }

    public interface ITransportDiagnostics
    {
        bool IsDirectConnected { get; }
        string ActivePathSummary { get; }
        double ActiveDirectRttMs { get; }
        string GetDebugStatsLine();
        bool TryGetPeerDiagnostics(byte peerPlayerId, out PeerConnectionDiag diag);
        bool TryGetPeerOutboundBulkPendingBytes(byte peerPlayerId, out long pendingBytes);
        bool IsSnapshotPeerOrderedStream(byte peerPlayerId);
    }

    public sealed class PeerInfo
    {
        public byte PlayerId { get; set; }
        /// <summary>1-based in-game faction/seat slot (1=Blue, 2=Green, 3=Orange). Defaults to PlayerId when 0.</summary>
        public byte FactionSlot { get; set; }
        public byte EffectiveFactionSlot => (byte)(FactionSlot >= 1 && FactionSlot <= 3 ? FactionSlot : PlayerId);
        public string PlayerName { get; set; } = string.Empty;
        public ulong SteamId64 { get; set; }
        public bool IsReady { get; set; }
        // True when a LAN client joined via loopback/private address. Host uses this to
        // skip WAN-sized adaptive input delay for genuinely local sessions.
        public bool IsLocalOrPrivateLan { get; set; }
    }

    public sealed class LocalProbeResult
    {
        public bool IsOnline { get; set; }
        public int PlayerCount { get; set; }
        public int MaxPlayers { get; set; }
        public byte RoomPhase { get; set; }
        public string HostName { get; set; } = string.Empty;
        public string ConnectedAddress { get; set; } = string.Empty;
        public string VersionTag { get; set; } = string.Empty;
        public ulong RoomInstanceId { get; set; }
        public bool IsLanMode { get; set; }
        public byte GameMode { get; set; }
        public double RttMs { get; set; } = -1.0;
    }

    public interface INetworkTransport : IDisposable
    {
        bool IsActive { get; }
        bool IsHost { get; }
        byte LocalPlayerId { get; }
        IReadOnlyList<PeerInfo> ConnectedPeers { get; }

        event Action<byte, PacketType, BinaryReader> OnPacketReceived;
        event Action<PeerInfo> OnPeerConnected;
        event Action<byte> OnPeerDisconnected;
        event Action<string, string, string> OnVersionMismatch;

        void StartHost(int maxPlayers = 3);
        void ConnectToHost(string targetAddressOrSteamId);
        void SendToPeer(byte targetPlayerId, SendChannel channel, PacketType type, Action<BinaryWriter> writePayload);
        void Broadcast(SendChannel channel, PacketType type, Action<BinaryWriter> writePayload);
        void PollEvents();
        void SyncPeers(IEnumerable<PeerInfo> peers);
        void DisconnectPeer(byte playerId);
        void OnReturningToLobby();
    }

    internal enum TcpRxFeedStatus
    {
        NeedMoreData = 0,
        FrameReady = 1,
        InvalidFrame = 2,
        EndOfStream = 3
    }

    /// <summary>
    /// Incremental non-blocking TCP frame reassembler for 8-byte 'TB' headers and variable payloads.
    /// Reads only up to currently available bytes per poll tick so partial TCP segments can never
    /// stall the game main thread waiting synchronously inside NetworkStream.Read.
    /// </summary>
    internal sealed class TcpRxFrameBuffer
    {
        public const int HeaderSize = 8;
        public const int MaxPayloadBytes = 16 * 1024 * 1024;

        private readonly byte[] _header = new byte[HeaderSize];
        private int _headerOffset;
        private byte[] _payload;
        private int _payloadOffset;
        private int _payloadLength = -1;
        private PacketType _pktType;
        private byte _senderId;
        private string _lastError = string.Empty;

        public string LastError => _lastError;
        public bool HasPartialFrame => _headerOffset > 0;

        public void Reset()
        {
            _headerOffset = 0;
            _payload = null;
            _payloadOffset = 0;
            _payloadLength = -1;
            _pktType = 0;
            _senderId = 0;
            _lastError = string.Empty;
        }

        public TcpRxFeedStatus TryReadNextFrame(
            Socket socket,
            NetworkStream stream,
            byte defaultSenderId,
            out byte senderId,
            out PacketType pktType,
            out byte[] payload)
        {
            if (socket == null || stream == null)
            {
                senderId = 0;
                pktType = 0;
                payload = null;
                _lastError = "Socket or NetworkStream is null.";
                return TcpRxFeedStatus.EndOfStream;
            }

            return FeedAvailable(
                (buf, off, count) => stream.Read(buf, off, count),
                () => socket.Available,
                defaultSenderId,
                out senderId,
                out pktType,
                out payload);
        }

        internal TcpRxFeedStatus FeedAvailable(
            Func<byte[], int, int, int> readChunk,
            Func<int> getAvailableBytes,
            byte defaultSenderId,
            out byte senderId,
            out PacketType pktType,
            out byte[] payload)
        {
            senderId = 0;
            pktType = 0;
            payload = null;

            while (_headerOffset < HeaderSize)
            {
                int avail = getAvailableBytes();
                if (avail <= 0)
                    return TcpRxFeedStatus.NeedMoreData;

                int toRead = Math.Min(HeaderSize - _headerOffset, avail);
                int n = readChunk(_header, _headerOffset, toRead);
                if (n <= 0)
                    return TcpRxFeedStatus.EndOfStream;

                _headerOffset += n;
                if (_headerOffset == HeaderSize)
                {
                    if (_header[0] != 0x54 || _header[1] != 0x42)
                    {
                        _lastError = $"Invalid frame magic: 0x{_header[0]:X2} 0x{_header[1]:X2}";
                        return TcpRxFeedStatus.InvalidFrame;
                    }

                    _pktType = (PacketType)_header[2];
                    _senderId = _header[3] != 0 ? _header[3] : defaultSenderId;
                    _payloadLength = BitConverter.ToInt32(_header, 4);

                    if (_payloadLength < 0 || _payloadLength > MaxPayloadBytes)
                    {
                        _lastError = $"Invalid frame payload length: {_payloadLength}";
                        return TcpRxFeedStatus.InvalidFrame;
                    }

                    if (_payloadLength == 0)
                    {
                        senderId = _senderId;
                        pktType = _pktType;
                        payload = Array.Empty<byte>();
                        Reset();
                        return TcpRxFeedStatus.FrameReady;
                    }

                    _payload = new byte[_payloadLength];
                    _payloadOffset = 0;
                }
            }

            while (_payloadOffset < _payloadLength)
            {
                int avail = getAvailableBytes();
                if (avail <= 0)
                    return TcpRxFeedStatus.NeedMoreData;

                int toRead = Math.Min(_payloadLength - _payloadOffset, avail);
                int n = readChunk(_payload, _payloadOffset, toRead);
                if (n <= 0)
                    return TcpRxFeedStatus.EndOfStream;

                _payloadOffset += n;
            }

            senderId = _senderId;
            pktType = _pktType;
            payload = _payload;
            Reset();
            return TcpRxFeedStatus.FrameReady;
        }
    }

    /// <summary>
    /// Local TCP Loopback Transport (127.0.0.1:27099) for AI Agent automated dual-instance testing
    /// and local multi-window debugging without Steam Lobby overhead.
    /// </summary>
    public sealed class LocalTcpLoopbackTransport : INetworkTransport, ITransportDiagnostics
    {
        public const int DefaultPort = 27099;

        internal sealed class TcpPeerSendWorker : IDisposable
        {
            private const int BulkWriteSliceBytes = 16 * 1024;
            private const int MaxUnreliableBacklogWhenBulkActive = 8;

            public readonly byte PeerId;
            public readonly TcpClient Client;
            public readonly NetworkStream Stream;
            public readonly TcpRxFrameBuffer RxBuffer;

            private readonly object _sync = new object();
            private readonly Queue<byte[]> _cmdQueue = new Queue<byte[]>(16);
            private readonly Queue<byte[]> _unrelQueue = new Queue<byte[]>(16);
            private readonly Queue<byte[]> _bulkQueue = new Queue<byte[]>(64);
            private readonly Thread _thread;
            private readonly int _testBulkLimitBps;
            private readonly int _testStallMs;
            private readonly int _testStallPeriodMs;
            private readonly int _testDropAfterMs;
            private readonly long _workerStartTs;
            private long _lastTestStallTs;
            private long _activeWriteStartTs;
            private long _oldestCmdEnqueueTs;
            private long _pendingBulkBytes;
            private volatile bool _disposed;
            private volatile bool _faulted;

            public long PendingBulkBytes => Math.Max(0L, Interlocked.Read(ref _pendingBulkBytes));
            public bool IsFaulted => _faulted;
            public bool IsDisposed => _disposed;

            public double GetCurrentStallMs(long nowTs)
            {
                if (_disposed || _faulted) return 0.0;
                double swToMs = 1000.0 / Stopwatch.Frequency;
                long writeStart = Interlocked.Read(ref _activeWriteStartTs);
                double writeMs = writeStart > 0 ? Math.Max(0.0, (nowTs - writeStart) * swToMs) : 0.0;
                long cmdStart = Interlocked.Read(ref _oldestCmdEnqueueTs);
                double cmdMs = cmdStart > 0 ? Math.Max(0.0, (nowTs - cmdStart) * swToMs) : 0.0;
                return Math.Max(writeMs, cmdMs);
            }

            public TcpPeerSendWorker(byte peerId, TcpClient client, NetworkStream stream, bool isLanMode, TcpRxFrameBuffer rxBuffer = null)
            {
                PeerId = peerId;
                Client = client;
                Stream = stream;
                RxBuffer = rxBuffer ?? new TcpRxFrameBuffer();
                _workerStartTs = Stopwatch.GetTimestamp();
                if (int.TryParse(Environment.GetEnvironmentVariable("TABCOOP_TEST_TCP_BULK_KBPS"), out int limitKbps) && limitKbps > 0)
                    _testBulkLimitBps = limitKbps * 1024;
                ParseVlanDegradeTestConfig(isLanMode, out _testStallMs, out _testStallPeriodMs, out _testDropAfterMs);
                try
                {
                    Client.NoDelay = true;
                    // Cap OS send buffer on LAN/tunnel sockets so multi-megabyte snapshot streams do not
                    // hide inside kernel buffers and starve ReliableCommand interleaving or progress UI.
                    Client.SendBufferSize = (isLanMode || _testBulkLimitBps > 0) ? 65536 : 262144;
                }
                catch { }

                _thread = new Thread(SendLoop)
                {
                    IsBackground = true,
                    Name = $"TABCoop.TcpSend.P{peerId}"
                };
                _thread.Start();
            }

            public void Enqueue(SendChannel channel, byte[] frame)
            {
                if (_disposed || _faulted || frame == null || frame.Length == 0) return;

                lock (_sync)
                {
                    if (_disposed || _faulted) return;
                    switch (channel)
                    {
                        case SendChannel.ReliableCommand:
                            if (_cmdQueue.Count == 0)
                                Interlocked.Exchange(ref _oldestCmdEnqueueTs, Stopwatch.GetTimestamp());
                            _cmdQueue.Enqueue(frame);
                            break;
                        case SendChannel.UnreliableSequenced:
                            if (_bulkQueue.Count > 0 && _unrelQueue.Count >= MaxUnreliableBacklogWhenBulkActive)
                                _unrelQueue.Dequeue();
                            _unrelQueue.Enqueue(frame);
                            break;
                        default:
                            _bulkQueue.Enqueue(frame);
                            Interlocked.Add(ref _pendingBulkBytes, frame.Length);
                            break;
                    }
                    Monitor.Pulse(_sync);
                }
            }

            public void FlushCommandsBrief(int maxWaitMs = 50)
            {
                if (_disposed || _faulted) return;
                long deadline = Environment.TickCount + maxWaitMs;
                lock (_sync)
                {
                    while (!_disposed && !_faulted && _cmdQueue.Count > 0)
                    {
                        int remain = (int)(deadline - Environment.TickCount);
                        if (remain <= 0) break;
                        Monitor.Wait(_sync, Math.Min(remain, 15));
                    }
                }
            }

            private void SendLoop()
            {
                try
                {
                    while (!_disposed && !_faulted)
                    {
                        byte[] frame;
                        bool isBulk = false;
                        bool queuesEmptyAfter;

                        lock (_sync)
                        {
                            while (!_disposed && !_faulted
                                && _cmdQueue.Count == 0 && _unrelQueue.Count == 0 && _bulkQueue.Count == 0)
                            {
                                Monitor.Wait(_sync, 500);
                            }
                            if (_disposed || _faulted) break;

                            if (_cmdQueue.Count > 0)
                            {
                                frame = _cmdQueue.Dequeue();
                                if (_cmdQueue.Count == 0)
                                {
                                    Interlocked.Exchange(ref _oldestCmdEnqueueTs, 0);
                                    Monitor.PulseAll(_sync);
                                }
                                else
                                {
                                    Interlocked.Exchange(ref _oldestCmdEnqueueTs, Stopwatch.GetTimestamp());
                                }
                            }
                            else if (_unrelQueue.Count > 0)
                            {
                                frame = _unrelQueue.Dequeue();
                            }
                            else
                            {
                                frame = _bulkQueue.Dequeue();
                                isBulk = true;
                            }

                            queuesEmptyAfter = _cmdQueue.Count == 0 && _unrelQueue.Count == 0 && _bulkQueue.Count == 0;
                        }

                        if (_testDropAfterMs > 0)
                        {
                            double aliveMs = (Stopwatch.GetTimestamp() - _workerStartTs) * 1000.0 / Stopwatch.Frequency;
                            if (aliveMs >= _testDropAfterMs)
                            {
                                _faulted = true;
                                break;
                            }
                        }

                        if (isBulk)
                        {
                            int sliceCap = _testBulkLimitBps > 0 ? Math.Min(BulkWriteSliceBytes, 2048) : BulkWriteSliceBytes;
                            int offset = 0;
                            try
                            {
                                while (offset < frame.Length && !_disposed)
                                {
                                    long t0 = _testBulkLimitBps > 0 ? Stopwatch.GetTimestamp() : 0;
                                    int slice = Math.Min(sliceCap, frame.Length - offset);
                                    WriteSliceTracked(frame, offset, slice);
                                    offset += slice;
                                    Interlocked.Add(ref _pendingBulkBytes, -slice);

                                    if (_testBulkLimitBps > 0 && !_disposed)
                                    {
                                        double targetMs = slice * 1000.0 / _testBulkLimitBps;
                                        double elapsedMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                                        int sleepMs = (int)Math.Round(targetMs - elapsedMs);
                                        if (sleepMs > 0)
                                            Thread.Sleep(sleepMs);
                                    }
                                }
                            }
                            finally
                            {
                                if (offset < frame.Length)
                                    Interlocked.Add(ref _pendingBulkBytes, -(frame.Length - offset));
                            }
                        }
                        else
                        {
                            WriteSliceTracked(frame, 0, frame.Length);
                        }

                        if (queuesEmptyAfter && !_disposed)
                            Stream.Flush();
                    }
                }
                catch
                {
                    if (!_disposed)
                        _faulted = true;
                }
                finally
                {
                    if (_disposed || _faulted)
                    {
                        Interlocked.Exchange(ref _pendingBulkBytes, 0);
                        Interlocked.Exchange(ref _activeWriteStartTs, 0);
                        Interlocked.Exchange(ref _oldestCmdEnqueueTs, 0);
                    }
                    lock (_sync)
                    {
                        Monitor.PulseAll(_sync);
                    }
                }
            }

            private void WriteSliceTracked(byte[] buffer, int offset, int count)
            {
                long startTs = Stopwatch.GetTimestamp();
                Interlocked.Exchange(ref _activeWriteStartTs, startTs);
                try
                {
                    if (_testStallMs > 0 && _testStallPeriodMs > 0 && !_disposed)
                    {
                        double sinceStallMs = _lastTestStallTs > 0
                            ? (startTs - _lastTestStallTs) * 1000.0 / Stopwatch.Frequency
                            : (_testStallPeriodMs + 1.0);
                        double aliveMs = (startTs - _workerStartTs) * 1000.0 / Stopwatch.Frequency;
                        if (aliveMs >= 1500.0 && sinceStallMs >= _testStallPeriodMs)
                        {
                            _lastTestStallTs = startTs;
                            int remain = _testStallMs;
                            while (remain > 0 && !_disposed)
                            {
                                int step = Math.Min(50, remain);
                                Thread.Sleep(step);
                                remain -= step;
                            }
                        }
                    }
                    if (!_disposed)
                        Stream.Write(buffer, offset, count);
                }
                finally
                {
                    Interlocked.Exchange(ref _activeWriteStartTs, 0);
                }
            }

            private static void ParseVlanDegradeTestConfig(bool isLanMode, out int stallMs, out int stallPeriodMs, out int dropAfterMs)
            {
                stallMs = 0;
                stallPeriodMs = 0;
                dropAfterMs = 0;
                if (!isLanMode && !string.Equals(Environment.GetEnvironmentVariable("TABCOOP_ENABLE_LOOPBACK_MP_PROBE"), "1", StringComparison.Ordinal))
                    return;

                string raw = Environment.GetEnvironmentVariable("TABCOOP_TEST_VLAN_DEGRADE");
                if (string.IsNullOrWhiteSpace(raw)) return;

                string[] parts = raw.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++)
                {
                    string p = parts[i].Trim();
                    int eq = p.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = p.Substring(0, eq).Trim();
                    string v = p.Substring(eq + 1).Trim();
                    if (string.Equals(k, "stall", StringComparison.OrdinalIgnoreCase))
                    {
                        int colon = v.IndexOf(':');
                        if (colon > 0
                            && int.TryParse(v.Substring(0, colon), out int sMs)
                            && int.TryParse(v.Substring(colon + 1), out int pMs)
                            && sMs > 0 && pMs > sMs)
                        {
                            stallMs = Math.Min(8000, sMs);
                            stallPeriodMs = Math.Max(sMs + 200, pMs);
                        }
                    }
                    else if (string.Equals(k, "drop", StringComparison.OrdinalIgnoreCase))
                    {
                        if (int.TryParse(v, out int dMs) && dMs >= 500)
                            dropAfterMs = dMs;
                    }
                }
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                lock (_sync)
                {
                    _cmdQueue.Clear();
                    _unrelQueue.Clear();
                    _bulkQueue.Clear();
                    Interlocked.Exchange(ref _pendingBulkBytes, 0);
                    Monitor.PulseAll(_sync);
                }
                RxBuffer?.Reset();
                try { Stream?.Close(); } catch { }
                try { Client?.Close(); } catch { }
            }
        }

        private sealed class PendingAcceptConnection
        {
            public readonly TcpClient Client;
            public readonly NetworkStream Stream;
            public readonly long AcceptedAtTicks;
            public readonly TcpRxFrameBuffer RxBuffer = new TcpRxFrameBuffer();

            public PendingAcceptConnection(TcpClient client, NetworkStream stream, long acceptedAtTicks)
            {
                Client = client;
                Stream = stream;
                AcceptedAtTicks = acceptedAtTicks;
            }
        }

        private sealed class TcpPeerBwState
        {
            public long ConnectedTs;
            public double BaseRttMs = -1.0;
            public uint MeasuredBulkKbps;
            public long LastProbeSentTs;
            public ushort NextProbeId = 1;
            public bool WarmupDone;
            public ushort RxProbeId;
            public long RxFirstTs;
            public long RxLastTs;
            public int RxTotalBytes;
        }

        private const int TcpBwProbeChunks = 12;
        private const int TcpBwProbePadBytes = 2716; // ~32 KB burst
        private const int MaxTcpFallbackBatchPayloadBytes = 48 * 1024;
        private static readonly byte[] SharedTcpProbePad = new byte[TcpBwProbePadBytes];

        private TcpListener _listener;
        private LanRoomDiscovery.HostDiscoveryResponder _discoveryResponder;
        private ulong _roomInstanceId;
        private readonly object _discoverySnapshotLock = new object();
        private readonly List<PendingAcceptConnection> _pendingAccepts = new List<PendingAcceptConnection>();
        private readonly List<TcpPeerSendWorker> _clients = new List<TcpPeerSendWorker>();
        private TcpClient _clientToHost;
        private NetworkStream _streamToHost;
        private TcpPeerSendWorker _hostSendWorker;
        private DirectFastPathManager _direct;
        private readonly MultipathCmdSequencer _mpCmd = new MultipathCmdSequencer("LanSidecar");
        private readonly HashSet<byte> _peerSupportsMultipath = new HashSet<byte>();
        private readonly ConcurrentQueue<Action> _mainThreadActions = new ConcurrentQueue<Action>();
        private readonly ConcurrentDictionary<byte, long> _pendingFallbackBulkBytes = new ConcurrentDictionary<byte, long>();
        private readonly Dictionary<byte, TcpPeerBwState> _tcpPeerBw = new Dictionary<byte, TcpPeerBwState>();
        private readonly Dictionary<byte, bool> _pinnedSnapshotUseSidecar = new Dictionary<byte, bool>();
        private long _nextDirectRetryTs;
        private readonly List<PeerInfo> _peers = new List<PeerInfo>();
        private int _maxPlayers = 3;

        private bool ShouldEnableDirectSidecar =>
            IsLanMode || string.Equals(Environment.GetEnvironmentVariable("TABCOOP_ENABLE_LOOPBACK_MP_PROBE"), "1", StringComparison.Ordinal);

        /// <summary>
        /// When true, this transport is used as a plain LAN TCP transport (bind 0.0.0.0 / join IP:port)
        /// instead of same-machine loopback testing. The wire protocol is identical.
        /// </summary>
        public bool IsLanMode { get; set; }
        public string HostDisplayName { get; set; } = string.Empty;
        public string LocalDisplayName { get; set; } = string.Empty;
        public string BindAddress { get; set; } = "127.0.0.1";
        public int ListenPort { get; set; } = DefaultPort;
        public string JoinAddress { get; set; } = "127.0.0.1";
        public int JoinPort { get; set; } = DefaultPort;
        public string ConnectedRemoteAddress { get; private set; } = string.Empty;
        public int DiscoveryUdpPortOverride { get; set; }

        /// <summary>
        /// Client-side hint: target is loopback/private LAN, so the host should not
        /// apply WAN-sized input delay. Hosts read this from the handshake request.
        /// </summary>
        public bool IsLoopbackOrPrivateLanTarget => !IsLanMode || IsLoopbackOrPrivateAddress(JoinAddress);

        /// <summary>
        /// Optional callback returning current Host lobby phase byte for non-intrusive LobbyProbeAck replies.
        /// </summary>
        public static Func<byte> HostRoomPhaseProvider { get; set; }

        /// <summary>
        /// Optional callback returning current Host coop game mode byte for LAN discovery replies.
        /// </summary>
        public static Func<byte> HostGameModeProvider { get; set; }

        public bool IsActive { get; private set; }
        public bool IsHost { get; private set; }
        public byte LocalPlayerId { get; private set; } = 1;
        public IReadOnlyList<PeerInfo> ConnectedPeers => _peers;

        public bool IsDirectConnected => IsActive;
        public string ActivePathSummary
        {
            get
            {
                if (!IsLanMode) return "Local Loopback (127.0.0.1)";
                string target = IsHost ? $"{BindAddress}:{ListenPort}" : $"{JoinAddress}:{JoinPort}";
                if (!IsHost && !string.IsNullOrEmpty(ConnectedRemoteAddress)
                    && !string.Equals(ConnectedRemoteAddress, JoinAddress, StringComparison.Ordinal))
                    target += $" [{ConnectedRemoteAddress}]";
                if (_direct != null && _direct.TryGetActiveSummary(out string directSummary, out _, out bool isDirect)
                    && isDirect && !string.IsNullOrEmpty(directSummary))
                {
                    return $"LAN TCP ({target}) + {directSummary}";
                }
                return $"LAN TCP ({target})";
            }
        }
        public double ActiveDirectRttMs =>
            (IsLanMode && _direct != null && _direct.TryGetActiveSummary(out _, out double rttMs, out bool isDirect) && isDirect)
                ? rttMs
                : 0.0;
        public string GetDebugStatsLine()
        {
            long totalBulkPending = 0;
            if (IsHost)
            {
                for (int i = 0; i < _clients.Count; i++)
                {
                    totalBulkPending += _clients[i].PendingBulkBytes;
                    if (_direct != null && _direct.TryGetPeerBulkPendingBytes(_clients[i].PeerId, out long dp))
                        totalBulkPending += Math.Max(0L, dp);
                }
            }
            else if (_hostSendWorker != null)
            {
                totalBulkPending = _hostSendWorker.PendingBulkBytes;
            }
            string baseLine = totalBulkPending > 0
                ? $"LocalTcpLoopback(Active={IsActive}, Peers={_peers.Count}, qBulkKB={totalBulkPending / 1024})"
                : $"LocalTcpLoopback(Active={IsActive}, Peers={_peers.Count})";
            return _direct != null ? $"{baseLine} | {_direct.GetDebugStatsLine()}" : baseLine;
        }

        public bool TryGetPeerDiagnostics(byte peerPlayerId, out PeerConnectionDiag diag)
        {
            ResolvePeerBulkRoute(peerPlayerId, out _, out string bulkPath, out uint bulkKbps);
            string directSummary = null;
            double directRtt = -1.0;
            bool hasDirect = IsLanMode
                && _direct != null
                && _direct.TryGetPeerSummary(peerPlayerId, out directSummary, out directRtt, out bool isDirect)
                && isDirect
                && directRtt > 0.0;
            string pathSummary = ActivePathSummary;
            if (IsLanMode && IsHost)
            {
                string tcpBase = $"LAN TCP ({BindAddress}:{ListenPort})";
                pathSummary = hasDirect && !string.IsNullOrEmpty(directSummary)
                    ? $"{tcpBase} + {directSummary}"
                    : tcpBase;
            }
            diag = new PeerConnectionDiag
            {
                PlayerId = peerPlayerId,
                IsDirectUdp = hasDirect,
                PathSummary = pathSummary,
                DirectRttMs = hasDirect ? directRtt : -1.0,
                BulkPathSummary = bulkPath,
                BulkKbps = bulkKbps
            };
            if (!IsActive) return false;
            if (!IsHost) return peerPlayerId == 1;
            for (int i = 0; i < _peers.Count; i++)
            {
                if (_peers[i].PlayerId == peerPlayerId) return true;
            }
            return false;
        }

        public bool TryGetPeerOutboundBulkPendingBytes(byte peerPlayerId, out long pendingBytes)
        {
            pendingBytes = 0;
            if (!IsActive) return false;
            bool found = false;
            if (_direct != null && _direct.TryGetPeerBulkPendingBytes(peerPlayerId, out long directPending))
            {
                pendingBytes += Math.Max(0L, directPending);
                found = true;
            }
            if (_pendingFallbackBulkBytes.TryGetValue(peerPlayerId, out long fallbackPending) && fallbackPending > 0)
            {
                pendingBytes += fallbackPending;
                found = true;
            }
            if (IsHost)
            {
                for (int i = 0; i < _clients.Count; i++)
                {
                    if (_clients[i].PeerId == peerPlayerId)
                    {
                        pendingBytes += _clients[i].PendingBulkBytes;
                        return true;
                    }
                }
                return found;
            }
            if (peerPlayerId == 1 && _hostSendWorker != null)
            {
                pendingBytes += _hostSendWorker.PendingBulkBytes;
                return true;
            }
            return found;
        }

        public bool IsSnapshotPeerOrderedStream(byte peerPlayerId)
        {
            if (_pinnedSnapshotUseSidecar.TryGetValue(peerPlayerId, out bool useSidecar))
                return !useSidecar;
            return _direct == null || !_direct.IsPeerDirectActive(peerPlayerId);
        }

        private void ResolvePeerBulkRoute(byte peerPlayerId, out bool useDirectSidecar, out string bulkSummary, out uint bulkKbps)
        {
            useDirectSidecar = false;
            string tcpLabel = ActivePathSummary;
            uint tcpKbps = _tcpPeerBw.TryGetValue(peerPlayerId, out var tbw) ? tbw.MeasuredBulkKbps : 0;

            if (_direct != null && _direct.TryGetPeerBulkRouteInfo(peerPlayerId, out string directSummary, out uint directKbps, out bool directActive) && directActive)
            {
                if ((tcpKbps > 0 && directKbps > (uint)(tcpKbps * 1.25))
                    || (tcpKbps == 0 && directKbps >= 1024))
                {
                    useDirectSidecar = true;
                    bulkSummary = directSummary;
                    bulkKbps = directKbps;
                    return;
                }
            }

            bulkSummary = tcpLabel;
            bulkKbps = tcpKbps;
        }

        public event Action<byte, PacketType, BinaryReader> OnPacketReceived;
        public event Action<PeerInfo> OnPeerConnected;
        public event Action<byte> OnPeerDisconnected;
        public event Action<string, string, string> OnVersionMismatch;

        public void StartHost(int maxPlayers = 3)
        {
            Dispose();
            IsHost = true;
            LocalPlayerId = 1;
            _maxPlayers = Math.Max(2, maxPlayers);
            _roomInstanceId = GenerateRoomInstanceId();
            string hostName = !string.IsNullOrWhiteSpace(HostDisplayName)
                ? HostDisplayName.Trim()
                : "HostPlayer";
            lock (_discoverySnapshotLock)
            {
                _peers.Clear();
                _peers.Add(new PeerInfo { PlayerId = 1, PlayerName = hostName, IsReady = true });
            }

            IPAddress bindAddr = IPAddress.Loopback;
            string bind = (BindAddress ?? string.Empty).Trim();
            if (bind.Length > 0)
            {
                if (bind == "0.0.0.0" || bind == "*")
                {
                    bindAddr = IPAddress.Any;
                }
                else if (bind == "::")
                {
                    bindAddr = IPAddress.IPv6Any;
                }
                else if (!IPAddress.TryParse(bind, out bindAddr))
                {
                    bindAddr = IPAddress.Any;
                }
            }

            int port = (ListenPort > 0 && ListenPort <= 65535) ? ListenPort : DefaultPort;
            bool started = false;
            if (IsLanMode && (bindAddr.Equals(IPAddress.Any) || bindAddr.Equals(IPAddress.IPv6Any)))
            {
                try
                {
                    var dualListener = new TcpListener(IPAddress.IPv6Any, port);
                    dualListener.Server.DualMode = true;
                    dualListener.Start();
                    _listener = dualListener;
                    bindAddr = IPAddress.IPv6Any;
                    started = true;
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[LocalTcpLoopbackTransport] Dual-stack listener unavailable ({ex.Message}); falling back to IPv4.");
                    if (bindAddr.Equals(IPAddress.IPv6Any)) bindAddr = IPAddress.Any;
                }
            }

            if (!started)
            {
                _listener = new TcpListener(bindAddr, port);
                _listener.Start();
            }
            if (_listener.LocalEndpoint is IPEndPoint boundEp && boundEp.Port > 0)
                ListenPort = boundEp.Port;

            IsActive = true;
            if (IsLanMode)
                TryStartDiscoveryResponder();
            if (ShouldEnableDirectSidecar)
                InitializeDirectSidecar(isHost: true);
            ModLogger.Info($"[LocalTcpLoopbackTransport] Host listening on {bindAddr}:{ListenPort} (LanMode={IsLanMode}, DirectSidecar={_direct != null}, DiscoveryUdp={_discoveryResponder?.BoundPort ?? 0})");
        }

        private static ulong GenerateRoomInstanceId()
        {
            byte[] bytes = Guid.NewGuid().ToByteArray();
            ulong lo = BitConverter.ToUInt64(bytes, 0);
            ulong hi = BitConverter.ToUInt64(bytes, 8);
            ulong val = lo ^ hi ^ (ulong)Stopwatch.GetTimestamp();
            return val != 0 ? val : 1UL;
        }

        private void TryStartDiscoveryResponder()
        {
            int primaryUdp = DiscoveryUdpPortOverride > 0 && DiscoveryUdpPortOverride <= 65535
                ? DiscoveryUdpPortOverride
                : LanRoomDiscovery.DiscoveryUdpPort;
            try
            {
                _discoveryResponder = new LanRoomDiscovery.HostDiscoveryResponder(primaryUdp, BuildDiscoveryHostSnapshot);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LocalTcpLoopbackTransport] LAN UDP discovery bind failed on port {primaryUdp}: {ex.Message}");
                if (DiscoveryUdpPortOverride == 0 && ListenPort > 0 && ListenPort != primaryUdp)
                {
                    try
                    {
                        _discoveryResponder = new LanRoomDiscovery.HostDiscoveryResponder(ListenPort, BuildDiscoveryHostSnapshot);
                    }
                    catch { }
                }
            }
        }

        private LanDiscoveryHostSnapshot BuildDiscoveryHostSnapshot()
        {
            byte phase = HostRoomPhaseProvider != null ? HostRoomPhaseProvider() : (byte)1;
            byte gameMode = HostGameModeProvider != null ? HostGameModeProvider() : (byte)0;
            lock (_discoverySnapshotLock)
            {
                string hostName = _peers.Count > 0 && !string.IsNullOrEmpty(_peers[0].PlayerName)
                    ? _peers[0].PlayerName
                    : "HostPlayer";
                return new LanDiscoveryHostSnapshot
                {
                    RoomInstanceId = _roomInstanceId,
                    TcpPort = ListenPort > 0 ? ListenPort : DefaultPort,
                    PlayerCount = (byte)Math.Min(255, _peers.Count),
                    MaxPlayers = (byte)Math.Min(255, _maxPlayers),
                    RoomPhase = phase,
                    GameMode = gameMode,
                    IsLanMode = IsLanMode,
                    HostName = hostName,
                    VersionTag = ModInfo.HandshakeVersionTag
                };
            }
        }

        public void ConnectToHost(string targetAddressOrSteamId)
        {
            Dispose();
            IsHost = false;
            LocalPlayerId = 0; // Assigned by Host upon HandshakeAccept
            lock (_discoverySnapshotLock) { _peers.Clear(); }

            string host = string.IsNullOrWhiteSpace(JoinAddress) ? "127.0.0.1" : JoinAddress.Trim();
            int port = (JoinPort > 0 && JoinPort <= 65535) ? JoinPort : DefaultPort;
            string target = targetAddressOrSteamId?.Trim();
            if (!string.IsNullOrEmpty(target))
            {
                if (target.StartsWith("[", StringComparison.Ordinal))
                {
                    int close = target.IndexOf(']');
                    if (close > 0)
                    {
                        host = target.Substring(1, close - 1);
                        if (close + 1 < target.Length && target[close + 1] == ':'
                            && int.TryParse(target.Substring(close + 2), out int ipv6Port)
                            && ipv6Port >= 1 && ipv6Port <= 65535)
                        {
                            port = ipv6Port;
                        }
                    }
                }
                else if (target.Contains(":"))
                {
                    int firstColon = target.IndexOf(':');
                    int lastColon = target.LastIndexOf(':');
                    if (firstColon == lastColon)
                    {
                        host = target.Substring(0, lastColon);
                        if (int.TryParse(target.Substring(lastColon + 1), out int parsedPort)
                            && parsedPort >= 1 && parsedPort <= 65535)
                            port = parsedPort;
                    }
                    else
                    {
                        // Bare IPv6 address without a port (e.g. "2001:db8::1").
                        host = target;
                    }
                }
                else
                {
                    host = target;
                }
            }

            JoinAddress = host;
            JoinPort = port;
            ConnectedRemoteAddress = string.Empty;

            int timeoutMs = 8000;
            if (int.TryParse(Environment.GetEnvironmentVariable("TABCOOP_LAN_CONNECT_TIMEOUT_MS"), out int envTimeout) && envTimeout > 0)
                timeoutMs = envTimeout;

            try
            {
                _clientToHost = ConnectTcpFastest(host, port, timeoutMs, out string connectedAddress);
                ConnectedRemoteAddress = connectedAddress;
            }
            catch
            {
                Dispose();
                throw;
            }

            _streamToHost = _clientToHost.GetStream();
            _hostSendWorker = new TcpPeerSendWorker(1, _clientToHost, _streamToHost, IsLanMode);
            IsActive = true;
            if (ShouldEnableDirectSidecar)
                InitializeDirectSidecar(isHost: false);

            ModLogger.Info($"[LocalTcpLoopbackTransport] Connected to Host at {host}:{port} ({ConnectedRemoteAddress}), sending HandshakeRequest...");
            string localName = !string.IsNullOrWhiteSpace(LocalDisplayName)
                ? LocalDisplayName.Trim()
                : (Environment.UserName ?? "ClientPlayer");
            SendToPeer(1, SendChannel.ReliableCommand, PacketType.HandshakeRequest, w =>
            {
                w.Write(localName);
                w.Write(ModInfo.HandshakeVersionTag);
                w.Write(IsLoopbackOrPrivateLanTarget);
            });
        }

        private static byte[] SerializePayload(Action<BinaryWriter> writePayload)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                writePayload?.Invoke(w);
                w.Flush();
                return ms.ToArray();
            }
        }

        internal static byte[] BuildFrameFromPayload(byte senderId, PacketType type, byte[] payload)
        {
            int plen = payload?.Length ?? 0;
            byte[] frame = new byte[8 + plen];
            frame[0] = 0x54; // 'T'
            frame[1] = 0x42; // 'B'
            frame[2] = (byte)type;
            frame[3] = senderId;
            Buffer.BlockCopy(BitConverter.GetBytes(plen), 0, frame, 4, 4);
            if (plen > 0)
                Buffer.BlockCopy(payload, 0, frame, 8, plen);
            return frame;
        }

        private void SendToPeerPayload(byte targetPlayerId, SendChannel channel, PacketType type, byte[] payload, byte[] prebuiltTcpFrame = null, bool forceTcpForSnapshot = false)
        {
            if (!IsActive) return;

            byte udpPeerId = IsHost ? targetPlayerId : (byte)1;
            if (ShouldEnableDirectSidecar && _direct != null)
            {
                if (channel == SendChannel.UnreliableSequenced
                    && _direct.IsPeerDirectActive(udpPeerId)
                    && _direct.TrySendPacket(udpPeerId, SendChannel.UnreliableSequenced, type, payload))
                {
                    return;
                }

                // Offload in-game PosDriftSyncChunk bulk bursts onto DirectUDP BulkTx whenever active so
                // 70..280KB drift chunks never sit behind or ahead of TurnInputBroadcast on the TCP socket.
                if (IsHost && type == PacketType.PosDriftSyncChunk
                    && _direct.IsPeerDirectActive(targetPlayerId)
                    && _direct.TrySendPacket(targetPlayerId, SendChannel.ReliableOrdered, type, payload))
                {
                    return;
                }

                // Multipath zero-stall dual-send for small ReliableCommand packets whenever DirectUDP sidecar is live.
                if (MultipathCmdSequencer.IsEligible(channel, type)
                    && _peerSupportsMultipath.Contains(udpPeerId)
                    && _direct.IsPeerDirectActive(udpPeerId))
                {
                    byte[] mpEnv = _mpCmd.WrapOutbound(udpPeerId, type, payload, out _);
                    byte[] mpTcpFrame = BuildFrameFromPayload(LocalPlayerId, PacketType.MultipathCmdEnvelope, mpEnv);
                    if (IsHost)
                    {
                        for (int i = 0; i < _clients.Count; i++)
                        {
                            if (_clients[i].PeerId == targetPlayerId)
                            {
                                _clients[i].Enqueue(SendChannel.ReliableCommand, mpTcpFrame);
                                break;
                            }
                        }
                    }
                    else
                    {
                        _hostSendWorker?.Enqueue(SendChannel.ReliableCommand, mpTcpFrame);
                    }
                    _direct.TrySendSecondaryCommandIfHealthy(
                        udpPeerId,
                        PacketType.MultipathCmdEnvelope,
                        mpEnv,
                        requireNonVirtualLan: false,
                        maxCmdInFlight: 12);
                    return;
                }
            }

            bool isSnapshotBulk = type == PacketType.SnapshotBegin || type == PacketType.SnapshotChunk;
            if (IsHost && isSnapshotBulk && !forceTcpForSnapshot && _direct != null)
            {
                bool useDirectSidecar;
                if (type == PacketType.SnapshotBegin || !_pinnedSnapshotUseSidecar.TryGetValue(targetPlayerId, out useDirectSidecar))
                {
                    ResolvePeerBulkRoute(targetPlayerId, out useDirectSidecar, out string chosenBulk, out uint chosenKbps);
                    _pinnedSnapshotUseSidecar[targetPlayerId] = useDirectSidecar;
                    if (type == PacketType.SnapshotBegin)
                    {
                        ModLogger.Info($"[LocalTcpLoopbackTransport] Snapshot route for P{targetPlayerId}: BulkPath=\"{chosenBulk}\" ({chosenKbps:N0} KB/s, useDirectSidecar={useDirectSidecar}) | MatchCmdPath=\"{ActivePathSummary}\"");
                    }
                }
                if (useDirectSidecar && _direct.TrySendPacket(targetPlayerId, SendChannel.ReliableOrdered, type, payload))
                    return;
            }

            byte[] frame = prebuiltTcpFrame ?? BuildFrameFromPayload(LocalPlayerId, type, payload);
            if (IsHost)
            {
                foreach (var c in _clients)
                {
                    if (c.PeerId == targetPlayerId)
                    {
                        c.Enqueue(channel, frame);
                        break;
                    }
                }
            }
            else
            {
                _hostSendWorker?.Enqueue(channel, frame);
            }
        }

        public void SendToPeer(byte targetPlayerId, SendChannel channel, PacketType type, Action<BinaryWriter> writePayload)
        {
            if (!IsActive) return;
            byte[] payload = SerializePayload(writePayload);
            // Targeted SendToPeer for SnapshotBegin/SnapshotChunk is only invoked on SnapshotChunkRequest
            // stall recovery; bypass Direct UDP sidecar so retransmitted chunks are guaranteed over TCP.
            SendToPeerPayload(targetPlayerId, channel, type, payload, prebuiltTcpFrame: null, forceTcpForSnapshot: true);
        }

        public void Broadcast(SendChannel channel, PacketType type, Action<BinaryWriter> writePayload)
        {
            if (!IsActive) return;
            byte[] payload = SerializePayload(writePayload);
            byte[] sharedTcpFrame = null;

            if (IsHost)
            {
                for (int i = 0; i < _clients.Count; i++)
                {
                    byte pid = _clients[i].PeerId;
                    bool canBypassTcp = ShouldEnableDirectSidecar && _direct != null && _direct.IsPeerDirectActive(pid)
                        && (channel == SendChannel.UnreliableSequenced
                            || type == PacketType.PosDriftSyncChunk
                            || (MultipathCmdSequencer.IsEligible(channel, type) && _peerSupportsMultipath.Contains(pid)));
                    if (!canBypassTcp && sharedTcpFrame == null)
                        sharedTcpFrame = BuildFrameFromPayload(LocalPlayerId, type, payload);
                    SendToPeerPayload(pid, channel, type, payload, sharedTcpFrame, forceTcpForSnapshot: false);
                }
            }
            else
            {
                SendToPeerPayload(1, channel, type, payload, prebuiltTcpFrame: null, forceTcpForSnapshot: false);
            }
        }

        public void PollEvents()
        {
            if (!IsActive) return;

            try
            {
                while (_mainThreadActions.TryDequeue(out var act))
                {
                    try { act(); } catch { }
                }

                if (_direct != null)
                {
                    PumpDirectSidecarRetry();
                    while (_direct.TryDequeueIncoming(out var directPkt))
                    {
                        using (var ms = new MemoryStream(directPkt.Payload, false))
                        using (var reader = new BinaryReader(ms))
                        {
                            if (directPkt.Type == PacketType.MultipathCmdEnvelope)
                            {
                                _mpCmd.ReceiveEnvelope(directPkt.SenderId, pathTag: 1, reader, OnPacketReceived);
                                continue;
                            }
                            OnPacketReceived?.Invoke(directPkt.SenderId, directPkt.Type, reader);
                        }
                    }
                }

                _mpCmd.PollGapTimeouts(OnPacketReceived);
                PumpTcpBandwidthProbes();

                if (IsHost)
                {
                    while (_listener != null && _listener.Pending())
                    {
                        var tcp = _listener.AcceptTcpClient();
                        tcp.NoDelay = true;
                        _pendingAccepts.Add(new PendingAcceptConnection(tcp, tcp.GetStream(), DateTime.UtcNow.Ticks));
                    }

                    long nowTicks = DateTime.UtcNow.Ticks;
                    for (int i = _pendingAccepts.Count - 1; i >= 0; i--)
                    {
                        var pending = _pendingAccepts[i];
                        if (pending.Client == null || pending.Client.Client == null || !pending.Client.Connected)
                        {
                            ClosePending(i);
                            continue;
                        }

                        var rxStatus = pending.RxBuffer.TryReadNextFrame(
                            pending.Client.Client,
                            pending.Stream,
                            defaultSenderId: 0,
                            out byte senderId,
                            out var pktType,
                            out byte[] payload);

                        if (rxStatus == TcpRxFeedStatus.NeedMoreData)
                        {
                            if (nowTicks - pending.AcceptedAtTicks > TimeSpan.FromSeconds(3).Ticks || IsSocketDisconnected(pending.Client))
                                ClosePending(i);
                            continue;
                        }

                        if (rxStatus != TcpRxFeedStatus.FrameReady)
                        {
                            if (rxStatus == TcpRxFeedStatus.InvalidFrame)
                                ModLogger.Warn($"[LocalTcpLoopbackTransport] Dropping malformed pending accept: {pending.RxBuffer.LastError}");
                            ClosePending(i);
                            continue;
                        }

                        if (pktType == PacketType.LobbyProbe)
                        {
                            var snap = BuildDiscoveryHostSnapshot();
                            byte[] ack = BuildFrame(1, PacketType.LobbyProbeAck, w =>
                            {
                                w.Write(snap.PlayerCount);
                                w.Write(snap.MaxPlayers);
                                w.Write(snap.RoomPhase);
                                w.Write(snap.HostName);
                                w.Write(snap.VersionTag ?? string.Empty);
                                w.Write(snap.RoomInstanceId);
                                w.Write((byte)(snap.IsLanMode ? 1 : 0));
                                w.Write(snap.GameMode);
                            });
                            TryWriteFrame(pending.Stream, ack);
                            ClosePending(i);
                            continue;
                        }

                        if (pktType == PacketType.HandshakeRequest)
                        {
                            byte assignedId = AllocateLowestFreePlayerId();
                            if (_peers.Count >= _maxPlayers || assignedId == 0)
                            {
                                byte[] reject = BuildFrame(1, PacketType.JoinRejected,
                                    w => w.Write(Loc.Wire("reject.room_full")));
                                TryWriteFrame(pending.Stream, reject);
                                ModLogger.Info($"[LocalTcpLoopbackTransport] Rejected client: room full ({_peers.Count}/{_maxPlayers}).");
                                ClosePending(i);
                                continue;
                            }

                            _pendingAccepts.RemoveAt(i);
                            var worker = new TcpPeerSendWorker(assignedId, pending.Client, pending.Stream, IsLanMode, pending.RxBuffer);
                            _clients.Add(worker);
                            ModLogger.Info($"[LocalTcpLoopbackTransport] Accepted client connection -> Assigned PlayerId={assignedId}");

                            using (var ms = new MemoryStream(payload, false))
                            using (var reader = new BinaryReader(ms))
                            {
                                HandleInternalOrDispatch(assignedId, pktType, reader);
                            }

                            bool stillConnected = false;
                            for (int c = 0; c < _clients.Count; c++)
                            {
                                if (_clients[c].PeerId == assignedId)
                                {
                                    stillConnected = true;
                                    break;
                                }
                            }
                            if (!stillConnected) continue;

                            if (worker.IsFaulted || !ReadAvailableFrames(worker, assignedId))
                            {
                                RemoveClientById(assignedId);
                            }
                            continue;
                        }

                        ClosePending(i);
                    }

                    for (int i = _clients.Count - 1; i >= 0; i--)
                    {
                        var entry = _clients[i];
                        if (entry.IsFaulted || !ReadAvailableFrames(entry, entry.PeerId) || IsSocketDisconnected(entry.Client))
                        {
                            byte deadId = entry.PeerId;
                            entry.Dispose();
                            _clients.RemoveAt(i);
                            _tcpPeerBw.Remove(deadId);
                            _pinnedSnapshotUseSidecar.Remove(deadId);
                            _peerSupportsMultipath.Remove(deadId);
                            _mpCmd.ResetPeer(deadId, bumpTxGeneration: false);
                            _direct?.RemovePeer(deadId);
                            lock (_discoverySnapshotLock) { _peers.RemoveAll(p => p.PlayerId == deadId); }
                            OnPeerDisconnected?.Invoke(deadId);
                        }
                    }
                }
                else if (_streamToHost != null && _hostSendWorker != null)
                {
                    if (_hostSendWorker.IsFaulted
                        || !ReadAvailableFrames(_hostSendWorker, 1)
                        || IsSocketDisconnected(_clientToHost))
                    {
                        ModLogger.Warn("[LocalTcpLoopbackTransport] Disconnected from Host.");
                        Dispose();
                        OnPeerDisconnected?.Invoke(1);
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Error("[LocalTcpLoopbackTransport] Exception in PollEvents", ex);
            }
        }

        private byte AllocateLowestFreePlayerId()
        {
            int limit = Math.Min(255, Math.Max(2, _maxPlayers));
            for (int candidate = 2; candidate <= limit; candidate++)
            {
                byte id = (byte)candidate;
                bool used = false;
                for (int i = 0; i < _clients.Count; i++)
                {
                    if (_clients[i].PeerId == id) { used = true; break; }
                }
                if (!used)
                {
                    for (int i = 0; i < _peers.Count; i++)
                    {
                        if (_peers[i].PlayerId == id) { used = true; break; }
                    }
                }
                if (!used) return id;
            }
            return 0;
        }

        private void ClosePending(int index)
        {
            var p = _pendingAccepts[index];
            _pendingAccepts.RemoveAt(index);
            try { p.Stream?.Close(); p.Client?.Close(); } catch { }
        }

        public void DisconnectPeer(byte playerId)
        {
            if (!IsHost || playerId == 0 || playerId == 1) return;
            for (int i = _clients.Count - 1; i >= 0; i--)
            {
                if (_clients[i].PeerId == playerId)
                {
                    var entry = _clients[i];
                    entry.FlushCommandsBrief(50);
                    entry.Dispose();
                    _clients.RemoveAt(i);
                }
            }
            _tcpPeerBw.Remove(playerId);
            _pinnedSnapshotUseSidecar.Remove(playerId);
            _direct?.RemovePeer(playerId);
            lock (_discoverySnapshotLock) { _peers.RemoveAll(p => p.PlayerId == playerId); }
        }

        public void OnReturningToLobby()
        {
            _pinnedSnapshotUseSidecar.Clear();
            _direct?.ResetCircuitBreakersAndProbesForLobby();
            foreach (var st in _tcpPeerBw.Values)
            {
                st.LastProbeSentTs = 0;
            }
        }

        private void RemoveClientById(byte playerId)
        {
            for (int i = _clients.Count - 1; i >= 0; i--)
            {
                if (_clients[i].PeerId == playerId)
                {
                    var entry = _clients[i];
                    entry.Dispose();
                    _clients.RemoveAt(i);
                }
            }
            _tcpPeerBw.Remove(playerId);
            _pinnedSnapshotUseSidecar.Remove(playerId);
            _direct?.RemovePeer(playerId);
            lock (_discoverySnapshotLock) { _peers.RemoveAll(p => p.PlayerId == playerId); }
            OnPeerDisconnected?.Invoke(playerId);
        }

        /// <summary>
        /// A public LAN/frp hostname can resolve to multiple IPs with very different routes.
        /// Connect to all resolved addresses in parallel and keep the first TCP handshake that
        /// succeeds, so a slow/bad A record cannot mask a nearby one.
        /// </summary>
        internal static TcpClient ConnectTcpFastest(string host, int port, int timeoutMs, out string connectedAddress)
        {
            connectedAddress = string.Empty;
            IPAddress[] addresses;
            if (IPAddress.TryParse(host, out IPAddress parsedIp))
            {
                addresses = new[] { parsedIp };
            }
            else
            {
                try
                {
                    addresses = Dns.GetHostAddresses(host);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(Loc.F("net.dns_fail", host), ex);
                }
            }

            const int maxWaitHandles = 64;
            var pending = new List<(TcpClient Client, IAsyncResult Result, WaitHandle WaitHandle, IPAddress Address)>();
            if (addresses != null)
            {
                foreach (var address in addresses)
                {
                    if (address == null) continue;
                    if (pending.Count >= maxWaitHandles) break;
                    TcpClient client = null;
                    try
                    {
                        client = new TcpClient(address.AddressFamily) { NoDelay = true };
                        var result = client.BeginConnect(address, port, null, null);
                        pending.Add((client, result, result.AsyncWaitHandle, address));
                    }
                    catch
                    {
                        try { client?.Close(); } catch { }
                    }
                }
            }

            if (pending.Count == 0)
                throw new TimeoutException(Loc.F("net.no_addr", host, port));

            var started = System.Diagnostics.Stopwatch.StartNew();
            TcpClient winner = null;
            while (pending.Count > 0)
            {
                int remaining = timeoutMs - (int)started.ElapsedMilliseconds;
                if (remaining <= 0) break;

                var handles = new WaitHandle[pending.Count];
                for (int i = 0; i < pending.Count; i++) handles[i] = pending[i].WaitHandle;

                int index;
                try
                {
                    index = WaitHandle.WaitAny(handles, remaining);
                }
                catch
                {
                    break;
                }
                if (index == WaitHandle.WaitTimeout) break;

                var entry = pending[index];
                pending.RemoveAt(index);
                try
                {
                    entry.Client.EndConnect(entry.Result);
                    winner = entry.Client;
                    connectedAddress = entry.Address.ToString();
                    try { entry.WaitHandle?.Close(); } catch { }
                    break;
                }
                catch
                {
                    try { entry.WaitHandle?.Close(); } catch { }
                    try { entry.Client.Close(); } catch { }
                }
            }

            foreach (var entry in pending)
            {
                try { entry.WaitHandle?.Close(); } catch { }
                try { entry.Client.Close(); } catch { }
            }

            if (winner == null)
                throw new TimeoutException(Loc.F("net.timeout", host, port, timeoutMs));
            return winner;
        }

        internal static bool IsLoopbackOrPrivateAddress(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return false;
            host = host.Trim();
            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
            return IPAddress.TryParse(host, out var ip) && IsLoopbackOrPrivateAddress(ip);
        }

        internal static bool IsLoopbackOrPrivateAddress(IPAddress ip)
        {
            if (ip == null) return false;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip)) return true;

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = ip.GetAddressBytes();
                return b[0] == 10
                    || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                    || (b[0] == 192 && b[1] == 168)
                    || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                    || (b[0] == 169 && b[1] == 254);
            }

            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal) return true;
                byte[] b = ip.GetAddressBytes();
                return (b[0] & 0xFE) == 0xFC;
            }
            return false;
        }

        internal static bool IsSocketDisconnected(TcpClient client)
        {
            try
            {
                if (client == null || client.Client == null || !client.Connected) return true;
                return client.Client.Poll(0, SelectMode.SelectRead) && client.Client.Available == 0;
            }
            catch
            {
                return true;
            }
        }

        public static LocalProbeResult ProbeLocalHost(string host = "127.0.0.1", int port = DefaultPort, int timeoutMs = 250)
        {
            return LanRoomDiscovery.ProbeTcpEndpoint(host, port, timeoutMs);
        }

        internal static bool TryReadSingleFrame(NetworkStream stream, out PacketType pktType, out byte senderId, out byte[] payload)
        {
            pktType = 0;
            senderId = 0;
            payload = null;
            if (stream == null)
                return false;

            try
            {
                if (stream.CanTimeout && (stream.ReadTimeout == Timeout.Infinite || stream.ReadTimeout <= 0))
                    stream.ReadTimeout = 3000;

                byte[] header = new byte[TcpRxFrameBuffer.HeaderSize];
                int read = 0;
                while (read < TcpRxFrameBuffer.HeaderSize)
                {
                    int n = stream.Read(header, read, TcpRxFrameBuffer.HeaderSize - read);
                    if (n <= 0) return false;
                    read += n;
                }
                if (header[0] != 0x54 || header[1] != 0x42) return false;
                pktType = (PacketType)header[2];
                senderId = header[3];
                int payloadLen = BitConverter.ToInt32(header, 4);
                if (payloadLen < 0 || payloadLen > 4 * 1024 * 1024) return false;
                payload = new byte[payloadLen];
                int offset = 0;
                while (offset < payloadLen)
                {
                    int n = stream.Read(payload, offset, payloadLen - offset);
                    if (n <= 0) return false;
                    offset += n;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool ReadAvailableFrames(TcpPeerSendWorker peerWorker, byte defaultSenderId)
        {
            if (peerWorker == null || peerWorker.IsDisposed || peerWorker.IsFaulted)
                return false;

            var socket = peerWorker.Client?.Client;
            var stream = peerWorker.Stream;
            var rxBuffer = peerWorker.RxBuffer;
            if (socket == null || stream == null || rxBuffer == null)
                return false;

            try
            {
                while (IsActive && !peerWorker.IsDisposed && !peerWorker.IsFaulted)
                {
                    var status = rxBuffer.TryReadNextFrame(
                        socket,
                        stream,
                        defaultSenderId,
                        out byte senderId,
                        out PacketType pktType,
                        out byte[] payload);

                    if (status == TcpRxFeedStatus.NeedMoreData)
                        return true;

                    if (status == TcpRxFeedStatus.EndOfStream)
                        return false;

                    if (status == TcpRxFeedStatus.InvalidFrame)
                    {
                        ModLogger.Warn($"[LocalTcpLoopbackTransport] {rxBuffer.LastError}; closing stream.");
                        return false;
                    }

                    using (var ms = new MemoryStream(payload ?? Array.Empty<byte>(), false))
                    using (var reader = new BinaryReader(ms))
                    {
                        HandleInternalOrDispatch(senderId, pktType, reader);
                    }
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void HandleInternalOrDispatch(byte senderId, PacketType pktType, BinaryReader reader)
        {
            if (IsHost && pktType == PacketType.HandshakeRequest)
            {
                string clientName = reader.ReadString();
                string version = reader.ReadString();
                bool clientLocalLan = reader.BaseStream.Position < reader.BaseStream.Length
                    && reader.ReadBoolean();
                string localVerTag = ModInfo.HandshakeVersionTag;
                bool versionMatched = string.Equals(version, localVerTag, StringComparison.Ordinal);
                if (!versionMatched)
                    ModLogger.Warn($"[LocalTcpLoopbackTransport] Version mismatch! Host={localVerTag}, Client({clientName})={version}");
                else
                    ModLogger.Info($"[LocalTcpLoopbackTransport] Handshake from {clientName} (ver={version}, localLan={clientLocalLan}).");
                var peer = new PeerInfo
                {
                    PlayerId = senderId,
                    FactionSlot = senderId,
                    PlayerName = $"{clientName}#{senderId}",
                    IsReady = false,
                    IsLocalOrPrivateLan = clientLocalLan
                };
                List<PeerInfo> peersSnapshot;
                lock (_discoverySnapshotLock)
                {
                    _peers.RemoveAll(p => p.PlayerId == senderId);
                    _peers.Add(peer);
                    peersSnapshot = new List<PeerInfo>(_peers);
                }
                _tcpPeerBw[senderId] = new TcpPeerBwState { ConnectedTs = Stopwatch.GetTimestamp() };
                _direct?.RemovePeer(senderId);
                _mpCmd.ResetPeer(senderId, bumpTxGeneration: true);
                if (versionMatched) _peerSupportsMultipath.Add(senderId);
                else _peerSupportsMultipath.Remove(senderId);

                SendToPeer(senderId, SendChannel.ReliableCommand, PacketType.HandshakeAccept, w =>
                {
                    w.Write(senderId);
                    w.Write((byte)peersSnapshot.Count);
                    foreach (var p in peersSnapshot)
                    {
                        w.Write(p.PlayerId);
                        w.Write(p.PlayerName);
                        w.Write(p.IsReady);
                    }
                    w.Write(localVerTag);
                    w.Write((byte)peersSnapshot.Count);
                    foreach (var p in peersSnapshot)
                        w.Write(p.EffectiveFactionSlot);
                });

                if (_direct != null)
                {
                    _direct.SetLocalPlayerId(LocalPlayerId);
                    _direct.RefreshExternalCandidatesAsync();
                    SendDirectCandidatesOverTcp(senderId);
                }

                OnPeerConnected?.Invoke(peer);
                if (!versionMatched)
                    OnVersionMismatch?.Invoke(clientName, localVerTag, version);
                return;
            }

            if (!IsHost && pktType == PacketType.HandshakeAccept)
            {
                LocalPlayerId = reader.ReadByte();
                byte count = reader.ReadByte();
                var parsedPeers = new List<PeerInfo>(count);
                for (int i = 0; i < count; i++)
                {
                    byte pid = reader.ReadByte();
                    parsedPeers.Add(new PeerInfo
                    {
                        PlayerId = pid,
                        FactionSlot = pid,
                        PlayerName = reader.ReadString(),
                        IsReady = reader.ReadBoolean()
                    });
                }
                string hostVersion = reader.BaseStream.Position < reader.BaseStream.Length
                    ? reader.ReadString()
                    : "<=0.1.2";
                if (reader.BaseStream.Position < reader.BaseStream.Length)
                {
                    byte slotCount = reader.ReadByte();
                    for (int i = 0; i < slotCount && reader.BaseStream.Position < reader.BaseStream.Length; i++)
                    {
                        byte slot = reader.ReadByte();
                        if (i < parsedPeers.Count && slot >= 1 && slot <= 3)
                            parsedPeers[i].FactionSlot = slot;
                    }
                }
                PeerInfo localPeerInfo;
                string hostNameForMismatch;
                int peerCount;
                lock (_discoverySnapshotLock)
                {
                    _peers.Clear();
                    _peers.AddRange(parsedPeers);
                    localPeerInfo = _peers.Find(p => p.PlayerId == LocalPlayerId);
                    hostNameForMismatch = _peers.Find(p => p.PlayerId == 1)?.PlayerName ?? "Host";
                    peerCount = _peers.Count;
                }
                string localVerTag = ModInfo.HandshakeVersionTag;
                bool hostVerMatched = string.Equals(hostVersion, localVerTag, StringComparison.Ordinal);
                _mpCmd.ResetPeer(1, bumpTxGeneration: true);
                if (hostVerMatched) _peerSupportsMultipath.Add(1);
                else _peerSupportsMultipath.Remove(1);
                if (_direct != null)
                {
                    _direct.SetLocalPlayerId(LocalPlayerId);
                    _direct.RefreshExternalCandidatesAsync();
                    SendDirectCandidatesOverTcp(1);
                }
                ModLogger.Info($"[LocalTcpLoopbackTransport] HandshakeAccepted! LocalPlayerId={LocalPlayerId}, Peers={peerCount}, HostVer={hostVersion}");
                OnPeerConnected?.Invoke(localPeerInfo);
                if (!hostVerMatched)
                {
                    ModLogger.Warn($"[LocalTcpLoopbackTransport] Version mismatch! Client={localVerTag}, Host({hostNameForMismatch})={hostVersion}");
                    OnVersionMismatch?.Invoke(hostNameForMismatch, localVerTag, hostVersion);
                }
                return;
            }

            if (pktType == PacketType.MultipathCmdEnvelope)
            {
                _mpCmd.ReceiveEnvelope(senderId, pathTag: 0, reader, OnPacketReceived);
                return;
            }
            if (pktType == PacketType.DirectEndpointExchange)
            {
                HandleDirectEndpointExchangeOverTcp(senderId, reader);
                return;
            }
            if (pktType == PacketType.DirectCutoverSync)
            {
                HandleDirectCutoverSyncOverTcp(senderId, reader);
                return;
            }
            if (pktType == PacketType.DirectFallbackBatch)
            {
                HandleDirectFallbackBatchOverTcp(senderId, reader);
                return;
            }
            if (pktType == PacketType.BandwidthProbeChunk)
            {
                HandleTcpBandwidthProbeChunk(senderId, reader);
                return;
            }
            if (pktType == PacketType.BandwidthProbeAck)
            {
                HandleTcpBandwidthProbeAck(senderId, reader);
                return;
            }

            OnPacketReceived?.Invoke(senderId, pktType, reader);
        }

        private void InitializeDirectSidecar(bool isHost)
        {
            DisposeDirectSidecar();
            try
            {
                _direct = new DirectFastPathManager(isHost);
                _direct.SetLocalPlayerId(LocalPlayerId);
                _direct.LocalCandidatesUpdated = (cands, token) =>
                    _mainThreadActions.Enqueue(() => BroadcastDirectCandidatesOverTcp(cands, token));
                _direct.PeerDirectCutoverNeeded = (peerId, _) =>
                    _mainThreadActions.Enqueue(() => SendDirectCutoverOverTcp(peerId));
                _direct.PeerFallbackTriggered = (peerId, msgs) =>
                {
                    long bulkBytes = 0;
                    if (msgs != null)
                    {
                        for (int i = 0; i < msgs.Count; i++)
                        {
                            if (msgs[i].Channel != SendChannel.ReliableCommand && msgs[i].Payload != null)
                                bulkBytes += msgs[i].Payload.Length;
                        }
                    }
                    if (bulkBytes > 0)
                        _pendingFallbackBulkBytes.AddOrUpdate(peerId, bulkBytes, (_, cur) => cur + bulkBytes);
                    _mainThreadActions.Enqueue(() =>
                    {
                        try
                        {
                            SendFallbackBatchOverTcp(peerId, msgs);
                        }
                        finally
                        {
                            if (bulkBytes > 0)
                                SubtractFallbackBulkPendingBytes(peerId, bulkBytes);
                        }
                    });
                };
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LocalTcpLoopbackTransport] DirectFastPath sidecar init skipped (TCP remains active): {ex.Message}");
                _direct = null;
            }
        }

        private void SubtractFallbackBulkPendingBytes(byte peerId, long bytes)
        {
            if (bytes <= 0) return;
            _pendingFallbackBulkBytes.AddOrUpdate(peerId, 0L, (_, cur) => cur > bytes ? cur - bytes : 0L);
        }

        private void DisposeDirectSidecar()
        {
            _nextDirectRetryTs = 0;
            _pendingFallbackBulkBytes.Clear();
            while (_mainThreadActions.TryDequeue(out _)) { }
            try { _direct?.Dispose(); } catch { }
            _direct = null;
        }

        private void PumpDirectSidecarRetry()
        {
            if (_direct == null || !IsActive || _clients.Count == 0) return;
            if (!_direct.HasUnverifiedPeers()) return;
            long nowTs = Stopwatch.GetTimestamp();
            double swToMs = 1000.0 / Stopwatch.Frequency;
            if (_nextDirectRetryTs != 0 && (nowTs - _nextDirectRetryTs) * swToMs < 3500.0)
                return;
            _nextDirectRetryTs = nowTs;
            _direct.RefreshExternalCandidatesAsync();
            var cands = _direct.GetLocalCandidatesSnapshot();
            if (cands != null && cands.Count > 0)
            {
                for (int i = 0; i < _clients.Count; i++)
                {
                    byte pid = _clients[i].PeerId;
                    if (!_direct.IsPeerDirectActive(pid))
                        SendDirectCandidatesPayloadOverTcp(pid, cands, _direct.SessionToken);
                }
            }
        }

        private void SendDirectCandidatesOverTcp(byte targetPlayerId)
        {
            if (_direct == null || targetPlayerId == 0) return;
            var cands = _direct.GetLocalCandidatesSnapshot();
            SendDirectCandidatesPayloadOverTcp(targetPlayerId, cands, _direct.SessionToken);
        }

        private void BroadcastDirectCandidatesOverTcp(IReadOnlyList<DirectEndpointCandidate> cands, ulong token)
        {
            if (!IsActive || _direct == null || cands == null || cands.Count == 0) return;
            if (IsHost)
            {
                for (int i = 0; i < _clients.Count; i++)
                    SendDirectCandidatesPayloadOverTcp(_clients[i].PeerId, cands, token);
            }
            else if (LocalPlayerId != 0)
            {
                SendDirectCandidatesPayloadOverTcp(1, cands, token);
            }
        }

        private void SendDirectCandidatesPayloadOverTcp(byte targetPlayerId, IReadOnlyList<DirectEndpointCandidate> cands, ulong token)
        {
            if (cands == null || cands.Count == 0) return;
            SendToPeer(targetPlayerId, SendChannel.ReliableCommand, PacketType.DirectEndpointExchange, w =>
            {
                w.Write(token);
                int maxCount = Math.Min(cands.Count, 24);
                w.Write((byte)maxCount);
                for (int i = 0; i < maxCount; i++)
                {
                    var c = cands[i];
                    byte[] ipBytes = c.Address.GetAddressBytes();
                    w.Write((byte)c.Kind);
                    w.Write((byte)ipBytes.Length);
                    w.Write(ipBytes);
                    w.Write((ushort)c.Port);
                }
            });
        }

        private void HandleDirectEndpointExchangeOverTcp(byte senderId, BinaryReader reader)
        {
            if (_direct == null || senderId == 0) return;
            ulong token = reader.ReadUInt64();
            byte count = reader.ReadByte();
            var list = new List<DirectEndpointCandidate>(count);
            for (int i = 0; i < count; i++)
            {
                var kind = (DirectCandidateKind)reader.ReadByte();
                byte ipLen = reader.ReadByte();
                byte[] ipBytes = reader.ReadBytes(ipLen);
                ushort port = reader.ReadUInt16();
                if (ipBytes.Length == 4 || ipBytes.Length == 16)
                {
                    list.Add(new DirectEndpointCandidate
                    {
                        Kind = kind,
                        Address = new IPAddress(ipBytes),
                        Port = port
                    });
                }
            }
            _direct.SetRemotePeerCandidates(senderId, token, list);
        }

        private void SendDirectCutoverOverTcp(byte peerId)
        {
            if (!IsActive || _direct == null || peerId == 0 || _direct.IsPeerDirectActive(peerId)) return;
            _direct.GetTxNextSeqs(peerId, out uint cmdNextSeq, out uint bulkNextSeq);
            SendToPeer(peerId, SendChannel.ReliableCommand, PacketType.DirectCutoverSync, w =>
            {
                w.Write((byte)0);
                w.Write(cmdNextSeq);
                w.Write(bulkNextSeq);
            });
        }

        private void HandleDirectCutoverSyncOverTcp(byte senderId, BinaryReader reader)
        {
            if (senderId == 0 || _direct == null) return;
            byte phase = reader.ReadByte();
            if (reader.BaseStream.Position + 8 <= reader.BaseStream.Length)
            {
                uint remoteCmdNextSeq = reader.ReadUInt32();
                uint remoteBulkNextSeq = reader.ReadUInt32();
                _direct.SyncRxExpectedSeq(senderId, remoteCmdNextSeq, remoteBulkNextSeq);
            }
            if (phase == 0)
            {
                _direct.GetTxNextSeqs(senderId, out uint cmdNextSeq, out uint bulkNextSeq);
                SendToPeer(senderId, SendChannel.ReliableCommand, PacketType.DirectCutoverSync, w =>
                {
                    w.Write((byte)1);
                    w.Write(cmdNextSeq);
                    w.Write(bulkNextSeq);
                });
                return;
            }
            _direct.EnableDirectTxAfterBarrier(senderId, true);
        }

        private void SendFallbackBatchOverTcp(byte peerId, List<DirectFastPathManager.FallbackMessage> msgs)
        {
            if (!IsActive || msgs == null || msgs.Count == 0) return;
            uint cmdNextSeq = 1;
            uint bulkNextSeq = 1;
            _direct?.GetTxNextSeqs(peerId, out cmdNextSeq, out bulkNextSeq);

            int idx = 0;
            while (idx < msgs.Count)
            {
                int batchStart = idx;
                int batchBytes = 0;
                while (idx < msgs.Count)
                {
                    int entryBytes = 10 + (msgs[idx].Payload?.Length ?? 0);
                    if (idx > batchStart && batchBytes + entryBytes > MaxTcpFallbackBatchPayloadBytes)
                        break;
                    batchBytes += entryBytes;
                    idx++;
                }

                int batchCount = idx - batchStart;
                SendToPeer(peerId, SendChannel.ReliableOrdered, PacketType.DirectFallbackBatch, w =>
                {
                    w.Write(cmdNextSeq);
                    w.Write(bulkNextSeq);
                    w.Write((ushort)batchCount);
                    for (int i = batchStart; i < idx; i++)
                    {
                        var m = msgs[i];
                        w.Write(m.MsgId);
                        w.Write((byte)m.Channel);
                        w.Write((byte)m.Type);
                        byte[] payload = m.Payload ?? Array.Empty<byte>();
                        w.Write(payload.Length);
                        if (payload.Length > 0) w.Write(payload);
                    }
                });
            }
        }

        private void HandleDirectFallbackBatchOverTcp(byte senderId, BinaryReader reader)
        {
            uint remoteCmdNextSeq = reader.ReadUInt32();
            uint remoteBulkNextSeq = reader.ReadUInt32();
            _direct?.SyncRxExpectedSeq(senderId, remoteCmdNextSeq, remoteBulkNextSeq);

            ushort count = reader.ReadUInt16();
            for (int i = 0; i < count; i++)
            {
                uint msgId = reader.ReadUInt32();
                var channel = (SendChannel)reader.ReadByte();
                var innerType = (PacketType)reader.ReadByte();
                int len = reader.ReadInt32();
                byte[] payload = len > 0 ? reader.ReadBytes(len) : Array.Empty<byte>();

                if (_direct != null && _direct.WasMessageDeliveredViaDirect(senderId, channel, msgId))
                    continue;

                using (var ms = new MemoryStream(payload, false))
                using (var innerReader = new BinaryReader(ms))
                {
                    if (innerType == PacketType.MultipathCmdEnvelope)
                        _mpCmd.ReceiveEnvelope(senderId, pathTag: 1, innerReader, OnPacketReceived);
                    else
                        OnPacketReceived?.Invoke(senderId, innerType, innerReader);
                }
            }
        }

        private void PumpTcpBandwidthProbes()
        {
            if (!IsActive || !IsHost || !ShouldEnableDirectSidecar || _clients.Count == 0) return;
            long nowTs = Stopwatch.GetTimestamp();
            double swToMs = 1000.0 / Stopwatch.Frequency;

            for (int c = 0; c < _clients.Count; c++)
            {
                var worker = _clients[c];
                byte pid = worker.PeerId;
                if (worker.PendingBulkBytes > 0) continue;
                if (_direct != null && _direct.TryGetPeerBulkPendingBytes(pid, out long dp) && dp > 0) continue;

                if (!_tcpPeerBw.TryGetValue(pid, out var st))
                {
                    st = new TcpPeerBwState { ConnectedTs = nowTs };
                    _tcpPeerBw[pid] = st;
                }

                double sinceConnectMs = (nowTs - st.ConnectedTs) * swToMs;
                if (sinceConnectMs < 900.0) continue;

                double sinceLastProbeMs = st.LastProbeSentTs > 0 ? (nowTs - st.LastProbeSentTs) * swToMs : double.MaxValue;
                bool inActiveMatch = Sync.CoopSessionManager.IsInSyncedLevel
                    || Sync.CoopSessionManager.IsSnapshotReloadOrBarrierInProgress
                    || !Sync.CoopSessionManager.IsLobbySettledForBandwidthProbe;
                bool needsWarmup = !inActiveMatch && !st.WarmupDone && sinceLastProbeMs >= 4000.0;
                bool needsBurst = !inActiveMatch && st.WarmupDone && st.MeasuredBulkKbps == 0 && sinceLastProbeMs >= 6000.0;
                bool needsRefresh = !inActiveMatch && st.MeasuredBulkKbps > 0 && sinceLastProbeMs >= 90000.0;
                if (!needsWarmup && !needsBurst && !needsRefresh) continue;

                st.LastProbeSentTs = nowTs;
                ushort probeId = st.NextProbeId++;
                if (probeId == 0) probeId = st.NextProbeId++;

                if (!st.WarmupDone)
                {
                    long startTs = Stopwatch.GetTimestamp();
                    byte[] frame = BuildFrame(LocalPlayerId, PacketType.BandwidthProbeChunk, w =>
                    {
                        w.Write(probeId);
                        w.Write((byte)0);
                        w.Write((byte)1);
                        w.Write(startTs);
                        w.Write((ushort)0);
                    });
                    worker.Enqueue(SendChannel.ReliableOrdered, frame);
                }
                else
                {
                    long startTs = Stopwatch.GetTimestamp();
                    for (int i = 0; i < TcpBwProbeChunks; i++)
                    {
                        byte idx = (byte)i;
                        byte[] frame = BuildFrame(LocalPlayerId, PacketType.BandwidthProbeChunk, w =>
                        {
                            w.Write(probeId);
                            w.Write(idx);
                            w.Write((byte)TcpBwProbeChunks);
                            w.Write(startTs);
                            w.Write((ushort)TcpBwProbePadBytes);
                            w.Write(SharedTcpProbePad, 0, TcpBwProbePadBytes);
                        });
                        worker.Enqueue(SendChannel.ReliableOrdered, frame);
                    }
                }
                break;
            }
        }

        private void HandleTcpBandwidthProbeChunk(byte senderId, BinaryReader reader)
        {
            if (reader.BaseStream.Length - reader.BaseStream.Position < 14) return;
            ushort probeId = reader.ReadUInt16();
            byte idx = reader.ReadByte();
            byte total = reader.ReadByte();
            long senderStartTs = reader.ReadInt64();
            ushort padLen = reader.ReadUInt16();
            int chunkWireBytes = 14 + padLen;
            if (padLen > 0 && reader.BaseStream.Position + padLen <= reader.BaseStream.Length)
                reader.BaseStream.Seek(padLen, SeekOrigin.Current);

            long nowTs = Stopwatch.GetTimestamp();
            byte peerKey = senderId != 0 ? senderId : (byte)1;
            if (!_tcpPeerBw.TryGetValue(peerKey, out var st))
            {
                st = new TcpPeerBwState { ConnectedTs = nowTs };
                _tcpPeerBw[peerKey] = st;
            }

            if (st.RxProbeId != probeId || idx == 0)
            {
                st.RxProbeId = probeId;
                st.RxFirstTs = nowTs;
                st.RxLastTs = nowTs;
                st.RxTotalBytes = chunkWireBytes;
            }
            else
            {
                st.RxLastTs = nowTs;
                st.RxTotalBytes += chunkWireBytes;
            }

            if (idx + 1 >= total)
            {
                long recvSpanUs = (long)((st.RxLastTs - st.RxFirstTs) * 1000000.0 / Stopwatch.Frequency);
                int rxBytes = st.RxTotalBytes;
                SendToPeer(1, SendChannel.ReliableCommand, PacketType.BandwidthProbeAck, w =>
                {
                    w.Write(probeId);
                    w.Write(total);
                    w.Write(rxBytes);
                    w.Write(recvSpanUs);
                    w.Write(senderStartTs);
                });
            }
        }

        private void HandleTcpBandwidthProbeAck(byte senderId, BinaryReader reader)
        {
            if (!IsHost || senderId == 0) return;
            if (reader.BaseStream.Length - reader.BaseStream.Position < 23) return;
            ushort probeId = reader.ReadUInt16();
            byte total = reader.ReadByte();
            int rxBytes = reader.ReadInt32();
            long recvSpanUs = reader.ReadInt64();
            long senderStartTs = reader.ReadInt64();

            long nowTs = Stopwatch.GetTimestamp();
            double roundTripMs = Math.Max(0.5, (nowTs - senderStartTs) * 1000.0 / Stopwatch.Frequency);
            if (!_tcpPeerBw.TryGetValue(senderId, out var st))
            {
                st = new TcpPeerBwState { ConnectedTs = nowTs };
                _tcpPeerBw[senderId] = st;
            }

            if (total <= 1 || rxBytes < 1024)
            {
                st.BaseRttMs = st.BaseRttMs <= 0.0 ? roundTripMs : Math.Min(st.BaseRttMs, roundTripMs);
                st.WarmupDone = true;
                st.LastProbeSentTs = 0;
                return;
            }

            double baseRtt = st.BaseRttMs > 0.0 ? st.BaseRttMs : 20.0;
            double recvSpanMs = Math.Max(0.4, recvSpanUs / 1000.0);
            double rttSubMs = Math.Max(0.6, roundTripMs - baseRtt * 0.90);
            double effectiveMs = Math.Max(recvSpanMs, rttSubMs);
            uint kbps = (uint)Math.Max(16.0, Math.Min(500000.0, (rxBytes / 1024.0) / (effectiveMs / 1000.0)));

            st.MeasuredBulkKbps = st.MeasuredBulkKbps == 0
                ? kbps
                : (uint)(st.MeasuredBulkKbps * 0.4 + kbps * 0.6);

            ResolvePeerBulkRoute(senderId, out bool useSidecar, out string bestBulk, out uint bestKbps);
            ModLogger.Info($"[LocalTcpLoopbackTransport] Idle TCP BW probe P{senderId}: {st.MeasuredBulkKbps:N0} KB/s (baseRtt={baseRtt:F1}ms, xfer={effectiveMs:F1}ms) -> SelectedBulkPath=\"{bestBulk}\" ({bestKbps:N0} KB/s, useDirectSidecar={useSidecar})");
        }

        public void SyncPeers(IEnumerable<PeerInfo> peers)
        {
            lock (_discoverySnapshotLock)
            {
                _peers.Clear();
                if (peers == null) return;
                foreach (var p in peers)
                {
                    if (p == null) continue;
                    _peers.Add(new PeerInfo
                    {
                        PlayerId = p.PlayerId,
                        FactionSlot = p.EffectiveFactionSlot,
                        PlayerName = p.PlayerName ?? string.Empty,
                        SteamId64 = p.SteamId64,
                        IsReady = p.IsReady,
                        IsLocalOrPrivateLan = p.IsLocalOrPrivateLan
                    });
                }
            }
        }

        internal static byte[] BuildFrame(byte senderId, PacketType type, Action<BinaryWriter> writePayload)
        {
            using (var payloadMs = new MemoryStream())
            using (var payloadWriter = new BinaryWriter(payloadMs))
            {
                writePayload?.Invoke(payloadWriter);
                payloadWriter.Flush();
                byte[] payloadBytes = payloadMs.ToArray();

                using (var frameMs = new MemoryStream(8 + payloadBytes.Length))
                using (var frameWriter = new BinaryWriter(frameMs))
                {
                    frameWriter.Write((byte)0x54); // 'T'
                    frameWriter.Write((byte)0x42); // 'B'
                    frameWriter.Write((byte)type);
                    frameWriter.Write(senderId);
                    frameWriter.Write(payloadBytes.Length);
                    frameWriter.Write(payloadBytes);
                    frameWriter.Flush();
                    return frameMs.ToArray();
                }
            }
        }

        private static void TryWriteFrame(NetworkStream stream, byte[] frame)
        {
            try
            {
                stream.Write(frame, 0, frame.Length);
                stream.Flush();
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            IsActive = false;
            try { _discoveryResponder?.Dispose(); } catch { }
            _discoveryResponder = null;
            _roomInstanceId = 0;
            DisposeDirectSidecar();
            _mpCmd.ClearAll();
            _peerSupportsMultipath.Clear();
            _tcpPeerBw.Clear();
            _pinnedSnapshotUseSidecar.Clear();
            try { _listener?.Stop(); } catch { }
            _listener = null;

            foreach (var p in _pendingAccepts)
            {
                try { p.Stream?.Close(); p.Client?.Close(); } catch { }
            }
            _pendingAccepts.Clear();

            foreach (var c in _clients)
            {
                try { c.Dispose(); } catch { }
            }
            _clients.Clear();

            try { _hostSendWorker?.Dispose(); } catch { }
            _hostSendWorker = null;
            try { _streamToHost?.Close(); _clientToHost?.Close(); } catch { }
            _streamToHost = null;
            _clientToHost = null;
        }
    }
}
