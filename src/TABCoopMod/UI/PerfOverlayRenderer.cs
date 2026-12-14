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
    /// Renders a lightweight non-interactive performance overlay at the top-left of the in-game
    /// screen showing MSPT (milliseconds per tick), TPS (ticks per second), and Latency to Host.
    /// Attached directly to DXIsometricGridObject.Current in AreaInPixels mode and guarded by
    /// EnterVisualVfxContext so it never perturbs deterministic PRNG or GUID streams.
    /// </summary>
    public static class PerfOverlayRenderer
    {
        private const int ZOverlay = 2147483575;

        private static DXObject _attachedParent;
        private static float _lastUnit = -1f;
        private static double _lastRefreshTicks = -1000.0;

        private static DXObject _bgBox;
        private static DXObject _statusIcon;
        private static DXTextObject _msptText;
        private static DXTextObject _tpsText;
        private static DXTextObject _pingText;
        private static DXTextObject _bottleneckText;
        private static bool _bgExpandedForBottleneck;

        public static void Reset()
        {
            _lastRefreshTicks = -1000.0;
            DestroyUi();
        }

        public static void Tick()
        {
            // Do not attach/remove HUD objects while the level system is still initializing or
            // the native render pass is iterating scene children (this caused a startup NRE during
            // survival map generation). In co-op, wait until the synced level is actually entered.
            bool inCoop = CoopSessionManager.IsSessionActive;
            bool shouldShow = GameBridge.CurrentLevelState != null
                && !LockstepClock.LoadingLevel
                && !GameBridge.IsGameLoading()
                && !GameBridge.IsLevelEnded()
                && (DXGame.Current?.IAIterationInt ?? 0) > 0
                && (inCoop ? CoopSessionManager.IsInSyncedLevel : LockstepClock.IsDeterministicModeActive);

            if (!shouldShow)
            {
                if (_attachedParent != null) DestroyUi();
                return;
            }

            var grid = DXIsometricGridObject.Current;
            if (grid == null)
            {
                if (_attachedParent != null) DestroyUi();
                return;
            }

            double now = DXHelper_Environment.Ticks;
            float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
            bool needRebuild = !object.ReferenceEquals(_attachedParent, grid) || Math.Abs(_lastUnit - u) > 0.02f;
            if (!needRebuild && now - _lastRefreshTicks < 500.0 && now >= _lastRefreshTicks)
                return;
            _lastRefreshTicks = now;

            LockstepClock.EnterVisualVfxContext();
            try
            {
                if (needRebuild)
                {
                    DestroyUi();
                    BuildUi(grid, u);
                }

                DeterministicSandboxPatches.GetPerfMetrics(out double mspt, out double tps);

                bool paused = LockstepClock.PausedBySession || (DXGame.Current != null && DXGame.Current.Paused);
                double gameSpeed = DXGame.Current?.GameSpeed ?? 1.0;
                double targetTps = paused ? 0.0 : 30.0 * Math.Max(0.1, gameSpeed);

                Color msptColor = mspt <= 20.0
                    ? Color.LightGreen
                    : (mspt <= 33.3 ? Color.Gold : Color.OrangeRed);

                Color tpsColor;
                if (paused && tps < 0.05)
                {
                    tpsColor = Color.Silver;
                }
                else if (tps >= targetTps * 0.90)
                {
                    tpsColor = Color.LightGreen;
                }
                else if (tps >= targetTps * 0.65)
                {
                    tpsColor = Color.Gold;
                }
                else
                {
                    tpsColor = Color.OrangeRed;
                }

                string pingStr;
                Color pingColor;
                if (!CoopSessionManager.IsSessionActive || CoopSessionManager.Transport == null)
                {
                    pingStr = Loc.T("perf.ping_solo");
                    pingColor = Color.LightSteelBlue;
                }
                else if (CoopSessionManager.Transport.IsHost)
                {
                    pingStr = Loc.T("perf.ping_host");
                    pingColor = Color.LightGreen;
                }
                else
                {
                    double rttMs = CoopSessionManager.GetLocalEffectiveRttToHostMs();
                    if (rttMs >= 0.0)
                    {
                        pingStr = Loc.F("perf.ping_client", rttMs.ToString("F0", System.Globalization.CultureInfo.InvariantCulture));
                        pingColor = rttMs <= 60.0
                            ? Color.LightGreen
                            : (rttMs <= 120.0 ? Color.Gold : Color.OrangeRed);
                    }
                    else
                    {
                        pingStr = Loc.T("perf.ping_unknown");
                        pingColor = Color.Silver;
                    }
                }

                int speedPct = (int)Math.Round((tps / 30.0) * 100.0);
                string msptStr = $"MSPT: {mspt:F1}ms";
                string tpsStr = paused && tps < 0.05
                    ? Loc.T("perf.speed_paused")
                    : Loc.F("perf.speed_running", speedPct, tps.ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
                byte bCat = 0;
                string bottleneck = paused
                    ? string.Empty
                    : CoopSessionManager.ClassifyTpsBottleneck(
                        mspt, tps, targetTps, DeterministicSandboxPatches.DiagAvgFrameMs, out bCat);
                bool hasBottleneck = !string.IsNullOrEmpty(bottleneck);

                if (hasBottleneck != _bgExpandedForBottleneck)
                {
                    _bgExpandedForBottleneck = hasBottleneck;
                    ResizeBgBox(u, hasBottleneck);
                }

                SetDynamicText(_msptText, msptStr, msptColor);
                SetDynamicText(_tpsText, tpsStr, tpsColor);
                SetDynamicText(_pingText, pingStr, pingColor);
                if (_bottleneckText != null)
                {
                    _bottleneckText.Visible = hasBottleneck;
                    if (hasBottleneck)
                    {
                        Color bColor = bCat == 1
                            ? Color.OrangeRed
                            : (bCat == 2 ? Color.Orange : Color.Gold);
                        SetDynamicText(_bottleneckText, $"[{bottleneck}]", bColor);
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[PerfOverlayRenderer] Tick failed: {ex.Message}");
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static void ResizeBgBox(float u, bool expanded)
        {
            if (_bgBox == null) return;
            float baseW = (25f + 106f + 158f + 130f + 8f) * u;
            float extraW = expanded ? 146f * u : 0f;
            _bgBox.State.Area = new RectangleF(10f * u, 8f * u, baseW + extraW, 25f * u);
        }

        private static void BuildUi(DXObject grid, float u)
        {
            _attachedParent = grid;
            _lastUnit = u;
            _bgExpandedForBottleneck = false;

            float x = 10f * u;
            float y = 8f * u;
            float h = 25f * u;
            float w1 = 106f * u;
            float w2 = 158f * u;
            float w3 = 130f * u;
            float w4 = 146f * u;
            float leftPad = 25f * u;
            float totalW = leftPad + w1 + w2 + w3 + 8f * u;
            float fontSize = Math.Max(8f, 9f * u);

            _bgBox = NativeUiToolkit.CreateCrystalBackdrop(
                x, y, totalW, h, ZOverlay, areaInPixels: true,
                tint: NativeUiToolkit.CrystalRowTint,
                borderColor: NativeUiToolkit.GoldBorder,
                borderPx: 1);
            grid.AddObject(_bgBox);

            _statusIcon = NativeUiToolkit.CreateSprite(
                x + 5f * u, y + 5f * u, 16f * u, 16f * u,
                "Icons", "CommandDelay0", ZOverlay + 1, areaInPixels: true);
            grid.AddObject(_statusIcon);

            _msptText = NativeUiToolkit.CreateTransparentLabel(x + leftPad, y, w1, h, fontSize, FontStyle.Bold, Color.LightGreen,
                ContentAlignment.MiddleLeft, ZOverlay + 1, areaInPixels: true);
            grid.AddObject(_msptText);

            _tpsText = NativeUiToolkit.CreateTransparentLabel(x + leftPad + w1, y, w2, h, fontSize, FontStyle.Bold, Color.LightGreen,
                ContentAlignment.MiddleLeft, ZOverlay + 1, areaInPixels: true);
            grid.AddObject(_tpsText);

            _pingText = NativeUiToolkit.CreateTransparentLabel(x + leftPad + w1 + w2, y, w3, h, fontSize, FontStyle.Bold, Color.LightGreen,
                ContentAlignment.MiddleLeft, ZOverlay + 1, areaInPixels: true);
            grid.AddObject(_pingText);

            _bottleneckText = NativeUiToolkit.CreateTransparentLabel(x + leftPad + w1 + w2 + w3, y, w4, h, fontSize, FontStyle.Bold, Color.Orange,
                ContentAlignment.MiddleLeft, ZOverlay + 1, areaInPixels: true);
            _bottleneckText.Visible = false;
            grid.AddObject(_bottleneckText);
        }

        private static void SetDynamicText(DXTextObject obj, string text, Color textColor)
        {
            NativeUiToolkit.SetLabelText(obj, text, textColor);
        }

        private static void DestroyUi()
        {
            NativeUiToolkit.SafeRemove(ref _statusIcon);
            NativeUiToolkit.SafeRemove(ref _bgBox);
            NativeUiToolkit.SafeRemove(ref _msptText);
            NativeUiToolkit.SafeRemove(ref _tpsText);
            NativeUiToolkit.SafeRemove(ref _pingText);
            NativeUiToolkit.SafeRemove(ref _bottleneckText);
            _bgExpandedForBottleneck = false;
            _attachedParent = null;
        }
    }
}
