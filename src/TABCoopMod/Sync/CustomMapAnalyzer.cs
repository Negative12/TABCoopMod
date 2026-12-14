using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;

namespace TABCoopMod.Sync
{
    public enum CustomChoiceMode : byte
    {
        SharedVote = 0,
        PerPlayer = 1
    }

    public sealed class CustomMapProfile
    {
        public ulong LevelNumericId;
        public Guid ProjectGuid;
        public string Title = string.Empty;
        public bool ForceRandomGeneration;
        public int Difficulty = 100;
        public int InfectedPopulation = 100;
        public bool Is50DaysChallenge;
        public bool AllowMultiFactionRandomGen;
        public bool ForceMultiFaction;
        public bool HasHandCraftedMultiFactionPlaceholders;
        public bool HasExplicitAllowMultiFaction;
        public bool ExplicitAllowMultiFaction;
        public MultiFactionSpawnMode? ForceSpawnMode;
        public int StartGridMobilityTier = -1; // -1 = auto from tau, 0/1/2 = explicit override
        public float? GoalColonistsScaleOverride;
        public float? WaveScale2POverride;
        public float? WaveScale3POverride;
        public float Tau = 1.0f;      // EndTimeHours / 2400h clamped to [0.35, 1.50]
        public float BetaGift = 0.0f; // Expected pre-final gift value ratio [0, 1]
        public int EndTimeHours = 2400;
        public Dictionary<string, string> ConfigComments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Static AST &amp; metadata analyzer for Custom Levels (.TABLevel) and Author SDK v1 declarations.
    /// Automatically classifies ChooseOption/Random branches into PerPlayer vs SharedVote,
    /// determines Multi-Faction eligibility, extracts (tau, beta_gift) balance parameters,
    /// and hosts KnownCustomMapOverrides (such as Workshop 1559552741 "The 50 Days Challenge").
    /// </summary>
    public static class CustomMapAnalyzer
    {
        public const ulong FiftyDaysLevelNumericId = 2163367970851403214UL;

        private static readonly object _sync = new object();
        private static readonly Regex _rxBorderGenToken = new Regex(@"^\s*(?:N|S|E|W|&|\||\(|\)|\s)+\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex _rxVarAssign = new Regex(@"(?:^|[;\s])([A-Za-z][A-Za-z0-9]*)\s*(?:\+|-)?=", RegexOptions.Compiled);

        private static readonly ConditionalWeakTable<object, object> _scaledEventLists = new ConditionalWeakTable<object, object>();
        private static readonly ConditionalWeakTable<object, object> _processedHandCraftedLevels = new ConditionalWeakTable<object, object>();

        public static CustomMapProfile ActiveProfile { get; private set; }
        public static bool IsActive50DaysChallenge => ActiveProfile != null && ActiveProfile.Is50DaysChallenge;

        public static void Reset()
        {
            lock (_sync)
            {
                ActiveProfile = null;
            }
        }

        public static void SetActiveProfile(CustomMapProfile profile)
        {
            lock (_sync)
            {
                ActiveProfile = profile;
            }
        }

        /// <summary>
        /// Analyzes a loaded ZXModFileCustomLevel (or live DXLevel + ZXLevelExtension) and stores it as ActiveProfile.
        /// </summary>
        public static CustomMapProfile AnalyzeLoadedCustomLevel(object modFileCustomLevel)
        {
            if (modFileCustomLevel == null) return null;
            GameBridge.ReadModFileCustomLevelMeta(
                modFileCustomLevel,
                out DXLevel level,
                out int difficulty,
                out int infectedPop,
                out Guid projGuid);
            if (level == null) return null;

            object ext = GameBridge.GetLevelExtension(level);
            if (ext == null) return null;

            string title = AccessTools.Property(GameBridge.TypeZXModFile, "ProjectName")?.GetValue(modFileCustomLevel, null) as string ?? string.Empty;
            var profile = AnalyzeLevelAndExtension(
                level,
                ext,
                projGuid,
                title,
                difficulty,
                infectedPop);
            SetActiveProfile(profile);
            return profile;
        }

        public static CustomMapProfile AnalyzeLevelAndExtension(
            DXLevel level,
            object levelExtension,
            Guid projGuid,
            string title,
            int difficulty,
            int infectedPop)
        {
            var profile = new CustomMapProfile
            {
                LevelNumericId = level != null ? level.ID : 0UL,
                ProjectGuid = projGuid,
                Title = title ?? string.Empty,
                ForceRandomGeneration = GameBridge.IsForceRandomGeneration(levelExtension),
                Difficulty = difficulty,
                InfectedPopulation = infectedPop
            };

            profile.Is50DaysChallenge = profile.LevelNumericId == FiftyDaysLevelNumericId
                || profile.Title.IndexOf("50 Days", StringComparison.OrdinalIgnoreCase) >= 0
                || profile.Title.IndexOf("50日", StringComparison.OrdinalIgnoreCase) >= 0;

            // Parse TABCoopConfig from UserVariables.CommentsText
            IList userVars = GameBridge.GetExtensionUserVariables(levelExtension);
            if (userVars != null)
            {
                for (int i = 0; i < userVars.Count; i++)
                {
                    GameBridge.ReadUserVariable(userVars[i], out string uvName, out _, out string comments);
                    if (string.Equals(uvName, "TABCoopConfig", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(comments))
                    {
                        profile.ConfigComments = ParseTabCoopConfigComments(comments);
                        ApplyConfigOverrides(profile, profile.ConfigComments);
                    }
                }
            }

            // Detect hand-crafted Multi-Faction placeholders (TABCOOP_CC_P2 / TABCOOP_CC_P3)
            if (!profile.ForceRandomGeneration && level?.Entities != null)
            {
                foreach (DXEntity ent in level.Entities)
                {
                    string nameId = GameBridge.GetEntityNameId(ent);
                    if (string.Equals(nameId, "TABCOOP_CC_P2", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(nameId, "TABCOOP_CC_P3", StringComparison.OrdinalIgnoreCase))
                    {
                        profile.HasHandCraftedMultiFactionPlaceholders = true;
                        break;
                    }
                }
            }

            // Inspect scripts and events for StringID references, non-border generators, and (tau, beta_gift)
            bool usesFixedStringId = false;
            bool usesNonBorderGenerator = false;
            int endTimeH = 0;
            int finalSwarmH = 0;
            double totalPreFinalGiftGold = 0.0;

            void InspectActionTree(object scriptObj, int eventRepetitions)
            {
                if (scriptObj == null) return;
                foreach (object act in GameBridge.GetScriptAllActions(scriptObj))
                {
                    GameBridge.ReadActionCodeFields(act, out string condCode, out string srcCode);
                    if (ContainsFixedEntityIdCall(condCode) || ContainsFixedEntityIdCall(srcCode))
                        usesFixedStringId = true;

                    if (GameBridge.GetGenerateUnitsActionInfo(act, out string gens, out _))
                    {
                        if (!IsStandardBorderGeneratorExpr(gens))
                            usesNonBorderGenerator = true;
                    }

                    totalPreFinalGiftGold += EstimateActionGoldEquivalent(act) * Math.Max(1, eventRepetitions);
                }
            }

            InspectActionTree(GameBridge.GetExtensionScript(levelExtension, "Start"), 1);
            InspectActionTree(GameBridge.GetExtensionScript(levelExtension, "Won"), 1);
            InspectActionTree(GameBridge.GetExtensionScript(levelExtension, "Lost"), 1);

            IList events = GameBridge.GetExtensionLevelEvents(levelExtension);
            if (events != null)
            {
                for (int i = 0; i < events.Count; i++)
                {
                    object ev = events[i];
                    if (ev == null) continue;
                    Type et = ev.GetType();
                    bool gameWon = et.GetProperty("GameWon")?.GetValue(ev, null) is bool gw && gw;
                    bool isFinal = et.GetProperty("FinalSwarm")?.GetValue(ev, null) is bool fs && fs;
                    bool allToCc = et.GetProperty("AllInfectedToCommandCenter")?.GetValue(ev, null) is bool ac && ac;
                    int gameTimeH = Convert.ToInt32(et.GetProperty("GameTimeH")?.GetValue(ev, null) ?? 0);
                    int maxReps = Convert.ToInt32(et.GetProperty("MaxRepetitions")?.GetValue(ev, null) ?? 0);
                    int repeatTimeH = Convert.ToInt32(et.GetProperty("RepeatTimeH")?.GetValue(ev, null) ?? 0);
                    string condCode = et.GetProperty("Condition_ZXCode")?.GetValue(ev, null) as string;
                    string gens = et.GetProperty("Generators")?.GetValue(ev, null) as string;

                    if (ContainsFixedEntityIdCall(condCode))
                        usesFixedStringId = true;
                    if (!string.IsNullOrWhiteSpace(gens) && !IsStandardBorderGeneratorExpr(gens))
                        usesNonBorderGenerator = true;

                    if (gameWon && gameTimeH > endTimeH)
                        endTimeH = gameTimeH;
                    if ((isFinal || allToCc) && gameTimeH > finalSwarmH)
                        finalSwarmH = gameTimeH;

                    int reps = repeatTimeH > 0 ? Math.Max(1, maxReps > 0 ? maxReps : 4) : 1;
                    object evScript = et.GetProperty("Script")?.GetValue(ev, null);
                    object evFinScript = et.GetProperty("ScriptOnFinished")?.GetValue(ev, null);
                    if (finalSwarmH == 0 || gameTimeH <= finalSwarmH)
                    {
                        InspectActionTree(evScript, reps);
                        InspectActionTree(evFinScript, reps);
                    }
                    else
                    {
                        InspectActionTree(evScript, 0);
                        InspectActionTree(evFinScript, 0);
                    }
                }
            }

            if (endTimeH <= 0)
                endTimeH = finalSwarmH > 0 ? finalSwarmH + 96 : 2400;
            profile.EndTimeHours = endTimeH;
            profile.Tau = Clamp(endTimeH / 2400f, 0.35f, 1.50f);

            double baselineEconomyGold = 12000.0 * profile.Tau;
            profile.BetaGift = (float)Math.Max(0.0, Math.Min(1.0, totalPreFinalGiftGold / Math.Max(2000.0, baselineEconomyGold)));

            if (profile.LevelNumericId == OneSixTwoZeroZeroManager.WorkshopMapLevelId)
                profile.AllowMultiFactionRandomGen = profile.ForceRandomGeneration;
            else if (profile.HasExplicitAllowMultiFaction)
                profile.AllowMultiFactionRandomGen = profile.ForceRandomGeneration && profile.ExplicitAllowMultiFaction;
            else
                profile.AllowMultiFactionRandomGen = profile.ForceRandomGeneration && !usesFixedStringId && !usesNonBorderGenerator;

            ModLogger.Info(
                $"[CustomMapAnalyzer] Analyzed '{profile.Title}' (ID={profile.LevelNumericId}, 50Days={profile.Is50DaysChallenge}): " +
                $"forceRandom={profile.ForceRandomGeneration}, allowMF={profile.AllowMultiFactionRandomGen}, handCraftedMF={profile.HasHandCraftedMultiFactionPlaceholders}, " +
                $"pop={profile.InfectedPopulation}%, endH={profile.EndTimeHours}, tau={profile.Tau:F2}, betaGift={profile.BetaGift:F2}.");

            return profile;
        }

        public static CustomChoiceMode ClassifyActionChoiceMode(object actionObj, HashSet<string> perPlayerVars = null)
        {
            if (actionObj == null) return CustomChoiceMode.SharedVote;
            if (OneSixTwoZeroZeroManager.IsActive)
            {
                if (OneSixTwoZeroZeroManager.IsDifficultyChooseOptionAction(actionObj))
                    return CustomChoiceMode.SharedVote;
                if (OneSixTwoZeroZeroManager.IsHeroSelectionChooseOptionAction(actionObj))
                    return CustomChoiceMode.PerPlayer;
            }
            return HasSharedSideEffectsRecursive(actionObj, perPlayerVars)
                ? CustomChoiceMode.SharedVote
                : CustomChoiceMode.PerPlayer;
        }

        private static bool HasSharedSideEffectsRecursive(object actionObj, HashSet<string> perPlayerVars)
        {
            if (actionObj == null) return false;

            GameBridge.ReadActionCodeFields(actionObj, out string condCode, out string srcCode);
            if (CodeContainsSharedSideEffects(condCode, isAssignmentCheck: false, perPlayerVars)
                || CodeContainsSharedSideEffects(srcCode, isAssignmentCheck: true, perPlayerVars))
            {
                return true;
            }

            if (GameBridge.TypeZXActionGenerateUnits != null && GameBridge.TypeZXActionGenerateUnits.IsInstanceOfType(actionObj))
                return true;
            if (GameBridge.TypeZXActionInfectRandomHouses != null && GameBridge.TypeZXActionInfectRandomHouses.IsInstanceOfType(actionObj))
                return true;
            if (GameBridge.TypeZXActionGrantTechnology != null && GameBridge.TypeZXActionGrantTechnology.IsInstanceOfType(actionObj))
                return true;
            if (GameBridge.TypeZXActionShowWindow != null && GameBridge.TypeZXActionShowWindow.IsInstanceOfType(actionObj))
                return true;

            if (GameBridge.TypeZXActionGiveEntitiesAsBonus != null && GameBridge.TypeZXActionGiveEntitiesAsBonus.IsInstanceOfType(actionObj))
            {
                object pack = GameBridge.GetGiveBonusPack(actionObj);
                foreach (var entry in GameBridge.EnumerateEntityBonusPack(pack))
                {
                    Type entType = entry.Template?.Entity?.GetType();
                    if (entType == null) continue;
                    if (WonderCrowdfundManager.TryClassifyEntityType(entType, out _)
                        || (GameBridge.TypeTheInn != null && GameBridge.TypeTheInn.IsAssignableFrom(entType)))
                    {
                        return true;
                    }
                }
            }

            foreach (object child in GameBridge.GetActionChildren(actionObj, executableOnly: false))
            {
                if (HasSharedSideEffectsRecursive(child, perPlayerVars))
                    return true;
            }
            return false;
        }

        private static bool CodeContainsSharedSideEffects(string code, bool isAssignmentCheck, HashSet<string> perPlayerVars)
        {
            if (string.IsNullOrWhiteSpace(code)) return false;
            if (code.IndexOf("ApplyRules", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (code.IndexOf("EndGame", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (code.IndexOf("DamageAll", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (code.IndexOf("CureAll", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (code.IndexOf("GiveEntities", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (code.IndexOf("GiveGold", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("GiveWood", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("GiveStone", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("GiveIron", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("GiveOil", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (isAssignmentCheck)
            {
                foreach (Match m in _rxVarAssign.Matches(code))
                {
                    string varName = m.Groups[1].Value;
                    if (string.IsNullOrEmpty(varName)) continue;
                    if (perPlayerVars == null || !perPlayerVars.Contains(varName))
                        return true;
                }
            }
            return false;
        }

        public static Dictionary<string, string> ParseTabCoopConfigComments(string commentsText)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(commentsText)) return map;

            string[] parts = commentsText.Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i].Trim();
                if (string.IsNullOrEmpty(part)) continue;
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                string key = part.Substring(0, eq).Trim();
                string val = part.Substring(eq + 1).Trim();
                if (!string.IsNullOrEmpty(key))
                    map[key] = val;
            }
            return map;
        }

        private static void ApplyConfigOverrides(CustomMapProfile profile, Dictionary<string, string> cfg)
        {
            if (profile == null || cfg == null) return;
            if (cfg.TryGetValue("allowMultiFaction", out string sAllow) && bool.TryParse(sAllow, out bool bAllow))
            {
                profile.HasExplicitAllowMultiFaction = true;
                profile.ExplicitAllowMultiFaction = bAllow;
            }
            if (cfg.TryGetValue("forceMultiFaction", out string sForceMf) && bool.TryParse(sForceMf, out bool bForceMf))
            {
                profile.ForceMultiFaction = bForceMf;
                if (bForceMf)
                {
                    profile.HasExplicitAllowMultiFaction = true;
                    profile.ExplicitAllowMultiFaction = true;
                }
            }
            if (cfg.TryGetValue("forceSpawnMode", out string sSpawn))
            {
                if (string.Equals(sSpawn, "Clustered", StringComparison.OrdinalIgnoreCase))
                    profile.ForceSpawnMode = MultiFactionSpawnMode.Clustered;
                else if (string.Equals(sSpawn, "Separated", StringComparison.OrdinalIgnoreCase))
                    profile.ForceSpawnMode = MultiFactionSpawnMode.Separated;
            }
            if (cfg.TryGetValue("startGridMobility", out string sMob) && int.TryParse(sMob, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mobTier))
                profile.StartGridMobilityTier = Math.Max(0, Math.Min(2, mobTier));
            if (cfg.TryGetValue("waveScale2P", out string s2p) && float.TryParse(s2p, NumberStyles.Float, CultureInfo.InvariantCulture, out float w2p))
                profile.WaveScale2POverride = Clamp(w2p, 0.25f, 4.0f);
            if (cfg.TryGetValue("waveScale3P", out string s3p) && float.TryParse(s3p, NumberStyles.Float, CultureInfo.InvariantCulture, out float w3p))
                profile.WaveScale3POverride = Clamp(w3p, 0.25f, 4.0f);
            if (cfg.TryGetValue("goalColonistsScale", out string sCol) && float.TryParse(sCol, NumberStyles.Float, CultureInfo.InvariantCulture, out float gCol))
                profile.GoalColonistsScaleOverride = Clamp(gCol, 1.0f, 3.5f);
        }

        public static int ResolveStartupGridMobilityTier(CustomMapProfile profile)
        {
            if (profile == null) return 0;
            if (profile.StartGridMobilityTier >= 0)
                return profile.StartGridMobilityTier;
            if (profile.Tau <= 0.65f) return 2;
            if (profile.Tau <= 0.85f) return 1;
            return 0;
        }

        public static void ApplyStartupGridMobilityIfEligible()
        {
            var profile = ActiveProfile;
            if (profile == null || !CoopSessionManager.IsMultiFactionActive || CoopSessionManager.BalancePreset == CoopBalancePreset.Vanilla)
                return;

            bool eligible = profile.ForceRandomGeneration && profile.AllowMultiFactionRandomGen
                || profile.HasHandCraftedMultiFactionPlaceholders;
            if (!eligible)
                return;

            int mobTier = ResolveStartupGridMobilityTier(profile);
            if (mobTier >= 1)
            {
                CoopTechManager.EnsureCommandsRegistered();
                for (byte pid = 1; pid <= 3; pid++)
                    CoopTechManager.MarkTechUnlocked(pid, CoopTechKind.GridMobility);
                CoopTechManager.ForceFullGridMobilityBonus = (mobTier >= 2);
                ModLogger.Info($"[CustomLevel] Auto-granted GridMobility tier={mobTier} for custom Multi-Faction map (tau={profile.Tau:F2}).");
            }
        }

        /// <summary>
        /// Computes wave multipliers for random-rule custom maps (used for both 50 Days Challenge
        /// and heuristic unknown random-rule maps).
        /// </summary>
        public static void ComputeCustomWaveScale(
            CustomMapProfile profile,
            int playerCount,
            CoopBalancePreset preset,
            bool isMultiFaction,
            bool isFinalWave,
            bool isCountdownPeriodic,
            int eventTimeH,
            out float multiplier)
        {
            multiplier = 1.0f;
            int n = Math.Max(2, Math.Min(3, playerCount));
            if (profile == null) return;

            if (!isMultiFaction)
            {
                // Archon Mode on random-gen custom maps: Vanilla untouched, Balanced/BalancedPlus apply Doc 30 §5.2A
                if (preset == CoopBalancePreset.Vanilla || !profile.ForceRandomGeneration)
                {
                    multiplier = 1.0f;
                    return;
                }
                if (isFinalWave)
                    multiplier = n >= 3 ? 1.28f : 1.15f;
                else if (isCountdownPeriodic)
                    multiplier = eventTimeH < 480 ? (n >= 3 ? 1.15f : 1.10f) : (n >= 3 ? 1.25f : 1.15f);
                else
                    multiplier = 1.0f; // Roaming harassment unchanged
                return;
            }

            // Multi-Faction Mode
            if (preset == CoopBalancePreset.Vanilla)
            {
                multiplier = isCountdownPeriodic ? (1.0f / n) : 1.0f;
                return;
            }

            // 50 Days Challenge exact profile (Doc 30 §5.2 Table 5)
            if (profile.Is50DaysChallenge)
            {
                if (isFinalWave)
                {
                    if (preset == CoopBalancePreset.BalancedPlus)
                        multiplier = n >= 3 ? 2.50f : 1.90f;
                    else
                        multiplier = n >= 3 ? 2.05f : 1.55f;
                }
                else if (isCountdownPeriodic)
                {
                    bool isEarly = eventTimeH < 480; // Swarm Easy vs Swarm Hard
                    if (preset == CoopBalancePreset.BalancedPlus)
                        multiplier = isEarly ? (n >= 3 ? 0.75f : 0.85f) : (n >= 3 ? 0.95f : 1.05f);
                    else
                        multiplier = isEarly ? (n >= 3 ? 0.65f : 0.75f) : (n >= 3 ? 0.80f : 0.90f);
                }
                else
                {
                    multiplier = 1.0f; // Roaming Infected Weak/Medium (N & S & E & W) untouched
                }
                return;
            }

            // Author override
            float? explicitOverride = n >= 3 ? profile.WaveScale3POverride : profile.WaveScale2POverride;
            if (explicitOverride.HasValue)
            {
                if (isFinalWave) multiplier = explicitOverride.Value;
                else if (isCountdownPeriodic) multiplier = explicitOverride.Value / n;
                else multiplier = 1.0f;
                return;
            }

            // Heuristic continuous scaling from (tau, beta_gift) (Doc 30 §6.3 L3)
            float tau = profile.Tau;
            float beta = profile.BetaGift;
            float plusMult = preset == CoopBalancePreset.BalancedPlus ? 1.22f : 1.0f;

            if (isFinalWave)
            {
                float baseTotal = n >= 3 ? 1.45f : 1.20f;
                multiplier = Clamp(baseTotal * (0.80f + 0.35f * tau) * (1.0f + 0.45f * beta) * plusMult, 1.10f, 2.65f);
            }
            else if (isCountdownPeriodic)
            {
                bool isEarly = eventTimeH < (int)Math.Round(profile.EndTimeHours * 0.40f);
                if (isEarly)
                {
                    float baseStream = n >= 3 ? 0.52f : 0.64f;
                    multiplier = Clamp(baseStream * (0.85f + 0.30f * tau) * (1.0f + 0.22f * beta) * plusMult, 0.40f, 1.05f);
                }
                else
                {
                    float baseStream = n >= 3 ? 0.68f : 0.82f;
                    multiplier = Clamp(baseStream * (0.82f + 0.35f * tau) * (1.0f + 0.25f * beta) * plusMult, 0.50f, 1.25f);
                }
            }
            else
            {
                multiplier = 1.0f;
            }
        }

        /// <summary>
        /// Scales custom-level ZXLevelEvent.UnitsGenerationPack descriptors exactly once on Host LoadLevel.
        /// </summary>
        public static int ScaleCustomLevelEventsOnce(IList levelEvents, CustomMapProfile profile, int playerCount, CoopBalancePreset preset, bool isMultiFaction)
        {
            if (levelEvents == null || profile == null) return 0;
            if (OneSixTwoZeroZeroManager.IsEnvironmentActive
                || profile.LevelNumericId == OneSixTwoZeroZeroManager.WorkshopMapLevelId)
            {
                return 0;
            }
            lock (_sync)
            {
                if (_scaledEventLists.TryGetValue(levelEvents, out _))
                    return 0;
                _scaledEventLists.Add(levelEvents, new object());
            }

            int scaledCount = 0;
            for (int i = 0; i < levelEvents.Count; i++)
            {
                object ev = levelEvents[i];
                if (ev == null) continue;
                bool isPeriodic = GameBridge.IsLevelEventPeriodicSwarm(ev, out bool isFinal, out bool showCountdown, out bool attackCc, out _);
                bool allToCc = GameBridge.IsLevelEventAllInfectedToCC(ev);
                bool isFinalWave = isFinal || allToCc;
                bool isCountdownPeriodic = isPeriodic && !isFinalWave && showCountdown && attackCc;
                if (!isFinalWave && !isCountdownPeriodic)
                    continue;

                int timeH = 0;
                try { timeH = Convert.ToInt32(ev.GetType().GetProperty("GameTimeH")?.GetValue(ev, null) ?? 0); } catch { }

                ComputeCustomWaveScale(profile, playerCount, preset, isMultiFaction, isFinalWave, isCountdownPeriodic, timeH, out float mult);
                if (Math.Abs(mult - 1.0f) < 0.01f)
                    continue;

                object pack = ev.GetType().GetProperty("UnitsGenerationPack")?.GetValue(ev, null);
                if (pack == null) continue;
                var allDescs = pack.GetType().GetProperty("AllGroupDescriptors")?.GetValue(pack, null) as IEnumerable;
                if (allDescs == null) continue;

                bool touched = false;
                foreach (object desc in allDescs)
                {
                    if (desc == null) continue;
                    Type dt = desc.GetType();
                    bool isEmpty = dt.GetProperty("IsEmpty")?.GetValue(desc, null) is bool b && b;
                    if (isEmpty) continue;

                    PropertyInfo pMin = dt.GetProperty("Min");
                    PropertyInfo pMax = dt.GetProperty("Max");
                    ushort? minVal = pMin?.GetValue(desc, null) as ushort?;
                    ushort? maxVal = pMax?.GetValue(desc, null) as ushort?;

                    if (minVal.HasValue && minVal.Value > 0)
                    {
                        int scaled = Math.Max(1, Math.Min(ushort.MaxValue, (int)Math.Round(minVal.Value * mult)));
                        pMin.SetValue(desc, (ushort)scaled, null);
                        touched = true;
                    }
                    if (maxVal.HasValue && maxVal.Value > 0)
                    {
                        int scaled = Math.Max(1, Math.Min(ushort.MaxValue, (int)Math.Round(maxVal.Value * mult)));
                        pMax.SetValue(desc, (ushort)scaled, null);
                        touched = true;
                    }
                }
                if (touched) scaledCount++;
            }

            if (scaledCount > 0)
            {
                ModLogger.Info($"[CustomMapAnalyzer] Scaled {scaledCount} custom LevelEvent(s) (players={playerCount}, multiFaction={isMultiFaction}, preset={preset}, 50Days={profile.Is50DaysChallenge}).");
            }
            return scaledCount;
        }

        /// <summary>
        /// Converts TABCOOP_CC_P2/P3 placeholder structures into real CommandCenters and assigns
        /// TABCOOP_OWNER_P2/P3 entity ownership in hand-crafted fixed-terrain Multi-Faction maps.
        /// </summary>
        public static bool TryApplyHandCraftedMultiFactionSetup(DXLevel level, CustomMapProfile profile, byte[] activeSlots)
        {
            if (level == null || profile == null || !profile.HasHandCraftedMultiFactionPlaceholders)
                return false;
            lock (_sync)
            {
                if (_processedHandCraftedLevels.TryGetValue(level, out _))
                    return true;
                _processedHandCraftedLevels.Add(level, new object());
            }

            var activeSet = new HashSet<byte>(activeSlots ?? new byte[] { 1, 2 });
            var ccsBySlot = new SortedDictionary<byte, DXEntity>();
            var placeholdersToReplace = new List<(DXEntity Ent, byte Slot)>();
            var unusedPlaceholders = new List<DXEntity>();
            var explicitOwners = new List<(DXEntity Ent, byte Slot)>();

            DXEntity primaryCc = null;
            foreach (DXEntity ent in level.Entities)
            {
                if (ent == null || ent.Disposed) continue;
                if (GameBridge.TypeCommandCenter != null && GameBridge.TypeCommandCenter.IsInstanceOfType(ent))
                {
                    if (primaryCc == null) primaryCc = ent;
                    continue;
                }

                string nameId = GameBridge.GetEntityNameId(ent);
                if (string.IsNullOrWhiteSpace(nameId)) continue;

                if (string.Equals(nameId, "TABCOOP_CC_P2", StringComparison.OrdinalIgnoreCase))
                {
                    if (activeSet.Contains(2)) placeholdersToReplace.Add((ent, 2));
                    else unusedPlaceholders.Add(ent);
                }
                else if (string.Equals(nameId, "TABCOOP_CC_P3", StringComparison.OrdinalIgnoreCase))
                {
                    if (activeSet.Contains(3)) placeholdersToReplace.Add((ent, 3));
                    else unusedPlaceholders.Add(ent);
                }
                else if (string.Equals(nameId, "TABCOOP_OWNER_P2", StringComparison.OrdinalIgnoreCase))
                {
                    if (activeSet.Contains(2)) explicitOwners.Add((ent, 2));
                    else unusedPlaceholders.Add(ent);
                }
                else if (string.Equals(nameId, "TABCOOP_OWNER_P3", StringComparison.OrdinalIgnoreCase))
                {
                    if (activeSet.Contains(3)) explicitOwners.Add((ent, 3));
                    else unusedPlaceholders.Add(ent);
                }
            }

            if (primaryCc != null)
                ccsBySlot[1] = primaryCc;

            DXEntityTemplate ccTemplate = GameBridge.GetEntityTemplateByType(GameBridge.TypeCommandCenter);
            for (int i = 0; i < placeholdersToReplace.Count; i++)
            {
                var (ph, slot) = placeholdersToReplace[i];
                Point cell = ph.Cell;
                try { level.Entities.Remove(ph); } catch { }
                if (ccTemplate != null)
                {
                    DXEntity cc = ccTemplate.CreateInstance();
                    if (cc != null)
                    {
                        if (cc.ID == 0UL)
                            cc.ID = DXGuid.New();
                        cc.Cell = cell;
                        level.AddEntity(cc);
                        ccsBySlot[slot] = cc;
                        ModLogger.Info($"[CustomMapAnalyzer] Upgraded TABCOOP_CC_P{slot} placeholder to CommandCenter (ID={cc.ID}) at {cell}.");
                    }
                }
            }

            for (int i = 0; i < unusedPlaceholders.Count; i++)
            {
                try { level.Entities.Remove(unusedPlaceholders[i]); } catch { }
            }

            var orderedCcs = new List<DXEntity>(ccsBySlot.Count);
            var orderedSlots = new List<byte>(ccsBySlot.Count);
            foreach (var kv in ccsBySlot)
            {
                orderedSlots.Add(kv.Key);
                orderedCcs.Add(kv.Value);
            }

            FactionOwnershipTracker.MarkPendingModCreatedGeneration(CoopGameMode.MultiFaction, CoopSessionManager.BalancePreset);
            FactionOwnershipTracker.RegisterPendingCcOwners(orderedCcs, orderedSlots.ToArray());
            for (int i = 0; i < explicitOwners.Count; i++)
            {
                var (ent, slot) = explicitOwners[i];
                if (ent != null && ent.ID != 0UL)
                    FactionOwnershipTracker.SetOwner(ent.ID, slot);
            }

            return orderedCcs.Count >= 2;
        }

        /// <summary>
        /// Removes P2/P3 placeholders and starter entities when a hand-crafted Multi-Faction map
        /// is opened in Single-Player or Archon Mode so only Player 1's base remains.
        /// </summary>
        public static int CleanUnusedHandCraftedPlaceholdersForSingleOrArchon(DXLevel level, CustomMapProfile profile)
        {
            if (level?.Entities == null || profile == null || !profile.HasHandCraftedMultiFactionPlaceholders)
                return 0;

            var toRemove = new List<DXEntity>();
            foreach (DXEntity ent in level.Entities)
            {
                if (ent == null || ent.Disposed) continue;
                string nameId = GameBridge.GetEntityNameId(ent);
                if (string.IsNullOrWhiteSpace(nameId)) continue;

                if (string.Equals(nameId, "TABCOOP_CC_P2", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(nameId, "TABCOOP_CC_P3", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(nameId, "TABCOOP_OWNER_P2", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(nameId, "TABCOOP_OWNER_P3", StringComparison.OrdinalIgnoreCase))
                {
                    toRemove.Add(ent);
                }
            }

            for (int i = 0; i < toRemove.Count; i++)
            {
                try { level.Entities.Remove(toRemove[i]); } catch { }
            }

            if (toRemove.Count > 0)
            {
                ModLogger.Info($"[CustomMapAnalyzer] Removed {toRemove.Count} unused P2/P3 hand-crafted placeholder entities for non-MultiFaction launch.");
            }
            return toRemove.Count;
        }

        private static bool ContainsFixedEntityIdCall(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return false;
            return code.IndexOf("IsDead(", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("IsInfected(", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("CountWithID(", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsStandardBorderGeneratorExpr(string expr)
        {
            if (string.IsNullOrWhiteSpace(expr)) return true;
            return _rxBorderGenToken.IsMatch(expr);
        }

        private static double EstimateActionGoldEquivalent(object actionObj)
        {
            if (actionObj == null) return 0.0;
            double total = 0.0;

            if (GameBridge.TypeZXActionGiveResources != null && GameBridge.TypeZXActionGiveResources.IsInstanceOfType(actionObj))
            {
                object pack = GameBridge.GetGiveResourcesPack(actionObj, out _);
                GameBridge.ReadResourcesPackAmounts(pack, out int g, out int w, out int s, out int ir, out int o, out _, out _, out _);
                total += g + w * 10.0 + s * 18.0 + ir * 32.0 + o * 50.0;
            }
            else if (GameBridge.TypeZXActionGiveEntitiesAsBonus != null && GameBridge.TypeZXActionGiveEntitiesAsBonus.IsInstanceOfType(actionObj))
            {
                object pack = GameBridge.GetGiveBonusPack(actionObj);
                foreach (var entry in GameBridge.EnumerateEntityBonusPack(pack))
                {
                    Type entType = entry.Template?.Entity?.GetType();
                    if (entType != null && GameBridge.TryGetEntityResourcesCost(entType, out int g, out int w, out int s, out int ir, out int o, out _, out _, out _))
                    {
                        total += entry.Quantity * (g + w * 10.0 + s * 18.0 + ir * 32.0 + o * 50.0);
                    }
                    else
                    {
                        total += entry.Quantity * 250.0;
                    }
                }
            }
            else if (GameBridge.TypeZXActionChooseOption != null && GameBridge.TypeZXActionChooseOption.IsInstanceOfType(actionObj))
            {
                double sum = 0.0;
                int count = 0;
                foreach (object child in GameBridge.GetActionChildren(actionObj, executableOnly: false))
                {
                    sum += EstimateActionGoldEquivalent(child);
                    count++;
                }
                if (count > 0) total += sum / count;
            }
            else if (GameBridge.TypeZXActionRandom != null && GameBridge.TypeZXActionRandom.IsInstanceOfType(actionObj))
            {
                double wSum = 0.0;
                double wTotal = 0.0;
                foreach (object child in GameBridge.GetActionChildren(actionObj, executableOnly: false))
                {
                    int w = GameBridge.GetRandomActionChildWeight(child);
                    wSum += EstimateActionGoldEquivalent(child) * w;
                    wTotal += w;
                }
                if (wTotal > 0.0) total += wSum / wTotal;
            }
            return total;
        }

        private static float Clamp(float v, float min, float max) => v < min ? min : (v > max ? max : v);
    }
}
