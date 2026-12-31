namespace TABCoopMod.Localization
{
    public static partial class Loc
    {
        private static void RegisterGameplayAndUiEntries()
        {
            // HUD Buttons & Perf Overlay
            Add("hud.manual_sync", "手动同步 (F9)", "Sync (F9)");
            Add("hud.ally_alerts_muted", "队友警告: 屏蔽", "Ally Alerts: Off");
            Add("hud.ally_alerts_shown", "队友警告: 显示", "Ally Alerts: On");
            Add("hud.resume_cd_on", "解除倒计时: 开(3s)", "Resume CD: 3s");
            Add("hud.resume_cd_off", "解除倒计时: 关", "Resume CD: Off");
            Add("hud.qmenu_btn_coop", "联机设置", "Co-op");
            Add("hud.qmenu_btn_perf", "性能选项", "Perf");
            Add("hud.qmenu_sec_coop", "联机设置", "Co-op Settings");
            Add("hud.qmenu_sec_perf", "本地显示与性能 (不影响同步)", "Local Display & Perf");
            Add("hud.qmenu_resume_cd", "解除暂停倒计时", "Resume Countdown");
            Add("hud.qmenu_ally_alerts", "队友受击/完工告警", "Ally Alerts");
            Add("hud.qmenu_toggle_hp", "显血键模式", "HP Bar Key");
            Add("hud.qmenu_hide_colonists", "隐藏游走平民", "Hide Colonists");
            Add("hud.qmenu_reduced_vfx", "精简战斗特效", "Reduced Combat VFX");
            Add("hud.qmenu_smart_hp", "智能显血 (仅残血)", "Smart HP Bars");
            Add("hud.qmenu_hide_rings", "隐藏阵营色环", "Hide Unit Rings");
            Add("hud.qmenu_val_on", "开", "ON");
            Add("hud.qmenu_val_off", "关", "OFF");
            Add("hud.qmenu_val_toggle", "切换", "Toggle");
            Add("hud.qmenu_val_hold", "按住", "Hold");
            Add("hud.qmenu_val_3s", "开(3s)", "ON (3s)");
            Add("hud.qmenu_val_muted", "屏蔽", "Muted");
            Add("hud.qmenu_val_shown", "显示", "Shown");

            Add("perf.ping_solo", "主机延迟: 单机", "Ping: Solo");
            Add("perf.ping_host", "主机延迟: 0ms(房主)", "Ping: 0ms (Host)");
            Add("perf.ping_client", "主机延迟: {0}ms", "Ping: {0}ms");
            Add("perf.ping_unknown", "主机延迟: --", "Ping: --");
            Add("perf.speed_paused", "速度:暂停(0.0TPS)", "Spd:Paused(0.0TPS)");
            Add("perf.speed_running", "速度:{0}%({1}TPS)", "Spd:{0}%({1}TPS)");

            // Pause / Speed / Wave / Ping Banners
            Add("pause.resume_req", "已请求恢复游戏...", "Resume requested...");
            Add("pause.resumed", "已恢复游戏", "Resumed");
            Add("pause.pause_req", "已请求暂停游戏...", "Pause requested...");
            Add("pause.countdown_peer", "P{0}: {1} 秒后恢复...", "P{0}: Resume in {1}...");
            Add("pause.countdown_solo", "{0} 秒后恢复...", "Resume in {0}...");
            Add("cmd.swarm_started", "P{0} 发起了尸潮进攻！", "Player {0} started the Swarm wave!");
            Add("cmd.speed_set", "P{0} 将游戏速度设为 {1}x", "Player {0} set speed {1}x");
            Add("cmd.mayor_shared_suffix", " [全队共享: 指挥中心领取]", " [Shared bonus: Command Center]");
            Add("cmd.mayor_mf_suffix", " (本方100%, 队友50%↑)", " (Self 100%, Allies 50%+)");
            Add("cmd.mayor_selected_anon", "P{0} 选定了市长{1}", "Player {0} selected a mayor{1}");
            Add("cmd.mayor_selected_name", "P{0} 选定市长: {1}{2}", "Player {0} selected mayor: {1}{2}");
            Add("ping.banner", "[信号] {0} ({1}, {2})", "[PING] {0} ({1}, {2})");

            // Disconnect Notice Overlay
            Add("dc.btn_pause_wait", "暂停等待重连", "Pause & Wait");
            Add("dc.btn_resume", "继续游戏", "Resume Game");
            Add("dc.btn_save_exit", "保存并退出", "Save & Exit");
            Add("dc.btn_hide_keep", "隐藏提示 (保留位置)", "Hide (Keep Slot)");
            Add("dc.btn_hide", "隐藏提示", "Hide Alert");
            Add("dc.msg_host", "{0} (P{1}·{2}) 已断线（基地/部队保持原样）\n可暂停等待其通过 Steam「加入游戏」重连，或保存并退出：", "{0} (P{1}·{2}) disconnected (base/units preserved).\nPause to wait for Steam Join-Game rejoin, or Save & Exit:");
            Add("dc.msg_client", "{0} (P{1}·{2}) 已断线（基地已保留）\n等待房主暂停等待其 Steam 重连或保存退出。", "{0} (P{1}·{2}) disconnected (base preserved).\nWaiting for Host to pause for rejoin or Save & Exit.");
            Add("dc.color_1", "蓝", "Blue");
            Add("dc.color_2", "绿", "Green");
            Add("dc.color_3", "橙", "Orange");
            Add("dc.color_default", "合作", "Co-op");

            // Multi-Faction Panel [F7]
            Add("mf.badge_ready", "[F7] 盟友/奇观 (就绪!)", "[F7] Trade/Wonder (Ready!)");
            Add("mf.badge_researching", "[F7] 奇观研究中 ({0}%)", "[F7] Wonder Tech ({0}%)");
            Add("mf.badge_default", "[F7] 盟友贸易 & 奇观", "[F7] Ally Trade & Wonders");
            Add("mf.shared_energy", " | 共享电网 {0}/{1}", " | Shared Grid {0}/{1}");
            Add("mf.header", "多阵营协作中心 — 你: P{0}{1}", "Multi-Faction Hub — You: P{0}{1}");
            Add("mf.tab_market", "1. 盟友贸易传输 (Market)", "1. Ally Trade (Market)");
            Add("mf.tab_wonders", "2. 功能奇观众筹 (Wonders)", "2. Functional Wonders");
            Add("mf.market_open", "市场已连通 · 盟友传输税率: {0}% {1}", "Market Connected · Transfer Fee: {0}% {1}");
            Add("mf.market_fee_zero", "(零税市长生效)", "(Zero-Fee Mayor Active)");
            Add("mf.market_fee_std", "(20% 常规税率)", "(20% Standard Fee)");
            Add("mf.market_locked", "市场未解锁：队伍任一玩家建成【市场】后解锁盟友资源传输", "Market Locked: Any player must build a [Market] to unlock ally transfers");
            Add("mf.recip_exiled", "P{0}(沦陷)", "P{0}(Exiled)");
            Add("mf.recip_send", "发送至 P{0}", "Send to P{0}");
            Add("mf.res_gold", "金币 Gold", "Gold");
            Add("mf.res_wood", "木材 Wood", "Wood");
            Add("mf.res_stone", "石头 Stone", "Stone");
            Add("mf.res_iron", "铁矿 Iron", "Iron");
            Add("mf.res_oil", "石油 Oil", "Oil");
            Add("mf.res_row", "{0}:  你 {1} -> P{2} {3}", "{0}:  You {1} -> P{2} {3}");

            Add("mf.wonder_1", "1.观星者望远镜", "1.Telescope");
            Add("mf.wonder_2", "2.不朽者学院", "2.Academy");
            Add("mf.wonder_3", "3.闪电尖塔", "3.Spire");
            Add("mf.tag_locked", " [锁]", " [Lock]");
            Add("mf.tag_researching", " [研究中]", " [Tech]");
            Add("mf.tag_ready", " [就绪]", " [Ready]");
            Add("mf.tag_done", " [完成]", " [Done]");
            Add("mf.phase_need_ws", "未解锁：需队伍任一玩家建成【{0}】方可开启研究众筹", "Locked: Team needs a completed [{0}] to fund research");
            Add("mf.phase_res_fund", "阶段 1/2：联合研究众筹 (已满足【{0}】，倍率 {1:0.0}x)", "Stage 1/2: Joint Research Funding ([{0}] OK, {1:0.0}x scale)");
            Add("mf.phase_res_paused", "研究暂停：队伍缺少【{0}】，重建后继续 ({1}%)", "Research Paused: Missing [{0}], rebuild to resume ({1}%)");
            Add("mf.phase_researching", "阶段 1/2：联合研究中... {0}% (剩余 {1}s，完成后全队解锁)", "Stage 1/2: Joint Researching... {0}% ({1}s left, unlocks for team)");
            Add("mf.phase_build_spire", "阶段 2/2：建造众筹 (供电 {0} + 全局共享电网)", "Stage 2/2: Build Funding (+{0} Power + Shared Grid)");
            Add("mf.phase_build_std", "阶段 2/2：建造众筹 (集齐前可全额撤回个人出资)", "Stage 2/2: Build Funding (fully refundable before completion)");
            Add("mf.phase_voucher", "已集齐建造款！任一玩家放置该奇观即可免资源动工 (0成本凭证)", "Funded! Any player can place this Wonder for free (0-cost voucher)");
            Add("mf.phase_building", "施工中 (由 P{0} 承建，取消按出资比例退回)", "Under Construction by P{0} (cancel refunds proportionally)");
            Add("mf.phase_done", "全局已完成！全队共享该奇观加成", "Completed! Team-wide Wonder bonus is active");
            Add("mf.contrib_row", "{0}: {1}/{2} (我:{3})", "{0}: {1}/{2} (Me:{3})");
            Add("mf.contrib_zero", "{0}: 无需投入 (0)", "{0}: Not needed (0)");
            Add("mf.btn_give", "投+{0}", "+{0}");
            Add("mf.btn_fill", "投满", "Fill");
            Add("mf.btn_withdraw_res", "撤回我当前阶段研究出资", "Withdraw My Research Funds");
            Add("mf.btn_withdraw_bld", "撤回我当前阶段建造出资", "Withdraw My Build Funds");
            Add("mf.prog_active", "联合研究进度：{0}% (剩余 {1} 秒)", "Joint Research: {0}% ({1}s remaining)");
            Add("mf.prog_paused", "联合研究已暂停（需重建【{0}】）：{1}%", "Joint Research Paused (rebuild [{0}]): {1}%");
            Add("mf.prog_init", "联合研究进度：0% (剩余 45 秒)", "Joint Research: 0% (45s remaining)");
            Add("mf.banner_need_ws", "需队伍任一玩家建成【{0}】后，方可投入该奇观研究", "Team must build a [{0}] before funding this Wonder's research");

            // Workshops & Wonders
            Add("ws.wood", "木材工坊", "Wood Workshop");
            Add("ws.stone", "石材工坊", "Stone Workshop");
            Add("ws.foundry", "铸造厂", "Foundry");
            Add("ws.default", "工坊", "Workshop");
            Add("wonder.done_banner", "{0} 建造完成！{1}", "{0} Completed!{1}");
            Add("wonder.extra_spire", " (+{0} 共享电网供电)", " (+{0} Shared Energy Grid)");
            Add("wonder.extra_academy", " (全队老兵等级)", " (Global Veteran Rank)");
            Add("wonder.extra_telescope", " (全图视野开启)", " (Global Full Map)");

            // Zero-Fee Mayor
            Add("mayor.zerofee_name", "贸易行会特使", "Trade Guild Envoy");
            Add("mayor.zerofee_quote", "自由贸易将我们的殖民地紧密相连。", "Free trade binds our colonies together.");
            Add("mayor.zerofee_feat", "• 市场盟友转账税率：降至 0%\n• 全队生效（原为 20%）", "• Market ally transfer fee: 0%\n• Team-wide (was 20%)");
            Add("mayor.elected_simple", "P{0} 选定市长 {1}", "P{0} elected mayor {1}");
            Add("mayor.elected_detail", "P{0} 选定市长 {1}: {2}", "P{0} elected mayor {1}: {2}");

            // CoopTech
            Add("tech.academy_note", "\n[不朽学院已激活：研发后直接获得 +30% 联合电网移速]", "\n[Academy Active: Immediately grants +30% allied grid speed]");
            Add("tech.spire_note", "\n[闪电尖塔已激活：对巨人与变异体 Boss 同样生效]", "\n[Lightning Spire Active: Also affects Giant & Mutant Bosses]");
            Add("tech.mobility_academy_done", "「电网机动」研发完成！（不朽学院联动：联合电网移速 +30%）", "Grid Mobility researched! (+30% speed in allied energy grid via Academy)");
            Add("tech.shock_spire_done", "「电磁压制」研发完成！（闪电尖塔联动：对 Boss 同步生效）", "Electromagnetic Suppression researched! (-30% attack speed incl. Bosses via Spire)");
            Add("tech.academy_upgrade_banner", "不朽学院完工！「电网机动」联合电网移速永久提升至 +30%", "The Academy Completed! Grid Mobility permanently upgraded to +30%!");
            Add("tech.spire_upgrade_banner", "闪电尖塔完工！「电磁压制」现已永久对巨人与变异体 Boss 生效", "The Lightning Spire Completed! Electromagnetic Suppression now permanently affects Bosses!");
            Add("tech.err_done", "该科技已完成研发", "Technology already researched");
            Add("tech.err_req_shock", "震荡塔科技", "Shocking Tower technology");
            Add("tech.err_req", "需要先研发：{0}", "Requires {0}");
            Add("tech.err_busy", "当前建筑正在执行生产或研发任务", "Building is currently busy");
            Add("tech.err_other_bld", "另一座建筑正在研发该科技", "Already researching in another building");
            Add("tech.oil_tooltip", "\n[机械节油生效：实际石油维持减半为 -{0}/8h（聚合向上取整）]", "\n[Oil Conservation: Upkeep halved to -{0} Oil/8h (aggregated)]");

            // Base Infection / Exile / Neutral Claim / Tower Garrison
            Add("cc.infected_self", "你的指挥中心已被感染！基地经济结算已中断，请清理周围僵尸并点击基地修复", "Your Command Center is infected! Economy halted — clear nearby Infected and click CC to repair");
            Add("cc.infected_ally", "盟友 P{0} 的指挥中心已被感染！请协助清理周围僵尸以修复基地", "Ally P{0}'s Command Center is infected! Help clear Infected so they can repair");
            Add("cc.repaired_self", "指挥中心修复完成！基地经济结算已恢复", "Command Center repaired! Base economy has resumed");
            Add("cc.repaired_ally", "盟友 P{0} 已成功修复指挥中心！", "Ally P{0} successfully repaired their Command Center!");
            Add("cc.exiled_self", "你的指挥中心已沦陷！剩余 {0} 个单位/建筑已移交 P{1}（进入观战状态）", "Your Command Center fell! {0} remaining unit(s)/building(s) handed over to P{1} (spectating)");
            Add("cc.exiled_receiver", "盟友 P{0} 指挥中心沦陷！你接管了其剩余 {1} 个单位/建筑", "Ally P{0}'s Command Center fell! You assumed control of {1} remaining unit(s)/building(s)");
            Add("cc.exiled_other", "盟友 P{0} 指挥中心沦陷！其剩余部队已移交 P{1}", "Ally P{0}'s Command Center fell! Remaining forces transferred to P{1}");
            Add("claim.neutral_banner", "P{0} 占领了野外建筑: {1}", "P{0} claimed neutral structure: {1}");

            Add("garrison.in_both", "一键上塔: 己方塔 {0} 人，借用队友塔 {1} 人 (按 {2} 可撤回)", "Tower Garrison: {0} in own, {1} in ally tower(s) ({2} to withdraw)");
            Add("garrison.in_ally", "一键上塔: 借用队友塔 {0} 人 (按 {1} 可撤回)", "Tower Garrison: {0} in ally tower(s) ({1} to withdraw)");
            Add("garrison.out_both", "一键下塔: 已撤回己方兵 {0} 人 (含队友塔 {1} 人)", "Tower Ungarrison: Withdrew {0} unit(s) ({1} from ally tower(s))");
            Add("garrison.out_ally", "一键下塔: 已从队友塔撤回己方兵 {0} 人", "Tower Ungarrison: Withdrew {0} unit(s) from ally tower(s)");

            // Campaign Hub & Mission Skip
            Add("camp.host_only_abort", "仅房主可以放弃并返回战役大地图", "Only the Host can abort and return to the Campaign Map");
            Add("camp.cutscene_video", "房主正在观看战役剧情影片...", "Host is watching a campaign cutscene...");
            Add("camp.cutscene_brief", "房主正在阅读战役剧情简报...", "Host is reading a campaign briefing...");
            Add("camp.cutscene_end", "战役已通关，房主正在查看通关纪念...", "Campaign completed — Host is viewing the finale...");
            Add("camp.cutscene_default", "房主正在观看战役剧情...", "Host is viewing a campaign cutscene...");
            Add("camp.launch_generic", "房主正在载入战役关卡...", "Host is loading a campaign mission...");
            Add("camp.launch_named", "房主正在载入战役关卡：{0}...", "Host is loading mission: {0}...");
            Add("camp.hub_host", "战役联机房主模式 · 房间在线 {0} 人 · 选关/科技/英雄同步中", "Campaign Co-op (Host) · {0} online · Syncing map/tech/hero");
            Add("camp.hub_client", "战役联机观战中 · 正在同步房主操作（不可直接操作，按 ESC 可退出联机）", "Campaign Co-op (Spectating) · Synced to Host (Press ESC to leave)");
            Add("camp.awaiting_return", "任务结束 · 正在等待房主返回战役大地图...", "Mission complete · Waiting for Host to return to Campaign Map...");
            Add("camp.esc_title", "战役联机菜单（观战中）\n是否断开连接并返回主菜单？", "Campaign Co-op Menu (Spectating)\nDisconnect and return to Main Menu?");
            Add("camp.esc_resume", "继续观看", "Continue");
            Add("camp.esc_leave", "退出联机房间", "Leave Co-op");

            Add("skip.btn", "跳过", "Skip");
            Add("skip.swarm_name", "游荡尸群 ({0})", "Infected Swarm ({0})");
            Add("skip.rew_emp", "帝国点数 +{0}", "Empire +{0}");
            Add("skip.rew_res", "科技点数 +{0}", "Research +{0}");
            Add("skip.rew_hero", "英雄技能点 +{0}", "Hero Points +{0}");
            Add("skip.rew_none", "解锁后续关卡路径", "Unlock downstream missions");
            Add("skip.type_swarm_short", "游荡尸群关", "Swarm Mission");
            Add("skip.type_tactic_short", "英雄战术关", "Hero Tactic Mission");
            Add("skip.type_swarm_desc", "游荡尸群关卡", "Swarm Mission");
            Add("skip.type_tactic_desc", "英雄战术关卡", "Hero Tactic Mission");
            Add("skip.confirm_title", "跳过关卡", "Skip Mission");
            Add("skip.confirm_msg", "确定跳过「{0}」（{1}）并直接视作已完成吗？\n\n完成奖励：{2}\n跳过后将自动解锁后续关卡与路线。", "Skip \"{0}\" ({1}) and mark it as completed?\n\nCompletion rewards: {2}\nDownstream missions and paths will unlock automatically.");
            Add("skip.tip_title", "跳过关卡：{0}", "Skip Mission: {0}");
            Add("skip.tip_msg", "{0}\n点击直接视作已完成并领取奖励：\n{1}", "{0}\nClick to mark completed and claim:\n{1}");

            // Custom Maps & 16200
            Add("custom.ally_choosing", "队友正在选择援助奖励，请稍候...", "Ally is choosing a bonus reward, please wait...");
            Add("custom.wait_ally_choice", "已选择援助，等待队友确认 ({0}/{1})...", "Choice submitted, waiting for allies ({0}/{1})...");
            Add("custom.16200_host_diff", "等待房主选择 16200 子难度...", "Waiting for Host to select 16200 sub-difficulty...");
            Add("custom.16200_host_diff_decide", "等待房主拍板选择 16200 子难度...", "Host decides the 16200 sub-difficulty...");
            Add("custom.16200_ally_tech", "队友 P{0} 购买了科技点升级（剩余科技点: {1}）", "Ally P{0} bought a Tech Point upgrade (remaining: {1})");

            // Tactical Adjutant (Unit Micro-Assist HUD & 3-Tab Handbook)
            Add("adj.capsule_idle", "副官: 待命", "Adjutant: Standby");
            Add("adj.capsule_paused", "副官: 总暂停 ({0}兵)", "Adjutant: Paused ({0})");
            Add("adj.capsule_empty_warn", "副官: {0}队 · {1}空 ({2}兵)", "Adjutant: {0} Sq · {1} Empty ({2})");
            Add("adj.capsule_running", "副官: {0}队运行 ({1}兵)", "Adjutant: {0} Active ({1})");

            Add("adj.win_title", "战术副官 · 托管编队列表", "Tactical Adjutant · Managed Squads");
            Add("adj.help_title", "战术副官 · 模式与兵种效果手册", "Tactical Adjutant · Handbook");
            Add("adj.count_badge", "共 {0} 队 · 无上限", "{0} Squad(s) · Unlimited");
            Add("adj.help_badge", "非模态速查", "Non-Modal Guide");

            Add("adj.btn_create", "+ 新建托管队", "+ New Squad");
            Add("adj.btn_create_n", "+ 新建托管队 (选{0}兵)", "+ New Squad ({0} sel)");
            Add("adj.btn_eject", "移出托管", "Release");
            Add("adj.btn_merge_short", "+并", "+Add");
            Add("adj.btn_silence_retreat", "消音撤", "Silent Ret.");
            Add("adj.btn_back_list", "返回列表", "Back");
            Add("adj.chk_perm_release", "右键永久退队", "RMB Perm. Release");

            Add("adj.col_name", "编队 / 人数 (单击选·双击跳)", "Squad / Size (Click/Dbl)");
            Add("adj.col_mode", "托管模式", "Mode");
            Add("adj.col_noise", "交战纪律", "Discipline");
            Add("adj.col_sector", "巡防范围", "Sector");
            Add("adj.col_beacon", "收新兵", "Recruit");
            Add("adj.col_ops", "并入/散", "Add/Del");
            Add("adj.empty_hint", "暂无托管编队 — 框选作战单位后点上方「+ 新建托管队」即可无限添加", "No managed squads — select combat units and click '+ New Squad' above");

            Add("adj.mode_semi", "半托管", "Semi-Auto");
            Add("adj.mode_local", "局部辅", "Local");
            Add("adj.mode_paused", "已暂停", "Paused");
            Add("adj.noise_quiet", "控噪", "Quiet");
            Add("adj.noise_free", "全开", "Loud");
            Add("adj.sec_local6", "局部6格", "Leash 6c");
            Add("adj.sec_picking", "拖拽中..", "Drag..");
            Add("adj.sec_radius", "防区{0}g", "Zone {0}c");
            Add("adj.sec_all_base", "全基地", "All Base");
            Add("adj.beacon_on", "收✓", "On✓");
            Add("adj.beacon_off", "关", "Off");
            Add("adj.cap_label", "#{0} 巡防上限", "#{0} Patrol Cap");
            Add("adj.cap_none", "未选编队", "No Squad");

            Add("adj.squad_default_name", "#{0} 托管编队", "#{0} Squad");
            Add("adj.dir_home_patrol", "家防巡逻队", "Home Patrol");
            Add("adj.dir_center", "中枢防区", "Core Guard");
            Add("adj.dir_n", "北侧防区", "North Guard");
            Add("adj.dir_ne", "东北防区", "NE Guard");
            Add("adj.dir_e", "东侧防区", "East Guard");
            Add("adj.dir_se", "东南防区", "SE Guard");
            Add("adj.dir_s", "南侧防区", "South Guard");
            Add("adj.dir_sw", "西南防区", "SW Guard");
            Add("adj.dir_w", "西侧防区", "West Guard");
            Add("adj.dir_nw", "西北防区", "NW Guard");

            Add("adj.world_sec_dragging", "{0} 防区半径: {1}格 (松开确认)", "{0} Sector Radius: {1}c (Release)");
            Add("adj.world_sec_preview", "{0}: 左键单击(22格)或按住拖拽(12~36格)", "{0}: LMB click (22c) or drag (12-36c)");

            Add("adj.toast_master_paused", "战术副官已总暂停（单位保持当前位置）", "Tactical Adjutant paused");
            Add("adj.toast_master_resumed", "战术副官已恢复托管运行", "Tactical Adjutant resumed");
            Add("adj.toast_need_select_units", "请先在战场框选至少 1 名己方常规作战单位", "Select at least 1 controllable combat unit first");
            Add("adj.toast_created", "已创建【{0}】({1} 名单位加入托管)", "Created [{0}] ({1} unit(s) managed)");
            Add("adj.toast_created_detach", "已创建【{0}】({1} 人，其中 {2} 人自动从旧编队剥离)", "Created [{0}] ({1} unit(s), {2} moved from prior squad)");
            Add("adj.toast_merged", "已将 {0} 名单位并入【{1}】(现共 {2} 人)", "Merged {0} unit(s) into [{1}] (now {2})");
            Add("adj.toast_ejected_units", "已将 {0} 名选中单位移出托管，恢复自由手操", "Released {0} selected unit(s) from Adjutant");
            Add("adj.toast_disbanded", "已解散【{0}】，所属单位保留原地待命", "Disbanded [{0}] — units remain in place");
            Add("adj.toast_sector_set", "已划定【{0}】专属防区 (半径 {1} 格)", "Assigned [{0}] sector (radius {1} cells)");
            Add("adj.toast_sector_cleared", "【{0}】已恢复为全基地自动外围巡防", "[{0}] restored to full-base perimeter defense");
            Add("adj.toast_silence_retreat", "【{0}】执行消音回撤：全程禁火退回主基地", "[{0}] Silent Retreat: holding fire back to Command Center");
            Add("adj.toast_perm_released", "右键手操已将 {0} 名单位永久移出托管编队", "Right-click permanently released {0} unit(s) from squad");
            Add("adj.toast_local_leash_hint", "局部辅助模式下移动边界由玩家 A/H 锚点(6格牵引绳)控制", "In Local Assist mode, leash is anchored to your A-move / Hold (6c) point");
            Add("adj.toast_pick_sector_prompt", "请在战场左键单击(22格)或按住拖拽(12~36格)划定【{0}】防区，右键取消", "LMB click (22c) or drag (12-36c) on map to set [{0}] sector (RMB cancel)");

            Add("adj.htab_modes", "① 模式与状态表", "1. Modes & States");
            Add("adj.htab_units", "② 兵种控噪差异表", "2. Unit Behaviors");
            Add("adj.htab_rules", "③ 无上限列表规则", "3. Squad Rules");
            Add("adj.help_footer", "✦ 纯本地非模态浮层，联机查阅绝不暂停队友；列表超 8 队支持鼠标滚轮翻窗，[防区] 按钮支持右键三档与滚轮±2格微调", "✦ Non-modal local overlay (never pauses co-op allies); wheel-scroll >8 squads; RMB/wheel on [Sector] adjusts radius");

            // Help Tab 0: Modes & States (6x4)
            Add("adj.hm_h0", "托管模式 / 状态", "Mode / State");
            Add("adj.hm_h1", "触发方式", "How to Trigger");
            Add("adj.hm_h2", "闲时走位与接敌微操表现", "Idle Positioning & Combat Micro");
            Add("adj.hm_h3", "边界与脚环", "Bounds & Ring");

            Add("adj.hm_r0c0", "局部 · 控噪推进", "Local · Push");
            Add("adj.hm_r0c1", "设[局部辅] + A点地", "Set [Local] + A-Move");
            Add("adj.hm_r0c2", "沿点击方向推进；残血(<55%)后拉风筝、遇特感切最强、枪声近红线自动点刹", "Push along vector; <55% HP kite back, focus specials, auto-brake gunfire noise");
            Add("adj.hm_r0c3", "不跨区乱跑；实线环", "No cross-base; solid");

            Add("adj.hm_r1c0", "局部 · 就地驻防", "Local · Hold");
            Add("adj.hm_r1c1", "设[局部辅] + 按H/S", "Set [Local] + H/S");
            Add("adj.hm_r1c2", "锁定当前位置为锚点；口内微退拉扯+切特感；城墙后纯站桩隔墙输出", "Anchor at spot; micro-kite in choke; stand firm behind walls without running out");
            Add("adj.hm_r1c3", "硬锁6格绳；实线环", "6c hard leash; solid");

            Add("adj.hm_r2c0", "半托管 · 全基地", "Semi · All Base");
            Add("adj.hm_r2c1", "设[半托管]+[全基地]", "[Semi] + [All Base]");
            Add("adj.hm_r2c2", "自动分散至外围建筑撑视野，依托木地刺/弩车向内风筝，哪边受袭就近拦截", "Spread outside outer buildings, kite across Traps/Ballistas, intercept attacks");
            Add("adj.hm_r2c3", "禁入黑雾/恶魔村", "No black-fog/Doom");

            Add("adj.hm_r3c0", "半托管 · 专属防区", "Semi · Sector");
            Add("adj.hm_r3c1", "点[防区]拖拽/Alt+右", "Drag [Sector]/Alt+RMB");
            Add("adj.hm_r3c2", "仅护卫所划圆形防区(12~36格)内的建筑与敌军，适合分矿路口划片值守", "Guard strictly buildings & threats inside circular sector (12-36c)");
            Add("adj.hm_r3c3", "死守本圆不跨区", "Stays inside circle");

            Add("adj.hm_r4c0", "一键消音回撤", "Silent Retreat");
            Add("adj.hm_r4c1", "点底栏 [消音撤]", "Click [Silent Ret.]");
            Add("adj.hm_r4c2", "立即中断开火前摇，全程强制闭嘴纯移动退回主基地安全圈后转入驻防", "Hold all fire immediately and pure-move back to Command Center safety");
            Add("adj.hm_r4c3", "防边退边开枪引怪", "Zero gunfire aggro");

            Add("adj.hm_r5c0", "手操右键 / 进塔", "Manual RMB / Tower");
            Add("adj.hm_r5c1", "右键移动 或 F进塔", "RMB Move or F Tower");
            Add("adj.hm_r5c2", "右键0ms最高优抢占赶路(默认停6s后自动归队)；按F进塔挂起、按V出塔恢复", "RMB preempts immediately (resumes after 6s); F tower suspends, V resumes");
            Add("adj.hm_r5c3", "暂挂为虚线脚环", "Dashed ring while off");

            // Help Tab 1: Unit Behaviors (5x4)
            Add("adj.hu_h0", "兵种类型", "Unit Type");
            Add("adj.hu_h1", "控噪优先 (默认)", "Quiet Discipline (Default)");
            Add("adj.hu_h2", "火力全开 (尸潮/攻坚)", "Loud / Weapons Free");
            Add("adj.hu_h3", "专属微操保护", "Special Micro Guard");

            Add("adj.hu_r0c0", "游侠 (噪音1)", "Ranger (Noise 1)");
            Add("adj.hu_r0c1", "主力静音哨兵：主动外推5格无声清内圈慢尸与抓墙怪", "Silent sentry: pushes 5c out to clear close walkers quietly");
            Add("adj.hu_r0c2", "全速走射风筝，替后排枪兵/狙击拉扯跑尸", "Full-speed kiting & screening for backline");
            Add("adj.hu_r0c3", "残血<55%高频后拉", "<55% HP fast kite");

            Add("adj.hu_r1c0", "士兵 (噪音3)", "Soldier (Noise 3)");
            Add("adj.hu_r1c1", "严控枪声：禁追外圈睡怪，4×4格噪音过高自动停火内退", "Strict noise cap: never chases sleepers; brakes fire on high noise");
            Add("adj.hu_r1c2", "解除枪声刹车，顶在狙击前倾泻火力并切特感", "Unlocks sustained fire in front of snipers");
            Add("adj.hu_r1c3", "近身才微退保阵型", "Short-step pullback");

            Add("adj.hu_r2c0", "狙击手 (噪音10)", "Sniper (Noise 10)");
            Add("adj.hu_r2c1", "控制推进防齐射爆表，进射程优先点杀高危目标", "Paced shots to avoid noise spikes; snipes high-threat foes");
            Add("adj.hu_r2c2", "视野出现胖子/毒液/女妖/巨人秒切最强目标", "Auto-switches TargetStrongest on Chubby/Venom/Harpy/Giant");
            Add("adj.hu_r2c3", "保护1.66s瞄准前摇", "1.66s windup guard");

            Add("adj.hu_r3c0", "死神/泰坦 (500)", "Thanatos/Titan");
            Add("adj.hu_r3c1", "野区零散小怪克制开炮，严防一炮引来半图高达", "Restrains rockets on stray walkers to prevent Mutant pulls");
            Add("adj.hu_r3c2", "彻底解封重火力，朝密集尸群倾泻范围溅射", "Full AOE barrage against dense swarms");
            Add("adj.hu_r3c3", "保护2.46s架炮读条", "2.46s windup guard");

            Add("adj.hu_r4c0", "路西法/变异者", "Lucifer / Mutant");
            Add("adj.hu_r4c1", "不参与外围游走探路，防误踩恶魔村触发暴兵", "Stays off outer scouting to avoid waking Doom Villages");
            Add("adj.hu_r4c2", "顶死在墙后或阵线最前排持续喷火/抗线", "Holds frontline / behind walls to tank & flame");
            Add("adj.hu_r4c3", "禁风筝豁免不卖后排", "Never kites backward");

            // Help Tab 2: Unlimited List & Squad Rules (5x3)
            Add("adj.hr_h0", "列表与编队机制", "Mechanism");
            Add("adj.hr_h1", "设计细节与防乱保护", "Design & Safety Guardrail");
            Add("adj.hr_h2", "快捷操作方式", "Shortcut / Control");

            Add("adj.hr_r0c0", "单行直控不折叠", "1-Row Direct Control");
            Add("adj.hr_r0c1", "每队压为单横行，模式/控噪/防区/收兵/并入全部外露，无二次展开跳动", "All toggles exposed on one compact row with zero accordion jumping");
            Add("adj.hr_r0c2", "左键循环模式；右键秒暂停", "LMB cycle mode; RMB pause");

            Add("adj.hr_r1c0", "动态行高无上限", "Unlimited Squads");
            Add("adj.hr_r1c1", "1~8队按实际行数自适应高度不挡小地图；第9队起锁8行可视窗无限扩展", "1-8 rows auto-size; 9+ squads slice cleanly in an 8-row virtual view");
            Add("adj.hr_r1c2", "列表滚轮滑动或点 [▲/▼]", "Mouse wheel or [▲/▼]");

            Add("adj.hr_r2c0", "顶栏单胶囊极简", "Single Top Capsule");
            Add("adj.hr_r2c1", "单人自动贴左上角(10,10)，多人顺延顶栏；若有分队全灭自动琥珀色提示", "Auto-docks (10,10) in solo & top row in co-op; amber hint on empty squad");
            Add("adj.hr_r2c2", "按 F8 或右键胶囊开关面板", "Press F8 or RMB capsule");

            Add("adj.hr_r3c0", "防幽灵吸兵规则", "Anti-Steal Recruit");
            Add("adj.hr_r3c1", "仅第1支巡防队默认开[收✓]，新建第2+队默认[关]；满上限自动溢出留集结点", "Only 1st squad defaults [On✓], 2nd+ default [Off]; overflow stays at rally");
            Add("adj.hr_r3c2", "底栏 [-][+] 随时调上限", "Use bottom [-][+] for cap");

            Add("adj.hr_r4c0", "防区半径 12~36格", "Sector Size 12-36c");
            Add("adj.hr_r4c1", "支持在战场按住拖拽拉圆，与神经微操模型 36 格线性感知域严格对齐", "Click-drag circle on map, aligned with neural model's 36-cell receptive field");
            Add("adj.hr_r4c2", "按钮右键切三档 / 滚轮±2格", "RMB 3 presets / Wheel ±2c");
        }
    }
}
