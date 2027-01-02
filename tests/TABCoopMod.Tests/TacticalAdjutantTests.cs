using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using TABCoopMod.AI;
using TABCoopMod.Core;
using TABCoopMod.Sync;
using TABCoopMod.UI;
using Xunit;

namespace TABCoopMod.Tests
{
    public sealed class TacticalAdjutantTests
    {
        private static string FindGoldenFixturePath()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            for (int depth = 0; depth < 7 && !string.IsNullOrEmpty(dir); depth++)
            {
                string cand = Path.Combine(dir, "tests", "TABCoopMod.Tests", "Fixtures", "micro_v11f_golden.bin");
                if (File.Exists(cand)) return cand;
                string candLocal = Path.Combine(dir, "Fixtures", "micro_v11f_golden.bin");
                if (File.Exists(candLocal)) return candLocal;
                dir = Path.GetDirectoryName(dir);
            }
            throw new FileNotFoundException("Could not locate Fixtures/micro_v11f_golden.bin");
        }

        [Fact]
        public void TacticalMicroPolicyNet_V11fPureVanillaWeights_MatchOnnxRuntimeGoldenOutputs()
        {
            TacticalMicroPolicyNet net = TacticalMicroPolicyNet.Default;
            Assert.NotNull(net);
            Assert.Equal(4u, net.BinaryFormatVersion);
            Assert.Equal(55, net.SelfFeatureDim);
            Assert.True(net.SupportsVanilla55);
            Assert.Equal(823796, net.ParameterCount);

            byte[] raw = File.ReadAllBytes(FindGoldenFixturePath());
            using (var ms = new MemoryStream(raw))
            using (var br = new BinaryReader(ms))
            {
                byte[] magic = br.ReadBytes(4);
                Assert.Equal((byte)'T', magic[0]);
                Assert.Equal((byte)'B', magic[1]);
                Assert.Equal((byte)'M', magic[2]);
                Assert.Equal((byte)'G', magic[3]);

                uint version = br.ReadUInt32();
                Assert.Equal(4u, version);

                int n = (int)br.ReadUInt32();
                Assert.Equal(16, n);

                float[] sf = ReadFloats(br, n * net.SelfFeatureDim);
                float[] et = ReadFloats(br, n * TacticalMicroPolicyNet.KEnemy * TacticalMicroPolicyNet.EnemyFeatDim);
                bool[] em = ReadBools(br, n * TacticalMicroPolicyNet.KEnemy);
                float[] at = ReadFloats(br, n * TacticalMicroPolicyNet.KAlly * TacticalMicroPolicyNet.AllyFeatDim);
                bool[] am = ReadBools(br, n * TacticalMicroPolicyNet.KAlly);
                float[] bt = ReadFloats(br, n * TacticalMicroPolicyNet.KBldg * TacticalMicroPolicyNet.BldgFeatDim);
                bool[] bm = ReadBools(br, n * TacticalMicroPolicyNet.KBldg);

                float[] expectedCmd = ReadFloats(br, n * TacticalMicroPolicyNet.NumCommands);
                float[] expectedMove = ReadFloats(br, n * 2);
                float[] expectedAtk = ReadFloats(br, n * 2);

                float[] actualCmd = new float[n * TacticalMicroPolicyNet.NumCommands];
                float[] actualMove = new float[n * 2];
                float[] actualAtk = new float[n * 2];
                var ws = new TacticalMicroPolicyNet.Workspace();
                net.EvaluateBatchAllOutputs(n, sf, et, em, at, am, bt, bm, actualCmd, actualMove, actualAtk, ws);

                float maxCmdDiff = MaxAbsDiff(expectedCmd, actualCmd);
                float maxMoveDiff = MaxAbsDiff(expectedMove, actualMove);
                float maxAtkDiff = MaxAbsDiff(expectedAtk, actualAtk);

                Assert.True(maxCmdDiff < 1e-4f, $"Expected max cmd_logits diff < 1e-4 vs ORT, got {maxCmdDiff:E6}");
                Assert.True(maxMoveDiff < 1e-4f, $"Expected max move_dxdy diff < 1e-4 vs ORT, got {maxMoveDiff:E6}");
                Assert.True(maxAtkDiff < 1e-4f, $"Expected max atk_dxdy diff < 1e-4 vs ORT, got {maxAtkDiff:E6}");
            }
        }

        [Fact]
        public void TacticalMicroPolicyNet_V9b_Hierarchical6MapDecoder_EliminatesFlat21Dilution()
        {
            float[] logits = new float[TacticalMicroPolicyNet.NumCommands];
            logits[TacticalMicroPolicyNet.CmdStop] = 1.8f;
            logits[TacticalMicroPolicyNet.CmdMoveTo] = -1.0f;
            logits[TacticalMicroPolicyNet.CmdAttackMove] = -1.0f;
            logits[TacticalMicroPolicyNet.CmdSetStrongest] = -10000f;
            logits[TacticalMicroPolicyNet.CmdSetNearest] = -2.0f;

            // 16 valid FocusEnemy slots each around ~0.5 (flat-21 argmax would pick Stop=1.8,
            // whereas Hierarchical-6 logsumexp sums them to ~0.5 + ln(16) ~= 3.27 > 1.8 and picks slot 7!)
            for (int sl = 0; sl < TacticalMicroPolicyNet.KEnemy; sl++)
                logits[TacticalMicroPolicyNet.CmdFocusEnemy0 + sl] = 0.5f;
            logits[TacticalMicroPolicyNet.CmdFocusEnemy0 + 7] = 0.9f;

            int cmd = TacticalMicroPolicyNet.DecodeHierarchical6MapCommand(logits, 0);
            Assert.Equal(TacticalMicroPolicyNet.CmdFocusEnemy0 + 7, cmd);

            // When all FocusEnemy slots are masked (<= -500), falls back cleanly to base class argmax (Stop)
            for (int sl = 0; sl < TacticalMicroPolicyNet.KEnemy; sl++)
                logits[TacticalMicroPolicyNet.CmdFocusEnemy0 + sl] = -10000f;

            int cmdNoFocus = TacticalMicroPolicyNet.DecodeHierarchical6MapCommand(logits, 0);
            Assert.Equal(TacticalMicroPolicyNet.CmdStop, cmdNoFocus);
        }

        [Fact]
        public void TacticalMicroPolicyNet_V9b_RespondsToWatchedAggroTargetChannelsAndPriorityLegality()
        {
            TacticalMicroPolicyNet net = TacticalMicroPolicyNet.Default;
            var ws = new TacticalMicroPolicyNet.Workspace();

            float[] sf = new float[net.SelfFeatureDim];
            sf[0] = 1f;       // Ranger
            sf[4] = 0.60f;    // 60% HP
            sf[7] = 0f;       // Nearest priority active -> SetNearest masked, SetStrongest legal
            sf[8] = 1f;
            sf[9] = 10f / 28f;
            sf[10] = -10f / 28f; // CC 10c West (-X)
            for (int r = 0; r < TacticalMicroPolicyNet.NRays; r++) sf[13 + r] = 1f;
            sf[29 + TacticalMicroPolicyNet.GoalPatrolDefend] = 1f;
            sf[33] = -10f / 28f;
            sf[35] = 10f / 28f;
            sf[36] = 0.5f;
            sf[41] = 1f;
            sf[42] = 1f / 30f;
            sf[44] = 0.5f;
            sf[45] = 6f / 20f;
            sf[49] = 1f; // Calm wave countdown

            float[] et = new float[TacticalMicroPolicyNet.KEnemy * TacticalMicroPolicyNet.EnemyFeatDim];
            bool[] em = new bool[TacticalMicroPolicyNet.KEnemy];
            em[0] = true;
            et[0] = 2.5f / 24f; // Runner 2.5c East (+X)
            et[2] = 2.5f / 24f;
            et[3] = 1f / 7f;    // Runner
            et[4] = 1f;
            et[5] = 1f;         // Awake
            et[6] = 1f;         // Watched
            et[7] = 2f / 10f;
            et[8] = -1.75f / 5f;
            et[10] = 6f / 20f;

            float[] at = new float[TacticalMicroPolicyNet.KAlly * TacticalMicroPolicyNet.AllyFeatDim];
            bool[] am = new bool[TacticalMicroPolicyNet.KAlly];
            float[] bt = new float[TacticalMicroPolicyNet.KBldg * TacticalMicroPolicyNet.BldgFeatDim];
            bool[] bm = new bool[TacticalMicroPolicyNet.KBldg];
            bm[0] = true;
            bt[0] = -10f / 24f;
            bt[2] = 10f / 24f;
            bt[3] = 1f;
            bt[5] = 1f;
            bt[6] = 12f / 20f;

            // Case 1: ch12 = 1 (Runner is chasing ME)
            et[12] = 1f;
            et[13] = 0f;
            float[] logitsChaseMe = new float[TacticalMicroPolicyNet.NumCommands];
            net.EvaluateUnitAllOutputs(sf, 0, et, 0, em, 0, at, 0, am, 0, bt, 0, bm, 0, logitsChaseMe, 0, out float mvX1, out float mvY1, out _, out _, ws);

            // Built-in sf[7] legality check: Nearest is masked (-10000), Strongest is unmasked
            Assert.True(logitsChaseMe[TacticalMicroPolicyNet.CmdSetNearest] < -9000f);
            Assert.True(logitsChaseMe[TacticalMicroPolicyNet.CmdSetStrongest] > -1000f);

            // Case 2: ch13 = 1 (Runner is biting a building, NOT chasing me)
            et[12] = 0f;
            et[13] = 1f;
            float[] logitsBiteBldg = new float[TacticalMicroPolicyNet.NumCommands];
            net.EvaluateUnitAllOutputs(sf, 0, et, 0, em, 0, at, 0, am, 0, bt, 0, bm, 0, logitsBiteBldg, 0, out float mvX2, out float mvY2, out _, out _, ws);

            // Policy outputs MUST meaningfully respond to ch12 vs ch13 (both command logits & precision move vectors)
            float deltaLogits = MaxAbsDiff(logitsChaseMe, logitsBiteBldg);
            float deltaMove = (float)Math.Sqrt((mvX1 - mvX2) * (mvX1 - mvX2) + (mvY1 - mvY2) * (mvY1 - mvY2));
            Assert.True(deltaLogits > 1e-3f || deltaMove > 1e-3f,
                $"Expected Micro v9b to respond to ch12/ch13 aggro channels (deltaLogits={deltaLogits:E4}, deltaMove={deltaMove:E4})");

            // Flip sf[7]=1 (Strongest active) -> SetStrongest masked, SetNearest legal
            sf[7] = 1f;
            float[] logitsStrong = new float[TacticalMicroPolicyNet.NumCommands];
            net.EncodeUnit(sf, 0, et, 0, em, 0, at, 0, am, 0, bt, 0, bm, 0, logitsStrong, 0, ws);
            Assert.True(logitsStrong[TacticalMicroPolicyNet.CmdSetStrongest] < -9000f);
            Assert.True(logitsStrong[TacticalMicroPolicyNet.CmdSetNearest] > -1000f);

            // 55-dim vanilla veteran/Titan channels (sf[52..54]) actively influence policy logits
            sf[7] = 0f;
            sf[54] = 1f; // Veteran Ranger
            float[] logitsVet = new float[TacticalMicroPolicyNet.NumCommands];
            net.EncodeUnit(sf, 0, et, 0, em, 0, at, 0, am, 0, bt, 0, bm, 0, logitsVet, 0, ws);
            Assert.True(MaxAbsDiff(logitsBiteBldg, logitsVet) > 1e-4f,
                "Expected 55-dim Micro v11f policy to respond to Veteran channel sf[54].");
        }

        [Fact]
        public void NaturalChokeDetector_StrictlyRespectsFogOfWar_AndSnapsExploredBottlenecks()
        {
            const int N = 128;
            var origin = new PointF(64f, 64f);

            bool IsBlocked(int x, int y)
            {
                if (x >= 77 && x <= 83 && (y <= 60 || y >= 68))
                    return true;
                return false;
            }

            var hiddenChokes = NaturalChokeDetector.ExtractFogHonestNaturalChokes(
                N,
                origin,
                isExploredCell: (x, y) => x < 74,
                isBlockedCell: IsBlocked);
            Assert.Empty(hiddenChokes);

            var exploredChokes = NaturalChokeDetector.ExtractFogHonestNaturalChokes(
                N,
                origin,
                isExploredCell: (x, y) => x <= 92,
                isBlockedCell: IsBlocked);
            Assert.NotEmpty(exploredChokes);
            Assert.Contains(exploredChokes, c => c.X >= 76f && c.X <= 84f && Math.Abs(c.Y - 64f) <= 2.5f && c.Width <= 9.0f);

            var outerR = new float[] { 8f, 8f, 8f, 8f, 8f, 8f, 8f };
            var snapped = NaturalChokeDetector.SnapSectorAnchorsToNaturalChokes(exploredChokes, outerR, 7, maxAnchorRadius: 28f);
            Assert.Contains(snapped, s => s.HasValue && Math.Abs(s.Value.Y - 64f) <= 2.5f);
        }

        [Fact]
        public void Compute16RayPassability_Encodes3TierFogAnd4ProbeSolidBuildingHits()
        {
            const int N = 128;
            var uPos = new PointF(64f, 64f);
            float[] rays = new float[TacticalMicroPolicyNet.NRays];

            // dir=0 (+X): open watched street -> 1.00
            // dir=4 (+Y, 90 deg): solid buildings hitting probes at 1.5c and 3.5c (2/4 clear = 0.50) in watched vision -> 0.50
            // dir=8 (-X, 180 deg): explored gray fog (not watched) -> 0.45
            // dir=12 (-Y, 270 deg): unexplored black fog -> 0.30
            var solidObs = new List<TacticalAdjutantManager.SolidBldgObstacle>
            {
                new TacticalAdjutantManager.SolidBldgObstacle { X = 64f, Y = 65.5f, RadiusSq = 1.82f },
                new TacticalAdjutantManager.SolidBldgObstacle { X = 64f, Y = 67.5f, RadiusSq = 1.82f }
            };

            TacticalAdjutantManager.Compute16RayPassability(
                uPos,
                N,
                isTerrainPassable: (x, y) => true,
                isExplored: (x, y) => y >= 61, // -Y (y < 61) is unexplored black fog
                isWatched: (x, y) => x >= 61 && y >= 61, // -X (x < 61) is explored gray fog
                solidObstacles: solidObs,
                outBuf: rays,
                outOffset: 0);

            Assert.InRange(rays[0], 0.99f, 1.01f);   // Bright open street
            Assert.InRange(rays[4], 0.49f, 0.51f);   // 2 of 4 probes hit solid buildings -> 0.50
            Assert.InRange(rays[8], 0.44f, 0.46f);   // Explored gray fog -> 0.45
            Assert.InRange(rays[12], 0.29f, 0.31f);  // Unexplored black fog -> 0.30
            Assert.True(rays[0] > rays[4] && rays[4] > rays[8] && rays[8] > rays[12]);
        }

        [Fact]
        public void SelectTopBuildingsV7_PrioritizesThreatenedAndCivilOctants_ExcludesVisionTowers()
        {
            var origin = new PointF(64f, 64f);
            var bldgs = new List<TacticalAdjutantManager.BldgObsItem>();
            // 18 inner Tents in the East octant + 1 outer RadarTower at +22c East + 1 bitten Tent at +6c South + 1 outer Sawmill at -16c West
            for (int i = 0; i < 18; i++)
            {
                bldgs.Add(new TacticalAdjutantManager.BldgObsItem
                {
                    Id = (ulong)(100 + i),
                    TypeName = "TentHouse",
                    X = 70f + (i % 4),
                    Y = 64f,
                    HpRatio = 1f,
                    UnderAtk = 0f,
                    KindCode = 0f
                });
            }
            // Unmanned neutral RadarTower at r=22c East (must NOT get +45 civil octant boost!)
            bldgs.Add(new TacticalAdjutantManager.BldgObsItem
            {
                Id = 300,
                TypeName = "RadarTower",
                X = 86f,
                Y = 64f,
                HpRatio = 1f,
                UnderAtk = 0f,
                KindCode = 0f
            });
            // Bitten Tent in South octant (UnderAtk = 1.0 -> MUST rank #1 immediately after CC!)
            bldgs.Add(new TacticalAdjutantManager.BldgObsItem
            {
                Id = 400,
                TypeName = "TentHouse",
                X = 64f,
                Y = 70f,
                HpRatio = 0.65f,
                UnderAtk = 1.0f,
                KindCode = 0f
            });
            // Lone outer Sawmill in West octant (gets +45 octant anti-blindness boost!)
            bldgs.Add(new TacticalAdjutantManager.BldgObsItem
            {
                Id = 500,
                TypeName = "Sawmill",
                X = 48f,
                Y = 64f,
                HpRatio = 1f,
                UnderAtk = 0f,
                KindCode = 0f
            });

            var bPos = new PointF[TacticalMicroPolicyNet.KBldg];
            var bHpR = new float[TacticalMicroPolicyNet.KBldg];
            var bUAtk = new float[TacticalMicroPolicyNet.KBldg];
            var bKind = new float[TacticalMicroPolicyNet.KBldg];
            var bMask = new bool[TacticalMicroPolicyNet.KBldg];
            var bMinEd = new float[TacticalMicroPolicyNet.KBldg];

            TacticalAdjutantManager.SelectTopBuildingsV7(
                origin, 1.0f, 0.0f, bldgs, null, null, null,
                bPos, bHpR, bUAtk, bKind, bMask, bMinEd);

            // Slot 0 is CC, all 16 slots populated
            Assert.Equal(origin, bPos[0]);
            Assert.Equal(1.0f, bKind[0]);
            for (int b = 0; b < TacticalMicroPolicyNet.KBldg; b++)
                Assert.True(bMask[b]);

            // Slot 1 MUST be the bitten Tent (UnderAtk=1.0 -> score > 145)
            Assert.Equal(new PointF(64f, 70f), bPos[1]);
            Assert.Equal(1.0f, bUAtk[1]);

            // West Sawmill must rank in top 3 thanks to +45 octant anti-blindness boost
            bool foundWestSawmillInTop4 = false;
            for (int b = 1; b <= 3; b++)
                if (bPos[b] == new PointF(48f, 64f)) foundWestSawmillInTop4 = true;
            Assert.True(foundWestSawmillInTop4);

            // RadarTower must NOT outrank the civil octant leaders (East Tent + West Sawmill + South Bitten Tent)
            Assert.NotEqual(new PointF(86f, 64f), bPos[1]);
            Assert.NotEqual(new PointF(86f, 64f), bPos[2]);
            Assert.NotEqual(new PointF(86f, 64f), bPos[3]);

            // Narrow-blurred senseHalo bldgApproachDist tightens bMinED on civil buildings & CC (ignores vision towers!)
            var appMap = new Dictionary<ulong, float>
            {
                [999UL] = 6.2f, // CC approach
                [500UL] = 4.5f, // West Sawmill approach
                [300UL] = 2.0f  // RadarTower (vision tower) must NOT tighten via civil bldgApproach!
            };
            TacticalAdjutantManager.SelectTopBuildingsV7(
                origin, 1.0f, 0.0f, bldgs, null, null, null,
                bPos, bHpR, bUAtk, bKind, bMask, bMinEd, appMap, originId: 999UL);
            Assert.InRange(bMinEd[0], 6.19f, 6.21f);
            bool sawWestWithApproach = false;
            for (int b = 1; b < TacticalMicroPolicyNet.KBldg; b++)
            {
                if (bPos[b] == new PointF(48f, 64f))
                {
                    Assert.InRange(bMinEd[b], 4.49f, 4.51f);
                    sawWestWithApproach = true;
                }
                if (bPos[b] == new PointF(86f, 64f))
                    Assert.True(bMinEd[b] > 900f);
            }
            Assert.True(sawWestWithApproach);
        }

        [Fact]
        public void ComputeNextShotWakeRisk_EncodesMarginalVanillaHearingAndDeafGiant()
        {
            // 1. Deaf Giant (EType=6) & already-awake Runner produce 0 wake risk
            var safeEnemies = new List<TacticalAdjutantManager.EnemyObsItem>
            {
                new TacticalAdjutantManager.EnemyObsItem { X = 60f, Y = 50f, EType = 6, Awake = false },
                new TacticalAdjutantManager.EnemyObsItem { X = 54f, Y = 50f, EType = 1, Awake = true }
            };
            float riskSafe = TacticalAdjutantManager.ComputeNextShotWakeRisk(50f, 50f, 15f, 10f, 1.0f, safeEnemies);
            Assert.Equal(0f, riskSafe);

            // 2. Sleeping Mutant (EType=5, risk_w=5.0, alpha=10.0) at 16c: Sniper > Ranger, Desert > Temperate
            var mutantOnly = new List<TacticalAdjutantManager.EnemyObsItem>
            {
                new TacticalAdjutantManager.EnemyObsItem { X = 66f, Y = 50f, EType = 5, Awake = false }
            };
            float rangerRisk = TacticalAdjutantManager.ComputeNextShotWakeRisk(50f, 50f, 2f, 1f, 1.0f, mutantOnly);
            float sniperRisk = TacticalAdjutantManager.ComputeNextShotWakeRisk(50f, 50f, 2f, 10f, 1.0f, mutantOnly);
            float desertRisk = TacticalAdjutantManager.ComputeNextShotWakeRisk(50f, 50f, 2f, 10f, 1.3f, mutantOnly);
            Assert.True(rangerRisk > 0f);
            Assert.True(sniperRisk > rangerRisk);
            Assert.True(desertRisk > sniperRisk);

            // 3. Marginal wake delta under loud ambient building-bite siren:
            // When ambient noise already saturates p_cur=1.0 for a nearby Runner (d=5c, alpha=3, coef=0.024 -> la>=42 => p_cur=1.0),
            // a silent Ranger firing (+1) has ZERO marginal wake delta instead of being scared into fleeing!
            var nearRunner = new List<TacticalAdjutantManager.EnemyObsItem>
            {
                new TacticalAdjutantManager.EnemyObsItem { X = 55f, Y = 50f, EType = 1, Awake = false }
            };
            float marginalUnderSiren = TacticalAdjutantManager.ComputeNextShotWakeRisk(50f, 50f, 50f, 1f, 1.0f, nearRunner);
            Assert.Equal(0f, marginalUnderSiren);

            // 4. Exact vanilla DoomVillage ActivityAwareness = 5.0 (d=10c, laCur=0, shotAct=10 -> p_next=0.10, riskW=5.0 -> exp=0.50 -> ln(1+2)/2.5)
            var doomOnly = new List<TacticalAdjutantManager.EnemyObsItem>
            {
                new TacticalAdjutantManager.EnemyObsItem { X = 60f, Y = 50f, EType = 7, Awake = false }
            };
            float doomRisk = TacticalAdjutantManager.ComputeNextShotWakeRisk(50f, 50f, 0f, 10f, 1.3f, doomOnly);
            float expectedDoom = (float)(Math.Log(1.0 + 0.50 * 4.0) / 2.5);
            Assert.InRange(doomRisk, expectedDoom - 1e-4f, expectedDoom + 1e-4f);

            // 5. Narrow-blurred unexplored acoustic halo (<= 26c cap): hidden sleeping Mutant at 20c raises marginal wake risk,
            //    while a hidden Giant (deaf) or a Mutant beyond 26c produces zero wake risk!
            var haloNearMutant = new List<TacticalAdjutantManager.HaloSleeperItem>
            {
                new TacticalAdjutantManager.HaloSleeperItem { X = 70f, Y = 50f, EType = 5 }, // 20c <= 26c
                new TacticalAdjutantManager.HaloSleeperItem { X = 60f, Y = 50f, EType = 6 }  // Giant (deaf)
            };
            var haloTooFar = new List<TacticalAdjutantManager.HaloSleeperItem>
            {
                new TacticalAdjutantManager.HaloSleeperItem { X = 78f, Y = 50f, EType = 5 }  // 28c > 26c cap
            };
            float haloRiskNear = TacticalAdjutantManager.ComputeNextShotWakeRisk(50f, 50f, 0f, 10f, 1.0f, null, haloNearMutant);
            float haloRiskFar = TacticalAdjutantManager.ComputeNextShotWakeRisk(50f, 50f, 0f, 10f, 1.0f, null, haloTooFar);
            Assert.True(haloRiskNear > 0.25f, $"Expected unexplored halo Mutant at 20c to raise sf[51], got {haloRiskNear:F4}");
            Assert.Equal(0f, haloRiskFar);
        }

        [Fact]
        public void ComputeBldgPathDetour_RoutesAroundMountainRidgeAndSkipsBfsWhenOpen()
        {
            const int N = 128;
            var bPos = new PointF(70f, 64f);
            var units = new[] { new PointF(58f, 64f), new PointF(74f, 64f) };
            var cache = new Dictionary<int, TacticalAdjutantManager.CachedBldgPathField>();

            // 1. Open terrain: straight-line ray passes -> returns false with exact Euclidean distance & zero cache entries
            bool blkOpen = TacticalAdjutantManager.ComputeBldgPathDetour(
                bPos, units, N, (x, y) => true, 1000L, cache,
                out float[] openDists, out PointF[] openDirs, out bool[] openBlk);
            Assert.False(blkOpen);
            Assert.Empty(cache);
            Assert.InRange(openDists[0], 11.99f, 12.01f);
            Assert.InRange(openDirs[0].X, 0.99f, 1.01f);
            Assert.False(openBlk[0]);

            // 2. Vertical mountain ridge at x=64, y=58..69 blocking unit 0 (58,64) from building (70,64),
            //    while unit 1 (74,64) has a clear line of sight on the East side of the ridge!
            bool IsPassable(int x, int y) => !(x == 64 && y >= 58 && y <= 69);

            bool blkRidge = TacticalAdjutantManager.ComputeBldgPathDetour(
                bPos, units, N, IsPassable, 1000L, cache,
                out float[] ridgeDists, out PointF[] ridgeDirs, out bool[] ridgeBlk);
            Assert.True(blkRidge);
            Assert.Single(cache);
            Assert.True(ridgeBlk[0]);
            Assert.False(ridgeBlk[1]);
            Assert.True(ridgeDists[0] > 15.0f, $"Expected around-ridge path distance > 15c (vs 12c Euclidean), got {ridgeDists[0]:F2}");
            Assert.True(Math.Abs(ridgeDirs[0].Y) > 0.30f, $"Expected detour heading around ridge tip (|dy| > 0.30), got ({ridgeDirs[0].X:F2}, {ridgeDirs[0].Y:F2})");
            Assert.InRange(ridgeDists[1], 3.99f, 4.01f);

            // 3. Cached query within 15s TTL reuses the distance field and returns identical results
            bool blkCached = TacticalAdjutantManager.ComputeBldgPathDetour(
                bPos, units, N, IsPassable, 5000L, cache,
                out float[] cachedDists, out PointF[] cachedDirs, out _);
            Assert.True(blkCached);
            Assert.Equal(ridgeDists[0], cachedDists[0]);
            Assert.Equal(ridgeDirs[0], cachedDirs[0]);
        }

        [Fact]
        public void ComputeBuildingHpRatio_SupportsBothLegacyAndVanillaDeffensesLife()
        {
            // Legacy 52-dim (v9b/v10g): plain hp / maxHp
            Assert.InRange(TacticalAdjutantManager.ComputeBuildingHpRatio("TentHouse", 45, 60f, false), 0.749f, 0.751f);
            Assert.InRange(TacticalAdjutantManager.ComputeBuildingHpRatio("CommandCenter", 2500, 5000f, false), 0.499f, 0.501f);

            // Pure-vanilla 55-dim (v11+): exact DeffensesLife remaining ratio (1.0 full -> 0.0 at infection threshold!)
            Assert.InRange(TacticalAdjutantManager.ComputeBuildingHpRatio("TentHouse", 60, 60f, true), 0.999f, 1.001f);
            Assert.InRange(TacticalAdjutantManager.ComputeBuildingHpRatio("TentHouse", 52, 60f, true), 0.46f, 0.47f); // (52-45)/15
            Assert.Equal(0f, TacticalAdjutantManager.ComputeBuildingHpRatio("TentHouse", 45, 60f, true));             // 15 dmg = infected!
            Assert.InRange(TacticalAdjutantManager.ComputeBuildingHpRatio("CommandCenter", 3750, 5000f, true), 0.499f, 0.501f);
            Assert.Equal(0f, TacticalAdjutantManager.ComputeBuildingHpRatio("CommandCenter", 2500, 5000f, true));     // 2500 dmg = infected!
        }

        [Fact]
        public void WriteEnemyToken_AndApplyV9AtomicSlotMasks_EnforceFogHonestyAndPlayerLeash()
        {
            const ulong UnitId = 1001UL;
            const ulong BldgId = 5001UL;
            var bldgIds = new HashSet<ulong> { BldgId };
            float[] et = new float[TacticalMicroPolicyNet.KEnemy * TacticalMicroPolicyNet.EnemyFeatDim];
            bool[] em = new bool[TacticalMicroPolicyNet.KEnemy];
            var xy = new PointF[TacticalMicroPolicyNet.KEnemy];
            var ids = new ulong[TacticalMicroPolicyNet.KEnemy];

            // Slot 0: Watched enemy targeting THIS unit -> ch12 = 1, ch13 = 0, unmasked!
            var eMe = new TacticalAdjutantManager.EnemyObsItem
            {
                Id = 9001UL, TargetEntityId = UnitId, X = 54f, Y = 50f, EType = 1, HpRatio = 1f, Watched = 1f, Awake = true
            };
            TacticalAdjutantManager.WriteEnemyToken(0, 0, in eMe, new PointF(50f, 50f), UnitId, 0, bldgIds, et, em, xy, ids);
            Assert.Equal(1f, et[0 * TacticalMicroPolicyNet.EnemyFeatDim + 12]);
            Assert.Equal(0f, et[0 * TacticalMicroPolicyNet.EnemyFeatDim + 13]);
            Assert.Equal(9001UL, ids[0]);

            // Slot 1: Watched enemy targeting a player building -> ch12 = 0, ch13 = 1!
            var eBldg = new TacticalAdjutantManager.EnemyObsItem
            {
                Id = 9002UL, TargetEntityId = BldgId, X = 55f, Y = 50f, EType = 0, HpRatio = 1f, Watched = 1f, Awake = true
            };
            TacticalAdjutantManager.WriteEnemyToken(0, 1, in eBldg, new PointF(50f, 50f), UnitId, 0, bldgIds, et, em, xy, ids);
            Assert.Equal(0f, et[1 * TacticalMicroPolicyNet.EnemyFeatDim + 12]);
            Assert.Equal(1f, et[1 * TacticalMicroPolicyNet.EnemyFeatDim + 13]);

            // Slot 2: Gray-fog remembered hazard (Watched = 0) MUST zero ch12/ch13 AND be masked from FocusEnemy!
            var eGray = new TacticalAdjutantManager.EnemyObsItem
            {
                Id = 9003UL, TargetEntityId = UnitId, X = 56f, Y = 50f, EType = 5, HpRatio = 1f, Watched = 0f, Awake = true
            };
            TacticalAdjutantManager.WriteEnemyToken(0, 2, in eGray, new PointF(50f, 50f), UnitId, 0, bldgIds, et, em, xy, ids);
            Assert.Equal(0f, et[2 * TacticalMicroPolicyNet.EnemyFeatDim + 12]);
            Assert.Equal(0f, et[2 * TacticalMicroPolicyNet.EnemyFeatDim + 13]);

            // Slot 3: Watched sleeping DoomVillage (EType = 7, Awake = false) -> masked when WeaponsFree is false!
            var eNest = new TacticalAdjutantManager.EnemyObsItem
            {
                Id = 9004UL, TargetEntityId = 0UL, X = 58f, Y = 50f, EType = 7, HpRatio = 1f, Watched = 1f, Awake = false
            };
            TacticalAdjutantManager.WriteEnemyToken(0, 3, in eNest, new PointF(50f, 50f), UnitId, 0, bldgIds, et, em, xy, ids);

            // Slot 4: Watched enemy at dx=22c (beyond old v8_26 18c cap, AND outside R=14 custom sector!)
            var eFar = new TacticalAdjutantManager.EnemyObsItem
            {
                Id = 9005UL, TargetEntityId = 0UL, X = 72f, Y = 50f, EType = 1, HpRatio = 1f, Watched = 1f, Awake = true
            };
            TacticalAdjutantManager.WriteEnemyToken(0, 4, in eFar, new PointF(50f, 50f), UnitId, 0, bldgIds, et, em, xy, ids);

            // A) Custom sector R=14: eFar (22c > 14 + 6 - 0.5 = 19.5c) is masked by player sector guardrail
            var sqCustom = new AdjutantSquad
            {
                Id = 1,
                Mode = AdjutantSquadMode.SemiAuto,
                HasCustomSector = true,
                SectorCenter = new PointF(50f, 50f),
                SectorRadius = 14f,
                WeaponsFree = false
            };
            float[] logitsCustom = new float[TacticalMicroPolicyNet.NumCommands];
            for (int a = 0; a < logitsCustom.Length; a++) logitsCustom[a] = 1.0f;

            TacticalAdjutantManager.ApplyV9AtomicSlotMasks(
                sqCustom, 0, unitRange: 6.0f, noKiteTank: false, minEnemyDist: 4.0f,
                nearWallHold: false, et, em, xy, logitsCustom, 0);

            Assert.Equal(1.0f, logitsCustom[TacticalMicroPolicyNet.CmdStop]);
            Assert.Equal(1.0f, logitsCustom[TacticalMicroPolicyNet.CmdMoveTo]);
            Assert.Equal(1.0f, logitsCustom[TacticalMicroPolicyNet.CmdAttackMove]);
            Assert.Equal(1.0f, logitsCustom[TacticalMicroPolicyNet.CmdFocusEnemy0 + 0]);
            Assert.Equal(1.0f, logitsCustom[TacticalMicroPolicyNet.CmdFocusEnemy0 + 1]);
            Assert.True(logitsCustom[TacticalMicroPolicyNet.CmdFocusEnemy0 + 2] < -1e8f); // Gray-fog masked!
            Assert.True(logitsCustom[TacticalMicroPolicyNet.CmdFocusEnemy0 + 3] < -1e8f); // Sleeping DoomVillage masked!
            Assert.True(logitsCustom[TacticalMicroPolicyNet.CmdFocusEnemy0 + 4] < -1e8f); // Out-of-sector masked!

            // B) Full-base SemiAuto: v9b has ZERO 18c distance cap -> eFar at 22c stays UNMASKED!
            var sqFullBase = new AdjutantSquad { Id = 2, Mode = AdjutantSquadMode.SemiAuto, HasCustomSector = false };
            float[] logitsFull = new float[TacticalMicroPolicyNet.NumCommands];
            for (int a = 0; a < logitsFull.Length; a++) logitsFull[a] = 1.0f;

            TacticalAdjutantManager.ApplyV9AtomicSlotMasks(
                sqFullBase, 0, unitRange: 6.0f, noKiteTank: false, minEnemyDist: 4.0f,
                nearWallHold: false, et, em, xy, logitsFull, 0);

            Assert.Equal(1.0f, logitsFull[TacticalMicroPolicyNet.CmdFocusEnemy0 + 4]);

            // C) LocalAssist: masks cross-base slots 8..15, and noKiteTank masks CmdMoveTo
            var sqLocal = new AdjutantSquad { Id = 3, Mode = AdjutantSquadMode.LocalAssist };
            em[8] = true;
            et[8 * TacticalMicroPolicyNet.EnemyFeatDim + 6] = 1f;
            float[] logitsLocal = new float[TacticalMicroPolicyNet.NumCommands];
            for (int a = 0; a < logitsLocal.Length; a++) logitsLocal[a] = 1.0f;

            TacticalAdjutantManager.ApplyV9AtomicSlotMasks(
                sqLocal, 0, unitRange: 3.5f, noKiteTank: true, minEnemyDist: 4.0f,
                nearWallHold: false, et, em, xy, logitsLocal, 0);

            Assert.True(logitsLocal[TacticalMicroPolicyNet.CmdMoveTo] < -1e8f);
            Assert.True(logitsLocal[TacticalMicroPolicyNet.CmdFocusEnemy0 + 8] < -1e8f);
        }

        [Fact]
        public void HasClearShot_AndNudgeOffSolidBuilding_WorkAsExpected()
        {
            Assert.True(TacticalAdjutantManager.HasClearShot(50f, 50f, 56f, 50f, (x, y) => true));
            Assert.False(TacticalAdjutantManager.HasClearShot(50f, 50f, 56f, 50f, (x, y) => !(x == 53 && y == 50)));

            var obs = new List<TacticalAdjutantManager.SolidBldgObstacle>
            {
                new TacticalAdjutantManager.SolidBldgObstacle { X = 60f, Y = 60f, RadiusSq = 1.82f }
            };
            PointF nudged = TacticalAdjutantManager.NudgeOffSolidBuilding(new PointF(60.5f, 60f), new PointF(55f, 60f), 128, obs);
            Assert.True(Math.Abs(nudged.X - 60f) >= 1.50f);
        }

        [Fact]
        public void ClampTargetWithGuardrailsCore_LongRayOvershootingBlackFog_TruncatesAlongRayInsteadOfPullingHome()
        {
            const int N = 128;
            const int UnexploredArgb = -16777216;
            const int ExploredArgb = 0;

            // Explored circle of radius 20c around CC=(64, 64)
            int[] explored = new int[N * N];
            for (int y = 0; y < N; y++)
            {
                for (int x = 0; x < N; x++)
                {
                    float dx = x - 64f;
                    float dy = y - 64f;
                    explored[y * N + x] = (dx * dx + dy * dy <= 400f) ? ExploredArgb : UnexploredArgb;
                }
            }

            var sqFull = new AdjutantSquad { Id = 1, Mode = AdjutantSquadMode.SemiAuto, HasCustomSector = false };

            // 1. Regression for v10g 25.3c rescue ray overshooting past East bitten Tent (78, 64) into black fog (92.3, 63.7):
            //    Must truncate along the forward ray near the 84c explored frontier, NEVER reverse back toward CC (64, 64)!
            var unitPos = new PointF(67f, 64f);
            var rawRescueTarget = new PointF(92.3f, 63.7f);
            PointF clamped = TacticalAdjutantManager.ClampTargetWithGuardrailsCore(
                sqFull, unitPos, rawRescueTarget, N, explored, null, null);

            Assert.True(clamped.X > 82f && clamped.X <= 84.5f,
                $"Expected ray-truncated target near explored frontier x~84 (past bitten Tent at x=78), got ({clamped.X:F2}, {clamped.Y:F2})");
            Assert.InRange(clamped.Y, 63.4f, 64.2f);
            int cx = (int)Math.Round(clamped.X);
            int cy = (int)Math.Round(clamped.Y);
            Assert.NotEqual(UnexploredArgb, explored[cy * N + cx]);

            // 2. Diagonal 25.2c ray overshooting NE into black fog preserves ray heading and stays inside explored circle
            var diagUnit = new PointF(64f, 67f);
            var diagTarget = new PointF(64f + 21.7f, 67f - 12.8f);
            PointF diagClamped = TacticalAdjutantManager.ClampTargetWithGuardrailsCore(
                sqFull, diagUnit, diagTarget, N, explored, null, null);
            Assert.True(diagClamped.X > 78f && diagClamped.Y < 60f,
                $"Expected NE diagonal truncation in explored zone, got ({diagClamped.X:F2}, {diagClamped.Y:F2})");
            Assert.NotEqual(UnexploredArgb, explored[(int)Math.Round(diagClamped.Y) * N + (int)Math.Round(diagClamped.X)]);

            // 3. Target already inside explored zone passes through unchanged
            var shortTarget = new PointF(74f, 64f);
            PointF shortClamped = TacticalAdjutantManager.ClampTargetWithGuardrailsCore(
                sqFull, unitPos, shortTarget, N, explored, null, null);
            Assert.Equal(shortTarget, shortClamped);

            // 4. Unit standing right on the black-fog edge targeting directly into black fog holds edge (never pulls back toward CC!)
            var edgeUnit = new PointF(84.2f, 64f);
            PointF edgeClamped = TacticalAdjutantManager.ClampTargetWithGuardrailsCore(
                sqFull, edgeUnit, new PointF(100f, 64f), N, explored, null, null);
            Assert.InRange(edgeClamped.X, 84.1f, 84.3f);
            Assert.InRange(edgeClamped.Y, 63.9f, 64.1f);
            Assert.NotEqual(UnexploredArgb, explored[(int)Math.Round(edgeClamped.Y) * N + (int)Math.Round(edgeClamped.X)]);

            // 5. Long ray overshooting just past a DoomVillage center pushes back onto the UNIT'S near side (13.5c short),
            //    never teleporting onto the far side across the DoomVillage!
            var doomList = new List<PointF> { new PointF(75f, 64f) };
            PointF dvClamped = TacticalAdjutantManager.ClampTargetWithGuardrailsCore(
                sqFull, new PointF(50f, 64f), new PointF(76f, 64f), N, null, doomList, null);
            Assert.InRange(dvClamped.X, 61.4f, 61.6f); // 75 - 13.5 = 61.5 (near side!)
            Assert.InRange(dvClamped.Y, 63.9f, 64.1f);
        }

        [Fact]
        public void TacticalAdjutantManager_IndexedHumanHierarchyAndSquadLifecycle_WorkCleanly()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            Assert.NotNull(GameBridge.TypeHumanArmyUnit);
            Assert.NotNull(GameBridge.TypeHuman);
            foreach (string uName in new[] { "Ranger", "SoldierRegular", "Sniper", "Lucifer", "Thanatos", "Titan", "Mutant", "Hero" })
            {
                Type ut = GameBridge.GameAssembly.GetType("ZX.Entities." + uName);
                Assert.NotNull(ut);
                Assert.True(GameBridge.TypeHumanArmyUnit.IsAssignableFrom(ut), $"Expected TypeHumanArmyUnit.IsAssignableFrom({uName})");
                Assert.True(GameBridge.TypeHuman.IsAssignableFrom(ut), $"Expected TypeHuman.IsAssignableFrom({uName})");
                Assert.Equal(uName, TacticalAdjutantManager.GetCachedTypeName(ut));
            }
            Assert.False(GameBridge.TypeHumanArmyUnit.IsAssignableFrom(GameBridge.TypeColonist));
            Assert.False(GameBridge.TypeHumanArmyUnit.IsAssignableFrom(GameBridge.TypeZombie));
            Assert.False(GameBridge.TypeHuman.IsAssignableFrom(GameBridge.TypeZombie));

            Assert.Equal(0, TacticalAdjutantManager.GetCachedZombieEType(GameBridge.TypeZombieWeakA));
            Assert.Equal(1, TacticalAdjutantManager.GetCachedZombieEType(GameBridge.TypeZombieMediumA));
            Assert.Equal(2, TacticalAdjutantManager.GetCachedZombieEType(GameBridge.TypeZombieStrongA));
            Assert.Equal(3, TacticalAdjutantManager.GetCachedZombieEType(GameBridge.TypeZombieVenom));
            Assert.Equal(4, TacticalAdjutantManager.GetCachedZombieEType(GameBridge.TypeZombieHarpy));
            Assert.Equal(5, TacticalAdjutantManager.GetCachedZombieEType(GameBridge.TypeZombieMutant));
            Assert.Equal(6, TacticalAdjutantManager.GetCachedZombieEType(GameBridge.TypeZombieGiant));

            TacticalAdjutantManager.Reset();

            const BindingFlags StaticNonPublic = BindingFlags.NonPublic | BindingFlags.Static;
            var squadsList = (List<AdjutantSquad>)typeof(TacticalAdjutantManager)
                .GetField("_squads", StaticNonPublic).GetValue(null);
            var unitMap = (Dictionary<ulong, int>)typeof(TacticalAdjutantManager)
                .GetField("_unitToSquadId", StaticNonPublic).GetValue(null);

            var sq1 = new AdjutantSquad { Id = 1, Mode = AdjutantSquadMode.SemiAuto, AutoAcceptNewUnits = true, SoftCap = 6 };
            sq1.UnitIds.Add(1001UL);
            unitMap[1001UL] = 1;
            squadsList.Add(sq1);

            var sq2 = new AdjutantSquad { Id = 2, Mode = AdjutantSquadMode.SemiAuto, AutoAcceptNewUnits = false, SoftCap = 6 };
            sq2.UnitIds.Add(1002UL);
            unitMap[1002UL] = 2;
            squadsList.Add(sq2);

            TacticalAdjutantManager.AssignSquadSector(1, new PointF(120f, 130f), 5f);
            Assert.True(sq1.HasCustomSector);
            Assert.Equal(TacticalAdjutantManager.MinSectorRadius, sq1.SectorRadius);

            TacticalAdjutantManager.AdjustSquadSectorRadius(1, 99f);
            Assert.Equal(TacticalAdjutantManager.MaxSectorRadius, sq1.SectorRadius);

            TacticalAdjutantManager.CycleSquadMode(1);
            Assert.Equal(AdjutantSquadMode.LocalAssist, sq1.Mode);
            Assert.False(sq1.AutoAcceptNewUnits);

            TacticalAdjutantManager.CycleSquadMode(1);
            Assert.Equal(AdjutantSquadMode.Paused, sq1.Mode);

            TacticalAdjutantManager.CycleSquadMode(1);
            Assert.Equal(AdjutantSquadMode.SemiAuto, sq1.Mode);

            bool prevPermPref = LocalPreferencesStore.AdjutantPermanentReleaseOnRightClick;
            try
            {
                LocalPreferencesStore.SetAdjutantPermanentReleaseOnRightClick(true, persist: false);
                TacticalAdjutantManager.NotifyLocalPlayerTowerGarrisonOrder(new[] { 1001UL });
                Assert.True(TacticalAdjutantManager.TryGetUnitSquad(1001UL, out var stillSq, out bool suspended));
                Assert.Same(sq1, stillSq);
                Assert.True(suspended);
            }
            finally
            {
                LocalPreferencesStore.SetAdjutantPermanentReleaseOnRightClick(prevPermPref, persist: false);
            }

            CoopSessionManager.StopSession();
            Assert.Empty(TacticalAdjutantManager.Squads);
            Assert.False(TacticalAdjutantManager.TryGetUnitSquad(1001UL, out _, out _));
            Assert.False(TacticalAdjutantPanel.IsDrawerOpen);
        }

        private static float MaxAbsDiff(float[] expected, float[] actual)
        {
            Assert.Equal(expected.Length, actual.Length);
            float maxDiff = 0f;
            for (int i = 0; i < expected.Length; i++)
            {
                float d = Math.Abs(expected[i] - actual[i]);
                if (d > maxDiff) maxDiff = d;
            }
            return maxDiff;
        }

        private static float[] ReadFloats(BinaryReader br, int count)
        {
            byte[] bytes = br.ReadBytes(count * sizeof(float));
            float[] arr = new float[count];
            Buffer.BlockCopy(bytes, 0, arr, 0, bytes.Length);
            return arr;
        }

        private static bool[] ReadBools(BinaryReader br, int count)
        {
            byte[] bytes = br.ReadBytes(count);
            bool[] arr = new bool[count];
            for (int i = 0; i < count; i++) arr[i] = bytes[i] != 0;
            return arr;
        }
    }
}
