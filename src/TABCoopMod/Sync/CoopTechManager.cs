using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Localization;
using TABCoopMod.Patches;
using ZX;

namespace TABCoopMod.Sync
{
    public enum CoopTechKind : byte
    {
        GridMobility = 0,
        ShockSuppression = 1,
        MechOilEfficiency = 2,
        AcidResistantCoating = 3
    }

    public static class CoopTechBit
    {
        public const byte GridMobility         = 1 << 0;
        public const byte ShockSuppression     = 1 << 1;
        public const byte MechOilEfficiency    = 1 << 2;
        public const byte AcidResistantCoating = 1 << 3;
    }

    public sealed class CoopTechSpec
    {
        public CoopTechKind Kind;
        public byte Bit;
        public int CommandId;
        public int GoldCost;
        public float BuildingTimeFactor; // Technology duration(s) = Round(1.4 * BuildingTimeFactor * 50)
        public int ResearchSeconds;
        public int Order;
        public int PreferredPanelPosition;
        public int AssignedPanelPosition;
        public bool HasResolvedPanelPosition;
        public Func<Type> GetAvailableForType;
        public Func<Type> GetBuildingRequisiteType;
        public Func<Type> GetCommandRequisiteType;
        public Func<Type> GetIconEntityType;
        public Func<Type> GetFallbackIconEntityType;
        public string TitleEn;
        public string TitleZh;
        public string DescEn;
        public string DescZh;
        public string CompleteEn;
        public string CompleteZh;
        public object CommandInstance;
    }

    /// <summary>
    /// Central state, registry, deterministic energy-grid mirror, and persistence manager for
    /// the Co-op Extended Tech Tree (Doc 25):
    ///   1. Grid Mobility (SoldiersCenter, prereq StoneWorkshop, 800g/40s): +15% unit speed in allied
    ///      energy grid (additive with Sniper speed Mayor), permanently +30% after TheAcademy is built.
    ///   2. Electromagnetic Suppression (Foundry, prereq TechShockingTower, 1600g/50s): ShockingTower
    ///      hits reduce target attack frequency by 30% (period * 10/7) for 5s (150 ticks); permanently
    ///      affects Bosses (ZombieGiant / ZombieMutant) after TheSpire is built.
    ///   3. Oil Conservation (AdvancedUnitCenter, 2000g/55s): halves mechanical unit ongoing oil
    ///      upkeep via exact integer aggregation Ceil(rawOil / 2) (units only, buildings unchanged).
    ///   4. Acid-Resistant Coating (TheTransmutator, 1200g/45s): 40% multiplicative ZombieVenom
    ///      damage reduction (damage * 60 / 100, min 1) for all player units and buildings.
    ///
    /// Strictly gated to Mod-created survival maps under:
    ///   - Multi-Faction Balanced / BalancedPlus
    ///   - Archon BalancedPlus
    /// Completely inert for Vanilla presets, Archon Balanced, singleplayer, and non-Mod maps.
    /// </summary>
    public static class CoopTechManager
    {
        public const string ScriptVarKey = "TABCoop_CoopTechState";
        private const byte StateFormatVersion = 1;

        // Deterministic fixed command IDs (positive, unique, collision-free with vanilla DXHelper_HashCode)
        public const int CmdId_GridMobility         = 0x6C4A1001;
        public const int CmdId_ShockSuppression     = 0x6C4A1002;
        public const int CmdId_MechOilEfficiency    = 0x6C4A1003;
        public const int CmdId_AcidResistantCoating = 0x6C4A1004;

        // Balance tuning constants (Doc 25)
        public const float GridSpeedBonusBase       = 0.15f;
        public const float GridSpeedBonusAcademy    = 0.30f;
        public const int ShockSlowDurationTicks     = 150;  // 5.0 seconds @ 30 Hz
        public const int VenomDamageRetainedPct     = 60;   // 40% resistance => 60% damage retained

        private static readonly CoopTechSpec[] _specs =
        {
            new CoopTechSpec
            {
                Kind = CoopTechKind.GridMobility,
                Bit = CoopTechBit.GridMobility,
                CommandId = CmdId_GridMobility,
                GoldCost = 800,
                BuildingTimeFactor = 40f / 70f,
                ResearchSeconds = 40,
                Order = 910,
                PreferredPanelPosition = 6,
                GetAvailableForType = () => GameBridge.TypeSoldiersCenter,
                GetBuildingRequisiteType = () => GameBridge.TypeStoneWorkshop,
                GetCommandRequisiteType = () => null,
                GetIconEntityType = () => GameBridge.TypeEnergyWoodTower,
                GetFallbackIconEntityType = () => GameBridge.TypeTheSpire,
                TitleEn = "Grid Mobility",
                TitleZh = "电网机动",
                DescEn = "Increases movement speed of all your units by +15% inside the allied energy grid (additive with Mayor bonuses). Permanently upgrades to +30% once the team builds The Academy of Immortals.",
                DescZh = "我方所有单位（步兵与机械）在己方及盟友联合电网内移动速度 +15%（与移速市长加算生效）。团队建成不朽学院后永久自动提升至 +30%。",
                CompleteEn = "Grid Mobility researched! Units now move faster inside the allied energy grid.",
                CompleteZh = "「电网机动」研发完成！我方单位在联合电网内获得移速加成。"
            },
            new CoopTechSpec
            {
                Kind = CoopTechKind.ShockSuppression,
                Bit = CoopTechBit.ShockSuppression,
                CommandId = CmdId_ShockSuppression,
                GoldCost = 1600,
                BuildingTimeFactor = 50f / 70f,
                ResearchSeconds = 50,
                Order = 920,
                // Slot 5 (top-right, col 4 row 0) is strictly mutually exclusive with UndoBuilding
                // (UndoBuilding only shows while IsBeingBuilt && BuildingFactor==0; custom techs hide while building),
                // avoiding Foundry's slot 11 (TechAdvancedUnitCenter / TechMutant) and slot 10 (Repair).
                PreferredPanelPosition = 5,
                GetAvailableForType = () => GameBridge.TypeFoundry,
                GetBuildingRequisiteType = () => null,
                GetCommandRequisiteType = () => GameBridge.TypeTechShockingTower,
                GetIconEntityType = () => GameBridge.TypeShockingTower,
                GetFallbackIconEntityType = () => GameBridge.TypeTheSpire,
                TitleEn = "Electromagnetic Suppression",
                TitleZh = "电磁压制",
                DescEn = "Your Shocking Towers reduce hit enemies' attack frequency by 30% for 5s. Permanently affects Bosses (Giants & Mutants) once the team builds The Lightning Spire.",
                DescZh = "我方震荡塔命中目标后，使其攻击频率降低 30%，持续 5 秒。团队建成闪电尖塔后永久对 Boss（巨人与变异体）生效。",
                CompleteEn = "Electromagnetic Suppression researched! Shocking Towers now slow enemy attack frequency by 30%.",
                CompleteZh = "「电磁压制」研发完成！我方震荡塔现可降低受击目标 30% 攻击频率。"
            },
            new CoopTechSpec
            {
                Kind = CoopTechKind.MechOilEfficiency,
                Bit = CoopTechBit.MechOilEfficiency,
                CommandId = CmdId_MechOilEfficiency,
                GoldCost = 2000,
                BuildingTimeFactor = 55f / 70f,
                ResearchSeconds = 55,
                Order = 930,
                PreferredPanelPosition = 6,
                GetAvailableForType = () => GameBridge.TypeAdvancedUnitCenter,
                GetBuildingRequisiteType = () => null,
                GetCommandRequisiteType = () => null,
                GetIconEntityType = () => GameBridge.TypeOilPlatform,
                GetFallbackIconEntityType = () => GameBridge.TypeTheTransmutator,
                TitleEn = "Oil Conservation",
                TitleZh = "机械节油",
                DescEn = "Halves ongoing Oil upkeep for all your mechanical units (Lucifer, Thanatos, Titan; aggregated and rounded up to whole Oil). Applies to existing and future units.",
                DescZh = "我方所有机械单位（路西法、死神、泰坦）的石油持续消耗减半（按总消耗聚合向上取整，对存量与新造单位均生效；暂不影响建筑）。",
                CompleteEn = "Oil Conservation researched! Mechanical unit Oil upkeep halved.",
                CompleteZh = "「机械节油」研发完成！我方机械单位石油持续消耗已减半。"
            },
            new CoopTechSpec
            {
                Kind = CoopTechKind.AcidResistantCoating,
                Bit = CoopTechBit.AcidResistantCoating,
                CommandId = CmdId_AcidResistantCoating,
                GoldCost = 1200,
                BuildingTimeFactor = 45f / 70f,
                ResearchSeconds = 45,
                Order = 940,
                PreferredPanelPosition = 1,
                GetAvailableForType = () => GameBridge.TypeTheTransmutator,
                GetBuildingRequisiteType = () => null,
                GetCommandRequisiteType = () => null,
                GetIconEntityType = () => GameBridge.TypeZombieVenom,
                GetFallbackIconEntityType = () => GameBridge.TypeTheTransmutator,
                TitleEn = "Acid-Resistant Coating",
                TitleZh = "抗酸涂层",
                DescEn = "Grants 40% Acid/Venom damage resistance (multiplicative) to all your units and buildings against Infected Venom attacks.",
                DescZh = "我方全部单位与建筑获得 40% 酸液抗性（对喷毒者伤害乘算减免 40%）。",
                CompleteEn = "Acid-Resistant Coating researched! All units and buildings now resist 40% Venom damage.",
                CompleteZh = "「抗酸涂层」研发完成！我方全单位与建筑获得 40% 酸液抗性。"
            }
        };

        private static readonly Dictionary<int, CoopTechSpec> _specById = new Dictionary<int, CoopTechSpec>(4);
        private static readonly Dictionary<object, CoopTechSpec> _specByInstance = new Dictionary<object, CoopTechSpec>(4);
        private static bool _commandsRegistered;
        private static bool _baselineDumped;

        // Per-match deterministic state
        private static readonly byte[] _unlockedMask = new byte[4]; // index 1..3 (Archon uses index 1)
        public static bool AcademyEverCompleted { get; private set; }
        public static bool SpireEverCompleted { get; private set; }
        public static bool ForceFullGridMobilityBonus { get; set; }

        // ShockingTower slow-attack debuff table (simulation-thread owned; EntityId -> ExpireSimTick)
        private static readonly Dictionary<ulong, int> _shockSlowExpireTicks = new Dictionary<ulong, int>(256);
        private static int _lastShockPruneTick;

        // Pure deterministic energy grid mirror (immune to local OCellAreaCursor hover preview mutations)
        private static ushort[,] _realEnergyGrid;
        private static int _realEnergyGridNCells;
        private static readonly object _energyGridLock = new object();
        private static int[] _bfsVisitedEpoch = Array.Empty<int>();
        private static int[] _bfsQueueX = Array.Empty<int>();
        private static int[] _bfsQueueY = Array.Empty<int>();
        private static int _bfsEpoch;

        static CoopTechManager()
        {
            for (int i = 0; i < _specs.Length; i++)
                _specById[_specs[i].CommandId] = _specs[i];
        }

        /// <summary>
        /// Authoritative gate (Doc 25 Ch.2):
        /// Active ONLY on Mod-created survival levels under:
        ///   - Multi-Faction Balanced / BalancedPlus
        ///   - Archon BalancedPlus
        /// </summary>
        public static bool IsFeatureEnabled
        {
            get
            {
                if (ForceFullGridMobilityBonus || (_unlockedMask[1] | _unlockedMask[2] | _unlockedMask[3]) != 0)
                    return true;
                if (!FactionOwnershipTracker.IsModCreatedLevel)
                    return false;

                CoopBalancePreset preset = MultiWaveSwarmContext.ResolveEffectiveBalancePreset();
                bool isMultiFaction = CoopSessionManager.IsMultiFactionActive || MultiWaveSwarmContext.IsActive;
                if (isMultiFaction)
                    return preset == CoopBalancePreset.Balanced || preset == CoopBalancePreset.BalancedPlus;

                // Single-faction Archon BalancedPlus (including resumed Mod-created Archon BalancedPlus saves)
                return preset == CoopBalancePreset.BalancedPlus;
            }
        }

        public static bool AreCommandsRegistered => _commandsRegistered;

        public static CoopTechSpec[] AllSpecs => _specs;

        public static bool IsCustomTechCommandId(int commandId) => _specById.ContainsKey(commandId);

        public static bool TryGetSpecById(int commandId, out CoopTechSpec spec) =>
            _specById.TryGetValue(commandId, out spec);

        public static bool TryGetSpec(object cmd, out CoopTechSpec spec)
        {
            if (cmd == null)
            {
                spec = null;
                return false;
            }
            if (_specByInstance.TryGetValue(cmd, out spec))
                return true;
            return false;
        }

        public static CoopTechSpec GetSpec(CoopTechKind kind) => _specs[(int)kind];

        public static string GetLocalizedTitle(CoopTechSpec spec)
        {
            if (spec == null) return string.Empty;
            return Loc.IsChinese ? spec.TitleZh : spec.TitleEn;
        }

        public static string GetLocalizedDescription(CoopTechSpec spec)
        {
            if (spec == null) return string.Empty;
            bool zh = Loc.IsChinese;
            string baseDesc = zh ? spec.DescZh : spec.DescEn;

            if (spec.Kind == CoopTechKind.GridMobility && AcademyEverCompleted)
            {
                baseDesc += Loc.T("tech.academy_note");
            }
            else if (spec.Kind == CoopTechKind.ShockSuppression && SpireEverCompleted)
            {
                baseDesc += Loc.T("tech.spire_note");
            }
            return baseDesc;
        }

        public static string GetLocalizedCompleteText(CoopTechSpec spec)
        {
            if (spec == null) return string.Empty;
            bool zh = Loc.IsChinese;
            if (spec.Kind == CoopTechKind.GridMobility && AcademyEverCompleted)
                return Loc.T("tech.mobility_academy_done");
            if (spec.Kind == CoopTechKind.ShockSuppression && SpireEverCompleted)
                return Loc.T("tech.shock_spire_done");
            return zh ? spec.CompleteZh : spec.CompleteEn;
        }

        public static DXProjectImage GetTechIcon(CoopTechSpec spec)
        {
            if (spec == null) return null;
            DXProjectImage img = GameBridge.GetEntityPortraitImageByType(spec.GetIconEntityType?.Invoke());
            if (img == null && spec.GetFallbackIconEntityType != null)
                img = GameBridge.GetEntityPortraitImageByType(spec.GetFallbackIconEntityType.Invoke());
            return img;
        }

        /// <summary>
        /// Instantiates and registers the 4 native ZX.Commands.Technology instances into ZXGame.#=zCj$vlp8=
        /// without cross-assembly inheritance of internal types (CLR 4.6 rule #3).
        /// Safe to call multiple times (idempotent).
        /// </summary>
        public static void EnsureCommandsRegistered()
        {
            var allCmds = GameBridge.GetAllGameCommandsList();
            if (allCmds == null) return;

            if (!_commandsRegistered)
            {
                _specByInstance.Clear();
                for (int i = 0; i < _specs.Length; i++)
                {
                    var spec = _specs[i];
                    object existing = GameBridge.GetCommandById(spec.CommandId);
                    object cmd = existing ?? GameBridge.CreateCoopTechCommandInstance(spec.CommandId);
                    if (cmd == null)
                    {
                        ModLogger.Error($"[CoopTech] Failed to instantiate command for {spec.Kind} (ID=0x{spec.CommandId:X}).");
                        continue;
                    }

                    spec.CommandInstance = cmd;
                    _specByInstance[cmd] = spec;
                    ApplyParamsForSpec(spec);

                    if (existing == null)
                        allCmds.Add(cmd);
                }

                _commandsRegistered = true;
                ModLogger.Info($"[CoopTech] Registered {_specByInstance.Count}/4 custom Technology commands into ZXGame command catalog.");
            }
            else
            {
                // Re-ensure instances are still present and params populated after rule reloads
                for (int i = 0; i < _specs.Length; i++)
                {
                    var spec = _specs[i];
                    if (spec.CommandInstance == null) continue;
                    if (!allCmds.Contains(spec.CommandInstance))
                        allCmds.Add(spec.CommandInstance);
                    ApplyParamsForSpec(spec);
                }
            }

            if (!_baselineDumped)
            {
                _baselineDumped = true;
                GameBridge.DumpCoopTechBaselineParamsToLog();
            }
        }

        public static void ApplyParamsForSpec(CoopTechSpec spec)
        {
            if (spec?.CommandInstance == null) return;
            int effectivePanelPos = spec.HasResolvedPanelPosition
                ? spec.AssignedPanelPosition
                : spec.PreferredPanelPosition;
            GameBridge.PopulateCoopTechDefaultParams(
                spec.CommandInstance,
                spec.GoldCost,
                spec.BuildingTimeFactor,
                spec.Order,
                effectivePanelPos,
                spec.GetAvailableForType?.Invoke(),
                spec.GetBuildingRequisiteType?.Invoke(),
                GetLocalizedDescription(spec));
        }

        public static void Reset()
        {
            Array.Clear(_unlockedMask, 0, _unlockedMask.Length);
            AcademyEverCompleted = false;
            SpireEverCompleted = false;
            ForceFullGridMobilityBonus = false;
            _shockSlowExpireTicks.Clear();
            _lastShockPruneTick = 0;
            ClearDeterministicEnergyGrid();
            GameBridge.ClearCommandAttackCycleCache();
        }

        public static byte ResolveOwnerSlot(DXEntity entity)
        {
            if (CoopSessionManager.IsMultiFactionActive && FactionOwnershipTracker.IsInitialized)
            {
                byte pid = entity != null ? FactionOwnershipTracker.GetOwner(entity.ID) : (byte)0;
                if (pid >= 1 && pid <= 3) return pid;
                pid = entity != null ? FactionOwnershipTracker.ResolveOrAssignOwner(entity) : (byte)0;
                if (pid >= 1 && pid <= 3) return pid;
            }
            return 1;
        }

        public static bool HasTechFast(byte playerSlot, byte techBit)
        {
            if (playerSlot < 1 || playerSlot > 3) playerSlot = 1;
            return (_unlockedMask[playerSlot] & techBit) != 0;
        }

        public static bool HasTech(byte playerSlot, CoopTechKind kind)
        {
            return HasTechFast(playerSlot, _specs[(int)kind].Bit);
        }

        public static void MarkTechUnlocked(byte playerSlot, CoopTechKind kind)
        {
            if (playerSlot < 1 || playerSlot > 3) playerSlot = 1;
            var spec = _specs[(int)kind];
            bool wasSet = (_unlockedMask[playerSlot] & spec.Bit) != 0;
            _unlockedMask[playerSlot] |= spec.Bit;

            if (CoopSessionManager.IsMultiFactionActive && FactionContextManager.IsInitialized)
            {
                var ledger = FactionContextManager.GetLedger(playerSlot);
                if (ledger != null && (!ledger.OnlyOneExecutedCommands.TryGetValue(spec.CommandId, out int c) || c <= 0))
                    ledger.OnlyOneExecutedCommands[spec.CommandId] = 1;
            }
            else
            {
                var dict = GameBridge.GetLevelOnlyOneCommandsDict();
                if (dict != null && (!dict.TryGetValue(spec.CommandId, out int c) || c <= 0))
                    dict[spec.CommandId] = 1;
            }

            if (!wasSet)
                ModLogger.Info($"[CoopTech] P{playerSlot} unlocked {spec.Kind} (ID=0x{spec.CommandId:X}).");
        }

        /// <summary>
        /// Re-synchronizes fast bitmasks with authoritative OnlyOneExecutedCommandsFinished dicts
        /// (both Multi-Faction ledgers and Archon ZXLevelState).
        /// </summary>
        public static void SyncUnlockedMasksFromAuthority()
        {
            if (CoopSessionManager.IsMultiFactionActive && FactionContextManager.IsInitialized)
            {
                for (byte p = 1; p <= 3; p++)
                {
                    var ledger = FactionContextManager.GetLedger(p);
                    if (ledger == null) continue;
                    for (int i = 0; i < _specs.Length; i++)
                    {
                        var sp = _specs[i];
                        bool inDict = ledger.OnlyOneExecutedCommands.TryGetValue(sp.CommandId, out int v) && v > 0;
                        bool inMask = (_unlockedMask[p] & sp.Bit) != 0;
                        if (inDict && !inMask)
                            _unlockedMask[p] |= sp.Bit;
                        else if (inMask && !inDict)
                            ledger.OnlyOneExecutedCommands[sp.CommandId] = 1;
                    }
                }
            }
            else
            {
                var dict = GameBridge.GetLevelOnlyOneCommandsDict();
                if (dict == null) return;
                for (int i = 0; i < _specs.Length; i++)
                {
                    var sp = _specs[i];
                    bool inDict = dict.TryGetValue(sp.CommandId, out int v) && v > 0;
                    bool inMask = (_unlockedMask[1] & sp.Bit) != 0;
                    if (inDict && !inMask)
                        _unlockedMask[1] |= sp.Bit;
                    else if (inMask && !inDict)
                        dict[sp.CommandId] = 1;
                }
            }
        }

        /// <summary>
        /// Checks whether any alive building belonging to <paramref name="ownerSlot"/> is already
        /// actively researching or has queued the given custom tech ID (prevents duplicate research
        /// across multiple SoldiersCenters / AdvancedUnitCenters).
        /// </summary>
        public static bool IsTechAlreadyInProgressForOwner(byte ownerSlot, int commandId, Type buildingType)
        {
            var game = DXGame.Current;
            if (game == null || buildingType == null) return false;

            bool isMultiFaction = CoopSessionManager.IsMultiFactionActive && FactionOwnershipTracker.IsInitialized;
            foreach (var ent in game.EntitiesOfType(buildingType))
            {
                if (ent == null || ent.Disposed) continue;
                if (!GameBridge.IsPlayerEntity(ent)) continue;
                if (isMultiFaction && FactionOwnershipTracker.ResolveOrAssignOwner(ent) != ownerSlot)
                    continue;

                object cmdable = GameBridge.GetCommandableObject(ent);
                if (cmdable == null) continue;

                object curCmd = GameBridge.GetCurrentCommandObject(cmdable);
                if (curCmd != null && GameBridge.GetCommandId(curCmd) == commandId)
                    return true;

                IList queued = GameBridge.GetOrdersQueued(cmdable);
                if (queued != null && queued.Count > 0)
                {
                    for (int i = 0; i < queued.Count; i++)
                    {
                        if (GameBridge.GetOrderCommandId(queued[i]) == commandId)
                            return true;
                    }
                }
            }
            return false;
        }

        public static bool HasOwnerUnlockedCommandType(byte ownerSlot, Type cmdType)
        {
            if (cmdType == null) return true;
            object cmd = GameBridge.GetCommandInstanceByType(cmdType);
            if (cmd == null) return false;
            int cmdId = GameBridge.GetCommandId(cmd);
            if (cmdId == 0) return false;

            if (CoopSessionManager.IsMultiFactionActive && FactionContextManager.IsInitialized)
                return FactionContextManager.HasUnlockedOnlyOneCommandForPlayer(ownerSlot, cmdId);

            var dict = GameBridge.GetLevelOnlyOneCommandsDict();
            return dict != null && dict.TryGetValue(cmdId, out int v) && v > 0;
        }

        // ====================================================================
        // Permanent Shared Wonder Milestones (Never Reverted on Destruction)
        // ====================================================================

        public static void MarkAcademyCompletedPermanently(bool notifyBanner = true)
        {
            if (AcademyEverCompleted) return;
            AcademyEverCompleted = true;
            ModLogger.Info("[CoopTech] Permanent milestone achieved: The Academy of Immortals completed -> Grid Mobility permanently upgraded to +30%!");

            if (notifyBanner && IsFeatureEnabled && !LockstepClock.LoadingLevel)
            {
                CommandExecutor.ShowBannerOutsideDet(Loc.T("tech.academy_upgrade_banner"), Color.Gold, 4500);
                CommandExecutor.RequestCommandPanelRefresh();
            }
        }

        public static void MarkSpireCompletedPermanently(bool notifyBanner = true)
        {
            if (SpireEverCompleted) return;
            SpireEverCompleted = true;
            ModLogger.Info("[CoopTech] Permanent milestone achieved: The Lightning Spire completed -> Electromagnetic Suppression now permanently affects Bosses!");

            if (notifyBanner && IsFeatureEnabled && !LockstepClock.LoadingLevel)
            {
                CommandExecutor.ShowBannerOutsideDet(Loc.T("tech.spire_upgrade_banner"), Color.Gold, 4500);
                CommandExecutor.RequestCommandPanelRefresh();
            }
        }

        /// <summary>
        /// Scans the loaded scene for already-completed TheAcademy / TheSpire so older saves
        /// seamlessly inherit the permanent Wonder upgrades.
        /// </summary>
        public static void ScanSceneForCompletedWonders()
        {
            var game = DXGame.Current;
            if (game == null) return;

            if (!AcademyEverCompleted && GameBridge.TypeTheAcademy != null)
            {
                foreach (var ent in game.EntitiesOfType(GameBridge.TypeTheAcademy))
                {
                    if (ent != null && !ent.Disposed && GameBridge.IsPlayerEntity(ent) && !GameBridge.IsBuildingBeingBuilt(ent))
                    {
                        MarkAcademyCompletedPermanently(notifyBanner: false);
                        break;
                    }
                }
            }

            if (!SpireEverCompleted && GameBridge.TypeTheSpire != null)
            {
                foreach (var ent in game.EntitiesOfType(GameBridge.TypeTheSpire))
                {
                    if (ent != null && !ent.Disposed && GameBridge.IsPlayerEntity(ent) && !GameBridge.IsBuildingBeingBuilt(ent))
                    {
                        MarkSpireCompletedPermanently(notifyBanner: false);
                        break;
                    }
                }
            }
        }

        // ====================================================================
        // ShockingTower -30% Attack Frequency Debuff Table
        // ====================================================================

        public static void ApplyShockSlowAtk(DXEntity shockingTower, DXEntity zombieTarget)
        {
            if (!IsFeatureEnabled || shockingTower == null || zombieTarget == null)
                return;

            byte owner = ResolveOwnerSlot(shockingTower);
            if (!HasTechFast(owner, CoopTechBit.ShockSuppression))
                return;

            if (GameBridge.IsBossZombieType(zombieTarget.GetType()) && !SpireEverCompleted)
                return;

            int curTick = DXGame.Current?.IAIterationInt ?? 0;
            _shockSlowExpireTicks[zombieTarget.ID] = curTick + ShockSlowDurationTicks;

            if (curTick - _lastShockPruneTick >= 300 || curTick < _lastShockPruneTick)
            {
                _lastShockPruneTick = curTick;
                PruneExpiredShockDebuffs(curTick);
            }
        }

        public static bool IsShockSlowAtkActive(ulong zombieEntityId, int curTick)
        {
            if (_shockSlowExpireTicks.Count == 0)
                return false;
            if (_shockSlowExpireTicks.TryGetValue(zombieEntityId, out int expireTick))
            {
                if (curTick <= expireTick)
                    return true;
                _shockSlowExpireTicks.Remove(zombieEntityId);
            }
            return false;
        }

        public static void NotifyEntityDeadOrDisposed(ulong entityId)
        {
            if (entityId != 0UL && _shockSlowExpireTicks.Count > 0)
                _shockSlowExpireTicks.Remove(entityId);
        }

        private static void PruneExpiredShockDebuffs(int curTick)
        {
            if (_shockSlowExpireTicks.Count == 0) return;
            var expired = new List<ulong>(32);
            foreach (var kv in _shockSlowExpireTicks)
            {
                if (kv.Value < curTick)
                    expired.Add(kv.Key);
            }
            for (int i = 0; i < expired.Count; i++)
                _shockSlowExpireTicks.Remove(expired[i]);
        }

        // ====================================================================
        // Deterministic Preview-Free Allied Energy Grid Mirror
        // ====================================================================

        public static void ClearDeterministicEnergyGrid()
        {
            lock (_energyGridLock)
            {
                _realEnergyGrid = null;
                _realEnergyGridNCells = 0;
            }
        }

        /// <summary>
        /// Zeroes _realEnergyGrid cleanly at Step 0 of EnergyGridMultiBasePatch so Steps 1-2 incremental
        /// real-transferer stamps accumulate onto a fresh grid (never stale/double-counted and never
        /// reading back a concurrently preview-polluted vanilla MapLayers.EnergyGrid).
        /// </summary>
        public static void ZeroCleanEnergyGrid(int nCells)
        {
            if (nCells <= 0) return;
            lock (_energyGridLock)
            {
                if (_realEnergyGrid == null || _realEnergyGrid.GetLength(0) != nCells || _realEnergyGrid.GetLength(1) != nCells)
                    _realEnergyGrid = new ushort[nCells, nCells];
                else
                    Array.Clear(_realEnergyGrid, 0, _realEnergyGrid.Length);
                _realEnergyGridNCells = nCells;
            }
        }

        /// <summary>
        /// Prunes terrain-blocked and orphan (no 4-neighbor clean path to any CommandCenter) cells
        /// directly inside _realEnergyGrid within [loX..hiX, loY..hiY]. Runs completely independently
        /// of vanilla MapLayers.EnergyGrid so concurrent main-thread OCellAreaCursor hover previews
        /// can never be baked into _realEnergyGrid.
        /// </summary>
        public static void PruneCleanEnergyGridOrphans(ZXTerrainResourceType[,] terrain, int loX, int hiX, int loY, int hiY)
        {
            if (terrain == null) return;
            var ccCells = CollectEnergyAnchorCells();
            lock (_energyGridLock)
            {
                var grid = _realEnergyGrid;
                if (grid == null) return;
                int nCells = Math.Min(grid.GetLength(0), grid.GetLength(1));
                if (nCells <= 0) return;
                int minX = Math.Max(0, loX);
                int maxX = Math.Min(nCells - 1, hiX);
                int minY = Math.Max(0, loY);
                int maxY = Math.Min(nCells - 1, hiY);

                Point lastValid = new Point(-10, -10);
                for (int i = minX; i <= maxX; i++)
                {
                    for (int j = minY; j <= maxY; j++)
                    {
                        if (grid[i, j] == 0) continue;
                        var terr = terrain[i, j];
                        if (terr == ZXTerrainResourceType.Sea || terr == ZXTerrainResourceType.Mountain)
                        {
                            grid[i, j] = 0;
                            continue;
                        }
                        Point pt = new Point(i, j);
                        if (lastValid.DistanceManhattan(pt) <= 1)
                        {
                            lastValid = pt;
                            continue;
                        }
                        if (lastValid.X >= 0 && HasCleanEnergyPathBetweenLocked(grid, nCells, pt, lastValid))
                        {
                            lastValid = pt;
                            continue;
                        }
                        if (HasCleanEnergyPathToAnyTargetLocked(grid, nCells, pt, ccCells))
                        {
                            lastValid = pt;
                            continue;
                        }
                        grid[i, j] = 0;
                    }
                }
            }
        }

        /// <summary>
        /// Copies a clean (preview-free) engine energyGrid snapshot right after RebuildEnergyGrid /
        /// InitEnergyConnectivity completes.
        /// </summary>
        public static void SnapshotCleanEnergyGridFrom(uint[,] sourceEnergyGrid)
        {
            if (sourceEnergyGrid == null) return;
            int w = sourceEnergyGrid.GetLength(0);
            int h = sourceEnergyGrid.GetLength(1);
            if (w <= 0 || h <= 0) return;

            lock (_energyGridLock)
            {
                if (_realEnergyGrid == null || _realEnergyGrid.GetLength(0) != w || _realEnergyGrid.GetLength(1) != h)
                    _realEnergyGrid = new ushort[w, h];
                _realEnergyGridNCells = Math.Min(w, h);

                for (int x = 0; x < w; x++)
                {
                    for (int y = 0; y < h; y++)
                    {
                        uint v = sourceEnergyGrid[x, y];
                        _realEnergyGrid[x, y] = v >= ushort.MaxValue ? ushort.MaxValue : (ushort)v;
                    }
                }
            }
        }

        /// <summary>
        /// Rebuilds the preview-free _realEnergyGrid directly from completed CommandCenter and active
        /// CEnergyTransferer entities when TABModLoader triggers RebuildEnergyMap from DedicatedSimWorker
        /// while the player's local UI hover cursor has an active energy preview on the shared grid,
        /// or when bootstrapping a missing mirror off-main-thread during live gameplay.
        /// </summary>
        public static void RebuildCleanEnergyGridFromScene(DXEntity excludeEntity = null)
        {
            var game = DXGame.Current;
            var level = DXLevel.Current;
            int nCells = level?.NCells ?? DXWorldGrid.NCells;
            var terrain = GameBridge.GetTerrainResourceCells();
            if (game == null || nCells <= 0 || terrain == null)
                return;

            var clean = new ushort[nCells, nCells];
            int minX = nCells, maxX = -1, minY = nCells, maxY = -1;
            void ExpandBounds(Point c, int r)
            {
                int eff = r + 1;
                if (c.X - eff < minX) minX = c.X - eff;
                if (c.X + eff > maxX) maxX = c.X + eff;
                if (c.Y - eff < minY) minY = c.Y - eff;
                if (c.Y + eff > maxY) maxY = c.Y + eff;
            }

            var ccs = GameBridge.GetEnergyAnchorCommandCenters();
            for (int i = 0; i < ccs.Count; i++)
            {
                var cc = ccs[i];
                if (cc == null || cc.Disposed || !cc.InScene) continue;
                if (excludeEntity != null && ReferenceEquals(cc, excludeEntity)) continue;
                int r = GameBridge.GetEntityEnergyTransferRadius(cc);
                if (r > 0)
                {
                    StampCleanEnergyCircle(clean, terrain, nCells, cc.Cell, r, isCc: true);
                    ExpandBounds(cc.Cell, r);
                }
            }

            Type tEt = GameBridge.TypeCEnergyTransferer;
            if (tEt != null)
            {
                foreach (var comp in game.ComponentsOfType(tEt))
                {
                    var ent = comp?.Entity;
                    if (ent == null || ent.Disposed || !ent.InScene) continue;
                    if (excludeEntity != null && ReferenceEquals(ent, excludeEntity)) continue;
                    if (GameBridge.IsCommandCenter(ent)) continue;
                    if (!GameBridge.IsEntityEnabled(ent) || GameBridge.IsBuildingBeingBuilt(ent) || GameBridge.IsBuildingInfected(ent))
                        continue;
                    int r = GameBridge.GetEntityEnergyTransferRadius(ent);
                    if (r > 0)
                    {
                        StampCleanEnergyCircle(clean, terrain, nCells, ent.Cell, r, isCc: false);
                        ExpandBounds(ent.Cell, r);
                    }
                }
            }

            lock (_energyGridLock)
            {
                _realEnergyGrid = clean;
                _realEnergyGridNCells = nCells;
            }

            if (minX <= maxX && minY <= maxY)
                PruneCleanEnergyGridOrphans(terrain, minX, maxX, minY, maxY);
        }

        private static void StampCleanEnergyCircle(
            ushort[,] grid,
            ZXTerrainResourceType[,] terrain,
            int nCells,
            Point center,
            int radius,
            bool isCc)
        {
            int effRadius = radius + 1;
            int minX = Math.Max(0, center.X - effRadius);
            int maxX = Math.Min(nCells - 1, center.X + effRadius);
            int minY = Math.Max(0, center.Y - effRadius);
            int maxY = Math.Min(nCells - 1, center.Y + effRadius);
            long r2 = (long)effRadius * effRadius;
            for (int x = minX; x <= maxX; x++)
            {
                long dx = x - center.X;
                long dx2 = dx * dx;
                for (int y = minY; y <= maxY; y++)
                {
                    long dy = y - center.Y;
                    if (dx2 + dy * dy >= r2) continue;
                    var t = terrain[x, y];
                    if (t == ZXTerrainResourceType.Sea
                        || t == ZXTerrainResourceType.Mountain
                        || t == ZXTerrainResourceType.Wood
                        || (!isCc && !GameBridge.InvokeLevelSysIsCellPlayableForEnergy(x, y)))
                    {
                        continue;
                    }
                    if (grid[x, y] < ushort.MaxValue)
                        grid[x, y]++;
                }
            }
        }

        private static long _lastEnergyBootstrapWarnTs;

        internal static bool ShouldBootstrapCleanEnergyGridBeforeDelta(ushort[,] existingGrid, int nCells, bool energyInitDone)
        {
            if (!energyInitDone || nCells <= 0)
                return false;
            return existingGrid == null
                || existingGrid.GetLength(0) != nCells
                || existingGrid.GetLength(1) != nCells;
        }

        private static bool BootstrapCleanEnergyGridFromLiveState(object mapLayersInstance, int nCells, DXEntity excludeOnRemove)
        {
            uint[,] liveGrid = mapLayersInstance != null ? GameBridge.GetMapLayersEnergyGrid(mapLayersInstance) : null;
            if (liveGrid != null && liveGrid.GetLength(0) == nCells && liveGrid.GetLength(1) == nCells)
            {
                object savedCursor = GameBridge.SuspendLocalBuildCursorEnergyPreview();
                try
                {
                    if (savedCursor == null && GameBridge.HasActiveLocalBuildCursorEnergyPreview())
                        RebuildCleanEnergyGridFromScene(excludeOnRemove);
                    else
                        SnapshotCleanEnergyGridFrom(liveGrid);
                }
                finally
                {
                    if (savedCursor != null)
                        GameBridge.RestoreLocalBuildCursorEnergyPreview(savedCursor);
                }
            }
            else
            {
                RebuildCleanEnergyGridFromScene(excludeOnRemove);
            }

            var rebuilt = _realEnergyGrid;
            return rebuilt != null && rebuilt.GetLength(0) == nCells && rebuilt.GetLength(1) == nCells;
        }

        /// <summary>
        /// Applies an incremental non-preview (isPreview == false) energy update matching engine
        /// ZXSystemMapLayers.#=zMxZdonzH58cOsMui6Q== semantics, completely ignoring local cursor previews.
        /// </summary>
        public static void ApplyRealEnergyCellsDelta(
            object mapLayersInstance,
            DXEntity sourceEntity,
            Point center,
            int delta,
            int radius,
            bool isPreview)
        {
            if (isPreview)
                return;

            var terrain = GameBridge.GetTerrainResourceCells();
            int nCells = DXWorldGrid.NCells;
            if (terrain == null || nCells <= 0)
                return;

            bool initDone = mapLayersInstance != null && GameBridge.GetMapLayersEnergyInitDone(mapLayersInstance);

            // Defense-in-depth: if _realEnergyGrid was cleared after EnergyInitDone (e.g. an unexpected
            // post-load Reset), NEVER allocate an all-zero grid and stamp only this single incremental
            // delta (which would omit CommandCenter and black out the entire base). Bootstrap cleanly
            // from the already-updated MapLayers.EnergyGrid / scene and return without double-applying delta.
            if (ShouldBootstrapCleanEnergyGridBeforeDelta(_realEnergyGrid, nCells, initDone))
            {
                bool ok = BootstrapCleanEnergyGridFromLiveState(mapLayersInstance, nCells, delta < 0 ? sourceEntity : null);
                ModLogger.WarnThrottled(
                    ref _lastEnergyBootstrapWarnTs,
                    5000.0,
                    $"[CoopTech] _realEnergyGrid was missing during post-init UpdateEnergyCells (delta={delta}, entity={sourceEntity?.GetType().Name ?? "null"}); bootstrapped clean mirror from live state (ok={ok}).");
                return;
            }

            bool isCc = sourceEntity != null && GameBridge.IsCommandCenter(sourceEntity);
            int effRadius = radius + 1;

            lock (_energyGridLock)
            {
                if (_realEnergyGrid == null || _realEnergyGrid.GetLength(0) != nCells || _realEnergyGrid.GetLength(1) != nCells)
                {
                    // Only allocate an empty grid while initial energy build (EnergyInitDone == false) is in progress.
                    if (initDone)
                        return;
                    _realEnergyGrid = new ushort[nCells, nCells];
                    _realEnergyGridNCells = nCells;
                }

                DXHelper_Circle.ProcessCells(center, effRadius, nCells, (int x, int y) =>
                {
                    var terr = terrain[x, y];
                    if (terr == ZXTerrainResourceType.Sea || terr == ZXTerrainResourceType.Mountain || terr == ZXTerrainResourceType.Wood
                        || (!GameBridge.InvokeLevelSysIsCellPlayableForEnergy(x, y) && !isCc))
                    {
                        _realEnergyGrid[x, y] = 0;
                    }
                    else
                    {
                        int next = _realEnergyGrid[x, y] + delta;
                        if (next <= 0) _realEnergyGrid[x, y] = 0;
                        else if (next >= ushort.MaxValue) _realEnergyGrid[x, y] = ushort.MaxValue;
                        else _realEnergyGrid[x, y] = (ushort)next;
                    }
                });

                if (initDone && delta > 0)
                {
                    var ccCells = CollectEnergyAnchorCells();
                    Point lastValid = new Point(-10, -10);
                    DXHelper_Circle.ProcessCells(center, effRadius, nCells, (int x, int y) =>
                    {
                        if (_realEnergyGrid[x, y] != 1)
                            return;

                        Point pt = new Point(x, y);
                        if (lastValid.DistanceManhattan(pt) <= 1)
                        {
                            lastValid = pt;
                            return;
                        }

                        if (lastValid.X >= 0 && HasCleanEnergyPathBetweenLocked(_realEnergyGrid, nCells, pt, lastValid))
                        {
                            lastValid = pt;
                            return;
                        }

                        if (HasCleanEnergyPathToAnyTargetLocked(_realEnergyGrid, nCells, pt, ccCells))
                        {
                            lastValid = pt;
                            return;
                        }

                        _realEnergyGrid[x, y] = 0;
                    });
                }
            }
        }

        private static List<Point> CollectEnergyAnchorCells()
        {
            var ccs = GameBridge.GetEnergyAnchorCommandCenters();
            var list = new List<Point>(ccs != null ? ccs.Count : 0);
            if (ccs != null)
            {
                for (int i = 0; i < ccs.Count; i++)
                {
                    var cc = ccs[i];
                    if (cc != null && !cc.Disposed)
                        list.Add(cc.Cell);
                }
            }
            return list;
        }

        private static void EnsureBfsScratchLocked(int totalCells)
        {
            if (_bfsVisitedEpoch.Length < totalCells)
            {
                _bfsVisitedEpoch = new int[totalCells];
                _bfsQueueX = new int[totalCells];
                _bfsQueueY = new int[totalCells];
                _bfsEpoch = 0;
            }
            _bfsEpoch++;
            if (_bfsEpoch == int.MaxValue || _bfsEpoch <= 0)
            {
                Array.Clear(_bfsVisitedEpoch, 0, _bfsVisitedEpoch.Length);
                _bfsEpoch = 1;
            }
        }

        private static bool HasCleanEnergyPathBetweenLocked(ushort[,] grid, int nCells, Point start, Point goal)
        {
            if (grid == null || nCells <= 0) return false;
            if ((uint)start.X >= (uint)nCells || (uint)start.Y >= (uint)nCells) return false;
            if ((uint)goal.X >= (uint)nCells || (uint)goal.Y >= (uint)nCells) return false;
            if (grid[start.X, start.Y] == 0 || grid[goal.X, goal.Y] == 0) return false;
            if (start == goal) return true;

            int total = nCells * nCells;
            EnsureBfsScratchLocked(total);
            int epoch = _bfsEpoch;
            int[] vis = _bfsVisitedEpoch;
            int[] qx = _bfsQueueX;
            int[] qy = _bfsQueueY;

            int head = 0, tail = 0;
            vis[start.Y * nCells + start.X] = epoch;
            qx[tail] = start.X;
            qy[tail] = start.Y;
            tail++;

            while (head < tail)
            {
                int cx = qx[head];
                int cy = qy[head];
                head++;

                for (int dir = 0; dir < 4; dir++)
                {
                    int nx = cx + (dir == 0 ? 1 : dir == 1 ? -1 : 0);
                    int ny = cy + (dir == 2 ? 1 : dir == 3 ? -1 : 0);
                    if ((uint)nx >= (uint)nCells || (uint)ny >= (uint)nCells) continue;
                    if (grid[nx, ny] == 0) continue;
                    int idx = ny * nCells + nx;
                    if (vis[idx] == epoch) continue;
                    if (nx == goal.X && ny == goal.Y) return true;
                    vis[idx] = epoch;
                    qx[tail] = nx;
                    qy[tail] = ny;
                    tail++;
                }
            }
            return false;
        }

        internal static bool HasCleanEnergyPathToAnyTargetLocked(ushort[,] grid, int nCells, Point start, IList<Point> targets)
        {
            if (grid == null || nCells <= 0 || targets == null || targets.Count == 0) return false;
            if ((uint)start.X >= (uint)nCells || (uint)start.Y >= (uint)nCells) return false;
            if (grid[start.X, start.Y] == 0) return false;

            for (int i = 0; i < targets.Count; i++)
            {
                if (start == targets[i]) return true;
            }

            int total = nCells * nCells;
            EnsureBfsScratchLocked(total);
            int epoch = _bfsEpoch;
            int[] vis = _bfsVisitedEpoch;
            int[] qx = _bfsQueueX;
            int[] qy = _bfsQueueY;

            int head = 0, tail = 0;
            vis[start.Y * nCells + start.X] = epoch;
            qx[tail] = start.X;
            qy[tail] = start.Y;
            tail++;

            int tCount = targets.Count;
            while (head < tail)
            {
                int cx = qx[head];
                int cy = qy[head];
                head++;

                for (int dir = 0; dir < 4; dir++)
                {
                    int nx = cx + (dir == 0 ? 1 : dir == 1 ? -1 : 0);
                    int ny = cy + (dir == 2 ? 1 : dir == 3 ? -1 : 0);
                    if ((uint)nx >= (uint)nCells || (uint)ny >= (uint)nCells) continue;
                    if (grid[nx, ny] == 0) continue;
                    int idx = ny * nCells + nx;
                    if (vis[idx] == epoch) continue;
                    for (int t = 0; t < tCount; t++)
                    {
                        Point tp = targets[t];
                        if (nx == tp.X && ny == tp.Y) return true;
                    }
                    vis[idx] = epoch;
                    qx[tail] = nx;
                    qy[tail] = ny;
                    tail++;
                }
            }
            return false;
        }

        /// <summary>
        /// Lock-free O(1) preview-free energy count query on _realEnergyGrid for Building.RefreshEnergy.
        /// Returns false if _realEnergyGrid is not initialized yet.
        /// </summary>
        public static bool TryGetCleanEnergyCount(int cellX, int cellY, out uint count)
        {
            var grid = _realEnergyGrid;
            if (grid == null)
            {
                count = 0u;
                return false;
            }
            int w = grid.GetLength(0);
            int h = grid.GetLength(1);
            if (w <= 0 || h <= 0)
            {
                count = 0u;
                return false;
            }
            if ((uint)cellX >= (uint)w || (uint)cellY >= (uint)h)
            {
                count = 0u;
                return true;
            }
            count = grid[cellX, cellY];
            return true;
        }

        /// <summary>
        /// Pure preview-free 4-neighbor connectivity check from startCell to any alive CommandCenter
        /// over _realEnergyGrid (immune to OCellAreaCursor hover previews on vanilla MapLayers.EnergyGrid).
        /// </summary>
        public static bool HasCleanEnergyPathToAnyCC(Point startCell)
        {
            var ccCells = CollectEnergyAnchorCells();
            if (ccCells.Count == 0) return false;
            lock (_energyGridLock)
            {
                return HasCleanEnergyPathToAnyTargetLocked(_realEnergyGrid, _realEnergyGridNCells, startCell, ccCells);
            }
        }

        /// <summary>
        /// Pure static helper exposed for L1 unit testing of preview-free energy BFS.
        /// </summary>
        internal static bool HasCleanEnergyPathOnGrid(ushort[,] grid, int nCells, Point startCell, IList<Point> ccCells)
        {
            lock (_energyGridLock)
            {
                return HasCleanEnergyPathToAnyTargetLocked(grid, nCells, startCell, ccCells);
            }
        }

        /// <summary>
        /// Lock-free O(1) deterministic energy coverage query for CMovable speed hot path.
        /// </summary>
        public static bool IsCellInDeterministicEnergyGrid(int cellX, int cellY)
        {
            var grid = _realEnergyGrid;
            if (grid == null) return false;
            int n = _realEnergyGridNCells;
            if ((uint)cellX >= (uint)n || (uint)cellY >= (uint)n)
                return false;
            return grid[cellX, cellY] > 0;
        }

        /// <summary>
        /// Ensures _realEnergyGrid is populated from the current map layers if not yet snapshotted
        /// (e.g. after CoopTechManager.Reset() ran during OnLevelLoadComplete after InitEnergyConnectivity).
        /// Always suspends any local build-cursor preview before snapshotting.
        /// </summary>
        public static void EnsureEnergyGridSnapshotted(bool forceRefresh = false)
        {
            if (!forceRefresh && _realEnergyGrid != null)
                return;

            object mapLayers = GameBridge.GetMapLayersInstance();
            if (mapLayers == null) return;
            uint[,] grid = GameBridge.GetMapLayersEnergyGrid(mapLayers);
            if (grid == null) return;

            object savedCursor = GameBridge.SuspendLocalBuildCursorEnergyPreview();
            try
            {
                if (savedCursor == null && GameBridge.HasActiveLocalBuildCursorEnergyPreview())
                    RebuildCleanEnergyGridFromScene();
                else
                    SnapshotCleanEnergyGridFrom(grid);
            }
            finally
            {
                if (savedCursor != null)
                    GameBridge.RestoreLocalBuildCursorEnergyPreview(savedCursor);
            }
        }

        /// <summary>
        /// Refreshes command registration, fast unlock masks, existing completed Wonders, and the
        /// deterministic energy grid mirror right after a level finishes loading or reloading.
        /// </summary>
        public static void RefreshSceneStateAfterLoad()
        {
            EnsureCommandsRegistered();
            SyncUnlockedMasksFromAuthority();
            ScanSceneForCompletedWonders();
            EnsureEnergyGridSnapshotted(forceRefresh: true);
        }

        /// <summary>
        /// Applies halved mechanical unit Oil upkeep in Archon BalancedPlus mode right after
        /// vanilla ZXLevelState.#=zBpC6By32LAqv() has freshly recomputed OilProduction.
        /// </summary>
        public static void ApplyArchonHalfOilAdjustmentAfterVanillaRecalc()
        {
            if (CoopSessionManager.IsMultiFactionActive)
                return;
            if (!IsMechOilHalvedForPlayer(1))
                return;

            ComputePlayerMechanicalOilRaw(1, out int aliveRaw, out int queuedRaw);
            int aliveHalved = ComputeHalvedOilUpkeep(aliveRaw);
            int totalHalved = ComputeHalvedOilUpkeep(aliveRaw + queuedRaw);
            int queuedHalved = Math.Max(0, totalHalved - aliveHalved);

            int curRes = GameBridge.GetLevelStateOilProductionReserved();
            int curProd = GameBridge.GetLevelStateOilProduction();

            // Vanilla computed: curProd = buildingOil - curRes - aliveRaw.
            // Replace (-curRes - aliveRaw) with (-queuedHalved - aliveHalved).
            int deltaProd = (curRes - queuedHalved) + (aliveRaw - aliveHalved);
            if (curRes != queuedHalved)
                GameBridge.SetLevelStateOilProductionReserved(queuedHalved);
            if (deltaProd != 0)
                GameBridge.SetLevelStateOilProduction(curProd + deltaProd);
        }

        // ====================================================================
        // Mechanical Unit Oil Upkeep Halving (Exact Integer Aggregation)
        // ====================================================================

        /// <summary>
        /// Exact integer half-upkeep: Ceil(rawOilUpkeep / 2).
        /// 0->0, 1->1, 2->1, 3->2, 4->2, ...
        /// </summary>
        public static int ComputeHalvedOilUpkeep(int rawOilUpkeep)
        {
            if (rawOilUpkeep <= 0) return 0;
            return (rawOilUpkeep + 1) / 2;
        }

        public static bool IsMechOilHalvedForPlayer(byte playerSlot)
        {
            return IsFeatureEnabled && HasTechFast(playerSlot, CoopTechBit.MechOilEfficiency);
        }

        /// <summary>
        /// Computes total raw (un-halved) ongoing Oil upkeep for all alive mechanical units
        /// and all currently training / queued mechanical units owned by <paramref name="playerSlot"/>.
        /// Units only (buildings excluded).
        /// </summary>
        public static void ComputePlayerMechanicalOilRaw(byte playerSlot, out int aliveMechRawOil, out int queuedMechRawOil)
        {
            aliveMechRawOil = 0;
            queuedMechRawOil = 0;

            var game = DXGame.Current;
            if (game == null) return;

            bool isMultiFaction = CoopSessionManager.IsMultiFactionActive && FactionOwnershipTracker.IsInitialized;

            Type tUnit = GameBridge.TypeUnit;
            if (tUnit != null)
            {
                foreach (var u in game.EntitiesOfType(tUnit))
                {
                    if (u == null || u.Disposed || !GameBridge.IsPlayerEntity(u) || !GameBridge.IsEntityAlive(u))
                        continue;
                    if (isMultiFaction && FactionOwnershipTracker.ResolveOrAssignOwner(u) != playerSlot)
                        continue;
                    if (GameBridge.IsMechanicalOilUnit(u, out int rawOil))
                        aliveMechRawOil += rawOil;
                }
            }

            Type tStructure = GameBridge.TypeStructure;
            Type tTrain = GameBridge.TypeTrain;
            if (tStructure != null && tTrain != null)
            {
                foreach (var s in game.EntitiesOfType(tStructure))
                {
                    if (s == null || s.Disposed || !GameBridge.HasActiveOrQueuedOrders(s))
                        continue;
                    if (!GameBridge.IsPlayerEntity(s) || !GameBridge.IsEntityAlive(s) || GameBridge.IsBuildingInfected(s))
                        continue;
                    if (isMultiFaction && FactionOwnershipTracker.ResolveOrAssignOwner(s) != playerSlot)
                        continue;

                    object cmdable = GameBridge.GetCommandableObject(s);
                    if (cmdable == null) continue;

                    object curCmd = GameBridge.GetCurrentCommandObject(cmdable);
                    if (curCmd != null && tTrain.IsInstanceOfType(curCmd))
                    {
                        int oil = GameBridge.GetTrainCommandOilUpkeep(curCmd);
                        if (oil > 0) queuedMechRawOil += oil;
                    }

                    IList orders = GameBridge.GetOrdersQueued(cmdable);
                    if (orders != null && orders.Count > 0)
                    {
                        for (int i = 0; i < orders.Count; i++)
                        {
                            int cid = GameBridge.GetOrderCommandId(orders[i]);
                            object qCmd = cid != 0 ? GameBridge.GetCommandById(cid) : null;
                            if (qCmd != null && tTrain.IsInstanceOfType(qCmd))
                            {
                                int oil = GameBridge.GetTrainCommandOilUpkeep(qCmd);
                                if (oil > 0) queuedMechRawOil += oil;
                            }
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Marginal OilProduction required to queue one new mechanical unit with raw upkeep <paramref name="newUnitRawOil"/>.
        /// Guarantees 100% consistency between CanExecute, OilProductionReserved, and alive upkeep.
        /// </summary>
        public static int ComputeMarginalTrainOilNeed(byte playerSlot, int newUnitRawOil)
        {
            if (newUnitRawOil <= 0) return 0;
            if (!IsMechOilHalvedForPlayer(playerSlot))
                return newUnitRawOil;

            ComputePlayerMechanicalOilRaw(playerSlot, out int aliveRaw, out int queuedRaw);
            int curTotal = ComputeHalvedOilUpkeep(aliveRaw + queuedRaw);
            int nextTotal = ComputeHalvedOilUpkeep(aliveRaw + queuedRaw + newUnitRawOil);
            return Math.Max(0, nextTotal - curTotal);
        }

        // ====================================================================
        // Persistence (ScriptVariables["TABCoop_CoopTechState"]) & StateHasher
        // ====================================================================

        public static void SaveToLevelScriptVariables()
        {
            if (!FactionOwnershipTracker.IsModCreatedLevel && !IsFeatureEnabled)
                return;
            var vars = GameBridge.GetLevelScriptVariables();
            if (vars == null) return;

            SyncUnlockedMasksFromAuthority();
            int curTick = DXGame.Current?.IAIterationInt ?? 0;

            using (var ms = new MemoryStream(128))
            using (var w = new BinaryWriter(ms))
            {
                w.Write(StateFormatVersion);
                byte wonderFlags = (byte)((AcademyEverCompleted ? 1 : 0) | (SpireEverCompleted ? 2 : 0) | (ForceFullGridMobilityBonus ? 4 : 0));
                w.Write(wonderFlags);
                w.Write(_unlockedMask[1]);
                w.Write(_unlockedMask[2]);
                w.Write(_unlockedMask[3]);

                var activeShock = new List<KeyValuePair<ulong, int>>(_shockSlowExpireTicks.Count);
                foreach (var kv in _shockSlowExpireTicks)
                {
                    if (kv.Value >= curTick)
                        activeShock.Add(kv);
                }
                activeShock.Sort((a, b) => a.Key.CompareTo(b.Key));

                w.Write(activeShock.Count);
                for (int i = 0; i < activeShock.Count; i++)
                {
                    w.Write(activeShock[i].Key);
                    w.Write(activeShock[i].Value);
                }

                vars[ScriptVarKey] = Convert.ToBase64String(ms.ToArray());
            }
        }

        public static bool TryLoadFromLevelScriptVariables()
        {
            // Reset per-match tech/debuff state without wiping _realEnergyGrid (already snapshotted
            // during InitEnergyConnectivity before OnLevelLoadComplete restores ScriptVariables).
            Array.Clear(_unlockedMask, 0, _unlockedMask.Length);
            AcademyEverCompleted = false;
            SpireEverCompleted = false;
            ForceFullGridMobilityBonus = false;
            _shockSlowExpireTicks.Clear();
            _lastShockPruneTick = 0;

            var vars = GameBridge.GetLevelScriptVariables();
            if (vars != null && vars.Contains(ScriptVarKey) && vars[ScriptVarKey] is string b64 && !string.IsNullOrEmpty(b64))
            {
                try
                {
                    byte[] raw = Convert.FromBase64String(b64);
                    using (var ms = new MemoryStream(raw))
                    using (var r = new BinaryReader(ms))
                    {
                        byte ver = r.ReadByte();
                        if (ver >= 1)
                        {
                            byte wonderFlags = r.ReadByte();
                            AcademyEverCompleted = (wonderFlags & 1) != 0;
                            SpireEverCompleted = (wonderFlags & 2) != 0;
                            ForceFullGridMobilityBonus = (wonderFlags & 4) != 0;
                            _unlockedMask[1] = r.ReadByte();
                            _unlockedMask[2] = r.ReadByte();
                            _unlockedMask[3] = r.ReadByte();

                            int shockCount = r.ReadInt32();
                            if (shockCount >= 0 && shockCount <= 65536)
                            {
                                for (int i = 0; i < shockCount; i++)
                                {
                                    ulong eid = r.ReadUInt64();
                                    int exp = r.ReadInt32();
                                    if (eid != 0UL)
                                        _shockSlowExpireTicks[eid] = exp;
                                }
                            }
                        }
                    }

                    RefreshSceneStateAfterLoad();
                    ModLogger.Info($"[CoopTech] Restored state from ScriptVariables: Academy={AcademyEverCompleted}, Spire={SpireEverCompleted}, Masks=[P1=0x{_unlockedMask[1]:X}, P2=0x{_unlockedMask[2]:X}, P3=0x{_unlockedMask[3]:X}], ActiveShock={_shockSlowExpireTicks.Count}.");
                    return true;
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[CoopTech] Failed to load ScriptVariables[{ScriptVarKey}]: {ex.Message}");
                }
            }

            // Fallback for existing saves created before Doc 25: sync from dicts & scene wonders
            RefreshSceneStateAfterLoad();
            return false;
        }

        /// <summary>
        /// Order-independent 64-bit hash folded into StateHasher HardHash covering permanent custom tech
        /// unlocks and Wonder flags. Transient per-entity _shockSlowExpireTicks are intentionally excluded
        /// so a 1-tick ShockingTower hit timing diff never triggers Multi-Faction economy overwrites or L2 reloads.
        /// </summary>
        public static ulong ComputeHash()
        {
            if (!IsFeatureEnabled) return 0UL;

            ulong h = 0x7F4A7C159E3779B9UL;
            h = Mix(h, (ulong)((AcademyEverCompleted ? 1 : 0) | (SpireEverCompleted ? 2 : 0) | (ForceFullGridMobilityBonus ? 4 : 0)));
            h = Mix(h, _unlockedMask[1]);
            h = Mix(h, _unlockedMask[2]);
            h = Mix(h, _unlockedMask[3]);
            return h;
        }

        public static void GetAuthorityState(out byte wonderFlags, out byte m1, out byte m2, out byte m3)
        {
            wonderFlags = (byte)((AcademyEverCompleted ? 1 : 0) | (SpireEverCompleted ? 2 : 0) | (ForceFullGridMobilityBonus ? 4 : 0));
            m1 = _unlockedMask[1];
            m2 = _unlockedMask[2];
            m3 = _unlockedMask[3];
        }

        public static ulong GetAuthorityDigestU64()
        {
            uint wf = (uint)((AcademyEverCompleted ? 1 : 0) | (SpireEverCompleted ? 2 : 0) | (ForceFullGridMobilityBonus ? 4 : 0));
            return (ulong)wf
                | ((ulong)_unlockedMask[1] << 8)
                | ((ulong)_unlockedMask[2] << 16)
                | ((ulong)_unlockedMask[3] << 24);
        }

        public static bool ApplyAuthoritativeStateFromAsync(byte wonderFlags, byte m1, byte m2, byte m3)
        {
            if (!IsFeatureEnabled) return false;

            bool targetAcademy = (wonderFlags & 1) != 0;
            bool targetSpire = (wonderFlags & 2) != 0;
            bool targetForceFullMob = (wonderFlags & 4) != 0;
            bool changed = AcademyEverCompleted != targetAcademy
                || SpireEverCompleted != targetSpire
                || ForceFullGridMobilityBonus != targetForceFullMob
                || _unlockedMask[1] != m1
                || _unlockedMask[2] != m2
                || _unlockedMask[3] != m3;
            if (!changed)
                return false;

            AcademyEverCompleted = targetAcademy;
            SpireEverCompleted = targetSpire;
            ForceFullGridMobilityBonus = targetForceFullMob;
            _unlockedMask[1] = m1;
            _unlockedMask[2] = m2;
            _unlockedMask[3] = m3;
            SyncUnlockedMasksFromAuthority();
            Core.ModLogger.Info($"[AsyncTechAlign] Synced CoopTech authority from Host: Academy={AcademyEverCompleted}, Spire={SpireEverCompleted}, Masks=[P1=0x{m1:X}, P2=0x{m2:X}, P3=0x{m3:X}].");
            return true;
        }

        private static ulong Mix(ulong h, ulong v)
        {
            h ^= v;
            h *= 1099511628211UL;
            return h;
        }
    }
}
