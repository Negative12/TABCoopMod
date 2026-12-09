using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;

namespace TABCoopMod.Determinism
{
    /// <summary>
    /// Stage 5A-5C: Deterministic far-field zombie dormancy, three-zone phase-congruent
    /// behaviour + CMovable LOD, and Physics Loop 1 (StartUpdatePhysics) resting-body bypass.
    ///
    /// Maintains a 16 KB L1-resident 4x4-cell ZombieWakeupField aligned 1:1 with vanilla
    /// ZXLevelState.LayerActivity[x &gt;&gt; 2, y &gt;&gt; 2] and enforces all 5 gameplay/engine safety
    /// invariants (Bosses Giant/Mutant, wounded/dead/attacked, AttackCommandCenter waves,
    /// ForcedActivityCell/memory targets, and The Silent Beholder / Radar Tower visibility).
    /// </summary>
    internal static class ZombieSimulationLodManager
    {
        private const int TileShift = 2; // 4x4 game cells per wakeup tile (matches LayerActivity)
        private const int MaxTileDim = 128; // Supports maps up to 512x512

        // Distance / activity bitmask flags stored per 4x4 tile
        private const byte TileFlag_Zone0Inner       = 0x01; // <= 3 tiles (~12-15 cells) around player units/walls
        private const byte TileFlag_Zone0Special     = 0x02; // <= 5 tiles (~20-23 cells) for Harpy/Venom
        private const byte TileFlag_Zone1Crowd       = 0x04; // <= 8 tiles (~32-35 cells) edge-defense & crowd queue
        private const byte TileFlag_InNoiseField     = 0x08; // <= 9 tiles (36 cells) around LayerActivity > 0
        private const byte TileFlag_SwarmPresence    = 0x10; // 3x3 tiles around AttackCommandCenter marching zombies

        private const byte SrcBit_Player = 0x01;
        private const byte SrcBit_Noise  = 0x02;

        // Zombie type classification
        private const byte ZombieKind_NotZombie      = 0;
        private const byte ZombieKind_BossExempt     = 1; // ZombieGiant, ZombieMutant
        private const byte ZombieKind_SpecialRanged  = 2; // ZombieHarpy, ZombieVenom
        private const byte ZombieKind_StandardMelee  = 3; // Weak, Medium, Worker, Dressed, Strong (Chubby), etc.
        private const byte ZombieKind_CosmeticLocal  = 4; // Colonist, Raven (0x8000... non-synced ambient visuals)

        // Bitmask returned by compiled fast inspector TABCoop_InspectZombieLod
        private const int StateBit_UrgentActive      = 1 << 0; // !IsAlive, damaged, pendingDelta!=0, WasAttacked, ForcedActivity
        private const int StateBit_Disabled          = 1 << 1; // !ZXEntity.Enabled (InfectedDisabledUntilWatched)
        private const int StateBit_AttackCC          = 1 << 2; // Unit.AttackCommandCenter == true
        private const int StateBit_HasGoalOrTarget   = 1 << 3; // Watcher target, BData target/noise/dest, or CMovable path/target
        private const int StateBit_MovableMarchFar   = 1 << 4; // CMovable.TargetPosition.HasValue && distSq > 4.0f && no pending path

        // Keep far-field idle zombies periodically active so wilderness random roaming still exists.
        // Refresh slots are spread by entity HashCode, so roughly 1/60 of dormant zombies wake each tick.
        private static readonly int DormantRefreshTicks =
            int.TryParse(Environment.GetEnvironmentVariable("TABCOOP_DORM_REFRESH_TICKS"), out int _drt) && _drt > 0 ? _drt : 60;

        // Strip native Chipmunk CollisionMask (keep CategoryMask intact) while zombies are parked in dormant buckets
        // so cpSpaceStep skips collision pair checks for far idle zombies. Set TABCOOP_DORMANT_NO_COLLISION=0 to disable.
        private static readonly bool DormantNoCollisionEnabled =
            !string.Equals(Environment.GetEnvironmentVariable("TABCOOP_DORMANT_NO_COLLISION"), "0", StringComparison.Ordinal);

        private struct PendingDormantMaskOp
        {
            public DXEntity Entity;
            public bool Strip;
        }

        private static readonly object _dormantMaskLock = new object();
        private static readonly List<PendingDormantMaskOp> _pendingDormantMaskOps = new List<PendingDormantMaskOp>(2048);
        private static readonly Dictionary<DXEntity, bool> _stagedDormantMaskDesired = new Dictionary<DXEntity, bool>(16384);
        private static readonly Dictionary<DXEntity, uint> _dormantStrippedOrigMask = new Dictionary<DXEntity, uint>(16384);
        private static volatile int _pendingDormantMaskOpCount;

        private delegate int InspectZombieDel(DXEntity entity, bool checkDormantGoals, out int cellX, out int cellY, out int rawIndex);

        private static readonly object _metaLock = new object();
        private static volatile bool _metaInit;
        private static volatile bool _metaValid;

        private static Type _tZombie;
        private static Type _tGiant;
        private static Type _tMutant;
        private static Type _tHarpy;
        private static Type _tVenom;
        private static Type _tStructure;
        private static Type _tHuman;
        private static Type _tColonist;
        private static Type _tRaven;

        // Lock-free Copy-on-Write type classification map (0 locks in steady-state simulation)
        private static readonly object _typeWriteLock = new object();
        private static volatile Dictionary<RuntimeTypeHandle, byte> _zombieKindMap =
            new Dictionary<RuntimeTypeHandle, byte>(64);

        private static InspectZombieDel _fastInspectZombie;
        private static Func<DXEntity, int> _fastGetRawIndex;
        private static Func<DXEntity, Point> _fastGetRawCell;
        private static Func<int[,]> _fastGetLayerActivity;
        private static Func<object> _fastGetMapLayersCurrent;
        private static Action<DXEntity> _fastEntityUpdate;
        private static Action<DXEntity> _fastStartUpdatePhysics;

        // 16 KB L1-resident wakeup field & scratch buffers (zero per-tick heap allocations)
        private static byte[] _tileFlags = new byte[MaxTileDim * MaxTileDim];
        private static byte[] _srcMask = new byte[MaxTileDim * MaxTileDim];
        private static byte[] _horizScratch = new byte[MaxTileDim * MaxTileDim];
        private static byte[] _prevSwarmTiles = new byte[MaxTileDim * MaxTileDim];
        private static byte[] _nextSwarmTiles = new byte[MaxTileDim * MaxTileDim];
        private static bool _hasSeededSwarmTiles;

        // Dense entity-index dormancy stamp table for O(1) Physics Loop 1 lookup
        private static int[] _entityDormantSimTick = new int[196608];

        // 4x4-tile dormant buckets: parked Zone 2D zombies are removed from ActiveUpdateEntityManager._activeEntities
        // so normal gameplay ticks iterate O(active + waking) instead of scanning 20k+ dormant entities per tick.
        private static readonly List<DXEntity>[] _dormantBuckets = new List<DXEntity>[MaxTileDim * MaxTileDim];
        private static readonly List<int> _nonEmptyBucketTiles = new List<int>(1024);
        private static readonly byte[] _bucketTileQueued = new byte[MaxTileDim * MaxTileDim];
        private static readonly List<int> _wakeTilesScratch = new List<int>(256);
        private static int[] _entityDormantTilePlusOne = new int[196608];
        private static int _dormantBucketedCount;
        private static byte[] _entityTypeCacheByRawIdx = new byte[196608];

        private const byte PreAct_Skip = 0;
        private const byte PreAct_ParkedDormant = 1;
        private const byte PreAct_InvokeRaw = 2;
        private const byte PreAct_Flat = 3;
        private const byte PreAct_Dormant = 4;
        private const byte PreAct_InvokeSkipStep = 5;
        private const byte PreAct_InvokeSkipMovBeh = 6;
        private const byte PreAct_InvokeFull = 7;
        private const byte PreAct_Fallback = 8;

        private struct LodPreSlot
        {
            public byte Action;
            public byte TileFlags;
            public byte SkipLodStep;
            public byte NeedKinUpdate;
            public int RawIdx;
            public int TileIdx;
            public int CellX;
            public int CellY;
            public int StateMask;
        }

        private static LodPreSlot[] _preSlots = new LodPreSlot[65536];

        internal static int DormantBucketedCount => _dormantBucketedCount;

        // Current-entity single-pass LOD decision cached across CMovable.OnUpdate + ZXBehaviour.Run
        // inside the sequential UpdateEntityInDeterministicLoop call (eliminates duplicate inspection)
        private static DXEntity _activeSequentialZombie;
        private static bool _activeSequentialSkipStep;
        private static bool _activeSequentialSkipMovGate;

        private static int _tileDim = MaxTileDim;
        private static int _nCells;
        private static int _builtSimTick = -1;
        private static DXLevel _builtLevel;
        private static bool _fieldReadyForTick;
        private static bool _bypassDormancyEndgame;
        private static bool _prevShowFullMap;
        private static bool _curTickShowFullMap;
        private static bool _curTickHideEnemies;
        private static object _curTickMapLayers;
        private static bool _hasLocalCamSceneBounds;
        private static RectangleF _localCamSceneBounds;

        private static int _curTickDormantCount;
        private static int _curTickZombieTotal;
        internal static int LastTickDormantZombieCount { get; private set; }
        internal static int LastTickTotalZombieCount { get; private set; }

        // Window diagnostics for [Perf] log
        internal static long DiagWindowDormantTicks;
        internal static long DiagWindowZombieTotalTicks;
        internal static long DiagWindowBehLodSkipped;
        internal static long DiagWindowPhys1Bypassed;
        internal static long DiagLogicPrepTicks;
        internal static long DiagLogicLoopTicks;
        internal static long DiagLogicNotZTicks;
        internal static long DiagLogicFlatTicks;
        internal static long DiagLogicZUpdTicks;
        internal static long DiagLogicZSkipUpdTicks;
        internal static long DiagLogicNotZCount;
        internal static long DiagLogicZUpdCount;
        internal static long DiagLogicZSkipUpdCount;
        internal static long DiagLogicZU0Ticks;
        internal static long DiagLogicZU0Count;
        internal static long DiagLogicZU1Ticks;
        internal static long DiagLogicZU1Count;
        internal static long DiagLogicZU2Ticks;
        internal static long DiagLogicZU2Count;
        internal static long DiagLogicZUOtherTicks;
        internal static long DiagLogicZUOtherCount;
        internal static int DiagMeasuringZoneBucket = -1; // 1=Zone1, 2=Zone2M, 4=zSU
        internal static long DiagZ1BehTicks;
        internal static long DiagZ1MovTicks;
        internal static long DiagZ2MBehTicks;
        internal static long DiagZ2MMovTicks;
        internal static long DiagZSUMovTicks;
        internal static long DiagZSU15Ticks;
        internal static long DiagZSU15Count;
        internal static readonly Dictionary<Type, long> DiagNotZTicksByType = new Dictionary<Type, long>(64);
        internal static readonly Dictionary<Type, long> DiagNotZCountByType = new Dictionary<Type, long>(64);
        internal static long _diagZoneMovStart;

        internal static bool EffectiveDormancyEnabled =>
            Sync.CoopSessionManager.IsInSyncedLevel
                ? Sync.CoopSessionManager.SyncedZombieDormancy
                : !Testing.TestHarnessConfig.DisableZombieDormancy;

        internal static bool EffectiveBehaviourLodEnabled =>
            Sync.CoopSessionManager.IsInSyncedLevel
                ? Sync.CoopSessionManager.SyncedBehaviourLod
                : !Testing.TestHarnessConfig.DisableBehaviourLod;

        internal static bool EffectivePhys1BypassEnabled =>
            Sync.CoopSessionManager.IsInSyncedLevel
                ? Sync.CoopSessionManager.SyncedPhys1Bypass
                : !Testing.TestHarnessConfig.DisablePhys1Bypass;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsReadyForCurrentTick()
        {
            var game = DXGame.Current;
            return _fieldReadyForTick
                && game != null
                && _builtSimTick == game.IAIterationInt
                && ReferenceEquals(_builtLevel, DXLevel.Current);
        }

        /// <summary>
        /// Deterministic gate for ZXBehaviour.PickRoamingCell: prevents undamaged, un-aggroed non-Boss
        /// zombies standing on completely silent far-field tiles (_tileFlags == 0: &gt;32 cells from all
        /// player structures/humans, outside all LayerActivity noise and AttackCommandCenter wave tiles)
        /// from acquiring random short wander targets after initial spawn overlap separation, allowing
        /// outer-ring clusters on dense 3P maps to settle cleanly into Zone 2D dormancy and Chipmunk sleep.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool ShouldSuppressFarFieldIdleRoam(DXEntity owner)
        {
            if (!_fieldReadyForTick || _bypassDormancyEndgame || !EffectiveDormancyEnabled || owner == null || owner.Disposed)
                return false;

            byte kind = ClassifyZombieType(owner.GetType());
            if (kind != ZombieKind_StandardMelee && kind != ZombieKind_SpecialRanged)
                return false;

            Point rawCell = _fastGetRawCell(owner);
            int tx = rawCell.X >> TileShift;
            int ty = rawCell.Y >> TileShift;
            int dim = _tileDim;
            if ((uint)tx >= (uint)dim || (uint)ty >= (uint)dim)
                return false;

            if (_tileFlags[ty * dim + tx] != 0)
                return false;

            if (!DXWorldGrid.IsCellAvailableAndPlayable(rawCell))
                return false;

            int stateMask = _fastInspectZombie(owner, false, out _, out _, out _);
            return (stateMask & (StateBit_UrgentActive | StateBit_AttackCC)) == 0;
        }

        internal static void ResetPerfCounters()
        {
            DiagWindowDormantTicks = 0;
            DiagWindowZombieTotalTicks = 0;
            DiagWindowBehLodSkipped = 0;
            DiagWindowPhys1Bypassed = 0;
            DiagLogicPrepTicks = 0;
            DiagLogicLoopTicks = 0;
            DiagLogicNotZTicks = 0;
            DiagLogicFlatTicks = 0;
            DiagLogicZUpdTicks = 0;
            DiagLogicZSkipUpdTicks = 0;
            DiagLogicNotZCount = 0;
            DiagLogicZUpdCount = 0;
            DiagLogicZSkipUpdCount = 0;
            DiagLogicZU0Ticks = 0; DiagLogicZU0Count = 0;
            DiagLogicZU1Ticks = 0; DiagLogicZU1Count = 0;
            DiagLogicZU2Ticks = 0; DiagLogicZU2Count = 0;
            DiagLogicZUOtherTicks = 0; DiagLogicZUOtherCount = 0;
            DiagZ1BehTicks = 0; DiagZ1MovTicks = 0;
            DiagZ2MBehTicks = 0; DiagZ2MMovTicks = 0;
            DiagZSUMovTicks = 0; DiagZSU15Ticks = 0; DiagZSU15Count = 0;
            DiagNotZTicksByType.Clear(); DiagNotZCountByType.Clear();
        }

        internal static void Invalidate()
        {
            _fieldReadyForTick = false;
            _builtSimTick = -1;
            _builtLevel = null;
            _hasSeededSwarmTiles = false;
            _bypassDormancyEndgame = false;
            _prevShowFullMap = false;
            _activeSequentialZombie = null;
            _activeSequentialSkipStep = false;
            _activeSequentialSkipMovGate = false;
            if (_entityTypeCacheByRawIdx.Length > 0)
                Array.Clear(_entityTypeCacheByRawIdx, 0, _entityTypeCacheByRawIdx.Length);
            _curTickDormantCount = 0;
            _curTickZombieTotal = 0;
            LastTickDormantZombieCount = 0;
            LastTickTotalZombieCount = 0;
            Array.Clear(_prevSwarmTiles, 0, _prevSwarmTiles.Length);
            Array.Clear(_nextSwarmTiles, 0, _nextSwarmTiles.Length);
            Array.Clear(_entityDormantSimTick, 0, _entityDormantSimTick.Length);
        }

        internal static void EnsureInitialized() => EnsureMeta();

        private static void EnsureMeta()
        {
            if (_metaInit) return;
            lock (_metaLock)
            {
                if (_metaInit) return;
                try
                {
                    var asm = GameBridge.GameAssembly;
                    if (asm == null)
                    {
                        _metaInit = true;
                        return;
                    }

                    const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    Type tZxEntity = GameBridge.TypeZXEntity ?? asm.GetType("ZX.Entities.ZXEntity");
                    Type tUnit = asm.GetType("ZX.Entities.Unit");
                    _tZombie = asm.GetType(ObfuscatedSymbols.Type_Zombie);
                    _tGiant = GameBridge.TypeZombieGiant ?? asm.GetType(ObfuscatedSymbols.Type_ZombieGiant);
                    _tMutant = asm.GetType(ObfuscatedSymbols.Type_ZombieMutant);
                    _tHarpy = GameBridge.TypeZombieHarpy ?? asm.GetType(ObfuscatedSymbols.Type_ZombieHarpy);
                    _tVenom = GameBridge.TypeZombieVenom ?? asm.GetType(ObfuscatedSymbols.Type_ZombieVenom);
                    _tStructure = GameBridge.TypeStructure ?? asm.GetType("ZX.Entities.Structure");
                    _tHuman = asm.GetType("ZX.Entities.Human");
                    _tColonist = GameBridge.TypeColonist ?? asm.GetType(ObfuscatedSymbols.Type_Colonist);
                    _tRaven = asm.GetType("ZX.Entities.Raven");

                    Type tLife = GameBridge.TypeCLife ?? asm.GetType(ObfuscatedSymbols.Type_CLife);
                    Type tWatcher = asm.GetType(ObfuscatedSymbols.Type_CEntityWatcher);
                    Type tMov = GameBridge.TypeCMovable ?? asm.GetType("ZX.Components.CMovable");
                    Type tBehComp = asm.GetType("ZX.Components.CBehaviour");
                    Type tBData = asm.GetType("ZX.Behaviours.BData");
                    Type tLs = GameBridge.LevelStateType ?? asm.GetType("ZX.ZXLevelState");
                    Type tMapLayers = asm.GetType(ObfuscatedSymbols.Type_ZXSystemMapLayers);

                    var fRawCell = typeof(DXEntity).GetField("_Cell", F);
                    var fRawPos = typeof(DXEntity).GetField("_Position", F);
                    var fRawIndex = typeof(DXEntity).GetField("_Index", F);
                    var mEntityUpdate = typeof(DXEntity).GetMethod("Update", F, null, Type.EmptyTypes, null);
                    var mStartPhys = typeof(DXEntity).GetMethod("StartUpdatePhysics", F);
                    var mGetEnabled = AccessTools.Property(tZxEntity, "Enabled")?.GetGetMethod(true);
                    var mGetAtkCC = tUnit?.GetProperty("AttackCommandCenter", F)?.GetGetMethod(true);
                    var mGetForcedAct = tUnit?.GetProperty("ForcedActivityCell", F)?.GetGetMethod(true);

                    var mGetLife = tZxEntity != null ? AccessTools.Method(tZxEntity, ObfuscatedSymbols.Method_ZXEntity_GetLife, Type.EmptyTypes) : null;
                    var mIsAlive = tLife?.GetProperty("IsAlive", F)?.GetGetMethod(true);
                    var mHasFullLife = tLife?.GetProperty("HasFullLife", F)?.GetGetMethod(true);
                    var fPendingDelta = tLife?.GetField(ObfuscatedSymbols.Field_CLife_PendingDelta, F);

                    var mGetWatcher = tZxEntity != null ? AccessTools.Method(tZxEntity, ObfuscatedSymbols.Method_ZXEntity_GetWatcher, Type.EmptyTypes) : null;
                    var mGetWasAtk = tWatcher?.GetProperty("WasAttacked", F)?.GetGetMethod(true);
                    var fWatcherTarget = tWatcher?.GetField(ObfuscatedSymbols.Field_CEntityWatcher_TargetEntity, F);

                    var mGetBehComp = tZxEntity != null ? AccessTools.Method(tZxEntity, ObfuscatedSymbols.Method_ZXEntity_GetBehaviour, Type.EmptyTypes) : null;
                    var mGetBeh = mGetBehComp?.ReturnType?.GetProperty("Behaviour", F)?.GetGetMethod(true);
                    var mGetData = mGetBeh?.ReturnType?.GetProperty("Data", F)?.GetGetMethod(true);
                    var fBDataTargetRef = tBData?.GetField(ObfuscatedSymbols.Field_BData_TargetRef, F);
                    var mRefHasVal = fBDataTargetRef?.FieldType?.GetProperty("HasValue", F)?.GetGetMethod(true);
                    var mGetBDataCellAct = tBData?.GetProperty("CellActivity", F)?.GetGetMethod(true);
                    var mGetBDataTargetPos = tBData?.GetProperty("TargetPosition", F)?.GetGetMethod(true);

                    var mGetMov = tZxEntity != null ? AccessTools.Method(tZxEntity, ObfuscatedSymbols.Method_ZXEntity_GetMovable, Type.EmptyTypes) : null;
                    var fMovTargetPos = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_TargetPosition, F);
                    var fMovPendingPath = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_PendingPathRequest, F);
                    var fMovNewPath = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_PendingPathResult, F);

                    var mPtOptHasVal = typeof(Point?).GetProperty("HasValue")?.GetGetMethod();
                    var mPfOptHasVal = typeof(PointF?).GetProperty("HasValue")?.GetGetMethod();
                    var mPfOptGetVal = typeof(PointF?).GetProperty("Value")?.GetGetMethod();

                    var mLsCur = tLs != null ? AccessTools.Method(tLs, ObfuscatedSymbols.Method_GetCurrentSingleton, Type.EmptyTypes) : null;
                    var mGetLayerAct = tLs?.GetProperty("LayerActivity", F)?.GetGetMethod(true);
                    var fMapLayersCur = tMapLayers != null ? AccessTools.Field(tMapLayers, ObfuscatedSymbols.Field_MapLayers_Current) : null;

                    if (tZxEntity == null || tUnit == null || _tZombie == null || tLife == null || tWatcher == null ||
                        tMov == null || tBehComp == null || tBData == null || fRawCell == null || fRawPos == null || fRawIndex == null ||
                        mEntityUpdate == null || mStartPhys == null || mGetEnabled == null || mGetAtkCC == null || mGetForcedAct == null ||
                        mGetLife == null || mIsAlive == null || mHasFullLife == null || fPendingDelta == null ||
                        mGetWatcher == null || mGetWasAtk == null || fWatcherTarget == null || mGetBehComp == null ||
                        mGetBeh == null || mGetData == null || fBDataTargetRef == null || mRefHasVal == null ||
                        mGetBDataCellAct == null || mGetBDataTargetPos == null || mGetMov == null ||
                        fMovTargetPos == null || fMovPendingPath == null || mPtOptHasVal == null || mPfOptHasVal == null ||
                        mPfOptGetVal == null || mLsCur == null || mGetLayerAct == null)
                    {
                        ModLogger.Warn("[ZombieLOD] Missing reflected member(s); Stage 5 LOD disabled.");
                        _metaInit = true;
                        return;
                    }

                    // 1. Raw _Index and _Cell accessors
                    {
                        var dm = new DynamicMethod("TABCoop_ZLod_RawIdx", typeof(int), new[] { typeof(DXEntity) },
                            typeof(ZombieSimulationLodManager).Module, skipVisibility: true);
                        var il = dm.GetILGenerator();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, fRawIndex);
                        il.Emit(OpCodes.Ret);
                        _fastGetRawIndex = (Func<DXEntity, int>)dm.CreateDelegate(typeof(Func<DXEntity, int>));
                    }
                    {
                        var dm = new DynamicMethod("TABCoop_ZLod_RawCell", typeof(Point), new[] { typeof(DXEntity) },
                            typeof(ZombieSimulationLodManager).Module, skipVisibility: true);
                        var il = dm.GetILGenerator();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, fRawCell);
                        il.Emit(OpCodes.Ret);
                        _fastGetRawCell = (Func<DXEntity, Point>)dm.CreateDelegate(typeof(Func<DXEntity, Point>));
                    }

                    // 2. Direct DXEntity.Update and DXEntity.StartUpdatePhysics callers
                    {
                        var dm = new DynamicMethod("TABCoop_ZLod_UpdateEnt", typeof(void), new[] { typeof(DXEntity) },
                            typeof(ZombieSimulationLodManager).Module, skipVisibility: true);
                        var il = dm.GetILGenerator();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Call, mEntityUpdate);
                        il.Emit(OpCodes.Ret);
                        _fastEntityUpdate = (Action<DXEntity>)dm.CreateDelegate(typeof(Action<DXEntity>));
                    }
                    {
                        var dm = new DynamicMethod("TABCoop_ZLod_StartPhys", typeof(void), new[] { typeof(DXEntity) },
                            typeof(ZombieSimulationLodManager).Module, skipVisibility: true);
                        var il = dm.GetILGenerator();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Call, mStartPhys);
                        il.Emit(OpCodes.Ret);
                        _fastStartUpdatePhysics = (Action<DXEntity>)dm.CreateDelegate(typeof(Action<DXEntity>));
                    }

                    // 3. ZXLevelState.Current?.LayerActivity getter
                    {
                        var dm = new DynamicMethod("TABCoop_ZLod_LayerAct", typeof(int[,]), Type.EmptyTypes,
                            typeof(ZombieSimulationLodManager).Module, skipVisibility: true);
                        var il = dm.GetILGenerator();
                        var lblNull = il.DefineLabel();
                        il.Emit(OpCodes.Call, mLsCur);
                        il.Emit(OpCodes.Dup);
                        il.Emit(OpCodes.Brfalse_S, lblNull);
                        il.Emit(OpCodes.Callvirt, mGetLayerAct);
                        il.Emit(OpCodes.Ret);
                        il.MarkLabel(lblNull);
                        il.Emit(OpCodes.Pop);
                        il.Emit(OpCodes.Ldnull);
                        il.Emit(OpCodes.Ret);
                        _fastGetLayerActivity = (Func<int[,]>)dm.CreateDelegate(typeof(Func<int[,]>));
                    }

                    // 4. ZXSystemMapLayers.Current getter
                    if (fMapLayersCur != null)
                    {
                        var dm = new DynamicMethod("TABCoop_ZLod_MapLayers", typeof(object), Type.EmptyTypes,
                            typeof(ZombieSimulationLodManager).Module, skipVisibility: true);
                        var il = dm.GetILGenerator();
                        il.Emit(OpCodes.Ldsfld, fMapLayersCur);
                        il.Emit(OpCodes.Ret);
                        _fastGetMapLayersCurrent = (Func<object>)dm.CreateDelegate(typeof(Func<object>));
                    }

                    // 5. Fast short-circuiting Zombie LOD inspector:
                    // When checkDormantGoals == false (e.g. tile is non-zero or AttackCC == true), skips BData
                    // inspection completely and only computes UrgentActive + AttackCC + MovableMarchFar!
                    {
                        var dm = new DynamicMethod("TABCoop_InspectZombieLod", typeof(int),
                            new[] { typeof(DXEntity), typeof(bool), typeof(int).MakeByRefType(), typeof(int).MakeByRefType(), typeof(int).MakeByRefType() },
                            typeof(ZombieSimulationLodManager).Module, skipVisibility: true);
                        var il = dm.GetILGenerator();

                        var locCell = il.DeclareLocal(typeof(Point));
                        var locPos = il.DeclareLocal(typeof(PointF));
                        var locTgtPos = il.DeclareLocal(typeof(PointF));
                        var locDx = il.DeclareLocal(typeof(float));
                        var locDy = il.DeclareLocal(typeof(float));
                        var locMask = il.DeclareLocal(typeof(int));
                        var locZx = il.DeclareLocal(tZxEntity);
                        var locUnit = il.DeclareLocal(tUnit);
                        var locLife = il.DeclareLocal(tLife);
                        var locWatcher = il.DeclareLocal(tWatcher);
                        var locBehComp = il.DeclareLocal(tBehComp);
                        var locBeh = il.DeclareLocal(mGetBeh.ReturnType);
                        var locBData = il.DeclareLocal(tBData);
                        var locMov = il.DeclareLocal(tMov);
                        var locPtOpt = il.DeclareLocal(typeof(Point?));
                        var locPfOpt = il.DeclareLocal(typeof(PointF?));

                        var lblUrgentEarly = il.DefineLabel();
                        var lblAfterWatcher = il.DefineLabel();
                        var lblSkipBData = il.DefineLabel();
                        var lblMarkBDataGoal = il.DefineLabel();
                        var lblAfterMov = il.DefineLabel();
                        var lblMarkUrgent = il.DefineLabel();

                        // cell = arg0._Cell; cellX = cell.X; cellY = cell.Y; rawIndex = arg0._Index;
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, fRawCell);
                        il.Emit(OpCodes.Stloc, locCell);

                        il.Emit(OpCodes.Ldarg_2);
                        il.Emit(OpCodes.Ldloca, locCell);
                        il.Emit(OpCodes.Call, typeof(Point).GetProperty("X").GetGetMethod());
                        il.Emit(OpCodes.Stind_I4);

                        il.Emit(OpCodes.Ldarg_3);
                        il.Emit(OpCodes.Ldloca, locCell);
                        il.Emit(OpCodes.Call, typeof(Point).GetProperty("Y").GetGetMethod());
                        il.Emit(OpCodes.Stind_I4);

                        il.Emit(OpCodes.Ldarg_S, (byte)4);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, fRawIndex);
                        il.Emit(OpCodes.Stind_I4);

                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Isinst, tZxEntity);
                        il.Emit(OpCodes.Stloc, locZx);
                        il.Emit(OpCodes.Ldloc, locZx);
                        il.Emit(OpCodes.Brfalse, lblUrgentEarly);

                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Isinst, tUnit);
                        il.Emit(OpCodes.Stloc, locUnit);
                        il.Emit(OpCodes.Ldloc, locUnit);
                        il.Emit(OpCodes.Brfalse, lblUrgentEarly);

                        // if (!zx.Enabled) mask |= StateBit_Disabled;
                        var lblEnabledOk = il.DefineLabel();
                        il.Emit(OpCodes.Ldloc, locZx);
                        il.Emit(OpCodes.Callvirt, mGetEnabled);
                        il.Emit(OpCodes.Brtrue_S, lblEnabledOk);
                        il.Emit(OpCodes.Ldloc, locMask);
                        il.Emit(OpCodes.Ldc_I4, StateBit_Disabled);
                        il.Emit(OpCodes.Or);
                        il.Emit(OpCodes.Stloc, locMask);
                        il.MarkLabel(lblEnabledOk);

                        // if (unit.AttackCommandCenter) mask |= StateBit_AttackCC;
                        var lblNoAtkCC = il.DefineLabel();
                        il.Emit(OpCodes.Ldloc, locUnit);
                        il.Emit(OpCodes.Callvirt, mGetAtkCC);
                        il.Emit(OpCodes.Brfalse_S, lblNoAtkCC);
                        il.Emit(OpCodes.Ldloc, locMask);
                        il.Emit(OpCodes.Ldc_I4, StateBit_AttackCC);
                        il.Emit(OpCodes.Or);
                        il.Emit(OpCodes.Stloc, locMask);
                        il.MarkLabel(lblNoAtkCC);

                        // if (unit.ForcedActivityCell.HasValue) goto lblMarkUrgent;
                        il.Emit(OpCodes.Ldloc, locUnit);
                        il.Emit(OpCodes.Callvirt, mGetForcedAct);
                        il.Emit(OpCodes.Stloc, locPtOpt);
                        il.Emit(OpCodes.Ldloca, locPtOpt);
                        il.Emit(OpCodes.Call, mPtOptHasVal);
                        il.Emit(OpCodes.Brtrue, lblMarkUrgent);

                        // life check
                        il.Emit(OpCodes.Ldloc, locZx);
                        il.Emit(OpCodes.Callvirt, mGetLife);
                        il.Emit(OpCodes.Stloc, locLife);
                        il.Emit(OpCodes.Ldloc, locLife);
                        il.Emit(OpCodes.Brfalse, lblMarkUrgent);

                        il.Emit(OpCodes.Ldloc, locLife);
                        il.Emit(OpCodes.Ldfld, fPendingDelta);
                        il.Emit(OpCodes.Brtrue, lblMarkUrgent);

                        il.Emit(OpCodes.Ldloc, locLife);
                        il.Emit(OpCodes.Callvirt, mIsAlive);
                        il.Emit(OpCodes.Brfalse, lblMarkUrgent);

                        il.Emit(OpCodes.Ldloc, locLife);
                        il.Emit(OpCodes.Callvirt, mHasFullLife);
                        il.Emit(OpCodes.Brfalse, lblMarkUrgent);

                        var lblContinueWatcher = il.DefineLabel();
                        il.Emit(OpCodes.Br_S, lblContinueWatcher);

                        il.MarkLabel(lblMarkUrgent);
                        il.Emit(OpCodes.Ldloc, locMask);
                        il.Emit(OpCodes.Ldc_I4, StateBit_UrgentActive);
                        il.Emit(OpCodes.Or);
                        il.Emit(OpCodes.Stloc, locMask);

                        // watcher check
                        il.MarkLabel(lblContinueWatcher);
                        il.Emit(OpCodes.Ldloc, locZx);
                        il.Emit(OpCodes.Callvirt, mGetWatcher);
                        il.Emit(OpCodes.Stloc, locWatcher);
                        il.Emit(OpCodes.Ldloc, locWatcher);
                        il.Emit(OpCodes.Brfalse_S, lblAfterWatcher);

                        var lblNoWasAtk = il.DefineLabel();
                        il.Emit(OpCodes.Ldloc, locWatcher);
                        il.Emit(OpCodes.Callvirt, mGetWasAtk);
                        il.Emit(OpCodes.Brfalse_S, lblNoWasAtk);
                        il.Emit(OpCodes.Ldloc, locMask);
                        il.Emit(OpCodes.Ldc_I4, StateBit_UrgentActive | StateBit_HasGoalOrTarget);
                        il.Emit(OpCodes.Or);
                        il.Emit(OpCodes.Stloc, locMask);
                        il.MarkLabel(lblNoWasAtk);

                        il.Emit(OpCodes.Ldloc, locWatcher);
                        il.Emit(OpCodes.Ldfld, fWatcherTarget);
                        il.Emit(OpCodes.Brfalse_S, lblAfterWatcher);
                        il.Emit(OpCodes.Ldloc, locMask);
                        il.Emit(OpCodes.Ldc_I4, StateBit_HasGoalOrTarget);
                        il.Emit(OpCodes.Or);
                        il.Emit(OpCodes.Stloc, locMask);
                        il.MarkLabel(lblAfterWatcher);

                        // Only inspect BData when checkDormantGoals == true AND (mask & (Urgent | AttackCC | HasGoal)) == 0!
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Brfalse, lblSkipBData);
                        il.Emit(OpCodes.Ldloc, locMask);
                        il.Emit(OpCodes.Ldc_I4, StateBit_UrgentActive | StateBit_AttackCC | StateBit_HasGoalOrTarget);
                        il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Brtrue, lblSkipBData);

                        il.Emit(OpCodes.Ldloc, locZx);
                        il.Emit(OpCodes.Callvirt, mGetBehComp);
                        il.Emit(OpCodes.Stloc, locBehComp);
                        il.Emit(OpCodes.Ldloc, locBehComp);
                        il.Emit(OpCodes.Brfalse_S, lblSkipBData);
                        il.Emit(OpCodes.Ldloc, locBehComp);
                        il.Emit(OpCodes.Callvirt, mGetBeh);
                        il.Emit(OpCodes.Stloc, locBeh);
                        il.Emit(OpCodes.Ldloc, locBeh);
                        il.Emit(OpCodes.Brfalse_S, lblSkipBData);
                        il.Emit(OpCodes.Ldloc, locBeh);
                        il.Emit(OpCodes.Callvirt, mGetData);
                        il.Emit(OpCodes.Stloc, locBData);
                        il.Emit(OpCodes.Ldloc, locBData);
                        il.Emit(OpCodes.Brfalse_S, lblSkipBData);

                        il.Emit(OpCodes.Ldloc, locBData);
                        il.Emit(OpCodes.Ldflda, fBDataTargetRef);
                        il.Emit(OpCodes.Call, mRefHasVal);
                        il.Emit(OpCodes.Brtrue_S, lblMarkBDataGoal);

                        il.Emit(OpCodes.Ldloc, locBData);
                        il.Emit(OpCodes.Callvirt, mGetBDataCellAct);
                        il.Emit(OpCodes.Stloc, locPtOpt);
                        il.Emit(OpCodes.Ldloca, locPtOpt);
                        il.Emit(OpCodes.Call, mPtOptHasVal);
                        il.Emit(OpCodes.Brtrue_S, lblMarkBDataGoal);

                        il.Emit(OpCodes.Ldloc, locBData);
                        il.Emit(OpCodes.Callvirt, mGetBDataTargetPos);
                        il.Emit(OpCodes.Stloc, locPfOpt);
                        il.Emit(OpCodes.Ldloca, locPfOpt);
                        il.Emit(OpCodes.Call, mPfOptHasVal);
                        il.Emit(OpCodes.Brfalse_S, lblSkipBData);

                        il.MarkLabel(lblMarkBDataGoal);
                        il.Emit(OpCodes.Ldloc, locMask);
                        il.Emit(OpCodes.Ldc_I4, StateBit_HasGoalOrTarget);
                        il.Emit(OpCodes.Or);
                        il.Emit(OpCodes.Stloc, locMask);

                        // CMovable check (sets HasGoalOrTarget, and sets MovableMarchFar when distSq > 4.0f and no pending/unconsumed path)
                        il.MarkLabel(lblSkipBData);
                        il.Emit(OpCodes.Ldloc, locZx);
                        il.Emit(OpCodes.Callvirt, mGetMov);
                        il.Emit(OpCodes.Stloc, locMov);
                        il.Emit(OpCodes.Ldloc, locMov);
                        il.Emit(OpCodes.Brfalse, lblAfterMov);

                        var lblCheckPendingPath = il.DefineLabel();
                        il.Emit(OpCodes.Ldloc, locMov);
                        il.Emit(OpCodes.Ldflda, fMovTargetPos);
                        il.Emit(OpCodes.Call, mPfOptHasVal);
                        il.Emit(OpCodes.Brfalse_S, lblCheckPendingPath);

                        il.Emit(OpCodes.Ldloc, locMask);
                        il.Emit(OpCodes.Ldc_I4, StateBit_HasGoalOrTarget);
                        il.Emit(OpCodes.Or);
                        il.Emit(OpCodes.Stloc, locMask);

                        // Check pending path or newly computed path before allowing MovableMarchFar
                        il.Emit(OpCodes.Ldloc, locMov);
                        il.Emit(OpCodes.Ldfld, fMovPendingPath);
                        il.Emit(OpCodes.Brtrue_S, lblAfterMov);
                        if (fMovNewPath != null)
                        {
                            il.Emit(OpCodes.Ldloc, locMov);
                            il.Emit(OpCodes.Ldfld, fMovNewPath);
                            il.Emit(OpCodes.Brtrue_S, lblAfterMov);
                        }

                        // Compute squared distance to mov.TargetPosition.Value; if > 4.0f (2 cells), set MovableMarchFar
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, fRawPos);
                        il.Emit(OpCodes.Stloc, locPos);

                        il.Emit(OpCodes.Ldloc, locMov);
                        il.Emit(OpCodes.Ldflda, fMovTargetPos);
                        il.Emit(OpCodes.Call, mPfOptGetVal);
                        il.Emit(OpCodes.Stloc, locTgtPos);

                        var mPfX = typeof(PointF).GetProperty("X").GetGetMethod();
                        var mPfY = typeof(PointF).GetProperty("Y").GetGetMethod();
                        il.Emit(OpCodes.Ldloca, locPos);
                        il.Emit(OpCodes.Call, mPfX);
                        il.Emit(OpCodes.Ldloca, locTgtPos);
                        il.Emit(OpCodes.Call, mPfX);
                        il.Emit(OpCodes.Sub);
                        il.Emit(OpCodes.Stloc, locDx);

                        il.Emit(OpCodes.Ldloca, locPos);
                        il.Emit(OpCodes.Call, mPfY);
                        il.Emit(OpCodes.Ldloca, locTgtPos);
                        il.Emit(OpCodes.Call, mPfY);
                        il.Emit(OpCodes.Sub);
                        il.Emit(OpCodes.Stloc, locDy);

                        il.Emit(OpCodes.Ldloc, locDx);
                        il.Emit(OpCodes.Ldloc, locDx);
                        il.Emit(OpCodes.Mul);
                        il.Emit(OpCodes.Ldloc, locDy);
                        il.Emit(OpCodes.Ldloc, locDy);
                        il.Emit(OpCodes.Mul);
                        il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Ldc_R4, 4.0f);
                        il.Emit(OpCodes.Ble_Un_S, lblAfterMov);

                        il.Emit(OpCodes.Ldloc, locMask);
                        il.Emit(OpCodes.Ldc_I4, StateBit_MovableMarchFar);
                        il.Emit(OpCodes.Or);
                        il.Emit(OpCodes.Stloc, locMask);
                        il.Emit(OpCodes.Br_S, lblAfterMov);

                        il.MarkLabel(lblCheckPendingPath);
                        il.Emit(OpCodes.Ldloc, locMov);
                        il.Emit(OpCodes.Ldfld, fMovPendingPath);
                        il.Emit(OpCodes.Brfalse_S, lblAfterMov);
                        il.Emit(OpCodes.Ldloc, locMask);
                        il.Emit(OpCodes.Ldc_I4, StateBit_HasGoalOrTarget);
                        il.Emit(OpCodes.Or);
                        il.Emit(OpCodes.Stloc, locMask);

                        il.MarkLabel(lblAfterMov);
                        il.Emit(OpCodes.Ldloc, locMask);
                        il.Emit(OpCodes.Ret);

                        il.MarkLabel(lblUrgentEarly);
                        il.Emit(OpCodes.Ldc_I4, StateBit_UrgentActive);
                        il.Emit(OpCodes.Ret);

                        _fastInspectZombie = (InspectZombieDel)dm.CreateDelegate(typeof(InspectZombieDel));
                    }

                    _metaValid = true;
                    ModLogger.Info("[Perf] Compiled ZombieSimulationLodManager zero-reflection delegates (Stage 5A-5C v2).");
                }
                catch (Exception ex)
                {
                    _metaValid = false;
                    ModLogger.Warn($"[ZombieLOD] EnsureMeta failed (Stage 5 LOD disabled): {ex.Message}");
                }
                finally
                {
                    _metaInit = true;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsZombieEntityFast(DXEntity entity)
        {
            if (entity == null) return false;
            if (!_metaInit) EnsureMeta();
            byte kind = ClassifyZombieType(entity.GetType());
            return kind == ZombieKind_StandardMelee
                || kind == ZombieKind_SpecialRanged
                || kind == ZombieKind_BossExempt;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte ClassifyZombieType(Type t)
        {
            RuntimeTypeHandle h = t.TypeHandle;
            if (_zombieKindMap.TryGetValue(h, out byte cached))
                return cached;

            return ClassifyZombieTypeSlow(t, h);
        }

        private static byte ClassifyZombieTypeSlow(Type t, RuntimeTypeHandle h)
        {
            lock (_typeWriteLock)
            {
                if (_zombieKindMap.TryGetValue(h, out byte cached))
                    return cached;

                byte kind = ZombieKind_NotZombie;
                if (_tZombie != null && _tZombie.IsAssignableFrom(t))
                {
                    if ((_tGiant != null && _tGiant.IsAssignableFrom(t))
                        || (_tMutant != null && _tMutant.IsAssignableFrom(t)))
                    {
                        kind = ZombieKind_BossExempt;
                    }
                    else if ((_tHarpy != null && _tHarpy.IsAssignableFrom(t))
                        || (_tVenom != null && _tVenom.IsAssignableFrom(t)))
                    {
                        kind = ZombieKind_SpecialRanged;
                    }
                    else
                    {
                        kind = ZombieKind_StandardMelee;
                    }
                }
                else if ((_tRaven != null && t == _tRaven)
                    || (_tColonist != null && _tColonist.IsAssignableFrom(t)))
                {
                    kind = ZombieKind_CosmeticLocal;
                }

                var copy = new Dictionary<RuntimeTypeHandle, byte>(_zombieKindMap)
                {
                    [h] = kind
                };
                _zombieKindMap = copy;
                return kind;
            }
        }

        private static void DilateSeparableBox(byte[] srcMask, byte srcBit, int dim, int radius, byte[] dstFlags, byte dstBit)
        {
            byte[] horiz = _horizScratch;
            for (int y = 0; y < dim; y++)
            {
                int row = y * dim;
                int rem = -1;
                for (int x = 0; x < dim; x++)
                {
                    if ((srcMask[row + x] & srcBit) != 0) rem = radius;
                    if (rem >= 0) { horiz[row + x] = 1; rem--; }
                    else horiz[row + x] = 0;
                }
                rem = -1;
                for (int x = dim - 1; x >= 0; x--)
                {
                    if ((srcMask[row + x] & srcBit) != 0) rem = radius;
                    if (rem >= 0) { horiz[row + x] = 1; rem--; }
                }
            }

            for (int x = 0; x < dim; x++)
            {
                int rem = -1;
                for (int y = 0; y < dim; y++)
                {
                    int idx = y * dim + x;
                    if (horiz[idx] != 0) rem = radius;
                    if (rem >= 0) { dstFlags[idx] |= dstBit; rem--; }
                }
                rem = -1;
                for (int y = dim - 1; y >= 0; y--)
                {
                    int idx = y * dim + x;
                    if (horiz[idx] != 0) rem = radius;
                    if (rem >= 0) { dstFlags[idx] |= dstBit; rem--; }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StampPlayerSourceFootprint(DXEntity e)
        {
            if ((e.ID & 0x8000000000000000UL) != 0) return;
            int tx0, ty0, tx1, ty1;
            if (e.IsOneCellSize)
            {
                Point c = _fastGetRawCell != null ? _fastGetRawCell(e) : e.Cell;
                tx0 = tx1 = c.X >> TileShift;
                ty0 = ty1 = c.Y >> TileShift;
            }
            else
            {
                Rectangle area = e.CellArea;
                tx0 = area.Left >> TileShift;
                ty0 = area.Top >> TileShift;
                tx1 = (area.Right - 1) >> TileShift;
                ty1 = (area.Bottom - 1) >> TileShift;
            }

            int dim = _tileDim;
            if (tx1 < 0 || ty1 < 0 || tx0 >= dim || ty0 >= dim) return;
            if (tx0 < 0) tx0 = 0;
            if (ty0 < 0) ty0 = 0;
            if (tx1 >= dim) tx1 = dim - 1;
            if (ty1 >= dim) ty1 = dim - 1;

            for (int ty = ty0; ty <= ty1; ty++)
            {
                int row = ty * dim;
                for (int tx = tx0; tx <= tx1; tx++)
                    _srcMask[row + tx] |= SrcBit_Player;
            }
        }

        internal static void OnMidTickPlayerEntityStamped(DXEntity e, PointF newPos, bool useNewPos)
        {
            if (!_fieldReadyForTick || e == null || e.Disposed || LockstepClock.LoadingLevel)
                return;
            if ((e._BodyCategoryMask & ZombieWatcherCoarseGrid.WatchInterestMask) == 0u
                && !ZombieWatcherCoarseGrid.IsStructureOrHuman(e))
                return;

            int tx0, ty0, tx1, ty1;
            if (e.IsOneCellSize)
            {
                Point c = useNewPos ? DXWorldGrid.CellFromPoint(newPos) : (_fastGetRawCell != null ? _fastGetRawCell(e) : e.Cell);
                tx0 = tx1 = c.X >> TileShift;
                ty0 = ty1 = c.Y >> TileShift;
            }
            else
            {
                Rectangle area = useNewPos
                    ? DXWorldGrid.CellAreaFromArea(new RectangleF(newPos.X - e.Width * 0.5f, newPos.Y - e.Height * 0.5f, e.Width, e.Height))
                    : e.CellArea;
                tx0 = area.Left >> TileShift;
                ty0 = area.Top >> TileShift;
                tx1 = (area.Right - 1) >> TileShift;
                ty1 = (area.Bottom - 1) >> TileShift;
            }

            int dim = _tileDim;
            int minY = Math.Max(0, ty0 - 8), maxY = Math.Min(dim - 1, ty1 + 8);
            int minX = Math.Max(0, tx0 - 8), maxX = Math.Min(dim - 1, tx1 + 8);
            for (int ty = minY; ty <= maxY; ty++)
            {
                int dy = ty < ty0 ? (ty0 - ty) : (ty > ty1 ? (ty - ty1) : 0);
                int row = ty * dim;
                for (int tx = minX; tx <= maxX; tx++)
                {
                    int dx = tx < tx0 ? (tx0 - tx) : (tx > tx1 ? (tx - tx1) : 0);
                    int cheb = dx > dy ? dx : dy;
                    byte bits = TileFlag_Zone1Crowd;
                    if (cheb <= 5) bits |= TileFlag_Zone0Special;
                    if (cheb <= 3) bits |= TileFlag_Zone0Inner;
                    _tileFlags[row + tx] |= bits;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StampNextTickSwarmPresence(int cellX, int cellY)
        {
            int dim = _tileDim;
            int cx = cellX >> TileShift;
            int cy = cellY >> TileShift;
            if ((uint)cx >= (uint)dim || (uint)cy >= (uint)dim) return;

            int y0 = cy > 0 ? cy - 1 : 0;
            int y1 = cy + 1 < dim ? cy + 1 : dim - 1;
            int x0 = cx > 0 ? cx - 1 : 0;
            int x1 = cx + 1 < dim ? cx + 1 : dim - 1;
            for (int y = y0; y <= y1; y++)
            {
                int row = y * dim;
                for (int x = x0; x <= x1; x++)
                    _nextSwarmTiles[row + x] = 1;
            }
        }

        internal static void RebuildForTick(DXGame game)
        {
            LastTickDormantZombieCount = _curTickDormantCount;
            LastTickTotalZombieCount = _curTickZombieTotal;
            if (DeterministicSandboxPatches.DiagPerfSamplingActive)
            {
                DiagWindowDormantTicks += _curTickDormantCount;
                DiagWindowZombieTotalTicks += _curTickZombieTotal;
            }
            _curTickDormantCount = 0;
            _curTickZombieTotal = 0;
            _activeSequentialZombie = null;
            _activeSequentialSkipStep = false;
            _activeSequentialSkipMovGate = false;
            if (_entityTypeCacheByRawIdx.Length > 0)
                Array.Clear(_entityTypeCacheByRawIdx, 0, _entityTypeCacheByRawIdx.Length);

            EnsureMeta();
            if (!_metaValid || game == null || LockstepClock.LoadingLevel || (!EffectiveDormancyEnabled && !EffectiveBehaviourLodEnabled))
            {
                _fieldReadyForTick = false;
                return;
            }

            var level = DXLevel.Current;
            int nCells = DXWorldGrid.NCells;
            if (level == null || nCells <= 0)
            {
                _fieldReadyForTick = false;
                return;
            }

            if (!ReferenceEquals(_builtLevel, level) || _nCells != nCells)
            {
                _builtLevel = level;
                _nCells = nCells;
                _hasSeededSwarmTiles = false;
                _prevShowFullMap = false;
            }

            int dim = (nCells + ((1 << TileShift) - 1)) >> TileShift;
            int needed = dim * dim;
            if (_tileFlags.Length < needed)
            {
                _tileFlags = new byte[needed];
                _srcMask = new byte[needed];
                _horizScratch = new byte[needed];
                _prevSwarmTiles = new byte[needed];
                _nextSwarmTiles = new byte[needed];
            }
            _tileDim = dim;

            if (ActiveUpdateEntityManager.TryGetActiveSnapshot(out _, out int activeCount))
            {
                int neededIdx = Math.Max(activeCount * 2, 196608);
                if (_entityDormantSimTick.Length < neededIdx)
                    _entityDormantSimTick = new int[neededIdx];
                if (_entityDormantTilePlusOne.Length < neededIdx)
                    _entityDormantTilePlusOne = new int[neededIdx];
            }

            var zombieSet = _tZombie != null ? game.EntitiesOfType(_tZombie) as HashSet<DXEntity> : null;
            int totalZombies = zombieSet != null ? zombieSet.Count : 0;
            bool nextBypassEndgame = totalZombies < 128;
            bool showFull = GameBridge.GetLevelStateShowFullMap();
            if (nextBypassEndgame || !EffectiveDormancyEnabled || (showFull && !_prevShowFullMap))
                ActiveUpdateEntityManager.ClearAllParkedSlots();
            _bypassDormancyEndgame = nextBypassEndgame;

            _curTickShowFullMap = showFull;
            _curTickHideEnemies = GameBridge.IsHideEnemiesIfNotWatched();
            _curTickMapLayers = _fastGetMapLayersCurrent != null ? _fastGetMapLayersCurrent() : null;

            _hasLocalCamSceneBounds = false;
            if (!Testing.DeterministicReplayVerifier.IsRunning)
            {
                var scene = DXScene.Current;
                if (scene != null && !scene.CameraArea.IsEmpty)
                {
                    _localCamSceneBounds = RectangleF.Inflate(scene.CameraArea, 16f, 16f);
                    _hasLocalCamSceneBounds = true;
                }
            }

            // One-shot visibility flush when The Silent Beholder (TheGreatTelescope) completes or -RevealMap turns on
            if (showFull && !_prevShowFullMap && zombieSet != null)
            {
                foreach (DXEntity z in zombieSet)
                {
                    var so = z?.SceneObject;
                    if (so != null)
                    {
                        so.Visible = true;
                        so.Opacity = 1f;
                    }
                }
            }
            _prevShowFullMap = showFull;

            // Seed initial AttackCommandCenter swarm presence on Tick 0 / level load
            if (!_hasSeededSwarmTiles && zombieSet != null)
            {
                Array.Clear(_nextSwarmTiles, 0, needed);
                foreach (DXEntity z in zombieSet)
                {
                    if (z == null || z.Disposed) continue;
                    int st = _fastInspectZombie(z, false, out int zx, out int zy, out _);
                    if ((st & StateBit_AttackCC) != 0)
                        StampNextTickSwarmPresence(zx, zy);
                }
                _hasSeededSwarmTiles = true;
            }

            // Swap double-buffered swarm presence tiles
            byte[] tmpSwarm = _prevSwarmTiles;
            _prevSwarmTiles = _nextSwarmTiles;
            _nextSwarmTiles = tmpSwarm;
            Array.Clear(_nextSwarmTiles, 0, needed);

            Array.Clear(_tileFlags, 0, needed);
            Array.Clear(_srcMask, 0, needed);

            // 1. Stamp player Structures & Humans
            if (_tStructure != null && game.EntitiesOfType(_tStructure) is HashSet<DXEntity> structs)
            {
                foreach (DXEntity e in structs)
                {
                    if (e != null && !e.Disposed)
                        StampPlayerSourceFootprint(e);
                }
            }
            if (_tHuman != null && game.EntitiesOfType(_tHuman) is HashSet<DXEntity> humans)
            {
                foreach (DXEntity e in humans)
                {
                    if (e != null && !e.Disposed)
                        StampPlayerSourceFootprint(e);
                }
            }

            // 2. Stamp active noise sources from ZXLevelState.LayerActivity (1:1 4x4 resolution)
            int[,] layerAct = _fastGetLayerActivity != null ? _fastGetLayerActivity() : null;
            if (layerAct != null)
            {
                int w = Math.Min(dim, layerAct.GetLength(0));
                int h = Math.Min(dim, layerAct.GetLength(1));
                for (int ty = 0; ty < h; ty++)
                {
                    int row = ty * dim;
                    for (int tx = 0; tx < w; tx++)
                    {
                        if (layerAct[tx, ty] > 0)
                            _srcMask[row + tx] |= SrcBit_Noise;
                    }
                }
            }

            // 3. Separable 1D square Chebyshev dilations (constant ~0.02 ms worst-case)
            DilateSeparableBox(_srcMask, SrcBit_Player, dim, 3, _tileFlags, TileFlag_Zone0Inner);
            DilateSeparableBox(_srcMask, SrcBit_Player, dim, 5, _tileFlags, TileFlag_Zone0Special);
            DilateSeparableBox(_srcMask, SrcBit_Player, dim, 8, _tileFlags, TileFlag_Zone1Crowd);
            DilateSeparableBox(_srcMask, SrcBit_Noise, dim, 9, _tileFlags, TileFlag_InNoiseField);
            SwarmAlgorithmicOptManager.RebuildFarZone10Mask(_srcMask, SrcBit_Player, dim, _horizScratch);

            for (int i = 0; i < needed; i++)
            {
                if (_prevSwarmTiles[i] != 0)
                    _tileFlags[i] |= TileFlag_SwarmPresence;
            }

            _builtSimTick = game.IAIterationInt;
            _fieldReadyForTick = true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void InvokeEntityUpdate(DXEntity entity)
        {
            if (_fastEntityUpdate == null) EnsureMeta();
            _fastEntityUpdate?.Invoke(entity);
        }

        internal static void ClearDormantBucketsOnReset()
        {
            for (int i = 0; i < _nonEmptyBucketTiles.Count; i++)
            {
                int tIdx = _nonEmptyBucketTiles[i];
                if ((uint)tIdx < (uint)_dormantBuckets.Length)
                {
                    _dormantBuckets[tIdx]?.Clear();
                    _bucketTileQueued[tIdx] = 0;
                }
            }
            _nonEmptyBucketTiles.Clear();
            Array.Clear(_entityDormantTilePlusOne, 0, _entityDormantTilePlusOne.Length);
            _dormantBucketedCount = 0;
            lock (_dormantMaskLock)
            {
                _pendingDormantMaskOps.Clear();
                _pendingDormantMaskOpCount = 0;
                _stagedDormantMaskDesired.Clear();
                _dormantStrippedOrigMask.Clear();
            }
        }

        internal static void FlushAllDormantBucketsToActive()
        {
            if (_dormantBucketedCount <= 0 && _nonEmptyBucketTiles.Count == 0)
                return;

            _wakeTilesScratch.Clear();
            for (int i = 0; i < _nonEmptyBucketTiles.Count; i++)
                _wakeTilesScratch.Add(_nonEmptyBucketTiles[i]);
            _wakeTilesScratch.Sort();

            for (int i = 0; i < _wakeTilesScratch.Count; i++)
                WakeTileBucketInternal(_wakeTilesScratch[i]);

            _nonEmptyBucketTiles.Clear();
            _dormantBucketedCount = 0;
        }

        private static void WakeTileBucketInternal(int tIdx)
        {
            if ((uint)tIdx >= (uint)_dormantBuckets.Length) return;
            _bucketTileQueued[tIdx] = 0;
            var bucket = _dormantBuckets[tIdx];
            if (bucket == null || bucket.Count == 0) return;

            if (bucket.Count > 1)
            {
                bucket.Sort((a, b) =>
                {
                    ulong idA = a != null ? a.ID : ulong.MaxValue;
                    ulong idB = b != null ? b.ID : ulong.MaxValue;
                    return idA.CompareTo(idB);
                });
            }

            for (int i = 0; i < bucket.Count; i++)
            {
                DXEntity ent = bucket[i];
                if (ent == null) continue;
                int rawIdx = _fastGetRawIndex != null ? _fastGetRawIndex(ent) : -1;
                if ((uint)rawIdx < (uint)_entityDormantTilePlusOne.Length && _entityDormantTilePlusOne[rawIdx] == tIdx + 1)
                {
                    _entityDormantTilePlusOne[rawIdx] = 0;
                    if ((uint)rawIdx < (uint)_entityDormantSimTick.Length)
                        _entityDormantSimTick[rawIdx] = 0;
                    if (_dormantBucketedCount > 0) _dormantBucketedCount--;
                }
                if (!ent.Disposed)
                {
                    ActiveUpdateEntityManager.WakeDormantEntity(ent);
                    StageDormantBodyMaskOp(ent, strip: false);
                }
            }
            bucket.Clear();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsEntityInDormantBucket(DXEntity entity)
        {
            if (_dormantBucketedCount <= 0 || entity == null || _fastGetRawIndex == null)
                return false;
            int rawIdx = _fastGetRawIndex(entity);
            return (uint)rawIdx < (uint)_entityDormantTilePlusOne.Length && _entityDormantTilePlusOne[rawIdx] > 0;
        }

        internal static void WakeDormantEntity(DXEntity entity)
        {
            if (_dormantBucketedCount <= 0 || entity == null || _fastGetRawIndex == null)
                return;
            int rawIdx = _fastGetRawIndex(entity);
            if ((uint)rawIdx >= (uint)_entityDormantTilePlusOne.Length)
                return;
            int tilePlusOne = _entityDormantTilePlusOne[rawIdx];
            if (tilePlusOne <= 0)
                return;

            _entityDormantTilePlusOne[rawIdx] = 0;
            if ((uint)rawIdx < (uint)_entityDormantSimTick.Length)
                _entityDormantSimTick[rawIdx] = 0;
            if (_dormantBucketedCount > 0) _dormantBucketedCount--;

            int tIdx = tilePlusOne - 1;
            var bucket = (uint)tIdx < (uint)_dormantBuckets.Length ? _dormantBuckets[tIdx] : null;
            if (bucket != null)
            {
                for (int i = bucket.Count - 1; i >= 0; i--)
                {
                    if (ReferenceEquals(bucket[i], entity))
                    {
                        bucket.RemoveAt(i);
                        break;
                    }
                }
            }
            if (!entity.Disposed)
                ActiveUpdateEntityManager.WakeDormantEntity(entity);
            StageDormantBodyMaskOp(entity, strip: false);
        }

        internal static void RemoveFromDormantBucket(DXEntity entity)
        {
            if (_dormantBucketedCount <= 0 || entity == null || _fastGetRawIndex == null)
                return;
            int rawIdx = _fastGetRawIndex(entity);
            if ((uint)rawIdx >= (uint)_entityDormantTilePlusOne.Length)
                return;
            int tilePlusOne = _entityDormantTilePlusOne[rawIdx];
            if (tilePlusOne <= 0)
                return;

            _entityDormantTilePlusOne[rawIdx] = 0;
            if ((uint)rawIdx < (uint)_entityDormantSimTick.Length)
                _entityDormantSimTick[rawIdx] = 0;
            if (_dormantBucketedCount > 0) _dormantBucketedCount--;

            int tIdx = tilePlusOne - 1;
            var bucket = (uint)tIdx < (uint)_dormantBuckets.Length ? _dormantBuckets[tIdx] : null;
            if (bucket != null)
            {
                for (int i = bucket.Count - 1; i >= 0; i--)
                {
                    if (ReferenceEquals(bucket[i], entity))
                    {
                        bucket.RemoveAt(i);
                        break;
                    }
                }
            }
            StageDormantBodyMaskOp(entity, strip: false);
        }

        private static void ParkIntoDormantBucket(DXEntity entity, int slotIdx, int rawIndex, int tileIdx)
        {
            if (rawIndex >= _entityDormantTilePlusOne.Length)
                Array.Resize(ref _entityDormantTilePlusOne, Math.Max(rawIndex + 16384, _entityDormantTilePlusOne.Length * 2));
            if (rawIndex >= _entityDormantSimTick.Length)
                Array.Resize(ref _entityDormantSimTick, Math.Max(rawIndex + 16384, _entityDormantSimTick.Length * 2));

            var bucket = _dormantBuckets[tileIdx];
            if (bucket == null)
            {
                bucket = new List<DXEntity>(8);
                _dormantBuckets[tileIdx] = bucket;
            }
            bucket.Add(entity);
            if (_bucketTileQueued[tileIdx] == 0)
            {
                _bucketTileQueued[tileIdx] = 1;
                _nonEmptyBucketTiles.Add(tileIdx);
            }
            _entityDormantTilePlusOne[rawIndex] = tileIdx + 1;
            _entityDormantSimTick[rawIndex] = int.MaxValue;
            _dormantBucketedCount++;
            ActiveUpdateEntityManager.ParkDormantSlot(entity, slotIdx);
            StageDormantBodyMaskOp(entity, strip: true);
        }

        internal static bool HasPendingDormantMaskOps => _pendingDormantMaskOpCount > 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StageDormantBodyMaskOp(DXEntity entity, bool strip)
        {
            if (!DormantNoCollisionEnabled || entity == null)
                return;
            lock (_dormantMaskLock)
            {
                if (_stagedDormantMaskDesired.TryGetValue(entity, out bool prev) && prev == strip)
                    return;
                _stagedDormantMaskDesired[entity] = strip;
                _pendingDormantMaskOps.Add(new PendingDormantMaskOp { Entity = entity, Strip = strip });
                _pendingDormantMaskOpCount = _pendingDormantMaskOps.Count;
            }
        }

        internal static void ApplyPendingDormantBodyMaskOps()
        {
            if (_pendingDormantMaskOpCount == 0)
                return;

            lock (_dormantMaskLock)
            {
                for (int i = 0; i < _pendingDormantMaskOps.Count; i++)
                {
                    var op = _pendingDormantMaskOps[i];
                    DXEntity ent = op.Entity;
                    if (ent == null) continue;

                    if (op.Strip && !ent.Disposed)
                    {
                        if (_stagedDormantMaskDesired.TryGetValue(ent, out bool want) && want)
                        {
                            if (!_dormantStrippedOrigMask.ContainsKey(ent)
                                && !SwarmAlgorithmicOptManager.IsKinematicBodyParked(ent))
                            {
                                var b = ent.Body;
                                if (b != null && b.Handle != IntPtr.Zero && ent.PhysicalType == DXBodyType.Dynamic
                                    && System.Runtime.InteropServices.Marshal.ReadIntPtr(b.Handle, 0x88) != IntPtr.Zero)
                                {
                                    uint col = b.CollisionMask;
                                    uint origMask = col != 0u ? col : ent.BodyCollisionMask;
                                    if (origMask != 0u)
                                    {
                                        // Keep CategoryMask intact so Space_BBQuery / Space_RayCast remain identical.
                                        b.CollisionMask = 0u;
                                        _dormantStrippedOrigMask[ent] = origMask;
                                    }
                                }
                            }
                        }
                    }
                    else
                    {
                        _stagedDormantMaskDesired.Remove(ent);
                        if (_dormantStrippedOrigMask.TryGetValue(ent, out uint origMask))
                        {
                            _dormantStrippedOrigMask.Remove(ent);
                            if (!ent.Disposed && !SwarmAlgorithmicOptManager.IsKinematicBodyParked(ent))
                            {
                                var b = ent.Body;
                                if (b != null && b.Handle != IntPtr.Zero
                                    && System.Runtime.InteropServices.Marshal.ReadIntPtr(b.Handle, 0x88) != IntPtr.Zero)
                                {
                                    b.CollisionMask = origMask;
                                }
                            }
                        }
                    }
                }
                _pendingDormantMaskOps.Clear();
                _pendingDormantMaskOpCount = 0;
            }
        }

        /// <summary>
        /// Drives the deterministic entity update loop over ActiveUpdateEntityManager._activeEntities,
        /// waking 4x4 dormant tile buckets deterministically when _tileFlags != 0 and skipping parked
        /// Zone 2D entities in O(active + waking) without scanning dormant zombies every tick.
        /// </summary>
        internal static void RunDeterministicEntityLoop(DXGame game, List<DXEntity> activeList)
        {
            if (activeList == null) return;
            int simTick = _builtSimTick;
            bool allowParking = EffectiveDormancyEnabled && !_bypassDormancyEndgame && _fieldReadyForTick;
            byte[] tileFlags = _tileFlags;
            int tileLen = tileFlags.Length;

            if (_dormantBucketedCount > 0 || _nonEmptyBucketTiles.Count > 0)
            {
                if (!allowParking)
                {
                    FlushAllDormantBucketsToActive();
                }
                else
                {
                    _wakeTilesScratch.Clear();
                    int writeTile = 0;
                    for (int i = 0; i < _nonEmptyBucketTiles.Count; i++)
                    {
                        int tIdx = _nonEmptyBucketTiles[i];
                        var bucket = (uint)tIdx < (uint)_dormantBuckets.Length ? _dormantBuckets[tIdx] : null;
                        if (bucket == null || bucket.Count == 0)
                        {
                            if ((uint)tIdx < (uint)_bucketTileQueued.Length)
                                _bucketTileQueued[tIdx] = 0;
                            continue;
                        }

                        if ((uint)tIdx < (uint)tileLen && tileFlags[tIdx] != 0)
                        {
                            _wakeTilesScratch.Add(tIdx);
                            continue;
                        }

                        _nonEmptyBucketTiles[writeTile++] = tIdx;

                        if (!_curTickShowFullMap && _curTickHideEnemies && ((simTick + tIdx) & 7) == 0 && _curTickMapLayers != null)
                        {
                            for (int b = 0; b < bucket.Count; b++)
                            {
                                DXEntity bz = bucket[b];
                                var so = bz?.SceneObject;
                                if (so == null || bz.Disposed) continue;
                                Point bCell = bz.Cell;
                                bool watched = DeterministicFogWatchHelpers.IsCellWatchedForVisibility(_curTickMapLayers, bCell);
                                if (watched)
                                {
                                    if (!so.Visible) so.Visible = true;
                                    if (so.Opacity < 1f) so.Opacity = 1f;
                                }
                                else if (so.Opacity > 0f)
                                {
                                    so.Opacity = 0f;
                                }
                            }
                        }
                    }
                    if (writeTile < _nonEmptyBucketTiles.Count)
                        _nonEmptyBucketTiles.RemoveRange(writeTile, _nonEmptyBucketTiles.Count - writeTile);

                    if (_wakeTilesScratch.Count > 0)
                    {
                        if (_wakeTilesScratch.Count > 1)
                            _wakeTilesScratch.Sort();
                        for (int i = 0; i < _wakeTilesScratch.Count; i++)
                            WakeTileBucketInternal(_wakeTilesScratch[i]);
                    }
                }
            }

            _curTickZombieTotal += _dormantBucketedCount;
            _curTickDormantCount += _dormantBucketedCount;

            int initialCount = activeList.Count;
            int workers = Testing.TestHarnessConfig.ParallelWorkers;
            if (workers > 1 && initialCount >= 512 && _fieldReadyForTick && _metaValid
                && !(DeterministicSandboxPatches.DiagPerfSamplingActive && DeterministicSandboxPatches.DiagPerfDetail))
            {
                if (_preSlots.Length < initialCount)
                    _preSlots = new LodPreSlot[Math.Max(initialCount, _preSlots.Length * 2)];
                int maxRawCap = Math.Max(_entityTypeCacheByRawIdx.Length, initialCount + 32768);
                if (_entityTypeCacheByRawIdx.Length < maxRawCap)
                    Array.Resize(ref _entityTypeCacheByRawIdx, maxRawCap);
                if (_entityDormantSimTick.Length < maxRawCap)
                    Array.Resize(ref _entityDormantSimTick, maxRawCap);

                bool dormEnabled = EffectiveDormancyEnabled;
                bool behLodEnabled = EffectiveBehaviourLodEnabled;
                bool showFullMap = _curTickShowFullMap;
                bool hideEnemies = _curTickHideEnemies;
                bool bypassEndgame = _bypassDormancyEndgame;
                bool directPhys = LockstepClock.NativePhysicsDirectAccessor.IsEnabled;
                int dim = _tileDim;
                int wCount = Math.Min(8, workers);

                System.Threading.Tasks.Parallel.For(0, wCount, w =>
                {
                    int wStart = (int)(((long)initialCount * w) / wCount);
                    int wEnd = (int)(((long)initialCount * (w + 1)) / wCount);
                    PreClassifySlots(
                        activeList, wStart, wEnd, simTick, allowParking, dormEnabled, behLodEnabled,
                        showFullMap, hideEnemies, bypassEndgame, directPhys, tileFlags, tileLen, dim);
                });

                bool perfActive = DeterministicSandboxPatches.DiagPerfSamplingActive;
                int parkedLen = ActiveUpdateEntityManager.ParkedTilePlusOne.Length;
                int dormTickLen = _entityDormantSimTick.Length;
                int bucketLen = _dormantBuckets.Length;

                for (int j = 0; j < initialCount; j++)
                {
                    ref readonly LodPreSlot s = ref _preSlots[j];
                    byte act = s.Action;
                    if (act == PreAct_Skip)
                        continue;

                    if (act == PreAct_ParkedDormant)
                    {
                        _curTickZombieTotal++;
                        _curTickDormantCount++;
                        if ((uint)s.RawIdx < (uint)dormTickLen)
                            _entityDormantSimTick[s.RawIdx] = simTick + 1;
                        continue;
                    }

                    DXEntity ent = activeList[j];
                    if (act == PreAct_InvokeRaw)
                    {
                        InvokeEntityUpdate(ent);
                        continue;
                    }

                    if (act == PreAct_Fallback)
                    {
                        if ((uint)j < (uint)parkedLen && ActiveUpdateEntityManager.ParkedTilePlusOne[j] != 0)
                        {
                            ActiveUpdateEntityManager.ParkedTilePlusOne[j] = 0;
                            ActiveUpdateEntityManager.DormantStreakBySlot[j] = 0;
                        }
                        UpdateEntitySlotInDeterministicLoop(ent, j);
                        continue;
                    }

                    _curTickZombieTotal++;
                    if ((s.StateMask & StateBit_AttackCC) != 0)
                        StampNextTickSwarmPresence(s.CellX, s.CellY);

                    if (act == PreAct_Dormant)
                    {
                        SwarmAlgorithmicOptManager.UnparkKinematicBody(ent);
                        _curTickDormantCount++;
                        if (s.RawIdx >= 0)
                        {
                            if (s.RawIdx >= _entityDormantSimTick.Length)
                                Array.Resize(ref _entityDormantSimTick, Math.Max(s.RawIdx + 16384, _entityDormantSimTick.Length * 2));
                            _entityDormantSimTick[s.RawIdx] = simTick + 1;
                        }

                        if ((uint)j < (uint)parkedLen && (uint)s.TileIdx < (uint)bucketLen)
                        {
                            byte streak = ActiveUpdateEntityManager.DormantStreakBySlot[j];
                            if (streak < 8) streak++;
                            ActiveUpdateEntityManager.DormantStreakBySlot[j] = streak;
                            if (streak >= 2 && s.RawIdx >= 0)
                            {
                                ParkIntoDormantBucket(ent, j, s.RawIdx, s.TileIdx);
                                continue;
                            }
                        }

                        if (!showFullMap && hideEnemies && (unchecked((uint)(simTick + ent.HashCode)) & 7u) == 0u)
                        {
                            var so = ent.SceneObject;
                            if (so != null)
                            {
                                bool watched = DeterministicFogWatchHelpers.IsCellWatchedForVisibility(_curTickMapLayers, new Point(s.CellX, s.CellY));
                                if (watched)
                                {
                                    if (!so.Visible) so.Visible = true;
                                    if (so.Opacity < 1f) so.Opacity = 1f;
                                }
                                else if (so.Opacity > 0f)
                                {
                                    so.Opacity = 0f;
                                }
                            }
                        }
                        continue;
                    }

                    if ((uint)j < (uint)parkedLen)
                    {
                        ActiveUpdateEntityManager.ParkedTilePlusOne[j] = 0;
                        ActiveUpdateEntityManager.DormantStreakBySlot[j] = 0;
                    }

                    if (s.NeedKinUpdate != 0)
                    {
                        SwarmAlgorithmicOptManager.UpdateZombieKinematicEligibility(
                            ent, s.RawIdx, s.TileIdx, s.TileFlags,
                            (s.StateMask & (StateBit_UrgentActive | StateBit_Disabled)) != 0,
                            (s.StateMask & StateBit_MovableMarchFar) != 0);
                    }

                    if (act == PreAct_Flat)
                    {
                        if (SwarmAlgorithmicOptManager.RunFlatZombieStepDirect(ent))
                        {
                            if (s.SkipLodStep != 0 && ((simTick + ent.HashCode) & 1) == 0 && perfActive)
                                DiagWindowBehLodSkipped++;
                            continue;
                        }
                        // Fallback if _fastFlatZombieStep returned false
                        act = s.SkipLodStep != 0 ? PreAct_InvokeSkipStep : PreAct_InvokeFull;
                    }

                    if (act == PreAct_InvokeSkipStep)
                    {
                        _activeSequentialZombie = ent;
                        _activeSequentialSkipStep = true;
                        InvokeEntityUpdate(ent);
                        _activeSequentialSkipStep = false;
                        _activeSequentialZombie = null;
                    }
                    else if (act == PreAct_InvokeSkipMovBeh)
                    {
                        _activeSequentialZombie = ent;
                        _activeSequentialSkipMovGate = true;
                        _activeSequentialSkipStep = true;
                        InvokeEntityUpdate(ent);
                        _activeSequentialSkipStep = false;
                        _activeSequentialSkipMovGate = false;
                        _activeSequentialZombie = null;
                    }
                    else
                    {
                        InvokeEntityUpdate(ent);
                    }
                }

                // Any entities spawned dynamically mid-tick (j >= initialCount)
                for (int j = initialCount; j < activeList.Count; j++)
                {
                    DXEntity ent = activeList[j];
                    if (ent != null && (ent.Flags & (DXEntity.DXEntityFlags.Disposed | DXEntity.DXEntityFlags.FreeingToPool)) == 0)
                        UpdateEntitySlotInDeterministicLoop(ent, j);
                }
                return;
            }

            for (int j = 0; j < activeList.Count; j++)
            {
                if (allowParking && (uint)j < (uint)ActiveUpdateEntityManager.ParkedTilePlusOne.Length)
                {
                    ushort parkedPlusOne = ActiveUpdateEntityManager.ParkedTilePlusOne[j];
                    if (parkedPlusOne != 0)
                    {
                        int tIdx = parkedPlusOne - 1;
                        if ((uint)tIdx < (uint)tileLen && tileFlags[tIdx] == 0)
                        {
                            int hash = ActiveUpdateEntityManager.SlotHashCode[j];
                            if ((unchecked((uint)(simTick + hash)) & 7u) != 0u)
                            {
                                _curTickZombieTotal++;
                                _curTickDormantCount++;
                                int rIdx = ActiveUpdateEntityManager.SlotRawIndex[j];
                                if ((uint)rIdx < (uint)_entityDormantSimTick.Length)
                                    _entityDormantSimTick[rIdx] = simTick + 1;
                                continue;
                            }
                        }
                        else
                        {
                            ActiveUpdateEntityManager.ParkedTilePlusOne[j] = 0;
                            ActiveUpdateEntityManager.DormantStreakBySlot[j] = 0;
                        }
                    }
                }

                DXEntity ent = activeList[j];
                if (ent != null && (ent.Flags & (DXEntity.DXEntityFlags.Disposed | DXEntity.DXEntityFlags.FreeingToPool)) == 0)
                {
                    UpdateEntitySlotInDeterministicLoop(ent, j);
                }
            }
        }

        /// <summary>
        /// Replaces DXEntity.Update() inside DXGame.&lt;UpdateGameLogic&gt;b__'s IsIADeterministic loop.
        /// Evaluates both Stage 5A Dormancy and Stage 5B LOD step decision in ONE single lock-free pass,
        /// caching the result for CMovable.OnUpdate and ZXBehaviour.Run inside InvokeEntityUpdate.
        /// </summary>
        private static void PreClassifySlots(
            List<DXEntity> activeList,
            int start,
            int end,
            int simTick,
            bool allowParking,
            bool dormEnabled,
            bool behLodEnabled,
            bool showFullMap,
            bool hideEnemies,
            bool bypassEndgame,
            bool directPhys,
            byte[] tileFlags,
            int tileLen,
            int dim)
        {
            var pre = _preSlots;
            var parkedArr = ActiveUpdateEntityManager.ParkedTilePlusOne;
            int parkedLen = parkedArr.Length;
            var hashArr = ActiveUpdateEntityManager.SlotHashCode;
            var rawIdxArr = ActiveUpdateEntityManager.SlotRawIndex;
            var typeCache = _entityTypeCacheByRawIdx;
            int typeCacheLen = typeCache.Length;

            for (int j = start; j < end; j++)
            {
                if (allowParking && (uint)j < (uint)parkedLen)
                {
                    ushort parkedPlusOne = parkedArr[j];
                    if (parkedPlusOne != 0)
                    {
                        int tIdx = parkedPlusOne - 1;
                        if ((uint)tIdx < (uint)tileLen && tileFlags[tIdx] == 0)
                        {
                            int hash = hashArr[j];
                            if ((unchecked((uint)(simTick + hash)) & 7u) != 0u)
                            {
                                pre[j].Action = PreAct_ParkedDormant;
                                pre[j].RawIdx = rawIdxArr[j];
                                continue;
                            }
                        }
                    }
                }

                DXEntity ent = activeList[j];
                if (ent == null || (ent.Flags & (DXEntity.DXEntityFlags.Disposed | DXEntity.DXEntityFlags.FreeingToPool)) != 0)
                {
                    pre[j].Action = PreAct_Skip;
                    continue;
                }

                int cachedRawIdx = _fastGetRawIndex != null ? _fastGetRawIndex(ent) : -1;
                byte packedType = (uint)cachedRawIdx < (uint)typeCacheLen ? typeCache[cachedRawIdx] : (byte)0;
                byte kind;
                bool isStdZombieUpdate;
                if (packedType != 0)
                {
                    kind = (byte)((packedType & 0x07) - 1);
                    isStdZombieUpdate = (packedType & 0x08) != 0;
                }
                else
                {
                    Type entType = ent.GetType();
                    kind = ClassifyZombieType(entType);
                    isStdZombieUpdate = (kind == ZombieKind_StandardMelee || kind == ZombieKind_SpecialRanged)
                        && SwarmAlgorithmicOptManager.IsStandardZombieUpdateType(entType);
                    if ((uint)cachedRawIdx < (uint)typeCacheLen)
                        typeCache[cachedRawIdx] = (byte)(((kind + 1) & 0x07) | (isStdZombieUpdate ? 0x08 : 0));
                }

                if (kind == ZombieKind_NotZombie)
                {
                    pre[j].Action = PreAct_InvokeRaw;
                    continue;
                }
                if (kind == ZombieKind_CosmeticLocal || kind == ZombieKind_BossExempt || bypassEndgame)
                {
                    pre[j].Action = PreAct_Fallback;
                    continue;
                }

                Point rawCell = _fastGetRawCell(ent);
                int tx = rawCell.X >> TileShift;
                int ty = rawCell.Y >> TileShift;
                bool inBounds = (uint)tx < (uint)dim && (uint)ty < (uint)dim;
                int tileIdx = inBounds ? (ty * dim + tx) : -1;
                byte flags = tileIdx >= 0 ? tileFlags[tileIdx] : TileFlag_Zone0Inner;

                bool wantDormantCheck = dormEnabled && tileIdx >= 0 && flags == 0;
                int stateMask = _fastInspectZombie(ent, wantDormantCheck, out int cellX, out int cellY, out int rawIndex);

                pre[j].TileFlags = flags;
                pre[j].RawIdx = rawIndex;
                pre[j].TileIdx = tileIdx;
                pre[j].CellX = cellX;
                pre[j].CellY = cellY;
                pre[j].StateMask = stateMask;

                if ((stateMask & StateBit_Disabled) != 0)
                {
                    pre[j].Action = PreAct_Fallback;
                    continue;
                }

                if (wantDormantCheck && (stateMask & (StateBit_UrgentActive | StateBit_AttackCC | StateBit_HasGoalOrTarget)) == 0)
                {
                    var body = ent.Body;
                    bool bodyAtRest = true;
                    if (body != null && body.Handle != IntPtr.Zero && directPhys)
                    {
                        PointF vel = LockstepClock.NativePhysicsDirectAccessor.ReadVel(body.Handle);
                        if (vel.X * vel.X + vel.Y * vel.Y >= 0.0025f)
                            bodyAtRest = false;
                    }
                    uint dormantPhase = unchecked((uint)(simTick + ent.HashCode));
                    if (bodyAtRest && (dormantPhase % DormantRefreshTicks) != 0u)
                    {
                        pre[j].Action = PreAct_Dormant;
                        continue;
                    }
                }

                bool skipLodStep = false;
                int zUBucket = 3;
                byte zone0Bit = kind == ZombieKind_SpecialRanged ? TileFlag_Zone0Special : TileFlag_Zone0Inner;
                if ((stateMask & StateBit_UrgentActive) != 0 || (flags & zone0Bit) != 0)
                {
                    zUBucket = 0;
                }
                else if ((stateMask & StateBit_MovableMarchFar) != 0)
                {
                    zUBucket = (flags & TileFlag_Zone1Crowd) != 0 ? 1 : 2;
                    if (behLodEnabled)
                    {
                        uint phase = unchecked((uint)(simTick + ent.HashCode));
                        skipLodStep = (flags & TileFlag_Zone1Crowd) != 0
                            ? (phase % 12u) != 0u
                            : (phase & 7u) != 0u;
                    }
                }

                pre[j].SkipLodStep = skipLodStep ? (byte)1 : (byte)0;
                pre[j].NeedKinUpdate = SwarmAlgorithmicOptManager.NeedsKinematicEligibilityUpdate(
                    ent, rawIndex, tileIdx, flags,
                    (stateMask & (StateBit_UrgentActive | StateBit_Disabled)) != 0,
                    (stateMask & StateBit_MovableMarchFar) != 0) ? (byte)1 : (byte)0;
                if ((stateMask & (StateBit_UrgentActive | StateBit_Disabled)) == 0
                    && SwarmAlgorithmicOptManager.CanRunFlatZombieUpdate(ent, simTick, skipLodStep, showFullMap, hideEnemies, isStdZombieUpdate))
                {
                    pre[j].Action = PreAct_Flat;
                }
                else if (skipLodStep)
                {
                    pre[j].Action = PreAct_InvokeSkipStep;
                }
                else if (zUBucket == 2 && SwarmAlgorithmicOptManager.IsEntityInFarKinematicZone(tileIdx))
                {
                    pre[j].Action = PreAct_InvokeSkipMovBeh;
                }
                else
                {
                    pre[j].Action = PreAct_InvokeFull;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void UpdateEntityInDeterministicLoop(DXEntity entity)
        {
            UpdateEntitySlotInDeterministicLoop(entity, -1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ClearEntityTypeCache(DXEntity entity)
        {
            if (entity == null || _fastGetRawIndex == null) return;
            int rawIdx = _fastGetRawIndex(entity);
            if ((uint)rawIdx < (uint)_entityTypeCacheByRawIdx.Length)
                _entityTypeCacheByRawIdx[rawIdx] = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void UpdateEntitySlotInDeterministicLoop(DXEntity entity, int slotIdx)
        {
            if (entity == null) return;
            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive && DeterministicSandboxPatches.DiagPerfDetail;
            long tLoop0 = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            if (!_fieldReadyForTick || !LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel)
            {
                InvokeEntityUpdate(entity);
                return;
            }

            int cachedRawIdx = _fastGetRawIndex != null ? _fastGetRawIndex(entity) : -1;
            byte packedType = (uint)cachedRawIdx < (uint)_entityTypeCacheByRawIdx.Length
                ? _entityTypeCacheByRawIdx[cachedRawIdx]
                : (byte)0;
            byte kind;
            bool isStdZombieUpdate;
            if (packedType != 0)
            {
                kind = (byte)((packedType & 0x07) - 1);
                isStdZombieUpdate = (packedType & 0x08) != 0;
            }
            else
            {
                Type entType = entity.GetType();
                kind = ClassifyZombieType(entType);
                isStdZombieUpdate = (kind == ZombieKind_StandardMelee || kind == ZombieKind_SpecialRanged)
                    && SwarmAlgorithmicOptManager.IsStandardZombieUpdateType(entType);
                if (cachedRawIdx >= 0)
                {
                    if (cachedRawIdx >= _entityTypeCacheByRawIdx.Length)
                        Array.Resize(ref _entityTypeCacheByRawIdx, Math.Max(cachedRawIdx + 16384, _entityTypeCacheByRawIdx.Length * 2));
                    _entityTypeCacheByRawIdx[cachedRawIdx] = (byte)(((kind + 1) & 0x07) | (isStdZombieUpdate ? 0x08 : 0));
                }
            }
            if (kind == ZombieKind_NotZombie)
            {
                long t0 = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
                InvokeEntityUpdate(entity);
                if (samplePerf)
                {
                    long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                    long dt = t1 - t0;
                    DiagLogicNotZTicks += dt;
                    DiagLogicLoopTicks += t1 - tLoop0;
                    DiagLogicNotZCount++;
                    Type nt = entity.GetType();
                    DiagNotZTicksByType[nt] = (DiagNotZTicksByType.TryGetValue(nt, out long prevT) ? prevT : 0L) + dt;
                    DiagNotZCountByType[nt] = (DiagNotZCountByType.TryGetValue(nt, out long prevC) ? prevC : 0L) + 1L;
                }
                return;
            }

            if (kind == ZombieKind_CosmeticLocal)
            {
                if ((entity.ID & 0x8000000000000000UL) != 0UL)
                {
                    int cSimTick = _builtSimTick;
                    if (_hasLocalCamSceneBounds && (unchecked((uint)(cSimTick + entity.HashCode)) & 31u) != 0u)
                    {
                        Point cCell = _fastGetRawCell(entity);
                        PointF cScenePt = DXWorldGrid.ScenePointFromWorldCell(cCell.X, cCell.Y);
                        if (!_localCamSceneBounds.Contains(cScenePt))
                        {
                            int cRawIdx = _fastGetRawIndex(entity);
                            if (cRawIdx >= 0)
                            {
                                if (cRawIdx >= _entityDormantSimTick.Length)
                                    Array.Resize(ref _entityDormantSimTick, Math.Max(cRawIdx + 16384, _entityDormantSimTick.Length * 2));
                                _entityDormantSimTick[cRawIdx] = cSimTick + 1;
                            }
                            return;
                        }
                    }

                    LockstepClock.EnterVisualVfxContext();
                    try
                    {
                        InvokeEntityUpdate(entity);
                    }
                    finally
                    {
                        LockstepClock.ExitVisualVfxContext();
                    }
                    return;
                }

                InvokeEntityUpdate(entity);
                return;
            }

            _curTickZombieTotal++;
            if (kind == ZombieKind_BossExempt || _bypassDormancyEndgame)
            {
                if (kind == ZombieKind_BossExempt)
                {
                    int stBoss = _fastInspectZombie(entity, false, out int bx, out int by, out _);
                    if ((stBoss & StateBit_AttackCC) != 0)
                        StampNextTickSwarmPresence(bx, by);
                }
                long tB0 = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
                InvokeEntityUpdate(entity);
                if (samplePerf)
                {
                    long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                    long dt = t1 - tB0;
                    DiagLogicZUpdTicks += dt;
                    DiagLogicZUpdCount++;
                    DiagLogicZUOtherTicks += dt;
                    DiagLogicZUOtherCount++;
                    DiagLogicLoopTicks += t1 - tLoop0;
                }
                return;
            }

            Point rawCell = _fastGetRawCell(entity);
            int tx = rawCell.X >> TileShift;
            int ty = rawCell.Y >> TileShift;
            int dim = _tileDim;
            bool inBounds = (uint)tx < (uint)dim && (uint)ty < (uint)dim;
            int tileIdx = inBounds ? (ty * dim + tx) : -1;
            byte flags = tileIdx >= 0 ? _tileFlags[tileIdx] : TileFlag_Zone0Inner;

            bool wantDormantCheck = EffectiveDormancyEnabled && tileIdx >= 0 && flags == 0;
            int stateMask = _fastInspectZombie(entity, wantDormantCheck, out int cellX, out int cellY, out int rawIndex);
            if ((stateMask & StateBit_AttackCC) != 0)
                StampNextTickSwarmPresence(cellX, cellY);

            int simTick = _builtSimTick;
            uint dormantPhase = unchecked((uint)(simTick + entity.HashCode));
            bool dormantRefreshTick = (dormantPhase % DormantRefreshTicks) == 0u;

            // Custom-map InfectedDisabledUntilWatched: only evaluate every 30 ticks (IsIAFrameModule(60))
            if ((stateMask & StateBit_Disabled) != 0)
            {
                if ((uint)slotIdx < (uint)ActiveUpdateEntityManager.ParkedTilePlusOne.Length)
                {
                    ActiveUpdateEntityManager.ParkedTilePlusOne[slotIdx] = 0;
                    ActiveUpdateEntityManager.DormantStreakBySlot[slotIdx] = 0;
                }
                if ((unchecked((uint)(simTick + entity.HashCode)) % 30u) == 0u)
                    InvokeEntityUpdate(entity);
                return;
            }

            // Stage 5A: Zone 2D Full Dormancy when tile is completely silent & idle
            if (wantDormantCheck && (stateMask & (StateBit_UrgentActive | StateBit_AttackCC | StateBit_HasGoalOrTarget)) == 0)
            {
                var body = entity.Body;
                bool bodyAtRest = true;
                if (body != null && body.Handle != IntPtr.Zero && LockstepClock.NativePhysicsDirectAccessor.IsEnabled)
                {
                    PointF vel = LockstepClock.NativePhysicsDirectAccessor.ReadVel(body.Handle);
                    if (vel.X * vel.X + vel.Y * vel.Y >= 0.0025f)
                        bodyAtRest = false;
                }

                if (bodyAtRest && !dormantRefreshTick)
                {
                    SwarmAlgorithmicOptManager.UnparkKinematicBody(entity);
                    _curTickDormantCount++;
                    if (rawIndex >= 0)
                    {
                        if (rawIndex >= _entityDormantSimTick.Length)
                            Array.Resize(ref _entityDormantSimTick, Math.Max(rawIndex + 16384, _entityDormantSimTick.Length * 2));
                        _entityDormantSimTick[rawIndex] = simTick + 1;
                    }

                    if ((uint)slotIdx < (uint)ActiveUpdateEntityManager.ParkedTilePlusOne.Length && (uint)tileIdx < (uint)_dormantBuckets.Length)
                    {
                        byte streak = ActiveUpdateEntityManager.DormantStreakBySlot[slotIdx];
                        if (streak < 8) streak++;
                        ActiveUpdateEntityManager.DormantStreakBySlot[slotIdx] = streak;
                        if (streak >= 2 && rawIndex >= 0)
                        {
                            ParkIntoDormantBucket(entity, slotIdx, rawIndex, tileIdx);
                            return;
                        }
                    }

                    if (!_curTickShowFullMap && _curTickHideEnemies && (unchecked((uint)(simTick + entity.HashCode)) & 7u) == 0u)
                    {
                        var so = entity.SceneObject;
                        if (so != null)
                        {
                            bool watched = DeterministicFogWatchHelpers.IsCellWatchedForVisibility(_curTickMapLayers, new Point(cellX, cellY));
                            if (watched)
                            {
                                if (!so.Visible) so.Visible = true;
                                if (so.Opacity < 1f) so.Opacity = 1f;
                            }
                            else if (so.Opacity > 0f)
                            {
                                so.Opacity = 0f;
                            }
                        }
                    }
                    return;
                }
            }

            if ((uint)slotIdx < (uint)ActiveUpdateEntityManager.ParkedTilePlusOne.Length)
            {
                ActiveUpdateEntityManager.ParkedTilePlusOne[slotIdx] = 0;
                ActiveUpdateEntityManager.DormantStreakBySlot[slotIdx] = 0;
            }

            SwarmAlgorithmicOptManager.UpdateZombieKinematicEligibility(
                entity,
                rawIndex,
                tileIdx,
                flags,
                (stateMask & (StateBit_UrgentActive | StateBit_Disabled)) != 0,
                (stateMask & StateBit_MovableMarchFar) != 0);

            // Stage 5B: Precompute single-pass phase-congruent LOD decision for both CMovable & ZXBehaviour
            bool skipLodStep = false;
            int zUBucket = 3; // 0=Zone0/Urgent, 1=Zone1 wake, 2=Zone2M wake, 3=Other(non-march)
            byte zone0Bit = kind == ZombieKind_SpecialRanged ? TileFlag_Zone0Special : TileFlag_Zone0Inner;
            if ((stateMask & StateBit_UrgentActive) != 0 || (flags & zone0Bit) != 0)
            {
                zUBucket = 0;
            }
            else if ((stateMask & StateBit_MovableMarchFar) != 0)
            {
                if ((flags & TileFlag_Zone1Crowd) != 0)
                    zUBucket = 1;
                else
                    zUBucket = 2;

                if (EffectiveBehaviourLodEnabled)
                {
                    uint phase = unchecked((uint)(simTick + entity.HashCode));
                    skipLodStep = (flags & TileFlag_Zone1Crowd) != 0
                        ? (phase % 12u) != 0u  // Zone 1 (13..32 cells): every 12 ticks (6x reduction)
                        : (phase & 7u) != 0u;  // Zone 2M (>32 cells):   every 8 ticks (4x reduction)
                }
            }

            long tFlat0 = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            if ((stateMask & (StateBit_UrgentActive | StateBit_Disabled)) == 0
                && SwarmAlgorithmicOptManager.TryRunFlatZombieUpdate(entity, simTick, skipLodStep, _curTickShowFullMap, _curTickHideEnemies, isStdZombieUpdate))
            {
                if (samplePerf)
                {
                    long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                    DiagLogicFlatTicks += t1 - tFlat0;
                    DiagLogicLoopTicks += t1 - tLoop0;
                }
                if (skipLodStep && ((simTick + entity.HashCode) & 1) == 0 && DeterministicSandboxPatches.DiagPerfSamplingActive)
                    DiagWindowBehLodSkipped++;
                return;
            }

            long tZ0 = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            if (skipLodStep)
            {
                _activeSequentialZombie = entity;
                _activeSequentialSkipStep = true;
                if (samplePerf) DiagMeasuringZoneBucket = 4;
                InvokeEntityUpdate(entity);
                DiagMeasuringZoneBucket = -1;
                _activeSequentialSkipStep = false;
                _activeSequentialZombie = null;
                if (samplePerf)
                {
                    long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                    long dt = t1 - tZ0;
                    DiagLogicZSkipUpdTicks += dt;
                    DiagLogicLoopTicks += t1 - tLoop0;
                    DiagLogicZSkipUpdCount++;
                    if (((simTick + entity.HashCode) % 15) == 0)
                    {
                        DiagZSU15Ticks += dt;
                        DiagZSU15Count++;
                    }
                }
            }
            else
            {
                bool skipMovGate = zUBucket == 2
                    && (stateMask & StateBit_Disabled) == 0
                    && SwarmAlgorithmicOptManager.IsEntityInFarKinematicZone(tileIdx);
                if (skipMovGate)
                {
                    _activeSequentialZombie = entity;
                    _activeSequentialSkipMovGate = true;
                    _activeSequentialSkipStep = true;
                }
                if (samplePerf && (zUBucket == 1 || zUBucket == 2)) DiagMeasuringZoneBucket = zUBucket;
                InvokeEntityUpdate(entity);
                DiagMeasuringZoneBucket = -1;
                if (skipMovGate)
                {
                    _activeSequentialSkipStep = false;
                    _activeSequentialSkipMovGate = false;
                    _activeSequentialZombie = null;
                }
                if (samplePerf)
                {
                    long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                    long dt = t1 - tZ0;
                    DiagLogicZUpdTicks += dt;
                    DiagLogicLoopTicks += t1 - tLoop0;
                    DiagLogicZUpdCount++;
                    if (zUBucket == 0) { DiagLogicZU0Ticks += dt; DiagLogicZU0Count++; }
                    else if (zUBucket == 1) { DiagLogicZU1Ticks += dt; DiagLogicZU1Count++; }
                    else if (zUBucket == 2) { DiagLogicZU2Ticks += dt; DiagLogicZU2Count++; }
                    else { DiagLogicZUOtherTicks += dt; DiagLogicZUOtherCount++; }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool ShouldSkipZombieBehaviourThisTick(DXEntity entity)
        {
            if (_activeSequentialSkipStep && ReferenceEquals(entity, _activeSequentialZombie))
            {
                if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                    DiagWindowBehLodSkipped++;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Thread-safe, read-only query used by PrecomputedPerceptionManager.PrecomputeRange (after
        /// RebuildForTick has already completed on the same SimTick) to skip raycast precomputation
        /// for zombies whose CBehaviour will be skipped by Stage 5A Dormancy or Stage 5B LOD.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool WillZombieSkipBehaviourInPrecompute(DXEntity entity, Point rawCell, int simTick)
        {
            if (!_fieldReadyForTick || _builtSimTick != simTick || _bypassDormancyEndgame || entity == null)
                return false;
            byte kind = ClassifyZombieType(entity.GetType());
            if (kind == ZombieKind_NotZombie || kind == ZombieKind_BossExempt || kind == ZombieKind_CosmeticLocal)
                return false;

            int tx = rawCell.X >> TileShift;
            int ty = rawCell.Y >> TileShift;
            int dim = _tileDim;
            bool inBounds = (uint)tx < (uint)dim && (uint)ty < (uint)dim;
            byte flags = inBounds ? _tileFlags[ty * dim + tx] : TileFlag_Zone0Inner;
            byte zone0Bit = kind == ZombieKind_SpecialRanged ? TileFlag_Zone0Special : TileFlag_Zone0Inner;
            if ((flags & zone0Bit) != 0)
                return false;

            bool wantDormantCheck = EffectiveDormancyEnabled && inBounds && flags == 0;
            uint phase = unchecked((uint)(simTick + entity.HashCode));
            bool dormantRefreshTick = (phase % DormantRefreshTicks) == 0u;
            bool wantLodSkip = EffectiveBehaviourLodEnabled
                && ((flags & TileFlag_Zone1Crowd) != 0 ? (phase % 12u) != 0u : (phase & 7u) != 0u);
            if (!wantDormantCheck && !wantLodSkip)
                return false;

            int stateMask = _fastInspectZombie(entity, wantDormantCheck, out _, out _, out _);
            if ((stateMask & StateBit_Disabled) != 0 && (phase % 30u) != 0u)
                return true;
            if (wantDormantCheck && !dormantRefreshTick
                && (stateMask & (StateBit_UrgentActive | StateBit_AttackCC | StateBit_HasGoalOrTarget)) == 0)
                return true;
            if (wantLodSkip && (stateMask & StateBit_UrgentActive) == 0 && (stateMask & StateBit_MovableMarchFar) != 0)
                return true;
            return false;
        }

        /// <summary>
        /// Replaces DXEntity.IsIAFrameModule(4) inside CMovable.OnUpdate (#=z5GPRaBw=) AFTER waypoint
        /// pop (Path.RemoveAt(0)) and smooth angle interpolation have already run. Keeps 100% vanilla
        /// %2 cadence for all humans, Bosses, Zone 0 combat, and near-arrival units, while aligning
        /// mid-march steering/straightening/stuck checks in Zone 1 (%6) and Zone 2M (&amp;7).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool CheckMovableFrameGate(DXEntity entity, int iteration)
        {
            if (entity == null) return false;
            if ((_activeSequentialSkipStep || _activeSequentialSkipMovGate) && ReferenceEquals(entity, _activeSequentialZombie))
                return false;
            if (iteration <= 1) return true;
            var game = DXGame.Current;
            return game != null && ((game.IAIterationInt + entity.HashCode) % (iteration >> 1)) == 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool CheckMovableCompFrameGate(DXComponent comp, int iteration)
        {
            if (comp == null) return false;
            DXEntity entity = comp.Entity;
            if (entity == null) return false;
            if ((_activeSequentialSkipStep || _activeSequentialSkipMovGate) && ReferenceEquals(entity, _activeSequentialZombie))
                return false;
            if (iteration <= 1) return true;
            var game = DXGame.Current;
            return game != null && ((game.IAIterationInt + entity.HashCode) % (iteration >> 1)) == 0;
        }

        /// <summary>
        /// Stage 5C: Executes Physics Loop 1 (StartUpdatePhysics) sequentially on the physics thread
        /// while bypassing resting dormant zombies via direct cpBody pointer velocity/force inspection.
        /// Immediately returns false when fewer than 256 zombies are dormant (e.g. Final Swarm) so
        /// DXPhysicWorld's inlined native loop runs with zero delegate overhead.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryGetDormancyTableForPhys1(out int[] dormArr, out int dormStamp)
        {
            if (_metaValid && _fieldReadyForTick && _builtSimTick >= 0 && EffectivePhys1BypassEnabled && EffectiveDormancyEnabled && (_curTickDormantCount > 0 || _dormantBucketedCount > 0))
            {
                dormArr = _entityDormantSimTick;
                dormStamp = _builtSimTick + 1;
                return dormArr != null;
            }
            dormArr = null;
            dormStamp = 0;
            return false;
        }

        internal static bool TryRunFilteredStartUpdatePhysics(int start, int end)
        {
            if (!_metaValid || _fastStartUpdatePhysics == null || _fastGetRawIndex == null)
                return false;
            bool wantDorm = EffectivePhys1BypassEnabled && _fieldReadyForTick && _builtSimTick >= 0 && EffectiveDormancyEnabled && (_curTickDormantCount >= 256 || _dormantBucketedCount >= 256);
            bool wantKin = SwarmAlgorithmicOptManager.IsFarKinematicEngaged || SwarmAlgorithmicOptManager.HasParkedOrPendingKinematicBodies;
            if (!wantDorm && !wantKin)
                return false;
            if (!LockstepClock.NativePhysicsDirectAccessor.IsEnabled)
                return false;

            var bodies = DXPhysicWorld.Bodies;
            if (bodies == null || start < 0 || end < start || end > bodies.Count)
                return false;

            if (wantKin)
                SwarmAlgorithmicOptManager.ApplyPendingKinematicTransitions();
            if (HasPendingDormantMaskOps)
                ApplyPendingDormantBodyMaskOps();

            int dormStamp = _builtSimTick + 1;
            int[] dormArr = _entityDormantSimTick;
            int dormLen = dormArr.Length;
            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive && DeterministicSandboxPatches.DiagPerfDetail;
            long skipped = 0;

            for (int i = start; i < end; i++)
            {
                DXPhysicBody b = bodies[i];
                DXEntity ent = b?.GameEntity;
                if (ent == null) continue;

                if (ent.PhysicalType != DXBodyType.Sensor)
                {
                    if (wantKin && SwarmAlgorithmicOptManager.IsKinematicBodyParked(ent))
                    {
                        skipped++;
                        continue;
                    }
                    int rawIdx = _fastGetRawIndex(ent);
                    if (wantDorm && (uint)rawIdx < (uint)dormLen
                        && (dormArr[rawIdx] == dormStamp || dormArr[rawIdx] == int.MaxValue)
                        && LockstepClock.NativePhysicsDirectAccessor.IsBodyAtRestZeroVelAndForce(b.Handle))
                    {
                        skipped++;
                        continue;
                    }
                }

                _fastStartUpdatePhysics(ent);
            }

            if (samplePerf && skipped > 0)
                DiagWindowPhys1Bypassed += skipped;
            return true;
        }
    }

    /// <summary>
    /// Stage 5B: Zero-overhead IL Transpiler on CMovable.OnUpdate (#=z5GPRaBw=) replacing its
    /// post-waypoint-pop IsIAFrameModule(4) call with ZombieSimulationLodManager.CheckMovableFrameGate.
    /// </summary>
    [HarmonyPatch]
    public static class CMovableMarchLodTranspiler
    {
        public static MethodBase TargetMethod()
        {
            Type tMov = GameBridge.TypeCMovable ?? GameBridge.GameAssembly?.GetType("ZX.Components.CMovable");
            return tMov != null ? AccessTools.DeclaredMethod(tMov, ObfuscatedSymbols.Method_CMovable_OnUpdate, Type.EmptyTypes) : null;
        }

        [HarmonyPrefix]
        public static void Prefix()
        {
            if (ZombieSimulationLodManager.DiagMeasuringZoneBucket >= 0)
                ZombieSimulationLodManager._diagZoneMovStart = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        [HarmonyFinalizer]
        public static void Finalizer()
        {
            int zb = ZombieSimulationLodManager.DiagMeasuringZoneBucket;
            if (zb >= 0 && ZombieSimulationLodManager._diagZoneMovStart != 0L)
            {
                long dt = System.Diagnostics.Stopwatch.GetTimestamp() - ZombieSimulationLodManager._diagZoneMovStart;
                if (zb == 1) ZombieSimulationLodManager.DiagZ1MovTicks += dt;
                else if (zb == 2) ZombieSimulationLodManager.DiagZ2MMovTicks += dt;
                else if (zb == 4) ZombieSimulationLodManager.DiagZSUMovTicks += dt;
                ZombieSimulationLodManager._diagZoneMovStart = 0L;
            }
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo mEntGate = AccessTools.Method(typeof(ZombieSimulationLodManager), nameof(ZombieSimulationLodManager.CheckMovableFrameGate),
                new[] { typeof(DXEntity), typeof(int) });
            MethodInfo mCompGate = AccessTools.Method(typeof(ZombieSimulationLodManager), nameof(ZombieSimulationLodManager.CheckMovableCompFrameGate),
                new[] { typeof(DXComponent), typeof(int) });

            var list = new List<CodeInstruction>(instructions);
            if (mEntGate == null || mCompGate == null) return list;

            int replaced = 0;
            for (int i = 0; i < list.Count; i++)
            {
                var ins = list[i];
                if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt)
                    && ins.operand is MethodInfo mi
                    && string.Equals(mi.Name, "IsIAFrameModule", StringComparison.Ordinal)
                    && mi.ReturnType == typeof(bool)
                    && mi.GetParameters().Length == 1)
                {
                    if (typeof(DXEntity).IsAssignableFrom(mi.DeclaringType))
                    {
                        ins.opcode = OpCodes.Call;
                        ins.operand = mEntGate;
                        replaced++;
                        break;
                    }
                    if (typeof(DXComponent).IsAssignableFrom(mi.DeclaringType))
                    {
                        ins.opcode = OpCodes.Call;
                        ins.operand = mCompGate;
                        replaced++;
                        break;
                    }
                }
            }

            if (replaced > 0)
                ModLogger.Info($"[Perf] Transpiled CMovable.OnUpdate frame gate for Stage 5B march LOD (replaced={replaced}).");
            else
                ModLogger.Warn("[ZombieLOD] CMovableMarchLodTranspiler did not match IsIAFrameModule(4); keeping vanilla CMovable cadence.");
            return list;
        }
    }
}
