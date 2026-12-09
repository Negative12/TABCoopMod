using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABCoopMod.Sync;

namespace TABCoopMod.Core
{
    public static partial class GameBridge
    {
        public sealed class CampaignWorldMapSkipTarget
        {
            public string MissionId;
            public string MissionName;
            public string MissionTypeName;
            public int EmpireReward;
            public int ResearchReward;
            public int HeroPerksReward;
            public DXObject MissionObj;
            public RectangleF IconPixelRect;
        }

        private static MethodInfo _methodCampaignInitWorldMap;
        private static MethodInfo _methodZXCampaignCurrent;
        private static PropertyInfo _propZXCampaignMissions;
        private static PropertyInfo _propOMissionMission;

        private static PropertyInfo _propMissionId;
        private static PropertyInfo _propMissionName;
        private static PropertyInfo _propMissionType;
        private static PropertyInfo _propMissionCurrentState;
        private static PropertyInfo _propMissionEmpireReward;
        private static PropertyInfo _propMissionResearchReward;
        private static PropertyInfo _propMissionHeroPerksReward;
        private static PropertyInfo _propMissionBonusEmpire;
        private static PropertyInfo _propMissionBonusResearch;

        private static PropertyInfo _propMissionStateCompleted;
        private static PropertyInfo _propMissionStateNTimesPlayed;
        private static PropertyInfo _propMissionStateEmpireTaken;
        private static PropertyInfo _propMissionStateResearchTaken;
        private static PropertyInfo _propMissionStateDifficultyType;

        private static PropertyInfo _propCampaignStateAvailableMissions;
        private static PropertyInfo _propCampaignStateDefaultDifficulty;
        private static PropertyInfo _propCampaignStateResearchPoints;
        private static PropertyInfo _propCampaignStateHeroPerksAvailable;
        private static PropertyInfo _propCampaignStateLastMissionId;
        private static PropertyInfo _propCampaignStateFactorProgress;

        private static bool IsCoopReadOnlyClient()
        {
            return CoopSessionManager.IsSessionActive
                && CoopSessionManager.Transport != null
                && !CoopSessionManager.Transport.IsHost;
        }

        private static bool IsMissionTypeSkippableName(string missionTypeName)
        {
            return string.Equals(missionTypeName, "Swarm", StringComparison.Ordinal)
                || string.Equals(missionTypeName, "Tactic", StringComparison.Ordinal);
        }

        private static bool ContainsInt32Token(byte[] il, int token)
        {
            if (il == null || il.Length < 4) return false;
            byte b0 = (byte)(token & 0xFF);
            byte b1 = (byte)((token >> 8) & 0xFF);
            byte b2 = (byte)((token >> 16) & 0xFF);
            byte b3 = (byte)((token >> 24) & 0xFF);
            for (int i = 0; i <= il.Length - 4; i++)
            {
                if (il[i] == b0 && il[i + 1] == b1 && il[i + 2] == b2 && il[i + 3] == b3)
                    return true;
            }
            return false;
        }

        private static MethodInfo ResolveCampaignInitWorldMapMethod(Type typeSysCampaign)
        {
            const BindingFlags Inst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            MethodInfo byName = typeSysCampaign.GetMethod(
                ObfuscatedSymbols.Method_CampaignSys_InitWorldMap,
                Inst,
                null,
                Type.EmptyTypes,
                null);
            if (byName != null && byName.ReturnType == typeof(void))
                return byName;

            if (_fieldCampaignWorldMapObj == null || _fieldCampaignMissionObjList == null || _fieldCampaignHudStripObj == null)
                return null;

            int tokenWorldMap = _fieldCampaignWorldMapObj.MetadataToken;
            int tokenMissionList = _fieldCampaignMissionObjList.MetadataToken;
            int tokenHudStrip = _fieldCampaignHudStripObj.MetadataToken;
            foreach (MethodInfo m in typeSysCampaign.GetMethods(Inst))
            {
                if (m.IsSpecialName || m.ReturnType != typeof(void) || m.GetParameters().Length != 0)
                    continue;
                byte[] il;
                try { il = m.GetMethodBody()?.GetILAsByteArray(); }
                catch { continue; }
                if (il == null || il.Length < 12) continue;
                if (ContainsInt32Token(il, tokenWorldMap)
                    && ContainsInt32Token(il, tokenMissionList)
                    && ContainsInt32Token(il, tokenHudStrip))
                {
                    return m;
                }
            }
            return null;
        }

        internal static void ResolveAndCheckCampaignSkipBindings(Action<object, string> check)
        {
            const BindingFlags PubInst = BindingFlags.Public | BindingFlags.Instance;

            _methodCampaignInitWorldMap = TypeZXSystemCampaign != null
                ? ResolveCampaignInitWorldMapMethod(TypeZXSystemCampaign)
                : null;

            Type tOMission = _fieldCampaignMissionObjList?.FieldType.IsGenericType == true
                ? _fieldCampaignMissionObjList.FieldType.GetGenericArguments()[0]
                : null;
            _propOMissionMission = tOMission?.GetProperty("Mission", PubInst);

            Type tCampaign = GameAssembly?.GetType("ZX.ZXCampaign");
            _methodZXCampaignCurrent = tCampaign != null
                ? (AccessTools.Method(tCampaign, ObfuscatedSymbols.Method_GetCurrentSingleton, Type.EmptyTypes)
                   ?? AccessTools.Property(tCampaign, "Current")?.GetGetMethod(true))
                : null;
            _propZXCampaignMissions = tCampaign?.GetProperty("Missions", PubInst);

            Type tMission = GameAssembly?.GetType("ZX.ZXMission");
            if (tMission != null)
            {
                _propMissionId = tMission.GetProperty("ID", PubInst);
                _propMissionName = tMission.GetProperty("Name", PubInst);
                _propMissionType = tMission.GetProperty("MissionType", PubInst);
                _propMissionCurrentState = tMission.GetProperty("CurrentState", PubInst);
                _propMissionEmpireReward = tMission.GetProperty("EmpirePointsReward", PubInst);
                _propMissionResearchReward = tMission.GetProperty("ResearchPointsReward", PubInst);
                _propMissionHeroPerksReward = tMission.GetProperty("HeroPerksPointsReward", PubInst);
                _propMissionBonusEmpire = tMission.GetProperty("BonusItemsPointsEmpire", PubInst);
                _propMissionBonusResearch = tMission.GetProperty("BonusItemsPointsResearch", PubInst);
            }

            Type tMissionState = _propMissionCurrentState?.PropertyType;
            if (tMissionState != null)
            {
                _propMissionStateCompleted = tMissionState.GetProperty("Completed", PubInst);
                _propMissionStateNTimesPlayed = tMissionState.GetProperty("NTimesPlayed", PubInst);
                _propMissionStateEmpireTaken = tMissionState.GetProperty("EmpirePointsTaken", PubInst);
                _propMissionStateResearchTaken = tMissionState.GetProperty("ResearchPointsTaken", PubInst);
                _propMissionStateDifficultyType = tMissionState.GetProperty("DifficultyType", PubInst);
            }

            if (TypeZXCampaignState != null)
            {
                _propCampaignStateAvailableMissions = TypeZXCampaignState.GetProperty("AvailableMissions", PubInst);
                _propCampaignStateDefaultDifficulty = TypeZXCampaignState.GetProperty("DefaultDifficultyType", PubInst);
                _propCampaignStateResearchPoints = TypeZXCampaignState.GetProperty("ResearchPoints", PubInst);
                _propCampaignStateHeroPerksAvailable = TypeZXCampaignState.GetProperty("HeroPerksAvailable", PubInst);
                _propCampaignStateLastMissionId = TypeZXCampaignState.GetProperty("IDLastMissionPlayed", PubInst);
                _propCampaignStateFactorProgress = TypeZXCampaignState.GetProperty("FactorProgressCompletion", PubInst);
            }

            check(_methodCampaignInitWorldMap, "ZXSystemCampaign.InitWorldMap");
            check(_propOMissionMission, "OMission.Mission");
            check(_methodZXCampaignCurrent, "ZXCampaign.Current");
            check(_propZXCampaignMissions, "ZXCampaign.Missions");
            check(_propMissionCurrentState, "ZXMission.CurrentState");
            check(_propMissionStateCompleted, "ZXMissionState.Completed");
            check(_propCampaignStateAvailableMissions, "ZXCampaignState.AvailableMissions");
        }

        private static object GetCurrentCampaignObject()
        {
            try
            {
                return _methodZXCampaignCurrent?.Invoke(null, null);
            }
            catch
            {
                return null;
            }
        }

        private static HashSet<string> BuildPlayableMissionIdSet(object campaignState)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (campaignState == null || _propCampaignStateAvailableMissions == null || _propMissionId == null)
                return ids;

            try
            {
                if (_propCampaignStateAvailableMissions.GetValue(campaignState) is IEnumerable avail)
                {
                    foreach (object m in avail)
                    {
                        if (m == null) continue;
                        string id = _propMissionId.GetValue(m) as string;
                        if (!string.IsNullOrEmpty(id))
                            ids.Add(id);
                    }
                }
            }
            catch { }
            return ids;
        }

        internal static void PopulateCampaignMissionSummaryFields(
            object mission,
            HashSet<string> playableMissionIds,
            bool hasCampaignState,
            Dictionary<string, object> entry)
        {
            if (mission == null || entry == null) return;

            string id = _propMissionId?.GetValue(mission) as string ?? string.Empty;
            string mt = _propMissionType?.GetValue(mission)?.ToString() ?? string.Empty;
            int empireReward = Convert.ToInt32(_propMissionEmpireReward?.GetValue(mission) ?? 0);
            int researchReward = Convert.ToInt32(_propMissionResearchReward?.GetValue(mission) ?? 0);
            int heroPerksReward = Convert.ToInt32(_propMissionHeroPerksReward?.GetValue(mission) ?? 0);
            int bonusEmpire = Convert.ToInt32(_propMissionBonusEmpire?.GetValue(mission) ?? 0);
            int bonusResearch = Convert.ToInt32(_propMissionBonusResearch?.GetValue(mission) ?? 0);

            bool completed = false;
            if (hasCampaignState && _propMissionCurrentState != null && _propMissionStateCompleted != null)
            {
                try
                {
                    object ms = _propMissionCurrentState.GetValue(mission);
                    if (ms != null)
                        completed = Convert.ToBoolean(_propMissionStateCompleted.GetValue(ms));
                }
                catch { }
            }

            bool playable = hasCampaignState && playableMissionIds != null && playableMissionIds.Contains(id);
            bool skippable = playable && !completed && IsMissionTypeSkippableName(mt) && !IsCoopReadOnlyClient();

            entry["completed"] = completed;
            entry["playable"] = playable;
            entry["skippable"] = skippable;
            entry["empireReward"] = empireReward;
            entry["researchReward"] = researchReward;
            entry["heroPerksReward"] = heroPerksReward;
            entry["bonusEmpire"] = bonusEmpire;
            entry["bonusResearch"] = bonusResearch;
        }

        private static bool IsMissionUnlockedInState(object cs, object targetMission, string missionId, HashSet<string> cachedPlayable = null)
        {
            if (cs == null || targetMission == null) return false;
            if (cachedPlayable != null)
                return !string.IsNullOrEmpty(missionId) && cachedPlayable.Contains(missionId);

            if (_propCampaignStateAvailableMissions?.GetValue(cs) is IEnumerable avail)
            {
                foreach (object m in avail)
                {
                    if (m == null) continue;
                    if (ReferenceEquals(m, targetMission))
                        return true;
                    string id = _propMissionId?.GetValue(m) as string;
                    if (!string.IsNullOrEmpty(missionId) && string.Equals(id, missionId, StringComparison.Ordinal))
                        return true;
                }
            }
            return false;
        }

        private static bool HasAnyOtherIncompleteTacticMission(object campaign, object skippedMission, string skippedId)
        {
            if (campaign == null || _propZXCampaignMissions == null || _propMissionType == null || _propMissionCurrentState == null || _propMissionStateCompleted == null)
                return false;

            if (!(_propZXCampaignMissions.GetValue(campaign) is IEnumerable missions))
                return false;

            foreach (object m in missions)
            {
                if (m == null || ReferenceEquals(m, skippedMission)) continue;
                string id = _propMissionId?.GetValue(m) as string;
                if (!string.IsNullOrEmpty(skippedId) && string.Equals(id, skippedId, StringComparison.Ordinal))
                    continue;
                string mt = _propMissionType.GetValue(m)?.ToString();
                if (!string.Equals(mt, "Tactic", StringComparison.Ordinal))
                    continue;
                object ms = _propMissionCurrentState.GetValue(m);
                if (ms != null && !Convert.ToBoolean(_propMissionStateCompleted.GetValue(ms)))
                    return true;
            }
            return false;
        }

        public static bool CanSkipCampaignMission(
            object mission,
            out string missionId,
            bool allowReadOnlyReplay = false,
            HashSet<string> cachedPlayable = null)
        {
            missionId = string.Empty;
            if (mission == null) return false;
            if (!allowReadOnlyReplay && IsCoopReadOnlyClient()) return false;

            object cs = CurrentCampaignStateObject;
            if (cs == null) return false;

            string mt = _propMissionType?.GetValue(mission)?.ToString();
            if (!IsMissionTypeSkippableName(mt)) return false;

            missionId = _propMissionId?.GetValue(mission) as string ?? string.Empty;
            if (string.IsNullOrEmpty(missionId)) return false;

            object ms = _propMissionCurrentState?.GetValue(mission);
            if (ms == null || _propMissionStateCompleted == null) return false;
            if (Convert.ToBoolean(_propMissionStateCompleted.GetValue(ms)))
                return false;

            return IsMissionUnlockedInState(cs, mission, missionId, cachedPlayable);
        }

        public static bool TryGetCampaignMissionRewardSummary(
            string missionId,
            out string missionName,
            out string missionTypeName,
            out int totalEmpirePoints,
            out int totalResearchPoints,
            out int effectiveHeroPerks)
        {
            missionName = string.Empty;
            missionTypeName = string.Empty;
            totalEmpirePoints = 0;
            totalResearchPoints = 0;
            effectiveHeroPerks = 0;

            object campaign = GetCurrentCampaignObject();
            object mission = FindMissionInCampaign(campaign, missionId);
            if (mission == null) return false;

            ReadMissionRewards(campaign, mission, out missionName, out missionTypeName,
                out totalEmpirePoints, out totalResearchPoints, out effectiveHeroPerks,
                out _, out _);
            return true;
        }

        private static object FindMissionInCampaign(object campaign, string missionId)
        {
            if (campaign == null || string.IsNullOrEmpty(missionId) || _propZXCampaignMissions == null || _propMissionId == null)
                return null;
            if (!(_propZXCampaignMissions.GetValue(campaign) is IEnumerable missions))
                return null;
            foreach (object m in missions)
            {
                if (m == null) continue;
                string id = _propMissionId.GetValue(m) as string;
                if (string.Equals(id, missionId, StringComparison.Ordinal))
                    return m;
            }
            return null;
        }

        private static string FormatMissionDisplayName(string missionId, string rawName, string missionTypeName)
        {
            bool chs = IsGameLanguageChinese();
            bool isRawKey = string.IsNullOrWhiteSpace(rawName)
                || rawName.EndsWith(".Name", StringComparison.OrdinalIgnoreCase);

            if (string.Equals(missionTypeName, "Swarm", StringComparison.Ordinal) && isRawKey)
                return chs ? $"游荡尸群 ({missionId})" : $"Infected Swarm ({missionId})";

            return isRawKey ? (missionId ?? string.Empty) : rawName;
        }

        private static void ReadMissionRewards(
            object campaign,
            object mission,
            out string missionName,
            out string missionTypeName,
            out int totalEmpire,
            out int totalResearch,
            out int effectiveHeroPerks,
            out int bonusEmpire,
            out int bonusResearch)
        {
            string missionId = _propMissionId?.GetValue(mission) as string ?? string.Empty;
            string rawName = _propMissionName?.GetValue(mission) as string ?? missionId;
            missionTypeName = _propMissionType?.GetValue(mission)?.ToString() ?? string.Empty;
            missionName = FormatMissionDisplayName(missionId, rawName, missionTypeName);
            int baseEmp = Convert.ToInt32(_propMissionEmpireReward?.GetValue(mission) ?? 0);
            int baseRes = Convert.ToInt32(_propMissionResearchReward?.GetValue(mission) ?? 0);
            int rawPerks = Convert.ToInt32(_propMissionHeroPerksReward?.GetValue(mission) ?? 0);
            bonusEmpire = Convert.ToInt32(_propMissionBonusEmpire?.GetValue(mission) ?? 0);
            bonusResearch = Convert.ToInt32(_propMissionBonusResearch?.GetValue(mission) ?? 0);

            totalEmpire = baseEmp + bonusEmpire;
            totalResearch = baseRes + bonusResearch;
            // Matches ZXCampaignState completion check: hero perks are awarded when another Tactic mission remains unfinished.
            effectiveHeroPerks = rawPerks > 0 && HasAnyOtherIncompleteTacticMission(campaign, mission, missionId)
                ? rawPerks
                : 0;
        }

        public static string FormatCampaignSkipRewardsSummary(
            int totalEmpirePoints,
            int totalResearchPoints,
            int effectiveHeroPerks,
            bool chinese)
        {
            var parts = new List<string>(3);
            if (totalEmpirePoints > 0)
                parts.Add(chinese ? $"帝国点数 +{totalEmpirePoints}" : $"Empire +{totalEmpirePoints}");
            if (totalResearchPoints > 0)
                parts.Add(chinese ? $"科技点数 +{totalResearchPoints}" : $"Research +{totalResearchPoints}");
            if (effectiveHeroPerks > 0)
                parts.Add(chinese ? $"英雄技能点 +{effectiveHeroPerks}" : $"Hero Points +{effectiveHeroPerks}");

            if (parts.Count == 0)
                return chinese ? "解锁后续关卡路径" : "Unlock downstream missions";
            return string.Join(chinese ? "、" : ", ", parts);
        }

        public static List<CampaignWorldMapSkipTarget> GetCampaignWorldMapSkipTargets(
            out RectangleF viewportPxRect,
            out bool isMapBusy)
        {
            viewportPxRect = RectangleF.Empty;
            isMapBusy = false;
            var targets = new List<CampaignWorldMapSkipTarget>();

            if (!IsInCampaignHub || GetCampaignHubSection() != 0)
                return targets;
            if (DXModalScreen.IsInModal || CampaignHubSyncManager.HostInCutscene || IsCoopReadOnlyClient())
                return targets;

            var hub = CampaignHubInstance;
            object cs = CurrentCampaignStateObject;
            object campaign = GetCurrentCampaignObject();
            if (hub == null || cs == null || campaign == null)
                return targets;

            DXObject worldMap = _fieldCampaignWorldMapObj?.GetValue(hub) as DXObject;
            DXObject hudStrip = _fieldCampaignHudStripObj?.GetValue(hub) as DXObject;
            if (worldMap == null || !worldMap.Visible || worldMap.Parent == null)
                return targets;

            bool inputEnabled = _fieldCampaignInputEnabled == null || Convert.ToBoolean(_fieldCampaignInputEnabled.GetValue(hub));
            if (!inputEnabled || worldMap.IsAnimating)
            {
                isMapBusy = true;
                return targets;
            }

            DXObject clipViewport = hudStrip?.Parent ?? worldMap.Parent;
            if (clipViewport == null || clipViewport.Scene == null)
                return targets;

            try
            {
                viewportPxRect = clipViewport.ObjectAreaToPixelArea(clipViewport.InnerArea, false);
            }
            catch
            {
                return targets;
            }
            if (viewportPxRect.Width < 16f || viewportPxRect.Height < 16f)
                return targets;

            IList missions = _fieldCampaignMissionObjList?.GetValue(hub) as IList;
            if (missions == null || missions.Count == 0)
                return targets;

            HashSet<string> playable = BuildPlayableMissionIdSet(cs);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < missions.Count; i++)
            {
                if (!(missions[i] is DXObject oMission)) continue;
                // Rebuilding the world map appends to _Missions; skip detached legacy instances.
                if (!ReferenceEquals(oMission.Parent, worldMap)) continue;
                if (!oMission.Visible || oMission.Opacity < 0.5f) continue;

                object zm = _propOMissionMission?.GetValue(oMission);
                if (!CanSkipCampaignMission(zm, out string mid, allowReadOnlyReplay: false, cachedPlayable: playable))
                    continue;
                if (!seenIds.Add(mid))
                    continue;

                RectangleF iconPxRect;
                try
                {
                    iconPxRect = oMission.ObjectAreaToPixelArea(oMission.InnerArea, false);
                }
                catch
                {
                    continue;
                }
                if (iconPxRect.Width < 2f || iconPxRect.Height < 2f)
                    continue;

                ReadMissionRewards(campaign, zm, out string mName, out string mtName,
                    out int totalEmp, out int totalRes, out int effPerks, out _, out _);

                targets.Add(new CampaignWorldMapSkipTarget
                {
                    MissionId = mid,
                    MissionName = mName,
                    MissionTypeName = mtName,
                    EmpireReward = totalEmp,
                    ResearchReward = totalRes,
                    HeroPerksReward = effPerks,
                    MissionObj = oMission,
                    IconPixelRect = iconPxRect
                });
            }

            return targets;
        }

        public static bool TryShowSkipCampaignMissionConfirm(string missionId)
        {
            if (string.IsNullOrEmpty(missionId) || !IsInCampaignHub || IsCoopReadOnlyClient())
                return false;

            object campaign = GetCurrentCampaignObject();
            object mission = FindMissionInCampaign(campaign, missionId);
            if (!CanSkipCampaignMission(mission, out _))
                return false;

            ReadMissionRewards(campaign, mission, out string missionName, out string mtName,
                out int totalEmp, out int totalRes, out int effPerks, out _, out _);

            bool chs = IsGameLanguageChinese();
            string typeLabel = chs
                ? (string.Equals(mtName, "Swarm", StringComparison.Ordinal) ? "游荡尸群关" : "英雄战术关")
                : (string.Equals(mtName, "Swarm", StringComparison.Ordinal) ? "Swarm Mission" : "Hero Tactic Mission");
            string rewardsSummary = FormatCampaignSkipRewardsSummary(totalEmp, totalRes, effPerks, chs);

            string title = chs ? "跳过关卡" : "Skip Mission";
            string msg = chs
                ? $"确定跳过「{missionName}」（{typeLabel}）并直接视作已完成吗？\n\n完成奖励：{rewardsSummary}\n跳过后将自动解锁后续关卡与路线。"
                : $"Skip \"{missionName}\" ({typeLabel}) and mark it as completed?\n\nCompletion rewards: {rewardsSummary}\nDownstream missions and paths will unlock automatically.";

            return ShowYesNoMessageBox(
                title,
                msg,
                () => SkipCampaignMission(missionId, refreshUi: true),
                null) != null;
        }

        public static bool SkipCampaignMission(string missionId, bool refreshUi = true)
        {
            return ApplyCampaignMissionSkipCore(missionId, refreshUi, allowRemoteReplay: false);
        }

        internal static bool ApplyRemoteSkipCampaignMission(string missionId)
        {
            return ApplyCampaignMissionSkipCore(missionId, refreshUi: true, allowRemoteReplay: true);
        }

        private static bool ApplyCampaignMissionSkipCore(string missionId, bool refreshUi, bool allowRemoteReplay)
        {
            try
            {
                if (string.IsNullOrEmpty(missionId))
                    return false;
                if (!allowRemoteReplay && IsCoopReadOnlyClient())
                    return false;

                object cs = CurrentCampaignStateObject;
                object campaign = GetCurrentCampaignObject();
                object mission = FindMissionInCampaign(campaign, missionId);
                if (cs == null || campaign == null || mission == null)
                    return false;

                if (!CanSkipCampaignMission(mission, out _, allowReadOnlyReplay: allowRemoteReplay))
                    return false;

                object ms = _propMissionCurrentState?.GetValue(mission);
                if (ms == null || _propMissionStateCompleted == null)
                    return false;

                ReadMissionRewards(campaign, mission, out string missionName, out string mtName,
                    out int totalEmp, out int totalRes, out int effPerks,
                    out int bonusEmp, out int bonusRes);

                if (_propMissionStateDifficultyType != null && _propCampaignStateDefaultDifficulty != null)
                    _propMissionStateDifficultyType.SetValue(ms, _propCampaignStateDefaultDifficulty.GetValue(cs));
                if (_propMissionStateNTimesPlayed != null)
                {
                    int nPlayed = Math.Max(1, Convert.ToInt32(_propMissionStateNTimesPlayed.GetValue(ms) ?? 0));
                    _propMissionStateNTimesPlayed.SetValue(ms, nPlayed);
                }
                _propMissionStateEmpireTaken?.SetValue(ms, bonusEmp);
                _propMissionStateResearchTaken?.SetValue(ms, bonusRes);
                _propMissionStateCompleted.SetValue(ms, true);

                if (_propCampaignStateEmpirePoints != null && totalEmp != 0)
                {
                    int curEmp = Convert.ToInt32(_propCampaignStateEmpirePoints.GetValue(cs) ?? 0);
                    _propCampaignStateEmpirePoints.SetValue(cs, curEmp + totalEmp);
                }
                if (_propCampaignStateResearchPoints != null && totalRes != 0)
                {
                    int curRes = Convert.ToInt32(_propCampaignStateResearchPoints.GetValue(cs) ?? 0);
                    _propCampaignStateResearchPoints.SetValue(cs, curRes + totalRes);
                }
                if (_propCampaignStateHeroPerksAvailable != null && effPerks > 0)
                {
                    int curPerks = Convert.ToInt32(_propCampaignStateHeroPerksAvailable.GetValue(cs) ?? 0);
                    _propCampaignStateHeroPerksAvailable.SetValue(cs, curPerks + effPerks);
                }

                _methodCampaignStateUnlockRefresh?.Invoke(cs, null);
                _methodCampaignStateEntitiesRefresh?.Invoke(cs, null);
                _propCampaignStateLastMissionId?.SetValue(cs, missionId);

                if (refreshUi && IsInCampaignHub)
                    RefreshCampaignWorldMapAndHudAfterSkip(CampaignHubInstance, cs);

                ModLogger.Info(
                    $"[GameBridge] Skipped campaign mission '{missionId}' ({missionName}, {mtName}) " +
                    $"[remoteReplay={allowRemoteReplay}]: +{totalEmp} EP, +{totalRes} RP, +{effPerks} Perks.");

                if (!allowRemoteReplay
                    && CoopSessionManager.IsSessionActive
                    && CoopSessionManager.Transport != null
                    && CoopSessionManager.Transport.IsHost)
                {
                    CampaignHubSyncManager.NotifyHostMissionSkipped(missionId);
                }

                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Error($"[GameBridge] SkipCampaignMission('{missionId}') failed", ex);
                return false;
            }
        }

        private static void RefreshCampaignWorldMapAndHudAfterSkip(DXSystem hub, object cs)
        {
            if (hub == null || cs == null) return;

            try
            {
                DXObject hudStrip = _fieldCampaignHudStripObj?.GetValue(hub) as DXObject;
                DXObject prevContainer = (_fieldCampaignWorldMapObj?.GetValue(hub) as DXObject)?.Parent;
                IList missionObjs = _fieldCampaignMissionObjList?.GetValue(hub) as IList;
                missionObjs?.Clear();

                _methodCampaignInitWorldMap?.Invoke(hub, null);

                DXObject newContainer = (_fieldCampaignWorldMapObj?.GetValue(hub) as DXObject)?.Parent;
                if (prevContainer != null
                    && !ReferenceEquals(prevContainer, newContainer)
                    && !prevContainer.Children.Any()
                    && hudStrip != null
                    && ReferenceEquals(prevContainer.Parent, hudStrip))
                {
                    prevContainer.RemoveFromParent();
                }

                // Keep section transform synchronized if the hub is currently viewing Missions (0).
                if (GetCampaignHubSection() != 0 && newContainer != null)
                    newContainer.X = 0f;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] RefreshCampaignWorldMap InitWorldMap failed: {ex.Message}");
            }

            try
            {
                float factor = _propCampaignStateFactorProgress != null
                    ? Convert.ToSingle(_propCampaignStateFactorProgress.GetValue(cs) ?? 0f)
                    : 0f;
                int pct = (int)Math.Round(factor * 100f);

                if (_fieldCampaignRootHudObj?.GetValue(hub) is DXObject rootHud)
                {
                    foreach (DXObject child in rootHud.Children)
                    {
                        if (child == null) continue;
                        if (string.Equals(child.GetType().Name, "OMeter", StringComparison.Ordinal))
                        {
                            child.GetType().GetProperty("FactorValue", BindingFlags.Public | BindingFlags.Instance)
                                ?.SetValue(child, factor);
                        }
                        else if (child is DXTextObject txt && IsProgressPercentText(txt.Text))
                        {
                            string formatted = pct + " %";
                            if (!string.Equals(txt.Text, formatted, StringComparison.Ordinal))
                                txt.Text = formatted;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] RefreshCampaignProgressHud failed: {ex.Message}");
            }

            try
            {
                _methodCampaignRefreshHeroPerks?.Invoke(hub, null);
            }
            catch { }
        }

        private static bool IsProgressPercentText(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string t = text.Trim();
            if (!t.EndsWith("%", StringComparison.Ordinal)) return false;
            string numPart = t.Substring(0, t.Length - 1).Trim();
            return numPart.Length > 0 && int.TryParse(numPart, out _);
        }

        public static bool TryAttachCampaignSkipTooltip(DXObject target, string missionId, string missionName, string mtName, int emp, int res, int perks)
        {
            if (target == null || TypeZXHelp == null) return false;
            try
            {
                object help = Activator.CreateInstance(TypeZXHelp);
                if (help == null) return false;

                bool chs = IsGameLanguageChinese();
                string title = chs ? $"跳过关卡：{missionName}" : $"Skip Mission: {missionName}";
                string typeDesc = chs
                    ? (string.Equals(mtName, "Swarm", StringComparison.Ordinal) ? "游荡尸群关卡" : "英雄战术关卡")
                    : (string.Equals(mtName, "Swarm", StringComparison.Ordinal) ? "Swarm Mission" : "Hero Tactic Mission");
                string rewards = FormatCampaignSkipRewardsSummary(emp, res, perks, chs);
                string desc = chs
                    ? $"{typeDesc}\n点击直接视作已完成并领取奖励：\n{rewards}"
                    : $"{typeDesc}\nClick to mark completed and claim:\n{rewards}";

                PropertyInfo pTitle = TypeZXHelp.GetProperty("Title", BindingFlags.Public | BindingFlags.Instance);
                PropertyInfo pDesc = TypeZXHelp.GetProperty("Description", BindingFlags.Public | BindingFlags.Instance);
                pTitle?.SetValue(help, title);
                pDesc?.SetValue(help, desc);
                target.Tag = help;
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static void SeedTestCompletedMissionsForTestHub(object cs, string completedMissionIdsCsv)
        {
            if (cs == null || string.IsNullOrWhiteSpace(completedMissionIdsCsv))
                return;

            try
            {
                object campaign = GetCurrentCampaignObject();
                if (campaign == null || _propZXCampaignMissions == null) return;

                var discovered = TypeZXCampaignState?.GetProperty("IDMissionsDiscoveredOnWorldMap", BindingFlags.Public | BindingFlags.Instance)
                    ?.GetValue(cs) as IList;

                if (string.Equals(completedMissionIdsCsv.Trim(), "prereqs_swarm_tactic", StringComparison.OrdinalIgnoreCase))
                {
                    // Auto-complete Special hub nodes (e.g. Imperial Capital "IC") first, just like ZXSystemCampaign.InitWorldMap does.
                    if (_propZXCampaignMissions.GetValue(campaign) is IEnumerable allMissions)
                    {
                        foreach (object m in allMissions)
                        {
                            if (m == null) continue;
                            string mt = _propMissionType?.GetValue(m)?.ToString() ?? string.Empty;
                            if (!string.Equals(mt, "Special", StringComparison.Ordinal)) continue;
                            object ms = _propMissionCurrentState?.GetValue(m);
                            if (ms != null && _propMissionStateCompleted != null && !Convert.ToBoolean(_propMissionStateCompleted.GetValue(ms)))
                            {
                                _propMissionStateCompleted.SetValue(ms, true);
                                string sid = _propMissionId?.GetValue(m) as string;
                                if (!string.IsNullOrEmpty(sid) && discovered != null && !discovered.Contains(sid))
                                    discovered.Add(sid);
                            }
                        }
                    }

                    for (int iter = 0; iter < 12; iter++)
                    {
                        _methodCampaignStateUnlockRefresh?.Invoke(cs, null);
                        if (!(_propCampaignStateAvailableMissions?.GetValue(cs) is IEnumerable avail))
                            break;

                        bool hasSwarm = false;
                        bool hasTactic = false;
                        object firstColony = null;
                        foreach (object m in avail)
                        {
                            if (m == null) continue;
                            string mt = _propMissionType?.GetValue(m)?.ToString() ?? string.Empty;
                            if (string.Equals(mt, "Swarm", StringComparison.Ordinal)) hasSwarm = true;
                            else if (string.Equals(mt, "Tactic", StringComparison.Ordinal)) hasTactic = true;
                            else if (firstColony == null && string.Equals(mt, "Colony", StringComparison.Ordinal)) firstColony = m;
                        }

                        if (hasSwarm && hasTactic)
                            break;
                        if (firstColony == null)
                            break;

                        object ms = _propMissionCurrentState?.GetValue(firstColony);
                        if (ms == null || _propMissionStateCompleted == null)
                            break;
                        _propMissionStateCompleted.SetValue(ms, true);
                        string cid = _propMissionId?.GetValue(firstColony) as string;
                        if (!string.IsNullOrEmpty(cid) && discovered != null && !discovered.Contains(cid))
                            discovered.Add(cid);
                    }
                    return;
                }

                string[] parts = completedMissionIdsCsv.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++)
                {
                    string mid = parts[i].Trim();
                    if (string.IsNullOrEmpty(mid)) continue;
                    object m = FindMissionInCampaign(campaign, mid);
                    object ms = m != null ? _propMissionCurrentState?.GetValue(m) : null;
                    if (ms != null && _propMissionStateCompleted != null)
                    {
                        _propMissionStateCompleted.SetValue(ms, true);
                        if (discovered != null && !discovered.Contains(mid))
                            discovered.Add(mid);
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] SeedTestCompletedMissionsForTestHub failed: {ex.Message}");
            }
        }
    }
}
