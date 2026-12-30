using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using DXVision;
using DXVision.GUI;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Localization;
using TABCoopMod.Networking;
using TABCoopMod.Patches;
using TABCoopMod.Testing;
using TABCoopMod.UI;

namespace TABCoopMod.Sync
{
    public enum CampaignHubOp : byte
    {
        SetSection = 1,
        SyncConfig = 2,
        OpenModal = 3,
        CloseModal = 4,
        CutsceneState = 5,
        LaunchingMission = 6,
        MissionSkipped = 7
    }

    public enum CampaignModalKind : byte
    {
        None = 0,
        MissionBriefing = 1,
        Difficulty = 2,
        HeroChoose = 3,
        News = 4,
        CampaignScore = 5
    }

    /// <summary>
    /// Host-authoritative synchronization & Client read-only mirroring controller for
    /// They Are Billions' Campaign out-of-match Hub (World Map, Research Tree, Hero Perks).
    ///
    /// Keeps the Co-op session alive seamlessly across:
    ///   MainMenu CoopLobby <-> Campaign World Map <-> Mission Level (Colony/Tactic/Swarm) <-> Campaign World Map <-> MainMenu CoopLobby.
    /// </summary>
    public static class CampaignHubSyncManager
    {
        private const double CameraBroadcastIntervalMs = 65.0; // ~15 Hz when actively panning/zooming
        private const double CameraKeepaliveIntervalMs = 600.0;

        private static string _activeClientTempHubSavPath;
        private static string _pendingTestHubTempSavPath;

        private static readonly object _syncLock = new object();

        public static bool IsInCampaignHub => GameBridge.IsInCampaignHub;
        public static bool IsMirroringHostAction { get; private set; }
        public static bool IsMirroringHostModal { get; private set; }
        public static bool ClientAwaitingHostReturnFromMission { get; private set; }
        public static bool HostInCutscene { get; private set; }
        public static string HostCutsceneLabel { get; private set; } = string.Empty;
        public static bool HostSwarmStartWaveDispatchPending { get; set; }

        // Host pending state
        private static bool _hostSnapshotBroadcastPending;
        private static double _hostSnapshotExportAfterTicks = -1.0;
        private static bool _hostConfigDirty;
        private static CampaignModalKind _hostActiveModalKind = CampaignModalKind.None;
        private static string _hostActiveModalArg = string.Empty;
        private static int _hostActiveModalListIdx = -1;
        private static bool _hostModalWasOpenLastTick;
        private static bool _hasPendingHostLaunchNotice;
        private static string _pendingHostLaunchMissionId = string.Empty;
        private static string _pendingHostLaunchMissionName = string.Empty;

        private static byte _lastSentSection = 255;
        private static float _lastSentMapX = -1f;
        private static float _lastSentMapY = -1f;
        private static float _lastSentMapZoom = -1f;
        private static float _lastSentTechX = -1f;
        private static float _lastSentTechY = -1f;
        private static int _lastSentModalListIdx = -1;
        private static double _lastCameraSendTicks = -10000.0;

        // Client queued state (delivered on network handler, applied on main frame in Tick)
        private static bool _pendingClientHubLoad;
        private static string _pendingClientHubPath;
        private static GameBridge.CampaignConfigState _pendingClientConfig;
        private static int _pendingClientSection = -1;
        private static bool _hasPendingClientCamera;
        private static byte _pendingCamSection;
        private static float _pendingCamMapX;
        private static float _pendingCamMapY;
        private static float _pendingCamMapZoom = 2f;
        private static float _pendingCamTechX;
        private static float _pendingCamTechY;
        private static int _pendingCamModalListIdx = -1;
        private static bool _hasPendingClientModalOp;
        private static bool _pendingClientModalOpen;
        private static CampaignModalKind _pendingClientModalKind;
        private static string _pendingClientModalArg = string.Empty;
        private static int _pendingClientModalListIdx = -1;
        private static CampaignModalKind _clientMirroredModalKind = CampaignModalKind.None;
        private static readonly Queue<string> _pendingClientSkippedMissions = new Queue<string>();

        // Post-load deferred config/view for Client immediately after LoadSaveFileAndEnter completes
        private static GameBridge.CampaignConfigState _postLoadConfig;
        private static int _postLoadSection = -1;
        private static bool _hasPostLoadCamera;
        private static float _postLoadMapX;
        private static float _postLoadMapY;
        private static float _postLoadMapZoom = 2f;
        private static float _postLoadTechX;
        private static float _postLoadTechY;
        private static CampaignModalKind _postLoadModalKind = CampaignModalKind.None;
        private static string _postLoadModalArg = string.Empty;
        private static int _postLoadModalListIdx = -1;

        // Subtle status pill UI & optional client ESC confirm dialog
        private static DXObject _statusPillBg;
        private static DXTextObject _statusPillText;
        private static string _lastStatusText = string.Empty;
        private static Color _lastStatusBorder = Color.Transparent;
        private static DXObject _clientEscDialogBg;
        private static DXTextObject _clientEscDialogTitle;
        private static DXButton _clientEscResumeBtn;
        private static DXButton _clientEscLeaveBtn;

        public static void Reset()
        {
            string oldClientTemp;
            string oldTestTemp;
            lock (_syncLock)
            {
                IsMirroringHostAction = false;
                IsMirroringHostModal = false;
                ClientAwaitingHostReturnFromMission = false;
                HostInCutscene = false;
                HostCutsceneLabel = string.Empty;
                HostSwarmStartWaveDispatchPending = false;
                _hostSnapshotBroadcastPending = false;
                _hostSnapshotExportAfterTicks = -1.0;
                _hostConfigDirty = false;
                _hostActiveModalKind = CampaignModalKind.None;
                _hostActiveModalArg = string.Empty;
                _hostActiveModalListIdx = -1;
                _hostModalWasOpenLastTick = false;
                _hasPendingHostLaunchNotice = false;
                _pendingHostLaunchMissionId = string.Empty;
                _pendingHostLaunchMissionName = string.Empty;

                _lastSentSection = 255;
                _lastSentMapX = -1f;
                _lastSentMapY = -1f;
                _lastSentMapZoom = -1f;
                _lastSentTechX = -1f;
                _lastSentTechY = -1f;
                _lastSentModalListIdx = -1;
                _lastCameraSendTicks = -10000.0;

                _pendingClientHubLoad = false;
                _pendingClientHubPath = null;
                oldClientTemp = _activeClientTempHubSavPath;
                _activeClientTempHubSavPath = null;
                oldTestTemp = _pendingTestHubTempSavPath;
                _pendingTestHubTempSavPath = null;
                _pendingClientConfig = null;
                _pendingClientSection = -1;
                _hasPendingClientCamera = false;
                _hasPendingClientModalOp = false;
                _clientMirroredModalKind = CampaignModalKind.None;
                _pendingClientSkippedMissions.Clear();

                _postLoadConfig = null;
                _postLoadSection = -1;
                _hasPostLoadCamera = false;
                _postLoadModalKind = CampaignModalKind.None;
                _postLoadModalArg = string.Empty;
                _postLoadModalListIdx = -1;
            }
            ClearOverlayUi();
            GameBridge.ReleaseAndDeleteTempSnapshot(oldClientTemp);
            GameBridge.ReleaseAndDeleteTempSnapshot(oldTestTemp);
        }

        internal static void TrackPendingTestHubTempPath(string savPath)
        {
            string prev = null;
            lock (_syncLock)
            {
                prev = _pendingTestHubTempSavPath;
                _pendingTestHubTempSavPath = savPath;
            }
            if (!string.IsNullOrEmpty(prev) && !string.Equals(prev, savPath, StringComparison.OrdinalIgnoreCase))
                GameBridge.ReleaseAndDeleteTempSnapshot(prev);
        }

        private static void CleanupTrackedTestHubTempPath()
        {
            string path = null;
            lock (_syncLock)
            {
                path = _pendingTestHubTempSavPath;
                _pendingTestHubTempSavPath = null;
            }
            if (!string.IsNullOrEmpty(path))
                GameBridge.ReleaseAndDeleteTempSnapshot(path);
        }

        private static void CleanupTrackedClientHubTempPath(string expectedPath = null)
        {
            string path = null;
            lock (_syncLock)
            {
                if (!string.IsNullOrEmpty(expectedPath)
                    && !string.Equals(_activeClientTempHubSavPath, expectedPath, StringComparison.OrdinalIgnoreCase))
                {
                    path = expectedPath;
                }
                else
                {
                    path = _activeClientTempHubSavPath;
                    _activeClientTempHubSavPath = null;
                }
            }
            if (!string.IsNullOrEmpty(path))
                GameBridge.ReleaseAndDeleteTempSnapshot(path);
        }

        public static void ClearTransientLevelFlagsOnCampaignEnter()
        {
            lock (_syncLock)
            {
                HostInCutscene = false;
                HostCutsceneLabel = string.Empty;
                ClientAwaitingHostReturnFromMission = false;
                HostSwarmStartWaveDispatchPending = false;
            }
        }

        public static void OnHostCutsceneStarted(string label)
        {
            if (!CoopSessionManager.IsSessionActive || CoopSessionManager.Transport == null || !CoopSessionManager.Transport.IsHost)
                return;

            lock (_syncLock)
            {
                HostInCutscene = true;
                HostCutsceneLabel = label ?? Loc.Wire("camp.cutscene_default");
            }
            CoopSessionManager.SetHostRoomPhase(LobbyRoomPhase.HostSelectingMenu, HostCutsceneLabel);
            BroadcastAction(CampaignHubOp.CutsceneState, w =>
            {
                w.Write(true);
                w.Write(HostCutsceneLabel);
            });
        }

        public static void OnHostCampaignHubLoaded()
        {
            ClearTransientLevelFlagsOnCampaignEnter();
            LockstepClock.LoadingLevel = false;
            LockstepClock.SetSessionPause(false);
            CleanupTrackedTestHubTempPath();

            if (!CoopSessionManager.IsSessionActive || CoopSessionManager.Transport == null || !CoopSessionManager.Transport.IsHost)
                return;

            CoopLobbyWindow.NotifyHostEnteredCampaignHub();
            CoopSessionManager.OnEnteredCampaignHubOnHost();

            lock (_syncLock)
            {
                _hostActiveModalKind = CampaignModalKind.None;
                _hostActiveModalArg = string.Empty;
                _hostActiveModalListIdx = -1;
                _hostModalWasOpenLastTick = GameBridge.IsAnyModalOpen();
                _hostSnapshotBroadcastPending = true;
                _hostSnapshotExportAfterTicks = DXHelper_Environment.Ticks + 80.0;
            }
            ModLogger.Info("[CampaignHubSync] Host entered Campaign World Map -> scheduled CampaignHubSnapshot broadcast.");
        }

        public static void OnClientCampaignHubLoaded()
        {
            LockstepClock.LoadingLevel = false;
            LockstepClock.SetSessionPause(false);
            CleanupTrackedClientHubTempPath();
            CleanupTrackedTestHubTempPath();

            if (!CoopSessionManager.IsSessionActive || CoopSessionManager.Transport == null || CoopSessionManager.Transport.IsHost)
                return;

            CoopLobbyWindow.ForceHideWithoutStopping();
            GameBridge.DisableCampaignHubInteractiveInputsForClient();
            GameBridge.ClearWaitCursor();

            GameBridge.CampaignConfigState cfg;
            int sec;
            bool hasCam;
            float mx, my, mz, tx, ty;
            CampaignModalKind mKind;
            string mArg;
            int mIdx;
            lock (_syncLock)
            {
                ClientAwaitingHostReturnFromMission = false;
                HostInCutscene = false;
                cfg = _postLoadConfig;
                _postLoadConfig = null;
                sec = _postLoadSection;
                _postLoadSection = -1;
                hasCam = _hasPostLoadCamera;
                _hasPostLoadCamera = false;
                mx = _postLoadMapX;
                my = _postLoadMapY;
                mz = _postLoadMapZoom;
                tx = _postLoadTechX;
                ty = _postLoadTechY;
                mKind = _postLoadModalKind;
                mArg = _postLoadModalArg;
                mIdx = _postLoadModalListIdx;
                _postLoadModalKind = CampaignModalKind.None;
                _postLoadModalArg = string.Empty;
                _postLoadModalListIdx = -1;
            }

            if (cfg != null)
                GameBridge.ApplyCampaignConfig(cfg);
            if (sec >= 0)
            {
                IsMirroringHostAction = true;
                try { GameBridge.SetCampaignHubSection(sec); }
                finally { IsMirroringHostAction = false; }
            }
            if (hasCam)
                GameBridge.ApplyCampaignHubCamera(mx, my, mz, tx, ty);
            if (mKind != CampaignModalKind.None)
                ApplyMirroredModal(true, mKind, mArg, mIdx);

            ModLogger.Info($"[CampaignHubSync] Client loaded into read-only Campaign World Map (section={sec}, modal={mKind}).");
        }

        internal static bool ShouldDeferHostLaunchNoticeToMainThread(int mainThreadId, int currentThreadId)
        {
            return mainThreadId != 0 && currentThreadId != mainThreadId;
        }

        internal static bool HasPendingHostLaunchNoticeForTest
        {
            get
            {
                lock (_syncLock) return _hasPendingHostLaunchNotice;
            }
        }

        public static void OnHostLaunchingCampaignMission(string missionId, string missionName)
        {
            if (!CoopSessionManager.IsSessionActive || CoopSessionManager.Transport == null || !CoopSessionManager.Transport.IsHost)
                return;

            // ZXSystemGameLevel.InitLevel runs on a background ThreadPool loader thread.
            // Never mutate DXScene (ClearOverlayUi) or touch main-thread-owned SteamP2PTransport
            // dictionaries off the main thread; marshal cleanly onto TickHost().
            if (ShouldDeferHostLaunchNoticeToMainThread(LockstepClock.MainThreadId, Thread.CurrentThread.ManagedThreadId))
            {
                lock (_syncLock)
                {
                    _hostActiveModalKind = CampaignModalKind.None;
                    _hostActiveModalArg = string.Empty;
                    _hostSnapshotBroadcastPending = false;
                    _hasPendingHostLaunchNotice = true;
                    _pendingHostLaunchMissionId = missionId ?? string.Empty;
                    _pendingHostLaunchMissionName = missionName ?? string.Empty;
                }
                return;
            }

            ExecuteHostLaunchingCampaignMissionOnMainThread(missionId, missionName);
        }

        private static void ExecuteHostLaunchingCampaignMissionOnMainThread(string missionId, string missionName)
        {
            if (!CoopSessionManager.IsSessionActive || CoopSessionManager.Transport == null || !CoopSessionManager.Transport.IsHost)
                return;

            lock (_syncLock)
            {
                _hostActiveModalKind = CampaignModalKind.None;
                _hostActiveModalArg = string.Empty;
                _hostSnapshotBroadcastPending = false;
            }
            ClearOverlayUi();
            string label = string.IsNullOrEmpty(missionName)
                ? Loc.Wire("camp.launch_generic")
                : Loc.WireF("camp.launch_named", missionName);
            CoopSessionManager.SetHostRoomPhase(LobbyRoomPhase.HostLoadingLevel, label);
            BroadcastAction(CampaignHubOp.LaunchingMission, w =>
            {
                w.Write(missionId ?? string.Empty);
                w.Write(missionName ?? string.Empty);
            });
            ModLogger.Info($"[CampaignHubSync] Host launching Campaign mission '{missionId}' ({missionName}).");
        }

        public static void OnHostSectionChanged(int sectionValue)
        {
            if (!CoopSessionManager.IsSessionActive || CoopSessionManager.Transport == null || !CoopSessionManager.Transport.IsHost)
                return;

            byte secByte = sectionValue >= 0 ? (byte)Math.Min(255, sectionValue) : (byte)0;
            _lastSentSection = secByte;
            BroadcastAction(CampaignHubOp.SetSection, w => w.Write(secByte));
        }

        public static void ScheduleSnapshotBroadcast(double delayMs = 80.0)
        {
            if (!CoopSessionManager.IsSessionActive || CoopSessionManager.Transport == null || !CoopSessionManager.Transport.IsHost)
                return;
            lock (_syncLock)
            {
                _hostSnapshotBroadcastPending = true;
                _hostSnapshotExportAfterTicks = DXHelper_Environment.Ticks + Math.Max(0.0, delayMs);
            }
        }

        public static void NotifyHostMissionSkipped(string missionId)
        {
            if (string.IsNullOrEmpty(missionId)) return;
            if (!CoopSessionManager.IsSessionActive || CoopSessionManager.Transport == null || !CoopSessionManager.Transport.IsHost)
                return;

            // If initial hub snapshot hasn't been exported yet, it will already carry this skip state.
            lock (_syncLock)
            {
                if (_hostSnapshotBroadcastPending)
                    return;
            }

            BroadcastAction(CampaignHubOp.MissionSkipped, w => w.Write(missionId));
            ModLogger.Info($"[CampaignHubSync] Broadcast MissionSkipped('{missionId}') to Client.");
        }

        public static void MarkHostConfigDirty()
        {
            if (!CoopSessionManager.IsSessionActive || CoopSessionManager.Transport == null || !CoopSessionManager.Transport.IsHost)
                return;
            lock (_syncLock)
                _hostConfigDirty = true;
        }

        public static void NotifyHostModalOpened(CampaignModalKind kind, string arg = "")
        {
            if (!CoopSessionManager.IsSessionActive || CoopSessionManager.Transport == null || !CoopSessionManager.Transport.IsHost)
                return;

            int listIdx = GameBridge.GetActiveModalListSelectedIndex();
            lock (_syncLock)
            {
                _hostActiveModalKind = kind;
                _hostActiveModalArg = arg ?? string.Empty;
                _hostActiveModalListIdx = listIdx;
                _hostModalWasOpenLastTick = true;
            }
            BroadcastAction(CampaignHubOp.OpenModal, w =>
            {
                w.Write((byte)kind);
                w.Write(arg ?? string.Empty);
                w.Write(listIdx);
            });
        }

        public static void OnClientEarlyMissionEndExitRequested()
        {
            if (!CoopSessionManager.IsSessionActive || CoopSessionManager.Transport == null || CoopSessionManager.Transport.IsHost)
                return;

            lock (_syncLock)
                ClientAwaitingHostReturnFromMission = true;

            GameBridge.CloseAllModalsSafe();
            ModLogger.Info("[CampaignHubSync] Client dismissed mission end window early -> waiting for Host to return to Campaign Hub.");
        }

        public static void ToggleClientEscDialog()
        {
            if (_clientEscDialogBg != null)
            {
                CloseClientEscDialog();
                return;
            }
            CreateClientEscDialog();
        }

        public static void CloseClientEscDialog()
        {
            try
            {
                _clientEscResumeBtn?.RemoveFromScene();
                _clientEscLeaveBtn?.RemoveFromScene();
                _clientEscDialogTitle?.RemoveFromScene();
                _clientEscDialogBg?.RemoveFromScene();
            }
            catch { }
            _clientEscResumeBtn = null;
            _clientEscLeaveBtn = null;
            _clientEscDialogTitle = null;
            _clientEscDialogBg = null;
        }

        public static void Tick()
        {
            try
            {
                if (!CoopSessionManager.IsSessionActive || CoopSessionManager.Transport == null)
                {
                    if (_statusPillBg != null || _clientEscDialogBg != null)
                        ClearOverlayUi();
                    return;
                }

                bool isHost = CoopSessionManager.Transport.IsHost;
                if (isHost)
                    TickHost();
                else
                    TickClient();

                UpdateOverlayUi(isHost);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CampaignHubSync] Tick warning: {ex.Message}");
            }
        }

        private static void TickHost()
        {
            bool runPendingLaunch = false;
            string pendingLaunchId = null;
            string pendingLaunchName = null;
            bool exportNow = false;
            bool sendConfigNow = false;
            lock (_syncLock)
            {
                if (_hasPendingHostLaunchNotice)
                {
                    _hasPendingHostLaunchNotice = false;
                    pendingLaunchId = _pendingHostLaunchMissionId;
                    pendingLaunchName = _pendingHostLaunchMissionName;
                    _pendingHostLaunchMissionId = string.Empty;
                    _pendingHostLaunchMissionName = string.Empty;
                    runPendingLaunch = true;
                }
                if (_hostSnapshotBroadcastPending
                    && IsInCampaignHub
                    && !GameBridge.IsGameLoading()
                    && DXHelper_Environment.Ticks >= _hostSnapshotExportAfterTicks)
                {
                    _hostSnapshotBroadcastPending = false;
                    exportNow = true;
                }
                if (_hostConfigDirty && IsInCampaignHub)
                {
                    _hostConfigDirty = false;
                    sendConfigNow = true;
                }
            }

            if (runPendingLaunch)
                ExecuteHostLaunchingCampaignMissionOnMainThread(pendingLaunchId, pendingLaunchName);
            if (exportNow)
                ExportAndBroadcastHostCampaignHubSnapshot();
            if (sendConfigNow)
                BroadcastHostConfig();

            if (!IsInCampaignHub)
                return;

            bool modalOpen = GameBridge.IsAnyModalOpen();
            if (_hostModalWasOpenLastTick && !modalOpen)
            {
                _hostModalWasOpenLastTick = false;
                lock (_syncLock)
                {
                    _hostActiveModalKind = CampaignModalKind.None;
                    _hostActiveModalArg = string.Empty;
                    _hostActiveModalListIdx = -1;
                }
                BroadcastAction(CampaignHubOp.CloseModal, _ => { });
                BroadcastHostConfig();
            }
            else if (modalOpen)
            {
                _hostModalWasOpenLastTick = true;
            }

            // Broadcast camera / zoom / tech scroll / modal list selection at ~15 Hz when changed.
            double now = DXHelper_Environment.Ticks;
            if (GameBridge.TryGetCampaignHubCamera(out byte sec, out float mx, out float my, out float mz, out float tx, out float ty))
            {
                int listIdx = modalOpen ? GameBridge.GetActiveModalListSelectedIndex() : -1;
                bool changed = sec != _lastSentSection
                    || Math.Abs(mx - _lastSentMapX) > 0.002f
                    || Math.Abs(my - _lastSentMapY) > 0.002f
                    || Math.Abs(mz - _lastSentMapZoom) > 0.005f
                    || Math.Abs(tx - _lastSentTechX) > 0.002f
                    || Math.Abs(ty - _lastSentTechY) > 0.002f
                    || listIdx != _lastSentModalListIdx;

                double elapsed = now - _lastCameraSendTicks;
                if ((changed && elapsed >= CameraBroadcastIntervalMs) || elapsed >= CameraKeepaliveIntervalMs || elapsed < 0)
                {
                    _lastSentSection = sec;
                    _lastSentMapX = mx;
                    _lastSentMapY = my;
                    _lastSentMapZoom = mz;
                    _lastSentTechX = tx;
                    _lastSentTechY = ty;
                    _lastSentModalListIdx = listIdx;
                    _lastCameraSendTicks = now;

                    CoopSessionManager.Transport.Broadcast(SendChannel.UnreliableSequenced, PacketType.CampaignHubCamera, w =>
                    {
                        w.Write(sec);
                        w.Write(mx);
                        w.Write(my);
                        w.Write(mz);
                        w.Write(tx);
                        w.Write(ty);
                        w.Write(listIdx);
                    });
                }
            }
        }

        private static void TickClient()
        {
            string loadPath = null;
            GameBridge.CampaignConfigState pendingCfg = null;
            int pendingSec = -1;
            bool applyCam = false;
            byte camSec = 0;
            float camMx = 0.5f, camMy = 0.5f, camMz = 2f, camTx = 0f, camTy = 0f;
            int camListIdx = -1;
            bool hasModalOp = false;
            bool modalOpen = false;
            CampaignModalKind modalKind = CampaignModalKind.None;
            string modalArg = string.Empty;
            int modalListIdx = -1;

            lock (_syncLock)
            {
                if (_pendingClientHubLoad && !string.IsNullOrEmpty(_pendingClientHubPath))
                {
                    _pendingClientHubLoad = false;
                    loadPath = _pendingClientHubPath;
                    _pendingClientHubPath = null;
                }
                else
                {
                    if (_pendingClientConfig != null)
                    {
                        pendingCfg = _pendingClientConfig;
                        _pendingClientConfig = null;
                    }
                    if (_pendingClientSection >= 0)
                    {
                        pendingSec = _pendingClientSection;
                        _pendingClientSection = -1;
                    }
                    if (_hasPendingClientCamera)
                    {
                        applyCam = true;
                        _hasPendingClientCamera = false;
                        camSec = _pendingCamSection;
                        camMx = _pendingCamMapX;
                        camMy = _pendingCamMapY;
                        camMz = _pendingCamMapZoom;
                        camTx = _pendingCamTechX;
                        camTy = _pendingCamTechY;
                        camListIdx = _pendingCamModalListIdx;
                    }
                    if (_hasPendingClientModalOp)
                    {
                        hasModalOp = true;
                        _hasPendingClientModalOp = false;
                        modalOpen = _pendingClientModalOpen;
                        modalKind = _pendingClientModalKind;
                        modalArg = _pendingClientModalArg;
                        modalListIdx = _pendingClientModalListIdx;
                    }
                }
            }

            if (loadPath != null)
            {
                ExecuteClientCampaignHubLoad(loadPath);
                return;
            }

            if (!IsInCampaignHub)
                return;

            if (pendingCfg != null)
                GameBridge.ApplyCampaignConfig(pendingCfg);

            List<string> skippedMissions = null;
            lock (_syncLock)
            {
                if (_pendingClientSkippedMissions.Count > 0)
                {
                    skippedMissions = new List<string>(_pendingClientSkippedMissions.Count);
                    while (_pendingClientSkippedMissions.Count > 0)
                        skippedMissions.Add(_pendingClientSkippedMissions.Dequeue());
                }
            }
            if (skippedMissions != null)
            {
                IsMirroringHostAction = true;
                try
                {
                    for (int i = 0; i < skippedMissions.Count; i++)
                        GameBridge.ApplyRemoteSkipCampaignMission(skippedMissions[i]);
                }
                finally { IsMirroringHostAction = false; }
            }

            if (pendingSec >= 0 && pendingSec != GameBridge.GetCampaignHubSection())
            {
                IsMirroringHostAction = true;
                try { GameBridge.SetCampaignHubSection(pendingSec); }
                finally { IsMirroringHostAction = false; }
            }

            if (applyCam)
            {
                if (camSec != GameBridge.GetCampaignHubSection())
                {
                    IsMirroringHostAction = true;
                    try { GameBridge.SetCampaignHubSection(camSec); }
                    finally { IsMirroringHostAction = false; }
                }
                GameBridge.ApplyCampaignHubCamera(camMx, camMy, camMz, camTx, camTy);
                if (camListIdx >= 0 && _clientMirroredModalKind != CampaignModalKind.None)
                    GameBridge.SetActiveModalListSelectedIndex(camListIdx);
            }

            if (hasModalOp)
                ApplyMirroredModal(modalOpen, modalKind, modalArg, modalListIdx);
        }

        private static void ApplyMirroredModal(bool open, CampaignModalKind kind, string arg, int listIdx)
        {
            if (!open || kind == CampaignModalKind.None)
            {
                _clientMirroredModalKind = CampaignModalKind.None;
                GameBridge.CloseAllModalsSafe();
                return;
            }

            _clientMirroredModalKind = kind;
            IsMirroringHostAction = true;
            IsMirroringHostModal = true;
            try
            {
                bool opened = false;
                switch (kind)
                {
                    case CampaignModalKind.MissionBriefing:
                        opened = GameBridge.OpenMirroredMissionBriefingWindow(arg) != null;
                        break;
                    case CampaignModalKind.Difficulty:
                        opened = GameBridge.OpenMirroredDifficultyModal();
                        break;
                    case CampaignModalKind.HeroChoose:
                        opened = GameBridge.OpenMirroredHeroChooseModal();
                        break;
                    case CampaignModalKind.News:
                        opened = GameBridge.OpenMirroredNewsModal();
                        break;
                    case CampaignModalKind.CampaignScore:
                        opened = GameBridge.OpenMirroredCampaignScoreModal();
                        break;
                }
                if (opened && listIdx >= 0)
                    GameBridge.SetActiveModalListSelectedIndex(listIdx);
            }
            finally
            {
                IsMirroringHostModal = false;
                IsMirroringHostAction = false;
            }
        }

        private static void ExecuteClientCampaignHubLoad(string savPath)
        {
            try
            {
                if (!File.Exists(savPath) || !GameBridge.IsSaveLoadable(savPath))
                {
                    ModLogger.Warn($"[CampaignHubSync] Client Campaign Hub file missing or unloadable: {savPath}");
                    CleanupTrackedClientHubTempPath(savPath);
                    return;
                }

                ClearOverlayUi();
                CoopLobbyWindow.ForceHideWithoutStopping();
                CoopSessionManager.OnClientPrepareForCampaignHubLoad();
                GameBridge.PrepareForProgrammaticLoad();
                ModLogger.Info($"[CampaignHubSync] Client loading Host Campaign Hub snapshot from {savPath}...");
                GameBridge.LoadSaveFileAndEnter(savPath);
                CoopSessionManager.NotifyExternalLoadStarted();
            }
            catch (Exception ex)
            {
                ModLogger.Error("[CampaignHubSync] ExecuteClientCampaignHubLoad failed", ex);
                CleanupTrackedClientHubTempPath(savPath);
            }
        }

        private static void ExportAndBroadcastHostCampaignHubSnapshot()
        {
            if (!CoopSessionManager.IsSessionActive || CoopSessionManager.Transport == null || !CoopSessionManager.Transport.IsHost)
                return;

            string savPath = GameBridge.CreateUniqueTempSnapshotSavPath("hub");
            string savStem = Path.GetFileNameWithoutExtension(savPath);
            try
            {
                string chkPath = Path.ChangeExtension(savPath, ".zxcheck");

                GameBridge.WriteSaveFile(savPath);
                byte[] savBytes = File.ReadAllBytes(savPath);
                string chkText = File.Exists(chkPath) ? File.ReadAllText(chkPath) : string.Empty;

                if (!GameBridge.TryCaptureCampaignConfig(out var cfg))
                    cfg = new GameBridge.CampaignConfigState();

                GameBridge.TryGetCampaignHubCamera(out byte sec, out float mx, out float my, out float mz, out float tx, out float ty);

                CampaignModalKind mKind;
                string mArg;
                int mIdx;
                lock (_syncLock)
                {
                    mKind = _hostActiveModalKind;
                    mArg = _hostActiveModalArg;
                    mIdx = _hostActiveModalListIdx;
                }

                // Host no longer needs disk files once bytes are in memory; delete immediately BEFORE sending
                // so same-PC loopback Clients never contend and disk stays clean.
                GameBridge.TryDeleteSnapshotPair(savPath);

                CoopSessionManager.Transport.Broadcast(SendChannel.ReliableOrdered, PacketType.CampaignHubSnapshot, w =>
                {
                    w.Write(savBytes.Length);
                    w.Write(savBytes);
                    w.Write(chkText);
                    WriteCampaignConfig(w, cfg);
                    w.Write(sec);
                    w.Write(mx);
                    w.Write(my);
                    w.Write(mz);
                    w.Write(tx);
                    w.Write(ty);
                    w.Write((byte)mKind);
                    w.Write(mArg ?? string.Empty);
                    w.Write(mIdx);
                    w.Write(savStem ?? string.Empty);
                });

                _lastSentSection = sec;
                _lastSentMapX = mx;
                _lastSentMapY = my;
                _lastSentMapZoom = mz;
                _lastSentTechX = tx;
                _lastSentTechY = ty;

                ModLogger.Info($"[CampaignHubSync] Broadcast CampaignHubSnapshot ({savBytes.Length:N0} bytes, stem={savStem}, sec={sec}, techUnlocked={cfg.IDResearchUnlocked.Count}).");
            }
            catch (Exception ex)
            {
                ModLogger.Error("[CampaignHubSync] ExportAndBroadcastHostCampaignHubSnapshot failed", ex);
            }
            finally
            {
                GameBridge.TryDeleteSnapshotPair(savPath);
            }
        }

        private static void BroadcastHostConfig()
        {
            if (!CoopSessionManager.IsSessionActive || CoopSessionManager.Transport == null || !CoopSessionManager.Transport.IsHost)
                return;
            if (!GameBridge.TryCaptureCampaignConfig(out var cfg))
                return;

            BroadcastAction(CampaignHubOp.SyncConfig, w => WriteCampaignConfig(w, cfg));
        }

        private static void BroadcastAction(CampaignHubOp op, Action<BinaryWriter> writePayload)
        {
            if (!CoopSessionManager.IsSessionActive || CoopSessionManager.Transport == null || !CoopSessionManager.Transport.IsHost)
                return;
            CoopSessionManager.Transport.Broadcast(SendChannel.ReliableCommand, PacketType.CampaignHubAction, w =>
            {
                w.Write((byte)op);
                writePayload?.Invoke(w);
            });
        }

        internal static void HandleCampaignHubSnapshotPacket(byte senderId, BinaryReader r)
        {
            if (CoopSessionManager.Transport != null && CoopSessionManager.Transport.IsHost)
                return;

            int savLen = r.ReadInt32();
            if (savLen <= 0 || savLen > 64 * 1024 * 1024)
            {
                ModLogger.Warn($"[CampaignHubSync] Invalid CampaignHubSnapshot length {savLen}.");
                return;
            }
            byte[] savBytes = r.ReadBytes(savLen);
            string chkText = r.ReadString();
            var cfg = ReadCampaignConfig(r);
            byte sec = r.ReadByte();
            float mx = r.ReadSingle();
            float my = r.ReadSingle();
            float mz = r.ReadSingle();
            float tx = r.ReadSingle();
            float ty = r.ReadSingle();
            var mKind = (CampaignModalKind)r.ReadByte();
            string mArg = r.ReadString();
            int mIdx = r.ReadInt32();
            string savStem = r.BaseStream.Position < r.BaseStream.Length ? r.ReadString() : string.Empty;

            string savPath = GameBridge.GetSnapshotSavPathInSaves(savStem);
            string chkPath = Path.ChangeExtension(savPath, ".zxcheck");
            GameBridge.AcquireTempSnapshotUseMarker(savPath);

            WriteSnapshotFileSafe(savPath, savBytes);
            WriteSnapshotTextSafe(chkPath, chkText);

            string prevClientPath = null;
            lock (_syncLock)
            {
                prevClientPath = _activeClientTempHubSavPath;
                _activeClientTempHubSavPath = savPath;
                _postLoadConfig = cfg;
                _postLoadSection = sec;
                _hasPostLoadCamera = true;
                _postLoadMapX = mx;
                _postLoadMapY = my;
                _postLoadMapZoom = mz;
                _postLoadTechX = tx;
                _postLoadTechY = ty;
                _postLoadModalKind = mKind;
                _postLoadModalArg = mArg;
                _postLoadModalListIdx = mIdx;

                _pendingClientHubPath = savPath;
                _pendingClientHubLoad = true;
                HostInCutscene = false;
                HostCutsceneLabel = string.Empty;
            }
            if (!string.IsNullOrEmpty(prevClientPath) && !string.Equals(prevClientPath, savPath, StringComparison.OrdinalIgnoreCase))
                GameBridge.ReleaseAndDeleteTempSnapshot(prevClientPath);

            CoopSessionManager.NotifyClientReceivedCampaignHubSnapshot();
            ModLogger.Info($"[CampaignHubSync] Client queued CampaignHubSnapshot load ({savBytes.Length:N0} bytes, sec={sec}).");
        }

        internal static void HandleCampaignHubActionPacket(byte senderId, BinaryReader r)
        {
            if (CoopSessionManager.Transport != null && CoopSessionManager.Transport.IsHost)
                return;

            var op = (CampaignHubOp)r.ReadByte();
            switch (op)
            {
                case CampaignHubOp.SetSection:
                {
                    byte sec = r.ReadByte();
                    lock (_syncLock)
                        _pendingClientSection = sec;
                    break;
                }
                case CampaignHubOp.SyncConfig:
                {
                    var cfg = ReadCampaignConfig(r);
                    lock (_syncLock)
                        _pendingClientConfig = cfg;
                    break;
                }
                case CampaignHubOp.OpenModal:
                {
                    var kind = (CampaignModalKind)r.ReadByte();
                    string arg = r.ReadString();
                    int idx = r.ReadInt32();
                    lock (_syncLock)
                    {
                        _hasPendingClientModalOp = true;
                        _pendingClientModalOpen = true;
                        _pendingClientModalKind = kind;
                        _pendingClientModalArg = arg;
                        _pendingClientModalListIdx = idx;
                    }
                    break;
                }
                case CampaignHubOp.CloseModal:
                {
                    lock (_syncLock)
                    {
                        _hasPendingClientModalOp = true;
                        _pendingClientModalOpen = false;
                        _pendingClientModalKind = CampaignModalKind.None;
                        _pendingClientModalArg = string.Empty;
                        _pendingClientModalListIdx = -1;
                    }
                    break;
                }
                case CampaignHubOp.CutsceneState:
                {
                    bool inCut = r.ReadBoolean();
                    string label = r.ReadString();
                    lock (_syncLock)
                    {
                        HostInCutscene = inCut;
                        HostCutsceneLabel = label ?? string.Empty;
                    }
                    break;
                }
                case CampaignHubOp.LaunchingMission:
                {
                    string missionId = r.ReadString();
                    string missionName = r.ReadString();
                    lock (_syncLock)
                    {
                        ClientAwaitingHostReturnFromMission = false;
                        HostInCutscene = false;
                        _hasPendingClientModalOp = true;
                        _pendingClientModalOpen = false;
                    }
                    ModLogger.Info($"[CampaignHubSync] Host is launching mission {missionId} ({missionName}).");
                    break;
                }
                case CampaignHubOp.MissionSkipped:
                {
                    string missionId = r.ReadString();
                    lock (_syncLock)
                    {
                        if (!string.IsNullOrEmpty(missionId))
                            _pendingClientSkippedMissions.Enqueue(missionId);
                    }
                    ModLogger.Info($"[CampaignHubSync] Queued MissionSkipped('{missionId}') from Host.");
                    break;
                }
            }
        }

        internal static void HandleCampaignHubCameraPacket(byte senderId, BinaryReader r)
        {
            if (CoopSessionManager.Transport != null && CoopSessionManager.Transport.IsHost)
                return;

            byte sec = r.ReadByte();
            float mx = r.ReadSingle();
            float my = r.ReadSingle();
            float mz = r.ReadSingle();
            float tx = r.ReadSingle();
            float ty = r.ReadSingle();
            int listIdx = r.BaseStream.Position + 4 <= r.BaseStream.Length ? r.ReadInt32() : -1;

            lock (_syncLock)
            {
                _hasPendingClientCamera = true;
                _pendingCamSection = sec;
                _pendingCamMapX = mx;
                _pendingCamMapY = my;
                _pendingCamMapZoom = mz;
                _pendingCamTechX = tx;
                _pendingCamTechY = ty;
                _pendingCamModalListIdx = listIdx;
            }
        }

        internal static void WriteCampaignConfig(BinaryWriter w, GameBridge.CampaignConfigState cfg)
        {
            w.Write(cfg.CampaignId ?? string.Empty);
            w.Write(cfg.UserName ?? string.Empty);
            w.Write(cfg.DefaultDifficultyType);
            w.Write(cfg.IDHero ?? string.Empty);
            w.Write(cfg.IsHeroChosen);
            w.Write(cfg.EmpirePoints);
            w.Write(cfg.ResearchPoints);
            w.Write(cfg.HeroPerksAvailable);
            w.Write(cfg.IDLastMissionPlayed ?? string.Empty);
            WriteStringList(w, cfg.IDResearchUnlocked);
            WriteStringList(w, cfg.IDResearchsRecentUnlocked);
            WriteStringList(w, cfg.HeroPerksTaken);
            WriteStringList(w, cfg.HeroPerksTakenNow);
            w.Write(cfg.NewsWatched.Count);
            for (int i = 0; i < cfg.NewsWatched.Count; i++)
                w.Write(cfg.NewsWatched[i]);
        }

        internal static GameBridge.CampaignConfigState ReadCampaignConfig(BinaryReader r)
        {
            var cfg = new GameBridge.CampaignConfigState
            {
                CampaignId = r.ReadString(),
                UserName = r.ReadString(),
                DefaultDifficultyType = r.ReadInt32(),
                IDHero = r.ReadString(),
                IsHeroChosen = r.ReadBoolean(),
                EmpirePoints = r.ReadInt32(),
                ResearchPoints = r.ReadInt32(),
                HeroPerksAvailable = r.ReadInt32(),
                IDLastMissionPlayed = r.ReadString()
            };
            ReadStringList(r, cfg.IDResearchUnlocked);
            ReadStringList(r, cfg.IDResearchsRecentUnlocked);
            ReadStringList(r, cfg.HeroPerksTaken);
            ReadStringList(r, cfg.HeroPerksTakenNow);
            int nwCount = r.ReadInt32();
            for (int i = 0; i < nwCount && i < 1024; i++)
                cfg.NewsWatched.Add(r.ReadInt32());
            return cfg;
        }

        private static void WriteStringList(BinaryWriter w, List<string> list)
        {
            w.Write(list != null ? list.Count : 0);
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
                w.Write(list[i] ?? string.Empty);
        }

        private static void ReadStringList(BinaryReader r, List<string> dest)
        {
            int count = r.ReadInt32();
            for (int i = 0; i < count && i < 4096; i++)
                dest.Add(r.ReadString());
        }

        private static void WriteSnapshotFileSafe(string path, byte[] bytes)
        {
            if (bytes == null) return;
            if (File.Exists(path))
            {
                try
                {
                    byte[] existing = File.ReadAllBytes(path);
                    if (existing.Length == bytes.Length)
                    {
                        bool eq = true;
                        for (int i = 0; i < bytes.Length; i++)
                        {
                            if (existing[i] != bytes[i]) { eq = false; break; }
                        }
                        if (eq) return;
                    }
                }
                catch { }
            }
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                fs.Write(bytes, 0, bytes.Length);
        }

        private static void WriteSnapshotTextSafe(string path, string content)
        {
            string val = content ?? string.Empty;
            if (File.Exists(path))
            {
                try
                {
                    if (string.Equals(File.ReadAllText(path), val, StringComparison.Ordinal))
                        return;
                }
                catch { }
            }
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(val);
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                fs.Write(bytes, 0, bytes.Length);
        }

        // ====================================================================
        // Status Banner & Client ESC Menu inside Campaign Hub
        // ====================================================================

        private static void UpdateOverlayUi(bool isHost)
        {
            if (TestHarnessConfig.Enabled && !TestHarnessConfig.ControlEnabled)
                return;

            bool show = false;
            string text = string.Empty;
            Color borderColor = NativeUiToolkit.GoldBorder;

            if (IsInCampaignHub)
            {
                show = true;
                int peerCount = CoopSessionManager.LobbyRoster != null ? CoopSessionManager.LobbyRoster.Count : 1;
                if (isHost)
                {
                    text = Loc.F("camp.hub_host", peerCount);
                    borderColor = Color.FromArgb(170, 90, 210, 120);
                }
                else
                {
                    text = Loc.T("camp.hub_client");
                    borderColor = Color.FromArgb(185, 110, 185, 255);
                }
            }
            else if (!isHost && ClientAwaitingHostReturnFromMission)
            {
                show = true;
                text = Loc.T("camp.awaiting_return");
                borderColor = NativeUiToolkit.GoldBorder;
            }
            else if (!isHost && HostInCutscene && !GameBridge.IsOnMainMenu() && !CoopSessionManager.IsInSyncedLevel)
            {
                show = true;
                text = string.IsNullOrEmpty(HostCutsceneLabel) ? Loc.T("camp.cutscene_default") : Loc.FromWire(HostCutsceneLabel);
                borderColor = NativeUiToolkit.GoldBorder;
            }

            if (!show)
            {
                if (_statusPillBg != null || _clientEscDialogBg != null)
                    ClearOverlayUi();
                return;
            }

            EnsureOverlayUi();
            if (_statusPillText != null && !string.Equals(_lastStatusText, text, StringComparison.Ordinal))
            {
                _lastStatusText = text;
                NativeUiToolkit.SetLabelText(_statusPillText, text);
            }
            if (_statusPillBg != null && _lastStatusBorder != borderColor)
            {
                _lastStatusBorder = borderColor;
                _statusPillBg.ShaderEffect = DXShaderEffect_Border.NewFrame(borderColor, 1);
            }
        }

        private static void EnsureOverlayUi()
        {
            if (DXScene.Current == null || DXScene.Current.RootObject == null) return;
            if (_statusPillBg != null && _statusPillBg.Scene == DXScene.Current) return;

            ClearStatusPillOnly();

            float u = DXScene.ScreenVirtualUnit;
            var view = DXScreenParameters.Current.ViewArea;
            float w = Math.Min(view.Width * 0.56f, 640f * u);
            float h = 24f * u;
            float x = view.X + (view.Width - w) * 0.5f;
            float y = view.Y + 6f * u;

            _statusPillBg = NativeUiToolkit.CreateCrystalBackdrop(
                x, y, w, h, 420000100, areaInPixels: true,
                tint: Color.FromArgb(205, 12, 16, 22),
                borderColor: NativeUiToolkit.GoldBorder, borderPx: 1);
            DXScene.Current.RootObject.AddObject(_statusPillBg);

            _statusPillText = NativeUiToolkit.CreateTransparentLabel(
                x + 8f * u, y + 2f * u, w - 16f * u, h - 4f * u,
                10.5f * u, FontStyle.Bold, Color.Khaki,
                ContentAlignment.MiddleCenter, z: 420000101, areaInPixels: true,
                initialText: _lastStatusText ?? string.Empty);
            DXScene.Current.RootObject.AddObject(_statusPillText);
        }

        private static void CreateClientEscDialog()
        {
            if (DXScene.Current == null || DXScene.Current.RootObject == null) return;
            CloseClientEscDialog();

            float u = DXScene.ScreenVirtualUnit;
            var view = DXScreenParameters.Current.ViewArea;
            float w = 360f * u;
            float h = 150f * u;
            float x = view.X + (view.Width - w) * 0.5f;
            float y = view.Y + (view.Height - h) * 0.5f;

            _clientEscDialogBg = NativeUiToolkit.CreateCrystalBackdrop(
                x, y, w, h, 450000000, areaInPixels: true,
                tint: Color.FromArgb(238, 12, 16, 24),
                borderColor: NativeUiToolkit.GoldBorder, borderPx: 2);
            DXScene.Current.RootObject.AddObject(_clientEscDialogBg);

            _clientEscDialogTitle = NativeUiToolkit.CreateTransparentLabel(
                x + 18f * u, y + 18f * u, w - 36f * u, 50f * u,
                12f * u, FontStyle.Bold, Color.White,
                ContentAlignment.MiddleCenter, z: 450000001, areaInPixels: true,
                initialText: Loc.T("camp.esc_title"));
            DXScene.Current.RootObject.AddObject(_clientEscDialogTitle);

            float btnY = y + h - 46f * u;

            _clientEscResumeBtn = GameBridge.CreateZXButtonSteam(Loc.T("camp.esc_resume"), DXKeys.Escape, 0, true);
            if (_clientEscResumeBtn == null) _clientEscResumeBtn = new DXButton();
            _clientEscResumeBtn.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
            _clientEscResumeBtn.X = x + 22f * u;
            _clientEscResumeBtn.Y = btnY;
            _clientEscResumeBtn.Z = 450000002;
            _clientEscResumeBtn.Activated += _ => CloseClientEscDialog();
            DXScene.Current.RootObject.AddObject(_clientEscResumeBtn);

            _clientEscLeaveBtn = GameBridge.CreateZXButtonSteam(Loc.T("camp.esc_leave"), DXKeys.None, 140, true);
            if (_clientEscLeaveBtn == null) _clientEscLeaveBtn = new DXButton();
            _clientEscLeaveBtn.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
            _clientEscLeaveBtn.X = x + w - _clientEscLeaveBtn.Width - 22f * u;
            _clientEscLeaveBtn.Y = btnY;
            _clientEscLeaveBtn.Z = 450000002;
            _clientEscLeaveBtn.Activated += _ =>
            {
                CloseClientEscDialog();
                ClearOverlayUi();
                CoopSessionManager.StopSession();
                GameBridge.ReturnToMainMenu();
            };
            DXScene.Current.RootObject.AddObject(_clientEscLeaveBtn);
        }

        private static void ClearStatusPillOnly()
        {
            try
            {
                _statusPillText?.RemoveFromScene();
                _statusPillBg?.RemoveFromScene();
            }
            catch { }
            _statusPillText = null;
            _statusPillBg = null;
            _lastStatusText = string.Empty;
            _lastStatusBorder = Color.Transparent;
        }

        public static void ClearOverlayUi()
        {
            ClearStatusPillOnly();
            CloseClientEscDialog();
            UI.CampaignHubMissionSkipOverlay.Reset();
        }
    }
}
