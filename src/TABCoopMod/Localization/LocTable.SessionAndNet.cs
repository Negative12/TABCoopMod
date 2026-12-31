namespace TABCoopMod.Localization
{
    public static partial class Loc
    {
        private static void RegisterSessionAndNetEntries()
        {
            // ModLoader Compat & SubMod Auditor
            Add("mod.ver_unknown", "未知版本", "Unknown Version");
            Add("mod.ver_legacy", "<=0.1.1 (未知旧版本)", "<=0.1.1 (Legacy Version)");
            Add("mod.ver_vanilla", "v{0} (Steam 原版)", "v{0} (Steam Vanilla)");
            Add("mod.ver_vanilla_rules", "v{0} (原版 + 自定义规则覆写 #{1})", "v{0} (Vanilla + Custom Rules #{1})");
            Add("mod.ver_ml_sync", "v{0} [ModLoader v{1} | 同步扩展: {2}]", "v{0} [ModLoader v{1} | Sync Ext: {2}]");
            Add("mod.ver_ml_mods", "v{0} [ModLoader v{1} | 脚本模组: {2}]", "v{0} [ModLoader v{1} | Script Mods: {2}]");
            Add("mod.ver_ml_both", "v{0} [ModLoader v{1} | 同步扩展: {2} | 脚本模组: {3}]", "v{0} [ModLoader v{1} | Sync Ext: {2} | Script Mods: {3}]");

            Add("audit.campaign_mod", "战役改装模组", "Campaign overhaul mod");
            Add("audit.tier_a_campaign", "纯数据战役改装包 (双端一致自动放行)", "Pure data campaign pack (auto-allowed when matched)");
            Add("audit.tier_a_rules", "纯数据规则包 ZXRules.dat (双端一致自动放行)", "Pure data ZXRules.dat pack (auto-allowed when matched)");
            Add("audit.tier_a_campaign_dat", "纯数据战役表 ZXCampaign.dat (双端一致自动放行)", "Pure data ZXCampaign.dat pack (auto-allowed when matched)");
            Add("audit.tier_a_dxprj", "纯数据实体模板 .dxprj (双端一致自动放行)", "Pure data .dxprj templates (auto-allowed when matched)");
            Add("audit.tier_a_zxlvl", "纯数据关卡包 .zxlvl/.dxlevel (双端一致自动放行)", "Pure data level pack (auto-allowed when matched)");
            Add("audit.tier_a_data", "纯数据内容包 (双端一致自动放行)", "Pure data content pack (auto-allowed when matched)");
            Add("audit.tier_b_tag", "中风险", "Medium Risk");
            Add("audit.tier_c_tag", "高风险", "High Risk");
            Add("audit.nondet_runtime", "调用非确定性系统接口 {0}.{1}", "Calls non-deterministic runtime API {0}.{1}");
            Add("audit.cert_16200", "认证 16200 难度规则包 (需全员一致)", "Certified 16200 difficulty ruleset (must match all peers)");
            Add("audit.cert_adv_map", "认证地图参数扩展 (仅建图生效, 联机受 362 尺寸锁定)", "Certified map settings ext (map-gen only, 362 cap in co-op)");
            Add("audit.rules_dat", "修改规则数据表 ZXRules.dat", "Modifies ZXRules.dat");
            Add("audit.campaign_dat", "修改战役数据表 ZXCampaign.dat", "Modifies ZXCampaign.dat");
            Add("audit.dxprj", "修改实体模板项目 .dxprj", "Modifies entity templates (.dxprj)");
            Add("audit.zxlvl", "包含自定义关卡文件 .zxlvl", "Contains custom level (.zxlvl)");
            Add("audit.scan_err", "目录扫描异常: {0}", "Directory scan error: {0}");
            Add("audit.client_assets", "纯客户端文本/贴图/音效资源", "Client-only text/sprites/audio assets");
            Add("audit.unloaded_dll", "存在未完成加载的子模组 DLL，无法静态审计", "Unloaded sub-mod DLL cannot be statically audited");
            Add("audit.meta_err", "类型元数据读取异常: {0}", "Metadata load error: {0}");
            Add("audit.custom_types", "注册了自定义实体/组件/指令类 {0}", "Registers custom entity/component/command {0}");
            Add("audit.client_ui_mod", "纯客户端 UI/镜头/快捷键辅助模组", "Client-only UI/camera/hotkey mod");
            Add("audit.hook_unknown", "Hook 了未知目标方法", "Hooks unknown target method");
            Add("audit.hook_core", "Hook 核心入口 {0}.{1}", "Hooks core entry {0}.{1}");
            Add("audit.hook_level", "Hook 关卡逻辑 {0}.{1}", "Hooks level logic {0}.{1}");
            Add("audit.hook_sim", "Hook 模拟逻辑 {0}.{1}", "Hooks simulation logic {0}.{1}");
            Add("audit.write_field", "直接改写游戏状态字段 {0}.{1}", "Mutates game state field {0}.{1}");
            Add("audit.dyn_invoke", "包含动态反射方法调用 MethodBase.Invoke", "Uses dynamic MethodBase.Invoke");
            Add("audit.dyn_field", "包含动态反射字段写入 FieldInfo.SetValue", "Uses dynamic FieldInfo.SetValue");
            Add("audit.dyn_prop", "包含动态反射属性写入 PropertyInfo.SetValue", "Uses dynamic PropertyInfo.SetValue");
            Add("audit.det_api", "调用确定性敏感接口 {0}.{1}", "Calls determinism-sensitive API {0}.{1}");
            Add("audit.entity_create", "直接实例化游戏实体模板 DXEntityTemplate.CreateInstance", "Directly instantiates DXEntityTemplate.CreateInstance");
            Add("audit.clock_mutate", "直接修改本地时钟状态 DXGame.{0}", "Directly mutates local clock DXGame.{0}");
            Add("audit.bypass_cmd", "绕过指令拦截器直接调用 {0}.{1}", "Bypasses CommandInterceptor via {0}.{1}");
            Add("audit.game_ctrl", "调用全局游戏控制方法 {0}.{1}", "Calls global game control {0}.{1}");
            Add("audit.level_ctrl", "调用关卡控制方法 {0}.{1}", "Calls level control {0}.{1}");
            Add("audit.world_mutate", "修改游戏世界状态 {0}.{1}", "Mutates world state {0}.{1}");

            // CoopSessionManager: Sub-mods & Version Mismatch
            Add("sess.ext_mod_one", "⚠ [中风险脚本] {0}（{1}）", "! [Medium-Risk Mod] {0} ({1})");
            Add("sess.ext_mod_one_c", "⛔ [高风险脚本] {0}（{1}）", "!! [High-Risk Mod] {0} ({1})");
            Add("sess.ext_mod_few", "⚠ [中风险脚本] {0}", "! [Medium-Risk Mods] {0}");
            Add("sess.ext_mod_few_c", "⛔ [高风险脚本] {0}", "!! [High-Risk Mods] {0}");
            Add("sess.ext_mod_many", "⚠ [中风险脚本] {0}、{1} 等 {2} 个", "! [Medium-Risk] {2} mods: {0}, {1}...");
            Add("sess.ext_mod_many_c", "⛔ [高风险脚本] {0}、{1} 等 {2} 个", "!! [High-Risk] {2} mods: {0}, {1}...");
            Add("sess.ext_mod_more", "……以及另外 {0} 个未认证脚本模组", "...and {0} more uncertified script mod(s)");
            Add("sess.ext_mod_confirmed", "⚠ 已放行中风险脚本：{0}（偶发偏差自动重载兜底）", "! Allowed medium-risk mod(s): {0} (auto-resync fallback)");
            Add("sess.ext_mod_confirmed_c", "⛔ 已放行高风险脚本：{0}（交战易触发频繁 L3 自动重载）", "!! Allowed high-risk mod(s): {0} (frequent L3 resync likely)");
            Add("sess.ext_mod_dlg_title", "未认证脚本模组联机风险警告", "Uncertified Script Mod Sync Warning");
            Add("sess.ext_mod_dlg_body", "检测到以下修改游戏模拟的 C# 脚本模组（摘要已纳入握手，须全员完全一致）：\n\n{0}\n\n[中风险 · 确定性逻辑] 修改战斗/经济/战役规则；实测不含随机源时双端一致通常可零漂移运行，偶发偏差由 L3 自动重载拉回。\n[高风险 · 非确定性/底层状态] 含未定种随机 (System.Random)、时钟篡改、自定义实体或反射写入；交战后高概率频繁触发 6 秒 L3 自动重载，强烈建议在【模组】界面禁用。\n\n确认了解上述分级风险并在本次联机会话中放行吗？", "The following C# script mod(s) modify game simulation (all peers must match digest):\n\n{0}\n\n[Medium Risk · Deterministic] Alters combat/economy/campaign logic; matched peers without unseeded RNG typically run drift-free with L3 auto-resync fallback.\n[High Risk · Non-Deterministic] Uses unseeded System.Random, clock mutation, custom entities, or reflection writes; combat is very likely to trigger frequent 6s L3 auto-resyncs. Disabling in [Mods] is strongly recommended.\n\nAcknowledge these tiered risks and allow these mod(s) for this session?");
            Add("sess.safe_mods", "✓ 已自动放行客户端辅助模组：{0}", "OK Client-only sub-mods allowed: {0}");
            Add("sess.safe_mods_many", "{0}、{1} 等 {2} 个", "{0}, {1} (+{2} more)");
            Add("sess.list_sep", "、", ", ");
            Add("sess.peer_client", "客机", "Client");
            Add("sess.peer_host", "房主", "Host");
            Add("sess.env_mismatch_sum", "⚠ 运行环境不一致：本机 {0} ≠ {1} {2}", "! Runtime mismatch: Local {0} != {1} {2}");
            Add("sess.ver_mismatch_sum", "⚠ 版本不一致：本机 {0} ≠ {1} {2}", "! Version mismatch: Local {0} != {1} {2}");
            Add("sess.env_mismatch_detail", "检测到联机双方游戏运行环境不一致！\n\n本机环境：{0}\n对端 ({1})：{2}\n\nTABModLoader 修改了底层伤害结算、部队散开与电网传播逻辑，原版与 ModLoader 混连（或启用外部子模组）必定发生严重不同步。\n请双方统一使用「纯 Steam 原版」或「相同版本 ModLoader（且在【模组】界面禁用其他子Mod）」，重新建立房间后再开始游戏！", "Co-op runtime environment mismatch!\n\nLocal: {0}\nPeer ({1}): {2}\n\nTABModLoader alters combat, unit spread, and energy grid logic. Mixing Vanilla and ModLoader (or external sub-mods) causes severe desyncs.\nBoth players must use either Pure Steam Vanilla or the exact same TABModLoader version (with incompatible sub-mods disabled).");
            Add("sess.ver_mismatch_detail", "检测到联机 Mod 版本或运行环境不一致！\n\n本机版本：{0}\n对端 ({1})：{2}\n\n版本或环境不一致会导致市长候选不同、伤害/寻路计算分叉与严重不同步。\n请所有联机玩家保持完全相同的 TABCoopMod 版本与运行环境（纯原版，或同版本 ModLoader 且无外部子Mod）后再开始游戏！", "TABCoopMod version or runtime mismatch!\n\nLocal: {0}\nPeer ({1}): {2}\n\nVersion/runtime mismatches cause Mayor pool divergence, combat/pathfinding desyncs.\nAll players must run the exact same TABCoopMod version and runtime environment.");
            Add("sess.mismatch_banner", "环境/版本不一致: {0} != {1}", "Env/Version mismatch: {0} != {1}");
            Add("sess.alert_ver_title", "TABCoopMod 版本不一致警告", "TABCoopMod Version Mismatch Warning");
            Add("sess.alert_lobby_title", "Steam 大厅创建/加入失败", "Steam Lobby Create/Join Failed");
            Add("sess.alert_reject_title", "加入房间被拒绝", "Join Request Rejected");

            // Late-Join Rejections (Wire Keys)
            Add("reject.host_loading", "房主正在加载，暂不能加入", "Host is loading, cannot join right now");
            Add("reject.level_ended", "本局已结束", "Match has already ended");
            Add("reject.host_syncing", "房主正在同步，请稍后再试", "Host is syncing, please try again shortly");
            Add("reject.room_full", "房间已满（最多 3 人）", "Room is full (max 3 players)");
            Add("reject.no_mf_slot", "当前独立基地对局无可用空闲阵营槽位", "No open faction slot in this Multi-Faction match");
            Add("reject.no_slot", "当前对局无可用空闲位置", "No open player slot in this match");

            // Snapshot & Sync Banners
            Add("sync.drift_advisory", "检测到局部状态偏差（后台修补中），建议在战斗间隙按 F9 手动同步", "Minor state drift detected (patching in background); press F9 to resync when safe");
            Add("sync.manual_ended", "本局已结束，无法手动同步", "Match ended; cannot manual resync");
            Add("sync.manual_busy", "同步已在进行中...", "Sync already in progress...");
            Add("sync.manual_cooldown", "手动同步冷却中，请稍候", "Manual resync on cooldown, please wait");
            Add("sync.manual_host_export", "手动同步：正在导出并广播快照...", "Manual resync: Exporting and broadcasting snapshot...");
            Add("sync.manual_client_req", "已请求房主手动同步...", "Requested manual resync from Host...");
            Add("sync.manual_peer_req", "P{0} 请求手动同步，正在导出快照...", "P{0} requested manual resync, exporting snapshot...");
            Add("sync.countdown_on", "{0} 已开启解除暂停倒计时 (3s)", "{0} enabled 3s unpause countdown");
            Add("sync.countdown_off", "{0} 已关闭解除暂停倒计时 (瞬时恢复)", "{0} disabled unpause countdown (instant resume)");
            Add("sync.pause_wait_rejoin", "已暂停游戏，等待断线玩家通过 Steam 加入重连", "Game paused — waiting for disconnected player to rejoin via Steam");
            Add("sync.resumed", "已恢复游戏", "Game resumed");
            Add("sync.peer_rejoining", "P{0} ({1}) 正在重连加入，正在同步战局...", "P{0} ({1}) is rejoining, syncing match state...");
            Add("sync.peer_connected", "玩家已连接: {0}", "Co-op Peer Connected: {0}");
            Add("sync.peer_dc_host_mf", "玩家 {0} (P{1}) 已断线（基地已保留）！可暂停等待 Steam 加入重连或保存退出", "Player {0} (P{1}) disconnected (base preserved)! Pause to wait for rejoin or Save & Exit");
            Add("sync.peer_dc_client_mf", "玩家 {0} (P{1}) 已断线（基地保留，等待房主处理）", "Player {0} (P{1}) disconnected (base preserved; waiting for Host)");
            Add("sync.peer_dc_short", "玩家 P{0} 已断线", "Player {0} Disconnected");
            Add("sync.host_dc", "房主已断线 / 房间已解散", "Host disconnected / Room disbanded");
            Add("sync.reloading_host_snap", "正在重载房主快照 ({0} KB)...", "Reloading Host Snapshot ({0} KB)...");
            Add("sync.waiting_client_load", "正在等待客机加载完成...", "Waiting for Client to finish loading...");
            Add("sync.snap_timeout_kick", "快照同步等待超时，已自动断开，请重新加入", "Snapshot sync timed out; disconnected, please rejoin");
            Add("sync.snap_timeout_banner", "部分玩家同步快照超时已断开，战局继续（可重新加入）", "Peer(s) timed out during snapshot sync; match continues (rejoinable)");
            Add("sync.snap_failed_kick", "快照写盘或载入失败，已自动断开，请重新加入", "Failed to write or load snapshot; disconnected, please rejoin");
            Add("sync.snap_failed_banner", "P{0} 快照载入失败 ({1})，已断开（可重新加入）", "P{0} failed to load snapshot ({1}); disconnected (rejoinable)");
            Add("sync.peer_rejoined", "P{0} 已重连回到战局", "P{0} rejoined the match");
            Add("sync.peer_rejoined_paused", "P{0} 已重连回到战局（保持暂停中）", "P{0} rejoined the match (paused)");
            Add("sync.host_paused_dialog", "房主暂停中（菜单/弹窗打开）...", "Host paused (dialog/pause open)...");
            Add("sync.waiting_host_net", "正在等待房主网络...", "Waiting for Host network...");
            Add("sync.receiving_snap_banner", "正在接收房主地图快照...", "Receiving Map Snapshot from Host...");
            Add("sync.catching_up", "暂停追帧中（同步 {0}t）...", "Pausing (syncing {0}t)...");
            Add("sync.drift_detected", "检测到状态偏差（详见日志）", "State Drift Detected (see log)");
            Add("sync.bad_snap_check", "接收到的快照未通过存档校验", "Received snapshot failed the save-file validity check");
            Add("sync.link_restored", "与房主的连接已恢复", "Connection to Host restored");
            Add("sync.reconnecting", "与房主连接中断，正在自动重连（第 {0} 次）...", "Lost connection to Host, reconnecting (attempt {0})...");

            // Snapshot Progress Overlay
            Add("snap.eta_min", "预计 ~{0}分{1:D2}秒", "ETA ~{0}m{1:D2}s");
            Add("snap.eta_sec", "预计 ~{0}秒", "ETA ~{0}s");
            Add("snap.peer_ready", "P{0} {1}: 已就绪 ✓", "P{0} {1}: Ready");
            Add("snap.peer_sending", "P{0} {1}{2}: 发送 {3}% ({4})", "P{0} {1}{2}: Sending {3}% ({4})");
            Add("snap.peer_retransmit", "P{0} {1}: 等待补包 ({2}/{3})", "P{0} {1}: Retransmitting ({2}/{3})");
            Add("snap.peer_retransmit_unknown", "P{0} {1}: 补发分片中...", "P{0} {1}: Retransmitting chunks...");
            Add("snap.peer_writing", "P{0} {1}: 收包完毕，写入存档中...", "P{0} {1}: Received, writing save...");
            Add("snap.peer_loading", "P{0} {1}: 传输完毕，客机载入中...", "P{0} {1}: Sent, client loading...");
            Add("snap.peer_loading_sec", "P{0} {1}: 客机载入中 ({2}s)", "P{0} {1}: Client loading ({2}s)");
            Add("snap.peer_failed", "P{0} {1}: 载入失败", "P{0} {1}: Load failed");
            Add("snap.host_sending_title", "正在向队友传输同步快照 ({0:F1} MB · {1}%)", "Sending Sync Snapshot ({0:F1} MB · {1}%)");
            Add("snap.host_waiting_title", "快照传输完成 ({0:F1} MB)，等待队友载入关卡...", "Snapshot Sent ({0:F1} MB), waiting for peer(s)...");
            Add("snap.client_writing_title", "快照接收完毕 (100%)，正在写入临时存档...", "Snapshot Received (100%), writing temp save...");
            Add("snap.client_writing_detail", "正在后台写入磁盘并校验完整性，请稍候...", "Writing snapshot file in background and verifying...");
            Add("snap.chunk_count", "{0}/{1} 块", "{0}/{1} chunks");
            Add("snap.client_rx_title", "正在接收关卡同步快照: {0}% ({1:F1} / {2:F1} MB)", "Receiving Sync Snapshot: {0}% ({1:F1} / {2:F1} MB)");
            Add("snap.client_rx_detail", "分片: {0}   ·   速率: {1}", "Chunks: {0}   ·   Speed: {1}");
            Add("snap.client_rx_detail_eta", "分片: {0}   ·   速率: {1}   ·   {2}", "Chunks: {0}   ·   Speed: {1}   ·   {2}");
            Add("snap.client_rx_wait_hdr_title", "正在接收关卡同步快照 (已收 {0:F1} MB，等待包头信息...)", "Receiving Snapshot ({0:F1} MB, waiting header...)");
            Add("snap.client_rx_wait_hdr_detail", "分片: 已预收 {0} 块   ·   速率: {1}", "Pre-received: {0} chunks   ·   Speed: {1}");
            Add("snap.client_loading_title", "快照接收完毕 (100%)，正在载入关卡...", "Snapshot Received (100%), loading level...");
            Add("snap.client_loading_detail", "正在反序列化存档与初始化场景，请稍候...", "Deserializing save state and initializing scene...");
            Add("snap.client_barrier_title", "本地关卡载入完成 (100%)", "Local Level Loaded (100%)");
            Add("snap.client_barrier_detail", "正在等待房主与其他队友完成同步屏障...", "Waiting for Host and peers at sync barrier...");

            // Pause-Gate & Bottleneck Labels
            Add("gate.wait_resp", "等待 {0} 响应（{1:F1}s 无上报）", "Waiting for {0} ({1:F1}s silent)");
            Add("gate.wait_cpu", "等待 {0} 算力（净落后 {1}t / 总 {2}t）", "Waiting for {0} CPU (lag {1}t / {2}t)");
            Add("gate.local_proc", "本机处理中...", "Processing locally...");
            Add("gate.wait_client", "等待客机响应...", "Waiting for client...");
            Add("peer.host_p1", "房主P1", "Host P1");
            Add("bneck.fps_limit", "帧率限速", "FPS Cap");
            Add("bneck.local_cpu", "本机算力", "Local CPU");
            Add("bneck.local_fps", "本机帧率限速", "Local FPS Cap");
            Add("bneck.net_jitter", "网络抖动", "Net Jitter");
            Add("bneck.net_peer", "网络:{0}", "Net:{0}");
            Add("bneck.local_net_jitter", "本机网络抖动", "Local Net Jitter");
            Add("bneck.peer_fps", "受限:{0}帧率", "Wait:{0} FPS");
            Add("bneck.peer_cpu", "受限:{0}", "Wait:{0}");
            Add("bneck.host_fps", "受限:房主帧率", "Wait:Host FPS");
            Add("bneck.host_cpu", "受限:房主算力", "Wait:Host CPU");

            // Room Sync Risk Assessment & Runtime Environment Probe
            Add("risk.plat_win64", "原生 Win x64", "Native Win x64");
            Add("risk.plat_proton", "Proton/Wine 转译", "Proton/Wine");
            Add("risk.plat_arm64", "ARM64 转译", "ARM64 Emul.");
            Add("risk.rt_vanilla", "Steam原版", "Vanilla");
            Add("risk.lvl_low", "低风险", "Low Risk");
            Add("risk.lvl_info", "常规", "Standard");
            Add("risk.lvl_elevated", "中风险", "Medium Risk");
            Add("risk.lvl_high", "高风险", "High Risk");
            Add("risk.head_ver_mismatch", "版本/运行环境不兼容（已阻断）", "Version/Runtime Mismatch (Blocked)");
            Add("risk.head_high_both", "核心数学库不匹配 + 含高风险脚本", "Core Math Mismatch + High-Risk Mod");
            Add("risk.head_core_math", "跨端核心数学库/查表哈希不一致", "Cross-Peer Core Math/LUT Mismatch");
            Add("risk.head_tier_c", "含待确认的高风险脚本模组", "Unconfirmed High-Risk Script Mod");
            Add("risk.head_tier_c_confirmed", "已放行高风险脚本（交战易重载）", "High-Risk Mod Allowed (Resync Likely)");
            Add("risk.head_elev_both", "跨平台转译 + 含中风险脚本模组", "Cross-Platform + Medium-Risk Mod");
            Add("risk.head_cross_plat", "检测到跨系统/转译层玩家混联", "Cross-OS / Translation Layer Peer");
            Add("risk.head_tier_b", "含待确认的中风险脚本模组", "Unconfirmed Medium-Risk Script Mod");
            Add("risk.head_tier_b_confirmed", "已放行中风险战斗/规则脚本模组", "Medium-Risk Script Mod Allowed");
            Add("risk.head_vanilla_phys", "传统原版物理兼容模式", "Legacy Vanilla Physics Fallback");
            Add("risk.head_optimal", "纯锁步极佳环境（0 软对齐干扰）", "Optimal Pure-Lockstep Environment");
            Add("risk.sum_ver_mismatch", "双方版本或 ModLoader 环境不匹配，无法开始游戏。", "Version or ModLoader runtime mismatch; launch blocked.");
            Add("risk.sum_core_math", "双端基础浮点/三角查表探针不一致，交战极易持续分叉。", "Core float/trig LUT probes differ across peers; frequent desync likely.");
            Add("risk.sum_tier_c", "高危脚本含非确定性随机/时钟/底层写，交战高概率每 ~26s 触发 L3 重载。", "High-risk mod uses unseeded RNG/clock/low-level writes; expect frequent L3 resyncs.");
            Add("risk.sum_cross_plat", "非原生环境：{0}；大尸潮极少数情况可能触发 L3 自动重载。", "Non-native peer: {0}; rare L3 auto-resync possible in heavy swarms.");
            Add("risk.sum_tier_b", "确定性逻辑脚本双端一致通常零漂移，偶发偏差将触发 6s L3 自动拉回。", "Deterministic logic mod is usually drift-free when matched; 6s L3 resync fallback.");
            Add("risk.sum_tier_b_fma", "中风险脚本 + 跨 FMA3 指令集：偶发边界偏差由 6s L3 自动重载兜底。", "Medium-risk mod + mixed FMA3 CPUs: rare boundary drift covered by 6s L3 resync.");
            Add("risk.sum_vanilla_phys", "当前通过配置/环境变量回退至原版物理，大尸潮依赖异步软对齐，重载概率高于默认引擎。", "Legacy vanilla physics fallback is active; heavy swarms rely on async align with higher drift risk.");
            Add("risk.sum_optimal_full", "全员原生 Win x64 + 核心数学逐位一致 + 定点物理/并行纯锁步（极低漂移）。", "All native Win x64 + bit-exact math + Fixed-Point/Parallel pure lockstep.");
            Add("risk.sum_optimal_phys", "全员原生 Win x64 + 核心数学逐位一致 + 定点物理纯锁步（已关异步软对齐）。", "All native Win x64 + bit-exact math + Fixed-Point pure lockstep (async align OFF).");
            Add("risk.sum_fma_benign", "注：房内存在新老 CPU FMA3 差异（已实测原版战斗路径 0 影响）。", "Note: Mixed FMA3/legacy CPUs detected (empirically 0 impact in vanilla combat).");
            Add("risk.sum_cert_rules", "已加载认证规则包（双端摘要一致自动放行，保持确定性同步）。", "Certified ruleset active (auto-matched digest, deterministic sync preserved).");
            Add("risk.card_peers", "成员环境：{0}", "Peers: {0}");
            Add("risk.card_math_ok", "数学探针：逐位一致 ✓  |  兜底：{0}", "Math Probe: Bit-exact ✓  |  Recovery: {0}");
            Add("risk.card_math_wait", "数学探针：等待客机比对  |  兜底：{0}", "Math Probe: Awaiting peer  |  Recovery: {0}");
            Add("risk.card_math_diff", "数学探针：跨端不一致！  |  兜底：{0}", "Math Probe: MISMATCH!  |  Recovery: {0}");
            Add("risk.card_rec_det", "4~6s L3 自动重载", "4-6s L3 Auto-Resync");
            Add("risk.card_rec_van", "异步软对齐 + 分级重载", "Async Align + Tiered Resync");
            Add("risk.tag_core_math", "数学库不一致", "Math Mismatch");
            Add("risk.tag_tier_c", "含高危脚本", "High-Risk Mod");
            Add("risk.tag_tier_b", "含中风险脚本", "Med-Risk Mod");
            Add("risk.tag_cross_plat", "跨平台转译", "Cross-OS");
            Add("risk.tag_cross_plat_peers", "跨平台: {0}", "Cross-OS: {0}");
            Add("risk.banner_prefix", "同步风险提示：{0}", "Sync Risk: {0}");
            Add("risk.mod_cert_tag", "已认证规则", "Certified");
            Add("risk.mod_safe_tag", "客户端安全", "Client-Safe");
            Add("risk.dlg_overall", "综合评级：[{0}] {1}", "Overall Rating: [{0}] {1}");
            Add("risk.dlg_sec_engine", "【同步引擎模式】", "[Sync Engine Mode]");
            Add("risk.dlg_phys_det", "定点物理纯锁步：已开启（默认常驻，自动禁用异步软对齐；极罕见持续分叉 4~6 秒触发 L3 快照拉回）", "Fixed-Point Pure Lockstep: ON (default; async soft-align OFF; 4-6s L3 snapshot fallback on persistent drift)");
            Add("risk.dlg_phys_vanilla", "原版 Chipmunk 物理兼容回退：已启用异步软对齐与分级重载（可在 TABCoopMod_Prefs.txt 设 deterministic_physics_engine=1 恢复默认引擎）", "Legacy Chipmunk Physics Fallback: async align + tiered resync (set deterministic_physics_engine=1 in TABCoopMod_Prefs.txt to restore default)");
            Add("risk.dlg_par_on", "逻辑层多核并行：已开启（默认常驻，Zone-0 四色分片 + 规范串行提交，无损同步）", "Parallel Logic Executor: ON (default; Zone-0 4-color + canonical serial commit, lossless)");
            Add("risk.dlg_par_off", "逻辑层多核并行：已关闭（兼容回退至单核保序执行；可在 TABCoopMod_Prefs.txt 设 parallel_logic_engine=1 恢复）", "Parallel Logic Executor: OFF (sequential fallback; set parallel_logic_engine=1 in TABCoopMod_Prefs.txt to restore)");
            Add("risk.dlg_sec_peers", "【房间成员运行环境与数学探针】", "[Peer Runtime & Math-CRT Probes]");
            Add("risk.dlg_core_ok", "核心数学库探针 (DXMath 查表 + Sqrt/Sin/Cos/Atan2)：全房逐位一致 ✓", "Core Math Probe (DXMath LUT + Sqrt/Sin/Cos/Atan2): Bit-exact match ✓");
            Add("risk.dlg_core_diff", "核心数学库探针：检测到跨端不一致！战斗与移动路径存在高概率分叉风险", "Core Math Probe: MISMATCH across peers! High probability of combat/movement drift");
            Add("risk.dlg_trans_ok", "超越函数探针 (Pow/Exp/Log · FMA3)：全房逐位一致 ✓", "Transcendental Probe (Pow/Exp/Log · FMA3): Bit-exact match ✓");
            Add("risk.dlg_trans_diff_benign", "超越函数探针：存在新老 CPU FMA3 差异（原版游戏局内战斗 0 调用，不影响同步）", "Transcendental Probe: Mixed FMA3 CPUs (0 in-match vanilla combat call sites; safe)");
            Add("risk.dlg_trans_diff_mods", "超越函数探针：存在 FMA3/libm 差异（如第三方脚本内含 Pow/Exp 浮点计算，偶发边界偏差由 L3 兜底）", "Transcendental Probe: FMA3/libm differs (if script mods use Pow/Exp, rare edge drift uses L3 fallback)");
            Add("risk.dlg_waiting_peer", "等待客机加入并上报环境指纹后完成双端比对...", "Waiting for client(s) to report environment fingerprint...");
            Add("risk.dlg_sec_mods", "【本机已审计子模组明细】", "[Local Audited Sub-Mods]");
            Add("risk.dlg_footer", "提示：定点物理纯锁步与多核并行已设为默认常驻，实测 23,000+ 终极尸潮零漂移；极罕见异常由 L3 快照自动拉回，也可在 TABCoopMod_Prefs.txt 中配置兼容回退。", "Tip: Fixed-Point Pure Lockstep & Parallel Logic are now enabled by default (0-drift across 23,000+ Final Swarm zombies); rare drift auto-recovers via L3 snapshot, and legacy fallback remains available in TABCoopMod_Prefs.txt.");
            Add("bneck.ally_fps", "受限:{0}帧率", "Wait:{0} FPS");
            Add("bneck.ally_cpu", "受限:{0}算力", "Wait:{0} CPU");
            Add("bneck.other", "受限:房主/队友", "Wait:Host/Ally");

            // Transport / Steam Errors / Chaos
            Add("net.dns_fail", "解析 {0} 失败。", "Failed to resolve host '{0}'.");
            Add("net.no_addr", "连接 {0}:{1} 失败：没有可用地址。", "Failed to connect to {0}:{1}: no reachable address.");
            Add("net.timeout", "连接 {0}:{1} 超时（{2}ms）。", "Connection to {0}:{1} timed out ({2}ms).");
            Add("net.chaos_tag", " [波动 {0}ms ±{1}ms 丢包{2}%]", " [Chaos {0}ms ±{1}ms loss {2}%]");

            Add("steam.no_client", "未检测到运行中的 Steam 客户端，请从 Steam 启动游戏后重试。", "Steam client not detected. Please launch the game from Steam and try again.");
            Add("steam.not_logged_on", "Steam 当前未在线登录（可能处于离线模式或与 Steam 服务器断开连接），无法创建 Steam 大厅。", "Steam is offline or not logged in. Cannot create a Steam lobby.");
            Add("steam.invalid_handle", "SteamMatchmaking.CreateLobby 返回无效句柄，请确认 Steam 客户端已正常登录。", "SteamMatchmaking.CreateLobby returned an invalid handle. Verify Steam login status.");
            Add("steam.err_io_short", "创建大厅失败 (Steam IPC/IO 通信异常)", "Create Lobby Failed (Steam IPC/IO Error)");
            Add("steam.err_io_detail", "与 Steam 客户端通信发生 I/O 异常（bIOFailure）。\n\n请确认 Steam 客户端正常运行且已在线登录，然后解散房间重试。", "I/O failure communicating with the Steam client (bIOFailure).\n\nEnsure Steam is running and online, then disband and retry.");
            Add("steam.err_denied_short", "创建大厅被 Steam 拒绝 (k_EResultAccessDenied)", "Create Lobby Denied by Steam (k_EResultAccessDenied)");
            Add("steam.err_denied_detail", "Steam 后端拒绝了创建大厅请求（错误码：k_EResultAccessDenied）。\n\n常见原因排查：\n1. 当前登录的 Steam 账号未直接购买《亿万僵尸》（如通过家庭共享、借号或绕过方式启动）；\n2. 当前为 Steam 受限账号（商店消费未满 5 美元），被限制创建联机大厅；\n3. 开启了 Steam 家庭监护未解锁，或账号授权/客户端状态异常。\n\n建议：使用已购买本游戏且非受限的 Steam 账号从 Steam 启动重试，或改由好友建房后发送邀请。", "Steam rejected lobby creation (k_EResultAccessDenied).\n\nCommon causes:\n1. Current Steam account does not own They Are Billions directly (e.g. Family Sharing);\n2. Limited Steam account (< $5 USD spent on Steam store);\n3. Steam Family View restrictions or auth token issue.\n\nSuggestion: Launch from an unrestricted owning account, or have a friend host and invite you.");
            Add("steam.err_noconn_short", "无法连接到 Steam 服务器 (k_EResultNoConnection)", "Cannot Reach Steam Servers (k_EResultNoConnection)");
            Add("steam.err_noconn_detail", "当前无法连接 Steam 匹配服务器，请检查网络连接、代理/加速器设置或确认 Steam 未处于离线模式。", "Unable to reach Steam matchmaking servers. Check your internet connection, proxy/VPN, or Steam offline mode.");
            Add("steam.err_timeout_short", "创建 Steam 大厅超时 (k_EResultTimeout)", "Create Steam Lobby Timed Out (k_EResultTimeout)");
            Add("steam.err_timeout_detail", "Steam 匹配服务器响应超时，请检查网络状况后解散房间重试。", "Steam matchmaking server timed out. Check your connection, disband, and retry.");
            Add("steam.err_limit_short", "创建大厅过于频繁 (k_EResultLimitExceeded)", "Create Lobby Rate-Limited (k_EResultLimitExceeded)");
            Add("steam.err_limit_detail", "创建大厅请求过于频繁或超出 Steam 限制，请稍等片刻后重试。", "Too many lobby creation requests. Wait a moment and retry.");
            Add("steam.err_generic_short", "创建 Steam 大厅失败 ({0})", "Create Steam Lobby Failed ({0})");
            Add("steam.err_generic_detail", "Steam 返回错误：{0}（错误码 {1}）。\n\n请检查 Steam 在线状态与网络后解散房间重试，详情见游戏目录下的 TABCoopMod.log。", "Steam returned error: {0} (code {1}).\n\nCheck Steam online status and network, then disband and retry. See TABCoopMod.log for details.");
            Add("steam.err_join_short", "加入 Steam 大厅失败 ({0})", "Join Steam Lobby Failed ({0})");
            Add("steam.err_join_detail", "无法加入目标 Steam 大厅（错误码：{0}）。\n\n可能原因：房主已关闭房间、大厅已满或网络连接异常。", "Failed to join Steam lobby (code: {0}).\n\nPossible causes: Host closed the room, lobby is full, or connection error.");
            Add("steam.err_15s_short", "创建 Steam 大厅超时 (15s 无响应)", "Create Steam Lobby Timed Out (15s)");
            Add("steam.err_15s_detail", "超过 15 秒未收到 Steam 大厅创建回执。\n\n请检查 Steam 客户端是否在线、网络或加速器是否拦截了 Steam 联机服务，或尝试解散房间后重试。", "No Steam lobby creation callback after 15 seconds.\n\nCheck Steam online status or firewall/VPN settings, then disband and retry.");
        }
    }
}
