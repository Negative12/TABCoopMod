using System;
using System.Drawing;
using DXVision;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Localization;
using TABCoopMod.Sync;

namespace TABCoopMod.UI
{
    /// <summary>
    /// Compact in-game HUD toggle button next to ResumeCountdownToggleButton (shown in Multi-Faction mode)
    /// allowing each player locally to mute (default) or show teammate under-attack/production alerts.
    /// Persisted locally in TABCoopMod_Prefs.txt with zero network/determinism coupling.
    /// </summary>
    public static class AllyAlertToggleButton
    {
        private const int Z = 2147483600;
        private const float BtnX = 274f;
        private const float BtnY = 36f;
        private const float BtnW = 126f;
        private const float BtnH = 26f;

        private static NativeUiToolkit.NativeActionButton _button;
        private static DXObject _parent;
        private static float _lastUnit = -1f;
        private static double _lastRefreshTicks = -1000.0;
        private static bool? _lastRenderedMuted;

        public static void Tick()
        {
            bool visible = CoopSessionManager.IsSessionActive
                && CoopSessionManager.IsMultiFactionActive
                && CoopSessionManager.IsInSyncedLevel
                && !LockstepClock.LoadingLevel
                && !GameBridge.IsGameLoading()
                && !GameBridge.IsLevelEnded()
                && (DXGame.Current?.IAIterationInt ?? 0) > 0
                && GameBridge.CurrentLevelState != null;

            if (!visible)
            {
                Destroy();
                return;
            }

            var grid = DXIsometricGridObject.Current;
            if (grid == null)
            {
                Destroy();
                return;
            }

            float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
            bool unitChanged = Math.Abs(_lastUnit - u) > 0.02f;
            bool mutedNow = LocalPreferencesStore.MuteAllyAlerts;
            bool stateChanged = _lastRenderedMuted != mutedNow;

            double now = DXHelper_Environment.Ticks;
            if (!unitChanged && !stateChanged && _button != null && ReferenceEquals(_parent, grid)
                && now - _lastRefreshTicks < 200.0 && now >= _lastRefreshTicks)
                return;
            _lastRefreshTicks = now;

            if (_button == null || !ReferenceEquals(_parent, grid) || unitChanged)
            {
                Destroy();
                Build(grid);
            }

            if (_button != null)
            {
                _button.Visible = true;
                UpdateArea();
                RefreshVisual(mutedNow);
            }
        }

        public static void Reset()
        {
            Destroy();
            _lastUnit = -1f;
            _lastRefreshTicks = -1000.0;
            _lastRenderedMuted = null;
        }

        private static void Build(DXObject grid)
        {
            LockstepClock.EnterVisualVfxContext();
            try
            {
                _parent = grid;
                float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
                _lastUnit = u;

                bool initialMuted = LocalPreferencesStore.MuteAllyAlerts;
                _button = NativeUiToolkit.CreateButton(
                    NativeButtonStyle.BarSmall,
                    BtnX * u, BtnY * u, BtnW * u, BtnH * u,
                    Math.Max(8f, 8.8f * u),
                    initialMuted ? Loc.T("hud.ally_alerts_muted") : Loc.T("hud.ally_alerts_shown"),
                    initialMuted ? NativeUiToolkit.MintText : NativeUiToolkit.GoldText,
                    () => LocalPreferencesStore.ToggleMuteAllyAlerts(),
                    Z,
                    areaInPixels: true,
                    hueRotation: initialMuted ? 0f : -28f,
                    colorHue: initialMuted ? Color.White : Color.FromArgb(255, 250, 234, 200),
                    iconCategory: "Icons",
                    iconName: "EventWarning",
                    iconTint: initialMuted ? Color.FromArgb(255, 168, 212, 188) : NativeUiToolkit.WarnText,
                    iconSizePx: 12f * u);
                _lastRenderedMuted = null;
                RefreshVisual(initialMuted);
                grid.AddObject(_button);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[AllyAlertToggleButton] Build failed: {ex.Message}");
                _button = null;
                _parent = null;
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static void RefreshVisual(bool muted)
        {
            if (_button == null || _lastRenderedMuted == muted) return;
            _lastRenderedMuted = muted;

            string desired = muted ? Loc.T("hud.ally_alerts_muted") : Loc.T("hud.ally_alerts_shown");
            Color fg = muted ? NativeUiToolkit.MintText : NativeUiToolkit.GoldText;
            Color tint = muted ? Color.White : Color.FromArgb(255, 250, 234, 200);
            float hue = muted ? 0f : -28f;
            Color iconTint = muted ? Color.FromArgb(255, 168, 212, 188) : NativeUiToolkit.WarnText;

            LockstepClock.EnterVisualVfxContext();
            try
            {
                _button.UpdateState(desired, fg, hue, tint, "Icons", "EventWarning", iconTint);
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static void UpdateArea()
        {
            if (_button == null) return;
            float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
            _button.State.Area = new RectangleF(BtnX * u, BtnY * u, BtnW * u, BtnH * u);
        }

        private static void Destroy()
        {
            NativeUiToolkit.SafeRemove(ref _button);
            _parent = null;
            _lastRenderedMuted = null;
        }
    }
}
