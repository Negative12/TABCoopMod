using System;
using System.Runtime.CompilerServices;

namespace TABCoopMod.Determinism
{
    /// <summary>
    /// Pure, allocation-free Top-K (K=6) candidate ranking and OrderKey sequential verification kernel
    /// for player CEntityWatcher (Nearest and Strongest priorities, with full CanAvoidOverkill support).
    /// Mathematically equivalent to vanilla CEntityWatcher.UpdateWatch(onlyActionRange) +
    /// CEntityWatcherDeterministicSortPatch, falling back cleanly whenever mid-tick mutations exhaust Top-K.
    /// </summary>
    internal static class PlayerWatcherTopKCore
    {
        public const int TopKCapacity = 6;

        internal struct CandidateSlot<T>
        {
            public T Entity;
            public int Primary; // Nearest: 0; Strongest: -Power
            public int CellDist;
            public ulong EntityId;
        }

        internal enum ResolveStatus : byte
        {
            Hit = 0,
            FallbackLive = 1
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsBetter(int pA, int dA, ulong idA, int pB, int dB, ulong idB)
        {
            int diff = (pA - pB) * 10000 + (dA - dB);
            if (diff != 0) return diff < 0;
            return idA < idB;
        }

        /// <summary>
        /// Inserts a candidate into a fixed-stride [baseOffset .. baseOffset + TopKCapacity) buffer,
        /// maintaining strict ascending (Primary, CellDist, EntityId) order.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void InsertSorted<T>(
            CandidateSlot<T>[] buffer,
            int baseOffset,
            ref int count,
            T entity,
            int primary,
            int cellDist,
            ulong entityId)
        {
            if (count == TopKCapacity)
            {
                ref CandidateSlot<T> worst = ref buffer[baseOffset + TopKCapacity - 1];
                if (!IsBetter(primary, cellDist, entityId, worst.Primary, worst.CellDist, worst.EntityId))
                    return;
            }

            int pos = count < TopKCapacity ? count++ : TopKCapacity - 1;
            while (pos > 0)
            {
                ref CandidateSlot<T> prev = ref buffer[baseOffset + pos - 1];
                if (IsBetter(primary, cellDist, entityId, prev.Primary, prev.CellDist, prev.EntityId))
                {
                    buffer[baseOffset + pos] = prev;
                    pos--;
                }
                else
                {
                    break;
                }
            }

            buffer[baseOffset + pos] = new CandidateSlot<T>
            {
                Entity = entity,
                Primary = primary,
                CellDist = cellDist,
                EntityId = entityId
            };
        }

        /// <summary>
        /// Resolves a precomputed Nearest watcher entry during sequential OrderKey commit.
        /// Mirrors vanilla CEntityWatcher.UpdateWatch Nearest + CanAvoidOverkill semantics exactly.
        /// </summary>
        public static ResolveStatus ResolveNearest<T>(
            T primary,
            bool canAvoidOverkill,
            CandidateSlot<T>[] topKBuffer,
            int baseOffset,
            int topKCount,
            bool exhaustedAll,
            Func<T, bool> isLiveSelectable,
            Func<T, bool> isAboutToDie,
            out T chosen) where T : class
        {
            if (primary == null)
            {
                chosen = null;
                return ResolveStatus.Hit;
            }

            // If the Euclidean-nearest primary entity died/disposed mid-tick, fall back to live
            // GetNearestVisibleEntityAtPoint (float Euclidean distance differs from integer CellDist).
            if (!isLiveSelectable(primary))
            {
                chosen = null;
                return ResolveStatus.FallbackLive;
            }

            if (!canAvoidOverkill || !isAboutToDie(primary))
            {
                chosen = primary;
                return ResolveStatus.Hit;
            }

            // Primary is now IsAboutToDie (e.g., overkilled by an earlier sniper in the same tick):
            // scan precomputed Top-K candidates sorted by (CellDist, EntityId).
            for (int k = 0; k < topKCount; k++)
            {
                T cand = topKBuffer[baseOffset + k].Entity;
                if (cand == null) continue;
                if (!isLiveSelectable(cand))
                    continue; // Dead entity would be absent from live GetVisibleEntitiesInCircle
                if (!isAboutToDie(cand))
                {
                    chosen = cand;
                    return ResolveStatus.Hit;
                }
            }

            // Every candidate in Top-K is dead or IsAboutToDie.
            if (exhaustedAll)
            {
                // Vanilla loop completes without breaking and retains the original primary target.
                chosen = primary;
                return ResolveStatus.Hit;
            }

            chosen = null;
            return ResolveStatus.FallbackLive;
        }

        /// <summary>
        /// Resolves a precomputed Strongest (Power desc, CellDist asc, EntityId asc) watcher entry
        /// during sequential OrderKey commit. Mirrors vanilla CEntityWatcher.UpdateWatch Strongest semantics exactly.
        /// </summary>
        public static ResolveStatus ResolveStrongest<T>(
            int rawCircleCount,
            T singleOrBestAny,
            bool onlyActionRange,
            bool canAvoidOverkill,
            CandidateSlot<T>[] topKBuffer,
            int baseOffset,
            int topKCount,
            bool exhaustedAll,
            Func<T, bool> isLiveSelectable,
            Func<T, bool> isAboutToDie,
            out T chosen,
            bool anyEnemyDiedInRange = false) where T : class
        {
            if (rawCircleCount <= 0)
            {
                chosen = null;
                return ResolveStatus.Hit;
            }

            if (rawCircleCount == 1)
            {
                // Vanilla rawCount == 1 returns list[0] directly (checked for Scene/IsAlive at end of UpdateWatch).
                if (singleOrBestAny != null && isLiveSelectable(singleOrBestAny))
                {
                    chosen = singleOrBestAny;
                    return ResolveStatus.Hit;
                }
                chosen = null;
                return ResolveStatus.Hit;
            }

            // Guard against rawCount dropping to 1 mid-tick (e.g. AOE wipe reducing 7+ enemies down to 1 survivor),
            // which flips vanilla from the >1 filtered branch into the ==1 unfiltered branch.
            bool checkDeathDropToOne = anyEnemyDiedInRange || rawCircleCount <= TopKCapacity;

            for (int k = 0; k < topKCount; k++)
            {
                T cand = topKBuffer[baseOffset + k].Entity;
                if (cand == null) continue;
                if (!isLiveSelectable(cand))
                {
                    if (checkDeathDropToOne)
                    {
                        chosen = null;
                        return ResolveStatus.FallbackLive;
                    }
                    continue;
                }
                if (!canAvoidOverkill || !isAboutToDie(cand))
                {
                    chosen = cand;
                    return ResolveStatus.Hit;
                }
            }

            if (!exhaustedAll)
            {
                chosen = null;
                return ResolveStatus.FallbackLive;
            }

            // If circle had zero surviving non-overkilled top-K entries and any death could have dropped live
            // rawCircleCount down to 1 (including AOE wipes from >= 7 down to 1), fall back cleanly to live scan.
            if (checkDeathDropToOne && !onlyActionRange)
            {
                chosen = null;
                return ResolveStatus.FallbackLive;
            }

            // All passing non-overkill candidates were exhausted.
            if (onlyActionRange)
            {
                if (checkDeathDropToOne)
                {
                    chosen = null;
                    return ResolveStatus.FallbackLive;
                }
                // Vanilla onlyActionRange == true retains bestAny (first CanAttackTarget entity) if all are IsAboutToDie.
                if (singleOrBestAny == null)
                {
                    chosen = null;
                    return ResolveStatus.Hit;
                }
                if (isLiveSelectable(singleOrBestAny))
                {
                    chosen = singleOrBestAny;
                    return ResolveStatus.Hit;
                }
                // bestAny itself died mid-tick -> fall back to live scan to find next passing IsAboutToDie target.
                chosen = null;
                return ResolveStatus.FallbackLive;
            }

            chosen = null;
            return ResolveStatus.Hit;
        }
    }
}
