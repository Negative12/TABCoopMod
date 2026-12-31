using System;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace TABCoopMod.Determinism
{
    /// <summary>
    /// Reusable, low-latency persistent worker pool for deterministic simulation stages
    /// (perception precomputation, LOD/S4 parallel logic, physFor1/physFor2, M6 crowd, pathfinding).
    /// Isolates simulation threads from CLR ThreadPool contention caused by DXScene.RenderObject
    /// while sleeping at 0% CPU between ticks using a lock-free Dekker wake protocol.
    /// </summary>
    internal sealed class SimWorkerPool : IDisposable
    {
        public const int MaxWorkers = 8;

        public static SimWorkerPool Shared { get; } = new SimWorkerPool("TABCoop-SimW-");

        [ThreadStatic]
        private static bool _inPoolExecution;

        private readonly string _namePrefix;
        private readonly object _lifecycleLock = new object();
        private readonly object _runLock = new object();
        private readonly Thread[] _threads = new Thread[MaxWorkers];
        private readonly ManualResetEventSlim[] _workerWakes = new ManualResetEventSlim[MaxWorkers];

        // Per-worker padded epoch counters (stride 16 = 64 bytes/slot, zero false sharing).
        // Run(w, action) ONLY increments slots 1..w-1 and waits for all w-1 workers before returning,
        // eliminating torn (_epoch, _activeWorkers) dispatch and premature barrier release when w varies.
        private const int EpochStride = 16;
        private readonly int[] _workerEpochs = new int[MaxWorkers * EpochStride];

        private volatile int _allocatedWorkers = 1;
        private volatile bool _disposed;

        private Action<int> _currentAction;
        private int _doneCount;
        private int _sleepingMask;
        private Exception _capturedException;

        public SimWorkerPool(string namePrefix = "TABCoop-SimW-")
        {
            _namePrefix = string.IsNullOrEmpty(namePrefix) ? "TABCoop-SimW-" : namePrefix;
        }

        public int AllocatedWorkers => _allocatedWorkers;

        private void EnsureCapacity(int desiredWorkers)
        {
            int target = desiredWorkers < 1 ? 1 : (desiredWorkers > MaxWorkers ? MaxWorkers : desiredWorkers);
            if (_allocatedWorkers >= target && !_disposed)
                return;

            lock (_lifecycleLock)
            {
                if (_disposed)
                    return;
                if (_allocatedWorkers >= target)
                    return;

                for (int wid = _allocatedWorkers; wid < target; wid++)
                {
                    int workerId = wid;
                    int startEpoch = Volatile.Read(ref _workerEpochs[workerId * EpochStride]);
                    _workerWakes[workerId] = new ManualResetEventSlim(false);
                    var t = new Thread(() => WorkerLoop(workerId, startEpoch))
                    {
                        IsBackground = true,
                        Name = _namePrefix + workerId
                    };
                    _threads[workerId] = t;
                    t.Start();
                }

                _allocatedWorkers = target;
            }
        }

        private void WorkerLoop(int workerId, int initialEpoch)
        {
            HybridCpuTopology.ApplySimWorkerThreadHint(workerId);
            int seenEpoch = initialEpoch;
            int epochSlot = workerId * EpochStride;
            int bit = 1 << workerId;
            ManualResetEventSlim wake = _workerWakes[workerId];

            while (true)
            {
                int spin = 0;
                while (Volatile.Read(ref _workerEpochs[epochSlot]) == seenEpoch && !_disposed)
                {
                    if (spin < 60)
                    {
                        Thread.SpinWait(12);
                        spin++;
                    }
                    else if (spin < 95)
                    {
                        Thread.Yield();
                        spin++;
                    }
                    else
                    {
                        wake.Reset();
                        // Full fence (Dekker protocol) paired with Interlocked.Increment(ref _workerEpochs[epochSlot]) in Run().
                        SetBit(ref _sleepingMask, bit);
                        if (Volatile.Read(ref _workerEpochs[epochSlot]) != seenEpoch || _disposed)
                        {
                            ClearBit(ref _sleepingMask, bit);
                            break;
                        }
                        try
                        {
                            wake.Wait();
                        }
                        catch (ObjectDisposedException)
                        {
                            ClearBit(ref _sleepingMask, bit);
                            return;
                        }
                        ClearBit(ref _sleepingMask, bit);
                        spin = 0;
                    }
                }

                if (_disposed)
                    return;

                int curEpoch = Volatile.Read(ref _workerEpochs[epochSlot]);
                if (curEpoch == seenEpoch)
                    continue;
                seenEpoch = curEpoch;

                var action = _currentAction;
                _inPoolExecution = true;
                try
                {
                    action?.Invoke(workerId);
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref _capturedException, ex, null);
                }
                finally
                {
                    _inPoolExecution = false;
                    Interlocked.Increment(ref _doneCount);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SetBit(ref int mask, int bit)
        {
            int cur, next;
            do
            {
                cur = Volatile.Read(ref mask);
                next = cur | bit;
            } while (Interlocked.CompareExchange(ref mask, next, cur) != cur);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ClearBit(ref int mask, int bit)
        {
            int cur, next;
            do
            {
                cur = Volatile.Read(ref mask);
                next = cur & ~bit;
            } while (Interlocked.CompareExchange(ref mask, next, cur) != cur);
        }

        /// <summary>
        /// Executes action(w) for every w in [0, requestedWorkers) (worker 0 runs on the caller thread,
        /// up to MaxWorkers parallel threads; any overflow indices >= MaxWorkers run on caller thread).
        /// Reentrant, contended, or post-Dispose calls fall back deterministically to sequential execution
        /// so deadlocks or dropped slices are impossible.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Run(int requestedWorkers, Action<int> action)
        {
            if (action == null) return;
            int totalW = requestedWorkers < 1 ? 1 : requestedWorkers;
            if (totalW == 1)
            {
                action(0);
                return;
            }

            if (_disposed || _inPoolExecution || !Monitor.TryEnter(_runLock))
            {
                for (int i = 0; i < totalW; i++)
                    action(i);
                return;
            }

            Exception captured = null;
            try
            {
                if (_disposed)
                {
                    for (int i = 0; i < totalW; i++)
                        action(i);
                    return;
                }

                int poolW = totalW > MaxWorkers ? MaxWorkers : totalW;
                EnsureCapacity(poolW);
                _currentAction = action;
                _capturedException = null;
                Volatile.Write(ref _doneCount, 0);

                // Release-acquire full fence per active worker before reading _sleepingMask (Dekker wake pair).
                // Workers >= poolW never have their epoch incremented and stay completely untouched.
                for (int i = 1; i < poolW; i++)
                    Interlocked.Increment(ref _workerEpochs[i * EpochStride]);

                int sleepMask = Volatile.Read(ref _sleepingMask);
                if (sleepMask != 0)
                {
                    for (int i = 1; i < poolW; i++)
                    {
                        if ((sleepMask & (1 << i)) != 0)
                            _workerWakes[i]?.Set();
                    }
                }

                _inPoolExecution = true;
                try
                {
                    action(0);
                    for (int extra = poolW; extra < totalW; extra++)
                        action(extra);
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref _capturedException, ex, null);
                }
                finally
                {
                    _inPoolExecution = false;
                }

                int needed = poolW - 1;
                int spin = 0;
                while (Volatile.Read(ref _doneCount) < needed)
                {
                    if (spin < 80)
                    {
                        Thread.SpinWait(8);
                        spin++;
                    }
                    else
                    {
                        Thread.Yield();
                    }
                }

                captured = _capturedException;
                _currentAction = null;
                _capturedException = null;
            }
            finally
            {
                Monitor.Exit(_runLock);
            }

            if (captured != null)
                ExceptionDispatchInfo.Capture(captured).Throw();
        }

        /// <summary>
        /// Dynamic work-stealing chunk dispatch across up to requestedWorkers threads.
        /// Ideal when per-chunk outputs are written to chunk-indexed slots or committed in canonical OrderKey order.
        /// </summary>
        public void RunChunks(int chunkCount, int requestedWorkers, Action<int> chunkAction)
        {
            if (chunkCount <= 0 || chunkAction == null) return;
            int w = Math.Min(chunkCount, requestedWorkers < 1 ? 1 : (requestedWorkers > MaxWorkers ? MaxWorkers : requestedWorkers));
            if (w <= 1)
            {
                for (int c = 0; c < chunkCount; c++)
                    chunkAction(c);
                return;
            }

            int nextChunk = -1;
            Run(w, _ =>
            {
                while (true)
                {
                    int c = Interlocked.Increment(ref nextChunk);
                    if (c >= chunkCount) break;
                    chunkAction(c);
                }
            });
        }

        /// <summary>
        /// Dynamic work-stealing chunk dispatch that supplies both the canonical chunk index [0, chunkCount)
        /// and the executing worker index [0, effectiveWorkers), enabling per-chunk ordered queues alongside
        /// small per-worker thread-private scratch buffers (e.g., L2-resident swarm tile bitmaps).
        /// </summary>
        public void RunChunksWithWorker(int chunkCount, int requestedWorkers, Action<int, int> chunkAndWorkerAction)
        {
            if (chunkCount <= 0 || chunkAndWorkerAction == null) return;
            int w = Math.Min(chunkCount, requestedWorkers < 1 ? 1 : (requestedWorkers > MaxWorkers ? MaxWorkers : requestedWorkers));
            if (w <= 1)
            {
                for (int c = 0; c < chunkCount; c++)
                    chunkAndWorkerAction(c, 0);
                return;
            }

            int nextChunk = -1;
            Run(w, workerIdx =>
            {
                while (true)
                {
                    int c = Interlocked.Increment(ref nextChunk);
                    if (c >= chunkCount) break;
                    chunkAndWorkerAction(c, workerIdx);
                }
            });
        }

        public void Dispose()
        {
            lock (_runLock)
            {
                lock (_lifecycleLock)
                {
                    if (_disposed) return;
                    _disposed = true;
                    for (int i = 1; i < _allocatedWorkers; i++)
                    {
                        Interlocked.Increment(ref _workerEpochs[i * EpochStride]);
                        _workerWakes[i]?.Set();
                    }
                    for (int i = 1; i < _allocatedWorkers; i++)
                    {
                        try { _threads[i]?.Join(500); } catch { }
                        _threads[i] = null;
                        _workerWakes[i]?.Dispose();
                        _workerWakes[i] = null;
                    }
                    _allocatedWorkers = 1;
                }
            }
        }
    }
}
