using System;
using System.Reflection;
using System.Threading;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;

namespace TABCoopMod.Determinism
{
    /// <summary>
    /// Patches DXRandom's parameterless constructor, which vanilla seeds from
    /// ThreadId * Ticks (nondeterministic). In deterministic mode we re-seed it via the private
    /// init_genrand(uint) from a synced counter so every process draws the same sequence.
    ///
    /// Kept in its own patch class so a failure here can never disable the rest of
    /// DeterministicSandboxPatches (that exact mistake once took down all determinism patches).
    /// </summary>
    [HarmonyPatch]
    public static class DXRandomCtorPatch
    {
        private static MethodInfo _initGenrand;
        private static Action<DXRandom, uint> _fastInitGenrand;
        private static FieldInfo _fMt;
        private static FieldInfo _fMti;
        private static long _seedCounter;
        private static long _nonSimSeedCounter;

        private static void EnsureInitGenrand()
        {
            if (_initGenrand != null) return;
            _initGenrand = AccessTools.Method(typeof(DXRandom), "init_genrand", new[] { typeof(uint) });
            if (_initGenrand != null)
                _fastInitGenrand = Delegate.CreateDelegate(typeof(Action<DXRandom, uint>), _initGenrand, false) as Action<DXRandom, uint>;
            _fMt = AccessTools.Field(typeof(DXRandom), "mt");
            _fMti = AccessTools.Field(typeof(DXRandom), "mti");
        }

        public static void GetSeedCounters(out long simCounter, out long nonSimCounter)
        {
            simCounter = Interlocked.Read(ref _seedCounter);
            nonSimCounter = Interlocked.Read(ref _nonSimSeedCounter);
        }

        public static void RestoreSeedCounters(long simCounter, long nonSimCounter)
        {
            Interlocked.Exchange(ref _seedCounter, simCounter);
            Interlocked.Exchange(ref _nonSimSeedCounter, nonSimCounter);
        }

        /// <summary>Captures exact MT19937 state (624-word array + index mti) from a DXRandom instance.</summary>
        public static bool CaptureState(DXRandom rng, out uint[] mt, out int mti)
        {
            mt = null;
            mti = 625;
            if (rng == null) return false;
            EnsureInitGenrand();
            try
            {
                uint[] raw = rng.Mt ?? (_fMt?.GetValue(rng) as uint[]);
                if (raw == null || raw.Length != 624 || _fMti == null) return false;
                var copy = new uint[624];
                Array.Copy(raw, copy, 624);
                mt = copy;
                mti = (int)_fMti.GetValue(rng);
                return true;
            }
            catch { return false; }
        }

        /// <summary>Restores exact MT19937 state (624-word array + index mti) into an existing DXRandom instance.</summary>
        public static bool RestoreState(DXRandom rng, uint[] mt, int mti)
        {
            if (rng == null || mt == null || mt.Length != 624 || mti < 0 || mti > 625) return false;
            EnsureInitGenrand();
            try
            {
                uint[] raw = rng.Mt;
                if (raw == null || raw.Length != 624)
                {
                    raw = new uint[624];
                    rng.Mt = raw;
                }
                Array.Copy(mt, raw, 624);
                _fMti?.SetValue(rng, mti);
                return true;
            }
            catch { return false; }
        }

        /// <summary>Restart the deterministic seed sequence (per run / per level).</summary>
        public static void ResetCounter()
        {
            Interlocked.Exchange(ref _seedCounter, 0L);
            Interlocked.Exchange(ref _nonSimSeedCounter, 0L);
        }

        /// <summary>Anchors the synced simulation DXRandom construction counter to a specific sim tick.</summary>
        public static void ResetSimCounterForTick(int tick)
        {
            Interlocked.Exchange(ref _seedCounter, (long)(uint)tick << 16);
        }

        /// <summary>Re-seeds an existing DXRandom instance in-place with zero allocations when delegate binds.</summary>
        public static void ReseedInstance(DXRandom rng, uint seed)
        {
            if (rng == null) return;
            EnsureInitGenrand();
            if (_fastInitGenrand != null)
                _fastInitGenrand(rng, seed);
            else
                _initGenrand?.Invoke(rng, new object[] { seed });
        }

        /// <summary>
        /// Only the logic tick / physics step / level deserialization worker may consume the synced
        /// seed sequence. UI and render threads also construct DXRandom (menu particles, loader
        /// fades); letting their frame counts interleave with the logic stream shifted the seeds by
        /// a variable amount and produced the A/B position attractor. They get a private counter.
        /// </summary>
        private static bool IsSimConstruction()
        {
            if (LockstepClock.InAudioContext || LockstepClock.InVisualVfxContext)
                return false;
            // Parallel sub-workers outside a causal RngScope must never increment the shared _seedCounter
            // in non-deterministic OS arrival order; scoped workers route through TryNextScopedRandomUInt.
            if (LockstepClock.IsParallelLogicSubWorker || LockstepClock.IsParallelPhysicsSubWorker)
                return LockstepClock.HasActiveRngScope;
            if (LockstepClock.InDeterministicContext
                || LockstepClock.IsLogicWorkerActive()
                || LockstepClock.IsPhysicsThreadActive())
                return true;

            // Save deserialization runs on a pool thread while LoadingLevel is set; keep it synced so
            // load-time state that survives (e.g. DXLevel.Random) is identical across processes.
            int main = LockstepClock.MainThreadId;
            bool onMain = main != 0 && Thread.CurrentThread.ManagedThreadId == main;
            return LockstepClock.LoadingLevel && !onMain;
        }

        public static MethodBase TargetMethod()
        {
            return AccessTools.Constructor(typeof(DXRandom), Type.EmptyTypes);
        }

        [HarmonyPrefix]
        public static bool Prefix(DXRandom __instance)
        {
            if (!LockstepClock.IsDeterministicModeActive) return true;
            if (DeterministicSandboxPatches.DiagPerfSamplingActive)
                Interlocked.Increment(ref DeterministicSandboxPatches.DiagRngCtorCalls);

            EnsureInitGenrand();
            if (_initGenrand == null) return true;

            bool isSim = IsSimConstruction();
            uint seed;
            if (isSim && LockstepClock.TryNextScopedRandomUInt(out uint scopedSeed))
            {
                seed = scopedSeed;
            }
            else
            {
                long n = isSim
                    ? Interlocked.Increment(ref _seedCounter)
                    : Interlocked.Increment(ref _nonSimSeedCounter);
                seed = unchecked((uint)(LockstepClock.SyncedRandomSeed + (uint)(n * 2654435761L)));
            }
            try
            {
                if (_fastInitGenrand != null)
                    _fastInitGenrand(__instance, seed);
                else
                    _initGenrand.Invoke(__instance, new object[] { seed });
            }
            catch { return true; }
            return false;
        }
    }
}
