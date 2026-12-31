using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;

namespace TABCoopMod.Determinism
{
    /// <summary>
    /// Replaces background-thread pathfinding (DXWorldGrid.FindPathConcurrent / HighPriority) with
    /// deterministic synchronous execution on the active logic thread when deterministic mode is active.
    /// This eliminates background worker scheduling races and avoids vanilla's buggy IsMultiplayer branch
    /// in CMovable (which hardcodes cellSize=1 and recurses infinitely on null paths).
    /// </summary>
    [HarmonyPatch(typeof(DXWorldGrid))]
    public static class DeterministicPathfindingPatch
    {
        private struct PathCacheKey : IEquatable<PathCacheKey>
        {
            public int CellSize;
            public int X1, Y1, X2, Y2;
            public uint Mask;
            public bool NearPath;
            public int MaxNodes;
            public byte SolverMode;

            public bool Equals(PathCacheKey o) =>
                CellSize == o.CellSize && X1 == o.X1 && Y1 == o.Y1 && X2 == o.X2 && Y2 == o.Y2
                && Mask == o.Mask && NearPath == o.NearPath && MaxNodes == o.MaxNodes
                && SolverMode == o.SolverMode;

            public override bool Equals(object obj) => obj is PathCacheKey o && Equals(o);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = CellSize;
                    h = (h * 397) ^ X1;
                    h = (h * 397) ^ Y1;
                    h = (h * 397) ^ X2;
                    h = (h * 397) ^ Y2;
                    h = (h * 397) ^ (int)Mask;
                    h = (h * 397) ^ (NearPath ? 1 : 0);
                    h = (h * 397) ^ MaxNodes;
                    h = (h * 397) ^ SolverMode;
                    return h;
                }
            }
        }

        public struct PathPrewarmItem
        {
            public int CellSize;
            public Point Start;
            public Point End;
            public uint Mask;
            public int? MaxNodes;
        }

        /// <summary>
        /// History-independent octile A* solver matching DXVision PathFinderFast geometry, costs
        /// (100 cardinal / 141 diagonal, HeuristicFormula.Fast, non-corner-cutting), SearchLimit,
        /// and nearPath fallback, but using a 32-bit monotonic generation counter (uint, +2 per pass)
        /// and an immutable heap key ((F &lt;&lt; 24) | idx) so prior query count/order/residual grid
        /// state can never wrap or affect any subsequent query.
        /// </summary>
        private sealed class DeterministicAStarSolver
        {
            private struct NodeState
            {
                public int F;
                public int G;
                public ushort PX;
                public ushort PY;
                public uint Gen;
            }

            private uint[,] _boundGrid;
            private NodeState[] _nodes;
            private ulong[] _heap;
            private int _heapCount;
            private uint _genCounter;
            private readonly List<Point> _traceScratch = new List<Point>(128);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void PushHeap(ulong val)
            {
                if (_heapCount == _heap.Length)
                    Array.Resize(ref _heap, _heap.Length * 2);
                int i = _heapCount++;
                while (i > 0)
                {
                    int p = (i - 1) >> 1;
                    if (_heap[p] <= val) break;
                    _heap[i] = _heap[p];
                    i = p;
                }
                _heap[i] = val;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private ulong PopHeap()
            {
                ulong top = _heap[0];
                int n = --_heapCount;
                if (n > 0)
                {
                    ulong last = _heap[n];
                    int i = 0;
                    int half = n >> 1;
                    while (i < half)
                    {
                        int child = (i << 1) + 1;
                        int right = child + 1;
                        if (right < n && _heap[right] < _heap[child])
                            child = right;
                        if (last <= _heap[child]) break;
                        _heap[i] = _heap[child];
                        i = child;
                    }
                    _heap[i] = last;
                }
                return top;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void EnsureBuffers(uint[,] grid, int gw, int total)
            {
                if (_nodes == null || _nodes.Length < total)
                {
                    _nodes = new NodeState[total];
                    _boundGrid = grid;
                    _genCounter = 0u;
                }
                else if (!ReferenceEquals(_boundGrid, grid))
                {
                    Array.Clear(_nodes, 0, total);
                    _boundGrid = grid;
                    _genCounter = 0u;
                }
                else if (_genCounter >= 0xFFFFFFFCu)
                {
                    Array.Clear(_nodes, 0, total);
                    _genCounter = 0u;
                }

                if (_heap == null)
                    _heap = new ulong[Math.Max(1024, gw * 4)];
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void RelaxNeighbor(
                int nx, int ny, int nIdx,
                int lx, int ly,
                int newG, int endX, int endY,
                uint openGen, uint closeGen,
                ref int hBestDestiny, ref Point bestDestiny, ref bool bestUpdated)
            {
                NodeState st = _nodes[nIdx];
                if ((st.Gen == openGen || st.Gen == closeGen) && st.G <= newG)
                    return;

                int dx = nx >= endX ? (nx - endX) : (endX - nx);
                int dy = ny >= endY ? (ny - endY) : (endY - ny);
                int h = dx > dy ? (dx * 100 + dy * 41) : (dy * 100 + dx * 41);
                int f = newG + h;

                _nodes[nIdx].PX = (ushort)lx;
                _nodes[nIdx].PY = (ushort)ly;
                _nodes[nIdx].G = newG;
                _nodes[nIdx].F = f;
                _nodes[nIdx].Gen = openGen;

                if (h < hBestDestiny)
                {
                    hBestDestiny = h;
                    bestDestiny = new Point(nx, ny);
                    bestUpdated = true;
                }
                else if (!bestUpdated)
                {
                    bestUpdated = true;
                }

                PushHeap(((ulong)(uint)f << 24) | (uint)nIdx);
            }

            private bool RunSinglePass(
                uint[,] grid,
                int gw,
                int gh,
                int total,
                Point start,
                Point end,
                uint mask,
                int searchLimit,
                out Point bestDestiny,
                out bool bestUpdated)
            {
                if (_genCounter >= 0xFFFFFFFCu)
                {
                    Array.Clear(_nodes, 0, total);
                    _genCounter = 0u;
                }
                _genCounter += 2u;
                uint openGen = _genCounter - 1u;
                uint closeGen = _genCounter;

                int dx0 = start.X >= end.X ? (start.X - end.X) : (end.X - start.X);
                int dy0 = start.Y >= end.Y ? (start.Y - end.Y) : (end.Y - start.Y);
                bestDestiny = start;
                int hBestDestiny = dx0 > dy0 ? (dx0 * 100 + dy0 * 41) : (dy0 * 100 + dx0 * 41);
                bestUpdated = false;

                int startIdx = start.Y * gw + start.X;
                int endIdx = end.Y * gw + end.X;
                _nodes[startIdx] = new NodeState
                {
                    F = 0,
                    G = 0,
                    PX = (ushort)start.X,
                    PY = (ushort)start.Y,
                    Gen = openGen
                };
                _heapCount = 0;
                PushHeap((uint)startIdx);

                int closedCount = 0;
                int endX = end.X;
                int endY = end.Y;

                while (_heapCount > 0)
                {
                    ulong top = PopHeap();
                    int loc = (int)(top & 0xFFFFFFUL);
                    if (_nodes[loc].Gen == closeGen)
                        continue;

                    if (loc == endIdx)
                    {
                        _nodes[loc].Gen = closeGen;
                        return true;
                    }

                    if (closedCount > searchLimit)
                        return false;

                    int ly = loc / gw;
                    int lx = loc - ly * gw;
                    int curG = _nodes[loc].G;
                    int orthoG = curG + 100;
                    int diagG = curG + 141;

                    bool openNegY = ly > 0 && (grid[lx, ly - 1] & mask) == 0u;
                    bool openPosX = lx + 1 < gw && (grid[lx + 1, ly] & mask) == 0u;
                    bool openPosY = ly + 1 < gh && (grid[lx, ly + 1] & mask) == 0u;
                    bool openNegX = lx > 0 && (grid[lx - 1, ly] & mask) == 0u;

                    if (openNegY)
                        RelaxNeighbor(lx, ly - 1, loc - gw, lx, ly, orthoG, endX, endY, openGen, closeGen, ref hBestDestiny, ref bestDestiny, ref bestUpdated);
                    if (openPosX)
                        RelaxNeighbor(lx + 1, ly, loc + 1, lx, ly, orthoG, endX, endY, openGen, closeGen, ref hBestDestiny, ref bestDestiny, ref bestUpdated);
                    if (openPosY)
                        RelaxNeighbor(lx, ly + 1, loc + gw, lx, ly, orthoG, endX, endY, openGen, closeGen, ref hBestDestiny, ref bestDestiny, ref bestUpdated);
                    if (openNegX)
                        RelaxNeighbor(lx - 1, ly, loc - 1, lx, ly, orthoG, endX, endY, openGen, closeGen, ref hBestDestiny, ref bestDestiny, ref bestUpdated);

                    if (openPosX && openNegY && (grid[lx + 1, ly - 1] & mask) == 0u)
                        RelaxNeighbor(lx + 1, ly - 1, loc - gw + 1, lx, ly, diagG, endX, endY, openGen, closeGen, ref hBestDestiny, ref bestDestiny, ref bestUpdated);
                    if (openPosX && openPosY && (grid[lx + 1, ly + 1] & mask) == 0u)
                        RelaxNeighbor(lx + 1, ly + 1, loc + gw + 1, lx, ly, diagG, endX, endY, openGen, closeGen, ref hBestDestiny, ref bestDestiny, ref bestUpdated);
                    if (openNegX && openPosY && (grid[lx - 1, ly + 1] & mask) == 0u)
                        RelaxNeighbor(lx - 1, ly + 1, loc + gw - 1, lx, ly, diagG, endX, endY, openGen, closeGen, ref hBestDestiny, ref bestDestiny, ref bestUpdated);
                    if (openNegX && openNegY && (grid[lx - 1, ly - 1] & mask) == 0u)
                        RelaxNeighbor(lx - 1, ly - 1, loc - gw - 1, lx, ly, diagG, endX, endY, openGen, closeGen, ref hBestDestiny, ref bestDestiny, ref bestUpdated);

                    closedCount++;
                    _nodes[loc].Gen = closeGen;
                }

                return false;
            }

            public List<Point> SolveSimplified(
                uint[,] grid,
                Point start,
                Point end,
                uint mask,
                bool nearPath,
                int? maxNodes)
            {
                if (grid == null) return null;
                int gw = grid.GetLength(0);
                int gh = grid.GetLength(1);
                if (gw <= 0 || gh <= 0 || gw > 65535 || gh > 65535) return null;
                if ((uint)start.X >= (uint)gw || (uint)start.Y >= (uint)gh ||
                    (uint)end.X >= (uint)gw || (uint)end.Y >= (uint)gh)
                    return null;

                int total = gw * gh;
                if (total <= 0 || total > 0xFFFFFF) return null;

                if (start.X == end.X && start.Y == end.Y)
                    return new List<Point>(1) { end };

                if (!nearPath && (grid[end.X, end.Y] & mask) != 0u)
                    return null;

                EnsureBuffers(grid, gw, total);
                int searchLimit = maxNodes ?? DXWorldGrid.DefaultSearchLimit;

                Point resolvedEnd = end;
                bool found = RunSinglePass(grid, gw, gh, total, start, end, mask, searchLimit, out Point bestDestiny, out bool bestUpdated);
                if (!found)
                {
                    if (!nearPath || !bestUpdated)
                        return null;
                    resolvedEnd = bestDestiny;
                    if (start.X == resolvedEnd.X && start.Y == resolvedEnd.Y)
                        return new List<Point>(1) { resolvedEnd };
                    found = RunSinglePass(grid, gw, gh, total, start, resolvedEnd, mask, searchLimit, out _, out _);
                    if (!found)
                        return null;
                }

                _traceScratch.Clear();
                int cx = resolvedEnd.X;
                int cy = resolvedEnd.Y;
                int curIdx = cy * gw + cx;
                int guard = total + 1;
                while (guard-- > 0)
                {
                    NodeState st = _nodes[curIdx];
                    _traceScratch.Add(new Point(cx, cy));
                    if (cx == st.PX && cy == st.PY)
                        break;
                    cx = st.PX;
                    cy = st.PY;
                    curIdx = cy * gw + cx;
                }

                int count = _traceScratch.Count;
                if (count == 0)
                    return null;

                var path = new List<Point>(count);
                if (count == 1)
                {
                    path.Add(_traceScratch[0]);
                }
                else
                {
                    Point prev = _traceScratch[count - 1];
                    Point cur = _traceScratch[count - 2];
                    for (int i = count - 2; i >= 0; i--)
                    {
                        if (i == 0)
                        {
                            path.Add(_traceScratch[0]);
                            break;
                        }
                        Point next = cur;
                        cur = _traceScratch[i - 1];
                        if (cur.X - next.X != next.X - prev.X || cur.Y - next.Y != next.Y - prev.Y)
                            path.Add(_traceScratch[i]);
                        prev = next;
                    }
                }

                if (path.Count > 0 && path[path.Count - 1] != resolvedEnd)
                    path.Add(resolvedEnd);

                return path;
            }
        }

        private static FieldInfo _movableRequestField;
        private static Func<Dictionary<int, uint[,]>> _fastGetGrids;
        private static bool _gridsAccessorResolved;
        private static int _gridMutationVersion;
        private static int _cachedGridVersion = -1;
        private static readonly Dictionary<PathCacheKey, List<Point>> _exactPathCache =
            new Dictionary<PathCacheKey, List<Point>>(512);
        private const int MaxExactPathCacheEntries = 32768;

        private static int _cachedCosmeticGridVersion = -1;
        private static readonly Dictionary<PathCacheKey, List<Point>> _localCosmeticPathCache =
            new Dictionary<PathCacheKey, List<Point>>(128);
        private const int MaxLocalCosmeticCacheEntries = 2048;

        private static int _globalSolverEpoch;
        [ThreadStatic]
        private static DeterministicAStarSolver[] _tsSyncSolvers;
        [ThreadStatic]
        private static int _tsSyncSolverEpoch;
        [ThreadStatic]
        private static DeterministicAStarSolver _tsCosmeticSolver;
        [ThreadStatic]
        private static int _tsCosmeticSolverEpoch;

        private static readonly object _prewarmPfLock = new object();
        private static readonly Dictionary<int, uint[,]> _cachedGridRefs = new Dictionary<int, uint[,]>(4);
        private static readonly Dictionary<int, DeterministicAStarSolver[]> _parallelSolvers = new Dictionary<int, DeterministicAStarSolver[]>(4);

        private struct CompCacheKey : IEquatable<CompCacheKey>
        {
            public int CellSize;
            public uint Mask;
            public bool Equals(CompCacheKey o) => CellSize == o.CellSize && Mask == o.Mask;
            public override bool Equals(object obj) => obj is CompCacheKey o && Equals(o);
            public override int GetHashCode() => (CellSize * 397) ^ (int)Mask;
        }

        private sealed class CompMapEntry
        {
            public uint[,] GridRef;
            public int Width;
            public int Height;
            public int[] CompIds;
            public int[] CompSizes;
        }

        private static readonly object _compCacheLock = new object();
        private static int _cachedCompVersion = -1;
        private static readonly Dictionary<CompCacheKey, CompMapEntry> _compCache = new Dictionary<CompCacheKey, CompMapEntry>(8);
        private static int[] _compQueueScratch;
        private static int[] _compSizesScratch;

        private struct FlowKey : IEquatable<FlowKey>
        {
            public int CellSize;
            public int TargetX;
            public int TargetY;
            public uint Mask;
            public bool NearPath;

            public bool Equals(FlowKey o) =>
                CellSize == o.CellSize && TargetX == o.TargetX && TargetY == o.TargetY
                && Mask == o.Mask && NearPath == o.NearPath;

            public override bool Equals(object obj) => obj is FlowKey o && Equals(o);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = CellSize;
                    h = (h * 397) ^ TargetX;
                    h = (h * 397) ^ TargetY;
                    h = (h * 397) ^ (int)Mask;
                    h = (h * 397) ^ (NearPath ? 1 : 0);
                    return h;
                }
            }
        }

        private sealed class FlowFieldEntry
        {
            public uint[,] GridRef;
            public int Width;
            public int Height;
            public int[] NextIdx;
            public int[] Dist;
        }

        private static readonly object _flowCacheLock = new object();
        private static int _cachedFlowVersion = -1;
        private static readonly Dictionary<FlowKey, FlowFieldEntry> _flowCache = new Dictionary<FlowKey, FlowFieldEntry>(64);
        private static readonly Queue<FlowKey> _flowCacheOrder = new Queue<FlowKey>(260);
        private static readonly Dictionary<FlowKey, int> _targetQueryCounts = new Dictionary<FlowKey, int>(64);
        private const int MaxFlowCacheEntries = 256;

        private static void ClearFlowCacheAndQueriesLocked(int newVersion)
        {
            _flowCache.Clear();
            _flowCacheOrder.Clear();
            _targetQueryCounts.Clear();
            _cachedFlowVersion = newVersion;
        }

        private static void InsertFlowCacheLocked(FlowKey fk, FlowFieldEntry entry)
        {
            if (entry == null)
                return;
            if (_flowCache.ContainsKey(fk))
            {
                _flowCache[fk] = entry;
                return;
            }
            while (_flowCache.Count >= MaxFlowCacheEntries && _flowCacheOrder.Count > 0)
            {
                FlowKey oldest = _flowCacheOrder.Dequeue();
                _flowCache.Remove(oldest);
            }
            if (_flowCache.Count >= MaxFlowCacheEntries)
            {
                _flowCache.Clear();
                _flowCacheOrder.Clear();
            }
            _flowCache[fk] = entry;
            _flowCacheOrder.Enqueue(fk);
        }

        private static int CompareFlowKeys(FlowKey a, FlowKey b)
        {
            int c = a.CellSize.CompareTo(b.CellSize);
            if (c != 0) return c;
            c = a.TargetX.CompareTo(b.TargetX);
            if (c != 0) return c;
            c = a.TargetY.CompareTo(b.TargetY);
            if (c != 0) return c;
            c = a.Mask.CompareTo(b.Mask);
            if (c != 0) return c;
            return a.NearPath.CompareTo(b.NearPath);
        }

        private static void PushHeap(ref ulong[] heap, ref int count, ulong val)
        {
            if (count == heap.Length)
                Array.Resize(ref heap, heap.Length * 2);
            int i = count++;
            while (i > 0)
            {
                int p = (i - 1) >> 1;
                if (heap[p] <= val) break;
                heap[i] = heap[p];
                i = p;
            }
            heap[i] = val;
        }

        private static ulong PopHeap(ulong[] heap, ref int count)
        {
            ulong top = heap[0];
            int n = --count;
            if (n > 0)
            {
                ulong last = heap[n];
                int i = 0;
                int half = n >> 1;
                while (i < half)
                {
                    int child = (i << 1) + 1;
                    int right = child + 1;
                    if (right < n && heap[right] < heap[child])
                        child = right;
                    if (last <= heap[child]) break;
                    heap[i] = heap[child];
                    i = child;
                }
                heap[i] = last;
            }
            return top;
        }

        private static FlowFieldEntry BuildFlowFieldCore(uint[,] grid, uint mask, Point target, bool nearPath)
        {
            if (grid == null) return null;
            int gw = grid.GetLength(0);
            int gh = grid.GetLength(1);
            if ((uint)target.X >= (uint)gw || (uint)target.Y >= (uint)gh) return null;
            int total = gw * gh;
            if (total <= 0 || total >= (1 << 20)) return null;

            var dist = new int[total];
            var nextIdx = new int[total];
            for (int i = 0; i < total; i++)
            {
                dist[i] = int.MaxValue;
                nextIdx[i] = -1;
            }

            var heap = new ulong[Math.Min(Math.Max(1024, gw * 8), total)];
            int heapCount = 0;

            bool targetOpen = (grid[target.X, target.Y] & mask) == 0u;
            if (targetOpen)
            {
                int rootIdx = target.Y * gw + target.X;
                dist[rootIdx] = 0;
                nextIdx[rootIdx] = rootIdx;
                PushHeap(ref heap, ref heapCount, ((ulong)0 << 20) | (uint)rootIdx);
            }
            else if (!nearPath)
            {
                return new FlowFieldEntry { GridRef = grid, Width = gw, Height = gh, NextIdx = nextIdx, Dist = dist };
            }
            else
            {
                // Seed all walkable cells directly abutting the contiguous blocked footprint of target (7x7 max radius).
                var bQueue = new int[49];
                var bVisited = new bool[49];
                int bHead = 0, bTail = 0;
                bVisited[3 * 7 + 3] = true;
                bQueue[bTail++] = (target.Y << 16) | (target.X & 0xFFFF);

                while (bHead < bTail)
                {
                    int packed = bQueue[bHead++];
                    int bx = (short)(packed & 0xFFFF);
                    int by = packed >> 16;

                    for (int dir = 0; dir < 4; dir++)
                    {
                        int nx = bx + (dir == 0 ? 1 : dir == 1 ? -1 : 0);
                        int ny = by + (dir == 2 ? 1 : dir == 3 ? -1 : 0);
                        if ((uint)nx >= (uint)gw || (uint)ny >= (uint)gh) continue;

                        if ((grid[nx, ny] & mask) == 0u)
                        {
                            SeedBlockedPerimeterCell(target, nx, ny, gw, dist, nextIdx, ref heap, ref heapCount);
                        }
                        else
                        {
                            int lx = nx - target.X + 3;
                            int ly = ny - target.Y + 3;
                            if ((uint)lx < 7u && (uint)ly < 7u)
                            {
                                int vi = ly * 7 + lx;
                                if (!bVisited[vi])
                                {
                                    bVisited[vi] = true;
                                    bQueue[bTail++] = (ny << 16) | (nx & 0xFFFF);
                                }
                            }
                        }
                    }
                }

                if (heapCount == 0)
                {
                    for (int r = 1; r <= 6 && heapCount == 0; r++)
                    {
                        int minY = Math.Max(0, target.Y - r);
                        int maxY = Math.Min(gh - 1, target.Y + r);
                        int minX = Math.Max(0, target.X - r);
                        int maxX = Math.Min(gw - 1, target.X + r);
                        for (int ty = minY; ty <= maxY; ty++)
                        {
                            for (int tx = minX; tx <= maxX; tx++)
                            {
                                if ((grid[tx, ty] & mask) != 0u) continue;
                                SeedBlockedPerimeterCell(target, tx, ty, gw, dist, nextIdx, ref heap, ref heapCount);
                            }
                        }
                    }
                }

                if (heapCount == 0)
                    return null;
            }

            // Reverse Dijkstra with exact PathFinderFast octile costs (100 cardinal, 141 diagonal)
            // and symmetric non-corner-cutting diagonal walkability checks.
            while (heapCount > 0)
            {
                ulong top = PopHeap(heap, ref heapCount);
                int dCur = (int)(top >> 20);
                int cur = (int)(top & 0xFFFFFUL);
                if (dCur != dist[cur]) continue;

                int cy = cur / gw;
                int cx = cur - cy * gw;

                bool openPosX = cx + 1 < gw && (grid[cx + 1, cy] & mask) == 0u;
                bool openNegX = cx > 0 && (grid[cx - 1, cy] & mask) == 0u;
                bool openPosY = cy + 1 < gh && (grid[cx, cy + 1] & mask) == 0u;
                bool openNegY = cy > 0 && (grid[cx, cy - 1] & mask) == 0u;

                int orthoDist = dCur + 100;
                if (openPosX)
                {
                    int ni = cur + 1;
                    if (orthoDist < dist[ni]) { dist[ni] = orthoDist; nextIdx[ni] = cur; PushHeap(ref heap, ref heapCount, ((ulong)(uint)orthoDist << 20) | (uint)ni); }
                }
                if (openNegX)
                {
                    int ni = cur - 1;
                    if (orthoDist < dist[ni]) { dist[ni] = orthoDist; nextIdx[ni] = cur; PushHeap(ref heap, ref heapCount, ((ulong)(uint)orthoDist << 20) | (uint)ni); }
                }
                if (openPosY)
                {
                    int ni = cur + gw;
                    if (orthoDist < dist[ni]) { dist[ni] = orthoDist; nextIdx[ni] = cur; PushHeap(ref heap, ref heapCount, ((ulong)(uint)orthoDist << 20) | (uint)ni); }
                }
                if (openNegY)
                {
                    int ni = cur - gw;
                    if (orthoDist < dist[ni]) { dist[ni] = orthoDist; nextIdx[ni] = cur; PushHeap(ref heap, ref heapCount, ((ulong)(uint)orthoDist << 20) | (uint)ni); }
                }

                int diagDist = dCur + 141;
                if (openPosX && openPosY && (grid[cx + 1, cy + 1] & mask) == 0u)
                {
                    int ni = cur + gw + 1;
                    if (diagDist < dist[ni]) { dist[ni] = diagDist; nextIdx[ni] = cur; PushHeap(ref heap, ref heapCount, ((ulong)(uint)diagDist << 20) | (uint)ni); }
                }
                if (openPosX && openNegY && (grid[cx + 1, cy - 1] & mask) == 0u)
                {
                    int ni = cur - gw + 1;
                    if (diagDist < dist[ni]) { dist[ni] = diagDist; nextIdx[ni] = cur; PushHeap(ref heap, ref heapCount, ((ulong)(uint)diagDist << 20) | (uint)ni); }
                }
                if (openNegX && openPosY && (grid[cx - 1, cy + 1] & mask) == 0u)
                {
                    int ni = cur + gw - 1;
                    if (diagDist < dist[ni]) { dist[ni] = diagDist; nextIdx[ni] = cur; PushHeap(ref heap, ref heapCount, ((ulong)(uint)diagDist << 20) | (uint)ni); }
                }
                if (openNegX && openNegY && (grid[cx - 1, cy - 1] & mask) == 0u)
                {
                    int ni = cur - gw - 1;
                    if (diagDist < dist[ni]) { dist[ni] = diagDist; nextIdx[ni] = cur; PushHeap(ref heap, ref heapCount, ((ulong)(uint)diagDist << 20) | (uint)ni); }
                }
            }

            return new FlowFieldEntry
            {
                GridRef = grid,
                Width = gw,
                Height = gh,
                NextIdx = nextIdx,
                Dist = dist
            };
        }

        // Dominates movement step cost (100/tile) so reverse Dijkstra chains outer perimeter cells
        // around obstacle corners toward closer open perimeter cells instead of self-locking by triangle inequality.
        private const int BlockedPerimeterSeedWeight = 2000;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SeedBlockedPerimeterCell(
            Point target, int x, int y, int gw,
            int[] dist, int[] nextIdx, ref ulong[] heap, ref int heapCount)
        {
            int sIdx = y * gw + x;
            if (nextIdx[sIdx] == sIdx) return;

            int dx = x - target.X;
            int dy = y - target.Y;
            int seedDist = (int)Math.Round(Math.Sqrt(dx * dx + dy * dy) * 100.0) * BlockedPerimeterSeedWeight;
            dist[sIdx] = seedDist;
            nextIdx[sIdx] = sIdx;
            PushHeap(ref heap, ref heapCount, ((ulong)(uint)seedDist << 20) | (uint)sIdx);
        }

        private static FlowFieldEntry GetOrBuildFlowField(int cellSize, uint mask, Point target, bool nearPath, uint[,] grid, int gridVersion)
        {
            if (grid == null) return null;
            var fk = new FlowKey { CellSize = cellSize, TargetX = target.X, TargetY = target.Y, Mask = mask, NearPath = nearPath };
            lock (_flowCacheLock)
            {
                if (_cachedFlowVersion != gridVersion)
                    ClearFlowCacheAndQueriesLocked(gridVersion);
                if (_flowCache.TryGetValue(fk, out var existing) && existing != null && ReferenceEquals(existing.GridRef, grid))
                    return existing;
            }

            var built = BuildFlowFieldCore(grid, mask, target, nearPath);
            if (built == null) return null;

            lock (_flowCacheLock)
            {
                if (_cachedFlowVersion != gridVersion)
                    ClearFlowCacheAndQueriesLocked(gridVersion);
                if (_flowCache.TryGetValue(fk, out var race) && race != null && ReferenceEquals(race.GridRef, grid))
                    return race;
                InsertFlowCacheLocked(fk, built);
                return built;
            }
        }

        private static bool TryExtractFlowPath(
            FlowFieldEntry flow, uint[,] grid, uint mask,
            Point p1, Point p2, bool nearPath,
            out List<Point> path)
        {
            path = null;
            if (flow == null || grid == null || !ReferenceEquals(flow.GridRef, grid))
                return false;

            int gw = flow.Width, gh = flow.Height;
            if ((uint)p1.X >= (uint)gw || (uint)p1.Y >= (uint)gh)
                return false;

            if (p1 == p2)
            {
                path = new List<Point>(1) { p2 };
                return true;
            }

            int startIdx = p1.Y * gw + p1.X;
            int stepIdx = flow.NextIdx[startIdx];

            if (stepIdx < 0 && (grid[p1.X, p1.Y] & mask) != 0u)
            {
                int bestNb = -1;
                int bestDist = int.MaxValue;
                for (int dir = 0; dir < 4; dir++)
                {
                    int nx = p1.X + (dir == 0 ? 1 : dir == 1 ? -1 : 0);
                    int ny = p1.Y + (dir == 2 ? 1 : dir == 3 ? -1 : 0);
                    if ((uint)nx >= (uint)gw || (uint)ny >= (uint)gh) continue;
                    int ni = ny * gw + nx;
                    if (flow.NextIdx[ni] >= 0 && flow.Dist[ni] < bestDist)
                    {
                        bestDist = flow.Dist[ni];
                        bestNb = ni;
                    }
                }
                stepIdx = bestNb;
            }

            if (stepIdx < 0)
            {
                if (!nearPath)
                {
                    path = null;
                    return true;
                }
                return false;
            }

            if (stepIdx == startIdx)
            {
                path = new List<Point>(1) { p1 };
                return true;
            }

            var pts = new List<Point>(48);
            int prevX = p1.X, prevY = p1.Y;
            int curIdx = stepIdx;
            int cy = curIdx / gw;
            int cx = curIdx - cy * gw;
            int guard = gw * gh;

            while (guard-- > 0)
            {
                int nxtIdx = flow.NextIdx[curIdx];
                if (nxtIdx < 0)
                {
                    path = null;
                    return false;
                }
                if (nxtIdx == curIdx)
                {
                    pts.Add(new Point(cx, cy));
                    break;
                }

                int ny = nxtIdx / gw;
                int nx = nxtIdx - ny * gw;
                if (nx - cx != cx - prevX || ny - cy != cy - prevY)
                    pts.Add(new Point(cx, cy));

                prevX = cx;
                prevY = cy;
                curIdx = nxtIdx;
                cx = nx;
                cy = ny;
            }

            path = pts;
            return true;
        }

        private static CompMapEntry GetOrBuildComponentMap(int cellSize, uint mask, uint[,] grid, int gridVersion)
        {
            if (grid == null) return null;
            int gw = grid.GetLength(0);
            int gh = grid.GetLength(1);
            if (gw <= 0 || gh <= 0) return null;

            var key = new CompCacheKey { CellSize = cellSize, Mask = mask };
            lock (_compCacheLock)
            {
                if (_cachedCompVersion != gridVersion)
                {
                    _compCache.Clear();
                    _cachedCompVersion = gridVersion;
                }

                if (_compCache.TryGetValue(key, out var existing) && existing != null && ReferenceEquals(existing.GridRef, grid))
                    return existing;

                int total = gw * gh;
                if (_compQueueScratch == null || _compQueueScratch.Length < total)
                    _compQueueScratch = new int[total];
                if (_compSizesScratch == null || _compSizesScratch.Length < 1024)
                    _compSizesScratch = new int[1024];

                var compIds = new int[total];
                int[] q = _compQueueScratch;
                int compCount = 0;

                // 4-connected BFS is mathematically exact for PathFinderFast walkability because
                // diagonal moves in PathFinderFast require both adjacent cardinal cells to be open.
                for (int y = 0; y < gh; y++)
                {
                    int rowBase = y * gw;
                    for (int x = 0; x < gw; x++)
                    {
                        int startIdx = rowBase + x;
                        if (compIds[startIdx] != 0 || (grid[x, y] & mask) != 0u)
                            continue;

                        compCount++;
                        compIds[startIdx] = compCount;
                        int qHead = 0, qTail = 0;
                        q[qTail++] = startIdx;
                        int size = 0;

                        while (qHead < qTail)
                        {
                            int cur = q[qHead++];
                            size++;
                            int cy = cur / gw;
                            int cx = cur - cy * gw;

                            if (cx > 0)
                            {
                                int n = cur - 1;
                                if (compIds[n] == 0 && (grid[cx - 1, cy] & mask) == 0u)
                                {
                                    compIds[n] = compCount;
                                    q[qTail++] = n;
                                }
                            }
                            if (cx + 1 < gw)
                            {
                                int n = cur + 1;
                                if (compIds[n] == 0 && (grid[cx + 1, cy] & mask) == 0u)
                                {
                                    compIds[n] = compCount;
                                    q[qTail++] = n;
                                }
                            }
                            if (cy > 0)
                            {
                                int n = cur - gw;
                                if (compIds[n] == 0 && (grid[cx, cy - 1] & mask) == 0u)
                                {
                                    compIds[n] = compCount;
                                    q[qTail++] = n;
                                }
                            }
                            if (cy + 1 < gh)
                            {
                                int n = cur + gw;
                                if (compIds[n] == 0 && (grid[cx, cy + 1] & mask) == 0u)
                                {
                                    compIds[n] = compCount;
                                    q[qTail++] = n;
                                }
                            }
                        }

                        if (compCount >= _compSizesScratch.Length)
                            Array.Resize(ref _compSizesScratch, _compSizesScratch.Length * 2);
                        _compSizesScratch[compCount] = size;
                    }
                }

                var finalSizes = new int[compCount + 1];
                Array.Copy(_compSizesScratch, finalSizes, compCount + 1);
                var created = new CompMapEntry
                {
                    GridRef = grid,
                    Width = gw,
                    Height = gh,
                    CompIds = compIds,
                    CompSizes = finalSizes
                };
                _compCache[key] = created;
                return created;
            }
        }

        internal static bool TryCollectReachableComponentIds(
            int cellSize,
            uint mask,
            IList<Point> seedCells,
            out int[] compIds,
            out int width,
            out int height,
            out HashSet<int> reachableCompIds)
        {
            compIds = null;
            width = 0;
            height = 0;
            reachableCompIds = null;
            if (seedCells == null || seedCells.Count == 0)
                return false;

            EnsureGridAccessorBound();
            var grids = _fastGetGrids?.Invoke();
            int safeCellSize = cellSize < 1 ? 1 : cellSize;
            if (grids == null || !grids.TryGetValue(safeCellSize, out uint[,] grid) || grid == null)
                return false;

            int curVer = System.Threading.Volatile.Read(ref _gridMutationVersion);
            CompMapEntry comp = GetOrBuildComponentMap(safeCellSize, mask, grid, curVer);
            if (comp == null)
                return false;

            var set = new HashSet<int>();
            for (int i = 0; i < seedCells.Count; i++)
            {
                Point p = seedCells[i];
                GetStartCompIds(comp, p, out int c0, out int c1, out int c2, out int c3, out _);
                if (c0 > 0) set.Add(c0);
                if (c1 > 0) set.Add(c1);
                if (c2 > 0) set.Add(c2);
                if (c3 > 0) set.Add(c3);
            }
            if (set.Count == 0)
                return false;

            compIds = comp.CompIds;
            width = comp.Width;
            height = comp.Height;
            reachableCompIds = set;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsCellInAnyComponent(int[] compIds, int width, int height, int x, int y, HashSet<int> allowed)
        {
            if (compIds == null || allowed == null || allowed.Count == 0 || (uint)x >= (uint)width || (uint)y >= (uint)height)
                return false;
            int cid = compIds[y * width + x];
            return cid > 0 && allowed.Contains(cid);
        }

        private static bool MatchesAnyComp(int candidate, int c0, int c1, int c2, int c3) =>
            candidate != 0 && (candidate == c0 || candidate == c1 || candidate == c2 || candidate == c3);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void AddStartComp(
            CompMapEntry comp, int c,
            ref int c0, ref int c1, ref int c2, ref int c3, ref int maxCompSize)
        {
            if (c <= 0 || c == c0 || c == c1 || c == c2 || c == c3)
                return;
            if (c0 == 0) c0 = c;
            else if (c1 == 0) c1 = c;
            else if (c2 == 0) c2 = c;
            else if (c3 == 0) c3 = c;

            int sz = comp.CompSizes[c];
            if (sz > maxCompSize) maxCompSize = sz;
        }

        private static void GetStartCompIds(
            CompMapEntry comp, Point p1,
            out int c0, out int c1, out int c2, out int c3, out int maxCompSize)
        {
            c0 = c1 = c2 = c3 = 0;
            maxCompSize = 0;
            int gw = comp.Width, gh = comp.Height;
            if ((uint)p1.X >= (uint)gw || (uint)p1.Y >= (uint)gh) return;

            int direct = comp.CompIds[p1.Y * gw + p1.X];
            if (direct > 0)
            {
                c0 = direct;
                maxCompSize = comp.CompSizes[direct];
                return;
            }

            // If p1 sits on a blocked boundary cell, collect walkable cardinal entry neighbors
            // compactly starting at c0 (otherwise a blocked West neighbor leaves c0 == 0 even
            // when East/North/South are open, causing TryResolveTargetWithComp to return null).
            int rowBase = p1.Y * gw;
            if (p1.X > 0)
                AddStartComp(comp, comp.CompIds[rowBase + p1.X - 1], ref c0, ref c1, ref c2, ref c3, ref maxCompSize);
            if (p1.X + 1 < gw)
                AddStartComp(comp, comp.CompIds[rowBase + p1.X + 1], ref c0, ref c1, ref c2, ref c3, ref maxCompSize);
            if (p1.Y > 0)
                AddStartComp(comp, comp.CompIds[(p1.Y - 1) * gw + p1.X], ref c0, ref c1, ref c2, ref c3, ref maxCompSize);
            if (p1.Y + 1 < gh)
                AddStartComp(comp, comp.CompIds[(p1.Y + 1) * gw + p1.X], ref c0, ref c1, ref c2, ref c3, ref maxCompSize);
        }

        private static bool TryResolveTargetWithComp(
            CompMapEntry comp, uint[,] grid, uint mask,
            Point p1, Point p2, bool nearPath,
            out Point resolvedEnd, out bool resolvedNearPath)
        {
            resolvedEnd = p2;
            resolvedNearPath = nearPath;
            if (comp == null || grid == null) return false;
            int gw = comp.Width, gh = comp.Height;
            if ((uint)p2.X >= (uint)gw || (uint)p2.Y >= (uint)gh) return false;
            if ((uint)p1.X >= (uint)gw || (uint)p1.Y >= (uint)gh) return false;

            GetStartCompIds(comp, p1, out int c0, out int c1, out int c2c, out int c3, out int _);
            if (c0 == 0 && p1 != p2)
                return true; // Completely boxed in with no walkable cardinal neighbor -> fast null

            bool p2Blocked = (grid[p2.X, p2.Y] & mask) != 0u;
            int targetComp = p2Blocked ? 0 : comp.CompIds[p2.Y * gw + p2.X];

            if (!nearPath)
            {
                if (p1 != p2 && (p2Blocked || !MatchesAnyComp(targetComp, c0, c1, c2c, c3)))
                    return true; // Unreachable -> fast null
                resolvedEnd = p2;
                resolvedNearPath = false;
                return false;
            }

            if (!p2Blocked && MatchesAnyComp(targetComp, c0, c1, c2c, c3))
            {
                // Directly reachable -> skip second nearPath pass cleanly
                resolvedEnd = p2;
                resolvedNearPath = false;
                return false;
            }

            // When target cell itself is blocked (e.g. CommandCenter / building / wall center)
            // or behind an open-edge building, resolve deterministically to the closest walkable
            // perimeter cell in the starter component so A* avoids a 200k-node full-map flood fill.
            if (p2Blocked)
            {
                bool found = false;
                int bestX = 0, bestY = 0;
                long bestD2End = long.MaxValue, bestD2Start = long.MaxValue;
                int[] ids = comp.CompIds;

                for (int r = 1; r <= 6; r++)
                {
                    if (found && (long)r * r > bestD2End)
                        break;
                    int minY = Math.Max(0, p2.Y - r);
                    int maxY = Math.Min(gh - 1, p2.Y + r);
                    int minX = Math.Max(0, p2.X - r);
                    int maxX = Math.Min(gw - 1, p2.X + r);
                    for (int ty = minY; ty <= maxY; ty++)
                    {
                        bool onEdgeY = (ty == p2.Y - r || ty == p2.Y + r);
                        int rowOff = ty * gw;
                        for (int tx = minX; tx <= maxX; tx++)
                        {
                            if (!onEdgeY && tx != p2.X - r && tx != p2.X + r)
                                continue;
                            int cc = ids[rowOff + tx];
                            if (!MatchesAnyComp(cc, c0, c1, c2c, c3))
                                continue;
                            long dxE = tx - p2.X, dyE = ty - p2.Y;
                            long d2End = dxE * dxE + dyE * dyE;
                            long dxS = tx - p1.X, dyS = ty - p1.Y;
                            long d2Start = dxS * dxS + dyS * dyS;
                            if (!found || d2End < bestD2End || (d2End == bestD2End && d2Start < bestD2Start))
                            {
                                found = true;
                                bestX = tx; bestY = ty;
                                bestD2End = d2End; bestD2Start = d2Start;
                            }
                        }
                    }
                }

                if (found)
                {
                    resolvedEnd = new Point(bestX, bestY);
                    resolvedNearPath = false;
                    return false;
                }
            }

            return false;
        }

        private static void EnsureGridAccessorBound()
        {
            if (_gridsAccessorResolved) return;
            _gridsAccessorResolved = true;
            try
            {
                var fGrids = AccessTools.Field(typeof(DXWorldGrid), "Grids");
                if (fGrids != null)
                {
                    var dmGrids = new System.Reflection.Emit.DynamicMethod(
                        "TABCoop_GetDXWorldGridGrids",
                        typeof(Dictionary<int, uint[,]>),
                        Type.EmptyTypes,
                        typeof(DeterministicPathfindingPatch).Module,
                        skipVisibility: true);
                    var ilG = dmGrids.GetILGenerator();
                    ilG.Emit(System.Reflection.Emit.OpCodes.Ldsfld, fGrids);
                    ilG.Emit(System.Reflection.Emit.OpCodes.Ret);
                    _fastGetGrids = (Func<Dictionary<int, uint[,]>>)dmGrids.CreateDelegate(
                        typeof(Func<Dictionary<int, uint[,]>>));
                }
            }
            catch (Exception ex)
            {
                _fastGetGrids = null;
                ModLogger.Warn($"[Pathfinding] Failed to bind DXWorldGrid.Grids accessor: {ex.Message}");
            }
        }

        private static List<Point> SolveSyncAStar(
            int cellSize,
            uint[,] grid,
            Point p1,
            Point p2,
            uint mask,
            bool nearPath,
            int? maxNodes)
        {
            int curEpoch = System.Threading.Volatile.Read(ref _globalSolverEpoch);
            if (_tsSyncSolvers == null || _tsSyncSolverEpoch != curEpoch)
            {
                _tsSyncSolvers = new DeterministicAStarSolver[4];
                _tsSyncSolverEpoch = curEpoch;
            }
            int idx = (cellSize >= 1 && cellSize <= 3) ? cellSize : 0;
            var solver = _tsSyncSolvers[idx];
            if (solver == null)
            {
                solver = new DeterministicAStarSolver();
                _tsSyncSolvers[idx] = solver;
            }
            return solver.SolveSimplified(grid, p1, p2, mask, nearPath, maxNodes);
        }

        private static List<Point> SolveCosmeticLocalPath(
            int safeCellSize,
            Point p1,
            Point p2,
            uint mask,
            bool nearPath,
            int maxNodes,
            Dictionary<int, uint[,]> grids,
            int curVer)
        {
            if (_cachedCosmeticGridVersion != curVer || _localCosmeticPathCache.Count >= MaxLocalCosmeticCacheEntries)
            {
                _localCosmeticPathCache.Clear();
                _cachedCosmeticGridVersion = curVer;
            }

            var localKey = new PathCacheKey
            {
                CellSize = safeCellSize,
                X1 = p1.X, Y1 = p1.Y,
                X2 = p2.X, Y2 = p2.Y,
                Mask = mask,
                NearPath = nearPath,
                MaxNodes = maxNodes
            };

            if (_localCosmeticPathCache.TryGetValue(localKey, out List<Point> cached))
                return cached != null ? new List<Point>(cached) : null;

            if (grids == null || !grids.TryGetValue(safeCellSize, out uint[,] localGrid) || localGrid == null)
                return null;

            int curEpoch = System.Threading.Volatile.Read(ref _globalSolverEpoch);
            if (_tsCosmeticSolver == null || _tsCosmeticSolverEpoch != curEpoch)
            {
                _tsCosmeticSolver = new DeterministicAStarSolver();
                _tsCosmeticSolverEpoch = curEpoch;
            }

            List<Point> solved = _tsCosmeticSolver.SolveSimplified(localGrid, p1, p2, mask, nearPath, maxNodes);
            _localCosmeticPathCache[localKey] = solved != null ? new List<Point>(solved) : null;
            return solved;
        }

        private static Point TryClusterOrigin(int safeCellSize, Point p1, Point p2, uint mask, Dictionary<int, uint[,]> grids)
        {
            if (safeCellSize != 1 || grids == null)
                return p1;
            int dist = p1.DistanceMaxAxis(p2);
            if (dist < 24)
                return p1;
            if (!grids.TryGetValue(1, out uint[,] grid) || grid == null)
                return p1;

            int gw = grid.GetLength(0);
            int gh = grid.GetLength(1);

            if (dist >= 64)
            {
                int b4x = p1.X & ~3;
                int b4y = p1.Y & ~3;
                if (b4x >= 0 && b4y >= 0 && b4x + 3 < gw && b4y + 3 < gh)
                {
                    bool open4 = true;
                    for (int dx = 0; dx < 4 && open4; dx++)
                    {
                        for (int dy = 0; dy < 4; dy++)
                        {
                            if ((grid[b4x + dx, b4y + dy] & mask) != 0u)
                            {
                                open4 = false;
                                break;
                            }
                        }
                    }
                    if (open4)
                        return new Point(b4x, b4y);
                }
            }

            int bx = p1.X & ~1;
            int by = p1.Y & ~1;
            if (bx < 0 || by < 0 || bx + 1 >= gw || by + 1 >= gh)
                return p1;

            if ((grid[bx, by] & mask) == 0u
                && (grid[bx + 1, by] & mask) == 0u
                && (grid[bx, by + 1] & mask) == 0u
                && (grid[bx + 1, by + 1] & mask) == 0u)
            {
                return new Point(bx, by);
            }
            return p1;
        }

        private static Dictionary<FlowKey, FlowFieldEntry> BuildAndCommitPrewarmFlowTargets(
            Dictionary<int, uint[,]> grids,
            int curVer,
            List<FlowKey> sortedFlowKeys,
            int maxWorkers)
        {
            var flowTargets = new Dictionary<FlowKey, FlowFieldEntry>(Math.Min(sortedFlowKeys.Count, MaxFlowCacheEntries));
            if (sortedFlowKeys.Count == 0 || grids == null)
                return flowTargets;

            var builtFlows = new FlowFieldEntry[sortedFlowKeys.Count];
            lock (_flowCacheLock)
            {
                if (_cachedFlowVersion != curVer)
                    ClearFlowCacheAndQueriesLocked(curVer);

                for (int fi = 0; fi < sortedFlowKeys.Count; fi++)
                {
                    var fk = sortedFlowKeys[fi];
                    if (grids.TryGetValue(fk.CellSize, out var g) && g != null
                        && _flowCache.TryGetValue(fk, out var existing)
                        && existing != null && ReferenceEquals(existing.GridRef, g))
                    {
                        builtFlows[fi] = existing;
                    }
                }
            }

            int flowWorkers = Math.Min(Math.Max(1, maxWorkers), sortedFlowKeys.Count);
            SimWorkerPool.Shared.Run(flowWorkers, w =>
            {
                for (int fi = w; fi < sortedFlowKeys.Count; fi += flowWorkers)
                {
                    if (builtFlows[fi] != null) continue;
                    var fk = sortedFlowKeys[fi];
                    if (grids.TryGetValue(fk.CellSize, out var g) && g != null)
                        builtFlows[fi] = BuildFlowFieldCore(g, fk.Mask, new Point(fk.TargetX, fk.TargetY), fk.NearPath);
                }
            });

            // Commit in sorted deterministic order so _flowCache and FIFO eviction never depend
            // on worker thread scheduling, and keep flowTargets identical to retained cache keys.
            lock (_flowCacheLock)
            {
                if (_cachedFlowVersion != curVer)
                    ClearFlowCacheAndQueriesLocked(curVer);

                for (int fi = 0; fi < sortedFlowKeys.Count; fi++)
                {
                    var entry = builtFlows[fi];
                    if (entry != null)
                        InsertFlowCacheLocked(sortedFlowKeys[fi], entry);
                }

                for (int fi = 0; fi < sortedFlowKeys.Count; fi++)
                {
                    var fk = sortedFlowKeys[fi];
                    if (_flowCache.TryGetValue(fk, out var retained) && retained != null)
                        flowTargets[fk] = retained;
                }
            }

            return flowTargets;
        }

        internal static List<Point> TestPrewarmAndLookupFlowSnapshot(
            uint[,] grid,
            int gridVer,
            Point start,
            Point[] uniqueTargets,
            int targetIndexToLookup,
            uint mask,
            int workers,
            out int cacheCount,
            out bool targetRetainedInFlowCache)
        {
            var grids = new Dictionary<int, uint[,]> { { 1, grid } };
            var keys = new List<FlowKey>(uniqueTargets.Length);
            for (int i = 0; i < uniqueTargets.Length; i++)
            {
                keys.Add(new FlowKey
                {
                    CellSize = 1,
                    TargetX = uniqueTargets[i].X,
                    TargetY = uniqueTargets[i].Y,
                    Mask = mask,
                    NearPath = true
                });
            }
            keys.Sort(CompareFlowKeys);
            var flowTargets = BuildAndCommitPrewarmFlowTargets(grids, gridVer, keys, workers);
            Point targetPt = uniqueTargets[targetIndexToLookup];
            var lookupFk = new FlowKey
            {
                CellSize = 1,
                TargetX = targetPt.X,
                TargetY = targetPt.Y,
                Mask = mask,
                NearPath = true
            };
            FlowFieldEntry liveFlow = null;
            lock (_flowCacheLock)
            {
                cacheCount = _flowCache.Count;
                _flowCache.TryGetValue(lookupFk, out liveFlow);
            }
            targetRetainedInFlowCache = liveFlow != null && flowTargets.ContainsKey(lookupFk);
            if (liveFlow != null && TryExtractFlowPath(liveFlow, grid, mask, start, targetPt, true, out var path))
                return path;
            return null;
        }

        public static void PrewarmUniquePathsParallel(List<PathPrewarmItem> items)
        {
            if (!LockstepClock.IsDeterministicModeActive || items == null || items.Count < 4)
                return;

            int workers = Testing.TestHarnessConfig.ParallelWorkers;
            if (workers < 1) workers = 1;

            EnsureGridAccessorBound();
            var grids = _fastGetGrids?.Invoke();
            if (grids == null) return;

            int curVer = System.Threading.Volatile.Read(ref _gridMutationVersion);
            if (_cachedGridVersion != curVer || _exactPathCache.Count >= MaxExactPathCacheEntries)
            {
                _exactPathCache.Clear();
                _cachedGridVersion = curVer;
            }

            var seenKeys = new HashSet<PathCacheKey>();
            var toCompute = new List<PathCacheKey>(items.Count);

            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                int safeCellSize = it.CellSize < 1 ? 1 : (it.CellSize > 3 ? 3 : it.CellSize);
                if (it.Start == it.End || it.Start.DistanceMaxAxis(it.End) <= 1)
                    continue;
                if (!grids.ContainsKey(safeCellSize))
                    continue;

                Point startPt = TryClusterOrigin(safeCellSize, it.Start, it.End, it.Mask, grids);
                var preFk = new FlowKey { CellSize = safeCellSize, TargetX = it.End.X, TargetY = it.End.Y, Mask = it.Mask, NearPath = true };
                bool hasPreFlow = false;
                if (!it.MaxNodes.HasValue)
                {
                    lock (_flowCacheLock)
                    {
                        hasPreFlow = _cachedFlowVersion == curVer && _flowCache.ContainsKey(preFk);
                    }
                }
                var key = new PathCacheKey
                {
                    CellSize = safeCellSize,
                    X1 = startPt.X,
                    Y1 = startPt.Y,
                    X2 = it.End.X,
                    Y2 = it.End.Y,
                    Mask = it.Mask,
                    NearPath = true,
                    MaxNodes = it.MaxNodes ?? -1,
                    SolverMode = (byte)(hasPreFlow ? 1 : 0)
                };
                if (!_exactPathCache.ContainsKey(key) && seenKeys.Add(key))
                    toCompute.Add(key);
            }

            if (toCompute.Count < 4)
                return;

            int activeWorkers = Math.Min(workers, toCompute.Count);
            var solversByCellSize = new Dictionary<int, DeterministicAStarSolver[]>(3);

            lock (_prewarmPfLock)
            {
                for (int i = 0; i < toCompute.Count; i++)
                {
                    int cs = toCompute[i].CellSize;
                    if (solversByCellSize.ContainsKey(cs)) continue;
                    if (!grids.TryGetValue(cs, out uint[,] grid) || grid == null) continue;

                    if (!_cachedGridRefs.TryGetValue(cs, out var cachedGrid)
                        || !ReferenceEquals(cachedGrid, grid)
                        || !_parallelSolvers.TryGetValue(cs, out var solverArr)
                        || solverArr == null
                        || solverArr.Length < activeWorkers)
                    {
                        solverArr = new DeterministicAStarSolver[activeWorkers];
                        for (int w = 0; w < activeWorkers; w++)
                            solverArr[w] = new DeterministicAStarSolver();
                        _cachedGridRefs[cs] = grid;
                        _parallelSolvers[cs] = solverArr;
                    }
                    solversByCellSize[cs] = solverArr;
                }
            }

            var results = new List<Point>[toCompute.Count];
            int total = toCompute.Count;

            // Collect (CellSize, Mask, Target) FlowKeys shared by >= 3 unique queries (or already cached)
            // so reverse Dijkstra FlowFields match RunSyncPathfinding's exact deterministic >= 3 threshold
            // regardless of worker count (1 vs 4).
            var flowKeyCounts = new Dictionary<FlowKey, int>(8);
            var flowKeysList = new List<FlowKey>(8);
            var flowTargets = new Dictionary<FlowKey, FlowFieldEntry>(8);
            for (int i = 0; i < total; i++)
            {
                var k = toCompute[i];
                if (k.MaxNodes >= 0) continue; // Default unbounded searches use exact reverse flow fields
                var fk = new FlowKey { CellSize = k.CellSize, TargetX = k.X2, TargetY = k.Y2, Mask = k.Mask, NearPath = true };
                flowKeyCounts.TryGetValue(fk, out int cnt);
                flowKeyCounts[fk] = cnt + 1;
            }
            foreach (var kv in flowKeyCounts)
            {
                bool alreadyCached = false;
                int prevCount = 0;
                lock (_flowCacheLock)
                {
                    if (_cachedFlowVersion == curVer)
                    {
                        alreadyCached = _flowCache.ContainsKey(kv.Key);
                        _targetQueryCounts.TryGetValue(kv.Key, out prevCount);
                    }
                }
                if (prevCount + kv.Value >= 3 || alreadyCached)
                    flowKeysList.Add(kv.Key);
            }

            flowKeysList.Sort(CompareFlowKeys);

            var flowSw = System.Diagnostics.Stopwatch.StartNew();
            if (flowKeysList.Count > 0)
                flowTargets = BuildAndCommitPrewarmFlowTargets(grids, curVer, flowKeysList, activeWorkers);
            long flowMs = flowSw.ElapsedMilliseconds;

            int flowHits = 0;
            int fallbackCount = 0;

            SimWorkerPool.Shared.Run(activeWorkers, w =>
            {
                int localFlowHits = 0;
                int localFallback = 0;
                int s = (total * w) / activeWorkers;
                int e = (total * (w + 1)) / activeWorkers;
                for (int i = s; i < e; i++)
                {
                    var k = toCompute[i];
                    Point p1 = new Point(k.X1, k.Y1);
                    Point p2 = new Point(k.X2, k.Y2);
                    grids.TryGetValue(k.CellSize, out var g);

                    if (k.MaxNodes < 0 && flowTargets.TryGetValue(
                        new FlowKey { CellSize = k.CellSize, TargetX = k.X2, TargetY = k.Y2, Mask = k.Mask, NearPath = true },
                        out var flow)
                        && TryExtractFlowPath(flow, g, k.Mask, p1, p2, true, out var flowSolved))
                    {
                        results[i] = flowSolved;
                        localFlowHits++;
                        continue;
                    }

                    if (g == null || !solversByCellSize.TryGetValue(k.CellSize, out var solverArr)) continue;
                    var solver = solverArr[w];
                    int? maxNodesOpt = k.MaxNodes >= 0 ? k.MaxNodes : (int?)null;
                    CompMapEntry comp = GetOrBuildComponentMap(k.CellSize, k.Mask, g, curVer);

                    if (TryResolveTargetWithComp(comp, g, k.Mask, p1, p2, true, out Point resEnd, out bool resNear))
                        results[i] = null;
                    else
                        results[i] = solver.SolveSimplified(g, p1, resEnd, k.Mask, resNear, maxNodesOpt);
                    localFallback++;
                }
                System.Threading.Interlocked.Add(ref flowHits, localFlowHits);
                System.Threading.Interlocked.Add(ref fallbackCount, localFallback);
            });

            if (total >= 64)
                ModLogger.Info($"[Pathfinding] PrewarmUniquePathsParallel solved uniqueKeys={total} (rawItems={items.Count}, flowHits={flowHits}, fallback={fallbackCount}, flowFields={flowTargets.Count}, flowMs={flowMs}, workers={activeWorkers}).");

            if (_exactPathCache.Count + total >= MaxExactPathCacheEntries)
                _exactPathCache.Clear();

            int limit = Math.Min(total, MaxExactPathCacheEntries - _exactPathCache.Count);
            for (int i = 0; i < limit; i++)
            {
                var p = results[i];
                var wk = toCompute[i];
                if (wk.MaxNodes < 0 && flowTargets.ContainsKey(
                    new FlowKey { CellSize = wk.CellSize, TargetX = wk.X2, TargetY = wk.Y2, Mask = wk.Mask, NearPath = true }))
                {
                    wk.SolverMode = 1;
                }
                _exactPathCache[wk] = p != null ? new List<Point>(p) : null;
            }
        }

        internal static void ExportFlowStateForSave(
            out List<DeterministicSavePayload.FlowCacheSeedState> flowSeeds,
            out List<DeterministicSavePayload.PendingFlowQueryKey> pendingKeys)
        {
            flowSeeds = new List<DeterministicSavePayload.FlowCacheSeedState>();
            pendingKeys = new List<DeterministicSavePayload.PendingFlowQueryKey>();
            int curVer = System.Threading.Volatile.Read(ref _gridMutationVersion);
            var pendingTargets = new HashSet<FlowKey>();

            lock (_flowCacheLock)
            {
                if (_cachedFlowVersion != curVer)
                    return;

                // 1. Export active cached FlowFields FIRST in exact _flowCacheOrder FIFO eviction order
                //    (oldest -> newest) so reloaded peers evict the exact same FlowFields at MaxFlowCacheEntries.
                var emittedCached = new HashSet<FlowKey>();
                foreach (var fk in _flowCacheOrder)
                {
                    if (!_flowCache.ContainsKey(fk) || !emittedCached.Add(fk))
                        continue;
                    int qCount = _targetQueryCounts.TryGetValue(fk, out int qc) && qc > 0 ? qc : 3;
                    flowSeeds.Add(new DeterministicSavePayload.FlowCacheSeedState
                    {
                        CellSize = fk.CellSize,
                        TargetX = fk.TargetX,
                        TargetY = fk.TargetY,
                        Mask = fk.Mask,
                        NearPath = fk.NearPath,
                        QueryCount = qCount,
                        HasFlow = true
                    });
                }

                // 2. Append any cached entries not present in _flowCacheOrder (defensive) + non-cached pending counts sorted canonically.
                var tailSeeds = new List<DeterministicSavePayload.FlowCacheSeedState>();
                foreach (var fk in _flowCache.Keys)
                {
                    if (!emittedCached.Add(fk)) continue;
                    int qCount = _targetQueryCounts.TryGetValue(fk, out int qc) && qc > 0 ? qc : 3;
                    tailSeeds.Add(new DeterministicSavePayload.FlowCacheSeedState
                    {
                        CellSize = fk.CellSize,
                        TargetX = fk.TargetX,
                        TargetY = fk.TargetY,
                        Mask = fk.Mask,
                        NearPath = fk.NearPath,
                        QueryCount = qCount,
                        HasFlow = true
                    });
                }

                foreach (var kv in _targetQueryCounts)
                {
                    if (emittedCached.Contains(kv.Key) || kv.Value <= 0) continue;
                    tailSeeds.Add(new DeterministicSavePayload.FlowCacheSeedState
                    {
                        CellSize = kv.Key.CellSize,
                        TargetX = kv.Key.TargetX,
                        TargetY = kv.Key.TargetY,
                        Mask = kv.Key.Mask,
                        NearPath = kv.Key.NearPath,
                        QueryCount = kv.Value,
                        HasFlow = false
                    });
                    if (kv.Value > 0 && kv.Value < 3)
                        pendingTargets.Add(kv.Key);
                }

                tailSeeds.Sort((a, b) =>
                {
                    int c = a.CellSize.CompareTo(b.CellSize);
                    if (c != 0) return c;
                    c = a.TargetX.CompareTo(b.TargetX);
                    if (c != 0) return c;
                    c = a.TargetY.CompareTo(b.TargetY);
                    if (c != 0) return c;
                    c = a.Mask.CompareTo(b.Mask);
                    if (c != 0) return c;
                    return a.NearPath.CompareTo(b.NearPath);
                });
                flowSeeds.AddRange(tailSeeds);
            }

            if (_cachedGridVersion == curVer && pendingTargets.Count > 0)
            {
                foreach (var pk in _exactPathCache.Keys)
                {
                    if (pk.MaxNodes >= 0 || pk.SolverMode != 0) continue;
                    var fk = new FlowKey
                    {
                        CellSize = pk.CellSize,
                        TargetX = pk.X2,
                        TargetY = pk.Y2,
                        Mask = pk.Mask,
                        NearPath = pk.NearPath
                    };
                    if (!pendingTargets.Contains(fk)) continue;
                    pendingKeys.Add(new DeterministicSavePayload.PendingFlowQueryKey
                    {
                        CellSize = pk.CellSize,
                        X1 = pk.X1,
                        Y1 = pk.Y1,
                        X2 = pk.X2,
                        Y2 = pk.Y2,
                        Mask = pk.Mask,
                        NearPath = pk.NearPath
                    });
                }
            }

            pendingKeys.Sort((a, b) =>
            {
                int c = a.CellSize.CompareTo(b.CellSize);
                if (c != 0) return c;
                c = a.X2.CompareTo(b.X2);
                if (c != 0) return c;
                c = a.Y2.CompareTo(b.Y2);
                if (c != 0) return c;
                c = a.X1.CompareTo(b.X1);
                if (c != 0) return c;
                c = a.Y1.CompareTo(b.Y1);
                if (c != 0) return c;
                c = a.Mask.CompareTo(b.Mask);
                if (c != 0) return c;
                return a.NearPath.CompareTo(b.NearPath);
            });
        }

        internal static void ImportFlowStateFromSave(
            List<DeterministicSavePayload.FlowCacheSeedState> flowSeeds,
            List<DeterministicSavePayload.PendingFlowQueryKey> pendingKeys)
        {
            EnsureGridAccessorBound();
            var grids = _fastGetGrids?.Invoke();
            int curVer = System.Threading.Volatile.Read(ref _gridMutationVersion);
            var toBuild = new List<FlowKey>();

            lock (_flowCacheLock)
            {
                ClearFlowCacheAndQueriesLocked(curVer);

                if (flowSeeds != null)
                {
                    for (int i = 0; i < flowSeeds.Count; i++)
                    {
                        var st = flowSeeds[i];
                        var fk = new FlowKey
                        {
                            CellSize = st.CellSize,
                            TargetX = st.TargetX,
                            TargetY = st.TargetY,
                            Mask = st.Mask,
                            NearPath = st.NearPath
                        };
                        if (st.QueryCount > 0)
                            _targetQueryCounts[fk] = st.QueryCount;
                        if (st.HasFlow)
                            toBuild.Add(fk);
                    }
                }
            }

            if (grids != null && toBuild.Count > 0)
            {
                for (int i = 0; i < toBuild.Count; i++)
                {
                    var fk = toBuild[i];
                    if (grids.TryGetValue(fk.CellSize, out var g) && g != null)
                        GetOrBuildFlowField(fk.CellSize, fk.Mask, new Point(fk.TargetX, fk.TargetY), fk.NearPath, g, curVer);
                }
            }

            if (_cachedGridVersion != curVer)
            {
                _exactPathCache.Clear();
                _cachedGridVersion = curVer;
            }

            if (grids != null && pendingKeys != null && pendingKeys.Count > 0)
            {
                for (int i = 0; i < pendingKeys.Count; i++)
                {
                    var pk = pendingKeys[i];
                    if (!grids.TryGetValue(pk.CellSize, out var g) || g == null) continue;
                    int gw = g.GetLength(0), gh = g.GetLength(1);
                    if ((uint)pk.X2 >= (uint)gw || (uint)pk.Y2 >= (uint)gh) continue;

                    Point p1 = new Point(pk.X1, pk.Y1);
                    Point p2 = new Point(pk.X2, pk.Y2);
                    bool p2Blocked = (g[p2.X, p2.Y] & pk.Mask) != 0u;
                    bool fastUnreachable = false;
                    Point queryEnd = p2;
                    bool queryNear = pk.NearPath;
                    if (!pk.NearPath && p2Blocked && p1 != p2)
                    {
                        fastUnreachable = true;
                    }
                    else if (p2Blocked || p1.DistanceMaxAxis(p2) >= 24)
                    {
                        var comp = GetOrBuildComponentMap(pk.CellSize, pk.Mask, g, curVer);
                        fastUnreachable = TryResolveTargetWithComp(comp, g, pk.Mask, p1, p2, pk.NearPath, out queryEnd, out queryNear);
                    }
                    List<Point> solved = fastUnreachable
                        ? null
                        : SolveSyncAStar(pk.CellSize, g, p1, queryEnd, pk.Mask, queryNear, null);

                    var cacheKey = new PathCacheKey
                    {
                        CellSize = pk.CellSize,
                        X1 = pk.X1,
                        Y1 = pk.Y1,
                        X2 = pk.X2,
                        Y2 = pk.Y2,
                        Mask = pk.Mask,
                        NearPath = pk.NearPath,
                        MaxNodes = -1,
                        SolverMode = 0
                    };
                    _exactPathCache[cacheKey] = solved != null ? new List<Point>(solved) : null;
                }
            }
        }

        internal static void InvalidatePathCache()
        {
            System.Threading.Interlocked.Increment(ref _gridMutationVersion);
        }

        internal static void InvalidateAllCachedData()
        {
            System.Threading.Interlocked.Increment(ref _gridMutationVersion);
            System.Threading.Interlocked.Increment(ref _globalSolverEpoch);
            _exactPathCache.Clear();
            _localCosmeticPathCache.Clear();
            _cachedGridVersion = -1;
            _cachedCosmeticGridVersion = -1;
            lock (_flowCacheLock)
            {
                ClearFlowCacheAndQueriesLocked(-1);
            }
            lock (_compCacheLock)
            {
                _compCache.Clear();
                _cachedCompVersion = -1;
            }
            lock (_prewarmPfLock)
            {
                _cachedGridRefs.Clear();
                _parallelSolvers.Clear();
            }
        }

        [HarmonyPatch(nameof(DXWorldGrid.SetCell), new[] { typeof(int), typeof(int), typeof(uint), typeof(bool) })]
        [HarmonyPostfix]
        public static void SetCell_Postfix()
        {
            if (LockstepClock.IsDeterministicModeActive)
                System.Threading.Interlocked.Increment(ref _gridMutationVersion);
        }

        private static readonly object _parallelSubWorkerPathLock = new object();

        [HarmonyPatch(nameof(DXWorldGrid.FindPath), new[] { typeof(int), typeof(Point), typeof(Point), typeof(uint), typeof(bool), typeof(int?) })]
        [HarmonyPrefix]
        public static bool FindPath6_Prefix(
            int cellSize,
            Point p1,
            Point p2,
            uint mask,
            bool nearPath,
            int? maxNodes,
            ref List<Point> __result)
        {
            if (!LockstepClock.IsDeterministicModeActive)
                return true;

            EnsureGridAccessorBound();
            var grids = _fastGetGrids?.Invoke();
            if (grids == null || !grids.TryGetValue(cellSize, out uint[,] grid) || grid == null)
                return true;

            if (LockstepClock.IsParallelLogicSubWorker)
            {
                lock (_parallelSubWorkerPathLock)
                {
                    __result = SolveSyncAStar(cellSize, grid, p1, p2, mask, nearPath, maxNodes);
                    DXWorldGrid.NPathsComputed++;
                }
            }
            else
            {
                __result = SolveSyncAStar(cellSize, grid, p1, p2, mask, nearPath, maxNodes);
                DXWorldGrid.NPathsComputed++;
            }
            return false;
        }

        [HarmonyPatch(nameof(DXWorldGrid.FindPath), new[] { typeof(int), typeof(Algorithms.PathFinderFast), typeof(Point), typeof(Point), typeof(uint), typeof(bool), typeof(int?), typeof(bool) })]
        [HarmonyPrefix]
        public static bool FindPath8_Prefix(
            int cellSize,
            Algorithms.PathFinderFast pf,
            Point p1,
            Point p2,
            uint mask,
            bool nearPath,
            int? maxNodes,
            bool useCache,
            ref List<Point> __result)
        {
            if (!LockstepClock.IsDeterministicModeActive)
                return true;

            EnsureGridAccessorBound();
            var grids = _fastGetGrids?.Invoke();
            if (grids == null || !grids.TryGetValue(cellSize, out uint[,] grid) || grid == null)
                return true;

            if (LockstepClock.IsParallelLogicSubWorker)
            {
                lock (_parallelSubWorkerPathLock)
                {
                    __result = SolveSyncAStar(cellSize, grid, p1, p2, mask, nearPath, maxNodes);
                    DXWorldGrid.NPathsComputed++;
                }
            }
            else
            {
                __result = SolveSyncAStar(cellSize, grid, p1, p2, mask, nearPath, maxNodes);
                DXWorldGrid.NPathsComputed++;
            }
            return false;
        }

        [HarmonyPatch(nameof(DXWorldGrid.FindPathConcurrent))]
        [HarmonyPrefix]
        public static bool FindPathConcurrent_Prefix(
            out DXWorldGrid.PathFindingRequest pfr,
            int cellSize,
            Point p1,
            Point p2,
            uint mask,
            bool nearPath,
            DXWorldGrid.PathFindingRequest.OnPathFoundDelegate onPathFound,
            object userData,
            int? maxNodes,
            bool useCache)
        {
            if (!LockstepClock.IsDeterministicModeActive)
            {
                pfr = null;
                return true;
            }

            if (Zone0FourColorParallelExecutor.IsInZone0Worker)
            {
                int safeCs = cellSize < 1 ? 1 : (cellSize > 3 ? 3 : cellSize);
                var deferredReq = new DXWorldGrid.PathFindingRequest(safeCs, p1, p2, mask, nearPath, onPathFound, userData, maxNodes, false);
                deferredReq.Status = DXWorldGrid.PathFindingRequest.TStatus.Computing;
                pfr = deferredReq;
                Zone0FourColorParallelExecutor.RecordDeferredFindPath(deferredReq, safeCs, p1, p2, mask, nearPath, onPathFound, userData, maxNodes);
                return false;
            }

            if (LockstepClock.IsParallelLogicSubWorker)
            {
                lock (_parallelSubWorkerPathLock)
                {
                    RunSyncPathfinding(out pfr, cellSize, p1, p2, mask, nearPath, onPathFound, userData, maxNodes);
                }
            }
            else
            {
                RunSyncPathfinding(out pfr, cellSize, p1, p2, mask, nearPath, onPathFound, userData, maxNodes);
            }
            return false;
        }

        [HarmonyPatch(nameof(DXWorldGrid.FindPathConcurrentWithHighPriority))]
        [HarmonyPrefix]
        public static bool FindPathConcurrentWithHighPriority_Prefix(
            out DXWorldGrid.PathFindingRequest pfr,
            int cellSize,
            Point p1,
            Point p2,
            uint mask,
            bool nearPath,
            DXWorldGrid.PathFindingRequest.OnPathFoundDelegate onPathFound,
            object userData,
            int? maxNodes,
            bool useCache)
        {
            if (!LockstepClock.IsDeterministicModeActive)
            {
                pfr = null;
                return true;
            }

            if (Zone0FourColorParallelExecutor.IsInZone0Worker)
            {
                int safeCs = cellSize < 1 ? 1 : (cellSize > 3 ? 3 : cellSize);
                var deferredReq = new DXWorldGrid.PathFindingRequest(safeCs, p1, p2, mask, nearPath, onPathFound, userData, maxNodes, false);
                deferredReq.Status = DXWorldGrid.PathFindingRequest.TStatus.Computing;
                pfr = deferredReq;
                Zone0FourColorParallelExecutor.RecordDeferredFindPath(deferredReq, safeCs, p1, p2, mask, nearPath, onPathFound, userData, maxNodes);
                return false;
            }

            if (LockstepClock.IsParallelLogicSubWorker)
            {
                lock (_parallelSubWorkerPathLock)
                {
                    RunSyncPathfinding(out pfr, cellSize, p1, p2, mask, nearPath, onPathFound, userData, maxNodes);
                }
            }
            else
            {
                RunSyncPathfinding(out pfr, cellSize, p1, p2, mask, nearPath, onPathFound, userData, maxNodes);
            }
            return false;
        }

        internal static bool ShouldRetryUnclusteredOrigin(Point p1, Point clusteredP1, Point p2, List<Point> path)
        {
            if (clusteredP1 == p1)
                return false;
            if (path == null || path.Count == 0)
                return true;
            return path.Count <= 2 && path[path.Count - 1] != p2;
        }

        private static List<Point> ResolvePathWithFlowAndCache(
            int safeCellSize,
            Point origin,
            Point p2,
            uint mask,
            bool nearPath,
            int? maxNodes,
            int curVer,
            uint[,] grid,
            bool p2InBounds,
            FlowKey fk,
            ref FlowFieldEntry existingFlow,
            bool samplePerf)
        {
            var key = new PathCacheKey
            {
                CellSize = safeCellSize,
                X1 = origin.X, Y1 = origin.Y,
                X2 = p2.X, Y2 = p2.Y,
                Mask = mask,
                NearPath = nearPath,
                MaxNodes = maxNodes ?? -1,
                SolverMode = (byte)(existingFlow != null ? 1 : 0)
            };

            if (_exactPathCache.TryGetValue(key, out List<Point> cachedPath))
            {
                if (samplePerf)
                    System.Threading.Interlocked.Increment(ref DeterministicSandboxPatches.DiagTickPathfindCacheHits);
                return cachedPath != null ? new List<Point>(cachedPath) : null;
            }

            List<Point> solved = null;
            bool solvedByFlow = false;
            Point queryEnd = p2;
            bool queryNear = nearPath;
            bool fastUnreachable = false;

            bool allowFlowMutation = !LockstepClock.IsParallelLogicSubWorker;
            if (p2InBounds)
            {
                bool p2Blocked = (grid[p2.X, p2.Y] & mask) != 0u;
                FlowFieldEntry flow = existingFlow;

                if (!maxNodes.HasValue)
                {
                    // Never increment _targetQueryCounts or lazily build/evict FlowFields from parallel
                    // worker threads: thread arrival order would assign A* to the first 2 workers and
                    // FlowField to the 3rd+, producing different routes across Host and Client.
                    if (allowFlowMutation && flow == null && (p2Blocked || origin.DistanceMaxAxis(p2) >= 24))
                    {
                        int qc;
                        lock (_flowCacheLock)
                        {
                            _targetQueryCounts.TryGetValue(fk, out qc);
                            qc++;
                            _targetQueryCounts[fk] = qc;
                        }
                        if (qc >= 3)
                            flow = GetOrBuildFlowField(safeCellSize, mask, p2, nearPath, grid, curVer);
                        if (flow != null)
                        {
                            existingFlow = flow;
                            key.SolverMode = 1;
                        }
                    }

                    if (flow != null && TryExtractFlowPath(flow, grid, mask, origin, p2, nearPath, out var flowPath))
                    {
                        solved = flowPath;
                        solvedByFlow = true;
                        key.SolverMode = 1;
                    }
                }

                if (!solvedByFlow)
                {
                    if (!nearPath && p2Blocked && origin != p2)
                    {
                        fastUnreachable = true;
                    }
                    else if (p2Blocked || origin.DistanceMaxAxis(p2) >= 24)
                    {
                        var comp = GetOrBuildComponentMap(safeCellSize, mask, grid, curVer);
                        fastUnreachable = TryResolveTargetWithComp(comp, grid, mask, origin, p2, nearPath, out queryEnd, out queryNear);
                    }
                }
            }

            if (!solvedByFlow)
            {
                if (fastUnreachable)
                {
                    solved = null;
                }
                else if (grid != null)
                {
                    solved = SolveSyncAStar(safeCellSize, grid, origin, queryEnd, mask, queryNear, maxNodes);
                }
                else
                {
                    solved = DXWorldGrid.FindPath(safeCellSize, origin, queryEnd, mask, queryNear, maxNodes);
                }
            }

            if (allowFlowMutation || _exactPathCache.Count < MaxExactPathCacheEntries)
                _exactPathCache[key] = solved != null ? new List<Point>(solved) : null;
            return solved;
        }

        private static List<Point> ResolveClusteredPathWithFallback(
            int safeCellSize,
            Dictionary<int, uint[,]> grids,
            Point p1,
            Point p2,
            uint mask,
            bool nearPath,
            int? maxNodes,
            int curVer,
            bool samplePerf)
        {
            Point clusteredP1 = TryClusterOrigin(safeCellSize, p1, p2, mask, grids);

            uint[,] grid = null;
            bool hasGrid = grids != null && grids.TryGetValue(safeCellSize, out grid) && grid != null;
            bool p2InBounds = hasGrid && (uint)p2.X < (uint)grid.GetLength(0) && (uint)p2.Y < (uint)grid.GetLength(1);
            FlowFieldEntry existingFlow = null;
            var fk = new FlowKey { CellSize = safeCellSize, TargetX = p2.X, TargetY = p2.Y, Mask = mask, NearPath = nearPath };
            if (!maxNodes.HasValue && p2InBounds)
            {
                lock (_flowCacheLock)
                {
                    if (_cachedFlowVersion != curVer)
                        ClearFlowCacheAndQueriesLocked(curVer);
                    if (!_flowCache.TryGetValue(fk, out existingFlow) || existingFlow == null || !ReferenceEquals(existingFlow.GridRef, grid))
                        existingFlow = null;
                }
            }

            List<Point> resolved = ResolvePathWithFlowAndCache(
                safeCellSize, clusteredP1, p2, mask, nearPath, maxNodes, curVer, grid, p2InBounds, fk, ref existingFlow, samplePerf);

            if (ShouldRetryUnclusteredOrigin(p1, clusteredP1, p2, resolved))
            {
                // Clustering p1 -> clusteredP1 can skip past a local pocket or yield a 1-cell [clusteredP1]
                // failure that breaks CMovable's single-cell stuck abort (`cell == Path[0]`).
                // Deterministically re-solve from the exact unit tile p1.
                resolved = ResolvePathWithFlowAndCache(
                    safeCellSize, p1, p2, mask, nearPath, maxNodes, curVer, grid, p2InBounds, fk, ref existingFlow, samplePerf);
            }

            return resolved;
        }

        internal static List<Point> TestResolveGridPathWithClusterFallback(
            uint[,] grid,
            int cellSize,
            Point p1,
            Point p2,
            uint mask,
            bool nearPath,
            int? maxNodes,
            int gridVer)
        {
            int safeCellSize = cellSize < 1 ? 1 : (cellSize > 3 ? 3 : cellSize);
            if (_cachedGridVersion != gridVer || _exactPathCache.Count >= MaxExactPathCacheEntries)
            {
                _exactPathCache.Clear();
                _cachedGridVersion = gridVer;
            }

            var grids = grid != null ? new Dictionary<int, uint[,]> { { safeCellSize, grid } } : null;
            return ResolveClusteredPathWithFallback(safeCellSize, grids, p1, p2, mask, nearPath, maxNodes, gridVer, samplePerf: false);
        }

        internal static void ExecuteDeferredSyncPathfinding(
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
            if (req == null) return;
            if (userData is DXComponent uComp && (uComp.Entity == null || uComp.Entity.Disposed))
                return;

            bool isMovable = userData != null && CMovableImmediatePathConsumePatch.IsMovableInstance(userData);
            if (isMovable && !CMovableImmediatePathConsumePatch.IsPendingRequestStillActive(userData, req))
            {
                req.Status = DXWorldGrid.PathFindingRequest.TStatus.Cancelled;
                return;
            }

            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive;
            long t0 = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            int safeCellSize = cellSize < 1 ? 1 : (cellSize > 3 ? 3 : cellSize);

            int curVer = System.Threading.Volatile.Read(ref _gridMutationVersion);
            if (_cachedGridVersion != curVer || _exactPathCache.Count >= MaxExactPathCacheEntries)
            {
                _exactPathCache.Clear();
                _cachedGridVersion = curVer;
            }

            EnsureGridAccessorBound();
            var grids = _fastGetGrids?.Invoke();
            req.Path = ResolveClusteredPathWithFallback(safeCellSize, grids, p1, p2, mask, nearPath, maxNodes, curVer, samplePerf);

            req.Status = DXWorldGrid.PathFindingRequest.TStatus.Computed;
            onPathFound?.Invoke(req);
            req.Status = DXWorldGrid.PathFindingRequest.TStatus.Finished;

            if (isMovable)
            {
                if (req.Path == null)
                    CMovableImmediatePathConsumePatch.ClearPendingRequestIfMatches(userData, req);
                else
                    CMovableImmediatePathConsumePatch.ConsumePendingPathForDeferred(userData);
            }

            if (samplePerf)
            {
                System.Threading.Interlocked.Add(ref DeterministicSandboxPatches.DiagTickPathfindTicks, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
                System.Threading.Interlocked.Increment(ref DeterministicSandboxPatches.DiagTickPathfindCalls);
            }
        }

        private static void RunSyncPathfinding(
            out DXWorldGrid.PathFindingRequest pfr,
            int cellSize,
            Point p1,
            Point p2,
            uint mask,
            bool nearPath,
            DXWorldGrid.PathFindingRequest.OnPathFoundDelegate onPathFound,
            object userData,
            int? maxNodes)
        {
            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive;
            long t0 = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            int safeCellSize = cellSize < 1 ? 1 : (cellSize > 3 ? 3 : cellSize);
            var req = new DXWorldGrid.PathFindingRequest(safeCellSize, p1, p2, mask, nearPath, onPathFound, userData, maxNodes, false);
            pfr = req;

            // Mirror CMovable.#=ziMavkfK9ZJji before invoking onPathFound so #=zxg3EOEU9RJ22's
            // reference check (`request == #=ziMavkfK9ZJji`) passes even if Harmony stages `out pfr`.
            if (userData != null)
            {
                if (_movableRequestField == null)
                    _movableRequestField = AccessTools.Field(userData.GetType(), ObfuscatedSymbols.Field_CMovable_PendingPathRequest);
                _movableRequestField?.SetValue(userData, req);
            }

            bool isCosmeticLocal = userData is DXComponent uComp
                && uComp.Entity != null
                && (uComp.Entity.ID & 0x8000000000000000UL) != 0UL;
            if (isCosmeticLocal)
            {
                if (p1.DistanceMaxAxis(p2) > 28)
                {
                    req.Path = null;
                    req.Status = DXWorldGrid.PathFindingRequest.TStatus.Computed;
                    onPathFound?.Invoke(req);
                    req.Status = DXWorldGrid.PathFindingRequest.TStatus.Finished;
                    pfr = null;
                    return;
                }

                int cosmeticMax = (!maxNodes.HasValue || maxNodes.Value > 256) ? 256 : maxNodes.Value;
                req.Status = DXWorldGrid.PathFindingRequest.TStatus.Computing;
                EnsureGridAccessorBound();
                var cosmeticGrids = _fastGetGrids?.Invoke();
                int cosmeticVer = System.Threading.Volatile.Read(ref _gridMutationVersion);
                req.Path = SolveCosmeticLocalPath(safeCellSize, p1, p2, mask, nearPath, cosmeticMax, cosmeticGrids, cosmeticVer);
                req.Status = DXWorldGrid.PathFindingRequest.TStatus.Computed;
                onPathFound?.Invoke(req);
                req.Status = DXWorldGrid.PathFindingRequest.TStatus.Finished;
                if (req.Path == null)
                    pfr = null;
                return;
            }

            req.Status = DXWorldGrid.PathFindingRequest.TStatus.Computing;
            int curVer = System.Threading.Volatile.Read(ref _gridMutationVersion);
            if (_cachedGridVersion != curVer || (!LockstepClock.IsParallelLogicSubWorker && _exactPathCache.Count >= MaxExactPathCacheEntries))
            {
                _exactPathCache.Clear();
                _cachedGridVersion = curVer;
            }

            EnsureGridAccessorBound();
            var grids = _fastGetGrids?.Invoke();
            req.Path = ResolveClusteredPathWithFallback(safeCellSize, grids, p1, p2, mask, nearPath, maxNodes, curVer, samplePerf);

            req.Status = DXWorldGrid.PathFindingRequest.TStatus.Computed;
            onPathFound?.Invoke(req);
            req.Status = DXWorldGrid.PathFindingRequest.TStatus.Finished;

            // If no path was found, #=zxg3EOEU9RJ22 clears #=ziMavkfK9ZJji; keep `out pfr` null as well.
            if (req.Path == null)
                pfr = null;

            if (samplePerf)
            {
                System.Threading.Interlocked.Add(ref DeterministicSandboxPatches.DiagTickPathfindTicks, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
                System.Threading.Interlocked.Increment(ref DeterministicSandboxPatches.DiagTickPathfindCalls);
            }
        }
    }

    /// <summary>
    /// Immediately consumes synchronous pathfinding results inside CMovable.#=zUPt0E_k= instead
    /// of leaving #=zdzxO_Le$3wwY unapplied until the next IsIAFrameModule(4) tick (+66.7ms).
    /// Mirrors vanilla IsMultiplayer immediate re-entry right after storing #=zdzxO_Le$3wwY.
    /// </summary>
    [HarmonyPatch]
    public static class CMovableImmediatePathConsumePatch
    {
        [ThreadStatic]
        private static bool _inRecursiveConsume;
        private static Type _tMovable;
        private static FieldInfo _fNewPath;
        private static FieldInfo _fTargetPos;
        private static FieldInfo _fPendingReq;
        private static MethodInfo _mUpdatePath;
        private static Func<object, object> _fastGetNewPath;
        private static Func<object, PointF?> _fastGetTargetPos;
        private static Func<object, object> _fastGetPendingReq;
        private static Action<object, object> _fastSetPendingReq;
        private static Action<object, PointF, bool> _fastUpdatePath;
        private static readonly object _compileLock = new object();
        private static volatile bool _compiled;

        public static MethodBase TargetMethod()
        {
            _tMovable = GameBridge.GameAssembly?.GetType("ZX.Components.CMovable");
            if (_tMovable == null) return null;
            _fNewPath = AccessTools.Field(_tMovable, ObfuscatedSymbols.Field_CMovable_PendingPathResult);
            _fTargetPos = AccessTools.Field(_tMovable, ObfuscatedSymbols.Field_CMovable_TargetPosition);
            _fPendingReq = AccessTools.Field(_tMovable, ObfuscatedSymbols.Field_CMovable_PendingPathRequest);
            _mUpdatePath = AccessTools.Method(_tMovable, ObfuscatedSymbols.Method_CMovable_FindPath, new[] { typeof(PointF), typeof(bool) });
            return _mUpdatePath;
        }

        internal static void PrewarmFastDelegates() => EnsureFastDelegates();

        private static void EnsureFastDelegates()
        {
            if (_compiled) return;
            lock (_compileLock)
            {
                if (_compiled) return;
                try
                {
                    if (_tMovable == null)
                        _tMovable = GameBridge.GameAssembly?.GetType("ZX.Components.CMovable");
                    if (_tMovable == null) return;
                    if (_fNewPath == null)
                        _fNewPath = AccessTools.Field(_tMovable, ObfuscatedSymbols.Field_CMovable_PendingPathResult);
                    if (_fTargetPos == null)
                        _fTargetPos = AccessTools.Field(_tMovable, ObfuscatedSymbols.Field_CMovable_TargetPosition);
                    if (_fPendingReq == null)
                        _fPendingReq = AccessTools.Field(_tMovable, ObfuscatedSymbols.Field_CMovable_PendingPathRequest);
                    if (_mUpdatePath == null)
                        _mUpdatePath = AccessTools.Method(_tMovable, ObfuscatedSymbols.Method_CMovable_FindPath, new[] { typeof(PointF), typeof(bool) });
                    if (_fNewPath == null || _mUpdatePath == null) return;

                    var dmGet = new DynamicMethod("TABCoop_GetMovableNewPath", typeof(object), new[] { typeof(object) },
                        typeof(CMovableImmediatePathConsumePatch).Module, skipVisibility: true);
                    var ilG = dmGet.GetILGenerator();
                    ilG.Emit(OpCodes.Ldarg_0);
                    ilG.Emit(OpCodes.Castclass, _tMovable);
                    ilG.Emit(OpCodes.Ldfld, _fNewPath);
                    ilG.Emit(OpCodes.Ret);
                    _fastGetNewPath = (Func<object, object>)dmGet.CreateDelegate(typeof(Func<object, object>));

                    if (_fTargetPos != null)
                    {
                        var dmTgt = new DynamicMethod("TABCoop_GetMovableTargetPos", typeof(PointF?), new[] { typeof(object) },
                            typeof(CMovableImmediatePathConsumePatch).Module, skipVisibility: true);
                        var ilT = dmTgt.GetILGenerator();
                        ilT.Emit(OpCodes.Ldarg_0);
                        ilT.Emit(OpCodes.Castclass, _tMovable);
                        ilT.Emit(OpCodes.Ldfld, _fTargetPos);
                        ilT.Emit(OpCodes.Ret);
                        _fastGetTargetPos = (Func<object, PointF?>)dmTgt.CreateDelegate(typeof(Func<object, PointF?>));
                    }

                    if (_fPendingReq != null)
                    {
                        var dmReqG = new DynamicMethod("TABCoop_GetMovablePendingReq", typeof(object), new[] { typeof(object) },
                            typeof(CMovableImmediatePathConsumePatch).Module, skipVisibility: true);
                        var ilRG = dmReqG.GetILGenerator();
                        ilRG.Emit(OpCodes.Ldarg_0);
                        ilRG.Emit(OpCodes.Castclass, _tMovable);
                        ilRG.Emit(OpCodes.Ldfld, _fPendingReq);
                        ilRG.Emit(OpCodes.Ret);
                        _fastGetPendingReq = (Func<object, object>)dmReqG.CreateDelegate(typeof(Func<object, object>));

                        var dmReqS = new DynamicMethod("TABCoop_SetMovablePendingReq", typeof(void), new[] { typeof(object), typeof(object) },
                            typeof(CMovableImmediatePathConsumePatch).Module, skipVisibility: true);
                        var ilRS = dmReqS.GetILGenerator();
                        ilRS.Emit(OpCodes.Ldarg_0);
                        ilRS.Emit(OpCodes.Castclass, _tMovable);
                        ilRS.Emit(OpCodes.Ldarg_1);
                        ilRS.Emit(OpCodes.Castclass, _fPendingReq.FieldType);
                        ilRS.Emit(OpCodes.Stfld, _fPendingReq);
                        ilRS.Emit(OpCodes.Ret);
                        _fastSetPendingReq = (Action<object, object>)dmReqS.CreateDelegate(typeof(Action<object, object>));
                    }

                    var dmCall = new DynamicMethod("TABCoop_CallMovableUpdatePath", typeof(void),
                        new[] { typeof(object), typeof(PointF), typeof(bool) },
                        typeof(CMovableImmediatePathConsumePatch).Module, skipVisibility: true);
                    var ilC = dmCall.GetILGenerator();
                    ilC.Emit(OpCodes.Ldarg_0);
                    ilC.Emit(OpCodes.Castclass, _tMovable);
                    ilC.Emit(OpCodes.Ldarg_1);
                    ilC.Emit(OpCodes.Ldarg_2);
                    ilC.Emit(OpCodes.Call, _mUpdatePath);
                    ilC.Emit(OpCodes.Ret);
                    _fastUpdatePath = (Action<object, PointF, bool>)dmCall.CreateDelegate(typeof(Action<object, PointF, bool>));
                }
                catch (Exception ex)
                {
                    _fastGetNewPath = null;
                    _fastGetTargetPos = null;
                    _fastGetPendingReq = null;
                    _fastSetPendingReq = null;
                    _fastUpdatePath = null;
                    ModLogger.Warn($"[Perf] CMovableImmediatePathConsume compile failed (using reflection): {ex.Message}");
                }
                finally
                {
                    _compiled = true;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsMovableInstance(object obj)
        {
            if (obj == null) return false;
            EnsureFastDelegates();
            return _tMovable != null && _tMovable.IsInstanceOfType(obj);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsPendingRequestStillActive(object movable, DXWorldGrid.PathFindingRequest req)
        {
            if (movable == null || req == null) return false;
            EnsureFastDelegates();
            object cur = _fastGetPendingReq != null ? _fastGetPendingReq(movable) : _fPendingReq?.GetValue(movable);
            return ReferenceEquals(cur, req);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ClearPendingRequestIfMatches(object movable, DXWorldGrid.PathFindingRequest req)
        {
            if (!IsPendingRequestStillActive(movable, req)) return;
            if (_fastSetPendingReq != null)
                _fastSetPendingReq(movable, null);
            else
                _fPendingReq?.SetValue(movable, null);
        }

        internal static void ConsumePendingPathForDeferred(object movable)
        {
            if (movable == null || _inRecursiveConsume) return;
            EnsureFastDelegates();
            object pending = _fastGetNewPath != null ? _fastGetNewPath(movable) : _fNewPath?.GetValue(movable);
            if (pending == null) return;

            PointF? targetOpt = _fastGetTargetPos != null
                ? _fastGetTargetPos(movable)
                : (_fTargetPos?.GetValue(movable) as PointF?);
            if (!targetOpt.HasValue)
                return;

            _inRecursiveConsume = true;
            try
            {
                // Pass exact TargetPosition.Value so LastDestinyProcessed (#=z9JIKTWpp7Yq$MVAAK977uS0=)
                // stays bit-identical (flag = false) and never triggers spurious re-pathing on the next tick.
                if (_fastUpdatePath != null)
                    _fastUpdatePath(movable, targetOpt.Value, true);
                else
                    _mUpdatePath?.Invoke(movable, new object[] { targetOpt.Value, true });
            }
            finally
            {
                _inRecursiveConsume = false;
            }
        }

        [HarmonyPostfix]
        public static void Postfix(object __instance, PointF __0, bool __1)
        {
            if (!LockstepClock.IsDeterministicModeActive || _inRecursiveConsume || __instance == null)
                return;

            EnsureFastDelegates();
            object pending = _fastGetNewPath != null ? _fastGetNewPath(__instance) : _fNewPath?.GetValue(__instance);
            if (pending == null) return;

            _inRecursiveConsume = true;
            try
            {
                if (_fastUpdatePath != null)
                    _fastUpdatePath(__instance, __0, __1);
                else
                    _mUpdatePath?.Invoke(__instance, new object[] { __0, __1 });
            }
            finally
            {
                _inRecursiveConsume = false;
            }
        }
    }
}
