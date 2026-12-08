using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using DXVision;
using DXVision.GUI;
using Steamworks;
using TABCoopMod.Core;
using TABCoopMod.Networking;
using TABCoopMod.Sync;

namespace TABCoopMod.UI
{
    /// <summary>
    /// Native ZXWindow-based RTS Waiting Room UI for Archon Mode Co-op.
    /// Supports Entry view (Create Steam/Loopback room, auto-probe & join local 127.0.0.1:27099)
    /// and Room view (MaxPlayers-slot Archon roster with player colors & Ready state, Steam friend invite,
    /// Host single-player menu reuse for Load/New Survival/Custom Map, and Client Ready toggle).
    /// </summary>
    public static class CoopLobbyWindow
    {
        private sealed class PlayerSlotRow
        {
            public DXTextObject Background;
            public DXTextObject Swatch;
            public DXTextObject NameLabel;
            public DXTextObject LinkLabel;
            public DXTextObject RoleBadge;
            public CompactLobbyButton SwapButton;
            public byte BoundTransportPlayerId;
            public byte BoundFactionId;
        }

        private sealed class CompactLobbyButton : DXButton
        {
            public DXTextObject Label;
            public Color BaseBg;
            public Color HoverBg;
            public Color BaseBorder;
            public Color HoverBorder;
            public Color TextColor;
            private bool _wasIluminated;

            protected override void OnSetStyle()
            {
                base.OnSetStyle();
                if (Label == null) return;
                bool hover = Enabled && Iluminated;
                if (hover != _wasIluminated)
                {
                    _wasIluminated = hover;
                    SetDynamicText(Label, Label.Text, TextColor, hover ? HoverBorder : BaseBorder, hover ? HoverBg : BaseBg);
                }
            }
        }

        private sealed class ChaosPresetDef
        {
            public string Name;
            public int LatencyMs;
            public int JitterMs;
            public double LossRate;
        }

        private static readonly ChaosPresetDef[] ChaosPresets =
        {
            new ChaosPresetDef { Name = "轻微", LatencyMs = 40, JitterMs = 15, LossRate = 0.01 },
            new ChaosPresetDef { Name = "常规", LatencyMs = 80, JitterMs = 20, LossRate = 0.02 },
            new ChaosPresetDef { Name = "较差", LatencyMs = 140, JitterMs = 40, LossRate = 0.05 },
            new ChaosPresetDef { Name = "恶劣", LatencyMs = 220, JitterMs = 80, LossRate = 0.10 }
        };

        private static readonly Color PanelBgColor = Color.FromArgb(205, 14, 19, 24);
        private static readonly Color SlotBgActiveColor = Color.FromArgb(220, 22, 30, 38);
        private static readonly Color SlotBgEmptyColor = Color.FromArgb(150, 14, 18, 22);
        private static readonly Color BorderGoldColor = Color.FromArgb(180, 168, 134, 68);
        private static readonly Color BorderDimColor = Color.FromArgb(130, 72, 86, 98);

        private static DXGUIObject _window;
        private static bool _isClosing;
        private static bool _needsRefresh;
        private static bool _subscribed;
        private static double _lastLobbyStatusRefreshTicks = -100000.0;

        // Reopen tracking when Host closes waiting room temporarily to use singleplayer menus,
        // or when players return to Main Menu from a match.
        private static bool _reopenAfterSingleplayerMenu;
        private static double _reopenCooldownUntilTicks;
        private static double _noModalSinceTicks = -1.0;

        // Non-intrusive local loopback probe state
        private static LocalProbeResult _lastProbe = new LocalProbeResult { IsOnline = false };
        private static volatile bool _probeInFlight;
        private static double _lastProbeSentTicks = -100000.0;
        private static string _entryStatusMessage = string.Empty;

        // Top identity & shared view containers
        private static DXTextObject _identityLabel;
        private static DXTextObject _connLine1;
        private static DXTextObject _connLine2;
        private static DXObject _entryView;
        private static DXObject _roomView;

        // Entry View widgets
        private static CompactLobbyButton _btnCreateSteam;
        private static CompactLobbyButton _btnCreateLoopback;
        private static DXTextObject _probeCardText;
        private static CompactLobbyButton _btnCreateLan;
        private static CompactLobbyButton _btnJoinLan;
        private static CompactLobbyButton _btnJoinLast;
        private static DXTextObject _lastLanAddressText;
        private static CompactLobbyButton _btnJoinLoopback;
        private static CompactLobbyButton _btnRefreshProbe;
        private static DXTextObject _entryMessageText;

        // Room View widgets
        private static DXTextObject _rosterHeaderText;
        private static readonly PlayerSlotRow[] _slots = new PlayerSlotRow[CoopLimits.MaxPlayers];
        private static DXTextObject _roomStatusBanner;
        private static CompactLobbyButton _btnInviteSteam;
        private static CompactLobbyButton _btnHostLoadSave;
        private static CompactLobbyButton _btnHostNewSurvival;
        private static CompactLobbyButton _btnHostCustomMap;
        private static DXTextObject _roomSettingsPanelBg;
        private static DXTextObject _lblGameMode;
        private static DXTextObject _lblBalancePreset;
        private static DXTextObject _lblSpawnMode;
        private static DXTextObject _lblDefeatRule;
        private static DXTextComboBox _cmbGameMode;
        private static DXTextComboBox _cmbBalancePreset;
        private static DXTextComboBox _cmbSpawnMode;
        private static DXTextComboBox _cmbDefeatRule;
        private static DXTextObject _lblBalanceEnhance;
        private static DXTextComboBox _cmbBalanceEnhance;
        private static DXTextObject _lblHostMyFaction;
        private static DXTextComboBox _cmbHostMyFaction;
        private static CompactLobbyButton _btnRandomFactions;
        private static DXTextObject _lblClientMyFaction;
        private static DXTextComboBox _cmbClientMyFaction;
        private static bool _suppressComboEvents;
        private static bool _comboThemeApplied;
        private static System.Reflection.FieldInfo _comboTextField;
        private static CompactLobbyButton _btnDisbandRoom;
        private static CompactLobbyButton _btnClientReady;
        private static DXTextObject _clientHintText;
        private static CompactLobbyButton _btnLeaveRoom;

        // Local loopback network chaos simulator panel (inside Room View)
        private static DXObject _chaosPanel;
        private static DXTextObject _chaosPanelBg;
        private static DXTextObject _chaosTitleText;
        private static CompactLobbyButton _btnChaosToggle;
        private static CompactLobbyButton _btnChaosPreset;
        private static DXTextObject _chaosLatencyText;
        private static DXTextObject _chaosJitterText;
        private static DXTextObject _chaosLossText;
        private static DXTextObject _chaosClientNoteText;
        private static readonly List<CompactLobbyButton> _chaosAdjustButtons = new List<CompactLobbyButton>();

        // LAN room recommendation notice (shown inside Room View when IsLanSession is active)
        private static DXObject _lanTipPanel;

        public static bool IsOpen => _window != null && !_isClosing;

        /// <summary>Executes an equivalent button action for automated UI verification via ControlServer.</summary>
        public static bool InvokeTestAction(string action)
        {
            switch ((action ?? string.Empty).ToLowerInvariant())
            {
                case "host_loopback":
                    CoopSessionManager.StartHostSession(useLoopback: true);
                    RefreshUI();
                    return true;
                case "join_loopback":
                    JoinLocalRoomClicked();
                    return true;
                case "host_lan":
                    CoopSessionManager.StartHostSession(useLoopback: true, lanPort: LocalTcpLoopbackTransport.DefaultPort);
                    RefreshUI();
                    return true;
                case "join_lan":
                    CoopSessionManager.JoinSession(
                        useLoopback: true,
                        targetAddressOrSteamId: "127.0.0.1:" + LocalTcpLoopbackTransport.DefaultPort,
                        lanMode: true);
                    RefreshUI();
                    return true;
                case "toggle_ready":
                    ClientReadyClicked();
                    return true;
                case "leave":
                    LeaveOrDisbandClicked();
                    return true;
                case "open_load_save":
                    OpenHostSingleplayerMenu("房主正在选择存档...", GameBridge.OpenMainMenuLoadSave, rollSeed: false, HostLaunchKind.LoadSave);
                    return true;
                case "open_new_survival":
                    OpenHostSingleplayerMenu("房主正在配置新生存地图...", GameBridge.OpenMainMenuNewSurvival, rollSeed: true, HostLaunchKind.NewSurvival);
                    return true;
                case "open_custom_map":
                    OpenHostSingleplayerMenu("房主正在选择自定义地图...", GameBridge.OpenMainMenuCustomMap, rollSeed: true, HostLaunchKind.CustomMap);
                    return true;
                case "swap_seat_1":
                    CoopSessionManager.RequestSeatSwap(1);
                    RefreshUI();
                    return true;
                case "swap_seat_2":
                    CoopSessionManager.RequestSeatSwap(2);
                    RefreshUI();
                    return true;
                case "swap_seat_3":
                    CoopSessionManager.RequestSeatSwap(3);
                    RefreshUI();
                    return true;
                case "swap_seat_4":
                    CoopSessionManager.RequestSeatSwap(4);
                    RefreshUI();
                    return true;
                case "randomize_factions":
                    CoopSessionManager.RandomizeFactionsEvenly();
                    RefreshUI();
                    return true;
                case "toggle_balance_preset":
                    CoopSessionManager.ToggleBalancePreset();
                    RefreshUI();
                    return true;
                case "toggle_game_mode":
                    CoopSessionManager.ToggleGameMode();
                    RefreshUI();
                    return true;
                case "toggle_defeat_rule":
                    CoopSessionManager.ToggleDefeatRule();
                    RefreshUI();
                    return true;
                case "toggle_spawn_mode":
                    CoopSessionManager.ToggleSpawnMode();
                    RefreshUI();
                    return true;
                case "toggle_chaos":
                    CoopSessionManager.ToggleLocalChaosEnabled();
                    RefreshUI();
                    return true;
                case "cycle_chaos_preset":
                    CycleChaosPresetClicked();
                    return true;
                case "probe_now":
                    TriggerLocalProbeIfDue(force: true);
                    RefreshUI();
                    return true;
                default:
                    return false;
            }
        }

        public static void ShowLobbyWindow()
        {
            try
            {
                EnsureSubscribed();

                if (_window != null && !_isClosing && GameBridge.IsAnyModalOpen())
                {
                    RefreshUI();
                    return;
                }

                _window = null;
                _isClosing = false;
                _reopenAfterSingleplayerMenu = false;
                _noModalSinceTicks = -1.0;
                _entryStatusMessage = string.Empty;

                var win = GameBridge.CreateZXWindow($"多人合作等候大厅 {ModInfo.Tag}", bigWindow: true);
                if (win == null)
                {
                    ModLogger.Error("[CoopLobbyWindow] CreateZXWindow returned null.");
                    return;
                }

                BuildWindowContents(win);
                _window = win;

                var closeBtn = GameBridge.AddZXWindowBottomButton(win, 2, "关闭窗口", DXKeys.Escape, -120);
                if (closeBtn != null)
                {
                    closeBtn.Activated += _ => CloseLobbyModalOnly(null);
                }

                RefreshUI();
                TriggerLocalProbeIfDue(force: true);

                GameBridge.ShowZXWindow(win, null, animType: 0);
                GameBridge.ClearWaitCursor();
                ModLogger.Info($"[CoopLobbyWindow] Opened RTS Waiting Room (Active={CoopSessionManager.IsSessionActive}, Phase={CoopSessionManager.RoomPhase}).");
            }
            catch (Exception ex)
            {
                ModLogger.Error("[CoopLobbyWindow] Failed to show waiting room", ex);
            }
        }

        /// <summary>Called on Main Menu completion after boot or ReturnToMainMenu.</summary>
        public static void OnMainMenuLoadComplete()
        {
            if (CoopSessionManager.ShouldOpenLobbyOnMainMenu || CoopSessionManager.IsSessionActive)
            {
                bool shouldOpen = CoopSessionManager.ShouldOpenLobbyOnMainMenu;
                CoopSessionManager.ShouldOpenLobbyOnMainMenu = false;
                if (shouldOpen && !GameBridge.IsAnyModalOpen() && !GameBridge.IsGameLoading())
                {
                    ShowLobbyWindow();
                }
            }
        }

        /// <summary>Called when a join attempt is rejected after returning to entry view.</summary>
        public static void NotifyEntryError(string message)
        {
            _entryStatusMessage = message ?? string.Empty;
            if (_window != null && !_isClosing)
                RefreshUI();
        }

        /// <summary>Clears stale lobby window reference when a level load resets the scene.</summary>
        internal static void ClearStaleWindowOnLevelEnter()
        {
            _reopenAfterSingleplayerMenu = false;
            _noModalSinceTicks = -1.0;
            _window = null;
            _isClosing = false;
        }

        /// <summary>Called from ReturnToMainMenuPrefix so no dangling modal reference remains.</summary>
        public static void ForceHideWithoutStopping()
        {
            _reopenAfterSingleplayerMenu = false;
            _noModalSinceTicks = -1.0;
            if (_window != null && !_isClosing)
            {
                _isClosing = true;
                var w = _window;
                _window = null;
                GameBridge.CloseZXWindow(w, () => { _isClosing = false; });
            }
        }

        /// <summary>Called globally once per frame from CoopSessionManager.OnFrameTick.</summary>
        public static void Tick()
        {
            try
            {
                if (_window != null && !_isClosing)
                {
                    if (!GameBridge.IsGameLoading() && DXGame.Current != null && DXGame.Current.CursorLocked)
                    {
                        GameBridge.ClearWaitCursor();
                    }
                    if (!CoopSessionManager.IsSessionActive)
                    {
                        TriggerLocalProbeIfDue(force: false);
                    }
                    else
                    {
                        double nowLobby = DXHelper_Environment.Ticks;
                        double refreshIntervalMs = CoopSessionManager.IsClientReceivingSnapshot ? 250.0 : 700.0;
                        if (nowLobby - _lastLobbyStatusRefreshTicks >= refreshIntervalMs || nowLobby < _lastLobbyStatusRefreshTicks)
                        {
                            _lastLobbyStatusRefreshTicks = nowLobby;
                            _needsRefresh = true;
                        }
                    }
                    if (_needsRefresh)
                    {
                        _needsRefresh = false;
                        RefreshUI();
                    }
                    return;
                }

                if (_reopenAfterSingleplayerMenu)
                {
                    if (GameBridge.IsGameLoading() || GameBridge.CurrentLevelState != null)
                    {
                        _reopenAfterSingleplayerMenu = false;
                        _noModalSinceTicks = -1.0;
                        return;
                    }

                    double now = DXHelper_Environment.Ticks;
                    if (now < _reopenCooldownUntilTicks) return;

                    if (GameBridge.IsAnyModalOpen() || !GameBridge.IsOnMainMenu())
                    {
                        _noModalSinceTicks = -1.0;
                        return;
                    }

                    if (_noModalSinceTicks < 0.0)
                    {
                        _noModalSinceTicks = now;
                        return;
                    }

                    // Wait 950ms with no active modal (filters transition fade gaps between nested menus like SaveName InputBox -> New Survival Config).
                    if (now - _noModalSinceTicks >= 950.0)
                    {
                        _reopenAfterSingleplayerMenu = false;
                        _noModalSinceTicks = -1.0;
                        if (CoopSessionManager.IsSessionActive && CoopSessionManager.Transport.IsHost)
                        {
                            CoopSessionManager.SetHostRoomPhase(LobbyRoomPhase.InLobby, string.Empty);
                        }
                        ShowLobbyWindow();
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CoopLobbyWindow] Tick warning: {ex.Message}");
            }
        }

        public static void HandleSteamInviteAccepted(string lobbyId)
        {
            if (string.IsNullOrEmpty(lobbyId)) return;
            try
            {
                // Consume the pending invite ID immediately so CoopSessionManager.TryHandlePendingSteamInvite()
                // does not join the exact same lobby a second time on the next frame.
                SteamP2PTransport.ConsumePendingInviteLobbyId();
                ModLogger.Info($"[CoopLobbyWindow] Handling Steam Invite for Lobby {lobbyId}...");
                if (GameBridge.CurrentLevelState != null)
                {
                    CoopSessionManager.StopSession();
                    CoopSessionManager.JoinSession(false, lobbyId);
                    CoopSessionManager.ShouldOpenLobbyOnMainMenu = true;
                    GameBridge.ReturnToMainMenu();
                    return;
                }

                CoopSessionManager.JoinSession(false, lobbyId);
                CoopSessionManager.ShouldOpenLobbyOnMainMenu = true;
                if (GameBridge.IsOnMainMenu())
                {
                    ShowLobbyWindow();
                }
            }
            catch (Exception ex)
            {
                ModLogger.Error($"[CoopLobbyWindow] HandleSteamInviteAccepted({lobbyId}) failed", ex);
            }
        }

        private static void EnsureSubscribed()
        {
            if (_subscribed) return;
            _subscribed = true;
            CoopSessionManager.LobbyStateChanged += () => { _needsRefresh = true; };
        }

        private static void DismissOpenComboDropdowns()
        {
            try { _cmbGameMode?.ListView?.RemoveFromScene(); } catch { }
            try { _cmbBalancePreset?.ListView?.RemoveFromScene(); } catch { }
            try { _cmbSpawnMode?.ListView?.RemoveFromScene(); } catch { }
            try { _cmbDefeatRule?.ListView?.RemoveFromScene(); } catch { }
            try { _cmbBalanceEnhance?.ListView?.RemoveFromScene(); } catch { }
            try { _cmbHostMyFaction?.ListView?.RemoveFromScene(); } catch { }
            try { _cmbClientMyFaction?.ListView?.RemoveFromScene(); } catch { }
        }

        private static void CloseLobbyModalOnly(Action onClosed)
        {
            DismissOpenComboDropdowns();
            if (_window == null)
            {
                onClosed?.Invoke();
                return;
            }
            if (_isClosing) return;

            _isClosing = true;
            var w = _window;
            _window = null;
            GameBridge.CloseZXWindow(w, () =>
            {
                _isClosing = false;
                onClosed?.Invoke();
            });
        }

        private static void BuildWindowContents(DXGUIObject win)
        {
            var content = GameBridge.GetZXWindowContent(win);
            if (content == null) return;

            float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
            float cw = content.Width > 50f ? content.Width : 1020f * u;
            float ch = content.Height > 50f ? content.Height : 540f * u;
            ModLogger.Info($"[CoopLobbyWindow] Layout OContent size: {cw:F1}x{ch:F1} (Unit={u:F3})");

            // All children inside OContent use parent-relative coordinates (never AreaInPixels!).
            _identityLabel = CreateTextBox(0f, 0f, cw, 22f * u, 11f * u, FontStyle.Bold, Color.Khaki,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            content.AddObject(_identityLabel);

            _connLine1 = CreateTextBox(0f, 22f * u, cw, 18f * u, 9.5f * u, FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            content.AddObject(_connLine1);

            _connLine2 = CreateTextBox(0f, 40f * u, cw, 18f * u, 9.5f * u, FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            content.AddObject(_connLine2);

            var divider = CreateSolidBox(0f, 60f * u, cw, Math.Max(1f, 2f * u), BorderGoldColor, Color.Transparent, 0f);
            content.AddObject(divider);

            float bodyY = 66f * u;
            float bodyH = ch - bodyY;
            float gap = 22f * u;
            float leftW = cw * 0.48f;
            float rightX = leftW + gap;
            float rightW = cw - rightX;

            _entryView = new DXObject
            {
                X = 0f,
                Y = bodyY,
                Width = cw,
                Height = bodyH
            };
            content.AddObject(_entryView);

            _roomView = new DXObject
            {
                X = 0f,
                Y = bodyY,
                Width = cw,
                Height = bodyH
            };
            content.AddObject(_roomView);

            BuildEntryView(leftW, rightX, rightW, bodyH, u);
            BuildRoomView(leftW, rightX, rightW, bodyH, u);
        }

        private static void BuildEntryView(float leftW, float rightX, float rightW, float bodyH, float u)
        {
            var leftTitle = CreateTextBox(0f, 0f, leftW, 28f * u, 13.5f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            leftTitle.Text = "创建合作房间（房主）";
            _entryView.AddObject(leftTitle);

            float rowTop = 36f * u;
            float btnH = 46f * u;
            float rowGap = 14f * u;
            float row1Y = rowTop;
            float row2Y = row1Y + btnH + rowGap;
            float row3Y = row2Y + btnH + rowGap;
            float row4Y = row3Y + btnH + rowGap;

            _btnCreateSteam = CreateCompactButton(
                "创建 Steam 房间",
                0f, row1Y, leftW, btnH, 12f * u,
                Color.FromArgb(235, 28, 56, 86),
                Color.SteelBlue,
                Color.White,
                () =>
                {
                    _entryStatusMessage = string.Empty;
                    try
                    {
                        CoopSessionManager.StartHostSession(useLoopback: false);
                        RefreshUI();
                    }
                    catch (Exception ex)
                    {
                        _entryStatusMessage = $"创建 Steam 房间失败: {ex.Message}";
                        CoopSessionManager.StopSession();
                        RefreshUI();
                        if (!Testing.TestHarnessConfig.Enabled && !Testing.TestHarnessConfig.ControlEnabled)
                        {
                            try
                            {
                                GameBridge.ShowAlertMessageBox("无法创建 Steam 房间", ex.Message);
                            }
                            catch { }
                        }
                    }
                });
            _btnCreateSteam.HoverBg = Color.FromArgb(248, 42, 82, 122);
            _entryView.AddObject(_btnCreateSteam);

            _btnCreateLoopback = CreateCompactButton(
                "创建本地测试房间",
                0f, row2Y, leftW, btnH, 12f * u,
                Color.FromArgb(232, 28, 38, 48),
                BorderGoldColor,
                Color.WhiteSmoke,
                () =>
                {
                    _entryStatusMessage = string.Empty;
                    try
                    {
                        CoopSessionManager.StartHostSession(useLoopback: true);
                        RefreshUI();
                    }
                    catch (Exception ex)
                    {
                        _entryStatusMessage = $"端口 27099 启动失败（可能已有房主在运行）: {ex.Message}";
                        CoopSessionManager.StopSession();
                        RefreshUI();
                    }
                });
            _entryView.AddObject(_btnCreateLoopback);

            // LAN / frp TCP room (same wire protocol, host listens on 0.0.0.0).
            _btnCreateLan = CreateCompactButton(
                "创建局域网房间",
                0f, row3Y, leftW, btnH, 12f * u,
                Color.FromArgb(232, 28, 38, 48),
                BorderGoldColor,
                Color.WhiteSmoke,
                CreateLanRoomClicked);
            _entryView.AddObject(_btnCreateLan);

            float splitGap = 10f * u;
            float joinLastW = Math.Max(110f * u, leftW * 0.32f);
            float joinLanW = leftW - joinLastW - splitGap;

            _btnJoinLan = CreateCompactButton(
                "加入局域网房间",
                0f, row4Y, joinLanW, btnH, 12f * u,
                Color.FromArgb(235, 26, 62, 52),
                Color.FromArgb(220, 120, 210, 160),
                Color.White,
                JoinLanRoomClicked);
            _btnJoinLan.HoverBg = Color.FromArgb(248, 38, 90, 74);
            _entryView.AddObject(_btnJoinLan);

            _btnJoinLast = CreateCompactButton(
                "加入上次",
                joinLanW + splitGap, row4Y, joinLastW, btnH, 11.5f * u,
                Color.FromArgb(235, 28, 54, 68),
                BorderGoldColor,
                Color.WhiteSmoke,
                JoinLastLanRoomClicked);
            _entryView.AddObject(_btnJoinLast);

            float belowRow4Y = row4Y + btnH + 10f * u;
            _lastLanAddressText = CreateTextBox(0f, belowRow4Y, leftW, 24f * u,
                9.5f * u, FontStyle.Regular, Color.Silver, ContentAlignment.MiddleLeft,
                Color.Transparent, Color.Transparent, 0f);
            _entryView.AddObject(_lastLanAddressText);

            // Right column: Probe & Join (aligned horizontally with left column rows)
            var rightTitle = CreateTextBox(rightX, 0f, rightW, 28f * u, 13.5f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            rightTitle.Text = "加入已有房间（客机）";
            _entryView.AddObject(rightTitle);

            float probeCardH = btnH * 2f + rowGap;
            _probeCardText = CreateTextBox(rightX, row1Y, rightW, probeCardH, 10.5f * u, FontStyle.Regular, Color.WhiteSmoke,
                ContentAlignment.MiddleLeft, PanelBgColor, BorderDimColor, 1.5f);
            _entryView.AddObject(_probeCardText);

            _btnJoinLoopback = CreateCompactButton(
                "加入本地房间",
                rightX, row3Y, rightW, btnH, 12f * u,
                Color.FromArgb(235, 26, 62, 52),
                Color.FromArgb(220, 120, 210, 160),
                Color.White,
                JoinLocalRoomClicked);
            _entryView.AddObject(_btnJoinLoopback);

            _btnRefreshProbe = CreateCompactButton(
                "刷新本地探测",
                rightX, row4Y, rightW, btnH, 11.5f * u,
                Color.FromArgb(232, 28, 38, 48),
                BorderGoldColor,
                Color.WhiteSmoke,
                () =>
                {
                    _entryStatusMessage = string.Empty;
                    TriggerLocalProbeIfDue(force: true);
                    RefreshUI();
                });
            _entryView.AddObject(_btnRefreshProbe);

            var joinTip = CreateTextBox(rightX, belowRow4Y, rightW, 50f * u, 10f * u, FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.MiddleLeft, PanelBgColor, BorderDimColor, 1f);
            joinTip.Text = "  Steam 好友联机：\n  接受邀请后自动进入等候房间。";
            _entryView.AddObject(joinTip);

            _entryMessageText = CreateTextBox(0f, bodyH - 32f * u, rightX + rightW, 28f * u,
                10.5f * u, FontStyle.Bold, Color.OrangeRed, ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _entryView.AddObject(_entryMessageText);
        }

        private static void BuildRoomView(float leftW, float rightX, float rightW, float bodyH, float u)
        {
            _rosterHeaderText = CreateTextBox(0f, 0f, leftW, 26f * u, 12.5f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _roomView.AddObject(_rosterHeaderText);

            float slotY = 30f * u;
            bool compactSlots = CoopLimits.MaxPlayers > 3;
            float slotH = (compactSlots ? 34f : 48f) * u;
            float slotGap = (compactSlots ? 5f : 7f) * u;

            for (int i = 0; i < CoopLimits.MaxPlayers; i++)
            {
                float y = slotY + i * (slotH + slotGap);
                var bg = CreateSolidBox(0f, y, leftW, slotH, SlotBgEmptyColor, BorderDimColor, 1.5f);
                _roomView.AddObject(bg);

                // Child coordinates are relative to bg so swatches/labels render in front of slot card bg.
                var swatch = CreateSolidBox(2f * u, 2f * u, 7f * u, slotH - 4f * u, CoopLimits.GetPlayerColor(i + 1), Color.Transparent, 0f);
                bg.AddObject(swatch);

                var nameLbl = CreateTextBox(14f * u, 1f * u, leftW - 164f * u, slotH * 0.54f, 10f * u, FontStyle.Bold, Color.WhiteSmoke,
                    ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
                bg.AddObject(nameLbl);

                var linkLbl = CreateTextBox(14f * u, slotH * 0.50f, leftW - 164f * u, slotH * 0.48f, 8.2f * u, FontStyle.Regular, Color.LightSteelBlue,
                    ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
                linkLbl.Visible = false;
                bg.AddObject(linkLbl);

                var badgeLbl = CreateTextBox(leftW - 148f * u, 0f, 74f * u, slotH, 9.8f * u, FontStyle.Bold, Color.Gray,
                    ContentAlignment.MiddleRight, Color.Transparent, Color.Transparent, 0f);
                bg.AddObject(badgeLbl);

                int rowIndex = i;
                byte targetSlot = (byte)(i + 1);
                var swapBtn = CreateCompactButton(
                    "移至此",
                    leftW - 70f * u,
                    4f * u,
                    64f * u,
                    slotH - 8f * u,
                    9.2f * u,
                    Color.FromArgb(225, 28, 42, 58),
                    BorderDimColor,
                    Color.WhiteSmoke,
                    () => OnSlotActionClicked(rowIndex, targetSlot));
                bg.AddObject(swapBtn);

                _slots[i] = new PlayerSlotRow
                {
                    Background = bg,
                    Swatch = swatch,
                    NameLabel = nameLbl,
                    LinkLabel = linkLbl,
                    RoleBadge = badgeLbl,
                    SwapButton = swapBtn
                };
            }

            float bannerY = slotY + CoopLimits.MaxPlayers * slotH + (CoopLimits.MaxPlayers - 1) * slotGap + 8f * u;
            float bannerH = 48f * u;
            _roomStatusBanner = CreateTextBox(0f, bannerY, leftW, bannerH,
                10f * u, FontStyle.Bold, Color.Gold, ContentAlignment.MiddleCenter, PanelBgColor, BorderGoldColor, 1.5f);
            _roomView.AddObject(_roomStatusBanner);

            float bottomPanelY = bannerY + bannerH + 8f * u;
            BuildLocalChaosPanel(leftW, bottomPanelY, bodyH, u);
            BuildLanTipPanel(leftW, bottomPanelY, bodyH, u);

            // Right column: Host 2x2 action grid + settings panel + bottom disband/leave button
            _comboThemeApplied = false;
            var rightHeader = CreateTextBox(rightX, 0f, rightW, 24f * u, 13f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            rightHeader.Text = "房间操作";
            _roomView.AddObject(rightHeader);

            float gridTop = 28f * u;
            float gridColGap = 10f * u;
            float gridRowGap = 8f * u;
            float gridBtnW = (rightW - gridColGap) * 0.5f;
            float gridBtnH = 38f * u;
            float gridCol1X = rightX;
            float gridCol2X = rightX + gridBtnW + gridColGap;
            float gridRow1Y = gridTop;
            float gridRow2Y = gridTop + gridBtnH + gridRowGap;

            _btnHostNewSurvival = CreateCompactButton(
                "新建生存游戏...",
                gridCol1X, gridRow1Y, gridBtnW, gridBtnH, 11f * u,
                Color.FromArgb(235, 26, 62, 52),
                Color.FromArgb(220, 120, 210, 160),
                Color.White,
                () =>
                {
                    OpenHostSingleplayerMenu("房主正在配置新生存地图...", GameBridge.OpenMainMenuNewSurvival, rollSeed: true, HostLaunchKind.NewSurvival);
                });
            _roomView.AddObject(_btnHostNewSurvival);

            _btnHostLoadSave = CreateCompactButton(
                "从存档加载...",
                gridCol2X, gridRow1Y, gridBtnW, gridBtnH, 11f * u,
                Color.FromArgb(235, 26, 62, 52),
                Color.FromArgb(220, 120, 210, 160),
                Color.White,
                () =>
                {
                    OpenHostSingleplayerMenu("房主正在选择存档...", GameBridge.OpenMainMenuLoadSave, rollSeed: false, HostLaunchKind.LoadSave);
                });
            _roomView.AddObject(_btnHostLoadSave);

            _btnHostCustomMap = CreateCompactButton(
                "自定义地图...",
                gridCol1X, gridRow2Y, gridBtnW, gridBtnH, 11f * u,
                Color.FromArgb(235, 26, 62, 52),
                Color.FromArgb(220, 120, 210, 160),
                Color.White,
                () =>
                {
                    OpenHostSingleplayerMenu("房主正在选择自定义地图...", GameBridge.OpenMainMenuCustomMap, rollSeed: true, HostLaunchKind.CustomMap);
                });
            _roomView.AddObject(_btnHostCustomMap);

            _btnInviteSteam = CreateCompactButton(
                "邀请 Steam 好友",
                gridCol2X, gridRow2Y, gridBtnW, gridBtnH, 11f * u,
                Color.FromArgb(235, 28, 52, 78),
                Color.SteelBlue,
                Color.WhiteSmoke,
                InviteSteamClicked);
            _roomView.AddObject(_btnInviteSteam);

            float settingsPadX = 10f * u;
            float colGap = 12f * u;
            float colW = (rightW - settingsPadX * 2f - colGap) * 0.5f;
            float col1X = rightX + settingsPadX;
            float col2X = col1X + colW + colGap;

            float lblH = 15f * u;
            float cmbH = 24f * u;
            float settingsTop = gridRow2Y + gridBtnH + 12f * u;
            float row1LblY = settingsTop + 8f * u;
            float row1CmbY = row1LblY + lblH + 2f * u;
            float row2LblY = row1CmbY + cmbH + 8f * u;
            float row2CmbY = row2LblY + lblH + 2f * u;
            float row3LblY = row2CmbY + cmbH + 8f * u;
            float row3CmbY = row3LblY + lblH + 2f * u;
            float settingsH = (row3CmbY + cmbH + 10f * u) - settingsTop;

            float leaveBtnH = 38f * u;
            float leaveY = bodyH - leaveBtnH - 18f * u;
            float settingsBottom = settingsTop + settingsH;
            if (leaveY < settingsBottom + 10f * u)
                leaveY = settingsBottom + 10f * u;

            _roomSettingsPanelBg = CreateSolidBox(rightX, settingsTop, rightW, settingsH, PanelBgColor, BorderGoldColor, 1f);
            _roomSettingsPanelBg.Z = -10;
            _roomView.AddObject(_roomSettingsPanelBg);

            _lblGameMode = CreateTextBox(col1X, row1LblY, colW, lblH, 9f * u, FontStyle.Bold, Color.Khaki,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _lblGameMode.Text = "新局模式";
            _lblGameMode.Z = 5;
            _roomView.AddObject(_lblGameMode);

            _cmbGameMode = CreateNativeComboBox(
                new List<string> { "执政官共控", $"独立基地 ({CoopLimits.MaxFactions}阵营·最多{CoopLimits.MaxPlayers}人)" },
                CoopSessionManager.GameMode == CoopGameMode.MultiFaction ? 1 : 0,
                col1X, row1CmbY, colW, cmbH, idx =>
                {
                    CoopSessionManager.SetGameMode(idx == 1 ? CoopGameMode.MultiFaction : CoopGameMode.Archon);
                    RefreshUI();
                });
            _cmbGameMode.Z = 10;
            _roomView.AddObject(_cmbGameMode);

            _lblBalancePreset = CreateTextBox(col2X, row1LblY, colW, lblH, 9f * u, FontStyle.Bold, Color.Khaki,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _lblBalancePreset.Text = "新局预设";
            _lblBalancePreset.Z = 5;
            _roomView.AddObject(_lblBalancePreset);

            _cmbBalancePreset = CreateNativeComboBox(
                new List<string> { "联机均衡", "联机均衡+", "原版纯净" },
                PresetToComboIndex(CoopSessionManager.BalancePreset),
                col2X, row1CmbY, colW, cmbH, idx =>
                {
                    CoopSessionManager.SetBalancePreset(ComboIndexToPreset(idx));
                    RefreshUI();
                });
            _cmbBalancePreset.Z = 10;
            _roomView.AddObject(_cmbBalancePreset);

            _lblSpawnMode = CreateTextBox(col1X, row2LblY, colW, lblH, 9f * u, FontStyle.Bold, Color.LightCyan,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _lblSpawnMode.Text = "出生布局";
            _lblSpawnMode.Z = 5;
            _roomView.AddObject(_lblSpawnMode);

            _cmbSpawnMode = CreateNativeComboBox(
                new List<string> { "分离分城 (对称)", "聚集联城 (并网)" },
                CoopSessionManager.SpawnMode == MultiFactionSpawnMode.Clustered ? 1 : 0,
                col1X, row2CmbY, colW, cmbH, idx =>
                {
                    CoopSessionManager.SetSpawnMode(idx == 1 ? MultiFactionSpawnMode.Clustered : MultiFactionSpawnMode.Separated);
                    RefreshUI();
                });
            _cmbSpawnMode.Z = 10;
            _roomView.AddObject(_cmbSpawnMode);

            _lblDefeatRule = CreateTextBox(col2X, row2LblY, colW, lblH, 9f * u, FontStyle.Bold, Color.LightSkyBlue,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _lblDefeatRule.Text = "败北规则";
            _lblDefeatRule.Z = 5;
            _roomView.AddObject(_lblDefeatRule);

            _cmbDefeatRule = CreateNativeComboBox(
                new List<string> { "流亡交接 (全灭败)", "一损俱损 (单灭败)" },
                CoopSessionManager.DefeatRule == MultiFactionDefeatRule.AnyBaseLost ? 1 : 0,
                col2X, row2CmbY, colW, cmbH, idx =>
                {
                    CoopSessionManager.SetDefeatRule(idx == 1 ? MultiFactionDefeatRule.AnyBaseLost : MultiFactionDefeatRule.AllBasesLost);
                    RefreshUI();
                });
            _cmbDefeatRule.Z = 10;
            _roomView.AddObject(_cmbDefeatRule);

            var factionOptions = new List<string>(CoopLimits.MaxFactions);
            for (int f = 1; f <= CoopLimits.MaxFactions; f++)
                factionOptions.Add(CoopLimits.GetFactionDisplayName(f));

            _lblHostMyFaction = CreateTextBox(col1X, row3LblY, colW, lblH, 9f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _lblHostMyFaction.Text = "我的阵营 (自由选择)";
            _lblHostMyFaction.Z = 5;
            _roomView.AddObject(_lblHostMyFaction);

            _cmbHostMyFaction = CreateNativeComboBox(
                factionOptions,
                0,
                col1X, row3CmbY, colW, cmbH, idx =>
                {
                    byte targetFaction = (byte)(idx + 1);
                    if (targetFaction >= 1 && targetFaction <= CoopLimits.MaxFactions)
                    {
                        CoopSessionManager.RequestSeatSwap(targetFaction);
                        RefreshUI();
                    }
                });
            _cmbHostMyFaction.Z = 12;
            _roomView.AddObject(_cmbHostMyFaction);

            _btnRandomFactions = CreateCompactButton(
                "随机均匀分配",
                col2X,
                row3CmbY - 2f * u,
                colW,
                cmbH + 4f * u,
                9.5f * u,
                Color.FromArgb(230, 38, 52, 68),
                BorderGoldColor,
                Color.Gold,
                () =>
                {
                    CoopSessionManager.RandomizeFactionsEvenly();
                    RefreshUI();
                });
            _btnRandomFactions.Z = 10;
            _roomView.AddObject(_btnRandomFactions);

            _lblBalanceEnhance = CreateTextBox(col1X, row2LblY, rightW - settingsPadX * 2f, lblH, 9f * u, FontStyle.Bold, Color.Khaki,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _lblBalanceEnhance.Text = "平衡增强 (仅联机均衡生效)";
            _lblBalanceEnhance.Z = 5;
            _roomView.AddObject(_lblBalanceEnhance);

            _cmbBalanceEnhance = CreateNativeComboBox(
                new List<string> { "自动 (按人数, ≤3)", "2人增强", "3人增强" },
                BalanceEnhancementToIndex(CoopSessionManager.BalanceEnhancementPlayers),
                col1X, row2CmbY, rightW - settingsPadX * 2f, cmbH, idx =>
                {
                    CoopSessionManager.SetBalanceEnhancementPlayers(BalanceEnhancementFromIndex(idx));
                    RefreshUI();
                });
            _cmbBalanceEnhance.Z = 10;
            _roomView.AddObject(_cmbBalanceEnhance);

            _btnDisbandRoom = CreateCompactButton(
                "解散房间",
                rightX, leaveY, rightW, leaveBtnH, 11.5f * u,
                Color.FromArgb(235, 86, 28, 28),
                Color.IndianRed,
                Color.MistyRose,
                LeaveOrDisbandClicked);
            _btnDisbandRoom.HoverBg = Color.FromArgb(248, 122, 40, 40);
            _btnDisbandRoom.HoverBorder = Color.OrangeRed;
            _roomView.AddObject(_btnDisbandRoom);

            // Client controls share the right column when !IsHost
            float readyBtnH = 42f * u;
            _btnClientReady = CreateCompactButton(
                "进入准备状态",
                rightX, gridTop, rightW, readyBtnH, 12f * u,
                Color.FromArgb(235, 26, 74, 52),
                Color.SpringGreen,
                Color.White,
                ClientReadyClicked);
            _roomView.AddObject(_btnClientReady);

            float clientFactionY = gridTop + readyBtnH + 14f * u;
            _lblClientMyFaction = CreateTextBox(rightX, clientFactionY, rightW, lblH + 2f * u, 9.5f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _lblClientMyFaction.Text = "选择我的阵营 (同阵营共控同一基地)";
            _lblClientMyFaction.Z = 5;
            _roomView.AddObject(_lblClientMyFaction);

            _cmbClientMyFaction = CreateNativeComboBox(
                new List<string>(factionOptions),
                0,
                rightX, clientFactionY + lblH + 4f * u, rightW, cmbH + 2f * u, idx =>
                {
                    byte targetFaction = (byte)(idx + 1);
                    if (targetFaction >= 1 && targetFaction <= CoopLimits.MaxFactions)
                    {
                        CoopSessionManager.RequestSeatSwap(targetFaction);
                        RefreshUI();
                    }
                });
            _cmbClientMyFaction.Z = 12;
            _roomView.AddObject(_cmbClientMyFaction);

            float hintY = clientFactionY + lblH + cmbH + 18f * u;
            float hintH = Math.Max(120f * u, leaveY - hintY - 14f * u);
            _clientHintText = CreateTextBox(rightX, hintY, rightW, hintH, 10f * u, FontStyle.Regular, Color.LightGray,
                ContentAlignment.MiddleLeft, PanelBgColor, BorderDimColor, 1f);
            _roomView.AddObject(_clientHintText);

            _btnLeaveRoom = CreateCompactButton(
                "退出房间",
                rightX, leaveY, rightW, leaveBtnH, 11.5f * u,
                Color.FromArgb(235, 86, 28, 28),
                Color.IndianRed,
                Color.MistyRose,
                LeaveOrDisbandClicked);
            _btnLeaveRoom.HoverBg = Color.FromArgb(248, 122, 40, 40);
            _btnLeaveRoom.HoverBorder = Color.OrangeRed;
            _roomView.AddObject(_btnLeaveRoom);
        }

        private static void BuildLocalChaosPanel(float leftW, float panelY, float bodyH, float u)
        {
            _chaosAdjustButtons.Clear();
            float chaosH = Math.Max(112f * u, bodyH - panelY - 4f * u);
            _chaosPanel = new DXObject
            {
                X = 0f,
                Y = panelY,
                Width = leftW,
                Height = chaosH
            };
            _roomView.AddObject(_chaosPanel);

            _chaosPanelBg = CreateSolidBox(0f, 0f, leftW, chaosH, PanelBgColor, BorderDimColor, 1.5f);
            _chaosPanel.AddObject(_chaosPanelBg);

            _chaosTitleText = CreateTextBox(10f * u, 7f * u, 192f * u, 24f * u, 10f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _chaosTitleText.Text = "网络波动模拟 (本地测试)";
            _chaosPanelBg.AddObject(_chaosTitleText);

            _btnChaosToggle = CreateCompactButton("模拟: 已关闭", 206f * u, 7f * u, 90f * u, 24f * u, 9.5f * u,
                Color.FromArgb(220, 32, 38, 46), BorderDimColor, Color.Silver, () =>
                {
                    CoopSessionManager.ToggleLocalChaosEnabled();
                    RefreshUI();
                });
            _chaosPanelBg.AddObject(_btnChaosToggle);

            float presetX = 301f * u;
            _btnChaosPreset = CreateCompactButton("预设: 常规", presetX, 7f * u, leftW - presetX - 9f * u, 24f * u, 9.5f * u,
                Color.FromArgb(220, 26, 36, 48), BorderGoldColor, Color.Khaki, CycleChaosPresetClicked);
            _chaosPanelBg.AddObject(_btnChaosPreset);

            float row1Y = 36f * u;
            float row2Y = 63f * u;
            float row3Y = 90f * u;
            float labelW = 190f * u;
            float rowH = 23f * u;

            _chaosLatencyText = CreateTextBox(12f * u, row1Y, labelW, rowH, 9.5f * u, FontStyle.Regular, Color.WhiteSmoke,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _chaosPanelBg.AddObject(_chaosLatencyText);

            _chaosJitterText = CreateTextBox(12f * u, row2Y, labelW, rowH, 9.5f * u, FontStyle.Regular, Color.WhiteSmoke,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _chaosPanelBg.AddObject(_chaosJitterText);

            _chaosLossText = CreateTextBox(12f * u, row3Y, labelW, rowH, 9.5f * u, FontStyle.Regular, Color.WhiteSmoke,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _chaosPanelBg.AddObject(_chaosLossText);

            float btnStartX = 206f * u;
            float btnW = 44f * u;
            float btnGap = 4f * u;
            float btnH = 22f * u;

            AddChaosStepRow(row1Y, btnStartX, btnW, btnGap, btnH, u,
                new[] { ("-50", -50), ("-10", -10), ("+10", 10), ("+50", 50) },
                delta => AdjustChaosLatency(delta));

            AddChaosStepRow(row2Y, btnStartX, btnW, btnGap, btnH, u,
                new[] { ("-20", -20), ("-5", -5), ("+5", 5), ("+20", 20) },
                delta => AdjustChaosJitter(delta));

            AddChaosStepRow(row3Y, btnStartX, btnW, btnGap, btnH, u,
                new[] { ("-5%", -5), ("-1%", -1), ("+1%", 1), ("+5%", 5) },
                delta => AdjustChaosLossPercent(delta));

            _chaosClientNoteText = CreateTextBox(btnStartX, row1Y, leftW - btnStartX - 10f * u, row3Y + rowH - row1Y,
                9.5f * u, FontStyle.Regular, Color.LightSteelBlue, ContentAlignment.MiddleLeft,
                Color.FromArgb(180, 18, 25, 32), BorderDimColor, 1f);
            _chaosPanelBg.AddObject(_chaosClientNoteText);
        }

        private static void BuildLanTipPanel(float leftW, float panelY, float bodyH, float u)
        {
            float tipH = Math.Max(104f * u, bodyH - panelY - 2f * u);
            _lanTipPanel = new DXObject
            {
                X = 0f,
                Y = panelY,
                Width = leftW,
                Height = tipH,
                Visible = false
            };
            _roomView.AddObject(_lanTipPanel);

            var bg = CreateSolidBox(0f, 0f, leftW, tipH, PanelBgColor, BorderGoldColor, 1.2f);
            _lanTipPanel.AddObject(bg);

            float padX = 11f * u;
            float textW = leftW - padX * 2f;

            var titleLbl = CreateTextBox(padX, 7f * u, textW, 20f * u, 9.8f * u, FontStyle.Bold, Color.Khaki,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            titleLbl.Text = "联机通道建议：虚拟局域网推荐优先使用 Steam 房间";
            bg.AddObject(titleLbl);

            var bodyLbl = CreateTextBox(padX, 29f * u, textW, tipH - 35f * u, 9.2f * u, FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            bodyLbl.Text =
                "除非为真实物理局域网连接，或完全无法访问 Steam 好友服务器，\n" +
                "否则即便使用虚拟局域网，也建议通过 Steam 邀请通道建立房间：\n" +
                "Steam 通道兼容虚拟局域网传输，且可借用更高带宽加快同步重载下载。";
            bg.AddObject(bodyLbl);
        }

        private static void AddChaosStepRow(
            float y, float startX, float w, float gap, float h, float u,
            (string Text, int Delta)[] steps, Action<int> onDelta)
        {
            Color bg = Color.FromArgb(230, 28, 36, 44);
            Color border = Color.FromArgb(180, 110, 130, 150);
            for (int i = 0; i < steps.Length; i++)
            {
                int d = steps[i].Delta;
                var b = CreateCompactButton(steps[i].Text, startX + i * (w + gap), y, w, h, 9f * u,
                    bg, border, Color.WhiteSmoke, () => onDelta(d));
                _chaosAdjustButtons.Add(b);
                _chaosPanelBg.AddObject(b);
            }
        }

        private static void RefreshUI()
        {
            if (_window == null || _isClosing) return;

            bool inSession = CoopSessionManager.IsSessionActive;
            RefreshHeaderAndConnections(inSession);

            _entryView.Visible = !inSession;
            _roomView.Visible = inSession;

            if (!inSession)
            {
                RefreshEntryView();
            }
            else
            {
                RefreshRoomView();
            }
        }

        private static void RefreshEntryView()
        {
            LanEndpointStore.EnsureLoaded();

            string lastAddress = LanEndpointStore.LastJoinAddress;
            bool hasLastAddress = !string.IsNullOrWhiteSpace(lastAddress);
            if (_btnJoinLast != null)
            {
                _btnJoinLast.Enabled = hasLastAddress;
                if (hasLastAddress)
                {
                    SetCompactButtonStyle(_btnJoinLast, "加入上次",
                        Color.FromArgb(235, 28, 54, 68), Color.FromArgb(248, 42, 82, 102),
                        BorderGoldColor, Color.Gold, Color.WhiteSmoke);
                }
                else
                {
                    SetCompactButtonStyle(_btnJoinLast, "加入上次",
                        Color.FromArgb(210, 24, 30, 36), Color.FromArgb(210, 24, 30, 36),
                        BorderDimColor, BorderDimColor, Color.Gray);
                }
            }
            SetDynamicText(_lastLanAddressText,
                hasLastAddress ? $"上次地址: {lastAddress}" : "上次地址: 无",
                textColor: hasLastAddress ? Color.LightGreen : Color.Silver);

            var probe = _lastProbe;
            if (probe != null && probe.IsOnline)
            {
                bool joinable = probe.PlayerCount < probe.MaxPlayers;
                string phaseLabel = DescribePhase((LobbyRoomPhase)probe.RoomPhase);
                SetDynamicText(
                    _probeCardText,
                    $"  检测到本地房主 (127.0.0.1:27099)\n" +
                    $"  房主: {probe.HostName}   |   人数: {probe.PlayerCount} / {probe.MaxPlayers}\n" +
                    $"  状态: {phaseLabel}",
                    textColor: joinable ? Color.LightGreen : Color.Orange,
                    borderColor: joinable ? Color.SpringGreen : Color.OrangeRed);
                _btnJoinLoopback.Enabled = joinable;
                ApplyHostLaunchButtonStyle(_btnJoinLoopback, joinable ? "加入本地房间" : "本地房间已满", joinable);
            }
            else
            {
                SetDynamicText(
                    _probeCardText,
                    "  未检测到本地房主 (127.0.0.1:27099)\n" +
                    "  请先在另一窗口点击 [创建本地测试房间]，\n" +
                    "  或等待 1.5 秒自动探测。",
                    textColor: Color.Silver,
                    borderColor: BorderDimColor);
                _btnJoinLoopback.Enabled = false;
                ApplyHostLaunchButtonStyle(_btnJoinLoopback, "暂未检测到主机", false);
            }

            SetDynamicText(_entryMessageText, _entryStatusMessage ?? string.Empty);
        }

        private static void OnSlotActionClicked(int rowIndex, byte archonTargetSlot)
        {
            if (rowIndex < 0 || rowIndex >= _slots.Length) return;
            if (CoopSessionManager.GameMode == CoopGameMode.MultiFaction)
            {
                var row = _slots[rowIndex];
                if (row == null || row.BoundTransportPlayerId == 0) return;
                byte curFaction = row.BoundFactionId >= 1 && row.BoundFactionId <= CoopLimits.MaxFactions
                    ? row.BoundFactionId
                    : (byte)1;
                byte nextFaction = (byte)((curFaction % CoopLimits.MaxFactions) + 1);
                if (CoopSessionManager.Transport != null && CoopSessionManager.Transport.IsHost)
                    CoopSessionManager.RequestHostAssignFaction(row.BoundTransportPlayerId, nextFaction);
                else if (CoopSessionManager.Transport != null && row.BoundTransportPlayerId == CoopSessionManager.Transport.LocalPlayerId)
                    CoopSessionManager.RequestSeatSwap(nextFaction);
                RefreshUI();
                return;
            }

            CoopSessionManager.RequestSeatSwap(archonTargetSlot);
        }

        private static void RefreshRoomView()
        {
            bool isHost = CoopSessionManager.Transport.IsHost;
            byte localId = CoopSessionManager.Transport.LocalPlayerId;
            var peers = CoopSessionManager.GetEffectivePeers();

            bool isMultiFaction = CoopSessionManager.GameMode == CoopGameMode.MultiFaction;
            bool isBalanced = CoopSessionManager.BalancePreset == CoopBalancePreset.Balanced;
            var linkSnapshots = CoopSessionManager.GetRoomPeerConnectionSnapshots();
            if (isMultiFaction)
            {
                var fCounts = CoopSessionManager.GetFactionMemberCounts();
                var sb = new System.Text.StringBuilder();
                for (int f = 1; f <= CoopLimits.MaxFactions; f++)
                {
                    if (f > 1) sb.Append('/');
                    sb.Append("阵营").Append(f).Append(':').Append(fCounts[f]);
                }
                SetDynamicText(_rosterHeaderText, $"房间成员 ({peers.Count}/{CoopLimits.MaxPlayers}) — 独立基地 ({sb})");
            }
            else
            {
                SetDynamicText(_rosterHeaderText, $"房间成员 ({peers.Count} / {CoopLimits.MaxPlayers}) — 执政官共控模式");
            }

            byte localSlot = CoopSessionManager.GetFactionSlotForTransportId(localId);
            bool inLobbyEditable = CoopSessionManager.IsSessionActive
                && !CoopSessionManager.IsInSyncedLevel
                && CoopSessionManager.RoomPhase == LobbyRoomPhase.InLobby
                && localId != 0;
            bool canSwapSeat = inLobbyEditable && localSlot <= CoopSessionManager.MaxFactionSlots;
            int maxSwapSlot = CoopSessionManager.MaxFactionSlots;

            var linkSnapshots = CoopSessionManager.GetRoomPeerConnectionSnapshots();
            if (isMultiFaction)
            {
                var sortedPeers = new List<PeerInfo>(peers.Count);
                for (int i = 0; i < peers.Count; i++)
                {
                    if (peers[i] != null) sortedPeers.Add(peers[i]);
                }
                sortedPeers.Sort((a, b) => a.PlayerId.CompareTo(b.PlayerId));

                for (int i = 0; i < CoopLimits.MaxPlayers; i++)
                {
                    var row = _slots[i];
                    PeerInfo match = i < sortedPeers.Count ? sortedPeers[i] : null;
                    if (match != null)
                    {
                        bool isMe = match.PlayerId == localId;
                        bool isSlotHost = match.PlayerId == 1;
                        byte factionId = match.EffectiveFactionSlot;
                        if (factionId < 1 || factionId > CoopLimits.MaxFactions) factionId = 1;
                        row.BoundTransportPlayerId = match.PlayerId;
                        row.BoundFactionId = factionId;

                        Color factionColor = CoopLimits.GetFactionColor(factionId);
                        SetSolidBoxColors(row.Background, SlotBgActiveColor, isMe ? factionColor : BorderGoldColor);
                        SetSolidBoxColors(row.Swatch, factionColor, Color.Transparent);

                        SetDynamicText(row.NameLabel,
                            $"P{match.PlayerId} [{CoopLimits.GetFactionShortLabel(factionId)}] · {match.PlayerName}{(isMe ? " (我)" : "")}",
                            textColor: Color.WhiteSmoke);
                        UpdateSlotLinkLabel(row.LinkLabel, match.PlayerId, linkSnapshots);

                        if (isSlotHost)
                            SetDynamicText(row.RoleBadge, "★ 房主", textColor: Color.Gold);
                        else if (match.IsReady)
                            SetDynamicText(row.RoleBadge, "✓ 已准备", textColor: Color.SpringGreen);
                        else
                            SetDynamicText(row.RoleBadge, "○ 未准备", textColor: Color.Orange);

                        if (row.SwapButton != null)
                        {
                            row.SwapButton.Visible = inLobbyEditable && (isMe || isHost);
                            if (row.SwapButton.Visible)
                            {
                                SetCompactButtonStyle(
                                    row.SwapButton,
                                    $"阵营{factionId} ▸",
                                    Color.FromArgb(225, 28, 42, 58),
                                    Color.FromArgb(240, 46, 72, 100),
                                    factionColor,
                                    Color.Gold,
                                    factionColor);
                            }
                        }
                    }
                    else
                    {
                        row.BoundTransportPlayerId = 0;
                        row.BoundFactionId = 0;
                        SetSolidBoxColors(row.Background, SlotBgEmptyColor, BorderDimColor);
                        SetSolidBoxColors(row.Swatch, Color.FromArgb(65, Color.Gray), Color.Transparent);
                        SetDynamicText(row.NameLabel, $"空位 {i + 1}（等待玩家加入，可任选阵营）", textColor: Color.DimGray);
                        if (row.LinkLabel != null) row.LinkLabel.Visible = false;
                        SetDynamicText(row.RoleBadge, "空位", textColor: Color.DimGray);
                        if (row.SwapButton != null)
                            row.SwapButton.Visible = false;
                    }
                }
            }
            else
            {
                for (int i = 0; i < CoopLimits.MaxPlayers; i++)
                {
                    byte slotFactionId = (byte)(i + 1);
                    PeerInfo match = null;
                    foreach (var p in peers)
                    {
                        if (p != null && p.EffectiveFactionSlot == slotFactionId) { match = p; break; }
                    }

                    var row = _slots[i];
                    row.BoundTransportPlayerId = match != null ? match.PlayerId : (byte)0;
                    row.BoundFactionId = slotFactionId;
                    if (match != null)
                    {
                        bool isMe = match.PlayerId == localId;
                        bool isSlotHost = match.PlayerId == 1;
                        Color slotColor = CoopLimits.GetPlayerColor(slotFactionId);
                        SetSolidBoxColors(row.Background, SlotBgActiveColor, isMe ? slotColor : BorderGoldColor);
                        SetSolidBoxColors(row.Swatch, slotColor, Color.Transparent);

                        SetDynamicText(row.NameLabel, $"P{slotFactionId} · {match.PlayerName}{(isMe ? " (我)" : "")}",
                            textColor: Color.WhiteSmoke);
                        UpdateSlotLinkLabel(row.LinkLabel, match.PlayerId, linkSnapshots);

                        if (isSlotHost)
                        {
                            SetDynamicText(row.RoleBadge, "★ 房主", textColor: Color.Gold);
                        }
                        else if (match.IsReady)
                        {
                            SetDynamicText(row.RoleBadge, "✓ 已准备", textColor: Color.SpringGreen);
                        }
                        else
                        {
                            SetDynamicText(row.RoleBadge, "○ 未准备", textColor: Color.Orange);
                        }

                        if (row.SwapButton != null)
                        {
                            row.SwapButton.Visible = canSwapSeat && !isMe && slotFactionId <= maxSwapSlot;
                            if (row.SwapButton.Visible)
                            {
                                SetCompactButtonStyle(
                                    row.SwapButton,
                                    "互换",
                                    Color.FromArgb(225, 28, 42, 58),
                                    Color.FromArgb(240, 46, 72, 100),
                                    BorderGoldColor,
                                    Color.Gold,
                                    Color.WhiteSmoke);
                            }
                        }
                    }
                    else
                    {
                        SetSolidBoxColors(row.Background, SlotBgEmptyColor, BorderDimColor);
                        SetSolidBoxColors(row.Swatch, Color.FromArgb(90, CoopLimits.GetPlayerColor(slotFactionId)), Color.Transparent);

                        SetDynamicText(row.NameLabel, $"P{slotFactionId} · 空位（等待玩家加入）",
                            textColor: Color.DimGray);
                        if (row.LinkLabel != null) row.LinkLabel.Visible = false;
                        SetDynamicText(row.RoleBadge, "空位", textColor: Color.DimGray);

                        if (row.SwapButton != null)
                        {
                            row.SwapButton.Visible = canSwapSeat && slotFactionId != localSlot && slotFactionId <= maxSwapSlot;
                            if (row.SwapButton.Visible)
                            {
                                SetCompactButtonStyle(
                                    row.SwapButton,
                                    "移至此",
                                    Color.FromArgb(225, 28, 42, 58),
                                    Color.FromArgb(240, 46, 72, 100),
                                    BorderDimColor,
                                    Color.Gold,
                                    Color.LightGray);
                            }
                        }
                    }
                }
            }

            UpdateRoomBanner(isHost, peers.Count);

            _btnInviteSteam.Visible = isHost;
            _btnHostLoadSave.Visible = isHost;
            _btnHostNewSurvival.Visible = isHost;
            _btnHostCustomMap.Visible = isHost;
            if (_roomSettingsPanelBg != null) _roomSettingsPanelBg.Visible = isHost;
            if (_lblGameMode != null) _lblGameMode.Visible = isHost;
            if (_cmbGameMode != null) _cmbGameMode.Visible = isHost;
            if (_lblBalancePreset != null) _lblBalancePreset.Visible = isHost;
            if (_cmbBalancePreset != null) _cmbBalancePreset.Visible = isHost;
            if (_lblSpawnMode != null) _lblSpawnMode.Visible = isHost && isMultiFaction;
            if (_cmbSpawnMode != null) _cmbSpawnMode.Visible = isHost && isMultiFaction;
            if (_lblDefeatRule != null) _lblDefeatRule.Visible = isHost && isMultiFaction;
            if (_cmbDefeatRule != null) _cmbDefeatRule.Visible = isHost && isMultiFaction;
            if (_lblHostMyFaction != null) _lblHostMyFaction.Visible = isHost && isMultiFaction;
            if (_cmbHostMyFaction != null) _cmbHostMyFaction.Visible = isHost && isMultiFaction;
            if (_btnRandomFactions != null)
            {
                _btnRandomFactions.Visible = isHost && isMultiFaction;
                bool canRandom = inLobbyEditable && peers.Count >= 2;
                _btnRandomFactions.Enabled = canRandom;
                if (canRandom)
                {
                    SetCompactButtonStyle(_btnRandomFactions, "随机均匀分配",
                        Color.FromArgb(230, 38, 52, 68), Color.FromArgb(245, 56, 78, 102),
                        BorderGoldColor, Color.Gold, Color.Gold);
                }
                else
                {
                    SetCompactButtonStyle(_btnRandomFactions, "随机均匀分配",
                        Color.FromArgb(210, 24, 30, 36), Color.FromArgb(210, 24, 30, 36),
                        BorderDimColor, BorderDimColor, Color.Gray);
                }
            }
            if (_lblBalanceEnhance != null) _lblBalanceEnhance.Visible = isHost && isBalanced && !isMultiFaction;
            if (_cmbBalanceEnhance != null) _cmbBalanceEnhance.Visible = isHost && isBalanced && !isMultiFaction;
            if (_lblClientMyFaction != null) _lblClientMyFaction.Visible = !isHost && isMultiFaction;
            if (_cmbClientMyFaction != null) _cmbClientMyFaction.Visible = !isHost && isMultiFaction;
            if (!isHost || !isMultiFaction)
            {
                try { _cmbSpawnMode?.ListView?.RemoveFromScene(); } catch { }
                try { _cmbDefeatRule?.ListView?.RemoveFromScene(); } catch { }
                try { _cmbHostMyFaction?.ListView?.RemoveFromScene(); } catch { }
            }
            if (isHost || !isMultiFaction)
            {
                try { _cmbClientMyFaction?.ListView?.RemoveFromScene(); } catch { }
            }
            if (!isHost || !isBalanced || isMultiFaction)
            {
                try { _cmbBalanceEnhance?.ListView?.RemoveFromScene(); } catch { }
            }
            if (!isHost)
            {
                try { _cmbGameMode?.ListView?.RemoveFromScene(); } catch { }
                try { _cmbBalancePreset?.ListView?.RemoveFromScene(); } catch { }
            }
            _btnDisbandRoom.Visible = isHost;

            _btnClientReady.Visible = !isHost;
            _clientHintText.Visible = !isHost;
            _btnLeaveRoom.Visible = !isHost;

            string presetDesc = CoopBalanceManager.DescribePreset(CoopSessionManager.BalancePreset);
            EnsureComboBoxThemeApplied();

            if (isHost)
            {
                var unwrapped = CoopSessionManager.UnwrapTransport();
                bool isSteam = unwrapped is SteamP2PTransport;
                var steamTrans = unwrapped as SteamP2PTransport;
                bool lobbyValid = steamTrans != null && steamTrans.CurrentLobbyId.IsValid();
                string lobbyErr = steamTrans?.LobbyError;
                if (string.IsNullOrEmpty(lobbyErr))
                    lobbyErr = CoopSessionManager.SteamLobbyError;
                bool hasLobbyErr = isSteam && !lobbyValid && !string.IsNullOrEmpty(lobbyErr);
                bool inviteEnabled = isSteam && (lobbyValid || hasLobbyErr);
                _btnInviteSteam.Enabled = inviteEnabled;
                string inviteText = hasLobbyErr
                    ? "大厅创建失败"
                    : ((isSteam && !lobbyValid) ? "正在创建大厅..." : "邀请 Steam 好友");
                if (hasLobbyErr)
                {
                    SetCompactButtonStyle(_btnInviteSteam, inviteText,
                        Color.FromArgb(235, 96, 30, 28), Color.FromArgb(248, 130, 42, 38),
                        Color.OrangeRed, Color.Gold, Color.White);
                }
                else if (inviteEnabled)
                {
                    SetCompactButtonStyle(_btnInviteSteam, inviteText,
                        Color.FromArgb(235, 28, 52, 78), Color.FromArgb(248, 42, 76, 112),
                        Color.SteelBlue, Color.Gold, Color.WhiteSmoke);
                }
                else
                {
                    SetCompactButtonStyle(_btnInviteSteam, inviteText,
                        Color.FromArgb(210, 24, 30, 36), Color.FromArgb(210, 24, 30, 36),
                        BorderDimColor, BorderDimColor, Color.Gray);
                }

                bool canStart = CoopSessionManager.CanHostStartGame;
                bool modeReady = CoopSessionManager.CanLaunchCurrentMode(out _);
                bool hasSaves = GameBridge.HasAnySaveGames();

                bool canLoadSave = canStart && hasSaves;
                bool canNewSurvival = canStart && modeReady;
                bool canCustomMap = canStart && modeReady;

                _btnHostLoadSave.Enabled = canLoadSave;
                _btnHostNewSurvival.Enabled = canNewSurvival;
                _btnHostCustomMap.Enabled = canCustomMap;

                ApplyHostLaunchButtonStyle(_btnHostNewSurvival, "新建生存游戏...", canNewSurvival);
                ApplyHostLaunchButtonStyle(_btnHostLoadSave, "从存档加载...", canLoadSave);
                ApplyHostLaunchButtonStyle(_btnHostCustomMap, "自定义地图...", canCustomMap);

                _suppressComboEvents = true;
                try
                {
                    if (_cmbGameMode != null)
                    {
                        int desired = isMultiFaction ? 1 : 0;
                        if (_cmbGameMode.SelectedIndex != desired)
                        {
                            ResetComboTextSurface(_cmbGameMode);
                            _cmbGameMode.SelectedIndex = desired;
                        }
                    }
                    if (_cmbBalancePreset != null)
                    {
                        int desired = PresetToComboIndex(CoopSessionManager.BalancePreset);
                        if (_cmbBalancePreset.SelectedIndex != desired)
                        {
                            ResetComboTextSurface(_cmbBalancePreset);
                            _cmbBalancePreset.SelectedIndex = desired;
                        }
                    }
                    if (_cmbSpawnMode != null)
                    {
                        int desired = CoopSessionManager.SpawnMode == MultiFactionSpawnMode.Clustered ? 1 : 0;
                        if (_cmbSpawnMode.SelectedIndex != desired)
                        {
                            ResetComboTextSurface(_cmbSpawnMode);
                            _cmbSpawnMode.SelectedIndex = desired;
                        }
                    }
                    if (_cmbDefeatRule != null)
                    {
                        int desired = CoopSessionManager.DefeatRule == MultiFactionDefeatRule.AnyBaseLost ? 1 : 0;
                        if (_cmbDefeatRule.SelectedIndex != desired)
                        {
                            ResetComboTextSurface(_cmbDefeatRule);
                            _cmbDefeatRule.SelectedIndex = desired;
                        }
                    }
                    if (_cmbHostMyFaction != null && isMultiFaction)
                    {
                        int desired = Math.Max(0, Math.Min(CoopLimits.MaxFactions - 1, localSlot - 1));
                        if (_cmbHostMyFaction.SelectedIndex != desired)
                        {
                            ResetComboTextSurface(_cmbHostMyFaction);
                            _cmbHostMyFaction.SelectedIndex = desired;
                        }
                    }
                    if (_cmbBalanceEnhance != null)
                    {
                        int desired = BalanceEnhancementToIndex(CoopSessionManager.BalanceEnhancementPlayers);
                        if (_cmbBalanceEnhance.SelectedIndex != desired)
                        {
                            ResetComboTextSurface(_cmbBalanceEnhance);
                            _cmbBalanceEnhance.SelectedIndex = desired;
                        }
                    }
                }
                finally
                {
                    _suppressComboEvents = false;
                }
            }
            else
            {
                var localPeer = CoopSessionManager.LocalPeer;
                bool ready = localPeer != null && localPeer.IsReady;
                bool joined = CoopSessionManager.Transport.LocalPlayerId != 0;
                _btnClientReady.Enabled = joined;
                if (!joined)
                {
                    SetCompactButtonStyle(_btnClientReady, "正在连接房主...",
                        Color.FromArgb(210, 24, 30, 36), Color.FromArgb(210, 24, 30, 36),
                        BorderDimColor, BorderDimColor, Color.Gray);
                }
                else if (ready)
                {
                    SetCompactButtonStyle(_btnClientReady, "取消准备",
                        Color.FromArgb(235, 92, 68, 24), Color.FromArgb(248, 124, 92, 34),
                        Color.Goldenrod, Color.Gold, Color.White);
                }
                else
                {
                    SetCompactButtonStyle(_btnClientReady, "进入准备状态",
                        Color.FromArgb(235, 26, 74, 52), Color.FromArgb(248, 38, 104, 74),
                        Color.SpringGreen, Color.Gold, Color.White);
                }

                if (_cmbClientMyFaction != null && isMultiFaction)
                {
                    _cmbClientMyFaction.Enabled = inLobbyEditable;
                    _suppressComboEvents = true;
                    try
                    {
                        int desired = Math.Max(0, Math.Min(CoopLimits.MaxFactions - 1, localSlot - 1));
                        if (_cmbClientMyFaction.SelectedIndex != desired)
                        {
                            ResetComboTextSurface(_cmbClientMyFaction);
                            _cmbClientMyFaction.SelectedIndex = desired;
                        }
                    }
                    finally
                    {
                        _suppressComboEvents = false;
                    }
                }

                string defeatDesc = CoopSessionManager.DefeatRule == MultiFactionDefeatRule.AnyBaseLost
                    ? "一损俱损 (任意基地沦陷即败)"
                    : "流亡交接 (全灭败·沦陷并入存活阵营)";
                string spawnDesc = CoopSessionManager.SpawnMode == MultiFactionSpawnMode.Clustered
                    ? "聚集联城 (18~24格并网)"
                    : "分离分城 (85~105格对称)";
                int occupiedBases = CoopSessionManager.GetOccupiedFactionSlotsSorted().Length;
                string modeDesc = isMultiFaction
                    ? $"\n  合作模式: 独立基地 (当前 {occupiedBases} 基地 / 最多 {CoopLimits.MaxFactions} 阵营)\n  出生布局: {spawnDesc}\n  败北规则: {defeatDesc}"
                    : "\n  合作模式: 执政官共控";

                SetDynamicText(_clientHintText, (CoopSessionManager.RoomPhase == LobbyRoomPhase.InGame
                    ? "  房主当前正在对局中，\n  等待房主返回大厅或同步重连。"
                    : "  点击上方按钮切换准备状态。\n  全员准备后房主即可选图或读档，\n  加载完毕后将自动同步并开始。")
                    + $"{modeDesc}\n  新生存预设: {presetDesc}");
            }

            RefreshLocalChaosPanel(isHost);
            if (_lanTipPanel != null)
                _lanTipPanel.Visible = CoopSessionManager.IsLanSession;
        }

        private static void RefreshLocalChaosPanel(bool isHost)
        {
            if (_chaosPanel == null) return;
            bool isLocal = CoopSessionManager.IsLocalLoopbackSession;
            _chaosPanel.Visible = isLocal;
            if (!isLocal) return;

            bool enabled = CoopSessionManager.LocalChaosEnabled;
            int lat = CoopSessionManager.LocalChaosLatencyMs;
            int jit = CoopSessionManager.LocalChaosJitterMs;
            double loss = CoopSessionManager.LocalChaosLossRate;
            bool lockedByEnv = CoopSessionManager.IsLocalChaosLockedByEnv;
            bool canEdit = isHost && !lockedByEnv;

            SetSolidBoxColors(_chaosPanelBg, PanelBgColor, enabled ? Color.Orange : BorderDimColor);
            SetDynamicText(_chaosTitleText,
                enabled ? "网络波动模拟 (模拟中)" : "网络波动模拟 (本地测试)",
                textColor: enabled ? Color.Orange : Color.Gold);

            int estRtt = lat * 2 + jit;
            SetDynamicText(_chaosLatencyText, $"单向延迟: {lat} ms (RTT~{estRtt}ms)",
                textColor: enabled ? Color.WhiteSmoke : Color.Silver);
            SetDynamicText(_chaosJitterText, $"随机抖动: 0~{jit} ms",
                textColor: enabled ? Color.WhiteSmoke : Color.Silver);
            SetDynamicText(_chaosLossText, $"随机丢包: {loss * 100.0:0.#} %",
                textColor: enabled ? Color.WhiteSmoke : Color.Silver);

            _btnChaosToggle.Visible = canEdit;
            _btnChaosPreset.Visible = canEdit;
            foreach (var b in _chaosAdjustButtons)
            {
                b.Visible = canEdit;
            }

            if (canEdit)
            {
                _chaosClientNoteText.Visible = false;
                if (enabled)
                {
                    SetCompactButtonStyle(_btnChaosToggle, "模拟: 已开启",
                        Color.FromArgb(220, 140, 74, 18), Color.FromArgb(240, 178, 96, 26),
                        Color.Orange, Color.Gold, Color.White);
                }
                else
                {
                    SetCompactButtonStyle(_btnChaosToggle, "模拟: 已关闭",
                        Color.FromArgb(220, 34, 42, 50), Color.FromArgb(235, 50, 62, 74),
                        BorderDimColor, Color.Silver, Color.Silver);
                }

                string presetName = DetectChaosPresetName(lat, jit, loss);
                SetCompactButtonStyle(_btnChaosPreset, $"预设: {presetName}",
                    Color.FromArgb(220, 26, 40, 54), Color.FromArgb(240, 38, 58, 78),
                    BorderGoldColor, Color.Gold, Color.Khaki);
            }
            else
            {
                _chaosClientNoteText.Visible = true;
                string note = lockedByEnv
                    ? "  已由环境变量 TABCOOP_CHAOS\n  锁定参数，界面不可修改。"
                    : (enabled
                        ? "  当前已开启（由房主同步）\n  双向均已应用相同延迟/丢包，\n  顶部状态栏可查看实时 RTT。"
                        : "  当前未开启（由房主同步）\n  房主可在左侧实时开启并调参。");
                SetDynamicText(_chaosClientNoteText, note,
                    textColor: enabled ? Color.Orange : Color.LightSteelBlue,
                    borderColor: enabled ? Color.Orange : BorderDimColor);
            }
        }

        private static string DetectChaosPresetName(int lat, int jit, double loss)
        {
            foreach (var p in ChaosPresets)
            {
                if (p.LatencyMs == lat && p.JitterMs == jit && Math.Abs(p.LossRate - loss) < 0.0005)
                    return p.Name;
            }
            return "自定义";
        }

        private static void CycleChaosPresetClicked()
        {
            if (!CoopSessionManager.IsLocalLoopbackSession || !CoopSessionManager.Transport.IsHost || CoopSessionManager.IsLocalChaosLockedByEnv)
                return;

            int curIdx = -1;
            for (int i = 0; i < ChaosPresets.Length; i++)
            {
                var p = ChaosPresets[i];
                if (p.LatencyMs == CoopSessionManager.LocalChaosLatencyMs
                    && p.JitterMs == CoopSessionManager.LocalChaosJitterMs
                    && Math.Abs(p.LossRate - CoopSessionManager.LocalChaosLossRate) < 0.0005)
                {
                    curIdx = i;
                    break;
                }
            }
            int nextIdx = (curIdx + 1) % ChaosPresets.Length;
            var next = ChaosPresets[nextIdx];
            CoopSessionManager.SetLocalChaosSettings(true, next.LatencyMs, next.JitterMs, next.LossRate);
            RefreshUI();
        }

        private static void AdjustChaosLatency(int deltaMs)
        {
            CoopSessionManager.SetLocalChaosSettings(
                CoopSessionManager.LocalChaosEnabled,
                CoopSessionManager.LocalChaosLatencyMs + deltaMs,
                CoopSessionManager.LocalChaosJitterMs,
                CoopSessionManager.LocalChaosLossRate);
            RefreshUI();
        }

        private static void AdjustChaosJitter(int deltaMs)
        {
            CoopSessionManager.SetLocalChaosSettings(
                CoopSessionManager.LocalChaosEnabled,
                CoopSessionManager.LocalChaosLatencyMs,
                CoopSessionManager.LocalChaosJitterMs + deltaMs,
                CoopSessionManager.LocalChaosLossRate);
            RefreshUI();
        }

        private static void AdjustChaosLossPercent(int deltaPct)
        {
            double nextLoss = CoopSessionManager.LocalChaosLossRate + deltaPct / 100.0;
            CoopSessionManager.SetLocalChaosSettings(
                CoopSessionManager.LocalChaosEnabled,
                CoopSessionManager.LocalChaosLatencyMs,
                CoopSessionManager.LocalChaosJitterMs,
                nextLoss);
            RefreshUI();
        }

        private static void UpdateRoomBanner(bool isHost, int peerCount)
        {
            if (CoopSessionManager.HasVersionMismatch)
            {
                SetDynamicText(_roomStatusBanner,
                    $"{CoopSessionManager.VersionMismatchSummary}\n请双方更新至完全一致的 Mod 版本后再开始游戏",
                    textColor: Color.OrangeRed, borderColor: Color.OrangeRed);
                return;
            }

            if (!string.IsNullOrEmpty(CoopSessionManager.SteamLobbyError))
            {
                string hintLine = isHost
                    ? "请点击右侧 [大厅创建失败] 查看排查建议，或解散房间重试"
                    : "请确认 Steam 在线状态与网络连接正常，或退出后重新接受邀请";
                SetDynamicText(_roomStatusBanner,
                    $"{CoopSessionManager.SteamLobbyError}\n{hintLine}",
                    textColor: Color.OrangeRed, borderColor: Color.OrangeRed);
                return;
            }

            if (isHost)
            {
                if (!CoopSessionManager.HasJoinedClient)
                {
                    SetDynamicText(_roomStatusBanner,
                        "等待至少 1 名客机加入房间后，方可开启或读取游戏",
                        textColor: Color.Orange, borderColor: Color.Orange);
                }
                else if (!CoopSessionManager.AreAllClientsReady)
                {
                    SetDynamicText(_roomStatusBanner,
                        $"已有 {peerCount} 名玩家在房间，等待所有客机进入准备状态...",
                        textColor: Color.Gold, borderColor: Color.Goldenrod);
                }
                else if (!CoopSessionManager.CanLaunchCurrentMode(out string modeBlock))
                {
                    SetDynamicText(_roomStatusBanner, modeBlock, textColor: Color.OrangeRed, borderColor: Color.OrangeRed);
                }
                else
                {
                    string presetLabel = CoopBalanceManager.DescribePreset(CoopSessionManager.BalancePreset);
                    if (CoopSessionManager.GameMode == CoopGameMode.MultiFaction)
                    {
                        int baseCount = CoopSessionManager.GetOccupiedFactionSlotsSorted().Length;
                        SetDynamicText(_roomStatusBanner,
                            $"全员已准备就绪！将仅为有人选择的 {baseCount} 个阵营生成基地\n新生存预设: {presetLabel}（可在右侧自由选阵营或随机均匀分配）",
                            textColor: Color.SpringGreen, borderColor: Color.SpringGreen);
                    }
                    else
                    {
                        string enhLabel = CoopSessionManager.BalancePreset == CoopBalancePreset.Balanced
                            ? $" / 增强 {CoopSessionManager.GetEffectiveBalanceEnhancementPlayers()}人"
                            : string.Empty;
                        SetDynamicText(_roomStatusBanner,
                            $"全员已准备就绪！请在右侧开启游戏\n新生存预设: {presetLabel}{enhLabel}（读原版档/自定义图固定为执政官原版）",
                            textColor: Color.SpringGreen, borderColor: Color.SpringGreen);
                    }
                }
                return;
            }

            if (CoopSessionManager.Transport.LocalPlayerId == 0)
            {
                SetDynamicText(_roomStatusBanner,
                    "正在与房主建立联机握手...",
                    textColor: Color.Gold, borderColor: Color.Goldenrod);
                return;
            }

            if (CoopSessionManager.RoomPhase == LobbyRoomPhase.HostSelectingMenu)
            {
                SetDynamicText(_roomStatusBanner,
                    string.IsNullOrEmpty(CoopSessionManager.HostActionHint)
                        ? "房主正在选择地图或存档..."
                        : CoopSessionManager.HostActionHint,
                    textColor: Color.Cyan, borderColor: Color.Cyan);
                return;
            }

            if (CoopSessionManager.TryGetSnapshotProgressUiState(out var snapUi) && snapUi.Active)
            {
                SetDynamicText(_roomStatusBanner,
                    $"{snapUi.Title} — {snapUi.Detail}",
                    textColor: Color.Cyan, borderColor: Color.DeepSkyBlue);
                return;
            }

            if (CoopSessionManager.RoomPhase == LobbyRoomPhase.HostLoadingLevel)
            {
                SetDynamicText(_roomStatusBanner,
                    "房主正在加载游戏，即将自动接收存档快照并同步进入...",
                    textColor: Color.Cyan, borderColor: Color.Cyan);
                return;
            }

            bool meReady = CoopSessionManager.LocalPeer != null && CoopSessionManager.LocalPeer.IsReady;
            SetDynamicText(_roomStatusBanner,
                meReady ? "您已准备就绪，等待房主开始游戏..." : "请点击右侧 [进入准备状态] 以通知房主开局",
                textColor: meReady ? Color.SpringGreen : Color.Orange,
                borderColor: meReady ? Color.SpringGreen : Color.Orange);
        }

        private static void RefreshHeaderAndConnections(bool inSession)
        {
            string persona = "本地玩家";
            string steamTag = "未连接 Steam";
            try
            {
                persona = SteamFriends.GetPersonaName() ?? Environment.UserName ?? "Player";
                var sid = SteamUser.GetSteamID();
                if (sid.IsValid()) steamTag = $"SteamID: {sid.m_SteamID}";
            }
            catch { }

            if (!inSession)
            {
                SetDynamicText(_identityLabel, $"当前玩家: {persona} ({steamTag})   |   状态: 未加入房间",
                    textColor: Color.Khaki);
                if (_connLine1 != null) _connLine1.Visible = false;
                if (_connLine2 != null) _connLine2.Visible = false;
                return;
            }

            byte myTransportId = CoopSessionManager.LocalTransportPlayerId;
            byte mySlot = CoopSessionManager.GetFactionSlotForTransportId(myTransportId);
            string role = CoopSessionManager.GameMode == CoopGameMode.MultiFaction
                ? (CoopSessionManager.Transport.IsHost ? $"房主 P{myTransportId} · 阵营{mySlot}" : $"客机 P{myTransportId} · 阵营{mySlot}")
                : (CoopSessionManager.Transport.IsHost ? $"房主 P{mySlot}" : $"客机 P{mySlot}");
            var snapshots = CoopSessionManager.GetRoomPeerConnectionSnapshots();
            int delayTicks = CoopSessionManager.InputDelayTicks;
            int delayMs = (int)Math.Round(delayTicks * Determinism.LockstepClock.MsPerLogicTick);

            if (snapshots.Count == 0)
            {
                string modeLabel = CoopSessionManager.IsLanSession
                    ? "局域网 TCP"
                    : (CoopSessionManager.IsLocalLoopbackSession ? "本地回环" : "Steam P2P");
                SetDynamicText(_identityLabel,
                    $"当前玩家: {persona}  |  角色: {role}  |  模式: {modeLabel}",
                    textColor: Color.SpringGreen);
                if (_connLine1 != null)
                {
                    _connLine1.Visible = true;
                    SetDynamicText(_connLine1, "链路状态: 等待客机加入后探测直连/中继方式与推算实际延迟...",
                        textColor: Color.Silver);
                }
                if (_connLine2 != null) _connLine2.Visible = false;
                return;
            }

            string roomSyncNote = snapshots.Count >= 2 ? $"{delayTicks}t ({delayMs}ms, {snapshots.Count + 1}人协同)" : $"{delayTicks}t ({delayMs}ms)";
            SetDynamicText(_identityLabel,
                $"当前玩家: {persona}  |  角色: {role}  |  全房同步缓冲: {roomSyncNote}",
                textColor: Color.SpringGreen);

            if (_connLine1 != null)
            {
                _connLine1.Visible = true;
                SetDynamicText(_connLine1,
                    $"链路概况: 共 {snapshots.Count} 路远端连接（各玩家通道与延迟见下方玩家槽位）",
                    textColor: Color.LightSteelBlue);
            }
            if (_connLine2 != null)
            {
                _connLine2.Visible = false;
            }
        }

        private static void UpdateSlotLinkLabel(
            DXTextObject target,
            byte playerId,
            List<CoopSessionManager.RoomPeerLinkSnapshot> snapshots)
        {
            if (target == null) return;
            target.Visible = true;

            if (playerId == 1)
            {
                SetDynamicText(target, "房主节点 · 负责全局锁步与存档分发", textColor: Color.Khaki);
                return;
            }

            CoopSessionManager.RoomPeerLinkSnapshot snap = null;
            if (snapshots != null)
            {
                for (int i = 0; i < snapshots.Count; i++)
                {
                    if (snapshots[i] != null && snapshots[i].PlayerId == playerId)
                    {
                        snap = snapshots[i];
                        break;
                    }
                }
            }

            if (snap == null)
            {
                SetDynamicText(target, "链路探测中...", textColor: Color.Silver);
                return;
            }

            string pathZh = TranslatePathSummary(snap.PathSummary);
            string delayText = snap.EstimatedActualDelayMs >= 0.0
                ? $"延迟~{snap.EstimatedActualDelayMs:F0}ms (RTT {snap.RawRttMs:F0}ms)"
                : "延迟探测中";

            Color color = snap.EstimatedActualDelayMs < 0.0
                ? Color.LightSteelBlue
                : (snap.EstimatedActualDelayMs <= 115.0
                    ? Color.SpringGreen
                    : (snap.EstimatedActualDelayMs <= 210.0 ? Color.Gold : Color.OrangeRed));

            string bulkTag = string.Empty;
            if (snap.BulkKbps > 0)
            {
                string speedStr = snap.BulkKbps >= 1024
                    ? $"{snap.BulkKbps / 1024.0:F1}MB/s"
                    : $"{snap.BulkKbps}KB/s";
                bulkTag = $" · 存档 {speedStr}";
            }

            SetDynamicText(target, $"{pathZh} · {delayText}{bulkTag}", textColor: color);
        }

        private static string TranslateDirectKind(string kind)
        {
            switch ((kind ?? string.Empty).Trim())
            {
                case "PublicRelayUdp": return "FRP UDP隧道";
                case "LanIPv4": return "局域网UDP";
                case "VirtualLan": return "虚拟局域网UDP";
                case "StunIPv4": return "STUN直连UDP";
                case "PublicIPv6": return "IPv6直连UDP";
                case "PublicIPv4": return "公网IPv4 UDP";
                case "UpnpIPv4": return "UPnP UDP";
                default: return kind;
            }
        }

        private static string TranslatePathSummary(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "探测中";
            int plusDirectIdx = raw.IndexOf(" + Direct ", StringComparison.Ordinal);
            if (plusDirectIdx >= 0)
            {
                string directKind = raw.Substring(plusDirectIdx + " + Direct ".Length);
                return "TCP+UDP双发 (" + TranslateDirectKind(directKind) + ")";
            }
            if (raw.StartsWith("Direct ", StringComparison.Ordinal))
            {
                string directKind = raw.Substring("Direct ".Length);
                return directKind == "PublicRelayUdp"
                    ? "FRP UDP隧道"
                    : "UDP直连 (" + TranslateDirectKind(directKind) + ")";
            }
            if (raw == "Steam Relay") return "Steam 中继 (Relay)";
            if (raw == "Steam Direct") return "Steam 直连 (P2P)";
            if (raw == "Steam Connecting") return "Steam 连接中...";
            if (raw == "Steam Idle") return "Steam 待握手";
            if (raw.StartsWith("Local Loopback", StringComparison.Ordinal))
                return raw.Replace("Local Loopback", "本地回环");
            if (raw.StartsWith("LAN TCP", StringComparison.Ordinal))
                return "仅TCP (UDP未通)";
            return raw;
        }

        private static void OpenHostSingleplayerMenu(
            string hostHint,
            Func<bool> openMenuAction,
            bool rollSeed,
            HostLaunchKind launchKind)
        {
            if (!CoopSessionManager.CanHostStartGame) return;
            if (launchKind != HostLaunchKind.LoadSave && !CoopSessionManager.CanLaunchCurrentMode(out string modeBlock))
            {
                GameBridge.ShowAlertMessageBox("无法开始多基地模式", modeBlock);
                RefreshUI();
                return;
            }

            // Ensure any return-to-menu fade-out object (#=zbvwh$ickzalV) is detached before opening
            // singleplayer menus; otherwise ZXGame.#=zXAMaTPI= silently no-ops on Play if still in Scene.
            GameBridge.ClearLoadingFadeOverlay();

            if (rollSeed)
            {
                CoopSessionManager.RollNewGameSeed();
            }

            CoopSessionManager.SetHostLaunchIntent(launchKind);
            CoopSessionManager.SetHostRoomPhase(LobbyRoomPhase.HostSelectingMenu, hostHint);
            _reopenAfterSingleplayerMenu = true;
            _reopenCooldownUntilTicks = DXHelper_Environment.Ticks + 600.0;
            _noModalSinceTicks = -1.0;

            CloseLobbyModalOnly(() =>
            {
                GameBridge.ClearLoadingFadeOverlay();
                bool ok = openMenuAction != null && openMenuAction();
                if (!ok)
                {
                    ModLogger.Warn("[CoopLobbyWindow] Singleplayer menu action returned false; restoring waiting room.");
                    _reopenAfterSingleplayerMenu = false;
                    CoopSessionManager.SetHostRoomPhase(LobbyRoomPhase.InLobby, string.Empty);
                    ShowLobbyWindow();
                }
            });
        }

        private static void JoinLocalRoomClicked()
        {
            _entryStatusMessage = string.Empty;
            try
            {
                CoopSessionManager.JoinSession(useLoopback: true, "127.0.0.1");
                RefreshUI();
            }
            catch (Exception ex)
            {
                _entryStatusMessage = $"连接本地房主失败: {ex.Message}";
                CoopSessionManager.StopSession();
                RefreshUI();
            }
        }

        private static void CreateLanRoomClicked()
        {
            _entryStatusMessage = string.Empty;
            LanEndpointStore.EnsureLoaded();
            int defaultPort = LanEndpointStore.LastHostPort > 0
                ? LanEndpointStore.LastHostPort
                : LocalTcpLoopbackTransport.DefaultPort;
            string envPortText = Environment.GetEnvironmentVariable("TABCOOP_LAN_PORT");
            if (int.TryParse(envPortText, out int envPort) && envPort > 0 && envPort <= 65535)
                defaultPort = envPort;

            int defaultUdpPort = LanEndpointStore.LastHostUdpPort > 0 ? LanEndpointStore.LastHostUdpPort : 0;
            string envUdpText = Environment.GetEnvironmentVariable("TABCOOP_LAN_UDP_PORT");
            if (int.TryParse(envUdpText, out int envUdp) && envUdp > 0 && envUdp <= 65535)
                defaultUdpPort = envUdp;

            string defaultPublicUdp = !string.IsNullOrWhiteSpace(LanEndpointStore.LastPublicUdpEndpoint)
                ? LanEndpointStore.LastPublicUdpEndpoint
                : (Environment.GetEnvironmentVariable("TABCOOP_FRP_UDP_ENDPOINT")
                    ?? Environment.GetEnvironmentVariable("TABCOOP_PUBLIC_UDP_ENDPOINT")
                    ?? string.Empty);

            string defaultInput = defaultPort.ToString();
            if (defaultUdpPort > 0 && defaultUdpPort != defaultPort)
                defaultInput += "," + defaultUdpPort;
            if (!string.IsNullOrWhiteSpace(defaultPublicUdp))
                defaultInput += "@" + defaultPublicUdp.Trim();

            GameBridge.ShowInputBox(
                "创建局域网房间",
                "请输入本地监听端口（默认 27099，本地 UDP 默认同端口）：\n" +
                "• 仅填端口：27099（仅 TCP，或靠自动打洞）\n" +
                "• 带 FRP UDP 隧道：27099@公网地址:UDP端口\n" +
                "  例：27099@frp-hip.com:58979\n" +
                "• 本地 TCP/UDP 分端口：27099,27100@公网地址:UDP端口",
                defaultInput,
                text =>
                {
                    if (!TryParseLanHostSpec(text, out int port, out int udpPort, out string publicUdp))
                    {
                        _entryStatusMessage = "格式无效。示例: 27099 或 27099,27100@frp-hip.com:11071";
                        RefreshUI();
                        return;
                    }

                    try
                    {
                        CoopSessionManager.StartHostSession(useLoopback: true, lanPort: port, lanUdpPort: udpPort, publicUdpEndpoint: publicUdp);
                        LanEndpointStore.SaveLastHostPort(port);
                        LanEndpointStore.SaveLastHostUdpConfig(udpPort, publicUdp);
                        RefreshUI();
                    }
                    catch (Exception ex)
                    {
                        _entryStatusMessage = $"创建局域网房间失败: {ex.Message}";
                        CoopSessionManager.StopSession();
                        RefreshUI();
                    }
                },
                maxLength: 96);
        }

        private static bool TryParseLanHostSpec(string raw, out int tcpPort, out int udpPort, out string publicUdp)
        {
            tcpPort = 0;
            udpPort = 0;
            publicUdp = string.Empty;
            string s = (raw ?? string.Empty).Trim();
            if (s.Length == 0) return false;

            int at = s.IndexOf('@');
            string portPart = at >= 0 ? s.Substring(0, at).Trim() : s;
            if (at >= 0)
                publicUdp = s.Substring(at + 1).Trim();

            int comma = portPart.IndexOf(',');
            if (comma >= 0)
            {
                string tcpStr = portPart.Substring(0, comma).Trim();
                string udpStr = portPart.Substring(comma + 1).Trim();
                if (!int.TryParse(tcpStr, out tcpPort) || tcpPort <= 0 || tcpPort > 65535)
                    return false;
                if (udpStr.Length > 0 && (!int.TryParse(udpStr, out udpPort) || udpPort <= 0 || udpPort > 65535))
                    return false;
            }
            else
            {
                if (!int.TryParse(portPart, out tcpPort) || tcpPort <= 0 || tcpPort > 65535)
                    return false;
            }
            return true;
        }

        private static void JoinLanRoomClicked()
        {
            _entryStatusMessage = string.Empty;
            LanEndpointStore.EnsureLoaded();
            string defaultTarget = Environment.GetEnvironmentVariable("TABCOOP_LAN_JOIN");
            if (string.IsNullOrWhiteSpace(defaultTarget))
            {
                defaultTarget = !string.IsNullOrWhiteSpace(LanEndpointStore.LastJoinAddress)
                    ? LanEndpointStore.LastJoinAddress
                    : "127.0.0.1:27099";
            }
            GameBridge.ShowInputBox(
                "加入局域网房间",
                "请输入房主地址（IP 或域名:端口，例如 192.168.1.10:27099 或 xxx.sakurafrp.com:37099）：",
                defaultTarget,
                text =>
                {
                    string target = (text ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(target))
                    {
                        _entryStatusMessage = "地址不能为空。";
                        RefreshUI();
                        return;
                    }

                    try
                    {
                        CoopSessionManager.JoinSession(
                            useLoopback: true,
                            targetAddressOrSteamId: target,
                            lanMode: true);
                        LanEndpointStore.SaveLastJoin(target);
                        RefreshUI();
                    }
                    catch (Exception ex)
                    {
                        ModLogger.Warn($"[LAN] Join LAN failed target='{target}': {ex}");
                        _entryStatusMessage = $"连接局域网房主失败: {ex.Message}";
                        CoopSessionManager.StopSession();
                        RefreshUI();
                    }
                },
                maxLength: 64);
        }

        private static void JoinLastLanRoomClicked()
        {
            _entryStatusMessage = string.Empty;
            LanEndpointStore.EnsureLoaded();
            string target = LanEndpointStore.LastJoinAddress;
            if (string.IsNullOrWhiteSpace(target))
            {
                _entryStatusMessage = "还没有可用的上次地址，请先手动加入一次局域网房间。";
                RefreshUI();
                return;
            }

            try
            {
                CoopSessionManager.JoinSession(
                    useLoopback: true,
                    targetAddressOrSteamId: target,
                    lanMode: true);
                RefreshUI();
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LAN] Join last LAN failed target='{target}': {ex}");
                _entryStatusMessage = $"连接上次房间失败: {ex.Message}";
                CoopSessionManager.StopSession();
                RefreshUI();
            }
        }

        private static void InviteSteamClicked()
        {
            if (CoopSessionManager.UnwrapTransport() is SteamP2PTransport steamTrans)
            {
                if (steamTrans.CurrentLobbyId.IsValid())
                {
                    steamTrans.OpenSteamInviteOverlay();
                }
                else if (!string.IsNullOrEmpty(steamTrans.LobbyError))
                {
                    GameBridge.ShowAlertMessageBox(
                        "Steam 大厅创建失败",
                        steamTrans.LobbyErrorDetail ?? steamTrans.LobbyError);
                }
            }
        }

        private static void ClientReadyClicked()
        {
            var localPeer = CoopSessionManager.LocalPeer;
            bool curReady = localPeer != null && localPeer.IsReady;
            CoopSessionManager.SetLocalReady(!curReady);
            RefreshUI();
        }

        private static void LeaveOrDisbandClicked()
        {
            _reopenAfterSingleplayerMenu = false;
            _entryStatusMessage = string.Empty;
            CoopSessionManager.StopSession();
            TriggerLocalProbeIfDue(force: true);
            RefreshUI();
        }

        private static void TriggerLocalProbeIfDue(bool force)
        {
            if (_probeInFlight) return;
            double now = DXHelper_Environment.Ticks;
            if (!force && now - _lastProbeSentTicks < 1500.0) return;

            _probeInFlight = true;
            _lastProbeSentTicks = now;

            Task.Run(() =>
            {
                try
                {
                    _lastProbe = LocalTcpLoopbackTransport.ProbeLocalHost("127.0.0.1", LocalTcpLoopbackTransport.DefaultPort, 250);
                }
                catch
                {
                    _lastProbe = new LocalProbeResult { IsOnline = false };
                }
                finally
                {
                    _probeInFlight = false;
                    _needsRefresh = true;
                }
            });
        }

        private static int BalanceEnhancementToIndex(int value)
        {
            if (value == 2) return 1;
            if (value >= 3) return 2;
            return 0;
        }

        private static int BalanceEnhancementFromIndex(int idx)
        {
            if (idx == 1) return 2;
            if (idx == 2) return 3;
            return 0;
        }

        private static string DescribePhase(LobbyRoomPhase phase)
        {
            switch (phase)
            {
                case LobbyRoomPhase.InLobby: return "等候大厅中";
                case LobbyRoomPhase.HostSelectingMenu: return "房主正在选图";
                case LobbyRoomPhase.HostLoadingLevel: return "正在加载同步关卡";
                case LobbyRoomPhase.InGame: return "游戏中（支持重连/中途加入）";
                default: return "就绪";
            }
        }

        private static void ResetComboTextSurface(DXTextComboBox cb)
        {
            if (cb == null) return;
            try
            {
                if (_comboTextField == null)
                    _comboTextField = HarmonyLib.AccessTools.Field(typeof(DXTextComboBox), "_OText");
                if (_comboTextField?.GetValue(cb) is DXTextObject txtObj)
                    ResetTextSurface(txtObj);
            }
            catch { }
        }

        private static int PresetToComboIndex(CoopBalancePreset preset)
        {
            switch (preset)
            {
                case CoopBalancePreset.BalancedPlus:
                    return 1;
                case CoopBalancePreset.Vanilla:
                    return 2;
                default:
                    return 0;
            }
        }

        private static CoopBalancePreset ComboIndexToPreset(int index)
        {
            switch (index)
            {
                case 1:
                    return CoopBalancePreset.BalancedPlus;
                case 2:
                    return CoopBalancePreset.Vanilla;
                default:
                    return CoopBalancePreset.Balanced;
            }
        }

        private static void EnsureComboBoxThemeApplied()
        {
            if (_comboThemeApplied) return;
            if ((_cmbGameMode == null || _cmbGameMode.Scene == null)
                && (_cmbClientMyFaction == null || _cmbClientMyFaction.Scene == null))
            {
                return;
            }
            _comboThemeApplied = true;
            float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
            StyleLobbyComboBox(_cmbGameMode, u);
            StyleLobbyComboBox(_cmbBalancePreset, u);
            StyleLobbyComboBox(_cmbSpawnMode, u);
            StyleLobbyComboBox(_cmbDefeatRule, u);
            StyleLobbyComboBox(_cmbBalanceEnhance, u);
            StyleLobbyComboBox(_cmbHostMyFaction, u);
            StyleLobbyComboBox(_cmbClientMyFaction, u);
        }

        private static void StyleLobbyComboBox(DXTextComboBox cb, float u)
        {
            if (cb == null) return;
            try
            {
                var tr = new DXTextRenderer
                {
                    Font = new Font("Microsoft YaHei", Math.Max(8f, 9f * u), FontStyle.Bold),
                    ColorText = Color.WhiteSmoke,
                    TextAlign = ContentAlignment.MiddleLeft,
                    ColorBackground = Color.Transparent,
                    MakeTransparent = true,
                    SizeBottomShadow = SizeF.Empty
                };
                cb.ShaderEffect = null;
                cb.ButtonTextRenderer = tr;
                cb.ItemTextRenderer = tr;
                cb.Image = DXImage.FromColor(Color.FromArgb(235, 22, 34, 44));
                cb.Border = new DXShaderEffect_Border(BorderGoldColor, 1, DXShaderEffect_Border.TBorderUnit.InPixels, DXShaderEffect_Border.TBorderType.Inside);
                if (cb.ListView != null)
                {
                    cb.ListView.ShaderEffect = null;
                    cb.ListView.Image = DXImage.FromColor(Color.FromArgb(245, 18, 28, 36));
                    cb.ListView.Border = new DXShaderEffect_Border(BorderGoldColor, 1, DXShaderEffect_Border.TBorderUnit.InPixels, DXShaderEffect_Border.TBorderType.Inside);
                    cb.ListView.GridRows.DefaultRowHeight = Math.Max(18f, 20f * u);
                }
                ResetComboTextSurface(cb);
            }
            catch { }
        }

        private static DXTextComboBox CreateNativeComboBox(
            List<string> items, int selectedIndex,
            float x, float y, float w, float h,
            Action<int> onSelectedChanged)
        {
            var cb = GameBridge.CreateZXComboBox(items, selectedIndex);
            cb.X = x;
            cb.Y = y;
            cb.Width = w;
            cb.Height = h;
            cb.SelectedIndexChanged += sender =>
            {
                ResetComboTextSurface(sender as DXTextComboBox);
                if (_suppressComboEvents) return;
                try
                {
                    int idx = sender.SelectedIndex;
                    if (idx >= 0) onSelectedChanged?.Invoke(idx);
                }
                catch (Exception ex)
                {
                    ModLogger.Error("[CoopLobbyWindow] ComboBox selection callback failed", ex);
                }
            };
            return cb;
        }

        private static CompactLobbyButton CreateCompactButton(
            string text, float x, float y, float w, float h, float fontSize,
            Color bgColor, Color borderColor, Color textColor, Action onClick)
        {
            var lbl = CreateTextBox(0f, 0f, w, h, fontSize, FontStyle.Bold, textColor,
                ContentAlignment.MiddleCenter, bgColor, borderColor, 1f);
            lbl.Text = text;

            var btn = new CompactLobbyButton
            {
                X = x,
                Y = y,
                Width = w,
                Height = h,
                Image = null,
                Border = null,
                Label = lbl,
                BaseBg = bgColor,
                HoverBg = Color.FromArgb(240, Math.Min(255, bgColor.R + 24), Math.Min(255, bgColor.G + 24), Math.Min(255, bgColor.B + 24)),
                BaseBorder = borderColor,
                HoverBorder = Color.Gold,
                TextColor = textColor
            };
            btn.AddObject(lbl);
            btn.Activated += _ =>
            {
                try
                {
                    onClick?.Invoke();
                }
                catch (Exception ex)
                {
                    ModLogger.Error($"[CoopLobbyWindow] CompactButton '{text}' action failed", ex);
                }
            };
            return btn;
        }

        private static void ApplyHostLaunchButtonStyle(CompactLobbyButton btn, string text, bool enabled)
        {
            if (btn == null) return;
            if (enabled)
            {
                SetCompactButtonStyle(btn, text,
                    Color.FromArgb(235, 26, 62, 52), Color.FromArgb(248, 38, 90, 74),
                    Color.FromArgb(220, 120, 210, 160), Color.Gold, Color.White);
            }
            else
            {
                SetCompactButtonStyle(btn, text,
                    Color.FromArgb(210, 24, 30, 36), Color.FromArgb(210, 24, 30, 36),
                    BorderDimColor, BorderDimColor, Color.Gray);
            }
        }

        private static void SetCompactButtonStyle(
            CompactLobbyButton btn, string text,
            Color baseBg, Color hoverBg, Color baseBorder, Color hoverBorder, Color textColor)
        {
            if (btn == null || btn.Label == null) return;
            btn.BaseBg = baseBg;
            btn.HoverBg = hoverBg;
            btn.BaseBorder = baseBorder;
            btn.HoverBorder = hoverBorder;
            btn.TextColor = textColor;
            bool hover = btn.Enabled && btn.Iluminated;
            SetDynamicText(btn.Label, text, textColor, hover ? hoverBorder : baseBorder, hover ? hoverBg : baseBg);
        }

        private static void ResetTextSurface(DXTextObject obj)
        {
            if (obj == null || obj.Image == null) return;
            try { obj.Image.Dispose(); } catch { }
            obj.Image = null;
        }

        private static void SetSolidBoxColors(DXTextObject box, Color bgColor, Color borderColor)
        {
            if (box == null) return;
            if (box.TextRenderer.ColorBackground == bgColor &&
                box.TextRenderer.ColorAreaBorder == borderColor)
                return;

            box.TextRenderer.ColorBackground = bgColor;
            box.TextRenderer.MakeTransparent = bgColor == Color.Transparent;
            box.TextRenderer.ColorAreaBorder = borderColor;

            // Reset GPU image so DXTextObject creates a fresh surface instead of ReLoadInGPU().
            ResetTextSurface(box);
            box.Text = "  ";
            ResetTextSurface(box);
            box.Text = " ";
        }

        private static void SetDynamicText(
            DXTextObject obj,
            string text,
            Color? textColor = null,
            Color? borderColor = null,
            Color? bgColor = null)
        {
            if (obj == null) return;
            string desired = text ?? string.Empty;
            bool colorChanged =
                (textColor.HasValue && obj.TextRenderer.ColorText != textColor.Value) ||
                (borderColor.HasValue && obj.TextRenderer.ColorAreaBorder != borderColor.Value) ||
                (bgColor.HasValue && obj.TextRenderer.ColorBackground != bgColor.Value);
            bool textChanged = !string.Equals(obj.Text, desired, StringComparison.Ordinal);

            if (!colorChanged && !textChanged) return;

            if (textColor.HasValue) obj.TextRenderer.ColorText = textColor.Value;
            if (borderColor.HasValue) obj.TextRenderer.ColorAreaBorder = borderColor.Value;
            if (bgColor.HasValue)
            {
                obj.TextRenderer.ColorBackground = bgColor.Value;
                obj.TextRenderer.MakeTransparent = bgColor.Value == Color.Transparent;
            }

            if (!textChanged)
            {
                ResetTextSurface(obj);
                obj.Text = desired == " " ? "  " : desired + " ";
            }

            ResetTextSurface(obj);
            obj.Text = desired;
        }

        private static DXTextObject CreateSolidBox(
            float x, float y, float w, float h,
            Color bgColor, Color borderColor, float borderWidth)
        {
            // Render a single space with transparent text so DXTextObject creates a properly
            // sized GPU surface (1x1 EmptyBitmap can streak when stretched across pixels).
            var obj = CreateTextBox(x, y, w, h, 8f, FontStyle.Regular, Color.Transparent,
                ContentAlignment.MiddleCenter, bgColor, borderColor, borderWidth);
            obj.Text = " ";
            return obj;
        }

        private static DXTextObject CreateTextBox(
            float x, float y, float w, float h,
            float fontSize,
            FontStyle style,
            Color textColor,
            ContentAlignment align,
            Color bgColor,
            Color borderColor,
            float borderWidth)
        {
            var obj = new DXTextObject
            {
                X = x,
                Y = y,
                Width = w,
                Height = h
            };
            obj.TextRenderer.Font = new Font("Microsoft YaHei", Math.Max(8f, fontSize), style);
            obj.TextRenderer.ColorText = textColor;
            obj.TextRenderer.TextAlign = align;
            obj.TextRenderer.ColorBackground = bgColor;
            obj.TextRenderer.ColorAreaBorder = borderColor;
            obj.TextRenderer.AreaBorderWidth = borderWidth;
            obj.TextRenderer.MakeTransparent = bgColor == Color.Transparent;
            return obj;
        }
    }
}
