using System;
using System.Drawing;
using DXVision;
using DXVision.GUI;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Localization;
using TABCoopMod.Sync;

namespace TABCoopMod.UI
{
    /// <summary>
    /// Non-blocking HUD alert displayed mid-game when a teammate disconnects.
    /// Does not transfer ownership; allows Host to pause &amp; wait for Steam Join-Game
    /// reconnect, Save &amp; Exit cleanly, or dismiss the alert while keeping the slot reserved.
    /// </summary>
    public static class DisconnectNoticeOverlay
    {
        private const int ZBase = 2147483602;

        private static DXObject _attachedParent;
        private static DXObject _panelBg;
        private static DXObject _topBorder;
        private static DXObject _bottomBorder;
        private static DXObject _warnIcon;
        private static DXTextObject _lblMessage;
        private static NativeUiToolkit.NativeActionButton _btnPause;
        private static NativeUiToolkit.NativeActionButton _btnSaveExit;
        private static NativeUiToolkit.NativeActionButton _btnHide;
        private static float _lastUnit = -1f;
        private static double _lastRefreshTicks = -1000.0;
        private static bool _lastBuiltHost;
        private static bool? _lastPauseBtnPaused;

        public static bool IsVisible => _panelBg != null && _panelBg.Visible;

        public static void Reset()
        {
            Destroy();
            _lastUnit = -1f;
            _lastRefreshTicks = -1000.0;
        }

        public static void Tick()
        {
            bool shouldShow = CoopSessionManager.IsSessionActive
                && CoopSessionManager.HasDisconnectAlert
                && !CoopSessionManager.DisconnectAlertDismissed
                && !LockstepClock.LoadingLevel
                && !GameBridge.IsGameLoading()
                && !GameBridge.IsLevelEnded()
                && GameBridge.CurrentLevelState != null;

            if (!shouldShow)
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

            bool isHost = CoopSessionManager.Transport != null && CoopSessionManager.Transport.IsHost;
            float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
            bool needRebuild = _panelBg == null
                || !ReferenceEquals(_attachedParent, grid)
                || Math.Abs(_lastUnit - u) > 0.02f
                || _lastBuiltHost != isHost;

            double now = DXHelper_Environment.Ticks;
            if (!needRebuild && now - _lastRefreshTicks < 180.0 && now >= _lastRefreshTicks)
                return;
            _lastRefreshTicks = now;

            if (needRebuild)
            {
                Destroy();
                Build(grid, u, isHost);
            }

            RefreshTexts(isHost);
        }

        private static void Build(DXObject grid, float u, bool isHost)
        {
            LockstepClock.EnterVisualVfxContext();
            try
            {
                _attachedParent = grid;
                _lastUnit = u;
                _lastBuiltHost = isHost;
                _lastPauseBtnPaused = null;

                float x = 10f * u;
                float y = 74f * u;
                float w = 478f * u;
                float h = (isHost ? 96f : 82f) * u;

                _panelBg = NativeUiToolkit.CreateCrystalBackdrop(
                    x, y, w, h, ZBase, areaInPixels: true,
                    tint: NativeUiToolkit.CrystalWarnTint,
                    borderColor: NativeUiToolkit.BrassBorder,
                    borderPx: 2);
                grid.AddObject(_panelBg);

                _topBorder = NativeUiToolkit.CreateSprite(
                    x - 2f * u, y - 4f * u, w + 4f * u, 11f * u,
                    "Interface", "WindowSmallBorderTop", ZBase + 1, areaInPixels: true);
                grid.AddObject(_topBorder);

                _bottomBorder = NativeUiToolkit.CreateSprite(
                    x - 2f * u, y + h - 7f * u, w + 4f * u, 11f * u,
                    "Interface", "WindowSmallBorderBottom", ZBase + 1, areaInPixels: true);
                grid.AddObject(_bottomBorder);

                _warnIcon = NativeUiToolkit.CreateSprite(
                    x + 12f * u, y + 14f * u, 28f * u, 28f * u,
                    "Icons", "EventWarning", ZBase + 2, areaInPixels: true);
                grid.AddObject(_warnIcon);

                _lblMessage = NativeUiToolkit.CreateTransparentLabel(
                    x + 48f * u, y + 10f * u, w - 58f * u, 38f * u,
                    Math.Max(8f, 8.8f * u), FontStyle.Bold,
                    NativeUiToolkit.WarnText, ContentAlignment.MiddleLeft,
                    ZBase + 2, areaInPixels: true);
                grid.AddObject(_lblMessage);

                if (isHost)
                {
                    float by = y + 52f * u;
                    float bh = 30f * u;

                    _btnPause = NativeUiToolkit.CreateButton(
                        NativeButtonStyle.BarSmall,
                        x + 12f * u, by, 152f * u, bh,
                        Math.Max(8f, 8.8f * u), Loc.T("dc.btn_pause_wait"), NativeUiToolkit.IvoryText,
                        () => CoopSessionManager.TogglePauseForDisconnectWait(),
                        ZBase + 3, areaInPixels: true,
                        hueRotation: 52f,
                        iconCategory: "Interface", iconName: "IconPause", iconTint: NativeUiToolkit.IvoryText, iconSizePx: 11f * u);
                    grid.AddObject(_btnPause);

                    _btnSaveExit = NativeUiToolkit.CreateButton(
                        NativeButtonStyle.BarSmall,
                        x + 170f * u, by, 134f * u, bh,
                        Math.Max(8f, 8.8f * u), Loc.T("dc.btn_save_exit"), Color.FromArgb(255, 255, 214, 206),
                        () => CoopSessionManager.HostSaveAndExitFromAlert(),
                        ZBase + 3, areaInPixels: true,
                        hueRotation: -120f, colorHue: Color.FromArgb(255, 240, 210, 210));
                    grid.AddObject(_btnSaveExit);

                    _btnHide = NativeUiToolkit.CreateButton(
                        NativeButtonStyle.RectangularSmall,
                        x + 310f * u, by + 2f * u, 154f * u, 26f * u,
                        Math.Max(8f, 8.5f * u), Loc.T("dc.btn_hide_keep"), NativeUiToolkit.GoldText,
                        () =>
                        {
                            CoopSessionManager.DismissDisconnectAlert();
                            Destroy();
                        },
                        ZBase + 3, areaInPixels: true);
                    grid.AddObject(_btnHide);
                }
                else
                {
                    _btnHide = NativeUiToolkit.CreateButton(
                        NativeButtonStyle.RectangularSmall,
                        x + w - 134f * u, y + 48f * u, 122f * u, 26f * u,
                        Math.Max(8f, 8.5f * u), Loc.T("dc.btn_hide"), NativeUiToolkit.GoldText,
                        () =>
                        {
                            CoopSessionManager.DismissDisconnectAlert();
                            Destroy();
                        },
                        ZBase + 3, areaInPixels: true);
                    grid.AddObject(_btnHide);
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[DisconnectOverlay] Build failed: {ex.Message}");
                Destroy();
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static void RefreshTexts(bool isHost)
        {
            if (_lblMessage == null) return;
            LockstepClock.EnterVisualVfxContext();
            try
            {
                byte slot = CoopSessionManager.DisconnectAlertSlot;
                string name = CoopSessionManager.DisconnectAlertPlayerName;
                if (string.IsNullOrEmpty(name)) name = $"Player {slot}";
                string colorTag = GetSlotColorName(slot);

                if (isHost)
                {
                    string msg = Loc.F("dc.msg_host", name, slot, colorTag);
                    NativeUiToolkit.SetLabelText(_lblMessage, msg, NativeUiToolkit.WarnText);

                    if (_btnPause != null)
                    {
                        bool paused = LockstepClock.PausedBySession || (DXGame.Current != null && DXGame.Current.Paused);
                        if (_lastPauseBtnPaused != paused)
                        {
                            _lastPauseBtnPaused = paused;
                            _btnPause.UpdateState(
                                paused ? Loc.T("dc.btn_resume") : Loc.T("dc.btn_pause_wait"),
                                paused ? NativeUiToolkit.MintText : NativeUiToolkit.IvoryText,
                                hueRotation: paused ? 0f : 52f,
                                colorHue: Color.White,
                                iconCategory: "Interface",
                                iconName: paused ? "IconPlay" : "IconPause",
                                iconTint: paused ? NativeUiToolkit.MintText : NativeUiToolkit.IvoryText);
                        }
                    }
                }
                else
                {
                    string msg = Loc.F("dc.msg_client", name, slot, colorTag);
                    NativeUiToolkit.SetLabelText(_lblMessage, msg, NativeUiToolkit.WarnText);
                }
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static string GetSlotColorName(byte slot)
        {
            switch (slot)
            {
                case 1: return Loc.T("dc.color_1");
                case 2: return Loc.T("dc.color_2");
                case 3: return Loc.T("dc.color_3");
                default: return Loc.T("dc.color_default");
            }
        }

        private static void Destroy()
        {
            LockstepClock.EnterVisualVfxContext();
            try
            {
                NativeUiToolkit.SafeRemove(ref _btnPause);
                NativeUiToolkit.SafeRemove(ref _btnSaveExit);
                NativeUiToolkit.SafeRemove(ref _btnHide);
                NativeUiToolkit.SafeRemove(ref _lblMessage);
                NativeUiToolkit.SafeRemove(ref _warnIcon);
                NativeUiToolkit.SafeRemove(ref _topBorder);
                NativeUiToolkit.SafeRemove(ref _bottomBorder);
                NativeUiToolkit.SafeRemove(ref _panelBg);
                _lastPauseBtnPaused = null;
                _attachedParent = null;
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }
    }
}
