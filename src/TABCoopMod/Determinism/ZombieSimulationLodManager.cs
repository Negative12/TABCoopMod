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
using ZX;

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

        // Strip native Chipmunk CollisionMask (keep CategoryMask intact) while zombies are parked in dormant buckets
        // so cpSpaceStep skips collision pair checks for far idle zombies. Set TABCOOP_DORMANT_NO_COLLISION=0 to disable.
        private static readonly bool DormantNoCollisionEnabled =
            !string.Equals(Environment.GetEnvironmentVariable("TABCOOP_DORMANT_NO_COLLISION"), "0", StringComparison.Ordinal);

        private struct DormantBucketEntry
        {
            public int TilePlusOne;
            public int LastRawIdx;
        }

        private struct DormantParkedState
        {
            public uint OrigMask;
            public int RawIdx;
            public bool ParkedOffMap;
        }

        private const int MaxDormantOffMapParksPerStep = 768;
        private static readonly IntPtr DormantMultiOccupantSentinel = new IntPtr(-1);
        private static readonly object _dormantMaskLock = new object();
        private static readonly List<DXEntity> _pendingDormantMaskQueue = new List<DXEntity>(2048);
        private static readonly HashSet<DXEntity> _pendingDormantMaskSet = new HashSet<DXEntity>();
        private static readonly Dictionary<DXEntity, bool> _stagedDormantMaskDesired = new Dictionary<DXEntity, bool>(4096);
        private static readonly Dictionary<DXEntity, DormantParkedState> _dormantParkedBodies = new Dictionary<DXEntity, DormantParkedState>(16384);
        private static readonly List<DXEntity> _dormantDeferredStripQueue = new List<DXEntity>(1024);
        private static IntPtr[] _dormantOffMapIdByRawIdx = new IntPtr[196608];
        private static readonly Dictionary<int, int> _dormantOffMapOccupants = new Dictionary<int, int>(64);
        private static volatile int _dormantOffMapCount;
        private static volatile int _pendingDormantMaskOpCount;

        // Bitmask returned by compiled fast inspector TABCoop_InspectZombieLod
        private const int StateBit_UrgentActive      = 1 << 0; // !IsAlive, damaged, pendingDelta!=0, WasAttacked, ForcedActivity
        private const int StateBit_Disabled          = 1 << 1; // !ZXEntity.Enabled (InfectedDisabledUntilWatched)
        private const int StateBit_AttackCC          = 1 << 2; // Unit.AttackCommandCenter == true
        private const int StateBit_HasGoalOrTarget   = 1 << 3; // Watcher target, BData target/noise/dest, or CMovable path/target
        private const int StateBit_MovableMarchFar   = 1 << 4; // CMovable.TargetPosition.HasValue && distSq > 4.0f && no pending path
        private const int StateBit_SafeParallelMov   = 1 << 5; // Movable has unchanged target + active path/direct flag (no immediate A* request)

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

        // Dense entity-index dormancy stamp + Entity.ID verification tables for O(1) collision-proof Physics Loop 1 lookup
        private static int[] _entityDormantSimTick = new int[196608];
        private static ulong[] _entityDormantIdByRawIdx = new ulong[196608];

        // 4x4-tile dormant buckets: parked Zone 2D zombies are removed from ActiveUpdateEntityManager._activeEntities
        // so normal gameplay ticks iterate O(active + waking) instead of scanning 20k+ dormant entities per tick.
        private static readonly List<DXEntity>[] _dormantBuckets = new List<DXEntity>[MaxTileDim * MaxTileDim];
        private static readonly Dictionary<DXEntity, DormantBucketEntry> _dormantByEntity = new Dictionary<DXEntity, DormantBucketEntry>(16384);
        private static readonly List<int> _nonEmptyBucketTiles = new List<int>(1024);
        private static readonly byte[] _bucketTileQueued = new byte[MaxTileDim * MaxTileDim];
        private static readonly List<int> _wakeTilesScratch = new List<int>(256);
        private static readonly List<DXEntity> _wakeEntitiesScratch = new List<DXEntity>(256);
        private static int _dormantBucketedCount;

        private const byte PreAct_Skip = 0;
        private const byte PreAct_ParkedDormant = 1;
        private const byte PreAct_InvokeRaw = 2;
        private const byte PreAct_Flat = 3;
        private const byte PreAct_Dormant = 4;
        private const byte PreAct_InvokeSkipStep = 5;
        private const byte PreAct_InvokeFull = 6;
        private const byte PreAct_Fallback = 7;
        private const byte PreAct_KinFastSkip = 8;
        private const byte PreAct_ParallelDone = 9;

        private const int MaxParallelLogicWorkers = 8;
        private const int MaxParallelLogicChunks = 32;
        private static readonly int[][] _parSeqQueues = new int[MaxParallelLogicChunks][];
        private static readonly int[] _parSeqCounts = new int[MaxParallelLogicChunks];
        private static readonly int[][] _parZone0Queues = new int[MaxParallelLogicChunks][];
        private static readonly int[] _parZone0Counts = new int[MaxParallelLogicChunks];
        private static readonly byte[][] _parWorkerSwarmSeen = new byte[MaxParallelLogicWorkers][];
        private static readonly int[][] _parWorkerSwarmTouched = new int[MaxParallelLogicWorkers][];
        private static readonly int[] _parWorkerSwarmTouchedCounts = new int[MaxParallelLogicWorkers];
        private static readonly int[] _parChunkZombieTotals = new int[MaxParallelLogicChunks];
        private static readonly long[] _parChunkFlatHits = new long[MaxParallelLogicChunks];
        private static readonly long[] _parChunkBehLodSkipped = new long[MaxParallelLogicChunks];
        private static readonly long[] _parChunkParallelLogicHits = new long[MaxParallelLogicChunks];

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
        private static int _preSlotLoopActiveSimTick = -1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void SetPreSlotLoopActive(int simTick)
        {
            _preSlotLoopActiveSimTick = simTick;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void MarkEntityPreSlotDirty(DXEntity entity)
        {
            if (_preSlotLoopActiveSimTick < 0 || entity == null)
                return;
            if (ActiveUpdateEntityManager.TryGetSlot(entity, out int slot)
                && (uint)slot < (uint)_preSlots.Length)
            {
                _preSlots[slot].Action = PreAct_Fallback;
            }
        }

        internal static int DormantBucketedCount => _dormantBucketedCount;

        // Current-entity single-pass LOD decision cached across CMovable.OnUpdate + ZXBehaviour.Run
        // inside UpdateEntityInDeterministicLoop or ExperimentalParallelLogic worker threads.
        [ThreadStatic]
        private static DXEntity _activeSequentialZombie;
        [ThreadStatic]
        private static bool _activeSequentialSkipStep;

        private static int _tileDim = MaxTileDim;
        private static int _nCells;
        private static int _builtSimTick = -1;
        private static DXLevel _builtLevel;
        private static bool _fieldReadyForTick;
        private static bool _bypassDormancyEndgame;
        private static bool _prevShowFullMap;
        private static bool _curTickShowFullMap;
        private static bool _curTickHideEnemies;
        private static bool _curTickInfectedDisabledUntilWatched;
        private static ZXTerrainResourceType[,] _curTickTerrainCells;
        private static int _curTickLiveZombieCount;
        private static object _curTickMapLayers;
        private static PropertyInfo _propExtInfectedDisabled;
        private static MethodInfo _methodExtGetCurrent;
        private static readonly object _zone0RangeCacheLock = new object();
        private static readonly Dictionary<RuntimeTypeHandle, bool> _zone0RangeSafeCache = new Dictionary<RuntimeTypeHandle, bool>(32);
        private static MethodInfo _mZone0GetAtkCmd;
        private static MethodInfo _mZone0GetCmdDefParams;
        private static MethodInfo _mZone0GetActionRange;
        private static bool _hasLocalCamSceneBounds;
        private static RectangleF _localCamSceneBounds;

        private static int _curTickDormantCount;
        private static int _curTickZombieTotal;
        internal static int LastTickDormantZombieCount { get; private set; }
        internal static int LastTickTotalZombieCount { get; private set; }
        internal static int CurrentOrLastDormantZombieCount =>
            _curTickDormantCount > 0 ? _curTickDormantCount : LastTickDormantZombieCount;

        // Window diagnostics for [Perf] log & T1-4 fine-grained Phase A / Phase B split
        internal static long DiagWindowDormantTicks;
        internal static long DiagWindowZombieTotalTicks;
        internal static double DiagLogicPhaseAMs;
        internal static double DiagLogicPhaseBHumanMs;
        internal static double DiagLogicPhaseBZone0Ms;
        internal static int DiagLogicPhaseBHumanCount;
        internal static int DiagLogicPhaseBZone0Count;
        internal static int DiagLogicPhaseADoneCount;
        private static long _curTickPhaseBHumanTicks;
        private static long _curTickPhaseBZone0Ticks;
        private static int _curTickPhaseBHumanCnt;
        private static int _curTickPhaseBZone0Cnt;
        internal static long DiagWindowBehLodSkipped;
        internal static long DiagWindowPhys1Bypassed;
        internal static long DiagWindowParallelLogicHits;

        internal static bool EffectiveExperimentalParallelLogicEnabled =>
            Sync.CoopSessionManager.IsInSyncedLevel
                ? Sync.CoopSessionManager.SyncedExperimentalParallelLogic
                : (Testing.TestHarnessConfig.HasExperimentalParallelLogicEnv
                    ? Testing.TestHarnessConfig.ExperimentalParallelLogic
                    : LocalPreferencesStore.ExperimentalParallelLogic);

        internal static bool EffectiveExpZone0FourColorEnabled =>
            Sync.CoopSessionManager.IsInSyncedLevel
                ? Sync.CoopSessionManager.SyncedExpZone0FourColor
                : Testing.TestHarnessConfig.ExpZone0FourColor;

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
            DiagWindowParallelLogicHits = 0;
            DiagLogicPhaseAMs = 0.0;
            DiagLogicPhaseBHumanMs = 0.0;
            DiagLogicPhaseBZone0Ms = 0.0;
            DiagLogicPhaseBHumanCount = 0;
            DiagLogicPhaseBZone0Count = 0;
            DiagLogicPhaseADoneCount = 0;
        }

        private static int _inlineFogVisibleFixCount;
        internal static int InlineFogVisibleFixCount => Volatile.Read(ref _inlineFogVisibleFixCount);

        internal static void Invalidate()
        {
            _fieldReadyForTick = false;
            _builtSimTick = -1;
            _builtLevel = null;
            _hasSeededSwarmTiles = false;
            _bypassDormancyEndgame = false;
            _prevShowFullMap = false;
            _curTickTerrainCells = null;
            _curTickLiveZombieCount = 0;
            _curTickInfectedDisabledUntilWatched = false;
            _activeSequentialZombie = null;
            _activeSequentialSkipStep = false;
            _preSlotLoopActiveSimTick = -1;
            _curTickDormantCount = 0;
            _curTickZombieTotal = 0;
            LastTickDormantZombieCount = 0;
            LastTickTotalZombieCount = 0;
            Volatile.Write(ref _inlineFogVisibleFixCount, 0);
            ResetPerfCounters();
            Array.Clear(_prevSwarmTiles, 0, _prevSwarmTiles.Length);
            Array.Clear(_nextSwarmTiles, 0, _nextSwarmTiles.Length);
            Array.Clear(_entityDormantSimTick, 0, _entityDormantSimTick.Length);
            Array.Clear(_entityDormantIdByRawIdx, 0, _entityDormantIdByRawIdx.Length);
            for (int w = 0; w < MaxParallelLogicWorkers; w++)
            {
                if (_parWorkerSwarmSeen[w] != null)
                    Array.Clear(_parWorkerSwarmSeen[w], 0, _parWorkerSwarmSeen[w].Length);
                _parWorkerSwarmTouchedCounts[w] = 0;
            }
            Array.Clear(_parSeqCounts, 0, _parSeqCounts.Length);
            Array.Clear(_parZone0Counts, 0, _parZone0Counts.Length);
            Zone0FourColorParallelExecutor.Reset();
            ClearDormantBucketsOnReset(restoreLiveMasks: false);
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

                    // CInflamable.IsBurning check (resolved by return type so Vanilla & TABModLoader both match).
                    Type tInflamable = asm.GetType("ZX.Components.CInflamable");
                    MethodInfo mGetInflamable = null;
                    MethodInfo mIsBurning = null;
                    if (tZxEntity != null && tInflamable != null)
                    {
                        foreach (var m in tZxEntity.GetMethods(F))
                        {
                            if (m.ReturnType == tInflamable && m.GetParameters().Length == 0)
                            {
                                mGetInflamable = m;
                                break;
                            }
                        }
                        mIsBurning = tInflamable.GetProperty("IsBurning", F)?.GetGetMethod(true);
                    }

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
                    var fMovLastTarget = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_LastEvaluatedTarget, F);
                    var fMovDirectPath = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_DirectPathFlag, F);
                    var fMovPathList = tMov?.GetField(ObfuscatedSymbols.Field_CMovable_PathList, F);
                    // 2-second stuck flag is declared immediately after Field_CMovable_DirectPathFlag in both
                    // Vanilla and TABModLoader CMovable layouts; it can trigger FindPathConcurrent on any even
                    // tick, so exclude stuck zombies from Phase-A S4 parallel execution.
                    FieldInfo fMovStuck2sFlag = null;
                    if (tMov != null && fMovDirectPath != null)
                    {
                        var movFields = tMov.GetFields(F | BindingFlags.DeclaredOnly);
                        for (int fi = 0; fi + 1 < movFields.Length; fi++)
                        {
                            if (movFields[fi] == fMovDirectPath && movFields[fi + 1].FieldType == typeof(bool))
                            {
                                fMovStuck2sFlag = movFields[fi + 1];
                                break;
                            }
                        }
                    }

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
                        // Burning full-HP zombies update Fire.Position -> DXWorldGrid.SetNewCellFor,
                        // which must run serially in Phase B (never concurrently inside Zone-0 workers).
                        if (mGetInflamable != null && mIsBurning != null)
                        {
                            var lblNotBurning = il.DefineLabel();
                            il.Emit(OpCodes.Ldloc, locZx);
                            il.Emit(OpCodes.Callvirt, mGetInflamable);
                            il.Emit(OpCodes.Dup);
                            il.Emit(OpCodes.Brfalse_S, lblNotBurning);
                            il.Emit(OpCodes.Callvirt, mIsBurning);
                            il.Emit(OpCodes.Brtrue, lblMarkUrgent);
                            il.Emit(OpCodes.Br_S, lblContinueWatcher);
                            il.MarkLabel(lblNotBurning);
                            il.Emit(OpCodes.Pop);
                        }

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
                        il.Emit(OpCodes.Brfalse, lblCheckPendingPath);

                        il.Emit(OpCodes.Ldloc, locMask);
                        il.Emit(OpCodes.Ldc_I4, StateBit_HasGoalOrTarget);
                        il.Emit(OpCodes.Or);
                        il.Emit(OpCodes.Stloc, locMask);

                        // Check pending path or newly computed path before allowing MovableMarchFar
                        il.Emit(OpCodes.Ldloc, locMov);
                        il.Emit(OpCodes.Ldfld, fMovPendingPath);
                        il.Emit(OpCodes.Brtrue, lblAfterMov);
                        if (fMovNewPath != null)
                        {
                            il.Emit(OpCodes.Ldloc, locMov);
                            il.Emit(OpCodes.Ldfld, fMovNewPath);
                            il.Emit(OpCodes.Brtrue, lblAfterMov);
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
                        il.Emit(OpCodes.Ble_Un, lblAfterMov);

                        il.Emit(OpCodes.Ldloc, locMask);
                        il.Emit(OpCodes.Ldc_I4, StateBit_MovableMarchFar);
                        il.Emit(OpCodes.Or);
                        il.Emit(OpCodes.Stloc, locMask);

                        // Also check if CMovable is in a steady-state march that cannot trigger A* on non-%180 ticks:
                        // _LastDestinyProcessed == TargetPosition.Value && (_IsTargetReachable || (_Path != null && _Path.Count > 1))
                        if (fMovLastTarget != null && fMovDirectPath != null && fMovPathList != null)
                        {
                            var mListCount = typeof(List<Point>).GetProperty("Count")?.GetGetMethod();
                            var mPfOpEq = typeof(PointF).GetMethod("op_Equality", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(PointF), typeof(PointF) }, null);
                            if (mListCount != null && mPfOpEq != null)
                            {
                                var lblSetSafeParMov = il.DefineLabel();
                                var locPathList = il.DeclareLocal(typeof(List<Point>));

                                il.Emit(OpCodes.Ldloc, locMov);
                                il.Emit(OpCodes.Ldfld, fMovLastTarget);
                                il.Emit(OpCodes.Ldloc, locTgtPos);
                                il.Emit(OpCodes.Call, mPfOpEq);
                                il.Emit(OpCodes.Brfalse, lblAfterMov);

                                if (fMovStuck2sFlag != null)
                                {
                                    il.Emit(OpCodes.Ldloc, locMov);
                                    il.Emit(OpCodes.Ldfld, fMovStuck2sFlag);
                                    il.Emit(OpCodes.Brtrue, lblAfterMov);
                                }

                                il.Emit(OpCodes.Ldloc, locMov);
                                il.Emit(OpCodes.Ldfld, fMovDirectPath);
                                il.Emit(OpCodes.Brtrue_S, lblSetSafeParMov);

                                il.Emit(OpCodes.Ldloc, locMov);
                                il.Emit(OpCodes.Ldfld, fMovPathList);
                                il.Emit(OpCodes.Stloc, locPathList);
                                il.Emit(OpCodes.Ldloc, locPathList);
                                il.Emit(OpCodes.Brfalse, lblAfterMov);
                                il.Emit(OpCodes.Ldloc, locPathList);
                                il.Emit(OpCodes.Callvirt, mListCount);
                                il.Emit(OpCodes.Ldc_I4_1);
                                il.Emit(OpCodes.Ble, lblAfterMov);

                                il.MarkLabel(lblSetSafeParMov);
                                il.Emit(OpCodes.Ldloc, locMask);
                                il.Emit(OpCodes.Ldc_I4, StateBit_SafeParallelMov);
                                il.Emit(OpCodes.Or);
                                il.Emit(OpCodes.Stloc, locMask);
                            }
                        }
                        il.Emit(OpCodes.Br, lblAfterMov);

                        il.MarkLabel(lblCheckPendingPath);
                        il.Emit(OpCodes.Ldloc, locMov);
                        il.Emit(OpCodes.Ldfld, fMovPendingPath);
                        il.Emit(OpCodes.Brfalse, lblAfterMov);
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
                    SwarmAlgorithmicOptManager.EnsureInitialized();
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
            StampNextTickSwarmPresenceTile(cx, cy, dim);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StampNextTickSwarmPresenceTile(int cx, int cy, int dim)
        {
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

        private static void EnsureParallelLogicBuffers(int wCount, int chunkCount, int initialCount, int tileLen)
        {
            int perChunkCap = Math.Max(128, (initialCount / Math.Max(1, chunkCount)) + 128);
            int swarmCap = Math.Max(MaxTileDim * MaxTileDim, tileLen);
            for (int c = 0; c < chunkCount; c++)
            {
                if (_parSeqQueues[c] == null || _parSeqQueues[c].Length < perChunkCap)
                    _parSeqQueues[c] = new int[perChunkCap];
                if (_parZone0Queues[c] == null || _parZone0Queues[c].Length < perChunkCap)
                    _parZone0Queues[c] = new int[perChunkCap];
            }
            for (int w = 0; w < wCount; w++)
            {
                if (_parWorkerSwarmSeen[w] == null || _parWorkerSwarmSeen[w].Length < swarmCap)
                    _parWorkerSwarmSeen[w] = new byte[swarmCap];
                if (_parWorkerSwarmTouched[w] == null || _parWorkerSwarmTouched[w].Length < swarmCap)
                    _parWorkerSwarmTouched[w] = new int[swarmCap];
                _parWorkerSwarmTouchedCounts[w] = 0;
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
            _preSlotLoopActiveSimTick = -1;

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
                if (_entityDormantIdByRawIdx.Length < neededIdx)
                    _entityDormantIdByRawIdx = new ulong[neededIdx];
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
            _curTickTerrainCells = GameBridge.GetTerrainResourceCells();
            _curTickLiveZombieCount = totalZombies;
            _curTickInfectedDisabledUntilWatched = ReadInfectedDisabledUntilWatched();
            if (Sync.CoopSessionManager.IsMultiFactionActive)
                GameBridge.GetAliveCommandCentersCached();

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

            // 1. Stamp player Structures & Humans (strictly WatchInterestMask = HasPeople | DeffensiveStructure,
            // excluding neutral Ruins, ExplosiveBarrels, Villages of Doom, and ambient Colonists!)
            if (_tStructure != null && game.EntitiesOfType(_tStructure) is HashSet<DXEntity> structs)
            {
                foreach (DXEntity e in structs)
                {
                    if (e != null && !e.Disposed && (e._BodyCategoryMask & ZombieWatcherCoarseGrid.WatchInterestMask) != 0u)
                        StampPlayerSourceFootprint(e);
                }
            }
            if (_tHuman != null && game.EntitiesOfType(_tHuman) is HashSet<DXEntity> humans)
            {
                foreach (DXEntity e in humans)
                {
                    if (e != null && !e.Disposed && (e._BodyCategoryMask & ZombieWatcherCoarseGrid.WatchInterestMask) != 0u)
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
            ulong prevUpdating = LockstepClock.AmbientUpdatingEntityId;
            LockstepClock.AmbientUpdatingEntityId = entity.ID;
            try
            {
                _fastEntityUpdate?.Invoke(entity);
            }
            finally
            {
                LockstepClock.AmbientUpdatingEntityId = prevUpdating;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StampDormancyRawIdx(DXEntity entity, int rawIdx, int stamp)
        {
            if (rawIdx < 0 || entity == null) return;
            ulong id = entity.ID;
            if (id == 0UL) return;
            if (rawIdx >= _entityDormantSimTick.Length)
            {
                int newCap = Math.Max(rawIdx + 16384, _entityDormantSimTick.Length * 2);
                Array.Resize(ref _entityDormantSimTick, newCap);
            }
            if (rawIdx >= _entityDormantIdByRawIdx.Length)
            {
                int newCap = Math.Max(rawIdx + 16384, _entityDormantIdByRawIdx.Length * 2);
                Array.Resize(ref _entityDormantIdByRawIdx, newCap);
            }
            _entityDormantIdByRawIdx[rawIdx] = id;
            _entityDormantSimTick[rawIdx] = stamp;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ClearDormancyRawIdx(ulong entityId, int rawIdx)
        {
            if (entityId == 0UL || (uint)rawIdx >= (uint)_entityDormantIdByRawIdx.Length)
                return;
            if (_entityDormantIdByRawIdx[rawIdx] == entityId)
            {
                _entityDormantIdByRawIdx[rawIdx] = 0UL;
                if ((uint)rawIdx < (uint)_entityDormantSimTick.Length)
                    _entityDormantSimTick[rawIdx] = 0;
            }
        }

        internal static bool HasPendingDormantMaskOps => _pendingDormantMaskOpCount > 0;
        internal static int DormantOffMapParkedCount => _dormantOffMapCount;

        internal static bool TryGetDormantRestoreState(DXEntity entity, out uint origMask, out bool parkedOffMap)
        {
            origMask = 0u;
            parkedOffMap = false;
            if (entity == null)
                return false;
            lock (_dormantMaskLock)
            {
                if (_dormantParkedBodies.Count == 0)
                    return false;
                if (!_dormantParkedBodies.TryGetValue(entity, out var st))
                    return false;
                origMask = st.OrigMask;
                parkedOffMap = st.ParkedOffMap;
                return true;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsDormantBodyParkedOffMap(DXEntity ent)
        {
            if (_dormantOffMapCount <= 0 || ent == null)
                return false;
            if (IntPtr.Size == 8 && _fastGetRawIndex != null)
            {
                int rawIdx = _fastGetRawIndex(ent);
                ulong id = ent.ID;
                IntPtr[] arr = System.Threading.Volatile.Read(ref _dormantOffMapIdByRawIdx);
                if (id != 0UL && (uint)rawIdx < (uint)arr.Length)
                {
                    IntPtr val = System.Threading.Volatile.Read(ref arr[rawIdx]);
                    if (val == IntPtr.Zero)
                        return false;
                    if (val == new IntPtr(unchecked((long)id)))
                        return true;
                }
            }
            lock (_dormantMaskLock)
            {
                return _dormantParkedBodies.TryGetValue(ent, out var st) && st.ParkedOffMap;
            }
        }

        private static int RegisterDormantOffMapRawIdxLocked(DXEntity entity)
        {
            if (IntPtr.Size != 8 || _fastGetRawIndex == null || entity == null || entity.ID == 0UL)
                return -1;
            int rawIdx = _fastGetRawIndex(entity);
            if (rawIdx < 0)
                return -1;

            IntPtr[] arr = _dormantOffMapIdByRawIdx;
            if (rawIdx >= arr.Length)
            {
                int newCap = Math.Max(rawIdx + 16384, arr.Length * 2);
                var next = new IntPtr[newCap];
                Array.Copy(arr, next, arr.Length);
                System.Threading.Volatile.Write(ref _dormantOffMapIdByRawIdx, next);
                arr = next;
            }

            IntPtr idPtr = new IntPtr(unchecked((long)entity.ID));
            IntPtr prev = arr[rawIdx];
            if (prev == IntPtr.Zero)
            {
                System.Threading.Volatile.Write(ref arr[rawIdx], idPtr);
            }
            else if (prev != idPtr)
            {
                if (prev != DormantMultiOccupantSentinel)
                    _dormantOffMapOccupants[rawIdx] = 2;
                else
                    _dormantOffMapOccupants[rawIdx] = (_dormantOffMapOccupants.TryGetValue(rawIdx, out int c) ? c : 1) + 1;
                System.Threading.Volatile.Write(ref arr[rawIdx], DormantMultiOccupantSentinel);
            }
            return rawIdx;
        }

        private static void UnregisterDormantOffMapRawIdxLocked(DXEntity entity, int cachedRawIdx)
        {
            if (IntPtr.Size != 8 || entity == null)
                return;
            int rawIdx = cachedRawIdx >= 0 ? cachedRawIdx : (_fastGetRawIndex != null ? _fastGetRawIndex(entity) : -1);
            IntPtr[] arr = _dormantOffMapIdByRawIdx;
            if ((uint)rawIdx >= (uint)arr.Length)
                return;

            IntPtr prev = arr[rawIdx];
            IntPtr idPtr = entity.ID != 0UL ? new IntPtr(unchecked((long)entity.ID)) : IntPtr.Zero;
            if (idPtr != IntPtr.Zero && prev == idPtr)
            {
                System.Threading.Volatile.Write(ref arr[rawIdx], IntPtr.Zero);
            }
            else if (prev == DormantMultiOccupantSentinel)
            {
                if (_dormantOffMapOccupants.TryGetValue(rawIdx, out int count) && count > 2)
                    _dormantOffMapOccupants[rawIdx] = count - 1;
                else if (count == 2)
                    _dormantOffMapOccupants[rawIdx] = 1;
                else
                {
                    _dormantOffMapOccupants.Remove(rawIdx);
                    System.Threading.Volatile.Write(ref arr[rawIdx], IntPtr.Zero);
                }
            }
        }

        private static void RestoreDormantBodyStateLocked(DXEntity ent, ref DormantParkedState st, bool restoreCollisionMask)
        {
            if (st.ParkedOffMap)
            {
                UnregisterDormantOffMapRawIdxLocked(ent, st.RawIdx);
                if (_dormantOffMapCount > 0)
                    _dormantOffMapCount--;
            }

            if (ent != null && !ent.Disposed)
            {
                var b = ent.Body;
                if (b != null && b.Handle != IntPtr.Zero)
                {
                    if (st.ParkedOffMap)
                    {
                        PointF curPos = ent.Position;
                        PointF lastPos = ent.LastPosition;
                        b.PhysicPosition = curPos;
                        b.PhysicVelocity = PointF.Empty;
                        b.PhysicForce = PointF.Empty;
                        b.PositionComputed = curPos;
                        b.LastPositionComputed = lastPos;
                    }
                    if (restoreCollisionMask && DeterministicPhysics.DeterministicPhysicsWorld.HasCollisionShape(b))
                    {
                        b.CollisionMask = st.OrigMask;
                    }
                }
            }

            st.ParkedOffMap = false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StageDormantBodyMaskOp(DXEntity entity, bool strip)
        {
            if (!DormantNoCollisionEnabled || entity == null)
                return;
            lock (_dormantMaskLock)
            {
                if (!strip && !_stagedDormantMaskDesired.ContainsKey(entity) && !_dormantParkedBodies.ContainsKey(entity))
                    return;
                if (_stagedDormantMaskDesired.TryGetValue(entity, out bool prev) && prev == strip)
                    return;
                _stagedDormantMaskDesired[entity] = strip;
                if (_pendingDormantMaskSet.Add(entity))
                {
                    _pendingDormantMaskQueue.Add(entity);
                    _pendingDormantMaskOpCount = _pendingDormantMaskQueue.Count;
                }
            }
        }

        internal static bool TryConsumeStrippedOrigMask(DXEntity entity, out uint origMask)
        {
            origMask = 0u;
            if (entity == null || _dormantParkedBodies.Count == 0)
                return false;
            lock (_dormantMaskLock)
            {
                if (_dormantParkedBodies.TryGetValue(entity, out var st))
                {
                    _dormantParkedBodies.Remove(entity);
                    _stagedDormantMaskDesired.Remove(entity);
                    origMask = st.OrigMask;
                    RestoreDormantBodyStateLocked(entity, ref st, restoreCollisionMask: false);
                    return origMask != 0u;
                }
                return false;
            }
        }

        private static readonly Comparer<DXEntity> _dormantEntityIdComparer =
            Comparer<DXEntity>.Create((a, b) => (a != null ? a.ID : ulong.MaxValue).CompareTo(b != null ? b.ID : ulong.MaxValue));

        internal static void ApplyPendingDormantBodyMaskOps()
        {
            if (_pendingDormantMaskOpCount == 0)
                return;

            lock (_dormantMaskLock)
            {
                if (_pendingDormantMaskQueue.Count == 0)
                {
                    _pendingDormantMaskOpCount = 0;
                    return;
                }

                // Always sort by Entity.ID so Host and Client process dormant parks/wakes in identical order.
                if (_pendingDormantMaskQueue.Count > 1)
                    _pendingDormantMaskQueue.Sort(_dormantEntityIdComparer);

                bool canOffMap = SwarmAlgorithmicOptManager.CanUseOffMapDynamicPark;
                int offMapParksDone = 0;
                _dormantDeferredStripQueue.Clear();

                for (int i = 0; i < _pendingDormantMaskQueue.Count; i++)
                {
                    DXEntity ent = _pendingDormantMaskQueue[i];
                    if (ent == null) continue;
                    _pendingDormantMaskSet.Remove(ent);

                    if (!_stagedDormantMaskDesired.TryGetValue(ent, out bool wantStrip))
                        continue;

                    if (wantStrip && !ent.Disposed)
                    {
                        if (canOffMap && offMapParksDone >= MaxDormantOffMapParksPerStep)
                        {
                            _dormantDeferredStripQueue.Add(ent);
                            continue;
                        }
                        _stagedDormantMaskDesired.Remove(ent);

                        if (!_dormantParkedBodies.ContainsKey(ent)
                            && !SwarmAlgorithmicOptManager.IsKinematicBodyParked(ent))
                        {
                            var b = ent.Body;
                            if (b != null && b.Handle != IntPtr.Zero && ent.PhysicalType == DXBodyType.Dynamic
                                && DeterministicPhysics.DeterministicPhysicsWorld.HasCollisionShape(b))
                            {
                                uint col = b.CollisionMask;
                                uint origMask = col != 0u ? col : ent.BodyCollisionMask;
                                if (origMask != 0u)
                                {
                                    // Keep BodyType=Dynamic and CategoryMask intact; strip CollisionMask and relocate
                                    // to a stateless deterministic off-map coordinate to eliminate BBTree overlap work.
                                    b.CollisionMask = 0u;
                                    b.PhysicVelocity = PointF.Empty;
                                    b.PhysicForce = PointF.Empty;
                                    b.Velocity = PointF.Empty;

                                    int rawIdx = -1;
                                    bool parkedOffMap = false;
                                    if (canOffMap)
                                    {
                                        b.PhysicPosition = SwarmAlgorithmicOptManager.ComputeDeterministicOffMapParkPos(ent.ID);
                                        rawIdx = RegisterDormantOffMapRawIdxLocked(ent);
                                        _dormantOffMapCount++;
                                        parkedOffMap = true;
                                        offMapParksDone++;
                                    }

                                    _dormantParkedBodies[ent] = new DormantParkedState
                                    {
                                        OrigMask = origMask,
                                        RawIdx = rawIdx,
                                        ParkedOffMap = parkedOffMap
                                    };
                                }
                            }
                        }
                    }
                    else
                    {
                        _stagedDormantMaskDesired.Remove(ent);
                        if (_dormantParkedBodies.TryGetValue(ent, out var st))
                        {
                            _dormantParkedBodies.Remove(ent);
                            bool restoreMask = !ent.Disposed && !SwarmAlgorithmicOptManager.IsKinematicBodyParked(ent);
                            RestoreDormantBodyStateLocked(ent, ref st, restoreCollisionMask: restoreMask);
                        }
                    }
                }

                _pendingDormantMaskQueue.Clear();
                _pendingDormantMaskSet.Clear();
                if (_dormantDeferredStripQueue.Count > 0)
                {
                    for (int i = 0; i < _dormantDeferredStripQueue.Count; i++)
                    {
                        DXEntity de = _dormantDeferredStripQueue[i];
                        if (_pendingDormantMaskSet.Add(de))
                            _pendingDormantMaskQueue.Add(de);
                    }
                    _dormantDeferredStripQueue.Clear();
                }
                _pendingDormantMaskOpCount = _pendingDormantMaskQueue.Count;
            }
        }

        internal static void ClearDormantBucketsOnReset(bool restoreLiveMasks)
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
            _dormantByEntity.Clear();
            _wakeEntitiesScratch.Clear();
            Array.Clear(_entityDormantIdByRawIdx, 0, _entityDormantIdByRawIdx.Length);
            Zone0FourColorParallelExecutor.Reset();
            Array.Clear(_entityDormantSimTick, 0, _entityDormantSimTick.Length);
            _dormantBucketedCount = 0;

            lock (_dormantMaskLock)
            {
                _pendingDormantMaskQueue.Clear();
                _pendingDormantMaskSet.Clear();
                _stagedDormantMaskDesired.Clear();
                _dormantDeferredStripQueue.Clear();
                if (!restoreLiveMasks)
                {
                    _pendingDormantMaskOpCount = 0;
                    _dormantParkedBodies.Clear();
                    Array.Clear(_dormantOffMapIdByRawIdx, 0, _dormantOffMapIdByRawIdx.Length);
                    _dormantOffMapOccupants.Clear();
                    _dormantOffMapCount = 0;
                }
                else
                {
                    // Mid-match rebuild on the same live level: keep _dormantParkedBodies and queue restores
                    // so live zombies never lose CollisionMask/PhysicPosition permanently.
                    foreach (var kv in _dormantParkedBodies)
                    {
                        DXEntity ent = kv.Key;
                        if (ent == null) continue;
                        _stagedDormantMaskDesired[ent] = false;
                        if (_pendingDormantMaskSet.Add(ent))
                            _pendingDormantMaskQueue.Add(ent);
                    }
                    _pendingDormantMaskOpCount = _pendingDormantMaskQueue.Count;
                }
            }
        }

        internal static void FlushAllDormantBucketsToActive()
        {
            if (_dormantBucketedCount <= 0 && _nonEmptyBucketTiles.Count == 0 && _dormantByEntity.Count == 0)
                return;

            _wakeTilesScratch.Clear();
            for (int i = 0; i < _nonEmptyBucketTiles.Count; i++)
                _wakeTilesScratch.Add(_nonEmptyBucketTiles[i]);
            _wakeTilesScratch.Sort();

            for (int i = 0; i < _wakeTilesScratch.Count; i++)
                WakeTileBucketInternal(_wakeTilesScratch[i]);

            _nonEmptyBucketTiles.Clear();
            _dormantByEntity.Clear();
            _dormantBucketedCount = 0;
        }

        internal static void FlushAllDormantBucketsAndRestoreMasks()
        {
            ActiveUpdateEntityManager.ClearAllParkedSlots();
            ApplyPendingDormantBodyMaskOps();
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
                if (_dormantByEntity.TryGetValue(ent, out var entry))
                {
                    _dormantByEntity.Remove(ent);
                    ClearDormancyRawIdx(ent.ID, entry.LastRawIdx);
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
            return _dormantBucketedCount > 0 && entity != null && _dormantByEntity.ContainsKey(entity);
        }

        internal static void WakeDormantEntity(DXEntity entity)
        {
            if (_dormantBucketedCount <= 0 || entity == null)
                return;
            if (!_dormantByEntity.TryGetValue(entity, out var entry))
                return;

            _dormantByEntity.Remove(entity);
            ClearDormancyRawIdx(entity.ID, entry.LastRawIdx);
            if (_dormantBucketedCount > 0) _dormantBucketedCount--;

            int tIdx = entry.TilePlusOne - 1;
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

        /// <summary>
        /// Deterministically wakes all Stage 5A bucket-parked dormant entities matching
        /// <paramref name="predicate"/> in ascending Entity.ID order, clearing any parked slot
        /// metadata and queuing CollisionMask/PhysicPosition restoration.
        /// </summary>
        internal static int WakeDormantEntitiesMatching(Predicate<DXEntity> predicate, List<DXEntity> wokenOut = null)
        {
            if (predicate == null || (_dormantBucketedCount <= 0 && _dormantByEntity.Count == 0))
                return 0;

            _wakeEntitiesScratch.Clear();
            foreach (var kv in _dormantByEntity)
            {
                DXEntity ent = kv.Key;
                if (ent != null && !ent.Disposed && predicate(ent))
                    _wakeEntitiesScratch.Add(ent);
            }

            int woken = _wakeEntitiesScratch.Count;
            if (woken == 0)
                return 0;

            if (woken > 1)
                _wakeEntitiesScratch.Sort(_dormantEntityIdComparer);

            for (int i = 0; i < woken; i++)
            {
                DXEntity ent = _wakeEntitiesScratch[i];
                ActiveUpdateEntityManager.ClearParkedSlot(ent);
                WakeDormantEntity(ent);
                wokenOut?.Add(ent);
            }
            _wakeEntitiesScratch.Clear();
            return woken;
        }

        internal static void RemoveFromDormantBucket(DXEntity entity)
        {
            if (entity == null || _dormantByEntity.Count == 0)
                return;
            if (!_dormantByEntity.TryGetValue(entity, out var entry))
                return;

            _dormantByEntity.Remove(entity);
            ClearDormancyRawIdx(entity.ID, entry.LastRawIdx);
            if (_dormantBucketedCount > 0) _dormantBucketedCount--;

            int tIdx = entry.TilePlusOne - 1;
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
            if (entity == null || _dormantByEntity.ContainsKey(entity))
                return;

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
            _dormantByEntity[entity] = new DormantBucketEntry
            {
                TilePlusOne = tileIdx + 1,
                LastRawIdx = rawIndex
            };
            StampDormancyRawIdx(entity, rawIndex, int.MaxValue);
            _dormantBucketedCount++;
            ActiveUpdateEntityManager.ParkDormantSlot(entity, slotIdx);
            StageDormantBodyMaskOp(entity, strip: true);
        }

        /// <summary>
        /// Drives the deterministic entity update loop over ActiveUpdateEntityManager._activeEntities,
        /// waking 4x4 dormant tile buckets deterministically when _tileFlags != 0 and running parallel
        /// Phase-A pre-classification before sequential Phase-B commit in strict slot order.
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
            int wCount = Math.Min(8, Math.Max(1, Testing.TestHarnessConfig.ParallelWorkers));
            bool bypassEndgamePreCheck = _bypassDormancyEndgame;
            bool expParLogic = EffectiveExperimentalParallelLogicEnabled && !bypassEndgamePreCheck;
            if (((wCount > 1 && initialCount >= 512) || expParLogic) && initialCount > 0 && _fieldReadyForTick && _metaValid)
            {
                if (_preSlots.Length < initialCount)
                    _preSlots = new LodPreSlot[Math.Max(initialCount, _preSlots.Length * 2)];
                ActiveUpdateEntityManager.EnsureSlotAuxCapacity(initialCount);

                bool dormEnabled = EffectiveDormancyEnabled;
                bool behLodEnabled = EffectiveBehaviourLodEnabled;
                bool showFullMap = _curTickShowFullMap;
                bool hideEnemies = _curTickHideEnemies;
                bool bypassEndgame = _bypassDormancyEndgame;
                bool detPhys = DeterministicPhysics.DeterministicPhysicsWorld.IsActive;
                bool directPhys = detPhys || LockstepClock.NativePhysicsDirectAccessor.IsEnabled;
                bool perfActive = DeterministicSandboxPatches.DiagPerfSamplingActive;
                int dim = _tileDim;

                if (expParLogic)
                {
                    if (detPhys)
                        DeterministicPhysics.DeterministicPhysicsWorld.PrepareForParallelQueries();
                    int effWorkers = initialCount >= 256 ? wCount : 1;
                    int chunkCount = effWorkers <= 1
                        ? 1
                        : Math.Min(MaxParallelLogicChunks, Math.Max(effWorkers * 4, initialCount / 512));
                    if (chunkCount > initialCount) chunkCount = initialCount;
                    EnsureParallelLogicBuffers(effWorkers, chunkCount, initialCount, tileLen);
                    bool coarseReady = ZombieWatcherCoarseGrid.IsReadyForCurrentTick();
                    bool hasFallenBases = Sync.CoopSessionManager.IsMultiFactionActive
                        && Sync.FactionOwnershipTracker.HasFallenBasesOrExiledPlayers;
                    bool zone0FourColorEnabled = EffectiveExpZone0FourColorEnabled && !hasFallenBases;
                    var terrainCells = _curTickTerrainCells;
                    int liveZombieCount = _curTickLiveZombieCount;
                    bool infectedDisabledUntilWatched = _curTickInfectedDisabledUntilWatched;

                    long tPhaseAStart = perfActive ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
                    try
                    {
                        SimWorkerPool.Shared.RunChunksWithWorker(chunkCount, effWorkers, (c, wid) =>
                        {
                            int cStart = (int)(((long)initialCount * c) / chunkCount);
                            int cEnd = (int)(((long)initialCount * (c + 1)) / chunkCount);
                            LockstepClock.IsParallelLogicSubWorker = true;
                            try
                            {
                                PreClassifyAndExecuteSafeParallelSlots(
                                    c, wid, activeList, cStart, cEnd, simTick, allowParking, dormEnabled, behLodEnabled,
                                    showFullMap, hideEnemies, bypassEndgame, directPhys, detPhys,
                                    coarseReady, hasFallenBases, zone0FourColorEnabled, perfActive,
                                    terrainCells, liveZombieCount, infectedDisabledUntilWatched, tileFlags, tileLen, dim);
                            }
                            finally
                            {
                                _activeSequentialSkipStep = false;
                                _activeSequentialZombie = null;
                                LockstepClock.IsParallelLogicSubWorker = false;
                            }
                        });
                    }
                    catch
                    {
                        // Clear any eager _parWorkerSwarmSeen marks left by a mid-chunk exception so subsequent
                        // ticks can never lose swarm tile stamping silently.
                        for (int w = 0; w < effWorkers; w++)
                        {
                            if (_parWorkerSwarmSeen[w] != null)
                                Array.Clear(_parWorkerSwarmSeen[w], 0, _parWorkerSwarmSeen[w].Length);
                            _parWorkerSwarmTouchedCounts[w] = 0;
                        }
                        throw;
                    }
                    long tPhaseAEnd = perfActive ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;

                    // Merge per-worker touched swarm presence tiles & per-chunk diagnostic counters/queues in canonical order.
                    long phaseADoneThisTick = 0;
                    int totalZone0 = 0;
                    bool anyZone0KinUpdated = false;
                    if (zone0FourColorEnabled)
                        Zone0FourColorParallelExecutor.BeginTickBatch();

                    for (int w = 0; w < effWorkers; w++)
                    {
                        int touchedCnt = _parWorkerSwarmTouchedCounts[w];
                        if (touchedCnt > 0)
                        {
                            int[] touched = _parWorkerSwarmTouched[w];
                            byte[] seen = _parWorkerSwarmSeen[w];
                            for (int k = 0; k < touchedCnt; k++)
                            {
                                int tIdx = touched[k];
                                seen[tIdx] = 0;
                                StampNextTickSwarmPresenceTile(tIdx % dim, tIdx / dim, dim);
                            }
                            _parWorkerSwarmTouchedCounts[w] = 0;
                        }
                    }

                    for (int c = 0; c < chunkCount; c++)
                    {
                        _curTickZombieTotal += _parChunkZombieTotals[c];
                        if (perfActive)
                        {
                            SwarmAlgorithmicOptManager.DiagFlatMarchHits += _parChunkFlatHits[c];
                            DiagWindowBehLodSkipped += _parChunkBehLodSkipped[c];
                            DiagWindowParallelLogicHits += _parChunkParallelLogicHits[c];
                            phaseADoneThisTick += _parChunkParallelLogicHits[c];
                        }
                        if (zone0FourColorEnabled)
                        {
                            int zCnt = _parZone0Counts[c];
                            if (zCnt > 0)
                            {
                                int[] zq = _parZone0Queues[c];
                                for (int k = 0; k < zCnt; k++)
                                {
                                    int slotIdx = zq[k];
                                    ref readonly LodPreSlot zs = ref _preSlots[slotIdx];
                                    if (zs.NeedKinUpdate != 0)
                                    {
                                        SwarmAlgorithmicOptManager.UpdateZombieKinematicEligibility(
                                            activeList[slotIdx], zs.RawIdx, zs.TileIdx, zs.TileFlags,
                                            (zs.StateMask & (StateBit_UrgentActive | StateBit_Disabled)) != 0,
                                            (zs.StateMask & StateBit_MovableMarchFar) != 0,
                                            isSpecialRanged: (zs.NeedKinUpdate & 2) != 0);
                                        anyZone0KinUpdated = true;
                                    }
                                    Zone0FourColorParallelExecutor.EnqueueSlot(slotIdx, zs.CellX, zs.CellY);
                                }
                                totalZone0 += zCnt;
                                _parZone0Counts[c] = 0;
                            }
                        }
                    }

                    if (anyZone0KinUpdated && detPhys)
                        DeterministicPhysics.DeterministicPhysicsWorld.PrepareForParallelQueries();

                    int parkedLen = ActiveUpdateEntityManager.ParkedTilePlusOne.Length;
                    int bucketLen = _dormantBuckets.Length;

                    // Phase A2 (Tier-2A): 4-Color 24x24 Super-Tile parallel execution for alive standard melee
                    // Zone-0 / NoiseField / approaching / attacking zombies, with OrderKey deferred global commit.
                    if (zone0FourColorEnabled && totalZone0 > 0)
                    {
                        _curTickZombieTotal += totalZone0;
                        if (perfActive)
                        {
                            DiagWindowParallelLogicHits += totalZone0;
                            phaseADoneThisTick += totalZone0;
                        }
                        var parkedArr = ActiveUpdateEntityManager.ParkedTilePlusOne;
                        var streakArr = ActiveUpdateEntityManager.DormantStreakBySlot;
                        Zone0FourColorParallelExecutor.ExecuteFourColorWaves(
                            effWorkers,
                            totalZone0,
                            perfActive,
                            simTick,
                            slotIdx => ExecuteZone0ParallelPreSlot(
                                activeList, slotIdx, simTick, showFullMap, hideEnemies,
                                perfActive, parkedLen, parkedArr, streakArr),
                            lodTileIdx => StampNextTickSwarmPresenceTile(lodTileIdx % dim, lodTileIdx / dim, dim),
                            slotIdx =>
                            {
                                DXEntity fbEnt = activeList[slotIdx];
                                if (fbEnt == null || (fbEnt.Flags & (DXEntity.DXEntityFlags.Disposed | DXEntity.DXEntityFlags.FreeingToPool)) != 0)
                                    return;
                                if ((uint)slotIdx < (uint)parkedLen && parkedArr[slotIdx] != 0)
                                {
                                    parkedArr[slotIdx] = 0;
                                    streakArr[slotIdx] = 0;
                                }
                                // totalZone0 already accounted for this slot in _curTickZombieTotal.
                                _curTickZombieTotal--;
                                UpdateEntitySlotInDeterministicLoop(fbEnt, slotIdx);
                            });
                    }
                    else if (perfActive)
                    {
                        Zone0FourColorParallelExecutor.DiagZone0Count = 0;
                        Zone0FourColorParallelExecutor.DiagZone0DeferredCmds = 0;
                        Zone0FourColorParallelExecutor.DiagZone0DeferredPaths = 0;
                    }

                    _curTickPhaseBHumanTicks = 0L;
                    _curTickPhaseBZone0Ticks = 0L;
                    _curTickPhaseBHumanCnt = 0;
                    _curTickPhaseBZone0Cnt = 0;
                    _preSlotLoopActiveSimTick = simTick;
                    try
                    {
                        for (int c = 0; c < chunkCount; c++)
                        {
                            int[] seqQ = _parSeqQueues[c];
                            int seqCnt = _parSeqCounts[c];
                            for (int k = 0; k < seqCnt; k++)
                            {
                                ExecuteSequentialPreSlot(
                                    activeList, seqQ[k], simTick, showFullMap, hideEnemies,
                                    perfActive, parkedLen, bucketLen);
                            }
                        }

                        for (int j = initialCount; j < activeList.Count; j++)
                        {
                            DXEntity ent = activeList[j];
                            if (ent != null && (ent.Flags & (DXEntity.DXEntityFlags.Disposed | DXEntity.DXEntityFlags.FreeingToPool)) == 0)
                                UpdateEntitySlotInDeterministicLoop(ent, j);
                        }
                    }
                    finally
                    {
                        _preSlotLoopActiveSimTick = -1;
                    }
                    if (perfActive)
                    {
                        double toMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                        double pA = (tPhaseAEnd - tPhaseAStart) * toMs;
                        double pBH = _curTickPhaseBHumanTicks * toMs;
                        double pBZ = _curTickPhaseBZone0Ticks * toMs;
                        DiagLogicPhaseAMs = DiagLogicPhaseAMs <= 0.0 ? pA : DiagLogicPhaseAMs * 0.85 + pA * 0.15;
                        DiagLogicPhaseBHumanMs = DiagLogicPhaseBHumanMs <= 0.0 ? pBH : DiagLogicPhaseBHumanMs * 0.85 + pBH * 0.15;
                        DiagLogicPhaseBZone0Ms = DiagLogicPhaseBZone0Ms <= 0.0 ? pBZ : DiagLogicPhaseBZone0Ms * 0.85 + pBZ * 0.15;
                        DiagLogicPhaseBHumanCount = _curTickPhaseBHumanCnt;
                        DiagLogicPhaseBZone0Count = _curTickPhaseBZone0Cnt;
                        DiagLogicPhaseADoneCount = (int)phaseADoneThisTick;
                    }
                    return;
                }

                long tStdAStart = perfActive ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
                int stdChunks = Math.Min(MaxParallelLogicChunks, Math.Max(wCount * 4, initialCount / 512));
                if (stdChunks > initialCount) stdChunks = initialCount;
                SimWorkerPool.Shared.RunChunks(stdChunks, wCount, c =>
                {
                    int cStart = (int)(((long)initialCount * c) / stdChunks);
                    int cEnd = (int)(((long)initialCount * (c + 1)) / stdChunks);
                    PreClassifySlots(
                        activeList, cStart, cEnd, simTick, allowParking, dormEnabled, behLodEnabled,
                        showFullMap, hideEnemies, bypassEndgame, directPhys, detPhys, tileFlags, tileLen, dim);
                });
                long tStdAEnd = perfActive ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;

                int stdParkedLen = ActiveUpdateEntityManager.ParkedTilePlusOne.Length;
                int stdBucketLen = _dormantBuckets.Length;
                _curTickPhaseBHumanTicks = 0L;
                _curTickPhaseBZone0Ticks = 0L;
                _curTickPhaseBHumanCnt = 0;
                _curTickPhaseBZone0Cnt = 0;

                _preSlotLoopActiveSimTick = simTick;
                try
                {
                    for (int j = 0; j < initialCount; j++)
                    {
                        ExecuteSequentialPreSlot(
                            activeList, j, simTick, showFullMap, hideEnemies,
                            perfActive, stdParkedLen, stdBucketLen);
                    }

                    for (int j = initialCount; j < activeList.Count; j++)
                    {
                        DXEntity ent = activeList[j];
                        if (ent != null && (ent.Flags & (DXEntity.DXEntityFlags.Disposed | DXEntity.DXEntityFlags.FreeingToPool)) == 0)
                            UpdateEntitySlotInDeterministicLoop(ent, j);
                    }
                }
                finally
                {
                    _preSlotLoopActiveSimTick = -1;
                }
                if (perfActive)
                {
                    double toMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    double pA = (tStdAEnd - tStdAStart) * toMs;
                    double pBH = _curTickPhaseBHumanTicks * toMs;
                    double pBZ = _curTickPhaseBZone0Ticks * toMs;
                    DiagLogicPhaseAMs = DiagLogicPhaseAMs <= 0.0 ? pA : DiagLogicPhaseAMs * 0.85 + pA * 0.15;
                    DiagLogicPhaseBHumanMs = DiagLogicPhaseBHumanMs <= 0.0 ? pBH : DiagLogicPhaseBHumanMs * 0.85 + pBH * 0.15;
                    DiagLogicPhaseBZone0Ms = DiagLogicPhaseBZone0Ms <= 0.0 ? pBZ : DiagLogicPhaseBZone0Ms * 0.85 + pBZ * 0.15;
                    DiagLogicPhaseBHumanCount = _curTickPhaseBHumanCnt;
                    DiagLogicPhaseBZone0Count = _curTickPhaseBZone0Cnt;
                    DiagLogicPhaseADoneCount = 0;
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
                                StampDormancyRawIdx(activeList[j], rIdx, simTick + 1);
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ExecuteSequentialPreSlot(
            List<DXEntity> activeList,
            int j,
            int simTick,
            bool showFullMap,
            bool hideEnemies,
            bool perfActive,
            int parkedLen,
            int bucketLen)
        {
            ref readonly LodPreSlot s = ref _preSlots[j];
            byte act = s.Action;
            if (act == PreAct_Skip || act == PreAct_ParallelDone)
                return;

            DXEntity ent = activeList[j];
            if (ent == null || (ent.Flags & (DXEntity.DXEntityFlags.Disposed | DXEntity.DXEntityFlags.FreeingToPool)) != 0)
                return;

            if (act == PreAct_ParkedDormant)
            {
                _curTickZombieTotal++;
                _curTickDormantCount++;
                StampDormancyRawIdx(ent, s.RawIdx, simTick + 1);
                return;
            }

            if (act == PreAct_KinFastSkip)
            {
                _curTickZombieTotal++;
                StampNextTickSwarmPresence(s.CellX, s.CellY);
                if (perfActive)
                {
                    SwarmAlgorithmicOptManager.DiagFlatMarchHits++;
                    if (((simTick + ent.HashCode) & 1) == 0)
                        DiagWindowBehLodSkipped++;
                }
                return;
            }

            if (act == PreAct_InvokeRaw)
            {
                if (perfActive)
                {
                    long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    InvokeEntityUpdate(ent);
                    _curTickPhaseBHumanTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                    _curTickPhaseBHumanCnt++;
                }
                else
                {
                    InvokeEntityUpdate(ent);
                }
                return;
            }

            if (act == PreAct_Fallback)
            {
                if ((uint)j < (uint)parkedLen && ActiveUpdateEntityManager.ParkedTilePlusOne[j] != 0)
                {
                    ActiveUpdateEntityManager.ParkedTilePlusOne[j] = 0;
                    ActiveUpdateEntityManager.DormantStreakBySlot[j] = 0;
                }
                if (perfActive)
                {
                    long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    UpdateEntitySlotInDeterministicLoop(ent, j);
                    _curTickPhaseBZone0Ticks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                    _curTickPhaseBZone0Cnt++;
                }
                else
                {
                    UpdateEntitySlotInDeterministicLoop(ent, j);
                }
                return;
            }

            _curTickZombieTotal++;
            if ((s.StateMask & StateBit_AttackCC) != 0)
                StampNextTickSwarmPresence(s.CellX, s.CellY);

            if (act == PreAct_Dormant)
            {
                SwarmAlgorithmicOptManager.UnparkKinematicBody(ent);
                _curTickDormantCount++;
                StampDormancyRawIdx(ent, s.RawIdx, simTick + 1);

                if ((uint)j < (uint)parkedLen && (uint)s.TileIdx < (uint)bucketLen)
                {
                    byte streak = ActiveUpdateEntityManager.DormantStreakBySlot[j];
                    if (streak < 8) streak++;
                    ActiveUpdateEntityManager.DormantStreakBySlot[j] = streak;
                    if (streak >= 2 && s.RawIdx >= 0)
                    {
                        ParkIntoDormantBucket(ent, j, s.RawIdx, s.TileIdx);
                        return;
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
                return;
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
                    (s.StateMask & StateBit_MovableMarchFar) != 0,
                    isSpecialRanged: (s.NeedKinUpdate & 2) != 0);
            }

            if (act == PreAct_Flat)
            {
                long tFlat = perfActive ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
                if (SwarmAlgorithmicOptManager.RunFlatZombieStepDirect(ent))
                {
                    if (s.SkipLodStep != 0 && ((simTick + ent.HashCode) & 1) == 0)
                    {
                        if (!showFullMap && hideEnemies && _curTickMapLayers != null)
                        {
                            float fadeStep = SwarmAlgorithmicOptManager.IsKinematicBodyParked(ent) ? 0.18f : 0.09f;
                            ApplyInlineFogVisibilityFade(ent, s.CellX, s.CellY, fadeStep);
                        }
                        if (perfActive)
                            DiagWindowBehLodSkipped++;
                    }
                    if (perfActive)
                    {
                        _curTickPhaseBZone0Ticks += System.Diagnostics.Stopwatch.GetTimestamp() - tFlat;
                        _curTickPhaseBZone0Cnt++;
                    }
                    return;
                }
                act = s.SkipLodStep != 0 ? PreAct_InvokeSkipStep : PreAct_InvokeFull;
            }

            long tZ0 = perfActive ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            if (act == PreAct_InvokeSkipStep)
            {
                _activeSequentialZombie = ent;
                _activeSequentialSkipStep = true;
                InvokeEntityUpdate(ent);
                _activeSequentialSkipStep = false;
                _activeSequentialZombie = null;
            }
            else
            {
                InvokeEntityUpdate(ent);
            }
            if (perfActive)
            {
                _curTickPhaseBZone0Ticks += System.Diagnostics.Stopwatch.GetTimestamp() - tZ0;
                _curTickPhaseBZone0Cnt++;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ExecuteZone0ParallelPreSlot(
            List<DXEntity> activeList,
            int j,
            int simTick,
            bool showFullMap,
            bool hideEnemies,
            bool perfActive,
            int parkedLen,
            ushort[] parkedArr,
            byte[] streakArr)
        {
            ref readonly LodPreSlot s = ref _preSlots[j];
            DXEntity ent = activeList[j];
            if (ent == null || (ent.Flags & (DXEntity.DXEntityFlags.Disposed | DXEntity.DXEntityFlags.FreeingToPool)) != 0)
                return;

            if ((uint)j < (uint)parkedLen)
            {
                parkedArr[j] = 0;
                streakArr[j] = 0;
            }

            if ((s.StateMask & StateBit_AttackCC) != 0 && s.TileIdx >= 0)
                Zone0FourColorParallelExecutor.RecordSwarmPresenceTile(s.TileIdx);

            byte act = s.Action;
            if (act == PreAct_Fallback)
            {
                // Marked dirty by an earlier Color Commit (e.g. splash damage/death): defer full update
                // to the color's canonical serial commit barrier instead of mutating shared death/grid
                // state concurrently on a parallel worker thread.
                Zone0FourColorParallelExecutor.RecordDeferredFallbackSlot(j);
                return;
            }
            if (act == PreAct_Flat)
            {
                if (SwarmAlgorithmicOptManager.RunFlatZombieStepDirectNoStats(ent))
                {
                    if (s.SkipLodStep != 0 && ((simTick + ent.HashCode) & 1) == 0)
                    {
                        if (!showFullMap && hideEnemies && _curTickMapLayers != null)
                        {
                            float fadeStep = SwarmAlgorithmicOptManager.IsKinematicBodyParked(ent) ? 0.18f : 0.09f;
                            ApplyInlineFogVisibilityFade(ent, s.CellX, s.CellY, fadeStep);
                        }
                        if (perfActive)
                            System.Threading.Interlocked.Increment(ref DiagWindowBehLodSkipped);
                    }
                    if (perfActive)
                        System.Threading.Interlocked.Increment(ref SwarmAlgorithmicOptManager.DiagFlatMarchHits);
                    return;
                }
                act = s.SkipLodStep != 0 ? PreAct_InvokeSkipStep : PreAct_InvokeFull;
            }

            if (act == PreAct_InvokeSkipStep)
            {
                _activeSequentialZombie = ent;
                _activeSequentialSkipStep = true;
                try
                {
                    InvokeEntityUpdate(ent);
                }
                finally
                {
                    _activeSequentialSkipStep = false;
                    _activeSequentialZombie = null;
                }
            }
            else
            {
                InvokeEntityUpdate(ent);
            }
        }

        private static bool ReadInfectedDisabledUntilWatched()
        {
            try
            {
                if (_propExtInfectedDisabled == null)
                {
                    Type tExt = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXLevelExtension);
                    if (tExt != null)
                    {
                        _propExtInfectedDisabled = AccessTools.Property(tExt, "InfectedDisabledUntilWatched");
                        _methodExtGetCurrent = AccessTools.Method(tExt, ObfuscatedSymbols.Method_GetCurrentSingleton, Type.EmptyTypes);
                    }
                }
                object ext = DXLevel.Current?.Extension ?? _methodExtGetCurrent?.Invoke(null, null);
                if (ext != null && _propExtInfectedDisabled != null)
                    return (bool)_propExtInfectedDisabled.GetValue(ext);
            }
            catch { }
            return false;
        }

        private static bool IsZone0AttackRangeSafe(DXEntity ent)
        {
            if (ent == null) return false;
            Type t = ent.GetType();
            RuntimeTypeHandle h = t.TypeHandle;
            lock (_zone0RangeCacheLock)
            {
                if (_zone0RangeSafeCache.TryGetValue(h, out bool cached))
                    return cached;
            }

            bool safe = true;
            try
            {
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                if (_mZone0GetAtkCmd == null)
                {
                    Type tZx = GameBridge.TypeZXEntity ?? GameBridge.GameAssembly?.GetType("ZX.Entities.ZXEntity");
                    _mZone0GetAtkCmd = tZx?.GetProperty("CurrentAttackCommand", F)?.GetGetMethod(true);
                    Type tCmd = GameBridge.TypeZXCommand ?? GameBridge.GameAssembly?.GetType("ZX.Commands.ZXCommand");
                    _mZone0GetCmdDefParams = tCmd != null ? AccessTools.Method(tCmd, ObfuscatedSymbols.Method_ZXEntity_GetDefaultParams, Type.EmptyTypes) : null;
                    _mZone0GetActionRange = _mZone0GetCmdDefParams?.ReturnType?.GetProperty("ActionRange", F)?.GetGetMethod(true);
                }
                if (_mZone0GetAtkCmd != null && _mZone0GetCmdDefParams != null && _mZone0GetActionRange != null)
                {
                    object cmd = _mZone0GetAtkCmd.Invoke(ent, null);
                    if (cmd != null)
                    {
                        object cp = _mZone0GetCmdDefParams.Invoke(cmd, null);
                        if (cp != null)
                        {
                            float ar = Convert.ToSingle(_mZone0GetActionRange.Invoke(cp, null));
                            // 24x24 4-Color separation guarantees >= 25 cells between distinct same-color tiles;
                            // require ActionRange <= 9f so two same-color ranged zombies can never hit the same 5x5 building (9+9+5=23 < 24).
                            if (ar > 9f)
                                safe = false;
                        }
                    }
                }
            }
            catch
            {
                safe = true;
            }

            lock (_zone0RangeCacheLock)
            {
                _zone0RangeSafeCache[h] = safe;
            }
            return safe;
        }

        private static void PreClassifyAndExecuteSafeParallelSlots(
            int chunkIdx,
            int workerIdx,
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
            bool detPhys,
            bool coarseReady,
            bool hasFallenBases,
            bool zone0FourColorEnabled,
            bool perfActive,
            ZXTerrainResourceType[,] terrainCells,
            int liveZombieCount,
            bool infectedDisabledUntilWatched,
            byte[] tileFlags,
            int tileLen,
            int dim)
        {
            var pre = _preSlots;
            var parkedArr = ActiveUpdateEntityManager.ParkedTilePlusOne;
            var streakArr = ActiveUpdateEntityManager.DormantStreakBySlot;
            int parkedLen = parkedArr.Length;
            var hashArr = ActiveUpdateEntityManager.SlotHashCode;
            var rawIdxArr = ActiveUpdateEntityManager.SlotRawIndex;
            var typeCache = ActiveUpdateEntityManager.SlotPackedType;
            int typeCacheLen = typeCache.Length;

            int[] seqQ = _parSeqQueues[chunkIdx];
            int seqCap = seqQ.Length;
            int seqCnt = 0;

            int[] z0Q = _parZone0Queues[chunkIdx];
            int z0Cap = z0Q != null ? z0Q.Length : 0;
            int z0Cnt = 0;

            byte[] localSwarmSeen = _parWorkerSwarmSeen[workerIdx];
            int[] localSwarmTouched = _parWorkerSwarmTouched[workerIdx];
            int swarmTouchedCnt = _parWorkerSwarmTouchedCounts[workerIdx];

            int localZombieTotal = 0;
            long localFlatHits = 0;
            long localBehSkipHits = 0;
            long localParLogicHits = 0;

            try
            {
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
                                if (seqCnt == seqCap) { Array.Resize(ref seqQ, seqCap * 2); _parSeqQueues[chunkIdx] = seqQ; seqCap = seqQ.Length; }
                                seqQ[seqCnt++] = j;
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

                byte packedType = (uint)j < (uint)typeCacheLen ? typeCache[j] : (byte)0;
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
                    if ((uint)j < (uint)typeCacheLen)
                        typeCache[j] = (byte)(((kind + 1) & 0x07) | (isStdZombieUpdate ? 0x08 : 0));
                }

                if (kind == ZombieKind_NotZombie)
                {
                    pre[j].Action = PreAct_InvokeRaw;
                    if (seqCnt == seqCap) { Array.Resize(ref seqQ, seqCap * 2); _parSeqQueues[chunkIdx] = seqQ; seqCap = seqQ.Length; }
                    seqQ[seqCnt++] = j;
                    continue;
                }
                if (kind == ZombieKind_CosmeticLocal || kind == ZombieKind_BossExempt || bypassEndgame)
                {
                    pre[j].Action = PreAct_Fallback;
                    if (seqCnt == seqCap) { Array.Resize(ref seqQ, seqCap * 2); _parSeqQueues[chunkIdx] = seqQ; seqCap = seqQ.Length; }
                    seqQ[seqCnt++] = j;
                    continue;
                }

                Point rawCell = _fastGetRawCell(ent);
                int tx = rawCell.X >> TileShift;
                int ty = rawCell.Y >> TileShift;
                bool inBounds = (uint)tx < (uint)dim && (uint)ty < (uint)dim;
                int tileIdx = inBounds ? (ty * dim + tx) : -1;
                byte flags = tileIdx >= 0 ? tileFlags[tileIdx] : TileFlag_Zone0Inner;

                if (behLodEnabled
                    && isStdZombieUpdate
                    && SwarmAlgorithmicOptManager.OptFlatMarchActive
                    && tileIdx >= 0
                    && (flags & (TileFlag_Zone0Inner | TileFlag_Zone0Special)) == 0)
                {
                    int kHash = ent.HashCode;
                    uint kPhase = unchecked((uint)(simTick + kHash));
                    if ((kPhase & 3u) != 0u && (kPhase % 15u) != 0u)
                    {
                        int kRawIdx = _fastGetRawIndex(ent);
                        if (SwarmAlgorithmicOptManager.IsFastEligibleForKinLogicSkip(ent, kRawIdx, tileIdx))
                        {
                            pre[j].Action = PreAct_ParallelDone;
                            localZombieTotal++;
                            if (localSwarmSeen[tileIdx] == 0)
                            {
                                localSwarmSeen[tileIdx] = 1;
                                localSwarmTouched[swarmTouchedCnt++] = tileIdx;
                            }
                            if (perfActive)
                            {
                                localFlatHits++;
                                if ((kPhase & 1u) == 0u)
                                    localBehSkipHits++;
                                localParLogicHits++;
                            }
                            continue;
                        }
                    }
                }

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
                    if (seqCnt == seqCap) { Array.Resize(ref seqQ, seqCap * 2); _parSeqQueues[chunkIdx] = seqQ; seqCap = seqQ.Length; }
                    seqQ[seqCnt++] = j;
                    continue;
                }

                if (wantDormantCheck && (stateMask & (StateBit_UrgentActive | StateBit_AttackCC | StateBit_HasGoalOrTarget)) == 0)
                {
                    var body = ent.Body;
                    bool bodyAtRest = true;
                    if (body != null && body.Handle != IntPtr.Zero && directPhys)
                    {
                        PointF vel;
                        if (detPhys)
                            DeterministicPhysics.DeterministicPhysicsWorld.TryReadVelFast(body.Handle, out vel);
                        else
                            vel = LockstepClock.NativePhysicsDirectAccessor.ReadVel(body.Handle);
                        if (vel.X * vel.X + vel.Y * vel.Y >= 0.0025f)
                            bodyAtRest = false;
                    }
                    if (bodyAtRest)
                    {
                        pre[j].Action = PreAct_Dormant;
                        if (seqCnt == seqCap) { Array.Resize(ref seqQ, seqCap * 2); _parSeqQueues[chunkIdx] = seqQ; seqCap = seqQ.Length; }
                        seqQ[seqCnt++] = j;
                        continue;
                    }
                }

                uint phase = unchecked((uint)(simTick + ent.HashCode));
                bool skipLodStep = false;
                if (behLodEnabled
                    && (stateMask & StateBit_UrgentActive) == 0
                    && (stateMask & StateBit_MovableMarchFar) != 0)
                {
                    byte zone0Bit = kind == ZombieKind_SpecialRanged ? TileFlag_Zone0Special : TileFlag_Zone0Inner;
                    if ((flags & zone0Bit) == 0)
                    {
                        skipLodStep = (flags & TileFlag_Zone1Crowd) != 0
                            ? (phase % 6u) != 0u
                            : (phase & 7u) != 0u;
                    }
                }

                bool isSpecRanged = kind == ZombieKind_SpecialRanged;
                pre[j].SkipLodStep = skipLodStep ? (byte)1 : (byte)0;
                bool needKin = SwarmAlgorithmicOptManager.NeedsKinematicEligibilityUpdate(
                    ent, rawIndex, tileIdx, flags,
                    (stateMask & (StateBit_UrgentActive | StateBit_Disabled)) != 0,
                    (stateMask & StateBit_MovableMarchFar) != 0,
                    isSpecialRanged: isSpecRanged);
                pre[j].NeedKinUpdate = needKin ? (byte)(isSpecRanged ? 3 : 1) : (byte)0;

                bool canFlat = (stateMask & (StateBit_UrgentActive | StateBit_Disabled)) == 0
                    && SwarmAlgorithmicOptManager.CanRunFlatZombieUpdate(ent, simTick, skipLodStep, showFullMap, hideEnemies, isStdZombieUpdate);

                // Strictly non-Zone0 safe zombies (>=20 cells from all player units/structures/towers & zero coarse targets)
                // cannot be damaged, killed, or interacted with by Phase B combat; execute their self-contained update here!
                bool safeNonZone0 = isStdZombieUpdate
                    && !needKin
                    && tileIdx >= 0
                    && (flags & (TileFlag_Zone0Inner | TileFlag_Zone0Special)) == 0
                    && (stateMask & (StateBit_UrgentActive | StateBit_Disabled)) == 0
                    && coarseReady
                    && ZombieWatcherCoarseGrid.IsAreaEmptyAroundZombie(cellX, cellY, 15.0f);

                if (safeNonZone0 && canFlat)
                {
                    if (SwarmAlgorithmicOptManager.RunFlatZombieStepDirectNoStats(ent))
                    {
                        if ((uint)j < (uint)parkedLen)
                        {
                            parkedArr[j] = 0;
                            streakArr[j] = 0;
                        }
                        if (skipLodStep && (phase & 1u) == 0u)
                        {
                            if (!showFullMap && hideEnemies && _curTickMapLayers != null)
                            {
                                float fadeStep = SwarmAlgorithmicOptManager.IsKinematicBodyParked(ent) ? 0.18f : 0.09f;
                                ApplyInlineFogVisibilityFade(ent, cellX, cellY, fadeStep);
                            }
                            if (perfActive)
                                localBehSkipHits++;
                        }
                        localZombieTotal++;
                        if ((stateMask & StateBit_AttackCC) != 0 && localSwarmSeen[tileIdx] == 0)
                        {
                            localSwarmSeen[tileIdx] = 1;
                            localSwarmTouched[swarmTouchedCnt++] = tileIdx;
                        }
                        if (perfActive)
                        {
                            localFlatHits++;
                            localParLogicHits++;
                        }
                        pre[j].Action = PreAct_ParallelDone;
                        continue;
                    }
                    canFlat = false;
                }

                // S4 core: execute safe non-Zone0 full/skip-step standard marching zombie updates in parallel.
                // Guard rails exclude noise fields, fallen-base multi-faction redirects, sound ticks (%30),
                // call-nearby ticks (%119), path-recheck ticks (%180), terrain drowning/suffocation ticks (%15 on Sea/Mountain/Wood/OOB),
                // and any CMovable lacking StateBit_SafeParallelMov.
                bool phaseATerrainSafe = true;
                if ((phase % 15u) == 0u)
                {
                    if (terrainCells == null
                        || !DXWorldGrid.ExistCell(cellX, cellY)
                        || (uint)cellX >= (uint)terrainCells.GetLength(0)
                        || (uint)cellY >= (uint)terrainCells.GetLength(1))
                    {
                        phaseATerrainSafe = false;
                    }
                    else
                    {
                        ZXTerrainResourceType terr = terrainCells[cellX, cellY];
                        if (terr == ZXTerrainResourceType.Sea || terr == ZXTerrainResourceType.Mountain || terr == ZXTerrainResourceType.Wood)
                            phaseATerrainSafe = false;
                    }
                }

                if (safeNonZone0
                    && phaseATerrainSafe
                    && !canFlat
                    && !hasFallenBases
                    && kind == ZombieKind_StandardMelee
                    && (phase % 30u) != 0u
                    && (stateMask & StateBit_SafeParallelMov) != 0
                    && (flags & TileFlag_InNoiseField) == 0
                    && (phase % 119u) != 0u
                    && (phase % 180u) != 0u)
                {
                    bool canRunSkipInPar = skipLodStep;
                    bool canRunFullInPar = !skipLodStep
                        && (stateMask & StateBit_AttackCC) != 0
                        && (stateMask & StateBit_MovableMarchFar) != 0;

                    if (canRunSkipInPar || canRunFullInPar)
                    {
                        if ((uint)j < (uint)parkedLen)
                        {
                            parkedArr[j] = 0;
                            streakArr[j] = 0;
                        }
                        if (canRunSkipInPar)
                        {
                            _activeSequentialZombie = ent;
                            _activeSequentialSkipStep = true;
                            InvokeEntityUpdate(ent);
                            _activeSequentialSkipStep = false;
                            _activeSequentialZombie = null;
                        }
                        else
                        {
                            InvokeEntityUpdate(ent);
                        }

                        localZombieTotal++;
                        if ((stateMask & StateBit_AttackCC) != 0 && localSwarmSeen[tileIdx] == 0)
                        {
                            localSwarmSeen[tileIdx] = 1;
                            localSwarmTouched[swarmTouchedCnt++] = tileIdx;
                        }
                        if (perfActive)
                            localParLogicHits++;
                        pre[j].Action = PreAct_ParallelDone;
                        continue;
                    }
                }

                pre[j].Action = canFlat
                    ? PreAct_Flat
                    : (skipLodStep ? PreAct_InvokeSkipStep : PreAct_InvokeFull);

                // Tier-2A: Route alive, enabled, non-urgent standard melee & special ranged (Harpy/Venom) zombies
                // into 4-Color 24x24 Super-Tile waves with OrderKey deferred global commit.
                // Safety guards:
                // - Harpy jumping mutates Body.CollisionMask: safe under DetPhys (locked delta) but serial under native Chipmunk.
                // - %15 ticks on Sea/Mountain/Wood/OOB cells can trigger CLife suffocation/drowning death -> serial Phase B.
                // - %3600 ticks when liveZombieCount < 128 can trigger stuck-zombie suicide -> serial Phase B.
                // - %30 ticks on custom maps with InfectedDisabledUntilWatched can toggle Enabled=false -> serial Phase B.
                // - ModLoader zombie subclasses with buffed ActionRange > 11f -> serial Phase B.
                if (zone0FourColorEnabled
                    && !hasFallenBases
                    && (kind == ZombieKind_StandardMelee || kind == ZombieKind_SpecialRanged)
                    && isStdZombieUpdate
                    && tileIdx >= 0
                    && (stateMask & (StateBit_UrgentActive | StateBit_Disabled)) == 0)
                {
                    bool zone0Safe = true;
                    if (kind == ZombieKind_SpecialRanged && !detPhys && SwarmAlgorithmicOptManager.IsJumpCapableZombieType(ent.GetType()))
                        zone0Safe = false;
                    else if ((phase % 3600u) == 0u && liveZombieCount < 128)
                        zone0Safe = false;
                    else if ((phase % 30u) == 0u && infectedDisabledUntilWatched)
                        zone0Safe = false;
                    else if ((phase % 15u) == 0u)
                    {
                        if (terrainCells == null
                            || !DXWorldGrid.ExistCell(cellX, cellY)
                            || (uint)cellX >= (uint)terrainCells.GetLength(0)
                            || (uint)cellY >= (uint)terrainCells.GetLength(1))
                        {
                            zone0Safe = false;
                        }
                        else
                        {
                            ZXTerrainResourceType terr = terrainCells[cellX, cellY];
                            if (terr == ZXTerrainResourceType.Sea || terr == ZXTerrainResourceType.Mountain || terr == ZXTerrainResourceType.Wood)
                                zone0Safe = false;
                        }
                    }

                    if (zone0Safe && kind == ZombieKind_SpecialRanged && !IsZone0AttackRangeSafe(ent))
                        zone0Safe = false;

                    if (zone0Safe)
                    {
                        if (z0Cnt == z0Cap) { Array.Resize(ref z0Q, Math.Max(256, z0Cap * 2)); _parZone0Queues[chunkIdx] = z0Q; z0Cap = z0Q.Length; }
                        z0Q[z0Cnt++] = j;
                        continue;
                    }
                }

                if (seqCnt == seqCap) { Array.Resize(ref seqQ, seqCap * 2); _parSeqQueues[chunkIdx] = seqQ; seqCap = seqQ.Length; }
                seqQ[seqCnt++] = j;
            }
            }
            finally
            {
                _parSeqCounts[chunkIdx] = seqCnt;
                _parZone0Counts[chunkIdx] = z0Cnt;
                _parWorkerSwarmTouchedCounts[workerIdx] = swarmTouchedCnt;
                _parChunkZombieTotals[chunkIdx] = localZombieTotal;
                _parChunkFlatHits[chunkIdx] = localFlatHits;
                _parChunkBehLodSkipped[chunkIdx] = localBehSkipHits;
                _parChunkParallelLogicHits[chunkIdx] = localParLogicHits;
            }
        }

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
            bool detPhys,
            byte[] tileFlags,
            int tileLen,
            int dim)
        {
            var pre = _preSlots;
            var parkedArr = ActiveUpdateEntityManager.ParkedTilePlusOne;
            int parkedLen = parkedArr.Length;
            var hashArr = ActiveUpdateEntityManager.SlotHashCode;
            var rawIdxArr = ActiveUpdateEntityManager.SlotRawIndex;
            var typeCache = ActiveUpdateEntityManager.SlotPackedType;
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

                byte packedType = (uint)j < (uint)typeCacheLen ? typeCache[j] : (byte)0;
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
                    if ((uint)j < (uint)typeCacheLen)
                        typeCache[j] = (byte)(((kind + 1) & 0x07) | (isStdZombieUpdate ? 0x08 : 0));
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

                // M6-parked logic fast-skip: standard zombies already parked in M6 (>20 cells from all players)
                // advance at 6Hz in physics and run flat step/fog at 7.5Hz (& 3 == 0) + full update every 15 ticks (% 15 == 0).
                // On the other 3/4 ticks, skip _fastInspectZombie & RunFlatZombieStepDirect completely (100% deterministic;
                // damage immediately clears fast-desired via KinematicZombieDamageUnparkPatch).
                if (behLodEnabled
                    && isStdZombieUpdate
                    && SwarmAlgorithmicOptManager.OptFlatMarchActive
                    && tileIdx >= 0
                    && (flags & (TileFlag_Zone0Inner | TileFlag_Zone0Special)) == 0)
                {
                    int kHash = ent.HashCode;
                    uint kPhase = unchecked((uint)(simTick + kHash));
                    if ((kPhase & 3u) != 0u && (kPhase % 15u) != 0u)
                    {
                        int kRawIdx = _fastGetRawIndex(ent);
                        if (SwarmAlgorithmicOptManager.IsFastEligibleForKinLogicSkip(ent, kRawIdx, tileIdx))
                        {
                            pre[j].Action = PreAct_KinFastSkip;
                            pre[j].CellX = rawCell.X;
                            pre[j].CellY = rawCell.Y;
                            continue;
                        }
                    }
                }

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
                        PointF vel;
                        if (detPhys)
                            DeterministicPhysics.DeterministicPhysicsWorld.TryReadVelFast(body.Handle, out vel);
                        else
                            vel = LockstepClock.NativePhysicsDirectAccessor.ReadVel(body.Handle);
                        if (vel.X * vel.X + vel.Y * vel.Y >= 0.0025f)
                            bodyAtRest = false;
                    }
                    if (bodyAtRest)
                    {
                        pre[j].Action = PreAct_Dormant;
                        continue;
                    }
                }

                bool skipLodStep = false;
                if (behLodEnabled
                    && (stateMask & StateBit_UrgentActive) == 0
                    && (stateMask & StateBit_MovableMarchFar) != 0)
                {
                    byte zone0Bit = kind == ZombieKind_SpecialRanged ? TileFlag_Zone0Special : TileFlag_Zone0Inner;
                    if ((flags & zone0Bit) == 0)
                    {
                        uint phase = unchecked((uint)(simTick + ent.HashCode));
                        skipLodStep = (flags & TileFlag_Zone1Crowd) != 0
                            ? (phase % 6u) != 0u
                            : (phase & 7u) != 0u;
                    }
                }

                bool isSpecRanged = kind == ZombieKind_SpecialRanged;
                pre[j].SkipLodStep = skipLodStep ? (byte)1 : (byte)0;
                bool needKin = SwarmAlgorithmicOptManager.NeedsKinematicEligibilityUpdate(
                    ent, rawIndex, tileIdx, flags,
                    (stateMask & (StateBit_UrgentActive | StateBit_Disabled)) != 0,
                    (stateMask & StateBit_MovableMarchFar) != 0,
                    isSpecialRanged: isSpecRanged);
                pre[j].NeedKinUpdate = needKin ? (byte)(isSpecRanged ? 3 : 1) : (byte)0;

                if ((stateMask & (StateBit_UrgentActive | StateBit_Disabled)) == 0
                    && SwarmAlgorithmicOptManager.CanRunFlatZombieUpdate(ent, simTick, skipLodStep, showFullMap, hideEnemies, isStdZombieUpdate))
                {
                    pre[j].Action = PreAct_Flat;
                }
                else
                {
                    pre[j].Action = skipLodStep ? PreAct_InvokeSkipStep : PreAct_InvokeFull;
                }
            }
        }

        /// <summary>
        /// Replaces DXEntity.Update() inside DXGame.&lt;UpdateGameLogic&gt;b__'s IsIADeterministic loop.
        /// Evaluates both Stage 5A Dormancy and Stage 5B LOD step decision in ONE single lock-free pass,
        /// caching the result for CMovable.OnUpdate and ZXBehaviour.Run inside InvokeEntityUpdate.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void UpdateEntityInDeterministicLoop(DXEntity entity)
        {
            UpdateEntitySlotInDeterministicLoop(entity, -1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void UpdateEntitySlotInDeterministicLoop(DXEntity entity, int slotIdx)
        {
            if (entity == null) return;
            if (!_fieldReadyForTick || !LockstepClock.IsDeterministicModeActive || LockstepClock.LoadingLevel)
            {
                InvokeEntityUpdate(entity);
                return;
            }

            byte[] slotCache = ActiveUpdateEntityManager.SlotPackedType;
            byte packedType = (uint)slotIdx < (uint)slotCache.Length ? slotCache[slotIdx] : (byte)0;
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
                if ((uint)slotIdx < (uint)slotCache.Length)
                    slotCache[slotIdx] = (byte)(((kind + 1) & 0x07) | (isStdZombieUpdate ? 0x08 : 0));
            }
            if (kind == ZombieKind_NotZombie)
            {
                InvokeEntityUpdate(entity);
                return;
            }

            if (kind == ZombieKind_CosmeticLocal)
            {
                bool hideCol = LocalPreferencesStore.HideCosmeticColonists
                    && _tColonist != null && _tColonist.IsAssignableFrom(entity.GetType());
                if (hideCol)
                {
                    var so = entity.SceneObject;
                    if (so != null && so.Visible)
                        so.Visible = false;
                }

                if ((entity.ID & 0x8000000000000000UL) != 0UL)
                {
                    if (hideCol)
                    {
                        int cRawIdx = _fastGetRawIndex(entity);
                        StampDormancyRawIdx(entity, cRawIdx, _builtSimTick + 1);
                        return;
                    }

                    int cSimTick = _builtSimTick;
                    if (_hasLocalCamSceneBounds && (unchecked((uint)(cSimTick + entity.HashCode)) & 31u) != 0u)
                    {
                        Point cCell = _fastGetRawCell(entity);
                        PointF cScenePt = DXWorldGrid.ScenePointFromWorldCell(cCell.X, cCell.Y);
                        if (!_localCamSceneBounds.Contains(cScenePt))
                        {
                            int cRawIdx = _fastGetRawIndex(entity);
                            StampDormancyRawIdx(entity, cRawIdx, cSimTick + 1);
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
                InvokeEntityUpdate(entity);
                return;
            }

            Point rawCell = _fastGetRawCell(entity);
            int tx = rawCell.X >> TileShift;
            int ty = rawCell.Y >> TileShift;
            int dim = _tileDim;
            bool inBounds = (uint)tx < (uint)dim && (uint)ty < (uint)dim;
            int tileIdx = inBounds ? (ty * dim + tx) : -1;
            byte flags = tileIdx >= 0 ? _tileFlags[tileIdx] : TileFlag_Zone0Inner;
            int simTick = _builtSimTick;

            // Match PreClassifySlots / PreClassifyAndExecuteSafeParallelSlots PreAct_KinFastSkip identically
            // so W=1 / <512 fallback runs bit-exact with multi-worker / expParLogic paths.
            if (EffectiveBehaviourLodEnabled
                && isStdZombieUpdate
                && SwarmAlgorithmicOptManager.OptFlatMarchActive
                && tileIdx >= 0
                && (flags & (TileFlag_Zone0Inner | TileFlag_Zone0Special)) == 0)
            {
                uint kPhase = unchecked((uint)(simTick + entity.HashCode));
                if ((kPhase & 3u) != 0u && (kPhase % 15u) != 0u)
                {
                    int kRawIdx = _fastGetRawIndex(entity);
                    if (SwarmAlgorithmicOptManager.IsFastEligibleForKinLogicSkip(entity, kRawIdx, tileIdx))
                    {
                        StampNextTickSwarmPresence(rawCell.X, rawCell.Y);
                        if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                        {
                            SwarmAlgorithmicOptManager.DiagFlatMarchHits++;
                            if ((kPhase & 1u) == 0u)
                                DiagWindowBehLodSkipped++;
                        }
                        return;
                    }
                }
            }

            bool wantDormantCheck = EffectiveDormancyEnabled && tileIdx >= 0 && flags == 0;
            int stateMask = _fastInspectZombie(entity, wantDormantCheck, out int cellX, out int cellY, out int rawIndex);
            if ((stateMask & StateBit_AttackCC) != 0)
                StampNextTickSwarmPresence(cellX, cellY);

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
                bool detPhysSeq = DeterministicPhysics.DeterministicPhysicsWorld.IsActive;
                if (body != null && body.Handle != IntPtr.Zero && (detPhysSeq || LockstepClock.NativePhysicsDirectAccessor.IsEnabled))
                {
                    PointF vel;
                    if (detPhysSeq)
                        DeterministicPhysics.DeterministicPhysicsWorld.TryReadVelFast(body.Handle, out vel);
                    else
                        vel = LockstepClock.NativePhysicsDirectAccessor.ReadVel(body.Handle);
                    if (vel.X * vel.X + vel.Y * vel.Y >= 0.0025f)
                        bodyAtRest = false;
                }

                if (bodyAtRest)
                {
                    SwarmAlgorithmicOptManager.UnparkKinematicBody(entity);
                    _curTickDormantCount++;
                    StampDormancyRawIdx(entity, rawIndex, simTick + 1);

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
                (stateMask & StateBit_MovableMarchFar) != 0,
                isSpecialRanged: kind == ZombieKind_SpecialRanged);

            // Stage 5B: Precompute single-pass phase-congruent LOD decision for both CMovable & ZXBehaviour
            bool skipLodStep = false;
            if (EffectiveBehaviourLodEnabled
                && (stateMask & StateBit_UrgentActive) == 0
                && (stateMask & StateBit_MovableMarchFar) != 0)
            {
                byte zone0Bit = kind == ZombieKind_SpecialRanged ? TileFlag_Zone0Special : TileFlag_Zone0Inner;
                if ((flags & zone0Bit) == 0)
                {
                    uint phase = unchecked((uint)(simTick + entity.HashCode));
                    skipLodStep = (flags & TileFlag_Zone1Crowd) != 0
                        ? (phase % 6u) != 0u   // Zone 1 (13..32 cells): every 6 ticks (3x reduction)
                        : (phase & 7u) != 0u;  // Zone 2M (>32 cells):   every 8 ticks (4x reduction)
                }
            }

            if ((stateMask & (StateBit_UrgentActive | StateBit_Disabled)) == 0
                && SwarmAlgorithmicOptManager.CanRunFlatZombieUpdate(entity, simTick, skipLodStep, _curTickShowFullMap, _curTickHideEnemies, isStdZombieUpdate)
                && SwarmAlgorithmicOptManager.RunFlatZombieStepDirect(entity))
            {
                if (skipLodStep && ((simTick + entity.HashCode) & 1) == 0)
                {
                    if (!_curTickShowFullMap && _curTickHideEnemies && _curTickMapLayers != null)
                        ApplyInlineFogVisibilityFade(entity, cellX, cellY);
                    if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                        DiagWindowBehLodSkipped++;
                }
                return;
            }

            if (skipLodStep)
            {
                _activeSequentialZombie = entity;
                _activeSequentialSkipStep = true;
                InvokeEntityUpdate(entity);
                _activeSequentialSkipStep = false;
                _activeSequentialZombie = null;
            }
            else
            {
                InvokeEntityUpdate(entity);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ApplyInlineFogVisibilityFade(DXEntity entity, int cellX, int cellY, float fadeStep = 0.09f)
        {
            var so = entity.SceneObject;
            if (so == null) return;
            float opacity = so.Opacity;
            if (DeterministicFogWatchHelpers.IsCellWatchedForVisibility(_curTickMapLayers, new Point(cellX, cellY)))
            {
                if (opacity < 1f)
                {
                    float next = opacity + fadeStep;
                    so.Opacity = next > 1f ? 1f : next;
                }
                if (!so.Visible)
                {
                    int fixN = Interlocked.Increment(ref _inlineFogVisibleFixCount);
                    if (fixN <= 16)
                    {
                        ModLogger.Warn($"[InlineFogFix] Restored Visible=true on watched zombie id={entity.ID} type={entity.GetType().Name} cell=({cellX},{cellY}) opacity={so.Opacity:F2} tick={_builtSimTick}.");
                    }
                    so.Visible = true;
                }
            }
            else if (opacity > 0f)
            {
                float next = opacity - fadeStep;
                so.Opacity = next < 0f ? 0f : next;
                so.Visible = true;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool ShouldSkipZombieBehaviourThisTick(DXEntity entity)
        {
            if (_activeSequentialSkipStep && ReferenceEquals(entity, _activeSequentialZombie))
            {
                if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                {
                    if (LockstepClock.IsParallelLogicSubWorker)
                        Interlocked.Increment(ref DiagWindowBehLodSkipped);
                    else
                        DiagWindowBehLodSkipped++;
                }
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
            bool wantLodSkip = EffectiveBehaviourLodEnabled
                && ((flags & TileFlag_Zone1Crowd) != 0 ? (phase % 6u) != 0u : (phase & 7u) != 0u);
            if (!wantDormantCheck && !wantLodSkip)
                return false;

            int stateMask = _fastInspectZombie(entity, wantDormantCheck, out _, out _, out _);
            if ((stateMask & StateBit_Disabled) != 0 && (phase % 30u) != 0u)
                return true;
            if (wantDormantCheck && (stateMask & (StateBit_UrgentActive | StateBit_AttackCC | StateBit_HasGoalOrTarget)) == 0)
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
            if (_activeSequentialSkipStep && ReferenceEquals(entity, _activeSequentialZombie))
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
            if (_activeSequentialSkipStep && ReferenceEquals(entity, _activeSequentialZombie))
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
        internal static bool TryGetDormancyTableForPhys1(out int[] dormArr, out ulong[] dormIdArr, out int dormStamp)
        {
            if (_metaValid && _fieldReadyForTick && _builtSimTick >= 0 && EffectivePhys1BypassEnabled && EffectiveDormancyEnabled && (_curTickDormantCount > 0 || _dormantBucketedCount > 0))
            {
                dormArr = _entityDormantSimTick;
                dormIdArr = _entityDormantIdByRawIdx;
                dormStamp = _builtSimTick + 1;
                return dormArr != null && dormIdArr != null;
            }
            dormArr = null;
            dormIdArr = null;
            dormStamp = 0;
            return false;
        }

        internal static bool TryRunFilteredStartUpdatePhysics(int start, int end)
        {
            if (!_metaValid || _fastStartUpdatePhysics == null || _fastGetRawIndex == null)
                return false;
            bool wantDorm = EffectivePhys1BypassEnabled && _fieldReadyForTick && _builtSimTick >= 0 && EffectiveDormancyEnabled && (_curTickDormantCount >= 256 || _dormantBucketedCount >= 256 || _dormantOffMapCount > 0);
            bool wantKin = SwarmAlgorithmicOptManager.IsFarKinematicEngaged || SwarmAlgorithmicOptManager.HasParkedOrPendingKinematicBodies;
            if (!wantDorm && !wantKin)
                return false;
            bool detPhys = DeterministicPhysics.DeterministicPhysicsWorld.IsActive;
            if (!detPhys && !LockstepClock.NativePhysicsDirectAccessor.IsEnabled)
                return false;

            var bodies = DXPhysicWorld.Bodies;
            if (bodies == null || start < 0 || end < start || end > bodies.Count)
                return false;

            int dormStamp = _builtSimTick + 1;
            int[] dormArr = _entityDormantSimTick;
            ulong[] dormIdArr = _entityDormantIdByRawIdx;
            int dormLen = Math.Min(dormArr.Length, dormIdArr.Length);
            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive;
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
                    if (wantDorm && IsDormantBodyParkedOffMap(ent))
                    {
                        skipped++;
                        continue;
                    }
                    int rawIdx = _fastGetRawIndex(ent);
                    ulong entId = ent.ID;
                    if (wantDorm && entId != 0UL && (uint)rawIdx < (uint)dormLen
                        && dormIdArr[rawIdx] == entId
                        && (dormArr[rawIdx] == dormStamp || dormArr[rawIdx] == int.MaxValue)
                        && (detPhys
                            ? DeterministicPhysics.DeterministicPhysicsWorld.IsBodyAtRestZeroVelAndForce(b.Handle)
                            : LockstepClock.NativePhysicsDirectAccessor.IsBodyAtRestZeroVelAndForce(b.Handle)))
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
