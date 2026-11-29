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
        private static float _lastBarWidth = -1f;

        private static DXTextObject _panelBg;
        private static DXTextObject _titleText;
        private static DXTextObject _barTrack;
        private static DXTextObject _barFill;
        private static DXTextObject _detailText;

        private static float _barLeftPx;
        private static float _barTopPx;
        private static float _barMaxWidthPx;
        private static float _barHeightPx;

        public static void Reset()
        {
            Destroy();
            _lastUnit = -1f;
            _lastRefreshTicks = -1000.0;
            _lastBarWidth = -1f;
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

                SetDynamicText(_titleText, snapUi.Title, Color.Cyan);
                SetDynamicText(_detailText, snapUi.Detail, Color.FromArgb(255, 224, 240, 255));

                float p = Math.Max(0f, Math.Min(1f, snapUi.Progress01));
                if (_barFill != null)
                {
                    if (p <= 0.005f)
                    {
                        _barFill.Visible = false;
                        _lastBarWidth = 0f;
                    }
                    else
                    {
                        float fillW = Math.Max(4f * u, _barMaxWidthPx * p);
                        _barFill.Visible = true;
                        if (Math.Abs(fillW - _lastBarWidth) >= 1.0f)
                        {
                            _lastBarWidth = fillW;
                            _barFill.State.Area = new RectangleF(_barLeftPx, _barTopPx, fillW, _barHeightPx);
                            if (_barFill.Image != null)
                            {
                                try { _barFill.Image.Dispose(); } catch { }
                                _barFill.Image = null;
                            }
                            _barFill.Text = _barFill.Text == " " ? "  " : " ";
                        }
                    }
                }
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
            _lastBarWidth = -1f;

            float sw = DXScene.ScreenArea.Width > 0 ? DXScene.ScreenArea.Width : 1920f;
            float w = 540f * u;
            float h = 64f * u;
            float x = Math.Max(12f * u, (sw - w) * 0.5f);
            float y = 46f * u;

            _panelBg = MakeBox(
                x, y, w, h,
                9f * u, FontStyle.Regular,
                Color.Transparent, ContentAlignment.MiddleCenter,
                Color.FromArgb(230, 12, 22, 34), Color.DeepSkyBlue, 1.8f, ZBase);
            _panelBg.Text = " ";
            grid.AddObject(_panelBg);

            _titleText = MakeBox(
                x + 12f * u, y + 4f * u, w - 24f * u, 20f * u,
                Math.Max(9f, 9.8f * u), FontStyle.Bold,
                Color.Cyan, ContentAlignment.MiddleCenter,
                Color.Transparent, Color.Transparent, 0f, ZBase + 1);
            grid.AddObject(_titleText);

            _barLeftPx = x + 18f * u;
            _barTopPx = y + 27f * u;
            _barMaxWidthPx = w - 36f * u;
            _barHeightPx = 10f * u;

            _barTrack = MakeBox(
                _barLeftPx, _barTopPx, _barMaxWidthPx, _barHeightPx,
                6f * u, FontStyle.Regular,
                Color.Transparent, ContentAlignment.MiddleLeft,
                Color.FromArgb(220, 26, 40, 56), Color.FromArgb(165, 72, 108, 138), 1f, ZBase + 1);
            _barTrack.Text = " ";
            grid.AddObject(_barTrack);

            _barFill = MakeBox(
                _barLeftPx, _barTopPx, 4f * u, _barHeightPx,
                6f * u, FontStyle.Regular,
                Color.Transparent, ContentAlignment.MiddleLeft,
                Color.FromArgb(235, 38, 196, 136), Color.SpringGreen, 0f, ZBase + 2);
            _barFill.Text = " ";
            _barFill.Visible = false;
            grid.AddObject(_barFill);

            _detailText = MakeBox(
                x + 10f * u, y + 40f * u, w - 20f * u, 20f * u,
                Math.Max(8f, 8.8f * u), FontStyle.Bold,
                Color.FromArgb(255, 224, 240, 255), ContentAlignment.MiddleCenter,
                Color.Transparent, Color.Transparent, 0f, ZBase + 1);
            grid.AddObject(_detailText);
        }

        private static DXTextObject MakeBox(
            float x, float y, float w, float h,
            float fontSize, FontStyle style,
            Color fg, ContentAlignment align,
            Color bg, Color border, float borderW, int z)
        {
            var t = new DXTextObject
            {
                Z = z,
                InheritImageAttributes = false,
                MouseClickInteractionEnabled = false
            };
            t.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
            t.State.Area = new RectangleF(x, y, w, h);
            t.TextRenderer.Font = new Font("Microsoft YaHei", fontSize, style);
            t.TextRenderer.ColorText = fg;
            t.TextRenderer.TextAlign = align;
            t.TextRenderer.ColorBackground = bg;
            t.TextRenderer.ColorAreaBorder = border;
            t.TextRenderer.AreaBorderWidth = borderW;
            t.TextRenderer.MakeTransparent = bg == Color.Transparent;
            return t;
        }

        private static void SetDynamicText(DXTextObject obj, string text, Color color)
        {
            if (obj == null) return;
            string desired = text ?? string.Empty;
            bool colorChanged = obj.TextRenderer.ColorText.ToArgb() != color.ToArgb();
            if (!colorChanged && string.Equals(obj.Text, desired, StringComparison.Ordinal))
                return;
            obj.TextRenderer.ColorText = color;
            if (colorChanged && obj.Image != null)
            {
                try { obj.Image.Dispose(); } catch { }
                obj.Image = null;
                obj.Text = string.Empty;
            }
            obj.Text = desired;
        }

        private static void Destroy()
        {
            SafeRemove(ref _detailText);
            SafeRemove(ref _barFill);
            SafeRemove(ref _barTrack);
            SafeRemove(ref _titleText);
            SafeRemove(ref _panelBg);
            _attachedParent = null;
        }

        private static void SafeRemove(ref DXTextObject obj)
        {
            if (obj == null) return;
            try
            {
                obj.Visible = false;
                if (obj.Image != null)
                {
                    try { obj.Image.Dispose(); } catch { }
                    obj.Image = null;
                }
                obj.RemoveFromParent();
                obj.Dispose();
            }
            catch { }
            obj = null;
        }
    }
}
