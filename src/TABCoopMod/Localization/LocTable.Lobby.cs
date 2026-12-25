namespace TABCoopMod.Localization
{
    public static partial class Loc
    {
        private static void RegisterLobbyEntries()
        {
            // Main Menu
            Add("menu.coop_button", "多人合作模式", "CO-OP MULTIPLAYER");
            Add("menu.compat_error_button", "多人合作模式 (环境不兼容)", "CO-OP (COMPAT ERROR)");

            // Lobby Window Frame & Header
            Add("lobby.window_title", "多人合作等候大厅 {0}", "Co-op Waiting Room {0}");
            Add("lobby.close_btn", "关闭窗口", "Close");
            Add("lobby.lang_auto_zh", "语言: 自动(中)", "Lang: Auto (EN)");
            Add("lobby.lang_auto_en", "语言: 自动(英)", "Lang: Auto (EN)");
            Add("lobby.lang_zh", "语言: 中文", "语言: 中文");
            Add("lobby.lang_en", "Lang: EN", "Lang: EN");
            Add("lobby.local_player", "本地玩家", "Local Player");
            Add("lobby.steam_offline", "未连接 Steam", "Steam Offline");
            Add("lobby.identity_idle", "当前玩家: {0} ({1})   |   状态: 未加入房间", "Player: {0} ({1})   |   Status: Not in a room");
            Add("lobby.role_host", "房主 P{0}", "Host P{0}");
            Add("lobby.role_client", "客机 P{0}", "Client P{0}");
            Add("lobby.mode_lan", "局域网 TCP", "LAN TCP");
            Add("lobby.mode_loopback", "本地回环", "Local Loopback");
            Add("lobby.mode_steam", "Steam P2P", "Steam P2P");
            Add("lobby.identity_waiting", "当前玩家: {0}  |  角色: {1}  |  模式: {2}", "Player: {0}  |  Role: {1}  |  Mode: {2}");
            Add("lobby.conn_waiting", "链路状态: 等待客机加入后探测直连/中继方式与推算实际延迟...", "Link: Waiting for peer(s) to probe direct/relay path and effective delay...");
            Add("lobby.sync_note_3p", "{0}t ({1}ms, 3人协同)", "{0}t ({1}ms, 3P)");
            Add("lobby.sync_note_2p", "{0}t ({1}ms)", "{0}t ({1}ms)");
            Add("lobby.identity_connected", "当前玩家: {0}  |  角色: {1}  |  全房同步缓冲: {2}", "Player: {0}  |  Role: {1}  |  Room Input Buffer: {2}");
            Add("lobby.delay_est", "推算实际延迟: ~{0}ms (链路RTT {1}ms)", "Est. Delay: ~{0}ms (RTT {1}ms)");
            Add("lobby.delay_probing", "推算实际延迟: 探测中...", "Est. Delay: Probing...");
            Add("lobby.bulk_split", "  |  存档通道: {0} ({1})", "  |  Snapshot: {0} ({1})");
            Add("lobby.bulk_speed", "  |  存档测速: {0}", "  |  Snapshot: {0}");
            Add("lobby.conn_line", "  P{0} ({1}) ↔ 房主: {2}  |  {3}{4}", "  P{0} ({1}) <-> Host: {2}  |  {3}{4}");

            // Network Path Summaries
            Add("net.path_probing", "探测中", "Probing");
            Add("net.path_udp_direct", "UDP直连 ({0})", "UDP Direct ({0})");
            Add("net.path_steam_relay", "Steam 中继 (Relay)", "Steam Relay");
            Add("net.path_steam_direct", "Steam 直连 (P2P)", "Steam Direct (P2P)");
            Add("net.path_steam_connecting", "Steam 连接中...", "Steam Connecting...");
            Add("net.path_steam_idle", "Steam 待握手", "Steam Idle");
            Add("net.path_steam_sdr_relay", "Steam SDR 中继", "Steam SDR Relay");
            Add("net.path_steam_sdr_direct", "Steam SDR 直连", "Steam SDR Direct");
            Add("net.path_steam_sdr_connecting", "Steam SDR 连接中...", "Steam SDR Connecting...");
            Add("net.path_steam_sdr_idle", "Steam SDR 待握手", "Steam SDR Idle");
            Add("net.path_loopback", "本地回环", "Local Loopback");
            Add("net.path_lan_tcp", "局域网 TCP", "LAN TCP");

            // Lobby Entry View (Create / Join)
            Add("lobby.entry_left_title", "创建合作房间（房主）", "Create Co-op Room (Host)");
            Add("lobby.btn_create_steam", "创建 Steam 房间", "Create Steam Room");
            Add("lobby.err_create_steam", "创建 Steam 房间失败: {0}", "Failed to create Steam room: {0}");
            Add("lobby.alert_create_steam_title", "无法创建 Steam 房间", "Unable to Create Steam Room");
            Add("lobby.btn_create_loopback", "创建本地测试房间", "Local Test Room");
            Add("lobby.err_port_busy", "端口 27099 启动失败（可能已有房主在运行）: {0}", "Port 27099 bind failed (host already running?): {0}");
            Add("lobby.btn_create_lan", "创建局域网房间", "Create LAN Room");
            Add("lobby.btn_join_lan", "手动填写地址加入", "Join by Address");
            Add("lobby.btn_join_last", "加入上次", "Join Last");
            Add("lobby.btn_paste_join", "粘贴加入", "Paste Join");
            Add("lobby.btn_history", "历史({0})", "Saved({0})");
            Add("lobby.last_addr_some", "上次地址: {0}", "Last addr: {0}");
            Add("lobby.last_addr_none", "上次地址: 无", "Last addr: None");
            Add("lobby.entry_right_title", "发现的房间（客机）", "Discovered Rooms (Client)");
            Add("lobby.btn_refresh_probe", "刷新搜索", "Refresh");
            Add("lobby.btn_refresh_probing", "搜索中...", "Scanning...");
            Add("lobby.summary_probing", "正在搜索...", "Scanning...");
            Add("lobby.summary_found", "发现 {0} 个房间{1}", "Found {0} room(s){1}");
            Add("lobby.summary_found_saved", " · 含 {0} 个历史探测", " ({0} saved)");
            Add("lobby.summary_none", "未发现房间{0}", "No rooms found{0}");
            Add("lobby.summary_none_saved", "（已查 {0} 个历史地址）", " (checked {0} saved)");
            Add("lobby.summary_click_refresh", "点击下方刷新搜索", "Click Refresh below to scan");
            Add("lobby.empty_probing", "正在搜索本机、局域网房间及已保存的 frp 地址...\n请稍候（约 0.5 ~ 1 秒）。", "Scanning localhost, LAN, and saved frp endpoints...\nPlease wait (~0.5 - 1s).");
            Add("lobby.empty_hint", "暂未发现可用房间\n• 本机/局域网：房主开启房间后，点击下方 [刷新搜索]\n• frp/公网地址：点击左侧 [手动填写地址加入] 连过一次后，\n  之后打开本窗口或点 [刷新搜索] 时会自动探测该地址", "No joinable rooms found.\n• Local/LAN: Start a room on Host, then click [Refresh].\n• frp/Public: Join once via [Join by Address]; future scans will\n  automatically probe that saved address.");
            Add("lobby.join_tip", "Steam 好友：接受邀请自动入房。\n局域网/frp：打开界面或点 [刷新搜索] 时探测；\nfrp 地址首次手动加入一次后，之后自动探测在线状态。", "Steam Friends: Accept an invite to join automatically.\nLAN/frp: Scanned on open or [Refresh]; after joining a frp\naddress once, its online status is probed automatically.");
            Add("lobby.room_title", "{0} {1} · {2}/{3}人 · {4}", "{0} {1} · {2}/{3}P · {4}");
            Add("lobby.room_mode_mf", "独立基地", "Multi-Base");
            Add("lobby.room_mode_archon", "执政官", "Archon");
            Add("lobby.room_ver_mismatch_detail", "{0}  |  ⚠ 版本不符 ({1})", "{0}  |  ! Version mismatch ({1})");
            Add("lobby.btn_join_ver_mismatch", "版本不符", "Mismatch");
            Add("lobby.btn_join_full", "已满", "Full");
            Add("lobby.btn_join", "加入", "Join");

            // Room Discovery Source Labels
            Add("disc.src_local", "[本机]", "[Local]");
            Add("disc.src_lan", "[局域网]", "[LAN]");
            Add("disc.src_saved", "[已保存]", "[Saved]");
            Add("disc.src_remote", "[frp/远程]", "[Remote]");
            Add("disc.src_room", "[房间]", "[Room]");

            // Room Phases
            Add("lobby.phase_in_lobby", "等候大厅中", "In Lobby");
            Add("lobby.phase_selecting", "房主正在选图", "Host Selecting Map");
            Add("lobby.phase_loading", "正在加载同步关卡", "Loading Synced Level");
            Add("lobby.phase_ingame", "游戏中（支持重连/中途加入）", "In Game (Rejoinable)");
            Add("lobby.phase_campaign_hub", "战役大地图 / 科技配置中", "Campaign Map / Tech");
            Add("lobby.phase_ready", "就绪", "Ready");

            // Lobby Room View (Roster & Settings)
            Add("lobby.roster_mode_mf", "独立基地合作 (M4)", "Multi-Faction Co-op (M4)");
            Add("lobby.roster_mode_archon", "执政官共控模式", "Archon Shared Control");
            Add("lobby.roster_header", "房间成员 ({0} / 3) — {1}", "Room Roster ({0} / 3) — {1}");
            Add("lobby.slot_me_suffix", " (我)", " (You)");
            Add("lobby.badge_host", "房主", "Host");
            Add("lobby.badge_ready", "已准备", "Ready");
            Add("lobby.badge_not_ready", "未准备", "Not Ready");
            Add("lobby.badge_empty", "空位", "Empty");
            Add("lobby.btn_swap", "互换", "Swap");
            Add("lobby.btn_move_here", "移至此", "Move");
            Add("lobby.slot_empty_name", "P{0} · 空位（等待玩家加入）", "P{0} · Open Slot (Waiting)");

            Add("lobby.right_header", "房间操作", "Room Actions");
            Add("lobby.btn_invite_steam", "邀请 Steam 好友", "Invite Friends");
            Add("lobby.btn_invite_steam_direct", "直邀 Steam 好友", "Direct Invite");
            Add("lobby.btn_creating_lobby", "正在创建大厅...", "Creating...");
            Add("lobby.btn_lobby_failed", "大厅创建失败", "Lobby Failed");
            Add("lobby.btn_load_save", "从存档加载...", "Load Save...");
            Add("lobby.btn_new_survival", "新建生存游戏...", "New Survival...");
            Add("lobby.btn_new_campaign", "新建战役...", "New Campaign...");
            Add("lobby.btn_custom_map", "自定义地图", "Custom Map");
            Add("lobby.btn_disband_room", "解散房间", "Disband Room");
            Add("lobby.btn_leave_room", "退出房间", "Leave Room");

            Add("lobby.lbl_game_mode", "新局模式", "Co-op Mode");
            Add("lobby.opt_mode_archon", "执政官共控", "Archon (Shared Base)");
            Add("lobby.opt_mode_mf", "独立基地 (M4)", "Multi-Faction (M4)");
            Add("lobby.lbl_balance_preset", "新局预设", "Balance Preset");
            Add("lobby.opt_preset_balanced", "联机均衡", "Balanced");
            Add("lobby.opt_preset_balanced_plus", "联机均衡+", "Balanced+");
            Add("lobby.opt_preset_vanilla", "原版纯净", "Vanilla");
            Add("lobby.lbl_spawn_mode", "出生布局", "Spawn Layout");
            Add("lobby.opt_spawn_sep", "分离分城 (对称)", "Separated (Symmetric)");
            Add("lobby.opt_spawn_clus", "聚集联城 (并网)", "Clustered (Shared Grid)");
            Add("lobby.lbl_defeat_rule", "败北规则", "Defeat Rule");
            Add("lobby.opt_defeat_all", "流亡交接 (全灭败)", "Exile Handover (All Lost)");
            Add("lobby.opt_defeat_any", "一损俱损 (单灭败)", "Any Base Lost");

            Add("lobby.lbl_exp_physics", "实验 · 物理层覆写", "Exp. · Physics Override");
            Add("lobby.exp_physics_desc", "定点碰撞引擎，大幅降低尸潮不同步", "Fixed-point collision to cut swarm desync");
            Add("lobby.exp_physics_desc_env", "由 TABCOOP_DET_PHYSICS 锁定", "Locked by TABCOOP_DET_PHYSICS");
            Add("lobby.lbl_exp_par_logic", "实验 · 逻辑层并行", "Exp. · Parallel Logic");
            Add("lobby.exp_par_logic_desc", "非交火僵尸多核并行更新（无损）", "Multi-core non-combat zombie update (lossless)");
            Add("lobby.exp_par_logic_desc_env", "由 TABCOOP_EXP_PAR_LOGIC 锁定", "Locked by TABCOOP_EXP_PAR_LOGIC");
            Add("lobby.exp_btn_on", "已开启", "ON");
            Add("lobby.exp_btn_off", "已关闭", "OFF");
            Add("lobby.client_hint_physics_on", "\n  实验 · 物理层覆写: 已开启（定点碰撞）", "\n  Exp. Physics Override: ON (Fixed-Point)");
            Add("lobby.client_hint_physics_off", "\n  实验 · 物理层覆写: 关闭（原版物理）", "\n  Exp. Physics Override: OFF (Vanilla)");
            Add("lobby.client_hint_par_logic_on", "\n  实验 · 逻辑层并行: 已开启（多核分流）", "\n  Exp. Parallel Logic: ON (Multi-Core)");
            Add("lobby.client_hint_par_logic_off", "\n  实验 · 逻辑层并行: 关闭（单核保序）", "\n  Exp. Parallel Logic: OFF (Sequential)");

            Add("lobby.client_btn_connecting", "正在连接房主...", "Connecting...");
            Add("lobby.client_btn_unready", "取消准备", "Cancel Ready");
            Add("lobby.client_btn_disable_mods", "请先禁用外部模组", "Disable Sub-Mods");
            Add("lobby.client_btn_ver_mismatch", "版本/环境不一致", "Version Mismatch");
            Add("lobby.client_btn_ready", "进入准备状态", "Ready Up");

            Add("lobby.defeat_desc_any", "一损俱损 (任意基地沦陷即败)", "Any Base Lost (Shared Defeat)");
            Add("lobby.defeat_desc_all", "流亡交接 (全员基地沦陷才败)", "Exile Handover (All Bases Lost)");
            Add("lobby.spawn_desc_clus", "聚集联城 (18~24格并网)", "Clustered (18-24 cells, linked)");
            Add("lobby.spawn_desc_sep", "分离分城 (85~105格对称)", "Separated (85-105 cells, sym.)");
            Add("lobby.client_mode_mf", "\n  合作模式: 独立基地 (M4)\n  出生布局: {0}\n  败北规则: {1}", "\n  Mode: Multi-Faction (M4)\n  Spawn: {0}\n  Defeat: {1}");
            Add("lobby.client_mode_archon", "\n  合作模式: 执政官共控", "\n  Mode: Archon Shared Control");
            Add("lobby.client_hint_campaign", "  房主正在战役大地图 / 科技配置中，\n  进入时将自动同步观战并随房主开战。", "  Host is in the Campaign World Map / Tech Tree.\n  You will spectate in sync until a mission launches.");
            Add("lobby.client_hint_ingame", "  房主当前正在对局中，\n  等待房主返回大厅或同步重连。", "  Host is currently in a match.\n  Waiting for Host to return or start rejoin sync.");
            Add("lobby.client_hint_lobby", "  点击上方按钮切换准备状态。\n  全员准备后房主即可选图或读档，\n  加载完毕后将自动同步并开始。", "  Click Ready above to signal the Host.\n  Once everyone is ready, Host can pick a map or save\n  and all peers will sync and start automatically.");
            Add("lobby.client_hint_preset", "{0}\n  新生存预设: {1}", "{0}\n  Survival Preset: {1}");

            // Room Status Banners
            Add("lobby.banner_ext_mods", "{0}\n双方一致后点准备/开局确认放行，或于【模组】禁用。", "{0}\nMatched peers: click Ready/Start to confirm, or disable in [Mods].");
            Add("lobby.client_btn_confirm_mods", "确认风险并准备", "Confirm & Ready");
            Add("lobby.banner_ver_mismatch", "{0}\n请双方统一 Mod 版本与运行环境（禁用影响同步的子模组）后重连房间", "{0}\nAll players must match TABCoopMod version & runtime (and disable incompatible sub-mods).");
            Add("lobby.banner_steam_err_host", "请点击右侧 [大厅创建失败] 查看排查建议，或解散房间重试", "Click [Lobby Failed] on the right for troubleshooting steps, or disband and retry.");
            Add("lobby.banner_steam_err_client", "请确认 Steam 在线状态与网络连接正常，或退出后重新接受邀请", "Verify Steam is online and connected, or leave and accept the invite again.");
            Add("lobby.banner_host_selecting", "房主正在单人菜单配置中...", "Host is in singleplayer menu...");
            Add("lobby.banner_host_loading", "正在加载同步关卡...", "Loading synced level...");
            Add("lobby.banner_need_client", "等待至少 1 名客机加入房间后，方可开启或读取游戏", "Waiting for at least 1 client to join before starting.");
            Add("lobby.banner_wait_ready", "已有 {0} 名玩家在房间，等待所有客机进入准备状态...", "{0} player(s) in room — waiting for all clients to Ready Up...");
            Add("lobby.banner_all_ready_mods", "全员已准备就绪！请在右侧开启游戏（新生存预设: {0}）", "All players ready! Host may launch on the right (Survival Preset: {0})");
            Add("lobby.banner_all_ready", "全员已准备就绪！请在右侧开启游戏\n新生存预设: {0}（读原版档/自定义图固定为执政官原版）", "All players ready! Host may launch on the right.\nSurvival Preset: {0} (Vanilla/Custom maps lock to Archon Vanilla)");
            Add("lobby.banner_handshake", "正在与房主建立联机握手...", "Handshaking with Host...");
            Add("lobby.banner_client_host_menu", "房主正在选择地图或存档...", "Host is selecting a map or save...");
            Add("lobby.banner_client_host_loading", "房主正在加载游戏，即将自动接收存档快照并同步进入...", "Host is loading level; snapshot sync will start shortly...");
            Add("lobby.banner_client_ready", "您已准备就绪，等待房主开始游戏...", "You are Ready — waiting for Host to launch...");
            Add("lobby.banner_client_not_ready", "请点击右侧 [进入准备状态] 以通知房主开局", "Click [Ready Up] on the right when ready to start.");

            // Host Action Hints (Wire Keys)
            Add("hint.host_load_save", "房主正在选择存档...", "Host is selecting a save file...");
            Add("hint.host_new_survival", "房主正在配置新生存地图...", "Host is configuring a new survival map...");
            Add("hint.host_new_campaign", "房主正在创建新战役...", "Host is creating a new campaign...");
            Add("hint.host_custom_map", "房主正在选择自定义地图...", "Host is selecting a custom map...");
            Add("hint.host_loading_custom", "房主正在加载自定义地图...", "Host is loading a custom map...");
            Add("hint.host_loading_campaign", "房主正在加载战役关卡...", "Host is loading a campaign mission...");
            Add("hint.host_campaign_hub", "房主正在进入战役界面...", "Host is entering Campaign Hub...");
            Add("hint.host_in_campaign_map", "房主正在战役大地图界面...", "Host is on the Campaign World Map...");
            Add("hint.syncing_level", "正在同步关卡...", "Syncing level...");

            // LAN Panel & Dialogs
            Add("lobby.lan_tip_title", "联机通道建议：虚拟局域网推荐优先使用 Steam 房间", "Tip: Prefer Steam Lobby even over Virtual LAN (ZeroTier/Tailscale)");
            Add("lobby.lan_tip_body", "除非为真实物理局域网连接，或完全无法访问 Steam 好友服务器，\n否则即便使用虚拟局域网，也建议通过 Steam 邀请通道建立房间：\nSteam 通道兼容虚拟局域网传输，且可借用更高带宽加快同步重载下载。", "Unless you are on a physical LAN or cannot reach Steam servers,\ncreating a Steam Room is recommended even with Virtual LAN:\nSteam Lobby automatically upgrades over Virtual LAN for faster snapshot sync.");
            Add("lobby.lan_addr_none", "监听端口: {0}（未检测到局域网网卡 IP，frp 请映射此端口）", "Listen Port: {0} (no LAN NIC detected; forward this TCP port for frp)");
            Add("lobby.lan_addr_list", "本机局域网地址: {0}", "Host LAN Address: {0}");
            Add("lobby.lan_btn_copy", "复制地址", "Copy Addr");
            Add("lobby.lan_btn_copied", "已复制!", "Copied!");
            Add("lobby.lan_connected", "已连接局域网/frp 地址: {0}:{1}", "Connected to LAN/frp: {0}:{1}");
            Add("lobby.err_join_local", "连接本地房主失败: {0}", "Failed to connect to local host: {0}");
            Add("lobby.dlg_create_lan_title", "创建局域网房间", "Create LAN Room");
            Add("lobby.dlg_create_lan_prompt", "请输入监听端口（默认 27099；frp/nps 请映射这个 TCP 端口）：", "Enter listen TCP port (default 27099; forward this port for frp/nps):");
            Add("lobby.err_bad_port", "端口无效，请输入 1~65535。", "Invalid port; enter 1-65535.");
            Add("lobby.err_create_lan", "创建局域网房间失败: {0}", "Failed to create LAN room: {0}");
            Add("lobby.dlg_join_lan_title", "加入局域网房间", "Join LAN Room");
            Add("lobby.dlg_join_lan_prompt", "请输入房主地址（IP 或域名:端口，例如 192.168.1.10:27099 或 xxx.sakurafrp.com:37099）：", "Enter host address (IP or host:port, e.g. 192.168.1.10:27099):");
            Add("lobby.err_empty_addr", "地址不能为空。", "Address cannot be empty.");
            Add("lobby.err_join_lan", "连接局域网房主失败: {0}", "Failed to connect to LAN host: {0}");
            Add("lobby.err_no_last_addr", "还没有可用的上次地址，请先手动加入一次局域网房间。", "No previous address saved. Join a LAN room manually first.");
            Add("lobby.err_join_last", "连接上次房间失败: {0}", "Failed to join last room: {0}");
            Add("lobby.dlg_steam_err_title", "Steam 大厅创建失败", "Steam Lobby Creation Failed");
            Add("lobby.err_join_room", "连接房间 ({0}) 失败: {1}", "Failed to join room ({0}): {1}");
            Add("lobby.err_clipboard_invalid", "剪贴板中没有有效的 IP:端口 或 域名:端口 地址。", "No valid IP:port or host:port found in clipboard.");
            Add("lobby.err_join_clipboard", "连接剪贴板地址 ({0}) 失败: {1}", "Failed to connect to clipboard address ({0}): {1}");
            Add("lobby.err_no_history", "暂无已保存的局域网 / frp 历史地址。", "No saved LAN / frp addresses yet.");
            Add("lobby.history_item", "{0}. 立即加入  {1}", "{0}. Join  {1}");
            Add("lobby.history_clear", "[清空全部已保存历史地址]", "[Clear All Saved Addresses]");
            Add("lobby.dlg_history_title", "已保存的局域网 / frp 地址", "Saved LAN / frp Addresses");
            Add("lobby.dlg_history_prompt", "点击地址可立即连接；打开大厅或点 [刷新搜索] 时也会自动探测这些地址：", "Click an address to connect immediately (also auto-probed on Refresh):");
            Add("lobby.history_cleared", "已清空保存的局域网 / frp 历史地址。", "Cleared all saved LAN / frp addresses.");
            Add("lobby.err_join_history", "连接历史地址 ({0}) 失败: {1}", "Failed to connect to saved address ({0}): {1}");

            // Chaos Panel
            Add("chaos.preset_mild", "轻微", "Mild");
            Add("chaos.preset_normal", "常规", "Normal");
            Add("chaos.preset_poor", "较差", "Poor");
            Add("chaos.preset_bad", "恶劣", "Bad");
            Add("chaos.preset_custom", "自定义", "Custom");
            Add("chaos.title_active", "网络波动模拟 (模拟中)", "Network Chaos (Active)");
            Add("chaos.title_idle", "网络波动模拟 (本地测试)", "Network Chaos (Local Test)");
            Add("chaos.lat", "单向延迟: {0} ms (RTT~{1}ms)", "Delay: {0} ms (~{1}ms RTT)");
            Add("chaos.jit", "随机抖动: 0~{0} ms", "Jitter: 0-{0} ms");
            Add("chaos.loss", "随机丢包: {0} %", "Packet Loss: {0} %");
            Add("chaos.btn_on", "模拟: 已开启", "Sim: ON");
            Add("chaos.btn_off", "模拟: 已关闭", "Sim: OFF");
            Add("chaos.btn_preset", "预设: {0}", "Preset: {0}");
            Add("chaos.note_env", "已由环境变量 TABCOOP_CHAOS\n锁定参数，界面不可修改。", "Locked by TABCOOP_CHAOS env var.\nCannot be changed in UI.");
            Add("chaos.note_on", "当前已开启（由房主同步）\n双向均已应用相同延迟/丢包，\n顶部状态栏可查看实时 RTT。", "Enabled (synced by Host).\nBoth peers apply identical latency/loss.\nSee live RTT in the top bar.");
            Add("chaos.note_off", "当前未开启（由房主同步）\n房主可在左侧实时开启并调参。", "Disabled (synced by Host).\nHost can enable and tune settings on the left.");

            // Balance Presets
            Add("bal.16200_archon_van", "16200 原版纯净 (362固定尺寸·取消分裂折算)", "16200 Vanilla (362 fixed size · No split scaling)");
            Add("bal.16200_archon_bal", "16200 联机均衡 (362固定尺寸·取消分裂折算·商店/英雄同步)", "16200 Balanced (362 fixed · Shop/Hero sync)");
            Add("bal.16200_mf_van", "16200 多阵营原版 (362固定尺寸·取消分裂·基础同步)", "16200 Multi-Base Vanilla (362 fixed · Base sync)");
            Add("bal.16200_mf_bal", "16200 多阵营均衡 (362固定尺寸·资源倍率补偿·一人一英雄)", "16200 Multi-Base Balanced (362 · Resource scale · Hero/player)");
            Add("bal.archon_van", "原版纯净 (100%原版尺寸与尸潮·零改动)", "Vanilla (100% original map & swarms)");
            Add("bal.archon_bal_plus", "联机均衡+ (单基地同规模·后期特感与Boss升格)", "Balanced+ (Late special infected & Boss upgrades)");
            Add("bal.archon_bal", "联机均衡 (默认·适度扩图与原版配比尸潮)", "Balanced (Default · Moderate size & vanilla ratio)");
            Add("bal.mf_van", "原版纯净 (多基地原版配比·零升格)", "Vanilla (Multi-base original ratios · No upgrades)");
            Add("bal.mf_bal_plus", "联机均衡+ (高压尸潮·极限特感与Boss挑战)", "Balanced+ (High-pressure waves · Extreme elites & Bosses)");
            Add("bal.mf_bal", "联机均衡 (默认·适度扩图与标准升格)", "Balanced (Default · Expanded map & standard upgrades)");

            // Workshop Custom-Level Asset Preflight & Auto-Subscribe Dialog
            Add("ws.dlg_title", "创意工坊地图资源确认", "Workshop Map Assets Required");
            Add("ws.dlg_header", "房主开启了 Steam 创意工坊自定义地图：《{0}》", "Host started Steam Workshop map: {0}");
            Add("ws.dlg_meta_audio", "工坊 ID: {0}  |  外部资源: {1} 个文件，约 {2:F1} MB（含自定义立绘与音频/配音）", "Workshop ID: {0}  |  External assets: {1} files, ~{2:F1} MB (custom portraits & audio)");
            Add("ws.dlg_meta_img", "工坊 ID: {0}  |  外部资源: {1} 个文件，约 {2:F1} MB（含自定义立绘/剧情素材）", "Workshop ID: {0}  |  External assets: {1} files, ~{2:F1} MB (custom portraits & assets)");
            Add("ws.dlg_desc", "本地尚未安装此工坊包。点击下方【一键订阅并下载】将通过 Steam 自动订阅并拉取完整立绘与配音（免重启游戏，下完自动进图）。", "This Workshop pack is not installed locally. Click [Subscribe & Download] to subscribe and download full portraits & audio via Steam (no restart needed).");
            Add("ws.dlg_status_confirm", "等待你的选择：推荐一键订阅，确保剧情头像、BGM 与配音完整显示。", "Awaiting choice: subscribing is recommended for full portraits, BGM, and voice lines.");
            Add("ws.dlg_status_subscribing", "正在向 Steam 提交订阅请求 (ID: {0})...", "Subscribing via Steam Workshop (ID: {0})...");
            Add("ws.dlg_status_downloading", "正在从 Steam 下载工坊资源: {0}%  ({1:F1} / {2:F1} MB)", "Downloading from Steam Workshop: {0}%  ({1:F1} / {2:F1} MB)");
            Add("ws.dlg_status_downloading_indet", "已订阅，正在等待 Steam 开始下载工坊资源...", "Subscribed; waiting for Steam Workshop download to start...");
            Add("ws.dlg_status_installed", "工坊地图已下载完成！正在自动继续同步进图...", "Workshop map installed! Resuming match sync...");
            Add("ws.dlg_status_overlay", "已打开 Steam 创意工坊页面。若你在页面手动订阅并下载完成，本窗口将自动检测并继续进图。", "Opened Steam Workshop page. Once downloaded via Steam, this dialog will auto-detect and proceed.");
            Add("ws.dlg_status_offline", "Steam 当前未登录或处于离线状态，无法自动订阅。请手动下载或点击【跳过资源直接进图】。", "Steam is offline or not logged in. Please subscribe manually or click [Skip Assets & Join].");
            Add("ws.dlg_status_stalled", "Steam 下载长时间无进度（可能需要开启加速器或检查网络）。可重试、打开工坊页或跳过直接进图。", "Steam download stalled with no progress. You may retry, open the Workshop page, or skip and join.");
            Add("ws.dlg_status_err", "Steam 订阅/下载失败 ({0})。可重试、打开工坊页，或点击【跳过资源直接进图】。", "Steam subscribe/download failed ({0}). You may retry, open the Workshop page, or skip and join.");
            Add("ws.btn_subscribe", "一键订阅并下载", "Subscribe & Download");
            Add("ws.btn_retry", "重试订阅/下载", "Retry Download");
            Add("ws.btn_downloading", "下载中...", "Downloading...");
            Add("ws.btn_open_page", "打开工坊页面", "Open Workshop Page");
            Add("ws.btn_skip", "跳过资源直接进图", "Skip Assets & Join");
            Add("ws.host_title", "等待队友准备创意工坊地图《{0}》", "Waiting for Workshop Map: {0}");
            Add("ws.host_peer_query", "P{0} {1}: 检查中", "P{0} {1}: Checking");
            Add("ws.host_peer_confirm", "P{0} {1}: 等待确认订阅", "P{0} {1}: Confirming");
            Add("ws.host_peer_subscribing", "P{0} {1}: 订阅中", "P{0} {1}: Subscribing");
            Add("ws.host_peer_dl", "P{0} {1}: 下载 {2}% ({3:F1}/{4:F1}MB)", "P{0} {1}: DL {2}% ({3:F1}/{4:F1}MB)");
            Add("ws.host_peer_ready", "P{0} {1}: 资源就绪", "P{0} {1}: Ready");
            Add("ws.client_banner_wait", "创意工坊地图《{0}》需要确认订阅 ({1:F1} MB)", "Workshop map '{0}' requires subscription ({1:F1} MB)");
            Add("ws.client_banner_dl", "正在下载创意工坊《{0}》: {1}% ({2:F1}/{3:F1} MB)", "Downloading Workshop '{0}': {1}% ({2:F1}/{3:F1} MB)");
            Add("ws.client_banner_sub", "正在订阅创意工坊《{0}》...", "Subscribing to Workshop '{0}'...");
        }
    }
}
