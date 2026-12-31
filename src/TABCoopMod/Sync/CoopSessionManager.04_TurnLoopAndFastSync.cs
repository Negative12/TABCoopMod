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
        public static void OnFrameTick()
        {
            var frameGame = DXGame.Current;
            if (frameGame == null || frameGame.Disposing)
                return;

            if (FlushPendingJoinRejectNotice())
                return;

            if (!TestHarnessConfig.Enabled && !TestHarnessConfig.ControlEnabled)
            {
                SteamP2PTransport.PumpSteamCallbacksIfNeeded(Transport);
                TryHandlePendingSteamInvite();
            }

            if (_pendingClientReturnToMainMenu)
            {
                _pendingClientReturnToMainMenu = false;
                if (GameBridge.CurrentLevelState != null || GameBridge.IsInCampaignHub || !GameBridge.IsOnMainMenu())
                {
                    ModLogger.Info("[CoopSessionManager] Host returned to lobby -> returning Client to Main Menu...");
                    _suppressReturnNotice = true;
                    IsInSyncedLevel = false;
                    CommandInterceptor.IsInterceptionEnabled = false;
                    CommandInterceptor.ClearPendingLocalBuilds();
                    LockstepClock.SetSessionPause(false);
                    CampaignHubSyncManager.ClearOverlayUi();
                    GameBridge.CloseAllModalsSafe();
                    GameBridge.ReturnToMainMenu();
                    return;
                }
            }

            CoopLobbyWindow.Tick();
            UI.MultiFactionPanel.Tick();
            UI.ManualSyncButton.Tick();
            UI.CoopQuickMenuPanel.Tick();
            UI.ResumeCountdownToggleButton.Tick();
            UI.AllyAlertToggleButton.Tick();
            UI.DisconnectNoticeOverlay.Tick();
            if (UI.AllyOverlayRenderer.RingMode != UI.UnitRingUpdateMode.Option1)
                UI.AllyOverlayRenderer.UpdateUnitFactionRings();
            UI.PerfOverlayRenderer.Tick();
            UI.SnapshotProgressOverlay.Tick();
            AI.TacticalAdjutantManager.Tick();
            UI.TacticalAdjutantPanel.Tick();
            CustomLevelAssetSync.Tick();

            if (!string.IsNullOrEmpty(_pendingVersionMismatchAlert)
                && !TestHarnessConfig.Enabled
                && !TestHarnessConfig.ControlEnabled
                && !GameBridge.IsGameLoading())
            {
                string alertMsg = _pendingVersionMismatchAlert;
                _pendingVersionMismatchAlert = null;
                try
                {
                    GameBridge.ShowAlertMessageBox(Loc.T("sess.alert_ver_title"), alertMsg);
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[CoopSessionManager] Failed to show version mismatch alert modal: {ex.Message}");
                }
            }

            if (!string.IsNullOrEmpty(_pendingSteamLobbyErrorAlert)
                && !TestHarnessConfig.Enabled
                && !TestHarnessConfig.ControlEnabled
                && !GameBridge.IsGameLoading())
            {
                string lobbyErrMsg = _pendingSteamLobbyErrorAlert;
                _pendingSteamLobbyErrorAlert = null;
                try
                {
                    GameBridge.ShowAlertMessageBox(Loc.T("sess.alert_lobby_title"), lobbyErrMsg);
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[CoopSessionManager] Failed to show Steam lobby error alert modal: {ex.Message}");
                }
            }

            if (!IsSessionActive || Transport == null) return;

            // Deferred, top-of-frame (shallow stack) work: export never runs inside the loader
            // postfix; client load never runs inside packet delivery.
            if (_pendingHostSnapshotExport)
            {
                if (CustomLevelAssetSync.EnsureHostPreflightReadyForSnapshot())
                {
                    _pendingHostSnapshotExport = false;
                    BroadcastCurrentLevelSnapshot();
                }
                else
                {
                    LockstepClock.SetSessionPause(true);
                    if (DXGame.Current != null && DXGame.Current.InputEnabled)
                        DXGame.Current.InputEnabled = false;
                }
            }
            DrainCompletedClientSnapshotWrites();
            if (_pendingClientSnapshotLoadPath != null
                && GameBridge.CurrentGameSystem != null
                && !GameBridge.IsGameLoading()
                && (GameBridge.CurrentLevelState != null || !GameBridge.IsStartupFadeActive()))
            {
                string path = _pendingClientSnapshotLoadPath;
                int token = _clientLoadingSnapshotToken;
                _pendingClientSnapshotLoadPath = null;
                BeginClientSnapshotLoad(path, token);
            }

            Transport?.PollEvents();
            if (FlushPendingJoinRejectNotice())
                return;
            UpdateClientLinkWatchdog();
            ProbeNetworkRtt();

            // Keep the engine's loader fades advancing while the Client waits to enter the level.
            TickLoadingFade();
            PumpClientSnapshotMissingCheck();
            CampaignHubSyncManager.Tick();

            if (!IsSessionActive || Transport == null || DXGame.Current == null || DXGame.Current.Disposing)
                return;

            // Keep Host paused and hold turn broadcasts while waiting for Host reload + Client ack.
            if (Transport.IsHost && (_hostWaitingOwnReload || _awaitingClientSnapshotAck))
            {
                LockstepClock.SetSessionPause(true);
                if (DXGame.Current != null && DXGame.Current.InputEnabled) DXGame.Current.InputEnabled = false;
                double nowBarrier = DXHelper_Environment.Ticks;
                UpdateHostSnapshotBarrierProgress(nowBarrier);
                bool idleTimedOut = _awaitingClientAckStartTicks > 0.0
                    && nowBarrier - _awaitingClientAckStartTicks > SnapshotAckPostTransferTimeoutMs;
                bool absTimedOut = _hostSnapshotBarrierAbsoluteStartTicks > 0.0
                    && nowBarrier - _hostSnapshotBarrierAbsoluteStartTicks > SnapshotAckAbsoluteMaxTimeoutMs;
                if (!_hostWaitingOwnReload && (idleTimedOut || absTimedOut))
                {
                    HandleHostSnapshotAckTimeout();
                }
                else
                {
                    return;
                }
            }

            if (IsInSyncedLevel
                && GameBridge.CurrentLevelState == null
                && GameBridge.LevelSystemInstance == null
                && !LockstepClock.LoadingLevel
                && !GameBridge.IsGameLoading()
                && !IsSnapshotReloadOrBarrierInProgress)
            {
                OnExitedSyncedLevelToNonMainMenu();
                return;
            }

            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || GameBridge.CurrentLevelState == null)
                return;

            DrainAsyncQueues();

            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || GameBridge.CurrentLevelState == null)
                return;

            // 1. Flush Client outgoing commands to Host
            if (!Transport.IsHost)
                FlushOutgoingClientCommands();

            // 2. Host broadcasts TurnInputBroadcast while paused (session or engine/modal pause) or before
            //    first tick from OnFrameTick; during active sim turns are sealed in OnSimulationTickStarting.
            if (Transport.IsHost)
            {
                if (!_levelEndedSynced && GameBridge.IsLevelEnded())
                    NotifyHostLevelEnded(GameBridge.GetLevelEndStatus() == 1);

                var gx = DXGame.Current;
                bool hostEnginePaused = gx != null && gx.Paused;
                // A sealed SetPaused(true) that never took effect (cur already past its tick) must not
                // leave the gate starving: the tick-start emission is skipped while the gate is blocked.
                bool sealStale = _hostSealedPauseAtTick >= 0 && (gx?.IAIterationInt ?? 0) > _hostSealedPauseAtTick;
                int cur = gx?.IAIterationInt ?? 0;
                bool hostStallFlush = !hostEnginePaused
                    && !LockstepClock.PausedBySession
                    && !sealStale
                    && ShouldEmitHostTurnsDuringStall(cur);
                if (!_levelEndedSynced && (hostEnginePaused || LockstepClock.PausedBySession || _hostLastBroadcastSimTick < 0 || sealStale || hostStallFlush))
                {
                    EmitHostTurns(cur);
                    if (hostEnginePaused || LockstepClock.PausedBySession)
                    {
                        double nowKeep = DXHelper_Environment.Ticks;
                        if (nowKeep - _hostLastPauseKeepaliveSentTicks >= 250.0 || nowKeep < _hostLastPauseKeepaliveSentTicks)
                        {
                            _hostLastPauseKeepaliveSentTicks = nowKeep;
                            bool inModal = GameBridge.IsAnyModalOpen();
                            Transport.Broadcast(SendChannel.ReliableCommand, PacketType.HostPauseKeepalive, w =>
                            {
                                w.Write(cur);
                                w.Write(inModal);
                                w.Write(LockstepClock.PausedBySession);
                            });
                        }
                    }
                }
            }
            else
            {
                MonitorGateWait();
            }

            if (Transport != null && Transport.IsHost)
                UpdateHostWaitStatus();

            LogPeriodicLatencyStats();

            // While paused (by session or local modal pause such as Mayor selection), UpdateGameLogic
            // is frozen, so flush any authorized turn commands stamped <= pausedTick on the main thread
            // so a peer's Mayor pick can close this machine's open Mayor modal immediately.
            bool isLocalEnginePaused = DXGame.Current != null && DXGame.Current.Paused;
            if ((LockstepClock.PausedBySession || isLocalEnginePaused)
                && !LockstepClock.LoadingLevel
                && !GameBridge.IsLevelEnded()
                && GameBridge.IsCurrentLevelSystemEnabled())
            {
                int pausedTick = DXGame.Current?.IAIterationInt ?? 0;
                if (LockstepClock.PausedBySession)
                {
                    LockstepClock.RunInDeterministicContext(() => FlushPausedTurnCommands(pausedTick));
                }
                else if (_networkGate == null || _networkGate.IsTickReady(pausedTick))
                {
                    LockstepClock.RunInDeterministicContext(() => FlushDueTurnCommands(pausedTick));
                }
            }

            Patches.MayorSyncPatch.TickPendingMayorPopup();

            // Deferred game-menu open: the menu request first applies a synchronized pause, then
            // opens the native menu on a later frame so the client never freezes alone.
            // Fallback after GameMenuPauseWaitTimeoutMs so Client is never locked out of ESC if Host stalls.
            if (_pendingOpenGameMenuAfterPause
                && !LockstepClock.LoadingLevel
                && !GameBridge.IsGameLoading()
                && !DXVision.GUI.DXModalScreen.IsInModal)
            {
                double nowMenuWait = DXHelper_Environment.Ticks;
                bool pauseSettled = LockstepClock.PausedBySession;
                bool timedOut = _pendingOpenGameMenuRequestedAtTicks > 0.0
                    && (nowMenuWait - _pendingOpenGameMenuRequestedAtTicks) >= GameMenuPauseWaitTimeoutMs;
                if (pauseSettled || timedOut)
                {
                    _pendingOpenGameMenuAfterPause = false;
                    _pendingOpenGameMenuRequestedAtTicks = -1.0;
                    _allowDirectGameMenuOpenOnce = true;
                    if (timedOut && !pauseSettled)
                        ModLogger.Warn("[CoopSessionManager] Pause sync timed out before opening game menu; falling back to local open.");
                    GameBridge.OpenLevelGameMenu();
                }
            }

            // Reconcile native game-menu Paused capture: if a peer unpaused the match while our
            // menu was open, native menu close restores Paused=true even though PausedBySession=false.
            if (_coopGameMenuModalOpened && !DXVision.GUI.DXModalScreen.IsInModal)
            {
                _coopGameMenuModalOpened = false;
                if (!LockstepClock.PausedBySession && DXGame.Current != null && DXGame.Current.Paused)
                {
                    DXGame.Current.Paused = false;
                    ModLogger.Info("[CoopSessionManager] Cleared stale native game-menu pause after peer resume.");
                }
            }

            // 3. Broadcast Ally Cursor & Camera Viewport at 20Hz when moving, 4Hz heartbeat when idle
            double nowTicks = DXHelper_Environment.Ticks;
            if (nowTicks - _lastCursorCamPacketMs >= 50.0 && DXScene.Current != null)
            {
                var camArea = DXScene.Current.CameraArea;
                var mouseWorldPos = GetLocalMouseWorldPos();
                bool movedEnough = Math.Abs(mouseWorldPos.X - _lastSentCursorWorldPos.X) >= 0.05f
                    || Math.Abs(mouseWorldPos.Y - _lastSentCursorWorldPos.Y) >= 0.05f
                    || Math.Abs(camArea.X - _lastSentCamArea.X) >= 0.05f
                    || Math.Abs(camArea.Y - _lastSentCamArea.Y) >= 0.05f
                    || Math.Abs(camArea.Width - _lastSentCamArea.Width) >= 0.05f
                    || Math.Abs(camArea.Height - _lastSentCamArea.Height) >= 0.05f;
                bool heartbeatDue = (nowTicks - _lastCursorCamPacketMs) >= 250.0 || nowTicks < _lastCursorCamPacketMs;

                if (movedEnough || heartbeatDue)
                {
                    _lastCursorCamPacketMs = nowTicks;
                    _lastCursorBroadcastTicks = nowTicks;
                    _lastSentCursorWorldPos = mouseWorldPos;
                    _lastSentCamArea = camArea;

                    int broadcastTick = DXGame.Current?.IAIterationInt ?? 0;
                    if (_useCompactWireProtocol)
                    {
                        Transport.Broadcast(SendChannel.UnreliableSequenced, PacketType.AllyCursorAndCamera, w =>
                        {
                            w.Write((byte)(CommandInterceptor.LocalPlayerId | 0x80));
                            w.Write(QuantizeCursorCoord(mouseWorldPos.X));
                            w.Write(QuantizeCursorCoord(mouseWorldPos.Y));
                            w.Write(QuantizeCursorCoord(camArea.X));
                            w.Write(QuantizeCursorCoord(camArea.Y));
                            w.Write(QuantizeCursorCoord(camArea.Width));
                            w.Write(QuantizeCursorCoord(camArea.Height));
                            NetCommand.WriteVarUInt32(w, (uint)Math.Max(0, broadcastTick));
                        });
                    }
                    else
                    {
                        Transport.Broadcast(SendChannel.UnreliableSequenced, PacketType.AllyCursorAndCamera, w =>
                        {
                            w.Write(CommandInterceptor.LocalPlayerId);
                            w.Write(mouseWorldPos.X);
                            w.Write(mouseWorldPos.Y);
                            w.Write(camArea.X);
                            w.Write(camArea.Y);
                            w.Write(camArea.Width);
                            w.Write(camArea.Height);
                            w.Write(broadcastTick);
                        });
                    }
                }
            }

            // 4. Epoch hashing is driven exclusively by OnSimulationTickCompleted so Host and Client
            //    always hash symmetric post-tick state (never pre-step render-frame state).
        }

        public static void NotifyHostLevelEnded(bool won)
        {
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || !Transport.IsHost)
                return;
            if (_levelEndedSynced)
                return;

            _levelEndedSynced = true;
            _clientHostPauseKeepaliveUntilTicks = -1.0;
            _clientHostInModalPause = false;
            LockstepClock.SetSessionPause(false);
            PauseSyncController.CancelCountdown();

            int tick = DXGame.Current?.IAIterationInt ?? 0;
            ModLogger.Info($"[CoopSessionManager] Host level ended (won={won}, tick={tick}) -> broadcasting PacketType.LevelEnded to clients.");
            Transport.Broadcast(SendChannel.ReliableCommand, PacketType.LevelEnded, w =>
            {
                w.Write(won);
                w.Write(tick);
            });
        }

        private static void OnClientLevelEndedReceived(bool won, int endTick)
        {
            if (_levelEndedSynced || GameBridge.IsGameEndScreenAlreadyShown())
                return;

            _levelEndedSynced = true;
            _clientHostPauseKeepaliveUntilTicks = -1.0;
            _clientHostInModalPause = false;
            _gateWaitStartTicks = -1.0;
            LockstepClock.SetSessionPause(false);
            PauseSyncController.CancelCountdown();

            ModLogger.Info($"[CoopSessionManager] Client received LevelEnded(won={won}, endTick={endTick}) from Host -> running end script / GameEnd modal.");
            CustomLevelRuntimeManager.ClearPendingPopupsForLevelEnd();
            IsReceivingRemoteLevelEnd = true;
            try
            {
                if (DXVision.GUI.DXModalScreen.IsInModal)
                    DXVision.GUI.DXModalScreen.CloseAll();
                if (!CustomLevelRuntimeManager.TryBeginSyncedEndScript(won, () =>
                {
                    IsReceivingRemoteLevelEnd = true;
                    try
                    {
                        GameBridge.ShowSyncedGameEnd(won);
                    }
                    finally
                    {
                        IsReceivingRemoteLevelEnd = false;
                    }
                }))
                {
                    GameBridge.ShowSyncedGameEnd(won);
                }
            }
            finally
            {
                IsReceivingRemoteLevelEnd = false;
            }
        }

        /// <summary>
        /// Polls transport and flushes pending Client commands right before UpdateGameLogic chooses
        /// how many ticks to advance this frame, reducing Client->Host->Client input roundtrip lag.
        /// </summary>
        public static void PumpNetworkBeforeLogic()
        {
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null) return;
            if (!Transport.IsHost)
                FlushOutgoingClientCommands();
            Transport.PollEvents();
            CustomLevelRuntimeManager.TickDisconnectFailSafe();
            ProbeNetworkRtt();
        }

        /// <summary>
        /// Called synchronously right before a simulation tick starts advancing, so Host seals the
        /// turn at the exact tick boundary instead of 17ms early on a render frame.
        /// </summary>
        public static void OnSimulationTickStarting(int nextTick)
        {
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null) return;
            if (Transport.IsHost)
                EmitHostTurns(nextTick);
        }

        /// <summary>
        /// Called synchronously after each single simulation tick finishes during UpdateGameLogic.
        /// Keeps incremental epoch hashing lockstep-aligned even when a slow render frame runs 2..8
        /// ticks to maintain 30Hz game speed.
        /// </summary>
        /// <summary>Lockstep ownership self-heal cadence (30Hz ticks); identical on every peer.</summary>
        private const int OwnershipAuditIntervalTicks = 30;

        public static void OnSimulationTickCompleted(int completedTick)
        {
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null) return;
            Testing.TickBisectionTracer.TracePhase(completedTick, "TickEnd", allowFlush: true);

            if (Transport.IsHost && (LockstepClock.PausedBySession || Testing.DeterministicReplayVerifier.IsRunning))
                EmitHostTurns(completedTick);

            if (completedTick > 0)
            {
                if ((completedTick % 60) == 0
                    && !LockstepClock.LoadingLevel && !IsSnapshotReloadOrBarrierInProgress)
                {
                    GameBridge.NormalizeAllStructuresRepairState(DXGame.Current);
                }
                if (IsMultiFactionActive)
                {
                    WonderCrowdfundManager.TickResearchProgress();
                    if ((completedTick % OwnershipAuditIntervalTicks) == 0
                        && !LockstepClock.LoadingLevel && !IsSnapshotReloadOrBarrierInProgress)
                    {
                        try { FactionOwnershipTracker.AuditAndHealUnownedEntities(completedTick); }
                        catch (Exception ex) { ModLogger.Warn($"[FactionOwnership] Ownership audit failed: {ex.Message}"); }
                    }
                }
                RunEpochHashAndChecksum(completedTick);
                if (Transport.IsHost)
                    FlushHostMidpointPacketsNow();
                if (IsSessionActive && IsInSyncedLevel && EnableAsyncPosAlign && !IsStrictMode
                    && !LockstepClock.LoadingLevel && !IsSnapshotReloadOrBarrierInProgress && !GameBridge.IsLevelEnded())
                {
                    Patches.WorldSpawnScheduler.RecordBossTickSnapshot(completedTick);
                    if (Transport.IsHost)
                        Patches.WorldSpawnScheduler.PollAndScheduleHostBossIntents(completedTick);
                    if (EnableClientDirectZombieKill)
                        FlushPendingZombieKills();
                    if ((completedTick % FactionUnitPosSyncIntervalTicks) == 0)
                    {
                        if (IsControllerUnitPosSyncActive)
                            CaptureAndBroadcastMultiFactionUnitPositions(completedTick);
                        CaptureAndBroadcastHostBossFastSync(completedTick);
                    }
                }
            }
        }

        private static void FlushOutgoingClientCommands()
        {
            List<NetCommand> toSend = null;
            lock (_localOutgoingQueue)
            {
                if (_localOutgoingQueue.Count > 0)
                {
                    toSend = new List<NetCommand>(_localOutgoingQueue);
                    _localOutgoingQueue.Clear();
                }
            }

            if (toSend != null)
            {
                int clientTick = DXGame.Current?.IAIterationInt ?? 0;
                if (IsMultiFactionActive)
                {
                    bool localPaused = LockstepClock.PausedBySession || (DXGame.Current != null && DXGame.Current.Paused);
                    int symTick;
                    if (localPaused)
                    {
                        symTick = clientTick;
                    }
                    else
                    {
                        int symDelay = Math.Max(MinInputDelayTicks, Math.Min(MaxInputDelayTicks, InputDelayTicks));
                        int readyFloor = _networkGate != null ? _networkGate.ReadyThrough + 1 : clientTick + symDelay;
                        symTick = Math.Max(clientTick + symDelay, readyFloor);
                    }
                    foreach (var c in toSend)
                    {
                        if (localPaused || c.TargetSimTick < symTick)
                            c.TargetSimTick = symTick;
                    }
                    Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.SymmetricTurnInput, w =>
                    {
                        w.Write((ushort)toSend.Count);
                        foreach (var c in toSend) c.WriteTo(w);
                        w.Write(clientTick);
                    });
                }
                else
                {
                    Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.ClientInputReport, w =>
                    {
                        w.Write((ushort)toSend.Count);
                        foreach (var c in toSend) c.WriteTo(w);
                        w.Write(clientTick);
                    });
                }
            }
        }

        internal static int CompareSymmetricTurnCommand(NetCommand a, NetCommand b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a == null) return -1;
            if (b == null) return 1;
            int t = a.TargetSimTick.CompareTo(b.TargetSimTick);
            if (t != 0) return t;
            int p = a.PlayerId.CompareTo(b.PlayerId);
            if (p != 0) return p;
            int tr = a.TraceId.CompareTo(b.TraceId);
            if (tr != 0) return tr;
            int ty = ((int)a.Type).CompareTo((int)b.Type);
            if (ty != 0) return ty;
            return a.CommandId.CompareTo(b.CommandId);
        }

        private static bool CanDrainAllSymmetricAtPausedTick(int curSim, int pauseBoundaryTick)
        {
            if (!LockstepClock.PausedBySession)
                return false;
            if (curSim > pauseBoundaryTick || _hostLastBroadcastTargetTick > pauseBoundaryTick)
                return false;

            foreach (var p in GetEffectivePeers())
            {
                if (p.PlayerId == 1) continue;
                if (_peerLastSimTick.TryGetValue(p.PlayerId, out int peerTick) && peerTick > pauseBoundaryTick)
                    return false;
            }
            return true;
        }

        private static bool IsUrgentControlOrModalCommand(NetCommand cmd)
        {
            if (cmd == null) return false;
            return cmd.Type == NetCommandType.MayorVoteOrSelect
                || cmd.Type == NetCommandType.SetPaused
                || cmd.Type == NetCommandType.SetGameSpeed;
        }

        private static bool ShouldEmitHostTurnsDuringStall(int cur)
        {
            bool hasAny = false;
            bool hasUrgent = false;

            lock (_hostTurnBuffer)
            {
                if (_hostTurnBuffer.Count > 0)
                {
                    hasAny = true;
                    for (int i = 0; i < _hostTurnBuffer.Count; i++)
                    {
                        if (IsUrgentControlOrModalCommand(_hostTurnBuffer[i]))
                        {
                            hasUrgent = true;
                            break;
                        }
                    }
                }
            }

            if (!hasUrgent && IsMultiFactionActive)
            {
                lock (_hostSymmetricQueue)
                {
                    if (_hostSymmetricQueue.Count > 0)
                    {
                        hasAny = true;
                        foreach (var kv in _hostSymmetricQueue)
                        {
                            var list = kv.Value;
                            if (list == null) continue;
                            for (int i = 0; i < list.Count; i++)
                            {
                                if (IsUrgentControlOrModalCommand(list[i]))
                                {
                                    hasUrgent = true;
                                    break;
                                }
                            }
                            if (hasUrgent) break;
                        }
                    }
                }
            }

            if (!hasAny)
                return false;

            GetHostPaceAdjustment(out _, out int hostMaxTicks);
            if (hostMaxTicks > 0)
                return false;

            // Host is currently halted in [HostWait]. Always emit urgent modal/pause/speed turns immediately
            // so a Client waiting on Host TurnInputBroadcast (e.g., Multi-Faction Mayor selection) can never deadlock;
            // allow normal turns within a bounded lookahead window.
            return hasUrgent || _hostLastBroadcastTargetTick < cur + 16;
        }

        /// <summary>
        /// During a deterministic Mayor selection modal (where both peers freeze at the exact Mayor
        /// trigger tick while PausedBySession == false), flush ONLY MayorVoteOrSelect commands at
        /// cur so both peers apply the pick and close OMayorSelectionWindow immediately, while keeping
        /// regular gameplay commands buffered until the modal closes.
        /// </summary>
        private static void BroadcastMayorModalTurnIfAny(int cur)
        {
            List<NetCommand> mayorCmds = null;
            lock (_hostTurnBuffer)
            {
                for (int i = 0; i < _hostTurnBuffer.Count; i++)
                {
                    var c = _hostTurnBuffer[i];
                    if (c != null && c.Type == NetCommandType.MayorVoteOrSelect)
                    {
                        (mayorCmds ?? (mayorCmds = new List<NetCommand>(2))).Add(c);
                        _hostTurnBuffer.RemoveAt(i--);
                    }
                }
            }

            if (IsMultiFactionActive)
            {
                lock (_hostSymmetricQueue)
                {
                    var emptyKeys = new List<int>();
                    foreach (var kv in _hostSymmetricQueue)
                    {
                        var list = kv.Value;
                        for (int i = 0; i < list.Count; i++)
                        {
                            var c = list[i];
                            if (c != null && c.Type == NetCommandType.MayorVoteOrSelect)
                            {
                                (mayorCmds ?? (mayorCmds = new List<NetCommand>(2))).Add(c);
                                list.RemoveAt(i--);
                            }
                        }
                        if (list.Count == 0)
                            emptyKeys.Add(kv.Key);
                    }
                    for (int i = 0; i < emptyKeys.Count; i++)
                        _hostSymmetricQueue.Remove(emptyKeys[i]);
                }
            }

            if (mayorCmds == null || mayorCmds.Count == 0)
                return;

            foreach (var c in mayorCmds) c.TargetSimTick = cur;
            if (mayorCmds.Count > 1)
                mayorCmds.Sort(CompareSymmetricTurnCommand);

            lock (_pendingTurnCommands)
            {
                if (!_pendingTurnCommands.TryGetValue(cur, out var slot))
                    _pendingTurnCommands[cur] = slot = new List<NetCommand>();
                slot.AddRange(mayorCmds);
            }

            _networkGate.MarkReady(cur);

            EmitSerializedHostTurnBroadcast(cur, mayorCmds);
        }

        private static void EmitHostTurns(int cur)
        {
            if (!Transport.IsHost || _levelEndedSynced || GameBridge.IsLevelEnded()) return;
            if (Testing.TestHarnessConfig.ControlEnabled
                && Testing.TestHarnessConfig.StallTurnsUntilMs > 0.0
                && DXHelper_Environment.Ticks < Testing.TestHarnessConfig.StallTurnsUntilMs)
            {
                return;
            }

            bool sessionPaused = LockstepClock.PausedBySession;
            bool engineModalPaused = !sessionPaused && DXGame.Current != null && DXGame.Current.Paused;
            // Keep the seal alive through cur == sealedTick: OnSimulationTickStarting(T) runs BEFORE
            // FlushDueTurnCommands(T) executes the SetPaused(true) stamped at T, so clearing the seal
            // at cur == T would let this call broadcast fill turns up to T+delay. The host would then
            // pause with _hostLastBroadcastTargetTick > pausedTick+1 and the later SetPaused(false)
            // (stamped at that target tick) could never be flushed while paused -> resume deadlock.
            if (sessionPaused || (_hostSealedPauseAtTick >= 0 && cur > _hostSealedPauseAtTick))
                _hostSealedPauseAtTick = -1;

            if (engineModalPaused)
            {
                // Non-session engine/modal pause (e.g. Campaign mission briefing dialog at tick=0,
                // tutorial popup, or Mayor selection): Client already received ReadyThrough up to
                // _hostLastBroadcastTargetTick and may advance to ReadyThrough+1 if its local modal
                // closes earlier. Never stamp regular gameplay commands at cur < _hostLastBroadcastTargetTick;
                // hold them until Host exits the modal, except MayorVoteOrSelect (including remote
                // Multi-Faction Client picks arriving while Host happens to have another local modal open).
                BroadcastMayorModalTurnIfAny(cur);
                return;
            }

            if (sessionPaused)
            {
                int pauseTargetTick = Math.Max(cur, _hostLastBroadcastTargetTick);
                bool canDrainAllSymAtPause = CanDrainAllSymmetricAtPausedTick(cur, pauseTargetTick);
                bool hasPausedTurn = false;
                lock (_hostTurnBuffer) hasPausedTurn = _hostTurnBuffer.Count > 0;
                if (!hasPausedTurn && IsMultiFactionActive)
                {
                    lock (_hostSymmetricQueue)
                    {
                        if (_hostSymmetricQueue.Count > 0)
                        {
                            if (canDrainAllSymAtPause)
                            {
                                hasPausedTurn = true;
                            }
                            else
                            {
                                foreach (var kv in _hostSymmetricQueue)
                                {
                                    if (kv.Key <= pauseTargetTick)
                                        hasPausedTurn = true;
                                    break;
                                }
                            }
                        }
                    }
                }
                if (!hasPausedTurn) return;
                if (pauseTargetTick > _hostLastBroadcastTargetTick)
                    _hostLastBroadcastTargetTick = pauseTargetTick;
                BroadcastHostTurn(pauseTargetTick, drainBuffer: true, drainAllSymmetricAtPause: canDrainAllSymAtPause);
                return;
            }

            // Once a SetPaused(true) turn has been broadcast at _hostSealedPauseAtTick, do not advance
            // _hostLastBroadcastTargetTick past _hostSealedPauseAtTick while cur steps up to it (1-2 ticks),
            // so both peers enter PausedBySession with cur == _hostLastBroadcastTargetTick.
            if (_hostSealedPauseAtTick >= 0 && cur <= _hostSealedPauseAtTick)
                return;

            bool hasTurn = false;
            lock (_hostTurnBuffer) hasTurn = _hostTurnBuffer.Count > 0;
            if (!hasTurn && IsMultiFactionActive)
            {
                lock (_hostSymmetricQueue)
                {
                    if (_hostSymmetricQueue.Count > 0)
                        hasTurn = true;
                }
            }

            if (cur <= _hostLastBroadcastSimTick && !hasTurn)
                return;
            if (cur > _hostLastBroadcastSimTick)
                _hostLastBroadcastSimTick = cur;

            int delay = Math.Max(MinInputDelayTicks, Math.Min(MaxInputDelayTicks, InputDelayTicks));
            int desiredTarget = cur + delay;
            if (!hasTurn && desiredTarget <= _hostLastBroadcastTargetTick)
                return;

            int targetTick = desiredTarget > _hostLastBroadcastTargetTick
                ? desiredTarget
                : _hostLastBroadcastTargetTick + 1;

            if (_hostLastBroadcastTargetTick >= 0)
            {
                for (int fillTick = _hostLastBroadcastTargetTick + 1; fillTick < targetTick; fillTick++)
                {
                    BroadcastHostTurn(fillTick, drainBuffer: false);
                }
            }
            if (targetTick > _hostLastBroadcastTargetTick)
                _hostLastBroadcastTargetTick = targetTick;

            BroadcastHostTurn(targetTick, drainBuffer: true);
        }

        private static void BroadcastHostTurn(int targetTick, bool drainBuffer, bool drainAllSymmetricAtPause = false)
        {
            List<NetCommand> turnCmds = null;
            if (drainBuffer)
            {
                lock (_hostTurnBuffer)
                {
                    if (_hostTurnBuffer.Count > 0)
                    {
                        turnCmds = new List<NetCommand>(_hostTurnBuffer);
                        _hostTurnBuffer.Clear();
                    }
                }
            }

            if (IsMultiFactionActive)
            {
                lock (_hostSymmetricQueue)
                {
                    if (_hostSymmetricQueue.Count > 0)
                    {
                        if (drainBuffer && drainAllSymmetricAtPause)
                        {
                            foreach (var kv in _hostSymmetricQueue)
                                (turnCmds ?? (turnCmds = new List<NetCommand>())).AddRange(kv.Value);
                            _hostSymmetricQueue.Clear();
                        }
                        else
                        {
                            var dueKeys = new List<int>();
                            foreach (var kv in _hostSymmetricQueue)
                            {
                                if (kv.Key <= targetTick)
                                {
                                    (turnCmds ?? (turnCmds = new List<NetCommand>())).AddRange(kv.Value);
                                    dueKeys.Add(kv.Key);
                                }
                            }
                            for (int i = 0; i < dueKeys.Count; i++)
                                _hostSymmetricQueue.Remove(dueKeys[i]);
                        }
                    }
                }
            }

            if (turnCmds != null)
            {
                foreach (var c in turnCmds) c.TargetSimTick = targetTick;
                if (turnCmds.Count > 1)
                    turnCmds.Sort(CompareSymmetricTurnCommand);

                if (!LockstepClock.PausedBySession)
                {
                    bool? lastPauseCmd = null;
                    for (int i = 0; i < turnCmds.Count; i++)
                    {
                        var tc = turnCmds[i];
                        if (tc != null && tc.Type == NetCommandType.SetPaused)
                            lastPauseCmd = tc.TargetPausedState;
                    }
                    if (lastPauseCmd == true)
                        _hostSealedPauseAtTick = targetTick;
                    else if (lastPauseCmd == false)
                        _hostSealedPauseAtTick = -1;
                }

                // Append in broadcast batch order without re-sorting across earlier batches at the
                // same paused tick, so consecutive pause-time broadcasts execute in identical FIFO
                // order whether a peer drained them per-frame or caught up across multiple batches.
                lock (_pendingTurnCommands)
                {
                    if (!_pendingTurnCommands.TryGetValue(targetTick, out var slot))
                        _pendingTurnCommands[targetTick] = slot = new List<NetCommand>();
                    slot.AddRange(turnCmds);
                }
            }

            _networkGate.MarkReady(targetTick);

            EmitSerializedHostTurnBroadcast(targetTick, turnCmds);
        }

        private static void EmitSerializedHostTurnBroadcast(int targetTick, List<NetCommand> turnCmds)
        {
            int seq = ++_hostTurnSeq;
            byte[] payload;
            using (var ms = new MemoryStream(turnCmds != null ? (16 + turnCmds.Count * 32) : 16))
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write(targetTick);
                bw.Write((ushort)(turnCmds?.Count ?? 0));
                if (turnCmds != null)
                {
                    for (int i = 0; i < turnCmds.Count; i++)
                        turnCmds[i].WriteTo(bw);
                }
                bw.Write(seq);
                bw.Flush();
                payload = ms.ToArray();
            }

            _hostTurnHistoryRing[seq % HostTurnHistoryRingSize] = new HostTurnHistorySlot
            {
                Seq = seq,
                Payload = payload
            };

            Transport.Broadcast(SendChannel.ReliableCommand, PacketType.TurnInputBroadcast, w =>
            {
                w.Write(payload, 0, payload.Length);
            });
        }

        private static void ApplyAuthorizedClientTurn(int targetTick, List<NetCommand> cmds)
        {
            if (cmds != null && cmds.Count > 0)
            {
                // Host already sorted each TurnInputBroadcast batch deterministically;
                // preserve FIFO batch arrival order across multiple pause-time broadcasts at targetTick.
                lock (_pendingTurnCommands)
                {
                    if (!_pendingTurnCommands.TryGetValue(targetTick, out var slot))
                        _pendingTurnCommands[targetTick] = slot = new List<NetCommand>();
                    slot.AddRange(cmds);
                }
            }

            _networkGate.MarkReady(targetTick);
            if (targetTick > _clientHostPausedTick)
                _clientHostPauseKeepaliveUntilTicks = -1.0;

            if (cmds != null && cmds.Exists(c => c.Type == NetCommandType.MayorVoteOrSelect))
            {
                Patches.MayorSyncPatch.NotifyRemoteMayorCommitted(GameBridge.GetLevelCollectionCount("MayorStates"));
                Patches.MayorSyncPatch.CancelPendingMayorPopup();
                Patches.MayorSyncPatch.CloseActiveMayorWindow();
            }
        }

        private static void MaybeRequestMissingTurnGap(bool force = false)
        {
            if (Transport == null || Transport.IsHost || !IsSessionActive || !IsInSyncedLevel)
                return;
            if (_clientOutOfOrderTurns.Count == 0)
                return;

            double now = DXHelper_Environment.Ticks;
            if (!force && now >= _lastTurnGapRequestTicks && (now - _lastTurnGapRequestTicks) < 220.0)
                return;
            _lastTurnGapRequestTicks = now;

            int firstBufferedSeq = 0;
            foreach (var k in _clientOutOfOrderTurns.Keys)
            {
                firstBufferedSeq = k;
                break;
            }
            if (firstBufferedSeq <= _clientExpectedTurnSeq)
                return;

            int fromSeq = _clientExpectedTurnSeq;
            int toSeq = Math.Min(firstBufferedSeq - 1, fromSeq + 127);
            ModLogger.Warn($"[TurnGapRecovery] Requesting missing TurnInputBroadcast seq #{fromSeq}..#{toSeq} from Host (bufferedHead=#{firstBufferedSeq}).");
            Transport.SendToPeer(1, SendChannel.ReliableCommand, PacketType.TurnInputGapRequest, w =>
            {
                w.Write(fromSeq);
                w.Write(toSeq);
            });
        }

        public static double ComputeEstimatedActualDelayMs(double linkRttMs, int inputDelayTicks, int remoteClientCount)
        {
            if (linkRttMs < 0.0 || double.IsNaN(linkRttMs) || double.IsInfinity(linkRttMs))
                return -1.0;
            double inputDelayMs = Math.Max(MinInputDelayTicks, inputDelayTicks) * LockstepClock.MsPerLogicTick;
            double halfTickAlignMs = LockstepClock.MsPerLogicTick * 0.5;
            double multiPeerOverheadMs = remoteClientCount > 1 ? (remoteClientCount - 1) * 12.0 : 0.0;
            return linkRttMs + inputDelayMs + halfTickAlignMs + multiPeerOverheadMs;
        }

        public static double GetLocalEffectiveRttToHostMs()
        {
            if (!IsSessionActive || Transport == null) return -1.0;
            if (Transport.IsHost) return 0.0;
            if (IsFastLocalPath) return 0.0;
            if (Transport is ITransportDiagnostics diag && diag.TryGetPeerDiagnostics(1, out var pDiag) && pDiag.IsDirectUdp && pDiag.DirectRttMs > 0.0)
                return pDiag.DirectRttMs;
            if (LocalRttToHostMs >= 0.0)
                return LocalRttToHostMs;
            return CurrentSmoothedRttMs > 0.0 ? CurrentSmoothedRttMs : -1.0;
        }

        private static string FormatCompactPeerLabel(byte transportPid)
        {
            if (transportPid == 1) return Loc.T("peer.host_p1");
            byte slot = GetFactionSlotForTransportId(transportPid);
            string name = null;
            var peers = GetEffectivePeers();
            for (int i = 0; i < peers.Count; i++)
            {
                if (peers[i] != null && peers[i].PlayerId == transportPid)
                {
                    name = peers[i].PlayerName;
                    break;
                }
            }
            if (!string.IsNullOrEmpty(name))
            {
                int hashIdx = name.IndexOf('#');
                if (hashIdx > 0) name = name.Substring(0, hashIdx);
                name = name.Trim();
                if (name.Length > 5) name = name.Substring(0, 5);
                if (name.Length > 0)
                    return $"P{slot}({name})";
            }
            return $"P{slot}";
        }

        private static void ComputeHostRoomBottleneck(out byte bottleneckPid, out byte bottleneckKind)
        {
            bottleneckPid = 0;
            bottleneckKind = BottleneckKind_None;
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || !Transport.IsHost)
                return;
            if (LockstepClock.PausedBySession || (DXGame.Current != null && DXGame.Current.Paused))
                return;
            if (DeterministicSandboxPatches.SecondsSinceLastSimPauseOrLoad < 1.5)
                return;

            double gameSpeed = DXGame.Current?.GameSpeed ?? 1.0;
            double targetTps = 30.0 * Math.Max(0.1, gameSpeed);
            DeterministicSandboxPatches.GetPerfMetrics(out double hostMspt, out double hostTps);
            if (targetTps <= 0.1 || hostTps >= targetTps * 0.90)
                return;

            double tickBudgetMs = 1000.0 / Math.Max(1.0, targetTps);
            double hostFrameMs = DeterministicSandboxPatches.DiagAvgFrameMs;

            GetHostPaceAdjustment(out double paceMult, out int maxTicks);
            if ((paceMult > 1.04 || maxTicks == 0)
                && TryGetSlowestClientLagInfo(out byte slowPid, out int netLag, out _, out double sampleAgeMs, out double slowPeerMspt))
            {
                double peerRtt = IsFastLocalPath ? 0.0 : Math.Max(0.0, ResolveHostSidePeerRtt(slowPid, DXHelper_Environment.Ticks));
                if (sampleAgeMs >= 900.0 || (peerRtt >= 110.0 && netLag <= 3 && slowPeerMspt < tickBudgetMs * 0.78))
                {
                    bottleneckPid = slowPid;
                    bottleneckKind = BottleneckKind_Network;
                    return;
                }

                _peerSmoothedFrameMs.TryGetValue(slowPid, out double peerFrameMs);
                double peerMaxTicksPerFrame = gameSpeed > 1.05
                    ? Math.Max(2.0, Math.Ceiling(gameSpeed))
                    : Determinism.DeterministicSandboxPatches.ComputeOneXRenderDecoupleMaxTicks(slowPeerMspt, peerFrameMs);
                bottleneckPid = slowPid;
                bottleneckKind = (slowPeerMspt > 0.5 && slowPeerMspt < tickBudgetMs * 0.72 && (peerFrameMs / peerMaxTicksPerFrame) > tickBudgetMs * 1.08)
                    ? BottleneckKind_FrameRate
                    : BottleneckKind_Compute;
                return;
            }

            if (hostMspt >= tickBudgetMs * 0.80)
            {
                bottleneckPid = 1;
                bottleneckKind = BottleneckKind_Compute;
                return;
            }

            double hostMaxTicksPerFrame = gameSpeed > 1.05
                ? Math.Max(2.0, Math.Ceiling(gameSpeed))
                : Determinism.DeterministicSandboxPatches.ComputeOneXRenderDecoupleMaxTicks(hostMspt, Determinism.DeterministicSandboxPatches.DiagAvgPureRenderMs);
            if ((hostFrameMs / hostMaxTicksPerFrame) > tickBudgetMs * 1.08 && hostMspt < tickBudgetMs * 0.78)
            {
                bottleneckPid = 1;
                bottleneckKind = BottleneckKind_FrameRate;
                return;
            }

            if (CurrentSmoothedRttMs >= 100.0)
            {
                bottleneckPid = 0;
                bottleneckKind = BottleneckKind_Network;
                return;
            }

            bottleneckPid = 1;
            bottleneckKind = BottleneckKind_Compute;
        }

        public static string ClassifyTpsBottleneck(double mspt, double tps, double targetTps, double avgFrameMs)
            => ClassifyTpsBottleneck(mspt, tps, targetTps, avgFrameMs, out _);

        public static string ClassifyTpsBottleneck(double mspt, double tps, double targetTps, double avgFrameMs, out byte bottleneckCategory)
        {
            bottleneckCategory = 0;
            if (targetTps <= 0.1 || tps >= targetTps * 0.90)
                return string.Empty;
            if (DeterministicSandboxPatches.SecondsSinceLastSimPauseOrLoad < 1.5)
                return string.Empty;

            double tickBudgetMs = 1000.0 / Math.Max(1.0, targetTps);
            double localSpeed = DXGame.Current?.GameSpeed ?? 1.0;
            double localMaxTicksPerFrame = localSpeed > 1.05 ? Math.Max(2.0, Math.Ceiling(localSpeed)) : 2.0;

            if (!IsSessionActive || !IsInSyncedLevel || Transport == null)
            {
                bottleneckCategory = 1;
                if (mspt < tickBudgetMs * 0.72 && (avgFrameMs / localMaxTicksPerFrame) > tickBudgetMs * 1.08)
                    return Loc.T("bneck.fps_limit");
                return Loc.T("bneck.local_cpu");
            }

            if (Transport.IsHost)
            {
                ComputeHostRoomBottleneck(out byte bPid, out byte bKind);
                if (bKind == BottleneckKind_None)
                    return string.Empty;
                if (bKind == BottleneckKind_Network)
                {
                    bottleneckCategory = 2;
                    return bPid > 1 ? Loc.F("bneck.net_peer", FormatCompactPeerLabel(bPid)) : Loc.T("bneck.net_jitter");
                }
                if (bPid == 1)
                {
                    bottleneckCategory = 1;
                    return bKind == BottleneckKind_FrameRate ? Loc.T("bneck.local_fps") : Loc.T("bneck.local_cpu");
                }
                bottleneckCategory = 3;
                string pLabel = FormatCompactPeerLabel(bPid);
                return bKind == BottleneckKind_FrameRate ? Loc.F("bneck.peer_fps", pLabel) : Loc.F("bneck.peer_cpu", pLabel);
            }

            // Client side: check local overload first, then Host-reported room bottleneck, then network.
            if (mspt >= tickBudgetMs * 0.85)
            {
                bottleneckCategory = 1;
                return Loc.T("bneck.local_cpu");
            }

            if (_syncedRoomBottleneckKind != BottleneckKind_None)
            {
                byte bPid = _syncedRoomBottleneckPid;
                byte bKind = _syncedRoomBottleneckKind;
                if (bKind == BottleneckKind_Network)
                {
                    bottleneckCategory = 2;
                    return bPid == Transport.LocalPlayerId ? Loc.T("bneck.local_net_jitter") : Loc.T("bneck.net_jitter");
                }
                if (bPid == Transport.LocalPlayerId)
                {
                    bottleneckCategory = 1;
                    return bKind == BottleneckKind_FrameRate ? Loc.T("bneck.local_fps") : Loc.T("bneck.local_cpu");
                }
                if (bPid == 1)
                {
                    bottleneckCategory = 3;
                    return bKind == BottleneckKind_FrameRate ? Loc.T("bneck.host_fps") : Loc.T("bneck.host_cpu");
                }
                if (bPid > 1)
                {
                    bottleneckCategory = 3;
                    string allyLabel = FormatCompactPeerLabel(bPid);
                    return bKind == BottleneckKind_FrameRate ? Loc.F("bneck.ally_fps", allyLabel) : Loc.F("bneck.ally_cpu", allyLabel);
                }
            }

            if (mspt < tickBudgetMs * 0.72 && (avgFrameMs / localMaxTicksPerFrame) > tickBudgetMs * 1.12)
            {
                long gateBlockTs = Volatile.Read(ref DeterministicSandboxPatches.LastClientNetGateBlockTs);
                double sinceGateMs = gateBlockTs > 0L
                    ? (Stopwatch.GetTimestamp() - gateBlockTs) * 1000.0 / Stopwatch.Frequency
                    : 99999.0;
                if (sinceGateMs > 800.0)
                {
                    bottleneckCategory = 1;
                    return Loc.T("bneck.local_fps");
                }
            }

            double localRtt = GetLocalEffectiveRttToHostMs();
            double roomRtt = Math.Max(localRtt, CurrentSmoothedRttMs);
            if (roomRtt >= 110.0)
            {
                bottleneckCategory = 2;
                return Loc.T("bneck.net_jitter");
            }

            bottleneckCategory = 3;
            return Loc.T("bneck.other");
        }

        private static string ResolveHostSidePeerPath(byte peerId)
        {
            if (Transport is ITransportDiagnostics diag && diag.TryGetPeerDiagnostics(peerId, out var pDiag) && !string.IsNullOrEmpty(pDiag.PathSummary))
                return pDiag.PathSummary;
            return IsLocalLoopbackSession ? "Local Loopback (127.0.0.1)" : "Steam P2P";
        }

        private static double ResolveHostSidePeerRtt(byte peerId, double now)
        {
            if (Transport is ITransportDiagnostics diag && diag.TryGetPeerDiagnostics(peerId, out var pDiag)
                && pDiag.IsDirectUdp && pDiag.DirectRttMs > 0.0)
            {
                return pDiag.DirectRttMs;
            }
            if (_peerSmoothedRttMs.TryGetValue(peerId, out double rtt)
                && _peerRttSampleTicks.TryGetValue(peerId, out double sampleTs)
                && (now - sampleTs <= RttStalePeerMs || now < sampleTs))
            {
                return rtt;
            }
            return -1.0;
        }

        private static List<RoomPeerLinkSnapshot> RefreshHostPeerLinkSnapshots()
        {
            var peers = GetEffectivePeers();
            var remotePeers = new List<PeerInfo>(2);
            for (int i = 0; i < peers.Count; i++)
            {
                if (peers[i] != null && peers[i].PlayerId != 1)
                    remotePeers.Add(peers[i]);
            }
            remotePeers.Sort((a, b) => a.PlayerId.CompareTo(b.PlayerId));

            double now = DXHelper_Environment.Ticks;
            int clientCount = remotePeers.Count;
            var result = new List<RoomPeerLinkSnapshot>(clientCount);
            _syncedRoomPeerLinks.Clear();

            for (int i = 0; i < remotePeers.Count; i++)
            {
                var p = remotePeers[i];
                string path = ResolveHostSidePeerPath(p.PlayerId);
                string bulkPath = null;
                uint bulkKbps = 0;
                if (Transport is ITransportDiagnostics bDiag && bDiag.TryGetPeerDiagnostics(p.PlayerId, out var bpDiag))
                {
                    bulkPath = bpDiag.BulkPathSummary;
                    bulkKbps = bpDiag.BulkKbps;
                }
                double rawRtt = IsFastLocalPath ? 0.0 : ResolveHostSidePeerRtt(p.PlayerId, now);
                double est = ComputeEstimatedActualDelayMs(rawRtt, InputDelayTicks, clientCount);
                var snap = new RoomPeerLinkSnapshot
                {
                    PlayerId = p.PlayerId,
                    PlayerName = p.PlayerName ?? $"P{p.PlayerId}",
                    PathSummary = path,
                    BulkPathSummary = bulkPath,
                    BulkKbps = bulkKbps,
                    RawRttMs = rawRtt,
                    EstimatedActualDelayMs = est
                };
                _syncedRoomPeerLinks[p.PlayerId] = snap;
                result.Add(snap);
            }
            return result;
        }

        public static List<RoomPeerLinkSnapshot> GetRoomPeerConnectionSnapshots()
        {
            if (!IsSessionActive || Transport == null)
                return new List<RoomPeerLinkSnapshot>();

            if (Transport.IsHost)
                return RefreshHostPeerLinkSnapshots();

            var peers = GetEffectivePeers();
            var remotePeers = new List<PeerInfo>(2);
            for (int i = 0; i < peers.Count; i++)
            {
                if (peers[i] != null && peers[i].PlayerId != 1)
                    remotePeers.Add(peers[i]);
            }
            remotePeers.Sort((a, b) => a.PlayerId.CompareTo(b.PlayerId));

            int clientCount = remotePeers.Count;
            var result = new List<RoomPeerLinkSnapshot>(clientCount);
            byte localId = Transport.LocalPlayerId;
            for (int i = 0; i < remotePeers.Count; i++)
            {
                var p = remotePeers[i];
                _syncedRoomPeerLinks.TryGetValue(p.PlayerId, out var cached);

                string path = cached?.PathSummary;
                double rawRtt = cached != null ? cached.RawRttMs : -1.0;

                if (p.PlayerId == localId && Transport is ITransportDiagnostics diag && diag.TryGetPeerDiagnostics(1, out var localDiag))
                {
                    if (!string.IsNullOrEmpty(localDiag.PathSummary))
                        path = localDiag.PathSummary;
                    if (localDiag.IsDirectUdp && localDiag.DirectRttMs > 0.0)
                        rawRtt = localDiag.DirectRttMs;
                }
                if (string.IsNullOrEmpty(path))
                    path = IsLocalLoopbackSession ? "Local Loopback (127.0.0.1)" : "Steam Connecting";

                double est = ComputeEstimatedActualDelayMs(rawRtt, InputDelayTicks, clientCount);
                result.Add(new RoomPeerLinkSnapshot
                {
                    PlayerId = p.PlayerId,
                    PlayerName = p.PlayerName ?? $"P{p.PlayerId}",
                    PathSummary = path,
                    BulkPathSummary = cached?.BulkPathSummary,
                    BulkKbps = cached != null ? cached.BulkKbps : 0,
                    RawRttMs = rawRtt,
                    EstimatedActualDelayMs = est
                });
            }
            return result;
        }

        private static void ProbeNetworkRtt()
        {
            if (Transport == null || !Transport.IsHost || !HasJoinedClient) return;
            if (LockstepClock.LoadingLevel) return;
            bool inSyncedGame = IsInSyncedLevel && GameBridge.CurrentLevelState != null;
            bool inLobby = RoomPhase == LobbyRoomPhase.InLobby || RoomPhase == LobbyRoomPhase.HostSelectingMenu;
            if (!inSyncedGame && !inLobby) return;

            double now = DXHelper_Environment.Ticks;
            if (now - _lastRttProbeTicks < RttProbeIntervalMs && now >= _lastRttProbeTicks)
                return;

            _lastRttProbeTicks = now;
            uint seq = ++_rttPingSeq;
            long timestamp = Stopwatch.GetTimestamp();
            float hostSmoothedRtt = IsFastLocalPath ? 0f : (float)CurrentSmoothedRttMs;
            var linkSnapshots = RefreshHostPeerLinkSnapshots();
            ComputeHostRoomBottleneck(out byte roomBotPid, out byte roomBotKind);
            Transport.Broadcast(SendChannel.UnreliableSequenced, PacketType.RttPing, w =>
            {
                w.Write(seq);
                w.Write(timestamp);
                w.Write(hostSmoothedRtt);
                w.Write((byte)InputDelayTicks);
                w.Write((byte)linkSnapshots.Count);
                for (int i = 0; i < linkSnapshots.Count; i++)
                {
                    var s = linkSnapshots[i];
                    w.Write(s.PlayerId);
                    w.Write(s.PathSummary ?? string.Empty);
                    w.Write((float)s.RawRttMs);
                }
                w.Write((byte)linkSnapshots.Count);
                for (int i = 0; i < linkSnapshots.Count; i++)
                {
                    var s = linkSnapshots[i];
                    w.Write(s.PlayerId);
                    w.Write(s.BulkPathSummary ?? string.Empty);
                    w.Write(s.BulkKbps);
                }
                w.Write(roomBotPid);
                w.Write(roomBotKind);
            });
        }

        private static void UpdateAdaptiveInputDelay()
        {
            if (Transport == null || !Transport.IsHost) return;

            double now = DXHelper_Environment.Ticks;
            double maxMainRtt = -1.0;
            double maxEffectiveDelayRtt = -1.0;
            var diag = Transport as ITransportDiagnostics;

            foreach (var p in GetEffectivePeers())
            {
                if (p.PlayerId == 1) continue;
                double mainRtt = -1.0;
                if (_peerSmoothedRttMs.TryGetValue(p.PlayerId, out double rtt)
                    && _peerRttSampleTicks.TryGetValue(p.PlayerId, out double sampleTs)
                    && (now - sampleTs <= RttStalePeerMs || now < sampleTs))
                {
                    mainRtt = rtt;
                    if (rtt > maxMainRtt) maxMainRtt = rtt;
                }

                double peerDelayRtt = mainRtt;
                if (diag != null && diag.TryGetPeerDiagnostics(p.PlayerId, out var pDiag)
                    && pDiag.IsDirectUdp && pDiag.DirectRttMs > 0.0)
                {
                    // Keep sub-15ms physical LAN at 1 tick (ignoring single-frame PollEvents jitter <= 65ms),
                    // while still honoring genuine ReliableCommand/TCP congestion (> DirectRttMs + 65ms).
                    peerDelayRtt = pDiag.DirectRttMs <= 15.0
                        ? pDiag.DirectRttMs
                        : Math.Max(pDiag.DirectRttMs, mainRtt > 0.0 ? Math.Min(mainRtt, pDiag.DirectRttMs + 28.0) : pDiag.DirectRttMs);
                    if (mainRtt > pDiag.DirectRttMs + 65.0)
                        peerDelayRtt = Math.Max(peerDelayRtt, mainRtt - 35.0);
                }
                if (peerDelayRtt > maxEffectiveDelayRtt)
                    maxEffectiveDelayRtt = peerDelayRtt;
            }

            if (maxMainRtt < 0.0 && maxEffectiveDelayRtt < 0.0)
            {
                CurrentSmoothedRttMs = 0.0;
                return;
            }

            double effectiveDelayRtt = maxEffectiveDelayRtt >= 0.0 ? maxEffectiveDelayRtt : maxMainRtt;
            bool fastLocal = IsFastLocalPath;
            CurrentSmoothedRttMs = fastLocal
                ? 0.0
                : (maxMainRtt >= 0.0 ? maxMainRtt : effectiveDelayRtt);

            int cur = InputDelayTicks;
            int desired = cur;
            if (fastLocal) desired = MinInputDelayTicks;
            else if (effectiveDelayRtt > 145.0) desired = 4;
            else if (effectiveDelayRtt > 100.0) desired = (cur == 4 && effectiveDelayRtt >= 122.0) ? 4 : 3;
            else if (effectiveDelayRtt > 64.0) desired = (cur >= 3 && effectiveDelayRtt >= 82.0) ? 3 : 2;
            else if (cur == 2 && effectiveDelayRtt >= 50.0) desired = 2;
            else desired = 1;

            // Test-only override: loopback is always "fast local" (delay 1), so cross-machine
            // delays of 2..4 ticks cannot otherwise be exercised by automated runs.
            if (ForcedInputDelayTicks > 0) desired = ForcedInputDelayTicks;

            desired = Math.Max(MinInputDelayTicks, Math.Min(MaxInputDelayTicks, desired));
            if (desired == cur) return;
            if (now - _lastDelayAdjustTicks < DelayAdjustCooldownMs && now >= _lastDelayAdjustTicks)
                return;

            _lastDelayAdjustTicks = now;
            InputDelayTicks = desired;
            ModLogger.Info($"[AdaptiveDelay] InputDelayTicks {cur} -> {desired} (delayRtt={effectiveDelayRtt:F1}ms, mainRtt={CurrentSmoothedRttMs:F1}ms)");
        }

        private static void UpdatePeerSimTick(byte peerId, int simTick)
        {
            if (peerId == 0 || peerId == 1 || simTick < 0) return;
            if (_peerLastSimTick.TryGetValue(peerId, out int prevTick) && simTick < prevTick)
            {
                // Ignore stale out-of-order UDP RttPong samples, unless a snapshot reload reset tick downward.
                if (prevTick - simTick < 300) return;
            }
            _peerLastSimTick[peerId] = simTick;
            _peerLastSimTickWallMs[peerId] = DXHelper_Environment.Ticks;
        }

        private static bool TryGetSlowestClientLagInfo(
            out byte slowestPlayerId,
            out int maxNetLagTicks,
            out int maxRawLagTicks,
            out double slowestSampleAgeMs,
            out double slowestPeerMsptMs,
            bool includeStale = false)
        {
            slowestPlayerId = 0;
            maxNetLagTicks = 0;
            maxRawLagTicks = 0;
            slowestSampleAgeMs = double.MaxValue;
            slowestPeerMsptMs = 0.0;
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || !Transport.IsHost)
                return false;

            int hostTick = DXGame.Current?.IAIterationInt ?? 0;
            double now = DXHelper_Environment.Ticks;
            bool found = false;

            DeterministicSandboxPatches.GetPerfMetrics(out double hostMspt, out double hostTps);
            double gameSpeed = DXGame.Current?.GameSpeed ?? 1.0;
            double effTickMs = hostTps > 4.0
                ? (1000.0 / hostTps)
                : Math.Max(LockstepClock.MsPerLogicTick / Math.Max(0.1, gameSpeed), hostMspt);
            effTickMs = Math.Max(16.0, Math.Min(120.0, effTickMs));

            foreach (var p in GetEffectivePeers())
            {
                if (p.PlayerId == 1) continue;
                if (_peerLastSimTick.TryGetValue(p.PlayerId, out int peerTick)
                    && _peerLastSimTickWallMs.TryGetValue(p.PlayerId, out double sampleTs)
                    && now >= sampleTs)
                {
                    double ageMs = now - sampleTs;
                    if (!includeStale && ageMs > ClientLagStaleMs)
                        continue;

                    int rawLag = Math.Max(0, hostTick - peerTick);
                    double peerRttMs = IsFastLocalPath ? 0.0 : Math.Max(0.0, ResolveHostSidePeerRtt(p.PlayerId, now));
                    int transitTicks = (int)Math.Round((peerRttMs + Math.Min(ageMs, 65.0)) / effTickMs);
                    transitTicks = Math.Max(0, Math.Min(8, transitTicks));
                    int preSyncCushion = (EnableAsyncPosAlign && !IsStrictMode)
                        ? (IsFastLocalPath ? 1 : Math.Min(4, InputDelayTicks + 1))
                        : 0;
                    int netLag = Math.Max(0, rawLag - transitTicks - preSyncCushion);
                    _peerSmoothedMsptMs.TryGetValue(p.PlayerId, out double peerMspt);

                    bool isSlower = !found
                        || netLag > maxNetLagTicks
                        || (netLag == maxNetLagTicks && peerMspt > slowestPeerMsptMs + 1.0)
                        || (netLag == maxNetLagTicks && Math.Abs(peerMspt - slowestPeerMsptMs) <= 1.0 && rawLag > maxRawLagTicks);
                    if (isSlower)
                    {
                        slowestPlayerId = p.PlayerId;
                        maxNetLagTicks = netLag;
                        maxRawLagTicks = rawLag;
                        slowestSampleAgeMs = ageMs;
                        slowestPeerMsptMs = peerMspt;
                        found = true;
                    }
                }
            }
            return found;
        }

        /// <summary>
        /// Backpressure for Host tick pacing driven by net compute backlog (after subtracting normal
        /// per-peer RTT + report transit ticks) and smoothed Client MSPT rate matching, avoiding false
        /// slowdowns on Virtual LAN / WAN links and eliminating sawtooth 9t hard-stop stalls.
        /// </summary>
        internal static void ComputeHostBackpressureAdjustment(
            double gameSpeed,
            int netLagTicks,
            double slowPeerMspt,
            double peerFrameMs,
            bool slowTickRegime,
            out double paceMultiplier,
            out int maxTicks)
        {
            paceMultiplier = 1.0;
            int speedCeil = gameSpeed > 1.05 ? Math.Max(2, (int)Math.Ceiling(gameSpeed)) : 1;
            maxTicks = speedCeil > 1 ? Math.Min(16, speedCeil + 2) : 3;

            double baseStepMs = LockstepClock.MsPerLogicTick / Math.Max(0.1, gameSpeed);
            int holdNetLag = speedCeil > 1
                ? Math.Max(12, speedCeil * 4 + 4)
                : (slowTickRegime ? 14 : 11);

            if (netLagTicks >= holdNetLag)
            {
                maxTicks = 0;
                return;
            }

            int startBackpressureLag = speedCeil > 1 ? Math.Max(4, speedCeil * 2) : 3;
            if (netLagTicks >= startBackpressureLag)
            {
                // Decoupled simulation runs up to 2 ticks per render frame at 1x (smoothCap = 2) and more
                // during catchup; a 40ms MSPT Client running 2 ticks per 80ms frame retires 1 tick per 40ms,
                // NOT 1 tick per 80ms! Divide peerFrameMs by per-frame tick capacity so only genuine extreme
                // GPU render stalls (< 15 FPS with idle CPU) raise peerEffectiveStepMs above slowPeerMspt.
                double peerEffectiveStepMs = slowPeerMspt;
                double clientSmoothTicksPerFrame = speedCeil > 1 ? Math.Max(2.0, speedCeil) : 2.0;
                if (netLagTicks >= 5
                    && peerFrameMs > 0.0
                    && (peerFrameMs / clientSmoothTicksPerFrame) > peerEffectiveStepMs)
                {
                    double frameStepMs = peerFrameMs / clientSmoothTicksPerFrame;
                    peerEffectiveStepMs = Math.Min(frameStepMs, Math.Max(peerEffectiveStepMs, baseStepMs) * 1.45);
                }

                double peerRateMult = (peerEffectiveStepMs > baseStepMs && baseStepMs > 1.0)
                    ? Math.Min(2.25, (peerEffectiveStepMs * 1.02) / baseStepMs)
                    : 1.0;
                double baseRateMult = Math.Max(1.0, peerRateMult);
                double drainAdd = Math.Max(0, netLagTicks - startBackpressureLag) * 0.045;
                paceMultiplier = Math.Min(2.40, baseRateMult + drainAdd);
                // Keep maxTicks >= 2 at 1x while below near-hold threshold so Host's own 45~75ms physics/render
                // frames still retire owed paced ticks via ConsumeHostRealTimeTicks(paceMultiplier) without dropping TPS.
                maxTicks = speedCeil > 1
                    ? Math.Max(1, (speedCeil + 1) / 2)
                    : (netLagTicks >= holdNetLag - 2 ? 1 : 2);
            }
            else if (netLagTicks >= Math.Max(2, startBackpressureLag - 1)
                     && slowPeerMspt > baseStepMs * 1.08
                     && baseStepMs > 1.0)
            {
                // Early gentle rate matching when smoothed peer MSPT already exceeds the tick budget,
                // preventing 0 -> startBackpressureLag sawtooth bursts into holdNetLag.
                double gentleRateMult = Math.Min(1.85, (slowPeerMspt * 1.01) / baseStepMs);
                paceMultiplier = Math.Max(1.0, gentleRateMult);
            }
        }

        internal static void GetHostPaceAdjustment(out double paceMultiplier, out int maxTicks)
        {
            paceMultiplier = 1.0;
            double gameSpeed = DXGame.Current?.GameSpeed ?? 1.0;
            int speedCeil = gameSpeed > 1.05 ? Math.Max(2, (int)Math.Ceiling(gameSpeed)) : 1;
            maxTicks = speedCeil > 1 ? Math.Min(16, speedCeil + 2) : 3;

            if (!IsSessionActive || !IsInSyncedLevel || Transport == null || !Transport.IsHost)
                return;
            if (LockstepClock.PausedBySession || _awaitingClientSnapshotAck || _hostWaitingOwnReload
                || Testing.DeterministicReplayVerifier.IsRunning)
                return;
            if (Testing.TestHarnessConfig.ControlEnabled
                && Testing.TestHarnessConfig.StallTurnsUntilMs > 0.0
                && DXHelper_Environment.Ticks < Testing.TestHarnessConfig.StallTurnsUntilMs)
            {
                maxTicks = 0;
                return;
            }
            if (!TryGetSlowestClientLagInfo(out byte slowPid, out int netLagTicks, out _, out _, out double slowPeerMspt))
                return;

            bool slowTickRegime = DeterministicSandboxPatches.DiagAvgTickLogicMs > 30.0 || slowPeerMspt > 34.0;
            _peerSmoothedFrameMs.TryGetValue(slowPid, out double peerFrameMs);
            ComputeHostBackpressureAdjustment(
                gameSpeed,
                netLagTicks,
                slowPeerMspt,
                peerFrameMs,
                slowTickRegime,
                out paceMultiplier,
                out maxTicks);
        }

        private static void LogPeriodicLatencyStats()
        {
            if (!IsSessionActive || !IsInSyncedLevel || Transport == null) return;
            double now = DXHelper_Environment.Ticks;
            if (now - _lastLatencyStatsLogTicks < 10000.0 && now >= _lastLatencyStatsLogTicks)
                return;
            _lastLatencyStatsLogTicks = now;

            double avgMs = 0.0, p95Ms = 0.0, maxMs = 0.0;
            int count;
            lock (_cmdE2ELatencySamplesMs)
            {
                count = _cmdE2ELatencySamplesMs.Count;
                if (count > 0)
                {
                    var copy = new List<double>(_cmdE2ELatencySamplesMs);
                    _cmdE2ELatencySamplesMs.Clear();
                    copy.Sort();
                    double sum = 0.0;
                    for (int i = 0; i < copy.Count; i++) sum += copy[i];
                    avgMs = sum / count;
                    int p95Idx = Math.Min(count - 1, (int)Math.Floor((count - 1) * 0.95));
                    p95Ms = copy[p95Idx];
                    maxMs = copy[count - 1];
                }
            }

            var diag = Transport as ITransportDiagnostics;
            string path = diag != null ? diag.ActivePathSummary : Transport.GetType().Name;
            double directRtt = diag != null ? diag.ActiveDirectRttMs : -1.0;
            string statsLine = diag != null ? diag.GetDebugStatsLine() : string.Empty;
            string role = Transport.IsHost ? "Host" : "Client";

            string lagPart = string.Empty;
            if (Transport.IsHost)
            {
                if (TryGetSlowestClientLagInfo(out byte slowPid, out int netLag, out int rawLag, out _, out double peerMspt))
                    lagPart = $" slow={FormatCompactPeerLabel(slowPid)} clientLag={netLag}t(raw={rawLag}t,mspt={peerMspt:F1}ms)";
            }
            else
            {
                int curTick = DXGame.Current?.IAIterationInt ?? 0;
                int cLag = Math.Max(0, _networkGate.ReadyThrough - curTick);
                lagPart = $" tickLag={cLag}t({cLag * 33.3:F0}ms)";
            }

            ModLogger.Info(
                $"[LatencyStats] role={role} path=\"{path}\" rtt={CurrentSmoothedRttMs:F1}ms directRtt={directRtt:F1}ms " +
                $"delay={InputDelayTicks}t({InputDelayTicks * 33.3:F0}ms){lagPart} cmdN={count} cmdAvg={avgMs:F1}ms cmdP95={p95Ms:F1}ms cmdMax={maxMs:F1}ms" +
                (string.IsNullOrEmpty(statsLine) ? string.Empty : $" | {statsLine}"));
        }

        private static void RunEpochHashAndChecksum(int curTick)
        {
            bool hasDigest = false;
            StateHasher.LevelStateSnapshotDigest digest = default;
            List<StateHasher.EntityPosSample> dynamicPositions = null;
            List<StateHasher.ProdQueueSample> prodQueues = null;

            if (_lastCheckedSimTick < 0)
            {
                dynamicPositions = new List<StateHasher.EntityPosSample>(2048);
                prodQueues = new List<StateHasher.ProdQueueSample>(16);
                digest = StateHasher.ComputeDigest(dynamicPositions, prodQueues);
                _epochHasher.Reset();
                hasDigest = true;
            }
            else if (_epochHasher.Step(curTick, out digest, out dynamicPositions, out prodQueues))
            {
                hasDigest = true;
            }

            if (!hasDigest) return;

            _lastCheckedSimTick = digest.SimTick;

            // Prune stale digests (keep ~40s of history) so dictionaries cannot grow unbounded.
            if (Transport.IsHost)
            {
                if (_hostTickDigests.Count > 0)
                {
                    var stale = new List<int>();
                    foreach (var k in _hostTickDigests.Keys)
                        if (k < curTick - 1200) stale.Add(k);
                    foreach (var k in stale) _hostTickDigests.Remove(k);
                }
                if (_clientTickDigests.Count > 0)
                {
                    var stale = new List<int>();
                    foreach (var k in _clientTickDigests.Keys)
                        if (k < curTick - 1200) stale.Add(k);
                    foreach (var k in stale) _clientTickDigests.Remove(k);
                }
            }

            CacheTickPositions(digest.SimTick, dynamicPositions, in digest, prodQueues);

            long idCounter = LockstepClock.CurrentSyncedEntityIdCounter;
            if (Transport.IsHost)
            {
                _hostTickDigests[digest.SimTick] = new TickDigestRecord { Digest = digest, Summary = null, SyncedIdCounter = idCounter, HasFullDetail = true };
                VerifyTickChecksum(digest.SimTick);
            }
            else
            {
                List<OwnedUnitPosSample> ownedUnits = CollectClientOwnedActiveUnits(digest.SimTick, dynamicPositions);
                _clientEpochDetails[digest.SimTick] = new ClientEpochDetailEntry { Digest = digest, OwnedUnits = ownedUnits };
                _clientEpochDetailOrder.Enqueue(digest.SimTick);
                while (_clientEpochDetailOrder.Count > ClientEpochDetailCacheLimit)
                    _clientEpochDetails.Remove(_clientEpochDetailOrder.Dequeue());

                Transport.SendToPeer(1, SendChannel.ReliableOrdered, PacketType.StateChecksumReport, w =>
                {
                    if (_useCompactWireProtocol)
                        WriteStage1DigestReport(w, in digest, ownedUnits, idCounter);
                    else
                        WriteDigestReport(w, in digest, FormatDigestSummary(in digest), ownedUnits, idCounter);
                });
            }
        }

        private static void WriteFactionUnitPosPayload(BinaryWriter w, byte authOwner, int gen, int tick, List<FactionUnitPosEntry> units)
        {
            w.Write(authOwner);
            w.Write(gen);
            w.Write(tick);
            ushort cnt = (ushort)(units != null ? Math.Min(units.Count, MaxFactionUnitsPerSync) : 0);
            w.Write(cnt);
            for (int i = 0; i < cnt; i++)
            {
                w.Write(units[i].Id);
                w.Write(units[i].X);
                w.Write(units[i].Y);
            }
        }

        private static void WriteClientZombieKillPayload(BinaryWriter w, int gen, byte senderSlot, int killTick, List<ulong> ids)
        {
            w.Write(gen);
            w.Write(senderSlot);
            w.Write(killTick);
            ushort cnt = (ushort)(ids != null ? ids.Count : 0);
            w.Write(cnt);
            for (int i = 0; i < cnt; i++)
                w.Write(ids[i]);
        }

        public static void OnSyncedEntityDied(DXEntity entity)
        {
            if (entity == null || Transport == null) return;
            if (!IsDirectZombieKillSyncActive)
                return;
            if (Transport.IsHost)
                return;
            if (LockstepClock.LoadingLevel || GameBridge.IsGameLoading() || IsSnapshotReloadOrBarrierInProgress
                || _levelEndedSynced || GameBridge.IsLevelEnded())
                return;

            ulong id = entity.ID;
            if (id == 0UL || (id & 0x8000000000000000UL) != 0UL)
                return;
            if (!GameBridge.IsZombieType(entity.GetType()))
                return;

            double nowMs = DXHelper_Environment.Ticks;
            int killTick = DXGame.Current?.IAIterationInt ?? 0;
            lock (_zombieKillSync)
            {
                if (_remotelyKilledZombieIdSet.Contains(id))
                    return;
                RecordLocalZombieKillTombstoneLocked(id, nowMs);
                if (_pendingSentZombieKillSet.Add(id))
                {
                    _pendingOutboundZombieKills.Add(id);
                    if (killTick > _pendingOutboundZombieKillTick)
                        _pendingOutboundZombieKillTick = killTick;
                }
            }
        }

        private static void RecordLocalZombieKillTombstoneLocked(ulong id, double nowMs)
        {
            if (!_localZombieKillTombstoneMs.ContainsKey(id))
            {
                _localZombieKillTombstoneOrder.Enqueue(id);
                while (_localZombieKillTombstoneOrder.Count > MaxLocalZombieKillTombstones)
                {
                    ulong old = _localZombieKillTombstoneOrder.Dequeue();
                    _localZombieKillTombstoneMs.Remove(old);
                }
            }
            _localZombieKillTombstoneMs[id] = nowMs;
        }

        private static bool IsZombieInLocalKillTombstoneReadOnly(ulong id)
        {
            if (id == 0UL) return false;
            double nowMs = DXHelper_Environment.Ticks;
            lock (_zombieKillSync)
            {
                if (_localZombieKillTombstoneMs.TryGetValue(id, out double killedAtMs))
                    return nowMs < killedAtMs || (nowMs - killedAtMs) <= LocalZombieKillTombstoneTtlMs;
                return false;
            }
        }

        private static bool IsZombieInLocalKillTombstoneAndRequeue(ulong id)
        {
            if (id == 0UL) return false;
            double nowMs = DXHelper_Environment.Ticks;
            lock (_zombieKillSync)
            {
                if (!_localZombieKillTombstoneMs.TryGetValue(id, out double killedAtMs))
                    return false;
                if (nowMs >= killedAtMs && (nowMs - killedAtMs) > LocalZombieKillTombstoneTtlMs)
                {
                    _localZombieKillTombstoneMs.Remove(id);
                    return false;
                }
                if (EnableClientDirectZombieKill && Transport != null && !Transport.IsHost && !_pendingOutboundZombieKills.Contains(id))
                {
                    _pendingOutboundZombieKills.Add(id);
                    int requeueTick = DXGame.Current?.IAIterationInt ?? 0;
                    if (requeueTick > _pendingOutboundZombieKillTick)
                        _pendingOutboundZombieKillTick = requeueTick;
                }
                return true;
            }
        }

        private static void FlushPendingZombieKills()
        {
            if (Transport == null || Transport.IsHost) return;
            if (!IsDirectZombieKillSyncActive) return;

            List<ulong> batch = null;
            int killTick = 0;
            lock (_zombieKillSync)
            {
                if (_pendingOutboundZombieKills.Count == 0) return;
                int take = Math.Min(MaxDirectZombieKillBatch, _pendingOutboundZombieKills.Count);
                batch = new List<ulong>(take);
                for (int i = 0; i < take; i++)
                    batch.Add(_pendingOutboundZombieKills[i]);
                _pendingOutboundZombieKills.RemoveRange(0, take);
                killTick = _pendingOutboundZombieKillTick > 0
                    ? _pendingOutboundZombieKillTick
                    : (DXGame.Current?.IAIterationInt ?? 0);
                if (_pendingOutboundZombieKills.Count == 0)
                {
                    _pendingOutboundZombieKillTick = 0;
                    if (_pendingSentZombieKillSet.Count > 1024)
                        _pendingSentZombieKillSet.Clear();
                }
            }

            if (batch == null || batch.Count == 0) return;
            int wireEpoch = _syncedBarrierEpochTick;
            if (wireEpoch < 0) return;
            byte senderSlot = CommandInterceptor.LocalPlayerId;
            if (senderSlot < 1 || senderSlot > 3)
                senderSlot = GetFactionSlotForTransportId(Transport.LocalPlayerId);
            Transport.SendToPeer(1, SendChannel.ReliableOrdered, PacketType.ClientZombieKill, w =>
            {
                WriteClientZombieKillPayload(w, wireEpoch, senderSlot, killTick, batch);
            });
        }

        private static void CopyTrackedControllerOwnersForUnitSync(DXGame game, List<KeyValuePair<ulong, byte>> dest)
        {
            dest.Clear();
            if (IsMultiFactionActive)
            {
                FactionOwnershipTracker.CopyTrackedOwners(dest);
                return;
            }

            lock (_unitOwnershipSync)
            {
                if (_archonTrackedUnitIds.Count == 0) return;
                List<ulong> dead = null;
                foreach (ulong id in _archonTrackedUnitIds)
                {
                    DXEntity cur = game.GetEntityByID(id);
                    if (cur == null || cur.Disposed)
                    {
                        (dead ?? (dead = new List<ulong>(8))).Add(id);
                        continue;
                    }
                    byte owner = 1;
                    if (_unitOwnership.TryGetValue(id, out var entry) && entry.PlayerId >= 1 && entry.PlayerId <= 3)
                        owner = entry.PlayerId;
                    dest.Add(new KeyValuePair<ulong, byte>(id, owner));
                }
                if (dead != null)
                {
                    for (int i = 0; i < dead.Count; i++)
                    {
                        _archonTrackedUnitIds.Remove(dead[i]);
                        _unitOwnership.Remove(dead[i]);
                    }
                }
            }
        }

        private static void CaptureAndBroadcastMultiFactionUnitPositions(int curTick)
        {
            if (!IsControllerUnitPosSyncActive || Transport == null)
                return;
            var game = DXGame.Current;
            if (game == null) return;

            CopyTrackedControllerOwnersForUnitSync(game, _scratchFactionOwners);
            int totalTracked = _scratchFactionOwners.Count;
            var snapshot = new Dictionary<ulong, PointF>(Math.Max(16, totalTracked));
            List<FactionUnitPosEntry> outbound = null;

            byte localPid = CommandInterceptor.LocalPlayerId;
            if (localPid < 1 || localPid > 3)
                localPid = Transport.IsHost ? (byte)1 : GetFactionSlotForTransportId(Transport.LocalPlayerId);
            bool canSendLocal = Transport.IsHost || !IsMultiFactionActive || !FactionOwnershipTracker.IsExiled(localPid);

            int startIdx = totalTracked > 0 ? (_controllerUnitSyncCursor % totalTracked) : 0;
            for (int n = 0; n < totalTracked; n++)
            {
                int idx = (startIdx + n) % totalTracked;
                var kv = _scratchFactionOwners[idx];
                DXEntity e = game.GetEntityByID(kv.Key);
                if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic
                    || GameBridge.IsZombieType(e.GetType())
                    || GameBridge.HasInsideBuildingComponent(e))
                    continue;

                float qx = LockstepClock.QuantizeCoord(e.Position.X);
                float qy = LockstepClock.QuantizeCoord(e.Position.Y);
                snapshot[kv.Key] = new PointF(qx, qy);

                if (!canSendLocal) continue;
                bool exiledInMf = IsMultiFactionActive && FactionOwnershipTracker.IsExiled(kv.Value);
                bool sendThisUnit = kv.Value == localPid
                    || (Transport.IsHost && kv.Value != 1 && !exiledInMf && !IsFactionSlotOnline(kv.Value));
                if (sendThisUnit && (outbound == null || outbound.Count < MaxFactionUnitsPerSync))
                {
                    (outbound ?? (outbound = new List<FactionUnitPosEntry>(64))).Add(new FactionUnitPosEntry
                    {
                        Id = kv.Key,
                        X = qx,
                        Y = qy
                    });
                    if (outbound.Count == MaxFactionUnitsPerSync)
                        _controllerUnitSyncCursor = (idx + 1) % totalTracked;
                }
            }
            if (outbound == null || outbound.Count < MaxFactionUnitsPerSync)
                _controllerUnitSyncCursor = 0;

            if (!_factionPosHistory.ContainsKey(curTick))
            {
                _factionPosHistoryOrder.Enqueue(curTick);
                while (_factionPosHistoryOrder.Count > FactionPosHistoryDepth)
                {
                    int oldTick = _factionPosHistoryOrder.Dequeue();
                    _factionPosHistory.Remove(oldTick);
                }
            }
            _factionPosHistory[curTick] = snapshot;

            if (outbound == null || outbound.Count == 0)
                return;

            int wireEpoch = _syncedBarrierEpochTick;
            if (wireEpoch < 0)
                return;
            if (Transport.IsHost)
            {
                Transport.Broadcast(SendChannel.ReliableOrdered, PacketType.FactionUnitPosSync, w =>
                {
                    WriteFactionUnitPosPayload(w, localPid, wireEpoch, curTick, outbound);
                });
            }
            else
            {
                Transport.SendToPeer(1, SendChannel.ReliableOrdered, PacketType.FactionUnitPosSync, w =>
                {
                    WriteFactionUnitPosPayload(w, localPid, wireEpoch, curTick, outbound);
                });
            }
        }

        private static void CollectBossEntitiesOfType(
            DXGame game,
            Type bossType,
            Dictionary<ulong, BossHistEntry> histSnap,
            List<BossFastSyncEntry> hostOut)
        {
            if (bossType == null) return;
            IEnumerable<DXEntity> set;
            try { set = game.EntitiesOfType(bossType); }
            catch { return; }
            if (set == null) return;

            foreach (var e in set)
            {
                if (e == null || e.Disposed || (e.ID & 0x8000000000000000UL) != 0UL)
                    continue;
                float qx = LockstepClock.QuantizeCoord(e.Position.X);
                float qy = LockstepClock.QuantizeCoord(e.Position.Y);
                int life = GameBridge.GetLifeValue(e);
                GameBridge.GetZombieAggroSignature(e, out bool alerted);

                if (histSnap != null)
                {
                    GameBridge.GetEntityCombatAndMoveTargets(e, out ulong tgtId, out _, out _);
                    histSnap[e.ID] = new BossHistEntry
                    {
                        Pos = new PointF(qx, qy),
                        Life = life,
                        IsAlerted = alerted,
                        TargetEntityId = tgtId
                    };
                }

                if (hostOut != null)
                {
                    GameBridge.GetEntityCombatAndMoveTargets(e, out ulong tgtId, out float mx, out float my);
                    bool hasPrev = _hostLastBroadcastBossState.TryGetValue(e.ID, out var prev);
                    bool idleUnchanged = hasPrev
                        && !alerted
                        && tgtId == 0UL
                        && !prev.IsAlerted
                        && prev.TargetEntityId == 0UL
                        && prev.Life == life
                        && Math.Abs(prev.Pos.X - qx) < 0.001f
                        && Math.Abs(prev.Pos.Y - qy) < 0.001f;
                    if (idleUnchanged)
                        continue;

                    if (hostOut.Count < MaxBossFastSyncEntries)
                    {
                        _hostLastBroadcastBossState[e.ID] = new BossHistEntry
                        {
                            Pos = new PointF(qx, qy),
                            Life = life,
                            IsAlerted = alerted,
                            TargetEntityId = tgtId
                        };
                        hostOut.Add(new BossFastSyncEntry
                        {
                            Id = e.ID,
                            X = qx,
                            Y = qy,
                            Life = life,
                            IsAlerted = alerted,
                            TargetEntityId = tgtId,
                            MoveX = mx,
                            MoveY = my
                        });
                    }
                }
            }
        }

        private static Dictionary<ulong, BossHistEntry> RentBossHistDict()
        {
            if (_bossHistPool.Count > 0)
            {
                var d = _bossHistPool.Pop();
                d.Clear();
                return d;
            }
            return new Dictionary<ulong, BossHistEntry>(128);
        }

        private static void CaptureAndBroadcastHostBossFastSync(int curTick)
        {
            if (!EnableAsyncPosAlign || IsStrictMode || Transport == null)
                return;
            var game = DXGame.Current;
            if (game == null) return;

            bool isHost = Transport.IsHost;
            if (isHost)
            {
                bool hasClients = Transport.ConnectedPeers != null && Transport.ConnectedPeers.Count > 1;
                if (!hasClients)
                    return;

                int wireEpoch = _syncedBarrierEpochTick;
                if (wireEpoch < 0)
                    return;

                _hostBossOutboundScratch.Clear();
                CollectBossEntitiesOfType(game, GameBridge.TypeZombieGiant, null, _hostBossOutboundScratch);
                CollectBossEntitiesOfType(game, GameBridge.TypeZombieMutant, null, _hostBossOutboundScratch);

                if (_hostBossOutboundScratch.Count == 0)
                    return;

                _hostBossOutboundScratch.Sort((a, b) => a.Id.CompareTo(b.Id));
                int count = Math.Min(MaxBossFastSyncEntries, _hostBossOutboundScratch.Count);
                Transport.Broadcast(SendChannel.ReliableOrdered, PacketType.HostBossFastSync, w =>
                {
                    w.Write(wireEpoch);
                    w.Write(curTick);
                    w.Write((byte)count);
                    for (int i = 0; i < count; i++)
                    {
                        var b = _hostBossOutboundScratch[i];
                        w.Write(b.Id);
                        w.Write(b.X);
                        w.Write(b.Y);
                        w.Write(b.Life);
                        byte flags = (byte)((b.IsAlerted ? 1 : 0)
                            | (b.TargetEntityId != 0UL ? 2 : 0)
                            | (!float.IsNaN(b.MoveX) && !float.IsNaN(b.MoveY) ? 4 : 0));
                        w.Write(flags);
                        if ((flags & 2) != 0) w.Write(b.TargetEntityId);
                        if ((flags & 4) != 0) { w.Write(b.MoveX); w.Write(b.MoveY); }
                    }
                });
                return;
            }

            var histSnap = RentBossHistDict();
            CollectBossEntitiesOfType(game, GameBridge.TypeZombieGiant, histSnap, null);
            CollectBossEntitiesOfType(game, GameBridge.TypeZombieMutant, histSnap, null);

            if (_bossPosHistory.TryGetValue(curTick, out var existingSameTick) && existingSameTick != null)
            {
                existingSameTick.Clear();
                if (_bossHistPool.Count < 32)
                    _bossHistPool.Push(existingSameTick);
            }
            if (!_bossPosHistory.ContainsKey(curTick))
            {
                _bossPosHistoryOrder.Enqueue(curTick);
                while (_bossPosHistoryOrder.Count > FactionPosHistoryDepth)
                {
                    int oldTick = _bossPosHistoryOrder.Dequeue();
                    if (_bossPosHistory.TryGetValue(oldTick, out var oldDict) && oldDict != null)
                    {
                        _bossPosHistory.Remove(oldTick);
                        oldDict.Clear();
                        if (_bossHistPool.Count < 32)
                            _bossHistPool.Push(oldDict);
                    }
                    else
                    {
                        _bossPosHistory.Remove(oldTick);
                    }
                }
            }
            _bossPosHistory[curTick] = histSnap;
        }

        private static PointF GetLocalMouseWorldPos()
        {
            var levelSys = GameBridge.LevelSystemInstance;
            if (levelSys == null) return PointF.Empty;
            var field = AccessTools.Field(GameBridge.TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_MouseWorldPos);
            return field != null ? (PointF)field.GetValue(levelSys) : PointF.Empty;
        }

        /// <summary>
        /// Triggers a tactical ping locally and broadcasts it to all session peers.
        /// Pings are purely visual UI signals (not deterministic world mutations) so they travel over
        /// PacketType.TacticalPing immediately without consuming a lockstep command slot.
        /// </summary>
        public static void SendTacticalPing(Point cell, string label = null)
        {
            byte pid = CommandInterceptor.LocalPlayerId;
            string effectiveLabel = string.IsNullOrEmpty(label) ? $"Player {pid}" : label;

            AllyOverlayRenderer.TriggerMinimapAndGroundPing(pid, cell, effectiveLabel);

            if (!IsSessionActive || !IsInSyncedLevel || Transport == null) return;

            Transport.Broadcast(SendChannel.ReliableCommand, PacketType.TacticalPing, w =>
            {
                w.Write(pid);
                w.Write(cell.X);
                w.Write(cell.Y);
                w.Write(effectiveLabel);
            });
        }
    }
}
