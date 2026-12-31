using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using HarmonyLib;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Networking;
using TABCoopMod.Sync;

namespace TABCoopMod.Patches
{
    public enum WorldSpawnKind : byte
    {
        None = 0,
        InfectionNestBatch = 1,
        InfectedHoleBatch = 2,
        BuildingInfectedBurst = 3
    }

    public enum BossIntentMode : byte
    {
        None = 0,
        WakeOrRetarget = 1,
        MeleeEngage = 2
    }

    public enum WorldTriggerNotifyKind : byte
    {
        None = 0,
        InfectionNestDamaged = 1,
        BossDamagedWake = 2,
        BuildingInfectionCandidate = 3
    }

    /// <summary>
    /// Schedules latency-insensitive world spawns (Villages of Doom / CInfectionNest, InfectedHole,
    /// and non-CC Building infection bursts) and Boss (ZombieGiant / ZombieMutant) wake/retarget/melee-engage
    /// transitions onto pre-agreed lockstep TargetSimTicks so all peers execute identical spawns with
    /// identical causal 0x6000... Entity.IDs and zero Boss teleportation.
    /// </summary>
    public static class WorldSpawnScheduler
    {
        public const float MaxBossSmoothVisualGlideCells = 6.0f;
        public const float MaxBossMeleeBargeCells = 8.0f;
        public const float MaxBossWakeSnapCells = 12.0f;

        [ThreadStatic]
        internal static bool IsExecutingScheduledSpawn;

        [ThreadStatic]
        private static DXComponent _pendingHostNestComp;

        [ThreadStatic]
        private static float _pendingHostNestFactor;

        [ThreadStatic]
        private static ulong _suppressBeingBuiltDisposeEntityId;

        [ThreadStatic]
        private static int _suppressBeingBuiltDisposeTick;

        private static bool _metaInit;
        private static readonly object _metaLock = new object();

        private static Type _tInfectionNest;
        private static Type _tInfectedHole;
        private static Type _tMsgEntityDamaged;
        private static MethodInfo _mNestGenerateUnits;
        private static MethodInfo _mNestSpawnToScene;
        private static MethodInfo _mNestOnMessage;
        private static PropertyInfo _pNestUnitsGenerated;
        private static PropertyInfo _pNestLastGenTime;
        private static PropertyInfo _pNestConfig;
        private static PropertyInfo _pNestConfigFactor;
        private static MethodInfo _mHoleGenerateInfected;
        private static PropertyInfo _pHoleLastActivityCell;
        private static MethodInfo _mZxSpawnInfectedUnits;
        private static MethodInfo _mZxGetNoiseActivityCell;

        private static IList _emptyZombieList;
        private static IList _singleDummyZombieList;

        private static int _hostSpawnSeedCounter = 0x5753504E;
        private static readonly HashSet<ulong> _scheduledBuildingBursts = new HashSet<ulong>();
        private static readonly Dictionary<ulong, int> _clientNotifyCooldownByEntity = new Dictionary<ulong, int>();

        private struct TrackedBossIntentState
        {
            public bool Initialized;
            public bool WasAlerted;
            public ulong TargetEntityId;
            public PointF MoveDest;
            public bool InMeleeEngage;
            public ulong MeleeTargetId;
            public int LastScheduledTick;
        }

        private struct BossTickSnapshot
        {
            public PointF Pos;
            public bool Alerted;
            public ulong TargetEntityId;
        }

        private const int BossTickHistCapacity = 64;
        private static readonly Dictionary<int, Dictionary<ulong, BossTickSnapshot>> _bossTickHistory =
            new Dictionary<int, Dictionary<ulong, BossTickSnapshot>>(BossTickHistCapacity + 4);
        private static readonly Queue<int> _bossTickHistoryOrder = new Queue<int>(BossTickHistCapacity + 4);

        private static readonly Dictionary<ulong, TrackedBossIntentState> _hostBossStates =
            new Dictionary<ulong, TrackedBossIntentState>(16);
        private static readonly List<ulong> _staleBossKeys = new List<ulong>(8);

        public static int TotalScheduledWorldSpawns { get; private set; }
        public static int TotalExecutedWorldSpawns { get; private set; }
        public static int TotalScheduledBossIntents { get; private set; }
        public static int TotalExecutedBossIntents { get; private set; }

        public static bool IsInterceptActive =>
            CoopSessionManager.IsSessionActive
            && CoopSessionManager.IsInSyncedLevel
            && CoopSessionManager.Transport != null
            && CoopSessionManager.EnableAsyncPosAlign
            && !CoopSessionManager.IsStrictMode
            && !LockstepClock.LoadingLevel
            && !GameBridge.IsGameLoading();

        private static Func<IList> _nestListFactory;
        private static bool _nestListFactoryInit;
        [ThreadStatic]
        private static List<DXComponent> _tlsComponentSortBuf;

        private static Func<IList> GetOrCreateNestListFactory(Type compType)
        {
            if (_nestListFactoryInit) return _nestListFactory;
            _nestListFactoryInit = true;
            if (compType == null) return null;
            try
            {
                Type listType = typeof(List<>).MakeGenericType(compType);
                ConstructorInfo ctor = listType.GetConstructor(Type.EmptyTypes);
                if (ctor != null)
                {
                    var dm = new DynamicMethod(
                        "TABCoop_CreateNestSortList",
                        typeof(IList),
                        Type.EmptyTypes,
                        typeof(WorldSpawnScheduler).Module,
                        skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Newobj, ctor);
                    il.Emit(OpCodes.Ret);
                    _nestListFactory = (Func<IList>)dm.CreateDelegate(typeof(Func<IList>));
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[WorldSpawnScheduler] Failed to compile nest list factory: {ex.Message}");
            }
            return _nestListFactory;
        }

        /// <summary>
        /// Non-generic CLR 4.6-safe component sorter for internal component types such as
        /// CInfectionNest; avoids MakeGenericMethod(internalType) cross-assembly TypeAccessException.
        /// </summary>
        public static object SortInfectionNestsEnumerable(object rawSource)
        {
            if (rawSource == null || !LockstepClock.IsDeterministicModeActive)
                return rawSource;
            if (!(rawSource is IEnumerable enumerable))
                return rawSource;

            Type tNest = _tInfectionNest ?? GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CInfectionNest);
            Func<IList> factory = GetOrCreateNestListFactory(tNest);
            if (factory == null)
                return rawSource;

            List<DXComponent> buf = _tlsComponentSortBuf;
            if (buf == null)
            {
                buf = new List<DXComponent>(16);
                _tlsComponentSortBuf = buf;
            }
            buf.Clear();

            foreach (object obj in enumerable)
            {
                if (obj is DXComponent comp)
                    buf.Add(comp);
            }
            if (buf.Count > 1)
                buf.Sort((a, b) => GameBridge.CompareEntitiesDeterministically(a?.Entity, b?.Entity));

            IList typedList = factory();
            for (int i = 0; i < buf.Count; i++)
                typedList.Add(buf[i]);
            buf.Clear();
            return typedList;
        }

        public static void ResetSessionState()
        {
            lock (_metaLock)
            {
                _pendingHostNestComp = null;
                _pendingHostNestFactor = 0f;
                ClearImmediateBeingBuiltDisposeSuppression();
                _scheduledBuildingBursts.Clear();
                _clientNotifyCooldownByEntity.Clear();
                _hostBossStates.Clear();
                _bossTickHistory.Clear();
                _bossTickHistoryOrder.Clear();
                _hostSpawnSeedCounter = unchecked(0x5753504E ^ CoopSessionManager.CurrentSessionSeed);
                TotalScheduledWorldSpawns = 0;
                TotalExecutedWorldSpawns = 0;
                TotalScheduledBossIntents = 0;
                TotalExecutedBossIntents = 0;
            }
        }

        internal static void EnsureMeta()
        {
            if (_metaInit) return;
            lock (_metaLock)
            {
                if (_metaInit) return;
                try
                {
                    var asm = GameBridge.GameAssembly;
                    if (asm == null) return;

                    _tInfectionNest = asm.GetType(ObfuscatedSymbols.Type_CInfectionNest);
                    _tInfectedHole = asm.GetType("ZX.Entities.InfectedHole");
                    _tMsgEntityDamaged = asm.GetType("ZX.MsgEntityDamaged")
                        ?? asm.GetType("ZX.Messages.MsgEntityDamaged")
                        ?? FindTypeBySimpleName(asm, "MsgEntityDamaged");

                    if (_tInfectionNest != null)
                    {
                        _mNestGenerateUnits = AccessTools.DeclaredMethod(
                            _tInfectionNest,
                            ObfuscatedSymbols.Method_CInfectionNest_GenerateUnits,
                            new[] { typeof(float) });
                        _mNestSpawnToScene = ResolveInfectionNestSpawnToSceneMethod(_tInfectionNest);
                        _mNestOnMessage = AccessTools.DeclaredMethod(_tInfectionNest, "OnMessage");
                        _pNestUnitsGenerated = AccessTools.Property(_tInfectionNest, "NUnitsGenerated");
                        _pNestLastGenTime = AccessTools.Property(_tInfectionNest, "_LastZombieGeneration");
                        _pNestConfig = AccessTools.Property(_tInfectionNest, "Configuration");
                        if (_pNestConfig != null)
                            _pNestConfigFactor = AccessTools.Property(_pNestConfig.PropertyType, "InfectedFactor");
                    }

                    if (_tInfectedHole != null)
                    {
                        _mHoleGenerateInfected = AccessTools.DeclaredMethod(
                            _tInfectedHole,
                            ObfuscatedSymbols.Method_InfectedHole_GenerateInfected,
                            Type.EmptyTypes);
                        _pHoleLastActivityCell = AccessTools.Property(_tInfectedHole, "LastActivityCell");
                    }

                    Type tZx = GameBridge.TypeZXEntity ?? asm.GetType("ZX.Entities.ZXEntity");
                    if (tZx != null)
                    {
                        _mZxSpawnInfectedUnits = AccessTools.DeclaredMethod(
                            tZx,
                            ObfuscatedSymbols.Method_ZXEntity_SpawnInfectedUnits,
                            Type.EmptyTypes);
                        _mZxGetNoiseActivityCell = ResolveGetNoiseActivityCellMethod(tZx);
                    }

                    Type tZombie = GameBridge.TypeZombie ?? asm.GetType("ZX.Entities.Zombie");
                    if (tZombie != null)
                    {
                        Type tListZ = typeof(List<>).MakeGenericType(tZombie);
                        _emptyZombieList = (IList)Activator.CreateInstance(tListZ);
                        _singleDummyZombieList = (IList)Activator.CreateInstance(tListZ);
                        _singleDummyZombieList.Add(null);
                    }
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[WorldSpawnScheduler] EnsureMeta failed: {ex.Message}");
                }
                finally
                {
                    _metaInit = true;
                }
            }
        }

        private static Type FindTypeBySimpleName(Assembly asm, string simpleName)
        {
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException rtle) { types = rtle.Types; }
            if (types == null) return null;
            for (int i = 0; i < types.Length; i++)
            {
                var t = types[i];
                if (t != null && string.Equals(t.Name, simpleName, StringComparison.Ordinal))
                    return t;
            }
            return null;
        }

        internal static MethodInfo ResolveInfectionNestSpawnToSceneMethod(Type tNest = null)
        {
            if (tNest == null)
                tNest = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CInfectionNest);
            if (tNest == null) return null;

            var direct = AccessTools.DeclaredMethod(tNest, ObfuscatedSymbols.Method_CInfectionNest_SpawnToScene);
            if (direct != null)
            {
                var dps = direct.GetParameters();
                if (dps.Length == 3
                    && direct.ReturnType == typeof(void)
                    && typeof(IList).IsAssignableFrom(dps[0].ParameterType)
                    && dps[1].ParameterType == typeof(bool)
                    && dps[2].ParameterType == typeof(Point?))
                {
                    return direct;
                }
            }

            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            foreach (var m in tNest.GetMethods(F))
            {
                var ps = m.GetParameters();
                if (ps.Length == 3
                    && m.ReturnType == typeof(void)
                    && typeof(IList).IsAssignableFrom(ps[0].ParameterType)
                    && ps[1].ParameterType == typeof(bool)
                    && ps[2].ParameterType == typeof(Point?))
                {
                    return m;
                }
            }
            return null;
        }

        internal static MethodInfo ResolveGetNoiseActivityCellMethod(Type tZx = null)
        {
            if (tZx == null)
                tZx = GameBridge.TypeZXEntity ?? GameBridge.GameAssembly?.GetType("ZX.Entities.ZXEntity");
            if (tZx == null) return null;

            var direct = AccessTools.DeclaredMethod(tZx, ObfuscatedSymbols.Method_ZXEntity_DetectCellWithActivity, Type.EmptyTypes);
            if (direct != null && direct.ReturnType == typeof(Point?))
                return direct;

            const BindingFlags F = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            MethodInfo best = null;
            int bestIlLen = 280;
            foreach (var m in tZx.GetMethods(F))
            {
                if (m.IsSpecialName || m.ReturnType != typeof(Point?) || m.GetParameters().Length != 0)
                    continue;
                int ilLen = 0;
                try { ilLen = m.GetMethodBody()?.GetILAsByteArray()?.Length ?? 0; }
                catch { }
                if (ilLen > bestIlLen)
                {
                    bestIlLen = ilLen;
                    best = m;
                }
            }
            return best;
        }

        internal static IList GetEmptyZombieList()
        {
            EnsureMeta();
            return _emptyZombieList;
        }

        private static int NextHostSpawnSeed(ulong entityId)
        {
            int c;
            lock (_metaLock)
            {
                _hostSpawnSeedCounter = unchecked(_hostSpawnSeedCounter + (int)0x9E3779B9);
                c = _hostSpawnSeedCounter;
            }
            int tick = DXGame.Current?.IAIterationInt ?? 0;
            ulong z = ((ulong)(uint)c << 32) ^ entityId ^ ((ulong)(uint)tick * 0xBF58476D1CE4E5B9UL);
            z = (z ^ (z >> 30)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            int res = unchecked((int)z);
            return res != 0 ? res : 1;
        }

        private sealed class NestDefaultParamProps
        {
            public readonly PropertyInfo Size;
            public readonly PropertyInfo MaxUnits;

            public NestDefaultParamProps(PropertyInfo size, PropertyInfo maxUnits)
            {
                Size = size;
                MaxUnits = maxUnits;
            }
        }

        private static readonly object _nestDpCacheWriteLock = new object();
        private static volatile Dictionary<Type, NestDefaultParamProps> _nestDpPropsCache =
            new Dictionary<Type, NestDefaultParamProps>();

        internal static void ResolveNestDefaultParamProps(Type dpType, out PropertyInfo pSize, out PropertyInfo pMax)
        {
            if (dpType == null)
            {
                pSize = null;
                pMax = null;
                return;
            }

            var cache = _nestDpPropsCache;
            if (cache.TryGetValue(dpType, out NestDefaultParamProps cached))
            {
                pSize = cached.Size;
                pMax = cached.MaxUnits;
                return;
            }

            const BindingFlags Flags = BindingFlags.Public | BindingFlags.Instance;
            var sizeProp = dpType.GetProperty("InfectionNestSize", Flags);
            var maxProp = dpType.GetProperty("InfectionNestMaxUnits", Flags);
            lock (_nestDpCacheWriteLock)
            {
                var current = _nestDpPropsCache;
                if (current.TryGetValue(dpType, out NestDefaultParamProps existing))
                {
                    pSize = existing.Size;
                    pMax = existing.MaxUnits;
                    return;
                }
                var next = new Dictionary<Type, NestDefaultParamProps>(current.Count + 1);
                foreach (var kv in current)
                    next[kv.Key] = kv.Value;
                next[dpType] = new NestDefaultParamProps(sizeProp, maxProp);
                _nestDpPropsCache = next;
            }
            pSize = sizeProp;
            pMax = maxProp;
        }

        private static bool CanNestGenerateNow(DXComponent nestComp)
        {
            EnsureMeta();
            if (nestComp == null || nestComp.Entity == null || nestComp.Entity.Disposed)
                return false;
            var game = DXGame.Current;
            if (game == null) return false;

            try
            {
                int lastGen = _pNestLastGenTime != null ? Convert.ToInt32(_pNestLastGenTime.GetValue(nestComp, null)) : 0;
                if (game.GameTimeInt < lastGen + 1000)
                    return false;

                int nGen = _pNestUnitsGenerated != null ? Convert.ToInt32(_pNestUnitsGenerated.GetValue(nestComp, null)) : 0;
                float factor = 1f;
                if (_pNestConfig != null && _pNestConfigFactor != null)
                {
                    object cfg = _pNestConfig.GetValue(nestComp, null);
                    if (cfg != null)
                        factor = Convert.ToSingle(_pNestConfigFactor.GetValue(cfg, null));
                }

                object dp = GameBridge.GetEntityDefaultParamsObject(nestComp.Entity);
                if (dp != null)
                {
                    ResolveNestDefaultParamProps(dp.GetType(), out PropertyInfo pSize, out PropertyInfo pMax);
                    if (pSize != null && Convert.ToInt32(pSize.GetValue(dp, null)) == 0)
                        return false;
                    if (pMax != null)
                    {
                        int maxUnits = Convert.ToInt32(pMax.GetValue(dp, null));
                        if (nGen >= maxUnits * factor)
                            return false;
                    }
                }
                return true;
            }
            catch
            {
                return true;
            }
        }

        internal static bool InterceptHostNestGenerateUnits(DXComponent nestComp, float factor, ref object result)
        {
            EnsureMeta();
            if (!CanNestGenerateNow(nestComp) || _singleDummyZombieList == null)
            {
                result = _emptyZombieList;
                return false;
            }

            int nowMs = DXGame.Current?.GameTimeInt ?? 0;
            try { _pNestLastGenTime?.SetValue(nestComp, nowMs, null); }
            catch { }

            _pendingHostNestComp = nestComp;
            _pendingHostNestFactor = factor;
            result = _singleDummyZombieList;
            return false;
        }

        /// <summary>
        /// Filters empty SpawnToScene calls from CInfectionNest.OnMessage, which iterates over
        /// overlapping nests (including itself, cooling-down, and exhausted neighbors) and passes
        /// the returned empty list unconditionally without checking list.Count &gt; 0.
        /// </summary>
        internal static bool ShouldScheduleHostNestSpawnToScene(DXComponent nestComp, IList generatedUnits)
        {
            if (generatedUnits == null || generatedUnits.Count == 0)
            {
                if (ReferenceEquals(_pendingHostNestComp, nestComp))
                {
                    _pendingHostNestComp = null;
                    _pendingHostNestFactor = 0f;
                }
                return false;
            }
            return true;
        }

        internal static void ScheduleHostNestBatch(DXComponent nestComp, bool attackCc, Point? activityCell)
        {
            float factor = ReferenceEquals(_pendingHostNestComp, nestComp) && _pendingHostNestFactor > 0f
                ? _pendingHostNestFactor
                : 1.0f;
            _pendingHostNestComp = null;
            _pendingHostNestFactor = 0f;

            DXEntity ent = nestComp?.Entity;
            if (ent == null || ent.Disposed || ent.ID == 0UL || (ent.ID & 0x8000000000000000UL) != 0UL)
                return;

            var cmd = new NetCommand
            {
                Type = NetCommandType.ScheduledWorldSpawn,
                PlayerId = 1,
                MayorOptionIndex = (byte)WorldSpawnKind.InfectionNestBatch,
                ExecutorEntityIds = new[] { ent.ID },
                GameSpeed = factor,
                TargetPausedState = attackCc,
                BuildingCellArea = activityCell.HasValue
                    ? new Rectangle(activityCell.Value.X, activityCell.Value.Y, 1, 1)
                    : Rectangle.Empty,
                CommandId = NextHostSpawnSeed(ent.ID)
            };
            TotalScheduledWorldSpawns++;
            CoopSessionManager.DispatchHostSystemLockstepCommand(cmd);
        }

        internal static void ScheduleHostInfectedHoleBatch(DXEntity holeEnt)
        {
            EnsureMeta();
            if (holeEnt == null || holeEnt.Disposed || holeEnt.ID == 0UL || (holeEnt.ID & 0x8000000000000000UL) != 0UL)
                return;

            Point? actCell = null;
            try
            {
                if (_pHoleLastActivityCell != null)
                    actCell = (Point?)_pHoleLastActivityCell.GetValue(holeEnt, null);
            }
            catch { }

            var cmd = new NetCommand
            {
                Type = NetCommandType.ScheduledWorldSpawn,
                PlayerId = 1,
                MayorOptionIndex = (byte)WorldSpawnKind.InfectedHoleBatch,
                ExecutorEntityIds = new[] { holeEnt.ID },
                BuildingCellArea = actCell.HasValue
                    ? new Rectangle(actCell.Value.X, actCell.Value.Y, 1, 1)
                    : Rectangle.Empty,
                CommandId = NextHostSpawnSeed(holeEnt.ID)
            };
            TotalScheduledWorldSpawns++;
            CoopSessionManager.DispatchHostSystemLockstepCommand(cmd);
        }

        internal static void ArmImmediateBeingBuiltDisposeSuppression(ulong entityId, int simTick)
        {
            if (entityId == 0UL) return;
            _suppressBeingBuiltDisposeEntityId = entityId;
            _suppressBeingBuiltDisposeTick = simTick;
        }

        internal static void ClearImmediateBeingBuiltDisposeSuppression()
        {
            _suppressBeingBuiltDisposeEntityId = 0UL;
            _suppressBeingBuiltDisposeTick = -1;
        }

        internal static bool TryConsumeImmediateBeingBuiltDisposeSuppression(DXEntity entity, int currentSimTick)
        {
            ulong armedId = _suppressBeingBuiltDisposeEntityId;
            if (armedId == 0UL || entity == null || entity.Disposed || IsExecutingScheduledSpawn)
                return false;

            if (entity.ID == armedId && _suppressBeingBuiltDisposeTick == currentSimTick)
            {
                _suppressBeingBuiltDisposeEntityId = 0UL;
                _suppressBeingBuiltDisposeTick = -1;
                return true;
            }

            if (_suppressBeingBuiltDisposeTick != currentSimTick)
            {
                _suppressBeingBuiltDisposeEntityId = 0UL;
                _suppressBeingBuiltDisposeTick = -1;
            }
            return false;
        }

        internal static void ScheduleHostBuildingInfectedBurst(DXEntity building)
        {
            if (building == null || building.Disposed || building.ID == 0UL || (building.ID & 0x8000000000000000UL) != 0UL)
                return;

            lock (_metaLock)
            {
                if (!_scheduledBuildingBursts.Add(building.ID))
                    return;
            }

            var cmd = new NetCommand
            {
                Type = NetCommandType.ScheduledWorldSpawn,
                PlayerId = 1,
                MayorOptionIndex = (byte)WorldSpawnKind.BuildingInfectedBurst,
                ExecutorEntityIds = new[] { building.ID },
                InstantBuild = GameBridge.IsBuildingBeingBuilt(building),
                CommandId = NextHostSpawnSeed(building.ID)
            };
            TotalScheduledWorldSpawns++;
            CoopSessionManager.DispatchHostSystemLockstepCommand(cmd);
        }

        internal static void NotifyClientNestDamaged(DXComponent nestComp)
        {
            EnsureMeta();
            if (nestComp == null || nestComp.Entity == null || nestComp.Entity.Disposed)
                return;
            if (!CanNestGenerateNow(nestComp))
                return;

            ulong id = nestComp.Entity.ID;
            if (id == 0UL || (id & 0x8000000000000000UL) != 0UL)
                return;

            int nowTick = DXGame.Current?.IAIterationInt ?? 0;
            lock (_metaLock)
            {
                if (_clientNotifyCooldownByEntity.TryGetValue(id, out int lastTick) && nowTick - lastTick < 30)
                    return;
                _clientNotifyCooldownByEntity[id] = nowTick;
            }

            CoopSessionManager.SendClientWorldTriggerNotify(
                WorldTriggerNotifyKind.InfectionNestDamaged,
                id,
                (short)nestComp.Entity.CellX,
                (short)nestComp.Entity.CellY);
        }

        internal static void NotifyClientBuildingInfectedCandidate(DXEntity building)
        {
            if (building == null || building.Disposed || building.ID == 0UL || (building.ID & 0x8000000000000000UL) != 0UL)
                return;

            int nowTick = DXGame.Current?.IAIterationInt ?? 0;
            lock (_metaLock)
            {
                if (_clientNotifyCooldownByEntity.TryGetValue(building.ID, out int lastTick) && nowTick - lastTick < 45)
                    return;
                _clientNotifyCooldownByEntity[building.ID] = nowTick;
            }

            CoopSessionManager.SendClientWorldTriggerNotify(
                WorldTriggerNotifyKind.BuildingInfectionCandidate,
                building.ID,
                (short)building.CellX,
                (short)building.CellY);
        }

        internal static void NotifyClientBossDamagedIfUnalerted(DXEntity boss, DXEntity attacker)
        {
            if (!IsInterceptActive || CoopSessionManager.Transport == null || CoopSessionManager.Transport.IsHost)
                return;
            if (boss == null || boss.Disposed || !GameBridge.IsBossZombieType(boss.GetType()))
                return;

            GameBridge.GetZombieAggroSignature(boss, out bool alerted);
            if (alerted) return;

            int nowTick = DXGame.Current?.IAIterationInt ?? 0;
            lock (_metaLock)
            {
                if (_clientNotifyCooldownByEntity.TryGetValue(boss.ID, out int lastTick) && nowTick - lastTick < 20)
                    return;
                _clientNotifyCooldownByEntity[boss.ID] = nowTick;
            }

            short cx = (short)(attacker != null ? attacker.CellX : boss.CellX);
            short cy = (short)(attacker != null ? attacker.CellY : boss.CellY);
            CoopSessionManager.SendClientWorldTriggerNotify(
                WorldTriggerNotifyKind.BossDamagedWake,
                boss.ID,
                cx,
                cy);
        }

        public static void HandleHostReceivedClientTriggerNotify(WorldTriggerNotifyKind kind, ulong entityId, short cellX, short cellY)
        {
            if (!IsInterceptActive || CoopSessionManager.Transport == null || !CoopSessionManager.Transport.IsHost)
                return;

            EnsureMeta();
            var game = DXGame.Current;
            DXEntity ent = entityId != 0UL ? game?.GetEntityByID(entityId) : null;
            if (ent == null || ent.Disposed)
                return;

            switch (kind)
            {
                case WorldTriggerNotifyKind.InfectionNestDamaged:
                {
                    if (_tInfectionNest == null) break;
                    DXComponent nestComp = GameBridge.FindComponent(ent, _tInfectionNest);
                    if (nestComp == null || !CanNestGenerateNow(nestComp))
                        break;

                    if (_mNestOnMessage != null && _tMsgEntityDamaged != null)
                    {
                        try
                        {
                            object msg = Activator.CreateInstance(_tMsgEntityDamaged);
                            _mNestOnMessage.Invoke(nestComp, new[] { msg });
                            break;
                        }
                        catch { }
                    }

                    // Fallback direct primary schedule if MsgEntityDamaged parameterless activation is unavailable.
                    // Re-check cooldown so a mid-OnMessage exception cannot double-schedule the primary nest.
                    if (!CanNestGenerateNow(nestComp))
                        break;
                    int nowMs = game.GameTimeInt;
                    try { _pNestLastGenTime?.SetValue(nestComp, nowMs, null); } catch { }
                    _pendingHostNestComp = nestComp;
                    _pendingHostNestFactor = 3.0f;
                    ScheduleHostNestBatch(nestComp, attackCc: false, activityCell: new Point(cellX, cellY));
                    break;
                }

                case WorldTriggerNotifyKind.BossDamagedWake:
                {
                    if (!GameBridge.IsBossZombieType(ent.GetType()) || !GameBridge.IsEntityAlive(ent))
                        break;
                    GameBridge.GetZombieAggroSignature(ent, out bool alerted);
                    if (!alerted)
                    {
                        GameBridge.TryAlignEntityCombatAndMoveTarget(
                            ent,
                            0UL,
                            cellX + 0.5f,
                            cellY + 0.5f,
                            alignMoveTarget: true,
                            onlyIfLocalIdle: true);
                        int liveTick = DXGame.Current?.IAIterationInt ?? 0;
                        if (liveTick > 0)
                            PollAndScheduleHostBossIntents(liveTick);
                    }
                    break;
                }

                case WorldTriggerNotifyKind.BuildingInfectionCandidate:
                {
                    if (GameBridge.IsCommandCenter(ent) || GameBridge.IsBuildingInfected(ent))
                        break;
                    // Only accept client-initiated infection if a live zombie is actually nearby on Host
                    Rectangle probe = ent.CellArea;
                    probe.Inflate(5, 5);
                    var near = DXWorldGrid.EntitiesAtCellArea(probe, uint.MaxValue);
                    bool zombieAdjacent = false;
                    if (near != null)
                    {
                        for (int i = 0; i < near.Count; i++)
                        {
                            var z = near[i];
                            if (z != null && !z.Disposed && GameBridge.IsZombieType(z.GetType()) && GameBridge.IsEntityAlive(z))
                            {
                                zombieAdjacent = true;
                                break;
                            }
                        }
                    }
                    if (zombieAdjacent)
                    {
                        GameBridge.TrySetSyncedBuildingInfectionState(ent, targetInfected: true);
                        ScheduleHostBuildingInfectedBurst(ent);
                    }
                    break;
                }
            }
        }

        public static void ExecuteScheduledWorldSpawn(NetCommand netCmd)
        {
            EnsureMeta();
            if (netCmd == null || netCmd.ExecutorEntityIds == null || netCmd.ExecutorEntityIds.Length == 0)
                return;

            var game = DXGame.Current;
            if (game == null) return;

            var kind = (WorldSpawnKind)netCmd.MayorOptionIndex;
            ulong spawnerId = netCmd.ExecutorEntityIds[0];
            DXEntity spawner = spawnerId != 0UL ? game.GetEntityByID(spawnerId) : null;

            if (kind == WorldSpawnKind.BuildingInfectedBurst)
            {
                lock (_metaLock) { _scheduledBuildingBursts.Remove(spawnerId); }
            }

            if (spawner == null || spawner.Disposed)
                return;

            Point? activityCell = netCmd.BuildingCellArea.Width > 0
                ? (Point?)new Point(netCmd.BuildingCellArea.X, netCmd.BuildingCellArea.Y)
                : null;

            bool prevExec = IsExecutingScheduledSpawn;
            IsExecutingScheduledSpawn = true;
            LockstepClock.PushSpawnerGuidScopeByEntity(spawnerId);
            ulong rngScopeId = ((ulong)unchecked((uint)netCmd.CommandId) << 32) ^ spawnerId;
            LockstepClock.PushRngScope(rngScopeId, LockstepClock.RngDomainTag.EntityUpdate);
            try
            {
                switch (kind)
                {
                    case WorldSpawnKind.InfectionNestBatch:
                    {
                        if (_tInfectionNest == null || _mNestGenerateUnits == null || _mNestSpawnToScene == null)
                            break;
                        DXComponent nestComp = GameBridge.FindComponent(spawner, _tInfectionNest);
                        if (nestComp == null) break;

                        // Clear the 1000ms local timestamp guard so both Host (which pre-stamped at schedule time)
                        // and Client deterministically pass GenerateUnits at TargetSimTick.
                        try { _pNestLastGenTime?.SetValue(nestComp, int.MinValue / 4, null); }
                        catch { }

                        float factor = netCmd.GameSpeed > 0f ? netCmd.GameSpeed : 1.0f;
                        var generated = _mNestGenerateUnits.Invoke(nestComp, new object[] { factor }) as IList;
                        if (generated != null && generated.Count > 0)
                        {
                            bool spawnAttackCc = netCmd.TargetPausedState || GameBridge.HasTriggeredAllInfectedFinalSwarm();
                            _mNestSpawnToScene.Invoke(nestComp, new object[] { generated, spawnAttackCc, activityCell });
                            GameBridge.FlushStartFramePostMethods();
                            TotalExecutedWorldSpawns++;
                        }
                        break;
                    }

                    case WorldSpawnKind.InfectedHoleBatch:
                    {
                        if (_mHoleGenerateInfected == null || (_tInfectedHole != null && !_tInfectedHole.IsInstanceOfType(spawner)))
                            break;
                        try
                        {
                            if (_pHoleLastActivityCell != null)
                                _pHoleLastActivityCell.SetValue(spawner, activityCell, null);
                        }
                        catch { }
                        _mHoleGenerateInfected.Invoke(spawner, null);
                        GameBridge.FlushStartFramePostMethods();
                        TotalExecutedWorldSpawns++;
                        break;
                    }

                    case WorldSpawnKind.BuildingInfectedBurst:
                    {
                        if (GameBridge.IsCommandCenter(spawner))
                            break;

                        bool shouldDisposeBeingBuilt = netCmd.InstantBuild || GameBridge.IsBuildingBeingBuilt(spawner);

                        if (!shouldDisposeBeingBuilt && !GameBridge.IsBuildingInfected(spawner))
                            GameBridge.TrySetSyncedBuildingInfectionState(spawner, targetInfected: true);

                        // Match vanilla CInfected.OnUpdate ordering for BOTH completed and under-construction
                        // buildings: raise infected zombies FIRST (before Dispose), then dispose if IsBeingBuilt.
                        if (_mZxSpawnInfectedUnits != null)
                        {
                            byte ownerPid = CoopSessionManager.IsMultiFactionActive
                                ? FactionOwnershipTracker.GetOwner(spawner.ID)
                                : (byte)0;
                            bool pushedCtx = false;
                            if (ownerPid >= 1 && ownerPid <= 3 && FactionContextManager.IsInitialized)
                            {
                                FactionContextManager.PushContext(ownerPid);
                                pushedCtx = true;
                            }
                            try
                            {
                                _mZxSpawnInfectedUnits.Invoke(spawner, null);
                            }
                            finally
                            {
                                if (pushedCtx)
                                    FactionContextManager.PopContext();
                            }
                            GameBridge.FlushStartFramePostMethods();
                        }

                        if (shouldDisposeBeingBuilt && !spawner.Disposed)
                        {
                            spawner.Dispose();
                            GameBridge.FlushStartFramePostMethods();
                        }

                        if (CoopSessionManager.IsMultiFactionActive && FactionContextManager.IsInitialized)
                            FactionContextManager.RecalculateAllFactions();
                        TotalExecutedWorldSpawns++;
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[WorldSpawnScheduler] ExecuteScheduledWorldSpawn({kind}, id={spawnerId}) failed: {ex.Message}");
            }
            finally
            {
                LockstepClock.PopRngScope();
                LockstepClock.PopSpawnerGuidScope();
                IsExecutingScheduledSpawn = prevExec;
            }
        }

        // ====================================================================
        // Module 3: Planned-Tick Boss Intent & Melee-Engage Crowd-Barge Sync
        // ====================================================================

        public static void RecordBossTickSnapshot(int completedTick)
        {
            if (completedTick <= 0 || !IsInterceptActive)
                return;
            var game = DXGame.Current;
            if (game == null) return;

            Dictionary<ulong, BossTickSnapshot> snap;
            if (_bossTickHistory.TryGetValue(completedTick, out snap))
            {
                snap.Clear();
            }
            else
            {
                if (_bossTickHistoryOrder.Count >= BossTickHistCapacity)
                {
                    int oldTick = _bossTickHistoryOrder.Dequeue();
                    if (_bossTickHistory.TryGetValue(oldTick, out Dictionary<ulong, BossTickSnapshot> recycled))
                    {
                        _bossTickHistory.Remove(oldTick);
                        recycled.Clear();
                        snap = recycled;
                    }
                }
                if (snap == null)
                    snap = new Dictionary<ulong, BossTickSnapshot>(8);
                _bossTickHistoryOrder.Enqueue(completedTick);
                _bossTickHistory[completedTick] = snap;
            }

            RecordBossSnapshotType(game, GameBridge.TypeZombieGiant, snap);
            RecordBossSnapshotType(game, GameBridge.TypeZombieMutant, snap);
        }

        private static void RecordBossSnapshotType(DXGame game, Type bossType, Dictionary<ulong, BossTickSnapshot> snap)
        {
            if (bossType == null) return;
            IEnumerable<DXEntity> set;
            try { set = game.EntitiesOfType(bossType); }
            catch { return; }
            if (set == null) return;

            foreach (var b in set)
            {
                if (b == null || b.Disposed || (b.ID & 0x8000000000000000UL) != 0UL || !GameBridge.IsEntityAlive(b))
                    continue;
                GameBridge.GetZombieAggroSignature(b, out bool alerted);
                GameBridge.GetEntityCombatAndMoveTargets(b, out ulong tgtId, out _, out _);
                snap[b.ID] = new BossTickSnapshot
                {
                    Pos = new PointF(LockstepClock.QuantizeCoord(b.Position.X), LockstepClock.QuantizeCoord(b.Position.Y)),
                    Alerted = alerted,
                    TargetEntityId = tgtId
                };
            }
        }

        public static void PollAndScheduleHostBossIntents(int completedTick)
        {
            if (!IsInterceptActive || CoopSessionManager.Transport == null || !CoopSessionManager.Transport.IsHost)
                return;
            if (CoopSessionManager.Transport.ConnectedPeers == null || CoopSessionManager.Transport.ConnectedPeers.Count <= 1)
                return;

            var game = DXGame.Current;
            if (game == null) return;

            PollBossType(game, GameBridge.TypeZombieGiant, completedTick);
            PollBossType(game, GameBridge.TypeZombieMutant, completedTick);

            if ((completedTick & 63) == 0 && _hostBossStates.Count > 0)
            {
                _staleBossKeys.Clear();
                foreach (var kv in _hostBossStates)
                {
                    DXEntity e = game.GetEntityByID(kv.Key);
                    if (e == null || e.Disposed || !GameBridge.IsEntityAlive(e))
                        _staleBossKeys.Add(kv.Key);
                }
                for (int i = 0; i < _staleBossKeys.Count; i++)
                    _hostBossStates.Remove(_staleBossKeys[i]);
            }
        }

        private static void PollBossType(DXGame game, Type bossType, int completedTick)
        {
            if (bossType == null) return;
            IEnumerable<DXEntity> set;
            try { set = game.EntitiesOfType(bossType); }
            catch { return; }
            if (set == null) return;

            foreach (var b in set)
            {
                if (b == null || b.Disposed || (b.ID & 0x8000000000000000UL) != 0UL || !GameBridge.IsEntityAlive(b))
                    continue;

                GameBridge.GetZombieAggroSignature(b, out bool alerted);
                GameBridge.GetEntityCombatAndMoveTargets(b, out ulong tgtId, out float mx, out float my);

                if (!_hostBossStates.TryGetValue(b.ID, out TrackedBossIntentState st) || !st.Initialized)
                {
                    _hostBossStates[b.ID] = new TrackedBossIntentState
                    {
                        Initialized = true,
                        WasAlerted = alerted,
                        TargetEntityId = tgtId,
                        MoveDest = new PointF(mx, my),
                        InMeleeEngage = false,
                        MeleeTargetId = 0UL,
                        LastScheduledTick = -1000
                    };
                    if (!alerted)
                        continue;
                    st = _hostBossStates[b.ID];
                    st.WasAlerted = false; // Force initial wake sync if already alerted on first sighting
                }

                // 1. Check active melee engagement against player wall/structure/unit so a crowd-delayed
                //    Client Boss immediately barges to the exact wall-contact slot on TargetSimTick.
                bool nowInMelee = false;
                if (tgtId != 0UL)
                {
                    DXEntity tgt = game.GetEntityByID(tgtId);
                    if (tgt != null && !tgt.Disposed && GameBridge.IsPlayerEntity(tgt))
                    {
                        float dEdge = DistanceToEntityFootprintEdge(b.Position, tgt);
                        float reach = GameBridge.GetEntityAttackRangeApprox(b) + 1.15f;
                        if (dEdge <= reach)
                            nowInMelee = true;
                    }
                }

                if (nowInMelee && (!st.InMeleeEngage || st.MeleeTargetId != tgtId) && completedTick - st.LastScheduledTick >= 6)
                {
                    st.WasAlerted = true;
                    st.TargetEntityId = tgtId;
                    st.MoveDest = new PointF(mx, my);
                    st.InMeleeEngage = true;
                    st.MeleeTargetId = tgtId;
                    st.LastScheduledTick = completedTick;
                    _hostBossStates[b.ID] = st;

                    ScheduleBossIntentCommand(b, BossIntentMode.MeleeEngage, tgtId, mx, my, completedTick);
                    continue;
                }

                if (!nowInMelee && st.InMeleeEngage)
                {
                    st.InMeleeEngage = false;
                    st.MeleeTargetId = 0UL;
                }

                // 2. Check idle -> alerted wake-up or significant target / destination change
                bool wokeUp = alerted && !st.WasAlerted;
                bool targetChanged = alerted && tgtId != st.TargetEntityId && completedTick - st.LastScheduledTick >= 10;
                float mdx = float.IsNaN(mx) || float.IsNaN(st.MoveDest.X) ? 0f : (mx - st.MoveDest.X);
                float mdy = float.IsNaN(my) || float.IsNaN(st.MoveDest.Y) ? 0f : (my - st.MoveDest.Y);
                bool destChanged = alerted && tgtId == 0UL && !float.IsNaN(mx)
                    && (float.IsNaN(st.MoveDest.X) || (mdx * mdx + mdy * mdy >= 9.0f))
                    && completedTick - st.LastScheduledTick >= 15;

                st.WasAlerted = alerted;
                if (wokeUp || targetChanged || destChanged)
                {
                    st.TargetEntityId = tgtId;
                    st.MoveDest = new PointF(mx, my);
                    st.LastScheduledTick = completedTick;
                    _hostBossStates[b.ID] = st;

                    ScheduleBossIntentCommand(b, BossIntentMode.WakeOrRetarget, tgtId, mx, my, completedTick);
                }
                else
                {
                    _hostBossStates[b.ID] = st;
                }
            }
        }

        private static float DistanceToEntityFootprintEdge(PointF pt, DXEntity target)
        {
            Rectangle area = target.CellArea;
            if (area.Width > 0 && area.Height > 0)
            {
                float cx = Math.Max(area.Left, Math.Min(area.Right, pt.X));
                float cy = Math.Max(area.Top, Math.Min(area.Bottom, pt.Y));
                float dx = pt.X - cx;
                float dy = pt.Y - cy;
                return (float)Math.Sqrt(dx * dx + dy * dy);
            }
            float edx = pt.X - target.Position.X;
            float edy = pt.Y - target.Position.Y;
            return (float)Math.Sqrt(edx * edx + edy * edy);
        }

        private static void ScheduleBossIntentCommand(DXEntity boss, BossIntentMode mode, ulong targetEntityId, float moveX, float moveY, int captureTick)
        {
            float ox = LockstepClock.QuantizeCoord(boss.Position.X);
            float oy = LockstepClock.QuantizeCoord(boss.Position.Y);
            float tx = float.IsNaN(moveX) || float.IsInfinity(moveX) ? ox : LockstepClock.QuantizeCoord(moveX);
            float ty = float.IsNaN(moveY) || float.IsInfinity(moveY) ? oy : LockstepClock.QuantizeCoord(moveY);

            var cmd = new NetCommand
            {
                Type = NetCommandType.ScheduledBossIntent,
                PlayerId = 1,
                CommandId = captureTick,
                MayorOptionIndex = (byte)mode,
                ExecutorEntityIds = new[] { boss.ID },
                TargetOrigin = new PointF(ox, oy),
                TargetPosition = new PointF(tx, ty),
                TargetEntityId = targetEntityId
            };
            TotalScheduledBossIntents++;
            CoopSessionManager.DispatchHostSystemLockstepCommand(cmd);
        }

        public static void ExecuteScheduledBossIntent(NetCommand netCmd)
        {
            if (netCmd == null || netCmd.ExecutorEntityIds == null || netCmd.ExecutorEntityIds.Length == 0)
                return;

            var game = DXGame.Current;
            if (game == null) return;

            ulong bossId = netCmd.ExecutorEntityIds[0];
            DXEntity boss = bossId != 0UL ? game.GetEntityByID(bossId) : null;
            if (boss == null || boss.Disposed || !GameBridge.IsBossZombieType(boss.GetType()) || !GameBridge.IsEntityAlive(boss))
                return;

            var mode = (BossIntentMode)netCmd.MayorOptionIndex;
            bool isHost = CoopSessionManager.Transport != null && CoopSessionManager.Transport.IsHost;
            int captureTick = netCmd.CommandId;
            BossTickSnapshot clientAtCapture = default(BossTickSnapshot);
            bool hasCaptureHist = !isHost && captureTick > 0
                && _bossTickHistory.TryGetValue(captureTick, out Dictionary<ulong, BossTickSnapshot> tickSnap)
                && tickSnap != null
                && tickSnap.TryGetValue(bossId, out clientAtCapture);

            float maxSnap = mode == BossIntentMode.MeleeEngage ? MaxBossMeleeBargeCells : MaxBossWakeSnapCells;
            float minSnap = mode == BossIntentMode.MeleeEngage ? 0.18f : 0.35f;
            float histDx = 0f;
            float histDy = 0f;
            float histDist = 0f;
            if (hasCaptureHist && netCmd.TargetOrigin.X > 0.1f && netCmd.TargetOrigin.Y > 0.1f)
            {
                int nCellsHist = DXWorldGrid.NCells;
                float maxCoordHist = nCellsHist > 1 ? nCellsHist - 0.5f : 10000f;
                float hx = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoordHist, netCmd.TargetOrigin.X)));
                float hy = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoordHist, netCmd.TargetOrigin.Y)));
                histDx = hx - clientAtCapture.Pos.X;
                histDy = hy - clientAtCapture.Pos.Y;
                histDist = (float)Math.Sqrt(histDx * histDx + histDy * histDy);
            }

            // Host is the reference authority and must never rewind a Boss toward stale captureTick coords.
            if (isHost)
            {
                TotalExecutedBossIntents++;
                return;
            }

            // Compare Host's captureTick position against Client's historical position at the exact same captureTick
            // so normal lockstep motion between captureTick and execution tick never snaps Client backwards.
            if (hasCaptureHist && histDist >= minSnap && histDist <= maxSnap)
            {
                int nCells = DXWorldGrid.NCells;
                float maxCoord = nCells > 1 ? nCells - 0.5f : 10000f;
                float nx = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoord, boss.Position.X + histDx)));
                float ny = LockstepClock.QuantizeCoord(Math.Max(0.5f, Math.Min(maxCoord, boss.Position.Y + histDy)));

                Point prevCell = boss.Cell;
                var newPos = new PointF(nx, ny);
                boss.LastPosition = newPos;
                boss.Position = newPos;
                var body = boss.Body;
                if (body != null && body.Handle != IntPtr.Zero)
                {
                    body.LastPositionComputed = newPos;
                    body.PositionComputed = newPos;
                    body.PhysicPosition = newPos;
                }
                GameBridge.ResetZombieJumpAndVelocityAfterTeleport(boss);
                if (boss.Cell != prevCell)
                    GameBridge.RefreshEntityFogVisibility(boss);
                if (histDist <= MaxBossSmoothVisualGlideCells)
                    RenderVisualInterpolationPatch.RecordVisualSnapOffset(boss.ID, -histDx, -histDy, MaxBossSmoothVisualGlideCells);
            }

            GameBridge.GetZombieAggroSignature(boss, out bool curAlerted);
            bool needsTargetCatchup = !curAlerted
                || (hasCaptureHist && (histDist >= minSnap || !clientAtCapture.Alerted || clientAtCapture.TargetEntityId != netCmd.TargetEntityId));
            if (needsTargetCatchup)
            {
                GameBridge.TryAlignEntityCombatAndMoveTarget(
                    boss,
                    netCmd.TargetEntityId,
                    netCmd.TargetPosition.X,
                    netCmd.TargetPosition.Y,
                    alignMoveTarget: true,
                    onlyIfLocalIdle: false);
            }

            TotalExecutedBossIntents++;
        }
    }

    [HarmonyPatch]
    public static class Patch_CInfectionNest_OnUpdate_Scheduled
    {
        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CInfectionNest);
            return t != null ? AccessTools.DeclaredMethod(t, ObfuscatedSymbols.Method_CInfectionNest_OnUpdate, Type.EmptyTypes) : null;
        }

        [HarmonyPrefix]
        public static bool Prefix()
        {
            if (!WorldSpawnScheduler.IsInterceptActive || WorldSpawnScheduler.IsExecutingScheduledSpawn)
                return true;
            return CoopSessionManager.Transport.IsHost;
        }
    }

    [HarmonyPatch]
    public static class Patch_CInfectionNest_OnMessage_Scheduled
    {
        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CInfectionNest);
            return t != null ? AccessTools.DeclaredMethod(t, "OnMessage") : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(DXComponent __instance, object __0)
        {
            if (!WorldSpawnScheduler.IsInterceptActive || WorldSpawnScheduler.IsExecutingScheduledSpawn)
                return true;
            if (CoopSessionManager.Transport.IsHost)
                return true;

            if (__0 != null && string.Equals(__0.GetType().Name, "MsgEntityDamaged", StringComparison.Ordinal))
            {
                WorldSpawnScheduler.NotifyClientNestDamaged(__instance);
                return false;
            }
            return true;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo mHelper = AccessTools.Method(typeof(WorldSpawnScheduler), nameof(WorldSpawnScheduler.SortInfectionNestsEnumerable), new[] { typeof(object) });
            var list = new List<CodeInstruction>(instructions);
            if (mHelper == null)
                return list;

            int replaced = 0;
            for (int i = 0; i < list.Count; i++)
            {
                CodeInstruction ins = list[i];
                if ((ins.opcode == OpCodes.Callvirt || ins.opcode == OpCodes.Call)
                    && ins.operand is MethodInfo mi
                    && mi.DeclaringType == typeof(DXGame)
                    && string.Equals(mi.Name, nameof(DXGame.ComponentsOfType), StringComparison.Ordinal)
                    && mi.IsGenericMethod)
                {
                    Type retEnumType = mi.ReturnType;
                    list.Insert(i + 1, new CodeInstruction(OpCodes.Call, mHelper));
                    list.Insert(i + 2, new CodeInstruction(OpCodes.Castclass, retEnumType));
                    i += 2;
                    replaced++;
                }
            }

            if (replaced < 1)
                ModLogger.Warn($"[WorldSpawnScheduler] CInfectionNest.OnMessage expected >= 1 ComponentsOfType sort hook, got {replaced}.");
            else
                ModLogger.Info($"[WorldSpawnScheduler] Transpiled CInfectionNest.OnMessage chain nests sort (hooks={replaced}).");

            return list;
        }
    }

    [HarmonyPatch]
    public static class Patch_CInfectionNest_GenerateUnits_Scheduled
    {
        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CInfectionNest);
            return t != null ? AccessTools.DeclaredMethod(t, ObfuscatedSymbols.Method_CInfectionNest_GenerateUnits, new[] { typeof(float) }) : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(DXComponent __instance, float __0, ref object __result)
        {
            if (!WorldSpawnScheduler.IsInterceptActive || WorldSpawnScheduler.IsExecutingScheduledSpawn)
                return true;
            if (!CoopSessionManager.Transport.IsHost)
            {
                __result = WorldSpawnScheduler.GetEmptyZombieList();
                return false;
            }
            return WorldSpawnScheduler.InterceptHostNestGenerateUnits(__instance, __0, ref __result);
        }
    }

    [HarmonyPatch]
    public static class Patch_CInfectionNest_SpawnToScene_Scheduled
    {
        public static MethodBase TargetMethod() => WorldSpawnScheduler.ResolveInfectionNestSpawnToSceneMethod();

        [HarmonyPrefix]
        public static bool Prefix(DXComponent __instance, IList __0, bool __1, Point? __2)
        {
            if (!WorldSpawnScheduler.IsInterceptActive || WorldSpawnScheduler.IsExecutingScheduledSpawn)
                return true;
            if (CoopSessionManager.Transport.IsHost && WorldSpawnScheduler.ShouldScheduleHostNestSpawnToScene(__instance, __0))
                WorldSpawnScheduler.ScheduleHostNestBatch(__instance, __1, __2);
            return false;
        }
    }

    [HarmonyPatch]
    public static class Patch_InfectedHole_GenerateInfected_Scheduled
    {
        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.GameAssembly?.GetType("ZX.Entities.InfectedHole");
            return t != null ? AccessTools.DeclaredMethod(t, ObfuscatedSymbols.Method_InfectedHole_GenerateInfected, Type.EmptyTypes) : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(DXEntity __instance)
        {
            if (!WorldSpawnScheduler.IsInterceptActive || WorldSpawnScheduler.IsExecutingScheduledSpawn)
                return true;
            if (CoopSessionManager.Transport.IsHost)
                WorldSpawnScheduler.ScheduleHostInfectedHoleBatch(__instance);
            return false;
        }
    }

    [HarmonyPatch]
    public static class Patch_ZXEntity_SpawnInfectedUnits_Scheduled
    {
        public static MethodBase TargetMethod()
        {
            Type t = GameBridge.TypeZXEntity ?? GameBridge.GameAssembly?.GetType("ZX.Entities.ZXEntity");
            return t != null ? AccessTools.DeclaredMethod(t, ObfuscatedSymbols.Method_ZXEntity_SpawnInfectedUnits, Type.EmptyTypes) : null;
        }

        [HarmonyPrefix]
        public static bool Prefix(DXEntity __instance)
        {
            if (!WorldSpawnScheduler.IsInterceptActive || WorldSpawnScheduler.IsExecutingScheduledSpawn)
                return true;
            if (__instance == null || __instance.Disposed || GameBridge.IsCommandCenter(__instance))
                return true;

            // Vanilla CInfected.OnUpdate calls building.SpawnInfectedUnits() and then immediately
            // calls Entity.Dispose() when building.IsBeingBuilt is true. Defer that immediate Dispose
            // until the lockstep ScheduledWorldSpawn tick executes so both Host and Client still have
            // the live building available to raise identical infected zombies before disposal.
            if (GameBridge.IsBuildingBeingBuilt(__instance))
                WorldSpawnScheduler.ArmImmediateBeingBuiltDisposeSuppression(__instance.ID, DXGame.Current?.IAIterationInt ?? 0);

            if (CoopSessionManager.Transport.IsHost)
                WorldSpawnScheduler.ScheduleHostBuildingInfectedBurst(__instance);
            else
                WorldSpawnScheduler.NotifyClientBuildingInfectedCandidate(__instance);
            return false;
        }
    }

    [HarmonyPatch(typeof(DXEntity), "Dispose", new Type[0])]
    public static class Patch_DXEntity_DeferInfectedBeingBuiltDispose
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool Prefix(DXEntity __instance)
        {
            if (__instance == null || __instance.Disposed || LockstepClock.LoadingLevel)
                return true;
            if (WorldSpawnScheduler.TryConsumeImmediateBeingBuiltDisposeSuppression(__instance, DXGame.Current?.IAIterationInt ?? 0))
                return false;
            return true;
        }
    }

    [HarmonyPatch]
    public static class Patch_ZXEntity_NoiseGate_Scheduled
    {
        public static MethodBase TargetMethod() => WorldSpawnScheduler.ResolveGetNoiseActivityCellMethod();

        [HarmonyPrefix]
        public static bool Prefix(DXEntity __instance, ref Point? __result)
        {
            if (!WorldSpawnScheduler.IsInterceptActive || __instance == null)
                return true;
            if (CoopSessionManager.Transport.IsHost)
                return true;

            // Bosses (ZombieGiant / ZombieMutant) must evaluate DetectCellWithActivity() identically on
            // Host and Client so scoped RNG draws, CellActivity targets, and noise reactions stay in lockstep.
            // Suppressing it only on Client causes immediate behaviour/position divergence while unalerted.
            if (string.Equals(__instance.GetType().Name, "InfectedHole", StringComparison.Ordinal))
            {
                __result = null;
                return false;
            }
            return true;
        }
    }
}
