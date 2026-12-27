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

        // Per-squad rolling sector watch timestamps & cached natural chokes (local UI/micro state only)
        internal readonly long[] SectorLastWatchedGameMs = new long[TacticalMicroPolicyNet.KBldg];
        internal List<NaturalChokePoint> CachedChokes = new List<NaturalChokePoint>();
        internal long LastChokeScanGameMs = -100000L;
        internal PointF LastChokeOrigin;

        public string GetDisplayName()
        {
            if (!string.IsNullOrEmpty(CustomLabel))
                return $"#{Id} {CustomLabel}";
            return Loc.F("adj.squad_default_name", Id);
        }
    }

    /// <summary>
    /// Client-local Tactical Adjutant squad &amp; neural combat micro-operation controller (Micro v4 SO(2))
    /// supporting Singleplayer, Co-op Archon, and Co-op Multi-Faction modes.
    ///
    /// Architecture &amp; Iron-Law Compliance:
    /// - Strictly local UI/observation state (never touches synced RNG or DXGuid counters).
    /// - Indexed O(1)-fog-gated entity queries via EntitiesOfType(TypeStructure / TypeHuman / TypeZombie)
    ///   with lock-free Type caches so large maps never scan 40k-100k static trees/rocks.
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

        // Micro v4 8-class enemy aggro WatchRange & priority rank matching micro_sandbox.py ENEMY_SPECS (0..7):
        // 0=Walker, 1=Runner, 2=Chubby, 3=Venom, 4=Harpy, 5=Mutant, 6=Giant (deaf), 7=DoomVillage (immobile)
        private static readonly float[] EnemyAggroRange = { 5.0f, 6.0f, 5.0f, 8.0f, 9.0f, 12.0f, 10.0f, 8.0f };
        private static readonly float[] EnemyPriorityRank = { 1.0f, 2.0f, 5.0f, 6.0f, 7.0f, 9.0f, 10.0f, 8.0f };

        private static readonly float[] Dir8Cos = new float[8];
        private static readonly float[] Dir8Sin = new float[8];
        private static readonly float[] RayDists = { 2.5f, 5.5f, 9.0f };
        private static readonly float[] FogRayDists = { 6.0f, 10.5f, 15.0f };

        private static readonly ConcurrentDictionary<Type, string> CachedTypeNames = new ConcurrentDictionary<Type, string>();
        private static readonly ConcurrentDictionary<Type, int> CachedZombieEType = new ConcurrentDictionary<Type, int>();

        private static readonly HashSet<string> UrgentHitBuildingTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "CommandCenter",
            "TentHouse",
            "CottageHouse",
            "StoneHouse"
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

        static TacticalAdjutantManager()
        {
            for (int i = 0; i < 8; i++)
            {
                double ang = i * (Math.PI / 4.0);
                Dir8Cos[i] = (float)Math.Cos(ang);
                Dir8Sin[i] = (float)Math.Sin(ang);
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
        private static readonly Dictionary<ulong, int> _prevBuildingHp = new Dictionary<ulong, int>();
        private static readonly Dictionary<ulong, float> _buildingUnderAttack = new Dictionary<ulong, float>();
        private static readonly Dictionary<ulong, EnemyTrackState> _prevEnemyPos = new Dictionary<ulong, EnemyTrackState>();
        private static readonly Dictionary<ulong, RememberedHazardState> _rememberedHazards = new Dictionary<ulong, RememberedHazardState>();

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
            public int UnitTypeIdx; // 0=Ranger, 1=Soldier, 2=Sniper, 3=Heavy
            public bool NoKiteTank; // Lucifer / human Mutant
            public float HpRatio;
            public float Speed;
            public float Range;
            public float WindupReq;
            public float CooldownReq;
            public float Prio;
            public float Noise;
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

        internal struct SectorBuildingCandidate
        {
            public float DistOrigin;
            public BldgObsItem Bldg;
            public float MinMobileEd;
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
        private static float[] _sfBuf = new float[16 * TacticalMicroPolicyNet.SelfFeatDim];
        private static float[] _etBuf = new float[16 * TacticalMicroPolicyNet.KEnemy * TacticalMicroPolicyNet.EnemyFeatDim];
        private static bool[] _emBuf = new bool[16 * TacticalMicroPolicyNet.KEnemy];
        private static float[] _atBuf = new float[16 * TacticalMicroPolicyNet.KAlly * TacticalMicroPolicyNet.AllyFeatDim];
        private static bool[] _amBuf = new bool[16 * TacticalMicroPolicyNet.KAlly];
        private static float[] _btBuf = new float[16 * TacticalMicroPolicyNet.KBldg * TacticalMicroPolicyNet.BldgFeatDim];
        private static bool[] _bmBuf = new bool[16 * TacticalMicroPolicyNet.KBldg];
        private static PointF[] _topEnemyXyBuf = new PointF[16 * TacticalMicroPolicyNet.KEnemy];
        private static ulong[] _topEnemyIdBuf = new ulong[16 * TacticalMicroPolicyNet.KEnemy];
        private static float[] _logitsBuf = new float[16 * TacticalMicroPolicyNet.NumMicroActions];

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
            _prevBuildingHp.Clear();
            _buildingUnderAttack.Clear();
            _prevEnemyPos.Clear();
            _rememberedHazards.Clear();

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
            sq.LastChokeScanGameMs = -100000L;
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
            sq.LastChokeScanGameMs = -100000L;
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
            sq.LastChokeScanGameMs = -100000L;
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
                sq.LastChokeScanGameMs = -100000L;
                return;
            }
            if (sq.SectorRadius < 18f) sq.SectorRadius = 22f;
            else if (sq.SectorRadius < 28f) sq.SectorRadius = 32f;
            else sq.SectorRadius = 14f;
            sq.LastChokeScanGameMs = -100000L;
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
                for (int i = 0; i < _squads.Count; i++)
                {
                    if (_squads[i].SilenceRetreating)
                        _squads[i].SilenceRetreatStartedGameMs = nowGameMs;
                    _squads[i].LastChokeScanGameMs = -100000L;
                    Array.Clear(_squads[i].SectorLastWatchedGameMs, 0, _squads[i].SectorLastWatchedGameMs.Length);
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
            DXEntity primaryCc = null;
            float noiseMul;

            bool fullReveal = GameBridge.IsFullMapRevealed();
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

                // Decay building damage reflex map aligned to micro_sandbox.py 0.25s half-life
                float decayFactor = (float)Math.Pow(0.5, Math.Min(Math.Max(0.05, dtSec) / 0.25, 6.0));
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
                var observedHazardIds = new HashSet<ulong>();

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
                                        HpRatio = Clamp(bhp / Math.Max(1f, maxHp), 0f, 1f),
                                        UnderAtk = 0f,
                                        KindCode = -1.0f
                                    });
                                }
                                continue;
                            }

                            float kindCode = ((tn == "Ballista" || tn == "ShockingTower" || tn == "Executor") && GameBridge.IsEntityEnabled(e))
                                ? 0.5f
                                : 0.0f;
                            _buildingUnderAttack.TryGetValue(e.ID, out float ua);
                            ownBuildings.Add(new BldgObsItem
                            {
                                Id = e.ID,
                                TypeName = tn,
                                X = e.Position.X,
                                Y = e.Position.Y,
                                HpRatio = Clamp(bhp / Math.Max(1f, maxHp), 0f, 1f),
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
                        if (!isExplored) continue;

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
                        if (!isExplored) continue;

                        bool isWatched = fullReveal || (visibleArr != null && cellIdx >= 0 && cellIdx < visibleArr.Length && visibleArr[cellIdx] != ShadowUnwatchedArgb);
                        if (!isWatched)
                        {
                            // Strictly zero live gray-fog position tracking! Only previously spotted Mutant/Giant
                            // stay remembered at their FROZEN last-watched coordinates until that cell is re-watched.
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
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }

            PointF defaultHome = primaryCc != null ? primaryCc.Position : new PointF(nCells * 0.5f, nCells * 0.5f);
            float ccHpRatio = primaryCc != null ? Clamp(GameBridge.GetLifeValue(primaryCc) / 5000f, 0f, 1f) : 1.0f;
            float ccUnderAtk = primaryCc != null && _buildingUnderAttack.TryGetValue(primaryCc.ID, out float cua) ? cua : 0f;

            // Evaluate each active squad independently so per-squad mode, noise discipline, and custom sector radius never bleed!
            TacticalMicroPolicyNet policy = TacticalMicroPolicyNet.Default;
            for (int s = 0; s < _squads.Count; s++)
            {
                AdjutantSquad sq = _squads[s];
                if (sq.Mode == AdjutantSquadMode.Paused || sq.UnitIds.Count == 0)
                    continue;

                EvaluateAndDispatchSquad(
                    sq, policy, game, nCells, nowGameMs, dtSec, noiseMul,
                    defaultHome, ccHpRatio, ccUnderAtk,
                    ownBuildings, ownTraps, ownWalls, solidObstacles, playerBuildingIds, allVisibleEnemies, doomBuildings,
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
            float ccHpRatio,
            float ccUnderAtk,
            List<BldgObsItem> ownBuildings,
            List<BldgObsItem> ownTraps,
            List<PointF> ownWalls,
            List<SolidBldgObstacle> solidObstacles,
            HashSet<ulong> playerBuildingIds,
            List<EnemyObsItem> allVisibleEnemies,
            List<PointF> doomBuildings,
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

                ClassifyFriendlyUnit(
                    GetCachedTypeName(e.GetType()),
                    out int utIdx,
                    out bool noKiteTank,
                    out float unitSpeed,
                    out float exactRange,
                    out float fallbackMaxHp,
                    out float windupReq,
                    out float cdReq);
                float exactMaxHp = ReadEntityMaxHp(e, hp, fallbackMaxHp);
                PointF up = e.Position;
                bool moving = false;
                if (_unitPrevPos.TryGetValue(uid, out PointF prev) && dtSec >= 0.05f)
                {
                    float ddx = up.X - prev.X;
                    float ddy = up.Y - prev.Y;
                    moving = (ddx * ddx + ddy * ddy) > 0.1225f; // > 0.35 cells
                }
                _unitPrevPos[uid] = up;

                float cellNoise = 0f;
                int ax = Math.Max(0, (int)up.X >> 2);
                int ay = Math.Max(0, (int)up.Y >> 2);
                if (activityGrid != null && ax < actW && ay < actH)
                    cellNoise = activityGrid[ax, ay];

                _unitTargetPriority.TryGetValue(uid, out byte prio);
                units.Add(new UnitObsItem
                {
                    Entity = e,
                    Id = uid,
                    X = up.X,
                    Y = up.Y,
                    UnitTypeIdx = utIdx,
                    NoKiteTank = noKiteTank,
                    HpRatio = Clamp(hp / Math.Max(1f, exactMaxHp), 0f, 1f),
                    Speed = unitSpeed,
                    Range = exactRange,
                    WindupReq = windupReq,
                    CooldownReq = cdReq,
                    Prio = prio,
                    Noise = cellNoise,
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

            // Aggregate TrapStakes/TrapBlades within this squad's sector into ONE kill-zone token (kcode = -1.0)
            bool hasTrapToken = false;
            BldgObsItem trapToken = default;
            if (ownTraps != null && ownTraps.Count > 0)
            {
                float tr2 = isCustomSector ? (sq.SectorRadius * sq.SectorRadius) : 625f;
                PointF trRef = isCustomSector ? sq.SectorCenter : squadCentroid;
                int tCnt = 0;
                float tSumX = 0f, tSumY = 0f, tSumHpR = 0f;
                ulong tFirstId = 0UL;
                for (int i = 0; i < ownTraps.Count; i++)
                {
                    BldgObsItem tr = ownTraps[i];
                    if (isCustomSector || sq.Mode == AdjutantSquadMode.LocalAssist)
                    {
                        float dx = tr.X - trRef.X;
                        float dy = tr.Y - trRef.Y;
                        if (dx * dx + dy * dy > tr2) continue;
                    }
                    tCnt++;
                    tSumX += tr.X;
                    tSumY += tr.Y;
                    tSumHpR += tr.HpRatio;
                    if (tFirstId == 0UL) tFirstId = tr.Id;
                }
                if (tCnt > 0)
                {
                    hasTrapToken = true;
                    trapToken = new BldgObsItem
                    {
                        Id = tFirstId,
                        X = tSumX / tCnt,
                        Y = tSumY / tCnt,
                        HpRatio = tSumHpR / tCnt,
                        UnderAtk = 0f,
                        KindCode = -1.0f
                    };
                }
            }

            // Build Micro v4 360-degree Sector-Envelope + Fog-Honest Natural Chokepoint bldg_tokens [8]
            // (Ground pickup token kcode=-0.5 is intentionally omitted so player defense squads never leave posts for crates!)
            PointF[] bPos = new PointF[TacticalMicroPolicyNet.KBldg];
            float[] bHpR = new float[TacticalMicroPolicyNet.KBldg];
            float[] bUAtk = new float[TacticalMicroPolicyNet.KBldg];
            float[] bKindCode = new float[TacticalMicroPolicyNet.KBldg];
            bool[] bMask = new bool[TacticalMicroPolicyNet.KBldg];
            bool[] bSlotIsChoke = new bool[TacticalMicroPolicyNet.KBldg];
            float[] sectorMinEd = new float[TacticalMicroPolicyNet.KBldg];
            for (int b = 0; b < TacticalMicroPolicyNet.KBldg; b++) sectorMinEd[b] = 999f;

            bPos[0] = isCustomSector ? sq.SectorCenter : ccHome;
            bHpR[0] = ccHpRatio;
            bUAtk[0] = scopedCcUAtk;
            bKindCode[0] = 1.0f;
            bMask[0] = true;

            int maxCivil = hasTrapToken ? (TacticalMicroPolicyNet.KBldg - 2) : (TacticalMicroPolicyNet.KBldg - 1);
            var activeTurrets = new List<PointF>(8);
            for (int i = 0; i < scopeBldgs.Count; i++)
            {
                if (scopeBldgs[i].KindCode > 0.25f)
                    activeTurrets.Add(new PointF(scopeBldgs[i].X, scopeBldgs[i].Y));
            }

            int nextSlot = 1;
            if (sq.Mode == AdjutantSquadMode.SemiAuto)
            {
                var secItems = new List<SectorBuildingCandidate>[maxCivil];
                for (int s = 0; s < maxCivil; s++)
                    secItems[s] = new List<SectorBuildingCandidate>(8);

                for (int i = 0; i < scopeBldgs.Count; i++)
                {
                    BldgObsItem b = scopeBldgs[i];
                    double angB = Math.Atan2(b.Y - bPos[0].Y, b.X - bPos[0].X);
                    int sIdx = (int)Math.Floor(((angB + Math.PI) / (2.0 * Math.PI)) * maxCivil) % maxCivil;
                    if (sIdx < 0) sIdx += maxCivil;
                    float dOrig = Hypot(b.X - bPos[0].X, b.Y - bPos[0].Y);
                    float minEdB = 999f;
                    for (int ei = 0; ei < enemies.Count; ei++)
                    {
                        if (enemies[ei].EType == 7) continue;
                        float de = Hypot(b.X - enemies[ei].X, b.Y - enemies[ei].Y);
                        if (de < minEdB) minEdB = de;
                    }
                    secItems[sIdx].Add(new SectorBuildingCandidate
                    {
                        DistOrigin = dOrig,
                        Bldg = b,
                        MinMobileEd = minEdB
                    });
                }

                float[] secOuterR = new float[maxCivil];
                float maxColR = 10f;
                for (int s = 0; s < maxCivil; s++)
                {
                    float mx = 6f;
                    for (int k = 0; k < secItems[s].Count; k++)
                        if (secItems[s][k].DistOrigin > mx) mx = secItems[s][k].DistOrigin;
                    secOuterR[s] = mx;
                    if (mx > maxColR) maxColR = mx;
                }

                // Player Circular Sector Chokepoint Rule:
                // - Small pinpoint circle (R < 15c): player already clicked a specific choke -> NEVER snap outside!
                // - Large custom circle (R >= 15c): only snap explored narrow chokes (width <= 9.0c) within <= R + 3.0c!
                // - Full-base patrol: snap explored chokes (width <= 11.5c) enclosing the colony rim!
                bool allowChokeSnap = !isCustomSector || sq.SectorRadius >= 15.0f;
                NaturalChokePoint?[] snappedChokes = new NaturalChokePoint?[maxCivil];
                if (allowChokeSnap && (layerTerrain != null || layerObjects != null))
                {
                    bool originMoved = Hypot(sq.LastChokeOrigin.X - bPos[0].X, sq.LastChokeOrigin.Y - bPos[0].Y) > 1.5f;
                    if (originMoved || (nowGameMs - sq.LastChokeScanGameMs) >= 4000L)
                    {
                        float scanMaxR = isCustomSector
                            ? Math.Min(40f, sq.SectorRadius + 3.0f)
                            : Math.Min(46f, Math.Max(24f, maxColR + 12f));
                        float scanMaxW = isCustomSector ? 9.0f : 12.0f;
                        float scanMinR = isCustomSector ? 3.5f : 7.5f;

                        sq.CachedChokes = NaturalChokeDetector.ExtractFogHonestNaturalChokes(
                            nCells,
                            bPos[0],
                            (wx, wy) => IsCellExploredFast(fullReveal, exploredArr, nCells, wx, wy, UnexploredArgb),
                            (wx, wy) => !IsCellPassableLive(layerTerrain, layerObjects, nCells, wx, wy),
                            minRadius: scanMinR,
                            maxRadius: scanMaxR,
                            maxChokeWidth: scanMaxW);
                        sq.LastChokeScanGameMs = nowGameMs;
                        sq.LastChokeOrigin = bPos[0];
                    }

                    float[] sortedR = (float[])secOuterR.Clone();
                    Array.Sort(sortedR);
                    float medR = sortedR[sortedR.Length / 2];
                    float maxAnchorR = isCustomSector
                        ? (sq.SectorRadius + 3.0f)
                        : Math.Min(30f, Math.Max(20f, medR + 10f));
                    snappedChokes = NaturalChokeDetector.SnapSectorAnchorsToNaturalChokes(
                        sq.CachedChokes,
                        secOuterR,
                        maxCivil,
                        maxAnchorRadius: maxAnchorR,
                        maxAllowedWidth: isCustomSector ? 9.0f : 11.5f,
                        minAllowedDist: isCustomSector ? 3.5f : 7.5f);
                }

                double secStep = (2.0 * Math.PI) / maxCivil;
                for (int sIdx = 0; sIdx < maxCivil && nextSlot < TacticalMicroPolicyNet.KBldg; sIdx++)
                {
                    var items = secItems[sIdx];
                    NaturalChokePoint? natCh = snappedChokes[sIdx];

                    if (items.Count > 0)
                    {
                        // Micro v4_9 threatened-building anchor override:
                        // When ANY building in this sector is under attack (maxUa >= 0.25) or has a zombie within <= 5.0c,
                        // anchor bPos[slot] directly on THAT threatened building instead of a calm outer Tesla/Quarry!
                        int anchorIdx = SelectSectorAnchorIndex(items, out float minHpR, out float maxUa, out float minEdSec);
                        SectorBuildingCandidate anchor = items[anchorIdx];

                        float minEdNc = 999f;
                        if (natCh.HasValue)
                        {
                            for (int ei = 0; ei < enemies.Count; ei++)
                            {
                                if (enemies[ei].EType == 7) continue;
                                float de = Hypot(natCh.Value.X - enemies[ei].X, natCh.Value.Y - enemies[ei].Y);
                                if (de < minEdNc) minEdNc = de;
                            }
                        }

                        bool useChoke = natCh.HasValue && maxUa < 0.25f && minEdSec > 7.5f && minEdNc > 7.5f && anchor.Bldg.KindCode <= 0.25f;
                        float axO = useChoke ? natCh.Value.X : anchor.Bldg.X;
                        float ayO = useChoke ? natCh.Value.Y : anchor.Bldg.Y;
                        if (useChoke && minEdNc < minEdSec)
                            minEdSec = minEdNc;

                        bool twrCov = anchor.Bldg.KindCode > 0.25f || IsCoveredByTurret(axO, ayO, activeTurrets);
                        bPos[nextSlot] = new PointF(axO, ayO);
                        bHpR[nextSlot] = minHpR;
                        bUAtk[nextSlot] = maxUa;
                        bKindCode[nextSlot] = twrCov ? 0.5f : 0.0f;
                        bMask[nextSlot] = true;
                        bSlotIsChoke[nextSlot] = useChoke;
                        sectorMinEd[nextSlot] = minEdSec;
                        nextSlot++;
                    }
                    else
                    {
                        if (natCh.HasValue)
                        {
                            float cxN = natCh.Value.X, cyN = natCh.Value.Y;
                            float minEdW = 999f;
                            for (int ei = 0; ei < enemies.Count; ei++)
                            {
                                if (enemies[ei].EType == 7) continue;
                                float de = Hypot(cxN - enemies[ei].X, cyN - enemies[ei].Y);
                                if (de < minEdW) minEdW = de;
                            }
                            if (minEdW > 8.0f)
                            {
                                bPos[nextSlot] = new PointF(cxN, cyN);
                                bHpR[nextSlot] = 1.0f;
                                bUAtk[nextSlot] = 0.0f;
                                bKindCode[nextSlot] = IsCoveredByTurret(cxN, cyN, activeTurrets) ? 0.5f : 0.0f;
                                bMask[nextSlot] = true;
                                bSlotIsChoke[nextSlot] = true;
                                sectorMinEd[nextSlot] = minEdW;
                                nextSlot++;
                                continue;
                            }
                        }

                        double cAng = -Math.PI + (sIdx + 0.5) * secStep;
                        float watchR = isCustomSector
                            ? Math.Min(sq.SectorRadius * 0.70f, Math.Max(4.5f, sq.SectorRadius - 3.5f))
                            : 5.8f;
                        float wx = Clamp(bPos[0].X + (float)Math.Cos(cAng) * watchR, 4f, nCells - 4f);
                        float wy = Clamp(bPos[0].Y + (float)Math.Sin(cAng) * watchR, 4f, nCells - 4f);

                        int openCnt = 0;
                        float[] probeRs = isCustomSector ? new[] { watchR * 0.6f, watchR, Math.Min(sq.SectorRadius, watchR + 3f) } : new[] { 5.5f, 8.5f, 11.5f };
                        for (int pr = 0; pr < 3; pr++)
                        {
                            int ixC = (int)Math.Round(bPos[0].X + Math.Cos(cAng) * probeRs[pr]);
                            int iyC = (int)Math.Round(bPos[0].Y + Math.Sin(cAng) * probeRs[pr]);
                            if (IsCellPassableLive(layerTerrain, layerObjects, nCells, ixC, iyC))
                                openCnt++;
                        }
                        if (openCnt >= 2)
                        {
                            float minEdW = 999f;
                            for (int ei = 0; ei < enemies.Count; ei++)
                            {
                                if (enemies[ei].EType == 7) continue;
                                float de = Hypot(wx - enemies[ei].X, wy - enemies[ei].Y);
                                if (de < minEdW) minEdW = de;
                            }
                            bPos[nextSlot] = new PointF(wx, wy);
                            bHpR[nextSlot] = 1.0f;
                            bUAtk[nextSlot] = 0.0f;
                            bKindCode[nextSlot] = IsCoveredByTurret(wx, wy, activeTurrets) ? 0.5f : 0.0f;
                            bMask[nextSlot] = true;
                            bSlotIsChoke[nextSlot] = isCustomSector; // Hold directly on circle watch rim without +4.2c push
                            sectorMinEd[nextSlot] = minEdW;
                            nextSlot++;
                        }
                    }
                }
            }
            else
            {
                // LocalAssist: nearby buildings sorted by threat
                for (int i = 0; i < scopeBldgs.Count && nextSlot < (hasTrapToken ? TacticalMicroPolicyNet.KBldg - 1 : TacticalMicroPolicyNet.KBldg); i++)
                {
                    bPos[nextSlot] = new PointF(scopeBldgs[i].X, scopeBldgs[i].Y);
                    bHpR[nextSlot] = scopeBldgs[i].HpRatio;
                    bUAtk[nextSlot] = scopeBldgs[i].UnderAtk;
                    bKindCode[nextSlot] = scopeBldgs[i].KindCode;
                    bMask[nextSlot] = true;
                    nextSlot++;
                }
            }

            if (hasTrapToken && nextSlot < TacticalMicroPolicyNet.KBldg)
            {
                bPos[nextSlot] = new PointF(trapToken.X, trapToken.Y);
                bHpR[nextSlot] = trapToken.HpRatio;
                bUAtk[nextSlot] = 0f;
                bKindCode[nextSlot] = -1.0f;
                bMask[nextSlot] = true;
                nextSlot++;
            }

            // Compute true enemy proximity against ALL vulnerable structures in THIS squad's scope (zero 8-token blind spot!)
            int mE = enemies.Count;
            float[] bMinED = new float[TacticalMicroPolicyNet.KBldg];
            for (int b = 0; b < TacticalMicroPolicyNet.KBldg; b++) bMinED[b] = 999f;

            int mobileAwakeCount = 0;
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

                float minBD = Hypot(eo.X - bPos[0].X, eo.Y - bPos[0].Y);
                PointF nearBPos = bPos[0];

                for (int b = 0; b < TacticalMicroPolicyNet.KBldg; b++)
                {
                    if (!bMask[b]) continue;
                    float d = Hypot(eo.X - bPos[b].X, eo.Y - bPos[b].Y);
                    if (!isNest && d < bMinED[b]) bMinED[b] = d;
                    if (bKindCode[b] > -0.25f && d < minBD)
                    {
                        minBD = d;
                        nearBPos = bPos[b];
                    }
                }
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
                for (int ui = 0; ui < n; ui++)
                {
                    float d = Hypot(eo.X - units[ui].X, eo.Y - units[ui].Y);
                    if (d < minUD) minUD = d;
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
                    float spd = Hypot(eo.Vx, eo.Vy);
                    float approachSpd = 0f;
                    if (minBD < 900f)
                    {
                        float tbx = nearBPos.X - eo.X;
                        float tby = nearBPos.Y - eo.Y;
                        approachSpd = (eo.Vx * tbx + eo.Vy * tby) / Math.Max(0.5f, minBD);
                    }
                    bool approachingBldg = isWat && minBD <= 16.0f && approachSpd >= 0.10f;
                    float aggro = EnemyAggroRange[eo.EType];
                    eo.Awake = (isWat && spd >= 0.22f)
                            || approachingBldg
                            || eo.HpRatio < 0.99f
                            || (isWat && minUD <= aggro)
                            || (isWat && minBD <= (aggro + 1.5f))
                            || (sq.WeaponsFree && isWat);

                    if (eo.Awake)
                    {
                        mobileAwakeCount++;
                    }
                }
                enemies[ei] = eo;
            }

            if (sq.Mode == AdjutantSquadMode.SemiAuto)
            {
                for (int b = 1; b < TacticalMicroPolicyNet.KBldg; b++)
                    if (bMask[b] && sectorMinEd[b] < bMinED[b])
                        bMinED[b] = sectorMinEd[b];
            }

            float globalMinEB = 999f;
            int topBI = 0;
            float topBThreat = -10f;
            for (int b = 0; b < TacticalMicroPolicyNet.KBldg; b++)
            {
                if (!bMask[b] || bKindCode[b] < -0.25f) continue;
                if (bMinED[b] < globalMinEB) globalMinEB = bMinED[b];
                float thr = Clamp((16f - bMinED[b]) / 16f, 0f, 1f) + bUAtk[b] * 1.5f;
                if (thr > topBThreat)
                {
                    topBThreat = thr;
                    topBI = b;
                }
            }
            PointF alertPos = bPos[topBI];
            float alertUrg = Clamp(topBThreat, 0f, 2f) * 0.5f;
            int alliesNearAlert = 0;
            for (int ui = 0; ui < n; ui++)
                if (Hypot(units[ui].X - alertPos.X, units[ui].Y - alertPos.Y) <= 8.5f)
                    alliesNearAlert++;

            EnsureBufferCapacity(n);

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

            // Global threat order of enemies (mobile awake gets -4.0 boost)
            int[] thrOrder = new int[mE];
            for (int ei = 0; ei < mE; ei++) thrOrder[ei] = ei;
            Array.Sort(thrOrder, (a, b) =>
            {
                float ta = enemies[a].MinBldgDist - ((enemies[a].Awake && enemies[a].EType != 7) ? 4f : 0f);
                float tb = enemies[b].MinBldgDist - ((enemies[b].Awake && enemies[b].EType != 7) ? 4f : 0f);
                return ta.CompareTo(tb);
            });

            float[] alliesGuardingB = new float[TacticalMicroPolicyNet.KBldg];
            for (int b = 0; b < TacticalMicroPolicyNet.KBldg; b++)
            {
                if (!bMask[b]) continue;
                int cnt = 0;
                for (int ui = 0; ui < n; ui++)
                    if (Hypot(bPos[b].X - units[ui].X, bPos[b].Y - units[ui].Y) <= 7.5f)
                        cnt++;
                alliesGuardingB[b] = cnt;
            }

            Array.Clear(_sfBuf, 0, n * TacticalMicroPolicyNet.SelfFeatDim);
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

            // Hoist per-squad terrain/fog predicates once (shared with unit-tested 8-ray & LOS helpers)
            Func<int, int, bool> isTerrainPassable = (px, py) => IsCellPassableLive(layerTerrain, layerObjects, nCells, px, py);
            Func<int, int, bool> isExploredCell = (px, py) => IsCellExploredFast(fullReveal, exploredArr, nCells, px, py, UnexploredArgb);
            Func<int, int, bool> isWatchedCell = (px, py) => IsCellWatchedFast(fullReveal, visibleArr, nCells, px, py, ShadowUnwatchedArgb);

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
                float curCd = Math.Max(0f, prevCycle.CooldownSec - effFireDt);
                float curWu = prevCycle.WindupSec;
                if (u.IsMoving)
                {
                    curWu = 0f;
                }
                else if (enemyInRange)
                {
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
                }
                _unitFireCycle[u.Id] = (curWu, curCd);

                int sfOff = i * TacticalMicroPolicyNet.SelfFeatDim;
                _sfBuf[sfOff + u.UnitTypeIdx] = 1.0f;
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

                // Micro v4_8/v4_9 8-ray terrain [2.5, 5.5, 9.0] + solid-building 1-slot fold (1.0->0.67)
                // * 3-tier fog-honest lookahead [6.0, 10.5, 15.0] (watched=1.00, gray fog=0.45, black fog=0.30)
                Compute8RayPassability(
                    new PointF(u.X, u.Y),
                    nCells,
                    isTerrainPassable,
                    isExploredCell,
                    isWatchedCell,
                    solidObstacles,
                    _sfBuf,
                    sfOff + 13);

                _sfBuf[sfOff + 21 + goalType] = 1.0f;
                float rgx = goalPos.X - u.X;
                float rgy = goalPos.Y - u.Y;
                _sfBuf[sfOff + 25] = Clamp(rgx / 28f, -1.5f, 1.5f);
                _sfBuf[sfOff + 26] = Clamp(rgy / 28f, -1.5f, 1.5f);
                _sfBuf[sfOff + 27] = Clamp(Hypot(rgx, rgy) / 28f, 0f, 1.5f);
                _sfBuf[sfOff + 28] = macroUrgency;

                float rax = alertPos.X - u.X;
                float ray = alertPos.Y - u.Y;
                _sfBuf[sfOff + 29] = Clamp(rax / 28f, -1.5f, 1.5f);
                _sfBuf[sfOff + 30] = Clamp(ray / 28f, -1.5f, 1.5f);
                _sfBuf[sfOff + 31] = alertUrg;
                _sfBuf[sfOff + 32] = Clamp(alliesNearAlert / 6f, 0f, 2.0f);
                _sfBuf[sfOff + 33] = 1.0f;
                _sfBuf[sfOff + 34] = Clamp(mobileAwakeCount / 30f, 0f, 1.5f);
                _sfBuf[sfOff + 35] = sq.WeaponsFree ? 1.0f : 0.0f;
                _sfBuf[sfOff + 36] = noiseMul * 0.5f;
                _sfBuf[sfOff + 37] = Clamp(globalMinEB / 20f, 0f, 1.5f);

                // Top-16 enemies: slots 0..7 nearest self; in SemiAuto slots 8..13 base-threatening + slots 14..15 reserved hazards (EType >= 5)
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
                        // LocalAssist: still populate hazard memory in 14..15 so kiting units see nearby DoomVillages/Mutants!
                        int tailSlot = 14;
                        for (int ni = nearCount; ni < mE && tailSlot < 16; ni++)
                        {
                            int candEi = nearIdxScratch[ni];
                            if (enemies[candEi].EType >= 5)
                                FillEnemyToken(i, tailSlot++, candEi, u, enemies, units, playerBuildingIds);
                        }
                    }
                }

                // Top-8 nearest allies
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
                        _atBuf[aOff + 0] = Clamp(rdx / 24f, -1.5f, 1.5f);
                        _atBuf[aOff + 1] = Clamp(rdy / 24f, -1.5f, 1.5f);
                        _atBuf[aOff + 2] = Clamp(Hypot(rdx, rdy) / 24f, 0f, 1.5f);
                        _atBuf[aOff + 3] = al.UnitTypeIdx / 3f;
                        _atBuf[aOff + 4] = al.HpRatio;
                        _atBuf[aOff + 5] = al.Prio;
                        _atBuf[aOff + 6] = 1.0f;
                        _atBuf[aOff + 7] = Clamp(al.Noise / 15f, 0f, 1.5f);
                    }
                }

                // Building tokens [8, 8]
                for (int b = 0; b < TacticalMicroPolicyNet.KBldg; b++)
                {
                    if (!bMask[b]) continue;
                    _bmBuf[i * TacticalMicroPolicyNet.KBldg + b] = true;
                    int bOff = (i * TacticalMicroPolicyNet.KBldg + b) * TacticalMicroPolicyNet.BldgFeatDim;
                    float rbx = bPos[b].X - u.X;
                    float rby = bPos[b].Y - u.Y;
                    _btBuf[bOff + 0] = Clamp(rbx / 24f, -1.5f, 1.5f);
                    _btBuf[bOff + 1] = Clamp(rby / 24f, -1.5f, 1.5f);
                    _btBuf[bOff + 2] = Clamp(Hypot(rbx, rby) / 24f, 0f, 1.5f);
                    _btBuf[bOff + 3] = bHpR[b];
                    _btBuf[bOff + 4] = bUAtk[b];
                    _btBuf[bOff + 5] = bKindCode[b];
                    _btBuf[bOff + 6] = Clamp(bMinED[b] / 20f, 0f, 1.5f);
                    _btBuf[bOff + 7] = Clamp(alliesGuardingB[b] / 3f, 0f, 1.5f);
                }
            }

            // Neural policy evaluation (sequential autoregressive coordination for 1 < N <= 20 in SemiAuto)
            int[] chosenActs = new int[n];
            if (sq.Mode == AdjutantSquadMode.SemiAuto && n > 1 && n <= 20)
            {
                int[] evalOrder = new int[n];
                for (int i = 0; i < n; i++) evalOrder[i] = i;
                Array.Sort(evalOrder, (a, b) =>
                {
                    int ga = units[a].UnitTypeIdx >= 1 ? 0 : 1;
                    int gb = units[b].UnitTypeIdx >= 1 ? 0 : 1;
                    return ga != gb ? ga.CompareTo(gb) : a.CompareTo(b);
                });

                float[] claimedB = new float[TacticalMicroPolicyNet.KBldg];
                var claimedEPts = new List<PointF>(n);

                for (int oi = 0; oi < n; oi++)
                {
                    int idx = evalOrder[oi];
                    for (int b = 0; b < TacticalMicroPolicyNet.KBldg; b++)
                    {
                        if (!_bmBuf[idx * TacticalMicroPolicyNet.KBldg + b]) continue;
                        int bOff = (idx * TacticalMicroPolicyNet.KBldg + b) * TacticalMicroPolicyNet.BldgFeatDim;
                        _btBuf[bOff + 7] = Clamp(_btBuf[bOff + 7] + claimedB[b] / 3f, 0f, 1.5f);
                    }
                    if (claimedEPts.Count > 0)
                    {
                        for (int sl = 0; sl < TacticalMicroPolicyNet.KEnemy; sl++)
                        {
                            if (!_emBuf[idx * TacticalMicroPolicyNet.KEnemy + sl]) continue;
                            PointF ep = _topEnemyXyBuf[idx * TacticalMicroPolicyNet.KEnemy + sl];
                            int nCl = 0;
                            for (int c = 0; c < claimedEPts.Count; c++)
                            {
                                float ddx = ep.X - claimedEPts[c].X;
                                float ddy = ep.Y - claimedEPts[c].Y;
                                if (ddx * ddx + ddy * ddy <= 36f) nCl++;
                            }
                            if (nCl > 0)
                            {
                                int eOff = (idx * TacticalMicroPolicyNet.KEnemy + sl) * TacticalMicroPolicyNet.EnemyFeatDim;
                                _etBuf[eOff + 11] = Math.Min(1.5f, _etBuf[eOff + 11] + nCl / 4f);
                            }
                        }
                    }

                    int lgOff = idx * TacticalMicroPolicyNet.NumMicroActions;
                    policy.EvaluateUnit(
                        _sfBuf, idx * TacticalMicroPolicyNet.SelfFeatDim,
                        _etBuf, idx * TacticalMicroPolicyNet.KEnemy * TacticalMicroPolicyNet.EnemyFeatDim,
                        _emBuf, idx * TacticalMicroPolicyNet.KEnemy,
                        _atBuf, idx * TacticalMicroPolicyNet.KAlly * TacticalMicroPolicyNet.AllyFeatDim,
                        _amBuf, idx * TacticalMicroPolicyNet.KAlly,
                        _btBuf, idx * TacticalMicroPolicyNet.KBldg * TacticalMicroPolicyNet.BldgFeatDim,
                        _bmBuf, idx * TacticalMicroPolicyNet.KBldg,
                        _logitsBuf, lgOff, _nnWorkspace);

                    ApplyActionProjectionMasks(sq, idx, units[idx], ownWalls, enemies, bMask, nowGameMs, _logitsBuf, lgOff);
                    int act = ArgMax(_logitsBuf, lgOff, TacticalMicroPolicyNet.NumMicroActions);
                    chosenActs[idx] = act;

                    if (act >= TacticalMicroPolicyNet.ActGuardBldg0 && act < TacticalMicroPolicyNet.ActGuardBldg0 + TacticalMicroPolicyNet.KBldg)
                    {
                        int bsl = act - TacticalMicroPolicyNet.ActGuardBldg0;
                        claimedB[bsl] += 1.0f;
                        for (int ob = 1; ob < TacticalMicroPolicyNet.KBldg; ob++)
                        {
                            if (ob != bsl && bMask[ob])
                            {
                                float ddx = bPos[ob].X - bPos[bsl].X;
                                float ddy = bPos[ob].Y - bPos[bsl].Y;
                                if (ddx * ddx + ddy * ddy <= 64f) claimedB[ob] += 0.65f;
                            }
                        }
                    }
                    else if (act >= TacticalMicroPolicyNet.ActEngageEnemy0 && act < TacticalMicroPolicyNet.ActGuardBldg0)
                    {
                        int esl = act - TacticalMicroPolicyNet.ActEngageEnemy0;
                        if (_emBuf[idx * TacticalMicroPolicyNet.KEnemy + esl])
                        {
                            PointF ep = _topEnemyXyBuf[idx * TacticalMicroPolicyNet.KEnemy + esl];
                            claimedEPts.Add(ep);
                            for (int ob = 1; ob < TacticalMicroPolicyNet.KBldg; ob++)
                            {
                                if (bMask[ob] && ((bPos[ob].X - ep.X) * (bPos[ob].X - ep.X) + (bPos[ob].Y - ep.Y) * (bPos[ob].Y - ep.Y)) <= 100f)
                                    claimedB[ob] += 0.50f;
                            }
                        }
                    }
                    else if (act == TacticalMicroPolicyNet.ActAttackNearest && mE > 0)
                    {
                        int bestActEi = -1;
                        float bestActD2 = float.MaxValue;
                        int bestWatEi = -1;
                        float bestWatD2 = float.MaxValue;
                        for (int ei = 0; ei < mE; ei++)
                        {
                            if (enemies[ei].EType == 7) continue;
                            float ddx = enemies[ei].X - units[idx].X;
                            float ddy = enemies[ei].Y - units[idx].Y;
                            float d2 = ddx * ddx + ddy * ddy;
                            if ((enemies[ei].Awake || enemies[ei].MinBldgDist <= 3.2f) && d2 < bestActD2)
                            {
                                bestActD2 = d2;
                                bestActEi = ei;
                            }
                            if (enemies[ei].Watched > 0.5f && d2 < bestWatD2)
                            {
                                bestWatD2 = d2;
                                bestWatEi = ei;
                            }
                        }
                        int pickEi = bestActEi >= 0 ? bestActEi : bestWatEi;
                        if (pickEi >= 0)
                        {
                            PointF ep = new PointF(enemies[pickEi].X, enemies[pickEi].Y);
                            claimedEPts.Add(ep);
                            for (int ob = 1; ob < TacticalMicroPolicyNet.KBldg; ob++)
                            {
                                if (bMask[ob] && ((bPos[ob].X - ep.X) * (bPos[ob].X - ep.X) + (bPos[ob].Y - ep.Y) * (bPos[ob].Y - ep.Y)) <= 100f)
                                    claimedB[ob] += 0.50f;
                            }
                        }
                    }
                }
            }
            else
            {
                policy.EvaluateBatch(n, _sfBuf, _etBuf, _emBuf, _atBuf, _amBuf, _btBuf, _bmBuf, _logitsBuf, _nnWorkspace);
                for (int i = 0; i < n; i++)
                {
                    int lgOff = i * TacticalMicroPolicyNet.NumMicroActions;
                    ApplyActionProjectionMasks(sq, i, units[i], ownWalls, enemies, bMask, nowGameMs, _logitsBuf, lgOff);
                    chosenActs[i] = ArgMax(_logitsBuf, lgOff, TacticalMicroPolicyNet.NumMicroActions);
                }
            }

            // Track sector watch timestamps for HUD/telemetry freshness
            if (sq.Mode == AdjutantSquadMode.SemiAuto)
            {
                for (int ui = 0; ui < n; ui++)
                {
                    for (int bi = 1; bi < TacticalMicroPolicyNet.KBldg; bi++)
                    {
                        if (!bMask[bi]) continue;
                        float ddx = bPos[bi].X - units[ui].X;
                        float ddy = bPos[bi].Y - units[ui].Y;
                        if (ddx * ddx + ddy * ddy <= 72.25f)
                            sq.SectorLastWatchedGameMs[bi] = nowGameMs;
                    }
                }
            }

            // --- Micro v6_2 Exact 5-Atom Native Command Forwarder (ZERO strategy if/else overrides!) ---
            // Maps every neural output directly 1:1 to TAB's 5 native atomic command families:
            //   1) FocusEnemy (13..28) -> ZX.Commands.Attack with exact TargetEntityId (ExecuteCommand)
            //   2) AttackMove (1)      -> ground ZX.Commands.Attack(x, y) (in-range stand-and-fire or standoff advance)
            //   3) MoveToDir (2..9) / MoveToGoal (12) / MoveToBldg (29..36) -> pure ZX.Commands.Travel (native A*)
            //   4) SetStrongest (10) / SetNearest (11) -> native target priority toggle (4s cooldown)
            //   5) StopHold (0)        -> ZX.Commands.Stop (emitted once to halt active move/atk/focus -> 30Hz auto-fire)
            var prioStrongIds = new List<ulong>();
            var prioNearIds = new List<ulong>();
            var stopIds = new List<ulong>();
            var movBatches = new Dictionary<int, (PointF Target, List<ulong> Ids)>();
            var atkBatches = new Dictionary<int, (PointF Target, List<ulong> Ids)>();
            var focusBatches = new Dictionary<ulong, (PointF Target, List<ulong> Ids)>();

            for (int i = 0; i < n; i++)
            {
                UnitObsItem u = units[i];
                int act = chosenActs[i];
                int sfOff = i * TacticalMicroPolicyNet.SelfFeatDim;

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
                // with no enemy inside firing range, apply a one-time lateral detour toward the clearer passability ray!
                if (TryComputeLateralUnstickStep(u, enemies, _sfBuf, sfOff, nowGameMs, out PointF unstickRaw, out byte unstickKind))
                {
                    _unitFocusTargetId.Remove(u.Id);
                    PointF safeDetour = ClampTargetWithGuardrails(sq, u, unstickRaw, anchorHome, nCells, exploredArr, doomBuildings, solidObstacles);
                    AddToSpatialBatch(unstickKind == 1 ? movBatches : atkBatches, safeDetour, u.Id);
                    continue;
                }

                if (act == TacticalMicroPolicyNet.ActSetStrongest)
                {
                    if (_cmdIdTargetStrongest != 0 && (!_unitTargetPriority.TryGetValue(u.Id, out byte curP) || curP != 1))
                    {
                        prioStrongIds.Add(u.Id);
                        _unitTargetPriority[u.Id] = 1;
                        _unitPrioLastSwitchGameMs[u.Id] = nowGameMs;
                    }
                    continue;
                }

                if (act == TacticalMicroPolicyNet.ActSetNearest)
                {
                    if (_cmdIdTargetNearest != 0 && _unitTargetPriority.TryGetValue(u.Id, out byte curP) && curP != 0)
                    {
                        prioNearIds.Add(u.Id);
                        _unitTargetPriority[u.Id] = 0;
                        _unitPrioLastSwitchGameMs[u.Id] = nowGameMs;
                    }
                    continue;
                }

                if (act == TacticalMicroPolicyNet.ActAttackNearest)
                {
                    // Exact 1:1 parity with Micro v6_2 AttackMove:
                    // Use (u.Range - 0.35) strictly inside real TAB weapon range so a 6.15c sleeper never freezes out of range!
                    // When an enemy is strictly in range with clear LOS, issue Attack(ux, uy) ONCE on state transition so
                    // the unit stands ground & auto-fires at 30Hz without walking onto corpses or spamming windup cancels.
                    float strictInRng = Math.Max(1.8f, u.Range - 0.35f);
                    int inRngEi = -1;
                    float inRngD = 999f;
                    int nearActEi = -1;
                    float nearActD = 999f;
                    for (int ei = 0; ei < mE; ei++)
                    {
                        if (enemies[ei].EType == 7) continue;
                        float d = Hypot(enemies[ei].X - u.X, enemies[ei].Y - u.Y);
                        if (enemies[ei].Watched > 0.5f && d <= strictInRng && d < inRngD)
                        {
                            inRngD = d;
                            inRngEi = ei;
                        }
                        if ((enemies[ei].Awake || enemies[ei].MinBldgDist <= 3.2f) && d < nearActD)
                        {
                            nearActD = d;
                            nearActEi = ei;
                        }
                    }

                    if (inRngEi >= 0)
                    {
                        _unitFocusTargetId.Remove(u.Id);
                        EnemyObsItem ne = enemies[inRngEi];
                        if (!HasClearShot(u.X, u.Y, ne.X, ne.Y, isTerrainPassable))
                        {
                            // Obstructed by trees/rocks: step around obstacle via Attack(ne.X, ne.Y)
                            PointF losPt = ClampTargetWithGuardrails(sq, u, new PointF(ne.X, ne.Y), anchorHome, nCells, exploredArr, doomBuildings, solidObstacles);
                            if (CanIssueUnitCmd(u.Id, 2, losPt.X, losPt.Y, nowGameMs, 1000L, 2.0f))
                                AddToSpatialBatch(atkBatches, losPt, u.Id);
                            continue;
                        }
                        if (_unitLastOrder.TryGetValue(u.Id, out var prevA)
                            && (prevA.Kind == 2 || prevA.Kind == 3)
                            && (nowGameMs - prevA.GameMs) < 3000L)
                        {
                            continue;
                        }
                        AddToSpatialBatch(atkBatches, new PointF(u.X, u.Y), u.Id);
                    }
                    else if (nearActEi >= 0)
                    {
                        EnemyObsItem ae = enemies[nearActEi];
                        float stepE = Math.Min(Math.Max(1.5f, nearActD - (u.Range - 0.8f)), 6.0f);
                        PointF rawPt = (nearActD > 1e-3f && stepE < nearActD)
                            ? new PointF(u.X + (ae.X - u.X) / nearActD * stepE, u.Y + (ae.Y - u.Y) / nearActD * stepE)
                            : new PointF(ae.X, ae.Y);
                        _unitFocusTargetId.Remove(u.Id);
                        PointF safePt = ClampTargetWithGuardrails(sq, u, rawPt, anchorHome, nCells, exploredArr, doomBuildings, solidObstacles);
                        if (CanIssueUnitCmd(u.Id, 2, safePt.X, safePt.Y, nowGameMs, 650L, 2.0f))
                            AddToSpatialBatch(atkBatches, safePt, u.Id);
                    }
                    else if (sq.Mode == AdjutantSquadMode.LocalAssist && goalType == TacticalMicroPolicyNet.GoalClearPush)
                    {
                        float distGq = Hypot(goalPos.X - u.X, goalPos.Y - u.Y);
                        if (distGq > 2.5f)
                        {
                            float stepGq = Math.Min(6.0f, distGq);
                            PointF rawPt = new PointF(u.X + (goalPos.X - u.X) / distGq * stepGq, u.Y + (goalPos.Y - u.Y) / distGq * stepGq);
                            _unitFocusTargetId.Remove(u.Id);
                            PointF safePt = ClampTargetWithGuardrails(sq, u, rawPt, anchorHome, nCells, exploredArr, doomBuildings, solidObstacles);
                            if (CanIssueUnitCmd(u.Id, 2, safePt.X, safePt.Y, nowGameMs, 650L, 2.0f))
                                AddToSpatialBatch(atkBatches, safePt, u.Id);
                        }
                        else if (_unitLastOrder.TryGetValue(u.Id, out var prevG) && (prevG.Kind == 1 || prevG.Kind == 2 || prevG.Kind == 4))
                        {
                            _unitFocusTargetId.Remove(u.Id);
                            stopIds.Add(u.Id);
                            RecordIssuedOrder(u.Id, 3, u.X, u.Y, nowGameMs);
                        }
                    }
                    else if (_unitLastOrder.TryGetValue(u.Id, out var prevIdle) && (prevIdle.Kind == 1 || prevIdle.Kind == 2 || prevIdle.Kind == 4))
                    {
                        _unitFocusTargetId.Remove(u.Id);
                        stopIds.Add(u.Id);
                        RecordIssuedOrder(u.Id, 3, u.X, u.Y, nowGameMs);
                    }
                    continue;
                }

                if (act >= TacticalMicroPolicyNet.ActEngageEnemy0 && act < TacticalMicroPolicyNet.ActGuardBldg0)
                {
                    int slot = act - TacticalMicroPolicyNet.ActEngageEnemy0;
                    int eMaskIdx = i * TacticalMicroPolicyNet.KEnemy + slot;
                    if (!_emBuf[eMaskIdx])
                        continue;

                    PointF ep = _topEnemyXyBuf[eMaskIdx];
                    ulong tgtEid = _topEnemyIdBuf[eMaskIdx];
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
                            fEntry = (new PointF((float)Math.Round(ep.X, 1), (float)Math.Round(ep.Y, 1)), new List<ulong>(4));
                            focusBatches[tgtEid] = fEntry;
                        }
                        fEntry.Ids.Add(u.Id);
                    }
                    else
                    {
                        _unitFocusTargetId.Remove(u.Id);
                        PointF safePt = ClampTargetWithGuardrails(sq, u, ep, anchorHome, nCells, exploredArr, doomBuildings, solidObstacles);
                        if (CanIssueUnitCmd(u.Id, 2, safePt.X, safePt.Y, nowGameMs, 650L, 2.0f))
                            AddToSpatialBatch(atkBatches, safePt, u.Id);
                    }
                    continue;
                }

                if (act >= TacticalMicroPolicyNet.ActMove0 && act < TacticalMicroPolicyNet.ActMove0 + 8)
                {
                    int dir = act - TacticalMicroPolicyNet.ActMove0;
                    float stepD = Clamp(u.Speed * 0.75f, 2.2f, 3.8f);
                    PointF rawPt = new PointF(u.X + Dir8Cos[dir] * stepD, u.Y + Dir8Sin[dir] * stepD);
                    _unitFocusTargetId.Remove(u.Id);
                    PointF safePt = ClampTargetWithGuardrails(sq, u, rawPt, anchorHome, nCells, exploredArr, doomBuildings, solidObstacles);
                    if (CanIssueUnitCmd(u.Id, 1, safePt.X, safePt.Y, nowGameMs, 350L, 1.2f))
                        AddToSpatialBatch(movBatches, safePt, u.Id);
                    continue;
                }

                if (act == TacticalMicroPolicyNet.ActMoveGoal)
                {
                    float distG = Hypot(goalPos.X - u.X, goalPos.Y - u.Y);
                    if (distG > 2.5f)
                    {
                        float stepG = Math.Min(5.5f, distG);
                        PointF rawPt = new PointF(u.X + (goalPos.X - u.X) / distG * stepG, u.Y + (goalPos.Y - u.Y) / distG * stepG);
                        _unitFocusTargetId.Remove(u.Id);
                        PointF safePt = ClampTargetWithGuardrails(sq, u, rawPt, anchorHome, nCells, exploredArr, doomBuildings, solidObstacles);
                        if (CanIssueUnitCmd(u.Id, 1, safePt.X, safePt.Y, nowGameMs, 600L, 1.8f))
                            AddToSpatialBatch(movBatches, safePt, u.Id);
                    }
                    else if (_unitLastOrder.TryGetValue(u.Id, out var prevG) && (prevG.Kind == 1 || prevG.Kind == 2 || prevG.Kind == 4))
                    {
                        _unitFocusTargetId.Remove(u.Id);
                        stopIds.Add(u.Id);
                        RecordIssuedOrder(u.Id, 3, u.X, u.Y, nowGameMs);
                    }
                    continue;
                }

                if (act >= TacticalMicroPolicyNet.ActGuardBldg0 && act < TacticalMicroPolicyNet.ActGuardBldg0 + TacticalMicroPolicyNet.KBldg)
                {
                    int slot = act - TacticalMicroPolicyNet.ActGuardBldg0;
                    if (!bMask[slot]) continue;
                    PointF bp = bPos[slot];
                    PointF destB;
                    if (slot == 0)
                    {
                        float vx = u.X - bPos[0].X;
                        float vy = u.Y - bPos[0].Y;
                        float vn = Hypot(vx, vy);
                        if (vn < 1e-3f) { vx = 1f; vy = 0f; vn = 1f; }
                        destB = new PointF(bPos[0].X + vx / vn * 4.2f, bPos[0].Y + vy / vn * 4.2f);
                    }
                    else
                    {
                        float vx = bp.X - bPos[0].X;
                        float vy = bp.Y - bPos[0].Y;
                        float vn = Math.Max(1e-4f, Hypot(vx, vy));
                        float kc = bKindCode[slot];
                        bool isKz = kc < -0.75f || (kc > 0.25f && kc < 0.75f);
                        float offB;
                        if (isKz)
                            offB = -1.8f;
                        else if (bSlotIsChoke[slot])
                            offB = 0.0f;
                        else if (bUAtk[slot] >= 0.25f)
                            offB = 0.5f;
                        else if (bMinED[slot] <= 10.5f)
                            offB = Clamp(bMinED[slot] - 6.0f, 0.8f, 4.5f);
                        else
                            offB = 4.5f;
                        destB = new PointF(bp.X + vx / vn * offB, bp.Y + vy / vn * offB);
                    }

                    PointF clampedDest = ClampTargetWithGuardrails(sq, u, destB, anchorHome, nCells, exploredArr, doomBuildings, solidObstacles);
                    float dbV = Hypot(clampedDest.X - u.X, clampedDest.Y - u.Y);
                    if (dbV > 2.0f)
                    {
                        float stepB = Math.Min(5.5f, dbV);
                        PointF rawStep = new PointF(u.X + (clampedDest.X - u.X) / dbV * stepB, u.Y + (clampedDest.Y - u.Y) / dbV * stepB);
                        _unitFocusTargetId.Remove(u.Id);
                        PointF safePt = ClampTargetWithGuardrails(sq, u, rawStep, anchorHome, nCells, exploredArr, doomBuildings, solidObstacles);
                        if (CanIssueUnitCmd(u.Id, 1, safePt.X, safePt.Y, nowGameMs, 600L, 1.5f))
                            AddToSpatialBatch(movBatches, safePt, u.Id);
                    }
                    else if (_unitLastOrder.TryGetValue(u.Id, out var prevB) && (prevB.Kind == 1 || prevB.Kind == 2 || prevB.Kind == 4))
                    {
                        _unitFocusTargetId.Remove(u.Id);
                        stopIds.Add(u.Id);
                        RecordIssuedOrder(u.Id, 3, u.X, u.Y, nowGameMs);
                    }
                    continue;
                }

                // ActHoldFire (0): exact native TAB Stop (emitted once to halt active move/atk/focus -> zero windup cancel!)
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

        /// <summary>
        /// Micro v4_9 / v6_2 sector-envelope anchor picker:
        /// In calm sectors, anchors on the outermost structure (<c>DistOrigin</c>).
        /// Whenever ANY building in the sector is under attack (<c>UnderAtk &gt;= 0.25</c>) or has an enemy within
        /// <c>&lt;= 5.0</c> cells, overrides the anchor onto THAT threatened/bitten building instead of a calm outer Tesla/Quarry.
        /// </summary>
        internal static int SelectSectorAnchorIndex(
            IReadOnlyList<SectorBuildingCandidate> items,
            out float minHpR,
            out float maxUa,
            out float minEdSec)
        {
            minHpR = items[0].Bldg.HpRatio;
            maxUa = items[0].Bldg.UnderAtk;
            minEdSec = items[0].MinMobileEd;
            int outerIdx = 0;

            for (int k = 1; k < items.Count; k++)
            {
                if (items[k].DistOrigin > items[outerIdx].DistOrigin) outerIdx = k;
                if (items[k].Bldg.HpRatio < minHpR) minHpR = items[k].Bldg.HpRatio;
                if (items[k].Bldg.UnderAtk > maxUa) maxUa = items[k].Bldg.UnderAtk;
                if (items[k].MinMobileEd < minEdSec) minEdSec = items[k].MinMobileEd;
            }

            if (maxUa < 0.25f && minEdSec > 5.0f)
                return outerIdx;

            int bestIdx = 0;
            for (int k = 1; k < items.Count; k++)
            {
                bool kUa = items[k].Bldg.UnderAtk >= 0.25f;
                bool bUa = items[bestIdx].Bldg.UnderAtk >= 0.25f;
                if (kUa != bUa)
                {
                    if (kUa) bestIdx = k;
                    continue;
                }
                if (items[k].MinMobileEd < items[bestIdx].MinMobileEd - 1e-4f)
                {
                    bestIdx = k;
                    continue;
                }
                if (Math.Abs(items[k].MinMobileEd - items[bestIdx].MinMobileEd) <= 1e-4f
                    && items[k].Bldg.HpRatio < items[bestIdx].Bldg.HpRatio)
                {
                    bestIdx = k;
                }
            }
            return bestIdx;
        }

        /// <summary>
        /// Micro v4_8 + v4_9 8-ray passability &amp; 3-tier fog-honest vision lookahead:
        /// - Terrain/object passability at <c>[2.5, 5.5, 9.0]</c> cells;
        /// - Solid building physical hits at near+mid <c>[2.5, 5.5]</c> fold into 1 of the 3 passability slots (<c>1.0 -&gt; 0.67</c>);
        /// - 3-tier fog lookahead at <c>[6.0, 10.5, 15.0]</c> cells: watched=<c>1.00</c>, explored gray fog=<c>0.45</c>, unexplored black fog=<c>0.30</c>.
        /// </summary>
        internal static void Compute8RayPassability(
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
            for (int r = 0; r < 8; r++)
            {
                float c = Dir8Cos[r], sn = Dir8Sin[r];

                float p0x = unitPos.X + c * RayDists[0], p0y = unitPos.Y + sn * RayDists[0];
                float p1x = unitPos.X + c * RayDists[1], p1y = unitPos.Y + sn * RayDists[1];
                float p2x = unitPos.X + c * RayDists[2], p2y = unitPos.Y + sn * RayDists[2];

                bool c0 = isTerrainPassable((int)Math.Round(p0x), (int)Math.Round(p0y));
                bool c1 = isTerrainPassable((int)Math.Round(p1x), (int)Math.Round(p1y));
                bool c2 = isTerrainPassable((int)Math.Round(p2x), (int)Math.Round(p2y));

                if (c0 && obsCount > 0)
                {
                    for (int oi = 0; oi < obsCount; oi++)
                    {
                        SolidBldgObstacle obs = solidObstacles[oi];
                        float dx0 = p0x - obs.X, dy0 = p0y - obs.Y;
                        if (dx0 * dx0 + dy0 * dy0 <= obs.RadiusSq)
                        {
                            c0 = false;
                            break;
                        }
                        float dx1 = p1x - obs.X, dy1 = p1y - obs.Y;
                        if (dx1 * dx1 + dy1 * dy1 <= obs.RadiusSq)
                        {
                            c0 = false;
                            break;
                        }
                    }
                }

                float clearMean = ((c0 ? 1 : 0) + (c1 ? 1 : 0) + (c2 ? 1 : 0)) / 3f;

                float fogSum = 0f;
                for (int s = 0; s < 3; s++)
                {
                    int fx = (int)Math.Round(unitPos.X + c * FogRayDists[s]);
                    int fy = (int)Math.Round(unitPos.Y + sn * FogRayDists[s]);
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

            // Pick a lateral (+/- 45..90 deg from blocked target vector) passable direction to slide around the obstacle
            double baseAng = Math.Atan2(mon.TargetPos.Y - u.Y, mon.TargetPos.X - u.X);
            int baseDir = ((int)Math.Round(baseAng / (Math.PI / 4.0)) % 8 + 8) % 8;
            int[] offsets = { 1, 7, 2, 6, 3, 5 };
            int bestDir = -1;
            float bestRay = 0.40f;
            for (int k = 0; k < offsets.Length; k++)
            {
                int candDir = (baseDir + offsets[k]) & 7;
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

            detourTarget = new PointF(u.X + Dir8Cos[bestDir] * 3.2f, u.Y + Dir8Sin[bestDir] * 3.2f);
            orderKind = mon.OrderKind == 1 ? (byte)1 : (byte)2;
            return true;
        }

        private static bool IsCoveredByTurret(float x, float y, List<PointF> turrets)
        {
            for (int i = 0; i < turrets.Count; i++)
            {
                float dx = x - turrets[i].X;
                float dy = y - turrets[i].Y;
                if (dx * dx + dy * dy <= 72.25f) // <= 8.5c
                    return true;
            }
            return false;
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
            bool[] bMask,
            long nowGameMs,
            float[] logits,
            int lgOff)
        {
            float minEd = 999f;
            for (int ei = 0; ei < enemies.Count; ei++)
            {
                float d = Hypot(enemies[ei].X - u.X, enemies[ei].Y - u.Y);
                if (d < minEd) minEd = d;
            }

            bool prioOnCooldown = _unitPrioLastSwitchGameMs.TryGetValue(u.Id, out long lastSwMs)
                               && (nowGameMs - lastSwMs) >= 0L
                               && (nowGameMs - lastSwMs) < TargetPriorityCooldownGameMs;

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

            ApplyV6AtomicSlotMasks(
                sq,
                unitIdx,
                u.Range,
                u.Prio,
                u.NoKiteTank,
                minEd,
                prioOnCooldown,
                nearWallHold,
                _etBuf,
                _emBuf,
                _topEnemyXyBuf,
                bMask,
                logits,
                lgOff);
        }

        /// <summary>
        /// Micro v6_2 pure atomic action mask + fog-honest TAB physics &amp; player-contract guardrails:
        /// - Masks only provably no-op priority toggles (&lt;4s cooldown, already active, or no enemy within range+2.5),
        /// - Masks invalid &amp; unwatched gray-fog enemy pointer slots (invisible enemies cannot be entity-locked in TAB!),
        /// - Masks unprovoked sleeping DoomVillages when WeaponsFree is off,
        /// - Masks enemy pointers outside the player's LocalAssist Hold leash or SemiAuto custom defense circle + range,
        /// - Preserves ActHoldFire (0) unmasked so Micro v6_2 natively controls silence/stopping without strategy overrides.
        /// </summary>
        internal static void ApplyV6AtomicSlotMasks(
            AdjutantSquad sq,
            int unitIdx,
            float unitRange,
            float unitPrio,
            bool noKiteTank,
            float minEnemyDist,
            bool prioOnCooldown,
            bool nearWallHold,
            float[] etBuf,
            bool[] emBuf,
            PointF[] topEnemyXyBuf,
            bool[] bMask,
            float[] logits,
            int lgOff)
        {
            // 0. Provably no-op priority toggles & 4.0s anti-ping-pong cooldown
            bool noNearE = minEnemyDist > unitRange + 2.5f;
            if (prioOnCooldown || unitPrio > 0.5f || noNearE)
                logits[lgOff + TacticalMicroPolicyNet.ActSetStrongest] = -1e9f;
            if (prioOnCooldown || unitPrio < 0.5f || noNearE)
                logits[lgOff + TacticalMicroPolicyNet.ActSetNearest] = -1e9f;

            // 1. Enemy pointer slots (13..28): fog-honest watched check + DoomVillage quiet guard + player leash/sector guard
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
                    logits[lgOff + TacticalMicroPolicyNet.ActEngageEnemy0 + sl] = -1e9f;
                    continue;
                }

                // Never entity-lock an unprovoked sleeping DoomVillage in quiet discipline!
                bool isSleepingNest = Math.Abs(etBuf[eOff + 3] - 1.0f) < 0.02f && etBuf[eOff + 5] <= 0.5f;
                if (!sq.WeaponsFree && isSleepingNest)
                {
                    logits[lgOff + TacticalMicroPolicyNet.ActEngageEnemy0 + sl] = -1e9f;
                    continue;
                }

                if (hasHoldLeash || hasCustomSector)
                {
                    PointF ep = topEnemyXyBuf[maskIdx];
                    if (Hypot(ep.X - leashCenter.X, ep.Y - leashCenter.Y) > maxLeashFocusR)
                        logits[lgOff + TacticalMicroPolicyNet.ActEngageEnemy0 + sl] = -1e9f;
                }
            }

            // 2. Building pointer slots (29..36)
            for (int bsl = 0; bsl < TacticalMicroPolicyNet.KBldg; bsl++)
            {
                if (bMask == null || !bMask[bsl])
                    logits[lgOff + TacticalMicroPolicyNet.ActGuardBldg0 + bsl] = -1e9f;
            }

            // 3. LocalAssist action-space projection: mask cross-base enemy slots (21..28) & building guards (29..36)
            if (sq.Mode == AdjutantSquadMode.LocalAssist)
            {
                for (int a = TacticalMicroPolicyNet.ActEngageEnemy0 + 8; a < TacticalMicroPolicyNet.NumMicroActions; a++)
                    logits[lgOff + a] = -1e9f;

                if (nearWallHold)
                {
                    for (int dir = 0; dir < 8; dir++)
                        logits[lgOff + TacticalMicroPolicyNet.ActMove0 + dir] = -1e9f;
                    for (int esl = 0; esl < 8; esl++)
                        logits[lgOff + TacticalMicroPolicyNet.ActEngageEnemy0 + esl] = -1e9f;
                    logits[lgOff + TacticalMicroPolicyNet.ActMoveGoal] = -1e9f;
                    if (minEnemyDist > unitRange)
                        logits[lgOff + TacticalMicroPolicyNet.ActAttackNearest] = -1e9f;
                }
            }

            // 4. Lucifer & Human Mutant anti-kite exemption: hold frontline instead of kiting back past Snipers!
            if (noKiteTank)
            {
                for (int dir = 0; dir < 8; dir++)
                    logits[lgOff + TacticalMicroPolicyNet.ActMove0 + dir] = -1e9f;
            }
        }

        private static PointF ClampTargetWithGuardrails(
            AdjutantSquad sq,
            in UnitObsItem u,
            PointF target,
            PointF anchorHome,
            int nCells,
            int[] exploredArr,
            List<PointF> doomBuildings,
            IReadOnlyList<SolidBldgObstacle> solidObstacles = null)
        {
            float tx = Clamp(target.X, 4f, nCells - 4f);
            float ty = Clamp(target.Y, 4f, nCells - 4f);

            // 1. LocalAssist Hold 6-cell hard leash
            if (sq.Mode == AdjutantSquadMode.LocalAssist && sq.HasLocalAnchor && sq.LocalAnchorIsHold)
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
            if (sq.Mode == AdjutantSquadMode.SemiAuto && sq.HasCustomSector)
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
            if ((sq.Mode == AdjutantSquadMode.SemiAuto || !sq.WeaponsFree) && doomBuildings.Count > 0)
            {
                for (int i = 0; i < doomBuildings.Count; i++)
                {
                    float dx = tx - doomBuildings[i].X;
                    float dy = ty - doomBuildings[i].Y;
                    float d2 = dx * dx + dy * dy;
                    if (d2 < 169f)
                    {
                        float d = Math.Max(0.5f, (float)Math.Sqrt(d2));
                        tx = doomBuildings[i].X + dx / d * 13.5f;
                        ty = doomBuildings[i].Y + dy / d * 13.5f;
                    }
                }
            }

            // 4. Unexplored black-fog no-entry guardrail (pull back toward anchorHome if target falls in black fog)
            if (exploredArr != null)
            {
                int ix = Math.Max(0, Math.Min(nCells - 1, (int)Math.Round(tx)));
                int iy = Math.Max(0, Math.Min(nCells - 1, (int)Math.Round(ty)));
                int cIdx = iy * nCells + ix;
                if (cIdx >= 0 && cIdx < exploredArr.Length && exploredArr[cIdx] == -16777216)
                {
                    tx = u.X + (anchorHome.X - u.X) * 0.35f;
                    ty = u.Y + (anchorHome.Y - u.Y) * 0.35f;
                }
            }

            PointF clamped = new PointF(Clamp(tx, 4f, nCells - 4f), Clamp(ty, 4f, nCells - 4f));
            return NudgeOffSolidBuilding(clamped, new PointF(u.X, u.Y), nCells, solidObstacles);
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
            out int unitTypeIdx,
            out bool noKiteTank,
            out float speedCellsPerSec,
            out float exactRange,
            out float fallbackMaxHp,
            out float windupSec,
            out float cooldownSec)
        {
            noKiteTank = false;
            if (string.Equals(typeName, "Ranger", StringComparison.Ordinal))
            {
                unitTypeIdx = 0;
                speedCellsPerSec = 4.00f;
                exactRange = 6.0f;
                fallbackMaxHp = 60f;
                windupSec = 0.20f;
                cooldownSec = 0.80f;
                return;
            }
            if (string.Equals(typeName, "SoldierRegular", StringComparison.Ordinal))
            {
                unitTypeIdx = 1;
                speedCellsPerSec = 2.40f;
                exactRange = 5.0f;
                fallbackMaxHp = 120f;
                windupSec = 0.20f;
                cooldownSec = 0.30f;
                return;
            }
            if (string.Equals(typeName, "Sniper", StringComparison.Ordinal))
            {
                unitTypeIdx = 2;
                speedCellsPerSec = 1.80f;
                exactRange = 8.0f;
                fallbackMaxHp = 150f;
                windupSec = 1.66f;
                cooldownSec = 0.54f;
                return;
            }
            if (string.Equals(typeName, "Lucifer", StringComparison.Ordinal))
            {
                unitTypeIdx = 3;
                noKiteTank = true;
                speedCellsPerSec = 2.20f;
                exactRange = 3.5f;
                fallbackMaxHp = 500f;
                windupSec = 0.05f;
                cooldownSec = 0.45f;
                return;
            }
            if (typeName.IndexOf("Mutant", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                unitTypeIdx = 3;
                noKiteTank = true;
                speedCellsPerSec = 4.00f;
                exactRange = 2.0f;
                fallbackMaxHp = 800f;
                windupSec = 0.15f;
                cooldownSec = 0.35f;
                return;
            }
            if (string.Equals(typeName, "Titan", StringComparison.Ordinal))
            {
                unitTypeIdx = 3;
                speedCellsPerSec = 3.00f;
                exactRange = 9.0f;
                fallbackMaxHp = 800f;
                windupSec = 0.08f;
                cooldownSec = 0.12f;
                return;
            }
            if (string.Equals(typeName, "Thanatos", StringComparison.Ordinal))
            {
                unitTypeIdx = 3;
                speedCellsPerSec = 1.80f;
                exactRange = 10.0f;
                fallbackMaxHp = 250f;
                windupSec = 2.46f;
                cooldownSec = 0.54f;
                return;
            }
            unitTypeIdx = 1;
            speedCellsPerSec = 2.40f;
            exactRange = 5.0f;
            fallbackMaxHp = 120f;
            windupSec = 0.20f;
            cooldownSec = 0.30f;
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
            int bx = ((int)pt.X / 3) & 0xFFFF;
            int by = ((int)pt.Y / 3) & 0xFFFF;
            int key = (bx << 16) | by;
            if (!map.TryGetValue(key, out var entry))
            {
                entry = (new PointF((float)Math.Round(pt.X, 1), (float)Math.Round(pt.Y, 1)), new List<ulong>(4));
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
                TargetPosition = new PointF((float)Math.Round(pos.X, 1), (float)Math.Round(pos.Y, 1)),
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
                TargetPosition = new PointF((float)Math.Round(pos.X, 1), (float)Math.Round(pos.Y, 1)),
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
                TargetPosition = new PointF((float)Math.Round(pos.X, 1), (float)Math.Round(pos.Y, 1)),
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
                TargetPosition = pos == PointF.Empty ? PointF.Empty : new PointF((float)Math.Round(pos.X, 1), (float)Math.Round(pos.Y, 1)),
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

        private static void EnsureBufferCapacity(int n)
        {
            int curCap = _sfBuf.Length / TacticalMicroPolicyNet.SelfFeatDim;
            if (n <= curCap) return;
            int nextCap = Math.Max(n, curCap * 2);
            _sfBuf = new float[nextCap * TacticalMicroPolicyNet.SelfFeatDim];
            _etBuf = new float[nextCap * TacticalMicroPolicyNet.KEnemy * TacticalMicroPolicyNet.EnemyFeatDim];
            _emBuf = new bool[nextCap * TacticalMicroPolicyNet.KEnemy];
            _atBuf = new float[nextCap * TacticalMicroPolicyNet.KAlly * TacticalMicroPolicyNet.AllyFeatDim];
            _amBuf = new bool[nextCap * TacticalMicroPolicyNet.KAlly];
            _btBuf = new float[nextCap * TacticalMicroPolicyNet.KBldg * TacticalMicroPolicyNet.BldgFeatDim];
            _bmBuf = new bool[nextCap * TacticalMicroPolicyNet.KBldg];
            _topEnemyXyBuf = new PointF[nextCap * TacticalMicroPolicyNet.KEnemy];
            _topEnemyIdBuf = new ulong[nextCap * TacticalMicroPolicyNet.KEnemy];
            _logitsBuf = new float[nextCap * TacticalMicroPolicyNet.NumMicroActions];
        }

        private static int ArgMax(float[] arr, int offset, int count)
        {
            int best = 0;
            float bestVal = arr[offset];
            for (int i = 1; i < count; i++)
            {
                float v = arr[offset + i];
                if (v > bestVal)
                {
                    bestVal = v;
                    best = i;
                }
            }
            return best;
        }

        private static float Hypot(float dx, float dy) => (float)Math.Sqrt(dx * dx + dy * dy);

        private static float Clamp(float v, float lo, float hi) => v < lo ? lo : (v > hi ? hi : v);
    }
}
