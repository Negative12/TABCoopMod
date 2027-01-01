using System;

namespace TABCoopMod.Determinism
{
    internal enum FramePacerMode : byte
    {
        FpsFirst = 0,
        TpsPriority = 1
    }

    internal enum FramePacerCadence : byte
    {
        Free = 0,       // FpsFirst: 1 tick/frame normally (max 2 only on transient backlog spike)
        Bresenham = 1,  // TpsPriority: evenly interleaved {baseExtra, baseExtra + 1} ticks/frame
        Locked2 = 2,    // TpsPriority: steady 2 ticks/frame paced to ~66.67ms (15.0 FPS)
        Locked3 = 3     // TpsPriority: steady 3 ticks/frame paced to ~100.0ms (10.0 FPS)
    }

    internal struct FramePacerPlan
    {
        public FramePacerMode Mode;
        public FramePacerCadence Cadence;
        public int MaxTicksThisFrame;
        public double TargetFrameMs;      // > 0 only when Cadence is Locked2/Locked3
        public bool ShouldPaceSleep;      // true only when locked & frame should smooth early finish
        public double NeededExtraPerFrame;
        public bool ModeChanged;
    }

    /// <summary>
    /// Dynamic 1x TPS/FPS trade-off controller with uniform frame pacing:
    ///  1) FpsFirst (default): keeps rendered FPS maximized whenever simulation TPS keeps up
    ///     (zero extra sync ticks on steady frames, zero artificial sleep).
    ///  2) TpsPriority: engages only with hysteresis/debounce when TPS genuinely falls behind AND
    ///     simulation CPU still has headroom (< 28.5ms/t to enter, < 29.5ms/t to stay).
    ///  3) Uniform cadence when lowering FPS:
    ///     - Near integer multiples (e.g. ~2 ticks/frame or ~3 ticks/frame), locks to a steady
    ///       66.67ms (15.0 FPS) or 100.0ms (10.0 FPS) frame interval to eliminate sawtooth stutter.
    ///     - In fractional intermediate zones, uses a Bresenham accumulator to spread {k, k+1}
    ///       extra ticks evenly instead of bursting 0,0,2 or 0,0,3.
    /// Strictly local presentation/scheduling policy: never alters simulation tick order or state.
    /// </summary>
    internal sealed class DynamicFramePacer
    {
        internal const double TargetTickMs = LockstepClock.MsPerLogicTick; // 33.333336ms (30Hz)
        internal const double MaxFrameCeilingMs = 120.0;                   // >= 8.3 FPS UI responsiveness floor
        internal const double CpuEnterLimitMs = 28.5;
        internal const double CpuExitLimitMs = 29.5;
        internal const double TpsEnterRatio = 0.94;                        // < 28.2 TPS
        internal const double TpsExitRatio = 0.97;                         // >= 29.1 TPS
        internal const double RenderEnterMs = 36.5;
        internal const double RenderExitMs = 33.5;
        internal const double Lock2EnterExtra = 0.72;
        internal const double Lock2ExitExtra = 0.56;
        internal const double Lock2UpperExitExtra = 1.12;
        internal const double Lock3EnterExtra = 1.68;
        internal const double Lock3ExitExtra = 1.50;
        internal const double MaxPaceWaitMs = 18.0;
        internal const int EnterDebounceFrames = 8;
        internal const int ExitDebounceFrames = 15;

        private FramePacerMode _mode = FramePacerMode.FpsFirst;
        private FramePacerCadence _cadence = FramePacerCadence.Free;
        private int _enterStreak;
        private int _exitStreak;
        private int _fastRenderStreak;
        private double _extraCredit;
        private int _lastLockedTicks;

        public FramePacerMode Mode => _mode;
        public FramePacerCadence Cadence => _cadence;
        public int LastLockedTicks => _lastLockedTicks;

        public void Reset()
        {
            _mode = FramePacerMode.FpsFirst;
            _cadence = FramePacerCadence.Free;
            _enterStreak = 0;
            _exitStreak = 0;
            _fastRenderStreak = 0;
            _extraCredit = 0.0;
            _lastLockedTicks = 0;
        }

        /// <summary>
        /// Computes how many total ticks (including the overlapped async Tick #1) are feasible
        /// within MaxFrameCeilingMs given pure render time and average tick cost.
        /// </summary>
        internal static int ComputeMaxFeasibleTotalTicks(double pureRenderMs, double estTickMs)
        {
            double safeTick = Math.Max(4.0, estTickMs);
            double remaining = MaxFrameCeilingMs - Math.Max(0.0, pureRenderMs);
            if (remaining < safeTick)
                return 1;
            int extra = (int)Math.Floor(remaining / safeTick);
            if (extra > 2) extra = 2;
            return 1 + extra;
        }

        /// <summary>
        /// Computes continuous extra synchronous ticks/frame needed to sustain 30.0 TPS
        /// when pure render time exceeds 33.33ms.
        /// </summary>
        internal static double ComputeNeededExtraTicksPerFrame(double pureRenderAvgMs, double estTickMs)
        {
            if (pureRenderAvgMs <= TargetTickMs)
                return 0.0;
            double headroomPerTick = Math.Max(3.0, TargetTickMs - Math.Max(1.0, estTickMs));
            double needed = (pureRenderAvgMs - TargetTickMs) / headroomPerTick;
            if (needed < 0.0) return 0.0;
            return needed > 2.0 ? 2.0 : needed;
        }

        /// <summary>
        /// Evaluates this frame's pacing plan before consuming ticks in UpdateGameLogic_Prefix.
        /// </summary>
        public FramePacerPlan PlanFrame(
            double gameSpeed,
            double pureRenderAvgMs,
            double pureRenderLastMs,
            double estTickMs,
            double recentTps,
            double dueBacklogTicks,
            double secondsSincePauseOrLoad,
            bool allowTpsPriority,
            bool hasEnoughSamples)
        {
            var prevMode = _mode;
            var plan = new FramePacerPlan
            {
                Mode = _mode,
                Cadence = FramePacerCadence.Free,
                MaxTicksThisFrame = 1,
                TargetFrameMs = 0.0,
                ShouldPaceSleep = false,
                NeededExtraPerFrame = 0.0,
                ModeChanged = false
            };

            if (gameSpeed > 1.05 || !allowTpsPriority)
            {
                Reset();
                plan.Mode = _mode;
                plan.MaxTicksThisFrame = gameSpeed > 1.05 ? Math.Max(2, (int)Math.Ceiling(gameSpeed)) : 1;
                plan.ModeChanged = _mode != prevMode;
                return plan;
            }

            double safeTickMs = Math.Max(4.0, estTickMs);
            if (pureRenderLastMs > 0.0 && pureRenderLastMs < 28.0)
                _fastRenderStreak++;
            else
                _fastRenderStreak = 0;

            // Immediate safety bail-out when CPU itself is saturated or render snapped back fast.
            bool cpuSaturated = _mode == FramePacerMode.FpsFirst
                ? safeTickMs >= CpuEnterLimitMs
                : safeTickMs >= CpuExitLimitMs;

            if (cpuSaturated)
            {
                _enterStreak = 0;
                _exitStreak = 0;
                _extraCredit = 0.0;
                _cadence = FramePacerCadence.Free;
                _lastLockedTicks = 0;
                _mode = FramePacerMode.FpsFirst;
                plan.Mode = _mode;
                plan.Cadence = FramePacerCadence.Free;
                plan.MaxTicksThisFrame = 1;
                plan.ModeChanged = _mode != prevMode;
                return plan;
            }

            // Immediate release when user zooms back in and render suddenly drops well below 33ms.
            if (_mode == FramePacerMode.TpsPriority && _fastRenderStreak >= 2 && dueBacklogTicks < 1.5)
            {
                _mode = FramePacerMode.FpsFirst;
                _cadence = FramePacerCadence.Free;
                _enterStreak = 0;
                _exitStreak = 0;
                _extraCredit = 0.0;
                _lastLockedTicks = 0;
            }
            else if (_mode == FramePacerMode.FpsFirst)
            {
                bool settled = secondsSincePauseOrLoad >= 1.5 && hasEnoughSamples;
                // Multi-tick catchup only helps when rendering itself is slower than 30Hz;
                // when render is fast (<36.5ms), a TPS dip comes from Tick#1 CPU/load spikes
                // and entering TpsPriority would only flap with _fastRenderStreak.
                bool renderSlowEnough = pureRenderAvgMs >= RenderEnterMs;
                bool tpsLagging = recentTps > 0.1 && recentTps < 30.0 * TpsEnterRatio;
                bool backlogLagging = dueBacklogTicks >= 1.5;

                if (settled && renderSlowEnough && (tpsLagging || backlogLagging))
                {
                    _enterStreak++;
                    if (_enterStreak >= EnterDebounceFrames)
                    {
                        _mode = FramePacerMode.TpsPriority;
                        _enterStreak = 0;
                        _exitStreak = 0;
                        _extraCredit = 0.0;
                    }
                }
                else
                {
                    _enterStreak = 0;
                }
            }
            else // TpsPriority
            {
                bool tpsHealthy = recentTps <= 0.1 || recentTps >= 30.0 * TpsExitRatio;
                bool renderHealthy = pureRenderAvgMs <= RenderExitMs && dueBacklogTicks < 1.25;
                if (tpsHealthy && renderHealthy)
                {
                    _exitStreak++;
                    if (_exitStreak >= ExitDebounceFrames)
                    {
                        _mode = FramePacerMode.FpsFirst;
                        _cadence = FramePacerCadence.Free;
                        _enterStreak = 0;
                        _exitStreak = 0;
                        _extraCredit = 0.0;
                        _lastLockedTicks = 0;
                    }
                }
                else
                {
                    _exitStreak = 0;
                }
            }

            plan.Mode = _mode;
            plan.ModeChanged = _mode != prevMode;

            if (_mode == FramePacerMode.FpsFirst)
            {
                // Keep FPS maximized whenever TPS is keeping up: allow 2 only to drain a rare >=1.6-tick
                // transient spike without locking into multi-tick catchup.
                plan.Cadence = FramePacerCadence.Free;
                plan.MaxTicksThisFrame = (dueBacklogTicks >= 1.6 && safeTickMs < CpuEnterLimitMs && pureRenderAvgMs < 46.0) ? 2 : 1;
                return plan;
            }

            // TPS-Priority mode: choose steady integer-tick lock (2 ticks @ 15 FPS / 3 ticks @ 10 FPS)
            // when near an integer cadence and physically feasible under 120ms, otherwise spread {k, k+1}
            // evenly via Bresenham accumulator to avoid jagged 0,0,2 / 0,0,3 spikes.
            double neededExtra = ComputeNeededExtraTicksPerFrame(pureRenderAvgMs, safeTickMs);
            plan.NeededExtraPerFrame = neededExtra;

            int maxFeasibleTotal = ComputeMaxFeasibleTotalTicks(pureRenderAvgMs, safeTickMs);
            double lock2FeasibleMs = pureRenderAvgMs + safeTickMs;
            double lock3FeasibleMs = pureRenderAvgMs + safeTickMs * 2.0;
            bool canLock2 = maxFeasibleTotal >= 2 && lock2FeasibleMs <= 74.0;
            bool canLock3 = maxFeasibleTotal >= 3 && lock3FeasibleMs <= 116.0;

            if (_cadence == FramePacerCadence.Locked3)
            {
                if (!canLock3 || neededExtra <= Lock3ExitExtra)
                    _cadence = canLock2 && neededExtra >= Lock2EnterExtra ? FramePacerCadence.Locked2 : FramePacerCadence.Bresenham;
            }
            else if (_cadence == FramePacerCadence.Locked2)
            {
                if (canLock3 && neededExtra >= Lock3EnterExtra)
                    _cadence = FramePacerCadence.Locked3;
                else if (!canLock2 || neededExtra <= Lock2ExitExtra || neededExtra >= Lock2UpperExitExtra)
                    _cadence = FramePacerCadence.Bresenham;
            }
            else
            {
                if (canLock3 && neededExtra >= Lock3EnterExtra)
                    _cadence = FramePacerCadence.Locked3;
                else if (canLock2 && neededExtra >= Lock2EnterExtra && neededExtra < Lock2UpperExitExtra)
                    _cadence = FramePacerCadence.Locked2;
                else
                    _cadence = FramePacerCadence.Bresenham;
            }

            if (_cadence == FramePacerCadence.Locked2)
            {
                _extraCredit = 0.0;
                _lastLockedTicks = 2;
                plan.Cadence = FramePacerCadence.Locked2;
                plan.MaxTicksThisFrame = 2;
                plan.TargetFrameMs = TargetTickMs * 2.0; // 66.6667ms -> 15.0 FPS steady
                plan.ShouldPaceSleep = true;
                return plan;
            }

            if (_cadence == FramePacerCadence.Locked3)
            {
                _extraCredit = 0.0;
                _lastLockedTicks = 3;
                plan.Cadence = FramePacerCadence.Locked3;
                plan.MaxTicksThisFrame = 3;
                plan.TargetFrameMs = TargetTickMs * 3.0; // 100.0ms -> 10.0 FPS steady
                plan.ShouldPaceSleep = true;
                return plan;
            }

            // Bresenham fractional cadence: spread extra ticks evenly across frames.
            _lastLockedTicks = 0;
            int maxFeasibleExtra = Math.Max(0, maxFeasibleTotal - 1);
            double clampedExtra = Math.Min(maxFeasibleExtra, Math.Max(0.0, neededExtra));
            int baseExtra = (int)Math.Floor(clampedExtra);
            double frac = clampedExtra - baseExtra;

            int extraThisFrame = baseExtra;
            if (baseExtra < maxFeasibleExtra && frac > 0.001)
            {
                _extraCredit += frac;
                if (_extraCredit > 1.5) _extraCredit = 1.5;
                if (_extraCredit >= 1.0 && (dueBacklogTicks >= baseExtra + 1.0 || recentTps < 29.8))
                {
                    extraThisFrame = baseExtra + 1;
                    _extraCredit -= 1.0;
                }
            }
            else
            {
                _extraCredit = 0.0;
            }

            // Cap strictly to maxFeasibleExtra (and keep TPS catching up smoothly if a mild spike occurred).
            if (extraThisFrame > maxFeasibleExtra)
                extraThisFrame = maxFeasibleExtra;
            if (extraThisFrame == 0 && dueBacklogTicks >= 1.9 && maxFeasibleExtra >= 1)
                extraThisFrame = 1;

            plan.Cadence = FramePacerCadence.Bresenham;
            plan.MaxTicksThisFrame = 1 + extraThisFrame;
            return plan;
        }

        /// <summary>
        /// Computes the post-render frame time ceiling in ms for the planned tick count so
        /// requested extra ticks execute cleanly without bursting beyond 120ms.
        /// </summary>
        internal static double ComputeFrameBudgetMs(
            double gameSpeed,
            double estSingleTickMs,
            bool isClientCatchingUp,
            double pureRenderElapsedMs,
            in FramePacerPlan plan)
        {
            if (gameSpeed > 1.05)
                return Math.Min(120.0, 28.0 * Math.Min(5.0, gameSpeed));

            double baseBudget = isClientCatchingUp
                ? 76.0
                : (estSingleTickMs >= 26.0 ? 52.0 : 62.0);

            if (isClientCatchingUp || estSingleTickMs >= CpuExitLimitMs)
                return baseBudget;

            if (plan.Mode != FramePacerMode.TpsPriority || plan.MaxTicksThisFrame <= 1)
                return baseBudget;

            int extraPlanned = plan.MaxTicksThisFrame - 1;
            double safeTick = Math.Max(4.0, estSingleTickMs);
            if (plan.Cadence == FramePacerCadence.Locked2 || plan.Cadence == FramePacerCadence.Locked3)
            {
                double needed = Math.Max(plan.TargetFrameMs, pureRenderElapsedMs + extraPlanned * safeTick + 10.0);
                return Math.Min(MaxFrameCeilingMs, Math.Max(baseBudget, needed));
            }

            // Bresenham {k, k+1}: allow strictly enough headroom for the planned extra tick(s).
            if (pureRenderElapsedMs < 33.0)
                return baseBudget;
            double bresNeeded = pureRenderElapsedMs + extraPlanned * safeTick + 12.0;
            return Math.Min(MaxFrameCeilingMs, Math.Max(baseBudget, bresNeeded));
        }

        /// <summary>
        /// Computes how many milliseconds to pause at FinishFrame so a locked 15/10 FPS frame
        /// completes at an even target period. Strictly bounded and skips waiting when render
        /// dropped below 28ms, catchup didn't hit its planned tick count, or wait exceeds cap.
        /// </summary>
        internal static double ComputeUniformPaceWaitMs(
            in FramePacerPlan plan,
            int totalTicksRan,
            double pureRenderElapsedMs,
            double totalFrameElapsedMs,
            bool isClientCatchingUp)
        {
            if (!plan.ShouldPaceSleep || isClientCatchingUp || plan.TargetFrameMs <= 0.0)
                return 0.0;
            if (pureRenderElapsedMs < 28.0)
                return 0.0;
            if (totalTicksRan < plan.MaxTicksThisFrame)
                return 0.0;

            double rem = plan.TargetFrameMs - totalFrameElapsedMs;
            if (rem <= 0.5)
                return 0.0;
            return rem > MaxPaceWaitMs ? MaxPaceWaitMs : rem;
        }
    }
}
