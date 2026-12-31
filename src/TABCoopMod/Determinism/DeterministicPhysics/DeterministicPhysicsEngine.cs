using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Threading;
using DXVision;

namespace TABCoopMod.Determinism.DeterministicPhysics
{
    /// <summary>
    /// Instantiable, stateless, cross-CPU &amp; thread-count-invariant deterministic 2D fixed-point
    /// collision &amp; spatial-query engine (Q16.16 positions/velocities, Q24 damping/time, Q8 masses).
    ///
    /// Core algorithm: Fused Symmetric 9-Color Checkerboard Split-Impulse LCP
    /// - Alternates color sweeps 0->8 (even iters) and 8->0 (odd iters)
    /// - Within each color, 3x3 cell neighborhoods are strictly pairwise disjoint -> lock-free parallel
    ///   execution with W=1 == W=2 == W=4 bit-exact determinism
    /// - Fixed start-of-step contact normals (convex LCP) -> zero popcorn jitter
    /// - Swept-slide static AABB projection -> strictly zero 1-cell wall tunneling
    /// - Local 0x8000... cosmetic bodies isolated strictly one-way (never disturb synced simulation)
    /// </summary>
    internal sealed unsafe class DeterministicPhysicsEngine : IDisposable
    {
        public const int GridW = 512;
        public const int GridH = 512;
        public const int GridCells = GridW * GridH;

        public const int DefaultIterations = 8;
        public const float DefaultSpecMargin = 0.08f;
        public const float DefaultSlop = 0.02f;
        public const float DefaultBias = 0.78f;
        public const float DefaultOmega = 0.95f;

        private const ulong HandleTagMask = 0xFFFFFFFF00000000UL;
        private const ulong HandleTagValue = 0x4450485900000000UL; // "DPHY"
        private const uint SlotIndexMask = 0x000FFFFFu;            // up to 1,048,575 slots
        private const int GenShift = 20;
        private const uint GenMask = 0xFFFu;                       // 12-bit generation (1..4095)
        private const long MaxBiasStepQ16 = 26214L;                // 0.40 cells/step cap

        internal struct BodySlot
        {
            public bool Alive;
            public ushort Generation;
            public DXBodyType BodyType;
            public DXPhysicalShape Shape;
            public int Px;
            public int Py;
            public int Vx;
            public int Vy;
            public long Fx;
            public long Fy;
            public int AngleDegQ16;
            public int MassQ8;
            public int RadiusQ16;
            public int HalfWQ16;
            public int HalfHQ16;
            public uint CategoryMask;
            public uint CollisionMask;
            public ulong EntityId;
            public ulong CreationSeq;
            public bool IsLocalCosmetic;
            public bool HasCollisionCallback;
            public int GridCell;
            public DXPhysicBody ManagedBody;
            public object UserData;
        }

        private struct StaticGeom
        {
            public int Slot;
            public DXPhysicalShape Shape;
            public int Px;
            public int Py;
            public int RadiusQ16;
            public int MinX;
            public int MinY;
            public int MaxX;
            public int MaxY;
            public int HalfW;
            public int HalfH;
            public int AngleDegQ16;
            public long SinQ16;
            public long CosQ16;
            public uint CategoryMask;
            public uint CollisionMask;
            public ulong EntityId;
        }

        private struct DynContact
        {
            public int A;
            public int B;
            public int Nx;
            public int Ny;
            public int WaQ24;
            public int AllowInward;
            public int TargetSep;
            public int _pad;
        }

        private struct StaticContact
        {
            public int BodyIdx;
            public int Nx;
            public int Ny;
            public int AllowInward;
            public int NegGap;
            public int _pad;
        }

        private sealed class QueryScratch
        {
            public int[] SeenStamp = new int[4096];
            public int Stamp;
            public readonly List<int> HitSlots = new List<int>(64);
            public readonly List<DXEntity> NearestTmp = new List<DXEntity>(32);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int BeginQuery(int minSlotCap)
            {
                if (SeenStamp.Length < minSlotCap)
                    SeenStamp = new int[Math.Max(minSlotCap, SeenStamp.Length * 2)];
                int st = ++Stamp;
                if (st == int.MaxValue)
                {
                    Array.Clear(SeenStamp, 0, SeenStamp.Length);
                    Stamp = 1;
                    st = 1;
                }
                HitSlots.Clear();
                return st;
            }
        }

        [ThreadStatic]
        private static QueryScratch _queryScratch;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static QueryScratch GetQueryScratch()
        {
            var s = _queryScratch;
            if (s == null)
            {
                s = new QueryScratch();
                _queryScratch = s;
            }
            return s;
        }

        private readonly DeterministicPhysicsWorkerPool _pool = new DeterministicPhysicsWorkerPool();

        // Body slot pool (index 0 is reserved/invalid)
        private BodySlot[] _slots = new BodySlot[16384];
        private int _nextSlot = 1;
        private int[] _freeSlots = new int[4096];
        private int _freeCount;
        private ulong _creationSeq;
        private ulong _cosmeticCreationSeq;
        private int _aliveCount;

        // Immutable read-only snapshot published by RebuildDynamicTopologyInternal so lock-free
        // spatial query readers never race with concurrent topology rebuilds or array resizes.
        private sealed class DynTopologySnapshot
        {
            public static readonly DynTopologySnapshot Empty = new DynTopologySnapshot
            {
                DynSlots = Array.Empty<int>(),
                DynCount = 0,
                RectSlots = Array.Empty<int>(),
                RectCount = 0
            };

            public int[] DynSlots;
            public int DynCount;
            public int[] RectSlots;
            public int RectCount;
        }

        // Canonical sorted slot lists (rebuilt lazily when topology changes)
        private readonly object _gridRebuildLock = new object();
        private readonly object _movedOutsideLock = new object();
        private int[] _dynSlots = new int[16384];
        private int _dynCount;
        private int[] _cosmeticSlots = new int[1024];
        private int _cosmeticCount;
        private int[] _dynRectSlots = new int[64];
        private int _dynRectCount;
        private volatile DynTopologySnapshot _dynTopoSnap = DynTopologySnapshot.Empty;
        private volatile bool _dynTopologyDirty = true;

        // Static spatial CSR grid (rebuilt lazily when any static body mutates)
        private StaticGeom[] _statics = new StaticGeom[2048];
        private int _staticCount;
        private readonly int[] _statStart = new int[GridCells + 1];
        private int[] _statIndices = new int[4096];
        private readonly int[] _statCellCounts = new int[GridCells];
        private readonly int[] _statCellCursor = new int[GridCells];
        private volatile bool _staticGridDirty = true;

        // Dynamic 1x1 uniform grid & cell-sorted SoA working buffers (zero per-step allocation)
        private readonly int[] _cellCounts = new int[GridCells];
        private readonly int[] _cellStart = new int[GridCells + 1];
        private readonly int[] _cellCursor = new int[GridCells];
        private int[] _touchedCells = new int[65536];
        private int _touchedCount;
        private readonly int[][] _colorCells = new int[9][];
        private readonly int[] _colorCounts = new int[9];

        // Dynamic query grid cache (retains last step's cell-sorted regular dynamic bodies for RayCast/Query).
        // Mutations between 12Hz Steps (CreateBody, SetPosition cell-cross, SetSize, SetCollisionMask,
        // SetBodyType -> dynamic) record into a deduplicated growable delta overlay so DisposeBody/CreateBody
        // never invalidate the spatial grid or trigger mid-tick 30k Array.Sort rebuilds.
        private volatile bool _dynQueryGridValid;
        private int[] _onMapUngriddedDynSlots = new int[256];
        private int _onMapUngriddedDynCount;
        private int _offMapNearDynCount;
        private int _offMapFarDynCount;
        private int[] _outsideDeltaSlots = new int[1024];
        private int _outsideDeltaCount;
        private int[] _outsideDeltaStamp = new int[4096];
        private int _outsideDeltaEpoch = 1;
        private long _diagTopoRebuildCount;
        private long _diagFallbackFullScanCount;
        private long _diagQueryTicks;
        private long _diagQueryCount;

        // Precomputed per-(color, worker) contact lists built once per Step() before the solver iterations.
        // Eliminates (iters - 1)x redundant ISqrt64, 64-bit divisions, and non-touching neighbor scans.
        private const int ColorWorkerBuckets = 9 * DeterministicPhysicsWorkerPool.MaxWorkers;
        private readonly DynContact[][] _colDynContacts = new DynContact[ColorWorkerBuckets][];
        private readonly int[] _colDynCounts = new int[ColorWorkerBuckets];
        private readonly StaticContact[][] _colStatContacts = new StaticContact[ColorWorkerBuckets][];
        private readonly int[] _colStatCounts = new int[ColorWorkerBuckets];
        private readonly int[] _colorHasWork = new int[9];

        // Per-step SoA scratch buffers (grown on demand to match _dynCount)
        private int _soaCap;
        private int[] _bodyCell = Array.Empty<int>();
        private int[] _sortedToSlot = Array.Empty<int>();
        private int[] _largeSlots = Array.Empty<int>();
        private int _largeCount;
        private int _regularCount;

        private ulong[] _sId = Array.Empty<ulong>();
        private int[] _sPx = Array.Empty<int>();
        private int[] _sPy = Array.Empty<int>();
        private int[] _sVx = Array.Empty<int>();
        private int[] _sVy = Array.Empty<int>();
        private int[] _sBx = Array.Empty<int>();
        private int[] _sBy = Array.Empty<int>();
        private int[] _sRad = Array.Empty<int>();
        private int[] _sMass = Array.Empty<int>();
        private uint[] _sCat = Array.Empty<uint>();
        private uint[] _sCol = Array.Empty<uint>();
        private int[] _largeBx = new int[256];
        private int[] _largeBy = new int[256];

        // Tunable solver parameters (all deterministic Q16.16)
        public int Iterations { get; set; } = DefaultIterations;
        public int ConfiguredWorkers { get; set; } = DeterministicPhysicsWorkerPool.MaxWorkers;
        public bool UseWallSupport { get; set; } = true;

        private long _specMarginQ16 = FixedMath.FloatToQ16(DefaultSpecMargin);
        private long _slopQ16 = FixedMath.FloatToQ16(DefaultSlop);
        private long _biasQ16 = FixedMath.FloatToQ16(DefaultBias);
        private long _omegaQ16 = FixedMath.FloatToQ16(DefaultOmega);

        public void SetTuning(int iterations, float specMargin, float slop, float bias, float omega, bool wallSupport)
        {
            Iterations = Math.Max(1, Math.Min(32, iterations));
            _specMarginQ16 = Math.Max(0L, FixedMath.FloatToQ16(specMargin));
            _slopQ16 = Math.Max(0L, FixedMath.FloatToQ16(slop));
            _biasQ16 = Math.Max(0L, FixedMath.FloatToQ16(bias));
            _omegaQ16 = Math.Max(FixedMath.One / 4, Math.Min(FixedMath.One * 2, FixedMath.FloatToQ16(omega)));
            UseWallSupport = wallSupport;
        }

        // Diagnostics from last step
        public double LastStepMs { get; private set; }
        public double LastGridMs { get; private set; }
        public double LastSolveMs { get; private set; }
        public int LastActiveDynamicCount { get; private set; }
        public int LastStaticCount => _staticCount;
        public int AliveBodyCount => _aliveCount;
        public long DiagTopoRebuildCount => Volatile.Read(ref _diagTopoRebuildCount);
        public long DiagFallbackFullScanCount => Volatile.Read(ref _diagFallbackFullScanCount);
        public long DiagQueryCount => Volatile.Read(ref _diagQueryCount);
        public double DiagQueryMs => Volatile.Read(ref _diagQueryTicks) * (1000.0 / Stopwatch.Frequency);
        public int LastOutsideDeltaCount => Volatile.Read(ref _outsideDeltaCount);
        public bool IsDynamicQueryGridValid => _dynQueryGridValid;

        public void ResetQueryDiagnostics()
        {
            Volatile.Write(ref _diagTopoRebuildCount, 0L);
            Volatile.Write(ref _diagFallbackFullScanCount, 0L);
            Volatile.Write(ref _diagQueryTicks, 0L);
            Volatile.Write(ref _diagQueryCount, 0L);
        }

        public DeterministicPhysicsEngine()
        {
            for (int c = 0; c < 9; c++)
                _colorCells[c] = new int[GridCells / 9 + 1024];
            for (int b = 0; b < ColorWorkerBuckets; b++)
            {
                _colDynContacts[b] = new DynContact[256];
                _colStatContacts[b] = new StaticContact[64];
            }
            EnsureSoaCapacity(2048);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsSyntheticHandle(IntPtr handle)
        {
            ulong raw = unchecked((ulong)handle.ToInt64());
            return (raw & HandleTagMask) == HandleTagValue && (raw & 0xFFFFFFFFUL) != 0xFFFFFFFFUL && (raw & SlotIndexMask) != 0u;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static IntPtr MakeHandle(int slot, ushort gen)
        {
            ulong raw = HandleTagValue | (((ulong)(gen & GenMask)) << GenShift) | ((uint)slot & SlotIndexMask);
            return new IntPtr(unchecked((long)raw));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryResolveSlot(IntPtr handle, out int slot)
        {
            ulong raw = unchecked((ulong)handle.ToInt64());
            if ((raw & HandleTagMask) != HandleTagValue)
            {
                slot = 0;
                return false;
            }
            int idx = (int)(raw & SlotIndexMask);
            ushort gen = (ushort)((raw >> GenShift) & GenMask);
            if (idx <= 0 || idx >= _nextSlot)
            {
                slot = 0;
                return false;
            }
            ref BodySlot s = ref _slots[idx];
            if (!s.Alive || s.Generation != gen)
            {
                slot = 0;
                return false;
            }
            slot = idx;
            return true;
        }

        public void Clear()
        {
            Array.Clear(_slots, 0, _nextSlot);
            _nextSlot = 1;
            _freeCount = 0;
            _creationSeq = 0;
            _cosmeticCreationSeq = 0;
            _aliveCount = 0;
            _dynCount = 0;
            _cosmeticCount = 0;
            _dynRectCount = 0;
            _staticCount = 0;
            _regularCount = 0;
            _largeCount = 0;
            _dynTopologyDirty = true;
            _staticGridDirty = true;
            _dynQueryGridValid = false;
            _dynTopoSnap = DynTopologySnapshot.Empty;
            _onMapUngriddedDynCount = 0;
            _offMapNearDynCount = 0;
            _offMapFarDynCount = 0;
            ResetOutsideDeltaTracker();
            Volatile.Write(ref _diagTopoRebuildCount, 0L);
            Volatile.Write(ref _diagFallbackFullScanCount, 0L);
            Volatile.Write(ref _diagQueryTicks, 0L);
            Volatile.Write(ref _diagQueryCount, 0L);
            ClearTouchedDynamicCells();
            _pool.Park();
        }

        private void ResetOutsideDeltaTracker()
        {
            Volatile.Write(ref _outsideDeltaCount, 0);
            int nextEpoch = _outsideDeltaEpoch + 1;
            if (nextEpoch <= 0)
            {
                Array.Clear(_outsideDeltaStamp, 0, _outsideDeltaStamp.Length);
                nextEpoch = 1;
            }
            Volatile.Write(ref _outsideDeltaEpoch, nextEpoch);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MarkDynamicOutsideStep(int slotIdx)
        {
            if (!_dynQueryGridValid) return;
            int ep = Volatile.Read(ref _outsideDeltaEpoch);
            int[] st = Volatile.Read(ref _outsideDeltaStamp);
            if ((uint)slotIdx < (uint)st.Length && Volatile.Read(ref st[slotIdx]) == ep)
                return;

            lock (_movedOutsideLock)
            {
                if (!_dynQueryGridValid) return;
                ep = _outsideDeltaEpoch;
                if (slotIdx >= _outsideDeltaStamp.Length)
                {
                    int newLen = _outsideDeltaStamp.Length;
                    while (newLen <= slotIdx) newLen *= 2;
                    var grown = new int[newLen];
                    Array.Copy(_outsideDeltaStamp, grown, _outsideDeltaStamp.Length);
                    Volatile.Write(ref _outsideDeltaStamp, grown);
                }
                if (_outsideDeltaStamp[slotIdx] == ep)
                    return;
                Volatile.Write(ref _outsideDeltaStamp[slotIdx], ep);

                int cnt = _outsideDeltaCount;
                if (cnt >= _outsideDeltaSlots.Length)
                {
                    var grown = new int[_outsideDeltaSlots.Length * 2];
                    Array.Copy(_outsideDeltaSlots, grown, cnt);
                    Volatile.Write(ref _outsideDeltaSlots, grown);
                }
                _outsideDeltaSlots[cnt] = slotIdx;
                Volatile.Write(ref _outsideDeltaCount, cnt + 1);
            }
        }

        public IntPtr CreateBody(
            DXPhysicalShape shape,
            float mass,
            float x,
            float y,
            float radiusOrW,
            float heightOrZero,
            DXBodyType bodyType,
            DXPhysicBody managedBody,
            object userData)
        {
            int idx;
            if (_freeCount > 0)
            {
                idx = _freeSlots[--_freeCount];
            }
            else
            {
                idx = _nextSlot++;
                if (idx >= _slots.Length)
                    Array.Resize(ref _slots, _slots.Length * 2);
            }

            ref BodySlot s = ref _slots[idx];
            ushort nextGen = (ushort)((s.Generation + 1) & GenMask);
            if (nextGen == 0) nextGen = 1;

            DXEntity ent = managedBody?.GameEntity ?? (userData as DXEntity);
            ulong entId = ent != null ? ent.ID : 0UL;

            s.Alive = true;
            s.Generation = nextGen;
            s.BodyType = bodyType;
            s.Shape = shape;
            s.Px = FixedMath.FloatToQ16(x);
            s.Py = FixedMath.FloatToQ16(y);
            s.Vx = 0;
            s.Vy = 0;
            s.Fx = 0;
            s.Fy = 0;
            s.AngleDegQ16 = 0;
            s.MassQ8 = FixedMath.MassToQ8(mass);
            if (shape == DXPhysicalShape.Rectangle)
            {
                float w = Math.Abs(radiusOrW);
                float h = Math.Abs(heightOrZero);
                s.HalfWQ16 = Math.Max(1, FixedMath.FloatToQ16(w * 0.5f));
                s.HalfHQ16 = Math.Max(1, FixedMath.FloatToQ16(h * 0.5f));
                s.RadiusQ16 = (int)FixedMath.ISqrt64((ulong)((long)s.HalfWQ16 * s.HalfWQ16 + (long)s.HalfHQ16 * s.HalfHQ16));
            }
            else
            {
                s.RadiusQ16 = Math.Max(1, FixedMath.FloatToQ16(Math.Abs(radiusOrW)));
                s.HalfWQ16 = s.RadiusQ16;
                s.HalfHQ16 = s.RadiusQ16;
            }
            s.CategoryMask = uint.MaxValue;
            s.CollisionMask = uint.MaxValue;
            s.EntityId = entId;
            bool isCosmetic = (entId & 0x8000000000000000UL) != 0UL;
            s.IsLocalCosmetic = isCosmetic;
            // Isolate local camera-throttled 0x8000... cosmetic bodies from synced _creationSeq
            // so shared-ID tie-breaking (e.g. Gate sub-bodies, terrain rects) never diverges across viewports.
            s.CreationSeq = isCosmetic
                ? (0x8000000000000000UL | (++_cosmeticCreationSeq))
                : (++_creationSeq);
            s.HasCollisionCallback = ent != null && ent.BodyCollisionCallbackActive;
            s.GridCell = -1;
            s.ManagedBody = managedBody;
            s.UserData = userData;

            _aliveCount++;
            if (bodyType == DXBodyType.Static)
            {
                _staticGridDirty = true;
            }
            else
            {
                _dynTopologyDirty = true;
                if (!s.IsLocalCosmetic && _dynQueryGridValid)
                    MarkDynamicOutsideStep(idx);
            }

            return MakeHandle(idx, nextGen);
        }

        public void DisposeBody(IntPtr handle)
        {
            if (!TryResolveSlot(handle, out int idx))
                return;

            ref BodySlot s = ref _slots[idx];
            bool wasStatic = s.BodyType == DXBodyType.Static;
            ushort gen = s.Generation;
            s = default;
            s.Generation = gen; // preserve generation so stale handles never alias

            if (_freeCount >= _freeSlots.Length)
                Array.Resize(ref _freeSlots, _freeSlots.Length * 2);
            _freeSlots[_freeCount++] = idx;
            if (_aliveCount > 0) _aliveCount--;

            if (wasStatic)
                _staticGridDirty = true;
            else
                _dynTopologyDirty = true;
        }

        public bool HasShape(IntPtr handle)
        {
            return TryResolveSlot(handle, out int idx) && _slots[idx].Shape != DXPhysicalShape.None;
        }

        public PointF GetPosition(IntPtr handle)
        {
            if (!TryResolveSlot(handle, out int idx)) return PointF.Empty;
            ref BodySlot s = ref _slots[idx];
            return new PointF(FixedMath.Q16ToFloat(s.Px), FixedMath.Q16ToFloat(s.Py));
        }

        public void SetPosition(IntPtr handle, float x, float y)
        {
            if (!TryResolveSlot(handle, out int idx)) return;
            ref BodySlot s = ref _slots[idx];
            int qx = FixedMath.FloatToQ16(x);
            int qy = FixedMath.FloatToQ16(y);
            if (s.Px != qx || s.Py != qy)
            {
                s.Px = qx;
                s.Py = qy;
                if (s.BodyType == DXBodyType.Static)
                {
                    _staticGridDirty = true;
                }
                else if (_dynQueryGridValid)
                {
                    // Compare against the actual Step()-indexed cell (s.GridCell) rather than pre-call Px/Py
                    // so bodies shifted during Step() Phase 4 cannot silently move >1 cell away from their grid bucket.
                    int newCx = qx >> FixedMath.Shift;
                    int newCy = qy >> FixedMath.Shift;
                    int clampedCx = newCx < 0 ? 0 : (newCx >= GridW ? GridW - 1 : newCx);
                    int clampedCy = newCy < 0 ? 0 : (newCy >= GridH ? GridH - 1 : newCy);
                    int newCid = (clampedCy << 9) | clampedCx;
                    if (s.GridCell != newCid || newCx < 0 || newCx >= GridW || newCy < 0 || newCy >= GridH)
                        MarkDynamicOutsideStep(idx);
                }
            }
        }

        public PointF GetVelocity(IntPtr handle)
        {
            if (!TryResolveSlot(handle, out int idx)) return PointF.Empty;
            ref BodySlot s = ref _slots[idx];
            return new PointF(FixedMath.Q16ToFloat(s.Vx), FixedMath.Q16ToFloat(s.Vy));
        }

        // Read-only empirical ULP crossing profiler (active only when TABCOOP_PROBE_ULP_CROSS=1).
        private int _ulpProbeStepCounter;
        private long _ulpVelCalls, _ulpVelNz, _ulpVelCrossQ16, _ulpVelCross256;
        private long _ulpSetForceCalls, _ulpAddForceCalls, _ulpImpulseCalls, _ulpWfdCalls;
        private readonly long[] _ulpForceBucketNz = new long[5];
        private readonly long[] _ulpForceBucketCross = new long[5]; // counts +1 ULP and -1 ULP crossings (divide by 2*Nz for 1-ULP prob)

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float StepFloatUlp(float val, int delta)
        {
            int bits = *(int*)&val;
            int exp = (bits >> 23) & 0xFF;
            if (exp == 0 || exp == 0xFF) return val;
            int nextBits = bits + delta;
            int nextExp = (nextBits >> 23) & 0xFF;
            if (nextExp == 0 || nextExp == 0xFF) return val;
            return *(float*)&nextBits;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int QuantizeVel256(float value)
        {
            int q = FixedMath.FloatToVelocityQ16(value);
            return q >= 0 ? ((q + 128) & ~255) : -(((-q) + 128) & ~255);
        }

        private void RecordUlpVelProbe(float vx, float vy)
        {
            Interlocked.Increment(ref _ulpVelCalls);
            ProbeVelScalar(vx);
            ProbeVelScalar(vy);
        }

        private void ProbeVelScalar(float v)
        {
            if (v == 0f || float.IsNaN(v) || float.IsInfinity(v)) return;
            Interlocked.Increment(ref _ulpVelNz);
            int q0 = FixedMath.FloatToVelocityQ16(v);
            float vp = StepFloatUlp(v, 1);
            float vm = StepFloatUlp(v, -1);
            int c16 = (FixedMath.FloatToVelocityQ16(vp) != q0 ? 1 : 0) + (FixedMath.FloatToVelocityQ16(vm) != q0 ? 1 : 0);
            if (c16 != 0) Interlocked.Add(ref _ulpVelCrossQ16, c16);
            int q256 = QuantizeVel256(v);
            int c256 = (QuantizeVel256(vp) != q256 ? 1 : 0) + (QuantizeVel256(vm) != q256 ? 1 : 0);
            if (c256 != 0) Interlocked.Add(ref _ulpVelCross256, c256);
        }

        private void RecordUlpForceProbe(int kind, float fx, float fy)
        {
            switch (kind)
            {
                case 0: Interlocked.Increment(ref _ulpSetForceCalls); break;
                case 1: Interlocked.Increment(ref _ulpAddForceCalls); break;
                case 2: Interlocked.Increment(ref _ulpImpulseCalls); break;
                default: Interlocked.Increment(ref _ulpWfdCalls); break;
            }
            ProbeForceScalar(fx);
            ProbeForceScalar(fy);
        }

        private void ProbeForceScalar(float v)
        {
            if (v == 0f || float.IsNaN(v) || float.IsInfinity(v)) return;
            float av = Math.Abs(v);
            int b = av < 16f ? 0 : (av < 128f ? 1 : (av < 1024f ? 2 : (av < 4096f ? 3 : 4)));
            Interlocked.Increment(ref _ulpForceBucketNz[b]);
            long q0 = FixedMath.FloatToForceQ16(v);
            int c = (FixedMath.FloatToForceQ16(StepFloatUlp(v, 1)) != q0 ? 1 : 0)
                  + (FixedMath.FloatToForceQ16(StepFloatUlp(v, -1)) != q0 ? 1 : 0);
            if (c != 0) Interlocked.Add(ref _ulpForceBucketCross[b], c);
        }

        private void MaybeLogUlpCrossProbe()
        {
            if (!Testing.TestHarnessConfig.ProbeUlpCross) return;
            if ((++_ulpProbeStepCounter % 60) != 0) return;
            long fNz = 0, fCross = 0;
            for (int b = 0; b < 5; b++)
            {
                fNz += Volatile.Read(ref _ulpForceBucketNz[b]);
                fCross += Volatile.Read(ref _ulpForceBucketCross[b]);
            }
            long vCalls = Volatile.Read(ref _ulpVelCalls);
            long vNz = Volatile.Read(ref _ulpVelNz);
            long vC16 = Volatile.Read(ref _ulpVelCrossQ16);
            long vC256 = Volatile.Read(ref _ulpVelCross256);
            double fRate = fNz > 0 ? (100.0 * fCross / (2.0 * fNz)) : 0.0;
            double v16Rate = vNz > 0 ? (100.0 * vC16 / (2.0 * vNz)) : 0.0;
            double v256Rate = vNz > 0 ? (100.0 * vC256 / (2.0 * vNz)) : 0.0;
            string[] bn = { "<16", "16..128", "128..1k", "1k..4k", ">=4k" };
            var sb = new System.Text.StringBuilder(256);
            for (int b = 0; b < 5; b++)
            {
                long bnNz = Volatile.Read(ref _ulpForceBucketNz[b]);
                long bnC = Volatile.Read(ref _ulpForceBucketCross[b]);
                double bp = bnNz > 0 ? (100.0 * bnC / (2.0 * bnNz)) : 0.0;
                if (b > 0) sb.Append(' ');
                sb.Append(bn[b]).Append('=').Append(bnNz).Append('/').Append(bnC).Append('(').Append(bp.ToString("F4")).Append("%)");
            }
            Core.ModLogger.Info($"[UlpCrossProbe] step={_ulpProbeStepCounter} velCalls={vCalls}(nz={vNz}, q16Cross={vC16}[{v16Rate:F4}%], q256Cross={vC256}[{v256Rate:F4}%]) | forceCalls(set={Volatile.Read(ref _ulpSetForceCalls)},add={Volatile.Read(ref _ulpAddForceCalls)},imp={Volatile.Read(ref _ulpImpulseCalls)},wfd={Volatile.Read(ref _ulpWfdCalls)}) nz={fNz} cross2x={fCross}({fRate:F5}%) | buckets: {sb}");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float ApplyHeteroLogicUlpProbe(float val, ulong entityId, uint salt)
        {
            int maxUlp = Testing.TestHarnessConfig.HeteroLogicUlp;
            if (maxUlp <= 0 || val == 0f || float.IsNaN(val) || float.IsInfinity(val))
                return val;
            int tick = DXGame.Current != null ? DXGame.Current.IAIterationInt : 0;
            ulong h = (entityId * 0x9E3779B97F4A7C15UL) ^ ((ulong)(uint)tick * 0xBF58476D1CE4E5B9UL) ^ (salt * 0x94D049BB133111EBUL);
            h ^= h >> 30;
            h *= 0xBF58476D1CE4E5B9UL;
            h ^= h >> 27;
            int mag = 1 + (int)((uint)h % (uint)maxUlp);
            int delta = ((h & 0x100UL) != 0UL) ? mag : -mag;
            int bits = *(int*)&val;
            int exp = (bits >> 23) & 0xFF;
            if (exp == 0 || exp == 0xFF) return val;
            int nextBits = bits + delta;
            int nextExp = (nextBits >> 23) & 0xFF;
            if (nextExp == 0 || nextExp == 0xFF) return val;
            return *(float*)&nextBits;
        }

        public void SetVelocity(IntPtr handle, float vx, float vy)
        {
            if (!TryResolveSlot(handle, out int idx)) return;
            ref BodySlot s = ref _slots[idx];
            if (Testing.TestHarnessConfig.ProbeUlpCross && !s.IsLocalCosmetic)
                RecordUlpVelProbe(vx, vy);
            if (Testing.TestHarnessConfig.HeteroLogicUlp > 0)
            {
                vx = ApplyHeteroLogicUlpProbe(vx, s.EntityId, 0x11u);
                vy = ApplyHeteroLogicUlpProbe(vy, s.EntityId, 0x12u);
            }
            s.Vx = FixedMath.FloatToVelocityQ16(vx);
            s.Vy = FixedMath.FloatToVelocityQ16(vy);
        }

        public bool TryGetPosVel(IntPtr handle, out PointF pos, out PointF vel)
        {
            if (!TryResolveSlot(handle, out int idx))
            {
                pos = PointF.Empty;
                vel = PointF.Empty;
                return false;
            }
            ref BodySlot s = ref _slots[idx];
            pos = new PointF(FixedMath.Q16ToFloat(s.Px), FixedMath.Q16ToFloat(s.Py));
            vel = new PointF(FixedMath.Q16ToFloat(s.Vx), FixedMath.Q16ToFloat(s.Vy));
            return true;
        }

        public PointF GetForce(IntPtr handle)
        {
            if (!TryResolveSlot(handle, out int idx)) return PointF.Empty;
            ref BodySlot s = ref _slots[idx];
            return new PointF(FixedMath.Q16ToFloat(s.Fx), FixedMath.Q16ToFloat(s.Fy));
        }

        public void SetForce(IntPtr handle, float fx, float fy)
        {
            if (!TryResolveSlot(handle, out int idx)) return;
            ref BodySlot s = ref _slots[idx];
            if (Testing.TestHarnessConfig.ProbeUlpCross && !s.IsLocalCosmetic)
                RecordUlpForceProbe(0, fx, fy);
            if (Testing.TestHarnessConfig.HeteroLogicUlp > 0)
            {
                fx = ApplyHeteroLogicUlpProbe(fx, s.EntityId, 0x21u);
                fy = ApplyHeteroLogicUlpProbe(fy, s.EntityId, 0x22u);
            }
            s.Fx = FixedMath.FloatToForceQ16(fx);
            s.Fy = FixedMath.FloatToForceQ16(fy);
        }

        public void AddForce(IntPtr handle, float fx, float fy)
        {
            if (!TryResolveSlot(handle, out int idx)) return;
            ref BodySlot s = ref _slots[idx];
            if (Testing.TestHarnessConfig.ProbeUlpCross && !s.IsLocalCosmetic)
                RecordUlpForceProbe(1, fx, fy);
            if (Testing.TestHarnessConfig.HeteroLogicUlp > 0)
            {
                fx = ApplyHeteroLogicUlpProbe(fx, s.EntityId, 0x31u);
                fy = ApplyHeteroLogicUlpProbe(fy, s.EntityId, 0x32u);
            }
            s.Fx += FixedMath.FloatToForceQ16(fx);
            s.Fy += FixedMath.FloatToForceQ16(fy);
        }

        public void ApplyImpulse(IntPtr handle, float ix, float iy)
        {
            if (!TryResolveSlot(handle, out int idx)) return;
            ref BodySlot s = ref _slots[idx];
            if (s.BodyType != DXBodyType.Dynamic) return;
            if (Testing.TestHarnessConfig.ProbeUlpCross && !s.IsLocalCosmetic)
                RecordUlpForceProbe(2, ix, iy);
            if (Testing.TestHarnessConfig.HeteroLogicUlp > 0)
            {
                ix = ApplyHeteroLogicUlpProbe(ix, s.EntityId, 0x41u);
                iy = ApplyHeteroLogicUlpProbe(iy, s.EntityId, 0x42u);
            }
            long qix = FixedMath.FloatToForceQ16(ix);
            long qiy = FixedMath.FloatToForceQ16(iy);
            long dvx = (qix << 8) / s.MassQ8;
            long dvy = (qiy << 8) / s.MassQ8;
            s.Vx = ClampVelocityQ16(s.Vx + dvx);
            s.Vy = ClampVelocityQ16(s.Vy + dvy);
        }

        // Lock-free per-body accessors used by parallel physFor1 workers and dormancy checks.
        // Safe to invoke concurrently across disjoint body handles because each handle resolves
        // to a unique BodySlot index without resizing _slots.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsBodyAtRestZeroVelAndForce(IntPtr handle)
        {
            if (!TryResolveSlot(handle, out int idx)) return false;
            ref BodySlot s = ref _slots[idx];
            return s.Vx == 0 && s.Vy == 0 && s.Fx == 0L && s.Fy == 0L;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryReadVelFast(IntPtr handle, out PointF vel)
        {
            if (!TryResolveSlot(handle, out int idx))
            {
                vel = PointF.Empty;
                return false;
            }
            ref BodySlot s = ref _slots[idx];
            vel = new PointF(FixedMath.Q16ToFloat(s.Vx), FixedMath.Q16ToFloat(s.Vy));
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryReadVelQ16(IntPtr handle, out int vxQ16, out int vyQ16)
        {
            if (!TryResolveSlot(handle, out int idx))
            {
                vxQ16 = 0;
                vyQ16 = 0;
                return false;
            }
            ref BodySlot s = ref _slots[idx];
            vxQ16 = s.Vx;
            vyQ16 = s.Vy;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryReadStateForPhys1(IntPtr handle, out PointF vel, out float mass, out PointF force)
        {
            if (!TryResolveSlot(handle, out int idx))
            {
                vel = PointF.Empty;
                mass = 1f;
                force = PointF.Empty;
                return false;
            }
            ref BodySlot s = ref _slots[idx];
            vel = new PointF(FixedMath.Q16ToFloat(s.Vx), FixedMath.Q16ToFloat(s.Vy));
            mass = FixedMath.Q8ToMass(s.MassQ8);
            force = new PointF(FixedMath.Q16ToFloat(s.Fx), FixedMath.Q16ToFloat(s.Fy));
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryReadStateForPhys1Q16(IntPtr handle, out int vxQ16, out int vyQ16, out int massQ8, out long fxQ16, out long fyQ16)
        {
            if (!TryResolveSlot(handle, out int idx))
            {
                vxQ16 = 0;
                vyQ16 = 0;
                massQ8 = 256;
                fxQ16 = 0L;
                fyQ16 = 0L;
                return false;
            }
            ref BodySlot s = ref _slots[idx];
            vxQ16 = s.Vx;
            vyQ16 = s.Vy;
            massQ8 = s.MassQ8;
            fxQ16 = s.Fx;
            fyQ16 = s.Fy;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool WriteForceDirect(IntPtr handle, PointF force)
        {
            if (!TryResolveSlot(handle, out int idx)) return false;
            ref BodySlot s = ref _slots[idx];
            float fx = force.X, fy = force.Y;
            if (Testing.TestHarnessConfig.ProbeUlpCross && !s.IsLocalCosmetic)
                RecordUlpForceProbe(3, fx, fy);
            if (Testing.TestHarnessConfig.HeteroLogicUlp > 0)
            {
                fx = ApplyHeteroLogicUlpProbe(fx, s.EntityId, 0x51u);
                fy = ApplyHeteroLogicUlpProbe(fy, s.EntityId, 0x52u);
            }
            s.Fx = FixedMath.FloatToForceQ16(fx);
            s.Fy = FixedMath.FloatToForceQ16(fy);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool WriteForceDirectQ16(IntPtr handle, long fxQ16, long fyQ16)
        {
            if (!TryResolveSlot(handle, out int idx)) return false;
            const long limit = 100000000000000L;
            if (fxQ16 > limit) fxQ16 = limit; else if (fxQ16 < -limit) fxQ16 = -limit;
            if (fyQ16 > limit) fyQ16 = limit; else if (fyQ16 < -limit) fyQ16 = -limit;
            ref BodySlot s = ref _slots[idx];
            s.Fx = fxQ16;
            s.Fy = fyQ16;
            return true;
        }

        public float GetAngleDegrees(IntPtr handle)
        {
            if (!TryResolveSlot(handle, out int idx)) return 0f;
            return FixedMath.Q16ToFloat(_slots[idx].AngleDegQ16);
        }

        public void SetAngleDegrees(IntPtr handle, float deg)
        {
            if (!TryResolveSlot(handle, out int idx)) return;
            ref BodySlot s = ref _slots[idx];
            int q = FixedMath.FloatToQ16(deg);
            if (s.AngleDegQ16 != q)
            {
                s.AngleDegQ16 = q;
                if (s.BodyType == DXBodyType.Static)
                    _staticGridDirty = true;
            }
        }

        public float GetMass(IntPtr handle)
        {
            if (!TryResolveSlot(handle, out int idx)) return 1f;
            return FixedMath.Q8ToMass(_slots[idx].MassQ8);
        }

        public void SetMass(IntPtr handle, float mass)
        {
            if (!TryResolveSlot(handle, out int idx)) return;
            _slots[idx].MassQ8 = FixedMath.MassToQ8(mass);
        }

        public DXBodyType GetBodyType(IntPtr handle)
        {
            if (!TryResolveSlot(handle, out int idx)) return DXBodyType.None;
            return _slots[idx].BodyType;
        }

        public void SetBodyType(IntPtr handle, DXBodyType type)
        {
            if (!TryResolveSlot(handle, out int idx)) return;
            ref BodySlot s = ref _slots[idx];
            if (s.BodyType != type)
            {
                if (s.BodyType == DXBodyType.Static || type == DXBodyType.Static)
                    _staticGridDirty = true;
                s.BodyType = type;
                _dynTopologyDirty = true;
                if ((type == DXBodyType.Dynamic || type == DXBodyType.Kinematic) && !s.IsLocalCosmetic && _dynQueryGridValid)
                    MarkDynamicOutsideStep(idx);
            }
        }

        public SizeF GetSize(IntPtr handle)
        {
            if (!TryResolveSlot(handle, out int idx)) return SizeF.Empty;
            ref BodySlot s = ref _slots[idx];
            if (s.Shape == DXPhysicalShape.Rectangle)
            {
                // Matches DXPhysicsNative.Body_GetSize convention: negative Height for rectangles
                // (required by Physics1uGrid.TryComputePaddedBounds!)
                return new SizeF(FixedMath.Q16ToFloat(s.HalfWQ16 * 2), -FixedMath.Q16ToFloat(s.HalfHQ16 * 2));
            }
            float d = FixedMath.Q16ToFloat(s.RadiusQ16 * 2);
            return new SizeF(d, d);
        }

        public void SetSize(IntPtr handle, float width, float height)
        {
            if (!TryResolveSlot(handle, out int idx)) return;
            ref BodySlot s = ref _slots[idx];
            if (s.Shape == DXPhysicalShape.Rectangle)
            {
                s.HalfWQ16 = Math.Max(1, FixedMath.FloatToQ16(Math.Abs(width) * 0.5f));
                s.HalfHQ16 = Math.Max(1, FixedMath.FloatToQ16(Math.Abs(height) * 0.5f));
                s.RadiusQ16 = (int)FixedMath.ISqrt64((ulong)((long)s.HalfWQ16 * s.HalfWQ16 + (long)s.HalfHQ16 * s.HalfHQ16));
            }
            else
            {
                s.RadiusQ16 = Math.Max(1, FixedMath.FloatToQ16(Math.Abs(width) * 0.5f));
                s.HalfWQ16 = s.RadiusQ16;
                s.HalfHQ16 = s.RadiusQ16;
            }
            if (s.BodyType == DXBodyType.Static)
                _staticGridDirty = true;
            else if (_dynQueryGridValid)
                MarkDynamicOutsideStep(idx);
        }

        public uint GetCategoryMask(IntPtr handle)
        {
            if (!TryResolveSlot(handle, out int idx)) return 0u;
            return _slots[idx].CategoryMask;
        }

        public void SetCategoryMask(IntPtr handle, uint mask)
        {
            if (!TryResolveSlot(handle, out int idx)) return;
            ref BodySlot s = ref _slots[idx];
            if (s.CategoryMask != mask)
            {
                s.CategoryMask = mask;
                if (s.BodyType == DXBodyType.Static)
                    _staticGridDirty = true;
            }
        }

        public object GetUserData(IntPtr handle)
        {
            if (!TryResolveSlot(handle, out int idx)) return null;
            return _slots[idx].UserData;
        }

        public void SetUserData(IntPtr handle, object userData)
        {
            if (!TryResolveSlot(handle, out int idx)) return;
            ref BodySlot s = ref _slots[idx];
            s.UserData = userData;
            if (userData is DXEntity ent)
                RefreshEntityMetadata(handle, ent);
        }

        public uint GetCollisionMask(IntPtr handle)
        {
            if (!TryResolveSlot(handle, out int idx)) return 0u;
            return _slots[idx].CollisionMask;
        }

        public void SetCollisionMask(IntPtr handle, uint mask)
        {
            if (!TryResolveSlot(handle, out int idx)) return;
            ref BodySlot s = ref _slots[idx];
            if (s.CollisionMask != mask)
            {
                s.CollisionMask = mask;
                if (s.BodyType == DXBodyType.Static)
                    _staticGridDirty = true;
                else if (_dynQueryGridValid)
                    MarkDynamicOutsideStep(idx);
            }
        }

        public void RefreshEntityMetadata(IntPtr handle, DXEntity entity)
        {
            if (!TryResolveSlot(handle, out int idx)) return;
            ref BodySlot s = ref _slots[idx];
            ulong entId = entity != null ? entity.ID : 0UL;
            bool cosmetic = (entId & 0x8000000000000000UL) != 0UL;
            bool wasCosmetic = s.IsLocalCosmetic;
            if (s.EntityId != entId || wasCosmetic != cosmetic)
            {
                s.EntityId = entId;
                s.IsLocalCosmetic = cosmetic;
                _dynTopologyDirty = true;
                if (s.BodyType == DXBodyType.Static)
                    _staticGridDirty = true;
                else if (wasCosmetic && !cosmetic && _dynQueryGridValid)
                    MarkDynamicOutsideStep(idx);
            }
            s.HasCollisionCallback = entity != null && entity.BodyCollisionCallbackActive;
        }

        public void MarkTopologyDirty()
        {
            _dynTopologyDirty = true;
            _staticGridDirty = true;
            _dynQueryGridValid = false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ClampVelocityQ16(long v)
        {
            const long limit = 256L * FixedMath.One; // 256 cells/sec hard safety ceiling
            if (v > limit) return (int)limit;
            if (v < -limit) return (int)(-limit);
            return (int)v;
        }

        private void EnsureSoaCapacity(int needed)
        {
            if (needed <= _soaCap) return;
            int cap = _soaCap == 0 ? 2048 : _soaCap;
            while (cap < needed) cap *= 2;
            _soaCap = cap;
            _bodyCell = new int[cap];
            _sortedToSlot = new int[cap];
            _largeSlots = new int[cap];
            _sId = new ulong[cap];
            _sPx = new int[cap];
            _sPy = new int[cap];
            _sVx = new int[cap];
            _sVy = new int[cap];
            _sBx = new int[cap];
            _sBy = new int[cap];
            _sRad = new int[cap];
            _sMass = new int[cap];
            _sCat = new uint[cap];
            _sCol = new uint[cap];
        }

        private sealed class SlotCanonicalComparer : IComparer<int>
        {
            private readonly DeterministicPhysicsEngine _owner;
            public SlotCanonicalComparer(DeterministicPhysicsEngine owner) => _owner = owner;
            public int Compare(int a, int b)
            {
                ref BodySlot sa = ref _owner._slots[a];
                ref BodySlot sb = ref _owner._slots[b];
                int c = sa.EntityId.CompareTo(sb.EntityId);
                if (c != 0) return c;
                return sa.CreationSeq.CompareTo(sb.CreationSeq);
            }
        }

        private SlotCanonicalComparer GetSlotComparer() => _slotComparerCached ?? (_slotComparerCached = new SlotCanonicalComparer(this));
        private SlotCanonicalComparer _slotComparerCached;

        /// <summary>
        /// Pre-rebuilds dirty static CSR grid on the main thread before parallel perception or
        /// ExperimentalParallelLogic workers issue concurrent spatial queries.
        /// When _dynQueryGridValid is already true, dynamic queries use the persistent 12Hz grid
        /// plus stamped delta overlay directly, avoiding redundant 30Hz 30k-body Array.Sort rebuilds.
        /// </summary>
        public void PrepareForParallelQueries()
        {
            RebuildStaticGridIfNeeded();
            if (!_dynQueryGridValid || _offMapNearDynCount > 0)
                EnsureDynamicTopologyReady();
        }

        private void EnsureDynamicTopologyReady()
        {
            if (!_dynTopologyDirty) return;
            lock (_gridRebuildLock)
            {
                if (!_dynTopologyDirty) return;
                RebuildDynamicTopologyInternal(GetSlotComparer());
                _dynTopologyDirty = false;
            }
        }

        private void RebuildStaticGridIfNeeded()
        {
            if (!_staticGridDirty) return;
            lock (_gridRebuildLock)
            {
                if (!_staticGridDirty) return;
                RebuildStaticGridLocked();
                _staticGridDirty = false;
            }
        }

        private void RebuildStaticGridLocked()
        {
            _staticCount = 0;

            for (int i = 1; i < _nextSlot; i++)
            {
                ref BodySlot s = ref _slots[i];
                if (!s.Alive || s.BodyType != DXBodyType.Static || s.Shape == DXPhysicalShape.None)
                    continue;

                if (_staticCount >= _statics.Length)
                    Array.Resize(ref _statics, _statics.Length * 2);

                StaticGeom g = default;
                g.Slot = i;
                g.Shape = s.Shape;
                g.Px = s.Px;
                g.Py = s.Py;
                g.RadiusQ16 = s.RadiusQ16;
                g.HalfW = s.HalfWQ16;
                g.HalfH = s.HalfHQ16;
                g.AngleDegQ16 = s.AngleDegQ16;
                g.CategoryMask = s.CategoryMask;
                g.CollisionMask = s.CollisionMask;
                g.EntityId = s.EntityId;

                if (s.Shape == DXPhysicalShape.Rectangle)
                {
                    if (s.AngleDegQ16 == 0)
                    {
                        g.SinQ16 = 0;
                        g.CosQ16 = FixedMath.One;
                        g.MinX = s.Px - s.HalfWQ16;
                        g.MaxX = s.Px + s.HalfWQ16;
                        g.MinY = s.Py - s.HalfHQ16;
                        g.MaxY = s.Py + s.HalfHQ16;
                    }
                    else
                    {
                        FixedMath.SinCosDegQ16(s.AngleDegQ16, out g.SinQ16, out g.CosQ16);
                        long absC = Math.Abs(g.CosQ16);
                        long absS = Math.Abs(g.SinQ16);
                        int extX = (int)(((long)s.HalfWQ16 * absC + (long)s.HalfHQ16 * absS) >> FixedMath.Shift);
                        int extY = (int)(((long)s.HalfWQ16 * absS + (long)s.HalfHQ16 * absC) >> FixedMath.Shift);
                        g.MinX = s.Px - extX;
                        g.MaxX = s.Px + extX;
                        g.MinY = s.Py - extY;
                        g.MaxY = s.Py + extY;
                    }
                }
                else
                {
                    g.MinX = s.Px - s.RadiusQ16;
                    g.MaxX = s.Px + s.RadiusQ16;
                    g.MinY = s.Py - s.RadiusQ16;
                    g.MaxY = s.Py + s.RadiusQ16;
                }

                _statics[_staticCount++] = g;
            }

            // Sort statics canonically by (EntityId, MinX, MinY, MaxX, MaxY) so static iteration is
            // 100% independent of terrain/building creation order!
            if (_staticCount > 1)
            {
                Array.Sort(_statics, 0, _staticCount, StaticGeomComparer.Instance);
            }

            Array.Clear(_statCellCounts, 0, GridCells);
            for (int k = 0; k < _staticCount; k++)
            {
                ref StaticGeom g = ref _statics[k];
                // Pad by 2 cells around AABB so both regular and large bodies find nearby walls in their own cell
                int x0 = (g.MinX >> FixedMath.Shift) - 2; if (x0 < 0) x0 = 0;
                int y0 = (g.MinY >> FixedMath.Shift) - 2; if (y0 < 0) y0 = 0;
                int x1 = (g.MaxX >> FixedMath.Shift) + 2; if (x1 >= GridW) x1 = GridW - 1;
                int y1 = (g.MaxY >> FixedMath.Shift) + 2; if (y1 >= GridH) y1 = GridH - 1;
                for (int y = y0; y <= y1; y++)
                {
                    int row = y << 9;
                    for (int x = x0; x <= x1; x++)
                        _statCellCounts[row | x]++;
                }
            }

            int totalRefs = 0;
            for (int c = 0; c < GridCells; c++)
            {
                _statStart[c] = totalRefs;
                _statCellCursor[c] = totalRefs;
                totalRefs += _statCellCounts[c];
            }
            _statStart[GridCells] = totalRefs;
            if (totalRefs > _statIndices.Length)
                _statIndices = new int[Math.Max(totalRefs, _statIndices.Length * 2)];

            for (int k = 0; k < _staticCount; k++)
            {
                ref StaticGeom g = ref _statics[k];
                int x0 = (g.MinX >> FixedMath.Shift) - 2; if (x0 < 0) x0 = 0;
                int y0 = (g.MinY >> FixedMath.Shift) - 2; if (y0 < 0) y0 = 0;
                int x1 = (g.MaxX >> FixedMath.Shift) + 2; if (x1 >= GridW) x1 = GridW - 1;
                int y1 = (g.MaxY >> FixedMath.Shift) + 2; if (y1 >= GridH) y1 = GridH - 1;
                for (int y = y0; y <= y1; y++)
                {
                    int row = y << 9;
                    for (int x = x0; x <= x1; x++)
                        _statIndices[_statCellCursor[row | x]++] = k;
                }
            }
        }

        private sealed class StaticGeomComparer : IComparer<StaticGeom>
        {
            public static readonly StaticGeomComparer Instance = new StaticGeomComparer();
            public int Compare(StaticGeom a, StaticGeom b)
            {
                int c = a.EntityId.CompareTo(b.EntityId);
                if (c != 0) return c;
                c = a.MinX.CompareTo(b.MinX); if (c != 0) return c;
                c = a.MinY.CompareTo(b.MinY); if (c != 0) return c;
                c = a.MaxX.CompareTo(b.MaxX); if (c != 0) return c;
                return a.MaxY.CompareTo(b.MaxY);
            }
        }

        private void ClearTouchedDynamicCells()
        {
            for (int t = 0; t < _touchedCount; t++)
                _cellCounts[_touchedCells[t]] = 0;
            _touchedCount = 0;
        }

        /// <summary>
        /// Advances the physics simulation by one fixed 12 Hz step (dt = 1/12s).
        /// Bit-exact across W=1, W=2, W=4 and across x64 Intel/AMD CPUs.
        /// </summary>
        public void Step(float dtSeconds = 1f / 12f)
        {
            long tStart = Stopwatch.GetTimestamp();

            // Fixed canonical 12Hz step constants (when dtSeconds is standard ~1/12s; supports custom dt too)
            long dtQ24 = Math.Abs(dtSeconds - (1f / 12f)) < 1e-4f
                ? FixedMath.DtQ24
                : Math.Max(1L, (long)Math.Round(dtSeconds * FixedMath.OneQ24));

            RebuildStaticGridIfNeeded();
            EnsureDynamicTopologyReady();

            int dynN = _dynCount;
            LastActiveDynamicCount = dynN;
            if (dynN == 0 && _cosmeticCount == 0 && _dynRectCount == 0)
            {
                ClearTouchedDynamicCells();
                _dynQueryGridValid = false;
                LastGridMs = 0;
                LastSolveMs = 0;
                LastStepMs = (Stopwatch.GetTimestamp() - tStart) * 1000.0 / Stopwatch.Frequency;
                return;
            }

            EnsureSoaCapacity(Math.Max(dynN, 256));

            // Choose worker count politely: 1 thread for small worlds, up to ConfiguredWorkers (max 8) for large swarms
            int workers = dynN >= 256 ? Math.Max(1, Math.Min(DeterministicPhysicsWorkerPool.MaxWorkers, ConfiguredWorkers)) : 1;
            _pool.EnsureWorkers(workers);

            // Phase 1: Integrate forces & exact Chipmunk damping on all synced dynamic bodies (100% parallel)
            // Note: reads/writes disjoint _slots[slot] entries, zero shared writes!
            if (dynN > 0)
            {
                var slots = _slots;
                var dynSlots = _dynSlots;
                _pool.Run(w =>
                {
                    int start = (int)((long)dynN * w / workers);
                    int end = (int)((long)dynN * (w + 1) / workers);
                    for (int i = start; i < end; i++)
                    {
                        ref BodySlot s = ref slots[dynSlots[i]];
                        if (s.BodyType == DXBodyType.Dynamic)
                        {
                            long vx = (s.Vx * FixedMath.DampQ24) >> FixedMath.Q24;
                            long vy = (s.Vy * FixedMath.DampQ24) >> FixedMath.Q24;
                            long fx = s.Fx;
                            long fy = s.Fy;
                            if (fx != 0L || fy != 0L)
                            {
                                long m = s.MassQ8;
                                long accX = Math.Abs(fx) <= (1L << 52) ? ((fx << 8) / m) : ((fx / m) << 8);
                                long accY = Math.Abs(fy) <= (1L << 52) ? ((fy << 8) / m) : ((fy / m) << 8);
                                vx += (accX * dtQ24) >> FixedMath.Q24;
                                vy += (accY * dtQ24) >> FixedMath.Q24;
                                s.Fx = 0L;
                                s.Fy = 0L;
                            }
                            s.Vx = ClampVelocityQ16(vx);
                            s.Vy = ClampVelocityQ16(vy);
                        }
                        else
                        {
                            s.Fx = 0L;
                            s.Fy = 0L;
                        }
                    }
                });
            }

            // Integrate dynamic rectangles (e.g. TrainCarriage) forces/velocities if any
            for (int r = 0; r < _dynRectCount; r++)
            {
                ref BodySlot s = ref _slots[_dynRectSlots[r]];
                if (s.BodyType == DXBodyType.Dynamic)
                {
                    long vx = (s.Vx * FixedMath.DampQ24) >> FixedMath.Q24;
                    long vy = (s.Vy * FixedMath.DampQ24) >> FixedMath.Q24;
                    if (s.Fx != 0L || s.Fy != 0L)
                    {
                        long m = s.MassQ8;
                        vx += (((s.Fx << 8) / m) * dtQ24) >> FixedMath.Q24;
                        vy += (((s.Fy << 8) / m) * dtQ24) >> FixedMath.Q24;
                        s.Fx = 0L;
                        s.Fy = 0L;
                    }
                    s.Vx = ClampVelocityQ16(vx);
                    s.Vy = ClampVelocityQ16(vy);
                    s.Px += (int)(((long)s.Vx * dtQ24) >> FixedMath.Q24);
                    s.Py += (int)(((long)s.Vy * dtQ24) >> FixedMath.Q24);
                }
            }

            // Phase 2: Build 1x1 Uniform Grid & Compact Cell-Sorted SoA (O(N), deterministic canonical order)
            long tg0 = Stopwatch.GetTimestamp();
            ClearTouchedDynamicCells();
            int touched = 0;
            _largeCount = 0;
            _onMapUngriddedDynCount = 0;
            int offMapNear = 0;
            int offMapFar = 0;

            for (int i = 0; i < dynN; i++)
            {
                int slotIdx = _dynSlots[i];
                ref BodySlot s = ref _slots[slotIdx];

                int cx = s.Px >> FixedMath.Shift;
                int cy = s.Py >> FixedMath.Shift;
                bool inMapWindow = cx >= -4 && cx < GridW + 4 && cy >= -4 && cy < GridH + 4;

                // Shape-less or zero-collision-mask bodies (e.g. dormant zombies, M6-parked, StuckOnBuildings):
                // skip collision pair grid completely, just integrate free motion cleanly below!
                if (s.Shape == DXPhysicalShape.None || s.CollisionMask == 0u)
                {
                    _bodyCell[i] = -2;
                    s.GridCell = -1;
                    if (s.Shape != DXPhysicalShape.None)
                    {
                        if (inMapWindow)
                        {
                            if (_onMapUngriddedDynCount >= _onMapUngriddedDynSlots.Length)
                                Array.Resize(ref _onMapUngriddedDynSlots, _onMapUngriddedDynSlots.Length * 2);
                            _onMapUngriddedDynSlots[_onMapUngriddedDynCount++] = slotIdx;
                        }
                        else if (cx >= -64 && cx < GridW + 64 && cy >= -64 && cy < GridH + 64)
                        {
                            offMapNear++;
                        }
                        else
                        {
                            offMapFar++;
                        }
                    }
                    continue;
                }

                // Off-map dormant parking coordinates (< -10 or > 522) skip grid safely
                if (!inMapWindow)
                {
                    _bodyCell[i] = -2;
                    s.GridCell = -1;
                    if (cx >= -64 && cx < GridW + 64 && cy >= -64 && cy < GridH + 64)
                        offMapNear++;
                    else
                        offMapFar++;
                    continue;
                }

                if (s.RadiusQ16 > FixedMath.HalfCellQ16)
                {
                    _bodyCell[i] = -1;
                    s.GridCell = -1;
                    _largeSlots[_largeCount++] = slotIdx;
                    continue;
                }

                if (cx < 0) cx = 0; else if (cx >= GridW) cx = GridW - 1;
                if (cy < 0) cy = 0; else if (cy >= GridH) cy = GridH - 1;
                int cid = (cy << 9) | cx;
                _bodyCell[i] = cid;
                s.GridCell = cid;
                if (_cellCounts[cid] == 0)
                {
                    if (touched >= _touchedCells.Length)
                        Array.Resize(ref _touchedCells, _touchedCells.Length * 2);
                    _touchedCells[touched++] = cid;
                }
                _cellCounts[cid]++;
            }
            _touchedCount = touched;
            _offMapNearDynCount = offMapNear;
            _offMapFarDynCount = offMapFar;

            for (int c = 0; c < 9; c++) _colorCounts[c] = 0;
            int running = 0;
            fixed (int* pCellCnt = _cellCounts, pCellStart = _cellStart, pCellCur = _cellCursor, pTouched = _touchedCells)
            {
                for (int t = 0; t < touched; t++)
                {
                    int cid = pTouched[t];
                    pCellStart[cid] = running;
                    pCellCur[cid] = running;
                    running += pCellCnt[cid];
                    int col = ((cid >> 9) % 3) * 3 + ((cid & 511) % 3);
                    int cnt = _colorCounts[col];
                    if (cnt >= _colorCells[col].Length)
                        Array.Resize(ref _colorCells[col], _colorCells[col].Length * 2);
                    _colorCells[col][cnt] = cid;
                    _colorCounts[col] = cnt + 1;
                }
            }
            _regularCount = running;

            // Scatter regular dynamic bodies into cell-sorted SoA arrays (preserving ascending EntityId order inside each cell!)
            for (int i = 0; i < dynN; i++)
            {
                int cid = _bodyCell[i];
                if (cid < 0)
                {
                    // Free-integrate non-colliding / mask==0 dynamic bodies (e.g. StuckOnBuildings escaping!)
                    if (cid == -2)
                    {
                        ref BodySlot sf = ref _slots[_dynSlots[i]];
                        if (sf.Vx != 0 || sf.Vy != 0)
                        {
                            sf.Px += (int)(((long)sf.Vx * dtQ24) >> FixedMath.Q24);
                            sf.Py += (int)(((long)sf.Vy * dtQ24) >> FixedMath.Q24);
                        }
                    }
                    continue;
                }

                int slotIdx = _dynSlots[i];
                ref BodySlot s = ref _slots[slotIdx];
                int dst = _cellCursor[cid]++;
                _sortedToSlot[dst] = slotIdx;
                _sId[dst] = s.EntityId != 0UL ? s.EntityId : s.CreationSeq;
                _sPx[dst] = s.Px;
                _sPy[dst] = s.Py;
                _sVx[dst] = s.Vx;
                _sVy[dst] = s.Vy;
                _sBx[dst] = 0;
                _sBy[dst] = 0;
                _sRad[dst] = s.RadiusQ16;
                _sMass[dst] = s.MassQ8;
                _sCat[dst] = s.CategoryMask;
                _sCol[dst] = s.CollisionMask;
            }

            if (_largeCount > _largeBx.Length)
            {
                int lcap = Math.Max(_largeCount, _largeBx.Length * 2);
                _largeBx = new int[lcap];
                _largeBy = new int[lcap];
            }
            for (int li = 0; li < _largeCount; li++)
            {
                _largeBx[li] = 0;
                _largeBy[li] = 0;
            }

            long tg1 = Stopwatch.GetTimestamp();
            LastGridMs = (tg1 - tg0) * 1000.0 / Stopwatch.Frequency;

            // Phase 3: Fused Symmetric 9-Color Split-Impulse LCP Solver
            int regCount = _regularCount;
            long margin = _specMarginQ16;
            long slop = _slopQ16;
            long bias = _biasQ16;
            long omega = _omegaQ16;
            int iters = Iterations;

            // Optional stateless wall-contact support: bodies touching a static wall get temporary 4x
            // mass during this step ONLY (zero cross-step state -> 0 save/load drift, stiffer walls!)
            if (UseWallSupport && regCount > 0 && _staticCount > 0)
            {
                _pool.Run(w =>
                {
                    int start = (int)((long)regCount * w / workers);
                    int end = (int)((long)regCount * (w + 1) / workers);
                    fixed (int* sPx = _sPx, sPy = _sPy, sRad = _sRad, sMass = _sMass,
                           pStatStart = _statStart, pStatIdx = _statIndices)
                    fixed (uint* sCat = _sCat, sCol = _sCol)
                    fixed (StaticGeom* pStats = _statics)
                    {
                        for (int i = start; i < end; i++)
                        {
                            if (sMass[i] >= 256 * 10) continue; // preserve bosses & 500x anchored units
                            long px = sPx[i], py = sPy[i];
                            int cx = (int)(px >> FixedMath.Shift), cy = (int)(py >> FixedMath.Shift);
                            if ((uint)cx >= GridW || (uint)cy >= GridH) continue;
                            int cid = (cy << 9) | cx;
                            int st0 = pStatStart[cid], st1 = pStatStart[cid + 1];
                            if (st0 >= st1) continue;
                            uint dCat = sCat[i], dCol = sCol[i];
                            long effR = sRad[i] + 13107L; // +0.20 cells
                            long effR2 = effR * effR;
                            for (int k = st0; k < st1; k++)
                            {
                                StaticGeom* g = pStats + pStatIdx[k];
                                if (!CanCollideWithStatic(dCat, dCol, g)) continue;
                                if (px + effR <= g->MinX || px - effR >= g->MaxX || py + effR <= g->MinY || py - effR >= g->MaxY) continue;
                                if (IsNearStatic(px, py, effR, effR2, g))
                                {
                                    sMass[i] *= 4;
                                    break;
                                }
                            }
                        }
                    }
                });
            }

            // Phase 2.5: Precompute 9-color contact lists ONCE per step (100% parallel across all 9 colors).
            // All start-of-step positions, normals, ISqrt64, and mass-weight divisions are invariant across
            // all solver iterations; precomputing eliminates (iters - 1)x redundant square roots, 64-bit
            // divisions, and non-touching neighbor scans while guaranteeing W=1 == W=2 == W=4 bit-exactness
            // because cells of the same color have strictly disjoint 3x3 neighborhoods.
            int activeColorMask = 0;
            if (regCount > 0)
            {
                _pool.Run(w =>
                {
                    fixed (int* sPx = _sPx, sPy = _sPy, sRad = _sRad, sMass = _sMass,
                           pCellStart = _cellStart, pCellCnt = _cellCounts,
                           pStatStart = _statStart, pStatIdx = _statIndices)
                    fixed (uint* sCat = _sCat, sCol = _sCol)
                    fixed (ulong* sId = _sId)
                    fixed (StaticGeom* pStats = _statics)
                    {
                        for (int col = 0; col < 9; col++)
                        {
                            int bucket = col * DeterministicPhysicsWorkerPool.MaxWorkers + w;
                            int colCount = _colorCounts[col];
                            if (colCount == 0)
                            {
                                _colDynCounts[bucket] = 0;
                                _colStatCounts[bucket] = 0;
                                continue;
                            }

                            int[] colCellList = _colorCells[col];
                            var dynBuf = _colDynContacts[bucket];
                            int dynCap = dynBuf.Length;
                            int dynCnt = 0;
                            var statBuf = _colStatContacts[bucket];
                            int statCap = statBuf.Length;
                            int statCnt = 0;

                            // Interleaved stride balances dense wall clusters evenly across workers with zero atomics
                            for (int k = w; k < colCount; k += workers)
                            {
                                int cid = colCellList[k];
                                int i0 = pCellStart[cid];
                                int i1 = i0 + pCellCnt[cid];

                                // 1. Static wall contacts for bodies inside cid
                                int st0 = pStatStart[cid], st1 = pStatStart[cid + 1];
                                if (st0 < st1)
                                {
                                    for (int i = i0; i < i1; i++)
                                    {
                                        long px = sPx[i], py = sPy[i];
                                        int rad = sRad[i];
                                        uint dCat = sCat[i], dCol = sCol[i];
                                        for (int sk = st0; sk < st1; sk++)
                                        {
                                            StaticGeom* g = pStats + pStatIdx[sk];
                                            if (!CanCollideWithStatic(dCat, dCol, g)) continue;
                                            if (!ComputeStaticContact(px, py, rad, margin, g, out long nx, out long ny, out long gap))
                                                continue;
                                            if (statCnt >= statCap)
                                            {
                                                statCap *= 2;
                                                Array.Resize(ref statBuf, statCap);
                                                _colStatContacts[bucket] = statBuf;
                                            }
                                            ref StaticContact sc = ref statBuf[statCnt++];
                                            sc.BodyIdx = i;
                                            sc.Nx = (int)nx;
                                            sc.Ny = (int)ny;
                                            sc.AllowInward = gap > 0 ? (int)(-(gap * 12L)) : 0;
                                            sc.NegGap = (int)(-gap);
                                        }
                                    }
                                }

                                // 2. Intra-cell dynamic pairs (i < j)
                                for (int i = i0; i < i1; i++)
                                {
                                    long pxa = sPx[i], pya = sPy[i];
                                    int ra = sRad[i];
                                    long ma = sMass[i];
                                    uint catA = sCat[i], colA = sCol[i];
                                    ulong idA = sId[i];
                                    for (int j = i + 1; j < i1; j++)
                                    {
                                        if ((catA & sCol[j]) == 0u || (sCat[j] & colA) == 0u) continue;
                                        long sumR = (long)ra + sRad[j];
                                        long effD = sumR + margin;
                                        long dx = (long)sPx[j] - pxa;
                                        if (dx >= effD || dx <= -effD) continue;
                                        long dy = (long)sPy[j] - pya;
                                        if (dy >= effD || dy <= -effD) continue;
                                        long d2 = dx * dx + dy * dy;
                                        if (d2 >= effD * effD) continue;

                                        long dist, nx, ny;
                                        if (d2 == 0)
                                        {
                                            dist = 0;
                                            ulong h = (idA ^ sId[j]) & 7UL;
                                            nx = (h == 0 || h == 4) ? (h == 0 ? FixedMath.One : -FixedMath.One) : ((h == 1 || h == 7) ? 46341L : ((h == 3 || h == 5) ? -46341L : 0L));
                                            ny = (h == 2 || h == 6) ? (h == 2 ? FixedMath.One : -FixedMath.One) : ((h == 1 || h == 3) ? 46341L : ((h == 5 || h == 7) ? -46341L : 0L));
                                        }
                                        else
                                        {
                                            dist = FixedMath.ISqrt64((ulong)d2);
                                            nx = (dx << FixedMath.Shift) / dist;
                                            ny = (dy << FixedMath.Shift) / dist;
                                        }

                                        long mb = sMass[j];
                                        long wa = (mb << FixedMath.Q24) / (ma + mb);
                                        long gap = dist - sumR;
                                        long targetSep = gap < -slop
                                            ? (((-gap - slop) * bias) >> FixedMath.Shift)
                                            : (gap > 0 ? -gap : 0L);

                                        if (dynCnt >= dynCap)
                                        {
                                            dynCap *= 2;
                                            Array.Resize(ref dynBuf, dynCap);
                                            _colDynContacts[bucket] = dynBuf;
                                        }
                                        ref DynContact dc = ref dynBuf[dynCnt++];
                                        dc.A = i;
                                        dc.B = j;
                                        dc.Nx = (int)nx;
                                        dc.Ny = (int)ny;
                                        dc.WaQ24 = (int)wa;
                                        dc.AllowInward = gap > 0 ? (int)(-(gap * 12L)) : 0;
                                        dc.TargetSep = (int)targetSep;
                                    }
                                }

                                // 3. Cross-cell dynamic pairs (exact 1x coverage: nCol > col)
                                int cx = cid & 511, cy = cid >> 9;
                                for (int dyCell = -1; dyCell <= 1; dyCell++)
                                {
                                    int nyCell = cy + dyCell;
                                    if ((uint)nyCell >= GridH) continue;
                                    int nyMod3 = (nyCell % 3) * 3;
                                    int rowBase = nyCell << 9;
                                    for (int dxCell = -1; dxCell <= 1; dxCell++)
                                    {
                                        if (dxCell == 0 && dyCell == 0) continue;
                                        int nxCell = cx + dxCell;
                                        if ((uint)nxCell >= GridW) continue;
                                        int nCol = nyMod3 + (nxCell % 3);
                                        if (nCol <= col) continue;

                                        int ncid = rowBase | nxCell;
                                        int ncnt = pCellCnt[ncid];
                                        if (ncnt == 0) continue;
                                        int j0 = pCellStart[ncid], j1 = j0 + ncnt;

                                        for (int i = i0; i < i1; i++)
                                        {
                                            long pxa = sPx[i], pya = sPy[i];
                                            int ra = sRad[i];
                                            long ma = sMass[i];
                                            uint catA = sCat[i], colA = sCol[i];
                                            ulong idA = sId[i];
                                            for (int j = j0; j < j1; j++)
                                            {
                                                if ((catA & sCol[j]) == 0u || (sCat[j] & colA) == 0u) continue;
                                                long sumR = (long)ra + sRad[j];
                                                long effD = sumR + margin;
                                                long dx = (long)sPx[j] - pxa;
                                                if (dx >= effD || dx <= -effD) continue;
                                                long dy = (long)sPy[j] - pya;
                                                if (dy >= effD || dy <= -effD) continue;
                                                long d2 = dx * dx + dy * dy;
                                                if (d2 >= effD * effD) continue;

                                                long dist, nx, ny;
                                                if (d2 == 0)
                                                {
                                                    dist = 0;
                                                    ulong h = (idA ^ sId[j]) & 7UL;
                                                    nx = (h == 0 || h == 4) ? (h == 0 ? FixedMath.One : -FixedMath.One) : ((h == 1 || h == 7) ? 46341L : ((h == 3 || h == 5) ? -46341L : 0L));
                                                    ny = (h == 2 || h == 6) ? (h == 2 ? FixedMath.One : -FixedMath.One) : ((h == 1 || h == 3) ? 46341L : ((h == 5 || h == 7) ? -46341L : 0L));
                                                }
                                                else
                                                {
                                                    dist = FixedMath.ISqrt64((ulong)d2);
                                                    nx = (dx << FixedMath.Shift) / dist;
                                                    ny = (dy << FixedMath.Shift) / dist;
                                                }

                                                long mb = sMass[j];
                                                long wa = (mb << FixedMath.Q24) / (ma + mb);
                                                long gap = dist - sumR;
                                                long targetSep = gap < -slop
                                                    ? (((-gap - slop) * bias) >> FixedMath.Shift)
                                                    : (gap > 0 ? -gap : 0L);

                                                if (dynCnt >= dynCap)
                                                {
                                                    dynCap *= 2;
                                                    Array.Resize(ref dynBuf, dynCap);
                                                    _colDynContacts[bucket] = dynBuf;
                                                }
                                                ref DynContact dc = ref dynBuf[dynCnt++];
                                                dc.A = i;
                                                dc.B = j;
                                                dc.Nx = (int)nx;
                                                dc.Ny = (int)ny;
                                                dc.WaQ24 = (int)wa;
                                                dc.AllowInward = gap > 0 ? (int)(-(gap * 12L)) : 0;
                                                dc.TargetSep = (int)targetSep;
                                            }
                                        }
                                    }
                                }
                            }

                            _colDynCounts[bucket] = dynCnt;
                            _colStatCounts[bucket] = statCnt;
                        }
                    }
                });

                for (int col = 0; col < 9; col++)
                {
                    int sum = 0;
                    int baseB = col * DeterministicPhysicsWorkerPool.MaxWorkers;
                    for (int w = 0; w < workers; w++)
                        sum += _colDynCounts[baseB + w] + _colStatCounts[baseB + w];
                    _colorHasWork[col] = sum;
                    if (sum > 0) activeColorMask |= (1 << col);
                }
            }

            if (activeColorMask != 0 || _largeCount > 0 || _dynRectCount > 0)
            {
                for (int iter = 0; iter < iters; iter++)
                {
                    bool rev = (iter & 1) != 0;
                    if (activeColorMask != 0)
                    {
                        for (int stepC = 0; stepC < 9; stepC++)
                        {
                            int col = rev ? (8 - stepC) : stepC;
                            if ((activeColorMask & (1 << col)) == 0) continue;
                            int baseB = col * DeterministicPhysicsWorkerPool.MaxWorkers;
                            bool isRev = rev;

                            _pool.Run(w =>
                            {
                                int bucket = baseB + w;
                                int dCnt = _colDynCounts[bucket];
                                int sCnt = _colStatCounts[bucket];
                                if (dCnt == 0 && sCnt == 0) return;

                                fixed (int* sVx = _sVx, sVy = _sVy, sBx = _sBx, sBy = _sBy)
                                fixed (DynContact* pDyn = _colDynContacts[bucket])
                                fixed (StaticContact* pStat = _colStatContacts[bucket])
                                {
                                    if (!isRev)
                                    {
                                        for (int k = 0; k < sCnt; k++)
                                            SolvePrecomputedStatic(pStat + k, sVx, sVy, sBx, sBy, dtQ24);
                                        for (int k = 0; k < dCnt; k++)
                                            SolvePrecomputedDyn(pDyn + k, sVx, sVy, sBx, sBy, omega, dtQ24);
                                        for (int k = 0; k < sCnt; k++)
                                            SolvePrecomputedStatic(pStat + k, sVx, sVy, sBx, sBy, dtQ24);
                                    }
                                    else
                                    {
                                        for (int k = sCnt - 1; k >= 0; k--)
                                            SolvePrecomputedStatic(pStat + k, sVx, sVy, sBx, sBy, dtQ24);
                                        for (int k = dCnt - 1; k >= 0; k--)
                                            SolvePrecomputedDyn(pDyn + k, sVx, sVy, sBx, sBy, omega, dtQ24);
                                        for (int k = sCnt - 1; k >= 0; k--)
                                            SolvePrecomputedStatic(pStat + k, sVx, sVy, sBx, sBy, dtQ24);
                                    }
                                }
                            });
                        }
                    }

                    if (_largeCount > 0)
                        ResolveLargeFused(margin, slop, bias, omega, dtQ24);

                    if (_dynRectCount > 0)
                        ResolveDynamicRectsFused(margin, slop, bias, omega, dtQ24);
                }
            }

            // Reset delta tracker BEFORE Phase 4 so any ultra-fast body moving >1 cell during Phase 4
            // is recorded into _outsideDeltaSlots (protecting 3x3 RayCastBody and +-1 QueryRadius scans).
            ResetOutsideDeltaTracker();
            _dynQueryGridValid = true;

            // Phase 4: Integrate p += v*dt + b + Swept-Slide Static Clamp + Write Back (100% parallel)
            if (regCount > 0)
            {
                var slots = _slots;
                _pool.Run(w =>
                {
                    int start = (int)((long)regCount * w / workers);
                    int end = (int)((long)regCount * (w + 1) / workers);
                    fixed (int* sPx = _sPx, sPy = _sPy, sVx = _sVx, sVy = _sVy, sBx = _sBx, sBy = _sBy, sRad = _sRad,
                           pS2Slot = _sortedToSlot, pStatStart = _statStart, pStatIdx = _statIndices)
                    fixed (uint* sCat = _sCat, sCol = _sCol)
                    fixed (StaticGeom* pStats = _statics)
                    {
                        for (int i = start; i < end; i++)
                        {
                            long ox = sPx[i], oy = sPy[i];
                            long vx = sVx[i], vy = sVy[i];
                            long bx = sBx[i], by = sBy[i];
                            if (bx > MaxBiasStepQ16) bx = MaxBiasStepQ16; else if (bx < -MaxBiasStepQ16) bx = -MaxBiasStepQ16;
                            if (by > MaxBiasStepQ16) by = MaxBiasStepQ16; else if (by < -MaxBiasStepQ16) by = -MaxBiasStepQ16;

                            long nx = ox + ((vx * dtQ24) >> FixedMath.Q24) + bx;
                            long ny = oy + ((vy * dtQ24) >> FixedMath.Q24) + by;
                            SweptClampStatics(ox, oy, ref nx, ref ny, ref vx, ref vy, sRad[i], sCat[i], sCol[i], pStatStart, pStatIdx, pStats);

                            int slotIdx = pS2Slot[i];
                            ref BodySlot s = ref slots[slotIdx];
                            s.Px = (int)nx;
                            s.Py = (int)ny;
                            s.Vx = ClampVelocityQ16(vx);
                            s.Vy = ClampVelocityQ16(vy);
                            // Keep SoA positions updated for subsequent spatial queries before next step!
                            sPx[i] = s.Px;
                            sPy[i] = s.Py;

                            int gCid = s.GridCell;
                            if (gCid >= 0)
                            {
                                int gx = gCid & 511;
                                int gy = gCid >> 9;
                                int rad = s.RadiusQ16;
                                int minCx = (s.Px - rad) >> FixedMath.Shift;
                                int maxCx = (s.Px + rad) >> FixedMath.Shift;
                                int minCy = (s.Py - rad) >> FixedMath.Shift;
                                int maxCy = (s.Py + rad) >> FixedMath.Shift;
                                // Mark into delta overlay whenever the shifted circle's AABB reaches outside
                                // the 3x3 window around its indexed cell (prevents RayCastBodyCore 3x3 misses).
                                if (minCx < gx - 1 || maxCx > gx + 1 || minCy < gy - 1 || maxCy > gy + 1
                                    || minCx < 0 || maxCx >= GridW || minCy < 0 || maxCy >= GridH)
                                {
                                    MarkDynamicOutsideStep(slotIdx);
                                }
                            }
                        }
                    }
                });
            }

            if (_largeCount > 0)
            {
                fixed (int* pStatStart = _statStart, pStatIdx = _statIndices)
                fixed (StaticGeom* pStats = _statics)
                {
                    for (int li = 0; li < _largeCount; li++)
                    {
                        ref BodySlot s = ref _slots[_largeSlots[li]];
                        long ox = s.Px, oy = s.Py, vx = s.Vx, vy = s.Vy;
                        long bx = _largeBx[li], by = _largeBy[li];
                        if (bx > MaxBiasStepQ16) bx = MaxBiasStepQ16; else if (bx < -MaxBiasStepQ16) bx = -MaxBiasStepQ16;
                        if (by > MaxBiasStepQ16) by = MaxBiasStepQ16; else if (by < -MaxBiasStepQ16) by = -MaxBiasStepQ16;
                        long nx = ox + ((vx * dtQ24) >> FixedMath.Q24) + bx;
                        long ny = oy + ((vy * dtQ24) >> FixedMath.Q24) + by;
                        SweptClampStatics(ox, oy, ref nx, ref ny, ref vx, ref vy, s.RadiusQ16, s.CategoryMask, s.CollisionMask, pStatStart, pStatIdx, pStats);
                        s.Px = (int)nx;
                        s.Py = (int)ny;
                        s.Vx = ClampVelocityQ16(vx);
                        s.Vy = ClampVelocityQ16(vy);
                    }
                }
            }

            // Phase 5: Local 0x8000... Cosmetic Bodies (Colonists/Ravens) — strictly isolated one-way static clamp!
            // They NEVER touch any synced dynamic body or grid state.
            if (_cosmeticCount > 0)
            {
                fixed (int* pStatStart = _statStart, pStatIdx = _statIndices)
                fixed (StaticGeom* pStats = _statics)
                {
                    for (int ci = 0; ci < _cosmeticCount; ci++)
                    {
                        ref BodySlot s = ref _slots[_cosmeticSlots[ci]];
                        if (!s.Alive) continue;
                        if (s.BodyType == DXBodyType.Dynamic)
                        {
                            long vx = (s.Vx * FixedMath.DampQ24) >> FixedMath.Q24;
                            long vy = (s.Vy * FixedMath.DampQ24) >> FixedMath.Q24;
                            if (s.Fx != 0L || s.Fy != 0L)
                            {
                                long m = s.MassQ8;
                                vx += (((s.Fx << 8) / m) * dtQ24) >> FixedMath.Q24;
                                vy += (((s.Fy << 8) / m) * dtQ24) >> FixedMath.Q24;
                                s.Fx = 0L;
                                s.Fy = 0L;
                            }
                            long ox = s.Px, oy = s.Py;
                            long nx = ox + ((vx * dtQ24) >> FixedMath.Q24);
                            long ny = oy + ((vy * dtQ24) >> FixedMath.Q24);
                            if (s.Shape != DXPhysicalShape.None && s.CollisionMask != 0u)
                                SweptClampStatics(ox, oy, ref nx, ref ny, ref vx, ref vy, s.RadiusQ16, s.CategoryMask, s.CollisionMask, pStatStart, pStatIdx, pStats);
                            s.Px = (int)nx;
                            s.Py = (int)ny;
                            s.Vx = ClampVelocityQ16(vx);
                            s.Vy = ClampVelocityQ16(vy);
                        }
                    }
                }
            }

            _pool.Park();
            if (Testing.TestHarnessConfig.ProbeUlpCross)
                MaybeLogUlpCrossProbe();

            long tEnd = Stopwatch.GetTimestamp();
            LastSolveMs = (tEnd - tg1) * 1000.0 / Stopwatch.Frequency;
            LastStepMs = (tEnd - tStart) * 1000.0 / Stopwatch.Frequency;
        }

        private void RebuildDynamicTopologyInternal(SlotCanonicalComparer cmp)
        {
            Interlocked.Increment(ref _diagTopoRebuildCount);
            _dynCount = 0;
            _cosmeticCount = 0;
            _dynRectCount = 0;

            for (int i = 1; i < _nextSlot; i++)
            {
                ref BodySlot s = ref _slots[i];
                if (!s.Alive) continue;
                if (s.BodyType != DXBodyType.Dynamic && s.BodyType != DXBodyType.Kinematic) continue;
                if (s.IsLocalCosmetic)
                {
                    if (_cosmeticCount >= _cosmeticSlots.Length)
                        Array.Resize(ref _cosmeticSlots, _cosmeticSlots.Length * 2);
                    _cosmeticSlots[_cosmeticCount++] = i;
                    continue;
                }
                if (s.Shape == DXPhysicalShape.Rectangle)
                {
                    if (_dynRectCount >= _dynRectSlots.Length)
                        Array.Resize(ref _dynRectSlots, _dynRectSlots.Length * 2);
                    _dynRectSlots[_dynRectCount++] = i;
                    continue;
                }
                if (_dynCount >= _dynSlots.Length)
                    Array.Resize(ref _dynSlots, _dynSlots.Length * 2);
                _dynSlots[_dynCount++] = i;
            }

            if (_dynCount > 1) Array.Sort(_dynSlots, 0, _dynCount, cmp);
            if (_dynRectCount > 1) Array.Sort(_dynRectSlots, 0, _dynRectCount, cmp);
            if (_cosmeticCount > 1) Array.Sort(_cosmeticSlots, 0, _cosmeticCount, cmp);

            int[] dynSnap = _dynCount > 0 ? new int[_dynCount] : Array.Empty<int>();
            if (_dynCount > 0) Array.Copy(_dynSlots, dynSnap, _dynCount);
            int[] rectSnap = _dynRectCount > 0 ? new int[_dynRectCount] : Array.Empty<int>();
            if (_dynRectCount > 0) Array.Copy(_dynRectSlots, rectSnap, _dynRectCount);
            _dynTopoSnap = new DynTopologySnapshot
            {
                DynSlots = dynSnap,
                DynCount = _dynCount,
                RectSlots = rectSnap,
                RectCount = _dynRectCount
            };
        }

        // =========================================================================
        // STATIC & PAIR CONTACT KERNELS (100% FIXED-POINT INTEGER)
        // =========================================================================

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool CanCollideWithStatic(uint dynCat, uint dynCol, StaticGeom* g)
        {
            // ZXEntity.BodyCollisionMask returns 0u for ALL Static entities (walls, gates, buildings),
            // while native DXPhysicsNative still blocks dynamic bodies whose CollisionMask intersects
            // the static body's CategoryMask. Treating g->CollisionMask == 0u as unconstrained preserves
            // vanilla wall blocking, Harpy jump-over (dynCol == 0u), StuckOnBuildings/M6/dormancy escape
            // (dynCol == 0u), destroyed/inside-building bypass (CategoryMask == 0u or 8u), and custom
            // non-zero static CollisionMask filters.
            if ((g->CategoryMask & dynCol) == 0u) return false;
            return g->CollisionMask == 0u || (dynCat & g->CollisionMask) != 0u;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsNearStatic(long px, long py, long effR, long effR2, StaticGeom* g)
        {
            if (g->Shape == DXPhysicalShape.Circle)
            {
                long dx = px - g->Px, dy = py - g->Py;
                long sumR = effR + g->RadiusQ16;
                return dx * dx + dy * dy <= sumR * sumR;
            }
            if (g->AngleDegQ16 == 0)
            {
                long clx = px < g->MinX ? g->MinX : (px > g->MaxX ? g->MaxX : px);
                long cly = py < g->MinY ? g->MinY : (py > g->MaxY ? g->MaxY : py);
                long dx = px - clx, dy = py - cly;
                return dx * dx + dy * dy <= effR2;
            }
            long rx = px - g->Px, ry = py - g->Py;
            long lx = (rx * g->CosQ16 + ry * g->SinQ16) >> FixedMath.Shift;
            long ly = (-rx * g->SinQ16 + ry * g->CosQ16) >> FixedMath.Shift;
            long clx2 = lx < -g->HalfW ? -g->HalfW : (lx > g->HalfW ? g->HalfW : lx);
            long cly2 = ly < -g->HalfH ? -g->HalfH : (ly > g->HalfH ? g->HalfH : ly);
            long ldx = lx - clx2, ldy = ly - cly2;
            return ldx * ldx + ldy * ldy <= effR2;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ComputeStaticContact(
            long px, long py, int rad, long margin, StaticGeom* g,
            out long nx, out long ny, out long gap)
        {
            nx = 0; ny = 0; gap = 0;
            long effR = rad + margin;

            if (g->Shape == DXPhysicalShape.Circle)
            {
                long sumR = rad + g->RadiusQ16;
                long effD = sumR + margin;
                long dx = px - g->Px, dy = py - g->Py;
                if (dx >= effD || dx <= -effD || dy >= effD || dy <= -effD) return false;
                long d2 = dx * dx + dy * dy;
                if (d2 >= effD * effD) return false;
                if (d2 == 0) { nx = FixedMath.One; ny = 0; gap = -sumR; return true; }
                long d = FixedMath.ISqrt64((ulong)d2);
                if (d <= 0) return false;
                nx = (dx << FixedMath.Shift) / d;
                ny = (dy << FixedMath.Shift) / d;
                gap = d - sumR;
                return true;
            }

            if (g->AngleDegQ16 == 0)
            {
                if (px + effR <= g->MinX || px - effR >= g->MaxX || py + effR <= g->MinY || py - effR >= g->MaxY)
                    return false;
                long clx = px < g->MinX ? g->MinX : (px > g->MaxX ? g->MaxX : px);
                long cly = py < g->MinY ? g->MinY : (py > g->MaxY ? g->MaxY : py);
                long dx = px - clx, dy = py - cly;
                if (dx == 0 && dy == 0)
                {
                    long dl = px - g->MinX, dr = g->MaxX - px, dt = py - g->MinY, db = g->MaxY - py;
                    long m = dl; int ax = 0;
                    if (dr < m) { m = dr; ax = 1; }
                    if (dt < m) { m = dt; ax = 2; }
                    if (db < m) { m = db; ax = 3; }
                    gap = -(m + rad);
                    if (ax == 0) { nx = -FixedMath.One; ny = 0; }
                    else if (ax == 1) { nx = FixedMath.One; ny = 0; }
                    else if (ax == 2) { nx = 0; ny = -FixedMath.One; }
                    else { nx = 0; ny = FixedMath.One; }
                    return true;
                }
                long d2 = dx * dx + dy * dy;
                if (d2 >= effR * effR) return false;
                long d = FixedMath.ISqrt64((ulong)d2);
                if (d <= 0) return false;
                nx = (dx << FixedMath.Shift) / d;
                ny = (dy << FixedMath.Shift) / d;
                gap = d - rad;
                return true;
            }
            else
            {
                // Rotated OBB in local frame
                if (px + effR <= g->MinX || px - effR >= g->MaxX || py + effR <= g->MinY || py - effR >= g->MaxY)
                    return false;
                long rx = px - g->Px, ry = py - g->Py;
                long lx = (rx * g->CosQ16 + ry * g->SinQ16) >> FixedMath.Shift;
                long ly = (-rx * g->SinQ16 + ry * g->CosQ16) >> FixedMath.Shift;
                long clx = lx < -g->HalfW ? -g->HalfW : (lx > g->HalfW ? g->HalfW : lx);
                long cly = ly < -g->HalfH ? -g->HalfH : (ly > g->HalfH ? g->HalfH : ly);
                long ldx = lx - clx, ldy = ly - cly;
                long lnx, lny;
                if (ldx == 0 && ldy == 0)
                {
                    long dl = lx + g->HalfW, dr = g->HalfW - lx, dt = ly + g->HalfH, db = g->HalfH - ly;
                    long m = dl; int ax = 0;
                    if (dr < m) { m = dr; ax = 1; }
                    if (dt < m) { m = dt; ax = 2; }
                    if (db < m) { m = db; ax = 3; }
                    gap = -(m + rad);
                    if (ax == 0) { lnx = -FixedMath.One; lny = 0; }
                    else if (ax == 1) { lnx = FixedMath.One; lny = 0; }
                    else if (ax == 2) { lnx = 0; lny = -FixedMath.One; }
                    else { lnx = 0; lny = FixedMath.One; }
                }
                else
                {
                    long d2 = ldx * ldx + ldy * ldy;
                    if (d2 >= effR * effR) return false;
                    long d = FixedMath.ISqrt64((ulong)d2);
                    if (d <= 0) return false;
                    lnx = (ldx << FixedMath.Shift) / d;
                    lny = (ldy << FixedMath.Shift) / d;
                    gap = d - rad;
                }
                // Rotate normal back to world frame
                nx = (lnx * g->CosQ16 - lny * g->SinQ16) >> FixedMath.Shift;
                ny = (lnx * g->SinQ16 + lny * g->CosQ16) >> FixedMath.Shift;
                return true;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SolveStaticFused(
            long px, long py, ref long vx, ref long vy, ref long bx, ref long by,
            int rad, uint dynCat, uint dynCol, long margin, long dtQ24,
            int s0, int s1, int* pStatIdx, StaticGeom* pStats)
        {
            for (int k = s0; k < s1; k++)
            {
                StaticGeom* g = pStats + pStatIdx[k];
                if (!CanCollideWithStatic(dynCat, dynCol, g)) continue;
                if (!ComputeStaticContact(px, py, rad, margin, g, out long nx, out long ny, out long gap))
                    continue;

                long vn = (vx * nx + vy * ny) >> FixedMath.Shift;
                long allowInward = gap > 0 ? -(gap * 12L) : 0L;
                if (vn < allowInward)
                {
                    long corr = allowInward - vn;
                    vx += (corr * nx) >> FixedMath.Shift;
                    vy += (corr * ny) >> FixedMath.Shift;
                }

                long totDispN = ((((vx * dtQ24) >> FixedMath.Q24) + bx) * nx + (((vy * dtQ24) >> FixedMath.Q24) + by) * ny) >> FixedMath.Shift;
                long err = (-gap) - totDispN;
                if (err > 0)
                {
                    bx += (err * nx) >> FixedMath.Shift;
                    by += (err * ny) >> FixedMath.Shift;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SweptClampStatics(
            long oldPx, long oldPy, ref long px, ref long py, ref long vx, ref long vy,
            int rad, uint dynCat, uint dynCol,
            int* pStatStart, int* pStatIdx, StaticGeom* pStats)
        {
            int cx = (int)(oldPx >> FixedMath.Shift);
            int cy = (int)(oldPy >> FixedMath.Shift);
            if ((uint)cx >= GridW) cx = cx < 0 ? 0 : GridW - 1;
            if ((uint)cy >= GridH) cy = cy < 0 ? 0 : GridH - 1;
            int cid = (cy << 9) | cx;
            int s0 = pStatStart[cid], s1 = pStatStart[cid + 1];
            if (s0 >= s1) return;

            for (int pass = 0; pass < 2; pass++)
            {
                bool anyHit = false;
                for (int k = s0; k < s1; k++)
                {
                    StaticGeom* g = pStats + pStatIdx[k];
                    if (!CanCollideWithStatic(dynCat, dynCol, g)) continue;

                    if (g->Shape == DXPhysicalShape.Rectangle && g->AngleDegQ16 == 0)
                    {
                        long exMinX = (long)g->MinX - rad;
                        long exMaxX = (long)g->MaxX + rad;
                        long exMinY = (long)g->MinY - rad;
                        long exMaxY = (long)g->MaxY + rad;

                        long segMinX = oldPx < px ? oldPx : px;
                        long segMaxX = oldPx > px ? oldPx : px;
                        if (segMaxX <= exMinX || segMinX >= exMaxX) continue;
                        long segMinY = oldPy < py ? oldPy : py;
                        long segMaxY = oldPy > py ? oldPy : py;
                        if (segMaxY <= exMinY || segMinY >= exMaxY) continue;

                        bool wasLeft = oldPx <= g->MinX;
                        bool wasRight = oldPx >= g->MaxX;
                        bool wasTop = oldPy <= g->MinY;
                        bool wasBottom = oldPy >= g->MaxY;

                        if (wasLeft || wasRight || wasTop || wasBottom)
                        {
                            long dx = px - oldPx, dy = py - oldPy;
                            long tEntryX = -1, tEntryY = -1;
                            long tExitX = (1L << 20) + 1, tExitY = (1L << 20) + 1;
                            bool hitPossible = true;

                            if (dx > 0) { tEntryX = ((exMinX - oldPx) << 20) / dx; tExitX = ((exMaxX - oldPx) << 20) / dx; }
                            else if (dx < 0) { tEntryX = ((exMaxX - oldPx) << 20) / dx; tExitX = ((exMinX - oldPx) << 20) / dx; }
                            else if (oldPx <= exMinX || oldPx >= exMaxX) hitPossible = false;

                            if (hitPossible)
                            {
                                if (dy > 0) { tEntryY = ((exMinY - oldPy) << 20) / dy; tExitY = ((exMaxY - oldPy) << 20) / dy; }
                                else if (dy < 0) { tEntryY = ((exMaxY - oldPy) << 20) / dy; tExitY = ((exMinY - oldPy) << 20) / dy; }
                                else if (oldPy <= exMinY || oldPy >= exMaxY) hitPossible = false;
                            }

                            if (hitPossible)
                            {
                                long tEnter = tEntryX > tEntryY ? tEntryX : tEntryY;
                                long tLeave = tExitX < tExitY ? tExitX : tExitY;
                                if (tEnter <= tLeave && tLeave >= 0 && tEnter <= (1L << 20))
                                {
                                    if (tEntryX >= tEntryY)
                                    {
                                        if (wasLeft && px > exMinX) { px = exMinX; if (vx > 0) vx = 0; anyHit = true; }
                                        else if (wasRight && px < exMaxX) { px = exMaxX; if (vx < 0) vx = 0; anyHit = true; }
                                        else if (wasTop && py > exMinY) { py = exMinY; if (vy > 0) vy = 0; anyHit = true; }
                                        else if (wasBottom && py < exMaxY) { py = exMaxY; if (vy < 0) vy = 0; anyHit = true; }
                                    }
                                    else
                                    {
                                        if (wasTop && py > exMinY) { py = exMinY; if (vy > 0) vy = 0; anyHit = true; }
                                        else if (wasBottom && py < exMaxY) { py = exMaxY; if (vy < 0) vy = 0; anyHit = true; }
                                        else if (wasLeft && px > exMinX) { px = exMinX; if (vx > 0) vx = 0; anyHit = true; }
                                        else if (wasRight && px < exMaxX) { px = exMaxX; if (vx < 0) vx = 0; anyHit = true; }
                                    }
                                }
                            }
                        }

                        long clx = px < g->MinX ? g->MinX : (px > g->MaxX ? g->MaxX : px);
                        long cly = py < g->MinY ? g->MinY : (py > g->MaxY ? g->MaxY : py);
                        long cdx = px - clx, cdy = py - cly;
                        if (cdx == 0 && cdy == 0)
                        {
                            if (wasLeft) { px = exMinX; if (vx > 0) vx = 0; }
                            else if (wasRight) { px = exMaxX; if (vx < 0) vx = 0; }
                            else if (wasTop) { py = exMinY; if (vy > 0) vy = 0; }
                            else if (wasBottom) { py = exMaxY; if (vy < 0) vy = 0; }
                            else
                            {
                                long dl = px - g->MinX, dr = g->MaxX - px, dt = py - g->MinY, db = g->MaxY - py;
                                long m = dl; int ax = 0;
                                if (dr < m) { m = dr; ax = 1; }
                                if (dt < m) { m = dt; ax = 2; }
                                if (db < m) { ax = 3; }
                                if (ax == 0) px = exMinX; else if (ax == 1) px = exMaxX; else if (ax == 2) py = exMinY; else py = exMaxY;
                            }
                            anyHit = true;
                        }
                        else
                        {
                            long d2 = cdx * cdx + cdy * cdy;
                            if (d2 < (long)rad * rad)
                            {
                                long d = FixedMath.ISqrt64((ulong)d2);
                                if (d > 0)
                                {
                                    long nx = (cdx << FixedMath.Shift) / d, ny = (cdy << FixedMath.Shift) / d;
                                    long pen = rad - d + 1;
                                    px += (pen * nx) >> FixedMath.Shift;
                                    py += (pen * ny) >> FixedMath.Shift;
                                    long vn = (vx * nx + vy * ny) >> FixedMath.Shift;
                                    if (vn < 0) { vx -= (vn * nx) >> FixedMath.Shift; vy -= (vn * ny) >> FixedMath.Shift; }
                                    anyHit = true;
                                }
                            }
                        }
                    }
                    else
                    {
                        // Static Circle or Rotated Static OBB
                        if (ComputeStaticContact(px, py, rad, 0L, g, out long nx, out long ny, out long gap) && gap < 0)
                        {
                            long pen = -gap + 1;
                            px += (pen * nx) >> FixedMath.Shift;
                            py += (pen * ny) >> FixedMath.Shift;
                            long vn = (vx * nx + vy * ny) >> FixedMath.Shift;
                            if (vn < 0) { vx -= (vn * nx) >> FixedMath.Shift; vy -= (vn * ny) >> FixedMath.Shift; }
                            anyHit = true;
                        }
                    }
                }
                if (!anyHit) break;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SolvePrecomputedStatic(
            StaticContact* c, int* sVx, int* sVy, int* sBx, int* sBy, long dtQ24)
        {
            int i = c->BodyIdx;
            long vx = sVx[i], vy = sVy[i], bx = sBx[i], by = sBy[i];
            long nx = c->Nx, ny = c->Ny;
            long vn = (vx * nx + vy * ny) >> FixedMath.Shift;
            long allowInward = c->AllowInward;
            if (vn < allowInward)
            {
                long corr = allowInward - vn;
                vx += (corr * nx) >> FixedMath.Shift;
                vy += (corr * ny) >> FixedMath.Shift;
                sVx[i] = (int)vx;
                sVy[i] = (int)vy;
            }

            long totDispN = ((((vx * dtQ24) >> FixedMath.Q24) + bx) * nx + (((vy * dtQ24) >> FixedMath.Q24) + by) * ny) >> FixedMath.Shift;
            long err = (long)c->NegGap - totDispN;
            if (err > 0)
            {
                sBx[i] = (int)(bx + ((err * nx) >> FixedMath.Shift));
                sBy[i] = (int)(by + ((err * ny) >> FixedMath.Shift));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SolvePrecomputedDyn(
            DynContact* c, int* sVx, int* sVy, int* sBx, int* sBy, long omega, long dtQ24)
        {
            int a = c->A, b = c->B;
            long nx = c->Nx, ny = c->Ny;
            long wa = c->WaQ24;
            long wb = FixedMath.OneQ24 - wa;

            long rvx = (long)sVx[b] - sVx[a];
            long rvy = (long)sVy[b] - sVy[a];
            long vn = (rvx * nx + rvy * ny) >> FixedMath.Shift;
            long allowInward = c->AllowInward;
            if (vn < allowInward)
            {
                long jn = allowInward - vn;
                long dva = (jn * wa) >> FixedMath.Q24;
                long dvb = (jn * wb) >> FixedMath.Q24;
                sVx[a] -= (int)((dva * nx) >> FixedMath.Shift);
                sVy[a] -= (int)((dva * ny) >> FixedMath.Shift);
                sVx[b] += (int)((dvb * nx) >> FixedMath.Shift);
                sVy[b] += (int)((dvb * ny) >> FixedMath.Shift);
                rvx = (long)sVx[b] - sVx[a];
                rvy = (long)sVy[b] - sVy[a];
            }

            long relDispX = ((rvx * dtQ24) >> FixedMath.Q24) + ((long)sBx[b] - sBx[a]);
            long relDispY = ((rvy * dtQ24) >> FixedMath.Q24) + ((long)sBy[b] - sBy[a]);
            long curSep = (relDispX * nx + relDispY * ny) >> FixedMath.Shift;
            long err = (long)c->TargetSep - curSep;
            if (err > 0)
            {
                long effErr = (err * omega) >> FixedMath.Shift;
                long dba = (effErr * wa) >> FixedMath.Q24;
                long dbb = (effErr * wb) >> FixedMath.Q24;
                sBx[a] -= (int)((dba * nx) >> FixedMath.Shift);
                sBy[a] -= (int)((dba * ny) >> FixedMath.Shift);
                sBx[b] += (int)((dbb * nx) >> FixedMath.Shift);
                sBy[b] += (int)((dbb * ny) >> FixedMath.Shift);
            }
        }

        private void ResolveLargeFused(long margin, long slop, long bias, long omega, long dtQ24)
        {
            fixed (int* sPx = _sPx, sPy = _sPy, sVx = _sVx, sVy = _sVy, sBx = _sBx, sBy = _sBy, sRad = _sRad, sMass = _sMass,
                   pCellStart = _cellStart, pCellCnt = _cellCounts, pStatStart = _statStart, pStatIdx = _statIndices)
            fixed (uint* sCat = _sCat, sCol = _sCol)
            fixed (StaticGeom* pStats = _statics)
            {
                for (int li = 0; li < _largeCount; li++)
                {
                    ref BodySlot sa = ref _slots[_largeSlots[li]];
                    long pxa = sa.Px, pya = sa.Py, vxa = sa.Vx, vya = sa.Vy, bxa = _largeBx[li], bya = _largeBy[li];
                    int ra = sa.RadiusQ16;
                    long ma = sa.MassQ8;
                    uint catA = sa.CategoryMask, colA = sa.CollisionMask;

                    int span = (int)((ra + FixedMath.HalfCellQ16 + margin) >> FixedMath.Shift) + 1;
                    int cx = (int)(pxa >> FixedMath.Shift), cy = (int)(pya >> FixedMath.Shift);
                    int x0 = Math.Max(0, cx - span), x1 = Math.Min(GridW - 1, cx + span);
                    int y0 = Math.Max(0, cy - span), y1 = Math.Min(GridH - 1, cy + span);

                    int cidC = (Math.Max(0, Math.Min(GridH - 1, cy)) << 9) | Math.Max(0, Math.Min(GridW - 1, cx));
                    if (pStatStart[cidC] < pStatStart[cidC + 1])
                        SolveStaticFused(pxa, pya, ref vxa, ref vya, ref bxa, ref bya, ra, catA, colA, margin, dtQ24, pStatStart[cidC], pStatStart[cidC + 1], pStatIdx, pStats);

                    for (int nyCell = y0; nyCell <= y1; nyCell++)
                    {
                        int rowBase = nyCell << 9;
                        for (int nxCell = x0; nxCell <= x1; nxCell++)
                        {
                            int cid = rowBase | nxCell;
                            int cnt = pCellCnt[cid];
                            if (cnt == 0) continue;
                            int j0 = pCellStart[cid], j1 = j0 + cnt;
                            for (int b = j0; b < j1; b++)
                            {
                                if ((catA & sCol[b]) == 0u || (sCat[b] & colA) == 0u) continue;
                                long sumR = (long)ra + sRad[b];
                                long effD = sumR + margin;
                                long dx = (long)sPx[b] - pxa;
                                if (dx >= effD || dx <= -effD) continue;
                                long dy = (long)sPy[b] - pya;
                                if (dy >= effD || dy <= -effD) continue;
                                long d2 = dx * dx + dy * dy;
                                if (d2 >= effD * effD) continue;

                                long dist = d2 == 0 ? 0 : FixedMath.ISqrt64((ulong)d2);
                                long nx = dist == 0 ? FixedMath.One : (dx << FixedMath.Shift) / dist;
                                long ny = dist == 0 ? 0 : (dy << FixedMath.Shift) / dist;
                                long mb = sMass[b];
                                long wa = (mb << FixedMath.Q24) / (ma + mb);
                                long wb = FixedMath.OneQ24 - wa;
                                long gap = dist - sumR;

                                long allowInward = gap > 0 ? -(gap * 12L) : 0L;
                                long rvx = (long)sVx[b] - vxa, rvy = (long)sVy[b] - vya;
                                long vn = (rvx * nx + rvy * ny) >> FixedMath.Shift;
                                if (vn < allowInward)
                                {
                                    long jn = allowInward - vn;
                                    long dva = (jn * wa) >> FixedMath.Q24, dvb = (jn * wb) >> FixedMath.Q24;
                                    vxa -= (dva * nx) >> FixedMath.Shift; vya -= (dva * ny) >> FixedMath.Shift;
                                    sVx[b] += (int)((dvb * nx) >> FixedMath.Shift); sVy[b] += (int)((dvb * ny) >> FixedMath.Shift);
                                    rvx = (long)sVx[b] - vxa; rvy = (long)sVy[b] - vya;
                                }

                                long targetSep = gap < -slop ? (((-gap - slop) * bias) >> FixedMath.Shift) : (gap > 0 ? -gap : 0L);
                                long relDispX = ((rvx * dtQ24) >> FixedMath.Q24) + ((long)sBx[b] - bxa);
                                long relDispY = ((rvy * dtQ24) >> FixedMath.Q24) + ((long)sBy[b] - bya);
                                long err = targetSep - ((relDispX * nx + relDispY * ny) >> FixedMath.Shift);
                                if (err > 0)
                                {
                                    long effErr = (err * omega) >> FixedMath.Shift;
                                    long dba = (effErr * wa) >> FixedMath.Q24, dbb = (effErr * wb) >> FixedMath.Q24;
                                    bxa -= (dba * nx) >> FixedMath.Shift; bya -= (dba * ny) >> FixedMath.Shift;
                                    sBx[b] += (int)((dbb * nx) >> FixedMath.Shift); sBy[b] += (int)((dbb * ny) >> FixedMath.Shift);
                                }
                            }
                        }
                    }

                    for (int lj = li + 1; lj < _largeCount; lj++)
                    {
                        ref BodySlot sb = ref _slots[_largeSlots[lj]];
                        if ((catA & sb.CollisionMask) == 0u || (sb.CategoryMask & colA) == 0u) continue;
                        long sumR = (long)ra + sb.RadiusQ16;
                        long effD = sumR + margin;
                        long dx = (long)sb.Px - pxa, dy = (long)sb.Py - pya;
                        if (dx >= effD || dx <= -effD || dy >= effD || dy <= -effD) continue;
                        long d2 = dx * dx + dy * dy;
                        if (d2 >= effD * effD) continue;
                        long dist = d2 == 0 ? 0 : FixedMath.ISqrt64((ulong)d2);
                        long nx = dist == 0 ? FixedMath.One : (dx << FixedMath.Shift) / dist;
                        long ny = dist == 0 ? 0 : (dy << FixedMath.Shift) / dist;
                        long mb = sb.MassQ8;
                        long wa = (mb << FixedMath.Q24) / (ma + mb);
                        long wb = FixedMath.OneQ24 - wa;
                        long gap = dist - sumR;

                        long allowInward = gap > 0 ? -(gap * 12L) : 0L;
                        long rvx = (long)sb.Vx - vxa, rvy = (long)sb.Vy - vya;
                        long vn = (rvx * nx + rvy * ny) >> FixedMath.Shift;
                        if (vn < allowInward)
                        {
                            long jn = allowInward - vn;
                            long dva = (jn * wa) >> FixedMath.Q24, dvb = (jn * wb) >> FixedMath.Q24;
                            vxa -= (dva * nx) >> FixedMath.Shift; vya -= (dva * ny) >> FixedMath.Shift;
                            sb.Vx += (int)((dvb * nx) >> FixedMath.Shift); sb.Vy += (int)((dvb * ny) >> FixedMath.Shift);
                            rvx = (long)sb.Vx - vxa; rvy = (long)sb.Vy - vya;
                        }

                        long targetSep = gap < -slop ? (((-gap - slop) * bias) >> FixedMath.Shift) : (gap > 0 ? -gap : 0L);
                        long relDispX = ((rvx * dtQ24) >> FixedMath.Q24) + ((long)_largeBx[lj] - bxa);
                        long relDispY = ((rvy * dtQ24) >> FixedMath.Q24) + ((long)_largeBy[lj] - bya);
                        long err = targetSep - ((relDispX * nx + relDispY * ny) >> FixedMath.Shift);
                        if (err > 0)
                        {
                            long effErr = (err * omega) >> FixedMath.Shift;
                            long dba = (effErr * wa) >> FixedMath.Q24, dbb = (effErr * wb) >> FixedMath.Q24;
                            bxa -= (dba * nx) >> FixedMath.Shift; bya -= (dba * ny) >> FixedMath.Shift;
                            _largeBx[lj] += (int)((dbb * nx) >> FixedMath.Shift); _largeBy[lj] += (int)((dbb * ny) >> FixedMath.Shift);
                        }
                    }

                    if (pStatStart[cidC] < pStatStart[cidC + 1])
                        SolveStaticFused(pxa, pya, ref vxa, ref vya, ref bxa, ref bya, ra, catA, colA, margin, dtQ24, pStatStart[cidC], pStatStart[cidC + 1], pStatIdx, pStats);

                    sa.Vx = (int)vxa; sa.Vy = (int)vya;
                    _largeBx[li] = (int)bxa; _largeBy[li] = (int)bya;
                }
            }
        }

        private void ResolveDynamicRectsFused(long margin, long slop, long bias, long omega, long dtQ24)
        {
            // Typically 0 on Survival maps, 1..5 on Campaign TrainCarriage maps (mass=1000 OBBs).
            fixed (int* sPx = _sPx, sPy = _sPy, sVx = _sVx, sVy = _sVy, sBx = _sBx, sBy = _sBy, sRad = _sRad,
                   pCellStart = _cellStart, pCellCnt = _cellCounts)
            fixed (uint* sCat = _sCat, sCol = _sCol)
            {
                for (int ri = 0; ri < _dynRectCount; ri++)
                {
                    ref BodySlot sr = ref _slots[_dynRectSlots[ri]];
                    if (!sr.Alive || sr.CollisionMask == 0u) continue;

                    StaticGeom obb = default;
                    obb.Shape = DXPhysicalShape.Rectangle;
                    obb.Px = sr.Px;
                    obb.Py = sr.Py;
                    obb.HalfW = sr.HalfWQ16;
                    obb.HalfH = sr.HalfHQ16;
                    obb.AngleDegQ16 = sr.AngleDegQ16;
                    if (sr.AngleDegQ16 == 0)
                    {
                        obb.SinQ16 = 0; obb.CosQ16 = FixedMath.One;
                        obb.MinX = sr.Px - sr.HalfWQ16; obb.MaxX = sr.Px + sr.HalfWQ16;
                        obb.MinY = sr.Py - sr.HalfHQ16; obb.MaxY = sr.Py + sr.HalfHQ16;
                    }
                    else
                    {
                        FixedMath.SinCosDegQ16(sr.AngleDegQ16, out obb.SinQ16, out obb.CosQ16);
                        long ac = Math.Abs(obb.CosQ16), aS = Math.Abs(obb.SinQ16);
                        int ex = (int)(((long)sr.HalfWQ16 * ac + (long)sr.HalfHQ16 * aS) >> FixedMath.Shift);
                        int ey = (int)(((long)sr.HalfWQ16 * aS + (long)sr.HalfHQ16 * ac) >> FixedMath.Shift);
                        obb.MinX = sr.Px - ex; obb.MaxX = sr.Px + ex;
                        obb.MinY = sr.Py - ey; obb.MaxY = sr.Py + ey;
                    }

                    int x0 = Math.Max(0, (obb.MinX >> FixedMath.Shift) - 1);
                    int x1 = Math.Min(GridW - 1, (obb.MaxX >> FixedMath.Shift) + 1);
                    int y0 = Math.Max(0, (obb.MinY >> FixedMath.Shift) - 1);
                    int y1 = Math.Min(GridH - 1, (obb.MaxY >> FixedMath.Shift) + 1);

                    for (int cy = y0; cy <= y1; cy++)
                    {
                        int rowBase = cy << 9;
                        for (int cx = x0; cx <= x1; cx++)
                        {
                            int cid = rowBase | cx;
                            int cnt = pCellCnt[cid];
                            if (cnt == 0) continue;
                            int j0 = pCellStart[cid], j1 = j0 + cnt;
                            for (int b = j0; b < j1; b++)
                            {
                                if ((sr.CategoryMask & sCol[b]) == 0u || (sCat[b] & sr.CollisionMask) == 0u) continue;
                                if (!ComputeStaticContact(sPx[b], sPy[b], sRad[b], margin, &obb, out long nx, out long ny, out long gap))
                                    continue;

                                long vn = (((long)sVx[b] - sr.Vx) * nx + ((long)sVy[b] - sr.Vy) * ny) >> FixedMath.Shift;
                                long allowInward = gap > 0 ? -(gap * 12L) : 0L;
                                if (vn < allowInward)
                                {
                                    long corr = allowInward - vn;
                                    sVx[b] += (int)((corr * nx) >> FixedMath.Shift);
                                    sVy[b] += (int)((corr * ny) >> FixedMath.Shift);
                                }
                                long totDispN = ((((long)sVx[b] * dtQ24) >> FixedMath.Q24) + sBx[b]) * nx
                                              + ((((long)sVy[b] * dtQ24) >> FixedMath.Q24) + sBy[b]) * ny;
                                long err = (-gap) - (totDispN >> FixedMath.Shift);
                                if (err > 0)
                                {
                                    sBx[b] += (int)((err * nx) >> FixedMath.Shift);
                                    sBy[b] += (int)((err * ny) >> FixedMath.Shift);
                                }
                            }
                        }
                    }

                    // Also resolve OBB against large dynamic circles (Giants/Mutants on railway tracks)
                    for (int li = 0; li < _largeCount; li++)
                    {
                        ref BodySlot sl = ref _slots[_largeSlots[li]];
                        if ((sr.CategoryMask & sl.CollisionMask) == 0u || (sl.CategoryMask & sr.CollisionMask) == 0u) continue;
                        if (!ComputeStaticContact(sl.Px, sl.Py, sl.RadiusQ16, margin, &obb, out long nx, out long ny, out long gap))
                            continue;
                        long vn = (((long)sl.Vx - sr.Vx) * nx + ((long)sl.Vy - sr.Vy) * ny) >> FixedMath.Shift;
                        long allowInward = gap > 0 ? -(gap * 12L) : 0L;
                        if (vn < allowInward)
                        {
                            long corr = allowInward - vn;
                            sl.Vx += (int)((corr * nx) >> FixedMath.Shift);
                            sl.Vy += (int)((corr * ny) >> FixedMath.Shift);
                        }
                        long totDispN = ((((long)sl.Vx * dtQ24) >> FixedMath.Q24) + _largeBx[li]) * nx
                                      + ((((long)sl.Vy * dtQ24) >> FixedMath.Q24) + _largeBy[li]) * ny;
                        long err = (-gap) - (totDispN >> FixedMath.Shift);
                        if (err > 0)
                        {
                            _largeBx[li] += (int)((err * nx) >> FixedMath.Shift);
                            _largeBy[li] += (int)((err * ny) >> FixedMath.Shift);
                        }
                    }
                }
            }
        }

        // =========================================================================
        // DETERMINISTIC SPATIAL QUERIES (RayCast / Area / Radius / Nearest)
        // =========================================================================

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool SegmentIntersectsAabb(
            long ax, long ay, long bx, long by,
            long minX, long minY, long maxX, long maxY,
            out long hitTQ20)
        {
            hitTQ20 = 0;
            long dx = bx - ax, dy = by - ay;
            long tMin = 0L, tMax = 1L << 20;

            if (dx == 0)
            {
                if (ax < minX || ax > maxX) return false;
            }
            else
            {
                long t1 = ((minX - ax) << 20) / dx;
                long t2 = ((maxX - ax) << 20) / dx;
                if (t1 > t2) { long tmp = t1; t1 = t2; t2 = tmp; }
                if (t1 > tMin) tMin = t1;
                if (t2 < tMax) tMax = t2;
                if (tMin > tMax) return false;
            }

            if (dy == 0)
            {
                if (ay < minY || ay > maxY) return false;
            }
            else
            {
                long t1 = ((minY - ay) << 20) / dy;
                long t2 = ((maxY - ay) << 20) / dy;
                if (t1 > t2) { long tmp = t1; t1 = t2; t2 = tmp; }
                if (t1 > tMin) tMin = t1;
                if (t2 < tMax) tMax = t2;
                if (tMin > tMax) return false;
            }

            hitTQ20 = tMin;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool SegmentIntersectsCircle(
            long ax, long ay, long bx, long by,
            long cx, long cy, long r,
            out long hitTQ20)
        {
            hitTQ20 = 0;
            long fx = ax - cx, fy = ay - cy;
            long r2 = r * r;
            long f2 = fx * fx + fy * fy;
            if (f2 <= r2)
            {
                hitTQ20 = 0;
                return true;
            }
            long dx = bx - ax, dy = by - ay;
            long a = dx * dx + dy * dy;
            if (a == 0) return false;

            // Closest point projection parameter t = -(f · d) / (d · d)
            long bHalf = fx * dx + fy * dy; // negative when heading toward circle
            if (bHalf >= 0) return false;

            // Exact discriminant check: bHalf^2 - a * (f2 - r2) >= 0 (scaled to avoid int64 overflow)
            // Shift down by 16 bits (each term is Q32 -> Q16; product <= 10^14 safe in int64 for segment <= 600 cells)
            long aS = a >> 16;
            long bS = bHalf >> 16;
            long cS = (f2 - r2) >> 16;
            if (aS <= 0)
            {
                // Very short segment: check endpoint B inside circle
                long ex = bx - cx, ey = by - cy;
                if (ex * ex + ey * ey <= r2) { hitTQ20 = 1L << 20; return true; }
                return false;
            }
            long disc = bS * bS - aS * cS;
            if (disc < 0) return false;
            long sqrtDisc = FixedMath.ISqrt64((ulong)disc);
            long tNum = (-bS) - sqrtDisc;
            if (tNum < 0) tNum = 0;
            if (tNum > aS) return false;
            hitTQ20 = (tNum << 20) / aS;
            return true;
        }

        private static bool SegmentIntersectsStatic(long ax, long ay, long bx, long by, in StaticGeom g, long sweepQ16, out long hitTQ20)
        {
            if (g.Shape == DXPhysicalShape.Circle)
                return SegmentIntersectsCircle(ax, ay, bx, by, g.Px, g.Py, g.RadiusQ16 + sweepQ16, out hitTQ20);

            if (g.AngleDegQ16 == 0)
                return SegmentIntersectsAabb(ax, ay, bx, by, g.MinX - sweepQ16, g.MinY - sweepQ16, g.MaxX + sweepQ16, g.MaxY + sweepQ16, out hitTQ20);

            // Transform segment endpoints into OBB local frame
            long dax = ax - g.Px, day = ay - g.Py;
            long dbx = bx - g.Px, dby = by - g.Py;
            long lax = (dax * g.CosQ16 + day * g.SinQ16) >> FixedMath.Shift;
            long lay = (-dax * g.SinQ16 + day * g.CosQ16) >> FixedMath.Shift;
            long lbx = (dbx * g.CosQ16 + dby * g.SinQ16) >> FixedMath.Shift;
            long lby = (-dbx * g.SinQ16 + dby * g.CosQ16) >> FixedMath.Shift;
            return SegmentIntersectsAabb(lax, lay, lbx, lby, -g.HalfW - sweepQ16, -g.HalfH - sweepQ16, g.HalfW + sweepQ16, g.HalfH + sweepQ16, out hitTQ20);
        }

        /// <summary>
        /// Deterministic segment raycast returning the closest hit DXPhysicBody matching (CategoryMask &amp; mask) != 0,
        /// breaking exact distance ties by ascending EntityId / CreationSeq.
        /// </summary>
        public DXPhysicBody RayCastBody(PointF a, PointF b, uint mask, out float hitFraction, float sweepRadius = 0f)
        {
            hitFraction = 1f;
            if (mask == 0u) return null;
            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive;
            long qt0 = samplePerf ? Stopwatch.GetTimestamp() : 0L;
            try
            {
                return RayCastBodyCore(a, b, mask, sweepRadius, out hitFraction);
            }
            finally
            {
                if (samplePerf)
                {
                    Interlocked.Add(ref _diagQueryTicks, Stopwatch.GetTimestamp() - qt0);
                    Interlocked.Increment(ref _diagQueryCount);
                }
            }
        }

        private DXPhysicBody RayCastBodyCore(PointF a, PointF b, uint mask, float sweepRadius, out float hitFraction)
        {
            hitFraction = 1f;
            RebuildStaticGridIfNeeded();

            long ax = FixedMath.FloatToQ16(a.X), ay = FixedMath.FloatToQ16(a.Y);
            long bx = FixedMath.FloatToQ16(b.X), by = FixedMath.FloatToQ16(b.Y);
            long sweepQ16 = sweepRadius > 0f ? FixedMath.FloatToQ16(sweepRadius) : 0L;

            long minX = (ax < bx ? ax : bx) - sweepQ16;
            long maxX = (ax > bx ? ax : bx) + sweepQ16;
            long minY = (ay < by ? ay : by) - sweepQ16;
            long maxY = (ay > by ? ay : by) + sweepQ16;

            long bestT = (1L << 20) + 1L;
            ulong bestId = ulong.MaxValue;
            ulong bestSeq = ulong.MaxValue;
            int bestSlot = 0;

            void ConsiderHit(int slotIdx, long tQ20)
            {
                if (tQ20 > bestT) return;
                ref BodySlot s = ref _slots[slotIdx];
                if (tQ20 < bestT || s.EntityId < bestId || (s.EntityId == bestId && s.CreationSeq < bestSeq))
                {
                    bestT = tQ20;
                    bestId = s.EntityId;
                    bestSeq = s.CreationSeq;
                    bestSlot = slotIdx;
                }
            }

            // Walk cells along segment using deterministic supercover integer DDA (visits corner-clipped cells on diagonals)
            int x0 = (int)(ax >> FixedMath.Shift), y0 = (int)(ay >> FixedMath.Shift);
            int x1 = (int)(bx >> FixedMath.Shift), y1 = (int)(by >> FixedMath.Shift);

            int steps = Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0));
            if (steps <= 0) steps = 1;
            int sweepPadCells = sweepQ16 > 0L ? (int)((sweepQ16 + FixedMath.One - 1L) >> FixedMath.Shift) : 0;
            int dynNeighborPad = 1 + sweepPadCells;

            bool useDynGrid = (mask & ~1u) != 0u && _dynQueryGridValid;

            void VisitCell(int cx, int cy)
            {
                if (cx < 0) cx = 0; else if (cx >= GridW) cx = GridW - 1;
                if (cy < 0) cy = 0; else if (cy >= GridH) cy = GridH - 1;
                int cid = (cy << 9) | cx;

                // 1. Statics in this cell (already padded by 2 cells!)
                int s0 = _statStart[cid], s1 = _statStart[cid + 1];
                for (int k = s0; k < s1; k++)
                {
                    ref StaticGeom g = ref _statics[_statIndices[k]];
                    if ((g.CategoryMask & mask) == 0u) continue;
                    if (g.MaxX < minX || g.MinX > maxX || g.MaxY < minY || g.MinY > maxY) continue;
                    if (SegmentIntersectsStatic(ax, ay, bx, by, in g, sweepQ16, out long tQ20))
                        ConsiderHit(g.Slot, tQ20);
                }

                // 2. Dynamic bodies in (1 + sweepPad) neighborhood when dynamic query grid is valid
                if (useDynGrid && _regularCount > 0)
                {
                    int nx0 = cx > dynNeighborPad ? cx - dynNeighborPad : 0;
                    int nx1 = cx + dynNeighborPad < GridW ? cx + dynNeighborPad : GridW - 1;
                    int ny0 = cy > dynNeighborPad ? cy - dynNeighborPad : 0;
                    int ny1 = cy + dynNeighborPad < GridH ? cy + dynNeighborPad : GridH - 1;
                    for (int ny = ny0; ny <= ny1; ny++)
                    {
                        int rb = ny << 9;
                        for (int nx = nx0; nx <= nx1; nx++)
                        {
                            int ncid = rb | nx;
                            int cnt = _cellCounts[ncid];
                            if (cnt == 0) continue;
                            int j0 = _cellStart[ncid], j1 = j0 + cnt;
                            for (int j = j0; j < j1; j++)
                            {
                                int slotIdx = _sortedToSlot[j];
                                ref BodySlot ds = ref _slots[slotIdx];
                                if (!ds.Alive || ds.Shape == DXPhysicalShape.None || (ds.CategoryMask & mask) == 0u) continue;
                                if ((ds.BodyType != DXBodyType.Dynamic && ds.BodyType != DXBodyType.Kinematic) || ds.IsLocalCosmetic || ds.Shape == DXPhysicalShape.Rectangle) continue;
                                if (SegmentIntersectsCircle(ax, ay, bx, by, ds.Px, ds.Py, ds.RadiusQ16 + sweepQ16, out long tQ20))
                                    ConsiderHit(slotIdx, tQ20);
                            }
                        }
                    }
                }
            }

            int prevCx = int.MinValue;
            int prevCy = int.MinValue;
            for (int st = 0; st <= steps; st++)
            {
                int cx = x0 + (int)(((long)(x1 - x0) * st) / steps);
                int cy = y0 + (int)(((long)(y1 - y0) * st) / steps);
                if (cx == prevCx && cy == prevCy) continue;
                if (prevCx != int.MinValue && cx != prevCx && cy != prevCy)
                {
                    // Supercover diagonal corner cells so rays clipping cell corners never skip obstacles.
                    VisitCell(prevCx, cy);
                    VisitCell(cx, prevCy);
                }
                VisitCell(cx, cy);
                prevCx = cx;
                prevCy = cy;
            }

            // Check remaining dynamic bodies (large, ungridded/delta outside Step, full-scan fallback before first Step, & dynamic rects)
            if ((mask & ~1u) != 0u)
            {
                if (useDynGrid)
                {
                    for (int li = 0; li < _largeCount; li++)
                    {
                        int slotIdx = _largeSlots[li];
                        ref BodySlot ds = ref _slots[slotIdx];
                        if (!ds.Alive || ds.Shape == DXPhysicalShape.None || (ds.CategoryMask & mask) == 0u) continue;
                        if ((ds.BodyType != DXBodyType.Dynamic && ds.BodyType != DXBodyType.Kinematic) || ds.IsLocalCosmetic || ds.Shape == DXPhysicalShape.Rectangle) continue;
                        if (SegmentIntersectsCircle(ax, ay, bx, by, ds.Px, ds.Py, ds.RadiusQ16 + sweepQ16, out long tQ20))
                            ConsiderHit(slotIdx, tQ20);
                    }
                    for (int ui = 0; ui < _onMapUngriddedDynCount; ui++)
                    {
                        int slotIdx = _onMapUngriddedDynSlots[ui];
                        ref BodySlot ds = ref _slots[slotIdx];
                        if (!ds.Alive || ds.Shape == DXPhysicalShape.None || (ds.CategoryMask & mask) == 0u) continue;
                        if ((ds.BodyType != DXBodyType.Dynamic && ds.BodyType != DXBodyType.Kinematic) || ds.IsLocalCosmetic || ds.Shape == DXPhysicalShape.Rectangle) continue;
                        if (ds.Px + ds.RadiusQ16 < minX || ds.Px - ds.RadiusQ16 > maxX || ds.Py + ds.RadiusQ16 < minY || ds.Py - ds.RadiusQ16 > maxY) continue;
                        if (SegmentIntersectsCircle(ax, ay, bx, by, ds.Px, ds.Py, ds.RadiusQ16 + sweepQ16, out long tQ20))
                            ConsiderHit(slotIdx, tQ20);
                    }
                    int deltaCnt = Volatile.Read(ref _outsideDeltaCount);
                    int[] deltaSlots = Volatile.Read(ref _outsideDeltaSlots);
                    for (int mi = 0; mi < deltaCnt; mi++)
                    {
                        int slotIdx = deltaSlots[mi];
                        ref BodySlot ds = ref _slots[slotIdx];
                        if (!ds.Alive || ds.Shape == DXPhysicalShape.None || (ds.CategoryMask & mask) == 0u) continue;
                        if ((ds.BodyType != DXBodyType.Dynamic && ds.BodyType != DXBodyType.Kinematic) || ds.IsLocalCosmetic) continue;
                        if (ds.Shape == DXPhysicalShape.Rectangle)
                        {
                            StaticGeom obb = BuildTempRectGeom(slotIdx, in ds);
                            if (obb.MaxX < minX || obb.MinX > maxX || obb.MaxY < minY || obb.MinY > maxY) continue;
                            if (SegmentIntersectsStatic(ax, ay, bx, by, in obb, sweepQ16, out long tRectQ20))
                                ConsiderHit(slotIdx, tRectQ20);
                            continue;
                        }
                        if (ds.Px + ds.RadiusQ16 < minX || ds.Px - ds.RadiusQ16 > maxX || ds.Py + ds.RadiusQ16 < minY || ds.Py - ds.RadiusQ16 > maxY) continue;
                        if (SegmentIntersectsCircle(ax, ay, bx, by, ds.Px, ds.Py, ds.RadiusQ16 + sweepQ16, out long tQ20))
                            ConsiderHit(slotIdx, tQ20);
                    }
                }
                else
                {
                    Interlocked.Increment(ref _diagFallbackFullScanCount);
                    EnsureDynamicTopologyReady();
                    var fbTopo = _dynTopoSnap;
                    int[] fbDynSlots = fbTopo.DynSlots;
                    int fbDynCnt = fbTopo.DynCount;
                    for (int i = 0; i < fbDynCnt; i++)
                    {
                        int slotIdx = fbDynSlots[i];
                        ref BodySlot ds = ref _slots[slotIdx];
                        if (!ds.Alive || ds.Shape == DXPhysicalShape.None || (ds.CategoryMask & mask) == 0u) continue;
                        if (ds.Px + ds.RadiusQ16 < minX || ds.Px - ds.RadiusQ16 > maxX || ds.Py + ds.RadiusQ16 < minY || ds.Py - ds.RadiusQ16 > maxY) continue;
                        if (SegmentIntersectsCircle(ax, ay, bx, by, ds.Px, ds.Py, ds.RadiusQ16 + sweepQ16, out long tQ20))
                            ConsiderHit(slotIdx, tQ20);
                    }
                }
                var rectTopo = _dynTopoSnap;
                int[] rectSlots = rectTopo.RectSlots;
                int rectCnt = rectTopo.RectCount;
                for (int ri = 0; ri < rectCnt; ri++)
                {
                    int slotIdx = rectSlots[ri];
                    ref BodySlot sr = ref _slots[slotIdx];
                    if (!sr.Alive || sr.Shape != DXPhysicalShape.Rectangle || (sr.CategoryMask & mask) == 0u) continue;
                    if ((sr.BodyType != DXBodyType.Dynamic && sr.BodyType != DXBodyType.Kinematic) || sr.IsLocalCosmetic) continue;
                    StaticGeom obb = BuildTempRectGeom(slotIdx, in sr);
                    if (SegmentIntersectsStatic(ax, ay, bx, by, in obb, sweepQ16, out long tQ20))
                        ConsiderHit(slotIdx, tQ20);
                }
            }

            if (bestSlot == 0) return null;
            hitFraction = bestT * (1f / (1 << 20));
            return _slots[bestSlot].ManagedBody;
        }

        private static StaticGeom BuildTempRectGeom(int slotIdx, in BodySlot sr)
        {
            StaticGeom g = default;
            g.Slot = slotIdx;
            g.Shape = DXPhysicalShape.Rectangle;
            g.Px = sr.Px;
            g.Py = sr.Py;
            g.HalfW = sr.HalfWQ16;
            g.HalfH = sr.HalfHQ16;
            g.AngleDegQ16 = sr.AngleDegQ16;
            g.CategoryMask = sr.CategoryMask;
            g.CollisionMask = sr.CollisionMask;
            g.EntityId = sr.EntityId;
            if (sr.AngleDegQ16 == 0)
            {
                g.SinQ16 = 0; g.CosQ16 = FixedMath.One;
                g.MinX = sr.Px - sr.HalfWQ16; g.MaxX = sr.Px + sr.HalfWQ16;
                g.MinY = sr.Py - sr.HalfHQ16; g.MaxY = sr.Py + sr.HalfHQ16;
            }
            else
            {
                FixedMath.SinCosDegQ16(sr.AngleDegQ16, out g.SinQ16, out g.CosQ16);
                long ac = Math.Abs(g.CosQ16), aS = Math.Abs(g.SinQ16);
                int ex = (int)(((long)sr.HalfWQ16 * ac + (long)sr.HalfHQ16 * aS) >> FixedMath.Shift);
                int ey = (int)(((long)sr.HalfWQ16 * aS + (long)sr.HalfHQ16 * ac) >> FixedMath.Shift);
                g.MinX = sr.Px - ex; g.MaxX = sr.Px + ex;
                g.MinY = sr.Py - ey; g.MaxY = sr.Py + ey;
            }
            return g;
        }

        public void QueryRadius(PointF center, float radius, uint mask, List<DXEntity> outList, int maxResults = int.MaxValue)
        {
            if (outList == null || mask == 0u) return;
            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive;
            long qt0 = samplePerf ? Stopwatch.GetTimestamp() : 0L;
            try
            {
                QueryRadiusCore(center, radius, mask, outList, maxResults);
            }
            finally
            {
                if (samplePerf)
                {
                    Interlocked.Add(ref _diagQueryTicks, Stopwatch.GetTimestamp() - qt0);
                    Interlocked.Increment(ref _diagQueryCount);
                }
            }
        }

        private void QueryRadiusCore(PointF center, float radius, uint mask, List<DXEntity> outList, int maxResults)
        {
            RebuildStaticGridIfNeeded();

            long qx = FixedMath.FloatToQ16(center.X);
            long qy = FixedMath.FloatToQ16(center.Y);
            long qr = Math.Max(0L, FixedMath.FloatToQ16(Math.Abs(radius)));
            long qr2 = qr * qr;

            int rawX0 = (int)((qx - qr) >> FixedMath.Shift) - 1;
            int rawX1 = (int)((qx + qr) >> FixedMath.Shift) + 1;
            int rawY0 = (int)((qy - qr) >> FixedMath.Shift) - 1;
            int rawY1 = (int)((qy + qr) >> FixedMath.Shift) + 1;

            int x0 = Math.Max(0, rawX0);
            int x1 = Math.Min(GridW - 1, rawX1);
            int y0 = Math.Max(0, rawY0);
            int y1 = Math.Min(GridH - 1, rawY1);

            QueryScratch scratch = GetQueryScratch();
            int stamp = scratch.BeginQuery(_nextSlot);
            int[] seenStamp = scratch.SeenStamp;
            List<int> hitSlots = scratch.HitSlots;

            // 1. Statics
            for (int cy = y0; cy <= y1; cy++)
            {
                int rb = cy << 9;
                for (int cx = x0; cx <= x1; cx++)
                {
                    int cid = rb | cx;
                    int s0 = _statStart[cid], s1 = _statStart[cid + 1];
                    for (int k = s0; k < s1; k++)
                    {
                        ref StaticGeom g = ref _statics[_statIndices[k]];
                        if ((g.CategoryMask & mask) == 0u) continue;
                        int gSlot = g.Slot;
                        if (seenStamp[gSlot] == stamp) continue;
                        fixed (StaticGeom* gp = &_statics[_statIndices[k]])
                        {
                            if (IsNearStatic(qx, qy, qr, qr2, gp))
                            {
                                seenStamp[gSlot] = stamp;
                                hitSlots.Add(gSlot);
                            }
                        }
                    }
                }
            }

            // 2. Dynamic bodies (O(K_local) persistent spatial grid + stamped delta overlay when valid)
            if ((mask & ~1u) != 0u)
            {
                bool touchesNearOffMap = _offMapNearDynCount > 0
                    && (rawX0 < -4 || rawX1 >= GridW + 4 || rawY0 < -4 || rawY1 >= GridH + 4);
                bool touchesFarOffMap = _offMapFarDynCount > 0
                    && (rawX0 < -64 || rawX1 >= GridW + 64 || rawY0 < -64 || rawY1 >= GridH + 64);
                bool useGrid = _dynQueryGridValid && !touchesNearOffMap && !touchesFarOffMap;
                if (useGrid)
                {
                    // Expand cell window by +1 cell to cover bodies that shifted across a cell boundary during Step Phase 4
                    int gx0 = Math.Max(0, rawX0 - 1);
                    int gx1 = Math.Min(GridW - 1, rawX1 + 1);
                    int gy0 = Math.Max(0, rawY0 - 1);
                    int gy1 = Math.Min(GridH - 1, rawY1 + 1);

                    for (int cy = gy0; cy <= gy1; cy++)
                    {
                        int rb = cy << 9;
                        for (int cx = gx0; cx <= gx1; cx++)
                        {
                            int cid = rb | cx;
                            int cnt = _cellCounts[cid];
                            if (cnt == 0) continue;
                            int j0 = _cellStart[cid], j1 = j0 + cnt;
                            for (int j = j0; j < j1; j++)
                            {
                                int slotIdx = _sortedToSlot[j];
                                if (seenStamp[slotIdx] == stamp) continue;
                                ref BodySlot ds = ref _slots[slotIdx];
                                if (!ds.Alive || ds.Shape == DXPhysicalShape.None || (ds.CategoryMask & mask) == 0u) continue;
                                if ((ds.BodyType != DXBodyType.Dynamic && ds.BodyType != DXBodyType.Kinematic) || ds.IsLocalCosmetic || ds.Shape == DXPhysicalShape.Rectangle) continue;
                                long sumR = qr + ds.RadiusQ16;
                                long dx = ds.Px - qx, dy = ds.Py - qy;
                                if (Math.Abs(dx) > sumR || Math.Abs(dy) > sumR) continue;
                                if (dx * dx + dy * dy <= sumR * sumR)
                                {
                                    seenStamp[slotIdx] = stamp;
                                    hitSlots.Add(slotIdx);
                                }
                            }
                        }
                    }

                    // Large dynamic circles (>0.5 radius), on-map CollisionMask==0 bodies, and bodies spawned/moved outside Step()
                    for (int li = 0; li < _largeCount; li++)
                    {
                        int slotIdx = _largeSlots[li];
                        if (seenStamp[slotIdx] == stamp) continue;
                        ref BodySlot ds = ref _slots[slotIdx];
                        if (!ds.Alive || ds.Shape == DXPhysicalShape.None || (ds.CategoryMask & mask) == 0u) continue;
                        if ((ds.BodyType != DXBodyType.Dynamic && ds.BodyType != DXBodyType.Kinematic) || ds.IsLocalCosmetic || ds.Shape == DXPhysicalShape.Rectangle) continue;
                        long sumR = qr + ds.RadiusQ16;
                        long dx = ds.Px - qx, dy = ds.Py - qy;
                        if (Math.Abs(dx) > sumR || Math.Abs(dy) > sumR) continue;
                        if (dx * dx + dy * dy <= sumR * sumR)
                        {
                            seenStamp[slotIdx] = stamp;
                            hitSlots.Add(slotIdx);
                        }
                    }
                    for (int ui = 0; ui < _onMapUngriddedDynCount; ui++)
                    {
                        int slotIdx = _onMapUngriddedDynSlots[ui];
                        if (seenStamp[slotIdx] == stamp) continue;
                        ref BodySlot ds = ref _slots[slotIdx];
                        if (!ds.Alive || ds.Shape == DXPhysicalShape.None || (ds.CategoryMask & mask) == 0u) continue;
                        if ((ds.BodyType != DXBodyType.Dynamic && ds.BodyType != DXBodyType.Kinematic) || ds.IsLocalCosmetic || ds.Shape == DXPhysicalShape.Rectangle) continue;
                        long sumR = qr + ds.RadiusQ16;
                        long dx = ds.Px - qx, dy = ds.Py - qy;
                        if (Math.Abs(dx) > sumR || Math.Abs(dy) > sumR) continue;
                        if (dx * dx + dy * dy <= sumR * sumR)
                        {
                            seenStamp[slotIdx] = stamp;
                            hitSlots.Add(slotIdx);
                        }
                    }
                    int deltaCnt = Volatile.Read(ref _outsideDeltaCount);
                    int[] deltaSlots = Volatile.Read(ref _outsideDeltaSlots);
                    for (int mi = 0; mi < deltaCnt; mi++)
                    {
                        int slotIdx = deltaSlots[mi];
                        if (seenStamp[slotIdx] == stamp) continue;
                        ref BodySlot ds = ref _slots[slotIdx];
                        if (!ds.Alive || ds.Shape == DXPhysicalShape.None || (ds.CategoryMask & mask) == 0u) continue;
                        if ((ds.BodyType != DXBodyType.Dynamic && ds.BodyType != DXBodyType.Kinematic) || ds.IsLocalCosmetic) continue;
                        if (ds.Shape == DXPhysicalShape.Rectangle)
                        {
                            StaticGeom obb = BuildTempRectGeom(slotIdx, in ds);
                            if (IsNearStatic(qx, qy, qr, qr2, &obb))
                            {
                                seenStamp[slotIdx] = stamp;
                                hitSlots.Add(slotIdx);
                            }
                            continue;
                        }
                        long sumR = qr + ds.RadiusQ16;
                        long dx = ds.Px - qx, dy = ds.Py - qy;
                        if (Math.Abs(dx) > sumR || Math.Abs(dy) > sumR) continue;
                        if (dx * dx + dy * dy <= sumR * sumR)
                        {
                            seenStamp[slotIdx] = stamp;
                            hitSlots.Add(slotIdx);
                        }
                    }
                }
                else
                {
                    Interlocked.Increment(ref _diagFallbackFullScanCount);
                    EnsureDynamicTopologyReady();
                    var fbTopo = _dynTopoSnap;
                    int[] fbDynSlots = fbTopo.DynSlots;
                    int fbDynCnt = fbTopo.DynCount;
                    for (int i = 0; i < fbDynCnt; i++)
                    {
                        int slotIdx = fbDynSlots[i];
                        if (seenStamp[slotIdx] == stamp) continue;
                        ref BodySlot ds = ref _slots[slotIdx];
                        if (!ds.Alive || ds.Shape == DXPhysicalShape.None || (ds.CategoryMask & mask) == 0u) continue;
                        long sumR = qr + ds.RadiusQ16;
                        long dx = ds.Px - qx, dy = ds.Py - qy;
                        if (Math.Abs(dx) > sumR || Math.Abs(dy) > sumR) continue;
                        if (dx * dx + dy * dy <= sumR * sumR)
                        {
                            seenStamp[slotIdx] = stamp;
                            hitSlots.Add(slotIdx);
                        }
                    }
                }

                var rectTopo = _dynTopoSnap;
                int[] rectSlots = rectTopo.RectSlots;
                int rectCnt = rectTopo.RectCount;
                for (int ri = 0; ri < rectCnt; ri++)
                {
                    int slotIdx = rectSlots[ri];
                    if (seenStamp[slotIdx] == stamp) continue;
                    ref BodySlot sr = ref _slots[slotIdx];
                    if (!sr.Alive || sr.Shape != DXPhysicalShape.Rectangle || (sr.CategoryMask & mask) == 0u) continue;
                    if ((sr.BodyType != DXBodyType.Dynamic && sr.BodyType != DXBodyType.Kinematic) || sr.IsLocalCosmetic) continue;
                    StaticGeom obb = BuildTempRectGeom(slotIdx, in sr);
                    if (IsNearStatic(qx, qy, qr, qr2, &obb))
                    {
                        seenStamp[slotIdx] = stamp;
                        hitSlots.Add(slotIdx);
                    }
                }
            }

            if (hitSlots.Count > 1)
                hitSlots.Sort(GetSlotComparer());

            int limit = Math.Min(hitSlots.Count, maxResults);
            for (int i = 0; i < limit; i++)
            {
                if (_slots[hitSlots[i]].UserData is DXEntity ent)
                    outList.Add(ent);
            }
        }

        public void QueryArea(RectangleF area, uint mask, List<DXEntity> outList)
        {
            if (outList == null || mask == 0u) return;
            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive;
            long qt0 = samplePerf ? Stopwatch.GetTimestamp() : 0L;
            try
            {
                QueryAreaCore(area, mask, outList);
            }
            finally
            {
                if (samplePerf)
                {
                    Interlocked.Add(ref _diagQueryTicks, Stopwatch.GetTimestamp() - qt0);
                    Interlocked.Increment(ref _diagQueryCount);
                }
            }
        }

        private void QueryAreaCore(RectangleF area, uint mask, List<DXEntity> outList)
        {
            RebuildStaticGridIfNeeded();

            long minX = FixedMath.FloatToQ16(area.Left);
            long minY = FixedMath.FloatToQ16(area.Top);
            long maxX = FixedMath.FloatToQ16(area.Right);
            long maxY = FixedMath.FloatToQ16(area.Bottom);

            int rawX0 = (int)(minX >> FixedMath.Shift) - 1;
            int rawX1 = (int)(maxX >> FixedMath.Shift) + 1;
            int rawY0 = (int)(minY >> FixedMath.Shift) - 1;
            int rawY1 = (int)(maxY >> FixedMath.Shift) + 1;

            int x0 = Math.Max(0, rawX0);
            int x1 = Math.Min(GridW - 1, rawX1);
            int y0 = Math.Max(0, rawY0);
            int y1 = Math.Min(GridH - 1, rawY1);

            QueryScratch scratch = GetQueryScratch();
            int stamp = scratch.BeginQuery(_nextSlot);
            int[] seenStamp = scratch.SeenStamp;
            List<int> hitSlots = scratch.HitSlots;

            for (int cy = y0; cy <= y1; cy++)
            {
                int rb = cy << 9;
                for (int cx = x0; cx <= x1; cx++)
                {
                    int cid = rb | cx;
                    int s0 = _statStart[cid], s1 = _statStart[cid + 1];
                    for (int k = s0; k < s1; k++)
                    {
                        ref StaticGeom g = ref _statics[_statIndices[k]];
                        if ((g.CategoryMask & mask) == 0u) continue;
                        if (g.MaxX < minX || g.MinX > maxX || g.MaxY < minY || g.MinY > maxY) continue;
                        int gSlot = g.Slot;
                        if (seenStamp[gSlot] != stamp)
                        {
                            seenStamp[gSlot] = stamp;
                            hitSlots.Add(gSlot);
                        }
                    }
                }
            }

            if ((mask & ~1u) != 0u)
            {
                bool touchesNearOffMap = _offMapNearDynCount > 0
                    && (rawX0 < -4 || rawX1 >= GridW + 4 || rawY0 < -4 || rawY1 >= GridH + 4);
                bool touchesFarOffMap = _offMapFarDynCount > 0
                    && (rawX0 < -64 || rawX1 >= GridW + 64 || rawY0 < -64 || rawY1 >= GridH + 64);
                bool useGrid = _dynQueryGridValid && !touchesNearOffMap && !touchesFarOffMap;
                if (useGrid)
                {
                    int gx0 = Math.Max(0, rawX0 - 1);
                    int gx1 = Math.Min(GridW - 1, rawX1 + 1);
                    int gy0 = Math.Max(0, rawY0 - 1);
                    int gy1 = Math.Min(GridH - 1, rawY1 + 1);

                    for (int cy = gy0; cy <= gy1; cy++)
                    {
                        int rb = cy << 9;
                        for (int cx = gx0; cx <= gx1; cx++)
                        {
                            int cid = rb | cx;
                            int cnt = _cellCounts[cid];
                            if (cnt == 0) continue;
                            int j0 = _cellStart[cid], j1 = j0 + cnt;
                            for (int j = j0; j < j1; j++)
                            {
                                int slotIdx = _sortedToSlot[j];
                                if (seenStamp[slotIdx] == stamp) continue;
                                ref BodySlot ds = ref _slots[slotIdx];
                                if (!ds.Alive || ds.Shape == DXPhysicalShape.None || (ds.CategoryMask & mask) == 0u) continue;
                                if ((ds.BodyType != DXBodyType.Dynamic && ds.BodyType != DXBodyType.Kinematic) || ds.IsLocalCosmetic || ds.Shape == DXPhysicalShape.Rectangle) continue;
                                if (ds.Px + ds.RadiusQ16 < minX || ds.Px - ds.RadiusQ16 > maxX || ds.Py + ds.RadiusQ16 < minY || ds.Py - ds.RadiusQ16 > maxY) continue;
                                seenStamp[slotIdx] = stamp;
                                hitSlots.Add(slotIdx);
                            }
                        }
                    }

                    for (int li = 0; li < _largeCount; li++)
                    {
                        int slotIdx = _largeSlots[li];
                        if (seenStamp[slotIdx] == stamp) continue;
                        ref BodySlot ds = ref _slots[slotIdx];
                        if (!ds.Alive || ds.Shape == DXPhysicalShape.None || (ds.CategoryMask & mask) == 0u) continue;
                        if ((ds.BodyType != DXBodyType.Dynamic && ds.BodyType != DXBodyType.Kinematic) || ds.IsLocalCosmetic || ds.Shape == DXPhysicalShape.Rectangle) continue;
                        if (ds.Px + ds.RadiusQ16 < minX || ds.Px - ds.RadiusQ16 > maxX || ds.Py + ds.RadiusQ16 < minY || ds.Py - ds.RadiusQ16 > maxY) continue;
                        seenStamp[slotIdx] = stamp;
                        hitSlots.Add(slotIdx);
                    }
                    for (int ui = 0; ui < _onMapUngriddedDynCount; ui++)
                    {
                        int slotIdx = _onMapUngriddedDynSlots[ui];
                        if (seenStamp[slotIdx] == stamp) continue;
                        ref BodySlot ds = ref _slots[slotIdx];
                        if (!ds.Alive || ds.Shape == DXPhysicalShape.None || (ds.CategoryMask & mask) == 0u) continue;
                        if ((ds.BodyType != DXBodyType.Dynamic && ds.BodyType != DXBodyType.Kinematic) || ds.IsLocalCosmetic || ds.Shape == DXPhysicalShape.Rectangle) continue;
                        if (ds.Px + ds.RadiusQ16 < minX || ds.Px - ds.RadiusQ16 > maxX || ds.Py + ds.RadiusQ16 < minY || ds.Py - ds.RadiusQ16 > maxY) continue;
                        seenStamp[slotIdx] = stamp;
                        hitSlots.Add(slotIdx);
                    }
                    int deltaCnt = Volatile.Read(ref _outsideDeltaCount);
                    int[] deltaSlots = Volatile.Read(ref _outsideDeltaSlots);
                    for (int mi = 0; mi < deltaCnt; mi++)
                    {
                        int slotIdx = deltaSlots[mi];
                        if (seenStamp[slotIdx] == stamp) continue;
                        ref BodySlot ds = ref _slots[slotIdx];
                        if (!ds.Alive || ds.Shape == DXPhysicalShape.None || (ds.CategoryMask & mask) == 0u) continue;
                        if ((ds.BodyType != DXBodyType.Dynamic && ds.BodyType != DXBodyType.Kinematic) || ds.IsLocalCosmetic) continue;
                        if (ds.Shape == DXPhysicalShape.Rectangle)
                        {
                            StaticGeom obb = BuildTempRectGeom(slotIdx, in ds);
                            if (obb.MaxX < minX || obb.MinX > maxX || obb.MaxY < minY || obb.MinY > maxY) continue;
                            seenStamp[slotIdx] = stamp;
                            hitSlots.Add(slotIdx);
                            continue;
                        }
                        if (ds.Px + ds.RadiusQ16 < minX || ds.Px - ds.RadiusQ16 > maxX || ds.Py + ds.RadiusQ16 < minY || ds.Py - ds.RadiusQ16 > maxY) continue;
                        seenStamp[slotIdx] = stamp;
                        hitSlots.Add(slotIdx);
                    }
                }
                else
                {
                    Interlocked.Increment(ref _diagFallbackFullScanCount);
                    EnsureDynamicTopologyReady();
                    var fbTopo = _dynTopoSnap;
                    int[] fbDynSlots = fbTopo.DynSlots;
                    int fbDynCnt = fbTopo.DynCount;
                    for (int i = 0; i < fbDynCnt; i++)
                    {
                        int slotIdx = fbDynSlots[i];
                        if (seenStamp[slotIdx] == stamp) continue;
                        ref BodySlot ds = ref _slots[slotIdx];
                        if (!ds.Alive || ds.Shape == DXPhysicalShape.None || (ds.CategoryMask & mask) == 0u) continue;
                        if (ds.Px + ds.RadiusQ16 < minX || ds.Px - ds.RadiusQ16 > maxX || ds.Py + ds.RadiusQ16 < minY || ds.Py - ds.RadiusQ16 > maxY) continue;
                        seenStamp[slotIdx] = stamp;
                        hitSlots.Add(slotIdx);
                    }
                }

                var rectTopo = _dynTopoSnap;
                int[] rectSlots = rectTopo.RectSlots;
                int rectCnt = rectTopo.RectCount;
                for (int ri = 0; ri < rectCnt; ri++)
                {
                    int slotIdx = rectSlots[ri];
                    if (seenStamp[slotIdx] == stamp) continue;
                    ref BodySlot sr = ref _slots[slotIdx];
                    if (!sr.Alive || sr.Shape != DXPhysicalShape.Rectangle || (sr.CategoryMask & mask) == 0u) continue;
                    if ((sr.BodyType != DXBodyType.Dynamic && sr.BodyType != DXBodyType.Kinematic) || sr.IsLocalCosmetic) continue;
                    StaticGeom obb = BuildTempRectGeom(slotIdx, in sr);
                    if (obb.MaxX < minX || obb.MinX > maxX || obb.MaxY < minY || obb.MinY > maxY) continue;
                    seenStamp[slotIdx] = stamp;
                    hitSlots.Add(slotIdx);
                }
            }

            if (hitSlots.Count > 1)
                hitSlots.Sort(GetSlotComparer());

            for (int i = 0; i < hitSlots.Count; i++)
            {
                if (_slots[hitSlots[i]].UserData is DXEntity ent)
                    outList.Add(ent);
            }
        }

        public DXEntity GetNearestEntity(PointF p, float radius, uint mask)
        {
            QueryScratch scratch = GetQueryScratch();
            List<DXEntity> list = scratch.NearestTmp;
            list.Clear();
            QueryRadius(p, radius, mask, list);
            long qx = FixedMath.FloatToQ16(p.X);
            long qy = FixedMath.FloatToQ16(p.Y);
            DXEntity best = null;
            long bestD2 = long.MaxValue;
            for (int i = 0; i < list.Count; i++)
            {
                var e = list[i];
                if (e == null) continue;
                long ex, ey;
                var body = e.Body;
                if (body != null && TryResolveSlot(body.Handle, out int slotIdx))
                {
                    ex = _slots[slotIdx].Px;
                    ey = _slots[slotIdx].Py;
                }
                else
                {
                    ex = FixedMath.FloatToQ16(e.Position.X);
                    ey = FixedMath.FloatToQ16(e.Position.Y);
                }
                long dx = ex - qx, dy = ey - qy;
                long d2 = dx * dx + dy * dy;
                if (d2 < bestD2 || (d2 == bestD2 && best != null && e.ID < best.ID))
                {
                    bestD2 = d2;
                    best = e;
                }
            }
            list.Clear();
            return best;
        }

        /// <summary>
        /// Computes an exact FNV-1a 64-bit checksum over all active synced dynamic bodies'
        /// Q16.16 positions and velocities in canonical EntityId order.
        /// </summary>
        public ulong ComputeExactFixedHash()
        {
            EnsureDynamicTopologyReady();
            ulong h = 14695981039346656037UL;
            for (int i = 0; i < _dynCount; i++)
            {
                ref BodySlot s = ref _slots[_dynSlots[i]];
                h ^= s.EntityId; h *= 1099511628211UL;
                h ^= (uint)s.Px; h *= 1099511628211UL;
                h ^= (uint)s.Py; h *= 1099511628211UL;
                h ^= (uint)s.Vx; h *= 1099511628211UL;
                h ^= (uint)s.Vy; h *= 1099511628211UL;
            }
            return h;
        }

        public void Dispose()
        {
            _pool.Dispose();
        }
    }
}
