using System;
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
    /// Client-local Tactical Adjutant squad &amp; neural combat micro-operation controller
    /// supporting Singleplayer, Co-op Archon, and Co-op Multi-Faction modes.
    ///
    /// Architecture &amp; Iron-Law Compliance:
    /// - Strictly local UI/observation state (never touches synced RNG or DXGuid counters).
    /// - Every world-mutating unit order emits standard NetCommands carrying explicit ExecutorEntityIds
    ///   through CommandInterceptor.Dispatch(cmd), guaranteeing zero desync in multiplayer lockstep
    ///   and thread-safe synchronous StartFrame execution in singleplayer.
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

        // Friendly specs matching micro_sandbox.py FRIENDLY_SPECS:
        // [max_hp, speed, range, windup_s, cooldown_s, shot_activity]
        private static readonly float[,] FriendlySpecs =
        {
            { 60f,  4.00f, 6.0f,  0.20f, 0.80f,   1f }, // 0: Ranger
            { 120f, 2.40f, 5.0f,  0.20f, 0.30f,   3f }, // 1: SoldierRegular
            { 150f, 1.80f, 8.0f,  1.66f, 0.54f,  10f }, // 2: Sniper
            { 250f, 1.80f, 10.0f, 2.46f, 0.54f, 500f }  // 3: Heavy (Thanatos / Titan / Lucifer / Mutant)
        };

        // Enemy aggro range & priority rank matching micro_sandbox.py ENEMY_SPECS (0..4)
        private static readonly float[] EnemyAggroRange = { 5.0f, 6.0f, 5.0f, 8.0f, 9.0f };
        private static readonly float[] EnemyPriorityRank = { 1.0f, 2.0f, 5.0f, 6.0f, 7.0f };
        private static readonly int[] LiveZtToEType = { 0, 1, 1, 2, 3, 4, 4, 2 };

        private static readonly float[] Dir8Cos = new float[8];
        private static readonly float[] Dir8Sin = new float[8];
        private static readonly float[] RayDists = { 2.5f, 5.5f, 9.0f };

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
        private static readonly Dictionary<ulong, PointF> _unitPrevPos = new Dictionary<ulong, PointF>();
        private static readonly Dictionary<ulong, (float WindupSec, float CooldownSec)> _unitFireCycle = new Dictionary<ulong, (float WindupSec, float CooldownSec)>();
        private static readonly Dictionary<ulong, LastIssuedOrder> _unitLastOrder = new Dictionary<ulong, LastIssuedOrder>();
        private static readonly Dictionary<ulong, int> _prevBuildingHp = new Dictionary<ulong, int>();
        private static readonly Dictionary<ulong, float> _buildingUnderAttack = new Dictionary<ulong, float>();
        private static readonly Dictionary<ulong, EnemyTrackState> _prevEnemyPos = new Dictionary<ulong, EnemyTrackState>();

        private struct EnemyTrackState
        {
            public PointF LastPos;
            public PointF AnchorPos;
            public long LastSeenGameMs;
            public long AnchorGameMs;
            public float VxEma;
            public float VyEma;
        }

        private struct LastIssuedOrder
        {
            public byte Kind; // 1 = Move, 2 = Attack, 3 = Hold/Stop
            public float X;
            public float Y;
            public long GameMs;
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
            public float Range;
            public float WindupReq;
            public float CooldownReq;
            public float Prio;
            public float Noise;
            public bool IsMoving;
        }

        private struct EnemyObsItem
        {
            public ulong Id;
            public float X;
            public float Y;
            public int EType; // 0..4
            public float HpRatio;
            public float Watched;
            public float Vx;
            public float Vy;
            public float MinBldgDist;
            public bool Awake;
        }

        private struct BldgObsItem
        {
            public ulong Id;
            public float X;
            public float Y;
            public float HpRatio;
            public float UnderAtk;
            public float KindCode; // 1.0=CC, 0.0=Civil, -1.0=Trap, 0.5=Turret
            public float Score;
            public float Angle;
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
        private static PropertyInfo _pMapLayersTerrain;
        private static PropertyInfo _pMapLayersObjects;
        private static FieldInfo _fMapLayersExplored;
        private static FieldInfo _fMapLayersVisible;
        private static Type _typeZombie;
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
            _unitPrevPos.Clear();
            _unitFireCycle.Clear();
            _unitLastOrder.Clear();
            _prevBuildingHp.Clear();
            _buildingUnderAttack.Clear();
            _prevEnemyPos.Clear();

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
            _cachedHasHero = false;
            _cachedHasRegularCombatUnit = false;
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
            var ents = game.Entities;
            if (ents == null) return;
            foreach (DXEntity e in ents)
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
            if (!GameBridge.HasComponent(ent, GameBridge.TypeCMovable)) return false;
            if (!GameBridge.HasComponent(ent, GameBridge.TypeCCommandable)) return false;
            if (GameBridge.GetLifeValue(ent) <= 0) return false;

            if (CoopSessionManager.IsMultiFactionActive
                && !FactionOwnershipTracker.CanPlayerControl(CommandInterceptor.LocalPlayerId, ent))
            {
                return false;
            }

            // Exclude non-combat colonists / ambient entities
            string tn = ent.GetType().Name;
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
            _unitPrevPos.Remove(unitId);
            _unitFireCycle.Remove(unitId);
            _unitLastOrder.Remove(unitId);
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

            string cmdTypeName = zxCommand.GetType().Name;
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

            // Convert world (X, Y) into isometric screen compass (screenRight ~ X+Y, screenDown ~ Y-X or rotated 45 deg).
            // Using standard 8-sector world-to-screen isometric compass:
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
                _manualSuspendUntilGameMs.Clear();
                _manualPushGraceUntilGameMs.Clear();
                _unitTargetPriority.Clear();
                _unitPrevPos.Clear();
                _unitFireCycle.Clear();
                _prevBuildingHp.Clear();
                _buildingUnderAttack.Clear();
                _prevEnemyPos.Clear();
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
            if (game?.Entities == null) return;
            _initialRosterSeeded = true;
            foreach (DXEntity e in game.Entities)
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

            var ents = game.Entities;
            if (ents == null) return;

            foreach (DXEntity e in ents)
            {
                if (!IsControllableCombatUnit(e)) continue;
                if (!_seenOwnedUnitIds.Add(e.ID)) continue; // Already existed; never kidnap pre-existing units!

                if (!anyRecruiting || _unitToSquadId.ContainsKey(e.ID))
                    continue;

                // Pick best recruiting squad under SoftCap (closest sector/anchor wins)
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
            if (game?.Entities == null) return fallback;

            bool multiFaction = CoopSessionManager.IsMultiFactionActive;
            byte localPid = CommandInterceptor.LocalPlayerId;

            PointF best = fallback;
            float bestD2 = float.MaxValue;
            foreach (DXEntity e in game.Entities)
            {
                if (e == null || e.Disposed || !GameBridge.IsPlayerEntity(e)) continue;
                if (!string.Equals(e.GetType().Name, "CommandCenter", StringComparison.Ordinal)) continue;
                if (multiFaction && !FactionOwnershipTracker.CanPlayerControl(localPid, e)) continue;

                float dx = e.Position.X - fallback.X;
                float dy = e.Position.Y - fallback.Y;
                float d2 = dx * dx + dy * dy;
                if (d2 < bestD2)
                {
                    bestD2 = d2;
                    best = e.Position;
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
                    if (_pMapLayersTerrain == null)
                        _pMapLayersTerrain = AccessTools.Property(mlType, "LayerTerrain");
                    if (_pMapLayersObjects == null)
                        _pMapLayersObjects = AccessTools.Property(mlType, "LayerObjects");
                }
                if (_fMapLayersExplored != null && _fMapLayersVisible != null && _pLayerActivity != null)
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
                    return 0.5f;
                if (val.IndexOf("Desert", StringComparison.OrdinalIgnoreCase) >= 0
                    || val.IndexOf("Wasteland", StringComparison.OrdinalIgnoreCase) >= 0
                    || string.Equals(val, "DS", StringComparison.OrdinalIgnoreCase))
                    return 1.3f;
            }
            catch { }
            return 1.0f;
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
            List<EnemyObsItem> allVisibleEnemies;
            List<PointF> doomBuildings;
            DXEntity primaryCc = null;
            float noiseMul;

            bool fullReveal = GameBridge.IsFullMapRevealed();
            try
            {
                object ml = GameBridge.GetMapLayersInstance();
                if (ml != null)
                {
                    if (!fullReveal)
                    {
                        try { exploredArr = _fMapLayersExplored?.GetValue(ml) as int[]; } catch { }
                        try { visibleArr = _fMapLayersVisible?.GetValue(ml) as int[]; } catch { }
                    }
                }
                var curLevel = DXLevel.Current;
                if (curLevel != null)
                    GameBridge.TryGetGeneratedLevelContext(curLevel, out _, out _, out layerTerrain, out layerObjects, out _, out _);
                try { activityGrid = (_pLayerActivity ?? (_pLayerActivity = AccessTools.Property(ls.GetType(), "LayerActivity")))?.GetValue(ls) as int[,]; } catch { }

                noiseMul = ResolveMapThemeNoiseMultiplier(ls);

                // Decay building damage reflex map aligned to micro_sandbox.py 0.25s half-life (exact v2_12 parity across 1x-4x sim speeds)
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
                allVisibleEnemies = new List<EnemyObsItem>(128);
                doomBuildings = new List<PointF>(8);

                var ents = game.Entities;
                if (ents == null) return;

                foreach (DXEntity e in ents)
                {
                    if (e == null || e.Disposed || (e.ID & 0x8000000000000000UL) != 0) continue;
                    string tn = e.GetType().Name;
                    if (tn.IndexOf("Proyectile", StringComparison.OrdinalIgnoreCase) >= 0
                        || tn.IndexOf("Projectile", StringComparison.OrdinalIgnoreCase) >= 0)
                        continue;

                    if (GameBridge.IsPlayerEntity(e))
                    {
                        if (GameBridge.HasComponent(e, GameBridge.TypeCMovable)) continue;
                        if (multiFaction && !FactionOwnershipTracker.CanPlayerControl(localPid, e)) continue;
                        int bhp = GameBridge.GetLifeValue(e);
                        if (bhp <= 0) continue;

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
                            ownTraps.Add(new BldgObsItem
                            {
                                Id = e.ID,
                                X = e.Position.X,
                                Y = e.Position.Y,
                                HpRatio = Clamp(bhp / Math.Max(1f, maxHp), 0f, 1f),
                                UnderAtk = 0f,
                                KindCode = -1.0f
                            });
                            continue;
                        }
                        float kindCode = (tn == "Ballista" || tn == "ShockingTower" || tn == "Executor") ? 0.5f : 0.0f;
                        _buildingUnderAttack.TryGetValue(e.ID, out float ua);
                        ownBuildings.Add(new BldgObsItem
                        {
                            Id = e.ID,
                            X = e.Position.X,
                            Y = e.Position.Y,
                            HpRatio = Clamp(bhp / Math.Max(1f, maxHp), 0f, 1f),
                            UnderAtk = ua,
                            KindCode = kindCode
                        });
                        continue;
                    }

                    // Strict Fog-of-War check (fail-closed): never observe unexplored black-fog cells!
                    int ex = Math.Max(0, Math.Min(nCells - 1, e.CellX));
                    int ey = Math.Max(0, Math.Min(nCells - 1, e.CellY));
                    int cellIdx = ey * nCells + ex;
                    bool isExplored = fullReveal || (exploredArr != null && cellIdx >= 0 && cellIdx < exploredArr.Length && exploredArr[cellIdx] != UnexploredArgb);
                    if (!isExplored) continue;

                    if (_typeZombie != null && _typeZombie.IsInstanceOfType(e))
                    {
                        int zHp = GameBridge.GetLifeValue(e);
                        if (zHp <= 0) continue;
                        bool isWatched = fullReveal || (visibleArr != null && cellIdx >= 0 && cellIdx < visibleArr.Length && visibleArr[cellIdx] != ShadowUnwatchedArgb);
                        // In fog-of-war, unwatched roaming zombies shouldn't be tracked unless currently in active vision!
                        if (!isWatched) continue;

                        float zHpRatio = 1.0f;
                        try
                        {
                            object lifeObj = GameBridge.GetLifeObject(e);
                            if (lifeObj != null)
                            {
                                if (_pLifeDamage == null)
                                    _pLifeDamage = lifeObj.GetType().GetProperty("Damage", BindingFlags.Public | BindingFlags.Instance);
                                if (_pLifeDamage != null)
                                {
                                    int dmg = Math.Max(0, Convert.ToInt32(_pLifeDamage.GetValue(lifeObj)));
                                    int maxHp = zHp + dmg;
                                    if (maxHp > 0)
                                        zHpRatio = Clamp((float)zHp / maxHp, 0.01f, 1.0f);
                                }
                            }
                        }
                        catch { }

                        int zt = 0;
                        if (tn.Contains("Mutant")) zt = 6;
                        else if (tn.Contains("Giant")) zt = 7;
                        else if (tn.StartsWith("ZombieWeak", StringComparison.Ordinal)) zt = 0;
                        else if (tn.StartsWith("ZombieMedium", StringComparison.Ordinal) || tn.StartsWith("ZombieWorker", StringComparison.Ordinal)) zt = 1;
                        else if (tn.StartsWith("ZombieDressed", StringComparison.Ordinal)) zt = 2;
                        else if (tn.StartsWith("ZombieStrong", StringComparison.Ordinal)) zt = 3;
                        else if (tn == "ZombieVenom") zt = 4;
                        else if (tn == "ZombieHarpy") zt = 5;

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

                            // Dual-horizon anchor velocity catches slow creeping Walkers (0.13..0.40 c/s) reliably!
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

                        allVisibleEnemies.Add(new EnemyObsItem
                        {
                            Id = e.ID,
                            X = ep.X,
                            Y = ep.Y,
                            EType = LiveZtToEType[zt],
                            HpRatio = zHpRatio,
                            Watched = 1f,
                            Vx = vx,
                            Vy = vy
                        });
                    }
                    else if (_typeInfectionNest != null && e.Components != null)
                    {
                        for (int c = 0; c < e.Components.Count; c++)
                        {
                            if (e.Components[c] != null && _typeInfectionNest.IsInstanceOfType(e.Components[c]))
                            {
                                doomBuildings.Add(e.Position);
                                break;
                            }
                        }
                    }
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
                    ownBuildings, ownTraps, ownWalls, allVisibleEnemies, doomBuildings,
                    exploredArr, activityGrid, layerTerrain, layerObjects);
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
            List<EnemyObsItem> allVisibleEnemies,
            List<PointF> doomBuildings,
            int[] exploredArr,
            int[,] activityGrid,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects)
        {
            var units = new List<UnitObsItem>(sq.UnitIds.Count);
            int actW = activityGrid != null ? activityGrid.GetLength(0) : 0;
            int actH = activityGrid != null ? activityGrid.GetLength(1) : 0;

            foreach (ulong uid in sq.UnitIds)
            {
                // Skip units currently suspended by manual right-click move
                if (_manualSuspendUntilGameMs.TryGetValue(uid, out long suspUntil))
                {
                    if (nowGameMs < suspUntil) continue;
                    _manualSuspendUntilGameMs.Remove(uid);
                }

                DXEntity e = game.GetEntityByID(uid);
                if (e == null || e.Disposed || !e.InScene) continue; // Garrisoned inside tower -> !e.InScene -> cleanly suspended!
                if (e.SceneObject != null && !e.SceneObject.Visible) continue;
                if (IsUnitEnRouteToTower(game, e)) continue;         // En route to garrison tower via F or RMB -> never pull back!
                int hp = GameBridge.GetLifeValue(e);
                if (hp <= 0) continue;

                ClassifyFriendlyUnit(e.GetType().Name, out int utIdx, out bool noKiteTank, out float exactRange, out float fallbackMaxHp, out float windupReq, out float cdReq);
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

            // Handle active Silence Retreat state completion or steady pure-move pull-back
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

            PointF anchorHome = (sq.Mode == AdjutantSquadMode.SemiAuto && sq.HasCustomSector)
                ? sq.SectorCenter
                : (sq.Mode == AdjutantSquadMode.LocalAssist && sq.HasLocalAnchor ? sq.LocalAnchor : ccHome);

            // Filter buildings & enemies by squad mode / defense sector radius (12..36 cells)
            var sectorBldgs = new List<BldgObsItem>(ownBuildings.Count);
            if (sq.Mode == AdjutantSquadMode.SemiAuto && sq.HasCustomSector)
            {
                float r2 = sq.SectorRadius * sq.SectorRadius;
                for (int i = 0; i < ownBuildings.Count; i++)
                {
                    BldgObsItem b = ownBuildings[i];
                    float dx = b.X - sq.SectorCenter.X;
                    float dy = b.Y - sq.SectorCenter.Y;
                    if (dx * dx + dy * dy <= r2)
                        sectorBldgs.Add(b);
                }
            }
            else
            {
                sectorBldgs.AddRange(ownBuildings);
            }

            var enemies = new List<EnemyObsItem>(allVisibleEnemies.Count);
            for (int i = 0; i < allVisibleEnemies.Count; i++)
            {
                EnemyObsItem e = allVisibleEnemies[i];
                if (sq.Mode == AdjutantSquadMode.SemiAuto && sq.HasCustomSector)
                {
                    float allowR = sq.SectorRadius + 9.0f;
                    float dx = e.X - sq.SectorCenter.X;
                    float dy = e.Y - sq.SectorCenter.Y;
                    float d2Sector = dx * dx + dy * dy;
                    float dxU = e.X - squadCentroid.X;
                    float dyU = e.Y - squadCentroid.Y;
                    if (d2Sector > allowR * allowR && (dxU * dxU + dyU * dyU) > 16f * 16f)
                        continue;
                }
                else if (sq.Mode == AdjutantSquadMode.LocalAssist)
                {
                    float dxU = e.X - squadCentroid.X;
                    float dyU = e.Y - squadCentroid.Y;
                    if (dxU * dxU + dyU * dyU > 26f * 26f)
                        continue;
                }
                enemies.Add(e);
            }

            // Select top 8 buildings (Slot 0 = CC or Sector Center, Slots 1..7 = exposed/threatened perimeter buildings)
            PointF[] bPos = new PointF[TacticalMicroPolicyNet.KBldg];
            float[] bHpR = new float[TacticalMicroPolicyNet.KBldg];
            float[] bUAtk = new float[TacticalMicroPolicyNet.KBldg];
            float[] bKindCode = new float[TacticalMicroPolicyNet.KBldg];
            bool[] bMask = new bool[TacticalMicroPolicyNet.KBldg];

            bPos[0] = (sq.Mode == AdjutantSquadMode.SemiAuto && sq.HasCustomSector) ? sq.SectorCenter : ccHome;
            bHpR[0] = ccHpRatio;
            bUAtk[0] = (sq.Mode == AdjutantSquadMode.SemiAuto && sq.HasCustomSector) ? 0f : ccUnderAtk;
            bKindCode[0] = 1.0f;
            bMask[0] = true;

            for (int i = 0; i < sectorBldgs.Count; i++)
            {
                BldgObsItem b = sectorBldgs[i];
                float dCc = Hypot(b.X - bPos[0].X, b.Y - bPos[0].Y);
                float minEd = 40f;
                for (int ei = 0; ei < enemies.Count; ei++)
                {
                    float dx = b.X - enemies[ei].X;
                    float dy = b.Y - enemies[ei].Y;
                    float d = Hypot(dx, dy);
                    float effD = d;
                    if (d > 0.25f)
                    {
                        float app = (enemies[ei].Vx * dx + enemies[ei].Vy * dy) / d;
                        if (app >= 0.10f) effD -= 5.0f;
                    }
                    if (effD < minEd) minEd = effD;
                }
                float turretBon = (b.KindCode > 0.25f && minEd <= 22f) ? 6.0f : 0f;
                b.Score = b.UnderAtk * 50f + Math.Max(0f, 22f - Math.Max(0f, minEd)) * 2.0f + Math.Min(22f, dCc) * 0.45f + turretBon;
                b.Angle = (float)Math.Atan2(b.Y - bPos[0].Y, b.X - bPos[0].X);
                sectorBldgs[i] = b;
            }

            // Aggregate TrapStakes/TrapBlades strictly within this squad's sector into ONE dedicated kill-zone token
            bool hasTrapToken = false;
            BldgObsItem trapToken = default;
            if (ownTraps != null && ownTraps.Count > 0)
            {
                bool useSector = sq.Mode == AdjutantSquadMode.SemiAuto && sq.HasCustomSector;
                float tr2 = sq.SectorRadius * sq.SectorRadius;
                int tCnt = 0;
                float tSumX = 0f, tSumY = 0f, tSumHpR = 0f;
                ulong tFirstId = 0UL;
                for (int i = 0; i < ownTraps.Count; i++)
                {
                    BldgObsItem tr = ownTraps[i];
                    if (useSector)
                    {
                        float dx = tr.X - sq.SectorCenter.X;
                        float dy = tr.Y - sq.SectorCenter.Y;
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

            int maxCivil = hasTrapToken ? (TacticalMicroPolicyNet.KBldg - 2) : (TacticalMicroPolicyNet.KBldg - 1);
            sectorBldgs.Sort((a, b) => b.Score.CompareTo(a.Score));
            var chosenB = new List<BldgObsItem>(maxCivil);
            for (int i = 0; i < sectorBldgs.Count && chosenB.Count < maxCivil; i++)
            {
                BldgObsItem cand = sectorBldgs[i];
                if (cand.UnderAtk < 0.25f)
                {
                    bool tooClose = false;
                    for (int c = 0; c < chosenB.Count; c++)
                    {
                        float ddx = cand.X - chosenB[c].X;
                        float ddy = cand.Y - chosenB[c].Y;
                        double dAng = Math.Abs(Math.Atan2(Math.Sin(cand.Angle - chosenB[c].Angle), Math.Cos(cand.Angle - chosenB[c].Angle)));
                        if (ddx * ddx + ddy * ddy < 42.25f || dAng < 0.62)
                        {
                            tooClose = true;
                            break;
                        }
                    }
                    if (tooClose) continue;
                }
                chosenB.Add(cand);
            }
            for (int i = 0; i < sectorBldgs.Count && chosenB.Count < maxCivil; i++)
            {
                BldgObsItem cand = sectorBldgs[i];
                bool exists = false;
                for (int c = 0; c < chosenB.Count; c++)
                {
                    if (chosenB[c].Id == cand.Id || (cand.UnderAtk < 0.25f && ((cand.X - chosenB[c].X) * (cand.X - chosenB[c].X) + (cand.Y - chosenB[c].Y) * (cand.Y - chosenB[c].Y)) < 16f))
                    {
                        exists = true;
                        break;
                    }
                }
                if (!exists) chosenB.Add(cand);
            }
            for (int i = 0; i < chosenB.Count; i++)
            {
                bPos[i + 1] = new PointF(chosenB[i].X, chosenB[i].Y);
                bHpR[i + 1] = chosenB[i].HpRatio;
                bUAtk[i + 1] = chosenB[i].UnderAtk;
                bKindCode[i + 1] = chosenB[i].KindCode;
                bMask[i + 1] = true;
            }
            if (hasTrapToken)
            {
                int ti = Math.Min(TacticalMicroPolicyNet.KBldg - 1, chosenB.Count + 1);
                bPos[ti] = new PointF(trapToken.X, trapToken.Y);
                bHpR[ti] = trapToken.HpRatio;
                bUAtk[ti] = 0f;
                bKindCode[ti] = -1.0f;
                bMask[ti] = true;
            }

            // Compute enemy awake & building proximity stats (with proactive pre-contact approach detection!)
            int mE = enemies.Count;
            float[] bMinED = new float[TacticalMicroPolicyNet.KBldg];
            for (int b = 0; b < TacticalMicroPolicyNet.KBldg; b++) bMinED[b] = 999f;
            int awakeCount = 0;
            bool anyBldgHit = false;
            for (int b = 0; b < TacticalMicroPolicyNet.KBldg; b++)
                if (bMask[b] && bKindCode[b] > -0.5f && bUAtk[b] > 0.2f) anyBldgHit = true;

            for (int ei = 0; ei < mE; ei++)
            {
                EnemyObsItem eo = enemies[ei];
                float minBD = 999f;
                int nearBIdx = 0;
                for (int b = 0; b < TacticalMicroPolicyNet.KBldg; b++)
                {
                    if (!bMask[b]) continue;
                    float d = Hypot(eo.X - bPos[b].X, eo.Y - bPos[b].Y);
                    if (d < bMinED[b]) bMinED[b] = d;
                    if (bKindCode[b] > -0.5f && d < minBD)
                    {
                        minBD = d;
                        nearBIdx = b;
                    }
                }
                float minUD = 999f;
                for (int ui = 0; ui < n; ui++)
                {
                    float d = Hypot(eo.X - units[ui].X, eo.Y - units[ui].Y);
                    if (d < minUD) minUD = d;
                }
                float spd = Hypot(eo.Vx, eo.Vy);
                float approachSpd = 0f;
                if (minBD < 900f)
                {
                    float tbx = bPos[nearBIdx].X - eo.X;
                    float tby = bPos[nearBIdx].Y - eo.Y;
                    approachSpd = (eo.Vx * tbx + eo.Vy * tby) / Math.Max(0.5f, minBD);
                }
                bool approachingBldg = minBD <= 16.0f && approachSpd >= 0.10f;
                float aggro = EnemyAggroRange[eo.EType];
                eo.MinBldgDist = minBD;
                eo.Awake = spd >= 0.22f || approachingBldg || eo.HpRatio < 0.99f || minUD <= aggro || minBD <= (aggro + 1.5f) || sq.WeaponsFree;
                if (eo.Awake) awakeCount++;
                enemies[ei] = eo;
            }

            float globalMinEB = 999f;
            int topBI = 0;
            float topBThreat = -10f;
            for (int b = 0; b < TacticalMicroPolicyNet.KBldg; b++)
            {
                if (!bMask[b] || bKindCode[b] < -0.5f) continue;
                if (bMinED[b] < globalMinEB) globalMinEB = bMinED[b];
                float thr = Clamp((16f - bMinED[b]) / 16f, 0f, 1f) + bUAtk[b] * 1.5f;
                if (thr > topBThreat)
                {
                    topBThreat = thr;
                    topBI = b;
                }
            }
            bool hasActiveThreat = anyBldgHit || awakeCount > 0 || globalMinEB <= 11.5f;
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
                // Step long waypoints at ~13 cells so rel_g stays cleanly unclipped
                float dxG = rawAnchor.X - squadCentroid.X;
                float dyG = rawAnchor.Y - squadCentroid.Y;
                float dG = (float)Math.Sqrt(dxG * dxG + dyG * dyG);
                if (dG > 14f)
                    goalPos = new PointF(squadCentroid.X + dxG / dG * 13f, squadCentroid.Y + dyG / dG * 13f);
                else
                    goalPos = rawAnchor;
                macroUrgency = 0.65f;
            }
            else
            {
                goalType = TacticalMicroPolicyNet.GoalPatrolDefend;
                goalPos = bPos[0];
                macroUrgency = 0.50f;
            }

            // Precompute global threat order of enemies
            int[] thrOrder = new int[mE];
            for (int ei = 0; ei < mE; ei++) thrOrder[ei] = ei;
            Array.Sort(thrOrder, (a, b) =>
            {
                float ta = enemies[a].MinBldgDist - (enemies[a].Awake ? 4f : 0f);
                float tb = enemies[b].MinBldgDist - (enemies[b].Awake ? 4f : 0f);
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
            Array.Clear(_atBuf, 0, n * TacticalMicroPolicyNet.KAlly * TacticalMicroPolicyNet.AllyFeatDim);
            Array.Clear(_amBuf, 0, n * TacticalMicroPolicyNet.KAlly);
            Array.Clear(_btBuf, 0, n * TacticalMicroPolicyNet.KBldg * TacticalMicroPolicyNet.BldgFeatDim);
            Array.Clear(_bmBuf, 0, n * TacticalMicroPolicyNet.KBldg);

            int[] nearIdxScratch = new int[mE];
            int[] allyIdxScratch = new int[n];

            float effFireDt = Clamp(dtSec, 0.05f, 1.5f);
            for (int i = 0; i < n; i++)
            {
                UnitObsItem u = units[i];
                bool enemyInRange = false;
                for (int ei = 0; ei < mE; ei++)
                {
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

                // 8-ray terrain/object passability
                for (int r = 0; r < 8; r++)
                {
                    float c = Dir8Cos[r], sn = Dir8Sin[r];
                    int clearCnt = 0;
                    for (int s = 0; s < 3; s++)
                    {
                        int ix = (int)Math.Round(u.X + c * RayDists[s]);
                        int iy = (int)Math.Round(u.Y + sn * RayDists[s]);
                        if (IsCellPassableLive(layerTerrain, layerObjects, nCells, ix, iy))
                            clearCnt++;
                    }
                    _sfBuf[sfOff + 13 + r] = clearCnt / 3f;
                }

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
                _sfBuf[sfOff + 34] = Clamp(awakeCount / 30f, 0f, 1.5f);
                _sfBuf[sfOff + 35] = sq.WeaponsFree ? 1.0f : 0.0f;
                _sfBuf[sfOff + 36] = noiseMul * 0.5f;
                _sfBuf[sfOff + 37] = Clamp(globalMinEB / 20f, 0f, 1.5f);

                // Top-16 enemies (0..7 nearest self, 8..15 base-threatening)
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
                        FillEnemyToken(i, sl, nearIdxScratch[sl], u, enemies, units);

                    if (sq.Mode == AdjutantSquadMode.SemiAuto)
                    {
                        int thrFilled = 0;
                        for (int ti = 0; ti < mE && thrFilled < 8; ti++)
                        {
                            int candEi = thrOrder[ti];
                            bool dup = false;
                            for (int sl = 0; sl < nearCount; sl++)
                            {
                                if (nearIdxScratch[sl] == candEi) { dup = true; break; }
                            }
                            if (dup) continue;
                            FillEnemyToken(i, 8 + thrFilled, candEi, u, enemies, units);
                            thrFilled++;
                        }
                    }
                }

                // Top-8 nearest allies
                if (n > 1)
                {
                    int cntA = 0;
                    for (int ai = 0; ai < n; ai++)
                    {
                        if (ai != i) allyIdxScratch[cntA++] = ai;
                    }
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

                    ApplyActionProjectionMasks(sq, units[idx], ownWalls, enemies, hasActiveThreat, _logitsBuf, lgOff);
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
                        for (int ei = 0; ei < mE; ei++)
                        {
                            if (!enemies[ei].Awake && enemies[ei].MinBldgDist > 11.5f) continue;
                            float ddx = enemies[ei].X - units[idx].X;
                            float ddy = enemies[ei].Y - units[idx].Y;
                            float d2 = ddx * ddx + ddy * ddy;
                            if (d2 < bestActD2) { bestActD2 = d2; bestActEi = ei; }
                        }
                        if (bestActEi >= 0)
                        {
                            PointF ep = new PointF(enemies[bestActEi].X, enemies[bestActEi].Y);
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
                    ApplyActionProjectionMasks(sq, units[i], ownWalls, enemies, hasActiveThreat, _logitsBuf, lgOff);
                    chosenActs[i] = ArgMax(_logitsBuf, lgOff, TacticalMicroPolicyNet.NumMicroActions);
                }
            }

            // Track quiet-period perimeter building coverage so calm SemiAuto Rangers fan out evenly across exposed flanks
            float[] quietBAssign = new float[TacticalMicroPolicyNet.KBldg];
            if (sq.Mode == AdjutantSquadMode.SemiAuto)
            {
                for (int ui = 0; ui < n; ui++)
                {
                    for (int bi = 1; bi < TacticalMicroPolicyNet.KBldg; bi++)
                    {
                        if (!bMask[bi]) continue;
                        float ddx = bPos[bi].X - units[ui].X;
                        float ddy = bPos[bi].Y - units[ui].Y;
                        if (ddx * ddx + ddy * ddy <= 64f)
                            quietBAssign[bi] += 1.0f;
                    }
                }
            }

            // Decode & batch windup-safe commands
            var prioStrongIds = new List<ulong>();
            var prioNearIds = new List<ulong>();
            var stopIds = new List<ulong>();
            var movBatches = new Dictionary<int, (PointF Target, List<ulong> Ids)>();
            var atkBatches = new Dictionary<int, (PointF Target, List<ulong> Ids)>();

            for (int i = 0; i < n; i++)
            {
                UnitObsItem u = units[i];
                int act = chosenActs[i];

                // Respect player A-move forward march grace unless immediate danger
                if (_manualPushGraceUntilGameMs.TryGetValue(u.Id, out long graceUntil) && nowGameMs < graceUntil && !anyBldgHit)
                {
                    float minED = 999f;
                    for (int ei = 0; ei < mE; ei++)
                    {
                        float d = Hypot(enemies[ei].X - u.X, enemies[ei].Y - u.Y);
                        if (d < minED) minED = d;
                    }
                    if (minED > 8.5f) continue;
                }

                if (act == TacticalMicroPolicyNet.ActSetStrongest)
                {
                    if (_cmdIdTargetStrongest != 0 && (!_unitTargetPriority.TryGetValue(u.Id, out byte curP) || curP != 1))
                    {
                        prioStrongIds.Add(u.Id);
                        _unitTargetPriority[u.Id] = 1;
                    }
                    continue;
                }
                if (act == TacticalMicroPolicyNet.ActSetNearest)
                {
                    if (_cmdIdTargetNearest != 0 && _unitTargetPriority.TryGetValue(u.Id, out byte curP) && curP != 0)
                    {
                        prioNearIds.Add(u.Id);
                        _unitTargetPriority[u.Id] = 0;
                    }
                    continue;
                }
                if (act == TacticalMicroPolicyNet.ActHoldFire)
                {
                    if (_unitLastOrder.TryGetValue(u.Id, out var prev) && prev.Kind == 1 && (nowGameMs - prev.GameMs) >= 900L)
                    {
                        stopIds.Add(u.Id);
                        RecordIssuedOrder(u.Id, 3, u.X, u.Y, nowGameMs);
                    }
                    continue;
                }

                if (act >= TacticalMicroPolicyNet.ActMove0 && act < TacticalMicroPolicyNet.ActMove0 + 8)
                {
                    int dir = act - TacticalMicroPolicyNet.ActMove0;
                    float tx = u.X + Dir8Cos[dir] * 4.5f;
                    float ty = u.Y + Dir8Sin[dir] * 4.5f;
                    PointF safePt = ClampTargetWithGuardrails(sq, u, new PointF(tx, ty), anchorHome, nCells, exploredArr, doomBuildings);
                    long cdMs = u.HpRatio < 0.55f ? 650L : 1250L;
                    if (CanIssueUnitCmd(u.Id, 1, safePt.X, safePt.Y, nowGameMs, cdMs, 2.0f))
                        AddToSpatialBatch(movBatches, safePt, u.Id);
                    continue;
                }

                if (act == TacticalMicroPolicyNet.ActAttackNearest)
                {
                    if (mE > 0)
                    {
                        float minAll = 999f;
                        int nearAllIdx = 0;
                        int bestActIdx = -1;
                        float bestActD = 999f;
                        bool anyActiveNearFire = false;
                        for (int ei = 0; ei < mE; ei++)
                        {
                            float d = Hypot(enemies[ei].X - u.X, enemies[ei].Y - u.Y);
                            if (d < minAll) { minAll = d; nearAllIdx = ei; }
                            bool isAct = enemies[ei].Awake || enemies[ei].MinBldgDist <= 11.5f;
                            if (isAct && d <= u.Range + 2.5f) anyActiveNearFire = true;
                            if (isAct && d < bestActD)
                            {
                                bestActD = d;
                                bestActIdx = ei;
                            }
                        }

                        // Early loud Soldier noise discipline (works on VO 900% noiseMul=1.0 & DS 1.3):
                        // if a sleeper is near firing range and no awake threat needs stopping, tuck silently behind bPos[0]
                        if (sq.Mode == AdjutantSquadMode.SemiAuto && !sq.WeaponsFree && u.UnitTypeIdx == 1 && n <= 8
                            && minAll <= (u.Range + 2.5f) && !anyActiveNearFire)
                        {
                            float dxAway = bPos[0].X - enemies[nearAllIdx].X;
                            float dyAway = bPos[0].Y - enemies[nearAllIdx].Y;
                            float da = Math.Max(1f, Hypot(dxAway, dyAway));
                            PointF leePt = ClampTargetWithGuardrails(sq, u, new PointF(bPos[0].X + dxAway / da * 3.8f, bPos[0].Y + dyAway / da * 3.8f), anchorHome, nCells, exploredArr, doomBuildings);
                            if (Hypot(leePt.X - u.X, leePt.Y - u.Y) > 1.8f && CanIssueUnitCmd(u.Id, 1, leePt.X, leePt.Y, nowGameMs, 1800L, 2.2f))
                                AddToSpatialBatch(movBatches, leePt, u.Id);
                            continue;
                        }

                        if (minAll <= u.Range)
                        {
                            // If previously on pure Move/Kite order, issue Stop once so unit halts and fires immediately!
                            if (_unitLastOrder.TryGetValue(u.Id, out var prevM) && prevM.Kind == 1 && (nowGameMs - prevM.GameMs) >= 350L)
                            {
                                stopIds.Add(u.Id);
                                RecordIssuedOrder(u.Id, 3, u.X, u.Y, nowGameMs);
                            }
                            continue;
                        }
                        if (bestActIdx >= 0)
                        {
                            PointF safePt = ClampTargetWithGuardrails(sq, u, new PointF(enemies[bestActIdx].X, enemies[bestActIdx].Y), anchorHome, nCells, exploredArr, doomBuildings);
                            if (CanIssueUnitCmd(u.Id, 2, safePt.X, safePt.Y, nowGameMs, 1000L, 2.5f))
                                AddToSpatialBatch(atkBatches, safePt, u.Id);
                            continue;
                        }
                    }

                    // Quiet-period perimeter fan-out fallback: when no awake threat exists, fan SemiAuto Rangers across least-guarded outer buildings
                    if (sq.Mode == AdjutantSquadMode.SemiAuto && u.UnitTypeIdx == 0)
                    {
                        int bestBi = -1;
                        float bestAssign = float.MaxValue;
                        float bestTie = float.MaxValue;
                        for (int bi = 1; bi < TacticalMicroPolicyNet.KBldg; bi++)
                        {
                            if (!bMask[bi] || bKindCode[bi] < -0.25f) continue;
                            float asg = quietBAssign[bi];
                            float tie = Hypot(bPos[bi].X - u.X, bPos[bi].Y - u.Y) * 0.08f;
                            if (asg < bestAssign || (Math.Abs(asg - bestAssign) < 1e-4f && tie < bestTie))
                            {
                                bestAssign = asg;
                                bestTie = tie;
                                bestBi = bi;
                            }
                        }
                        if (bestBi >= 1)
                        {
                            quietBAssign[bestBi] += 1.0f;
                            float dbx = bPos[bestBi].X - bPos[0].X;
                            float dby = bPos[bestBi].Y - bPos[0].Y;
                            float db = Math.Max(1f, Hypot(dbx, dby));
                            float offB = bKindCode[bestBi] > 0.25f ? -1.8f : 4.5f;
                            PointF fanPt = ClampTargetWithGuardrails(sq, u, new PointF(bPos[bestBi].X + dbx / db * offB, bPos[bestBi].Y + dby / db * offB), anchorHome, nCells, exploredArr, doomBuildings);
                            if (Hypot(fanPt.X - u.X, fanPt.Y - u.Y) > 3.2f && CanIssueUnitCmd(u.Id, 2, fanPt.X, fanPt.Y, nowGameMs, 2400L, 3.2f))
                                AddToSpatialBatch(atkBatches, fanPt, u.Id);
                        }
                    }
                    continue;
                }

                if (act == TacticalMicroPolicyNet.ActMoveGoal)
                {
                    if (Hypot(goalPos.X - u.X, goalPos.Y - u.Y) <= 3.5f)
                        continue;
                    PointF safePt = ClampTargetWithGuardrails(sq, u, goalPos, anchorHome, nCells, exploredArr, doomBuildings);
                    if (CanIssueUnitCmd(u.Id, 2, safePt.X, safePt.Y, nowGameMs, 1800L, 3.5f))
                        AddToSpatialBatch(atkBatches, safePt, u.Id);
                    continue;
                }

                if (act >= TacticalMicroPolicyNet.ActEngageEnemy0 && act < TacticalMicroPolicyNet.ActGuardBldg0)
                {
                    int slot = act - TacticalMicroPolicyNet.ActEngageEnemy0;
                    int eMaskIdx = i * TacticalMicroPolicyNet.KEnemy + slot;
                    if (!_emBuf[eMaskIdx])
                        continue;
                    PointF ep = _topEnemyXyBuf[eMaskIdx];
                    int eOff = eMaskIdx * TacticalMicroPolicyNet.EnemyFeatDim;
                    bool isTgtAwake = _etBuf[eOff + 5] > 0.5f;
                    float tgtBDist = _etBuf[eOff + 10] * 20f;

                    if (sq.Mode == AdjutantSquadMode.SemiAuto && !sq.WeaponsFree && n <= 8 && !isTgtAwake)
                    {
                        if (u.UnitTypeIdx == 1 && tgtBDist > 11.0f)
                        {
                            bool hasLocalAwake = false;
                            for (int ei = 0; ei < mE; ei++)
                            {
                                if ((enemies[ei].Awake || enemies[ei].MinBldgDist <= 11.5f)
                                    && Hypot(enemies[ei].X - u.X, enemies[ei].Y - u.Y) <= u.Range + 4.0f)
                                {
                                    hasLocalAwake = true;
                                    break;
                                }
                            }
                            if (!hasLocalAwake)
                            {
                                float dxAway = bPos[0].X - ep.X;
                                float dyAway = bPos[0].Y - ep.Y;
                                float da = Math.Max(1f, Hypot(dxAway, dyAway));
                                PointF leePt = ClampTargetWithGuardrails(sq, u, new PointF(bPos[0].X + dxAway / da * 3.8f, bPos[0].Y + dyAway / da * 3.8f), anchorHome, nCells, exploredArr, doomBuildings);
                                if (Hypot(leePt.X - u.X, leePt.Y - u.Y) > 1.8f && CanIssueUnitCmd(u.Id, 1, leePt.X, leePt.Y, nowGameMs, 1800L, 2.2f))
                                    AddToSpatialBatch(movBatches, leePt, u.Id);
                                continue;
                            }
                        }
                        if (hasActiveThreat && tgtBDist > 11.5f && mE > 0)
                        {
                            int bestActEi = -1;
                            float bestActD = float.MaxValue;
                            for (int ei = 0; ei < mE; ei++)
                            {
                                if (!enemies[ei].Awake && enemies[ei].MinBldgDist > 11.5f) continue;
                                float d = Hypot(enemies[ei].X - u.X, enemies[ei].Y - u.Y);
                                if (d < bestActD) { bestActD = d; bestActEi = ei; }
                            }
                            if (bestActEi >= 0)
                                ep = new PointF(enemies[bestActEi].X, enemies[bestActEi].Y);
                        }
                    }

                    if (Hypot(ep.X - u.X, ep.Y - u.Y) <= u.Range)
                    {
                        if (_unitLastOrder.TryGetValue(u.Id, out var prevM) && prevM.Kind == 1 && (nowGameMs - prevM.GameMs) >= 350L)
                        {
                            stopIds.Add(u.Id);
                            RecordIssuedOrder(u.Id, 3, u.X, u.Y, nowGameMs);
                        }
                        continue; // In firing range -> never interrupt attack windup!
                    }
                    PointF safePt = ClampTargetWithGuardrails(sq, u, ep, anchorHome, nCells, exploredArr, doomBuildings);
                    if (CanIssueUnitCmd(u.Id, 2, safePt.X, safePt.Y, nowGameMs, 1000L, 2.5f))
                        AddToSpatialBatch(atkBatches, safePt, u.Id);
                    continue;
                }

                if (act >= TacticalMicroPolicyNet.ActGuardBldg0 && act < TacticalMicroPolicyNet.ActGuardBldg0 + TacticalMicroPolicyNet.KBldg)
                {
                    int slot = act - TacticalMicroPolicyNet.ActGuardBldg0;
                    if (!bMask[slot]) continue;
                    PointF bp = bPos[slot];
                    float tx, ty;
                    if (slot == 0)
                    {
                        float dux, duy;
                        if (u.UnitTypeIdx >= 1 && !sq.WeaponsFree && mE > 0)
                        {
                            int nearEi = 0;
                            float nearD2 = float.MaxValue;
                            for (int ei = 0; ei < mE; ei++)
                            {
                                float d2 = (enemies[ei].X - bp.X) * (enemies[ei].X - bp.X) + (enemies[ei].Y - bp.Y) * (enemies[ei].Y - bp.Y);
                                if (d2 < nearD2) { nearD2 = d2; nearEi = ei; }
                            }
                            dux = bp.X - enemies[nearEi].X;
                            duy = bp.Y - enemies[nearEi].Y;
                        }
                        else
                        {
                            dux = u.X - bp.X;
                            duy = u.Y - bp.Y;
                        }
                        float du = Math.Max(1f, Hypot(dux, duy));
                        float rCc = u.UnitTypeIdx >= 1 ? 3.6f : 4.2f;
                        tx = bp.X + dux / du * rCc;
                        ty = bp.Y + duy / du * rCc;
                    }
                    else
                    {
                        float dbx = bp.X - bPos[0].X, dby = bp.Y - bPos[0].Y;
                        float db = Math.Max(1f, Hypot(dbx, dby));
                        float kc = bKindCode[slot];
                        float offB = (kc < -0.5f || (kc > 0.25f && kc < 0.75f)) ? -1.8f : 4.5f;
                        tx = bp.X + dbx / db * offB;
                        ty = bp.Y + dby / db * offB;
                    }
                    PointF safePt = ClampTargetWithGuardrails(sq, u, new PointF(tx, ty), anchorHome, nCells, exploredArr, doomBuildings);
                    if (Hypot(safePt.X - u.X, safePt.Y - u.Y) <= 2.6f)
                        continue;
                    bool silentSoldierRetreat = slot == 0 && u.UnitTypeIdx == 1 && !sq.WeaponsFree && n <= 8;
                    byte ordKind = silentSoldierRetreat ? (byte)1 : (byte)2;
                    if (CanIssueUnitCmd(u.Id, ordKind, safePt.X, safePt.Y, nowGameMs, 1400L, 2.8f))
                        AddToSpatialBatch(silentSoldierRetreat ? movBatches : atkBatches, safePt, u.Id);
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
            }

            foreach (var kv in movBatches)
            {
                var ids = kv.Value.Ids;
                ids.Sort();
                DispatchGroupMove(ids.ToArray(), kv.Value.Target);
                for (int i = 0; i < ids.Count; i++)
                    RecordIssuedOrder(ids[i], 1, kv.Value.Target.X, kv.Value.Target.Y, nowGameMs);
            }

            foreach (var kv in atkBatches)
            {
                var ids = kv.Value.Ids;
                ids.Sort();
                DispatchGroupAttack(ids.ToArray(), kv.Value.Target);
                for (int i = 0; i < ids.Count; i++)
                    RecordIssuedOrder(ids[i], 2, kv.Value.Target.X, kv.Value.Target.Y, nowGameMs);
            }
        }

        private static void ApplyActionProjectionMasks(
            AdjutantSquad sq,
            in UnitObsItem u,
            List<PointF> ownWalls,
            List<EnemyObsItem> enemies,
            bool hasActiveThreat,
            float[] logits,
            int lgOff)
        {
            // 0. Mask provably no-op priority toggles & idle HoldFire freeze during active threats
            float minEd = 999f;
            for (int ei = 0; ei < enemies.Count; ei++)
            {
                float d = Hypot(enemies[ei].X - u.X, enemies[ei].Y - u.Y);
                if (d < minEd) minEd = d;
            }
            if (u.Prio > 0.5f || minEd > u.Range + 1.5f)
                logits[lgOff + TacticalMicroPolicyNet.ActSetStrongest] = -1e9f;
            if (u.Prio < 0.5f || minEd > u.Range + 1.5f)
                logits[lgOff + TacticalMicroPolicyNet.ActSetNearest] = -1e9f;

            bool nearWallHold = false;
            // 1. LocalAssist action-space projection: mask cross-base enemy threat pointers (21..28) & outer building pointers (29..36)
            if (sq.Mode == AdjutantSquadMode.LocalAssist)
            {
                for (int a = TacticalMicroPolicyNet.ActEngageEnemy0 + 8; a < TacticalMicroPolicyNet.NumMicroActions; a++)
                    logits[lgOff + a] = -1e9f;

                // Behind-wall stand-ground protection: if holding position right behind a friendly wall with enemies nearby,
                // forbid walking out around the gate/wall (including ActAttackNearest when enemy is out of range)!
                if (sq.LocalAnchorIsHold && ownWalls.Count > 0 && enemies.Count > 0)
                {
                    for (int w = 0; w < ownWalls.Count; w++)
                    {
                        float dx = ownWalls[w].X - u.X;
                        float dy = ownWalls[w].Y - u.Y;
                        if (dx * dx + dy * dy <= 9.0f) { nearWallHold = true; break; }
                    }
                    if (nearWallHold)
                    {
                        for (int dir = 0; dir < 8; dir++)
                            logits[lgOff + TacticalMicroPolicyNet.ActMove0 + dir] = -1e9f;
                        for (int esl = 0; esl < 8; esl++)
                            logits[lgOff + TacticalMicroPolicyNet.ActEngageEnemy0 + esl] = -1e9f;
                        logits[lgOff + TacticalMicroPolicyNet.ActMoveGoal] = -1e9f;
                        if (minEd > u.Range)
                            logits[lgOff + TacticalMicroPolicyNet.ActAttackNearest] = -1e9f;
                    }
                }
            }
            if (hasActiveThreat && minEd > u.Range && !nearWallHold)
                logits[lgOff + TacticalMicroPolicyNet.ActHoldFire] = -1e9f;

            // 2. Lucifer & Human Mutant anti-kite exemption: never kite backward and expose backline snipers!
            if (u.NoKiteTank)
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
            List<PointF> doomBuildings)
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
                    if (d2 < 169f) // < 13 cells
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

            return new PointF(Clamp(tx, 4f, nCells - 4f), Clamp(ty, 4f, nCells - 4f));
        }

        private static void FillEnemyToken(
            int unitIdx,
            int slot,
            int enemyIdx,
            in UnitObsItem u,
            List<EnemyObsItem> enemies,
            List<UnitObsItem> units)
        {
            EnemyObsItem eo = enemies[enemyIdx];
            int maskIdx = unitIdx * TacticalMicroPolicyNet.KEnemy + slot;
            _emBuf[maskIdx] = true;
            _topEnemyXyBuf[maskIdx] = new PointF(eo.X, eo.Y);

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

            int off = maskIdx * TacticalMicroPolicyNet.EnemyFeatDim;
            _etBuf[off + 0] = Clamp(rx / 24f, -1.5f, 1.5f);
            _etBuf[off + 1] = Clamp(ry / 24f, -1.5f, 1.5f);
            _etBuf[off + 2] = Clamp(ed / 24f, 0f, 1.5f);
            _etBuf[off + 3] = eo.EType / 5f;
            _etBuf[off + 4] = eo.HpRatio;
            _etBuf[off + 5] = eo.Awake ? 1.0f : 0.0f;
            _etBuf[off + 6] = eo.Watched;
            _etBuf[off + 7] = EnemyPriorityRank[eo.EType] / 7f;
            _etBuf[off + 8] = Clamp(eo.Vx / 5f, -1.5f, 1.5f);
            _etBuf[off + 9] = Clamp(eo.Vy / 5f, -1.5f, 1.5f);
            _etBuf[off + 10] = Clamp(eo.MinBldgDist / 20f, 0f, 1.5f);
            _etBuf[off + 11] = Clamp(alliesCloser / 4f, 0f, 1.5f);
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
                    if (_pLifeDamage == null)
                        _pLifeDamage = lifeObj.GetType().GetProperty("Damage", BindingFlags.Public | BindingFlags.Instance);
                    if (_pLifeDamage != null)
                    {
                        int dmg = Math.Max(0, Convert.ToInt32(_pLifeDamage.GetValue(lifeObj)));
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
            out float exactRange,
            out float fallbackMaxHp,
            out float windupSec,
            out float cooldownSec)
        {
            noKiteTank = false;
            if (string.Equals(typeName, "Ranger", StringComparison.Ordinal))
            {
                unitTypeIdx = 0;
                exactRange = 6.0f;
                fallbackMaxHp = 60f;
                windupSec = 0.20f;
                cooldownSec = 0.80f;
                return;
            }
            if (string.Equals(typeName, "SoldierRegular", StringComparison.Ordinal))
            {
                unitTypeIdx = 1;
                exactRange = 5.0f;
                fallbackMaxHp = 120f;
                windupSec = 0.20f;
                cooldownSec = 0.30f;
                return;
            }
            if (string.Equals(typeName, "Sniper", StringComparison.Ordinal))
            {
                unitTypeIdx = 2;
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
                exactRange = 2.0f;
                fallbackMaxHp = 800f;
                windupSec = 0.15f;
                cooldownSec = 0.35f;
                return;
            }
            if (string.Equals(typeName, "Titan", StringComparison.Ordinal))
            {
                unitTypeIdx = 3;
                exactRange = 9.0f;
                fallbackMaxHp = 800f;
                windupSec = 0.08f;
                cooldownSec = 0.12f;
                return;
            }
            if (string.Equals(typeName, "Thanatos", StringComparison.Ordinal))
            {
                unitTypeIdx = 3;
                exactRange = 10.0f;
                fallbackMaxHp = 250f;
                windupSec = 2.46f;
                cooldownSec = 0.54f;
                return;
            }
            unitTypeIdx = 1;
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
                return true; // Game clock rolled back on snapshot resync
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
