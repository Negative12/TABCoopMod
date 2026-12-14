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
    /// Small in-game HUD button for manual co-op resync.
    /// Host click -> export/broadcast a fresh snapshot.
    /// Client click -> ask Host to broadcast a fresh snapshot.
    /// The F9 hotkey mirrors this button.
    /// </summary>
    public static class ManualSyncButton
    {
        private const int Z = 2147483600;
        private static NativeUiToolkit.NativeActionButton _button;
        private static DXObject _parent;
        private static float _lastUnit = -1f;
        private static double _lastRefreshTicks = -1000.0;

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

            double now = DXHelper_Environment.Ticks;
            if (!unitChanged && _button != null && ReferenceEquals(_parent, grid)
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
            }
        }

        public static void Reset()
        {
            Destroy();
            _lastUnit = -1f;
            _lastRefreshTicks = -1000.0;
        }

        private static void Build(DXObject grid)
        {
            LockstepClock.EnterVisualVfxContext();
            try
            {
                _parent = grid;
                float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
                _lastUnit = u;

                _button = NativeUiToolkit.CreateButton(
                    NativeButtonStyle.BarSmall,
                    10f * u, 36f * u, 116f * u, 26f * u,
                    Math.Max(8f, 8.8f * u),
                    Loc.T("hud.manual_sync"),
                    Color.FromArgb(255, 224, 248, 255),
                    () => CoopSessionManager.RequestManualResync(),
                    Z,
                    areaInPixels: true,
                    hueRotation: 52f,
                    iconCategory: "Interface",
                    iconName: "ArrowUpdateWhite",
                    iconTint: Color.FromArgb(255, 200, 246, 255),
                    iconSizePx: 13f * u);
                grid.AddObject(_button);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[ManualSyncButton] Build failed: {ex.Message}");
                _button = null;
                _parent = null;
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
            _button.State.Area = new RectangleF(10f * u, 36f * u, 116f * u, 26f * u);
        }

        private static void Destroy()
        {
            NativeUiToolkit.SafeRemove(ref _button);
            _parent = null;
        }
    }
}
