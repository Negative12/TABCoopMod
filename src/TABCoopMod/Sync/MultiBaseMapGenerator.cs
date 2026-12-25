using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using DXVision;
using TABCoopMod.Core;
using ZX;

namespace TABCoopMod.Sync
{
    /// <summary>
    /// Phase 4 M4 deterministic post-generation pipeline for Multi-Faction New Survival maps.
    /// Operates directly on ZXMapDrawer's 512x512 enum layers and ExtraEntities right after
    /// vanilla MapGenerator returns DXLevel (before ZXMapDrawer materializes entities),
    /// implementing Clustered/Separated spawn modes, A* base corridors, scaled Doom Villages,
    /// 3-ring zombie compression, seed-driven elite tendencies, and condensed outer Giants.
    /// </summary>
    public static class MultiBaseMapGenerator
    {
        private struct NestCluster
        {
            public List<DXEntity> Entities;
            public Point Centroid;
            public int Radius;
        }

        private struct AStarNode
        {
            public int X;
            public int Y;
            public int F;
        }

        private struct CandidateSpot
        {
            public Point Pos;
            public double Angle;
            public double BaseScore;
            public int Stone24;
            public double NearestNestDist;
        }

        private sealed class MinHeapAStar
        {
            private AStarNode[] _heap;
            public int Count { get; private set; }

            public MinHeapAStar(int capacity = 1024)
            {
                _heap = new AStarNode[Math.Max(16, capacity)];
            }

            public void Push(AStarNode node)
            {
                if (Count >= _heap.Length)
                    Array.Resize(ref _heap, _heap.Length * 2);
                int idx = Count++;
                while (idx > 0)
                {
                    int parent = (idx - 1) >> 1;
                    if (_heap[parent].F <= node.F) break;
                    _heap[idx] = _heap[parent];
                    idx = parent;
                }
                _heap[idx] = node;
            }

            public AStarNode Pop()
            {
                AStarNode top = _heap[0];
                AStarNode last = _heap[--Count];
                int idx = 0;
                int half = Count >> 1;
                while (idx < half)
                {
                    int left = (idx << 1) + 1;
                    int right = left + 1;
                    int best = (right < Count && _heap[right].F < _heap[left].F) ? right : left;
                    if (last.F <= _heap[best].F) break;
                    _heap[idx] = _heap[best];
                    idx = best;
                }
                if (Count > 0) _heap[idx] = last;
                return top;
            }
        }

        public static bool PostProcessGeneratedLevel(
            DXLevel generatedLevel,
            object randomLevelParams,
            SurvivalBalanceProfile profile,
            MultiFactionSpawnMode spawnMode,
            int rerollAttempt = 0)
        {
            if (generatedLevel == null || profile == null || profile.PlayerCount < 2)
                return true;

            if (!GameBridge.TryGetGeneratedLevelContext(
                    generatedLevel,
                    out object mapDrawer,
                    out List<DXEntity> extraEntities,
                    out DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
                    out DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
                    out int gN,
                    out IList _))
            {
                ModLogger.Warn("[MultiBaseMapGen] Missing MapDrawer context; skipping M4 post-processing.");
                return true;
            }

            var layerZombies = GameBridge.GetMapDrawerZombieLayer(mapDrawer);
            if (extraEntities == null || layerTerrain == null || layerObjects == null || layerZombies == null || gN <= 0)
            {
                ModLogger.Warn("[MultiBaseMapGen] MapDrawer layers unavailable; skipping M4 post-processing.");
                return true;
            }

            int mapSeed = GetSeedFromParams(randomLevelParams);
            float factorPop = GetPopFromParams(randomLevelParams);
            ulong rngState = Mix64((ulong)(uint)mapSeed ^ 0x4D345F47454E5F31UL);

            MutationTendency tendency = PickMutationTendency(ref rngState);
            RectangleF playable = generatedLevel.PlayableArea;
            int playerCount = Math.Max(2, Math.Min(3, profile.PlayerCount));

            // Match-level quota gate for authentic vanilla [19, 34) close Doom Village experience (~10-15% effective hit rate, max 1 village).
            bool allowCloseDoomQuota = (Mix64((ulong)(uint)mapSeed ^ 0x444F4F4D5F515441UL) % 100UL) < 22UL;
            int closeDoomTargetSlot = (int)(Mix64((ulong)(uint)mapSeed ^ 0x444F4F4D5F534C54UL) % (uint)playerCount);

            // 1. Collect original CC1, starter units, Doom Village clusters, Giants/Mutants, Oil/Pickables.
            DXEntity cc1 = null;
            var starterRangers = new List<DXEntity>();
            var starterSoldiers = new List<DXEntity>();
            var nestEntities = new List<DXEntity>();
            var existingBosses = new List<DXEntity>();
            var propEntities = new List<DXEntity>();
            var staticObstacleEntities = new List<DXEntity>();

            for (int i = 0; i < extraEntities.Count; i++)
            {
                var e = extraEntities[i];
                if (e == null) continue;
                if (cc1 == null && GameBridge.IsCommandCenter(e))
                    cc1 = e;
                else if (GameBridge.TypeRanger != null && GameBridge.TypeRanger.IsInstanceOfType(e))
                    starterRangers.Add(e);
                else if (GameBridge.TypeSoldierRegular != null && GameBridge.TypeSoldierRegular.IsInstanceOfType(e))
                    starterSoldiers.Add(e);
                else if (GameBridge.IsInfectionNestEntity(e))
                    nestEntities.Add(e);
                else if ((GameBridge.TypeZombieGiant != null && GameBridge.TypeZombieGiant.IsInstanceOfType(e)) ||
                         (GameBridge.TypeZombieMutant != null && GameBridge.TypeZombieMutant.IsInstanceOfType(e)))
                    existingBosses.Add(e);
                else
                {
                    string typeName = e.GetType().Name;
                    if (typeName == "OilSource" || (GameBridge.TypePickableItem != null && GameBridge.TypePickableItem.IsInstanceOfType(e)))
                        propEntities.Add(e);

                    // Block starter bases against ALL pre-placed static ExtraEntities (OldTowers +
                    // barricades, food/energy supply buildings, treasure ruins, OilSource, PickableItem, etc.),
                    // skipping only units, nests, zombies, edge CUnitGenerators, ambient birds/colonists, and local UI clones.
                    if (ShouldBlockBaseForExtraEntity(
                            GameBridge.IsCommandCenter(e),
                            GameBridge.IsUnitEntity(e),
                            GameBridge.IsInfectionNestEntity(e),
                            GameBridge.IsZombieType(e.GetType()),
                            GameBridge.HasUnitGeneratorComponent(e),
                            (e.ID & 0x8000000000000000UL) != 0UL,
                            typeName,
                            GetSafeEntityCellArea(e)))
                    {
                        staticObstacleEntities.Add(e);
                    }
                }
            }

            if (cc1 == null)
            {
                ModLogger.Warn("[MultiBaseMapGen] CC1 missing in ExtraEntities; aborting M4 post-processing.");
                return true;
            }

            // 2. Build true largest playable walkable mainland mask across the entire map.
            bool[,] mainWalkable = BuildLargestWalkableMask(layerTerrain, layerObjects, playable, gN, out int mainWalkableCount);
            if (mainWalkableCount < playerCount * 900 && rerollAttempt < 3)
            {
                ModLogger.Warn($"[MultiBaseMapGen] Largest walkable mainland too small ({mainWalkableCount} cells) on seed={mapSeed}; requesting re-roll.");
                return false;
            }

            var blockedCells = BuildBlockedPropCells(staticObstacleEntities, gN, pad: 2);
            var staticObstacleFootprints = BuildBlockedPropCells(staticObstacleEntities, gN, pad: 0);
            var staticObstacleAreas = new List<Rectangle>(staticObstacleEntities.Count);
            for (int i = 0; i < staticObstacleEntities.Count; i++)
                staticObstacleAreas.Add(GetSafeEntityCellArea(staticObstacleEntities[i]));
            bool allowLastResortRelax = rerollAttempt >= 3;

            // 3. Determine target CC spots for Clustered or Separated mode without altering terrain noise.
            List<Point> chosenSpots = spawnMode == MultiFactionSpawnMode.Clustered
                ? PickClusteredBaseSpots(
                    cc1.Cell,
                    mainWalkable,
                    blockedCells,
                    nestEntities,
                    layerTerrain,
                    layerObjects,
                    playable,
                    gN,
                    playerCount,
                    allowCloseDoomQuota,
                    closeDoomTargetSlot,
                    allowLastResortRelax,
                    ref rngState)
                : PickSeparatedBaseSpots(
                    new Point(gN / 2, gN / 2),
                    mainWalkable,
                    blockedCells,
                    nestEntities,
                    layerTerrain,
                    layerObjects,
                    playable,
                    gN,
                    playerCount,
                    allowCloseDoomQuota,
                    closeDoomTargetSlot,
                    allowLastResortRelax,
                    ref rngState);

            if (chosenSpots == null || chosenSpots.Count < playerCount)
            {
                ModLogger.Warn($"[MultiBaseMapGen] Could not seat all {playerCount} bases naturally on seed={mapSeed} (mode={spawnMode}); requesting re-roll.");
                return false;
            }

            if (DoesAnyBaseOverlapBlockedArea(chosenSpots, staticObstacleAreas, ccHalfPad: 2, out Point overlapBase, out Rectangle overlapArea))
            {
                ModLogger.Warn($"[MultiBaseMapGen] Base ({overlapBase.X},{overlapBase.Y}) overlaps static obstacle {overlapArea} on seed={mapSeed}; requesting re-roll.");
                return false;
            }

            // 4. Relocate CC1 + starter units and create CC2..CCN + their starter units (only clearing pad trees, never filling water/mountains).
            List<DXEntity> placedCcs = ApplyStarterBases(
                cc1,
                starterRangers,
                starterSoldiers,
                chosenSpots,
                extraEntities,
                mainWalkable,
                staticObstacleFootprints,
                layerTerrain,
                layerObjects,
                gN);

            // 5. Ensure walkable connectivity between bases (only carving when genuinely disconnected or >5.5x detour, preserving natural narrow valleys).
            int corridorsCarved = EnsureBaseCorridors(chosenSpots, layerTerrain, layerObjects, gN);

            // 6. Relocate Doom Villages & props out of starter safe zones (honoring at most 1 vanilla [19, 34) close-village quota), and top up count.
            var clusters = ClusterInfectionNests(nestEntities);
            RelocateAndTopUpDoomVillages(
                clusters,
                chosenSpots,
                extraEntities,
                mainWalkable,
                layerTerrain,
                layerObjects,
                playable,
                gN,
                playerCount,
                factorPop,
                spawnMode,
                allowCloseDoomQuota,
                out bool closeDoomExempted,
                out double exemptedDoomEdgeDist,
                ref rngState);
            RelocateBlockedProps(propEntities, chosenSpots, layerTerrain, layerObjects, playable, gN);

            // 7. Rewrite LayerZombies per-base using vanilla dynamic noise & ZXMapTheme distance thresholds,
            //    then apply BTK-weighted promotion + low/mid-tier filler replenishment.
            RewriteZombieRingsAndBosses(
                chosenSpots,
                nestEntities,
                extraEntities,
                existingBosses,
                layerTerrain,
                layerObjects,
                layerZombies,
                playable,
                gN,
                playerCount,
                mapSeed,
                factorPop,
                randomLevelParams,
                spawnMode,
                tendency,
                ref rngState);

            FactionOwnershipTracker.SetGeneratedMapMetadata(
                spawnMode,
                tendency,
                mapSeed,
                corridorsCarved,
                allowCloseDoomQuota,
                closeDoomExempted,
                exemptedDoomEdgeDist,
                rerollAttempt,
                profile.Preset,
                (ushort)Math.Max(10, Math.Round(factorPop * 100f)));
            FactionOwnershipTracker.RegisterPendingCcOwners(placedCcs, CoopSessionManager.GetOccupiedFactionSlotsSorted());

            string ccSummary = string.Join(" ", chosenSpots.ConvertAll(p => $"({p.X},{p.Y})"));
            ModLogger.Info(
                $"[MultiBaseMapGen] M4 complete: players={playerCount}, NCells={profile.TargetNCells}, " +
                $"spawnMode={spawnMode}, tendency={tendency}, CCs=[{ccSummary}], doomClusters={clusters.Count}, " +
                $"staticObstacles={staticObstacleEntities.Count}, corridors={corridorsCarved}, closeDoomQuota={allowCloseDoomQuota}/{closeDoomExempted}({exemptedDoomEdgeDist:F1}), rerolls={rerollAttempt}.");
            return true;
        }

        private static MutationTendency PickMutationTendency(ref ulong rng)
        {
            int roll = NextInt(ref rng, 100);
            if (roll < 35) return MutationTendency.Balanced;
            if (roll < 60) return MutationTendency.HeavyArmor;
            if (roll < 80) return MutationTendency.Caustic;
            return MutationTendency.SwarmHunter;
        }

        private static bool[,] BuildLargestWalkableMask(
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            RectangleF playable,
            int gN,
            out int bestCount)
        {
            bestCount = 0;
            var compId = new int[gN, gN];
            var qx = new int[Math.Max(1024, gN * gN / 2)];
            var qy = new int[qx.Length];
            int nextId = 0;
            int bestId = 0;

            for (int sx = 4; sx < gN - 4; sx++)
            {
                for (int sy = 4; sy < gN - 4; sy++)
                {
                    if (compId[sx, sy] != 0) continue;
                    if (!IsCellInPlayableArea(sx, sy, playable, gN)) continue;
                    if (!IsCellWalkable(layerTerrain, layerObjects, gN, sx, sy)) continue;

                    int id = ++nextId;
                    int head = 0, tail = 0;
                    compId[sx, sy] = id;
                    qx[tail] = sx;
                    qy[tail] = sy;
                    tail++;

                    while (head < tail)
                    {
                        int px = qx[head];
                        int py = qy[head];
                        head++;

                        for (int d = 0; d < 4; d++)
                        {
                            int nx = px + (d == 0 ? 1 : (d == 1 ? -1 : 0));
                            int ny = py + (d == 2 ? 1 : (d == 3 ? -1 : 0));
                            if (nx < 4 || ny < 4 || nx >= gN - 4 || ny >= gN - 4 || compId[nx, ny] != 0) continue;
                            if (!IsCellInPlayableArea(nx, ny, playable, gN)) continue;
                            if (!IsCellWalkable(layerTerrain, layerObjects, gN, nx, ny)) continue;
                            compId[nx, ny] = id;
                            if (tail >= qx.Length)
                            {
                                Array.Resize(ref qx, qx.Length * 2);
                                Array.Resize(ref qy, qy.Length * 2);
                            }
                            qx[tail] = nx;
                            qy[tail] = ny;
                            tail++;
                        }
                    }

                    if (tail > bestCount)
                    {
                        bestCount = tail;
                        bestId = id;
                    }
                }
            }

            var walkable = new bool[gN, gN];
            if (bestId > 0)
            {
                for (int x = 4; x < gN - 4; x++)
                    for (int y = 4; y < gN - 4; y++)
                        if (compId[x, y] == bestId)
                            walkable[x, y] = true;
            }
            return walkable;
        }

        internal static bool ShouldBlockBaseForExtraEntity(
            bool isCommandCenter,
            bool isUnit,
            bool isInfectionNest,
            bool isZombie,
            bool isUnitGenerator,
            bool isLocalCosmeticId,
            string typeName,
            Rectangle cellArea)
        {
            if (isCommandCenter || isUnit || isInfectionNest || isZombie || isUnitGenerator || isLocalCosmeticId)
                return false;
            if (string.Equals(typeName, "Raven", StringComparison.Ordinal)
                || string.Equals(typeName, "Colonist", StringComparison.Ordinal))
                return false;
            // Ignore unexpected map-wide trigger volumes (e.g. edge spawners) that are not buildings/props.
            if (cellArea.Width >= 24 || cellArea.Height >= 24)
                return false;
            return true;
        }

        internal static void AddBlockedArea(HashSet<long> blocked, Rectangle area, int pad, int gN)
        {
            if (blocked == null || gN <= 0) return;
            int right = Math.Max(area.Right, area.Left + 1);
            int bottom = Math.Max(area.Bottom, area.Top + 1);
            int x0 = Math.Max(0, area.Left - pad);
            int y0 = Math.Max(0, area.Top - pad);
            int x1 = Math.Min(gN, right + pad);
            int y1 = Math.Min(gN, bottom + pad);
            for (int x = x0; x < x1; x++)
                for (int y = y0; y < y1; y++)
                    blocked.Add(PackCell(x, y));
        }

        internal static bool DoesAnyBaseOverlapBlockedArea(
            IList<Point> baseSpots,
            IList<Rectangle> obstacleAreas,
            int ccHalfPad,
            out Point overlappingBase,
            out Rectangle overlappingArea)
        {
            overlappingBase = default(Point);
            overlappingArea = Rectangle.Empty;
            if (baseSpots == null || obstacleAreas == null || obstacleAreas.Count == 0)
                return false;

            int side = ccHalfPad * 2 + 1;
            for (int b = 0; b < baseSpots.Count; b++)
            {
                Point spot = baseSpots[b];
                var ccRect = new Rectangle(spot.X - ccHalfPad, spot.Y - ccHalfPad, side, side);
                for (int i = 0; i < obstacleAreas.Count; i++)
                {
                    Rectangle obs = obstacleAreas[i];
                    if (obs.Width <= 0 || obs.Height <= 0)
                        obs = new Rectangle(obs.Left, obs.Top, 1, 1);
                    if (ccRect.IntersectsWith(obs))
                    {
                        overlappingBase = spot;
                        overlappingArea = obs;
                        return true;
                    }
                }
            }
            return false;
        }

        private static Rectangle GetSafeEntityCellArea(DXEntity e)
        {
            Rectangle a = e.CellArea;
            if (a.Width > 0 && a.Height > 0)
                return a;
            return new Rectangle(e.CellX, e.CellY, 1, 1);
        }

        private static HashSet<long> BuildBlockedPropCells(List<DXEntity> props, int gN, int pad = 2)
        {
            var blocked = new HashSet<long>();
            if (props == null) return blocked;
            for (int i = 0; i < props.Count; i++)
            {
                var e = props[i];
                if (e == null) continue;
                AddBlockedArea(blocked, GetSafeEntityCellArea(e), pad, gN);
            }
            return blocked;
        }

        private static List<Point> PickClusteredBaseSpots(
            Point centerAnchor,
            bool[,] mainWalkable,
            HashSet<long> blockedCells,
            List<DXEntity> nestEntities,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            RectangleF playable,
            int gN,
            int playerCount,
            bool allowCloseDoomQuota,
            int closeDoomTargetSlot,
            bool allowLastResortRelax,
            ref ulong rng)
        {
            var spots = new List<Point>(playerCount);
            double theta0 = NextDouble(ref rng) * Math.PI * 2.0;

            // Step 1: Anchor P1 near centerAnchor (or nudge slightly if vanilla CC1 sat within [-6..+5] of a mountain peak).
            Point p1 = default(Point);
            for (int relax = 0; relax <= (allowLastResortRelax ? 1 : 0) && p1.X == 0; relax++)
            {
                bool strictMtn = relax == 0;
                int minLandR14 = relax == 0 ? 75 : 55;
                int minReach45 = relax == 0 ? 420 : 220;

                double bestP1Score = double.MinValue;
                for (int r = 0; r <= 18; r++)
                {
                    for (int dx = -r; dx <= r; dx++)
                    {
                        for (int dy = -r; dy <= r; dy++)
                        {
                            if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                            int cx = centerAnchor.X + dx;
                            int cy = centerAnchor.Y + dy;
                            if (!IsWithinSafePlayable(cx, cy, playable, gN, 22f)) continue;
                            if (!IsPadSuitableForBase(cx, cy, layerTerrain, layerObjects, blockedCells, gN, allowTrees: true, strictMountainOverhang: strictMtn)) continue;
                            if (!TouchesMainWalkable(cx, cy, mainWalkable, layerTerrain, layerObjects, gN)) continue;

                            double nestDist = MinDistanceToEntities(cx, cy, nestEntities);
                            if (nestDist < 19.5) continue;

                            if (!EvaluateCandidateFunnel(
                                    cx, cy, layerTerrain, layerObjects, playable, gN,
                                    out int landR14, out int walkOpen45, out int landReach45,
                                    out int open16, out int trees16, out _, out _, out int mtnNear))
                            {
                                continue;
                            }
                            if (landR14 < minLandR14 || walkOpen45 < 110 || landReach45 < minReach45) continue;

                            bool allowClose = allowCloseDoomQuota;
                            double nestPen = (!allowClose && nestDist < 34.0) ? (34.0 - nestDist) * 14.0 : 0.0;
                            double sc = 200.0 - r * 7.0 + open16 * 0.25 + Math.Min(trees16, 80) * 0.4 - mtnNear * 1.5 - nestPen;
                            if (sc > bestP1Score)
                            {
                                bestP1Score = sc;
                                p1 = new Point(cx, cy);
                            }
                        }
                    }
                    if (p1.X != 0 && r >= 3) break;
                }
            }

            if (p1.X == 0)
                return null;

            spots.Add(p1);

            // Step 2: Place P2..PN in tight ring around P1; if center is a narrow pocket ("天谴葫芦坑") that only fits 1 CC,
            // naturally extend outward along mainWalkable outside the valley mouth ("谷底主城 + 谷口卫城") instead of embedding into mountain walls.
            for (int p = 1; p < playerCount; p++)
            {
                double prefAng = theta0 + p * (2.0 * Math.PI / playerCount);
                Point best = default(Point);
                double bestScore = double.MinValue;
                bool anyExistingClose = false;
                for (int sIdx = 0; sIdx < spots.Count; sIdx++)
                {
                    if (MinDistanceToEntities(spots[sIdx].X, spots[sIdx].Y, nestEntities) < 34.0)
                        anyExistingClose = true;
                }
                bool allowClose = allowCloseDoomQuota && !anyExistingClose;

                for (int r = 16; r <= 28; r += 2)
                {
                    for (int aStep = 0; aStep < 36; aStep++)
                    {
                        double ang = prefAng + aStep * (2.0 * Math.PI / 36.0);
                        int cx = p1.X + (int)Math.Round(Math.Cos(ang) * r);
                        int cy = p1.Y + (int)Math.Round(Math.Sin(ang) * r);
                        if (!IsWithinSafePlayable(cx, cy, playable, gN, 22f)) continue;
                        if (TooCloseToAny(cx, cy, spots, 16)) continue;
                        if (!IsPadSuitableForBase(cx, cy, layerTerrain, layerObjects, blockedCells, gN, allowTrees: true, strictMountainOverhang: !allowLastResortRelax)) continue;
                        if (!TouchesMainWalkable(cx, cy, mainWalkable, layerTerrain, layerObjects, gN)) continue;

                        double nestDist = MinDistanceToEntities(cx, cy, nestEntities);
                        if (nestDist < 19.5) continue;

                        if (!EvaluateCandidateFunnel(
                                cx, cy, layerTerrain, layerObjects, playable, gN,
                                out int landR14, out int walkOpen45, out int landReach45,
                                out int open16, out int trees16, out _, out int stone24, out int mtnNear))
                        {
                            continue;
                        }
                        if (landR14 < (allowLastResortRelax ? 55 : 75) || walkOpen45 < 110 || landReach45 < (allowLastResortRelax ? 220 : 420))
                            continue;

                        // Check natural walkable distance from P1 so we don't place P2 on the far side of an impassable thin cliff wall.
                        int walkFromP1 = ComputeShortestWalkableDistance(p1, new Point(cx, cy), layerTerrain, layerObjects, gN, r * 3 + 18);
                        if (walkFromP1 < 0) continue;

                        double angDiff = AngleDeltaAbs(Math.Atan2(cy - p1.Y, cx - p1.X), prefAng);
                        double sepPen = r > 24 ? (r - 24) * 6.0 : 0.0;
                        double nestPen = (!allowClose && nestDist < 34.0) ? (34.0 - nestDist) * 14.0 : 0.0;
                        double closeComp = (allowClose && nestDist >= 19.5 && nestDist < 33.5) ? 95.0 : 0.0;
                        double sc = 160.0 - sepPen - walkFromP1 * 0.8 - angDiff * 14.0 + open16 * 0.3 + Math.Min(trees16, 90) * 0.6 + Math.Min(stone24, 16) * 2.5 - mtnNear * 1.5 - nestPen + closeComp;
                        if (sc > bestScore)
                        {
                            bestScore = sc;
                            best = new Point(cx, cy);
                        }
                    }
                }

                // Narrow-pocket vanguard fallback: follow mainWalkable out through the choke up to r <= 48.
                if (best.X == 0)
                {
                    best = FindOutwardWalkableVanguardSpot(
                        p1,
                        spots,
                        mainWalkable,
                        blockedCells,
                        nestEntities,
                        layerTerrain,
                        layerObjects,
                        playable,
                        gN,
                        allowClose,
                        allowLastResortRelax);
                }

                if (best.X == 0)
                    return null;

                spots.Add(best);
            }

            return spots;
        }

        private static Point FindOutwardWalkableVanguardSpot(
            Point origin,
            List<Point> existingSpots,
            bool[,] mainWalkable,
            HashSet<long> blockedCells,
            List<DXEntity> nestEntities,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            RectangleF playable,
            int gN,
            bool allowCloseDoom,
            bool allowLastResortRelax)
        {
            var dist = new int[gN, gN];
            var q = new Queue<Point>(2048);

            for (int dx = -4; dx <= 4; dx++)
            {
                for (int dy = -4; dy <= 4; dy++)
                {
                    int sx = origin.X + dx, sy = origin.Y + dy;
                    if (sx > 4 && sy > 4 && sx < gN - 4 && sy < gN - 4 && mainWalkable[sx, sy] && dist[sx, sy] == 0)
                    {
                        dist[sx, sy] = 1;
                        q.Enqueue(new Point(sx, sy));
                    }
                }
            }

            while (q.Count > 0)
            {
                Point cur = q.Dequeue();
                int d = dist[cur.X, cur.Y];
                if (d > 85) continue;

                if (d >= 16 && !TooCloseToAny(cur.X, cur.Y, existingSpots, 16) &&
                    IsWithinSafePlayable(cur.X, cur.Y, playable, gN, 22f) &&
                    IsPadSuitableForBase(cur.X, cur.Y, layerTerrain, layerObjects, blockedCells, gN, allowTrees: true, strictMountainOverhang: !allowLastResortRelax))
                {
                    double nestDist = MinDistanceToEntities(cur.X, cur.Y, nestEntities);
                    if (nestDist >= (allowCloseDoom ? 19.5 : 32.0) &&
                        EvaluateCandidateFunnel(cur.X, cur.Y, layerTerrain, layerObjects, playable, gN, out int landR14, out int walkOpen45, out int landReach45, out _, out _, out _, out _, out _) &&
                        landR14 >= (allowLastResortRelax ? 55 : 75) &&
                        walkOpen45 >= 110 &&
                        landReach45 >= (allowLastResortRelax ? 220 : 420))
                    {
                        return cur;
                    }
                }

                for (int dir = 0; dir < 4; dir++)
                {
                    int nx = cur.X + (dir == 0 ? 1 : (dir == 1 ? -1 : 0));
                    int ny = cur.Y + (dir == 2 ? 1 : (dir == 3 ? -1 : 0));
                    if (nx <= 6 || ny <= 6 || nx >= gN - 6 || ny >= gN - 6 || dist[nx, ny] != 0) continue;
                    if (!mainWalkable[nx, ny]) continue;
                    dist[nx, ny] = d + 1;
                    q.Enqueue(new Point(nx, ny));
                }
            }

            return default(Point);
        }

        private static List<Point> PickSeparatedBaseSpots(
            Point mapCenter,
            bool[,] mainWalkable,
            HashSet<long> blockedCells,
            List<DXEntity> nestEntities,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            RectangleF playable,
            int gN,
            int playerCount,
            bool allowCloseDoomQuota,
            int closeDoomTargetSlot,
            bool allowLastResortRelax,
            ref ulong rng)
        {
            bool is16200 = OneSixTwoZeroZeroManager.IsEnvironmentActive || OneSixTwoZeroZeroManager.IsActive;
            double baseTheta = NextDouble(ref rng) * Math.PI * 2.0;
            double targetRing = is16200
                ? (playerCount >= 3 ? 38.0 : 35.0)
                : (playerCount >= 3 ? 50.0 : 45.0);
            double[] radii = is16200
                ? new[] { 32.0, 34.0, 36.0, 38.0, 40.0, 42.0 }
                : new[] { 32.0, 36.0, 40.0, 44.0, 48.0, 52.0, 56.0, 60.0 };
            const int angleSamples = 72;

            // Pre-scan all valid mainland candidates across the full 360-degree annulus once (~3-5 ms).
            var candidates = new List<CandidateSpot>(256);
            var seenCells = new HashSet<long>();
            int minLandR14 = allowLastResortRelax ? 55 : 80;
            int minWalkOpen45 = allowLastResortRelax ? 90 : 120;
            int minLandReach45 = allowLastResortRelax ? 240 : 450;

            const double InvSqrt2 = 0.7071067811865475;
            for (int ai = 0; ai < angleSamples; ai++)
            {
                double ang = ai * (2.0 * Math.PI / angleSamples);
                double ca = Math.Cos(ang), sa = Math.Sin(ang);
                for (int ri = 0; ri < radii.Length; ri++)
                {
                    double r = radii[ri];
                    int cx, cy;
                    if (is16200)
                    {
                        // Isometric 362x362 diamond normalization: N/S world radius ~149.9 (32..42),
                        // E/W world radius ~106.1 (23..30, exact 1/sqrt(2) aspect ratio).
                        double rNS = r;
                        double rEW = r * InvSqrt2;
                        double ux = InvSqrt2 * (rNS * ca + rEW * sa);
                        double uy = InvSqrt2 * (rNS * ca - rEW * sa);
                        cx = mapCenter.X + (int)Math.Round(ux);
                        cy = mapCenter.Y + (int)Math.Round(uy);
                    }
                    else
                    {
                        cx = mapCenter.X + (int)Math.Round(ca * r);
                        cy = mapCenter.Y + (int)Math.Round(sa * r);
                    }
                    if (!seenCells.Add(PackCell(cx, cy))) continue;
                    if (!IsWithinSafePlayable(cx, cy, playable, gN, 28f)) continue;
                    if (!IsPadSuitableForBase(cx, cy, layerTerrain, layerObjects, blockedCells, gN, allowTrees: true, strictMountainOverhang: !allowLastResortRelax)) continue;
                    if (!TouchesMainWalkable(cx, cy, mainWalkable, layerTerrain, layerObjects, gN)) continue;

                    double nestDist = MinDistanceToEntities(cx, cy, nestEntities);
                    if (nestDist < 19.5) continue;

                    if (!EvaluateCandidateFunnel(
                            cx, cy, layerTerrain, layerObjects, playable, gN,
                            out int landR14, out int walkOpen45, out int landReach45,
                            out int open16, out int trees16, out int grass16, out int stone24, out int mtnNear))
                    {
                        continue;
                    }
                    if (landR14 < minLandR14 || walkOpen45 < minWalkOpen45 || landReach45 < minLandReach45)
                        continue;

                    double ringPen = Math.Abs(r - targetRing) * 1.4;
                    double baseScore = 100.0
                        + open16 * 0.42
                        + Math.Min(trees16, 120) * 1.8
                        + Math.Min(grass16, 300) * 0.25
                        + Math.Min(stone24, 24) * 6.5
                        - ringPen
                        - mtnNear * 1.3;

                    candidates.Add(new CandidateSpot
                    {
                        Pos = new Point(cx, cy),
                        Angle = Math.Atan2(cy - mapCenter.Y, cx - mapCenter.X),
                        BaseScore = baseScore,
                        Stone24 = stone24,
                        NearestNestDist = nestDist
                    });
                }
            }

            if (candidates.Count < playerCount)
                return null;

            // Evaluate 24 global orientation angles (every 15 degrees) using Max-Min fairness so lakes/mountains are naturally bypassed.
            for (int pass = 0; pass < 2; pass++)
            {
                double maxSectorHalfRad = pass == 0 ? (40.0 * Math.PI / 180.0) : (66.0 * Math.PI / 180.0);
                int minCcDist = pass == 0 ? (playerCount >= 3 ? 68 : 74) : (playerCount >= 3 ? 58 : 64);
                long minCcDistSq = (long)minCcDist * minCcDist;

                double bestTupleMetric = double.MinValue;
                List<CandidateSpot>[] bestSectorLists = null;
                CandidateSpot[] bestPrimaryPick = null;

                for (int rot = 0; rot < 24; rot++)
                {
                    double theta = baseTheta + rot * (2.0 * Math.PI / 24.0);
                    var sectorLists = new List<CandidateSpot>[playerCount];
                    bool allNonEmpty = true;

                    for (int p = 0; p < playerCount; p++)
                    {
                        double targetAng = theta + p * (2.0 * Math.PI / playerCount);
                        var sList = new List<CandidateSpot>(32);

                        for (int ci = 0; ci < candidates.Count; ci++)
                        {
                            var c = candidates[ci];
                            double ad = AngleDeltaAbs(c.Angle, targetAng);
                            if (ad > maxSectorHalfRad) continue;
                            if (!allowCloseDoomQuota && c.NearestNestDist < 26.0 && pass == 0) continue;

                            double nestAdj = 0.0;
                            if (allowCloseDoomQuota && c.NearestNestDist >= 19.5 && c.NearestNestDist < 33.5)
                            {
                                // Native Doom Villages clear trees/minerals inside radius R (~10-14 cells), costing nearby spots ~110-150 resource score;
                                // compensate that shadow so at most ONE base in the tuple can naturally land at [19.5, 33.5] like vanilla 1P.
                                nestAdj = 135.0;
                            }
                            else if (c.NearestNestDist < 38.0)
                            {
                                nestAdj = -(38.0 - c.NearestNestDist) * 18.0;
                            }

                            c.BaseScore = c.BaseScore + nestAdj - ad * 22.0;
                            sList.Add(c);
                        }

                        if (sList.Count == 0)
                        {
                            allNonEmpty = false;
                            break;
                        }
                        sList.Sort((a, b) => b.BaseScore.CompareTo(a.BaseScore));
                        sectorLists[p] = sList;
                    }

                    if (!allNonEmpty) continue;

                    // Find best mutually compatible N-tuple (enforcing at most 1 base < 34 cells from native Doom Villages).
                    var chosen = new CandidateSpot[playerCount];
                    if (!TryPickCompatibleTuple(sectorLists, minCcDistSq, allowCloseDoomQuota, out chosen, out double tupleMin, out double tupleSum, out int stoneSum))
                        continue;

                    double stoneBonus = stoneSum >= 4 ? Math.Min(stoneSum, 12) * 8.0 : -180.0;
                    double rotDriftPenalty = rot * 1.5;
                    double metric = tupleMin * 2.0 + (tupleSum / playerCount) + stoneBonus - rotDriftPenalty;
                    if (metric > bestTupleMetric)
                    {
                        bestTupleMetric = metric;
                        bestSectorLists = sectorLists;
                        bestPrimaryPick = chosen;
                    }
                }

                if (bestPrimaryPick != null && bestSectorLists != null)
                {
                    var finalSpots = new List<Point>(playerCount);
                    for (int p = 0; p < playerCount; p++)
                        finalSpots.Add(bestPrimaryPick[p].Pos);

                    // Natural weighted Top-3 jitter within each sector while preserving pairwise minCcDist and team stone >= 4.
                    int baseTotalStone = 0;
                    for (int p = 0; p < playerCount; p++) baseTotalStone += bestPrimaryPick[p].Stone24;

                    for (int p = 0; p < playerCount; p++)
                    {
                        var sList = bestSectorLists[p];
                        int topK = Math.Min(3, sList.Count);
                        if (topK <= 1) continue;
                        int pickIdx = NextInt(ref rng, topK);
                        if (pickIdx == 0 || NextInt(ref rng, 100) < 45) continue;

                        var alt = sList[pickIdx];
                        if (alt.BaseScore < bestPrimaryPick[p].BaseScore - 45.0) continue;
                        if (baseTotalStone >= 4 && (baseTotalStone - bestPrimaryPick[p].Stone24 + alt.Stone24) < 4) continue;

                        bool clash = false;
                        int closeCount = alt.NearestNestDist < 34.0 ? 1 : 0;
                        for (int k = 0; k < playerCount; k++)
                        {
                            if (k == p) continue;
                            if (bestPrimaryPick[k].NearestNestDist < 34.0) closeCount++;
                            if (DistSq(alt.Pos.X, alt.Pos.Y, finalSpots[k].X, finalSpots[k].Y) < minCcDistSq)
                            {
                                clash = true;
                                break;
                            }
                        }
                        if (!clash && closeCount <= (allowCloseDoomQuota ? 1 : 0))
                        {
                            baseTotalStone = baseTotalStone - bestPrimaryPick[p].Stone24 + alt.Stone24;
                            bestPrimaryPick[p] = alt;
                            finalSpots[p] = alt.Pos;
                        }
                    }

                    return finalSpots;
                }
            }

            return null;
        }

        private static bool TryPickCompatibleTuple(
            List<CandidateSpot>[] sectorLists,
            long minCcDistSq,
            bool allowAtMostOneCloseDoom,
            out CandidateSpot[] bestTuple,
            out double bestMinScore,
            out double bestSumScore,
            out int bestStoneSum)
        {
            int n = sectorLists.Length;
            bestTuple = null;
            bestMinScore = double.MinValue;
            bestSumScore = 0.0;
            bestStoneSum = 0;
            int maxClose = allowAtMostOneCloseDoom ? 1 : 0;
            const int capPerSector = 12;

            int lim0 = Math.Min(capPerSector, sectorLists[0].Count);
            int lim1 = Math.Min(capPerSector, sectorLists[1].Count);

            if (n == 2)
            {
                for (int i = 0; i < lim0; i++)
                {
                    var c0 = sectorLists[0][i];
                    int cl0 = c0.NearestNestDist < 34.0 ? 1 : 0;
                    if (cl0 > maxClose) continue;
                    for (int j = 0; j < lim1; j++)
                    {
                        var c1 = sectorLists[1][j];
                        if (cl0 + (c1.NearestNestDist < 34.0 ? 1 : 0) > maxClose) continue;
                        if (DistSq(c0.Pos.X, c0.Pos.Y, c1.Pos.X, c1.Pos.Y) < minCcDistSq) continue;
                        double minS = Math.Min(c0.BaseScore, c1.BaseScore);
                        double sumS = c0.BaseScore + c1.BaseScore;
                        int st = c0.Stone24 + c1.Stone24;
                        bool better = bestTuple == null
                            || (st >= 4 && bestStoneSum < 4)
                            || ((st >= 4) == (bestStoneSum >= 4) && (minS * 2.0 + sumS * 0.5 > bestMinScore * 2.0 + bestSumScore * 0.5));
                        if (better)
                        {
                            bestTuple = new[] { c0, c1 };
                            bestMinScore = minS;
                            bestSumScore = sumS;
                            bestStoneSum = st;
                        }
                    }
                }
                return bestTuple != null;
            }

            int lim2 = Math.Min(capPerSector, sectorLists[2].Count);
            for (int i = 0; i < lim0; i++)
            {
                var c0 = sectorLists[0][i];
                int cl0 = c0.NearestNestDist < 34.0 ? 1 : 0;
                if (cl0 > maxClose) continue;
                for (int j = 0; j < lim1; j++)
                {
                    var c1 = sectorLists[1][j];
                    int cl01 = cl0 + (c1.NearestNestDist < 34.0 ? 1 : 0);
                    if (cl01 > maxClose) continue;
                    if (DistSq(c0.Pos.X, c0.Pos.Y, c1.Pos.X, c1.Pos.Y) < minCcDistSq) continue;
                    for (int k = 0; k < lim2; k++)
                    {
                        var c2 = sectorLists[2][k];
                        if (cl01 + (c2.NearestNestDist < 34.0 ? 1 : 0) > maxClose) continue;
                        if (DistSq(c0.Pos.X, c0.Pos.Y, c2.Pos.X, c2.Pos.Y) < minCcDistSq) continue;
                        if (DistSq(c1.Pos.X, c1.Pos.Y, c2.Pos.X, c2.Pos.Y) < minCcDistSq) continue;

                        double minS = Math.Min(c0.BaseScore, Math.Min(c1.BaseScore, c2.BaseScore));
                        double sumS = c0.BaseScore + c1.BaseScore + c2.BaseScore;
                        int st = c0.Stone24 + c1.Stone24 + c2.Stone24;
                        bool better = bestTuple == null
                            || (st >= 4 && bestStoneSum < 4)
                            || ((st >= 4) == (bestStoneSum >= 4) && (minS * 2.0 + sumS / 3.0 > bestMinScore * 2.0 + bestSumScore / 3.0));
                        if (better)
                        {
                            bestTuple = new[] { c0, c1, c2 };
                            bestMinScore = minS;
                            bestSumScore = sumS;
                            bestStoneSum = st;
                        }
                    }
                }
            }
            return bestTuple != null;
        }

        private static double AngleDeltaAbs(double a, double b)
        {
            double d = (a - b) % (2.0 * Math.PI);
            if (d > Math.PI) d -= 2.0 * Math.PI;
            else if (d < -Math.PI) d += 2.0 * Math.PI;
            return Math.Abs(d);
        }

        private static List<DXEntity> ApplyStarterBases(
            DXEntity cc1,
            List<DXEntity> starterRangers,
            List<DXEntity> starterSoldiers,
            List<Point> spots,
            List<DXEntity> extraEntities,
            bool[,] mainWalkable,
            HashSet<long> staticObstacleFootprints,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            int gN)
        {
            var ccTemplate = GameBridge.GetEntityTemplateByType(GameBridge.TypeCommandCenter);
            var rangerTemplate = GameBridge.GetEntityTemplateByType(GameBridge.TypeRanger);
            var soldierTemplate = GameBridge.GetEntityTemplateByType(GameBridge.TypeSoldierRegular);

            var placedCcs = new List<DXEntity>(spots.Count);
            var offsets = new[]
            {
                new Point(-3, 3), new Point(3, 3), new Point(-3, -3), new Point(3, -3), new Point(0, 4)
            };

            for (int p = 0; p < spots.Count; p++)
            {
                Point ccCell = spots[p];
                PrepareBasePad(ccCell, mainWalkable, layerTerrain, layerObjects, gN);

                DXEntity cc;
                if (p == 0)
                {
                    cc = cc1;
                    cc.Cell = ccCell;
                }
                else
                {
                    cc = ccTemplate.CreateInstance();
                    cc.Cell = ccCell;
                    GameBridge.SetEntityTeamAndRelation(cc, ZXTeamType.Player, ZXRelationshipType.Friend);
                    extraEntities.Add(cc);
                }
                placedCcs.Add(cc);

                var occupied = staticObstacleFootprints != null
                    ? new HashSet<long>(staticObstacleFootprints)
                    : new HashSet<long>();
                var area = cc.CellArea;
                for (int x = area.Left; x < area.Right; x++)
                    for (int y = area.Top; y < area.Bottom; y++)
                        occupied.Add(PackCell(x, y));

                if (p == 0)
                {
                    for (int r = 0; r < starterRangers.Count; r++)
                    {
                        Point offset = offsets[r % offsets.Length];
                        Point? uCell = FindFreeWalkableCellNear(ccCell.X + offset.X, ccCell.Y + offset.Y, layerTerrain, layerObjects, gN, occupied);
                        if (uCell.HasValue)
                        {
                            starterRangers[r].Cell = uCell.Value;
                            occupied.Add(PackCell(uCell.Value.X, uCell.Value.Y));
                        }
                    }
                    for (int s = 0; s < starterSoldiers.Count; s++)
                    {
                        Point offset = offsets[(4 + s) % offsets.Length];
                        Point? uCell = FindFreeWalkableCellNear(ccCell.X + offset.X, ccCell.Y + offset.Y, layerTerrain, layerObjects, gN, occupied);
                        if (uCell.HasValue)
                        {
                            starterSoldiers[s].Cell = uCell.Value;
                            occupied.Add(PackCell(uCell.Value.X, uCell.Value.Y));
                        }
                    }
                }
                else
                {
                    for (int r = 0; r < 4 && rangerTemplate != null; r++)
                    {
                        Point? uCell = FindFreeWalkableCellNear(ccCell.X + offsets[r].X, ccCell.Y + offsets[r].Y, layerTerrain, layerObjects, gN, occupied);
                        if (!uCell.HasValue) continue;
                        DXEntity unit = rangerTemplate.CreateInstance();
                        unit.Cell = uCell.Value;
                        GameBridge.SetEntityTeamAndRelation(unit, ZXTeamType.Player, ZXRelationshipType.Friend);
                        extraEntities.Add(unit);
                        occupied.Add(PackCell(uCell.Value.X, uCell.Value.Y));
                    }
                    if (soldierTemplate != null)
                    {
                        Point? sCell = FindFreeWalkableCellNear(ccCell.X + offsets[4].X, ccCell.Y + offsets[4].Y, layerTerrain, layerObjects, gN, occupied);
                        if (sCell.HasValue)
                        {
                            DXEntity soldier = soldierTemplate.CreateInstance();
                            soldier.Cell = sCell.Value;
                            GameBridge.SetEntityTeamAndRelation(soldier, ZXTeamType.Player, ZXRelationshipType.Friend);
                            extraEntities.Add(soldier);
                        }
                    }
                }
            }

            return placedCcs;
        }

        private static void PrepareBasePad(
            Point ccCell,
            bool[,] mainWalkable,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            int gN)
        {
            // Non-destructive pad clearing: NEVER convert Water to Earth and NEVER erase Mountain; only clear Trees on the 7x7 pad.
            for (int x = ccCell.X - 3; x <= ccCell.X + 3; x++)
            {
                for (int y = ccCell.Y - 3; y <= ccCell.Y + 3; y++)
                {
                    if (x < 2 || y < 2 || x >= gN - 2 || y >= gN - 2) continue;
                    if (layerObjects[x, y] == ZXMapLayerObjectType.Tree)
                        layerObjects[x, y] = ZXMapLayerObjectType.None;
                    if (IsCellWalkable(layerTerrain, layerObjects, gN, x, y))
                        mainWalkable[x, y] = true;
                }
            }

            // If dense forest wraps around the 7x7 pad leaving fewer than 3 open exit cells at ring 4,
            // thin ONLY Tree objects along a 3-cell-wide forest trail to the nearest mainWalkable tile (<=8 cells).
            int openRing4 = 0;
            for (int x = ccCell.X - 4; x <= ccCell.X + 4; x++)
            {
                for (int y = ccCell.Y - 4; y <= ccCell.Y + 4; y++)
                {
                    if (Math.Max(Math.Abs(x - ccCell.X), Math.Abs(y - ccCell.Y)) != 4) continue;
                    if (x > 2 && y > 2 && x < gN - 2 && y < gN - 2 && mainWalkable[x, y] && IsCellWalkable(layerTerrain, layerObjects, gN, x, y))
                        openRing4++;
                }
            }

            if (openRing4 < 3)
            {
                Point bestExit = default(Point);
                long bestD2 = long.MaxValue;
                for (int r = 4; r <= 8 && bestExit.X == 0; r++)
                {
                    for (int dx = -r; dx <= r; dx++)
                    {
                        for (int dy = -r; dy <= r; dy++)
                        {
                            if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                            int tx = ccCell.X + dx, ty = ccCell.Y + dy;
                            if (tx <= 3 || ty <= 3 || tx >= gN - 3 || ty >= gN - 3) continue;
                            if (mainWalkable[tx, ty] && IsCellWalkable(layerTerrain, layerObjects, gN, tx, ty))
                            {
                                long d2 = (long)dx * dx + (long)dy * dy;
                                if (d2 < bestD2)
                                {
                                    bestD2 = d2;
                                    bestExit = new Point(tx, ty);
                                }
                            }
                        }
                    }
                }

                if (bestExit.X != 0)
                {
                    int steps = Math.Max(Math.Abs(bestExit.X - ccCell.X), Math.Abs(bestExit.Y - ccCell.Y));
                    for (int s = 3; s <= steps; s++)
                    {
                        int px = ccCell.X + (int)Math.Round((bestExit.X - ccCell.X) * (s / (double)steps));
                        int py = ccCell.Y + (int)Math.Round((bestExit.Y - ccCell.Y) * (s / (double)steps));
                        for (int ox = -1; ox <= 1; ox++)
                        {
                            for (int oy = -1; oy <= 1; oy++)
                            {
                                int cx = px + ox, cy = py + oy;
                                if (cx <= 2 || cy <= 2 || cx >= gN - 2 || cy >= gN - 2) continue;
                                if (layerObjects[cx, cy] == ZXMapLayerObjectType.Tree)
                                    layerObjects[cx, cy] = ZXMapLayerObjectType.None;
                                if (IsCellWalkable(layerTerrain, layerObjects, gN, cx, cy))
                                    mainWalkable[cx, cy] = true;
                            }
                        }
                    }
                }
            }
        }

        private static int EnsureBaseCorridors(
            List<Point> spots,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            int gN)
        {
            if (spots.Count <= 1) return 0;

            int carved = 0;
            for (int i = 0; i < spots.Count; i++)
            {
                int j = (i + 1) % spots.Count;
                if (i == 1 && spots.Count == 2) break; // Only 1 pair for 2P
                Point a = spots[i];
                Point b = spots[j];
                double straight = Math.Sqrt(DistSq(a.X, a.Y, b.X, b.Y));
                // Allow up to 5.5x winding distance (min 260 steps) so natural U-shaped valleys & narrow chokes are NEVER blasted open from behind.
                int maxNaturalDetour = Math.Max(260, (int)(straight * 5.5));
                int walkSteps = ComputeShortestWalkableDistance(a, b, layerTerrain, layerObjects, gN, maxNaturalDetour);
                if (walkSteps >= 0) continue;

                List<Point> path = FindWeightedCorridorPath(a, b, layerTerrain, layerObjects, gN);
                if (path != null && path.Count > 0)
                {
                    CarveCorridorPath(path, layerTerrain, layerObjects, gN);
                    carved++;
                    ModLogger.Info($"[MultiBaseMapGen] Carved {path.Count}-cell fallback A* corridor connecting ({a.X},{a.Y}) <-> ({b.X},{b.Y}).");
                }
            }
            return carved;
        }

        private static int ComputeShortestWalkableDistance(
            Point start,
            Point goal,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            int gN,
            int maxDistLimit)
        {
            var dist = new int[gN, gN];
            var q = new Queue<Point>(4096);
            for (int dx = -3; dx <= 3; dx++)
            {
                for (int dy = -3; dy <= 3; dy++)
                {
                    int sx = start.X + dx, sy = start.Y + dy;
                    if (sx > 2 && sy > 2 && sx < gN - 2 && sy < gN - 2 && dist[sx, sy] == 0 && IsCellWalkable(layerTerrain, layerObjects, gN, sx, sy))
                    {
                        dist[sx, sy] = 1;
                        q.Enqueue(new Point(sx, sy));
                    }
                }
            }

            while (q.Count > 0)
            {
                Point p = q.Dequeue();
                int curD = dist[p.X, p.Y];
                if (Math.Abs(p.X - goal.X) <= 4 && Math.Abs(p.Y - goal.Y) <= 4)
                    return curD - 1;
                if (curD > maxDistLimit)
                    continue;

                for (int d = 0; d < 4; d++)
                {
                    int nx = p.X + (d == 0 ? 1 : (d == 1 ? -1 : 0));
                    int ny = p.Y + (d == 2 ? 1 : (d == 3 ? -1 : 0));
                    if (nx <= 2 || ny <= 2 || nx >= gN - 2 || ny >= gN - 2 || dist[nx, ny] != 0) continue;
                    if (!IsCellWalkable(layerTerrain, layerObjects, gN, nx, ny)) continue;
                    dist[nx, ny] = curD + 1;
                    q.Enqueue(new Point(nx, ny));
                }
            }
            return -1;
        }

        private static List<Point> FindWeightedCorridorPath(
            Point start,
            Point goal,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            int gN)
        {
            var gScore = new Dictionary<long, int>(8192);
            var cameFrom = new Dictionary<long, Point>(8192);
            var closed = new HashSet<long>();
            var open = new MinHeapAStar(2048);

            long startKey = PackCell(start.X, start.Y);
            gScore[startKey] = 0;
            open.Push(new AStarNode { X = start.X, Y = start.Y, F = Math.Abs(goal.X - start.X) + Math.Abs(goal.Y - start.Y) });

            int iters = 0;
            while (open.Count > 0 && iters++ < 200000)
            {
                AStarNode cur = open.Pop();
                long curKey = PackCell(cur.X, cur.Y);
                if (!closed.Add(curKey)) continue;

                if (Math.Abs(cur.X - goal.X) <= 3 && Math.Abs(cur.Y - goal.Y) <= 3)
                {
                    var path = new List<Point>();
                    Point trace = new Point(cur.X, cur.Y);
                    path.Add(trace);
                    while (cameFrom.TryGetValue(PackCell(trace.X, trace.Y), out Point prev))
                    {
                        trace = prev;
                        path.Add(trace);
                    }
                    path.Reverse();
                    return path;
                }

                int curG = gScore[curKey];
                for (int d = 0; d < 4; d++)
                {
                    int nx = cur.X + (d == 0 ? 1 : (d == 1 ? -1 : 0));
                    int ny = cur.Y + (d == 2 ? 1 : (d == 3 ? -1 : 0));
                    if (nx <= 10 || ny <= 10 || nx >= gN - 10 || ny >= gN - 10) continue;
                    long nKey = PackCell(nx, ny);
                    if (closed.Contains(nKey)) continue;

                    int stepCost = 1;
                    var tr = layerTerrain[nx, ny];
                    var ob = layerObjects[nx, ny];
                    if (tr != ZXMapLayerTerrainType.Earth && tr != ZXMapLayerTerrainType.Grass)
                        stepCost = 32;
                    else if (ob == ZXMapLayerObjectType.Mountain)
                        stepCost = 28;
                    else if (ob == ZXMapLayerObjectType.Tree)
                        stepCost = 4;
                    else if (ob != ZXMapLayerObjectType.None)
                        stepCost = 14;

                    int nextG = curG + stepCost;
                    if (!gScore.TryGetValue(nKey, out int oldG) || nextG < oldG)
                    {
                        gScore[nKey] = nextG;
                        cameFrom[nKey] = new Point(cur.X, cur.Y);
                        int h = Math.Abs(goal.X - nx) + Math.Abs(goal.Y - ny);
                        open.Push(new AStarNode { X = nx, Y = ny, F = nextG + h });
                    }
                }
            }
            return null;
        }

        private static void CarveCorridorPath(
            List<Point> path,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            int gN)
        {
            bool leanCorridor = OneSixTwoZeroZeroManager.IsEnvironmentActive || OneSixTwoZeroZeroManager.IsActive;
            int maxSpan = leanCorridor ? 1 : 2;
            int maxDistSq = leanCorridor ? 2 : 5;
            for (int i = 0; i < path.Count; i++)
            {
                Point p = path[i];
                for (int dx = -maxSpan; dx <= maxSpan; dx++)
                {
                    for (int dy = -maxSpan; dy <= maxSpan; dy++)
                    {
                        if (dx * dx + dy * dy > maxDistSq) continue;
                        int x = p.X + dx;
                        int y = p.Y + dy;
                        if (x <= 2 || y <= 2 || x >= gN - 2 || y >= gN - 2) continue;
                        var tr = layerTerrain[x, y];
                        var ob = layerObjects[x, y];
                        if (tr != ZXMapLayerTerrainType.Earth && tr != ZXMapLayerTerrainType.Grass)
                            layerTerrain[x, y] = ZXMapLayerTerrainType.Earth;
                        if (ob == ZXMapLayerObjectType.Mountain || ob == ZXMapLayerObjectType.Tree)
                            layerObjects[x, y] = ZXMapLayerObjectType.None;
                    }
                }
            }
        }

        private static List<NestCluster> ClusterInfectionNests(List<DXEntity> nests)
        {
            var clusters = new List<NestCluster>();
            if (nests == null || nests.Count == 0) return clusters;

            var visited = new bool[nests.Count];
            for (int i = 0; i < nests.Count; i++)
            {
                if (visited[i]) continue;
                visited[i] = true;
                var group = new List<DXEntity> { nests[i] };
                var q = new Queue<int>();
                q.Enqueue(i);

                while (q.Count > 0)
                {
                    int cur = q.Dequeue();
                    Point cp = nests[cur].Cell;
                    for (int j = 0; j < nests.Count; j++)
                    {
                        if (visited[j]) continue;
                        if (DistSq(cp.X, cp.Y, nests[j].CellX, nests[j].CellY) <= 12L * 12L &&
                            DistSq(nests[i].CellX, nests[i].CellY, nests[j].CellX, nests[j].CellY) <= 28L * 28L)
                        {
                            visited[j] = true;
                            group.Add(nests[j]);
                            q.Enqueue(j);
                        }
                    }
                }

                long sumX = 0, sumY = 0;
                for (int k = 0; k < group.Count; k++)
                {
                    sumX += group[k].CellX;
                    sumY += group[k].CellY;
                }
                var centroid = new Point((int)(sumX / group.Count), (int)(sumY / group.Count));
                int maxR = 6;
                for (int k = 0; k < group.Count; k++)
                {
                    int d = (int)Math.Ceiling(Math.Sqrt(DistSq(centroid.X, centroid.Y, group[k].CellX, group[k].CellY)));
                    if (d + 3 > maxR) maxR = d + 3;
                }
                clusters.Add(new NestCluster
                {
                    Entities = group,
                    Centroid = centroid,
                    Radius = Math.Min(32, maxR)
                });
            }
            return clusters;
        }

        private static void RelocateAndTopUpDoomVillages(
            List<NestCluster> clusters,
            List<Point> baseSpots,
            List<DXEntity> extraEntities,
            bool[,] mainWalkable,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            RectangleF playable,
            int gN,
            int playerCount,
            float factorPop,
            MultiFactionSpawnMode spawnMode,
            bool allowCloseDoomQuota,
            out bool closeDoomExempted,
            out double exemptedDoomEdgeDist,
            ref ulong rng)
        {
            closeDoomExempted = false;
            exemptedDoomEdgeDist = -1.0;
            int exemptClusterIdx = -1;
            var placedCentroids = new List<Point>();

            // First pass: keep standard safe clusters (>=34 edge), plus at most ONE native close cluster in [19, 34)
            // when allowCloseDoomQuota rolled true and the cluster meets exact vanilla Chebyshev (16 + 1.4*R) & single-victim constraints.
            var unsafeIdx = new List<int>();
            int bestCloseCandidateIdx = -1;
            double bestCloseCandidateEdge = double.MaxValue;

            if (allowCloseDoomQuota)
            {
                for (int i = 0; i < clusters.Count; i++)
                {
                    var cl = clusters[i];
                    if (!IsWithinSafePlayable(cl.Centroid.X, cl.Centroid.Y, playable, gN, 18f)) continue;
                    double edgeMin = MinEntityDistanceToBases(cl.Entities, baseSpots);
                    double dMin = MinDistanceToBases(cl.Centroid.X, cl.Centroid.Y, baseSpots);
                    if (dMin >= 28 + cl.Radius && edgeMin >= 34.0) continue; // Already standard-safe

                    if (QualifiesForVanillaCloseDoomExemption(cl, baseSpots, out double closestEdge) && closestEdge < bestCloseCandidateEdge)
                    {
                        bestCloseCandidateEdge = closestEdge;
                        bestCloseCandidateIdx = i;
                    }
                }
            }

            for (int i = 0; i < clusters.Count; i++)
            {
                var cl = clusters[i];
                double dMin = MinDistanceToBases(cl.Centroid.X, cl.Centroid.Y, baseSpots);
                double edgeMin = MinEntityDistanceToBases(cl.Entities, baseSpots);
                bool insideBounds = IsWithinSafePlayable(cl.Centroid.X, cl.Centroid.Y, playable, gN, 18f);
                bool onMainland = mainWalkable == null || HasMaskHitNear(mainWalkable, cl.Centroid.X, cl.Centroid.Y, 2, gN);
                if (onMainland && dMin >= 28 + cl.Radius && edgeMin >= 34.0 && insideBounds)
                {
                    placedCentroids.Add(cl.Centroid);
                }
                else if (onMainland && i == bestCloseCandidateIdx)
                {
                    placedCentroids.Add(cl.Centroid);
                    exemptClusterIdx = i;
                    closeDoomExempted = true;
                    exemptedDoomEdgeDist = bestCloseCandidateEdge;
                }
                else
                {
                    unsafeIdx.Add(i);
                }
            }

            // Relocate unsafe clusters strictly to outer-mid spots (>= 34 cells from ALL starter CCs — never artificially drop onto a base).
            for (int u = 0; u < unsafeIdx.Count; u++)
            {
                var cl = clusters[unsafeIdx[u]];
                Point? newSpot = FindDoomVillageSpot(baseSpots, placedCentroids, mainWalkable, layerTerrain, layerObjects, playable, gN, cl.Radius, ref rng);
                if (!newSpot.HasValue)
                {
                    for (int k = 0; k < cl.Entities.Count; k++)
                        extraEntities.Remove(cl.Entities[k]);
                    cl.Entities.Clear();
                    continue;
                }

                int dx = newSpot.Value.X - cl.Centroid.X;
                int dy = newSpot.Value.Y - cl.Centroid.Y;
                ClearCircleTerrainForVillage(newSpot.Value, cl.Radius, layerTerrain, layerObjects, gN);
                for (int k = 0; k < cl.Entities.Count; k++)
                {
                    var b = cl.Entities[k];
                    int nx = Math.Max(8, Math.Min(gN - 8, b.CellX + dx));
                    int ny = Math.Max(8, Math.Min(gN - 8, b.CellY + dy));
                    b.Cell = new Point(nx, ny);
                }
                cl.Centroid = newSpot.Value;
                clusters[unsafeIdx[u]] = cl;
                placedCentroids.Add(newSpot.Value);
            }

            // Guarantee at least targetMinClusters across the map (2P >= 2, 3P >= 3).
            int targetMinClusters = playerCount >= 3 ? 3 : 2;
            if (factorPop < 0.5f) targetMinClusters = Math.Max(1, targetMinClusters - 1);

            int attempts = 0;
            while (placedCentroids.Count < targetMinClusters && attempts++ < 8)
            {
                Point? extraSpot = null;
                if (spawnMode == MultiFactionSpawnMode.Separated && placedCentroids.Count == targetMinClusters - 1 && NextInt(ref rng, 100) < 35)
                {
                    Point center = new Point(gN / 2, gN / 2);
                    bool centerOnMainland = mainWalkable == null || HasMaskHitNear(mainWalkable, center.X, center.Y, 2, gN);
                    if (centerOnMainland && MinDistanceToBases(center.X, center.Y, baseSpots) >= 40 && !TooCloseToAny(center.X, center.Y, placedCentroids, 24))
                        extraSpot = center;
                }
                if (!extraSpot.HasValue)
                    extraSpot = FindDoomVillageSpot(baseSpots, placedCentroids, mainWalkable, layerTerrain, layerObjects, playable, gN, 9, ref rng);

                if (!extraSpot.HasValue) break;

                var created = SpawnExtraDoomVillageCluster(extraSpot.Value, 8, extraEntities, layerTerrain, layerObjects, gN, factorPop, ref rng);
                if (created.Count > 0)
                {
                    clusters.Add(new NestCluster { Entities = created, Centroid = extraSpot.Value, Radius = 8 });
                    placedCentroids.Add(extraSpot.Value);
                }
            }

            // Final per-building safety trim: 19.0 cells (vanilla floor) for the single exempted native cluster, 32.0 cells for all others.
            for (int i = 0; i < clusters.Count; i++)
            {
                var ents = clusters[i].Entities;
                if (ents == null) continue;
                double minBuildDist = (i == exemptClusterIdx) ? 19.0 : 32.0;
                for (int k = ents.Count - 1; k >= 0; k--)
                {
                    var b = ents[k];
                    if (b == null || MinDistanceToBases(b.CellX, b.CellY, baseSpots) < minBuildDist)
                    {
                        if (b != null) extraEntities.Remove(b);
                        ents.RemoveAt(k);
                    }
                }
            }
        }

        private static bool QualifiesForVanillaCloseDoomExemption(NestCluster cl, List<Point> baseSpots, out double closestEdge)
        {
            closestEdge = double.MaxValue;
            if (cl.Entities == null || cl.Entities.Count == 0 || baseSpots == null || baseSpots.Count == 0)
                return false;

            // Vanilla MapGenerator requires village center Chebyshev >= 16 + 1.4*R (min 23 for R=5) and outer houses >= ~19 cells.
            // Note: ClusterInfectionNests can chain multi-core VO villages up to Radius=26, so check true centroid floor (23) + exact building edge (>=19.5).
            int closeBaseCount = 0;

            for (int b = 0; b < baseSpots.Count; b++)
            {
                Point bp = baseSpots[b];
                int cheb = Math.Max(Math.Abs(cl.Centroid.X - bp.X), Math.Abs(cl.Centroid.Y - bp.Y));
                if (cheb < 23)
                    return false;

                double minEdgeToB = double.MaxValue;
                for (int k = 0; k < cl.Entities.Count; k++)
                {
                    var e = cl.Entities[k];
                    if (e == null) continue;
                    double d = Math.Sqrt(DistSq(e.CellX, e.CellY, bp.X, bp.Y));
                    if (d < minEdgeToB) minEdgeToB = d;
                }

                if (minEdgeToB < 19.5)
                    return false;
                if (minEdgeToB < 34.0)
                {
                    closeBaseCount++;
                    if (minEdgeToB < closestEdge) closestEdge = minEdgeToB;
                }
            }

            // Never allow a single village to simultaneously crowd 2+ bases.
            return closeBaseCount == 1;
        }

        private static Point? FindDoomVillageSpot(
            List<Point> baseSpots,
            List<Point> existingVillages,
            bool[,] mainWalkable,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            RectangleF playable,
            int gN,
            int radius,
            ref ulong rng)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                int triesLimit = pass == 0 ? 500 : 300;
                double minClear = (pass == 0 ? 32 : 28) + radius;
                double maxBaseDist = pass == 0 ? 115.0 : 120.0;
                int minVillageSep = pass == 0 ? 24 : 20;

                for (int tries = 0; tries < triesLimit; tries++)
                {
                    int x = 24 + NextInt(ref rng, Math.Max(1, gN - 48));
                    int y = 24 + NextInt(ref rng, Math.Max(1, gN - 48));
                    if (!IsWithinSafePlayable(x, y, playable, gN, 20f)) continue;
                    if (!IsCellWalkable(layerTerrain, layerObjects, gN, x, y)) continue;
                    if (mainWalkable != null && !mainWalkable[x, y]) continue;
                    double dMin = MinDistanceToBases(x, y, baseSpots);
                    if (dMin < minClear || dMin > maxBaseDist) continue;
                    if (TooCloseToAny(x, y, existingVillages, minVillageSep)) continue;
                    return new Point(x, y);
                }
            }
            return null;
        }

        private static void ClearCircleTerrainForVillage(
            Point center,
            int radius,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            int gN)
        {
            int r2 = radius * radius;
            for (int x = Math.Max(4, center.X - radius); x <= Math.Min(gN - 4, center.X + radius); x++)
            {
                int dx = x - center.X;
                for (int y = Math.Max(4, center.Y - radius); y <= Math.Min(gN - 4, center.Y + radius); y++)
                {
                    int dy = y - center.Y;
                    if (dx * dx + dy * dy > r2) continue;
                    var tr = layerTerrain[x, y];
                    if (tr != ZXMapLayerTerrainType.Earth && tr != ZXMapLayerTerrainType.Grass)
                        layerTerrain[x, y] = ZXMapLayerTerrainType.Earth;
                    var ob = layerObjects[x, y];
                    if (ob != ZXMapLayerObjectType.MineralGold && ob != ZXMapLayerObjectType.MineralIron && ob != ZXMapLayerObjectType.MineralStone)
                        layerObjects[x, y] = ZXMapLayerObjectType.None;
                }
            }
        }

        private static List<DXEntity> SpawnExtraDoomVillageCluster(
            Point center,
            int radius,
            List<DXEntity> extraEntities,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            int gN,
            float factorPop,
            ref ulong rng)
        {
            var created = new List<DXEntity>();
            var tLarge = GameBridge.GetDoomNestTemplate(2);
            var tMed = GameBridge.GetDoomNestTemplate(1);
            var tSmall = GameBridge.GetDoomNestTemplate(0);
            if (tMed == null && tSmall == null) return created;

            ClearCircleTerrainForVillage(center, radius, layerTerrain, layerObjects, gN);

            var occupied = new HashSet<long>();
            DXEntity core = (tLarge ?? tMed).CreateInstance();
            core.Cell = center;
            GameBridge.SetInfectionNestFactor(core, factorPop);
            extraEntities.Add(core);
            created.Add(core);
            MarkAreaOccupied(core.CellArea, occupied);

            int extraHouses = 5 + NextInt(ref rng, 5);
            for (int h = 0; h < extraHouses; h++)
            {
                int ox = center.X + NextInt(ref rng, radius * 2 - 2) - (radius - 1);
                int oy = center.Y + NextInt(ref rng, radius * 2 - 2) - (radius - 1);
                if (DistSq(ox, oy, center.X, center.Y) > (long)radius * radius) continue;

                DXEntityTemplate tmpl = (h % 3 == 0 && tMed != null) ? tMed : (tSmall ?? tMed);
                if (tmpl == null) continue;
                int sz = tmpl == tMed ? 5 : 4;
                if (!IsAreaFree(ox - sz / 2, oy - sz / 2, sz, sz, occupied, gN)) continue;

                DXEntity house = tmpl.CreateInstance();
                house.Cell = new Point(ox, oy);
                GameBridge.SetInfectionNestFactor(house, factorPop);
                extraEntities.Add(house);
                created.Add(house);
                MarkAreaOccupied(house.CellArea, occupied);
            }
            return created;
        }

        private static void RelocateBlockedProps(
            List<DXEntity> props,
            List<Point> baseSpots,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            RectangleF playable,
            int gN)
        {
            for (int i = 0; i < props.Count; i++)
            {
                var p = props[i];
                if (p == null) continue;
                if (MinDistanceToBases(p.CellX, p.CellY, baseSpots) >= 8.0) continue;

                for (int r = 10; r <= 28; r++)
                {
                    bool moved = false;
                    for (int dx = -r; dx <= r && !moved; dx += 2)
                    {
                        for (int dy = -r; dy <= r && !moved; dy += 2)
                        {
                            int nx = p.CellX + dx;
                            int ny = p.CellY + dy;
                            if (!IsWithinSafePlayable(nx, ny, playable, gN, 18f)) continue;
                            if (MinDistanceToBases(nx, ny, baseSpots) < 10.0) continue;
                            if (!IsCellWalkable(layerTerrain, layerObjects, gN, nx, ny)) continue;
                            if (layerTerrain[nx, ny] != ZXMapLayerTerrainType.Earth) continue;
                            p.Cell = new Point(nx, ny);
                            moved = true;
                        }
                    }
                    if (moved) break;
                }
            }
        }

        private static void RewriteZombieRingsAndBosses(
            List<Point> baseSpots,
            List<DXEntity> nestEntities,
            List<DXEntity> extraEntities,
            List<DXEntity> existingBosses,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            DXGridLayerEnum<ZXMapLayerZombies> layerZombies,
            RectangleF playable,
            int gN,
            int playerCount,
            int mapSeed,
            float factorPop,
            object randomLevelParams,
            MultiFactionSpawnMode spawnMode,
            MutationTendency tendency,
            ref ulong rng)
        {
            GetTendencyWeights(tendency, out int wChubby, out int wVenom, out int wHarpy, out float giantMult);
            GameBridge.GetMapThemeZombieProfile(
                randomLevelParams,
                out double infectedFactor,
                out double infectedDispersion,
                out int minWeak,
                out int minMed,
                out int minStrong,
                out int minPowerful);

            // Reconstruct vanilla dynamic noise layer (DXNoyseLayer); per-base SubstractCircle(-1*(1 - d^2/R^2))
            // is applied via closest-base envelope (dMin) below so Clustered bases never double/triple-subtract overlapping cones.
            var noiseLayer = new DXNoyseLayer(gN);
            var noiseRng = new DXRandom(unchecked(mapSeed ^ 0x5A4D4231));
            double z = noiseRng.NextDouble() * 1000.0;
            double ox = noiseRng.NextDouble() * 1000.0;
            double oy = noiseRng.NextDouble() * 1000.0;
            noiseLayer.FillWithNoyse(z, infectedDispersion, infectedDispersion, ox, oy);

            // Build Doom Village footprint exclusion mask so zombies never spawn inside village buildings.
            var villageMask = new bool[gN, gN];
            for (int i = 0; i < nestEntities.Count; i++)
            {
                var ne = nestEntities[i];
                if (ne == null) continue;
                Rectangle area = ne.CellArea;
                int x0 = Math.Max(0, area.Left - 1);
                int y0 = Math.Max(0, area.Top - 1);
                int x1 = Math.Min(gN - 1, area.Right + 1);
                int y1 = Math.Min(gN - 1, area.Bottom + 1);
                for (int vx = x0; vx <= x1; vx++)
                    for (int vy = y0; vy <= y1; vy++)
                        villageMask[vx, vy] = true;
            }

            double num43 = Math.Max(0.001, infectedFactor * factorPop);
            double spawnThreshold = 1.0 - num43;

            int effOuterStart = spawnMode == MultiFactionSpawnMode.Separated
                ? Math.Max(minMed + 8, minPowerful - 10)
                : minPowerful;

            bool is16200Env = OneSixTwoZeroZeroManager.IsEnvironmentActive || OneSixTwoZeroZeroManager.IsActive;
            // Recompute connectivity from all base spots AFTER simulating ZXMapDrawer's 2x2 even-grid
            // Mountain snapping so neither regular zombies, filler spawns, nor Bosses ever land inside
            // mountain-sealed pockets or detached islands (matching and strengthening vanilla array2).
            bool[,] postSnapReachable = BuildPostSnapReachableMask(
                layerTerrain,
                layerObjects,
                playable,
                gN,
                baseSpots,
                applyMountainSnap: true,
                out bool[,] snappedMountain);
            bool[,] enclosedPocketMask = is16200Env
                ? BuildExteriorEnclosedPocketMask(layerTerrain, layerObjects, playable, gN)
                : null;
            Point mapCenter = new Point(gN / 2, gN / 2);

            int prePromotionCount = 0;
            double midPromoBudget = 0.0;
            bool isLowPopCustom = string.Equals(GameBridge.GetGameStateProperty("GameMode")?.ToString(), "CustomLevel", StringComparison.Ordinal)
                && CustomMapAnalyzer.ActiveProfile != null
                && CustomMapAnalyzer.ActiveProfile.InfectedPopulation <= 105;
            CoopBalancePreset effPreset = CoopSessionManager.BalancePreset;
            bool skipLowPopPromo = is16200Env || (isLowPopCustom && effPreset == CoopBalancePreset.Balanced);
            bool lightLowPopPromo = !is16200Env && isLowPopCustom && effPreset == CoopBalancePreset.BalancedPlus;

            double outerBtkBudget = 0.0;
            int t3Emitted = 0;
            int condensedGiants = 0;
            int maxCondensedGiants = is16200Env ? 0 : (int)Math.Round((playerCount >= 3 ? 4.0 : 2.5) * giantMult);
            var fillerCandidates = new List<Point>(4096);

            // Pass 1 & 2: Apply per-base vanilla dynamic noise, then BTK-weighted mid/outer promotion.
            for (int x = 0; x < gN; x++)
            {
                for (int y = 0; y < gN; y++)
                {
                    if (!IsCellInPlayableArea(x, y, playable, gN))
                    {
                        layerZombies[x, y] = ZXMapLayerZombies.None;
                        continue;
                    }

                    var t = layerTerrain[x, y];
                    var o = layerObjects[x, y];
                    if ((t != ZXMapLayerTerrainType.Earth && t != ZXMapLayerTerrainType.Grass)
                        || o == ZXMapLayerObjectType.Mountain
                        || snappedMountain[x, y]
                        || !postSnapReachable[x, y]
                        || o == ZXMapLayerObjectType.Tree
                        || villageMask[x, y])
                    {
                        layerZombies[x, y] = ZXMapLayerZombies.None;
                        continue;
                    }

                    // Hard-clear only the 5x5 CC + immediate starter unit pad (Chebyshev <= 4); beyond 4 cells,
                    // pure vanilla SubstractCircle envelope governs near-base zombie density cleanly.
                    bool inCcClear = false;
                    for (int b = 0; b < baseSpots.Count; b++)
                    {
                        if (Math.Abs(x - baseSpots[b].X) <= 4 && Math.Abs(y - baseSpots[b].Y) <= 4)
                        {
                            inCcClear = true;
                            break;
                        }
                    }
                    if (inCcClear)
                    {
                        layerZombies[x, y] = ZXMapLayerZombies.None;
                        continue;
                    }

                    double dMin = MinDistanceToBases(x, y, baseSpots);
                    double nv = noiseLayer[x, y];
                    if (minWeak > 0 && dMin < minWeak)
                    {
                        double ratio = dMin / minWeak;
                        nv -= (1.0 - ratio * ratio);
                    }
                    if (nv < spawnThreshold)
                    {
                        layerZombies[x, y] = ZXMapLayerZombies.None;
                        continue;
                    }

                    int num49 = (int)Math.Round(4.0 * (nv - spawnThreshold) / num43);
                    ulong cellHash = Mix64(((ulong)(uint)x << 32) | (uint)y ^ (ulong)(uint)mapSeed);
                    int num51 = (int)(cellHash % 100UL);

                    ZXMapLayerZombies baseCell = ZXMapLayerZombies.None;
                    if (num51 >= 50 && dMin >= minMed)
                    {
                        if (num51 >= 60 && dMin >= effOuterStart)
                        {
                            // Preserve native uniform Powerful1/Powerful2 (1/3 Chubby, 1/3 Venom, 1/3 Harpy);
                            // apply MutationTendency weights only to promoted low/mid-tier spawns below.
                            baseCell = num49 <= 2
                                ? ZXMapLayerZombies.Powerful1
                                : ZXMapLayerZombies.Powerful2;
                        }
                        else if (num51 >= 40 && dMin >= minStrong)
                        {
                            baseCell = num49 <= 1
                                ? ZXMapLayerZombies.Strong1
                                : (num49 == 2 ? ZXMapLayerZombies.Strong2 : ZXMapLayerZombies.Strong3);
                        }
                        else
                        {
                            baseCell = num49 <= 1
                                ? ZXMapLayerZombies.Medium1
                                : (num49 == 2 ? ZXMapLayerZombies.Medium2 : ZXMapLayerZombies.Medium3);
                        }
                    }
                    else if (num51 >= 30)
                    {
                        baseCell = num49 <= 1
                            ? ZXMapLayerZombies.Weak1
                            : (num49 == 2 ? ZXMapLayerZombies.Weak2 : ZXMapLayerZombies.Weak3);
                    }

                    prePromotionCount += GetLayerZombieCellCount(baseCell);

                    if (baseCell == ZXMapLayerZombies.None)
                    {
                        layerZombies[x, y] = ZXMapLayerZombies.None;
                        if (dMin >= minWeak)
                            fillerCandidates.Add(new Point(x, y));
                        continue;
                    }

                    // Near ring (< minMed): keep 100% pure vanilla dynamic noise untouched.
                    if (dMin < minMed)
                    {
                        layerZombies[x, y] = baseCell;
                        continue;
                    }

                    if (is16200Env)
                    {
                        bool inPocket = enclosedPocketMask != null && enclosedPocketMask[x, y];
                        bool inSepCenter = spawnMode == MultiFactionSpawnMode.Separated
                            && Math.Sqrt(DistSq(x, y, mapCenter.X, mapCenter.Y)) <= 40.0;
                        if (inPocket || inSepCenter)
                        {
                            // Keep natural enclosed pockets and Separated center garden free of high-tier / boss packs.
                            layerZombies[x, y] = baseCell <= ZXMapLayerZombies.Medium1
                                ? baseCell
                                : ZXMapLayerZombies.Weak1;
                        }
                        else
                        {
                            layerZombies[x, y] = baseCell;
                        }
                        continue;
                    }

                    int cellCount = GetLayerZombieCellCount(baseCell);
                    bool isT1 = IsLayerZombieT1(baseCell);
                    bool isT2 = IsLayerZombieT2(baseCell);
                    int drawRoll = (int)((cellHash >> 4) % 100UL);

                    // Mid ring [minMed .. effOuterStart): promote 40% of T1 at 2.5:1 into Strong (70%) / Medium (30%).
                    if (dMin < effOuterStart)
                    {
                        int midThreshold = skipLowPopPromo ? 0 : (lightLowPopPromo ? 20 : 40);
                        if (isT1 && drawRoll < midThreshold)
                        {
                            midPromoBudget += cellCount;
                            if (midPromoBudget >= 2.5)
                            {
                                midPromoBudget -= 2.5;
                                layerZombies[x, y] = ((cellHash >> 8) % 10UL) < 7UL
                                    ? ZXMapLayerZombies.Strong1
                                    : ZXMapLayerZombies.Medium1;
                            }
                            else
                            {
                                layerZombies[x, y] = ZXMapLayerZombies.None;
                                fillerCandidates.Add(new Point(x, y));
                            }
                        }
                        else
                        {
                            layerZombies[x, y] = baseCell;
                        }
                        continue;
                    }

                    // Outer ring (>= effOuterStart): BTK-weighted T3 promotion (Chubby=5.0, Venom=3.0, Harpy=3.0).
                    if (!isT1 && !isT2)
                    {
                        t3Emitted++;
                        if (dMin >= 85.0 && (t3Emitted % 28 == 27) && condensedGiants < maxCondensedGiants)
                        {
                            condensedGiants++;
                            layerZombies[x, y] = ZXMapLayerZombies.None;
                        }
                        else
                        {
                            layerZombies[x, y] = baseCell;
                        }
                        continue;
                    }

                    int t1OuterThresh = skipLowPopPromo ? 0 : (lightLowPopPromo ? 35 : 70);
                    int t2OuterThresh = skipLowPopPromo ? 0 : (lightLowPopPromo ? 25 : 50);
                    bool promoteOuter = (isT1 && drawRoll < t1OuterThresh) || (isT2 && drawRoll < t2OuterThresh);
                    if (!promoteOuter)
                    {
                        layerZombies[x, y] = baseCell;
                        continue;
                    }

                    // Pure BTK-weighted outer promotion on native 1.0x InfectedFactor:
                    // compress redundant T1/T2 counts into T3 elites without cutting native T3 spawns.
                    outerBtkBudget += isT1 ? cellCount : cellCount * 1.6;
                    ZXMapLayerZombies singleElite = PickTendencyEliteEnum((int)((cellHash >> 12) % 100UL), false, wChubby, wVenom, wHarpy);
                    double unitCost = (singleElite == ZXMapLayerZombies.Chubbies1) ? 5.0 : 3.0;

                    if (outerBtkBudget >= unitCost)
                    {
                        t3Emitted++;
                        bool twoUnits = num49 >= 2 && (t3Emitted % 2 == 0) && outerBtkBudget >= unitCost * 2.0;
                        outerBtkBudget -= twoUnits ? unitCost * 2.0 : unitCost;

                        if (dMin >= 85.0 && (t3Emitted % 28 == 27) && condensedGiants < maxCondensedGiants)
                        {
                            condensedGiants++;
                            layerZombies[x, y] = ZXMapLayerZombies.None;
                        }
                        else
                        {
                            layerZombies[x, y] = PickTendencyEliteEnum((int)((cellHash >> 12) % 100UL), twoUnits, wChubby, wVenom, wHarpy);
                        }
                    }
                    else
                    {
                        layerZombies[x, y] = ZXMapLayerZombies.None;
                        fillerCandidates.Add(new Point(x, y));
                    }
                }
            }

            // Pass 3: Ensure total entity count stays proportional to prePromotionCount (>=80%)
            // without exceeding the 25k 30Hz lockstep ceiling.
            int currentCount = 0;
            for (int x = 4; x < gN - 4; x++)
                for (int y = 4; y < gN - 4; y++)
                    currentCount += GetLayerZombieCellCount(layerZombies[x, y]);

            int targetTotal = Math.Min(25000, (int)Math.Round(prePromotionCount * 0.85));
            if (currentCount < targetTotal && fillerCandidates.Count > 0)
            {
                int need = targetTotal - currentCount;
                int stride = fillerCandidates.Count > need ? Math.Max(1, fillerCandidates.Count / Math.Max(1, need / 2 + 1)) : 1;
                int startIdx = NextInt(ref rng, fillerCandidates.Count);
                for (int step = 0; step < fillerCandidates.Count && currentCount < targetTotal; step++)
                {
                    int idx = (startIdx + step * stride) % fillerCandidates.Count;
                    Point pt = fillerCandidates[idx];
                    if (layerZombies[pt.X, pt.Y] != ZXMapLayerZombies.None) continue;

                    ulong fh = Mix64(((ulong)(uint)pt.X << 32) | (uint)pt.Y ^ (ulong)(uint)mapSeed ^ 0x46494C4CUL);
                    int r100 = (int)(fh % 100UL);
                    ZXMapLayerZombies fill = r100 < 50
                        ? ZXMapLayerZombies.Weak2
                        : (r100 < 75 ? ZXMapLayerZombies.Runners1 : ZXMapLayerZombies.Medium1);
                    layerZombies[pt.X, pt.Y] = fill;
                    currentCount += GetLayerZombieCellCount(fill);
                }
            }

            // Clamp existing Giants (>=70) and Mutants (>=64) away from all starter bases (matching vanilla).
            var placedBossSpots = new List<Point>();
            for (int i = 0; i < existingBosses.Count; i++)
            {
                var b = existingBosses[i];
                bool isMutant = GameBridge.TypeZombieMutant != null && GameBridge.TypeZombieMutant.IsInstanceOfType(b);
                double minReq = isMutant ? 64.0 : 70.0;
                bool bossDisconnected = b.CellX < 0 || b.CellY < 0 || b.CellX >= gN || b.CellY >= gN
                    || snappedMountain[b.CellX, b.CellY] || !postSnapReachable[b.CellX, b.CellY];
                bool needsRelocate = bossDisconnected || MinDistanceToBases(b.CellX, b.CellY, baseSpots) < minReq;
                if (is16200Env && !needsRelocate)
                {
                    if (enclosedPocketMask != null && b.CellX >= 0 && b.CellY >= 0 && b.CellX < gN && b.CellY < gN && enclosedPocketMask[b.CellX, b.CellY])
                        needsRelocate = true;
                    else if (spawnMode == MultiFactionSpawnMode.Separated
                        && Math.Sqrt(DistSq(b.CellX, b.CellY, mapCenter.X, mapCenter.Y)) < 48.0)
                        needsRelocate = true;
                }

                if (needsRelocate)
                {
                    Point? spot = FindOuterBossSpot(
                        baseSpots,
                        placedBossSpots,
                        layerTerrain,
                        layerObjects,
                        playable,
                        gN,
                        minReq,
                        i % baseSpots.Count,
                        ref rng,
                        is16200Env,
                        enclosedPocketMask,
                        postSnapReachable,
                        snappedMountain,
                        villageMask);
                    if (spot.HasValue)
                    {
                        b.Cell = spot.Value;
                        layerZombies[spot.Value.X, spot.Value.Y] = ZXMapLayerZombies.None;
                    }
                }
                placedBossSpots.Add(b.Cell);
            }

            // Spawn condensed Giants evenly distributed across outer player sectors (d_min >= 85).
            var giantTemplate = GameBridge.GetEntityTemplateByType(GameBridge.TypeZombieGiant);
            if (giantTemplate != null && condensedGiants > 0)
            {
                for (int g = 0; g < condensedGiants; g++)
                {
                    int sectorIdx = g % baseSpots.Count;
                    Point? spot = FindOuterBossSpot(
                        baseSpots,
                        placedBossSpots,
                        layerTerrain,
                        layerObjects,
                        playable,
                        gN,
                        85.0,
                        sectorIdx,
                        ref rng,
                        is16200OuterMode: false,
                        enclosedPocketMask: null,
                        reachableMask: postSnapReachable,
                        blockedMountainMask: snappedMountain,
                        excludedMask: villageMask);
                    if (!spot.HasValue) continue;

                    DXEntity giant = giantTemplate.CreateInstance();
                    giant.Cell = spot.Value;
                    GameBridge.SetZombieRoamingDistance(giant, 54);
                    GameBridge.AttachAutoMiniMapInfo(giant);
                    extraEntities.Add(giant);
                    placedBossSpots.Add(spot.Value);
                    layerZombies[spot.Value.X, spot.Value.Y] = ZXMapLayerZombies.None;
                }
            }
        }

        private static Point? FindOuterBossSpot(
            List<Point> baseSpots,
            List<Point> existingBosses,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            RectangleF playable,
            int gN,
            double minBaseDist,
            int preferredSectorIdx,
            ref ulong rng,
            bool is16200OuterMode = false,
            bool[,] enclosedPocketMask = null,
            bool[,] reachableMask = null,
            bool[,] blockedMountainMask = null,
            bool[,] excludedMask = null)
        {
            Point center = new Point(gN / 2, gN / 2);
            Point prefBase = baseSpots[preferredSectorIdx % baseSpots.Count];
            double prefAngle = Math.Atan2(prefBase.Y - center.Y, prefBase.X - center.X);
            int[] spacingSchedule = is16200OuterMode ? new[] { 24, 18, 13, 9, 6 } : new[] { 24 };
            double minCenterDist = is16200OuterMode ? Math.Max(68.0, gN * 0.21) : 0.0;

            for (int si = 0; si < spacingSchedule.Length; si++)
            {
                int minBossSep = spacingSchedule[si];
                int maxTries = is16200OuterMode ? 320 : 450;
                for (int tries = 0; tries < maxTries; tries++)
                {
                    int x, y;
                    if (tries < (maxTries * 2) / 3)
                    {
                        double ang = prefAngle + (NextDouble(ref rng) - 0.5) * 1.4;
                        double r = minBaseDist + NextDouble(ref rng) * 38.0;
                        x = prefBase.X + (int)Math.Round(Math.Cos(ang) * r);
                        y = prefBase.Y + (int)Math.Round(Math.Sin(ang) * r);
                    }
                    else
                    {
                        x = 16 + NextInt(ref rng, Math.Max(1, gN - 32));
                        y = 16 + NextInt(ref rng, Math.Max(1, gN - 32));
                    }

                    if (!IsWithinSafePlayable(x, y, playable, gN, 14f)) continue;
                    if (!IsCellWalkable(layerTerrain, layerObjects, gN, x, y)) continue;
                    if (blockedMountainMask != null && blockedMountainMask[x, y]) continue;
                    if (reachableMask != null && !reachableMask[x, y]) continue;
                    if (excludedMask != null && excludedMask[x, y]) continue;
                    if (enclosedPocketMask != null && enclosedPocketMask[x, y]) continue;
                    if (minCenterDist > 0.0 && Math.Sqrt(DistSq(x, y, center.X, center.Y)) < minCenterDist) continue;
                    if (MinDistanceToBases(x, y, baseSpots) < minBaseDist) continue;
                    if (TooCloseToAny(x, y, existingBosses, minBossSep)) continue;
                    return new Point(x, y);
                }
            }
            return null;
        }

        private static bool HasMaskHitNear(bool[,] mask, int cx, int cy, int radius, int gN)
        {
            if (mask == null) return true;
            for (int x = Math.Max(0, cx - radius); x <= Math.Min(gN - 1, cx + radius); x++)
                for (int y = Math.Max(0, cy - radius); y <= Math.Min(gN - 1, cy + radius); y++)
                    if (mask[x, y]) return true;
            return false;
        }

        /// <summary>
        /// Mirrors ZXMapDrawer's exact 2x2 even-grid Mountain alignment pass (i = 8..2*((gN-2)/2)-2, j = 4..gN-4 step 2):
        /// an even-corner Mountain expands to the full 2x2 block, while a non-Mountain even corner clears the other 3 cells.
        /// </summary>
        internal static void ApplyMountain2x2EvenGridSnap(bool[,] origMountain, bool[,] snappedMountain, int gN)
        {
            if (origMountain == null || snappedMountain == null || gN <= 0)
                return;

            for (int x = 0; x < gN; x++)
                for (int y = 0; y < gN; y++)
                    snappedMountain[x, y] = origMountain[x, y];

            int halfEnd = (gN - 2) / 2;
            for (int bi = 4; bi < halfEnd; bi++)
            {
                int i = 2 * bi;
                if (i + 1 >= gN) continue;
                for (int j = 4; j < gN - 2; j += 2)
                {
                    if (j + 1 >= gN) continue;
                    if (origMountain[i, j])
                    {
                        snappedMountain[i, j + 1] = true;
                        snappedMountain[i + 1, j + 1] = true;
                        snappedMountain[i + 1, j] = true;
                    }
                    else
                    {
                        snappedMountain[i + 1, j] = false;
                        snappedMountain[i + 1, j + 1] = false;
                        snappedMountain[i, j + 1] = false;
                    }
                }
            }
        }

        /// <summary>
        /// 4-connected BFS reachability from all CommandCenter starter pads across walkable land.
        /// Matches PathFinderFast's non-corner-cutting walkability and ignores buildings so Doom Villages
        /// or starter CCs never artificially seal off exterior ground.
        /// </summary>
        internal static bool[,] ComputeReachableMaskFromBases(
            bool[,] terrainLand,
            bool[,] mountain,
            bool[,] tree,
            bool[,] inPlayable,
            int gN,
            IList<Point> seedBases)
        {
            var reachable = new bool[gN, gN];
            if (terrainLand == null || mountain == null || tree == null || seedBases == null || seedBases.Count == 0 || gN <= 4)
                return reachable;

            bool IsPassable(int x, int y)
            {
                if ((uint)x >= (uint)gN || (uint)y >= (uint)gN) return false;
                if (inPlayable != null && !inPlayable[x, y]) return false;
                return terrainLand[x, y] && !mountain[x, y] && !tree[x, y];
            }

            var qx = new int[Math.Max(1024, gN * 4)];
            var qy = new int[qx.Length];
            int head = 0, tail = 0;

            void EnqueueCell(int x, int y)
            {
                if (!IsPassable(x, y) || reachable[x, y]) return;
                reachable[x, y] = true;
                if (tail >= qx.Length)
                {
                    Array.Resize(ref qx, qx.Length * 2);
                    Array.Resize(ref qy, qy.Length * 2);
                }
                qx[tail] = x;
                qy[tail] = y;
                tail++;
            }

            for (int b = 0; b < seedBases.Count; b++)
            {
                Point bp = seedBases[b];
                for (int dx = -4; dx <= 4; dx++)
                    for (int dy = -4; dy <= 4; dy++)
                        EnqueueCell(bp.X + dx, bp.Y + dy);
            }

            while (head < tail)
            {
                int px = qx[head];
                int py = qy[head];
                head++;

                EnqueueCell(px + 1, py);
                EnqueueCell(px - 1, py);
                EnqueueCell(px, py + 1);
                EnqueueCell(px, py - 1);
            }

            return reachable;
        }

        internal static bool[,] BuildPostSnapReachableMask(
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            RectangleF playable,
            int gN,
            IList<Point> seedBases,
            bool applyMountainSnap,
            out bool[,] effectiveMountain)
        {
            var terrainLand = new bool[gN, gN];
            var origMountain = new bool[gN, gN];
            var tree = new bool[gN, gN];
            var inPlayable = new bool[gN, gN];

            for (int x = 0; x < gN; x++)
            {
                for (int y = 0; y < gN; y++)
                {
                    var tr = layerTerrain[x, y];
                    var ob = layerObjects[x, y];
                    terrainLand[x, y] = tr == ZXMapLayerTerrainType.Earth || tr == ZXMapLayerTerrainType.Grass;
                    origMountain[x, y] = ob == ZXMapLayerObjectType.Mountain;
                    tree[x, y] = ob == ZXMapLayerObjectType.Tree;
                    inPlayable[x, y] = IsCellInPlayableArea(x, y, playable, gN);
                }
            }

            if (applyMountainSnap)
            {
                effectiveMountain = new bool[gN, gN];
                ApplyMountain2x2EvenGridSnap(origMountain, effectiveMountain, gN);
            }
            else
            {
                effectiveMountain = origMountain;
            }

            return ComputeReachableMaskFromBases(terrainLand, effectiveMountain, tree, inPlayable, gN, seedBases);
        }

        /// <summary>
        /// Post-ZXMapDrawer safety pass for Mod-generated survival maps: removes any non-Boss zombie
        /// (and relocates any Boss when a safe reachable outer spot exists) left inside an isolated
        /// pocket sealed off by ZXMapDrawer's 2x2 even-grid Mountain alignment.
        /// </summary>
        internal static void PruneDisconnectedInitialZombiesAfterDraw(object mapDrawer, DXLevel level)
        {
            if (mapDrawer == null || level == null || level.Entities == null || level.Entities.Count == 0)
                return;

            if (!GameBridge.TryGetMapDrawerLayers(
                    mapDrawer,
                    out DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
                    out DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
                    out int gN)
                || layerTerrain == null || layerObjects == null || gN <= 8)
            {
                return;
            }

            var entities = level.Entities;
            var ccCells = new List<Point>(4);
            var existingBossSpots = new List<Point>(16);
            bool[,] villageMask = null;

            for (int i = 0; i < entities.Count; i++)
            {
                DXEntity ent = entities[i];
                if (ent == null || ent.Disposed) continue;
                if (GameBridge.IsCommandCenter(ent))
                {
                    ccCells.Add(ent.Cell);
                }
                else if (GameBridge.IsInfectionNestEntity(ent))
                {
                    if (villageMask == null) villageMask = new bool[gN, gN];
                    Rectangle area = ent.CellArea;
                    int x0 = Math.Max(0, area.Left - 1);
                    int y0 = Math.Max(0, area.Top - 1);
                    int x1 = Math.Min(gN - 1, area.Right + 1);
                    int y1 = Math.Min(gN - 1, area.Bottom + 1);
                    for (int vx = x0; vx <= x1; vx++)
                        for (int vy = y0; vy <= y1; vy++)
                            villageMask[vx, vy] = true;
                }
                else if (GameBridge.IsBossZombieType(ent.GetType()))
                {
                    existingBossSpots.Add(ent.Cell);
                }
            }

            if (ccCells.Count == 0)
                return;

            bool[,] reachable = BuildPostSnapReachableMask(
                layerTerrain,
                layerObjects,
                level.PlayableArea,
                gN,
                ccCells,
                applyMountainSnap: false,
                out bool[,] liveMountain);

            int pruned = 0;
            int relocatedBosses = 0;
            int stuckBosses = 0;
            ulong bossRng = Mix64((ulong)(uint)Determinism.LockstepClock.EffectiveLoadSeed ^ 0x5052554E45424F53UL);

            for (int i = entities.Count - 1; i >= 0; i--)
            {
                DXEntity ent = entities[i];
                if (ent == null || ent.Disposed) continue;
                Type et = ent.GetType();
                if (!GameBridge.IsZombieType(et)) continue;

                int cx = ent.CellX;
                int cy = ent.CellY;
                if (cx >= 0 && cy >= 0 && cx < gN && cy < gN && !liveMountain[cx, cy] && reachable[cx, cy])
                    continue;

                if (GameBridge.IsBossZombieType(et))
                {
                    bool isMutant = GameBridge.TypeZombieMutant != null && GameBridge.TypeZombieMutant.IsInstanceOfType(ent);
                    double minReq = isMutant ? 64.0 : 70.0;
                    Point? spot = FindOuterBossSpot(
                        ccCells,
                        existingBossSpots,
                        layerTerrain,
                        layerObjects,
                        level.PlayableArea,
                        gN,
                        minReq,
                        relocatedBosses % ccCells.Count,
                        ref bossRng,
                        is16200OuterMode: false,
                        enclosedPocketMask: null,
                        reachableMask: reachable,
                        blockedMountainMask: liveMountain,
                        excludedMask: villageMask);
                    if (spot.HasValue)
                    {
                        ent.Cell = spot.Value;
                        existingBossSpots.Add(spot.Value);
                        relocatedBosses++;
                    }
                    else
                    {
                        stuckBosses++;
                    }
                    continue;
                }

                try
                {
                    if (ent.InScene) ent.RemoveFromScene();
                }
                catch { }
                entities.RemoveAt(i);
                try { DXEntityPool.Free(ent); } catch { }
                pruned++;
            }

            if (pruned > 0 || relocatedBosses > 0 || stuckBosses > 0)
            {
                ModLogger.Info($"[MultiBaseMapGen] Post-draw connectivity cleanup: pruned={pruned} disconnected zombies, relocatedBosses={relocatedBosses}, unrelocatedBosses={stuckBosses}.");
            }
        }

        internal static bool[,] BuildExteriorEnclosedPocketMask(
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            RectangleF playable,
            int gN)
        {
            var pocket = new bool[gN, gN];
            if (layerTerrain == null || layerObjects == null || gN <= 8)
                return pocket;

            var visited = new bool[gN, gN];
            var q = new Queue<Point>(4096);

            bool IsPassable(int cx, int cy)
            {
                if (cx < 0 || cy < 0 || cx >= gN || cy >= gN) return false;
                if (!IsCellInPlayableArea(cx, cy, playable, gN)) return false;
                var tr = layerTerrain[cx, cy];
                var ob = layerObjects[cx, cy];
                return (tr == ZXMapLayerTerrainType.Earth || tr == ZXMapLayerTerrainType.Grass)
                    && ob != ZXMapLayerObjectType.Mountain;
            }

            // Seed exterior passable frontier cells that touch non-playable edge margin.
            for (int x = 4; x < gN - 4; x++)
            {
                for (int y = 4; y < gN - 4; y++)
                {
                    if (!IsPassable(x, y)) continue;
                    if (!IsCellInPlayableArea(x - 1, y, playable, gN)
                        || !IsCellInPlayableArea(x + 1, y, playable, gN)
                        || !IsCellInPlayableArea(x, y - 1, playable, gN)
                        || !IsCellInPlayableArea(x, y + 1, playable, gN)
                        || !IsWithinSafePlayable(x, y, playable, gN, 6f))
                    {
                        visited[x, y] = true;
                        q.Enqueue(new Point(x, y));
                    }
                }
            }

            int[] dx4 = { 1, -1, 0, 0 };
            int[] dy4 = { 0, 0, 1, -1 };
            while (q.Count > 0)
            {
                Point cur = q.Dequeue();
                for (int d = 0; d < 4; d++)
                {
                    int nx = cur.X + dx4[d];
                    int ny = cur.Y + dy4[d];
                    if (nx < 0 || ny < 0 || nx >= gN || ny >= gN || visited[nx, ny]) continue;
                    if (!IsPassable(nx, ny)) continue;
                    visited[nx, ny] = true;
                    q.Enqueue(new Point(nx, ny));
                }
            }

            for (int x = 4; x < gN - 4; x++)
            {
                for (int y = 4; y < gN - 4; y++)
                {
                    if (IsPassable(x, y) && !visited[x, y])
                        pocket[x, y] = true;
                }
            }
            return pocket;
        }

        private static void GetTendencyWeights(MutationTendency t, out int wChubby, out int wVenom, out int wHarpy, out float giantMult)
        {
            switch (t)
            {
                case MutationTendency.HeavyArmor:
                    wChubby = 70; wVenom = 15; wHarpy = 15; giantMult = 1.3f;
                    return;
                case MutationTendency.Caustic:
                    wChubby = 20; wVenom = 65; wHarpy = 15; giantMult = 1.0f;
                    return;
                case MutationTendency.SwarmHunter:
                    wChubby = 20; wVenom = 20; wHarpy = 60; giantMult = 1.0f;
                    return;
                default:
                    wChubby = 45; wVenom = 35; wHarpy = 20; giantMult = 1.0f;
                    return;
            }
        }

        private static ZXMapLayerZombies PickTendencyEliteEnum(int roll100, bool twoUnits, int wChubby, int wVenom, int wHarpy)
        {
            int total = Math.Max(1, wChubby + wVenom + wHarpy);
            int r = roll100 % total;
            if (r < wChubby)
                return twoUnits ? ZXMapLayerZombies.Chubbies2 : ZXMapLayerZombies.Chubbies1;
            if (r < wChubby + wVenom)
                return twoUnits ? ZXMapLayerZombies.Venoms2 : ZXMapLayerZombies.Venoms1;
            return twoUnits ? ZXMapLayerZombies.Harpies2 : ZXMapLayerZombies.Harpies1;
        }

        private static int GetLayerZombieCellCount(ZXMapLayerZombies v)
        {
            switch (v)
            {
                case ZXMapLayerZombies.Weak3:
                case ZXMapLayerZombies.Runners3:
                case ZXMapLayerZombies.Medium3:
                case ZXMapLayerZombies.Strong3:
                case ZXMapLayerZombies.Harpies3:
                case ZXMapLayerZombies.Venoms3:
                case ZXMapLayerZombies.Chubbies3:
                    return 3;
                case ZXMapLayerZombies.Weak2:
                case ZXMapLayerZombies.Runners2:
                case ZXMapLayerZombies.Medium2:
                case ZXMapLayerZombies.Strong2:
                case ZXMapLayerZombies.Powerful2:
                case ZXMapLayerZombies.Harpies2:
                case ZXMapLayerZombies.Venoms2:
                case ZXMapLayerZombies.Chubbies2:
                    return 2;
                default:
                    return v == ZXMapLayerZombies.None ? 0 : 1;
            }
        }

        private static bool IsLayerZombieT1(ZXMapLayerZombies v)
        {
            return v == ZXMapLayerZombies.Weak1 || v == ZXMapLayerZombies.Weak2 || v == ZXMapLayerZombies.Weak3;
        }

        private static bool IsLayerZombieT2(ZXMapLayerZombies v)
        {
            return v == ZXMapLayerZombies.Runners1 || v == ZXMapLayerZombies.Runners2 || v == ZXMapLayerZombies.Runners3 ||
                   v == ZXMapLayerZombies.Medium1 || v == ZXMapLayerZombies.Medium2 || v == ZXMapLayerZombies.Medium3 ||
                   v == ZXMapLayerZombies.Strong1 || v == ZXMapLayerZombies.Strong2 || v == ZXMapLayerZombies.Strong3;
        }

        internal static void MeasureBaseFunnelDiagnostics(
            int cx,
            int cy,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            RectangleF playable,
            int gN,
            out int landR14,
            out int walkOpen45,
            out int landReach45)
        {
            EvaluateCandidateFunnel(
                cx, cy, layerTerrain, layerObjects, playable, gN,
                out landR14, out walkOpen45, out landReach45,
                out _, out _, out _, out _, out _);
        }

        private static bool TouchesMainWalkable(
            int cx,
            int cy,
            bool[,] mainWalkable,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            int gN)
        {
            int directCount = 0;
            for (int x = cx - 4; x <= cx + 4; x++)
            {
                for (int y = cy - 4; y <= cy + 4; y++)
                {
                    if (x > 2 && y > 2 && x < gN - 2 && y < gN - 2 && mainWalkable[x, y])
                    {
                        directCount++;
                        if (directCount >= 2) return true;
                    }
                }
            }

            // Allow a thin forest glade separated from mainWalkable ONLY by 1-3 Tree cells on dry land (never Water/Mountain).
            for (int r = 5; r <= 7; r++)
            {
                for (int dx = -r; dx <= r; dx++)
                {
                    for (int dy = -r; dy <= r; dy++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                        int tx = cx + dx, ty = cy + dy;
                        if (tx <= 3 || ty <= 3 || tx >= gN - 3 || ty >= gN - 3 || !mainWalkable[tx, ty]) continue;

                        bool pureTreeBridge = true;
                        int steps = Math.Max(Math.Abs(dx), Math.Abs(dy));
                        for (int s = 3; s <= steps && pureTreeBridge; s++)
                        {
                            int px = cx + (int)Math.Round(dx * (s / (double)steps));
                            int py = cy + (int)Math.Round(dy * (s / (double)steps));
                            var tr = layerTerrain[px, py];
                            var ob = layerObjects[px, py];
                            if ((tr != ZXMapLayerTerrainType.Earth && tr != ZXMapLayerTerrainType.Grass) ||
                                (ob != ZXMapLayerObjectType.None && ob != ZXMapLayerObjectType.Tree))
                            {
                                pureTreeBridge = false;
                            }
                        }
                        if (pureTreeBridge) return true;
                    }
                }
            }

            return false;
        }

        [ThreadStatic]
        private static int[] _funnelDist;
        [ThreadStatic]
        private static int[] _funnelWalkDist;
        [ThreadStatic]
        private static int[] _funnelQx;
        [ThreadStatic]
        private static int[] _funnelQy;

        private static bool EvaluateCandidateFunnel(
            int cx,
            int cy,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            RectangleF playable,
            int gN,
            out int landR14,
            out int walkOpen45,
            out int landReach45,
            out int openBuild16,
            out int trees16,
            out int grass16,
            out int stone24,
            out int mountainNear6To8)
        {
            landR14 = 0;
            walkOpen45 = 0;
            landReach45 = 0;
            openBuild16 = 0;
            trees16 = 0;
            grass16 = 0;
            stone24 = 0;
            mountainNear6To8 = 0;

            const int maxStep = 45;
            const int win = maxStep * 2 + 1; // 91x91 local window
            const int winLen = win * win;

            if (_funnelDist == null || _funnelDist.Length < winLen)
            {
                _funnelDist = new int[winLen];
                _funnelWalkDist = new int[winLen];
                _funnelQx = new int[winLen];
                _funnelQy = new int[winLen];
            }
            else
            {
                Array.Clear(_funnelDist, 0, winLen);
                Array.Clear(_funnelWalkDist, 0, winLen);
            }

            // Count nearby tall mountain massifs in [-8..+8] for soft visual overhang penalty.
            for (int mx = Math.Max(2, cx - 8); mx <= Math.Min(gN - 3, cx + 8); mx++)
            {
                for (int my = Math.Max(2, cy - 8); my <= Math.Min(gN - 3, cy + 8); my++)
                {
                    if (layerObjects[mx, my] == ZXMapLayerObjectType.Mountain)
                        mountainNear6To8++;
                }
            }

            // Pass A: Non-water, non-mountain reachable land funnel up to 45 steps (counts ONLY land-connected resources!).
            int head = 0, tail = 0;
            for (int dx = -3; dx <= 3; dx++)
            {
                for (int dy = -3; dy <= 3; dy++)
                {
                    int sx = cx + dx, sy = cy + dy;
                    if (sx < 4 || sy < 4 || sx >= gN - 4 || sy >= gN - 4) continue;
                    int idx = (dy + maxStep) * win + (dx + maxStep);
                    _funnelDist[idx] = 1;
                    _funnelQx[tail] = sx;
                    _funnelQy[tail] = sy;
                    tail++;
                }
            }

            while (head < tail)
            {
                int px = _funnelQx[head];
                int py = _funnelQy[head];
                head++;

                int ldx = px - cx, ldy = py - cy;
                int curD = _funnelDist[(ldy + maxStep) * win + (ldx + maxStep)];
                int d2 = ldx * ldx + ldy * ldy;

                var tr = layerTerrain[px, py];
                var ob = layerObjects[px, py];
                bool inPad = Math.Abs(ldx) <= 3 && Math.Abs(ldy) <= 3;

                landReach45++;
                if (d2 <= 14 * 14) landR14++;
                if (d2 <= 24 * 24 && ob == ZXMapLayerObjectType.MineralStone) stone24++;
                if (d2 <= 16 * 16)
                {
                    if (!inPad && ob == ZXMapLayerObjectType.Tree) trees16++;
                    if (tr == ZXMapLayerTerrainType.Grass) grass16++;
                    if (inPad || ob == ZXMapLayerObjectType.None) openBuild16++;
                }

                if (curD > maxStep) continue;

                for (int d = 0; d < 4; d++)
                {
                    int nx = px + (d == 0 ? 1 : (d == 1 ? -1 : 0));
                    int ny = py + (d == 2 ? 1 : (d == 3 ? -1 : 0));
                    int ndx = nx - cx, ndy = ny - cy;
                    if (Math.Abs(ndx) > maxStep || Math.Abs(ndy) > maxStep) continue;
                    if (nx < 4 || ny < 4 || nx >= gN - 4 || ny >= gN - 4) continue;
                    int nIdx = (ndy + maxStep) * win + (ndx + maxStep);
                    if (_funnelDist[nIdx] != 0) continue;
                    if (!IsCellInPlayableArea(nx, ny, playable, gN)) continue;

                    var ntr = layerTerrain[nx, ny];
                    var nob = layerObjects[nx, ny];
                    if (ntr != ZXMapLayerTerrainType.Earth && ntr != ZXMapLayerTerrainType.Grass) continue;
                    if (nob == ZXMapLayerObjectType.Mountain) continue;

                    _funnelDist[nIdx] = curD + 1;
                    _funnelQx[tail] = nx;
                    _funnelQy[tail] = ny;
                    tail++;
                }
            }

            // Pass B: Immediately walkable open cells within <=45 steps (treating 7x7 pad as open, allowing 1 short tree exit if needed).
            head = 0;
            tail = 0;
            for (int dx = -3; dx <= 3; dx++)
            {
                for (int dy = -3; dy <= 3; dy++)
                {
                    int sx = cx + dx, sy = cy + dy;
                    if (sx < 4 || sy < 4 || sx >= gN - 4 || sy >= gN - 4) continue;
                    int idx = (dy + maxStep) * win + (dx + maxStep);
                    _funnelWalkDist[idx] = 1;
                    _funnelQx[tail] = sx;
                    _funnelQy[tail] = sy;
                    tail++;
                }
            }

            // If ring 4 is wrapped in forest, seed the nearest open walkable cell within r<=7 reachable via pure trees (matching PrepareBasePad).
            bool hasRing4Walk = false;
            for (int dx = -4; dx <= 4 && !hasRing4Walk; dx++)
            {
                for (int dy = -4; dy <= 4 && !hasRing4Walk; dy++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != 4) continue;
                    if (IsCellWalkable(layerTerrain, layerObjects, gN, cx + dx, cy + dy))
                        hasRing4Walk = true;
                }
            }
            if (!hasRing4Walk)
            {
                for (int r = 5; r <= 7 && !hasRing4Walk; r++)
                {
                    for (int dx = -r; dx <= r && !hasRing4Walk; dx++)
                    {
                        for (int dy = -r; dy <= r && !hasRing4Walk; dy++)
                        {
                            if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                            int tx = cx + dx, ty = cy + dy;
                            if (!IsCellWalkable(layerTerrain, layerObjects, gN, tx, ty)) continue;
                            int idx = (dy + maxStep) * win + (dx + maxStep);
                            if (_funnelDist[idx] != 0 && _funnelDist[idx] <= r + 2)
                            {
                                _funnelWalkDist[idx] = r;
                                _funnelQx[tail] = tx;
                                _funnelQy[tail] = ty;
                                tail++;
                                hasRing4Walk = true;
                            }
                        }
                    }
                }
            }

            while (head < tail)
            {
                int px = _funnelQx[head];
                int py = _funnelQy[head];
                head++;

                int ldx = px - cx, ldy = py - cy;
                int curD = _funnelWalkDist[(ldy + maxStep) * win + (ldx + maxStep)];
                walkOpen45++;
                if (curD > maxStep) continue;

                for (int d = 0; d < 4; d++)
                {
                    int nx = px + (d == 0 ? 1 : (d == 1 ? -1 : 0));
                    int ny = py + (d == 2 ? 1 : (d == 3 ? -1 : 0));
                    int ndx = nx - cx, ndy = ny - cy;
                    if (Math.Abs(ndx) > maxStep || Math.Abs(ndy) > maxStep) continue;
                    if (nx < 4 || ny < 4 || nx >= gN - 4 || ny >= gN - 4) continue;
                    int nIdx = (ndy + maxStep) * win + (ndx + maxStep);
                    if (_funnelWalkDist[nIdx] != 0) continue;
                    if (!IsCellInPlayableArea(nx, ny, playable, gN)) continue;
                    if (!IsCellWalkable(layerTerrain, layerObjects, gN, nx, ny)) continue;

                    _funnelWalkDist[nIdx] = curD + 1;
                    _funnelQx[tail] = nx;
                    _funnelQy[tail] = ny;
                    tail++;
                }
            }

            return true;
        }

        private static bool IsPadSuitableForBase(
            int cx,
            int cy,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            HashSet<long> blockedCells,
            int gN,
            bool allowTrees,
            bool strictMountainOverhang = true)
        {
            // Keep [-6..+5] clear of Mountain so ZXMapDrawer's 2x2 even-grid expansion & 2.5x giant peaks never clip into the 5x5 CC.
            int mMin = strictMountainOverhang ? -6 : -4;
            int mMax = strictMountainOverhang ? 5 : 4;

            for (int x = cx + mMin; x <= cx + mMax; x++)
            {
                for (int y = cy + mMin; y <= cy + mMax; y++)
                {
                    if (x < 4 || y < 4 || x >= gN - 4 || y >= gN - 4) return false;
                    var o = layerObjects[x, y];
                    if (o == ZXMapLayerObjectType.Mountain) return false;

                    if (Math.Abs(x - cx) <= 3 && Math.Abs(y - cy) <= 3)
                    {
                        if (blockedCells != null && blockedCells.Contains(PackCell(x, y))) return false;
                        var t = layerTerrain[x, y];
                        if (t != ZXMapLayerTerrainType.Earth && t != ZXMapLayerTerrainType.Grass) return false;
                        if (o == ZXMapLayerObjectType.None) continue;
                        if (allowTrees && o == ZXMapLayerObjectType.Tree) continue;
                        return false;
                    }
                }
            }
            return true;
        }

        private static bool IsCellWalkable(
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            int gN,
            int x,
            int y)
        {
            if (x < 2 || y < 2 || x >= gN - 2 || y >= gN - 2) return false;
            var t = layerTerrain[x, y];
            if (t != ZXMapLayerTerrainType.Earth && t != ZXMapLayerTerrainType.Grass) return false;
            return layerObjects[x, y] == ZXMapLayerObjectType.None;
        }

        private static bool IsCellInPlayableArea(int x, int y, RectangleF playable, int gN)
        {
            if (x < 4 || y < 4 || x >= gN - 4 || y >= gN - 4) return false;
            if (playable.IsEmpty) return true;
            return playable.Contains(DXWorldGrid.ScenePointFromWorldCell(x, y, gN));
        }

        internal static bool IsWithinSafePlayable(int x, int y, RectangleF playable, int gN, float sceneMargin)
        {
            if (x < 16 || y < 16 || x >= gN - 16 || y >= gN - 16) return false;
            if (playable.IsEmpty) return true;
            PointF scenePt = DXWorldGrid.ScenePointFromWorldCell(x, y, gN);
            RectangleF safe = playable;
            safe.Inflate(-sceneMargin, -sceneMargin);
            return safe.Contains(scenePt);
        }

        private static double MinDistanceToBases(int x, int y, List<Point> bases)
        {
            long bestSq = long.MaxValue;
            for (int i = 0; i < bases.Count; i++)
            {
                long d2 = DistSq(x, y, bases[i].X, bases[i].Y);
                if (d2 < bestSq) bestSq = d2;
            }
            return bestSq == long.MaxValue ? 999.0 : Math.Sqrt(bestSq);
        }

        private static double MinDistanceToEntities(int x, int y, List<DXEntity> entities)
        {
            if (entities == null || entities.Count == 0) return 999.0;
            long bestSq = long.MaxValue;
            for (int i = 0; i < entities.Count; i++)
            {
                var e = entities[i];
                if (e == null) continue;
                long d2 = DistSq(x, y, e.CellX, e.CellY);
                if (d2 < bestSq) bestSq = d2;
            }
            return bestSq == long.MaxValue ? 999.0 : Math.Sqrt(bestSq);
        }

        private static double MinEntityDistanceToBases(List<DXEntity> entities, List<Point> bases)
        {
            if (entities == null || entities.Count == 0 || bases == null || bases.Count == 0) return 999.0;
            long bestSq = long.MaxValue;
            for (int i = 0; i < entities.Count; i++)
            {
                var e = entities[i];
                if (e == null) continue;
                int ex = e.CellX, ey = e.CellY;
                for (int b = 0; b < bases.Count; b++)
                {
                    long d2 = DistSq(ex, ey, bases[b].X, bases[b].Y);
                    if (d2 < bestSq) bestSq = d2;
                }
            }
            return bestSq == long.MaxValue ? 999.0 : Math.Sqrt(bestSq);
        }

        private static bool TooCloseToAny(int x, int y, List<Point> points, int minDist)
        {
            long minSq = (long)minDist * minDist;
            for (int i = 0; i < points.Count; i++)
            {
                if (DistSq(x, y, points[i].X, points[i].Y) < minSq) return true;
            }
            return false;
        }

        private static Point? FindFreeWalkableCellNear(
            int targetX,
            int targetY,
            DXGridLayerEnum<ZXMapLayerTerrainType> layerTerrain,
            DXGridLayerEnum<ZXMapLayerObjectType> layerObjects,
            int gN,
            HashSet<long> occupiedCells)
        {
            int maxCoord = gN - 2;
            for (int radius = 0; radius <= 12; radius++)
            {
                for (int dx = -radius; dx <= radius; dx++)
                {
                    for (int dy = -radius; dy <= radius; dy++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != radius) continue;
                        int cx = targetX + dx;
                        int cy = targetY + dy;
                        if (cx < 2 || cy < 2 || cx > maxCoord || cy > maxCoord) continue;
                        if (occupiedCells != null && occupiedCells.Contains(PackCell(cx, cy))) continue;
                        if (!IsCellWalkable(layerTerrain, layerObjects, gN, cx, cy)) continue;
                        return new Point(cx, cy);
                    }
                }
            }
            return null;
        }

        private static void MarkAreaOccupied(Rectangle area, HashSet<long> occupied)
        {
            for (int x = area.Left - 1; x <= area.Right; x++)
                for (int y = area.Top - 1; y <= area.Bottom; y++)
                    occupied.Add(PackCell(x, y));
        }

        private static bool IsAreaFree(int left, int top, int w, int h, HashSet<long> occupied, int gN)
        {
            if (left < 6 || top < 6 || left + w >= gN - 6 || top + h >= gN - 6) return false;
            for (int x = left; x < left + w; x++)
                for (int y = top; y < top + h; y++)
                    if (occupied.Contains(PackCell(x, y))) return false;
            return true;
        }

        private static int GetSeedFromParams(object randomParams)
        {
            try
            {
                var p = randomParams?.GetType().GetProperty("Seed");
                if (p != null) return (int)p.GetValue(randomParams);
            }
            catch { }
            return 20261109;
        }

        private static float GetPopFromParams(object randomParams)
        {
            try
            {
                var p = randomParams?.GetType().GetProperty("FactorZombiePopulation");
                if (p != null) return (float)p.GetValue(randomParams);
            }
            catch { }
            return 1.0f;
        }

        private static long DistSq(int x1, int y1, int x2, int y2)
        {
            long dx = x1 - x2;
            long dy = y1 - y2;
            return dx * dx + dy * dy;
        }

        private static long PackCell(int x, int y) => ((long)x << 32) | (uint)y;

        internal static ulong Mix64(ulong x)
        {
            x += 0x9E3779B97F4A7C15UL;
            x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
            x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
            return x ^ (x >> 31);
        }

        private static int NextInt(ref ulong state, int maxExclusive)
        {
            state = Mix64(state);
            return maxExclusive <= 1 ? 0 : (int)(state % (uint)maxExclusive);
        }

        private static double NextDouble(ref ulong state)
        {
            state = Mix64(state);
            return (state >> 11) * (1.0 / (1UL << 53));
        }
    }
}
