using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using DXVision;
using TABCoopMod.Core;
using TABCoopMod.Localization;

namespace TABCoopMod.Sync
{
    /// <summary>
    /// Central coordinator and parameter oracle for targeted 16200 difficulty overhaul
    /// compatibility (sub-mods <c>16200ZXRules</c> + <c>AdvancedMapSettings</c> + Workshop
    /// companion map <c>3363205653</c> / <c>Level.ID = 6892475929795416507</c>) in both
    /// Archon (2-3P) and Multi-Faction (2-3P) sessions.
    /// </summary>
    public static class OneSixTwoZeroZeroManager
    {
        public const ulong WorkshopMapLevelId = 6892475929795416507UL;
        public const string SubModId16200Rules = "16200ZXRules";
        public const string SubModIdAdvancedMapSettings = "AdvancedMapSettings";
        public const string CoreAssemblySimpleName = "16200Core";
        public const string TechShopCustomCommandId = "2";
        public const int FixedMapNCells = 362;

        // 16200 Workshop map Final Swarm arrives at Day 95.5 (1 colony day = 24h * 2500ms = 60000ms).
        public const double FinalSwarmTriggerColonyDays = 95.5;
        public const int FinalSwarmTriggerGameTimeMs = 5730000;

        // Test-only override and epoch/TTL-cached environment probes (prevents hot-path reflection/I/O storms).
        private static bool? _testOverrideActive;
        private static bool _probedCoreAssembly;
        private static int _probedCoreAssemblyEpoch = -1;
        private static Assembly _cachedCoreAssembly;

        private const long RulesModCacheTtlMs = 2000L;
        private static bool _cachedRulesModActiveValid;
        private static bool _cachedRulesModActive;
        private static int _cachedRulesModActiveEpoch = -1;
        private static long _cachedRulesModActiveWallMs;

        private static DXLevel _cachedWorkshopMapLevel;
        private static ulong _cachedWorkshopMapLevelId;
        private static bool _cachedWorkshopMapCcMatches;
        private static bool _cachedWorkshopMapResult;
        private static int _cachedWorkshopMapScriptVarCount = -1;

        internal static int DiagCoreAssemblyScanCount;
        internal static int DiagRulesModProbeCount;

        public readonly struct NoSplitZombieSpec
        {
            public readonly string EntityTypeName;
            public readonly double BetaHp;
            public readonly double GammaAoe;
            public readonly int BonusHeroExp;

            public NoSplitZombieSpec(string entityTypeName, double betaHp, double gammaAoe, int bonusHeroExp)
            {
                EntityTypeName = entityTypeName;
                BetaHp = betaHp;
                GammaAoe = gammaAoe;
                BonusHeroExp = bonusHeroExp;
            }
        }

        private static readonly NoSplitZombieSpec SpecHarpy = new NoSplitZombieSpec("ZombieHarpy", 1.55, 1.35, 8);
        private static readonly NoSplitZombieSpec SpecVenom = new NoSplitZombieSpec("ZombieVenom", 1.65, 1.40, 8);
        private static readonly NoSplitZombieSpec SpecMutant = new NoSplitZombieSpec("ZombieMutant", 1.20, 1.15, 50);
        private static readonly NoSplitZombieSpec SpecGiant = new NoSplitZombieSpec("ZombieGiant", 1.25, 1.18, 100);

        // Per-session / synced run state (always cleared in ResetSessionState / ResetRuntimeState).
        private static bool _finalSwarmTriggered;
        private static bool _noSplitEnabled = true;
        private static int _lastScaledHitTick = -1;
        private static int _hitSeqWithinTick;

        // Multi-Faction per-player Hero state (slots 1..3).
        public const string MultiHeroStateScriptVarKey = "TABCoop_16200_MultiHeroStates";
        public const string StartUnitsAppliedScriptVarKey = "TABCoop_16200_StartUnitsApplied";

        public sealed class PlayerHeroSlotState
        {
            public string HeroType;
            public ulong HeroEntityId;
            public int Level;
            public int Experience;
            public bool RespawnPending;
            public string RespawnHeroType;
            public int RespawnDueGameTime;

            public PlayerHeroSlotState Clone()
            {
                return new PlayerHeroSlotState
                {
                    HeroType = HeroType,
                    HeroEntityId = HeroEntityId,
                    Level = Level,
                    Experience = Experience,
                    RespawnPending = RespawnPending,
                    RespawnHeroType = RespawnHeroType,
                    RespawnDueGameTime = RespawnDueGameTime
                };
            }
        }

        private static readonly PlayerHeroSlotState[] _multiHeroStates = new PlayerHeroSlotState[4]
        {
            null,
            new PlayerHeroSlotState(),
            new PlayerHeroSlotState(),
            new PlayerHeroSlotState()
        };
        private static readonly bool[] _multiHeroLevelObserved = new bool[4];

        // 16200 Tech Shop local non-pausing browse & deterministic lockstep replay state.
        private static bool _localShopBrowsing;
        private static bool _localShopAborting;
        private static ulong _localShopExecutorId;
        private static int _localShopCommandId;
        private static readonly System.Collections.Generic.List<int> _localShopChoicePath =
            new System.Collections.Generic.List<int>(8);

        private static bool _inTechShopReplay;
        private static int[] _replayShopPath;
        private static int _replayShopCursor;
        private static byte _replayShopPlayerId;

        /// <summary>
        /// Allows unit tests to force 16200 overhaul active state cleanly without loading 16200Core.dll.
        /// </summary>
        public static void SetTestOverrideActive(bool? active)
        {
            _testOverrideActive = active;
        }

        /// <summary>
        /// Toggle for the No-Split HP/AOE conversion patch when 16200 is active (enabled by default).
        /// </summary>
        public static bool NoSplitScalingEnabled
        {
            get => _noSplitEnabled;
            set => _noSplitEnabled = value;
        }

        /// <summary>
        /// True once Day 95.5 Final Swarm has been observed in the current match, at which point
        /// No-Split HP/AOE multipliers reset back to 1.00x so Final Swarm plays identically to vanilla.
        /// </summary>
        public static bool HasFinalSwarmTriggered
        {
            get => _finalSwarmTriggered;
            private set => _finalSwarmTriggered = value;
        }

        /// <summary>
        /// Finds the loaded <c>16200Core</c> mod assembly if present in the current AppDomain.
        /// Negative results are cached per <see cref="ModLoaderSubModAuditor.AssemblyLoadEpoch"/>
        /// so hot paths never repeatedly scan AppDomain.GetAssemblies() on ModLoader runtimes.
        /// </summary>
        public static Assembly TryGet16200CoreAssembly()
        {
            if (_cachedCoreAssembly != null)
                return _cachedCoreAssembly;

            int curEpoch = ModLoaderSubModAuditor.AssemblyLoadEpoch;
            if (_probedCoreAssembly && (!ModLoaderCompat.IsModLoaderRuntime || _probedCoreAssemblyEpoch == curEpoch))
                return null;

            _probedCoreAssembly = true;
            _probedCoreAssemblyEpoch = curEpoch;
            Interlocked.Increment(ref DiagCoreAssemblyScanCount);
            try
            {
                var asms = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < asms.Length; i++)
                {
                    var asm = asms[i];
                    if (asm == null)
                        continue;
                    string simpleName = asm.GetName().Name;
                    if (string.Equals(simpleName, CoreAssemblySimpleName, StringComparison.OrdinalIgnoreCase))
                    {
                        _cachedCoreAssembly = asm;
                        return asm;
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// True when the <c>16200ZXRules</c> ModLoader sub-mod or <c>16200Core.dll</c> assembly is loaded.
        /// Cached per AssemblyLoadEpoch + TTL (and frozen during active synced matches) for O(1) hot-path checks.
        /// </summary>
        public static bool Is16200RulesModActive
        {
            get
            {
                if (_testOverrideActive.HasValue)
                    return _testOverrideActive.Value;

                int curEpoch = ModLoaderSubModAuditor.AssemblyLoadEpoch;
                long nowMs = Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency;
                bool inSyncedLevel = CoopSessionManager.IsInSyncedLevel;

                if (_cachedRulesModActiveValid
                    && _cachedRulesModActiveEpoch == curEpoch
                    && (inSyncedLevel || (nowMs - _cachedRulesModActiveWallMs) < RulesModCacheTtlMs))
                {
                    return _cachedRulesModActive;
                }

                Interlocked.Increment(ref DiagRulesModProbeCount);
                bool active = ModLoaderCompat.HasActiveMod(SubModId16200Rules, freezeCache: inSyncedLevel)
                    || TryGet16200CoreAssembly() != null;

                _cachedRulesModActive = active;
                _cachedRulesModActiveEpoch = curEpoch;
                _cachedRulesModActiveWallMs = nowMs;
                _cachedRulesModActiveValid = true;
                return active;
            }
        }

        /// <summary>
        /// True when the provided (or current) level matches the 16200 companion Workshop map.
        /// Caches negative/positive results per DXLevel instance to avoid per-hit reflection.
        /// </summary>
        public static bool Is16200WorkshopMap(DXLevel level = null)
        {
            DXLevel target = level ?? DXLevel.Current;
            if (target == null)
                return false;

            ulong targetId = target.ID;
            if (targetId == WorkshopMapLevelId)
                return true;

            if (ReferenceEquals(target, _cachedWorkshopMapLevel) && targetId == _cachedWorkshopMapLevelId)
            {
                if (_cachedWorkshopMapResult || !_cachedWorkshopMapCcMatches)
                    return _cachedWorkshopMapResult;

                var cachedVars = GameBridge.GetCurrentLevelScriptVariables();
                int curVarCount = cachedVars != null ? cachedVars.Count : -1;
                if (curVarCount == _cachedWorkshopMapScriptVarCount)
                    return false;
            }

            try
            {
                object ext = GameBridge.GetLevelExtension(target);
                if (ext != null)
                {
                    string ccId = GameBridge.GetExtensionCustomCommandId(ext);
                    bool ccMatches = string.Equals(ccId, TechShopCustomCommandId, StringComparison.Ordinal);
                    bool matched = ccMatches
                        && (GameBridge.HasLevelScriptVariable("HeroLevel_Current")
                            || GameBridge.HasLevelScriptVariable("HeroDead")
                            || GameBridge.HasLevelScriptVariable("\u79d1\u6280\u70b9"));

                    var vars = ccMatches ? GameBridge.GetCurrentLevelScriptVariables() : null;
                    _cachedWorkshopMapLevel = target;
                    _cachedWorkshopMapLevelId = targetId;
                    _cachedWorkshopMapCcMatches = ccMatches;
                    _cachedWorkshopMapResult = matched;
                    _cachedWorkshopMapScriptVarCount = vars != null ? vars.Count : -1;
                    return matched;
                }
            }
            catch { }

            return false;
        }

        /// <summary>
        /// True whenever the 16200 environment is active in the lobby/session (rules mod loaded or map active).
        /// Used for UI guards (hiding BalancedPlus, handshake display) and map size locking.
        /// </summary>
        public static bool IsEnvironmentActive
        {
            get
            {
                if (_testOverrideActive.HasValue)
                    return _testOverrideActive.Value;

                return Is16200RulesModActive || Is16200WorkshopMap(DXLevel.Current);
            }
        }

        /// <summary>
        /// True when running an active co-op session under 16200 rules or map.
        /// Checks session flag first to short-circuit cleanly outside co-op.
        /// </summary>
        public static bool IsActive => CoopSessionManager.IsSessionActive && IsEnvironmentActive;

        /// <summary>
        /// True when running a Multi-Faction co-op session under 16200 rules or map.
        /// Checks session and mode flags before probing 16200 environment.
        /// </summary>
        public static bool IsMultiFactionActive =>
            CoopSessionManager.IsSessionActive
            && CoopSessionManager.IsMultiFactionActive
            && IsEnvironmentActive;

        /// <summary>
        /// Effective active player count for Multi-Faction 16200 scaling (supports test overrides cleanly).
        /// </summary>
        public static int GetEffectiveMultiFactionPlayerCount()
        {
            int n = CoopBalanceManager.TestOverridePlayerCount
                ?? CoopSessionManager.GetEffectivePeers().Count;
            if (n < 2 && FactionOwnershipTracker.ActivePlayerCount >= 2)
                n = FactionOwnershipTracker.ActivePlayerCount;
            return Math.Max(2, Math.Min(3, n));
        }

        /// <summary>
        /// Multi-Faction physical gathering multipliers (2P: 1.35x / 1.50x Oil; 3P: 1.65x / 1.85x Oil).
        /// Housing tax, market gold, and workers stay 1.00x unchanged.
        /// </summary>
        public static float GetResourceGatheringMultiplier(bool isOil, int playerCount)
        {
            if (isOil)
                return playerCount >= 3 ? 1.85f : (playerCount == 2 ? 1.50f : 1.0f);
            return playerCount >= 3 ? 1.65f : (playerCount == 2 ? 1.35f : 1.0f);
        }

        public static int ScalePositiveBuildingSupplyIfApplicable(object building, int rawValue, bool isOil)
        {
            if (rawValue <= 0 || building == null)
                return rawValue;

            bool testMulti = _testOverrideActive == true && (CoopBalanceManager.TestOverrideMultiFaction ?? false);
            if (!testMulti && !IsMultiFactionActive)
                return rawValue;

            CoopBalancePreset preset = CoopBalanceManager.NormalizePresetForCurrentEnvironment(
                CoopBalanceManager.TestOverridePreset ?? CoopSessionManager.BalancePreset);
            if (preset == CoopBalancePreset.Vanilla)
                return rawValue;

            if (GameBridge.IsCommandCenter(building as DXEntity))
                return rawValue;

            int players = GetEffectiveMultiFactionPlayerCount();
            float mult = GetResourceGatheringMultiplier(isOil, players);
            if (Math.Abs(mult - 1.0f) < 0.001f)
                return rawValue;

            return Math.Max(rawValue, (int)Math.Round(rawValue * mult));
        }

        /// <summary>
        /// Frenzy threshold applied against max single faction colonists in 16200 Multi-Faction
        /// (2P retains 1200; 3P lowers to 1000 matching Mayor Lv4 threshold).
        /// </summary>
        public static int GetFrenzyColonistThreshold(int playerCount)
        {
            return playerCount >= 3 ? 1000 : 1200;
        }

        /// <summary>
        /// Evaluates whether the 16200 Final Swarm has started; sticky once true for the match.
        /// </summary>
        public static bool UpdateAndCheckFinalSwarmTriggered()
        {
            if (_finalSwarmTriggered)
                return true;

            try
            {
                if (GameBridge.HasTriggeredAllInfectedFinalSwarm())
                {
                    _finalSwarmTriggered = true;
                    return true;
                }

                var game = DXGame.Current;
                if (game != null && game.GameTimeInt >= FinalSwarmTriggerGameTimeMs)
                {
                    _finalSwarmTriggered = true;
                    return true;
                }

                double colonyDays = GameBridge.GetLevelColonyDays();
                if (colonyDays >= FinalSwarmTriggerColonyDays)
                {
                    _finalSwarmTriggered = true;
                    return true;
                }
            }
            catch { }

            return false;
        }

        public static bool TryGetNoSplitSpecByTypeName(string typeName, out NoSplitZombieSpec spec)
        {
            switch (typeName)
            {
                case "ZombieHarpy":
                    spec = SpecHarpy;
                    return true;
                case "ZombieVenom":
                    spec = SpecVenom;
                    return true;
                case "ZombieMutant":
                    spec = SpecMutant;
                    return true;
                case "ZombieGiant":
                    spec = SpecGiant;
                    return true;
                default:
                    spec = default;
                    return false;
            }
        }

        public static bool IsNoSplitScalingCurrentlyActive()
        {
            return _noSplitEnabled && IsActive && !UpdateAndCheckFinalSwarmTriggered();
        }

        public static bool ShouldScaleAndSuppressSplitForEntity(object entity, out NoSplitZombieSpec spec)
        {
            spec = default;
            if (entity == null || !_noSplitEnabled || !CoopSessionManager.IsSessionActive)
                return false;

            if (!TryGetNoSplitSpecByTypeName(entity.GetType().Name, out spec))
                return false;

            if (!IsEnvironmentActive || UpdateAndCheckFinalSwarmTriggered())
                return false;

            if (!GameBridge.TryGetEntitySplitParams(entity, out bool infectable, out int extraUnits))
                return false;

            return infectable && extraUnits > 0;
        }

        public static int ComputeScaledNoSplitDamage(
            int rawDamage,
            bool isAoe,
            in NoSplitZombieSpec spec,
            ulong targetId,
            int curLife,
            int curTick)
        {
            if (rawDamage <= 0)
                return 0;

            double beta = spec.BetaHp > 0.01 ? spec.BetaHp : 1.0;
            double gamma = isAoe && spec.GammaAoe > 0.01 ? spec.GammaAoe : 1.0;
            double factor = gamma / beta;
            double exact = rawDamage * factor;
            int floored = (int)Math.Floor(exact);
            double frac = exact - floored;

            int roundUp = 0;
            if (frac > 1e-9)
            {
                if (curTick != _lastScaledHitTick)
                {
                    _lastScaledHitTick = curTick;
                    _hitSeqWithinTick = 0;
                }
                else
                {
                    _hitSeqWithinTick++;
                }

                uint h = MixUInt32(targetId, (uint)curLife, (uint)curTick, (uint)_hitSeqWithinTick);
                uint threshold = (uint)Math.Round(frac * 65536.0);
                if ((h & 0xFFFFu) < threshold)
                    roundUp = 1;
            }

            return Math.Max(1, floored + roundUp);
        }

        private static uint MixUInt32(ulong entityId, uint a, uint b, uint c)
        {
            ulong x = entityId ^ ((ulong)a << 32) ^ b;
            x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
            x ^= ((ulong)c * 0x9E3779B97F4A7C15UL);
            x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
            x ^= (x >> 31);
            return (uint)(x ^ (x >> 32));
        }

        public static bool IsLocalTechShopBrowsing => _localShopBrowsing;
        public static bool IsAbortingLocalTechShop => _localShopAborting;
        public static int LocalShopChoiceDepth => _localShopChoicePath.Count;
        public static ulong LocalShopExecutorId => _localShopExecutorId;
        public static int LocalShopCommandId => _localShopCommandId;

        public static bool IsInTechShopReplay => _inTechShopReplay;
        public static byte TechShopReplayPlayerId => _replayShopPlayerId;

        public static void BeginLocalTechShopBrowsing(object customCmd, object executor)
        {
            EndLocalTechShopBrowsing();

            object script = GameBridge.GetCustomCommandScript(customCmd);
            if (script == null)
                return;

            _localShopBrowsing = true;
            _localShopAborting = false;
            _localShopExecutorId = (executor as DXEntity)?.ID ?? 0UL;
            _localShopCommandId = GameBridge.GetCommandId(customCmd);
            _localShopChoicePath.Clear();

            CustomLevelRuntimeManager.SetInvokerPidInScriptVariables(Patches.CommandInterceptor.LocalPlayerId);
            CustomLevelRuntimeManager.EnterExplicitPerPlayerContext();
            try
            {
                GameBridge.ExecuteZxScript(script, EndLocalTechShopBrowsing);
            }
            catch
            {
                EndLocalTechShopBrowsing();
            }
            finally
            {
                CustomLevelRuntimeManager.ExitExplicitPerPlayerContext();
            }
        }

        public static void RecordLocalTechShopChoice(int optIndex)
        {
            if (!_localShopBrowsing)
                return;
            _localShopChoicePath.Add(optIndex);
        }

        public static int[] ConsumeLocalShopPathAndBeginAbort()
        {
            int[] path = _localShopChoicePath.ToArray();
            _localShopAborting = true;
            _localShopBrowsing = false;
            _localShopChoicePath.Clear();
            return path;
        }

        public static void EndLocalTechShopBrowsing()
        {
            _localShopBrowsing = false;
            _localShopAborting = false;
            _localShopExecutorId = 0UL;
            _localShopCommandId = 0;
            _localShopChoicePath.Clear();
        }

        public static bool TryPopTechShopReplayChoice(int optionCount, out int chosenIndex)
        {
            chosenIndex = -1;
            if (!_inTechShopReplay || _replayShopPath == null)
                return false;

            if (_replayShopCursor >= _replayShopPath.Length)
                return false;

            int candidate = _replayShopPath[_replayShopCursor++];
            if (optionCount > 0 && (candidate < 0 || candidate >= optionCount))
                return false;

            chosenIndex = candidate;
            return true;
        }

        public static string NormalizeSupportedHeroType(string heroType)
        {
            if (string.IsNullOrWhiteSpace(heroType))
                return null;
            if (string.Equals(heroType.Trim(), "HA", StringComparison.OrdinalIgnoreCase))
                return "HA";
            if (string.Equals(heroType.Trim(), "HB", StringComparison.OrdinalIgnoreCase))
                return "HB";
            return null;
        }

        public static void SetPlayerHeroChoice(byte pid, string heroType)
        {
            if (pid < 1 || pid > 3) return;
            string norm = NormalizeSupportedHeroType(heroType);
            if (norm == null) return;
            _multiHeroStates[pid].HeroType = norm;
        }

        public static string GetPlayerHeroType(byte pid)
        {
            if (pid < 1 || pid > 3) return null;
            return _multiHeroStates[pid].HeroType;
        }

        public static PlayerHeroSlotState GetMultiHeroSlotCopy(byte pid)
        {
            if (pid < 1 || pid > 3) return null;
            return _multiHeroStates[pid].Clone();
        }

        public static void SetPlayerHeroEntity(byte pid, ulong heroEntityId, string heroType = null)
        {
            if (pid < 1 || pid > 3) return;
            if (heroEntityId != 0UL)
            {
                for (byte s = 1; s <= 3; s++)
                {
                    if (s != pid && _multiHeroStates[s].HeroEntityId == heroEntityId)
                        _multiHeroStates[s].HeroEntityId = 0UL;
                }
            }

            var slot = _multiHeroStates[pid];
            slot.HeroEntityId = heroEntityId;
            string norm = NormalizeSupportedHeroType(heroType);
            if (norm != null)
                slot.HeroType = norm;
            if (heroEntityId != 0UL)
            {
                slot.RespawnPending = false;
                slot.RespawnHeroType = null;
                slot.RespawnDueGameTime = 0;
            }
        }

        public static void RecordMultiHeroDeath(byte pid, string heroType, int finalExperience, int dueGameTimeMs)
        {
            if (pid < 1 || pid > 3) return;
            string norm = NormalizeSupportedHeroType(heroType);
            if (norm == null) return;

            var slot = _multiHeroStates[pid];
            if (slot.HeroType == null)
                slot.HeroType = norm;
            slot.HeroEntityId = 0UL;
            if (finalExperience > slot.Experience)
                slot.Experience = finalExperience;
            slot.RespawnPending = true;
            slot.RespawnHeroType = norm;
            slot.RespawnDueGameTime = Math.Max(0, dueGameTimeMs);
        }

        public static void ClearMultiHeroPendingRespawn(byte pid)
        {
            if (pid < 1 || pid > 3) return;
            var slot = _multiHeroStates[pid];
            slot.RespawnPending = false;
            slot.RespawnHeroType = null;
            slot.RespawnDueGameTime = 0;
        }

        public static bool TryGetLocalHeroRespawnCountdown(
            byte pid,
            int currentGameTimeMs,
            out string heroType,
            out int remainingSeconds)
        {
            heroType = null;
            remainingSeconds = 0;
            if (pid < 1 || pid > 3) return false;
            var slot = _multiHeroStates[pid];
            if (!slot.RespawnPending) return false;
            string norm = NormalizeSupportedHeroType(slot.RespawnHeroType ?? slot.HeroType);
            if (norm == null) return false;

            heroType = norm;
            int remMs = Math.Max(0, slot.RespawnDueGameTime - currentGameTimeMs);
            remainingSeconds = (int)Math.Ceiling(remMs / 1000.0);
            return true;
        }

        public static byte ResolveHeroOwnerSlot(DXEntity hero)
        {
            if (hero == null) return 1;
            if (FactionOwnershipTracker.IsInitialized)
            {
                byte tracked = FactionOwnershipTracker.GetOwner(hero.ID);
                if (tracked >= 1 && tracked <= 3)
                    return tracked;
            }
            for (byte pid = 1; pid <= 3; pid++)
            {
                if (_multiHeroStates[pid].HeroEntityId == hero.ID)
                    return pid;
            }
            return FactionOwnershipTracker.IsInitialized
                ? FactionOwnershipTracker.ResolveOrAssignOwner(hero)
                : (byte)1;
        }

        public static int CalculateHeroLevelFromThresholds(int experience, System.Collections.Generic.IList<int> thresholds)
        {
            if (experience < 0) experience = 0;
            if (thresholds == null || thresholds.Count == 0)
                return 0;
            int lvl = 0;
            for (int i = 0; i < thresholds.Count && experience >= thresholds[i]; i++)
                lvl = i + 1;
            return lvl;
        }

        public static void UpdateMultiHeroExperienceAndLevel(
            byte pid,
            int entityExperience,
            System.Collections.Generic.IList<int> thresholds,
            out int syncedExperience,
            out int newLevel,
            out bool leveledUp)
        {
            syncedExperience = Math.Max(0, entityExperience);
            newLevel = 0;
            leveledUp = false;
            if (pid < 1 || pid > 3) return;

            var slot = _multiHeroStates[pid];
            if (syncedExperience < slot.Experience)
                syncedExperience = slot.Experience;
            else
                slot.Experience = syncedExperience;

            newLevel = CalculateHeroLevelFromThresholds(syncedExperience, thresholds);
            if (!_multiHeroLevelObserved[pid])
            {
                _multiHeroLevelObserved[pid] = true;
                slot.Level = newLevel;
                leveledUp = false;
                return;
            }

            if (newLevel > slot.Level)
                leveledUp = true;
            if (newLevel != slot.Level)
                slot.Level = newLevel;
        }

        public static int GetMaxObservedMultiHeroLevel()
        {
            int maxLvl = 0;
            for (byte pid = 1; pid <= 3; pid++)
            {
                if (_multiHeroStates[pid].Level > maxLvl)
                    maxLvl = _multiHeroStates[pid].Level;
            }
            return maxLvl;
        }

        public static bool HasAnyMultiHeroStateData()
        {
            for (byte pid = 1; pid <= 3; pid++)
            {
                var s = _multiHeroStates[pid];
                if (!string.IsNullOrEmpty(s.HeroType)
                    || s.HeroEntityId != 0UL
                    || s.Level != 0
                    || s.Experience != 0
                    || s.RespawnPending)
                {
                    return true;
                }
            }
            return false;
        }

        public static string SerializeMultiHeroStates()
        {
            var sb = new System.Text.StringBuilder(160);
            for (byte pid = 1; pid <= 3; pid++)
            {
                var s = _multiHeroStates[pid];
                if (string.IsNullOrEmpty(s.HeroType)
                    && s.HeroEntityId == 0UL
                    && s.Level == 0
                    && s.Experience == 0
                    && !s.RespawnPending)
                {
                    continue;
                }

                if (sb.Length > 0) sb.Append('|');
                sb.Append(pid);
                sb.Append(':');
                sb.Append(s.HeroType ?? string.Empty);
                sb.Append(':');
                sb.Append(s.HeroEntityId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                sb.Append(':');
                sb.Append(s.Level.ToString(System.Globalization.CultureInfo.InvariantCulture));
                sb.Append(':');
                sb.Append(s.Experience.ToString(System.Globalization.CultureInfo.InvariantCulture));
                sb.Append(':');
                sb.Append(s.RespawnPending ? '1' : '0');
                sb.Append(':');
                sb.Append(s.RespawnHeroType ?? string.Empty);
                sb.Append(':');
                sb.Append(s.RespawnDueGameTime.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        public static void DeserializeMultiHeroStates(string raw)
        {
            ResetMultiHeroStateArrays();
            if (string.IsNullOrWhiteSpace(raw))
                return;

            string[] entries = raw.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < entries.Length; i++)
            {
                string[] cols = entries[i].Split(':');
                if (cols.Length < 8) continue;
                if (!byte.TryParse(cols[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out byte pid)
                    || pid < 1 || pid > 3)
                {
                    continue;
                }

                var s = _multiHeroStates[pid];
                s.HeroType = NormalizeSupportedHeroType(cols[1]);
                ulong.TryParse(cols[2], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out s.HeroEntityId);
                int.TryParse(cols[3], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out s.Level);
                int.TryParse(cols[4], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out s.Experience);
                s.RespawnPending = cols[5] == "1";
                s.RespawnHeroType = NormalizeSupportedHeroType(cols[6]);
                int.TryParse(cols[7], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out s.RespawnDueGameTime);
                if (s.HeroEntityId != 0UL || s.Experience > 0 || s.Level > 0 || s.RespawnPending)
                    _multiHeroLevelObserved[pid] = true;
            }
        }

        public static void SaveMultiHeroStatesToScriptVariables()
        {
            var vars = GameBridge.GetCurrentLevelScriptVariables();
            if (vars == null) return;
            string serialized = SerializeMultiHeroStates();
            if (string.IsNullOrEmpty(serialized))
                vars.Remove(MultiHeroStateScriptVarKey);
            else
                vars[MultiHeroStateScriptVarKey] = serialized;
        }

        public static void RestoreMultiHeroStatesFromScriptVariables()
        {
            var vars = GameBridge.GetCurrentLevelScriptVariables();
            if (vars != null && vars.TryGetValue(MultiHeroStateScriptVarKey, out object raw) && raw is string s)
                DeserializeMultiHeroStates(s);
            else
                ResetMultiHeroStateArrays();
        }

        public static void ResetMultiHeroStateArrays()
        {
            for (int i = 1; i <= 3; i++)
            {
                _multiHeroStates[i] = new PlayerHeroSlotState();
                _multiHeroLevelObserved[i] = false;
            }
        }

        public readonly struct HeroScriptEntry
        {
            public readonly string Cond;
            public readonly string Src;
            public readonly string Label;

            public HeroScriptEntry(string cond, string src, string label)
            {
                Cond = cond;
                Src = src;
                Label = label;
            }
        }

        public static bool IsHeroSelectionChooseOptionAction(object chooseAction)
        {
            if (chooseAction == null)
                return false;

            var samples = new System.Collections.Generic.List<HeroScriptEntry>();
            void Visit(object act)
            {
                if (act == null) return;
                GameBridge.ReadActionCodeFields(act, out string cond, out string src);
                string label = GameBridge.GetCustomActionOptionLabel(act, chooseAction);
                samples.Add(new HeroScriptEntry(cond, src, label));
                foreach (object child in GameBridge.GetActionChildren(act, executableOnly: false))
                    Visit(child);
            }

            foreach (object rootChild in GameBridge.GetActionChildren(chooseAction, executableOnly: false))
                Visit(rootChild);

            return IsHeroSelectionScriptEntries(samples);
        }

        public static bool IsHeroSelectionScriptEntries(
            System.Collections.Generic.IEnumerable<HeroScriptEntry> entries)
        {
            if (entries == null)
                return false;

            bool hasHeroAssign = false;
            foreach (var item in entries)
            {
                string cond = item.Cond ?? string.Empty;
                string src = item.Src ?? string.Empty;
                string lbl = item.Label ?? string.Empty;

                if (ContainsAnyToken(src, "ApplyRules", "EndGame", "DamageAll", "CureAll",
                        "GiveGold", "GiveWood", "GiveStone", "GiveIron", "GiveOil", "GiveEntities")
                    || src.IndexOf("\u79d1\u6280\u70b9", StringComparison.Ordinal) >= 0)
                {
                    return false;
                }

                if (ContainsAnyToken(lbl, "\u7b80\u5355", "\u666e\u901a", "\u56f0\u96be", "\u5669\u68a6", "\u5730\u7262"))
                    return false;

                if (src.IndexOf("CustomStartUnits_HA", StringComparison.OrdinalIgnoreCase) >= 0
                    || src.IndexOf("CustomStartUnits_HB", StringComparison.OrdinalIgnoreCase) >= 0
                    || cond.IndexOf("CustomStartUnits_HA", StringComparison.OrdinalIgnoreCase) >= 0
                    || cond.IndexOf("CustomStartUnits_HB", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    hasHeroAssign = true;
                }
            }
            return hasHeroAssign;
        }

        public static bool IsDifficultyChooseOptionAction(object chooseAction)
        {
            if (chooseAction == null)
                return false;

            GameBridge.ReadActionWindowMessage(chooseAction, out object winMsg, out _);
            string title = winMsg != null
                ? (GameBridge.TypeZXWindowMessage?.GetProperty("Title")?.GetValue(winMsg, null) as string ?? string.Empty)
                : string.Empty;

            var labels = new System.Collections.Generic.List<string>(8);
            foreach (object rootChild in GameBridge.GetActionChildren(chooseAction, executableOnly: false))
            {
                string lbl = GameBridge.GetCustomActionOptionLabel(rootChild, chooseAction);
                if (!string.IsNullOrEmpty(lbl))
                    labels.Add(lbl);
            }

            return IsDifficultySelectionChoice(title, labels.ToArray());
        }

        public static bool IsDifficultySelectionChoice(string title, string[] optionLabels)
        {
            int hits = 0;
            if (optionLabels != null)
            {
                for (int i = 0; i < optionLabels.Length; i++)
                {
                    string lbl = optionLabels[i];
                    if (!string.IsNullOrEmpty(lbl)
                        && ContainsAnyToken(lbl, "\u7b80\u5355", "\u666e\u901a", "\u56f0\u96be", "\u5669\u68a6", "\u5730\u7262",
                            "Easy", "Normal", "Hard", "Nightmare", "Hell"))
                    {
                        hits++;
                    }
                }
            }
            if (hits >= 3) return true;
            return !string.IsNullOrEmpty(title)
                && (title.IndexOf("\u96be\u5ea6", StringComparison.Ordinal) >= 0
                    || title.IndexOf("Difficulty", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static bool ContainsAnyToken(string text, params string[] tokens)
        {
            if (string.IsNullOrEmpty(text) || tokens == null) return false;
            for (int i = 0; i < tokens.Length; i++)
            {
                if (text.IndexOf(tokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        public static void ExecuteSyncedTechShopPurchase(Commands.NetCommand netCmd)
        {
            if (netCmd == null || netCmd.ExecutorEntityIds == null || netCmd.ExecutorEntityIds.Length == 0)
                return;

            int[] path = ParseTechShopPath(netCmd.BuildingTypeName);
            if (path == null || path.Length == 0)
                return;

            DXEntity executor = DXGame.Current?.GetEntityByID(netCmd.ExecutorEntityIds[0]);
            if (executor == null || executor.Disposed || !GameBridge.IsEntityAlive(executor))
                return;

            object customCmd = GameBridge.ResolveReplayCommand(
                netCmd.CommandId,
                "ZX.Commands.ZXCustomCommand",
                0,
                executor,
                out _);
            if (customCmd == null)
                return;

            object script = GameBridge.GetCustomCommandScript(customCmd);
            if (script == null)
                return;

            bool multiFaction = CoopSessionManager.IsMultiFactionActive && FactionContextManager.IsInitialized;
            System.Collections.Generic.HashSet<int> preUnlocked = null;
            if (multiFaction)
            {
                var buyerLedger = FactionContextManager.GetLedger(netCmd.PlayerId);
                if (buyerLedger != null && buyerLedger.OnlyOneExecutedCommands.Count > 0)
                    preUnlocked = new System.Collections.Generic.HashSet<int>(buyerLedger.OnlyOneExecutedCommands.Keys);
            }

            _inTechShopReplay = true;
            _replayShopPath = path;
            _replayShopCursor = 0;
            _replayShopPlayerId = netCmd.PlayerId;
            CustomLevelRuntimeManager.SetInvokerPidInScriptVariables(netCmd.PlayerId);
            CustomLevelRuntimeManager.EnterExplicitPerPlayerContext();
            CustomLevelRuntimeManager.EnterScriptScope();
            try
            {
                if (multiFaction)
                    CustomLevelRuntimeManager.ExecuteForTargetFaction(netCmd.PlayerId, () => GameBridge.ExecuteZxScript(script, null));
                else
                    GameBridge.ExecuteZxScript(script, null);

                if (multiFaction)
                {
                    var buyerLedger = FactionContextManager.GetLedger(netCmd.PlayerId);
                    if (buyerLedger != null && buyerLedger.OnlyOneExecutedCommands.Count > 0)
                    {
                        var newlyAdded = new System.Collections.Generic.List<int>();
                        foreach (var kv in buyerLedger.OnlyOneExecutedCommands)
                        {
                            if (kv.Value > 0 && (preUnlocked == null || !preUnlocked.Contains(kv.Key)))
                                newlyAdded.Add(kv.Key);
                        }
                        for (int i = 0; i < newlyAdded.Count; i++)
                            FactionContextManager.GrantOnlyOneCommandToAllAlivePlayers(newlyAdded[i]);
                    }
                    FactionContextManager.RecalculateAllFactions();
                }

                if (netCmd.PlayerId != Patches.CommandInterceptor.LocalPlayerId)
                {
                    string ptsText = "0";
                    var vars = GameBridge.GetCurrentLevelScriptVariables();
                    if (vars != null && vars.TryGetValue("\u79d1\u6280\u70b9", out object ptsObj) && ptsObj != null)
                        ptsText = Convert.ToString(ptsObj, System.Globalization.CultureInfo.InvariantCulture);
                    GameBridge.ShowTopBanner(
                        Loc.F("custom.16200_ally_tech", netCmd.PlayerId, ptsText),
                        System.Drawing.Color.Gold,
                        2500);
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[16200] TechShop deterministic replay failed: {ex.Message}");
            }
            finally
            {
                CustomLevelRuntimeManager.ExitScriptScope();
                CustomLevelRuntimeManager.ExitExplicitPerPlayerContext();
                _inTechShopReplay = false;
                _replayShopPath = null;
                _replayShopCursor = 0;
                _replayShopPlayerId = 0;
            }
        }

        private static int[] ParseTechShopPath(string payload)
        {
            if (string.IsNullOrEmpty(payload))
                return null;
            const string prefix = "TECHSHOP:";
            string body = payload.StartsWith(prefix, StringComparison.Ordinal)
                ? payload.Substring(prefix.Length)
                : payload;
            if (string.IsNullOrEmpty(body))
                return null;

            string[] tokens = body.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            var list = new System.Collections.Generic.List<int>(tokens.Length);
            for (int i = 0; i < tokens.Length; i++)
            {
                if (int.TryParse(tokens[i], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int v))
                    list.Add(v);
            }
            return list.Count > 0 ? list.ToArray() : null;
        }

        public static ulong ComputeSynced16200StateHash()
        {
            ulong h = 14695981039346656037UL;
            try
            {
                var vars = GameBridge.GetCurrentLevelScriptVariables();
                if (vars != null)
                {
                    foreach (string key in new[]
                    {
                        OneSixTwoZeroZeroCoreInterop.BurstStateScriptVarKey,
                        MultiHeroStateScriptVarKey,
                        StartUnitsAppliedScriptVarKey,
                        "\u79d1\u6280\u70b9",
                        "HeroLevel_Current",
                        "HeroDead",
                        "HeroRespawn_Hours"
                    })
                    {
                        h = MixHashStr(h, key);
                        if (vars.TryGetValue(key, out object v) && v != null)
                            h = MixHashStr(h, Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture));
                        else
                            h = MixHashStr(h, "<missing>");
                    }
                    h = MixHashStr(h, SerializeMultiHeroStates());
                }
            }
            catch { }
            return h;
        }

        private static ulong MixHashStr(ulong h, string s)
        {
            if (!string.IsNullOrEmpty(s))
            {
                for (int i = 0; i < s.Length; i++)
                {
                    char c = s[i];
                    h ^= (byte)(c & 0xFF);
                    h *= 1099511628211UL;
                    h ^= (byte)(c >> 8);
                    h *= 1099511628211UL;
                }
            }
            h ^= 0x5Au;
            h *= 1099511628211UL;
            return h;
        }

        internal static void MarkFinalSwarmTriggered()
        {
            _finalSwarmTriggered = true;
        }

        internal static void ClearEnvironmentProbeCaches()
        {
            _cachedRulesModActiveValid = false;
            _cachedRulesModActive = false;
            _cachedRulesModActiveEpoch = -1;
            _cachedRulesModActiveWallMs = 0L;
            _cachedWorkshopMapLevel = null;
            _cachedWorkshopMapLevelId = 0UL;
            _cachedWorkshopMapCcMatches = false;
            _cachedWorkshopMapResult = false;
            _cachedWorkshopMapScriptVarCount = -1;
            ModLoaderCompat.InvalidateActiveModIdsCache();
        }

        /// <summary>
        /// Clears runtime state accumulated during a live match or snapshot reload.
        /// </summary>
        public static void ResetRuntimeState()
        {
            _finalSwarmTriggered = false;
            _lastScaledHitTick = -1;
            _hitSeqWithinTick = 0;
            ClearEnvironmentProbeCaches();
            ResetMultiHeroStateArrays();
            EndLocalTechShopBrowsing();
            _inTechShopReplay = false;
            _replayShopPath = null;
            _replayShopCursor = 0;
            _replayShopPlayerId = 0;
        }

        /// <summary>
        /// Clears all session-scoped 16200 state when leaving a room or stopping a session.
        /// </summary>
        public static void ResetSessionState()
        {
            _testOverrideActive = null;
            _probedCoreAssembly = false;
            _probedCoreAssemblyEpoch = -1;
            _finalSwarmTriggered = false;
            _noSplitEnabled = true;
            _lastScaledHitTick = -1;
            _hitSeqWithinTick = 0;
            ClearEnvironmentProbeCaches();
            ResetMultiHeroStateArrays();
            EndLocalTechShopBrowsing();
            _inTechShopReplay = false;
            _replayShopPath = null;
            _replayShopCursor = 0;
            _replayShopPlayerId = 0;
        }
    }
}
