using System;
using System.Drawing;
using DXVision;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Sync;

namespace TABCoopMod.UI
{
    /// <summary>
    /// Top-center non-interactive HUD progress card displayed whenever Host or Client is actively
    /// streaming or waiting on a level snapshot barrier (mid-game Auto-Resync, Manual Resync, Late-Join,
    /// or post-load peer wait). Guarded by EnterVisualVfxContext so it never touches deterministic RNG/GUIDs.
    /// </summary>
    public static class SnapshotProgressOverlay
    {
        private const int ZBase = 2147483605;

        private static DXObject _attachedParent;
        private static float _lastUnit = -1f;
        private static double _lastRefreshTicks = -1000.0;

        private static DXObject _innerCrystal;
        private static DXObject _panelBg;
        private static DXTextObject _titleText;
        private static NativeUiToolkit.NativeProgressBar _progressBar;
        private static DXTextObject _detailText;

        public static void Reset()
        {
            Destroy();
            _lastUnit = -1f;
            _lastRefreshTicks = -1000.0;
        }

        public static void Tick()
        {
            bool hasState = CoopSessionManager.IsSessionActive
                && !LockstepClock.LoadingLevel
                && !GameBridge.IsGameLoading()
                && !GameBridge.IsLevelEnded()
                && GameBridge.CurrentLevelState != null
                && CoopSessionManager.TryGetSnapshotProgressUiState(out var ui)
                && ui.Active;

            if (!hasState)
            {
                if (_panelBg != null) Destroy();
                return;
            }

            var grid = DXIsometricGridObject.Current;
            if (grid == null)
            {
                if (_panelBg != null) Destroy();
                return;
            }

            double now = DXHelper_Environment.Ticks;
            float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
            bool needRebuild = _panelBg == null
                || !ReferenceEquals(_attachedParent, grid)
                || Math.Abs(_lastUnit - u) > 0.02f;

            if (!needRebuild && now - _lastRefreshTicks < 150.0 && now >= _lastRefreshTicks)
                return;
            _lastRefreshTicks = now;

            if (!CoopSessionManager.TryGetSnapshotProgressUiState(out var snapUi) || !snapUi.Active)
            {
                if (_panelBg != null) Destroy();
                return;
            }

            LockstepClock.EnterVisualVfxContext();
            try
            {
                if (needRebuild)
                {
                    Destroy();
                    Build(grid, u);
                }

                NativeUiToolkit.SetLabelText(_titleText, snapUi.Title, NativeUiToolkit.GoldText);
                NativeUiToolkit.SetLabelText(_detailText, snapUi.Detail, NativeUiToolkit.IvoryText);
                _progressBar?.SetProgress(snapUi.Progress01, 4f * u);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[SnapshotProgressOverlay] Tick failed: {ex.Message}");
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static void Build(DXObject grid, float u)
        {
            _attachedParent = grid;
            _lastUnit = u;

            float sw = DXScene.ScreenArea.Width > 0 ? DXScene.ScreenArea.Width : 1920f;
            float w = 490f * u;
            float h = 118f * u;
            float x = Math.Max(12f * u, (sw - w) * 0.5f);
            float y = 46f * u;

            _innerCrystal = NativeUiToolkit.CreateCrystalBackdrop(
                x + 26f * u, y + 14f * u, w - 54f * u, h - 28f * u,
                ZBase, areaInPixels: true,
                tint: NativeUiToolkit.CrystalPanelTint,
                borderColor: null, borderPx: 0);
            grid.AddObject(_innerCrystal);

            _panelBg = NativeUiToolkit.CreateSprite(
                x, y, w, h,
                "Interface", "WindowSmall",
                ZBase + 1, areaInPixels: true,
                fallbackBg: Color.Transparent,
                fallbackBorder: NativeUiToolkit.GoldBorder,
                fallbackBorderPx: 2);
            grid.AddObject(_panelBg);

            _titleText = NativeUiToolkit.CreateTransparentLabel(
                x + 38f * u, y + 20f * u, w - 76f * u, 22f * u,
                Math.Max(9f, 9.8f * u), FontStyle.Bold,
                NativeUiToolkit.GoldText, ContentAlignment.MiddleCenter,
                ZBase + 2, areaInPixels: true);
            grid.AddObject(_titleText);

            float barW = 340f * u;
            float barH = 34f * u;
            _progressBar = NativeUiToolkit.CreateProgressBar(
                x + (w - barW) * 0.5f, y + 43f * u, barW, barH,
                ZBase + 2, areaInPixels: true);
            grid.AddObject(_progressBar.Frame);
            grid.AddObject(_progressBar.Fill);

            _detailText = NativeUiToolkit.CreateTransparentLabel(
                x + 38f * u, y + 77f * u, w - 76f * u, 20f * u,
                Math.Max(8f, 8.8f * u), FontStyle.Bold,
                NativeUiToolkit.IvoryText, ContentAlignment.MiddleCenter,
                ZBase + 2, areaInPixels: true);
            grid.AddObject(_detailText);
        }

        private static void Destroy()
        {
            NativeUiToolkit.SafeRemove(ref _detailText);
            _progressBar?.DisposeAndClear();
            _progressBar = null;
            NativeUiToolkit.SafeRemove(ref _titleText);
            NativeUiToolkit.SafeRemove(ref _panelBg);
            NativeUiToolkit.SafeRemove(ref _innerCrystal);
            _attachedParent = null;
        }
    }
}
