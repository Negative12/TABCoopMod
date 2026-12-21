using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using Steamworks;
using TABCoopMod.Core;
using TABCoopMod.Localization;

namespace TABCoopMod.Networking
{
    /// <summary>
    /// Steamworks P2P Networking & Lobby Transport built on top of the game's embedded Steamworks.NET (v10.0.0.0).
    /// Supports Steam Lobby creation, Friend Invite overlay, isolated P2P channels (ch2 ReliableCommand,
    /// ch0 ReliableOrdered, ch1 UnreliableSequenced), and automatic Direct UDP Fast-Path upgrade.
    /// </summary>
    public sealed class SteamP2PTransport : INetworkTransport, ITransportDiagnostics
    {
        private struct HeldCommand
        {
            public PacketType Type;
            public byte[] Payload;
        }
        private struct PendingReliableFrame
        {
            public CSteamID TargetSteamId;
            public SendChannel Channel;
            public PacketType Type;
            public byte[] Frame;
        }
        private sealed class SteamPeerBwState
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
        private const int SteamReliableSlowBulkBackpressureBytes = 96 * 1024;
        private const int SteamReliableFastBulkBackpressureBytes = 192 * 1024;
        private const int SteamReliablePumpBudgetBytes = 192 * 1024;
        private const int SteamReliableCmdEmergencyLimitBytes = 512 * 1024;
        private const int StreamBwProbeChunks = 12;
        private const int StreamBwProbeChunkPadBytes = 2716; // ~32 KB burst
        private static readonly byte[] SharedZeroProbePad = new byte[StreamBwProbeChunkPadBytes];
        private static Callback<GameLobbyJoinRequested_t> _globalCbLobbyJoinRequested;
        private static Action<string> _globalInviteHandler;
        private static bool _startupLobbyChecked;
        private static string _pendingInviteLobbyId;

        private CallResult<LobbyCreated_t> _crLobbyCreated;
        private Callback<LobbyEnter_t> _cbLobbyEnter;
        private Callback<LobbyChatUpdate_t> _cbLobbyChatUpdate;
        private Callback<P2PSessionRequest_t> _cbP2PSessionRequest;
        private Callback<P2PSessionConnectFail_t> _cbP2PConnectFail;

        public static void RegisterGlobalInviteListener(Action<string> onInviteAccepted)
        {
            _globalInviteHandler = onInviteAccepted;
            try
            {
                if (_globalCbLobbyJoinRequested == null)
                {
                    _globalCbLobbyJoinRequested = Callback<GameLobbyJoinRequested_t>.Create(param =>
                    {
                        string lobbyId = param.m_steamIDLobby.m_SteamID.ToString();
                        ModLogger.Info($"[SteamP2PTransport] Global Steam Invite accepted! LobbyID={lobbyId}");
                        _pendingInviteLobbyId = lobbyId;
                        _globalInviteHandler?.Invoke(lobbyId);
                    });
                    ModLogger.Info("[SteamP2PTransport] Global GameLobbyJoinRequested_t listener registered.");
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[SteamP2PTransport] Failed to register global invite listener: {ex.Message}");
            }

            if (!_startupLobbyChecked)
            {
                _startupLobbyChecked = true;
                try
                {
                    string[] args = Environment.GetCommandLineArgs();
                    for (int i = 0; i < args.Length - 1; i++)
                    {
                        if (string.Equals(args[i], "+connect_lobby", StringComparison.OrdinalIgnoreCase) &&
                            ulong.TryParse(args[i + 1], out ulong lobbyId) && lobbyId != 0)
                        {
                            ModLogger.Info($"[SteamP2PTransport] Detected startup +connect_lobby {lobbyId}");
                            _pendingInviteLobbyId = lobbyId.ToString();
                            break;
                        }
                    }
                }
                catch { }
            }
        }

        public static string ConsumePendingInviteLobbyId()
        {
            string id = _pendingInviteLobbyId;
            _pendingInviteLobbyId = null;
            return id;
        }

        public static void PumpSteamCallbacksIfNeeded(INetworkTransport activeTransport)
        {
            while (activeTransport is ChaosTransport ct)
                activeTransport = ct.InnerTransport;
            if (activeTransport is SteamP2PTransport) return;
            try
            {
                SteamAPI.RunCallbacks();
            }
            catch { }
        }

        private CSteamID _currentLobbyId = CSteamID.Nil;
        private CSteamID _expectedLobbyId = CSteamID.Nil;
        private CSteamID _hostSteamId = CSteamID.Nil;
        private volatile bool _disposed;
        private long _lobbyCreateStartTs;
        private bool _lobbyCreateTimedOut;
        private readonly List<PeerInfo> _peers = new List<PeerInfo>();
        private readonly Dictionary<byte, CSteamID> _playerToSteamId = new Dictionary<byte, CSteamID>();
        private int _maxPlayers = 3;

        // ---- Peer-loss grace / link-liveness tracking (v0.2.26) ----
        // Steam lobby "left/disconnected" events and P2PSessionConnectFail only describe the Steam control plane.
        // LAN/Virtual-LAN TCP and Direct UDP can stay healthy while Steam hiccups, so a loss event is queued and
        // only applied if no packet from that peer arrives (on ANY path) within PeerLossGraceMs afterwards.
        private sealed class PendingPeerLoss
        {
            public CSteamID SteamId;
            public long QueuedTs;
            public double GraceMs;
            public string Reason;
        }

        private const double PeerLossGraceMs = 10000.0;
        // Peers that have a cached LAN/Virtual-LAN route keep re-probing it on their own, so an unclean Steam
        // "Disconnected" gets a longer window for that Steam-independent route to come back before we drop the slot.
        private const double PeerLossLanRediscoveryGraceMs = 45000.0;
        private const double RecentlyLostRetainMs = 10 * 60 * 1000.0;
        // Read from the LAN accept thread-pool (ValidateLanTcpRemotePeer) and written on the main thread.
        private readonly ConcurrentDictionary<ulong, KeyValuePair<byte, long>> _recentlyLostSteam = new ConcurrentDictionary<ulong, KeyValuePair<byte, long>>();
        private readonly ConcurrentDictionary<byte, ulong> _lanValidatedSteam = new ConcurrentDictionary<byte, ulong>();
        private readonly Dictionary<byte, PendingPeerLoss> _pendingPeerLoss = new Dictionary<byte, PendingPeerLoss>();
        private readonly Dictionary<byte, long> _peerLastRxTs = new Dictionary<byte, long>();
        private ulong _localSteamId64Cache;

        /// <summary>True when Steam reported THIS machine as having left/lost the lobby (Steam backend blip).</summary>
        public bool LocalLobbyMembershipLost { get; private set; }

        private ulong GetLocalSteamId64()
        {
            if (_localSteamId64Cache != 0) return _localSteamId64Cache;
            try { _localSteamId64Cache = SteamUser.GetSteamID().m_SteamID; } catch { }
            return _localSteamId64Cache;
        }

        private void NoteRx(byte playerId)
        {
            if (playerId == 0) return;
            _peerLastRxTs[playerId] = Stopwatch.GetTimestamp();
        }

        /// <summary>Milliseconds since ANY packet (Steam, LAN TCP or Direct UDP) arrived from the peer; MaxValue if never.</summary>
        public double GetMsSinceLastRx(byte playerId)
        {
            if (!_peerLastRxTs.TryGetValue(playerId, out long ts)) return double.MaxValue;
            return Math.Max(0.0, (Stopwatch.GetTimestamp() - ts) * 1000.0 / Stopwatch.Frequency);
        }

        private void QueuePeerLoss(byte playerId, CSteamID steamId, string reason, bool uncleanDisconnect)
        {
            if (playerId == 0 || playerId == LocalPlayerId) return;
            if (_pendingPeerLoss.ContainsKey(playerId)) return;
            bool lanRoute = _lanTcp != null && _lanTcp.HasRemoteCandidates(playerId);
            double graceMs = (uncleanDisconnect && lanRoute) ? PeerLossLanRediscoveryGraceMs : PeerLossGraceMs;
            _pendingPeerLoss[playerId] = new PendingPeerLoss
            {
                SteamId = steamId,
                QueuedTs = Stopwatch.GetTimestamp(),
                GraceMs = graceMs,
                Reason = reason ?? string.Empty
            };
            ModLogger.Info($"[SteamP2PTransport] Peer loss queued for P{playerId} ({reason}); will apply in {graceMs / 1000.0:F0}s unless any path still delivers packets{(graceMs > PeerLossGraceMs ? " (LAN/VLAN rediscovery window)" : string.Empty)}.");
        }

        private void ProcessPendingPeerLoss()
        {
            if (_pendingPeerLoss.Count == 0) return;
            List<byte> done = null;
            long now = Stopwatch.GetTimestamp();
            foreach (var kv in _pendingPeerLoss)
            {
                byte pid = kv.Key;
                var loss = kv.Value;
                bool alive = _peerLastRxTs.TryGetValue(pid, out long rxTs) && rxTs > loss.QueuedTs;
                double ageMs = (now - loss.QueuedTs) * 1000.0 / Stopwatch.Frequency;
                if (alive)
                {
                    ModLogger.Info($"[SteamP2PTransport] Peer loss for P{pid} cancelled ({loss.Reason}): packets still arriving on another path.");
                    if (done == null) done = new List<byte>(2);
                    done.Add(pid);
                    continue;
                }
                if (ageMs < loss.GraceMs) continue;

                if (done == null) done = new List<byte>(2);
                done.Add(pid);
                ApplyPeerLoss(pid, loss.SteamId, loss.Reason);
            }

            if (done != null)
            {
                for (int i = 0; i < done.Count; i++)
                    _pendingPeerLoss.Remove(done[i]);
            }
        }

        private void ApplyPeerLoss(byte disconnectedPlayerId, CSteamID leftSteamId, string reason)
        {
            // Mapping may have been re-pointed (peer re-handshaked from a new session); only drop what still matches.
            if (_playerToSteamId.TryGetValue(disconnectedPlayerId, out var currentSid)
                && leftSteamId.IsValid() && currentSid != leftSteamId)
            {
                ModLogger.Info($"[SteamP2PTransport] Peer loss for P{disconnectedPlayerId} skipped: slot is now owned by SteamID={currentSid.m_SteamID}.");
                return;
            }

            _playerToSteamId.Remove(disconnectedPlayerId);
            _peers.RemoveAll(p => p.PlayerId == disconnectedPlayerId || (leftSteamId.IsValid() && p.SteamId64 == leftSteamId.m_SteamID));
            _lanTcpCutoverPendingTs.Remove(disconnectedPlayerId);
            _lanTcpCutoverHoldQueue.Remove(disconnectedPlayerId);
            _cutoverPendingTs.Remove(disconnectedPlayerId);
            _cutoverHoldQueue.Remove(disconnectedPlayerId);
            _peerLanTcpBw.Remove(disconnectedPlayerId);
            _peerSteamBw.Remove(disconnectedPlayerId);
            _pinnedSnapshotRouteMode.Remove(disconnectedPlayerId);
            _peerLastRxTs.Remove(disconnectedPlayerId);
            _peerSupportsMultipath.Remove(disconnectedPlayerId);
            _peerRecentFallbackUntilTs.Remove(disconnectedPlayerId);
            _peerVlanRttBloatStreaks.Remove(disconnectedPlayerId);
            _peerTransportInstanceIds.Remove(disconnectedPlayerId);
            _peerLanFirstRetryTs.Remove(disconnectedPlayerId);
            _peerDirectFirstRetryTs.Remove(disconnectedPlayerId);
            _mpCmd.ResetPeer(disconnectedPlayerId, bumpTxGeneration: false);
            if (IsHost && leftSteamId.IsValid())
                _recentlyLostSteam[leftSteamId.m_SteamID] = new KeyValuePair<byte, long>(disconnectedPlayerId, Stopwatch.GetTimestamp());
            _lanTcp?.RemovePeer(disconnectedPlayerId);
            _direct?.RemovePeer(disconnectedPlayerId);
            ClearReliableQueue(leftSteamId.m_SteamID);
            ModLogger.Info($"[SteamP2PTransport] Peer loss applied: SteamID={leftSteamId.m_SteamID} -> PlayerId={disconnectedPlayerId} ({reason}).");
            OnPeerDisconnected?.Invoke(disconnectedPlayerId);
        }

        /// <summary>
        /// Client-side re-handshake: re-enters the remembered lobby when Steam dropped our membership, re-sends the
        /// handshake to the Host's SteamID and re-advertises LAN/Direct candidates. Safe to call repeatedly.
        /// </summary>
        public bool TryReconnectToHost(out string note)
        {
            note = string.Empty;
            if (_disposed || IsHost || !IsActive || !_hostSteamId.IsValid()) return false;
            var steps = new List<string>(4);
            try
            {
                if (LocalLobbyMembershipLost && _expectedLobbyId.IsValid())
                {
                    SteamMatchmaking.JoinLobby(_expectedLobbyId);
                    steps.Add("JoinLobby");
                }

                SendHandshakeToHost();
                steps.Add("Handshake");

                // Steam signalling may be unavailable while a LAN/Virtual-LAN stream to the Host is still alive (or is
                // re-established by the LAN prober on its own): handshake over it so the Host starts the late-join resync.
                bool steamDown = LocalLobbyMembershipLost;
                try { steamDown = steamDown || !SteamUser.BLoggedOn(); } catch { steamDown = true; }
                if (steamDown && _lanTcp != null)
                {
                    byte[] lanHs = SerializePayload(w =>
                    {
                        string nm = null;
                        try { nm = SteamFriends.GetPersonaName(); } catch { }
                        w.Write(nm ?? "Client");
                        w.Write(ModInfo.HandshakeVersionTag);
                        w.Write(_localTransportInstanceId);
                    });
                    if (_lanTcp.TrySendCommittedControlPacket(1, SendChannel.ReliableCommand, PacketType.HandshakeRequest, lanHs))
                        steps.Add("LanHandshake");
                    else
                        steps.Add("LanProbePending");
                }

                ulong mine = GetLocalSteamId64();
                _lanTcp?.SetLocalIdentity(LocalPlayerId, mine);
                _lanTcp?.RefreshLocalCandidatesIfChanged();
                SendLanTcpCandidatesToPeer(1);
                _direct?.RefreshExternalCandidatesAsync();
                SendDirectCandidatesToPeer(1);
                steps.Add("Candidates");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[SteamP2PTransport] TryReconnectToHost failed: {ex.Message}");
                note = ex.Message;
                return false;
            }
            note = string.Join("+", steps);
            return true;
        }

        private const byte SnapshotRouteLanTcp = 0;
        private const byte SnapshotRouteDirectUdp = 1;
        private const byte SnapshotRouteSteamP2P = 2;
        private const double LanTcpCutoverHoldTimeoutMs = 500.0;
        private const double DirectCutoverHoldTimeoutMs = 600.0;

        private LanTcpUpgradeManager _lanTcp;
        private DirectFastPathManager _direct;
        private readonly MultipathCmdSequencer _mpCmd = new MultipathCmdSequencer("SteamP2P");
        private readonly HashSet<byte> _peerSupportsMultipath = new HashSet<byte>();
        private readonly Dictionary<byte, long> _peerRecentFallbackUntilTs = new Dictionary<byte, long>();
        private readonly Dictionary<byte, int> _peerVlanRttBloatStreaks = new Dictionary<byte, int>();
        private readonly ConcurrentQueue<Action> _mainThreadActions = new ConcurrentQueue<Action>();
        private readonly Dictionary<byte, long> _lanTcpCutoverPendingTs = new Dictionary<byte, long>();
        private readonly Dictionary<byte, List<HeldCommand>> _lanTcpCutoverHoldQueue = new Dictionary<byte, List<HeldCommand>>();
        private readonly Dictionary<byte, long> _cutoverPendingTs = new Dictionary<byte, long>();
        private readonly Dictionary<byte, List<HeldCommand>> _cutoverHoldQueue = new Dictionary<byte, List<HeldCommand>>();
        // Isolate ReliableCommand queue from ReliableOrdered bulk queue so small unit/turn commands
        // never wait in FIFO head-of-line queue behind large PosDrift / Snapshot transfers.
        private readonly Dictionary<ulong, Queue<PendingReliableFrame>> _reliableCmdSendQueues = new Dictionary<ulong, Queue<PendingReliableFrame>>();
        private readonly Dictionary<ulong, Queue<PendingReliableFrame>> _reliableBulkSendQueues = new Dictionary<ulong, Queue<PendingReliableFrame>>();
        private readonly ConcurrentDictionary<byte, long> _pendingFallbackBulkBytes = new ConcurrentDictionary<byte, long>();
        private readonly ConcurrentDictionary<ulong, long> _lastSteamOrderedEnqueueTs = new ConcurrentDictionary<ulong, long>();
        private const double RecentSteamOrderedWindowMs = 15000.0;
        private readonly Dictionary<ulong, long> _lastSendFailWarnTs = new Dictionary<ulong, long>();
        private readonly Dictionary<byte, SteamPeerBwState> _peerLanTcpBw = new Dictionary<byte, SteamPeerBwState>();
        private readonly Dictionary<byte, SteamPeerBwState> _peerSteamBw = new Dictionary<byte, SteamPeerBwState>();
        private readonly Dictionary<byte, byte> _pinnedSnapshotRouteMode = new Dictionary<byte, byte>();
        private readonly uint _localTransportInstanceId = GenerateNonZeroTransportInstanceId();
        private readonly Dictionary<byte, uint> _peerTransportInstanceIds = new Dictionary<byte, uint>();
        private readonly Dictionary<byte, long> _peerLanFirstRetryTs = new Dictionary<byte, long>();
        private readonly Dictionary<byte, long> _peerDirectFirstRetryTs = new Dictionary<byte, long>();

        private static uint GenerateNonZeroTransportInstanceId()
        {
            byte[] b = Guid.NewGuid().ToByteArray();
            uint id = BitConverter.ToUInt32(b, 0) ^ (uint)Environment.TickCount;
            return id != 0 ? id : 0x54424944u;
        }

        public bool IsActive { get; private set; }
        public bool IsHost { get; private set; }
        public byte LocalPlayerId { get; private set; } = 1;
        public CSteamID CurrentLobbyId => _currentLobbyId;
        public string LobbyError { get; private set; }
        public string LobbyErrorDetail { get; private set; }
        public IReadOnlyList<PeerInfo> ConnectedPeers => _peers;

        public bool IsPeerLanTcpActive(byte peerPlayerId) => _lanTcp != null && _lanTcp.IsPeerActive(peerPlayerId);

        public string ActivePathSummary
        {
            get
            {
                if (_lanTcp != null && _lanTcp.TryGetActiveSummary(out string lanSummary, out bool isLanActive) && isLanActive)
                    return lanSummary;

                if (_direct != null && _direct.TryGetActiveSummary(out string directSummary, out _, out bool isDirect) && isDirect)
                    return directSummary;

                try
                {
                    foreach (var kv in _playerToSteamId)
                    {
                        if (kv.Key == LocalPlayerId || !kv.Value.IsValid()) continue;
                        if (SteamNetworking.GetP2PSessionState(kv.Value, out P2PSessionState_t state))
                        {
                            if (state.m_bConnectionActive != 0)
                                return state.m_bUsingRelay != 0 ? "Steam Relay" : "Steam Direct";
                            if (state.m_bConnecting != 0)
                                return "Steam Connecting";
                        }
                    }
                }
                catch { }
                return IsActive ? "Steam Idle" : "Offline";
            }
        }

        public bool IsDirectConnected =>
            (_lanTcp != null && _lanTcp.HasAnyActivePeer)
            || (_direct != null && _direct.TryGetActiveSummary(out _, out _, out bool isDirect) && isDirect);

        public double ActiveDirectRttMs =>
            (_lanTcp != null && _lanTcp.HasAnyActivePeer)
                ? 0.0
                : (_direct != null && _direct.TryGetActiveSummary(out _, out double rtt, out bool isDirect) && isDirect ? rtt : -1.0);

        public bool TryGetPeerDiagnostics(byte peerPlayerId, out PeerConnectionDiag diag)
        {
            diag = new PeerConnectionDiag
            {
                PlayerId = peerPlayerId,
                IsDirectUdp = false,
                PathSummary = IsActive ? "Steam Idle" : "Offline",
                DirectRttMs = -1.0,
                BulkPathSummary = null,
                BulkKbps = 0
            };
            if (!IsActive || peerPlayerId == LocalPlayerId) return false;

            ResolvePeerSnapshotRoute(peerPlayerId, out _, out string bulkRoute, out uint bulkKbps);
            diag.BulkPathSummary = bulkRoute;
            diag.BulkKbps = bulkKbps;

            // Priority 1: LAN / Virtual-LAN TCP upgrade (mirrors LocalTcpLoopbackTransport diagnostics:
            // IsDirectUdp = false, DirectRttMs = -1.0 so CoopSessionManager uses mainRtt / IsFastLocalPath identically).
            if (_lanTcp != null && _lanTcp.TryGetPeerSummary(peerPlayerId, out string lanSummary, out _, out _, out bool isLanActive) && isLanActive)
            {
                diag.IsDirectUdp = false;
                diag.PathSummary = lanSummary;
                diag.DirectRttMs = -1.0;
                return true;
            }

            if (_direct != null && _direct.TryGetPeerSummary(peerPlayerId, out string directSummary, out double directRtt, out bool isDirect) && isDirect)
            {
                diag.IsDirectUdp = true;
                diag.PathSummary = directSummary;
                diag.DirectRttMs = directRtt;
                return true;
            }

            string steamLabel = GetSteamPeerPathLabel(peerPlayerId, out bool hasSteam);
            if (hasSteam)
            {
                diag.PathSummary = steamLabel;
                return true;
            }

            return false;
        }

        private string GetSteamPeerPathLabel(byte peerPlayerId, out bool found)
        {
            found = false;
            try
            {
                CSteamID steamId = CSteamID.Nil;
                if (IsHost)
                {
                    _playerToSteamId.TryGetValue(peerPlayerId, out steamId);
                }
                else if (peerPlayerId == 1)
                {
                    steamId = _hostSteamId;
                }
                if (steamId.IsValid())
                {
                    found = true;
                    if (SteamNetworking.GetP2PSessionState(steamId, out P2PSessionState_t state))
                    {
                        if (state.m_bConnectionActive != 0)
                            return state.m_bUsingRelay != 0 ? "Steam Relay" : "Steam Direct";
                        if (state.m_bConnecting != 0)
                            return "Steam Connecting";
                    }
                    return "Steam Idle";
                }
            }
            catch { }
            return IsActive ? "Steam Idle" : "Offline";
        }

        private void ResolvePeerSnapshotRoute(byte peerPlayerId, out byte routeMode, out string bulkSummary, out uint bulkKbps)
        {
            string steamLabel = GetSteamPeerPathLabel(peerPlayerId, out _);
            uint steamKbps = _peerSteamBw.TryGetValue(peerPlayerId, out var sbw) ? sbw.MeasuredBulkKbps : 0;

            if (_lanTcp != null
                && _lanTcp.TryGetPeerSummary(peerPlayerId, out string lanSummary, out DirectCandidateKind lanSnapKind, out _, out bool lanActive)
                && lanActive
                && !(lanSnapKind == DirectCandidateKind.VirtualLan && _lanTcp.IsPeerVirtualLanDegradedOrBroken(peerPlayerId)))
            {
                uint lanKbps = _peerLanTcpBw.TryGetValue(peerPlayerId, out var lbw) ? lbw.MeasuredBulkKbps : 0;
                // Default to LAN / Virtual-LAN TCP (identical to LAN Room). Only borrow a higher-bandwidth
                // path for snapshot bulk if Virtual-LAN TCP was explicitly measured throttled (< 2 MB/s)
                // and an alternate path measured >= 1.5x faster.
                if (lanKbps > 0 && lanKbps < 2048)
                {
                    string directBulkSummary = null;
                    uint directBulkKbps = 0;
                    bool hasDirect = _direct != null && _direct.TryGetPeerBulkRouteInfo(peerPlayerId, out directBulkSummary, out directBulkKbps, out bool dAct) && dAct;
                    uint bestAltKbps = steamKbps;
                    byte bestAltMode = SnapshotRouteSteamP2P;
                    string bestAltSummary = steamLabel;
                    if (hasDirect && directBulkKbps > bestAltKbps)
                    {
                        bestAltKbps = directBulkKbps;
                        bestAltMode = SnapshotRouteDirectUdp;
                        bestAltSummary = directBulkSummary;
                    }
                    if (bestAltKbps >= (uint)(lanKbps * 1.5))
                    {
                        routeMode = bestAltMode;
                        bulkSummary = bestAltSummary;
                        bulkKbps = bestAltKbps;
                        return;
                    }
                }

                routeMode = SnapshotRouteLanTcp;
                bulkSummary = lanSummary;
                bulkKbps = lanKbps;
                return;
            }

            if (_direct != null && _direct.TryGetPeerBulkRouteInfo(peerPlayerId, out string dSummary, out uint dKbps, out bool directActive) && directActive)
            {
                if (steamKbps > 0 && dKbps > 0 && steamKbps > (uint)(dKbps * 1.25))
                {
                    routeMode = SnapshotRouteSteamP2P;
                    bulkSummary = steamLabel;
                    bulkKbps = steamKbps;
                    return;
                }
                routeMode = SnapshotRouteDirectUdp;
                bulkSummary = dSummary;
                bulkKbps = dKbps;
                return;
            }

            routeMode = SnapshotRouteSteamP2P;
            bulkSummary = steamLabel;
            bulkKbps = steamKbps;
        }

        public bool TryGetPeerOutboundBulkPendingBytes(byte peerPlayerId, out long pendingBytes)
        {
            pendingBytes = 0;
            if (!IsActive || peerPlayerId == LocalPlayerId) return false;

            bool found = false;
            if (_lanTcp != null && _lanTcp.TryGetPeerBulkPendingBytes(peerPlayerId, out long lanPending))
            {
                pendingBytes += Math.Max(0L, lanPending);
                found = true;
            }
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

            CSteamID steamId = CSteamID.Nil;
            if (IsHost)
            {
                _playerToSteamId.TryGetValue(peerPlayerId, out steamId);
            }
            else if (peerPlayerId == 1)
            {
                steamId = _hostSteamId;
            }

            if (steamId.IsValid())
            {
                found = true;
                long queuedOrderedFramesBytes = 0;
                if (_reliableBulkSendQueues.TryGetValue(steamId.m_SteamID, out var q) && q != null && q.Count > 0)
                {
                    foreach (var item in q)
                    {
                        if (item.Channel == SendChannel.ReliableOrdered && item.Frame != null)
                            queuedOrderedFramesBytes += item.Frame.Length;
                    }
                }
                pendingBytes += queuedOrderedFramesBytes;
                try
                {
                    if (SteamNetworking.GetP2PSessionState(steamId, out P2PSessionState_t st) && st.m_nBytesQueuedForSend > 0)
                    {
                        // Ignore control/keepalive/probe bursts lingering in Steam's socket buffer when no
                        // ReliableOrdered snapshot frames are queued or recently sent over Steam, so Host
                        // progress UI never flips back from "sent" to "sending" on unrelated traffic.
                        bool steamSnapshotRoute = _pinnedSnapshotRouteMode.TryGetValue(peerPlayerId, out byte routeMode)
                            && routeMode == SnapshotRouteSteamP2P;
                        bool recentSteamOrdered = _lastSteamOrderedEnqueueTs.TryGetValue(steamId.m_SteamID, out long lastOrdTs)
                            && lastOrdTs > 0
                            && (Stopwatch.GetTimestamp() - lastOrdTs) * 1000.0 / Stopwatch.Frequency <= RecentSteamOrderedWindowMs;
                        if (queuedOrderedFramesBytes > 0 || (st.m_nBytesQueuedForSend >= 2048 && (steamSnapshotRoute || recentSteamOrdered)))
                            pendingBytes += st.m_nBytesQueuedForSend;
                    }
                }
                catch { }
            }

            return found;
        }

        public bool IsSnapshotPeerOrderedStream(byte peerPlayerId)
        {
            if (_pinnedSnapshotRouteMode.TryGetValue(peerPlayerId, out byte mode))
                return mode != SnapshotRouteDirectUdp;
            return _direct == null || !_direct.IsPeerDirectActive(peerPlayerId);
        }

        public string GetDebugStatsLine()
        {
            string lanStats = _lanTcp != null ? _lanTcp.GetDebugStatsLine() : "LanTCP(off)";
            string directStats = _direct != null ? _direct.GetDebugStatsLine() : "DirectUDP(off)";
            string steamStats = GetP2PDebugStats();
            return $"{lanStats} | {directStats} | {steamStats}";
        }

        public string GetP2PDebugStats()
        {
            try
            {
                var parts = new List<string>();
                foreach (var kv in _playerToSteamId)
                {
                    if (kv.Key == LocalPlayerId || !kv.Value.IsValid()) continue;
                    if (SteamNetworking.GetP2PSessionState(kv.Value, out P2PSessionState_t st))
                    {
                        parts.Add($"P{kv.Key}(relay={st.m_bUsingRelay},act={st.m_bConnectionActive},qBytes={st.m_nBytesQueuedForSend},qPkt={st.m_nPacketsQueuedForSend},err={st.m_eP2PSessionError})");
                    }
                }
                return parts.Count > 0 ? "SteamP2P[" + string.Join("; ", parts) + "]" : "SteamP2P[no-remote]";
            }
            catch
            {
                return "SteamP2P[err]";
            }
        }

        public event Action<byte, PacketType, BinaryReader> OnPacketReceived;
        public event Action<PeerInfo> OnPeerConnected;
        public event Action<byte> OnPeerDisconnected;
        public event Action<string, string, string> OnVersionMismatch;
        public event Action OnLobbyReady;
        public event Action<string, string> OnLobbyError;

        public void EnsureCallbacksRegistered()
        {
            if (_disposed || _crLobbyCreated != null) return;

            _crLobbyCreated = CallResult<LobbyCreated_t>.Create(OnLobbyCreatedCallResult);
            _cbLobbyEnter = Callback<LobbyEnter_t>.Create(OnLobbyEntered);
            _cbLobbyChatUpdate = Callback<LobbyChatUpdate_t>.Create(OnLobbyChatUpdate);
            _cbP2PSessionRequest = Callback<P2PSessionRequest_t>.Create(OnP2PSessionRequest);
            _cbP2PConnectFail = Callback<P2PSessionConnectFail_t>.Create(OnP2PConnectFail);
        }

        private void DisposeCallbacks()
        {
            try { _crLobbyCreated?.Dispose(); } catch { }
            try { _cbLobbyEnter?.Dispose(); } catch { }
            try { _cbLobbyChatUpdate?.Dispose(); } catch { }
            try { _cbP2PSessionRequest?.Dispose(); } catch { }
            try { _cbP2PConnectFail?.Dispose(); } catch { }
            _crLobbyCreated = null;
            _cbLobbyEnter = null;
            _cbLobbyChatUpdate = null;
            _cbP2PSessionRequest = null;
            _cbP2PConnectFail = null;
        }

        public void StartHost(int maxPlayers = 3)
        {
            if (_disposed) return;
            if (!SteamAPI.IsSteamRunning())
                throw new InvalidOperationException(Loc.T("steam.no_client"));
            if (!SteamUser.BLoggedOn())
                throw new InvalidOperationException(Loc.T("steam.not_logged_on"));

            EnsureCallbacksRegistered();
            IsHost = true;
            LocalPlayerId = 1;
            _maxPlayers = Math.Max(2, maxPlayers);
            _expectedLobbyId = CSteamID.Nil;
            _currentLobbyId = CSteamID.Nil;
            LobbyError = null;
            LobbyErrorDetail = null;
            _lobbyCreateTimedOut = false;
            _pendingPeerLoss.Clear();
            _peerLastRxTs.Clear();
            LocalLobbyMembershipLost = false;
            _peers.Clear();
            _playerToSteamId.Clear();
            _peerLanTcpBw.Clear();
            _peerSteamBw.Clear();
            _pinnedSnapshotRouteMode.Clear();
            _peerSupportsMultipath.Clear();
            _peerRecentFallbackUntilTs.Clear();
            _peerVlanRttBloatStreaks.Clear();
            _peerTransportInstanceIds.Clear();
            _peerLanFirstRetryTs.Clear();
            _peerDirectFirstRetryTs.Clear();
            _mpCmd.ClearAll();
            ClearAllReliableQueues();

            var mySteamId = SteamUser.GetSteamID();
            string myName = SteamFriends.GetPersonaName() ?? "Host";
            _hostSteamId = mySteamId;
            _playerToSteamId[1] = mySteamId;
            _peers.Add(new PeerInfo { PlayerId = 1, PlayerName = myName, SteamId64 = mySteamId.m_SteamID, IsReady = true });

            SteamNetworking.AllowP2PPacketRelay(true);
            SteamAPICall_t createCall = SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, maxPlayers);
            if (createCall == SteamAPICall_t.Invalid)
                throw new InvalidOperationException(Loc.T("steam.invalid_handle"));

            _crLobbyCreated.Set(createCall);
            _lobbyCreateStartTs = Stopwatch.GetTimestamp();
            InitializeLanTcpFastPath(true, mySteamId.m_SteamID);
            InitializeDirectFastPath(true);
            IsActive = true;
            ModLogger.Info($"[SteamP2PTransport] Creating Steam Friends-Only Lobby for up to {maxPlayers} players...");
        }

        public void ConnectToHost(string targetAddressOrSteamId)
        {
            if (_disposed) return;
            EnsureCallbacksRegistered();
            IsHost = false;
            LocalPlayerId = 0;
            _expectedLobbyId = CSteamID.Nil;
            _currentLobbyId = CSteamID.Nil;
            LobbyError = null;
            LobbyErrorDetail = null;
            _lobbyCreateStartTs = 0;
            _lobbyCreateTimedOut = false;
            _pendingPeerLoss.Clear();
            _peerLastRxTs.Clear();
            LocalLobbyMembershipLost = false;
            _peers.Clear();
            _playerToSteamId.Clear();
            _peerLanTcpBw.Clear();
            _peerSteamBw.Clear();
            _pinnedSnapshotRouteMode.Clear();
            _peerSupportsMultipath.Clear();
            _peerRecentFallbackUntilTs.Clear();
            _peerVlanRttBloatStreaks.Clear();
            _peerTransportInstanceIds.Clear();
            _peerLanFirstRetryTs.Clear();
            _peerDirectFirstRetryTs.Clear();
            _mpCmd.ClearAll();
            ClearAllReliableQueues();
            ulong mySteamId64 = 0;
            try { mySteamId64 = SteamUser.GetSteamID().m_SteamID; } catch { }
            InitializeLanTcpFastPath(false, mySteamId64);
            InitializeDirectFastPath(false);
            SteamNetworking.AllowP2PPacketRelay(true);

            if (ulong.TryParse(targetAddressOrSteamId, out ulong steamOrLobbyId))
            {
                var targetId = new CSteamID(steamOrLobbyId);
                if (targetId.IsLobby())
                {
                    _expectedLobbyId = targetId;
                    ModLogger.Info($"[SteamP2PTransport] Joining Steam Lobby {steamOrLobbyId}...");
                    SteamMatchmaking.JoinLobby(targetId);
                    IsActive = true;
                }
                else
                {
                    _hostSteamId = targetId;
                    _playerToSteamId[1] = _hostSteamId;
                    IsActive = true;
                    SendHandshakeToHost();
                }
            }
        }

        public void OpenSteamInviteOverlay()
        {
            if (_currentLobbyId.IsValid())
            {
                SteamFriends.ActivateGameOverlayInviteDialog(_currentLobbyId);
            }
        }

        private void OnLobbyCreatedCallResult(LobbyCreated_t param, bool bIOFailure)
        {
            if (_disposed || !IsActive || !IsHost) return;
            if (bIOFailure || param.m_eResult != EResult.k_EResultOK)
            {
                string errCode = bIOFailure ? "IOFailure" : param.m_eResult.ToString();
                FormatLobbyCreateError(param.m_eResult, bIOFailure, out string shortErr, out string detailErr);
                LobbyError = shortErr;
                LobbyErrorDetail = detailErr;
                ModLogger.Error($"[SteamP2PTransport] CreateLobby failed: {errCode}");
                OnLobbyError?.Invoke(shortErr, detailErr);
                return;
            }
            LobbyError = null;
            LobbyErrorDetail = null;
            _currentLobbyId = new CSteamID(param.m_ulSteamIDLobby);
            string localVerTag = ModInfo.HandshakeVersionTag;
            SteamMatchmaking.SetLobbyData(_currentLobbyId, "tab_coop_host", SteamUser.GetSteamID().m_SteamID.ToString());
            SteamMatchmaking.SetLobbyData(_currentLobbyId, "tab_coop_ver", localVerTag);
            ModLogger.Info($"[SteamP2PTransport] Steam Lobby created! LobbyID={_currentLobbyId.m_SteamID} (ver={localVerTag})");
            OnLobbyReady?.Invoke();
        }

        public void RefreshLobbyVersionMetadata()
        {
            if (_disposed || !IsActive || !IsHost || !_currentLobbyId.IsValid())
                return;
            try
            {
                SteamMatchmaking.SetLobbyData(_currentLobbyId, "tab_coop_ver", ModInfo.HandshakeVersionTag);
            }
            catch { }
        }

        private static void FormatLobbyCreateError(EResult result, bool ioFailure, out string shortErr, out string detailErr)
        {
            if (ioFailure)
            {
                shortErr = Loc.T("steam.err_io_short");
                detailErr = Loc.T("steam.err_io_detail");
                return;
            }

            switch (result)
            {
                case EResult.k_EResultAccessDenied:
                    shortErr = Loc.T("steam.err_denied_short");
                    detailErr = Loc.T("steam.err_denied_detail");
                    break;
                case EResult.k_EResultNoConnection:
                    shortErr = Loc.T("steam.err_noconn_short");
                    detailErr = Loc.T("steam.err_noconn_detail");
                    break;
                case EResult.k_EResultTimeout:
                    shortErr = Loc.T("steam.err_timeout_short");
                    detailErr = Loc.T("steam.err_timeout_detail");
                    break;
                case EResult.k_EResultLimitExceeded:
                    shortErr = Loc.T("steam.err_limit_short");
                    detailErr = Loc.T("steam.err_limit_detail");
                    break;
                default:
                    shortErr = Loc.F("steam.err_generic_short", result);
                    detailErr = Loc.F("steam.err_generic_detail", result, (int)result);
                    break;
            }
        }

        private void OnLobbyEntered(LobbyEnter_t param)
        {
            if (_disposed || !IsActive) return;
            if (IsHost)
            {
                if (param.m_EChatRoomEnterResponse == (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
                {
                    _currentLobbyId = new CSteamID(param.m_ulSteamIDLobby);
                    LobbyError = null;
                    LobbyErrorDetail = null;
                    OnLobbyReady?.Invoke();
                }
                return;
            }
            if (_expectedLobbyId.IsValid() && param.m_ulSteamIDLobby != _expectedLobbyId.m_SteamID) return;

            if (param.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                var enterResp = (EChatRoomEnterResponse)param.m_EChatRoomEnterResponse;
                string shortErr = Loc.F("steam.err_join_short", enterResp);
                string detailErr = Loc.F("steam.err_join_detail", enterResp);
                LobbyError = shortErr;
                LobbyErrorDetail = detailErr;
                ModLogger.Error($"[SteamP2PTransport] JoinLobby failed for {param.m_ulSteamIDLobby}: {enterResp}");
                OnLobbyError?.Invoke(shortErr, detailErr);
                return;
            }

            _currentLobbyId = new CSteamID(param.m_ulSteamIDLobby);
            if (LocalLobbyMembershipLost)
            {
                LocalLobbyMembershipLost = false;
                ModLogger.Info("[SteamP2PTransport] Local lobby membership restored (re-entered lobby).");
            }
            var ownerId = SteamMatchmaking.GetLobbyOwner(_currentLobbyId);
            if (!ownerId.IsValid()) return;
            _hostSteamId = ownerId;
            _playerToSteamId[1] = ownerId;
            string lobbyVer = SteamMatchmaking.GetLobbyData(_currentLobbyId, "tab_coop_ver");
            string localVerTag = ModInfo.HandshakeVersionTag;
            ModLogger.Info($"[SteamP2PTransport] Entered Lobby {_currentLobbyId.m_SteamID}, Host SteamID={ownerId.m_SteamID} (lobbyVer={(string.IsNullOrEmpty(lobbyVer) ? "unknown" : lobbyVer)}). Sending Handshake...");
            if (!string.IsNullOrEmpty(lobbyVer) && !string.Equals(lobbyVer, localVerTag, StringComparison.Ordinal))
            {
                string hostName = SteamFriends.GetFriendPersonaName(ownerId);
                if (string.IsNullOrEmpty(hostName)) hostName = "Host";
                ModLogger.Warn($"[SteamP2PTransport] Version mismatch detected from lobby metadata! Local={localVerTag}, Host({hostName})={lobbyVer}");
                OnVersionMismatch?.Invoke(hostName, localVerTag, lobbyVer);
            }
            SendHandshakeToHost();
        }

        private void OnLobbyChatUpdate(LobbyChatUpdate_t param)
        {
            if (_disposed || !IsActive) return;
            if (!_currentLobbyId.IsValid() || param.m_ulSteamIDLobby != _currentLobbyId.m_SteamID) return;
            uint change = param.m_rgfChatMemberStateChange;
            uint leftFlags = (uint)(EChatMemberStateChange.k_EChatMemberStateChangeLeft |
                                    EChatMemberStateChange.k_EChatMemberStateChangeDisconnected |
                                    EChatMemberStateChange.k_EChatMemberStateChangeKicked |
                                    EChatMemberStateChange.k_EChatMemberStateChangeBanned);
            if ((change & leftFlags) == 0) return;

            var leftSteamId = new CSteamID(param.m_ulSteamIDUserChanged);

            // The event can describe THIS machine (Steam backend blip / lobby membership dropped). It must never be
            // treated as a remote peer leaving: keep every route (LAN TCP / Direct UDP / Steam P2P) untouched and let
            // the session layer re-handshake.
            ulong mySteamId = GetLocalSteamId64();
            if (mySteamId != 0 && leftSteamId.m_SteamID == mySteamId)
            {
                if (!LocalLobbyMembershipLost)
                {
                    LocalLobbyMembershipLost = true;
                    ModLogger.Warn($"[SteamP2PTransport] Steam reports LOCAL lobby membership lost (SteamID={mySteamId}, flags=0x{change:X}); keeping peer routes and awaiting re-handshake.");
                }
                return;
            }

            byte disconnectedPlayerId = 0;
            foreach (var kv in _playerToSteamId)
            {
                if (kv.Value == leftSteamId)
                {
                    disconnectedPlayerId = kv.Key;
                    break;
                }
            }

            if (disconnectedPlayerId != 0)
            {
                ModLogger.Info($"[SteamP2PTransport] Steam lobby member left: SteamID={leftSteamId.m_SteamID} -> PlayerId={disconnectedPlayerId}");
                QueuePeerLoss(disconnectedPlayerId, leftSteamId, "lobby-left", (change & (uint)EChatMemberStateChange.k_EChatMemberStateChangeDisconnected) != 0);
            }
        }

        private void SendHandshakeToHost()
        {
            if (_disposed || !IsActive || !_hostSteamId.IsValid()) return;
            SendToSteamUser(_hostSteamId, SendChannel.ReliableCommand, PacketType.HandshakeRequest, w =>
            {
                w.Write(SteamFriends.GetPersonaName() ?? "Client");
                w.Write(ModInfo.HandshakeVersionTag);
                w.Write(_localTransportInstanceId);
            });
        }

        private void OnP2PSessionRequest(P2PSessionRequest_t param)
        {
            if (_disposed || !IsActive) return;
            ModLogger.Info($"[SteamP2PTransport] Accepting P2P session from {param.m_steamIDRemote.m_SteamID}");
            SteamNetworking.AcceptP2PSessionWithUser(param.m_steamIDRemote);
        }

        private void OnP2PConnectFail(P2PSessionConnectFail_t param)
        {
            if (_disposed || !IsActive) return;
            ModLogger.Warn($"[SteamP2PTransport] P2P session connect fail with {param.m_steamIDRemote.m_SteamID}: Error={param.m_eP2PSessionError}");
            foreach (var kv in _playerToSteamId)
            {
                if (kv.Value == param.m_steamIDRemote)
                {
                    QueuePeerLoss(kv.Key, param.m_steamIDRemote, $"p2p-connect-fail:{param.m_eP2PSessionError}", true);
                    break;
                }
            }
        }

        public void SendToPeer(byte targetPlayerId, SendChannel channel, PacketType type, Action<BinaryWriter> writePayload)
        {
            if (!IsActive) return;
            if (_playerToSteamId.TryGetValue(targetPlayerId, out var remoteSteamId))
            {
                byte[] payload = SerializePayload(writePayload);
                // Targeted SendToPeer for SnapshotBegin/SnapshotChunk is only invoked on SnapshotChunkRequest
                // stall recovery; bypass Direct UDP so retransmitted chunks are guaranteed to arrive over LAN TCP or Steam.
                SendToPlayerWithRouting(targetPlayerId, remoteSteamId, channel, type, payload, forceSteamForSnapshot: true);
            }
        }

        public void Broadcast(SendChannel channel, PacketType type, Action<BinaryWriter> writePayload)
        {
            if (!IsActive) return;
            byte[] payload = SerializePayload(writePayload);
            if (IsHost)
            {
                foreach (var kv in _playerToSteamId)
                {
                    if (kv.Key != LocalPlayerId)
                    {
                        SendToPlayerWithRouting(kv.Key, kv.Value, channel, type, payload, forceSteamForSnapshot: false);
                    }
                }
            }
            else if (_hostSteamId.IsValid())
            {
                SendToPlayerWithRouting(1, _hostSteamId, channel, type, payload, forceSteamForSnapshot: false);
            }
        }

        private static byte[] SerializePayload(Action<BinaryWriter> writePayload)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                writePayload?.Invoke(w);
                return ms.ToArray();
            }
        }

        private byte[] BuildFrameFromPayload(PacketType type, byte[] payload)
        {
            int plen = payload?.Length ?? 0;
            byte[] frame = new byte[8 + plen];
            frame[0] = 0x54; // 'T'
            frame[1] = 0x42; // 'B'
            frame[2] = (byte)type;
            frame[3] = LocalPlayerId;
            Buffer.BlockCopy(BitConverter.GetBytes(plen), 0, frame, 4, 4);
            if (plen > 0)
                Buffer.BlockCopy(payload, 0, frame, 8, plen);
            return frame;
        }

        private void SendToPlayerWithRouting(byte targetPlayerId, CSteamID targetSteamId, SendChannel channel, PacketType type, byte[] payload, bool forceSteamForSnapshot = false)
        {
            // Transport signaling/fallback/probe packets always travel on Steam control plane.
            bool isSignaling =
                type == PacketType.HandshakeRequest ||
                type == PacketType.HandshakeAccept ||
                type == PacketType.LanTcpEndpointExchange ||
                type == PacketType.LanTcpCutoverSync ||
                type == PacketType.DirectEndpointExchange ||
                type == PacketType.DirectCutoverSync ||
                type == PacketType.DirectFallbackBatch ||
                type == PacketType.BandwidthProbeChunk ||
                type == PacketType.BandwidthProbeAck;

            bool isSnapshotBulk = type == PacketType.SnapshotBegin || type == PacketType.SnapshotChunk;
            if (isSnapshotBulk && !isSignaling)
            {
                if (forceSteamForSnapshot)
                {
                    // Targeted SnapshotChunkRequest retransmission: prefer active LAN/Virtual-LAN TCP stream
                    // (identical to LAN Room); otherwise fall back directly to Steam ReliableOrdered.
                    if (_lanTcp != null && _lanTcp.TrySendPacket(targetPlayerId, channel, type, payload))
                        return;
                    SendToSteamUserPayload(targetSteamId, channel, type, payload);
                    return;
                }

                // Pin route selection at SnapshotBegin so SnapshotBegin and all SnapshotChunks of a single
                // broadcast stay on the same transport path even if background probes update mid-loop.
                if (type == PacketType.SnapshotBegin || !_pinnedSnapshotRouteMode.TryGetValue(targetPlayerId, out byte snapMode))
                {
                    ResolvePeerSnapshotRoute(targetPlayerId, out snapMode, out string chosenBulk, out uint chosenKbps);
                    _pinnedSnapshotRouteMode[targetPlayerId] = snapMode;
                    if (type == PacketType.SnapshotBegin)
                    {
                        string cmdPath = (_lanTcp != null && _lanTcp.TryGetPeerSummary(targetPlayerId, out string ls, out _, out _, out bool la) && la)
                            ? ls
                            : ((_direct != null && _direct.TryGetPeerSummary(targetPlayerId, out string ds, out _, out bool da) && da)
                                ? ds
                                : GetSteamPeerPathLabel(targetPlayerId, out _));
                        ModLogger.Info($"[SteamP2PTransport] Snapshot route for P{targetPlayerId}: BulkPath=\"{chosenBulk}\" ({chosenKbps:N0} KB/s, mode={snapMode}) | MatchCmdPath=\"{cmdPath}\"");
                    }
                }

                if (snapMode == SnapshotRouteLanTcp && _lanTcp != null && _lanTcp.TrySendPacket(targetPlayerId, channel, type, payload))
                    return;
                if (snapMode == SnapshotRouteDirectUdp && _direct != null && _direct.TrySendPacket(targetPlayerId, channel, type, payload))
                    return;
                if (snapMode != SnapshotRouteSteamP2P && _lanTcp != null && _lanTcp.TrySendPacket(targetPlayerId, channel, type, payload))
                    return;

                SendToSteamUserPayload(targetSteamId, channel, type, payload);
                return;
            }

            bool isVirtualLanTcpActive = _lanTcp != null
                && _lanTcp.TryGetPeerActiveKind(targetPlayerId, out DirectCandidateKind activeLanKind)
                && activeLanKind == DirectCandidateKind.VirtualLan;
            bool isPhysicalLanTcpActive = _lanTcp != null
                && _lanTcp.TryGetPeerActiveKind(targetPlayerId, out DirectCandidateKind physCheckKind)
                && physCheckKind == DirectCandidateKind.LanIPv4;

            // Offload UnreliableSequenced (ZombieMidpointSync / cursor) and PosDriftSyncChunk bulk bursts onto
            // DirectFastPath UDP when LanTcp is running over a VirtualLan tunnel so 70..280KB drift chunks never
            // sit inside the VirtualLan TCP kernel send buffer ahead of lockstep commands.
            if (!isSignaling && isVirtualLanTcpActive && _direct != null && _direct.IsPeerDirectActive(targetPlayerId))
            {
                if (channel == SendChannel.UnreliableSequenced
                    && _direct.TrySendPacket(targetPlayerId, SendChannel.UnreliableSequenced, type, payload))
                {
                    return;
                }
                if (IsHost && type == PacketType.PosDriftSyncChunk
                    && _direct.TryGetPeerHealthInfo(targetPlayerId, out var dBulkKind, out _, out int dCmdFly, out _)
                    && dBulkKind != DirectCandidateKind.VirtualLan
                    && dCmdFly < 8
                    && _direct.TrySendPacket(targetPlayerId, SendChannel.ReliableOrdered, type, payload))
                {
                    return;
                }
            }

            // Multipath ordered/deduplicated command delivery: wraps gameplay ReliableCommand packets in a monotonic
            // sequence envelope and dual-sends across physically disjoint channels whenever VirtualLan or link jitter is active.
            if (!isSignaling && MultipathCmdSequencer.IsEligible(channel, type) && _peerSupportsMultipath.Contains(targetPlayerId))
            {
                byte[] mpEnv = _mpCmd.WrapOutbound(targetPlayerId, type, payload, out _);
                SendWrappedCommandMultipath(targetPlayerId, targetSteamId, mpEnv, isPhysicalLanTcpActive, isVirtualLanTcpActive);
                return;
            }

            // Priority 1: LAN / Virtual-LAN TCP Fast-Path (100% identical to LocalTcpLoopbackTransport LAN Room)
            if (!isSignaling && _lanTcp != null && _lanTcp.TrySendPacket(targetPlayerId, channel, type, payload))
                return;

            if (!isSignaling && channel == SendChannel.ReliableCommand && _lanTcpCutoverPendingTs.TryGetValue(targetPlayerId, out long lanSentTs))
            {
                double lanWaitMs = (Stopwatch.GetTimestamp() - lanSentTs) * 1000.0 / Stopwatch.Frequency;
                if (lanWaitMs < LanTcpCutoverHoldTimeoutMs)
                {
                    if (!_lanTcpCutoverHoldQueue.TryGetValue(targetPlayerId, out var lq))
                    {
                        lq = new List<HeldCommand>();
                        _lanTcpCutoverHoldQueue[targetPlayerId] = lq;
                    }
                    lq.Add(new HeldCommand { Type = type, Payload = payload });
                    return;
                }

                FlushLanTcpCutoverHoldQueue(targetPlayerId, targetSteamId);
            }

            // Priority 2: Direct UDP Fast-Path
            if (!isSignaling && _direct != null && _direct.TrySendPacket(targetPlayerId, channel, type, payload))
                return;

            if (!isSignaling && channel == SendChannel.ReliableCommand && _cutoverPendingTs.TryGetValue(targetPlayerId, out long sentTs))
            {
                double waitMs = (Stopwatch.GetTimestamp() - sentTs) * 1000.0 / Stopwatch.Frequency;
                if (waitMs < DirectCutoverHoldTimeoutMs)
                {
                    if (!_cutoverHoldQueue.TryGetValue(targetPlayerId, out var q))
                    {
                        q = new List<HeldCommand>();
                        _cutoverHoldQueue[targetPlayerId] = q;
                    }
                    q.Add(new HeldCommand { Type = type, Payload = payload });
                    return;
                }

                // Cutover barrier timed out; release held commands cleanly over Steam.
                FlushCutoverHoldQueueOverSteam(targetPlayerId, targetSteamId);
            }

            SendToSteamUserPayload(targetSteamId, channel, type, payload);
        }

        private void SendWrappedCommandMultipath(
            byte targetPlayerId,
            CSteamID targetSteamId,
            byte[] mpEnvelope,
            bool isPhysicalLanTcpActive,
            bool isVirtualLanTcpActive)
        {
            long nowTs = Stopwatch.GetTimestamp();
            bool inRecoveryWindow = _peerRecentFallbackUntilTs.TryGetValue(targetPlayerId, out long recUntil) && nowTs < recUntil;
            bool snapshotCongested = TryGetPeerOutboundBulkPendingBytes(targetPlayerId, out long bulkPending) && bulkPending > 96 * 1024;

            // Case 1: LanTcp (Physical LanIPv4 or VirtualLan) is active
            if (_lanTcp != null && _lanTcp.TrySendPacket(targetPlayerId, SendChannel.ReliableCommand, PacketType.MultipathCmdEnvelope, mpEnvelope))
            {
                // Pure healthy physical LAN (LanIPv4) incurs zero redundant send overhead.
                // VirtualLan (or post-drop recovery window) simultaneously dispatches a disjoint backup copy!
                if ((isVirtualLanTcpActive || inRecoveryWindow) && !snapshotCongested)
                {
                    bool sentDisjointDirect = _direct != null && _direct.TrySendSecondaryCommandIfHealthy(
                        targetPlayerId,
                        PacketType.MultipathCmdEnvelope,
                        mpEnvelope,
                        requireNonVirtualLan: isVirtualLanTcpActive,
                        maxCmdInFlight: 8);

                    if (!sentDisjointDirect && targetSteamId.IsValid())
                    {
                        TrySendBestEffortLiveSteamRedundant(targetSteamId, PacketType.MultipathCmdEnvelope, mpEnvelope);
                    }
                }
                return;
            }

            if (_lanTcpCutoverPendingTs.TryGetValue(targetPlayerId, out long lanSentTs))
            {
                double lanWaitMs = (nowTs - lanSentTs) * 1000.0 / Stopwatch.Frequency;
                if (lanWaitMs < LanTcpCutoverHoldTimeoutMs)
                {
                    if (!_lanTcpCutoverHoldQueue.TryGetValue(targetPlayerId, out var lq))
                    {
                        lq = new List<HeldCommand>();
                        _lanTcpCutoverHoldQueue[targetPlayerId] = lq;
                    }
                    lq.Add(new HeldCommand { Type = PacketType.MultipathCmdEnvelope, Payload = mpEnvelope });
                    return;
                }
                FlushLanTcpCutoverHoldQueue(targetPlayerId, targetSteamId);
            }

            // Case 2: Direct UDP Fast-Path is active
            if (_direct != null && _direct.TrySendPacket(targetPlayerId, SendChannel.ReliableCommand, PacketType.MultipathCmdEnvelope, mpEnvelope))
            {
                bool directNeedsShadow = inRecoveryWindow;
                if (!directNeedsShadow && _direct.TryGetPeerHealthInfo(targetPlayerId, out var dKind, out _, out int cmdFly, out int dStalls))
                {
                    directNeedsShadow = dKind == DirectCandidateKind.VirtualLan || cmdFly >= 2 || dStalls > 0;
                }
                if (directNeedsShadow && !snapshotCongested && targetSteamId.IsValid())
                {
                    TrySendBestEffortLiveSteamRedundant(targetSteamId, PacketType.MultipathCmdEnvelope, mpEnvelope);
                }
                return;
            }

            if (_cutoverPendingTs.TryGetValue(targetPlayerId, out long sentTs))
            {
                double waitMs = (nowTs - sentTs) * 1000.0 / Stopwatch.Frequency;
                if (waitMs < DirectCutoverHoldTimeoutMs)
                {
                    if (!_cutoverHoldQueue.TryGetValue(targetPlayerId, out var q))
                    {
                        q = new List<HeldCommand>();
                        _cutoverHoldQueue[targetPlayerId] = q;
                    }
                    q.Add(new HeldCommand { Type = PacketType.MultipathCmdEnvelope, Payload = mpEnvelope });
                    return;
                }
                FlushCutoverHoldQueueOverSteam(targetPlayerId, targetSteamId);
            }

            // Case 3: Pure Steam P2P fallback
            if (targetSteamId.IsValid())
                SendToSteamUserPayload(targetSteamId, SendChannel.ReliableCommand, PacketType.MultipathCmdEnvelope, mpEnvelope);
        }

        /// <summary>
        /// Sends a best-effort redundant copy on Steam P2P ReliableCommand ONLY when the Steam session is
        /// already active and uncongested. Never enqueues into _reliableCmdSendQueues so a cold/disconnected
        /// Steam session can never accumulate stale duplicate bursts.
        /// </summary>
        private bool TrySendBestEffortLiveSteamRedundant(CSteamID targetSteamId, PacketType type, byte[] payload)
        {
            try
            {
                if (!targetSteamId.IsValid()) return false;
                ulong sid = targetSteamId.m_SteamID;
                if (HasQueuedReliableFrames(sid, SendChannel.ReliableCommand)
                    || HasQueuedReliableFrames(sid, SendChannel.ReliableOrdered))
                {
                    return false;
                }
                if (!SteamNetworking.GetP2PSessionState(targetSteamId, out P2PSessionState_t st))
                    return false;
                if (st.m_bConnectionActive == 0 || st.m_nBytesQueuedForSend >= 16384)
                    return false;

                byte[] frame = BuildFrameFromPayload(type, payload);
                return SteamNetworking.SendP2PPacket(targetSteamId, frame, (uint)frame.Length, EP2PSend.k_EP2PSendReliable, (int)SendChannel.ReliableCommand);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Evaluates live session RTT against disjoint DirectFastPath RTT so sustained VirtualLan tunnel
        /// latency bloat (>220ms and >+110ms worse than public Direct UDP across 4 consecutive samples)
        /// proactively demotes VirtualLan without waiting for a total TCP disconnect.
        /// </summary>
        public void NotifyPeerLiveRttSample(byte peerId, double liveRttMs)
        {
            if (_disposed || !IsActive || _lanTcp == null || peerId == 0 || peerId == LocalPlayerId || liveRttMs <= 0.0)
                return;

            if (!_lanTcp.TryGetPeerActiveKind(peerId, out var lanKind) || lanKind != DirectCandidateKind.VirtualLan)
            {
                _peerVlanRttBloatStreaks.Remove(peerId);
                return;
            }

            double altRttMs = -1.0;
            string altLabel = null;
            if (_direct != null
                && _direct.TryGetPeerHealthInfo(peerId, out var dKind, out double dRtt, out int cmdFly, out _)
                && dKind != DirectCandidateKind.VirtualLan
                && dRtt > 0.0
                && cmdFly < 6)
            {
                altRttMs = dRtt;
                altLabel = $"Direct:{dKind}";
            }

            if (altRttMs > 0.0 && liveRttMs >= Math.Max(220.0, altRttMs + 110.0))
            {
                int streak = (_peerVlanRttBloatStreaks.TryGetValue(peerId, out int s) ? s : 0) + 1;
                _peerVlanRttBloatStreaks[peerId] = streak;
                if (streak >= 4)
                {
                    _peerVlanRttBloatStreaks[peerId] = 0;
                    _lanTcp.DemotePeerSession(peerId, $"sustained-rtt-bloat({liveRttMs:F0}ms vs {altLabel}={altRttMs:F0}ms)");
                }
            }
            else
            {
                _peerVlanRttBloatStreaks[peerId] = 0;
            }
        }

        private void SendToSteamUser(CSteamID targetSteamId, SendChannel channel, PacketType type, Action<BinaryWriter> writePayload)
        {
            byte[] payload = SerializePayload(writePayload);
            SendToSteamUserPayload(targetSteamId, channel, type, payload);
        }

        private bool SendToSteamUserPayload(CSteamID targetSteamId, SendChannel channel, PacketType type, byte[] payload)
        {
            byte[] frame = BuildFrameFromPayload(type, payload);
            var sendType = channel != SendChannel.UnreliableSequenced
                ? EP2PSend.k_EP2PSendReliable
                : EP2PSend.k_EP2PSendUnreliableNoDelay;

            if (channel == SendChannel.UnreliableSequenced)
            {
                return SteamNetworking.SendP2PPacket(targetSteamId, frame, (uint)frame.Length, sendType, (int)channel);
            }

            if (HasQueuedReliableFrames(targetSteamId.m_SteamID, channel) || ShouldBackpressureSteamSend(targetSteamId, channel, frame.Length))
            {
                EnqueueReliableFrame(targetSteamId, channel, type, frame);
                TryWarmSteamP2PSession(targetSteamId);
                return false;
            }

            bool ok = TrySendSteamFrameRaw(targetSteamId, channel, type, frame, allowWarn: true);
            if (!ok)
            {
                EnqueueReliableFrame(targetSteamId, channel, type, frame);
                TryWarmSteamP2PSession(targetSteamId);
            }
            return ok;
        }

        private bool TrySendSteamFrameRaw(CSteamID targetSteamId, SendChannel channel, PacketType type, byte[] frame, bool allowWarn)
        {
            var sendType = channel != SendChannel.UnreliableSequenced
                ? EP2PSend.k_EP2PSendReliable
                : EP2PSend.k_EP2PSendUnreliableNoDelay;
            if (channel == SendChannel.ReliableOrdered)
                _lastSteamOrderedEnqueueTs[targetSteamId.m_SteamID] = Stopwatch.GetTimestamp();
            bool ok = SteamNetworking.SendP2PPacket(targetSteamId, frame, (uint)frame.Length, sendType, (int)channel);
            if (!ok && allowWarn)
            {
                long nowTs = Stopwatch.GetTimestamp();
                ulong key = targetSteamId.m_SteamID;
                bool shouldWarn = !_lastSendFailWarnTs.TryGetValue(key, out long prevTs)
                    || (nowTs - prevTs) * 1000.0 / Stopwatch.Frequency >= 2000.0;
                if (shouldWarn)
                {
                    _lastSendFailWarnTs[key] = nowTs;
                    int cmdQueued = _reliableCmdSendQueues.TryGetValue(key, out var cq) ? cq.Count : 0;
                    int bulkQueued = _reliableBulkSendQueues.TryGetValue(key, out var bq) ? bq.Count : 0;
                    ModLogger.Warn($"[SteamP2PTransport] SendP2PPacket deferred to retry queue: target={targetSteamId}, type={type}, ch={channel}, bytes={frame.Length}, qCmd={cmdQueued}, qBulk={bulkQueued}");
                }
            }
            return ok;
        }

        private int GetSteamBulkCapBytes(ulong steamId64)
        {
            foreach (var kv in _playerToSteamId)
            {
                if (kv.Value.m_SteamID == steamId64
                    && _peerSteamBw.TryGetValue(kv.Key, out var sbw)
                    && sbw.MeasuredBulkKbps >= 128)
                {
                    return SteamReliableFastBulkBackpressureBytes;
                }
            }
            return SteamReliableSlowBulkBackpressureBytes;
        }

        private bool ShouldBackpressureSteamSend(CSteamID targetSteamId, SendChannel channel, int nextFrameBytes)
        {
            try
            {
                if (channel != SendChannel.ReliableCommand
                    && HasQueuedReliableFrames(targetSteamId.m_SteamID, SendChannel.ReliableCommand))
                {
                    return true;
                }

                if (SteamNetworking.GetP2PSessionState(targetSteamId, out P2PSessionState_t st))
                {
                    if (channel == SendChannel.ReliableCommand)
                        return st.m_nBytesQueuedForSend >= SteamReliableCmdEmergencyLimitBytes;

                    int bulkCap = GetSteamBulkCapBytes(targetSteamId.m_SteamID);
                    if (nextFrameBytes > 4096 && st.m_nBytesQueuedForSend >= bulkCap)
                        return true;
                    if (st.m_nBytesQueuedForSend >= Math.Max(bulkCap, SteamReliableFastBulkBackpressureBytes))
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static void TryWarmSteamP2PSession(CSteamID targetSteamId)
        {
            try
            {
                if (!targetSteamId.IsValid()) return;
                if (!SteamNetworking.GetP2PSessionState(targetSteamId, out P2PSessionState_t st)
                    || (st.m_bConnectionActive == 0 && st.m_bConnecting == 0))
                {
                    SteamNetworking.AcceptP2PSessionWithUser(targetSteamId);
                }
            }
            catch { }
        }

        private Dictionary<ulong, Queue<PendingReliableFrame>> GetReliableQueueMap(SendChannel channel)
        {
            return channel == SendChannel.ReliableCommand ? _reliableCmdSendQueues : _reliableBulkSendQueues;
        }

        private bool HasQueuedReliableFrames(ulong steamId64, SendChannel channel)
        {
            var map = GetReliableQueueMap(channel);
            return map.TryGetValue(steamId64, out var q) && q.Count > 0;
        }

        private void EnqueueReliableFrame(CSteamID targetSteamId, SendChannel channel, PacketType type, byte[] frame)
        {
            if (channel == SendChannel.ReliableOrdered)
                _lastSteamOrderedEnqueueTs[targetSteamId.m_SteamID] = Stopwatch.GetTimestamp();
            var map = GetReliableQueueMap(channel);
            if (!map.TryGetValue(targetSteamId.m_SteamID, out var q))
            {
                q = new Queue<PendingReliableFrame>(32);
                map[targetSteamId.m_SteamID] = q;
            }
            q.Enqueue(new PendingReliableFrame
            {
                TargetSteamId = targetSteamId,
                Channel = channel,
                Type = type,
                Frame = frame
            });
        }

        private void ClearReliableQueue(ulong steamId64)
        {
            _reliableCmdSendQueues.Remove(steamId64);
            _reliableBulkSendQueues.Remove(steamId64);
            _lastSteamOrderedEnqueueTs.TryRemove(steamId64, out _);
            _lastSendFailWarnTs.Remove(steamId64);
        }

        private void ClearAllReliableQueues()
        {
            _reliableCmdSendQueues.Clear();
            _reliableBulkSendQueues.Clear();
            _lastSteamOrderedEnqueueTs.Clear();
            _lastSendFailWarnTs.Clear();
        }

        private void PumpReliableSendQueues()
        {
            if (_disposed || !IsActive) return;
            // Always flush ReliableCommand ahead of ReliableOrdered bulk queues.
            if (_reliableCmdSendQueues.Count > 0)
                PumpReliableQueueMap(_reliableCmdSendQueues);
            if (_reliableBulkSendQueues.Count > 0)
                PumpReliableQueueMap(_reliableBulkSendQueues);
        }

        private void PumpReliableQueueMap(Dictionary<ulong, Queue<PendingReliableFrame>> map)
        {
            bool isBulkMap = ReferenceEquals(map, _reliableBulkSendQueues);
            List<ulong> completedKeys = null;
            foreach (var kv in map)
            {
                var q = kv.Value;
                if (q == null || q.Count == 0)
                {
                    if (completedKeys == null) completedKeys = new List<ulong>(2);
                    completedKeys.Add(kv.Key);
                    continue;
                }

                if (isBulkMap && HasQueuedReliableFrames(kv.Key, SendChannel.ReliableCommand))
                    continue;

                CSteamID target = q.Peek().TargetSteamId;
                TryWarmSteamP2PSession(target);

                int budget = SteamReliablePumpBudgetBytes;
                while (q.Count > 0 && budget > 0)
                {
                    var head = q.Peek();
                    if (ShouldBackpressureSteamSend(head.TargetSteamId, head.Channel, head.Frame.Length))
                        break;
                    if (!TrySendSteamFrameRaw(head.TargetSteamId, head.Channel, head.Type, head.Frame, allowWarn: false))
                        break;
                    q.Dequeue();
                    budget -= head.Frame.Length;
                }

                if (q.Count == 0)
                {
                    if (completedKeys == null) completedKeys = new List<ulong>(2);
                    completedKeys.Add(kv.Key);
                }
            }

            if (completedKeys != null)
            {
                for (int i = 0; i < completedKeys.Count; i++)
                    map.Remove(completedKeys[i]);
            }
        }

        public void PollEvents()
        {
            if (!IsActive) return;

            try
            {
                SteamAPI.RunCallbacks();
                PumpReliableSendQueues();

                if (IsHost && !_currentLobbyId.IsValid() && !_lobbyCreateTimedOut
                    && string.IsNullOrEmpty(LobbyError) && _lobbyCreateStartTs > 0)
                {
                    double elapsedMs = (Stopwatch.GetTimestamp() - _lobbyCreateStartTs) * 1000.0 / Stopwatch.Frequency;
                    if (elapsedMs >= 15000.0)
                    {
                        _lobbyCreateTimedOut = true;
                        LobbyError = Loc.T("steam.err_15s_short");
                        LobbyErrorDetail = Loc.T("steam.err_15s_detail");
                        ModLogger.Error("[SteamP2PTransport] CreateLobby timed out after 15s without callback.");
                        OnLobbyError?.Invoke(LobbyError, LobbyErrorDetail);
                    }
                }

                while (_mainThreadActions.TryDequeue(out var act))
                {
                    try { act(); }
                    catch (Exception ex) { ModLogger.Warn($"[SteamP2PTransport] Main-thread action failed: {ex.Message}"); }
                }

                PumpReliableSendQueues();
                ProcessPendingPeerLoss();
                CheckExpiredLanTcpCutoverBarriers();
                CheckExpiredCutoverBarriers();
                PumpLanTcpFastPath();
                PumpDirectFastPathRetry();
                _mpCmd.PollGapTimeouts(OnPacketReceived);
                PumpLanTcpBandwidthProbes();
                PumpSteamBandwidthProbes();

                if (_lanTcp != null)
                {
                    while (_lanTcp.TryDequeueIncoming(out var tcpPkt))
                    {
                        using (var ms = new MemoryStream(tcpPkt.Payload, false))
                        using (var reader = new BinaryReader(ms))
                        {
                            byte effectiveSender = tcpPkt.SenderId != 0 ? tcpPkt.SenderId : tcpPkt.PeerId;
                            NoteRx(tcpPkt.PeerId);
                            if (tcpPkt.Type == PacketType.MultipathCmdEnvelope)
                            {
                                _mpCmd.ReceiveEnvelope(effectiveSender, pathTag: 0, reader, OnPacketReceived);
                                continue;
                            }
                            if (tcpPkt.Type == PacketType.HandshakeRequest || tcpPkt.Type == PacketType.HandshakeAccept)
                            {
                                // Steam-independent (re)join: handshake carried over the authenticated LAN/Virtual-LAN stream.
                                try
                                {
                                    if (IsHost && tcpPkt.Type == PacketType.HandshakeRequest)
                                    {
                                        CSteamID lanSid = CSteamID.Nil;
                                        if (_playerToSteamId.TryGetValue(tcpPkt.PeerId, out var knownSid) && knownSid.IsValid())
                                            lanSid = knownSid;
                                        else if (_lanValidatedSteam.TryGetValue(tcpPkt.PeerId, out ulong validated) && validated != 0)
                                            lanSid = new CSteamID(validated);
                                        if (lanSid.IsValid())
                                            HandleHandshakeRequestPacket(lanSid, reader, tcpPkt.PeerId);
                                    }
                                    else if (!IsHost && tcpPkt.Type == PacketType.HandshakeAccept)
                                    {
                                        HandleHandshakeAcceptPacket(reader);
                                    }
                                }
                                catch (Exception hsEx)
                                {
                                    ModLogger.Warn($"[SteamP2PTransport] LAN handshake handling failed: {hsEx.Message}");
                                }
                                continue;
                            }
                            if (tcpPkt.Type == PacketType.LanTcpCutoverSync)
                            {
                                HandleLanTcpCutoverSync(effectiveSender, reader);
                                continue;
                            }
                            if (tcpPkt.Type == PacketType.BandwidthProbeChunk)
                            {
                                HandleLanTcpBandwidthProbeChunk(effectiveSender, reader);
                                continue;
                            }
                            if (tcpPkt.Type == PacketType.BandwidthProbeAck)
                            {
                                HandleLanTcpBandwidthProbeAck(effectiveSender, reader);
                                continue;
                            }
                            OnPacketReceived?.Invoke(effectiveSender, tcpPkt.Type, reader);
                        }
                    }
                }

                if (_direct != null)
                {
                    while (_direct.TryDequeueIncoming(out var directPkt))
                    {
                        using (var ms = new MemoryStream(directPkt.Payload, false))
                        using (var reader = new BinaryReader(ms))
                        {
                            NoteRx(directPkt.SenderId);
                            if (directPkt.Type == PacketType.MultipathCmdEnvelope)
                            {
                                _mpCmd.ReceiveEnvelope(directPkt.SenderId, pathTag: 1, reader, OnPacketReceived);
                                continue;
                            }
                            if (directPkt.Type == PacketType.LanTcpCutoverSync)
                            {
                                HandleLanTcpCutoverSync(directPkt.SenderId, reader);
                                continue;
                            }
                            OnPacketReceived?.Invoke(directPkt.SenderId, directPkt.Type, reader);
                        }
                    }
                }

                int[] pollChannels =
                {
                    (int)SendChannel.ReliableCommand,
                    (int)SendChannel.UnreliableSequenced,
                    (int)SendChannel.ReliableOrdered
                };

                for (int ci = 0; ci < pollChannels.Length; ci++)
                {
                    int ch = pollChannels[ci];
                    while (SteamNetworking.IsP2PPacketAvailable(out uint msgSize, ch))
                    {
                        byte[] buf = new byte[msgSize];
                        if (SteamNetworking.ReadP2PPacket(buf, msgSize, out uint bytesRead, out CSteamID remoteId, ch) && bytesRead >= 8)
                        {
                            if (buf[0] != 0x54 || buf[1] != 0x42) continue;

                            var pktType = (PacketType)buf[2];
                            byte senderId = buf[3];
                            int payloadLen = BitConverter.ToInt32(buf, 4);
                            if (8 + payloadLen > bytesRead) continue;

                            using (var ms = new MemoryStream(buf, 8, payloadLen, false))
                            using (var reader = new BinaryReader(ms))
                            {
                                HandleSteamPacket(remoteId, senderId, pktType, reader);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Error("[SteamP2PTransport] Exception in PollEvents", ex);
            }
        }

        private void HandleHandshakeRequestPacket(CSteamID remoteSteamId, BinaryReader reader, byte viaLanPeerId)
        {
            {
                string clientName = reader.ReadString();
                string ver = reader.ReadString();
                uint clientInstanceId = reader.BaseStream.Position + 4 <= reader.BaseStream.Length
                    ? reader.ReadUInt32()
                    : 0u;
                string localVerTag = ModInfo.HandshakeVersionTag;
                bool versionMatched = string.Equals(ver, localVerTag, StringComparison.Ordinal);
                if (!versionMatched)
                    ModLogger.Warn($"[SteamP2PTransport] Version mismatch! Host={localVerTag}, Client({clientName})={ver}");
                else
                    ModLogger.Info($"[SteamP2PTransport] Handshake from {clientName} (ver={ver}).");

                byte existingId = ResolvePlayerIdBySteamId(remoteSteamId);
                var existingPeer = _peers.Find(p =>
                    (existingId != 0 && p.PlayerId == existingId)
                    || (remoteSteamId.m_SteamID != 0 && p.SteamId64 == remoteSteamId.m_SteamID && p.PlayerId != LocalPlayerId));
                if (existingId == 0 && existingPeer != null)
                    existingId = existingPeer.PlayerId;

                bool isDuplicate = existingId != 0 && existingId != LocalPlayerId;
                byte assignedId = isDuplicate ? existingId : AllocateLowestFreePlayerId();
                // Handshake carried over the LAN/Virtual-LAN stream already authenticated slot viaLanPeerId.
                if (!isDuplicate && viaLanPeerId != 0 && !_playerToSteamId.ContainsKey(viaLanPeerId))
                    assignedId = viaLanPeerId;
                if (assignedId == 0)
                {
                    PruneStaleLobbyMembers();
                    assignedId = AllocateLowestFreePlayerId();
                }
                if (assignedId == 0)
                {
                    ModLogger.Warn($"[SteamP2PTransport] Rejected Handshake from {clientName} ({remoteSteamId.m_SteamID}): room full (maxPlayers={_maxPlayers}).");
                    return;
                }

                bool wasPendingLoss = _pendingPeerLoss.ContainsKey(assignedId);
                bool transportInstanceChanged = clientInstanceId != 0
                    && _peerTransportInstanceIds.TryGetValue(assignedId, out uint prevInstId)
                    && prevInstId != 0
                    && prevInstId != clientInstanceId;
                if (clientInstanceId != 0)
                    _peerTransportInstanceIds[assignedId] = clientInstanceId;

                // Treat a client that previously left (still inside 10s grace window) or restarted with a
                // fresh transport instance as a clean transport reset so circuit-breakers and RX seqs never carry over.
                bool treatAsFreshTransport = !isDuplicate || wasPendingLoss || transportInstanceChanged;

                _playerToSteamId[assignedId] = remoteSteamId;
                _pendingPeerLoss.Remove(assignedId);
                NoteRx(assignedId);
                if (treatAsFreshTransport)
                {
                    _cutoverPendingTs.Remove(assignedId);
                    _cutoverHoldQueue.Remove(assignedId);
                    _pinnedSnapshotRouteMode.Remove(assignedId);
                    _peerRecentFallbackUntilTs.Remove(assignedId);
                    _peerVlanRttBloatStreaks.Remove(assignedId);
                    _peerLanFirstRetryTs.Remove(assignedId);
                    _peerDirectFirstRetryTs.Remove(assignedId);
                    ClearReliableQueue(remoteSteamId.m_SteamID);
                    _direct?.RemovePeer(assignedId);
                    if (viaLanPeerId == 0)
                    {
                        _lanTcpCutoverPendingTs.Remove(assignedId);
                        _lanTcpCutoverHoldQueue.Remove(assignedId);
                        _lanTcp?.RemovePeer(assignedId);
                    }
                    else
                    {
                        _lanTcp?.ResetCircuitBreakersForLobby(assignedId);
                    }
                    _mpCmd.ResetPeer(assignedId, bumpTxGeneration: true);
                }
                else
                {
                    _direct?.ResetCircuitBreakersAndProbesForLobby(assignedId);
                    _lanTcp?.ResetCircuitBreakersForLobby(assignedId);
                }
                if (versionMatched) _peerSupportsMultipath.Add(assignedId);
                else _peerSupportsMultipath.Remove(assignedId);
                if (!_peerSteamBw.TryGetValue(assignedId, out var bwSt))
                {
                    bwSt = new SteamPeerBwState { ConnectedTs = Stopwatch.GetTimestamp() };
                    _peerSteamBw[assignedId] = bwSt;
                }
                else if (treatAsFreshTransport)
                {
                    bwSt.ConnectedTs = Stopwatch.GetTimestamp();
                    bwSt.MeasuredBulkKbps = 0;
                    bwSt.WarmupDone = false;
                    bwSt.LastProbeSentTs = 0;
                }

                var peer = new PeerInfo
                {
                    PlayerId = assignedId,
                    PlayerName = clientName,
                    SteamId64 = remoteSteamId.m_SteamID,
                    IsReady = isDuplicate && (existingPeer?.IsReady ?? false)
                };
                _peers.RemoveAll(p => p.PlayerId == assignedId || (remoteSteamId.m_SteamID != 0 && p.SteamId64 == remoteSteamId.m_SteamID && p.PlayerId != LocalPlayerId));
                _peers.Add(peer);
                _peers.Sort((a, b) => a.PlayerId.CompareTo(b.PlayerId));

                byte[] acceptPayload = SerializePayload(w =>
                {
                    w.Write(assignedId);
                    w.Write((byte)_peers.Count);
                    foreach (var p in _peers)
                    {
                        w.Write(p.PlayerId);
                        w.Write(p.PlayerName);
                        w.Write(p.SteamId64);
                        w.Write(p.IsReady);
                    }
                    w.Write(localVerTag);
                    w.Write((byte)_peers.Count);
                    foreach (var p in _peers)
                        w.Write(p.EffectiveFactionSlot);
                });

                // Answer on the same path the request arrived on so a Steam-less rejoin over LAN/VLAN completes.
                bool acceptSentOverLan = viaLanPeerId != 0 && _lanTcp != null
                    && _lanTcp.TrySendCommittedControlPacket(assignedId, SendChannel.ReliableCommand, PacketType.HandshakeAccept, acceptPayload);
                if (!acceptSentOverLan)
                    SendToSteamUserPayload(remoteSteamId, SendChannel.ReliableCommand, PacketType.HandshakeAccept, acceptPayload);
                else
                    ModLogger.Info($"[SteamP2PTransport] HandshakeAccept for P{assignedId} delivered over LAN/Virtual-LAN stream (Steam-independent).");

                if (isDuplicate)
                    ModLogger.Info($"[SteamP2PTransport] Deduplicated repeat Handshake from {clientName} ({remoteSteamId.m_SteamID}) -> keeping PlayerId={assignedId}");
                else
                    ModLogger.Info($"[SteamP2PTransport] Accepted Steam peer {clientName} ({remoteSteamId.m_SteamID}) -> PlayerId={assignedId}");

                ulong hostSteamId64 = 0;
                try { hostSteamId64 = SteamUser.GetSteamID().m_SteamID; } catch { }
                _lanTcp?.SetLocalIdentity(LocalPlayerId, hostSteamId64);
                _lanTcp?.RefreshLocalCandidatesIfChanged();
                SendLanTcpCandidatesToPeer(assignedId);

                _direct?.SetLocalPlayerId(LocalPlayerId);
                _direct?.RefreshExternalCandidatesAsync();
                SendDirectCandidatesToPeer(assignedId);
                // A LAN/VLAN session re-established before this slot was re-registered could not start its cutover
                // barrier (no Steam mapping yet); kick it off now so TX is enabled without waiting on Steam.
                if (_lanTcp != null && _lanTcp.HasCommittedSession(assignedId) && !_lanTcp.IsPeerActive(assignedId))
                    SendLanTcpCutoverBarrierToPeer(assignedId);
                OnPeerConnected?.Invoke(peer);
                if (!versionMatched)
                    OnVersionMismatch?.Invoke(clientName, localVerTag, ver);
                return;
            }
        }

        private void HandleHandshakeAcceptPacket(BinaryReader reader)
        {
            {
                LocalPlayerId = reader.ReadByte();
                NoteRx(1);
                byte count = reader.ReadByte();
                _peers.Clear();
                _playerToSteamId.Clear();
                var acceptedPeers = new List<PeerInfo>(count);
                for (int i = 0; i < count; i++)
                {
                    byte pid = reader.ReadByte();
                    var p = new PeerInfo
                    {
                        PlayerId = pid,
                        FactionSlot = pid,
                        PlayerName = reader.ReadString(),
                        SteamId64 = reader.ReadUInt64(),
                        IsReady = reader.ReadBoolean()
                    };
                    acceptedPeers.Add(p);
                    _peers.RemoveAll(existing => existing.PlayerId == p.PlayerId || (p.SteamId64 != 0 && existing.SteamId64 == p.SteamId64 && existing.PlayerId != 1));
                    _peers.Add(p);
                    if (p.SteamId64 != 0)
                        _playerToSteamId[p.PlayerId] = new CSteamID(p.SteamId64);
                }
                string hostVer = reader.BaseStream.Position < reader.BaseStream.Length
                    ? reader.ReadString()
                    : (_currentLobbyId.IsValid() ? SteamMatchmaking.GetLobbyData(_currentLobbyId, "tab_coop_ver") : string.Empty);
                if (string.IsNullOrEmpty(hostVer))
                    hostVer = Loc.T("mod.ver_legacy");
                if (reader.BaseStream.Position < reader.BaseStream.Length)
                {
                    byte slotCount = reader.ReadByte();
                    for (int i = 0; i < slotCount && reader.BaseStream.Position < reader.BaseStream.Length; i++)
                    {
                        byte slot = reader.ReadByte();
                        if (i < acceptedPeers.Count && slot >= 1 && slot <= 3)
                            acceptedPeers[i].FactionSlot = slot;
                    }
                }

                string localVerTag = ModInfo.HandshakeVersionTag;
                bool hostVerMatched = string.Equals(hostVer, localVerTag, StringComparison.Ordinal);
                _mpCmd.ResetPeer(1, bumpTxGeneration: true);
                _pinnedSnapshotRouteMode.Remove(1);
                _peerRecentFallbackUntilTs.Remove(1);
                _direct?.ResetCircuitBreakersAndProbesForLobby(1);
                _lanTcp?.ResetCircuitBreakersForLobby(1);
                if (hostVerMatched) _peerSupportsMultipath.Add(1);
                else _peerSupportsMultipath.Remove(1);

                ulong clientSteamId64 = 0;
                try { clientSteamId64 = SteamUser.GetSteamID().m_SteamID; } catch { }
                _lanTcp?.SetLocalIdentity(LocalPlayerId, clientSteamId64);
                _lanTcp?.RefreshLocalCandidatesIfChanged();
                SendLanTcpCandidatesToPeer(1);

                _direct?.SetLocalPlayerId(LocalPlayerId);
                _direct?.RefreshExternalCandidatesAsync();
                SendDirectCandidatesToPeer(1);
                ModLogger.Info($"[SteamP2PTransport] Joined Host Lobby! Assigned LocalPlayerId={LocalPlayerId}, HostVer={hostVer}");
                OnPeerConnected?.Invoke(_peers.Find(p => p.PlayerId == LocalPlayerId));
                if (!hostVerMatched)
                {
                    string hostName = _peers.Find(p => p.PlayerId == 1)?.PlayerName ?? "Host";
                    ModLogger.Warn($"[SteamP2PTransport] Version mismatch! Client={localVerTag}, Host({hostName})={hostVer}");
                    OnVersionMismatch?.Invoke(hostName, localVerTag, hostVer);
                }
                return;
            }
        }

        private void HandleSteamPacket(CSteamID remoteSteamId, byte senderId, PacketType pktType, BinaryReader reader)
        {
            if (IsHost && pktType == PacketType.HandshakeRequest)
            {
                HandleHandshakeRequestPacket(remoteSteamId, reader, 0);
                return;
            }

            if (!IsHost && pktType == PacketType.HandshakeAccept)
            {
                HandleHandshakeAcceptPacket(reader);
                return;
            }

            byte resolvedSender = senderId != 0 ? senderId : ResolvePlayerIdBySteamId(remoteSteamId);
            NoteRx(resolvedSender);
            if (pktType == PacketType.MultipathCmdEnvelope)
            {
                _mpCmd.ReceiveEnvelope(resolvedSender, pathTag: 2, reader, OnPacketReceived);
                return;
            }
            if (pktType == PacketType.LanTcpEndpointExchange)
            {
                HandleLanTcpEndpointExchange(resolvedSender, reader);
                return;
            }
            if (pktType == PacketType.LanTcpCutoverSync)
            {
                HandleLanTcpCutoverSync(resolvedSender, reader);
                return;
            }
            if (pktType == PacketType.DirectEndpointExchange)
            {
                HandleDirectEndpointExchange(resolvedSender, reader);
                return;
            }
            if (pktType == PacketType.DirectCutoverSync)
            {
                HandleDirectCutoverSync(resolvedSender, reader);
                return;
            }
            if (pktType == PacketType.DirectFallbackBatch)
            {
                HandleDirectFallbackBatch(resolvedSender, reader);
                return;
            }
            if (pktType == PacketType.BandwidthProbeChunk)
            {
                HandleSteamBandwidthProbeChunk(remoteSteamId, resolvedSender, reader);
                return;
            }
            if (pktType == PacketType.BandwidthProbeAck)
            {
                HandleSteamBandwidthProbeAck(resolvedSender, reader);
                return;
            }

            OnPacketReceived?.Invoke(senderId, pktType, reader);
        }

        public void SyncPeers(IEnumerable<PeerInfo> peers)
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
                    IsLocalOrPrivateLan = p.IsLocalOrPrivateLan || IsPeerLanTcpActive(p.PlayerId)
                });
                if (p.SteamId64 != 0)
                    _playerToSteamId[p.PlayerId] = new CSteamID(p.SteamId64);
            }
        }

        public void SetLobbyJoinable(bool joinable)
        {
            if (_disposed || !IsActive || !IsHost || !_currentLobbyId.IsValid()) return;
            try
            {
                SteamMatchmaking.SetLobbyJoinable(_currentLobbyId, joinable);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[SteamP2PTransport] SetLobbyJoinable({joinable}) failed: {ex.Message}");
            }
        }

        public void DisconnectPeer(byte playerId)
        {
            if (playerId == 0 || playerId == LocalPlayerId) return;
            if (_playerToSteamId.TryGetValue(playerId, out var sid))
                ClearReliableQueue(sid.m_SteamID);
            _playerToSteamId.Remove(playerId);
            _peers.RemoveAll(p => p.PlayerId == playerId);
            _lanTcpCutoverPendingTs.Remove(playerId);
            _lanTcpCutoverHoldQueue.Remove(playerId);
            _cutoverPendingTs.Remove(playerId);
            _cutoverHoldQueue.Remove(playerId);
            _peerLanTcpBw.Remove(playerId);
            _peerSteamBw.Remove(playerId);
            _pinnedSnapshotRouteMode.Remove(playerId);
            _peerSupportsMultipath.Remove(playerId);
            _peerRecentFallbackUntilTs.Remove(playerId);
            _peerVlanRttBloatStreaks.Remove(playerId);
            _peerTransportInstanceIds.Remove(playerId);
            _peerLanFirstRetryTs.Remove(playerId);
            _peerDirectFirstRetryTs.Remove(playerId);
            _mpCmd.ResetPeer(playerId, bumpTxGeneration: false);
            _lanTcp?.RemovePeer(playerId);
            _direct?.RemovePeer(playerId);
        }

        public void OnReturningToLobby()
        {
            _pinnedSnapshotRouteMode.Clear();
            _peerRecentFallbackUntilTs.Clear();
            _peerVlanRttBloatStreaks.Clear();
            _direct?.ResetCircuitBreakersAndProbesForLobby();
            _lanTcp?.ResetCircuitBreakersForLobby();
            long nowTs = Stopwatch.GetTimestamp();
            foreach (var st in _peerSteamBw.Values)
            {
                st.LastProbeSentTs = 0;
                st.ConnectedTs = nowTs;
                if (st.MeasuredBulkKbps > 0 && st.MeasuredBulkKbps < 128)
                    st.MeasuredBulkKbps = 0;
            }
            foreach (var st in _peerLanTcpBw.Values)
            {
                st.LastProbeSentTs = 0;
                st.ConnectedTs = nowTs;
            }
        }

        private void PumpSteamBandwidthProbes()
        {
            if (!IsActive || !IsHost || _reliableBulkSendQueues.Count > 0) return;
            if (Sync.CoopSessionManager.IsInSyncedLevel
                || Sync.CoopSessionManager.IsSnapshotReloadOrBarrierInProgress
                || !Sync.CoopSessionManager.IsLobbySettledForBandwidthProbe)
                return;
            long nowTs = Stopwatch.GetTimestamp();
            double swToMs = 1000.0 / Stopwatch.Frequency;

            foreach (var kv in _playerToSteamId)
            {
                byte pid = kv.Key;
                CSteamID steamId = kv.Value;
                if (pid == LocalPlayerId || !steamId.IsValid()) continue;

                // Never probe while active bulk transfer is queued or in-flight.
                if (TryGetPeerOutboundBulkPendingBytes(pid, out long pending) && pending > 0)
                    continue;

                if (!_peerSteamBw.TryGetValue(pid, out var st))
                {
                    st = new SteamPeerBwState { ConnectedTs = nowTs };
                    _peerSteamBw[pid] = st;
                }

                double sinceConnectMs = (nowTs - st.ConnectedTs) * swToMs;
                if (sinceConnectMs < 1300.0) continue;

                double sinceLastProbeMs = st.LastProbeSentTs > 0 ? (nowTs - st.LastProbeSentTs) * swToMs : double.MaxValue;
                bool needsWarmup = !st.WarmupDone && sinceLastProbeMs >= 5000.0;
                bool needsBurst = st.WarmupDone && st.MeasuredBulkKbps == 0 && sinceLastProbeMs >= 8000.0;
                bool needsRefresh = st.MeasuredBulkKbps > 0 && sinceLastProbeMs >= 90000.0;
                if (!needsWarmup && !needsBurst && !needsRefresh) continue;

                st.LastProbeSentTs = nowTs;
                ushort probeId = st.NextProbeId++;
                if (probeId == 0) probeId = st.NextProbeId++;

                if (!st.WarmupDone)
                {
                    // Phase 0: 14-byte zero-pad warmup frame to calibrate baseline Steam stream RTT.
                    long startTs = Stopwatch.GetTimestamp();
                    SendToSteamUser(steamId, SendChannel.ReliableOrdered, PacketType.BandwidthProbeChunk, w =>
                    {
                        w.Write(probeId);
                        w.Write((byte)0);
                        w.Write((byte)1);
                        w.Write(startTs);
                        w.Write((ushort)0);
                    });
                }
                else
                {
                    // Phase 1: 12 x 2.7 KB (~32 KB) burst over Steam ReliableOrdered to measure bottleneck throughput.
                    long startTs = Stopwatch.GetTimestamp();
                    for (int i = 0; i < StreamBwProbeChunks; i++)
                    {
                        byte idx = (byte)i;
                        SendToSteamUser(steamId, SendChannel.ReliableOrdered, PacketType.BandwidthProbeChunk, w =>
                        {
                            w.Write(probeId);
                            w.Write(idx);
                            w.Write((byte)StreamBwProbeChunks);
                            w.Write(startTs);
                            w.Write((ushort)StreamBwProbeChunkPadBytes);
                            w.Write(SharedZeroProbePad, 0, StreamBwProbeChunkPadBytes);
                        });
                    }
                }
                break; // Probe at most one peer per frame
            }
        }

        private void HandleSteamBandwidthProbeChunk(CSteamID remoteSteamId, byte senderId, BinaryReader reader)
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
            if (!_peerSteamBw.TryGetValue(peerKey, out var st))
            {
                st = new SteamPeerBwState { ConnectedTs = nowTs };
                _peerSteamBw[peerKey] = st;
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
                CSteamID replyTarget = remoteSteamId.IsValid() ? remoteSteamId : _hostSteamId;
                if (replyTarget.IsValid())
                {
                    SendToSteamUser(replyTarget, SendChannel.ReliableCommand, PacketType.BandwidthProbeAck, w =>
                    {
                        w.Write(probeId);
                        w.Write(total);
                        w.Write(rxBytes);
                        w.Write(recvSpanUs);
                        w.Write(senderStartTs);
                    });
                }
            }
        }

        private void HandleSteamBandwidthProbeAck(byte senderId, BinaryReader reader)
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
            if (!_peerSteamBw.TryGetValue(senderId, out var st))
            {
                st = new SteamPeerBwState { ConnectedTs = nowTs };
                _peerSteamBw[senderId] = st;
            }

            if (total <= 1 || rxBytes < 1024)
            {
                st.BaseRttMs = st.BaseRttMs <= 0.0 ? roundTripMs : Math.Min(st.BaseRttMs, roundTripMs);
                st.WarmupDone = true;
                st.LastProbeSentTs = 0; // Trigger Phase 1 32KB burst on next idle pump
                return;
            }

            double baseRtt = st.BaseRttMs > 0.0 ? st.BaseRttMs : 25.0;
            double recvSpanMs = Math.Max(0.4, recvSpanUs / 1000.0);
            double rttSubMs = Math.Max(0.6, roundTripMs - baseRtt * 0.90);
            double effectiveMs = Math.Max(recvSpanMs, rttSubMs);
            uint kbps = (uint)Math.Max(16.0, Math.Min(500000.0, (rxBytes / 1024.0) / (effectiveMs / 1000.0)));

            st.MeasuredBulkKbps = st.MeasuredBulkKbps == 0
                ? kbps
                : (uint)(st.MeasuredBulkKbps * 0.4 + kbps * 0.6);

            string steamLabel = GetSteamPeerPathLabel(senderId, out _);
            ResolvePeerSnapshotRoute(senderId, out byte snapMode, out string bestBulk, out uint bestKbps);
            ModLogger.Info($"[SteamP2PTransport] Idle Steam BW probe P{senderId} ({steamLabel}): {st.MeasuredBulkKbps:N0} KB/s (baseRtt={baseRtt:F1}ms, xfer={effectiveMs:F1}ms) -> SelectedBulkPath=\"{bestBulk}\" ({bestKbps:N0} KB/s, mode={snapMode})");
        }

        private void InitializeLanTcpFastPath(bool isHost, ulong localSteamId64)
        {
            DisposeLanTcpOnly();
            try
            {
                _lanTcp = new LanTcpUpgradeManager(isHost);
                _lanTcp.SetLocalIdentity(LocalPlayerId, localSteamId64);
                _lanTcp.ValidateRemotePeerFunc = ValidateLanTcpRemotePeer;
                _lanTcp.LocalCandidatesUpdated = (cands, token) =>
                    _mainThreadActions.Enqueue(() => BroadcastLanTcpCandidatesToAll(cands, token));
                _lanTcp.PeerCutoverNeeded = peerId =>
                    _mainThreadActions.Enqueue(() => SendLanTcpCutoverBarrierToPeer(peerId));
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[SteamP2PTransport] LanTcpUpgrade init skipped (DirectFastPath / Steam P2P active): {ex.Message}");
                _lanTcp = null;
            }
        }

        private void DisposeLanTcpOnly()
        {
            _lanTcpCutoverPendingTs.Clear();
            _lanTcpCutoverHoldQueue.Clear();
            _nextLanTcpRetryTs = 0;
            try { _lanTcp?.Dispose(); } catch { }
            _lanTcp = null;
        }

        private byte ValidateLanTcpRemotePeer(byte claimedPlayerId, ulong remoteSteamId64)
        {
            if (remoteSteamId64 == 0) return 0;
            if (IsHost)
            {
                byte pid = ResolvePlayerIdBySteamId(new CSteamID(remoteSteamId64));
                if (pid >= 2) { _lanValidatedSteam[pid] = remoteSteamId64; return pid; }
                for (int i = 0; i < _peers.Count; i++)
                {
                    var p = _peers[i];
                    if (p != null && p.PlayerId >= 2 && p.SteamId64 == remoteSteamId64)
                    {
                        _lanValidatedSteam[p.PlayerId] = remoteSteamId64;
                        return p.PlayerId;
                    }
                }

                // Peer was dropped by the Host (Steam outage outlasted the grace window) but its SteamID was in the
                // room moments ago: let it come back over LAN/VLAN with the original slot if still free. The 64-bit
                // session token (only ever sent over Steam) has already been verified by the caller.
                if (_recentlyLostSteam.TryGetValue(remoteSteamId64, out var lost))
                {
                    double ageMs = (Stopwatch.GetTimestamp() - lost.Value) * 1000.0 / Stopwatch.Frequency;
                    if (ageMs <= RecentlyLostRetainMs && lost.Key >= 2 && !_playerToSteamId.ContainsKey(lost.Key))
                    {
                        _lanValidatedSteam[lost.Key] = remoteSteamId64;
                        return lost.Key;
                    }
                }
                return 0;
            }
            else
            {
                if (_hostSteamId.IsValid() && remoteSteamId64 == _hostSteamId.m_SteamID)
                    return 1;
                return 0;
            }
        }

        private void SetPeerLocalLanFlag(byte peerId, bool isLocalLan)
        {
            for (int i = 0; i < _peers.Count; i++)
            {
                if (_peers[i] != null && _peers[i].PlayerId == peerId)
                    _peers[i].IsLocalOrPrivateLan = isLocalLan;
            }
        }

        private long _nextLanTcpRetryTs;

        private void PumpLanTcpFastPath()
        {
            if (_lanTcp == null || !IsActive) return;

            _lanTcp.PollHealthAndRetries();
            while (_lanTcp.TryDequeueDroppedPeer(out byte droppedPid))
            {
                _peerRecentFallbackUntilTs[droppedPid] = Stopwatch.GetTimestamp() + (long)(30.0 * Stopwatch.Frequency);
                _peerVlanRttBloatStreaks.Remove(droppedPid);
                _direct?.RefreshCandidateSelection(droppedPid);

                _lanTcpCutoverPendingTs.Remove(droppedPid);
                bool hasSteamId = _playerToSteamId.TryGetValue(droppedPid, out var steamId) && steamId.IsValid();
                if (hasSteamId)
                    FlushLanTcpCutoverHoldQueue(droppedPid, steamId);
                else
                    _lanTcpCutoverHoldQueue.Remove(droppedPid);

                // Replay recent MultipathCmdEnvelope tail over healthy backup path so zero commands sitting
                // in the dead/demoted TCP socket's kernel send buffer can ever be lost.
                var tailEnvs = _mpCmd.GetRecentEnvelopesForFailover(droppedPid);
                if (tailEnvs != null && tailEnvs.Count > 0)
                {
                    for (int i = 0; i < tailEnvs.Count; i++)
                    {
                        byte[] env = tailEnvs[i];
                        if (_direct != null && _direct.TrySendPacket(droppedPid, SendChannel.ReliableCommand, PacketType.MultipathCmdEnvelope, env))
                            continue;
                        if (hasSteamId)
                            SendToSteamUserPayload(steamId, SendChannel.ReliableCommand, PacketType.MultipathCmdEnvelope, env);
                    }
                }

                _peerLanTcpBw.Remove(droppedPid);
                _pinnedSnapshotRouteMode.Remove(droppedPid);
                SetPeerLocalLanFlag(droppedPid, false);
                ModLogger.Warn($"[SteamP2PTransport] LAN/Virtual-LAN TCP link dropped/demoted for P{droppedPid}; failed over seamlessly (replayedCmdTail={tailEnvs?.Count ?? 0}) to DirectFastPath / Steam P2P.");
            }

            if (_playerToSteamId.Count <= 1) return;

            long nowTs = Stopwatch.GetTimestamp();
            double swToMs = 1000.0 / Stopwatch.Frequency;
            bool anyNotOnLanTcp = false;
            foreach (var kv in _playerToSteamId)
            {
                if (kv.Key != LocalPlayerId && kv.Value.IsValid() && !_lanTcp.IsPeerActive(kv.Key))
                {
                    anyNotOnLanTcp = true;
                    break;
                }
            }

            if (anyNotOnLanTcp)
            {
                long firstTs = 0;
                foreach (var kv in _playerToSteamId)
                {
                    if (kv.Key != LocalPlayerId && kv.Value.IsValid() && !_lanTcp.IsPeerActive(kv.Key))
                    {
                        if (!_peerLanFirstRetryTs.TryGetValue(kv.Key, out firstTs))
                        {
                            firstTs = nowTs;
                            _peerLanFirstRetryTs[kv.Key] = nowTs;
                        }
                        break;
                    }
                }
                double retryAgeMs = firstTs > 0 ? (nowTs - firstTs) * swToMs : 0.0;
                double retryIntervalMs = retryAgeMs < 15000.0 ? 3000.0 : 15000.0;
                if (_nextLanTcpRetryTs == 0 || (nowTs - _nextLanTcpRetryTs) * swToMs >= retryIntervalMs)
                {
                    _nextLanTcpRetryTs = nowTs;
                    _lanTcp.RefreshLocalCandidatesIfChanged();
                    var cands = _lanTcp.GetLocalCandidatesSnapshot();
                    if (cands != null && cands.Count > 0 && _lanTcp.SessionToken != 0)
                    {
                        foreach (var kv in _playerToSteamId)
                        {
                            if (kv.Key != LocalPlayerId && kv.Value.IsValid() && !_lanTcp.IsPeerActive(kv.Key))
                                SendLanTcpCandidatesPayload(kv.Value, cands, _lanTcp.SessionToken);
                        }
                    }
                }
            }
        }

        private void PumpLanTcpBandwidthProbes()
        {
            if (!IsActive || !IsHost || _lanTcp == null) return;
            if (Sync.CoopSessionManager.IsInSyncedLevel
                || Sync.CoopSessionManager.IsSnapshotReloadOrBarrierInProgress
                || !Sync.CoopSessionManager.IsLobbySettledForBandwidthProbe)
                return;
            long nowTs = Stopwatch.GetTimestamp();
            double swToMs = 1000.0 / Stopwatch.Frequency;

            foreach (var kv in _playerToSteamId)
            {
                byte pid = kv.Key;
                if (pid == LocalPlayerId || !_lanTcp.IsPeerActive(pid)) continue;
                if (TryGetPeerOutboundBulkPendingBytes(pid, out long pending) && pending > 0)
                    continue;

                if (!_peerLanTcpBw.TryGetValue(pid, out var st))
                {
                    st = new SteamPeerBwState { ConnectedTs = nowTs };
                    _peerLanTcpBw[pid] = st;
                }

                double sinceConnectMs = (nowTs - st.ConnectedTs) * swToMs;
                if (sinceConnectMs < 900.0) continue;

                double sinceLastProbeMs = st.LastProbeSentTs > 0 ? (nowTs - st.LastProbeSentTs) * swToMs : double.MaxValue;
                bool needsWarmup = !st.WarmupDone && sinceLastProbeMs >= 4000.0;
                bool needsBurst = st.WarmupDone && st.MeasuredBulkKbps == 0 && sinceLastProbeMs >= 6000.0;
                bool needsRefresh = st.MeasuredBulkKbps > 0 && sinceLastProbeMs >= 90000.0;
                if (!needsWarmup && !needsBurst && !needsRefresh) continue;

                st.LastProbeSentTs = nowTs;
                ushort probeId = st.NextProbeId++;
                if (probeId == 0) probeId = st.NextProbeId++;

                if (!st.WarmupDone)
                {
                    long startTs = Stopwatch.GetTimestamp();
                    byte[] payload = SerializePayload(w =>
                    {
                        w.Write(probeId);
                        w.Write((byte)0);
                        w.Write((byte)1);
                        w.Write(startTs);
                        w.Write((ushort)0);
                    });
                    _lanTcp.TrySendPacket(pid, SendChannel.ReliableOrdered, PacketType.BandwidthProbeChunk, payload);
                }
                else
                {
                    long startTs = Stopwatch.GetTimestamp();
                    for (int i = 0; i < StreamBwProbeChunks; i++)
                    {
                        byte idx = (byte)i;
                        byte[] payload = SerializePayload(w =>
                        {
                            w.Write(probeId);
                            w.Write(idx);
                            w.Write((byte)StreamBwProbeChunks);
                            w.Write(startTs);
                            w.Write((ushort)StreamBwProbeChunkPadBytes);
                            w.Write(SharedZeroProbePad, 0, StreamBwProbeChunkPadBytes);
                        });
                        _lanTcp.TrySendPacket(pid, SendChannel.ReliableOrdered, PacketType.BandwidthProbeChunk, payload);
                    }
                }
                break;
            }
        }

        private void HandleLanTcpBandwidthProbeChunk(byte senderId, BinaryReader reader)
        {
            if (_lanTcp == null || reader.BaseStream.Length - reader.BaseStream.Position < 14) return;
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
            if (!_peerLanTcpBw.TryGetValue(peerKey, out var st))
            {
                st = new SteamPeerBwState { ConnectedTs = nowTs };
                _peerLanTcpBw[peerKey] = st;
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
                byte[] ackPayload = SerializePayload(w =>
                {
                    w.Write(probeId);
                    w.Write(total);
                    w.Write(rxBytes);
                    w.Write(recvSpanUs);
                    w.Write(senderStartTs);
                });
                _lanTcp.TrySendCommittedControlPacket(peerKey, SendChannel.ReliableCommand, PacketType.BandwidthProbeAck, ackPayload);
            }
        }

        private void HandleLanTcpBandwidthProbeAck(byte senderId, BinaryReader reader)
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
            if (!_peerLanTcpBw.TryGetValue(senderId, out var st))
            {
                st = new SteamPeerBwState { ConnectedTs = nowTs };
                _peerLanTcpBw[senderId] = st;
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

            ResolvePeerSnapshotRoute(senderId, out byte snapMode, out string bestBulk, out uint bestKbps);
            ModLogger.Info($"[SteamP2PTransport] Idle LanTCP BW probe P{senderId}: {st.MeasuredBulkKbps:N0} KB/s (baseRtt={baseRtt:F1}ms, xfer={effectiveMs:F1}ms) -> SelectedBulkPath=\"{bestBulk}\" ({bestKbps:N0} KB/s, mode={snapMode})");
        }

        private void SendLanTcpCandidatesToPeer(byte targetPlayerId)
        {
            if (_lanTcp == null || targetPlayerId == 0 || targetPlayerId == LocalPlayerId) return;
            if (!_playerToSteamId.TryGetValue(targetPlayerId, out var steamId) || !steamId.IsValid()) return;
            var cands = _lanTcp.GetLocalCandidatesSnapshot();
            SendLanTcpCandidatesPayload(steamId, cands, _lanTcp.SessionToken);
        }

        private void BroadcastLanTcpCandidatesToAll(IReadOnlyList<DirectEndpointCandidate> cands, ulong token)
        {
            if (!IsActive || _lanTcp == null || cands == null || cands.Count == 0) return;
            if (IsHost)
            {
                foreach (var kv in _playerToSteamId)
                {
                    if (kv.Key != LocalPlayerId && kv.Value.IsValid())
                        SendLanTcpCandidatesPayload(kv.Value, cands, token);
                }
            }
            else if (LocalPlayerId != 0 && _hostSteamId.IsValid() && token != 0)
            {
                SendLanTcpCandidatesPayload(_hostSteamId, cands, token);
            }
        }

        private void SendLanTcpCandidatesPayload(CSteamID targetSteamId, IReadOnlyList<DirectEndpointCandidate> cands, ulong token)
        {
            if (cands == null || cands.Count == 0) return;
            if (!IsHost && token == 0) return;
            SendToSteamUser(targetSteamId, SendChannel.ReliableCommand, PacketType.LanTcpEndpointExchange, w =>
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

        private void HandleLanTcpEndpointExchange(byte senderId, BinaryReader reader)
        {
            if (_lanTcp == null || senderId == 0) return;
            bool hadTokenBefore = _lanTcp.SessionToken != 0;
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
            _lanTcp.SetRemotePeerCandidates(senderId, token, list);

            // Once Client learns Host's _sessionToken, advertise Client's own LAN/VLAN listener candidates back to Host
            // so Host can also reverse-connect if Host's inbound TCP port is blocked by Windows Firewall.
            if (!IsHost && !hadTokenBefore && _lanTcp.SessionToken != 0 && _hostSteamId.IsValid())
            {
                var localCands = _lanTcp.GetLocalCandidatesSnapshot();
                if (localCands != null && localCands.Count > 0)
                    SendLanTcpCandidatesPayload(_hostSteamId, localCands, _lanTcp.SessionToken);
            }
        }

        private void SendLanTcpCutoverBarrierToPeer(byte peerId)
        {
            if (!IsActive || _lanTcp == null || peerId == 0 || peerId == LocalPlayerId) return;
            if (_lanTcpCutoverPendingTs.ContainsKey(peerId) || _lanTcp.IsPeerActive(peerId)) return;
            if (!_lanTcp.HasCommittedSession(peerId)) return;
            if (!_playerToSteamId.TryGetValue(peerId, out var steamId) || !steamId.IsValid()) return;

            _lanTcpCutoverPendingTs[peerId] = Stopwatch.GetTimestamp();
            if (!_lanTcpCutoverHoldQueue.ContainsKey(peerId))
                _lanTcpCutoverHoldQueue[peerId] = new List<HeldCommand>();

            byte[] barrierPayload = { 0 };
            if (_direct != null && _direct.TrySendPacket(peerId, SendChannel.ReliableCommand, PacketType.LanTcpCutoverSync, barrierPayload))
                return;

            SendToSteamUserPayload(steamId, SendChannel.ReliableCommand, PacketType.LanTcpCutoverSync, barrierPayload);
        }

        private void HandleLanTcpCutoverSync(byte senderId, BinaryReader reader)
        {
            if (senderId == 0 || _lanTcp == null) return;
            byte phase = reader.ReadByte();

            if (phase == 0)
            {
                // Ensure our own outbound barrier to senderId has also been initiated
                if (!_lanTcp.IsPeerActive(senderId) && !_lanTcpCutoverPendingTs.ContainsKey(senderId))
                    SendLanTcpCutoverBarrierToPeer(senderId);

                byte[] ackPayload = { 1 };
                if (!_lanTcp.TrySendCommittedControlPacket(senderId, SendChannel.ReliableCommand, PacketType.LanTcpCutoverSync, ackPayload))
                {
                    if (_playerToSteamId.TryGetValue(senderId, out var steamId) && steamId.IsValid())
                        SendToSteamUserPayload(steamId, SendChannel.ReliableCommand, PacketType.LanTcpCutoverSync, ackPayload);
                }
                return;
            }

            // Phase 1: Remote peer confirmed all pre-cutover frames arrived and LanTcp stream is live.
            _lanTcpCutoverPendingTs.Remove(senderId);
            _lanTcp.EnableTxAfterBarrier(senderId);
            SetPeerLocalLanFlag(senderId, true);
            if (!_peerLanTcpBw.ContainsKey(senderId))
                _peerLanTcpBw[senderId] = new SteamPeerBwState { ConnectedTs = Stopwatch.GetTimestamp() };

            // Only park Direct UDP TX when true physical LAN (LanIPv4) took over.
            // When LanTcp is VirtualLan, keep Direct UDP active on disjoint WAN candidates for multipath & 0ms failover!
            bool isPhysicalLan = _lanTcp.TryGetPeerActiveKind(senderId, out var committedLanKind)
                && committedLanKind == DirectCandidateKind.LanIPv4;
            if (_direct != null)
            {
                if (isPhysicalLan)
                {
                    var residual = _direct.SuspendTxForHigherPriorityPath(senderId);
                    if (residual != null && residual.Count > 0)
                        SendFallbackBatchViaSteam(senderId, residual);
                }
                else
                {
                    _direct.RefreshCandidateSelection(senderId);
                }
            }
            _cutoverPendingTs.Remove(senderId);
            if (_cutoverHoldQueue.TryGetValue(senderId, out var directHeld) && directHeld.Count > 0)
            {
                _playerToSteamId.TryGetValue(senderId, out var steamId);
                for (int i = 0; i < directHeld.Count; i++)
                {
                    var item = directHeld[i];
                    if (!_lanTcp.TrySendPacket(senderId, SendChannel.ReliableCommand, item.Type, item.Payload) && steamId.IsValid())
                        SendToSteamUserPayload(steamId, SendChannel.ReliableCommand, item.Type, item.Payload);
                }
                directHeld.Clear();
            }

            if (_lanTcpCutoverHoldQueue.TryGetValue(senderId, out var held) && held.Count > 0)
            {
                _playerToSteamId.TryGetValue(senderId, out var steamId);
                for (int i = 0; i < held.Count; i++)
                {
                    var item = held[i];
                    if (!_lanTcp.TrySendPacket(senderId, SendChannel.ReliableCommand, item.Type, item.Payload) && steamId.IsValid())
                        SendToSteamUserPayload(steamId, SendChannel.ReliableCommand, item.Type, item.Payload);
                }
                held.Clear();
            }
        }

        private void CheckExpiredLanTcpCutoverBarriers()
        {
            if (_lanTcpCutoverPendingTs.Count == 0) return;
            long now = Stopwatch.GetTimestamp();
            List<byte> expired = null;
            foreach (var kv in _lanTcpCutoverPendingTs)
            {
                double waitMs = (now - kv.Value) * 1000.0 / Stopwatch.Frequency;
                if (waitMs >= LanTcpCutoverHoldTimeoutMs)
                {
                    if (expired == null) expired = new List<byte>();
                    expired.Add(kv.Key);
                }
            }
            if (expired == null) return;
            for (int i = 0; i < expired.Count; i++)
            {
                byte peerId = expired[i];
                if (_lanTcp != null && _lanTcp.HasCommittedSession(peerId))
                {
                    _lanTcpCutoverPendingTs.Remove(peerId);
                    _lanTcp.EnableTxAfterBarrier(peerId);
                    SetPeerLocalLanFlag(peerId, true);
                }
                if (_playerToSteamId.TryGetValue(peerId, out var steamId) && steamId.IsValid())
                    FlushLanTcpCutoverHoldQueue(peerId, steamId);
                else
                {
                    _lanTcpCutoverPendingTs.Remove(peerId);
                    _lanTcpCutoverHoldQueue.Remove(peerId);
                }
            }
        }

        private void FlushLanTcpCutoverHoldQueue(byte peerId, CSteamID steamId)
        {
            _lanTcpCutoverPendingTs.Remove(peerId);
            if (_lanTcpCutoverHoldQueue.TryGetValue(peerId, out var held) && held.Count > 0)
            {
                for (int i = 0; i < held.Count; i++)
                {
                    var item = held[i];
                    if (_lanTcp != null && _lanTcp.TrySendPacket(peerId, SendChannel.ReliableCommand, item.Type, item.Payload))
                        continue;
                    if (_direct != null && _direct.TrySendPacket(peerId, SendChannel.ReliableCommand, item.Type, item.Payload))
                        continue;
                    if (steamId.IsValid())
                        SendToSteamUserPayload(steamId, SendChannel.ReliableCommand, item.Type, item.Payload);
                }
                held.Clear();
            }
        }

        private void InitializeDirectFastPath(bool isHost)
        {
            DisposeDirectOnly();
            try
            {
                _direct = new DirectFastPathManager(isHost);
                _direct.SetLocalPlayerId(LocalPlayerId);
                _direct.ShouldHoldCutoverForHigherPriorityPath = peerId =>
                    _lanTcp != null && _lanTcp.ShouldHoldDirectCutover(peerId);
                _direct.ShouldAvoidVirtualLanForPrimary = peerId =>
                    _lanTcp != null
                    && ((_lanTcp.TryGetPeerActiveKind(peerId, out var k) && k == DirectCandidateKind.VirtualLan)
                        || _lanTcp.IsPeerVirtualLanDegradedOrBroken(peerId));
                _direct.LocalCandidatesUpdated = (cands, token) =>
                    _mainThreadActions.Enqueue(() => BroadcastDirectCandidatesToAll(cands, token));
                _direct.PeerDirectCutoverNeeded = (peerId, _) =>
                    _mainThreadActions.Enqueue(() => SendCutoverBarrierToPeer(peerId));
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
                            _peerRecentFallbackUntilTs[peerId] = Stopwatch.GetTimestamp() + (long)(30.0 * Stopwatch.Frequency);
                            SendFallbackBatchViaSteam(peerId, msgs);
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
                ModLogger.Warn($"[SteamP2PTransport] DirectFastPath init skipped (Steam P2P fallback active): {ex.Message}");
                _direct = null;
            }
        }

        private void SubtractFallbackBulkPendingBytes(byte peerId, long bytes)
        {
            if (bytes <= 0) return;
            _pendingFallbackBulkBytes.AddOrUpdate(peerId, 0L, (_, cur) => cur > bytes ? cur - bytes : 0L);
        }

        private void DisposeDirectOnly()
        {
            _cutoverPendingTs.Clear();
            _cutoverHoldQueue.Clear();
            _pendingFallbackBulkBytes.Clear();
            _nextDirectRetryTs = 0;
            _nextLobbyStunKeepaliveTs = 0;
            while (_mainThreadActions.TryDequeue(out _)) { }
            try { _direct?.Dispose(); } catch { }
            _direct = null;
        }

        private byte ResolvePlayerIdBySteamId(CSteamID remoteSteamId)
        {
            foreach (var kv in _playerToSteamId)
            {
                if (kv.Value == remoteSteamId) return kv.Key;
            }
            return 0;
        }

        private byte AllocateLowestFreePlayerId()
        {
            int limit = Math.Min(255, Math.Max(2, _maxPlayers));
            for (int candidate = 2; candidate <= limit; candidate++)
            {
                byte id = (byte)candidate;
                if (_playerToSteamId.ContainsKey(id)) continue;
                bool inPeers = false;
                for (int i = 0; i < _peers.Count; i++)
                {
                    if (_peers[i].PlayerId == id) { inPeers = true; break; }
                }
                if (!inPeers) return id;
            }
            return 0;
        }

        private void PruneStaleLobbyMembers()
        {
            if (!_currentLobbyId.IsValid()) return;
            try
            {
                int memberCount = SteamMatchmaking.GetNumLobbyMembers(_currentLobbyId);
                var activeMembers = new HashSet<ulong>();
                for (int i = 0; i < memberCount; i++)
                {
                    var m = SteamMatchmaking.GetLobbyMemberByIndex(_currentLobbyId, i);
                    if (m.IsValid()) activeMembers.Add(m.m_SteamID);
                }

                var staleIds = new List<byte>();
                foreach (var kv in _playerToSteamId)
                {
                    if (kv.Key != LocalPlayerId && kv.Value.IsValid() && !activeMembers.Contains(kv.Value.m_SteamID))
                        staleIds.Add(kv.Key);
                }
                for (int i = 0; i < staleIds.Count; i++)
                {
                    byte pid = staleIds[i];
                    if (_playerToSteamId.TryGetValue(pid, out var staleSid))
                        ClearReliableQueue(staleSid.m_SteamID);
                    _playerToSteamId.Remove(pid);
                    _peers.RemoveAll(p => p.PlayerId == pid);
                    _lanTcpCutoverPendingTs.Remove(pid);
                    _lanTcpCutoverHoldQueue.Remove(pid);
                    _cutoverPendingTs.Remove(pid);
                    _cutoverHoldQueue.Remove(pid);
                    _peerLanTcpBw.Remove(pid);
                    _peerSteamBw.Remove(pid);
                    _pinnedSnapshotRouteMode.Remove(pid);
                    _peerTransportInstanceIds.Remove(pid);
                    _peerLanFirstRetryTs.Remove(pid);
                    _peerDirectFirstRetryTs.Remove(pid);
                    _lanTcp?.RemovePeer(pid);
                    _direct?.RemovePeer(pid);
                    ModLogger.Info($"[SteamP2PTransport] Pruned stale lobby slot PlayerId={pid} before assigning new joiner.");
                    OnPeerDisconnected?.Invoke(pid);
                }
            }
            catch { }
        }

        private long _nextDirectRetryTs;
        private long _nextLobbyStunKeepaliveTs;

        private void PumpDirectFastPathRetry()
        {
            if (_direct == null || !IsActive) return;
            long nowTs = Stopwatch.GetTimestamp();
            double swToMs = 1000.0 / Stopwatch.Frequency;

            bool hasRemotePeers = _playerToSteamId.Count > 1;
            if (!hasRemotePeers)
            {
                // Keep CGNAT STUN UDP binding warm while waiting alone in Lobby.
                if (_nextLobbyStunKeepaliveTs == 0 || (nowTs - _nextLobbyStunKeepaliveTs) * swToMs >= 20000.0)
                {
                    _nextLobbyStunKeepaliveTs = nowTs;
                    _direct.RefreshExternalCandidatesAsync();
                }
                return;
            }

            if (_direct.HasUnverifiedPeers())
            {
                long firstDirectTs = 0;
                foreach (var kv in _playerToSteamId)
                {
                    if (kv.Key != LocalPlayerId && kv.Value.IsValid() && !_direct.IsPeerDirectActive(kv.Key) && !_direct.IsPeerCircuitBroken(kv.Key))
                    {
                        if (!_peerDirectFirstRetryTs.TryGetValue(kv.Key, out firstDirectTs))
                        {
                            firstDirectTs = nowTs;
                            _peerDirectFirstRetryTs[kv.Key] = nowTs;
                        }
                        break;
                    }
                }
                double directRetryAgeMs = firstDirectTs > 0 ? (nowTs - firstDirectTs) * swToMs : 0.0;
                double directRetryIntervalMs = directRetryAgeMs < 15000.0 ? 3000.0 : 15000.0;
                if (_nextDirectRetryTs == 0 || (nowTs - _nextDirectRetryTs) * swToMs >= directRetryIntervalMs)
                {
                    _nextDirectRetryTs = nowTs;
                    _direct.RefreshExternalCandidatesAsync();
                    var cands = _direct.GetLocalCandidatesSnapshot();
                    if (cands != null && cands.Count > 0)
                    {
                        foreach (var kv in _playerToSteamId)
                        {
                            if (kv.Key != LocalPlayerId && kv.Value.IsValid() && !_direct.IsPeerDirectActive(kv.Key) && !_direct.IsPeerCircuitBroken(kv.Key))
                                SendDirectCandidatesPayload(kv.Value, cands, _direct.SessionToken);
                        }
                    }
                }
            }
        }

        private void SendDirectCandidatesToPeer(byte targetPlayerId)
        {
            if (_direct == null || targetPlayerId == 0 || targetPlayerId == LocalPlayerId) return;
            if (!_playerToSteamId.TryGetValue(targetPlayerId, out var steamId) || !steamId.IsValid()) return;
            var cands = _direct.GetLocalCandidatesSnapshot();
            SendDirectCandidatesPayload(steamId, cands, _direct.SessionToken);
        }

        private void BroadcastDirectCandidatesToAll(IReadOnlyList<DirectEndpointCandidate> cands, ulong token)
        {
            if (!IsActive || _direct == null || cands == null) return;
            if (IsHost)
            {
                foreach (var kv in _playerToSteamId)
                {
                    if (kv.Key != LocalPlayerId && kv.Value.IsValid())
                        SendDirectCandidatesPayload(kv.Value, cands, token);
                }
            }
            else if (LocalPlayerId != 0 && _hostSteamId.IsValid())
            {
                SendDirectCandidatesPayload(_hostSteamId, cands, token);
            }
        }

        private void SendDirectCandidatesPayload(CSteamID targetSteamId, IReadOnlyList<DirectEndpointCandidate> cands, ulong token)
        {
            if (cands == null || cands.Count == 0) return;
            SendToSteamUser(targetSteamId, SendChannel.ReliableCommand, PacketType.DirectEndpointExchange, w =>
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

        private void HandleDirectEndpointExchange(byte senderId, BinaryReader reader)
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

        private void SendCutoverBarrierToPeer(byte peerId)
        {
            if (!IsActive || _direct == null || peerId == 0 || peerId == LocalPlayerId) return;
            if (_cutoverPendingTs.ContainsKey(peerId) || _direct.IsPeerDirectActive(peerId)) return;
            if (!_playerToSteamId.TryGetValue(peerId, out var steamId) || !steamId.IsValid()) return;

            _cutoverPendingTs[peerId] = Stopwatch.GetTimestamp();
            if (!_cutoverHoldQueue.ContainsKey(peerId))
                _cutoverHoldQueue[peerId] = new List<HeldCommand>();

            _direct.GetTxNextSeqs(peerId, out uint cmdNextSeq, out uint bulkNextSeq);
            SendToSteamUser(steamId, SendChannel.ReliableCommand, PacketType.DirectCutoverSync, w =>
            {
                w.Write((byte)0);
                w.Write(cmdNextSeq);
                w.Write(bulkNextSeq);
            });
        }

        private void HandleDirectCutoverSync(byte senderId, BinaryReader reader)
        {
            if (senderId == 0) return;
            byte phase = reader.ReadByte();
            if (reader.BaseStream.Position + 8 <= reader.BaseStream.Length)
            {
                uint remoteCmdNextSeq = reader.ReadUInt32();
                uint remoteBulkNextSeq = reader.ReadUInt32();
                _direct?.SyncRxExpectedSeq(senderId, remoteCmdNextSeq, remoteBulkNextSeq);
            }

            if (phase == 0)
            {
                if (_playerToSteamId.TryGetValue(senderId, out var steamId) && steamId.IsValid())
                {
                    uint cmdNextSeq = 1;
                    uint bulkNextSeq = 1;
                    _direct?.GetTxNextSeqs(senderId, out cmdNextSeq, out bulkNextSeq);
                    SendToSteamUser(steamId, SendChannel.ReliableCommand, PacketType.DirectCutoverSync, w =>
                    {
                        w.Write((byte)1);
                        w.Write(cmdNextSeq);
                        w.Write(bulkNextSeq);
                    });
                }
                return;
            }

            // Phase 1: Remote peer ACKed our barrier; all earlier Steam ReliableCommand packets have arrived.
            _cutoverPendingTs.Remove(senderId);
            _direct?.EnableDirectTxAfterBarrier(senderId, true);

            if (_cutoverHoldQueue.TryGetValue(senderId, out var held) && held.Count > 0)
            {
                _playerToSteamId.TryGetValue(senderId, out var steamId);
                for (int i = 0; i < held.Count; i++)
                {
                    var item = held[i];
                    if (_direct == null || !_direct.TrySendPacket(senderId, SendChannel.ReliableCommand, item.Type, item.Payload))
                    {
                        if (steamId.IsValid())
                            SendToSteamUserPayload(steamId, SendChannel.ReliableCommand, item.Type, item.Payload);
                    }
                }
                held.Clear();
            }
        }

        private void CheckExpiredCutoverBarriers()
        {
            if (_cutoverPendingTs.Count == 0) return;
            long now = Stopwatch.GetTimestamp();
            List<byte> expired = null;
            foreach (var kv in _cutoverPendingTs)
            {
                double waitMs = (now - kv.Value) * 1000.0 / Stopwatch.Frequency;
                if (waitMs >= DirectCutoverHoldTimeoutMs)
                {
                    if (expired == null) expired = new List<byte>();
                    expired.Add(kv.Key);
                }
            }
            if (expired == null) return;
            for (int i = 0; i < expired.Count; i++)
            {
                byte peerId = expired[i];
                if (_playerToSteamId.TryGetValue(peerId, out var steamId) && steamId.IsValid())
                    FlushCutoverHoldQueueOverSteam(peerId, steamId);
                else
                {
                    _cutoverPendingTs.Remove(peerId);
                    _cutoverHoldQueue.Remove(peerId);
                }
            }
        }

        private void FlushCutoverHoldQueueOverSteam(byte peerId, CSteamID steamId)
        {
            _cutoverPendingTs.Remove(peerId);
            if (_cutoverHoldQueue.TryGetValue(peerId, out var held) && held.Count > 0)
            {
                for (int i = 0; i < held.Count; i++)
                    SendToSteamUserPayload(steamId, SendChannel.ReliableCommand, held[i].Type, held[i].Payload);
                held.Clear();
            }
        }

        private void SendFallbackBatchViaSteam(byte peerId, List<DirectFastPathManager.FallbackMessage> msgs)
        {
            if (!IsActive || msgs == null || msgs.Count == 0) return;
            if (!_playerToSteamId.TryGetValue(peerId, out var steamId) || !steamId.IsValid()) return;

            var cmdMsgs = new List<DirectFastPathManager.FallbackMessage>();
            var bulkMsgs = new List<DirectFastPathManager.FallbackMessage>();
            for (int i = 0; i < msgs.Count; i++)
            {
                if (msgs[i].Channel == SendChannel.ReliableCommand) cmdMsgs.Add(msgs[i]);
                else bulkMsgs.Add(msgs[i]);
            }

            if (cmdMsgs.Count > 0)
                SendFallbackSlice(peerId, steamId, SendChannel.ReliableCommand, cmdMsgs);
            if (bulkMsgs.Count > 0)
                SendFallbackSlice(peerId, steamId, SendChannel.ReliableOrdered, bulkMsgs);
        }

        // Keep each Steam fallback frame <= 48 KB (~1 SnapshotChunk) so burst fallbacks do not overflow Steam's per-packet/queue limits.
        private const int MaxSteamFallbackBatchPayloadBytes = 48 * 1024;

        private void SendFallbackSlice(byte peerId, CSteamID steamId, SendChannel steamChannel, List<DirectFastPathManager.FallbackMessage> msgs)
        {
            uint cmdNextSeq = 1;
            uint bulkNextSeq = 1;
            _direct?.GetTxNextSeqs(peerId, out cmdNextSeq, out bulkNextSeq);
            // When only secondary Bulk fell back while CmdTx remains active on DirectFastPath, pass 0 for cmdSyncSeq
            // so the receiver does not skip active in-flight CmdTx chunks.
            if (steamChannel == SendChannel.ReliableOrdered && _direct != null && _direct.IsPeerDirectActive(peerId))
                cmdNextSeq = 0;

            int idx = 0;
            while (idx < msgs.Count)
            {
                int batchStart = idx;
                int batchBytes = 0;
                while (idx < msgs.Count)
                {
                    int entryBytes = 10 + (msgs[idx].Payload?.Length ?? 0);
                    if (idx > batchStart && batchBytes + entryBytes > MaxSteamFallbackBatchPayloadBytes)
                        break;
                    batchBytes += entryBytes;
                    idx++;
                }

                int batchCount = idx - batchStart;
                SendToSteamUser(steamId, steamChannel, PacketType.DirectFallbackBatch, w =>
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

        private void HandleDirectFallbackBatch(byte senderId, BinaryReader reader)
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
                        _mpCmd.ReceiveEnvelope(senderId, pathTag: 2, innerReader, OnPacketReceived);
                    else
                        OnPacketReceived?.Invoke(senderId, innerType, innerReader);
                }
            }
        }

        public void Dispose()
        {
            _disposed = true;
            IsActive = false;
            DisposeCallbacks();
            DisposeLanTcpOnly();
            DisposeDirectOnly();
            if (_currentLobbyId.IsValid())
            {
                try { SteamMatchmaking.LeaveLobby(_currentLobbyId); } catch { }
                _currentLobbyId = CSteamID.Nil;
            }
            _expectedLobbyId = CSteamID.Nil;
            _peers.Clear();
            _playerToSteamId.Clear();
            _peerLanTcpBw.Clear();
            _peerSteamBw.Clear();
            _pinnedSnapshotRouteMode.Clear();
            _peerSupportsMultipath.Clear();
            _peerRecentFallbackUntilTs.Clear();
            _peerVlanRttBloatStreaks.Clear();
            _peerTransportInstanceIds.Clear();
            _peerLanFirstRetryTs.Clear();
            _peerDirectFirstRetryTs.Clear();
            _mpCmd.ClearAll();
            ClearAllReliableQueues();
        }
    }
}
