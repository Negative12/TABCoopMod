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
        private static void OnPacketReceived(byte senderId, PacketType pktType, BinaryReader r)
        {
            switch (pktType)
            {
                case PacketType.LobbyRosterSync:
                {
                    if (Transport.IsHost) break;
                    var phase = (LobbyRoomPhase)r.ReadByte();
                    string hint = r.ReadString();
                    byte count = r.ReadByte();
                    _lobbyRoster.Clear();
                    for (int i = 0; i < count; i++)
                    {
                        byte pid = r.ReadByte();
                        _lobbyRoster.Add(new PeerInfo
                        {
                            PlayerId = pid,
                            FactionSlot = pid,
                            PlayerName = r.ReadString(),
                            SteamId64 = r.ReadUInt64(),
                            IsReady = r.ReadBoolean()
                        });
                    }
                    RoomPhase = phase;
                    HostActionHint = hint;
                    if (phase == LobbyRoomPhase.HostLoadingLevel)
                    {
                        if (_clientHostLoadingPhaseSinceTicks < 0.0)
                            _clientHostLoadingPhaseSinceTicks = DXHelper_Environment.Ticks;
                    }
                    else
                    {
                        _clientHostLoadingPhaseSinceTicks = -1.0;
                    }
                    if (r.BaseStream.Position < r.BaseStream.Length)
                    {
                        BalancePreset = (CoopBalancePreset)r.ReadByte();
                    }
                    if (r.BaseStream.Position < r.BaseStream.Length)
                    {
                        bool hasChaos = r.ReadBoolean();
                        if (hasChaos && r.BaseStream.Position + 13 <= r.BaseStream.Length)
                        {
                            bool chaosOn = r.ReadBoolean();
                            int lat = r.ReadInt32();
                            int jit = r.ReadInt32();
                            float loss = r.ReadSingle();
                            if (!TestHarnessConfig.HasChaos && IsLocalLoopbackSession)
                            {
                                LocalChaosEnabled = chaosOn;
                                LocalChaosLatencyMs = Math.Max(0, Math.Min(500, lat));
                                LocalChaosJitterMs = Math.Max(0, Math.Min(300, jit));
                                LocalChaosLossRate = Math.Round(Math.Max(0.0, Math.Min(0.30, (double)loss)), 3);
                                if (Transport is ChaosTransport chaos)
                                {
                                    chaos.UpdateConfig(BuildLocalChaosConfig());
                                }
                            }
                        }
                    }
                    if (r.BaseStream.Position + 2 <= r.BaseStream.Length)
                    {
                        GameMode = (CoopGameMode)r.ReadByte();
                        DefeatRule = (MultiFactionDefeatRule)r.ReadByte();
                    }
                    if (r.BaseStream.Position + 1 <= r.BaseStream.Length)
                    {
                        SpawnMode = (MultiFactionSpawnMode)r.ReadByte();
                    }
                    if (r.BaseStream.Position < r.BaseStream.Length)
                    {
                        byte slotCount = r.ReadByte();
                        for (int i = 0; i < slotCount && r.BaseStream.Position < r.BaseStream.Length; i++)
                        {
                            byte slot = r.ReadByte();
                            if (i < _lobbyRoster.Count && slot >= 1 && slot <= 3)
                                _lobbyRoster[i].FactionSlot = slot;
                        }
                    }
                    if (r.BaseStream.Position < r.BaseStream.Length)
                    {
                        ApplySyncedResumeCountdownEnabled(r.ReadBoolean(), showBanner: false, initiatorSlot: 1);
                    }
                    if (r.BaseStream.Position < r.BaseStream.Length)
                    {
                        ApplySyncedExperimentalPhysicsOverride(r.ReadBoolean());
                    }
                    if (r.BaseStream.Position < r.BaseStream.Length)
                    {
                        ApplySyncedExperimentalParallelLogic(r.ReadBoolean());
                    }
                    if (r.BaseStream.Position < r.BaseStream.Length)
                    {
                        byte envCount = r.ReadByte();
                        _peerEnvProfiles.Clear();
                        for (int i = 0; i < envCount && r.BaseStream.Position + 19 <= r.BaseStream.Length; i++)
                        {
                            byte pid = r.ReadByte();
                            _peerEnvProfiles[pid] = RuntimeEnvFingerprint.Read(r);
                        }
                        UpdateLocalPeerEnvProfile();
                    }
                    Transport.SyncPeers(_lobbyRoster);
                    SyncLocalFactionSlotFromRoster();
                    LobbyStateChanged?.Invoke();
                    break;
                }

                case PacketType.LobbySeatSwapRequest:
                {
                    if (!Transport.IsHost) break;
                    byte targetSlot = r.ReadByte();
                    ApplyHostSeatSwap(senderId, targetSlot);
                    break;
                }

                case PacketType.PeerDisconnectNotice:
                {
                    if (Transport.IsHost) break;
                    bool active = r.ReadBoolean();
                    byte dSlot = r.ReadByte();
                    string dName = r.ReadString();
                    HasDisconnectAlert = active;
                    DisconnectAlertSlot = dSlot;
                    DisconnectAlertPlayerName = dName ?? string.Empty;
                    DisconnectAlertDismissed = false;
                    if (active)
                        GameBridge.ShowTopBanner(Loc.F("sync.peer_dc_client_mf", dName, dSlot), Color.OrangeRed, 5000);
                    else
                        UI.DisconnectNoticeOverlay.Reset();
                    break;
                }

                case PacketType.ClientReadyState:
                {
                    if (!Transport.IsHost) break;
                    bool ready = r.ReadBoolean();
                    if (!ready && (IsInSyncedLevel || RoomPhase == LobbyRoomPhase.HostLoadingLevel))
                        break;
                    RefreshLocalExternalModsConflict();
                    if (ready && HasVersionMismatch)
                        ready = false;
                    foreach (var p in _lobbyRoster)
                    {
                        if (p.PlayerId == senderId)
                        {
                            p.IsReady = ready;
                            break;
                        }
                    }
                    BroadcastLobbyRoster();
                    LobbyStateChanged?.Invoke();
                    break;
                }

                case PacketType.PeerRuntimeEnvReport:
                {
                    if (!Transport.IsHost) break;
                    if (r.BaseStream.Position + 18 > r.BaseStream.Length) break;
                    var fp = RuntimeEnvFingerprint.Read(r);
                    bool changedEnv = !_peerEnvProfiles.TryGetValue(senderId, out var prev) || !prev.Equals(fp);
                    _peerEnvProfiles[senderId] = fp;
                    _peerEnvProfiles[1] = CaptureLocalRuntimeEnv();
                    if (changedEnv)
                    {
                        var hostEnv = _peerEnvProfiles[1];
                        bool coreDiff = fp.CoreMathHash != 0UL && hostEnv.CoreMathHash != 0UL && fp.CoreMathHash != hostEnv.CoreMathHash;
                        bool transDiff = fp.TransMathHash != 0UL && hostEnv.TransMathHash != 0UL && fp.TransMathHash != hostEnv.TransMathHash;
                        string logMsg = $"[RoomRisk] Peer P{senderId} env: {fp.FormatShortTag()} (coreMatch={!coreDiff}, transMatch={!transDiff})";
                        if (coreDiff || fp.PlatformKind != SyncPlatformKind.WindowsX64 || fp.HasTierCMod)
                            ModLogger.Warn(logMsg);
                        else
                            ModLogger.Info(logMsg);
                        BroadcastLobbyRoster();
                        LobbyStateChanged?.Invoke();
                    }
                    break;
                }

                case PacketType.LobbyHostNotice:
                {
                    if (Transport.IsHost) break;
                    var noticeType = (LobbyHostNoticeType)r.ReadByte();
                    if (noticeType == LobbyHostNoticeType.ReturnToLobby)
                    {
                        foreach (var p in _lobbyRoster)
                        {
                            if (p.PlayerId != 1) p.IsReady = false;
                        }
                        RoomPhase = LobbyRoomPhase.InLobby;
                        HostActionHint = string.Empty;
                        ShouldOpenLobbyOnMainMenu = true;
                        Transport.SyncPeers(_lobbyRoster);
                        if (GameBridge.CurrentLevelState != null || CampaignHubSyncManager.IsInCampaignHub || !GameBridge.IsOnMainMenu())
                        {
                            _pendingClientReturnToMainMenu = true;
                        }
                        LobbyStateChanged?.Invoke();
                    }
                    break;
                }

                case PacketType.JoinRejected:
                {
                    if (Transport.IsHost) break;
                    string reason = r.BaseStream.Position < r.BaseStream.Length
                        ? r.ReadString()
                        : Loc.Wire("reject.room_full");
                    if (_clientReconnectActive && IsClientReconnectBenignRejectReason(reason))
                    {
                        // Host is busy (syncing/loading) while we auto-reconnect: keep the session and retry later.
                        ModLogger.Info($"[ClientReconnect] Host asked to retry later ({reason}); keeping session and retrying.");
                        break;
                    }
                    _pendingJoinRejectReason = reason;
                    break;
                }

                case PacketType.SnapshotBegin:
                {
                    int newSaveBytes = r.ReadInt32();
                    int newExpectedChunks = r.ReadInt32();
                    string newCheckContent = r.ReadString();
                    int newRandomSeed = r.ReadInt32();
                    long newEntityIdCounter = r.ReadInt64();
                    string newStem = r.BaseStream.Position < r.BaseStream.Length ? r.ReadString() : string.Empty;
                    int newToken = r.BaseStream.Position + 4 <= r.BaseStream.Length ? r.ReadInt32() : 0;

                    bool tokenAlreadyAssembled = newToken != 0
                        && ((_lastAssembledSnapshotToken != 0 && newToken <= _lastAssembledSnapshotToken)
                            || (_clientWritingSnapshotToken != 0 && newToken <= _clientWritingSnapshotToken)
                            || (_clientLoadingSnapshotToken != 0 && newToken <= _clientLoadingSnapshotToken));
                    bool isDuplicateOfAssembled = tokenAlreadyAssembled || (_expectedChunks <= 0
                        && _lastAssembledChunks > 0
                        && _lastAssembledSaveBytes == newSaveBytes
                        && _lastAssembledChunks == newExpectedChunks
                        && _lastAssembledSeed == newRandomSeed
                        && _lastAssembledIdCounter == newEntityIdCounter
                        && string.Equals(_lastAssembledCheckContent, newCheckContent ?? string.Empty, StringComparison.Ordinal)
                        && string.Equals(_lastAssembledSnapshotStem, newStem ?? string.Empty, StringComparison.Ordinal)
                        && (_awaitingSnapshotLoad
                            || _clientSnapshotWriteInFlight
                            || !string.IsNullOrEmpty(_pendingClientSnapshotLoadPath)
                            || _clientWaitingSessionStartAfterAck
                            || LockstepClock.LoadingLevel
                            || (IsInSyncedLevel && _lastAssembledAtTicks > 0.0 && DXHelper_Environment.Ticks - _lastAssembledAtTicks < 30000.0)));
                    if (isDuplicateOfAssembled)
                    {
                        if (_expectedChunks <= 0 && _incomingChunks.Count > 0)
                        {
                            _incomingChunks.Clear();
                            _clientReceivedSnapshotBytes = 0;
                            _firstUnheadedChunkRxTicks = -1.0;
                            _lastSnapshotRxTicks = -1.0;
                            _incomingSnapshotToken = 0;
                        }
                        ModLogger.Info($"[CoopSessionManager] Ignored late duplicate SnapshotBegin ({newSaveBytes:N0} bytes, {newExpectedChunks} chunks, seed={newRandomSeed}, token={newToken}) for already-assembled snapshot.");
                        break;
                    }

                    if (_clientSnapshotWriteInFlight && newToken != 0 && newToken > _clientWritingSnapshotToken)
                    {
                        CancelPendingClientSnapshotWrite(clearLastAssembled: false);
                    }

                    bool tokenChanged = newToken != 0 && _incomingSnapshotToken != 0 && newToken != _incomingSnapshotToken;
                    bool isDuplicateOfActive = !tokenChanged && _expectedChunks > 0
                        && _expectedSaveBytes == newSaveBytes
                        && _expectedChunks == newExpectedChunks
                        && _incomingRandomSeed == newRandomSeed
                        && _incomingEntityIdCounter == newEntityIdCounter
                        && string.Equals(_incomingSnapshotStem ?? string.Empty, newStem ?? string.Empty, StringComparison.Ordinal)
                        && string.Equals(_incomingCheckContent ?? string.Empty, newCheckContent ?? string.Empty, StringComparison.Ordinal);
                    if ((_expectedChunks > 0 && !isDuplicateOfActive) || (_expectedChunks <= 0 && tokenChanged))
                    {
                        _incomingChunks.Clear();
                        _clientReceivedSnapshotBytes = 0;
                        _clientRxLastSampleBytes = 0;
                        _clientSmoothedRxBps = 0.0;
                    }
                    _expectedSaveBytes = newSaveBytes;
                    _expectedChunks = newExpectedChunks;
                    _incomingCheckContent = newCheckContent;
                    _incomingSnapshotStem = newStem;
                    _incomingRandomSeed = newRandomSeed;
                    _incomingEntityIdCounter = newEntityIdCounter;
                    _incomingSnapshotToken = newToken;
                    _firstUnheadedChunkRxTicks = -1.0;
                    _clientHostLoadingPhaseSinceTicks = -1.0;
                    _clientSnapshotStallStreak = 0;
                    _clientLastStallChunkCount = -1;
                    _clientSnapshotRecoveryActive = false;
                    _clientSnapshotMadeRecoveryProgress = false;
                    _lastSnapshotRxTicks = DXHelper_Environment.Ticks;
                    _lastSnapshotChunkRequestTicks = _lastSnapshotRxTicks;
                    if (_clientRxLastSampleTicks < 0.0)
                    {
                        _clientRxLastSampleTicks = _lastSnapshotRxTicks;
                        _clientRxLastSampleBytes = _clientReceivedSnapshotBytes;
                    }
                    if (IsInSyncedLevel && GameBridge.CurrentLevelState != null)
                    {
                        CaptureLocalControlGroupsForMidGameReload();
                        IsInSyncedLevel = false;
                        CommandInterceptor.IsInterceptionEnabled = false;
                        LockstepClock.SetSessionPause(true);
                        if (DXGame.Current != null) DXGame.Current.InputEnabled = false;
                    }
                    ModLogger.Info($"[CoopSessionManager] Receiving Snapshot from Host ({_expectedSaveBytes:N0} bytes, {_expectedChunks} chunks, seed={_incomingRandomSeed}, idCounter={_incomingEntityIdCounter}); buffered={_incomingChunks.Count}.");
                    GameBridge.ShowTopBanner(Loc.T("sync.receiving_snap_banner"), Color.Cyan, 3000);
                    TryAssembleSnapshot();
                    break;
                }

                case PacketType.SnapshotChunk:
                {
                    if (r.BaseStream.Position + 8 > r.BaseStream.Length)
                        break;
                    int chunkIdx = r.ReadInt32();
                    int len = r.ReadInt32();
                    if (len < 0 || len > ChunkSizeBytes || r.BaseStream.Position + len > r.BaseStream.Length)
                    {
                        ModLogger.Warn($"[CoopSessionManager] Ignored malformed SnapshotChunk (idx={chunkIdx}, len={len}, remain={r.BaseStream.Length - r.BaseStream.Position}).");
                        break;
                    }
                    byte[] data = r.ReadBytes(len);
                    int chunkToken = r.BaseStream.Position + 4 <= r.BaseStream.Length ? r.ReadInt32() : 0;
                    if (chunkToken != 0)
                    {
                        if (_lastAssembledSnapshotToken != 0 && chunkToken <= _lastAssembledSnapshotToken)
                            break;
                        if (_clientWritingSnapshotToken != 0 && chunkToken <= _clientWritingSnapshotToken)
                            break;
                        if (_clientLoadingSnapshotToken != 0 && chunkToken <= _clientLoadingSnapshotToken)
                            break;
                        if (_incomingSnapshotToken != 0 && chunkToken < _incomingSnapshotToken)
                            break;
                        if (_expectedChunks > 0 && _incomingSnapshotToken != 0 && chunkToken != _incomingSnapshotToken)
                            break;
                        if (_expectedChunks <= 0 && _incomingSnapshotToken != 0 && chunkToken > _incomingSnapshotToken && _incomingChunks.Count > 0)
                        {
                            _incomingChunks.Clear();
                            _clientReceivedSnapshotBytes = 0;
                            _firstUnheadedChunkRxTicks = -1.0;
                        }
                        if (_incomingSnapshotToken == 0 || (_expectedChunks <= 0 && chunkToken > _incomingSnapshotToken))
                            _incomingSnapshotToken = chunkToken;
                    }
                    else if (_expectedChunks <= 0 && _lastAssembledChunks > 0 && chunkIdx >= 0 && chunkIdx < _lastAssembledChunks
                        && (_awaitingSnapshotLoad
                            || _clientSnapshotWriteInFlight
                            || !string.IsNullOrEmpty(_pendingClientSnapshotLoadPath)
                            || _clientWaitingSessionStartAfterAck
                            || LockstepClock.LoadingLevel
                            || (_lastAssembledAtTicks > 0.0 && DXHelper_Environment.Ticks - _lastAssembledAtTicks < 10000.0)))
                    {
                        break;
                    }
                    // Chunks may arrive before SnapshotBegin and out of order (ChaosTransport jitter
                    // reorders even ReliableOrdered). Buffer by index; assemble once complete.
                    if (chunkIdx >= 0)
                    {
                        if (_incomingChunks.TryGetValue(chunkIdx, out var prevChunk) && prevChunk != null)
                            _clientReceivedSnapshotBytes = Math.Max(0, _clientReceivedSnapshotBytes - prevChunk.Length);
                        _incomingChunks[chunkIdx] = data;
                        _clientReceivedSnapshotBytes += data.Length;
                        _lastSnapshotRxTicks = DXHelper_Environment.Ticks;
                        _clientHostLoadingPhaseSinceTicks = -1.0;
                        if (_expectedChunks <= 0 && _firstUnheadedChunkRxTicks < 0.0)
                            _firstUnheadedChunkRxTicks = _lastSnapshotRxTicks;
                        if (_clientRxLastSampleTicks < 0.0)
                        {
                            _clientRxLastSampleTicks = _lastSnapshotRxTicks;
                            _clientRxLastSampleBytes = _clientReceivedSnapshotBytes;
                        }
                    }
                    if (ModLogger.IsVerbose || chunkIdx == 0 || _incomingChunks.Count == _expectedChunks || (_incomingChunks.Count % 32) == 0)
                    {
                        ModLogger.Info($"[CoopSessionManager] Snapshot chunk {chunkIdx} received ({len:N0} bytes, buffered={_incomingChunks.Count}/{_expectedChunks}).");
                    }
                    if (_expectedChunks > 0 && _incomingChunks.Count < _expectedChunks)
                    {
                        double nowStatus = DXHelper_Environment.Ticks;
                        if (_lastClientSnapshotStatusSentTicks < 0.0
                            || nowStatus < _lastClientSnapshotStatusSentTicks
                            || nowStatus - _lastClientSnapshotStatusSentTicks >= 2000.0)
                        {
                            SendClientSnapshotStatus(_incomingSnapshotToken, SnapshotClientStatus.Receiving, _incomingChunks.Count, _expectedChunks, string.Empty);
                        }
                    }
                    TryAssembleSnapshot();
                    break;
                }

                case PacketType.SnapshotChunkRequest:
                {
                    if (!Transport.IsHost || _activeSnapshotSavBytes == null || _activeSnapshotTotalChunks <= 0) break;
                    bool needBegin = r.ReadBoolean();
                    ushort reqCount = r.ReadUInt16();
                    const int MaxRequestedChunksPerPacket = 128;
                    var requested = new List<int>(Math.Min((int)reqCount, MaxRequestedChunksPerPacket));
                    for (int i = 0; i < reqCount && r.BaseStream.Position + 4 <= r.BaseStream.Length; i++)
                    {
                        int idx = r.ReadInt32();
                        if (idx >= 0 && idx < _activeSnapshotTotalChunks && requested.Count < MaxRequestedChunksPerPacket)
                            requested.Add(idx);
                    }
                    double nowReqTicks = DXHelper_Environment.Ticks;
                    double timeoutScale = Testing.TestHarnessConfig.TimeoutScale;
                    long pendingBulkBytes = 0;
                    if (Transport is ITransportDiagnostics rtxDiag)
                        rtxDiag.TryGetPeerOutboundBulkPendingBytes(senderId, out pendingBulkBytes);

                    int txToken = _activeSnapshotToken;
                    bool sentBegin = false;
                    if (needBegin)
                    {
                        _hostSnapshotBeginOrderedSentTicks.TryGetValue(senderId, out double prevBeginTicks);
                        if (!ShouldSkipOrderedSnapshotRetransmit(prevBeginTicks, nowReqTicks, pendingBulkBytes, timeoutScale))
                        {
                            byte[] savCopy = _activeSnapshotSavBytes;
                            int total = _activeSnapshotTotalChunks;
                            string chk = _activeSnapshotCheckContent ?? string.Empty;
                            int seed = _activeSnapshotSeed;
                            long idc = _activeSnapshotIdCounter;
                            string stem = _activeSnapshotFileStem ?? string.Empty;
                            Transport.SendToPeer(senderId, SendChannel.ReliableOrdered, PacketType.SnapshotBegin, w =>
                            {
                                w.Write(savCopy.Length);
                                w.Write(total);
                                w.Write(chk);
                                w.Write(seed);
                                w.Write(idc);
                                w.Write(stem);
                                w.Write(txToken);
                            });
                            _hostSnapshotBeginOrderedSentTicks[senderId] = nowReqTicks;
                            sentBegin = true;
                        }
                    }
                    int sentChunkCount = 0;
                    for (int i = 0; i < requested.Count; i++)
                    {
                        int idx = requested[i];
                        ulong chunkKey = ((ulong)senderId << 32) | (uint)idx;
                        _hostSnapshotChunkOrderedSentTicks.TryGetValue(chunkKey, out double prevChunkTicks);
                        if (ShouldSkipOrderedSnapshotRetransmit(prevChunkTicks, nowReqTicks, pendingBulkBytes, timeoutScale))
                            continue;

                        int off = idx * ChunkSizeBytes;
                        int len = Math.Min(ChunkSizeBytes, _activeSnapshotSavBytes.Length - off);
                        if (len <= 0) continue;
                        byte[] savRef = _activeSnapshotSavBytes;
                        Transport.SendToPeer(senderId, SendChannel.ReliableOrdered, PacketType.SnapshotChunk, w =>
                        {
                            w.Write(idx);
                            w.Write(len);
                            w.Write(savRef, off, len);
                            w.Write(txToken);
                        });
                        _hostSnapshotChunkOrderedSentTicks[chunkKey] = nowReqTicks;
                        sentChunkCount++;
                    }
                    if (sentBegin || sentChunkCount > 0)
                    {
                        _hostPeerRetransmitting.Add(senderId);
                        if (_awaitingClientSnapshotAck
                            && (_hostSnapshotBarrierAbsoluteStartTicks <= 0.0
                                || nowReqTicks - _hostSnapshotBarrierAbsoluteStartTicks < SnapshotAckAbsoluteMaxTimeoutMs))
                        {
                            _awaitingClientAckStartTicks = nowReqTicks;
                        }
                        ModLogger.Info($"[CoopSessionManager] Retransmitted {sentChunkCount}/{requested.Count} missing snapshot chunk(s) to Client({senderId}) (needBegin={needBegin}, sentBegin={sentBegin}, pendingBulk={pendingBulkBytes:N0}).");
                    }
                    break;
                }

                case PacketType.SnapshotStatusReport:
                {
                    if (!Transport.IsHost) break;
                    if (r.BaseStream.Position + 13 > r.BaseStream.Length) break;
                    int snapToken = r.ReadInt32();
                    var status = (SnapshotClientStatus)r.ReadByte();
                    int rxChunks = r.ReadInt32();
                    int expChunks = r.ReadInt32();
                    string errDetail = r.BaseStream.Position < r.BaseStream.Length ? r.ReadString() : string.Empty;

                    if (snapToken != 0 && _activeSnapshotToken != 0 && snapToken != _activeSnapshotToken)
                        break;
                    if (!_awaitingClientSnapshotAck && !_hostSnapshotReloadPending)
                        break;

                    double nowStatusTicks = DXHelper_Environment.Ticks;
                    if (!_hostPeerSnapshotStatus.TryGetValue(senderId, out var st) || st.Token != snapToken)
                    {
                        st = new HostPeerSnapshotStatus { Token = snapToken, StageStartTicks = nowStatusTicks };
                        _hostPeerSnapshotStatus[senderId] = st;
                    }

                    bool enteredNewStage = st.Status != status;
                    // Never allow late Receiving packets to regress a peer that already finished receiving or started loading.
                    if (status == SnapshotClientStatus.Receiving
                        && (st.Status == SnapshotClientStatus.TransferComplete || st.Status == SnapshotClientStatus.LoadingLevel || st.Status == SnapshotClientStatus.Failed))
                    {
                        break;
                    }

                    st.Status = status;
                    st.ReceivedChunks = rxChunks;
                    st.ExpectedChunks = expChunks;
                    st.ErrorDetail = errDetail ?? string.Empty;
                    if (enteredNewStage)
                        st.StageStartTicks = nowStatusTicks;

                    if (status == SnapshotClientStatus.TransferComplete || status == SnapshotClientStatus.LoadingLevel)
                    {
                        _hostPeerInitialTxDone.Add(senderId);
                        _hostPeerRetransmitting.Remove(senderId);
                        if (enteredNewStage && _awaitingClientSnapshotAck
                            && (_hostSnapshotBarrierAbsoluteStartTicks <= 0.0
                                || nowStatusTicks - _hostSnapshotBarrierAbsoluteStartTicks < SnapshotAckAbsoluteMaxTimeoutMs))
                        {
                            _awaitingClientAckStartTicks = nowStatusTicks;
                        }
                        if (enteredNewStage)
                            ModLogger.Info($"[CoopSessionManager] Client({senderId}) reported snapshot status={status} (token={snapToken}).");
                    }
                    else if (status == SnapshotClientStatus.Failed)
                    {
                        ModLogger.Error($"[CoopSessionManager] Client({senderId}) reported snapshot load FAILED (token={snapToken}): {st.ErrorDetail}");
                        HandleHostClientSnapshotFailed(senderId, st.ErrorDetail);
                    }
                    break;
                }

                case PacketType.SnapshotLoadedAck:
                {
                    if (!Transport.IsHost) break;
                    int clientTick = r.ReadInt32();
                    if (IsInSyncedLevel && !IsSnapshotReloadOrBarrierInProgress && _hasSentSessionStartInLevel)
                    {
                        bool canReplayTurns = _hostTurnSeq == 0
                            || (_hostTurnSeq < HostTurnHistoryRingSize && _hostTurnHistoryRing[1 % HostTurnHistoryRingSize].Seq == 1);
                        if (canReplayTurns)
                        {
                            ModLogger.Warn($"[CoopSessionManager] Late SnapshotLoadedAck from Client({senderId}) after barrier completion: re-sending SessionStart + {_hostTurnSeq} turn(s).");
                            BroadcastSessionStartPacket(LockstepClock.PausedBySession, onlyPeerId: senderId);
                            for (int s = 1; s <= _hostTurnSeq; s++)
                            {
                                var slot = _hostTurnHistoryRing[s % HostTurnHistoryRingSize];
                                if (slot.Seq == s && slot.Payload != null)
                                {
                                    byte[] p = slot.Payload;
                                    Transport.SendToPeer(senderId, SendChannel.ReliableCommand, PacketType.TurnInputBroadcast, w => w.Write(p, 0, p.Length));
                                }
                            }
                        }
                        else if (!IsAnySnapshotSyncActive)
                        {
                            ModLogger.Warn($"[CoopSessionManager] Late SnapshotLoadedAck from Client({senderId}) exceeded turn history ({_hostTurnSeq}); triggering fresh snapshot broadcast.");
                            RequestSnapshotBroadcast();
                        }
                        break;
                    }
                    _clientSnapshotAckPeers.Add(senderId);
                    if (_awaitingClientSnapshotAck)
                        _awaitingClientAckStartTicks = DXHelper_Environment.Ticks;
                    bool allAcked = AreAllConnectedClientsSnapshotAcked();
                    if (allAcked)
                        _clientSnapshotAckReceived = true;
                    ModLogger.Info($"[CoopSessionManager] Received SnapshotLoadedAck from Client({senderId}) at tick={clientTick} (hostWaitingOwnReload={_hostWaitingOwnReload}, allAcked={allAcked}, ackedCount={_clientSnapshotAckPeers.Count}).");
                    if (allAcked)
                        TryCompleteHostSyncBarrier();
                    break;
                }

                case PacketType.SessionStart:
                {
                    if (Transport.IsHost) break;
                    int startTick = r.ReadInt32();
                    int seed = r.ReadInt32();
                    long idCounter = r.ReadInt64();
                    byte hostDelay = r.BaseStream.Position < r.BaseStream.Length ? r.ReadByte() : (byte)MinInputDelayTicks;
                    byte protoFlags = r.BaseStream.Position < r.BaseStream.Length ? r.ReadByte() : (byte)0;
                    ushort posQuant = r.BaseStream.Position + 2 <= r.BaseStream.Length ? r.ReadUInt16() : (ushort)256;
                    ushort velQuant = r.BaseStream.Position + 2 <= r.BaseStream.Length ? r.ReadUInt16() : (ushort)256;
                    CoopBalancePreset syncedPreset = BalancePreset;
                    if (r.BaseStream.Position < r.BaseStream.Length)
                    {
                        byte rawPreset = r.ReadByte();
                        if (rawPreset <= (byte)CoopBalancePreset.BalancedPlus)
                            syncedPreset = (CoopBalancePreset)rawPreset;
                    }
                    byte swarmOptFlags = r.BaseStream.Position < r.BaseStream.Length ? r.ReadByte() : (byte)7;
                    ushort waveCapDiv10 = r.BaseStream.Position + 2 <= r.BaseStream.Length ? r.ReadUInt16() : (ushort)2500;
                    ushort farKinMinDiv10 = r.BaseStream.Position + 2 <= r.BaseStream.Length ? r.ReadUInt16() : (ushort)1000;
                    CoopGameMode syncedGameMode = GameMode;
                    if (r.BaseStream.Position < r.BaseStream.Length)
                    {
                        byte rawGm = r.ReadByte();
                        if (rawGm <= (byte)CoopGameMode.MultiFaction)
                            syncedGameMode = (CoopGameMode)rawGm;
                    }
                    MultiFactionSpawnMode syncedSpawnMode = SpawnMode;
                    if (r.BaseStream.Position < r.BaseStream.Length)
                    {
                        byte rawSm = r.ReadByte();
                        if (rawSm <= (byte)MultiFactionSpawnMode.Clustered)
                            syncedSpawnMode = (MultiFactionSpawnMode)rawSm;
                    }
                    MultiFactionDefeatRule syncedDefeatRule = DefeatRule;
                    if (r.BaseStream.Position < r.BaseStream.Length)
                    {
                        byte rawDr = r.ReadByte();
                        if (rawDr <= (byte)MultiFactionDefeatRule.AnyBaseLost)
                            syncedDefeatRule = (MultiFactionDefeatRule)rawDr;
                    }
                    bool syncedIsModCreated = r.BaseStream.Position < r.BaseStream.Length
                        ? r.ReadBoolean()
                        : FactionOwnershipTracker.IsModCreatedLevel;
                    byte syncedSlotMask = r.BaseStream.Position < r.BaseStream.Length
                        ? r.ReadByte()
                        : GetOccupiedFactionSlotsMask();
                    ulong hostConfigDigest = r.BaseStream.Position + 8 <= r.BaseStream.Length
                        ? r.ReadUInt64()
                        : 0UL;
                    if (_awaitingSnapshotLoad || _clientSnapshotWriteInFlight || LockstepClock.LoadingLevel || !string.IsNullOrEmpty(_pendingClientSnapshotLoadPath))
                    {
                        _deferredSessionStartPending = true;
                        _deferredSessionStartTick = startTick;
                        _deferredSessionStartSeed = seed;
                        _deferredSessionStartIdCounter = idCounter;
                        _deferredSessionStartHostDelay = hostDelay;
                        _deferredSessionStartProtoFlags = protoFlags;
                        _deferredSessionStartPosQuant = posQuant;
                        _deferredSessionStartVelQuant = velQuant;
                        _deferredSessionStartBalancePreset = syncedPreset;
                        _deferredSessionStartSwarmOptFlags = swarmOptFlags;
                        _deferredSessionStartWaveCapDiv10 = waveCapDiv10;
                        _deferredSessionStartFarKinMinDiv10 = farKinMinDiv10;
                        _deferredSessionStartGameMode = syncedGameMode;
                        _deferredSessionStartSpawnMode = syncedSpawnMode;
                        _deferredSessionStartDefeatRule = syncedDefeatRule;
                        _deferredSessionStartIsModCreated = syncedIsModCreated;
                        _deferredSessionStartSlotMask = syncedSlotMask;
                        _deferredSessionStartConfigDigest = hostConfigDigest;
                        ModLogger.InfoImmediate($"[CoopSessionManager] Deferred SessionStart from Host (tick={startTick}, localTick={DXGame.Current?.IAIterationInt ?? 0}) while local snapshot load completes.");
                        break;
                    }
                    ApplySessionStart(
                        startTick, seed, idCounter, hostDelay, protoFlags, posQuant, velQuant,
                        syncedPreset, swarmOptFlags, waveCapDiv10, farKinMinDiv10,
                        syncedGameMode, syncedSpawnMode, syncedDefeatRule, syncedIsModCreated, syncedSlotMask, hostConfigDigest);
                    break;
                }

                case PacketType.SymmetricTurnInput:
                {
                    if (!Transport.IsHost) break;
                    ushort count = r.ReadUInt16();
                    byte factionSlot = GetFactionSlotForTransportId(senderId);
                    var incomingCmds = count > 0 ? new List<NetCommand>(count) : null;
                    for (int i = 0; i < count; i++)
                    {
                        var cmd = NetCommand.ReadFrom(r);
                        cmd.PlayerId = ResolveAuthoritativeIncomingCommandPlayerId(cmd, factionSlot);
                        incomingCmds.Add(cmd);
                    }
                    if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
                    {
                        int clientTick = r.ReadInt32();
                        UpdatePeerSimTick(senderId, clientTick);
                    }
                    if (incomingCmds != null && incomingCmds.Count > 0)
                    {
                        int curSim = DXGame.Current?.IAIterationInt ?? 0;
                        bool hostPaused = LockstepClock.PausedBySession || (DXGame.Current != null && DXGame.Current.Paused);
                        int pauseBoundaryTick = Math.Max(curSim, _hostLastBroadcastTargetTick);
                        bool canPlaceAtPauseBoundary = hostPaused && CanDrainAllSymmetricAtPausedTick(curSim, pauseBoundaryTick);
                        int minSafeTick = canPlaceAtPauseBoundary
                            ? pauseBoundaryTick
                            : Math.Max(_hostLastBroadcastTargetTick + 1, curSim + 1);
                        lock (_hostSymmetricQueue)
                        {
                            for (int i = 0; i < incomingCmds.Count; i++)
                            {
                                var cmd = incomingCmds[i];
                                int safeTick = canPlaceAtPauseBoundary
                                    ? pauseBoundaryTick
                                    : Math.Max(cmd.TargetSimTick, minSafeTick);
                                cmd.TargetSimTick = safeTick;
                                if (!_hostSymmetricQueue.TryGetValue(safeTick, out var bucket))
                                    _hostSymmetricQueue[safeTick] = bucket = new List<NetCommand>();
                                bucket.Add(cmd);
                            }
                        }
                    }
                    break;
                }

                case PacketType.ClientInputReport:
                {
                    if (!Transport.IsHost) break;
                    ushort count = r.ReadUInt16();
                    byte factionSlot = GetFactionSlotForTransportId(senderId);
                    lock (_hostTurnBuffer)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            var cmd = NetCommand.ReadFrom(r);
                            cmd.PlayerId = ResolveAuthoritativeIncomingCommandPlayerId(cmd, factionSlot);
                            _hostTurnBuffer.Add(cmd);
                        }
                    }
                    if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
                    {
                        int clientTick = r.ReadInt32();
                        UpdatePeerSimTick(senderId, clientTick);
                    }
                    break;
                }

                case PacketType.TurnInputBroadcast:
                {
                    if (Transport.IsHost) break;
                    int targetTick = r.ReadInt32();
                    ushort count = r.ReadUInt16();
                    List<NetCommand> cmds = null;
                    for (int i = 0; i < count; i++)
                    {
                        var cmd = NetCommand.ReadFrom(r);
                        (cmds ?? (cmds = new List<NetCommand>())).Add(cmd);
                    }
                    int turnSeq = r.BaseStream.Position + 4 <= r.BaseStream.Length ? r.ReadInt32() : 0;

                    if (turnSeq <= 0)
                    {
                        ApplyAuthorizedClientTurn(targetTick, cmds);
                    }
                    else if (turnSeq == _clientExpectedTurnSeq)
                    {
                        ApplyAuthorizedClientTurn(targetTick, cmds);
                        _clientExpectedTurnSeq++;
                        while (_clientOutOfOrderTurns.TryGetValue(_clientExpectedTurnSeq, out var buffered))
                        {
                            _clientOutOfOrderTurns.Remove(_clientExpectedTurnSeq);
                            ApplyAuthorizedClientTurn(buffered.TargetTick, buffered.Cmds);
                            _clientExpectedTurnSeq++;
                        }
                    }
                    else if (turnSeq > _clientExpectedTurnSeq)
                    {
                        bool wasEmpty = _clientOutOfOrderTurns.Count == 0;
                        if (!_clientOutOfOrderTurns.ContainsKey(turnSeq) && _clientOutOfOrderTurns.Count < HostTurnHistoryRingSize)
                            _clientOutOfOrderTurns[turnSeq] = new BufferedTurnBroadcast { TargetTick = targetTick, Cmds = cmds };
                        MaybeRequestMissingTurnGap(force: wasEmpty);
                    }
                    break;
                }

                case PacketType.TurnInputGapRequest:
                {
                    if (!Transport.IsHost || !IsInSyncedLevel || IsSnapshotReloadOrBarrierInProgress) break;
                    int fromSeq = r.ReadInt32();
                    int toSeq = r.ReadInt32();
                    if (fromSeq < 1 || fromSeq > _hostTurnSeq || toSeq < fromSeq)
                        break;
                    toSeq = Math.Min(toSeq, Math.Min(_hostTurnSeq, fromSeq + 127));
                    var firstSlot = _hostTurnHistoryRing[fromSeq % HostTurnHistoryRingSize];
                    if (firstSlot.Seq != fromSeq || firstSlot.Payload == null)
                    {
                        ModLogger.Error($"[TurnGapRecovery] Client({senderId}) requested evicted turn #{fromSeq} (curHostSeq=#{_hostTurnSeq}) -> triggering L3 Auto-resync!");
                        if (EnableAutoResync && !IsAnySnapshotSyncActive)
                        {
                            _lastAutoResyncTicks = DXHelper_Environment.Ticks;
                            ResetTieredResyncState();
                            RequestSnapshotBroadcast();
                        }
                        break;
                    }
                    int replayed = 0;
                    for (int s = fromSeq; s <= toSeq; s++)
                    {
                        var slot = _hostTurnHistoryRing[s % HostTurnHistoryRingSize];
                        if (slot.Seq != s || slot.Payload == null) break;
                        byte[] p = slot.Payload;
                        Transport.SendToPeer(senderId, SendChannel.ReliableCommand, PacketType.TurnInputBroadcast, w => w.Write(p, 0, p.Length));
                        replayed++;
                    }
                    ModLogger.Info($"[TurnGapRecovery] Replayed {replayed} TurnInputBroadcast packet(s) (#{fromSeq}..#{fromSeq + replayed - 1}) to Client({senderId}).");
                    break;
                }

                case PacketType.HostPauseKeepalive:
                {
                    if (Transport.IsHost || _levelEndedSynced || GameBridge.IsLevelEnded()) break;
                    int hostTick = r.ReadInt32();
                    bool hostInModal = r.ReadBoolean();
                    bool hostSessionPaused = r.ReadBoolean();
                    _clientHostPausedTick = hostTick;
                    _clientHostInModalPause = hostInModal || hostSessionPaused;
                    _clientHostPauseKeepaliveUntilTicks = DXHelper_Environment.Ticks + 1500.0;
                    int curClientTick = DXGame.Current?.IAIterationInt ?? 0;
                    if (hostSessionPaused && !LockstepClock.PausedBySession && curClientTick < hostTick)
                    {
                        GameBridge.ShowTopBanner(Loc.F("sync.catching_up", hostTick - curClientTick), Color.LightSkyBlue, 600);
                    }
                    break;
                }

                case PacketType.LevelEnded:
                {
                    if (Transport.IsHost) break;
                    bool won = r.ReadBoolean();
                    int endTick = r.ReadInt32();
                    OnClientLevelEndedReceived(won, endTick);
                    break;
                }

                case PacketType.PauseSyncControl:
                {
                    var op = (PauseSyncControlOp)r.ReadByte();
                    switch (op)
                    {
                        case PauseSyncControlOp.SetCountdownEnabledRequest:
                        {
                            if (!Transport.IsHost) break;
                            bool desired = r.ReadBoolean();
                            byte initiatorSlot = GetFactionSlotForTransportId(senderId);
                            ApplyHostResumeCountdownSetting(desired, initiatorSlot);
                            break;
                        }
                        case PauseSyncControlOp.CountdownEnabledSync:
                        {
                            if (Transport.IsHost) break;
                            bool enabled = r.ReadBoolean();
                            byte initiatorSlot = r.BaseStream.Position < r.BaseStream.Length ? r.ReadByte() : (byte)1;
                            ApplySyncedResumeCountdownEnabled(enabled, showBanner: true, initiatorSlot: initiatorSlot);
                            break;
                        }
                        case PauseSyncControlOp.ResumeCountdownRequest:
                        {
                            if (!Transport.IsHost) break;
                            if (!IsInSyncedLevel || LockstepClock.LoadingLevel || GameBridge.IsGameLoading()
                                || GameBridge.IsLevelEnded() || IsGameplayInputLocked)
                                break;
                            byte initiatorSlot = GetFactionSlotForTransportId(senderId);
                            PauseSyncController.OnHostReceivedClientResumeRequest(initiatorSlot);
                            break;
                        }
                        case PauseSyncControlOp.CountdownStateSync:
                        {
                            if (Transport.IsHost) break;
                            bool active = r.ReadBoolean();
                            byte secs = r.ReadByte();
                            byte initiatorSlot = r.ReadByte();
                            PauseSyncController.ApplySyncedCountdownStateFromHost(active, secs, initiatorSlot);
                            break;
                        }
                    }
                    break;
                }

                case PacketType.StateChecksumReport:
                {
                    if (!Transport.IsHost || !IsInSyncedLevel || IsSnapshotReloadOrBarrierInProgress) break;
                    TickDigestRecord rec = _useCompactWireProtocol ? ReadStage1DigestReport(r) : ReadDigestReport(r);
                    int clientTick = rec.Digest.SimTick;
                    UpdatePeerSimTick(senderId, clientTick);
                    if (!_clientTickDigests.TryGetValue(clientTick, out var byPeer))
                        _clientTickDigests[clientTick] = byPeer = new Dictionary<byte, TickDigestRecord>();
                    byPeer[senderId] = rec;
                    if (EnableAsyncPosAlign && rec.OwnedUnits != null && rec.OwnedUnits.Count > 0)
                    {
                        _incomingReverseAlignQueue.Enqueue(new PendingReverseAlignApply
                        {
                            Generation = _asyncGeneration,
                            SenderPlayerId = senderId,
                            Tick = clientTick,
                            Units = rec.OwnedUnits
                        });
                    }
                    VerifyTickChecksum(clientTick);
                    break;
                }

                case PacketType.StateChecksumDetailRequest:
                {
                    if (Transport.IsHost || !IsInSyncedLevel || IsSnapshotReloadOrBarrierInProgress) break;
                    int reqTick = r.ReadInt32();
                    _clientEpochDetails.TryGetValue(reqTick, out var entry);
                    Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.StateChecksumDetailResponse, w =>
                    {
                        WriteStage2DetailResponse(w, reqTick, entry);
                    });
                    break;
                }

                case PacketType.StateChecksumDetailResponse:
                {
                    if (!Transport.IsHost || !IsInSyncedLevel || IsSnapshotReloadOrBarrierInProgress) break;
                    MergeStage2DetailResponse(r, out int mergedTick, senderId);
                    VerifyTickChecksum(mergedTick);
                    break;
                }

                case PacketType.ManualResyncRequest:
                {
                    if (!Transport.IsHost || !IsInSyncedLevel || IsSnapshotReloadOrBarrierInProgress) break;
                    if (GameBridge.IsLevelEnded())
                    {
                        GameBridge.ShowTopBanner(Loc.T("sync.manual_ended"), Color.Orange, 1600);
                        break;
                    }
                    if (IsAnySnapshotSyncActive)
                    {
                        GameBridge.ShowTopBanner(Loc.T("sync.manual_busy"), Color.Gold, 1600);
                        break;
                    }

                    double nowReq = DXHelper_Environment.Ticks;
                    double peerLastReq = GetPeerTimestamp(_peerLastManualResyncRequestTicks, senderId);
                    if (nowReq - peerLastReq < ManualResyncCooldownMs && nowReq >= peerLastReq)
                    {
                        GameBridge.ShowTopBanner(Loc.T("sync.manual_cooldown"), Color.Gold, 1400);
                        break;
                    }
                    _peerLastManualResyncRequestTicks[senderId] = nowReq;
                    _lastAutoResyncTicks = nowReq;
                    ResetTieredResyncState();
                    ModLogger.WarnImmediate($"[CoopSessionManager] Manual resync requested by Client P{senderId}.");
                    GameBridge.ShowTopBanner(Loc.F("sync.manual_peer_req", senderId), Color.Cyan, 3000);
                    RequestSnapshotBroadcast();
                    break;
                }

                case PacketType.PosDriftSyncChunk:
                {
                    if (Transport.IsHost) break;
                    OnPosDriftSyncChunkReceived(r);
                    break;
                }

                case PacketType.ZombieMidpointSync:
                {
                    if (Transport.IsHost || !IsInSyncedLevel) break;
                    ZombieMidpointCanceller.OnClientPacketReceived(r);
                    break;
                }

                case PacketType.PosDriftStatsReport:
                {
                    if (!Transport.IsHost || !IsInSyncedLevel || IsSnapshotReloadOrBarrierInProgress) break;
                    int pTick = r.ReadInt32();
                    bool wasApplied = r.ReadBoolean();
                    int appliedCount = r.ReadInt32();
                    int comparedCount = r.ReadInt32();
                    int drifted001 = r.ReadInt32();
                    int drifted01 = r.ReadInt32();
                    int drifted1 = r.ReadInt32();
                    int drifted5 = r.ReadInt32();
                    float maxDelta = r.ReadSingle();
                    float rmsDelta = r.ReadSingle();
                    bool exceededThreshold = r.ReadBoolean();
                    string maxType = r.ReadString();
                    int lifeDiffCount = r.ReadInt32();
                    int lifeApplied = r.ReadInt32();
                    int killsApplied = r.ReadInt32();
                    int missingOnHost = r.ReadInt32();
                    int missingOnClient = r.ReadInt32();
                    bool hasExplicitAck = r.BaseStream.Position + 4 <= r.BaseStream.Length;
                    int explicitAckSeq = hasExplicitAck ? r.ReadInt32() : 0;

                    lock (_driftBaselineLock)
                    {
                        if (hasExplicitAck && explicitAckSeq < 0)
                        {
                            _hostAckedBaselineByPeer.Remove(senderId);
                            var rmAll = new List<int>();
                            foreach (var k in _hostPendingBaselinesBySeq.Keys)
                                if (_hostPendingBaselinesBySeq[k].PeerId == senderId) rmAll.Add(k);
                            for (int ri = 0; ri < rmAll.Count; ri++) _hostPendingBaselinesBySeq.Remove(rmAll[ri]);
                        }
                        else
                        {
                            int ackSeq = 0;
                            if (hasExplicitAck && explicitAckSeq > 0)
                            {
                                if (_hostPendingBaselinesBySeq.TryGetValue(explicitAckSeq, out var exact) && exact.PeerId == senderId)
                                    ackSeq = explicitAckSeq;
                            }
                            else
                            {
                                foreach (var kvp in _hostPendingBaselinesBySeq)
                                {
                                    if (kvp.Value.PeerId == senderId && kvp.Value.Tick == pTick && kvp.Value.Seq > ackSeq)
                                        ackSeq = kvp.Value.Seq;
                                }
                            }
                            if (ackSeq > 0 && _hostPendingBaselinesBySeq.TryGetValue(ackSeq, out var confirmed))
                            {
                                _hostAckedBaselineByPeer[senderId] = (confirmed.Seq, confirmed.Samples);
                                var rm = new List<int>();
                                foreach (var k in _hostPendingBaselinesBySeq.Keys)
                                    if (_hostPendingBaselinesBySeq[k].PeerId == senderId && k <= ackSeq) rm.Add(k);
                                for (int ri = 0; ri < rm.Count; ri++) _hostPendingBaselinesBySeq.Remove(rm[ri]);
                            }
                        }
                    }

                    List<ulong> favorKillIds = null;
                    List<ZombieFavorKeepFarFix> favorKeepFar = null;
                    int idTypeCollisions = 0;
                    int suspectedIdShiftCount = 0;
                    bool hasNearPlayerMetrics = false;
                    int nearPlayerCompared = 0;
                    int nearPlayerDrifted5 = 0;
                    int nearPlayerDrifted2 = 0;
                    float nearPlayerRms = 0f;
                    int missingNonZombieOnClient = 0;
                    byte unalignedBossCount = 0;
                    byte structInfAligned = 0;
                    if (r.BaseStream.Position + 2 <= r.BaseStream.Length)
                    {
                        ushort fkCount = r.ReadUInt16();
                        if (fkCount > 0)
                        {
                            int take = Math.Min((int)fkCount, MaxFavorKillsPerEpoch);
                            favorKillIds = new List<ulong>(take);
                            for (int fi = 0; fi < fkCount && r.BaseStream.Position + 8 <= r.BaseStream.Length; fi++)
                            {
                                ulong fid = r.ReadUInt64();
                                if (fi < MaxFavorKillsPerEpoch) favorKillIds.Add(fid);
                            }
                        }
                        if (r.BaseStream.Position + 2 <= r.BaseStream.Length)
                        {
                            ushort fpCount = r.ReadUInt16();
                            if (fpCount > 0)
                            {
                                favorKeepFar = new List<ZombieFavorKeepFarFix>(Math.Min((int)fpCount, MaxFavorKeepFarPerEpoch));
                                for (int fi = 0; fi < fpCount && r.BaseStream.Position + 16 <= r.BaseStream.Length; fi++)
                                {
                                    ulong pid = r.ReadUInt64();
                                    float px = r.ReadSingle();
                                    float py = r.ReadSingle();
                                    if (fi < MaxFavorKeepFarPerEpoch)
                                        favorKeepFar.Add(new ZombieFavorKeepFarFix { Id = pid, X = px, Y = py });
                                }
                            }
                        }
                        if (r.BaseStream.Position + 8 <= r.BaseStream.Length)
                        {
                            idTypeCollisions = r.ReadInt32();
                            suspectedIdShiftCount = r.ReadInt32();
                        }
                        if (r.BaseStream.Position + 17 <= r.BaseStream.Length)
                        {
                            hasNearPlayerMetrics = true;
                            nearPlayerCompared = r.ReadInt32();
                            nearPlayerDrifted5 = r.ReadInt32();
                            nearPlayerRms = r.ReadSingle();
                            missingNonZombieOnClient = r.ReadInt32();
                            unalignedBossCount = r.ReadByte();
                        }
                        if (r.BaseStream.Position < r.BaseStream.Length)
                        {
                            structInfAligned = r.ReadByte();
                        }
                        if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
                        {
                            nearPlayerDrifted2 = r.ReadInt32();
                        }
                    }

                    // Baseline-only ACK/NACK reports (from cache-miss or corrupt-baseline skip) must not mutate streak counters.
                    if (hasExplicitAck && comparedCount == 0 && lifeDiffCount == 0 && missingOnClient == 0 && missingOnHost == 0
                        && !exceededThreshold && idTypeCollisions == 0 && suspectedIdShiftCount == 0 && structInfAligned == 0)
                        break;

                    if ((favorKillIds != null && favorKillIds.Count > 0) || (favorKeepFar != null && favorKeepFar.Count > 0))
                    {
                        _incomingZombieFavorAlignQueue.Enqueue(new PendingZombieFavorAlign
                        {
                            Generation = _asyncGeneration,
                            Tick = pTick,
                            SenderPlayerId = senderId,
                            KillZombieIds = favorKillIds,
                            KeepFarFixes = favorKeepFar
                        });
                    }

                    // In pure-lockstep mode (!EnableAsyncPosAlign && !IsStrictMode), dry-run PosDriftSync probes
                    // are sent solely when ModLogger.IsVerbose is enabled. Log diagnostics only so verbose logging
                    // can never alter resync streaks or trigger reloads absent in normal gameplay.
                    if (!EnableAsyncPosAlign && !IsStrictMode && !wasApplied)
                    {
                        string nearSuffixDiag = hasNearPlayerMetrics
                            ? $" Near(d2={nearPlayerDrifted2},d5={nearPlayerDrifted5},rms={nearPlayerRms:F2},nonZMiss={missingNonZombieOnClient})"
                            : string.Empty;
                        ModLogger.Info(
                            $"[PosDriftStats] (diag-only) Client({senderId}) Tick={pTick} Applied=False(0/{comparedCount}) " +
                            $"Drifted(>0.001={drifted001}, >0.01={drifted01}, >0.1={drifted1}, >0.5={drifted5}) " +
                            $"MaxDelta={maxDelta:F4} RmsDelta={rmsDelta:F4} Type={maxType} LifeDiff={lifeDiffCount} " +
                            $"MissingOnHost={missingOnHost} MissingOnClient={missingOnClient}{nearSuffixDiag}");
                        break;
                    }

                    var peerState = GetOrCreatePeerDesyncState(senderId);

                    // L1 vs L2/L3: deep-fog wilderness zombies (>32 cells from any player unit/building)
                    // are absorbed asynchronously; near-player drift uses un-diluted counts (>2.0 and >0.5 cells)
                    // so stationary non-drifted entities can never mask widespread combat divergence via RMS dilution.
                    bool widePosDrift;
                    if (!IsStrictMode && hasNearPlayerMetrics)
                    {
                        widePosDrift = EvaluateWideNearPosDrift(
                            nearPlayerCompared,
                            nearPlayerDrifted5,
                            nearPlayerDrifted2,
                            nearPlayerRms,
                            lifeDiffCount,
                            missingNonZombieOnClient);
                    }
                    else
                    {
                        int minWideDrifted5 = Math.Max(40, comparedCount / 100);
                        widePosDrift = rmsDelta >= 2.5f && drifted5 >= minWideDrifted5;
                    }
                    bool significantPosExceed = exceededThreshold && (drifted5 >= 10 || drifted1 >= 25);
                    bool countsAsPosExceed = IsStrictMode ? (significantPosExceed || widePosDrift) : widePosDrift;
                    if (countsAsPosExceed)
                        peerState.ConsecutivePosExceeded++;
                    else
                        peerState.ConsecutivePosExceeded = 0;

                    int liveAggroForThreshold = _hostTickDigests.TryGetValue(pTick, out var hRecThreshold)
                        ? hRecThreshold.Digest.AggroZombieCount
                        : 0;
                    bool isHeavySwarmNow = !IsStrictMode && IsHeavyActiveSwarmForReloadDeferral(liveAggroForThreshold);
                    int severeNearPosThreshold = ComputeSevereNearPosL3Threshold(nearPlayerCompared, missingNonZombieOnClient, isHeavySwarmNow);
                    int severeNearPosRequiredStreak = ComputeSevereNearPosL3RequiredStreak(isHeavySwarmNow);

                    if (hasNearPlayerMetrics && nearPlayerDrifted2 >= severeNearPosThreshold)
                        peerState.ConsecutiveSevereNearPosDrift++;
                    else
                        peerState.ConsecutiveSevereNearPosDrift = 0;

                    bool substantiveMissingEntity = hasNearPlayerMetrics
                        ? (missingNonZombieOnClient >= 6 || missingOnClient >= 80 || missingOnHost >= 80)
                        : (missingOnClient >= 10 || missingOnHost >= 20);
                    if (substantiveMissingEntity)
                        peerState.ConsecutiveMissingOnClient++;
                    else
                        peerState.ConsecutiveMissingOnClient = 0;

                    if ((missingOnClient + missingOnHost) >= SevereParallelBattlefieldMissing)
                        peerState.ConsecutiveSevereMissingBattlefield++;
                    else
                        peerState.ConsecutiveSevereMissingBattlefield = 0;

                    if (unalignedBossCount > 0)
                        peerState.ConsecutiveUnalignedBoss++;
                    else
                        peerState.ConsecutiveUnalignedBoss = 0;

                    if (structInfAligned >= 2)
                        peerState.ConsecutiveInfectionCascade++;
                    else
                        peerState.ConsecutiveInfectionCascade = 0;

                    if (structInfAligned >= SevereInfectionL3PerEpoch)
                        peerState.ConsecutiveSevereInfectionCascade++;
                    else
                        peerState.ConsecutiveSevereInfectionCascade = 0;

                    int shiftCollisionMin = Math.Max(16, comparedCount / 80);
                    bool severeIdCollision = idTypeCollisions > MaxIsolatedTypeCollisions || suspectedIdShiftCount >= shiftCollisionMin;
                    if (severeIdCollision)
                    {
                        peerState.ConsecutiveIdCollisions++;
                        peerState.ConsecutiveMildIdCollisions = 0;
                    }
                    else
                    {
                        peerState.ConsecutiveIdCollisions = 0;
                        if (idTypeCollisions > 0)
                            peerState.ConsecutiveMildIdCollisions++;
                        else
                            peerState.ConsecutiveMildIdCollisions = 0;
                    }

                    peerState.LastClientMissingOnClient = missingOnClient;
                    peerState.LastClientMissingOnHost = missingOnHost;

                    double statsNow = DXHelper_Environment.Ticks;
                    bool notablePosDrift = killsApplied > 0 || lifeApplied > 0
                        || missingOnClient >= 5 || missingOnHost >= 5
                        || maxDelta >= 2.0f || exceededThreshold || severeIdCollision
                        || peerState.ConsecutiveMissingOnClient > 0 || peerState.ConsecutivePosExceeded > 0
                        || ModLogger.IsVerbose;
                    if (notablePosDrift || statsNow < _lastPosDriftStatsLogMs || (statsNow - _lastPosDriftStatsLogMs) >= PosAlignLogIntervalMs)
                    {
                        _lastPosDriftStatsLogMs = statsNow;
                        string idColSuffix = (idTypeCollisions > 0 || suspectedIdShiftCount > 0)
                            ? $" IdCol={idTypeCollisions}/{suspectedIdShiftCount}(s={peerState.ConsecutiveIdCollisions}/{peerState.ConsecutiveMildIdCollisions})"
                            : string.Empty;
                        string nearSuffix = hasNearPlayerMetrics
                            ? $" Near(d2={nearPlayerDrifted2},d5={nearPlayerDrifted5},rms={nearPlayerRms:F2},nonZMiss={missingNonZombieOnClient})"
                            : string.Empty;
                        ModLogger.Info(
                            $"[PosDriftStats] Client({senderId}) Tick={pTick} Applied={wasApplied}({appliedCount}/{comparedCount}) " +
                            $"Drifted(>0.001={drifted001}, >0.01={drifted01}, >0.1={drifted1}, >0.5={drifted5}) " +
                            $"MaxDelta={maxDelta:F4} RmsDelta={rmsDelta:F4} Type={maxType} Exceeded={exceededThreshold} Streak={peerState.ConsecutivePosExceeded} " +
                            $"LifeDiff={lifeDiffCount} LifeFix={lifeApplied} Kills={killsApplied} MissingOnHost={missingOnHost} MissingOnClient={missingOnClient} MissingStreak={peerState.ConsecutiveMissingOnClient}{idColSuffix}{nearSuffix}");
                    }

                    // L3: Severe table corruption, severe building infection cascade, or large-scale parallel battlefield penetrates cooldown.
                    bool triggerStructuralL3 = !IsStrictMode && (
                        peerState.ConsecutiveIdCollisions >= IdCollisionReloadStreak
                        || peerState.ConsecutiveSevereInfectionCascade >= InfectionCascadeReloadStreak
                        || (structInfAligned >= SevereInfectionCascadePerEpoch && peerState.ConsecutiveInfectionCascade >= 2)
                        || peerState.ConsecutiveSevereMissingBattlefield >= SevereParallelBattlefieldStreak);
                    bool triggerSevereNearPosL3 = !IsStrictMode && peerState.ConsecutiveSevereNearPosDrift >= severeNearPosRequiredStreak;
                    bool triggerL3StatsResync = triggerStructuralL3 || triggerSevereNearPosL3;

                    // L2: Bidirectional missing entities, moderate infection cascade, near-player drift, unaligned Boss, or sustained mild ID collision.
                    bool triggerMissingResync = !IsStrictMode && peerState.ConsecutiveMissingOnClient >= MissingEntityReloadStreak;
                    bool triggerInfectionCascadeResync = !IsStrictMode && peerState.ConsecutiveInfectionCascade >= InfectionCascadeReloadStreak;
                    bool triggerPosResync = IsStrictMode
                        ? (widePosDrift || peerState.ConsecutivePosExceeded >= 3)
                        : (peerState.ConsecutivePosExceeded >= WidePosReloadStreak);
                    bool triggerBossResync = !IsStrictMode && peerState.ConsecutiveUnalignedBoss >= 3;
                    bool triggerMildIdColResync = !IsStrictMode && peerState.ConsecutiveMildIdCollisions >= MildIdCollisionReloadStreak;

                    if (!IsAnySnapshotSyncActive)
                    {
                        double now = DXHelper_Environment.Ticks;
                        int liveAggro = liveAggroForThreshold;
                        if (triggerL3StatsResync)
                        {
                            string l3Reason = peerState.ConsecutiveIdCollisions >= IdCollisionReloadStreak
                                ? $"IdCollision(typeCol={idTypeCollisions},shifted={suspectedIdShiftCount})"
                                : (peerState.ConsecutiveSevereInfectionCascade >= InfectionCascadeReloadStreak
                                    || (structInfAligned >= SevereInfectionCascadePerEpoch && peerState.ConsecutiveInfectionCascade >= 2))
                                    ? $"SevereInfectionCascade(inf={structInfAligned},streak={peerState.ConsecutiveInfectionCascade})"
                                    : peerState.ConsecutiveSevereMissingBattlefield >= SevereParallelBattlefieldStreak
                                        ? $"ParallelBattlefield(missC={missingOnClient},missH={missingOnHost})"
                                        : $"SevereNearPosDrift(nearD2={nearPlayerDrifted2},thr={severeNearPosThreshold})";
                            bool purePosOnlyL3 = !triggerStructuralL3 && triggerSevereNearPosL3;
                            double requiredL3CooldownMs = ComputeL3ResyncCooldownMs(purePosOnlyL3, isHeavySwarmNow);
                            if (EnableAutoResync && (now - _lastAutoResyncTicks >= requiredL3CooldownMs))
                            {
                                _lastAutoResyncTicks = now;
                                ResetTieredResyncState();
                                ModLogger.WarnImmediate($"[CoopSessionManager] L3 Hard Auto-resync triggered for Client({senderId}) at Tick {pTick}: {l3Reason}.");
                                RequestSnapshotBroadcast();
                            }
                            else if (!EnableAutoResync || purePosOnlyL3)
                            {
                                EmitManualResyncAdvisoryBanner($"l3:{l3Reason}");
                            }
                        }
                        else if (triggerMissingResync || triggerInfectionCascadeResync || triggerPosResync || triggerBossResync || triggerMildIdColResync)
                        {
                            double requiredCooldown = (triggerMissingResync || triggerInfectionCascadeResync || triggerMildIdColResync)
                                ? StructuralResyncCooldownMs
                                : AutoResyncCooldownMs;
                            bool deferSoftReload = (!IsStrictMode && IsHeavyActiveSwarmForReloadDeferral(liveAggro))
                                || !EnableAutoResync
                                || (now - _lastAutoResyncTicks < requiredCooldown);
                            if (deferSoftReload)
                            {
                                string tag = triggerBossResync
                                    ? $"unalignedBoss({senderId})"
                                    : triggerInfectionCascadeResync
                                        ? $"infectionCascade({senderId},inf={structInfAligned})"
                                        : triggerMildIdColResync
                                            ? $"mildIdCol({senderId},col={idTypeCollisions})"
                                            : (triggerMissingResync ? $"missingEntity({senderId},c={missingOnClient},h={missingOnHost})" : $"nearPlayerPosDrift({senderId},d2={nearPlayerDrifted2})");
                                EmitManualResyncAdvisoryBanner(tag);
                            }
                            else
                            {
                                _lastAutoResyncTicks = now;
                                ResetTieredResyncState();
                                if (triggerInfectionCascadeResync)
                                    ModLogger.WarnImmediate($"[CoopSessionManager] L2 Auto-resync triggered after InfectionCascade({senderId}) at Tick {pTick} (structInfAligned={structInfAligned}, streak={peerState.ConsecutiveInfectionCascade}).");
                                else if (triggerBossResync)
                                    ModLogger.WarnImmediate($"[CoopSessionManager] L2 Auto-resync triggered after UnalignedBoss({senderId}) at Tick {pTick} (bosses={unalignedBossCount}).");
                                else if (triggerMildIdColResync)
                                    ModLogger.WarnImmediate($"[CoopSessionManager] L2 Auto-resync triggered after MildIdCollision({senderId}) at Tick {pTick} (typeCol={idTypeCollisions}).");
                                else if (triggerMissingResync)
                                    ModLogger.WarnImmediate($"[CoopSessionManager] L2 Auto-resync triggered after MissingEntities({senderId}) at Tick {pTick} (MissingNonZ={missingNonZombieOnClient}, MissingOnClient={missingOnClient}, MissingOnHost={missingOnHost}).");
                                else
                                    ModLogger.WarnImmediate($"[CoopSessionManager] L2 Auto-resync triggered after PosDrift({senderId}) at Tick {pTick} (MaxDelta={maxDelta:F4}, NearD2={nearPlayerDrifted2}, NearD5={nearPlayerDrifted5}).");
                                RequestSnapshotBroadcast();
                            }
                        }
                    }
                    break;
                }

                case PacketType.AllyCursorAndCamera:
                {
                    byte hdr = r.ReadByte();
                    bool isCompact = (hdr & 0x80) != 0;
                    byte pid = (byte)(hdr & 0x7F);
                    if (pid == CommandInterceptor.LocalPlayerId) break;

                    PointF mouseWorld;
                    RectangleF camWorld;
                    int peerTick = 0;
                    bool hasPeerTick = false;
                    if (isCompact)
                    {
                        mouseWorld = new PointF(DequantizeCursorCoord(r.ReadUInt16()), DequantizeCursorCoord(r.ReadUInt16()));
                        camWorld = new RectangleF(
                            DequantizeCursorCoord(r.ReadUInt16()),
                            DequantizeCursorCoord(r.ReadUInt16()),
                            DequantizeCursorCoord(r.ReadUInt16()),
                            DequantizeCursorCoord(r.ReadUInt16()));
                        if (r.BaseStream.Position < r.BaseStream.Length)
                        {
                            peerTick = (int)NetCommand.ReadVarUInt32(r);
                            hasPeerTick = true;
                        }
                    }
                    else
                    {
                        mouseWorld = new PointF(r.ReadSingle(), r.ReadSingle());
                        camWorld = new RectangleF(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                        if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
                        {
                            peerTick = r.ReadInt32();
                            hasPeerTick = true;
                        }
                    }

                    var state = new AllyVisualState
                    {
                        PlayerId = pid,
                        MouseWorldPosition = mouseWorld,
                        CameraWorldArea = camWorld,
                        LastUpdatedUtc = DateTime.UtcNow
                    };
                    AllyStates[pid] = state;

                    if (Transport.IsHost && hasPeerTick)
                        UpdatePeerSimTick(senderId, peerTick);

                    // If Host, relay to other clients in 3-player session
                    if (Transport.IsHost && Transport.ConnectedPeers.Count > 2)
                    {
                        Transport.Broadcast(SendChannel.UnreliableSequenced, PacketType.AllyCursorAndCamera, w =>
                        {
                            if (_useCompactWireProtocol)
                            {
                                w.Write((byte)(state.PlayerId | 0x80));
                                w.Write(QuantizeCursorCoord(state.MouseWorldPosition.X));
                                w.Write(QuantizeCursorCoord(state.MouseWorldPosition.Y));
                                w.Write(QuantizeCursorCoord(state.CameraWorldArea.X));
                                w.Write(QuantizeCursorCoord(state.CameraWorldArea.Y));
                                w.Write(QuantizeCursorCoord(state.CameraWorldArea.Width));
                                w.Write(QuantizeCursorCoord(state.CameraWorldArea.Height));
                            }
                            else
                            {
                                w.Write(state.PlayerId);
                                w.Write(state.MouseWorldPosition.X);
                                w.Write(state.MouseWorldPosition.Y);
                                w.Write(state.CameraWorldArea.X);
                                w.Write(state.CameraWorldArea.Y);
                                w.Write(state.CameraWorldArea.Width);
                                w.Write(state.CameraWorldArea.Height);
                            }
                        });
                    }
                    break;
                }

                case PacketType.FactionUnitPosSync:
                {
                    if (!IsControllerUnitPosSyncActive || LockstepClock.LoadingLevel || IsSnapshotReloadOrBarrierInProgress) break;
                    byte wireOwner = r.ReadByte();
                    int wireEpoch = r.ReadInt32();
                    int msgTick = r.ReadInt32();
                    ushort count = r.ReadUInt16();
                    int expectedEpoch = _syncedBarrierEpochTick;
                    if (expectedEpoch < 0 || wireEpoch != expectedEpoch || count == 0 || count > MaxFactionUnitsPerSync) break;

                    var units = new List<FactionUnitPosEntry>(count);
                    for (int i = 0; i < count; i++)
                    {
                        units.Add(new FactionUnitPosEntry
                        {
                            Id = r.ReadUInt64(),
                            X = r.ReadSingle(),
                            Y = r.ReadSingle()
                        });
                    }

                    int localGen = _asyncGeneration;
                    byte localPid = CommandInterceptor.LocalPlayerId;
                    if (Transport.IsHost)
                    {
                        byte senderSlot = GetFactionSlotForTransportId(senderId);
                        if (senderSlot < 1 || senderSlot > 3) senderSlot = wireOwner;
                        if (senderSlot <= 1 || (IsMultiFactionActive && FactionOwnershipTracker.IsExiled(senderSlot))) break;

                        _incomingFactionUnitPosQueue.Enqueue(new PendingFactionUnitPosSync
                        {
                            Generation = localGen,
                            AuthoritativeOwner = senderSlot,
                            Tick = msgTick,
                            Units = units
                        });

                        var peers = Transport.ConnectedPeers;
                        if (peers != null)
                        {
                            for (int pi = 0; pi < peers.Count; pi++)
                            {
                                var p = peers[pi];
                                if (p == null || p.PlayerId <= 1 || p.PlayerId == senderId) continue;
                                Transport.SendToPeer(p.PlayerId, SendChannel.ReliableOrdered, PacketType.FactionUnitPosSync, w =>
                                {
                                    WriteFactionUnitPosPayload(w, senderSlot, wireEpoch, msgTick, units);
                                });
                            }
                        }
                    }
                    else
                    {
                        if (wireOwner != localPid && wireOwner >= 1 && wireOwner <= 3)
                        {
                            _incomingFactionUnitPosQueue.Enqueue(new PendingFactionUnitPosSync
                            {
                                Generation = localGen,
                                AuthoritativeOwner = wireOwner,
                                Tick = msgTick,
                                Units = units
                            });
                        }
                    }
                    break;
                }

                case PacketType.ClientZombieKill:
                {
                    if (!IsDirectZombieKillSyncActive || LockstepClock.LoadingLevel || IsSnapshotReloadOrBarrierInProgress) break;
                    int wireEpoch = r.ReadInt32();
                    byte wireSlot = r.ReadByte();
                    int killTick = r.ReadInt32();
                    ushort count = r.ReadUInt16();
                    int expectedEpoch = _syncedBarrierEpochTick;
                    if (expectedEpoch < 0 || wireEpoch != expectedEpoch || count == 0 || count > MaxDirectZombieKillBatch * 4) break;

                    var ids = new List<ulong>(count);
                    for (int i = 0; i < count; i++)
                        ids.Add(r.ReadUInt64());

                    int localGen = _asyncGeneration;
                    if (Transport.IsHost)
                    {
                        byte senderSlot = GetFactionSlotForTransportId(senderId);
                        if (senderSlot < 1 || senderSlot > 3) senderSlot = wireSlot;
                        _incomingClientZombieKillQueue.Enqueue(new PendingClientZombieKill
                        {
                            Generation = localGen,
                            SenderSlot = senderSlot,
                            KillTick = killTick,
                            ZombieIds = ids
                        });

                        var peers = Transport.ConnectedPeers;
                        if (peers != null)
                        {
                            for (int pi = 0; pi < peers.Count; pi++)
                            {
                                var p = peers[pi];
                                if (p == null || p.PlayerId <= 1 || p.PlayerId == senderId) continue;
                                Transport.SendToPeer(p.PlayerId, SendChannel.ReliableOrdered, PacketType.ClientZombieKill, w =>
                                {
                                    WriteClientZombieKillPayload(w, wireEpoch, senderSlot, killTick, ids);
                                });
                            }
                        }
                    }
                    else
                    {
                        byte localPid = CommandInterceptor.LocalPlayerId;
                        if (wireSlot != localPid)
                        {
                            _incomingClientZombieKillQueue.Enqueue(new PendingClientZombieKill
                            {
                                Generation = localGen,
                                SenderSlot = wireSlot,
                                KillTick = killTick,
                                ZombieIds = ids
                            });
                        }
                    }
                    break;
                }

                case PacketType.HostBossFastSync:
                {
                    if (Transport.IsHost || !EnableAsyncPosAlign || IsStrictMode || !IsInSyncedLevel || LockstepClock.LoadingLevel || IsSnapshotReloadOrBarrierInProgress) break;
                    int wireEpoch = r.ReadInt32();
                    int msgTick = r.ReadInt32();
                    byte count = r.ReadByte();
                    int expectedEpoch = _syncedBarrierEpochTick;
                    if (expectedEpoch < 0 || wireEpoch != expectedEpoch || count == 0 || count > MaxBossFastSyncEntries) break;

                    var bosses = new List<BossFastSyncEntry>(count);
                    for (int i = 0; i < count; i++)
                    {
                        ulong id = r.ReadUInt64();
                        float x = r.ReadSingle();
                        float y = r.ReadSingle();
                        int life = r.ReadInt32();
                        byte flags = r.ReadByte();
                        ulong tgtId = (flags & 2) != 0 ? r.ReadUInt64() : 0UL;
                        float mx = float.NaN, my = float.NaN;
                        if ((flags & 4) != 0) { mx = r.ReadSingle(); my = float.NaN; my = r.ReadSingle(); }
                        bosses.Add(new BossFastSyncEntry
                        {
                            Id = id,
                            X = x,
                            Y = y,
                            Life = life,
                            IsAlerted = (flags & 1) != 0,
                            TargetEntityId = tgtId,
                            MoveX = mx,
                            MoveY = my
                        });
                    }
                    _incomingHostBossSyncQueue.Enqueue(new PendingHostBossFastSync
                    {
                        Generation = _asyncGeneration,
                        Tick = msgTick,
                        Bosses = bosses
                    });
                    break;
                }

                case PacketType.L2ManualResyncAdvisory:
                {
                    if (Transport.IsHost) break;
                    string reasonTag = r.ReadString();
                    ShowLocalL2ManualAdvisoryBanner(reasonTag, fromHostBroadcast: true);
                    break;
                }

                case PacketType.WorldSpawnTriggerNotify:
                {
                    if (!Transport.IsHost) break;
                    int wireEpoch = r.ReadInt32();
                    byte rawKind = r.ReadByte();
                    ulong entId = r.ReadUInt64();
                    short cx = r.ReadInt16();
                    short cy = r.ReadInt16();
                    if (_syncedBarrierEpochTick < 0 || wireEpoch != _syncedBarrierEpochTick || entId == 0UL)
                        break;
                    _incomingWorldTriggerQueue.Enqueue(new PendingWorldTriggerNotify
                    {
                        Generation = _asyncGeneration,
                        Kind = (Patches.WorldTriggerNotifyKind)rawKind,
                        EntityId = entId,
                        CellX = cx,
                        CellY = cy
                    });
                    break;
                }

                case PacketType.CampaignHubSnapshot:
                    CampaignHubSyncManager.HandleCampaignHubSnapshotPacket(senderId, r);
                    break;

                case PacketType.CampaignHubAction:
                    CampaignHubSyncManager.HandleCampaignHubActionPacket(senderId, r);
                    break;

                case PacketType.CampaignHubCamera:
                    CampaignHubSyncManager.HandleCampaignHubCameraPacket(senderId, r);
                    break;

                case PacketType.CustomLevelAssetBundle:
                    CustomLevelAssetSync.HandleAssetBundlePacket(senderId, r);
                    break;

                case PacketType.CustomLevelAssetChunk:
                    CustomLevelAssetSync.HandleAssetChunkPacket(senderId, r);
                    break;

                case PacketType.CustomLevelAssetPreflight:
                    CustomLevelAssetSync.HandlePreflightPacket(senderId, r);
                    break;

                case PacketType.TacticalPing:
                {
                    byte pid = r.ReadByte();
                    int cellX = r.ReadInt32();
                    int cellY = r.ReadInt32();
                    string label = r.ReadString();
                    if (Transport != null && pid == CommandInterceptor.LocalPlayerId) break;

                    AllyOverlayRenderer.TriggerMinimapAndGroundPing(pid, new Point(cellX, cellY), label);

                    // If Host, relay to other clients in 3-player session
                    if (Transport != null && Transport.IsHost && Transport.ConnectedPeers.Count > 2)
                    {
                        Transport.Broadcast(SendChannel.ReliableCommand, PacketType.TacticalPing, w =>
                        {
                            w.Write(pid);
                            w.Write(cellX);
                            w.Write(cellY);
                            w.Write(label);
                        });
                    }
                    break;
                }

                case PacketType.RttPing:
                {
                    if (Transport == null || Transport.IsHost) break;
                    uint seq = r.ReadUInt32();
                    long hostTs = r.ReadInt64();
                    if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
                    {
                        float hostRtt = r.ReadSingle();
                        if (hostRtt >= 0f && hostRtt < 5000f)
                            CurrentSmoothedRttMs = hostRtt;
                    }
                    if (r.BaseStream.Position + 2 <= r.BaseStream.Length)
                    {
                        byte hostInputDelay = r.ReadByte();
                        byte linkCount = r.ReadByte();
                        if (!IsInSyncedLevel && hostInputDelay >= MinInputDelayTicks && hostInputDelay <= MaxInputDelayTicks)
                            InputDelayTicks = hostInputDelay;

                        _syncedRoomPeerLinks.Clear();
                        for (int i = 0; i < linkCount && r.BaseStream.Position < r.BaseStream.Length; i++)
                        {
                            byte pid = r.ReadByte();
                            string path = r.ReadString();
                            float rawRtt = r.ReadSingle();
                            double est = ComputeEstimatedActualDelayMs(rawRtt, InputDelayTicks, linkCount);
                            _syncedRoomPeerLinks[pid] = new RoomPeerLinkSnapshot
                            {
                                PlayerId = pid,
                                PathSummary = path,
                                RawRttMs = rawRtt,
                                EstimatedActualDelayMs = est
                            };
                            if (pid == Transport.LocalPlayerId && rawRtt >= 0f && rawRtt < 5000f)
                            {
                                LocalRttToHostMs = rawRtt;
                                (UnwrapTransport() as SteamP2PTransport)?.NotifyPeerLiveRttSample(1, rawRtt);
                            }
                        }
                        if (r.BaseStream.Position < r.BaseStream.Length)
                        {
                            byte bulkCount = r.ReadByte();
                            for (int i = 0; i < bulkCount && r.BaseStream.Position < r.BaseStream.Length; i++)
                            {
                                byte pid = r.ReadByte();
                                string bulkPath = r.ReadString();
                                uint bulkKbps = r.ReadUInt32();
                                if (_syncedRoomPeerLinks.TryGetValue(pid, out var existing))
                                {
                                    existing.BulkPathSummary = bulkPath;
                                    existing.BulkKbps = bulkKbps;
                                }
                            }
                            if (r.BaseStream.Position + 2 <= r.BaseStream.Length)
                            {
                                _syncedRoomBottleneckPid = r.ReadByte();
                                _syncedRoomBottleneckKind = r.ReadByte();
                            }
                        }
                    }
                    DeterministicSandboxPatches.GetPerfMetrics(out double localMspt, out _);
                    double localFrameMs = DeterministicSandboxPatches.DiagAvgFrameMs;
                    ushort encMsptX10 = (ushort)Math.Min(60000, Math.Max(0, (int)Math.Round(localMspt * 10.0)));
                    ushort encFrameX10 = (ushort)Math.Min(60000, Math.Max(0, (int)Math.Round(localFrameMs * 10.0)));
                    Transport.SendToPeer(1, SendChannel.UnreliableSequenced, PacketType.RttPong, w =>
                    {
                        w.Write(seq);
                        w.Write(hostTs);
                        w.Write(DXGame.Current?.IAIterationInt ?? 0);
                        w.Write(encMsptX10);
                        w.Write(encFrameX10);
                    });
                    break;
                }

                case PacketType.RttPong:
                {
                    if (Transport == null || !Transport.IsHost) break;
                    uint seq = r.ReadUInt32();
                    long hostTs = r.ReadInt64();
                    if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
                    {
                        int clientTick = r.ReadInt32();
                        UpdatePeerSimTick(senderId, clientTick);
                    }
                    if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
                    {
                        double cMspt = r.ReadUInt16() * 0.1;
                        double cFrame = r.ReadUInt16() * 0.1;
                        if (cMspt >= 0.0 && cMspt <= 2000.0)
                        {
                            _peerSmoothedMsptMs[senderId] = _peerSmoothedMsptMs.TryGetValue(senderId, out double prevM) && prevM > 0.0
                                ? prevM * 0.70 + cMspt * 0.30
                                : cMspt;
                        }
                        if (cFrame >= 0.0 && cFrame <= 2000.0)
                        {
                            _peerSmoothedFrameMs[senderId] = _peerSmoothedFrameMs.TryGetValue(senderId, out double prevF) && prevF > 0.0
                                ? prevF * 0.70 + cFrame * 0.30
                                : cFrame;
                        }
                    }
                    double rttMs = (Stopwatch.GetTimestamp() - hostTs) * 1000.0 / Stopwatch.Frequency;
                    if (rttMs < 0.0 || rttMs > 2000.0 || double.IsNaN(rttMs) || double.IsInfinity(rttMs))
                        break;

                    double sample = Math.Min(rttMs, 1500.0);
                    if (!_peerSmoothedRttMs.TryGetValue(senderId, out double prev))
                    {
                        if (Transport is ITransportDiagnostics rttDiag
                            && rttDiag.TryGetPeerDiagnostics(senderId, out var rttPeerDiag)
                            && rttPeerDiag.IsDirectUdp && rttPeerDiag.DirectRttMs > 0.0)
                        {
                            prev = rttPeerDiag.DirectRttMs + 16.0;
                            double initAlpha = sample <= prev ? 0.40 : 0.18;
                            _peerSmoothedRttMs[senderId] = (1.0 - initAlpha) * prev + initAlpha * sample;
                        }
                        else
                        {
                            _peerSmoothedRttMs[senderId] = sample;
                        }
                    }
                    else
                    {
                        // Bias toward faster samples so occasional slow Client render frames don't inflate InputDelayTicks.
                        double alpha = sample <= prev ? 0.40 : 0.14;
                        _peerSmoothedRttMs[senderId] = (1.0 - alpha) * prev + alpha * sample;
                    }
                    (UnwrapTransport() as SteamP2PTransport)?.NotifyPeerLiveRttSample(senderId, sample);

                    _peerRttSampleTicks[senderId] = DXHelper_Environment.Ticks;
                    UpdateAdaptiveInputDelay();
                    break;
                }
            }
        }

        private static void CacheTickPositions(
            int tick,
            List<StateHasher.EntityPosSample> samples,
            in StateHasher.LevelStateSnapshotDigest digest,
            List<StateHasher.ProdQueueSample> prodQueues)
        {
            if (samples == null) return;
            _tickPosCache[tick] = samples;

            var snap = new EconSnapshot
            {
                Gold = digest.Gold,
                Wood = digest.Wood,
                Stone = digest.Stone,
                Iron = digest.Iron,
                Oil = digest.Oil
            };
            bool isMulti = IsMultiFactionActive && FactionContextManager.IsInitialized;
            if (isMulti)
                FactionContextManager.PushContext(1);
            try
            {
                if (GameBridge.ReadRawLevelEconomyState(out var raw))
                {
                    snap.FoodReserved = raw.FoodReserved;
                    snap.WorkersReserved = raw.WorkersReserved;
                    snap.EnergyReserved = raw.EnergyReserved;
                    snap.WoodProdRes = raw.WoodProdRes;
                    snap.StoneProdRes = raw.StoneProdRes;
                    snap.IronProdRes = raw.IronProdRes;
                    snap.OilProdRes = raw.OilProdRes;
                }
            }
            finally
            {
                if (isMulti)
                    FactionContextManager.PopContext();
            }

            if (isMulti)
            {
                FactionContextManager.FlushActiveOwnerFromLevelState();
                const int maxP = 3;
                var list = new List<FactionEconEntry>(maxP);
                for (byte p = 1; p <= maxP; p++)
                {
                    if (!FactionOwnershipTracker.IsSlotParticipating(p)) continue;
                    var ledger = FactionContextManager.GetLedger(p);
                    if (ledger == null) continue;
                    var le = ledger.Economy;
                    list.Add(new FactionEconEntry
                    {
                        PlayerId = p,
                        Gold = le.Gold,
                        Wood = le.Wood,
                        Stone = le.Stone,
                        Iron = le.Iron,
                        Oil = le.Oil,
                        FoodReserved = le.FoodReserved,
                        WorkersReserved = le.WorkersReserved,
                        EnergyReserved = le.EnergyReserved,
                        WoodProdRes = le.WoodProdRes,
                        StoneProdRes = le.StoneProdRes,
                        IronProdRes = le.IronProdRes,
                        OilProdRes = le.OilProdRes,
                        Techs = CaptureSortedTechEntries(ledger.OnlyOneExecutedCommands)
                    });
                }
                if (list.Count > 0)
                    snap.Factions = list.ToArray();
            }
            else
            {
                snap.Techs = CaptureSortedTechEntries(GameBridge.GetLevelOnlyOneCommandsDict());
            }

            if (CoopTechManager.IsFeatureEnabled)
            {
                snap.HasCoopTechState = true;
                CoopTechManager.GetAuthorityState(
                    out snap.CoopTechWonderFlags,
                    out snap.CoopTechMask1,
                    out snap.CoopTechMask2,
                    out snap.CoopTechMask3);
            }

            _tickEconCache[tick] = snap;
            if (prodQueues != null && prodQueues.Count > 0)
                _tickProdCache[tick] = prodQueues;
            else
                _tickProdCache.Remove(tick);

            _tickPosCacheOrder.Enqueue(tick);
            while (_tickPosCacheOrder.Count > 16)
            {
                int old = _tickPosCacheOrder.Dequeue();
                _tickPosCache.Remove(old);
                _tickEconCache.Remove(old);
                _tickProdCache.Remove(old);
            }
        }

        private static TechEntry[] CaptureSortedTechEntries(Dictionary<int, int> dict)
        {
            if (dict == null || dict.Count == 0) return null;
            List<TechEntry> list = null;
            foreach (var kv in dict)
            {
                if (kv.Key == 0 || kv.Value <= 0) continue;
                (list ?? (list = new List<TechEntry>(dict.Count))).Add(new TechEntry { CommandId = kv.Key, Count = kv.Value });
            }
            if (list == null || list.Count == 0) return null;
            if (list.Count > 1)
                list.Sort((a, b) => a.CommandId.CompareTo(b.CommandId));
            return list.ToArray();
        }

        private static void WriteTechEntries(BinaryWriter bw, TechEntry[] techs, bool compact)
        {
            int count = techs != null ? techs.Length : 0;
            if (compact)
                NetCommand.WriteVarUInt32(bw, (uint)count);
            else
                bw.Write(count);
            for (int i = 0; i < count; i++)
            {
                if (compact)
                {
                    NetCommand.WriteZigZagVarInt32(bw, techs[i].CommandId);
                    NetCommand.WriteZigZagVarInt32(bw, techs[i].Count);
                }
                else
                {
                    bw.Write(techs[i].CommandId);
                    bw.Write(techs[i].Count);
                }
            }
        }

        private static TechEntry[] ReadTechEntries(BinaryReader br, bool compact)
        {
            int count = compact ? (int)NetCommand.ReadVarUInt32(br) : br.ReadInt32();
            if (count <= 0) return null;
            if (count > 8192) throw new InvalidDataException($"Invalid PosDriftSync tech count={count}");
            var arr = new TechEntry[count];
            for (int i = 0; i < count; i++)
            {
                arr[i] = new TechEntry
                {
                    CommandId = compact ? NetCommand.ReadZigZagVarInt32(br) : br.ReadInt32(),
                    Count = compact ? NetCommand.ReadZigZagVarInt32(br) : br.ReadInt32()
                };
            }
            return arr;
        }

        private static void WriteCoopTechAsyncState(BinaryWriter bw, in EconSnapshot snap)
        {
            if (!snap.HasCoopTechState)
            {
                bw.Write((byte)0);
                return;
            }
            bw.Write((byte)(1 | ((snap.CoopTechWonderFlags & 0x03) << 1)));
            bw.Write(snap.CoopTechMask1);
            bw.Write(snap.CoopTechMask2);
            bw.Write(snap.CoopTechMask3);
        }

        private static void ReadCoopTechAsyncState(BinaryReader br, ref EconSnapshot snap)
        {
            byte flags = br.ReadByte();
            if ((flags & 1) == 0)
            {
                snap.HasCoopTechState = false;
                return;
            }
            snap.HasCoopTechState = true;
            snap.CoopTechWonderFlags = (byte)((flags >> 1) & 0x03);
            snap.CoopTechMask1 = br.ReadByte();
            snap.CoopTechMask2 = br.ReadByte();
            snap.CoopTechMask3 = br.ReadByte();
        }

        private static void AppendTechDiffs(byte pid, TechEntry[] hostTechs, TechEntry[] clientTechs, ref List<TechFixItem> fixes)
        {
            int hi = 0, ci = 0;
            int hLen = hostTechs != null ? hostTechs.Length : 0;
            int cLen = clientTechs != null ? clientTechs.Length : 0;
            while (hi < hLen || ci < cLen)
            {
                int hId = hi < hLen ? hostTechs[hi].CommandId : int.MaxValue;
                int cId = ci < cLen ? clientTechs[ci].CommandId : int.MaxValue;
                if (hId == cId)
                {
                    if (hostTechs[hi].Count != clientTechs[ci].Count)
                    {
                        (fixes ?? (fixes = new List<TechFixItem>(4))).Add(new TechFixItem
                        {
                            PlayerId = pid,
                            CommandId = hId,
                            ExpectedClientCount = clientTechs[ci].Count,
                            HostCount = hostTechs[hi].Count
                        });
                    }
                    hi++;
                    ci++;
                }
                else if (hId < cId)
                {
                    (fixes ?? (fixes = new List<TechFixItem>(4))).Add(new TechFixItem
                    {
                        PlayerId = pid,
                        CommandId = hId,
                        ExpectedClientCount = 0,
                        HostCount = hostTechs[hi].Count
                    });
                    hi++;
                }
                else
                {
                    (fixes ?? (fixes = new List<TechFixItem>(4))).Add(new TechFixItem
                    {
                        PlayerId = pid,
                        CommandId = cId,
                        ExpectedClientCount = clientTechs[ci].Count,
                        HostCount = 0
                    });
                    ci++;
                }
            }
        }

        private static void WriteStage1DigestReport(BinaryWriter w, in StateHasher.LevelStateSnapshotDigest d, List<OwnedUnitPosSample> ownedUnits, long idCounter)
        {
            NetCommand.WriteVarUInt32(w, (uint)Math.Max(0, d.SimTick));
            NetCommand.WriteVarUInt32(w, (uint)Math.Max(0, d.GameTimeMs));
            NetCommand.WriteVarUInt32(w, (uint)Math.Max(0, d.EntityCount));
            NetCommand.WriteVarUInt32(w, (uint)Math.Max(0, d.AggroZombieCount));
            NetCommand.WriteVarUInt32(w, (uint)Math.Max(0, d.ProjectileCount));
            NetCommand.WriteVarUInt32(w, (uint)Math.Max(0, d.QueuedOrderCount));
            w.Write(d.FullHash);
            w.Write(d.HardHash);
            w.Write(d.PosChecksum);
            w.Write(d.LifeChecksum);
            w.Write(d.CoarsePosChecksum);
            w.Write(ComputeDetailMixHash(in d, ownedUnits));
            w.Write(idCounter);
            NetCommand.WriteVarUInt32(w, (uint)Math.Max(0, d.NonZombieEntityCount));
            w.Write(d.CommandCenterStateHash);
        }

        private static TickDigestRecord ReadStage1DigestReport(BinaryReader r)
        {
            var d = new StateHasher.LevelStateSnapshotDigest
            {
                SimTick = (int)NetCommand.ReadVarUInt32(r),
                GameTimeMs = (int)NetCommand.ReadVarUInt32(r),
                EntityCount = (int)NetCommand.ReadVarUInt32(r),
                AggroZombieCount = (int)NetCommand.ReadVarUInt32(r),
                ProjectileCount = (int)NetCommand.ReadVarUInt32(r),
                QueuedOrderCount = (int)NetCommand.ReadVarUInt32(r),
                FullHash = r.ReadUInt64(),
                HardHash = r.ReadUInt64(),
                PosChecksum = r.ReadInt64(),
                LifeChecksum = r.ReadInt64(),
                CoarsePosChecksum = r.ReadInt64(),
            };
            ulong detailMix = r.ReadUInt64();
            long idCounter = r.ReadInt64();
            if (r.BaseStream.Position < r.BaseStream.Length)
            {
                d.NonZombieEntityCount = (int)NetCommand.ReadVarUInt32(r);
                if (r.BaseStream.Position + 8 <= r.BaseStream.Length)
                    d.CommandCenterStateHash = r.ReadUInt64();
            }
            return new TickDigestRecord
            {
                Digest = d,
                Summary = null,
                OwnedUnits = null,
                SyncedIdCounter = idCounter,
                HasFullDetail = false,
                DetailMixHash = detailMix
            };
        }

        private static void WriteStage2DetailResponse(BinaryWriter w, int tick, ClientEpochDetailEntry entry)
        {
            w.Write(tick);
            bool found = entry != null;
            w.Write(found);
            if (!found) return;

            var d = entry.Digest;
            NetCommand.WriteZigZagVarInt32(w, d.Gold);
            NetCommand.WriteZigZagVarInt32(w, d.Wood);
            NetCommand.WriteZigZagVarInt32(w, d.Stone);
            NetCommand.WriteZigZagVarInt32(w, d.Iron);
            NetCommand.WriteZigZagVarInt32(w, d.Oil);
            w.Write(d.ZombieAggroChecksum);
            w.Write(d.ProjectileChecksum);
            w.Write(d.ProductionChecksum);
            w.Write(d.ReservationChecksum);

            WriteBucketArray(w, d.PosBuckets);
            WriteBucketArray(w, d.LifeBuckets);
            WriteBucketArray(w, d.EntityBuckets);

            var owned = entry.OwnedUnits;
            int ownedCount = owned != null ? Math.Min(owned.Count, MaxReverseAlignUnitsPerReport) : 0;
            w.Write((ushort)ownedCount);
            for (int i = 0; i < ownedCount; i++)
            {
                w.Write(owned[i].Id);
                w.Write(owned[i].X);
                w.Write(owned[i].Y);
            }
        }

        private static void WriteBucketArray(BinaryWriter w, ulong[] arr)
        {
            int len = arr?.Length ?? 0;
            w.Write((ushort)len);
            for (int i = 0; i < len; i++)
                w.Write(arr[i]);
        }

        private static void MergeStage2DetailResponse(BinaryReader r, out int tick, byte senderId)
        {
            tick = r.ReadInt32();
            bool found = r.ReadBoolean();
            if (!_clientTickDigests.TryGetValue(tick, out var byPeer) || !byPeer.TryGetValue(senderId, out var rec))
                return;

            if (found)
            {
                rec.Digest.Gold = NetCommand.ReadZigZagVarInt32(r);
                rec.Digest.Wood = NetCommand.ReadZigZagVarInt32(r);
                rec.Digest.Stone = NetCommand.ReadZigZagVarInt32(r);
                rec.Digest.Iron = NetCommand.ReadZigZagVarInt32(r);
                rec.Digest.Oil = NetCommand.ReadZigZagVarInt32(r);
                rec.Digest.ZombieAggroChecksum = r.ReadInt64();
                rec.Digest.ProjectileChecksum = r.ReadInt64();
                rec.Digest.ProductionChecksum = r.ReadInt64();
                rec.Digest.ReservationChecksum = r.ReadInt64();
                rec.Digest.PosBuckets = ReadBucketArray(r);
                rec.Digest.LifeBuckets = ReadBucketArray(r);
                rec.Digest.EntityBuckets = ReadBucketArray(r);

                if (r.BaseStream.Position + 2 <= r.BaseStream.Length)
                {
                    ushort ownedCount = r.ReadUInt16();
                    if (ownedCount > 0 && r.BaseStream.Position + ownedCount * 16L <= r.BaseStream.Length)
                    {
                        var ownedUnits = new List<OwnedUnitPosSample>(ownedCount);
                        for (int i = 0; i < ownedCount; i++)
                        {
                            ownedUnits.Add(new OwnedUnitPosSample
                            {
                                Id = r.ReadUInt64(),
                                X = r.ReadSingle(),
                                Y = r.ReadSingle()
                            });
                        }
                        rec.OwnedUnits = ownedUnits;
                        if (EnableAsyncPosAlign)
                        {
                            _incomingReverseAlignQueue.Enqueue(new PendingReverseAlignApply
                            {
                                Generation = _asyncGeneration,
                                SenderPlayerId = senderId,
                                Tick = tick,
                                Units = ownedUnits
                            });
                        }
                    }
                }
                rec.DetailUnavailable = false;
                rec.HasFullDetail = true;
            }
            else
            {
                rec.DetailUnavailable = true;
                rec.HasFullDetail = false;
            }
        }

        private static void WriteDigestReport(BinaryWriter w, in StateHasher.LevelStateSnapshotDigest d, string summary, List<OwnedUnitPosSample> ownedUnits = null, long idCounter = 0L)
        {
            w.Write(d.SimTick);
            w.Write(d.GameTimeMs);
            w.Write(d.Gold);
            w.Write(d.Wood);
            w.Write(d.Stone);
            w.Write(d.Iron);
            w.Write(d.Oil);
            w.Write(d.EntityCount);
            w.Write(d.ProjectileCount);
            w.Write(d.QueuedOrderCount);
            w.Write(d.AggroZombieCount);
            w.Write(d.PosChecksum);
            w.Write(d.CoarsePosChecksum);
            w.Write(d.LifeChecksum);
            w.Write(d.ZombieAggroChecksum);
            w.Write(d.ProjectileChecksum);
            w.Write(d.ProductionChecksum);
            w.Write(d.ReservationChecksum);
            w.Write(d.HardHash);
            w.Write(d.FullHash);
            w.Write(summary ?? string.Empty);

            int bucketLen = d.PosBuckets?.Length ?? 0;
            w.Write((ushort)bucketLen);
            for (int i = 0; i < bucketLen; i++)
                w.Write(d.PosBuckets[i]);

            int lifeLen = d.LifeBuckets?.Length ?? 0;
            w.Write((ushort)lifeLen);
            for (int i = 0; i < lifeLen; i++)
                w.Write(d.LifeBuckets[i]);

            int entLen = d.EntityBuckets?.Length ?? 0;
            w.Write((ushort)entLen);
            for (int i = 0; i < entLen; i++)
                w.Write(d.EntityBuckets[i]);

            int ownedCount = ownedUnits != null ? Math.Min(ownedUnits.Count, MaxReverseAlignUnitsPerReport) : 0;
            w.Write((ushort)ownedCount);
            for (int i = 0; i < ownedCount; i++)
            {
                w.Write(ownedUnits[i].Id);
                w.Write(ownedUnits[i].X);
                w.Write(ownedUnits[i].Y);
            }
            w.Write(idCounter);
            w.Write(d.NonZombieEntityCount);
            w.Write(d.CommandCenterStateHash);
        }

        private static TickDigestRecord ReadDigestReport(BinaryReader r)
        {
            var d = new StateHasher.LevelStateSnapshotDigest
            {
                SimTick = r.ReadInt32(),
                GameTimeMs = r.ReadInt32(),
                Gold = r.ReadInt32(),
                Wood = r.ReadInt32(),
                Stone = r.ReadInt32(),
                Iron = r.ReadInt32(),
                Oil = r.ReadInt32(),
                EntityCount = r.ReadInt32(),
                ProjectileCount = r.ReadInt32(),
                QueuedOrderCount = r.ReadInt32(),
                AggroZombieCount = r.ReadInt32(),
                PosChecksum = r.ReadInt64(),
                CoarsePosChecksum = r.ReadInt64(),
                LifeChecksum = r.ReadInt64(),
                ZombieAggroChecksum = r.ReadInt64(),
                ProjectileChecksum = r.ReadInt64(),
                ProductionChecksum = r.ReadInt64(),
                ReservationChecksum = r.ReadInt64(),
                HardHash = r.ReadUInt64(),
                FullHash = r.ReadUInt64(),
            };
            string summary = r.BaseStream.Position < r.BaseStream.Length ? r.ReadString() : string.Empty;
            d.PosBuckets = ReadBucketArray(r);
            d.LifeBuckets = ReadBucketArray(r);
            d.EntityBuckets = ReadBucketArray(r);

            List<OwnedUnitPosSample> ownedUnits = null;
            if (r.BaseStream.Position + 2 <= r.BaseStream.Length)
            {
                ushort ownedCount = r.ReadUInt16();
                if (ownedCount > 0 && r.BaseStream.Position + ownedCount * 16L <= r.BaseStream.Length)
                {
                    ownedUnits = new List<OwnedUnitPosSample>(ownedCount);
                    for (int i = 0; i < ownedCount; i++)
                    {
                        ownedUnits.Add(new OwnedUnitPosSample
                        {
                            Id = r.ReadUInt64(),
                            X = r.ReadSingle(),
                            Y = r.ReadSingle()
                        });
                    }
                }
            }
            long idCounter = 0L;
            if (r.BaseStream.Position + 8 <= r.BaseStream.Length)
                idCounter = r.ReadInt64();
            if (r.BaseStream.Position + 12 <= r.BaseStream.Length)
            {
                d.NonZombieEntityCount = r.ReadInt32();
                d.CommandCenterStateHash = r.ReadUInt64();
            }
            return new TickDigestRecord { Digest = d, Summary = summary, OwnedUnits = ownedUnits, SyncedIdCounter = idCounter };
        }

        private static ulong[] ReadBucketArray(BinaryReader r)
        {
            if (r.BaseStream.Position + 2 > r.BaseStream.Length) return null;
            ushort bucketLen = r.ReadUInt16();
            if (bucketLen > 0 && r.BaseStream.Position + bucketLen * 8L <= r.BaseStream.Length)
            {
                var arr = new ulong[bucketLen];
                for (int i = 0; i < bucketLen; i++)
                    arr[i] = r.ReadUInt64();
                return arr;
            }
            return null;
        }

        private static ushort ComputeDiffBucketMask(
            in StateHasher.LevelStateSnapshotDigest host,
            in StateHasher.LevelStateSnapshotDigest client)
        {
            return DiffMask(host.PosBuckets, client.PosBuckets);
        }

        private static ushort ComputeLifeOrEntityDiffBucketMask(
            in StateHasher.LevelStateSnapshotDigest host,
            in StateHasher.LevelStateSnapshotDigest client)
        {
            return (ushort)(DiffMask(host.LifeBuckets, client.LifeBuckets)
                | DiffMask(host.EntityBuckets, client.EntityBuckets));
        }

        private static ushort DiffMask(ulong[] a, ulong[] b)
        {
            if (a == null || b == null ||
                a.Length != StateHasher.BucketCount ||
                b.Length != StateHasher.BucketCount)
            {
                return 0xFFFF;
            }

            ushort mask = 0;
            for (int i = 0; i < StateHasher.BucketCount; i++)
            {
                if (a[i] != b[i])
                    mask |= (ushort)(1 << i);
            }
            return mask;
        }

        private static void VerifyTickChecksum(int tick)
        {
            if (!_hostTickDigests.TryGetValue(tick, out TickDigestRecord hostRec)) return;
            if (!_clientTickDigests.TryGetValue(tick, out var byPeer) || byPeer.Count == 0) return;

            var host = hostRec.Digest;
            var resolvedPeers = new List<byte>();

            foreach (var kv in byPeer)
            {
                byte senderId = kv.Key;
                var client = kv.Value.Digest;
                var peerState = GetOrCreatePeerDesyncState(senderId);

                if (host.FullHash == client.FullHash)
                {
                    resolvedPeers.Add(senderId);
                    peerState.VerifiedChecksumCycles++;
                    peerState.ResetChecksumMatchStreaks();
                    double matchNow = DXHelper_Environment.Ticks;
                    bool stateRecovered = !string.Equals(_lastChecksumLogKind, "MATCH", StringComparison.Ordinal);
                    if (stateRecovered || ModLogger.IsVerbose || matchNow < _lastChecksumMatchLogMs || (matchNow - _lastChecksumMatchLogMs) >= ChecksumSummaryIntervalMs)
                    {
                        string suffix = _suppressedChecksumMatchCount > 0 ? $" (+{_suppressedChecksumMatchCount} consecutive MATCH)" : string.Empty;
                        _suppressedChecksumMatchCount = 0;
                        _lastChecksumLogKind = "MATCH";
                        _lastChecksumMatchLogMs = matchNow;
                        ModLogger.Info($"[StateChecksum] Tick {tick} MATCH (0x{host.FullHash:X16}) with Client({senderId}).{suffix}");
                    }
                    else
                    {
                        _suppressedChecksumMatchCount++;
                    }
                    continue;
                }

                // Stage 2 pull: if compact Stage 1 detected a hash difference and buckets/res detail
                // have not yet arrived, request full diagnostic + bucket payload before running triage.
                if (!kv.Value.HasFullDetail && !kv.Value.DetailUnavailable)
                {
                    double nowReq = DXHelper_Environment.Ticks;
                    if (!kv.Value.DetailRequested)
                    {
                        kv.Value.DetailRequested = true;
                        kv.Value.DetailRequestedAtMs = nowReq;
                        Transport.SendToPeer(senderId, SendChannel.ReliableCommand, PacketType.StateChecksumDetailRequest, w => w.Write(tick));
                        continue;
                    }
                    if (nowReq >= kv.Value.DetailRequestedAtMs && (nowReq - kv.Value.DetailRequestedAtMs) < 3000.0)
                        continue;
                }

                bool hasStage2Detail = kv.Value.HasFullDetail && !kv.Value.DetailUnavailable;
                resolvedPeers.Add(senderId);
                if (hasStage2Detail)
                    peerState.VerifiedChecksumCycles++;
                string hostSummary = hostRec.Summary ?? FormatDigestSummary(in host);
                string clientSummary = kv.Value.Summary ?? FormatDigestSummary(in client);

                bool idCounterDrifted = hostRec.SyncedIdCounter != 0L && kv.Value.SyncedIdCounter != 0L
                    && hostRec.SyncedIdCounter != kv.Value.SyncedIdCounter;
                long absIdCounterDelta = idCounterDrifted ? Math.Abs(hostRec.SyncedIdCounter - kv.Value.SyncedIdCounter) : 0L;
                if (idCounterDrifted)
                {
                    long idDelta = hostRec.SyncedIdCounter - kv.Value.SyncedIdCounter;
                    ModLogger.Warn($"[StateChecksum] ID COUNTER DRIFT at Tick {tick}: Host={hostRec.SyncedIdCounter}, Client({senderId})={kv.Value.SyncedIdCounter}, delta={idDelta}");
                    double healNow = DXHelper_Environment.Ticks;
                    if (!IsStrictMode
                        && EnableAsyncPosAlign
                        && IsSessionActive && IsInSyncedLevel && !IsGameplayInputLocked
                        && Math.Abs(idDelta) <= 8192L
                        && (healNow < _lastSyncedIdCounterHealTicks || (healNow - _lastSyncedIdCounterHealTicks) >= 4000.0))
                    {
                        long maxPeerCounter = Math.Max(hostRec.SyncedIdCounter, kv.Value.SyncedIdCounter);
                        foreach (var pkv in byPeer)
                        {
                            if (pkv.Value.SyncedIdCounter > maxPeerCounter)
                                maxPeerCounter = pkv.Value.SyncedIdCounter;
                        }
                        long targetCounter = Math.Max(LockstepClock.CurrentSyncedEntityIdCounter, maxPeerCounter) + 2048L;
                        if (targetCounter > 0L && (ulong)targetCounter < 0x3FFFFFFFFFFFFFFFUL - 1024UL)
                        {
                            _lastSyncedIdCounterHealTicks = healNow;
                            OnLocalCommandCaptured(new NetCommand
                            {
                                Type = NetCommandType.SyncEntityIdCounter,
                                PlayerId = 1,
                                TargetEntityId = (ulong)targetCounter
                            });
                        }
                    }
                }

                bool lifeDiff = host.LifeChecksum != client.LifeChecksum;
                bool aggroCountDiff = host.AggroZombieCount != client.AggroZombieCount;
                bool aggroDiff = hasStage2Detail
                    ? (host.ZombieAggroChecksum != client.ZombieAggroChecksum || aggroCountDiff)
                    : aggroCountDiff;
                bool entityDiff = host.EntityCount != client.EntityCount;
                bool timeDiff = host.GameTimeMs != client.GameTimeMs;
                bool resAmountDiff = hasStage2Detail && (host.Gold != client.Gold || host.Wood != client.Wood || host.Stone != client.Stone
                    || host.Iron != client.Iron || host.Oil != client.Oil);
                bool resvDiff = hasStage2Detail && host.ReservationChecksum != client.ReservationChecksum;
                bool prodDiff = hasStage2Detail && (host.ProductionChecksum != client.ProductionChecksum || host.QueuedOrderCount != client.QueuedOrderCount);
                bool econAsyncDiff = hasStage2Detail && (resAmountDiff || resvDiff || prodDiff);
                bool econCoreDiff = timeDiff || econAsyncDiff;
                bool econDiff = econCoreDiff;
                bool projDiff = hasStage2Detail
                    ? (host.ProjectileCount != client.ProjectileCount || host.ProjectileChecksum != client.ProjectileChecksum)
                    : (host.ProjectileCount != client.ProjectileCount);
                bool posDiff = host.PosChecksum != client.PosChecksum;
                bool coarsePosDiff = host.CoarsePosChecksum != client.CoarsePosChecksum;

                int entityTol = Math.Min(64, Math.Max(20, host.EntityCount / 300));
                int aggroTol = Math.Max(15, host.AggroZombieCount / 10);
                int absEntityDelta = Math.Abs(host.EntityCount - client.EntityCount);
                int absAggroDelta = Math.Abs(host.AggroZombieCount - client.AggroZombieCount);

                // In async_align mode, sub-tile solver nudges or minor combat timing can briefly
                // shift alerted zombie states within aggroTol without altering HP, entity counts,
                // coarse grid cells, or economy. Treat that as soft drift for async pos alignment
                // instead of stalling both players with a 6.5s full-game snapshot reload.
                bool softAggroDrift = !IsStrictMode
                    && EnableAsyncPosAlign
                    && aggroDiff && absAggroDelta <= aggroTol
                    && !lifeDiff && !entityDiff && !econDiff && !coarsePosDiff;

                bool hardCoreDiff = lifeDiff || entityDiff || econDiff || (aggroDiff && !softAggroDrift);
                bool majorStateDiff = econCoreDiff
                    || absEntityDelta > entityTol
                    || absAggroDelta > aggroTol;
                double now = DXHelper_Environment.Ticks;
                if (!hasStage2Detail && (now < _lastStage2FallbackLogMs || (now - _lastStage2FallbackLogMs) >= 10000.0))
                {
                    _lastStage2FallbackLogMs = now;
                    string modeReason = kv.Value.DetailUnavailable ? "unavailable(evicted)" : "timed out (>=3s)";
                    ModLogger.Warn($"[StateChecksum] Stage-2 detail {modeReason} for Client({senderId}) at Tick {tick}; evaluating Stage-1 fields only and skipping 0xFFFF PosDriftSync.");
                }

                // Tiered policy (async_align):
                //  - Pos / HP / aggro / projectile / small entity-count deltas are corrected continuously by
                //    host-authoritative AsyncPosAlign (positions + HP + host-side kills) with no pause.
                //  - Economy (resources, production, reservations, game time) is irreversible -> reload
                //    after a short persistent streak.
                //  - Entity-count delta beyond tolerance (spawns/deaths that cannot be corrected) -> reload
                //    only when sustained for ~30s.
                //  - Any residual divergence is realigned by a long-period reload (LongPeriodRealignMs).
                bool smallInFlightStockOnly = EnableAsyncPosAlign
                    && !resvDiff && !prodDiff
                    && Math.Abs(host.Gold - client.Gold) <= 500
                    && Math.Abs(host.Wood - client.Wood) <= 150
                    && Math.Abs(host.Stone - client.Stone) <= 150
                    && Math.Abs(host.Iron - client.Iron) <= 150
                    && Math.Abs(host.Oil - client.Oil) <= 150;
                bool unrecoverableAsyncEconDiff = hasStage2Detail
                    && (econAsyncDiff || (IsMultiFactionActive && host.HardHash != client.HardHash && resvDiff))
                    && !smallInFlightStockOnly;
                bool hasNonZombieCount = host.NonZombieEntityCount > 0 || client.NonZombieEntityCount > 0;
                int absNonZombieDelta = Math.Abs(host.NonZombieEntityCount - client.NonZombieEntityCount);
                const int nonZombieTol = 16;
                // L1: Pure wilderness zombie count differences are absorbed by AsyncSpawnAlign / straggler cleanup / favor-kill;
                // only genuine non-zombie (building/army/item) structural delta counts toward StructuralReloadStreak.
                bool structuralDiff = hasNonZombieCount ? (absNonZombieDelta > nonZombieTol) : (absEntityDelta > entityTol);
                bool ccStateDiff = host.CommandCenterStateHash != 0UL
                    && client.CommandCenterStateHash != 0UL
                    && host.CommandCenterStateHash != client.CommandCenterStateHash;
                bool rawEconNeed = hasStage2Detail && (resAmountDiff || resvDiff || (IsMultiFactionActive && host.HardHash != client.HardHash));
                if (hasStage2Detail)
                    peerState.ConsecutiveResDiffEpochs = rawEconNeed ? peerState.ConsecutiveResDiffEpochs + 1 : 0;
                bool pureLockstepNoAsync = !EnableAsyncPosAlign && !IsStrictMode;
                bool longPeriodDue = false;
                if (!IsStrictMode)
                {
                    // Routine small SyncedIdCounter deltas (<= 8192) during async combat are continuously
                    // jumped over by SyncEntityIdCounter every 4s while spawner/projectile IDs live in disjoint
                    // subspaces; only count unhealable counter runaway toward a forced snapshot reload.
                    bool unhealableIdDrift = idCounterDrifted && (!EnableAsyncPosAlign || absIdCounterDelta > 8192L);
                    peerState.ConsecutiveEconMismatch = timeDiff ? peerState.ConsecutiveEconMismatch + 1 : 0;
                    peerState.ConsecutiveCcStateMismatch = ccStateDiff ? peerState.ConsecutiveCcStateMismatch + 1 : 0;
                    if (hasStage2Detail)
                        peerState.ConsecutiveAsyncEconMismatch = unrecoverableAsyncEconDiff ? peerState.ConsecutiveAsyncEconMismatch + 1 : 0;
                    peerState.ConsecutiveStructuralMismatch = structuralDiff ? peerState.ConsecutiveStructuralMismatch + 1 : 0;
                    bool severeStructuralDiff = hasNonZombieCount && absNonZombieDelta > SevereStructuralL3Delta;
                    peerState.ConsecutiveSevereStructuralMismatch = severeStructuralDiff ? peerState.ConsecutiveSevereStructuralMismatch + 1 : 0;
                    peerState.ConsecutiveIdCounterDrift = (unhealableIdDrift && (hardCoreDiff || coarsePosDiff))
                        ? peerState.ConsecutiveIdCounterDrift + 1
                        : 0;
                    peerState.ConsecutivePureLockstepCombatMismatch = (pureLockstepNoAsync && hardCoreDiff)
                        ? peerState.ConsecutivePureLockstepCombatMismatch + 1
                        : 0;
                    peerState.ConsecutivePureLockstepCoarsePosMismatch = (pureLockstepNoAsync && coarsePosDiff)
                        ? peerState.ConsecutivePureLockstepCoarsePosMismatch + 1
                        : 0;
                    bool substantiveDiff = timeDiff
                        || ccStateDiff
                        || (hasStage2Detail && peerState.ConsecutiveAsyncEconMismatch >= 3)
                        || structuralDiff
                        || peerState.ConsecutiveIdCounterDrift >= 3
                        || peerState.ConsecutivePureLockstepCombatMismatch >= PureLockstepCombatReloadStreak
                        || peerState.ConsecutivePureLockstepCoarsePosMismatch >= PureLockstepCoarsePosReloadStreak;
                    if (substantiveDiff)
                    {
                        if (peerState.DivergedSinceTicks < 0) peerState.DivergedSinceTicks = now;
                        longPeriodDue = now - peerState.DivergedSinceTicks >= LongPeriodRealignMs;
                    }
                    else
                    {
                        peerState.DivergedSinceTicks = -1.0;
                    }
                }
                bool pureLockstepL3Wanted = EvaluatePureLockstepL3Reload(
                    pureLockstepNoAsync,
                    peerState.ConsecutivePureLockstepCombatMismatch,
                    peerState.ConsecutiveAsyncEconMismatch,
                    peerState.ConsecutiveIdCounterDrift,
                    out string pureLockstepL3Reason,
                    peerState.ConsecutivePureLockstepCoarsePosMismatch);
                bool hasConfirmedAsyncEconReload = hasStage2Detail && peerState.ConsecutiveAsyncEconMismatch >= AsyncEconFallbackStreak;
                bool earlyEconBypass = !IsStrictMode && !peerState.EconEarlyBypassUsed
                    && peerState.VerifiedChecksumCycles <= 3
                    && (peerState.ConsecutiveEconMismatch >= EconReloadStreak || hasConfirmedAsyncEconReload);
                bool l3HardReloadWanted = !IsStrictMode && (earlyEconBypass
                    || pureLockstepL3Wanted
                    || peerState.ConsecutiveCcStateMismatch >= CcStateReloadStreak
                    || peerState.ConsecutiveEconMismatch >= EconReloadStreak
                    || peerState.ConsecutiveIdCounterDrift >= IdDriftReloadStreak
                    || peerState.ConsecutiveSevereStructuralMismatch >= SevereStructuralL3Streak);
                bool l2SoftReloadWanted = !IsStrictMode && !l3HardReloadWanted && (
                    hasConfirmedAsyncEconReload
                    || peerState.ConsecutiveStructuralMismatch >= StructuralReloadStreak
                    || longPeriodDue);
                double softRequiredCooldown = peerState.ConsecutiveStructuralMismatch >= StructuralReloadStreak
                    ? StructuralResyncCooldownMs
                    : AutoResyncCooldownMs;
                bool l2DeferToManualAdvisory = l2SoftReloadWanted && (
                    IsHeavyActiveSwarmForReloadDeferral(host.AggroZombieCount)
                    || !EnableAutoResync
                    || (now - _lastAutoResyncTicks < softRequiredCooldown));
                if (l2DeferToManualAdvisory && !IsAnySnapshotSyncActive)
                {
                    string softTag = hasConfirmedAsyncEconReload ? $"asyncEcon({senderId})"
                        : peerState.ConsecutiveStructuralMismatch >= StructuralReloadStreak ? $"nonZombieStruct({senderId},d={absNonZombieDelta})"
                        : $"longPeriod({senderId})";
                    EmitManualResyncAdvisoryBanner(softTag);
                }

                bool cooldownElapsed = l3HardReloadWanted
                    ? (now - _lastAutoResyncTicks >= HardResyncSafetyFloorMs)
                    : (now - _lastAutoResyncTicks >= softRequiredCooldown);
                bool canReloadNow = EnableAutoResync && !IsAnySnapshotSyncActive
                    && !l2DeferToManualAdvisory
                    && cooldownElapsed;

                bool triggerHardDesync = IsStrictMode
                    ? (hardCoreDiff || projDiff)
                    : canReloadNow && (l3HardReloadWanted || l2SoftReloadWanted);

                if (triggerHardDesync)
                {
                    if (projDiff && !hardCoreDiff) peerState.ConsecutiveProjOnlyMismatch++;
                    else peerState.ConsecutiveProjOnlyMismatch = 0;
                    peerState.ConsecutiveHardMismatch = 0;

                    string reason = IsStrictMode ? "strict"
                        : peerState.ConsecutiveCcStateMismatch >= CcStateReloadStreak ? $"L3:ccState x{peerState.ConsecutiveCcStateMismatch}"
                        : peerState.ConsecutiveEconMismatch >= EconReloadStreak ? $"L3:time/econ x{peerState.ConsecutiveEconMismatch}"
                        : pureLockstepL3Wanted ? pureLockstepL3Reason
                        : peerState.ConsecutiveIdCounterDrift >= IdDriftReloadStreak ? $"L3:idCounterDrift x{peerState.ConsecutiveIdCounterDrift}"
                        : peerState.ConsecutiveSevereStructuralMismatch >= SevereStructuralL3Streak ? $"L3:severeNonZombieDelta={absNonZombieDelta} x{peerState.ConsecutiveSevereStructuralMismatch}"
                        : peerState.ConsecutiveAsyncEconMismatch >= AsyncEconFallbackStreak ? $"L2:asyncEconFallback x{peerState.ConsecutiveAsyncEconMismatch}"
                        : peerState.ConsecutiveStructuralMismatch >= StructuralReloadStreak ? $"L2:nonZombieDelta={absNonZombieDelta}(entDelta={absEntityDelta}) x{peerState.ConsecutiveStructuralMismatch}"
                        : $"L2:long-period realign after {(now - peerState.DivergedSinceTicks) / 1000.0:F0}s";
                    ModLogger.Error($"[StateChecksum] HARD DESYNC DETECTED at Tick {tick} ({reason})! Life={lifeDiff} Aggro={aggroDiff} Entity={entityDiff} Econ={econDiff} Proj={projDiff} Pos={posDiff} (Host=0x{host.FullHash:X16}, Client({senderId})=0x{client.FullHash:X16})");
                    ModLogger.Error($"[StateChecksum]   Host   : {hostSummary ?? "(none)"}");
                    ModLogger.Error($"[StateChecksum]   Client : {clientSummary ?? "(none)"}");
                    if (!_desyncDumped)
                    {
                        _desyncDumped = true;
                        DumpHostEntitiesOnDesync(tick);
                    }
                    if (hasStage2Detail)
                        TrySendPosDriftSync(senderId, tick, applyLifeCorrection: false, applyPosCorrection: false, bucketMask: ComputeDiffBucketMask(in host, in client), includeStatic: false, idCounterDrifted: idCounterDrifted);
                    GameBridge.ShowTopBanner(Loc.T("sync.drift_detected"), Color.Orange, 2500);

                    if (EnableAutoResync && !IsAnySnapshotSyncActive && cooldownElapsed)
                    {
                        if (earlyEconBypass)
                        {
                            peerState.EconEarlyBypassUsed = true;
                            ModLogger.Warn($"[CoopSessionManager] Early-epoch Econ divergence (peer={senderId}, cycle={peerState.VerifiedChecksumCycles}): bypassing resync cooldown once.");
                        }
                        _lastAutoResyncTicks = now;
                        ResetTieredResyncState();
                        ModLogger.WarnImmediate($"[CoopSessionManager] Auto-resync triggered after HARD DESYNC at Tick {tick} (Peer={senderId}, Life={lifeDiff}, Aggro={aggroDiff}, Entity={entityDiff}, Econ={econDiff}, Proj={projDiff}).");
                        RequestSnapshotBroadcast();
                    }
                    continue;
                }

                double peerLastPosSyncMs = GetPeerTimestamp(_peerLastPosSyncSentTicks, senderId);
                double peerLastFullPosAlignMs = GetPeerTimestamp(_peerLastFullPosAlignSentTicks, senderId);

                if (hardCoreDiff)
                {
                    // Combat-level drift (HP / aggro / small entity delta): correct host-authoritatively
                    // in the background; the tiered policy above decides if a reload is ever needed.
                    // Decouple fast HP/kill sync (2s) from slow position realignments (8s).
                    peerState.ConsecutiveHardMismatch++;
                    peerState.ConsecutiveProjOnlyMismatch = 0;
                    bool firstTransient = !string.Equals(_lastChecksumLogKind, "TRANSIENT", StringComparison.Ordinal) || peerState.ConsecutiveHardMismatch == 1;
                    if (firstTransient || ModLogger.IsVerbose || (peerState.ConsecutiveHardMismatch % 5) == 0 || now < _lastChecksumTransientLogMs || (now - _lastChecksumTransientLogMs) >= 10000.0)
                    {
                        _lastChecksumLogKind = "TRANSIENT";
                        _lastChecksumTransientLogMs = now;
                        ModLogger.Warn($"[StateChecksum] TRANSIENT STATE DRIFT Client({senderId}) at Tick {tick} (Life={lifeDiff} Aggro={aggroDiff} Entity={entityDiff}(d={absEntityDelta}) Econ={econDiff} CoarseDiff={coarsePosDiff} streak={peerState.ConsecutiveHardMismatch} econStreak={peerState.ConsecutiveEconMismatch}/{peerState.ConsecutiveAsyncEconMismatch} entityStreak={peerState.ConsecutiveStructuralMismatch}).");
                        if (firstTransient || ModLogger.IsVerbose)
                        {
                            ModLogger.Info($"[StateChecksum]   Host   : {hostSummary ?? "(none)"}");
                            ModLogger.Info($"[StateChecksum]   Client : {clientSummary ?? "(none)"}");
                        }
                    }
                    // Require 2 consecutive checksum epochs and tick >= 60 before applying async resource deltas
                    // so a transient 1-epoch race or startup tick check can never double-deduct player Gold/resources.
                    // Gate all async render-frame state mutations strictly on EnableAsyncPosAlign so DetPhys runs
                    // pure lockstep without asynchronous velocity/path/HP overwrites.
                    bool needEcon = EnableAsyncPosAlign && rawEconNeed && peerState.ConsecutiveResDiffEpochs >= 2 && tick >= 60;
                    bool needProd = EnableAsyncPosAlign && prodDiff;
                    // Never request ID-based structure destruction/rebuild or dynamic entity spawning while
                    // SyncedIdCounter is drifted between Host and Client: shifted IDs cause cross-type collisions.
                    bool needStructMeta = EnableAsyncPosAlign && !idCounterDrifted && (entityDiff || (resvDiff && needEcon));
                    bool needSpawnMeta = EnableAsyncPosAlign && (entityDiff || peerState.LastClientMissingOnClient > 0);
                    bool needAnySync = EnableAsyncPosAlign && (posDiff || lifeDiff || entityDiff || needEcon || needProd || aggroDiff);
                    int awakeDyn = Math.Max(0, LockstepClock.SyncedDynamicBodyCount - ZombieSimulationLodManager.LastTickDormantZombieCount);
                    double effectivePosCooldownMs = awakeDyn > 18000
                        ? AsyncPosAlignCooldownMs * 1.5
                        : AsyncPosAlignCooldownMs;
                    double effectiveSoftCooldownMs = awakeDyn > 18000
                        ? AsyncSoftPosAlignCooldownMs * 1.75
                        : AsyncSoftPosAlignCooldownMs;
                    if (hasStage2Detail && needAnySync && (now - peerLastPosSyncMs >= effectivePosCooldownMs))
                    {
                        _peerLastPosSyncSentTicks[senderId] = now;
                        bool applyLife = EnableAsyncPosAlign;
                        bool applyPos = applyLife && (posDiff || aggroDiff || entityDiff)
                            && (now - peerLastFullPosAlignMs >= effectiveSoftCooldownMs);
                        if (applyPos)
                            _peerLastFullPosAlignSentTicks[senderId] = now;
                        bool needTargetMeta = EnableAsyncPosAlign && (applyPos || aggroDiff);
                        ushort lifeEntMask = (lifeDiff || entityDiff || resvDiff) ? ComputeLifeOrEntityDiffBucketMask(in host, in client) : (ushort)0;
                        ushort posMask = (posDiff && (applyPos || needTargetMeta)) ? ComputeDiffBucketMask(in host, in client) : (ushort)0;
                        ushort mask = (ushort)(lifeEntMask | posMask);
                        if (mask == 0 && (lifeDiff || entityDiff || resvDiff || aggroDiff)) mask = 0xFFFF;
                        TrySendPosDriftSync(
                            senderId,
                            tick,
                            applyLifeCorrection: applyLife,
                            applyPosCorrection: applyPos,
                            bucketMask: mask,
                            includeStatic: (lifeDiff || entityDiff || resvDiff),
                            applyEcon: needEcon,
                            applyProd: needProd,
                            includeStructMeta: needStructMeta,
                            includeTargetMeta: needTargetMeta,
                            includeSpawnMeta: needSpawnMeta,
                            idCounterDrifted: idCounterDrifted);
                    }
                    continue;
                }

                if (projDiff)
                {
                    // Projectiles are short-lived; their effect shows up as HP, which is corrected above.
                    peerState.ConsecutiveProjOnlyMismatch++;
                    peerState.ConsecutiveHardMismatch = 0;
                    if (peerState.ConsecutiveProjOnlyMismatch == 1 || ModLogger.IsVerbose || now < _lastChecksumSoftLogMs || (now - _lastChecksumSoftLogMs) >= ChecksumSummaryIntervalMs)
                    {
                        _lastChecksumLogKind = "PROJ";
                        _lastChecksumSoftLogMs = now;
                        ModLogger.Warn($"[StateChecksum] TRANSIENT PROJ DIFF Client({senderId}) at Tick {tick} (Life/Aggro/Entity/Econ MATCH; PosDiff={posDiff} CoarseDiff={coarsePosDiff}, streak={peerState.ConsecutiveProjOnlyMismatch}).");
                    }
                    if (EnableAsyncPosAlign && hasStage2Detail && (posDiff || coarsePosDiff) && (now - peerLastFullPosAlignMs >= AsyncSoftPosAlignCooldownMs))
                    {
                        _peerLastFullPosAlignSentTicks[senderId] = now;
                        _peerLastPosSyncSentTicks[senderId] = now;
                        TrySendPosDriftSync(
                            senderId,
                            tick,
                            applyLifeCorrection: true,
                            applyPosCorrection: true,
                            bucketMask: ComputeDiffBucketMask(in host, in client),
                            includeStatic: false,
                            includeTargetMeta: false,
                            idCounterDrifted: idCounterDrifted);
                    }
                    continue;
                }

                // Pure position drift (or same-count sub-tile aggro oscillation): NO real combat/economy divergence!
                peerState.ConsecutiveProjOnlyMismatch = 0;
                peerState.ConsecutiveHardMismatch = 0;
                bool firstSoft = !string.Equals(_lastChecksumLogKind, "SOFT", StringComparison.Ordinal);
                if (firstSoft || ModLogger.IsVerbose || now < _lastChecksumSoftLogMs || (now - _lastChecksumSoftLogMs) >= ChecksumSummaryIntervalMs)
                {
                    string softSuffix = _suppressedChecksumSoftCount > 0 ? $" (+{_suppressedChecksumSoftCount} soft checks)" : string.Empty;
                    _suppressedChecksumSoftCount = 0;
                    _lastChecksumLogKind = "SOFT";
                    _lastChecksumSoftLogMs = now;
                    string modeLabel = pureLockstepNoAsync ? "det_lockstep" : EffectiveResyncMode;
                    if (softAggroDrift)
                    {
                        ModLogger.Warn($"[StateChecksum] SOFT AGGRO/POS DRIFT Client({senderId}) at Tick {tick} (AggroCount={host.AggroZombieCount}/{client.AggroZombieCount}; Life/Entity/Proj/Econ/Coarse MATCH, mode={modeLabel}).{softSuffix}");
                    }
                    else
                    {
                        ModLogger.Warn($"[StateChecksum] SOFT POS DRIFT Client({senderId}) at Tick {tick} (Life/Aggro/Entity/Proj/Econ MATCH! CoarseDiff={coarsePosDiff}, mode={modeLabel}).{softSuffix}");
                    }
                    if (ModLogger.IsVerbose)
                    {
                        ModLogger.Info($"[StateChecksum]   Host   : {hostSummary ?? "(none)"}");
                        ModLogger.Info($"[StateChecksum]   Client : {clientSummary ?? "(none)"}");
                    }
                }
                else
                {
                    _suppressedChecksumSoftCount++;
                }

                if (IsStrictMode)
                {
                    if (hasStage2Detail && now - peerLastPosSyncMs >= 2000.0)
                    {
                        _peerLastPosSyncSentTicks[senderId] = now;
                        TrySendPosDriftSync(senderId, tick, applyLifeCorrection: false, applyPosCorrection: false, bucketMask: ComputeDiffBucketMask(in host, in client), includeStatic: false, idCounterDrifted: idCounterDrifted);
                    }
                    if (EnableAutoResync && !IsAnySnapshotSyncActive && (now - _lastAutoResyncTicks >= AutoResyncCooldownMs))
                    {
                        _lastAutoResyncTicks = now;
                        ModLogger.WarnImmediate($"[CoopSessionManager] Auto-resync triggered after DESYNC (strict pos, Client({senderId})) at Tick {tick}.");
                        RequestSnapshotBroadcast();
                    }
                }
                else
                {
                    peerState.ConsecutiveSubCoarsePosDrift = (!coarsePosDiff && !softAggroDrift)
                        ? peerState.ConsecutiveSubCoarsePosDrift + 1
                        : 0;

                    if (EnableAsyncPosAlign && hasStage2Detail && (now - peerLastFullPosAlignMs >= AsyncSoftPosAlignCooldownMs))
                    {
                        _peerLastFullPosAlignSentTicks[senderId] = now;
                        _peerLastPosSyncSentTicks[senderId] = now;
                        TrySendPosDriftSync(
                            senderId,
                            tick,
                            applyLifeCorrection: true,
                            applyPosCorrection: true,
                            bucketMask: ComputeDiffBucketMask(in host, in client),
                            includeStatic: false,
                            includeTargetMeta: softAggroDrift || coarsePosDiff || peerState.ConsecutiveSubCoarsePosDrift >= 2,
                            idCounterDrifted: idCounterDrifted);
                    }
                    else if (!EnableAsyncPosAlign && ModLogger.IsVerbose && hasStage2Detail && (now - peerLastPosSyncMs >= 4000.0))
                    {
                        _peerLastPosSyncSentTicks[senderId] = now;
                        TrySendPosDriftSync(
                            senderId,
                            tick,
                            applyLifeCorrection: false,
                            applyPosCorrection: false,
                            bucketMask: ComputeDiffBucketMask(in host, in client),
                            includeStatic: true,
                            includeTargetMeta: false,
                            idCounterDrifted: idCounterDrifted);
                    }
                }
            }

            foreach (var pid in resolvedPeers)
                byPeer.Remove(pid);
            if (byPeer.Count == 0)
                _clientTickDigests.Remove(tick);
        }

        private static bool IntArraysEqual(int[] a, int[] b)
        {
            int alen = a != null ? a.Length : 0;
            int blen = b != null ? b.Length : 0;
            if (alen != blen) return false;
            for (int i = 0; i < alen; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }

        private static void FlushHostMidpointPacketsNow()
        {
            if (Transport == null || !Transport.IsHost || !IsInSyncedLevel
                || Transport.ConnectedPeers == null || Transport.ConnectedPeers.Count <= 1)
                return;
            while (ZombieMidpointCanceller.TryDequeueHostOutgoingPacket(out byte[] midpointPayload))
            {
                try
                {
                    byte[] payloadCopy = midpointPayload;
                    Transport.Broadcast(SendChannel.UnreliableSequenced, PacketType.ZombieMidpointSync, w => w.Write(payloadCopy));
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[ZombieMidpoint] Host broadcast failed: {ex.Message}");
                }
            }
        }

        internal static int GetClientPreLogicPhysicsCushionTicks(int curTick)
        {
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || Transport.IsHost)
                return 0;
            if (!EnableAsyncPosAlign || IsStrictMode || Testing.DeterministicReplayVerifier.IsRunning)
                return 0;
            if (LockstepClock.PausedBySession || _levelEndedSynced || GameBridge.IsLevelEnded())
                return 0;
            if (_clientHostInModalPause && DXHelper_Environment.Ticks <= _clientHostPauseKeepaliveUntilTicks)
                return 0;

            lock (_pendingTurnCommands)
            {
                foreach (var kv in _pendingTurnCommands)
                {
                    if (kv.Key < curTick) continue;
                    var list = kv.Value;
                    if (list == null) continue;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var c = list[i];
                        if (c != null && (c.Type == NetCommandType.SetPaused || c.Type == NetCommandType.MayorVoteOrSelect))
                            return 0;
                    }
                }
            }
            if (IsFastLocalPath)
                return 1;
            return Math.Min(4, Math.Max(1, InputDelayTicks + 1));
        }

        internal static byte ResolveAuthoritativeIncomingCommandPlayerId(NetCommand cmd, byte senderFactionSlot, bool? isMultiFactionOverride = null)
        {
            bool multiActive = isMultiFactionOverride ?? IsMultiFactionActive;
            if (cmd != null
                && cmd.Type == NetCommandType.PickupItem
                && multiActive
                && FactionOwnershipTracker.IsInitialized
                && cmd.ExecutorEntityIds != null
                && cmd.ExecutorEntityIds.Length > 0
                && cmd.ExecutorEntityIds[0] != 0UL)
            {
                byte owner = FactionOwnershipTracker.GetOwner(cmd.ExecutorEntityIds[0]);
                if (owner == 0)
                {
                    DXEntity picker = DXGame.Current?.GetEntityByID(cmd.ExecutorEntityIds[0]);
                    if (picker != null && !picker.Disposed)
                        owner = FactionOwnershipTracker.ResolveOrAssignOwner(picker);
                }
                if (owner >= 1 && owner <= 3)
                    return owner;
            }
            return senderFactionSlot;
        }

        internal static bool IsLocallyControlledPlayerUnitForPreSync(DXEntity ent)
        {
            if (ent == null || GameBridge.IsZombieType(ent.GetType()))
                return false;
            byte localPid = CommandInterceptor.LocalPlayerId;
            if (IsControllerUnitPosSyncActive)
            {
                byte ctrlOwner = ResolveEffectiveControllerOwner(ent, out _);
                if (ctrlOwner == localPid || (ctrlOwner > 1 && IsFactionSlotOnline(ctrlOwner)))
                    return true;
            }
            int curTick = DXGame.Current?.IAIterationInt ?? 0;
            return TryGetActiveUnitOwner(ent.ID, curTick, ent, out byte ownerId) && ownerId == localPid;
        }
    }
}
