using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using DXVision;
using DXVision.GUI;
using Steamworks;
using TABCoopMod.Core;
using TABCoopMod.Localization;
using TABCoopMod.Networking;
using TABCoopMod.Sync;

namespace TABCoopMod.UI
{
    /// <summary>
    /// Native ZXWindow-based RTS Waiting Room UI for Archon Mode Co-op.
    /// Supports Entry view (Create Steam/Loopback room, auto-probe & join local 127.0.0.1:27099)
    /// and Room view (3-slot Archon roster with player colors & Ready state, Steam friend invite,
    /// Host single-player menu reuse for Load/New Survival/Custom Map, and Client Ready toggle).
    /// </summary>
    public static class CoopLobbyWindow
    {
        private sealed class PlayerSlotRow
        {
            public DXObject Background;
            public DXObject Swatch;
            public DXObject StatusIcon;
            public DXTextObject NameLabel;
            public DXTextObject RoleBadge;
            public NativeUiToolkit.NativeActionButton SwapButton;
        }

        private sealed class DiscoveredRoomRow
        {
            public DXObject Background;
            public DXObject SourceStrip;
            public DXTextObject TitleLabel;
            public DXTextObject DetailLabel;
            public NativeUiToolkit.NativeActionButton JoinButton;
        }

        private sealed class ChaosPresetDef
        {
            public string NameKey;
            public int LatencyMs;
            public int JitterMs;
            public double LossRate;
        }

        private static readonly ChaosPresetDef[] ChaosPresets =
        {
            new ChaosPresetDef { NameKey = "chaos.preset_mild", LatencyMs = 40, JitterMs = 15, LossRate = 0.01 },
            new ChaosPresetDef { NameKey = "chaos.preset_normal", LatencyMs = 80, JitterMs = 20, LossRate = 0.02 },
            new ChaosPresetDef { NameKey = "chaos.preset_poor", LatencyMs = 140, JitterMs = 40, LossRate = 0.05 },
            new ChaosPresetDef { NameKey = "chaos.preset_bad", LatencyMs = 220, JitterMs = 80, LossRate = 0.10 }
        };

        private static readonly Color[] SlotColors =
        {
            Color.DodgerBlue,
            Color.SpringGreen,
            Color.Orange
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

        // Discovery & probe state (triggered only on lobby open, return to entry, or explicit refresh)
        private const int DiscoveredRowsPerPage = 4;
        private static DiscoveryPassResult _lastDiscovery = new DiscoveryPassResult();
        private static volatile bool _probeInFlight;
        private static bool _hasRunDiscoveryOnce;
        private static int _discoveryPage;
        private static string _entryStatusMessage = string.Empty;

        // Top identity & shared view containers
        private static DXButton _closeBtn;
        private static DXButton _bottomLeaveBtn;
        private static DXTextObject _identityLabel;
        private static NativeUiToolkit.NativeActionButton _btnLanguageToggle;
        private static DXTextObject _connLine1;
        private static DXTextObject _connLine2;
        private static DXObject _entryView;
        private static DXObject _roomView;
        private static bool? _lastComboLangChinese;

        // Entry View widgets
        private static DXTextObject _entryLeftTitle;
        private static DXTextObject _entryRightTitle;
        private static DXTextObject _joinTipLabel;
        private static DXButton _btnCreateSteam;
        private static DXButton _btnCreateLoopback;
        private static DXButton _btnCreateLan;
        private static DXButton _btnJoinLan;
        private static DXButton _btnJoinLast;
        private static DXTextObject _lastLanAddressText;
        private static NativeUiToolkit.NativeActionButton _btnPasteJoinLan;
        private static NativeUiToolkit.NativeActionButton _btnManageLanHistory;
        private static DXTextObject _discoverySummaryText;
        private static DXObject _discoveryPanelBg;
        private static readonly DiscoveredRoomRow[] _roomRows = new DiscoveredRoomRow[DiscoveredRowsPerPage];
        private static DXTextObject _emptyDiscoveryText;
        private static DXButton _btnRefreshProbe;
        private static NativeUiToolkit.NativeActionButton _btnPrevRoomsPage;
        private static DXTextObject _lblRoomsPage;
        private static NativeUiToolkit.NativeActionButton _btnNextRoomsPage;
        private static DXTextObject _entryMessageText;

        // Room View widgets
        private static DXTextObject _rosterHeaderText;
        private static DXTextObject _roomRightHeader;
        private static readonly PlayerSlotRow[] _slots = new PlayerSlotRow[3];
        private static DXObject _roomStatusBannerBg;
        private static DXTextObject _roomStatusBanner;
        private static DXButton _btnInviteSteam;
        private static DXButton _btnHostLoadSave;
        private static DXButton _btnHostNewSurvival;
        private static DXButton _btnHostNewCampaign;
        private static DXButton _btnHostCustomMap;
        private static DXObject _roomSettingsPanelBg;
        private static DXTextObject _lblGameMode;
        private static DXTextObject _lblBalancePreset;
        private static DXTextObject _lblSpawnMode;
        private static DXTextObject _lblDefeatRule;
        private static DXTextComboBox _cmbGameMode;
        private static DXTextComboBox _cmbBalancePreset;
        private static DXTextComboBox _cmbSpawnMode;
        private static DXTextComboBox _cmbDefeatRule;
        private static DXObject _roomSettingsExpDivider;
        private static DXTextObject _lblExpPhysics;
        private static DXTextObject _lblExpPhysicsDesc;
        private static NativeUiToolkit.NativeActionButton _btnExpPhysicsToggle;
        private static DXTextObject _lblExpParLogic;
        private static DXTextObject _lblExpParLogicDesc;
        private static NativeUiToolkit.NativeActionButton _btnExpParLogicToggle;
        private static bool _suppressComboEvents;
        private static bool _comboThemeApplied;
        private static System.Reflection.FieldInfo _comboTextField;
        private static float _roomSettingsTopY;
        private static float _roomBodyH;
        private static float _roomLayoutUnit = 1f;
        private static DXButton _btnClientReady;
        private static DXObject _clientHintBg;
        private static DXTextObject _clientHintText;

        // Local loopback network chaos simulator panel (inside Room View)
        private static DXObject _chaosPanel;
        private static DXObject _chaosPanelBg;
        private static DXTextObject _chaosTitleText;
        private static NativeUiToolkit.NativeActionButton _btnChaosToggle;
        private static NativeUiToolkit.NativeActionButton _btnChaosPreset;
        private static DXTextObject _chaosLatencyText;
        private static DXTextObject _chaosJitterText;
        private static DXTextObject _chaosLossText;
        private static DXObject _chaosClientNoteBg;
        private static DXTextObject _chaosClientNoteText;
        private static readonly List<NativeUiToolkit.NativeActionButton> _chaosAdjustButtons = new List<NativeUiToolkit.NativeActionButton>();

        // LAN room recommendation notice & host share address (shown inside Room View when IsLanSession is active)
        private static DXObject _lanTipPanel;
        private static DXTextObject _lanTipTitleLabel;
        private static DXTextObject _lanTipBodyLabel;
        private static DXTextObject _lanHostAddrText;
        private static NativeUiToolkit.NativeActionButton _btnCopyLanAddr;
        private static string _lanPrimaryCopyEndpoint = string.Empty;
        private static double _lanCopiedHintUntilTicks = -1.0;

        public static bool IsOpen => _window != null && !_isClosing;

        /// <summary>Executes an equivalent button action for automated UI verification via ControlServer.</summary>
        public static bool InvokeTestAction(string action)
        {
            switch ((action ?? string.Empty).ToLowerInvariant())
            {
                case "host_steam":
                    CoopSessionManager.StartHostSession(useLoopback: false);
                    RefreshUI();
                    return true;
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
                    OpenHostSingleplayerMenu(Loc.Wire("hint.host_load_save"), GameBridge.OpenMainMenuLoadSave, rollSeed: false, HostLaunchKind.LoadSave);
                    return true;
                case "open_new_survival":
                    OpenHostSingleplayerMenu(Loc.Wire("hint.host_new_survival"), GameBridge.OpenMainMenuNewSurvival, rollSeed: true, HostLaunchKind.NewSurvival);
                    return true;
                case "open_new_campaign":
                    OpenHostSingleplayerMenu(Loc.Wire("hint.host_new_campaign"), GameBridge.OpenMainMenuNewCampaign, rollSeed: true, HostLaunchKind.NewCampaign);
                    return true;
                case "open_custom_map":
                    OpenHostSingleplayerMenu(Loc.Wire("hint.host_custom_map"), GameBridge.OpenMainMenuCustomMap, rollSeed: true, HostLaunchKind.CustomMap);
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
                case "toggle_physics_override":
                    CoopSessionManager.ToggleExperimentalPhysicsOverride();
                    RefreshUI();
                    return true;
                case "toggle_parallel_logic":
                    CoopSessionManager.ToggleExperimentalParallelLogic();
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
                    TriggerRoomDiscovery();
                    RefreshUI();
                    return true;
                case "join_discovered_0":
                    JoinDiscoveredRoomAtRow(0);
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
                    bool lobbyTop = DXModalScreen.CurrentModalObject == _window;
                    CoopSessionManager.TryRecoverHostSelectingMenuToLobby(isLobbyModalTopmost: lobbyTop);
                    RefreshUI();
                    return;
                }

                _window = null;
                _isClosing = false;
                _reopenAfterSingleplayerMenu = false;
                _noModalSinceTicks = -1.0;
                _entryStatusMessage = string.Empty;

                CoopSessionManager.TryRecoverHostSelectingMenuToLobby(isLobbyModalTopmost: false);

                var win = GameBridge.CreateZXWindow(Loc.F("lobby.window_title", ModInfo.Tag), bigWindow: true);
                if (win == null)
                {
                    ModLogger.Error("[CoopLobbyWindow] CreateZXWindow returned null.");
                    return;
                }

                _lastComboLangChinese = null;
                BuildWindowContents(win);
                _window = win;

                _bottomLeaveBtn = GameBridge.AddZXWindowBottomButton(win, 0, Loc.T("lobby.btn_disband_room"), DXKeys.None, -120);
                if (_bottomLeaveBtn != null)
                {
                    _bottomLeaveBtn.Activated += _ => LeaveOrDisbandClicked();
                }

                _closeBtn = GameBridge.AddZXWindowBottomButton(win, 2, Loc.T("lobby.close_btn"), DXKeys.Escape, -120);
                if (_closeBtn != null)
                {
                    _closeBtn.Activated += _ => CloseLobbyModalOnly(null);
                }

                RefreshUI();
                if (!CoopSessionManager.IsSessionActive)
                    TriggerRoomDiscovery();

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
                    bool lobbyTop = DXModalScreen.IsInModal && DXModalScreen.CurrentModalObject == _window;
                    if (lobbyTop && CoopSessionManager.TryRecoverHostSelectingMenuToLobby(isLobbyModalTopmost: true))
                    {
                        _needsRefresh = true;
                    }
                    if (!GameBridge.IsGameLoading() && DXGame.Current != null && DXGame.Current.CursorLocked)
                    {
                        GameBridge.ClearWaitCursor();
                    }
                    if (CoopSessionManager.IsSessionActive)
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
                    if (GameBridge.IsGameLoading()
                        || GameBridge.IsStartupFadeActive()
                        || GameBridge.CurrentLevelState != null
                        || GameBridge.IsInCampaignHub)
                    {
                        _reopenAfterSingleplayerMenu = false;
                        _noModalSinceTicks = -1.0;
                        return;
                    }

                    if (CampaignHubSyncManager.HostInCutscene)
                    {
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

                    // Short debounce after modal close so 1-2 frame nested dialog transitions do not flash the lobby,
                    // while avoiding a ~1s bare Main Menu gap where the Host might manually click Co-op again.
                    if (now - _noModalSinceTicks >= 180.0)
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
            _identityLabel = CreateTextBox(0f, 0f, cw - 120f * u, 22f * u, 11f * u, FontStyle.Bold, Color.Khaki,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            content.AddObject(_identityLabel);

            _btnLanguageToggle = NativeUiToolkit.CreateButton(
                NativeButtonStyle.RectangularSmall,
                cw - 114f * u, 0f, 114f * u, 21f * u,
                Math.Max(8f, 8.6f * u), GetLanguageToggleLabel(), NativeUiToolkit.GoldText,
                () =>
                {
                    LocalPreferencesStore.CycleLanguagePreference();
                    CoopSessionManager.RefreshLobbyLocalizedState();
                    RefreshUI();
                }, z: 6, areaInPixels: false);
            content.AddObject(_btnLanguageToggle);

            _connLine1 = CreateTextBox(0f, 22f * u, cw, 18f * u, 9.5f * u, FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            content.AddObject(_connLine1);

            _connLine2 = CreateTextBox(0f, 40f * u, cw, 18f * u, 9.5f * u, FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            content.AddObject(_connLine2);

            var divider = CreateSolidBox(0f, 60f * u, cw, Math.Max(1f, 1.5f * u), NativeUiToolkit.BrassBorder, Color.Transparent, 0f);
            content.AddObject(divider);

            float ornW = Math.Min(cw * 0.36f, 220f * u);
            var orn = NativeUiToolkit.CreateSprite(
                (cw - ornW) * 0.5f, 54f * u, ornW, 12f * u,
                "Interface", "OrnamentVictorianA", 5, areaInPixels: false,
                colorHue: NativeUiToolkit.GoldText);
            content.AddObject(orn);

            float bodyY = 66f * u;
            float bodyH = ch - bodyY;
            float gap = 28f * u;
            float leftW = cw * 0.54f;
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

            float roomLeftW = cw * 0.52f;
            float roomGap = 20f * u;
            float roomRightX = roomLeftW + roomGap;
            float roomRightW = cw - roomRightX;

            BuildEntryView(leftW, rightX, rightW, bodyH, u);
            BuildRoomView(roomLeftW, roomRightX, roomRightW, bodyH, u);
        }

        private static void BuildEntryView(float leftW, float rightX, float rightW, float bodyH, float u)
        {
            _entryLeftTitle = CreateTextBox(0f, 0f, leftW, 28f * u, 13.5f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _entryLeftTitle.Text = Loc.T("lobby.entry_left_title");
            _entryView.AddObject(_entryLeftTitle);

            float padLeft = 10f * u;
            _btnCreateSteam = CreateNativeButton(Loc.T("lobby.btn_create_steam"), padLeft, 40f * u, 0, () =>
            {
                _entryStatusMessage = string.Empty;
                try
                {
                    CoopSessionManager.StartHostSession(useLoopback: false);
                    RefreshUI();
                }
                catch (Exception ex)
                {
                    _entryStatusMessage = Loc.F("lobby.err_create_steam", ex.Message);
                    CoopSessionManager.StopSession();
                    RefreshUI();
                    if (!Testing.TestHarnessConfig.Enabled && !Testing.TestHarnessConfig.ControlEnabled)
                    {
                        try
                        {
                            GameBridge.ShowAlertMessageBox(Loc.T("lobby.alert_create_steam_title"), ex.Message);
                        }
                        catch { }
                    }
                }
            });
            _entryView.AddObject(_btnCreateSteam);

            float secondBtnY = 40f * u + _btnCreateSteam.Height + 16f * u;
            _btnCreateLoopback = CreateNativeButton(Loc.T("lobby.btn_create_loopback"), padLeft, secondBtnY, 0, () =>
            {
                _entryStatusMessage = string.Empty;
                try
                {
                    CoopSessionManager.StartHostSession(useLoopback: true);
                    RefreshUI();
                }
                catch (Exception ex)
                {
                    _entryStatusMessage = Loc.F("lobby.err_port_busy", ex.Message);
                    CoopSessionManager.StopSession();
                    RefreshUI();
                }
            });
            _entryView.AddObject(_btnCreateLoopback);

            // LAN / frp TCP room (same wire protocol, host listens on 0.0.0.0 + UDP discovery responder).
            float lanBtnY = secondBtnY + _btnCreateLoopback.Height + 16f * u;
            _btnCreateLan = CreateNativeButton(Loc.T("lobby.btn_create_lan"), padLeft, lanBtnY, 0, CreateLanRoomClicked);
            _entryView.AddObject(_btnCreateLan);

            float lanJoinY = lanBtnY + _btnCreateLan.Height + 20f * u;
            _btnJoinLan = CreateNativeButton(Loc.T("lobby.btn_join_lan"), padLeft, lanJoinY, -30, JoinLanRoomClicked);
            _entryView.AddObject(_btnJoinLan);

            float lastBtnX = padLeft + Math.Max(190f * u, _btnJoinLan.Width + 8f * u);
            float maxLastBtnX = leftW - 110f * u;
            if (lastBtnX > maxLastBtnX)
                lastBtnX = Math.Max(padLeft + 170f * u, maxLastBtnX);
            _btnJoinLast = CreateNativeButton(Loc.T("lobby.btn_join_last"), lastBtnX, lanJoinY, 0, JoinLastLanRoomClicked, smallFont: true);
            _entryView.AddObject(_btnJoinLast);

            float histRowY = lanJoinY + _btnJoinLan.Height + 6f * u;
            _lastLanAddressText = CreateTextBox(padLeft, histRowY, leftW - padLeft - 196f * u, 24f * u,
                8.8f * u, FontStyle.Regular, Color.Silver, ContentAlignment.MiddleLeft,
                Color.Transparent, Color.Transparent, 0f);
            _entryView.AddObject(_lastLanAddressText);

            _btnPasteJoinLan = NativeUiToolkit.CreateButton(
                NativeButtonStyle.RectangularSmall,
                leftW - 188f * u, histRowY, 88f * u, 24f * u,
                Math.Max(8f, 8.8f * u), Loc.T("lobby.btn_paste_join"), NativeUiToolkit.IvoryText,
                PasteJoinLanClicked, z: 4, areaInPixels: false);
            _entryView.AddObject(_btnPasteJoinLan);

            _btnManageLanHistory = NativeUiToolkit.CreateButton(
                NativeButtonStyle.RectangularSmall,
                leftW - 94f * u, histRowY, 88f * u, 24f * u,
                Math.Max(8f, 8.8f * u), Loc.F("lobby.btn_history", 0), NativeUiToolkit.GoldText,
                ManageLanHistoryClicked, z: 4, areaInPixels: false);
            _entryView.AddObject(_btnManageLanHistory);

            _entryMessageText = CreateTextBox(padLeft, histRowY + 30f * u, leftW - padLeft, 44f * u,
                10f * u, FontStyle.Bold, Color.OrangeRed, ContentAlignment.TopLeft, Color.Transparent, Color.Transparent, 0f);
            _entryView.AddObject(_entryMessageText);

            // Right column: Auto-discovered rooms (Local loopback + LAN UDP broadcast + saved frp/remote endpoints)
            _entryRightTitle = CreateTextBox(rightX, 0f, 196f * u, 26f * u, 13.5f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _entryRightTitle.Text = Loc.T("lobby.entry_right_title");
            _entryView.AddObject(_entryRightTitle);

            _discoverySummaryText = CreateTextBox(rightX + 196f * u, 2f * u, rightW - 196f * u, 22f * u,
                8.8f * u, FontStyle.Regular, Color.LightSteelBlue, ContentAlignment.MiddleRight,
                Color.Transparent, Color.Transparent, 0f);
            _entryView.AddObject(_discoverySummaryText);

            float panelY = 30f * u;
            float panelH = 222f * u;
            _discoveryPanelBg = NativeUiToolkit.CreateCrystalBackdrop(
                rightX, panelY, rightW, panelH, 0, areaInPixels: false,
                tint: NativeUiToolkit.CrystalPanelTint, borderColor: NativeUiToolkit.BrassBorder, borderPx: 1);
            _entryView.AddObject(_discoveryPanelBg);

            float rowX = rightX + 6f * u;
            float rowW = rightW - 12f * u;
            float rowH = 50f * u;
            float rowGap = 4f * u;
            for (int i = 0; i < DiscoveredRowsPerPage; i++)
            {
                float ry = panelY + 5f * u + i * (rowH + rowGap);
                var rowBg = NativeUiToolkit.CreateCrystalBackdrop(
                    rowX, ry, rowW, rowH, 1, areaInPixels: false,
                    tint: NativeUiToolkit.CrystalRowTint, borderColor: NativeUiToolkit.DimBrassBorder, borderPx: 1);
                rowBg.Visible = false;
                _entryView.AddObject(rowBg);

                var strip = NativeUiToolkit.CreateSprite(
                    2f * u, 4f * u, 6f * u, rowH - 8f * u,
                    null, null, 2, areaInPixels: false,
                    fallbackBg: Color.SpringGreen, fallbackBorder: null, fallbackBorderPx: 0);
                rowBg.AddObject(strip);

                var titleLbl = NativeUiToolkit.CreateTransparentLabel(
                    14f * u, 4f * u, rowW - 98f * u, 21f * u,
                    9.2f * u, FontStyle.Bold, NativeUiToolkit.IvoryText,
                    ContentAlignment.MiddleLeft, 3, areaInPixels: false);
                rowBg.AddObject(titleLbl);

                var detailLbl = NativeUiToolkit.CreateTransparentLabel(
                    14f * u, 25f * u, rowW - 102f * u, 21f * u,
                    8.5f * u, FontStyle.Regular, Color.Silver,
                    ContentAlignment.MiddleLeft, 3, areaInPixels: false);
                rowBg.AddObject(detailLbl);

                int capturedRowIdx = i;
                var joinBtn = NativeUiToolkit.CreateButton(
                    NativeButtonStyle.RectangularSmall,
                    rowW - 82f * u, 9f * u, 74f * u, 32f * u,
                    Math.Max(8f, 9.2f * u), Loc.T("lobby.btn_join"), NativeUiToolkit.IvoryText,
                    () => JoinDiscoveredRoomAtRow(capturedRowIdx),
                    z: 4, areaInPixels: false);
                rowBg.AddObject(joinBtn);

                _roomRows[i] = new DiscoveredRoomRow
                {
                    Background = rowBg,
                    SourceStrip = strip,
                    TitleLabel = titleLbl,
                    DetailLabel = detailLbl,
                    JoinButton = joinBtn
                };
            }

            _emptyDiscoveryText = NativeUiToolkit.CreateTransparentLabel(
                rightX + 12f * u, panelY + 10f * u, rightW - 24f * u, panelH - 20f * u,
                9.5f * u, FontStyle.Regular, Color.Silver, ContentAlignment.MiddleLeft, 2, areaInPixels: false);
            _entryView.AddObject(_emptyDiscoveryText);

            float refreshBtnY = panelY + panelH + 4f * u;
            _btnRefreshProbe = CreateNativeButton(Loc.T("lobby.btn_refresh_probe"), rightX, refreshBtnY, -30, () =>
            {
                _entryStatusMessage = string.Empty;
                TriggerRoomDiscovery();
                RefreshUI();
            });
            _entryView.AddObject(_btnRefreshProbe);

            float pageAreaX = rightX + Math.Max(180f * u, _btnRefreshProbe.Width + 10f * u);
            float pageBtnY = refreshBtnY + Math.Max(4f * u, (_btnRefreshProbe.Height - 28f * u) * 0.5f);
            _btnPrevRoomsPage = NativeUiToolkit.CreateButton(
                NativeButtonStyle.RectangularSmall,
                pageAreaX, pageBtnY, 34f * u, 28f * u,
                Math.Max(8f, 9.5f * u), "<", NativeUiToolkit.IvoryText,
                () => ChangeDiscoveryPage(-1), z: 4, areaInPixels: false);
            _btnPrevRoomsPage.Visible = false;
            _entryView.AddObject(_btnPrevRoomsPage);

            _lblRoomsPage = CreateTextBox(
                pageAreaX + 38f * u, pageBtnY, 52f * u, 28f * u,
                9.2f * u, FontStyle.Bold, Color.Khaki, ContentAlignment.MiddleCenter,
                Color.Transparent, Color.Transparent, 0f);
            _lblRoomsPage.Visible = false;
            _entryView.AddObject(_lblRoomsPage);

            _btnNextRoomsPage = NativeUiToolkit.CreateButton(
                NativeButtonStyle.RectangularSmall,
                pageAreaX + 94f * u, pageBtnY, 34f * u, 28f * u,
                Math.Max(8f, 9.5f * u), ">", NativeUiToolkit.IvoryText,
                () => ChangeDiscoveryPage(1), z: 4, areaInPixels: false);
            _btnNextRoomsPage.Visible = false;
            _entryView.AddObject(_btnNextRoomsPage);

            float tipY = refreshBtnY + _btnRefreshProbe.Height + 2f * u;
            var joinTipBg = NativeUiToolkit.CreateCrystalBackdrop(
                rightX, tipY, rightW, 48f * u, 0, areaInPixels: false,
                tint: NativeUiToolkit.CrystalPanelTint, borderColor: NativeUiToolkit.DimBrassBorder, borderPx: 1);
            _entryView.AddObject(joinTipBg);

            _joinTipLabel = NativeUiToolkit.CreateTransparentLabel(rightX + 8f * u, tipY, rightW - 16f * u, 48f * u, 8.8f * u, FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.MiddleLeft, 2, areaInPixels: false,
                initialText: Loc.T("lobby.join_tip"));
            _entryView.AddObject(_joinTipLabel);
        }

        private static void BuildRoomView(float leftW, float rightX, float rightW, float bodyH, float u)
        {
            _rosterHeaderText = CreateTextBox(0f, 0f, leftW, 26f * u, 13.5f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _roomView.AddObject(_rosterHeaderText);

            float slotY = 30f * u;
            float slotH = 48f * u;
            float slotGap = 6f * u;

            for (int i = 0; i < 3; i++)
            {
                float y = slotY + i * (slotH + slotGap);
                var bg = NativeUiToolkit.CreateCrystalBackdrop(
                    0f, y, leftW, slotH, 0, areaInPixels: false,
                    tint: NativeUiToolkit.CrystalRowTint, borderColor: NativeUiToolkit.DimBrassBorder, borderPx: 1);
                bg.MouseClickInteractionEnabled = false;
                _roomView.AddObject(bg);

                // Child coordinates are relative to bg so swatches/labels render in front of slot card bg.
                var swatch = NativeUiToolkit.CreateSprite(
                    2f * u, 3f * u, 8f * u, slotH - 6f * u,
                    null, null, 2, areaInPixels: false,
                    fallbackBg: SlotColors[i], fallbackBorder: null, fallbackBorderPx: 0);
                bg.AddObject(swatch);

                var statusIcon = NativeUiToolkit.CreateSprite(
                    leftW - 196f * u, (slotH - 18f * u) * 0.5f, 18f * u, 18f * u,
                    "Interface", "StarGold", 3, areaInPixels: false);
                statusIcon.Visible = false;
                bg.AddObject(statusIcon);

                var nameLbl = NativeUiToolkit.CreateTransparentLabel(18f * u, 0f, leftW - 216f * u, slotH, 11.5f * u, FontStyle.Bold, NativeUiToolkit.IvoryText,
                    ContentAlignment.MiddleLeft, 3, areaInPixels: false);
                bg.AddObject(nameLbl);

                var badgeLbl = NativeUiToolkit.CreateTransparentLabel(leftW - 174f * u, 0f, 92f * u, slotH, 10.5f * u, FontStyle.Bold, Color.Gray,
                    ContentAlignment.MiddleRight, 3, areaInPixels: false);
                bg.AddObject(badgeLbl);

                byte targetSlot = (byte)(i + 1);
                var swapBtn = NativeUiToolkit.CreateButton(
                    NativeButtonStyle.BarSmall,
                    leftW - 76f * u, 7f * u, 68f * u, slotH - 14f * u,
                    Math.Max(8f, 9.2f * u), Loc.T("lobby.btn_move_here"), NativeUiToolkit.IvoryText,
                    () => CoopSessionManager.RequestSeatSwap(targetSlot),
                    z: 4, areaInPixels: false);
                bg.AddObject(swapBtn);

                _slots[i] = new PlayerSlotRow
                {
                    Background = bg,
                    Swatch = swatch,
                    StatusIcon = statusIcon,
                    NameLabel = nameLbl,
                    RoleBadge = badgeLbl,
                    SwapButton = swapBtn
                };
            }

            float bannerY = slotY + 3f * slotH + 2f * slotGap + 6f * u;
            float bannerH = 50f * u;
            _roomStatusBannerBg = NativeUiToolkit.CreateCrystalBackdrop(
                0f, bannerY, leftW, bannerH, 0, areaInPixels: false,
                tint: NativeUiToolkit.CrystalPanelTint, borderColor: NativeUiToolkit.GoldBorder, borderPx: 1);
            _roomView.AddObject(_roomStatusBannerBg);

            _roomStatusBanner = NativeUiToolkit.CreateTransparentLabel(8f * u, bannerY, leftW - 16f * u, bannerH,
                10.5f * u, FontStyle.Bold, NativeUiToolkit.GoldText, ContentAlignment.MiddleCenter,
                3, areaInPixels: false);
            _roomView.AddObject(_roomStatusBanner);

            float bottomPanelY = bannerY + bannerH + 6f * u;
            BuildLocalChaosPanel(leftW, bottomPanelY, bodyH, u);
            BuildLanTipPanel(leftW, bottomPanelY, bodyH, u);

            // Right column: Host & Client actions using native ZXButtonSteam (3 compact rows) + dynamic settings panel
            _comboThemeApplied = false;
            _roomRightHeader = CreateTextBox(rightX, 0f, rightW, 20f * u, 13.5f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _roomRightHeader.Text = Loc.T("lobby.right_header");
            _roomView.AddObject(_roomRightHeader);

            float ry = 20f * u;
            float gapY = -4f * u;

            _btnInviteSteam = CreateNativeButton(Loc.T("lobby.btn_invite_steam"), rightX, ry, 0, InviteSteamClicked);
            _btnInviteSteam.X = rightX + (rightW - _btnInviteSteam.Width) * 0.5f;
            _roomView.AddObject(_btnInviteSteam);

            float btnPairPadX = 6f * u;
            ry += _btnInviteSteam.Height + gapY;
            _btnHostLoadSave = CreateNativeButton(Loc.T("lobby.btn_load_save"), rightX, ry, -30, () =>
            {
                OpenHostSingleplayerMenu(Loc.Wire("hint.host_load_save"), GameBridge.OpenMainMenuLoadSave, rollSeed: false, HostLaunchKind.LoadSave);
            }, smallFont: true);
            GameBridge.TrimZXButtonSteamSupports(_btnHostLoadSave);
            _btnHostLoadSave.X = rightX + btnPairPadX;
            _roomView.AddObject(_btnHostLoadSave);

            _btnHostNewSurvival = CreateNativeButton(Loc.T("lobby.btn_new_survival"), rightX, ry, -30, () =>
            {
                OpenHostSingleplayerMenu(Loc.Wire("hint.host_new_survival"), GameBridge.OpenMainMenuNewSurvival, rollSeed: true, HostLaunchKind.NewSurvival);
            }, smallFont: true);
            GameBridge.TrimZXButtonSteamSupports(_btnHostNewSurvival);
            _btnHostNewSurvival.X = Math.Max(_btnHostLoadSave.X + _btnHostLoadSave.Width + 4f * u, rightX + rightW - _btnHostNewSurvival.Width - btnPairPadX);
            _roomView.AddObject(_btnHostNewSurvival);

            ry += _btnHostLoadSave.Height + gapY;
            _btnHostNewCampaign = CreateNativeButton(Loc.T("lobby.btn_new_campaign"), rightX, ry, -30, () =>
            {
                OpenHostSingleplayerMenu(Loc.Wire("hint.host_new_campaign"), GameBridge.OpenMainMenuNewCampaign, rollSeed: true, HostLaunchKind.NewCampaign);
            }, smallFont: true);
            GameBridge.TrimZXButtonSteamSupports(_btnHostNewCampaign);
            _btnHostNewCampaign.X = rightX + btnPairPadX;
            _roomView.AddObject(_btnHostNewCampaign);

            _btnHostCustomMap = CreateNativeButton(Loc.T("lobby.btn_custom_map"), rightX, ry, -30, () =>
            {
                OpenHostSingleplayerMenu(Loc.Wire("hint.host_custom_map"), GameBridge.OpenMainMenuCustomMap, rollSeed: true, HostLaunchKind.CustomMap);
            }, smallFont: true);
            GameBridge.TrimZXButtonSteamSupports(_btnHostCustomMap);
            _btnHostCustomMap.X = Math.Max(_btnHostNewCampaign.X + _btnHostNewCampaign.Width + 4f * u, rightX + rightW - _btnHostCustomMap.Width - btnPairPadX);
            _roomView.AddObject(_btnHostCustomMap);

            float settingsPadX = 8f * u;
            float colGap = 10f * u;
            float colW = (rightW - settingsPadX * 2f - colGap) * 0.5f;
            float col1X = rightX + settingsPadX;
            float col2X = col1X + colW + colGap;

            float lblH = 14f * u;
            float cmbH = 22f * u;
            float settingsTop = ry + _btnHostCustomMap.Height + 3f * u;
            _roomSettingsTopY = settingsTop;
            _roomBodyH = bodyH;
            _roomLayoutUnit = u;

            float row1LblY = settingsTop + 5f * u;
            float row1CmbY = row1LblY + lblH + 2f * u;
            float row2LblY = row1CmbY + cmbH + 4f * u;
            float row2CmbY = row2LblY + lblH + 2f * u;
            float expLblH = 14f * u;
            float expBtnH = 23f * u;
            float expDescH = 24f * u;

            _roomSettingsPanelBg = NativeUiToolkit.CreateCrystalBackdrop(
                rightX, settingsTop, rightW, 130f * u, -10, areaInPixels: false,
                tint: NativeUiToolkit.CrystalPanelTint, borderColor: NativeUiToolkit.GoldBorder, borderPx: 1);
            _roomView.AddObject(_roomSettingsPanelBg);

            _lblGameMode = CreateTextBox(col1X, row1LblY, colW, lblH, 9f * u, FontStyle.Bold, Color.Khaki,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _lblGameMode.Text = Loc.T("lobby.lbl_game_mode");
            _lblGameMode.Z = 5;
            _roomView.AddObject(_lblGameMode);

            _cmbGameMode = CreateNativeComboBox(
                BuildGameModeOptions(),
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
            _lblBalancePreset.Text = Loc.T("lobby.lbl_balance_preset");
            _lblBalancePreset.Z = 5;
            _roomView.AddObject(_lblBalancePreset);

            var presetChoices = BuildBalancePresetOptions();
            _cmbBalancePreset = CreateNativeComboBox(
                presetChoices,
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
            _lblSpawnMode.Text = Loc.T("lobby.lbl_spawn_mode");
            _lblSpawnMode.Z = 5;
            _roomView.AddObject(_lblSpawnMode);

            _cmbSpawnMode = CreateNativeComboBox(
                BuildSpawnModeOptions(),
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
            _lblDefeatRule.Text = Loc.T("lobby.lbl_defeat_rule");
            _lblDefeatRule.Z = 5;
            _roomView.AddObject(_lblDefeatRule);

            _cmbDefeatRule = CreateNativeComboBox(
                BuildDefeatRuleOptions(),
                CoopSessionManager.DefeatRule == MultiFactionDefeatRule.AnyBaseLost ? 1 : 0,
                col2X, row2CmbY, colW, cmbH, idx =>
                {
                    CoopSessionManager.SetDefeatRule(idx == 1 ? MultiFactionDefeatRule.AnyBaseLost : MultiFactionDefeatRule.AllBasesLost);
                    RefreshUI();
                });
            _cmbDefeatRule.Z = 10;
            _roomView.AddObject(_cmbDefeatRule);

            // Row 3: Experimental Features (2-column grid matching Rows 1-2: Physics Override | Parallel Logic)
            _roomSettingsExpDivider = CreateSolidBox(
                col1X, settingsTop, rightW - settingsPadX * 2f, Math.Max(1f, 1f * u),
                NativeUiToolkit.DimBrassBorder, Color.Transparent, 0f);
            _roomSettingsExpDivider.Z = 4;
            _roomView.AddObject(_roomSettingsExpDivider);

            _lblExpPhysics = CreateTextBox(
                col1X, settingsTop, colW, expLblH,
                Math.Max(7.8f, 8.5f * u), FontStyle.Bold, Color.FromArgb(255, 240, 198, 116),
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _lblExpPhysics.Text = Loc.T("lobby.lbl_exp_physics");
            _lblExpPhysics.Z = 5;
            _roomView.AddObject(_lblExpPhysics);

            _btnExpPhysicsToggle = NativeUiToolkit.CreateButton(
                NativeButtonStyle.BarSmall, col1X, settingsTop, colW, expBtnH,
                Math.Max(8f, 8.6f * u), Loc.T("lobby.exp_btn_off"), Color.Silver, () =>
                {
                    CoopSessionManager.ToggleExperimentalPhysicsOverride();
                    RefreshUI();
                }, z: 6, areaInPixels: false);
            _roomView.AddObject(_btnExpPhysicsToggle);

            _lblExpPhysicsDesc = CreateTextBox(
                col1X, settingsTop, colW, expDescH,
                Math.Max(7.2f, 7.5f * u), FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.TopLeft, Color.Transparent, Color.Transparent, 0f);
            _lblExpPhysicsDesc.Text = Loc.T("lobby.exp_physics_desc");
            _lblExpPhysicsDesc.Z = 5;
            _roomView.AddObject(_lblExpPhysicsDesc);

            _lblExpParLogic = CreateTextBox(
                col2X, settingsTop, colW, expLblH,
                Math.Max(7.8f, 8.5f * u), FontStyle.Bold, Color.FromArgb(255, 240, 198, 116),
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _lblExpParLogic.Text = Loc.T("lobby.lbl_exp_par_logic");
            _lblExpParLogic.Z = 5;
            _roomView.AddObject(_lblExpParLogic);

            _btnExpParLogicToggle = NativeUiToolkit.CreateButton(
                NativeButtonStyle.BarSmall, col2X, settingsTop, colW, expBtnH,
                Math.Max(8f, 8.6f * u), Loc.T("lobby.exp_btn_off"), Color.Silver, () =>
                {
                    CoopSessionManager.ToggleExperimentalParallelLogic();
                    RefreshUI();
                }, z: 6, areaInPixels: false);
            _roomView.AddObject(_btnExpParLogicToggle);

            _lblExpParLogicDesc = CreateTextBox(
                col2X, settingsTop, colW, expDescH,
                Math.Max(7.2f, 7.5f * u), FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.TopLeft, Color.Transparent, Color.Transparent, 0f);
            _lblExpParLogicDesc.Text = Loc.T("lobby.exp_par_logic_desc");
            _lblExpParLogicDesc.Z = 5;
            _roomView.AddObject(_lblExpParLogicDesc);

            LayoutRoomSettingsPanel(CoopSessionManager.GameMode == CoopGameMode.MultiFaction);

            // Client controls share the right column when !IsHost
            float clientReadyY = 26f * u;
            _btnClientReady = CreateNativeButton(Loc.T("lobby.client_btn_ready"), rightX, clientReadyY, -30, ClientReadyClicked);
            _btnClientReady.X = rightX + (rightW - _btnClientReady.Width) * 0.5f;
            _roomView.AddObject(_btnClientReady);

            float hintY = clientReadyY + _btnClientReady.Height + 12f * u;
            float hintH = Math.Max(180f * u, bodyH - hintY - 14f * u);
            _clientHintBg = NativeUiToolkit.CreateCrystalBackdrop(
                rightX, hintY, rightW, hintH, -5, areaInPixels: false,
                tint: NativeUiToolkit.CrystalPanelTint, borderColor: NativeUiToolkit.BrassBorder, borderPx: 1);
            _roomView.AddObject(_clientHintBg);

            _clientHintText = NativeUiToolkit.CreateTransparentLabel(rightX + 8f * u, hintY, rightW - 16f * u, hintH, 10.5f * u, FontStyle.Regular, NativeUiToolkit.IvoryText,
                ContentAlignment.MiddleLeft, 2, areaInPixels: false);
            _roomView.AddObject(_clientHintText);
        }

        private static void LayoutRoomSettingsPanel(bool isMultiFaction)
        {
            if (_roomSettingsPanelBg == null) return;

            float u = _roomLayoutUnit > 0f ? _roomLayoutUnit : 1f;
            float top = _roomSettingsTopY;
            float lblH = 14f * u;
            float cmbH = 22f * u;

            float row1LblY = top + 5f * u;
            float row1CmbY = row1LblY + lblH + 2f * u;
            float row2LblY = row1CmbY + cmbH + 4f * u;
            float row2CmbY = row2LblY + lblH + 2f * u;

            float upperBottom = isMultiFaction ? (row2CmbY + cmbH) : (row1CmbY + cmbH);
            float expDivY = upperBottom + (isMultiFaction ? 6f * u : 7f * u);
            float expLblH = 14f * u;
            float expLblY = expDivY + (isMultiFaction ? 4f * u : 5f * u);
            float expBtnH = 23f * u;
            float expBtnY = expLblY + expLblH + 2f * u;
            float expDescH = 24f * u;
            float expDescY = expBtnY + expBtnH + 3f * u;
            float desiredBottom = expDescY + expDescH + 5f * u;
            float maxBottom = _roomBodyH - 8f * u;
            if (maxBottom > top + 96f * u && desiredBottom > maxBottom)
            {
                float excess = desiredBottom - maxBottom;
                float shift = Math.Min(excess, 14f * u);
                expDivY -= shift * 0.3f;
                expLblY -= shift * 0.5f;
                expBtnY -= shift * 0.75f;
                expDescY -= shift;
                desiredBottom = maxBottom;
            }

            _roomSettingsPanelBg.Height = Math.Max(96f * u, desiredBottom - top);
            if (_roomSettingsExpDivider != null) _roomSettingsExpDivider.Y = expDivY;
            if (_lblExpPhysics != null) _lblExpPhysics.Y = expLblY;
            if (_btnExpPhysicsToggle != null) _btnExpPhysicsToggle.Y = expBtnY;
            if (_lblExpPhysicsDesc != null) _lblExpPhysicsDesc.Y = expDescY;
            if (_lblExpParLogic != null) _lblExpParLogic.Y = expLblY;
            if (_btnExpParLogicToggle != null) _btnExpParLogicToggle.Y = expBtnY;
            if (_lblExpParLogicDesc != null) _lblExpParLogicDesc.Y = expDescY;
        }

        private static void BuildLocalChaosPanel(float leftW, float panelY, float bodyH, float u)
        {
            _chaosAdjustButtons.Clear();
            float chaosH = Math.Min(110f * u, Math.Max(98f * u, bodyH - panelY - 10f * u));
            _chaosPanel = new DXObject
            {
                X = 0f,
                Y = panelY,
                Width = leftW,
                Height = chaosH
            };
            _roomView.AddObject(_chaosPanel);

            _chaosPanelBg = NativeUiToolkit.CreateCrystalBackdrop(
                0f, 0f, leftW, chaosH, 0, areaInPixels: false,
                tint: NativeUiToolkit.CrystalPanelTint, borderColor: NativeUiToolkit.DimBrassBorder, borderPx: 1);
            _chaosPanel.AddObject(_chaosPanelBg);

            _chaosTitleText = NativeUiToolkit.CreateTransparentLabel(10f * u, 5f * u, 184f * u, 24f * u, 10f * u, FontStyle.Bold, NativeUiToolkit.GoldText,
                ContentAlignment.MiddleLeft, 2, areaInPixels: false, initialText: Loc.T("chaos.title_idle"));
            _chaosPanel.AddObject(_chaosTitleText);

            _btnChaosToggle = NativeUiToolkit.CreateButton(
                NativeButtonStyle.BarSmall, 196f * u, 5f * u, 90f * u, 24f * u, 9f * u,
                Loc.T("chaos.btn_off"), Color.Silver, () =>
                {
                    CoopSessionManager.ToggleLocalChaosEnabled();
                    RefreshUI();
                }, z: 4, areaInPixels: false);
            _chaosPanel.AddObject(_btnChaosToggle);

            float presetX = 290f * u;
            _btnChaosPreset = NativeUiToolkit.CreateButton(
                NativeButtonStyle.RectangularSmall, presetX, 5f * u, leftW - presetX - 8f * u, 24f * u, 9f * u,
                Loc.F("chaos.btn_preset", Loc.T("chaos.preset_normal")), NativeUiToolkit.GoldText, CycleChaosPresetClicked, z: 4, areaInPixels: false);
            _chaosPanel.AddObject(_btnChaosPreset);

            float row1Y = 33f * u;
            float row2Y = 58f * u;
            float row3Y = 83f * u;
            float labelW = 180f * u;
            float rowH = 22f * u;

            _chaosLatencyText = NativeUiToolkit.CreateTransparentLabel(12f * u, row1Y, labelW, rowH, 9.5f * u, FontStyle.Regular, NativeUiToolkit.IvoryText,
                ContentAlignment.MiddleLeft, 2, areaInPixels: false);
            _chaosPanel.AddObject(_chaosLatencyText);

            _chaosJitterText = NativeUiToolkit.CreateTransparentLabel(12f * u, row2Y, labelW, rowH, 9.5f * u, FontStyle.Regular, NativeUiToolkit.IvoryText,
                ContentAlignment.MiddleLeft, 2, areaInPixels: false);
            _chaosPanel.AddObject(_chaosJitterText);

            _chaosLossText = NativeUiToolkit.CreateTransparentLabel(12f * u, row3Y, labelW, rowH, 9.5f * u, FontStyle.Regular, NativeUiToolkit.IvoryText,
                ContentAlignment.MiddleLeft, 2, areaInPixels: false);
            _chaosPanel.AddObject(_chaosLossText);

            float btnStartX = 196f * u;
            float btnW = 43f * u;
            float btnGap = 4f * u;
            float btnH = 21f * u;

            AddChaosStepRow(row1Y, btnStartX, btnW, btnGap, btnH, u,
                new[] { ("-50", -50), ("-10", -10), ("+10", 10), ("+50", 50) },
                delta => AdjustChaosLatency(delta));

            AddChaosStepRow(row2Y, btnStartX, btnW, btnGap, btnH, u,
                new[] { ("-20", -20), ("-5", -5), ("+5", 5), ("+20", 20) },
                delta => AdjustChaosJitter(delta));

            AddChaosStepRow(row3Y, btnStartX, btnW, btnGap, btnH, u,
                new[] { ("-5%", -5), ("-1%", -1), ("+1%", 1), ("+5%", 5) },
                delta => AdjustChaosLossPercent(delta));

            _chaosClientNoteBg = NativeUiToolkit.CreateCrystalBackdrop(
                btnStartX, row1Y, leftW - btnStartX - 8f * u, row3Y + rowH - row1Y, 1, areaInPixels: false,
                tint: NativeUiToolkit.CrystalRowTint, borderColor: NativeUiToolkit.DimBrassBorder, borderPx: 1);
            _chaosPanel.AddObject(_chaosClientNoteBg);

            _chaosClientNoteText = NativeUiToolkit.CreateTransparentLabel(
                btnStartX + 6f * u, row1Y, leftW - btnStartX - 20f * u, row3Y + rowH - row1Y,
                9.2f * u, FontStyle.Regular, Color.LightSteelBlue, ContentAlignment.MiddleLeft,
                3, areaInPixels: false);
            _chaosPanel.AddObject(_chaosClientNoteText);
        }

        private static void BuildLanTipPanel(float leftW, float panelY, float bodyH, float u)
        {
            float tipH = Math.Min(108f * u, Math.Max(96f * u, bodyH - panelY - 12f * u));
            _lanTipPanel = new DXObject
            {
                X = 0f,
                Y = panelY,
                Width = leftW,
                Height = tipH,
                Visible = false
            };
            _roomView.AddObject(_lanTipPanel);

            var bg = NativeUiToolkit.CreateCrystalBackdrop(
                0f, 0f, leftW, tipH, 0, areaInPixels: false,
                tint: NativeUiToolkit.CrystalPanelTint, borderColor: NativeUiToolkit.GoldBorder, borderPx: 1);
            _lanTipPanel.AddObject(bg);

            float padX = 11f * u;
            float textW = leftW - padX * 2f;

            _lanTipTitleLabel = NativeUiToolkit.CreateTransparentLabel(padX, 5f * u, textW, 19f * u, 9.4f * u, FontStyle.Bold, NativeUiToolkit.GoldText,
                ContentAlignment.MiddleLeft, 2, areaInPixels: false, initialText: Loc.T("lobby.lan_tip_title"));
            _lanTipPanel.AddObject(_lanTipTitleLabel);

            float bodyH_tip = Math.Max(42f * u, tipH - 58f * u);
            _lanTipBodyLabel = NativeUiToolkit.CreateTransparentLabel(padX, 24f * u, textW, bodyH_tip, 8.4f * u, FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.MiddleLeft, 2, areaInPixels: false,
                initialText: Loc.T("lobby.lan_tip_body"));
            _lanTipPanel.AddObject(_lanTipBodyLabel);

            float addrY = Math.Max(68f * u, tipH - 30f * u);
            _lanHostAddrText = NativeUiToolkit.CreateTransparentLabel(
                padX, addrY, textW - 102f * u, 24f * u, 8.8f * u, FontStyle.Bold, NativeUiToolkit.MintText,
                ContentAlignment.MiddleLeft, 2, areaInPixels: false);
            _lanTipPanel.AddObject(_lanHostAddrText);

            _btnCopyLanAddr = NativeUiToolkit.CreateButton(
                NativeButtonStyle.RectangularSmall,
                leftW - padX - 92f * u, addrY, 92f * u, 24f * u,
                Math.Max(8f, 8.8f * u), Loc.T("lobby.lan_btn_copy"), NativeUiToolkit.IvoryText,
                CopyHostLanAddressClicked, z: 4, areaInPixels: false);
            _lanTipPanel.AddObject(_btnCopyLanAddr);
        }

        private static void AddChaosStepRow(
            float y, float startX, float w, float gap, float h, float u,
            (string Text, int Delta)[] steps, Action<int> onDelta)
        {
            for (int i = 0; i < steps.Length; i++)
            {
                int d = steps[i].Delta;
                var b = NativeUiToolkit.CreateButton(
                    NativeButtonStyle.RectangularSmall,
                    startX + i * (w + gap), y, w, h, Math.Max(8f, 8.8f * u),
                    steps[i].Text, NativeUiToolkit.IvoryText, () => onDelta(d),
                    z: 4, areaInPixels: false);
                _chaosAdjustButtons.Add(b);
                _chaosPanel.AddObject(b);
            }
        }

        private static string GetLanguageToggleLabel()
        {
            switch (LocalPreferencesStore.LanguagePreference)
            {
                case LocalPreferencesStore.ModLanguagePref.Zh:
                    return Loc.T("lobby.lang_zh");
                case LocalPreferencesStore.ModLanguagePref.En:
                    return Loc.T("lobby.lang_en");
                default:
                    return Loc.IsChinese ? Loc.T("lobby.lang_auto_zh") : Loc.T("lobby.lang_auto_en");
            }
        }

        private static List<string> BuildGameModeOptions() =>
            new List<string> { Loc.T("lobby.opt_mode_archon"), Loc.T("lobby.opt_mode_mf") };

        private static List<string> BuildBalancePresetOptions() =>
            OneSixTwoZeroZeroManager.IsEnvironmentActive
                ? new List<string> { Loc.T("lobby.opt_preset_balanced"), Loc.T("lobby.opt_preset_vanilla") }
                : new List<string> { Loc.T("lobby.opt_preset_balanced"), Loc.T("lobby.opt_preset_balanced_plus"), Loc.T("lobby.opt_preset_vanilla") };

        private static List<string> BuildSpawnModeOptions() =>
            new List<string> { Loc.T("lobby.opt_spawn_sep"), Loc.T("lobby.opt_spawn_clus") };

        private static List<string> BuildDefeatRuleOptions() =>
            new List<string> { Loc.T("lobby.opt_defeat_all"), Loc.T("lobby.opt_defeat_any") };

        private static void UpdateComboBoxLanguageItems(DXTextComboBox cb, List<string> items)
        {
            if (cb == null) return;
            cb.Items = items;
            ResetComboTextSurface(cb);
            try
            {
                if (cb.ListView != null && cb.ListView.Rows != null)
                {
                    for (int i = 0; i < cb.ListView.Rows.Count; i++)
                    {
                        var cellObj = cb.ListView.Rows[i]?.Cells[0]?.Object as DXTextObject;
                        if (cellObj != null && i < items.Count)
                        {
                            ResetTextSurface(cellObj);
                            cellObj.Text = items[i];
                        }
                    }
                }
            }
            catch { }
        }

        private static void RefreshUI()
        {
            if (_window == null || _isClosing) return;

            GameBridge.SetZXWindowTitle(_window, Loc.F("lobby.window_title", ModInfo.Tag));
            GameBridge.SetZXButtonSteamText(_closeBtn, Loc.T("lobby.close_btn"));
            _btnLanguageToggle?.UpdateState(GetLanguageToggleLabel(), NativeUiToolkit.GoldText, hueRotation: 0f, colorHue: Color.White);

            CoopSessionManager.RefreshLocalExternalModsConflictIfDue();
            bool inSession = CoopSessionManager.IsSessionActive;
            RefreshHeaderAndConnections(inSession);

            if (_bottomLeaveBtn != null)
            {
                _bottomLeaveBtn.Visible = inSession;
                _bottomLeaveBtn.Enabled = inSession;
                if (inSession)
                {
                    bool isHostNow = CoopSessionManager.Transport.IsHost;
                    GameBridge.SetZXButtonSteamText(_bottomLeaveBtn,
                        isHostNow ? Loc.T("lobby.btn_disband_room") : Loc.T("lobby.btn_leave_room"));
                }
            }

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
            SetDynamicText(_entryLeftTitle, Loc.T("lobby.entry_left_title"));
            SetDynamicText(_entryRightTitle, Loc.T("lobby.entry_right_title"));
            SetDynamicText(_joinTipLabel, Loc.T("lobby.join_tip"));
            GameBridge.SetZXButtonSteamText(_btnCreateSteam, Loc.T("lobby.btn_create_steam"));
            GameBridge.SetZXButtonSteamText(_btnCreateLoopback, Loc.T("lobby.btn_create_loopback"));
            GameBridge.SetZXButtonSteamText(_btnCreateLan, Loc.T("lobby.btn_create_lan"));
            GameBridge.SetZXButtonSteamText(_btnJoinLan, Loc.T("lobby.btn_join_lan"));
            GameBridge.SetZXButtonSteamText(_btnJoinLast, Loc.T("lobby.btn_join_last"));
            GameBridge.SetZXButtonSteamText(_btnRefreshProbe, _probeInFlight ? Loc.T("lobby.btn_refresh_probing") : Loc.T("lobby.btn_refresh_probe"));
            _btnPasteJoinLan?.UpdateState(Loc.T("lobby.btn_paste_join"), NativeUiToolkit.IvoryText, hueRotation: 0f, colorHue: Color.White);
            if (_btnRefreshProbe != null)
                _btnRefreshProbe.Enabled = !_probeInFlight;

            string lastAddress = LanEndpointStore.LastJoinAddress;
            bool hasLastAddress = !string.IsNullOrWhiteSpace(lastAddress);
            if (_btnJoinLast != null)
                _btnJoinLast.Enabled = hasLastAddress;
            SetDynamicText(_lastLanAddressText,
                hasLastAddress ? Loc.F("lobby.last_addr_some", lastAddress) : Loc.T("lobby.last_addr_none"),
                textColor: hasLastAddress ? Color.LightGreen : Color.Silver);

            int savedCount = LanEndpointStore.SavedJoinAddresses.Count;
            if (_btnManageLanHistory != null)
            {
                _btnManageLanHistory.Enabled = savedCount > 0;
                _btnManageLanHistory.UpdateState(
                    Loc.F("lobby.btn_history", savedCount),
                    savedCount > 0 ? NativeUiToolkit.GoldText : Color.Silver,
                    hueRotation: 0f,
                    colorHue: Color.White);
            }

            var rooms = _lastDiscovery?.Rooms ?? new List<DiscoveredRoomInfo>();
            int totalRooms = rooms.Count;
            int probedSaved = _lastDiscovery?.SavedEndpointsProbed ?? 0;

            if (_probeInFlight)
            {
                SetDynamicText(_discoverySummaryText, Loc.T("lobby.summary_probing"), textColor: Color.Gold);
            }
            else if (totalRooms > 0)
            {
                string savedHint = probedSaved > 0 ? Loc.F("lobby.summary_found_saved", probedSaved) : string.Empty;
                SetDynamicText(_discoverySummaryText, Loc.F("lobby.summary_found", totalRooms, savedHint), textColor: Color.SpringGreen);
            }
            else if (_hasRunDiscoveryOnce)
            {
                string savedHint = probedSaved > 0 ? Loc.F("lobby.summary_none_saved", probedSaved) : string.Empty;
                SetDynamicText(_discoverySummaryText, Loc.F("lobby.summary_none", savedHint), textColor: Color.Silver);
            }
            else
            {
                SetDynamicText(_discoverySummaryText, Loc.T("lobby.summary_click_refresh"), textColor: Color.Silver);
            }

            if (totalRooms == 0)
            {
                for (int i = 0; i < DiscoveredRowsPerPage; i++)
                {
                    if (_roomRows[i]?.Background != null)
                        _roomRows[i].Background.Visible = false;
                }

                if (_emptyDiscoveryText != null)
                {
                    _emptyDiscoveryText.Visible = true;
                    string emptyMsg = _probeInFlight
                        ? Loc.T("lobby.empty_probing")
                        : Loc.T("lobby.empty_hint");
                    SetDynamicText(_emptyDiscoveryText, emptyMsg,
                        textColor: _probeInFlight ? Color.Khaki : Color.Silver);
                }
                SetBorder(_discoveryPanelBg, _probeInFlight ? NativeUiToolkit.GoldBorder : NativeUiToolkit.BrassBorder, 1);

                if (_btnPrevRoomsPage != null) _btnPrevRoomsPage.Visible = false;
                if (_lblRoomsPage != null) _lblRoomsPage.Visible = false;
                if (_btnNextRoomsPage != null) _btnNextRoomsPage.Visible = false;
            }
            else
            {
                if (_emptyDiscoveryText != null)
                    _emptyDiscoveryText.Visible = false;
                SetBorder(_discoveryPanelBg, NativeUiToolkit.GoldBorder, 1);

                int totalPages = (totalRooms + DiscoveredRowsPerPage - 1) / DiscoveredRowsPerPage;
                if (_discoveryPage >= totalPages) _discoveryPage = totalPages - 1;
                if (_discoveryPage < 0) _discoveryPage = 0;

                int startIdx = _discoveryPage * DiscoveredRowsPerPage;
                for (int i = 0; i < DiscoveredRowsPerPage; i++)
                {
                    var row = _roomRows[i];
                    if (row?.Background == null) continue;

                    int idx = startIdx + i;
                    if (idx >= totalRooms)
                    {
                        row.Background.Visible = false;
                        continue;
                    }

                    var room = rooms[idx];
                    row.Background.Visible = true;

                    Color stripColor = room.Source == DiscoveredRoomSource.LocalLoopback
                        ? Color.DeepSkyBlue
                        : (room.Source == DiscoveredRoomSource.LanBroadcast ? Color.SpringGreen : Color.Gold);
                    if (row.SourceStrip != null)
                        row.SourceStrip.Image = DXImage.FromColor(stripColor);

                    Color borderColor = !room.VersionMatched
                        ? Color.OrangeRed
                        : (room.IsJoinable ? Color.SpringGreen : Color.Orange);
                    SetBorder(row.Background, borderColor, room.IsJoinable ? 1 : 2);

                    string phaseLabel = DescribePhase((LobbyRoomPhase)room.RoomPhase);
                    string shortHost = TruncateForRow(room.HostName, 14);
                    string titleStr = Loc.F("lobby.room_title", room.GetSourceLabel(), shortHost, room.PlayerCount, room.MaxPlayers, phaseLabel);
                    SetDynamicText(row.TitleLabel, titleStr,
                        textColor: room.IsJoinable ? NativeUiToolkit.IvoryText : Color.Orange);

                    string modeTag = room.GameMode == 1 ? Loc.T("lobby.room_mode_mf") : Loc.T("lobby.room_mode_archon");
                    string rttStr = room.RttMs >= 0.0 ? $"{room.RttMs:F0}ms" : "--";
                    string detailStr = room.VersionMatched
                        ? $"{room.ConnectTarget}  |  {modeTag}  |  {rttStr}"
                        : Loc.F("lobby.room_ver_mismatch_detail", room.ConnectTarget, room.VersionTag);
                    SetDynamicText(row.DetailLabel, detailStr,
                        textColor: room.VersionMatched ? Color.Silver : Color.OrangeRed);

                    if (row.JoinButton != null)
                    {
                        row.JoinButton.Enabled = room.IsJoinable;
                        string btnText = !room.VersionMatched
                            ? Loc.T("lobby.btn_join_ver_mismatch")
                            : (room.PlayerCount >= room.MaxPlayers ? Loc.T("lobby.btn_join_full") : Loc.T("lobby.btn_join"));
                        row.JoinButton.UpdateState(
                            btnText,
                            room.IsJoinable ? NativeUiToolkit.MintText : Color.Silver,
                            hueRotation: 0f,
                            colorHue: room.IsJoinable ? Color.FromArgb(255, 195, 255, 205) : Color.FromArgb(255, 150, 150, 150));
                    }
                }

                bool multiPage = totalPages > 1;
                if (_btnPrevRoomsPage != null)
                {
                    _btnPrevRoomsPage.Visible = multiPage;
                    _btnPrevRoomsPage.Enabled = _discoveryPage > 0;
                }
                if (_lblRoomsPage != null)
                {
                    _lblRoomsPage.Visible = multiPage;
                    SetDynamicText(_lblRoomsPage, $"{_discoveryPage + 1}/{totalPages}", textColor: Color.Khaki);
                }
                if (_btnNextRoomsPage != null)
                {
                    _btnNextRoomsPage.Visible = multiPage;
                    _btnNextRoomsPage.Enabled = _discoveryPage + 1 < totalPages;
                }
            }

            SetDynamicText(_entryMessageText, _entryStatusMessage ?? string.Empty);
        }

        private static void RefreshRoomView()
        {
            bool isHost = CoopSessionManager.Transport.IsHost;
            byte localId = CoopSessionManager.Transport.LocalPlayerId;
            var peers = CoopSessionManager.GetEffectivePeers();

            bool isMultiFaction = CoopSessionManager.GameMode == CoopGameMode.MultiFaction;
            string modeTitle = isMultiFaction ? Loc.T("lobby.roster_mode_mf") : Loc.T("lobby.roster_mode_archon");
            SetDynamicText(_rosterHeaderText, Loc.F("lobby.roster_header", peers.Count, modeTitle));
            SetDynamicText(_roomRightHeader, Loc.T("lobby.right_header"));
            SetDynamicText(_lblGameMode, Loc.T("lobby.lbl_game_mode"));
            SetDynamicText(_lblBalancePreset, Loc.T("lobby.lbl_balance_preset"));
            SetDynamicText(_lblSpawnMode, Loc.T("lobby.lbl_spawn_mode"));
            SetDynamicText(_lblDefeatRule, Loc.T("lobby.lbl_defeat_rule"));
            SetDynamicText(_lblExpPhysics, Loc.T("lobby.lbl_exp_physics"));
            SetDynamicText(_lblExpPhysicsDesc,
                CoopSessionManager.IsExperimentalPhysicsLockedByEnv
                    ? Loc.T("lobby.exp_physics_desc_env")
                    : Loc.T("lobby.exp_physics_desc"));
            SetDynamicText(_lblExpParLogic, Loc.T("lobby.lbl_exp_par_logic"));
            SetDynamicText(_lblExpParLogicDesc,
                CoopSessionManager.IsExperimentalParallelLogicLockedByEnv
                    ? Loc.T("lobby.exp_par_logic_desc_env")
                    : Loc.T("lobby.exp_par_logic_desc"));
            GameBridge.SetZXButtonSteamText(_btnHostLoadSave, Loc.T("lobby.btn_load_save"));
            GameBridge.SetZXButtonSteamText(_btnHostNewSurvival, Loc.T("lobby.btn_new_survival"));
            if (_btnHostNewCampaign != null) GameBridge.SetZXButtonSteamText(_btnHostNewCampaign, Loc.T("lobby.btn_new_campaign"));
            GameBridge.SetZXButtonSteamText(_btnHostCustomMap, Loc.T("lobby.btn_custom_map"));

            bool curLangZh = Loc.IsChinese;
            if (_lastComboLangChinese != curLangZh)
            {
                _lastComboLangChinese = curLangZh;
                UpdateComboBoxLanguageItems(_cmbGameMode, BuildGameModeOptions());
                UpdateComboBoxLanguageItems(_cmbBalancePreset, BuildBalancePresetOptions());
                UpdateComboBoxLanguageItems(_cmbSpawnMode, BuildSpawnModeOptions());
                UpdateComboBoxLanguageItems(_cmbDefeatRule, BuildDefeatRuleOptions());
            }

            byte localSlot = CoopSessionManager.GetFactionSlotForTransportId(localId);
            bool settingsLocked = CoopSessionManager.AreLobbySettingsLocked;
            bool canSwapSeat = CoopSessionManager.IsSessionActive
                && !settingsLocked
                && localId != 0;

            for (int i = 0; i < 3; i++)
            {
                byte slotFactionId = (byte)(i + 1);
                PeerInfo match = null;
                foreach (var p in peers)
                {
                    if (p != null && p.EffectiveFactionSlot == slotFactionId) { match = p; break; }
                }

                var row = _slots[i];
                if (match != null)
                {
                    bool isMe = match.PlayerId == localId;
                    bool isSlotHost = match.PlayerId == 1;
                    if (row.Background != null)
                    {
                        row.Background.Saturation = 1f;
                        row.Background.Brightness = isMe ? 1.05f : 0.94f;
                        SetBorder(row.Background, isMe ? SlotColors[i] : NativeUiToolkit.GoldBorder, isMe ? 2 : 1);
                    }
                    if (row.Swatch != null)
                        row.Swatch.Image = DXImage.FromColor(SlotColors[i]);

                    SetDynamicText(row.NameLabel, $"P{slotFactionId} · {match.PlayerName}{(isMe ? Loc.T("lobby.slot_me_suffix") : string.Empty)}",
                        textColor: NativeUiToolkit.IvoryText);

                    if (isSlotHost)
                    {
                        if (row.StatusIcon != null)
                        {
                            row.StatusIcon.Visible = true;
                            NativeUiToolkit.ApplySprite(row.StatusIcon, "Interface", "StarGold");
                            row.StatusIcon.ColorHue = Color.White;
                        }
                        SetDynamicText(row.RoleBadge, Loc.T("lobby.badge_host"), textColor: NativeUiToolkit.GoldText);
                    }
                    else if (match.IsReady)
                    {
                        if (row.StatusIcon != null)
                        {
                            row.StatusIcon.Visible = true;
                            NativeUiToolkit.ApplySprite(row.StatusIcon, "Interface", "CheckMark");
                            row.StatusIcon.ColorHue = Color.White;
                        }
                        SetDynamicText(row.RoleBadge, Loc.T("lobby.badge_ready"), textColor: NativeUiToolkit.MintText);
                    }
                    else
                    {
                        if (row.StatusIcon != null) row.StatusIcon.Visible = false;
                        SetDynamicText(row.RoleBadge, Loc.T("lobby.badge_not_ready"), textColor: Color.Orange);
                    }

                    if (row.SwapButton != null)
                    {
                        row.SwapButton.Visible = canSwapSeat && !isMe;
                        if (row.SwapButton.Visible)
                        {
                            row.SwapButton.UpdateState(Loc.T("lobby.btn_swap"), NativeUiToolkit.GoldText, hueRotation: 0f, colorHue: Color.White);
                        }
                    }
                }
                else
                {
                    if (row.Background != null)
                    {
                        row.Background.Saturation = 0.35f;
                        row.Background.Brightness = 0.72f;
                        SetBorder(row.Background, NativeUiToolkit.DimBrassBorder, 1);
                    }
                    if (row.Swatch != null)
                        row.Swatch.Image = DXImage.FromColor(Color.FromArgb(90, SlotColors[i]));
                    if (row.StatusIcon != null) row.StatusIcon.Visible = false;

                    SetDynamicText(row.NameLabel, Loc.F("lobby.slot_empty_name", slotFactionId),
                        textColor: Color.DimGray);
                    SetDynamicText(row.RoleBadge, Loc.T("lobby.badge_empty"), textColor: Color.DimGray);

                    if (row.SwapButton != null)
                    {
                        row.SwapButton.Visible = canSwapSeat && slotFactionId != localSlot;
                        if (row.SwapButton.Visible)
                        {
                            row.SwapButton.UpdateState(Loc.T("lobby.btn_move_here"), NativeUiToolkit.IvoryText, hueRotation: 52f, colorHue: Color.White);
                        }
                    }
                }
            }

            UpdateRoomBanner(isHost, peers.Count);

            _btnInviteSteam.Visible = isHost;
            _btnHostLoadSave.Visible = isHost;
            _btnHostNewSurvival.Visible = isHost;
            if (_btnHostNewCampaign != null) _btnHostNewCampaign.Visible = isHost;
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
            if (_roomSettingsExpDivider != null) _roomSettingsExpDivider.Visible = isHost;
            if (_lblExpPhysics != null) _lblExpPhysics.Visible = isHost;
            if (_lblExpPhysicsDesc != null) _lblExpPhysicsDesc.Visible = isHost;
            if (_btnExpPhysicsToggle != null) _btnExpPhysicsToggle.Visible = isHost;
            if (_lblExpParLogic != null) _lblExpParLogic.Visible = isHost;
            if (_lblExpParLogicDesc != null) _lblExpParLogicDesc.Visible = isHost;
            if (_btnExpParLogicToggle != null) _btnExpParLogicToggle.Visible = isHost;
            if (isHost) LayoutRoomSettingsPanel(isMultiFaction);
            if (!isHost || !isMultiFaction || settingsLocked)
            {
                try { _cmbSpawnMode?.ListView?.RemoveFromScene(); } catch { }
                try { _cmbDefeatRule?.ListView?.RemoveFromScene(); } catch { }
            }
            if (!isHost || settingsLocked) DismissOpenComboDropdowns();

            _btnClientReady.Visible = !isHost;
            if (_clientHintBg != null) _clientHintBg.Visible = !isHost;
            _clientHintText.Visible = !isHost;

            string presetDesc = CoopBalanceManager.DescribePreset(CoopSessionManager.BalancePreset);

            if (isHost)
            {
                var unwrapped = CoopSessionManager.UnwrapTransport();
                bool isSteam = unwrapped is SteamP2PTransport;
                var steamTrans = unwrapped as SteamP2PTransport;
                bool lobbyValid = steamTrans != null && steamTrans.CurrentLobbyId.IsValid();
                bool directInviteReady = steamTrans != null && steamTrans.IsDirectSteamInviteMode;
                bool canInvite = steamTrans != null && steamTrans.CanInviteFriends;
                string lobbyErr = steamTrans?.LobbyError;
                if (string.IsNullOrEmpty(lobbyErr))
                    lobbyErr = CoopSessionManager.SteamLobbyError;
                bool hasLobbyErr = isSteam && !canInvite && !string.IsNullOrEmpty(lobbyErr);
                _btnInviteSteam.Enabled = isSteam && (canInvite || hasLobbyErr);
                GameBridge.SetZXButtonSteamText(_btnInviteSteam,
                    hasLobbyErr
                        ? Loc.T("lobby.btn_lobby_failed")
                        : (directInviteReady && !lobbyValid
                            ? Loc.T("lobby.btn_invite_steam_direct")
                            : ((isSteam && !canInvite) ? Loc.T("lobby.btn_creating_lobby") : Loc.T("lobby.btn_invite_steam"))));
                GameBridge.SetZXButtonSteamHue(_btnInviteSteam, hasLobbyErr ? 140 : 0);

                bool canStart = CoopSessionManager.CanHostAttemptStart && !settingsLocked;
                bool hasSaves = GameBridge.HasAnySaveGames();

                _btnHostLoadSave.Enabled = canStart && hasSaves;
                _btnHostNewSurvival.Enabled = canStart;
                if (_btnHostNewCampaign != null) _btnHostNewCampaign.Enabled = canStart;
                _btnHostCustomMap.Enabled = canStart;

                if (_cmbGameMode != null) _cmbGameMode.Enabled = !settingsLocked;
                if (_cmbBalancePreset != null) _cmbBalancePreset.Enabled = !settingsLocked;
                if (_cmbSpawnMode != null) _cmbSpawnMode.Enabled = !settingsLocked;
                if (_cmbDefeatRule != null) _cmbDefeatRule.Enabled = !settingsLocked;
                if (_btnExpPhysicsToggle != null)
                {
                    bool expOn = CoopSessionManager.ExperimentalPhysicsOverride;
                    bool expLocked = settingsLocked || CoopSessionManager.IsExperimentalPhysicsLockedByEnv;
                    _btnExpPhysicsToggle.Enabled = !expLocked;
                    if (expOn)
                    {
                        _btnExpPhysicsToggle.UpdateState(
                            Loc.T("lobby.exp_btn_on"),
                            expLocked ? Color.FromArgb(255, 165, 200, 175) : NativeUiToolkit.MintText,
                            hueRotation: -30f,
                            colorHue: expLocked ? Color.FromArgb(255, 175, 185, 175) : Color.White);
                    }
                    else
                    {
                        _btnExpPhysicsToggle.UpdateState(
                            Loc.T("lobby.exp_btn_off"),
                            Color.Silver,
                            hueRotation: 0f,
                            colorHue: Color.FromArgb(255, 148, 152, 145));
                    }
                }
                if (_btnExpParLogicToggle != null)
                {
                    bool parOn = CoopSessionManager.ExperimentalParallelLogic;
                    bool parLocked = settingsLocked || CoopSessionManager.IsExperimentalParallelLogicLockedByEnv;
                    _btnExpParLogicToggle.Enabled = !parLocked;
                    if (parOn)
                    {
                        _btnExpParLogicToggle.UpdateState(
                            Loc.T("lobby.exp_btn_on"),
                            parLocked ? Color.FromArgb(255, 165, 200, 175) : NativeUiToolkit.MintText,
                            hueRotation: -30f,
                            colorHue: parLocked ? Color.FromArgb(255, 175, 185, 175) : Color.White);
                    }
                    else
                    {
                        _btnExpParLogicToggle.UpdateState(
                            Loc.T("lobby.exp_btn_off"),
                            Color.Silver,
                            hueRotation: 0f,
                            colorHue: Color.FromArgb(255, 148, 152, 145));
                    }
                }

                GameBridge.SetZXButtonSteamHue(_btnHostLoadSave, (canStart && hasSaves) ? -30 : 0);
                GameBridge.SetZXButtonSteamHue(_btnHostNewSurvival, canStart ? -30 : 0);
                if (_btnHostNewCampaign != null) GameBridge.SetZXButtonSteamHue(_btnHostNewCampaign, canStart ? -30 : 0);
                GameBridge.SetZXButtonSteamHue(_btnHostCustomMap, canStart ? -30 : 0);

                EnsureComboBoxThemeApplied();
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
                        if (OneSixTwoZeroZeroManager.IsEnvironmentActive
                            && CoopSessionManager.BalancePreset == CoopBalancePreset.BalancedPlus)
                        {
                            CoopSessionManager.SetBalancePreset(CoopBalancePreset.Balanced);
                        }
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
                bool blockedByMismatch = CoopSessionManager.HasVersionMismatch;
                bool needsModConfirm = !blockedByMismatch && CoopSessionManager.HasUnconfirmedSyncAffectingMods;
                bool lockReadyDuringLoad = ready && (CoopSessionManager.IsInSyncedLevel || CoopSessionManager.RoomPhase == LobbyRoomPhase.HostLoadingLevel);
                _btnClientReady.Enabled = joined && !lockReadyDuringLoad && (!blockedByMismatch || ready);
                string readyBtnLabel = !joined
                    ? Loc.T("lobby.client_btn_connecting")
                    : (ready
                        ? Loc.T("lobby.client_btn_unready")
                        : (blockedByMismatch
                            ? Loc.T("lobby.client_btn_ver_mismatch")
                            : (needsModConfirm ? Loc.T("lobby.client_btn_confirm_mods") : Loc.T("lobby.client_btn_ready"))));
                GameBridge.SetZXButtonSteamText(_btnClientReady, readyBtnLabel);
                GameBridge.SetZXButtonSteamHue(_btnClientReady, (ready || blockedByMismatch || needsModConfirm) ? 0 : -30);

                string defeatDesc = CoopSessionManager.DefeatRule == MultiFactionDefeatRule.AnyBaseLost
                    ? Loc.T("lobby.defeat_desc_any")
                    : Loc.T("lobby.defeat_desc_all");
                string spawnDesc = CoopSessionManager.SpawnMode == MultiFactionSpawnMode.Clustered
                    ? Loc.T("lobby.spawn_desc_clus")
                    : Loc.T("lobby.spawn_desc_sep");
                string modeDesc = isMultiFaction
                    ? Loc.F("lobby.client_mode_mf", spawnDesc, defeatDesc)
                    : Loc.T("lobby.client_mode_archon");

                string topHint = CoopSessionManager.RoomPhase == LobbyRoomPhase.InCampaignHub
                    ? Loc.T("lobby.client_hint_campaign")
                    : (CoopSessionManager.RoomPhase == LobbyRoomPhase.InGame
                        ? Loc.T("lobby.client_hint_ingame")
                        : Loc.T("lobby.client_hint_lobby"));
                string physHint = CoopSessionManager.ExperimentalPhysicsOverride
                    ? Loc.T("lobby.client_hint_physics_on")
                    : Loc.T("lobby.client_hint_physics_off");
                string parLogicHint = CoopSessionManager.ExperimentalParallelLogic
                    ? Loc.T("lobby.client_hint_par_logic_on")
                    : Loc.T("lobby.client_hint_par_logic_off");
                SetDynamicText(_clientHintText, topHint + Loc.F("lobby.client_hint_preset", modeDesc, presetDesc) + physHint + parLogicHint);
            }

            RefreshLocalChaosPanel(isHost);
            RefreshLanTipPanel(isHost);
        }

        private static void RefreshLanTipPanel(bool isHost)
        {
            if (_lanTipPanel == null) return;
            bool isLan = CoopSessionManager.IsLanSession;
            _lanTipPanel.Visible = isLan;
            if (!isLan) return;

            SetDynamicText(_lanTipTitleLabel, Loc.T("lobby.lan_tip_title"));
            SetDynamicText(_lanTipBodyLabel, Loc.T("lobby.lan_tip_body"));
            var lanTransport = CoopSessionManager.UnwrapTransport() as LocalTcpLoopbackTransport;
            if (isHost && lanTransport != null)
            {
                int port = lanTransport.ListenPort > 0 ? lanTransport.ListenPort : LocalTcpLoopbackTransport.DefaultPort;
                var eps = LanRoomDiscovery.EnumerateHostShareableEndpoints(port);
                _lanPrimaryCopyEndpoint = eps.Count > 0 ? eps[0] : string.Empty;

                if (_lanHostAddrText != null)
                {
                    _lanHostAddrText.Visible = true;
                    string preview = eps.Count == 0
                        ? Loc.F("lobby.lan_addr_none", port)
                        : Loc.F("lobby.lan_addr_list", string.Join(" / ", eps.GetRange(0, Math.Min(2, eps.Count))));
                    SetDynamicText(_lanHostAddrText, preview, textColor: NativeUiToolkit.MintText);
                }
                if (_btnCopyLanAddr != null)
                {
                    bool hasAddr = !string.IsNullOrEmpty(_lanPrimaryCopyEndpoint);
                    _btnCopyLanAddr.Visible = hasAddr;
                    if (hasAddr)
                    {
                        bool copiedRecent = _lanCopiedHintUntilTicks > 0 && DXHelper_Environment.Ticks < _lanCopiedHintUntilTicks;
                        _btnCopyLanAddr.UpdateState(
                            copiedRecent ? Loc.T("lobby.lan_btn_copied") : Loc.T("lobby.lan_btn_copy"),
                            copiedRecent ? Color.SpringGreen : NativeUiToolkit.IvoryText,
                            hueRotation: copiedRecent ? -30f : 0f,
                            colorHue: Color.White);
                    }
                }
            }
            else
            {
                _lanPrimaryCopyEndpoint = string.Empty;
                if (_lanHostAddrText != null)
                {
                    string connected = lanTransport != null && !string.IsNullOrEmpty(lanTransport.JoinAddress)
                        ? Loc.F("lobby.lan_connected", lanTransport.JoinAddress, lanTransport.JoinPort)
                        : string.Empty;
                    _lanHostAddrText.Visible = !string.IsNullOrEmpty(connected);
                    SetDynamicText(_lanHostAddrText, connected, textColor: Color.LightSteelBlue);
                }
                if (_btnCopyLanAddr != null)
                    _btnCopyLanAddr.Visible = false;
            }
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

            SetBorder(_chaosPanelBg, enabled ? Color.Orange : NativeUiToolkit.DimBrassBorder, 1);
            SetDynamicText(_chaosTitleText,
                enabled ? Loc.T("chaos.title_active") : Loc.T("chaos.title_idle"),
                textColor: enabled ? Color.Orange : NativeUiToolkit.GoldText);

            int estRtt = lat * 2 + jit;
            SetDynamicText(_chaosLatencyText, Loc.F("chaos.lat", lat, estRtt),
                textColor: enabled ? NativeUiToolkit.IvoryText : Color.Silver);
            SetDynamicText(_chaosJitterText, Loc.F("chaos.jit", jit),
                textColor: enabled ? NativeUiToolkit.IvoryText : Color.Silver);
            SetDynamicText(_chaosLossText, Loc.F("chaos.loss", (loss * 100.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)),
                textColor: enabled ? NativeUiToolkit.IvoryText : Color.Silver);

            _btnChaosToggle.Visible = canEdit;
            _btnChaosPreset.Visible = canEdit;
            foreach (var b in _chaosAdjustButtons)
            {
                b.Visible = canEdit;
            }

            if (canEdit)
            {
                if (_chaosClientNoteBg != null) _chaosClientNoteBg.Visible = false;
                _chaosClientNoteText.Visible = false;
                if (enabled)
                {
                    _btnChaosToggle.UpdateState(Loc.T("chaos.btn_on"), NativeUiToolkit.GoldText, hueRotation: -30f, colorHue: Color.White);
                }
                else
                {
                    _btnChaosToggle.UpdateState(Loc.T("chaos.btn_off"), Color.Silver, hueRotation: 0f, colorHue: Color.FromArgb(255, 148, 152, 145));
                }

                string presetName = DetectChaosPresetName(lat, jit, loss);
                _btnChaosPreset.UpdateState(Loc.F("chaos.btn_preset", presetName), NativeUiToolkit.GoldText, hueRotation: 0f, colorHue: Color.White);
            }
            else
            {
                if (_chaosClientNoteBg != null) _chaosClientNoteBg.Visible = true;
                _chaosClientNoteText.Visible = true;
                string note = lockedByEnv
                    ? Loc.T("chaos.note_env")
                    : (enabled ? Loc.T("chaos.note_on") : Loc.T("chaos.note_off"));
                SetBorder(_chaosClientNoteBg, enabled ? Color.Orange : NativeUiToolkit.DimBrassBorder, 1);
                SetDynamicText(_chaosClientNoteText, note,
                    textColor: enabled ? Color.Orange : Color.LightSteelBlue);
            }
        }

        private static string DetectChaosPresetName(int lat, int jit, double loss)
        {
            foreach (var p in ChaosPresets)
            {
                if (p.LatencyMs == lat && p.JitterMs == jit && Math.Abs(p.LossRate - loss) < 0.0005)
                    return Loc.T(p.NameKey);
            }
            return Loc.T("chaos.preset_custom");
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
                SetBorder(_roomStatusBannerBg, Color.OrangeRed, 2);
                SetDynamicText(_roomStatusBanner,
                    Loc.F("lobby.banner_ver_mismatch", CoopSessionManager.VersionMismatchSummary),
                    textColor: Color.OrangeRed);
                return;
            }

            if (CoopSessionManager.HasUnconfirmedSyncAffectingMods)
            {
                SetBorder(_roomStatusBannerBg, Color.Orange, 2);
                SetDynamicText(_roomStatusBanner,
                    Loc.F("lobby.banner_ext_mods", CoopSessionManager.LocalExternalModsSummary),
                    textColor: Color.Orange);
                return;
            }

            if (!string.IsNullOrEmpty(CoopSessionManager.SteamLobbyError))
            {
                string hintLine = isHost
                    ? Loc.T("lobby.banner_steam_err_host")
                    : Loc.T("lobby.banner_steam_err_client");
                SetBorder(_roomStatusBannerBg, Color.OrangeRed, 2);
                SetDynamicText(_roomStatusBanner,
                    $"{CoopSessionManager.SteamLobbyError}\n{hintLine}",
                    textColor: Color.OrangeRed);
                return;
            }

            string safeModsSuffix = string.IsNullOrEmpty(CoopSessionManager.LocalClientSafeModsSummary)
                ? string.Empty
                : $"\n{CoopSessionManager.LocalClientSafeModsSummary}";
            if (CoopSessionManager.HasConfirmedSyncAffectingMods && !string.IsNullOrEmpty(CoopSessionManager.LocalExternalModsConfirmedSummary))
                safeModsSuffix += $"\n{CoopSessionManager.LocalExternalModsConfirmedSummary}";

            if (isHost)
            {
                if (CoopSessionManager.RoomPhase == LobbyRoomPhase.HostSelectingMenu)
                {
                    SetBorder(_roomStatusBannerBg, Color.Cyan, 1);
                    SetDynamicText(_roomStatusBanner,
                        string.IsNullOrEmpty(CoopSessionManager.HostActionHint)
                            ? Loc.T("lobby.banner_host_selecting")
                            : Loc.FromWire(CoopSessionManager.HostActionHint),
                        textColor: Color.Cyan);
                    return;
                }
                if (CoopSessionManager.RoomPhase == LobbyRoomPhase.HostLoadingLevel)
                {
                    SetBorder(_roomStatusBannerBg, Color.Cyan, 1);
                    SetDynamicText(_roomStatusBanner,
                        string.IsNullOrEmpty(CoopSessionManager.HostActionHint)
                            ? Loc.T("lobby.banner_host_loading")
                            : Loc.FromWire(CoopSessionManager.HostActionHint),
                        textColor: Color.Cyan);
                    return;
                }
                if (!CoopSessionManager.HasJoinedClient)
                {
                    SetBorder(_roomStatusBannerBg, Color.Orange, 1);
                    SetDynamicText(_roomStatusBanner,
                        Loc.T("lobby.banner_need_client") + safeModsSuffix,
                        textColor: Color.Orange);
                }
                else if (!CoopSessionManager.AreAllClientsReady)
                {
                    SetBorder(_roomStatusBannerBg, NativeUiToolkit.GoldBorder, 1);
                    SetDynamicText(_roomStatusBanner,
                        Loc.F("lobby.banner_wait_ready", peerCount) + safeModsSuffix,
                        textColor: NativeUiToolkit.GoldText);
                }
                else
                {
                    string presetLabel = CoopBalanceManager.DescribePreset(CoopSessionManager.BalancePreset);
                    SetBorder(_roomStatusBannerBg, Color.SpringGreen, 2);
                    SetDynamicText(_roomStatusBanner,
                        (!string.IsNullOrEmpty(CoopSessionManager.LocalClientSafeModsSummary)
                            ? Loc.F("lobby.banner_all_ready_mods", presetLabel) + safeModsSuffix
                            : Loc.F("lobby.banner_all_ready", presetLabel)),
                        textColor: NativeUiToolkit.MintText);
                }
                return;
            }

            if (CoopSessionManager.Transport.LocalPlayerId == 0)
            {
                SetBorder(_roomStatusBannerBg, NativeUiToolkit.GoldBorder, 1);
                SetDynamicText(_roomStatusBanner,
                    Loc.T("lobby.banner_handshake"),
                    textColor: NativeUiToolkit.GoldText);
                return;
            }

            if (CoopSessionManager.RoomPhase == LobbyRoomPhase.HostSelectingMenu)
            {
                SetBorder(_roomStatusBannerBg, Color.Cyan, 1);
                SetDynamicText(_roomStatusBanner,
                    string.IsNullOrEmpty(CoopSessionManager.HostActionHint)
                        ? Loc.T("lobby.banner_client_host_menu")
                        : Loc.FromWire(CoopSessionManager.HostActionHint),
                    textColor: Color.Cyan);
                return;
            }

            if (CoopSessionManager.TryGetSnapshotProgressUiState(out var snapUi) && snapUi.Active)
            {
                SetBorder(_roomStatusBannerBg, Color.DeepSkyBlue, 1);
                SetDynamicText(_roomStatusBanner,
                    $"{snapUi.Title} — {snapUi.Detail}",
                    textColor: Color.Cyan);
                return;
            }

            if (CoopSessionManager.RoomPhase == LobbyRoomPhase.HostLoadingLevel)
            {
                SetBorder(_roomStatusBannerBg, Color.Cyan, 1);
                SetDynamicText(_roomStatusBanner,
                    Loc.T("lobby.banner_client_host_loading"),
                    textColor: Color.Cyan);
                return;
            }

            bool meReady = CoopSessionManager.LocalPeer != null && CoopSessionManager.LocalPeer.IsReady;
            SetBorder(_roomStatusBannerBg, meReady ? Color.SpringGreen : Color.Orange, meReady ? 2 : 1);
            SetDynamicText(_roomStatusBanner,
                (meReady ? Loc.T("lobby.banner_client_ready") : Loc.T("lobby.banner_client_not_ready")) + safeModsSuffix,
                textColor: meReady ? NativeUiToolkit.MintText : Color.Orange);
        }

        private static void RefreshHeaderAndConnections(bool inSession)
        {
            string persona = Loc.T("lobby.local_player");
            string steamTag = Loc.T("lobby.steam_offline");
            try
            {
                persona = SteamFriends.GetPersonaName() ?? Environment.UserName ?? "Player";
                var sid = SteamUser.GetSteamID();
                if (sid.IsValid()) steamTag = $"SteamID: {sid.m_SteamID}";
            }
            catch { }

            if (!inSession)
            {
                SetDynamicText(_identityLabel, Loc.F("lobby.identity_idle", persona, steamTag),
                    textColor: Color.Khaki);
                if (_connLine1 != null) _connLine1.Visible = false;
                if (_connLine2 != null) _connLine2.Visible = false;
                return;
            }

            byte mySlot = CoopSessionManager.GetFactionSlotForTransportId(CoopSessionManager.Transport.LocalPlayerId);
            string role = CoopSessionManager.Transport.IsHost ? Loc.F("lobby.role_host", mySlot) : Loc.F("lobby.role_client", mySlot);
            var snapshots = CoopSessionManager.GetRoomPeerConnectionSnapshots();
            int delayTicks = CoopSessionManager.InputDelayTicks;
            int delayMs = (int)Math.Round(delayTicks * Determinism.LockstepClock.MsPerLogicTick);

            if (snapshots.Count == 0)
            {
                string modeLabel = CoopSessionManager.IsLanSession
                    ? Loc.T("lobby.mode_lan")
                    : (CoopSessionManager.IsLocalLoopbackSession ? Loc.T("lobby.mode_loopback") : Loc.T("lobby.mode_steam"));
                SetDynamicText(_identityLabel,
                    Loc.F("lobby.identity_waiting", persona, role, modeLabel),
                    textColor: Color.SpringGreen);
                if (_connLine1 != null)
                {
                    _connLine1.Visible = true;
                    SetDynamicText(_connLine1, Loc.T("lobby.conn_waiting"),
                        textColor: Color.Silver);
                }
                if (_connLine2 != null) _connLine2.Visible = false;
                return;
            }

            string roomSyncNote = snapshots.Count >= 2 ? Loc.F("lobby.sync_note_3p", delayTicks, delayMs) : Loc.F("lobby.sync_note_2p", delayTicks, delayMs);
            SetDynamicText(_identityLabel,
                Loc.F("lobby.identity_connected", persona, role, roomSyncNote),
                textColor: Color.SpringGreen);

            if (_connLine1 != null)
            {
                _connLine1.Visible = true;
                FormatConnectionLine(_connLine1, snapshots[0], snapshots.Count);
            }
            if (_connLine2 != null)
            {
                if (snapshots.Count >= 2)
                {
                    _connLine2.Visible = true;
                    FormatConnectionLine(_connLine2, snapshots[1], snapshots.Count);
                }
                else
                {
                    _connLine2.Visible = false;
                }
            }
        }

        private static void FormatConnectionLine(DXTextObject target, CoopSessionManager.RoomPeerLinkSnapshot snap, int clientCount)
        {
            string pathText = TranslatePathSummary(snap.PathSummary);
            string delayText = snap.EstimatedActualDelayMs >= 0.0
                ? Loc.F("lobby.delay_est", snap.EstimatedActualDelayMs.ToString("F0", System.Globalization.CultureInfo.InvariantCulture), snap.RawRttMs.ToString("F0", System.Globalization.CultureInfo.InvariantCulture))
                : Loc.T("lobby.delay_probing");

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
                bool splitPath = !string.IsNullOrEmpty(snap.BulkPathSummary)
                    && !string.Equals(snap.BulkPathSummary, snap.PathSummary, StringComparison.Ordinal);
                bulkTag = splitPath
                    ? Loc.F("lobby.bulk_split", TranslatePathSummary(snap.BulkPathSummary), speedStr)
                    : Loc.F("lobby.bulk_speed", speedStr);
            }

            string text = Loc.F("lobby.conn_line", snap.PlayerId, snap.PlayerName, pathText, delayText, bulkTag);
            SetDynamicText(target, text, textColor: color);
        }

        private static string TranslatePathSummary(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return Loc.T("net.path_probing");
            if (raw.StartsWith("Direct ", StringComparison.Ordinal))
                return Loc.F("net.path_udp_direct", raw.Substring("Direct ".Length));
            if (raw == "Steam Relay") return Loc.T("net.path_steam_relay");
            if (raw == "Steam Direct") return Loc.T("net.path_steam_direct");
            if (raw == "Steam Connecting") return Loc.T("net.path_steam_connecting");
            if (raw == "Steam Idle") return Loc.T("net.path_steam_idle");
            if (raw == "Steam SDR Relay") return Loc.T("net.path_steam_sdr_relay");
            if (raw == "Steam SDR Direct") return Loc.T("net.path_steam_sdr_direct");
            if (raw == "Steam SDR Connecting") return Loc.T("net.path_steam_sdr_connecting");
            if (raw == "Steam SDR Idle") return Loc.T("net.path_steam_sdr_idle");
            if (raw.StartsWith("Local Loopback", StringComparison.Ordinal))
                return raw.Replace("Local Loopback", Loc.T("net.path_loopback"));
            if (raw.StartsWith("LAN TCP", StringComparison.Ordinal))
                return raw.Replace("LAN TCP", Loc.T("net.path_lan_tcp"));
            return raw;
        }

        private static void OpenHostSingleplayerMenu(
            string hostHint,
            Func<bool> openMenuAction,
            bool rollSeed,
            HostLaunchKind launchKind)
        {
            if (CoopSessionManager.HasUnconfirmedSyncAffectingMods && CoopSessionManager.CanHostAttemptStart)
            {
                GameBridge.ShowYesNoMessageBox(
                    Loc.T("sess.ext_mod_dlg_title"),
                    CoopSessionManager.LocalExternalModsWarningDetail,
                    onYes: () =>
                    {
                        CoopSessionManager.ConfirmLocalExternalSyncModsForSession();
                        RefreshUI();
                        OpenHostSingleplayerMenu(hostHint, openMenuAction, rollSeed, launchKind);
                    });
                return;
            }
            if (!CoopSessionManager.CanHostStartGame) return;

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
            _reopenCooldownUntilTicks = DXHelper_Environment.Ticks + 150.0;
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
                _entryStatusMessage = Loc.F("lobby.err_join_local", ex.Message);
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
            GameBridge.ShowInputBox(
                Loc.T("lobby.dlg_create_lan_title"),
                Loc.T("lobby.dlg_create_lan_prompt"),
                defaultPort.ToString(),
                text =>
                {
                    if (!int.TryParse((text ?? string.Empty).Trim(), out int port) || port <= 0 || port > 65535)
                    {
                        _entryStatusMessage = Loc.T("lobby.err_bad_port");
                        RefreshUI();
                        return;
                    }

                    try
                    {
                        CoopSessionManager.StartHostSession(useLoopback: true, lanPort: port);
                        LanEndpointStore.SaveLastHostPort(port);
                        RefreshUI();
                    }
                    catch (Exception ex)
                    {
                        _entryStatusMessage = Loc.F("lobby.err_create_lan", ex.Message);
                        CoopSessionManager.StopSession();
                        RefreshUI();
                    }
                },
                maxLength: 5);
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
                Loc.T("lobby.dlg_join_lan_title"),
                Loc.T("lobby.dlg_join_lan_prompt"),
                defaultTarget,
                text =>
                {
                    string target = (text ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(target))
                    {
                        _entryStatusMessage = Loc.T("lobby.err_empty_addr");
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
                        _entryStatusMessage = Loc.F("lobby.err_join_lan", ex.Message);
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
                _entryStatusMessage = Loc.T("lobby.err_no_last_addr");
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
                _entryStatusMessage = Loc.F("lobby.err_join_last", ex.Message);
                CoopSessionManager.StopSession();
                RefreshUI();
            }
        }

        private static void InviteSteamClicked()
        {
            if (CoopSessionManager.UnwrapTransport() is SteamP2PTransport steamTrans)
            {
                if (steamTrans.CanInviteFriends)
                {
                    steamTrans.OpenSteamInviteOverlay();
                }
                else if (!string.IsNullOrEmpty(steamTrans.LobbyError))
                {
                    GameBridge.ShowAlertMessageBox(
                        Loc.T("lobby.dlg_steam_err_title"),
                        steamTrans.LobbyErrorDetail ?? steamTrans.LobbyError);
                }
            }
        }

        private static void ClientReadyClicked()
        {
            var localPeer = CoopSessionManager.LocalPeer;
            bool curReady = localPeer != null && localPeer.IsReady;
            if (!curReady && !CoopSessionManager.HasVersionMismatch && CoopSessionManager.HasUnconfirmedSyncAffectingMods)
            {
                GameBridge.ShowYesNoMessageBox(
                    Loc.T("sess.ext_mod_dlg_title"),
                    CoopSessionManager.LocalExternalModsWarningDetail,
                    onYes: () =>
                    {
                        CoopSessionManager.ConfirmLocalExternalSyncModsForSession();
                        CoopSessionManager.SetLocalReady(true);
                        RefreshUI();
                    });
                return;
            }
            CoopSessionManager.SetLocalReady(!curReady);
            RefreshUI();
        }

        private static void LeaveOrDisbandClicked()
        {
            _reopenAfterSingleplayerMenu = false;
            _entryStatusMessage = string.Empty;
            CoopSessionManager.StopSession();
            TriggerRoomDiscovery();
            RefreshUI();
        }

        private static void ChangeDiscoveryPage(int delta)
        {
            int count = _lastDiscovery?.Rooms?.Count ?? 0;
            int totalPages = Math.Max(1, (count + DiscoveredRowsPerPage - 1) / DiscoveredRowsPerPage);
            _discoveryPage = Math.Max(0, Math.Min(totalPages - 1, _discoveryPage + delta));
            RefreshUI();
        }

        private static void JoinDiscoveredRoomAtRow(int rowIdx)
        {
            var rooms = _lastDiscovery?.Rooms;
            if (rooms == null) return;
            int idx = _discoveryPage * DiscoveredRowsPerPage + rowIdx;
            if (idx < 0 || idx >= rooms.Count) return;

            var room = rooms[idx];
            if (room == null || !room.IsJoinable) return;

            _entryStatusMessage = string.Empty;
            try
            {
                CoopSessionManager.JoinSession(
                    useLoopback: true,
                    targetAddressOrSteamId: room.ConnectTarget,
                    lanMode: room.IsLanMode);
                if (room.Source == DiscoveredRoomSource.SavedEndpoint)
                    LanEndpointStore.SaveLastJoin(room.ConnectTarget);
                RefreshUI();
            }
            catch (Exception ex)
            {
                _entryStatusMessage = Loc.F("lobby.err_join_room", room.ConnectTarget, ex.Message);
                CoopSessionManager.StopSession();
                RefreshUI();
            }
        }

        private static void PasteJoinLanClicked()
        {
            _entryStatusMessage = string.Empty;
            if (!TryGetClipboardText(out string clipText)
                || !LanEndpointStore.TryParseEndpoint(clipText, out _, out _, out string normalized))
            {
                _entryStatusMessage = Loc.T("lobby.err_clipboard_invalid");
                RefreshUI();
                return;
            }

            try
            {
                CoopSessionManager.JoinSession(
                    useLoopback: true,
                    targetAddressOrSteamId: normalized,
                    lanMode: true);
                LanEndpointStore.SaveLastJoin(normalized);
                RefreshUI();
            }
            catch (Exception ex)
            {
                _entryStatusMessage = Loc.F("lobby.err_join_clipboard", normalized, ex.Message);
                CoopSessionManager.StopSession();
                RefreshUI();
            }
        }

        private static void ManageLanHistoryClicked()
        {
            _entryStatusMessage = string.Empty;
            LanEndpointStore.EnsureLoaded();
            var saved = LanEndpointStore.SavedJoinAddresses;
            if (saved.Count == 0)
            {
                _entryStatusMessage = Loc.T("lobby.err_no_history");
                RefreshUI();
                return;
            }

            var options = new string[saved.Count + 1];
            for (int i = 0; i < saved.Count; i++)
                options[i] = Loc.F("lobby.history_item", i + 1, saved[i]);
            options[saved.Count] = Loc.T("lobby.history_clear");

            GameBridge.ShowListSelectorMessageBox(
                Loc.T("lobby.dlg_history_title"),
                Loc.T("lobby.dlg_history_prompt"),
                options,
                idx =>
                {
                    if (idx == saved.Count)
                    {
                        LanEndpointStore.ClearSavedJoins();
                        _lastDiscovery?.Rooms?.RemoveAll(r => r.Source == DiscoveredRoomSource.SavedEndpoint);
                        _entryStatusMessage = Loc.T("lobby.history_cleared");
                        RefreshUI();
                        return;
                    }
                    if (idx < 0 || idx >= saved.Count) return;
                    string target = saved[idx];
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
                        _entryStatusMessage = Loc.F("lobby.err_join_history", target, ex.Message);
                        CoopSessionManager.StopSession();
                        RefreshUI();
                    }
                });
        }

        private static void CopyHostLanAddressClicked()
        {
            if (string.IsNullOrEmpty(_lanPrimaryCopyEndpoint)) return;
            if (TrySetClipboardText(_lanPrimaryCopyEndpoint))
            {
                _lanCopiedHintUntilTicks = DXHelper_Environment.Ticks + 2000.0;
                RefreshUI();
            }
        }

        private static bool TryGetClipboardText(out string text)
        {
            text = string.Empty;
            try
            {
                if (System.Threading.Thread.CurrentThread.GetApartmentState() == System.Threading.ApartmentState.STA)
                {
                    if (System.Windows.Forms.Clipboard.ContainsText())
                        text = System.Windows.Forms.Clipboard.GetText() ?? string.Empty;
                    return !string.IsNullOrWhiteSpace(text);
                }
                string captured = string.Empty;
                var t = new System.Threading.Thread(() =>
                {
                    try
                    {
                        if (System.Windows.Forms.Clipboard.ContainsText())
                            captured = System.Windows.Forms.Clipboard.GetText() ?? string.Empty;
                    }
                    catch { }
                });
                t.SetApartmentState(System.Threading.ApartmentState.STA);
                t.Start();
                t.Join(400);
                text = captured;
                return !string.IsNullOrWhiteSpace(text);
            }
            catch
            {
                return false;
            }
        }

        private static bool TrySetClipboardText(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            try
            {
                if (System.Threading.Thread.CurrentThread.GetApartmentState() == System.Threading.ApartmentState.STA)
                {
                    System.Windows.Forms.Clipboard.SetText(text);
                    return true;
                }
                bool ok = false;
                var t = new System.Threading.Thread(() =>
                {
                    try { System.Windows.Forms.Clipboard.SetText(text); ok = true; } catch { }
                });
                t.SetApartmentState(System.Threading.ApartmentState.STA);
                t.Start();
                t.Join(400);
                return ok;
            }
            catch
            {
                return false;
            }
        }

        private static string TruncateForRow(string text, int maxChars)
        {
            if (string.IsNullOrEmpty(text)) return "Host";
            return text.Length <= maxChars ? text : text.Substring(0, Math.Max(1, maxChars - 1)) + "…";
        }

        internal static DiscoveryPassResult GetLastDiscoverySnapshot() => _lastDiscovery;

        private static void TriggerRoomDiscovery()
        {
            if (_probeInFlight) return;
            _probeInFlight = true;
            _hasRunDiscoveryOnce = true;
            _needsRefresh = true;

            Task.Run(() =>
            {
                try
                {
                    _lastDiscovery = LanRoomDiscovery.DiscoverRooms();
                    _discoveryPage = 0;
                }
                catch
                {
                    _lastDiscovery = new DiscoveryPassResult();
                }
                finally
                {
                    _probeInFlight = false;
                    _needsRefresh = true;
                }
            });
        }

        internal static void NotifyHostEnteredCampaignHub()
        {
            _reopenAfterSingleplayerMenu = false;
            _noModalSinceTicks = -1.0;
            ForceHideWithoutStopping();
        }

        private static string DescribePhase(LobbyRoomPhase phase)
        {
            switch (phase)
            {
                case LobbyRoomPhase.InLobby: return Loc.T("lobby.phase_in_lobby");
                case LobbyRoomPhase.HostSelectingMenu: return Loc.T("lobby.phase_selecting");
                case LobbyRoomPhase.HostLoadingLevel: return Loc.T("lobby.phase_loading");
                case LobbyRoomPhase.InGame: return Loc.T("lobby.phase_ingame");
                case LobbyRoomPhase.InCampaignHub: return Loc.T("lobby.phase_campaign_hub");
                default: return Loc.T("lobby.phase_ready");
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
            if (OneSixTwoZeroZeroManager.IsEnvironmentActive)
            {
                return preset == CoopBalancePreset.Vanilla ? 1 : 0;
            }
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
            if (OneSixTwoZeroZeroManager.IsEnvironmentActive)
            {
                return index == 1 ? CoopBalancePreset.Vanilla : CoopBalancePreset.Balanced;
            }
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
            if (_cmbGameMode == null || _cmbGameMode.Scene == null) return;
            _comboThemeApplied = true;
            float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
            StyleLobbyComboBox(_cmbGameMode, u);
            StyleLobbyComboBox(_cmbBalancePreset, u);
            StyleLobbyComboBox(_cmbSpawnMode, u);
            StyleLobbyComboBox(_cmbDefeatRule, u);
        }

        private static void StyleLobbyComboBox(DXTextComboBox cb, float u)
        {
            if (cb == null) return;
            try
            {
                var tr = new DXTextRenderer
                {
                    Font = new Font(NativeUiToolkit.ResolveUiFontFamily(), Math.Max(8f, 9f * u), FontStyle.Bold),
                    ColorText = Color.WhiteSmoke,
                    TextAlign = ContentAlignment.MiddleLeft,
                    ColorBackground = Color.Transparent,
                    MakeTransparent = true,
                    SizeBottomShadow = SizeF.Empty
                };
                cb.ShaderEffect = null;
                cb.ButtonTextRenderer = tr;
                cb.ItemTextRenderer = tr;
                cb.Image = DXImage.FromColor(NativeUiToolkit.CrystalDarkBg);
                cb.Border = new DXShaderEffect_Border(NativeUiToolkit.GoldBorder, 1, DXShaderEffect_Border.TBorderUnit.InPixels, DXShaderEffect_Border.TBorderType.Inside);
                if (cb.ListView != null)
                {
                    cb.ListView.ShaderEffect = null;
                    cb.ListView.Image = DXImage.FromColor(Color.FromArgb(245, 10, 24, 18));
                    cb.ListView.Border = new DXShaderEffect_Border(NativeUiToolkit.GoldBorder, 1, DXShaderEffect_Border.TBorderUnit.InPixels, DXShaderEffect_Border.TBorderType.Inside);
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

        private static DXButton CreateNativeButton(string text, float x, float y, int hueRotation, Action onClick, bool smallFont = false)
        {
            var btn = GameBridge.CreateZXButtonSteam(text, DXKeys.None, hueRotation, smallFont);
            if (btn == null)
            {
                btn = new DXButton();
            }
            btn.X = x;
            btn.Y = y;
            btn.Activated += _ =>
            {
                try
                {
                    onClick?.Invoke();
                }
                catch (Exception ex)
                {
                    ModLogger.Error($"[CoopLobbyWindow] Button '{text}' action failed", ex);
                }
            };
            return btn;
        }

        private static void SetBorder(DXObject obj, Color borderColor, int widthPx)
        {
            if (obj == null) return;
            obj.ShaderEffect = new DXShaderEffect_Border(
                borderColor,
                widthPx,
                DXShaderEffect_Border.TBorderUnit.InPixels,
                DXShaderEffect_Border.TBorderType.Inside);
        }

        private static void ResetTextSurface(DXTextObject obj)
        {
            NativeUiToolkit.ResetTextSurface(obj);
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
            obj.TextRenderer.Font = new Font(NativeUiToolkit.ResolveUiFontFamily(), Math.Max(7f, fontSize), style);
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
