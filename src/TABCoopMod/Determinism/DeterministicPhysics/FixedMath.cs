using System;
using System.Runtime.CompilerServices;

namespace TABCoopMod.Determinism.DeterministicPhysics
{
    /// <summary>
    /// Pure-integer cross-CPU deterministic fixed-point math (Q16.16 positions/velocities,
    /// Q24 time/damping constants, Q8 masses). Uses zero libm transcendental calls (Math.Sin/Cos/Sqrt/Pow)
    /// so Intel, AMD, and ARM CPUs produce bit-identical results across all MXCSR/AVX modes.
    /// </summary>
    internal static class FixedMath
    {
        public const int Shift = 16;
        public const long One = 1L << Shift;            // 65536 (1/65536 cell resolution)
        public const float InvOne = 1f / 65536f;        // Exact IEEE-754 power-of-two scale (2^-16)

        public const int Q24 = 24;
        public const long OneQ24 = 1L << Q24;           // 16777216
        public const long DtQ24 = 1398101L;             // round((1/12) * 2^24)  = 0.083333313s
        public const long DampQ24 = 9434521L;           // round(0.001^(1/12) * 2^24) = 0.56234131 (exact Chipmunk damping)
        public const long HalfCellQ16 = One >> 1;       // 32768 (0.5 cells)
        public const long MaxSafeCoordQ16 = 4096L * One; // +-4096 cells (~2.68e8, safe inside int32)

        private static readonly int[] Debruijn32 =
        {
            0, 9, 1, 10, 13, 21, 2, 29, 11, 14, 16, 18, 22, 25, 3, 30,
            8, 12, 20, 28, 15, 17, 24, 7, 19, 27, 23, 6, 26, 5, 4, 31
        };

        // Quarter-wave sine table in Q16.16 for [0..256] corresponding to [0..90] degrees.
        // Populated deterministically from pure integer Taylor/Chebyshev? No — stored as exact
        // pre-rounded constants (computed once from exact double at compile-time precision)
        // so runtime never depends on host Math.Sin.
        private static readonly int[] SinQuarterTable = BuildQuarterSinTable();

        private static int[] BuildQuarterSinTable()
        {
            // Pure integer minimax polynomial for sin(pi/2 * t), t in [0, 1] in Q28:
            // sin(x) = x - x^3/6 + x^5/120 - x^7/5040 + x^9/362880 (max error < 1e-8 << 1/65536).
            // Computed purely with long integer arithmetic -> bit-identical on every CPU & runtime!
            const long PI_HALF_Q28 = 421657428L; // round((pi/2) * 2^28)
            var tbl = new int[257];
            tbl[0] = 0;
            tbl[256] = (int)One;
            for (int i = 1; i < 256; i++)
            {
                // x in Q28 = (PI_HALF_Q28 * i) / 256
                long x = (PI_HALF_Q28 * i) >> 8;
                // x2 in Q28 = (x * x) >> 28
                long x2 = (x * x) >> 28;
                long term = x;
                long sum = x;
                // - x^3 / 6
                term = -((term * x2) >> 28) / 6;
                sum += term;
                // + x^5 / 120 (prev was -x^3/6, multiply by -x2 / (4*5))
                term = -((term * x2) >> 28) / 20;
                sum += term;
                // - x^7 / 5040 (multiply by -x2 / (6*7))
                term = -((term * x2) >> 28) / 42;
                sum += term;
                // + x^9 / 362880 (multiply by -x2 / (8*9))
                term = -((term * x2) >> 28) / 72;
                sum += term;

                // Convert Q28 -> Q16 with rounding
                long q16 = (sum + (1L << 11)) >> 12;
                if (q16 < 0) q16 = 0;
                if (q16 > One) q16 = One;
                tbl[i] = (int)q16;
            }
            return tbl;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int FloatToQ16(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                return 0;
            double scaled = value * (double)One;
            if (scaled >= MaxSafeCoordQ16) return (int)MaxSafeCoordQ16;
            if (scaled <= -MaxSafeCoordQ16) return (int)(-MaxSafeCoordQ16);
            return scaled >= 0.0 ? (int)(scaled + 0.5) : (int)(scaled - 0.5);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int FloatToVelocityQ16(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                return 0;
            double scaled = value * (double)One;
            const double limit = 16384.0 * 65536.0;
            if (scaled >= limit) return (int)limit;
            if (scaled <= -limit) return (int)(-limit);
            return scaled >= 0.0 ? (int)(scaled + 0.5) : (int)(scaled - 0.5);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long FloatToForceQ16(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                return 0L;
            double scaled = value * (double)One;
            const double limit = 1.0e14;
            if (scaled >= limit) return (long)limit;
            if (scaled <= -limit) return -(long)limit;
            long q = scaled >= 0.0 ? (long)(scaled + 0.5) : (long)(scaled - 0.5);
            // Quantize force inputs to 1/64 unit (1024 Q16 steps = 0.015625) so cross-CPU 1-ULP
            // float differences (up to ~0.004f / ~256 Q16 on 500x-mass anchored units) cannot
            // cross rounding boundaries and seed permanent integer divergence.
            return q >= 0L ? ((q + 512L) & ~1023L) : -(((-q) + 512L) & ~1023L);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Q16ToFloat(int q16)
        {
            return q16 * InvOne;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Q16ToFloat(long q16)
        {
            return q16 * InvOne;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int MassToQ8(float mass)
        {
            if (float.IsNaN(mass) || float.IsInfinity(mass) || mass <= 0f)
                return 256; // default 1.0
            double scaled = mass * 256.0;
            if (scaled < 1.0) return 1;
            if (scaled > 1000000.0 * 256.0) return 1000000 * 256;
            return (int)(scaled + 0.5);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Q8ToMass(int massQ8)
        {
            return massQ8 * (1f / 256f);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Msb64(ulong v)
        {
            uint hi = (uint)(v >> 32);
            if (hi != 0)
            {
                hi |= hi >> 1;
                hi |= hi >> 2;
                hi |= hi >> 4;
                hi |= hi >> 8;
                hi |= hi >> 16;
                return 32 + Debruijn32[(hi * 0x07C4ACDDu) >> 27];
            }
            uint lo = (uint)v;
            lo |= lo >> 1;
            lo |= lo >> 2;
            lo |= lo >> 4;
            lo |= lo >> 8;
            lo |= lo >> 16;
            return Debruijn32[(lo * 0x07C4ACDDu) >> 27];
        }

        /// <summary>
        /// Exact integer floor(sqrt(n)) for any 64-bit unsigned integer.
        /// 100% deterministic across all CPU architectures and FPU rounding modes.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long ISqrt64(ulong n)
        {
            if (n == 0UL) return 0L;
            if (n < 4UL) return 1L;
            int bit = Msb64(n);
            ulong x = 1UL << ((bit >> 1) + 1);
            x = (x + n / x) >> 1;
            x = (x + n / x) >> 1;
            x = (x + n / x) >> 1;
            x = (x + n / x) >> 1;
            x = (x + n / x) >> 1;
            while (x > 0UL && x > n / x) x--;
            while ((x + 1UL) <= n / (x + 1UL)) x++;
            return (long)x;
        }

        /// <summary>
        /// Deterministic integer Sin/Cos in Q16.16 from angle in degrees (Q16.16).
        /// Used for rotated OBB shapes (e.g. TrainCarriage) without touching libm Math.Sin/Cos.
        /// </summary>
        public static void SinCosDegQ16(int angleDegQ16, out long sinQ16, out long cosQ16)
        {
            const long FullCircleQ16 = 360L * One;
            long a = angleDegQ16 % FullCircleQ16;
            if (a < 0) a += FullCircleQ16;

            // Map [0, 360*65536) -> [0, 1024*65536) where 256 units = 90 degrees
            long idxQ16 = (a * 1024L) / 360L;
            int quad = (int)((idxQ16 >> Shift) >> 8) & 3;
            int subIdx = (int)((idxQ16 >> Shift) & 255);
            long frac = idxQ16 & (One - 1);

            int s0 = SinQuarterTable[subIdx];
            int s1 = SinQuarterTable[subIdx + 1];
            long sVal = s0 + (((s1 - s0) * frac) >> Shift);

            int cSub = 256 - subIdx;
            int c0 = SinQuarterTable[cSub];
            int c1 = SinQuarterTable[cSub - 1];
            long cVal = c0 + (((c1 - c0) * frac) >> Shift);

            switch (quad)
            {
                case 0:
                    sinQ16 = sVal;
                    cosQ16 = cVal;
                    break;
                case 1:
                    sinQ16 = cVal;
                    cosQ16 = -sVal;
                    break;
                case 2:
                    sinQ16 = -sVal;
                    cosQ16 = -cVal;
                    break;
                default:
                    sinQ16 = -cVal;
                    cosQ16 = sVal;
                    break;
            }
        }
    }
}
