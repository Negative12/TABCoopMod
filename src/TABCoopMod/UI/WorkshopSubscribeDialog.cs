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
    /// Native ZXWindow modal shown inside the waiting room when the Host starts a Steam Workshop
    /// custom map with external assets that the Client has not installed yet.
    /// Allows one-click SteamUGC.SubscribeItem + high-priority DownloadItem with live progress,
    /// opening the Workshop page in Steam Overlay, or skipping assets to join immediately.
    /// </summary>
    public static class WorkshopSubscribeDialog
    {
        private static DXGUIObject _window;
        private static bool _isClosing;
        private static int _boundPreflightToken;
        private static double _lastRefreshTicks = -1000.0;

        private static DXTextObject _headerLabel;
        private static DXTextObject _metaLabel;
        private static DXTextObject _descLabel;
        private static DXObject _statusPanelBg;
        private static DXTextObject _statusLabel;
        private static NativeUiToolkit.NativeProgressBar _progressBar;
        private static NativeUiToolkit.NativeActionButton _btnSubscribe;
        private static NativeUiToolkit.NativeActionButton _btnOpenPage;
        private static NativeUiToolkit.NativeActionButton _btnSkip;

        public static bool IsOpen => _window != null && !_isClosing;

        public static void Reset()
        {
            CloseImmediate();
            _boundPreflightToken = 0;
            _lastRefreshTicks = -1000.0;
        }

        public static void Tick()
        {
            if (!CoopSessionManager.IsSessionActive
                || CoopSessionManager.Transport == null
                || CoopSessionManager.Transport.IsHost
                || GameBridge.IsGameLoading()
                || GameBridge.IsLevelEnded())
            {
                if (_window != null)
                    CloseImmediate();
                return;
            }

            bool hasPrompt = CustomLevelAssetSync.TryGetClientPromptSnapshot(out var snap);
            if (!hasPrompt)
            {
                if (_window != null)
                    CloseImmediate();
                return;
            }

            // Do not fight another active in-game level loading transition.
            if (GameBridge.CurrentLevelState != null && LockstepClock.LoadingLevel)
                return;

            double now = DXHelper_Environment.Ticks;
            if (_window == null && !_isClosing)
            {
                Open(snap);
                _lastRefreshTicks = now;
                return;
            }

            if (_window != null && !_isClosing)
            {
                // If the modal was dismissed externally (e.g. Escape / CloseAll) while preflight is still active,
                // reopen cleanly on the next tick unless a new level load already started.
                if (!DXModalScreen.IsInModal)
                {
                    ClearControlRefsOnly();
                    Open(snap);
                    _lastRefreshTicks = now;
                    return;
                }

                if (snap.PreflightToken != _boundPreflightToken
                    || now - _lastRefreshTicks >= 150.0
                    || now < _lastRefreshTicks)
                {
                    _boundPreflightToken = snap.PreflightToken;
                    _lastRefreshTicks = now;
                    RefreshControls(snap);
                }
            }
        }

        private static void Open(CustomLevelAssetSync.ClientWorkshopPromptSnapshot snap)
        {
            LockstepClock.EnterVisualVfxContext();
            try
            {
                var win = GameBridge.CreateZXWindow(Loc.T("ws.dlg_title"), bigWindow: false);
                if (win == null)
                {
                    ModLogger.Warn("[WorkshopSubscribeDialog] CreateZXWindow returned null.");
                    return;
                }

                BuildContents(win, snap);
                _window = win;
                _isClosing = false;
                _boundPreflightToken = snap.PreflightToken;

                RefreshControls(snap);
                GameBridge.ShowZXWindow(win, null, animType: 0);
                GameBridge.ClearWaitCursor();
                ModLogger.Info($"[WorkshopSubscribeDialog] Opened Workshop subscription prompt for SteamID={snap.SteamId} ('{snap.Title}').");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[WorkshopSubscribeDialog] Failed to open dialog: {ex.Message}");
                ClearControlRefsOnly();
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static void BuildContents(DXGUIObject win, CustomLevelAssetSync.ClientWorkshopPromptSnapshot snap)
        {
            var content = GameBridge.GetZXWindowContent(win);
            if (content == null) return;

            float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
            float cw = content.Width > 50f ? content.Width : 640f * u;
            float ch = content.Height > 50f ? content.Height : 340f * u;

            float pad = 12f * u;
            float innerW = Math.Max(120f * u, cw - pad * 2f);

            _headerLabel = NativeUiToolkit.CreateTransparentLabel(
                pad, 6f * u, innerW, 28f * u,
                Math.Max(10f, 11.5f * u), FontStyle.Bold,
                NativeUiToolkit.GoldText, ContentAlignment.MiddleLeft,
                z: 2, areaInPixels: false);
            content.AddObject(_headerLabel);

            _metaLabel = NativeUiToolkit.CreateTransparentLabel(
                pad, 36f * u, innerW, 24f * u,
                Math.Max(8.5f, 9.4f * u), FontStyle.Bold,
                Color.LightSkyBlue, ContentAlignment.MiddleLeft,
                z: 2, areaInPixels: false);
            content.AddObject(_metaLabel);

            _descLabel = NativeUiToolkit.CreateTransparentLabel(
                pad, 66f * u, innerW, 64f * u,
                Math.Max(8.5f, 9.2f * u), FontStyle.Regular,
                NativeUiToolkit.IvoryText, ContentAlignment.TopLeft,
                z: 2, areaInPixels: false,
                initialText: Loc.T("ws.dlg_desc"));
            content.AddObject(_descLabel);

            float statusY = 138f * u;
            float statusH = Math.Max(92f * u, ch - statusY - 62f * u);
            _statusPanelBg = NativeUiToolkit.CreateCrystalBackdrop(
                pad, statusY, innerW, statusH,
                z: 1, areaInPixels: false,
                tint: NativeUiToolkit.CrystalPanelTint,
                borderColor: NativeUiToolkit.BrassBorder,
                borderPx: 1);
            content.AddObject(_statusPanelBg);

            _statusLabel = NativeUiToolkit.CreateTransparentLabel(
                pad + 12f * u, statusY + 10f * u, Math.Max(80f * u, innerW - 24f * u), 42f * u,
                Math.Max(8.5f, 9.2f * u), FontStyle.Bold,
                NativeUiToolkit.GoldText, ContentAlignment.MiddleCenter,
                z: 3, areaInPixels: false);
            content.AddObject(_statusLabel);

            float barW = Math.Min(innerW - 48f * u, 420f * u);
            float barH = 32f * u;
            float barY = statusY + Math.Max(50f * u, statusH - barH - 12f * u);
            _progressBar = NativeUiToolkit.CreateProgressBar(
                pad + (innerW - barW) * 0.5f, barY, barW, barH,
                z: 3, areaInPixels: false);
            content.AddObject(_progressBar.Frame);
            content.AddObject(_progressBar.Fill);

            float btnH = 38f * u;
            float btnY = Math.Max(statusY + statusH + 10f * u, ch - btnH - 8f * u);
            float gap = 12f * u;
            float btnW = Math.Max(90f * u, (innerW - gap * 2f) / 3f);
            float btnFont = Math.Max(8.5f, 9.2f * u);

            _btnSubscribe = NativeUiToolkit.CreateButton(
                NativeButtonStyle.Bar,
                pad, btnY, btnW, btnH,
                btnFont, Loc.T("ws.btn_subscribe"), NativeUiToolkit.MintText,
                () => CustomLevelAssetSync.StartClientWorkshopSubscribeAndDownload(),
                z: 6, areaInPixels: false,
                hueRotation: -32f, colorHue: Color.White);
            content.AddObject(_btnSubscribe);

            _btnOpenPage = NativeUiToolkit.CreateButton(
                NativeButtonStyle.Bar,
                pad + btnW + gap, btnY, btnW, btnH,
                btnFont, Loc.T("ws.btn_open_page"), NativeUiToolkit.GoldText,
                () => CustomLevelAssetSync.OpenClientWorkshopPage(),
                z: 6, areaInPixels: false);
            content.AddObject(_btnOpenPage);

            _btnSkip = NativeUiToolkit.CreateButton(
                NativeButtonStyle.Bar,
                pad + (btnW + gap) * 2f, btnY, btnW, btnH,
                btnFont, Loc.T("ws.btn_skip"), NativeUiToolkit.WarnText,
                () => CustomLevelAssetSync.SkipClientWorkshopAndProceed(),
                z: 6, areaInPixels: false,
                hueRotation: 18f, colorHue: Color.FromArgb(255, 225, 195, 175));
            content.AddObject(_btnSkip);
        }

        private static void RefreshControls(CustomLevelAssetSync.ClientWorkshopPromptSnapshot snap)
        {
            LockstepClock.EnterVisualVfxContext();
            try
            {
                string displayTitle = !string.IsNullOrWhiteSpace(snap.Title) ? snap.Title : $"Workshop #{snap.SteamId}";
                double totalMb = snap.TotalAssetBytes / (1024.0 * 1024.0);
                NativeUiToolkit.SetLabelText(_headerLabel, Loc.F("ws.dlg_header", displayTitle), NativeUiToolkit.GoldText);
                NativeUiToolkit.SetLabelText(
                    _metaLabel,
                    snap.HasAudioAssets
                        ? Loc.F("ws.dlg_meta_audio", snap.SteamId, snap.AssetFileCount, totalMb)
                        : Loc.F("ws.dlg_meta_img", snap.SteamId, snap.AssetFileCount, totalMb),
                    Color.LightSkyBlue);
                NativeUiToolkit.SetLabelText(_descLabel, Loc.T("ws.dlg_desc"), NativeUiToolkit.IvoryText);

                Color statusColor = snap.IsErrorOrStalled
                    ? Color.Orange
                    : (snap.IsCompleted ? Color.SpringGreen : (snap.IsBusy ? Color.Cyan : NativeUiToolkit.GoldText));
                NativeUiToolkit.SetLabelText(_statusLabel, snap.StatusText, statusColor);

                if (_progressBar != null)
                {
                    bool showBar = snap.IsBusy || snap.IsCompleted || snap.Progress01 > 0.001f;
                    _progressBar.SetVisible(showBar);
                    if (showBar)
                    {
                        float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
                        _progressBar.SetProgress(snap.Progress01, 4f * u);
                    }
                }

                if (_btnSubscribe != null)
                {
                    _btnSubscribe.Enabled = !snap.IsBusy && !snap.IsCompleted;
                    string subText = snap.IsBusy
                        ? Loc.T("ws.btn_downloading")
                        : (snap.IsErrorOrStalled ? Loc.T("ws.btn_retry") : Loc.T("ws.btn_subscribe"));
                    _btnSubscribe.UpdateState(
                        subText,
                        snap.IsBusy ? Color.Silver : NativeUiToolkit.MintText,
                        hueRotation: snap.IsBusy ? 0f : -32f,
                        colorHue: Color.White);
                }

                if (_btnOpenPage != null)
                {
                    _btnOpenPage.Enabled = snap.SteamId != 0UL && !snap.IsCompleted;
                    _btnOpenPage.UpdateState(Loc.T("ws.btn_open_page"), NativeUiToolkit.GoldText);
                }

                if (_btnSkip != null)
                {
                    _btnSkip.Enabled = !snap.IsCompleted;
                    _btnSkip.UpdateState(Loc.T("ws.btn_skip"), NativeUiToolkit.WarnText);
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[WorkshopSubscribeDialog] RefreshControls warning: {ex.Message}");
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        public static void CloseImmediate()
        {
            if (_window == null)
            {
                ClearControlRefsOnly();
                return;
            }

            var w = _window;
            _window = null;
            _isClosing = true;
            ClearControlRefsOnly();

            LockstepClock.EnterVisualVfxContext();
            try
            {
                GameBridge.RemoveModalWindowImmediate(w);
            }
            catch
            {
                try { GameBridge.CloseZXWindow(w, null); } catch { }
            }
            finally
            {
                _isClosing = false;
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static void ClearControlRefsOnly()
        {
            _headerLabel = null;
            _metaLabel = null;
            _descLabel = null;
            _statusPanelBg = null;
            _statusLabel = null;
            _progressBar = null;
            _btnSubscribe = null;
            _btnOpenPage = null;
            _btnSkip = null;
            _window = null;
            _isClosing = false;
        }
    }
}
