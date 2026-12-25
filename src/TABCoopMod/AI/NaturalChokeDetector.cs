using System;
using System.Collections.Generic;
using System.Drawing;

namespace TABCoopMod.AI
{
    public readonly struct NaturalChokePoint
    {
        public readonly float X;
        public readonly float Y;
        public readonly float Width;
        public readonly float DistFromOrigin;
        public readonly float Angle;

        public NaturalChokePoint(float x, float y, float width, float distFromOrigin, float angle)
        {
            X = x;
            Y = y;
            Width = width;
            DistFromOrigin = distFromOrigin;
            Angle = angle;
        }
    }

    /// <summary>
    /// 1:1 C# counterpart of ai_trainer/tab_ai_prep/natural_chokes.py:
    /// Fog-honest radial transverse-pinch natural chokepoint detector and sector/circle anchor snapper.
    ///
    /// Strict Fog-of-War Honesty:
    /// - Obstacles in unexplored black fog are NEVER treated as known blockers, so narrow passes
    ///   cannot be detected until both flanking obstacles and the pass mouth are actually explored.
    /// </summary>
    public static class NaturalChokeDetector
    {
        private struct RawChokeCandidate
        {
            public float Width;
            public float Radius;
            public float MidX;
            public float MidY;
            public float Angle;
        }

        public static List<NaturalChokePoint> ExtractFogHonestNaturalChokes(
            int gridSize,
            PointF origin,
            Func<int, int, bool> isExploredCell,
            Func<int, int, bool> isBlockedCell,
            float minRadius = 7.5f,
            float maxRadius = 46.0f,
            float maxChokeWidth = 12.0f,
            int numRays = 72)
        {
            var result = new List<NaturalChokePoint>();
            if (gridSize < 16 || isExploredCell == null || isBlockedCell == null || maxRadius <= minRadius)
                return result;

            float cx = origin.X;
            float cy = origin.Y;
            int radI = (int)Math.Ceiling(maxRadius) + 10;
            int x0 = Math.Max(0, (int)Math.Floor(cx) - radI);
            int x1 = Math.Min(gridSize, (int)Math.Ceiling(cx) + radI + 1);
            int y0 = Math.Max(0, (int)Math.Floor(cy) - radI);
            int y1 = Math.Min(gridSize, (int)Math.Ceiling(cy) + radI + 1);
            int cw = x1 - x0;
            int ch = y1 - y0;
            if (cw < 8 || ch < 8)
                return result;

            int total = cw * ch;
            bool[] expCrop = new bool[total];
            bool[] knownObs = new bool[total];
            bool[] walkExp = new bool[total];

            for (int ly = 0; ly < ch; ly++)
            {
                int wy = y0 + ly;
                int rowOff = ly * cw;
                for (int lx = 0; lx < cw; lx++)
                {
                    int wx = x0 + lx;
                    bool exp = isExploredCell(wx, wy);
                    if (!exp) continue;
                    expCrop[rowOff + lx] = true;
                    // Fog-honest: ONLY cells that are BOTH explored AND blocked count as known obstacles!
                    if (isBlockedCell(wx, wy))
                        knownObs[rowOff + lx] = true;
                    else
                        walkExp[rowOff + lx] = true;
                }
            }

            // BFS reachability from origin strictly through explored walkable terrain
            int lcx = Math.Max(0, Math.Min(cw - 1, (int)Math.Round(cx) - x0));
            int lcy = Math.Max(0, Math.Min(ch - 1, (int)Math.Round(cy) - y0));
            bool[] reach = new bool[total];
            int[] queue = new int[total];
            int qHead = 0, qTail = 0;

            for (int dy = -3; dy <= 3; dy++)
            {
                int sy = lcy + dy;
                if (sy < 0 || sy >= ch) continue;
                for (int dx = -3; dx <= 3; dx++)
                {
                    int sx = lcx + dx;
                    if (sx < 0 || sx >= cw) continue;
                    int idx = sy * cw + sx;
                    if (walkExp[idx] && !reach[idx])
                    {
                        reach[idx] = true;
                        queue[qTail++] = idx;
                    }
                }
            }

            if (qTail == 0)
                return result;

            float rLimSq = (maxRadius + 6.0f) * (maxRadius + 6.0f);
            while (qHead < qTail)
            {
                int cur = queue[qHead++];
                int qy = cur / cw;
                int qx = cur - qy * cw;

                TryEnqueue(qx + 1, qy);
                TryEnqueue(qx - 1, qy);
                TryEnqueue(qx, qy + 1);
                TryEnqueue(qx, qy - 1);
            }

            void TryEnqueue(int nx, int ny)
            {
                if (nx < 0 || nx >= cw || ny < 0 || ny >= ch) return;
                int nIdx = ny * cw + nx;
                if (reach[nIdx] || !walkExp[nIdx]) return;
                float dx = nx - lcx;
                float dy = ny - lcy;
                if (dx * dx + dy * dy <= rLimSq)
                {
                    reach[nIdx] = true;
                    queue[qTail++] = nIdx;
                }
            }

            var rawCands = new List<RawChokeCandidate>(32);
            float halfScan = maxChokeWidth * 0.72f + 1.5f;

            for (int ri = 0; ri < numRays; ri++)
            {
                double ang = -Math.PI + (2.0 * Math.PI * ri) / numRays;
                float ux = (float)Math.Cos(ang);
                float uy = (float)Math.Sin(ang);
                float tx = -uy;
                float ty = ux;

                float bestWidth = 999f;
                bool hasBest = false;
                float bestR = 0f, bestMx = 0f, bestMy = 0f;

                for (float r = minRadius; r <= maxRadius; r += 1.5f)
                {
                    float px = cx + ux * r;
                    float py = cy + uy * r;
                    int lx = (int)Math.Round(px) - x0;
                    int ly = (int)Math.Round(py) - y0;
                    if (lx < 1 || lx >= cw - 1 || ly < 1 || ly >= ch - 1)
                        break;
                    int cIdx = ly * cw + lx;
                    if (!expCrop[cIdx])
                        break; // Reached black-fog frontier along this ray
                    if (!reach[cIdx])
                        continue;

                    float wl = ProbeObstacle(px, py, tx, ty, halfScan, x0, y0, cw, ch, expCrop, knownObs);
                    if (wl <= 0f) continue;
                    float wr = ProbeObstacle(px, py, -tx, -ty, halfScan, x0, y0, cw, ch, expCrop, knownObs);
                    if (wr <= 0f) continue;

                    float totW = wl + wr;
                    if (totW >= 1.5f && totW <= maxChokeWidth)
                    {
                        float shift = 0.5f * (wl - wr);
                        float mx = px + tx * shift;
                        float my = py + ty * shift;
                        int mlx = Math.Max(0, Math.Min(cw - 1, (int)Math.Round(mx) - x0));
                        int mly = Math.Max(0, Math.Min(ch - 1, (int)Math.Round(my) - y0));
                        if (reach[mly * cw + mlx] && totW < bestWidth - 0.35f)
                        {
                            bestWidth = totW;
                            bestR = r;
                            bestMx = mx;
                            bestMy = my;
                            hasBest = true;
                        }
                    }
                }

                if (hasBest)
                {
                    rawCands.Add(new RawChokeCandidate
                    {
                        Width = bestWidth,
                        Radius = bestR,
                        MidX = bestMx,
                        MidY = bestMy,
                        Angle = (float)Math.Atan2(bestMy - cy, bestMx - cx)
                    });
                }
            }

            if (rawCands.Count == 0)
                return result;

            rawCands.Sort((a, b) => (a.Width + 0.08f * a.Radius).CompareTo(b.Width + 0.08f * b.Radius));
            for (int i = 0; i < rawCands.Count && result.Count < 12; i++)
            {
                RawChokeCandidate c = rawCands[i];
                bool suppressed = false;
                for (int j = 0; j < result.Count; j++)
                {
                    float dx = c.MidX - result[j].X;
                    float dy = c.MidY - result[j].Y;
                    if (dx * dx + dy * dy <= 42.25f)
                    {
                        suppressed = true;
                        break;
                    }
                }
                if (suppressed) continue;

                float dist = (float)Math.Sqrt((c.MidX - cx) * (c.MidX - cx) + (c.MidY - cy) * (c.MidY - cy));
                result.Add(new NaturalChokePoint(c.MidX, c.MidY, c.Width, dist, c.Angle));
            }

            return result;
        }

        private static float ProbeObstacle(
            float px, float py,
            float dirX, float dirY,
            float halfScan,
            int x0, int y0, int cw, int ch,
            bool[] expCrop,
            bool[] knownObs)
        {
            for (float s = 0.5f; s <= halfScan; s += 0.75f)
            {
                int sx = (int)Math.Round(px + dirX * s) - x0;
                int sy = (int)Math.Round(py + dirY * s) - y0;
                if (sx < 0 || sx >= cw || sy < 0 || sy >= ch)
                    return -1f;
                int idx = sy * cw + sx;
                if (!expCrop[idx])
                    return -1f; // Hit unexplored fog before obstacle -> not a confirmed explored choke!
                if (knownObs[idx])
                    return s;
            }
            return -1f;
        }

        public static NaturalChokePoint?[] SnapSectorAnchorsToNaturalChokes(
            IReadOnlyList<NaturalChokePoint> chokes,
            float[] sectorOuterRadius,
            int numSectors,
            float maxAnchorRadius,
            float maxAllowedWidth = 11.5f,
            float minAllowedDist = 7.5f)
        {
            var snapped = new NaturalChokePoint?[Math.Max(0, numSectors)];
            if (chokes == null || chokes.Count == 0 || numSectors <= 0)
                return snapped;

            var bestScore = new float[numSectors];
            for (int s = 0; s < numSectors; s++) bestScore[s] = float.MaxValue;

            for (int i = 0; i < chokes.Count; i++)
            {
                NaturalChokePoint ch = chokes[i];
                if (ch.Width > maxAllowedWidth)
                    continue;

                int sIdx = (int)Math.Floor(((ch.Angle + Math.PI) / (2.0 * Math.PI)) * numSectors) % numSectors;
                if (sIdx < 0) sIdx += numSectors;

                float outerR = (sectorOuterRadius != null && sIdx < sectorOuterRadius.Length) ? sectorOuterRadius[sIdx] : 6.0f;
                float loR = Math.Max(minAllowedDist, outerR - 2.5f);
                float hiR = Math.Min(maxAnchorRadius, Math.Max(18.0f, outerR + 9.5f));
                if (ch.DistFromOrigin < loR || ch.DistFromOrigin > hiR)
                    continue;

                float score = ch.Width + ch.DistFromOrigin * 0.15f;
                if (score < bestScore[sIdx])
                {
                    bestScore[sIdx] = score;
                    snapped[sIdx] = ch;
                }
            }

            return snapped;
        }
    }
}
