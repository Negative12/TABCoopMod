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
        /// <summary>
        /// Host exports the current level and broadcasts a fresh snapshot. Reused by
        /// manual/auto resync and by late join; existing clients reload for determinism.
        /// </summary>
        public static void RequestSnapshotBroadcast()
        {
            if (Transport == null || !Transport.IsHost || GameBridge.CurrentLevelState == null)
                return;
            _pendingHostSnapshotExport = true;
        }

        /// <summary>
        /// Manual resync requested from the in-game button / F9.
        /// Host: export and broadcast a fresh snapshot. Client: ask the Host to do it.
        /// </summary>
        public static bool RequestManualResync()
        {
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null)
                return false;

            if (GameBridge.IsLevelEnded())
            {
                GameBridge.ShowTopBanner(Loc.T("sync.manual_ended"), Color.Orange, 1600);
                return false;
            }

            if (IsAnySnapshotSyncActive)
            {
                GameBridge.ShowTopBanner(Loc.T("sync.manual_busy"), Color.Gold, 1600);
                return false;
            }

            double now = DXHelper_Environment.Ticks;
            if (now - _lastManualResyncRequestTicks < ManualResyncCooldownMs && now >= _lastManualResyncRequestTicks)
            {
                GameBridge.ShowTopBanner(Loc.T("sync.manual_cooldown"), Color.Gold, 1400);
                return false;
            }
            _lastManualResyncRequestTicks = now;

            if (Transport.IsHost)
            {
                _lastAutoResyncTicks = now;
                ResetTieredResyncState();
                ModLogger.WarnImmediate("[CoopSessionManager] Manual resync requested by Host.");
                GameBridge.ShowTopBanner(Loc.T("sync.manual_host_export"), Color.Cyan, 3000);
                RequestSnapshotBroadcast();
                return true;
            }

            ModLogger.Info("[CoopSessionManager] Manual resync requested by Client; asking Host.");
            Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.ManualResyncRequest, _ => { });
            GameBridge.ShowTopBanner(Loc.T("sync.manual_client_req"), Color.Cyan, 2200);
            return true;
        }

        /// <summary>
        /// Called by the game-menu open hook before the vanilla menu is allowed to open.
        /// In co-op, first apply a synchronized pause, then open the menu on a later frame.
        /// </summary>
        public static void RequestOpenGameMenuAfterPause()
        {
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null)
                return;
            if (LockstepClock.PausedBySession)
            {
                _pendingOpenGameMenuAfterPause = false;
                _pendingOpenGameMenuRequestedAtTicks = -1.0;
                _allowDirectGameMenuOpenOnce = true;
                GameBridge.OpenLevelGameMenu();
                return;
            }

            double now = DXHelper_Environment.Ticks;
            if (_pendingOpenGameMenuAfterPause)
            {
                if (now - _pendingOpenGameMenuRequestedAtTicks >= 250.0)
                {
                    _pendingOpenGameMenuAfterPause = false;
                    _pendingOpenGameMenuRequestedAtTicks = -1.0;
                    _allowDirectGameMenuOpenOnce = true;
                    GameBridge.OpenLevelGameMenu();
                }
                return;
            }

            _pendingOpenGameMenuAfterPause = true;
            _pendingOpenGameMenuRequestedAtTicks = now;
            PauseSyncController.RequestPause(true);
        }

        internal static bool ConsumeDirectGameMenuBypass()
        {
            if (!_allowDirectGameMenuOpenOnce) return false;
            _allowDirectGameMenuOpenOnce = false;
            return true;
        }

        internal static void NotifyCoopGameMenuOpened()
        {
            if (!IsSessionActive || !IsInSyncedLevel) return;
            _coopGameMenuModalOpened = true;
            if (!DXVision.GUI.DXModalScreen.IsInModal
                && !LockstepClock.PausedBySession
                && DXGame.Current != null && DXGame.Current.Paused)
            {
                _coopGameMenuModalOpened = false;
                DXGame.Current.Paused = false;
            }
        }

        public static void CancelPendingGameMenuOpen()
        {
            _pendingOpenGameMenuAfterPause = false;
            _pendingOpenGameMenuRequestedAtTicks = -1.0;
        }

        /// <summary>
        /// Snapshots the local player's 1..8 control groups (as deterministic entity IDs) right
        /// before an in-game Auto-resync reload replaces ZXLevelState. Gated on
        /// _hasEnteredSyncedLevelInMatch so initial lobby loads never overwrite a loaded save's
        /// groups or leak groups from an earlier match.
        /// </summary>
        private static void CaptureLocalControlGroupsForMidGameReload()
        {
            if (!_hasEnteredSyncedLevelInMatch || GameBridge.CurrentLevelState == null)
                return;
            if (_pendingResyncSelectionGroups != null)
                return;
            _pendingResyncSelectionGroups = GameBridge.CaptureSelectionGroupEntityIds();
        }

        /// <summary>
        /// Restores the locally captured 1..8 control groups onto the newly loaded ZXLevelState
        /// after OnLevelLoadComplete. Control groups are local-only per Archon player and are not
        /// present in the Host's snapshot for Clients.
        /// </summary>
        private static void RestoreLocalControlGroupsAfterMidGameReload()
        {
            var saved = _pendingResyncSelectionGroups;
            _pendingResyncSelectionGroups = null;
            if (saved != null)
                GameBridge.RestoreSelectionGroupEntityIds(saved);
        }

        /// <summary>
        /// Exports the Host's current level state into a temporary .zxsav + .zxcheck pair
        /// and streams it to all connected peers in 32KB chunks.
        /// </summary>
        public static void BroadcastCurrentLevelSnapshot()
        {
            if (Transport == null || !Transport.IsHost || GameBridge.CurrentLevelState == null)
                return;

            double wasGameSpeed = DXGame.Current.GameSpeed;
            bool wasPausedBefore = LockstepClock.PausedBySession;
            bool wasInputEnabled = DXGame.Current != null && DXGame.Current.InputEnabled;
            bool wasInSyncedLevel = IsInSyncedLevel;
            bool wasInterceptionEnabled = CommandInterceptor.IsInterceptionEnabled;
            bool enteredReloadTransition = false;
            bool reloadLaunchStarted = false;
            string newlyAcquiredTempSavPath = null;
            try
            {
                Determinism.DeterministicSandboxPatches.FlushPendingAsyncTick(DXGame.Current);
                Determinism.DeterministicSandboxPatches.ResetAsyncTickState();
                CustomLevelAssetSync.HostBroadcastIfNeeded();
                CaptureLocalControlGroupsForMidGameReload();
                DXGame.Current.Paused = true;

                string savPath = GameBridge.CreateUniqueTempSnapshotSavPath("lvl");
                string savStem = Path.GetFileNameWithoutExtension(savPath);
                string chkPath = Path.ChangeExtension(savPath, ".zxcheck");
                GameBridge.AcquireTempSnapshotUseMarker(savPath);
                newlyAcquiredTempSavPath = savPath;

                if (IsMultiFactionActive)
                {
                    if (!FactionOwnershipTracker.IsInitialized)
                    {
                        if (FactionOwnershipTracker.HasPendingCcOwners)
                        {
                            byte[] slots = GetOccupiedFactionSlotsSorted();
                            FactionOwnershipTracker.AssignInitialOwnershipFromLevel(slots.Length, slots);
                        }
                        else
                        {
                            ModLogger.Warn("[CoopSessionManager] Multi-Faction active without initialized or pending generated CCs; reverting non-mod map to Archon Vanilla.");
                            FactionOwnershipTracker.Reset(preservePendingGeneration: false);
                            ApplySyncedMultiFactionSettings(CoopGameMode.Archon, MultiFactionDefeatRule.AllBasesLost);
                            ApplySyncedBalancePreset(CoopBalancePreset.Vanilla);
                            SyncLocalFactionSlotFromRoster();
                            BroadcastLobbyRoster();
                            CoopTechManager.RefreshSceneStateAfterLoad();
                        }
                    }
                }

                string curSaveName = GameBridge.CurrentGameStateName;
                if (!string.IsNullOrWhiteSpace(curSaveName)
                    && !string.Equals(curSaveName, "coop_host_snapshot", StringComparison.OrdinalIgnoreCase)
                    && !GameBridge.IsTempSnapshotStem(curSaveName))
                {
                    HostOriginalSaveName = curSaveName;
                }

                ModLogger.Info($"[CoopSessionManager] Exporting Host snapshot to {savPath}...");
                GameBridge.WriteSaveFile(savPath);

                byte[] savBytes = File.ReadAllBytes(savPath);
                string chkText = File.Exists(chkPath) ? File.ReadAllText(chkPath) : string.Empty;
                int syncSeed = CurrentSessionSeed;
                long idCounter = LockstepClock.CurrentSyncedEntityIdCounter;

                ResetSyncTrackingState();
                CustomLevelRuntimeManager.ResetTransientRuntimeStateForReload();
                _pendingTurnCommands.Clear();
                _hostTurnBuffer.Clear();
                _hostSymmetricQueue.Clear();
                _localOutgoingQueue.Clear();
                CommandInterceptor.ClearPendingLocalBuilds();
            CampaignHubSyncManager.HostSwarmStartWaveDispatchPending = false;
            GameBridge.ClearCustomCommandCategory();
                _hostSealedPauseAtTick = -1;

                bool hasRemotePeers = Transport.ConnectedPeers != null && Transport.ConnectedPeers.Count > 1;
                if (!hasRemotePeers)
                {
                    newlyAcquiredTempSavPath = null;
                    GameBridge.ReleaseAndDeleteTempSnapshot(savPath);
                    LockstepClock.ApplyDeterministicLevelBaseline(syncSeed, idCounter);
                    _syncedBarrierEpochTick = DXGame.Current?.IAIterationInt ?? 0;
                    EnterSyncedLevel();
                    _awaitingClientSnapshotAck = false;
                    _awaitingClientAckStartTicks = -1.0;
                    _hostSnapshotReloadPending = false;
                    _hostWaitingOwnReload = false;
                    _clientSnapshotAckReceived = false;
                    _clientSnapshotAckPeers.Clear();
                    return;
                }

                // Exit synced-level state during symmetric reload so neither peer runs ticks/inputs early.
                enteredReloadTransition = true;
                IsInSyncedLevel = false;
                CommandInterceptor.IsInterceptionEnabled = false;
                LockstepClock.SetSessionPause(true);
                if (DXGame.Current != null) DXGame.Current.InputEnabled = false;

                _hostSnapshotReloadPending = true;
                _hostWaitingOwnReload = true;
                _clientSnapshotAckReceived = false;
                _clientSnapshotAckPeers.Clear();
                _awaitingClientSnapshotAck = false;
                _awaitingClientAckStartTicks = -1.0;

                if (!IsLocalLoopbackSession)
                {
                    // Distinct machines / disks (Steam P2P or LAN TCP): enqueue snapshot chunks immediately BEFORE
                    // Host starts its own symmetric reload so network streaming and Host reload run in parallel.
                    _pendingBroadcastSavBytes = null;
                    _pendingBroadcastChkText = null;
                    _pendingBroadcastStem = string.Empty;
                    BroadcastSnapshotChunksToClients(savBytes, chkText, syncSeed, idCounter, savStem);
                    string modeTag = IsLanSession ? "LAN TCP" : "Steam P2P";
                    ModLogger.InfoImmediate($"[CoopSessionManager] Parallel {modeTag} reload: queued snapshot ({savBytes.Length:N0} bytes, stem={savStem}) before starting Host reload of {savPath}...");
                }
                else
                {
                    // Local loopback shares the same Saves directory, so Host reloads
                    // first and deletes its temp file before streaming to avoid file-lock collisions.
                    _pendingBroadcastSavBytes = savBytes;
                    _pendingBroadcastChkText = chkText;
                    _pendingBroadcastSeed = syncSeed;
                    _pendingBroadcastIdCounter = idCounter;
                    _pendingBroadcastStem = savStem;
                    ModLogger.Info($"[CoopSessionManager] Host starting symmetric reload of {savPath} ({savBytes.Length:N0} bytes) before broadcasting...");
                }

                CleanupHostTempSnapshotPath();
                _activeHostTempSnapshotPath = savPath;
                newlyAcquiredTempSavPath = null;
                _activeSnapshotFileStem = savStem;
                LockstepClock.EnableDeterministicSandbox(syncSeed);
                LockstepClock.RequestPostLoadCalibration(syncSeed, idCounter);
                if (DXGame.Current != null && DXGame.Current.Paused) DXGame.Current.Paused = false;
                GameBridge.PrepareForProgrammaticLoad();
                GameBridge.LoadSaveFileAndEnter(savPath);
                reloadLaunchStarted = true;
                _kickingLoadFade = true;
                _loadFadeKickFrames = 0;
                _loadFadeKickStartTicks = -1.0;

                GameBridge.ShowTopBanner(Loc.F("sync.reloading_host_snap", savBytes.Length / 1024), Color.Cyan, 2500);
            }
            catch (Exception ex)
            {
                ModLogger.Error("[CoopSessionManager] Failed to broadcast level snapshot", ex);
                if (!string.IsNullOrEmpty(newlyAcquiredTempSavPath))
                {
                    GameBridge.ReleaseAndDeleteTempSnapshot(newlyAcquiredTempSavPath);
                    newlyAcquiredTempSavPath = null;
                }
                _pendingBroadcastSavBytes = null;
                _pendingBroadcastChkText = null;
                _pendingBroadcastStem = string.Empty;
                _hostSnapshotReloadPending = false;
                _hostWaitingOwnReload = false;
                _awaitingClientSnapshotAck = false;
                _awaitingClientAckStartTicks = -1.0;
                _lateJoinInProgress = false;
                _lateJoinPeerId = 0;
                if (_lateJoinForcedPause)
                {
                    _lateJoinForcedPause = false;
                    LockstepClock.SetSessionPause(false);
                }
                if (enteredReloadTransition && !reloadLaunchStarted && GameBridge.CurrentLevelState != null)
                {
                    CleanupHostTempSnapshotPath();
                    IsInSyncedLevel = wasInSyncedLevel;
                    CommandInterceptor.IsInterceptionEnabled = wasInterceptionEnabled;
                    LockstepClock.SetSessionPause(wasPausedBefore);
                    try { if (DXGame.Current != null) DXGame.Current.InputEnabled = wasInputEnabled; } catch { }
                }
            }
            finally
            {
                // Never restore a zero speed: that would look like an engine pause and stall the
                // host heartbeat. Session pauses are handled separately via LockstepClock.PausedBySession.
                try { DXGame.Current.GameSpeed = wasGameSpeed > 0.0 ? wasGameSpeed : 1.0; } catch { }
                try { if (DXGame.Current != null && DXGame.Current.Paused) DXGame.Current.Paused = false; } catch { }
                if (_awaitingClientSnapshotAck || _hostWaitingOwnReload)
                {
                    LockstepClock.SetSessionPause(true);
                }
            }
        }

        private static void ClearActiveSnapshotCache()
        {
            _activeSnapshotSavBytes = null;
            _activeSnapshotTotalChunks = 0;
            _activeSnapshotCheckContent = string.Empty;
            _activeSnapshotFileStem = string.Empty;
            _activeSnapshotSeed = 0;
            _activeSnapshotIdCounter = 0;
            _activeSnapshotToken = 0;
            _snapshotTxTotalBytes = 0;
            _hostSnapshotBarrierAbsoluteStartTicks = -1.0;
            _hostPeerLastPendingBytes.Clear();
            _hostPeerMinPendingBytes.Clear();
            _hostPeerTxRateBps.Clear();
            _hostPeerLastRateSampleTicks.Clear();
            _hostPeerSnapshotStatus.Clear();
            _hostPeerInitialTxDone.Clear();
            _hostPeerRetransmitting.Clear();
            _hostSnapshotChunkOrderedSentTicks.Clear();
            _hostSnapshotBeginOrderedSentTicks.Clear();
        }

        private static void BroadcastSnapshotChunksToClients(byte[] savBytes, string chkText, int syncSeed, long idCounter, string savStem = null)
        {
            if (savBytes == null || Transport == null || !Transport.IsHost) return;
            int totalChunks = (savBytes.Length + ChunkSizeBytes - 1) / ChunkSizeBytes;
            _activeSnapshotSavBytes = savBytes;
            _activeSnapshotTotalChunks = totalChunks;
            _activeSnapshotCheckContent = chkText ?? string.Empty;
            _activeSnapshotFileStem = string.IsNullOrWhiteSpace(savStem)
                ? (_activeSnapshotFileStem ?? string.Empty)
                : savStem;
            _activeSnapshotSeed = syncSeed;
            _activeSnapshotIdCounter = idCounter;
            _activeSnapshotToken = unchecked(++_hostSnapshotTokenSeq);
            if (_activeSnapshotToken == 0) _activeSnapshotToken = ++_hostSnapshotTokenSeq;
            int txToken = _activeSnapshotToken;
            _snapshotTxTotalBytes = savBytes.Length;
            _hostPeerLastPendingBytes.Clear();
            _hostPeerMinPendingBytes.Clear();
            _hostPeerTxRateBps.Clear();
            _hostPeerLastRateSampleTicks.Clear();
            _hostPeerSnapshotStatus.Clear();
            _hostPeerInitialTxDone.Clear();
            _hostPeerRetransmitting.Clear();
            _hostSnapshotChunkOrderedSentTicks.Clear();
            _hostSnapshotBeginOrderedSentTicks.Clear();
            _clientSnapshotAckReceived = false;
            _clientSnapshotAckPeers.Clear();
            _awaitingClientSnapshotAck = true;
            double startTicks = DXHelper_Environment.Ticks;
            _awaitingClientAckStartTicks = startTicks;
            _hostSnapshotBarrierAbsoluteStartTicks = startTicks;
            ModLogger.InfoImmediate($"[CoopSessionManager] Broadcasting Snapshot ({savBytes.Length:N0} bytes in {totalChunks} chunks, stem={_activeSnapshotFileStem}, seed={syncSeed}, idCounter={idCounter}, token={txToken})...");
            GameBridge.ShowTopBanner(Loc.T("sync.waiting_client_load"), Color.Cyan, 4000);
            string txStem = _activeSnapshotFileStem ?? string.Empty;
            Transport.Broadcast(SendChannel.ReliableOrdered, PacketType.SnapshotBegin, w =>
            {
                w.Write(savBytes.Length);
                w.Write(totalChunks);
                w.Write(chkText ?? string.Empty);
                w.Write(syncSeed);
                w.Write(idCounter);
                w.Write(txStem);
                w.Write(txToken);
            });
            for (int i = 0; i < totalChunks; i++)
            {
                int offset = i * ChunkSizeBytes;
                int len = Math.Min(ChunkSizeBytes, savBytes.Length - offset);
                int chunkIndex = i;
                Transport.Broadcast(SendChannel.ReliableOrdered, PacketType.SnapshotChunk, w =>
                {
                    w.Write(chunkIndex);
                    w.Write(len);
                    w.Write(savBytes, offset, len);
                    w.Write(txToken);
                });
            }

            double postEnqueueTicks = DXHelper_Environment.Ticks;
            if (Transport is ITransportDiagnostics diag)
            {
                foreach (var p in GetEffectivePeers())
                {
                    if (p.PlayerId == 1) continue;
                    if (diag.IsSnapshotPeerOrderedStream(p.PlayerId))
                    {
                        _hostSnapshotBeginOrderedSentTicks[p.PlayerId] = postEnqueueTicks;
                        for (int i = 0; i < totalChunks; i++)
                            _hostSnapshotChunkOrderedSentTicks[((ulong)p.PlayerId << 32) | (uint)i] = postEnqueueTicks;
                    }
                    if (diag.TryGetPeerOutboundBulkPendingBytes(p.PlayerId, out long initPending))
                    {
                        long clampedInit = Math.Max(0L, initPending);
                        _hostPeerLastPendingBytes[p.PlayerId] = clampedInit;
                        _hostPeerMinPendingBytes[p.PlayerId] = clampedInit;
                        _hostPeerLastRateSampleTicks[p.PlayerId] = postEnqueueTicks;
                    }
                }
            }
        }

        private static void UpdateHostSnapshotBarrierProgress(double now)
        {
            if (Transport == null || !Transport.IsHost || !_awaitingClientSnapshotAck) return;
            var diag = Transport as ITransportDiagnostics;
            if (diag == null) return;

            foreach (var p in GetEffectivePeers())
            {
                byte pid = p.PlayerId;
                if (pid == 1) continue;
                if (!diag.TryGetPeerOutboundBulkPendingBytes(pid, out long rawPending))
                    continue;

                long pending = Math.Max(0L, rawPending);
                if (pending <= 0)
                {
                    _hostPeerInitialTxDone.Add(pid);
                    _hostPeerRetransmitting.Remove(pid);
                }
                if (!_hostPeerLastPendingBytes.TryGetValue(pid, out long prevPending))
                {
                    _hostPeerLastPendingBytes[pid] = pending;
                    _hostPeerMinPendingBytes[pid] = pending;
                    _hostPeerLastRateSampleTicks[pid] = now;
                    continue;
                }

                // Renew the post-transfer ack timeout ONLY when initial outbound snapshot bytes reach a
                // strictly lower watermark (> 0 -> lower). Once a peer's snapshot queue drains to 0,
                // subsequent fluctuations can never reset the barrier timeout forever.
                if (!_hostPeerMinPendingBytes.TryGetValue(pid, out long minPending))
                    minPending = prevPending;
                if (!_clientSnapshotAckPeers.Contains(pid) && !_hostPeerInitialTxDone.Contains(pid) && minPending > 0 && pending < minPending)
                {
                    _hostPeerMinPendingBytes[pid] = pending;
                    _awaitingClientAckStartTicks = now;
                }

                double lastSampleTicks = _hostPeerLastRateSampleTicks.TryGetValue(pid, out double st) ? st : now;
                double dtMs = now - lastSampleTicks;
                if (dtMs >= 200.0)
                {
                    long drained = Math.Max(0L, prevPending - pending);
                    double instBps = drained * 1000.0 / dtMs;
                    double prevRate = _hostPeerTxRateBps.TryGetValue(pid, out double r) ? r : 0.0;
                    _hostPeerTxRateBps[pid] = prevRate <= 1.0 ? instBps : (prevRate * 0.65 + instBps * 0.35);
                    _hostPeerLastPendingBytes[pid] = pending;
                    _hostPeerLastRateSampleTicks[pid] = now;
                }
                else if (pending > prevPending)
                {
                    // Retransmit or SnapshotChunkRequest added bytes; re-anchor sample baseline cleanly.
                    _hostPeerLastPendingBytes[pid] = pending;
                    _hostPeerLastRateSampleTicks[pid] = now;
                }
            }
        }

        private static string FormatTransferRate(double bytesPerSec)
        {
            if (bytesPerSec <= 512.0) return "-- KB/s";
            double kbps = bytesPerSec / 1024.0;
            if (kbps >= 1024.0)
                return $"{kbps / 1024.0:F2} MB/s";
            return $"{kbps:F0} KB/s";
        }

        private static string FormatShortEta(long remainingBytes, double bytesPerSec)
        {
            if (remainingBytes <= 0 || bytesPerSec <= 1024.0) return string.Empty;
            int sec = (int)Math.Ceiling(remainingBytes / bytesPerSec);
            if (sec <= 0) return string.Empty;
            if (sec >= 60)
                return Loc.F("snap.eta_min", sec / 60, sec % 60);
            return Loc.F("snap.eta_sec", sec);
        }

        public static bool TryGetSnapshotProgressUiState(out SnapshotProgressUiState state)
        {
            state = default;
            if (!IsSessionActive || Transport == null) return false;

            if (CustomLevelAssetSync.TryGetProgressUiState(out state))
                return true;

            double now = DXHelper_Environment.Ticks;
            if (Transport.IsHost)
            {
                if (!_awaitingClientSnapshotAck || IsInSyncedLevel)
                    return false;

                UpdateHostSnapshotBarrierProgress(now);
                int totalBytes = _snapshotTxTotalBytes > 0
                    ? _snapshotTxTotalBytes
                    : (_activeSnapshotSavBytes != null ? _activeSnapshotSavBytes.Length : 0);
                double totalMb = totalBytes / (1024.0 * 1024.0);
                var diag = Transport as ITransportDiagnostics;

                int remoteCount = 0;
                double sumProgress = 0.0;
                bool anySending = false;
                var peerParts = new List<string>(2);

                foreach (var p in GetEffectivePeers())
                {
                    if (p.PlayerId == 1) continue;
                    remoteCount++;
                    byte slot = p.EffectiveFactionSlot;
                    string shortName = p.PlayerName ?? $"P{slot}";
                    int hashIdx = shortName.IndexOf('#');
                    if (hashIdx > 0) shortName = shortName.Substring(0, hashIdx);
                    if (shortName.Length > 10) shortName = shortName.Substring(0, 10);

                    if (_clientSnapshotAckPeers.Contains(p.PlayerId))
                    {
                        sumProgress += 1.0;
                        peerParts.Add(Loc.F("snap.peer_ready", slot, shortName));
                        continue;
                    }

                    HostPeerSnapshotStatus clientSt = null;
                    if (_hostPeerSnapshotStatus.TryGetValue(p.PlayerId, out var rawSt)
                        && rawSt != null
                        && (rawSt.Token == 0 || _activeSnapshotToken == 0 || rawSt.Token == _activeSnapshotToken))
                    {
                        clientSt = rawSt;
                    }

                    if (clientSt != null && clientSt.Status == SnapshotClientStatus.Failed)
                    {
                        sumProgress += 1.0;
                        peerParts.Add(Loc.F("snap.peer_failed", slot, shortName));
                        continue;
                    }

                    if (clientSt != null && clientSt.Status == SnapshotClientStatus.LoadingLevel)
                    {
                        sumProgress += 0.98;
                        int loadSec = clientSt.StageStartTicks > 0.0 && now >= clientSt.StageStartTicks
                            ? (int)((now - clientSt.StageStartTicks) / 1000.0)
                            : 0;
                        peerParts.Add(loadSec > 0
                            ? Loc.F("snap.peer_loading_sec", slot, shortName, loadSec)
                            : Loc.F("snap.peer_loading", slot, shortName));
                        continue;
                    }

                    if (clientSt != null && clientSt.Status == SnapshotClientStatus.TransferComplete)
                    {
                        sumProgress += 0.97;
                        peerParts.Add(Loc.F("snap.peer_writing", slot, shortName));
                        continue;
                    }

                    long pending = 0;
                    string bulkRouteTag = string.Empty;
                    if (diag != null)
                    {
                        if (diag.TryGetPeerOutboundBulkPendingBytes(p.PlayerId, out long rawP))
                            pending = Math.Max(0L, rawP);
                        if (diag.TryGetPeerDiagnostics(p.PlayerId, out var pDiag)
                            && !string.IsNullOrEmpty(pDiag.BulkPathSummary)
                            && !string.Equals(pDiag.BulkPathSummary, pDiag.PathSummary, StringComparison.Ordinal))
                        {
                            bulkRouteTag = $" [{pDiag.BulkPathSummary}]";
                        }
                    }

                    bool initialTxDone = _hostPeerInitialTxDone.Contains(p.PlayerId);
                    bool clientReportedReceiving = clientSt != null && clientSt.Status == SnapshotClientStatus.Receiving;
                    bool retransmitting = _hostPeerRetransmitting.Contains(p.PlayerId);

                    if (totalBytes > 0 && pending > 0 && !initialTxDone)
                    {
                        anySending = true;
                        long sent = Math.Max(0L, totalBytes - Math.Min((long)totalBytes, pending));
                        double frac = Math.Max(0.0, Math.Min(0.99, (double)sent / totalBytes));
                        sumProgress += frac;
                        double rate = _hostPeerTxRateBps.TryGetValue(p.PlayerId, out double bps) ? bps : 0.0;
                        peerParts.Add(Loc.F("snap.peer_sending", slot, shortName, bulkRouteTag, (int)(frac * 100.0), FormatTransferRate(rate)));
                    }
                    else if (clientReportedReceiving && clientSt.ExpectedChunks > 0)
                    {
                        double frac = Math.Max(0.0, Math.Min(0.96, (double)clientSt.ReceivedChunks / clientSt.ExpectedChunks));
                        sumProgress += frac;
                        peerParts.Add(Loc.F("snap.peer_retransmit", slot, shortName, clientSt.ReceivedChunks, clientSt.ExpectedChunks));
                    }
                    else if (retransmitting)
                    {
                        sumProgress += 0.96;
                        peerParts.Add(Loc.F("snap.peer_retransmit_unknown", slot, shortName));
                    }
                    else
                    {
                        sumProgress += 0.96;
                        peerParts.Add(Loc.F("snap.peer_loading", slot, shortName));
                    }
                }

                if (remoteCount <= 0) return false;
                state.Active = true;
                state.Progress01 = (float)Math.Max(0.0, Math.Min(1.0, sumProgress / remoteCount));
                state.Title = anySending
                    ? Loc.F("snap.host_sending_title", totalMb, (int)(state.Progress01 * 100f))
                    : Loc.F("snap.host_waiting_title", totalMb);
                state.Detail = string.Join("   |   ", peerParts);
                return true;
            }
            else
            {
                if (IsInSyncedLevel) return false;

                if (_expectedChunks > 0 || _incomingChunks.Count > 0)
                {
                    if (_clientRxLastSampleTicks < 0.0)
                    {
                        _clientRxLastSampleTicks = now;
                        _clientRxLastSampleBytes = _clientReceivedSnapshotBytes;
                    }
                    else
                    {
                        double dtMs = now - _clientRxLastSampleTicks;
                        if (dtMs >= 200.0)
                        {
                            int deltaBytes = Math.Max(0, _clientReceivedSnapshotBytes - _clientRxLastSampleBytes);
                            double instBps = deltaBytes * 1000.0 / dtMs;
                            _clientSmoothedRxBps = _clientSmoothedRxBps <= 1.0
                                ? instBps
                                : (_clientSmoothedRxBps * 0.65 + instBps * 0.35);
                            _clientRxLastSampleBytes = _clientReceivedSnapshotBytes;
                            _clientRxLastSampleTicks = now;
                        }
                    }

                    double rxMb = _clientReceivedSnapshotBytes / (1024.0 * 1024.0);
                    if (_expectedSaveBytes > 0 && _expectedChunks > 0)
                    {
                        int totalBytes = _expectedSaveBytes;
                        float frac = (float)Math.Max(0.0, Math.Min(0.99, (double)_clientReceivedSnapshotBytes / totalBytes));
                        double totMb = totalBytes / (1024.0 * 1024.0);
                        string chunkPart = Loc.F("snap.chunk_count", _incomingChunks.Count, _expectedChunks);
                        string eta = totalBytes > _clientReceivedSnapshotBytes
                            ? FormatShortEta(totalBytes - _clientReceivedSnapshotBytes, _clientSmoothedRxBps)
                            : string.Empty;

                        state.Active = true;
                        state.Progress01 = frac;
                        state.Title = Loc.F("snap.client_rx_title", (int)(frac * 100f), rxMb, totMb);
                        state.Detail = string.IsNullOrEmpty(eta)
                            ? Loc.F("snap.client_rx_detail", chunkPart, FormatTransferRate(_clientSmoothedRxBps))
                            : Loc.F("snap.client_rx_detail_eta", chunkPart, FormatTransferRate(_clientSmoothedRxBps), eta);
                        return true;
                    }
                    else
                    {
                        int maxChunkIdx = 0;
                        foreach (var k in _incomingChunks.Keys)
                        {
                            if (k > maxChunkIdx) maxChunkIdx = k;
                        }
                        int minTotalChunks = Math.Max(_incomingChunks.Count + 4, maxChunkIdx + 2);
                        float estFrac = (float)Math.Max(0.05, Math.Min(0.85, (double)_incomingChunks.Count / minTotalChunks));
                        state.Active = true;
                        state.Progress01 = estFrac;
                        state.Title = Loc.F("snap.client_rx_wait_hdr_title", rxMb);
                        state.Detail = Loc.F("snap.client_rx_wait_hdr_detail", _incomingChunks.Count, FormatTransferRate(_clientSmoothedRxBps));
                        return true;
                    }
                }

                if (_clientSnapshotWriteInFlight)
                {
                    state.Active = true;
                    state.Progress01 = 1f;
                    state.Title = Loc.T("snap.client_writing_title");
                    state.Detail = Loc.T("snap.client_writing_detail");
                    return true;
                }

                if (_pendingClientSnapshotLoadPath != null || _awaitingSnapshotLoad)
                {
                    state.Active = true;
                    state.Progress01 = 1f;
                    state.Title = Loc.T("snap.client_loading_title");
                    state.Detail = Loc.T("snap.client_loading_detail");
                    return true;
                }

                if (_clientWaitingSessionStartAfterAck)
                {
                    state.Active = true;
                    state.Progress01 = 1f;
                    state.Title = Loc.T("snap.client_barrier_title");
                    state.Detail = Loc.T("snap.client_barrier_detail");
                    return true;
                }

                return false;
            }
        }

        private static void HandleHostSnapshotAckTimeout()
        {
            ModLogger.Warn($"[CoopSessionManager] Timed out ({SnapshotAckPostTransferTimeoutMs / 1000.0:F0}s without transfer/ack progress, absCap={SnapshotAckAbsoluteMaxTimeoutMs / 1000.0:F0}s) waiting for Client SnapshotLoadedAck; disconnecting timed-out peer(s) and completing barrier.");

            var unackedPeers = new List<PeerInfo>();
            foreach (var p in GetEffectivePeers())
            {
                if (p == null || p.PlayerId == 1) continue;
                if (!_clientSnapshotAckPeers.Contains(p.PlayerId))
                    unackedPeers.Add(p);
            }

            DisconnectSnapshotFailedPeers(
                unackedPeers,
                Loc.Wire("sync.snap_timeout_kick"),
                Loc.T("sync.snap_timeout_banner"),
                logPrefix: $"SnapshotLoadedAck timeout ({SnapshotAckPostTransferTimeoutMs / 1000.0:F0}s)");
        }

        private static void HandleHostClientSnapshotFailed(byte senderId, string errorDetail)
        {
            PeerInfo failedPeer = null;
            foreach (var p in GetEffectivePeers())
            {
                if (p != null && p.PlayerId == senderId)
                {
                    failedPeer = p;
                    break;
                }
            }
            if (failedPeer == null)
                return;

            string shortErr = string.IsNullOrWhiteSpace(errorDetail) ? "unknown" : errorDetail.Trim();
            if (shortErr.Length > 48) shortErr = shortErr.Substring(0, 48);
            byte slot = failedPeer.EffectiveFactionSlot;
            DisconnectSnapshotFailedPeers(
                new List<PeerInfo> { failedPeer },
                Loc.Wire("sync.snap_failed_kick"),
                Loc.F("sync.snap_failed_banner", slot, shortErr),
                logPrefix: $"Client snapshot load failure ({shortErr})");
        }

        private static void DisconnectSnapshotFailedPeers(List<PeerInfo> targetPeers, string kickWireMsg, string bannerText, string logPrefix)
        {
            if (targetPeers == null) targetPeers = new List<PeerInfo>();

            bool droppedLateJoin = false;
            for (int i = 0; i < targetPeers.Count; i++)
            {
                if (_lateJoinInProgress && _lateJoinPeerId != 0 && targetPeers[i].PlayerId == _lateJoinPeerId)
                {
                    droppedLateJoin = true;
                    break;
                }
            }
            bool preservePauseOnResume = droppedLateJoin && _lateJoinWasAlreadyPaused;
            if (droppedLateJoin)
            {
                _lateJoinInProgress = false;
                _lateJoinPeerId = 0;
                _lateJoinForcedPause = false;
                _lateJoinWasAlreadyPaused = false;
            }

            bool anyReserved = false;
            bool inActiveMatch = _hasEnteredSyncedLevelInMatch && GameBridge.CurrentLevelState != null && !GameBridge.IsLevelEnded();
            for (int i = 0; i < targetPeers.Count; i++)
            {
                var peer = targetPeers[i];
                byte playerId = peer.PlayerId;
                byte slot = peer.EffectiveFactionSlot;
                string name = !string.IsNullOrEmpty(peer.PlayerName) ? peer.PlayerName : $"Player {slot}";
                ulong steamId = peer.SteamId64;

                try
                {
                    Transport?.SendToPeer(playerId, SendChannel.ReliableCommand, PacketType.JoinRejected,
                        w => w.Write(kickWireMsg));
                }
                catch { }

                AllyStates.TryRemove(slot, out _);
                _peerSmoothedRttMs.Remove(playerId);
                _peerRttSampleTicks.Remove(playerId);
                _syncedRoomPeerLinks.Remove(playerId);
                _peerLastSimTick.Remove(playerId);
                _peerLastSimTickWallMs.Remove(playerId);
                _peerSmoothedMsptMs.Remove(playerId);
                _peerSmoothedFrameMs.Remove(playerId);
                _peerDesyncStates.Remove(playerId);
                _peerLastManualResyncRequestTicks.Remove(playerId);
                _peerLastPosSyncSentTicks.Remove(playerId);
                _peerLastFullPosAlignSentTicks.Remove(playerId);
                _hostPeerSnapshotStatus.Remove(playerId);
                _hostPeerInitialTxDone.Remove(playerId);
                _hostPeerRetransmitting.Remove(playerId);
                _lobbyRoster.RemoveAll(p => p.PlayerId == playerId);

                if (inActiveMatch)
                {
                    DisconnectedMatchPeers.RemoveAll(r =>
                        (steamId != 0UL && r.SteamId64 == steamId)
                        || r.FactionSlot == slot);
                    DisconnectedMatchPeers.Add(new DisconnectedPeerReservation
                    {
                        SteamId64 = steamId,
                        PlayerName = name,
                        FactionSlot = slot,
                        DisconnectedAtTicks = DXHelper_Environment.Ticks
                    });
                    anyReserved = true;
                }

                try { Transport?.DisconnectPeer(playerId); } catch { }
                ModLogger.Warn($"[CoopSessionManager] Disconnected Client({playerId}/P{slot}, {name}) after {logPrefix}.");
            }

            if (anyReserved && UnwrapTransport() is SteamP2PTransport steamTrans)
                steamTrans.SetLobbyJoinable(true);

            if (targetPeers.Count > 0)
            {
                UpdateAdaptiveInputDelay();
                if (inActiveMatch)
                    EnsureDisconnectAlertUpdated(broadcastToClients: true);
                BroadcastLobbyRoster();
                LobbyStateChanged?.Invoke();
                GameBridge.ShowTopBanner(bannerText, Color.Orange, 4500);
            }

            if (AreAllConnectedClientsSnapshotAcked())
            {
                _clientSnapshotAckReceived = true;
                TryCompleteHostSyncBarrier(preservePauseOnResume);

                // Safety net: ensure barrier clears and already-acked peers receive SessionStart even if anything prevented TryCompleteHostSyncBarrier().
                if (!_hostWaitingOwnReload && (_hostSnapshotReloadPending || _awaitingClientSnapshotAck))
                {
                    _hostSnapshotReloadPending = false;
                    _awaitingClientSnapshotAck = false;
                    _awaitingClientAckStartTicks = -1.0;
                    _hostSnapshotBarrierAbsoluteStartTicks = -1.0;
                    _clientSnapshotAckReceived = false;
                    _clientSnapshotAckPeers.Clear();
                    ClearActiveSnapshotCache();
                    ResetSyncTrackingState();
                    EnterSyncedLevel(preservePauseOnResume);
                    BroadcastSessionStartPacket(preservePauseOnResume);
                }
            }
        }

        private static void PrepareHostSessionStartConfig()
        {
            _useCompactWireProtocol = true;
            SyncedAdaptivePhysicsIterations = TestHarnessConfig.AdaptivePhysicsIterations;
            SyncedDeterministicPhysics = TestHarnessConfig.HasDeterministicPhysicsEnv
                ? TestHarnessConfig.DeterministicPhysics
                : ExperimentalPhysicsOverride;
            ExperimentalPhysicsOverride = SyncedDeterministicPhysics;
            SyncedExperimentalParallelLogic = TestHarnessConfig.HasExperimentalParallelLogicEnv
                ? TestHarnessConfig.ExperimentalParallelLogic
                : ExperimentalParallelLogic;
            ExperimentalParallelLogic = SyncedExperimentalParallelLogic;
            SyncedExpZone0FourColor = TestHarnessConfig.ExpZone0FourColor;
            SyncedOptHumanWatchPrecomp = TestHarnessConfig.OptHumanWatchPrecomp;
            SyncedZombieDormancy = !TestHarnessConfig.DisableZombieDormancy;
            SyncedBehaviourLod = !TestHarnessConfig.DisableBehaviourLod;
            SyncedPhys1Bypass = !TestHarnessConfig.DisablePhys1Bypass;
            SyncedOptWaveMetering = TestHarnessConfig.OptWaveMetering;
            SyncedOptRoamerStagger = TestHarnessConfig.OptRoamerStagger;
            SyncedOptFarKinematic = TestHarnessConfig.OptFarKinematic;
            SyncedWaveActiveCap = Math.Max(4000, Math.Min(100000, TestHarnessConfig.WaveActiveCap));
            SyncedFarKinematicMinActive = Math.Max(0, Math.Min(100000, TestHarnessConfig.FarKinematicMinActive));
            SyncedPhysicsPosQuantScale = Math.Max(0, Math.Min(32768, TestHarnessConfig.PhysicsQuantScale));
            SyncedPhysicsVelQuantScale = Math.Max(0, Math.Min(32768, TestHarnessConfig.PhysicsVelQuantScale));
        }

        internal static ulong ComputeSessionStartConfigDigest(
            int startTick,
            int seed,
            long idCounter,
            byte protoFlags,
            ushort posQuant,
            ushort velQuant,
            CoopBalancePreset balancePreset,
            CoopGameMode gameMode,
            MultiFactionSpawnMode spawnMode,
            MultiFactionDefeatRule defeatRule,
            bool isModCreatedLevel,
            byte swarmOptFlags,
            ushort waveCapDiv10,
            ushort farKinMinDiv10,
            byte occupiedSlotMask)
        {
            unchecked
            {
                const ulong fnvOffset = 14695981039346656037UL;
                const ulong fnvPrime = 1099511628211UL;
                ulong h = fnvOffset;
                void MixU64(ulong v)
                {
                    for (int i = 0; i < 8; i++)
                    {
                        h ^= (byte)(v >> (i * 8));
                        h *= fnvPrime;
                    }
                }
                MixU64((ulong)(uint)startTick);
                MixU64((ulong)(uint)seed);
                MixU64((ulong)idCounter);
                MixU64(protoFlags);
                MixU64(posQuant);
                MixU64(velQuant);
                MixU64((byte)balancePreset);
                MixU64((byte)gameMode);
                MixU64((byte)spawnMode);
                MixU64((byte)defeatRule);
                MixU64(isModCreatedLevel ? 1UL : 0UL);
                MixU64(swarmOptFlags);
                MixU64(waveCapDiv10);
                MixU64(farKinMinDiv10);
                MixU64(occupiedSlotMask);
                return h;
            }
        }

        private static void BroadcastSessionStartPacket(bool startPaused, byte onlyPeerId = 0)
        {
            if (Transport == null || !Transport.IsHost) return;
            PrepareHostSessionStartConfig();
            int startTick = _hasSentSessionStartInLevel && onlyPeerId != 0
                ? _lastSentSessionStartTick
                : (DXGame.Current?.IAIterationInt ?? 0);
            long idCounter = _hasSentSessionStartInLevel && onlyPeerId != 0
                ? _lastSentSessionStartIdCounter
                : LockstepClock.CurrentSyncedEntityIdCounter;
            byte protoFlags = (byte)(SessionStartProtoFlag_CompactBinary
                | (SyncedAdaptivePhysicsIterations ? SessionStartProtoFlag_AdaptivePhysIter : 0)
                | (startPaused ? SessionStartProtoFlag_StartPaused : 0)
                | (SyncedZombieDormancy ? SessionStartProtoFlag_ZombieDormancy : 0)
                | (SyncedBehaviourLod ? SessionStartProtoFlag_BehaviourLod : 0)
                | (SyncedPhys1Bypass ? SessionStartProtoFlag_Phys1Bypass : 0)
                | (!ResumeCountdownEnabled ? SessionStartProtoFlag_DisableResumeCountdown : 0)
                | (SyncedDeterministicPhysics ? SessionStartProtoFlag_DetPhysics : 0));
            byte swarmOptFlags = (byte)(
                (SyncedOptWaveMetering ? 1 : 0)
                | (SyncedOptFarKinematic ? 2 : 0)
                | (SyncedOptRoamerStagger ? 4 : 0)
                | (SyncedExperimentalParallelLogic ? SessionStartSwarmFlag_ExpParLogic : 0)
                | (SyncedExpZone0FourColor ? SessionStartSwarmFlag_ExpZone0FourColor : 0)
                | (SyncedOptHumanWatchPrecomp ? SessionStartSwarmFlag_M4Precomp : 0));
            ushort waveCapDiv10 = (ushort)Math.Max(400, Math.Min(65535, SyncedWaveActiveCap / 10));
            ushort farKinMinDiv10 = (ushort)Math.Max(0, Math.Min(65535, SyncedFarKinematicMinActive / 10));
            byte slotMask = GetOccupiedFactionSlotsMask();
            bool isModCreated = FactionOwnershipTracker.IsModCreatedLevel;
            ulong configDigest = ComputeSessionStartConfigDigest(
                startTick, CurrentSessionSeed, idCounter, protoFlags,
                (ushort)SyncedPhysicsPosQuantScale, (ushort)SyncedPhysicsVelQuantScale,
                BalancePreset, GameMode, SpawnMode, DefeatRule, isModCreated,
                swarmOptFlags, waveCapDiv10, farKinMinDiv10, slotMask);

            if (onlyPeerId == 0)
            {
                _hasSentSessionStartInLevel = true;
                _lastSentSessionStartTick = startTick;
                _syncedBarrierEpochTick = startTick;
                _lastSentSessionStartSeed = CurrentSessionSeed;
                _lastSentSessionStartIdCounter = idCounter;
                _lastSentSessionStartDelay = (byte)InputDelayTicks;
                _lastSentSessionStartProtoFlags = protoFlags;
                _lastSentSessionStartPosQuant = (ushort)SyncedPhysicsPosQuantScale;
                _lastSentSessionStartVelQuant = (ushort)SyncedPhysicsVelQuantScale;
                _lastSentSessionStartPreset = BalancePreset;
                _lastSentSessionStartSwarmOptFlags = swarmOptFlags;
                _lastSentSessionStartWaveCapDiv10 = waveCapDiv10;
                _lastSentSessionStartFarKinMinDiv10 = farKinMinDiv10;
                _lastSentSessionStartGameMode = GameMode;
                _lastSentSessionStartSpawnMode = SpawnMode;
                _lastSentSessionStartDefeatRule = DefeatRule;
                _lastSentSessionStartIsModCreated = isModCreated;
                _lastSentSessionStartSlotMask = slotMask;
                _lastSentSessionStartConfigDigest = configDigest;
                Transport.Broadcast(SendChannel.ReliableCommand, PacketType.SessionStart, w =>
                {
                    w.Write(startTick);
                    w.Write(CurrentSessionSeed);
                    w.Write(idCounter);
                    w.Write((byte)InputDelayTicks);
                    w.Write(protoFlags);
                    w.Write((ushort)SyncedPhysicsPosQuantScale);
                    w.Write((ushort)SyncedPhysicsVelQuantScale);
                    w.Write((byte)BalancePreset);
                    w.Write(swarmOptFlags);
                    w.Write(waveCapDiv10);
                    w.Write(farKinMinDiv10);
                    w.Write((byte)GameMode);
                    w.Write((byte)SpawnMode);
                    w.Write((byte)DefeatRule);
                    w.Write(isModCreated);
                    w.Write(slotMask);
                    w.Write(configDigest);
                });
            }
            else
            {
                _syncedBarrierEpochTick = _lastSentSessionStartTick;
                Transport.SendToPeer(onlyPeerId, SendChannel.ReliableCommand, PacketType.SessionStart, w =>
                {
                    w.Write(_lastSentSessionStartTick);
                    w.Write(_lastSentSessionStartSeed);
                    w.Write(_lastSentSessionStartIdCounter);
                    w.Write(_lastSentSessionStartDelay);
                    w.Write(_lastSentSessionStartProtoFlags);
                    w.Write(_lastSentSessionStartPosQuant);
                    w.Write(_lastSentSessionStartVelQuant);
                    w.Write((byte)_lastSentSessionStartPreset);
                    w.Write(_lastSentSessionStartSwarmOptFlags);
                    w.Write(_lastSentSessionStartWaveCapDiv10);
                    w.Write(_lastSentSessionStartFarKinMinDiv10);
                    w.Write((byte)_lastSentSessionStartGameMode);
                    w.Write((byte)_lastSentSessionStartSpawnMode);
                    w.Write((byte)_lastSentSessionStartDefeatRule);
                    w.Write(_lastSentSessionStartIsModCreated);
                    w.Write(_lastSentSessionStartSlotMask);
                    w.Write(_lastSentSessionStartConfigDigest);
                });
            }
        }

        private static bool AreAllConnectedClientsSnapshotAcked()
        {
            if (Transport == null || !Transport.IsHost) return false;
            foreach (var p in GetEffectivePeers())
            {
                if (p.PlayerId == 1) continue;
                if (!_clientSnapshotAckPeers.Contains(p.PlayerId))
                    return false;
            }
            return true;
        }

        private static void TryCompleteHostSyncBarrier(bool? forcedStartPaused = null)
        {
            if (Transport == null || !Transport.IsHost) return;
            if (_hostWaitingOwnReload || !_clientSnapshotAckReceived || !AreAllConnectedClientsSnapshotAcked()) return;

            _hostSnapshotReloadPending = false;
            _awaitingClientSnapshotAck = false;
            _awaitingClientAckStartTicks = -1.0;
            _clientSnapshotAckReceived = false;
            _clientSnapshotAckPeers.Clear();
            ClearActiveSnapshotCache();

            ResetSyncTrackingState();

            bool lateJoinCompleted = _lateJoinInProgress;
            byte lateJoinPeerId = _lateJoinPeerId;
            bool isSwarmDeploy = GameBridge.IsCampaignSwarmDeploymentMode();
            bool startPaused = forcedStartPaused ?? ((lateJoinCompleted && _lateJoinWasAlreadyPaused) || isSwarmDeploy);
            _lateJoinInProgress = false;
            _lateJoinPeerId = 0;
            _lateJoinForcedPause = false;
            _lateJoinWasAlreadyPaused = false;

            EnterSyncedLevel(startPaused);

            if (lateJoinCompleted)
            {
                EnsureDisconnectAlertUpdated(broadcastToClients: true);
                byte joinedSlot = GetFactionSlotForTransportId(lateJoinPeerId);
                ModLogger.Info($"[LateJoin] P{joinedSlot} (Transport P{lateJoinPeerId}) completed snapshot load; paused={startPaused}.");
                GameBridge.ShowTopBanner(
                    startPaused ? Loc.F("sync.peer_rejoined_paused", joinedSlot) : Loc.F("sync.peer_rejoined", joinedSlot),
                    Color.SpringGreen, 3000);
            }

            BroadcastSessionStartPacket(startPaused);
            int startTick = DXGame.Current?.IAIterationInt ?? 0;
            long idCounter = LockstepClock.CurrentSyncedEntityIdCounter;
            ModLogger.InfoImmediate($"[CoopSessionManager] Host+Client barrier satisfied; entered synced level and sent SessionStart at tick={startTick}, seed={CurrentSessionSeed}, inputDelay={InputDelayTicks}, physQuant={SyncedPhysicsPosQuantScale}/{SyncedPhysicsVelQuantScale}, preset={BalancePreset}, swarmOpt=(M5A={SyncedOptWaveMetering}@{SyncedWaveActiveCap},M5B={SyncedOptRoamerStagger},M6={SyncedOptFarKinematic}>={SyncedFarKinematicMinActive})!");
        }

        private static void ApplySessionStart(
            int startTick,
            int seed,
            long idCounter,
            byte hostDelay,
            byte protoFlags,
            ushort posQuant,
            ushort velQuant,
            CoopBalancePreset balancePreset = CoopBalancePreset.Balanced,
            byte swarmOptFlags = 7,
            ushort waveCapDiv10 = 2500,
            ushort farKinMinDiv10 = 1000,
            CoopGameMode? hostGameMode = null,
            MultiFactionSpawnMode? hostSpawnMode = null,
            MultiFactionDefeatRule? hostDefeatRule = null,
            bool? hostIsModCreated = null,
            byte? hostSlotMask = null,
            ulong hostConfigDigest = 0UL)
        {
            ResetSyncTrackingState();
            _syncedBarrierEpochTick = startTick;

            int localTick = DXGame.Current?.IAIterationInt ?? 0;
            byte localSlotMask = GetOccupiedFactionSlotsMask();
            bool localIsModCreated = FactionOwnershipTracker.IsModCreatedLevel;
            if (hostConfigDigest != 0UL)
            {
                ulong localPreSyncDigest = ComputeSessionStartConfigDigest(
                    localTick, _lastAssembledSeed != 0 ? _lastAssembledSeed : seed,
                    idCounter, protoFlags, posQuant, velQuant,
                    BalancePreset, GameMode, SpawnMode, DefeatRule, localIsModCreated,
                    swarmOptFlags,
                    (ushort)Math.Max(400, Math.Min(65535, Math.Max(4000, Math.Min(100000, (int)waveCapDiv10 * 10)) / 10)),
                    (ushort)Math.Max(0, Math.Min(65535, Math.Max(0, Math.Min(100000, (int)farKinMinDiv10 * 10)) / 10)),
                    localSlotMask);
                if (localPreSyncDigest != hostConfigDigest)
                {
                    bool structuralMismatch =
                        (hostGameMode.HasValue && hostGameMode.Value != GameMode)
                        || (hostIsModCreated.HasValue && hostIsModCreated.Value != localIsModCreated)
                        || (hostSlotMask.HasValue && hostSlotMask.Value != localSlotMask)
                        || localTick != startTick;
                    string msg =
                        $"[CoopSessionManager] SessionStart config verification mismatch " +
                        $"(hostDigest=0x{hostConfigDigest:X16}, localDigest=0x{localPreSyncDigest:X16}; " +
                        $"tick={localTick}/{startTick}, mode={GameMode}/{hostGameMode}, preset={BalancePreset}/{balancePreset}, " +
                        $"spawn={SpawnMode}/{hostSpawnMode}, defeat={DefeatRule}/{hostDefeatRule}, " +
                        $"modCreated={localIsModCreated}/{hostIsModCreated}, slots={localSlotMask}/{hostSlotMask}).";
                    if (structuralMismatch)
                        ModLogger.Error(msg);
                    else
                        ModLogger.Warn(msg);
                }
            }

            CurrentSessionSeed = seed;
            BalancePreset = balancePreset;
            var prevGameMode = GameMode;
            if (hostGameMode.HasValue) GameMode = hostGameMode.Value;
            if (hostSpawnMode.HasValue) SpawnMode = hostSpawnMode.Value;
            if (hostDefeatRule.HasValue) DefeatRule = hostDefeatRule.Value;
            if (GameMode == CoopGameMode.MultiFaction)
            {
                if (!FactionOwnershipTracker.IsInitialized)
                {
                    ModLogger.Error("[CoopSessionManager] SessionStart specifies MultiFaction mode, but FactionOwnershipTracker.IsInitialized is false! Minimap colors will fall back to vanilla green and ownership checks/hashes will diverge.");
                }
                else if (prevGameMode != CoopGameMode.MultiFaction)
                {
                    FactionOwnershipTracker.RefreshAllTrackedEntityColors();
                }
            }
            _useCompactWireProtocol = (protoFlags & SessionStartProtoFlag_CompactBinary) != 0;
            SyncedAdaptivePhysicsIterations = (protoFlags & SessionStartProtoFlag_AdaptivePhysIter) != 0;
            SyncedDeterministicPhysics = (protoFlags & SessionStartProtoFlag_DetPhysics) != 0;
            ExperimentalPhysicsOverride = SyncedDeterministicPhysics;
            SyncedZombieDormancy = (protoFlags & SessionStartProtoFlag_ZombieDormancy) != 0;
            SyncedBehaviourLod = (protoFlags & SessionStartProtoFlag_BehaviourLod) != 0;
            SyncedPhys1Bypass = (protoFlags & SessionStartProtoFlag_Phys1Bypass) != 0;
            SyncedOptWaveMetering = (swarmOptFlags & 1) != 0;
            SyncedOptFarKinematic = (swarmOptFlags & 2) != 0;
            SyncedOptRoamerStagger = (swarmOptFlags & 4) != 0;
            SyncedExperimentalParallelLogic = (swarmOptFlags & SessionStartSwarmFlag_ExpParLogic) != 0;
            ExperimentalParallelLogic = SyncedExperimentalParallelLogic;
            SyncedExpZone0FourColor = (swarmOptFlags & SessionStartSwarmFlag_ExpZone0FourColor) != 0;
            SyncedOptHumanWatchPrecomp = (swarmOptFlags & SessionStartSwarmFlag_M4Precomp) != 0;
            SyncedWaveActiveCap = Math.Max(4000, Math.Min(100000, (int)waveCapDiv10 * 10));
            SyncedFarKinematicMinActive = Math.Max(0, Math.Min(100000, (int)farKinMinDiv10 * 10));
            ApplySyncedResumeCountdownEnabled(
                (protoFlags & SessionStartProtoFlag_DisableResumeCountdown) == 0,
                showBanner: false,
                initiatorSlot: 1);
            SyncedPhysicsPosQuantScale = posQuant;
            SyncedPhysicsVelQuantScale = velQuant;
            bool startPaused = (protoFlags & SessionStartProtoFlag_StartPaused) != 0;
            InputDelayTicks = Math.Max(MinInputDelayTicks, Math.Min(MaxInputDelayTicks, (int)hostDelay));
            EnterSyncedLevel(startPaused);
            ModLogger.InfoImmediate($"[CoopSessionManager] Received SessionStart from Host (tick={startTick}, localTick={localTick}, seed={seed}, idCounter={idCounter}, inputDelay={InputDelayTicks}, compact={_useCompactWireProtocol}, physQuant={SyncedPhysicsPosQuantScale}/{SyncedPhysicsVelQuantScale}, swarmOpt=(M5A={SyncedOptWaveMetering}@{SyncedWaveActiveCap},M5B={SyncedOptRoamerStagger},M6={SyncedOptFarKinematic}>={SyncedFarKinematicMinActive}), mode={EffectiveResyncMode}, startPaused={startPaused}, cfg=0x{hostConfigDigest:X16}). {(startPaused ? "Holding paused in lockstep!" : "Unpausing in lockstep!")}");
        }

        private static void OnLocalCommandCaptured(NetCommand cmd)
        {
            if (IsGameplayInputLocked)
            {
                ModLogger.Warn($"[CoopSessionManager] Dropped local command {cmd?.Type} during sync barrier.");
                return;
            }

            if (!IsSessionActive || !IsInSyncedLevel)
            {
                // Single-player deterministic test mode: execute immediately
                CommandExecutor.Execute(cmd);
                return;
            }

            if (cmd != null && cmd.TraceId == 0)
            {
                cmd.TraceId = ++_nextTraceSeq;
                if (cmd.TraceId == 0) cmd.TraceId = ++_nextTraceSeq;
                lock (_localCmdSentTs)
                {
                    if (_localCmdSentTs.Count > 512) _localCmdSentTs.Clear();
                    _localCmdSentTs[cmd.TraceId] = Stopwatch.GetTimestamp();
                }
            }

            if (Transport.IsHost)
            {
                lock (_hostTurnBuffer)
                {
                    if (!TryMergeIntoTailCommand(_hostTurnBuffer, cmd))
                        _hostTurnBuffer.Add(cmd);
                }
            }
            else
            {
                lock (_localOutgoingQueue)
                {
                    if (!TryMergeIntoTailCommand(_localOutgoingQueue, cmd))
                        _localOutgoingQueue.Add(cmd);
                }
                // Never invoke Transport.SendToPeer directly from DedicatedSimWorker (e.g. PickableItem.OnUpdate):
                // SteamP2PTransport routing tables are owned by the main thread; let OnFrameTick / PumpNetworkBeforeLogic flush safely.
                if (ShouldFlushClientCommandsImmediately(Transport != null && Transport.IsActive, LockstepClock.IsSimulationThreadActive))
                    FlushOutgoingClientCommands();
            }
        }

        internal static bool ShouldFlushClientCommandsImmediately(bool isTransportActive, bool isSimulationThreadActive)
        {
            return isTransportActive && !isSimulationThreadActive;
        }

        internal static void DispatchHostSystemLockstepCommand(NetCommand cmd)
        {
            if (cmd == null || !IsSessionActive || !IsInSyncedLevel || Transport == null || !Transport.IsHost || IsGameplayInputLocked)
                return;
            if (LockstepClock.LoadingLevel || GameBridge.IsLoadingSaveLevel())
                return;
            OnLocalCommandCaptured(cmd);
        }

        internal static void SendClientWorldTriggerNotify(Patches.WorldTriggerNotifyKind kind, ulong entityId, short cellX, short cellY)
        {
            if (kind == Patches.WorldTriggerNotifyKind.None || entityId == 0UL)
                return;
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || Transport.IsHost)
                return;
            int wireEpoch = _syncedBarrierEpochTick;
            if (wireEpoch < 0)
                return;

            Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.WorldSpawnTriggerNotify, w =>
            {
                w.Write(wireEpoch);
                w.Write((byte)kind);
                w.Write(entityId);
                w.Write(cellX);
                w.Write(cellY);
            });
        }

        internal static void DispatchHostPhysicsIterationsSync(byte targetIterations)
        {
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || !Transport.IsHost || IsGameplayInputLocked)
                return;
            OnLocalCommandCaptured(new NetCommand
            {
                Type = NetCommandType.SyncPhysicsIterations,
                PlayerId = 1,
                MayorOptionIndex = targetIterations
            });
        }

        internal static void DispatchHostCommandCenterStateSync(ulong ccId, byte actionKind, int syncedLife = 0)
        {
            if (ccId == 0UL || actionKind == 0)
                return;
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || !Transport.IsHost || IsGameplayInputLocked)
                return;
            if (LockstepClock.LoadingLevel || GameBridge.IsLoadingSaveLevel())
                return;
            OnLocalCommandCaptured(new NetCommand
            {
                Type = NetCommandType.SyncCommandCenterState,
                PlayerId = 1,
                TargetEntityId = ccId,
                MayorOptionIndex = actionKind,
                CommandId = syncedLife
            });
        }

        private static bool TryMergeIntoTailCommand(List<NetCommand> list, NetCommand incoming)
        {
            if (list == null || list.Count == 0 || incoming == null) return false;
            if (incoming.Type != NetCommandType.ExecuteCommand) return false;
            if (incoming.ExecutorEntityIds == null || incoming.ExecutorEntityIds.Length == 0) return false;

            var prev = list[list.Count - 1];
            if (prev == null || prev.Type != NetCommandType.ExecuteCommand) return false;
            if (prev.PlayerId != incoming.PlayerId
                || prev.CommandId != incoming.CommandId
                || prev.IsShiftQueued != incoming.IsShiftQueued
                || prev.QueueSlotIndex != incoming.QueueSlotIndex
                || !string.Equals(prev.BuildingTypeName, incoming.BuildingTypeName, StringComparison.Ordinal)
                || prev.TargetEntityId != incoming.TargetEntityId
                || prev.TargetPosition != incoming.TargetPosition
                || prev.TargetSize != incoming.TargetSize
                || prev.TargetOrigin != incoming.TargetOrigin
                || prev.ExecutorEntityIds == null
                || prev.ExecutorEntityIds.Length == 0)
            {
                return false;
            }

            var merged = new List<ulong>(prev.ExecutorEntityIds.Length + incoming.ExecutorEntityIds.Length);
            merged.AddRange(prev.ExecutorEntityIds);
            for (int i = 0; i < incoming.ExecutorEntityIds.Length; i++)
            {
                ulong id = incoming.ExecutorEntityIds[i];
                if (!merged.Contains(id))
                    merged.Add(id);
            }
            prev.ExecutorEntityIds = merged.ToArray();
            return true;
        }

        /// <summary>
        /// Call once both peers are inside the same synced level. Installs the turn-input gate and
        /// lets the simulation run the first InputDelayTicks immediately while broadcasts catch up.
        /// </summary>
        public static void EnterSyncedLevel(bool startPaused = false)
        {
            if (!IsSessionActive) return;

            _clientWaitingSessionStartAfterAck = false;
            _hasSentSessionStartInLevel = false;
            _lastSnapshotAckSentTicks = -100000.0;
            UI.SnapshotProgressOverlay.Reset();
            UI.CoopLobbyWindow.ClearStaleWindowOnLevelEnter();
            SyncLocalFactionSlotFromRoster();

            _pendingTurnCommands.Clear();
            _hostSymmetricQueue.Clear();
            PauseSyncController.CancelCountdown();
            CommandInterceptor.ClearPendingLocalBuilds();
            CampaignHubSyncManager.HostSwarmStartWaveDispatchPending = false;
            GameBridge.ClearCustomCommandCategory();
            _hostLastBroadcastSimTick = -1;
            _hostLastBroadcastTargetTick = -1;
            _gateWaitStartTicks = -1.0;
            _desyncDumped = false;
            _firstChecksumPosDumped = false;
            _networkGate = new TurnInputTickGate();
            LockstepClock.TickGate = _networkGate;

            if (Transport != null && Transport.IsHost)
                PrepareHostSessionStartConfig();

            int cur = DXGame.Current?.IAIterationInt ?? 0;
            int initialDelay = Math.Max(MinInputDelayTicks, Math.Min(MaxInputDelayTicks, InputDelayTicks));
            int initialReady = startPaused ? cur : (cur + initialDelay);
            _networkGate.MarkReady(initialReady);
            _hostLastBroadcastSimTick = cur;
            _hostLastBroadcastTargetTick = initialReady;
            _hostSealedPauseAtTick = -1;
            bool isFirstEntry = !_hasEnteredSyncedLevelInMatch;
            _hasEnteredSyncedLevelInMatch = true;
            IsInSyncedLevel = true;
            CommandInterceptor.IsInterceptionEnabled = true;
            if (!IsMultiFactionActive && EnableArchonStickyOwnerSync)
                SeedArchonTrackedPlayerUnitsAfterLoad();
            RoomPhase = LobbyRoomPhase.InGame;
            HostActionHint = string.Empty;
            if (Transport.IsHost)
            {
                SyncedAdaptivePhysicsIterations = TestHarnessConfig.AdaptivePhysicsIterations;
                SyncedDeterministicPhysics = TestHarnessConfig.HasDeterministicPhysicsEnv
                    ? TestHarnessConfig.DeterministicPhysics
                    : ExperimentalPhysicsOverride;
                ExperimentalPhysicsOverride = SyncedDeterministicPhysics;
                SyncedExperimentalParallelLogic = TestHarnessConfig.HasExperimentalParallelLogicEnv
                    ? TestHarnessConfig.ExperimentalParallelLogic
                    : ExperimentalParallelLogic;
                ExperimentalParallelLogic = SyncedExperimentalParallelLogic;
                SyncedExpZone0FourColor = TestHarnessConfig.ExpZone0FourColor;
                SyncedOptHumanWatchPrecomp = TestHarnessConfig.OptHumanWatchPrecomp;
                SyncedZombieDormancy = !TestHarnessConfig.DisableZombieDormancy;
                SyncedBehaviourLod = !TestHarnessConfig.DisableBehaviourLod;
                SyncedPhys1Bypass = !TestHarnessConfig.DisablePhys1Bypass;
                SyncedPhysicsPosQuantScale = Math.Max(0, Math.Min(32768, TestHarnessConfig.PhysicsQuantScale));
                SyncedPhysicsVelQuantScale = Math.Max(0, Math.Min(32768, TestHarnessConfig.PhysicsVelQuantScale));
                BroadcastLobbyRoster();
            }
            Determinism.DeterministicPhysics.DeterministicPhysicsWorld.EnsureBackendMatchesPolicy();
            int baselineQuantScale = LockstepClock.EffectivePhysicsPosQuantScale;
            if (baselineQuantScale > 0 && !Determinism.DeterministicPhysics.DeterministicPhysicsWorld.IsActive)
                LockstepClock.QuantizeAllDynamicBodiesBaseline(baselineQuantScale);
            LobbyStateChanged?.Invoke();

            // The save loader leaves DXGame.Paused/GameSpeed at 0; clear it so engine animations and
            // the fixed-step clock start running. Session pauses are tracked separately.
            LockstepClock.SetSessionPause(startPaused);
            LockstepClock.ResetHostTickPacing();
            AdaptivePhysicsStepPatch.Reset();
            if (DXGame.Current != null)
            {
                DXGame.Current.Paused = startPaused;
                if (!startPaused && DXGame.Current.GameSpeed <= 0.0) DXGame.Current.GameSpeed = 1.0;
                if (!DXGame.Current.InputEnabled)
                {
                    DXGame.Current.InputEnabled = true;
                    ModLogger.Info("[CoopSessionManager] Restored DXGame.InputEnabled=true on synced level entry.");
                }
            }
            if (GameBridge.CurrentGameSystem is DXSystem activeSys && !activeSys.Enabled)
            {
                activeSys.Enabled = true;
                ModLogger.Info("[CoopSessionManager] Re-enabled CurrentGameSystem on synced level entry.");
            }
            GameBridge.ClearWaitCursor();
            GameBridge.ClearLoadingFadeOverlay();

            if (IsMultiFactionActive)
            {
                FactionOwnershipTracker.InstallControlFilterIfNeeded();
                if (isFirstEntry)
                {
                    FactionOwnershipTracker.CenterLocalCameraOnOwnBase(selectCc: true);
                }
                else
                {
                    var myCc = FactionOwnershipTracker.GetPrimaryCommandCenterForPlayer(CommandInterceptor.LocalPlayerId);
                    if (myCc != null)
                        GameBridge.SetLevelSysCurrentCommandCenter(myCc);
                }
                if (FactionContextManager.IsInitialized)
                {
                    FactionContextManager.SyncRestingOwnerIfIdle();
                    FactionContextManager.RecalculateAllFactions();
                }
                Commands.CommandExecutor.RequestCommandPanelRefresh();
            }

            // Anchor resync cooldown AFTER level load/reload finishes so initial late-save load or
            // mid-game export/transfer/InitLevel time never eats up the cooldown window.
            _lastAutoResyncTicks = DXHelper_Environment.Ticks;
            ResetTieredResyncState();

            ModLogger.Info($"[CoopSessionManager] Entered synced level at tick {cur} (inputDelay={InputDelayTicks}, role={(Transport.IsHost ? "Host" : "Client")}).");
        }

        /// <summary>
        /// Executes every buffered turn command for ticks &lt;= nextSimTick, in ascending tick order.
        /// Called from the deterministic clock prefix at the moment a tick is allowed to advance.
        /// Must not touch local selection state (see CommandExecutor).
        /// </summary>
        public static void FlushDueTurnCommands(int nextSimTick)
        {
            bool trace = Testing.TestHarnessConfig.TraceTickEnabled
                && nextSimTick >= Testing.TestHarnessConfig.TraceTickStart
                && nextSimTick <= Testing.TestHarnessConfig.TraceTickEnd;
            if (trace)
                Testing.TickBisectionTracer.TracePhase(nextSimTick, "PreCmd");

            bool executedAny = false;
            while (true)
            {
                List<NetCommand> due = null;
                lock (_pendingTurnCommands)
                {
                    if (_pendingTurnCommands.Count == 0) break;
                    var first = _pendingTurnCommands.GetEnumerator();
                    if (!first.MoveNext() || first.Current.Key > nextSimTick) break;
                    due = first.Current.Value;
                    _pendingTurnCommands.Remove(first.Current.Key);
                }

                for (int i = 0; i < due.Count; i++)
                {
                    executedAny = true;
                    if (trace)
                    {
                        var c = due[i];
                        Testing.TickBisectionTracer.TraceCommandExecuted(
                            nextSimTick,
                            $"t={c.Type} p={c.PlayerId} cid={c.CommandId} ex={c.ExecutorEntityIds?.Length ?? 0} pos=({c.TargetPosition.X:F2},{c.TargetPosition.Y:F2}) bld={c.BuildingTypeName}");
                    }
                    RecordAndExecuteSingleTurnCommand(due[i], nextSimTick);
                }
            }

            if (trace && executedAny)
                Testing.TickBisectionTracer.TracePhase(nextSimTick, "PostCmd");
        }

        /// <summary>
        /// While PausedBySession is active, simulation ticks do not advance, and Host may stamp
        /// pause-time turns at pauseTargetTick = Math.Max(cur, _hostLastBroadcastTargetTick)
        /// (which can exceed pausedTick + 1 when InputDelayTicks >= 2). Flush every authorized
        /// turn in ascending tick + FIFO batch order as long as PausedBySession remains true.
        /// If a command unpauses the session (SetPaused(false)), stop immediately and preserve
        /// any subsequent commands from future ticks for their scheduled simulation tick.
        /// </summary>
        public static void FlushPausedTurnCommands(int pausedTick)
        {
            while (LockstepClock.PausedBySession)
            {
                List<NetCommand> due = null;
                int dueTick = 0;
                lock (_pendingTurnCommands)
                {
                    if (_pendingTurnCommands.Count == 0) return;
                    var first = _pendingTurnCommands.GetEnumerator();
                    if (!first.MoveNext()) return;
                    dueTick = first.Current.Key;
                    if (_networkGate != null && !_networkGate.IsTickReady(dueTick))
                        return;
                    due = first.Current.Value;
                    _pendingTurnCommands.Remove(dueTick);
                }

                for (int i = 0; i < due.Count; i++)
                {
                    RecordAndExecuteSingleTurnCommand(due[i], pausedTick);
                    if (!LockstepClock.PausedBySession && i + 1 < due.Count && dueTick > pausedTick)
                    {
                        lock (_pendingTurnCommands)
                        {
                            var remain = due.GetRange(i + 1, due.Count - (i + 1));
                            if (_pendingTurnCommands.TryGetValue(dueTick, out var existing))
                                existing.InsertRange(0, remain);
                            else
                                _pendingTurnCommands[dueTick] = remain;
                        }
                        return;
                    }
                }
            }
        }

        private static void RecordAndExecuteSingleTurnCommand(NetCommand cmd, int simTick)
        {
            if (cmd != null && cmd.TraceId != 0 && Transport != null && cmd.PlayerId == CommandInterceptor.LocalPlayerId)
            {
                long sentTs = 0;
                bool found = false;
                lock (_localCmdSentTs)
                {
                    if (_localCmdSentTs.TryGetValue(cmd.TraceId, out sentTs))
                    {
                        _localCmdSentTs.Remove(cmd.TraceId);
                        found = true;
                    }
                }
                if (found && sentTs > 0)
                {
                    double e2eMs = (Stopwatch.GetTimestamp() - sentTs) * 1000.0 / Stopwatch.Frequency;
                    if (e2eMs >= 0.0 && e2eMs < 30000.0)
                    {
                        lock (_cmdE2ELatencySamplesMs)
                        {
                            if (_cmdE2ELatencySamplesMs.Count >= 256)
                                _cmdE2ELatencySamplesMs.RemoveAt(0);
                            _cmdE2ELatencySamplesMs.Add(e2eMs);
                        }
                    }
                }
            }
            int cmdTick = cmd != null ? cmd.TargetSimTick : simTick;
            if (_lastExecutedTurnCmdTick != cmdTick)
            {
                _lastExecutedTurnCmdTick = cmdTick;
                _executedTurnCmdOrdinal = 0;
            }
            else
            {
                _executedTurnCmdOrdinal++;
            }

            RecordDeterministicCommandOwnership(cmd, cmdTick);
            int prevOrdinal = LockstepClock.CurrentTickCommandOrdinal;
            LockstepClock.CurrentTickCommandOrdinal = _executedTurnCmdOrdinal;
            try
            {
                CommandExecutor.Execute(cmd);
            }
            finally
            {
                LockstepClock.CurrentTickCommandOrdinal = prevOrdinal;
            }
        }

        private static void RecordDeterministicCommandOwnership(NetCommand cmd, int simTick)
        {
            if (cmd == null || cmd.PlayerId == 0 || cmd.ExecutorEntityIds == null || cmd.ExecutorEntityIds.Length == 0)
                return;
            if (cmd.Type != NetCommandType.GroupMoveOrPatrol
                && cmd.Type != NetCommandType.ExecuteCommand
                && cmd.Type != NetCommandType.CancelCurrentOrder)
                return;

            var game = DXGame.Current;
            if (game == null) return;
            Type movableType = GameBridge.TypeCMovable;
            bool archonSticky = !IsMultiFactionActive && EnableArchonStickyOwnerSync;

            lock (_unitOwnershipSync)
            {
                if (archonSticky)
                {
                    if (_unitOwnership.Count > MaxArchonStickyOwnedUnits)
                    {
                        var dead = new List<ulong>();
                        foreach (var kv in _unitOwnership)
                        {
                            DXEntity cur = game.GetEntityByID(kv.Key);
                            if (cur == null || cur.Disposed)
                                dead.Add(kv.Key);
                        }
                        for (int i = 0; i < dead.Count; i++)
                        {
                            _unitOwnership.Remove(dead[i]);
                            _archonTrackedUnitIds.Remove(dead[i]);
                        }
                    }
                }
                else if (_unitOwnership.Count > 512)
                {
                    var stale = new List<ulong>();
                    foreach (var kv in _unitOwnership)
                    {
                        int age = simTick - kv.Value.LastOrderTick;
                        if (age < 0 || age > OwnershipLeaseTicks)
                            stale.Add(kv.Key);
                    }
                    for (int i = 0; i < stale.Count; i++)
                        _unitOwnership.Remove(stale[i]);
                }

                for (int i = 0; i < cmd.ExecutorEntityIds.Length; i++)
                {
                    ulong id = cmd.ExecutorEntityIds[i];
                    DXEntity e = game.GetEntityByID(id);
                    if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic) continue;
                    if (!GameBridge.IsPlayerEntity(e)) continue;
                    if (movableType != null && !GameBridge.HasComponent(e, movableType)) continue;
                    _unitOwnership[id] = new UnitOwnershipEntry { PlayerId = cmd.PlayerId, LastOrderTick = simTick };
                    if (archonSticky)
                        _archonTrackedUnitIds.Add(id);
                }
            }
        }

        internal static void SeedArchonTrackedPlayerUnitsAfterLoad()
        {
            var game = DXGame.Current;
            if (game == null || IsMultiFactionActive || !EnableArchonStickyOwnerSync) return;

            var liveUnitIds = new List<ulong>(128);
            Type tHuman = GameBridge.TypeHuman;
            if (tHuman != null)
            {
                foreach (DXEntity e in game.EntitiesOfType(tHuman))
                {
                    if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic) continue;
                    if (!GameBridge.IsPlayerEntity(e) || GameBridge.IsZombieType(e.GetType())) continue;
                    liveUnitIds.Add(e.ID);
                }
            }
            else
            {
                foreach (DXEntity e in game.Entities)
                {
                    if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic) continue;
                    if (!GameBridge.IsPlayerEntity(e) || GameBridge.IsZombieType(e.GetType())) continue;
                    liveUnitIds.Add(e.ID);
                }
            }

            lock (_unitOwnershipSync)
            {
                _archonTrackedUnitIds.Clear();
                for (int i = 0; i < liveUnitIds.Count; i++)
                    _archonTrackedUnitIds.Add(liveUnitIds[i]);

                if (_unitOwnership.Count > 0)
                {
                    var deadOwners = new List<ulong>();
                    foreach (var kv in _unitOwnership)
                    {
                        DXEntity cur = game.GetEntityByID(kv.Key);
                        if (cur == null || cur.Disposed)
                            deadOwners.Add(kv.Key);
                    }
                    for (int i = 0; i < deadOwners.Count; i++)
                        _unitOwnership.Remove(deadOwners[i]);
                }
            }

            ModLogger.Info($"[ArchonStickyOwner] Seeded {liveUnitIds.Count} dynamic player units (stickyClaims={_unitOwnership.Count}).");
        }

        public static void RecordArchonSpawnedUnitOwner(DXEntity entity, byte explicitOwner)
        {
            if (entity == null || entity.Disposed || IsMultiFactionActive || !EnableArchonStickyOwnerSync)
                return;
            if (entity.PhysicalType != DXBodyType.Dynamic || !GameBridge.IsPlayerEntity(entity) || GameBridge.IsZombieType(entity.GetType()))
                return;

            int curTick = DXGame.Current?.IAIterationInt ?? 0;
            lock (_unitOwnershipSync)
            {
                _archonTrackedUnitIds.Add(entity.ID);
                if (explicitOwner >= 1 && explicitOwner <= 3 && !_unitOwnership.ContainsKey(entity.ID))
                {
                    _unitOwnership[entity.ID] = new UnitOwnershipEntry
                    {
                        PlayerId = explicitOwner,
                        LastOrderTick = curTick
                    };
                }
            }
        }

        public static void RemoveArchonTrackedUnit(ulong entityId)
        {
            if (entityId == 0UL) return;
            lock (_unitOwnershipSync)
            {
                _archonTrackedUnitIds.Remove(entityId);
                _unitOwnership.Remove(entityId);
                _archonBuildingTrainer.Remove(entityId);
            }
        }

        public static void SetArchonBuildingTrainer(ulong buildingId, byte playerId)
        {
            if (buildingId == 0UL || playerId < 1 || playerId > 3) return;
            lock (_unitOwnershipSync)
            {
                if (_archonBuildingTrainer.Count > 1024)
                    _archonBuildingTrainer.Clear();
                _archonBuildingTrainer[buildingId] = playerId;
            }
        }

        public static byte GetArchonBuildingTrainer(ulong buildingId)
        {
            if (buildingId == 0UL) return 0;
            lock (_unitOwnershipSync)
                return _archonBuildingTrainer.TryGetValue(buildingId, out byte owner) ? owner : (byte)0;
        }

        public static void CopyArchonUnitRingOwners(List<KeyValuePair<ulong, byte>> dest)
        {
            if (dest == null) return;
            dest.Clear();
            if (IsMultiFactionActive || !EnableArchonStickyOwnerSync) return;
            lock (_unitOwnershipSync)
            {
                foreach (var kv in _unitOwnership)
                {
                    if (kv.Value.PlayerId >= 1 && kv.Value.PlayerId <= 3)
                        dest.Add(new KeyValuePair<ulong, byte>(kv.Key, kv.Value.PlayerId));
                }
            }
        }

        public static void FillArchonOwnersForEntities(List<DXEntity> entities, byte[] outOwners, int count)
        {
            if (entities == null || outOwners == null || count <= 0) return;
            if (IsMultiFactionActive || !EnableArchonStickyOwnerSync)
            {
                Array.Clear(outOwners, 0, Math.Min(count, outOwners.Length));
                return;
            }
            int n = Math.Min(count, Math.Min(entities.Count, outOwners.Length));
            lock (_unitOwnershipSync)
            {
                for (int i = 0; i < n; i++)
                {
                    var e = entities[i];
                    outOwners[i] = (e != null && _unitOwnership.TryGetValue(e.ID, out var entry) && entry.PlayerId >= 1 && entry.PlayerId <= 3)
                        ? entry.PlayerId
                        : (byte)0;
                }
            }
        }

        private static byte ResolveEffectiveControllerOwner(DXEntity entity, out int lastOrderTick)
        {
            lastOrderTick = -1;
            if (entity == null || entity.Disposed) return 0;
            if (IsMultiFactionActive)
                return FactionOwnershipTracker.GetOwner(entity);
            if (!EnableArchonStickyOwnerSync)
                return 1;

            byte sticky = 0;
            lock (_unitOwnershipSync)
            {
                if (_unitOwnership.TryGetValue(entity.ID, out var entry))
                {
                    sticky = entry.PlayerId;
                    lastOrderTick = entry.LastOrderTick;
                }
            }
            return (sticky >= 1 && sticky <= 3) ? sticky : (byte)1;
        }

        private static bool TryGetActiveUnitOwner(ulong entityId, int curTick, DXEntity entity, out byte ownerPlayerId)
        {
            ownerPlayerId = 0;
            if (entity == null || entity.Disposed) return false;

            UnitOwnershipEntry entry;
            lock (_unitOwnershipSync)
            {
                if (!_unitOwnership.TryGetValue(entityId, out entry))
                    return false;
            }

            if (!IsMultiFactionActive && EnableArchonStickyOwnerSync)
            {
                ownerPlayerId = entry.PlayerId;
                return ownerPlayerId > 0;
            }

            int age = curTick - entry.LastOrderTick;
            if (age < 0 || age > ActiveMoveOwnershipCapTicks)
            {
                lock (_unitOwnershipSync) _unitOwnership.Remove(entityId);
                return false;
            }

            if (age > OwnershipIdleGraceTicks
                && !GameBridge.IsEntityActivelyMoving(entity)
                && !GameBridge.HasActiveUnitMoveOrActionOrder(entity))
            {
                lock (_unitOwnershipSync) _unitOwnership.Remove(entityId);
                return false;
            }

            ownerPlayerId = entry.PlayerId;
            return ownerPlayerId > 0;
        }

        /// <summary>
        /// Returns true if any player issued a deterministic lockstep command to this unit at or after
        /// <paramref name="sampleTick"/>. An async alignment packet sampled at <paramref name="sampleTick"/>
        /// predates that command and must not rewind or overwrite the unit's post-command movement state.
        /// </summary>
        private static bool HasUnitOrderSinceTick(ulong entityId, int sampleTick, int liveSimTick)
        {
            UnitOwnershipEntry entry;
            lock (_unitOwnershipSync)
            {
                if (!_unitOwnership.TryGetValue(entityId, out entry))
                    return false;
            }

            if (IsMultiFactionActive || !EnableArchonStickyOwnerSync)
            {
                int liveAge = liveSimTick - entry.LastOrderTick;
                if (liveAge < 0 || liveAge > OwnershipLeaseTicks)
                    return false;
            }

            return entry.LastOrderTick >= sampleTick;
        }

        private static List<OwnedUnitPosSample> CollectClientOwnedActiveUnits(int curTick, List<StateHasher.EntityPosSample> dynamicPositions)
        {
            if (!EnableReverseUnitAlign || Transport == null || Transport.IsHost || !EnableAsyncPosAlign || dynamicPositions == null || dynamicPositions.Count == 0)
                return null;
            var game = DXGame.Current;
            if (game == null) return null;

            if (Transport == null || Transport.IsHost) return null;
            byte localPid = CommandInterceptor.LocalPlayerId;
            if (localPid < 1 || localPid > 3) return null;

            Dictionary<ulong, UnitOwnershipEntry> ownedSnapshot = null;
            List<ulong> expired = null;

            lock (_unitOwnershipSync)
            {
                if (_unitOwnership.Count == 0) return null;
                foreach (var kv in _unitOwnership)
                {
                    int age = curTick - kv.Value.LastOrderTick;
                    if (age < 0 || age > ActiveMoveOwnershipCapTicks)
                    {
                        if (expired == null) expired = new List<ulong>();
                        expired.Add(kv.Key);
                        continue;
                    }
                    if (kv.Value.PlayerId != localPid) continue;

                    DXEntity e = game.GetEntityByID(kv.Key);
                    if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic)
                    {
                        if (expired == null) expired = new List<ulong>();
                        expired.Add(kv.Key);
                        continue;
                    }
                    if (age > OwnershipIdleGraceTicks
                        && !GameBridge.IsEntityActivelyMoving(e)
                        && !GameBridge.HasActiveUnitMoveOrActionOrder(e))
                    {
                        if (expired == null) expired = new List<ulong>();
                        expired.Add(kv.Key);
                        continue;
                    }

                    if (ownedSnapshot == null) ownedSnapshot = new Dictionary<ulong, UnitOwnershipEntry>(16);
                    ownedSnapshot[kv.Key] = kv.Value;
                }

                if (expired != null)
                {
                    for (int i = 0; i < expired.Count; i++)
                        _unitOwnership.Remove(expired[i]);
                }
            }

            if (ownedSnapshot == null || ownedSnapshot.Count == 0)
                return null;

            var result = new List<OwnedUnitPosSample>(Math.Min(ownedSnapshot.Count, MaxReverseAlignUnitsPerReport));
            for (int i = 0; i < dynamicPositions.Count && result.Count < MaxReverseAlignUnitsPerReport; i++)
            {
                var s = dynamicPositions[i];
                if (!s.IsDynamic || !ownedSnapshot.ContainsKey(s.Id)) continue;
                result.Add(new OwnedUnitPosSample
                {
                    Id = s.Id,
                    X = s.X,
                    Y = s.Y
                });
            }

            return result.Count > 0 ? result : null;
        }

        private static void MonitorGateWait()
        {
            if (_clientOutOfOrderTurns.Count > 0)
                MaybeRequestMissingTurnGap();

            if (_levelEndedSynced || GameBridge.IsLevelEnded())
            {
                _gateWaitStartTicks = -1.0;
                return;
            }

            int cur = DXGame.Current?.IAIterationInt ?? 0;
            double now = DXHelper_Environment.Ticks;

            if (now <= _clientHostPauseKeepaliveUntilTicks)
            {
                _gateWaitStartTicks = -1.0;
                if (now - _gateLastWarnTicks >= 1500.0)
                {
                    _gateLastWarnTicks = now;
                    if (_clientHostInModalPause && !LockstepClock.PausedBySession && !PauseSyncController.CountdownActive)
                        GameBridge.ShowTopBanner(Loc.T("sync.host_paused_dialog"), Color.LightSkyBlue, 900);
                }
                return;
            }

            if (cur != _gateLastObservedTick)
            {
                _gateLastObservedTick = cur;
                _gateWaitStartTicks = -1.0;
            }

            if (_networkGate.IsTickReady(cur + 1))
            {
                _gateWaitStartTicks = -1.0;
                return;
            }

            if (_gateWaitStartTicks < 0.0)
            {
                _gateWaitStartTicks = now;
                return;
            }

            if (now - _gateWaitStartTicks >= GateTimeoutMs && now - _gateLastWarnTicks >= 1000.0)
            {
                _gateLastWarnTicks = now;
                double waited = (now - _gateWaitStartTicks) / 1000.0;
                ModLogger.Warn($"[CoopSessionManager] Tick gate waiting {waited:F1}s at tick {cur} ? packets from Host are delayed or lost.");
                if (waited >= GateTimeoutMs / 1000.0)
                    GameBridge.ShowTopBanner(Loc.T("sync.waiting_host_net"), Color.Orange, 1200);
            }
        }

        private static void ClearHostWaitStatus()
        {
            if (HostWaitStatusActive)
                ModLogger.Info("[HostWait] cleared.");
            HostWaitStatusActive = false;
            HostWaitStatusText = string.Empty;
        }

        /// <summary>
        /// Host-only stall indicator. If the host simulation tick stops advancing for 500ms,
        /// identify the slowest/last-known client and expose a short status string for the HUD.
        /// </summary>
        private static void UpdateHostWaitStatus()
        {
            if (Transport == null || !Transport.IsHost || !IsSessionActive || !IsInSyncedLevel
                || LockstepClock.LoadingLevel || GameBridge.IsGameLoading()
                || LockstepClock.PausedBySession
                || (DXGame.Current != null && (DXGame.Current.Paused || DXGame.Current.GameSpeed <= 0.1))
                || GameBridge.IsLevelEnded()
                || DXVision.GUI.DXModalScreen.IsInModal)
            {
                ClearHostWaitStatus();
                return;
            }

            int cur = DXGame.Current?.IAIterationInt ?? 0;
            double now = DXHelper_Environment.Ticks;
            if (cur != _hostWaitLastTick)
            {
                _hostWaitLastTick = cur;
                _hostWaitLastTickChangeTicks = now;
                ClearHostWaitStatus();
                return;
            }

            if (now - _hostWaitLastTickChangeTicks < 500.0)
            {
                ClearHostWaitStatus();
                return;
            }

            string text;
            if (TryGetSlowestClientLagInfo(out byte slowPid, out int netLagTicks, out int rawLagTicks, out double sampleAgeMs, out _, includeStale: true))
            {
                string peerLabel = FormatCompactPeerLabel(slowPid);
                int backpressureLagThreshold = DeterministicSandboxPatches.DiagAvgTickLogicMs > 30.0 ? 4 : 4;
                if (sampleAgeMs >= 1200.0)
                    text = Loc.F("gate.wait_resp", peerLabel, sampleAgeMs / 1000.0);
                else if (netLagTicks >= backpressureLagThreshold)
                    text = Loc.F("gate.wait_cpu", peerLabel, netLagTicks, rawLagTicks);
                else
                    text = Loc.T("gate.local_proc");
            }
            else
            {
                text = Loc.T("gate.wait_client");
            }

            bool changed = !HostWaitStatusActive
                || !string.Equals(HostWaitStatusText, text, StringComparison.Ordinal);
            HostWaitStatusActive = true;
            HostWaitStatusText = text;

            // Use the game's native status banner (same slot as "Player X Paused Game")
            // and refresh it while the stall persists. It fades out naturally after resume.
            if (changed || now - _hostWaitLastBannerTicks >= 700.0)
            {
                _hostWaitLastBannerTicks = now;
                GameBridge.ShowTopBanner(text, Color.Gold, 1200);
                if (changed && now - _hostWaitLastLogTicks >= 1000.0)
                {
                    _hostWaitLastLogTicks = now;
                    ModLogger.Info($"[HostWait] {text} (tick={cur})");
                }
            }
        }

        /// <summary>Called from LevelLoadCompletePatch on the main thread after a level fully loads.</summary>
        public static void OnLevelLoadComplete()
        {
            CampaignHubSyncManager.HostSwarmStartWaveDispatchPending = false;
            GameBridge.ClearCustomCommandCategory();
            if (!IsSessionActive) return;

            if (Transport.IsHost)
            {
                // Freeze immediately at 0 elapsed ticks until snapshot export and client handshake complete.
                LockstepClock.SetSessionPause(true);
                if (DXGame.Current != null) DXGame.Current.InputEnabled = false;
                if (_hostSnapshotReloadPending && _hostWaitingOwnReload)
                {
                    SyncLocalFactionSlotFromRoster();
                    FactionOwnershipTracker.TryLoadLevelMetadataFromScriptVariables();
                    if (FactionOwnershipTracker.IsInitialized)
                    {
                        FactionOwnershipTracker.EnsureUnownedPlayerEntitiesAssigned();
                        FactionContextManager.EnsureInitializedAfterRestore();
                        LockstepClock.NormalizeMovablesAndPhysicsState();
                        FactionOwnershipTracker.RefreshFallenCommandCentersAfterLoad();
                        WonderCrowdfundManager.ReconcileStuckWondersAfterLoad();
                    }
                    CoopTechManager.RefreshSceneStateAfterLoad();
                    if (!string.IsNullOrWhiteSpace(HostOriginalSaveName)
                        && (string.Equals(GameBridge.CurrentGameStateName, "coop_host_snapshot", StringComparison.OrdinalIgnoreCase)
                            || GameBridge.IsTempSnapshotStem(GameBridge.CurrentGameStateName)))
                    {
                        GameBridge.CurrentGameStateName = HostOriginalSaveName;
                    }
                    RestoreLocalControlGroupsAfterMidGameReload();
                    CleanupHostTempSnapshotPath();
                    _hostWaitingOwnReload = false;
                    ModLogger.InfoImmediate($"[CoopSessionManager] Host symmetric snapshot reload finished at tick={DXGame.Current?.IAIterationInt ?? 0} (clientAck={_clientSnapshotAckReceived}).");
                    byte[] savBytes = _pendingBroadcastSavBytes;
                    string savStem = _pendingBroadcastStem;
                    _pendingBroadcastSavBytes = null;
                    _pendingBroadcastStem = string.Empty;
                    if (savBytes != null && Transport != null && Transport.IsHost)
                    {
                        string chkText = _pendingBroadcastChkText ?? string.Empty;
                        _pendingBroadcastChkText = null;
                        BroadcastSnapshotChunksToClients(savBytes, chkText, _pendingBroadcastSeed, _pendingBroadcastIdCounter, savStem);
                    }
                    else if (_awaitingClientSnapshotAck)
                    {
                        // Refresh timeout start after Host finishes its own parallel reload so Client gets the full ack window.
                        _awaitingClientAckStartTicks = DXHelper_Environment.Ticks;
                    }
                    TryCompleteHostSyncBarrier();
                    return;
                }
                if (!IsInSyncedLevel && !_hostSnapshotReloadPending)
                {
                    SyncLocalFactionSlotFromRoster();
                    string loadedSaveName = GameBridge.CurrentGameStateName;
                    if (!string.IsNullOrWhiteSpace(loadedSaveName)
                        && !string.Equals(loadedSaveName, "coop_host_snapshot", StringComparison.OrdinalIgnoreCase)
                        && !GameBridge.IsTempSnapshotStem(loadedSaveName))
                    {
                        HostOriginalSaveName = loadedSaveName;
                    }

                    // Only preserve pending generated bases/origin if Host explicitly launched New Survival;
                    // Load Save and Custom Map never inherit pending generation state.
                    bool allowPendingGen = HostLaunchIntent == HostLaunchKind.NewSurvival
                        || (HostLaunchIntent == HostLaunchKind.CustomMap && FactionOwnershipTracker.HasPendingModCreatedGeneration);
                    HostLaunchIntent = HostLaunchKind.None;
                    FactionOwnershipTracker.Reset(preservePendingGeneration: allowPendingGen);
                    FactionContextManager.Reset();
                    WonderCrowdfundManager.Reset();

                    if (FactionOwnershipTracker.HasPendingCcOwners)
                    {
                        FactionOwnershipTracker.ConsumePendingModCreatedGeneration(out _, out var mfPreset);
                        ApplySyncedMultiFactionSettings(CoopGameMode.MultiFaction, DefeatRule);
                        ApplySyncedBalancePreset(mfPreset);
                        BroadcastLobbyRoster();
                    }
                    else if (FactionOwnershipTracker.ConsumePendingModCreatedGeneration(out _, out var archonPreset))
                    {
                        ApplySyncedMultiFactionSettings(CoopGameMode.Archon, MultiFactionDefeatRule.AllBasesLost);
                        ApplySyncedBalancePreset(archonPreset);
                        FactionOwnershipTracker.SaveOriginMetaToLevelScriptVariables();
                        SyncLocalFactionSlotFromRoster();
                        BroadcastLobbyRoster();
                    }
                    else if (FactionOwnershipTracker.TryLoadFromLevelScriptVariables())
                    {
                        RestoreRosterSlotsFromSavedBindings();
                        SyncLocalFactionSlotFromRoster();
                        FactionOwnershipTracker.EnsureUnownedPlayerEntitiesAssigned();
                        FactionContextManager.EnsureInitializedAfterRestore();
                        LockstepClock.NormalizeMovablesAndPhysicsState();
                        FactionOwnershipTracker.RefreshFallenCommandCentersAfterLoad();
                        WonderCrowdfundManager.ReconcileStuckWondersAfterLoad();
                        BroadcastLobbyRoster();
                    }
                    else if (FactionOwnershipTracker.TryLoadOriginMetaFromScriptVariables(out _, out var savedArchonPreset))
                    {
                        ApplySyncedMultiFactionSettings(CoopGameMode.Archon, MultiFactionDefeatRule.AllBasesLost);
                        ApplySyncedBalancePreset(savedArchonPreset);
                        SyncLocalFactionSlotFromRoster();
                        BroadcastLobbyRoster();
                    }
                    else
                    {
                        // Non-Mod-created map (Vanilla singleplayer save, Custom Map .zxmap, Workshop map, Challenge):
                        // Ignore Lobby settings, default strictly to Archon + Vanilla rules, and never convert!
                        FactionOwnershipTracker.Reset(preservePendingGeneration: false);
                        ApplySyncedMultiFactionSettings(CoopGameMode.Archon, MultiFactionDefeatRule.AllBasesLost);
                        ApplySyncedBalancePreset(CoopBalancePreset.Vanilla);
                        SyncLocalFactionSlotFromRoster();
                        BroadcastLobbyRoster();
                        ModLogger.Info("[CoopSessionManager] Non-mod map/save loaded -> forced Archon mode & Vanilla rules (no multi-base conversion, no mod balance/wave alterations).");
                    }

                    CoopTechManager.RefreshSceneStateAfterLoad();
                    SetHostRoomPhase(LobbyRoomPhase.HostLoadingLevel, Loc.Wire("hint.syncing_level"));
                    RequestSnapshotBroadcast();
                }
                return;
            }

            if (!_awaitingSnapshotLoad) return;

            _awaitingSnapshotLoad = false;
            CleanupClientTempSnapshotPath();
            SyncLocalFactionSlotFromRoster();
            FactionOwnershipTracker.TryLoadLevelMetadataFromScriptVariables();
            if (FactionOwnershipTracker.IsInitialized)
            {
                FactionOwnershipTracker.EnsureUnownedPlayerEntitiesAssigned();
                FactionContextManager.EnsureInitializedAfterRestore();
                LockstepClock.NormalizeMovablesAndPhysicsState();
                FactionOwnershipTracker.RefreshFallenCommandCentersAfterLoad();
                WonderCrowdfundManager.ReconcileStuckWondersAfterLoad();
            }
            CoopTechManager.RefreshSceneStateAfterLoad();
            RestoreLocalControlGroupsAfterMidGameReload();
            IsInSyncedLevel = false;
            _clientWaitingSessionStartAfterAck = true;
            LockstepClock.SetSessionPause(true);
            if (DXGame.Current != null) DXGame.Current.InputEnabled = false;
            int clientTick = DXGame.Current?.IAIterationInt ?? 0;
            _lastSnapshotAckSentTicks = DXHelper_Environment.Ticks;
            Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.SnapshotLoadedAck, w =>
            {
                w.Write(clientTick);
            });
            ModLogger.Info($"[CoopSessionManager] Client finished loading snapshot at tick={clientTick}; sent SnapshotLoadedAck and waiting for SessionStart. {GameBridge.GetHudDiagSummary()}");
            if (_deferredSessionStartPending)
            {
                _deferredSessionStartPending = false;
                ModLogger.Info($"[CoopSessionManager] Applying deferred SessionStart (tick={_deferredSessionStartTick}) now that local snapshot load is complete.");
                ApplySessionStart(
                    _deferredSessionStartTick,
                    _deferredSessionStartSeed,
                    _deferredSessionStartIdCounter,
                    _deferredSessionStartHostDelay,
                    _deferredSessionStartProtoFlags,
                    _deferredSessionStartPosQuant,
                    _deferredSessionStartVelQuant,
                    _deferredSessionStartBalancePreset,
                    _deferredSessionStartSwarmOptFlags,
                    _deferredSessionStartWaveCapDiv10,
                    _deferredSessionStartFarKinMinDiv10,
                    _deferredSessionStartGameMode,
                    _deferredSessionStartSpawnMode,
                    _deferredSessionStartDefeatRule,
                    _deferredSessionStartIsModCreated,
                    _deferredSessionStartSlotMask,
                    _deferredSessionStartConfigDigest);
            }
        }

        internal static bool IsClientAwaitingSnapshotLoad => _awaitingSnapshotLoad;

        internal static void ClearInSyncedLevelForNewLoad()
        {
            IsInSyncedLevel = false;
            CommandInterceptor.IsInterceptionEnabled = false;
        }

        private static void OnExitedSyncedLevelToNonMainMenu()
        {
            ModLogger.Info("[CoopSessionManager] Left ZXSystemGameLevel without ReturnToMainMenu (e.g. Campaign World Map) -> clearing per-level sync state while preserving session.");
            IsInSyncedLevel = false;
            CommandInterceptor.IsInterceptionEnabled = false;
            CommandInterceptor.SuppressIndividualMoveExecution = false;
            CommandInterceptor.InQueueAutoAdvance = false;
            CommandExecutor.IsReplayingCommand = false;
            PauseSyncController.CancelCountdown();
            LockstepClock.SetSessionPause(false);
            UI.ManualSyncButton.Reset();
            UI.CoopQuickMenuPanel.Reset();
            UI.ResumeCountdownToggleButton.Reset();
            UI.AllyAlertToggleButton.Reset();
            RenderVisualInterpolationPatch.ExitVisualSceneUpdate(DXGame.Current);
            RenderVisualInterpolationPatch.Reset();
            ResetSyncTrackingState();
            CustomLevelRuntimeManager.ResetTransientRuntimeStateForReload();
            AllyStates.Clear();
            _localOutgoingQueue.Clear();
            _hostTurnBuffer.Clear();
            _hostSymmetricQueue.Clear();
            _pendingTurnCommands.Clear();
            CommandInterceptor.ClearPendingLocalBuilds();
            CampaignHubSyncManager.HostSwarmStartWaveDispatchPending = false;
            GameBridge.ClearCustomCommandCategory();
            _hostLastBroadcastSimTick = -1;
            _hostLastBroadcastTargetTick = -1;
            _hostSealedPauseAtTick = -1;
            _peerLastSimTick.Clear();
            _peerLastSimTickWallMs.Clear();
            _hasEnteredSyncedLevelInMatch = false;
            _hasSentSessionStartInLevel = false;
            _deferredSessionStartPending = false;
            _clientWaitingSessionStartAfterAck = false;
            _awaitingSnapshotLoad = false;
            _awaitingClientSnapshotAck = false;
            _hostSnapshotReloadPending = false;
            _hostWaitingOwnReload = false;
            _pendingResyncSelectionGroups = null;
            _clientSnapshotStallStreak = 0;
            _clientLastStallChunkCount = -1;
            _clientSnapshotRecoveryActive = false;
            _clientSnapshotMadeRecoveryProgress = false;
            CancelPendingClientSnapshotWrite();
            _lastClientSnapshotStatusSentTicks = -100000.0;
            ClearActiveSnapshotCache();
            _networkGate = new TurnInputTickGate();
            LockstepClock.TickGate = null;
        }

        /// <summary>Records the snapshot seed so the post-load calibration uses the Host's seed.</summary>
        public static void RequestSnapshotCalibration(int seed, long entityIdCounter = 0)
        {
            _awaitingSnapshotLoad = true;
            LockstepClock.EnableDeterministicSandbox(seed);
            LockstepClock.RequestPostLoadCalibration(seed, entityIdCounter);
        }

        private static void TryHandlePendingSteamInvite()
        {
            if (GameBridge.CurrentLevelState != null || GameBridge.IsGameLoading()) return;
            string inviteLobbyId = SteamP2PTransport.ConsumePendingInviteLobbyId();
            if (string.IsNullOrEmpty(inviteLobbyId)) return;

            ModLogger.Info($"[CoopSessionManager] Auto-joining invited Steam Lobby {inviteLobbyId} on Main Menu...");
            try
            {
                JoinSession(false, inviteLobbyId);
                ShouldOpenLobbyOnMainMenu = true;
                CoopLobbyWindow.ShowLobbyWindow();
            }
            catch (Exception ex)
            {
                ModLogger.Error($"[CoopSessionManager] Failed to auto-join invited Steam Lobby {inviteLobbyId}", ex);
                StopSession();
            }
        }

        // ---- Client link watchdog / auto re-handshake (v0.2.26) ----
        // A client that lost its Steam lobby membership or stopped hearing from the Host on every path used to sit
        // forever in a dead lockstep gate ("everything is inoperable"). The watchdog re-handshakes with the Host
        // (re-entering the remembered lobby when needed); the Host answers through the normal late-join resync.
        private const double ClientHostSilenceMs = 15000.0;
        private const double ClientSelfLostSilenceMs = 5000.0;
        private static bool _clientReconnectActive;
        private static int _clientReconnectAttempts;
        private static double _clientReconnectStartTicks = -1.0;
        private static double _clientReconnectNextTicks = -1.0;

        private static void ResetClientReconnectState()
        {
            _clientReconnectActive = false;
            _clientReconnectAttempts = 0;
            _clientReconnectStartTicks = -1.0;
            _clientReconnectNextTicks = -1.0;
        }

        private static bool IsClientReconnectBenignRejectReason(string reason)
        {
            if (string.IsNullOrEmpty(reason)) return false;
            return Loc.IsWireKey(reason, "reject.host_loading")
                || Loc.IsWireKey(reason, "reject.host_syncing")
                || reason.Contains("正在同步")
                || reason.Contains("正在加载")
                || reason.IndexOf("syncing", StringComparison.OrdinalIgnoreCase) >= 0
                || reason.IndexOf("loading", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void UpdateClientLinkWatchdog()
        {
            if (Transport == null || Transport.IsHost || !IsSessionActive)
            {
                if (_clientReconnectActive) ResetClientReconnectState();
                return;
            }

            var steam = UnwrapTransport() as SteamP2PTransport;
            if (steam == null) return;

            double now = DXHelper_Environment.Ticks;
            double rxAgeMs = steam.GetMsSinceLastRx(1);
            bool selfLost = steam.LocalLobbyMembershipLost;

            bool snapshotBusy = IsSnapshotReloadOrBarrierInProgress
                || _expectedChunks > 0
                || _incomingChunks.Count > 0
                || LockstepClock.LoadingLevel
                || GameBridge.IsGameLoading()
                || RoomPhase == LobbyRoomPhase.HostLoadingLevel;
            bool silentInLevel = IsInSyncedLevel && !snapshotBusy && !_levelEndedSynced && rxAgeMs >= ClientHostSilenceMs;
            bool selfLostSilent = selfLost && rxAgeMs >= ClientSelfLostSilenceMs;

            if (!silentInLevel && !selfLostSilent)
            {
                if (_clientReconnectActive && rxAgeMs < 3000.0)
                {
                    ModLogger.Info($"[ClientReconnect] Link recovered after {_clientReconnectAttempts} attempt(s), {(now - _clientReconnectStartTicks) / 1000.0:F1}s (selfLost={selfLost}).");
                    GameBridge.ShowTopBanner(Loc.T("sync.link_restored"), Color.SpringGreen, 3000);
                    ResetClientReconnectState();
                }
                return;
            }

            if (!_clientReconnectActive)
            {
                _clientReconnectActive = true;
                _clientReconnectAttempts = 0;
                _clientReconnectStartTicks = now;
                _clientReconnectNextTicks = now;
                ModLogger.Warn($"[ClientReconnect] Host link considered dead (rxAge={(rxAgeMs == double.MaxValue ? -1.0 : rxAgeMs):F0}ms, selfLobbyLost={selfLost}, inLevel={IsInSyncedLevel}); starting automatic re-handshake.");
            }

            if (now < _clientReconnectNextTicks) return;

            _clientReconnectAttempts++;
            bool sent = steam.TryReconnectToHost(out string note);
            double intervalMs = _clientReconnectAttempts <= 3 ? 3000.0 : (_clientReconnectAttempts <= 8 ? 6000.0 : 10000.0);
            _clientReconnectNextTicks = now + intervalMs;
            ModLogger.Info($"[ClientReconnect] Attempt #{_clientReconnectAttempts} sent={sent} ({note}); next in {intervalMs / 1000.0:F0}s.");
            if (_clientReconnectAttempts == 1 || _clientReconnectAttempts % 3 == 0)
                GameBridge.ShowTopBanner(Loc.F("sync.reconnecting", _clientReconnectAttempts), Color.Orange, 3500);
        }

        private static bool FlushPendingJoinRejectNotice()
        {
            if (string.IsNullOrEmpty(_pendingJoinRejectReason)) return false;
            string rejectReason = Loc.FromWire(_pendingJoinRejectReason);
            _pendingJoinRejectReason = null;
            ModLogger.Warn($"[CoopSessionManager] Join rejected by Host: {rejectReason}");
            StopSession(preserveRejectReason: false);
            if (GameBridge.CurrentLevelState == null)
            {
                UI.CoopLobbyWindow.NotifyEntryError(rejectReason);
                if (!TestHarnessConfig.Enabled && !TestHarnessConfig.ControlEnabled && !GameBridge.IsGameLoading())
                {
                    try { GameBridge.ShowAlertMessageBox(Loc.T("sess.alert_reject_title"), rejectReason); } catch { }
                }
            }
            else
            {
                GameBridge.ShowTopBanner(rejectReason, Color.OrangeRed, 5000);
            }
            return true;
        }
    }
}
