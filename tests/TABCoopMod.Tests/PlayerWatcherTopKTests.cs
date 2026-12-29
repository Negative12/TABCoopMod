using System;
using System.Collections.Generic;
using TABCoopMod.Determinism;
using Xunit;

namespace TABCoopMod.Tests
{
    public sealed class PlayerWatcherTopKTests
    {
        private sealed class FakeEnemy
        {
            public ulong Id;
            public int Power;
            public int CellDist;
            public double FloatDist2;
            public bool InActionRange;
            public bool CanAttack;
            public bool Alive = true;
            public bool AboutToDie;
        }

        private static ulong NextU64(ref ulong s)
        {
            s += 0x9E3779B97F4A7C15UL;
            ulong z = s;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }

        private static FakeEnemy VanillaNearest(List<FakeEnemy> enemies, bool canAvoidOverkill)
        {
            // Mirrors CEntityWatcher.UpdateWatch Nearest: Euclidean nearest, then CellDist+ID tie-broken circle fallback on IsAboutToDie.
            FakeEnemy primary = null;
            double bestD2 = double.MaxValue;
            for (int i = 0; i < enemies.Count; i++)
            {
                var e = enemies[i];
                if (!e.Alive) continue;
                if (primary == null || e.FloatDist2 < bestD2 || (e.FloatDist2 == bestD2 && e.Id < primary.Id))
                {
                    primary = e;
                    bestD2 = e.FloatDist2;
                }
            }
            if (primary == null) return null;
            if (canAvoidOverkill && primary.AboutToDie)
            {
                var live = new List<FakeEnemy>();
                for (int i = 0; i < enemies.Count; i++)
                    if (enemies[i].Alive) live.Add(enemies[i]);
                live.Sort((a, b) =>
                {
                    int c = a.CellDist.CompareTo(b.CellDist);
                    return c != 0 ? c : a.Id.CompareTo(b.Id);
                });
                for (int i = 0; i < live.Count; i++)
                {
                    if (!live[i].AboutToDie)
                        return live[i];
                }
            }
            return primary;
        }

        private static FakeEnemy VanillaStrongest(List<FakeEnemy> enemies, bool onlyActionRange, bool canAvoidOverkill)
        {
            // Mirrors CEntityWatcher.UpdateWatch Strongest + CEntityWatcherDeterministicSortPatch exactly.
            var live = new List<FakeEnemy>();
            for (int i = 0; i < enemies.Count; i++)
                if (enemies[i].Alive) live.Add(enemies[i]);

            if (live.Count == 0) return null;
            if (live.Count == 1) return live[0];

            live.Sort((a, b) =>
            {
                int cmp = (b.Power - a.Power) * 10000 + (a.CellDist - b.CellDist);
                return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
            });

            if (onlyActionRange)
            {
                FakeEnemy firstAny = null;
                for (int i = 0; i < live.Count; i++)
                {
                    if (live[i].CanAttack) { firstAny = live[i]; break; }
                }
                if (firstAny != null && canAvoidOverkill && firstAny.AboutToDie)
                {
                    for (int i = 0; i < live.Count; i++)
                    {
                        if (!live[i].AboutToDie && live[i].CanAttack)
                            return live[i];
                    }
                }
                return firstAny;
            }
            else if (canAvoidOverkill)
            {
                for (int i = 0; i < live.Count; i++)
                {
                    if (live[i].InActionRange && !live[i].AboutToDie)
                        return live[i];
                }
                return null;
            }
            else
            {
                for (int i = 0; i < live.Count; i++)
                {
                    if (live[i].InActionRange)
                        return live[i];
                }
                return null;
            }
        }

        [Fact]
        public void ResolveNearest_Fuzz2000Cases_MatchesVanillaBitForBit_OnHitAndFallback()
        {
            ulong rng = 0x123456789ABCDEF0UL;
            var topK = new PlayerWatcherTopKCore.CandidateSlot<FakeEnemy>[PlayerWatcherTopKCore.TopKCapacity];
            int hits = 0, fallbacks = 0;

            for (int trial = 0; trial < 2000; trial++)
            {
                int count = (int)(NextU64(ref rng) % 24);
                bool canAvoid = (trial & 1) != 0;
                var enemies = new List<FakeEnemy>(count);
                for (int i = 0; i < count; i++)
                {
                    int cd = 1 + (int)(NextU64(ref rng) % 12);
                    enemies.Add(new FakeEnemy
                    {
                        Id = 1000UL + (ulong)(NextU64(ref rng) % 50000),
                        CellDist = cd,
                        FloatDist2 = cd * cd + (NextU64(ref rng) % 100) * 0.01,
                        AboutToDie = (NextU64(ref rng) % 5) == 0,
                        Alive = true
                    });
                }

                // Phase A snapshot build
                FakeEnemy primary = null;
                double bestD2 = double.MaxValue;
                for (int i = 0; i < enemies.Count; i++)
                {
                    var e = enemies[i];
                    if (primary == null || e.FloatDist2 < bestD2 || (e.FloatDist2 == bestD2 && e.Id < primary.Id))
                    {
                        primary = e; bestD2 = e.FloatDist2;
                    }
                }
                int topKCount = 0;
                int totalNonOverkill = 0;
                if (canAvoid && primary != null)
                {
                    for (int i = 0; i < enemies.Count; i++)
                    {
                        var e = enemies[i];
                        if (e.AboutToDie) continue;
                        totalNonOverkill++;
                        PlayerWatcherTopKCore.InsertSorted(topK, 0, ref topKCount, e, 0, e.CellDist, e.Id);
                    }
                }
                bool exhausted = totalNonOverkill <= PlayerWatcherTopKCore.TopKCapacity;

                // Simulate mid-tick mutations BEFORE this watcher's Phase B commit:
                // some enemies become IsAboutToDie (overkilled by earlier snipers), some die.
                for (int i = 0; i < enemies.Count; i++)
                {
                    ulong r = NextU64(ref rng) % 100;
                    if (r < 35) enemies[i].AboutToDie = true;
                    if (r < 8) enemies[i].Alive = false;
                }

                var expected = VanillaNearest(enemies, canAvoid);
                var status = PlayerWatcherTopKCore.ResolveNearest(
                    primary, canAvoid, topK, 0, topKCount, exhausted,
                    e => e.Alive, e => e.AboutToDie, out var chosen);

                if (status == PlayerWatcherTopKCore.ResolveStatus.Hit)
                {
                    hits++;
                    Assert.Same(expected, chosen);
                }
                else
                {
                    fallbacks++;
                }
            }

            Assert.True(hits > 1500, $"Expected high hit rate, got hits={hits}, fallbacks={fallbacks}");
        }

        [Fact]
        public void ResolveStrongest_Fuzz2500Cases_MatchesVanillaBitForBit_AcrossAllModes()
        {
            ulong rng = 0xFEDCBA9876543210UL;
            var topK = new PlayerWatcherTopKCore.CandidateSlot<FakeEnemy>[PlayerWatcherTopKCore.TopKCapacity];
            int hits = 0, fallbacks = 0;

            for (int trial = 0; trial < 2500; trial++)
            {
                // Include heavy emphasis on edge counts 0, 1, 2, 3, 6, and large hordes 7..25
                int count = trial < 400 ? (trial % 7) : (int)(NextU64(ref rng) % 26);
                bool onlyAction = (trial & 1) != 0;
                bool canAvoid = (trial & 2) != 0;

                var enemies = new List<FakeEnemy>(count);
                int[] powers = { 10, 25, 50, 100, 200, 500 };
                for (int i = 0; i < count; i++)
                {
                    enemies.Add(new FakeEnemy
                    {
                        Id = 5000UL + (ulong)i * 7UL + (NextU64(ref rng) % 5),
                        Power = powers[NextU64(ref rng) % (ulong)powers.Length],
                        CellDist = 1 + (int)(NextU64(ref rng) % 14),
                        InActionRange = (NextU64(ref rng) % 100) < 70,
                        CanAttack = (NextU64(ref rng) % 100) < 75,
                        AboutToDie = (NextU64(ref rng) % 100) < 20,
                        Alive = true
                    });
                }

                // Phase A snapshot build
                int rawCnt = enemies.Count;
                FakeEnemy singleOrBestAny = rawCnt == 1 ? enemies[0] : null;
                int bestAnyP = 0, bestAnyD = int.MaxValue;
                ulong bestAnyId = ulong.MaxValue;
                int topKCount = 0;
                int passNonOverkill = 0;

                if (rawCnt > 1)
                {
                    for (int i = 0; i < rawCnt; i++)
                    {
                        var e = enemies[i];
                        bool passes = onlyAction ? e.CanAttack : e.InActionRange;
                        if (!passes) continue;
                        int negP = -e.Power;
                        if (onlyAction && (singleOrBestAny == null || PlayerWatcherTopKCore.IsBetter(negP, e.CellDist, e.Id, bestAnyP, bestAnyD, bestAnyId)))
                        {
                            singleOrBestAny = e;
                            bestAnyP = negP; bestAnyD = e.CellDist; bestAnyId = e.Id;
                        }
                        if (!canAvoid || !e.AboutToDie)
                        {
                            passNonOverkill++;
                            PlayerWatcherTopKCore.InsertSorted(topK, 0, ref topKCount, e, negP, e.CellDist, e.Id);
                        }
                    }
                }
                bool exhausted = passNonOverkill <= PlayerWatcherTopKCore.TopKCapacity;

                // Simulate mid-tick sniper overkills, occasional deaths, and 15% AOE mass wipes (reducing >=7 -> 1)
                bool anyDied = false;
                bool aoeWipe = count >= 2 && (NextU64(ref rng) % 100) < 15;
                if (aoeWipe)
                {
                    int survivor = (int)(NextU64(ref rng) % (ulong)count);
                    for (int i = 0; i < enemies.Count; i++)
                    {
                        if (i != survivor)
                        {
                            enemies[i].Alive = false;
                            anyDied = true;
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < enemies.Count; i++)
                    {
                        ulong r = NextU64(ref rng) % 100;
                        if (r < 30) enemies[i].AboutToDie = true;
                        if (r < 6)
                        {
                            enemies[i].Alive = false;
                            anyDied = true;
                        }
                    }
                }

                var expected = VanillaStrongest(enemies, onlyAction, canAvoid);
                var status = PlayerWatcherTopKCore.ResolveStrongest(
                    rawCnt, singleOrBestAny, onlyAction, canAvoid, topK, 0, topKCount, exhausted,
                    e => e.Alive, e => e.AboutToDie, out var chosen, anyEnemyDiedInRange: anyDied);

                if (status == PlayerWatcherTopKCore.ResolveStatus.Hit)
                {
                    hits++;
                    Assert.Same(expected, chosen);
                }
                else
                {
                    fallbacks++;
                }
            }

            Assert.True(hits > 1400, $"Expected high hit rate across 2500 fuzz trials, got hits={hits}, fallbacks={fallbacks}");
        }

        [Fact]
        public void ResolveStrongest_AoeMassWipeFrom7PlusDownTo1_FallsBackToVanillaCount1Semantics()
        {
            // Regression test for P0-4: Sniper sees 7 enemies (6 inside ActionRange filling Top-6,
            // 1 outside ActionRange). AOE kills all 6 inside ActionRange leaving only the 7th alive.
            // Vanilla Count==1 returns Z7 unfiltered; ResolveStrongest MUST return FallbackLive, never Hit(null).
            var topK = new PlayerWatcherTopKCore.CandidateSlot<FakeEnemy>[PlayerWatcherTopKCore.TopKCapacity];
            var enemies = new List<FakeEnemy>();
            int topKCount = 0;
            for (int i = 0; i < 6; i++)
            {
                var e = new FakeEnemy { Id = (ulong)(100 + i), Power = 50, CellDist = 4, InActionRange = true, CanAttack = true, Alive = true };
                enemies.Add(e);
                PlayerWatcherTopKCore.InsertSorted(topK, 0, ref topKCount, e, -e.Power, e.CellDist, e.Id);
            }
            var z7Outer = new FakeEnemy { Id = 200UL, Power = 10, CellDist = 11, InActionRange = false, CanAttack = false, Alive = true };
            enemies.Add(z7Outer);

            // Mid-tick Shocking Tower / Titan AOE wipes out all 6 inner enemies
            for (int i = 0; i < 6; i++)
                enemies[i].Alive = false;

            Assert.Same(z7Outer, VanillaStrongest(enemies, onlyActionRange: false, canAvoidOverkill: true));

            var status = PlayerWatcherTopKCore.ResolveStrongest(
                rawCircleCount: 7,
                singleOrBestAny: enemies[0],
                onlyActionRange: false,
                canAvoidOverkill: true,
                topKBuffer: topK,
                baseOffset: 0,
                topKCount: topKCount,
                exhaustedAll: true,
                isLiveSelectable: e => e.Alive,
                isAboutToDie: e => e.AboutToDie,
                out var chosen,
                anyEnemyDiedInRange: true);

            Assert.Equal(PlayerWatcherTopKCore.ResolveStatus.FallbackLive, status);
            Assert.Null(chosen);

            // Also verify empty Top-K (all 6 outer non-passing zombies die, leaving 1 overkilled inner survivor)
            var onlyOverkilled = new FakeEnemy { Id = 300UL, Power = 100, CellDist = 5, InActionRange = true, CanAttack = true, Alive = true, AboutToDie = true };
            var statusEmpty = PlayerWatcherTopKCore.ResolveStrongest(
                rawCircleCount: 7,
                singleOrBestAny: onlyOverkilled,
                onlyActionRange: true,
                canAvoidOverkill: true,
                topKBuffer: topK,
                baseOffset: 0,
                topKCount: 0,
                exhaustedAll: true,
                isLiveSelectable: e => e.Alive,
                isAboutToDie: e => e.AboutToDie,
                out _,
                anyEnemyDiedInRange: true);

            Assert.Equal(PlayerWatcherTopKCore.ResolveStatus.FallbackLive, statusEmpty);
        }
    }
}
