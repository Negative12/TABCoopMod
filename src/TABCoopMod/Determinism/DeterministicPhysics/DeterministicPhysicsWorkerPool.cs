using System;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace TABCoopMod.Determinism.DeterministicPhysics
{
    /// <summary>
    /// Persistent low-latency worker pool facade for deterministic parallel physics sweeps.
    /// Defaults to delegating directly to SimWorkerPool.Shared so Logic and Physics (which run
    /// sequentially on DedicatedSimWorker) reuse the exact same warm P-core worker threads instead
    /// of maintaining 7 duplicate idle OS threads and cold-migrating L2/L3 cache across pools.
    /// </summary>
    internal sealed class DeterministicPhysicsWorkerPool : IDisposable
    {
        public const int MaxWorkers = SimWorkerPool.MaxWorkers;

        private readonly bool _useSharedSimPool;
        private readonly object _lifecycleLock = new object();
        private Thread[] _threads;
        private ManualResetEventSlim _wake;
        private volatile bool _disposed;
        private volatile int _workerCount = 1;
        private Action<int> _currentAction;
        private volatile int _epoch;
        private int _doneCount;
        private Exception _capturedException;

        public DeterministicPhysicsWorkerPool(bool useSharedSimPool = true)
        {
            _useSharedSimPool = useSharedSimPool;
        }

        public int Workers => _workerCount;

        public void EnsureWorkers(int desiredWorkers)
        {
            int clamped = desiredWorkers < 1 ? 1 : (desiredWorkers > MaxWorkers ? MaxWorkers : desiredWorkers);
            if (_useSharedSimPool)
            {
                _workerCount = clamped;
                return;
            }
            if (_workerCount == clamped && (_threads != null || clamped == 1))
                return;

            lock (_lifecycleLock)
            {
                if (_workerCount == clamped && (_threads != null || clamped == 1))
                    return;

                ShutdownThreadsLocked();
                _disposed = false;
                _workerCount = clamped;

                if (clamped > 1)
                {
                    _wake = new ManualResetEventSlim(false);
                    _epoch = 0;
                    _doneCount = 0;
                    _threads = new Thread[clamped - 1];
                    for (int i = 0; i < clamped - 1; i++)
                    {
                        int workerId = i + 1;
                        var t = new Thread(() => WorkerLoop(workerId))
                        {
                            IsBackground = true,
                            Name = "TABCoop-DetPhysW-" + workerId
                        };
                        _threads[i] = t;
                        t.Start();
                    }
                }
            }
        }

        private void WorkerLoop(int workerId)
        {
            int seenEpoch = 0;
            while (true)
            {
                int spin = 0;
                while (_epoch == seenEpoch && !_disposed)
                {
                    if (spin < 120)
                    {
                        Thread.SpinWait(12);
                        spin++;
                    }
                    else if (spin < 160)
                    {
                        Thread.Yield();
                        spin++;
                    }
                    else
                    {
                        var wake = _wake;
                        if (wake != null)
                        {
                            try { wake.Wait(50); } catch (ObjectDisposedException) { return; }
                            if (wake.IsSet)
                                spin = 0;
                        }
                        else
                        {
                            Thread.Yield();
                        }
                    }
                }

                if (_disposed)
                    return;

                seenEpoch = _epoch;
                var action = _currentAction;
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
                    Interlocked.Increment(ref _doneCount);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Run(Action<int> action)
        {
            int w = _workerCount;
            if (w <= 1)
            {
                action(0);
                return;
            }

            if (_useSharedSimPool)
            {
                SimWorkerPool.Shared.Run(w, action);
                return;
            }

            if (_threads == null)
            {
                action(0);
                return;
            }

            _currentAction = action;
            _capturedException = null;
            Volatile.Write(ref _doneCount, 0);
            _wake?.Set();
            Interlocked.Increment(ref _epoch);

            try
            {
                action(0);
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref _capturedException, ex, null);
            }

            int needed = w - 1;
            int spin = 0;
            while (Volatile.Read(ref _doneCount) < needed)
            {
                if (spin < 160)
                {
                    Thread.SpinWait(8);
                    spin++;
                }
                else
                {
                    Thread.Yield();
                }
            }

            var captured = _capturedException;
            _currentAction = null;
            _capturedException = null;
            if (captured != null)
                ExceptionDispatchInfo.Capture(captured).Throw();
        }

        public void Park()
        {
            if (!_useSharedSimPool)
                _wake?.Reset();
        }

        private void ShutdownThreadsLocked()
        {
            _disposed = true;
            if (_useSharedSimPool)
            {
                _workerCount = 1;
                return;
            }
            _wake?.Set();
            if (_threads != null)
            {
                for (int i = 0; i < _threads.Length; i++)
                {
                    try { _threads[i]?.Join(500); } catch { }
                }
                _threads = null;
            }
            if (_wake != null)
            {
                try { _wake.Dispose(); } catch { }
                _wake = null;
            }
            _workerCount = 1;
        }

        public void Dispose()
        {
            lock (_lifecycleLock)
            {
                ShutdownThreadsLocked();
            }
        }
    }
}
