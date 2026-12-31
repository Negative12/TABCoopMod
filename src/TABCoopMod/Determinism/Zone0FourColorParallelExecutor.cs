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
using TABCoopMod.Testing;

namespace TABCoopMod.Determinism
{
    /// <summary>
    /// Tier-2A: 4-Color (24x24 Super-Tile) spatial parallel executor with LPT dynamic work-stealing
    /// and canonical OrderKey = (Color, TileId, SlotIdx, LocalSeq) deferred global commit.
    ///
    /// Executes alive standard melee Zone-0 / NoiseField / approaching / attacking zombies in parallel
    /// across SimWorkerPool.Shared while intercepting global side effects (ZXCommand.Execute,
    /// ZXCommand.PerformEffect, DXWorldGrid.FindPathConcurrent*) into per-tile buffers and committing
    /// them strictly in canonical ascending TileId -> SlotIdx -> LocalSeq order on the simulation thread.
    /// </summary>
    internal static class Zone0FourColorParallelExecutor
    {
        public const int SuperTileSize = 24;
        public const int GridMaxCells = 512;
        public const int TilesPerRow = (GridMaxCells + SuperTileSize - 1) / SuperTileSize; // 22
        public const int TotalTiles = TilesPerRow * TilesPerRow; // 484

        internal enum DeferredOpKind : byte
        {
            ExecuteCommand = 1,
            PerformEffect = 2,
            FindPathConcurrent = 3,
            AddExpectedDamage = 4,
            PostMethodInvoke = 5,
            FallbackSlot = 6
        }

        internal struct DeferredZone0Op
        {
            public DeferredOpKind Kind;
            public object Command;
            public object Executor;
            public object Target;

            public DXWorldGrid.PathFindingRequest PathRequest;
            public int CellSize;
            public Point P1;
            public Point P2;
            public uint Mask;
            public bool NearPath;
            public DXWorldGrid.PathFindingRequest.OnPathFoundDelegate OnPathFound;
            public object UserData;
            public int? MaxNodes;

            public int Damage;
            public bool ApplyArmor;
            public DXPostMethodManager PostManager;
            public Action PostAction;
            public int FallbackSlotIdx;
        }

        [ThreadStatic]
        internal static bool IsInZone0Worker;

        [ThreadStatic]
        internal static int ActiveTileId;

        private static readonly List<int>[] _tileSlots = CreateTileSlotArrays();
        private static readonly List<DeferredZone0Op>[] _tileOps = CreateTileOpArrays();
        private static readonly List<int>[] _colorCommitTiles =
        {
            new List<int>(128), new List<int>(128), new List<int>(128), new List<int>(128)
        };
        private static readonly List<int>[] _colorLptTiles =
        {
            new List<int>(128), new List<int>(128), new List<int>(128), new List<int>(128)
        };
        private static readonly byte[] _tileEnqueued = new byte[TotalTiles];
        private static readonly int[] _touchedTiles = new int[TotalTiles];
        private static int _touchedTileCount;

        // Per-tile swarm presence stamping (merged deterministically after 4-color execution)
        private static readonly List<int>[] _tileSwarmTiles = CreateTileSlotArrays();

        // Compiled fast invokers for ZXCommand.Execute / PerformEffect & CLife.AddExpectedDamage
        // (avoids MethodAccessException on internal types).
        private static bool _cmdInvokersInit;
        private static Action<object, object, object> _fastInvokeExecute;
        private static Action<object, object, object> _fastInvokePerformEffect;
        private static Func<object, int, bool, bool> _fastInvokeAddExpectedDamage;
        private static Func<object, bool> _fastLifeIsAlive;
        private static MethodInfo _mCmdExecute;
        private static MethodInfo _mCmdPerformEffect;
        private static MethodInfo _mLifeAddExpectedDamage;

        // T2-A fine-grained telemetry
        internal static double DiagZone0FourColorMs;
        internal static double DiagZone0CommitMs;
        internal static int DiagZone0Count;
        internal static int DiagZone0DeferredCmds;
        internal static int DiagZone0DeferredPaths;

        private static List<int>[] CreateTileSlotArrays()
        {
            var arr = new List<int>[TotalTiles];
            for (int i = 0; i < TotalTiles; i++)
                arr[i] = new List<int>(32);
            return arr;
        }

        private static List<DeferredZone0Op>[] CreateTileOpArrays()
        {
            var arr = new List<DeferredZone0Op>[TotalTiles];
            for (int i = 0; i < TotalTiles; i++)
                arr[i] = new List<DeferredZone0Op>(16);
            return arr;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ComputeSuperTileId(int cellX, int cellY, out int color)
        {
            int cx = cellX < 0 ? 0 : (cellX >= GridMaxCells ? GridMaxCells - 1 : cellX);
            int cy = cellY < 0 ? 0 : (cellY >= GridMaxCells ? GridMaxCells - 1 : cellY);
            int tx = cx / SuperTileSize;
            int ty = cy / SuperTileSize;
            color = ((ty & 1) << 1) | (tx & 1);
            return ty * TilesPerRow + tx;
        }

        private static void EnsureCommandInvokers()
        {
            if (_cmdInvokersInit) return;
            _cmdInvokersInit = true;
            try
            {
                Type tCmd = GameBridge.TypeZXCommand ?? GameBridge.GameAssembly?.GetType("ZX.Commands.ZXCommand");
                Type tEnt = GameBridge.TypeZXEntity ?? GameBridge.GameAssembly?.GetType("ZX.Entities.ZXEntity");
                Type tTgt = GameBridge.TypeZXCommandTarget ?? GameBridge.GameAssembly?.GetType("ZX.Commands.ZXCommandTarget");
                if (tCmd == null || tEnt == null || tTgt == null) return;

                _mCmdExecute = AccessTools.Method(tCmd, ObfuscatedSymbols.Method_ZXCommand_Execute, new[] { tEnt, tTgt });
                _mCmdPerformEffect = AccessTools.Method(tCmd, ObfuscatedSymbols.Method_ZXCommand_PerformEffect, new[] { tEnt, tTgt });

                if (_mCmdExecute != null)
                    _fastInvokeExecute = CompileCommandInvoker("TABCoop_Zone0_ExecCmd", tCmd, tEnt, tTgt, _mCmdExecute);
                if (_mCmdPerformEffect != null)
                    _fastInvokePerformEffect = CompileCommandInvoker("TABCoop_Zone0_PerformEffect", tCmd, tEnt, tTgt, _mCmdPerformEffect);

                Type tLife = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CLife);
                if (tLife != null)
                {
                    _mLifeAddExpectedDamage = AccessTools.Method(tLife, ObfuscatedSymbols.Method_CLife_ApplyDamage2Arg, new[] { typeof(int), typeof(bool) });
                    if (_mLifeAddExpectedDamage != null)
                    {
                        var dmDmg = new DynamicMethod("TABCoop_Zone0_AddExpDmg", typeof(bool),
                            new[] { typeof(object), typeof(int), typeof(bool) },
                            typeof(Zone0FourColorParallelExecutor).Module, skipVisibility: true);
                        var ilD = dmDmg.GetILGenerator();
                        ilD.Emit(OpCodes.Ldarg_0);
                        ilD.Emit(OpCodes.Castclass, tLife);
                        ilD.Emit(OpCodes.Ldarg_1);
                        ilD.Emit(OpCodes.Ldarg_2);
                        ilD.Emit(_mLifeAddExpectedDamage.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, _mLifeAddExpectedDamage);
                        ilD.Emit(OpCodes.Ret);
                        _fastInvokeAddExpectedDamage = (Func<object, int, bool, bool>)dmDmg.CreateDelegate(typeof(Func<object, int, bool, bool>));
                    }

                    var mIsAlive = tLife.GetProperty("IsAlive", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetGetMethod(true);
                    if (mIsAlive != null)
                    {
                        var dmAlive = new DynamicMethod("TABCoop_Zone0_LifeIsAlive", typeof(bool),
                            new[] { typeof(object) },
                            typeof(Zone0FourColorParallelExecutor).Module, skipVisibility: true);
                        var ilA = dmAlive.GetILGenerator();
                        ilA.Emit(OpCodes.Ldarg_0);
                        ilA.Emit(OpCodes.Castclass, tLife);
                        ilA.Emit(OpCodes.Callvirt, mIsAlive);
                        ilA.Emit(OpCodes.Ret);
                        _fastLifeIsAlive = (Func<object, bool>)dmAlive.CreateDelegate(typeof(Func<object, bool>));
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[Zone0-4Color] Command invoker compile failed (using reflection): {ex.Message}");
            }
            CMovableImmediatePathConsumePatch.PrewarmFastDelegates();
            Patches.Patch_ZXBehaviour_RoamingMultiBaseClamp.PrewarmFastDelegate();
        }

        private static Action<object, object, object> CompileCommandInvoker(
            string name, Type tCmd, Type tEnt, Type tTgt, MethodInfo method)
        {
            var dm = new DynamicMethod(name, typeof(void), new[] { typeof(object), typeof(object), typeof(object) },
                typeof(Zone0FourColorParallelExecutor).Module, skipVisibility: true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, tCmd);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Castclass, tEnt);
            il.Emit(OpCodes.Ldarg_2);
            if (tTgt.IsValueType)
                il.Emit(OpCodes.Unbox_Any, tTgt);
            else
                il.Emit(OpCodes.Castclass, tTgt);
            il.Emit(method.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, method);
            il.Emit(OpCodes.Ret);
            return (Action<object, object, object>)dm.CreateDelegate(typeof(Action<object, object, object>));
        }

        internal static void ResetDiagCounters()
        {
            DiagZone0FourColorMs = 0.0;
            DiagZone0CommitMs = 0.0;
            DiagZone0Count = 0;
            DiagZone0DeferredCmds = 0;
            DiagZone0DeferredPaths = 0;
        }

        internal static void Reset()
        {
            for (int i = 0; i < _touchedTileCount; i++)
            {
                int tid = _touchedTiles[i];
                _tileSlots[tid].Clear();
                _tileOps[tid].Clear();
                _tileSwarmTiles[tid].Clear();
                _tileEnqueued[tid] = 0;
            }
            _touchedTileCount = 0;
            for (int c = 0; c < 4; c++)
            {
                _colorCommitTiles[c].Clear();
                _colorLptTiles[c].Clear();
            }
            ResetDiagCounters();
        }

        internal static void BeginTickBatch()
        {
            for (int i = 0; i < _touchedTileCount; i++)
            {
                int tid = _touchedTiles[i];
                _tileSlots[tid].Clear();
                _tileOps[tid].Clear();
                _tileSwarmTiles[tid].Clear();
                _tileEnqueued[tid] = 0;
            }
            _touchedTileCount = 0;
            for (int c = 0; c < 4; c++)
            {
                _colorCommitTiles[c].Clear();
                _colorLptTiles[c].Clear();
            }
        }

        /// <summary>
        /// Enqueues a Zone-0 zombie activeList slot into its 24x24 Super-Tile.
        /// Must be called in canonical ascending slot order so every tile's slot list is pre-sorted.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void EnqueueSlot(int slotIdx, int cellX, int cellY)
        {
            int tid = ComputeSuperTileId(cellX, cellY, out int color);
            if (_tileEnqueued[tid] == 0)
            {
                _tileEnqueued[tid] = 1;
                _touchedTiles[_touchedTileCount++] = tid;
                _colorCommitTiles[color].Add(tid);
            }
            _tileSlots[tid].Add(slotIdx);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void RecordSwarmPresenceTile(int lodTileIdx)
        {
            int tid = ActiveTileId;
            if ((uint)tid < TotalTiles)
                _tileSwarmTiles[tid].Add(lodTileIdx);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void RecordDeferredCommand(DeferredOpKind kind, object cmd, object executor, object target)
        {
            int tid = ActiveTileId;
            if ((uint)tid >= TotalTiles) return;
            _tileOps[tid].Add(new DeferredZone0Op
            {
                Kind = kind,
                Command = cmd,
                Executor = executor,
                Target = target
            });
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void RecordDeferredFindPath(
            DXWorldGrid.PathFindingRequest req,
            int cellSize,
            Point p1,
            Point p2,
            uint mask,
            bool nearPath,
            DXWorldGrid.PathFindingRequest.OnPathFoundDelegate onPathFound,
            object userData,
            int? maxNodes)
        {
            int tid = ActiveTileId;
            if ((uint)tid >= TotalTiles) return;
            _tileOps[tid].Add(new DeferredZone0Op
            {
                Kind = DeferredOpKind.FindPathConcurrent,
                PathRequest = req,
                CellSize = cellSize,
                P1 = p1,
                P2 = p2,
                Mask = mask,
                NearPath = nearPath,
                OnPathFound = onPathFound,
                UserData = userData,
                MaxNodes = maxNodes
            });
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryDeferAddExpectedDamage(object targetLife, int damage, bool applyArmor)
        {
            if (targetLife == null || damage == 0 || (!applyArmor && damage <= 0))
                return false;
            if (_fastLifeIsAlive != null && !_fastLifeIsAlive(targetLife))
                return false;
            int tid = ActiveTileId;
            if ((uint)tid >= TotalTiles) return false;
            _tileOps[tid].Add(new DeferredZone0Op
            {
                Kind = DeferredOpKind.AddExpectedDamage,
                Command = targetLife,
                Damage = damage,
                ApplyArmor = applyArmor
            });
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void RecordDeferredPostMethod(DXPostMethodManager manager, Action wrappedAction)
        {
            if (manager == null || wrappedAction == null) return;
            int tid = ActiveTileId;
            if ((uint)tid >= TotalTiles) return;
            _tileOps[tid].Add(new DeferredZone0Op
            {
                Kind = DeferredOpKind.PostMethodInvoke,
                PostManager = manager,
                PostAction = wrappedAction
            });
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void RecordDeferredFallbackSlot(int slotIdx)
        {
            int tid = ActiveTileId;
            if ((uint)tid >= TotalTiles) return;
            _tileOps[tid].Add(new DeferredZone0Op
            {
                Kind = DeferredOpKind.FallbackSlot,
                FallbackSlotIdx = slotIdx
            });
        }

        /// <summary>
        /// Executes all enqueued Zone-0 Super-Tiles in 4 deterministic color waves:
        /// within each color, tiles run via LPT dynamic work-stealing across SimWorkerPool.Shared,
        /// then deferred global side effects commit serially in canonical ascending TileId order.
        /// Bit-exact across W=1, 2, 4, 6, 8.
        /// </summary>
        internal static void ExecuteFourColorWaves(
            int workerCount,
            int totalEnqueuedCount,
            bool perfActive,
            int simTick,
            Action<int> executeSlotCallback,
            Action<int> mergeSwarmTileCallback,
            Action<int> fallbackSlotCallback = null)
        {
            if (totalEnqueuedCount <= 0 || _touchedTileCount <= 0)
            {
                if (perfActive)
                {
                    DiagZone0Count = 0;
                    DiagZone0DeferredCmds = 0;
                    DiagZone0DeferredPaths = 0;
                }
                return;
            }

            EnsureCommandInvokers();

            long totalParTicks = 0L;
            long totalCommitTicks = 0L;
            int committedCmds = 0;
            int committedPaths = 0;

            for (int color = 0; color < 4; color++)
            {
                List<int> commitTiles = _colorCommitTiles[color];
                int tileCnt = commitTiles.Count;
                if (tileCnt == 0) continue;

                // Canonical ascending TileId order for commit
                if (tileCnt > 1)
                    commitTiles.Sort();

                int activeWorkers = workerCount > 1 && totalEnqueuedCount >= 32
                    ? Math.Min(workerCount, tileCnt)
                    : 1;

                long tPar0 = perfActive ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;

                if (activeWorkers <= 1)
                {
                    if (DXWorldGrid.NCells > 0)
                        DXWorldGrid.EntitiesAtCell(-1, -1);
                    LockstepClock.IsParallelLogicSubWorker = true;
                    IsInZone0Worker = true;
                    try
                    {
                        for (int ti = 0; ti < tileCnt; ti++)
                        {
                            int tid = commitTiles[ti];
                            ActiveTileId = tid;
                            List<int> slots = _tileSlots[tid];
                            int sCnt = slots.Count;
                            for (int k = 0; k < sCnt; k++)
                                executeSlotCallback(slots[k]);
                        }
                    }
                    finally
                    {
                        ActiveTileId = -1;
                        IsInZone0Worker = false;
                        LockstepClock.IsParallelLogicSubWorker = false;
                    }
                }
                else
                {
                    // Build descending-weight LPT execution order for near-linear multi-core balance;
                    // determinism is 100% preserved because commit ALWAYS follows ascending commitTiles!
                    List<int> lptTiles = _colorLptTiles[color];
                    lptTiles.Clear();
                    for (int ti = 0; ti < tileCnt; ti++)
                        lptTiles.Add(commitTiles[ti]);
                    if (tileCnt > 1)
                        lptTiles.Sort((a, b) =>
                        {
                            int cmp = _tileSlots[b].Count.CompareTo(_tileSlots[a].Count);
                            return cmp != 0 ? cmp : a.CompareTo(b);
                        });

                    int nextIdx = -1;
                    SimWorkerPool.Shared.Run(activeWorkers, _ =>
                    {
                        // Ensure [ThreadStatic] DXWorldGrid._CurrentEntitiesAtCellList is initialized on this worker.
                        if (DXWorldGrid.NCells > 0)
                            DXWorldGrid.EntitiesAtCell(-1, -1);
                        LockstepClock.IsParallelLogicSubWorker = true;
                        IsInZone0Worker = true;
                        try
                        {
                            while (true)
                            {
                                int idx = Interlocked.Increment(ref nextIdx);
                                if (idx >= tileCnt) break;
                                int tid = lptTiles[idx];
                                ActiveTileId = tid;
                                List<int> slots = _tileSlots[tid];
                                int sCnt = slots.Count;
                                for (int k = 0; k < sCnt; k++)
                                    executeSlotCallback(slots[k]);
                            }
                        }
                        finally
                        {
                            ActiveTileId = -1;
                            IsInZone0Worker = false;
                            LockstepClock.IsParallelLogicSubWorker = false;
                        }
                    });
                }

                long tCom0 = perfActive ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
                if (perfActive) totalParTicks += (tCom0 - tPar0);

                // Canonical OrderKey Commit: ascending TileId -> ascending SlotIdx -> ascending LocalSeq.
                // Enable MarkEntityPreSlotDirty during serial commits so any entity damaged or killed in
                // Color c marks later colors / Phase B slots as PreAct_Fallback; set AmbientUpdatingEntityId
                // around Execute/PerformEffect so causal GUID buckets match sequential execution.
                bool anyCommittedThisColor = false;
                ZombieSimulationLodManager.SetPreSlotLoopActive(simTick);
                try
                {
                    for (int ti = 0; ti < tileCnt; ti++)
                    {
                        int tid = commitTiles[ti];

                        if (mergeSwarmTileCallback != null)
                        {
                            List<int> swarmList = _tileSwarmTiles[tid];
                            int swCnt = swarmList.Count;
                            for (int s = 0; s < swCnt; s++)
                                mergeSwarmTileCallback(swarmList[s]);
                            swarmList.Clear();
                        }

                        List<DeferredZone0Op> ops = _tileOps[tid];
                        int opCnt = ops.Count;
                        for (int k = 0; k < opCnt; k++)
                        {
                            DeferredZone0Op op = ops[k];
                            if (op.Kind == DeferredOpKind.ExecuteCommand)
                            {
                                committedCmds++;
                                anyCommittedThisColor = true;
                                if (op.Executor is DXEntity ex && !ex.Disposed)
                                {
                                    ulong prevAmb = LockstepClock.AmbientUpdatingEntityId;
                                    LockstepClock.AmbientUpdatingEntityId = ex.ID;
                                    try
                                    {
                                        if (_fastInvokeExecute != null)
                                            _fastInvokeExecute(op.Command, op.Executor, op.Target);
                                        else
                                            _mCmdExecute?.Invoke(op.Command, new[] { op.Executor, op.Target });
                                    }
                                    finally
                                    {
                                        LockstepClock.AmbientUpdatingEntityId = prevAmb;
                                    }
                                }
                            }
                            else if (op.Kind == DeferredOpKind.PerformEffect)
                            {
                                committedCmds++;
                                anyCommittedThisColor = true;
                                if (op.Executor is DXEntity ex && !ex.Disposed)
                                {
                                    ulong prevAmb = LockstepClock.AmbientUpdatingEntityId;
                                    LockstepClock.AmbientUpdatingEntityId = ex.ID;
                                    try
                                    {
                                        if (_fastInvokePerformEffect != null)
                                            _fastInvokePerformEffect(op.Command, op.Executor, op.Target);
                                        else
                                            _mCmdPerformEffect?.Invoke(op.Command, new[] { op.Executor, op.Target });
                                    }
                                    finally
                                    {
                                        LockstepClock.AmbientUpdatingEntityId = prevAmb;
                                    }
                                }
                            }
                            else if (op.Kind == DeferredOpKind.FindPathConcurrent)
                            {
                                committedPaths++;
                                anyCommittedThisColor = true;
                                DeterministicPathfindingPatch.ExecuteDeferredSyncPathfinding(
                                    op.PathRequest,
                                    op.CellSize,
                                    op.P1,
                                    op.P2,
                                    op.Mask,
                                    op.NearPath,
                                    op.OnPathFound,
                                    op.UserData,
                                    op.MaxNodes);
                            }
                            else if (op.Kind == DeferredOpKind.AddExpectedDamage)
                            {
                                anyCommittedThisColor = true;
                                if (op.Command != null)
                                {
                                    if (_fastInvokeAddExpectedDamage != null)
                                        _fastInvokeAddExpectedDamage(op.Command, op.Damage, op.ApplyArmor);
                                    else
                                        _mLifeAddExpectedDamage?.Invoke(op.Command, new object[] { op.Damage, op.ApplyArmor });
                                }
                            }
                            else if (op.Kind == DeferredOpKind.PostMethodInvoke)
                            {
                                anyCommittedThisColor = true;
                                PostMethodInvokeContextPatch.EnqueueWrappedOnSimThread(op.PostManager, op.PostAction);
                            }
                            else if (op.Kind == DeferredOpKind.FallbackSlot)
                            {
                                anyCommittedThisColor = true;
                                fallbackSlotCallback?.Invoke(op.FallbackSlotIdx);
                            }
                        }
                        ops.Clear();
                    }
                }
                finally
                {
                    ZombieSimulationLodManager.SetPreSlotLoopActive(-1);
                }

                // Refresh deterministic physics query structures between colors if any commit ran.
                if (anyCommittedThisColor && color < 3 && DeterministicPhysics.DeterministicPhysicsWorld.IsActive)
                    DeterministicPhysics.DeterministicPhysicsWorld.PrepareForParallelQueries();

                if (perfActive)
                    totalCommitTicks += (System.Diagnostics.Stopwatch.GetTimestamp() - tCom0);
            }

            if (perfActive)
            {
                double toMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                double pMs = totalParTicks * toMs;
                double cMs = totalCommitTicks * toMs;
                DiagZone0FourColorMs = DiagZone0FourColorMs <= 0.0 ? pMs : DiagZone0FourColorMs * 0.85 + pMs * 0.15;
                DiagZone0CommitMs = DiagZone0CommitMs <= 0.0 ? cMs : DiagZone0CommitMs * 0.85 + cMs * 0.15;
                DiagZone0Count = totalEnqueuedCount;
                DiagZone0DeferredCmds = committedCmds;
                DiagZone0DeferredPaths = committedPaths;
            }
        }
    }

    /// <summary>
    /// Captures ZXCommand.Execute (#=zfmgzkuw=) during Zone-0 4-Color parallel waves into the
    /// active Super-Tile's OrderKey buffer for deterministic serial commit at the color barrier.
    /// Zero overhead outside Zone-0 parallel workers (single [ThreadStatic] bool check).
    /// </summary>
    [HarmonyPatch]
    public static class Zone0DeferredCommandExecutePatch
    {
        public static MethodBase TargetMethod()
        {
            Type tCmd = GameBridge.TypeZXCommand ?? GameBridge.GameAssembly?.GetType("ZX.Commands.ZXCommand");
            Type tEnt = GameBridge.TypeZXEntity ?? GameBridge.GameAssembly?.GetType("ZX.Entities.ZXEntity");
            Type tTgt = GameBridge.TypeZXCommandTarget ?? GameBridge.GameAssembly?.GetType("ZX.Commands.ZXCommandTarget");
            if (tCmd == null || tEnt == null || tTgt == null) return null;
            return AccessTools.Method(tCmd, ObfuscatedSymbols.Method_ZXCommand_Execute, new[] { tEnt, tTgt });
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool Prefix(object __instance, object __0, object __1)
        {
            if (!Zone0FourColorParallelExecutor.IsInZone0Worker)
                return true;

            Zone0FourColorParallelExecutor.RecordDeferredCommand(
                Zone0FourColorParallelExecutor.DeferredOpKind.ExecuteCommand,
                __instance,
                __0,
                __1);
            return false;
        }
    }

    /// <summary>
    /// Captures ZXCommand.PerformEffect (#=zPZOGjUTtkdy$) during Zone-0 4-Color parallel waves into
    /// the active Super-Tile's OrderKey buffer so damage, projectiles, alerts, and faction ledgers
    /// commit serially in canonical (Color, TileId, SlotIdx, LocalSeq) order.
    /// </summary>
    [HarmonyPatch]
    public static class Zone0DeferredCommandPerformEffectPatch
    {
        public static MethodBase TargetMethod()
        {
            Type tCmd = GameBridge.TypeZXCommand ?? GameBridge.GameAssembly?.GetType("ZX.Commands.ZXCommand");
            Type tEnt = GameBridge.TypeZXEntity ?? GameBridge.GameAssembly?.GetType("ZX.Entities.ZXEntity");
            Type tTgt = GameBridge.TypeZXCommandTarget ?? GameBridge.GameAssembly?.GetType("ZX.Commands.ZXCommandTarget");
            if (tCmd == null || tEnt == null || tTgt == null) return null;
            return AccessTools.Method(tCmd, ObfuscatedSymbols.Method_ZXCommand_PerformEffect, new[] { tEnt, tTgt });
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool Prefix(object __instance, object __0, object __1)
        {
            if (!Zone0FourColorParallelExecutor.IsInZone0Worker)
                return true;

            Zone0FourColorParallelExecutor.RecordDeferredCommand(
                Zone0FourColorParallelExecutor.DeferredOpKind.PerformEffect,
                __instance,
                __0,
                __1);
            return false;
        }
    }

    /// <summary>
    /// Captures CLife.AddExpectedDamage (#=zi4nTn5pLODUq(int, bool)) during Zone-0 4-Color parallel
    /// waves so target overkill/regen timers never mutate concurrently before the color barrier commit.
    /// </summary>
    [HarmonyPatch]
    public static class Zone0DeferredAddExpectedDamagePatch
    {
        public static MethodBase TargetMethod()
        {
            Type tLife = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_CLife);
            if (tLife == null) return null;
            return AccessTools.Method(tLife, ObfuscatedSymbols.Method_CLife_ApplyDamage2Arg, new[] { typeof(int), typeof(bool) });
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool Prefix(object __instance, int __0, bool __1, ref bool __result)
        {
            if (!Zone0FourColorParallelExecutor.IsInZone0Worker)
                return true;

            __result = Zone0FourColorParallelExecutor.TryDeferAddExpectedDamage(__instance, __0, __1);
            return false;
        }
    }
}
