using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using Steamworks;
using TABCoopMod.Core;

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
        private const int SteamReliableBackpressureBytes = 256 * 1024;
        private const int SteamReliablePumpBudgetBytes = 256 * 1024;
        private const int SteamReliableQueueHardLimitBytes = 384 * 1024;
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
        private int _maxPlayers = CoopLimits.MaxPlayers;

        private DirectFastPathManager _direct;
        private readonly ConcurrentQueue<Action> _mainThreadActions = new ConcurrentQueue<Action>();
        private readonly Dictionary<byte, long> _cutoverPendingTs = new Dictionary<byte, long>();
        private readonly Dictionary<byte, List<HeldCommand>> _cutoverHoldQueue = new Dictionary<byte, List<HeldCommand>>();
        private readonly Dictionary<ulong, Queue<PendingReliableFrame>> _reliableSendQueues = new Dictionary<ulong, Queue<PendingReliableFrame>>();
        private readonly Dictionary<ulong, long> _lastSendFailWarnTs = new Dictionary<ulong, long>();
        private readonly Dictionary<byte, SteamPeerBwState> _peerSteamBw = new Dictionary<byte, SteamPeerBwState>();
        private readonly Dictionary<byte, bool> _pinnedSnapshotBypassDirect = new Dictionary<byte, bool>();

        public bool IsActive { get; private set; }
        public bool IsHost { get; private set; }
        public byte LocalPlayerId { get; private set; } = 1;
        public CSteamID CurrentLobbyId => _currentLobbyId;
        public string LobbyError { get; private set; }
        public string LobbyErrorDetail { get; private set; }
        public IReadOnlyList<PeerInfo> ConnectedPeers => _peers;

        public string ActivePathSummary
        {
            get
            {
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

        public bool IsDirectConnected => _direct != null && _direct.TryGetActiveSummary(out _, out _, out bool isDirect) && isDirect;

        public double ActiveDirectRttMs => _direct != null && _direct.TryGetActiveSummary(out _, out double rtt, out bool isDirect) && isDirect ? rtt : -1.0;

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

        private void ResolvePeerSnapshotRoute(byte peerPlayerId, out bool preferSteamOverDirect, out string bulkSummary, out uint bulkKbps)
        {
            preferSteamOverDirect = false;
            string steamLabel = GetSteamPeerPathLabel(peerPlayerId, out _);
            uint steamKbps = _peerSteamBw.TryGetValue(peerPlayerId, out var sbw) ? sbw.MeasuredBulkKbps : 0;

            if (_direct != null && _direct.TryGetPeerBulkRouteInfo(peerPlayerId, out string directBulkSummary, out uint directBulkKbps, out bool directActive) && directActive)
            {
                if (steamKbps > 0 && directBulkKbps > 0 && steamKbps > (uint)(directBulkKbps * 1.25))
                {
                    preferSteamOverDirect = true;
                    bulkSummary = steamLabel;
                    bulkKbps = steamKbps;
                    return;
                }
                preferSteamOverDirect = false;
                bulkSummary = directBulkSummary;
                bulkKbps = directBulkKbps;
                return;
            }

            preferSteamOverDirect = true;
            bulkSummary = steamLabel;
            bulkKbps = steamKbps;
        }

        public bool TryGetPeerOutboundBulkPendingBytes(byte peerPlayerId, out long pendingBytes)
        {
            pendingBytes = 0;
            if (!IsActive || peerPlayerId == LocalPlayerId) return false;

            bool found = false;
            if (_direct != null && _direct.TryGetPeerBulkPendingBytes(peerPlayerId, out long directPending))
            {
                pendingBytes += Math.Max(0L, directPending);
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
                if (_reliableSendQueues.TryGetValue(steamId.m_SteamID, out var q) && q != null && q.Count > 0)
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
                        // Ignore tiny (< 2 KB) control/keepalive frames lingering in Steam's socket buffer once
                        // ReliableOrdered snapshot frames have drained so Host progress UI never hangs at 99%.
                        if (queuedOrderedFramesBytes > 0 || st.m_nBytesQueuedForSend >= 2048)
                            pendingBytes += st.m_nBytesQueuedForSend;
                    }
                }
                catch { }
            }

            return found;
        }

        public string GetDebugStatsLine()
        {
            string directStats = _direct != null ? _direct.GetDebugStatsLine() : "DirectUDP(off)";
            string steamStats = GetP2PDebugStats();
            return $"{directStats} | {steamStats}";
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

        public void StartHost(int maxPlayers = CoopLimits.MaxPlayers)
        {
            if (_disposed) return;
            if (!SteamAPI.IsSteamRunning())
                throw new InvalidOperationException("未检测到运行中的 Steam 客户端，请从 Steam 启动游戏后重试。");
            if (!SteamUser.BLoggedOn())
                throw new InvalidOperationException("Steam 当前未在线登录（可能处于离线模式或与 Steam 服务器断开连接），无法创建 Steam 大厅。");

            EnsureCallbacksRegistered();
            IsHost = true;
            LocalPlayerId = 1;
            _maxPlayers = Math.Max(2, maxPlayers);
            _expectedLobbyId = CSteamID.Nil;
            _currentLobbyId = CSteamID.Nil;
            LobbyError = null;
            LobbyErrorDetail = null;
            _lobbyCreateTimedOut = false;
            _peers.Clear();
            _playerToSteamId.Clear();
            _peerSteamBw.Clear();
            _pinnedSnapshotBypassDirect.Clear();
            ClearAllReliableQueues();

            var mySteamId = SteamUser.GetSteamID();
            string myName = SteamFriends.GetPersonaName() ?? "Host";
            _hostSteamId = mySteamId;
            _playerToSteamId[1] = mySteamId;
            _peers.Add(new PeerInfo { PlayerId = 1, PlayerName = myName, SteamId64 = mySteamId.m_SteamID, IsReady = true });

            SteamNetworking.AllowP2PPacketRelay(true);
            SteamAPICall_t createCall = SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, maxPlayers);
            if (createCall == SteamAPICall_t.Invalid)
                throw new InvalidOperationException("SteamMatchmaking.CreateLobby 返回无效句柄，请确认 Steam 客户端已正常登录。");

            _crLobbyCreated.Set(createCall);
            _lobbyCreateStartTs = Stopwatch.GetTimestamp();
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
            _peers.Clear();
            _playerToSteamId.Clear();
            _peerSteamBw.Clear();
            _pinnedSnapshotBypassDirect.Clear();
            ClearAllReliableQueues();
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
            SteamMatchmaking.SetLobbyData(_currentLobbyId, "tab_coop_host", SteamUser.GetSteamID().m_SteamID.ToString());
            SteamMatchmaking.SetLobbyData(_currentLobbyId, "tab_coop_ver", ModInfo.Version);
            ModLogger.Info($"[SteamP2PTransport] Steam Lobby created! LobbyID={_currentLobbyId.m_SteamID} (ver={ModInfo.Version})");
            OnLobbyReady?.Invoke();
        }

        private static void FormatLobbyCreateError(EResult result, bool ioFailure, out string shortErr, out string detailErr)
        {
            if (ioFailure)
            {
                shortErr = "创建大厅失败 (Steam IPC/IO 通信异常)";
                detailErr = "与 Steam 客户端通信发生 I/O 异常（bIOFailure）。\n\n请确认 Steam 客户端正常运行且已在线登录，然后解散房间重试。";
                return;
            }

            switch (result)
            {
                case EResult.k_EResultAccessDenied:
                    shortErr = "创建大厅被 Steam 拒绝 (k_EResultAccessDenied)";
                    detailErr =
                        "Steam 后端拒绝了创建大厅请求（错误码：k_EResultAccessDenied）。\n\n" +
                        "常见原因排查：\n" +
                        "1. 当前登录的 Steam 账号未直接购买《亿万僵尸》（如通过家庭共享、借号或绕过方式启动）；\n" +
                        "2. 当前为 Steam 受限账号（商店消费未满 5 美元），被限制创建联机大厅；\n" +
                        "3. 开启了 Steam 家庭监护未解锁，或账号授权/客户端状态异常。\n\n" +
                        "建议：使用已购买本游戏且非受限的 Steam 账号从 Steam 启动重试，或改由好友建房后发送邀请。";
                    break;
                case EResult.k_EResultNoConnection:
                    shortErr = "无法连接到 Steam 服务器 (k_EResultNoConnection)";
                    detailErr = "当前无法连接 Steam 匹配服务器，请检查网络连接、代理/加速器设置或确认 Steam 未处于离线模式。";
                    break;
                case EResult.k_EResultTimeout:
                    shortErr = "创建 Steam 大厅超时 (k_EResultTimeout)";
                    detailErr = "Steam 匹配服务器响应超时，请检查网络状况后解散房间重试。";
                    break;
                case EResult.k_EResultLimitExceeded:
                    shortErr = "创建大厅过于频繁 (k_EResultLimitExceeded)";
                    detailErr = "创建大厅请求过于频繁或超出 Steam 限制，请稍等片刻后重试。";
                    break;
                default:
                    shortErr = $"创建 Steam 大厅失败 ({result})";
                    detailErr = $"Steam 返回错误：{result}（错误码 {(int)result}）。\n\n请检查 Steam 在线状态与网络后解散房间重试，详情见游戏目录下的 TABCoopMod.log。";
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
                string shortErr = $"加入 Steam 大厅失败 ({enterResp})";
                string detailErr = $"无法加入目标 Steam 大厅（错误码：{enterResp}）。\n\n可能原因：房主已关闭房间、大厅已满或网络连接异常。";
                LobbyError = shortErr;
                LobbyErrorDetail = detailErr;
                ModLogger.Error($"[SteamP2PTransport] JoinLobby failed for {param.m_ulSteamIDLobby}: {enterResp}");
                OnLobbyError?.Invoke(shortErr, detailErr);
                return;
            }

            _currentLobbyId = new CSteamID(param.m_ulSteamIDLobby);
            var ownerId = SteamMatchmaking.GetLobbyOwner(_currentLobbyId);
            if (!ownerId.IsValid()) return;
            _hostSteamId = ownerId;
            _playerToSteamId[1] = ownerId;
            string lobbyVer = SteamMatchmaking.GetLobbyData(_currentLobbyId, "tab_coop_ver");
            ModLogger.Info($"[SteamP2PTransport] Entered Lobby {_currentLobbyId.m_SteamID}, Host SteamID={ownerId.m_SteamID} (lobbyVer={(string.IsNullOrEmpty(lobbyVer) ? "unknown" : lobbyVer)}). Sending Handshake...");
            if (!string.IsNullOrEmpty(lobbyVer) && !string.Equals(lobbyVer, ModInfo.Version, StringComparison.Ordinal))
            {
                string hostName = SteamFriends.GetFriendPersonaName(ownerId);
                if (string.IsNullOrEmpty(hostName)) hostName = "Host";
                ModLogger.Warn($"[SteamP2PTransport] Version mismatch detected from lobby metadata! Local={ModInfo.Version}, Host({hostName})={lobbyVer}");
                OnVersionMismatch?.Invoke(hostName, ModInfo.Version, lobbyVer);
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
                _playerToSteamId.Remove(disconnectedPlayerId);
                _peers.RemoveAll(p => p.PlayerId == disconnectedPlayerId || (leftSteamId.IsValid() && p.SteamId64 == leftSteamId.m_SteamID));
                _cutoverPendingTs.Remove(disconnectedPlayerId);
                _cutoverHoldQueue.Remove(disconnectedPlayerId);
                _peerSteamBw.Remove(disconnectedPlayerId);
                _pinnedSnapshotBypassDirect.Remove(disconnectedPlayerId);
                _direct?.RemovePeer(disconnectedPlayerId);
                ClearReliableQueue(leftSteamId.m_SteamID);
                ModLogger.Info($"[SteamP2PTransport] Steam lobby member left: SteamID={leftSteamId.m_SteamID} -> PlayerId={disconnectedPlayerId}");
                OnPeerDisconnected?.Invoke(disconnectedPlayerId);
            }
        }

        private void SendHandshakeToHost()
        {
            if (_disposed || !IsActive || !_hostSteamId.IsValid()) return;
            SendToSteamUser(_hostSteamId, SendChannel.ReliableCommand, PacketType.HandshakeRequest, w =>
            {
                w.Write(SteamFriends.GetPersonaName() ?? "Client");
                w.Write(ModInfo.Version);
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
                    byte deadId = kv.Key;
                    _playerToSteamId.Remove(deadId);
                    _peers.RemoveAll(p => p.PlayerId == deadId || (param.m_steamIDRemote.IsValid() && p.SteamId64 == param.m_steamIDRemote.m_SteamID));
                    _cutoverPendingTs.Remove(deadId);
                    _cutoverHoldQueue.Remove(deadId);
                    _peerSteamBw.Remove(deadId);
                    _pinnedSnapshotBypassDirect.Remove(deadId);
                    _direct?.RemovePeer(deadId);
                    ClearReliableQueue(param.m_steamIDRemote.m_SteamID);
                    OnPeerDisconnected?.Invoke(deadId);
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
                // stall recovery; bypass Direct UDP so retransmitted chunks are guaranteed to arrive over Steam.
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
                type == PacketType.DirectEndpointExchange ||
                type == PacketType.DirectCutoverSync ||
                type == PacketType.DirectFallbackBatch ||
                type == PacketType.BandwidthProbeChunk ||
                type == PacketType.BandwidthProbeAck;

            bool isSnapshotBulk = type == PacketType.SnapshotBegin || type == PacketType.SnapshotChunk;
            bool bypassDirectForBulk = forceSteamForSnapshot && isSnapshotBulk;
            if (isSnapshotBulk && !isSignaling && !forceSteamForSnapshot)
            {
                // Pin route selection at SnapshotBegin so SnapshotBegin and all SnapshotChunks of a single
                // broadcast stay on the same transport path even if background probes update mid-loop.
                if (type == PacketType.SnapshotBegin || !_pinnedSnapshotBypassDirect.TryGetValue(targetPlayerId, out bypassDirectForBulk))
                {
                    ResolvePeerSnapshotRoute(targetPlayerId, out bypassDirectForBulk, out string chosenBulk, out uint chosenKbps);
                    _pinnedSnapshotBypassDirect[targetPlayerId] = bypassDirectForBulk;
                    if (type == PacketType.SnapshotBegin)
                    {
                        string cmdPath = (_direct != null && _direct.TryGetPeerSummary(targetPlayerId, out string ds, out _, out bool da) && da)
                            ? ds
                            : GetSteamPeerPathLabel(targetPlayerId, out _);
                        ModLogger.Info($"[SteamP2PTransport] Snapshot route for P{targetPlayerId}: BulkPath=\"{chosenBulk}\" ({chosenKbps:N0} KB/s) | MatchCmdPath=\"{cmdPath}\"");
                    }
                }
            }

            if (!isSignaling && !bypassDirectForBulk && _direct != null && _direct.TrySendPacket(targetPlayerId, channel, type, payload))
                return;

            if (!isSignaling && channel == SendChannel.ReliableCommand && _cutoverPendingTs.TryGetValue(targetPlayerId, out long sentTs))
            {
                double waitMs = (Stopwatch.GetTimestamp() - sentTs) * 1000.0 / Stopwatch.Frequency;
                if (waitMs < 1500.0)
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

            if (HasQueuedReliableFrames(targetSteamId.m_SteamID) || ShouldBackpressureSteamSend(targetSteamId, frame.Length))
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
                    int queuedCount = _reliableSendQueues.TryGetValue(key, out var q) ? q.Count : 0;
                    ModLogger.Warn($"[SteamP2PTransport] SendP2PPacket deferred to retry queue: target={targetSteamId}, type={type}, ch={channel}, bytes={frame.Length}, q={queuedCount}");
                }
            }
            return ok;
        }

        private static bool ShouldBackpressureSteamSend(CSteamID targetSteamId, int nextFrameBytes)
        {
            try
            {
                if (SteamNetworking.GetP2PSessionState(targetSteamId, out P2PSessionState_t st))
                {
                    if (st.m_nBytesQueuedForSend >= SteamReliableQueueHardLimitBytes)
                        return true;
                    if (nextFrameBytes > 4096 && st.m_nBytesQueuedForSend >= SteamReliableBackpressureBytes)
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

        private bool HasQueuedReliableFrames(ulong steamId64)
        {
            return _reliableSendQueues.TryGetValue(steamId64, out var q) && q.Count > 0;
        }

        private void EnqueueReliableFrame(CSteamID targetSteamId, SendChannel channel, PacketType type, byte[] frame)
        {
            if (!_reliableSendQueues.TryGetValue(targetSteamId.m_SteamID, out var q))
            {
                q = new Queue<PendingReliableFrame>(32);
                _reliableSendQueues[targetSteamId.m_SteamID] = q;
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
            _reliableSendQueues.Remove(steamId64);
            _lastSendFailWarnTs.Remove(steamId64);
        }

        private void ClearAllReliableQueues()
        {
            _reliableSendQueues.Clear();
            _lastSendFailWarnTs.Clear();
        }

        private void PumpReliableSendQueues()
        {
            if (_disposed || !IsActive || _reliableSendQueues.Count == 0) return;

            List<ulong> completedKeys = null;
            foreach (var kv in _reliableSendQueues)
            {
                var q = kv.Value;
                if (q == null || q.Count == 0)
                {
                    if (completedKeys == null) completedKeys = new List<ulong>(2);
                    completedKeys.Add(kv.Key);
                    continue;
                }

                CSteamID target = q.Peek().TargetSteamId;
                TryWarmSteamP2PSession(target);

                int budget = SteamReliablePumpBudgetBytes;
                while (q.Count > 0 && budget > 0)
                {
                    var head = q.Peek();
                    if (ShouldBackpressureSteamSend(head.TargetSteamId, head.Frame.Length))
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
                    _reliableSendQueues.Remove(completedKeys[i]);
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
                        LobbyError = "创建 Steam 大厅超时 (15s 无响应)";
                        LobbyErrorDetail =
                            "超过 15 秒未收到 Steam 大厅创建回执。\n\n" +
                            "请检查 Steam 客户端是否在线、网络或加速器是否拦截了 Steam 联机服务，或尝试解散房间后重试。";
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
                CheckExpiredCutoverBarriers();
                PumpDirectFastPathRetry();
                PumpSteamBandwidthProbes();

                if (_direct != null)
                {
                    while (_direct.TryDequeueIncoming(out var directPkt))
                    {
                        using (var ms = new MemoryStream(directPkt.Payload, false))
                        using (var reader = new BinaryReader(ms))
                        {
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

        private void HandleSteamPacket(CSteamID remoteSteamId, byte senderId, PacketType pktType, BinaryReader reader)
        {
            if (IsHost && pktType == PacketType.HandshakeRequest)
            {
                string clientName = reader.ReadString();
                string ver = reader.ReadString();
                bool versionMatched = string.Equals(ver, ModInfo.Version, StringComparison.Ordinal);
                if (!versionMatched)
                    ModLogger.Warn($"[SteamP2PTransport] Version mismatch! Host={ModInfo.Version}, Client({clientName})={ver}");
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
                _playerToSteamId[assignedId] = remoteSteamId;
                if (!_peerSteamBw.TryGetValue(assignedId, out var bwSt))
                {
                    bwSt = new SteamPeerBwState { ConnectedTs = Stopwatch.GetTimestamp() };
                    _peerSteamBw[assignedId] = bwSt;
                }
                else if (!isDuplicate)
                {
                    bwSt.ConnectedTs = Stopwatch.GetTimestamp();
                    bwSt.MeasuredBulkKbps = 0;
                    bwSt.WarmupDone = false;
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

                SendToSteamUser(remoteSteamId, SendChannel.ReliableCommand, PacketType.HandshakeAccept, w =>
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
                    w.Write(ModInfo.Version);
                    w.Write((byte)_peers.Count);
                    foreach (var p in _peers)
                        w.Write(p.EffectiveFactionSlot);
                });

                if (isDuplicate)
                    ModLogger.Info($"[SteamP2PTransport] Deduplicated repeat Handshake from {clientName} ({remoteSteamId.m_SteamID}) -> keeping PlayerId={assignedId}");
                else
                    ModLogger.Info($"[SteamP2PTransport] Accepted Steam peer {clientName} ({remoteSteamId.m_SteamID}) -> PlayerId={assignedId}");

                _direct?.SetLocalPlayerId(LocalPlayerId);
                _direct?.RefreshExternalCandidatesAsync();
                SendDirectCandidatesToPeer(assignedId);
                OnPeerConnected?.Invoke(peer);
                if (!versionMatched)
                    OnVersionMismatch?.Invoke(clientName, ModInfo.Version, ver);
                return;
            }

            if (!IsHost && pktType == PacketType.HandshakeAccept)
            {
                LocalPlayerId = reader.ReadByte();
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
                    hostVer = "<=0.1.1 (未知旧版本)";
                if (reader.BaseStream.Position < reader.BaseStream.Length)
                {
                    byte slotCount = reader.ReadByte();
                    for (int i = 0; i < slotCount && reader.BaseStream.Position < reader.BaseStream.Length; i++)
                    {
                        byte slot = reader.ReadByte();
                        if (i < acceptedPeers.Count && slot >= 1 && slot <= CoopLimits.MaxPlayers)
                            acceptedPeers[i].FactionSlot = slot;
                    }
                }

                _direct?.SetLocalPlayerId(LocalPlayerId);
                _direct?.RefreshExternalCandidatesAsync();
                SendDirectCandidatesToPeer(1);
                ModLogger.Info($"[SteamP2PTransport] Joined Host Lobby! Assigned LocalPlayerId={LocalPlayerId}, HostVer={hostVer}");
                OnPeerConnected?.Invoke(_peers.Find(p => p.PlayerId == LocalPlayerId));
                if (!string.Equals(hostVer, ModInfo.Version, StringComparison.Ordinal))
                {
                    string hostName = _peers.Find(p => p.PlayerId == 1)?.PlayerName ?? "Host";
                    ModLogger.Warn($"[SteamP2PTransport] Version mismatch! Client={ModInfo.Version}, Host({hostName})={hostVer}");
                    OnVersionMismatch?.Invoke(hostName, ModInfo.Version, hostVer);
                }
                return;
            }

            byte resolvedSender = senderId != 0 ? senderId : ResolvePlayerIdBySteamId(remoteSteamId);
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
                    IsReady = p.IsReady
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
            _cutoverPendingTs.Remove(playerId);
            _cutoverHoldQueue.Remove(playerId);
            _peerSteamBw.Remove(playerId);
            _pinnedSnapshotBypassDirect.Remove(playerId);
            _direct?.RemovePeer(playerId);
        }

        private void PumpSteamBandwidthProbes()
        {
            if (!IsActive || !IsHost || _reliableSendQueues.Count > 0) return;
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
            ResolvePeerSnapshotRoute(senderId, out bool preferSteam, out string bestBulk, out uint bestKbps);
            ModLogger.Info($"[SteamP2PTransport] Idle Steam BW probe P{senderId} ({steamLabel}): {st.MeasuredBulkKbps:N0} KB/s (baseRtt={baseRtt:F1}ms, xfer={effectiveMs:F1}ms) -> SelectedBulkPath=\"{bestBulk}\" ({bestKbps:N0} KB/s, preferSteam={preferSteam})");
        }

        private void InitializeDirectFastPath(bool isHost)
        {
            DisposeDirectOnly();
            if (string.Equals(Environment.GetEnvironmentVariable("TABCOOP_DISABLE_DIRECT_SIDECAR"), "1", StringComparison.OrdinalIgnoreCase))
            {
                ModLogger.Info("[SteamP2PTransport] DirectFastPath disabled by TABCOOP_DISABLE_DIRECT_SIDECAR=1.");
                return;
            }
            try
            {
                _direct = new DirectFastPathManager(isHost);
                _direct.SetLocalPlayerId(LocalPlayerId);
                _direct.LocalCandidatesUpdated = (cands, token) =>
                    _mainThreadActions.Enqueue(() => BroadcastDirectCandidatesToAll(cands, token));
                _direct.PeerDirectCutoverNeeded = (peerId, _) =>
                    _mainThreadActions.Enqueue(() => SendCutoverBarrierToPeer(peerId));
                _direct.PeerFallbackTriggered = (peerId, msgs) =>
                    _mainThreadActions.Enqueue(() => SendFallbackBatchViaSteam(peerId, msgs));
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[SteamP2PTransport] DirectFastPath init skipped (Steam P2P fallback active): {ex.Message}");
                _direct = null;
            }
        }

        private void DisposeDirectOnly()
        {
            _cutoverPendingTs.Clear();
            _cutoverHoldQueue.Clear();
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
                    _cutoverPendingTs.Remove(pid);
                    _cutoverHoldQueue.Remove(pid);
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

            if (_direct.HasUnverifiedPeers()
                && (_nextDirectRetryTs == 0 || (nowTs - _nextDirectRetryTs) * swToMs >= 3000.0))
            {
                _nextDirectRetryTs = nowTs;
                _direct.RefreshExternalCandidatesAsync();
                var cands = _direct.GetLocalCandidatesSnapshot();
                if (cands != null && cands.Count > 0)
                {
                    foreach (var kv in _playerToSteamId)
                    {
                        if (kv.Key != LocalPlayerId && kv.Value.IsValid() && !_direct.IsPeerDirectActive(kv.Key))
                            SendDirectCandidatesPayload(kv.Value, cands, _direct.SessionToken);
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
                if (waitMs >= 1500.0)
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
                    OnPacketReceived?.Invoke(senderId, innerType, innerReader);
                }
            }
        }

        public void Dispose()
        {
            _disposed = true;
            IsActive = false;
            DisposeCallbacks();
            DisposeDirectOnly();
            if (_currentLobbyId.IsValid())
            {
                try { SteamMatchmaking.LeaveLobby(_currentLobbyId); } catch { }
                _currentLobbyId = CSteamID.Nil;
            }
            _expectedLobbyId = CSteamID.Nil;
            _peers.Clear();
            _playerToSteamId.Clear();
            _peerSteamBw.Clear();
            _pinnedSnapshotBypassDirect.Clear();
            ClearAllReliableQueues();
        }
    }
}
