using System;
using System.Collections.Generic;

namespace TABCoopMod.Networking
{
    public enum ActiveRoutePath : byte
    {
        Steam = 0,
        DirectUdp = 1,
        LanTcp = 2
    }

    internal struct PathCandidateMetrics
    {
        public bool Available;
        public bool IsPhysicalLan;
        public bool IsVirtualLan;
        public bool IsModernSteamSdr;
        public double SmoothedRttMs;
        public double JitterMs;
        public int ConsecutiveMissedProbes;
        public double QualityLossRatio; // [0..1]
        public long QueueBacklogBytes;
        public double StallMs;
        public bool HasFreshSample;
    }

    internal struct PathArbitrationDecision
    {
        public ActiveRoutePath Primary;
        public ActiveRoutePath Secondary;
        public bool HasSecondary;
        public bool IsInOverlap;
        public bool SwitchedThisEval;
        public bool WasFailover;
        public ActiveRoutePath PreviousPrimary;
        public string SwitchReason;
        public double PrimaryScoreMs;
    }

    /// <summary>
    /// Seamless Make-Before-Break dynamic path arbitrator across 3 disjoint peer transports
    /// (LanTcp [Physical LAN / VirtualLan], DirectUdp [IPv6/STUN/UPnP], Steam [Modern SDR / Legacy]).
    ///
    /// Guarantees imperceptible switching when paired with MultipathCmdSequencer:
    /// - Physical LAN (LanIPv4) always locks immediately with zero redundancy overhead.
    /// - All non-LAN switches require sustained effective-score margin (hysteresis + dwell time)
    ///   and post-switch cooldown to prevent route ping-pong oscillation.
    /// - Every switch enters a 2-second dual-send overlap window (new Primary + old Primary simultaneously)
    ///   so in-flight commands transition with 0 ms pause, 0 drops, and 0 reordering.
    /// - Path drop or severe stall triggers instant 0 ms failover bypassing dwell & cooldown.
    /// </summary>
    internal sealed class DynamicPathArbitrator
    {
        public const double SwitchMarginMs = 25.0;
        public const double SwitchMarginRatio = 0.20;
        public const double SustainedWinDwellMs = 4500.0;
        public const double PostSwitchCooldownMs = 15000.0;
        public const double OverlapWindowMs = 2000.0;
        public const double SevereStallThresholdMs = 600.0;
        public const int SevereMissedProbesThreshold = 3;
        public const double DefaultUnknownRttMs = 120.0;
        public const double SampleStaleTimeoutMs = 10000.0;

        private sealed class PathSampleState
        {
            public bool HasSample;
            public double SmoothedRttMs;
            public double JitterMs;
            public double LastSampleMs;
            public int ConsecutiveMissedProbes;
            public long PendingProbeSentTs;
            public double PendingProbeSentMs;
        }

        private sealed class PeerState
        {
            public bool Initialized;
            public ActiveRoutePath Primary = ActiveRoutePath.Steam;
            public ActiveRoutePath OverlapPath = ActiveRoutePath.Steam;
            public double OverlapUntilMs = double.NegativeInfinity;
            public double LastSwitchMs = double.NegativeInfinity;
            public ActiveRoutePath? Challenger;
            public double ChallengerSinceMs;
            public readonly PathSampleState[] Samples =
            {
                new PathSampleState(),
                new PathSampleState(),
                new PathSampleState()
            };
        }

        private readonly Dictionary<byte, PeerState> _peers = new Dictionary<byte, PeerState>();

        private PeerState GetOrCreate(byte peerId)
        {
            if (!_peers.TryGetValue(peerId, out var st))
            {
                st = new PeerState();
                _peers[peerId] = st;
            }
            return st;
        }

        public void ResetPeer(byte peerId)
        {
            _peers.Remove(peerId);
        }

        public void ClearAll()
        {
            _peers.Clear();
        }

        public void NoteProbeSent(byte peerId, ActiveRoutePath path, double nowMs, long sendTsTicks)
        {
            var st = GetOrCreate(peerId);
            var ps = st.Samples[(int)path];
            // If the previous probe never came back before the next probe cycle, count it as missed.
            if (ps.PendingProbeSentTs != 0 && nowMs - ps.PendingProbeSentMs >= 1000.0)
            {
                ps.ConsecutiveMissedProbes = Math.Min(10, ps.ConsecutiveMissedProbes + 1);
            }
            ps.PendingProbeSentTs = sendTsTicks;
            ps.PendingProbeSentMs = nowMs;
        }

        public void RecordRttSample(byte peerId, ActiveRoutePath path, double rttMs, double nowMs)
        {
            if (double.IsNaN(rttMs) || double.IsInfinity(rttMs) || rttMs < 0.0)
                return;

            double clamped = Math.Max(0.5, Math.Min(3000.0, rttMs));
            var st = GetOrCreate(peerId);
            var ps = st.Samples[(int)path];

            if (!ps.HasSample)
            {
                ps.SmoothedRttMs = clamped;
                ps.JitterMs = 0.0;
                ps.HasSample = true;
            }
            else
            {
                double diff = Math.Abs(clamped - ps.SmoothedRttMs);
                ps.JitterMs = ps.JitterMs * 0.75 + diff * 0.25;
                ps.SmoothedRttMs = ps.SmoothedRttMs * 0.75 + clamped * 0.25;
            }

            ps.LastSampleMs = nowMs;
            ps.ConsecutiveMissedProbes = 0;
            ps.PendingProbeSentTs = 0;
        }

        public bool TryGetPathSample(byte peerId, ActiveRoutePath path, double nowMs, out double smoothedRttMs, out double jitterMs, out int missedProbes, out bool isFresh)
        {
            smoothedRttMs = -1.0;
            jitterMs = 0.0;
            missedProbes = 0;
            isFresh = false;
            if (!_peers.TryGetValue(peerId, out var st)) return false;

            var ps = st.Samples[(int)path];
            missedProbes = ps.ConsecutiveMissedProbes;
            if (!ps.HasSample) return false;

            smoothedRttMs = ps.SmoothedRttMs;
            jitterMs = ps.JitterMs;
            isFresh = (nowMs - ps.LastSampleMs) <= SampleStaleTimeoutMs;
            return true;
        }

        public static double ComputeEffectiveScoreMs(ActiveRoutePath path, in PathCandidateMetrics m)
        {
            if (!m.Available) return double.PositiveInfinity;
            if (m.IsPhysicalLan && path == ActiveRoutePath.LanTcp) return 0.1;

            double rtt = m.SmoothedRttMs > 0.0 ? m.SmoothedRttMs : DefaultUnknownRttMs;
            double jitter = Math.Max(0.0, m.JitterMs);
            double lossPenalty = Math.Max(0.0, Math.Min(1.0, m.QualityLossRatio)) * 250.0;
            double missPenalty = Math.Max(0, m.ConsecutiveMissedProbes) * 75.0;
            double stallPenalty = m.StallMs > 100.0 ? Math.Min(1000.0, m.StallMs * 1.5) : 0.0;

            // Penalize queued bulk/command congestion above 64 KB (scaled smoothly, capped at 120 ms)
            double queuePenalty = 0.0;
            if (m.QueueBacklogBytes > 65536)
            {
                queuePenalty = Math.Min(120.0, (m.QueueBacklogBytes - 65536) / 4096.0);
            }

            // Small tie-breakers when latency/jitter are essentially identical:
            // Pure public UDP (no HOL blocking) < Modern Steam SDR < VirtualLan TCP (TUN + TCP-over-UDP) < Legacy Steam
            double protoBias = 0.0;
            if (path == ActiveRoutePath.DirectUdp)
                protoBias = m.IsVirtualLan ? 5.0 : 0.0;
            else if (path == ActiveRoutePath.Steam)
                protoBias = m.IsModernSteamSdr ? 4.0 : 14.0;
            else if (path == ActiveRoutePath.LanTcp)
                protoBias = 6.0;

            // Mild uncertainty penalty until at least one live RTT sample arrives
            double unmeasuredBias = m.HasFreshSample ? 0.0 : 12.0;

            return rtt + 2.0 * jitter + lossPenalty + missPenalty + stallPenalty + queuePenalty + protoBias + unmeasuredBias;
        }

        public ActiveRoutePath GetCurrentPrimary(byte peerId)
        {
            return _peers.TryGetValue(peerId, out var st) && st.Initialized
                ? st.Primary
                : ActiveRoutePath.Steam;
        }

        public bool IsInOverlapWindow(byte peerId, double nowMs, out ActiveRoutePath overlapPath)
        {
            if (_peers.TryGetValue(peerId, out var st) && st.Initialized && nowMs < st.OverlapUntilMs && st.OverlapPath != st.Primary)
            {
                overlapPath = st.OverlapPath;
                return true;
            }
            overlapPath = ActiveRoutePath.Steam;
            return false;
        }

        public PathArbitrationDecision Evaluate(
            byte peerId,
            double nowMs,
            in PathCandidateMetrics steamMetrics,
            in PathCandidateMetrics directMetrics,
            in PathCandidateMetrics lanTcpMetrics)
        {
            var st = GetOrCreate(peerId);

            // Merge tracked probe samples if caller did not supply fresher native telemetry.
            PathCandidateMetrics mSteam = MergeTrackedSample(st.Samples[(int)ActiveRoutePath.Steam], steamMetrics, nowMs);
            PathCandidateMetrics mDirect = MergeTrackedSample(st.Samples[(int)ActiveRoutePath.DirectUdp], directMetrics, nowMs);
            PathCandidateMetrics mLan = MergeTrackedSample(st.Samples[(int)ActiveRoutePath.LanTcp], lanTcpMetrics, nowMs);

            double scoreSteam = ComputeEffectiveScoreMs(ActiveRoutePath.Steam, in mSteam);
            double scoreDirect = ComputeEffectiveScoreMs(ActiveRoutePath.DirectUdp, in mDirect);
            double scoreLan = ComputeEffectiveScoreMs(ActiveRoutePath.LanTcp, in mLan);

            ActiveRoutePath bestPath = PickBest(scoreSteam, scoreDirect, scoreLan, out double bestScore);

            var decision = new PathArbitrationDecision
            {
                Primary = st.Primary,
                PreviousPrimary = st.Primary,
                PrimaryScoreMs = GetScore(st.Primary, scoreSteam, scoreDirect, scoreLan)
            };

            if (!st.Initialized)
            {
                st.Initialized = true;
                st.Primary = bestPath;
                st.LastSwitchMs = double.NegativeInfinity;
                st.OverlapUntilMs = double.NegativeInfinity;
                st.Challenger = null;
                decision.Primary = bestPath;
                decision.PreviousPrimary = bestPath;
                decision.PrimaryScoreMs = bestScore;
                FillSecondary(st, nowMs, mSteam, mDirect, mLan, scoreSteam, scoreDirect, scoreLan, ref decision);
                return decision;
            }

            // Priority override: true physical LAN (LanIPv4) upgrades immediately with seamless overlap.
            if (mLan.Available && mLan.IsPhysicalLan && st.Primary != ActiveRoutePath.LanTcp)
            {
                CommitSwitch(st, ActiveRoutePath.LanTcp, nowMs, wasFailover: false, "physical-lan-ready", ref decision);
                decision.PrimaryScoreMs = scoreLan;
                FillSecondary(st, nowMs, mSteam, mDirect, mLan, scoreSteam, scoreDirect, scoreLan, ref decision);
                return decision;
            }

            ref readonly PathCandidateMetrics curM = ref GetMetrics(st.Primary, in mSteam, in mDirect, in mLan);
            double curScore = GetScore(st.Primary, scoreSteam, scoreDirect, scoreLan);
            bool curUnhealthy = !curM.Available
                || curM.StallMs >= SevereStallThresholdMs
                || curM.ConsecutiveMissedProbes >= SevereMissedProbesThreshold;

            // Instant 0ms failover: bypass dwell and cooldown whenever current primary drops or stalls.
            if (curUnhealthy && bestPath != st.Primary && !double.IsPositiveInfinity(bestScore))
            {
                string reason = !curM.Available
                    ? "primary-unavailable"
                    : (curM.StallMs >= SevereStallThresholdMs
                        ? $"primary-stalled({curM.StallMs:F0}ms)"
                        : $"primary-missed-probes({curM.ConsecutiveMissedProbes})");
                CommitSwitch(st, bestPath, nowMs, wasFailover: true, reason, ref decision);
                decision.PrimaryScoreMs = bestScore;
                FillSecondary(st, nowMs, mSteam, mDirect, mLan, scoreSteam, scoreDirect, scoreLan, ref decision);
                return decision;
            }

            // Stay on true physical LAN while it remains healthy.
            if (st.Primary == ActiveRoutePath.LanTcp && mLan.Available && mLan.IsPhysicalLan)
            {
                st.Challenger = null;
                decision.PrimaryScoreMs = scoreLan;
                FillSecondary(st, nowMs, mSteam, mDirect, mLan, scoreSteam, scoreDirect, scoreLan, ref decision);
                return decision;
            }

            // Normal proactive optimization switch: hysteresis + sustained dwell + post-switch cooldown.
            bool inCooldown = (nowMs - st.LastSwitchMs) < PostSwitchCooldownMs;
            double scoreDelta = curScore - bestScore;
            double requiredDelta = Math.Max(SwitchMarginMs, curScore * SwitchMarginRatio);
            bool clearlyBetter = bestPath != st.Primary
                && !double.IsPositiveInfinity(bestScore)
                && scoreDelta >= requiredDelta;

            if (clearlyBetter && !inCooldown)
            {
                if (st.Challenger != bestPath)
                {
                    st.Challenger = bestPath;
                    st.ChallengerSinceMs = nowMs;
                }
                else if (nowMs - st.ChallengerSinceMs >= SustainedWinDwellMs)
                {
                    string reason = $"better-score({curScore:F0}ms->{bestScore:F0}ms)";
                    CommitSwitch(st, bestPath, nowMs, wasFailover: false, reason, ref decision);
                    decision.PrimaryScoreMs = bestScore;
                    FillSecondary(st, nowMs, mSteam, mDirect, mLan, scoreSteam, scoreDirect, scoreLan, ref decision);
                    return decision;
                }
            }
            else
            {
                st.Challenger = null;
            }

            decision.Primary = st.Primary;
            decision.PrimaryScoreMs = curScore;
            FillSecondary(st, nowMs, mSteam, mDirect, mLan, scoreSteam, scoreDirect, scoreLan, ref decision);
            return decision;
        }

        private static void CommitSwitch(
            PeerState st,
            ActiveRoutePath newPrimary,
            double nowMs,
            bool wasFailover,
            string reason,
            ref PathArbitrationDecision decision)
        {
            ActiveRoutePath oldPrimary = st.Primary;
            st.OverlapPath = oldPrimary;
            st.OverlapUntilMs = nowMs + OverlapWindowMs;
            st.Primary = newPrimary;
            st.LastSwitchMs = nowMs;
            st.Challenger = null;

            decision.PreviousPrimary = oldPrimary;
            decision.Primary = newPrimary;
            decision.SwitchedThisEval = true;
            decision.WasFailover = wasFailover;
            decision.SwitchReason = reason;
        }

        private static void FillSecondary(
            PeerState st,
            double nowMs,
            in PathCandidateMetrics mSteam,
            in PathCandidateMetrics mDirect,
            in PathCandidateMetrics mLan,
            double scoreSteam,
            double scoreDirect,
            double scoreLan,
            ref PathArbitrationDecision decision)
        {
            // During active overlap window, dual-send on the previous primary if it is still sendable
            // (or fallback to best healthy alternate) so zero packets stall at the transition boundary.
            if (nowMs < st.OverlapUntilMs && st.OverlapPath != st.Primary)
            {
                decision.IsInOverlap = true;
                if (IsAvailable(st.OverlapPath, in mSteam, in mDirect, in mLan))
                {
                    decision.Secondary = st.OverlapPath;
                    decision.HasSecondary = true;
                    return;
                }
            }

            // Outside overlap: pure physical LAN never needs redundant secondary traffic.
            if (st.Primary == ActiveRoutePath.LanTcp && mLan.Available && mLan.IsPhysicalLan)
            {
                decision.HasSecondary = false;
                return;
            }

            // Pick best healthy alternate path (used when Primary is VirtualLan or experiencing jitter/stalls).
            ActiveRoutePath bestAlt = st.Primary;
            double bestAltScore = double.PositiveInfinity;
            CheckAlt(ActiveRoutePath.DirectUdp, mDirect, scoreDirect, st.Primary, mLan.IsVirtualLan, ref bestAlt, ref bestAltScore);
            CheckAlt(ActiveRoutePath.Steam, mSteam, scoreSteam, st.Primary, false, ref bestAlt, ref bestAltScore);
            CheckAlt(ActiveRoutePath.LanTcp, mLan, scoreLan, st.Primary, false, ref bestAlt, ref bestAltScore);

            if (bestAlt != st.Primary && !double.IsPositiveInfinity(bestAltScore))
            {
                decision.Secondary = bestAlt;
                decision.HasSecondary = true;
            }
        }

        private static void CheckAlt(
            ActiveRoutePath candidate,
            in PathCandidateMetrics m,
            double score,
            ActiveRoutePath primary,
            bool preferDisjointFromVlan,
            ref ActiveRoutePath bestAlt,
            ref double bestAltScore)
        {
            if (candidate == primary || !m.Available || double.IsPositiveInfinity(score)) return;
            // Avoid picking a DirectUdp candidate that rides the same VirtualLan NIC as primary LanTcp.
            if (preferDisjointFromVlan && primary == ActiveRoutePath.LanTcp && candidate == ActiveRoutePath.DirectUdp && m.IsVirtualLan)
                return;
            if (score < bestAltScore)
            {
                bestAlt = candidate;
                bestAltScore = score;
            }
        }

        private static PathCandidateMetrics MergeTrackedSample(PathSampleState ps, PathCandidateMetrics m, double nowMs)
        {
            if (!m.Available) return m;
            bool trackedFresh = ps.HasSample && (nowMs - ps.LastSampleMs) <= SampleStaleTimeoutMs;
            if (trackedFresh)
            {
                if (m.SmoothedRttMs <= 0.0)
                    m.SmoothedRttMs = ps.SmoothedRttMs;
                else
                    m.SmoothedRttMs = m.SmoothedRttMs * 0.5 + ps.SmoothedRttMs * 0.5;
                m.JitterMs = Math.Max(m.JitterMs, ps.JitterMs);
                m.HasFreshSample = true;
            }
            else if (m.SmoothedRttMs > 0.0)
            {
                m.HasFreshSample = true;
            }
            m.ConsecutiveMissedProbes = Math.Max(m.ConsecutiveMissedProbes, ps.ConsecutiveMissedProbes);
            return m;
        }

        private static ActiveRoutePath PickBest(double scoreSteam, double scoreDirect, double scoreLan, out double bestScore)
        {
            ActiveRoutePath best = ActiveRoutePath.Steam;
            bestScore = scoreSteam;
            if (scoreDirect < bestScore)
            {
                best = ActiveRoutePath.DirectUdp;
                bestScore = scoreDirect;
            }
            if (scoreLan < bestScore)
            {
                best = ActiveRoutePath.LanTcp;
                bestScore = scoreLan;
            }
            return best;
        }

        private static double GetScore(ActiveRoutePath p, double scoreSteam, double scoreDirect, double scoreLan)
        {
            switch (p)
            {
                case ActiveRoutePath.LanTcp: return scoreLan;
                case ActiveRoutePath.DirectUdp: return scoreDirect;
                default: return scoreSteam;
            }
        }

        private static bool IsAvailable(ActiveRoutePath p, in PathCandidateMetrics mSteam, in PathCandidateMetrics mDirect, in PathCandidateMetrics mLan)
        {
            switch (p)
            {
                case ActiveRoutePath.LanTcp: return mLan.Available;
                case ActiveRoutePath.DirectUdp: return mDirect.Available;
                default: return mSteam.Available;
            }
        }

        private static ref readonly PathCandidateMetrics GetMetrics(
            ActiveRoutePath p,
            in PathCandidateMetrics mSteam,
            in PathCandidateMetrics mDirect,
            in PathCandidateMetrics mLan)
        {
            switch (p)
            {
                case ActiveRoutePath.LanTcp: return ref mLan;
                case ActiveRoutePath.DirectUdp: return ref mDirect;
                default: return ref mSteam;
            }
        }
    }
}
