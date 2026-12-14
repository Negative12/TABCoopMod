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
    /// In-game HUD toggle button next to ManualSyncButton allowing any player to switch the
    /// synchronized 3s resume-from-pause countdown ON (default) or OFF across all peers.
    /// </summary>
    public static class ResumeCountdownToggleButton
    {
        private const int Z = 2147483600;
        private static NativeUiToolkit.NativeActionButton _button;
        private static DXObject _parent;
        private static float _lastUnit = -1f;
        private static double _lastRefreshTicks = -1000.0;
        private static bool? _lastRenderedEnabled;

        public static void Tick()
        {
            bool visible = CoopSessionManager.IsSessionActive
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
            bool enabledNow = CoopSessionManager.ResumeCountdownEnabled;
            bool stateChanged = _lastRenderedEnabled != enabledNow;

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
                RefreshVisual(enabledNow);
            }
        }

        public static void Reset()
        {
            Destroy();
            _lastUnit = -1f;
            _lastRefreshTicks = -1000.0;
            _lastRenderedEnabled = null;
        }

        private static void Build(DXObject grid)
        {
            LockstepClock.EnterVisualVfxContext();
            try
            {
                _parent = grid;
                float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
                _lastUnit = u;

                bool initialEnabled = CoopSessionManager.ResumeCountdownEnabled;
                _button = NativeUiToolkit.CreateButton(
                    NativeButtonStyle.BarSmall,
                    131f * u, 36f * u, 138f * u, 26f * u,
                    Math.Max(8f, 8.8f * u),
                    initialEnabled ? Loc.T("hud.resume_cd_on") : Loc.T("hud.resume_cd_off"),
                    NativeUiToolkit.MintText,
                    () => CoopSessionManager.ToggleResumeCountdown(),
                    Z,
                    areaInPixels: true,
                    hueRotation: initialEnabled ? 0f : -120f,
                    colorHue: initialEnabled ? Color.White : Color.FromArgb(255, 240, 210, 210),
                    iconCategory: "Interface",
                    iconName: initialEnabled ? "IconPlay" : "IconPause",
                    iconTint: initialEnabled ? NativeUiToolkit.MintText : Color.FromArgb(255, 255, 200, 190),
                    iconSizePx: 11f * u);
                _lastRenderedEnabled = null;
                RefreshVisual(initialEnabled);
                grid.AddObject(_button);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[ResumeCountdownToggleButton] Build failed: {ex.Message}");
                _button = null;
                _parent = null;
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static void RefreshVisual(bool enabled)
        {
            if (_button == null || _lastRenderedEnabled == enabled) return;
            _lastRenderedEnabled = enabled;

            string desired = enabled ? Loc.T("hud.resume_cd_on") : Loc.T("hud.resume_cd_off");
            Color fg = enabled ? NativeUiToolkit.MintText : Color.FromArgb(255, 255, 206, 196);
            Color tint = enabled ? Color.White : Color.FromArgb(255, 240, 210, 210);
            float hue = enabled ? 0f : -120f;
            string icon = enabled ? "IconPlay" : "IconPause";
            Color iconTint = enabled ? NativeUiToolkit.MintText : Color.FromArgb(255, 255, 196, 184);

            LockstepClock.EnterVisualVfxContext();
            try
            {
                _button.UpdateState(desired, fg, hue, tint, "Interface", icon, iconTint);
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
            _button.State.Area = new RectangleF(131f * u, 36f * u, 138f * u, 26f * u);
        }

        private static void Destroy()
        {
            NativeUiToolkit.SafeRemove(ref _button);
            _parent = null;
            _lastRenderedEnabled = null;
        }
    }
}
