using System;
using System.Drawing;
using DXVision;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Localization;
using TABCoopMod.Patches;
using TABCoopMod.UI;

namespace TABCoopMod.Sync
{
    /// <summary>
    /// Coordinates local pause/resume. Every state change is emitted as a NetCommandType.SetPaused
    /// command through CommandInterceptor.Dispatch, so in a live session it is broadcast and applied
    /// on every peer at the same turn instead of only mutating the local game.
    ///
    /// When CoopSessionManager.ResumeCountdownEnabled is true, resuming is preceded by a 3-second
    /// countdown owned authoritatively by the Host (regardless of whether Host or Client initiated
    /// the resume) and mirrored to all Clients so every peer sees the warning before unpausing on
    /// the same simulation tick.
    /// </summary>
    public static class PauseSyncController
    {
        public static int CountdownSeconds { get; set; } = 3;
        public static bool CountdownActive { get; private set; }
        public static int SecondsRemaining { get; private set; }
        public static byte CountdownInitiatorSlot { get; private set; }

        /// <summary>True while this controller is applying a pause command. Kept for compatibility
        /// with any input-layer producer that must not re-capture its own application.</summary>
        public static bool IsApplying { get; private set; }

        private static bool _isAuthoritativeCountdown;
        private static bool _countdownKeepPausePending;
        private static DateTime _resumeAtUtc;
        private static DateTime _resumeDispatchedAtUtc = DateTime.MinValue;
        private static DateTime _clientResumeRequestedAtUtc = DateTime.MinValue;
        private static DateTime _clientMirrorUpdatedAtUtc = DateTime.MinValue;
        private const double ResumeDispatchGuardMs = 1500.0;
        private const double ClientMirrorStaleTimeoutSec = 10.0;
        private static int _lastShown = -1;
        private static DXObject _countdownBg;
        private static DXObject _countdownOrnament;
        private static DXObject _countdownPlayIcon;
        private static DXTextObject _countdownBanner;

        private static bool InNetworkSession =>
            CoopSessionManager.IsSessionActive && CoopSessionManager.IsInSyncedLevel;

        /// <summary>Local human intent: pause now, or resume (with optional countdown).</summary>
        public static void RequestPause(bool paused)
        {
            if (CoopSessionManager.IsGameplayInputLocked || LockstepClock.LoadingLevel || GameBridge.IsLevelEnded() || GameBridge.IsCampaignSwarmDeploymentMode())
                return;

            if (!paused)
            {
                if (CountdownActive) return; // already counting down (local or mirrored from Host)

                // The resume command was just dispatched and is still travelling through the turn
                // pipeline (IsCurrentlyPaused() stays true until it executes); a repeated key press
                // must not restart a second countdown.
                if (_resumeDispatchedAtUtc != DateTime.MinValue
                    && (DateTime.UtcNow - _resumeDispatchedAtUtc).TotalMilliseconds < ResumeDispatchGuardMs)
                    return;

                // Deterministic single-player replay has no wall-clock peers to wait for.
                if (LockstepClock.IsDeterministicModeActive && !CoopSessionManager.IsSessionActive)
                {
                    Apply(false, CommandInterceptor.LocalPlayerId);
                    return;
                }

                // When the countdown switch is OFF, both Host and Client resume immediately.
                if (!CoopSessionManager.ResumeCountdownEnabled)
                {
                    _resumeDispatchedAtUtc = DateTime.UtcNow;
                    if (InNetworkSession && CoopSessionManager.Transport != null && !CoopSessionManager.Transport.IsHost)
                        GameBridge.ShowTopBanner(Loc.T("pause.resume_req"), Color.Gold, 900);
                    else
                        GameBridge.ShowTopBanner(Loc.T("pause.resumed"), Color.Gold, 900);
                    Apply(false, CommandInterceptor.LocalPlayerId);
                    return;
                }

                // Only the Host runs the authoritative countdown; a Client forwards its resume
                // request so the Host starts the countdown and mirrors it to all peers.
                if (InNetworkSession && CoopSessionManager.Transport != null && !CoopSessionManager.Transport.IsHost)
                {
                    if (_clientResumeRequestedAtUtc != DateTime.MinValue
                        && (DateTime.UtcNow - _clientResumeRequestedAtUtc).TotalMilliseconds < ResumeDispatchGuardMs)
                        return;
                    _clientResumeRequestedAtUtc = DateTime.UtcNow;
                    GameBridge.ShowTopBanner(Loc.T("pause.resume_req"), Color.Gold, 900);
                    CoopSessionManager.SendClientResumeRequest();
                    return;
                }

                StartAuthoritativeCountdown(CommandInterceptor.LocalPlayerId);
                return;
            }
            else
            {
                _resumeDispatchedAtUtc = DateTime.MinValue;
                _clientResumeRequestedAtUtc = DateTime.MinValue;
                if (InNetworkSession && CoopSessionManager.Transport != null)
                {
                    if (CoopSessionManager.Transport.IsHost)
                    {
                        CancelCountdown(broadcastToPeers: true);
                    }
                    else
                    {
                        GameBridge.ShowTopBanner(Loc.T("pause.pause_req"), Color.LightSkyBlue, 900);
                    }
                }
                else
                {
                    CancelCountdown(broadcastToPeers: false);
                }
                Apply(true, CommandInterceptor.LocalPlayerId);
                return;
            }
        }

        internal static void OnHostReceivedClientResumeRequest(byte initiatorSlot)
        {
            if (!InNetworkSession || CoopSessionManager.Transport == null || !CoopSessionManager.Transport.IsHost || GameBridge.IsCampaignSwarmDeploymentMode())
                return;

            bool currentlyPaused = LockstepClock.PausedBySession || (DXGame.Current != null && DXGame.Current.Paused);
            if (!currentlyPaused) return;
            if (CountdownActive) return;

            if (_resumeDispatchedAtUtc != DateTime.MinValue
                && (DateTime.UtcNow - _resumeDispatchedAtUtc).TotalMilliseconds < ResumeDispatchGuardMs)
                return;

            if (!CoopSessionManager.ResumeCountdownEnabled)
            {
                _resumeDispatchedAtUtc = DateTime.UtcNow;
                Apply(false, initiatorSlot);
                return;
            }

            StartAuthoritativeCountdown(initiatorSlot);
        }

        private static void StartAuthoritativeCountdown(byte initiatorSlot)
        {
            if (CountdownActive) return;

            _isAuthoritativeCountdown = true;
            CountdownActive = true;
            CountdownInitiatorSlot = initiatorSlot;
            SecondsRemaining = Math.Max(1, CountdownSeconds);
            _resumeAtUtc = DateTime.UtcNow.AddSeconds(SecondsRemaining);
            _lastShown = -1;
            if (!LockstepClock.PausedBySession)
            {
                _countdownKeepPausePending = true;
                Apply(true, initiatorSlot); // ensure game stays paused during the countdown
            }
            else
            {
                _countdownKeepPausePending = false;
            }
            Show(SecondsRemaining, initiatorSlot);
            if (InNetworkSession && CoopSessionManager.Transport != null && CoopSessionManager.Transport.IsHost)
            {
                CoopSessionManager.BroadcastPauseCountdownState(
                    active: true,
                    secondsRemaining: (byte)Math.Max(1, Math.Min(255, SecondsRemaining)),
                    initiatorSlot: initiatorSlot);
            }
        }

        internal static void ApplySyncedCountdownStateFromHost(bool active, int secondsRemaining, byte initiatorSlot)
        {
            _clientResumeRequestedAtUtc = DateTime.MinValue;
            if (!active)
            {
                CancelCountdown(broadcastToPeers: false);
                return;
            }

            _isAuthoritativeCountdown = false;
            _countdownKeepPausePending = false;
            CountdownActive = true;
            SecondsRemaining = Math.Max(1, secondsRemaining);
            CountdownInitiatorSlot = initiatorSlot;
            _clientMirrorUpdatedAtUtc = DateTime.UtcNow;
            if (SecondsRemaining != _lastShown)
                Show(SecondsRemaining, initiatorSlot);
        }

        internal static void HandleSetPausedExecuted(bool targetPausedState)
        {
            if (!targetPausedState)
            {
                _resumeDispatchedAtUtc = DateTime.UtcNow;
                _clientResumeRequestedAtUtc = DateTime.MinValue;
                if (CountdownActive)
                    CancelCountdown(broadcastToPeers: false);
                return;
            }

            if (_isAuthoritativeCountdown && _countdownKeepPausePending)
            {
                _countdownKeepPausePending = false;
                return;
            }

            // A genuine pause command puts every peer back into paused state, so clear stale
            // resume debounce timestamps on remote peers as well as the requester.
            _resumeDispatchedAtUtc = DateTime.MinValue;
            _clientResumeRequestedAtUtc = DateTime.MinValue;

            if (!CountdownActive) return;

            if (_isAuthoritativeCountdown)
                CancelCountdown(broadcastToPeers: true);
            else if (LockstepClock.PausedBySession)
                CancelCountdown(broadcastToPeers: false);
        }

        /// <summary>Called every render frame.</summary>
        public static void Tick()
        {
            if (!CountdownActive) return;

            if (!_isAuthoritativeCountdown)
            {
                if (_clientMirrorUpdatedAtUtc != DateTime.MinValue
                    && (DateTime.UtcNow - _clientMirrorUpdatedAtUtc).TotalSeconds > ClientMirrorStaleTimeoutSec)
                {
                    CancelCountdown(broadcastToPeers: false);
                }
                return;
            }

            double remain = (_resumeAtUtc - DateTime.UtcNow).TotalSeconds;
            if (remain <= 0.0)
            {
                byte initiator = CountdownInitiatorSlot > 0 ? CountdownInitiatorSlot : CommandInterceptor.LocalPlayerId;
                CountdownActive = false;
                _isAuthoritativeCountdown = false;
                _countdownKeepPausePending = false;
                SecondsRemaining = 0;
                CountdownInitiatorSlot = 0;
                _lastShown = -1;
                HideCountdownBanner();
                _resumeDispatchedAtUtc = DateTime.UtcNow;
                if (InNetworkSession && CoopSessionManager.Transport != null && CoopSessionManager.Transport.IsHost)
                    CoopSessionManager.BroadcastPauseCountdownState(active: false, secondsRemaining: 0, initiatorSlot: initiator);
                Apply(false, initiator);
                GameBridge.ShowTopBanner(Loc.T("pause.resumed"), Color.Gold, 900);
                return;
            }

            int n = (int)Math.Ceiling(remain);
            SecondsRemaining = n;
            if (n != _lastShown)
            {
                Show(n, CountdownInitiatorSlot);
                if (InNetworkSession && CoopSessionManager.Transport != null && CoopSessionManager.Transport.IsHost)
                {
                    CoopSessionManager.BroadcastPauseCountdownState(
                        active: true,
                        secondsRemaining: (byte)Math.Max(1, Math.Min(255, n)),
                        initiatorSlot: CountdownInitiatorSlot);
                }
            }
        }

        public static void CancelCountdown(bool broadcastToPeers = false)
        {
            bool wasActive = CountdownActive;
            bool wasAuth = _isAuthoritativeCountdown;
            byte prevInitiator = CountdownInitiatorSlot;
            CountdownActive = false;
            _isAuthoritativeCountdown = false;
            _countdownKeepPausePending = false;
            SecondsRemaining = 0;
            CountdownInitiatorSlot = 0;
            _clientResumeRequestedAtUtc = DateTime.MinValue;
            _clientMirrorUpdatedAtUtc = DateTime.MinValue;
            _lastShown = -1;
            HideCountdownBanner();
            if (broadcastToPeers && wasActive && wasAuth
                && InNetworkSession && CoopSessionManager.Transport != null && CoopSessionManager.Transport.IsHost)
            {
                CoopSessionManager.BroadcastPauseCountdownState(active: false, secondsRemaining: 0, initiatorSlot: prevInitiator);
            }
        }

        private static void Show(int n, byte initiatorSlot)
        {
            _lastShown = n;
            string text = (InNetworkSession && initiatorSlot >= 1)
                ? Loc.F("pause.countdown_peer", initiatorSlot, n)
                : Loc.F("pause.countdown_solo", n);
            LockstepClock.EnterVisualVfxContext();
            try
            {
                var grid = DXIsometricGridObject.Current;
                if (grid != null)
                {
                    float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
                    float sw = DXScene.ScreenArea.Width > 0 ? DXScene.ScreenArea.Width : 1920f;
                    float w = 390f * u;
                    float h = 62f * u;
                    float x = (sw - w) * 0.5f;
                    float y = 78f * u;

                    if (_countdownBanner == null || !object.ReferenceEquals(_countdownBanner.Parent, grid))
                    {
                        HideCountdownBanner();

                        _countdownBg = NativeUiToolkit.CreateCrystalBackdrop(
                            x, y, w, h, 2147483600, areaInPixels: true,
                            tint: NativeUiToolkit.CrystalPanelTint,
                            borderColor: NativeUiToolkit.GoldBorder,
                            borderPx: 2);
                        grid.AddObject(_countdownBg);

                        _countdownOrnament = NativeUiToolkit.CreateSprite(
                            x + (w - 190f * u) * 0.5f, y + 4f * u, 190f * u, 13f * u,
                            "Interface", "OrnamentVictorianA", 2147483601, areaInPixels: true,
                            colorHue: NativeUiToolkit.GoldText);
                        grid.AddObject(_countdownOrnament);

                        _countdownPlayIcon = NativeUiToolkit.CreateSprite(
                            x + 26f * u, y + 25f * u, 16f * u, 18f * u,
                            "Interface", "IconPlay", 2147483601, areaInPixels: true,
                            colorHue: NativeUiToolkit.GoldText);
                        grid.AddObject(_countdownPlayIcon);

                        _countdownBanner = NativeUiToolkit.CreateTransparentLabel(
                            x + 48f * u, y + 18f * u, w - 74f * u, 36f * u,
                            Math.Max(12f, 18f * u), FontStyle.Bold,
                            NativeUiToolkit.GoldText, ContentAlignment.MiddleCenter,
                            2147483602, areaInPixels: true, initialText: text);
                        grid.AddObject(_countdownBanner);
                    }
                    else
                    {
                        _countdownBg.State.Area = new RectangleF(x, y, w, h);
                        _countdownBg.Visible = true;
                        if (_countdownOrnament != null)
                        {
                            _countdownOrnament.State.Area = new RectangleF(x + (w - 190f * u) * 0.5f, y + 4f * u, 190f * u, 13f * u);
                            _countdownOrnament.Visible = true;
                        }
                        if (_countdownPlayIcon != null)
                        {
                            _countdownPlayIcon.State.Area = new RectangleF(x + 26f * u, y + 25f * u, 16f * u, 18f * u);
                            _countdownPlayIcon.Visible = true;
                        }
                        _countdownBanner.State.Area = new RectangleF(x + 48f * u, y + 18f * u, w - 74f * u, 36f * u);
                        _countdownBanner.Visible = true;
                        NativeUiToolkit.SetLabelText(_countdownBanner, text, NativeUiToolkit.GoldText);
                    }
                    return;
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[PauseSync] Failed to render countdown overlay: {ex.Message}");
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }

            GameBridge.ShowTopBanner(text, Color.Yellow, 0);
        }

        private static void HideCountdownBanner()
        {
            LockstepClock.EnterVisualVfxContext();
            try
            {
                NativeUiToolkit.SafeRemove(ref _countdownPlayIcon);
                NativeUiToolkit.SafeRemove(ref _countdownOrnament);
                NativeUiToolkit.SafeRemove(ref _countdownBg);
                NativeUiToolkit.SafeRemove(ref _countdownBanner);
            }
            catch
            {
                _countdownPlayIcon = null;
                _countdownOrnament = null;
                _countdownBg = null;
                _countdownBanner = null;
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static void Apply(bool paused, byte playerId)
        {
            bool prev = IsApplying;
            IsApplying = true;
            try
            {
                CommandInterceptor.Dispatch(new NetCommand
                {
                    Type = NetCommandType.SetPaused,
                    PlayerId = playerId,
                    TargetPausedState = paused
                });
            }
            finally
            {
                IsApplying = prev;
            }
        }
    }
}
