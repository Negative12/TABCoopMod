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
        }
    }
}
