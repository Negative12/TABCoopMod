using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Localization;
using TABCoopMod.Patches;
using TABCoopMod.Sync;
using ZX;

namespace TABCoopMod.AI
{
    public enum AdjutantSquadMode : byte
    {
        SemiAuto = 0,
        LocalAssist = 1,
        Paused = 2
    }

    public sealed class AdjutantSquad
    {
        public int Id;
        public string CustomLabel;
        public bool AutoNamedDirection;
        public Color BadgeColor;
        public AdjutantSquadMode Mode = AdjutantSquadMode.SemiAuto;
        public bool WeaponsFree;
        public bool HasCustomSector;
        public PointF SectorCenter;
        public float SectorRadius = TacticalAdjutantManager.DefaultSectorRadius;
        public int SoftCap = TacticalAdjutantManager.DefaultSoftCap;
        public bool AutoAcceptNewUnits;
        public bool SilenceRetreating;
        public long SilenceRetreatStartedGameMs;

        public PointF LocalAnchor;
        public bool HasLocalAnchor;
        public bool LocalAnchorIsHold;

        public readonly HashSet<ulong> UnitIds = new HashSet<ulong>();

        public string GetDisplayName()
        {
            if (!string.IsNullOrEmpty(CustomLabel))
                return $"#{Id} {CustomLabel}";
            return Loc.F("adj.squad_default_name", Id);
        }
    }

    /// <summary>
    /// Client-local Tactical Adjutant squad &amp; neural combat micro-operation controller (Micro v11f 55-dim pure-vanilla,
    /// with Lucifer/Titan/Veteran channels, <c>DeffensesLife</c> scaling, and fog-honest narrow <c>senseHalo</c>)
    /// supporting Singleplayer, Co-op Archon, and Co-op Multi-Faction modes.
    ///
    /// Architecture &amp; Iron-Law Compliance:
    /// - Strictly local UI/observation state (never touches synced RNG or DXGuid counters).
    /// - Indexed O(1)-fog-gated entity queries via EntitiesOfType(TypeStructure / TypeHuman / TypeZombie)
    ///   with lock-free Type caches so large maps never scan 40k-100k static trees/rocks.
    /// - Strictly unit-micro assist (triage_head wall/demolish is stripped; never modifies player buildings).
    /// - Every world-mutating unit order emits standard NetCommands carrying explicit ExecutorEntityIds
    ///   through CommandInterceptor.Dispatch(cmd), guaranteeing zero desync in multiplayer lockstep.
    /// </summary>
    public static class TacticalAdjutantManager
    {
        public const float MinSectorRadius = 12f;
        public const float MaxSectorRadius = 36f;
        public const float DefaultSectorRadius = 22f;
        public const int DefaultSoftCap = 6;
        public const int MinSoftCap = 1;
        public const int MaxSoftCap = 40;
        public const long ManualRightClickSuspendMs = 6000L;
        public const long MicroStepIntervalGameMs = 250L;
        public const long TargetPriorityCooldownGameMs = 4000L;

        public static readonly Color[] SquadPalette =
        {
            Color.FromArgb(255, 92, 232, 139),  // Emerald
            Color.FromArgb(255, 99, 216, 242),  // Cyan
            Color.FromArgb(255, 245, 196, 81),  // Amber Gold
            Color.FromArgb(255, 212, 148, 255), // Violet
            Color.FromArgb(255, 255, 148, 120), // Coral
            Color.FromArgb(255, 122, 240, 200), // Mint Teal
            Color.FromArgb(255, 166, 200, 255), // Ice Blue
            Color.FromArgb(255, 255, 209, 117)  // Warm Brass
        };

        // Micro v9b/v11 8-class enemy combat specs matching vanilla_zxrules_full.json (0..7):
        // 0=Walker, 1=Runner, 2=Chubby, 3=Venom, 4=Harpy, 5=Mutant, 6=Giant (deaf), 7=DoomVillage (CInfectionNest, ActAware=5)
        private static readonly float[] EnemyAggroRange = { 5.0f, 6.0f, 5.0f, 8.0f, 9.0f, 12.0f, 10.0f, 8.0f };
        private static readonly float[] EnemyActivityAwareness = { 2.0f, 3.0f, 3.0f, 4.0f, 8.0f, 10.0f, 0.0f, 5.0f };
        private static readonly float[] EnemyPriorityRank = { 1.0f, 2.0f, 5.0f, 6.0f, 7.0f, 9.0f, 10.0f, 8.0f };

        private static readonly float[] Dir16Cos = new float[TacticalMicroPolicyNet.NRays];
        private static readonly float[] Dir16Sin = new float[TacticalMicroPolicyNet.NRays];
        private static readonly float[] RayDists16 = { 1.5f, 3.5f, 6.0f, 9.0f };
        private static readonly float[] FogRayDists16 = { 4.5f, 8.5f, 13.5f };

        private static readonly ConcurrentDictionary<Type, string> CachedTypeNames = new ConcurrentDictionary<Type, string>();
        private static readonly ConcurrentDictionary<Type, int> CachedZombieEType = new ConcurrentDictionary<Type, int>();

        private static readonly HashSet<string> UrgentHitBuildingTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "CommandCenter",
            "TentHouse",
            "CottageHouse",
            "StoneHouse"
        };

        // Unmanned vision towers are NOT fragile colonist dwellings (excluded from +45 civil octant defense boost)
        private static readonly HashSet<string> VisionTowerTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "RadarTower",
            "LookoutTower",
            "WatchTowerWood",
            "WatchTowerStone"
        };

        private static readonly Dictionary<string, float> BldgMaxHp = new Dictionary<string, float>(StringComparer.Ordinal)
        {
            ["CommandCenter"] = 5000f,
            ["TentHouse"] = 60f,
            ["CottageHouse"] = 200f,
            ["StoneHouse"] = 500f,
            ["Sawmill"] = 200f,
            ["MillWood"] = 200f,
            ["MillIron"] = 600f,
            ["PowerPlant"] = 800f,
            ["Quarry"] = 200f,
            ["AdvancedQuarry"] = 600f,
            ["OilPlatform"] = 500f,
            ["HunterCottage"] = 160f,
            ["FishermanCottage"] = 160f,
            ["Farm"] = 300f,
            ["AdvancedFarm"] = 500f,
            ["EnergyWoodTower"] = 140f,
            ["WoodWorkshop"] = 800f,
            ["StoneWorkshop"] = 1000f,
            ["Foundry"] = 1500f,
            ["SoldiersCenter"] = 800f,
            ["AdvancedUnitCenter"] = 1000f,
            ["Market"] = 500f,
            ["WareHouse"] = 1000f,
            ["Bank"] = 1000f,
            ["LookoutTower"] = 300f,
            ["RadarTower"] = 500f,
            ["Ballista"] = 1000f,
            ["ShockingTower"] = 1000f,
            ["Executor"] = 2000f,
            ["WatchTowerWood"] = 800f,
            ["WatchTowerStone"] = 2000f,
            ["TrapStakes"] = 150f,
            ["TrapBlades"] = 350f
        };

        // Exact vanilla ZXRules DeffensesLife thresholds (infection triggers when Damage >= DeffensesLife)
        private static readonly Dictionary<string, float> BldgDefHp = new Dictionary<string, float>(StringComparer.Ordinal)
        {
            ["CommandCenter"] = 2500f,
            ["TentHouse"] = 15f,
            ["CottageHouse"] = 50f,
            ["StoneHouse"] = 125f,
            ["Sawmill"] = 50f,
            ["MillWood"] = 50f,
            ["MillIron"] = 150f,
            ["PowerPlant"] = 200f,
            ["Quarry"] = 50f,
            ["AdvancedQuarry"] = 150f,
            ["OilPlatform"] = 125f,
            ["HunterCottage"] = 40f,
            ["FishermanCottage"] = 40f,
            ["Farm"] = 75f,
            ["AdvancedFarm"] = 125f,
            ["EnergyWoodTower"] = 35f,
            ["WoodWorkshop"] = 200f,
            ["StoneWorkshop"] = 250f,
            ["Foundry"] = 375f,
            ["SoldiersCenter"] = 200f,
            ["AdvancedUnitCenter"] = 250f,
            ["Market"] = 125f,
            ["WareHouse"] = 250f,
            ["Bank"] = 250f,
            ["LookoutTower"] = 75f,
            ["RadarTower"] = 125f,
            ["Ballista"] = 500f,
            ["ShockingTower"] = 500f,
            ["Executor"] = 1000f,
            ["WatchTowerWood"] = 200f,
            ["WatchTowerStone"] = 500f,
            ["TrapStakes"] = 150f,
            ["TrapBlades"] = 350f
        };

        static TacticalAdjutantManager()
        {
            for (int i = 0; i < TacticalMicroPolicyNet.NRays; i++)
            {
                double ang = i * (2.0 * Math.PI / TacticalMicroPolicyNet.NRays);
                Dir16Cos[i] = (float)Math.Cos(ang);
                Dir16Sin[i] = (float)Math.Sin(ang);
            }
        }

        [ThreadStatic]
        internal static bool IsAdjutantDispatching;

        private static readonly List<AdjutantSquad> _squads = new List<AdjutantSquad>();
        private static readonly Dictionary<ulong, int> _unitToSquadId = new Dictionary<ulong, int>();
        private static readonly HashSet<ulong> _seenOwnedUnitIds = new HashSet<ulong>();
        private static bool _initialRosterSeeded;

        private static readonly Dictionary<ulong, long> _manualSuspendUntilGameMs = new Dictionary<ulong, long>();
        private static readonly Dictionary<ulong, long> _manualPushGraceUntilGameMs = new Dictionary<ulong, long>();
        private static readonly Dictionary<ulong, byte> _unitTargetPriority = new Dictionary<ulong, byte>(); // 0=Nearest, 1=Strongest
        private static readonly Dictionary<ulong, long> _unitPrioLastSwitchGameMs = new Dictionary<ulong, long>();
        private static readonly Dictionary<ulong, PointF> _unitPrevPos = new Dictionary<ulong, PointF>();
        private static readonly Dictionary<ulong, (float WindupSec, float CooldownSec)> _unitFireCycle = new Dictionary<ulong, (float WindupSec, float CooldownSec)>();
        private static readonly Dictionary<ulong, LastIssuedOrder> _unitLastOrder = new Dictionary<ulong, LastIssuedOrder>();
        private static readonly Dictionary<ulong, ulong> _unitFocusTargetId = new Dictionary<ulong, ulong>();
        private static readonly Dictionary<ulong, StuckMonitorState> _unitStuckMonitor = new Dictionary<ulong, StuckMonitorState>();
        private static readonly Dictionary<ulong, byte> _unitV9CmdKind = new Dictionary<ulong, byte>(); // 0=Stop/Prio, 1=MoveTo, 2=AttackMove, 3=FocusEnemy
        private static readonly Dictionary<ulong, PointF> _unitV9CmdTarget = new Dictionary<ulong, PointF>();
        private static readonly Dictionary<ulong, float> _unitV9InCombat = new Dictionary<ulong, float>();
        private static readonly Dictionary<ulong, int> _prevBuildingHp = new Dictionary<ulong, int>();
        private static readonly Dictionary<ulong, float> _buildingUnderAttack = new Dictionary<ulong, float>();
        private static readonly Dictionary<ulong, EnemyTrackState> _prevEnemyPos = new Dictionary<ulong, EnemyTrackState>();
        private static readonly Dictionary<ulong, RememberedHazardState> _rememberedHazards = new Dictionary<ulong, RememberedHazardState>();
        private static readonly Dictionary<int, CachedBldgPathField> _bldgPathFieldCache = new Dictionary<int, CachedBldgPathField>();

        internal sealed class CachedBldgPathField
        {
            public float[] DistG;
            public bool[] Walk;
            public long CreatedGameMs;
        }

        private struct EnemyTrackState
        {
            public PointF LastPos;
            public PointF AnchorPos;
            public long LastSeenGameMs;
            public long AnchorGameMs;
            public float VxEma;
            public float VyEma;
        }

        private struct RememberedHazardState
        {
            public PointF FrozenPos;
            public int EType;
            public float HpRatio;
            public long LastWatchedGameMs;
        }

        private struct LastIssuedOrder
        {
            public byte Kind; // 1 = Move, 2 = AttackMove, 3 = Hold/Stop, 4 = FocusEnemy(TargetEntityId)
            public float X;
            public float Y;
            public long GameMs;
        }

        private struct StuckMonitorState
        {
            public PointF StartPos;
            public PointF TargetPos;
            public long StartedGameMs;
            public byte OrderKind;
        }

        private struct UnitObsItem
        {
            public DXEntity Entity;
            public ulong Id;
            public float X;
            public float Y;
            public int UnitTypeIdx;  // 4-class (0=Ranger, 1=Soldier, 2=Sniper, 3=Heavy)
            public int UnitTypeIdx6; // 6-class (0=Ranger, 1=Soldier, 2=Sniper, 3=Thanatos, 4=Lucifer, 5=Titan)
            public bool IsVeteran;
            public bool NoKiteTank;  // Lucifer / human Mutant
            public float HpRatio;
            public float Speed;
            public float Range;
            public float WindupReq;
            public float CooldownReq;
            public float Prio;
            public float Noise;
            public float ShotActivity;
            public bool IsMoving;
        }

        internal struct EnemyObsItem
        {
            public ulong Id;
            public ulong TargetEntityId; // Live BData.TargetEntityRef strictly when Watched > 0.5 (0 in gray fog)
            public float X;
            public float Y;
            public int EType; // 0..7 (5=Mutant, 6=Giant, 7=DoomVillage)
            public float HpRatio;
            public float Watched;
            public float Vx;
            public float Vy;
            public float MinBldgDist;
            public bool Awake;
        }

        internal struct BldgObsItem
        {
            public ulong Id;
            public string TypeName;
            public float X;
            public float Y;
            public float HpRatio;
            public float UnderAtk;
            public float KindCode; // 1.0=CC, 0.0=Civil, -1.0=Trap, 0.5=Turret
        }

        internal struct SolidBldgObstacle
        {
            public float X;
            public float Y;
            public float RadiusSq;
        }

        internal struct HaloSleeperItem
        {
            public float X;
            public float Y;
            public int EType; // 0..7 (5=Mutant, 6=Giant[deaf], 7=DoomVillage)
        }

        public static bool MasterPaused { get; private set; }
        public static int SelectedSquadId { get; private set; }
        public static int NextSquadSequence { get; private set; } = 1;
        public static int PickingSectorSquadId { get; set; }

        // Match binding signature to preserve squads across multiplayer Auto-resync while wiping on new games.
        private static object _boundSingleplayerLevelState;
        private static bool _boundWasCoop;
        private static int _boundCoopSeed;
        private static int _boundNCells;
        private static long _lastMicroStepGameMs = -10000L;
        private static double _lastAvailabilityScanWallMs = -10000.0;
        private static bool _cachedHasHero;
        private static bool _cachedHasRegularCombatUnit;

        // UI-honest wave warning & minimap red-skull state (polled <= 1Hz)
        private static long _lastWavePollGameMs = -10000L;
        private static bool _cachedWaveSkullActive;
        private static float _cachedWaveDirX;
        private static float _cachedWaveDirY;
        private static float _cachedWaveHasDir;
        private static float _cachedWaveCountdown = 1.0f;

        // Cached command IDs & reflection accessors
        private static int _cmdIdTravel;
        private static int _cmdIdAttack;
        private static int _cmdIdStop;
        private static int _cmdIdTargetStrongest;
        private static int _cmdIdTargetNearest;
        private static bool _cmdIdsResolved;

        private static PropertyInfo _pLayerActivity;
        private static PropertyInfo _pLifeDamage;
        private static Func<object, int> _fastGetLifeDamage;
        private static bool _fastLifeDamageTried;
        private static float _cachedNoiseMultiplier = -1f;
        private static FieldInfo _fMapLayersExplored;
        private static FieldInfo _fMapLayersVisible;
        private static Type _typeZombie;
        private static Type _typeStructure;
        private static Type _typeHumanArmy;
        private static Type _typeHuman;
        private static Type _typeUnitFallback;
        private static Type _typeInfectionNest;
        private static bool _reflectionResolved;

        // Reusable inference scratchpad (main thread only)
        private static readonly TacticalMicroPolicyNet.Workspace _nnWorkspace = new TacticalMicroPolicyNet.Workspace();
        private static float[] _sfBuf = new float[16 * TacticalMicroPolicyNet.SelfFeatDim55];
        private static float[] _etBuf = new float[16 * TacticalMicroPolicyNet.KEnemy * TacticalMicroPolicyNet.EnemyFeatDim];
        private static bool[] _emBuf = new bool[16 * TacticalMicroPolicyNet.KEnemy];
        private static float[] _atBuf = new float[16 * TacticalMicroPolicyNet.KAlly * TacticalMicroPolicyNet.AllyFeatDim];
        private static bool[] _amBuf = new bool[16 * TacticalMicroPolicyNet.KAlly];
        private static float[] _btBuf = new float[16 * TacticalMicroPolicyNet.KBldg * TacticalMicroPolicyNet.BldgFeatDim];
        private static bool[] _bmBuf = new bool[16 * TacticalMicroPolicyNet.KBldg];
        private static PointF[] _topEnemyXyBuf = new PointF[16 * TacticalMicroPolicyNet.KEnemy];
        private static ulong[] _topEnemyIdBuf = new ulong[16 * TacticalMicroPolicyNet.KEnemy];
        private static float[] _logitsBuf = new float[16 * TacticalMicroPolicyNet.NumCommands];

        public static IReadOnlyList<AdjutantSquad> Squads => _squads;

        public static event Action<string> OnToastMessage;

        public static void Reset()
        {
            _squads.Clear();
            _unitToSquadId.Clear();
            _seenOwnedUnitIds.Clear();
            _initialRosterSeeded = false;
            _manualSuspendUntilGameMs.Clear();
            _manualPushGraceUntilGameMs.Clear();
            _unitTargetPriority.Clear();
            _unitPrioLastSwitchGameMs.Clear();
            _unitPrevPos.Clear();
            _unitFireCycle.Clear();
            _unitLastOrder.Clear();
            _unitFocusTargetId.Clear();
            _unitStuckMonitor.Clear();
            _unitV9CmdKind.Clear();
            _unitV9CmdTarget.Clear();
            _unitV9InCombat.Clear();
            _prevBuildingHp.Clear();
            _buildingUnderAttack.Clear();
            _prevEnemyPos.Clear();
            _rememberedHazards.Clear();
            _bldgPathFieldCache.Clear();

            MasterPaused = false;
            SelectedSquadId = 0;
            NextSquadSequence = 1;
            PickingSectorSquadId = 0;
            _boundSingleplayerLevelState = null;
            _boundWasCoop = false;
            _boundCoopSeed = 0;
            _boundNCells = 0;
            _lastMicroStepGameMs = -10000L;
            _lastAvailabilityScanWallMs = -10000.0;
            _cachedNoiseMultiplier = -1f;
            _cachedHasHero = false;
            _cachedHasRegularCombatUnit = false;
            _lastWavePollGameMs = -10000L;
            _cachedWaveSkullActive = false;
            _cachedWaveDirX = 0f;
            _cachedWaveDirY = 0f;
            _cachedWaveHasDir = 0f;
            _cachedWaveCountdown = 1.0f;
        }

        internal static string GetCachedTypeName(Type t)
        {
            if (t == null) return string.Empty;
            return CachedTypeNames.GetOrAdd(t, tp => tp.Name);
        }

        internal static int GetCachedZombieEType(Type t)
        {
            if (t == null) return 0;
            return CachedZombieEType.GetOrAdd(t, tp =>
            {
                string tn = tp.Name;
                if (tn.IndexOf("Giant", StringComparison.Ordinal) >= 0) return 6;
                if (tn.IndexOf("Mutant", StringComparison.Ordinal) >= 0) return 5;
                if (string.Equals(tn, "ZombieHarpy", StringComparison.Ordinal)) return 4;
                if (string.Equals(tn, "ZombieVenom", StringComparison.Ordinal)) return 3;
                if (tn.StartsWith("ZombieStrong", StringComparison.Ordinal)) return 2;
                if (tn.StartsWith("ZombieDressed", StringComparison.Ordinal)
                    || tn.StartsWith("ZombieMedium", StringComparison.Ordinal)
                    || tn.StartsWith("ZombieWorker", StringComparison.Ordinal))
                    return 1;
                return 0;
            });
        }

        private static IEnumerable<DXEntity> EnumerateHumanUnitsFast(DXGame game)
        {
            if (game == null) return Array.Empty<DXEntity>();
            // Prefer TypeHumanArmyUnit first: covers all player combat units (Ranger, SoldierRegular, Sniper,
            // Lucifer, Thanatos, Titan, human Mutant, Hero) while skipping thousands of late-game Colonists!
            Type tArmy = _typeHumanArmy ?? (_typeHumanArmy = GameBridge.TypeHumanArmyUnit);
            if (tArmy != null && game.EntitiesOfType(tArmy) is IEnumerable<DXEntity> armyUnits)
                return armyUnits;
            Type tHuman = _typeHuman ?? (_typeHuman = GameBridge.TypeHuman);
            if (tHuman != null && game.EntitiesOfType(tHuman) is IEnumerable<DXEntity> humans)
                return humans;
            Type tUnit = _typeUnitFallback ?? (_typeUnitFallback = GameBridge.TypeUnit ?? GameBridge.GameAssembly?.GetType("ZX.Entities.Unit"));
            if (tUnit != null && game.EntitiesOfType(tUnit) is IEnumerable<DXEntity> units)
                return units;
            return game.Entities ?? (IEnumerable<DXEntity>)Array.Empty<DXEntity>();
        }

        public static bool IsAvailableInCurrentLevel()
        {
            var game = DXGame.Current;
            if (game == null || game.Disposing) return false;
            object ls = GameBridge.CurrentLevelState;
            if (ls == null) return false;
            if (LockstepClock.LoadingLevel || GameBridge.IsGameLoading() || GameBridge.IsLevelEnded())
                return false;
            if (game.IAIterationInt <= 0) return false;
            if (GameBridge.LevelSystemInstance == null) return false; // Excludes ZXSystemEditor (Map Editor)
            if (DXIsometricGridObject.Current == null) return false;

            if (CoopSessionManager.IsSessionActive)
                return CoopSessionManager.IsInSyncedLevel;

            // Singleplayer: auto-hide in pure Hero stealth missions until at least one regular combat unit exists.
            double nowWall = DXHelper_Environment.Ticks;
            if (nowWall - _lastAvailabilityScanWallMs >= 400.0 || nowWall < _lastAvailabilityScanWallMs)
            {
                _lastAvailabilityScanWallMs = nowWall;
                ScanSingleplayerHeroAndRegularUnits(game, out _cachedHasHero, out _cachedHasRegularCombatUnit);
            }

            if (_cachedHasHero && !_cachedHasRegularCombatUnit && _squads.Count == 0)
                return false;

            return true;
        }

        private static void ScanSingleplayerHeroAndRegularUnits(DXGame game, out bool hasHero, out bool hasRegular)
        {
            hasHero = false;
            hasRegular = false;
            if (GameBridge.TypeHero != null && game.EntitiesOfType(GameBridge.TypeHero) is IEnumerable<DXEntity> heroes)
            {
                foreach (DXEntity h in heroes)
                {
                    if (h != null && !h.Disposed && (h.ID & 0x8000000000000000UL) == 0 && GameBridge.IsPlayerEntity(h))
                    {
                        hasHero = true;
                        break;
                    }
                }
            }

            foreach (DXEntity e in EnumerateHumanUnitsFast(game))
            {
                if (e == null || e.Disposed || (e.ID & 0x8000000000000000UL) != 0) continue;
                if (!GameBridge.IsPlayerEntity(e)) continue;
                if (GameBridge.IsHeroEntity(e))
                {
                    hasHero = true;
                    continue;
                }
                if (IsControllableCombatUnit(e))
                {
                    hasRegular = true;
                    if (hasHero) return;
                }
            }
        }

        public static bool IsControllableCombatUnit(DXEntity ent)
        {
            if (ent == null || ent.Disposed) return false;
            if ((ent.ID & 0x8000000000000000UL) != 0) return false;
            if (!GameBridge.IsPlayerEntity(ent)) return false;
            if (GameBridge.IsHeroEntity(ent)) return false;
            if (GameBridge.TypeColonist != null && GameBridge.TypeColonist.IsInstanceOfType(ent)) return false;
            if (!GameBridge.HasComponent(ent, GameBridge.TypeCMovable)) return false;
            if (!GameBridge.HasComponent(ent, GameBridge.TypeCCommandable)) return false;
            if (GameBridge.GetLifeValue(ent) <= 0) return false;

            if (CoopSessionManager.IsMultiFactionActive
                && !FactionOwnershipTracker.CanPlayerControl(CommandInterceptor.LocalPlayerId, ent))
            {
                return false;
            }

            string tn = GetCachedTypeName(ent.GetType());
            if (string.Equals(tn, "Colonist", StringComparison.Ordinal)
                || string.Equals(tn, "Raven", StringComparison.Ordinal))
                return false;

            return true;
        }

        public static List<DXEntity> GetSelectedControllableUnits()
        {
            var list = new List<DXEntity>();
            ulong[] ids = GameBridge.GetSelectedPlayerEntityIds();
            var game = DXGame.Current;
            if (ids == null || ids.Length == 0 || game == null) return list;

            for (int i = 0; i < ids.Length; i++)
            {
                DXEntity ent = game.GetEntityByID(ids[i]);
                if (IsControllableCombatUnit(ent))
                    list.Add(ent);
            }
            return list;
        }

        public static AdjutantSquad GetSquadById(int squadId)
        {
            for (int i = 0; i < _squads.Count; i++)
            {
                if (_squads[i].Id == squadId)
                    return _squads[i];
            }
            return null;
        }

        public static bool TryGetUnitSquad(ulong unitId, out AdjutantSquad squad, out bool isTemporarilySuspended)
        {
            squad = null;
            isTemporarilySuspended = false;
            if (!_unitToSquadId.TryGetValue(unitId, out int sqId))
                return false;
            squad = GetSquadById(sqId);
            if (squad == null)
                return false;

            var game = DXGame.Current;
            long nowMs = game?.GameTimeInt ?? 0;
            if (_manualSuspendUntilGameMs.TryGetValue(unitId, out long untilMs) && nowMs < untilMs)
            {
                isTemporarilySuspended = true;
            }
            else if (game != null)
            {
                DXEntity ent = game.GetEntityByID(unitId);
                if (ent != null && !ent.Disposed && (!ent.InScene || IsUnitEnRouteToTower(game, ent)))
                    isTemporarilySuspended = true;
            }
            return true;
        }

        public static void SetMasterPaused(bool paused)
        {
            MasterPaused = paused;
            EmitToast(paused ? Loc.T("adj.toast_master_paused") : Loc.T("adj.toast_master_resumed"));
        }

        public static bool ToggleMasterPaused()
        {
            SetMasterPaused(!MasterPaused);
            return MasterPaused;
        }

        public static void SelectSquad(int squadId, bool selectEntitiesInWorld = false, bool jumpCamera = false)
        {
            AdjutantSquad sq = GetSquadById(squadId);
            if (sq == null) return;
            SelectedSquadId = sq.Id;

            if (!selectEntitiesInWorld) return;
            var game = DXGame.Current;
            if (game == null || sq.UnitIds.Count == 0) return;

            PointF sum = PointF.Empty;
            int alive = 0;
            var validIds = new List<ulong>(sq.UnitIds.Count);
            foreach (ulong uid in sq.UnitIds)
            {
                DXEntity e = game.GetEntityByID(uid);
                if (e != null && !e.Disposed && e.InScene && GameBridge.GetLifeValue(e) > 0)
                {
                    validIds.Add(uid);
                    sum.X += e.Position.X;
                    sum.Y += e.Position.Y;
                    alive++;
                }
            }

            if (validIds.Count > 0)
            {
                TrySelectLocalUnits(validIds);
                if (jumpCamera && alive > 0)
                    GameBridge.SetCameraWorld(new PointF(sum.X / alive, sum.Y / alive));
            }
        }

        private static void TrySelectLocalUnits(List<ulong> unitIds)
        {
            if (unitIds == null || unitIds.Count == 0) return;
            var game = DXGame.Current;
            if (game == null) return;

            LockstepClock.EnterVisualVfxContext();
            try
            {
                Type tSelectable = GameBridge.GameAssembly?.GetType("ZX.Components.CSelectable");
                if (tSelectable == null) return;
                MethodInfo mUnselectAll = AccessTools.Method(tSelectable, ObfuscatedSymbols.Method_CSelectable_UnselectAll);
                PropertyInfo pSelected = AccessTools.Property(tSelectable, "Selected");
                mUnselectAll?.Invoke(null, null);

                if (pSelected != null)
                {
                    for (int i = 0; i < unitIds.Count; i++)
                    {
                        DXEntity e = game.GetEntityByID(unitIds[i]);
                        if (e == null || e.Disposed || !e.InScene) continue;
                        if (e.Components == null) continue;
                        for (int c = 0; c < e.Components.Count; c++)
                        {
                            var comp = e.Components[c];
                            if (comp != null && tSelectable.IsInstanceOfType(comp))
                            {
                                pSelected.SetValue(comp, true, null);
                                break;
                            }
                        }
                    }
                }
                GameBridge.RefreshCommandPanel();
            }
            catch { }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        public static AdjutantSquad CreateSquadFromSelection(AdjutantSquadMode initialMode = AdjutantSquadMode.SemiAuto)
        {
            SeedInitialOwnedUnitsIfNeeded();
            List<DXEntity> selected = GetSelectedControllableUnits();
            if (selected.Count == 0)
            {
                EmitToast(Loc.T("adj.toast_need_select_units"));
                return null;
            }

            int id = NextSquadSequence++;
            bool isFirstSquad = _squads.Count == 0;
            PointF centroid = ComputeCentroid(selected);
            PointF homePos = ResolveLocalCommandCenterPosition(centroid);

            var sq = new AdjutantSquad
            {
                Id = id,
                BadgeColor = SquadPalette[(id - 1) % SquadPalette.Length],
                Mode = initialMode,
                WeaponsFree = false,
                SoftCap = Math.Max(DefaultSoftCap, selected.Count),
                // Crucial anti-ghost-stealing rule: ONLY the very first created squad defaults to AutoAcceptNewUnits=true!
                AutoAcceptNewUnits = isFirstSquad && initialMode == AdjutantSquadMode.SemiAuto,
                LocalAnchor = centroid,
                HasLocalAnchor = true,
                LocalAnchorIsHold = false,
                AutoNamedDirection = true,
                CustomLabel = ComputeDirectionalLabel(centroid, homePos, isFirstSquad)
            };

            int detachedFromOther = 0;
            for (int i = 0; i < selected.Count; i++)
            {
                ulong uid = selected[i].ID;
                _seenOwnedUnitIds.Add(uid);
                if (DetachUnitFromExistingSquadInternal(uid))
                    detachedFromOther++;
                sq.UnitIds.Add(uid);
                _unitToSquadId[uid] = sq.Id;
                _manualSuspendUntilGameMs.Remove(uid);
            }

            _squads.Add(sq);
            SelectedSquadId = sq.Id;

            string msg = detachedFromOther > 0
                ? Loc.F("adj.toast_created_detach", sq.GetDisplayName(), selected.Count, detachedFromOther)
                : Loc.F("adj.toast_created", sq.GetDisplayName(), selected.Count);
            EmitToast(msg);
            return sq;
        }

        public static int MergeSelectionIntoSquad(int squadId)
        {
            AdjutantSquad sq = GetSquadById(squadId);
            if (sq == null) return 0;

            List<DXEntity> selected = GetSelectedControllableUnits();
            if (selected.Count == 0)
            {
                EmitToast(Loc.T("adj.toast_need_select_units"));
                return 0;
            }

            int added = 0;
            for (int i = 0; i < selected.Count; i++)
            {
                ulong uid = selected[i].ID;
                _seenOwnedUnitIds.Add(uid);
                if (sq.UnitIds.Contains(uid)) continue;
                DetachUnitFromExistingSquadInternal(uid);
                sq.UnitIds.Add(uid);
                _unitToSquadId[uid] = sq.Id;
                _manualSuspendUntilGameMs.Remove(uid);
                added++;
            }

            if (sq.Mode == AdjutantSquadMode.SemiAuto && sq.UnitIds.Count > sq.SoftCap)
                sq.SoftCap = Math.Min(MaxSoftCap, sq.UnitIds.Count);

            SelectedSquadId = sq.Id;
            EmitToast(Loc.F("adj.toast_merged", added, sq.GetDisplayName(), sq.UnitIds.Count));
            return added;
        }

        public static int EjectSelectionOrSelectedSquad()
        {
            List<DXEntity> selected = GetSelectedControllableUnits();
            int removed = 0;
            if (selected.Count > 0)
            {
                for (int i = 0; i < selected.Count; i++)
                {
                    if (DetachUnitFromExistingSquadInternal(selected[i].ID))
                        removed++;
                }
                if (removed > 0)
                {
                    EmitToast(Loc.F("adj.toast_ejected_units", removed));
                    return removed;
                }
            }

            AdjutantSquad sq = GetSquadById(SelectedSquadId);
            if (sq != null)
            {
                int cnt = sq.UnitIds.Count;
                DisbandSquad(sq.Id);
                return cnt;
            }
            return 0;
        }

        private static void ClearPerUnitTracking(ulong unitId)
        {
            _unitToSquadId.Remove(unitId);
            _manualSuspendUntilGameMs.Remove(unitId);
            _manualPushGraceUntilGameMs.Remove(unitId);
            _unitTargetPriority.Remove(unitId);
            _unitPrioLastSwitchGameMs.Remove(unitId);
            _unitPrevPos.Remove(unitId);
            _unitFireCycle.Remove(unitId);
            _unitLastOrder.Remove(unitId);
            _unitFocusTargetId.Remove(unitId);
            _unitStuckMonitor.Remove(unitId);
            _unitV9CmdKind.Remove(unitId);
            _unitV9CmdTarget.Remove(unitId);
            _unitV9InCombat.Remove(unitId);
        }

        public static void DisbandSquad(int squadId)
        {
            for (int i = 0; i < _squads.Count; i++)
            {
                AdjutantSquad sq = _squads[i];
                if (sq.Id != squadId) continue;
                string name = sq.GetDisplayName();
                foreach (ulong uid in sq.UnitIds)
                    ClearPerUnitTracking(uid);
                sq.UnitIds.Clear();
                _squads.RemoveAt(i);
                if (PickingSectorSquadId == squadId)
                    PickingSectorSquadId = 0;
                if (SelectedSquadId == squadId)
                    SelectedSquadId = _squads.Count > 0 ? _squads[Math.Min(i, _squads.Count - 1)].Id : 0;
                EmitToast(Loc.F("adj.toast_disbanded", name));
                return;
            }
        }

        public static void CycleSquadMode(int squadId)
        {
            AdjutantSquad sq = GetSquadById(squadId);
            if (sq == null) return;
            sq.SilenceRetreating = false;
            switch (sq.Mode)
            {
                case AdjutantSquadMode.SemiAuto:
                    sq.Mode = AdjutantSquadMode.LocalAssist;
                    sq.AutoAcceptNewUnits = false;
                    UpdateSquadAnchorToCentroid(sq);
                    break;
                case AdjutantSquadMode.LocalAssist:
                    sq.Mode = AdjutantSquadMode.Paused;
                    break;
                default:
                    sq.Mode = AdjutantSquadMode.SemiAuto;
                    break;
            }
            SelectedSquadId = sq.Id;
        }

        public static void ToggleSquadPause(int squadId)
        {
            AdjutantSquad sq = GetSquadById(squadId);
            if (sq == null) return;
            sq.SilenceRetreating = false;
            sq.Mode = sq.Mode == AdjutantSquadMode.Paused ? AdjutantSquadMode.SemiAuto : AdjutantSquadMode.Paused;
            SelectedSquadId = sq.Id;
        }

        public static void ToggleSquadWeaponsFree(int squadId)
        {
            AdjutantSquad sq = GetSquadById(squadId);
            if (sq == null) return;
            sq.WeaponsFree = !sq.WeaponsFree;
            SelectedSquadId = sq.Id;
        }

        public static void ToggleSquadAutoAccept(int squadId)
        {
            AdjutantSquad sq = GetSquadById(squadId);
            if (sq == null) return;
            sq.AutoAcceptNewUnits = !sq.AutoAcceptNewUnits;
            SelectedSquadId = sq.Id;
        }

        public static void AdjustSquadSoftCap(int squadId, int delta)
        {
            AdjutantSquad sq = GetSquadById(squadId);
            if (sq == null) return;
            sq.SoftCap = Math.Max(MinSoftCap, Math.Min(MaxSoftCap, sq.SoftCap + delta));
            SelectedSquadId = sq.Id;
        }

        public static void AssignSquadSector(int squadId, PointF worldCenter, float radius)
        {
            AdjutantSquad sq = GetSquadById(squadId);
            if (sq == null) return;
            int gN = DXWorldGrid.NCells > 0 ? DXWorldGrid.NCells : 256;
            float cx = Math.Max(6f, Math.Min(gN - 6f, worldCenter.X));
            float cy = Math.Max(6f, Math.Min(gN - 6f, worldCenter.Y));
            float r = Math.Max(MinSectorRadius, Math.Min(MaxSectorRadius, (float)Math.Round(radius)));

            sq.Mode = AdjutantSquadMode.SemiAuto;
            sq.HasCustomSector = true;
            sq.SectorCenter = new PointF(cx, cy);
            sq.SectorRadius = r;
            sq.SilenceRetreating = false;
            SelectedSquadId = sq.Id;
            PickingSectorSquadId = 0;

            if (sq.AutoNamedDirection)
            {
                PointF home = ResolveLocalCommandCenterPosition(sq.SectorCenter);
                sq.CustomLabel = ComputeDirectionalLabel(sq.SectorCenter, home, isDefaultPatrol: false);
            }

            EmitToast(Loc.F("adj.toast_sector_set", sq.GetDisplayName(), (int)r));
        }

        public static void ClearSquadSector(int squadId)
        {
            AdjutantSquad sq = GetSquadById(squadId);
            if (sq == null) return;
            sq.HasCustomSector = false;
            PickingSectorSquadId = 0;
            SelectedSquadId = sq.Id;
            EmitToast(Loc.F("adj.toast_sector_cleared", sq.GetDisplayName()));
        }

        public static void AdjustSquadSectorRadius(int squadId, float delta)
        {
            AdjutantSquad sq = GetSquadById(squadId);
            if (sq == null) return;
            if (!sq.HasCustomSector)
            {
                PointF home = ResolveLocalCommandCenterPosition(new PointF(128f, 128f));
                UpdateSquadAnchorToCentroid(sq);
                sq.HasCustomSector = true;
                sq.SectorCenter = sq.HasLocalAnchor ? sq.LocalAnchor : home;
                sq.SectorRadius = DefaultSectorRadius;
            }
            sq.SectorRadius = Math.Max(MinSectorRadius, Math.Min(MaxSectorRadius, (float)Math.Round(sq.SectorRadius + delta)));
            SelectedSquadId = sq.Id;
        }

        public static void CycleSquadSectorPresetRadius(int squadId)
        {
            AdjutantSquad sq = GetSquadById(squadId);
            if (sq == null) return;
            if (!sq.HasCustomSector)
            {
                PointF home = ResolveLocalCommandCenterPosition(new PointF(128f, 128f));
                UpdateSquadAnchorToCentroid(sq);
                sq.HasCustomSector = true;
                sq.SectorCenter = sq.HasLocalAnchor ? sq.LocalAnchor : home;
                sq.SectorRadius = 14f;
                return;
            }
            if (sq.SectorRadius < 18f) sq.SectorRadius = 22f;
            else if (sq.SectorRadius < 28f) sq.SectorRadius = 32f;
            else sq.SectorRadius = 14f;
            SelectedSquadId = sq.Id;
        }

        public static void TriggerSilenceRetreat(int squadId)
        {
            AdjutantSquad sq = GetSquadById(squadId);
            if (sq == null || sq.UnitIds.Count == 0) return;

            var game = DXGame.Current;
            if (game == null) return;
            EnsureCommandsAndReflection();
            if (_cmdIdTravel == 0) return;

            PointF fallback = sq.HasLocalAnchor ? sq.LocalAnchor : new PointF(128f, 128f);
            PointF home = ResolveLocalCommandCenterPosition(fallback);
            sq.SilenceRetreating = true;
            sq.SilenceRetreatStartedGameMs = game.GameTimeInt;
            sq.LocalAnchor = home;
            sq.HasLocalAnchor = true;
            sq.LocalAnchorIsHold = true;

            var ids = new List<ulong>(sq.UnitIds.Count);
            foreach (ulong uid in sq.UnitIds)
            {
                DXEntity e = game.GetEntityByID(uid);
                if (e != null && !e.Disposed && e.InScene && GameBridge.GetLifeValue(e) > 0)
                {
                    ids.Add(uid);
                    _manualSuspendUntilGameMs.Remove(uid);
                }
            }

            if (ids.Count > 0)
            {
                ids.Sort();
                DispatchGroupMove(ids.ToArray(), home);
                long nowMs = game.GameTimeInt;
                for (int i = 0; i < ids.Count; i++)
                    RecordIssuedOrder(ids[i], 1, home.X, home.Y, nowMs);
            }
            EmitToast(Loc.F("adj.toast_silence_retreat", sq.GetDisplayName()));
        }

        /// <summary>
        /// Notifies TacticalAdjutantManager when the local player issues a manual order to units
        /// (works identically in Singleplayer, Archon, and Multi-Faction).
        /// </summary>
        public static void NotifyLocalPlayerManualOrder(object zxCommand, ulong[] executorIds, PointF targetPos, ulong targetEntityId)
        {
            if (IsAdjutantDispatching || CommandExecutor.IsReplayingCommand || LockstepClock.IsSimulationThreadActive)
                return;
            if (zxCommand == null || executorIds == null || executorIds.Length == 0 || _unitToSquadId.Count == 0)
                return;

            string cmdTypeName = GetCachedTypeName(zxCommand.GetType());
            bool isPrioStrong = string.Equals(cmdTypeName, "SetTargetPriorityStrongest", StringComparison.Ordinal);
            bool isPrioNear = string.Equals(cmdTypeName, "SetTargetPriorityNearest", StringComparison.Ordinal);
            if (isPrioStrong || isPrioNear)
            {
                long prioNowMs = DXGame.Current?.GameTimeInt ?? 0;
                byte newPrio = isPrioStrong ? (byte)1 : (byte)0;
                for (int i = 0; i < executorIds.Length; i++)
                {
                    ulong uid = executorIds[i];
                    if (!_unitToSquadId.ContainsKey(uid)) continue;
                    _unitTargetPriority[uid] = newPrio;
                    _unitPrioLastSwitchGameMs[uid] = prioNowMs;
                }
                return;
            }

            bool isTravel = string.Equals(cmdTypeName, "Travel", StringComparison.Ordinal);
            bool isAttack = string.Equals(cmdTypeName, "Attack", StringComparison.Ordinal)
                         || string.Equals(cmdTypeName, "Patrol", StringComparison.Ordinal)
                         || string.Equals(cmdTypeName, "Chase", StringComparison.Ordinal);
            bool isHoldOrStop = string.Equals(cmdTypeName, "Hold", StringComparison.Ordinal)
                             || string.Equals(cmdTypeName, "Stop", StringComparison.Ordinal);

            if (!isTravel && !isAttack && !isHoldOrStop)
                return;

            // Travel onto a tower (CUnitsHolder) is a garrison order -> suspend during approach without permanent ejection!
            if (isTravel && targetEntityId != 0UL)
            {
                DXEntity tgtEnt = DXGame.Current?.GetEntityByID(targetEntityId);
                if (tgtEnt != null && GameBridge.TypeCUnitsHolder != null && GameBridge.HasComponent(tgtEnt, GameBridge.TypeCUnitsHolder))
                {
                    NotifyLocalPlayerTowerGarrisonOrder(executorIds);
                    return;
                }
                if (tgtEnt != null && GameBridge.IsEnemyOrAttackableCapsule(tgtEnt, DXGame.Current?.GetEntityByID(executorIds[0])))
                {
                    isTravel = false;
                    isAttack = true;
                }
            }

            long nowGameMs = DXGame.Current?.GameTimeInt ?? 0;
            bool permRelease = LocalPreferencesStore.AdjutantPermanentReleaseOnRightClick;
            int permRemoved = 0;

            for (int i = 0; i < executorIds.Length; i++)
            {
                ulong uid = executorIds[i];
                if (!_unitToSquadId.TryGetValue(uid, out int sqId))
                    continue;
                AdjutantSquad sq = GetSquadById(sqId);
                if (sq == null)
                    continue;

                _unitFocusTargetId.Remove(uid);
                _unitLastOrder.Remove(uid);
                _unitV9CmdKind.Remove(uid);
                _unitV9CmdTarget.Remove(uid);
                _unitV9InCombat.Remove(uid);

                if (isTravel)
                {
                    if (permRelease)
                    {
                        DetachUnitFromExistingSquadInternal(uid);
                        permRemoved++;
                    }
                    else
                    {
                        _manualSuspendUntilGameMs[uid] = nowGameMs + ManualRightClickSuspendMs;
                        if (targetPos != PointF.Empty)
                        {
                            sq.LocalAnchor = targetPos;
                            sq.HasLocalAnchor = true;
                            sq.LocalAnchorIsHold = false;
                        }
                    }
                }
                else if (isAttack)
                {
                    sq.SilenceRetreating = false;
                    _manualSuspendUntilGameMs.Remove(uid);
                    _manualPushGraceUntilGameMs[uid] = nowGameMs + 900L;
                    if (targetPos != PointF.Empty)
                    {
                        sq.LocalAnchor = targetPos;
                        sq.HasLocalAnchor = true;
                        sq.LocalAnchorIsHold = false;
                    }
                }
                else if (isHoldOrStop)
                {
                    sq.SilenceRetreating = false;
                    _manualSuspendUntilGameMs.Remove(uid);
                    DXEntity e = DXGame.Current?.GetEntityByID(uid);
                    if (e != null && !e.Disposed)
                    {
                        sq.LocalAnchor = e.Position;
                        sq.HasLocalAnchor = true;
                        sq.LocalAnchorIsHold = true;
                    }
                }
            }

            if (permRemoved > 0)
                EmitToast(Loc.F("adj.toast_perm_released", permRemoved));
        }

        /// <summary>
        /// Suspends squad units heading to garrison a tower (via F hotkey or manual right-click on CUnitsHolder)
        /// so Tactical Adjutant never pulls them back en route, while preserving squad membership for V ungarrison.
        /// </summary>
        public static void NotifyLocalPlayerTowerGarrisonOrder(IList<ulong> assignedUnitIds)
        {
            if (assignedUnitIds == null || assignedUnitIds.Count == 0 || _unitToSquadId.Count == 0)
                return;
            long nowGameMs = DXGame.Current?.GameTimeInt ?? 0;
            long suspendUntil = nowGameMs + Math.Max(ManualRightClickSuspendMs, 8000L);
            for (int i = 0; i < assignedUnitIds.Count; i++)
            {
                ulong uid = assignedUnitIds[i];
                if (_unitToSquadId.ContainsKey(uid))
                {
                    _manualSuspendUntilGameMs[uid] = suspendUntil;
                    _manualPushGraceUntilGameMs.Remove(uid);
                    _unitFocusTargetId.Remove(uid);
                    _unitLastOrder.Remove(uid);
                    _unitV9CmdKind.Remove(uid);
                    _unitV9CmdTarget.Remove(uid);
                    _unitV9InCombat.Remove(uid);
                }
            }
        }

        private static bool IsUnitEnRouteToTower(DXGame game, DXEntity unit)
        {
            if (game == null || unit == null || unit.Disposed || GameBridge.TypeCUnitsHolder == null)
                return false;
            if (!GameBridge.TryGetCurrentTravelTargetEntityId(unit, out ulong travelTgtId) || travelTgtId == 0UL)
                return false;
            DXEntity tgt = game.GetEntityByID(travelTgtId);
            return tgt != null && !tgt.Disposed && GameBridge.HasComponent(tgt, GameBridge.TypeCUnitsHolder);
        }

        private static bool DetachUnitFromExistingSquadInternal(ulong unitId)
        {
            if (!_unitToSquadId.TryGetValue(unitId, out int oldSquadId))
                return false;
            ClearPerUnitTracking(unitId);
            AdjutantSquad oldSq = GetSquadById(oldSquadId);
            oldSq?.UnitIds.Remove(unitId);
            return true;
        }

        private static void UpdateSquadAnchorToCentroid(AdjutantSquad sq)
        {
            var game = DXGame.Current;
            if (game == null || sq == null || sq.UnitIds.Count == 0) return;
            float sx = 0f, sy = 0f;
            int cnt = 0;
            foreach (ulong uid in sq.UnitIds)
            {
                DXEntity e = game.GetEntityByID(uid);
                if (e != null && !e.Disposed && e.InScene && GameBridge.GetLifeValue(e) > 0)
                {
                    sx += e.Position.X;
                    sy += e.Position.Y;
                    cnt++;
                }
            }
            if (cnt > 0)
            {
                sq.LocalAnchor = new PointF(sx / cnt, sy / cnt);
                sq.HasLocalAnchor = true;
            }
        }

        private static PointF ComputeCentroid(List<DXEntity> units)
        {
            if (units == null || units.Count == 0) return new PointF(128f, 128f);
            float sx = 0f, sy = 0f;
            for (int i = 0; i < units.Count; i++)
            {
                sx += units[i].Position.X;
                sy += units[i].Position.Y;
            }
            return new PointF(sx / units.Count, sy / units.Count);
        }

        private static string ComputeDirectionalLabel(PointF pos, PointF home, bool isDefaultPatrol)
        {
            float dx = pos.X - home.X;
            float dy = pos.Y - home.Y;
            float dist = (float)Math.Sqrt(dx * dx + dy * dy);
            if (dist < 10f)
                return isDefaultPatrol ? Loc.T("adj.dir_home_patrol") : Loc.T("adj.dir_center");

            PointF spPos = DXWorldGrid.ScenePointFromWorldPoint(pos);
            PointF spHome = DXWorldGrid.ScenePointFromWorldPoint(home);
            double ang = Math.Atan2(spPos.Y - spHome.Y, spPos.X - spHome.X) * (180.0 / Math.PI);
            if (ang < 0) ang += 360.0;

            if (ang >= 337.5 || ang < 22.5) return Loc.T("adj.dir_e");
            if (ang < 67.5) return Loc.T("adj.dir_se");
            if (ang < 112.5) return Loc.T("adj.dir_s");
            if (ang < 157.5) return Loc.T("adj.dir_sw");
            if (ang < 202.5) return Loc.T("adj.dir_w");
            if (ang < 247.5) return Loc.T("adj.dir_nw");
            if (ang < 292.5) return Loc.T("adj.dir_n");
            return Loc.T("adj.dir_ne");
        }

        private static void EmitToast(string msg)
        {
            if (string.IsNullOrEmpty(msg)) return;
            OnToastMessage?.Invoke(msg);
        }

        public static void GetSummaryCounts(out int runningSquads, out int emptyActiveSquads, out int totalManagedUnits)
        {
            runningSquads = 0;
            emptyActiveSquads = 0;
            totalManagedUnits = 0;
            for (int i = 0; i < _squads.Count; i++)
            {
                AdjutantSquad sq = _squads[i];
                int c = sq.UnitIds.Count;
                totalManagedUnits += c;
                if (!MasterPaused && sq.Mode != AdjutantSquadMode.Paused)
                {
                    if (c > 0) runningSquads++;
                    else emptyActiveSquads++;
                }
            }
        }

        /// <summary>
        /// Main per-frame update called from CoopSessionManager.OnFrameTick() (DXGame.StartFrame Postfix).
        /// Evaluates neural micro every 250ms of simulation GameTime when active squads exist.
        /// </summary>
        public static void Tick()
        {
            if (!IsAvailableInCurrentLevel())
                return;

            var game = DXGame.Current;
            object ls = GameBridge.CurrentLevelState;
            if (game == null || ls == null)
                return;

            CheckAndBindLevelIdentity(ls);
            SeedInitialOwnedUnitsIfNeeded();

            long nowGameMs = game.GameTimeInt;
            if (_lastMicroStepGameMs > 0 && nowGameMs < _lastMicroStepGameMs)
            {
                // Auto-resync snapshot rollback (even while paused!): clear all timestamped & HP/pos caches.
                _unitLastOrder.Clear();
                _unitStuckMonitor.Clear();
                _unitV9CmdKind.Clear();
                _unitV9CmdTarget.Clear();
                _unitV9InCombat.Clear();
                _manualSuspendUntilGameMs.Clear();
                _manualPushGraceUntilGameMs.Clear();
                _unitTargetPriority.Clear();
                _unitPrioLastSwitchGameMs.Clear();
                _unitPrevPos.Clear();
                _unitFireCycle.Clear();
                _prevBuildingHp.Clear();
                _buildingUnderAttack.Clear();
                _prevEnemyPos.Clear();
                _rememberedHazards.Clear();
                _bldgPathFieldCache.Clear();
                _lastWavePollGameMs = -10000L;
                for (int i = 0; i < _squads.Count; i++)
                {
                    if (_squads[i].SilenceRetreating)
                        _squads[i].SilenceRetreatStartedGameMs = nowGameMs;
                }
                _lastMicroStepGameMs = nowGameMs;
            }

            bool isPaused = LockstepClock.PausedBySession || game.Paused;
            if (isPaused)
            {
                PruneDeadUnitsOnly(game);
                return;
            }

            if (_lastMicroStepGameMs >= 0 && (nowGameMs - _lastMicroStepGameMs) < MicroStepIntervalGameMs)
                return;

            float dtSec = _lastMicroStepGameMs > 0 && nowGameMs > _lastMicroStepGameMs
                ? Math.Max(0.05f, Math.Min(2.0f, (nowGameMs - _lastMicroStepGameMs) * 0.001f))
                : 0.25f;
            _lastMicroStepGameMs = nowGameMs;

            PruneDeadUnitsAndRecruitNew(game);
            if (MasterPaused || _squads.Count == 0)
                return;

            bool anyActive = false;
            for (int i = 0; i < _squads.Count; i++)
            {
                if (_squads[i].Mode != AdjutantSquadMode.Paused && _squads[i].UnitIds.Count > 0)
                {
                    anyActive = true;
                    break;
                }
            }
            if (!anyActive)
                return;

            try
            {
                RunMicroStep(game, ls, nowGameMs, dtSec);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[TacticalAdjutant] Micro step error: {ex.Message}");
            }
        }

        private static void CheckAndBindLevelIdentity(object ls)
        {
            bool inCoop = CoopSessionManager.IsSessionActive;
            int coopSeed = inCoop ? LockstepClock.SyncedRandomSeed : 0;
            int nCells = DXWorldGrid.NCells;

            if (inCoop)
            {
                // In Co-op, preserve squads across in-match Auto-resync reloads (same seed & map size)!
                if (!_boundWasCoop || _boundCoopSeed != coopSeed || (_boundNCells != 0 && _boundNCells != nCells))
                {
                    Reset();
                    _boundWasCoop = true;
                    _boundCoopSeed = coopSeed;
                    _boundNCells = nCells;
                }
            }
            else
            {
                if (_boundWasCoop || (_boundSingleplayerLevelState != null && !ReferenceEquals(_boundSingleplayerLevelState, ls)))
                {
                    Reset();
                }
                _boundWasCoop = false;
                _boundSingleplayerLevelState = ls;
                _boundNCells = nCells;
            }
        }

        private static void SeedInitialOwnedUnitsIfNeeded()
        {
            if (_initialRosterSeeded) return;
            var game = DXGame.Current;
            if (game == null) return;
            _initialRosterSeeded = true;
            foreach (DXEntity e in EnumerateHumanUnitsFast(game))
            {
                if (IsControllableCombatUnit(e))
                    _seenOwnedUnitIds.Add(e.ID);
            }
        }

        private static void PruneDeadUnitsOnly(DXGame game)
        {
            if (_unitToSquadId.Count == 0) return;
            var dead = new List<ulong>();
            foreach (var kv in _unitToSquadId)
            {
                DXEntity e = game.GetEntityByID(kv.Key);
                if (e == null || e.Disposed || !GameBridge.IsPlayerEntity(e) || GameBridge.GetLifeValue(e) <= 0)
                    dead.Add(kv.Key);
            }
            for (int i = 0; i < dead.Count; i++)
                DetachUnitFromExistingSquadInternal(dead[i]);
        }

        private static void PruneDeadUnitsAndRecruitNew(DXGame game)
        {
            PruneDeadUnitsOnly(game);

            bool anyRecruiting = false;
            for (int i = 0; i < _squads.Count; i++)
            {
                AdjutantSquad sq = _squads[i];
                if (sq.AutoAcceptNewUnits && sq.Mode != AdjutantSquadMode.Paused && sq.UnitIds.Count < sq.SoftCap)
                {
                    anyRecruiting = true;
                    break;
                }
            }

            // Still record newly spawned units into _seenOwnedUnitIds over the tiny indexed TypeHuman set (<150 ents)
            // so creating a squad mid-game never falsely steals pre-existing barracks units!
            foreach (DXEntity e in EnumerateHumanUnitsFast(game))
            {
                if (!IsControllableCombatUnit(e)) continue;
                if (!_seenOwnedUnitIds.Add(e.ID)) continue; // Already existed; never kidnap pre-existing units!

                if (!anyRecruiting || _unitToSquadId.ContainsKey(e.ID))
                    continue;

                AdjutantSquad bestSq = null;
                float bestDistSq = float.MaxValue;
                PointF up = e.Position;
                for (int s = 0; s < _squads.Count; s++)
                {
                    AdjutantSquad sq = _squads[s];
                    if (!sq.AutoAcceptNewUnits || sq.Mode == AdjutantSquadMode.Paused || sq.UnitIds.Count >= sq.SoftCap)
                        continue;
                    PointF refPt = sq.HasCustomSector ? sq.SectorCenter : (sq.HasLocalAnchor ? sq.LocalAnchor : up);
                    float dx = up.X - refPt.X;
                    float dy = up.Y - refPt.Y;
                    float d2 = dx * dx + dy * dy;
                    if (d2 < bestDistSq)
                    {
                        bestDistSq = d2;
                        bestSq = sq;
                    }
                }

                if (bestSq != null)
                {
                    bestSq.UnitIds.Add(e.ID);
                    _unitToSquadId[e.ID] = bestSq.Id;
                }
            }
        }

        private static PointF ResolveLocalCommandCenterPosition(PointF fallback)
        {
            var game = DXGame.Current;
            if (game == null) return fallback;

            bool multiFaction = CoopSessionManager.IsMultiFactionActive;
            byte localPid = CommandInterceptor.LocalPlayerId;

            PointF best = fallback;
            float bestD2 = float.MaxValue;

            IReadOnlyList<DXEntity> ccs = GameBridge.GetAliveCommandCentersCached();
            if (ccs != null && ccs.Count > 0)
            {
                for (int i = 0; i < ccs.Count; i++)
                {
                    DXEntity e = ccs[i];
                    if (e == null || e.Disposed || !GameBridge.IsPlayerEntity(e)) continue;
                    if (multiFaction && !FactionOwnershipTracker.CanPlayerControl(localPid, e)) continue;
                    float dx = e.Position.X - fallback.X;
                    float dy = e.Position.Y - fallback.Y;
                    float d2 = dx * dx + dy * dy;
                    if (d2 < bestD2) { bestD2 = d2; best = e.Position; }
                }
                if (bestD2 < float.MaxValue)
                    return best;
            }

            if (GameBridge.TypeCommandCenter != null && game.EntitiesOfType(GameBridge.TypeCommandCenter) is IEnumerable<DXEntity> ccEnum)
            {
                foreach (DXEntity e in ccEnum)
                {
                    if (e == null || e.Disposed || !GameBridge.IsPlayerEntity(e)) continue;
                    if (multiFaction && !FactionOwnershipTracker.CanPlayerControl(localPid, e)) continue;
                    float dx = e.Position.X - fallback.X;
                    float dy = e.Position.Y - fallback.Y;
                    float d2 = dx * dx + dy * dy;
                    if (d2 < bestD2) { bestD2 = d2; best = e.Position; }
                }
            }
            return best;
        }

        private static void EnsureCommandsAndReflection()
        {
            if (!_cmdIdsResolved && GameBridge.GameAssembly != null)
            {
                _cmdIdTravel = GameBridge.GetTravelCommandId();
                _cmdIdAttack = ResolveCommandIdByName("ZX.Commands.Attack");
                _cmdIdStop = ResolveCommandIdByName("ZX.Commands.Stop");
                _cmdIdTargetStrongest = ResolveCommandIdByName("ZX.Commands.SetTargetPriorityStrongest");
                _cmdIdTargetNearest = ResolveCommandIdByName("ZX.Commands.SetTargetPriorityNearest");
                if (_cmdIdTravel != 0 && _cmdIdAttack != 0 && _cmdIdStop != 0
                    && _cmdIdTargetStrongest != 0 && _cmdIdTargetNearest != 0)
                    _cmdIdsResolved = true;
            }

            if (!_reflectionResolved && GameBridge.GameAssembly != null)
            {
                if (_typeZombie == null)
                    _typeZombie = GameBridge.TypeZombie ?? GameBridge.GameAssembly.GetType("ZX.Entities.Zombie");
                if (_typeStructure == null)
                    _typeStructure = GameBridge.TypeStructure ?? GameBridge.GameAssembly.GetType("ZX.Entities.Structure");
                if (_typeHumanArmy == null)
                    _typeHumanArmy = GameBridge.TypeHumanArmyUnit;
                if (_typeHuman == null)
                    _typeHuman = GameBridge.TypeHuman;
                if (_typeUnitFallback == null)
                    _typeUnitFallback = GameBridge.TypeUnit ?? GameBridge.GameAssembly.GetType("ZX.Entities.Unit");
                if (_typeInfectionNest == null)
                    _typeInfectionNest = GameBridge.GameAssembly.GetType(ObfuscatedSymbols.Type_CInfectionNest);
                if (_pLayerActivity == null && GameBridge.CurrentLevelState != null)
                    _pLayerActivity = AccessTools.Property(GameBridge.CurrentLevelState.GetType(), "LayerActivity");

                object ml = GameBridge.GetMapLayersInstance();
                if (ml != null)
                {
                    Type mlType = ml.GetType();
                    if (_fMapLayersExplored == null)
                        _fMapLayersExplored = AccessTools.Field(mlType, ObfuscatedSymbols.Field_MapLayers_ExploredCells);
                    if (_fMapLayersVisible == null)
                        _fMapLayersVisible = AccessTools.Field(mlType, ObfuscatedSymbols.Field_MapLayers_VisibleCells);
                }
                if (_fMapLayersExplored != null && _fMapLayersVisible != null && _pLayerActivity != null
                    && _typeZombie != null && _typeStructure != null)
                    _reflectionResolved = true;
            }
        }

        private static int ResolveCommandIdByName(string fullName)
        {
            Type t = GameBridge.FindCommandTypeByName(fullName);
            object inst = t != null ? GameBridge.GetCommandInstanceByType(t) : null;
            return inst != null ? GameBridge.GetCommandId(inst) : 0;
        }

        private static float ResolveMapThemeNoiseMultiplier(object ls)
        {
            if (_cachedNoiseMultiplier > 0f)
                return _cachedNoiseMultiplier;

            float resolved = 1.0f;
            try
            {
                object sp = GameBridge.GetGameStateProperty("SurvivalModeParams");
                string val = sp != null
                    ? (AccessTools.Property(sp.GetType(), "ThemeType")?.GetValue(sp)?.ToString() ?? string.Empty)
                    : string.Empty;
                if (string.IsNullOrEmpty(val) && ls != null)
                {
                    PropertyInfo pTheme = AccessTools.Property(ls.GetType(), "ThemeType")
                                       ?? AccessTools.Property(ls.GetType(), "MapTheme");
                    val = pTheme?.GetValue(ls)?.ToString() ?? string.Empty;
                }
                if (val.IndexOf("Alpine", StringComparison.OrdinalIgnoreCase) >= 0
                    || val.IndexOf("Peaceful", StringComparison.OrdinalIgnoreCase) >= 0
                    || string.Equals(val, "AL", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(val, "Meadow", StringComparison.OrdinalIgnoreCase))
                    resolved = 0.5f;
                else if (val.IndexOf("Desert", StringComparison.OrdinalIgnoreCase) >= 0
                    || val.IndexOf("Wasteland", StringComparison.OrdinalIgnoreCase) >= 0
                    || string.Equals(val, "DS", StringComparison.OrdinalIgnoreCase))
                    resolved = 1.3f;
            }
            catch { }

            _cachedNoiseMultiplier = resolved;
            return resolved;
        }

        private static void RunMicroStep(DXGame game, object ls, long nowGameMs, float dtSec)
        {
            EnsureCommandsAndReflection();
            if (_cmdIdTravel == 0 || _cmdIdAttack == 0)
                return;

            int nCells = DXWorldGrid.NCells > 0 ? DXWorldGrid.NCells : 256;
            const int UnexploredArgb = -16777216;      // Color.Black.ToArgb()
            const int ShadowUnwatchedArgb = -1610612736;

            int[] exploredArr = null;
            int[] visibleArr = null;
            int[,] activityGrid = null;
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain = null;
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects = null;

            LockstepClock.EnterVisualVfxContext();
            List<BldgObsItem> ownBuildings;
            List<BldgObsItem> ownTraps;
            List<PointF> ownWalls;
            List<SolidBldgObstacle> solidObstacles;
            HashSet<ulong> playerBuildingIds;
            List<EnemyObsItem> allVisibleEnemies;
            List<PointF> doomBuildings;
            Dictionary<ulong, float> bldgApproachDist;
            List<HaloSleeperItem> haloUnexpSleepers;
            DXEntity primaryCc = null;
            float noiseMul;

            bool fullReveal = GameBridge.IsFullMapRevealed();
            TacticalMicroPolicyNet policy = TacticalMicroPolicyNet.Default;
            bool useDefLifeRatio = policy.SupportsVanilla55;
            try
            {
                object ml = GameBridge.GetMapLayersInstance();
                if (ml != null && !fullReveal)
                {
                    try { exploredArr = _fMapLayersExplored?.GetValue(ml) as int[]; } catch { }
                    try { visibleArr = _fMapLayersVisible?.GetValue(ml) as int[]; } catch { }
                }
                var curLevel = DXLevel.Current;
                if (curLevel != null)
                    GameBridge.TryGetGeneratedLevelContext(curLevel, out _, out _, out layerTerrain, out layerObjects, out _, out _);
                try { activityGrid = (_pLayerActivity ?? (_pLayerActivity = AccessTools.Property(ls.GetType(), "LayerActivity")))?.GetValue(ls) as int[,]; } catch { }

                noiseMul = ResolveMapThemeNoiseMultiplier(ls);

                // Decay building damage reflex map aligned to Micro v9b (BLDG_UATK_HALFLIFE_S = 2.0s)
                float decayFactor = (float)Math.Pow(0.5, Math.Min(Math.Max(0.05, dtSec) / 2.0, 4.0));
                var decayKeys = new List<ulong>(_buildingUnderAttack.Keys);
                for (int i = 0; i < decayKeys.Count; i++)
                {
                    ulong k = decayKeys[i];
                    float v = _buildingUnderAttack[k] * decayFactor;
                    if (v < 0.05f) _buildingUnderAttack.Remove(k);
                    else _buildingUnderAttack[k] = v;
                }

                bool multiFaction = CoopSessionManager.IsMultiFactionActive;
                byte localPid = CommandInterceptor.LocalPlayerId;

                ownBuildings = new List<BldgObsItem>(64);
                ownTraps = new List<BldgObsItem>(32);
                ownWalls = new List<PointF>(64);
                solidObstacles = new List<SolidBldgObstacle>(128);
                playerBuildingIds = new HashSet<ulong>();
                allVisibleEnemies = new List<EnemyObsItem>(128);
                doomBuildings = new List<PointF>(8);
                bldgApproachDist = new Dictionary<ulong, float>(16);
                haloUnexpSleepers = new List<HaloSleeperItem>(64);
                var observedHazardIds = new HashSet<ulong>();

                // Narrow-blurred senseHalo AABB over active managed combat units (<= 26c acoustic hearing boundary;
                // strictly aggregated scalar wake deltas & building approach distance — ZERO hidden enemy tokens!)
                float unitMinX = float.MaxValue, unitMaxX = float.MinValue;
                float unitMinY = float.MaxValue, unitMaxY = float.MinValue;
                bool hasUnitAabb = false;
                for (int s = 0; s < _squads.Count; s++)
                {
                    AdjutantSquad sqAabb = _squads[s];
                    if (sqAabb.Mode == AdjutantSquadMode.Paused || sqAabb.UnitIds.Count == 0) continue;
                    foreach (ulong uid in sqAabb.UnitIds)
                    {
                        DXEntity ue = game.GetEntityByID(uid);
                        if (ue == null || ue.Disposed || !ue.InScene) continue;
                        PointF up = ue.Position;
                        if (up.X < unitMinX) unitMinX = up.X;
                        if (up.X > unitMaxX) unitMaxX = up.X;
                        if (up.Y < unitMinY) unitMinY = up.Y;
                        if (up.Y > unitMaxY) unitMaxY = up.Y;
                        hasUnitAabb = true;
                    }
                }

                var vulnBldgIds = new List<ulong>(48);
                var vulnBldgX = new List<float>(48);
                var vulnBldgY = new List<float>(48);
                float colMinX = float.MaxValue, colMaxX = float.MinValue;
                float colMinY = float.MaxValue, colMaxY = float.MinValue;
                bool hasColAabb = false;

                // 1. Indexed Structure scan: player buildings/traps/walls + explored CInfectionNest DoomVillages (EType=7)
                Type tStruct = _typeStructure ?? GameBridge.TypeStructure;
                if (tStruct != null && game.EntitiesOfType(tStruct) is IEnumerable<DXEntity> structs)
                {
                    foreach (DXEntity e in structs)
                    {
                        if (e == null || e.Disposed || (e.ID & 0x8000000000000000UL) != 0) continue;

                        if (GameBridge.IsPlayerEntity(e))
                        {
                            int bhp = GameBridge.GetLifeValue(e);
                            if (bhp <= 0) continue;

                            playerBuildingIds.Add(e.ID);
                            string tn = GetCachedTypeName(e.GetType());

                            // Micro v4_9 solid building collision circles (include all alive friendly structures,
                            // excluding passable Gates and TrapStakes/TrapBlades; allied co-op buildings also block pathing).
                            if (tn != "GateWood" && tn != "GateStone" && tn != "TrapStakes" && tn != "TrapBlades")
                            {
                                float rSq;
                                if (tn == "CommandCenter") rSq = 4.41f;
                                else if (tn == "WallWood" || tn == "WallStone" || tn == "TeslaTower"
                                         || tn == "WatchTowerWood" || tn == "WatchTowerStone")
                                    rSq = 0.75f;
                                else
                                    rSq = 1.82f;
                                solidObstacles.Add(new SolidBldgObstacle
                                {
                                    X = e.Position.X,
                                    Y = e.Position.Y,
                                    RadiusSq = rSq
                                });
                            }

                            if (multiFaction && !FactionOwnershipTracker.CanPlayerControl(localPid, e)) continue;

                            if (_prevBuildingHp.TryGetValue(e.ID, out int oldHp) && bhp < oldHp)
                                _buildingUnderAttack[e.ID] = 1.0f;
                            _prevBuildingHp[e.ID] = bhp;

                            if (tn == "WallWood" || tn == "WallStone" || tn == "GateWood" || tn == "GateStone")
                            {
                                ownWalls.Add(e.Position);
                                continue;
                            }

                            if (tn == "CommandCenter")
                            {
                                if (primaryCc == null) primaryCc = e;
                                vulnBldgIds.Add(e.ID);
                                vulnBldgX.Add(e.Position.X);
                                vulnBldgY.Add(e.Position.Y);
                                if (e.Position.X < colMinX) colMinX = e.Position.X;
                                if (e.Position.X > colMaxX) colMaxX = e.Position.X;
                                if (e.Position.Y < colMinY) colMinY = e.Position.Y;
                                if (e.Position.Y > colMaxY) colMaxY = e.Position.Y;
                                hasColAabb = true;
                                continue;
                            }

                            float maxHp = ReadEntityMaxHp(e, bhp, BldgMaxHp.TryGetValue(tn, out float tblHp) ? tblHp : 200f);
                            if (tn == "TrapStakes" || tn == "TrapBlades")
                            {
                                if (GameBridge.IsEntityEnabled(e))
                                {
                                    ownTraps.Add(new BldgObsItem
                                    {
                                        Id = e.ID,
                                        TypeName = tn,
                                        X = e.Position.X,
                                        Y = e.Position.Y,
                                        HpRatio = ComputeBuildingHpRatio(tn, bhp, maxHp, useDefLifeRatio),
                                        UnderAtk = 0f,
                                        KindCode = -1.0f
                                    });
                                }
                                continue;
                            }

                            float kindCode = ((tn == "Ballista" || tn == "ShockingTower" || tn == "Executor") && GameBridge.IsEntityEnabled(e))
                                ? 0.5f
                                : 0.0f;
                            if (kindCode <= 0.25f && !VisionTowerTypes.Contains(tn))
                            {
                                vulnBldgIds.Add(e.ID);
                                vulnBldgX.Add(e.Position.X);
                                vulnBldgY.Add(e.Position.Y);
                                if (e.Position.X < colMinX) colMinX = e.Position.X;
                                if (e.Position.X > colMaxX) colMaxX = e.Position.X;
                                if (e.Position.Y < colMinY) colMinY = e.Position.Y;
                                if (e.Position.Y > colMaxY) colMaxY = e.Position.Y;
                                hasColAabb = true;
                            }
                            _buildingUnderAttack.TryGetValue(e.ID, out float ua);
                            ownBuildings.Add(new BldgObsItem
                            {
                                Id = e.ID,
                                TypeName = tn,
                                X = e.Position.X,
                                Y = e.Position.Y,
                                HpRatio = ComputeBuildingHpRatio(tn, bhp, maxHp, useDefLifeRatio),
                                UnderAtk = ua,
                                KindCode = kindCode
                            });
                            continue;
                        }

                        // Non-player structure: O(1) integer fog check first!
                        int ex = Math.Max(0, Math.Min(nCells - 1, e.CellX));
                        int ey = Math.Max(0, Math.Min(nCells - 1, e.CellY));
                        int cellIdx = ey * nCells + ex;
                        bool isExplored = fullReveal || (exploredArr != null && cellIdx >= 0 && cellIdx < exploredArr.Length && exploredArr[cellIdx] != UnexploredArgb);
                        bool inNestHaloAabb = !isExplored && hasUnitAabb
                            && e.Position.X >= unitMinX - 26.5f && e.Position.X <= unitMaxX + 26.5f
                            && e.Position.Y >= unitMinY - 26.5f && e.Position.Y <= unitMaxY + 26.5f;
                        if (!isExplored && !inNestHaloAabb) continue;

                        if (_typeInfectionNest != null && e.Components != null)
                        {
                            bool isNest = false;
                            for (int c = 0; c < e.Components.Count; c++)
                            {
                                if (e.Components[c] != null && _typeInfectionNest.IsInstanceOfType(e.Components[c]))
                                {
                                    isNest = true;
                                    break;
                                }
                            }
                            if (isNest)
                            {
                                int nHp = GameBridge.GetLifeValue(e);
                                if (nHp <= 0) continue;
                                if (!isExplored)
                                {
                                    // Unexplored DoomVillage acoustic intuition only (<= 26c; never added to enemy tokens!)
                                    haloUnexpSleepers.Add(new HaloSleeperItem
                                    {
                                        X = e.Position.X,
                                        Y = e.Position.Y,
                                        EType = 7
                                    });
                                    continue;
                                }
                                doomBuildings.Add(e.Position);
                                bool isWatched = fullReveal || (visibleArr != null && cellIdx >= 0 && cellIdx < visibleArr.Length && visibleArr[cellIdx] != ShadowUnwatchedArgb);
                                float nMaxHp = ReadEntityMaxHp(e, nHp, 1000f);
                                float nHpR = Clamp(nHp / Math.Max(1f, nMaxHp), 0.01f, 1.0f);
                                observedHazardIds.Add(e.ID);
                                allVisibleEnemies.Add(new EnemyObsItem
                                {
                                    Id = e.ID,
                                    X = e.Position.X,
                                    Y = e.Position.Y,
                                    EType = 7, // Micro v4 DoomVillage
                                    HpRatio = nHpR,
                                    Watched = isWatched ? 1f : 0f,
                                    Vx = 0f,
                                    Vy = 0f
                                });
                            }
                        }
                    }
                }

                // 2. Indexed Zombie scan: O(1) integer fog/watch check BEFORE reflection HP/type lookup!
                Type tZom = _typeZombie ?? GameBridge.TypeZombie;
                if (tZom != null && game.EntitiesOfType(tZom) is IEnumerable<DXEntity> zombies)
                {
                    foreach (DXEntity e in zombies)
                    {
                        if (e == null || e.Disposed || (e.ID & 0x8000000000000000UL) != 0) continue;

                        int ex = Math.Max(0, Math.Min(nCells - 1, e.CellX));
                        int ey = Math.Max(0, Math.Min(nCells - 1, e.CellY));
                        int cellIdx = ey * nCells + ex;
                        bool isExplored = fullReveal || (exploredArr != null && cellIdx >= 0 && cellIdx < exploredArr.Length && exploredArr[cellIdx] != UnexploredArgb);
                        bool isWatched = isExplored && (fullReveal || (visibleArr != null && cellIdx >= 0 && cellIdx < visibleArr.Length && visibleArr[cellIdx] != ShadowUnwatchedArgb));

                        if (!isWatched)
                        {
                            // Strictly zero live gray/black-fog enemy tokens! Only compute approved narrow-blurred
                            // senseHalo scalars (1:1 with ControlServer.cs):
                            //   A) Unexplored sleeping zombie within 26.5c of managed units -> marginal wake delta (sf[51])
                            //   B) Unwatched approaching zombie within 8.5c of a fragile building -> bldgApproachDist
                            PointF zp = e.Position;
                            bool checkAcoustic = !isExplored && hasUnitAabb
                                && zp.X >= unitMinX - 26.5f && zp.X <= unitMaxX + 26.5f
                                && zp.Y >= unitMinY - 26.5f && zp.Y <= unitMaxY + 26.5f;
                            bool checkApproach = hasColAabb
                                && zp.X >= colMinX - 8.6f && zp.X <= colMaxX + 8.6f
                                && zp.Y >= colMinY - 8.6f && zp.Y <= colMaxY + 8.6f;
                            if (!checkAcoustic && !checkApproach)
                                continue;

                            int nearBi = -1;
                            float nearDSq = 72.25f; // 8.5^2
                            if (checkApproach)
                            {
                                for (int bi = 0; bi < vulnBldgIds.Count; bi++)
                                {
                                    float dxB = vulnBldgX[bi] - zp.X;
                                    float dyB = vulnBldgY[bi] - zp.Y;
                                    float dsq = dxB * dxB + dyB * dyB;
                                    if (dsq < nearDSq)
                                    {
                                        nearDSq = dsq;
                                        nearBi = bi;
                                    }
                                }
                            }
                            if (!checkAcoustic && nearBi < 0)
                                continue;

                            if (GameBridge.GetLifeValue(e) <= 0)
                                continue;

                            GameBridge.GetEntityCombatAndMoveTargets(e, out ulong haloTgtId, out float haloMoveX, out float haloMoveY);
                            bool haloMoving = !float.IsNaN(haloMoveX) && !float.IsNaN(haloMoveY)
                                && ((haloMoveX - zp.X) * (haloMoveX - zp.X) + (haloMoveY - zp.Y) * (haloMoveY - zp.Y)) > 0.0625f;

                            if (checkAcoustic && haloTgtId == 0UL && !haloMoving)
                            {
                                haloUnexpSleepers.Add(new HaloSleeperItem
                                {
                                    X = zp.X,
                                    Y = zp.Y,
                                    EType = GetCachedZombieEType(e.GetType())
                                });
                            }

                            if (nearBi >= 0)
                            {
                                bool approaching = haloTgtId > 0UL;
                                if (!approaching && haloMoving)
                                {
                                    float mvDx = haloMoveX - zp.X;
                                    float mvDy = haloMoveY - zp.Y;
                                    float bDx = vulnBldgX[nearBi] - zp.X;
                                    float bDy = vulnBldgY[nearBi] - zp.Y;
                                    approaching = (mvDx * bDx + mvDy * bDy) > 0f;
                                }
                                if (approaching)
                                {
                                    ulong bid = vulnBldgIds[nearBi];
                                    float dist = (float)Math.Sqrt(nearDSq);
                                    if (!bldgApproachDist.TryGetValue(bid, out float prevD) || dist < prevD)
                                        bldgApproachDist[bid] = dist;
                                }
                            }
                            continue;
                        }

                        int zHp = GameBridge.GetLifeValue(e);
                        if (zHp <= 0)
                        {
                            _rememberedHazards.Remove(e.ID);
                            continue;
                        }

                        int eType = GetCachedZombieEType(e.GetType());
                        float zMaxHp = ReadEntityMaxHp(e, zHp, 60f);
                        float zHpRatio = Clamp(zHp / Math.Max(1f, zMaxHp), 0.01f, 1.0f);

                        PointF ep = e.Position;
                        float vx = 0f, vy = 0f;
                        EnemyTrackState nextTrack;
                        if (_prevEnemyPos.TryGetValue(e.ID, out EnemyTrackState prevTr) && nowGameMs > prevTr.LastSeenGameMs)
                        {
                            float dtInst = (nowGameMs - prevTr.LastSeenGameMs) / 1000f;
                            float vxEma = prevTr.VxEma;
                            float vyEma = prevTr.VyEma;
                            if (dtInst >= 0.05f && dtInst <= 2.5f)
                            {
                                float ddx = ep.X - prevTr.LastPos.X;
                                float ddy = ep.Y - prevTr.LastPos.Y;
                                float dd = (float)Math.Sqrt(ddx * ddx + ddy * ddy);
                                if (dd <= 4.0f)
                                {
                                    float ivx = dd > 0.015f ? Clamp(ddx / dtInst, -5.5f, 5.5f) : 0f;
                                    float ivy = dd > 0.015f ? Clamp(ddy / dtInst, -5.5f, 5.5f) : 0f;
                                    vxEma = vxEma * 0.45f + ivx * 0.55f;
                                    vyEma = vyEma * 0.45f + ivy * 0.55f;
                                }
                            }
                            else
                            {
                                vxEma = 0f;
                                vyEma = 0f;
                            }

                            vx = vxEma;
                            vy = vyEma;

                            float dtAnc = (nowGameMs - prevTr.AnchorGameMs) / 1000f;
                            PointF ancPos = prevTr.AnchorPos;
                            long ancMs = prevTr.AnchorGameMs;
                            if (dtAnc >= 0.50f && dtAnc <= 2.5f)
                            {
                                float adx = ep.X - ancPos.X;
                                float ady = ep.Y - ancPos.Y;
                                float ad = (float)Math.Sqrt(adx * adx + ady * ady);
                                if (ad > 0.06f && ad <= 8.0f)
                                {
                                    float avx = Clamp(adx / dtAnc, -5.5f, 5.5f);
                                    float avy = Clamp(ady / dtAnc, -5.5f, 5.5f);
                                    if ((avx * avx + avy * avy) > (vx * vx + vy * vy))
                                    {
                                        vx = avx;
                                        vy = avy;
                                    }
                                }
                            }
                            if (dtAnc >= 1.25f || dtInst > 2.5f)
                            {
                                ancPos = dtInst <= 2.5f ? prevTr.LastPos : ep;
                                ancMs = dtInst <= 2.5f ? prevTr.LastSeenGameMs : nowGameMs;
                            }

                            nextTrack = new EnemyTrackState
                            {
                                LastPos = ep,
                                AnchorPos = ancPos,
                                LastSeenGameMs = nowGameMs,
                                AnchorGameMs = ancMs,
                                VxEma = vxEma,
                                VyEma = vyEma
                            };
                        }
                        else
                        {
                            nextTrack = new EnemyTrackState
                            {
                                LastPos = ep,
                                AnchorPos = ep,
                                LastSeenGameMs = nowGameMs,
                                AnchorGameMs = nowGameMs,
                                VxEma = 0f,
                                VyEma = 0f
                            };
                        }
                        _prevEnemyPos[e.ID] = nextTrack;

                        if (eType >= 5) // Mutant (5) or Giant (6)
                        {
                            observedHazardIds.Add(e.ID);
                            _rememberedHazards[e.ID] = new RememberedHazardState
                            {
                                FrozenPos = ep,
                                EType = eType,
                                HpRatio = zHpRatio,
                                LastWatchedGameMs = nowGameMs
                            };
                        }

                        ulong zTargetId = 0UL;
                        GameBridge.GetEntityCombatAndMoveTargets(e, out zTargetId, out _, out _);

                        allVisibleEnemies.Add(new EnemyObsItem
                        {
                            Id = e.ID,
                            TargetEntityId = zTargetId,
                            X = ep.X,
                            Y = ep.Y,
                            EType = eType,
                            HpRatio = zHpRatio,
                            Watched = 1f,
                            Vx = vx,
                            Vy = vy
                        });
                    }
                }

                // 3. Emit frozen gray-fog memory entries for previously spotted Mutants/Giants whose last-seen tile is now in gray fog
                if (_rememberedHazards.Count > 0)
                {
                    var staleHaz = new List<ulong>();
                    foreach (var kv in _rememberedHazards)
                    {
                        if (observedHazardIds.Contains(kv.Key))
                            continue;
                        DXEntity he = game.GetEntityByID(kv.Key);
                        if (he == null || he.Disposed)
                        {
                            staleHaz.Add(kv.Key);
                            continue;
                        }
                        int fx = Math.Max(0, Math.Min(nCells - 1, (int)Math.Round(kv.Value.FrozenPos.X)));
                        int fy = Math.Max(0, Math.Min(nCells - 1, (int)Math.Round(kv.Value.FrozenPos.Y)));
                        int fIdx = fy * nCells + fx;
                        bool frozenTileNowWatched = fullReveal || (visibleArr != null && fIdx >= 0 && fIdx < visibleArr.Length && visibleArr[fIdx] != ShadowUnwatchedArgb);
                        if (frozenTileNowWatched)
                        {
                            // Units can currently see the old spot and the boss isn't there anymore -> clear stale memory!
                            staleHaz.Add(kv.Key);
                            continue;
                        }
                        allVisibleEnemies.Add(new EnemyObsItem
                        {
                            Id = kv.Key,
                            X = kv.Value.FrozenPos.X,
                            Y = kv.Value.FrozenPos.Y,
                            EType = kv.Value.EType,
                            HpRatio = kv.Value.HpRatio,
                            Watched = 0f,
                            Vx = 0f,
                            Vy = 0f
                        });
                    }
                    for (int i = 0; i < staleHaz.Count; i++)
                        _rememberedHazards.Remove(staleHaz[i]);
                }

                if (_prevBuildingHp.Count > 512)
                {
                    var deadBldgs = new List<ulong>(128);
                    foreach (var kv in _prevBuildingHp)
                    {
                        var be = game.GetEntityByID(kv.Key);
                        if (be == null || be.Disposed) deadBldgs.Add(kv.Key);
                    }
                    for (int bi = 0; bi < deadBldgs.Count; bi++)
                    {
                        _prevBuildingHp.Remove(deadBldgs[bi]);
                        _buildingUnderAttack.Remove(deadBldgs[bi]);
                    }
                }

                if (_prevEnemyPos.Count > 2048)
                {
                    var staleIds = new List<ulong>(512);
                    foreach (var kv in _prevEnemyPos)
                        if ((nowGameMs - kv.Value.LastSeenGameMs) > 8000L)
                            staleIds.Add(kv.Key);
                    for (int si = 0; si < staleIds.Count; si++)
                        _prevEnemyPos.Remove(staleIds[si]);
                    if (_prevEnemyPos.Count > 4096)
                        _prevEnemyPos.Clear();
                }
                PointF homeForWave = primaryCc != null ? primaryCc.Position : new PointF(nCells * 0.5f, nCells * 0.5f);
                RefreshHonestUiWaveState(ls, homeForWave, nowGameMs);
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }

            PointF defaultHome = primaryCc != null ? primaryCc.Position : new PointF(nCells * 0.5f, nCells * 0.5f);
            ulong primaryCcId = primaryCc != null ? primaryCc.ID : 0UL;
            float ccHpRatio = primaryCc != null
                ? ComputeBuildingHpRatio("CommandCenter", GameBridge.GetLifeValue(primaryCc), 5000f, useDefLifeRatio)
                : 1.0f;
            float ccUnderAtk = primaryCc != null && _buildingUnderAttack.TryGetValue(primaryCc.ID, out float cua) ? cua : 0f;

            // Evaluate each active squad independently so per-squad mode, noise discipline, and custom sector radius never bleed!
            for (int s = 0; s < _squads.Count; s++)
            {
                AdjutantSquad sq = _squads[s];
                if (sq.Mode == AdjutantSquadMode.Paused || sq.UnitIds.Count == 0)
                    continue;

                EvaluateAndDispatchSquad(
                    sq, policy, game, nCells, nowGameMs, dtSec, noiseMul,
                    defaultHome, primaryCcId, ccHpRatio, ccUnderAtk,
                    ownBuildings, ownTraps, ownWalls, solidObstacles, playerBuildingIds, allVisibleEnemies, doomBuildings,
                    bldgApproachDist, haloUnexpSleepers,
                    fullReveal, exploredArr, visibleArr, activityGrid, layerTerrain, layerObjects);
            }
        }

        private static void EvaluateAndDispatchSquad(
            AdjutantSquad sq,
            TacticalMicroPolicyNet policy,
            DXGame game,
            int nCells,
            long nowGameMs,
            float dtSec,
            float noiseMul,
            PointF ccHome,
            ulong primaryCcId,
            float ccHpRatio,
            float ccUnderAtk,
            List<BldgObsItem> ownBuildings,
            List<BldgObsItem> ownTraps,
            List<PointF> ownWalls,
            List<SolidBldgObstacle> solidObstacles,
            HashSet<ulong> playerBuildingIds,
            List<EnemyObsItem> allVisibleEnemies,
            List<PointF> doomBuildings,
            Dictionary<ulong, float> bldgApproachDist,
            List<HaloSleeperItem> haloUnexpSleepers,
            bool fullReveal,
            int[] exploredArr,
            int[] visibleArr,
            int[,] activityGrid,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects)
        {
            const int UnexploredArgb = -16777216;
            const int ShadowUnwatchedArgb = -1610612736;
            var units = new List<UnitObsItem>(sq.UnitIds.Count);
            int actW = activityGrid != null ? activityGrid.GetLength(0) : 0;
            int actH = activityGrid != null ? activityGrid.GetLength(1) : 0;

            foreach (ulong uid in sq.UnitIds)
            {
                if (_manualSuspendUntilGameMs.TryGetValue(uid, out long suspUntil))
                {
                    if (nowGameMs < suspUntil) continue;
                    _manualSuspendUntilGameMs.Remove(uid);
                }

                DXEntity e = game.GetEntityByID(uid);
                if (e == null || e.Disposed || !e.InScene) continue;
                if (e.SceneObject != null && !e.SceneObject.Visible) continue;
                if (IsUnitEnRouteToTower(game, e)) continue;
                int hp = GameBridge.GetLifeValue(e);
                if (hp <= 0) continue;

                bool isVet = GameBridge.GetHumanIsVeteran(e);
                ClassifyFriendlyUnit(
                    GetCachedTypeName(e.GetType()),
                    isVet,
                    out int utIdx,
                    out int utIdx6,
                    out bool noKiteTank,
                    out float unitSpeed,
                    out float exactRange,
                    out float fallbackMaxHp,
                    out float windupReq,
                    out float cdReq,
                    out float shotActivity);
                float exactMaxHp = ReadEntityMaxHp(e, hp, fallbackMaxHp);
                PointF up = e.Position;
                bool moving = false;
                if (_unitPrevPos.TryGetValue(uid, out PointF prev) && dtSec >= 0.05f)
                {
                    float ddx = up.X - prev.X;
                    float ddy = up.Y - prev.Y;
                    moving = (Hypot(ddx, ddy) / dtSec) > 0.65f;
                }
                _unitPrevPos[uid] = up;

                // Micro v9b/v11: 3x3 max over 4x4 macro-cell LayerActivity grid
                float cellNoise = 0f;
                if (activityGrid != null && actW > 0 && actH > 0)
                {
                    int ax = (int)up.X >> 2;
                    int ay = (int)up.Y >> 2;
                    for (int dyN = -1; dyN <= 1; dyN++)
                    {
                        int gy = ay + dyN;
                        if (gy < 0 || gy >= actH) continue;
                        for (int dxN = -1; dxN <= 1; dxN++)
                        {
                            int gx = ax + dxN;
                            if (gx < 0 || gx >= actW) continue;
                            int v = activityGrid[gx, gy];
                            if (v > cellNoise) cellNoise = v;
                        }
                    }
                }

                _unitTargetPriority.TryGetValue(uid, out byte prio);
                units.Add(new UnitObsItem
                {
                    Entity = e,
                    Id = uid,
                    X = up.X,
                    Y = up.Y,
                    UnitTypeIdx = utIdx,
                    UnitTypeIdx6 = utIdx6,
                    IsVeteran = isVet,
                    NoKiteTank = noKiteTank,
                    HpRatio = Clamp(hp / Math.Max(1f, exactMaxHp), 0f, 1f),
                    Speed = unitSpeed,
                    Range = exactRange,
                    WindupReq = windupReq,
                    CooldownReq = cdReq,
                    Prio = prio,
                    Noise = cellNoise,
                    ShotActivity = shotActivity,
                    IsMoving = moving
                });
            }

            int n = units.Count;
            if (n == 0) return;

            PointF squadCentroid = PointF.Empty;
            for (int i = 0; i < n; i++)
            {
                squadCentroid.X += units[i].X;
                squadCentroid.Y += units[i].Y;
            }
            squadCentroid.X /= n;
            squadCentroid.Y /= n;

            if (sq.SilenceRetreating)
            {
                float maxDistHome = 0f;
                var stillFarIds = new List<ulong>();
                for (int i = 0; i < n; i++)
                {
                    float d = Hypot(units[i].X - ccHome.X, units[i].Y - ccHome.Y);
                    if (d > maxDistHome) maxDistHome = d;
                    if (d > 5.2f && CanIssueUnitCmd(units[i].Id, 1, ccHome.X, ccHome.Y, nowGameMs, 1800L, 3.0f))
                        stillFarIds.Add(units[i].Id);
                }

                if (maxDistHome <= 5.5f || (nowGameMs - sq.SilenceRetreatStartedGameMs) > 14000L)
                {
                    sq.SilenceRetreating = false;
                    sq.LocalAnchor = ccHome;
                    sq.HasLocalAnchor = true;
                    sq.LocalAnchorIsHold = true;
                }
                else
                {
                    if (stillFarIds.Count > 0)
                    {
                        stillFarIds.Sort();
                        DispatchGroupMove(stillFarIds.ToArray(), ccHome);
                        for (int i = 0; i < stillFarIds.Count; i++)
                            RecordIssuedOrder(stillFarIds[i], 1, ccHome.X, ccHome.Y, nowGameMs);
                    }
                    return;
                }
            }

            bool isCustomSector = sq.Mode == AdjutantSquadMode.SemiAuto && sq.HasCustomSector;
            PointF anchorHome = isCustomSector
                ? sq.SectorCenter
                : (sq.Mode == AdjutantSquadMode.LocalAssist && sq.HasLocalAnchor ? sq.LocalAnchor : ccHome);

            // Strictly scope buildings & alerts to THIS squad's defense sector (or <= 20c in LocalAssist)
            // so opposite-flank skirmishes across the map NEVER yank this squad off its post!
            var scopeBldgs = new List<BldgObsItem>(ownBuildings.Count);
            if (isCustomSector)
            {
                float r2 = (sq.SectorRadius + 2.5f) * (sq.SectorRadius + 2.5f);
                for (int i = 0; i < ownBuildings.Count; i++)
                {
                    BldgObsItem b = ownBuildings[i];
                    float dx = b.X - sq.SectorCenter.X;
                    float dy = b.Y - sq.SectorCenter.Y;
                    if (dx * dx + dy * dy <= r2)
                        scopeBldgs.Add(b);
                }
            }
            else if (sq.Mode == AdjutantSquadMode.LocalAssist)
            {
                for (int i = 0; i < ownBuildings.Count; i++)
                {
                    BldgObsItem b = ownBuildings[i];
                    float dx = b.X - squadCentroid.X;
                    float dy = b.Y - squadCentroid.Y;
                    if (dx * dx + dy * dy <= 400f) // <= 20 cells
                        scopeBldgs.Add(b);
                }
            }
            else
            {
                scopeBldgs.AddRange(ownBuildings);
            }

            bool ccInScope = !isCustomSector && sq.Mode == AdjutantSquadMode.SemiAuto
                || Hypot(ccHome.X - anchorHome.X, ccHome.Y - anchorHome.Y) <= (isCustomSector ? sq.SectorRadius + 3f : 20f);
            float scopedCcUAtk = ccInScope ? ccUnderAtk : 0f;

            var enemies = new List<EnemyObsItem>(allVisibleEnemies.Count);
            for (int i = 0; i < allVisibleEnemies.Count; i++)
            {
                EnemyObsItem e = allVisibleEnemies[i];
                if (isCustomSector)
                {
                    float allowR = sq.SectorRadius + 9.0f;
                    float dx = e.X - sq.SectorCenter.X;
                    float dy = e.Y - sq.SectorCenter.Y;
                    float dxU = e.X - squadCentroid.X;
                    float dyU = e.Y - squadCentroid.Y;
                    if ((dx * dx + dy * dy) > allowR * allowR && (dxU * dxU + dyU * dyU) > 256f)
                        continue;
                }
                else if (sq.Mode == AdjutantSquadMode.LocalAssist)
                {
                    float dxU = e.X - squadCentroid.X;
                    float dyU = e.Y - squadCentroid.Y;
                    if (dxU * dxU + dyU * dyU > 676f) // <= 26 cells
                        continue;
                }
                enemies.Add(e);
            }

            // Scope traps to this squad's sector (individual objective tokens in Micro v9b; no crate chasing!)
            var scopeTraps = new List<BldgObsItem>(ownTraps != null ? ownTraps.Count : 0);
            if (ownTraps != null && ownTraps.Count > 0)
            {
                float tr2 = isCustomSector ? (sq.SectorRadius * sq.SectorRadius) : 625f;
                PointF trRef = isCustomSector ? sq.SectorCenter : squadCentroid;
                for (int i = 0; i < ownTraps.Count; i++)
                {
                    BldgObsItem tr = ownTraps[i];
                    if (isCustomSector || sq.Mode == AdjutantSquadMode.LocalAssist)
                    {
                        float dx = tr.X - trRef.X;
                        float dy = tr.Y - trRef.Y;
                        if (dx * dx + dy * dy > tr2) continue;
                    }
                    scopeTraps.Add(tr);
                }
            }

            PointF bOrigin = isCustomSector ? sq.SectorCenter : ccHome;

            // 1. Compute true enemy proximity, aggro (`e_awake`), and active building threats BEFORE top-16 selection
            // so static sleeping zombie walls at 8..15c NEVER hijack `alert_pos` or `b_tok[:, :, 6]`!
            int mE = enemies.Count;
            bool[] activeBldgEnemyMask = new bool[mE];
            int mobileAwakeCount = 0;
            int mobileSleepCount = 0;
            bool urgentUaInScope = scopedCcUAtk > 0.2f;
            for (int bi = 0; bi < scopeBldgs.Count; bi++)
            {
                if (scopeBldgs[bi].UnderAtk > 0.2f && UrgentHitBuildingTypes.Contains(scopeBldgs[bi].TypeName))
                {
                    urgentUaInScope = true;
                    break;
                }
            }

            for (int ei = 0; ei < mE; ei++)
            {
                EnemyObsItem eo = enemies[ei];
                bool isNest = eo.EType == 7;

                float minBD = Hypot(eo.X - bOrigin.X, eo.Y - bOrigin.Y);
                PointF nearBPos = bOrigin;
                for (int sb = 0; sb < scopeBldgs.Count; sb++)
                {
                    float d = Hypot(eo.X - scopeBldgs[sb].X, eo.Y - scopeBldgs[sb].Y);
                    if (d < minBD)
                    {
                        minBD = d;
                        nearBPos = new PointF(scopeBldgs[sb].X, scopeBldgs[sb].Y);
                    }
                }

                float minUD = 999f;
                PointF nearUPos = squadCentroid;
                for (int ui = 0; ui < n; ui++)
                {
                    float d = Hypot(eo.X - units[ui].X, eo.Y - units[ui].Y);
                    if (d < minUD)
                    {
                        minUD = d;
                        nearUPos = new PointF(units[ui].X, units[ui].Y);
                    }
                }

                eo.MinBldgDist = minBD;
                if (isNest)
                {
                    // Immobile DoomVillage is awake ONLY if actively damaged, never treated as a moving intruder!
                    eo.Awake = eo.HpRatio < 0.99f;
                }
                else
                {
                    bool isWat = eo.Watched > 0.5f;
                    bool hasTgtVis = isWat && eo.TargetEntityId != 0UL;
                    float spd = Hypot(eo.Vx, eo.Vy);
                    float bAppSpd = minBD < 900f
                        ? (eo.Vx * (nearBPos.X - eo.X) + eo.Vy * (nearBPos.Y - eo.Y)) / Math.Max(0.5f, minBD)
                        : 0f;
                    float uAppSpd = minUD < 900f
                        ? (eo.Vx * (nearUPos.X - eo.X) + eo.Vy * (nearUPos.Y - eo.Y)) / Math.Max(0.5f, minUD)
                        : 0f;

                    // Exact 1:1 honest TAB aggro detection matching live_neural_micro.py (_build_tensors_v7)
                    eo.Awake = hasTgtVis
                            || (isWat && spd >= 0.85f)
                            || (isWat && minBD <= 13.5f && bAppSpd >= 0.18f)
                            || (isWat && minUD <= 7.5f && uAppSpd >= 0.22f)
                            || eo.HpRatio < 0.99f
                            || (isWat && minUD <= 5.0f)
                            || (isWat && minBD <= 5.0f)
                            || (sq.WeaponsFree && isWat);

                    if (eo.Awake)
                        mobileAwakeCount++;
                    else
                        mobileSleepCount++;

                    activeBldgEnemyMask[ei] = eo.Awake || (isWat && minBD <= 4.8f);
                }
                enemies[ei] = eo;
            }

            // 2. Pure objective K_BLDG = 16 selection (+45 octant anti-blindness boost; vision towers excluded from civil boost)
            PointF[] bPos = new PointF[TacticalMicroPolicyNet.KBldg];
            float[] bHpR = new float[TacticalMicroPolicyNet.KBldg];
            float[] bUAtk = new float[TacticalMicroPolicyNet.KBldg];
            float[] bKindCode = new float[TacticalMicroPolicyNet.KBldg];
            bool[] bMask = new bool[TacticalMicroPolicyNet.KBldg];
            float[] bMinED = new float[TacticalMicroPolicyNet.KBldg];
            SelectTopBuildingsV7(
                bOrigin, ccHpRatio, scopedCcUAtk,
                scopeBldgs, scopeTraps, enemies, activeBldgEnemyMask,
                bPos, bHpR, bUAtk, bKindCode, bMask, bMinED,
                bldgApproachDist,
                (ccInScope && !isCustomSector) ? primaryCcId : 0UL);

            // Hoist per-squad terrain/fog predicates once (shared with 2D detour BFS & 16-ray passability)
            Func<int, int, bool> isTerrainPassable = (px, py) => IsCellPassableLive(layerTerrain, layerObjects, nCells, px, py);
            Func<int, int, bool> isExploredCell = (px, py) => IsCellExploredFast(fullReveal, exploredArr, nCells, px, py, UnexploredArgb);
            Func<int, int, bool> isWatchedCell = (px, py) => IsCellWatchedFast(fullReveal, visibleArr, nCells, px, py, ShadowUnwatchedArgb);

            // 3. Per-unit deconflicted obstacle-aware alert (8.5c steeper pre-contact threat ramp + 2D mountain detour BFS)
            float globalMinEB = 999f;
            float[] bThreat = new float[TacticalMicroPolicyNet.KBldg];
            for (int b = 0; b < TacticalMicroPolicyNet.KBldg; b++)
            {
                if (!bMask[b] || bKindCode[b] < -0.25f)
                {
                    bThreat[b] = -1.0f;
                    continue;
                }
                if (bMinED[b] < globalMinEB) globalMinEB = bMinED[b];
                float nearRamp = Clamp((8.5f - bMinED[b]) / 8.5f, 0f, 1f);
                bThreat[b] = Clamp((16f - bMinED[b]) / 16f, 0f, 1f) + 0.85f * nearRamp * nearRamp + bUAtk[b] * 1.5f;
            }

            float[] ubDistFlat = new float[n * TacticalMicroPolicyNet.KBldg];
            float[] ubDistEffFlat = new float[n * TacticalMicroPolicyNet.KBldg];
            for (int ui = 0; ui < n; ui++)
            {
                int rowOff = ui * TacticalMicroPolicyNet.KBldg;
                for (int b = 0; b < TacticalMicroPolicyNet.KBldg; b++)
                {
                    float d = bMask[b] ? Hypot(bPos[b].X - units[ui].X, bPos[b].Y - units[ui].Y) : 999f;
                    ubDistFlat[rowOff + b] = d;
                    ubDistEffFlat[rowOff + b] = d;
                }
            }

            // Compute real around-mountain shortest path distance & heading for threatened buildings when terrain blocks straight line
            PointF[] unitPts = new PointF[n];
            for (int ui = 0; ui < n; ui++) unitPts[ui] = new PointF(units[ui].X, units[ui].Y);
            Dictionary<int, (float[] PathDist, PointF[] Dir, bool[] IsBlocked)> detourCache = null;
            if (layerTerrain != null || layerObjects != null)
            {
                for (int b = 0; b < TacticalMicroPolicyNet.KBldg; b++)
                {
                    if (!bMask[b] || bKindCode[b] < -0.25f || bThreat[b] <= 0.05f)
                        continue;
                    bool anyBlk = ComputeBldgPathDetour(
                        bPos[b], unitPts, nCells, isTerrainPassable, nowGameMs, _bldgPathFieldCache,
                        out float[] pDist, out PointF[] pDir, out bool[] pBlk);
                    for (int ui = 0; ui < n; ui++)
                        ubDistEffFlat[ui * TacticalMicroPolicyNet.KBldg + b] = pDist[ui];
                    if (anyBlk)
                    {
                        if (detourCache == null)
                            detourCache = new Dictionary<int, (float[], PointF[], bool[])>(4);
                        detourCache[b] = (pDist, pDir, pBlk);
                    }
                }
            }

            float[] alliesGuardingB = new float[TacticalMicroPolicyNet.KBldg];
            for (int b = 0; b < TacticalMicroPolicyNet.KBldg; b++)
            {
                if (!bMask[b]) continue;
                int cnt = 0;
                for (int ui = 0; ui < n; ui++)
                {
                    bool physNear = ubDistFlat[ui * TacticalMicroPolicyNet.KBldg + b] <= 7.5f;
                    bool intentNear = false;
                    if (!physNear
                        && _unitV9CmdKind.TryGetValue(units[ui].Id, out byte ck) && ck > 0
                        && _unitV9CmdTarget.TryGetValue(units[ui].Id, out PointF ct))
                    {
                        intentNear = Hypot(bPos[b].X - ct.X, bPos[b].Y - ct.Y) <= 6.5f;
                    }
                    if (physNear || intentNear)
                        cnt++;
                }
                alliesGuardingB[b] = cnt;
            }

            int[] topBIdxU = new int[n];
            PointF[] alertPosU = new PointF[n];
            float[] alertUrgU = new float[n];
            int[] alliesNearAlertU = new int[n];
            for (int ui = 0; ui < n; ui++)
            {
                int bestB = 0;
                float bestEff = float.NegativeInfinity;
                for (int b = 0; b < TacticalMicroPolicyNet.KBldg; b++)
                {
                    float bt = bThreat[b];
                    float eff;
                    if (bt > 0f)
                    {
                        float dSelfB = ubDistEffFlat[ui * TacticalMicroPolicyNet.KBldg + b];
                        int otherCov = 0;
                        for (int uj = 0; uj < n; uj++)
                        {
                            if (uj == ui) continue;
                            float dOtherB = ubDistEffFlat[uj * TacticalMicroPolicyNet.KBldg + b];
                            if (dOtherB < dSelfB - 0.75f || dOtherB <= 6.5f)
                                otherCov++;
                        }
                        eff = bt / (1.0f + 1.15f * otherCov) - 0.008f * dSelfB;
                    }
                    else
                    {
                        eff = bt;
                    }
                    if (eff > bestEff)
                    {
                        bestEff = eff;
                        bestB = b;
                    }
                }

                topBIdxU[ui] = bestB;
                alertPosU[ui] = bPos[bestB];
                alertUrgU[ui] = Clamp(bThreat[bestB], 0f, 2f) * 0.5f;
                int nearCnt = 0;
                for (int uj = 0; uj < n; uj++)
                {
                    if (Hypot(units[uj].X - alertPosU[ui].X, units[uj].Y - alertPosU[ui].Y) <= 8.5f)
                        nearCnt++;
                }
                alliesNearAlertU[ui] = nearCnt;
            }

            int sfDim = policy.SelfFeatureDim;
            bool useVanilla55 = policy.SupportsVanilla55;
            EnsureBufferCapacity(n, sfDim);

            // Goal conditioning based on squad mode
            int goalType;
            PointF goalPos;
            float macroUrgency;
            if (sq.Mode == AdjutantSquadMode.LocalAssist)
            {
                PointF rawAnchor = sq.HasLocalAnchor ? sq.LocalAnchor : squadCentroid;
                goalType = sq.LocalAnchorIsHold ? TacticalMicroPolicyNet.GoalGarrisonChoke : TacticalMicroPolicyNet.GoalClearPush;
                float dxG = rawAnchor.X - squadCentroid.X;
                float dyG = rawAnchor.Y - squadCentroid.Y;
                float dG = (float)Math.Sqrt(dxG * dxG + dyG * dyG);
                goalPos = dG > 14f
                    ? new PointF(squadCentroid.X + dxG / dG * 13f, squadCentroid.Y + dyG / dG * 13f)
                    : rawAnchor;
                macroUrgency = 0.65f;
            }
            else
            {
                goalType = TacticalMicroPolicyNet.GoalPatrolDefend;
                goalPos = bPos[0];
                macroUrgency = 0.50f;
            }

            bool useWaveCues = sq.Mode == AdjutantSquadMode.SemiAuto && !isCustomSector;
            float isWaveFlag = (sq.WeaponsFree || (useWaveCues && _cachedWaveSkullActive)) ? 1.0f : 0.0f;

            // Global threat order of enemies (mobile awake gets -4.0 boost, immobile nests +25.0)
            int[] thrOrder = new int[mE];
            for (int ei = 0; ei < mE; ei++) thrOrder[ei] = ei;
            Array.Sort(thrOrder, (a, b) =>
            {
                float ta = enemies[a].EType != 7
                    ? enemies[a].MinBldgDist - (enemies[a].Awake ? 4f : 0f)
                    : enemies[a].MinBldgDist + 25f;
                float tb = enemies[b].EType != 7
                    ? enemies[b].MinBldgDist - (enemies[b].Awake ? 4f : 0f)
                    : enemies[b].MinBldgDist + 25f;
                return ta.CompareTo(tb);
            });

            Array.Clear(_sfBuf, 0, n * sfDim);
            Array.Clear(_etBuf, 0, n * TacticalMicroPolicyNet.KEnemy * TacticalMicroPolicyNet.EnemyFeatDim);
            Array.Clear(_emBuf, 0, n * TacticalMicroPolicyNet.KEnemy);
            Array.Clear(_topEnemyIdBuf, 0, n * TacticalMicroPolicyNet.KEnemy);
            Array.Clear(_atBuf, 0, n * TacticalMicroPolicyNet.KAlly * TacticalMicroPolicyNet.AllyFeatDim);
            Array.Clear(_amBuf, 0, n * TacticalMicroPolicyNet.KAlly);
            Array.Clear(_btBuf, 0, n * TacticalMicroPolicyNet.KBldg * TacticalMicroPolicyNet.BldgFeatDim);
            Array.Clear(_bmBuf, 0, n * TacticalMicroPolicyNet.KBldg);

            int[] nearIdxScratch = new int[mE];
            int[] allyIdxScratch = new int[n];
            var selHazScratch = new List<int>(2);
            var selThrScratch = new List<int>(8);

            float effFireDt = Clamp(dtSec, 0.05f, 1.5f);
            for (int i = 0; i < n; i++)
            {
                UnitObsItem u = units[i];
                bool enemyInRange = false;
                for (int ei = 0; ei < mE; ei++)
                {
                    if (enemies[ei].EType == 7 && !enemies[ei].Awake && !sq.WeaponsFree) continue;
                    float dxE = enemies[ei].X - u.X;
                    float dyE = enemies[ei].Y - u.Y;
                    if (dxE * dxE + dyE * dyE <= u.Range * u.Range)
                    {
                        enemyInRange = true;
                        break;
                    }
                }

                _unitFireCycle.TryGetValue(u.Id, out var prevCycle);
                _unitV9InCombat.TryGetValue(u.Id, out float prevCombat);
                float curCd = Math.Max(0f, prevCycle.CooldownSec - effFireDt);
                float curWu = prevCycle.WindupSec;
                if (u.IsMoving)
                {
                    curWu = 0f;
                    _unitV9InCombat[u.Id] = prevCombat * 0.7f;
                }
                else if (enemyInRange)
                {
                    _unitV9InCombat[u.Id] = 1.0f;
                    if (curCd <= 0f)
                    {
                        curWu += effFireDt;
                        if (curWu >= u.WindupReq)
                        {
                            curWu = 0f;
                            curCd = u.CooldownReq;
                        }
                    }
                }
                else
                {
                    curWu *= 0.5f;
                    _unitV9InCombat[u.Id] = prevCombat * 0.7f;
                }
                _unitFireCycle[u.Id] = (curWu, curCd);

                int sfOff = i * sfDim;
                if (useVanilla55)
                {
                    if (u.UnitTypeIdx6 < 4) _sfBuf[sfOff + u.UnitTypeIdx6] = 1.0f;
                    else if (u.UnitTypeIdx6 == 4) _sfBuf[sfOff + 52] = 1.0f;
                    else if (u.UnitTypeIdx6 == 5) _sfBuf[sfOff + 53] = 1.0f;
                    _sfBuf[sfOff + 54] = u.IsVeteran ? 1.0f : 0.0f;
                }
                else
                {
                    _sfBuf[sfOff + u.UnitTypeIdx] = 1.0f;
                }
                _sfBuf[sfOff + 4] = u.HpRatio;
                _sfBuf[sfOff + 5] = Clamp(curWu / Math.Max(0.05f, u.WindupReq), 0f, 1f);
                _sfBuf[sfOff + 6] = Clamp(curCd / Math.Max(0.05f, u.CooldownReq), 0f, 1f);
                _sfBuf[sfOff + 7] = u.Prio;
                _sfBuf[sfOff + 8] = 1.0f;

                float rcx = bPos[0].X - u.X;
                float rcy = bPos[0].Y - u.Y;
                _sfBuf[sfOff + 9] = Clamp(Hypot(rcx, rcy) / 28f, 0f, 1.5f);
                _sfBuf[sfOff + 10] = Clamp(rcx / 28f, -1.5f, 1.5f);
                _sfBuf[sfOff + 11] = Clamp(rcy / 28f, -1.5f, 1.5f);
                _sfBuf[sfOff + 12] = Clamp(u.Noise / 30f, 0f, 2.0f);

                // Micro v9b/v11 16-ray terrain + solid-building passability [1.5, 3.5, 6.0, 9.0]
                // * 3-tier fog-honest lookahead [4.5, 8.5, 13.5] (watched=1.00, gray=0.45, black=0.30)
                Compute16RayPassability(
                    new PointF(u.X, u.Y),
                    nCells,
                    isTerrainPassable,
                    isExploredCell,
                    isWatchedCell,
                    solidObstacles,
                    _sfBuf,
                    sfOff + 13);

                _sfBuf[sfOff + 29 + goalType] = 1.0f;
                float rgx = goalPos.X - u.X;
                float rgy = goalPos.Y - u.Y;
                _sfBuf[sfOff + 33] = Clamp(rgx / 28f, -1.5f, 1.5f);
                _sfBuf[sfOff + 34] = Clamp(rgy / 28f, -1.5f, 1.5f);
                _sfBuf[sfOff + 35] = Clamp(Hypot(rgx, rgy) / 28f, 0f, 1.5f);
                _sfBuf[sfOff + 36] = macroUrgency;

                float rax = alertPosU[i].X - u.X;
                float ray = alertPosU[i].Y - u.Y;
                if (detourCache != null && detourCache.TryGetValue(topBIdxU[i], out var det) && det.IsBlocked[i])
                {
                    rax = det.Dir[i].X * det.PathDist[i];
                    ray = det.Dir[i].Y * det.PathDist[i];
                }
                _sfBuf[sfOff + 37] = Clamp(rax / 28f, -1.5f, 1.5f);
                _sfBuf[sfOff + 38] = Clamp(ray / 28f, -1.5f, 1.5f);
                _sfBuf[sfOff + 39] = alertUrgU[i];
                _sfBuf[sfOff + 40] = Clamp(alliesNearAlertU[i] / 6f, 0f, 2.0f);
                _sfBuf[sfOff + 41] = 1.0f;
                _sfBuf[sfOff + 42] = Clamp(mobileAwakeCount / 30f, 0f, 1.5f);
                _sfBuf[sfOff + 43] = isWaveFlag;
                _sfBuf[sfOff + 44] = noiseMul * 0.5f;
                _sfBuf[sfOff + 45] = Clamp(globalMinEB / 20f, 0f, 1.5f);
                _sfBuf[sfOff + 46] = useWaveCues ? _cachedWaveDirX : 0f;
                _sfBuf[sfOff + 47] = useWaveCues ? _cachedWaveDirY : 0f;
                _sfBuf[sfOff + 48] = useWaveCues ? _cachedWaveHasDir : 0f;
                _sfBuf[sfOff + 49] = useWaveCues ? _cachedWaveCountdown : 1.0f;
                _sfBuf[sfOff + 50] = Clamp(mobileSleepCount / 35f, 0f, 1.5f);
                _sfBuf[sfOff + 51] = ComputeNextShotWakeRisk(u.X, u.Y, u.Noise, u.ShotActivity, noiseMul, enemies, haloUnexpSleepers);

                // Top-16 enemies: slots 0..7 nearest self; in SemiAuto slots 8..13 base-threatening + 14..15 reserved hazards (EType >= 5)
                if (mE > 0)
                {
                    for (int ei = 0; ei < mE; ei++) nearIdxScratch[ei] = ei;
                    Array.Sort(nearIdxScratch, (a, b) =>
                    {
                        float da = (enemies[a].X - u.X) * (enemies[a].X - u.X) + (enemies[a].Y - u.Y) * (enemies[a].Y - u.Y);
                        float db = (enemies[b].X - u.X) * (enemies[b].X - u.X) + (enemies[b].Y - u.Y) * (enemies[b].Y - u.Y);
                        return da.CompareTo(db);
                    });

                    int nearCount = Math.Min(8, mE);
                    for (int sl = 0; sl < nearCount; sl++)
                        FillEnemyToken(i, sl, nearIdxScratch[sl], u, enemies, units, playerBuildingIds);

                    if (sq.Mode == AdjutantSquadMode.SemiAuto)
                    {
                        selHazScratch.Clear();
                        selThrScratch.Clear();

                        for (int ni = nearCount; ni < mE && selHazScratch.Count < 2; ni++)
                        {
                            int candEi = nearIdxScratch[ni];
                            if (enemies[candEi].EType >= 5)
                                selHazScratch.Add(candEi);
                        }

                        int thrNeed = 8 - selHazScratch.Count;
                        for (int ti = 0; ti < mE && selThrScratch.Count < thrNeed; ti++)
                        {
                            int candEi = thrOrder[ti];
                            bool dup = false;
                            for (int sl = 0; sl < nearCount; sl++)
                                if (nearIdxScratch[sl] == candEi) { dup = true; break; }
                            if (!dup)
                            {
                                for (int hz = 0; hz < selHazScratch.Count; hz++)
                                    if (selHazScratch[hz] == candEi) { dup = true; break; }
                            }
                            if (!dup) selThrScratch.Add(candEi);
                        }

                        int thrFirst = Math.Min(6, selThrScratch.Count);
                        for (int k = 0; k < thrFirst; k++)
                            FillEnemyToken(i, 8 + k, selThrScratch[k], u, enemies, units, playerBuildingIds);

                        int tailSlot = 14;
                        for (int hz = 0; hz < selHazScratch.Count && tailSlot < 16; hz++)
                            FillEnemyToken(i, tailSlot++, selHazScratch[hz], u, enemies, units, playerBuildingIds);
                        for (int k = thrFirst; k < selThrScratch.Count && tailSlot < 16; k++)
                            FillEnemyToken(i, tailSlot++, selThrScratch[k], u, enemies, units, playerBuildingIds);
                    }
                    else
                    {
                        int tailSlot = 14;
                        for (int ni = nearCount; ni < mE && tailSlot < 16; ni++)
                        {
                            int candEi = nearIdxScratch[ni];
                            if (enemies[candEi].EType >= 5)
                                FillEnemyToken(i, tailSlot++, candEi, u, enemies, units, playerBuildingIds);
                        }
                    }
                }

                // Top-8 nearest allies with Micro v9b parallel intent channels (ch8..11)
                if (n > 1)
                {
                    int cntA = 0;
                    for (int ai = 0; ai < n; ai++)
                        if (ai != i) allyIdxScratch[cntA++] = ai;

                    Array.Sort(allyIdxScratch, 0, cntA, Comparer<int>.Create((a, b) =>
                    {
                        float da = (units[a].X - u.X) * (units[a].X - u.X) + (units[a].Y - u.Y) * (units[a].Y - u.Y);
                        float db = (units[b].X - u.X) * (units[b].X - u.X) + (units[b].Y - u.Y) * (units[b].Y - u.Y);
                        return da.CompareTo(db);
                    }));

                    int kA = Math.Min(TacticalMicroPolicyNet.KAlly, cntA);
                    for (int sl = 0; sl < kA; sl++)
                    {
                        UnitObsItem al = units[allyIdxScratch[sl]];
                        _amBuf[i * TacticalMicroPolicyNet.KAlly + sl] = true;
                        int aOff = (i * TacticalMicroPolicyNet.KAlly + sl) * TacticalMicroPolicyNet.AllyFeatDim;
                        float rdx = al.X - u.X;
                        float rdy = al.Y - u.Y;
                        PointF alTgt = _unitV9CmdTarget.TryGetValue(al.Id, out PointF tp) ? tp : new PointF(al.X, al.Y);
                        _unitV9CmdKind.TryGetValue(al.Id, out byte alKind);
                        _unitV9InCombat.TryGetValue(al.Id, out float alInCombat);

                        _atBuf[aOff + 0] = Clamp(rdx / 24f, -1.5f, 1.5f);
                        _atBuf[aOff + 1] = Clamp(rdy / 24f, -1.5f, 1.5f);
                        _atBuf[aOff + 2] = Clamp(Hypot(rdx, rdy) / 24f, 0f, 1.5f);
                        _atBuf[aOff + 3] = useVanilla55 ? (al.UnitTypeIdx6 / 5f) : (al.UnitTypeIdx / 3f);
                        _atBuf[aOff + 4] = al.HpRatio;
                        _atBuf[aOff + 5] = al.Prio;
                        _atBuf[aOff + 6] = 1.0f;
                        _atBuf[aOff + 7] = Clamp(al.Noise / 15f, 0f, 1.5f);
                        _atBuf[aOff + 8] = Clamp((alTgt.X - al.X) / 24f, -1.5f, 1.5f);
                        _atBuf[aOff + 9] = Clamp((alTgt.Y - al.Y) / 24f, -1.5f, 1.5f);
                        _atBuf[aOff + 10] = alKind / 3.0f;
                        _atBuf[aOff + 11] = alInCombat;
                    }
                }

                // Pure objective K_BLDG = 16 building tokens [16, 8]
                for (int b = 0; b < TacticalMicroPolicyNet.KBldg; b++)
                {
                    if (!bMask[b]) continue;
                    _bmBuf[i * TacticalMicroPolicyNet.KBldg + b] = true;
                    int bOff = (i * TacticalMicroPolicyNet.KBldg + b) * TacticalMicroPolicyNet.BldgFeatDim;
                    float rbx = bPos[b].X - u.X;
                    float rby = bPos[b].Y - u.Y;
                    _btBuf[bOff + 0] = Clamp(rbx / 24f, -1.5f, 1.5f);
                    _btBuf[bOff + 1] = Clamp(rby / 24f, -1.5f, 1.5f);
                    _btBuf[bOff + 2] = Clamp(ubDistFlat[i * TacticalMicroPolicyNet.KBldg + b] / 24f, 0f, 1.5f);
                    _btBuf[bOff + 3] = bHpR[b];
                    _btBuf[bOff + 4] = bUAtk[b];
                    _btBuf[bOff + 5] = bKindCode[b];
                    _btBuf[bOff + 6] = Clamp(bMinED[b] / 20f, 0f, 1.5f);
                    _btBuf[bOff + 7] = Clamp(alliesGuardingB[b] / 3f, 0f, 1.5f);
                }
            }

            // 4. Single-pass parallel Micro v9b inference + Hierarchical-6 MAP + lazy precision coordinate decode
            int[] chosenCmds = new int[n];
            float[] cmdDx = new float[n];
            float[] cmdDy = new float[n];
            for (int i = 0; i < n; i++)
            {
                int sfOff = i * sfDim;
                int etOff = i * TacticalMicroPolicyNet.KEnemy * TacticalMicroPolicyNet.EnemyFeatDim;
                int emOff = i * TacticalMicroPolicyNet.KEnemy;
                int atOff = i * TacticalMicroPolicyNet.KAlly * TacticalMicroPolicyNet.AllyFeatDim;
                int amOff = i * TacticalMicroPolicyNet.KAlly;
                int btOff = i * TacticalMicroPolicyNet.KBldg * TacticalMicroPolicyNet.BldgFeatDim;
                int bmOff = i * TacticalMicroPolicyNet.KBldg;
                int lgOff = i * TacticalMicroPolicyNet.NumCommands;

                policy.EncodeUnit(
                    _sfBuf, sfOff,
                    _etBuf, etOff, _emBuf, emOff,
                    _atBuf, atOff, _amBuf, amOff,
                    _btBuf, btOff, _bmBuf, bmOff,
                    _logitsBuf, lgOff, _nnWorkspace);

                ApplyActionProjectionMasks(sq, i, units[i], ownWalls, enemies, _logitsBuf, lgOff);
                int cmd = TacticalMicroPolicyNet.DecodeHierarchical6MapCommand(_logitsBuf, lgOff);
                chosenCmds[i] = cmd;

                if (cmd == TacticalMicroPolicyNet.CmdMoveTo)
                {
                    policy.DecodePrecisionCoordinate(
                        0,
                        _sfBuf, sfOff,
                        _etBuf, etOff, _emBuf, emOff,
                        _atBuf, atOff, _amBuf, amOff,
                        _btBuf, btOff, _bmBuf, bmOff,
                        _nnWorkspace, out cmdDx[i], out cmdDy[i]);
                }
                else if (cmd == TacticalMicroPolicyNet.CmdAttackMove)
                {
                    policy.DecodePrecisionCoordinate(
                        1,
                        _sfBuf, sfOff,
                        _etBuf, etOff, _emBuf, emOff,
                        _atBuf, atOff, _amBuf, amOff,
                        _btBuf, btOff, _bmBuf, bmOff,
                        _nnWorkspace, out cmdDx[i], out cmdDy[i]);
                }
            }

            // 5. Micro v9b Exact 1:1 Native TAB Atomic Dispatch with 0.5-cell coordinate batching
            //    0=Stop, 1=MoveTo(x,y), 2=AttackMove(x,y), 3=SetStrongest, 4=SetNearest, 5..20=FocusEnemy
            var prioStrongIds = new List<ulong>();
            var prioNearIds = new List<ulong>();
            var stopIds = new List<ulong>();
            var movBatches = new Dictionary<int, (PointF Target, List<ulong> Ids)>();
            var atkBatches = new Dictionary<int, (PointF Target, List<ulong> Ids)>();
            var focusBatches = new Dictionary<ulong, (PointF Target, List<ulong> Ids)>();

            for (int i = 0; i < n; i++)
            {
                UnitObsItem u = units[i];
                int cmd = chosenCmds[i];
                int sfOff = i * sfDim;

                // Respect player A-move forward march grace unless immediate danger
                if (_manualPushGraceUntilGameMs.TryGetValue(u.Id, out long graceUntil) && nowGameMs < graceUntil && !urgentUaInScope)
                {
                    float minED = 999f;
                    for (int ei = 0; ei < mE; ei++)
                    {
                        if (enemies[ei].EType == 7) continue;
                        float d = Hypot(enemies[ei].X - u.X, enemies[ei].Y - u.Y);
                        if (d < minED) minED = d;
                    }
                    if (minED > 8.5f) continue;
                }

                // Stuck-unit lateral unstick: if an active move/attack-move order (>2.8c away) moved <0.40c over >=2.75s
                // with no enemy inside firing range, apply a one-time lateral detour toward the clearer 16-ray direction!
                if (TryComputeLateralUnstickStep(u, enemies, _sfBuf, sfOff, nowGameMs, out PointF unstickRaw, out byte unstickKind))
                {
                    _unitFocusTargetId.Remove(u.Id);
                    PointF safeDetour = ClampTargetWithGuardrails(sq, u, unstickRaw, nCells, exploredArr, doomBuildings, solidObstacles);
                    _unitV9CmdKind[u.Id] = unstickKind;
                    _unitV9CmdTarget[u.Id] = safeDetour;
                    AddToSpatialBatch(unstickKind == 1 ? movBatches : atkBatches, safeDetour, u.Id);
                    continue;
                }

                if (cmd == TacticalMicroPolicyNet.CmdSetStrongest)
                {
                    // Stage A fix: SetTargetPriority* has ResetMemModesAfterSelectingTarget=false in vanilla TAB,
                    // so toggling priority never interrupts firing or walking (do NOT emit Stop or clobber active intent!).
                    bool cdOk = !_unitPrioLastSwitchGameMs.TryGetValue(u.Id, out long lastSw)
                             || (nowGameMs - lastSw) < 0L
                             || (nowGameMs - lastSw) >= TargetPriorityCooldownGameMs;
                    if (cdOk && _cmdIdTargetStrongest != 0 && (!_unitTargetPriority.TryGetValue(u.Id, out byte curP) || curP != 1))
                    {
                        prioStrongIds.Add(u.Id);
                        _unitTargetPriority[u.Id] = 1;
                        _unitPrioLastSwitchGameMs[u.Id] = nowGameMs;
                    }
                    continue;
                }

                if (cmd == TacticalMicroPolicyNet.CmdSetNearest)
                {
                    bool cdOk = !_unitPrioLastSwitchGameMs.TryGetValue(u.Id, out long lastSw)
                             || (nowGameMs - lastSw) < 0L
                             || (nowGameMs - lastSw) >= TargetPriorityCooldownGameMs;
                    if (cdOk && _cmdIdTargetNearest != 0 && _unitTargetPriority.TryGetValue(u.Id, out byte curP) && curP != 0)
                    {
                        prioNearIds.Add(u.Id);
                        _unitTargetPriority[u.Id] = 0;
                        _unitPrioLastSwitchGameMs[u.Id] = nowGameMs;
                    }
                    continue;
                }

                if (cmd == TacticalMicroPolicyNet.CmdMoveTo)
                {
                    PointF rawPt = new PointF(u.X + cmdDx[i], u.Y + cmdDy[i]);
                    PointF safePt = ClampTargetWithGuardrails(sq, u, rawPt, nCells, exploredArr, doomBuildings, solidObstacles);
                    _unitV9CmdKind[u.Id] = 1;
                    _unitV9CmdTarget[u.Id] = safePt;
                    _unitFocusTargetId.Remove(u.Id);
                    if (Hypot(safePt.X - u.X, safePt.Y - u.Y) > 0.35f
                        && CanIssueUnitCmd(u.Id, 1, safePt.X, safePt.Y, nowGameMs, 350L, 0.9f))
                    {
                        AddToSpatialBatch(movBatches, safePt, u.Id);
                    }
                    continue;
                }

                if (cmd == TacticalMicroPolicyNet.CmdAttackMove)
                {
                    PointF rawPt = new PointF(u.X + cmdDx[i], u.Y + cmdDy[i]);
                    PointF safePt = ClampTargetWithGuardrails(sq, u, rawPt, nCells, exploredArr, doomBuildings, solidObstacles);
                    _unitV9CmdKind[u.Id] = 2;
                    _unitV9CmdTarget[u.Id] = safePt;
                    _unitFocusTargetId.Remove(u.Id);

                    // Pure engine-fidelity windup-safe dedup (matches live_neural_micro.py:_step_v7 1:1)
                    bool inFireRng = false;
                    float fireRngSq = (u.Range + 0.5f) * (u.Range + 0.5f);
                    for (int ei = 0; ei < mE; ei++)
                    {
                        if (enemies[ei].EType == 7 || enemies[ei].Watched <= 0.5f) continue;
                        float dxE = enemies[ei].X - u.X;
                        float dyE = enemies[ei].Y - u.Y;
                        if (dxE * dxE + dyE * dyE <= fireRngSq)
                        {
                            inFireRng = true;
                            break;
                        }
                    }
                    long atkCdMs = inFireRng ? 2000L : 750L;
                    float atkTol = inFireRng ? 5.0f : 1.5f;
                    if (CanIssueUnitCmd(u.Id, 2, safePt.X, safePt.Y, nowGameMs, atkCdMs, atkTol))
                        AddToSpatialBatch(atkBatches, safePt, u.Id);
                    continue;
                }

                if (cmd >= TacticalMicroPolicyNet.CmdFocusEnemy0 && cmd < TacticalMicroPolicyNet.NumCommands)
                {
                    int slot = cmd - TacticalMicroPolicyNet.CmdFocusEnemy0;
                    int eMaskIdx = i * TacticalMicroPolicyNet.KEnemy + slot;
                    if (!_emBuf[eMaskIdx])
                        continue;

                    PointF ep = _topEnemyXyBuf[eMaskIdx];
                    ulong tgtEid = _topEnemyIdBuf[eMaskIdx];
                    _unitV9CmdKind[u.Id] = 3;
                    _unitV9CmdTarget[u.Id] = ep;

                    if (tgtEid != 0UL)
                    {
                        // Already entity-locked onto this exact zombie within 4s -> skip to preserve 100% of windup!
                        if (_unitFocusTargetId.TryGetValue(u.Id, out ulong prevFocusEid)
                            && prevFocusEid == tgtEid
                            && _unitLastOrder.TryGetValue(u.Id, out var prevF)
                            && prevF.Kind == 4
                            && (nowGameMs - prevF.GameMs) < 4000L)
                        {
                            continue;
                        }
                        _unitFocusTargetId[u.Id] = tgtEid;
                        if (!focusBatches.TryGetValue(tgtEid, out var fEntry))
                        {
                            fEntry = (new PointF((float)Math.Round(ep.X, 2), (float)Math.Round(ep.Y, 2)), new List<ulong>(4));
                            focusBatches[tgtEid] = fEntry;
                        }
                        fEntry.Ids.Add(u.Id);
                    }
                    else
                    {
                        _unitFocusTargetId.Remove(u.Id);
                        PointF safePt = ClampTargetWithGuardrails(sq, u, ep, nCells, exploredArr, doomBuildings, solidObstacles);
                        if (CanIssueUnitCmd(u.Id, 2, safePt.X, safePt.Y, nowGameMs, 500L, 1.5f))
                            AddToSpatialBatch(atkBatches, safePt, u.Id);
                    }
                    continue;
                }

                // CmdStop (0): emit native Stop once on transition from move/atk/focus -> zero windup cancel!
                _unitV9CmdKind[u.Id] = 0;
                _unitV9CmdTarget[u.Id] = new PointF(u.X, u.Y);
                if (_unitLastOrder.TryGetValue(u.Id, out var prevH) && (prevH.Kind == 1 || prevH.Kind == 2 || prevH.Kind == 4))
                {
                    _unitFocusTargetId.Remove(u.Id);
                    stopIds.Add(u.Id);
                    RecordIssuedOrder(u.Id, 3, u.X, u.Y, nowGameMs);
                }
            }

            // Dispatch batched NetCommands
            if (prioStrongIds.Count > 0 && _cmdIdTargetStrongest != 0)
            {
                prioStrongIds.Sort();
                DispatchSimpleOrder(_cmdIdTargetStrongest, prioStrongIds.ToArray(), PointF.Empty);
            }
            if (prioNearIds.Count > 0 && _cmdIdTargetNearest != 0)
            {
                prioNearIds.Sort();
                DispatchSimpleOrder(_cmdIdTargetNearest, prioNearIds.ToArray(), PointF.Empty);
            }
            if (stopIds.Count > 0 && _cmdIdStop != 0)
            {
                stopIds.Sort();
                DispatchSimpleOrder(_cmdIdStop, stopIds.ToArray(), PointF.Empty);
                for (int i = 0; i < stopIds.Count; i++)
                    _unitStuckMonitor.Remove(stopIds[i]);
            }

            foreach (var kv in movBatches)
            {
                var ids = kv.Value.Ids;
                ids.Sort();
                DispatchGroupMove(ids.ToArray(), kv.Value.Target);
                for (int i = 0; i < ids.Count; i++)
                    RecordIssuedOrderWithStuckMonitor(ids[i], 1, kv.Value.Target.X, kv.Value.Target.Y, nowGameMs);
            }

            foreach (var kv in focusBatches)
            {
                var ids = kv.Value.Ids;
                ids.Sort();
                DispatchFocusAttack(ids.ToArray(), kv.Key, kv.Value.Target);
                for (int i = 0; i < ids.Count; i++)
                {
                    RecordIssuedOrder(ids[i], 4, kv.Value.Target.X, kv.Value.Target.Y, nowGameMs);
                    _unitStuckMonitor.Remove(ids[i]);
                }
            }

            foreach (var kv in atkBatches)
            {
                var ids = kv.Value.Ids;
                ids.Sort();
                DispatchGroupAttack(ids.ToArray(), kv.Value.Target);
                for (int i = 0; i < ids.Count; i++)
                    RecordIssuedOrderWithStuckMonitor(ids[i], 2, kv.Value.Target.X, kv.Value.Target.Y, nowGameMs);
            }
        }

        private struct BldgSelectCandidate
        {
            public float Score;
            public float X;
            public float Y;
            public float HpRatio;
            public float UnderAtk;
            public float KindCode;
            public float MinEd;
            public bool IsCiv;
            public int Octant;
            public float OctRaw;
        }

        /// <summary>
        /// Pure objective Micro v9b <c>K_BLDG = 16</c> building token selection (ZERO 7-sector compression,
        /// ZERO choke snapping): Slot 0 = origin/CC; Slots 1..15 = top 15 buildings/turrets/traps ranked by
        /// <c>ua*100 + (1-hp_r)*40 + max(0,20-ed)*2 + spec*25 + min(25,d_cc)*0.40</c>, with a <c>+45.0</c>
        /// 360-deg octant anti-blindness boost on the single outermost/most-exposed civil structure per octant
        /// (excluding unmanned vision towers).
        /// </summary>
        internal static void SelectTopBuildingsV7(
            PointF origin,
            float originHpRatio,
            float originUnderAtk,
            IReadOnlyList<BldgObsItem> buildings,
            IReadOnlyList<BldgObsItem> traps,
            IReadOnlyList<EnemyObsItem> enemies,
            bool[] activeBldgEnemyMask,
            PointF[] bPos,
            float[] bHpR,
            float[] bUAtk,
            float[] bKindCode,
            bool[] bMask,
            float[] bMinED,
            IReadOnlyDictionary<ulong, float> bldgApproachDist = null,
            ulong originId = 0UL)
        {
            for (int b = 0; b < TacticalMicroPolicyNet.KBldg; b++)
            {
                bPos[b] = PointF.Empty;
                bHpR[b] = 0f;
                bUAtk[b] = 0f;
                bKindCode[b] = 0f;
                bMask[b] = false;
                bMinED[b] = 999f;
            }

            bPos[0] = origin;
            bHpR[0] = originHpRatio;
            bUAtk[0] = originUnderAtk;
            bKindCode[0] = 1.0f;
            bMask[0] = true;
            float origEd = ComputeMinActiveEnemyDist(origin.X, origin.Y, enemies, activeBldgEnemyMask);
            if (originId != 0UL && bldgApproachDist != null && bldgApproachDist.TryGetValue(originId, out float origApp) && origApp < origEd)
                origEd = origApp;
            bMinED[0] = origEd;

            int estCap = (buildings != null ? buildings.Count : 0) + (traps != null ? traps.Count : 0);
            if (estCap == 0)
                return;

            var cands = new List<BldgSelectCandidate>(estCap);
            if (buildings != null)
            {
                for (int i = 0; i < buildings.Count; i++)
                {
                    BldgObsItem b = buildings[i];
                    bool isTurret = b.KindCode > 0.25f;
                    bool isVision = !isTurret && !string.IsNullOrEmpty(b.TypeName) && VisionTowerTypes.Contains(b.TypeName);
                    bool isCiv = !isTurret && !isVision;
                    float isSpec = isTurret ? 1.0f : 0.0f;

                    float dOrig = Hypot(b.X - origin.X, b.Y - origin.Y);
                    float ed = ComputeMinActiveEnemyDist(b.X, b.Y, enemies, activeBldgEnemyMask);
                    if (isCiv && bldgApproachDist != null && bldgApproachDist.TryGetValue(b.Id, out float bApp) && bApp < ed)
                        ed = bApp;
                    float score = b.UnderAtk * 100f
                                + (1f - b.HpRatio) * 40f
                                + Math.Max(0f, 20f - ed) * 2f
                                + isSpec * 25f
                                + Math.Min(25f, dOrig) * 0.40f;
                    double ang = Math.Atan2(b.Y - origin.Y, b.X - origin.X);
                    int oct = (int)Math.Floor(((ang + Math.PI) / (2.0 * Math.PI)) * 8.0) % 8;
                    if (oct < 0) oct += 8;
                    float octRaw = Math.Min(28f, dOrig) * 1.2f + Math.Max(0f, 20f - ed) * 0.5f;

                    cands.Add(new BldgSelectCandidate
                    {
                        Score = score,
                        X = b.X,
                        Y = b.Y,
                        HpRatio = b.HpRatio,
                        UnderAtk = b.UnderAtk,
                        KindCode = b.KindCode,
                        MinEd = ed,
                        IsCiv = isCiv,
                        Octant = oct,
                        OctRaw = octRaw
                    });
                }
            }

            if (traps != null)
            {
                for (int i = 0; i < traps.Count; i++)
                {
                    BldgObsItem tr = traps[i];
                    float dOrig = Hypot(tr.X - origin.X, tr.Y - origin.Y);
                    float ed = ComputeMinActiveEnemyDist(tr.X, tr.Y, enemies, activeBldgEnemyMask);
                    float score = (1f - tr.HpRatio) * 40f
                                + Math.Max(0f, 20f - ed) * 2f
                                + 25f
                                + Math.Min(25f, dOrig) * 0.40f;
                    cands.Add(new BldgSelectCandidate
                    {
                        Score = score,
                        X = tr.X,
                        Y = tr.Y,
                        HpRatio = tr.HpRatio,
                        UnderAtk = 0f,
                        KindCode = -1.0f,
                        MinEd = ed,
                        IsCiv = false,
                        Octant = 0,
                        OctRaw = 0f
                    });
                }
            }

            // 360-deg octant anti-blindness boost (+45.0 for the single outermost/most-exposed civil building per octant)
            int[] octBest = { -1, -1, -1, -1, -1, -1, -1, -1 };
            for (int i = 0; i < cands.Count; i++)
            {
                if (!cands[i].IsCiv) continue;
                int oi = cands[i].Octant;
                if (octBest[oi] < 0 || cands[i].OctRaw > cands[octBest[oi]].OctRaw)
                    octBest[oi] = i;
            }
            for (int oi = 0; oi < 8; oi++)
            {
                int idx = octBest[oi];
                if (idx >= 0)
                {
                    var row = cands[idx];
                    row.Score += 45.0f;
                    cands[idx] = row;
                }
            }

            cands.Sort((a, b) => b.Score.CompareTo(a.Score));
            int take = Math.Min(TacticalMicroPolicyNet.KBldg - 1, cands.Count);
            for (int k = 0; k < take; k++)
            {
                int sl = k + 1;
                var row = cands[k];
                bPos[sl] = new PointF(row.X, row.Y);
                bHpR[sl] = row.HpRatio;
                bUAtk[sl] = row.UnderAtk;
                bKindCode[sl] = row.KindCode;
                bMask[sl] = true;
                bMinED[sl] = row.MinEd;
            }
        }

        private static float ComputeMinActiveEnemyDist(float bx, float by, IReadOnlyList<EnemyObsItem> enemies, bool[] activeMask)
        {
            if (enemies == null || enemies.Count == 0) return 999f;
            float best = 999f;
            for (int ei = 0; ei < enemies.Count; ei++)
            {
                if (activeMask != null && (ei >= activeMask.Length || !activeMask[ei]))
                    continue;
                if (enemies[ei].EType == 7) continue;
                float d = Hypot(enemies[ei].X - bx, enemies[ei].Y - by);
                if (d < best) best = d;
            }
            return best;
        }

        /// <summary>
        /// Computes normalized building health ratio:
        /// - Legacy 52-dim models (v9b/v10g): standard <c>hp / maxHp</c>;
        /// - Pure-vanilla 55-dim models (v11+): exact remaining <c>DeffensesLife</c> ratio
        ///   <c>(hp - (maxHp - defHp)) / defHp</c> (<c>1.0</c> full -&gt; <c>0.0</c> at exact infection threshold).
        /// </summary>
        internal static float ComputeBuildingHpRatio(string typeName, int hp, float maxHp, bool useDefenseLifeRatio)
        {
            float safeMax = Math.Max(1f, maxHp);
            if (!useDefenseLifeRatio)
                return Clamp(hp / safeMax, 0f, 1f);

            float defHp = !string.IsNullOrEmpty(typeName) && BldgDefHp.TryGetValue(typeName, out float d)
                ? d
                : Math.Max(1f, safeMax * 0.25f);
            float defFloor = Math.Max(0f, safeMax - defHp);
            return Clamp((hp - defFloor) / Math.Max(1f, defHp), 0f, 1f);
        }

        /// <summary>
        /// Fast local 2D obstacle-aware 8-connected shortest path (<c>37x37</c>, no diagonal corner-cutting,
        /// cached per building tile with 15s TTL) from threatened building <paramref name="bPos"/> to
        /// <paramref name="unitPositions"/> whenever impassable terrain/objects block the straight line.
        /// Mirrors <c>live_neural_micro.py:_compute_bldg_path_detour_live</c> 1:1.
        /// </summary>
        internal static bool ComputeBldgPathDetour(
            PointF bPos,
            IReadOnlyList<PointF> unitPositions,
            int nCells,
            Func<int, int, bool> isTerrainPassable,
            long nowGameMs,
            Dictionary<int, CachedBldgPathField> cache,
            out float[] pathDists,
            out PointF[] aroundDirs,
            out bool[] isBlocked)
        {
            int nU = unitPositions != null ? unitPositions.Count : 0;
            pathDists = new float[nU];
            aroundDirs = new PointF[nU];
            isBlocked = new bool[nU];
            if (nU == 0) return false;

            bool anyBlocked = false;
            for (int ui = 0; ui < nU; ui++)
            {
                PointF up = unitPositions[ui];
                float dx = bPos.X - up.X;
                float dy = bPos.Y - up.Y;
                float d = Hypot(dx, dy);
                pathDists[ui] = d;
                float invD = d > 1e-4f ? 1f / d : 0f;
                aroundDirs[ui] = new PointF(dx * invD, dy * invD);

                if (isTerrainPassable == null || d < 2.2f || d > 34.0f)
                    continue;

                // 28-sample straight-line obstruction check (t in [0.06 .. 0.94])
                for (int s = 0; s < 28; s++)
                {
                    float t = 0.06f + (0.88f * s) / 27.0f;
                    int sx = (int)Math.Round(up.X + dx * t);
                    int sy = (int)Math.Round(up.Y + dy * t);
                    if (sx >= 0 && sx < nCells && sy >= 0 && sy < nCells && !isTerrainPassable(sx, sy))
                    {
                        isBlocked[ui] = true;
                        anyBlocked = true;
                        break;
                    }
                }
            }

            if (!anyBlocked)
                return false;

            const int HalfG = 18;
            const int Gs = 2 * HalfG + 1; // 37
            const float InfDist = 1e6f;
            const float DiagCost = 1.4142135f;

            int bxC = (int)Math.Round(bPos.X);
            int byC = (int)Math.Round(bPos.Y);
            int ox = bxC - HalfG;
            int oy = byC - HalfG;
            int cacheKey = ((bxC & 0xFFFF) << 16) | (byC & 0xFFFF);

            CachedBldgPathField field = null;
            if (cache != null && cache.TryGetValue(cacheKey, out var hit)
                && nowGameMs >= hit.CreatedGameMs && (nowGameMs - hit.CreatedGameMs) <= 15000L)
            {
                field = hit;
            }

            if (field == null)
            {
                bool[] walk = new bool[Gs * Gs];
                float[] distG = new float[Gs * Gs];
                for (int i = 0; i < distG.Length; i++) distG[i] = InfDist;

                for (int gy = 0; gy < Gs; gy++)
                {
                    int wy = oy + gy;
                    int row = gy * Gs;
                    for (int gx = 0; gx < Gs; gx++)
                    {
                        int wx = ox + gx;
                        if (wx >= 0 && wx < nCells && wy >= 0 && wy < nCells)
                            walk[row + gx] = isTerrainPassable(wx, wy);
                    }
                }

                for (int sdy = -1; sdy <= 1; sdy++)
                {
                    for (int sdx = -1; sdx <= 1; sdx++)
                    {
                        int sgx = HalfG + sdx;
                        int sgy = HalfG + sdy;
                        int idx = sgy * Gs + sgx;
                        if (walk[idx] || (sdx == 0 && sdy == 0))
                            distG[idx] = Hypot(sdx, sdy);
                    }
                }

                // 36-pass 8-connected wavefront relaxation (strictly no diagonal corner-cutting)
                float[] nextD = new float[Gs * Gs];
                for (int iter = 0; iter < 36; iter++)
                {
                    bool changed = false;
                    for (int gy = 0; gy < Gs; gy++)
                    {
                        int row = gy * Gs;
                        for (int gx = 0; gx < Gs; gx++)
                        {
                            int idx = row + gx;
                            float cur = distG[idx];
                            if (!walk[idx])
                            {
                                nextD[idx] = cur;
                                continue;
                            }

                            float best = cur;
                            bool hasN = gy > 0;
                            bool hasS = gy + 1 < Gs;
                            bool hasW = gx > 0;
                            bool hasE = gx + 1 < Gs;

                            if (hasN) { float c = distG[idx - Gs] + 1f; if (c < best) best = c; }
                            if (hasS) { float c = distG[idx + Gs] + 1f; if (c < best) best = c; }
                            if (hasW) { float c = distG[idx - 1] + 1f; if (c < best) best = c; }
                            if (hasE) { float c = distG[idx + 1] + 1f; if (c < best) best = c; }

                            if (hasN && hasW && walk[idx - Gs] && walk[idx - 1])
                            {
                                float c = distG[idx - Gs - 1] + DiagCost;
                                if (c < best) best = c;
                            }
                            if (hasN && hasE && walk[idx - Gs] && walk[idx + 1])
                            {
                                float c = distG[idx - Gs + 1] + DiagCost;
                                if (c < best) best = c;
                            }
                            if (hasS && hasW && walk[idx + Gs] && walk[idx - 1])
                            {
                                float c = distG[idx + Gs - 1] + DiagCost;
                                if (c < best) best = c;
                            }
                            if (hasS && hasE && walk[idx + Gs] && walk[idx + 1])
                            {
                                float c = distG[idx + Gs + 1] + DiagCost;
                                if (c < best) best = c;
                            }

                            nextD[idx] = best;
                            if (best < cur - 1e-4f) changed = true;
                        }
                    }

                    float[] swap = distG;
                    distG = nextD;
                    nextD = swap;
                    if (!changed) break;
                }

                field = new CachedBldgPathField { DistG = distG, Walk = walk, CreatedGameMs = nowGameMs };
                if (cache != null)
                {
                    if (cache.Count >= 128) cache.Clear();
                    cache[cacheKey] = field;
                }
            }

            int[] ndx = { -1, 1, 0, 0, -1, 1, -1, 1 };
            int[] ndy = { 0, 0, -1, 1, -1, -1, 1, 1 };
            float[] fDist = field.DistG;
            bool[] fWalk = field.Walk;

            for (int ui = 0; ui < nU; ui++)
            {
                if (!isBlocked[ui]) continue;
                PointF up = unitPositions[ui];
                int ugx = (int)Math.Round(up.X - ox);
                int ugy = (int)Math.Round(up.Y - oy);
                if (ugx < 0 || ugx >= Gs || ugy < 0 || ugy >= Gs)
                {
                    pathDists[ui] += 10.0f;
                    continue;
                }

                int bestGx = ugx, bestGy = ugy;
                float bestSd = fDist[ugy * Gs + ugx];
                if (bestSd >= 1e5f)
                {
                    for (int ddy = -1; ddy <= 1; ddy++)
                    {
                        for (int ddx = -1; ddx <= 1; ddx++)
                        {
                            int nxg = ugx + ddx, nyg = ugy + ddy;
                            if (nxg >= 0 && nxg < Gs && nyg >= 0 && nyg < Gs)
                            {
                                float cand = fDist[nyg * Gs + nxg];
                                if (cand < bestSd) { bestSd = cand; bestGx = nxg; bestGy = nyg; }
                            }
                        }
                    }
                }

                if (bestSd >= 1e5f)
                {
                    pathDists[ui] += 14.0f;
                    continue;
                }

                if (bestSd > pathDists[ui]) pathDists[ui] = bestSd;

                // 4-step steepest descent along fine shortest-path field for smooth around-ridge heading
                int cgx = bestGx, cgy = bestGy;
                for (int step = 0; step < 4; step++)
                {
                    int nxtX = cgx, nxtY = cgy;
                    float nxtD = fDist[cgy * Gs + cgx];
                    for (int nb = 0; nb < 8; nb++)
                    {
                        int nxg = cgx + ndx[nb], nyg = cgy + ndy[nb];
                        if (nxg < 0 || nxg >= Gs || nyg < 0 || nyg >= Gs) continue;
                        float cand = fDist[nyg * Gs + nxg];
                        if (cand >= nxtD - 1e-3f) continue;
                        if (ndx[nb] != 0 && ndy[nb] != 0 && !(fWalk[cgy * Gs + nxg] && fWalk[nyg * Gs + cgx]))
                            continue;
                        nxtD = cand;
                        nxtX = nxg;
                        nxtY = nyg;
                    }
                    if (nxtX == cgx && nxtY == cgy) break;
                    cgx = nxtX;
                    cgy = nxtY;
                }

                float dvx = (ox + cgx) - up.X;
                float dvy = (oy + cgy) - up.Y;
                float dvn = Hypot(dvx, dvy);
                if (dvn > 0.25f)
                    aroundDirs[ui] = new PointF(dvx / dvn, dvy / dvn);
            }

            return true;
        }

        /// <summary>
        /// Micro v9b/v10g/v11 fog-honest MARGINAL next-shot noise wake impact (<c>self_feat[51]</c>):
        /// computes true incremental wake delta <c>p_wake(u_noise + shot_act) - p_wake(u_noise)</c> across
        /// visible sleeping enemies &amp; undamaged DoomVillages so an existing building-bite siren never falsely
        /// blames a quiet Ranger's +1 arrow and scares defenders into fleeing.
        /// </summary>
        internal static float ComputeNextShotWakeRisk(
            float ux,
            float uy,
            float unitCellNoise,
            float unitShotActivity,
            float noiseMul,
            IReadOnlyList<EnemyObsItem> enemies,
            IReadOnlyList<HaloSleeperItem> haloUnexpSleepers = null)
        {
            bool hasVis = enemies != null && enemies.Count > 0;
            bool hasHalo = haloUnexpSleepers != null && haloUnexpSleepers.Count > 0;
            if (!hasVis && !hasHalo)
                return 0f;

            float visMul = noiseMul >= 1.25f ? 1.10f : 1.0f;
            float laCur = Math.Max(0f, unitCellNoise);
            float laNext = laCur + Math.Max(0f, unitShotActivity);
            float expWakes = 0f;

            if (hasVis)
            {
                for (int ei = 0; ei < enemies.Count; ei++)
                {
                    EnemyObsItem eo = enemies[ei];
                    if (eo.Awake) continue; // Sleeping mobile zombies & undamaged DoomVillages only
                    int et = eo.EType;
                    if (et < 0 || et >= EnemyAggroRange.Length) continue;

                    float alpha = EnemyActivityAwareness[et];
                    if (alpha <= 0f) continue; // Giant (EType=6) is deaf

                    float hearR = EnemyAggroRange[et] * visMul * 4.0f;
                    float dx = eo.X - ux;
                    float dy = eo.Y - uy;
                    float d2Raw = dx * dx + dy * dy;
                    if (d2Raw > hearR * hearR) continue;

                    float effNm = et == 7 ? 1.0f : noiseMul;
                    float riskW = (et == 5 || et == 7) ? 5.0f : (et == 0 ? 1.0f : 1.5f);
                    float d2 = d2Raw < 1.0f ? 1.0f : d2Raw;
                    float coef = (20.0f * alpha * effNm) / (100.0f * d2);
                    float pCur = Clamp(laCur * coef, 0f, 1f);
                    float pNext = Clamp(laNext * coef, 0f, 1f);
                    float dpWake = pNext > pCur ? (pNext - pCur) : 0f;
                    expWakes += dpWake * riskW;
                }
            }

            if (hasHalo)
            {
                for (int hi = 0; hi < haloUnexpSleepers.Count; hi++)
                {
                    HaloSleeperItem hs = haloUnexpSleepers[hi];
                    int et = hs.EType;
                    if (et < 0 || et >= EnemyAggroRange.Length) continue;

                    float alpha = EnemyActivityAwareness[et];
                    if (alpha <= 0f) continue; // Giant (EType=6) is deaf

                    float hearR = Math.Min(26.0f, EnemyAggroRange[et] * visMul * 4.0f);
                    float dx = hs.X - ux;
                    float dy = hs.Y - uy;
                    float d2Raw = dx * dx + dy * dy;
                    if (d2Raw > hearR * hearR) continue;

                    float effNm = et == 7 ? 1.0f : noiseMul;
                    float riskW = (et == 5 || et == 7) ? 5.0f : (et == 0 ? 1.0f : 1.5f);
                    float d2 = d2Raw < 1.0f ? 1.0f : d2Raw;
                    float coef = (20.0f * alpha * effNm) / (100.0f * d2);
                    float pCur = Clamp(laCur * coef, 0f, 1f);
                    float pNext = Clamp(laNext * coef, 0f, 1f);
                    float dpWake = pNext > pCur ? (pNext - pCur) : 0f;
                    expWakes += dpWake * riskW;
                }
            }

            return expWakes > 0f
                ? Clamp((float)(Math.Log(1.0 + expWakes * 4.0) / 2.5), 0f, 1.5f)
                : 0f;
        }

        /// <summary>
        /// Micro v9b 16-ray passability &amp; 3-tier fog-honest vision lookahead:
        /// - Terrain/object + solid-building passability at 4 probes <c>[1.5, 3.5, 6.0, 9.0]</c> cells;
        /// - 3-tier fog lookahead at <c>[4.5, 8.5, 13.5]</c> cells: watched=<c>1.00</c>, explored gray=<c>0.45</c>, unexplored black=<c>0.30</c>.
        /// </summary>
        internal static void Compute16RayPassability(
            PointF unitPos,
            int nCells,
            Func<int, int, bool> isTerrainPassable,
            Func<int, int, bool> isExplored,
            Func<int, int, bool> isWatched,
            IReadOnlyList<SolidBldgObstacle> solidObstacles,
            float[] outBuf,
            int outOffset)
        {
            int obsCount = solidObstacles != null ? solidObstacles.Count : 0;
            for (int r = 0; r < TacticalMicroPolicyNet.NRays; r++)
            {
                float c = Dir16Cos[r], sn = Dir16Sin[r];
                int clearCnt = 0;
                for (int p = 0; p < RayDists16.Length; p++)
                {
                    float px = unitPos.X + c * RayDists16[p];
                    float py = unitPos.Y + sn * RayDists16[p];
                    int ix = (int)Math.Round(px);
                    int iy = (int)Math.Round(py);
                    bool clear = ix >= 2 && iy >= 2 && ix < nCells - 2 && iy < nCells - 2
                              && isTerrainPassable(ix, iy);
                    if (clear && obsCount > 0)
                    {
                        for (int oi = 0; oi < obsCount; oi++)
                        {
                            SolidBldgObstacle obs = solidObstacles[oi];
                            float dx = px - obs.X;
                            float dy = py - obs.Y;
                            if (dx * dx + dy * dy <= obs.RadiusSq)
                            {
                                clear = false;
                                break;
                            }
                        }
                    }
                    if (clear) clearCnt++;
                }

                float clearMean = clearCnt * 0.25f;

                float fogSum = 0f;
                for (int s = 0; s < FogRayDists16.Length; s++)
                {
                    int fx = (int)Math.Round(unitPos.X + c * FogRayDists16[s]);
                    int fy = (int)Math.Round(unitPos.Y + sn * FogRayDists16[s]);
                    bool inBounds = fx >= 2 && fy >= 2 && fx < nCells - 2 && fy < nCells - 2;
                    if (!inBounds || !isExplored(fx, fy))
                        fogSum += 0.30f; // Unexplored black fog
                    else if (isWatched(fx, fy))
                        fogSum += 1.00f; // Actively watched bright vision
                    else
                        fogSum += 0.45f; // Explored-but-unwatched gray fog
                }

                outBuf[outOffset + r] = clearMean * (fogSum / 3f);
            }
        }

        /// <summary>
        /// Micro v4_8 tree/rock line-of-fire check: returns false if any interior cell along <c>(u -&gt; e)</c>
        /// is blocked by trees/rocks/water, so units dispatch Attack to step around forest edges/cliffs.
        /// </summary>
        internal static bool HasClearShot(
            float ux,
            float uy,
            float ex,
            float ey,
            Func<int, int, bool> isTerrainPassable)
        {
            if (isTerrainPassable == null) return true;
            float dx = ex - ux;
            float dy = ey - uy;
            if (!isTerrainPassable((int)Math.Round(ux + dx * 0.22f), (int)Math.Round(uy + dy * 0.22f))) return false;
            if (!isTerrainPassable((int)Math.Round(ux + dx * 0.36f), (int)Math.Round(uy + dy * 0.36f))) return false;
            if (!isTerrainPassable((int)Math.Round(ux + dx * 0.50f), (int)Math.Round(uy + dy * 0.50f))) return false;
            if (!isTerrainPassable((int)Math.Round(ux + dx * 0.64f), (int)Math.Round(uy + dy * 0.64f))) return false;
            if (!isTerrainPassable((int)Math.Round(ux + dx * 0.78f), (int)Math.Round(uy + dy * 0.78f))) return false;
            return true;
        }

        internal static PointF NudgeOffSolidBuilding(
            PointF pt,
            PointF refPos,
            int nCells,
            IReadOnlyList<SolidBldgObstacle> solidObstacles)
        {
            if (solidObstacles == null || solidObstacles.Count == 0)
                return pt;

            int bestIdx = -1;
            float bestD2 = 1.69f; // 1.30^2
            for (int i = 0; i < solidObstacles.Count; i++)
            {
                float dx = pt.X - solidObstacles[i].X;
                float dy = pt.Y - solidObstacles[i].Y;
                float d2 = dx * dx + dy * dy;
                if (d2 < bestD2)
                {
                    bestD2 = d2;
                    bestIdx = i;
                }
            }
            if (bestIdx < 0)
                return pt;

            SolidBldgObstacle obs = solidObstacles[bestIdx];
            float vx = pt.X - obs.X;
            float vy = pt.Y - obs.Y;
            float vn = Hypot(vx, vy);
            if (vn < 0.10f)
            {
                vx = refPos.X - obs.X;
                vy = refPos.Y - obs.Y;
                vn = Math.Max(0.10f, Hypot(vx, vy));
            }
            return new PointF(
                Clamp(obs.X + vx / vn * 1.55f, 4f, nCells - 4f),
                Clamp(obs.Y + vy / vn * 1.55f, 4f, nCells - 4f));
        }

        private static bool TryComputeLateralUnstickStep(
            in UnitObsItem u,
            List<EnemyObsItem> enemies,
            float[] sfBuf,
            int sfOff,
            long nowGameMs,
            out PointF detourTarget,
            out byte orderKind)
        {
            detourTarget = PointF.Empty;
            orderKind = 2;
            if (!_unitStuckMonitor.TryGetValue(u.Id, out StuckMonitorState mon))
                return false;

            long elapsed = nowGameMs - mon.StartedGameMs;
            if (elapsed < 2750L)
                return false;

            float distToTarget = Hypot(mon.TargetPos.X - u.X, mon.TargetPos.Y - u.Y);
            if (distToTarget <= 2.8f)
            {
                _unitStuckMonitor.Remove(u.Id);
                return false;
            }

            float moved = Hypot(u.X - mon.StartPos.X, u.Y - mon.StartPos.Y);
            if (moved >= 0.40f)
            {
                // Making progress -> advance monitor baseline
                mon.StartPos = new PointF(u.X, u.Y);
                mon.StartedGameMs = nowGameMs;
                _unitStuckMonitor[u.Id] = mon;
                return false;
            }

            // Never unstick if unit is actively standing and shooting an in-range enemy!
            for (int ei = 0; ei < enemies.Count; ei++)
            {
                if (enemies[ei].EType == 7 && !enemies[ei].Awake) continue;
                if (Hypot(enemies[ei].X - u.X, enemies[ei].Y - u.Y) <= u.Range + 0.3f)
                {
                    mon.StartedGameMs = nowGameMs;
                    _unitStuckMonitor[u.Id] = mon;
                    return false;
                }
            }

            // Pick a lateral (+/- 45..112 deg from blocked target vector) passable 16-ray direction to slide around the obstacle
            double baseAng = Math.Atan2(mon.TargetPos.Y - u.Y, mon.TargetPos.X - u.X);
            int baseDir = ((int)Math.Round(baseAng / (Math.PI / 8.0)) % 16 + 16) % 16;
            int[] offsets = { 2, 14, 3, 13, 4, 12, 5, 11 };
            int bestDir = -1;
            float bestRay = 0.40f;
            for (int k = 0; k < offsets.Length; k++)
            {
                int candDir = (baseDir + offsets[k]) & 15;
                float ray = sfBuf[sfOff + 13 + candDir];
                if (ray > bestRay)
                {
                    bestRay = ray;
                    bestDir = candDir;
                }
            }

            _unitStuckMonitor.Remove(u.Id);
            if (bestDir < 0)
                return false;

            detourTarget = new PointF(u.X + Dir16Cos[bestDir] * 3.2f, u.Y + Dir16Sin[bestDir] * 3.2f);
            orderKind = mon.OrderKind == 1 ? (byte)1 : (byte)2;
            return true;
        }

        private static void RefreshHonestUiWaveState(object ls, PointF homePos, long nowGameMs)
        {
            if (ls == null) return;
            if (_lastWavePollGameMs > 0 && nowGameMs >= _lastWavePollGameMs && (nowGameMs - _lastWavePollGameMs) < 1000L)
                return;
            _lastWavePollGameMs = nowGameMs;

            bool skullActive = false;
            float dirX = 0f, dirY = 0f, hasDir = 0f, countdown = 1.0f;

            try
            {
                // 1. Official UI countdown warning banner (ONLY when IsCurrentlyBeingNotified == true)
                bool countdownActive = false;
                double countdownHrsLeft = 24.0;
                bool isFinalSwarm = false;
                bool isAllDirs = false;
                double annVecX = 0.0, annVecY = 0.0;

                double curHours = GameBridge.ColonyHours;
                System.Collections.IList events = GameBridge.GetCurrentLevelEvents();
                if (events != null)
                {
                    var dirs = new List<string>(4);
                    for (int i = 0; i < events.Count; i++)
                    {
                        object ev = events[i];
                        if (ev == null) continue;
                        Type et = ev.GetType();
                        if (!(bool)(AccessTools.Property(et, "ShowCountdown")?.GetValue(ev) ?? false))
                            continue;
                        if (!(bool)(AccessTools.Property(et, "IsCurrentlyBeingNotified")?.GetValue(ev) ?? false))
                            continue;

                        int startH = Convert.ToInt32(AccessTools.Property(et, "StartTimeH")?.GetValue(ev) ?? 0);
                        int repH = Convert.ToInt32(AccessTools.Property(et, "RepeatTimeH")?.GetValue(ev) ?? 0);
                        int nTrig = Convert.ToInt32(AccessTools.Property(et, "NTimesTriggered")?.GetValue(ev) ?? 0);
                        double hrsLeft = Math.Max(0.0, (startH + nTrig * repH) - curHours);
                        bool candFinal = (bool)(AccessTools.Property(et, "FinalSwarm")?.GetValue(ev) ?? false);

                        bool replace = !countdownActive
                                    || hrsLeft < countdownHrsLeft - 0.01
                                    || (Math.Abs(hrsLeft - countdownHrsLeft) <= 0.01 && candFinal && !isFinalSwarm);
                        if (!replace) continue;

                        countdownActive = true;
                        countdownHrsLeft = hrsLeft;
                        isFinalSwarm = candFinal;
                        isAllDirs = false;
                        dirs.Clear();
                        annVecX = 0.0;
                        annVecY = 0.0;

                        if (AccessTools.Property(et, "CurrentIDGenerators")?.GetValue(ev) is System.Collections.IList idGens)
                        {
                            for (int g = 0; g < idGens.Count; g++)
                            {
                                string dn = (idGens[g]?.ToString() ?? string.Empty).Trim().ToUpperInvariant();
                                if (!string.IsNullOrEmpty(dn) && !dirs.Contains(dn)) dirs.Add(dn);
                            }
                        }
                        if (dirs.Count == 0 && AccessTools.Property(et, "CurrentUnitGenerators")?.GetValue(ev) is System.Collections.IList curGens)
                        {
                            for (int g = 0; g < curGens.Count; g++)
                            {
                                string dn = (GameBridge.GetUnitGeneratorName(curGens[g]) ?? string.Empty).Trim().ToUpperInvariant();
                                if (!string.IsNullOrEmpty(dn) && !dirs.Contains(dn)) dirs.Add(dn);
                            }
                        }

                        for (int d = 0; d < dirs.Count; d++)
                        {
                            string dn = dirs[d];
                            double dx = 0.0, dy = 0.0;
                            if (dn.Contains("N")) dy -= 1.0;
                            if (dn.Contains("S")) dy += 1.0;
                            if (dn.Contains("E")) dx += 1.0;
                            if (dn.Contains("W")) dx -= 1.0;
                            double len = Math.Sqrt(dx * dx + dy * dy);
                            if (len > 1e-6) { annVecX += dx / len; annVecY += dy / len; }
                        }

                        double vLen = Math.Sqrt(annVecX * annVecX + annVecY * annVecY);
                        if (isFinalSwarm || dirs.Count >= 3)
                        {
                            isAllDirs = true;
                            annVecX = 0.0;
                            annVecY = 0.0;
                        }
                        else if (vLen >= 0.1)
                        {
                            annVecX /= vLen;
                            annVecY /= vLen;
                        }
                    }
                }

                // 2. Official Minimap red-skull swarm indicators (ZXLevelState.MiniMapIndicators)
                float bestSkullD2 = float.MaxValue;
                Point bestSkullCell = Point.Empty;
                if (AccessTools.Property(ls.GetType(), "MiniMapIndicators")?.GetValue(ls) is System.Collections.IList indicators)
                {
                    for (int i = 0; i < indicators.Count; i++)
                    {
                        object ind = indicators[i];
                        if (ind == null) continue;
                        string tn = GetCachedTypeName(ind.GetType());
                        if (!string.Equals(tn, "ZXMiniMapIndicatorInfectedSwarn", StringComparison.Ordinal)
                            && !string.Equals(tn, "ZXMiniMapIndicatorInfectedSwarm", StringComparison.Ordinal))
                            continue;
                        Type it = ind.GetType();
                        if ((bool)(AccessTools.Property(it, "IsFinished")?.GetValue(ind) ?? false))
                            continue;
                        object cellObj = AccessTools.Property(it, "Cell")?.GetValue(ind);
                        if (!(cellObj is Point cell) || cell == Point.Empty)
                            continue;
                        skullActive = true;
                        float dx = cell.X - homePos.X;
                        float dy = cell.Y - homePos.Y;
                        float d2 = dx * dx + dy * dy;
                        if (d2 < bestSkullD2)
                        {
                            bestSkullD2 = d2;
                            bestSkullCell = cell;
                        }
                    }
                }

                if (skullActive)
                {
                    countdown = 0.0f;
                    if (!isAllDirs && bestSkullCell != Point.Empty)
                    {
                        float dx = bestSkullCell.X - homePos.X;
                        float dy = bestSkullCell.Y - homePos.Y;
                        float d = Hypot(dx, dy);
                        if (d >= 2.0f)
                        {
                            dirX = dx / d;
                            dirY = dy / d;
                            hasDir = 1.0f;
                        }
                    }
                }
                else if (countdownActive)
                {
                    countdown = Clamp((float)(countdownHrsLeft / 24.0), 0f, 1f);
                    if (!isAllDirs && countdownHrsLeft <= 12.0 && (annVecX * annVecX + annVecY * annVecY) > 0.01)
                    {
                        dirX = (float)annVecX;
                        dirY = (float)annVecY;
                        hasDir = 1.0f;
                    }
                }
            }
            catch { }

            _cachedWaveSkullActive = skullActive;
            _cachedWaveDirX = dirX;
            _cachedWaveDirY = dirY;
            _cachedWaveHasDir = hasDir;
            _cachedWaveCountdown = countdown;
        }

        private static bool IsCellExploredFast(bool fullReveal, int[] exploredArr, int nCells, int x, int y, int unexploredArgb)
        {
            if (fullReveal) return true;
            if (exploredArr == null || x < 0 || y < 0 || x >= nCells || y >= nCells) return false;
            int idx = y * nCells + x;
            return idx >= 0 && idx < exploredArr.Length && exploredArr[idx] != unexploredArgb;
        }

        private static bool IsCellWatchedFast(bool fullReveal, int[] visibleArr, int nCells, int x, int y, int shadowUnwatchedArgb)
        {
            if (fullReveal) return true;
            if (visibleArr == null || x < 0 || y < 0 || x >= nCells || y >= nCells) return false;
            int idx = y * nCells + x;
            return idx >= 0 && idx < visibleArr.Length && visibleArr[idx] != shadowUnwatchedArgb;
        }

        private static void ApplyActionProjectionMasks(
            AdjutantSquad sq,
            int unitIdx,
            in UnitObsItem u,
            List<PointF> ownWalls,
            List<EnemyObsItem> enemies,
            float[] logits,
            int lgOff)
        {
            float minEd = 999f;
            for (int ei = 0; ei < enemies.Count; ei++)
            {
                float d = Hypot(enemies[ei].X - u.X, enemies[ei].Y - u.Y);
                if (d < minEd) minEd = d;
            }

            bool nearWallHold = false;
            if (sq.Mode == AdjutantSquadMode.LocalAssist && sq.LocalAnchorIsHold && ownWalls != null && ownWalls.Count > 0 && enemies.Count > 0)
            {
                for (int w = 0; w < ownWalls.Count; w++)
                {
                    float dx = ownWalls[w].X - u.X;
                    float dy = ownWalls[w].Y - u.Y;
                    if (dx * dx + dy * dy <= 9.0f) { nearWallHold = true; break; }
                }
            }

            ApplyV9AtomicSlotMasks(
                sq,
                unitIdx,
                u.Range,
                u.NoKiteTank,
                minEd,
                nearWallHold,
                _etBuf,
                _emBuf,
                _topEnemyXyBuf,
                logits,
                lgOff);
        }

        /// <summary>
        /// Micro v9b pure atomic command mask + fog-honest TAB physics &amp; player-contract guardrails:
        /// - Preserves <c>CmdStop (0)</c> and built-in <c>sf[7]</c> priority logits unmasked (no post-hoc priority masking
        ///   that would redirect stationary hold votes into AttackMove; 4s switch cooldown is enforced at dispatch time);
        /// - Masks invalid &amp; unwatched gray-fog <c>FocusEnemy</c> slots with ZERO synthetic distance cap (v9b pure physics);
        /// - Masks unprovoked sleeping DoomVillages when <c>WeaponsFree</c> is off;
        /// - Masks <c>FocusEnemy</c> outside the player's LocalAssist Hold leash / SemiAuto custom sector + range,
        ///   and masks cross-base slots 8..15 in LocalAssist mode;
        /// - Masks <c>CmdMoveTo</c> on <c>noKiteTank</c> units (Lucifer / Human Mutant) and wall-pinned LocalAssist Hold units.
        /// </summary>
        internal static void ApplyV9AtomicSlotMasks(
            AdjutantSquad sq,
            int unitIdx,
            float unitRange,
            bool noKiteTank,
            float minEnemyDist,
            bool nearWallHold,
            float[] etBuf,
            bool[] emBuf,
            PointF[] topEnemyXyBuf,
            float[] logits,
            int lgOff)
        {
            // 1. FocusEnemy slots (5..20): fog-honest watched check + DoomVillage quiet guard + player leash/sector guard
            bool hasHoldLeash = sq.Mode == AdjutantSquadMode.LocalAssist && sq.HasLocalAnchor && sq.LocalAnchorIsHold;
            bool hasCustomSector = sq.Mode == AdjutantSquadMode.SemiAuto && sq.HasCustomSector;
            float maxLeashFocusR = hasHoldLeash
                ? (6.0f + unitRange - 0.5f)
                : (hasCustomSector ? (sq.SectorRadius + unitRange - 0.5f) : float.MaxValue);
            PointF leashCenter = hasHoldLeash ? sq.LocalAnchor : sq.SectorCenter;

            int eBase = unitIdx * TacticalMicroPolicyNet.KEnemy;
            for (int sl = 0; sl < TacticalMicroPolicyNet.KEnemy; sl++)
            {
                int maskIdx = eBase + sl;
                int eOff = maskIdx * TacticalMicroPolicyNet.EnemyFeatDim;
                if (!emBuf[maskIdx] || etBuf[eOff + 6] <= 0.5f)
                {
                    // Fog-honest TAB physics: unwatched gray-fog enemies cannot be entity-locked!
                    logits[lgOff + TacticalMicroPolicyNet.CmdFocusEnemy0 + sl] = -1e9f;
                    continue;
                }

                // LocalAssist stays strictly on local slots 0..7 (never pulls across the map for slots 8..15)
                if (sq.Mode == AdjutantSquadMode.LocalAssist && sl >= 8)
                {
                    logits[lgOff + TacticalMicroPolicyNet.CmdFocusEnemy0 + sl] = -1e9f;
                    continue;
                }

                // Never entity-lock an unprovoked sleeping DoomVillage in quiet discipline!
                bool isSleepingNest = Math.Abs(etBuf[eOff + 3] - 1.0f) < 0.02f && etBuf[eOff + 5] <= 0.5f;
                if (!sq.WeaponsFree && isSleepingNest)
                {
                    logits[lgOff + TacticalMicroPolicyNet.CmdFocusEnemy0 + sl] = -1e9f;
                    continue;
                }

                if (hasHoldLeash || hasCustomSector)
                {
                    PointF ep = topEnemyXyBuf[maskIdx];
                    if (Hypot(ep.X - leashCenter.X, ep.Y - leashCenter.Y) > maxLeashFocusR)
                        logits[lgOff + TacticalMicroPolicyNet.CmdFocusEnemy0 + sl] = -1e9f;
                }
            }

            // 2. LocalAssist near-wall Hold: hold position behind walls instead of stepping out or chasing
            if (sq.Mode == AdjutantSquadMode.LocalAssist && nearWallHold)
            {
                logits[lgOff + TacticalMicroPolicyNet.CmdMoveTo] = -1e9f;
                for (int sl = 0; sl < TacticalMicroPolicyNet.KEnemy; sl++)
                    logits[lgOff + TacticalMicroPolicyNet.CmdFocusEnemy0 + sl] = -1e9f;
                if (minEnemyDist > unitRange)
                    logits[lgOff + TacticalMicroPolicyNet.CmdAttackMove] = -1e9f;
            }

            // 3. Lucifer & Human Mutant anti-kite exemption: hold frontline instead of kiting back past Snipers!
            if (noKiteTank)
            {
                logits[lgOff + TacticalMicroPolicyNet.CmdMoveTo] = -1e9f;
            }
        }

        private static PointF ClampTargetWithGuardrails(
            AdjutantSquad sq,
            in UnitObsItem u,
            PointF target,
            int nCells,
            int[] exploredArr,
            List<PointF> doomBuildings,
            IReadOnlyList<SolidBldgObstacle> solidObstacles = null)
        {
            return ClampTargetWithGuardrailsCore(
                sq,
                new PointF(u.X, u.Y),
                target,
                nCells,
                exploredArr,
                doomBuildings,
                solidObstacles);
        }

        /// <summary>
        /// Clamps a neural target coordinate against player-configured guardrails (LocalAssist Hold leash,
        /// SemiAuto custom sector radius, DoomVillage safety exclusion, unexplored black-fog ray truncation,
        /// and solid-building nudge). Preserves the intended travel ray direction and NEVER reverses a
        /// long-ray move/attack-move back toward CommandCenter when its endpoint overshoots into black fog.
        /// </summary>
        internal static PointF ClampTargetWithGuardrailsCore(
            AdjutantSquad sq,
            PointF unitPos,
            PointF target,
            int nCells,
            int[] exploredArr,
            IReadOnlyList<PointF> doomBuildings,
            IReadOnlyList<SolidBldgObstacle> solidObstacles = null)
        {
            float tx = Clamp(target.X, 4f, nCells - 4f);
            float ty = Clamp(target.Y, 4f, nCells - 4f);

            // 1. LocalAssist Hold 6-cell hard leash
            if (sq != null && sq.Mode == AdjutantSquadMode.LocalAssist && sq.HasLocalAnchor && sq.LocalAnchorIsHold)
            {
                float dx = tx - sq.LocalAnchor.X;
                float dy = ty - sq.LocalAnchor.Y;
                float d = (float)Math.Sqrt(dx * dx + dy * dy);
                if (d > 6.0f)
                {
                    tx = sq.LocalAnchor.X + dx / d * 6.0f;
                    ty = sq.LocalAnchor.Y + dy / d * 6.0f;
                }
            }

            // 2. SemiAuto custom circular defense sector clamp (12..36 cells)
            if (sq != null && sq.Mode == AdjutantSquadMode.SemiAuto && sq.HasCustomSector)
            {
                float dx = tx - sq.SectorCenter.X;
                float dy = ty - sq.SectorCenter.Y;
                float d = (float)Math.Sqrt(dx * dx + dy * dy);
                if (d > sq.SectorRadius)
                {
                    tx = sq.SectorCenter.X + dx / d * sq.SectorRadius;
                    ty = sq.SectorCenter.Y + dy / d * sq.SectorRadius;
                }
            }

            // 3. Doom Village 13-cell safety exclusion in SemiAuto (or noise-controlled LocalAssist)
            //    When a long ray overshoots past a DoomVillage onto its far side, push back onto the unit's near side.
            if (sq != null && (sq.Mode == AdjutantSquadMode.SemiAuto || !sq.WeaponsFree)
                && doomBuildings != null && doomBuildings.Count > 0)
            {
                for (int i = 0; i < doomBuildings.Count; i++)
                {
                    PointF dv = doomBuildings[i];
                    float dx = tx - dv.X;
                    float dy = ty - dv.Y;
                    float d2 = dx * dx + dy * dy;
                    if (d2 < 169f)
                    {
                        float uxDv = unitPos.X - dv.X;
                        float uyDv = unitPos.Y - dv.Y;
                        if (dx * uxDv + dy * uyDv < 0f && (uxDv * uxDv + uyDv * uyDv) > 0.25f)
                        {
                            dx = uxDv;
                            dy = uyDv;
                            d2 = dx * dx + dy * dy;
                        }
                        float d = Math.Max(0.5f, (float)Math.Sqrt(d2));
                        tx = dv.X + dx / d * 13.5f;
                        ty = dv.Y + dy / d * 13.5f;
                    }
                }
            }

            // 4. Unexplored black-fog ray truncation: walk forward along (unitPos -> target)
            //    and stop at the furthest explored cell before black fog (never pull back toward CC!).
            PointF clamped = ClampTargetToExploredRay(
                unitPos,
                new PointF(Clamp(tx, 4f, nCells - 4f), Clamp(ty, 4f, nCells - 4f)),
                nCells,
                exploredArr);

            clamped = new PointF(Clamp(clamped.X, 4f, nCells - 4f), Clamp(clamped.Y, 4f, nCells - 4f));
            return NudgeOffSolidBuilding(clamped, unitPos, nCells, solidObstacles);
        }

        internal static PointF ClampTargetToExploredRay(
            PointF unitPos,
            PointF target,
            int nCells,
            int[] exploredArr)
        {
            const int UnexploredArgb = -16777216;
            if (exploredArr == null || nCells <= 0)
                return target;

            int endX = Math.Max(0, Math.Min(nCells - 1, (int)Math.Round(target.X)));
            int endY = Math.Max(0, Math.Min(nCells - 1, (int)Math.Round(target.Y)));
            int endIdx = endY * nCells + endX;
            if (endIdx >= 0 && endIdx < exploredArr.Length && exploredArr[endIdx] != UnexploredArgb)
                return target;

            float dx = target.X - unitPos.X;
            float dy = target.Y - unitPos.Y;
            float dist = Hypot(dx, dy);
            if (dist < 0.25f)
                return unitPos;

            float invD = 1f / dist;
            float uxDir = dx * invD;
            float uyDir = dy * invD;
            const float Step = 0.5f;
            int steps = (int)Math.Floor(dist / Step);

            PointF lastExplored = unitPos;
            bool foundForward = false;
            for (int s = 1; s <= steps; s++)
            {
                float d = s * Step;
                float px = unitPos.X + uxDir * d;
                float py = unitPos.Y + uyDir * d;
                int ix = Math.Max(0, Math.Min(nCells - 1, (int)Math.Round(px)));
                int iy = Math.Max(0, Math.Min(nCells - 1, (int)Math.Round(py)));
                int cIdx = iy * nCells + ix;
                if (cIdx < 0 || cIdx >= exploredArr.Length || exploredArr[cIdx] == UnexploredArgb)
                    break;

                lastExplored = new PointF(px, py);
                foundForward = true;
            }

            return foundForward ? lastExplored : unitPos;
        }

        private static void FillEnemyToken(
            int unitIdx,
            int slot,
            int enemyIdx,
            in UnitObsItem u,
            List<EnemyObsItem> enemies,
            List<UnitObsItem> units,
            HashSet<ulong> playerBuildingIds)
        {
            EnemyObsItem eo = enemies[enemyIdx];
            float rx = eo.X - u.X;
            float ry = eo.Y - u.Y;
            float ed = Hypot(rx, ry);

            int alliesCloser = 0;
            float thresh = ed - 0.75f;
            if (thresh > 0f)
            {
                float thresh2 = thresh * thresh;
                for (int ai = 0; ai < units.Count; ai++)
                {
                    if (ai == unitIdx) continue;
                    float dx = eo.X - units[ai].X;
                    float dy = eo.Y - units[ai].Y;
                    if (dx * dx + dy * dy < thresh2) alliesCloser++;
                }
            }

            WriteEnemyToken(
                unitIdx,
                slot,
                in eo,
                new PointF(u.X, u.Y),
                u.Id,
                alliesCloser,
                playerBuildingIds,
                _etBuf,
                _emBuf,
                _topEnemyXyBuf,
                _topEnemyIdBuf);
        }

        /// <summary>
        /// Writes a single 14-dimensional Micro v6 enemy token into flat inference buffers:
        /// ch0..11 spatial/type/HP/awake/watched/rank/vel/bldgDist/alliesCloser,
        /// ch12 = is_targeting_me (1.0 iff watched &amp; TargetEntityId == unitId),
        /// ch13 = is_targeting_bldg (1.0 iff watched &amp; TargetEntityId in playerBuildingIds).
        /// </summary>
        internal static void WriteEnemyToken(
            int unitIdx,
            int slot,
            in EnemyObsItem eo,
            PointF unitPos,
            ulong unitId,
            int alliesCloser,
            HashSet<ulong> playerBuildingIds,
            float[] etBuf,
            bool[] emBuf,
            PointF[] topEnemyXyBuf,
            ulong[] topEnemyIdBuf)
        {
            int maskIdx = unitIdx * TacticalMicroPolicyNet.KEnemy + slot;
            emBuf[maskIdx] = true;
            topEnemyXyBuf[maskIdx] = new PointF(eo.X, eo.Y);
            topEnemyIdBuf[maskIdx] = eo.Id;

            float rx = eo.X - unitPos.X;
            float ry = eo.Y - unitPos.Y;
            float ed = Hypot(rx, ry);

            int off = maskIdx * TacticalMicroPolicyNet.EnemyFeatDim;
            etBuf[off + 0] = Clamp(rx / 24f, -1.5f, 1.5f);
            etBuf[off + 1] = Clamp(ry / 24f, -1.5f, 1.5f);
            etBuf[off + 2] = Clamp(ed / 24f, 0f, 1.5f);
            etBuf[off + 3] = eo.EType / 7f;
            etBuf[off + 4] = eo.HpRatio;
            etBuf[off + 5] = eo.Awake ? 1.0f : 0.0f;
            etBuf[off + 6] = eo.Watched;
            etBuf[off + 7] = EnemyPriorityRank[eo.EType] / 10f;
            etBuf[off + 8] = Clamp(eo.Vx / 5f, -1.5f, 1.5f);
            etBuf[off + 9] = Clamp(eo.Vy / 5f, -1.5f, 1.5f);
            etBuf[off + 10] = Clamp(eo.MinBldgDist / 20f, 0f, 1.5f);
            etBuf[off + 11] = Clamp(alliesCloser / 4f, 0f, 1.5f);

            // Micro v6 fog-honest aggro-target channels (strictly 0 in gray fog!)
            bool watchedWithTarget = eo.Watched > 0.5f && eo.TargetEntityId != 0UL;
            etBuf[off + 12] = (watchedWithTarget && eo.TargetEntityId == unitId) ? 1.0f : 0.0f;
            etBuf[off + 13] = (watchedWithTarget && playerBuildingIds != null && playerBuildingIds.Contains(eo.TargetEntityId)) ? 1.0f : 0.0f;
        }

        private static bool IsCellPassableLive(
            DXGridLayerEnum<ZXMapLayerTerrainType> terrain,
            DXGridLayerEnum<ZXMapLayerObjectType> objects,
            int nCells,
            int x,
            int y)
        {
            if (x < 2 || y < 2 || x >= nCells - 2 || y >= nCells - 2) return false;
            if (terrain != null)
            {
                var t = terrain[x, y];
                if (t == ZXMapLayerTerrainType.Water || t == ZXMapLayerTerrainType.Abyss
                    || t == ZXMapLayerTerrainType.Sky || t == ZXMapLayerTerrainType.None)
                    return false;
            }
            if (objects != null)
            {
                var o = objects[x, y];
                if (o != ZXMapLayerObjectType.None)
                    return false;
            }
            return true;
        }

        private static float ReadEntityMaxHp(DXEntity e, int curHp, float fallbackMaxHp)
        {
            try
            {
                object lifeObj = GameBridge.GetLifeObject(e);
                if (lifeObj != null)
                {
                    if (_fastGetLifeDamage != null)
                    {
                        int dmgFast = Math.Max(0, _fastGetLifeDamage(lifeObj));
                        if (curHp + dmgFast > 0)
                            return curHp + dmgFast;
                        return fallbackMaxHp;
                    }

                    if (_pLifeDamage == null)
                        _pLifeDamage = lifeObj.GetType().GetProperty("Damage", BindingFlags.Public | BindingFlags.Instance);
                    if (!_fastLifeDamageTried && _pLifeDamage != null)
                    {
                        _fastLifeDamageTried = true;
                        try
                        {
                            MethodInfo getter = _pLifeDamage.GetGetMethod(true);
                            if (getter != null && _pLifeDamage.PropertyType == typeof(int) && _pLifeDamage.DeclaringType != null)
                            {
                                var dm = new System.Reflection.Emit.DynamicMethod(
                                    "TABCoop_AdjGetLifeDamage",
                                    typeof(int),
                                    new[] { typeof(object) },
                                    typeof(TacticalAdjutantManager).Module,
                                    skipVisibility: true);
                                var il = dm.GetILGenerator();
                                il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
                                il.Emit(System.Reflection.Emit.OpCodes.Castclass, _pLifeDamage.DeclaringType);
                                il.Emit(getter.IsVirtual ? System.Reflection.Emit.OpCodes.Callvirt : System.Reflection.Emit.OpCodes.Call, getter);
                                il.Emit(System.Reflection.Emit.OpCodes.Ret);
                                _fastGetLifeDamage = (Func<object, int>)dm.CreateDelegate(typeof(Func<object, int>));
                            }
                        }
                        catch { _fastGetLifeDamage = null; }
                    }
                    if (_pLifeDamage != null)
                    {
                        int dmg = Math.Max(0, _fastGetLifeDamage != null ? _fastGetLifeDamage(lifeObj) : Convert.ToInt32(_pLifeDamage.GetValue(lifeObj)));
                        if (curHp + dmg > 0)
                            return curHp + dmg;
                    }
                }
            }
            catch { }
            return fallbackMaxHp;
        }

        private static void ClassifyFriendlyUnit(
            string typeName,
            bool isVeteran,
            out int unitTypeIdx,
            out int unitTypeIdx6,
            out bool noKiteTank,
            out float speedCellsPerSec,
            out float exactRange,
            out float fallbackMaxHp,
            out float windupSec,
            out float cooldownSec,
            out float shotActivity)
        {
            noKiteTank = false;
            if (string.Equals(typeName, "Ranger", StringComparison.Ordinal))
            {
                unitTypeIdx = 0;
                unitTypeIdx6 = 0;
                speedCellsPerSec = 4.00f;
                exactRange = isVeteran ? 6.5f : 6.0f;
                fallbackMaxHp = 60f;
                windupSec = isVeteran ? 0.10f : 0.20f;
                cooldownSec = isVeteran ? 0.40f : 0.80f;
                shotActivity = 1.0f;
                return;
            }
            if (string.Equals(typeName, "SoldierRegular", StringComparison.Ordinal))
            {
                unitTypeIdx = 1;
                unitTypeIdx6 = 1;
                speedCellsPerSec = 2.40f;
                exactRange = isVeteran ? 5.5f : 5.0f;
                fallbackMaxHp = 120f;
                windupSec = isVeteran ? 0.16f : 0.20f;
                cooldownSec = isVeteran ? 0.24f : 0.30f;
                shotActivity = 3.0f;
                return;
            }
            if (string.Equals(typeName, "Sniper", StringComparison.Ordinal))
            {
                unitTypeIdx = 2;
                unitTypeIdx6 = 2;
                speedCellsPerSec = 1.80f;
                exactRange = 8.0f;
                fallbackMaxHp = 150f;
                windupSec = isVeteran ? 0.83f : 1.66f;
                cooldownSec = isVeteran ? 0.27f : 0.54f;
                shotActivity = 10.0f;
                return;
            }
            if (string.Equals(typeName, "Lucifer", StringComparison.Ordinal))
            {
                unitTypeIdx = 3;
                unitTypeIdx6 = 4;
                noKiteTank = true;
                speedCellsPerSec = 1.80f;
                exactRange = 3.5f;
                fallbackMaxHp = 500f;
                windupSec = 0.05f;
                cooldownSec = 0.45f;
                shotActivity = 10.0f;
                return;
            }
            if (typeName.IndexOf("Mutant", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                unitTypeIdx = 3;
                unitTypeIdx6 = 4;
                noKiteTank = true;
                speedCellsPerSec = 4.00f;
                exactRange = 2.0f;
                fallbackMaxHp = 800f;
                windupSec = 0.15f;
                cooldownSec = 0.35f;
                shotActivity = 15.0f;
                return;
            }
            if (string.Equals(typeName, "Titan", StringComparison.Ordinal))
            {
                unitTypeIdx = 3;
                unitTypeIdx6 = 5;
                speedCellsPerSec = 3.00f;
                exactRange = 9.0f;
                fallbackMaxHp = 800f;
                windupSec = 0.08f;
                cooldownSec = 0.12f;
                shotActivity = 20.0f;
                return;
            }
            if (string.Equals(typeName, "Thanatos", StringComparison.Ordinal))
            {
                unitTypeIdx = 3;
                unitTypeIdx6 = 3;
                speedCellsPerSec = 1.80f;
                exactRange = 10.0f;
                fallbackMaxHp = 250f;
                windupSec = 2.46f;
                cooldownSec = 0.54f;
                shotActivity = 500.0f;
                return;
            }
            unitTypeIdx = 1;
            unitTypeIdx6 = 1;
            speedCellsPerSec = 2.40f;
            exactRange = 5.0f;
            fallbackMaxHp = 120f;
            windupSec = 0.20f;
            cooldownSec = 0.30f;
            shotActivity = 3.0f;
        }

        private static bool CanIssueUnitCmd(ulong uid, byte kind, float tx, float ty, long nowMs, long cooldownMs, float goalTol)
        {
            if (!_unitLastOrder.TryGetValue(uid, out var prev))
                return true;
            long elapsed = nowMs - prev.GameMs;
            if (elapsed < 0L)
                return true;
            if (prev.Kind == kind)
            {
                float d = Hypot(tx - prev.X, ty - prev.Y);
                if (d <= goalTol && elapsed < cooldownMs * 2)
                    return false;
                if (elapsed < cooldownMs)
                    return false;
            }
            else if (elapsed < 350L)
            {
                return false;
            }
            return true;
        }

        private static void RecordIssuedOrder(ulong uid, byte kind, float tx, float ty, long nowMs)
        {
            _unitLastOrder[uid] = new LastIssuedOrder
            {
                Kind = kind,
                X = tx,
                Y = ty,
                GameMs = nowMs
            };
        }

        private static void RecordIssuedOrderWithStuckMonitor(ulong uid, byte kind, float tx, float ty, long nowMs)
        {
            RecordIssuedOrder(uid, kind, tx, ty, nowMs);
            if (_unitPrevPos.TryGetValue(uid, out PointF curPos))
            {
                _unitStuckMonitor[uid] = new StuckMonitorState
                {
                    StartPos = curPos,
                    TargetPos = new PointF(tx, ty),
                    StartedGameMs = nowMs,
                    OrderKind = kind
                };
            }
        }

        private static void AddToSpatialBatch(Dictionary<int, (PointF Target, List<ulong> Ids)> map, PointF pt, ulong uid)
        {
            // Micro v9b precision 0.5-cell coordinate spatial batching (never coarsened to 3x3!)
            int bx = ((int)Math.Round(pt.X * 2f)) & 0xFFFF;
            int by = ((int)Math.Round(pt.Y * 2f)) & 0xFFFF;
            int key = (bx << 16) | by;
            if (!map.TryGetValue(key, out var entry))
            {
                entry = (new PointF((float)Math.Round(pt.X, 2), (float)Math.Round(pt.Y, 2)), new List<ulong>(4));
                map[key] = entry;
            }
            entry.Ids.Add(uid);
        }

        private static void DispatchGroupMove(ulong[] sortedUnitIds, PointF pos)
        {
            if (sortedUnitIds == null || sortedUnitIds.Length == 0 || _cmdIdTravel == 0) return;
            var cmd = new NetCommand
            {
                Type = NetCommandType.GroupMoveOrPatrol,
                PlayerId = CommandInterceptor.LocalPlayerId,
                TargetSimTick = DXGame.Current?.IAIterationInt ?? 0,
                CommandId = _cmdIdTravel,
                ExecutorEntityIds = sortedUnitIds,
                TargetPosition = new PointF((float)Math.Round(pos.X, 2), (float)Math.Round(pos.Y, 2)),
                IsShiftQueued = false
            };
            IsAdjutantDispatching = true;
            try
            {
                CommandInterceptor.Dispatch(cmd);
            }
            finally
            {
                IsAdjutantDispatching = false;
            }
        }

        private static void DispatchGroupAttack(ulong[] sortedUnitIds, PointF pos)
        {
            if (sortedUnitIds == null || sortedUnitIds.Length == 0 || _cmdIdAttack == 0) return;
            var cmd = new NetCommand
            {
                Type = NetCommandType.GroupMoveOrPatrol,
                PlayerId = CommandInterceptor.LocalPlayerId,
                TargetSimTick = DXGame.Current?.IAIterationInt ?? 0,
                CommandId = _cmdIdAttack,
                ExecutorEntityIds = sortedUnitIds,
                TargetPosition = new PointF((float)Math.Round(pos.X, 2), (float)Math.Round(pos.Y, 2)),
                IsShiftQueued = false
            };
            IsAdjutantDispatching = true;
            try
            {
                CommandInterceptor.Dispatch(cmd);
            }
            finally
            {
                IsAdjutantDispatching = false;
            }
        }

        private static void DispatchFocusAttack(ulong[] sortedUnitIds, ulong targetEntityId, PointF pos)
        {
            if (sortedUnitIds == null || sortedUnitIds.Length == 0 || _cmdIdAttack == 0 || targetEntityId == 0UL) return;
            var cmd = new NetCommand
            {
                Type = NetCommandType.ExecuteCommand,
                PlayerId = CommandInterceptor.LocalPlayerId,
                TargetSimTick = DXGame.Current?.IAIterationInt ?? 0,
                CommandId = _cmdIdAttack,
                ExecutorEntityIds = sortedUnitIds,
                TargetEntityId = targetEntityId,
                TargetPosition = new PointF((float)Math.Round(pos.X, 2), (float)Math.Round(pos.Y, 2)),
                IsShiftQueued = false
            };
            IsAdjutantDispatching = true;
            try
            {
                CommandInterceptor.Dispatch(cmd);
            }
            finally
            {
                IsAdjutantDispatching = false;
            }
        }

        private static void DispatchSimpleOrder(int commandId, ulong[] sortedUnitIds, PointF pos)
        {
            if (sortedUnitIds == null || sortedUnitIds.Length == 0 || commandId == 0) return;
            var cmd = new NetCommand
            {
                Type = NetCommandType.ExecuteCommand,
                PlayerId = CommandInterceptor.LocalPlayerId,
                TargetSimTick = DXGame.Current?.IAIterationInt ?? 0,
                CommandId = commandId,
                ExecutorEntityIds = sortedUnitIds,
                TargetPosition = pos == PointF.Empty ? PointF.Empty : new PointF((float)Math.Round(pos.X, 2), (float)Math.Round(pos.Y, 2)),
                IsShiftQueued = false
            };
            IsAdjutantDispatching = true;
            try
            {
                CommandInterceptor.Dispatch(cmd);
            }
            finally
            {
                IsAdjutantDispatching = false;
            }
        }

        private static void EnsureBufferCapacity(int n, int sfDim)
        {
            int curCap = _etBuf.Length / (TacticalMicroPolicyNet.KEnemy * TacticalMicroPolicyNet.EnemyFeatDim);
            bool needSf = _sfBuf.Length < n * sfDim;
            if (n <= curCap && !needSf) return;
            int nextCap = Math.Max(n, Math.Max(curCap * 2, 16));
            _sfBuf = new float[nextCap * Math.Max(sfDim, TacticalMicroPolicyNet.SelfFeatDim55)];
            _etBuf = new float[nextCap * TacticalMicroPolicyNet.KEnemy * TacticalMicroPolicyNet.EnemyFeatDim];
            _emBuf = new bool[nextCap * TacticalMicroPolicyNet.KEnemy];
            _atBuf = new float[nextCap * TacticalMicroPolicyNet.KAlly * TacticalMicroPolicyNet.AllyFeatDim];
            _amBuf = new bool[nextCap * TacticalMicroPolicyNet.KAlly];
            _btBuf = new float[nextCap * TacticalMicroPolicyNet.KBldg * TacticalMicroPolicyNet.BldgFeatDim];
            _bmBuf = new bool[nextCap * TacticalMicroPolicyNet.KBldg];
            _topEnemyXyBuf = new PointF[nextCap * TacticalMicroPolicyNet.KEnemy];
            _topEnemyIdBuf = new ulong[nextCap * TacticalMicroPolicyNet.KEnemy];
            _logitsBuf = new float[nextCap * TacticalMicroPolicyNet.NumCommands];
        }

        private static float Hypot(float dx, float dy) => (float)Math.Sqrt(dx * dx + dy * dy);

        private static float Clamp(float v, float lo, float hi) => v < lo ? lo : (v > hi ? hi : v);
    }
}
