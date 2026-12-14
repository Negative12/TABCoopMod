using System;
using System.Collections.Generic;
using System.Drawing;
using DXVision;
using DXVision.GUI;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Localization;

namespace TABCoopMod.UI
{
    /// <summary>
    /// Renders native compact "Skip" / "跳过" action buttons right beside unlocked
    /// Swarm and Tactic (Hero) mission icons on the Campaign World Map (Solo & Co-op Host).
    /// Recomputes screen-space pixel positions on each OnStartFrame to stay locked onto
    /// animated Swarm icons as well as World Map panning/zooming.
    /// </summary>
    public static class CampaignHubMissionSkipOverlay
    {
        private const int Z = 405000000;

        private sealed class SkipButtonEntry
        {
            public string MissionId;
            public NativeUiToolkit.NativeActionButton Button;
            public string MissionName;
            public string MissionTypeName;
            public int EmpireReward;
            public int ResearchReward;
            public int HeroPerksReward;
            public RectangleF LastRect;
        }

        private static readonly Dictionary<string, SkipButtonEntry> _buttons =
            new Dictionary<string, SkipButtonEntry>(StringComparer.Ordinal);
        private static readonly List<string> _toRemove = new List<string>();
        private static DXObject _parentRoot;
        private static float _lastUnit = -1f;
        private static bool? _lastChinese;

        public static void Tick()
        {
            if (!GameBridge.IsInCampaignHub || GameBridge.GetCampaignHubSection() != 0)
            {
                DestroyAll();
                return;
            }

            DXObject sceneRoot = DXScene.Current?.RootObject;
            if (sceneRoot == null)
            {
                DestroyAll();
                return;
            }

            List<GameBridge.CampaignWorldMapSkipTarget> targets =
                GameBridge.GetCampaignWorldMapSkipTargets(out RectangleF viewportPx, out bool mapBusy);

            if (mapBusy)
            {
                HideAll();
                return;
            }

            float u = DXScene.ScreenVirtualUnit > 0f ? DXScene.ScreenVirtualUnit : 1f;
            bool chs = Loc.IsChinese;
            bool unitOrLangChanged = Math.Abs(_lastUnit - u) > 0.02f || _lastChinese != chs;
            if (!ReferenceEquals(_parentRoot, sceneRoot) || unitOrLangChanged)
            {
                DestroyAll();
                _parentRoot = sceneRoot;
                _lastUnit = u;
                _lastChinese = chs;
            }

            if (targets.Count == 0)
            {
                // Still prune completed missions when in normal map state (not blocked by modal).
                if (!DXModalScreen.IsInModal)
                    DestroyAll();
                else
                    HideAll();
                return;
            }

            float btnW = Math.Max(38f, (chs ? 44f : 46f) * u);
            float btnH = Math.Max(19f, 22f * u);
            float gap = Math.Max(4f, 5f * u);
            float fontSize = Math.Max(8f, 9f * u);
            float padX = 6f * u;
            float padY = 8f * u;
            string labelText = Loc.T("skip.btn");

            var activeIds = new HashSet<string>(StringComparer.Ordinal);
            LockstepClock.EnterVisualVfxContext();
            try
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    GameBridge.CampaignWorldMapSkipTarget t = targets[i];
                    if (string.IsNullOrEmpty(t.MissionId)) continue;
                    activeIds.Add(t.MissionId);

                    if (!_buttons.TryGetValue(t.MissionId, out SkipButtonEntry entry)
                        || entry.Button == null
                        || !ReferenceEquals(entry.Button.Parent, sceneRoot))
                    {
                        if (entry != null && entry.Button != null)
                            NativeUiToolkit.SafeRemove(ref entry.Button);

                        string capturedId = t.MissionId;
                        var btn = NativeUiToolkit.CreateButton(
                            NativeButtonStyle.BarSmall,
                            0f, 0f, btnW, btnH,
                            fontSize,
                            labelText,
                            NativeUiToolkit.GoldText,
                            () =>
                            {
                                if (!GameBridge.IsAnyModalOpen())
                                    GameBridge.TryShowSkipCampaignMissionConfirm(capturedId);
                            },
                            Z,
                            areaInPixels: true,
                            hueRotation: -18f,
                            colorHue: Color.FromArgb(255, 245, 225, 190));

                        if (btn == null) continue;
                        GameBridge.TryAttachCampaignSkipTooltip(
                            btn, t.MissionId, t.MissionName, t.MissionTypeName,
                            t.EmpireReward, t.ResearchReward, t.HeroPerksReward);
                        sceneRoot.AddObject(btn);

                        entry = new SkipButtonEntry
                        {
                            MissionId = t.MissionId,
                            Button = btn,
                            MissionName = t.MissionName,
                            MissionTypeName = t.MissionTypeName,
                            EmpireReward = t.EmpireReward,
                            ResearchReward = t.ResearchReward,
                            HeroPerksReward = t.HeroPerksReward,
                            LastRect = RectangleF.Empty
                        };
                        _buttons[t.MissionId] = entry;
                    }
                    else
                    {
                        if (entry.EmpireReward != t.EmpireReward
                            || entry.ResearchReward != t.ResearchReward
                            || entry.HeroPerksReward != t.HeroPerksReward
                            || !string.Equals(entry.MissionName, t.MissionName, StringComparison.Ordinal))
                        {
                            entry.MissionName = t.MissionName;
                            entry.MissionTypeName = t.MissionTypeName;
                            entry.EmpireReward = t.EmpireReward;
                            entry.ResearchReward = t.ResearchReward;
                            entry.HeroPerksReward = t.HeroPerksReward;
                            GameBridge.TryAttachCampaignSkipTooltip(
                                entry.Button, t.MissionId, t.MissionName, t.MissionTypeName,
                                t.EmpireReward, t.ResearchReward, t.HeroPerksReward);
                        }
                    }

                    bool hasPlacement = TryComputeButtonRect(
                        t.IconPixelRect, viewportPx, btnW, btnH, gap, padX, padY,
                        out RectangleF btnRect);

                    if (!hasPlacement)
                    {
                        if (entry.Button.Visible)
                            entry.Button.Visible = false;
                        continue;
                    }

                    entry.LastRect = btnRect;
                    entry.Button.State.Area = btnRect;
                    entry.Button.Enabled = true;
                    if (!entry.Button.Visible)
                        entry.Button.Visible = true;
                    if (entry.Button.Label != null && !string.Equals(entry.Button.Label.Text, labelText, StringComparison.Ordinal))
                        entry.Button.UpdateState(labelText, NativeUiToolkit.GoldText);
                }

                PruneInactiveEntries(activeIds);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CampaignHubMissionSkipOverlay] Tick error: {ex.Message}");
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static bool TryComputeButtonRect(
            RectangleF iconPx,
            RectangleF viewportPx,
            float btnW,
            float btnH,
            float gap,
            float padX,
            float padY,
            out RectangleF rect)
        {
            rect = RectangleF.Empty;

            float iconCx = iconPx.Left + iconPx.Width * 0.5f;
            float iconCy = iconPx.Top + iconPx.Height * 0.5f;
            if (iconCx < viewportPx.Left || iconCx > viewportPx.Right ||
                iconCy < viewportPx.Top || iconCy > viewportPx.Bottom)
            {
                return false;
            }

            float minX = viewportPx.Left + padX;
            float maxX = viewportPx.Right - padX - btnW;
            float minY = viewportPx.Top + padY;
            float maxY = viewportPx.Bottom - padY - btnH;
            if (maxX < minX || maxY < minY)
                return false;

            // Default: cleanly beside the right edge of the mission icon.
            // Flip to left edge if near right border of map viewport.
            float x = iconPx.Right + gap;
            if (x > maxX)
                x = iconPx.Left - gap - btnW;

            if (x < minX || x > maxX)
                return false;

            float y = iconCy - btnH * 0.5f;
            if (y < minY) y = minY;
            if (y > maxY) y = maxY;

            // Reject if clamping pushed the button too far away vertically from its icon.
            float btnCy = y + btnH * 0.5f;
            if (Math.Abs(btnCy - iconCy) > iconPx.Height + btnH)
                return false;

            rect = new RectangleF(x, y, btnW, btnH);
            return true;
        }

        private static void PruneInactiveEntries(HashSet<string> activeIds)
        {
            _toRemove.Clear();
            foreach (var kv in _buttons)
            {
                if (!activeIds.Contains(kv.Key))
                    _toRemove.Add(kv.Key);
            }
            for (int i = 0; i < _toRemove.Count; i++)
            {
                string key = _toRemove[i];
                if (_buttons.TryGetValue(key, out SkipButtonEntry e))
                {
                    if (e.Button != null)
                        NativeUiToolkit.SafeRemove(ref e.Button);
                    _buttons.Remove(key);
                }
            }
            _toRemove.Clear();
        }

        private static void HideAll()
        {
            foreach (var kv in _buttons)
            {
                if (kv.Value?.Button != null && kv.Value.Button.Visible)
                    kv.Value.Button.Visible = false;
            }
        }

        private static void DestroyAll()
        {
            if (_buttons.Count == 0 && _parentRoot == null)
                return;

            LockstepClock.EnterVisualVfxContext();
            try
            {
                foreach (var kv in _buttons)
                {
                    if (kv.Value?.Button != null)
                    {
                        var b = kv.Value.Button;
                        NativeUiToolkit.SafeRemove(ref b);
                        kv.Value.Button = null;
                    }
                }
                _buttons.Clear();
                _toRemove.Clear();
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
            _parentRoot = null;
        }

        public static void Reset()
        {
            DestroyAll();
            _lastUnit = -1f;
            _lastChinese = null;
        }

        public static List<Dictionary<string, object>> GetOverlaySnapshot()
        {
            var list = new List<Dictionary<string, object>>(_buttons.Count);
            foreach (var kv in _buttons)
            {
                SkipButtonEntry e = kv.Value;
                if (e == null || e.Button == null || e.Button.Parent == null) continue;
                list.Add(new Dictionary<string, object>
                {
                    ["missionId"] = e.MissionId,
                    ["missionName"] = e.MissionName ?? string.Empty,
                    ["missionType"] = e.MissionTypeName ?? string.Empty,
                    ["empireReward"] = e.EmpireReward,
                    ["researchReward"] = e.ResearchReward,
                    ["heroPerksReward"] = e.HeroPerksReward,
                    ["visible"] = e.Button.Visible,
                    ["enabled"] = e.Button.Enabled,
                    ["text"] = e.Button.Label?.Text ?? string.Empty,
                    ["x"] = Math.Round(e.LastRect.X, 1),
                    ["y"] = Math.Round(e.LastRect.Y, 1),
                    ["width"] = Math.Round(e.LastRect.Width, 1),
                    ["height"] = Math.Round(e.LastRect.Height, 1)
                });
            }
            return list;
        }

        public static bool TryActivateButton(string missionId)
        {
            if (string.IsNullOrEmpty(missionId)) return false;
            if (_buttons.TryGetValue(missionId, out SkipButtonEntry e)
                && e.Button != null
                && e.Button.Parent != null
                && e.Button.Visible
                && e.Button.Enabled)
            {
                e.Button.Activate();
                return true;
            }
            return false;
        }
    }
}
