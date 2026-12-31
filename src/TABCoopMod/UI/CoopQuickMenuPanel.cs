using System;
using System.Collections.Generic;
using System.Drawing;
using DXVision;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Localization;
using TABCoopMod.Sync;

namespace TABCoopMod.UI
{
    /// <summary>
    /// Compact collapsible top-left HUD menu consolidating low-frequency Co-op toggles
    /// (Resume Countdown, Multi-Faction Ally Alerts) and strictly local pure-visual
    /// performance toggles (Hide Colonists, Reduced Combat VFX, Smart Life Meters,
    /// Hide Unit Rings) into one dropdown list so the top-left HUD stays uncluttered.
    ///
    /// Anchoring (coordinated 1-to-1 with ManualSyncButton &amp; TacticalAdjutantPanel):
    ///  - Co-op (Archon &amp; Multi-Faction): (131, 36), w=120 right after [ManualSync 10..126]
    ///  - Solo Deterministic (PerfOverlay active): (10, 36), w=116
    ///  - Standard Singleplayer: (10, 10), w=116
    /// </summary>
    public static class CoopQuickMenuPanel
    {
        private const int ZToggleBtn = 2147483600;
        private const int ZDropdown = 2147483606;
        private const float PanelWidth = 256f;

        public static bool IsOpen { get; private set; }

        private sealed class ToggleRowEntry
        {
            public string Key;
            public DXObject RowBg;
            public DXTextObject Label;
            public NativeUiToolkit.NativeActionButton PillBtn;
            public Func<bool> IsOn;
            public Func<string> OnText;
            public Func<string> OffText;
            public Func<Color> OnColor;
            public Func<Color> OffColor;
            public Func<float> OnHue;
            public Func<float> OffHue;
            public Action OnToggle;
            public bool? LastState;
            public string LastLabel;
        }

        private static DXObject _parent;
        private static float _lastUnit = -1f;
        private static int _lastLayoutSig = -1;
        private static double _lastRefreshTicks = -1000.0;
        private static string _lastToggleText;
        private static int _lastToggleActiveCount = -1;
        private static bool _lastToggleOpen;

        private static NativeUiToolkit.NativeActionButton _toggleBtn;
        private static DXObject _dropdownBg;
        private static readonly List<DXObject> _dropdownStaticWidgets = new List<DXObject>();
        private static readonly List<ToggleRowEntry> _rows = new List<ToggleRowEntry>();

        public static void Toggle()
        {
            SetOpen(!IsOpen);
        }

        public static void Close()
        {
            SetOpen(false);
        }

        public static void SetOpen(bool open)
        {
            if (IsOpen == open) return;
            IsOpen = open;
            if (IsOpen && TacticalAdjutantPanel.IsDrawerOpen)
                TacticalAdjutantPanel.ToggleDrawer();
            ApplyDropdownVisibility();
            _lastRefreshTicks = -1000.0;
        }

        public static void Reset()
        {
            IsOpen = false;
            Destroy();
            _lastUnit = -1f;
            _lastLayoutSig = -1;
            _lastRefreshTicks = -1000.0;
            _lastToggleText = null;
            _lastToggleActiveCount = -1;
            _lastToggleOpen = false;
        }

        /// <summary>
        /// Layout mode shared with TacticalAdjutantPanel:
        ///   2 = Co-op Multi-Faction, 1 = Co-op Archon, 3 = Solo Deterministic, 0 = Standard Singleplayer.
        /// </summary>
        internal static int ResolveLayoutMode()
        {
            if (CoopSessionManager.IsSessionActive && CoopSessionManager.IsInSyncedLevel)
                return CoopSessionManager.IsMultiFactionActive ? 2 : 1;
            if (LockstepClock.IsDeterministicModeActive)
                return 3;
            return 0;
        }

        internal static void ComputeToggleButtonRect(int layoutMode, float u, out float x, out float y, out float w, out float h)
        {
            h = 26f * u;
            switch (layoutMode)
            {
                case 2: // Co-op Multi-Faction
                case 1: // Co-op Archon
                    x = 131f * u;
                    y = 36f * u;
                    w = 120f * u;
                    break;
                case 3: // Solo Deterministic (PerfOverlay at Y=8..33)
                    x = 10f * u;
                    y = 36f * u;
                    w = 116f * u;
                    break;
                default: // Standard Singleplayer
                    x = 10f * u;
                    y = 10f * u;
                    w = 116f * u;
                    break;
            }
        }

        public static void Tick()
        {
            bool visible = !DXGame.IsInDesigner
                && !LockstepClock.LoadingLevel
                && !GameBridge.IsGameLoading()
                && !GameBridge.IsLevelEnded()
                && (DXGame.Current?.IAIterationInt ?? 0) > 0
                && GameBridge.CurrentLevelState != null;

            if (!visible)
            {
                if (_toggleBtn != null || _dropdownBg != null)
                {
                    IsOpen = false;
                    LockstepClock.EnterVisualVfxContext();
                    try { Destroy(); }
                    finally { LockstepClock.ExitVisualVfxContext(); }
                }
                return;
            }

            if (IsOpen && DXVision.GUI.DXModalScreen.IsInModal)
                Close();

            var grid = DXIsometricGridObject.Current;
            if (grid == null)
            {
                IsOpen = false;
                LockstepClock.EnterVisualVfxContext();
                try { Destroy(); }
                finally { LockstepClock.ExitVisualVfxContext(); }
                return;
            }

            float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
            int layoutMode = ResolveLayoutMode();
            int langSig = Loc.IsChinese ? 1 : 0;
            int layoutSig = (layoutMode << 4) | langSig;
            bool needRebuild = _toggleBtn == null
                || !ReferenceEquals(_parent, grid)
                || Math.Abs(_lastUnit - u) > 0.02f
                || _lastLayoutSig != layoutSig;

            if (needRebuild)
            {
                LockstepClock.EnterVisualVfxContext();
                try
                {
                    Destroy();
                    Build(grid, u, layoutMode, layoutSig);
                }
                finally
                {
                    LockstepClock.ExitVisualVfxContext();
                }
                _lastRefreshTicks = DXHelper_Environment.Ticks;
                return;
            }

            HandleOutsideClick();

            double now = DXHelper_Environment.Ticks;
            if (now - _lastRefreshTicks < 120.0 && now >= _lastRefreshTicks)
                return;
            _lastRefreshTicks = now;

            LockstepClock.EnterVisualVfxContext();
            try
            {
                RefreshVisuals(layoutMode);
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static void HandleOutsideClick()
        {
            if (!IsOpen) return;
            var input = DXInputState.Current;
            var last = DXInputState.Last;
            if (input?.Mouse == null || last?.Mouse == null) return;
            bool leftJustDown = input.Mouse.LeftButtonPressed && !last.Mouse.LeftButtonPressed;
            bool rightJustDown = input.Mouse.RightButtonPressed && !last.Mouse.RightButtonPressed;
            if (!leftJustDown && !rightJustDown) return;

            Point mp = input.Mouse.Position;
            bool overBtn = _toggleBtn != null && _toggleBtn.State.Area.Contains(mp);
            bool overDrop = _dropdownBg != null && _dropdownBg.State.Area.Contains(mp);
            if (!overBtn && !overDrop)
                Close();
        }

        private static void Build(DXObject grid, float u, int layoutMode, int layoutSig)
        {
            LockstepClock.EnterVisualVfxContext();
            try
            {
                _parent = grid;
                _lastUnit = u;
                _lastLayoutSig = layoutSig;
                _lastToggleText = null;
                _lastToggleActiveCount = -1;

                bool isCoop = layoutMode == 1 || layoutMode == 2;
                bool isMultiFaction = layoutMode == 2;

                ComputeToggleButtonRect(layoutMode, u, out float bx, out float by, out float bw, out float bh);
                _toggleBtn = NativeUiToolkit.CreateButton(
                    NativeButtonStyle.BarSmall,
                    bx, by, bw, bh,
                    Math.Max(6.5f, 8.8f * u),
                    BuildToggleLabel(isCoop),
                    NativeUiToolkit.GoldText,
                    () => Toggle(),
                    ZToggleBtn,
                    areaInPixels: true,
                    hueRotation: 0f,
                    colorHue: Color.White,
                    iconCategory: "Interface",
                    iconName: "StarGold",
                    iconTint: NativeUiToolkit.GoldText,
                    iconSizePx: 11f * u);
                grid.AddObject(_toggleBtn);

                // Compute dropdown height dynamically from active sections & rows
                float padX = 8f * u;
                float padY = 7f * u;
                float secH = 18f * u;
                float rowH = 26f * u;
                float rowGap = 3f * u;
                float secGap = 5f * u;

                int coopRows = isCoop ? (isMultiFaction ? 2 : 1) : 0;
                int perfRows = isCoop ? 5 : 4;

                float totalH = padY * 2f;
                if (coopRows > 0)
                    totalH += secH + coopRows * rowH + Math.Max(0, coopRows - 1) * rowGap + secGap;
                totalH += secH + perfRows * rowH + Math.Max(0, perfRows - 1) * rowGap;

                float dropX = bx;
                float dropY = by + bh + 3f * u;
                float dropW = PanelWidth * u;

                _dropdownBg = NativeUiToolkit.CreateCrystalBackdrop(
                    dropX, dropY, dropW, totalH,
                    ZDropdown,
                    areaInPixels: true,
                    tint: Color.FromArgb(245, 138, 178, 160),
                    borderColor: NativeUiToolkit.GoldBorder,
                    borderPx: 1);
                _dropdownBg.MouseClickInteractionEnabled = true;
                _dropdownBg.PixelVisibilityMode = DXObject.TPixelVisibilityMode.ObjectArea;
                grid.AddObject(_dropdownBg);

                float curY = dropY + padY;

                if (isCoop)
                {
                    AddSectionHeader(grid, dropX + padX, curY, dropW - padX * 2f, secH, u, Loc.T("hud.qmenu_sec_coop"));
                    curY += secH;

                    AddToggleRow(
                        grid, "resume_cd", dropX + padX, curY, dropW - padX * 2f, rowH, u,
                        Loc.T("hud.qmenu_resume_cd"),
                        () => CoopSessionManager.ResumeCountdownEnabled,
                        () => Loc.T("hud.qmenu_val_3s"),
                        () => Loc.T("hud.qmenu_val_off"),
                        () => NativeUiToolkit.MintText,
                        () => Color.FromArgb(255, 255, 200, 190),
                        () => 0f,
                        () => -120f,
                        () => CoopSessionManager.ToggleResumeCountdown());
                    curY += rowH + rowGap;

                    if (isMultiFaction)
                    {
                        AddToggleRow(
                            grid, "ally_alerts", dropX + padX, curY, dropW - padX * 2f, rowH, u,
                            Loc.T("hud.qmenu_ally_alerts"),
                            () => LocalPreferencesStore.MuteAllyAlerts,
                            () => Loc.T("hud.qmenu_val_muted"),
                            () => Loc.T("hud.qmenu_val_shown"),
                            () => NativeUiToolkit.MintText,
                            () => NativeUiToolkit.GoldText,
                            () => 0f,
                            () => -28f,
                            () => LocalPreferencesStore.ToggleMuteAllyAlerts());
                        curY += rowH + rowGap;
                    }

                    // Thin brass divider
                    curY += (secGap - rowGap) * 0.5f;
                    var div = new DXObject
                    {
                        Z = ZDropdown + 1,
                        Image = DXImage.FromColor(Color.FromArgb(145, 190, 152, 82)),
                        InheritImageAttributes = false,
                        MouseClickInteractionEnabled = false,
                        PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible
                    };
                    div.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
                    div.State.Area = new RectangleF(dropX + padX, curY, dropW - padX * 2f, Math.Max(1f, 1f * u));
                    grid.AddObject(div);
                    _dropdownStaticWidgets.Add(div);
                    curY += Math.Max(2f, 3f * u);
                }

                AddSectionHeader(grid, dropX + padX, curY, dropW - padX * 2f, secH, u, Loc.T("hud.qmenu_sec_perf"));
                curY += secH;

                AddToggleRow(
                    grid, "toggle_hp", dropX + padX, curY, dropW - padX * 2f, rowH, u,
                    Loc.T("hud.qmenu_toggle_hp"),
                    () => LocalPreferencesStore.ToggleLifeMetersMode,
                    () => Loc.T("hud.qmenu_val_toggle"),
                    () => Loc.T("hud.qmenu_val_hold"),
                    () => NativeUiToolkit.MintText,
                    () => NativeUiToolkit.MutedText,
                    () => 0f,
                    () => -115f,
                    () => LocalPreferencesStore.ToggleToggleLifeMetersMode());
                curY += rowH + rowGap;

                AddToggleRow(
                    grid, "hide_colonists", dropX + padX, curY, dropW - padX * 2f, rowH, u,
                    Loc.T("hud.qmenu_hide_colonists"),
                    () => LocalPreferencesStore.HideCosmeticColonists,
                    () => Loc.T("hud.qmenu_val_on"),
                    () => Loc.T("hud.qmenu_val_off"),
                    () => NativeUiToolkit.MintText,
                    () => NativeUiToolkit.MutedText,
                    () => 0f,
                    () => -115f,
                    () => LocalPreferencesStore.ToggleHideCosmeticColonists());
                curY += rowH + rowGap;

                AddToggleRow(
                    grid, "reduced_vfx", dropX + padX, curY, dropW - padX * 2f, rowH, u,
                    Loc.T("hud.qmenu_reduced_vfx"),
                    () => LocalPreferencesStore.ReducedCombatVfx,
                    () => Loc.T("hud.qmenu_val_on"),
                    () => Loc.T("hud.qmenu_val_off"),
                    () => NativeUiToolkit.MintText,
                    () => NativeUiToolkit.MutedText,
                    () => 0f,
                    () => -115f,
                    () => LocalPreferencesStore.ToggleReducedCombatVfx());
                curY += rowH + rowGap;

                AddToggleRow(
                    grid, "smart_hp", dropX + padX, curY, dropW - padX * 2f, rowH, u,
                    Loc.T("hud.qmenu_smart_hp"),
                    () => LocalPreferencesStore.SmartLifeMeters,
                    () => Loc.T("hud.qmenu_val_on"),
                    () => Loc.T("hud.qmenu_val_off"),
                    () => NativeUiToolkit.MintText,
                    () => NativeUiToolkit.MutedText,
                    () => 0f,
                    () => -115f,
                    () => LocalPreferencesStore.ToggleSmartLifeMeters());
                curY += rowH + rowGap;

                if (isCoop)
                {
                    AddToggleRow(
                        grid, "hide_rings", dropX + padX, curY, dropW - padX * 2f, rowH, u,
                        Loc.T("hud.qmenu_hide_rings"),
                        () => LocalPreferencesStore.HideUnitRings,
                        () => Loc.T("hud.qmenu_val_on"),
                        () => Loc.T("hud.qmenu_val_off"),
                        () => NativeUiToolkit.MintText,
                        () => NativeUiToolkit.MutedText,
                        () => 0f,
                        () => -115f,
                        () => LocalPreferencesStore.ToggleHideUnitRings());
                }

                ApplyDropdownVisibility();
                RefreshVisuals(layoutMode);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CoopQuickMenuPanel] Build failed: {ex.Message}");
                Destroy();
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static void AddSectionHeader(DXObject grid, float x, float y, float w, float h, float u, string text)
        {
            var lbl = NativeUiToolkit.CreateTransparentLabel(
                x, y, w, h,
                Math.Max(6.5f, 8.2f * u),
                FontStyle.Bold,
                NativeUiToolkit.GoldText,
                ContentAlignment.MiddleLeft,
                ZDropdown + 2,
                areaInPixels: true,
                initialText: text);
            grid.AddObject(lbl);
            _dropdownStaticWidgets.Add(lbl);
        }

        private static void AddToggleRow(
            DXObject grid,
            string key,
            float x,
            float y,
            float w,
            float h,
            float u,
            string labelText,
            Func<bool> isOn,
            Func<string> onText,
            Func<string> offText,
            Func<Color> onColor,
            Func<Color> offColor,
            Func<float> onHue,
            Func<float> offHue,
            Action onToggle)
        {
            var rowBg = new DXObject
            {
                Z = ZDropdown + 1,
                Image = DXImage.FromColor(Color.FromArgb(105, 16, 38, 30)),
                InheritImageAttributes = false,
                MouseClickInteractionEnabled = false,
                PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible
            };
            rowBg.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
            rowBg.State.Area = new RectangleF(x, y, w, h);
            grid.AddObject(rowBg);

            float pillW = 72f * u;
            float pillH = 22f * u;
            float labelW = Math.Max(60f * u, w - pillW - 10f * u);

            var lbl = NativeUiToolkit.CreateTransparentLabel(
                x + 6f * u, y, labelW, h,
                Math.Max(6.5f, 8.5f * u),
                FontStyle.Regular,
                NativeUiToolkit.IvoryText,
                ContentAlignment.MiddleLeft,
                ZDropdown + 2,
                areaInPixels: true,
                initialText: labelText);
            grid.AddObject(lbl);

            bool cur = isOn();
            var pill = NativeUiToolkit.CreateButton(
                NativeButtonStyle.BarSmall,
                x + w - pillW - 3f * u, y + (h - pillH) * 0.5f, pillW, pillH,
                Math.Max(6.5f, 8.2f * u),
                cur ? onText() : offText(),
                cur ? onColor() : offColor(),
                () =>
                {
                    onToggle();
                    _lastRefreshTicks = -1000.0;
                },
                ZDropdown + 3,
                areaInPixels: true,
                hueRotation: cur ? onHue() : offHue(),
                colorHue: cur ? Color.White : Color.FromArgb(255, 226, 214, 214));
            grid.AddObject(pill);

            _rows.Add(new ToggleRowEntry
            {
                Key = key,
                RowBg = rowBg,
                Label = lbl,
                PillBtn = pill,
                IsOn = isOn,
                OnText = onText,
                OffText = offText,
                OnColor = onColor,
                OffColor = offColor,
                OnHue = onHue,
                OffHue = offHue,
                OnToggle = onToggle,
                LastState = cur,
                LastLabel = cur ? onText() : offText()
            });
        }

        private static string BuildToggleLabel(bool isCoop)
        {
            int activePerf = LocalPreferencesStore.GetActiveLocalPerfOptCount(includeCoopOnly: isCoop);
            string baseTitle = isCoop ? Loc.T("hud.qmenu_btn_coop") : Loc.T("hud.qmenu_btn_perf");
            string arrow = IsOpen ? "▴" : "▾";
            return activePerf > 0
                ? $"{baseTitle}({activePerf}) {arrow}"
                : $"{baseTitle} {arrow}";
        }

        private static void RefreshVisuals(int layoutMode)
        {
            bool isCoop = layoutMode == 1 || layoutMode == 2;
            int activePerf = LocalPreferencesStore.GetActiveLocalPerfOptCount(includeCoopOnly: isCoop);
            string desiredTitle = BuildToggleLabel(isCoop);

            if (_toggleBtn != null && (!string.Equals(_lastToggleText, desiredTitle, StringComparison.Ordinal)
                || _lastToggleActiveCount != activePerf
                || _lastToggleOpen != IsOpen))
            {
                _lastToggleText = desiredTitle;
                _lastToggleActiveCount = activePerf;
                _lastToggleOpen = IsOpen;
                Color txtCol = IsOpen || activePerf > 0 ? NativeUiToolkit.MintText : NativeUiToolkit.GoldText;
                float hue = IsOpen ? 22f : (activePerf > 0 ? 12f : 0f);
                _toggleBtn.UpdateState(desiredTitle, txtCol, hueRotation: hue, colorHue: Color.White);
            }

            if (!IsOpen) return;

            for (int i = 0; i < _rows.Count; i++)
            {
                var r = _rows[i];
                bool cur = r.IsOn();
                string txt = cur ? r.OnText() : r.OffText();
                if (r.LastState == cur && string.Equals(r.LastLabel, txt, StringComparison.Ordinal))
                    continue;
                r.LastState = cur;
                r.LastLabel = txt;
                r.PillBtn?.UpdateState(
                    txt,
                    cur ? r.OnColor() : r.OffColor(),
                    hueRotation: cur ? r.OnHue() : r.OffHue(),
                    colorHue: cur ? Color.White : Color.FromArgb(255, 226, 214, 214));
            }
        }

        private static void ApplyDropdownVisibility()
        {
            bool show = IsOpen && _dropdownBg != null;
            if (_dropdownBg != null) _dropdownBg.Visible = show;
            for (int i = 0; i < _dropdownStaticWidgets.Count; i++)
            {
                if (_dropdownStaticWidgets[i] != null)
                    _dropdownStaticWidgets[i].Visible = show;
            }
            for (int i = 0; i < _rows.Count; i++)
            {
                var r = _rows[i];
                if (r.RowBg != null) r.RowBg.Visible = show;
                if (r.Label != null) r.Label.Visible = show;
                if (r.PillBtn != null) r.PillBtn.Visible = show;
            }
        }

        private static void Destroy()
        {
            NativeUiToolkit.SafeRemove(ref _toggleBtn);
            NativeUiToolkit.SafeRemove(ref _dropdownBg);
            for (int i = 0; i < _dropdownStaticWidgets.Count; i++)
            {
                var w = _dropdownStaticWidgets[i];
                NativeUiToolkit.SafeRemove(ref w);
            }
            _dropdownStaticWidgets.Clear();
            for (int i = 0; i < _rows.Count; i++)
            {
                var r = _rows[i];
                NativeUiToolkit.SafeRemove(ref r.RowBg);
                NativeUiToolkit.SafeRemove(ref r.Label);
                NativeUiToolkit.SafeRemove(ref r.PillBtn);
            }
            _rows.Clear();
            _parent = null;
        }
    }
}
