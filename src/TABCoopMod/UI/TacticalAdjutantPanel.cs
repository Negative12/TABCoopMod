using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using DXVision;
using TABCoopMod.AI;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Localization;
using TABCoopMod.Patches;
using TABCoopMod.Sync;

namespace TABCoopMod.UI
{
    /// <summary>
    /// Authentic They Are Billions steampunk HUD overlay for the Tactical Adjutant (战术副官):
    /// - Single top-left Master Capsule + [▾] drawer button (auto-anchored at (10,10) in Singleplayer,
    ///   (275,36) in Co-op Archon, (406,36) in Co-op Multi-Faction; auto-hidden in Map Editor &amp; pure Hero stealth).
    /// - Unlimited-cap single-row direct-control squad list (1..8 rows dynamic auto-height, 9+ rows mouse-wheel
    ///   virtual scroll window) + shared 1-row bottom soft-cap/retreat/right-click bar.
    /// - Non-modal [?] 3-tab native grid table handbook (never pauses teammates in multiplayer).
    /// - World-space circular defense sector click/drag sizing (12..36 cells) and per-squad solid/dashed foot rings.
    /// </summary>
    public static class TacticalAdjutantPanel
    {
        private const int ZHud = 2147483602;
        private const int MaxVisibleRows = 8;
        private const int MaxHelpRows = 6;
        private const int MaxHelpCols = 4;

        public static bool IsDrawerOpen { get; private set; }
        public static bool IsHelpOpen { get; private set; }
        public static int ActiveHelpTab { get; private set; } // 0 = Modes, 1 = Units, 2 = Rules

        private static int _rowOffset;
        private static int _lastSelectedClickSquadId;
        private static double _lastSelectedClickWallMs = -10000.0;

        // Interactive battlefield sector click-and-drag state
        private static bool _sectorDragMouseDown;
        private static PointF _sectorDragOriginWorld;
        private static float _sectorDragLiveRadius = TacticalAdjutantManager.DefaultSectorRadius;

        public static bool IsInterceptingSceneLeftMouse =>
            TacticalAdjutantManager.PickingSectorSquadId != 0 || _sectorDragMouseDown;

        private static DXObject _attachedGrid;
        private static DXObject _attachedMiddle;
        private static float _lastUnit = -1f;
        private static int _lastLayoutMode = -1;
        private static int _lastBuiltVisibleRows = -1;
        private static double _lastUiRefreshWallMs = -1000.0;

        // Top-bar capsule widgets
        private static NativeUiToolkit.NativeActionButton _masterCapsuleBtn;
        private static NativeUiToolkit.NativeActionButton _drawerBtn;

        // Main window chrome
        private static readonly List<DXObject> _windowChromeWidgets = new List<DXObject>();
        private static DXObject _winBg;
        private static DXObject _winInnerBg;
        private static DXObject _winBigBar;
        private static DXObject _winBottomTrim;
        private static DXObject _winHeaderIcon;
        private static DXTextObject _winTitleText;
        private static DXObject _winCountBadgeBg;
        private static DXTextObject _winCountBadgeText;
        private static NativeUiToolkit.NativeActionButton _btnHelpToggle;
        private static NativeUiToolkit.NativeActionButton _btnCloseX;

        // View A: Squad Manager widgets
        private static readonly List<DXObject> _viewAWidgets = new List<DXObject>();
        private static NativeUiToolkit.NativeActionButton _btnCreateSquad;
        private static NativeUiToolkit.NativeActionButton _btnEjectSquad;
        private static DXTextObject _lblScrollRange;
        private static NativeUiToolkit.NativeActionButton _btnScrollUp;
        private static NativeUiToolkit.NativeActionButton _btnScrollDown;

        private static DXObject _listBoxBg;
        private static RectangleF _listBoxScreenRect;
        private static readonly DXTextObject[] _colHeaders = new DXTextObject[6];
        private static DXTextObject _emptyListHint;

        private sealed class SquadRowSlot
        {
            public DXObject RowBg;
            public DXObject ColorDot;
            public NativeUiToolkit.NativeActionButton BtnSelectName;
            public NativeUiToolkit.NativeActionButton BtnMode;
            public NativeUiToolkit.NativeActionButton BtnNoise;
            public NativeUiToolkit.NativeActionButton BtnSector;
            public NativeUiToolkit.NativeActionButton BtnBeacon;
            public NativeUiToolkit.NativeActionButton BtnMerge;
            public NativeUiToolkit.NativeActionButton BtnDisband;
            public int BoundSquadId;
        }

        private static readonly SquadRowSlot[] _rowSlots = new SquadRowSlot[MaxVisibleRows];

        // Bottom 1-row context bar
        private static DXTextObject _lblCapSquadTag;
        private static NativeUiToolkit.NativeActionButton _btnCapMinus;
        private static NativeUiToolkit.NativeProgressBar _capBar;
        private static DXTextObject _lblCapValue;
        private static NativeUiToolkit.NativeActionButton _btnCapPlus;
        private static NativeUiToolkit.NativeActionButton _btnSilenceRetreat;
        private static NativeUiToolkit.NativeActionButton _btnPermReleaseChkBox;
        private static DXObject _permReleaseCheckMark;
        private static DXTextObject _lblPermRelease;

        // View B: [?] 3-tab grid handbook widgets
        private static readonly List<DXObject> _viewBWidgets = new List<DXObject>();
        private static readonly NativeUiToolkit.NativeActionButton[] _helpTabBtns = new NativeUiToolkit.NativeActionButton[3];
        private static NativeUiToolkit.NativeActionButton _btnHelpBack;
        private static DXObject _helpTableFrame;
        private static readonly DXObject[] _helpRowBgs = new DXObject[MaxHelpRows + 1];
        private static readonly DXTextObject[,] _helpCells = new DXTextObject[MaxHelpRows + 1, MaxHelpCols];
        private static DXTextObject _helpFooterNote;

        // Toast & hover tip bar
        private static DXObject _toastBg;
        private static DXTextObject _toastLabel;
        private static string _activeToastText;
        private static double _toastExpireWallMs = -1000.0;

        // World-space unit foot rings & circular sector overlay
        private static readonly Dictionary<long, DXImage> _unitRingImageCache = new Dictionary<long, DXImage>();
        private static readonly Dictionary<int, DXImage> _sectorCircleImageCache = new Dictionary<int, DXImage>();
        private static readonly Dictionary<int, DXImage> _dotImageCache = new Dictionary<int, DXImage>();
        private static readonly List<DXObject> _unitRingPool = new List<DXObject>();
        private static int _activeUnitRingCount;
        private static DXObject _worldSectorCircle;
        private static DXTextObject _screenSectorLabel;

        static TacticalAdjutantPanel()
        {
            TacticalAdjutantManager.OnToastMessage += ShowToast;
        }

        public static void ToggleDrawer()
        {
            if (!TacticalAdjutantManager.IsAvailableInCurrentLevel())
                return;
            IsDrawerOpen = !IsDrawerOpen;
            if (!IsDrawerOpen)
            {
                IsHelpOpen = false;
                TacticalAdjutantManager.PickingSectorSquadId = 0;
                _sectorDragMouseDown = false;
            }
            _lastUiRefreshWallMs = -1000.0;
        }

        public static void ShowToast(string msg)
        {
            if (string.IsNullOrEmpty(msg)) return;
            _activeToastText = msg;
            _toastExpireWallMs = DXHelper_Environment.Ticks + 3000.0;
            _lastUiRefreshWallMs = -1000.0;
        }

        public static void Reset()
        {
            IsDrawerOpen = false;
            IsHelpOpen = false;
            ActiveHelpTab = 0;
            _rowOffset = 0;
            _sectorDragMouseDown = false;
            _activeToastText = null;
            _toastExpireWallMs = -1000.0;
            DestroyUi();
            DestroyWorldOverlays();
        }

        private static int ResolveLayoutMode()
        {
            if (CoopSessionManager.IsMultiFactionActive) return 2;
            if (CoopSessionManager.IsSessionActive) return 1;
            if (LockstepClock.IsDeterministicModeActive) return 3;
            return 0; // Pure Singleplayer -> top-left (10, 10)
        }

        private static void ComputeAnchorPosition(int layoutMode, float u, out float capX, out float capY, out float winX, out float winY)
        {
            switch (layoutMode)
            {
                case 2: // Multi-Faction: right after [F9], [Countdown], [AllyAlerts]
                    capX = 406f * u;
                    capY = 36f * u;
                    winX = 10f * u;
                    winY = 66f * u;
                    break;
                case 1: // Co-op Archon: right after [F9], [Countdown]
                    capX = 275f * u;
                    capY = 36f * u;
                    winX = 10f * u;
                    winY = 66f * u;
                    break;
                case 3: // Solo deterministic test mode (PerfOverlay visible at Y=8..33)
                    capX = 10f * u;
                    capY = 36f * u;
                    winX = 10f * u;
                    winY = 66f * u;
                    break;
                default: // Standard Singleplayer -> flush top-left (10, 10)
                    capX = 10f * u;
                    capY = 10f * u;
                    winX = 10f * u;
                    winY = 40f * u;
                    break;
            }
        }

        public static void Tick()
        {
            if (!TacticalAdjutantManager.IsAvailableInCurrentLevel())
            {
                if (_attachedGrid != null || _attachedMiddle != null)
                {
                    DestroyUi();
                    DestroyWorldOverlays();
                }
                return;
            }

            var grid = DXIsometricGridObject.Current;
            var middle = grid?.IsometricMiddle;
            if (grid == null)
            {
                DestroyUi();
                DestroyWorldOverlays();
                return;
            }

            float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
            int layoutMode = ResolveLayoutMode();
            int squadCount = TacticalAdjutantManager.Squads.Count;
            int desiredVisibleRows = Math.Max(1, Math.Min(MaxVisibleRows, squadCount));

            bool needRebuild = !ReferenceEquals(_attachedGrid, grid)
                || Math.Abs(_lastUnit - u) > 0.02f
                || _lastLayoutMode != layoutMode
                || _lastBuiltVisibleRows != desiredVisibleRows
                || _masterCapsuleBtn == null;

            LockstepClock.EnterVisualVfxContext();
            try
            {
                if (needRebuild)
                {
                    DestroyUi();
                    BuildUi(grid, u, layoutMode, desiredVisibleRows);
                }

                HandleMouseInteractions(u);

                double nowWall = DXHelper_Environment.Ticks;
                if (needRebuild || nowWall - _lastUiRefreshWallMs >= 120.0 || nowWall < _lastUiRefreshWallMs)
                {
                    _lastUiRefreshWallMs = nowWall;
                    RefreshUiContent(u);
                }

                UpdateWorldOverlays(grid, middle, u);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[TacticalAdjutantPanel] Tick error: {ex.Message}");
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static void ClampRowOffset()
        {
            int maxOff = Math.Max(0, TacticalAdjutantManager.Squads.Count - MaxVisibleRows);
            if (_rowOffset > maxOff) _rowOffset = maxOff;
            if (_rowOffset < 0) _rowOffset = 0;
        }

        private static void HandleMouseInteractions(float u)
        {
            var input = DXInputState.Current;
            var lastInput = DXInputState.Last;
            if (input?.Mouse == null || lastInput?.Mouse == null) return;

            Point mp = input.Mouse.Position;
            bool rightJustDown = input.Mouse.RightButtonPressed && !lastInput.Mouse.RightButtonPressed;
            bool leftDown = input.Mouse.LeftButtonPressed;
            bool leftWasDown = lastInput.Mouse.LeftButtonPressed;
            bool leftJustDown = leftDown && !leftWasDown;
            bool leftJustReleased = !leftDown && leftWasDown;
            float wheel = input.Mouse.Wheel;

            // 1. Right-click on Master Capsule toggles drawer
            if (rightJustDown && _masterCapsuleBtn != null && _masterCapsuleBtn.State.Area.Contains(mp))
            {
                ToggleDrawer();
                return;
            }

            // 2. Active battlefield sector click-and-drag placement (12..36 cells)
            int pickSqId = TacticalAdjutantManager.PickingSectorSquadId;
            if (pickSqId != 0)
            {
                if (rightJustDown)
                {
                    TacticalAdjutantManager.PickingSectorSquadId = 0;
                    _sectorDragMouseDown = false;
                    _lastUiRefreshWallMs = -1000.0;
                    return;
                }

                bool overOurPanel = (IsDrawerOpen && _winBg != null && _winBg.State.Area.Contains(mp))
                    || (_masterCapsuleBtn != null && _masterCapsuleBtn.State.Area.Contains(mp))
                    || (_drawerBtn != null && _drawerBtn.State.Area.Contains(mp));

                if (!overOurPanel && GameBridge.TryGetMouseWorldPosition(out PointF mouseWorld, out _) && mouseWorld != PointF.Empty)
                {
                    if (leftJustDown)
                    {
                        _sectorDragMouseDown = true;
                        _sectorDragOriginWorld = mouseWorld;
                        _sectorDragLiveRadius = TacticalAdjutantManager.DefaultSectorRadius;
                    }
                    else if (_sectorDragMouseDown && leftDown)
                    {
                        float dx = mouseWorld.X - _sectorDragOriginWorld.X;
                        float dy = mouseWorld.Y - _sectorDragOriginWorld.Y;
                        float d = (float)Math.Sqrt(dx * dx + dy * dy);
                        _sectorDragLiveRadius = d < 3.0f
                            ? TacticalAdjutantManager.DefaultSectorRadius
                            : Math.Max(TacticalAdjutantManager.MinSectorRadius, Math.Min(TacticalAdjutantManager.MaxSectorRadius, (float)Math.Round(d)));
                    }
                    else if (_sectorDragMouseDown && leftJustReleased)
                    {
                        float dx = mouseWorld.X - _sectorDragOriginWorld.X;
                        float dy = mouseWorld.Y - _sectorDragOriginWorld.Y;
                        float d = (float)Math.Sqrt(dx * dx + dy * dy);
                        float finalR = d < 3.0f
                            ? TacticalAdjutantManager.DefaultSectorRadius
                            : Math.Max(TacticalAdjutantManager.MinSectorRadius, Math.Min(TacticalAdjutantManager.MaxSectorRadius, (float)Math.Round(d)));
                        _sectorDragMouseDown = false;
                        TacticalAdjutantManager.AssignSquadSector(pickSqId, _sectorDragOriginWorld, finalR);
                        _lastUiRefreshWallMs = -1000.0;
                        return;
                    }
                }
            }

            if (!IsDrawerOpen || IsHelpOpen) return;

            // 3. Per-row right-click & wheel shortcuts (mode quick-pause, sector preset cycle, sector wheel +-2)
            for (int r = 0; r < MaxVisibleRows; r++)
            {
                SquadRowSlot slot = _rowSlots[r];
                if (slot == null || slot.BoundSquadId == 0 || slot.RowBg == null || !slot.RowBg.Visible)
                    continue;

                if (rightJustDown && slot.BtnMode != null && slot.BtnMode.State.Area.Contains(mp))
                {
                    TacticalAdjutantManager.ToggleSquadPause(slot.BoundSquadId);
                    _lastUiRefreshWallMs = -1000.0;
                    return;
                }

                if (slot.BtnSector != null && slot.BtnSector.State.Area.Contains(mp))
                {
                    if (rightJustDown)
                    {
                        TacticalAdjutantManager.CycleSquadSectorPresetRadius(slot.BoundSquadId);
                        _lastUiRefreshWallMs = -1000.0;
                        return;
                    }
                    if (Math.Abs(wheel) > 0.01f)
                    {
                        TacticalAdjutantManager.AdjustSquadSectorRadius(slot.BoundSquadId, wheel > 0f ? 2f : -2f);
                        input.Mouse.Wheel = 0f; // Consume wheel so camera doesn't zoom!
                        _lastUiRefreshWallMs = -1000.0;
                        return;
                    }
                }
            }

            // 4. Virtual list mouse-wheel scrolling when squads.Count > 8
            if (Math.Abs(wheel) > 0.01f && TacticalAdjutantManager.Squads.Count > MaxVisibleRows && _listBoxScreenRect.Contains(mp))
            {
                _rowOffset += wheel < 0f ? 1 : -1;
                ClampRowOffset();
                input.Mouse.Wheel = 0f;
                _lastUiRefreshWallMs = -1000.0;
            }
        }

        private static void BuildUi(DXObject grid, float u, int layoutMode, int visibleRows)
        {
            _attachedGrid = grid;
            _lastUnit = u;
            _lastLayoutMode = layoutMode;
            _lastBuiltVisibleRows = visibleRows;

            ComputeAnchorPosition(layoutMode, u, out float capX, out float capY, out float winX, out float winY);

            // 1. Master Capsule + [▾] Drawer Button
            float capW = 180f * u;
            float capH = 26f * u;
            _masterCapsuleBtn = NativeUiToolkit.CreateButton(
                NativeButtonStyle.BarSmall,
                capX, capY, capW, capH,
                Math.Max(8f, 8.8f * u),
                Loc.T("adj.capsule_idle"),
                NativeUiToolkit.MintText,
                () =>
                {
                    if (TacticalAdjutantManager.Squads.Count == 0)
                    {
                        ToggleDrawer();
                    }
                    else
                    {
                        TacticalAdjutantManager.ToggleMasterPaused();
                        _lastUiRefreshWallMs = -1000.0;
                    }
                },
                ZHud,
                areaInPixels: true,
                iconCategory: "Icons",
                iconName: "CustomCommandGear",
                iconSizePx: 14f * u);
            grid.AddObject(_masterCapsuleBtn);

            _drawerBtn = NativeUiToolkit.CreateButton(
                NativeButtonStyle.SquareSmall,
                capX + capW + 3f * u, capY, 26f * u, capH,
                Math.Max(8f, 9f * u),
                "▾",
                NativeUiToolkit.GoldText,
                ToggleDrawer,
                ZHud,
                areaInPixels: true);
            grid.AddObject(_drawerBtn);

            // 2. Main Window Chrome (Dynamic height matching visibleRows in View A, or fixed 6-row table height in View B)
            float winW = 588f * u;
            float rowH = 29f * u;
            float hdrH = 38f * u;
            float toolbarH = 30f * u;
            float tableHdrH = 22f * u;
            float listBodyH = visibleRows * rowH;
            float bottomBarH = 32f * u;
            float viewAH = hdrH + 8f * u + toolbarH + 5f * u + tableHdrH + listBodyH + 8f * u + bottomBarH + 12f * u;

            _winBg = Register(grid, _windowChromeWidgets, NativeUiToolkit.CreateCrystalBackdrop(
                winX, winY, winW, viewAH, ZHud + 2, areaInPixels: true,
                tint: NativeUiToolkit.CrystalPanelTint,
                borderColor: NativeUiToolkit.GoldBorder,
                borderPx: 2));
            _winBg.MouseClickInteractionEnabled = true;

            _winInnerBg = Register(grid, _windowChromeWidgets, NativeUiToolkit.CreateSprite(
                winX + 4f * u, winY + hdrH, winW - 8f * u, viewAH - hdrH - 6f * u,
                "Tiles", "SF_GreenCristal", ZHud + 3, areaInPixels: true,
                colorHue: Color.FromArgb(225, 22, 54, 42),
                fallbackBg: Color.FromArgb(228, 8, 22, 17)));

            _winBigBar = Register(grid, _windowChromeWidgets, NativeUiToolkit.CreateSprite(
                winX - 2f * u, winY - 2f * u, winW + 4f * u, hdrH,
                "Interface", "WindowBigBar", ZHud + 4, areaInPixels: true,
                fallbackBg: Color.FromArgb(245, 58, 42, 20),
                fallbackBorder: NativeUiToolkit.GoldBorder,
                fallbackBorderPx: 1));

            _winHeaderIcon = Register(grid, _windowChromeWidgets, NativeUiToolkit.CreateSprite(
                winX + 12f * u, winY + 9f * u, 18f * u, 18f * u,
                "Icons", "IconMilitary", ZHud + 5, areaInPixels: true));

            _winTitleText = Register(grid, _windowChromeWidgets, NativeUiToolkit.CreateTransparentLabel(
                winX + 34f * u, winY + 5f * u, 260f * u, 26f * u,
                Math.Max(9.5f, 10.5f * u), FontStyle.Bold, NativeUiToolkit.GoldText,
                ContentAlignment.MiddleLeft, ZHud + 5, areaInPixels: true,
                Loc.T("adj.win_title")));

            _winCountBadgeBg = Register(grid, _windowChromeWidgets, NativeUiToolkit.CreateCrystalBackdrop(
                winX + 240f * u, winY + 8f * u, 114f * u, 20f * u, ZHud + 5, areaInPixels: true,
                tint: NativeUiToolkit.CrystalRowTint, borderColor: NativeUiToolkit.BrassBorder, borderPx: 1));
            _winCountBadgeText = Register(grid, _windowChromeWidgets, NativeUiToolkit.CreateTransparentLabel(
                winX + 242f * u, winY + 8f * u, 110f * u, 20f * u,
                Math.Max(8f, 8.6f * u), FontStyle.Bold, NativeUiToolkit.MintText,
                ContentAlignment.MiddleCenter, ZHud + 6, areaInPixels: true, ""));

            _btnHelpToggle = Register(grid, _windowChromeWidgets, NativeUiToolkit.CreateButton(
                NativeButtonStyle.SquareSmall,
                winX + winW - 60f * u, winY + 6f * u, 24f * u, 24f * u,
                Math.Max(8.5f, 9.5f * u), "?", NativeUiToolkit.GoldText,
                () =>
                {
                    IsHelpOpen = !IsHelpOpen;
                    _lastUiRefreshWallMs = -1000.0;
                },
                ZHud + 6, areaInPixels: true));

            _btnCloseX = Register(grid, _windowChromeWidgets, NativeUiToolkit.CreateButton(
                NativeButtonStyle.SquareSmall,
                winX + winW - 32f * u, winY + 6f * u, 24f * u, 24f * u,
                Math.Max(8.5f, 9.2f * u), "✕", NativeUiToolkit.IvoryText,
                () =>
                {
                    IsDrawerOpen = false;
                    IsHelpOpen = false;
                    TacticalAdjutantManager.PickingSectorSquadId = 0;
                    _lastUiRefreshWallMs = -1000.0;
                },
                ZHud + 6, areaInPixels: true));

            _winBottomTrim = Register(grid, _windowChromeWidgets, NativeUiToolkit.CreateSprite(
                winX + winW * 0.12f, winY + viewAH - 6f * u, winW * 0.76f, 10f * u,
                "Interface", "WindowSmallBorderBottom", ZHud + 5, areaInPixels: true));

            // 3. View A: Toolbar + Single-Row Direct-Control Table + Bottom Context Bar
            float padX = winX + 10f * u;
            float innerW = winW - 20f * u;
            float curY = winY + hdrH + 6f * u;

            _btnCreateSquad = Register(grid, _viewAWidgets, NativeUiToolkit.CreateButton(
                NativeButtonStyle.BarSmall,
                padX, curY, 158f * u, 26f * u,
                Math.Max(8f, 8.8f * u), Loc.T("adj.btn_create"), NativeUiToolkit.MintText,
                () =>
                {
                    TacticalAdjutantManager.CreateSquadFromSelection(AdjutantSquadMode.SemiAuto);
                    _rowOffset = Math.Max(0, TacticalAdjutantManager.Squads.Count - MaxVisibleRows);
                    _lastUiRefreshWallMs = -1000.0;
                },
                ZHud + 6, areaInPixels: true,
                iconCategory: "Icons", iconName: "IconPlus", iconSizePx: 12f * u));

            _btnEjectSquad = Register(grid, _viewAWidgets, NativeUiToolkit.CreateButton(
                NativeButtonStyle.RectangularSmall,
                padX + 164f * u, curY + 1f * u, 96f * u, 24f * u,
                Math.Max(8f, 8.5f * u), Loc.T("adj.btn_eject"), NativeUiToolkit.IvoryText,
                () =>
                {
                    TacticalAdjutantManager.EjectSelectionOrSelectedSquad();
                    ClampRowOffset();
                    _lastUiRefreshWallMs = -1000.0;
                },
                ZHud + 6, areaInPixels: true,
                iconCategory: "Icons", iconName: "IconMinus", iconSizePx: 11f * u));

            // Right-side virtual scroll pager (auto-shown when > 8 squads)
            _lblScrollRange = Register(grid, _viewAWidgets, NativeUiToolkit.CreateTransparentLabel(
                padX + innerW - 156f * u, curY + 2f * u, 102f * u, 22f * u,
                Math.Max(8f, 8.4f * u), FontStyle.Bold, NativeUiToolkit.GoldText,
                ContentAlignment.MiddleRight, ZHud + 6, areaInPixels: true, ""));

            _btnScrollUp = Register(grid, _viewAWidgets, NativeUiToolkit.CreateButton(
                NativeButtonStyle.SquareSmall,
                padX + innerW - 50f * u, curY + 1f * u, 23f * u, 23f * u,
                Math.Max(8f, 8.5f * u), "▲", NativeUiToolkit.GoldText,
                () => { _rowOffset--; ClampRowOffset(); _lastUiRefreshWallMs = -1000.0; },
                ZHud + 6, areaInPixels: true));

            _btnScrollDown = Register(grid, _viewAWidgets, NativeUiToolkit.CreateButton(
                NativeButtonStyle.SquareSmall,
                padX + innerW - 24f * u, curY + 1f * u, 23f * u, 23f * u,
                Math.Max(8f, 8.5f * u), "▼", NativeUiToolkit.GoldText,
                () => { _rowOffset++; ClampRowOffset(); _lastUiRefreshWallMs = -1000.0; },
                ZHud + 6, areaInPixels: true));

            curY += toolbarH + 4f * u;

            // Squad list table frame & column headers
            float listTotalH = tableHdrH + listBodyH + 4f * u;
            _listBoxScreenRect = new RectangleF(padX, curY, innerW, listTotalH);
            _listBoxBg = Register(grid, _viewAWidgets, NativeUiToolkit.CreateCrystalBackdrop(
                padX, curY, innerW, listTotalH, ZHud + 4, areaInPixels: true,
                tint: Color.FromArgb(245, 16, 36, 28),
                borderColor: NativeUiToolkit.BrassBorder,
                borderPx: 1));

            // Column X offsets & widths inside innerW (568 * u)
            float[] colX = { padX + 6f * u, padX + 180f * u, padX + 272f * u, padX + 344f * u, padX + 432f * u, padX + 492f * u };
            float[] colW = { 170f * u,      88f * u,         68f * u,         84f * u,         56f * u,         70f * u };
            string[] hdrKeys = { "adj.col_name", "adj.col_mode", "adj.col_noise", "adj.col_sector", "adj.col_beacon", "adj.col_ops" };

            for (int c = 0; c < 6; c++)
            {
                _colHeaders[c] = Register(grid, _viewAWidgets, NativeUiToolkit.CreateTransparentLabel(
                    colX[c], curY + 1f * u, colW[c], tableHdrH,
                    Math.Max(7.8f, 8.2f * u), FontStyle.Bold, NativeUiToolkit.GoldText,
                    c == 0 ? ContentAlignment.MiddleLeft : (c == 5 ? ContentAlignment.MiddleRight : ContentAlignment.MiddleCenter),
                    ZHud + 5, areaInPixels: true, Loc.T(hdrKeys[c])));
            }

            float rowsStartY = curY + tableHdrH + 1f * u;
            _emptyListHint = Register(grid, _viewAWidgets, NativeUiToolkit.CreateTransparentLabel(
                padX + 8f * u, rowsStartY, innerW - 16f * u, rowH,
                Math.Max(8f, 8.6f * u), FontStyle.Regular, NativeUiToolkit.MutedText,
                ContentAlignment.MiddleCenter, ZHud + 6, areaInPixels: true,
                Loc.T("adj.empty_hint")));

            for (int r = 0; r < MaxVisibleRows; r++)
            {
                int slotIdx = r;
                float ry = rowsStartY + r * rowH;
                var slot = new SquadRowSlot();
                _rowSlots[r] = slot;

                slot.RowBg = Register(grid, _viewAWidgets, NativeUiToolkit.CreateCrystalBackdrop(
                    padX + 2f * u, ry, innerW - 4f * u, rowH - 2f * u, ZHud + 5, areaInPixels: true,
                    tint: (r % 2 == 0) ? Color.FromArgb(220, 22, 48, 38) : Color.FromArgb(220, 14, 34, 27),
                    borderColor: NativeUiToolkit.DimBrassBorder,
                    borderPx: 1));

                slot.ColorDot = Register(grid, _viewAWidgets, new DXObject
                {
                    Z = ZHud + 7,
                    InheritImageAttributes = false,
                    MouseClickInteractionEnabled = false,
                    PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible
                });
                slot.ColorDot.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
                slot.ColorDot.State.Area = new RectangleF(colX[0] + 4f * u, ry + 9f * u, 9f * u, 9f * u);

                slot.BtnSelectName = Register(grid, _viewAWidgets, NativeUiToolkit.CreateButton(
                    NativeButtonStyle.RectangularSmall,
                    colX[0] + 16f * u, ry + 2f * u, colW[0] - 18f * u, 23f * u,
                    Math.Max(8f, 8.4f * u), "", NativeUiToolkit.GoldText,
                    () => OnRowSelectClicked(slotIdx),
                    ZHud + 6, areaInPixels: true));
                if (slot.BtnSelectName.Label != null)
                    slot.BtnSelectName.Label.TextRenderer.TextAlign = ContentAlignment.MiddleLeft;

                slot.BtnMode = Register(grid, _viewAWidgets, NativeUiToolkit.CreateButton(
                    NativeButtonStyle.BarSmall,
                    colX[1], ry + 1.5f * u, colW[1], 24f * u,
                    Math.Max(7.8f, 8.3f * u), "", NativeUiToolkit.MintText,
                    () =>
                    {
                        int id = _rowSlots[slotIdx]?.BoundSquadId ?? 0;
                        if (id != 0) { TacticalAdjutantManager.CycleSquadMode(id); _lastUiRefreshWallMs = -1000.0; }
                    },
                    ZHud + 6, areaInPixels: true,
                    iconCategory: "Icons", iconName: "IconPatrol", iconSizePx: 11f * u));

                slot.BtnNoise = Register(grid, _viewAWidgets, NativeUiToolkit.CreateButton(
                    NativeButtonStyle.RectangularSmall,
                    colX[2], ry + 2f * u, colW[2], 23f * u,
                    Math.Max(7.8f, 8.2f * u), "", NativeUiToolkit.IvoryText,
                    () =>
                    {
                        int id = _rowSlots[slotIdx]?.BoundSquadId ?? 0;
                        if (id != 0) { TacticalAdjutantManager.ToggleSquadWeaponsFree(id); _lastUiRefreshWallMs = -1000.0; }
                    },
                    ZHud + 6, areaInPixels: true));

                slot.BtnSector = Register(grid, _viewAWidgets, NativeUiToolkit.CreateButton(
                    NativeButtonStyle.RectangularSmall,
                    colX[3], ry + 2f * u, colW[3], 23f * u,
                    Math.Max(7.8f, 8.1f * u), "", NativeUiToolkit.IvoryText,
                    () => OnRowSectorClicked(slotIdx),
                    ZHud + 6, areaInPixels: true));

                slot.BtnBeacon = Register(grid, _viewAWidgets, NativeUiToolkit.CreateButton(
                    NativeButtonStyle.RectangularSmall,
                    colX[4], ry + 2f * u, colW[4], 23f * u,
                    Math.Max(7.8f, 8.1f * u), "", NativeUiToolkit.IvoryText,
                    () =>
                    {
                        int id = _rowSlots[slotIdx]?.BoundSquadId ?? 0;
                        if (id != 0) { TacticalAdjutantManager.ToggleSquadAutoAccept(id); _lastUiRefreshWallMs = -1000.0; }
                    },
                    ZHud + 6, areaInPixels: true));

                slot.BtnMerge = Register(grid, _viewAWidgets, NativeUiToolkit.CreateButton(
                    NativeButtonStyle.RectangularSmall,
                    colX[5], ry + 2f * u, 42f * u, 23f * u,
                    Math.Max(7.8f, 8.1f * u), Loc.T("adj.btn_merge_short"), NativeUiToolkit.MintText,
                    () =>
                    {
                        int id = _rowSlots[slotIdx]?.BoundSquadId ?? 0;
                        if (id != 0) { TacticalAdjutantManager.MergeSelectionIntoSquad(id); _lastUiRefreshWallMs = -1000.0; }
                    },
                    ZHud + 6, areaInPixels: true));

                slot.BtnDisband = Register(grid, _viewAWidgets, NativeUiToolkit.CreateButton(
                    NativeButtonStyle.SquareSmall,
                    colX[5] + 45f * u, ry + 2f * u, 23f * u, 23f * u,
                    Math.Max(7.8f, 8.2f * u), "✕", NativeUiToolkit.WarnText,
                    () =>
                    {
                        int id = _rowSlots[slotIdx]?.BoundSquadId ?? 0;
                        if (id != 0) { TacticalAdjutantManager.DisbandSquad(id); ClampRowOffset(); _lastUiRefreshWallMs = -1000.0; }
                    },
                    ZHud + 6, areaInPixels: true));
            }

            // Bottom 1-row shared context bar
            float botY = curY + listTotalH + 6f * u;
            _lblCapSquadTag = Register(grid, _viewAWidgets, NativeUiToolkit.CreateTransparentLabel(
                padX, botY + 2f * u, 108f * u, 22f * u,
                Math.Max(7.8f, 8.3f * u), FontStyle.Bold, NativeUiToolkit.GoldText,
                ContentAlignment.MiddleLeft, ZHud + 6, areaInPixels: true, ""));

            _btnCapMinus = Register(grid, _viewAWidgets, NativeUiToolkit.CreateButton(
                NativeButtonStyle.SquareSmall,
                padX + 110f * u, botY + 1f * u, 22f * u, 22f * u,
                Math.Max(8f, 8.8f * u), "-", NativeUiToolkit.IvoryText,
                () =>
                {
                    if (TacticalAdjutantManager.SelectedSquadId != 0)
                    {
                        TacticalAdjutantManager.AdjustSquadSoftCap(TacticalAdjutantManager.SelectedSquadId, -1);
                        _lastUiRefreshWallMs = -1000.0;
                    }
                },
                ZHud + 6, areaInPixels: true));

            _capBar = NativeUiToolkit.CreateProgressBar(padX + 135f * u, botY + 3f * u, 88f * u, 18f * u, ZHud + 6, areaInPixels: true);
            if (_capBar.Frame != null) Register(grid, _viewAWidgets, _capBar.Frame);
            if (_capBar.Fill != null) Register(grid, _viewAWidgets, _capBar.Fill);

            _lblCapValue = Register(grid, _viewAWidgets, NativeUiToolkit.CreateTransparentLabel(
                padX + 135f * u, botY + 2f * u, 88f * u, 20f * u,
                Math.Max(7.8f, 8.2f * u), FontStyle.Bold, NativeUiToolkit.IvoryText,
                ContentAlignment.MiddleCenter, ZHud + 8, areaInPixels: true, ""));

            _btnCapPlus = Register(grid, _viewAWidgets, NativeUiToolkit.CreateButton(
                NativeButtonStyle.SquareSmall,
                padX + 226f * u, botY + 1f * u, 22f * u, 22f * u,
                Math.Max(8f, 8.8f * u), "+", NativeUiToolkit.IvoryText,
                () =>
                {
                    if (TacticalAdjutantManager.SelectedSquadId != 0)
                    {
                        TacticalAdjutantManager.AdjustSquadSoftCap(TacticalAdjutantManager.SelectedSquadId, +1);
                        _lastUiRefreshWallMs = -1000.0;
                    }
                },
                ZHud + 6, areaInPixels: true));

            _btnSilenceRetreat = Register(grid, _viewAWidgets, NativeUiToolkit.CreateButton(
                NativeButtonStyle.RectangularSmall,
                padX + 256f * u, botY + 1f * u, 86f * u, 23f * u,
                Math.Max(7.8f, 8.2f * u), Loc.T("adj.btn_silence_retreat"), NativeUiToolkit.GoldText,
                () =>
                {
                    if (TacticalAdjutantManager.SelectedSquadId != 0)
                    {
                        TacticalAdjutantManager.TriggerSilenceRetreat(TacticalAdjutantManager.SelectedSquadId);
                        _lastUiRefreshWallMs = -1000.0;
                    }
                },
                ZHud + 6, areaInPixels: true,
                iconCategory: "Icons", iconName: "IconBack", iconSizePx: 11f * u));

            // Right-click permanent release checkbox
            float chkX = padX + innerW - 144f * u;
            _btnPermReleaseChkBox = Register(grid, _viewAWidgets, NativeUiToolkit.CreateButton(
                NativeButtonStyle.SquareSmall,
                chkX, botY + 2f * u, 20f * u, 20f * u,
                8f, "", NativeUiToolkit.MintText,
                () =>
                {
                    LocalPreferencesStore.ToggleAdjutantPermanentReleaseOnRightClick();
                    _lastUiRefreshWallMs = -1000.0;
                },
                ZHud + 6, areaInPixels: true));

            _permReleaseCheckMark = Register(grid, _viewAWidgets, NativeUiToolkit.CreateSprite(
                chkX + 3f * u, botY + 5f * u, 14f * u, 14f * u,
                "Interface", "CheckMark", ZHud + 7, areaInPixels: true,
                fallbackBg: Color.FromArgb(240, 92, 232, 139)));

            _lblPermRelease = Register(grid, _viewAWidgets, NativeUiToolkit.CreateTransparentLabel(
                chkX + 24f * u, botY + 1f * u, 120f * u, 22f * u,
                Math.Max(7.8f, 8.2f * u), FontStyle.Regular, NativeUiToolkit.IvoryText,
                ContentAlignment.MiddleLeft, ZHud + 6, areaInPixels: true,
                Loc.T("adj.chk_perm_release")));

            // 4. View B: [?] 3-Tab Native Grid Table Handbook (Zero modal pause!)
            float hTabY = winY + hdrH + 6f * u;
            float hTabW = 148f * u;
            string[] hTabKeys = { "adj.htab_modes", "adj.htab_units", "adj.htab_rules" };
            for (int t = 0; t < 3; t++)
            {
                int tabIdx = t;
                _helpTabBtns[t] = Register(grid, _viewBWidgets, NativeUiToolkit.CreateButton(
                    NativeButtonStyle.BarSmall,
                    padX + t * (hTabW + 5f * u), hTabY, hTabW, 26f * u,
                    Math.Max(7.8f, 8.4f * u), Loc.T(hTabKeys[t]), NativeUiToolkit.GoldText,
                    () => { ActiveHelpTab = tabIdx; _lastUiRefreshWallMs = -1000.0; },
                    ZHud + 6, areaInPixels: true));
            }

            _btnHelpBack = Register(grid, _viewBWidgets, NativeUiToolkit.CreateButton(
                NativeButtonStyle.RectangularSmall,
                padX + innerW - 86f * u, hTabY + 1f * u, 86f * u, 24f * u,
                Math.Max(7.8f, 8.3f * u), Loc.T("adj.btn_back_list"), NativeUiToolkit.IvoryText,
                () => { IsHelpOpen = false; _lastUiRefreshWallMs = -1000.0; },
                ZHud + 6, areaInPixels: true,
                iconCategory: "Icons", iconName: "IconBack", iconSizePx: 11f * u));

            float hTableY = hTabY + 32f * u;
            float hHeaderRowH = 24f * u;
            float hDataRowH = 38f * u;
            float hTableTotalH = hHeaderRowH + MaxHelpRows * hDataRowH + 2f * u;

            _helpTableFrame = Register(grid, _viewBWidgets, NativeUiToolkit.CreateCrystalBackdrop(
                padX, hTableY, innerW, hTableTotalH, ZHud + 4, areaInPixels: true,
                tint: Color.FromArgb(245, 14, 34, 27),
                borderColor: NativeUiToolkit.GoldBorder,
                borderPx: 1));

            for (int r = 0; r <= MaxHelpRows; r++)
            {
                float ry = r == 0 ? hTableY + 1f * u : hTableY + hHeaderRowH + (r - 1) * hDataRowH;
                float rh = r == 0 ? hHeaderRowH - 1f * u : hDataRowH - 1f * u;
                Color rowTint = r == 0
                    ? Color.FromArgb(245, 52, 42, 22)
                    : ((r % 2 == 1) ? Color.FromArgb(220, 22, 48, 38) : Color.FromArgb(220, 14, 32, 25));

                _helpRowBgs[r] = Register(grid, _viewBWidgets, NativeUiToolkit.CreateCrystalBackdrop(
                    padX + 1f * u, ry, innerW - 2f * u, rh, ZHud + 5, areaInPixels: true,
                    tint: rowTint, borderColor: NativeUiToolkit.DimBrassBorder, borderPx: 1));

                for (int c = 0; c < MaxHelpCols; c++)
                {
                    _helpCells[r, c] = Register(grid, _viewBWidgets, NativeUiToolkit.CreateTransparentLabel(
                        padX + 4f * u, ry, 100f * u, rh,
                        Math.Max(7.4f, (r == 0 ? 8.2f : 7.8f) * u),
                        r == 0 || c == 0 ? FontStyle.Bold : FontStyle.Regular,
                        r == 0 ? NativeUiToolkit.GoldText : (c == 0 ? NativeUiToolkit.MintText : NativeUiToolkit.IvoryText),
                        ContentAlignment.MiddleLeft,
                        ZHud + 6, areaInPixels: true, ""));
                }
            }

            _helpFooterNote = Register(grid, _viewBWidgets, NativeUiToolkit.CreateTransparentLabel(
                padX, hTableY + hTableTotalH + 4f * u, innerW, 20f * u,
                Math.Max(7.6f, 8.1f * u), FontStyle.Regular, NativeUiToolkit.MintText,
                ContentAlignment.MiddleLeft, ZHud + 6, areaInPixels: true,
                Loc.T("adj.help_footer")));

            // 5. Floating Toast Banner
            _toastBg = NativeUiToolkit.CreateCrystalBackdrop(
                winX, winY + viewAH + 4f * u, winW, 24f * u, ZHud + 9, areaInPixels: true,
                tint: Color.FromArgb(245, 24, 58, 44), borderColor: NativeUiToolkit.GoldBorder, borderPx: 1);
            grid.AddObject(_toastBg);
            _toastLabel = NativeUiToolkit.CreateTransparentLabel(
                winX + 8f * u, winY + viewAH + 4f * u, winW - 16f * u, 24f * u,
                Math.Max(8f, 8.6f * u), FontStyle.Bold, NativeUiToolkit.GoldText,
                ContentAlignment.MiddleCenter, ZHud + 10, areaInPixels: true, "");
            grid.AddObject(_toastLabel);
        }

        private static T Register<T>(DXObject parent, List<DXObject> bucket, T widget) where T : DXObject
        {
            if (widget != null)
            {
                bucket.Add(widget);
                parent.AddObject(widget);
            }
            return widget;
        }

        private static void OnRowSelectClicked(int slotIdx)
        {
            int id = _rowSlots[slotIdx]?.BoundSquadId ?? 0;
            if (id == 0) return;
            double now = DXHelper_Environment.Ticks;
            bool isDoubleClick = (_lastSelectedClickSquadId == id) && (now - _lastSelectedClickWallMs) <= 380.0;
            _lastSelectedClickSquadId = id;
            _lastSelectedClickWallMs = now;
            TacticalAdjutantManager.SelectSquad(id, selectEntitiesInWorld: true, jumpCamera: isDoubleClick);
            _lastUiRefreshWallMs = -1000.0;
        }

        private static void OnRowSectorClicked(int slotIdx)
        {
            int id = _rowSlots[slotIdx]?.BoundSquadId ?? 0;
            AdjutantSquad sq = TacticalAdjutantManager.GetSquadById(id);
            if (sq == null) return;
            TacticalAdjutantManager.SelectSquad(id);

            if (sq.Mode != AdjutantSquadMode.SemiAuto)
            {
                ShowToast(Loc.T("adj.toast_local_leash_hint"));
                return;
            }
            if (TacticalAdjutantManager.PickingSectorSquadId == id)
            {
                TacticalAdjutantManager.PickingSectorSquadId = 0;
                _sectorDragMouseDown = false;
            }
            else if (sq.HasCustomSector)
            {
                TacticalAdjutantManager.ClearSquadSector(id);
            }
            else
            {
                TacticalAdjutantManager.PickingSectorSquadId = id;
                _sectorDragMouseDown = false;
                ShowToast(Loc.F("adj.toast_pick_sector_prompt", sq.GetDisplayName()));
            }
            _lastUiRefreshWallMs = -1000.0;
        }

        private static void RefreshUiContent(float u)
        {
            ClampRowOffset();
            TacticalAdjutantManager.GetSummaryCounts(out int runningSquads, out int emptyActiveSquads, out int totalManaged);
            var squads = TacticalAdjutantManager.Squads;

            // 1. Master Capsule state
            string hotkeyTag = LocalPreferencesStore.AdjutantPanelToggleKey != DXKeys.None
                ? $" [{LocalPreferencesStore.AdjutantPanelToggleKey}]"
                : "";

            if (squads.Count == 0)
            {
                _masterCapsuleBtn?.UpdateState(
                    Loc.T("adj.capsule_idle") + hotkeyTag,
                    NativeUiToolkit.IvoryText,
                    hueRotation: 0f,
                    colorHue: Color.White);
            }
            else if (TacticalAdjutantManager.MasterPaused)
            {
                _masterCapsuleBtn?.UpdateState(
                    Loc.F("adj.capsule_paused", totalManaged),
                    Color.FromArgb(255, 255, 224, 224),
                    hueRotation: -115f,
                    colorHue: Color.FromArgb(255, 255, 196, 196));
            }
            else if (emptyActiveSquads > 0)
            {
                _masterCapsuleBtn?.UpdateState(
                    Loc.F("adj.capsule_empty_warn", runningSquads, emptyActiveSquads, totalManaged),
                    NativeUiToolkit.WarnText,
                    hueRotation: 0f,
                    colorHue: Color.White);
            }
            else
            {
                _masterCapsuleBtn?.UpdateState(
                    Loc.F("adj.capsule_running", runningSquads, totalManaged),
                    NativeUiToolkit.MintText,
                    hueRotation: 0f,
                    colorHue: Color.White);
            }

            _drawerBtn?.UpdateState(IsDrawerOpen ? "▴" : "▾", NativeUiToolkit.GoldText);

            // 2. Show/hide window chrome & compute dynamic height (View A vs View B)
            for (int i = 0; i < _windowChromeWidgets.Count; i++)
                _windowChromeWidgets[i].Visible = IsDrawerOpen;

            if (!IsDrawerOpen)
            {
                for (int i = 0; i < _viewAWidgets.Count; i++) _viewAWidgets[i].Visible = false;
                for (int i = 0; i < _viewBWidgets.Count; i++) _viewBWidgets[i].Visible = false;
                UpdateToastBanner(u, (_masterCapsuleBtn?.State.Area.Bottom ?? 36f * u) + 4f * u);
                return;
            }

            ComputeAnchorPosition(_lastLayoutMode, u, out _, out _, out float winX, out float winY);
            float winW = IsHelpOpen ? 642f * u : 588f * u;
            float hdrH = 38f * u;
            int visRows = Math.Max(1, Math.Min(MaxVisibleRows, squads.Count));
            float winH = IsHelpOpen
                ? (hdrH + 6f * u + 32f * u + 24f * u + MaxHelpRows * 38f * u + 34f * u)
                : (hdrH + 8f * u + 30f * u + 5f * u + 22f * u + visRows * 29f * u + 8f * u + 32f * u + 12f * u);

            _winBg.State.Area = new RectangleF(winX, winY, winW, winH);
            _winInnerBg.State.Area = new RectangleF(winX + 4f * u, winY + hdrH, winW - 8f * u, winH - hdrH - 6f * u);
            _winBigBar.State.Area = new RectangleF(winX - 2f * u, winY - 2f * u, winW + 4f * u, hdrH);
            _btnHelpToggle.State.Area = new RectangleF(winX + winW - 60f * u, winY + 6f * u, 24f * u, 24f * u);
            _btnCloseX.State.Area = new RectangleF(winX + winW - 32f * u, winY + 6f * u, 24f * u, 24f * u);
            _winBottomTrim.State.Area = new RectangleF(winX + winW * 0.12f, winY + winH - 6f * u, winW * 0.76f, 10f * u);

            NativeUiToolkit.SetLabelText(_winTitleText, IsHelpOpen ? Loc.T("adj.help_title") : Loc.T("adj.win_title"));
            NativeUiToolkit.SetLabelText(_winCountBadgeText, IsHelpOpen ? Loc.T("adj.help_badge") : Loc.F("adj.count_badge", squads.Count));

            for (int i = 0; i < _viewAWidgets.Count; i++) _viewAWidgets[i].Visible = !IsHelpOpen;
            for (int i = 0; i < _viewBWidgets.Count; i++) _viewBWidgets[i].Visible = IsHelpOpen;

            if (IsHelpOpen)
            {
                RefreshHelpHandbookTable(winX + 10f * u, winW - 20f * u, winY + hdrH + 38f * u, u);
                UpdateToastBanner(u, winY + winH + 4f * u);
                return;
            }

            // 3. View A content refresh
            int selCount = TacticalAdjutantManager.GetSelectedControllableUnits().Count;
            _btnCreateSquad.UpdateState(
                selCount > 0 ? Loc.F("adj.btn_create_n", selCount) : Loc.T("adj.btn_create"),
                selCount > 0 ? NativeUiToolkit.MintText : NativeUiToolkit.IvoryText);

            _btnEjectSquad.Enabled = selCount > 0 || TacticalAdjutantManager.GetSquadById(TacticalAdjutantManager.SelectedSquadId) != null;

            bool showPager = squads.Count > MaxVisibleRows;
            _lblScrollRange.Visible = showPager;
            _btnScrollUp.Visible = showPager;
            _btnScrollDown.Visible = showPager;
            if (showPager)
            {
                int endIdx = Math.Min(squads.Count, _rowOffset + MaxVisibleRows);
                NativeUiToolkit.SetLabelText(_lblScrollRange, $"{_rowOffset + 1}-{endIdx} / {squads.Count}");
                _btnScrollUp.Enabled = _rowOffset > 0;
                _btnScrollDown.Enabled = endIdx < squads.Count;
            }

            _emptyListHint.Visible = squads.Count == 0;

            for (int r = 0; r < MaxVisibleRows; r++)
            {
                SquadRowSlot slot = _rowSlots[r];
                int dataIdx = _rowOffset + r;
                bool activeRow = dataIdx < squads.Count;
                slot.BoundSquadId = activeRow ? squads[dataIdx].Id : 0;

                slot.RowBg.Visible = activeRow;
                slot.ColorDot.Visible = activeRow;
                slot.BtnSelectName.Visible = activeRow;
                slot.BtnMode.Visible = activeRow;
                slot.BtnNoise.Visible = activeRow;
                slot.BtnSector.Visible = activeRow;
                slot.BtnBeacon.Visible = activeRow;
                slot.BtnMerge.Visible = activeRow;
                slot.BtnDisband.Visible = activeRow;

                if (!activeRow) continue;

                AdjutantSquad sq = squads[dataIdx];
                bool isSel = sq.Id == TacticalAdjutantManager.SelectedSquadId;
                slot.RowBg.ColorHue = isSel
                    ? Color.FromArgb(245, 72, 138, 98)
                    : ((r % 2 == 0) ? Color.FromArgb(220, 22, 48, 38) : Color.FromArgb(220, 14, 34, 27));

                slot.ColorDot.Image = GetOrCreateDotImage(sq.BadgeColor);

                string countPart = sq.Mode == AdjutantSquadMode.SemiAuto
                    ? $"[{sq.UnitIds.Count}/{sq.SoftCap}]"
                    : $"[{sq.UnitIds.Count}]";
                slot.BtnSelectName.UpdateState(
                    $"{sq.GetDisplayName()} {countPart}",
                    isSel ? NativeUiToolkit.GoldText : NativeUiToolkit.IvoryText);

                if (sq.Mode == AdjutantSquadMode.SemiAuto)
                {
                    slot.BtnMode.UpdateState(Loc.T("adj.mode_semi"), NativeUiToolkit.MintText, hueRotation: 0f, colorHue: Color.White, iconName: "IconPatrol");
                }
                else if (sq.Mode == AdjutantSquadMode.LocalAssist)
                {
                    slot.BtnMode.UpdateState(Loc.T("adj.mode_local"), Color.FromArgb(255, 198, 240, 255), hueRotation: 52f, colorHue: Color.White, iconName: "IconAttack");
                }
                else
                {
                    slot.BtnMode.UpdateState(Loc.T("adj.mode_paused"), Color.FromArgb(255, 255, 210, 210), hueRotation: -115f, colorHue: Color.White, iconName: "IconPause");
                }

                slot.BtnNoise.UpdateState(
                    sq.WeaponsFree ? Loc.T("adj.noise_free") : Loc.T("adj.noise_quiet"),
                    sq.WeaponsFree ? NativeUiToolkit.WarnText : NativeUiToolkit.MintText);

                bool isPicking = TacticalAdjutantManager.PickingSectorSquadId == sq.Id;
                string secText;
                Color secColor;
                if (sq.Mode != AdjutantSquadMode.SemiAuto)
                {
                    secText = Loc.T("adj.sec_local6");
                    secColor = NativeUiToolkit.MutedText;
                }
                else if (isPicking)
                {
                    secText = Loc.T("adj.sec_picking");
                    secColor = NativeUiToolkit.GoldText;
                }
                else if (sq.HasCustomSector)
                {
                    secText = Loc.F("adj.sec_radius", (int)sq.SectorRadius);
                    secColor = NativeUiToolkit.MintText;
                }
                else
                {
                    secText = Loc.T("adj.sec_all_base");
                    secColor = NativeUiToolkit.IvoryText;
                }
                slot.BtnSector.UpdateState(secText, secColor);

                slot.BtnBeacon.UpdateState(
                    sq.AutoAcceptNewUnits ? Loc.T("adj.beacon_on") : Loc.T("adj.beacon_off"),
                    sq.AutoAcceptNewUnits ? NativeUiToolkit.MintText : NativeUiToolkit.MutedText);
            }

            // Bottom shared context bar
            AdjutantSquad selSq = TacticalAdjutantManager.GetSquadById(TacticalAdjutantManager.SelectedSquadId)
                               ?? (squads.Count > 0 ? squads[0] : null);
            bool hasSelSq = selSq != null;
            _btnCapMinus.Enabled = hasSelSq;
            _btnCapPlus.Enabled = hasSelSq;
            _btnSilenceRetreat.Enabled = hasSelSq && selSq.UnitIds.Count > 0;

            if (hasSelSq)
            {
                NativeUiToolkit.SetLabelText(_lblCapSquadTag, Loc.F("adj.cap_label", selSq.Id));
                _capBar?.SetVisible(true);
                _capBar?.SetProgress(Math.Min(1f, selSq.UnitIds.Count / (float)Math.Max(1, selSq.SoftCap)));
                NativeUiToolkit.SetLabelText(_lblCapValue, $"{selSq.UnitIds.Count} / {selSq.SoftCap}");
            }
            else
            {
                NativeUiToolkit.SetLabelText(_lblCapSquadTag, Loc.T("adj.cap_none"));
                _capBar?.SetVisible(true);
                _capBar?.SetProgress(0f);
                NativeUiToolkit.SetLabelText(_lblCapValue, "- / -");
            }

            if (_permReleaseCheckMark != null)
                _permReleaseCheckMark.Visible = LocalPreferencesStore.AdjutantPermanentReleaseOnRightClick;

            UpdateToastBanner(u, winY + winH + 4f * u);
        }

        private static void RefreshHelpHandbookTable(float padX, float innerW, float tableY, float u)
        {
            for (int t = 0; t < 3; t++)
            {
                bool act = t == ActiveHelpTab;
                _helpTabBtns[t]?.UpdateState(
                    Loc.T(t == 0 ? "adj.htab_modes" : (t == 1 ? "adj.htab_units" : "adj.htab_rules")),
                    act ? NativeUiToolkit.GoldText : NativeUiToolkit.MutedText,
                    hueRotation: 0f,
                    colorHue: act ? Color.White : Color.FromArgb(255, 165, 170, 165));
            }

            _btnHelpBack.State.Area = new RectangleF(padX + innerW - 86f * u, tableY - 31f * u, 86f * u, 24f * u);

            GetHelpTableData(ActiveHelpTab, out float[] colRatios, out string[] headers, out string[,] rows, out int rowCount);
            int colCount = colRatios.Length;

            float headerH = 24f * u;
            float dataRowH = 38f * u;
            float totalH = headerH + rowCount * dataRowH + 2f * u;
            _helpTableFrame.State.Area = new RectangleF(padX, tableY, innerW, totalH);
            _helpFooterNote.State.Area = new RectangleF(padX, tableY + totalH + 4f * u, innerW, 20f * u);

            for (int r = 0; r <= MaxHelpRows; r++)
            {
                bool rowVis = r <= rowCount;
                _helpRowBgs[r].Visible = rowVis;
                float ry = r == 0 ? tableY + 1f * u : tableY + headerH + (r - 1) * dataRowH;
                float rh = r == 0 ? headerH - 1f * u : dataRowH - 1f * u;
                if (rowVis)
                    _helpRowBgs[r].State.Area = new RectangleF(padX + 1f * u, ry, innerW - 2f * u, rh);

                float cx = padX + 6f * u;
                float usableW = innerW - 12f * u;
                for (int c = 0; c < MaxHelpCols; c++)
                {
                    DXTextObject cell = _helpCells[r, c];
                    bool cellVis = rowVis && c < colCount;
                    cell.Visible = cellVis;
                    if (!cellVis) continue;

                    float cw = usableW * colRatios[c];
                    cell.State.Area = new RectangleF(cx, ry, cw - 4f * u, rh);
                    string txt = r == 0 ? headers[c] : rows[r - 1, c];
                    NativeUiToolkit.SetLabelText(cell, txt);
                    cx += cw;
                }
            }
        }

        private static void GetHelpTableData(int tab, out float[] ratios, out string[] headers, out string[,] rows, out int rowCount)
        {
            if (tab == 0)
            {
                ratios = new[] { 0.21f, 0.20f, 0.39f, 0.20f };
                headers = new[] { Loc.T("adj.hm_h0"), Loc.T("adj.hm_h1"), Loc.T("adj.hm_h2"), Loc.T("adj.hm_h3") };
                rowCount = 6;
                rows = new string[6, 4];
                for (int r = 0; r < 6; r++)
                    for (int c = 0; c < 4; c++)
                        rows[r, c] = Loc.T($"adj.hm_r{r}c{c}");
            }
            else if (tab == 1)
            {
                ratios = new[] { 0.19f, 0.31f, 0.27f, 0.23f };
                headers = new[] { Loc.T("adj.hu_h0"), Loc.T("adj.hu_h1"), Loc.T("adj.hu_h2"), Loc.T("adj.hu_h3") };
                rowCount = 5;
                rows = new string[5, 4];
                for (int r = 0; r < 5; r++)
                    for (int c = 0; c < 4; c++)
                        rows[r, c] = Loc.T($"adj.hu_r{r}c{c}");
            }
            else
            {
                ratios = new[] { 0.23f, 0.44f, 0.33f };
                headers = new[] { Loc.T("adj.hr_h0"), Loc.T("adj.hr_h1"), Loc.T("adj.hr_h2") };
                rowCount = 5;
                rows = new string[5, 3];
                for (int r = 0; r < 5; r++)
                    for (int c = 0; c < 3; c++)
                        rows[r, c] = Loc.T($"adj.hr_r{r}c{c}");
            }
        }

        private static void UpdateToastBanner(float u, float topY)
        {
            if (_toastBg == null || _toastLabel == null) return;
            double now = DXHelper_Environment.Ticks;
            bool show = !string.IsNullOrEmpty(_activeToastText) && now < _toastExpireWallMs;
            _toastBg.Visible = show;
            _toastLabel.Visible = show;
            if (show)
            {
                float wx = _winBg != null ? _winBg.State.Area.X : 10f * u;
                float ww = _winBg != null ? _winBg.State.Area.Width : 420f * u;
                _toastBg.State.Area = new RectangleF(wx, topY, ww, 24f * u);
                _toastLabel.State.Area = new RectangleF(wx + 8f * u, topY, ww - 16f * u, 24f * u);
                NativeUiToolkit.SetLabelText(_toastLabel, _activeToastText);
            }
        }

        private static void UpdateWorldOverlays(DXObject grid, DXObject middle, float u)
        {
            var game = DXGame.Current;
            if (middle == null || game == null)
            {
                DestroyWorldOverlays();
                return;
            }

            if (!ReferenceEquals(_attachedMiddle, middle))
            {
                DestroyWorldOverlays();
                _attachedMiddle = middle;
            }

            // 1. Per-squad unit foot rings (solid when active, dashed when paused/right-click suspended)
            RectangleF camScene = DXScene.Current != null ? DXScene.Current.CameraArea : RectangleF.Empty;
            if (!camScene.IsEmpty) camScene.Inflate(4f, 4f);

            int usedRings = 0;
            var squads = TacticalAdjutantManager.Squads;
            bool masterPaused = TacticalAdjutantManager.MasterPaused;

            for (int s = 0; s < squads.Count; s++)
            {
                AdjutantSquad sq = squads[s];
                bool sqPaused = masterPaused || sq.Mode == AdjutantSquadMode.Paused;
                foreach (ulong uid in sq.UnitIds)
                {
                    if (usedRings >= 256) break;
                    DXEntity ent = game.GetEntityByID(uid);
                    if (ent == null || ent.Disposed || !ent.InScene) continue;
                    if (ent.SceneObject != null && !ent.SceneObject.Visible) continue;

                    PointF pos = ent.Position;
                    PointF scenePos = DXWorldGrid.ScenePointFromWorldPoint(pos);
                    if (!camScene.IsEmpty && !camScene.Contains(scenePos)) continue;

                    TacticalAdjutantManager.TryGetUnitSquad(uid, out _, out bool tempSuspended);
                    bool dashed = sqPaused || tempSuspended;

                    DXObject ring;
                    if (usedRings < _unitRingPool.Count)
                    {
                        ring = _unitRingPool[usedRings];
                    }
                    else
                    {
                        ring = new DXObject
                        {
                            Z = -9, // Right above faction ring (Z = -10), below selection ring (Z = 0)
                            InheritImageAttributes = false,
                            MouseClickInteractionEnabled = false,
                            PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible,
                            ImageFilter = DXObject.TImageFilter.Linear
                        };
                        _unitRingPool.Add(ring);
                        middle.AddObject(ring);
                    }

                    float span = Math.Max(ent.Width, ent.Height);
                    float diameter = span > 0.01f ? Math.Max(1.08f, span * 1.48f) : 1.12f;
                    float half = diameter * 0.5f;

                    ring.Image = GetOrCreateUnitRingImage(sq.BadgeColor, dashed);
                    ring.Area = new RectangleF(pos.X - half, pos.Y - half, diameter, diameter);
                    ring.Visible = true;
                    usedRings++;
                }
            }

            for (int i = usedRings; i < _activeUnitRingCount && i < _unitRingPool.Count; i++)
                _unitRingPool[i].Visible = false;
            _activeUnitRingCount = usedRings;

            // 2. Circular Defense Sector Ring (shown while dragging/picking OR for selected squad with custom sector)
            bool showSector = false;
            PointF secCenter = PointF.Empty;
            float secRadius = TacticalAdjutantManager.DefaultSectorRadius;
            Color secColor = NativeUiToolkit.MintText;
            string secLabelText = string.Empty;

            int pickId = TacticalAdjutantManager.PickingSectorSquadId;
            if (pickId != 0)
            {
                AdjutantSquad pickSq = TacticalAdjutantManager.GetSquadById(pickId);
                if (pickSq != null)
                {
                    secColor = pickSq.BadgeColor;
                    if (_sectorDragMouseDown)
                    {
                        showSector = true;
                        secCenter = _sectorDragOriginWorld;
                        secRadius = _sectorDragLiveRadius;
                        secLabelText = Loc.F("adj.world_sec_dragging", pickSq.GetDisplayName(), (int)secRadius);
                    }
                    else if (GameBridge.TryGetMouseWorldPosition(out PointF mw, out _) && mw != PointF.Empty)
                    {
                        showSector = true;
                        secCenter = mw;
                        secRadius = TacticalAdjutantManager.DefaultSectorRadius;
                        secLabelText = Loc.F("adj.world_sec_preview", pickSq.GetDisplayName(), (int)secRadius);
                    }
                }
            }
            else
            {
                AdjutantSquad selSq = TacticalAdjutantManager.GetSquadById(TacticalAdjutantManager.SelectedSquadId);
                if (selSq != null && selSq.Mode == AdjutantSquadMode.SemiAuto && selSq.HasCustomSector)
                {
                    showSector = true;
                    secCenter = selSq.SectorCenter;
                    secRadius = selSq.SectorRadius;
                    secColor = selSq.BadgeColor;
                    secLabelText = $"{selSq.GetDisplayName()} ({(int)secRadius})";
                }
            }

            if (showSector)
            {
                if (_worldSectorCircle == null)
                {
                    _worldSectorCircle = new DXObject
                    {
                        Z = -8,
                        InheritImageAttributes = false,
                        MouseClickInteractionEnabled = false,
                        PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible,
                        ImageFilter = DXObject.TImageFilter.Linear
                    };
                    middle.AddObject(_worldSectorCircle);
                }

                _worldSectorCircle.Image = GetOrCreateSectorCircleImage(secColor);
                _worldSectorCircle.Area = new RectangleF(secCenter.X - secRadius, secCenter.Y - secRadius, secRadius * 2f, secRadius * 2f);
                _worldSectorCircle.Visible = true;

                if (_screenSectorLabel == null && grid != null)
                {
                    _screenSectorLabel = NativeUiToolkit.CreateTransparentLabel(
                        0f, 0f, 220f * u, 22f * u,
                        Math.Max(8.5f, 9.2f * u), FontStyle.Bold, secColor,
                        ContentAlignment.MiddleCenter, ZHud - 1, areaInPixels: true, "");
                    grid.AddObject(_screenSectorLabel);
                }

                if (_screenSectorLabel != null && DXScene.Current != null)
                {
                    RectangleF cam = DXScene.Current.CameraArea;
                    Rectangle sa = DXScene.ScreenArea;
                    if (cam.Width > 0.01f && cam.Height > 0.01f && sa.Width > 0 && sa.Height > 0)
                    {
                        // Top rim of circle in isometric scene space
                        PointF sceneCenter = DXWorldGrid.ScenePointFromWorldPoint(secCenter);
                        float px = (sceneCenter.X - cam.X) / cam.Width * sa.Width;
                        float py = (sceneCenter.Y - cam.Y) / cam.Height * sa.Height;
                        _screenSectorLabel.State.Area = new RectangleF(px - 110f * u, py - 12f * u, 220f * u, 22f * u);
                        NativeUiToolkit.SetLabelText(_screenSectorLabel, secLabelText, secColor);
                        _screenSectorLabel.Visible = px >= -80f && px <= sa.Width + 80f && py >= -40f && py <= sa.Height + 40f;
                    }
                }
            }
            else
            {
                if (_worldSectorCircle != null) _worldSectorCircle.Visible = false;
                if (_screenSectorLabel != null) _screenSectorLabel.Visible = false;
            }
        }

        private static DXImage GetOrCreateDotImage(Color c)
        {
            int key = c.ToArgb();
            if (_dotImageCache.TryGetValue(key, out var img) && img != null)
                return img;

            img = DXImage.FromFunction(() =>
            {
                var bmp = new Bitmap(24, 24, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (var b = new SolidBrush(c))
                        g.FillEllipse(b, 2f, 2f, 20f, 20f);
                    using (var p = new Pen(Color.FromArgb(180, 0, 0, 0), 2f))
                        g.DrawEllipse(p, 2f, 2f, 20f, 20f);
                }
                return bmp;
            });
            _dotImageCache[key] = img;
            return img;
        }

        private static DXImage GetOrCreateUnitRingImage(Color c, bool dashed)
        {
            long key = ((long)c.ToArgb() << 1) | (dashed ? 1L : 0L);
            if (_unitRingImageCache.TryGetValue(key, out var img) && img != null)
                return img;

            img = DXImage.FromFunction(() =>
            {
                var bmp = new Bitmap(96, 96, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    if (!dashed)
                    {
                        using (var fill = new SolidBrush(Color.FromArgb(30, c.R, c.G, c.B)))
                            g.FillEllipse(fill, 8f, 8f, 80f, 80f);
                    }
                    using (var shadow = new Pen(Color.FromArgb(135, 0, 0, 0), 8f))
                    {
                        if (dashed) shadow.DashPattern = new[] { 2.2f, 1.8f };
                        g.DrawEllipse(shadow, 8f, 8f, 80f, 80f);
                    }
                    using (var pen = new Pen(Color.FromArgb(dashed ? 185 : 235, c.R, c.G, c.B), 4.8f))
                    {
                        if (dashed) pen.DashPattern = new[] { 2.2f, 1.8f };
                        g.DrawEllipse(pen, 8f, 8f, 80f, 80f);
                    }
                }
                return bmp;
            });
            _unitRingImageCache[key] = img;
            return img;
        }

        private static DXImage GetOrCreateSectorCircleImage(Color c)
        {
            int key = c.ToArgb();
            if (_sectorCircleImageCache.TryGetValue(key, out var img) && img != null)
                return img;

            img = DXImage.FromFunction(() =>
            {
                var bmp = new Bitmap(256, 256, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (var fill = new SolidBrush(Color.FromArgb(18, c.R, c.G, c.B)))
                        g.FillEllipse(fill, 6f, 6f, 244f, 244f);
                    using (var shadow = new Pen(Color.FromArgb(140, 0, 0, 0), 5.5f))
                    {
                        shadow.DashPattern = new[] { 4f, 3f };
                        g.DrawEllipse(shadow, 6f, 6f, 244f, 244f);
                    }
                    using (var pen = new Pen(Color.FromArgb(220, c.R, c.G, c.B), 3.2f))
                    {
                        pen.DashPattern = new[] { 4f, 3f };
                        g.DrawEllipse(pen, 6f, 6f, 244f, 244f);
                    }
                }
                return bmp;
            });
            _sectorCircleImageCache[key] = img;
            return img;
        }

        private static void DestroyUi()
        {
            NativeUiToolkit.SafeRemove(ref _masterCapsuleBtn);
            NativeUiToolkit.SafeRemove(ref _drawerBtn);
            NativeUiToolkit.SafeRemove(ref _toastBg);
            NativeUiToolkit.SafeRemove(ref _toastLabel);
            NativeUiToolkit.SafeRemove(ref _screenSectorLabel);

            _capBar?.DisposeAndClear();
            _capBar = null;

            for (int i = _viewAWidgets.Count - 1; i >= 0; i--)
            {
                DXObject obj = _viewAWidgets[i];
                NativeUiToolkit.SafeRemove(ref obj);
            }
            _viewAWidgets.Clear();

            for (int i = _viewBWidgets.Count - 1; i >= 0; i--)
            {
                DXObject obj = _viewBWidgets[i];
                NativeUiToolkit.SafeRemove(ref obj);
            }
            _viewBWidgets.Clear();

            for (int i = _windowChromeWidgets.Count - 1; i >= 0; i--)
            {
                DXObject obj = _windowChromeWidgets[i];
                NativeUiToolkit.SafeRemove(ref obj);
            }
            _windowChromeWidgets.Clear();

            for (int r = 0; r < MaxVisibleRows; r++)
                _rowSlots[r] = null;

            _winBg = null;
            _winInnerBg = null;
            _winBigBar = null;
            _winBottomTrim = null;
            _attachedGrid = null;
        }

        private static void DestroyWorldOverlays()
        {
            for (int i = 0; i < _unitRingPool.Count; i++)
            {
                DXObject r = _unitRingPool[i];
                NativeUiToolkit.SafeRemove(ref r);
            }
            _unitRingPool.Clear();
            _activeUnitRingCount = 0;

            NativeUiToolkit.SafeRemove(ref _worldSectorCircle);
            NativeUiToolkit.SafeRemove(ref _screenSectorLabel);
            _attachedMiddle = null;
        }
    }
}
