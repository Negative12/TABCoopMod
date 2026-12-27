using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.Serialization;
using DXVision;
using TABCoopMod.Determinism;
using TABCoopMod.Determinism.DeterministicPhysics;
using TABCoopMod.Sync;
using Xunit;

namespace TABCoopMod.Tests
{
    public sealed class DeterministicPhysicsTests
    {
        private static DXEntity MakeStubEntity(ulong id)
        {
            var ent = (DXEntity)FormatterServices.GetUninitializedObject(typeof(DXEntity));
            ent.ID = id;
            return ent;
        }

        private static DXPhysicBody MakeStubBody(DXEntity ent, DXPhysicalShape shape)
        {
            var body = (DXPhysicBody)FormatterServices.GetUninitializedObject(typeof(DXPhysicBody));
            body.GameEntity = ent;
            body.UserData = ent;
            DeterministicPhysicsBodyReflection.SetShape(body, shape);
            return body;
        }

        private static void ApplyMovableForce(DeterministicPhysicsEngine eng, IntPtr h, float targetX, float targetY, float speed, float mass)
        {
            PointF pos = eng.GetPosition(h);
            PointF vel = eng.GetVelocity(h);
            if (speed <= 0f)
            {
                eng.SetVelocity(h, 0f, 0f);
                eng.SetForce(h, 0f, 0f);
                return;
            }
            float dx = targetX - pos.X, dy = targetY - pos.Y;
            float d2 = dx * dx + dy * dy;
            float desired = speed * 1.3f;
            float fx, fy;
            if (d2 <= 0.01f)
            {
                fx = -vel.X * mass * 12f;
                fy = -vel.Y * mass * 12f;
            }
            else if (d2 <= (desired * desired) / 144f)
            {
                fx = (dx - vel.X) * mass * 12f;
                fy = (dy - vel.Y) * mass * 12f;
            }
            else
            {
                float invD = 1f / (float)Math.Sqrt(d2);
                fx = (dx * invD * desired - vel.X) * mass * 12f;
                fy = (dy * invD * desired - vel.Y) * mass * 12f;
            }
            eng.SetForce(h, fx, fy);
        }

        [Fact]
        public void FixedMath_ISqrt64_And_SinCos_AreExactAndDeterministic()
        {
            ulong[] cases =
            {
                0UL, 1UL, 2UL, 3UL, 4UL, 15UL, 16UL, 17UL, 65535UL, 65536UL,
                1234567890123UL, (1UL << 50) + 99999UL, ulong.MaxValue - 1UL, ulong.MaxValue
            };
            foreach (ulong n in cases)
            {
                long r = FixedMath.ISqrt64(n);
                Assert.True(r >= 0);
                ulong ur = (ulong)r;
                if (ur > 0UL)
                    Assert.True(ur <= n / ur, $"ISqrt64({n})={ur} squared exceeds n");
                if (ur < uint.MaxValue)
                    Assert.True((ur + 1UL) > n / (ur + 1UL), $"ISqrt64({n})={ur} is too small");
            }

            // Exact cardinal angles
            FixedMath.SinCosDegQ16(0, out long s0, out long c0);
            Assert.Equal(0L, s0); Assert.Equal(FixedMath.One, c0);

            FixedMath.SinCosDegQ16(90 * (int)FixedMath.One, out long s90, out long c90);
            Assert.Equal(FixedMath.One, s90); Assert.Equal(0L, c90);

            FixedMath.SinCosDegQ16(180 * (int)FixedMath.One, out long s180, out long c180);
            Assert.Equal(0L, s180); Assert.Equal(-FixedMath.One, c180);

            FixedMath.SinCosDegQ16(-90 * (int)FixedMath.One, out long sm90, out long cm90);
            Assert.Equal(-FixedMath.One, sm90); Assert.Equal(0L, cm90);

            // General angle accuracy (< 0.0005 vs double) and unit-length invariance
            for (int deg = -360; deg <= 720; deg += 7)
            {
                FixedMath.SinCosDegQ16(deg * (int)FixedMath.One, out long sq, out long cq);
                double rad = deg * Math.PI / 180.0;
                double sErr = Math.Abs(FixedMath.Q16ToFloat(sq) - Math.Sin(rad));
                double cErr = Math.Abs(FixedMath.Q16ToFloat(cq) - Math.Cos(rad));
                Assert.True(sErr < 0.0005, $"sin({deg}) err={sErr}");
                Assert.True(cErr < 0.0005, $"cos({deg}) err={cErr}");
            }
        }

        [Fact]
        public void CMovable_SteadyStateSpeed_MatchesChipmunkDampingFormula()
        {
            using (var eng = new DeterministicPhysicsEngine { ConfiguredWorkers = 1 })
            {
                var ent = MakeStubEntity(1001UL);
                var body = MakeStubBody(ent, DXPhysicalShape.Circle);
                IntPtr h = eng.CreateBody(DXPhysicalShape.Circle, 1.0f, 50f, 50f, 0.30f, 0f, DXBodyType.Dynamic, body, ent);
                eng.SetCategoryMask(h, 2u);
                eng.SetCollisionMask(h, 1u | 2u);

                const float unitSpeed = 2.4f;
                for (int s = 0; s < 40; s++)
                {
                    ApplyMovableForce(eng, h, 200f, 50f, unitSpeed, 1.0f);
                    eng.Step(1f / 12f);
                }

                // Exact Chipmunk steady-state speed: 1.3 / (2 - 0.001^(1/12)) * speed = 0.904248 * speed
                PointF vel = eng.GetVelocity(h);
                double expected = 0.904248 * unitSpeed;
                Assert.InRange(vel.X, expected * 0.995, expected * 1.005);
                Assert.InRange(Math.Abs(vel.Y), 0.0, 0.001);
            }
        }

        private static (ulong Hash, int Tunneled, double SniperMaxDisp, double BossAvgX) RunMixedCrowdScenario(
            int workers,
            int insertionOrderMode, // 0=normal, 1=reversed, 2=shuffled
            int localCosmeticCount)
        {
            using (var eng = new DeterministicPhysicsEngine { ConfiguredWorkers = workers, Iterations = 8 })
            {
                // 1-cell stone wall + canyon sides
                var statics = new[]
                {
                    (x: 130.5f, y: 120f, w: 1f, h: 24f),
                    (x: 113f, y: 107f, w: 46f, h: 2f),
                    (x: 113f, y: 133f, w: 46f, h: 2f)
                };
                for (int i = 0; i < statics.Length; i++)
                {
                    var st = statics[i];
                    IntPtr sh = eng.CreateBody(DXPhysicalShape.Rectangle, 1f, st.x, st.y, st.w, st.h, DXBodyType.Static, null, null);
                    eng.SetCategoryMask(sh, 1u | 8192u);
                    eng.SetCollisionMask(sh, uint.MaxValue);
                }

                var rng = new Random(20261217);
                var specs = new List<(ulong id, float x, float y, float r, float m, float spd, float tx, float ty, int grp)>();
                // 600 zombies slamming wall
                for (int i = 0; i < 600; i++)
                    specs.Add(((ulong)(2000 + i), 102f + (float)(rng.NextDouble() * 26.0), 109f + (float)(rng.NextDouble() * 22.0), 0.32f, 1.0f, 2.6f, 145f, 120f, 0));
                // 6 Giants pushing through
                for (int i = 0; i < 6; i++)
                    specs.Add(((ulong)(8000 + i), 106f + i * 1.5f, 112f + i * 3.0f, 0.72f, 25.0f, 2.2f, 145f, 120f, 1));
                // 6 anchored 500x snipers in front
                for (int i = 0; i < 6; i++)
                    specs.Add(((ulong)(9000 + i), 124f, 111f + i * 3.5f, 0.32f, 500.0f, 0f, 124f, 111f + i * 3.5f, 2));

                var order = new int[specs.Count];
                for (int i = 0; i < order.Length; i++) order[i] = i;
                if (insertionOrderMode == 1)
                {
                    Array.Reverse(order);
                }
                else if (insertionOrderMode == 2)
                {
                    var shuf = new Random(99991);
                    for (int i = order.Length - 1; i > 0; i--)
                    {
                        int j = shuf.Next(i + 1);
                        int tmp = order[i]; order[i] = order[j]; order[j] = tmp;
                    }
                }

                var handles = new IntPtr[specs.Count];
                for (int k = 0; k < order.Length; k++)
                {
                    int idx = order[k];
                    var sp = specs[idx];
                    var ent = MakeStubEntity(sp.id);
                    var body = MakeStubBody(ent, DXPhysicalShape.Circle);
                    IntPtr h = eng.CreateBody(DXPhysicalShape.Circle, sp.m, sp.x, sp.y, sp.r, 0f, DXBodyType.Dynamic, body, ent);
                    eng.SetCategoryMask(h, 2u);
                    eng.SetCollisionMask(h, 1u | 2u | 8192u);
                    handles[idx] = h;
                }

                // Optional local 0x8000... cosmetic entities dropped straight into the synced crowd
                var cosHandles = new List<IntPtr>(localCosmeticCount);
                var cosRng = new Random(77777);
                for (int c = 0; c < localCosmeticCount; c++)
                {
                    ulong cid = 0x8000000000000000UL | (ulong)(uint)(c + 1);
                    var ent = MakeStubEntity(cid);
                    var body = MakeStubBody(ent, DXPhysicalShape.Circle);
                    IntPtr h = eng.CreateBody(DXPhysicalShape.Circle, 1.0f,
                        115f + (float)(cosRng.NextDouble() * 14.0),
                        110f + (float)(cosRng.NextDouble() * 20.0),
                        0.32f, 0f, DXBodyType.Dynamic, body, ent);
                    eng.SetCategoryMask(h, 2u);
                    eng.SetCollisionMask(h, 1u | 2u | 8192u);
                    cosHandles.Add(h);
                }

                for (int step = 0; step < 60; step++)
                {
                    for (int i = 0; i < specs.Count; i++)
                    {
                        var sp = specs[i];
                        ApplyMovableForce(eng, handles[i], sp.tx, sp.ty, sp.spd, sp.m);
                    }
                    for (int c = 0; c < cosHandles.Count; c++)
                        ApplyMovableForce(eng, cosHandles[c], 145f, 120f, 3.0f, 1.0f);
                    eng.Step(1f / 12f);
                }

                int tun = 0;
                double sniperMax = 0, bossSumX = 0;
                int bossCnt = 0;
                for (int i = 0; i < specs.Count; i++)
                {
                    PointF p = eng.GetPosition(handles[i]);
                    if (p.X > 130.5f) tun++;
                    if (specs[i].grp == 2)
                    {
                        double d = Math.Sqrt((p.X - specs[i].x) * (p.X - specs[i].x) + (p.Y - specs[i].y) * (p.Y - specs[i].y));
                        if (d > sniperMax) sniperMax = d;
                    }
                    else if (specs[i].grp == 1)
                    {
                        bossSumX += p.X;
                        bossCnt++;
                    }
                }
                return (eng.ComputeExactFixedHash(), tun, sniperMax, bossCnt > 0 ? bossSumX / bossCnt : 0);
            }
        }

        [Fact]
        public void ParallelSolver_W1_W2_W4_BitIdentical_And_ZeroWallTunneling()
        {
            var r1 = RunMixedCrowdScenario(workers: 1, insertionOrderMode: 0, localCosmeticCount: 0);
            var r2 = RunMixedCrowdScenario(workers: 2, insertionOrderMode: 0, localCosmeticCount: 0);
            var r4 = RunMixedCrowdScenario(workers: 4, insertionOrderMode: 0, localCosmeticCount: 0);

            Assert.Equal(r1.Hash, r2.Hash);
            Assert.Equal(r1.Hash, r4.Hash);
            Assert.Equal(0, r1.Tunneled);
            Assert.True(r1.SniperMaxDisp < 0.15, $"500x anchored sniper displaced too far: {r1.SniperMaxDisp:F4}");
            Assert.True(r1.BossAvgX > 116.0, $"Giants failed to push forward: {r1.BossAvgX:F2}");
        }

        [Fact]
        public void CreationOrderIndependence_Forward_Reversed_Shuffled_BitIdentical()
        {
            var rFwd = RunMixedCrowdScenario(workers: 4, insertionOrderMode: 0, localCosmeticCount: 0);
            var rRev = RunMixedCrowdScenario(workers: 4, insertionOrderMode: 1, localCosmeticCount: 0);
            var rShf = RunMixedCrowdScenario(workers: 4, insertionOrderMode: 2, localCosmeticCount: 0);

            Assert.Equal(rFwd.Hash, rRev.Hash);
            Assert.Equal(rFwd.Hash, rShf.Hash);
        }

        [Fact]
        public void LocalCosmeticEntities_0x8000_HaveZeroEffectOnSyncedSimulationHash()
        {
            var rClean = RunMixedCrowdScenario(workers: 4, insertionOrderMode: 0, localCosmeticCount: 0);
            var rWithColonists = RunMixedCrowdScenario(workers: 4, insertionOrderMode: 0, localCosmeticCount: 150);

            Assert.Equal(rClean.Hash, rWithColonists.Hash);
        }

        [Fact]
        public void CollisionMaskZero_GateToggle_And_RotatedTrainObb_WorkCorrectly()
        {
            using (var eng = new DeterministicPhysicsEngine { ConfiguredWorkers = 1 })
            {
                // 1. Gate: two pillars + removable center door at X=100..101, Y=98..101
                IntPtr pTop = eng.CreateBody(DXPhysicalShape.Rectangle, 1f, 100.5f, 98.33f, 1f, 0.66f, DXBodyType.Static, null, null);
                IntPtr pBot = eng.CreateBody(DXPhysicalShape.Rectangle, 1f, 100.5f, 100.67f, 1f, 0.66f, DXBodyType.Static, null, null);
                IntPtr door = eng.CreateBody(DXPhysicalShape.Rectangle, 1f, 100.5f, 99.5f, 1f, 3f, DXBodyType.Static, null, null);
                eng.SetCategoryMask(pTop, 8192u); eng.SetCategoryMask(pBot, 8192u); eng.SetCategoryMask(door, 8192u);

                var entUnit = MakeStubEntity(501UL);
                var bodyUnit = MakeStubBody(entUnit, DXPhysicalShape.Circle);
                IntPtr u = eng.CreateBody(DXPhysicalShape.Circle, 1f, 98.5f, 99.5f, 0.30f, 0f, DXBodyType.Dynamic, bodyUnit, entUnit);
                eng.SetCategoryMask(u, 2u);
                eng.SetCollisionMask(u, 1u | 2u | 8192u);

                // Closed gate blocks unit at X <= 100
                for (int s = 0; s < 20; s++) { ApplyMovableForce(eng, u, 105f, 99.5f, 2.5f, 1f); eng.Step(1f / 12f); }
                Assert.True(eng.GetPosition(u).X <= 100.0f, $"Closed gate leaked unit to X={eng.GetPosition(u).X}");

                // StuckOnBuildings (CollisionMask = 0u) passes straight through closed gate!
                eng.SetCollisionMask(u, 0u);
                for (int s = 0; s < 20; s++) { ApplyMovableForce(eng, u, 105f, 99.5f, 2.5f, 1f); eng.Step(1f / 12f); }
                Assert.True(eng.GetPosition(u).X > 101.5f, $"CollisionMask=0 unit stayed blocked at X={eng.GetPosition(u).X}");

                // Reset unit before gate, restore mask, open gate by disposing door -> passes through cleanly
                eng.SetPosition(u, 98.5f, 99.5f);
                eng.SetVelocity(u, 0f, 0f);
                eng.SetCollisionMask(u, 1u | 2u | 8192u);
                eng.DisposeBody(door);
                for (int s = 0; s < 25; s++) { ApplyMovableForce(eng, u, 105f, 99.5f, 2.5f, 1f); eng.Step(1f / 12f); }
                Assert.True(eng.GetPosition(u).X > 102.0f, $"Open gate blocked unit at X={eng.GetPosition(u).X}");

                // 2. Rotated 45-degree dynamic TrainCarriage OBB pushes a zombie out of its footprint
                var entTrain = MakeStubEntity(601UL);
                var bodyTrain = MakeStubBody(entTrain, DXPhysicalShape.Rectangle);
                IntPtr train = eng.CreateBody(DXPhysicalShape.Rectangle, 1000f, 200f, 200f, 4f, 1.5f, DXBodyType.Dynamic, bodyTrain, entTrain);
                eng.SetAngleDegrees(train, 45f);
                eng.SetCategoryMask(train, 2u);
                eng.SetCollisionMask(train, 2u);

                var entZ = MakeStubEntity(602UL);
                var bodyZ = MakeStubBody(entZ, DXPhysicalShape.Circle);
                IntPtr z = eng.CreateBody(DXPhysicalShape.Circle, 1f, 200.4f, 200.1f, 0.30f, 0f, DXBodyType.Dynamic, bodyZ, entZ);
                eng.SetCategoryMask(z, 2u);
                eng.SetCollisionMask(z, 2u);

                PointF zBefore = eng.GetPosition(z);
                for (int s = 0; s < 10; s++) eng.Step(1f / 12f);
                PointF zAfter = eng.GetPosition(z);
                double moved = Math.Sqrt((zAfter.X - zBefore.X) * (zAfter.X - zBefore.X) + (zAfter.Y - zBefore.Y) * (zAfter.Y - zBefore.Y));
                Assert.True(moved > 0.35, $"Rotated OBB TrainCarriage failed to expel overlapping unit (moved={moved:F3})");
            }
        }

        [Fact]
        public void SpatialQueries_RayCast_QueryRadius_QueryArea_And_HandleSafety()
        {
            using (var eng = new DeterministicPhysicsEngine { ConfiguredWorkers = 1 })
            {
                var eWall = MakeStubEntity(100UL);
                var bWall = MakeStubBody(eWall, DXPhysicalShape.Rectangle);
                IntPtr hWall = eng.CreateBody(DXPhysicalShape.Rectangle, 1f, 50f, 50f, 2f, 4f, DXBodyType.Static, bWall, eWall);
                bWall.Handle = hWall;
                eng.SetCategoryMask(hWall, 1u | 8192u);

                var eNone = MakeStubEntity(101UL);
                var bNone = MakeStubBody(eNone, DXPhysicalShape.None);
                IntPtr hNone = eng.CreateBody(DXPhysicalShape.None, 1f, 55f, 50f, 0.5f, 0f, DXBodyType.Dynamic, bNone, eNone);
                bNone.Handle = hNone;

                // Synthetic handle tagging & shape safety (must never AV!)
                Assert.True(DeterministicPhysicsEngine.IsSyntheticHandle(hWall));
                Assert.True(eng.HasShape(hWall));
                Assert.False(eng.HasShape(hNone));

                // Body_GetSize convention: negative height for Rectangle (matches DXPhysicsNative for Physics1uGrid)
                SizeF wallSize = eng.GetSize(hWall);
                Assert.InRange(wallSize.Width, 1.99f, 2.01f);
                Assert.InRange(wallSize.Height, -4.01f, -3.99f);

                // RayCast hits wall on mask 1u, misses on mask 2u, misses outside wall Y span
                DXPhysicBody hit1 = eng.RayCastBody(new PointF(40f, 50f), new PointF(60f, 50f), 1u, out float frac);
                Assert.Same(bWall, hit1);
                Assert.InRange(frac, 0.44f, 0.46f); // wall left edge at 49 -> (49-40)/20 = 0.45

                Assert.Null(eng.RayCastBody(new PointF(40f, 50f), new PointF(60f, 50f), 2u, out _));
                Assert.Null(eng.RayCastBody(new PointF(40f, 55f), new PointF(60f, 55f), 1u, out _));

                // QueryRadius & QueryArea find wall cleanly
                var radHits = new List<DXEntity>();
                eng.QueryRadius(new PointF(51.2f, 50f), 0.5f, 8192u, radHits);
                Assert.Single(radHits);
                Assert.Same(eWall, radHits[0]);

                var areaHits = new List<DXEntity>();
                eng.QueryArea(new RectangleF(48f, 47f, 5f, 5f), 1u, areaHits);
                Assert.Single(areaHits);
                Assert.Same(eWall, areaHits[0]);

                // Disposing invalidates handle generation cleanly
                eng.DisposeBody(hWall);
                Assert.False(eng.HasShape(hWall));
                Assert.Null(eng.RayCastBody(new PointF(40f, 50f), new PointF(60f, 50f), 1u, out _));
            }
        }

        [Fact]
        public void CoopSessionManager_ExperimentalPhysicsOverride_SyncsAndResetsCleanly()
        {
            CoopSessionManager.ApplySyncedExperimentalPhysicsOverride(true);
            Assert.True(CoopSessionManager.ExperimentalPhysicsOverride);
            Assert.True(CoopSessionManager.SyncedDeterministicPhysics);

            CoopSessionManager.StopSession();
            Assert.False(CoopSessionManager.ExperimentalPhysicsOverride);
            Assert.False(CoopSessionManager.SyncedDeterministicPhysics);
        }

        [Fact]
        public void DeterministicPhysics_Phys1DirectAccessors_ParallelForceWriteMatchesSequentialBitExact()
        {
            const int bodyCount = 512;

            ulong RunPass(bool parallelWrite)
            {
                using (var eng = new DeterministicPhysicsEngine { ConfiguredWorkers = 4, Iterations = 8 })
                {
                    var handles = new IntPtr[bodyCount];
                    for (int i = 0; i < bodyCount; i++)
                    {
                        var ent = MakeStubEntity((ulong)(5000 + i));
                        var body = MakeStubBody(ent, DXPhysicalShape.Circle);
                        handles[i] = eng.CreateBody(
                            DXPhysicalShape.Circle, 1.5f + (i % 3) * 0.5f,
                            20f + (i % 32) * 1.1f, 20f + (i / 32) * 1.1f,
                            0.35f, 0f, DXBodyType.Dynamic, body, ent);
                        eng.SetCategoryMask(handles[i], 2u);
                        eng.SetCollisionMask(handles[i], 2u);
                        Assert.True(eng.IsBodyAtRestZeroVelAndForce(handles[i]));
                    }

                    for (int step = 0; step < 20; step++)
                    {
                        Action<int> applyOne = i =>
                        {
                            Assert.True(eng.TryReadStateForPhys1(handles[i], out PointF vel, out float mass, out PointF curF));
                            PointF newF = new PointF(curF.X + (3.0f - vel.X) * mass * 12f, curF.Y + (0.5f - vel.Y) * mass * 12f);
                            Assert.True(eng.WriteForceDirect(handles[i], newF));
                        };

                        if (parallelWrite)
                            System.Threading.Tasks.Parallel.For(0, bodyCount, applyOne);
                        else
                            for (int i = 0; i < bodyCount; i++) applyOne(i);

                        Assert.False(eng.IsBodyAtRestZeroVelAndForce(handles[0]));
                        eng.Step(1f / 12f);
                        Assert.True(eng.TryReadVelFast(handles[0], out PointF v0));
                        Assert.True(v0.X > 0.01f);
                    }
                    return eng.ComputeExactFixedHash();
                }
            }

            ulong seqHash = RunPass(parallelWrite: false);
            ulong parHash = RunPass(parallelWrite: true);
            Assert.Equal(seqHash, parHash);
        }

        private sealed class TestBehData : DXBehaviourData
        {
            public bool TriggerInterrupt;
            public int ExecCount;
            public int CloseCount;
            public readonly List<string> Trace = new List<string>();
        }

        [Fact]
        public void DXBehaviourFixedPriorityRunner_MatchesVanillaSemantics_AndZeroAllocates()
        {
            DXBehaviourFixedPriorityRunner<TestBehData>.ClearCache();

            DXNode<TestBehData> nInterrupt = null;
            DXNode<TestBehData> nFixedAction = null;

            nInterrupt = new DXNode<TestBehData>(d =>
            {
                d.Trace.Add("hi_fixed");
                return d.TriggerInterrupt ? IARes.Success : IARes.Fail;
            }) { IsFixed = true };

            var nNonFixedSibling = new DXNode<TestBehData>(d =>
            {
                d.Trace.Add("non_fixed_should_not_run");
                return IARes.Success;
            }) { IsFixed = false };

            nFixedAction = new DXNode<TestBehData>(
                d =>
                {
                    d.ExecCount++;
                    d.Trace.Add("fixed_exec");
                    return IARes.Running;
                },
                onOpen: d => d.Trace.Add("fixed_open"),
                onClose: d => { d.CloseCount++; d.Trace.Add("fixed_close"); })
            { IsFixed = true };

            var root = new DXNode<TestBehData>(d => IARes.Fail);
            root.AddChild(nInterrupt);
            root.AddChild(nNonFixedSibling);
            root.AddChild(nFixedAction);

            // 1. Compare vanilla vs cached across running + higher-priority fixed interrupt
            var vanillaData = new TestBehData();
            var cachedData = new TestBehData();
            DXBehaviourDataAccessors.SetCurrentFixedNode(vanillaData, nFixedAction);
            DXBehaviourDataAccessors.SetCurrentFixedNode(cachedData, nFixedAction);

            IARes rVan1 = DXBehaviour<TestBehData>.Run(root, vanillaData);
            Assert.True(DXBehaviourFixedPriorityRunner<TestBehData>.TryRunCachedFixed(root, cachedData, out IARes rCac1));
            Assert.Equal(rVan1, rCac1);
            Assert.Equal(vanillaData.Trace, cachedData.Trace);
            Assert.Equal(vanillaData.ExecCount, cachedData.ExecCount);
            Assert.Equal(DXBehaviourDataAccessors.GetOpenNodes(vanillaData).Count, DXBehaviourDataAccessors.GetOpenNodes(cachedData).Count);
            Assert.Same(DXBehaviourDataAccessors.GetCurrentFixedNode(vanillaData), DXBehaviourDataAccessors.GetCurrentFixedNode(cachedData));

            // Trigger higher-priority fixed interrupt -> must close CurrentFixedNode and return Success
            vanillaData.TriggerInterrupt = true;
            cachedData.TriggerInterrupt = true;
            IARes rVan2 = DXBehaviour<TestBehData>.Run(root, vanillaData);
            Assert.True(DXBehaviourFixedPriorityRunner<TestBehData>.TryRunCachedFixed(root, cachedData, out IARes rCac2));
            Assert.Equal(rVan2, rCac2);
            Assert.Equal(vanillaData.Trace, cachedData.Trace);
            Assert.Equal(vanillaData.CloseCount, cachedData.CloseCount);
            Assert.Equal(DXBehaviourDataAccessors.GetOpenNodes(vanillaData).Count, DXBehaviourDataAccessors.GetOpenNodes(cachedData).Count);

            // 2. Verify zero Gen0 allocations across 25,000 steady-state cached evaluations
            var benchData = new TestBehData();
            DXBehaviourDataAccessors.SetCurrentFixedNode(benchData, nFixedAction);
            benchData.Trace.Clear();
            // Replace delegates with trace-free delegates so List<string> doesn't allocate
            nInterrupt.OnExecute = d => IARes.Fail;
            nFixedAction.OnExecute = d => { d.ExecCount++; return IARes.Running; };
            nFixedAction.OnOpen = null;
            nFixedAction.OnClose = null;
            // Warm cache
            DXBehaviourFixedPriorityRunner<TestBehData>.TryRunCachedFixed(root, benchData, out _);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            int gen0Before = GC.CollectionCount(0);
            for (int i = 0; i < 25000; i++)
                DXBehaviourFixedPriorityRunner<TestBehData>.TryRunCachedFixed(root, benchData, out _);
            int gen0After = GC.CollectionCount(0);
            Assert.Equal(gen0Before, gen0After);
        }

        [Fact]
        public void DXBehaviourFixedPriorityCachePatch_ResolvesRealGameTargetMethod()
        {
            // Force game assembly load via GameBridge metadata path
            Assert.NotNull(Core.GameBridge.GameAssembly);
            var target = DXBehaviourFixedPriorityCachePatch.TargetMethod();
            Assert.NotNull(target);
            Assert.Equal("Run", target.Name);
            Assert.Equal(Core.ObfuscatedSymbols.Type_ZXBehaviour, target.DeclaringType?.FullName);

            var orig = HarmonyLib.PatchProcessor.GetOriginalInstructions(target);
            var rewritten = new List<HarmonyLib.CodeInstruction>(DXBehaviourFixedPriorityCachePatch.Transpiler(orig));
            Assert.Contains(rewritten, ci =>
                ci.operand is System.Reflection.MethodInfo mi && mi.Name == nameof(DXBehaviourFixedPriorityCachePatch.RunBaseWithFixedCache));
        }

        [Fact]
        public void DetPhys_EntitiesAtAreaZXEntityPatch_TranspilesOnKeyUpCallSite()
        {
            Core.GameBridge.GameAssembly?.GetType(Core.ObfuscatedSymbols.Type_ZXSystemGameLevel);
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            var target = DetPhys_EntitiesAtAreaZXEntityPatch.TargetMethod();
            Assert.NotNull(target);
            Assert.Equal("OnKeyUp", target.Name);

            var orig = HarmonyLib.PatchProcessor.GetOriginalInstructions(target);
            var rewritten = new List<HarmonyLib.CodeInstruction>(DetPhys_EntitiesAtAreaZXEntityPatch.Transpiler(orig));
            Assert.Contains(rewritten, ci =>
                ci.operand is System.Reflection.MethodInfo mi && mi.Name == nameof(DetPhys_EntitiesAtAreaZXEntityPatch.EntitiesAtAreaZXEntityRedirect));
        }

        [Fact]
        public void CoopSessionManager_ExperimentalParallelLogic_SyncsAndResetsCleanly()
        {
            CoopSessionManager.ApplySyncedExperimentalParallelLogic(true);
            Assert.True(CoopSessionManager.ExperimentalParallelLogic);
            Assert.True(CoopSessionManager.SyncedExperimentalParallelLogic);

            CoopSessionManager.StopSession();
            Assert.False(CoopSessionManager.ExperimentalParallelLogic);
            Assert.False(CoopSessionManager.SyncedExperimentalParallelLogic);
        }

        [Fact]
        public void LockstepClock_ParallelLogicSubWorker_IsThreadStaticIsolated()
        {
            bool prevActive = LockstepClock.LogicTickActive;
            int prevThread = LockstepClock.LogicThreadId;
            try
            {
                LockstepClock.LogicTickActive = true;
                LockstepClock.LogicThreadId = -999999; // neither main nor worker thread matches LogicThreadId
                Assert.False(LockstepClock.IsLogicWorkerActive());

                bool workerSawTrue = false;
                bool otherSawFalse = false;
                var ev = new System.Threading.ManualResetEventSlim(false);
                var t1 = new System.Threading.Thread(() =>
                {
                    LockstepClock.IsParallelLogicSubWorker = true;
                    try
                    {
                        workerSawTrue = LockstepClock.IsLogicWorkerActive();
                        ev.Set();
                        System.Threading.Thread.Sleep(20);
                    }
                    finally
                    {
                        LockstepClock.IsParallelLogicSubWorker = false;
                    }
                });
                t1.Start();
                ev.Wait(1000);
                otherSawFalse = !LockstepClock.IsLogicWorkerActive();
                t1.Join(1000);

                Assert.True(workerSawTrue);
                Assert.True(otherSawFalse);
            }
            finally
            {
                LockstepClock.LogicTickActive = prevActive;
                LockstepClock.LogicThreadId = prevThread;
            }
        }

        [Fact]
        public void QueryRadius_And_QueryArea_GridAccelerated_MatchesBruteForceExact_AndZeroAllocates()
        {
            using (var engGrid = new DeterministicPhysicsEngine())
            using (var engRef = new DeterministicPhysicsEngine())
            {
                engGrid.ConfiguredWorkers = 2;
                engRef.ConfiguredWorkers = 1;

                var rng = new Random(20261220);
                var handlesGrid = new List<IntPtr>();
                var handlesRef = new List<IntPtr>();
                var ents = new List<DXEntity>();

                // Add static walls
                for (int w = 0; w < 24; w++)
                {
                    float wx = 20f + (w % 6) * 14f;
                    float wy = 20f + (w / 6) * 14f;
                    var e = MakeStubEntity(100UL + (ulong)w);
                    var b = MakeStubBody(e, DXPhysicalShape.Rectangle);
                    IntPtr hg = engGrid.CreateBody(DXPhysicalShape.Rectangle, 0f, wx, wy, 2f, 1f, DXBodyType.Static, b, e);
                    IntPtr hr = engRef.CreateBody(DXPhysicalShape.Rectangle, 0f, wx, wy, 2f, 1f, DXBodyType.Static, b, e);
                    engGrid.SetCategoryMask(hg, 1u); engRef.SetCategoryMask(hr, 1u);
                }

                // Add 800 mixed dynamic bodies: regular, large (r=0.72), on-map CollisionMask=0, off-map parked, and rotated rect
                for (int i = 0; i < 800; i++)
                {
                    var e = MakeStubEntity(1000UL + (ulong)i);
                    float x = (i < 750) ? (10f + (float)rng.NextDouble() * 110f) : (-50f - (i % 10));
                    float y = (i < 750) ? (10f + (float)rng.NextDouble() * 110f) : (-50f - (i / 10));
                    bool isLarge = (i >= 700 && i < 720);
                    bool isMaskZero = (i >= 720 && i < 750);
                    float rad = isLarge ? 0.72f : 0.28f;
                    var b = MakeStubBody(e, DXPhysicalShape.Circle);
                    IntPtr hg = engGrid.CreateBody(DXPhysicalShape.Circle, isLarge ? 25f : 1f, x, y, rad, 0f, DXBodyType.Dynamic, b, e);
                    IntPtr hr = engRef.CreateBody(DXPhysicalShape.Circle, isLarge ? 25f : 1f, x, y, rad, 0f, DXBodyType.Dynamic, b, e);
                    uint cat = (i % 2 == 0) ? 4u : 8u;
                    uint col = isMaskZero ? 0u : uint.MaxValue;
                    engGrid.SetCategoryMask(hg, cat); engGrid.SetCollisionMask(hg, col);
                    engRef.SetCategoryMask(hr, cat); engRef.SetCollisionMask(hr, col);
                    if (i < 700)
                    {
                        float vx = (float)(rng.NextDouble() * 4.0 - 2.0);
                        float vy = (float)(rng.NextDouble() * 4.0 - 2.0);
                        engGrid.SetVelocity(hg, vx, vy);
                        engRef.SetVelocity(hr, vx, vy);
                    }
                    ents.Add(e);
                    handlesGrid.Add(hg);
                    handlesRef.Add(hr);
                }

                // Dynamic rotated rect (TrainCarriage)
                var eRect = MakeStubEntity(9999UL);
                var bRect = MakeStubBody(eRect, DXPhysicalShape.Rectangle);
                IntPtr hrg = engGrid.CreateBody(DXPhysicalShape.Rectangle, 1000f, 60f, 60f, 3f, 1.5f, DXBodyType.Dynamic, bRect, eRect);
                IntPtr hrr = engRef.CreateBody(DXPhysicalShape.Rectangle, 1000f, 60f, 60f, 3f, 1.5f, DXBodyType.Dynamic, bRect, eRect);
                engGrid.SetCategoryMask(hrg, 4u); engGrid.SetAngleDegrees(hrg, 35f);
                engRef.SetCategoryMask(hrr, 4u); engRef.SetAngleDegrees(hrr, 35f);

                // Step both identically so engGrid builds its 1x1 dynamic query grid
                for (int step = 0; step < 3; step++)
                {
                    engGrid.Step();
                    engRef.Step();
                }

                // Mutate positions across cell boundaries & collision masks OUTSIDE Step() on both engines
                for (int m = 0; m < 40; m++)
                {
                    int idx = m * 17;
                    float nx = 15f + (float)rng.NextDouble() * 95f;
                    float ny = 15f + (float)rng.NextDouble() * 95f;
                    engGrid.SetPosition(handlesGrid[idx], nx, ny);
                    engRef.SetPosition(handlesRef[idx], nx, ny);
                }
                // Wake 5 off-map bodies onto the map outside Step()
                for (int m = 755; m < 760; m++)
                {
                    engGrid.SetPosition(handlesGrid[m], 45f + (m - 755) * 2f, 45f);
                    engRef.SetPosition(handlesRef[m], 45f + (m - 755) * 2f, 45f);
                    engGrid.SetCollisionMask(handlesGrid[m], uint.MaxValue);
                    engRef.SetCollisionMask(handlesRef[m], uint.MaxValue);
                }

                // Force engRef onto full-scan path via MarkTopologyDirty while engGrid stays on grid-accelerated path
                engRef.MarkTopologyDirty();

                var listGrid = new List<DXEntity>(64);
                var listRef = new List<DXEntity>(64);
                for (int q = 0; q < 80; q++)
                {
                    float cx = 10f + (float)rng.NextDouble() * 110f;
                    float cy = 10f + (float)rng.NextDouble() * 110f;
                    float rad = 1.5f + (float)rng.NextDouble() * 8.5f;
                    uint mask = (q % 3 == 0) ? 13u : ((q % 3 == 1) ? 4u : 12u);

                    listGrid.Clear();
                    listRef.Clear();
                    engGrid.QueryRadius(new PointF(cx, cy), rad, mask, listGrid);
                    engRef.QueryRadius(new PointF(cx, cy), rad, mask, listRef);
                    Assert.Equal(listRef.Count, listGrid.Count);
                    for (int k = 0; k < listRef.Count; k++)
                        Assert.Equal(listRef[k].ID, listGrid[k].ID);

                    var rect = new RectangleF(cx - rad, cy - rad, rad * 2f, rad * 2f);
                    listGrid.Clear();
                    listRef.Clear();
                    engGrid.QueryArea(rect, mask, listGrid);
                    engRef.QueryArea(rect, mask, listRef);
                    Assert.Equal(listRef.Count, listGrid.Count);
                    for (int k = 0; k < listRef.Count; k++)
                        Assert.Equal(listRef[k].ID, listGrid[k].ID);
                }

                // Verify zero Gen0 allocations across 5,000 steady-state QueryRadius + QueryArea calls
                listGrid.Clear();
                engGrid.QueryRadius(new PointF(50f, 50f), 6f, 13u, listGrid);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                int gen0Before = GC.CollectionCount(0);
                for (int i = 0; i < 5000; i++)
                {
                    listGrid.Clear();
                    engGrid.QueryRadius(new PointF(40f + (i & 31), 40f + ((i >> 5) & 31)), 5f, 13u, listGrid);
                }
                int gen0After = GC.CollectionCount(0);
                Assert.Equal(gen0Before, gen0After);
            }
        }

        [Fact]
        public void Precomputed9ColorSolver_DenseWallAndChokepoint_W1_W2_W4_BitExact()
        {
            ulong RunDense(int workers, out int tunneled)
            {
                using (var eng = new DeterministicPhysicsEngine())
                {
                    eng.ConfiguredWorkers = workers;
                    // Build a 1-tile stone wall with a narrow 3-tile chokepoint
                    for (int y = 20; y <= 60; y++)
                    {
                        if (y >= 39 && y <= 41) continue;
                        var we = MakeStubEntity(500UL + (ulong)y);
                        var wb = MakeStubBody(we, DXPhysicalShape.Rectangle);
                        IntPtr wh = eng.CreateBody(DXPhysicalShape.Rectangle, 0f, 50.5f, y + 0.5f, 1f, 1f, DXBodyType.Static, wb, we);
                        eng.SetCategoryMask(wh, 1u);
                        eng.SetCollisionMask(wh, uint.MaxValue);
                    }

                    var dynHandles = new List<IntPtr>(1200);
                    for (int i = 0; i < 1200; i++)
                    {
                        var e = MakeStubEntity(10000UL + (ulong)i);
                        var b = MakeStubBody(e, DXPhysicalShape.Circle);
                        float x = 35f + (i % 15) * 0.85f;
                        float y = 22f + (i / 15) * 0.45f;
                        IntPtr h = eng.CreateBody(DXPhysicalShape.Circle, 1f, x, y, 0.28f, 0f, DXBodyType.Dynamic, b, e);
                        eng.SetCategoryMask(h, 4u);
                        eng.SetCollisionMask(h, uint.MaxValue);
                        dynHandles.Add(h);
                    }

                    for (int step = 0; step < 30; step++)
                    {
                        for (int i = 0; i < dynHandles.Count; i++)
                            ApplyMovableForce(eng, dynHandles[i], 65f, 40.5f, 2.5f, 1f);
                        eng.Step();
                    }

                    tunneled = 0;
                    for (int i = 0; i < dynHandles.Count; i++)
                    {
                        PointF p = eng.GetPosition(dynHandles[i]);
                        if (p.X > 51.0f && (p.Y < 38.5f || p.Y > 42.5f))
                            tunneled++;
                    }
                    return eng.ComputeExactFixedHash();
                }
            }

            ulong h1 = RunDense(1, out int t1);
            ulong h2 = RunDense(2, out int t2);
            ulong h4 = RunDense(4, out int t4);

            Assert.Equal(0, t1);
            Assert.Equal(0, t2);
            Assert.Equal(0, t4);
            Assert.Equal(h1, h2);
            Assert.Equal(h1, h4);
        }

        [Fact]
        public void StaticEntityWithZeroCollisionMask_BlocksNormalAndLargeZombies_AllowsJumpAndCustomFilters()
        {
            using (var eng = new DeterministicPhysicsEngine { ConfiguredWorkers = 1 })
            {
                // Real ZXEntity.BodyCollisionMask returns 0u for ALL Static walls/gates/buildings,
                // while setting CategoryMask to Structure(2048) | DeffensiveStructure(8192).
                var wallEnt = MakeStubEntity(7001UL);
                var wallBody = MakeStubBody(wallEnt, DXPhysicalShape.Rectangle);
                IntPtr wall = eng.CreateBody(DXPhysicalShape.Rectangle, 1f, 50.5f, 50.0f, 1f, 12f, DXBodyType.Static, wallBody, wallEnt);
                eng.SetCategoryMask(wall, 32u | 2048u | 8192u);
                eng.SetCollisionMask(wall, 0u);

                // Destroyed/inside-building static body clears CategoryMask to 0u or 8u -> must NOT block.
                var ghostWall = eng.CreateBody(DXPhysicalShape.Rectangle, 1f, 50.5f, 70.0f, 1f, 12f, DXBodyType.Static, null, null);
                eng.SetCategoryMask(ghostWall, 8u);
                eng.SetCollisionMask(ghostWall, 0u);

                // Custom static body with explicit non-zero CollisionMask (Unit=1024 only) -> must NOT block Zombie.
                var unitOnly = eng.CreateBody(DXPhysicalShape.Rectangle, 1f, 50.5f, 90.0f, 1f, 12f, DXBodyType.Static, null, null);
                eng.SetCategoryMask(unitOnly, 8192u);
                eng.SetCollisionMask(unitOnly, 1024u);

                // Normal zombie (r=0.30, dynCat = 2|2097152, dynCol = 14339) -> blocked by static wall with col=0u.
                var zEnt = MakeStubEntity(7002UL);
                var zBody = MakeStubBody(zEnt, DXPhysicalShape.Circle);
                IntPtr zNorm = eng.CreateBody(DXPhysicalShape.Circle, 1f, 48.5f, 50.0f, 0.30f, 0f, DXBodyType.Dynamic, zBody, zEnt);
                eng.SetCategoryMask(zNorm, 2u | 2097152u);
                eng.SetCollisionMask(zNorm, 14339u);

                // Large boss zombie (r=0.72, SolveStaticFused + SweptClampStatics) -> also blocked.
                var bEnt = MakeStubEntity(7003UL);
                var bBody = MakeStubBody(bEnt, DXPhysicalShape.Circle);
                IntPtr zBoss = eng.CreateBody(DXPhysicalShape.Circle, 25f, 48.0f, 52.5f, 0.72f, 0f, DXBodyType.Dynamic, bBody, bEnt);
                eng.SetCategoryMask(zBoss, 2u | 2097152u);
                eng.SetCollisionMask(zBoss, 14339u);

                // Jumping Harpy (dynCol = 0u) -> must fly straight over the wall.
                var hEnt = MakeStubEntity(7004UL);
                var hBody = MakeStubBody(hEnt, DXPhysicalShape.Circle);
                IntPtr zHarpy = eng.CreateBody(DXPhysicalShape.Circle, 1f, 48.5f, 47.5f, 0.30f, 0f, DXBodyType.Dynamic, hBody, hEnt);
                eng.SetCategoryMask(zHarpy, 2u | 2097152u);
                eng.SetCollisionMask(zHarpy, 0u);

                // Zombie against CategoryMask=8u body -> passes through.
                var gEnt = MakeStubEntity(7005UL);
                var gBody = MakeStubBody(gEnt, DXPhysicalShape.Circle);
                IntPtr zGhost = eng.CreateBody(DXPhysicalShape.Circle, 1f, 48.5f, 70.0f, 0.30f, 0f, DXBodyType.Dynamic, gBody, gEnt);
                eng.SetCategoryMask(zGhost, 2u | 2097152u);
                eng.SetCollisionMask(zGhost, 14339u);

                // Zombie against explicit Unit-only static filter (col=1024u) -> passes through.
                var uEnt = MakeStubEntity(7006UL);
                var uBody = MakeStubBody(uEnt, DXPhysicalShape.Circle);
                IntPtr zFilter = eng.CreateBody(DXPhysicalShape.Circle, 1f, 48.5f, 90.0f, 0.30f, 0f, DXBodyType.Dynamic, uBody, uEnt);
                eng.SetCategoryMask(zFilter, 2u | 2097152u);
                eng.SetCollisionMask(zFilter, 14339u);

                for (int s = 0; s < 35; s++)
                {
                    ApplyMovableForce(eng, zNorm, 56f, 50.0f, 3.0f, 1f);
                    ApplyMovableForce(eng, zBoss, 56f, 52.5f, 4.0f, 25f);
                    ApplyMovableForce(eng, zHarpy, 56f, 47.5f, 5.0f, 1f);
                    ApplyMovableForce(eng, zGhost, 56f, 70.0f, 3.0f, 1f);
                    ApplyMovableForce(eng, zFilter, 56f, 90.0f, 3.0f, 1f);
                    eng.Step(1f / 12f);
                }

                Assert.True(eng.GetPosition(zNorm).X <= 50.0f, $"Normal zombie walked through static wall (col=0u) to X={eng.GetPosition(zNorm).X:F3}");
                Assert.True(eng.GetPosition(zBoss).X <= 50.0f, $"Boss zombie walked through static wall (col=0u) to X={eng.GetPosition(zBoss).X:F3}");
                Assert.True(eng.GetPosition(zHarpy).X > 52.0f, $"Jumping Harpy (dynCol=0u) was blocked at X={eng.GetPosition(zHarpy).X:F3}");
                Assert.True(eng.GetPosition(zGhost).X > 52.0f, $"Zombie was blocked by CategoryMask=8u body at X={eng.GetPosition(zGhost).X:F3}");
                Assert.True(eng.GetPosition(zFilter).X > 52.0f, $"Zombie bypassed explicit non-zero static CollisionMask filter at X={eng.GetPosition(zFilter).X:F3}");
            }
        }

        [Fact]
        public void ShapelessNativeBodyTypeClassification_MatchesBodyGetTypeWithoutShapeDereference()
        {
            Assert.Equal(DXBodyType.Static, DeterministicPhysicsWorld.ClassifyShapelessNativeBody(float.PositiveInfinity, 1f));
            Assert.Equal(DXBodyType.Static, DeterministicPhysicsWorld.ClassifyShapelessNativeBody(float.PositiveInfinity, float.PositiveInfinity));
            Assert.Equal(DXBodyType.Kinematic, DeterministicPhysicsWorld.ClassifyShapelessNativeBody(0f, float.PositiveInfinity));
            Assert.Equal(DXBodyType.Kinematic, DeterministicPhysicsWorld.ClassifyShapelessNativeBody(float.NaN, float.PositiveInfinity));
            Assert.Equal(DXBodyType.Dynamic, DeterministicPhysicsWorld.ClassifyShapelessNativeBody(0f, 1f));
            Assert.Equal(DXBodyType.Dynamic, DeterministicPhysicsWorld.ClassifyShapelessNativeBody(float.NaN, float.NaN));
            Assert.Equal(DXBodyType.None, DeterministicPhysicsWorld.ReadShapelessNativeBodyType(IntPtr.Zero));

            // Simulate a native cpBody buffer whose shapeList (+0x88) is NULL.
            IntPtr fakeBody = System.Runtime.InteropServices.Marshal.AllocHGlobal(0xC0);
            try
            {
                byte[] zeros = new byte[0xC0];
                System.Runtime.InteropServices.Marshal.Copy(zeros, 0, fakeBody, zeros.Length);

                void WriteFloat(int offset, float value) =>
                    System.Runtime.InteropServices.Marshal.WriteInt32(
                        fakeBody, offset, BitConverter.ToInt32(BitConverter.GetBytes(value), 0));

                WriteFloat(0xB0, float.PositiveInfinity);
                WriteFloat(0x10, 1.0f);
                Assert.Equal(DXBodyType.Static, DeterministicPhysicsWorld.ReadShapelessNativeBodyType(fakeBody));

                WriteFloat(0xB0, 0.0f);
                WriteFloat(0x10, float.PositiveInfinity);
                Assert.Equal(DXBodyType.Kinematic, DeterministicPhysicsWorld.ReadShapelessNativeBodyType(fakeBody));

                WriteFloat(0xB0, 0.0f);
                WriteFloat(0x10, 2.5f);
                Assert.Equal(DXBodyType.Dynamic, DeterministicPhysicsWorld.ReadShapelessNativeBodyType(fakeBody));
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(fakeBody);
            }

            // Verify shapeless bodies round-trip cleanly in DeterministicPhysicsEngine with zero masks.
            using (var eng = new DeterministicPhysicsEngine { ConfiguredWorkers = 1 })
            {
                IntPtr h = eng.CreateBody(DXPhysicalShape.None, 1f, 12f, 34f, 0f, 0f, DXBodyType.Dynamic, null, null);
                eng.SetCategoryMask(h, 0u);
                eng.SetCollisionMask(h, 0u);
                Assert.False(eng.HasShape(h));
                Assert.Equal(DXBodyType.Dynamic, eng.GetBodyType(h));
                Assert.Equal(0u, eng.GetCategoryMask(h));
                Assert.Equal(0u, eng.GetCollisionMask(h));
                eng.Step(1f / 12f);
            }
        }

        [Fact]
        public void RayCastBody_HitsDynamicBeforeFirstStep_MovedOutsideStep_AndConcurrentDirtyQueriesAreSafe()
        {
            using (var eng = new DeterministicPhysicsEngine { ConfiguredWorkers = 4 })
            {
                var wallEnt = MakeStubEntity(5001UL);
                var wallBody = MakeStubBody(wallEnt, DXPhysicalShape.Rectangle);
                IntPtr hWall = eng.CreateBody(DXPhysicalShape.Rectangle, 0f, 80f, 50f, 2f, 6f, DXBodyType.Static, wallBody, wallEnt);
                eng.SetCategoryMask(hWall, 1u);
                eng.SetCollisionMask(hWall, 0u);

                var z1Ent = MakeStubEntity(5002UL);
                var z1Body = MakeStubBody(z1Ent, DXPhysicalShape.Circle);
                IntPtr hZ1 = eng.CreateBody(DXPhysicalShape.Circle, 1f, 50f, 50f, 0.4f, 0f, DXBodyType.Dynamic, z1Body, z1Ent);
                eng.SetCategoryMask(hZ1, 4u);
                eng.SetCollisionMask(hZ1, 7u);

                var z2Ent = MakeStubEntity(5003UL);
                var z2Body = MakeStubBody(z2Ent, DXPhysicalShape.Circle);
                IntPtr hZ2 = eng.CreateBody(DXPhysicalShape.Circle, 1f, 60f, 60f, 0.4f, 0f, DXBodyType.Dynamic, z2Body, z2Ent);
                eng.SetCategoryMask(hZ2, 4u);
                eng.SetCollisionMask(hZ2, 0u); // on-map ungridded dynamic body (e.g. mid-jump Harpy)

                // 1. Before the very first Step() (_dynQueryGridValid == false, _staticGridDirty == true,
                //    _dynTopologyDirty == true), concurrent queries from parallel perception / logic workers
                //    must safely rebuild grids and RayCastBody must still detect regular dynamic bodies.
                var exceptions = new System.Collections.Concurrent.ConcurrentBag<Exception>();
                var hitIds = new ulong[8];
                System.Threading.Tasks.Parallel.For(0, 8, w =>
                {
                    try
                    {
                        var hit = eng.RayCastBody(new PointF(40f, 50f), new PointF(70f, 50f), 4u, out float frac);
                        hitIds[w] = (hit?.UserData as DXEntity)?.ID ?? 0UL;
                        var list = new List<DXEntity>();
                        eng.QueryRadius(new PointF(50f, 50f), 3f, 4u, list);
                        if (list.Count != 1 || list[0].ID != 5002UL)
                            throw new Exception($"Unexpected QueryRadius count={list.Count}");
                        list.Clear();
                        eng.QueryArea(new RectangleF(48f, 48f, 4f, 4f), 4u, list);
                        if (list.Count != 1 || list[0].ID != 5002UL)
                            throw new Exception($"Unexpected QueryArea count={list.Count}");
                    }
                    catch (Exception ex)
                    {
                        exceptions.Add(ex);
                    }
                });
                Assert.Empty(exceptions);
                for (int w = 0; w < 8; w++)
                    Assert.Equal(5002UL, hitIds[w]);

                // 2. Step once so _dynQueryGridValid becomes true; verify both on-map CollisionMask==0u bodies
                //    and bodies moved across cells outside Step() via SetPosition are hit by RayCastBody.
                eng.Step(1f / 12f);

                var hitUngridded = eng.RayCastBody(new PointF(55f, 60f), new PointF(65f, 60f), 4u, out _);
                Assert.NotNull(hitUngridded);
                Assert.Equal(5003UL, (hitUngridded.UserData as DXEntity)?.ID);

                eng.SetPosition(hZ1, 25f, 25f);
                var hitMoved = eng.RayCastBody(new PointF(20f, 25f), new PointF(30f, 25f), 4u, out _);
                Assert.NotNull(hitMoved);
                Assert.Equal(5002UL, (hitMoved.UserData as DXEntity)?.ID);
            }
        }

        private sealed class FakeModLoaderPhysicBody
        {
            public bool Registered { get; }
            public DXEntity GameEntity { get; }

            private FakeModLoaderPhysicBody(bool register = true)
            {
                Registered = register;
            }

            private FakeModLoaderPhysicBody(DXEntity entity) : this(true)
            {
                GameEntity = entity;
            }
        }

        [Fact]
        public void ConstructBody_HandlesVanillaAndModLoaderBoolRegisterCtor_WithoutObjectFallback()
        {
            // Vanilla DXPhysicBody must resolve declared () and (DXEntity), never System.Object..ctor().
            DeterministicPhysicsBodyReflection.ResolveConstructors(
                typeof(DXPhysicBody),
                out var vEntity,
                out var vEmpty,
                out var vBool);
            Assert.NotNull(vEntity);
            Assert.Equal(typeof(DXPhysicBody), vEntity.DeclaringType);
            Assert.NotNull(vEmpty);
            Assert.Equal(typeof(DXPhysicBody), vEmpty.DeclaringType);
            Assert.Null(vBool);

            // TABModLoader v1.1.9 replaces DXPhysicBody() with DXPhysicBody(bool register = true).
            DeterministicPhysicsBodyReflection.ResolveConstructors(
                typeof(FakeModLoaderPhysicBody),
                out var mEntity,
                out var mEmpty,
                out var mBool);
            Assert.Null(mEmpty);
            Assert.NotNull(mBool);
            Assert.Equal(typeof(FakeModLoaderPhysicBody), mBool.DeclaringType);
            Assert.NotNull(mEntity);
            Assert.Equal(typeof(FakeModLoaderPhysicBody), mEntity.DeclaringType);

            var nullUserBody = (FakeModLoaderPhysicBody)DeterministicPhysicsBodyReflection.InvokeConstructBody(
                null, typeof(FakeModLoaderPhysicBody), mEntity, mEmpty, mBool);
            Assert.True(nullUserBody.Registered);
            Assert.Null(nullUserBody.GameEntity);

            var ent = MakeStubEntity(777UL);
            var entBody = (FakeModLoaderPhysicBody)DeterministicPhysicsBodyReflection.InvokeConstructBody(
                ent, typeof(FakeModLoaderPhysicBody), mEntity, mEmpty, mBool);
            Assert.True(entBody.Registered);
            Assert.Same(ent, entBody.GameEntity);

            Assert.Throws<MissingMethodException>(() =>
                DeterministicPhysicsBodyReflection.InvokeConstructBody(
                    null, typeof(FakeModLoaderPhysicBody), mEntity, null, null));
        }
    }
}
